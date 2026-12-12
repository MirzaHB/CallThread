using MediatR;

namespace Shop.Application.Returns;

public sealed record ReturnApprovedDomainEvent(Guid ReturnId, Guid OrderId) : INotification;

public sealed record ReturnCancelledDomainEvent(Guid ReturnId) : INotification;

public sealed class RefundOnReturnApprovedHandler : INotificationHandler<ReturnApprovedDomainEvent>
{
    public Task Handle(ReturnApprovedDomainEvent notification, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class ReturnCancelledHandler : INotificationHandler<ReturnCancelledDomainEvent>
{
    public Task Handle(ReturnCancelledDomainEvent notification, CancellationToken cancellationToken) => Task.CompletedTask;
}
