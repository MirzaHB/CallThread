using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using CallThread.Core.Symbols;

namespace CallThread.Core.Frameworks.Boundaries;

/// <summary>
/// The code a delegate-valued expression runs: a method group, or a lambda (followed into its single
/// call when it has one, else the lambda itself).
/// </summary>
/// <param name="Target">The method to continue into (a source method or the lambda), or null when unknown.</param>
/// <param name="Display">How to show it: <c>RadarImageProcessor.OnNewFrameAsync</c> or <c>LogStatus (lambda in RadarImageProcessor..ctor)</c>.</param>
public sealed record DelegateHandler(IMethodSymbol? Target, string Display);

/// <summary>One <c>E += handler</c> (or <c>-=</c>) on a C# event.</summary>
/// <param name="Event">The event.</param>
/// <param name="Handler">What the subscription runs.</param>
/// <param name="Subscriber">The member containing the <c>+=</c>.</param>
/// <param name="Location">The <c>+=</c> expression.</param>
/// <param name="Removal">True for <c>-=</c>.</param>
public sealed record EventSubscription(IEventSymbol Event, DelegateHandler Handler, ISymbol? Subscriber, Location Location, bool Removal);

/// <summary>Every <c>+=</c>/<c>-=</c> on an event in the solution, built once per <see cref="Solution"/> snapshot.</summary>
public sealed class EventIndex
{
    private static readonly ConditionalWeakTable<Solution, Task<EventIndex>> Cache = new();

    private readonly Dictionary<string, List<EventSubscription>> _byEvent;

    private EventIndex(List<EventSubscription> all)
    {
        All = all;
        _byEvent = all.GroupBy(s => Key(s.Event)).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
    }

    /// <summary>All subscriptions, ordered by file then position.</summary>
    public IReadOnlyList<EventSubscription> All { get; }

    public static Task<EventIndex> GetAsync(SolutionView view, CancellationToken ct)
        => Cache.GetValue(view.Solution, _ => Task.Run(() => BuildAsync(view, CancellationToken.None), CancellationToken.None))
            .WaitAsync(ct);

    /// <summary>Subscriptions (and removals) of an event, matched across projects by its id.</summary>
    public IReadOnlyList<EventSubscription> ForEvent(IEventSymbol e)
        => _byEvent.TryGetValue(Key(e), out var list) ? list : [];

    private static string Key(IEventSymbol e) => SymbolText.Id(e.OriginalDefinition);

    private static async Task<EventIndex> BuildAsync(SolutionView view, CancellationToken ct)
    {
        var all = new List<EventSubscription>();
        var seen = new HashSet<(string?, int)>();
        foreach (var project in view.PrimaryProjects)
        {
            foreach (var document in project.Documents)
            {
                if (document.SourceCodeKind != SourceCodeKind.Regular) continue;
                var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
                if (root is null) continue;

                SemanticModel? model = null;
                foreach (var assignment in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                {
                    if (!assignment.IsKind(SyntaxKind.AddAssignmentExpression) && !assignment.IsKind(SyntaxKind.SubtractAssignmentExpression)) continue;
                    model ??= await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                    if (model is null) break;
                    if (model.GetSymbolInfo(assignment.Left, ct).Symbol is not IEventSymbol e) continue;
                    if (!seen.Add((assignment.SyntaxTree.FilePath, assignment.SpanStart))) continue; // multi-targeted projects

                    var subscriber = model.GetEnclosingSymbol(assignment.SpanStart, ct);
                    subscriber = EnclosingMember(subscriber);
                    var handler = ResolveHandler(assignment.Right, model, subscriber, ct);
                    all.Add(new EventSubscription(e, handler, subscriber, assignment.GetLocation(), assignment.IsKind(SyntaxKind.SubtractAssignmentExpression)));
                }
            }
        }

        all = all.OrderBy(s => view.RelativePath(s.Location.SourceTree?.FilePath), StringComparer.Ordinal).ThenBy(s => s.Location.SourceSpan.Start).ToList();
        return new EventIndex(all);
    }

    /// <summary>The named member around a position (skipping lambdas and local functions).</summary>
    internal static ISymbol? EnclosingMember(ISymbol? symbol)
    {
        while (symbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction })
            symbol = symbol.ContainingSymbol;
        return symbol;
    }

    /// <summary>What a delegate-valued expression runs.</summary>
    internal static DelegateHandler ResolveHandler(ExpressionSyntax expression, SemanticModel model, ISymbol? enclosing, CancellationToken ct)
    {
        // new EventHandler(Method)
        if (expression is BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: [var only] })
            expression = only.Expression;

        var where = enclosing is null ? "" : SymbolText.MemberName(enclosing);
        if (expression is AnonymousFunctionExpressionSyntax lambda)
        {
            var single = SingleCall(lambda);
            if (single is not null && Resolve(model.GetSymbolInfo(single, ct)) is IMethodSymbol callee
                && callee.MethodKind != MethodKind.DelegateInvoke)
            {
                var definition = Normalize(callee);
                return new DelegateHandler(definition.DeclaringSyntaxReferences.Length > 0 ? definition : null,
                    $"{SymbolText.MemberName(definition)} (lambda in {where})");
            }

            var lambdaSymbol = model.GetSymbolInfo(lambda, ct).Symbol as IMethodSymbol;
            return new DelegateHandler(lambdaSymbol, $"lambda in {where}");
        }

        if (Resolve(model.GetSymbolInfo(expression, ct)) is IMethodSymbol method)
        {
            var definition = Normalize(method);
            return new DelegateHandler(definition.DeclaringSyntaxReferences.Length > 0 ? definition : null, SymbolText.MemberName(definition));
        }

        var text = expression.ToString();
        return new DelegateHandler(null, (text.Length > 60 ? text[..57] + "..." : text) + " (delegate value)");
    }

    private static IMethodSymbol Normalize(IMethodSymbol method)
        => (method.ReducedFrom ?? method).OriginalDefinition;

    private static ISymbol? Resolve(SymbolInfo info) => info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);

    /// <summary>The one invocation a lambda body consists of (<c>x =&gt; Foo(x)</c>, <c>{ await Foo(x); }</c>), or null.</summary>
    private static InvocationExpressionSyntax? SingleCall(AnonymousFunctionExpressionSyntax lambda)
    {
        ExpressionSyntax? body = lambda.ExpressionBody;
        if (lambda.Block is { Statements: [var statement] })
        {
            body = statement switch
            {
                ExpressionStatementSyntax s => s.Expression,
                ReturnStatementSyntax r => r.Expression,
                _ => null,
            };
        }

        while (body is AwaitExpressionSyntax or ParenthesizedExpressionSyntax)
            body = body is AwaitExpressionSyntax a ? a.Expression : ((ParenthesizedExpressionSyntax)body).Expression;
        return body as InvocationExpressionSyntax;
    }
}
