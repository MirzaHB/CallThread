/**
 * Minimal MCP stdio client for the CallThread server. No vscode import.
 */
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import type { ChangeImpact, ChangeImpactArgs } from "./contract";
import { ContractError, parseChangeImpact } from "./contract";

export const CHANGE_IMPACT_TOOL = "change_impact";

export interface ServerOptions {
  command: string;
  args: string[];
  cwd: string;
  /** Per-request timeout in ms; reset whenever the server reports progress. */
  timeoutMs: number;
  env?: Record<string, string>;
  log?: (line: string) => void;
  clientVersion?: string;
}

export class ServerToolError extends Error {
  constructor(message: string) {
    super(message);
    this.name = "ServerToolError";
  }
}

export class ServerStartError extends Error {
  constructor(message: string, public readonly stderrTail: string) {
    super(message);
    this.name = "ServerStartError";
  }
}

interface ToolContent {
  type: string;
  text?: string;
}

/** Pulls the change impact object out of a tools/call result (structured output first, then JSON text). */
export function extractImpact(result: { content?: unknown; structuredContent?: unknown; isError?: unknown }): ChangeImpact {
  const content = Array.isArray(result.content) ? (result.content as ToolContent[]) : [];
  const text = content
    .filter((c) => c.type === "text" && typeof c.text === "string")
    .map((c) => c.text!)
    .join("\n");
  if (result.isError === true) throw new ServerToolError(text || "change_impact failed");
  if (result.structuredContent !== undefined && result.structuredContent !== null) {
    return parseChangeImpact(result.structuredContent);
  }
  let json: unknown;
  try {
    json = JSON.parse(text);
  } catch {
    throw new ContractError(`change_impact returned text that is not JSON: ${text.slice(0, 200)}`);
  }
  return parseChangeImpact(json);
}

/** Keeps the last few stderr lines so start failures can be explained. */
class LineTail {
  private lines: string[] = [];
  private partial = "";
  constructor(private readonly max: number, private readonly onLine?: (line: string) => void) {}
  push(chunk: string): void {
    const parts = (this.partial + chunk).split(/\r?\n/);
    this.partial = parts.pop() ?? "";
    for (const line of parts) {
      this.onLine?.(line);
      this.lines.push(line);
      if (this.lines.length > this.max) this.lines.shift();
    }
  }
  toString(): string {
    return [...this.lines, this.partial].filter((l) => l.length > 0).join("\n");
  }
}

export class CallThreadServer {
  private client: Client | undefined;
  private tools = new Set<string>();
  private connecting: Promise<void> | undefined;
  private closedListeners: (() => void)[] = [];
  private readonly stderr: LineTail;
  private disposed = false;

  constructor(private readonly opts: ServerOptions) {
    this.stderr = new LineTail(30, (l) => opts.log?.(`[server] ${l}`));
  }

  get connected(): boolean {
    return this.client !== undefined;
  }

  hasTool(name: string): boolean {
    return this.tools.has(name);
  }

  get toolNames(): string[] {
    return [...this.tools].sort();
  }

  onDidClose(listener: () => void): void {
    this.closedListeners.push(listener);
  }

  /** Starts the server and lists its tools. Concurrent callers share one attempt. */
  start(): Promise<void> {
    if (this.client) return Promise.resolve();
    this.connecting ??= this.doStart().finally(() => {
      this.connecting = undefined;
    });
    return this.connecting;
  }

  private async doStart(): Promise<void> {
    if (this.disposed) throw new ServerStartError("server was disposed", "");
    const { command, args, cwd } = this.opts;
    this.opts.log?.(`Starting ${command} ${args.join(" ")} (cwd ${cwd})`);
    // The server lists only its core tools unless asked for others.
    const env: Record<string, string> = { CALLTHREAD_TOOLS: CHANGE_IMPACT_TOOL };
    for (const [k, v] of Object.entries(process.env)) if (v !== undefined) env[k] = v;
    Object.assign(env, this.opts.env);

    const transport = new StdioClientTransport({ command, args, cwd, env, stderr: "pipe" });
    transport.stderr?.on("data", (chunk: Buffer | string) => {
      this.stderr.push(chunk.toString());
    });
    const client = new Client({ name: "callthread-vscode", version: this.opts.clientVersion ?? "0.0.0" });
    client.onclose = () => {
      const wasConnected = this.client === client;
      this.client = undefined;
      this.tools.clear();
      if (wasConnected) {
        this.opts.log?.("Server exited");
        for (const l of this.closedListeners) l();
      }
    };
    try {
      await client.connect(transport, { timeout: this.opts.timeoutMs });
      const listed = await client.listTools(undefined, { timeout: this.opts.timeoutMs });
      this.tools = new Set(listed.tools.map((t) => t.name));
      this.client = client;
      this.opts.log?.(`Connected; tools: ${this.toolNames.join(", ")}`);
    } catch (err) {
      await client.close().catch(() => undefined);
      const tail = this.stderr.toString();
      const reason = err instanceof Error ? err.message : String(err);
      const hint = /ENOENT/.test(reason) ? ` ('${command}' was not found; check callThread.server.command and that the .NET 10 SDK is installed)` : "";
      throw new ServerStartError(`Could not start the CallThread server: ${reason}${hint}`, tail);
    }
  }

  async changeImpact(args: ChangeImpactArgs, signal?: AbortSignal): Promise<ChangeImpact> {
    await this.start();
    const client = this.client;
    if (!client) throw new ServerStartError("server is not connected", this.stderr.toString());
    if (!this.hasTool(CHANGE_IMPACT_TOOL)) {
      throw new ServerToolError(`this CallThread server has no ${CHANGE_IMPACT_TOOL} tool (update the server)`);
    }
    const result = await client.callTool({ name: CHANGE_IMPACT_TOOL, arguments: { ...args } }, undefined, {
      timeout: this.opts.timeoutMs,
      resetTimeoutOnProgress: true,
      signal,
    });
    return extractImpact(result as { content?: unknown; structuredContent?: unknown; isError?: unknown });
  }

  async dispose(): Promise<void> {
    this.disposed = true;
    const client = this.client;
    this.client = undefined;
    this.closedListeners = [];
    await client?.close().catch(() => undefined);
  }
}
