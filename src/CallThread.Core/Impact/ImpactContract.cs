using System.Text.Json;
using System.Text.Json.Serialization;

namespace CallThread.Core.Impact;

// Wire types for the change_impact tool (schema version 1). The contract is owned by the VS Code
// extension (vscode/CONTRACT.md and vscode/src/contract.ts); property names and enum strings here
// must match it exactly. Changing the shape means bumping SchemaVersion.

/// <summary>One changed range, in <c>git diff --unified=0</c> numbering (1-based; NewLines 0 = pure deletion after NewStart).</summary>
public sealed record DiffHunk(int OldStart, int OldLines, int NewStart, int NewLines);

/// <summary>A changed file. <see cref="Path"/> is relative to the git root with forward slashes.</summary>
public sealed record FileChange
{
    public required string Path { get; init; }

    /// <summary>added | modified | deleted | renamed</summary>
    public required string Status { get; init; }

    public string? OldPath { get; init; }

    public IReadOnlyList<DiffHunk> Hunks { get; init; } = [];
}

/// <summary>Arguments of change_impact (all optional).</summary>
public sealed record ChangeImpactRequest
{
    /// <summary>working (default) | staged | branch</summary>
    public string Scope { get; init; } = "working";

    /// <summary>Git ref for scope "branch"; defaults to the upstream, then origin/HEAD, then main/master.</summary>
    public string? Base { get; init; }

    /// <summary>Pre-computed changes; when set, git diff is not run.</summary>
    public IReadOnlyList<FileChange>? Changes { get; init; }

    public int Depth { get; init; } = 4;

    public int CalleeDepth { get; init; } = 1;

    public int MaxNodes { get; init; } = 200;

    public bool IncludeTests { get; init; }
}

public sealed record ImpactLocation(string Path, int Line, int? EndLine = null);

public sealed record ImpactEdgeLocation(string Path, int Line);

public sealed record ImpactChange(string Type, int LinesAdded, int LinesRemoved, bool? SignatureChanged = null);

public sealed record ImpactEndpoint(string Method, string Route);

public sealed class ImpactNode
{
    public required string Id { get; init; }

    /// <summary>type | method | constructor | property | field | event | endpoint | handler | hostedService | entity | frontend | external</summary>
    public required string Kind { get; set; }

    public required string Name { get; init; }

    public string? Signature { get; init; }

    public string? Project { get; init; }

    public ImpactLocation? Location { get; init; }

    public ImpactChange? Change { get; set; }

    public ImpactEndpoint? Endpoint { get; init; }

    public int? Distance { get; set; }

    public List<string>? Tags { get; set; }

    public void Tag(string tag)
    {
        Tags ??= [];
        if (!Tags.Contains(tag)) Tags.Add(tag);
    }
}

public sealed record ImpactEdge(string From, string To, string Kind, string? Confidence = null, ImpactEdgeLocation? Location = null);

public sealed record ImpactSummary(int ChangedSymbols, int AffectedEntryPoints, int Entities);

public sealed record ImpactBase(string Ref, string Commit);

public sealed record ImpactUnmapped(string Path, string Reason);

public sealed class ChangeImpact
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public required string SolutionRoot { get; init; }

    public required string Scope { get; init; }

    public ImpactBase? Base { get; init; }

    public required ImpactSummary Summary { get; init; }

    public required IReadOnlyList<ImpactNode> Nodes { get; init; }

    public required IReadOnlyList<ImpactEdge> Edges { get; init; }

    public IReadOnlyList<ImpactUnmapped>? Unmapped { get; init; }

    public bool? Truncated { get; init; }

    public string? TruncationHint { get; init; }

    public IReadOnlyList<string>? Warnings { get; init; }

    /// <summary>camelCase, nulls omitted: the exact wire shape.</summary>
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
}

/// <summary>What the engine returns: the contract object plus the compact text rendering, or an error.</summary>
public sealed record ChangeImpactResult(ChangeImpact? Impact, string Text, bool IsError)
{
    public static ChangeImpactResult Fail(string message) => new(null, message, true);
}
