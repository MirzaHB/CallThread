import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import { parseChangeImpact, type ChangeImpact } from "../src/contract";
import { layoutImpact, sampleEdge, withoutHelpers, type GraphLayout } from "../src/webview/layout";

const real = parseChangeImpact(JSON.parse(readFileSync(join(__dirname, "fixtures", "real-impact.json"), "utf8")));
const fixture = parseChangeImpact(JSON.parse(readFileSync(join(__dirname, "..", "fixtures", "sample-impact.json"), "utf8")));

function byId(layout: GraphLayout, id: string) {
  const n = layout.nodes.find((x) => x.id === id);
  if (!n) throw new Error(`missing ${id}`);
  return n;
}

function empty(): ChangeImpact {
  return {
    schemaVersion: 1,
    solutionRoot: "/x",
    scope: "working",
    summary: { changedSymbols: 0, affectedEntryPoints: 0, entities: 0 },
    nodes: [],
    edges: [],
  };
}

describe("layoutImpact", () => {
  const layout = layoutImpact(fixture);

  it("places every node and every edge", () => {
    expect(layout.nodes.map((n) => n.id).sort()).toEqual(fixture.nodes.map((n) => n.id).sort());
    expect(layout.edges).toHaveLength(fixture.edges.length);
    for (const n of layout.nodes) {
      expect(Number.isFinite(n.x) && Number.isFinite(n.y)).toBe(true);
      expect(n.x + n.width).toBeLessThanOrEqual(layout.width);
      expect(n.y + n.height).toBeLessThanOrEqual(layout.height);
    }
  });

  it("does not overlap nodes within a row", () => {
    for (const l of [layout, layoutImpact(real)]) {
      for (const a of l.nodes) {
        for (const b of l.nodes) {
          if (a !== b && a.row === b.row && a.x <= b.x) expect(b.x).toBeGreaterThanOrEqual(a.x + a.width);
        }
      }
    }
  });

  it("reads from the page down to the entity, in the order the code runs", () => {
    const steps = [
      "frontend:web/src/api/orders.ts#createOrder",
      "endpoint:POST /api/orders",
      "M:Shop.Api.Controllers.OrdersController.Create(Shop.Domain.Orders.OrderRequest,System.Threading.CancellationToken)",
      "M:Shop.Application.OrderService.PlaceAsync(Shop.Domain.Orders.OrderRequest,System.Threading.CancellationToken)",
      "M:Shop.Infrastructure.HttpInventoryClient.ReserveAsync(System.String,System.Int32,System.Threading.CancellationToken)",
      "entity:Shop.Domain.Orders.Order",
    ].map((id) => byId(layout, id));
    for (let i = 1; i < steps.length; i++) expect(steps[i]!.y).toBeGreaterThan(steps[i - 1]!.y);
    expect(steps.map((s) => s.role)).toEqual(["frontend", "entry", "caller", "changed", "downstream", "entity"]);
  });

  it("follows a call from one service into another", () => {
    const impact = empty();
    const change = { type: "modified" as const, linesAdded: 1, linesRemoved: 0 };
    impact.nodes = [
      { id: "handler", kind: "handler", name: "Handler", change },
      { id: "api", kind: "endpoint", name: "POST /x", endpoint: { method: "POST", route: "/x" } },
      { id: "client", kind: "method", name: "Client.Post" },
      { id: "page", kind: "frontend", name: "Page.razor", tags: ["page /buy"], change },
    ];
    impact.edges = [
      { from: "page", to: "client", kind: "calls" },
      { from: "client", to: "api", kind: "http_calls", confidence: "medium" },
      { from: "api", to: "handler", kind: "routes_to" },
    ];
    expect(layoutImpact(impact).nodes.map((n) => n.id)).toEqual(["page", "client", "api", "handler"]);
  });

  it("is deterministic regardless of input order", () => {
    const shuffled: ChangeImpact = { ...fixture, nodes: [...fixture.nodes].reverse(), edges: [...fixture.edges].reverse() };
    expect(layoutImpact(shuffled)).toEqual(layout);
    expect(layoutImpact(fixture)).toEqual(layout);
  });

  it("handles cycles", () => {
    const impact = empty();
    impact.nodes = [
      { id: "a", kind: "method", name: "A", change: { type: "modified", linesAdded: 1, linesRemoved: 0 } },
      { id: "b", kind: "method", name: "B" },
      { id: "c", kind: "method", name: "C", change: { type: "added", linesAdded: 3, linesRemoved: 0 } },
    ];
    impact.edges = [
      { from: "a", to: "b", kind: "implements" },
      { from: "b", to: "a", kind: "di_resolves" },
      { from: "a", to: "c", kind: "calls" },
      { from: "c", to: "a", kind: "calls" },
    ];
    const l = layoutImpact(impact);
    expect(l.nodes.map((n) => n.id)).toEqual(["b", "a", "c"]);
    expect(l.edges).toHaveLength(4);
  });

  it("places nodes without links using the distance hint", () => {
    const impact = empty();
    impact.nodes = [
      { id: "x", kind: "method", name: "X", change: { type: "modified", linesAdded: 1, linesRemoved: 1 } },
      { id: "y", kind: "method", name: "Y", distance: 2 },
      { id: "e", kind: "endpoint", name: "GET /y", endpoint: { method: "GET", route: "/y" } },
    ];
    expect(layoutImpact(impact).nodes.map((n) => n.id)).toEqual(["e", "y", "x"]);
  });

  it("handles an empty impact", () => {
    const l = layoutImpact(empty());
    expect(l.nodes).toEqual([]);
    expect(l.edges).toEqual([]);
    expect(l.width).toBeGreaterThanOrEqual(0);
  });

  it.each([
    ["sample fixture", fixture],
    ["real server output", real],
  ])("routes no edge through an unrelated node box (%s)", (_name, impact) => {
    const l = layoutImpact(impact);
    const hits: string[] = [];
    for (const e of l.edges) {
      for (const pt of sampleEdge(e)) {
        for (const n of l.nodes) {
          if (n.id === e.from || n.id === e.to) continue;
          if (pt.x > n.x + 1 && pt.x < n.x + n.width - 1 && pt.y > n.y + 1 && pt.y < n.y + n.height - 1) {
            hits.push(`${e.kind} ${e.from} -> ${e.to} crosses ${n.id}`);
          }
        }
      }
    }
    expect([...new Set(hits)]).toEqual([]);
  });

  it("puts a handled message type beside its handler", () => {
    const l = layoutImpact(real);
    const handles = real.edges.find((e) => e.kind === "handles")!;
    const [handler, message] = [byId(l, handles.from), byId(l, handles.to)];
    expect(message.row).toBe(handler.row);
    expect(message.x).toBeGreaterThan(handler.x);
    expect(l.nodes.filter((n) => n.row === handler.row && n.x > handler.x && n.x < message.x)).toEqual([]);
  });

  it("is deterministic for the real server output", () => {
    const shuffled: ChangeImpact = { ...real, nodes: [...real.nodes].reverse(), edges: [...real.edges].reverse() };
    expect(layoutImpact(shuffled)).toEqual(layoutImpact(real));
  });
});

describe("withoutHelpers", () => {
  it("keeps everything on the way to a change, entry points and entities, and counts the rest", () => {
    const { impact, hidden } = withoutHelpers(fixture);
    const ids = new Set(impact.nodes.map((n) => n.id));
    expect(hidden).toBe(fixture.nodes.length - impact.nodes.length);
    expect(hidden).toBeGreaterThan(0);
    for (const n of fixture.nodes) if (n.change || n.kind === "endpoint" || n.kind === "entity" || n.kind === "frontend") expect(ids.has(n.id)).toBe(true);
    expect(ids.has("M:Shop.Infrastructure.HttpInventoryClient.ReserveAsync(System.String,System.Int32,System.Threading.CancellationToken)")).toBe(false);
    for (const e of impact.edges) expect(ids.has(e.from) && ids.has(e.to)).toBe(true);
  });
});
