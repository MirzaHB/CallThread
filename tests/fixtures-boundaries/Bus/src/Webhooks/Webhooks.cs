using Bus.EventBus;

namespace Bus.Webhooks;

public record OrderPaidIntegrationEvent(int OrderId) : IntegrationEvent;

public record OrderShippedIntegrationEvent(int OrderId) : IntegrationEvent;

public class OrderPaidIntegrationEventHandler(WebhookSender sender) : IIntegrationEventHandler<OrderPaidIntegrationEvent>
{
    public Task Handle(OrderPaidIntegrationEvent @event) => sender.SendAsync("paid", @event.OrderId);
}

public class OrderShippedIntegrationEventHandler(WebhookSender sender) : IIntegrationEventHandler<OrderShippedIntegrationEvent>
{
    public Task Handle(OrderShippedIntegrationEvent @event) => sender.SendAsync("shipped", @event.OrderId);
}

public class WebhookSender
{
    public Task SendAsync(string kind, int orderId) => Task.CompletedTask;
}

public static class WebhooksSetup
{
    public static void AddWebhooksBus(IEventBusBuilder bus)
    {
        bus.AddSubscription<OrderPaidIntegrationEvent, OrderPaidIntegrationEventHandler>();
        bus.AddSubscription<OrderShippedIntegrationEvent, OrderShippedIntegrationEventHandler>();
    }
}
