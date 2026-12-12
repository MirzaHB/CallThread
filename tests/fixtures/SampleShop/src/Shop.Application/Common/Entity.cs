using MediatR;

namespace Shop.Application.Common;

/// <summary>Base for aggregates that raise domain events, dispatched when the aggregate is saved.</summary>
public abstract class Entity
{
    private readonly List<INotification> _domainEvents = [];

    public IReadOnlyList<INotification> DomainEvents => _domainEvents;

    protected void AddDomainEvent(INotification domainEvent) => _domainEvents.Add(domainEvent);

    public void ClearDomainEvents() => _domainEvents.Clear();
}

public static class MediatorExtensions
{
    /// <summary>Publishes and clears the pending domain events of <paramref name="entities"/>.</summary>
    public static async Task DispatchDomainEventsAsync(this IPublisher publisher, IEnumerable<Entity> entities, CancellationToken cancellationToken)
    {
        var tracked = entities.ToList();
        var events = tracked.SelectMany(e => e.DomainEvents).ToList();
        tracked.ForEach(e => e.ClearDomainEvents());
        foreach (var domainEvent in events)
        {
            await publisher.Publish(domainEvent, cancellationToken);
        }
    }
}
