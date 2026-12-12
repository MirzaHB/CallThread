using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class FrameworkDiTools(CodeQueries queries)
{
    [McpServerTool(Name = "di_registrations", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Dependency injection (IServiceCollection) registrations found in the code: AddScoped/AddSingleton/AddTransient, TryAdd*, " +
        "open generics, factories, AddHostedService, AddHttpClient, AddDbContext, options, including those inside extension methods like AddApplication() (shown with 'via'). " +
        "Without arguments: every registration grouped by file. With service: which concrete class(es) the interface resolves to, with lifetime, " +
        "and which constructors take it. Use to answer 'what actually runs when code calls IFoo'.")]
    public Task<string> DiRegistrations(
        [Description("Service type to look up: simple name (IOrderService), qualified name or an exact id printed by another tool. Omit to list everything.")] string? service = null,
        [Description("Only list registrations made in this project (display name, e.g. Shop.Api).")] string? project = null,
        [Description("Maximum registrations to list.")] int limit = 200,
        CancellationToken cancellationToken = default)
        => queries.DiRegistrationsAsync(service, project, limit, cancellationToken);

    [McpServerTool(Name = "message_handlers", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("MediatR-style messaging (IRequestHandler, INotificationHandler, IStreamRequestHandler; ISender.Send / IPublisher.Publish). " +
        "Lists each request/notification with the handler(s) that process it and every place it is sent or published. " +
        "Use to follow code across mediator.Send(...) boundaries, which plain references can't.")]
    public Task<string> MessageHandlers(
        [Description("Message type (PlaceOrderCommand) or handler type to look up. Omit to list all messages.")] string? message = null,
        [Description("Maximum messages to list.")] int limit = 100,
        CancellationToken cancellationToken = default)
        => queries.MessageHandlersAsync(message, limit, cancellationToken);
}
