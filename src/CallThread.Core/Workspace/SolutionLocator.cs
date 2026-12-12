namespace CallThread.Core.Workspace;

/// <summary>Finds the solution or project file to load.</summary>
public static class SolutionLocator
{
    private static readonly string[] SolutionPatterns = ["*.slnx", "*.sln"];

    /// <summary>
    /// Resolves the file to open. Order: an explicit file; a solution in an explicit folder;
    /// the nearest solution walking up from the start directory; a single project file in the
    /// start directory.
    /// </summary>
    /// <returns>The absolute path, or null with a reason when nothing suitable was found.</returns>
    public static (string? Path, string? Error) Locate(string? explicitPath, string startDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var full = System.IO.Path.GetFullPath(explicitPath);
            if (File.Exists(full))
            {
                return IsLoadable(full)
                    ? (full, null)
                    : (null, $"'{full}' is not a .sln, .slnx or .csproj file.");
            }

            if (Directory.Exists(full))
            {
                return FindInDirectory(full) is { } found
                    ? (found, null)
                    : (null, $"No .sln, .slnx or .csproj found in '{full}'.");
            }

            return (null, $"'{full}' does not exist.");
        }

        var start = System.IO.Path.GetFullPath(startDirectory);
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            if (FindSolution(dir.FullName) is { } sln)
                return (sln, null);
        }

        var projects = SafeEnumerate(start, "*.csproj");
        if (projects.Length == 1)
            return (projects[0], null);

        if (FindSolutionBelow(start, MaxSearchDepth) is { } below)
            return (below, null);

        return projects.Length > 1
            ? (null, $"Found {projects.Length} .csproj files in '{start}' but no solution. Pass --solution <path>.")
            : (null, $"No .sln, .slnx or .csproj found in '{start}' or its parents. Pass --solution <path>.");
    }

    private static bool IsLoadable(string path)
    {
        var ext = System.IO.Path.GetExtension(path);
        return ext.Equals(".sln", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindInDirectory(string dir)
    {
        if (FindSolution(dir) is { } sln)
            return sln;
        var projects = SafeEnumerate(dir, "*.csproj");
        if (projects.Length == 1)
            return projects[0];

        // Repos often keep the solution one or two folders down (src/App.sln).
        return FindSolutionBelow(dir, MaxSearchDepth);
    }

    private const int MaxSearchDepth = 2;

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", "packages", "artifacts", "TestResults",
    };

    /// <summary>Breadth-first search for a solution file, shallowest first, skipping build output and hidden folders.</summary>
    private static string? FindSolutionBelow(string root, int maxDepth)
    {
        var level = new List<string> { root };
        for (var depth = 1; depth <= maxDepth && level.Count > 0; depth++)
        {
            var next = new List<string>();
            foreach (var dir in level)
            {
                string[] children;
                try
                {
                    children = Directory.GetDirectories(dir);
                }
                catch (Exception e) when (e is UnauthorizedAccessException or IOException)
                {
                    continue;
                }

                next.AddRange(children.Where(c =>
                {
                    var name = System.IO.Path.GetFileName(c);
                    return !name.StartsWith('.') && !SkippedFolders.Contains(name);
                }));
            }

            next.Sort(StringComparer.Ordinal);
            foreach (var dir in next)
            {
                if (FindSolution(dir) is { } sln)
                    return sln;
            }

            level = next;
        }

        return null;
    }

    private static string? FindSolution(string dir)
    {
        foreach (var pattern in SolutionPatterns)
        {
            var matches = SafeEnumerate(dir, pattern);
            if (matches.Length > 0)
                return matches.OrderBy(m => m, StringComparer.Ordinal).First();
        }

        return null;
    }

    private static string[] SafeEnumerate(string dir, string pattern)
    {
        try
        {
            return Directory.GetFiles(dir, pattern, SearchOption.TopDirectoryOnly);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return [];
        }
    }
}
