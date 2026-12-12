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

    public async Task PlaceAsync_StoresOrder()
    {
        var service = new OrderService(new InMemoryOrderRepository(), new OrderValidator(), new AlwaysInStock());
        var order = await service.PlaceAsync(new OrderRequest("c1", [new OrderLine("A", 1, 1m)], null));
        if (order.Status != OrderStatus.Placed) throw new InvalidOperationException();
    }
}
