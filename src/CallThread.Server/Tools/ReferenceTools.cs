using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class ReferenceTools(CodeQueries queries)
{
    [McpMeta("anthropic/alwaysLoad", true)]
    [McpServerTool(Name = "find_references", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Who uses X? Every usage of a type or member by file and enclosing member, including via interfaces/base members; for an event, its += subscribers and handlers first. Use instead of grep for a symbol name.")]
    public Task<string> FindReferences(
        [Description("Name (OrderService.PlaceAsync) or id from another tool.")] string symbol,
        bool includeTests = false,
        [Description("Only this project.")] string? project = null,
        [Description("Append each reference's source line.")] bool showCode = false,
        int limit = 200,
        [Description("Only line numbers per file; for widely used symbols.")] bool compact = false,
        CancellationToken cancellationToken = default)
        => queries.FindReferencesAsync(symbol, includeTests, project, showCode, limit, compact, cancellationToken);

    [McpServerTool(Name = "find_implementations", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("What implements IFoo? Implementations of an interface (member), overrides of a virtual member, or derived classes. Use instead of grep for ': IFoo'.")]
    public Task<string> FindImplementations(
        [Description("Name (OrderService.PlaceAsync) or id from another tool.")] string symbol,
        CancellationToken cancellationToken = default)
        => queries.FindImplementationsAsync(symbol, cancellationToken);
}
