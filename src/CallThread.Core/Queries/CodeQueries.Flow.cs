using CallThread.Core.Formatting;
using CallThread.Core.Frameworks;
using CallThread.Core.Frameworks.Boundaries;
using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>
    /// Follows a feature from an entry point (HTTP endpoint, method or message type) down through the
    /// code, resolving interface calls through DI registrations, MediatR Send/Publish to their handlers,
    /// and annotating EF Core and outgoing HTTP calls.
    /// </summary>
    public Task<string> TraceFlowAsync(
        string start, int depth = 4, bool includeExternal = false, int limit = 80, bool bodies = false, int maxBodyLines = 200,
        CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        depth = Math.Clamp(depth, 1, 8);
        var context = await FlowContext.CreateAsync(view, includeExternal, Math.Max(1, limit), ct).ConfigureAwait(false);

        maxBodyLines = Math.Clamp(maxBodyLines, 10, 2000);
        var o = new Output(bodies ? Budget + (maxBodyLines * 120) : Budget);
        var (root, rootMember, problem, branches) = await ResolveFlowStartAsync(context, start, ct).ConfigureAwait(false);
        if (problem is not null) return problem;

        o.Line(root!);
        var tree = new TreeNode("");
        if (rootMember is not null)
        {
            var (member, bindings) = rootMember.Value;
            var key = FlowKey(member, bindings);
            context.Expanded.Add(key);
            context.RootMembers.Add(SymbolText.Id(member.OriginalDefinition));
            await AddFlowAsync(context, tree, member, depth, [key], ct, bindings).ConfigureAwait(false);
        }

        foreach (var (branch, text, bindings) in branches ?? [])
        {
            context.Nodes++;
            context.RootMembers.Add(SymbolText.Id(branch.OriginalDefinition));
            // Each branch (a handler in another service, another subscriber) is its own segment.
            var previous = context.EnterSegment();
            await AddFollowAsync(context, tree, $"{text}  {view.Format(branch)}", branch, depth + 1, [], ct, bindings).ConfigureAwait(false);
            context.LeaveSegment(previous);
        }

        if (tree.Children.Count == 0 && rootMember is not null)
            o.Line("└─ (no calls into the solution)");
        RenderTree(o, tree);

        var footer = $"depth {depth}{(context.FreeHopsUsed > 0 ? " (Send/Publish and cross-service hops don't use depth)" : "")} · {Output.Plural(context.Nodes, "node")}";
        if (context.HiddenExternal > 0)
            footer += $" · {Output.Plural(context.HiddenExternal, "framework call")} hidden (includeExternal=true to list)";
        if (context.HiddenGenerated > 0)
            footer += $" · {Output.Plural(context.HiddenGenerated, "generated-code call")} hidden";
        if (context.HiddenHelpers > 0)
            footer += $" · {Output.Plural(context.HiddenHelpers, "helper call")} hidden (getters, static helpers, exception constructors)";
        o.Line(footer);
        if (context.Truncated)
            o.Line($"… stopped at limit={context.Limit} nodes. Lower depth or trace a deeper member.");
        if (bodies)
            await WriteRouteBodiesAsync(view, o, context, maxBodyLines, ct).ConfigureAwait(false);
        return o.Render("Lower depth or trace a deeper member.");
    });

    private static async Task<(string? Root, (ISymbol Member, TypeBindings Bindings)? Member, string? Problem, List<(ISymbol Member, string Text, TypeBindings Bindings)>? Branches)> ResolveFlowStartAsync(
        FlowContext context, string start, CancellationToken ct)
    {
        var view = context.View;
        start = start.Trim();

        // 1. HTTP endpoint: "POST /api/orders", "/api/orders/42", "api/orders".
        if (LooksLikeRoute(start))
        {
            var endpoints = context.Endpoints.Find(start);
            var distinctHandlers = endpoints.Select(e => e.Handler is null ? e.HandlerDisplay : SymbolText.Id(e.Handler)).Distinct().Count();
            if (endpoints.Count == 1 || (endpoints.Count > 1 && distinctHandlers == 1))
            {
                var e = endpoints[0];
                var root = $"{e.Verb} {e.Route} → {e.HandlerDisplay}  {view.Format(e.Location)}{Tags(e.Tags)}";
                if (e.Handler is null)
                    return (root + "\n(handler is an inline lambda; read it with get_source on the enclosing method)", null, null, null);
                return (root, (e.Handler.OriginalDefinition, TypeBindings.Empty), null, null);
            }

            if (endpoints.Count > 1)
            {
                var o = new Output(4000);
                o.Line($"'{start}' matches {endpoints.Count} endpoints. Call again with one of these:");
                foreach (var e in endpoints.Take(20))
                    o.Line($"  {e.Verb} {e.Route}  {e.HandlerDisplay}");
                return (null, null, o.Render(), null);
            }

            if (start.Contains('/', StringComparison.Ordinal))
                return (null, null, NoEndpoint(start, context.Endpoints), null);
        }

        // 2. An integration event (often declared once per service): every bus handler, matched by name.
        var bus = await BusIndex.GetAsync(view, ct).ConfigureAwait(false);
        var busHandlers = bus.HandlersOf(BusName(start)).Where(h => !h.IsTest).ToList();
        if (busHandlers.Count > 0)
        {
            return ($"{BusName(start)} (bus event, matched by name) ⇒ {string.Join(", ", busHandlers.Select(h => h.Display))}", null, null,
                busHandlers.Select(h => ((ISymbol)h.Handle.OriginalDefinition, h.Display, TypeBindings.Empty)).ToList());
        }

        // 3. A symbol: method/property, or a message type.
        var (symbol, problem) = await ResolveOneAsync(view, start, ct).ConfigureAwait(false);
        if (symbol is null) return (null, null, problem, null);
        if (symbol is IEventSymbol raised) return await EventFlowStartAsync(context, raised, ct).ConfigureAwait(false);

        if (symbol is INamedTypeSymbol type)
        {
            var handlers = MatchHandlers(context, type, includeTests: true);
            if (handlers.Count == 1)
            {
                var (h, bindings) = handlers[0];
                return ($"{type.Name} ({h.Kind}) ⇒ {h.Display}  {view.Format(h.Handle)}", (h.Handle.OriginalDefinition, HandlerBindings(h, bindings)), null, null);
            }

            if (handlers.Count > 1)
            {
                // Several handlers (notification handlers, or closed handlers of a generic wrapper): each is its own branch.
                return ($"{type.Name} ({handlers[0].Handler.Kind}) ⇒ {string.Join(", ", handlers.Select(h => h.Handler.Handler.Name))}",
                    null, null, handlers.Select(h => ((ISymbol)h.Handler.Handle.OriginalDefinition, h.Handler.Display, HandlerBindings(h.Handler, h.Bindings))).ToList());
            }

            if (HostedServiceEntry(type) is { } entry)
                return ($"{type.Name} (hosted service) → {SymbolText.MemberName(entry)}  {view.Format(entry)}", (entry.OriginalDefinition, TypeBindings.Empty), null, null);

            return (null, null, $"{SymbolText.Kind(type)} {type.Name} is a type. Pass a method (e.g. {type.Name}.SomeMethod), an endpoint (\"POST /api/x\"), a message or event type with handlers, or a hosted service.", null);
        }

        if (!IsCallable(symbol))
            return (null, null, $"{SymbolText.MemberName(symbol)} is a {SymbolText.Kind(symbol)}. trace_flow starts from an endpoint, a method, a message or event, or a hosted service.", null);

        var member = NormalizeCallable(symbol);
        var routes = member is IMethodSymbol m ? context.Endpoints.ForHandler(m) : [];
        var routeText = routes.Count > 0 ? "  (" + string.Join(", ", routes.Select(r => $"{r.Verb} {r.Route}")) + ")" : "";

        if (!HasBody(member))
        {
            var (chosen, note) = await ResolveDispatchAsync(context, member, ct).ConfigureAwait(false);
            if (chosen is null)
                return (null, null, $"{SymbolText.MemberName(member)} has no body; {note}. Pass an implementation.", null);
            return ($"{SymbolText.MemberName(member)} ⇒ {chosen.ContainingType.Name} {note}  {view.Format(chosen)}{routeText}", (chosen, TypeBindings.Empty), null, null);
        }

        return ($"{SymbolText.MemberName(member)}  {view.Format(member)}{routeText}", (member, TypeBindings.Empty), null, null);
    }

    /// <summary>
    /// The method a hosted service runs: <c>ExecuteAsync</c> for a <c>BackgroundService</c>, else
    /// <c>StartAsync</c> of an <c>IHostedService</c>; declared in the type or a base class with source.
    /// </summary>
    private static IMethodSymbol? HostedServiceEntry(INamedTypeSymbol type)
    {
        if (!type.AllInterfaces.Any(i => i.Name == "IHostedService" && i.ContainingNamespace?.ToDisplayString() == "Microsoft.Extensions.Hosting"))
            return null;
        foreach (var name in new[] { "ExecuteAsync", "StartAsync" })
        {
            for (var t = type; t is not null; t = t.BaseType)
            {
                var method = t.GetMembers(name).OfType<IMethodSymbol>().FirstOrDefault(m => HasBody(m));
                if (method is not null) return method;
            }
        }

        return null;
    }

    private static string NoEndpoint(string start, EndpointIndex endpoints)
    {
        const int Shown = 40;
        var known = endpoints.All.Select(e => $"{e.Verb} {e.Route}").Distinct(StringComparer.Ordinal).ToList();
        if (known.Count == 0) return $"No endpoint matches '{start}'; the solution has no ASP.NET Core endpoints.";
        var more = known.Count > Shown ? $", … (+{known.Count - Shown})" : "";
        return $"No endpoint matches '{start}'. Routes: {string.Join(", ", known.Take(Shown))}{more}";
    }

    private static bool LooksLikeRoute(string s)
    {
        var first = s.Split(' ', 2)[0].ToUpperInvariant();
        return s.StartsWith('/') || s.StartsWith("api/", StringComparison.OrdinalIgnoreCase)
            || first is "GET" or "POST" or "PUT" or "DELETE" or "PATCH" or "HEAD" or "OPTIONS";
    }

    private static string Tags(IReadOnlyList<string> tags) => tags.Count == 0 ? "" : " [" + string.Join(", ", tags) + "]";
}
