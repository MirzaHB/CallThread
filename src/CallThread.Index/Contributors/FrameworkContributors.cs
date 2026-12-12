using System.Globalization;
using CallThread.Core.Frameworks;
using CallThread.Core.Symbols;

namespace CallThread.Index.Contributors;

/// <summary>Writes ASP.NET Core endpoints (attribute-routed controllers and minimal APIs).</summary>
public sealed class EndpointContributor : IIndexContributor
{
    public async Task ContributeAsync(SolutionView view, IndexWriter writer, CancellationToken ct)
    {
        var index = await EndpointIndex.GetAsync(view, ct).ConfigureAwait(false);
        var rows = FrameworkRows.FromIndex(view, index);
        for (var i = 0; i < rows.Count; i++)
            writer.AddEndpoint(i, rows[i]);
        writer.SetFact("endpoints.conventional", index.ConventionalActions.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>Writes IServiceCollection registrations.</summary>
public sealed class DiContributor : IIndexContributor
{
    public async Task ContributeAsync(SolutionView view, IndexWriter writer, CancellationToken ct)
    {
        var index = await DiIndex.GetAsync(view, ct).ConfigureAwait(false);
        var rows = FrameworkRows.FromIndex(view, index);
        for (var i = 0; i < rows.Count; i++)
            writer.AddDiRegistration(i, rows[i]);
    }
}

/// <summary>Writes MediatR-style messages with their handlers and dispatch sites.</summary>
public sealed class MessageHandlerContributor : IIndexContributor
{
    public async Task ContributeAsync(SolutionView view, IndexWriter writer, CancellationToken ct)
    {
        var index = await MessageHandlerIndex.GetAsync(view, ct).ConfigureAwait(false);
        var rows = FrameworkRows.FromIndex(view, index);
        for (var i = 0; i < rows.Count; i++)
            writer.AddMessage(i, rows[i]);
        writer.SetFact("messages.handlers", index.Handlers.Count.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>All three contributors, in a fixed order.</summary>
    public static IReadOnlyList<IIndexContributor> All { get; } =
        [new EndpointContributor(), new DiContributor(), new MessageHandlerContributor()];
}
