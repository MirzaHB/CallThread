using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace CallThread.Core.Symbols;

/// <summary>
/// Read-only helpers over one <see cref="Solution"/> snapshot: relative paths, de-duplicated
/// projects for multi-targeting, and test-project detection.
/// </summary>
public sealed partial class SolutionView
{
    private static readonly string[] TestFrameworkAssemblies =
    [
        "xunit.core", "xunit.v3.core", "nunit.framework", "Microsoft.VisualStudio.TestPlatform.TestFramework",
        "MSTest.TestFramework", "TUnit.Core",
    ];

    private readonly Dictionary<ProjectId, bool> _testProjects = [];

    public SolutionView(Solution solution, string rootDirectory)
    {
        Solution = solution;
        RootDirectory = rootDirectory;
        PrimaryProjects = solution.Projects
            .Where(p => p.Language == LanguageNames.CSharp)
            .GroupBy(p => p.FilePath ?? p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(p => TfmVersion(TargetFramework(p))).First())
            .OrderBy(p => DisplayName(p), StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public Solution Solution { get; }

    public string RootDirectory { get; }

    /// <summary>One project per project file (multi-targeted projects keep their highest target framework).</summary>
    public IReadOnlyList<Project> PrimaryProjects { get; }

    /// <summary>Path relative to the solution folder, with forward slashes.</summary>
    public string RelativePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "?";
        var rel = Path.GetRelativePath(RootDirectory, path);
        return rel.Replace('\\', '/');
    }

    /// <summary>"path:line" for a source location (1-based line).</summary>
    public string Format(Location location)
    {
        if (!location.IsInSource) return "[metadata]";
        var (path, line) = Position(location);
        return $"{RelativePath(path)}:{line}";
    }

    /// <summary>File and 1-based line a person would open for a location: the .razor file for Razor-generated code.</summary>
    public static (string Path, int Line) Position(Location location)
    {
        if (RazorMap.Map(location) is { } razor) return razor;
        var span = location.GetLineSpan();
        return (span.Path, span.StartLinePosition.Line + 1);
    }

    /// <summary>1-based first and last line of a node, in the file <see cref="Position"/> names.</summary>
    public static (string Path, int Start, int End) LineRange(SyntaxNode node)
    {
        var location = node.GetLocation();
        var span = location.GetLineSpan();
        var (path, start) = Position(location);
        return (path, start, start + span.EndLinePosition.Line - span.StartLinePosition.Line);
    }

    /// <summary>Best source location for a symbol, or "[metadata]" / "[generated]".</summary>
    public string Format(ISymbol symbol)
    {
        var all = symbol.Locations.Where(l => l.IsInSource).ToArray();
        if (all.Length == 0) return $"[metadata: {symbol.ContainingAssembly?.Name}]";

        // Hand-written code first; generated parts (regex, logging, source generators) are only counted.
        var written = all.Where(l => !IsGenerated(l)).DistinctBy(Position).ToArray();
        if (written.Length == 0) return Format(all[0]) + " [generated]";
        var text = Format(written[0]);
        if (written.Length > 1) text += $" (+{written.Length - 1} partial)";
        var generated = all.Count(IsGenerated);
        if (generated > 0) text += $" (+{generated} generated)";
        return text;
    }

    /// <summary>Tool-written code. Razor output counts as written by hand where it maps back to the .razor file.</summary>
    public static bool IsGenerated(Location location)
    {
        if (RazorMap.IsRazorOutput(location.SourceTree)) return RazorMap.Map(location) is null;
        return IsGeneratedPath(location.SourceTree?.FilePath ?? "");
    }

    /// <summary>A file under obj/ or named *.g.cs.</summary>
    public static bool IsGeneratedPath(string path)
        => path.Contains("/obj/", StringComparison.Ordinal) || path.Contains("\\obj\\", StringComparison.Ordinal)
            || path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase);

    /// <summary>Project name without the "(net8.0)" suffix MSBuildWorkspace adds for multi-targeting.</summary>
    public static string DisplayName(Project project)
    {
        var name = project.Name;
        var paren = name.IndexOf('(', StringComparison.Ordinal);
        return paren > 0 && name.EndsWith(')') ? name[..paren] : name;
    }

    /// <summary>Target framework moniker, from the multi-target suffix or the TFM preprocessor symbol.</summary>
    public static string TargetFramework(Project project)
    {
        var name = project.Name;
        var paren = name.IndexOf('(', StringComparison.Ordinal);
        if (paren > 0 && name.EndsWith(')'))
            return name[(paren + 1)..^1];

        var symbols = project.ParseOptions?.PreprocessorSymbolNames ?? [];
        string? best = null;
        foreach (var s in symbols)
        {
            var m = TfmSymbol().Match(s);
            if (!m.Success) continue;
            var tfm = m.Groups["fw"].Value switch
            {
                "NET" when m.Groups["minor"].Success => $"net{m.Groups["major"].Value}.{m.Groups["minor"].Value}",
                "NETSTANDARD" => $"netstandard{m.Groups["major"].Value}.{m.Groups["minor"].Value}",
                "NETCOREAPP" => $"netcoreapp{m.Groups["major"].Value}.{m.Groups["minor"].Value}",
                "NET" => $"net{m.Groups["major"].Value}",
                _ => null,
            };
            if (tfm is not null && (best is null || tfm.Length > best.Length))
                best = tfm;
        }

        return best ?? "?";
    }

    private static Version TfmVersion(string tfm)
    {
        var digits = new string(tfm.SkipWhile(c => !char.IsDigit(c)).ToArray());
        if (!digits.Contains('.', StringComparison.Ordinal)) digits += ".0";
        return Version.TryParse(digits, out var v) ? v : new Version(0, 0);
    }

    [GeneratedRegex(@"^(?<fw>NET|NETSTANDARD|NETCOREAPP)(?<major>\d+)(_(?<minor>\d+))?$")]
    private static partial Regex TfmSymbol();

    public bool IsTestProject(Project project)
    {
        lock (_testProjects)
        {
            if (_testProjects.TryGetValue(project.Id, out var cached)) return cached;
            var name = DisplayName(project);
            var result = name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("Test", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("Specs", StringComparison.OrdinalIgnoreCase)
                || name.Contains(".Tests.", StringComparison.OrdinalIgnoreCase)
                || project.MetadataReferences.OfType<PortableExecutableReference>().Any(r =>
                    TestFrameworkAssemblies.Contains(Path.GetFileNameWithoutExtension(r.FilePath), StringComparer.OrdinalIgnoreCase));
            _testProjects[project.Id] = result;
            return result;
        }
    }

    public Project? ProjectOf(Location location)
        => location.SourceTree is { } tree ? Solution.GetDocument(tree)?.Project : null;

    /// <summary>
    /// Types and members written in .razor/.cshtml files whose name satisfies <paramref name="predicate"/>.
    /// SymbolFinder's declaration searches skip source-generated files, so these need their own lookup.
    /// </summary>
    public async Task<IReadOnlyList<ISymbol>> RazorDeclarationsAsync(Func<string, bool> predicate, SymbolFilter filter, CancellationToken ct)
    {
        var result = new List<ISymbol>();
        foreach (var project in PrimaryProjects)
        {
            if (!project.AdditionalDocuments.Any(d => RazorMap.IsRazorFile(d.FilePath))) continue;
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            if (compilation is null) continue;
            result.AddRange(compilation.GetSymbolsWithName(predicate, filter, ct)
                .Where(s => s.Locations.Any(l => RazorMap.Map(l) is not null)));
        }

        return result;
    }

    /// <summary>The generated C# documents of .razor/.cshtml files, with the Razor file each came from.</summary>
    public async Task<IReadOnlyList<(Document Document, string RazorPath)>> RazorDocumentsAsync(CancellationToken ct)
    {
        var result = new List<(Document, string)>();
        foreach (var project in PrimaryProjects)
        {
            if (!project.AdditionalDocuments.Any(d => RazorMap.IsRazorFile(d.FilePath))) continue;
            foreach (var document in await project.GetSourceGeneratedDocumentsAsync(ct).ConfigureAwait(false))
            {
                if (await document.GetSyntaxTreeAsync(ct).ConfigureAwait(false) is { } tree && RazorMap.SourcePath(tree) is { } path)
                    result.Add((document, path));
            }
        }

        return result;
    }

    /// <summary>Current text of a .razor/.cshtml file as loaded in the solution, or null.</summary>
    public async Task<Microsoft.CodeAnalysis.Text.SourceText?> RazorTextAsync(string path, CancellationToken ct)
    {
        var document = PrimaryProjects.SelectMany(p => p.AdditionalDocuments)
            .FirstOrDefault(d => string.Equals(d.FilePath, path, StringComparison.OrdinalIgnoreCase));
        return document is null ? null : await document.GetTextAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Finds a project by display name (case-insensitive), or null.</summary>
    public Project? FindProject(string name)
        => PrimaryProjects.FirstOrDefault(p => DisplayName(p).Equals(name, StringComparison.OrdinalIgnoreCase));
}
