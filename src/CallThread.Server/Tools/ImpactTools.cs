using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using CallThread.Core.Impact;
using CallThread.Core.Queries;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class ImpactTools(CodeQueries queries)
{
    [McpServerTool(Name = "change_impact", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("What might my change break? Maps the git diff (uncommitted, staged, or this branch vs its base) to the C# members and types it touches, " +
        "then walks the code graph: callers up to HTTP endpoints, message handlers and hosted services, interface/DI wiring, and the EF entities and code the changes use. " +
        "Use before committing or reviewing a change. format=text (default) is a compact summary; format=json is the full graph (nodes/edges) for tools.")]
    public async Task<CallToolResult> ChangeImpact(
        [Description("working (default): staged + unstaged changes vs HEAD. staged: index vs HEAD. branch: working tree vs the merge base with `base`.")] string scope = "working",
        [Description("Git ref to compare with for scope=branch (default: upstream, else origin/HEAD, else main).")] string? @base = null,
        [Description("Optional pre-computed changes [{path, status, oldPath?, hunks:[{oldStart,oldLines,newStart,newLines}]}] (git --unified=0 numbering, paths relative to the git root). When given, git diff is not run.")] FileChange[]? changes = null,
        [Description("Max caller hops walked up from each changed symbol; entry points stop the walk earlier.")] int depth = 4,
        [Description("Hops walked down from changed symbols (callees, DI resolutions, EF entities).")] int calleeDepth = 1,
        [Description("Node budget; the farthest nodes are dropped first.")] int maxNodes = 200,
        [Description("Include callers in test projects.")] bool includeTests = false,
        [Description("text (default) or json.")] string format = "text",
        CancellationToken cancellationToken = default)
    {
        var result = await queries.ChangeImpactAsync(new ChangeImpactRequest
        {
            Scope = scope,
            Base = @base,
            Changes = changes,
            Depth = depth,
            CalleeDepth = calleeDepth,
            MaxNodes = maxNodes,
            IncludeTests = includeTests,
        }, cancellationToken).ConfigureAwait(false);

        if (result.IsError || result.Impact is null)
            return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = result.Text }] };

        if (!string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
            return new CallToolResult { Content = [new TextContentBlock { Text = result.Text }] };

        var json = result.Impact.ToJson();
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = json }],
            StructuredContent = JsonSerializer.Deserialize<JsonElement>(json),
        };
    }
}
