using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class FlowTools(CodeQueries queries)
{
    [McpMeta("anthropic/alwaysLoad", true)]
    [McpServerTool(Name = "trace_flow", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("How does feature/endpoint X work? Best first call: one call tree from an endpoint, any method, a message or integration event, a C# event or a hosted service, resolving DI, Send/Publish handlers, EF, and links across projects (HTTP calls to routes, gRPC, message bus, SignalR, event subscribers). bodies=true to also get the code of the main route in the same call. Use instead of reading files one by one.")]
    public Task<string> TraceFlow(
        [Description("Endpoint ('POST /api/orders' or a URL), method, message/event type, C# event, or hosted service class.")] string start,
        int depth = 4,
        [Description("Also show framework/library and generated-code calls.")] bool includeExternal = false,
        int limit = 80,
        [Description("Also print the source of the members on the route, root first.")] bool bodies = false,
        [Description("Line budget for bodies.")] int maxBodyLines = 200,
        CancellationToken cancellationToken = default)
        => queries.TraceFlowAsync(start, depth, includeExternal, limit, bodies, maxBodyLines, cancellationToken);

    [McpServerTool(Name = "feature_map", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("What makes up feature X? Endpoints, messages, services, entities and their links for a keyword ('Orders'). Use instead of grepping a feature name.")]
    public Task<string> FeatureMap(
        [Description("Feature name, namespace, folder or route fragment.")] string keyword,
        bool includeTests = false,
        CancellationToken cancellationToken = default)
        => queries.FeatureMapAsync(keyword, includeTests, cancellationToken);
}
