using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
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
/// Owns the MSBuildWorkspace: finds the solution, loads it once in the background and hands
/// out the immutable <see cref="Solution"/> snapshot to queries.
/// </summary>
public sealed partial class WorkspaceHost : IDisposable
{
    private readonly WorkspaceOptions _options;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly ConcurrentQueue<string> _loadMessages = new();
    private readonly ConcurrentDictionary<string, byte> _projectsSeen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stopwatch _loadTimer = new();

    private MSBuildWorkspace? _workspace;
    private Task<Solution>? _loadTask;
    private string? _error;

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
            var task = _loadTask;
            if (_error is not null && (task is null || task.IsFaulted)) return WorkspaceState.Failed;
            if (task is null) return WorkspaceState.NotStarted;
            if (task.IsCompletedSuccessfully) return WorkspaceState.Ready;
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

    /// <summary>Starts loading in the background if it hasn't started yet. Safe to call repeatedly.</summary>
    public void StartLoading()
    {
        if (TargetPath is null) return;
        lock (_gate)
        {
            _loadTask ??= Task.Run(LoadAsync);
        }
    }

    /// <summary>
    /// Returns the loaded solution, waiting up to <see cref="WorkspaceOptions.LoadWaitTimeout"/>
    /// for a load in progress.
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
            return await task.WaitAsync(_options.LoadWaitTimeout, cancellationToken).ConfigureAwait(false);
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
    }

    private async Task<Solution> LoadAsync()
    {
        _loadTimer.Start();
        try
        {
            _workspace = MSBuildWorkspace.Create();
            using var failedHandler = _workspace.RegisterWorkspaceFailedHandler(e =>
            {
                var message = e.Diagnostic.Message.Replace(RootDirectory + Path.DirectorySeparatorChar, "", StringComparison.Ordinal);
                _loadMessages.Enqueue($"{e.Diagnostic.Kind}: {message}");
                LogWorkspaceDiagnostic(_logger, e.Diagnostic.Message);
            });

            var progress = new Progress<ProjectLoadProgress>(p => _projectsSeen.TryAdd(p.FilePath, 0));
            LogLoading(_logger, TargetPath);

            Solution solution;
            if (TargetPath!.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                var project = await _workspace.OpenProjectAsync(TargetPath, progress).ConfigureAwait(false);
                solution = project.Solution;
            }
            else
            {
                solution = await _workspace.OpenSolutionAsync(TargetPath, progress).ConfigureAwait(false);
            }

            LogLoaded(_logger, solution.ProjectIds.Count, _loadTimer.Elapsed.TotalSeconds);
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

    public void Dispose() => _workspace?.Dispose();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workspace: {Message}")]
    private static partial void LogWorkspaceDiagnostic(ILogger logger, string message);

    [LoggerMessage(Level = LogLevel.Information, Message = "Loading {Target}")]
    private static partial void LogLoading(ILogger logger, string? target);

    [LoggerMessage(Level = LogLevel.Information, Message = "Loaded {Count} projects in {Seconds:F1}s")]
    private static partial void LogLoaded(ILogger logger, int count, double seconds);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to load {Target}")]
    private static partial void LogLoadFailed(ILogger logger, Exception exception, string? target);
}
