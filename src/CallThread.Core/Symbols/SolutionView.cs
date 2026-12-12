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
        var span = location.GetLineSpan();
        return $"{RelativePath(span.Path)}:{span.StartLinePosition.Line + 1}";
    }

    /// <summary>Best source location for a symbol, or "[metadata]" / "[generated]".</summary>
    public string Format(ISymbol symbol)
    {
        var all = symbol.Locations.Where(l => l.IsInSource).ToArray();
        if (all.Length == 0) return $"[metadata: {symbol.ContainingAssembly?.Name}]";

        // Hand-written code first; generated parts (regex, logging, source generators) are only counted.
        var written = all.Where(l => !IsGenerated(l)).ToArray();
        if (written.Length == 0) return Format(all[0]) + " [generated]";
        var text = Format(written[0]);
        if (written.Length > 1) text += $" (+{written.Length - 1} partial)";
        var generated = all.Length - written.Length;
        if (generated > 0) text += $" (+{generated} generated)";
        return text;
    }

    public static bool IsGenerated(Location location)
    {
        var path = location.SourceTree?.FilePath ?? "";
        return path.Contains("/obj/", StringComparison.Ordinal) || path.Contains("\\obj\\", StringComparison.Ordinal)
            || path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase);
    }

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

    /// <summary>Finds a project by display name (case-insensitive), or null.</summary>
    public Project? FindProject(string name)
        => PrimaryProjects.FirstOrDefault(p => DisplayName(p).Equals(name, StringComparison.OrdinalIgnoreCase));
}
