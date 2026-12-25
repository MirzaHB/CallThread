/**
 * Impact graph webview. Runs in the browser sandbox; bundled to dist/webview.js.
 * Protocol (see graphPanel.ts):
 *   host -> webview  { type: "impact", impact: ChangeImpact | null, message?: string }
 *   webview -> host  { type: "ready" } | { type: "open", nodeId: string }
 * Everything is built with DOM APIs; no data is ever passed through innerHTML.
 */
import type { ChangeImpact } from "../contract";
import { BADGE_CHAR, edgePathData, layoutImpact, methodWidth, nodeText, PAD, SUB_CHAR, TITLE_CHAR, withoutHelpers, type GraphLayout, type LaidOutEdge, type LaidOutNode, type NodeRole } from "./layout";

interface VsCodeApi {
  postMessage(message: unknown): void;
  getState(): unknown;
  setState(state: unknown): void;
}
declare function acquireVsCodeApi(): VsCodeApi;

interface ViewState {
  tx: number;
  ty: number;
  scale: number;
}

interface HostMessage {
  type: "impact";
  impact: ChangeImpact | null;
  message?: string;
}

const SVG_NS = "http://www.w3.org/2000/svg";
const vscode = acquireVsCodeApi();

const summaryEl = document.getElementById("summary")!;
const noticeEl = document.getElementById("notice")!;
const svg = document.getElementById("graph") as unknown as SVGSVGElement;
const fitButton = document.getElementById("fit")!;
const helpersButton = document.getElementById("helpers")!;
const legendEl = document.getElementById("legend")!;

/** Smaller graphs show everything; larger ones start without the helpers. */
const SHOW_ALL_UP_TO = 15;
/** Below this the text is hard to read, so the graph is opened at this size and can be panned. */
const READABLE_SCALE = 0.8;

let latest: ChangeImpact | null = null;
let layout: GraphLayout | undefined;
let view: ViewState | undefined;
let showHelpers: boolean | undefined; // undefined: decide by size
readSavedState();
let viewport: SVGGElement | undefined;
let selected: string | undefined;
const upstream = new Map<string, string[]>(); // to -> from (who depends on me)
const downstream = new Map<string, string[]>(); // from -> to

function readSavedState(): void {
  const s = vscode.getState() as { view?: ViewState; showHelpers?: boolean } | undefined;
  const v = s?.view;
  if (v && Number.isFinite(v.tx) && Number.isFinite(v.ty) && Number.isFinite(v.scale)) view = v;
  if (typeof s?.showHelpers === "boolean") showHelpers = s.showHelpers;
}

function el<K extends keyof SVGElementTagNameMap>(tag: K, attrs: Record<string, string | number> = {}, parent?: Element): SVGElementTagNameMap[K] {
  const e = document.createElementNS(SVG_NS, tag);
  for (const [k, v] of Object.entries(attrs)) e.setAttribute(k, String(v));
  parent?.appendChild(e);
  return e;
}

function html<K extends keyof HTMLElementTagNameMap>(tag: K, text?: string, className?: string, parent?: Element): HTMLElementTagNameMap[K] {
  const e = document.createElement(tag);
  if (text !== undefined) e.textContent = text;
  if (className) e.className = className;
  parent?.appendChild(e);
  return e;
}

function truncate(text: string, maxChars: number): string {
  return text.length <= maxChars ? text : text.slice(0, Math.max(1, maxChars - 1)) + "…";
}

// ---------- header, legend, notice ----------

function renderSummary(impact: ChangeImpact | null, message?: string): void {
  summaryEl.replaceChildren();
  noticeEl.replaceChildren();
  noticeEl.hidden = true;
  if (!impact) {
    noticeEl.hidden = false;
    html("p", message ?? "No change impact data yet.", undefined, noticeEl);
    return;
  }
  const s = impact.summary;
  const stat = (n: number, label: string, cls: string): void => {
    const span = html("span", undefined, `stat ${cls}`, summaryEl);
    html("strong", String(n), undefined, span);
    span.append(` ${label}`);
  };
  stat(s.changedSymbols, "changed", "changed");
  stat(s.affectedEntryPoints, s.affectedEntryPoints === 1 ? "entry point" : "entry points", "entry");
  stat(s.entities, s.entities === 1 ? "entity" : "entities", "entity");
  const scope = impact.base ? `${impact.scope} vs ${impact.base.ref}` : impact.scope;
  html("span", scope, "scope", summaryEl);

  const notes: string[] = [];
  if (message) notes.push(message);
  if (impact.truncated) notes.push(`Graph truncated. ${impact.truncationHint ?? "Raise maxNodes or depth to see more."}`);
  for (const w of impact.warnings ?? []) notes.push(w);
  if (impact.unmapped && impact.unmapped.length > 0) notes.push(`${impact.unmapped.length} changed file(s) not mapped to C# symbols.`);
  if (impact.nodes.length === 0) notes.push("No C# members changed.");
  if (notes.length > 0) {
    noticeEl.hidden = false;
    for (const n of notes) html("p", n, undefined, noticeEl);
  }
}

function renderLegend(): void {
  legendEl.replaceChildren();
  const items: [NodeRole, string][] = [
    ["frontend", "Page"],
    ["entry", "Entry point"],
    ["caller", "Caller"],
    ["changed", "Changed"],
    ["downstream", "Helper"],
    ["entity", "Entity"],
  ];
  for (const [role, label] of items) {
    const item = html("span", undefined, "legend-item", legendEl);
    html("span", undefined, `swatch role-${role}`, item);
    item.append(label);
  }
  const dashed = html("span", undefined, "legend-item", legendEl);
  html("span", undefined, "swatch dashed", dashed);
  dashed.append("Matched by URL");
}

// ---------- graph ----------

function edgePath(e: LaidOutEdge): string {
  return edgePathData(e);
}

function nodeLabel(n: LaidOutNode): string {
  const node = n.node;
  const parts = [`${node.name}, ${n.role}`];
  if (node.change) parts.push(`${node.change.type}, ${node.change.linesAdded} added, ${node.change.linesRemoved} removed`);
  if (node.change?.signatureChanged) parts.push("signature changed");
  if (node.location) parts.push(`${node.location.path} line ${node.location.line}`);
  return parts.join("; ");
}

function renderNode(n: LaidOutNode, parent: SVGGElement): void {
  const node = n.node;
  const g = el("g", { class: `node role-${n.role}`, transform: `translate(${n.x},${n.y})`, tabindex: 0, role: "button", "data-id": n.id }, parent);
  g.setAttribute("aria-label", nodeLabel(n));
  const title = el("title", {}, g);
  title.textContent = [node.signature ?? node.name, node.location ? `${node.location.path}:${node.location.line}` : "", "Double-click or Enter to open"]
    .filter(Boolean)
    .join("\n");
  el("rect", { class: "box", width: n.width, height: n.height, rx: 6, ry: 6 }, g);

  const t = nodeText(node);
  let textX = PAD;
  let reserved = PAD * 2;
  if (t.method) {
    const w = methodWidth(t.method);
    el("rect", { class: `method method-${t.method.toLowerCase()}`, x: PAD - 2, y: 7, width: w, height: 15, rx: 3 }, g);
    const m = el("text", { class: "method-text", x: PAD - 2 + w / 2, y: 18, "text-anchor": "middle" }, g);
    m.textContent = t.method;
    textX = PAD + w + 4;
    reserved += w + 6;
  }
  if (t.badge) reserved += t.badge.length * BADGE_CHAR + 8;
  const nameText = el("text", { class: "name", x: textX, y: 19 }, g);
  nameText.textContent = truncate(t.title, Math.floor((n.width - reserved) / TITLE_CHAR));

  const subText = el("text", { class: "sub", x: PAD, y: 35 }, g);
  subText.textContent = truncate(t.subtitle, Math.floor((n.width - PAD * 2) / SUB_CHAR));

  if (t.badge) {
    const b = el("text", { class: `badge change-${node.change!.type}`, x: n.width - 8, y: 18, "text-anchor": "end" }, g);
    b.textContent = t.badge;
  }

  g.addEventListener("mouseenter", () => { highlight(n.id); });
  g.addEventListener("mouseleave", () => { highlight(selected); });
  g.addEventListener("focus", () => { highlight(n.id); });
  g.addEventListener("blur", () => { highlight(selected); });
  g.addEventListener("click", (ev) => {
    ev.stopPropagation();
    selected = selected === n.id ? undefined : n.id;
    highlight(selected);
  });
  g.addEventListener("dblclick", (ev) => {
    ev.stopPropagation();
    open(n.id);
  });
  g.addEventListener("keydown", (ev) => {
    if (ev.key === "Enter" || ev.key === " ") {
      ev.preventDefault();
      open(n.id);
    } else if (ev.key === "Escape") {
      selected = undefined;
      highlight(undefined);
    }
  });
}

function open(nodeId: string): void {
  vscode.postMessage({ type: "open", nodeId });
}

function collect(start: string, next: Map<string, string[]>, into: Set<string>): void {
  const stack = [start];
  while (stack.length > 0) {
    const id = stack.pop()!;
    for (const m of next.get(id) ?? []) {
      if (!into.has(m)) {
        into.add(m);
        stack.push(m);
      }
    }
  }
}

/** Highlights the node's upstream (affected) and downstream (touched) paths, dims the rest. */
function highlight(id: string | undefined): void {
  if (!viewport) return;
  const active = new Set<string>();
  if (id) {
    active.add(id);
    collect(id, upstream, active);
    collect(id, downstream, active);
  }
  viewport.classList.toggle("focused", id !== undefined);
  for (const g of viewport.querySelectorAll<SVGGElement>(".node")) {
    const nid = g.dataset.id!;
    g.classList.toggle("active", active.has(nid));
    g.classList.toggle("selected", nid === selected);
  }
  for (const p of viewport.querySelectorAll<SVGPathElement>(".edge")) {
    p.classList.toggle("active", active.has(p.dataset.from!) && active.has(p.dataset.to!));
  }
}

function renderGraph(impact: ChangeImpact | null): void {
  svg.replaceChildren();
  viewport = undefined;
  upstream.clear();
  downstream.clear();
  layout = undefined;
  helpersButton.hidden = true;
  if (!impact || impact.nodes.length === 0) return;

  const essential = withoutHelpers(impact);
  const all = showHelpers ?? impact.nodes.length <= SHOW_ALL_UP_TO;
  helpersButton.hidden = essential.hidden === 0;
  helpersButton.textContent = all ? "Hide helpers" : `Show ${essential.hidden} helper${essential.hidden === 1 ? "" : "s"}`;
  helpersButton.setAttribute("aria-pressed", String(all));
  layout = layoutImpact(all ? impact : essential.impact);

  const defs = el("defs", {}, svg);
  for (const id of ["arrow", "arrow-active"]) {
    const m = el("marker", { id, viewBox: "0 0 10 10", refX: 9, refY: 5, markerWidth: 7, markerHeight: 7, orient: "auto-start-reverse" }, defs);
    el("path", { d: "M0,0 L10,5 L0,10 z", class: id }, m);
  }

  viewport = el("g", { id: "viewport" }, svg);
  const edgeLayer = el("g", { class: "edges" }, viewport);
  for (const e of layout.edges) {
    (upstream.get(e.to) ?? upstream.set(e.to, []).get(e.to)!).push(e.from);
    (downstream.get(e.from) ?? downstream.set(e.from, []).get(e.from)!).push(e.to);
    const p = el("path", { d: edgePath(e), class: `edge kind-${e.kind}${e.confidence === "medium" ? " medium" : ""}`, "data-from": e.from, "data-to": e.to }, edgeLayer);
    const t = el("title", {}, p);
    t.textContent = `${e.kind.replace("_", " ")}${e.confidence !== "exact" ? ` (${e.confidence} confidence)` : ""}`;
  }
  const nodeLayer = el("g", { class: "nodes" }, viewport);
  for (const n of layout.nodes) renderNode(n, nodeLayer);

  if (selected && !layout.nodes.some((n) => n.id === selected)) selected = undefined;
  highlight(selected);
  if (view) applyView();
  else fit(READABLE_SCALE);
}

// ---------- pan & zoom ----------

function applyView(): void {
  if (!viewport || !view) return;
  viewport.setAttribute("transform", `translate(${view.tx},${view.ty}) scale(${view.scale})`);
}

function saveView(): void {
  vscode.setState({ view, showHelpers });
}

/** Shows the whole graph, or its top at `minScale` when it would get smaller than that. */
function fit(minScale = 0.1): void {
  if (!layout) return;
  const r = svg.getBoundingClientRect();
  const w = r.width || 800;
  const h = r.height || 600;
  const scale = Math.min(1.25, Math.max(minScale, Math.min(w / layout.width, h / layout.height)));
  view = { scale, tx: (w - layout.width * scale) / 2, ty: Math.max(0, (h - layout.height * scale) / 2) };
  applyView();
  saveView();
}

let drag: { x: number; y: number; tx: number; ty: number; id: number } | undefined;

svg.addEventListener("pointerdown", (ev) => {
  if (!view || (ev.target as Element).closest(".node")) return;
  drag = { x: ev.clientX, y: ev.clientY, tx: view.tx, ty: view.ty, id: ev.pointerId };
  svg.setPointerCapture(ev.pointerId);
  svg.classList.add("panning");
});
svg.addEventListener("pointermove", (ev) => {
  if (!drag || !view || ev.pointerId !== drag.id) return;
  view = { ...view, tx: drag.tx + ev.clientX - drag.x, ty: drag.ty + ev.clientY - drag.y };
  applyView();
});
const endDrag = (ev: PointerEvent): void => {
  if (!drag || ev.pointerId !== drag.id) return;
  drag = undefined;
  svg.classList.remove("panning");
  saveView();
};
svg.addEventListener("pointerup", endDrag);
svg.addEventListener("pointercancel", endDrag);
svg.addEventListener("click", () => {
  if (selected) {
    selected = undefined;
    highlight(undefined);
  }
});
svg.addEventListener(
  "wheel",
  (ev) => {
    if (!view) return;
    ev.preventDefault();
    const r = svg.getBoundingClientRect();
    const px = ev.clientX - r.left;
    const py = ev.clientY - r.top;
    const factor = Math.exp(-ev.deltaY * (ev.ctrlKey ? 0.01 : 0.0015));
    const scale = Math.min(3, Math.max(0.1, view.scale * factor));
    const k = scale / view.scale;
    view = { scale, tx: px - (px - view.tx) * k, ty: py - (py - view.ty) * k };
    applyView();
    saveView();
  },
  { passive: false },
);
fitButton.addEventListener("click", () => { fit(); });
helpersButton.addEventListener("click", () => {
  showHelpers = !(showHelpers ?? (latest?.nodes.length ?? 0) <= SHOW_ALL_UP_TO);
  view = undefined;
  renderGraph(latest);
  saveView();
});

// ---------- messaging ----------

window.addEventListener("message", (ev: MessageEvent<unknown>) => {
  const msg = ev.data as Partial<HostMessage> | null;
  if (msg?.type !== "impact") return;
  const impact = msg.impact ?? null;
  latest = impact;
  renderSummary(impact, msg.message);
  renderGraph(impact);
});

renderLegend();
vscode.postMessage({ type: "ready" });
