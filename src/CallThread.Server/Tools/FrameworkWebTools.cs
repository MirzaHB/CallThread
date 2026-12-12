using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class FrameworkWebTools(CodeQueries queries)
{
    [McpServerTool(Name = "endpoints", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists ASP.NET Core HTTP endpoints: attribute-routed controller actions and minimal APIs (MapGet/MapPost/..., including MapGroup prefixes), " +
        "as 'VERB /route  Handler  path:line [auth]'. Use to find which code handles a URL, or to see a service's API surface without reading controllers.")]
    public Task<string> Endpoints(
        [Description("Optional filter: 'POST /api/orders', a concrete URL like '/api/orders/42' (matches route templates), a verb, or a route fragment like 'catalog'.")] string? filter = null,
        [Description("Only endpoints declared in this project (name as shown by project_graph).")] string? project = null,
        [Description("Maximum endpoints to list (default 100).")] int limit = 100,
        CancellationToken cancellationToken = default)
        => queries.EndpointsAsync(filter, project, limit, cancellationToken);

    [McpServerTool(Name = "ef_model", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Shows the EF Core model from source: each DbContext, its entities with DbSet names, keys, table names and column counts, and navigations " +
        "('Customer → Customer', 'Lines →* OrderLine'). Reads OnModelCreating/IEntityTypeConfiguration for ToTable, HasKey, Ignore and owned types. No database needed.")]
    public Task<string> EfModel(
        [Description("Only this DbContext (type name).")] string? context = null,
        [Description("Only this entity (type name).")] string? entity = null,
        CancellationToken cancellationToken = default)
        => queries.EfModelAsync(context, entity, cancellationToken);
}
