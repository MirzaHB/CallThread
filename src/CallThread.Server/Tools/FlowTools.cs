using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class FlowTools(CodeQueries queries)
{
    [McpServerTool(Name = "trace_flow", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Best first call for 'how does feature X work': one call tree from an endpoint, method or message type, resolving DI, Send/Publish handlers, EF access and outgoing HTTP.")]
    public Task<string> TraceFlow(
        [Description("Endpoint ('POST /api/orders' or a URL), method, or message type.")] string start,
        int depth = 4,
        [Description("Also show framework/library calls.")] bool includeExternal = false,
        int limit = 80,
        CancellationToken cancellationToken = default)
        => queries.TraceFlowAsync(start, depth, includeExternal, limit, cancellationToken);

    [McpServerTool(Name = "feature_map", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Endpoints, messages, services, entities and their connections for a feature keyword (e.g. 'Orders').")]
    public Task<string> FeatureMap(
        [Description("Feature name, namespace, folder or route fragment.")] string keyword,
        bool includeTests = false,
        CancellationToken cancellationToken = default)
        => queries.FeatureMapAsync(keyword, includeTests, cancellationToken);
}
