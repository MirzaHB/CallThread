using System.Collections.Concurrent;

namespace Shop.Application;

/// <summary>Generic append-only store used for side records (audit, outbox...).</summary>
public interface IRepository<T>
{
    Task AddAsync(T item, CancellationToken ct = default);
}

public sealed class InMemoryRepository<T> : IRepository<T>
{
    private readonly ConcurrentQueue<T> _items = new();

    public Task AddAsync(T item, CancellationToken ct = default)
    {
        _items.Enqueue(item);
        return Task.CompletedTask;
    }
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
