using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class SymbolTools(CodeQueries queries)
{
    [McpMeta("anthropic/alwaysLoad", true)]
    [McpServerTool(Name = "find_symbol", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Where is X defined? Declarations by exact, prefix, substring or camel-hump ('OrdSvc') name, with id and path:line. Use instead of grep/glob.")]
    public Task<string> FindSymbol(
        [Description("Name or part of it; may be qualified ('OrderService.Place').")] string query,
        [Description("class, interface, struct, record, enum, delegate, type, method, property, field, event or ctor.")] string? kind = null,
        [Description("Only this project.")] string? project = null,
        int limit = 20,
        CancellationToken cancellationToken = default)
        => queries.FindSymbolAsync(query, kind, project, limit, cancellationToken);

    [McpServerTool(Name = "describe_symbol", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("What is X? Signature, docs, attributes, bases and members (with lines). Use instead of reading its file.")]
    public Task<string> DescribeSymbol(
        [Description("Name (OrderService.PlaceAsync) or id from another tool.")] string symbol,
        [Description("public (default), all or none.")] string members = "public",
        CancellationToken cancellationToken = default)
        => queries.DescribeSymbolAsync(symbol, members, cancellationToken);

    [McpServerTool(Name = "file_outline", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("What is in this .cs file? Types and member signatures with lines, no bodies. Use before reading a whole file.")]
    public Task<string> FileOutline(
        [Description("Absolute, solution-relative, or unique suffix ('OrderService.cs').")] string path,
        CancellationToken cancellationToken = default)
        => queries.FileOutlineAsync(path, cancellationToken);

    [McpMeta("anthropic/alwaysLoad", true)]
    [McpServerTool(Name = "get_source", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Source of members or types (all partial parts). Pass every symbol you need in one call, comma-separated. Use instead of reading whole files.")]
    public Task<string> GetSource(
        [Description("Names, ids or path:line; several comma-separated.")] string symbol,
        [Description("Total across all symbols.")] int maxLines = 150,
        [Description("Also show the containing type's fields, properties and constructors.")] bool context = false,
        CancellationToken cancellationToken = default)
        => queries.GetSourceAsync(symbol, maxLines, context, cancellationToken);
}
