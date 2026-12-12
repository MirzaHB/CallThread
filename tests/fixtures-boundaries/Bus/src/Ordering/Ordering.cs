using Bus.EventBus;

namespace Bus.Ordering;

// Each service declares its own copy of the event; the bus matches them by name.
public record OrderPaidIntegrationEvent(int OrderId) : IntegrationEvent;

public record OrderShippedIntegrationEvent(int OrderId) : IntegrationEvent;

public record OrderCancelledIntegrationEvent(int OrderId) : IntegrationEvent;

public class PaymentService(IEventBus eventBus)
{
    public async Task MarkPaidAsync(int orderId)
    {
        var paid = new OrderPaidIntegrationEvent(orderId);
        await eventBus.PublishAsync(paid);
    }

    public Task ShipAsync(int orderId)
    {
        IntegrationEvent evt = new OrderShippedIntegrationEvent(orderId);
        return PublishThroughBaseAsync(evt);
    }

    public Task CancelAsync(int orderId) => eventBus.PublishAsync(new OrderCancelledIntegrationEvent(orderId));

    private Task PublishThroughBaseAsync(IntegrationEvent evt) => eventBus.PublishAsync(evt);
}
