using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class WorkspaceTools(CodeQueries queries)
{
    [McpServerTool(Name = "workspace_status", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Shows which C# solution is loaded, whether it is ready, its projects, and any load problems. Call this first if other tools report loading or errors.")]
    public Task<string> WorkspaceStatus(CancellationToken cancellationToken)
        => queries.WorkspaceStatusAsync(cancellationToken);

    [McpServerTool(Name = "project_graph", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the solution's projects in dependency order with kind (web/exe/lib), target framework, path and project references. Use to understand solution layout and layering.")]
    public Task<string> ProjectGraph(
        [Description("Also list NuGet package references per project.")] bool includePackages = false,
        CancellationToken cancellationToken = default)
        => queries.ProjectGraphAsync(includePackages, cancellationToken);
}
