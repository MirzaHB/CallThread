# `change_impact` contract (schema version 1)

This is the contract between the CallThread MCP server and the VS Code extension
for the `change_impact` tool. `test/e2e.test.ts` checks the two against each other on
the SampleShop fixture. Changes to the shape bump `schemaVersion`.

The TypeScript source of truth is `src/contract.ts` (types plus a runtime
validator the extension applies to every response).

## Request

Tool name: `change_impact`. All arguments are optional.

| Argument | Type | Default | Meaning |
| --- | --- | --- | --- |
| `scope` | `"working"` \| `"staged"` \| `"branch"` | `"working"` | `working`: staged + unstaged changes vs `HEAD`. `staged`: index vs `HEAD`. `branch`: working tree vs the merge base with `base`. |
| `base` | string | upstream of the current branch, else `origin/HEAD`, else `main` | Git ref for `scope: "branch"`. Ignored otherwise. |
| `changes` | `FileChange[]` | (server runs git itself) | Pre-computed changed ranges. When present the server must use these instead of running git, so the extension and server agree on exactly what changed. |
| `depth` | int | `4` | Max caller hops walked up from each changed symbol. Entry points stop the walk early. |
| `calleeDepth` | int | `1` | Hops walked down (callees, DI resolutions, EF entities). |
| `maxNodes` | int | `200` | Node budget. Over budget, drop the farthest nodes first and set `truncated`. Changed nodes are always kept, even past the budget. |
| `includeTests` | bool | `false` | Include callers in test projects. |
| `format` | `"json"` \| `"text"` | `"text"` | `json` returns this contract. `text` is the compact tree for Claude and is not covered here. |

```ts
interface FileChange {
  path: string;            // relative to the git root, forward slashes
  status: "added" | "modified" | "deleted" | "renamed";
  oldPath?: string;        // for renames
  hunks: { oldStart: number; oldLines: number; newStart: number; newLines: number }[];
}
```

Hunks use `git diff --unified=0` numbering: 1-based, `newLines: 0` means a pure
deletion after line `newStart`. Deleted members are found from the old-side range
(the server can read the old text with `git show <base>:<path>`).

## Response

With `format: "json"` the server returns the object below **both** as the MCP
`structuredContent` and as JSON text in `content[0].text` (clients without
structured output support read the text). `isError: true` with a plain text
message is used for failures (no solution, git missing, workspace not loaded).

```ts
interface ChangeImpact {
  schemaVersion: 1;
  solutionRoot: string;            // absolute path; node paths are relative to it
  scope: "working" | "staged" | "branch";
  base?: { ref: string; commit: string };  // branch: the base ref and merge base; working/staged: { ref: "HEAD", commit }
  summary: {
    changedSymbols: number;        // nodes with `change`
    affectedEntryPoints: number;   // endpoint/handler/hostedService nodes and pages reached
    entities: number;              // entity nodes reached
  };
  nodes: ImpactNode[];
  edges: ImpactEdge[];
  unmapped?: { path: string; reason: string }[]; // changed files with no C# symbols (e.g. .json, .ts, a deleted .razor file)
  truncated?: boolean;
  truncationHint?: string;          // e.g. "37 more callers; raise maxNodes or depth"
  warnings?: string[];              // e.g. "workspace still loading; results partial"
}

interface ImpactNode {
  id: string;            // Roslyn doc-comment id for C# symbols ("M:Shop.Orders.OrderService.Place(Shop.Orders.OrderRequest)");
                         // synthetic ids for others: "endpoint:POST /api/orders", "entity:Shop.Domain.Order", "frontend:web/src/api/orders.ts#createOrder"
  kind: "type" | "method" | "constructor" | "property" | "field" | "event"
      | "endpoint" | "handler" | "hostedService" | "entity" | "frontend" | "external";
  name: string;          // short display name: "OrderService.PlaceAsync", "POST /api/orders"
  signature?: string;    // "Task<OrderDto> PlaceAsync(OrderRequest request)"
  project?: string;      // "Shop.Api"
  location?: { path: string; line: number; endLine?: number }; // 1-based, relative to solutionRoot
  change?: {
    type: "added" | "modified" | "removed";
    linesAdded: number;
    linesRemoved: number;
    signatureChanged?: boolean;    // public shape changed, not just the body
  };
  endpoint?: { method: string; route: string };  // for kind "endpoint" (and "frontend" calls)
  distance?: number;     // hops from the nearest changed node (0 = changed)
  tags?: string[];       // free-form, shown as badges: "public-api", "test", "migration?", "ef-entity", "hosted-service", "page /checkout"
}

interface ImpactEdge {
  from: string;          // node id
  to: string;            // node id
  kind: "calls" | "implements" | "overrides" | "di_resolves" | "routes_to"
      | "handles" | "uses_entity" | "references_type" | "http_calls";
  confidence?: "exact" | "high" | "medium";   // default "exact"; links matched by URL are "medium"
  location?: { path: string; line: number };  // where the call/reference is
}
```

### Edge direction

`from` depends on `to`: it is always "who uses whom".

| Edge | from | to |
| --- | --- | --- |
| `calls` | caller method | callee method |
| `implements` / `overrides` | implementation member | interface / base member |
| `di_resolves` | interface (or member) | concrete implementation chosen by DI |
| `routes_to` | endpoint | handler method |
| `handles` | handler (MediatR etc.) | request/notification type |
| `uses_entity` | method | entity |
| `references_type` | member | type |
| `http_calls` | code that calls it over HTTP | endpoint |

So "what is affected by a change to X" is the walk over **incoming** edges from X
(callers, up to endpoints and frontends), and "what X touches" is the walk over
outgoing edges (callees, entities).

### Rules the extension relies on

1. Every `from`/`to` refers to a node in `nodes`. Unknown ids are dropped with a warning.
2. Node ids are unique; the same symbol in several target frameworks appears once.
3. Paths are relative to `solutionRoot` with forward slashes; the extension joins them to open files.
4. An empty change set returns `nodes: []`, not an error.
5. `schemaVersion` other than `1` makes the extension show "server is newer than this extension" instead of guessing.

## Semantics the server implements

These settle cases the shapes above leave open.

1. **Handlers.** Message handlers (`kind: "handler"`) count as entry points, but the
   caller walk continues through them to whoever sends the message. A send is a
   `calls` edge from the sender to the handler with `confidence: "high"`, plus the
   message type as a node and a `handles` edge from the handler to it.
2. **DI.** `di_resolves` appears only when a DI registration exists. Without one, the
   upward link from an implementation to its interface is `implements`/`overrides`.
3. **Callee depth.** The DI-resolved implementation of an interface the change calls
   sits one hop past `calleeDepth`, so `calleeDepth: 1` still shows which class runs.
4. **Removed members** keep their old-file line numbers in `location`, and the file may no longer contain them.
5. **Scopes.** `staged` reads the git index, not the working tree. `base` is
   `{ ref: "HEAD", commit }` for `working` and `staged`.
6. **Untracked files** count as added.
7. **Test callers.** With `includeTests: false` the number of hidden test callers is only
   reported in `format: "text"`, not in JSON.
8. **Endpoint auth** goes in the endpoint node's `tags` (for example `"auth"`).
9. **Signature changes.** A changed parameter list is one `modified` node with
   `signatureChanged: true` under the new id, not a removed node plus an added node.
10. **Lambda endpoints** (`app.MapPost("/x", (…) => …)`) are attributed to the method that declares them.
11. **Razor.** A `.razor`/`.cshtml` file is one node (`kind: "frontend"`, named after the file, at line 1) that stands
   for its markup; members of its code blocks are ordinary nodes at their own lines. A component with a route is a page:
   it is tagged `page <route>` and counts as an entry point.
12. **Calls between services.** The walk continues from an endpoint to the code in the solution that requests it over HTTP
   (`http_calls`, matched by verb and URL), and from a gRPC server method to its clients (`calls`, `confidence: "high"`).
13. **Wrapped messages.** A message sent inside a generic wrapper (`IdentifiedCommand<CreateOrderCommand, bool>`) links the
   sender to the inner message's handler.
14. **Truncation.** Changed nodes are never dropped. When other nodes are, `truncated` is set.

## Discovery

The server lists only its core tools by default, so the extension starts it with
`CALLTHREAD_TOOLS=change_impact` and calls `tools/list` after connecting. If the tool is
missing it falls back to listing changed files from git with no
symbol mapping, and offers the bundled demo data so the UI can be explored.
