using Microsoft.CodeAnalysis;
using CallThread.Core.Formatting;
using CallThread.Core.Frameworks.Boundaries;
using CallThread.Core.Symbols;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>trace_flow from a C# event: its subscribers, each followed.</summary>
    private static async Task<(string? Root, (ISymbol Member, TypeBindings Bindings)? Member, string? Problem, List<(ISymbol Member, string Text, TypeBindings Bindings)>? Branches)> EventFlowStartAsync(
        FlowContext context, IEventSymbol e, CancellationToken ct)
    {
        var index = await EventIndex.GetAsync(context.View, ct).ConfigureAwait(false);
        var subscriptions = index.ForEvent(e).Where(s => !s.Removal).ToList();
        var name = $"{e.ContainingType.Name}.{e.Name}";
        if (subscriptions.Count == 0)
            return (null, null, $"event {name} ({context.View.Format(e)}) has no += subscribers in the solution.", null);

        var branches = new List<(ISymbol, string, TypeBindings)>();
        var unresolved = new List<string>();
        foreach (var s in subscriptions.DistinctBy(s => s.Handler.Target is null ? s.Handler.Display : SymbolText.Id(s.Handler.Target)))
        {
            if (s.Handler.Target is { } t) branches.Add((t, s.Handler.Display, TypeBindings.Empty));
            else unresolved.Add(s.Handler.Display);
        }

        var root = $"event {name} ⇒ {Output.Plural(subscriptions.Count, "subscriber")}  {context.View.Format(e)}";
        if (unresolved.Count > 0) root += $" (not followed: {string.Join(", ", unresolved)})";
        return (root, null, null, branches);
    }

    /// <summary>For find_references on an event: who subscribes (<c>+=</c>) and with what handler.</summary>
    private static async Task<List<string>> EventSubscriberLinesAsync(SolutionView view, IEventSymbol e, CancellationToken ct)
    {
        var index = await EventIndex.GetAsync(view, ct).ConfigureAwait(false);
        var subscriptions = index.ForEvent(e);
        if (subscriptions.Count == 0) return ["Subscribers: none (no += in the solution)"];

        var lines = new List<string> { $"Subscribers ({subscriptions.Count(s => !s.Removal)} +=, {subscriptions.Count(s => s.Removal)} -=):" };
        foreach (var s in subscriptions)
        {
            var where = s.Subscriber is null ? "" : $"in {SymbolText.MemberName(s.Subscriber)}  ";
            lines.Add($"  {(s.Removal ? "-=" : "+=")} {s.Handler.Display}  {where}{view.Format(s.Location)}");
        }

        return lines;
    }
}
