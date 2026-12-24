using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CallThread.Core.Frameworks.Boundaries;

/// <summary>
/// Raising a C# event (<c>E?.Invoke(x)</c>, <c>E(x)</c>, or a local copy of it) links to the handlers
/// subscribed with <c>E += handler</c> anywhere in the solution.
/// </summary>
public sealed class EventBoundary : IFlowBoundary
{
    public async Task<IFlowBoundaryResolver> CreateAsync(FlowBoundaryContext context, CancellationToken ct)
        => new Resolver(await EventIndex.GetAsync(context.View, ct).ConfigureAwait(false));

    /// <summary>The event an invocation raises, or null.</summary>
    public static IEventSymbol? RaisedEvent(InvocationExpressionSyntax invocation, SemanticModel model, CancellationToken ct)
    {
        ExpressionSyntax? target = invocation.Expression switch
        {
            // E.Invoke(x)
            MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Invoke" } access => access.Expression,

            // E?.Invoke(x): the invocation is the WhenNotNull part of a conditional access.
            MemberBindingExpressionSyntax { Name.Identifier.ValueText: "Invoke" } when invocation.Parent is ConditionalAccessExpressionSyntax ca
                && ca.WhenNotNull == invocation => ca.Expression,

            // E(x)
            IdentifierNameSyntax or MemberAccessExpressionSyntax => invocation.Expression,
            _ => null,
        };
        if (target is null) return null;

        var symbol = model.GetSymbolInfo(target, ct).Symbol;
        if (symbol is IEventSymbol e) return e;

        // var handler = E; handler?.Invoke(x)
        if (symbol is ILocalSymbol { Type.TypeKind: TypeKind.Delegate } local
            && local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct) is VariableDeclaratorSyntax { Initializer.Value: var value }
            && value.SyntaxTree == model.SyntaxTree)
        {
            return model.GetSymbolInfo(value, ct).Symbol as IEventSymbol;
        }

        return null;
    }

    private sealed class Resolver(EventIndex index) : IFlowBoundaryResolver
    {
        public FlowLink? Classify(SyntaxNode node, SemanticModel model, ISymbol member, CancellationToken ct)
        {
            if (node is not InvocationExpressionSyntax invocation) return null;
            if (RaisedEvent(invocation, model, ct) is not { } e) return null;

            var name = $"{e.ContainingType.Name}.{e.Name}";
            var subscriptions = index.ForEvent(e).Where(s => !s.Removal).ToList();
            var text = $"[event] {name}";
            if (subscriptions.Count == 0)
                return new FlowLink("event:" + SymbolText.Id(e.OriginalDefinition), text + " (no subscribers in the solution)", [], text);

            var targets = new List<FlowTarget>();
            var unresolved = new List<string>();
            foreach (var s in subscriptions.DistinctBy(s => s.Handler.Target is null ? s.Handler.Display : SymbolText.Id(s.Handler.Target)))
            {
                var by = s.Subscriber is null || s.Handler.Display.Contains("(lambda in", StringComparison.Ordinal) || s.Handler.Display.StartsWith("lambda in", StringComparison.Ordinal)
                    ? ""
                    : $" (subscribed in {SymbolText.MemberName(s.Subscriber)})";
                if (s.Handler.Target is { } t) targets.Add(new FlowTarget(t, s.Handler.Display + by));
                else unresolved.Add(s.Handler.Display);
            }

            if (unresolved.Count > 0) text += $" (also: {string.Join(", ", unresolved)})";
            return new FlowLink("event:" + SymbolText.Id(e.OriginalDefinition), text, targets, $"[event] {name}");
        }
    }
}
