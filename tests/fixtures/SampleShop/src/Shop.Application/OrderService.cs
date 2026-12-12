using MediatR;
using Shop.Application.Orders;
using Shop.Domain.Orders;
using Shop.Domain.Pricing;

namespace Shop.Application;

public interface IOrderService
{
    /// <summary>Validates, reserves stock for, and stores a new order.</summary>
    Task<Order> PlaceAsync(OrderRequest request, CancellationToken ct = default);

    Task<Order?> GetAsync(Guid id, CancellationToken ct = default);
}

public sealed class OrderService(
    IOrderRepository repository,
    IOrderValidator validator,
    IInventoryClient inventory,
    IPublisher publisher) : IOrderService
{
    public async Task<Order> PlaceAsync(OrderRequest request, CancellationToken ct = default)
    {
        var errors = validator.Validate(request);
        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join(" ", errors));

        foreach (var line in request.Lines)
        {
            if (!await inventory.ReserveAsync(line.Sku, line.Quantity, ct))
                throw new InvalidOperationException($"Out of stock: {line.Sku}");
        }

        var order = new Order { CustomerId = request.CustomerId, DiscountCode = request.DiscountCode };
        order.Lines.AddRange(request.Lines);
        _ = DiscountPolicies.FromCode(order.DiscountCode).Apply(order.Subtotal);
        order.MarkPlaced();
        await repository.AddAsync(order, ct);
        await publisher.Publish(new OrderPlaced(order.Id, order.CustomerId), ct);
        return order;
    }

    public Task<Order?> GetAsync(Guid id, CancellationToken ct = default) => repository.FindAsync(id, ct);
}
