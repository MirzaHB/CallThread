using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class GraphTools(CodeQueries queries)
{
    [McpServerTool(Name = "type_hierarchy", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Inheritance around a type or member. For a type: its base class chain, all interfaces (inherited ones say where they come from), " +
        "and every derived/implementing type as a tree. For a method/property: what it overrides or implements, and what overrides or implements it. " +
        "Use to understand class hierarchies without opening files.")]
    public Task<string> TypeHierarchy(
        [Description("Type or member: simple name, qualified name (DiscountPolicy.Apply) or an exact id printed by another tool.")] string symbol,
        [Description("both (default), up (bases/interfaces/what it overrides) or down (derived types/overrides).")] string direction = "both",
        CancellationToken cancellationToken = default)
        => queries.TypeHierarchyAsync(symbol, direction, cancellationToken);

    [McpServerTool(Name = "callers", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Call tree of who calls a method, constructor or property, several levels up (callers of callers). " +
        "Includes calls made through an interface or base member it implements/overrides (marked 'via IFoo.Bar'). " +
        "Each line is 'Type.Member  path:line' of the call site. Use to see how execution reaches a piece of code, e.g. which endpoints end up calling it.")]
    public Task<string> Callers(
        [Description("Method/constructor/property: simple name, qualified name (OrderService.PlaceAsync) or an exact id printed by another tool.")] string symbol,
        [Description("Levels of callers to follow (1-6).")] int depth = 2,
        [Description("Include callers in test projects instead of only counting them.")] bool includeTests = false,
        [Description("Maximum nodes in the tree.")] int limit = 60,
        CancellationToken cancellationToken = default)
        => queries.CallersAsync(symbol, depth, includeTests, limit, cancellationToken);

    [McpServerTool(Name = "callees", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Call tree of what a method, constructor or property calls, in source order, several levels down. " +
        "Calls on interfaces or virtual members show the concrete implementations in the solution ('⇒ HttpInventoryClient'), " +
        "and the tree follows the implementation when there is exactly one. Framework/library calls are hidden unless includeExternal=true. " +
        "Use to understand what a feature does end to end without reading every file.")]
    public Task<string> Callees(
        [Description("Method/constructor/property: simple name, qualified name (OrdersController.Create) or an exact id printed by another tool.")] string symbol,
        [Description("Levels of calls to follow (1-6).")] int depth = 2,
        [Description("Also list calls into framework/library code (as leaves).")] bool includeExternal = false,
        [Description("Maximum nodes in the tree.")] int limit = 60,
        CancellationToken cancellationToken = default)
        => queries.CalleesAsync(symbol, depth, includeExternal, limit, cancellationToken);
}
