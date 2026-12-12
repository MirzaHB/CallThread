namespace CallThread.Core.Queries;

/// <summary>
/// Optional persisted index (see CallThread.Index) that can answer a few questions while the
/// live Roslyn workspace is still loading. Implementations return null when they can't answer.
/// </summary>
public interface IIndexReader
{
    /// <summary>When the index was last written, or null when no usable index exists.</summary>
    DateTimeOffset? BuiltAt { get; }

    /// <summary>One line for workspace_status (rows, last build, path), or null when there's nothing to report.</summary>
    string? StatusLine();

    /// <summary>find_symbol answered from the index, in the same format as the live tool.</summary>
    Task<string?> FindSymbolAsync(string query, string? kind, string? project, int limit, int budget, CancellationToken ct);

    /// <summary>project_graph answered from the index, in the same format as the live tool.</summary>
    Task<string?> ProjectGraphAsync(int budget, CancellationToken ct);
}
