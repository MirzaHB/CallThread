using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using CallThread.Core.Symbols;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>
    /// Does ahead of time what the first queries would otherwise wait for: compiles every project (which runs
    /// source generators such as Razor), then builds Roslyn's reference-search index and the DI, message,
    /// endpoint and EF indexes. Everything is cached on the snapshot, so a query that arrives meanwhile shares
    /// the work instead of repeating it.
    /// </summary>
    public async Task WarmUpAsync(CancellationToken ct = default)
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var compilations = await Task.WhenAll(view.Solution.Projects.Select(p => Task.Run(() => p.GetCompilationAsync(ct), ct))).ConfigureAwait(false);
        ProjectHealth.Check(view, host.LoadMessages);

        // Searching for any type makes Roslyn index the identifiers of every project that can see it, so use one
        // from the project that the most others build on.
        var graph = view.Solution.GetProjectDependencyGraph();
        var lowest = view.PrimaryProjects.MaxBy(p => graph.GetProjectsThatTransitivelyDependOnThisProject(p.Id).Count());
        var assembly = compilations.FirstOrDefault(c => c is not null && c.AssemblyName == lowest?.AssemblyName)?.Assembly;
        if (assembly is not null && FirstType(assembly.GlobalNamespace) is { } type)
            await StorageRetry.RunAsync(() => SymbolFinder.FindReferencesAsync(type, view.Solution, ct)).ConfigureAwait(false);

        await FlowContext.CreateAsync(view, includeExternal: false, limit: 1, ct).ConfigureAwait(false);
    }

    private static INamedTypeSymbol? FirstType(INamespaceSymbol ns)
        => ns.GetTypeMembers().FirstOrDefault(t => t.Locations.Any(l => l.IsInSource && !SolutionView.IsGenerated(l)))
            ?? ns.GetNamespaceMembers().Select(FirstType).FirstOrDefault(t => t is not null);
}
