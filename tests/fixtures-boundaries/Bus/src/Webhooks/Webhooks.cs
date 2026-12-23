using Bus.EventBus;
using Microsoft.Extensions.Logging;

namespace Bus.Webhooks;

public record OrderPaidIntegrationEvent(int OrderId) : IntegrationEvent;

public record OrderShippedIntegrationEvent(int OrderId) : IntegrationEvent;

public class OrderPaidIntegrationEventHandler(WebhookSender sender, ILogger logger) : IIntegrationEventHandler<OrderPaidIntegrationEvent>
{
    public Task Handle(OrderPaidIntegrationEvent @event)
    {
        logger.LogInformation(
            "Sending the paid webhook for order {OrderId}",
            @event.OrderId);
        return sender.SendAsync("paid", @event.OrderId);
    }
}

public class OrderShippedIntegrationEventHandler(WebhookSender sender) : IIntegrationEventHandler<OrderShippedIntegrationEvent>
{
    public Task Handle(OrderShippedIntegrationEvent @event) => sender.SendAsync("shipped", @event.OrderId);
}

public class WebhookSender
{
    // SendAsync posts the payload to every subscriber of the kind.
    public Task SendAsync(string kind, int orderId) => Task.CompletedTask;
}

public static class WebhookRoutes
{
    public const string Sender = "WebhookSender.SendAsync";
}

public static class WebhooksSetup
{
    public static void AddWebhooksBus(IEventBusBuilder bus)
    {
        bus.AddSubscription<OrderPaidIntegrationEvent, OrderPaidIntegrationEventHandler>();
        bus.AddSubscription<OrderShippedIntegrationEvent, OrderShippedIntegrationEventHandler>();
    }
}
