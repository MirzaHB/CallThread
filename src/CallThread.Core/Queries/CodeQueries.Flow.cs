using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using CallThread.Core.Formatting;
using CallThread.Core.Frameworks;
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
        string start, int depth = 4, bool includeExternal = false, int limit = 80, CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        depth = Math.Clamp(depth, 1, 8);
        var context = await FlowContext.CreateAsync(view, includeExternal, Math.Max(1, limit), ct).ConfigureAwait(false);

        var o = new Output(Budget);
        var (root, rootMember, problem, branches) = await ResolveFlowStartAsync(context, start, ct).ConfigureAwait(false);
        if (problem is not null) return problem;

        o.Line(root!);
        var tree = new TreeNode("");
        if (rootMember is not null)
        {
            context.Expanded.Add(SymbolText.Id(rootMember));
            await AddFlowAsync(context, tree, rootMember, depth, [SymbolText.Id(rootMember)], ct).ConfigureAwait(false);
        }

        foreach (var branch in branches ?? [])
        {
            context.Nodes++;
            await AddFollowAsync(context, tree, $"{SymbolText.MemberName(branch)}  {view.Format(branch)}", branch, depth + 1, [], ct).ConfigureAwait(false);
        }

        if (tree.Children.Count == 0 && rootMember is not null)
            o.Line("└─ (no calls into the solution)");
        RenderTree(o, tree);

        var footer = $"depth {depth} · {Output.Plural(context.Nodes, "node")}";
        if (context.HiddenExternal > 0)
            footer += $" · {Output.Plural(context.HiddenExternal, "framework call")} hidden (includeExternal=true to list)";
        o.Line(footer);
        if (context.Truncated)
            o.Line($"… stopped at limit={context.Limit} nodes. Lower depth or trace a deeper member.");
        return o.Render("Lower depth or trace a deeper member.");
    });

    /// <summary>Shared state for one flow walk (also used by feature_map's shallow scan).</summary>
    private sealed class FlowContext
    {
        private FlowContext(SolutionView view, DiIndex di, MessageHandlerIndex messages, EndpointIndex endpoints, EfModelIndex ef, bool includeExternal, int limit)
        {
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
        public bool Truncated { get; set; }
        public HashSet<string> Expanded { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ExternalSeen { get; } = new(StringComparer.Ordinal);

        public static async Task<FlowContext> CreateAsync(SolutionView view, bool includeExternal, int limit, CancellationToken ct)
        {
            var di = DiIndex.GetAsync(view, ct);
            var messages = MessageHandlerIndex.GetAsync(view, ct);
            var endpoints = EndpointIndex.GetAsync(view, ct);
            var ef = EfModelIndex.GetAsync(view, ct);
            await Task.WhenAll(di, messages, endpoints, ef).ConfigureAwait(false);
            return new FlowContext(view, di.Result, messages.Result, endpoints.Result, ef.Result, includeExternal, limit);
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
    }

    /// <summary>One thing a member does that the flow shows: a call, a message dispatch, an EF or HTTP access.</summary>
    private sealed record FlowStep(FlowStepKind Kind, ISymbol Symbol, ITypeSymbol? Type = null, string? Detail = null);

    private static async Task<(string? Root, ISymbol? Member, string? Problem, List<ISymbol>? Branches)> ResolveFlowStartAsync(FlowContext context, string start, CancellationToken ct)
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
                return (root, e.Handler.OriginalDefinition, null, null);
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

        // 2. A symbol: method/property, or a message type.
        var (symbol, problem) = await ResolveOneAsync(view, start, ct).ConfigureAwait(false);
        if (symbol is null) return (null, null, problem, null);

        if (symbol is INamedTypeSymbol type)
        {
            var handlers = context.Messages.ForMessage(type);
            if (handlers.Count == 1)
            {
                var h = handlers[0];
                return ($"{type.Name} ({h.Kind}) ⇒ {SymbolText.MemberName(h.Handle)}  {view.Format(h.Handle)}", h.Handle.OriginalDefinition, null, null);
            }

            if (handlers.Count > 1)
            {
                // Several notification handlers: each is traced as its own branch.
                var ordered = handlers.OrderBy(h => h.Handler.Name, StringComparer.Ordinal).ToList();
                return ($"{type.Name} ({handlers[0].Kind}) ⇒ {string.Join(", ", ordered.Select(h => h.Handler.Name))}",
                    null, null, ordered.Select(h => (ISymbol)h.Handle.OriginalDefinition).ToList());
            }

            return (null, null, $"{SymbolText.Kind(type)} {type.Name} is a type. Pass a method (e.g. {type.Name}.SomeMethod), an endpoint (\"POST /api/x\") or a message type with handlers.", null);
        }

        if (!IsCallable(symbol))
            return (null, null, $"{SymbolText.MemberName(symbol)} is a {SymbolText.Kind(symbol)}. trace_flow starts from an endpoint, a method or a message type.", null);

        var member = NormalizeCallable(symbol);
        var routes = member is IMethodSymbol m ? context.Endpoints.ForHandler(m) : [];
        var routeText = routes.Count > 0 ? "  (" + string.Join(", ", routes.Select(r => $"{r.Verb} {r.Route}")) + ")" : "";

        if (!HasBody(member))
        {
            var (chosen, note) = await ResolveDispatchAsync(context, member, ct).ConfigureAwait(false);
            if (chosen is null)
                return (null, null, $"{SymbolText.MemberName(member)} has no body; {note}. Pass an implementation.", null);
            return ($"{SymbolText.MemberName(member)} ⇒ {chosen.ContainingType.Name} {note}  {view.Format(chosen)}{routeText}", chosen, null, null);
        }

        return ($"{SymbolText.MemberName(member)}  {view.Format(member)}{routeText}", member, null, null);
    }

    private static bool LooksLikeRoute(string s)
    {
        var first = s.Split(' ', 2)[0].ToUpperInvariant();
        return s.StartsWith('/') || s.StartsWith("api/", StringComparison.OrdinalIgnoreCase)
            || first is "GET" or "POST" or "PUT" or "DELETE" or "PATCH" or "HEAD" or "OPTIONS";
    }

    private static string Tags(IReadOnlyList<string> tags) => tags.Count == 0 ? "" : " [" + string.Join(", ", tags) + "]";

    private static async Task AddFlowAsync(FlowContext context, TreeNode parent, ISymbol member, int remaining, List<string> path, CancellationToken ct)
    {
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
                    await AddDispatchAsync(context, parent, step, remaining, path, ct).ConfigureAwait(false);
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
            await AddFollowAsync(context, parent, text, follow, remaining, path, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Adds a node and, when there is code to follow and depth left, its own flow.</summary>
    private static async Task AddFollowAsync(FlowContext context, TreeNode parent, string text, ISymbol? follow, int remaining, List<string> path, CancellationToken ct)
    {
        var followId = follow is null ? null : SymbolText.Id(follow);
        if (followId is not null && path.Contains(followId))
        {
            parent.Add(text + "  ↻ recursive");
            return;
        }

        var node = parent.Add(text);
        if (follow is null || remaining <= 1) return;
        if (!context.Expanded.Add(followId!))
        {
            node.Text += "  (see above)";
            return;
        }

        await AddFlowAsync(context, node, follow, remaining - 1, [.. path, followId!], ct).ConfigureAwait(false);
    }

    private static async Task AddDispatchAsync(FlowContext context, TreeNode parent, FlowStep step, int remaining, List<string> path, CancellationToken ct)
    {
        context.Nodes++;
        var message = step.Type!;
        var call = $"{step.Symbol.ContainingType.Name}.{step.Symbol.Name}({message.Name})";
        var handlers = context.Messages.ForMessage(message)
            .Where(h => !IsInTestProject(context.View, h.Handle))
            .OrderBy(h => h.Handler.Name, StringComparer.Ordinal)
            .ToList();
        if (handlers.Count == 0)
        {
            parent.Add($"{call} ⇒ (no handler found in the solution)");
            return;
        }

        if (handlers.Count == 1)
        {
            var h = handlers[0];
            await AddFollowAsync(context, parent, $"{call} ⇒ {SymbolText.MemberName(h.Handle)}  {context.View.Format(h.Handle)}",
                h.Handle.OriginalDefinition, remaining, path, ct).ConfigureAwait(false);
            return;
        }

        var node = parent.Add($"{call} ⇒ {string.Join(", ", handlers.Select(h => h.Handler.Name))}");
        foreach (var h in handlers)
        {
            if (context.Nodes >= context.Limit)
            {
                context.Truncated = true;
                return;
            }

            context.Nodes++;
            await AddFollowAsync(context, node, $"{SymbolText.MemberName(h.Handle)}  {context.View.Format(h.Handle)}",
                h.Handle.OriginalDefinition, remaining, path, ct).ConfigureAwait(false);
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
                    _ => SymbolText.Id(step.Symbol),
                };
                if (step.Kind is FlowStepKind.Call or FlowStepKind.Getter && key == selfId && step.Symbol is not IMethodSymbol) continue;
                if (seen.Add(key)) result.Add(step);
            }
        }

        return result;

        FlowStep? Classify(SyntaxNode node, SemanticModel model)
        {
            switch (node)
            {
                case InvocationExpressionSyntax invocation:
                {
                    if (MessageHandlerIndex.TryGetDispatchedMessage(invocation, model, out var message, out _, ct))
                        return new FlowStep(FlowStepKind.Dispatch, model.GetSymbolInfo(invocation, ct).Symbol!, message);
                    var symbol = ResolveSymbol(model.GetSymbolInfo(invocation, ct));
                    if (symbol is null) return null;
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
                    return new FlowStep(FlowStepKind.Call, symbol);
                }

                case BaseObjectCreationExpressionSyntax creation:
                {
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
