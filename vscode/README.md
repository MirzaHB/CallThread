# CallThread Change Impact for VS Code

See how your pending C# changes ripple through the codebase before you push.

The **Change Impact** view sits in the Source Control sidebar. For the changes you're
about to commit or push it lists:

- **Changed members**: the methods, properties and types your diff touches, with `+/−` line counts and a marker when a public signature changed.
- **Who is affected**: expand a changed member to walk its callers (through interfaces and DI) up to the entry points that reach it.
- **Entry points affected**: pages, API endpoints, hosted services and handlers that can reach a change, across services.
- **Entities**: EF Core entities the changes touch.
- **Other changed files**: changed files with no C# symbols (config, TypeScript, …).

`CallThread: Open Impact Graph` shows the same data as an interactive graph that reads from top
to bottom in the order the code runs: pages and endpoints first, changed members in red,
database entities last. Click a node to follow its path, double-click it to open the code.

![The impact graph of a pull request that adds a gift message at checkout](https://raw.githubusercontent.com/MirzaHB/CallThread/main/docs/images/change-impact.png)

All of this comes from the CallThread engine (the C# compiler's semantic model), so it
is exact rather than text matching. Frontend links matched by URL are marked as such.

## Requirements

- The [.NET 10 SDK](https://dotnet.microsoft.com/download).
- A C# solution in a git repository, that restores (`dotnet restore`).
- A CallThread server with the `change_impact` tool. Without
  it the view lists your changed files and says why. `CallThread: Show Demo Data`
  shows the full view on sample data.
- Until CallThread is published on NuGet, point the extension at a local build (see below).

## Choosing which changes to analyze

Use the compare button in the view title, or the `callThread.scope` setting:

| Scope | What it analyzes |
| --- | --- |
| Uncommitted changes (default) | staged + unstaged changes and new files, vs `HEAD` |
| Staged changes | what the next commit contains |
| Branch vs base | everything a push or pull request would contain, vs the merge base with `callThread.baseRef` (default: the upstream branch, else `origin/HEAD`, else `main`) |

The view refreshes when you save a file or the git state changes (`callThread.autoRefresh`),
and only while it is visible.

## Server settings

By default the extension starts `dnx CallThread --yes -- --solution ${workspaceFolder}`,
which downloads the server from NuGet on first use. To run a local build instead:

```jsonc
"callThread.server.command": "dotnet",
"callThread.server.args": ["run", "--project", "/path/to/CallThread/src/CallThread.Server", "--no-build", "--", "--solution", "${workspaceFolder}"]
```

`${workspaceFolder}` and `${env:NAME}` are expanded. Server logs are in the
**CallThread** output channel (`CallThread: Show Log`).

| Setting | Default | |
| --- | --- | --- |
| `callThread.dataSource` | `auto` | `auto`: server when it supports `change_impact`, else changed files only. `server`: server or error. `demo`: bundled sample data. |
| `callThread.depth` | `4` | Caller hops walked up from each changed member |
| `callThread.maxNodes` | `200` | Node budget for the graph |
| `callThread.includeTests` | `false` | Include callers in test projects |
| `callThread.requestTimeoutSeconds` | `120` | Per request; the first one also waits for the solution to load |

## How it works

1. The extension runs `git diff --unified=0` for the chosen scope (plus untracked files) to get changed line ranges.
2. It starts the CallThread MCP server over stdio (once, reused) and calls `change_impact` with those ranges.
3. The server maps ranges to symbols and walks the call graph; the response format is specified in [CONTRACT.md](CONTRACT.md).

## Development

```bash
npm install
npm run check      # typecheck + lint + tests
npm run build      # bundle to dist/
npm run package    # check, production build, dist/callthread-change-impact.vsix
```

End-to-end tests against a real server and the SampleShop fixture are opt-in:

```bash
dotnet build ../src/CallThread.Server
CALLTHREAD_SERVER_DLL=$PWD/../src/CallThread.Server/bin/Debug/net10.0/callthread.dll \
CALLTHREAD_SAMPLESHOP=$PWD/../tests/fixtures/SampleShop npx vitest run test/e2e.test.ts
```

Press F5 in VS Code with this folder open to launch an Extension Development Host
(see `.vscode/launch.json`). Tests run with vitest and need `git` on PATH; the MCP
client tests launch a fake server (`test/fixtures/fakeServer.mjs`).

| Path | |
| --- | --- |
| `src/contract.ts` | `change_impact` types and runtime validation (mirrors CONTRACT.md) |
| `src/git.ts`, `src/diff.ts` | collecting and parsing changes |
| `src/mcpClient.ts` | MCP stdio client for the server |
| `src/impactService.ts` | picks server, git-only fallback or demo data |
| `src/impactModel.ts`, `src/treeProvider.ts` | the Change Impact tree |
| `src/graphPanel.ts`, `src/webview/` | the impact graph webview (layout + SVG renderer) |
