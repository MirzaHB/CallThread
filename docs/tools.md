# Tools and options

All tools are read-only. Name a symbol simply (`OrderService`), qualified (`OrderService.PlaceAsync`,
`PlaceAsync(OrderRequest)`), by the id results print (`M:Shop.Application.OrderService.PlaceAsync(...)`), or by location
(`src/OrderService.cs:22`). When a name exists in several services, prefix the project: `Catalog.API: OrderPaidHandler.Handle`.

C# in `.razor` and `.cshtml` files is included and shown at its line in that file. References in other generated files
(JSON, configuration binding, protobuf) are counted, not listed.

## Listed by default

| Tool | What it answers |
| --- | --- |
| `find_references` | Every usage, grouped by project and file, including calls through interfaces and overrides. `compact=true` gives one `path: line, line` row per file; over-wide results list every project's count first and name the projects whose details were cut. `newName=` (a planned rename) adds what the compiler can't see: mentions in strings and comments, the implementations/overrides to rename with it, and members that already have the new name. When projects are skipped for the platform (MAUI, WPF off Windows) it says whether their files mention the symbol |
| `callers` | Call tree of who calls a method/property, several levels up, including calls through interfaces and base members |
| `trace_flow` | What happens when a feature runs, as one call tree from an endpoint (`POST /api/orders`), any method, a message or integration event, a C# event or a hosted service class: interface calls resolved to the class DI registers, `Send`/`Publish` followed into handlers, EF Core access tagged, and links followed across projects (HTTP calls to the endpoint that serves them, gRPC client to server, message-bus publish to handlers, SignalR client/hub calls, C# event raise to subscribers). Handlers reached through `Send`/`Publish` and code across a service boundary don't use up `depth`, so "what happens next" chains (save → dispatch domain events → handler → integration event → subscribers) stay expanded; a virtual call on `this` inside an inherited handler resolves to the concrete handler's override. Code that exists only in generated files is hidden, and so are helper calls (getters, extension/helper methods, logging methods, exception constructors) when nothing under them matters (`includeExternal=true` shows everything). `bodies=true` appends the code of the main members on the route (`maxBodyLines` total, default 200): the start first, then handlers and endpoints reached across a boundary, then the rest; getters, constructors and helpers are left out and multi-line log calls shortened |
| `find_symbol` | Where something is defined, by full, partial or fuzzy name, with kind and project filters |
| `get_source` | The source of one or more members or types (comma-separated, one call), without the rest of the file; `context=true` adds the type's fields and constructor. A name declared in 2–3 places (one event handler per service) shows each |

## Available on request

A short tool list makes it easier for a model to choose well, so these are left out unless you ask for them with
`--tools all`, or by name: `--tools core,endpoints,di_registrations`.

| Tool | What it answers |
| --- | --- |
| `workspace_status` | Which solution is loaded, whether it's ready, its projects, load warnings |
| `project_graph` | Projects in dependency order with kind, target framework and project references (optionally NuGet packages) |
| `describe_symbol` | Signature, docs, attributes, base types and members of a type or member |
| `file_outline` | The types and member signatures in a file, with line numbers, without the bodies |
| `find_implementations` | Implementations of interfaces and interface members, overrides, and derived classes, grouped by folder with short names |
| `type_hierarchy` | Base chain, inherited interfaces and the full derived/implementing tree of a type; what a member overrides/implements and what overrides it |
| `callees` | Call tree of what a method calls, in source order, resolving interface/virtual calls to their implementations |
| `diagnostics` | Compiler errors and warnings grouped by file (`project`, `file`, `severity=error\|warning\|all`). A cheap compile check after editing, without a full build |
| `di_registrations` | Dependency injection wiring read from the code: every `IServiceCollection` registration (including inside extension methods like `AddApplication()`, open generics, factories, hosted services, HTTP clients), or for one service, which class it resolves to, its lifetime, and which constructors take it |
| `message_handlers` | MediatR-style messaging: each request/notification, the handler(s) that process it, and where it is sent or published; plus integration events on a message bus (`IIntegrationEventHandler<T>`, `IConsumer<T>`, `IHandleMessages<T>`), matched by event name across services. Unfiltered it lists one line per bus event; pass `message=<event>` for handlers, subscriptions and publish sites |
| `endpoints` | ASP.NET Core HTTP endpoints (attribute-routed controllers and minimal APIs incl. `MapGroup` prefixes) as `VERB /route  Handler  path:line [auth]`; filter by `POST /api/orders`, a concrete URL, or a fragment |
| `ef_model` | EF Core model from source: DbContexts, entities, DbSets, keys, tables, owned types and navigations (`Lines →* OrderLine`) |
| `feature_map` | One-call orientation for a feature keyword (`Orders`): its endpoints, messages and handlers, DI services, EF entities, other types, and who calls what |
| `change_impact` | What a git change could break (after editing; for a planned rename use `find_references newName=`): maps the diff to the symbols it changed (added, removed, modified, signature changed) and walks up to the endpoints, handlers and hosted services that reach them, and down to callees, DI implementations and EF entities |

## `change_impact`

Run it before committing or reviewing a branch. Arguments:

- `scope`: `working` (default, the working tree and untracked files against HEAD), `staged` (the index against HEAD) or `branch` (the branch against its merge base with `base`, which defaults to the upstream, then `origin/HEAD`, then `main`).
- `changes`: instead of asking git, pass the changed files and hunks yourself (`[{path, status, oldPath?, hunks:[{oldStart, oldLines, newStart, newLines}]}]`).
- `depth` (4), `calleeDepth` (1), `maxNodes` (200), `includeTests` (false).
- `format`: `text` (default) is a compact tree per changed symbol; `json` returns the impact graph as structured content and as text, following the schema in the VS Code extension's contract (`schemaVersion` 1).

Files that are not C#, build output, or changes to usings, comments and whitespace only are listed as not mapped instead of failing. Git is only read, never written.

The walk crosses services: from an endpoint to the code that calls it over HTTP, and from a gRPC method to its clients.
Razor components with a route count as entry points, so a change to an entity can lead back to the page that uses it.

```
change_impact · working vs HEAD (f8c1269) · 1 changed symbol · 5 entry points · 0 entities
modified OrderService.PlaceAsync  +1  src/Shop.Application/OrderService.cs:22
  ← PlaceOrderHandler.Handle [handler], POST /api/orders, POST /api/orders/{id:guid}/reorder [auth], POST /api/quick-buy, RecurringOrderJob.ExecuteAsync [hosted]
  affects 4: IOrderService.PlaceAsync, OrdersController.Create, OrdersController.Reorder, QuickBuyEndpoint.Handle
```

## Options

Every option also works as an environment variable.

| Option | Variable | Default | |
| --- | --- | --- | --- |
| `--solution <path>` | `CALLTHREAD_SOLUTION` | nearest one | A `.sln`, `.slnx` or `.csproj`, or a folder containing one. Without it: the nearest solution in the working directory or its parents |
| `--tools <names>` | `CALLTHREAD_TOOLS` | `core` | Which tools to list: `core`, `all`, or names separated by commas |
| `--max-output <chars>` | `CALLTHREAD_MAXOUTPUT` | `6000` | Size limit of one answer |
| `--no-watch` | `CALLTHREAD_WATCH=false` | on | Don't follow file changes |
| `--no-warmup` | `CALLTHREAD_WARMUP=false` | on | Don't compile ahead of the first question. Saves CPU and memory (about 1.3 GB on a 390,000-line solution) when no question comes |
| `--no-index` | `CALLTHREAD_INDEX=false` | on | Don't keep the on-disk index |
| `--index-path <file>` | `CALLTHREAD_INDEXPATH` | `.callthread/index.db` | Where the index lives |
| `--log-level <level>` | `CALLTHREAD_LOGLEVEL` | `Information` | Logs go to stderr; stdout carries the protocol |

Saved edits show up in answers within about 300 ms. Changes to project files re-evaluate the solution in the background
while the previous snapshot keeps answering.
