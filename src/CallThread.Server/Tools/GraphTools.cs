using System.ComponentModel;
using CallThread.Core.Queries;
using ModelContextProtocol.Server;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class GraphTools(CodeQueries queries)
{
    [McpServerTool(Name = "type_hierarchy", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("What does X inherit, and what derives from it? Base chain, interfaces and derived tree; for a member, what it overrides/implements and its overrides.")]
    public Task<string> TypeHierarchy(
        [Description("Name (OrderService.PlaceAsync) or id from another tool.")] string symbol,
        [Description("both, up or down.")] string direction = "both",
        CancellationToken cancellationToken = default)
        => queries.TypeHierarchyAsync(symbol, direction, cancellationToken);

    [McpMeta("anthropic/alwaysLoad", true)]
    [McpServerTool(Name = "callers", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Who calls X? Caller tree several levels up, including calls through interfaces. Use instead of grep for a method name.")]
    public Task<string> Callers(
        [Description("Name (OrderService.PlaceAsync) or id from another tool.")] string symbol,
        int depth = 2,
        bool includeTests = false,
        int limit = 60,
        CancellationToken cancellationToken = default)
        => queries.CallersAsync(symbol, depth, includeTests, limit, cancellationToken);

    [McpServerTool(Name = "callees", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("What does X call? Callee tree several levels down; interface calls show their implementations. Use instead of reading method bodies.")]
    public Task<string> Callees(
        [Description("Name (OrderService.PlaceAsync) or id from another tool.")] string symbol,
        int depth = 2,
        [Description("Also show framework/library calls.")] bool includeExternal = false,
        int limit = 60,
        CancellationToken cancellationToken = default)
        => queries.CalleesAsync(symbol, depth, includeExternal, limit, cancellationToken);
}
