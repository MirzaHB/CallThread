using System.Globalization;
using CallThread.Core.Formatting;
using CallThread.Core.Frameworks;
using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>
    /// Who calls a method/property/constructor, as a tree up to <paramref name="depth"/> levels.
    /// Calls made through an interface or base member the target implements/overrides are included, and
    /// a MediatR handler's Handle continues up to where its message is sent, published or raised.
    /// </summary>
    public Task<string> CallersAsync(
        string symbol, int depth = 2, bool includeTests = false, int limit = 60, CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var (target, problem) = await ResolveOneAsync(view, symbol, ct).ConfigureAwait(false);
        if (target is null) return problem!;
        if (!IsCallable(target))
            return $"{SymbolText.MemberName(target)} is a {SymbolText.Kind(target)}. callers works on methods, constructors, properties and events; use find_references for types and fields.";

        depth = Math.Clamp(depth, 1, 6);
        var messages = await MessageHandlerIndex.GetAsync(view, ct).ConfigureAwait(false);
        var state = new CallerWalk(view, messages, includeTests, Math.Max(1, limit));
        var root = new TreeNode("");
        await AddCallersAsync(state, root, NormalizeCallable(target), depth, [SymbolText.Id(target)], ct).ConfigureAwait(false);

        var o = new Output(Budget);
        o.Line($"callers of {SymbolText.Id(target)}  (depth {depth})");
        o.Line($"{SymbolText.MemberName(target)}  {view.Format(target)}");
        if (root.Children.Count == 0)
            o.Line(state.HiddenTests > 0 ? "└─ (only called from tests)" : "└─ (no callers in the solution; entry point, framework-invoked, or unused)");

        var tree = new Output(int.MaxValue);
        RenderTree(tree, root);
        if (o.Length + tree.Length + 200 > Budget && state.DirectByProject.Count > 0)
        {
            // The tree will be cut: say up front how many direct callers there are and where.
            o.Line($"{Output.Plural(root.Children.Count, "direct caller")}: " + string.Join(", ", state.DirectByProject
                .OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                .Select(p => $"{p.Key} {p.Value}")) + ". Tree below is cut at the output budget; lower depth to see all of them.");
        }

        foreach (var line in tree.Lines) o.Line(line);
        if (state.HiddenTests > 0)
            o.Line($"{Output.Plural(state.HiddenTests, "caller")} in test projects hidden; pass includeTests=true to list.");
        if (state.Truncated)
            o.Line($"… stopped at limit={state.Limit} nodes. Lower depth or start from a deeper member.");
        return o.Render("Lower depth or start from a deeper member.");
    });

    private sealed class CallerWalk(SolutionView view, MessageHandlerIndex messages, bool includeTests, int limit)
    {
        public SolutionView View { get; } = view;
        public MessageHandlerIndex Messages { get; } = messages;
        public bool IncludeTests { get; } = includeTests;
        public int Limit { get; } = limit;
        public int Nodes { get; set; }
        public int HiddenTests { get; set; }
        public bool Truncated { get; set; }
        public HashSet<string> Expanded { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> DirectByProject { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A calling member and where it calls. <paramref name="AsHandler"/>: the caller is this (closed) handler's Handle.</summary>
    private sealed record CallSite(ISymbol Caller, string? Via, List<Location> Locations, MessageHandler? AsHandler = null);

    private static async Task AddCallersAsync(
        CallerWalk state, TreeNode parent, ISymbol target, int remaining, List<string> path, CancellationToken ct, MessageHandler? asHandler = null)
    {
        var sites = await FindCallSitesAsync(state.View, target, ct).ConfigureAwait(false);
        sites.AddRange(MessageCallSites(state.Messages, target, asHandler));
        foreach (var site in sites)
        {
            var location = site.Locations[0];
            var project = state.View.ProjectOf(location);
            if (!state.IncludeTests && project is not null && state.View.IsTestProject(project))
            {
                if (path.Count == 1) state.HiddenTests++;
                continue;
            }

            if (state.Nodes >= state.Limit)
            {
                state.Truncated = true;
                return;
            }

            state.Nodes++;
            if (path.Count == 1 && project is not null)
            {
                var projectName = SolutionView.DisplayName(project);
                state.DirectByProject[projectName] = state.DirectByProject.GetValueOrDefault(projectName) + 1;
            }

            var id = SymbolText.Id(site.Caller) + (site.AsHandler is null ? "" : "|" + SymbolText.Id(site.AsHandler.Handler));
            var text = $"{(site.AsHandler is null ? CallerName(site.Caller) : site.AsHandler.Display)}  {state.View.Format(location)}";
            if (site.Locations.Count > 1)
                text += string.Concat(site.Locations.Skip(1).Select(l => "," + SolutionView.Position(l).Line.ToString(CultureInfo.InvariantCulture)));
            if (site.Via is not null) text += $"  via {site.Via}";
            if (project is not null && state.View.IsTestProject(project)) text += " [test]";

            if (path.Contains(id))
            {
                parent.Add(text + "  ↻ recursive");
                continue;
            }

            var node = parent.Add(text);
            if (remaining <= 1 || IsTopLevel(site.Caller)) continue;
            if (!state.Expanded.Add(id))
            {
                node.Text += "  (callers shown above)";
                continue;
            }

            await AddCallersAsync(state, node, site.Caller, remaining - 1, [.. path, id], ct, site.AsHandler).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// When <paramref name="target"/> is a MediatR handler's Handle, the members that send/publish its message
    /// ("via Send(X)"), including through a generic wrapper handler that re-sends its inner command
    /// (<c>IdentifiedCommandHandler&lt;T, R&gt;</c>: <c>Send(message.Command)</c>), and, for a notification only
    /// published through a base-typed argument, the members that create it ("raises X").
    /// </summary>
    private static List<CallSite> MessageCallSites(MessageHandlerIndex index, ISymbol target, MessageHandler? asHandler)
    {
        var targetId = SymbolText.Id(target);
        var handlers = asHandler is not null
            ? [asHandler]
            : index.Handlers.Where(h => SymbolText.Id(h.Handle) == targetId).ToList();
        if (handlers.Count == 0) return [];

        var sites = new List<CallSite>();
        var seen = new HashSet<(string?, int)>();
        foreach (var h in handlers)
        {
            var verb = h.Kind switch { "notification" => "Publish", "stream" => "CreateStream", _ => "Send" };
            var direct = index.DispatchesOf(h.Message)
                .Where(d => TypeBindings.Unify(h.Message, d.Message, new Dictionary<string, ITypeSymbol>(StringComparer.Ordinal)))
                .ToList();
            foreach (var d in direct)
            {
                if (d.Caller is null || !seen.Add(LocationKey(d.Location))) continue;
                sites.Add(new CallSite(NormalizeCallable(d.Caller), $"{verb}({TypeBindings.Display(d.Message)})", [d.Location]));
            }

            // A generic handler forwarding a type-parameter-typed message: Send(message.Command) where Command is T.
            var forwarded = index.ForwardedDispatchesOf(h.Message);
            foreach (var (d, wrapper) in forwarded)
            {
                var sent = MessageHandlerIndex.BoundTypeArgument(wrapper.Handle.ContainingType, (ITypeParameterSymbol)d.Message)!;
                sites.Add(new CallSite(NormalizeCallable(d.Caller!), $"{verb}({TypeBindings.Display(sent)})", [d.Location], wrapper));
            }

            if (direct.Count > 0 || forwarded.Count > 0 || h.Kind != "notification") continue;
            var publishers = index.DynamicDispatchesOf(h.Message)
                .Where(d => d.Caller is not null)
                .Select(d => SymbolText.MemberName(d.Caller!))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (publishers.Count == 0) continue;
            foreach (var c in index.CreationsOf(h.Message))
            {
                if (c.Caller is null || !seen.Add(LocationKey(c.Location))) continue;
                sites.Add(new CallSite(NormalizeCallable(c.Caller), $"new {h.Message.Name} (published dynamically by {string.Join(", ", publishers)})", [c.Location]));
            }
        }

        return sites;

        static (string?, int) LocationKey(Location l) => (l.SourceTree?.FilePath, l.SourceSpan.Start);
    }

    /// <summary>
    /// Call sites of a member, grouped by calling member. Includes calls made through the interface
    /// members it implements and the base members it overrides (dynamic dispatch may land here).
    /// </summary>
    private static async Task<List<CallSite>> FindCallSitesAsync(SolutionView view, ISymbol target, CancellationToken ct)
    {
        var targets = new List<(ISymbol Symbol, string? Via)> { (target, null) };
        for (var ov = Overridden(target); ov is not null; ov = Overridden(ov))
            targets.Add((ov, SymbolText.MemberName(ov)));
        targets.AddRange(ImplementedInterfaceMembers(target).Select(i => (i, (string?)SymbolText.MemberName(i))));

        var byCaller = new Dictionary<string, CallSite>(StringComparer.Ordinal);
        var seenLocations = new HashSet<(string?, int)>();
        foreach (var (symbol, via) in targets)
        {
            var callers = await SymbolFinder.FindCallersAsync(symbol, view.Solution, ct).ConfigureAwait(false);
            foreach (var info in callers)
            {
                var caller = NormalizeCallable(info.CallingSymbol);
                var calledVia = via ?? (info.IsDirect ? null : SymbolText.MemberName(info.CalledSymbol));
                if (calledVia == SymbolText.MemberName(target)) calledVia = null;
                foreach (var location in info.Locations.Where(l => l.IsInSource))
                {
                    if (!seenLocations.Add((location.SourceTree?.FilePath, location.SourceSpan.Start))) continue;
                    var key = SymbolText.Id(caller);
                    if (!byCaller.TryGetValue(key, out var site))
                    {
                        site = new CallSite(caller, calledVia, []);
                        byCaller[key] = site;
                    }

                    site.Locations.Add(location);
                }
            }
        }

        foreach (var site in byCaller.Values)
            site.Locations.Sort((a, b) => a.SourceSpan.Start.CompareTo(b.SourceSpan.Start));

        return byCaller.Values
            .OrderBy(s => s.Locations[0].SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(s => s.Locations[0].SourceSpan.Start)
            .ToList();
    }

    /// <summary>
    /// What a method/property/constructor calls, in source order, as a tree up to <paramref name="depth"/>
    /// levels. Interface and virtual calls list the implementations found in the solution.
    /// </summary>
    public Task<string> CalleesAsync(
        string symbol, int depth = 2, bool includeExternal = false, int limit = 60, CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var (target, problem) = await ResolveOneAsync(view, symbol, ct).ConfigureAwait(false);
        if (target is null) return problem!;
        if (!IsCallable(target))
            return $"{SymbolText.MemberName(target)} is a {SymbolText.Kind(target)}. callees works on methods, constructors and properties; use describe_symbol for a type's members.";

        depth = Math.Clamp(depth, 1, 6);
        var o = new Output(Budget);
        o.Line($"callees of {SymbolText.Id(target)}  (depth {depth}{(includeExternal ? ", external shown" : "")})");

        var start = target;
        if (!HasBody(target))
        {
            var impls = await ConcreteTargetsAsync(view, target, ct).ConfigureAwait(false);
            if (impls.Count != 1)
            {
                o.Line($"{SymbolText.MemberName(target)} has no body ({(target.IsAbstract ? "abstract/interface" : "external")}).");
                if (impls.Count > 1)
                {
                    o.Line("Pick an implementation:");
                    foreach (var impl in impls) o.Line($"  {SymbolText.Id(impl)}  {view.Format(impl)}");
                }

                return o.Render();
            }

            start = impls[0];
            o.Line($"{SymbolText.MemberName(target)} ⇒ {SymbolText.MemberName(start)} (only implementation)");
        }

        var state = new CalleeWalk(view, includeExternal, Math.Max(1, limit));
        var root = new TreeNode("");
        await AddCalleesAsync(state, root, start, depth, [SymbolText.Id(start)], ct).ConfigureAwait(false);

        o.Line($"{SymbolText.MemberName(start)}  {view.Format(start)}");
        if (root.Children.Count == 0)
            o.Line("└─ (no calls into the solution)");
        RenderTree(o, root);
        if (state.HiddenExternal > 0)
            o.Line($"{Output.Plural(state.HiddenExternal, "framework/library call")} hidden; pass includeExternal=true to list.");
        if (state.Truncated)
            o.Line($"… stopped at limit={state.Limit} nodes. Lower depth or start from a deeper member.");
        return o.Render("Lower depth or start from a deeper member.");
    });

    private sealed class CalleeWalk(SolutionView view, bool includeExternal, int limit)
    {
        public SolutionView View { get; } = view;
        public bool IncludeExternal { get; } = includeExternal;
        public int Limit { get; } = limit;
        public int Nodes { get; set; }
        public int HiddenExternal { get; set; }
        public bool Truncated { get; set; }
        public HashSet<string> Expanded { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ExternalSeen { get; } = new(StringComparer.Ordinal);
    }

    private static async Task AddCalleesAsync(CalleeWalk state, TreeNode parent, ISymbol member, int remaining, List<string> path, CancellationToken ct)
    {
        foreach (var (callee, isGetter) in await CollectCalleesAsync(state.View, member, ct).ConfigureAwait(false))
        {
            var external = !callee.Locations.Any(l => l.IsInSource);
            var calleeId = SymbolText.Id(callee);
            if (external && !state.IncludeExternal)
            {
                if (state.ExternalSeen.Add(calleeId)) state.HiddenExternal++;
                continue;
            }

            if (state.Nodes >= state.Limit)
            {
                state.Truncated = true;
                return;
            }

            state.Nodes++;
            var name = CalleeName(callee) + (isGetter ? " [get]" : "");
            if (external)
            {
                parent.Add($"{name}  [external]");
                continue;
            }

            // Virtual dispatch: name the concrete code that can run.
            ISymbol? follow = HasBody(callee) ? callee : null;
            var dispatch = "";
            if (callee.ContainingType?.TypeKind == TypeKind.Interface || callee.IsAbstract || callee.IsVirtual)
            {
                var impls = await ConcreteTargetsAsync(state.View, callee, ct).ConfigureAwait(false);
                var (prod, tests) = SplitTests(state.View, impls);
                if (prod.Count > 0)
                {
                    // ↻ marks an implementation that is already on the current path (recursion through dispatch).
                    dispatch = " ⇒ " + string.Join(", ", prod.Select(i =>
                        i.ContainingType.Name + (path.Contains(SymbolText.Id(i)) ? " ↻" : "")));
                    if (tests > 0) dispatch += $" (+{tests} in tests)";
                }
                else if (tests > 0)
                {
                    dispatch = $" ⇒ ({tests} in tests only)";
                }

                if (!HasBody(callee) && prod.Count == 1) follow = prod[0];
                else if (prod.Count > 1) follow = HasBody(callee) ? callee : null;
            }

            // When the tree continues into the only implementation, point at the code that runs.
            var shownAt = follow is not null && !SymbolEqualityComparer.Default.Equals(follow, callee) ? follow : callee;
            var text = $"{name}{dispatch}  {state.View.Format(shownAt)}";
            var followId = follow is null ? null : SymbolText.Id(follow);
            if (followId is not null && path.Contains(followId))
            {
                parent.Add(text + "  ↻ recursive");
                continue;
            }

            var node = parent.Add(text);
            if (follow is null || remaining <= 1) continue;
            if (!state.Expanded.Add(followId!))
            {
                node.Text += "  (expanded above)";
                continue;
            }

            await AddCalleesAsync(state, node, follow, remaining - 1, [.. path, followId!], ct).ConfigureAwait(false);
        }
    }

    /// <summary>Methods, constructors and computed property getters referenced from a member's bodies, in source order.</summary>
    private static async Task<List<(ISymbol Symbol, bool IsGetter)>> CollectCalleesAsync(SolutionView view, ISymbol member, CancellationToken ct)
    {
        var result = new List<(ISymbol, bool)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var selfId = SymbolText.Id(member);

        foreach (var reference in member.DeclaringSyntaxReferences.OrderBy(r => r.SyntaxTree.FilePath, StringComparer.Ordinal).ThenBy(r => r.Span.Start))
        {
            var syntax = await reference.GetSyntaxAsync(ct).ConfigureAwait(false);
            var document = view.Solution.GetDocument(syntax.SyntaxTree);
            if (document is null) continue;
            var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
            if (model is null) continue;

            foreach (var node in syntax.DescendantNodes())
            {
                ISymbol? symbol = null;
                var isGetter = false;
                switch (node)
                {
                    case InvocationExpressionSyntax invocation:
                        symbol = Resolve(model.GetSymbolInfo(invocation, ct));
                        break;
                    case BaseObjectCreationExpressionSyntax creation:
                        symbol = Resolve(model.GetSymbolInfo(creation, ct));
                        break;
                    case ConstructorInitializerSyntax initializer:
                        symbol = Resolve(model.GetSymbolInfo(initializer, ct));
                        break;
                    case PrimaryConstructorBaseTypeSyntax primaryBase:
                        symbol = Resolve(model.GetSymbolInfo(primaryBase, ct));
                        break;
                    case IdentifierNameSyntax identifier when identifier.Parent is not InvocationExpressionSyntax
                        && !(identifier.Parent is MemberAccessExpressionSyntax ma && ma.Name == identifier && ma.Parent is InvocationExpressionSyntax):
                        {
                            var info = Resolve(model.GetSymbolInfo(identifier, ct));
                            if (info is IPropertySymbol property && IsComputed(property))
                            {
                                symbol = property;
                                isGetter = true;
                            }
                            else if (info is IMethodSymbol { MethodKind: MethodKind.Ordinary } methodGroup && !IsNameOf(identifier))
                            {
                                symbol = methodGroup; // method group, e.g. app.MapPost("/x", Handler.Handle)
                            }

                            break;
                        }
                }

                if (symbol is null) continue;
                symbol = NormalizeCallee(symbol);
                if (symbol is IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction or MethodKind.DelegateInvoke })
                    continue;
                var id = SymbolText.Id(symbol);
                if (id == selfId && symbol is not IMethodSymbol) continue;
                if (seen.Add(id)) result.Add((symbol, isGetter));
            }
        }

        return result;

        static ISymbol? Resolve(SymbolInfo info) => info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);

        static bool IsNameOf(IdentifierNameSyntax id)
            => id.Ancestors().OfType<InvocationExpressionSyntax>().FirstOrDefault() is { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } };
    }

    /// <summary>A property whose getter runs code (not an auto-property or field-like property).</summary>
    private static bool IsComputed(IPropertySymbol property)
    {
        foreach (var reference in property.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax() is PropertyDeclarationSyntax syntax)
            {
                if (syntax.ExpressionBody is not null) return true;
                if (syntax.AccessorList?.Accessors.Any(a => a.Keyword.Text == "get" && (a.Body is not null || a.ExpressionBody is not null)) == true)
                    return true;
            }
        }

        return false;
    }

    private static ISymbol NormalizeCallee(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { ReducedFrom: { } reduced } => reduced.OriginalDefinition,
        _ => symbol.OriginalDefinition,
    };

    /// <summary>Lambdas, local functions and accessors are reported as the member that contains them.</summary>
    private static ISymbol NormalizeCallable(ISymbol symbol)
    {
        while (symbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction } && symbol.ContainingSymbol is { } outer)
            symbol = outer;
        if (symbol is IMethodSymbol { AssociatedSymbol: IPropertySymbol or IEventSymbol } accessor)
            symbol = accessor.AssociatedSymbol!;
        return symbol.OriginalDefinition;
    }

    private static bool IsCallable(ISymbol symbol) => symbol is IMethodSymbol or IPropertySymbol or IEventSymbol;

    private static bool IsTopLevel(ISymbol symbol)
        => symbol is IMethodSymbol { Name: WellKnownMemberNames.TopLevelStatementsEntryPointMethodName };

    private static bool HasBody(ISymbol symbol)
        => symbol.Locations.Any(l => l.IsInSource) && !symbol.IsAbstract && symbol.ContainingType?.TypeKind != TypeKind.Interface
           && !(symbol.IsExtern) && symbol.DeclaringSyntaxReferences.Length > 0;

    /// <summary>Concrete implementations/overrides of an interface, abstract or virtual member found in source.</summary>
    private static async Task<List<ISymbol>> ConcreteTargetsAsync(SolutionView view, ISymbol member, CancellationToken ct)
    {
        var found = new List<ISymbol>();
        if (member.ContainingType?.TypeKind == TypeKind.Interface)
            found.AddRange(await SymbolFinder.FindImplementationsAsync(member, view.Solution, cancellationToken: ct).ConfigureAwait(false));
        else if (member.IsAbstract || member.IsVirtual || member.IsOverride)
            found.AddRange(await SymbolFinder.FindOverridesAsync(member, view.Solution, cancellationToken: ct).ConfigureAwait(false));

        return SymbolResolver.Dedupe(found)
            .Where(s => !s.IsAbstract && s.Locations.Any(l => l.IsInSource))
            .OrderBy(SymbolText.Id, StringComparer.Ordinal)
            .ToList();
    }

    private static (List<ISymbol> Production, int Tests) SplitTests(SolutionView view, List<ISymbol> symbols)
    {
        var production = new List<ISymbol>();
        var tests = 0;
        foreach (var s in symbols)
        {
            var location = s.Locations.FirstOrDefault(l => l.IsInSource);
            if (location is not null && view.ProjectOf(location) is { } project && view.IsTestProject(project)) tests++;
            else production.Add(s);
        }

        return (production, tests);
    }

    private static string CallerName(ISymbol caller)
        => IsTopLevel(caller) ? "(top-level statements)" : SymbolText.MemberName(caller);

    private static string CalleeName(ISymbol callee) => callee switch
    {
        IMethodSymbol { MethodKind: MethodKind.Constructor } ctor => "new " + SymbolText.TypeName(ctor.ContainingType),
        _ => SymbolText.MemberName(callee),
    };
}
