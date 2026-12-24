# Architecture

```
Claude Code, VS Code, any MCP client
        │  MCP over stdio
        ▼
CallThread.Server   tool definitions, options, warm-up          (thin)
        │
        ▼
CallThread.Core     Workspace     loads the solution, follows edits
                    Symbols       names and locations ⇄ Roslyn symbols
                    Frameworks    DI, endpoints, messages, EF Core
                      Boundaries  HTTP, gRPC, message bus, SignalR, C# events
                    Queries       one method per tool; returns the exact text a client sees
                    Impact        git diff → affected symbols and entry points
        │
        ▼
CallThread.Index    SQLite index for answers while the solution loads
```

`Core` doesn't know about MCP, so queries are tested directly against the text they return.

## From a name to an answer

1. **Load.** `WorkspaceHost` opens the solution with `MSBuildWorkspace` in the background and publishes immutable
   snapshots. A file watcher applies saved edits to the current snapshot; project-file changes trigger a new evaluation.
2. **Warm up.** The solution is compiled as soon as it is loaded, so the first question doesn't wait for it.
3. **Resolve.** `SymbolResolver` turns what the caller typed into symbols. An ambiguous name returns candidates, never a guess.
4. **Query.** Roslyn's `SymbolFinder` and semantic models answer. Framework indexes are built once per snapshot and shared
   by concurrent queries (`SnapshotCache`).
5. **Render.** Answers are compact text with a size limit. When something is cut, the answer says what and how to narrow it.

## How `trace_flow` crosses the gaps

A plain call graph ends wherever code reaches the next step without calling it. `trace_flow` walks method bodies and bridges
those places:

| Gap | Bridge |
| --- | --- |
| Interface call → class | The class the app registers in DI, read from its `IServiceCollection` calls |
| `Send`/`Publish` → handler | The handler for the message's type. Type arguments are carried along the path, so generic wrappers resolve to the inner command |
| `HttpClient` call → endpoint | Verb and route template, narrowed by the client's service name |
| gRPC client → server | The class that overrides the generated service base |
| Event bus publish → subscribers | The event's type name, because each service has its own copy of the class |
| C# event or SignalR → handlers | `+=` subscriptions, hub methods and `.On(...)` registrations |
| `.razor` file → C# | The `#line` directives in Razor's generated code |

Links that aren't certain are labelled ("only implementation; no DI registration found", "candidates"). The result shows
what the code *can* reach. It doesn't evaluate conditions, reflection or runtime configuration.

## The index (`.callthread/index.db`)

Loading a large solution with MSBuild can take tens of seconds. CallThread therefore keeps a small SQLite index next to the solution, in `.callthread/index.db`, and answers `find_symbol`, `project_graph`, `endpoints`, `di_registrations` (list form) and `message_handlers` from it instantly while the live workspace is still loading (those answers start with `(from index built …; live analysis still loading)`). Everything else waits for the live workspace, and once it's ready every tool answers live.

- **What's stored:** derived facts only. Projects, files with a content hash, and every declared type and member (id, kind, signature, location). Framework facts too: ASP.NET endpoints (`endpoints`), DI registrations (`di_registrations`) and MediatR-style messages with their handlers and send/publish sites (`messages`, `message_handlers`, `message_dispatches`), stored with the exact text the live tools print so cold-start answers match them. Questions that need the compiler (for example `di_registrations service=…`, which also lists injection sites) wait for the live workspace. No source code, syntax trees or method bodies.
- **Size:** roughly 0.5 KB per declared symbol: 1.0 MB for eShop (1,845 symbols) and 17 MB for nopCommerce (36,205 symbols).
- **Freshness:** after the solution loads, and after every change the file watcher picks up, only files whose content hash changed are re-indexed, in the background. Queries never wait for indexing.
- **Safety:** the folder gets its own `.gitignore` (`*`), so the index is never committed and your `.gitignore` is left alone. An index written by a different CallThread version is deleted and rebuilt. If the folder can't be written, indexing turns itself off and everything else keeps working.
- **Flags:** `--no-index` (or `CALLTHREAD_INDEX=false`) turns it off. `--index-path <file>` stores it elsewhere.
- **Reading it yourself:** the `symbol_list` view shows symbols with their file paths, e.g. `SELECT id, file, line FROM symbol_list WHERE name = 'PlaceAsync'`.

