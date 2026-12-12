using MediatR;
using Shop.Domain.Orders;

namespace Shop.Application.Orders;

/// <summary>Places an order and returns its id.</summary>
public sealed record PlaceOrderCommand(OrderRequest Request) : IRequest<Guid>;

public sealed class PlaceOrderHandler(IOrderService orders) : IRequestHandler<PlaceOrderCommand, Guid>
{
    public async Task<Guid> Handle(PlaceOrderCommand command, CancellationToken cancellationToken)
    {
        var order = await orders.PlaceAsync(command.Request, cancellationToken);
        return order.Id;
    }
}
