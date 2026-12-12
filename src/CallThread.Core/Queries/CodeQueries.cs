using Microsoft.CodeAnalysis;
using CallThread.Core.Formatting;
using CallThread.Core.Symbols;
using CallThread.Core.Workspace;

namespace CallThread.Core.Queries;

/// <summary>
/// The query engine. Each public method backs one MCP tool and returns the exact text the
/// caller sees; keeping rendering here (not in the server) lets tests snapshot it directly.
/// </summary>
public sealed partial class CodeQueries(WorkspaceHost host)
{
    private SolutionView? _view;

    private int Budget => host.Options.MaxOutputChars;

    private async Task<SolutionView> ViewAsync(CancellationToken ct)
    {
        var solution = await host.GetSolutionAsync(ct).ConfigureAwait(false);
        var view = _view;
        if (view is null || view.Solution != solution)
        {
            view = new SolutionView(solution, host.RootDirectory);
            _view = view;
        }

        return view;
    }

    /// <summary>Resolves exactly one symbol, or returns the text to show instead (not found / ambiguous).</summary>
    private static async Task<(ISymbol? Symbol, string? Problem)> ResolveOneAsync(SolutionView view, string input, CancellationToken ct)
    {
        var resolution = await SymbolResolver.ResolveAsync(view, input, ct).ConfigureAwait(false);
        if (resolution.IsUnique) return (resolution.Matches[0], null);

        var o = new Output(4000);
        if (resolution.Matches.Count > 1)
        {
            o.Line($"'{input}' matches {resolution.Matches.Count} symbols. Call again with one of these ids:");
            foreach (var s in resolution.Matches.Take(25))
                o.Line($"  {SymbolText.Kind(s)} {SymbolText.Id(s)}  {view.Format(s)}");
            return (null, o.Render());
        }

        o.Line($"No symbol named '{input}' in the solution.");
        if (resolution.Suggestions.Count > 0)
        {
            o.Line("Similar:");
            foreach (var s in resolution.Suggestions)
                o.Line($"  {SymbolText.Kind(s)} {SymbolText.Id(s)}  {view.Format(s)}");
        }
        else
        {
            o.Line("Try find_symbol with part of the name.");
        }

        return (null, o.Render());
    }

    /// <summary>Wraps a query so workspace problems come back as readable text, not protocol errors.</summary>
    private static async Task<string> Guard(Func<Task<string>> query)
    {
        try
        {
            return await query().ConfigureAwait(false);
        }
        catch (WorkspaceNotReadyException e)
        {
            return e.Message;
        }
    }

    /// <summary>Line-oriented label for a project, flagging tests.</summary>
    private static string ProjectLabel(SolutionView view, Project project)
        => view.IsTestProject(project) ? SolutionView.DisplayName(project) + " [test]" : SolutionView.DisplayName(project);

    /// <summary>The enclosing member (or type) for a position, e.g. "OrdersController.Create".</summary>
    private static async Task<string> ContainerNameAsync(Document document, Location location, CancellationToken ct)
    {
        var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
        if (model is null) return "?";
        var symbol = model.GetEnclosingSymbol(location.SourceSpan.Start, ct);
        while (symbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction })
            symbol = symbol.ContainingSymbol;

        return symbol switch
        {
            null => "?",
            IMethodSymbol { Name: WellKnownMemberNames.TopLevelStatementsEntryPointMethodName } => "(top-level statements)",
            INamespaceSymbol ns => ns.IsGlobalNamespace ? "(global)" : ns.ToDisplayString(),
            _ => SymbolText.MemberName(symbol),
        };
    }
}
