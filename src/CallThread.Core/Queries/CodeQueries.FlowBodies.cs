using CallThread.Core.Formatting;
using CallThread.Core.Frameworks;
using CallThread.Core.Frameworks.Boundaries;
using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>True when every source location of the symbol is in a generated file.</summary>
    private static bool IsGeneratedOnly(ISymbol symbol)
    {
        var source = symbol.Locations.Where(l => l.IsInSource).ToList();
        return source.Count > 0 && source.All(SolutionView.IsGenerated);
    }

    /// <summary>
    /// For <c>bodies=true</c>: the source of the members on the route within a shared line budget. Getters,
    /// constructors, hidden helpers and generated code are left out; the budget goes first to the start
    /// member(s), then to code reached across a Send/Publish or service boundary (handlers, endpoints), then
    /// to the rest. The chosen members are printed in tree order.
    /// </summary>
    private static async Task WriteRouteBodiesAsync(SolutionView view, Output o, FlowContext context, int maxLines, CancellationToken ct)
    {
        var walked = context.Walked;
        var candidates = new List<(ISymbol Member, int Order, int Tier, int Lines)>();
        var rendered = new Dictionary<ISymbol, List<(string Header, List<string> Lines)>>(SymbolEqualityComparer.Default);
        var skipped = 0;
        for (var i = 0; i < walked.Count; i++)
        {
            var m = walked[i];
            if (m.DeclaringSyntaxReferences.Length == 0 || IsGeneratedOnly(m)) continue;
            var id = SymbolText.Id(m);
            var root = i == 0 || context.RootMembers.Contains(id);
            if (!root && (context.HiddenMembers.Contains(id) || m is IPropertySymbol
                || m is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.PropertyGet or MethodKind.PropertySet }))
            {
                skipped++;
                continue;
            }

            var tier = root ? 0 : context.HopTargets.Contains(id) ? 1 : 2;
            var sections = new List<(string Header, List<string> Lines)>();
            foreach (var reference in m.DeclaringSyntaxReferences.OrderBy(r => r.SyntaxTree.FilePath, StringComparer.Ordinal).ThenBy(r => r.Span.Start))
            {
                var node = await reference.GetSyntaxAsync(ct).ConfigureAwait(false);
                sections.Add(await RouteBodyLinesAsync(view, node, ct).ConfigureAwait(false));
            }

            rendered[m] = sections;
            candidates.Add((m, i, tier, sections.Sum(x => x.Lines.Count + 1)));
        }

        if (candidates.Count == 0) return;

        var chosen = new List<(ISymbol Member, int Order, int Tier, int Lines)>();
        var budget = maxLines;
        foreach (var c in candidates.OrderBy(c => c.Tier).ThenBy(c => c.Order))
        {
            if (c.Lines <= budget || chosen.Count == 0)
            {
                chosen.Add(c);
                budget -= c.Lines;
            }
        }

        o.Line();
        var leftOut = skipped > 0 ? $"; {Output.Plural(skipped, "getter/constructor/helper")} left out" : "";
        o.Line($"── code of the route ({chosen.Count} of {Output.Plural(candidates.Count, "member")}, up to {maxLines} lines{leftOut}; multi-line log calls shortened) ──");
        var remaining = maxLines;
        foreach (var c in chosen.OrderBy(c => c.Order))
        {
            if (remaining <= 0) break;
            foreach (var (header, lines) in rendered[c.Member])
            {
                o.Line(header);
                remaining = WriteLines(o, lines, remaining, maxLines);
            }
        }

        var notShown = candidates.Where(c => !chosen.Contains(c)).OrderBy(c => c.Order).Select(c => SymbolText.MemberName(c.Member)).ToList();
        if (notShown.Count > 0)
            o.Line($"… {Output.Plural(notShown.Count, "member")} not shown (maxBodyLines={maxLines}): {string.Join(", ", notShown.Take(12))}{(notShown.Count > 12 ? ", …" : "")}. Read them with get_source.");
    }

    /// <summary>
    /// A member's source for <c>bodies</c>: like get_source, but a logging call spread over several lines
    /// (<c>logger.LogInformation(\n "...", a, b)</c>) becomes one line, since it says nothing about the flow.
    /// </summary>
    private static async Task<(string Header, List<string> Lines)> RouteBodyLinesAsync(SolutionView view, SyntaxNode node, CancellationToken ct)
    {
        if (node is VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax field }) node = field;
        var span = node.GetLocation().GetLineSpan();
        var first = span.StartLinePosition.Line;
        var last = span.EndLinePosition.Line;
        var text = await node.SyntaxTree.GetTextAsync(ct).ConfigureAwait(false);

        var collapse = new Dictionary<int, (int End, string Line)>();
        var model = view.Solution.GetDocument(node.SyntaxTree) is { } document
            ? await document.GetSemanticModelAsync(ct).ConfigureAwait(false)
            : null;
        if (model is not null)
        {
            foreach (var statement in node.DescendantNodes().OfType<ExpressionStatementSyntax>())
            {
                if (statement.Expression is not InvocationExpressionSyntax invocation) continue;
                var lines = statement.GetLocation().GetLineSpan();
                var start = lines.StartLinePosition.Line;
                var end = lines.EndLinePosition.Line;
                if (end == start || start < first || end > last || collapse.ContainsKey(start)) continue;
                if (!IsLoggingCall(invocation, model, ct)) continue;
                var line = text.Lines[start].ToString();
                var indent = line[..(line.Length - line.TrimStart().Length)];
                var callee = invocation.Expression is MemberAccessExpressionSyntax access
                    ? $"{access.Expression}.{access.Name.Identifier.ValueText}"
                    : invocation.Expression.ToString();
                collapse[start] = (end, $"{indent}{callee}(…);  // {end - start + 1} lines");
            }
        }

        var result = new List<string>();
        for (var i = first; i <= last; i++)
        {
            if (collapse.TryGetValue(i, out var c))
            {
                result.Add(c.Line);
                i = c.End;
                continue;
            }

            result.Add(text.Lines[i].ToString());
        }

        var (shownPath, shownStart, shownEnd) = SolutionView.LineRange(node);
        return ($"// {view.RelativePath(shownPath)}:{shownStart}-{shownEnd}", Dedent(result));
    }

    /// <summary>A Microsoft.Extensions.Logging call: ILogger.Log*/LoggerExtensions, or a [LoggerMessage] method.</summary>
    private static bool IsLoggingCall(InvocationExpressionSyntax invocation, SemanticModel model, CancellationToken ct)
    {
        if (ResolveSymbol(model.GetSymbolInfo(invocation, ct)) is not IMethodSymbol method) return false;
        var definition = method.ReducedFrom ?? method;
        if (definition.ContainingNamespace?.ToDisplayString().StartsWith("Microsoft.Extensions.Logging", StringComparison.Ordinal) == true)
            return true;
        return definition.GetAttributes().Any(a => a.AttributeClass?.Name == "LoggerMessageAttribute");
    }
}
