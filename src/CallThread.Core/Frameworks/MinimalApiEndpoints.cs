using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CallThread.Core.Frameworks;

/// <summary>
/// Minimal API endpoints: <c>MapGet/MapPost/MapPut/MapDelete/MapPatch/MapMethods</c> calls, with
/// prefixes from <c>MapGroup</c> chains followed through locals and through parameters of
/// extension methods defined in source (e.g. <c>app.MapCatalog()</c>).
/// </summary>
internal sealed class MinimalApiEndpoints
{
    private const int MaxDepth = 12;

    private static readonly Dictionary<string, string> MapVerbs = new(StringComparer.Ordinal)
    {
        ["MapGet"] = "GET",
        ["MapPost"] = "POST",
        ["MapPut"] = "PUT",
        ["MapDelete"] = "DELETE",
        ["MapPatch"] = "PATCH",
        ["MapMethods"] = "",
    };

    private readonly Compilation _compilation;
    private readonly SolutionView _view;
    private readonly Dictionary<string, List<(ExpressionSyntax Argument, SemanticModel Model)>> _callSiteCache = [];

    private MinimalApiEndpoints(Compilation compilation, SolutionView view)
    {
        _compilation = compilation;
        _view = view;
    }

    /// <summary>Null when the compilation doesn't reference ASP.NET Core routing.</summary>
    public static MinimalApiEndpoints? TryCreate(Compilation compilation, SolutionView view)
        => compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Routing.IEndpointRouteBuilder") is null
            ? null
            : new MinimalApiEndpoints(compilation, view);

    public async Task CollectAsync(SemanticModel model, SyntaxNode root, List<Endpoint> endpoints, CancellationToken ct)
    {
        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (Name(invocation) is not { } name || !MapVerbs.TryGetValue(name, out var verb)) continue;
            if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol map || !IsAspNetRouting(map)) continue;

            var args = ArgumentsByParameter(invocation, map);
            var pattern = args.TryGetValue("pattern", out var p) ? ConstantString(model, p, ct) ?? "{?}" : "";
            if (verb.Length == 0)
                verb = args.TryGetValue("httpMethods", out var methods) ? MethodsList(model, methods, ct) : "ANY";

            var (handler, display, location) = Handler(model, invocation, args.GetValueOrDefault("handler"), ct);
            var ownAuth = ChainedAuth(invocation);

            var receiver = (invocation.Expression as MemberAccessExpressionSyntax)?.Expression;
            var prefixes = receiver is null
                ? [new Prefix("", null)]
                : await PrefixesAsync(model, receiver, 0, ct).ConfigureAwait(false);

            foreach (var prefix in prefixes.Distinct())
            {
                var tags = new List<string>();
                if ((ownAuth ?? prefix.Auth) is { } auth) tags.Add(auth);
                endpoints.Add(new Endpoint(verb, RouteText.Combine(prefix.Route, pattern, absoluteWins: false), handler, display, "minimal", location, tags));
            }
        }
    }

    private sealed record Prefix(string Route, string? Auth);

    /// <summary>Route prefixes (and inherited auth) that a route-builder expression carries.</summary>
    private async Task<List<Prefix>> PrefixesAsync(SemanticModel model, ExpressionSyntax expression, int depth, CancellationToken ct)
    {
        if (depth > MaxDepth) return [new Prefix("", null)];
        expression = Unwrap(expression);

        switch (expression)
        {
            case InvocationExpressionSyntax invocation when invocation.Expression is MemberAccessExpressionSyntax access:
                {
                    var name = access.Name.Identifier.ValueText;
                    var inner = await PrefixesAsync(model, access.Expression, depth + 1, ct).ConfigureAwait(false);
                    if (name == "MapGroup" && model.GetSymbolInfo(invocation, ct).Symbol is IMethodSymbol group && IsAspNetRouting(group))
                    {
                        var args = ArgumentsByParameter(invocation, group);
                        var segment = args.TryGetValue("prefix", out var a) ? ConstantString(model, a, ct) ?? "{?}" : "";
                        return inner.Select(i => i with { Route = RouteText.Combine(i.Route, segment, absoluteWins: false) }).ToList();
                    }

                    if (AuthFromCall(name) is { } auth)
                        return inner.Select(i => i with { Auth = auth }).ToList();

                    // Other fluent calls (WithTags, WithOpenApi, ...) keep the builder they were called on.
                    return IsFluent(model, invocation, access.Expression, ct) ? inner : [new Prefix("", null)];
                }

            case IdentifierNameSyntax identifier:
                {
                    var symbol = model.GetSymbolInfo(identifier, ct).Symbol;
                    if (symbol is ILocalSymbol local)
                    {
                        var initializer = local.DeclaringSyntaxReferences
                            .Select(r => r.GetSyntax(ct))
                            .OfType<VariableDeclaratorSyntax>()
                            .Select(d => d.Initializer?.Value)
                            .FirstOrDefault(v => v is not null);
                        return initializer is null ? [new Prefix("", null)] : await PrefixesAsync(model, initializer, depth + 1, ct).ConfigureAwait(false);
                    }

                    if (symbol is IParameterSymbol parameter && parameter.ContainingSymbol is IMethodSymbol method)
                        return await PrefixesFromCallersAsync(method, parameter, depth, ct).ConfigureAwait(false);

                    return [new Prefix("", null)];
                }

            default:
                return [new Prefix("", null)];
        }
    }

    /// <summary>For a route builder passed in as a parameter, the prefixes of the arguments at each call site in source.</summary>
    private async Task<List<Prefix>> PrefixesFromCallersAsync(IMethodSymbol method, IParameterSymbol parameter, int depth, CancellationToken ct)
    {
        var key = SymbolText.Id(method) + "#" + parameter.Ordinal;
        if (!_callSiteCache.TryGetValue(key, out var sites))
        {
            sites = await FindArgumentsAsync(method, parameter, ct).ConfigureAwait(false);
            _callSiteCache[key] = sites;
        }

        if (sites.Count == 0) return [new Prefix("", null)];
        var result = new List<Prefix>();
        foreach (var (argument, model) in sites)
            result.AddRange(await PrefixesAsync(model, argument, depth + 1, ct).ConfigureAwait(false));
        return result.Distinct().ToList();
    }

    private async Task<List<(ExpressionSyntax, SemanticModel)>> FindArgumentsAsync(IMethodSymbol method, IParameterSymbol parameter, CancellationToken ct)
    {
        var id = SymbolText.Id(method);
        var found = new List<(ExpressionSyntax, SemanticModel)>();
        foreach (var project in _view.PrimaryProjects)
        {
            if (_view.IsTestProject(project)) continue;
            var compilation = project.AssemblyName == _compilation.AssemblyName
                ? _compilation
                : await project.GetCompilationAsync(ct).ConfigureAwait(false);
            if (compilation is null) continue;
            foreach (var tree in compilation.SyntaxTrees)
            {
                var root = await tree.GetRootAsync(ct).ConfigureAwait(false);
                SemanticModel? model = null;
                foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    if (Name(invocation) != method.Name) continue;
                    model ??= compilation.GetSemanticModel(tree);
                    if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol called) continue;
                    var target = called.ReducedFrom ?? called;
                    if (SymbolText.Id(target) != id) continue;

                    if (called.ReducedFrom is not null && parameter.Ordinal == 0)
                    {
                        if (invocation.Expression is MemberAccessExpressionSyntax access) found.Add((access.Expression, model));
                        continue;
                    }

                    var ordinal = called.ReducedFrom is not null ? parameter.Ordinal - 1 : parameter.Ordinal;
                    var args = ArgumentsByParameter(invocation, called);
                    var name = ordinal >= 0 && ordinal < called.Parameters.Length ? called.Parameters[ordinal].Name : null;
                    if (name is not null && args.TryGetValue(name, out var arg)) found.Add((arg, model));
                }
            }
        }

        return found;
    }

    private static (IMethodSymbol? Handler, string Display, Location Location) Handler(
        SemanticModel model, InvocationExpressionSyntax map, ExpressionSyntax? handler, CancellationToken ct)
    {
        var mapLocation = map.GetLocation();
        if (handler is null) return (null, "?", mapLocation);
        handler = Unwrap(handler);

        if (handler is AnonymousFunctionExpressionSyntax lambda)
        {
            var enclosing = model.GetEnclosingSymbol(map.SpanStart, ct);
            var where = enclosing switch
            {
                IMethodSymbol { Name: WellKnownMemberNames.TopLevelStatementsEntryPointMethodName } => "top-level statements",
                null => "?",
                _ => SymbolText.MemberName(enclosing),
            };
            if (SingleCall(lambda) is { } call && model.GetSymbolInfo(call, ct).Symbol is IMethodSymbol target)
            {
                var original = target.ReducedFrom ?? target;
                if (original.Locations.Any(l => l.IsInSource))
                    return (original, $"lambda → {SymbolText.MemberName(original)}", mapLocation);
            }

            return (null, $"lambda in {where}", mapLocation);
        }

        var info = model.GetSymbolInfo(handler, ct);
        var method = info.Symbol as IMethodSymbol ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        if (method is null) return (null, handler.ToString(), mapLocation);
        var location = method.Locations.FirstOrDefault(l => l.IsInSource) ?? mapLocation;
        return (method, SymbolText.MemberName(method), location);
    }

    /// <summary>The single call a lambda body consists of (<c>x => Foo(x)</c>, <c>{ return Foo(); }</c>, <c>async () => await Foo()</c>).</summary>
    private static InvocationExpressionSyntax? SingleCall(AnonymousFunctionExpressionSyntax lambda)
    {
        ExpressionSyntax? body = lambda.ExpressionBody;
        if (body is null && lambda.Block is { Statements.Count: 1 } block)
        {
            body = block.Statements[0] switch
            {
                ReturnStatementSyntax r => r.Expression,
                ExpressionStatementSyntax e => e.Expression,
                _ => null,
            };
        }

        if (body is AwaitExpressionSyntax awaited) body = awaited.Expression;
        return body is null ? null : Unwrap(body) as InvocationExpressionSyntax;
    }

    /// <summary>"auth"/"anon" when the Map call is followed by RequireAuthorization/AllowAnonymous.</summary>
    private static string? ChainedAuth(InvocationExpressionSyntax map)
    {
        string? auth = null;
        SyntaxNode node = map;
        while (node.Parent is MemberAccessExpressionSyntax access && access.Parent is InvocationExpressionSyntax outer)
        {
            auth = AuthFromCall(access.Name.Identifier.ValueText) ?? auth;
            node = outer;
        }

        return auth;
    }

    private static string? AuthFromCall(string name) => name switch
    {
        "RequireAuthorization" => "auth",
        "AllowAnonymous" => "anon",
        _ => null,
    };

    private static bool IsFluent(SemanticModel model, InvocationExpressionSyntax invocation, ExpressionSyntax receiver, CancellationToken ct)
    {
        var result = model.GetTypeInfo(invocation, ct).Type;
        var source = model.GetTypeInfo(receiver, ct).Type;
        return result is not null && source is not null && SymbolEqualityComparer.Default.Equals(result, source);
    }

    private static bool IsAspNetRouting(IMethodSymbol method)
    {
        var ns = (method.ReducedFrom ?? method).ContainingNamespace?.ToDisplayString() ?? "";
        return ns.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal);
    }

    private static string? Name(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
        IdentifierNameSyntax i => i.Identifier.ValueText,
        GenericNameSyntax g => g.Identifier.ValueText,
        _ => null,
    };

    /// <summary>Maps arguments to parameter names (positional and named), for normal and reduced extension calls.</summary>
    private static Dictionary<string, ExpressionSyntax> ArgumentsByParameter(InvocationExpressionSyntax invocation, IMethodSymbol method)
    {
        var map = new Dictionary<string, ExpressionSyntax>(StringComparer.Ordinal);
        var parameters = method.Parameters;
        var args = invocation.ArgumentList.Arguments;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            var name = arg.NameColon?.Name.Identifier.ValueText
                ?? (i < parameters.Length ? parameters[i].Name : parameters.LastOrDefault(p => p.IsParams)?.Name);
            if (name is not null) map.TryAdd(name, arg.Expression);
        }

        return map;
    }

    private static string? ConstantString(SemanticModel model, ExpressionSyntax expression, CancellationToken ct)
    {
        var value = model.GetConstantValue(expression, ct);
        return value.HasValue ? value.Value as string : null;
    }

    private static string MethodsList(SemanticModel model, ExpressionSyntax expression, CancellationToken ct)
    {
        IEnumerable<ExpressionSyntax> items = expression switch
        {
            CollectionExpressionSyntax c => c.Elements.OfType<ExpressionElementSyntax>().Select(e => e.Expression),
            ArrayCreationExpressionSyntax a when a.Initializer is not null => a.Initializer.Expressions,
            ImplicitArrayCreationExpressionSyntax a => a.Initializer.Expressions,
            _ => [],
        };
        var verbs = items.Select(e => ConstantString(model, e, ct)?.ToUpperInvariant() ?? (e as MemberAccessExpressionSyntax)?.Name.Identifier.ValueText.ToUpperInvariant())
            .OfType<string>()
            .ToList();
        return verbs.Count == 0 ? "ANY" : string.Join(',', verbs);
    }

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (true)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax p:
                    expression = p.Expression;
                    continue;
                case CastExpressionSyntax c:
                    expression = c.Expression;
                    continue;
                case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } n:
                    expression = n.Operand;
                    continue;
                default:
                    return expression;
            }
        }
    }
}
