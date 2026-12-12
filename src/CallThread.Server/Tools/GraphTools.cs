using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class GraphTools(CodeQueries queries)
{
    [McpServerTool(Name = "type_hierarchy", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Base chain, interfaces and derived tree of a type; for a member, what it overrides/implements and what overrides it.")]
    public Task<string> TypeHierarchy(
        [Description("Name (OrderService.PlaceAsync) or id from another tool.")] string symbol,
        [Description("both, up or down.")] string direction = "both",
        CancellationToken cancellationToken = default)
        => queries.TypeHierarchyAsync(symbol, direction, cancellationToken);

    [McpServerTool(Name = "callers", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Call tree of who calls a method/property, several levels up, including calls through interfaces.")]
    public Task<string> Callers(
        [Description("Name (OrderService.PlaceAsync) or id from another tool.")] string symbol,
        int depth = 2,
        bool includeTests = false,
        int limit = 60,
        CancellationToken cancellationToken = default)
        => queries.CallersAsync(symbol, depth, includeTests, limit, cancellationToken);

    [McpServerTool(Name = "callees", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Call tree of what a method calls, several levels down; interface calls show their implementations.")]
    public Task<string> Callees(
        [Description("Name (OrderService.PlaceAsync) or id from another tool.")] string symbol,
        int depth = 2,
        [Description("Also show framework/library calls.")] bool includeExternal = false,
        int limit = 60,
        CancellationToken cancellationToken = default)
        => queries.CalleesAsync(symbol, depth, includeExternal, limit, cancellationToken);
}
