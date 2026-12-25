/**
 * Pure, deterministic top-to-bottom layout for a change-impact graph, in the order the code runs:
 * pages and endpoints at the top, then what they call, down to the database entities.
 *
 * Rows come from the longest path through the graph, so every step sits below the ones that lead to it.
 * Changed members stay where they belong in that flow and stand out by colour. No DOM access, so it is
 * unit tested directly.
 */
import { ENTRY_POINT_KINDS, type ChangeImpact, type Confidence, type EdgeKind, type ImpactEdge, type ImpactNode } from "../contract";

export type NodeRole = "frontend" | "entry" | "caller" | "changed" | "downstream" | "entity";

export interface LaidOutNode {
  id: string;
  node: ImpactNode;
  role: NodeRole;
  row: number;
  x: number;
  y: number;
  width: number;
  height: number;
}

export interface Point {
  x: number;
  y: number;
}

export interface LaidOutEdge {
  from: string;
  to: string;
  kind: EdgeKind;
  confidence: Confidence;
  /**
   * Anchor points ordered from `from` to `to`. For `shape: "spline"` the renderer joins consecutive anchors
   * with vertical-tangent cubics; long edges pass through a reserved gap in every row between, so they never
   * cross a node box. For `shape: "side"` (both ends in one row) it is a straight line between the boxes.
   */
  points: Point[];
  shape: "spline" | "side";
}

export interface GraphLayout {
  nodes: LaidOutNode[];
  edges: LaidOutEdge[];
  rows: number;
  width: number;
  height: number;
}

export const NODE_HEIGHT = 44;
const ROW_GAP = 40;
const NODE_GAP = 24;
const LANE_WIDTH = 10;
const MARGIN = 24;
const CHAR_WIDTH = 7;
const MIN_WIDTH = 96;
const MAX_WIDTH = 300;

/** What a node box shows; shared by the layout (for widths) and the renderer. */
export interface NodeText {
  title: string;
  method?: string;
  badge?: string;
  subtitle: string;
}

export function nodeText(node: ImpactNode): NodeText {
  const text: NodeText = {
    title: node.endpoint && node.kind === "endpoint" ? node.endpoint.route : node.name,
    subtitle: node.project ?? node.location?.path ?? node.kind,
  };
  const page = node.tags?.find((t) => t.startsWith("page "));
  if (page) text.subtitle = `${page.slice("page ".length)} · ${text.subtitle}`;
  if (node.tags?.includes("migration?") && node.kind === "entity") text.subtitle = `needs a migration? · ${text.subtitle}`;
  if (node.endpoint) text.method = node.endpoint.method.toUpperCase();
  if (node.change) {
    const c = node.change;
    text.badge = c.type === "added" ? "new" : c.type === "removed" ? "removed" : `+${c.linesAdded} −${c.linesRemoved}`;
    if (c.signatureChanged) text.subtitle = `◆ signature · ${text.subtitle}`;
  }
  return text;
}

/** Pixel metrics the renderer uses; widths are estimated, not measured. */
export const TITLE_CHAR = CHAR_WIDTH;
export const SUB_CHAR = 6;
export const BADGE_CHAR = 6.5;
export const PAD = 10;

export function methodWidth(method: string): number {
  return method.length * 7 + 10;
}

/** Estimated node width from its label and badges (no DOM measuring). */
export function estimateWidth(node: ImpactNode): number {
  const t = nodeText(node);
  let title = PAD * 2 + 6 + t.title.length * TITLE_CHAR;
  if (t.method) title += methodWidth(t.method) + 6;
  if (t.badge) title += t.badge.length * BADGE_CHAR + 8;
  const sub = PAD * 2 + t.subtitle.length * SUB_CHAR;
  return Math.round(Math.min(MAX_WIDTH, Math.max(MIN_WIDTH, title, sub)));
}

function compareNodes(a: ImpactNode, b: ImpactNode): number {
  return a.name < b.name ? -1 : a.name > b.name ? 1 : a.id < b.id ? -1 : a.id > b.id ? 1 : 0;
}

function append<K, V>(map: Map<K, V[]>, key: K, value: V): void {
  const list = map.get(key);
  if (list) list.push(value);
  else map.set(key, [value]);
}

/** Which way execution goes along an edge: an interface leads to its implementation, not the other way round. */
function flow(e: ImpactEdge): [string, string] {
  return e.kind === "implements" || e.kind === "overrides" ? [e.to, e.from] : [e.from, e.to];
}

function reachable(sources: Iterable<string>, next: Map<string, string[]>): Set<string> {
  const seen = new Set(sources);
  const stack = [...seen];
  while (stack.length > 0) {
    for (const n of next.get(stack.pop()!) ?? []) {
      if (!seen.has(n)) {
        seen.add(n);
        stack.push(n);
      }
    }
  }
  return seen;
}

/**
 * Leaves out what the changed code merely calls: members that didn't change and don't lead to a change.
 * Entry points, entities and everything on the way to a change stay.
 */
export function withoutHelpers(impact: ChangeImpact): { impact: ChangeImpact; hidden: number } {
  const previous = new Map<string, string[]>();
  for (const e of impact.edges) {
    const [from, to] = flow(e);
    append(previous, to, from);
  }
  const leads = reachable(impact.nodes.filter((n) => n.change).map((n) => n.id), previous);
  const nodes = impact.nodes.filter((n) => leads.has(n.id) || n.kind === "entity" || ENTRY_POINT_KINDS.has(n.kind));
  const kept = new Set(nodes.map((n) => n.id));
  // A message type tells which message its handler handles, so it stays with the handler.
  for (const e of impact.edges) {
    if (e.kind === "handles" && kept.has(e.from) && !kept.has(e.to)) {
      const message = impact.nodes.find((n) => n.id === e.to);
      if (message) {
        nodes.push(message);
        kept.add(message.id);
      }
    }
  }
  return {
    impact: { ...impact, nodes, edges: impact.edges.filter((e) => kept.has(e.from) && kept.has(e.to)) },
    hidden: impact.nodes.length - nodes.length,
  };
}

/** One place in a row: a node, or the gap a long edge passes through. */
interface Slot {
  id: string;
  node?: ImpactNode;
  width: number;
}

export function layoutImpact(impact: ChangeImpact): GraphLayout {
  const nodes = [...impact.nodes].sort(compareNodes);
  if (nodes.length === 0) return { nodes: [], edges: [], rows: 0, width: 0, height: 0 };
  const byId = new Map(nodes.map((n) => [n.id, n]));
  const edgeKey = (e: { from: string; to: string; kind: string }): string => `${e.from}\u0000${e.to}\u0000${e.kind}`;
  const edges = impact.edges
    .filter((e) => byId.has(e.from) && byId.has(e.to) && e.from !== e.to)
    .sort((p, q) => (edgeKey(p) < edgeKey(q) ? -1 : edgeKey(p) > edgeKey(q) ? 1 : 0));

  // A message type sits beside the handler that handles it instead of taking a step in the flow.
  const attachedTo = new Map<string, string>();
  for (const e of edges) {
    if (e.kind === "handles" && !byId.get(e.to)!.change && !attachedTo.has(e.to) && !attachedTo.has(e.from)) attachedTo.set(e.to, e.from);
  }
  const anchor = (id: string): string => attachedTo.get(id) ?? id;

  const row = assignRows(nodes, edges, attachedTo);
  const role = assignRoles(nodes, edges);

  // Rows of slots; an edge spanning several rows gets a lane in each one between.
  const rows: Slot[][] = Array.from({ length: Math.max(...row.values()) + 1 }, () => []);
  for (const n of nodes) {
    if (!attachedTo.has(n.id)) rows[row.get(n.id)!]!.push({ id: n.id, node: n, width: blockWidth(n.id) });
  }
  const neighbours = new Map<string, string[]>();
  const link = (a: string, b: string): void => {
    append(neighbours, a, b);
    append(neighbours, b, a);
  };
  const lanes = new Map<number, string[]>(); // edge index -> lane ids, from `from` to `to`
  edges.forEach((e, ei) => {
    const [a, b] = [anchor(e.from), anchor(e.to)];
    const [ra, rb] = [row.get(a)!, row.get(b)!];
    if (ra === rb) return;
    const step = ra < rb ? 1 : -1;
    const chain: string[] = [];
    let previous = a;
    for (let r = ra + step; r !== rb; r += step) {
      const id = `\u0000lane${ei}:${r}`;
      rows[r]!.push({ id, width: LANE_WIDTH });
      chain.push(id);
      link(previous, id);
      previous = id;
    }
    link(previous, b);
    lanes.set(ei, chain);
  });

  orderRows(rows, neighbours);
  const centre = placeRows(rows, neighbours);

  // Coordinates.
  const left = Math.min(...rows.flat().map((s) => centre.get(s.id)! - s.width / 2));
  const offset = MARGIN - left;
  const placed = new Map<string, LaidOutNode>();
  rows.forEach((slots, r) => {
    for (const s of slots) {
      if (!s.node) continue;
      let x = centre.get(s.id)! - s.width / 2 + offset;
      for (const n of [s.node, ...attachedNodes(s.id)]) {
        const width = estimateWidth(n);
        placed.set(n.id, { id: n.id, node: n, role: role.get(n.id)!, row: r, x, y: MARGIN + r * (NODE_HEIGHT + ROW_GAP), width, height: NODE_HEIGHT });
        x += width + NODE_GAP;
      }
    }
  });

  const outEdges = edges.map((e, ei): LaidOutEdge => {
    const [a, b] = [placed.get(e.from)!, placed.get(e.to)!];
    const common = { from: e.from, to: e.to, kind: e.kind, confidence: e.confidence ?? "exact" };
    if (a.row === b.row) {
      const y = a.y + NODE_HEIGHT / 2;
      const points = a.x < b.x ? [{ x: a.x + a.width, y }, { x: b.x, y }] : [{ x: a.x, y }, { x: b.x + b.width, y }];
      return { ...common, shape: "side", points };
    }
    const down = a.row < b.row;
    const points: Point[] = [{ x: a.x + a.width / 2, y: down ? a.y + a.height : a.y }];
    for (const id of lanes.get(ei) ?? []) {
      const x = centre.get(id)! + offset;
      const top = MARGIN + Number(id.slice(id.indexOf(":") + 1)) * (NODE_HEIGHT + ROW_GAP);
      points.push({ x, y: down ? top : top + NODE_HEIGHT }, { x, y: down ? top + NODE_HEIGHT : top });
    }
    points.push({ x: b.x + b.width / 2, y: down ? b.y : b.y + b.height });
    return { ...common, shape: "spline", points };
  });

  const laidOut = [...placed.values()].sort((p, q) => p.row - q.row || p.x - q.x);
  const right = Math.max(...rows.flat().map((s) => centre.get(s.id)! + s.width / 2)) + offset;
  return {
    nodes: laidOut,
    edges: outEdges,
    rows: rows.length,
    width: right + MARGIN,
    height: rows.length * (NODE_HEIGHT + ROW_GAP) - ROW_GAP + 2 * MARGIN,
  };

  function attachedNodes(id: string): ImpactNode[] {
    return nodes.filter((n) => attachedTo.get(n.id) === id);
  }

  /** A node together with the message types beside it. */
  function blockWidth(id: string): number {
    return [byId.get(id)!, ...attachedNodes(id)].reduce((w, n) => w + estimateWidth(n) + NODE_GAP, -NODE_GAP);
  }
}

/** Longest path from the top; cycles are cut where a depth-first walk runs back into itself. */
function assignRows(nodes: ImpactNode[], edges: ImpactEdge[], attachedTo: Map<string, string>): Map<string, number> {
  const next = new Map<string, string[]>();
  const hasPrevious = new Set<string>();
  for (const e of edges) {
    if (attachedTo.has(e.from) || attachedTo.has(e.to)) continue;
    const [from, to] = flow(e);
    append(next, from, to);
    hasPrevious.add(to);
  }
  const free = nodes.filter((n) => !attachedTo.has(n.id));

  const state = new Map<string, "open" | "done">();
  const forward = new Map<string, string[]>();
  const order: string[] = []; // reverse topological
  const visit = (id: string): void => {
    state.set(id, "open");
    for (const to of next.get(id) ?? []) {
      if (state.get(to) === "open") continue; // closes a cycle
      append(forward, id, to);
      if (!state.has(to)) visit(to);
    }
    state.set(id, "done");
    order.push(id);
  };
  const rank = (n: ImpactNode): number => (hasPrevious.has(n.id) ? 2 : ENTRY_POINT_KINDS.has(n.kind) ? 0 : 1);
  for (const n of [...free].sort((a, b) => rank(a) - rank(b))) if (!state.has(n.id)) visit(n.id);
  order.reverse();

  const row = new Map<string, number>(free.map((n) => [n.id, 0]));
  for (const id of order) for (const to of forward.get(id) ?? []) row.set(to, Math.max(row.get(to)!, row.get(id)! + 1));

  // Start each path right above what it leads to, not all the way at the top.
  for (const id of order) {
    const targets = forward.get(id);
    if (!hasPrevious.has(id) && targets) row.set(id, Math.min(...targets.map((t) => row.get(t)!)) - 1);
  }

  // Entities close the picture, below everything else.
  const isolated = free.filter((n) => !hasPrevious.has(n.id) && !next.has(n.id));
  const connected = free.filter((n) => !isolated.includes(n) && n.kind !== "entity");
  const last = connected.length > 0 ? Math.max(...connected.map((n) => row.get(n.id)!)) : 0;
  for (const n of free) if (n.kind === "entity") row.set(n.id, last + 1);

  // Nodes without links: changed ones join the row with the most changes, others follow the server's distance.
  const changedRows = connected.filter((n) => n.change).map((n) => row.get(n.id)!);
  const busiest = changedRows.sort((a, b) => count(changedRows, b) - count(changedRows, a) || a - b)[0] ?? 0;
  for (const n of isolated) {
    if (n.kind === "entity") continue;
    row.set(n.id, n.change ? busiest : busiest - (ENTRY_POINT_KINDS.has(n.kind) ? 100 : Math.max(1, n.distance ?? 1)));
  }

  for (const [id, to] of attachedTo) row.set(id, row.get(to)!);
  const used = [...new Set(row.values())].sort((a, b) => a - b);
  return new Map([...row].map(([id, r]) => [id, used.indexOf(r)]));
}

function count(values: number[], value: number): number {
  return values.filter((v) => v === value).length;
}

function assignRoles(nodes: ImpactNode[], edges: ImpactEdge[]): Map<string, NodeRole> {
  const previous = new Map<string, string[]>();
  const next = new Map<string, string[]>();
  for (const e of edges) {
    const [from, to] = flow(e);
    append(previous, to, from);
    append(next, from, to);
  }
  const changed = nodes.filter((n) => n.change).map((n) => n.id);
  const leads = reachable(changed, previous);
  const follows = reachable(changed, next);
  return new Map(
    nodes.map((n): [string, NodeRole] => [
      n.id,
      n.change ? "changed"
      : n.kind === "frontend" ? "frontend"
      : ENTRY_POINT_KINDS.has(n.kind) ? "entry"
      : n.kind === "entity" ? "entity"
      : !leads.has(n.id) && follows.has(n.id) ? "downstream"
      : "caller",
    ]),
  );
}

/** Reduces crossings: sorts each row by the average position of its neighbours, sweeping down and up. */
function orderRows(rows: Slot[][], neighbours: Map<string, string[]>): void {
  const position = new Map<string, number>();
  const index = (slots: Slot[]): void => {
    slots.forEach((s, i) => position.set(s.id, (i + 0.5) / slots.length));
  };
  rows.forEach(index);
  const sweep = (r: number, reference: number): void => {
    const fixed = new Set(rows[reference]!.map((s) => s.id));
    const keyed = rows[r]!.map((s, i) => {
      const at = (neighbours.get(s.id) ?? []).filter((n) => fixed.has(n)).map((n) => position.get(n)!);
      return { s, i, key: at.length > 0 ? at.reduce((a, b) => a + b, 0) / at.length : position.get(s.id)! };
    });
    rows[r] = keyed.sort((a, b) => a.key - b.key || a.i - b.i).map((k) => k.s);
    index(rows[r]);
  };
  for (let pass = 0; pass < 4; pass++) {
    for (let r = 1; r < rows.length; r++) sweep(r, r - 1);
    for (let r = rows.length - 2; r >= 0; r--) sweep(r, r + 1);
  }
}

/** Horizontal centres: pulls every slot towards its neighbours, keeping the order and the gaps. */
function placeRows(rows: Slot[][], neighbours: Map<string, string[]>): Map<string, number> {
  const centre = new Map<string, number>();
  const pack = (slots: Slot[], wanted: number[]): void => {
    const xs: number[] = [];
    slots.forEach((s, i) => {
      const min = i === 0 ? -Infinity : xs[i - 1]! + slots[i - 1]!.width / 2 + NODE_GAP + s.width / 2;
      xs.push(Math.max(wanted[i]!, min));
    });
    // Packing only pushes to the right; shift the row back so it stays centred on where it wanted to be.
    const drift = xs.reduce((sum, x, i) => sum + x - wanted[i]!, 0) / slots.length;
    slots.forEach((s, i) => centre.set(s.id, xs[i]! - drift));
  };
  for (const slots of rows) {
    const total = slots.reduce((w, s) => w + s.width + NODE_GAP, -NODE_GAP);
    let x = -total / 2;
    for (const s of slots) {
      centre.set(s.id, x + s.width / 2);
      x += s.width + NODE_GAP;
    }
  }
  const align = (r: number): void => {
    pack(rows[r]!, rows[r]!.map((s) => {
      const at = (neighbours.get(s.id) ?? []).map((n) => centre.get(n)!);
      return at.length > 0 ? at.reduce((a, b) => a + b, 0) / at.length : centre.get(s.id)!;
    }));
  };
  for (let pass = 0; pass < 6; pass++) {
    for (let r = 0; r < rows.length; r++) align(r);
    for (let r = rows.length - 1; r >= 0; r--) align(r);
  }
  return centre;
}

/** SVG path data for a laid-out edge (shared by the renderer and tests). */
export function edgePathData(e: LaidOutEdge): string {
  const p = e.points;
  let d = `M${p[0]!.x},${p[0]!.y}`;
  for (let i = 1; i < p.length; i++) {
    const to = p[i]!;
    if (e.shape === "side") {
      d += ` L${to.x},${to.y}`;
      continue;
    }
    const [c1, c2] = splineControls(p[i - 1]!, to);
    d += ` C${c1.x},${c1.y} ${c2.x},${c2.y} ${to.x},${to.y}`;
  }
  return d;
}

/** Vertical-tangent controls for one spline segment. */
export function splineControls(s: Point, t: Point): [Point, Point] {
  const dy = (t.y - s.y) / 2;
  return [{ x: s.x, y: s.y + dy }, { x: t.x, y: t.y - dy }];
}

/** Samples an edge's path (for hit tests). */
export function sampleEdge(e: LaidOutEdge, perSegment = 24): Point[] {
  const out: Point[] = [];
  for (let i = 1; i < e.points.length; i++) {
    const [a, d] = [e.points[i - 1]!, e.points[i]!];
    const [b, c] = e.shape === "side" ? [a, d] : splineControls(a, d);
    for (let k = 0; k <= perSegment; k++) {
      const t = k / perSegment;
      const u = 1 - t;
      const at = (p: number, q: number, r: number, s: number): number => u * u * u * p + 3 * u * u * t * q + 3 * u * t * t * r + t * t * t * s;
      out.push({ x: at(a.x, b.x, c.x, d.x), y: at(a.y, b.y, c.y, d.y) });
    }
  }
  return out;
}
