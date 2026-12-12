using MediatR;
using Shop.Application.Orders;
using Shop.Domain.Orders;

namespace Shop.Api;

public sealed class RecurringOrderJob(IServiceScopeFactory scopes) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var scope = scopes.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        await sender.Send(new PlaceOrderCommand(new OrderRequest("subscriber-1", [new OrderLine("COFFEE", 1, 12m)], "LOYAL")), stoppingToken);
    }
}
