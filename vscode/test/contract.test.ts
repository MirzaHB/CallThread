import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { ContractError, SchemaVersionError, parseChangeImpact } from "../src/contract";

const fixture = JSON.parse(readFileSync("fixtures/sample-impact.json", "utf8")) as Record<string, unknown>;
const clone = () => structuredClone(fixture) as Record<string, unknown> & { nodes: Record<string, unknown>[]; edges: Record<string, unknown>[] };

describe("parseChangeImpact", () => {
  it("accepts the bundled fixture unchanged", () => {
    const impact = parseChangeImpact(fixture);
    expect(impact.nodes).toHaveLength((fixture.nodes as unknown[]).length);
    expect(impact.edges).toHaveLength((fixture.edges as unknown[]).length);
    expect(impact.warnings).toBeUndefined();
    expect(impact.summary).toEqual({ changedSymbols: 3, affectedEntryPoints: 5, entities: 1 });
  });

  it("rejects other schema versions with a dedicated error", () => {
    expect(() => parseChangeImpact({ ...fixture, schemaVersion: 2 })).toThrow(SchemaVersionError);
  });

  it("rejects malformed payloads with a path to the problem", () => {
    const bad = clone();
    bad.nodes[0]!.name = 42;
    expect(() => parseChangeImpact(bad)).toThrow(/nodes\[0\]\.name must be a string/);
    expect(() => parseChangeImpact("nope")).toThrow(ContractError);
    expect(() => parseChangeImpact({ ...fixture, scope: "everything" })).toThrow(/scope/);
  });

  it("drops dangling edges and duplicate nodes with warnings", () => {
    const d = clone();
    d.edges.push({ from: "nope", to: d.nodes[0]!.id, kind: "calls" });
    d.nodes.push({ ...d.nodes[0]! });
    const impact = parseChangeImpact(d);
    expect(impact.edges).toHaveLength((fixture.edges as unknown[]).length);
    expect(impact.nodes).toHaveLength((fixture.nodes as unknown[]).length);
    expect(impact.warnings).toEqual([expect.stringContaining("duplicate node"), "1 edge(s) referenced unknown nodes and were ignored"]);
  });

  it("degrades unknown node and edge kinds from newer servers", () => {
    const d = clone();
    d.nodes[0]!.kind = "grpcService";
    d.edges[0]!.kind = "publishes";
    const impact = parseChangeImpact(d);
    expect(impact.nodes[0]!.kind).toBe("external");
    expect(impact.edges).toHaveLength((fixture.edges as unknown[]).length - 1);
  });

  it("computes a missing summary from the nodes", () => {
    const d = clone();
    delete d.summary;
    expect(parseChangeImpact(d).summary).toEqual({ changedSymbols: 3, affectedEntryPoints: 5, entities: 1 });
  });

  it("accepts an empty change set", () => {
    const impact = parseChangeImpact({ schemaVersion: 1, solutionRoot: "/x", scope: "working", nodes: [], edges: [] });
    expect(impact.summary.changedSymbols).toBe(0);
  });
});
