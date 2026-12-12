using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace CallThread.Core.Symbols;

/// <summary>A project whose references could not be resolved, so answers involving it may be incomplete.</summary>
public sealed record ProjectProblem(string Project, string Reason);

/// <summary>
/// Cheap checks for projects that loaded without their references (typically: never restored).
/// Without them most types are unresolved and searches silently come back empty, so tools
/// prepend a warning instead of letting "no references found" look like a real answer.
/// </summary>
public static class ProjectHealth
{
    private static readonly ConditionalWeakTable<Solution, IReadOnlyList<ProjectProblem>> Cache = new();

    /// <summary>Problems per primary project, computed once per solution snapshot.</summary>
    public static IReadOnlyList<ProjectProblem> Check(SolutionView view)
        => Cache.GetValue(view.Solution, _ => Compute(view));

    /// <summary>One-line warning for answers, or null when every project looks healthy.</summary>
    public static string? Warning(SolutionView view)
    {
        var problems = Check(view);
        if (problems.Count == 0) return null;
        var names = string.Join(", ", problems.Take(5).Select(p => p.Project)) + (problems.Count > 5 ? ", …" : "");
        return $"⚠ {problems.Count} of {view.PrimaryProjects.Count} projects have unresolved references ({names}); run `dotnet restore`. Results may be incomplete.";
    }

    private static List<ProjectProblem> Compute(SolutionView view)
    {
        var problems = new List<ProjectProblem>();
        foreach (var project in view.PrimaryProjects)
        {
            if (project.FilePath is not { } path || !File.Exists(path)) continue;
            var name = SolutionView.DisplayName(project);

            if (IsSdkStyle(path) && FindAssetsFile(project) is null)
            {
                problems.Add(new(name, "not restored (no obj/project.assets.json)"));
                continue;
            }

            // A C# project always references at least the core library; almost none means evaluation failed.
            if (project.MetadataReferences.Count < 3)
                problems.Add(new(name, $"only {project.MetadataReferences.Count} assembly references (SDK or restore problem)"));
        }

        return problems;
    }

    private static bool IsSdkStyle(string projectPath)
    {
        try
        {
            using var reader = new StreamReader(projectPath);
            var buffer = new char[4096];
            var head = new string(buffer, 0, reader.Read(buffer, 0, buffer.Length));
            return head.Contains("Sdk=\"", StringComparison.OrdinalIgnoreCase) || head.Contains("<Sdk ", StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Finds project.assets.json next to the intermediate output (obj/ by default, but also
    /// custom BaseIntermediateOutputPath / artifacts layouts), or null.
    /// </summary>
    private static string? FindAssetsFile(Project project)
    {
        var candidates = new List<string>();
        if (project.CompilationOutputInfo.AssemblyPath is { } assembly)
        {
            var dir = Path.GetDirectoryName(assembly);
            for (var i = 0; i < 4 && dir is not null; i++, dir = Path.GetDirectoryName(dir))
                candidates.Add(Path.Combine(dir, "project.assets.json"));
        }

        candidates.Add(Path.Combine(Path.GetDirectoryName(project.FilePath!)!, "obj", "project.assets.json"));
        return candidates.FirstOrDefault(File.Exists);
    }
}
