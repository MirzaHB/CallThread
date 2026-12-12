using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class DiagnosticsTools(CodeQueries queries)
{
    [McpServerTool(Name = "diagnostics", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists C# compiler errors and warnings (no analyzers) grouped by file with line numbers. Reflects the files on disk now, including edits made since the last build. " +
        "Use after editing code to check it compiles, instead of running a full build. Narrow with project or file.")]
    public Task<string> Diagnostics(
        [Description("Only this project (name as shown by project_graph).")] string? project = null,
        [Description("Only this file: solution-relative path, absolute path or unique file name.")] string? file = null,
        [Description("'error' for errors only, 'warning' for errors and warnings (default), 'all' to include info.")] string severity = "warning",
        [Description("Maximum diagnostics to list (default 50).")] int limit = 50,
        CancellationToken cancellationToken = default)
        => queries.DiagnosticsAsync(project, file, severity, limit, cancellationToken);
}
