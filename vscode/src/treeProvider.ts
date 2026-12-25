import * as vscode from "vscode";
import type { Confidence, FileChange, ImpactNode, NodeKind } from "./contract";
import type { ImpactResult } from "./impactService";
import type { Link } from "./impactModel";
import { ImpactGraph, RELATION_LABEL, changeBadge, plural, shortLocation } from "./impactModel";

const MAX_DEPTH = 16;

export type Item =
  | { t: "group"; key: string; label: string; icon: string; description?: string; children: () => Item[]; expanded: boolean }
  | { t: "node"; key: string; node: ImpactNode; ancestors: readonly string[]; relation?: string; confidence?: Confidence; leaf?: boolean }
  | { t: "touches"; key: string; nodeId: string; ancestors: readonly string[] }
  | { t: "file"; key: string; change: FileChange; root: string }
  | { t: "message"; key: string; label: string; icon: string; tooltip?: string; command?: vscode.Command };

const KIND_ICON: Record<NodeKind, string> = {
  type: "symbol-class",
  method: "symbol-method",
  constructor: "symbol-constructor",
  property: "symbol-property",
  field: "symbol-field",
  event: "symbol-event",
  endpoint: "globe",
  handler: "symbol-event",
  hostedService: "server-process",
  entity: "database",
  frontend: "browser",
  external: "symbol-misc",
};

export function lineDelta(change: FileChange): { added: number; removed: number } {
  let added = 0;
  let removed = 0;
  for (const h of change.hunks) {
    added += h.newLines;
    removed += h.oldLines;
  }
  return { added, removed };
}

export class ImpactTreeProvider implements vscode.TreeDataProvider<Item> {
  private readonly emitter = new vscode.EventEmitter<Item | undefined>();
  readonly onDidChangeTreeData = this.emitter.event;
  private roots: Item[] = [];
  private graph: ImpactGraph | undefined;

  setResult(result: ImpactResult | undefined): void {
    this.graph = result?.kind === "impact" ? new ImpactGraph(result.impact) : undefined;
    this.roots = result ? this.buildRoots(result) : [];
    this.emitter.fire(undefined);
  }

  get currentGraph(): ImpactGraph | undefined {
    return this.graph;
  }

  getChildren(element?: Item): Item[] {
    if (!element) return this.roots;
    switch (element.t) {
      case "group":
        return element.children();
      case "node":
        return this.nodeChildren(element);
      case "touches":
        return this.touchesChildren(element);
      default:
        return [];
    }
  }

  getTreeItem(element: Item): vscode.TreeItem {
    switch (element.t) {
      case "group": {
        const item = new vscode.TreeItem(
          element.label,
          element.expanded ? vscode.TreeItemCollapsibleState.Expanded : vscode.TreeItemCollapsibleState.Collapsed,
        );
        item.id = element.key;
        item.iconPath = new vscode.ThemeIcon(element.icon);
        if (element.description) item.description = element.description;
        item.contextValue = "group";
        return item;
      }
      case "node":
        return this.nodeItem(element);
      case "touches": {
        const n = this.graph?.dependencies(element.nodeId).length ?? 0;
        const item = new vscode.TreeItem(`Touches (${n})`, vscode.TreeItemCollapsibleState.Collapsed);
        item.id = element.key;
        item.iconPath = new vscode.ThemeIcon("arrow-right");
        item.tooltip = "What this member calls or uses (callees, DI implementations, entities)";
        return item;
      }
      case "file":
        return fileItem(element);
      case "message": {
        const item = new vscode.TreeItem(element.label, vscode.TreeItemCollapsibleState.None);
        item.id = element.key;
        item.iconPath = new vscode.ThemeIcon(element.icon);
        if (element.tooltip) item.tooltip = element.tooltip;
        if (element.command) item.command = element.command;
        return item;
      }
    }
  }

  private nodeItem(el: Extract<Item, { t: "node" }>): vscode.TreeItem {
    const { node } = el;
    const hasChildren = !el.leaf && el.ancestors.length < MAX_DEPTH && this.hasNodeChildren(el);
    const item = new vscode.TreeItem(
      node.name,
      hasChildren ? vscode.TreeItemCollapsibleState.Collapsed : vscode.TreeItemCollapsibleState.None,
    );
    item.id = el.key;
    const color = node.change
      ? new vscode.ThemeColor(node.change.type === "removed" ? "gitDecoration.deletedResourceForeground" : node.change.type === "added" ? "gitDecoration.addedResourceForeground" : "gitDecoration.modifiedResourceForeground")
      : node.kind === "endpoint"
        ? new vscode.ThemeColor("charts.blue")
        : undefined;
    item.iconPath = new vscode.ThemeIcon(KIND_ICON[node.kind], color);

    const parts: string[] = [];
    if (el.relation) parts.push(el.relation + confidenceSuffix(el.confidence));
    if (node.tags?.length && !node.change) parts.push(node.tags.join(", "));
    if (node.change) parts.push(changeBadge(node));
    if (node.kind !== "endpoint" || !el.relation) {
      const loc = shortLocation(node);
      if (loc) parts.push(loc);
    }
    if (node.change && this.graph) {
      const eps = this.graph.entryPointsAffectedBy(node.id).length;
      if (eps > 0) parts.push(`→ ${plural(eps, "entry point")}`);
    }
    item.description = parts.join(" · ");
    item.tooltip = nodeTooltip(node);
    item.contextValue = node.change ? "changedNode" : "node";
    if (node.location) {
      item.command = { command: "callThread.openNode", title: "Open", arguments: [node.id] };
    }
    return item;
  }

  private hasNodeChildren(el: Extract<Item, { t: "node" }>): boolean {
    if (!this.graph) return false;
    const notAncestor = (l: Link) => !el.ancestors.includes(l.node.id) && l.node.id !== el.node.id;
    if (this.graph.dependents(el.node.id).some(notAncestor)) return true;
    return el.node.change !== undefined && el.ancestors.length === 0 && this.graph.dependencies(el.node.id).length > 0;
  }

  private nodeChildren(el: Extract<Item, { t: "node" }>): Item[] {
    const g = this.graph;
    if (!g || el.leaf || el.ancestors.length >= MAX_DEPTH) return [];
    const ancestors = [...el.ancestors, el.node.id];
    const out: Item[] = g
      .dependents(el.node.id)
      .filter((l) => !ancestors.includes(l.node.id))
      .map((l) => ({
        t: "node" as const,
        key: `${el.key}>${l.node.id}`,
        node: l.node,
        ancestors,
        relation: RELATION_LABEL[l.edge.kind].up,
        confidence: l.edge.confidence,
      }));
    if (el.node.change && el.ancestors.length === 0 && g.dependencies(el.node.id).length > 0) {
      out.push({ t: "touches", key: `${el.key}>touches`, nodeId: el.node.id, ancestors });
    }
    return out;
  }

  private touchesChildren(el: Extract<Item, { t: "touches" }>): Item[] {
    const g = this.graph;
    if (!g) return [];
    return g.dependencies(el.nodeId).map((l) => {
      // Interfaces in "Touches" name the implementation DI picks, which the server adds one hop further down.
      const impls = g.dependencies(l.node.id).filter((d) => d.edge.kind === "di_resolves").map((d) => d.node.name.split(".")[0]);
      const relation = RELATION_LABEL[l.edge.kind].down + (impls.length > 0 ? ` ⇒ ${impls.join(", ")}` : "");
      return { t: "node" as const, key: `${el.key}>${l.node.id}`, node: l.node, ancestors: el.ancestors, relation, confidence: l.edge.confidence, leaf: true };
    });
  }

  private buildRoots(result: ImpactResult): Item[] {
    switch (result.kind) {
      case "empty":
        return []; // the welcome view explains the empty state
      case "error":
        return [
          {
            t: "message",
            key: "error",
            label: result.message,
            icon: "error",
            tooltip: result.detail ? `${result.message}\n\n${result.detail}` : result.message,
            command: { command: "callThread.showLog", title: "Show Log" },
          },
          ...(result.changes ? this.fileItems(result.changes.changes, result.changes.gitRoot) : []),
        ];
      case "filesOnly":
        return [
          { t: "message", key: "fallback", label: result.reason, icon: "info", tooltip: result.reason },
          ...this.fileItems(result.changes.changes, result.changes.gitRoot),
        ];
      case "impact":
        return this.impactRoots(result);
    }
  }

  private fileItems(changes: FileChange[], root: string): Item[] {
    return changes.map((c) => ({ t: "file" as const, key: `file:${c.path}`, change: c, root }));
  }

  private impactRoots(result: Extract<ImpactResult, { kind: "impact" }>): Item[] {
    const g = this.graph!;
    const impact = result.impact;
    const roots: Item[] = [];
    if (result.source === "demo") {
      roots.push({
        t: "message",
        key: "demo",
        label: "Demo data (SampleShop), not your changes",
        icon: "beaker",
        tooltip: "Run 'CallThread: Refresh Change Impact' to analyze your own changes.",
        command: { command: "callThread.refresh", title: "Refresh" },
      });
    }
    for (const [i, w] of (impact.warnings ?? []).entries()) {
      roots.push({ t: "message", key: `warn:${i}`, label: w, icon: "warning", tooltip: w });
    }
    if (impact.truncated) {
      const hint = impact.truncationHint ?? "Raise callThread.maxNodes or depth to see more.";
      roots.push({ t: "message", key: "truncated", label: `Results truncated: ${hint}`, icon: "warning", tooltip: hint });
    }

    const changed = g.changed;
    roots.push({
      t: "group",
      key: "g:changed",
      label: `Changed (${changed.length})`,
      icon: "diff",
      expanded: true,
      children: () => changed.map((n) => ({ t: "node" as const, key: `c:${n.id}`, node: n, ancestors: [] })),
    });

    const entries = g.entryPoints;
    if (entries.length > 0) {
      roots.push({
        t: "group",
        key: "g:entry",
        label: `Entry points affected (${entries.length})`,
        icon: "globe",
        expanded: true,
        children: () =>
          entries.map((n) => ({
            t: "group" as const,
            key: `e:${n.id}`,
            label: n.name,
            icon: KIND_ICON[n.kind],
            description: entryDescription(n),
            expanded: false,
            children: () =>
              g.changesReaching(n.id).map((c) => ({
                t: "node" as const,
                key: `e:${n.id}>${c.id}`,
                node: c,
                ancestors: [n.id],
                relation: "affected by",
                leaf: true,
              })),
          })),
      });
    }

    const entities = g.entities;
    if (entities.length > 0) {
      roots.push({
        t: "group",
        key: "g:entities",
        label: `Entities (${entities.length})`,
        icon: "database",
        expanded: false,
        children: () => entities.map((n) => ({ t: "node" as const, key: `en:${n.id}`, node: n, ancestors: [], leaf: true })),
      });
    }

    const unmapped = impact.unmapped ?? [];
    if (unmapped.length > 0) {
      roots.push({
        t: "group",
        key: "g:unmapped",
        label: `Other changed files (${unmapped.length})`,
        icon: "files",
        expanded: false,
        children: () => {
          const byPath = new Map((result.changes?.changes ?? []).map((c) => [c.path, c]));
          return unmapped.map((u) => {
            const change = byPath.get(u.path);
            return change && result.changes
              ? { t: "file" as const, key: `u:${u.path}`, change, root: result.changes.gitRoot }
              : { t: "message" as const, key: `u:${u.path}`, label: u.path, icon: "file", tooltip: u.reason };
          });
        },
      });
    }
    return roots;
  }
}

function entryDescription(n: ImpactNode): string {
  const kind = n.kind === "hostedService" ? "hosted service" : n.kind === "frontend" ? (n.tags?.find((t) => t.startsWith("page ")) ?? "component") : n.kind === "handler" ? "handler" : "";
  const tags = (n.tags ?? []).filter((t) => t !== "hosted-service" && !t.startsWith("page ")).join(", ");
  return [kind, tags, n.project ?? "", shortLocation(n)].filter((s) => s.length > 0).join(" · ");
}

/** Medium links are URL matches (frontend to endpoint); high ones are inferred, e.g. a message send reaching its handler. */
function confidenceSuffix(c: Confidence | undefined): string {
  return c === "medium" ? " (URL match)" : c === "high" ? " (indirect)" : "";
}

function nodeTooltip(node: ImpactNode): vscode.MarkdownString {
  const md = new vscode.MarkdownString(undefined, true);
  md.supportThemeIcons = true;
  md.appendMarkdown(`**${escapeMd(node.name)}**`);
  if (node.change) md.appendMarkdown(`  \n$(diff) ${escapeMd(changeBadge(node))} (${node.change.type})`);
  if (node.signature) md.appendCodeblock(node.signature, "csharp");
  const meta: string[] = [];
  if (node.project) meta.push(`Project: ${escapeMd(node.project)}`);
  if (node.location) meta.push(`\`${node.location.path}:${node.location.line}\``);
  if (node.tags?.length) meta.push(node.tags.map((t) => `\`${t}\``).join(" "));
  if (meta.length > 0) md.appendMarkdown(`\n\n${meta.join("  \n")}`);
  return md;
}

function escapeMd(s: string): string {
  return s.replace(/[\\`*_{}[\]()#+\-.!|<>]/g, (c) => `\\${c}`);
}

function fileItem(el: Extract<Item, { t: "file" }>): vscode.TreeItem {
  const uri = vscode.Uri.joinPath(vscode.Uri.file(el.root), el.change.path);
  const item = new vscode.TreeItem(uri, vscode.TreeItemCollapsibleState.None);
  item.id = el.key;
  const { added, removed } = lineDelta(el.change);
  const dir = el.change.path.includes("/") ? el.change.path.slice(0, el.change.path.lastIndexOf("/")) : "";
  const status = el.change.status === "modified" ? "" : el.change.status;
  item.description = [status, `+${added} −${removed}`, dir].filter((s) => s.length > 0).join(" · ");
  if (el.change.status !== "deleted") {
    const first = el.change.hunks[0];
    const line = Math.max(0, (first?.newStart ?? 1) - 1);
    item.command = {
      command: "vscode.open",
      title: "Open",
      arguments: [uri, { selection: new vscode.Range(line, 0, line, 0) } satisfies vscode.TextDocumentShowOptions],
    };
  }
  return item;
}
