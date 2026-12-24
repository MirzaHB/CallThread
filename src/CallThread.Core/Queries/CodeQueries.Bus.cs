using CallThread.Core.Formatting;
using CallThread.Core.Frameworks.Boundaries;
using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>The bare type name of a message argument ("Ns.OrderPaid" → "OrderPaid"), for matching bus events by name.</summary>
    private static string BusName(string message)
    {
        var name = message.Trim();
        var generic = name.IndexOf('<', StringComparison.Ordinal);
        if (generic >= 0) name = name[..generic];
        var dot = name.LastIndexOf('.');
        return dot >= 0 ? name[(dot + 1)..] : name;
    }

    /// <summary>
    /// The bus events a message_handlers argument names: an event name, or a bus handler class (its events).
    /// Empty when the argument isn't about the bus.
    /// </summary>
    private static List<string> BusEventsFor(BusIndex bus, string message)
    {
        var name = BusName(message);
        if (bus.HandlersOf(name).Count > 0 || bus.PublishesOf(name).Count > 0) return [name];
        return bus.Handlers.Where(h => h.Handler.Name == name).Select(h => h.Event.Name).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Integration events on a message bus: handlers per project (matched by event name), subscriptions and publishers.</summary>
    private static void RenderBus(Output o, SolutionView view, BusIndex bus, List<string> events, bool forOneMessage, int limit)
    {
        if (!forOneMessage)
        {
            var handlerCount = bus.Handlers.Count(h => events.Contains(h.Event.Name));
            o.Line($"integration events (message bus, matched by event name across projects): {Output.Plural(events.Count, "event")}, {Output.Plural(handlerCount, "handler")}");
        }

        foreach (var name in events.Take(limit))
        {
            var handlers = bus.HandlersOf(name);
            var declared = handlers.Select(h => h.Event).Concat(bus.PublishesOf(name).Select(p => p.Event))
                .Select(t => view.ProjectOf(t.Locations.FirstOrDefault(l => l.IsInSource) ?? Location.None) is { } p ? SolutionView.DisplayName(p) : null)
                .OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            o.Line($"event  {name}" + (declared.Count > 1 ? $"  (declared in {string.Join(", ", declared)})" : ""));

            if (handlers.Count == 0) o.Line("  ⚠ no handler found in the solution");
            foreach (var h in handlers)
            {
                var subscribed = bus.Subscriptions.FirstOrDefault(s => SymbolText.Id(s.Handler.OriginalDefinition) == SymbolText.Id(h.Handler)
                                                                     && s.Event.Name == name);
                var sub = subscribed is null ? "  (no subscription registration found)" : $"  subscribed {view.Format(subscribed.Location)}";
                o.Line($"  ⇒ {h.Display}  {view.Format(h.Handle)}{(h.IsTest ? " [test]" : "")}{sub}");
            }

            var publishes = bus.PublishesOf(name).OrderBy(p => p.IsTest).ToList();
            if (publishes.Count == 0) o.Line("  publishers: none typed as this event (may be published through a base type; see below)");
            foreach (var p in publishes)
                o.Line($"  published from {(p.Caller is null ? "?" : SymbolText.MemberName(p.Caller))}  {view.Format(p.Location)}{(p.IsTest ? " [test]" : "")}");
        }

        if (events.Count > limit)
            o.Line($"… {events.Count - limit} more events not listed (limit={limit}).");

        var dynamic = bus.Publishes.Where(p => bus.IsDynamic(p.Event)).OrderBy(p => p.IsTest).ToList();
        if (dynamic.Count > 0 && !forOneMessage)
        {
            o.Line("published through a base type (event chosen at runtime; trace_flow from the caller names it):");
            foreach (var p in dynamic.Take(limit))
                o.Line($"  {p.Method}({p.Event.Name}) from {(p.Caller is null ? "?" : SymbolText.MemberName(p.Caller))}  {view.Format(p.Location)}{(p.IsTest ? " [test]" : "")}");
        }
    }

    /// <summary>
    /// One line per bus event (handler count, handling projects, publishers), for the unfiltered
    /// message_handlers listing where the MediatR section shares the budget.
    /// </summary>
    private static void RenderBusCompact(Output o, SolutionView view, BusIndex bus, IReadOnlyList<string> events, int limit)
    {
        var handlerCount = bus.Handlers.Count(h => events.Contains(h.Event.Name));
        o.Line($"integration events (message bus, matched by name across projects): {Output.Plural(events.Count, "event")}, {Output.Plural(handlerCount, "handler")}. message=<event> for handlers, subscriptions and publish sites.");
        foreach (var name in events.Take(limit))
        {
            var handlers = bus.HandlersOf(name).Where(h => !h.IsTest).ToList();
            var projects = handlers
                .Select(h => view.ProjectOf(h.Handle.Locations.FirstOrDefault(l => l.IsInSource) ?? Location.None) is { } p ? SolutionView.DisplayName(p) : null)
                .OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var publishers = bus.PublishesOf(name).Where(p => !p.IsTest && p.Caller is not null)
                .Select(p => view.ProjectOf(p.Location) is { } pr ? SolutionView.DisplayName(pr) : null)
                .OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var handled = handlers.Count == 0 ? "⚠ no handler" : $"{Output.Plural(handlers.Count, "handler")} in {string.Join(", ", projects)}";
            var published = publishers.Count == 0 ? "" : $" · published in {string.Join(", ", publishers)}";
            o.Line($"  {name}  ⇒ {handled}{published}");
        }

        if (events.Count > limit)
            o.Line($"  … {events.Count - limit} more events not listed (limit={limit}).");

        var dynamic = bus.Publishes.Where(p => bus.IsDynamic(p.Event) && !p.IsTest).ToList();
        if (dynamic.Count == 0) return;
        o.Line($"  published through a base type ({dynamic.Count}; trace_flow from the caller names the event):");
        foreach (var p in dynamic.Take(10))
            o.Line($"    {p.Method}({p.Event.Name}) from {(p.Caller is null ? "?" : SymbolText.MemberName(p.Caller))}  {view.Format(p.Location)}");
        if (dynamic.Count > 10) o.Line($"    … {dynamic.Count - 10} more");
    }
}
