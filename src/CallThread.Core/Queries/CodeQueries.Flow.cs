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

        /// <summary>Helper calls (getters, static helpers, exception constructors) hidden because nothing under them matters to the flow.</summary>
        public int HiddenHelpers { get; set; }

        /// <summary>Ids of members only ever reached as hidden helpers, left out of <c>bodies</c>.</summary>
        public HashSet<string> HiddenMembers { get; } = new(StringComparer.Ordinal);

        /// <summary>Ids of the trace's start member(s): the resolved start and each root branch.</summary>
        public HashSet<string> RootMembers { get; } = new(StringComparer.Ordinal);

        /// <summary>Ids of members reached across a Send/Publish or boundary (handlers, endpoints on the other side): <c>bodies</c> shows them first.</summary>
        public HashSet<string> HopTargets { get; } = new(StringComparer.Ordinal);

        /// <summary>Members on the route (walked or reached as leaves), in tree order, root first, for <c>bodies=true</c>.</summary>
        public List<ISymbol> Walked { get; } = [];

        private HashSet<string> WalkedKeys { get; } = new(StringComparer.Ordinal);

        public void RecordWalked(ISymbol member)
        {
            if (WalkedKeys.Add(SymbolText.Id(member.OriginalDefinition))) Walked.Add(member.OriginalDefinition);
        }
        public bool Truncated { get; set; }
        public HashSet<string> Expanded { get; } = new(StringComparer.Ordinal);

        /// <summary>Expanded members that showed nothing under them: a repeat needs no "(see above)".</summary>
        public HashSet<string> ExpandedEmpty { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ExternalSeen { get; } = new(StringComparer.Ordinal);

        public FlowBoundaryContext BoundaryContext { get; }

        /// <summary>Cross-boundary resolvers (HTTP, gRPC, bus, events), one per registered boundary.</summary>
        public IReadOnlyList<IFlowBoundaryResolver> Boundaries { get; private set; } = [];

        /// <summary>
        /// The current process segment of the walk. Crossing a boundary (HTTP, gRPC, bus, SignalR, C# event)
        /// or starting a root branch enters a new segment, so objects created on one side are never taken
        /// for what the other side publishes through a base-typed argument.
        /// </summary>
        public int Segment { get; private set; }

        private int _lastSegment;

        /// <summary>Enters a fresh segment; returns the one to restore with <see cref="LeaveSegment"/>.</summary>
        public int EnterSegment()
        {
            var previous = Segment;
            Segment = ++_lastSegment;
            return previous;
        }

        public void LeaveSegment(int previous) => Segment = previous;

        /// <summary>Message/boundary hops on the current path that were not charged against the depth.</summary>
        public int FreeHops { get; set; }

        /// <summary>Hops that were walked without using depth, for the footer.</summary>
        public int FreeHopsUsed { get; set; }

        private readonly List<(MessageCreation Creation, int Segment)> _createdAlongPath = [];

        private HashSet<string> CreatedAlongPathKeys { get; } = new(StringComparer.Ordinal);

        /// <summary>Solution types created with <c>new</c> in the members walked so far in the current segment, in walk order.</summary>
        public IReadOnlyList<MessageCreation> CreatedAlongPath
            => _createdAlongPath.Where(c => c.Segment == Segment).Select(c => c.Creation).ToList();

        public void RecordAnyCreation(INamedTypeSymbol type, Location location, ISymbol member)
        {
            if (CreatedAlongPathKeys.Add($"{Segment}|{SymbolText.Id(type)}"))
                _createdAlongPath.Add((new MessageCreation(type, location, member), Segment));
        }

        private readonly List<(MessageCreation Creation, int Segment)> _createdNotifications = [];

        private HashSet<string> CreatedKeys { get; } = new(StringComparer.Ordinal);

        /// <summary>Notification objects created (<c>new SomeEvent(...)</c>) in the members walked so far in the current segment, in walk order.</summary>
        public IReadOnlyList<MessageCreation> CreatedNotifications
            => _createdNotifications.Where(c => c.Segment == Segment).Select(c => c.Creation).ToList();

        public void RecordCreation(INamedTypeSymbol notification, Location location, ISymbol member)
        {
            if (CreatedKeys.Add($"{Segment}|{SymbolText.Id(notification)}"))
                _createdNotifications.Add((new MessageCreation(notification, location, member), Segment));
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

        /// <summary>The call's receiver is <c>this</c> (implicit or explicit, not <c>base</c>), so a known concrete <c>this</c> type applies.</summary>
        public bool OnThis { get; init; }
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
                    var onThis = !symbol.IsStatic && invocation.Expression is IdentifierNameSyntax or GenericNameSyntax
                        or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax };
                    return new FlowStep(FlowStepKind.Call, symbol) { Constructed = constructed, OnThis = onThis };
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
