using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace CallThread.Core.Impact;

/// <summary>A symbol whose declaration was touched by the diff.</summary>
/// <param name="Symbol">The symbol on the side where it exists (new side, or old side when removed).</param>
/// <param name="OnOldSide">True when <paramref name="Symbol"/> belongs to the old-side solution (removed symbols).</param>
/// <param name="Change">How it changed.</param>
internal sealed record ChangedSymbol(ISymbol Symbol, bool OnOldSide, ImpactChange Change);

/// <summary>Result of mapping file changes onto symbols.</summary>
internal sealed record ChangeMapping(
    Solution NewSolution,
    Solution OldSolution,
    IReadOnlyList<ChangedSymbol> Changed,
    IReadOnlyList<ImpactUnmapped> Unmapped,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Maps changed line ranges to the members and types they touch. Builds two solution snapshots,
/// "new" (current text: working tree or index) and "old" (text at the base commit), by swapping
/// only the changed documents into the loaded solution, so both sides get exact semantic symbols
/// and documentation ids. Nothing is written to disk.
/// </summary>
internal static class ChangeMapper
{
    private sealed record Decl(ISymbol Symbol, int StartLine, int EndLine, bool IsType, IReadOnlyList<(int Start, int End)> ChildRanges);

    private sealed class Accumulator
    {
        public ISymbol? New { get; set; }
        public ISymbol? Old { get; set; }
        public int Added { get; set; }
        public int Removed { get; set; }
    }

    public static async Task<ChangeMapping> MapAsync(
        SolutionView view,
        string gitRoot,
        IReadOnlyList<FileChange> changes,
        string? oldCommit,
        bool newFromIndex,
        bool gitAvailable,
        CancellationToken ct)
    {
        var unmapped = new List<ImpactUnmapped>();
        var warnings = new List<string>();
        var newSolution = view.Solution;
        var oldSolution = view.Solution;
        var work = new List<(FileChange Change, DocumentId? NewDoc, DocumentId? OldDoc, bool HasOldText)>();
        var razorWork = new List<(FileChange Change, string Path, bool HasOldText)>();
        var missingOldText = false;

        foreach (var change in changes)
        {
            var newFull = Full(gitRoot, change.Path);
            var oldFull = Full(gitRoot, change.OldPath ?? change.Path);
            var relToSolution = view.RelativePath(newFull);

            if (RazorMap.IsRazorFile(change.Path) && RazorDocument(newSolution, newFull) is { } razorDoc && change.Status != "deleted")
            {
                var after = newFromIndex
                    ? await GitDiff.ShowIndexAsync(gitRoot, change.Path, ct).ConfigureAwait(false)
                    : await ReadFileAsync(newFull, ct).ConfigureAwait(false);
                var before = change.Status != "added" && gitAvailable
                    ? await GitDiff.ShowAsync(gitRoot, oldCommit, change.OldPath ?? change.Path, ct).ConfigureAwait(false)
                    : null;
                if (after is not null && (await newSolution.GetAdditionalDocument(razorDoc)!.GetTextAsync(ct).ConfigureAwait(false)).ToString() != after)
                    newSolution = newSolution.WithAdditionalDocumentText(razorDoc, SourceText.From(after));
                oldSolution = before is null
                    ? oldSolution.RemoveAdditionalDocument(razorDoc)
                    : oldSolution.WithAdditionalDocumentText(razorDoc, SourceText.From(before));
                if (before is null && change.Status != "added") missingOldText = true;
                razorWork.Add((change, newFull, before is not null || change.Status == "added"));
                continue;
            }

            if (!change.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                unmapped.Add(new ImpactUnmapped(relToSolution, RazorMap.IsRazorFile(change.Path) ? "Razor file that is deleted or not loaded yet" : "not a C# file"));
                continue;
            }

            if (IsBuildOutput(change.Path))
            {
                unmapped.Add(new ImpactUnmapped(relToSolution, "build output"));
                continue;
            }

            var deleted = change.Status == "deleted";
            var added = change.Status == "added";
            var project = ProjectFor(view, newFull) ?? ProjectFor(view, oldFull);
            if (project is null)
            {
                unmapped.Add(new ImpactUnmapped(relToSolution, "not part of a loaded C# project"));
                continue;
            }

            // New-side text.
            string? newText = null;
            if (!deleted)
            {
                newText = newFromIndex
                    ? await GitDiff.ShowIndexAsync(gitRoot, change.Path, ct).ConfigureAwait(false)
                    : await ReadFileAsync(newFull, ct).ConfigureAwait(false);
            }

            // Old-side text.
            string? oldText = null;
            if (!added && gitAvailable)
                oldText = await GitDiff.ShowAsync(gitRoot, oldCommit, change.OldPath ?? change.Path, ct).ConfigureAwait(false);
            var hasOldText = added || oldText is not null;
            if (!hasOldText) missingOldText = true;

            // Apply to the new side.
            DocumentId? newDoc = FindDocument(newSolution, project, newFull);
            if (change.OldPath is not null && FindDocument(newSolution, project, oldFull) is { } staleOld && staleOld != newDoc)
                newSolution = newSolution.RemoveDocument(staleOld);
            if (newText is not null)
            {
                if (newDoc is null)
                {
                    newDoc = DocumentId.CreateNewId(project.Id, newFull);
                    newSolution = newSolution.AddDocument(newDoc, Path.GetFileName(newFull), SourceText.From(newText), filePath: newFull);
                }
                else if ((await newSolution.GetDocument(newDoc)!.GetTextAsync(ct).ConfigureAwait(false)).ToString() != newText)
                {
                    newSolution = newSolution.WithDocumentText(newDoc, SourceText.From(newText));
                }
            }
            else if (newDoc is not null)
            {
                newSolution = newSolution.RemoveDocument(newDoc);
                newDoc = null;
            }

            // Apply to the old side.
            DocumentId? oldDoc = FindDocument(oldSolution, project, oldFull);
            if (change.OldPath is not null && FindDocument(oldSolution, project, newFull) is { } renamedTo && renamedTo != oldDoc)
                oldSolution = oldSolution.RemoveDocument(renamedTo);
            if (oldText is not null)
            {
                if (oldDoc is null)
                {
                    oldDoc = DocumentId.CreateNewId(project.Id, oldFull);
                    oldSolution = oldSolution.AddDocument(oldDoc, Path.GetFileName(oldFull), SourceText.From(oldText), filePath: oldFull);
                }
                else
                {
                    oldSolution = oldSolution.WithDocumentText(oldDoc, SourceText.From(oldText));
                }
            }
            else if (added && oldDoc is not null)
            {
                oldSolution = oldSolution.RemoveDocument(oldDoc);
                oldDoc = null;
            }
            else if (!hasOldText)
            {
                oldDoc = null; // unknown old text: attribute removals to the new side
            }

            work.Add((change, newDoc, oldDoc, hasOldText));
        }

        if (missingOldText)
            warnings.Add(gitAvailable
                ? "old text unavailable for some files; removed members there are not detected"
                : "git unavailable: removed members are not detected and removed lines are approximate");

        var byId = new Dictionary<string, Accumulator>(StringComparer.Ordinal);
        foreach (var (change, newDoc, oldDoc, hasOldText) in work)
        {
            // Blank lines carry no meaning; counting them would mark a type as changed when a member was added.
            var addedLines = await NonBlankAsync(newDoc is null ? null : newSolution.GetDocument(newDoc),
                ExpandRanges(change.Hunks.Select(h => (h.NewStart, h.NewLines))), ct).ConfigureAwait(false);
            var removedLines = await NonBlankAsync(oldDoc is null ? null : oldSolution.GetDocument(oldDoc),
                ExpandRanges(change.Hunks.Select(h => (h.OldStart, h.OldLines))), ct).ConfigureAwait(false);

            List<Decl> newDecls = newDoc is null ? [] : await DeclarationsAsync(newSolution.GetDocument(newDoc)!, ct).ConfigureAwait(false);
            List<Decl> oldDecls = oldDoc is null ? [] : await DeclarationsAsync(oldSolution.GetDocument(oldDoc)!, ct).ConfigureAwait(false);
            Credit(change, newDecls, oldDecls, addedLines, removedLines, hasOldText);
        }

        if (razorWork.Count > 0)
        {
            var newRazor = await RazorDeclarationsAsync(new SolutionView(newSolution, view.RootDirectory), ct).ConfigureAwait(false);
            var oldRazor = await RazorDeclarationsAsync(new SolutionView(oldSolution, view.RootDirectory), ct).ConfigureAwait(false);
            foreach (var (change, path, hasOldText) in razorWork)
            {
                var addedLines = await NonBlankAsync(RazorDocument(newSolution, path) is { } n ? newSolution.GetAdditionalDocument(n) : null,
                    ExpandRanges(change.Hunks.Select(h => (h.NewStart, h.NewLines))), ct).ConfigureAwait(false);
                var removedLines = await NonBlankAsync(RazorDocument(oldSolution, path) is { } o ? oldSolution.GetAdditionalDocument(o) : null,
                    ExpandRanges(change.Hunks.Select(h => (h.OldStart, h.OldLines))), ct).ConfigureAwait(false);
                Credit(change, newRazor.GetValueOrDefault(path) ?? [], oldRazor.GetValueOrDefault(path) ?? [], addedLines, removedLines, hasOldText);
            }
        }

        var changed = await ClassifyAsync(byId, newSolution, oldSolution, ct).ConfigureAwait(false);
        return new ChangeMapping(newSolution, oldSolution, changed, unmapped, warnings);

        // Adds a file's changed lines to the declarations that contain them.
        void Credit(FileChange change, List<Decl> newDecls, List<Decl> oldDecls, HashSet<int> addedLines, HashSet<int> removedLines, bool hasOldText)
        {
            var touched = false;
            foreach (var decl in newDecls)
            {
                var n = Count(decl, addedLines);
                var r = hasOldText ? 0 : CountDeletionsNear(decl, change.Hunks);
                var acc = Get(byId, decl.Symbol);
                acc.New ??= decl.Symbol;
                acc.Added += n;
                acc.Removed += r;
                touched |= n + r > 0;
            }

            foreach (var decl in oldDecls)
            {
                var r = Count(decl, removedLines);
                var acc = Get(byId, decl.Symbol);
                acc.Old ??= decl.Symbol;
                acc.Removed += r;
                touched |= r > 0;
            }

            if (!touched && change.Hunks.Count > 0)
                unmapped.Add(new ImpactUnmapped(RelativeToSolution(view, gitRoot, change.Path), "no member or type changed (usings, comments or whitespace only)"));
            else if (change.Hunks.Count == 0 && change.Status is not "deleted" and not "renamed")
                unmapped.Add(new ImpactUnmapped(RelativeToSolution(view, gitRoot, change.Path), "no line changes"));
        }
    }

    private static DocumentId? RazorDocument(Solution solution, string path)
        => solution.GetDocumentIdsWithFilePath(path).FirstOrDefault(id => solution.GetAdditionalDocument(id) is not null);

    /// <summary>
    /// What each .razor/.cshtml file declares, in that file's own lines: the members of its code blocks, and the
    /// component itself for everything else (markup and directives).
    /// </summary>
    private static async Task<Dictionary<string, List<Decl>>> RazorDeclarationsAsync(SolutionView view, CancellationToken ct)
    {
        var result = new Dictionary<string, List<Decl>>(StringComparer.OrdinalIgnoreCase);
        foreach (var byFile in (await view.RazorDocumentsAsync(ct).ConfigureAwait(false)).GroupBy(d => d.RazorPath, StringComparer.OrdinalIgnoreCase))
        {
            INamedTypeSymbol? component = null;
            var members = new List<Decl>();
            foreach (var (document, _) in byFile)
            {
                var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
                var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                if (root is null || model is null) continue;
                foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>().Where(t => t.Parent is not TypeDeclarationSyntax))
                {
                    component ??= model.GetDeclaredSymbol(type, ct);
                    foreach (var member in type.Members)
                    {
                        if (RazorMap.Map(member.GetLocation()) is null) continue; // scaffolding
                        var symbol = model.GetDeclaredSymbol(member is BaseFieldDeclarationSyntax f ? f.Declaration.Variables[0] : member, ct);
                        if (symbol is null) continue;
                        var (_, start, end) = SolutionView.LineRange(member);
                        members.Add(new Decl(symbol, start, end, false, []));
                    }
                }
            }

            if (component is not null)
                members.Add(new Decl(component, 1, int.MaxValue, true, members.Select(m => (m.StartLine, m.EndLine)).ToList()));
            result[byFile.Key] = members;
        }

        return result;
    }

    private static async Task<List<ChangedSymbol>> ClassifyAsync(
        Dictionary<string, Accumulator> byId, Solution newSolution, Solution oldSolution, CancellationToken ct)
    {
        var added = new List<(string Id, Accumulator Acc)>();
        var removed = new List<(string Id, Accumulator Acc)>();
        var result = new List<ChangedSymbol>();

        foreach (var (id, acc) in byId)
        {
            if (acc.Added + acc.Removed == 0) continue;
            if (acc.New is not null && acc.Old is not null)
            {
                var sigChanged = Signature(acc.New) != Signature(acc.Old);
                result.Add(new ChangedSymbol(acc.New, false, new ImpactChange("modified", acc.Added, acc.Removed, sigChanged ? true : null)));
            }
            else if (acc.New is not null)
            {
                // Declared in this file only on the new side; it may still exist elsewhere (another partial part).
                if (await ExistsAsync(oldSolution, acc.New, ct).ConfigureAwait(false))
                    result.Add(new ChangedSymbol(acc.New, false, new ImpactChange("modified", acc.Added, acc.Removed)));
                else
                    added.Add((id, acc));
            }
            else if (acc.Old is not null)
            {
                if (await ExistsAsync(newSolution, acc.Old, ct).ConfigureAwait(false) is var stillThere && stillThere
                    && await FindAsync(newSolution, acc.Old, ct).ConfigureAwait(false) is { } current)
                    result.Add(new ChangedSymbol(current, false, new ImpactChange("modified", acc.Added, acc.Removed)));
                else
                    removed.Add((id, acc));
            }
        }

        // A member whose parameters changed has a new id: pair one removed + one added member with the
        // same container, name and kind and report it as a signature change of the new member.
        foreach (var (rid, racc) in removed.ToList())
        {
            var old = racc.Old!;
            var matches = added.Where(a => SameSlot(a.Acc.New!, old)).ToList();
            if (matches.Count != 1 || removed.Count(r => SameSlot(r.Acc.Old!, old)) != 1) continue;
            var (aid, aacc) = matches[0];
            added.Remove(matches[0]);
            removed.Remove((rid, racc));
            result.Add(new ChangedSymbol(aacc.New!, false, new ImpactChange("modified", aacc.Added + racc.Added, aacc.Removed + racc.Removed, true)));
        }

        result.AddRange(added.Select(a => new ChangedSymbol(a.Acc.New!, false, new ImpactChange("added", a.Acc.Added, a.Acc.Removed))));
        result.AddRange(removed.Select(r => new ChangedSymbol(r.Acc.Old!, true, new ImpactChange("removed", r.Acc.Added, r.Acc.Removed))));
        return result;
    }

    private static bool SameSlot(ISymbol a, ISymbol b)
        => a.Name == b.Name && a.Kind == b.Kind && a is not INamedTypeSymbol
           && SymbolText.Id(a.ContainingSymbol) == SymbolText.Id(b.ContainingSymbol);

    /// <summary>Declaration text without accessibility, for comparing shapes and showing in nodes.</summary>
    public static string Signature(ISymbol symbol)
    {
        var text = SymbolText.Declaration(symbol);
        foreach (var prefix in new[] { "public ", "private ", "protected ", "internal ", "file " })
        {
            while (text.StartsWith(prefix, StringComparison.Ordinal)) text = text[prefix.Length..];
        }

        return text;
    }

    private static async Task<bool> ExistsAsync(Solution solution, ISymbol symbol, CancellationToken ct)
        => await FindAsync(solution, symbol, ct).ConfigureAwait(false) is not null;

    private static async Task<ISymbol?> FindAsync(Solution solution, ISymbol symbol, CancellationToken ct)
    {
        var id = DocumentationCommentId.CreateDeclarationId(symbol.OriginalDefinition);
        if (id is null) return null;
        var assembly = symbol.ContainingAssembly?.Name;
        foreach (var project in solution.Projects)
        {
            if (project.AssemblyName != assembly) continue;
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            if (compilation is null) continue;
            var found = DocumentationCommentId.GetSymbolsForDeclarationId(id, compilation)
                .FirstOrDefault(s => s.Locations.Any(l => l.IsInSource) && SymbolEqualityComparer.Default.Equals(s.ContainingAssembly, compilation.Assembly));
            if (found is not null) return found;
        }

        return null;
    }

    private static Accumulator Get(Dictionary<string, Accumulator> map, ISymbol symbol)
    {
        var id = SymbolText.Id(symbol);
        if (!map.TryGetValue(id, out var acc))
        {
            acc = new Accumulator();
            map[id] = acc;
        }

        return acc;
    }

    private static int Count(Decl decl, HashSet<int> lines)
    {
        var count = 0;
        foreach (var line in lines)
        {
            if (line < decl.StartLine || line > decl.EndLine) continue;
            if (decl.IsType && decl.ChildRanges.Any(r => line >= r.Start && line <= r.End)) continue;
            count++;
        }

        return count;
    }

    /// <summary>Without old text, credit a hunk's removed lines to the new-side declaration around where they were removed.</summary>
    private static int CountDeletionsNear(Decl decl, IReadOnlyList<DiffHunk> hunks)
    {
        var count = 0;
        foreach (var h in hunks.Where(h => h.OldLines > 0))
        {
            var at = Math.Max(1, h.NewLines == 0 ? h.NewStart : h.NewStart);
            if (at < decl.StartLine || at > decl.EndLine) continue;
            if (decl.IsType && decl.ChildRanges.Any(r => at >= r.Start && at <= r.End)) continue;
            count += h.OldLines;
        }

        return count;
    }

    private static async Task<HashSet<int>> NonBlankAsync(TextDocument? document, HashSet<int> lines, CancellationToken ct)
    {
        if (document is null) return lines;
        var text = await document.GetTextAsync(ct).ConfigureAwait(false);
        lines.RemoveWhere(line => line < 1 || line > text.Lines.Count || string.IsNullOrWhiteSpace(text.Lines[line - 1].ToString()));
        return lines;
    }

    private static HashSet<int> ExpandRanges(IEnumerable<(int Start, int Count)> ranges)
    {
        var set = new HashSet<int>();
        foreach (var (start, count) in ranges)
        {
            for (var i = 0; i < count; i++) set.Add(start + i);
        }

        return set;
    }

    /// <summary>Every type and member declared in a document, with 1-based line ranges (leading doc comments included).</summary>
    private static async Task<List<Decl>> DeclarationsAsync(Document document, CancellationToken ct)
    {
        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
        var result = new List<Decl>();
        if (root is null || model is null) return result;
        var text = await document.GetTextAsync(ct).ConfigureAwait(false);

        int Line(int position) => text.Lines.GetLineFromPosition(position).LineNumber + 1;

        (int Start, int End) Range(SyntaxNode node)
        {
            var start = node.SpanStart;
            foreach (var trivia in node.GetLeadingTrivia())
            {
                if (trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
                {
                    start = Math.Min(start, trivia.SpanStart);
                    break;
                }
            }

            return (Line(start), Line(Math.Max(node.Span.End - 1, node.SpanStart)));
        }

        foreach (var node in root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax))
        {
            switch (node)
            {
                case BaseTypeDeclarationSyntax type:
                    {
                        if (model.GetDeclaredSymbol(type, ct) is not { } symbol) break;
                        var (s, e) = Range(type);
                        var children = type is TypeDeclarationSyntax t
                            ? t.Members.Select(Range).ToList()
                            : ((EnumDeclarationSyntax)type).Members.Select(Range).ToList();
                        result.Add(new Decl(symbol, s, e, true, children));
                        if (type is EnumDeclarationSyntax en)
                        {
                            foreach (var member in en.Members)
                            {
                                if (model.GetDeclaredSymbol(member, ct) is { } m)
                                {
                                    var (ms, me) = Range(member);
                                    result.Add(new Decl(m, ms, me, false, []));
                                }
                            }
                        }

                        break;
                    }

                case DelegateDeclarationSyntax del when model.GetDeclaredSymbol(del, ct) is { } d:
                    {
                        var (s, e) = Range(del);
                        result.Add(new Decl(d, s, e, false, []));
                        break;
                    }

                case BaseFieldDeclarationSyntax field:
                    {
                        var (s, e) = Range(field);
                        foreach (var variable in field.Declaration.Variables)
                        {
                            if (model.GetDeclaredSymbol(variable, ct) is { } f) result.Add(new Decl(f, s, e, false, []));
                        }

                        break;
                    }

                case MemberDeclarationSyntax member when member is not BaseNamespaceDeclarationSyntax and not GlobalStatementSyntax
                                                         && model.GetDeclaredSymbol(member, ct) is { } symbol:
                    {
                        var (s, e) = Range(member);
                        result.Add(new Decl(symbol, s, e, false, []));
                        break;
                    }

                case GlobalStatementSyntax global when model.GetEnclosingSymbol(global.Statement.SpanStart, ct) is IMethodSymbol main:
                    {
                        var (s, e) = Range(global);
                        result.Add(new Decl(main, s, e, false, []));
                        break;
                    }
            }
        }

        // Primary constructors live on the type declaration line(s) of their parameter list.
        foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>().Where(t => t.ParameterList is not null))
        {
            if (model.GetDeclaredSymbol(type, ct) is not INamedTypeSymbol named) continue;
            var ctor = named.InstanceConstructors.FirstOrDefault(c => !c.IsImplicitlyDeclared
                && c.Parameters.Length == type.ParameterList!.Parameters.Count &&
                c.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == type.SyntaxTree && r.Span.Contains(type.ParameterList!.Span)));
            if (ctor is null) continue;
            var (s, e) = (Line(type.ParameterList!.SpanStart), Line(type.ParameterList.Span.End - 1));
            result.Add(new Decl(ctor, s, e, false, []));
            var typeDecl = result.FindIndex(d => d.IsType && SymbolEqualityComparer.Default.Equals(d.Symbol, named) && d.StartLine <= s && d.EndLine >= e);
            if (typeDecl >= 0)
                result[typeDecl] = result[typeDecl] with { ChildRanges = [.. result[typeDecl].ChildRanges, (s, e)] };
        }

        return result;
    }

    private static DocumentId? FindDocument(Solution solution, Project project, string fullPath)
    {
        var ids = solution.GetDocumentIdsWithFilePath(fullPath);
        return ids.FirstOrDefault(id => id.ProjectId == project.Id) ?? ids.FirstOrDefault();
    }

    /// <summary>The loaded project whose folder most deeply contains the file.</summary>
    private static Project? ProjectFor(SolutionView view, string fullPath)
    {
        var docs = view.Solution.GetDocumentIdsWithFilePath(fullPath);
        foreach (var project in view.PrimaryProjects)
        {
            if (docs.Any(d => d.ProjectId == project.Id)) return project;
        }

        if (docs.Length > 0) return view.Solution.GetProject(docs[0].ProjectId);

        Project? best = null;
        var bestLength = -1;
        foreach (var project in view.PrimaryProjects)
        {
            var dir = Path.GetDirectoryName(project.FilePath);
            if (dir is null) continue;
            var prefix = dir.EndsWith(Path.DirectorySeparatorChar) ? dir : dir + Path.DirectorySeparatorChar;
            if (fullPath.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                && dir.Length > bestLength)
            {
                best = project;
                bestLength = dir.Length;
            }
        }

        return best;
    }

    private static bool IsBuildOutput(string path)
        => path.Split('/').Any(segment => segment is "bin" or "obj");

    private static string Full(string gitRoot, string relative)
        => Path.GetFullPath(Path.Combine(gitRoot, relative.Replace('/', Path.DirectorySeparatorChar)));

    private static string RelativeToSolution(SolutionView view, string gitRoot, string path) => view.RelativePath(Full(gitRoot, path));

    private static async Task<string?> ReadFileAsync(string path, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.Exists(path) ? await File.ReadAllTextAsync(path, ct).ConfigureAwait(false) : null;
            }
            catch (IOException) when (attempt < 3)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
    }
}
