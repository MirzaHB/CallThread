import { randomBytes } from "node:crypto";
import * as vscode from "vscode";
import type { ChangeImpact } from "./contract";

type WebviewMessage = { type: "ready" } | { type: "open"; nodeId: string };

function isWebviewMessage(m: unknown): m is WebviewMessage {
  if (typeof m !== "object" || m === null) return false;
  const t = (m as { type?: unknown }).type;
  return t === "ready" || (t === "open" && typeof (m as { nodeId?: unknown }).nodeId === "string");
}

/**
 * Singleton webview panel that draws the change-impact graph (src/webview/main.ts).
 * Data sent before the webview is ready is buffered and re-sent whenever the
 * webview reloads (it is not retained while hidden).
 */
export class ImpactGraphPanel implements vscode.Disposable {
  public static readonly viewType = "callThread.impactGraph";
  private static instance: ImpactGraphPanel | undefined;

  private ready = false;
  private latest: { impact: ChangeImpact | null; message?: string } = { impact: null };
  private readonly disposables: vscode.Disposable[] = [];

  public static get current(): ImpactGraphPanel | undefined {
    return ImpactGraphPanel.instance;
  }

  /** Reveals the existing panel or creates it. `onOpenNode` runs when a node is double-clicked or activated with Enter. */
  public static show(extensionUri: vscode.Uri, onOpenNode: (nodeId: string) => void): ImpactGraphPanel {
    const existing = ImpactGraphPanel.instance;
    if (existing) {
      existing.onOpenNode = onOpenNode;
      existing.panel.reveal(vscode.ViewColumn.Beside);
      return existing;
    }
    const panel = vscode.window.createWebviewPanel(
      ImpactGraphPanel.viewType,
      "CallThread: Impact Graph",
      { viewColumn: vscode.ViewColumn.Beside, preserveFocus: false },
      {
        enableScripts: true,
        retainContextWhenHidden: false,
        localResourceRoots: [vscode.Uri.joinPath(extensionUri, "dist")],
      },
    );
    ImpactGraphPanel.instance = new ImpactGraphPanel(panel, extensionUri, onOpenNode);
    return ImpactGraphPanel.instance;
  }

  private constructor(
    private readonly panel: vscode.WebviewPanel,
    private readonly extensionUri: vscode.Uri,
    private onOpenNode: (nodeId: string) => void,
  ) {
    panel.iconPath = vscode.Uri.joinPath(extensionUri, "media", "impact.svg");
    panel.webview.html = this.html(panel.webview);
    this.disposables.push(
      panel.onDidDispose(() => {
        this.dispose();
      }),
      panel.webview.onDidReceiveMessage((m: unknown) => {
        this.onMessage(m);
      }),
      panel.onDidChangeViewState(() => {
        // A hidden webview is torn down; it posts "ready" again when shown.
        if (!panel.visible) this.ready = false;
      }),
    );
  }

  /** Shows new data (or a message when `impact` is undefined). */
  public update(impact: ChangeImpact | undefined, message?: string): void {
    this.latest = message === undefined ? { impact: impact ?? null } : { impact: impact ?? null, message };
    if (this.ready) this.post();
  }

  public dispose(): void {
    if (ImpactGraphPanel.instance === this) ImpactGraphPanel.instance = undefined;
    this.panel.dispose();
    while (this.disposables.length > 0) this.disposables.pop()?.dispose();
  }

  private onMessage(m: unknown): void {
    if (!isWebviewMessage(m)) return;
    if (m.type === "ready") {
      this.ready = true;
      this.post();
    } else {
      this.onOpenNode(m.nodeId);
    }
  }

  private post(): void {
    void this.panel.webview.postMessage({ type: "impact", ...this.latest });
  }

  private html(webview: vscode.Webview): string {
    const nonce = randomBytes(16).toString("base64");
    const script = webview.asWebviewUri(vscode.Uri.joinPath(this.extensionUri, "dist", "webview.js"));
    const csp = [
      "default-src 'none'",
      `img-src ${webview.cspSource} data:`,
      `style-src 'nonce-${nonce}'`,
      `script-src 'nonce-${nonce}'`,
    ].join("; ");
    return `<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="${csp}">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<title>Impact Graph</title>
<style nonce="${nonce}">${STYLES}</style>
</head>
<body>
<header>
  <div id="summary" aria-live="polite"></div>
  <div class="tools">
    <div id="legend" aria-label="Legend"></div>
    <button id="helpers" type="button" title="Unchanged members that the changed code calls" hidden></button>
    <button id="fit" type="button" title="Fit graph to window">Fit</button>
  </div>
</header>
<div id="notice" hidden></div>
<svg id="graph" role="group" aria-label="Change impact graph"></svg>
<script nonce="${nonce}" src="${script.toString()}"></script>
</body>
</html>`;
  }
}

const STYLES = `
:root {
  --c-changed: var(--vscode-charts-red, #e51400);
  --c-entry: var(--vscode-charts-blue, #1a85ff);
  --c-frontend: var(--vscode-charts-purple, #b180d7);
  --c-entity: var(--vscode-charts-green, #388a34);
  --c-downstream: var(--vscode-charts-orange, #d18616);
  --c-caller: var(--vscode-descriptionForeground, #888);
  --c-edge: var(--vscode-editorLineNumber-foreground, #888);
}
html, body { height: 100%; margin: 0; padding: 0; overflow: hidden; }
body {
  display: flex; flex-direction: column;
  background: var(--vscode-editor-background); color: var(--vscode-foreground);
  font-family: var(--vscode-font-family); font-size: var(--vscode-font-size);
}
header {
  display: flex; flex-wrap: wrap; gap: 8px 16px; align-items: center; justify-content: space-between;
  padding: 8px 12px; border-bottom: 1px solid var(--vscode-panel-border, transparent);
}
#summary { display: flex; flex-wrap: wrap; gap: 14px; align-items: baseline; }
.stat strong { font-size: 1.25em; margin-right: 2px; }
.stat.changed strong { color: var(--c-changed); }
.stat.entry strong { color: var(--c-entry); }
.stat.entity strong { color: var(--c-entity); }
.scope { color: var(--vscode-descriptionForeground); }
.tools { display: flex; gap: 12px; align-items: center; flex-wrap: wrap; }
#legend { display: flex; flex-wrap: wrap; gap: 10px; color: var(--vscode-descriptionForeground); font-size: 0.9em; }
.legend-item { display: inline-flex; align-items: center; gap: 4px; }
.swatch { display: inline-block; width: 10px; height: 10px; border-radius: 2px; border: 2px solid var(--c-caller); }
.swatch.role-changed { border-color: var(--c-changed); }
.swatch.role-entry { border-color: var(--c-entry); }
.swatch.role-frontend { border-color: var(--c-frontend); }
.swatch.role-entity { border-color: var(--c-entity); }
.swatch.role-downstream { border-color: var(--c-downstream); }
.swatch.dashed { width: 16px; height: 0; border-width: 2px 0 0 0; border-style: dashed; border-color: var(--c-edge); border-radius: 0; }
button {
  background: var(--vscode-button-secondaryBackground, var(--vscode-button-background));
  color: var(--vscode-button-secondaryForeground, var(--vscode-button-foreground));
  border: 1px solid var(--vscode-button-border, transparent); border-radius: 2px; padding: 3px 10px; cursor: pointer;
  font-family: inherit;
}
[hidden] { display: none !important; }
button:hover { background: var(--vscode-button-secondaryHoverBackground, var(--vscode-button-hoverBackground)); }
button:focus-visible { outline: 1px solid var(--vscode-focusBorder); outline-offset: 2px; }
#notice { padding: 4px 12px; color: var(--vscode-editorWarning-foreground, var(--vscode-foreground)); }
#notice p { margin: 4px 0; }
#graph { flex: 1; width: 100%; min-height: 0; cursor: grab; user-select: none; touch-action: none; }
#graph.panning { cursor: grabbing; }

.edge { fill: none; stroke: var(--c-edge); stroke-width: 1.4; marker-end: url(#arrow); opacity: 0.8; }
.edge.medium { stroke-dasharray: 5 4; }
.edge.kind-di_resolves, .edge.kind-implements, .edge.kind-overrides { stroke-dasharray: 2 3; }
.arrow { fill: var(--c-edge); }
.arrow-active { fill: var(--vscode-focusBorder); }
.focused .edge { opacity: 0.15; }
.focused .edge.active { opacity: 1; stroke: var(--vscode-focusBorder); stroke-width: 2; marker-end: url(#arrow-active); }

.node { cursor: pointer; }
.node .box { fill: var(--vscode-editorWidget-background, var(--vscode-editor-background)); stroke: var(--c-caller); stroke-width: 1.5; }
.node.role-changed .box { stroke: var(--c-changed); stroke-width: 2.5; }
.node.role-entry .box { stroke: var(--c-entry); stroke-width: 2; }
.node.role-frontend .box { stroke: var(--c-frontend); stroke-width: 2; }
.node.role-entity .box { stroke: var(--c-entity); stroke-width: 2; }
.node.role-downstream .box { stroke: var(--c-downstream); }
.node:hover .box, .node.selected .box { stroke-width: 3; }
.node:focus { outline: none; }
.node:focus-visible .box { stroke: var(--vscode-focusBorder); stroke-width: 3; }
.focused .node { opacity: 0.3; }
.focused .node.active { opacity: 1; }
.node text { fill: var(--vscode-foreground); font-family: var(--vscode-font-family); }
.node .name { font-size: 12px; font-weight: 600; }
.node .sub { font-size: 10.5px; fill: var(--vscode-descriptionForeground); }
.node .badge { font-size: 11px; font-weight: 600; fill: var(--c-changed); }
.node .badge.change-added { fill: var(--c-entity); }
.method { fill: var(--c-entry); }
.method.method-get { fill: var(--c-entity); }
.method.method-delete { fill: var(--c-changed); }
.method.method-put, .method.method-patch { fill: var(--c-downstream); }
.node .method-text { font-size: 9.5px; font-weight: 700; fill: var(--vscode-editor-background); }
@media (forced-colors: active) {
  .node .box { stroke: CanvasText; }
  .edge { stroke: CanvasText; }
}
`;
