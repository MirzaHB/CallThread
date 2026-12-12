namespace CallThread.Core.Workspace;

/// <summary>Settings for locating and loading the C# solution.</summary>
public sealed class WorkspaceOptions
{
    /// <summary>
    /// Explicit path to a .sln, .slnx or .csproj, or to a folder to search. When null the
    /// current directory is searched (and its parents, for a solution file).
    /// </summary>
    public string? SolutionPath { get; set; }

    /// <summary>Directory to search from when <see cref="SolutionPath"/> is not set.</summary>
    public string StartDirectory { get; set; } = Directory.GetCurrentDirectory();

    /// <summary>How long a query waits for a load that is still running before it reports progress instead.</summary>
    public TimeSpan LoadWaitTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Watch the solution folder and apply .cs edits to the loaded snapshot (and re-evaluate
    /// after project-file changes), so answers stay correct while code is being edited.
    /// </summary>
    public bool WatchFiles { get; set; } = true;

    /// <summary>Upper bound on the characters a single tool response may contain.</summary>
    public int MaxOutputChars { get; set; } = 6000;
}
