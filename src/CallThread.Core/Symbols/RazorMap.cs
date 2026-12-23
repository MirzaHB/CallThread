using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CallThread.Core.Symbols;

/// <summary>
/// Maps code the Razor compiler generates (<c>Checkout_razor.g.cs</c>) back to the <c>.razor</c>/<c>.cshtml</c>
/// file a person wrote, using the <c>#line</c> and <c>#pragma checksum</c> directives in the generated file.
/// Lines are 1-based.
/// </summary>
public static partial class RazorMap
{
    /// <summary>True for a .razor or .cshtml file path.</summary>
    public static bool IsRazorFile(string? path)
        => path is not null && (path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase));

    /// <summary>True for the C# file the Razor source generator produces for one .razor/.cshtml file.</summary>
    public static bool IsRazorOutput(SyntaxTree? tree)
        => tree is not null && (tree.FilePath.EndsWith("_razor.g.cs", StringComparison.OrdinalIgnoreCase)
            || tree.FilePath.EndsWith("_cshtml.g.cs", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Where <paramref name="location"/> is in the Razor file, or null when it isn't Razor output or is
    /// scaffolding with no counterpart there. A component's class maps to line 1 of its file.
    /// </summary>
    public static (string Path, int Line)? Map(Location location)
    {
        if (!location.IsInSource || !IsRazorOutput(location.SourceTree)) return null;
        var mapped = location.GetMappedLineSpan();
        if (mapped.HasMappedPath && IsRazorFile(mapped.Path)) return (mapped.Path, mapped.StartLinePosition.Line + 1);

        return location.SourceTree!.GetRoot().FindToken(location.SourceSpan.Start).Parent is BaseTypeDeclarationSyntax
            && SourcePath(location.SourceTree) is { } path
            ? (path, 1)
            : null;
    }

    /// <summary>The Razor file a generated tree was produced from.</summary>
    public static string? SourcePath(SyntaxTree tree)
    {
        if (!IsRazorOutput(tree)) return null;
        var text = tree.GetText();
        foreach (var line in text.Lines.Take(5))
        {
            if (Checksum().Match(line.ToString()) is { Success: true } match) return match.Groups["path"].Value;
        }

        return null;
    }

    /// <summary>Lines of a Razor file that use a component as a tag (<c>&lt;CartSummary</c>).</summary>
    public static IEnumerable<int> TagLines(string razorText, string component)
    {
        var tag = new Regex($@"<(?:[\w.]+\.)?{Regex.Escape(component)}(?![\w.])");
        var number = 0;
        foreach (var line in razorText.Split('\n'))
        {
            number++;
            if (tag.IsMatch(line)) yield return number;
        }
    }

    [GeneratedRegex(@"^\s*#pragma\s+checksum\s+""(?<path>[^""]+)""")]
    private static partial Regex Checksum();
}
