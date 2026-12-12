import { readFileSync } from "node:fs";
import { describe, expect, it, vi } from "vitest";
import type { ChangeImpactArgs, FileChange } from "../src/contract";
import { SchemaVersionError, parseChangeImpact } from "../src/contract";
import type { CollectedChanges } from "../src/git";
import type { ImpactDeps, ImpactServer, ImpactSettings } from "../src/impactService";
import { AbortedError, computeImpact } from "../src/impactService";

const demo = parseChangeImpact(JSON.parse(readFileSync("fixtures/sample-impact.json", "utf8")));
const settings: ImpactSettings = { dataSource: "auto", scope: "working", baseRef: "", depth: 4, maxNodes: 200, includeTests: false };
const csChange: FileChange = { path: "src/A.cs", status: "modified", hunks: [{ oldStart: 1, oldLines: 1, newStart: 1, newLines: 1 }] };

function deps(opts: { files?: FileChange[]; server?: Partial<ImpactServer>; base?: CollectedChanges["base"] } = {}) {
  const calls: ChangeImpactArgs[] = [];
  const server: ImpactServer = {
    start: async () => undefined,
    hasTool: () => true,
    changeImpact: async (args) => {
      calls.push(args);
      return demo;
    },
    ...opts.server,
  };
  const serverFactory = vi.fn(() => server);
  const d: ImpactDeps = {
    collect: async (scope) => ({ gitRoot: "/repo", scope, changes: opts.files ?? [csChange], ...(opts.base ? { base: opts.base } : {}) }),
    server: serverFactory,
    loadDemo: async () => demo,
  };
  return { d, calls, serverFactory };
}

describe("computeImpact", () => {
  it("sends the collected changes and settings to the server", async () => {
    const { d, calls } = deps({ base: { ref: "main", commit: "abc" } });
    const r = await computeImpact({ ...settings, scope: "branch" }, d);
    expect(r.kind).toBe("impact");
    expect(calls[0]).toEqual({ scope: "branch", base: "main", changes: [csChange], depth: 4, maxNodes: 200, includeTests: false, format: "json" });
  });

  it("returns empty without starting the server when nothing changed", async () => {
    const { d, serverFactory } = deps({ files: [] });
    expect((await computeImpact(settings, d)).kind).toBe("empty");
    expect(serverFactory).not.toHaveBeenCalled();
  });

  it("lists files without the server when no C# changed", async () => {
    const { d, serverFactory } = deps({ files: [{ path: "web/app.ts", status: "modified", hunks: [] }] });
    const r = await computeImpact(settings, d);
    expect(r).toMatchObject({ kind: "filesOnly", reason: "No C# files changed" });
    expect(serverFactory).not.toHaveBeenCalled();
  });

  it("falls back to files when the server lacks change_impact (auto)", async () => {
    const { d } = deps({ server: { hasTool: () => false } });
    expect((await computeImpact(settings, d)).kind).toBe("filesOnly");
  });

  it("is an error when the server lacks change_impact (server mode)", async () => {
    const { d } = deps({ server: { hasTool: () => false } });
    expect((await computeImpact({ ...settings, dataSource: "server" }, d)).kind).toBe("error");
  });

  it("falls back to files when the server cannot start (auto)", async () => {
    const { d } = deps({ server: { start: async () => Promise.reject(new Error("dnx not found")) } });
    expect(await computeImpact(settings, d)).toMatchObject({ kind: "filesOnly", reason: "dnx not found" });
  });

  it("reports schema mismatches", async () => {
    const { d } = deps({ server: { changeImpact: async () => Promise.reject(new SchemaVersionError(2)) } });
    expect(await computeImpact(settings, d)).toMatchObject({ kind: "error", message: expect.stringContaining("schemaVersion 2") });
  });

  it("reports git errors", async () => {
    const { d } = deps();
    d.collect = async () => Promise.reject(new Error("not a git repository"));
    expect(await computeImpact(settings, d)).toEqual({ kind: "error", message: "not a git repository" });
  });

  it("uses the demo without git or server", async () => {
    const { d, serverFactory } = deps();
    const collect = vi.spyOn(d, "collect");
    const r = await computeImpact({ ...settings, dataSource: "demo" }, d);
    expect(r).toMatchObject({ kind: "impact", source: "demo" });
    expect(collect).not.toHaveBeenCalled();
    expect(serverFactory).not.toHaveBeenCalled();
  });

  it("stops when superseded", async () => {
    const { d } = deps();
    const abort = new AbortController();
    abort.abort();
    await expect(computeImpact(settings, d, abort.signal)).rejects.toThrow(AbortedError);
  });

  it("passes the error detail (server stderr) through", async () => {
    const err = Object.assign(new Error("could not start"), { stderrTail: "MSBuild failed" });
    const { d } = deps({ server: { start: async () => Promise.reject(err) } });
    expect(await computeImpact({ ...settings, dataSource: "server" }, d)).toMatchObject({ kind: "error", detail: "MSBuild failed" });
  });
});

