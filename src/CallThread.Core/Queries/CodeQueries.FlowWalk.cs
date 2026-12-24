using CallThread.Core.Formatting;
using CallThread.Core.Frameworks;
using CallThread.Core.Frameworks.Boundaries;
using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    private static async Task AddFlowAsync(
        FlowContext context, TreeNode parent, ISymbol member, int remaining, List<string> path, CancellationToken ct, TypeBindings? bindings = null)
    {
        bindings ??= TypeBindings.Empty;
        context.RecordWalked(member);
        foreach (var step in await CollectFlowStepsAsync(context, member, ct).ConfigureAwait(false))
        {
            if (context.Nodes >= context.Limit)
            {
                context.Truncated = true;
                return;
            }

            switch (step.Kind)
            {
                case FlowStepKind.EfSet:
                    context.Nodes++;
                    parent.Add($"[EF: {step.Type!.Name}] {step.Detail}");
                    continue;
                case FlowStepKind.EfSave:
                    context.Nodes++;
                    parent.Add($"[EF save: {step.Type?.Name ?? "DbContext"}] {step.Symbol.Name}");
                    continue;
                case FlowStepKind.Http:
                    context.Nodes++;
                    parent.Add($"[HTTP out] {SymbolText.MemberName(step.Symbol)}{(step.Detail is null ? "" : $" \"{step.Detail}\"")}");
                    continue;
                case FlowStepKind.Dispatch:
                    await AddDispatchAsync(context, parent, step, remaining, path, bindings, ct).ConfigureAwait(false);
                    continue;
                case FlowStepKind.Boundary:
                    await AddBoundaryAsync(context, parent, step.Link!, remaining, path, ct).ConfigureAwait(false);
                    continue;
            }

            var callee = step.Symbol;
            var external = !callee.Locations.Any(l => l.IsInSource);
            if (external)
            {
                if (!context.IncludeExternal)
                {
                    if (context.ExternalSeen.Add(SymbolText.Id(callee))) context.HiddenExternal++;
                    continue;
                }

                context.Nodes++;
                parent.Add($"{CalleeName(callee)}  [external]");
                continue;
            }

            // Code that exists only in generated files (protobuf messages, gRPC stubs) is noise in a flow.
            if (IsGeneratedOnly(callee))
            {
                if (!context.IncludeExternal)
                {
                    if (context.ExternalSeen.Add(SymbolText.Id(callee))) context.HiddenGenerated++;
                    continue;
                }

                context.Nodes++;
                parent.Add($"{CalleeName(callee)}  [generated]");
                continue;
            }

            context.Nodes++;
            var name = CalleeName(callee) + (step.Kind == FlowStepKind.Getter ? " [get]" : "");
            ISymbol? follow = HasBody(callee) ? callee : null;
            var dispatch = "";
            var thisType = step.OnThis ? bindings.ThisType : null;
            if (thisType is not null && (callee.IsVirtual || callee.IsAbstract || callee.IsOverride)
                && FindOverride(thisType, callee) is { } overrider && HasBody(overrider))
            {
                // A virtual/abstract call on `this` whose concrete type is known from how the member was reached.
                if (!SymbolEqualityComparer.Default.Equals(overrider.OriginalDefinition, callee.OriginalDefinition))
                    dispatch = $" ⇒ {overrider.ContainingType.Name} (receiver is {thisType.Name})";
                follow = overrider;
            }
            else if (callee.ContainingType?.TypeKind == TypeKind.Interface || callee.IsAbstract || (callee.IsVirtual && !HasBody(callee)))
            {
                var (chosen, note) = await ResolveDispatchAsync(context, callee, ct).ConfigureAwait(false);
                follow = chosen;
                dispatch = chosen is null ? $" ⇒ {note}" : $" ⇒ {chosen.ContainingType.Name} {note}";
            }

            var shownAt = follow ?? callee;
            var text = $"{name}{dispatch}  {context.View.Format(shownAt)}";
            var calleeBindings = ReferenceEquals(follow, callee) ? bindings.ForCallee(step.Constructed ?? callee) : TypeBindings.Empty;
            if (thisType is not null && follow is not null && !follow.IsStatic)
                calleeBindings = calleeBindings.WithThis(thisType);
            var collapsible = !context.IncludeExternal && dispatch.Length == 0 && IsHelperCall(step, callee);
            await AddFollowAsync(context, parent, text, follow, remaining, path, ct, calleeBindings, collapsible).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Adds a node and, when there is code to follow and depth left, its own flow. A <paramref name="collapsible"/>
    /// node (helper call) is removed again when nothing under it is anything but other helper calls.
    /// </summary>
    private static async Task AddFollowAsync(
        FlowContext context, TreeNode parent, string text, ISymbol? follow, int remaining, List<string> path, CancellationToken ct,
        TypeBindings? bindings = null, bool collapsible = false)
    {
        bindings ??= TypeBindings.Empty;
        var followId = follow is null ? null : FlowKey(follow, bindings);
        if (followId is not null && path.Contains(followId))
        {
            var recursive = parent.Add(text + "  ↻ recursive");
            recursive.Collapsible = collapsible;
            HideIfHelper(context, parent, recursive, follow);
            return;
        }

        var node = parent.Add(text);
        node.Collapsible = collapsible;
        if (follow is not null)
        {
            context.RecordWalked(follow);
            if (remaining > 1)
            {
                if (context.Expanded.Add(followId!))
                {
                    await AddFlowAsync(context, node, follow, remaining - 1, [.. path, followId!], ct, bindings).ConfigureAwait(false);
                    if (node.Children.Count == 0) context.ExpandedEmpty.Add(followId!);
                }
                else if (!context.ExpandedEmpty.Contains(followId!))
                {
                    node.Text += "  (see above)";
                }
            }
        }

        HideIfHelper(context, parent, node, follow);
    }

    /// <summary>Removes a helper node whose whole subtree is helpers, giving its nodes back to the limit.</summary>
    private static void HideIfHelper(FlowContext context, TreeNode parent, TreeNode node, ISymbol? member)
    {
        if (!node.AllCollapsible) return;
        parent.Children.Remove(node);
        context.Nodes = Math.Max(0, context.Nodes - node.Count);
        context.HiddenHelpers++;
        if (member is not null) context.HiddenMembers.Add(SymbolText.Id(member.OriginalDefinition));
    }

    /// <summary>
    /// Calls that rarely matter to "how does this work": computed getters, extension methods and other
    /// static helpers (classes named *Extensions, *Helper(s), *Util(s)/*Utility), [LoggerMessage] logging
    /// methods, and exception constructors. Hidden only when everything they call is too. Static methods of
    /// other classes (factories such as <c>DiscountPolicies.FromCode</c>) stay: they often carry decisions.
    /// </summary>
    private static bool IsHelperCall(FlowStep step, ISymbol callee)
    {
        if (step.Kind == FlowStepKind.Getter) return true;
        if (callee is IMethodSymbol method)
        {
            var definition = method.ReducedFrom ?? method;
            if (definition.IsExtensionMethod) return true;
            if (definition.GetAttributes().Any(a => a.AttributeClass?.Name == "LoggerMessageAttribute")) return true;
            if (definition.IsStatic && definition.ContainingType is { IsStatic: true } owner
                && (owner.Name.EndsWith("Extensions", StringComparison.Ordinal) || owner.Name.EndsWith("Helper", StringComparison.Ordinal)
                    || owner.Name.EndsWith("Helpers", StringComparison.Ordinal) || owner.Name.EndsWith("Util", StringComparison.Ordinal)
                    || owner.Name.EndsWith("Utils", StringComparison.Ordinal) || owner.Name.EndsWith("Utility", StringComparison.Ordinal)))
                return true;
        }

        if (callee is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor)
        {
            for (var t = ctor.ContainingType?.BaseType; t is not null; t = t.BaseType)
            {
                if (t.Name == "Exception" && t.ContainingNamespace?.ToDisplayString() == "System") return true;
            }
        }

        return false;
    }

    /// <summary>How many message/boundary hops on one path may skip the depth charge (keeps event chains finite).</summary>
    private const int MaxFreeHops = 3;

    /// <summary>
    /// Follows the code on the other side of a Send/Publish or a cross-service link. The hop itself doesn't
    /// use depth (up to <see cref="MaxFreeHops"/> per path): the handler is read as if it were the dispatching
    /// member, so plumbing (SaveEntitiesAsync → DispatchDomainEventsAsync → Publish) doesn't leave the
    /// handler that does the work unexpanded. The node limit still bounds the output.
    /// </summary>
    private static async Task AddHopAsync(
        FlowContext context, TreeNode parent, string text, ISymbol member, int remaining, List<string> path, TypeBindings bindings, bool newSegment, CancellationToken ct)
    {
        var free = context.FreeHops < MaxFreeHops;
        context.HopTargets.Add(SymbolText.Id(member.OriginalDefinition));
        var previous = newSegment ? context.EnterSegment() : context.Segment;
        if (free)
        {
            context.FreeHops++;
            context.FreeHopsUsed++;
        }

        try
        {
            await AddFollowAsync(context, parent, text, member, free ? remaining + 1 : remaining, path, ct, bindings).ConfigureAwait(false);
        }
        finally
        {
            if (free) context.FreeHops--;
            if (newSegment) context.LeaveSegment(previous);
        }
    }

    /// <summary>A cross-boundary link: one target is followed inline, several each get a child.</summary>
    private static async Task AddBoundaryAsync(
        FlowContext context, TreeNode parent, FlowLink link, int remaining, List<string> path, CancellationToken ct)
    {
        context.Nodes++;
        switch (link.Targets.Count)
        {
            case 0:
                parent.Add(link.Text);
                return;
            case 1:
                {
                    var t = link.Targets[0];
                    await AddHopAsync(context, parent, $"{link.Text} ⇒ {t.Text}  {context.View.Format(t.Member)}", t.Member, remaining, path, TypeBindings.Empty, newSegment: true, ct).ConfigureAwait(false);
                    return;
                }
        }

        var node = parent.Add(link.Text);
        foreach (var t in link.Targets)
        {
            if (context.Nodes >= context.Limit)
            {
                context.Truncated = true;
                return;
            }

            context.Nodes++;
            await AddHopAsync(context, node, $"⇒ {t.Text}  {context.View.Format(t.Member)}", t.Member, remaining, path, TypeBindings.Empty, newSegment: true, ct).ConfigureAwait(false);
        }
    }

    private static async Task AddDispatchAsync(
        FlowContext context, TreeNode parent, FlowStep step, int remaining, List<string> path, TypeBindings bindings, CancellationToken ct)
    {
        context.Nodes++;
        var message = bindings.Substitute(step.Type!);
        var call = $"{step.Symbol.ContainingType.Name}.{step.Symbol.Name}({TypeBindings.Display(message)})";
        var handlers = MatchHandlers(context, message, includeTests: false);
        if (handlers.Count > 0)
        {
            await AddHandlersAsync(context, parent, $"{call} ⇒ ", "", handlers, remaining, path, ct).ConfigureAwait(false);
            return;
        }

        if (!MessageHandlerIndex.IsDynamic(message))
        {
            parent.Add($"{call} ⇒ (no handler found in the solution)");
            return;
        }

        if (message is ITypeParameterSymbol)
        {
            parent.Add($"{call} ⇒ (argument typed {message.Name}: the message type is chosen by the caller; trace from a concrete Send/Publish)");
            return;
        }

        // Typed as a base type/interface (domain events: Publish(INotification)): show the concrete
        // notifications created along this path, which is what the dispatcher will publish.
        var created = context.CreatedNotifications.Where(c => MessageHandlerIndex.IsAssignable(c.Message, message)).ToList();
        if (created.Count == 0)
        {
            parent.Add($"{call} ⇒ (argument typed {message.Name}: no {message.Name} created along this path)");
            return;
        }

        var node = parent.Add($"{call} ⇒ {string.Join(", ", created.Select(c => c.Message.Name))} (created along this path; medium confidence)");
        foreach (var c in created)
        {
            if (context.Nodes >= context.Limit)
            {
                context.Truncated = true;
                return;
            }

            context.Nodes++;
            var eventHandlers = MatchHandlers(context, c.Message, includeTests: false);
            var origin = c.Caller is null ? "" : $", raised in {SymbolText.MemberName(c.Caller)}";
            var suffix = $" (published dynamically via {call}{origin})";
            if (eventHandlers.Count == 0)
            {
                node.Add($"{c.Message.Name} ⇒ (no handler found in the solution){suffix}");
                continue;
            }

            await AddHandlersAsync(context, node, $"{c.Message.Name} ⇒ ", suffix, eventHandlers, remaining, path, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Handlers of a dispatched message type. For a constructed generic message (<c>IdentifiedCommand&lt;X, bool&gt;</c>)
    /// only handlers whose message type matches the type arguments are kept, each with the type-parameter
    /// bindings to read its Handle body with.
    /// </summary>
    private static List<(MessageHandler Handler, TypeBindings Bindings)> MatchHandlers(FlowContext context, ITypeSymbol message, bool includeTests)
    {
        var result = new List<(MessageHandler, TypeBindings)>();
        foreach (var h in context.Messages.ForMessage(message).OrderBy(h => h.Handler.Name, StringComparer.Ordinal))
        {
            if (!includeTests && IsInTestProject(context.View, h.Handle)) continue;
            var bound = new Dictionary<string, ITypeSymbol>(StringComparer.Ordinal);
            if (!TypeBindings.Unify(h.Message, message, bound)) continue;
            result.Add((h, TypeBindings.ForHandler(h, bound)));
        }

        return result;
    }

    /// <summary>One handler: a followed node. Several: a node listing them with one followed child each.</summary>
    private static async Task AddHandlersAsync(
        FlowContext context, TreeNode parent, string prefix, string suffix, List<(MessageHandler Handler, TypeBindings Bindings)> handlers,
        int remaining, List<string> path, CancellationToken ct)
    {
        if (handlers.Count == 1)
        {
            var (h, bindings) = handlers[0];
            await AddHopAsync(context, parent, $"{prefix}{h.Display}{suffix}  {context.View.Format(h.Handle)}",
                h.Handle.OriginalDefinition, remaining, path, HandlerBindings(h, bindings), newSegment: false, ct).ConfigureAwait(false);
            return;
        }

        var node = parent.Add($"{prefix}{string.Join(", ", handlers.Select(h => h.Handler.Handler.Name))}{suffix}");
        foreach (var (h, bindings) in handlers)
        {
            if (context.Nodes >= context.Limit)
            {
                context.Truncated = true;
                return;
            }

            context.Nodes++;
            await AddHopAsync(context, node, $"{h.Display}  {context.View.Format(h.Handle)}",
                h.Handle.OriginalDefinition, remaining, path, HandlerBindings(h, bindings), newSegment: false, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Bindings for following a handler's Handle: when Handle is inherited from a base class
    /// (<c>IdentifiedCommandHandler&lt;T, R&gt;.Handle</c> for <c>CreateOrderIdentifiedCommandHandler</c>), the
    /// handler class is the concrete <c>this</c> inside it.
    /// </summary>
    private static TypeBindings HandlerBindings(MessageHandler handler, TypeBindings bindings)
        => SymbolEqualityComparer.Default.Equals(handler.Handle.ContainingType?.OriginalDefinition, handler.Handler.OriginalDefinition)
            ? bindings
            : bindings.WithThis(handler.Handler);

    /// <summary>The member of <paramref name="type"/> (or its nearest base) that overrides or is <paramref name="member"/>.</summary>
    private static ISymbol? FindOverride(INamedTypeSymbol type, ISymbol member)
    {
        var target = member.OriginalDefinition;
        for (var t = type; t is not null; t = t.BaseType)
        {
            foreach (var candidate in t.GetMembers(member.Name))
            {
                for (var o = candidate; o is not null; o = Overridden(o))
                {
                    if (SymbolEqualityComparer.Default.Equals(o.OriginalDefinition, target)) return candidate;
                }
            }
        }

        return null;

        static ISymbol? Overridden(ISymbol s) => s switch
        {
            IMethodSymbol m => m.OverriddenMethod,
            IPropertySymbol p => p.OverriddenProperty,
            IEventSymbol e => e.OverriddenEvent,
            _ => null,
        };
    }

    private static bool IsInTestProject(SolutionView view, ISymbol symbol)
    {
        var location = symbol.Locations.FirstOrDefault(l => l.IsInSource);
        return location is not null && view.ProjectOf(location) is { } project && view.IsTestProject(project);
    }

    /// <summary>
    /// Picks the code an interface/abstract call runs. A DI registration of the containing type decides
    /// when there is one; otherwise a single implementation in the solution is followed. Returns the
    /// chosen member (or null) and a note saying how it was chosen, so guesses are never shown as facts.
    /// </summary>
    private static async Task<(ISymbol? Chosen, string Note)> ResolveDispatchAsync(FlowContext context, ISymbol member, CancellationToken ct)
    {
        var view = context.View;
        var impls = await ConcreteTargetsAsync(view, member, ct).ConfigureAwait(false);
        var (production, tests) = SplitTests(view, impls);

        if (member.ContainingType is { } service)
        {
            var registrations = context.Di.Resolve(service)
                .Where(r => r.Implementation is not null && r.Implementation.TypeKind is TypeKind.Class or TypeKind.Struct)
                .ToList();
            if (registrations.Count > 0)
            {
                // Last registration wins for a single resolve; TryAdd only registers when nothing was before.
                var winner = registrations.LastOrDefault(r => !r.Kind.StartsWith("try-", StringComparison.Ordinal)) ?? registrations[0];
                var winnerKey = DiIndex.DefinitionKey(winner.Implementation!);
                var chosen = production.FirstOrDefault(i => DiIndex.DefinitionKey(i.ContainingType) == winnerKey);
                if (chosen is not null)
                {
                    var note = $"(DI: {winner.Lifetime}, {Path.GetFileName(winner.Location.SourceTree?.FilePath)}:{winner.Location.GetLineSpan().StartLinePosition.Line + 1})";
                    var others = production.Count - 1;
                    if (others > 0) note += $" (+{others} other impl{(others == 1 ? "" : "s")} not chosen by DI)";
                    return (chosen, note);
                }
            }
        }

        var testNote = tests > 0 ? $" (+{tests} in tests)" : "";
        return production.Count switch
        {
            0 => (null, tests > 0 ? $"(implemented only in tests)" : "(no implementation in the solution)"),
            1 => (production[0], $"(only implementation; no DI registration found){testNote}"),
            _ => (null, $"candidates: {string.Join(", ", production.Select(p => p.ContainingType.Name))} (no DI registration found){testNote}"),
        };
    }
}
