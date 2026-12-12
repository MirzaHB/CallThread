import * as path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { ContractError } from "../src/contract";
import { CHANGE_IMPACT_TOOL, CallThreadServer, ServerStartError, ServerToolError, extractImpact } from "../src/mcpClient";

const fakeServer = path.resolve("test/fixtures/fakeServer.mjs");
const servers: CallThreadServer[] = [];

function start(mode: string, logs: string[] = []): CallThreadServer {
  const s = new CallThreadServer({
    command: process.execPath,
    args: [fakeServer],
    cwd: process.cwd(),
    timeoutMs: 15000,
    env: { FAKE_MODE: mode },
    log: (l) => logs.push(l),
  });
  servers.push(s);
  return s;
}

afterEach(async () => {
  await Promise.all(servers.splice(0).map((s) => s.dispose()));
});

describe("CallThreadServer over stdio", () => {
  it("lists tools and calls change_impact with structured content", async () => {
    const logs: string[] = [];
    const s = start("impact", logs);
    const impact = await s.changeImpact({ scope: "staged", format: "json", changes: [{ path: "a.cs", status: "modified", hunks: [] }] });
    expect(s.hasTool(CHANGE_IMPACT_TOOL)).toBe(true);
    expect(impact.scope).toBe("staged");
    expect(impact.nodes.length).toBeGreaterThan(5);
    await expect.poll(() => logs.some((l) => l.includes('[server] change_impact {"scope":"staged","files":1}'))).toBe(true);
  });

  it("falls back to JSON text when there is no structured content", async () => {
    const impact = await start("text").changeImpact({ format: "json" });
    expect(impact.summary.changedSymbols).toBe(3);
  });

  it("surfaces tool errors", async () => {
    await expect(start("error").changeImpact({ format: "json" })).rejects.toThrow(ServerToolError);
  });

  it("reports a server without change_impact", async () => {
    const s = start("old");
    await s.start();
    expect(s.hasTool(CHANGE_IMPACT_TOOL)).toBe(false);
    expect(s.toolNames).toEqual(["workspace_status"]);
    await expect(s.changeImpact({ format: "json" })).rejects.toThrow(/no change_impact tool/);
  });

  it("explains a server that exits during startup, with its stderr", async () => {
    const err = await start("crash").start().catch((e: unknown) => e);
    expect(err).toBeInstanceOf(ServerStartError);
    expect((err as ServerStartError).stderrTail).toContain("could not load solution");
  });

  it("explains a missing command", async () => {
    const s = new CallThreadServer({ command: "definitely-not-a-real-command-xyz", args: [], cwd: process.cwd(), timeoutMs: 5000 });
    servers.push(s);
    await expect(s.start()).rejects.toThrow(/Could not start the CallThread server/);
  });

  it("shares one start between concurrent callers", async () => {
    const s = start("impact");
    await Promise.all([s.start(), s.start(), s.start()]);
    expect(s.connected).toBe(true);
  });
});

describe("extractImpact", () => {
  it("rejects non-JSON text", () => {
    expect(() => extractImpact({ content: [{ type: "text", text: "3 changed members" }] })).toThrow(ContractError);
  });
});
