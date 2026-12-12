using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class ReferenceTools(CodeQueries queries)
{
    [McpServerTool(Name = "find_references", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Every usage of a type or member, grouped by project and file with the enclosing member; includes calls via interfaces/base members. Use instead of grep for 'who uses X'.")]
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
    [Description("Implementations of an interface or interface member, overrides of a virtual member, or classes derived from a class.")]
    public Task<string> FindImplementations(
        [Description("Name (OrderService.PlaceAsync) or id from another tool.")] string symbol,
        CancellationToken cancellationToken = default)
        => queries.FindImplementationsAsync(symbol, cancellationToken);
}
