import * as path from "node:path";
import { readFile, stat } from "node:fs/promises";
import * as vscode from "vscode";
import type { ChangeImpact, Scope } from "./contract";
import { parseChangeImpact } from "./contract";
import { SCOPE_LABEL, readImpactSettings, readServerLaunch } from "./config";
import { collectChanges } from "./git";
import { ImpactGraphPanel } from "./graphPanel";
import type { ImpactResult } from "./impactService";
import { AbortedError, computeImpact } from "./impactService";
import { summaryText } from "./impactModel";
import { CallThreadServer } from "./mcpClient";
import { ImpactTreeProvider } from "./treeProvider";

const VIEW_ID = "callThread.changeImpact";
const AUTO_REFRESH_DELAY_MS = 1500;

/** The parts of the built-in git extension API we use. */
interface GitApi {
  repositories: { rootUri: vscode.Uri; state: { onDidChange: vscode.Event<void> } }[];
  onDidOpenRepository: vscode.Event<{ rootUri: vscode.Uri; state: { onDidChange: vscode.Event<void> } }>;
}

class ChangeImpactController implements vscode.Disposable {
  private readonly disposables: vscode.Disposable[] = [];
  private readonly tree = new ImpactTreeProvider();
  private readonly view: vscode.TreeView<unknown>;
  private server: CallThreadServer | undefined;
  private serverCwd: string | undefined;
  private refreshAbort: AbortController | undefined;
  private debounce: NodeJS.Timeout | undefined;
  private dirty = true;
  private result: ImpactResult | undefined;
  private demoOnce = false;

  constructor(
    private readonly context: vscode.ExtensionContext,
    private readonly log: vscode.LogOutputChannel,
  ) {
    this.view = vscode.window.createTreeView(VIEW_ID, { treeDataProvider: this.tree, showCollapseAll: true });
    this.disposables.push(
      this.view,
      this.view.onDidChangeVisibility((e) => {
        if (e.visible && this.dirty) void this.refresh();
      }),
      vscode.commands.registerCommand("callThread.refresh", () => this.refresh()),
      vscode.commands.registerCommand("callThread.showDemo", () => {
        this.demoOnce = true;
        return this.refresh();
      }),
      vscode.commands.registerCommand("callThread.openGraph", () => {
        this.openGraph();
      }),
      vscode.commands.registerCommand("callThread.selectScope", () => this.selectScope()),
      vscode.commands.registerCommand("callThread.restartServer", async () => {
        await this.disposeServer();
        await this.refresh();
      }),
      vscode.commands.registerCommand("callThread.showLog", () => {
        this.log.show();
      }),
      vscode.commands.registerCommand("callThread.openNode", (id: unknown) => typeof id === "string" ? this.openNode(id) : undefined),
      vscode.workspace.onDidChangeConfiguration(async (e) => {
        if (!e.affectsConfiguration("callThread")) return;
        if (e.affectsConfiguration("callThread.server")) await this.disposeServer();
        this.updateDescription();
        void this.refresh();
      }),
      vscode.workspace.onDidSaveTextDocument((doc) => {
        if (doc.uri.scheme === "file") this.scheduleRefresh();
      }),
      vscode.workspace.onDidChangeWorkspaceFolders(async () => {
        await this.disposeServer();
        void this.refresh();
      }),
    );
    this.hookGit();
    this.updateDescription();
    if (this.view.visible) void this.refresh();
  }

  private get config(): vscode.WorkspaceConfiguration {
    return vscode.workspace.getConfiguration("callThread");
  }

  private get folder(): vscode.WorkspaceFolder | undefined {
    const active = vscode.window.activeTextEditor?.document.uri;
    const fromActive = active ? vscode.workspace.getWorkspaceFolder(active) : undefined;
    return fromActive ?? vscode.workspace.workspaceFolders?.[0];
  }

  private hookGit(): void {
    const ext = vscode.extensions.getExtension<{ getAPI(v: 1): GitApi }>("vscode.git");
    if (!ext) return;
    const attach = (api: GitApi) => {
      const watch = (repo: GitApi["repositories"][number]) => {
        this.disposables.push(
          repo.state.onDidChange(() => {
            this.scheduleRefresh();
          }),
        );
      };
      api.repositories.forEach(watch);
      this.disposables.push(api.onDidOpenRepository(watch));
    };
    try {
      if (ext.isActive) attach(ext.exports.getAPI(1));
      else {
        ext.activate().then(
          (e) => {
            attach(e.getAPI(1));
          },
          (err: unknown) => {
            this.log.warn(`git extension unavailable: ${String(err)}`);
          },
        );
      }
    } catch (err) {
      this.log.warn(`git extension unavailable: ${String(err)}`);
    }
  }

  private scheduleRefresh(): void {
    if (this.config.get<boolean>("autoRefresh") === false) return;
    this.dirty = true;
    if (!this.view.visible) return; // refreshed when the view becomes visible
    clearTimeout(this.debounce);
    this.debounce = setTimeout(() => void this.refresh(), AUTO_REFRESH_DELAY_MS);
  }

  private getServer(cwd: string): CallThreadServer {
    if (this.server && this.serverCwd !== cwd) {
      void this.disposeServer();
    }
    if (!this.server) {
      this.serverCwd = cwd;
      const launch = readServerLaunch(this.config, cwd);
      const server = new CallThreadServer({
        ...launch,
        cwd,
        log: (l) => {
          this.log.info(l);
        },
        clientVersion: extensionVersion(this.context),
      });
      server.onDidClose(() => {
        if (this.server === server) this.server = undefined;
      });
      this.server = server;
    }
    return this.server;
  }

  private async disposeServer(): Promise<void> {
    const s = this.server;
    this.server = undefined;
    await s?.dispose();
  }

  private loadDemo = async (): Promise<ChangeImpact> => {
    const file = vscode.Uri.joinPath(this.context.extensionUri, "fixtures", "sample-impact.json").fsPath;
    return parseChangeImpact(JSON.parse(await readFile(file, "utf8")));
  };

  async refresh(): Promise<void> {
    clearTimeout(this.debounce);
    this.refreshAbort?.abort();
    const abort = new AbortController();
    this.refreshAbort = abort;
    this.dirty = false;

    const settings = readImpactSettings(this.config);
    if (this.demoOnce) {
      settings.dataSource = "demo";
      this.demoOnce = false;
    }
    const folder = this.folder;
    if (!folder && settings.dataSource !== "demo") {
      this.setResult({ kind: "error", message: "Open a folder that contains a C# solution" });
      return;
    }
    const cwd = folder?.uri.fsPath ?? "";

    await vscode.window.withProgress({ location: { viewId: VIEW_ID } }, async () => {
      this.view.message = settings.dataSource === "demo" ? undefined : `Analyzing ${SCOPE_LABEL[settings.scope].toLowerCase()}…`;
      try {
        const result = await computeImpact(
          settings,
          {
            collect: (scope, baseRef) => collectChanges(cwd, { scope, baseRef }),
            server: () => this.getServer(cwd),
            loadDemo: this.loadDemo,
          },
          abort.signal,
        );
        if (abort.signal.aborted) return;
        this.setResult(result);
      } catch (err) {
        if (err instanceof AbortedError || abort.signal.aborted) return;
        this.log.error(err instanceof Error ? err : String(err));
        this.setResult({ kind: "error", message: err instanceof Error ? err.message : String(err) });
      } finally {
        if (this.refreshAbort === abort) this.view.message = undefined;
      }
    });
  }

  private setResult(result: ImpactResult): void {
    this.result = result;
    if (result.kind === "error") this.log.warn(result.detail ? `${result.message}\n${result.detail}` : result.message);
    this.tree.setResult(result);
    this.updateDescription();
    if (result.kind === "impact") {
      const n = result.impact.summary.changedSymbols;
      this.view.badge = n > 0 ? { value: n, tooltip: summaryText(result.impact) } : undefined;
    } else {
      this.view.badge = undefined;
    }
    this.pushToGraph();
  }

  private updateDescription(): void {
    const scope = readImpactSettings(this.config).scope;
    const r = this.result;
    if (r?.kind === "impact" && r.source === "demo") this.view.description = "Demo";
    else if (r?.kind === "impact") this.view.description = `${SCOPE_LABEL[scope]} · ${summaryText(r.impact)}`;
    else this.view.description = SCOPE_LABEL[scope];
  }

  private openGraph(): void {
    ImpactGraphPanel.show(this.context.extensionUri, (id) => void this.openNode(id));
    this.pushToGraph();
    if (!this.result) void this.refresh();
  }

  private pushToGraph(): void {
    const panel = ImpactGraphPanel.current;
    if (!panel) return;
    const r = this.result;
    if (!r) panel.update(undefined, "Analyzing…");
    else if (r.kind === "impact") panel.update(r.impact, r.source === "demo" ? "Demo data (SampleShop), not your changes" : undefined);
    else if (r.kind === "empty") panel.update(undefined, "No pending changes.");
    else if (r.kind === "filesOnly") panel.update(undefined, `${r.reason}. See the Change Impact view for the changed files.`);
    else panel.update(undefined, r.message);
  }

  private async selectScope(): Promise<void> {
    const current = readImpactSettings(this.config).scope;
    const items: (vscode.QuickPickItem & { scope: Scope })[] = [
      { scope: "working", label: SCOPE_LABEL.working, description: "staged + unstaged vs HEAD" },
      { scope: "staged", label: SCOPE_LABEL.staged, description: "what the next commit contains" },
      { scope: "branch", label: SCOPE_LABEL.branch, description: "what a push or pull request contains" },
    ];
    for (const i of items) if (i.scope === current) i.picked = true;
    const pick = await vscode.window.showQuickPick(items, { title: "Analyze which changes?", placeHolder: SCOPE_LABEL[current] });
    if (!pick || pick.scope === current) return;
    const target = vscode.workspace.workspaceFolders ? vscode.ConfigurationTarget.Workspace : vscode.ConfigurationTarget.Global;
    await this.config.update("scope", pick.scope, target); // the configuration listener refreshes
  }

  private async openNode(id: string): Promise<void> {
    const r = this.result;
    if (r?.kind !== "impact") return;
    const node = r.impact.nodes.find((n) => n.id === id);
    if (!node?.location) return;
    const candidates = [path.resolve(r.impact.solutionRoot, node.location.path)];
    // Demo data and servers running elsewhere use roots that may not exist here; try the workspace too.
    const folder = this.folder?.uri.fsPath;
    if (folder) candidates.push(path.resolve(folder, node.location.path));
    for (const file of candidates) {
      try {
        if (!(await stat(file)).isFile()) continue;
      } catch {
        continue;
      }
      const line = Math.max(0, node.location.line - 1);
      await vscode.window.showTextDocument(vscode.Uri.file(file), { selection: new vscode.Range(line, 0, line, 0), preview: true });
      return;
    }
    void vscode.window.showInformationMessage(
      r.source === "demo" ? `${node.location.path} is part of the demo data, not this workspace.` : `File not found: ${node.location.path}`,
    );
  }

  dispose(): void {
    clearTimeout(this.debounce);
    this.refreshAbort?.abort();
    void this.disposeServer();
    for (const d of this.disposables) d.dispose();
  }
}

function extensionVersion(context: vscode.ExtensionContext): string {
  const v = (context.extension.packageJSON as { version?: unknown }).version;
  return typeof v === "string" ? v : "0.0.0";
}

export function activate(context: vscode.ExtensionContext): void {
  const log = vscode.window.createOutputChannel("CallThread", { log: true });
  context.subscriptions.push(log, new ChangeImpactController(context, log));
}

export function deactivate(): void {
  // Disposables registered on the context (including the server process) are cleaned up by VS Code.
}
