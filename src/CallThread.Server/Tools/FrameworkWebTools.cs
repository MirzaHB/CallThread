using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class FrameworkWebTools(CodeQueries queries)
{
    [McpServerTool(Name = "endpoints", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("ASP.NET Core endpoints (controllers and minimal APIs) as 'VERB /route  Handler  path:line'.")]
    public Task<string> Endpoints(
        [Description("'POST /api/orders', a URL, verb or route fragment.")] string? filter = null,
        [Description("Only this project.")] string? project = null,
        int limit = 100,
        CancellationToken cancellationToken = default)
        => queries.EndpointsAsync(filter, project, limit, cancellationToken);

    [McpServerTool(Name = "ef_model", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("EF Core model from source: DbContexts, entities, DbSets, keys, tables and navigations.")]
    public Task<string> EfModel(
        string? context = null,
        string? entity = null,
        CancellationToken cancellationToken = default)
        => queries.EfModelAsync(context, entity, cancellationToken);
}
