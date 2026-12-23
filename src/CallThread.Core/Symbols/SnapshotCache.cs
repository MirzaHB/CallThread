using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace CallThread.Core.Symbols;

/// <summary>
/// One value per solution snapshot, built on first use and shared by concurrent callers. A failed build is
/// not kept: the next caller builds again.
/// </summary>
internal sealed class SnapshotCache<T>
{
    private readonly ConditionalWeakTable<Solution, Task<T>> _tasks = new();

    /// <summary>Builds without the caller's token, so one cancelled call doesn't fail the others.</summary>
    public async Task<T> GetAsync(Solution solution, Func<Task<T>> build, CancellationToken ct)
    {
        var task = _tasks.GetValue(solution, _ => Task.Run(() => StorageRetry.RunAsync(build), CancellationToken.None));
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch when (task.IsFaulted)
        {
            if (_tasks.TryGetValue(solution, out var current) && current == task) _tasks.Remove(solution);
            throw;
        }
    }
}

/// <summary>
/// Roslyn keeps an on-disk cache of its own and sometimes throws "database table is locked" from it when
/// queries run in parallel. Nothing is wrong with the solution, so the query is simply run again.
/// </summary>
internal static class StorageRetry
{
    private const int Attempts = 5;

    public static async Task<T> RunAsync<T>(Func<Task<T>> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (Exception e) when (attempt < Attempts && IsStorageError(e))
            {
                await Task.Delay(20 * attempt).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The exception type is internal to Roslyn, so it is recognised by name.</summary>
    internal static bool IsStorageError(Exception e)
        => e.GetType().FullName?.StartsWith("Microsoft.CodeAnalysis.SQLite.", StringComparison.Ordinal) == true
            || (e is AggregateException many && many.InnerExceptions.Any(IsStorageError))
            || (e.InnerException is { } inner && IsStorageError(inner));
}
