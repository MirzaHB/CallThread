using CallThread.Core.Symbols;

namespace CallThread.Index;

/// <summary>
/// Adds framework facts (endpoints, DI registrations, message handlers) to the index. Contributors
/// run after the symbol pass whenever any file changed; the framework tables are cleared first, so
/// a contributor always writes its complete set of rows.
/// </summary>
public interface IIndexContributor
{
    Task ContributeAsync(SolutionView view, IndexWriter writer, CancellationToken ct);
}
