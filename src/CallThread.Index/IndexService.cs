using CallThread.Core.Symbols;
using CallThread.Core.Workspace;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CallThread.Index;

/// <summary>
/// Keeps the index in step with the workspace: after the initial load and after every new
/// snapshot (file edits, re-evaluation) it runs an incremental pass in the background, debounced
/// and one at a time. Queries never wait for it. Disables itself if the index can't be written.
/// </summary>
public sealed partial class IndexService : IHostedService, IDisposable
{
    private readonly WorkspaceHost _host;
    private readonly IndexBuilder _builder;
    private readonly IndexOptions _options;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _stopping = new();
    private Task? _loop;
    private int _pending;

    public IndexService(WorkspaceHost host, IndexBuilder builder, IndexOptions options, ILogger<IndexService>? logger = null)
    {
        _host = host;
        _builder = builder;
        _options = options;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>False after a write failure (read-only folder, disk full...).</summary>
    public bool Enabled { get; private set; } = true;

    /// <summary>Result of the most recent pass, for diagnostics and tests.</summary>
    public IndexBuildResult? LastResult { get; private set; }

    /// <summary>Number of passes completed; tests poll this.</summary>
    public int Passes { get; private set; }

    /// <summary>
    /// Work each pass waits for first, so indexing (which only helps the next start) doesn't compete with
    /// getting ready to answer questions now. Must not throw.
    /// </summary>
    public Func<Task>? RunAfter { get; init; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _host.SnapshotChanged += OnSnapshotChanged;
        _loop = Task.Run(LoopAsync, CancellationToken.None);
        if (_host.CurrentSolution is not null) Request();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _host.SnapshotChanged -= OnSnapshotChanged;
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }
        }
    }

    private void OnSnapshotChanged(object? sender, EventArgs e) => Request();

    private void Request()
    {
        if (Interlocked.Exchange(ref _pending, 1) == 0)
            _signal.Release();
    }

    private async Task LoopAsync()
    {
        var ct = _stopping.Token;
        while (Enabled && !ct.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(ct).ConfigureAwait(false);
                // Debounce: let a burst of edits settle into one pass.
                await Task.Delay(_options.Debounce, ct).ConfigureAwait(false);
                if (RunAfter is not null) await RunAfter().WaitAsync(ct).ConfigureAwait(false);
                Interlocked.Exchange(ref _pending, 0);

                if (_host.CurrentSolution is not { } solution) continue;
                var result = await _builder.BuildAsync(new SolutionView(solution, _host.RootDirectory), ct).ConfigureAwait(false);
                LastResult = result;
                Passes++;
                LogBuilt(_logger, result.FilesIndexed, result.FilesUnchanged, result.FilesRemoved, result.Elapsed.TotalMilliseconds);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException)
            {
                Enabled = false;
                LogDisabled(_logger, _builder.Store.Path, e.Message);
            }
#pragma warning disable CA1031 // A failed pass (e.g. a Roslyn error on odd code) must not stop indexing for good.
            catch (Exception e)
#pragma warning restore CA1031
            {
                LogPassFailed(_logger, e);
            }
        }
    }

    public void Dispose()
    {
        _host.SnapshotChanged -= OnSnapshotChanged;
        _stopping.Cancel();
        _stopping.Dispose();
        _signal.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Index updated: {Indexed} files indexed, {Unchanged} unchanged, {Removed} removed in {Ms:F0} ms")]
    private static partial void LogBuilt(ILogger logger, int indexed, int unchanged, int removed, double ms);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Index disabled: cannot write {Path} ({Reason})")]
    private static partial void LogDisabled(ILogger logger, string path, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Index pass failed; will retry on the next change")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}
