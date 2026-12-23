using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.FindSymbols;
using CallThread.Core.Formatting;
using CallThread.Core.Symbols;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>How many locations each find_references text section lists before summarising.</summary>
    private const int TextMentionLines = 8;

    /// <summary>
    /// find_references with <c>newName</c> (a planned rename): what the compiler can't see. Mentions of the
    /// name in string literals (reflection, routes, config keys) and comments, the members that must be
    /// renamed with it (implementations, overrides), and members already called <paramref name="newName"/>
    /// in the types involved.
    /// </summary>
    private static async Task<List<string>> RenameCheckLinesAsync(
        SolutionView view, ISymbol target, string newName, HashSet<(string Path, int Start)> referenced, bool includeTests, CancellationToken ct)
    {
        var lines = new List<string> { $"Rename {target.Name} → {newName}:" };
        var name = target is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor ? ctor.ContainingType.Name : target.Name;
        var word = new Regex($@"\b{Regex.Escape(name)}\b", RegexOptions.CultureInvariant);

        // Members renamed together with the target: interface implementations, overrides, the member it implements.
        var together = new List<ISymbol>();
        if (target.ContainingType?.TypeKind == TypeKind.Interface || target.IsVirtual || target.IsAbstract || target.IsOverride)
        {
            together.AddRange(await SymbolFinder.FindImplementationsAsync(target, view.Solution, cancellationToken: ct).ConfigureAwait(false));
            together.AddRange(await SymbolFinder.FindOverridesAsync(target, view.Solution, cancellationToken: ct).ConfigureAwait(false));
        }

        together = SymbolResolver.Dedupe(together.Where(s => s.Locations.Any(l => l.IsInSource)));
        if (together.Count > 0)
            lines.Add($"  rename with it: {string.Join(", ", together.Select(s => $"{SymbolText.MemberName(s)} ({view.Format(s)})"))}");

        // Name clashes: members already named newName in the types that would get it.
        var types = new List<INamedTypeSymbol>();
        if (target.ContainingType is { } owner) types.Add(owner);
        types.AddRange(together.Select(s => s.ContainingType).OfType<INamedTypeSymbol>());
        var clashes = new List<string>();
        foreach (var type in types.Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default))
        {
            for (var t = type; t is not null && t.Locations.Any(l => l.IsInSource); t = t.BaseType)
            {
                foreach (var existing in t.GetMembers(newName).Where(m => !m.IsImplicitlyDeclared))
                    clashes.Add($"{SymbolText.MemberName(existing)} ({view.Format(existing)})");
            }

            foreach (var i in type.AllInterfaces.Where(i => i.Locations.Any(l => l.IsInSource)))
            {
                foreach (var existing in i.GetMembers(newName))
                    clashes.Add($"{SymbolText.MemberName(existing)} ({view.Format(existing)})");
            }
        }

        clashes = clashes.Distinct(StringComparer.Ordinal).ToList();
        lines.Add(clashes.Count == 0
            ? $"  no existing member named {newName} in {string.Join(", ", types.Select(t => t.Name).Distinct(StringComparer.Ordinal))}"
            : $"  ⚠ already named {newName}: {string.Join(", ", clashes)} (overload or clash; check signatures)");

        // Text the compiler doesn't bind: strings and comments.
        var strings = new List<string>();
        var comments = new List<string>();
        foreach (var project in view.PrimaryProjects)
        {
            if (!includeTests && view.IsTestProject(project)) continue;
            foreach (var document in project.Documents)
            {
                if (document.FilePath is null || SolutionView.IsGenerated(Location.Create(document.FilePath, default, default))) continue;
                var text = await document.GetTextAsync(ct).ConfigureAwait(false);
                var content = text.ToString();
                if (!content.Contains(name, StringComparison.Ordinal)) continue;
                var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
                if (root is null) continue;
                var path = view.RelativePath(document.FilePath);
                foreach (Match m in word.Matches(content))
                {
                    if (referenced.Contains((path, m.Index))) continue;
                    var kind = MentionKind(root, m.Index);
                    if (kind is null) continue;
                    var at = $"{path}:{text.Lines.GetLineFromPosition(m.Index).LineNumber + 1}";
                    (kind == "string" ? strings : comments).Add(at);
                }
            }
        }

        lines.Add(MentionLine("in string literals (reflection, routes, keys: not renamed by the IDE)", strings));
        lines.Add(MentionLine("in comments", comments));
        return lines;
    }

    private static string MentionLine(string what, List<string> places)
    {
        places = places.Distinct(StringComparer.Ordinal).ToList();
        if (places.Count == 0) return $"  no mentions {what}";
        var more = places.Count > TextMentionLines ? $", … (+{places.Count - TextMentionLines})" : "";
        return $"  {places.Count} mention{(places.Count == 1 ? "" : "s")} {what}: {string.Join(", ", places.Take(TextMentionLines))}{more}";
    }

    /// <summary>"string" or "comment" when the text at <paramref name="position"/> is inside one, else null (code).</summary>
    private static string? MentionKind(SyntaxNode root, int position)
    {
        var trivia = root.FindTrivia(position, findInsideTrivia: true);
        if (trivia.Span.Contains(position) && (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)))
            return "comment";

        var token = root.FindToken(position, findInsideTrivia: true);
        if (!token.Span.Contains(position)) return null;
        if (token.Parent?.AncestorsAndSelf().Any(a => a.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || a.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia)) == true)
            return "comment";
        return token.Kind() switch
        {
            SyntaxKind.StringLiteralToken or SyntaxKind.InterpolatedStringTextToken or SyntaxKind.SingleLineRawStringLiteralToken
                or SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.Utf8StringLiteralToken
                or SyntaxKind.Utf8SingleLineRawStringLiteralToken or SyntaxKind.Utf8MultiLineRawStringLiteralToken => "string",
            _ => null,
        };
    }

    /// <summary>
    /// Projects skipped for this platform (MAUI without its workload, WPF off Windows) aren't analysed, so
    /// their references are unknown. Says whether their files mention the symbol by name at all: a file
    /// counts when it names both the containing type and the member (or the type, for a type).
    /// </summary>
    private async Task<string?> SkippedProjectMentionsAsync(SolutionView view, ISymbol target, CancellationToken ct)
    {
        var skipped = ProjectHealth.Check(view, host.LoadMessages).Where(p => p.IsSkip).Select(p => p.Project).ToList();
        if (skipped.Count == 0) return null;

        var member = target is INamedTypeSymbol ? null : target.Name;
        var typeName = target as INamedTypeSymbol ?? target.ContainingType;
        if (typeName is null) return null;
        var typeWord = new Regex($@"\b{Regex.Escape(typeName.Name)}\b", RegexOptions.CultureInvariant);
        var memberWord = member is null ? null : new Regex($@"\b{Regex.Escape(member)}\b", RegexOptions.CultureInvariant);

        var hits = new List<string>();
        foreach (var name in skipped)
        {
            if (view.FindProject(name)?.FilePath is not { } projectFile || Path.GetDirectoryName(projectFile) is not { } dir || !Directory.Exists(dir))
                continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                    continue;
                var content = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
                if (!typeWord.IsMatch(content)) continue;
                var probe = memberWord ?? typeWord;
                var first = probe.Match(content);
                if (!first.Success) continue;
                var line = content.AsSpan(0, first.Index).Count('\n') + 1;
                hits.Add($"{view.RelativePath(file)}:{line.ToString(CultureInfo.InvariantCulture)}");
            }
        }

        var what = member is null ? typeName.Name : $"{typeName.Name} and {member}";
        var projects = string.Join(", ", skipped);
        if (hits.Count == 0) return $"Skipped projects ({projects}): no file mentions {what}, so they are unlikely to use it.";
        var more = hits.Count > TextMentionLines ? $", … (+{hits.Count - TextMentionLines})" : "";
        return $"Skipped projects ({projects}) are not analysed; {Output.Plural(hits.Count, "file")} mention {what} by name: {string.Join(", ", hits.Take(TextMentionLines))}{more}";
    }
}
