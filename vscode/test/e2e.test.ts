/**
 * End-to-end tests against a real CallThread server and the SampleShop fixture.
 * Opt-in, because they need the .NET 10 SDK and a built server:
 *
 *   CALLTHREAD_SERVER_DLL=/path/to/src/CallThread.Server/bin/Debug/net10.0/callthread.dll \
 *   CALLTHREAD_SAMPLESHOP=/path/to/tests/fixtures/SampleShop \
 *   npx vitest run test/e2e.test.ts
 */
import { execFileSync } from "node:child_process";
import { cpSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import * as path from "node:path";
import { afterAll, beforeAll, beforeEach, describe, expect, it } from "vitest";
import { collectChanges } from "../src/git";
import type { ImpactSettings } from "../src/impactService";
import { computeImpact } from "../src/impactService";
import { ImpactGraph } from "../src/impactModel";
import { CallThreadServer } from "../src/mcpClient";

const dll = process.env.CALLTHREAD_SERVER_DLL;
const shop = process.env.CALLTHREAD_SAMPLESHOP;

describe.skipIf(!dll || !shop)("change_impact end to end on SampleShop", () => {
  let repo: string;
  let server: CallThreadServer;
  const git = (...args: string[]) => execFileSync("git", args, { cwd: repo, encoding: "utf8" });
  const file = (p: string) => path.join(repo, p);
  const edit = (p: string, from: string, to: string) => {
    const text = readFileSync(file(p), "utf8");
    if (!text.includes(from)) throw new Error(`${from} not in ${p}`);
    writeFileSync(file(p), text.replace(from, to));
  };
  const settings = (over: Partial<ImpactSettings> = {}): ImpactSettings => ({
    dataSource: "server", scope: "working", baseRef: "", depth: 4, maxNodes: 200, includeTests: false, ...over,
  });
  const run = (over: Partial<ImpactSettings> = {}) =>
    computeImpact(settings(over), {
      collect: (scope, baseRef) => collectChanges(repo, { scope, baseRef }),
      server: () => server,
      loadDemo: () => Promise.reject(new Error("no demo")),
    });
  const impactOf = async (over: Partial<ImpactSettings> = {}) => {
    const r = await run(over);
    if (r.kind !== "impact") throw new Error(`expected impact, got ${JSON.stringify(r)}`);
    return r.impact;
  };

  beforeAll(async () => {
    repo = mkdtempSync(path.join(tmpdir(), "rs-e2e-"));
    cpSync(shop!, repo, { recursive: true, filter: (src) => !/[\\/](bin|obj)$/.test(src) });
    writeFileSync(file(".gitignore"), "bin/\nobj/\n");
    execFileSync("dotnet", ["restore", "--verbosity", "quiet"], { cwd: repo });
    execFileSync("git", ["init", "-q", "-b", "main"], { cwd: repo });
    git("-c", "user.email=t@e", "-c", "user.name=t", "add", ".");
    git("-c", "user.email=t@e", "-c", "user.name=t", "commit", "-qm", "init");
    server = new CallThreadServer({ command: "dotnet", args: [dll!, "--solution", repo], cwd: repo, timeoutMs: 180_000 });
    await server.start();
  }, 240_000);

  afterAll(async () => {
    await server.dispose();
    rmSync(repo, { recursive: true, force: true });
  });

  beforeEach(() => {
    git("checkout", "-q", "main");
    git("reset", "-q", "--hard");
    git("clean", "-qfd", "-e", "bin", "-e", "obj");
  });

  it("maps a body edit to the method and walks up to every entry point", async () => {
    edit("src/Shop.Application/OrderService.cs", "var errors = validator.Validate(request);", "var errors = validator.Validate(request);\n        if (request.Lines.Count == 0) throw new ArgumentException(\"empty\");");
    const impact = await impactOf();
    const g = new ImpactGraph(impact);
    expect(g.changed.map((n) => n.name)).toEqual(["OrderService.PlaceAsync"]);
    expect(g.changed[0]!.change).toMatchObject({ type: "modified", linesAdded: 1, linesRemoved: 0 });
    const reached = g.entryPointsAffectedBy(g.changed[0]!.id).map((n) => n.name);
    expect(reached).toEqual(expect.arrayContaining(["POST /api/orders", "POST /api/quick-buy", "RecurringOrderJob.ExecuteAsync"]));
    expect(impact.base?.ref).toBe("HEAD");
  }, 120_000);

  it("staged scope ignores unstaged edits", async () => {
    edit("src/Shop.Domain/Pricing/DiscountPolicy.cs", '"LOYAL" => new LoyaltyDiscount(),', '"LOYAL" or "VIP" => new LoyaltyDiscount(),');
    git("add", "src/Shop.Domain/Pricing/DiscountPolicy.cs");
    edit("src/Shop.Application/OrderService.cs", "var errors = validator.Validate(request);", "var errors = validator.Validate(request); // unstaged");
    const impact = await impactOf({ scope: "staged" });
    expect(new ImpactGraph(impact).changed.map((n) => n.name)).toEqual(["DiscountPolicies.FromCode"]);
  }, 120_000);

  it("reports a removed member and a changed signature", async () => {
    edit("src/Shop.Domain/Pricing/DiscountPolicy.cs", "    public virtual string Describe() => GetType().Name;\n", "");
    edit("src/Shop.Domain/Pricing/DiscountPolicy.cs", "public static DiscountPolicy FromCode(string? code)", "public static DiscountPolicy FromCode(string? code, bool strict = false)");
    const changed = new ImpactGraph(await impactOf()).changed;
    const removed = changed.find((n) => n.change?.type === "removed");
    expect(removed?.name).toContain("Describe");
    expect(changed.find((n) => n.name === "DiscountPolicies.FromCode")?.change?.signatureChanged).toBe(true);
  }, 120_000);

  it("branch scope compares with the merge base", async () => {
    git("checkout", "-qb", "feature");
    edit("src/Shop.Api/QuickBuyEndpoint.cs", "new OrderLine(sku, 1, 9.99m)", "new OrderLine(sku, 2, 9.99m)");
    git("-c", "user.email=t@e", "-c", "user.name=t", "commit", "-qam", "qty");
    const impact = await impactOf({ scope: "branch", baseRef: "main" });
    expect(impact.base?.ref).toBe("main");
    const g = new ImpactGraph(impact);
    expect(g.changed.map((n) => n.name)).toEqual(["QuickBuyEndpoint.Handle"]);
    expect(g.entryPointsAffectedBy(g.changed[0]!.id).map((n) => n.name)).toEqual(["POST /api/quick-buy"]);
  }, 120_000);

  it("a new file counts as added", async () => {
    writeFileSync(file("src/Shop.Application/Audit.cs"), "namespace Shop.Application;\n\npublic static class Audit\n{\n    public static void Log(string m) { }\n}\n");
    const changed = new ImpactGraph(await impactOf()).changed;
    expect(changed.some((n) => n.change?.type === "added" && n.name.includes("Audit"))).toBe(true);
  }, 120_000);

  it("non-C# changes don't need the server", async () => {
    writeFileSync(file("notes.md"), "hi\n");
    expect(await run()).toMatchObject({ kind: "filesOnly", reason: "No C# files changed" });
  });
});
