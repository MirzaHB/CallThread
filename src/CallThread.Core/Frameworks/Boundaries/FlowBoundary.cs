using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;

namespace CallThread.Core.Frameworks.Boundaries;

/// <summary>
/// A kind of link that crosses a boundary the plain call graph can't see: an HTTP call to a route,
/// a gRPC client to its server, a message bus publish to its handlers, a C# event to its subscribers.
/// trace_flow asks every registered boundary about each node of a member body before its own
/// classification, so a boundary can take over a call (e.g. <c>HttpClient.SendAsync</c>) or add a link
/// for syntax the walker otherwise ignores (<c>E?.Invoke()</c>).
/// </summary>
public interface IFlowBoundary
{
    /// <summary>Builds (or fetches a cached) resolver for one solution snapshot.</summary>
    Task<IFlowBoundaryResolver> CreateAsync(FlowBoundaryContext context, CancellationToken ct);
}

/// <summary>Per-solution resolver for one boundary kind.</summary>
public interface IFlowBoundaryResolver
{
    /// <summary>
    /// The link a syntax node makes, or null when this boundary doesn't apply. Called for every
    /// descendant node of a walked member body, in source order; keep the fast path cheap
    /// (check the node type first).
    /// </summary>
    FlowLink? Classify(SyntaxNode node, SemanticModel model, ISymbol member, CancellationToken ct);
}

/// <summary>What a boundary resolver may use: the solution and the shared framework indexes.</summary>
/// <param name="View">The loaded solution.</param>
/// <param name="Endpoints">HTTP endpoints (minimal APIs and controllers).</param>
/// <param name="Messages">MediatR-style handlers and dispatches.</param>
/// <param name="Di">DI registrations.</param>
/// <param name="CreatedAlongPath">
/// Types created with <c>new</c> in the members walked so far, in walk order. Lets a publish whose
/// argument is typed as a base type (<c>PublishAsync(IntegrationEvent e)</c>) name the concrete events.
/// </param>
public sealed record FlowBoundaryContext(
    SolutionView View,
    EndpointIndex Endpoints,
    MessageHandlerIndex Messages,
    DiIndex Di,
    Func<IReadOnlyList<MessageCreation>> CreatedAlongPath);

/// <summary>
/// One cross-boundary link found in a member body.
/// </summary>
/// <param name="Key">De-duplication key within one member body (e.g. "http:POST /api/orders").</param>
/// <param name="Text">The node text, e.g. <c>[HTTP] POST /api/orders/</c>.</param>
/// <param name="Targets">Code on the other side to continue the trace into; empty when unresolved.</param>
/// <param name="Summary">Short label for feature_map (e.g. "[HTTP] POST /api/orders"); defaults to <paramref name="Text"/>.</param>
public sealed record FlowLink(string Key, string Text, IReadOnlyList<FlowTarget> Targets, string? Summary = null)
{
    /// <summary>For an HTTP call: the endpoints it reaches, including those handled by a lambda.</summary>
    public IReadOnlyList<Endpoint>? Endpoints { get; init; }
}

/// <summary>A member on the other side of a boundary.</summary>
/// <param name="Member">The member to continue into (must have a body in the solution).</param>
/// <param name="Text">How to show it, e.g. <c>Ordering.API: OrdersApi.CreateOrderAsync</c>.</param>
public sealed record FlowTarget(ISymbol Member, string Text);

/// <summary>The registered boundaries, in priority order (first match wins for a node).</summary>
public static class FlowBoundaries
{
    /// <summary>
    /// Each boundary lane adds one line here. Keep one boundary per file under Frameworks/Boundaries.
    /// </summary>
    public static IReadOnlyList<IFlowBoundary> All { get; } =
    [
        new HttpBoundary(),
        new GrpcBoundary(),
        new BusBoundary(),
        new SignalRBoundary(),
        new EventBoundary(),
    ];
}
