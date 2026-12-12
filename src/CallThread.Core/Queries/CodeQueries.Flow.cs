using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using CallThread.Core.Formatting;
using CallThread.Core.Frameworks;
using CallThread.Core.Frameworks.Boundaries;
using CallThread.Core.Symbols;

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
            await AddFlowAsync(context, tree, member, depth, [key], ct, bindings).ConfigureAwait(false);
        }

        foreach (var (branch, text, bindings) in branches ?? [])
        {
            context.Nodes++;
            await AddFollowAsync(context, tree, $"{text}  {view.Format(branch)}", branch, depth + 1, [], ct, bindings).ConfigureAwait(false);
        }

        if (tree.Children.Count == 0 && rootMember is not null)
            o.Line("└─ (no calls into the solution)");
        RenderTree(o, tree);

        var footer = $"depth {depth} · {Output.Plural(context.Nodes, "node")}";
        if (context.HiddenExternal > 0)
            footer += $" · {Output.Plural(context.HiddenExternal, "framework call")} hidden (includeExternal=true to list)";
        if (context.HiddenGenerated > 0)
            footer += $" · {Output.Plural(context.HiddenGenerated, "generated-code call")} hidden";
        o.Line(footer);
        if (context.Truncated)
            o.Line($"… stopped at limit={context.Limit} nodes. Lower depth or trace a deeper member.");
        if (bodies)
            await WriteRouteBodiesAsync(view, o, context.Walked, maxBodyLines, ct).ConfigureAwait(false);
        return o.Render("Lower depth or trace a deeper member.");
    });

    /// <summary>Shared state for one flow walk (also used by feature_map's shallow scan).</summary>
    private sealed class FlowContext
    {
        private FlowContext(SolutionView view, DiIndex di, MessageHandlerIndex messages, EndpointIndex endpoints, EfModelIndex ef, bool includeExternal, int limit)
        {
            BoundaryContext = new FlowBoundaryContext(view, endpoints, messages, di, () => CreatedAlongPath);
            View = view;
            Di = di;
            Messages = messages;
            Endpoints = endpoints;
            Ef = ef;
            IncludeExternal = includeExternal;
            Limit = limit;
        }

        public SolutionView View { get; }
        public DiIndex Di { get; }
        public MessageHandlerIndex Messages { get; }
        public EndpointIndex Endpoints { get; }
        public EfModelIndex Ef { get; }
        public bool IncludeExternal { get; }
        public int Limit { get; }
        public int Nodes { get; set; }
        public int HiddenExternal { get; set; }

        /// <summary>Distinct callees hidden because their only source is generated (protobuf messages, etc.).</summary>
        public int HiddenGenerated { get; set; }

        /// <summary>Members on the route (walked or reached as leaves), in tree order, root first, for <c>bodies=true</c>.</summary>
        public List<ISymbol> Walked { get; } = [];

        private HashSet<string> WalkedKeys { get; } = new(StringComparer.Ordinal);

        public void RecordWalked(ISymbol member)
        {
            if (WalkedKeys.Add(SymbolText.Id(member.OriginalDefinition))) Walked.Add(member.OriginalDefinition);
        }
        public bool Truncated { get; set; }
        public HashSet<string> Expanded { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ExternalSeen { get; } = new(StringComparer.Ordinal);

        public FlowBoundaryContext BoundaryContext { get; }

        /// <summary>Cross-boundary resolvers (HTTP, gRPC, bus, events), one per registered boundary.</summary>
        public IReadOnlyList<IFlowBoundaryResolver> Boundaries { get; private set; } = [];

        /// <summary>Every solution type created with <c>new</c> in the members walked so far, in walk order.</summary>
        public List<MessageCreation> CreatedAlongPath { get; } = [];

        private HashSet<string> CreatedAlongPathKeys { get; } = new(StringComparer.Ordinal);

        public void RecordAnyCreation(INamedTypeSymbol type, Location location, ISymbol member)
        {
            if (CreatedAlongPathKeys.Add(SymbolText.Id(type)))
                CreatedAlongPath.Add(new MessageCreation(type, location, member));
        }

        /// <summary>Notification objects created (<c>new SomeEvent(...)</c>) in the members walked so far, in walk order.</summary>
        public List<MessageCreation> CreatedNotifications { get; } = [];

        private HashSet<string> CreatedKeys { get; } = new(StringComparer.Ordinal);

        public void RecordCreation(INamedTypeSymbol notification, Location location, ISymbol member)
        {
            if (CreatedKeys.Add(SymbolText.Id(notification)))
                CreatedNotifications.Add(new MessageCreation(notification, location, member));
        }

        public static async Task<FlowContext> CreateAsync(SolutionView view, bool includeExternal, int limit, CancellationToken ct)
        {
            var di = DiIndex.GetAsync(view, ct);
            var messages = MessageHandlerIndex.GetAsync(view, ct);
            var endpoints = EndpointIndex.GetAsync(view, ct);
            var ef = EfModelIndex.GetAsync(view, ct);
            await Task.WhenAll(di, messages, endpoints, ef).ConfigureAwait(false);
            var context = new FlowContext(view, di.Result, messages.Result, endpoints.Result, ef.Result, includeExternal, limit);
            var resolvers = await Task.WhenAll(FlowBoundaries.All.Select(b => b.CreateAsync(context.BoundaryContext, ct))).ConfigureAwait(false);
            context.Boundaries = resolvers;
            return context;
        }
    }

    private enum FlowStepKind
    {
        Call,
        Getter,
        Dispatch,
        EfSet,
        EfSave,
        Http,
        Boundary,
    }

    /// <summary>One thing a member does that the flow shows: a call, a message dispatch, an EF or HTTP access.</summary>
    private sealed record FlowStep(FlowStepKind Kind, ISymbol Symbol, ITypeSymbol? Type = null, string? Detail = null)
    {
        /// <summary>The callee as written at the call (constructed with its type arguments), for <see cref="TypeBindings.ForCallee"/>.</summary>
        public ISymbol? Constructed { get; init; }

        /// <summary>For <see cref="FlowStepKind.Boundary"/>: the cross-boundary link.</summary>
        public FlowLink? Link { get; init; }
    }

    /// <summary>A member's identity in one flow walk: its id plus the type arguments it was reached with.</summary>
    private static string FlowKey(ISymbol member, TypeBindings bindings) => SymbolText.Id(member) + bindings.Signature;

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
                return (null, null, $"No endpoint matches '{start}'. Use the endpoints tool to list routes.", null);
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
                return ($"{type.Name} ({h.Kind}) ⇒ {h.Display}  {view.Format(h.Handle)}", (h.Handle.OriginalDefinition, bindings), null, null);
            }

            if (handlers.Count > 1)
            {
                // Several handlers (notification handlers, or closed handlers of a generic wrapper): each is its own branch.
                return ($"{type.Name} ({handlers[0].Handler.Kind}) ⇒ {string.Join(", ", handlers.Select(h => h.Handler.Handler.Name))}",
                    null, null, handlers.Select(h => ((ISymbol)h.Handler.Handle.OriginalDefinition, h.Handler.Display, h.Bindings)).ToList());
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

    /// <summary>True when every source location of the symbol is in a generated file.</summary>
    private static bool IsGeneratedOnly(ISymbol symbol)
    {
        var source = symbol.Locations.Where(l => l.IsInSource).ToList();
        return source.Count > 0 && source.All(SolutionView.IsGenerated);
    }

    /// <summary>
    /// For <c>bodies=true</c>: the source of the walked members (root first, tree order), skipping
    /// generated code, within a shared line budget.
    /// </summary>
    private static async Task WriteRouteBodiesAsync(SolutionView view, Output o, IReadOnlyList<ISymbol> walked, int maxLines, CancellationToken ct)
    {
        var members = walked.Where(m => m.DeclaringSyntaxReferences.Length > 0 && !IsGeneratedOnly(m)).ToList();
        if (members.Count == 0) return;
        o.Line();
        o.Line($"── code of the route ({Output.Plural(members.Count, "member")}, up to {maxLines} lines) ──");
        var remaining = maxLines;
        var shown = 0;
        foreach (var member in members)
        {
            if (remaining <= 0) break;
            remaining = await WriteSourceAsync(view, o, member, remaining, maxLines, ct).ConfigureAwait(false);
            shown++;
        }

        if (shown < members.Count)
        {
            var left = members.Skip(shown).Select(SymbolText.MemberName).ToList();
            o.Line($"… {Output.Plural(left.Count, "member")} not shown (maxBodyLines={maxLines}): {string.Join(", ", left.Take(12))}{(left.Count > 12 ? ", …" : "")}. Read them with get_source.");
        }
    }

    private static bool LooksLikeRoute(string s)
    {
        var first = s.Split(' ', 2)[0].ToUpperInvariant();
        return s.StartsWith('/') || s.StartsWith("api/", StringComparison.OrdinalIgnoreCase)
            || first is "GET" or "POST" or "PUT" or "DELETE" or "PATCH" or "HEAD" or "OPTIONS";
    }

    private static string Tags(IReadOnlyList<string> tags) => tags.Count == 0 ? "" : " [" + string.Join(", ", tags) + "]";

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
            if (callee.ContainingType?.TypeKind == TypeKind.Interface || callee.IsAbstract || (callee.IsVirtual && !HasBody(callee)))
            {
                var (chosen, note) = await ResolveDispatchAsync(context, callee, ct).ConfigureAwait(false);
                follow = chosen;
                dispatch = chosen is null ? $" ⇒ {note}" : $" ⇒ {chosen.ContainingType.Name} {note}";
            }

            var shownAt = follow ?? callee;
            var text = $"{name}{dispatch}  {context.View.Format(shownAt)}";
            var calleeBindings = ReferenceEquals(follow, callee) ? bindings.ForCallee(step.Constructed ?? callee) : TypeBindings.Empty;
            await AddFollowAsync(context, parent, text, follow, remaining, path, ct, calleeBindings).ConfigureAwait(false);
        }
    }

    /// <summary>Adds a node and, when there is code to follow and depth left, its own flow.</summary>
    private static async Task AddFollowAsync(
        FlowContext context, TreeNode parent, string text, ISymbol? follow, int remaining, List<string> path, CancellationToken ct, TypeBindings? bindings = null)
    {
        bindings ??= TypeBindings.Empty;
        var followId = follow is null ? null : FlowKey(follow, bindings);
        if (followId is not null && path.Contains(followId))
        {
            parent.Add(text + "  ↻ recursive");
            return;
        }

        var node = parent.Add(text);
        if (follow is null) return;
        context.RecordWalked(follow);
        if (remaining <= 1) return;
        if (!context.Expanded.Add(followId!))
        {
            node.Text += "  (see above)";
            return;
        }

        await AddFlowAsync(context, node, follow, remaining - 1, [.. path, followId!], ct, bindings).ConfigureAwait(false);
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
                await AddFollowAsync(context, parent, $"{link.Text} ⇒ {t.Text}  {context.View.Format(t.Member)}", t.Member, remaining, path, ct).ConfigureAwait(false);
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
            await AddFollowAsync(context, node, $"⇒ {t.Text}  {context.View.Format(t.Member)}", t.Member, remaining, path, ct).ConfigureAwait(false);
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
            parent.Add($"{call} ⇒ (argument typed {message.Name}: no {message.Name} created along this path; see message_handlers for where they are raised)");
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
            await AddFollowAsync(context, parent, $"{prefix}{h.Display}{suffix}  {context.View.Format(h.Handle)}",
                h.Handle.OriginalDefinition, remaining, path, ct, bindings).ConfigureAwait(false);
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
            await AddFollowAsync(context, node, $"{h.Display}  {context.View.Format(h.Handle)}",
                h.Handle.OriginalDefinition, remaining, path, ct, bindings).ConfigureAwait(false);
        }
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

    /// <summary>The steps of a member body, in source order, de-duplicated.</summary>
    private static async Task<List<FlowStep>> CollectFlowStepsAsync(FlowContext context, ISymbol member, CancellationToken ct)
    {
        var view = context.View;
        var result = new List<FlowStep>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var selfId = SymbolText.Id(member);

        foreach (var reference in member.DeclaringSyntaxReferences.OrderBy(r => r.SyntaxTree.FilePath, StringComparer.Ordinal).ThenBy(r => r.Span.Start))
        {
            var syntax = await reference.GetSyntaxAsync(ct).ConfigureAwait(false);
            if (syntax is TypeDeclarationSyntax) continue; // primary constructor: its "body" is the whole type
            var document = view.Solution.GetDocument(syntax.SyntaxTree);
            if (document is null) continue;
            var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
            if (model is null) continue;

            foreach (var node in syntax.DescendantNodes())
            {
                var step = Classify(node, model);
                if (step is null) continue;
                var key = step.Kind switch
                {
                    FlowStepKind.Dispatch => "dispatch:" + SymbolText.Id(step.Type!),
                    FlowStepKind.EfSet => "ef:" + SymbolText.Id(step.Type!),
                    FlowStepKind.EfSave => "efsave:" + (step.Type is null ? "" : SymbolText.Id(step.Type)),
                    FlowStepKind.Boundary => "boundary:" + step.Link!.Key,
                    _ => SymbolText.Id(step.Symbol),
                };
                if (step.Kind is FlowStepKind.Call or FlowStepKind.Getter && key == selfId && step.Symbol is not IMethodSymbol) continue;
                if (seen.Add(key)) result.Add(step);
            }
        }

        return result;

        FlowStep? Classify(SyntaxNode node, SemanticModel model)
        {
            foreach (var boundary in context.Boundaries)
            {
                if (boundary.Classify(node, model, member, ct) is { } link)
                    return new FlowStep(FlowStepKind.Boundary, member) { Link = link };
            }

            switch (node)
            {
                case InvocationExpressionSyntax invocation:
                {
                    if (MessageHandlerIndex.TryGetDispatchedMessage(invocation, model, out var message, out _, ct))
                        return new FlowStep(FlowStepKind.Dispatch, model.GetSymbolInfo(invocation, ct).Symbol!, message);
                    var symbol = ResolveSymbol(model.GetSymbolInfo(invocation, ct));
                    if (symbol is null) return null;
                    var constructed = symbol;
                    symbol = NormalizeCallee(symbol);
                    if (symbol is IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction or MethodKind.DelegateInvoke })
                        return null;

                    if (EfModelIndex.Classify(symbol) is { } ef)
                    {
                        if (ef.Kind == "save")
                        {
                            var receiver = invocation.Expression is MemberAccessExpressionSyntax access
                                ? model.GetTypeInfo(access.Expression, ct).Type
                                : (model.GetEnclosingSymbol(invocation.SpanStart, ct)?.ContainingType);
                            return new FlowStep(FlowStepKind.EfSave, symbol, receiver);
                        }

                        if (ef.Entity is not null)
                            return new FlowStep(FlowStepKind.EfSet, symbol, ef.Entity, $"{ef.Context.Name}.Set<{ef.Entity.Name}>()");
                    }

                    if (IsHttpClientCall(symbol))
                        return new FlowStep(FlowStepKind.Http, symbol, Detail: UrlArgument(invocation, model));
                    return new FlowStep(FlowStepKind.Call, symbol) { Constructed = constructed };
                }

                case BaseObjectCreationExpressionSyntax creation:
                {
                    // Domain events and other notifications created here may be published later through a
                    // base-typed argument (Publish(INotification)); remember them for that dispatch.
                    if (model.GetTypeInfo(creation, ct).Type is INamedTypeSymbol created)
                    {
                        if (MessageHandlerIndex.IsNotification(created))
                            context.RecordCreation(created, creation.GetLocation(), member);
                        if (created.Locations.Any(l => l.IsInSource))
                            context.RecordAnyCreation(created, creation.GetLocation(), member);
                    }

                    // Only constructors with real code; `new Order { ... }` is data, not flow.
                    if (ResolveSymbol(model.GetSymbolInfo(creation, ct)) is IMethodSymbol ctor && HasExplicitBody(ctor))
                        return new FlowStep(FlowStepKind.Call, ctor.OriginalDefinition);
                    return null;
                }

                case IdentifierNameSyntax identifier when identifier.Parent is not InvocationExpressionSyntax
                    && !(identifier.Parent is MemberAccessExpressionSyntax ma && ma.Name == identifier && ma.Parent is InvocationExpressionSyntax):
                {
                    var symbol = ResolveSymbol(model.GetSymbolInfo(identifier, ct));
                    if (symbol is IPropertySymbol property)
                    {
                        if (EfModelIndex.Classify(property) is { Kind: "dbset", Entity: { } entity })
                        {
                            var receiver = identifier.Parent is MemberAccessExpressionSyntax access && access.Name == identifier
                                ? model.GetTypeInfo(access.Expression, ct).Type?.Name
                                : property.ContainingType.Name;
                            return new FlowStep(FlowStepKind.EfSet, property, entity, $"{receiver}.{property.Name}");
                        }

                        if (IsComputed(property))
                            return new FlowStep(FlowStepKind.Getter, property.OriginalDefinition);
                    }

                    return null;
                }

                default:
                    return null;
            }
        }
    }

    private static ISymbol? ResolveSymbol(SymbolInfo info) => info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);

    private static bool HasExplicitBody(IMethodSymbol method)
        => method.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is ConstructorDeclarationSyntax { Body: not null } or ConstructorDeclarationSyntax { ExpressionBody: not null });

    private static bool IsHttpClientCall(ISymbol symbol)
    {
        var type = symbol is IMethodSymbol { ReducedFrom: { } reduced } ? reduced.ContainingType : symbol.ContainingType;
        if (type is null) return false;
        var ns = type.ContainingNamespace?.ToDisplayString();
        if (ns is not ("System.Net.Http" or "System.Net.Http.Json")) return false;
        if (type.Name == "HttpClient") return true;

        // Extension methods such as GetFromJsonAsync(this HttpClient ...).
        return symbol is IMethodSymbol method && (method.ReducedFrom ?? method) is { IsExtensionMethod: true } ext
               && ext.Parameters.FirstOrDefault()?.Type.Name == "HttpClient";
    }

    /// <summary>The URL argument of an HttpClient call when it's written as a string literal or interpolation.</summary>
    private static string? UrlArgument(InvocationExpressionSyntax invocation, SemanticModel model)
    {
        var first = invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression;
        return first switch
        {
            LiteralExpressionSyntax literal when literal.Token.Value is string s => s,
            InterpolatedStringExpressionSyntax interpolated => string.Concat(interpolated.Contents.Select(c => c switch
            {
                InterpolatedStringTextSyntax text => text.TextToken.ValueText,
                InterpolationSyntax hole => "{" + hole.Expression + "}",
                _ => "",
            })),
            _ => null,
        };
    }
}
