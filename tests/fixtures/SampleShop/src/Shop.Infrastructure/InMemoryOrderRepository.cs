using System.Collections.Concurrent;
using Shop.Domain.Orders;

namespace Shop.Infrastructure;

public sealed class InMemoryOrderRepository : IOrderRepository
{
    private readonly ConcurrentDictionary<Guid, Order> _orders = new();

    public Task<Order?> FindAsync(Guid id, CancellationToken ct = default)
        => Task.FromResult(_orders.TryGetValue(id, out var order) ? order : null);

    public Task AddAsync(Order order, CancellationToken ct = default)
    {
        _orders[order.Id] = order;
        return Task.CompletedTask;
    }
}
