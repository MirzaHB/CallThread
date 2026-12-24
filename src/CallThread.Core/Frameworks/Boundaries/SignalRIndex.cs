using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CallThread.Core.Frameworks.Boundaries;

/// <summary>A public method of a SignalR hub that clients can invoke.</summary>
/// <param name="Hub">The hub class.</param>
/// <param name="Method">The hub method.</param>
/// <param name="Name">The name clients use (the method name, or its <c>[HubMethodName]</c>).</param>
public sealed record HubMethod(INamedTypeSymbol Hub, IMethodSymbol Method, string Name);

/// <summary>A C# client handler: <c>connection.On("Event", handler)</c>.</summary>
public sealed record HubClientHandler(string Name, DelegateHandler Handler, ISymbol? Registrar, Location Location);

/// <summary>
/// SignalR hubs, their routes (<c>MapHub&lt;T&gt;("/path")</c>), strongly typed client interfaces
/// (<c>Hub&lt;IClient&gt;</c>), and C# client <c>.On("Event", ...)</c> handlers. Built once per snapshot.
/// </summary>
public sealed class SignalRIndex
{
    private const string ServerNamespace = "Microsoft.AspNetCore.SignalR";
    private const string ClientNamespace = "Microsoft.AspNetCore.SignalR.Client";

    private static readonly SnapshotCache<SignalRIndex> Cache = new();

    private SignalRIndex(List<HubMethod> methods, Dictionary<string, List<string>> routes, HashSet<string> clientInterfaces, List<HubClientHandler> handlers)
    {
        Methods = methods;
        Routes = routes;
        ClientInterfaces = clientInterfaces;
        Handlers = handlers;
    }

    public IReadOnlyList<HubMethod> Methods { get; }

    /// <summary>Hub type id → mapped paths.</summary>
    public IReadOnlyDictionary<string, List<string>> Routes { get; }

    /// <summary>Ids of interfaces used as <c>T</c> in <c>Hub&lt;T&gt;</c>.</summary>
    public IReadOnlySet<string> ClientInterfaces { get; }

    public IReadOnlyList<HubClientHandler> Handlers { get; }

    public bool IsEmpty => Methods.Count == 0 && Handlers.Count == 0;

    public static Task<SignalRIndex> GetAsync(SolutionView view, CancellationToken ct)
        => Cache.GetAsync(view.Solution, () => BuildAsync(view, CancellationToken.None), ct);

    /// <summary>Hub methods clients call by <paramref name="name"/>; narrowed to the hub mapped at the end of <paramref name="url"/> when it matches one.</summary>
    public IReadOnlyList<HubMethod> MethodsNamed(string name, string? url)
    {
        var matches = Methods.Where(m => m.Name.Equals(name, StringComparison.Ordinal)).ToList();
        if (url is null || matches.Count <= 1) return matches;
        var path = url.TrimEnd('/');
        var byUrl = matches.Where(m => Routes.TryGetValue(SymbolText.Id(m.Hub), out var paths)
            && paths.Any(p => path.EndsWith(p.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))).ToList();
        return byUrl.Count > 0 ? byUrl : matches;
    }

    public IReadOnlyList<HubClientHandler> HandlersNamed(string name)
        => Handlers.Where(h => h.Name.Equals(name, StringComparison.Ordinal)).ToList();

    public string? RouteOf(INamedTypeSymbol hub)
        => Routes.TryGetValue(SymbolText.Id(hub), out var paths) ? string.Join(", ", paths) : null;

    internal static bool IsHub(INamedTypeSymbol type, out INamedTypeSymbol? clientInterface)
    {
        clientInterface = null;
        for (var t = type.BaseType; t is not null; t = t.BaseType)
        {
            if (t.Name == "Hub" && t.ContainingNamespace?.ToDisplayString() == ServerNamespace)
            {
                if (t.TypeArguments is [INamedTypeSymbol client]) clientInterface = client;
                return true;
            }
        }

        return false;
    }

    internal static bool IsClientNamespace(INamespaceSymbol? ns) => ns?.ToDisplayString() == ClientNamespace;

    internal static bool IsServerNamespace(INamespaceSymbol? ns) => ns?.ToDisplayString() is { } s && s.StartsWith(ServerNamespace, StringComparison.Ordinal);

    private static async Task<SignalRIndex> BuildAsync(SolutionView view, CancellationToken ct)
    {
        var methods = new List<HubMethod>();
        var routes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var clients = new HashSet<string>(StringComparer.Ordinal);
        var handlers = new List<HubClientHandler>();
        var seenHubs = new HashSet<string>(StringComparer.Ordinal);
        var seenSites = new HashSet<(string?, int)>();

        foreach (var project in view.PrimaryProjects)
        {
            foreach (var document in project.Documents)
            {
                if (document.SourceCodeKind != SourceCodeKind.Regular) continue;
                var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
                if (root is null) continue;
                SemanticModel? model = null;

                foreach (var node in root.DescendantNodes())
                {
                    switch (node)
                    {
                        case ClassDeclarationSyntax { BaseList: not null } cls:
                            {
                                model ??= await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                                if (model?.GetDeclaredSymbol(cls, ct) is not INamedTypeSymbol type || !IsHub(type, out var client)) break;
                                if (client is not null) clients.Add(SymbolText.Id(client.OriginalDefinition));
                                if (!seenHubs.Add(SymbolText.Id(type))) break;
                                foreach (var m in type.GetMembers().OfType<IMethodSymbol>())
                                {
                                    if (m is not { MethodKind: MethodKind.Ordinary, DeclaredAccessibility: Accessibility.Public, IsStatic: false }) continue;
                                    var name = m.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "HubMethodNameAttribute")
                                        ?.ConstructorArguments.FirstOrDefault().Value as string ?? m.Name;
                                    methods.Add(new HubMethod(type, m, name));
                                }

                                break;
                            }

                        case InvocationExpressionSyntax invocation:
                            {
                                var invoked = invocation.Expression switch
                                {
                                    MemberAccessExpressionSyntax { Name: var n } => n.Identifier.ValueText,
                                    _ => null,
                                };
                                if (invoked is not ("MapHub" or "On")) break;
                                model ??= await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                                if (model?.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol method) break;
                                if (!seenSites.Add((invocation.SyntaxTree.FilePath, invocation.SpanStart))) break;

                                var args = invocation.ArgumentList.Arguments;
                                if (invoked == "MapHub" && method.TypeArguments is [INamedTypeSymbol hub] && args.Count > 0
                                    && model.GetConstantValue(args[0].Expression, ct).Value is string path)
                                {
                                    var key = SymbolText.Id(hub.OriginalDefinition);
                                    if (!routes.TryGetValue(key, out var list)) routes[key] = list = [];
                                    if (!list.Contains(path, StringComparer.Ordinal)) list.Add(path);
                                }
                                else if (invoked == "On" && IsClientNamespace((method.ReducedFrom ?? method).ContainingNamespace) && args.Count >= 2
                                         && model.GetConstantValue(args[0].Expression, ct).Value is string eventName)
                                {
                                    var registrar = EventIndex.EnclosingMember(model.GetEnclosingSymbol(invocation.SpanStart, ct));
                                    var handler = EventIndex.ResolveHandler(args[^1].Expression, model, registrar, ct);
                                    handlers.Add(new HubClientHandler(eventName, handler, registrar, invocation.GetLocation()));
                                }

                                break;
                            }
                    }
                }
            }
        }

        return new SignalRIndex(methods, routes, clients, handlers);
    }
}
