using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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
    private readonly IIndexReader? _index;
    private SolutionView? _view;

    /// <summary>Uses <paramref name="index"/> to answer some tools while the workspace is still loading.</summary>
    public CodeQueries(WorkspaceHost host, IIndexReader? index)
        : this(host)
    {
        _index = index;
    }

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

    /// <summary>
    /// Like <see cref="Guard"/>, but while the live workspace isn't ready yet, answers from the
    /// persisted index (when there is one) instead of waiting for the load.
    /// </summary>
    private async Task<string> GuardWithIndex(Func<Task<string>> query, Func<IIndexReader, Task<string?>> fromIndex)
    {
        if (_index is { BuiltAt: { } builtAt } index && host.State is WorkspaceState.NotStarted or WorkspaceState.Loading)
        {
            host.StartLoading();
            if (await fromIndex(index).ConfigureAwait(false) is { } cached)
                return $"(from index built {builtAt.ToLocalTime():yyyy-MM-dd HH:mm}; live analysis still loading)\n{cached}";
        }

        return await Guard(query).ConfigureAwait(false);
    }

    /// <summary>Line-oriented label for a project, flagging tests.</summary>
    private static string ProjectLabel(SolutionView view, Project project)
        => view.IsTestProject(project) ? SolutionView.DisplayName(project) + " [test]" : SolutionView.DisplayName(project);

    /// <summary>The enclosing member (or type) for a position, e.g. "OrdersController.Create".</summary>
    private static async Task<string> ContainerNameAsync(Document document, Location location, CancellationToken ct)
    {
        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
        if (root is null || model is null) return "?";

        // Walk the syntax rather than asking for the enclosing symbol: a type used in a member's
        // signature (return type, parameter) belongs to that member, not to its containing type.
        for (var node = root.FindToken(location.SourceSpan.Start).Parent; node is not null; node = node.Parent)
        {
            switch (node)
            {
                case GlobalStatementSyntax:
                    return "(top-level statements)";
                case BaseNamespaceDeclarationSyntax ns:
                    return ns.Name.ToString();
            }

            var symbol = node switch
            {
                BaseFieldDeclarationSyntax field => model.GetDeclaredSymbol(field.Declaration.Variables[0], ct),
                MemberDeclarationSyntax member => model.GetDeclaredSymbol(member, ct),
                _ => null,
            };
            if (symbol is not null) return SymbolText.MemberName(symbol);
        }

        return "(file scope)";
    }
}
