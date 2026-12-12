using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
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
/// (<c>OrderService.Place</c>, <c>Shop.Orders.Order</c>) or simple names.
/// </summary>
public static partial class SymbolResolver
{
    [GeneratedRegex(@"^[TMPFEN]:\S")]
    private static partial Regex DocIdPrefix();

    public static async Task<SymbolResolution> ResolveAsync(SolutionView view, string input, CancellationToken ct)
    {
        input = input.Trim();
        if (input.Length == 0) return new([], []);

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

        var fuzzy = await SymbolFinder.FindSourceDeclarationsWithPatternAsync(view.Solution, name, SymbolFilter.TypeAndMember, ct)
            .ConfigureAwait(false);
        var suggestions = Dedupe(fuzzy);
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
        return Dedupe(found.Where(s => QualifierMatches(s, qualifier, comparison)));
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

    /// <summary>When a name hits both a type and members (e.g. a property named like a type), keep the types.</summary>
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
