# CallThread

**Find every caller of a C# method, exactly.** A local [MCP](https://modelcontextprotocol.io) server that gives Claude (or any MCP client) the C# compiler's answer to "who calls `OrderService.PlaceAsync`?", "what does this rename touch?" and "which user actions reach this code?", including calls through interfaces that text search easily misses.

- **Exact:** answers come from the compiler's semantic model, so there are no false matches from grep and no missed calls made through interfaces.
- **Small:** results are compact text with a size limit, `path:line` locations and stable symbol ids for follow-up calls.
- **Local and read-only:** it runs on your machine over stdio and never changes your code.

```
> find_references OrderService.PlaceAsync
M:Shop.Application.OrderService.PlaceAsync(...) — 5 refs in 4 files
Shop.Api
  src/Shop.Api/Controllers/OrdersController.cs
    14  OrdersController.Create  (via IOrderService.PlaceAsync)
    ...
```

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download) (also needed to load your solution: CallThread evaluates projects with MSBuild from the installed SDK)
- A C# solution (`.sln` / `.slnx`) or project (`.csproj`) that restores (`dotnet restore`). If it isn't restored, answers start with a ⚠ line saying so; after you restore, the server reloads by itself

## Test it locally (before publishing)

Everything below runs your local build; nothing is downloaded from NuGet. You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) (`dotnet --list-sdks` should show `10.0.x`) and a C# solution that builds (`dotnet restore` it first).

**1. Build and test**

```bash
cd ~/Desktop/CallThread
dotnet build -c Release
dotnet test --project tests/CallThread.Tests     # optional, about a minute
```

**2a. Quickest: add the server straight to Claude Code**

```bash
claude mcp add callthread --scope user -- dotnet ~/Desktop/CallThread/src/CallThread.Server/bin/Release/net10.0/callthread.dll
```

Then open Claude Code in any C# repo. With no `--solution`, the server finds the nearest `.sln`/`.slnx` from the folder Claude Code was started in. Run `/mcp` to check `callthread` is connected, then ask something like "use workspace_status" or "trace POST /api/orders". After changing CallThread's code, run `dotnet build -c Release` again and reconnect it in `/mcp`. Remove it with `claude mcp remove callthread --scope user`.

**2b. Full experience: the plugin (server + skill + hook) from this folder**

The plugin starts the server with `dnx CallThread`, so first put your build in a local NuGet feed:

```bash
./scripts/pack-local.sh     # re-run after every change; it also clears dnx's cached copy
```

Then, in Claude Code:

```
/plugin marketplace add ~/Desktop/CallThread
/plugin install callthread@callthread
```

Restart Claude Code after installing. If you also did 2a, remove that server first so there aren't two. To undo the local feed later: `dotnet nuget remove source callthread-local`.

**3. The VS Code extension (`vscode/`)**

With the local feed from 2b in place, the extension's default server command (`dnx CallThread`) already uses your build. To skip the feed instead, set in VS Code settings (full paths, not `~`):

```json
"callThread.server.command": "dotnet",
"callThread.server.args": ["/Users/<you>/Desktop/CallThread/src/CallThread.Server/bin/Release/net10.0/callthread.dll", "--solution", "${workspaceFolder}"]
```

See [vscode/README.md](vscode/README.md) for building and running the extension itself.

**Tips**

- A question asked right after startup waits for the solution to load and compile (about 6 s on eShop, 16 s on nopCommerce); once that background work is done, questions take well under a second, and the `.callthread/` index makes the next startup instant for symbol, endpoint and DI lookups.
- If answers start with `⚠ … unresolved references`, run `dotnet restore` in your solution; the server reloads by itself.
- Logs go to stderr. For more detail add `--log-level Debug` to the server command.

## Check that Claude uses it

Claude only gains from CallThread if it calls the tools instead of grepping. Three nudges push it that way: the tool descriptions and server instructions say which question each tool answers, the plugin's skill says when to use them, and the plugin's hook adds a short tip the first time or two Claude searches `.cs` files in a session. To check it works on your repo:

1. In Claude Code, run `/mcp` and confirm `callthread` is connected (with the plugin, `/plugin` also lists the skill and hook).
2. Ask a few everyday questions without naming the tools, for example "who calls `OrderService.PlaceAsync`?", "what implements `IPaymentGateway`?", "how does `POST /api/orders` work?", "what does my current diff break?".
3. Count what Claude actually called:

   ```bash
   python3 scripts/tool-usage.py --project ~/path/to/your/repo        # last 10 sessions in that repo
   python3 scripts/tool-usage.py --project ~/path/to/your/repo --last 3 --verbose
   ```

   For each session it prints the callthread calls by tool, the Grep/Glob/Read/Bash calls that targeted `.cs` files, and the share of those C# lookups that went through CallThread. The goal is callthread calls for caller and usage questions, not for everything. If Claude grepped for a method's callers, it ignored the tool; `--verbose` lists those searches.

To see the hook fire, start Claude Code with `claude --debug` and look for the `PreToolUse` hook and its `additionalContext` in the debug output.

**The hook** (`plugin/hooks/csharp-nudge.sh`) never blocks, denies or asks: it only adds context, at most twice per session (`CALLTHREAD_NUDGE_MAX` changes that), and exits silently on anything unexpected. It keeps a small per-session counter under the plugin's data folder and forgets sessions after three days. Turn it off with `CALLTHREAD_NUDGE=0` in the environment Claude Code starts in. It is a POSIX `sh` script, so it runs on macOS and Linux; on Windows it needs Git for Windows (Claude Code runs hooks through Git Bash), and without it the hook simply doesn't run.

## Install in Claude Code (once published)

### As a plugin (recommended)

The plugin adds the MCP server, a skill that tells Claude when to use it instead of grep, and a non-blocking hook that reminds Claude when it greps C# files (see [Check that Claude uses it](#check-that-claude-uses-it)).

```
/plugin marketplace add MirzaHB/CallThread
/plugin install callthread@callthread
```

The plugin starts the server with `dnx CallThread --yes`, which downloads the tool from NuGet on first use. No separate install step.

### Manually

```bash
# From NuGet (once published)
claude mcp add callthread -- dnx CallThread --yes -- --solution /path/to/YourApp.sln

# Or as an installed global tool
dotnet tool install -g CallThread
claude mcp add callthread -- callthread --solution /path/to/YourApp.sln
```

### Choosing the solution

In order of precedence:

1. `--solution <path>`: a `.sln`, `.slnx` or `.csproj`, or a folder containing one.
2. The `CALLTHREAD_SOLUTION` environment variable (same values).
3. Otherwise the nearest `.slnx`/`.sln` in the working directory or its parents, or a single `.csproj` in the working directory.

Answers stay current while you edit: saved `.cs` changes are applied within about 300 ms, and project-file changes trigger a background re-evaluation while the previous snapshot keeps answering. `workspace_status` shows the snapshot version and last refresh. Turn this off with `--no-watch` (or `CALLTHREAD_WATCH=false`).

### The index (`.callthread/index.db`)

Loading a large solution with MSBuild can take tens of seconds. CallThread therefore keeps a small SQLite index next to the solution, in `.callthread/index.db`, and answers `find_symbol`, `project_graph`, `endpoints`, `di_registrations` (list form) and `message_handlers` from it instantly while the live workspace is still loading (those answers start with `(from index built …; live analysis still loading)`). Everything else waits for the live workspace, and once it's ready every tool answers live.

- **What's stored:** derived facts only. Projects, files with a content hash, and every declared type and member (id, kind, signature, location). Framework facts too: ASP.NET endpoints (`endpoints`), DI registrations (`di_registrations`) and MediatR-style messages with their handlers and send/publish sites (`messages`, `message_handlers`, `message_dispatches`), stored with the exact text the live tools print so cold-start answers match them. Questions that need the compiler (for example `di_registrations service=…`, which also lists injection sites) wait for the live workspace. No source code, syntax trees or method bodies.
- **Size:** roughly 0.5 KB per declared symbol: 1.0 MB for eShop (1,845 symbols) and 17 MB for nopCommerce (36,205 symbols).
- **Freshness:** after the solution loads, and after every change the file watcher picks up, only files whose content hash changed are re-indexed, in the background. Queries never wait for indexing.
- **Safety:** the folder gets its own `.gitignore` (`*`), so the index is never committed and your `.gitignore` is left alone. An index written by a different CallThread version is deleted and rebuilt. If the folder can't be written, indexing turns itself off and everything else keeps working.
- **Flags:** `--no-index` (or `CALLTHREAD_INDEX=false`) turns it off. `--index-path <file>` stores it elsewhere.
- **Reading it yourself:** the `symbol_list` view shows symbols with their file paths, e.g. `SELECT id, file, line FROM symbol_list WHERE name = 'PlaceAsync'`.

**Warm-up:** once the solution is loaded, the server compiles it in the background so the first question doesn't wait. That uses CPU for a few seconds and memory for the whole session (about 1.3 GB on a 390,000-line solution) even if no question comes. `--no-warmup` (or `CALLTHREAD_WARMUP=false`) turns it off, and the first question then does the work.

Other options: `--max-output <chars>` (default 6000, per tool response) and `--log-level <Trace|Debug|Information|Warning|Error>`. Logs go to stderr; stdout carries the MCP protocol.

## Tools

C# in `.razor` and `.cshtml` files is included and shown at its line in that file (`Checkout.razor:101`), and edits to those files are picked up like `.cs` edits. References in other generated files (JSON, configuration binding, protobuf) are counted, not listed.

All tools are read-only. Symbols can be given as a simple name (`OrderService`), a qualified name (`OrderService.PlaceAsync`, `PlaceAsync(OrderRequest)`), or the exact id that results print (`M:Shop.Application.OrderService.PlaceAsync(...)`).

**Five tools are listed by default:** `find_references`, `callers`, `find_symbol`, `get_source` and `trace_flow`. Exact usage and caller lookups are what paid off in live sessions, and a short list makes it easier for the model to choose well. List more with `--tools` (or `CALLTHREAD_TOOLS`): `--tools all`, or `--tools core,endpoints,di_registrations`. Unlisted tools still answer clients that call them by name, as the VS Code extension does with `change_impact`.

| Tool | What it answers |
| --- | --- |
| `workspace_status` | Which solution is loaded, whether it's ready, its projects, load warnings |
| `project_graph` | Projects in dependency order with kind, target framework and project references (optionally NuGet packages) |
| `find_symbol` | Where something is defined, by full, partial or fuzzy name, with kind and project filters |
| `describe_symbol` | Signature, docs, attributes, base types and members of a type or member |
| `file_outline` | The types and member signatures in a file, with line numbers, without the bodies |
| `get_source` | The source of one or more members or types (comma-separated, one call), without the rest of the file; `context=true` adds the type's fields and constructor. A name declared in 2–3 places (one event handler per service) shows each |
| `find_references` | Every usage, grouped by project and file, including calls through interfaces and overrides. `compact=true` gives one `path: line, line` row per file; over-wide results list every project's count first and name the projects whose details were cut. `newName=` (a planned rename) adds what the compiler can't see: mentions in strings and comments, the implementations/overrides to rename with it, and members that already have the new name. When projects are skipped for the platform (MAUI, WPF off Windows) it says whether their files mention the symbol |
| `find_implementations` | Implementations of interfaces and interface members, overrides, and derived classes, grouped by folder with short names |
| `type_hierarchy` | Base chain, inherited interfaces and the full derived/implementing tree of a type; what a member overrides/implements and what overrides it |
| `callers` | Call tree of who calls a method/property, several levels up, including calls through interfaces and base members |
| `callees` | Call tree of what a method calls, in source order, resolving interface/virtual calls to their implementations |
| `diagnostics` | Compiler errors and warnings grouped by file (`project`, `file`, `severity=error\|warning\|all`). A cheap compile check after editing, without a full build |
| `di_registrations` | Dependency injection wiring read from the code: every `IServiceCollection` registration (including inside extension methods like `AddApplication()`, open generics, factories, hosted services, HTTP clients), or for one service, which class it resolves to, its lifetime, and which constructors take it |
| `message_handlers` | MediatR-style messaging: each request/notification, the handler(s) that process it, and where it is sent or published; plus integration events on a message bus (`IIntegrationEventHandler<T>`, `IConsumer<T>`, `IHandleMessages<T>`), matched by event name across services. Unfiltered it lists one line per bus event; pass `message=<event>` for handlers, subscriptions and publish sites |
| `endpoints` | ASP.NET Core HTTP endpoints (attribute-routed controllers and minimal APIs incl. `MapGroup` prefixes) as `VERB /route  Handler  path:line [auth]`; filter by `POST /api/orders`, a concrete URL, or a fragment |
| `ef_model` | EF Core model from source: DbContexts, entities, DbSets, keys, tables, owned types and navigations (`Lines →* OrderLine`) |
| `trace_flow` | What happens when a feature runs, as one call tree from an endpoint (`POST /api/orders`), any method, a message or integration event, a C# event or a hosted service class: interface calls resolved to the class DI registers, `Send`/`Publish` followed into handlers, EF Core access tagged, and links followed across projects (HTTP calls to the endpoint that serves them, gRPC client to server, message-bus publish to handlers, SignalR client/hub calls, C# event raise to subscribers). Handlers reached through `Send`/`Publish` and code across a service boundary don't use up `depth`, so "what happens next" chains (save → dispatch domain events → handler → integration event → subscribers) stay expanded; a virtual call on `this` inside an inherited handler resolves to the concrete handler's override. Code that exists only in generated files is hidden, and so are helper calls (getters, extension/helper methods, logging methods, exception constructors) when nothing under them matters (`includeExternal=true` shows everything). `bodies=true` appends the code of the main members on the route (`maxBodyLines` total, default 200): the start first, then handlers and endpoints reached across a boundary, then the rest; getters, constructors and helpers are left out and multi-line log calls shortened |
| `feature_map` | One-call orientation for a feature keyword (`Orders`): its endpoints, messages and handlers, DI services, EF entities, other types, and who calls what |
| `change_impact` | What a git change could break (after editing; for a planned rename use `find_references newName=`): maps the diff to the symbols it changed (added, removed, modified, signature changed) and walks up to the endpoints, handlers and hosted services that reach them, and down to callees, DI implementations and EF entities |

The roadmap (DI and ASP.NET endpoint awareness, request flow tracing, change impact, a SQLite index and a VS Code view) is in [PLAN.md](PLAN.md).

### `change_impact`

Run it before committing or reviewing a branch. Arguments:

- `scope`: `working` (default, the working tree and untracked files against HEAD), `staged` (the index against HEAD) or `branch` (the branch against its merge base with `base`, which defaults to the upstream, then `origin/HEAD`, then `main`).
- `changes`: instead of asking git, pass the changed files and hunks yourself (`[{path, status, oldPath?, hunks:[{oldStart, oldLines, newStart, newLines}]}]`).
- `depth` (4), `calleeDepth` (1), `maxNodes` (200), `includeTests` (false).
- `format`: `text` (default) is a compact tree per changed symbol; `json` returns the impact graph as structured content and as text, following the schema in the VS Code extension's contract (`schemaVersion` 1).

Files that are not C#, build output, or changes to usings, comments and whitespace only are listed as not mapped instead of failing. Git is only read, never written.

```
change_impact · working vs HEAD (f8c1269) · 1 changed symbol · 5 entry points · 0 entities
modified OrderService.PlaceAsync  +1  src/Shop.Application/OrderService.cs:22
  ← PlaceOrderHandler.Handle [handler], POST /api/orders, POST /api/orders/{id:guid}/reorder [auth], POST /api/quick-buy, RecurringOrderJob.ExecuteAsync [hosted]
  affects 4: IOrderService.PlaceAsync, OrdersController.Create, OrdersController.Reorder, QuickBuyEndpoint.Handle
```

## Development

```bash
dotnet build CallThread.slnx          # warnings are errors
dotnet test --project tests/CallThread.Tests
```

- `src/CallThread.Core`: workspace loading, symbol resolution and the query engine. Each query returns the exact text a tool sends back.
- `src/CallThread.Server`: the MCP host (stdio) and thin tool wrappers.
- `tests/fixtures/SampleShop`: a small multi-project solution (API, application, domain, infrastructure, tests) that the tests run against.
- `plugin/`: the Claude Code plugin (MCP config, skill and `hooks/` nudge). `.claude-plugin/marketplace.json` makes this repo a plugin marketplace.

**Snapshot tests.** Tool output is the product, so tests pin it exactly in `tests/CallThread.Tests/Snapshots/*.txt`. After an intended output change, regenerate and review the diff:

```bash
CALLTHREAD_UPDATE_SNAPSHOTS=1 dotnet test --project tests/CallThread.Tests
git diff tests/CallThread.Tests/Snapshots
```

A missing snapshot is written on the first local run and fails on CI (`CI=true`).

**Packaging.** `dotnet pack src/CallThread.Server -c Release` produces the `CallThread` .NET tool package (also tagged as an MCP server package, with `.mcp/server.json`). Keep the version in `Directory.Build.props`, `src/CallThread.Server/.mcp/server.json` and `plugin/.claude-plugin/plugin.json` in step when releasing.

Try a local package without publishing:

```bash
dotnet pack src/CallThread.Server -c Release -o ./artifacts
dnx CallThread --yes --source ./artifacts -- --solution /path/to/YourApp.sln
```

## License

[MIT](LICENSE)
