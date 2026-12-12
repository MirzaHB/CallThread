using MediatR;

namespace Shop.Application.Orders;

/// <summary>Raised after an order has been stored.</summary>
public sealed record OrderPlaced(Guid OrderId, string CustomerId) : INotification;

public sealed class OrderPlacedEmailHandler : INotificationHandler<OrderPlaced>
{
    public Task Handle(OrderPlaced notification, CancellationToken cancellationToken)
        => Task.CompletedTask; // would send a confirmation email
}

public sealed class OrderPlacedAuditHandler(IRepository<AuditEntry> audit) : INotificationHandler<OrderPlaced>
{
    public Task Handle(OrderPlaced notification, CancellationToken cancellationToken)
        => audit.AddAsync(new AuditEntry($"Order {notification.OrderId} placed by {notification.CustomerId}"), cancellationToken);
}

public sealed record AuditEntry(string Message);
