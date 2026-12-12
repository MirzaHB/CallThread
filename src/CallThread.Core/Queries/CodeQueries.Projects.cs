using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using CallThread.Core.Formatting;
using CallThread.Core.Symbols;
using CallThread.Core.Workspace;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>What is loaded, whether it's ready, and any load problems.</summary>
    public async Task<string> WorkspaceStatusAsync(CancellationToken ct = default)
    {
        var o = new Output(Budget);
        if (host.TargetPath is null)
        {
            o.Line("No solution loaded.");
            o.Line(host.Error ?? "");
            return o.Render();
        }

        host.StartLoading();
        o.Line($"Target: {Path.GetFileName(host.TargetPath)}  ({host.TargetPath})");
        switch (host.State)
        {
            case WorkspaceState.Ready:
                var view = await ViewAsync(ct).ConfigureAwait(false);
                o.Line($"State: ready · {Output.Plural(view.PrimaryProjects.Count, "project")} · loaded in {host.LoadElapsed.TotalSeconds:F1}s");
                o.Line("Projects: " + string.Join(", ", view.PrimaryProjects.Select(p => ProjectLabel(view, p))));
                break;
            case WorkspaceState.Loading:
                o.Line($"State: loading · {Output.Plural(host.ProjectsEvaluated, "project")} evaluated · {host.LoadElapsed.TotalSeconds:F0}s so far");
                break;
            default:
                o.Line($"State: failed · {host.Error}");
                o.Line("Common fixes: run `dotnet restore`, check the .NET SDK version required by global.json.");
                break;
        }

        var messages = host.LoadMessages;
        if (messages.Count > 0)
        {
            o.Line($"Load messages ({messages.Count}):");
            foreach (var m in messages) o.Line("  " + m);
        }

        return o.Render();
    }

    /// <summary>Projects in dependency order with framework, kind and project references.</summary>
    public Task<string> ProjectGraphAsync(bool includePackages = false, CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var projects = TopologicalOrder(view);
        var tfmsByFile = view.Solution.Projects
            .GroupBy(p => p.FilePath ?? p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => string.Join(";", g.Select(SolutionView.TargetFramework).Distinct().Order(StringComparer.Ordinal)),
                StringComparer.OrdinalIgnoreCase);

        var o = new Output(Budget);
        o.Line($"{Output.Plural(projects.Count, "project")} in dependency order (→ = references)");
        var width = projects.Max(p => ProjectLabel(view, p).Length) + 2;
        foreach (var p in projects)
        {
            var info = ProjectFileInfo.Read(p.FilePath);
            var kind = (p.CompilationOptions?.OutputKind, info.Sdk) switch
            {
                (_, "Microsoft.NET.Sdk.Web") => "web",
                (_, "Microsoft.NET.Sdk.Razor") => "razor",
                (_, "Microsoft.NET.Sdk.BlazorWebAssembly") => "blazor-wasm",
                (_, "Microsoft.NET.Sdk.Worker") => "worker",
                (OutputKind.ConsoleApplication or OutputKind.WindowsApplication, _) => "exe",
                _ => "lib",
            };
            var refs = p.ProjectReferences
                .Select(r => view.Solution.GetProject(r.ProjectId))
                .OfType<Project>()
                .Select(SolutionView.DisplayName)
                .Distinct()
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var tfm = tfmsByFile.GetValueOrDefault(p.FilePath ?? p.Name, "?");
            var line = $"{Output.Pad(ProjectLabel(view, p), width)}{Output.Pad(kind, 6)}{tfm}";
            if (refs.Length > 0) line += "  → " + string.Join(", ", refs);
            o.Line(line);
            o.Line($"  {view.RelativePath(p.FilePath)}");
            if (includePackages && info.Packages.Count > 0)
                o.Line("  packages: " + string.Join(", ", info.Packages));
        }

        return o.Render(includePackages ? null : "Pass includePackages=true for NuGet references.");
    });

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

    /// <summary>Bits of a project file Roslyn doesn't expose: the SDK and package references.</summary>
    private sealed record ProjectFileInfo(string? Sdk, IReadOnlyList<string> Packages)
    {
        public static ProjectFileInfo Read(string? path)
        {
            if (path is null || !File.Exists(path)) return new(null, []);
            try
            {
                var doc = XDocument.Load(path);
                var sdk = doc.Root?.Attribute("Sdk")?.Value
                    ?? doc.Root?.Elements("Sdk").FirstOrDefault()?.Attribute("Name")?.Value;
                var packages = doc.Descendants("PackageReference")
                    .Select(e => (Name: e.Attribute("Include")?.Value, Version: e.Attribute("Version")?.Value ?? e.Element("Version")?.Value))
                    .Where(p => p.Name is not null)
                    .Select(p => p.Version is null ? p.Name! : $"{p.Name} {p.Version}")
                    .ToArray();
                return new(sdk, packages);
            }
            catch (System.Xml.XmlException)
            {
                return new(null, []);
            }
        }
    }
}
