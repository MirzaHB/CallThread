# Roslyn MCP Extension: Project Plan

_Working name: **CallThread** (rename freely). Status: M0 to M4 built (19 tools, see README.md), M5 benchmarks in benchmarks/ (76% fewer tokens than grep+read), M6 VS Code extension in vscode/. Next: publish to GitHub/NuGet, M7 frontend linking._

## 1. Goal

A local MCP server that Claude (Claude Code, Claude Desktop) can call to get **exact, compiler-verified answers** about a C# solution: where a symbol lives, who calls it, what implements an interface, which concrete class DI hands you, how a request flows from an endpoint down to the database. The point is to replace "grep, open five files, read 2,000 lines, infer" with one tool call that returns 20 to 60 lines of exactly what was asked.

Claude will still grep and read files when it needs the actual code. This server handles the "how does this connect" questions, which are where most of the wasted reading happens.

## 2. What already exists (and why still build this)

Worth knowing before we start:

- **Claude Code's `csharp-lsp` plugin** already gives Claude go-to-definition, find-references and hover through a C# language server. That covers *single-hop* lookups.
- **Several community Roslyn MCP servers** exist on NuGet (e.g. SharpLensMcp, RoslynCodeLens.Mcp, RoslynMcp). Most expose thin wrappers over Roslyn APIs (find symbol, find references, diagnostics, sometimes refactorings).

Where the gap is, and where this project should focus:

1. **Multi-hop, compound questions in one call.** "Trace `POST /orders` to the database" needs endpoint discovery, call graph traversal, interface-to-implementation resolution through DI, and pruning. LSP needs a dozen round trips for that; we do it in one.
2. **Framework awareness.** DI registrations, ASP.NET Core routes, MediatR handlers, EF Core DbContexts, hosted services. Plain Roslyn wrappers don't know that `IOrderService` resolves to `OrderService` because of `services.AddScoped<...>()` in `Program.cs`.
3. **Token-budgeted output.** Every tool has a size cap, groups and summarises results, and tells Claude how to drill down rather than dumping everything.

Recommendation: build our own (it's very doable and you control the shape), but skim one or two of the existing servers for ideas early in M1.

## 3. Architecture

```
Claude Code / Claude Desktop
        │  MCP over stdio (JSON-RPC)
        ▼
┌──────────────────────────────────────────────┐
│ CallThread (dotnet tool, .NET 10)           │
│                                              │
│  MCP layer      ModelContextProtocol SDK     │
│   └ Tools/*.cs  [McpServerTool] classes      │
│                                              │
│  Query layer    SymbolResolver, CallGraph,   │
│                 DiIndex, EndpointIndex,      │
│                 FlowTracer                   │
│                                              │
│  Formatting     compact text renderer,       │
│                 budgets, truncation hints    │
│                                              │
│  Workspace      MSBuildWorkspace + cache,    │
│                 file watcher, incremental    │
│                 document updates             │
└──────────────────────────────────────────────┘
        │
        ▼
   .sln / .slnx / .csproj on disk (read-only)
```

### Key technical choices

| Concern | Choice | Why |
|---|---|---|
| Runtime | .NET 10 (LTS) console app | Current LTS; supports `dnx` one-shot tool execution |
| MCP | `ModelContextProtocol` NuGet (official C# SDK, v2.x stable) with `Microsoft.Extensions.Hosting`, stdio transport | Official, attribute-based tools, maintained by Microsoft + Anthropic |
| Loading code | `Microsoft.CodeAnalysis.Workspaces.MSBuild` (MSBuildWorkspace) | Real project evaluation: references, package refs, source generators, conditional compilation. Since Roslyn 4.9 MSBuild runs out of process (BuildHost), so no in-process MSBuildLocator is needed |
| Symbol search | `SymbolFinder` (FindReferences, FindImplementations, FindDerivedClasses, FindCallers) | Deterministic, compiler-accurate |
| Stable symbol handles | Roslyn documentation-comment IDs, e.g. `M:Shop.Orders.OrderService.Place(Shop.Orders.OrderRequest)` | Claude can pass the exact ID back in follow-up calls, no ambiguity |
| Logging | stderr only (stdout is the MCP channel) | Writing to stdout corrupts the protocol |

### Workspace lifecycle

1. On startup, find the solution: an explicit `--solution` argument, else the nearest `.sln`/`.slnx` walking up from the working directory, else a single `.csproj`.
2. Load **lazily on the first tool call**, in the background, so the MCP handshake is instant. Tools called during load wait (with a timeout) and say "loading, N of M projects".
3. Keep the `Solution` in memory. A `FileSystemWatcher` on `*.cs` applies `WithDocumentText` for edits (cheap, incremental). Changes to `*.csproj`, `Directory.Build.props` or `*.sln` trigger a full reload.
4. Build derived indexes (DI registrations, endpoints, handlers) lazily on first use, invalidate on change.
5. Multi-targeted projects (`net8.0;net10.0`) produce duplicate projects; dedupe symbols by documentation ID and report once.
6. Workspace load diagnostics (missing SDK, unrestored packages) are surfaced via a `workspace_status` tool rather than failing silently. Hint: "run `dotnet restore`".

## 4. Output design (the token-saving part)

Rules every tool follows:

- **Compact text, not JSON.** Claude reads text fine; JSON keys and quotes roughly double the size.
- **Paths relative to the solution root, with line numbers**: `src/Orders/OrderService.cs:42`.
- **Signatures, not bodies.** Bodies only from `get_source`, and only for the one member asked.
- **Hard budget per call** (default ~4k chars, `maxResults` parameter). When truncated, say so and say how to narrow: `… 37 more in 9 files. Narrow with project= or file=`.
- **Group and count** before listing: references grouped by project, then file, with the containing member, not raw spans.
- **Every symbol line carries its ID** so follow-up calls are exact.
- **Ambiguous names return candidates**, never a guess.

Example, `find_references("OrderService.Place")`:

```
M:Shop.Orders.OrderService.Place(Shop.Orders.OrderRequest)  — 7 refs in 4 files
Shop.Api (3)
  Controllers/OrdersController.cs:31  OrdersController.Create
  Controllers/OrdersController.cs:58  OrdersController.Reorder
  Endpoints/QuickBuy.cs:19            QuickBuyEndpoint.Handle
Shop.Worker (2)
  Jobs/RecurringOrderJob.cs:44        RecurringOrderJob.ExecuteAsync
  Jobs/RecurringOrderJob.cs:61        RecurringOrderJob.Retry
Shop.Tests (2)  [test project, collapsed: pass includeTests=true]
```

Example, `trace_flow("POST /api/orders")`:

```
POST /api/orders → OrdersController.Create  (Controllers/OrdersController.cs:27)
├─ IOrderValidator.Validate        ⇒ OrderValidator (DI: Scoped, Program.cs:48)
├─ IOrderService.Place             ⇒ OrderService   (DI: Scoped, Program.cs:46)
│  ├─ IInventoryClient.Reserve     ⇒ HttpInventoryClient (DI: HttpClient, Program.cs:52)
│  ├─ ShopDbContext.Orders.Add      [EF: Order]
│  ├─ ShopDbContext.SaveChangesAsync [EF]
│  └─ IMediator.Publish(OrderPlaced) ⇒ OrderPlacedEmailHandler, OrderPlacedAuditHandler
└─ returns CreatedAtAction(OrderDto)
depth 3 · 11 nodes · framework/BCL calls hidden (showExternal=true to include)
```

That second answer is the core value of the project: it would take Claude several thousand tokens of file reading to reconstruct it.

## 5. Tool list

### MVP (milestone 1 and 2)

| Tool | What it answers | Key params |
|---|---|---|
| `workspace_status` | Which solution is loaded, projects, load errors, readiness | |
| `project_graph` | Projects, target frameworks, project-to-project refs, key package refs | `includePackages` |
| `find_symbol` | Where is X? Fuzzy name search, returns ranked candidates with kind, ID, location | `query`, `kind`, `project`, `maxResults` |
| `describe_symbol` | Signature, XML doc summary, location, attributes, for a type: base/interfaces and member signatures | `symbol` (name or ID), `members` |
| `file_outline` | Types and member signatures in one file, no bodies | `path` |
| `get_source` | Exact source of one member or type (the only tool that returns bodies) | `symbol`, `maxLines` |
| `find_references` | Who uses X, grouped as above | `symbol`, `includeTests`, `project` |
| `find_implementations` | Implementations of an interface/abstract member, overrides | `symbol` |
| `type_hierarchy` | Base chain + derived types + implemented interfaces | `symbol`, `direction` |
| `callers` / `callees` | Call graph one or more levels, as a tree | `symbol`, `depth` (default 2) |
| `diagnostics` | Compiler errors/warnings, filtered | `project`, `file`, `severity` |

### Milestone 3, framework awareness

| Tool | What it answers |
|---|---|
| `di_registrations` | Every `services.AddX<TService, TImpl>()` (and common patterns: factories, `TryAdd`, Scrutor scanning where detectable) with lifetime and location. Also "what does `IFoo` resolve to?" |
| `endpoints` | ASP.NET Core routes: controllers + attribute routing, minimal APIs (`MapGet`/`MapPost`/groups), with handler symbol |
| `message_handlers` | MediatR / similar: request type → handler, notification → handlers |
| `ef_model` | DbContexts, DbSets, entities, and their navigation relationships (from code, not a DB) |
| `trace_flow` | The tree above: from an endpoint, method, or handler, follow calls depth-first, resolving interfaces through the DI index and `IMediator.Send/Publish` through the handler index, pruning BCL/framework calls |
| `feature_map` | Given a keyword/namespace/folder ("Orders"), list the entry points, services, entities and handlers that make up that feature, with how they connect. A one-call orientation for "how does feature X work" |

### Later (only if useful)

- `unused_symbols`, `impact_of_change` (transitive callers of a member up to entry points), `find_by_attribute`, `config_bindings` (`IOptions<T>` ↔ appsettings sections).
- MCP **resources** for the project graph and endpoint list so a client can attach them as context.
- Write operations (rename, etc.): deliberately out of scope at first. Read-only keeps it safe and simple.

## 5a. SQLite index cache (added after review)

**Verdict: yes, but store derived facts only, and add it after the live engine works (M3.5).**

Roslyn still needs the in-memory `Solution` for exact answers like `find_references`, so SQLite doesn't replace it. What it buys:

1. **Instant answers on cold start.** `find_symbol`, `endpoints`, `di_registrations` and `project_graph` can answer from the cache in milliseconds while the workspace loads (10 to 60s on big solutions).
2. **Expensive indexes computed once.** DI, endpoint and call-edge scans touch every file; persisting them means they survive restarts.
3. **Snapshots to diff against.** Keep the index for the last commit and you can ask "what changed structurally since main?" without rebuilding main. This powers the change-impact view below.
4. **One store, two front ends.** The MCP server and the VS Code extension read the same index.

**What to store (best value for the space):**

| Table | Contents | Rough size |
|---|---|---|
| `files` | path, content hash, project | tiny |
| `symbols` | doc ID, kind, name, container, file, line span, signature, accessibility | ~150 to 250 B each |
| `edges` | from ID, to ID, kind (`calls`, `implements`, `inherits`, `references_type`, `di_resolves`) | ~60 B each |
| `endpoints` | HTTP verb, route template, handler ID, auth/attributes | tiny |
| `di_registrations` | service, implementation, lifetime, location | tiny |
| `projects` | name, TFMs, project/package refs | tiny |

**What not to store:** syntax trees, method bodies, semantic models, per-token references. Those are large, Roslyn rebuilds them quickly, and the source files are already on disk.

Estimate: a 50-project, ~5k-file solution is roughly 50k symbols and 200k edges, so about **15 to 30 MB**. Fine.

**Invalidation:** keyed by file content hash. On load, re-index only files whose hash changed, plus files that depend on changed public signatures. A cache built by a different tool version is discarded, never trusted.

**Location:** `.callthread/index.db` in the solution folder (auto-added to `.gitignore`), via `Microsoft.Data.Sqlite`, WAL mode so the extension can read while the server writes.

## 5b. Change-impact view and VS Code extension (added after review)

**Verdict: a strong idea and probably the most visual thing this project can offer. Build it as an engine feature first, then a VS Code view on top.**

How it works:

1. `git diff` against the upstream branch (or staged changes) gives changed line ranges.
2. Map those ranges to symbols (method/type/property) using the semantic model.
3. Expand the neighbourhood: callers up to entry points (endpoints, handlers, hosted services), callees down a level or two, DI links, and EF entities touched.
4. Return a small graph: changed nodes highlighted, affected entry points listed.

Step 1: **`change_impact` MCP tool** (M4). Claude gets it too, which makes it useful for PR review and "what might this break" questions. Output in the same compact tree style:

```
3 changed members · 2 affected endpoints · 1 entity
changed  OrderService.Place          (+12 −3)  src/Orders/OrderService.cs:42
  ↑ OrdersController.Create   ← POST /api/orders
  ↑ RecurringOrderJob.ExecuteAsync   [hosted service]
changed  Order.DiscountCode           [EF entity, new column → migration needed?]
changed  OrderDto                     [public API contract changed]
  ↑ GET /api/orders/{id}, POST /api/orders
```

Step 2: **VS Code extension** (M6). A TypeScript extension that starts the same .NET engine (as a sidecar process speaking MCP or a JSON CLI mode) and shows a webview graph next to the Source Control panel: changed symbols, their callers out to endpoints, click a node to open the file. It reads the SQLite index, so it opens fast.

**Backend to frontend.** Roslyn only sees C#. Linking to a frontend needs a bridge, in order of reliability:

1. **Blazor**: it's C#, so it's fully covered.
2. **OpenAPI-generated TS clients** (NSwag, openapi-typescript, Orval): match generated operation IDs/routes to our endpoint index. Reliable.
3. **Plain `fetch`/`axios` calls in TS/JS**: scan string/template literals for URL patterns and match them to route templates. Works most of the time; always label as "matched by URL, confidence medium".

This goes in as a later milestone (M7) because it's a separate TS scanner and it's heuristic. The C#-side impact view is already valuable without it.

## 6. Repository layout

```
CallThread/
├─ PLAN.md
├─ CallThread.slnx
├─ Directory.Build.props          (nullable, warnings-as-errors, LangVersion)
├─ src/
│  ├─ CallThread.Server/         MCP host + tool classes (thin)
│  │  ├─ Program.cs
│  │  ├─ Tools/                   one file per tool group
│  │  └─ .mcp/server.json         MCP registry metadata for NuGet
│  ├─ CallThread.Core/           workspace, resolvers, indexes, formatting (no MCP dependency)
│  ├─ CallThread.Index/          SQLite schema, writer, cache reader (M3.5)
│  └─ vscode-extension/           TypeScript extension + webview (M6)
├─ tests/
│  ├─ CallThread.Core.Tests/     snapshot tests of tool output
│  └─ fixtures/SampleShop/        small but realistic multi-project solution (API, worker, EF, MediatR, DI)
└─ plugin/                        Claude Code plugin: .mcp.json + skill (see §7)
```

Keeping `Core` free of MCP types means the same engine could later back a CLI (`callthread refs OrderService.Place`) for debugging, which is handy for testing output by hand.

## 7. Packaging and distribution

In order of priority:

1. **.NET tool on NuGet** (primary). `PackAsTool=true`, `PackageType=McpServer`, plus `.mcp/server.json`. Users with the .NET 10 SDK can run it with zero install via `dnx CallThread --yes`, or `dotnet tool install -g CallThread`. Since anyone analysing C# already has the .NET SDK, and MSBuildWorkspace needs the SDK anyway, this costs users nothing.
2. **Claude Code plugin** (best experience). A plugin folder with:
   - `.mcp.json` that starts the server via `dnx CallThread --yes`
   - a **skill** (`SKILL.md`) telling Claude *when* to prefer these tools over grep ("for 'who calls', 'what implements', 'how does feature X flow', use callthread; read files only for the bodies you then need"). This matters as much as the tools: without it Claude will often grep out of habit.
   - publish via a GitHub-hosted plugin marketplace so it installs with `/plugin install`.
3. **Claude Desktop `.mcpb` bundle** (later). Needs either the user's .NET SDK on PATH or a self-contained build per platform (osx-arm64, osx-x64, win-x64, linux-x64). Lower priority since Desktop is less of a coding surface.

Manual config for testing in the meantime:

```bash
claude mcp add callthread -- dotnet run --project /path/to/CallThread/src/CallThread.Server -- --solution /path/to/YourApp.sln
```

## 8. Milestones

**M0, skeleton (half a day).** Solution layout, MCP server over stdio with one `ping`/`workspace_status` tool, hooked into Claude Code locally. Proves the plumbing.

**M1, workspace + core lookups (MVP, ~2 to 4 days).** MSBuildLocator + lazy MSBuildWorkspace load, symbol resolution by name or ID, `project_graph`, `find_symbol`, `describe_symbol`, `file_outline`, `get_source`, `find_references`, `find_implementations`. Output formatter with budgets. Fixture solution + snapshot tests. **At this point it's useful daily.**

**M2, graphs + freshness (~2 to 3 days).** `type_hierarchy`, `callers`/`callees` with depth, `diagnostics`. File watcher with incremental updates so answers stay correct while Claude edits code.

**M3, framework awareness (~1 week).** DI index, endpoint index, MediatR handlers, EF model, then `trace_flow` and `feature_map`. This is the differentiator.

**M3.5, SQLite index (~2 to 3 days).** Persist symbols, edges, endpoints, DI and projects (see §5a). Cold-start answers from cache, hash-based incremental refresh. _Status: built (CallThread.Index): symbols, call/implements/inherits/overrides/type-reference edges, projects; cold-start `find_symbol`/`project_graph`. Endpoint, DI and message-handler tables are filled by `IIndexContributor`s, so those tools also answer at cold start. Ids are interned (`names` table) to keep edges small; measured ~0.8 KB per symbol._

**M4, ship it + change impact (~3 to 4 days).** `change_impact` tool (§5b). NuGet tool packaging with `server.json`, Claude Code plugin + skill, README with install instructions, GitHub Actions for test + pack + publish.

**M6, VS Code extension (~1 to 2 weeks).** Webview graph of pending changes and their reach, beside Source Control, powered by the same engine and index.

**M7, frontend linking (~1 week).** OpenAPI client matching, then fetch/axios URL matching, so impact graphs cross from C# endpoints into TS/JS callers.

**M5, measure and tune (ongoing, from M4 on).** Benchmark on a couple of real open-source solutions (e.g. eShop): same questions answered by Claude with and without the server, compare tokens and correctness. Tune output shapes from that.

## 9. Testing strategy

- **Fixture solution** (`tests/fixtures/SampleShop`) with known structure, so expected answers are known.
- **Snapshot tests** (a small built-in helper; the Verify library now needs a sponsorship licence) of the exact text each tool returns. Output shape *is* the product, so changes to it should be visible in diffs.
- **Load tests** against a large public solution for timing and memory (target: first answer under ~15s on a 50-project solution, follow-ups under 1s).
- **Manual check in Claude Code** at the end of each milestone, using MCP Inspector (`npx @modelcontextprotocol/inspector`) for raw calls.

## 10. Risks and how we handle them

| Risk | Mitigation |
|---|---|
| MSBuildWorkspace fails to load (SDK mismatch, unrestored packages, odd custom targets) | `MSBuildLocator.RegisterDefaults()` picks the installed SDK; surface `WorkspaceFailed` diagnostics in `workspace_status`; tell the user to `dotnet restore` |
| Large solutions: slow load, high memory | Lazy load, background load, optional `--projects` filter, avoid holding unneeded compilations |
| Stale answers after edits | File watcher + incremental updates; every response can include a "workspace version" |
| DI/route detection can't be 100% (reflection, assembly scanning, custom extensions) | Label confidence: "resolved via DI registration" vs "candidate implementations (no registration found)". Never present a guess as fact |
| Source generators / Razor | Generated documents are in the compilation; mark them `[generated]`. Razor support deferred |
| Claude ignores the tools and greps anyway | Skill text + good tool descriptions; measured in M5 |

## 11. Prerequisites on your Mac

- .NET 10 SDK (`dotnet --list-sdks` should show `10.0.x`)
- Claude Code (for local testing)
- A real C# solution of yours to point it at, alongside the fixture

## 12. Decisions to confirm before building

1. Name (`CallThread` is a placeholder).
2. Start with M0 + M1 as the first chunk of work?
3. Which frameworks matter most for M3 in your own code: ASP.NET Core controllers vs minimal APIs, MediatR, EF Core, something else?
4. Should the repo go on GitHub from the start (needed for the plugin marketplace and CI later)?
