using CallThread.Core.Formatting;
using CallThread.Core.Frameworks;
using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>
    /// One-call orientation for a feature: the endpoints, messages, services, entities and other types
    /// whose route, name, namespace or folder matches <paramref name="keyword"/>, and how they connect.
    /// </summary>
    public Task<string> FeatureMapAsync(string keyword, bool includeTests = false, CancellationToken ct = default) => Guard(async () =>
    {
        keyword = keyword.Trim();
        if (keyword.Length < 2) return "Pass a feature name, namespace or folder fragment of at least 2 characters (e.g. Orders).";

        var view = await ViewAsync(ct).ConfigureAwait(false);
        var context = await FlowContext.CreateAsync(view, includeExternal: false, limit: int.MaxValue, ct).ConfigureAwait(false);
        var matcher = new FeatureMatcher(keyword);

        // Types in the feature, by name, namespace or file path.
        var types = new List<INamedTypeSymbol>();
        var hiddenTests = 0;
        foreach (var type in await AllSourceTypesAsync(view, ct).ConfigureAwait(false))
        {
            if (!matcher.Matches(type, view)) continue;
            if (!includeTests && IsInTestProject(view, type))
            {
                hiddenTests++;
                continue;
            }

            types.Add(type);
        }

        var typeIds = types.Select(SymbolText.Id).ToHashSet(StringComparer.Ordinal);

        var endpoints = context.Endpoints.All
            .Where(e => matcher.MatchesText(e.Route)
                        || (e.Handler is not null && typeIds.Contains(SymbolText.Id(e.Handler.ContainingType.OriginalDefinition))))
            .ToList();

        var handlers = context.Messages.Handlers
            .Where(h => typeIds.Contains(SymbolText.Id(h.Message)) || typeIds.Contains(SymbolText.Id(h.Handler)))
            .Where(h => includeTests || !IsInTestProject(view, h.Handler))
            .OrderBy(h => h.Message.Name, StringComparer.Ordinal).ThenBy(h => h.Handler.Name, StringComparer.Ordinal)
            .ToList();

        var entities = context.Ef.Contexts
            .SelectMany(c => c.Entities.Select(e => (Context: c, Entity: e)))
            .Where(x => typeIds.Contains(SymbolText.Id(x.Entity.Type)))
            .GroupBy(x => SymbolText.Id(x.Entity.Type))
            .Select(g => g.First())
            .OrderBy(x => x.Entity.Type.Name, StringComparer.Ordinal)
            .ToList();

        var placed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in handlers) { placed.Add(SymbolText.Id(h.Message)); placed.Add(SymbolText.Id(h.Handler)); }
        foreach (var e in entities) placed.Add(SymbolText.Id(e.Entity.Type));
        var endpointTypes = endpoints.Where(e => e.Handler is not null).Select(e => SymbolText.Id(e.Handler!.ContainingType.OriginalDefinition)).ToHashSet(StringComparer.Ordinal);

        // Services: classes that are DI-registered (themselves or through an interface they implement).
        var services = new List<(INamedTypeSymbol Type, string? Lifetime)>();
        foreach (var type in types.Where(t => t.TypeKind == TypeKind.Class && !t.IsAbstract && !t.IsStatic && !t.IsRecord))
        {
            var id = SymbolText.Id(type);
            if (placed.Contains(id) || endpointTypes.Contains(id)) continue;
            var lifetime = DiLifetime(context.Di, type);
            // Not registered itself: still a service when it implements an interface that DI hands out.
            if (lifetime is null && !type.AllInterfaces.Any(i => context.Di.Resolve(i).Count > 0)) continue;
            services.Add((type, lifetime));
            placed.Add(id);
        }

        foreach (var id in endpointTypes) placed.Add(id);
        var others = types.Where(t => !placed.Contains(SymbolText.Id(t))).ToList();

        var o = new Output(Budget);
        o.Line($"feature '{keyword}': {Output.Plural(endpoints.Count, "endpoint")}, {Output.Plural(handlers.Count, "handler")}, " +
               $"{Output.Plural(services.Count, "service")}, {Output.Plural(entities.Count, "entity", "entities")}, {Output.Plural(others.Count, "other type")}");
        if (types.Count == 0 && endpoints.Count == 0)
        {
            o.Line("Nothing matches. Try a type name fragment, a namespace segment or a route fragment, or use find_symbol.");
            return o.Render();
        }

        if (endpoints.Count > 0)
        {
            o.Line("Endpoints");
            var width = endpoints.Max(e => e.Verb.Length + e.Route.Length) + 3;
            foreach (var e in endpoints)
                o.Line($"  {Output.Pad($"{e.Verb} {e.Route}", width)}{e.HandlerDisplay}  {view.Format(e.Location)}{Tags(e.Tags)}");
        }

        if (handlers.Count > 0)
        {
            o.Line("Messages");
            foreach (var group in handlers.GroupBy(h => SymbolText.Id(h.Message)))
            {
                var first = group.First();
                o.Line($"  {first.Kind} {first.Message.Name} ⇒ {string.Join(", ", group.Select(h => h.Handler.Name))}  {view.Format(first.Message)}");
            }
        }

        if (services.Count > 0)
        {
            o.Line("Services");
            foreach (var (type, lifetime) in services)
            {
                var bases = SymbolText.BaseList(type);
                var line = $"  {type.Name}{(bases.Count > 0 ? " : " + string.Join(", ", bases) : "")}";
                line += lifetime is not null ? $"  [DI {lifetime}]" : "  [not registered in DI]";
                o.Line($"{line}  {view.Format(type)}");
            }
        }

        if (entities.Count > 0)
        {
            o.Line("Entities");
            foreach (var (efContext, entity) in entities)
            {
                var set = entity.DbSetNames.Count > 0 ? $"{efContext.Type.Name}.{entity.DbSetNames[0]}" : $"{efContext.Type.Name} (owned)";
                var navs = entity.Navigations.Count == 0 ? "" : "  " + string.Join(", ", entity.Navigations.Select(n => (n.IsCollection ? "→* " : "→ ") + n.Target.Name));
                o.Line($"  {entity.Type.Name}  {set}{navs}  {view.Format(entity.Type)}");
            }
        }

        if (others.Count > 0)
        {
            o.Line("Other types");
            foreach (var group in others.GroupBy(SymbolText.Kind).OrderBy(g => g.Key, StringComparer.Ordinal))
                o.Line($"  {group.Key}: {string.Join(", ", group.Select(t => t.Name).Order(StringComparer.Ordinal))}");
        }

        var connections = await FeatureConnectionsAsync(context, endpoints, handlers, services.Select(s => s.Type).ToList(), ct).ConfigureAwait(false);
        if (connections.Count > 0)
        {
            o.Line("Connections");
            foreach (var c in connections) o.Line("  " + c);
        }

        if (hiddenTests > 0) o.Line($"{Output.Plural(hiddenTests, "test type")} hidden; pass includeTests=true to list.");
        var next = endpoints.FirstOrDefault();
        o.Line(next is not null
            ? $"Next: trace_flow \"{next.Verb} {next.Route}\" for the full call tree."
            : "Next: trace_flow on a handler or service method for the full call tree.");
        return o.Render("Use a more specific keyword.");
    });

    /// <summary>Type-level edges: who in the feature calls/dispatches to what, resolved through DI and message handlers.</summary>
    private static async Task<List<string>> FeatureConnectionsAsync(
        FlowContext context, List<Endpoint> endpoints, List<MessageHandler> handlers, List<INamedTypeSymbol> services, CancellationToken ct)
    {
        // Source members to scan, grouped by the type they belong to (in a stable order).
        var sources = new List<(string From, List<ISymbol> Members)>();
        void AddSource(string from, IEnumerable<ISymbol> members)
        {
            var existing = sources.FirstOrDefault(s => s.From == from);
            if (existing.Members is null) sources.Add((from, members.ToList()));
            else existing.Members.AddRange(members);
        }

        foreach (var group in endpoints.Where(e => e.Handler is not null).GroupBy(e => e.Handler!.ContainingType.Name))
            AddSource(group.Key, group.Select(e => (ISymbol)e.Handler!.OriginalDefinition));
        foreach (var h in handlers)
            AddSource(h.Handler.Name, [h.Handle.OriginalDefinition]);
        foreach (var s in services)
            AddSource(s.Name, s.GetMembers().Where(m => m is IMethodSymbol { MethodKind: MethodKind.Ordinary } && !m.IsImplicitlyDeclared && HasBody(m)));

        var lines = new List<string>();
        foreach (var (from, members) in sources)
        {
            var targets = new List<string>();
            void AddTarget(string t)
            {
                if (t != from && !targets.Contains(t)) targets.Add(t);
            }

            foreach (var member in members.DistinctBy(SymbolText.Id))
            {
                foreach (var step in await CollectFlowStepsAsync(context, member, ct).ConfigureAwait(false))
                {
                    switch (step.Kind)
                    {
                        case FlowStepKind.Dispatch:
                            AddTarget($"{(step.Symbol.Name == "Publish" ? "publishes" : "sends")} {step.Type!.Name}");
                            break;
                        case FlowStepKind.EfSet:
                            AddTarget($"[EF: {step.Type!.Name}]");
                            break;
                        case FlowStepKind.EfSave:
                            AddTarget($"[EF save: {step.Type?.Name}]");
                            break;
                        case FlowStepKind.Http:
                            AddTarget("[HTTP out]");
                            break;
                        case FlowStepKind.Boundary:
                            AddTarget(step.Link!.Summary ?? step.Link.Text);
                            break;
                        default:
                            {
                                var callee = step.Symbol;
                                if (!callee.Locations.Any(l => l.IsInSource) || callee.ContainingType is null) break;
                                if (callee.ContainingType.TypeKind == TypeKind.Interface || callee.IsAbstract)
                                {
                                    var (chosen, _) = await ResolveDispatchAsync(context, callee, ct).ConfigureAwait(false);
                                    AddTarget(chosen is null
                                        ? callee.ContainingType.Name
                                        : $"{chosen.ContainingType.Name} (via {callee.ContainingType.Name})");
                                }
                                else if (!callee.ContainingType.IsRecord && callee.ContainingType.TypeKind == TypeKind.Class)
                                {
                                    AddTarget(callee.ContainingType.Name);
                                }

                                break;
                            }
                    }
                }
            }

            if (targets.Count > 0) lines.Add($"{from} → {string.Join(", ", targets)}");
        }

        return lines;
    }

    private static string? DiLifetime(DiIndex di, INamedTypeSymbol type)
    {
        var key = DiIndex.DefinitionKey(type);
        var registration = di.All.LastOrDefault(r =>
            (r.Implementation is not null && DiIndex.DefinitionKey(r.Implementation) == key) || DiIndex.DefinitionKey(r.Service) == key);
        return registration?.Lifetime;
    }

    private static async Task<List<INamedTypeSymbol>> AllSourceTypesAsync(SolutionView view, CancellationToken ct)
    {
        var result = new List<INamedTypeSymbol>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in view.PrimaryProjects)
        {
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            if (compilation is null) continue;
            var stack = new Stack<INamespaceOrTypeSymbol>();
            stack.Push(compilation.Assembly.GlobalNamespace);
            while (stack.Count > 0)
            {
                foreach (var member in stack.Pop().GetMembers())
                {
                    if (member is INamespaceSymbol ns)
                    {
                        stack.Push(ns);
                    }
                    else if (member is INamedTypeSymbol type)
                    {
                        stack.Push(type);
                        if (type.IsImplicitlyDeclared || !type.Locations.Any(l => l.IsInSource && !SolutionView.IsGenerated(l))) continue;
                        if (seen.Add(SymbolText.Id(type))) result.Add(type);
                    }
                }
            }
        }

        return result
            .OrderBy(t => t.Locations.First(l => l.IsInSource).SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(t => t.Locations.First(l => l.IsInSource).SourceSpan.Start)
            .ToList();
    }

    /// <summary>Case-insensitive match of a keyword (and its singular form) against names, namespaces and folders.</summary>
    private sealed class FeatureMatcher
    {
        private readonly string _keyword;
        private readonly string _stem;

        public FeatureMatcher(string keyword)
        {
            _keyword = keyword;
            _stem = keyword.Length > 3 && keyword.EndsWith("ies", StringComparison.OrdinalIgnoreCase) ? keyword[..^3] + "y"
                : keyword.Length > 3 && keyword.EndsWith('s') ? keyword[..^1]
                : keyword;
        }

        public bool MatchesText(string text)
            => text.Contains(_keyword, StringComparison.OrdinalIgnoreCase) || text.Contains(_stem, StringComparison.OrdinalIgnoreCase);

        public bool Matches(INamedTypeSymbol type, SolutionView view)
        {
            if (MatchesText(type.Name)) return true;
            for (var ns = type.ContainingNamespace; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace)
            {
                if (ns.Name.Equals(_keyword, StringComparison.OrdinalIgnoreCase) || ns.Name.Equals(_stem, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            // Folder segments of the file (not the file name, which is usually the type name).
            var path = view.RelativePath(SolutionView.Position(type.Locations.First(l => l.IsInSource)).Path);
            var folders = path.Split('/')[..^1];
            return folders.Any(f => f.Equals(_keyword, StringComparison.OrdinalIgnoreCase) || f.Equals(_stem, StringComparison.OrdinalIgnoreCase));
        }
    }
}
