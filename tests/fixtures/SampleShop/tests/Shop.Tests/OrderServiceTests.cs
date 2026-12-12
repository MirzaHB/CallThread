using MediatR;
using Shop.Application;
using Shop.Domain.Orders;
using Shop.Infrastructure;

namespace Shop.Tests;

public sealed class OrderServiceTests
{
    private sealed class AlwaysInStock : IInventoryClient
    {
        public Task<bool> ReserveAsync(string sku, int quantity, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class NoOpPublisher : IPublisher
    {
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    public async Task PlaceAsync_StoresOrder()
    {
        var service = new OrderService(new InMemoryOrderRepository(), new OrderValidator(), new AlwaysInStock(), new NoOpPublisher());
        var order = await service.PlaceAsync(new OrderRequest("c1", [new OrderLine("A", 1, 1m)], null));
        if (order.Status != OrderStatus.Placed) throw new InvalidOperationException();
    }
}
