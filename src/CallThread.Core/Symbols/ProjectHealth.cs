using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace CallThread.Core.Symbols;

/// <summary>Why a project did not load fully; decides what advice is given.</summary>
public enum ProjectProblemKind
{
    /// <summary>Never restored (no project.assets.json): `dotnet restore` fixes it.</summary>
    NotRestored,

    /// <summary>A Windows-only project (net*-windows, WPF/WinForms) on another OS, not restored for Windows targeting.</summary>
    WindowsOnly,

    /// <summary>Needs an SDK workload (MAUI, android, ios...) that isn't installed: restore can't fix it.</summary>
    MissingWorkload,

    /// <summary>Any other evaluation error.</summary>
    Other,
}

/// <summary>A project whose references could not be resolved, so answers involving it may be incomplete.</summary>
public sealed record ProjectProblem(string Project, string Reason, ProjectProblemKind Kind = ProjectProblemKind.NotRestored)
{
    /// <summary>True for problems caused by the platform or a missing workload: the project is skipped, not broken.</summary>
    public bool IsSkip => Kind is ProjectProblemKind.WindowsOnly or ProjectProblemKind.MissingWorkload;
}

/// <summary>
/// Cheap checks for projects that loaded without their references. Without them most types are
/// unresolved and searches silently come back empty, so tools prepend a warning instead of letting
/// "no references found" look like a real answer. Problems are classified (not restored, Windows-only
/// on this OS, missing workload, other) so the advice matches the cause: `dotnet restore` is only
/// suggested when it would help.
/// </summary>
public static partial class ProjectHealth
{
    private static readonly ConditionalWeakTable<Solution, IReadOnlyList<ProjectProblem>> Cache = new();

    private static readonly string[] WorkloadPlatforms = ["android", "ios", "maccatalyst", "tvos", "macos", "tizen"];

    /// <summary>Problems per primary project, computed once per solution snapshot.</summary>
    /// <param name="view">The solution.</param>
    /// <param name="loadMessages">MSBuild load messages (from the workspace host), used to tell causes apart.</param>
    public static IReadOnlyList<ProjectProblem> Check(SolutionView view, IReadOnlyList<string>? loadMessages = null)
        => Cache.GetValue(view.Solution, _ => Compute(view, loadMessages ?? []));

    /// <summary>One-line warning for answers, or null when every project looks healthy.</summary>
    public static string? Warning(SolutionView view, IReadOnlyList<string>? loadMessages = null)
    {
        var problems = Check(view, loadMessages);
        if (problems.Count == 0) return null;

        var parts = new List<string>();
        var broken = problems.Where(p => !p.IsSkip).ToList();
        if (broken.Count > 0)
        {
            var advice = broken.All(p => p.Kind == ProjectProblemKind.NotRestored)
                ? "run `dotnet restore`"
                : broken.Any(p => p.Kind == ProjectProblemKind.NotRestored) ? "run `dotnet restore`; see workspace_status for the others" : "see workspace_status";
            parts.Add($"⚠ {broken.Count} of {view.PrimaryProjects.Count} projects have unresolved references ({Names(broken)}); {advice}. Results may be incomplete.");
        }

        var skipped = problems.Where(p => p.IsSkip).ToList();
        if (skipped.Count > 0)
            parts.Add($"⚠ {CountText(skipped.Count)} skipped ({SkipSummary(skipped)}); answers don't cover {(skipped.Count == 1 ? "it" : "them")}.");

        return string.Join("\n", parts);
    }

    /// <summary>The advice for one problem, for workspace_status.</summary>
    public static string Advice(ProjectProblem problem) => problem.Kind switch
    {
        ProjectProblemKind.NotRestored => "run `dotnet restore`",
        ProjectProblemKind.WindowsOnly => "Windows-only project; restore with `dotnet restore -p:EnableWindowsTargeting=true`",
        ProjectProblemKind.MissingWorkload => "restore can't fix it until the workload is installed (`dotnet workload restore`)",
        _ => "",
    };

    private static string CountText(int count) => count == 1 ? "1 project" : $"{count} projects";

    private static string Names(List<ProjectProblem> problems)
        => string.Join(", ", problems.Take(5).Select(p => p.Project)) + (problems.Count > 5 ? ", …" : "");

    private static string SkipSummary(List<ProjectProblem> skipped)
        => string.Join("; ", skipped
            .GroupBy(p => p.Kind == ProjectProblemKind.WindowsOnly ? "Windows-only on this OS" : p.Reason)
            .Select(g => $"{g.Key}: {string.Join(", ", g.Take(5).Select(p => p.Project))}{(g.Count() > 5 ? ", …" : "")}"));

    private static List<ProjectProblem> Compute(SolutionView view, IReadOnlyList<string> loadMessages)
    {
        var failures = FailuresByProject(view, loadMessages);
        var problems = new List<ProjectProblem>();
        foreach (var project in view.PrimaryProjects)
        {
            if (project.FilePath is not { } path || !File.Exists(path)) continue;
            var name = SolutionView.DisplayName(project);
            var failure = failures.GetValueOrDefault(Path.GetFullPath(path));
            var restored = !IsSdkStyle(path) || FindAssetsFile(project) is not null;
            var fewReferences = project.MetadataReferences.Count < 3;
            if (restored && !fewReferences && failure is null) continue;

            // 1. What MSBuild said about this project.
            if (failure is not null && Classify(failure) is { } fromMessage)
            {
                problems.Add(fromMessage with { Project = name });
                continue;
            }

            // 2. The project file: platform target frameworks need a workload or Windows targeting.
            var frameworks = TargetFrameworks(path);
            if (WorkloadOf(path, frameworks) is { } workload)
            {
                problems.Add(new(name, $"needs the {workload} workload", ProjectProblemKind.MissingWorkload));
                continue;
            }

            if (frameworks.Any(f => f.Contains("-windows", StringComparison.OrdinalIgnoreCase)) && !OperatingSystem.IsWindows())
            {
                problems.Add(new(name, restored ? "Windows-only project; not restored for Windows targeting" : "Windows-only project; not restored",
                    ProjectProblemKind.WindowsOnly));
                continue;
            }

            if (!restored)
            {
                problems.Add(new(name, "not restored (no obj/project.assets.json)"));
                continue;
            }

            if (fewReferences)
            {
                // A C# project always references at least the core library; almost none means evaluation failed.
                problems.Add(new(name, failure is null
                    ? $"only {project.MetadataReferences.Count} assembly references (SDK or evaluation problem)"
                    : FirstLine(failure), ProjectProblemKind.Other));
            }
        }

        return problems;
    }

    /// <summary>A problem from an MSBuild message, or null when the message doesn't say why.</summary>
    internal static ProjectProblem? Classify(string message)
    {
        if (message.Contains("NETSDK1100", StringComparison.Ordinal) || message.Contains("EnableWindowsTargeting", StringComparison.Ordinal))
            return new("", "Windows-only project; not restored for Windows targeting", ProjectProblemKind.WindowsOnly);

        if (message.Contains("NETSDK1147", StringComparison.Ordinal) || message.Contains("workloads must be installed", StringComparison.OrdinalIgnoreCase))
        {
            var match = WorkloadNames().Match(message);
            var workload = match.Success ? match.Groups[1].Value.Trim().TrimEnd('.') : "required";
            return new("", $"needs the {workload} workload", ProjectProblemKind.MissingWorkload);
        }

        return null;
    }

    /// <summary>Load failures keyed by full project path (messages name the project file in quotes).</summary>
    private static Dictionary<string, string> FailuresByProject(SolutionView view, IReadOnlyList<string> loadMessages)
    {
        var result = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var message in loadMessages)
        {
            if (!message.StartsWith("Failure", StringComparison.Ordinal)) continue;
            var match = QuotedProjectPath().Match(message);
            if (!match.Success) continue;
            var path = match.Groups[1].Value;
            if (!Path.IsPathRooted(path)) path = Path.Combine(view.RootDirectory, path);
            path = Path.GetFullPath(path);
            result[path] = result.TryGetValue(path, out var existing) ? existing + "\n" + message : message;
        }

        return result;
    }

    private static string FirstLine(string message)
    {
        var line = message.Split('\n', 2)[0].Trim();
        var at = line.IndexOf(" with message: ", StringComparison.Ordinal);
        return at >= 0 ? line[(at + " with message: ".Length)..] : line;
    }

    /// <summary>The workload a project needs (maui, android, ios...), or null.</summary>
    private static string? WorkloadOf(string path, IReadOnlyList<string> frameworks)
    {
        if (ReadHead(path).Contains("<UseMaui>true</UseMaui>", StringComparison.OrdinalIgnoreCase)) return "maui";
        foreach (var framework in frameworks)
        {
            var dash = framework.IndexOf('-', StringComparison.Ordinal);
            if (dash < 0) continue;
            var platform = framework[(dash + 1)..].TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '.');
            if (WorkloadPlatforms.Contains(platform, StringComparer.OrdinalIgnoreCase)) return platform.ToLowerInvariant();
        }

        return null;
    }

    /// <summary>TargetFramework(s) as written in the project file (properties left unexpanded).</summary>
    private static List<string> TargetFrameworks(string path)
    {
        var head = ReadHead(path);
        return TargetFrameworkElements().Matches(head)
            .SelectMany(m => m.Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();
    }

    private static bool IsSdkStyle(string projectPath)
    {
        var head = ReadHead(projectPath);
        return head.Contains("Sdk=\"", StringComparison.OrdinalIgnoreCase) || head.Contains("<Sdk ", StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadHead(string projectPath)
    {
        try
        {
            using var reader = new StreamReader(projectPath);
            var buffer = new char[16384];
            return new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
        }
        catch (IOException)
        {
            return "";
        }
        catch (UnauthorizedAccessException)
        {
            return "";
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

    [GeneratedRegex(@"'([^']+\.(?:cs|vb|fs)proj)'", RegexOptions.IgnoreCase)]
    private static partial Regex QuotedProjectPath();

    [GeneratedRegex(@"workloads must be installed:\s*([^\r\n\[]+)", RegexOptions.IgnoreCase)]
    private static partial Regex WorkloadNames();

    [GeneratedRegex(@"<TargetFrameworks?>([^<]+)</TargetFrameworks?>", RegexOptions.IgnoreCase)]
    private static partial Regex TargetFrameworkElements();
}
