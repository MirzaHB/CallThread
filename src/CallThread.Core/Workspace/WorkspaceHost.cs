using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CallThread.Core.Workspace;

public enum WorkspaceState
{
    NotStarted,
    Loading,
    Ready,
    Failed,
}

/// <summary>Thrown when a query needs the solution but it isn't available yet (or failed to load).</summary>
public sealed class WorkspaceNotReadyException(string message) : Exception(message);

/// <summary>
/// Owns the MSBuildWorkspace: finds the solution, loads it in the background and hands out the
/// current immutable <see cref="Solution"/> snapshot to queries. When file watching is on, edits
/// to .cs files are applied to the snapshot incrementally and project-file changes trigger a
/// background re-evaluation; the previous snapshot keeps serving until the new one is ready.
/// Nothing is ever written to disk.
/// </summary>
public sealed partial class WorkspaceHost : IDisposable
{
    private readonly WorkspaceOptions _options;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _updateLock = new(1, 1);
    private readonly ConcurrentQueue<string> _loadMessages = new();
    private readonly ConcurrentDictionary<string, byte> _projectsSeen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stopwatch _loadTimer = new();

    private MSBuildWorkspace? _workspace;
    private Task<Solution>? _loadTask;
    private Task? _reloadTask;
    private bool _reloadPending;
    private Solution? _current;
    private long _version;
    private DateTime _diskSyncedUtc;
    private bool _pollFallback;
    private DateTimeOffset? _lastRefresh;
    private string? _lastRefreshSummary;
    private volatile bool _rescanNeeded;
    private WorkspaceWatcher? _watcher;
    private string? _error;
    private bool _disposed;

    public WorkspaceHost(WorkspaceOptions options, ILogger<WorkspaceHost>? logger = null)
    {
        _options = options;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        (TargetPath, _error) = SolutionLocator.Locate(options.SolutionPath, options.StartDirectory);
        RootDirectory = TargetPath is null
            ? Path.GetFullPath(options.StartDirectory)
            : Path.GetDirectoryName(TargetPath)!;
    }

    /// <summary>The .sln/.slnx/.csproj being analysed, or null when none was found.</summary>
    public string? TargetPath { get; }

    /// <summary>Directory that output paths are made relative to.</summary>
    public string RootDirectory { get; }

    public WorkspaceOptions Options => _options;

    public WorkspaceState State
    {
        get
        {
            if (Volatile.Read(ref _current) is not null) return WorkspaceState.Ready;
            var task = _loadTask;
            if (_error is not null && (task is null || task.IsFaulted)) return WorkspaceState.Failed;
            if (task is null) return WorkspaceState.NotStarted;
            return task.IsFaulted || task.IsCanceled ? WorkspaceState.Failed : WorkspaceState.Loading;
        }
    }

    /// <summary>Fatal error, when <see cref="State"/> is <see cref="WorkspaceState.Failed"/>.</summary>
    public string? Error => _error;

    /// <summary>Non-fatal messages reported by MSBuild while loading (missing references, unsupported projects...).</summary>
    public IReadOnlyList<string> LoadMessages => [.. _loadMessages];

    /// <summary>Number of distinct project files MSBuild has finished evaluating so far.</summary>
    public int ProjectsEvaluated => _projectsSeen.Count;

    public TimeSpan LoadElapsed => _loadTimer.Elapsed;

    /// <summary>Increases every time the served snapshot changes (initial load is version 1).</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>When the snapshot last changed after the initial load, and what changed.</summary>
    public (DateTimeOffset? At, string? Summary) LastRefresh
    {
        get
        {
            lock (_gate) return (_lastRefresh, _lastRefreshSummary);
        }
    }

    /// <summary>True while project files are being re-evaluated in the background.</summary>
    public bool IsReloading
    {
        get
        {
            lock (_gate) return _reloadTask is { IsCompleted: false };
        }
    }

    public bool IsWatching => _watcher is not null;

    /// <summary>The snapshot currently served, or null before the first load finishes. Never waits.</summary>
    public Solution? CurrentSolution => Volatile.Read(ref _current);

    /// <summary>
    /// Raised (on a background thread) after a new snapshot is published: the initial load,
    /// applied file edits, or a re-evaluation. Handlers must be quick and must not throw.
    /// </summary>
    public event EventHandler? SnapshotChanged;

    /// <summary>Starts loading in the background if it hasn't started yet. Safe to call repeatedly.</summary>
    public void StartLoading()
    {
        if (TargetPath is null) return;
        lock (_gate)
        {
            _loadTask ??= Task.Run(InitialLoadAsync);
        }
    }

    /// <summary>
    /// Returns the current solution, waiting up to <see cref="WorkspaceOptions.LoadWaitTimeout"/>
    /// for the initial load.
    /// </summary>
    /// <exception cref="WorkspaceNotReadyException">No solution, still loading, or the load failed.</exception>
    public async Task<Solution> GetSolutionAsync(CancellationToken cancellationToken = default)
    {
        if (TargetPath is null)
            throw new WorkspaceNotReadyException(_error ?? "No solution found.");

        StartLoading();
        var task = _loadTask!;
        try
        {
            await task.WaitAsync(_options.LoadWaitTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new WorkspaceNotReadyException(
                $"Still loading {Path.GetFileName(TargetPath)}: {ProjectsEvaluated} project(s) evaluated after {LoadElapsed.TotalSeconds:F0}s. Try again shortly.");
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new WorkspaceNotReadyException(
                $"Failed to load {Path.GetFileName(TargetPath)}: {_error ?? e.Message}");
        }

        if (_rescanNeeded)
            await RescanAsync(cancellationToken).ConfigureAwait(false);

        return Volatile.Read(ref _current)!;
    }

    private async Task<Solution> InitialLoadAsync()
    {
        _loadTimer.Start();
        try
        {
            var started = DateTime.UtcNow;
            var (workspace, solution) = await OpenAsync(trackProgress: true).ConfigureAwait(false);
            _workspace = workspace;
            lock (_gate) _diskSyncedUtc = started;
            Publish(solution, summary: null);
            LogLoaded(_logger, solution.ProjectIds.Count, _loadTimer.Elapsed.TotalSeconds);
            if (_options.WatchFiles) StartWatching();
            return solution;
        }
        catch (Exception e)
        {
            _error = e.Message;
            LogLoadFailed(_logger, e, TargetPath);
            throw;
        }
        finally
        {
            _loadTimer.Stop();
        }
    }

    private async Task<(MSBuildWorkspace Workspace, Solution Solution)> OpenAsync(bool trackProgress)
    {
        var workspace = MSBuildWorkspace.Create(GlobalProperties());
        try
        {
            using var failedHandler = workspace.RegisterWorkspaceFailedHandler(e =>
            {
                var message = e.Diagnostic.Message.Replace(RootDirectory + Path.DirectorySeparatorChar, "", StringComparison.Ordinal);
                _loadMessages.Enqueue($"{e.Diagnostic.Kind}: {message}");
                LogWorkspaceDiagnostic(_logger, e.Diagnostic.Message);
            });

            IProgress<ProjectLoadProgress>? progress = trackProgress
                ? new Progress<ProjectLoadProgress>(p => _projectsSeen.TryAdd(p.FilePath, 0))
                : null;
            LogLoading(_logger, TargetPath);

            Solution solution;
            if (TargetPath!.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                var project = await workspace.OpenProjectAsync(TargetPath, progress).ConfigureAwait(false);
                solution = project.Solution;
            }
            else
            {
                solution = await workspace.OpenSolutionAsync(TargetPath, progress).ConfigureAwait(false);
            }

            return (workspace, solution);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    /// <summary>
    /// MSBuild global properties for loading. Off Windows, Windows-only projects (net*-windows, WPF,
    /// WinForms) fail evaluation with NETSDK1100 unless EnableWindowsTargeting is set; with it they load
    /// like any other project (given a restore with the same property).
    /// </summary>
    internal static Dictionary<string, string> GlobalProperties()
        => OperatingSystem.IsWindows() ? [] : new() { ["EnableWindowsTargeting"] = "true" };

    /// <summary>Makes <paramref name="solution"/> the served snapshot.</summary>
    private void Publish(Solution solution, string? summary)
    {
        lock (_gate)
        {
            Volatile.Write(ref _current, solution);
            Interlocked.Increment(ref _version);
            if (summary is not null)
            {
                _lastRefresh = DateTimeOffset.Now;
                _lastRefreshSummary = summary;
            }
        }

        SnapshotChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---- File watching ------------------------------------------------------------------

    private void StartWatching()
    {
        try
        {
            _watcher = new WorkspaceWatcher(RootDirectory, OnBatchAsync);
        }
        catch (Exception e) when (e is IOException or ArgumentException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            // e.g. inotify watch limit reached: fall back to rescanning before each query.
            _loadMessages.Enqueue($"Warning: file watching unavailable ({e.Message}); changes are picked up by rescanning.");
            LogWatchFailed(_logger, e);
            _rescanNeeded = true;
            _watcher = null;
            _pollFallback = true;
        }
    }

    private async Task OnBatchAsync(FileChangeBatch batch)
    {
        try
        {
            if (batch.ProjectFilesChanged)
                ScheduleReload();

            if (batch.Overflowed)
                _rescanNeeded = true;

            if (batch.ChangedFiles.Count > 0)
                await ApplyFileChangesAsync(batch.ChangedFiles, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Background handler: a failure must not crash the server; fall back to a rescan.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogRefreshFailed(_logger, e);
            _rescanNeeded = true;
        }
    }

    /// <summary>Applies .cs edits, additions and deletions to the current snapshot.</summary>
    private async Task ApplyFileChangesAsync(IReadOnlySet<string> paths, CancellationToken ct)
    {
        await _updateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var solution = Volatile.Read(ref _current);
            if (solution is null) return;

            int edited = 0, added = 0, removed = 0;
            foreach (var path in paths.Order(StringComparer.Ordinal))
            {
                if (Symbols.RazorMap.IsRazorFile(path))
                {
                    var (next, change) = await ApplyRazorChangeAsync(solution, path, ct).ConfigureAwait(false);
                    solution = next;
                    if (change == RazorChange.Edited) edited++;
                    else if (change == RazorChange.Removed) removed++;
                    continue;
                }

                var ids = solution.GetDocumentIdsWithFilePath(path);
                if (!File.Exists(path))
                {
                    if (ids.Length == 0) continue;
                    solution = solution.RemoveDocuments(ids);
                    removed++;
                    continue;
                }

                var text = await ReadTextAsync(path, ct).ConfigureAwait(false);
                if (text is null) continue;

                if (ids.Length > 0)
                {
                    var changed = false;
                    foreach (var id in ids)
                    {
                        var current = await solution.GetDocument(id)!.GetTextAsync(ct).ConfigureAwait(false);
                        if (current.ContentEquals(text)) continue;
                        solution = solution.WithDocumentText(id, text, PreservationMode.PreserveIdentity);
                        changed = true;
                    }

                    if (changed) edited++;
                    continue;
                }

                var owners = OwningProjects(solution, path);
                if (owners.Count == 0) continue;
                foreach (var project in owners)
                {
                    var folders = FoldersWithinProject(project, path);
                    var docId = DocumentId.CreateNewId(project.Id, path);
                    solution = solution.AddDocument(docId, Path.GetFileName(path), text, folders, path);
                }

                added++;
            }

            if (edited + added + removed > 0)
                Publish(solution, Describe(edited, added, removed));
        }
        finally
        {
            _updateLock.Release();
        }
    }

    private enum RazorChange
    {
        None,
        Edited,
        Removed,
    }

    /// <summary>
    /// .razor/.cshtml files are inputs of the Razor source generator: updating their text regenerates the C#.
    /// A new one needs MSBuild metadata to be compiled, so it triggers a re-evaluation instead.
    /// </summary>
    private async Task<(Solution Solution, RazorChange Change)> ApplyRazorChangeAsync(Solution solution, string path, CancellationToken ct)
    {
        var ids = solution.Projects.SelectMany(p => p.AdditionalDocuments)
            .Where(d => WorkspaceWatcher.PathComparer.Equals(d.FilePath, path))
            .Select(d => d.Id)
            .ToList();
        if (!File.Exists(path))
        {
            foreach (var id in ids) solution = solution.RemoveAdditionalDocument(id);
            return (solution, ids.Count > 0 ? RazorChange.Removed : RazorChange.None);
        }

        if (ids.Count == 0)
        {
            if (OwningProjects(solution, path).Any(p => p.AdditionalDocuments.Any(d => Symbols.RazorMap.IsRazorFile(d.FilePath)))) ScheduleReload();
            return (solution, RazorChange.None);
        }

        var text = await ReadTextAsync(path, ct).ConfigureAwait(false);
        if (text is null) return (solution, RazorChange.None);
        var change = RazorChange.None;
        foreach (var id in ids)
        {
            var current = await solution.GetAdditionalDocument(id)!.GetTextAsync(ct).ConfigureAwait(false);
            if (current.ContentEquals(text)) continue;
            solution = solution.WithAdditionalDocumentText(id, text, PreservationMode.PreserveIdentity);
            change = RazorChange.Edited;
        }

        return (solution, change);
    }

    private static string Describe(int edited, int added, int removed)
    {
        var parts = new List<string>();
        if (edited > 0) parts.Add($"{edited} edited");
        if (added > 0) parts.Add($"{added} added");
        if (removed > 0) parts.Add($"{removed} removed");
        return string.Join(", ", parts) + (edited + added + removed == 1 ? " file" : " files");
    }

    /// <summary>
    /// Projects a new file belongs to: the project(s) whose folder most deeply contains it
    /// (several when multi-targeted). Assumes SDK-style default globbing.
    /// </summary>
    private static List<Project> OwningProjects(Solution solution, string path)
    {
        var best = new List<Project>();
        var bestLength = -1;
        foreach (var project in solution.Projects)
        {
            if (project.FilePath is null || project.Language != LanguageNames.CSharp) continue;
            var dir = Path.GetDirectoryName(project.FilePath)! + Path.DirectorySeparatorChar;
            if (!path.StartsWith(dir, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                continue;
            if (WorkspaceWatcher.IsIgnored(path, dir)) continue;

            if (dir.Length > bestLength)
            {
                best.Clear();
                bestLength = dir.Length;
            }

            if (dir.Length == bestLength) best.Add(project);
        }

        return best;
    }

    private static string[] FoldersWithinProject(Project project, string path)
    {
        var rel = Path.GetRelativePath(Path.GetDirectoryName(project.FilePath!)!, Path.GetDirectoryName(path)!);
        return rel == "." ? [] : rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>Reads a file, retrying briefly while an editor still holds it open. Null if it vanished or stayed locked.</summary>
    private static async Task<SourceText?> ReadTextAsync(string path, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return SourceText.From(stream, checksumAlgorithm: SourceHashAlgorithm.Sha256);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (IOException) when (attempt < 5)
            {
                await Task.Delay(50 * (attempt + 1), ct).ConfigureAwait(false);
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Safety net after dropped watcher events: re-reads documents modified since the snapshot,
    /// drops deleted ones and adds new .cs files found under project folders.
    /// </summary>
    private async Task RescanAsync(CancellationToken ct)
    {
        var solution = Volatile.Read(ref _current);
        if (solution is null) return;
        _rescanNeeded = _pollFallback;

        // Everything modified since MSBuild last read the disk is re-checked; content comparison
        // in ApplyFileChangesAsync makes re-checking an already-applied edit a no-op.
        DateTime since;
        lock (_gate) since = _diskSyncedUtc;

        var changed = new HashSet<string>(WorkspaceWatcher.PathComparer);
        var known = new HashSet<string>(WorkspaceWatcher.PathComparer);
        foreach (var document in solution.Projects.SelectMany(p => p.Documents.Concat(p.AdditionalDocuments.Where(d => Symbols.RazorMap.IsRazorFile(d.FilePath)))))
        {
            if (document.FilePath is not { } path || WorkspaceWatcher.IsIgnored(path, RootDirectory)) continue;
            known.Add(path);
            try
            {
                if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) >= since.AddSeconds(-2))
                    changed.Add(path);
            }
            catch (IOException)
            {
                changed.Add(path);
            }
        }

        foreach (var projectDir in solution.Projects.Select(p => p.FilePath).OfType<string>().Select(Path.GetDirectoryName).OfType<string>().Distinct())
        {
            foreach (var file in EnumerateSourceFiles(projectDir))
            {
                if (!known.Contains(file)) changed.Add(file);
            }
        }

        if (changed.Count > 0)
            await ApplyFileChangesAsync(changed, ct).ConfigureAwait(false);
    }

    private static IEnumerable<string> EnumerateSourceFiles(string dir)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden };
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(dir, "*.cs", options).ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var f in files)
        {
            if (!WorkspaceWatcher.IsIgnored(f, dir)) yield return f;
        }
    }

    /// <summary>Re-evaluates the whole solution in the background; coalesces bursts of project-file changes.</summary>
    private void ScheduleReload()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_reloadTask is { IsCompleted: false })
            {
                _reloadPending = true;
                return;
            }

            _reloadTask = Task.Run(ReloadLoopAsync);
        }
    }

    private async Task ReloadLoopAsync()
    {
        while (true)
        {
            try
            {
                var started = DateTime.UtcNow;
                var (workspace, solution) = await OpenAsync(trackProgress: false).ConfigureAwait(false);
                await _updateLock.WaitAsync().ConfigureAwait(false);
                MSBuildWorkspace? old;
                try
                {
                    lock (_gate)
                    {
                        old = _workspace;
                        _workspace = workspace;
                        _diskSyncedUtc = started;
                    }

                    Publish(solution, "project files changed; solution re-evaluated");
                }
                finally
                {
                    _updateLock.Release();
                }

                old?.Dispose();
                // Edits that landed while MSBuild was evaluating may predate what it read; re-check them.
                _rescanNeeded = true;
            }
#pragma warning disable CA1031 // Keep serving the previous snapshot if re-evaluation fails.
            catch (Exception e)
#pragma warning restore CA1031
            {
                _loadMessages.Enqueue($"Failure: reload after project change failed: {e.Message}");
                LogReloadFailed(_logger, e);
            }

            lock (_gate)
            {
                if (!_reloadPending || _disposed) return;
                _reloadPending = false;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _watcher?.Dispose();
        _workspace?.Dispose();
        _updateLock.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workspace: {Message}")]
    private static partial void LogWorkspaceDiagnostic(ILogger logger, string message);

    [LoggerMessage(Level = LogLevel.Information, Message = "Loading {Target}")]
    private static partial void LogLoading(ILogger logger, string? target);

    [LoggerMessage(Level = LogLevel.Information, Message = "Loaded {Count} projects in {Seconds:F1}s")]
    private static partial void LogLoaded(ILogger logger, int count, double seconds);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to load {Target}")]
    private static partial void LogLoadFailed(ILogger logger, Exception exception, string? target);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File watching unavailable; falling back to rescans")]
    private static partial void LogWatchFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Applying file changes failed; will rescan")]
    private static partial void LogRefreshFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Re-evaluating the solution after a project change failed")]
    private static partial void LogReloadFailed(ILogger logger, Exception exception);
}
