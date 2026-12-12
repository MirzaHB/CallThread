using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class FrameworkDiTools(CodeQueries queries)
{
    [McpServerTool(Name = "di_registrations", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("DI (IServiceCollection) registrations, including inside extension methods. With service: what it resolves to, lifetime, and which constructors take it.")]
    public Task<string> DiRegistrations(
        [Description("Service type to resolve; omit to list all.")] string? service = null,
        [Description("Only this project.")] string? project = null,
        int limit = 200,
        CancellationToken cancellationToken = default)
        => queries.DiRegistrationsAsync(service, project, limit, cancellationToken);

    [McpServerTool(Name = "message_handlers", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("MediatR-style messages: handler(s) for each request/notification and where it is sent or published.")]
    public Task<string> MessageHandlers(
        [Description("Message or handler type; omit to list all.")] string? message = null,
        int limit = 100,
        CancellationToken cancellationToken = default)
        => queries.MessageHandlersAsync(message, limit, cancellationToken);
}
