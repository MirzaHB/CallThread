# CallThread

A local [MCP](https://modelcontextprotocol.io) server that answers questions about C# solutions using the C# compiler (Roslyn). Claude (or any MCP client) asks things like "who calls `OrderService.PlaceAsync`?" or "what implements `IInventoryClient`?" and gets a short, exact answer instead of grepping and reading whole files.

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
- A C# solution (`.sln` / `.slnx`) or project (`.csproj`) that restores (`dotnet restore`)

## Install in Claude Code

### As a plugin (recommended)

The plugin adds the MCP server and a skill that tells Claude when to use it instead of grep.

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

### From source (local development)

```bash
git clone https://github.com/MirzaHB/CallThread && cd CallThread
dotnet build
claude mcp add callthread -- dotnet run --project /abs/path/to/CallThread/src/CallThread.Server --no-build -- --solution /path/to/YourApp.sln
```

### Choosing the solution

In order of precedence:

1. `--solution <path>`: a `.sln`, `.slnx` or `.csproj`, or a folder containing one.
2. The `CALLTHREAD_SOLUTION` environment variable (same values).
3. Otherwise the nearest `.slnx`/`.sln` in the working directory or its parents, or a single `.csproj` in the working directory.

Other options: `--max-output <chars>` (default 6000, per tool response) and `--log-level <Trace|Debug|Information|Warning|Error>`. Logs go to stderr; stdout carries the MCP protocol.

## Tools

All tools are read-only. Symbols can be given as a simple name (`OrderService`), a qualified name (`OrderService.PlaceAsync`, `PlaceAsync(OrderRequest)`), or the exact id that results print (`M:Shop.Application.OrderService.PlaceAsync(...)`).

| Tool | What it answers |
| --- | --- |
| `workspace_status` | Which solution is loaded, whether it's ready, its projects, load warnings |
| `project_graph` | Projects in dependency order with kind, target framework and project references (optionally NuGet packages) |
| `find_symbol` | Where something is defined, by full, partial or fuzzy name, with kind and project filters |
| `describe_symbol` | Signature, docs, attributes, base types and members of a type or member |
| `file_outline` | The types and member signatures in a file, with line numbers, without the bodies |
| `get_source` | The source of one member or type, without the rest of the file |
| `find_references` | Every usage, grouped by project and file, including calls through interfaces and overrides |
| `find_implementations` | Implementations of interfaces and interface members, overrides, and derived classes |
| `type_hierarchy` | Base chain, inherited interfaces and the full derived/implementing tree of a type; what a member overrides/implements and what overrides it |
| `callers` | Call tree of who calls a method/property, several levels up, including calls through interfaces and base members |
| `callees` | Call tree of what a method calls, in source order, resolving interface/virtual calls to their implementations |

The roadmap (call graphs, DI and ASP.NET endpoint awareness, request flow tracing, change impact, a SQLite index and a VS Code view) is in [PLAN.md](PLAN.md).

## Development

```bash
dotnet build CallThread.slnx          # warnings are errors
dotnet test --project tests/CallThread.Tests
```

- `src/CallThread.Core`: workspace loading, symbol resolution and the query engine. Each query returns the exact text a tool sends back.
- `src/CallThread.Server`: the MCP host (stdio) and thin tool wrappers.
- `tests/fixtures/SampleShop`: a small multi-project solution (API, application, domain, infrastructure, tests) that the tests run against.
- `plugin/`: the Claude Code plugin (MCP config + skill). `.claude-plugin/marketplace.json` makes this repo a plugin marketplace.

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
