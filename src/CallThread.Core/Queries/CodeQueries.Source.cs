using CallThread.Core.Formatting;
using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>
    /// The source text of one or more symbols' declarations only, dedented, with a path:line header.
    /// <paramref name="symbol"/> may list several names separated by commas, semicolons or newlines
    /// (commas inside <c>&lt;&gt;</c> or <c>()</c> belong to the name). <paramref name="maxLines"/> is the
    /// total across all of them. With <paramref name="context"/>, a member is preceded by its containing
    /// type's fields, properties and constructors.
    /// </summary>
    public Task<string> GetSourceAsync(string symbol, int maxLines = 150, bool context = false, CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        maxLines = Math.Clamp(maxLines, 5, 2000);
        var names = SplitSymbolList(symbol);
        if (names.Count == 0) return "Pass a symbol name (OrderService.PlaceAsync) or several separated by commas.";

        var batch = names.Count > 1;
        var o = new Output(Math.Max(Budget, maxLines * 120));
        var remaining = maxLines;
        var contextShown = new HashSet<string>(StringComparer.Ordinal);
        var printedTargets = new HashSet<string>(StringComparer.Ordinal);

        foreach (var name in names)
        {
            var resolution = await SymbolResolver.ResolveAsync(view, name, ct).ConfigureAwait(false);
            IReadOnlyList<ISymbol> targets;
            if (resolution.IsUnique)
            {
                targets = [resolution.Matches[0]];
            }
            else if (resolution.Matches.Count is > 1 and <= AnswerTogether)
            {
                // A name declared once per service (eShop's per-service event handlers): show each instead of asking.
                o.Line($"// '{name}' matches {resolution.Matches.Count} symbols; showing each.");
                targets = resolution.Matches;
            }
            else
            {
                if (!batch) return Describe(view, name, resolution).Problem!;
                o.Line(OneLineProblem(name, resolution));
                continue;
            }

            foreach (var target in targets)
            {
                if (!printedTargets.Add(SymbolText.Id(target))) continue;

                if (target.DeclaringSyntaxReferences.Length == 0)
                {
                    var note = $"{SymbolText.Id(target)} has no source in the solution ({view.Format(target)}).";
                    if (!batch && targets.Count == 1) return note;
                    o.Line("// " + note);
                    continue;
                }

                if (context && target is not INamedTypeSymbol && target.ContainingType is { } owner
                    && contextShown.Add(SymbolText.Id(owner)))
                {
                    remaining = await WriteTypeContextAsync(view, o, owner, remaining, maxLines, ct).ConfigureAwait(false);
                }

                remaining = await WriteSourceAsync(view, o, target, remaining, maxLines, ct).ConfigureAwait(false);
            }
        }

        return o.Render("Raise maxLines or request a single member.");
    });

    /// <summary>Writes every declaration of <paramref name="target"/>; returns the lines left in the budget.</summary>
    private static async Task<int> WriteSourceAsync(SolutionView view, Output o, ISymbol target, int remaining, int maxLines, CancellationToken ct)
    {
        var shownRazor = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in target.DeclaringSyntaxReferences.OrderBy(r => r.SyntaxTree.FilePath, StringComparer.Ordinal).ThenBy(r => r.Span.Start))
        {
            var node = await reference.GetSyntaxAsync(ct).ConfigureAwait(false);
            if (node is VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax field })
                node = field;

            // A component's class is scaffolding: show the .razor file itself.
            if (node is BaseTypeDeclarationSyntax && RazorMap.SourcePath(node.SyntaxTree) is { } razorPath
                && await view.RazorTextAsync(razorPath, ct).ConfigureAwait(false) is { } razorText)
            {
                if (!shownRazor.Add(razorPath)) continue; // one component, several generated files
                o.Line($"// {view.RelativePath(razorPath)}:1-{razorText.Lines.Count}");
                remaining = WriteLines(o, razorText.Lines.Select(l => l.ToString().TrimEnd()).ToList(), remaining, maxLines);
                continue;
            }

            var (header, lines) = await SourceLinesAsync(view, node, ct).ConfigureAwait(false);
            o.Line(header);
            remaining = WriteLines(o, lines, remaining, maxLines);
        }

        return remaining;
    }

    /// <summary>
    /// The containing type's state and setup: its declaration line(s), fields, properties and
    /// constructors (no other method bodies). Returns the lines left in the budget.
    /// </summary>
    private static async Task<int> WriteTypeContextAsync(SolutionView view, Output o, INamedTypeSymbol type, int remaining, int maxLines, CancellationToken ct)
    {
        foreach (var reference in type.DeclaringSyntaxReferences.OrderBy(r => r.SyntaxTree.FilePath, StringComparer.Ordinal).ThenBy(r => r.Span.Start))
        {
            if (await reference.GetSyntaxAsync(ct).ConfigureAwait(false) is not TypeDeclarationSyntax declaration) continue;
            var members = declaration.Members
                .Where(m => m is BaseFieldDeclarationSyntax or PropertyDeclarationSyntax or ConstructorDeclarationSyntax)
                .ToList();

            var text = await reference.SyntaxTree.GetTextAsync(ct).ConfigureAwait(false);
            var span = declaration.GetLocation().GetLineSpan();

            // Declaration line(s): from the type's start (attributes included) to the opening brace.
            var headStart = span.StartLinePosition.Line;
            var headEnd = declaration.OpenBraceToken.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.None)
                ? span.EndLinePosition.Line
                : declaration.OpenBraceToken.GetLocation().GetLineSpan().StartLinePosition.Line;
            var lines = Enumerable.Range(headStart, headEnd - headStart + 1).Select(i => text.Lines[i].ToString()).ToList();

            foreach (var member in members)
            {
                var ms = member.GetLocation().GetLineSpan();
                lines.AddRange(Enumerable.Range(ms.StartLinePosition.Line, ms.EndLinePosition.Line - ms.StartLinePosition.Line + 1)
                    .Select(i => text.Lines[i].ToString()));
            }

            if (members.Count == 0 && declaration.ParameterList is null) continue;
            o.Line($"// context: {type.Name} {view.RelativePath(span.Path)}:{headStart + 1} (fields, properties, constructors)");
            remaining = WriteLines(o, Dedent(lines), remaining, maxLines);
        }

        return remaining;
    }

    private static async Task<(string Header, List<string> Lines)> SourceLinesAsync(SolutionView view, SyntaxNode node, CancellationToken ct)
    {
        var span = node.GetLocation().GetLineSpan();
        var start = span.StartLinePosition.Line + 1;
        var end = span.EndLinePosition.Line + 1;
        var text = await node.SyntaxTree.GetTextAsync(ct).ConfigureAwait(false);
        var lines = Enumerable.Range(span.StartLinePosition.Line, end - start + 1)
            .Select(i => text.Lines[i].ToString())
            .ToList();
        var (path, first, last) = SolutionView.LineRange(node);
        return ($"// {view.RelativePath(path)}:{first}-{last}", Dedent(lines));
    }

    private static int WriteLines(Output o, List<string> lines, int remaining, int maxLines)
    {
        if (remaining <= 0)
        {
            o.Line($"… {lines.Count} more lines not shown (maxLines={maxLines}).");
            return remaining;
        }

        foreach (var line in lines.Take(remaining)) o.Line(line);
        if (lines.Count > remaining)
            o.Line($"… {lines.Count - remaining} more lines not shown (maxLines={maxLines}; raise it, or get_source on a single member).");
        return remaining - lines.Count;
    }

    /// <summary>A batch entry that didn't resolve to one symbol, as one line, so the rest of the batch still prints.</summary>
    private static string OneLineProblem(string input, SymbolResolution resolution)
    {
        if (resolution.Matches.Count > 1)
        {
            var ids = string.Join(", ", resolution.Matches.Take(4).Select(SymbolText.Id));
            var more = resolution.Matches.Count > 4 ? ", …" : "";
            return $"// '{input}': {resolution.Matches.Count} matches ({ids}{more}); pass one id.";
        }

        var similar = resolution.Suggestions.Count > 0
            ? $" Similar: {string.Join(", ", resolution.Suggestions.Take(3).Select(SymbolText.Id))}."
            : "";
        return $"// '{input}': no such symbol.{similar}";
    }

    /// <summary>Splits "A.B, C.D(int, string); E" at top-level commas, semicolons and newlines.</summary>
    internal static List<string> SplitSymbolList(string input)
    {
        var result = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i <= input.Length; i++)
        {
            var c = i < input.Length ? input[i] : '\n';
            switch (c)
            {
                case '<' or '(' or '[' or '{':
                    depth++;
                    continue;
                case '>' or ')' or ']' or '}':
                    depth = Math.Max(0, depth - 1);
                    continue;
                case ',' or ';' or '\n' or '\r' when depth == 0 || i == input.Length:
                    var part = input[start..i].Trim();
                    if (part.Length > 0 && !result.Contains(part, StringComparer.Ordinal)) result.Add(part);
                    start = i + 1;
                    continue;
            }
        }

        return result;
    }

    private static List<string> Dedent(List<string> lines)
    {
        var indent = lines
            .Where(l => l.Trim().Length > 0)
            .Select(l => l.Length - l.TrimStart().Length)
            .DefaultIfEmpty(0)
            .Min();
        return lines.Select(l => l.Length >= indent ? l[indent..].TrimEnd() : l.TrimEnd()).ToList();
    }
}
