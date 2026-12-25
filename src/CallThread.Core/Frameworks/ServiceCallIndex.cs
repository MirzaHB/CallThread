using CallThread.Core.Frameworks.Boundaries;
using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CallThread.Core.Frameworks;

/// <summary>One call from a service to another: an HTTP request to an endpoint, or a gRPC call to its server method.</summary>
/// <param name="Caller">The member that makes the call.</param>
/// <param name="Location">Where it is made.</param>
/// <param name="Endpoint">The endpoint an HTTP call reaches; null for gRPC.</param>
/// <param name="Target">The method on the other side, when there is one (lambda endpoints have none).</param>
public sealed record ServiceCall(ISymbol Caller, Location Location, Endpoint? Endpoint, ISymbol? Target);

/// <summary>
/// Every call between services in the solution, for walking from an endpoint or gRPC method back to the code
/// that calls it. trace_flow resolves the same links in the other direction.
/// </summary>
public sealed class ServiceCallIndex
{
    private static readonly SnapshotCache<ServiceCallIndex> Cache = new();

    private readonly List<ServiceCall> _calls;

    private ServiceCallIndex(List<ServiceCall> calls) => _calls = calls;

    public static Task<ServiceCallIndex> GetAsync(SolutionView view, CancellationToken ct)
        => Cache.GetAsync(view.Solution, () => BuildAsync(view, CancellationToken.None), ct);

    public IEnumerable<ServiceCall> CallsTo(Endpoint endpoint)
        => _calls.Where(c => c.Endpoint is { } e && e.Verb == endpoint.Verb && e.Route == endpoint.Route && e.Location == endpoint.Location);

    /// <summary>gRPC calls to a server method.</summary>
    public IEnumerable<ServiceCall> CallsTo(ISymbol method)
    {
        var id = SymbolText.Id(method.OriginalDefinition);
        return _calls.Where(c => c.Endpoint is null && c.Target is { } t && SymbolText.Id(t) == id);
    }

    private static async Task<ServiceCallIndex> BuildAsync(SolutionView view, CancellationToken ct)
    {
        var context = new FlowBoundaryContext(
            view,
            await EndpointIndex.GetAsync(view, ct).ConfigureAwait(false),
            await MessageHandlerIndex.GetAsync(view, ct).ConfigureAwait(false),
            await DiIndex.GetAsync(view, ct).ConfigureAwait(false),
            () => []);
        var http = await new HttpBoundary().CreateAsync(context, ct).ConfigureAwait(false);
        var grpc = await new GrpcBoundary().CreateAsync(context, ct).ConfigureAwait(false);

        var calls = new List<ServiceCall>();
        var razor = await view.RazorDocumentsAsync(ct).ConfigureAwait(false);
        foreach (var project in view.PrimaryProjects)
        {
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            var usesGrpc = compilation?.GetTypeByMetadataName("Grpc.Core.ClientBase") is not null;
            foreach (var document in project.Documents.Concat(razor.Select(r => r.Document).Where(d => d.Project.Id == project.Id)))
            {
                // Binding every call in a solution is slow, so only look where a client is named.
                var text = (await document.GetTextAsync(ct).ConfigureAwait(false)).ToString();
                var mayUseHttp = text.Contains("HttpClient", StringComparison.Ordinal);
                if (!mayUseHttp && !(usesGrpc && text.Contains("Client", StringComparison.Ordinal))) continue;
                if (document.FilePath is { } path && !RazorMap.IsRazorOutput(await document.GetSyntaxTreeAsync(ct).ConfigureAwait(false))
                    && SolutionView.IsGeneratedPath(path)) continue;

                var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
                var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                if (root is null || model is null) continue;
                foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    if (EnclosingMember(model, invocation, ct) is not { } caller) continue;
                    if (mayUseHttp && http.Classify(invocation, model, caller, ct) is { } request)
                    {
                        calls.AddRange((request.Endpoints ?? []).Select(e => new ServiceCall(caller, invocation.GetLocation(), e, e.Handler?.OriginalDefinition)));
                    }
                    else if (usesGrpc && grpc.Classify(invocation, model, caller, ct) is { } rpc)
                    {
                        calls.AddRange(rpc.Targets.Select(t => new ServiceCall(caller, invocation.GetLocation(), null, t.Member.OriginalDefinition)));
                    }
                }
            }
        }

        return new ServiceCallIndex(calls);
    }

    private static ISymbol? EnclosingMember(SemanticModel model, SyntaxNode node, CancellationToken ct)
    {
        var symbol = model.GetEnclosingSymbol(node.SpanStart, ct);
        while (symbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction }) symbol = symbol.ContainingSymbol;
        return symbol is IMethodSymbol { AssociatedSymbol: { } property } ? property : symbol is IMethodSymbol or IPropertySymbol or IFieldSymbol ? symbol : null;
    }
}
