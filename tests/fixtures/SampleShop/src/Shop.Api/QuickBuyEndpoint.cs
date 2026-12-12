using Shop.Application;
using Shop.Domain.Orders;

namespace Shop.Api;

public static class QuickBuyEndpoint
{
    public static async Task<IResult> Handle(string customerId, string sku, IOrderService orders, CancellationToken ct)
    {
        var order = await orders.PlaceAsync(new OrderRequest(customerId, [new OrderLine(sku, 1, 9.99m)], null), ct);
        return Results.Ok(order.Id);
    }
}
