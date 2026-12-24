using CallThread.Core.Formatting;
using CallThread.Core.Frameworks;
using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>ASP.NET Core endpoints (controller actions and minimal APIs), sorted by route.</summary>
    /// <param name="filter">Optional "VERB /route", route (template segments match any value), verb, or route fragment.</param>
    /// <param name="project">Only endpoints declared in this project.</param>
    /// <param name="limit">Maximum endpoints listed.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<string> EndpointsAsync(string? filter = null, string? project = null, int limit = 100, CancellationToken ct = default) => GuardWithIndex(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var index = await EndpointIndex.GetAsync(view, ct).ConfigureAwait(false);

        Project? match = null;
        if (!string.IsNullOrWhiteSpace(project))
        {
            match = view.FindProject(project);
            if (match is null)
                return $"No project named '{project}'. Projects: " + string.Join(", ", view.PrimaryProjects.Select(SolutionView.DisplayName));
        }

        IEnumerable<Endpoint> endpoints = string.IsNullOrWhiteSpace(filter) ? index.All : index.Find(filter);
        if (match is not null)
            endpoints = endpoints.Where(e => view.ProjectOf(e.Location)?.FilePath == match.FilePath);

        var rows = FrameworkRows.FromEndpoints(view, endpoints);
        return FrameworkRows.RenderEndpoints(rows, index.All.Count, index.ConventionalActions, filter, Math.Clamp(limit, 1, 1000), Budget);
    }, reader => reader.EndpointsAsync(filter, project, Math.Clamp(limit, 1, 1000), Budget, ct));

    /// <summary>EF Core model: contexts, entities, keys, tables and navigations.</summary>
    /// <param name="context">Only this DbContext (type name).</param>
    /// <param name="entity">Only this entity (type name); shows which context(s) contain it.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<string> EfModelAsync(string? context = null, string? entity = null, CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var index = await EfModelIndex.GetAsync(view, ct).ConfigureAwait(false);
        if (index.Contexts.Count == 0)
            return "No EF Core DbContext found in the solution.";

        var contexts = index.Contexts.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(context))
        {
            contexts = contexts.Where(c => NameMatches(c.Type, context)).ToList();
            if (!contexts.Any())
                return $"No DbContext named '{context}'. Contexts: " + string.Join(", ", index.Contexts.Select(c => c.Type.Name));
        }

        var o = new Output(Budget);
        var listed = 0;
        foreach (var c in contexts)
        {
            var entities = string.IsNullOrWhiteSpace(entity)
                ? c.Entities
                : c.Entities.Where(e => NameMatches(e.Type, entity)).ToList();
            if (entities.Count == 0) continue;
            listed++;

            o.Line($"{c.Type.Name}  {Output.Plural(c.Entities.Count, "entity", "entities")}  {view.Format(c.Location)}  [{SymbolText.Id(c.Type)}]");
            foreach (var e in entities)
            {
                var facts = new List<string>();
                if (e.DbSetNames.Count > 0) facts.Add("DbSet " + string.Join(", ", e.DbSetNames));
                if (e.Owned) facts.Add("owned");
                else facts.Add(e.Key is null ? "no key found" : "key " + e.Key);
                if (e.Table is not null) facts.Add("table " + e.Table);
                facts.Add(Output.Plural(e.ScalarCount, "column"));
                o.Line($"  {e.Type.Name}  {string.Join(" · ", facts)}  {view.Format(e.Type)}");
                if (e.Navigations.Count > 0)
                {
                    o.Line("    " + string.Join(" · ", e.Navigations.Select(n =>
                        $"{n.Name} {(n.IsCollection ? "→*" : "→")} {n.Target.Name}{(n.Owned ? " (owned)" : "")}")));
                }
            }
        }

        if (listed == 0)
            return $"No entity named '{entity}' in {(string.IsNullOrWhiteSpace(context) ? "any DbContext" : context)}.";

        return o.Render("Narrow with context or entity.");
    });

    private static bool NameMatches(INamedTypeSymbol type, string name)
    {
        name = name.Trim();
        return type.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
            || SymbolText.Id(type).Equals(name, StringComparison.Ordinal)
            || type.ToDisplayString().Equals(name, StringComparison.OrdinalIgnoreCase);
    }
}
