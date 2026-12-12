namespace Shop.Domain.Orders;

public enum OrderStatus { Pending, Placed, Cancelled }

public sealed partial class Order
{
    public OrderStatus Status { get; private set; } = OrderStatus.Pending;

    public void MarkPlaced() => Status = OrderStatus.Placed;

    public void Cancel(string reason) => Status = OrderStatus.Cancelled;
}
