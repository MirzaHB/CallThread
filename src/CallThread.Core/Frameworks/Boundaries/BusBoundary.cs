using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using CallThread.Core.Symbols;

namespace CallThread.Core.Frameworks.Boundaries;

/// <summary>
/// trace_flow link for a message-bus publish (<c>eventBus.PublishAsync(new OrderPaid(...))</c>): continues
/// into every handler of the event in every project, matched by event name (see <see cref="BusIndex"/>).
/// </summary>
public sealed class BusBoundary : IFlowBoundary
{
    public async Task<IFlowBoundaryResolver> CreateAsync(FlowBoundaryContext context, CancellationToken ct)
        => new Resolver(context, await BusIndex.GetAsync(context.View, ct).ConfigureAwait(false));

    /// <summary>The targets for handlers of the named events, skipping test projects.</summary>
    public static List<FlowTarget> Targets(BusIndex index, IEnumerable<ITypeSymbol> events)
    {
        var targets = new List<FlowTarget>();
        foreach (var evt in events)
        {
            var id = SymbolText.Id(evt.OriginalDefinition);
            foreach (var h in index.HandlersOf(evt.Name).Where(h => !h.IsTest))
            {
                var byName = SymbolText.Id(h.Event.OriginalDefinition) != id ? " (matched by name)" : "";
                targets.Add(new FlowTarget(h.Handle.OriginalDefinition, h.Display + byName));
            }
        }

        return targets;
    }

    private sealed class Resolver(FlowBoundaryContext context, BusIndex index) : IFlowBoundaryResolver
    {
        public FlowLink? Classify(SyntaxNode node, SemanticModel model, ISymbol member, CancellationToken ct)
        {
            if (node is not InvocationExpressionSyntax invocation || index.Handlers.Count == 0) return null;
            if (index.PublishedType(invocation, model, ct) is not { } published) return null;

            if (!index.IsDynamic(published))
            {
                var targets = Targets(index, [published]);
                var text = $"[bus] publish {published.Name}" + (targets.Count == 0 ? " ⇒ (no handler found in the solution)" : "");
                return new FlowLink("bus:" + published.Name, text, targets, $"[bus] publishes {published.Name}");
            }

            // Typed as the event base (PublishAsync(IntegrationEvent)): the events created along this path are what goes out.
            var created = context.CreatedAlongPath()
                .Select(c => (ITypeSymbol)c.Message)
                .Where(t => !index.IsDynamic(t) && index.IsEventType(t) && MessageHandlerIndex.IsAssignable(t, published))
                .ToList();
            if (created.Count == 0)
            {
                return new FlowLink("bus:" + published.Name,
                    $"[bus] publish (argument typed {published.Name}: no event created along this path; see message_handlers)", [],
                    $"[bus] publishes {published.Name}");
            }

            var names = string.Join(", ", created.Select(t => t.Name));
            return new FlowLink("bus:" + names, $"[bus] publish {names} (created along this path; medium confidence)",
                Targets(index, created), $"[bus] publishes {names}");
        }
    }
}
