using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class FlowTools(CodeQueries queries)
{
    [McpServerTool(Name = "trace_flow", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Traces what happens when a feature runs, as one call tree: start from an HTTP endpoint (\"POST /api/orders\", a URL or route fragment), " +
        "a method, or a MediatR message type. Interface calls are resolved to the class DI actually registers ('⇒ OrderService (DI: Scoped, DependencyInjection.cs:14)'), " +
        "Send/Publish calls jump to their handlers, EF Core access is tagged [EF: Order] / [EF save: ShopDbContext] and outgoing HttpClient calls [HTTP out]. " +
        "Framework calls are hidden. The best first call for 'how does feature X work' or 'what happens on POST /x'.")]
    public Task<string> TraceFlow(
        [Description("Endpoint (\"POST /api/orders\", \"/api/orders/42\"), method (OrdersController.Create, or an id printed by another tool) or message type (PlaceOrderCommand).")] string start,
        [Description("Levels to follow (1-8).")] int depth = 4,
        [Description("Also list framework/library calls (as leaves).")] bool includeExternal = false,
        [Description("Maximum nodes in the tree.")] int limit = 80,
        CancellationToken cancellationToken = default)
        => queries.TraceFlowAsync(start, depth, includeExternal, limit, cancellationToken);

    [McpServerTool(Name = "feature_map", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("One-call orientation for a feature: given a keyword (feature name, namespace segment or folder, e.g. 'Orders'), lists its HTTP endpoints, " +
        "MediatR messages and handlers, DI-registered services, EF entities and other types, plus a short 'Connections' list of who calls what " +
        "(resolved through DI and message handlers). Use before reading any files in an unfamiliar area, then trace_flow an endpoint for detail.")]
    public Task<string> FeatureMap(
        [Description("Feature keyword: a type-name fragment, namespace segment, folder name or route fragment (case-insensitive; plural/singular both match).")] string keyword,
        [Description("Include types from test projects.")] bool includeTests = false,
        CancellationToken cancellationToken = default)
        => queries.FeatureMapAsync(keyword, includeTests, cancellationToken);
}
