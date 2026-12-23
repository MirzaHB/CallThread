namespace CallThread.Core.Workspace;

/// <summary>A debounced set of file-system changes under the solution folder.</summary>
/// <param name="ChangedFiles">.cs, .razor and .cshtml files created, changed or deleted (full paths). Renames appear as both names.</param>
/// <param name="ProjectFilesChanged">A project, solution or MSBuild file changed: the solution must be re-evaluated.</param>
/// <param name="Overflowed">The OS dropped events (buffer overflow or watcher error): a full rescan is needed.</param>
public sealed record FileChangeBatch(IReadOnlySet<string> ChangedFiles, bool ProjectFilesChanged, bool Overflowed);

/// <summary>
/// Watches the solution folder recursively and reports changes in quiet-period batches, so a
/// burst of saves (formatters, multi-file edits) becomes one update. Ignores bin/obj and
/// hidden folders. Never writes anything.
/// </summary>
public sealed class WorkspaceWatcher : IDisposable
{
    private static readonly string[] ProjectFileExtensions = [".csproj", ".props", ".targets", ".sln", ".slnx"];

    private readonly FileSystemWatcher _watcher;
    private readonly Func<FileChangeBatch, Task> _onBatch;
    private readonly TimeSpan _debounce;
    private readonly Lock _gate = new();
    private readonly Timer _timer;
    private HashSet<string> _files = new(PathComparer);
    private bool _projectFiles;
    private bool _overflow;
    private bool _disposed;

    public static StringComparer PathComparer { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public WorkspaceWatcher(string rootDirectory, Func<FileChangeBatch, Task> onBatch, TimeSpan? debounce = null)
    {
        _onBatch = onBatch;
        _debounce = debounce ?? TimeSpan.FromMilliseconds(300);
        _timer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        _watcher = new FileSystemWatcher(rootDirectory)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024,
        };
        _watcher.Changed += (_, e) => OnPath(e.FullPath, structural: false);
        _watcher.Created += (_, e) => OnPath(e.FullPath, structural: true);
        _watcher.Deleted += (_, e) => OnPath(e.FullPath, structural: true);
        _watcher.Renamed += (_, e) =>
        {
            OnPath(e.OldFullPath, structural: true);
            OnPath(e.FullPath, structural: true);
        };
        _watcher.Error += (_, _) => Signal(overflow: true);
        _watcher.EnableRaisingEvents = true;
    }

    /// <summary>True for paths under bin/, obj/ or a hidden folder (.git, .vs, ...).</summary>
    public static bool IsIgnored(string path, string root)
    {
        var rel = Path.GetRelativePath(root, path);
        foreach (var segment in rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (segment.Length == 0 || segment == "..") continue;
            if (segment.StartsWith('.')) return true;
            if (segment.Equals("bin", StringComparison.OrdinalIgnoreCase) || segment.Equals("obj", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private void OnPath(string path, bool structural)
    {
        // `dotnet restore` rewrites obj/project.assets.json: re-evaluate so restored references are picked up.
        if (Path.GetFileName(path).Equals("project.assets.json", StringComparison.OrdinalIgnoreCase))
        {
            lock (_gate) _projectFiles = true;
            Signal(overflow: false);
            return;
        }

        if (IsIgnored(path, _watcher.Path)) return;

        var name = Path.GetFileName(path);
        var ext = Path.GetExtension(path);
        if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) || CallThread.Core.Symbols.RazorMap.IsRazorFile(path))
        {
            lock (_gate) _files.Add(path);
            Signal(overflow: false);
        }
        else if (ProjectFileExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)
            || name.Equals("global.json", StringComparison.OrdinalIgnoreCase))
        {
            lock (_gate) _projectFiles = true;
            Signal(overflow: false);
        }
        else if (structural && (Directory.Exists(path) || (ext.Length == 0 && !File.Exists(path))))
        {
            // A directory was created, deleted or renamed: the .cs files inside may get no events of their own.
            lock (_gate) _overflow = true;
            Signal(overflow: false);
        }
    }

    private void Signal(bool overflow)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (overflow) _overflow = true;
            _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void Flush()
    {
        FileChangeBatch batch;
        lock (_gate)
        {
            if (_disposed) return;
            batch = new FileChangeBatch(_files, _projectFiles, _overflow);
            _files = new HashSet<string>(PathComparer);
            _projectFiles = false;
            _overflow = false;
        }

        if (batch.ChangedFiles.Count == 0 && !batch.ProjectFilesChanged && !batch.Overflowed) return;
        _ = _onBatch(batch);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        _timer.Dispose();
    }
}
