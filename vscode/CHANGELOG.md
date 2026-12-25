# Changelog

## 0.1.0

- The graph reads from top to bottom in the order the code runs, from the page to the database, and opens at a readable size.
- Follows changes across services: from an endpoint to the code that calls it over HTTP, and from a gRPC method to its clients.
- `.razor` files are part of the graph; components with a route are entry points.
- Unchanged helpers are folded away in larger graphs. *Show helpers* brings them back.

- Works with the real `change_impact` tool; opt-in end-to-end tests on SampleShop.
- Tree marks indirect (message) links, names DI implementations, shows endpoint tags.
- Graph routes long edges around nodes and keeps message types next to their handlers.

- Change Impact view in the Source Control sidebar: changed members, callers up to entry points, entities, other changed files.
- Impact graph webview.
- Scopes: uncommitted, staged, branch vs base.
- Starts the CallThread MCP server over stdio; falls back to listing changed files when the server has no `change_impact` tool; bundled demo data.
