using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using CallThread.Core.Symbols;

namespace CallThread.Core.Frameworks.Boundaries;

/// <summary>
/// gRPC client → server: a call on a generated client (<c>Basket.BasketClient.GetBasketAsync</c>, a
/// <c>Grpc.Core.ClientBase&lt;T&gt;</c>) links to the server class overriding the generated
/// <c>Basket.BasketBase.GetBasket</c> of the same proto service. Client and server projects compile
/// their own generated copies, so services are matched by their proto name (the generated
/// <c>__ServiceName</c> constant), not by symbol identity.
/// </summary>
public sealed class GrpcBoundary : IFlowBoundary
{
    private static readonly ConditionalWeakTable<Solution, Task<GrpcIndex>> Cache = new();

    public async Task<IFlowBoundaryResolver> CreateAsync(FlowBoundaryContext context, CancellationToken ct)
    {
        var view = context.View;
        var index = await Cache.GetValue(view.Solution, _ => Task.Run(() => GrpcIndex.BuildAsync(view, CancellationToken.None)))
            .WaitAsync(ct).ConfigureAwait(false);
        return new Resolver(view, index);
    }

    private sealed class Resolver(SolutionView view, GrpcIndex index) : IFlowBoundaryResolver
    {
        public FlowLink? Classify(SyntaxNode node, SemanticModel model, ISymbol member, CancellationToken ct)
        {
            if (node is not InvocationExpressionSyntax invocation) return null;
            var info = model.GetSymbolInfo(invocation, ct);
            if ((info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null)) is not IMethodSymbol method) return null;
            if (method.ContainingType is not { } client || !IsGeneratedClient(client) || client.ContainingType is not { IsStatic: true } service)
                return null;

            var serviceName = GrpcIndex.ServiceName(service);
            var rpc = RpcName(method, service);
            var label = $"[gRPC] {ShortName(serviceName)}/{rpc}";
            var targets = index.Implementations(serviceName, rpc)
                .Select(m => new FlowTarget(m, $"{ProjectName(m)}: {m.ContainingType.Name}.{m.Name}"))
                .ToList();
            var text = targets.Count == 0 ? label + " (no server implementation in the solution)" : label;
            return new FlowLink("grpc:" + serviceName + "/" + rpc, text, targets, label);
        }

        private string ProjectName(ISymbol symbol)
            => symbol.Locations.FirstOrDefault(l => l.IsInSource) is { } l && view.ProjectOf(l) is { } p ? SolutionView.DisplayName(p) : "?";
    }

    /// <summary>A generated client: derives from <c>Grpc.Core.ClientBase&lt;T&gt;</c> (or <c>ClientBase</c>).</summary>
    private static bool IsGeneratedClient(INamedTypeSymbol type)
    {
        for (var t = type.BaseType; t is not null; t = t.BaseType)
        {
            if (t.Name == "ClientBase" && t.ContainingNamespace?.ToDisplayString() == "Grpc.Core") return true;
        }

        return false;
    }

    /// <summary>
    /// The rpc a client method calls: generated clients have <c>X</c>, <c>XAsync</c> (unary) and plain
    /// <c>X</c> for streaming calls; a <c>__Method_X</c> field confirms the name.
    /// </summary>
    private static string RpcName(IMethodSymbol method, INamedTypeSymbol service)
    {
        var name = method.Name;
        if (name.EndsWith("Async", StringComparison.Ordinal) && name.Length > 5)
        {
            var trimmed = name[..^5];
            if (service.GetMembers("__Method_" + trimmed).Length > 0 || service.GetMembers("__Method_" + name).Length == 0)
                return trimmed;
        }

        return name;
    }

    /// <summary>"basket.Basket" → "Basket".</summary>
    private static string ShortName(string serviceName)
    {
        var dot = serviceName.LastIndexOf('.');
        return dot < 0 ? serviceName : serviceName[(dot + 1)..];
    }

    /// <summary>Server implementations of each proto service in the solution.</summary>
    private sealed class GrpcIndex
    {
        private readonly Dictionary<string, List<INamedTypeSymbol>> _servers;

        private GrpcIndex(Dictionary<string, List<INamedTypeSymbol>> servers) => _servers = servers;

        public static async Task<GrpcIndex> BuildAsync(SolutionView view, CancellationToken ct)
        {
            var servers = new Dictionary<string, List<INamedTypeSymbol>>(StringComparer.Ordinal);
            foreach (var project in view.PrimaryProjects)
            {
                var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
                if (compilation?.GetTypeByMetadataName("Grpc.Core.ServerCallContext") is null) continue;
                foreach (var type in SourceClasses(compilation.Assembly.GlobalNamespace))
                {
                    if (type.IsAbstract || type.IsStatic || ServerBaseService(type) is not { } service) continue;
                    if (!type.Locations.Any(l => l.IsInSource && !SolutionView.IsGenerated(l))) continue;
                    var key = ServiceName(service);
                    if (!servers.TryGetValue(key, out var list)) servers[key] = list = [];
                    list.Add(type);
                }
            }

            return new GrpcIndex(servers);
        }

        /// <summary>The overriding methods for one rpc, one per server class, ordered by project and type name.</summary>
        public IEnumerable<IMethodSymbol> Implementations(string serviceName, string rpc)
        {
            if (!_servers.TryGetValue(serviceName, out var types)) yield break;
            foreach (var type in types.OrderBy(t => t.ToDisplayString(), StringComparer.Ordinal))
            {
                for (var t = type; t is not null && !IsGeneratedServerBase(t); t = t.BaseType)
                {
                    var method = t.GetMembers(rpc).OfType<IMethodSymbol>().FirstOrDefault(m => m.IsOverride);
                    if (method is null) continue;
                    yield return method;
                    break;
                }
            }
        }

        /// <summary>The generated service class (e.g. static <c>Basket</c>) whose <c>XBase</c> this type derives from.</summary>
        private static INamedTypeSymbol? ServerBaseService(INamedTypeSymbol type)
        {
            for (var t = type.BaseType; t is not null; t = t.BaseType)
            {
                if (IsGeneratedServerBase(t)) return t.ContainingType;
            }

            return null;
        }

        private static bool IsGeneratedServerBase(INamedTypeSymbol type)
            => type.IsAbstract && type.ContainingType is { IsStatic: true } service
               && (type.GetAttributes().Any(a => a.AttributeClass?.Name == "BindServiceMethodAttribute")
                   || (type.Name.EndsWith("Base", StringComparison.Ordinal) && service.GetMembers("__ServiceName").Length > 0));

        private static IEnumerable<INamedTypeSymbol> SourceClasses(INamespaceSymbol ns)
        {
            foreach (var member in ns.GetMembers())
            {
                switch (member)
                {
                    case INamespaceSymbol child:
                        foreach (var t in SourceClasses(child)) yield return t;
                        break;
                    case INamedTypeSymbol { TypeKind: TypeKind.Class } type:
                        yield return type;
                        foreach (var nested in type.GetTypeMembers().Where(n => n.TypeKind == TypeKind.Class))
                            yield return nested;
                        break;
                }
            }
        }

        public static string ServiceName(INamedTypeSymbol service)
            => service.GetMembers("__ServiceName").OfType<IFieldSymbol>().FirstOrDefault() is { HasConstantValue: true, ConstantValue: string name }
                ? name
                : service.ToDisplayString();
    }
}
