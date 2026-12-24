using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CallThread.Core.Frameworks;

/// <summary>Attribute-routed MVC / Web API controller actions.</summary>
internal sealed class ControllerEndpoints
{
    private const string MvcNamespace = "Microsoft.AspNetCore.Mvc";

    private readonly INamedTypeSymbol? _controllerBase;

    private ControllerEndpoints(INamedTypeSymbol? controllerBase) => _controllerBase = controllerBase;

    /// <summary>Null when the compilation doesn't reference ASP.NET Core MVC.</summary>
    public static ControllerEndpoints? TryCreate(Compilation compilation)
    {
        var controllerBase = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Mvc.ControllerBase");
        return controllerBase is null ? null : new ControllerEndpoints(controllerBase);
    }

    /// <summary>Adds the endpoints declared in one syntax tree; returns how many actions had no attribute route.</summary>
    public int Collect(SemanticModel model, SyntaxNode root, List<Endpoint> endpoints, CancellationToken ct)
    {
        var conventional = 0;
        foreach (var declaration in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(declaration, ct) is not INamedTypeSymbol type || !IsController(type)) continue;
            // Partial controllers: only handle the declaration that holds each method.
            var classRoutes = RouteTemplates(type, inherit: true).DefaultIfEmpty(null).ToList();
            var classAuth = AuthTag(type, inherit: true);
            var area = AttributeArgument(type, "AreaAttribute");

            foreach (var methodSyntax in declaration.Members.OfType<MethodDeclarationSyntax>())
            {
                if (model.GetDeclaredSymbol(methodSyntax, ct) is not IMethodSymbol method || !IsAction(method)) continue;
                var actionName = AttributeArgument(method, "ActionNameAttribute") ?? StripAsync(method.Name);
                var verbs = HttpVerbs(method);
                var actionRoutes = verbs.Where(v => v.Template is not null).Select(v => (v.Verb, v.Template)).ToList();
                foreach (var route in RouteTemplates(method, inherit: false))
                {
                    var routeVerbs = verbs.Count > 0 ? verbs.Select(v => v.Verb).Distinct() : ["ANY"];
                    actionRoutes.AddRange(routeVerbs.Select(v => (v, (string?)route)));
                }

                // A verb attribute without a template uses the controller route as-is.
                foreach (var (verb, template) in verbs.Where(v => v.Template is null))
                {
                    if (!actionRoutes.Any(r => r.Verb == verb)) actionRoutes.Add((verb, null));
                }

                if (actionRoutes.Count == 0) actionRoutes.Add(("ANY", null));

                var hasAttributeRoute = classRoutes.Any(r => r is not null) || actionRoutes.Any(r => r.Template is not null);
                if (!hasAttributeRoute)
                {
                    conventional++;
                    continue;
                }

                var tags = new List<string>();
                var methodAuth = AuthTag(method, inherit: false);
                var auth = methodAuth ?? classAuth;
                if (auth is not null) tags.Add(auth);

                var location = method.Locations.FirstOrDefault(l => l.IsInSource) ?? methodSyntax.GetLocation();
                foreach (var (verb, template) in actionRoutes.Distinct())
                {
                    foreach (var classRoute in classRoutes)
                    {
                        var route = RouteText.Combine(classRoute, template);
                        route = ReplaceTokens(route, type, actionName, area);
                        endpoints.Add(new Endpoint(verb, route, method, SymbolText.MemberName(method), "controller", location, tags));
                    }
                }
            }
        }

        return conventional;
    }

    private bool IsController(INamedTypeSymbol type)
    {
        if (type.IsAbstract || type.IsStatic || type.DeclaredAccessibility != Accessibility.Public || type.IsGenericType) return false;
        if (HasAttribute(type, "NonControllerAttribute", inherit: true)) return false;
        for (var t = type; t is not null; t = t.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(t, _controllerBase)) return true;
            if (HasAttribute(t, "ApiControllerAttribute", inherit: false) || HasAttribute(t, "ControllerAttribute", inherit: false)) return true;
        }

        return false;
    }

    private static bool IsAction(IMethodSymbol method)
        => method.MethodKind == MethodKind.Ordinary
           && method.DeclaredAccessibility == Accessibility.Public
           && !method.IsStatic
           && !method.IsGenericMethod
           && !HasAttribute(method, "NonActionAttribute", inherit: false);

    private static List<(string Verb, string? Template)> HttpVerbs(IMethodSymbol method)
    {
        var result = new List<(string, string?)>();
        foreach (var attr in method.GetAttributes())
        {
            if (!IsMvcAttribute(attr)) continue;
            var name = attr.AttributeClass!.Name;
            if (name == "AcceptVerbsAttribute")
            {
                var verbs = attr.ConstructorArguments.SelectMany(a => a.Kind == TypedConstantKind.Array ? a.Values : [a])
                    .Select(v => v.Value as string).OfType<string>().Select(v => v.ToUpperInvariant());
                var template = NamedString(attr, "Route");
                result.AddRange(verbs.Select(v => (v, template)));
                continue;
            }

            if (!name.StartsWith("Http", StringComparison.Ordinal) || !name.EndsWith("Attribute", StringComparison.Ordinal)) continue;
            var verb = name["Http".Length..^"Attribute".Length].ToUpperInvariant();
            if (verb is not ("GET" or "POST" or "PUT" or "DELETE" or "PATCH" or "HEAD" or "OPTIONS")) continue;
            var t = attr.ConstructorArguments.FirstOrDefault().Value as string ?? NamedString(attr, "Template");
            result.Add((verb, t));
        }

        return result;
    }

    /// <summary>[Route] templates on a symbol (and, for classes, the nearest base that has one).</summary>
    private static List<string?> RouteTemplates(ISymbol symbol, bool inherit)
    {
        for (var s = symbol; s is not null; s = inherit && s is INamedTypeSymbol t ? t.BaseType : null)
        {
            var routes = s.GetAttributes()
                .Where(a => IsMvcAttribute(a) && a.AttributeClass!.Name == "RouteAttribute")
                .Select(a => a.ConstructorArguments.FirstOrDefault().Value as string)
                .ToList();
            if (routes.Count > 0) return routes;
        }

        return [];
    }

    private static string? AuthTag(ISymbol symbol, bool inherit)
    {
        for (var s = symbol; s is not null; s = inherit && s is INamedTypeSymbol t ? t.BaseType : null)
        {
            if (HasAttribute(s, "AllowAnonymousAttribute", inherit: false)) return "anon";
            if (HasAttribute(s, "AuthorizeAttribute", inherit: false)) return "auth";
        }

        return null;
    }

    private static string ReplaceTokens(string route, INamedTypeSymbol controller, string action, string? area)
    {
        var name = controller.Name.EndsWith("Controller", StringComparison.Ordinal) ? controller.Name[..^"Controller".Length] : controller.Name;
        route = route.Replace("[controller]", name, StringComparison.OrdinalIgnoreCase)
            .Replace("[action]", action, StringComparison.OrdinalIgnoreCase);
        if (area is not null) route = route.Replace("[area]", area, StringComparison.OrdinalIgnoreCase);
        return route;
    }

    private static string StripAsync(string name)
        => name.EndsWith("Async", StringComparison.Ordinal) && name.Length > 5 ? name[..^5] : name;

    private static bool IsMvcAttribute(AttributeData attr)
        => attr.AttributeClass?.ContainingNamespace?.ToDisplayString().StartsWith(MvcNamespace, StringComparison.Ordinal) == true;

    private static bool HasAttribute(ISymbol symbol, string name, bool inherit)
    {
        for (var s = symbol; s is not null; s = inherit && s is INamedTypeSymbol t ? t.BaseType : null)
        {
            if (s.GetAttributes().Any(a => a.AttributeClass?.Name == name)) return true;
        }

        return false;
    }

    private static string? AttributeArgument(ISymbol symbol, string name)
        => symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == name)?.ConstructorArguments.FirstOrDefault().Value as string;

    private static string? NamedString(AttributeData attr, string name)
        => attr.NamedArguments.FirstOrDefault(a => a.Key == name).Value.Value as string;
}
