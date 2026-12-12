using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class SymbolTools(CodeQueries queries)
{
    [McpServerTool(Name = "find_symbol", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Find declarations by name (exact, prefix, substring or camel-hump like 'OrdSvc'). One line per match: kind, id, path:line.")]
    public Task<string> FindSymbol(
        [Description("Name or part of it; may be qualified ('OrderService.Place').")] string query,
        [Description("class, interface, struct, record, enum, delegate, type, method, property, field, event or ctor.")] string? kind = null,
        [Description("Only this project.")] string? project = null,
        int limit = 20,
        CancellationToken cancellationToken = default)
        => queries.FindSymbolAsync(query, kind, project, limit, cancellationToken);

    [McpServerTool(Name = "describe_symbol", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Signature, docs, attributes, bases and members (with lines) of a type or member, without reading its file.")]
    public Task<string> DescribeSymbol(
        [Description("Name (OrderService.PlaceAsync) or id from another tool.")] string symbol,
        [Description("public (default), all or none.")] string members = "public",
        CancellationToken cancellationToken = default)
        => queries.DescribeSymbolAsync(symbol, members, cancellationToken);

    [McpServerTool(Name = "file_outline", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("A file's types and member signatures with line numbers, no bodies.")]
    public Task<string> FileOutline(
        [Description("Absolute, solution-relative, or unique suffix ('OrderService.cs').")] string path,
        CancellationToken cancellationToken = default)
        => queries.FileOutlineAsync(path, cancellationToken);

    [McpServerTool(Name = "get_source", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Source of one type or member only (all partial parts).")]
    public Task<string> GetSource(
        [Description("Name (OrderService.PlaceAsync) or id from another tool.")] string symbol,
        int maxLines = 150,
        CancellationToken cancellationToken = default)
        => queries.GetSourceAsync(symbol, maxLines, cancellationToken);
}
