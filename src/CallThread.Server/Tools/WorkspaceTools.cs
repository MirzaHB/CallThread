using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class WorkspaceTools(CodeQueries queries)
{
    [McpServerTool(Name = "workspace_status", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Loaded solution, readiness, projects, load problems and index state. Call first if other tools report loading or errors.")]
    public Task<string> WorkspaceStatus(CancellationToken cancellationToken)
        => queries.WorkspaceStatusAsync(cancellationToken);

    [McpServerTool(Name = "project_graph", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Projects in dependency order: kind, target framework, path, project references.")]
    public Task<string> ProjectGraph(
        [Description("Also list NuGet packages.")] bool includePackages = false,
        CancellationToken cancellationToken = default)
        => queries.ProjectGraphAsync(includePackages, cancellationToken);
}
