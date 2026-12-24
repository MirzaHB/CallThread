using System.ComponentModel;
using CallThread.Core.Queries;
using ModelContextProtocol.Server;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class ReferenceTools(CodeQueries queries)
{
    [McpMeta("anthropic/alwaysLoad", true)]
    [McpServerTool(Name = "find_references", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Who uses X? Every usage of exactly this symbol or overload, by file and enclosing member, including via interfaces/base members and .razor files; for an event, its += subscribers first. Complete: no grep needed after it.")]
    public Task<string> FindReferences(
        [Description("Name (OrderService.PlaceAsync) or id from another tool.")] string symbol,
        bool includeTests = false,
        [Description("Only this project.")] string? project = null,
        [Description("Append each reference's source line.")] bool showCode = false,
        int limit = 200,
        [Description("Only line numbers per file; for widely used symbols.")] bool compact = false,
        [Description("Planning a rename? The new name: also lists string/comment mentions, members to rename with it, and name clashes.")] string? newName = null,
        CancellationToken cancellationToken = default)
        => queries.FindReferencesAsync(symbol, includeTests, project, showCode, limit, compact, newName, cancellationToken);

    [McpServerTool(Name = "find_implementations", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("What implements IFoo? Implementations of an interface (member), overrides of a virtual member, or derived classes. Use instead of grep for ': IFoo'.")]
    public Task<string> FindImplementations(
        [Description("Name (OrderService.PlaceAsync) or id from another tool.")] string symbol,
        CancellationToken cancellationToken = default)
        => queries.FindImplementationsAsync(symbol, cancellationToken);
}
