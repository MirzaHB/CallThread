using CallThread.Core.Queries;
using CallThread.Core.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CallThread.Server;

/// <summary>
/// Starts loading the solution as soon as the server starts, without delaying the MCP handshake, then compiles
/// it in the background so the first question doesn't wait. Repeats that after a full re-evaluation, but not
/// after file edits, which are cheap to bind on demand.
/// </summary>
internal sealed partial class WorkspaceWarmup(WorkspaceHost host, CodeQueries queries, ServerOptions options, ILogger<WorkspaceWarmup> logger)
    : IHostedService, IDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _gate = new();
    private ProjectId? _warmed;
    private Task _warmUp = Task.CompletedTask;

    /// <summary>The latest warm-up; completes (never fails) when it is done.</summary>
    public Task Current
    {
        get
        {
            lock (_gate) return _warmUp;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.WarmUp) host.SnapshotChanged += OnSnapshotChanged;
        host.StartLoading();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        host.SnapshotChanged -= OnSnapshotChanged;
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _warmUp.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private void OnSnapshotChanged(object? sender, EventArgs e)
    {
        // Edits keep the project ids; an MSBuild evaluation creates new ones.
        var project = host.CurrentSolution?.ProjectIds is [var first, ..] ? first : null;
        lock (_gate)
        {
            if (project is null || project == _warmed || _stopping.IsCancellationRequested) return;
            _warmed = project;
            var previous = _warmUp;
            _warmUp = Task.Run(() => RunAsync(previous));
        }
    }

    private async Task RunAsync(Task previous)
    {
        await previous.ConfigureAwait(false);
        var started = TimeProvider.System.GetTimestamp();
        try
        {
            await queries.WarmUpAsync(_stopping.Token).ConfigureAwait(false);
            var seconds = TimeProvider.System.GetElapsedTime(started).TotalSeconds;
            LogWarm(logger, seconds);
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
#pragma warning disable CA1031 // Only a head start: queries do the same work themselves and report their own errors.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogFailed(logger, e);
        }
    }

    public void Dispose() => _stopping.Dispose();

    [LoggerMessage(Level = LogLevel.Information, Message = "Warmed up in {Seconds:F1}s")]
    private static partial void LogWarm(ILogger logger, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Warm-up failed; the first queries will be slower")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
