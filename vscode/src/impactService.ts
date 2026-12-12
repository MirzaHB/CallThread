/**
 * Decides where impact data comes from (server, demo fixture, or git-only fallback)
 * and runs one refresh. No vscode import; collaborators are injected.
 */
import type { ChangeImpact, ChangeImpactArgs, Scope } from "./contract";
import { SchemaVersionError } from "./contract";
import type { CollectedChanges } from "./git";
import { isCSharpPath } from "./diff";
import { CHANGE_IMPACT_TOOL } from "./mcpClient";

export type DataSource = "auto" | "server" | "demo";

export interface ImpactSettings {
  dataSource: DataSource;
  scope: Scope;
  baseRef: string;
  depth: number;
  maxNodes: number;
  includeTests: boolean;
}

/** The subset of CallThreadServer the service needs (lets tests use fakes). */
export interface ImpactServer {
  start(): Promise<void>;
  hasTool(name: string): boolean;
  changeImpact(args: ChangeImpactArgs, signal?: AbortSignal): Promise<ChangeImpact>;
}

export interface ImpactDeps {
  collect(scope: Scope, baseRef: string): Promise<CollectedChanges>;
  server(): ImpactServer;
  loadDemo(): Promise<ChangeImpact>;
}

export type ImpactResult =
  | { kind: "impact"; source: "server" | "demo"; impact: ChangeImpact; changes?: CollectedChanges }
  | { kind: "filesOnly"; changes: CollectedChanges; reason: string }
  | { kind: "empty"; changes: CollectedChanges }
  | { kind: "error"; message: string; detail?: string; changes?: CollectedChanges };

function describe(err: unknown): { message: string; detail?: string } {
  if (err instanceof Error) {
    const tail = (err as { stderrTail?: unknown }).stderrTail;
    return typeof tail === "string" && tail.length > 0 ? { message: err.message, detail: tail } : { message: err.message };
  }
  return { message: String(err) };
}

export class AbortedError extends Error {
  constructor() {
    super("refresh superseded");
    this.name = "AbortedError";
  }
}

export async function computeImpact(settings: ImpactSettings, deps: ImpactDeps, signal?: AbortSignal): Promise<ImpactResult> {
  const check = () => {
    if (signal?.aborted) throw new AbortedError();
  };

  if (settings.dataSource === "demo") {
    return { kind: "impact", source: "demo", impact: await deps.loadDemo() };
  }

  let changes: CollectedChanges;
  try {
    changes = await deps.collect(settings.scope, settings.baseRef);
  } catch (err) {
    return { kind: "error", ...describe(err) };
  }
  check();

  if (!changes.changes.some((c) => isCSharpPath(c.path) || (c.oldPath !== undefined && isCSharpPath(c.oldPath)))) {
    // Nothing the server could map; don't start it just to get an empty answer.
    return changes.changes.length === 0
      ? { kind: "empty", changes }
      : { kind: "filesOnly", changes, reason: "No C# files changed" };
  }

  const server = deps.server();
  try {
    await server.start();
  } catch (err) {
    check();
    if (settings.dataSource === "server") return { kind: "error", ...describe(err), changes };
    const d = describe(err);
    return { kind: "filesOnly", changes, reason: d.message };
  }
  check();

  if (!server.hasTool(CHANGE_IMPACT_TOOL)) {
    const reason = `The CallThread server has no ${CHANGE_IMPACT_TOOL} tool yet, so only changed files are listed`;
    if (settings.dataSource === "server") return { kind: "error", message: reason, changes };
    return { kind: "filesOnly", changes, reason };
  }

  const args: ChangeImpactArgs = {
    scope: settings.scope,
    changes: changes.changes,
    depth: settings.depth,
    maxNodes: settings.maxNodes,
    includeTests: settings.includeTests,
    format: "json",
  };
  if (changes.base) args.base = changes.base.ref;

  try {
    const impact = await server.changeImpact(args, signal);
    check();
    return { kind: "impact", source: "server", impact, changes };
  } catch (err) {
    check();
    if (err instanceof SchemaVersionError) return { kind: "error", message: err.message, changes };
    return { kind: "error", ...describe(err), changes };
  }
}
