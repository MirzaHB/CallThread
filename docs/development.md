# Development

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download). The VS Code extension needs Node 22.12 or newer, and
the benchmarks need Python 3.10 or newer.

```bash
dotnet build CallThread.slnx                      # warnings are errors
dotnet test --project tests/CallThread.Tests      # about 30 seconds
dotnet format CallThread.slnx                     # CI checks formatting
python3 -m unittest discover -s benchmarks/tests
(cd vscode && npm ci && npm run check)
```

| Folder | |
| --- | --- |
| `src/` | The server; see [architecture.md](architecture.md) |
| `tests/CallThread.Tests` | Tests, including end-to-end tests over MCP |
| `tests/fixtures*` | Small solutions the tests load: a layered shop, and one per framework boundary and platform problem |
| `plugin/` | Claude Code plugin: server config, skill and hook |
| `vscode/` | VS Code extension that shows `change_impact` for pending changes |
| `benchmarks/` | Live sessions and response-size checks |

## Snapshot tests

The text a tool returns is the product, so tests pin it in `tests/CallThread.Tests/Snapshots`. After an intended change,
regenerate and review the diff:

```bash
CALLTHREAD_UPDATE_SNAPSHOTS=1 dotnet test --project tests/CallThread.Tests
git diff tests/CallThread.Tests/Snapshots
```

## Trying a local build

Point Claude Code at the build output, and reconnect in `/mcp` after rebuilding:

```bash
dotnet build -c Release
claude mcp add callthread --scope user -- dotnet "$PWD/src/CallThread.Server/bin/Release/net10.0/callthread.dll"
```

To try the whole plugin, pack the tool into a local NuGet feed first. Re-run the script after every change:

```bash
./scripts/pack-local.sh
claude plugin marketplace add "$PWD"
claude plugin install callthread@callthread
```

Undo the feed with `dotnet nuget remove source callthread-local`.

## Does the model use it?

`scripts/tool-usage.py` reads Claude Code's session transcripts and reports how many C# lookups went through CallThread:

```bash
python3 scripts/tool-usage.py --project ~/path/to/your/repo --last 3 --verbose
```

The plugin's hook (`plugin/hooks/csharp-nudge.sh`) never blocks, denies or asks: it only adds context, at most twice per session (`CALLTHREAD_NUDGE_MAX` changes that), and exits silently on anything unexpected. It keeps a small per-session counter under the plugin's data folder and forgets sessions after three days. Turn it off with `CALLTHREAD_NUDGE=0` in the environment Claude Code starts in. It is a POSIX `sh` script, so it runs on macOS and Linux; on Windows it needs Git for Windows (Claude Code runs hooks through Git Bash), and without it the hook simply doesn't run.

## Releasing

Keep the version the same in `Directory.Build.props`, `src/CallThread.Server/.mcp/server.json`,
`plugin/.claude-plugin/plugin.json` and `vscode/package.json`. `dotnet pack src/CallThread.Server -c Release` builds the
`CallThread` tool package.
