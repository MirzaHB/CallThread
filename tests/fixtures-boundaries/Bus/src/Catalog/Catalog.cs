using Bus.EventBus;

namespace Bus.Catalog;

public record OrderPaidIntegrationEvent(int OrderId) : IntegrationEvent;

public class OrderPaidIntegrationEventHandler(IEventBus eventBus) : IIntegrationEventHandler<OrderPaidIntegrationEvent>
{
    public Task Handle(OrderPaidIntegrationEvent @event)
    {
        // Published through the base type: only events created in this service go out here.
        IntegrationEvent reserved = new StockReservedIntegrationEvent(@event.OrderId);
        return eventBus.PublishAsync(reserved);
    }
}

public static class CatalogSetup
{
    public static void AddCatalogBus(IEventBusBuilder bus)
        => bus.AddSubscription<OrderPaidIntegrationEvent, OrderPaidIntegrationEventHandler>();
}

public record StockReservedIntegrationEvent(int OrderId) : IntegrationEvent;
