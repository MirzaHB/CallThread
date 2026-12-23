using Microsoft.CodeAnalysis;
using CallThread.Core.Formatting;
using CallThread.Core.Symbols;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>A symbol to list, with an optional note after its location (e.g. "  : BaseType").</summary>
    private readonly record struct ListedSymbol(ISymbol Symbol, string Suffix = "");

    /// <summary>
    /// Compact listing of many symbols: grouped under their folder (with the project), one short
    /// name per line instead of a full id and path. Types whose file is named after them print just
    /// "Name.cs:line". Full ids are added only where short names collide within a folder, so every line stays
    /// unambiguous. This keeps wide results (dozens of handlers or controllers) cheaper than grep.
    /// </summary>
    private static void RenderGrouped(SolutionView view, Output o, IEnumerable<ListedSymbol> items, string indent = "")
    {
        var placed = items.Select(i => (Item: i, Place: Place(view, i.Symbol))).ToList();

        // The folder header already tells same-named types in different services apart, so an id is
        // only needed when two different symbols share a short name inside one folder.
        var collisions = placed
            .GroupBy(x => (x.Place.Folder, Name: ShortName(x.Item.Symbol)))
            .Where(g => g.Select(x => SymbolText.Id(x.Item.Symbol)).Distinct(StringComparer.Ordinal).Count() > 1)
            .Select(g => g.Key)
            .ToHashSet();

        var groups = placed
            .GroupBy(x => (x.Place.Folder, x.Place.Project))
            .OrderBy(g => g.Key.Folder, StringComparer.Ordinal);

        foreach (var group in groups)
        {
            o.Line($"{indent}{group.Key.Folder}{(group.Key.Project is null ? "" : $"  ({group.Key.Project})")}");
            foreach (var (item, place) in group.OrderBy(x => ShortName(x.Item.Symbol), StringComparer.Ordinal))
            {
                var name = ShortName(item.Symbol);
                var collides = collisions.Contains((place.Folder, name));
                var fileStem = Path.GetFileNameWithoutExtension(place.File).Trim();
                var text = item.Symbol is INamedTypeSymbol t && string.Equals(fileStem, t.Name, StringComparison.OrdinalIgnoreCase) && !collides
                    ? place.FileAndLine
                    : $"{name}  {place.FileAndLine}";
                if (collides) text += $"  [{SymbolText.Id(item.Symbol)}]";
                o.Line($"{indent}  {text}{item.Suffix}");
            }
        }
    }

    private static string ShortName(ISymbol symbol)
        => symbol is ITypeSymbol type ? SymbolText.TypeName(type) : SymbolText.MemberName(symbol);

    /// <summary>Folder ("src/Shop.Api/Controllers/"), project label and "File.cs:line (+1 partial)" for a symbol.</summary>
    private static (string Folder, string? Project, string File, string FileAndLine) Place(SolutionView view, ISymbol symbol)
    {
        var formatted = view.Format(symbol);
        var location = symbol.Locations.Where(l => l.IsInSource).OrderBy(SolutionView.IsGenerated).FirstOrDefault();
        if (location is null) return ("[metadata]", null, "", formatted);

        var path = view.RelativePath(SolutionView.Position(location).Path);
        var slash = path.LastIndexOf('/');
        var folder = slash >= 0 ? path[..(slash + 1)] : "./";
        var rest = formatted.StartsWith(folder, StringComparison.Ordinal) ? formatted[folder.Length..] : formatted;
        var project = view.ProjectOf(location) is { } p ? ProjectLabel(view, p) : null;
        return (folder, project, path[(slash + 1)..], rest);
    }

    /// <summary>Symbol identity across projects: each project's compilation has its own symbol instances.</summary>
    private static bool SameSymbol(ISymbol? a, ISymbol? b)
        => a is not null && b is not null && SymbolText.Id(a.OriginalDefinition) == SymbolText.Id(b.OriginalDefinition);
}
