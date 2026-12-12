using Bus.EventBus;

namespace Bus.Catalog;

public record OrderPaidIntegrationEvent(int OrderId) : IntegrationEvent;

public class OrderPaidIntegrationEventHandler : IIntegrationEventHandler<OrderPaidIntegrationEvent>
{
    public Task Handle(OrderPaidIntegrationEvent @event) => Task.CompletedTask;
}

public static class CatalogSetup
{
    public static void AddCatalogBus(IEventBusBuilder bus)
        => bus.AddSubscription<OrderPaidIntegrationEvent, OrderPaidIntegrationEventHandler>();
}
