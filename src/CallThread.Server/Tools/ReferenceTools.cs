using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class ReferenceTools(CodeQueries queries)
{
    [McpServerTool(Name = "find_references", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Finds every place a type or member is used, compiler-accurate (no false matches from same-named text). " +
        "Results are grouped by project and file, each with its line and enclosing member (e.g. OrdersController.Create). " +
        "Calls made through an interface or base member are included and marked '(via IFoo.Bar)'. Test projects are collapsed unless includeTests=true. " +
        "When a result is too wide it lists every project's count first, then details for the largest projects, and names the ones cut. " +
        "Use this instead of grep for 'who calls/uses X'.")]
    public Task<string> FindReferences(
        [Description("Symbol: simple name (PlaceAsync), qualified name (OrderService.PlaceAsync) or an exact id printed by another tool (M:Shop.OrderService.PlaceAsync(...)).")] string symbol,
        [Description("List references inside test projects instead of only counting them.")] bool includeTests = false,
        [Description("Only show references in this project (display name, e.g. Shop.Api).")] string? project = null,
        [Description("Append the trimmed source line of each reference.")] bool showCode = false,
        [Description("Maximum reference lines to list.")] int limit = 200,
        [Description("One line per file with just the line numbers (src/A.cs: 12, 40, 77). Use for widely used symbols.")] bool compact = false,
        CancellationToken cancellationToken = default)
        => queries.FindReferencesAsync(symbol, includeTests, project, showCode, limit, compact, cancellationToken);

    [McpServerTool(Name = "find_implementations", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("For an interface: the classes implementing it (including indirectly). For an interface member: the implementing members. " +
        "For an abstract/virtual member: its overrides. For a class: all derived classes. " +
        "Results are grouped by folder with short names (Name.cs:line means the type named like its file). " +
        "Use to go from an abstraction to the concrete code that runs.")]
    public Task<string> FindImplementations(
        [Description("Symbol: simple name, qualified name (DiscountPolicy.Apply) or an exact id printed by another tool.")] string symbol,
        CancellationToken cancellationToken = default)
        => queries.FindImplementationsAsync(symbol, cancellationToken);
}
