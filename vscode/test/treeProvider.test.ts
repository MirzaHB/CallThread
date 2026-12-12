import { readFileSync } from "node:fs";
import { describe, expect, it, vi } from "vitest";

vi.mock("vscode", () => import("./vscodeStub"));

const { ImpactTreeProvider } = await import("../src/treeProvider");
const { parseChangeImpact } = await import("../src/contract");
type Item = import("../src/treeProvider").Item;

const impact = parseChangeImpact(JSON.parse(readFileSync("fixtures/sample-impact.json", "utf8")));

function labels(p: InstanceType<typeof ImpactTreeProvider>, items: Item[]): string[] {
  return items.map((i) => {
    const t = p.getTreeItem(i);
    return [t.label ?? t.resourceUri?.fsPath, t.description].filter((s): s is string => typeof s === "string" && s.length > 0).join(" | ");
  });
}

describe("ImpactTreeProvider", () => {
  it("shows demo banner, changed members, entry points, entities and other files", () => {
    const p = new ImpactTreeProvider();
    p.setResult({ kind: "impact", source: "demo", impact });
    expect(labels(p, p.getChildren())).toEqual([
      "Demo data (SampleShop), not your changes",
      "Changed (3)",
      "Entry points affected (5)",
      "Entities (1)",
      "Other changed files (1)",
    ]);
  });

  it("expands a changed member into callers up to the endpoint, without cycling", () => {
    const p = new ImpactTreeProvider();
    p.setResult({ kind: "impact", source: "server", impact });
    const changedGroup = p.getChildren()[0]!;
    const placeAsync = p.getChildren(changedGroup)[0]!;
    expect(labels(p, [placeAsync])).toEqual(["OrderService.PlaceAsync | +12 −3 · OrderService.cs:19 · → 5 entry points"]);

    const level1 = p.getChildren(placeAsync);
    expect(labels(p, level1)).toEqual(["IOrderService.PlaceAsync | resolved via DI · OrderService.cs:9", "Touches (3)"]);

    const callers = p.getChildren(level1[0]);
    // OrderService.PlaceAsync implements the interface but is an ancestor, so it is not repeated.
    expect(labels(p, callers).map((l) => l.split(" | ")[0])).toEqual([
      "OrdersController.Create",
      "OrdersController.Reorder",
      "QuickBuyEndpoint.Handle",
      "RecurringOrderJob.ExecuteAsync",
    ]);
    const create = callers[0]!;
    const endpoint = p.getChildren(create);
    expect(labels(p, endpoint)).toEqual(["POST /api/orders | routes to it"]);
    expect(labels(p, p.getChildren(endpoint[0]))).toEqual(["createOrder() | HTTP call (URL match) · orders.ts:14"]);
  });

  it("names the DI implementation of interfaces a change touches", () => {
    const p = new ImpactTreeProvider();
    p.setResult({ kind: "impact", source: "server", impact });
    const placeAsync = p.getChildren(p.getChildren()[0])[0]!;
    const touches = p.getChildren(placeAsync).find((i) => i.t === "touches")!;
    expect(labels(p, p.getChildren(touches))).toContain("IInventoryClient.ReserveAsync | calls ⇒ HttpInventoryClient · IInventoryClient.cs:5");
  });

  it("marks inferred links and shows endpoint tags", () => {
    const withMessage = structuredClone(impact);
    withMessage.edges.push({ from: withMessage.nodes[7]!.id, to: withMessage.nodes[4]!.id, kind: "calls", confidence: "high" });
    const p = new ImpactTreeProvider();
    p.setResult({ kind: "impact", source: "server", impact: withMessage });
    const create = p.getChildren(p.getChildren(p.getChildren(p.getChildren()[0])[0])[0])[0]!;
    expect(labels(p, p.getChildren(create))).toContain("RecurringOrderJob.ExecuteAsync | calls it (indirect) · hosted-service · RecurringOrderJob.cs:8");
    const entries = p.getChildren(p.getChildren()[1]);
    expect(labels(p, entries)).toContain("POST /api/orders/{id:guid}/reorder | auth · Shop.Api · OrdersController.cs:25");
  });

  it("opens nodes through the openNode command", () => {
    const p = new ImpactTreeProvider();
    p.setResult({ kind: "impact", source: "server", impact });
    const node = p.getChildren(p.getChildren()[0])[0]!;
    expect(p.getTreeItem(node).command).toMatchObject({ command: "callThread.openNode", arguments: [impact.nodes[0]!.id] });
  });

  it("lists changed files when only git data is available", () => {
    const p = new ImpactTreeProvider();
    p.setResult({
      kind: "filesOnly",
      reason: "The CallThread server has no change_impact tool yet, so only changed files are listed",
      changes: {
        gitRoot: "/repo",
        scope: "working",
        changes: [{ path: "src/A.cs", status: "added", hunks: [{ oldStart: 0, oldLines: 0, newStart: 1, newLines: 10 }] }],
      },
    });
    expect(labels(p, p.getChildren())).toEqual([
      "The CallThread server has no change_impact tool yet, so only changed files are listed",
      "/repo/src/A.cs | added · +10 −0 · src",
    ]);
  });

  it("shows nothing for an empty change set so the welcome view appears", () => {
    const p = new ImpactTreeProvider();
    p.setResult({ kind: "empty", changes: { gitRoot: "/repo", scope: "working", changes: [] } });
    expect(p.getChildren()).toEqual([]);
  });
});
