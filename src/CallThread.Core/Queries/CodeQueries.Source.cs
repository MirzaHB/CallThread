using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using CallThread.Core.Formatting;
using CallThread.Core.Symbols;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>The source text of one symbol's declaration(s) only, dedented, with a path:line header.</summary>
    public Task<string> GetSourceAsync(string symbol, int maxLines = 150, CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var (target, problem) = await ResolveOneAsync(view, symbol, ct).ConfigureAwait(false);
        if (target is null) return problem!;

        maxLines = Math.Clamp(maxLines, 5, 2000);
        var references = target.DeclaringSyntaxReferences;
        if (references.Length == 0)
            return $"{SymbolText.Id(target)} has no source in the solution ({view.Format(target)}). Use describe_symbol for its signature.";

        // Budget scales with maxLines so asking for more lines is honoured.
        var o = new Output(Math.Max(Budget, maxLines * 120));
        var remaining = maxLines;
        foreach (var reference in references.OrderBy(r => r.SyntaxTree.FilePath, StringComparer.Ordinal).ThenBy(r => r.Span.Start))
        {
            var node = await reference.GetSyntaxAsync(ct).ConfigureAwait(false);
            if (node is VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax field })
                node = field;

            var span = node.GetLocation().GetLineSpan();
            var start = span.StartLinePosition.Line + 1;
            var end = span.EndLinePosition.Line + 1;
            o.Line($"// {view.RelativePath(span.Path)}:{start}-{end}");

            var text = await reference.SyntaxTree.GetTextAsync(ct).ConfigureAwait(false);
            var lines = Enumerable.Range(span.StartLinePosition.Line, end - start + 1)
                .Select(i => text.Lines[i].ToString())
                .ToList();
            lines = Dedent(lines);

            if (remaining <= 0)
            {
                o.Line($"… {lines.Count} more lines not shown (maxLines={maxLines}).");
                continue;
            }

            foreach (var line in lines.Take(remaining)) o.Line(line);
            if (lines.Count > remaining)
                o.Line($"… {lines.Count - remaining} more lines not shown (maxLines={maxLines}; raise it, or get_source on a single member).");
            remaining -= lines.Count;
        }

        return o.Render("Raise maxLines or request a single member.");
    });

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
