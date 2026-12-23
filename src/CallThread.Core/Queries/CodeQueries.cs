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
    private Solution? _healthWarnedFor;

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

    /// <summary>Up to this many matches for a name are answered together instead of asking which one was meant.</summary>
    private const int AnswerTogether = 3;

    /// <summary>
    /// Like <see cref="ResolveOneAsync"/>, but when a name matches 2–3 symbols returns them all so
    /// the tool can answer for each (saves the caller a round trip to pick one).
    /// </summary>
    private static async Task<(ISymbol? Symbol, string? Problem, IReadOnlyList<ISymbol>? Several)> ResolveForAnswerAsync(
        SolutionView view, string input, CancellationToken ct)
    {
        var resolution = await SymbolResolver.ResolveAsync(view, input, ct).ConfigureAwait(false);
        if (resolution.Matches.Count is > 1 and <= AnswerTogether)
            return (null, null, resolution.Matches);
        var (symbol, problem) = Describe(view, input, resolution);
        return (symbol, problem, null);
    }

    /// <summary>Runs <paramref name="answer"/> for each symbol's id and joins the sections, sharing the output budget.</summary>
    private async Task<string> AnswerEachAsync(string input, IReadOnlyList<ISymbol> symbols, Func<string, Task<string>> answer)
    {
        var share = Math.Max(600, Budget / symbols.Count);
        var o = new Output(int.MaxValue);
        o.Line($"'{input}' matches {symbols.Count} symbols; answering for each:");
        foreach (var symbol in symbols)
        {
            var section = await answer(SymbolText.Id(symbol)).ConfigureAwait(false);
            // The joined answer gets one workspace warning from the outer call, not one per section.
            var lines = section.Split('\n').SkipWhile(l => l.StartsWith('⚠')).ToList();
            o.Line();
            var used = 0;
            for (var i = 0; i < lines.Count; i++)
            {
                if (used + lines[i].Length + 1 > share && i > 0)
                {
                    o.Line($"… {lines.Count - i} more lines; call again with this id for the full answer.");
                    break;
                }

                used += lines[i].Length + 1;
                o.Line(lines[i]);
            }
        }

        return o.Render();
    }

    /// <summary>Resolves exactly one symbol, or returns the text to show instead (not found / ambiguous).</summary>
    private static async Task<(ISymbol? Symbol, string? Problem)> ResolveOneAsync(SolutionView view, string input, CancellationToken ct)
        => Describe(view, input, await SymbolResolver.ResolveAsync(view, input, ct).ConfigureAwait(false));

    private static (ISymbol? Symbol, string? Problem) Describe(SolutionView view, string input, SymbolResolution resolution)
    {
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

    /// <summary>
    /// Wraps a query so workspace problems come back as readable text, not protocol errors, and
    /// prefixes a warning when some projects have unresolved references (answers may be incomplete).
    /// </summary>
    private async Task<string> Guard(Func<Task<string>> query)
    {
        try
        {
            var result = await StorageRetry.RunAsync(query).ConfigureAwait(false);
            if (_view is not { } view || ProjectHealth.Warning(view, host.LoadMessages) is not { } warning) return result;

            // A mostly unrestored solution makes most answers wrong, so say it every time. When only a few
            // projects are affected (e.g. MAUI apps without the workload), say it once per snapshot.
            var unresolved = ProjectHealth.Check(view, host.LoadMessages).Count(p => !p.IsSkip);
            var widespread = unresolved * 2 >= view.PrimaryProjects.Count;
            if (!widespread && Interlocked.Exchange(ref _healthWarnedFor, view.Solution) == view.Solution) return result;
            return warning + (widespread ? "" : " (shown once; see workspace_status)") + "\n" + result;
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
