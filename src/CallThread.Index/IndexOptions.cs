namespace CallThread.Index;

/// <summary>Where the index lives and whether it is used.</summary>
public sealed class IndexOptions
{
    /// <summary>Folder name created next to the solution file.</summary>
    public const string FolderName = ".callthread";

    public bool Enabled { get; set; } = true;

    /// <summary>Full path of the database file. Defaults to <c>&lt;solution dir&gt;/.callthread/index.db</c>.</summary>
    public string? Path { get; set; }

    /// <summary>Quiet period after a snapshot change before the index is refreshed.</summary>
    public TimeSpan Debounce { get; set; } = TimeSpan.FromSeconds(1);

    public static string DefaultPath(string solutionDirectory)
        => System.IO.Path.Combine(solutionDirectory, FolderName, "index.db");
}
