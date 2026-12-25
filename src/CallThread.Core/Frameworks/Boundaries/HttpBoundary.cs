using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CallThread.Core.Frameworks.Boundaries;

/// <summary>
/// Links an outgoing <c>HttpClient</c> call to the endpoint in the solution that serves it:
/// the URL is evaluated from literals, interpolations, constants, fields and locals, the verb from the
/// helper name or the <c>HttpRequestMessage</c>, and the route matched against the endpoint index.
/// When a typed client's base address names an Aspire resource (<c>AddHttpClient&lt;T&gt;(c =&gt;
/// c.BaseAddress = new("http://ordering-api"))</c> + <c>AddProject("ordering-api", ...)</c>), matches are
/// restricted to that project.
/// </summary>
public sealed class HttpBoundary : IFlowBoundary
{
    private static readonly SnapshotCache<HttpServiceMap> Cache = new();

    public async Task<IFlowBoundaryResolver> CreateAsync(FlowBoundaryContext context, CancellationToken ct)
    {
        var view = context.View;
        var map = await Cache.GetAsync(view.Solution, () => HttpServiceMap.BuildAsync(view, CancellationToken.None), ct).ConfigureAwait(false);
        return new Resolver(context, map);
    }

    private sealed class Resolver(FlowBoundaryContext context, HttpServiceMap map) : IFlowBoundaryResolver
    {
        public FlowLink? Classify(SyntaxNode node, SemanticModel model, ISymbol member, CancellationToken ct)
        {
            if (node is not InvocationExpressionSyntax invocation) return null;
            if (invocation.Expression is not (MemberAccessExpressionSyntax or IdentifierNameSyntax or GenericNameSyntax or MemberBindingExpressionSyntax)) return null;
            var name = InvokedName(invocation);
            if (name is null || !HttpCalls.IsCandidateName(name)) return null;

            if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol method || !HttpCalls.IsHttpClientCall(method)) return null;
            var (verb, urlExpression) = HttpCalls.VerbAndUrl(method, invocation, model, ct);
            if (verb is null || urlExpression is null) return null;

            var url = StringEval.Evaluate(urlExpression, model, ct);
            if (url is null) return null;

            var host = map.HostOf(member.ContainingType);
            var (path, urlHost) = HttpCalls.SplitUrl(url);
            host ??= urlHost;
            if (map.BasePathOf(member.ContainingType) is { } basePath && !url.StartsWith('/') && urlHost is null)
                path = basePath.TrimEnd('/') + "/" + path;

            var shown = $"{verb} {(urlHost is null ? HttpCalls.WithLeadingSlash(url) : url)}";
            var matches = Match(verb, path, host, out var restrictedTo);
            if (matches.Count == 0)
                return new FlowLink($"http:{shown}", $"[HTTP out] {shown}", [], "[HTTP out]");

            var view = context.View;
            var targets = new List<FlowTarget>();
            var lambdas = new List<string>();
            foreach (var e in matches)
            {
                var project = view.ProjectOf(e.Location) is { } p ? SolutionView.DisplayName(p) + ": " : "";
                if (e.Handler is { } handler && HasSource(handler))
                    targets.Add(new FlowTarget(handler.OriginalDefinition, $"{project}{e.HandlerDisplay} ({e.Verb} {e.Route})"));
                else
                    lambdas.Add($"{project}{e.Verb} {e.Route} → {e.HandlerDisplay}  {view.Format(e.Location)}");
            }

            var text = $"[HTTP] {shown}";
            if (restrictedTo is not null) text += $" (service '{host}' = {restrictedTo})";
            if (lambdas.Count > 0)
                text += (targets.Count == 0 ? " ⇒ " : " ⇒ also ") + string.Join("; ", lambdas);
            var routes = string.Join(", ", matches.Select(e => $"{e.Verb} {e.Route}").Distinct(StringComparer.Ordinal));
            return new FlowLink($"http:{shown}", text, targets, $"[HTTP] {routes}") { Endpoints = matches };
        }

        private List<Endpoint> Match(string verb, string path, string? host, out string? restrictedTo)
        {
            restrictedTo = null;
            var normalized = RouteText.Normalize(path);
            var all = context.Endpoints.All
                .Where(e => VerbMatches(e.Verb, verb) && RouteText.TemplateMatches(e.Route, normalized))
                .ToList();

            // "/items/by" fits both "/items/by" and "/items/{id}": keep the most literal templates.
            if (all.Count > 1)
            {
                var best = all.Max(e => LiteralMatches(e.Route, normalized));
                all = all.Where(e => LiteralMatches(e.Route, normalized) == best).ToList();
            }
            if (host is null || all.Count == 0) return all;
            if (map.ProjectOf(host) is not { } projectName) return all;

            var restricted = all.Where(e => context.View.ProjectOf(e.Location) is { } p
                && string.Equals(SolutionView.DisplayName(p), projectName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (restricted.Count == 0) return all;
            restrictedTo = projectName;
            return restricted;
        }

        /// <summary>Segments where the template and the client URL both have the same literal text.</summary>
        private static int LiteralMatches(string template, string query)
        {
            var t = template.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var q = query.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return t.Zip(q).Count(p => !p.First.StartsWith('{') && string.Equals(p.First, p.Second, StringComparison.OrdinalIgnoreCase));
        }

        private static bool VerbMatches(string endpointVerb, string verb)
            => endpointVerb == "ANY" || endpointVerb.Split(',').Contains(verb, StringComparer.Ordinal);

        private static bool HasSource(IMethodSymbol method) => method.Locations.Any(l => l.IsInSource);
    }

    internal static string? InvokedName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax b => b.Name.Identifier.ValueText,
        SimpleNameSyntax s => s.Identifier.ValueText,
        _ => null,
    };
}

/// <summary>HttpClient call shapes: which calls, which verb, which argument is the URL.</summary>
internal static class HttpCalls
{
    private static readonly Dictionary<string, string> VerbByPrefix = new(StringComparer.Ordinal)
    {
        ["Get"] = "GET",
        ["Post"] = "POST",
        ["Put"] = "PUT",
        ["Delete"] = "DELETE",
        ["Patch"] = "PATCH",
    };

    public static bool IsCandidateName(string name)
        => name == "SendAsync" || name == "Send" || VerbByPrefix.Keys.Any(p => name.StartsWith(p, StringComparison.Ordinal));

    public static bool IsHttpClientCall(IMethodSymbol method)
    {
        var type = method.ReducedFrom?.ContainingType ?? method.ContainingType;
        if (type is null) return false;
        var ns = type.ContainingNamespace?.ToDisplayString();
        if (ns is not ("System.Net.Http" or "System.Net.Http.Json")) return false;
        if (type.Name == "HttpClient") return true;
        var ext = method.ReducedFrom ?? method;
        return ext.IsExtensionMethod && ext.Parameters.FirstOrDefault()?.Type.Name == "HttpClient";
    }

    /// <summary>The verb and URL expression of a call, or nulls when they can't be told.</summary>
    public static (string? Verb, ExpressionSyntax? Url) VerbAndUrl(IMethodSymbol method, InvocationExpressionSyntax invocation, SemanticModel model, CancellationToken ct)
    {
        var args = invocation.ArgumentList.Arguments;
        if (method.Name is "SendAsync" or "Send")
        {
            if (args.Count == 0) return (null, null);
            var request = Unwrap(args[0].Expression, model, ct);
            if (request is not BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: { Count: >= 2 } ctorArgs }) return (null, null);
            return (HttpMethodName(ctorArgs[0].Expression, model, ct), ctorArgs[1].Expression);
        }

        var verb = VerbByPrefix.FirstOrDefault(kv => method.Name.StartsWith(kv.Key, StringComparison.Ordinal)).Value;
        if (verb is null) return (null, null);

        // Extension methods called as instance methods: the URL is the first argument; called statically, the second.
        var isStaticExtensionCall = method.ReducedFrom is null && method.IsExtensionMethod;
        var index = isStaticExtensionCall ? 1 : 0;
        if (args.Count <= index) return (verb, null);
        var urlArg = args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText is "requestUri") ?? args[index];
        return (verb, urlArg.Expression);
    }

    /// <summary><c>new HttpRequestMessage(...)</c> directly, or through a local with a single initializer.</summary>
    private static ExpressionSyntax Unwrap(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        if (expression is IdentifierNameSyntax id && model.GetSymbolInfo(id, ct).Symbol is ILocalSymbol local
            && StringEval.SingleInitializer(local, ct) is { } init)
            return init;
        return expression;
    }

    private static string? HttpMethodName(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        if (model.GetSymbolInfo(expression, ct).Symbol is IPropertySymbol { ContainingType.Name: "HttpMethod" } property)
            return property.Name.ToUpperInvariant();
        if (expression is BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: [var only] } && StringEval.Evaluate(only.Expression, model, ct) is { } custom)
            return custom.ToUpperInvariant();
        return null;
    }

    /// <summary>Path (without query/fragment) and host for absolute URLs ("https+http://ordering-api/api/x" → ("/api/x", "ordering-api")).</summary>
    public static (string Path, string? Host) SplitUrl(string url)
    {
        var u = url;
        var cut = u.IndexOfAny(['?', '#']);
        if (cut >= 0) u = u[..cut];
        var scheme = u.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return (u, null);
        var rest = u[(scheme + 3)..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        var authority = slash < 0 ? rest : rest[..slash];
        var path = slash < 0 ? "/" : rest[slash..];
        var host = authority.Split(':')[0];
        return (path, host.Length == 0 ? null : host);
    }

    public static string WithLeadingSlash(string url) => url.StartsWith('/') || url.StartsWith('{') ? url : "/" + url;
}

/// <summary>Best-effort compile-time evaluation of string expressions; unknown parts become <c>{x}</c>.</summary>
internal static class StringEval
{
    private const int MaxDepth = 6;

    /// <summary>The string value, with unknown interpolation holes / operands as "{name}"; null when nothing is known.</summary>
    public static string? Evaluate(ExpressionSyntax expression, SemanticModel model, CancellationToken ct, int depth = 0)
    {
        if (depth > MaxDepth) return null;
        var constant = model.GetConstantValue(expression, ct);
        if (constant is { HasValue: true, Value: string s }) return s;

        switch (expression)
        {
            case ParenthesizedExpressionSyntax p:
                return Evaluate(p.Expression, model, ct, depth + 1);
            case InterpolatedStringExpressionSyntax interpolated:
                return string.Concat(interpolated.Contents.Select(c => c switch
                {
                    InterpolatedStringTextSyntax text => text.TextToken.ValueText,
                    InterpolationSyntax hole => Evaluate(hole.Expression, model, ct, depth + 1) ?? Hole(hole.Expression),
                    _ => "",
                }));
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression):
                {
                    var left = Evaluate(binary.Left, model, ct, depth + 1);
                    var right = Evaluate(binary.Right, model, ct, depth + 1);
                    if (left is null && right is null) return null;
                    return (left ?? Hole(binary.Left)) + (right ?? Hole(binary.Right));
                }

            case BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: [var only, ..] } creation
                when model.GetTypeInfo(creation, ct).Type?.Name == "Uri":
                return Evaluate(only.Expression, model, ct, depth + 1);
            case IdentifierNameSyntax or MemberAccessExpressionSyntax:
                {
                    var symbol = model.GetSymbolInfo(expression, ct).Symbol;
                    var init = symbol switch
                    {
                        IFieldSymbol field => FieldInitializer(field, ct),
                        IPropertySymbol property => PropertyInitializer(property, ct),
                        ILocalSymbol local => SingleInitializer(local, ct),
                        _ => null,
                    };
                    if (init is null) return null;
                    var initModel = SameTreeModel(model, init.SyntaxTree);
                    return initModel is null ? null : Evaluate(init, initModel, ct, depth + 1);
                }

            default:
                return null;
        }
    }

    private static string Hole(ExpressionSyntax expression)
    {
        var name = expression switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
            _ => "x",
        };
        return "{" + name + "}";
    }

    private static SemanticModel? SameTreeModel(SemanticModel model, SyntaxTree tree)
        => model.SyntaxTree == tree ? model : model.Compilation.ContainsSyntaxTree(tree) ? model.Compilation.GetSemanticModel(tree) : null;

    private static ExpressionSyntax? FieldInitializer(IFieldSymbol field, CancellationToken ct)
    {
        if (!field.IsReadOnly && !field.IsConst && !field.IsStatic) return null;
        return field.DeclaringSyntaxReferences.Select(r => r.GetSyntax(ct)).OfType<VariableDeclaratorSyntax>()
            .Select(v => v.Initializer?.Value).FirstOrDefault(v => v is not null);
    }

    private static ExpressionSyntax? PropertyInitializer(IPropertySymbol property, CancellationToken ct)
    {
        foreach (var syntax in property.DeclaringSyntaxReferences.Select(r => r.GetSyntax(ct)).OfType<PropertyDeclarationSyntax>())
        {
            if (syntax.ExpressionBody is { } body) return body.Expression;
            if (syntax.Initializer is { } init && property.SetMethod is null or { IsInitOnly: true }) return init.Value;
        }

        return null;
    }

    /// <summary>A local's initializer when the local is never assigned again in its body.</summary>
    public static ExpressionSyntax? SingleInitializer(ILocalSymbol local, CancellationToken ct)
    {
        if (local.DeclaringSyntaxReferences is not [var reference]) return null;
        if (reference.GetSyntax(ct) is not VariableDeclaratorSyntax { Initializer.Value: { } value } declarator) return null;
        var body = declarator.Ancestors().FirstOrDefault(a => a is BlockSyntax or ArrowExpressionClauseSyntax);
        if (body is not null && body.DescendantNodes().OfType<AssignmentExpressionSyntax>()
                .Any(a => a.Left is IdentifierNameSyntax id && id.Identifier.ValueText == local.Name))
            return null;
        return value;
    }
}

/// <summary>
/// Typed HttpClient base addresses (<c>AddHttpClient&lt;T&gt;(c =&gt; c.BaseAddress = new("http://name"))</c>)
/// and Aspire resource names (<c>AddProject&lt;Projects.X&gt;("name")</c>, <c>AddProject("name", "../X")</c>,
/// <c>AddDotnetProject("name", "../X")</c>, <c>AddCSharpApp</c>) to tell which project a client talks to.
/// </summary>
internal sealed class HttpServiceMap
{
    private readonly Dictionary<string, string> _baseUrlByClient = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _projectByResource = new(StringComparer.OrdinalIgnoreCase);

    public string? HostOf(INamedTypeSymbol? client)
        => client is not null && _baseUrlByClient.TryGetValue(SymbolText.Id(client.OriginalDefinition), out var url) ? HttpCalls.SplitUrl(url).Host : null;

    public string? BasePathOf(INamedTypeSymbol? client)
    {
        if (client is null || !_baseUrlByClient.TryGetValue(SymbolText.Id(client.OriginalDefinition), out var url)) return null;
        var (path, _) = HttpCalls.SplitUrl(url);
        return path is "/" or "" ? null : path;
    }

    public string? ProjectOf(string host) => _projectByResource.TryGetValue(host, out var p) ? p : null;

    public static async Task<HttpServiceMap> BuildAsync(SolutionView view, CancellationToken ct)
    {
        var map = new HttpServiceMap();
        foreach (var project in view.PrimaryProjects)
        {
            if (view.IsTestProject(project)) continue;
            foreach (var document in project.Documents)
            {
                var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
                if (root is null) continue;
                SemanticModel? model = null;
                foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var name = HttpBoundary.InvokedName(invocation);
                    if (name is not ("AddHttpClient" or "AddProject" or "AddDotnetProject" or "AddCSharpApp")) continue;
                    model ??= await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                    if (model is null) break;
                    if (name == "AddHttpClient") map.AddTypedClient(invocation, model, ct);
                    else map.AddResource(view, project, invocation, model, ct);
                }
            }
        }

        return map;
    }

    private void AddTypedClient(InvocationExpressionSyntax invocation, SemanticModel model, CancellationToken ct)
    {
        if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol { TypeArguments.Length: >= 1 } method) return;
        var client = method.TypeArguments[^1] as INamedTypeSymbol;
        if (client is null) return;
        foreach (var lambda in invocation.ArgumentList.Arguments.Select(a => a.Expression).OfType<LambdaExpressionSyntax>())
        {
            foreach (var assignment in lambda.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                var target = assignment.Left switch
                {
                    MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    _ => null,
                };
                if (target != "BaseAddress") continue;
                var value = assignment.Right is BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: [var only, ..] }
                    ? StringEval.Evaluate(only.Expression, model, ct)
                    : StringEval.Evaluate(assignment.Right, model, ct);
                if (value is null) continue;
                _baseUrlByClient[SymbolText.Id(client.OriginalDefinition)] = value;
                foreach (var iface in client.AllInterfaces)
                    _baseUrlByClient.TryAdd(SymbolText.Id(iface.OriginalDefinition), value);
            }
        }
    }

    private void AddResource(SolutionView view, Project appHost, InvocationExpressionSyntax invocation, SemanticModel model, CancellationToken ct)
    {
        if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol method) return;
        if (method.ContainingNamespace?.ToDisplayString().StartsWith("Aspire", StringComparison.Ordinal) != true) return;
        var args = invocation.ArgumentList.Arguments;
        if (args.Count == 0 || StringEval.Evaluate(args[0].Expression, model, ct) is not { } resource) return;

        string? projectName = null;
        if (method.TypeArguments is [INamedTypeSymbol metadata])
        {
            // Projects.Ordering_API: generated metadata type named after the project with '.' → '_'.
            projectName = view.PrimaryProjects.Select(SolutionView.DisplayName)
                .FirstOrDefault(n => Mangle(n) == metadata.Name);
        }
        else if (args.Count >= 2 && StringEval.Evaluate(args[1].Expression, model, ct) is { } relative && appHost.FilePath is { } hostPath)
        {
            var full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(hostPath)!, relative));
            var match = view.PrimaryProjects.FirstOrDefault(p => p.FilePath is { } fp
                && (PathEquals(fp, full) || PathEquals(Path.GetDirectoryName(fp)!, full)));
            if (match is not null) projectName = SolutionView.DisplayName(match);
        }

        if (projectName is not null) _projectByResource[resource] = projectName;
    }

    private static string Mangle(string name) => new(name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    private static bool PathEquals(string a, string b)
        => string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);
}
