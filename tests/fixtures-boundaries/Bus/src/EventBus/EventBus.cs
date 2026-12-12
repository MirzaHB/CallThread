namespace Bus.EventBus;

/// <summary>Base of every integration event (routed by type name, like eShop's RabbitMQ bus).</summary>
public record IntegrationEvent
{
    public Guid Id { get; } = Guid.NewGuid();
}

public interface IIntegrationEventHandler<in TIntegrationEvent> where TIntegrationEvent : IntegrationEvent
{
    Task Handle(TIntegrationEvent @event);
}

public interface IEventBus
{
    Task PublishAsync(IntegrationEvent @event);
}

public interface IEventBusBuilder
{
}

public static class EventBusBuilderExtensions
{
    public static IEventBusBuilder AddSubscription<T, TH>(this IEventBusBuilder builder)
        where T : IntegrationEvent
        where TH : class, IIntegrationEventHandler<T>
        => builder;
}
