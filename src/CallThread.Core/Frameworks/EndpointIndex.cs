using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using CallThread.Core.Symbols;

namespace CallThread.Core.Frameworks;

/// <summary>One HTTP endpoint found in source.</summary>
/// <param name="Verb">HTTP method(s), upper case: "GET", "POST", "GET,POST", or "ANY".</param>
/// <param name="Route">Route template with a leading slash, e.g. "/api/orders/{id:guid}".</param>
/// <param name="Handler">The method that handles the request, when it can be determined. For a lambda whose body is a single call, the called method.</param>
/// <param name="HandlerDisplay">Short text for the handler, e.g. "OrdersController.Get" or "lambda in CatalogEndpoints.MapCatalog".</param>
/// <param name="Kind">"controller" or "minimal".</param>
/// <param name="Location">The action method (controllers, method-group handlers) or the Map call (lambdas).</param>
/// <param name="Tags">Extra facts: "auth" (requires authorization), "anon" (allows anonymous).</param>
public sealed record Endpoint(
    string Verb,
    string Route,
    IMethodSymbol? Handler,
    string HandlerDisplay,
    string Kind,
    Location Location,
    IReadOnlyList<string> Tags);

/// <summary>
/// ASP.NET Core endpoints in the solution: attribute-routed controller actions and minimal APIs
/// (MapGet/MapPost/... including MapGroup prefixes). Built once per <see cref="Solution"/> snapshot.
/// </summary>
public sealed class EndpointIndex
{
    private static readonly ConditionalWeakTable<Solution, Task<EndpointIndex>> Cache = new();

    private EndpointIndex(IReadOnlyList<Endpoint> endpoints, int conventionalActions)
    {
        All = endpoints;
        ConventionalActions = conventionalActions;
    }

    /// <summary>Every endpoint, sorted by route then verb.</summary>
    public IReadOnlyList<Endpoint> All { get; }

    /// <summary>
    /// Controller actions that have no attribute route. They are reached through conventional
    /// routes (MapControllerRoute), which this index does not evaluate.
    /// </summary>
    public int ConventionalActions { get; }

    /// <summary>Builds (or returns the cached) index for the view's solution snapshot.</summary>
    public static Task<EndpointIndex> GetAsync(SolutionView view, CancellationToken ct)
    {
        // Build without the caller's token so one cancelled call doesn't poison the cache.
        var task = Cache.GetValue(view.Solution, _ => Task.Run(() => BuildAsync(view, CancellationToken.None)));
        return task.WaitAsync(ct);
    }

    /// <summary>
    /// Endpoints matching a query such as "POST /api/orders", "/api/orders/{id}", "GET" or a route
    /// fragment ("catalog"). Template segments match any value ("/api/orders/42" finds
    /// "/api/orders/{id:guid}"). Exact and template matches come first; substring matches only when
    /// there are none.
    /// </summary>
    public IReadOnlyList<Endpoint> Find(string query) => FindIn(All, e => e.Verb, e => e.Route, query);

    /// <summary>The matching rules of <see cref="Find"/> over any endpoint-like items (e.g. rows read from the index).</summary>
    public static IReadOnlyList<T> FindIn<T>(IEnumerable<T> items, Func<T, string> verbOf, Func<T, string> routeOf, string query)
    {
        var (verb, route) = ParseQuery(query);
        var candidates = items.Where(e => verb is null || VerbMatches(verbOf(e), verb)).ToList();
        if (route is null) return candidates;

        var normalized = RouteText.Normalize(route);
        var exact = candidates.Where(e => RouteText.TemplateMatches(routeOf(e), normalized)).ToList();
        if (exact.Count > 0) return exact;

        return candidates.Where(e => routeOf(e).Contains(route.Trim('/'), StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>Endpoints handled by this method (compared by documentation id, so any compilation's symbol works).</summary>
    public IReadOnlyList<Endpoint> ForHandler(IMethodSymbol method)
    {
        var id = SymbolText.Id(method);
        return All.Where(e => e.Handler is not null && SymbolText.Id(e.Handler) == id).ToList();
    }

    private static readonly string[] Verbs = ["GET", "POST", "PUT", "DELETE", "PATCH", "HEAD", "OPTIONS", "ANY"];

    private static (string? Verb, string? Route) ParseQuery(string query)
    {
        var parts = query.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return (null, null);
        if (Verbs.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
            return (parts[0].ToUpperInvariant(), parts.Length > 1 ? parts[1] : null);
        return (null, query.Trim());
    }

    private static bool VerbMatches(string endpointVerb, string verb)
        => endpointVerb == "ANY" || verb == "ANY" || endpointVerb.Split(',').Contains(verb, StringComparer.Ordinal);

    private static async Task<EndpointIndex> BuildAsync(SolutionView view, CancellationToken ct)
    {
        var endpoints = new List<Endpoint>();
        var conventional = 0;
        foreach (var project in view.PrimaryProjects)
        {
            if (view.IsTestProject(project)) continue;
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            if (compilation is null) continue;

            var mvc = ControllerEndpoints.TryCreate(compilation);
            var minimal = MinimalApiEndpoints.TryCreate(compilation, view);
            if (mvc is null && minimal is null) continue;

            foreach (var document in project.Documents)
            {
                var tree = await document.GetSyntaxTreeAsync(ct).ConfigureAwait(false);
                if (tree is null) continue;
                var model = compilation.GetSemanticModel(tree);
                var root = await tree.GetRootAsync(ct).ConfigureAwait(false);
                if (mvc is not null) conventional += mvc.Collect(model, root, endpoints, ct);
                if (minimal is not null) await minimal.CollectAsync(model, root, endpoints, ct).ConfigureAwait(false);
            }
        }

        var unique = endpoints
            .DistinctBy(e => (e.Verb, e.Route, e.HandlerDisplay, e.Location.SourceSpan.Start, e.Location.SourceTree?.FilePath))
            .OrderBy(e => e.Route, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => VerbOrder(e.Verb))
            .ThenBy(e => e.HandlerDisplay, StringComparer.Ordinal)
            .ToList();
        return new EndpointIndex(unique, conventional);
    }

    private static int VerbOrder(string verb) => Array.IndexOf(Verbs, verb.Split(',')[0]) is var i and >= 0 ? i : Verbs.Length;
}

/// <summary>Route template helpers.</summary>
internal static class RouteText
{
    /// <summary>Leading slash, no trailing slash (except root), no doubled slashes.</summary>
    public static string Normalize(string route)
    {
        var r = route.Trim();
        if (r.StartsWith("~/", StringComparison.Ordinal)) r = r[1..];
        while (r.Contains("//", StringComparison.Ordinal)) r = r.Replace("//", "/", StringComparison.Ordinal);
        if (!r.StartsWith('/')) r = "/" + r;
        if (r.Length > 1) r = r.TrimEnd('/');
        return r;
    }

    /// <summary>
    /// Joins a prefix and a template. For controller attribute routes an absolute template ("/x", "~/x")
    /// replaces the controller prefix; MapGroup prefixes always apply (pass <paramref name="absoluteWins"/> false).
    /// </summary>
    public static string Combine(string? prefix, string? template, bool absoluteWins = true)
    {
        template ??= "";
        if (absoluteWins && (template.StartsWith('/') || template.StartsWith("~/", StringComparison.Ordinal)))
            return Normalize(template);
        return Normalize((prefix ?? "").TrimEnd('/') + "/" + template.TrimStart('~').TrimStart('/'));
    }

    /// <summary>
    /// True when the query route fits the template: literal segments compare case-insensitively,
    /// a "{...}" segment on either side matches any segment, catch-alls ("{**rest}") match the remainder.
    /// </summary>
    public static bool TemplateMatches(string template, string query)
    {
        var t = template.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var q = query.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < t.Length; i++)
        {
            if (IsCatchAll(t[i])) return true;
            if (i >= q.Length) return IsOptional(t[i]) && t.Skip(i).All(IsOptional);
            if (IsParameter(t[i]) || IsParameter(q[i])) continue;
            if (!string.Equals(t[i], q[i], StringComparison.OrdinalIgnoreCase)) return false;
        }

        return q.Length == t.Length;
    }

    private static bool IsParameter(string segment) => segment.StartsWith('{') && segment.EndsWith('}');

    private static bool IsCatchAll(string segment) => segment.StartsWith("{*", StringComparison.Ordinal);

    private static bool IsOptional(string segment) => IsParameter(segment) && segment.Contains('?', StringComparison.Ordinal);
}
