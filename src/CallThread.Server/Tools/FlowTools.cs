using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class FlowTools(CodeQueries queries)
{
    [McpMeta("anthropic/alwaysLoad", true)]
    [McpServerTool(Name = "trace_flow", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("How does feature/endpoint X work? Best first call: one call tree from an endpoint, method or message, resolving DI, Send/Publish handlers, C# event subscribers, SignalR client/hub calls, EF and outgoing HTTP. Use instead of reading files one by one.")]
    public Task<string> TraceFlow(
        [Description("Endpoint ('POST /api/orders' or a URL), method, event, or message type.")] string start,
        int depth = 4,
        [Description("Also show framework/library calls.")] bool includeExternal = false,
        int limit = 80,
        CancellationToken cancellationToken = default)
        => queries.TraceFlowAsync(start, depth, includeExternal, limit, cancellationToken);

    [McpServerTool(Name = "feature_map", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("What makes up feature X? Endpoints, messages, services, entities and their links for a keyword ('Orders'). Use instead of grepping a feature name.")]
    public Task<string> FeatureMap(
        [Description("Feature name, namespace, folder or route fragment.")] string keyword,
        bool includeTests = false,
        CancellationToken cancellationToken = default)
        => queries.FeatureMapAsync(keyword, includeTests, cancellationToken);
}
