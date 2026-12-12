using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class FrameworkDiTools(CodeQueries queries)
{
    [McpServerTool(Name = "di_registrations", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("What is IFoo wired to? DI registrations (also inside extension methods): implementation, lifetime, and which constructors take it. Use instead of grep for AddScoped/AddSingleton.")]
    public Task<string> DiRegistrations(
        [Description("Service type to resolve; omit to list all.")] string? service = null,
        [Description("Only this project.")] string? project = null,
        int limit = 200,
        CancellationToken cancellationToken = default)
        => queries.DiRegistrationsAsync(service, project, limit, cancellationToken);

    [McpMeta("anthropic/alwaysLoad", true)]
    [McpServerTool(Name = "message_handlers", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Who handles this message? MediatR requests/notifications and message-bus integration events (handlers in every service, matched by name): handlers and where each is sent or published. Use instead of grep for IRequestHandler or AddSubscription.")]
    public Task<string> MessageHandlers(
        [Description("Message, event or handler type; omit to list all.")] string? message = null,
        int limit = 100,
        CancellationToken cancellationToken = default)
        => queries.MessageHandlersAsync(message, limit, cancellationToken);
}
