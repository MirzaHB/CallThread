using System.ComponentModel;
using System.Text.Json;
using CallThread.Core.Impact;
using CallThread.Core.Queries;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CallThread.Server.Tools;

[McpServerToolType]
public sealed class ImpactTools(CodeQueries queries)
{
    [McpServerTool(Name = "change_impact", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("What might my change break, after editing? Maps the existing git diff to changed C# symbols and walks callers up to endpoints, handlers and hosted services; format=json gives the graph. Needs a diff: for a change not made yet (planned rename or signature change) use find_references, with newName for a rename.")]
    public async Task<CallToolResult> ChangeImpact(
        [Description("working (default, uncommitted vs HEAD), staged, or branch (vs merge base with base).")] string scope = "working",
        [Description("Git ref for scope=branch.")] string? @base = null,
        [Description("Pre-computed diff hunks from an editor; omit to run git.")] JsonElement? changes = null,
        int depth = 4,
        int calleeDepth = 1,
        int maxNodes = 200,
        bool includeTests = false,
        [Description("text (default) or json.")] string format = "text",
        CancellationToken cancellationToken = default)
    {
        var result = await queries.ChangeImpactAsync(new ChangeImpactRequest
        {
            Scope = scope,
            Base = @base,
            Changes = ParseChanges(changes),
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

    private static readonly JsonSerializerOptions ChangeJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// <c>changes</c> is typed loosely so the tool schema stays small for models (it is meant for editor
    /// integrations); its shape is the <see cref="FileChange"/> contract in vscode/CONTRACT.md.
    /// </summary>
    private static FileChange[]? ParseChanges(JsonElement? changes)
        => changes is { ValueKind: JsonValueKind.Array } array ? array.Deserialize<FileChange[]>(ChangeJson) : null;
}
