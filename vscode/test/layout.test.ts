import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import { parseChangeImpact, type ChangeImpact } from "../src/contract";
import { layoutImpact, sampleEdge, type GraphLayout } from "../src/webview/layout";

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

  it("does not overlap nodes within a column", () => {
    const cols = new Map<number, typeof layout.nodes>();
    for (const n of layout.nodes) cols.set(n.column, [...(cols.get(n.column) ?? []), n]);
    for (const col of cols.values()) {
      const sorted = [...col].sort((a, b) => a.y - b.y);
      for (let i = 1; i < sorted.length; i++) {
        expect(sorted[i]!.y).toBeGreaterThanOrEqual(sorted[i - 1]!.y + sorted[i - 1]!.height);
      }
    }
  });

  it("puts frontends and entry points left of changed nodes, entities right", () => {
    const changedCol = byId(layout, "M:Shop.Application.OrderService.PlaceAsync(Shop.Domain.Orders.OrderRequest,System.Threading.CancellationToken)").column;
    const changed = layout.nodes.filter((n) => n.role === "changed");
    expect(changed).toHaveLength(3);
    expect(new Set(changed.map((n) => n.column)).size).toBe(1);

    const endpoint = byId(layout, "endpoint:POST /api/orders");
    const frontend = byId(layout, "frontend:web/src/api/orders.ts#createOrder");
    const entity = byId(layout, "entity:Shop.Domain.Orders.Order");
    const controller = byId(layout, "M:Shop.Api.Controllers.OrdersController.Create(Shop.Domain.Orders.OrderRequest,System.Threading.CancellationToken)");
    const impl = byId(layout, "M:Shop.Infrastructure.HttpInventoryClient.ReserveAsync(System.String,System.Int32,System.Threading.CancellationToken)");

    expect(frontend.column).toBeLessThan(endpoint.column);
    expect(endpoint.column).toBeLessThan(controller.column);
    expect(controller.column).toBeLessThan(changedCol);
    expect(impl.column).toBeGreaterThan(changedCol);
    expect(entity.column).toBeGreaterThan(impl.column);
    expect(endpoint.role).toBe("entry");
    expect(entity.role).toBe("entity");
  });

  it("is deterministic regardless of input order", () => {
    const shuffled: ChangeImpact = { ...fixture, nodes: [...fixture.nodes].reverse(), edges: [...fixture.edges].reverse() };
    expect(layoutImpact(shuffled)).toEqual(layout);
    expect(layoutImpact(fixture)).toEqual(layout);
  });

  it("handles cycles and same-column edges", () => {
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
    expect(l.nodes).toHaveLength(3);
    expect(l.edges).toHaveLength(4);
    expect(byId(l, "b").column).toBeLessThan(byId(l, "a").column);
    const same = l.edges.find((e) => e.from === "a" && e.to === "c")!;
    expect(same.shape).toBe("loop");
    expect(same.points[1]!.x).toBeGreaterThan(same.points[0]!.x);
  });

  it("places disconnected nodes using the distance hint", () => {
    const impact = empty();
    impact.nodes = [
      { id: "x", kind: "method", name: "X", change: { type: "modified", linesAdded: 1, linesRemoved: 1 } },
      { id: "y", kind: "method", name: "Y", distance: 2 },
      { id: "e", kind: "endpoint", name: "GET /y", endpoint: { method: "GET", route: "/y" } },
    ];
    const l = layoutImpact(impact);
    expect(byId(l, "y").column).toBeLessThan(byId(l, "x").column);
    expect(byId(l, "e").column).toBeLessThan(byId(l, "y").column);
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

  it("gives long edges a waypoint in every column they cross", () => {
    for (const e of layout.edges) {
      const a = byId(layout, e.from);
      const b = byId(layout, e.to);
      if (e.shape === "spline") expect(e.points).toHaveLength(2 + 2 * Math.max(0, Math.abs(a.column - b.column) - 1));
    }
    expect(layout.edges.some((e) => e.points.length > 2)).toBe(true);
  });

  it("puts a handled message type right below its handler", () => {
    const l = layoutImpact(real);
    const handles = real.edges.find((e) => e.kind === "handles")!;
    const handler = byId(l, handles.from);
    const message = byId(l, handles.to);
    expect(message.column).toBe(handler.column);
    const between = l.nodes.filter((n) => n.column === handler.column && n.y > handler.y && n.y < message.y);
    expect(between).toEqual([]);
  });

  it("is deterministic for the real server output", () => {
    const shuffled: ChangeImpact = { ...real, nodes: [...real.nodes].reverse(), edges: [...real.edges].reverse() };
    expect(layoutImpact(shuffled)).toEqual(layoutImpact(real));
  });
});
