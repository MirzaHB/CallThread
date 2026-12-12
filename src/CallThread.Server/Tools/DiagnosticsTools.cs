using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class DiagnosticsTools(CodeQueries queries)
{
    [McpServerTool(Name = "diagnostics", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Does it compile? Compiler errors and warnings by file for the code on disk now. Use instead of dotnet build to check an edit.")]
    public Task<string> Diagnostics(
        [Description("Only this project.")] string? project = null,
        [Description("Only this file.")] string? file = null,
        [Description("error, warning (default) or all.")] string severity = "warning",
        int limit = 50,
        CancellationToken cancellationToken = default)
        => queries.DiagnosticsAsync(project, file, severity, limit, cancellationToken);
}
