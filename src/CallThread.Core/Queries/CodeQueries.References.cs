using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using CallThread.Core.Formatting;
using CallThread.Core.Symbols;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    private sealed record ReferenceHit(
        string ProjectName,
        bool IsTest,
        string Path,
        int Line,
        int Start,
        string Container,
        string? Via,
        bool Candidate,
        string Code);

    /// <summary>Where a symbol is used, grouped by project and file, with the enclosing member of each use.</summary>
    public Task<string> FindReferencesAsync(
        string symbol,
        bool includeTests = false,
        string? project = null,
        bool showCode = false,
        int limit = 200,
        CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var (target, problem) = await ResolveOneAsync(view, symbol, ct).ConfigureAwait(false);
        if (target is null) return problem!;

        Project? projectFilter = null;
        if (!string.IsNullOrWhiteSpace(project))
        {
            projectFilter = view.FindProject(project);
            if (projectFilter is null)
                return $"No project named '{project}'. Projects: {string.Join(", ", view.PrimaryProjects.Select(SolutionView.DisplayName))}";
        }

        var targetId = SymbolText.Id(target);
        var found = await SymbolFinder.FindReferencesAsync(target, view.Solution, ct).ConfigureAwait(false);

        // Keyed by file + position: multi-targeted projects and cascaded definitions can report the same spot twice.
        var hits = new Dictionary<(string Path, int Start), ReferenceHit>();
        foreach (var referenced in found)
        {
            var via = IsPartOf(referenced.Definition, target, targetId) ? null : SymbolText.MemberName(referenced.Definition);
            foreach (var location in referenced.Locations)
            {
                if (location.IsImplicit || !location.Location.IsInSource) continue;
                var document = location.Document;
                var name = SolutionView.DisplayName(document.Project);
                if (projectFilter is not null && !name.Equals(SolutionView.DisplayName(projectFilter), StringComparison.OrdinalIgnoreCase))
                    continue;

                var path = view.RelativePath(document.FilePath);
                var start = location.Location.SourceSpan.Start;
                if (hits.TryGetValue((path, start), out var existing) && existing.Via is null) continue;

                var lineSpan = location.Location.GetLineSpan();
                var code = "";
                if (showCode && location.Location.SourceTree is { } tree)
                {
                    var text = await tree.GetTextAsync(ct).ConfigureAwait(false);
                    code = text.Lines[lineSpan.StartLinePosition.Line].ToString().Trim();
                    if (code.Length > 120) code = code[..117] + "...";
                }

                hits[(path, start)] = new ReferenceHit(
                    name,
                    view.IsTestProject(document.Project),
                    path,
                    lineSpan.StartLinePosition.Line + 1,
                    start,
                    await ContainerNameAsync(document, location.Location, ct).ConfigureAwait(false),
                    via,
                    location.IsCandidateLocation,
                    code);
            }
        }

        var all = hits.Values.ToList();
        var fileCount = all.Select(h => h.Path).Distinct(StringComparer.Ordinal).Count();
        var o = new Output(Budget);
        if (all.Count == 0)
        {
            o.Line($"{targetId} — no references found{(projectFilter is null ? "" : $" in {SolutionView.DisplayName(projectFilter)}")}.");
            return o.Render();
        }

        o.Line($"{targetId} — {Output.Plural(all.Count, "ref")} in {Output.Plural(fileCount, "file")}");

        var hiddenTests = new List<(string Project, int Count)>();
        var shown = 0;
        var truncated = 0;
        foreach (var group in all.GroupBy(h => h.ProjectName).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var isTest = group.First().IsTest;
            if (isTest && !includeTests)
            {
                hiddenTests.Add((group.Key, group.Count()));
                continue;
            }

            o.Line($"{group.Key}{(isTest ? " [test]" : "")} ({group.Count()})");
            foreach (var file in group.GroupBy(h => h.Path).OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                o.Line($"  {file.Key}");
                foreach (var hit in file.OrderBy(h => h.Start))
                {
                    if (shown >= limit)
                    {
                        truncated++;
                        continue;
                    }

                    shown++;
                    var line = $"    {Output.Pad(hit.Line.ToString(System.Globalization.CultureInfo.InvariantCulture), 5)}{hit.Container}";
                    if (hit.Via is not null) line += $"  (via {hit.Via})";
                    if (hit.Candidate) line += "  (candidate)";
                    if (showCode && hit.Code.Length > 0) line += $"  | {hit.Code}";
                    o.Line(line);
                }
            }
        }

        if (truncated > 0)
            o.Line($"… {truncated} more refs over limit={limit}. Narrow with project=.");
        foreach (var (name, count) in hiddenTests)
            o.Line($"{name} [test] ({count}) hidden; pass includeTests=true to list.");

        return o.Render("Narrow with project= or raise maxOutput.");
    });

    /// <summary>True when a cascaded definition is just another face of the target (its constructor or accessor).</summary>
    private static bool IsPartOf(ISymbol definition, ISymbol target, string targetId)
    {
        if (SymbolText.Id(definition) == targetId) return true;
        return definition switch
        {
            IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } ctor
                => SymbolEqualityComparer.Default.Equals(ctor.ContainingType.OriginalDefinition, target.OriginalDefinition),
            IMethodSymbol { AssociatedSymbol: { } associated }
                => SymbolText.Id(associated) == targetId,
            _ => false,
        };
    }

    /// <summary>Implementations of an interface or interface member, overrides of a virtual member, or derived classes.</summary>
    public Task<string> FindImplementationsAsync(string symbol, CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var (target, problem) = await ResolveOneAsync(view, symbol, ct).ConfigureAwait(false);
        if (target is null) return problem!;

        var solution = view.Solution;
        var id = SymbolText.Id(target);
        var name = SymbolText.MemberName(target);
        var o = new Output(Budget);

        switch (target)
        {
            case INamedTypeSymbol { TypeKind: TypeKind.Interface } iface:
            {
                var impls = SymbolResolver.Dedupe(
                    await SymbolFinder.FindImplementationsAsync(iface, solution, transitive: true, cancellationToken: ct).ConfigureAwait(false));
                var derived = SymbolResolver.Dedupe(
                    await SymbolFinder.FindDerivedInterfacesAsync(iface, solution, transitive: true, cancellationToken: ct).ConfigureAwait(false));
                o.Line($"{id} — {Output.Plural(impls.Count, "implementation")}");
                foreach (var impl in SortSymbols(impls))
                {
                    var type = (INamedTypeSymbol)impl;
                    var direct = type.Interfaces.Any(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, iface.OriginalDefinition));
                    var suffix = direct ? "" : $"  (indirect{ViaBase(type, iface)})";
                    o.Line(SymbolLine(view, impl) + suffix);
                }

                if (derived.Count > 0)
                {
                    o.Line($"Derived interfaces ({derived.Count}):");
                    foreach (var d in SortSymbols(derived)) o.Line("  " + SymbolLine(view, d));
                }

                break;
            }

            case INamedTypeSymbol { TypeKind: TypeKind.Class } cls:
            {
                if (cls.IsSealed || cls.IsStatic)
                    return $"{id} is {(cls.IsStatic ? "static" : "sealed")}; nothing can derive from it.";

                var derived = SymbolResolver.Dedupe(
                    await SymbolFinder.FindDerivedClassesAsync(cls, solution, transitive: true, cancellationToken: ct).ConfigureAwait(false));
                o.Line($"{id} — {Output.Plural(derived.Count, "derived class", "derived classes")}");
                foreach (var d in SortSymbols(derived))
                {
                    var baseName = ((INamedTypeSymbol)d).BaseType is { } bt ? SymbolText.TypeName(bt) : "?";
                    o.Line($"{SymbolLine(view, d)}  : {baseName}");
                }

                break;
            }

            case INamedTypeSymbol type:
                return $"{id} is a {SymbolText.Kind(type)}; only interfaces and non-sealed classes have implementations or derived types.";

            case IMethodSymbol or IPropertySymbol or IEventSymbol when target.ContainingType?.TypeKind == TypeKind.Interface:
            {
                var impls = SymbolResolver.Dedupe(
                    await SymbolFinder.FindImplementationsAsync(target, solution, cancellationToken: ct).ConfigureAwait(false));
                o.Line($"{id} — {Output.Plural(impls.Count, "implementation")}");
                foreach (var impl in SortSymbols(impls)) o.Line(SymbolLine(view, impl));
                break;
            }

            case IMethodSymbol or IPropertySymbol or IEventSymbol when target.IsAbstract || target.IsVirtual || target.IsOverride:
            {
                var overrides = SymbolResolver.Dedupe(
                    await SymbolFinder.FindOverridesAsync(target, solution, cancellationToken: ct).ConfigureAwait(false));
                o.Line($"{id} — {Output.Plural(overrides.Count, "override")}");
                foreach (var ov in SortSymbols(overrides)) o.Line(SymbolLine(view, ov));
                break;
            }

            default:
                return $"{name} ({SymbolText.Kind(target)}) is not an interface member, abstract, virtual or override, so nothing implements or overrides it. Use find_references to see its callers.";
        }

        return o.Render();
    });

    private static IEnumerable<ISymbol> SortSymbols(IEnumerable<ISymbol> symbols)
        => symbols.OrderBy(SymbolText.Id, StringComparer.Ordinal);

    /// <summary>"kind  ID  path:line", tagged [test] when declared in a test project.</summary>
    private static string SymbolLine(SolutionView view, ISymbol symbol)
    {
        var line = $"{Output.Pad(SymbolText.Kind(symbol), 9)}{SymbolText.Id(symbol)}  {view.Format(symbol)}";
        var location = symbol.Locations.FirstOrDefault(l => l.IsInSource);
        if (location is not null && view.ProjectOf(location) is { } project && view.IsTestProject(project))
            line += " [test]";
        return line;
    }

    /// <summary>For an indirect implementation, names the base type or interface that brings the interface in.</summary>
    private static string ViaBase(INamedTypeSymbol type, INamedTypeSymbol iface)
    {
        for (var bt = type.BaseType; bt is not null; bt = bt.BaseType)
        {
            if (bt.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, iface.OriginalDefinition)))
                return $" via {SymbolText.TypeName(bt)}";
        }

        var viaInterface = type.Interfaces.FirstOrDefault(i =>
            i.AllInterfaces.Any(x => SymbolEqualityComparer.Default.Equals(x.OriginalDefinition, iface.OriginalDefinition)));
        return viaInterface is null ? "" : $" via {SymbolText.TypeName(viaInterface)}";
    }
}
