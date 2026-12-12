using Shop.Application.Common;

namespace Shop.Application.Returns;

public sealed class ReturnRequest(Guid id, Guid orderId) : Entity
{
    public Guid Id { get; } = id;

    public Guid OrderId { get; } = orderId;

    public bool Approved { get; private set; }

    public bool Cancelled { get; private set; }

    public void Approve()
    {
        Approved = true;
        AddDomainEvent(new ReturnApprovedDomainEvent(Id, OrderId));
    }

    public void Cancel()
    {
        Cancelled = true;
        AddDomainEvent(new ReturnCancelledDomainEvent(Id));
    }
}

public interface IReturnRepository
{
    Task<ReturnRequest?> FindAsync(Guid id, CancellationToken cancellationToken);

    Task SaveAsync(ReturnRequest request, CancellationToken cancellationToken);
}
