/**
 * Pure, deterministic left-to-right layered layout for a change-impact graph.
 *
 * Columns, left to right:
 *   frontend call sites · entry points (endpoints, handlers, hosted services)
 *   · callers (farthest first) · CHANGED · downstream (callees, DI impls) · entities
 *
 * Layers come from the graph: a BFS over incoming edges from the changed nodes
 * for the left side ("who is affected") and over outgoing edges for the right
 * side ("what the change touches"). `distance` is only used for nodes the walk
 * does not reach. No DOM access, so it is unit tested directly.
 */
import { ENTRY_POINT_KINDS, type ChangeImpact, type Confidence, type EdgeKind, type ImpactNode } from "../contract";

export type NodeRole = "frontend" | "entry" | "caller" | "changed" | "downstream" | "entity";

export interface LaidOutNode {
  id: string;
  node: ImpactNode;
  role: NodeRole;
  column: number;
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
   * Anchor points ordered from `from` to `to`. For `shape: "spline"` the renderer joins
   * consecutive anchors with horizontal-tangent cubics; long edges pass through one
   * reserved slot per intermediate column, so they never cross a node box.
   * For `shape: "loop"` (both ends in one column) the four points are a single cubic
   * (start, control, control, end) bulging outside the column.
   */
  points: Point[];
  shape: "spline" | "loop";
}

export interface LaidOutColumn {
  index: number;
  x: number;
  width: number;
  role: NodeRole;
}

export interface GraphLayout {
  nodes: LaidOutNode[];
  edges: LaidOutEdge[];
  columns: LaidOutColumn[];
  width: number;
  height: number;
}

export const NODE_HEIGHT = 44;
const ROW_GAP = 16;
const COLUMN_GAP = 90;
const VIRTUAL_HEIGHT = 6;
const LOOP_LANE = 24;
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
  let title = PAD * 2 + t.title.length * TITLE_CHAR;
  if (t.method) title += methodWidth(t.method) + 6;
  if (t.badge) title += t.badge.length * BADGE_CHAR + 8;
  const sub = PAD * 2 + t.subtitle.length * SUB_CHAR;
  return Math.round(Math.min(MAX_WIDTH, Math.max(MIN_WIDTH, title, sub)));
}

function compareNodes(a: ImpactNode, b: ImpactNode): number {
  return a.name < b.name ? -1 : a.name > b.name ? 1 : a.id < b.id ? -1 : a.id > b.id ? 1 : 0;
}

/** Multi-source BFS; returns hop count from the nearest source. */
function bfs(sources: string[], next: Map<string, string[]>, blocked: Set<string>): Map<string, number> {
  const dist = new Map<string, number>();
  let frontier = [...sources];
  for (const s of frontier) dist.set(s, 0);
  let hop = 0;
  while (frontier.length > 0) {
    hop++;
    const following: string[] = [];
    for (const id of frontier) {
      for (const n of next.get(id) ?? []) {
        if (dist.has(n) || blocked.has(n)) continue;
        dist.set(n, hop);
        following.push(n);
      }
    }
    frontier = following;
  }
  return dist;
}

export function layoutImpact(impact: ChangeImpact): GraphLayout {
  const nodes = [...impact.nodes].sort(compareNodes);
  const byId = new Map(nodes.map((n) => [n.id, n]));
  const edgeKey = (e: { from: string; to: string; kind: string }): string => `${e.from}\u0000${e.to}\u0000${e.kind}`;
  const edges = impact.edges
    .filter((e) => byId.has(e.from) && byId.has(e.to) && e.from !== e.to)
    .sort((p, q) => (edgeKey(p) < edgeKey(q) ? -1 : edgeKey(p) > edgeKey(q) ? 1 : 0));

  const incoming = new Map<string, string[]>(); // to -> [from]
  const outgoing = new Map<string, string[]>(); // from -> [to]
  for (const e of edges) {
    (incoming.get(e.to) ?? incoming.set(e.to, []).get(e.to)!).push(e.from);
    (outgoing.get(e.from) ?? outgoing.set(e.from, []).get(e.from)!).push(e.to);
  }

  const changed = nodes.filter((n) => n.change).map((n) => n.id);
  const changedSet = new Set(changed);
  const left = bfs(changed, incoming, new Set());
  const right = bfs(changed, outgoing, new Set());

  // Signed layer: negative = left of the changed column, positive = right.
  const layer = new Map<string, number>();
  const role = new Map<string, NodeRole>();
  for (const n of nodes) {
    if (changedSet.has(n.id)) {
      layer.set(n.id, 0);
      role.set(n.id, "changed");
    } else if (n.kind === "frontend") {
      role.set(n.id, "frontend");
    } else if (ENTRY_POINT_KINDS.has(n.kind)) {
      role.set(n.id, "entry");
    } else if (n.kind === "entity") {
      role.set(n.id, "entity");
    } else if (left.has(n.id)) {
      layer.set(n.id, -left.get(n.id)!);
      role.set(n.id, "caller");
    } else if (right.has(n.id)) {
      layer.set(n.id, right.get(n.id)!);
      role.set(n.id, "downstream");
    } else {
      // Not reachable from a change: fall back to the server's distance hint.
      const d = Math.max(1, n.distance ?? 1);
      layer.set(n.id, -d);
      role.set(n.id, "caller");
    }
  }

  // Pinned columns: entry points left of every caller, frontends left of those,
  // entities right of every downstream node.
  let minLayer = 0;
  let maxLayer = 0;
  for (const v of layer.values()) {
    minLayer = Math.min(minLayer, v);
    maxLayer = Math.max(maxLayer, v);
  }
  const hasEntry = nodes.some((n) => role.get(n.id) === "entry");
  const entryLayer = minLayer - 1;
  const frontendLayer = hasEntry ? entryLayer - 1 : entryLayer;
  const entityLayer = maxLayer + 1;
  for (const n of nodes) {
    const r = role.get(n.id);
    if (r === "entry") layer.set(n.id, entryLayer);
    else if (r === "frontend") layer.set(n.id, frontendLayer);
    else if (r === "entity") layer.set(n.id, entityLayer);
  }

  // A message/request type handled by a handler sits next to that handler
  // instead of in a caller column between unrelated nodes.
  const attachedTo = new Map<string, string>();
  for (const e of edges) {
    if (e.kind !== "handles" || changedSet.has(e.to) || attachedTo.has(e.to)) continue;
    const r = role.get(e.to);
    if (r === "caller" || r === "downstream") {
      attachedTo.set(e.to, e.from);
      layer.set(e.to, layer.get(e.from)!);
    }
  }

  // Group into columns (only non-empty layers, in left-to-right order).
  const layerValues = [...new Set(layer.values())].sort((a, b) => a - b);
  const columnOf = new Map(layerValues.map((v, i) => [v, i]));
  const colIndex = (id: string): number => columnOf.get(layer.get(id)!)!;
  const center = columnOf.get(0) ?? 0;

  // Column slots: real nodes plus one virtual slot per intermediate column for long edges.
  interface Slot {
    id: string;
    node?: ImpactNode;
    height: number;
  }
  const columns: Slot[][] = layerValues.map(() => []);
  for (const n of nodes) {
    if (!attachedTo.has(n.id)) columns[colIndex(n.id)]!.push({ id: n.id, node: n, height: NODE_HEIGHT });
  }
  const neighbours = new Map<string, string[]>();
  const link = (a: string, b: string): void => {
    (neighbours.get(a) ?? neighbours.set(a, []).get(a)!).push(b);
    (neighbours.get(b) ?? neighbours.set(b, []).get(b)!).push(a);
  };
  const chains = new Map<number, string[]>(); // edge index -> virtual slot ids, from `from` to `to`
  edges.forEach((e, ei) => {
    const ca = colIndex(e.from);
    const cb = colIndex(e.to);
    if (Math.abs(ca - cb) <= 1) {
      link(attachedTo.get(e.from) ?? e.from, attachedTo.get(e.to) ?? e.to);
      return;
    }
    const step = ca < cb ? 1 : -1;
    const chain: string[] = [];
    let prev = attachedTo.get(e.from) ?? e.from;
    for (let c = ca + step; c !== cb; c += step) {
      const id = `\u0000v${ei}:${c}`;
      columns[c]!.push({ id, height: VIRTUAL_HEIGHT });
      chain.push(id);
      link(prev, id);
      prev = id;
    }
    link(prev, attachedTo.get(e.to) ?? e.to);
    chains.set(ei, chain);
  });

  // Crossing reduction: barycenter sweeps outward from the changed column, then back.
  const position = new Map<string, number>();
  const indexColumn = (col: Slot[]): void => {
    col.forEach((n, i) => position.set(n.id, i));
  };
  columns.forEach(indexColumn);

  const reorder = (ci: number, refCi: number): void => {
    const col = columns[ci];
    const ref = columns[refCi];
    if (!col || !ref) return;
    const refIds = new Set(ref.map((n) => n.id));
    const keyed = col.map((n, i) => {
      const ps = (neighbours.get(n.id) ?? []).filter((m) => refIds.has(m)).map((m) => position.get(m)!);
      const bary = ps.length > 0 ? ps.reduce((a, b) => a + b, 0) / ps.length : i;
      return { n, bary, i };
    });
    keyed.sort((a, b) => a.bary - b.bary || a.i - b.i);
    columns[ci] = keyed.map((k) => k.n);
    indexColumn(columns[ci]);
  };
  for (let pass = 0; pass < 3; pass++) {
    for (let ci = center - 1; ci >= 0; ci--) reorder(ci, ci + 1);
    for (let ci = center + 1; ci < columns.length; ci++) reorder(ci, ci - 1);
    if (center > 0) reorder(center, center - 1);
    else if (center + 1 < columns.length) reorder(center, center + 1);
  }

  // Attached nodes go directly below their anchor (in name order when several share one).
  for (const [id, anchor] of [...attachedTo].sort((a, b) => compareNodes(byId.get(b[0])!, byId.get(a[0])!))) {
    const col = columns[colIndex(id)]!;
    const at = col.findIndex((sl) => sl.id === anchor);
    col.splice(at + 1, 0, { id, node: byId.get(id)!, height: NODE_HEIGHT });
  }

  // Coordinates.
  const colWidths = columns.map((col) => Math.max(MIN_WIDTH, ...col.filter((sl) => sl.node).map((sl) => estimateWidth(sl.node!))));
  const colHeights = columns.map((col) => col.reduce((h, sl) => h + sl.height, 0) + Math.max(0, col.length - 1) * ROW_GAP);
  const contentHeight = Math.max(NODE_HEIGHT, ...colHeights);
  const placed = new Map<string, LaidOutNode>();
  const virtualY = new Map<string, number>(); // virtual slot id -> centre y
  const outColumns: LaidOutColumn[] = [];
  let x = MARGIN;
  columns.forEach((col, ci) => {
    const w = colWidths[ci]!;
    let y = MARGIN + (contentHeight - colHeights[ci]!) / 2;
    for (const sl of col) {
      if (sl.node) {
        const width = estimateWidth(sl.node);
        placed.set(sl.id, { id: sl.id, node: sl.node, role: role.get(sl.id)!, column: ci, x: x + (w - width) / 2, y, width, height: NODE_HEIGHT });
      } else {
        virtualY.set(sl.id, y + sl.height / 2);
      }
      y += sl.height + ROW_GAP;
    }
    const first = col.find((sl) => sl.node);
    outColumns.push({ index: ci, x, width: w, role: first ? role.get(first.id)! : "caller" });
    x += w + COLUMN_GAP;
  });

  const outEdges: LaidOutEdge[] = [];
  edges.forEach((e, ei) => {
    const a = placed.get(e.from)!;
    const b = placed.get(e.to)!;
    const confidence = e.confidence ?? "exact";
    if (a.column === b.column) {
      outEdges.push({ from: e.from, to: e.to, kind: e.kind, confidence, shape: "loop", points: loop(a, b, outColumns[a.column]!) });
      return;
    }
    const forward = a.column < b.column;
    const points: Point[] = [{ x: forward ? a.x + a.width : a.x, y: a.y + a.height / 2 }];
    for (const vid of chains.get(ei) ?? []) {
      const c = outColumns[Number(vid.slice(vid.indexOf(":") + 1))]!;
      const vy = virtualY.get(vid)!;
      // Cross the column horizontally inside the reserved slot.
      points.push({ x: forward ? c.x : c.x + c.width, y: vy }, { x: forward ? c.x + c.width : c.x, y: vy });
    }
    points.push({ x: forward ? b.x : b.x + b.width, y: b.y + b.height / 2 });
    outEdges.push({ from: e.from, to: e.to, kind: e.kind, confidence, shape: "spline", points });
  });
  outEdges.sort((p, q) => (p.from + "\u0000" + p.to + p.kind < q.from + "\u0000" + q.to + q.kind ? -1 : 1));

  const laidOut = [...placed.values()].sort((p, q) => p.column - q.column || p.y - q.y);
  return {
    nodes: laidOut,
    edges: outEdges,
    columns: outColumns,
    width: Math.max(0, x - COLUMN_GAP) + MARGIN,
    height: contentHeight + 2 * MARGIN,
  };
}

/** Both ends in one column: out of the right edges to a lane just outside the column, down, and back. */
function loop(a: LaidOutNode, b: LaidOutNode, col: LaidOutColumn): Point[] {
  const ay = a.y + a.height / 2;
  const by = b.y + b.height / 2;
  const lane = col.x + col.width + LOOP_LANE;
  return [{ x: a.x + a.width, y: ay }, { x: lane, y: ay }, { x: lane, y: by }, { x: b.x + b.width, y: by }];
}

/** SVG path data for a laid-out edge (shared by the renderer and tests). */
export function edgePathData(e: LaidOutEdge): string {
  const p = e.points;
  if (e.shape === "loop") {
    const [s, l1, l2, t] = [p[0]!, p[1]!, p[2]!, p[3]!];
    const dir = Math.sign(l2.y - l1.y) || 1;
    const r = Math.min(8, Math.abs(l2.y - l1.y) / 2);
    return `M${s.x},${s.y} L${l1.x - r},${l1.y} Q${l1.x},${l1.y} ${l1.x},${l1.y + dir * r} L${l2.x},${l2.y - dir * r} Q${l2.x},${l2.y} ${l2.x - r},${l2.y} L${t.x},${t.y}`;
  }
  let d = `M${p[0]!.x},${p[0]!.y}`;
  for (let i = 1; i < p.length; i++) {
    const [c1, c2] = splineControls(p[i - 1]!, p[i]!);
    d += ` C${c1.x},${c1.y} ${c2.x},${c2.y} ${p[i]!.x},${p[i]!.y}`;
  }
  return d;
}

/** Horizontal-tangent controls for one spline segment. */
export function splineControls(s: Point, t: Point): [Point, Point] {
  const dx = (t.x - s.x) / 2;
  return [{ x: s.x + dx, y: s.y }, { x: t.x - dx, y: t.y }];
}

/** Samples an edge's path (for hit tests). */
export function sampleEdge(e: LaidOutEdge, perSegment = 24): Point[] {
  const p = e.points;
  if (e.shape === "loop") {
    // Polyline (the rounded corners stay inside it).
    const out: Point[] = [];
    for (let i = 1; i < p.length; i++) {
      const s = p[i - 1]!;
      const t = p[i]!;
      for (let k = 0; k <= perSegment; k++) out.push({ x: s.x + ((t.x - s.x) * k) / perSegment, y: s.y + ((t.y - s.y) * k) / perSegment });
    }
    return out;
  }
  const segs: [Point, Point, Point, Point][] = p.slice(1).map((t, i) => {
          const s = p[i]!;
          const [c1, c2] = splineControls(s, t);
          return [s, c1, c2, t];
        });
  const out: Point[] = [];
  for (const [a, b, c, d] of segs) {
    for (let k = 0; k <= perSegment; k++) {
      const t = k / perSegment;
      const u = 1 - t;
      out.push({
        x: u * u * u * a.x + 3 * u * u * t * b.x + 3 * u * t * t * c.x + t * t * t * d.x,
        y: u * u * u * a.y + 3 * u * u * t * b.y + 3 * u * t * t * c.y + t * t * t * d.y,
      });
    }
  }
  return out;
}
