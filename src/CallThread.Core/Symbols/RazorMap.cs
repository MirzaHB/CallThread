using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CallThread.Core.Symbols;

/// <summary>
/// Maps code the Razor compiler generates (<c>Checkout_razor.g.cs</c>, and since .NET 11 also
/// <c>Checkout_razor.decl.g.cs</c>, which holds the <c>@code</c> block) back to the <c>.razor</c>/<c>.cshtml</c>
/// file a person wrote, using the <c>#line</c> and <c>#pragma checksum</c> directives in the generated file.
/// Lines are 1-based.
/// </summary>
public static partial class RazorMap
{
    /// <summary>True for a .razor or .cshtml file path.</summary>
    public static bool IsRazorFile(string? path)
        => path is not null && (path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase));

    /// <summary>True for a C# file the Razor source generator produces for one .razor/.cshtml file.</summary>
    public static bool IsRazorOutput(SyntaxTree? tree) => tree is not null && OutputName().IsMatch(tree.FilePath);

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

        // .NET 11's declaration files have no checksum: take the mapped file that this one is named after
        // (others, such as _Imports.razor, are mapped too).
        var name = OutputName().Match(tree.FilePath).Groups["name"].Value;
        return LineDirective().Matches(text.ToString())
            .Select(m => m.Groups["path"].Value)
            .FirstOrDefault(p => IsRazorFile(p) && NotInIdentifier().Replace(FileName(p), "_").Equals(name, StringComparison.OrdinalIgnoreCase));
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

    /// <summary>The last segment of a path that may have been written on another OS.</summary>
    private static string FileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    [GeneratedRegex(@"(?:^|[\\/])(?<name>[^\\/]*_(?:razor|cshtml))(?:\.decl)?\.g\.cs$", RegexOptions.IgnoreCase)]
    private static partial Regex OutputName();

    [GeneratedRegex(@"[^\w]")]
    private static partial Regex NotInIdentifier();

    [GeneratedRegex(@"^\s*#line\s[^""\r\n]*""(?<path>[^""\r\n]+)""", RegexOptions.Multiline)]
    private static partial Regex LineDirective();

    [GeneratedRegex(@"^\s*#pragma\s+checksum\s+""(?<path>[^""]+)""")]
    private static partial Regex Checksum();
}
