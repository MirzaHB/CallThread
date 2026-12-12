using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class WorkspaceTools(CodeQueries queries)
{
    [McpServerTool(Name = "workspace_status", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Is the solution loaded? Readiness, projects, load problems and index state. Call if other tools report loading or errors.")]
    public Task<string> WorkspaceStatus(CancellationToken cancellationToken)
        => queries.WorkspaceStatusAsync(cancellationToken);

    [McpServerTool(Name = "project_graph", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Which projects exist and what depends on what? Kind, target framework, path, references. Use instead of reading .csproj files.")]
    public Task<string> ProjectGraph(
        [Description("Also list NuGet packages.")] bool includePackages = false,
        CancellationToken cancellationToken = default)
        => queries.ProjectGraphAsync(includePackages, cancellationToken);
}
