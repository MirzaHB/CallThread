using System.ComponentModel;
using CallThread.Core.Queries;
using ModelContextProtocol.Server;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class FrameworkWebTools(CodeQueries queries)
{
    [McpServerTool(Name = "endpoints", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Which code serves this route? ASP.NET Core endpoints (controllers, minimal APIs) as 'VERB /route  Handler  path:line'. Use instead of grep for routes.")]
    public Task<string> Endpoints(
        [Description("'POST /api/orders', a URL, verb or route fragment.")] string? filter = null,
        [Description("Only this project.")] string? project = null,
        int limit = 100,
        CancellationToken cancellationToken = default)
        => queries.EndpointsAsync(filter, project, limit, cancellationToken);

    [McpServerTool(Name = "ef_model", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("What is the database model? EF Core DbContexts, entities, keys, tables and navigations. Use instead of reading entity and DbContext files.")]
    public Task<string> EfModel(
        string? context = null,
        string? entity = null,
        CancellationToken cancellationToken = default)
        => queries.EfModelAsync(context, entity, cancellationToken);
}
