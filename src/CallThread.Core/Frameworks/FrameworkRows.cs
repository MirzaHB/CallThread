using Microsoft.CodeAnalysis;
using CallThread.Core.Formatting;
using CallThread.Core.Symbols;

namespace CallThread.Core.Frameworks;

/// <summary>
/// Plain-data forms of the framework facts (endpoints, DI registrations, messages). The live tools
/// render from these, and the SQLite index stores and renders the same rows, so a cold-start answer
/// is the same text as the live one.
/// </summary>
/// <summary>One endpoint; Location is "path:line" as the tools print it.</summary>
public sealed record EndpointRow(
    string Verb, string Route, string? HandlerId, string HandlerDisplay, string Kind,
    string Location, string? Project, IReadOnlyList<string> Tags);

/// <summary>One registration; Text is "IOrderService ⇒ OrderService" (or just the service when registered as itself), plus "  [kind]" for non-type registrations.</summary>
public sealed record DiRow(
    string ServiceId, string? ImplementationId, string Lifetime, string Kind, string Text,
    string Path, int Line, string? Project, string? Via);

public sealed record MessageHandlerRow(string HandlerId, string Display, string Location, bool IsTest);

public sealed record MessageDispatchRow(string Verb, string Caller, string Location);

public sealed record MessageRow(
    string MessageId, string Display, string Kind, string? Response, string Location,
    IReadOnlyList<MessageHandlerRow> Handlers, IReadOnlyList<MessageDispatchRow> Dispatches);

/// <summary>Builds rows from the live indexes and renders them; the single source of the tools' text.</summary>
public static class FrameworkRows
{
    // ---- endpoints ----

    public static List<EndpointRow> FromIndex(SolutionView view, EndpointIndex index) => FromEndpoints(view, index.All);

    public static List<EndpointRow> FromEndpoints(SolutionView view, IEnumerable<Endpoint> endpoints)
        => endpoints.Select(e => new EndpointRow(
                e.Verb, e.Route, e.Handler is null ? null : SymbolText.Id(e.Handler), e.HandlerDisplay, e.Kind,
                view.Format(e.Location), view.ProjectOf(e.Location) is { } p ? SolutionView.DisplayName(p) : null, e.Tags))
            .ToList();

    /// <summary>Same matching as <see cref="EndpointIndex.Find"/>.</summary>
    public static IReadOnlyList<EndpointRow> Filter(IReadOnlyList<EndpointRow> rows, string query)
        => EndpointIndex.FindIn(rows, r => r.Verb, r => r.Route, query);

    /// <summary>The endpoints tool's text for rows already filtered by query and project.</summary>
    public static string RenderEndpoints(
        IReadOnlyList<EndpointRow> list, int total, int conventionalActions, string? filter, int limit, int budget)
    {
        var o = new Output(budget);
        if (list.Count == 0)
        {
            o.Line(total == 0
                ? "No ASP.NET Core endpoints found (no attribute-routed controllers or MapGet/MapPost/... calls)."
                : $"No endpoints match '{filter}'. {Output.Plural(total, "endpoint")} in total; call without a filter to list them.");
            if (conventionalActions > 0) o.Line(ConventionalNote(conventionalActions));
            return o.Render();
        }

        var controllers = list.Count(e => e.Kind == "controller");
        o.Line($"{Output.Plural(list.Count, "endpoint")} ({controllers} controller, {list.Count - controllers} minimal API)"
            + (string.IsNullOrWhiteSpace(filter) ? "" : $" matching '{filter}'"));

        var shown = list.Take(limit).ToList();
        var verbWidth = Math.Max(7, shown.Max(e => e.Verb.Length) + 1);
        var routeWidth = Math.Min(48, shown.Max(e => e.Route.Length) + 2);
        var handlerWidth = Math.Min(44, shown.Max(e => e.HandlerDisplay.Length) + 2);
        foreach (var e in shown)
        {
            var tags = e.Tags.Count == 0 ? "" : " [" + string.Join(", ", e.Tags) + "]";
            o.Line($"{Output.Pad(e.Verb, verbWidth)}{Output.Pad(e.Route, routeWidth)}{Output.Pad(e.HandlerDisplay, handlerWidth)}{e.Location}{tags}");
        }

        if (list.Count > shown.Count)
            o.Line($"… {list.Count - shown.Count} more; narrow with filter (e.g. \"GET /api/orders\") or project.");
        if (conventionalActions > 0) o.Line(ConventionalNote(conventionalActions));

        return o.Render("Narrow with filter or project.");
    }

    private static string ConventionalNote(int count)
        => $"{Output.Plural(count, "controller action")} without attribute routes not listed (conventional routing is not evaluated).";

    // ---- DI ----

    public static List<DiRow> FromIndex(SolutionView view, DiIndex index)
        => index.All.Select(r =>
            {
                var span = r.Location.GetLineSpan();
                return new DiRow(
                    SymbolText.Id(r.Service), r.Implementation is null ? null : SymbolText.Id(r.Implementation),
                    r.Lifetime, r.Kind, RegistrationText(r), view.RelativePath(span.Path), span.StartLinePosition.Line + 1,
                    view.ProjectOf(r.Location) is { } p ? SolutionView.DisplayName(p) : null, r.Via);
            })
            .ToList();

    private static string RegistrationText(DiRegistration r)
    {
        var service = SymbolText.TypeName(r.Service);
        var text = r.Implementation is null || SymbolEqualityComparer.Default.Equals(r.Implementation, r.Service)
            ? service
            : $"{service} ⇒ {SymbolText.TypeName(r.Implementation)}";
        return r.Kind is "type" ? text : $"{text}  [{r.Kind}]";
    }

    /// <summary>The di_registrations tool's list text (no service filter) for rows already filtered by project.</summary>
    public static string RenderRegistrations(IReadOnlyList<DiRow> registrations, string? projectFilter, int limit, int budget)
    {
        var o = new Output(budget);
        if (registrations.Count == 0)
        {
            o.Line(projectFilter is null
                ? "No IServiceCollection registrations found in the solution."
                : $"No IServiceCollection registrations in {projectFilter}.");
            return o.Render();
        }

        var files = registrations.GroupBy(r => r.Path).ToList();
        o.Line($"{Output.Plural(registrations.Count, "registration")} in {Output.Plural(files.Count, "file")} (Service ⇒ Implementation)");
        var shown = 0;
        foreach (var file in files)
        {
            var regs = file.ToList();
            var sharedVia = regs.Select(r => r.Via).Distinct().Count() == 1 ? regs[0].Via : null;
            var header = $"{file.Key}  ({regs[0].Project ?? "?"})";
            if (sharedVia is not null) header += $"  via {sharedVia}";
            o.Line(header);
            foreach (var r in regs)
            {
                if (shown++ >= limit) break;
                var line = $"  {Output.Pad(r.Line.ToString(System.Globalization.CultureInfo.InvariantCulture), 5)}{Output.Pad(r.Lifetime, 10)}{r.Text}";
                if (sharedVia is null && r.Via is not null) line += $"  via {r.Via}";
                o.Line(line);
            }

            if (shown >= limit) break;
        }

        if (registrations.Count > limit)
            o.Line($"… {registrations.Count - limit} more registrations not listed (limit={limit}).");
        return o.Render("Pass service=<type> for one service, or project=<name>.");
    }

    // ---- messages ----

    /// <summary>
    /// Every message that has a handler or is dispatched, ordered by name. A dispatch typed as a base
    /// type or type parameter (<c>Publish(INotification)</c>, <c>Send(T)</c>) is not a message of its own.
    /// </summary>
    public static List<MessageRow> FromIndex(SolutionView view, MessageHandlerIndex index)
    {
        var messages = index.Handlers.Select(h => (ITypeSymbol)h.Message)
            .Concat(index.Dispatches.Select(d => d.Message).Where(m => !MessageHandlerIndex.IsDynamic(m)))
            .GroupBy(m => SymbolText.Id(m.OriginalDefinition))
            .Select(g => g.First().OriginalDefinition)
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ToList();
        return messages.Select(m => ToRow(view, index, m)).ToList();
    }

    public static MessageRow ToRow(SolutionView view, MessageHandlerIndex index, ITypeSymbol message)
    {
        var handlers = index.ForMessage(message);
        var dispatches = index.DispatchesOf(message);
        var dispatchRows = dispatches.Select(d => new MessageDispatchRow(
                d.Kind switch { "notification" => "published", "stream" => "streamed", _ => "sent" },
                d.Caller is null ? "?" : CallerName(d.Caller),
                view.Format(d.Location)))
            .ToList();
        if (dispatches.Count == 0)
        {
            // Re-sent by a generic wrapper handler (IdentifiedCommandHandler<T, R>: Send(message.Command)).
            dispatchRows.AddRange(index.ForwardedDispatchesOf(message).Select(f => new MessageDispatchRow(
                "sent", f.Wrapper.Display, view.Format(f.Dispatch.Location))));
        }

        if (dispatchRows.Count == 0 && !MessageHandlerIndex.IsDynamic(message))
        {
            // Domain events: created in an entity, collected, then published through a base-typed argument.
            var via = index.DynamicDispatchesOf(message)
                .Select(d => d.Caller is null ? "?" : CallerName(d.Caller))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (via.Count > 0)
            {
                dispatchRows.AddRange(index.CreationsOf(message).Select(c => new MessageDispatchRow(
                    DynamicVerb,
                    $"created in {(c.Caller is null ? "?" : CallerName(c.Caller))}; dispatched via {string.Join(", ", via)}",
                    view.Format(c.Location))));
            }
        }

        var kind = handlers.Count > 0 ? handlers[0].Kind : dispatches.Count > 0 ? dispatches[0].Kind : "message";
        var response = handlers.FirstOrDefault(h => h.Response is not null)?.Response;
        return new MessageRow(
            SymbolText.Id(message.OriginalDefinition),
            SymbolText.TypeName(message),
            kind,
            response is null ? null : SymbolText.TypeName(response),
            view.Format(message),
            handlers.Select(h => new MessageHandlerRow(SymbolText.Id(h.Handler), h.Display, view.Format(h.Handle), IsTest(view, h.Handle))).ToList(),
            dispatchRows);
    }

    /// <summary>Verb of a dispatch row for a message that is created, then published through a base-typed argument.</summary>
    private const string DynamicVerb = "published dynamically";

    /// <summary>"Type.Member" for a dispatch site's enclosing member, as the callers tool names it.</summary>
    private static string CallerName(ISymbol caller)
        => caller is IMethodSymbol { Name: WellKnownMemberNames.TopLevelStatementsEntryPointMethodName }
            ? "(top-level statements)"
            : SymbolText.MemberName(caller);

    private static bool IsTest(SolutionView view, ISymbol symbol)
        => symbol.Locations.FirstOrDefault(l => l.IsInSource) is { } l && view.ProjectOf(l) is { } p && view.IsTestProject(p);

    /// <summary>The message_handlers tool's text. <paramref name="forOneMessage"/> is true when answering for one message (no count header).</summary>
    public static string RenderMessages(IReadOnlyList<MessageRow> messages, int handlerCount, bool forOneMessage, int limit, int budget)
    {
        var o = new Output(budget);
        if (messages.Count == 0)
        {
            o.Line("No MediatR-style handlers (IRequestHandler / INotificationHandler / IStreamRequestHandler) or Send/Publish calls found.");
            return o.Render();
        }

        if (!forOneMessage)
            o.Line($"{Output.Plural(messages.Count, "message")}, {Output.Plural(handlerCount, "handler")}");

        foreach (var m in messages.Take(limit))
        {
            var head = $"{m.Kind}  {m.Display}";
            if (m.Response is not null) head += $" → {m.Response}";
            o.Line($"{head}  {m.Location}");

            if (m.Handlers.Count == 0) o.Line("  ⚠ no handler found in the solution");
            foreach (var h in m.Handlers)
                o.Line($"  ⇒ {h.Display}  {h.Location}{(h.IsTest ? " [test]" : "")}");

            if (m.Dispatches.Count == 0) o.Line("  never sent/published in the solution");
            foreach (var d in m.Dispatches)
            {
                o.Line(d.Verb == DynamicVerb
                    ? $"  {d.Verb} ({d.Caller})  {d.Location}"
                    : $"  {d.Verb} from {d.Caller}  {d.Location}");
            }
        }

        if (messages.Count > limit)
            o.Line($"… {messages.Count - limit} more messages not listed (limit={limit}).");
        return o.Render("Pass message=<type> for one message.");
    }

    /// <summary>
    /// One line per message (handlers by name, number of send/publish sites), for listings where the
    /// full form would not fit the budget.
    /// </summary>
    public static string RenderMessagesCompact(IReadOnlyList<MessageRow> messages, int handlerCount, int limit, int budget)
    {
        var o = new Output(budget);
        o.Line($"{Output.Plural(messages.Count, "message")}, {Output.Plural(handlerCount, "handler")} (compact; message=<type> for locations and send sites)");
        foreach (var m in messages.Take(limit))
        {
            var head = $"{m.Kind}  {m.Display}" + (m.Response is null ? "" : $" → {m.Response}");
            var production = m.Handlers.Where(h => !h.IsTest).Select(h => h.Display).ToList();
            var handlers = production.Count switch
            {
                0 => "⚠ no handler",
                <= 3 => string.Join(", ", production),
                _ => $"{production.Count} handlers",
            };
            var sites = m.Dispatches.Count == 0 ? "never sent/published" : Output.Plural(m.Dispatches.Count, "send/publish site");
            o.Line($"  {head}  ⇒ {handlers} · {sites}");
        }

        if (messages.Count > limit)
            o.Line($"  … {messages.Count - limit} more messages not listed (limit={limit}).");
        return o.Render("Pass message=<type> for one message.");
    }
}
