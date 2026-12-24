using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;

namespace CallThread.Core.Symbols;

/// <summary>Outcome of turning user text into symbols.</summary>
public sealed record SymbolResolution(IReadOnlyList<ISymbol> Matches, IReadOnlyList<ISymbol> Suggestions)
{
    public bool IsUnique => Matches.Count == 1;
}

/// <summary>
/// Turns what a caller typed into symbols. Accepts documentation IDs
/// (<c>M:Shop.OrderService.Place(Shop.OrderRequest)</c>), qualified names
/// (<c>OrderService.Place</c>, <c>Shop.Orders.Order</c>), simple names, the locations results print
/// (<c>src/Shop/OrderService.cs:42</c>: the member declared there or enclosing that line), and names
/// qualified with a project (<c>Catalog.API: OrderHandler.Handle</c>, <c>Catalog.API OrderHandler.Handle</c>,
/// <c>Catalog.API.OrderHandler.Handle</c>) for types declared once per service.
/// </summary>
public static partial class SymbolResolver
{
    [GeneratedRegex(@"^[TMPFEN]:\S")]
    private static partial Regex DocIdPrefix();

    [GeneratedRegex(@"^(?<path>[^\s:][^:]*?\.(?:cs|razor|cshtml)):(?<line>\d+)(?:[-:]\d+)?$", RegexOptions.IgnoreCase)]
    private static partial Regex PathLine();

    [GeneratedRegex(@"^(?<project>[A-Za-z_][\w.\-]*)(?::\s*|\s+)(?<rest>\S.*)$")]
    private static partial Regex ProjectPrefix();

    public static async Task<SymbolResolution> ResolveAsync(SolutionView view, string input, CancellationToken ct)
    {
        input = input.Trim();
        if (input.Length == 0) return new([], []);

        // "src/Orders/OrderService.cs:42", the location format every result prints.
        if (PathLine().Match(input) is { Success: true } location)
        {
            var atLine = await ResolveLocationAsync(view, location.Groups["path"].Value, int.Parse(location.Groups["line"].Value, System.Globalization.CultureInfo.InvariantCulture), ct)
                .ConfigureAwait(false);
            return atLine is null ? new([], []) : new([atLine], []);
        }

        // "Catalog.API: OrderHandler.Handle" or "Catalog.API OrderHandler.Handle": only that project's symbols.
        if (!DocIdPrefix().IsMatch(input) && ProjectPrefix().Match(input) is { Success: true } prefixed
            && view.FindProject(prefixed.Groups["project"].Value) is { } scope)
        {
            var inner = await ResolveAsync(view, prefixed.Groups["rest"].Value, ct).ConfigureAwait(false);
            return InProject(view, inner, scope);
        }

        if (DocIdPrefix().IsMatch(input))
        {
            var byId = await ResolveDocumentationIdAsync(view, input, ct).ConfigureAwait(false);
            if (byId is not null) return new([byId], []);
            // Fall through: maybe the signature changed; try the name part.
            input = StripDocIdToName(input);
        }

        var (qualifier, name, paramHint) = Split(input);

        var exact = await FindByNameAsync(view, name, qualifier, ignoreCase: false, ct).ConfigureAwait(false);
        if (exact.Count == 0)
            exact = await FindByNameAsync(view, name, qualifier, ignoreCase: true, ct).ConfigureAwait(false);

        if (exact.Count > 1 && paramHint is not null)
        {
            var filtered = exact.Where(s => MatchesParameters(s, paramHint)).ToList();
            if (filtered.Count > 0) exact = filtered;
        }

        if (exact.Count > 1)
            exact = PreferGenericDefinition(PreferSourceAndTypes(exact));

        if (exact.Count > 0)
            return new(Order(exact), []);

        if (qualifier.Length > 0)
        {
            // "Catalog.API.OrderHandler.Handle": the leading segments name a project, not a namespace.
            for (var k = qualifier.Length - 1; k >= 1; k--)
            {
                if (view.FindProject(string.Join('.', qualifier[..k])) is not { } project) continue;
                var rest = string.Join('.', qualifier[k..]) + "." + name + (paramHint is null ? "" : $"({paramHint})");
                var scoped = InProject(view, await ResolveAsync(view, rest, ct).ConfigureAwait(false), project);
                if (scoped.Matches.Count > 0) return scoped;
            }

            // "Catalog.OrderHandler.Handle" where the namespace is eShop.Catalog.API.EventHandling: the type must
            // match exactly; the other segments only need to appear, in order, in its namespace.
            var loose = await FindByNameAsync(view, name, [], ignoreCase: false, ct).ConfigureAwait(false);
            loose = loose.Where(s => LooseQualifierMatches(s, qualifier)).ToList();
            if (loose.Count > 0) return new(Order(loose), []);
        }

        var fuzzy = await SymbolFinder.FindSourceDeclarationsWithPatternAsync(view.Solution, name, SymbolFilter.TypeAndMember, ct)
            .ConfigureAwait(false);
        var razorNames = await view.RazorDeclarationsAsync(n => n.Contains(name, StringComparison.OrdinalIgnoreCase), SymbolFilter.TypeAndMember, ct)
            .ConfigureAwait(false);
        var suggestions = Dedupe(fuzzy.Concat(razorNames));
        if (suggestions.Count == 0)
        {
            // Typos: "OrderServce" → names within a small edit distance.
            var maxDistance = Math.Max(1, name.Length / 4);
            var close = await SymbolFinder.FindSourceDeclarationsAsync(
                view.Solution, n => EditDistance(n, name) <= maxDistance, SymbolFilter.TypeAndMember, ct).ConfigureAwait(false);
            suggestions = Dedupe(close);
        }

        return new([], Order(suggestions).Take(8).ToList());
    }

    /// <summary>The matches declared in <paramref name="project"/> (suggestions are kept for a "similar" hint).</summary>
    private static SymbolResolution InProject(SolutionView view, SymbolResolution resolution, Project project)
    {
        var name = SolutionView.DisplayName(project);
        bool In(ISymbol s) => s.Locations.Any(l => l.IsInSource && view.ProjectOf(l) is { } p
            && string.Equals(SolutionView.DisplayName(p), name, StringComparison.OrdinalIgnoreCase));
        return new(resolution.Matches.Where(In).ToList(), resolution.Suggestions.Where(In).ToList());
    }

    /// <summary>
    /// The containing type's name equals the last qualifier segment, and the other segments appear in
    /// order among the namespace segments (case-insensitive).
    /// </summary>
    private static bool LooseQualifierMatches(ISymbol symbol, string[] qualifier)
    {
        if (symbol.ContainingType is not { } type) return false;
        if (!string.Equals(type.Name, StripGenerics(qualifier[^1]), StringComparison.Ordinal)) return false;
        var namespaces = (type.ContainingNamespace?.ToDisplayString() ?? "").Split('.');
        var i = 0;
        foreach (var segment in qualifier[..^1])
        {
            while (i < namespaces.Length && !string.Equals(namespaces[i], segment, StringComparison.OrdinalIgnoreCase)) i++;
            if (i == namespaces.Length) return false;
            i++;
        }

        return true;
    }

    /// <summary>
    /// The member declared on (or enclosing) a 1-based line of a source file, given as printed in results
    /// (relative to the solution folder) or as an absolute path.
    /// </summary>
    public static async Task<ISymbol?> ResolveLocationAsync(SolutionView view, string path, int line, CancellationToken ct)
    {
        var wanted = path.Replace('\\', '/').TrimStart('.', '/');
        if (RazorMap.IsRazorFile(path)) return await ResolveRazorLocationAsync(view, wanted, line, ct).ConfigureAwait(false);
        var document = view.PrimaryProjects.SelectMany(p => p.Documents)
            .FirstOrDefault(d => d.FilePath is { } f && (string.Equals(view.RelativePath(f), wanted, StringComparison.OrdinalIgnoreCase)
                || f.Replace('\\', '/').EndsWith("/" + wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(f, path, StringComparison.OrdinalIgnoreCase)));
        if (document is null) return null;

        var text = await document.GetTextAsync(ct).ConfigureAwait(false);
        if (line < 1 || line > text.Lines.Count) return null;
        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
        if (root is null || model is null) return null;

        var textLine = text.Lines[line - 1];
        var position = textLine.Start;
        while (position < textLine.End && char.IsWhiteSpace(text[position])) position++;
        var token = root.FindToken(position);

        foreach (var node in token.Parent?.AncestorsAndSelf() ?? [])
        {
            var declared = node switch
            {
                BaseFieldDeclarationSyntax field => field.Declaration.Variables.Count > 0 ? model.GetDeclaredSymbol(field.Declaration.Variables[0], ct) : null,
                VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax } variable => model.GetDeclaredSymbol(variable, ct),
                BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or BaseTypeDeclarationSyntax
                    or DelegateDeclarationSyntax or EnumMemberDeclarationSyntax => model.GetDeclaredSymbol(node, ct),
                _ => null,
            };
            if (declared is not null) return declared;
        }

        return null;
    }

    /// <summary>The member written on (or around) a line of a .razor/.cshtml file; its component for markup lines.</summary>
    private static async Task<ISymbol?> ResolveRazorLocationAsync(SolutionView view, string wanted, int line, CancellationToken ct)
    {
        foreach (var (document, razorPath) in await view.RazorDocumentsAsync(ct).ConfigureAwait(false))
        {
            if (!("/" + view.RelativePath(razorPath)).EndsWith("/" + wanted, StringComparison.OrdinalIgnoreCase)
                && !razorPath.Replace('\\', '/').EndsWith("/" + wanted, StringComparison.OrdinalIgnoreCase))
                continue;
            var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
            var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
            if (root is null || model is null) return null;

            ISymbol? component = null;
            foreach (var node in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
            {
                if (node is BaseNamespaceDeclarationSyntax || RazorMap.Map(DeclarationLocation(node)) is null) continue;
                if (node is BaseTypeDeclarationSyntax && component is null)
                {
                    component = model.GetDeclaredSymbol(node, ct);
                    continue;
                }

                var (_, start, end) = SolutionView.LineRange(node);
                if (line < start || line > end) continue;
                return node is BaseFieldDeclarationSyntax field
                    ? model.GetDeclaredSymbol(field.Declaration.Variables[0], ct)
                    : model.GetDeclaredSymbol(node, ct);
            }

            return component;
        }

        return null;

        static Location DeclarationLocation(MemberDeclarationSyntax node)
            => node is BaseTypeDeclarationSyntax type ? type.Identifier.GetLocation() : node.GetLocation();
    }

    /// <summary>Exact documentation ID lookup across all compilations; prefers the definition in source.</summary>
    public static async Task<ISymbol?> ResolveDocumentationIdAsync(SolutionView view, string id, CancellationToken ct)
    {
        ISymbol? metadataHit = null;
        foreach (var project in view.PrimaryProjects)
        {
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            if (compilation is null) continue;
            foreach (var symbol in DocumentationCommentId.GetSymbolsForDeclarationId(id, compilation))
            {
                if (symbol.Locations.Any(l => l.IsInSource)) return symbol;
                metadataHit ??= symbol;
            }
        }

        return metadataHit;
    }

    private static async Task<List<ISymbol>> FindByNameAsync(
        SolutionView view, string name, string[] qualifier, bool ignoreCase, CancellationToken ct)
    {
        var found = await SymbolFinder.FindSourceDeclarationsAsync(view.Solution, name, ignoreCase, SymbolFilter.TypeAndMember, ct)
            .ConfigureAwait(false);
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var matches = Dedupe(found.Where(s => QualifierMatches(s, qualifier, comparison)));
        if (matches.Count > 0) return matches;

        var razor = await view.RazorDeclarationsAsync(n => string.Equals(n, name, comparison), SymbolFilter.TypeAndMember, ct).ConfigureAwait(false);
        return Dedupe(razor.Where(s => QualifierMatches(s, qualifier, comparison)));
    }

    /// <summary>True when the symbol's containers end with the given qualifier segments ("Orders.OrderService").</summary>
    private static bool QualifierMatches(ISymbol symbol, string[] qualifier, StringComparison comparison)
    {
        var container = symbol.ContainingSymbol;
        for (var i = qualifier.Length - 1; i >= 0; i--)
        {
            if (container is null or INamespaceSymbol { IsGlobalNamespace: true }) return false;
            if (!string.Equals(container.Name, StripGenerics(qualifier[i]), comparison)) return false;
            container = container.ContainingSymbol;
        }

        return true;
    }

    private static (string[] Qualifier, string Name, string? ParamHint) Split(string input)
    {
        string? paramHint = null;
        var paren = input.IndexOf('(', StringComparison.Ordinal);
        if (paren >= 0)
        {
            var close = input.LastIndexOf(')');
            paramHint = close > paren ? input[(paren + 1)..close] : input[(paren + 1)..];
            input = input[..paren];
        }

        // Drop generic arguments so "Repository<T>.Find" splits on the right dots.
        input = StripGenericArgs(input);
        var parts = input.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return ([], input, paramHint);
        return (parts[..^1], parts[^1], paramHint);
    }

    private static string StripGenericArgs(string s)
    {
        var depth = 0;
        var chars = new List<char>(s.Length);
        foreach (var c in s)
        {
            if (c == '<') { depth++; continue; }
            if (c == '>') { depth--; continue; }
            if (depth == 0) chars.Add(c);
        }

        return new string(chars.ToArray());
    }

    private static string StripGenerics(string s)
    {
        var tick = s.IndexOf('`', StringComparison.Ordinal);
        return tick >= 0 ? s[..tick] : s;
    }

    private static string StripDocIdToName(string id)
    {
        var name = id[2..];
        var paren = name.IndexOf('(', StringComparison.Ordinal);
        if (paren >= 0) name = name[..paren];
        return name.Replace("#ctor", "", StringComparison.Ordinal).Replace("``", "`", StringComparison.Ordinal).TrimEnd('.');
    }

    /// <summary>"OrderRequest, CancellationToken" → match by simple type names, in order.</summary>
    private static bool MatchesParameters(ISymbol symbol, string hint)
    {
        if (symbol is not IMethodSymbol method) return false;
        var wanted = hint.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (wanted.Length != method.Parameters.Length) return false;
        for (var i = 0; i < wanted.Length; i++)
        {
            var w = wanted[i].Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            w = StripGenericArgs(w).Split('.')[^1].TrimEnd('?');
            var p = method.Parameters[i].Type;
            if (!string.Equals(p.Name, w, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(SymbolText.TypeName(p), wanted[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    /// <summary>
    /// "IHandler" matching both IHandler and IHandler&lt;T&gt; (same namespace, differing only by arity)
    /// almost always means the generic one, which is what implementations and usages are written against.
    /// </summary>
    private static List<ISymbol> PreferGenericDefinition(List<ISymbol> symbols)
    {
        if (symbols.Count < 2 || !symbols.All(s => s is INamedTypeSymbol)) return symbols;
        var types = symbols.Cast<INamedTypeSymbol>().ToList();
        var first = types[0];
        var sameFamily = types.All(t => t.Name == first.Name
            && SymbolEqualityComparer.Default.Equals(t.ContainingSymbol?.OriginalDefinition, first.ContainingSymbol?.OriginalDefinition)
            || (t.ContainingNamespace?.ToDisplayString() == first.ContainingNamespace?.ToDisplayString() && t.Name == first.Name));
        if (!sameFamily) return symbols;
        var maxArity = types.Max(t => t.Arity);
        return maxArity == 0 ? symbols : [.. types.Where(t => t.Arity == maxArity)];
    }

    /// <summary>When a name hits both a type and members (e.g. a property named like a type), keep the types.</summary>
    private static List<ISymbol> PreferSourceAndTypes(List<ISymbol> symbols)
    {
        var types = symbols.Where(s => s is INamedTypeSymbol).ToList();
        return types.Count > 0 && types.Count < symbols.Count ? types : symbols;
    }

    private static int EditDistance(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 3) return int.MaxValue;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = char.ToUpperInvariant(a[i - 1]) == char.ToUpperInvariant(b[j - 1]) ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }

            (prev, cur) = (cur, prev);
        }

        return prev[b.Length];
    }

    public static List<ISymbol> Dedupe(IEnumerable<ISymbol> symbols)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ISymbol>();
        foreach (var s in symbols)
        {
            if (s.IsImplicitlyDeclared) continue;
            if (seen.Add(SymbolText.Id(s))) result.Add(s);
        }

        return result;
    }

    private static List<ISymbol> Order(IEnumerable<ISymbol> symbols)
        => symbols.OrderBy(s => SymbolText.Id(s), StringComparer.Ordinal).ToList();
}
