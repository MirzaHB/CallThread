using System.Xml.Linq;
using CallThread.Core.Formatting;
using CallThread.Core.Symbols;
using CallThread.Core.Workspace;
using Microsoft.CodeAnalysis;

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
                var (refreshedAt, summary) = host.LastRefresh;
                var freshness = $"Snapshot version {host.Version} · file watching {(host.IsWatching ? "on" : "off")}";
                if (refreshedAt is { } at)
                    freshness += $" · last refresh {at:HH:mm:ss} ({summary})";
                if (host.IsReloading)
                    freshness += " · re-evaluating project files…";
                o.Line(freshness);
                var problems = ProjectHealth.Check(view, host.LoadMessages);
                var broken = problems.Where(p => !p.IsSkip).ToList();
                if (broken.Count > 0)
                {
                    o.Line(broken.All(p => p.Kind == ProjectProblemKind.NotRestored)
                        ? $"{broken.Count} projects have unresolved package references; run `dotnet restore` (the solution reloads by itself afterwards). Results may be incomplete:"
                        : $"{broken.Count} projects have unresolved references. Results may be incomplete:");
                    foreach (var p in broken)
                        o.Line($"  {p.Project}: {p.Reason}");
                }

                var skipped = problems.Where(p => p.IsSkip).ToList();
                if (skipped.Count > 0)
                {
                    o.Line($"{Output.Plural(skipped.Count, "project")} skipped (platform or workload; `dotnet restore` alone won't load them):");
                    foreach (var p in skipped)
                        o.Line($"  {p.Project}: {p.Reason}; {ProjectHealth.Advice(p)}");
                }

                break;
            case WorkspaceState.Loading:
                o.Line($"State: loading · {Output.Plural(host.ProjectsEvaluated, "project")} evaluated · {host.LoadElapsed.TotalSeconds:F0}s so far");
                break;
            default:
                o.Line($"State: failed · {host.Error}");
                o.Line("Check that the .NET SDK version required by global.json is installed (`dotnet --list-sdks`); the load messages below say what MSBuild reported.");
                break;
        }

        if (_index?.StatusLine() is { } indexLine)
            o.Line(indexLine);

        var messages = host.LoadMessages;
        if (messages.Count > 0)
        {
            o.Line($"Load messages ({messages.Count}):");
            foreach (var m in messages) o.Line("  " + m);
        }

        return o.Render();
    }

    /// <summary>Projects in dependency order with framework, kind and project references.</summary>
    public Task<string> ProjectGraphAsync(bool includePackages = false, CancellationToken ct = default) => GuardWithIndex(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var projects = TopologicalOrder(view);
        var tfmsByFile = view.Solution.Projects
            .GroupBy(p => p.FilePath ?? p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => string.Join(";", g.Select(SolutionView.TargetFramework).Distinct().Order(StringComparer.Ordinal)),
                StringComparer.OrdinalIgnoreCase);

        var o = new Output(Budget);
        o.Line($"{Output.Plural(projects.Count, "project")} in dependency order (→ = direct project references)");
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
            var allRefs = p.ProjectReferences
                .Select(r => view.Solution.GetProject(r.ProjectId))
                .OfType<Project>()
                .ToArray();
            // MSBuild flattens transitive references; show the ones the project file declares.
            var direct = info.ProjectReferences.Count == 0
                ? allRefs
                : allRefs.Where(r => r.FilePath is not null && info.ProjectReferences.Contains(Path.GetFullPath(r.FilePath))).ToArray();
            var refs = direct
                .Select(SolutionView.DisplayName)
                .Distinct()
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var transitive = allRefs.Select(SolutionView.DisplayName).Distinct().Count() - refs.Length;
            var tfm = tfmsByFile.GetValueOrDefault(p.FilePath ?? p.Name, "?");
            var line = $"{Output.Pad(ProjectLabel(view, p), width)}{Output.Pad(kind, 6)}{tfm}";
            if (refs.Length > 0) line += "  → " + string.Join(", ", refs);
            if (transitive > 0) line += $" (+{transitive} transitive)";
            o.Line(line);
            o.Line($"  {view.RelativePath(p.FilePath)}");
            if (includePackages && info.Packages.Count > 0)
                o.Line("  packages: " + string.Join(", ", info.Packages));
        }

        return o.Render(includePackages ? null : "Pass includePackages=true for NuGet references.");
    }, index => includePackages ? Task.FromResult<string?>(null) : index.ProjectGraphAsync(Budget, ct));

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
    private sealed record ProjectFileInfo(string? Sdk, IReadOnlyList<string> Packages, IReadOnlySet<string> ProjectReferences)
    {
        private static readonly IReadOnlySet<string> None = new HashSet<string>();

        public static ProjectFileInfo Read(string? path)
        {
            if (path is null || !File.Exists(path)) return new(null, [], None);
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
                var dir = Path.GetDirectoryName(path)!;
                var projectRefs = doc.Descendants("ProjectReference")
                    .Select(e => e.Attribute("Include")?.Value)
                    .Where(v => !string.IsNullOrWhiteSpace(v) && !v.Contains("$(", StringComparison.Ordinal))
                    .Select(v => Path.GetFullPath(Path.Combine(dir, v!.Replace('\\', Path.DirectorySeparatorChar))))
                    .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                return new(sdk, packages, projectRefs);
            }
            catch (System.Xml.XmlException)
            {
                return new(null, [], None);
            }
        }
    }
}
