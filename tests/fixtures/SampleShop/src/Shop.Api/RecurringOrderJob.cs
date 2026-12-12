using Shop.Application;
using Shop.Domain.Orders;

namespace Shop.Api;

public sealed class RecurringOrderJob(IServiceScopeFactory scopes) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var scope = scopes.CreateScope();
        var orders = scope.ServiceProvider.GetRequiredService<IOrderService>();
        await orders.PlaceAsync(new OrderRequest("subscriber-1", [new OrderLine("COFFEE", 1, 12m)], "LOYAL"), stoppingToken);
    }
}
