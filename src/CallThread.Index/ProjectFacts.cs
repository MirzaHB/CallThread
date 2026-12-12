using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using CallThread.Core.Symbols;

namespace CallThread.Index;

/// <summary>Project rows for the index: the same facts project_graph shows.</summary>
internal static class ProjectFacts
{
    public static List<(string Name, string Path, string Tfms, string Kind, bool IsTest, string Refs, int Transitive)> Collect(SolutionView view)
    {
        var tfms = view.Solution.Projects
            .GroupBy(p => p.FilePath ?? p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => string.Join(";", g.Select(SolutionView.TargetFramework).Distinct().Order(StringComparer.Ordinal)),
                StringComparer.OrdinalIgnoreCase);

        var rows = new List<(string, string, string, string, bool, string, int)>();
        foreach (var p in TopologicalOrder(view))
        {
            var (sdk, declaredRefs) = ReadProjectFile(p.FilePath);
            var kind = (p.CompilationOptions?.OutputKind, sdk) switch
            {
                (_, "Microsoft.NET.Sdk.Web") => "web",
                (_, "Microsoft.NET.Sdk.Razor") => "razor",
                (_, "Microsoft.NET.Sdk.BlazorWebAssembly") => "blazor-wasm",
                (_, "Microsoft.NET.Sdk.Worker") => "worker",
                (OutputKind.ConsoleApplication or OutputKind.WindowsApplication, _) => "exe",
                _ => "lib",
            };
            var all = p.ProjectReferences.Select(r => view.Solution.GetProject(r.ProjectId)).OfType<Project>().ToArray();
            var direct = declaredRefs.Count == 0
                ? all
                : all.Where(r => r.FilePath is not null && declaredRefs.Contains(Path.GetFullPath(r.FilePath))).ToArray();
            var refNames = direct.Select(SolutionView.DisplayName).Distinct().Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var transitive = all.Select(SolutionView.DisplayName).Distinct().Count() - refNames.Length;
            rows.Add((SolutionView.DisplayName(p), view.RelativePath(p.FilePath), tfms.GetValueOrDefault(p.FilePath ?? p.Name, "?"), kind, view.IsTestProject(p), string.Join(",", refNames), transitive));
        }

        return rows;
    }

    private static List<Project> TopologicalOrder(SolutionView view)
    {
        var byFile = view.PrimaryProjects.ToDictionary(p => p.FilePath ?? p.Name, StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<ProjectId>();
        var result = new List<Project>();

        void Visit(Project p)
        {
            if (!visited.Add(p.Id)) return;
            foreach (var r in p.ProjectReferences.OrderBy(r => view.Solution.GetProject(r.ProjectId)?.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (view.Solution.GetProject(r.ProjectId) is { } dep && byFile.TryGetValue(dep.FilePath ?? dep.Name, out var primary))
                    Visit(primary);
            }

            result.Add(p);
        }

        foreach (var p in view.PrimaryProjects) Visit(p);
        return result;
    }

    private static (string? Sdk, HashSet<string> ProjectRefs) ReadProjectFile(string? path)
    {
        var refs = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (path is null || !File.Exists(path)) return (null, refs);
        try
        {
            var doc = XDocument.Load(path);
            var sdk = doc.Root?.Attribute("Sdk")?.Value ?? doc.Root?.Elements("Sdk").FirstOrDefault()?.Attribute("Name")?.Value;
            var dir = Path.GetDirectoryName(path)!;
            foreach (var include in doc.Descendants("ProjectReference").Select(e => e.Attribute("Include")?.Value))
            {
                if (string.IsNullOrWhiteSpace(include) || include.Contains("$(", StringComparison.Ordinal)) continue;
                refs.Add(Path.GetFullPath(Path.Combine(dir, include.Replace('\\', Path.DirectorySeparatorChar))));
            }

            return (sdk, refs);
        }
        catch (System.Xml.XmlException)
        {
            return (null, refs);
        }
    }
}
