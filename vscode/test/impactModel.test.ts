import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { parseChangeImpact } from "../src/contract";
import { ImpactGraph, changeBadge, shortLocation, summaryText } from "../src/impactModel";

const impact = parseChangeImpact(JSON.parse(readFileSync("fixtures/sample-impact.json", "utf8")));
const g = new ImpactGraph(impact);
const id = (name: string) => impact.nodes.find((n) => n.name === name)!.id;

describe("ImpactGraph", () => {
  it("lists changed members sorted by file and line", () => {
    expect(g.changed.map((n) => n.name)).toEqual(["OrderService.PlaceAsync", "Order.DiscountCode", "DiscountPolicies.FromCode"]);
  });

  it("finds dependents through DI to the interface", () => {
    expect(g.dependents(id("OrderService.PlaceAsync")).map((l) => [l.node.name, l.edge.kind])).toEqual([["IOrderService.PlaceAsync", "di_resolves"]]);
  });

  it("walks callers up to every entry point, across cycles", () => {
    expect(g.entryPointsAffectedBy(id("OrderService.PlaceAsync")).map((n) => n.name)).toEqual([
      "POST /api/orders",
      "POST /api/orders/{id:guid}/reorder",
      "POST /api/quick-buy",
      "RecurringOrderJob.ExecuteAsync",
      "createOrder()",
    ]);
  });

  it("FromCode reaches the same entry points through its caller, which also changed", () => {
    expect(g.entryPointsAffectedBy(id("DiscountPolicies.FromCode"))).toHaveLength(5);
  });

  it("lists downstream dependencies, not implements edges", () => {
    const deps = g.dependencies(id("OrderService.PlaceAsync")).map((l) => l.node.name);
    expect(deps).toContain("IInventoryClient.ReserveAsync");
    expect(deps).toContain("DiscountPolicies.FromCode");
    expect(deps).not.toContain("IOrderService.PlaceAsync");
  });

  it("maps entry points back to the changes reaching them", () => {
    expect(g.changesReaching("endpoint:POST /api/quick-buy").map((n) => n.name)).toEqual([
      "OrderService.PlaceAsync",
      "Order.DiscountCode",
      "DiscountPolicies.FromCode",
    ]);
  });

  it("finds entities", () => {
    expect(g.entities.map((n) => n.name)).toEqual(["Order"]);
  });
});

describe("formatting", () => {
  it("summarises", () => {
    expect(summaryText(impact)).toBe("3 changed members · 5 entry points · 1 entity");
  });

  it("formats change badges and locations", () => {
    const placeAsync = impact.nodes.find((n) => n.name === "OrderService.PlaceAsync")!;
    expect(changeBadge(placeAsync)).toBe("+12 −3");
    expect(changeBadge(impact.nodes.find((n) => n.name === "Order.DiscountCode")!)).toBe("+1 −1 · signature");
    expect(shortLocation(placeAsync)).toBe("OrderService.cs:19");
  });
});
