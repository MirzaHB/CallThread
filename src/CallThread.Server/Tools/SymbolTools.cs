using System.ComponentModel;
using ModelContextProtocol.Server;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class SymbolTools(CodeQueries queries)
{
    [McpServerTool(Name = "find_symbol", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Finds where types and members are declared by name: exact, prefix, substring or camel-hump (e.g. 'OrdSvc'). Returns one line per match: kind, exact id, path:line. Use instead of grepping for a declaration.")]
    public Task<string> FindSymbol(
        [Description("Name or part of a name. May be qualified, e.g. 'OrderService.Place'.")] string query,
        [Description("Optional filter: class, interface, struct, record, enum, delegate, type, method, property, field, event, ctor.")] string? kind = null,
        [Description("Optional project name to search in.")] string? project = null,
        [Description("Maximum matches to list (default 20).")] int limit = 20,
        CancellationToken cancellationToken = default)
        => queries.FindSymbolAsync(query, kind, project, limit, cancellationToken);

    [McpServerTool(Name = "describe_symbol", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Describes one type or member without reading its file: declaration/signature, id, location, doc summary, attributes, base types and interfaces, what it implements or overrides, and for types the member signatures with line numbers.")]
    public Task<string> DescribeSymbol(
        [Description("Symbol name (OrderService, OrderService.PlaceAsync) or exact id from another tool (T:..., M:...).")] string symbol,
        [Description("For types: 'public' (default, includes protected), 'all' (also private/internal), or 'none'.")] string members = "public",
        CancellationToken cancellationToken = default)
        => queries.DescribeSymbolAsync(symbol, members, cancellationToken);

    [McpServerTool(Name = "file_outline", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Outlines a C# file: namespaces, types and member signatures with line numbers, no method bodies. Much cheaper than reading the file when you need its structure.")]
    public Task<string> FileOutline(
        [Description("File path: absolute, relative to the solution folder, or a unique suffix such as 'OrderService.cs'.")] string path,
        CancellationToken cancellationToken = default)
        => queries.FileOutlineAsync(path, cancellationToken);

    [McpServerTool(Name = "get_source", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns the source code of just one type or member (all parts of a partial type), with a path:line header. Use to read a single method instead of a whole file.")]
    public Task<string> GetSource(
        [Description("Symbol name (OrderService.PlaceAsync) or exact id from another tool.")] string symbol,
        [Description("Maximum source lines to return (default 150).")] int maxLines = 150,
        CancellationToken cancellationToken = default)
        => queries.GetSourceAsync(symbol, maxLines, cancellationToken);
}
