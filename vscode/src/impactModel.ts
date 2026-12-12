/**
 * Graph queries over a ChangeImpact used by the tree view. Pure, no vscode.
 * Edge direction (CONTRACT.md): `from` depends on `to`, so the things affected by
 * a change to X are found by walking X's incoming edges.
 */
import type { ChangeImpact, EdgeKind, ImpactEdge, ImpactNode } from "./contract";
import { ENTRY_POINT_KINDS } from "./contract";

export interface Link {
  node: ImpactNode;
  edge: ImpactEdge;
}

/** Edges shown under "Touches": things a changed member depends on, not things that depend on it. */
const DOWNSTREAM_KINDS: ReadonlySet<EdgeKind> = new Set<EdgeKind>(["calls", "uses_entity", "references_type", "di_resolves", "handles"]);

export const RELATION_LABEL: Record<EdgeKind, { up: string; down: string }> = {
  calls: { up: "calls it", down: "calls" },
  implements: { up: "implements it", down: "implements" },
  overrides: { up: "overrides it", down: "overrides" },
  di_resolves: { up: "resolved via DI", down: "DI resolves to" },
  routes_to: { up: "routes to it", down: "routes to" },
  handles: { up: "handles it", down: "handles" },
  uses_entity: { up: "uses it", down: "uses entity" },
  references_type: { up: "references it", down: "references" },
  http_calls: { up: "HTTP call", down: "calls endpoint" },
};

function compareNodes(a: ImpactNode, b: ImpactNode): number {
  const pa = a.location?.path ?? "￿";
  const pb = b.location?.path ?? "￿";
  if (pa !== pb) return pa.localeCompare(pb);
  const la = a.location?.line ?? 0;
  const lb = b.location?.line ?? 0;
  if (la !== lb) return la - lb;
  return a.name.localeCompare(b.name);
}

export class ImpactGraph {
  readonly byId = new Map<string, ImpactNode>();
  private readonly incoming = new Map<string, ImpactEdge[]>();
  private readonly outgoing = new Map<string, ImpactEdge[]>();

  constructor(readonly impact: ChangeImpact) {
    for (const n of impact.nodes) this.byId.set(n.id, n);
    for (const e of impact.edges) {
      if (!this.byId.has(e.from) || !this.byId.has(e.to)) continue;
      push(this.incoming, e.to, e);
      push(this.outgoing, e.from, e);
    }
  }

  get changed(): ImpactNode[] {
    return this.impact.nodes.filter((n) => n.change).sort(compareNodes);
  }

  get entryPoints(): ImpactNode[] {
    return this.impact.nodes.filter((n) => ENTRY_POINT_KINDS.has(n.kind)).sort(compareEntry);
  }

  get entities(): ImpactNode[] {
    return this.impact.nodes.filter((n) => n.kind === "entity").sort(compareNodes);
  }

  /** Direct dependents of a node (who is affected if it changes). */
  dependents(id: string): Link[] {
    return links(this.incoming.get(id), (e) => e.from, this.byId);
  }

  /** Direct downstream dependencies of a node (what it touches). */
  dependencies(id: string): Link[] {
    return links(
      this.outgoing.get(id)?.filter((e) => DOWNSTREAM_KINDS.has(e.kind)),
      (e) => e.to,
      this.byId,
    );
  }

  /** Entry points reachable by walking dependents from `id` (cycle safe). */
  entryPointsAffectedBy(id: string): ImpactNode[] {
    const seen = new Set<string>([id]);
    const queue = [id];
    const found: ImpactNode[] = [];
    while (queue.length > 0) {
      const cur = queue.shift()!;
      for (const { node } of this.dependents(cur)) {
        if (seen.has(node.id)) continue;
        seen.add(node.id);
        if (ENTRY_POINT_KINDS.has(node.kind)) found.push(node);
        queue.push(node.id);
      }
    }
    const self = this.byId.get(id);
    if (self && ENTRY_POINT_KINDS.has(self.kind)) found.unshift(self);
    return found.sort(compareEntry);
  }

  /** Changed nodes whose dependents reach the given entry point. */
  changesReaching(entryId: string): ImpactNode[] {
    return this.changed.filter((c) => this.entryPointsAffectedBy(c.id).some((e) => e.id === entryId));
  }
}

function compareEntry(a: ImpactNode, b: ImpactNode): number {
  const rank = (n: ImpactNode) => (n.kind === "endpoint" ? 0 : n.kind === "frontend" ? 2 : 1);
  return rank(a) - rank(b) || a.name.localeCompare(b.name);
}

function push(map: Map<string, ImpactEdge[]>, key: string, edge: ImpactEdge): void {
  const list = map.get(key);
  if (list) list.push(edge);
  else map.set(key, [edge]);
}

function links(edges: ImpactEdge[] | undefined, pick: (e: ImpactEdge) => string, byId: Map<string, ImpactNode>): Link[] {
  if (!edges) return [];
  const seen = new Set<string>();
  const out: Link[] = [];
  for (const edge of edges) {
    const node = byId.get(pick(edge));
    if (!node || seen.has(node.id)) continue;
    seen.add(node.id);
    out.push({ node, edge });
  }
  return out.sort((a, b) => compareNodes(a.node, b.node));
}

export function summaryText(impact: ChangeImpact): string {
  const s = impact.summary;
  const parts = [plural(s.changedSymbols, "changed member"), plural(s.affectedEntryPoints, "entry point"), plural(s.entities, "entity", "entities")];
  return parts.join(" · ") + (impact.truncated ? " (truncated)" : "");
}

export function plural(n: number, one: string, many = `${one}s`): string {
  return `${n} ${n === 1 ? one : many}`;
}

export function changeBadge(node: ImpactNode): string {
  const c = node.change;
  if (!c) return "";
  if (c.type === "added") return `new +${c.linesAdded}`;
  if (c.type === "removed") return `removed −${c.linesRemoved}`;
  return `+${c.linesAdded} −${c.linesRemoved}${c.signatureChanged ? " · signature" : ""}`;
}

export function shortLocation(node: ImpactNode): string {
  if (!node.location) return "";
  const file = node.location.path.split("/").pop() ?? node.location.path;
  return `${file}:${node.location.line}`;
}
