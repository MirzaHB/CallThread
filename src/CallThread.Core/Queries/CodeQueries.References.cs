using CallThread.Core.Formatting;
using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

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

    /// <summary>
    /// Where a symbol is used, grouped by project and file, with the enclosing member of each use. With
    /// <paramref name="newName"/> (a planned rename) it also lists what the compiler can't see: mentions in
    /// strings and comments, members renamed with it, and existing members with the new name. When some
    /// projects are skipped for this platform, says whether their files mention the symbol.
    /// </summary>
    public Task<string> FindReferencesAsync(
        string symbol,
        bool includeTests = false,
        string? project = null,
        bool showCode = false,
        int limit = 200,
        bool compact = false,
        string? newName = null,
        CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var (target, problem, several) = await ResolveForAnswerAsync(view, symbol, ct).ConfigureAwait(false);
        if (several is not null) return await AnswerEachAsync(symbol, several, id => FindReferencesAsync(id, includeTests, project, showCode, limit, compact, newName, ct)).ConfigureAwait(false);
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
        var generated = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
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

                var (sourcePath, sourceLine) = SolutionView.Position(location.Location);
                var start = location.Location.SourceSpan.Start;
                if (SolutionView.IsGenerated(location.Location))
                {
                    // <CartSummary/> compiles to scaffolding with no line of its own: point at the tag instead.
                    if (referenced.Definition is INamedTypeSymbol component && location.Location.SourceTree is { } output
                        && RazorMap.SourcePath(output) is { } razorPath && await view.RazorTextAsync(razorPath, ct).ConfigureAwait(false) is { } razor)
                    {
                        foreach (var tagLine in RazorMap.TagLines(razor.ToString(), component.Name))
                        {
                            hits.TryAdd((view.RelativePath(razorPath), -tagLine), new ReferenceHit(
                                name, view.IsTestProject(document.Project), view.RelativePath(razorPath), tagLine, tagLine, "(markup)", via, false,
                                showCode ? Shorten(razor.Lines[tagLine - 1].ToString()) : ""));
                        }

                        continue;
                    }

                    if (!generated.TryGetValue(document.FilePath ?? document.Name, out var spots))
                        generated[document.FilePath ?? document.Name] = spots = [];
                    spots.Add(start);
                    continue;
                }

                var path = view.RelativePath(sourcePath);
                if (hits.TryGetValue((path, start), out var existing) && existing.Via is null) continue;

                var lineSpan = location.Location.GetLineSpan();
                var code = "";
                if (showCode && location.Location.SourceTree is { } tree)
                {
                    var text = await tree.GetTextAsync(ct).ConfigureAwait(false);
                    code = Shorten(text.Lines[lineSpan.StartLinePosition.Line].ToString());
                }

                hits[(path, start)] = new ReferenceHit(
                    name,
                    view.IsTestProject(document.Project),
                    path,
                    sourceLine,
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
            AppendGenerated();
            await AppendTextChecksAsync().ConfigureAwait(false);
            return o.Render();
        }

        o.Line($"{targetId} — {Output.Plural(all.Count, "ref")} in {Output.Plural(fileCount, "file")}");
        if (target is IEventSymbol raisedEvent)
        {
            foreach (var line in await EventSubscriberLinesAsync(view, raisedEvent, ct).ConfigureAwait(false)) o.Line(line);
            o.Line("All references:");
        }

        // Render each project's block first, then decide how much fits.
        var blocks = new List<(string Name, bool IsTest, int Count, int Files, List<string> Lines)>();
        var shown = 0;
        var overLimit = 0;
        foreach (var group in all.GroupBy(h => h.ProjectName).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var isTest = group.First().IsTest;
            var files = group.GroupBy(h => h.Path).OrderBy(f => f.Key, StringComparer.Ordinal).ToList();
            var lines = new List<string> { $"{group.Key}{(isTest ? " [test]" : "")} ({group.Count()})" };
            if (!isTest || includeTests)
            {
                foreach (var file in files)
                {
                    var fileHits = file.OrderBy(h => h.Start).ToList();
                    var take = Math.Max(0, Math.Min(fileHits.Count, limit - shown));
                    overLimit += fileHits.Count - take;
                    shown += take;
                    if (take == 0) continue;
                    if (compact)
                    {
                        var numbers = string.Join(", ", fileHits.Take(take).Select(h => h.Line.ToString(System.Globalization.CultureInfo.InvariantCulture) + (h.Candidate ? "?" : "")).Distinct(StringComparer.Ordinal));
                        lines.Add($"  {file.Key}: {numbers}");
                        continue;
                    }

                    lines.Add($"  {file.Key}");
                    foreach (var hit in fileHits.Take(take))
                    {
                        var line = $"    {Output.Pad(hit.Line.ToString(System.Globalization.CultureInfo.InvariantCulture), 5)}{hit.Container}";
                        if (hit.Via is not null) line += $"  (via {hit.Via})";
                        if (hit.Candidate) line += "  (candidate)";
                        if (showCode && hit.Code.Length > 0) line += $"  | {hit.Code}";
                        lines.Add(line);
                    }
                }
            }

            blocks.Add((group.Key, isTest, group.Count(), files.Count, lines));
        }

        var visible = blocks.Where(b => !b.IsTest || includeTests).ToList();
        var hidden = blocks.Where(b => b.IsTest && !includeTests).ToList();
        static int Size(IEnumerable<string> lines) => lines.Sum(l => l.Length + 1);
        var reserve = 160 + (hidden.Count * 70);

        if (Size(visible.SelectMany(b => b.Lines)) + o.Length + reserve <= Budget)
        {
            foreach (var line in visible.SelectMany(b => b.Lines)) o.Line(line);
        }
        else
        {
            // Too wide: summarise every project first, so nothing disappears silently, then give
            // details for the biggest projects that fit and name the ones that were cut.
            o.Line("By project: " + string.Join(", ", blocks
                .OrderByDescending(b => b.Count).ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
                .Select(b => $"{b.Name}{(b.IsTest ? " [test]" : "")} {b.Count} in {Output.Plural(b.Files, "file")}")));
            var cut = new List<string>();
            var first = true;
            foreach (var block in visible.OrderBy(b => b.IsTest).ThenByDescending(b => b.Count).ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (o.Length + Size(block.Lines) + reserve <= Budget)
                {
                    foreach (var line in block.Lines) o.Line(line);
                }
                else if (first)
                {
                    // Even the largest project alone doesn't fit: show its start, and say it was cut.
                    var fit = new List<string>();
                    var size = o.Length + reserve;
                    foreach (var line in block.Lines)
                    {
                        if (size + line.Length + 1 > Budget && fit.Count > 0) break;
                        fit.Add(line);
                        size += line.Length + 1;
                    }

                    // Don't end on a file header whose reference lines were all cut.
                    if (fit.Count > 1 && !compact && !fit[^1].StartsWith("    ", StringComparison.Ordinal)) fit.RemoveAt(fit.Count - 1);
                    foreach (var line in fit) o.Line(line);

                    cut.Add($"{block.Name} (rest of {block.Count})");
                }
                else
                {
                    cut.Add($"{block.Name} ({block.Count})");
                }

                first = false;
            }

            if (cut.Count > 0)
                o.Line($"Details cut for: {string.Join(", ", cut)}. Call again with project=<name>{(compact ? "" : ", or compact=true for path:line only")}.");
        }

        if (overLimit > 0)
            o.Line($"… {overLimit} more refs over limit={limit}. Narrow with project= or raise limit.");
        foreach (var block in hidden)
            o.Line($"{block.Name} [test] ({block.Count}) hidden; pass includeTests=true to list.");

        AppendGenerated();
        await AppendTextChecksAsync().ConfigureAwait(false);
        return o.Render("Narrow with project= or raise maxOutput.");

        static string Shorten(string line)
        {
            line = line.Trim();
            return line.Length > 120 ? line[..117] + "..." : line;
        }

        void AppendGenerated()
        {
            if (generated.Count > 0)
                o.Line($"+ {Output.Plural(generated.Values.Sum(s => s.Count), "ref")} in {Output.Plural(generated.Count, "generated file")} (rebuilt by tools; not listed)");
        }

        async Task AppendTextChecksAsync()
        {
            if (!string.IsNullOrWhiteSpace(newName))
            {
                var referenced = hits.Keys.ToHashSet();
                foreach (var line in await RenameCheckLinesAsync(view, target, newName.Trim(), referenced, includeTests, ct).ConfigureAwait(false))
                    o.Line(line);
            }

            if (projectFilter is null && await SkippedProjectMentionsAsync(view, target, ct).ConfigureAwait(false) is { } skippedLine)
                o.Line(skippedLine);
        }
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
        var (target, problem, several) = await ResolveForAnswerAsync(view, symbol, ct).ConfigureAwait(false);
        if (several is not null) return await AnswerEachAsync(symbol, several, id => FindImplementationsAsync(id, ct)).ConfigureAwait(false);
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
                    RenderGrouped(view, o, impls.OfType<INamedTypeSymbol>().Select(type =>
                    {
                        // Compare by id: the interface and the implementing type can come from different projects' compilations.
                        var direct = type.Interfaces.Any(i => SameSymbol(i, iface));
                        return new ListedSymbol(type, direct ? "" : $"  (indirect{ViaBase(type, iface)})");
                    }));

                    if (derived.Count > 0)
                    {
                        o.Line($"Derived interfaces ({derived.Count}):");
                        RenderGrouped(view, o, derived.Select(d => new ListedSymbol(d)), "  ");
                    }

                    break;
                }

            case INamedTypeSymbol { TypeKind: TypeKind.Class } cls:
                {
                    if (cls.IsSealed || cls.IsStatic)
                        return $"{id} is {(cls.IsStatic ? "static" : "sealed")}; nothing can derive from it.";

                    var derived = SymbolResolver.Dedupe(
                        await SymbolFinder.FindDerivedClassesAsync(cls, solution, transitive: true, cancellationToken: ct).ConfigureAwait(false));
                    o.Line($"{id} — {Output.Plural(derived.Count, "derived class", "derived classes")} (direct unless \": Base\" is shown)");
                    RenderGrouped(view, o, derived.OfType<INamedTypeSymbol>().Select(d =>
                        new ListedSymbol(d, d.BaseType is { } bt && !SameSymbol(bt, cls) ? $"  : {SymbolText.TypeName(bt)}" : "")));
                    break;
                }

            case INamedTypeSymbol type:
                return $"{id} is a {SymbolText.Kind(type)}; only interfaces and non-sealed classes have implementations or derived types.";

            case IMethodSymbol or IPropertySymbol or IEventSymbol when target.ContainingType?.TypeKind == TypeKind.Interface:
                {
                    var impls = SymbolResolver.Dedupe(
                        await SymbolFinder.FindImplementationsAsync(target, solution, cancellationToken: ct).ConfigureAwait(false));
                    o.Line($"{id} — {Output.Plural(impls.Count, "implementation")}");
                    RenderGrouped(view, o, impls.Select(i => new ListedSymbol(i)));
                    break;
                }

            case IMethodSymbol or IPropertySymbol or IEventSymbol when target.IsAbstract || target.IsVirtual || target.IsOverride:
                {
                    var overrides = SymbolResolver.Dedupe(
                        await SymbolFinder.FindOverridesAsync(target, solution, cancellationToken: ct).ConfigureAwait(false));
                    o.Line($"{id} — {Output.Plural(overrides.Count, "override")}");
                    RenderGrouped(view, o, overrides.Select(i => new ListedSymbol(i)));
                    break;
                }

            default:
                return $"{name} ({SymbolText.Kind(target)}) is not an interface member, abstract, virtual or override, so nothing implements or overrides it. Use find_references to see its callers.";
        }

        return o.Render();
    });

    /// <summary>For an indirect implementation, names the base type or interface that brings the interface in.</summary>
    private static string ViaBase(INamedTypeSymbol type, INamedTypeSymbol iface)
    {
        for (var bt = type.BaseType; bt is not null; bt = bt.BaseType)
        {
            if (bt.AllInterfaces.Any(i => SameSymbol(i, iface)))
                return $" via {SymbolText.TypeName(bt)}";
        }

        var viaInterface = type.Interfaces.FirstOrDefault(i =>
            i.AllInterfaces.Any(x => SameSymbol(x, iface)));
        return viaInterface is null ? "" : $" via {SymbolText.TypeName(viaInterface)}";
    }
}
