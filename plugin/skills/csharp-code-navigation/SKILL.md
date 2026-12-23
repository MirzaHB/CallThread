---
name: csharp-code-navigation
description: Use for any question about C#/.NET code (.cs, .csproj, .sln/.slnx, ASP.NET Core, controllers, endpoints, DI, MediatR, EF Core) — where X is defined, who calls or uses it, what implements an interface, how an endpoint or feature flows, what a change breaks. Call the callthread MCP tools before grep, glob or reading .cs files.
---

# Navigating C# code with CallThread

**Rule: for a question about C# code, call a callthread tool before Grep, Glob, `grep`/`rg` or reading a `.cs` file.** Start "how does X work" with `trace_flow`, "who calls/uses X" with `find_references` or `callers`, "what breaks" with `change_impact`. Keep grep for strings, config and comments, and read a file only to edit it.

The `callthread` MCP server has the solution loaded in the C# compiler (Roslyn). Its answers are exact (no grep false positives, no missed usages through interfaces) and much smaller than the files they summarize. Use it first for structural questions; read files only for the code you then need to change.

## Which tool for which question

| Question | Tool |
| --- | --- |
| How does feature X work? What happens on `POST /api/orders`? | `trace_flow` (start here: endpoint, method or message type) |
| What is feature X made of? (endpoints, handlers, services, entities) | `feature_map Orders`, then `trace_flow` an endpoint it lists |
| Is the solution loaded? Any load errors? | `workspace_status` |
| What projects exist and how do they reference each other? | `project_graph` |
| Where is `X` defined? (partial or fuzzy names are fine) | `find_symbol` |
| What does type/member `X` look like (signature, docs, members, base types)? | `describe_symbol` |
| What's in this file, without reading it? | `file_outline` |
| Show me the code of just these methods/types (several in one call) | `get_source` |
| Who uses / calls `X`? | `find_references` |
| What implements this interface, overrides this method, derives from this class? | `find_implementations` |
| Full inheritance picture: base chain, inherited interfaces, derived tree, what a member overrides/implements | `type_hierarchy` |
| How does execution reach this code? Which endpoints/jobs end up calling it? | `callers` (tree, several levels up) |
| What does this method do end to end, across services and interfaces? | `callees` (tree, follows single implementations) |
| Which class actually runs for `IFoo`? What lifetime? Where is it registered? | `di_registrations service=IFoo` (no argument lists all registrations) |
| Who handles this MediatR request/notification, and where is it sent? | `message_handlers` |
| Does it compile after my edit? | `diagnostics` (narrow with `file=` or `project=`) |
| Which code handles `GET /api/orders/42`? What HTTP API does this service expose? | `endpoints` (filter with a verb + URL or a route fragment) |
| What entities/tables are there and how do they relate? | `ef_model` (filter with `entity=` or `context=`) |
| What might my change break? Which endpoints/jobs does this diff reach? (before committing or reviewing a branch) | `change_impact` (`scope=working\|staged\|branch`) |
| Would renaming `X` break anything? (not edited yet) | `find_references X newName=<new>` (also strings, comments, implementations, clashes) |

## How to use it well

- **Reuse ids.** Every result line includes an id like `M:Shop.Application.OrderService.PlaceAsync(Shop.Domain.Orders.OrderRequest,System.Threading.CancellationToken)`. Pass that id back to the next tool instead of a name; it is unambiguous. A `path:line` from any result also works, and so does a project prefix (`Catalog.API: OrderPaidHandler.Handle`) for names declared once per service.
- **Batch.** Make independent calls in the same turn, and pass every symbol you need to one `get_source` call.
- **Names work too.** `OrderService`, `OrderService.PlaceAsync`, or `PlaceAsync(OrderRequest)` are accepted. If a name is ambiguous the tool lists candidates with ids; pick one and call again.
- **Read less.** Prefer `describe_symbol` or `file_outline` over opening a file, and `get_source` over reading a whole file when you need one member's body.
- **Trace interfaces properly.** `find_references` on an implementation also reports calls made through the interface it implements, and `find_implementations` resolves interface members to concrete code. Don't grep for method names to do this.
- **Trace flows with call trees.** `callees OrdersController.Create depth=3` shows the whole path through services and repositories, resolving interface calls to their implementations (`IOrderService.PlaceAsync ⇒ OrderService`). `callers` does the reverse. Start with depth 2 and go deeper only where needed.
- **Start feature questions with `trace_flow`.** For "how does POST /api/orders work", call `trace_flow "POST /api/orders"`: one tree from the endpoint through DI-resolved services, MediatR handlers, EF access (`[EF: Order]`) and outgoing HTTP calls. Lines marked "candidates" or "only implementation; no DI registration found" are not confirmed by DI; say so rather than presenting them as fact. For an unfamiliar area, `feature_map <keyword>` first. Use `ef_model` instead of reading DbContext and entity files.
- **Check edits cheaply.** After editing C# files, call `diagnostics` narrowed with `file=` or `project=` instead of running `dotnet build`.
- **Wide results.** For symbols used in many places pass `compact=true` to `find_references`; if a result says details were cut for some projects, call again with `project=`.
- **Respect truncation notes.** When a result says lines were omitted, narrow the query (a `project` filter, a more specific symbol) rather than asking for everything.
- **Paths** in results are relative to the solution folder and include line numbers (`src/Shop.Api/Program.cs:12`), ready to open with the file tools.

## When to fall back to grep / reading files

- Text that isn't C# symbols: string literals, config files (`appsettings.json`), comments, HTML in `.razor`/`.cshtml` files, SQL. C# inside `.razor` files (`@code` methods, component usages) is covered: use the tools.
- When `workspace_status` reports the solution failed to load, or an answer starts with ⚠ about unresolved references: run `dotnet restore` (the server reloads by itself), and until then don't trust empty results.
- Results follow saved edits automatically, so don't restart the server. If an answer looks stale, `workspace_status` shows the snapshot version and last refresh; read the file directly if needed.
