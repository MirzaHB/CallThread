using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shop.Application.Orders;
using Shop.Domain.Orders;

namespace Shop.Application;

public static class DependencyInjection
{
    /// <summary>Registers the application layer: services, validators and message handlers.</summary>
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddScoped<IOrderService, OrderService>();
        services.AddScoped<IOrderValidator, OrderValidator>();
        services.TryAddSingleton(typeof(IRepository<>), typeof(InMemoryRepository<>));
        services.AddSingleton<IClock>(_ => new SystemClock());
        services.AddMessageHandlers();
        return services;
    }

    private static IServiceCollection AddMessageHandlers(this IServiceCollection services)
    {
        services.AddTransient<IRequestHandler<PlaceOrderCommand, Guid>, PlaceOrderHandler>();
        services.TryAddEnumerable(ServiceDescriptor.Transient<INotificationHandler<OrderPlaced>, OrderPlacedEmailHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Transient<INotificationHandler<OrderPlaced>, OrderPlacedAuditHandler>());
        return services;
    }
}
