using CallThread.Core.Frameworks;
using CallThread.Core.Impact;
using CallThread.Core.Symbols;
using CallThread.Core.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    private static readonly string[] Scopes = ["working", "staged", "branch"];

    /// <summary>
    /// What a set of changes can affect: the members/types the diff touches, everything that uses them
    /// (callers up to endpoints, message handlers and hosted services) and what they use (callees, DI
    /// resolutions, EF entities). Shaped by the change_impact contract (vscode/CONTRACT.md, schema 1).
    /// </summary>
    public Task<ChangeImpactResult> ChangeImpactAsync(ChangeImpactRequest request, CancellationToken ct = default)
        => StorageRetry.RunAsync(() => ChangeImpactCoreAsync(request, ct));

    private async Task<ChangeImpactResult> ChangeImpactCoreAsync(ChangeImpactRequest request, CancellationToken ct)
    {
        var scope = string.IsNullOrWhiteSpace(request.Scope) ? "working" : request.Scope.Trim().ToLowerInvariant();
        if (!Scopes.Contains(scope))
            return ChangeImpactResult.Fail($"Unknown scope '{request.Scope}'. Use working, staged or branch.");

        SolutionView view;
        try
        {
            view = await ViewAsync(ct).ConfigureAwait(false);
        }
        catch (WorkspaceNotReadyException e)
        {
            return ChangeImpactResult.Fail(e.Message);
        }

        var root = host.RootDirectory;
        var warnings = new List<string>();
        var gitRoot = await GitDiff.FindRootAsync(root, ct).ConfigureAwait(false);
        var gitAvailable = gitRoot is not null;
        IReadOnlyList<FileChange> files;
        string? oldCommit = null;
        ImpactBase? baseInfo = null;
        var fromIndex = scope == "staged";

        try
        {
            if (request.Changes is not null)
            {
                files = request.Changes;
                if (gitRoot is null)
                {
                    gitRoot = root;
                    fromIndex = false;
                    warnings.Add("not a git repository: change paths are read relative to the solution folder and removed members are not detected");
                }
                else
                {
                    (oldCommit, baseInfo) = await GitDiff.OldSideAsync(gitRoot, scope, request.Base, ct).ConfigureAwait(false);
                }
            }
            else
            {
                if (gitRoot is null)
                    return ChangeImpactResult.Fail($"{root} is not inside a git repository (or git is not installed). Pass `changes` to describe the changes explicitly.");
                var diff = await GitDiff.ComputeAsync(gitRoot, scope, request.Base, ct).ConfigureAwait(false);
                files = diff.Files;
                oldCommit = diff.OldCommit;
                baseInfo = diff.Base;
            }
        }
        catch (GitException e)
        {
            return ChangeImpactResult.Fail(e.Message);
        }

        if (host.IsReloading)
            warnings.Add("project files changed and are being re-evaluated; results use the previous project load");
        if (ProjectHealth.Warning(view, host.LoadMessages) is { } health)
            warnings.AddRange(health.Split('\n').Select(w => w.TrimStart('⚠', ' ')));

        var mapping = await ChangeMapper.MapAsync(view, gitRoot, files, oldCommit, fromIndex, gitAvailable, ct).ConfigureAwait(false);
        warnings.AddRange(mapping.Warnings);

        var newView = mapping.NewSolution == view.Solution ? view : new SolutionView(mapping.NewSolution, root);
        var oldView = mapping.OldSolution == view.Solution ? view : new SolutionView(mapping.OldSolution, root);

        var builder = await ImpactBuilder.CreateAsync(newView, oldView, request, ct).ConfigureAwait(false);
        var impact = await builder.BuildAsync(scope, baseInfo, mapping, warnings, ct).ConfigureAwait(false);
        return new ChangeImpactResult(impact, RenderImpact(impact, builder.HiddenTests), false);
    }

    private sealed class ImpactBuilder
    {
        private readonly SolutionView _new;
        private readonly SolutionView _old;
        private readonly ChangeImpactRequest _request;
        private readonly EndpointIndex _endpoints;
        private readonly MessageHandlerIndex _messages;
        private readonly DiIndex _di;
        private readonly EfModelIndex _ef;
        private readonly ServiceCallIndex _serviceCalls;
        private readonly Dictionary<string, ImpactNode> _nodes = new(StringComparer.Ordinal);
        private readonly List<ImpactEdge> _edges = [];
        private readonly HashSet<(string, string, string)> _edgeKeys = [];
        private readonly HashSet<string> _expandedUp = new(StringComparer.Ordinal);
        private readonly HashSet<string> _expandedDown = new(StringComparer.Ordinal);
        private readonly HashSet<string> _hiddenTestCallers = new(StringComparer.Ordinal);
        private readonly int _depth;
        private readonly int _calleeDepth;
        private readonly int _maxNodes;
        private readonly int _walkCap;
        private bool _walkTruncated;

        private ImpactBuilder(SolutionView newView, SolutionView oldView, ChangeImpactRequest request,
            EndpointIndex endpoints, MessageHandlerIndex messages, DiIndex di, EfModelIndex ef, ServiceCallIndex serviceCalls)
        {
            _new = newView;
            _old = oldView;
            _request = request;
            _endpoints = endpoints;
            _messages = messages;
            _di = di;
            _ef = ef;
            _serviceCalls = serviceCalls;
            _depth = Math.Clamp(request.Depth, 0, 12);
            _calleeDepth = Math.Clamp(request.CalleeDepth, 0, 6);
            _maxNodes = Math.Max(1, request.MaxNodes);
            _walkCap = Math.Max(_maxNodes * 2 + 50, 100);
        }

        public int HiddenTests => _hiddenTestCallers.Count;

        public static async Task<ImpactBuilder> CreateAsync(SolutionView newView, SolutionView oldView, ChangeImpactRequest request, CancellationToken ct)
        {
            var endpoints = EndpointIndex.GetAsync(newView, ct);
            var messages = MessageHandlerIndex.GetAsync(newView, ct);
            var di = DiIndex.GetAsync(newView, ct);
            var ef = EfModelIndex.GetAsync(newView, ct);
            var serviceCalls = ServiceCallIndex.GetAsync(newView, ct);
            await Task.WhenAll(endpoints, messages, di, ef, serviceCalls).ConfigureAwait(false);
            return new ImpactBuilder(newView, oldView, request, endpoints.Result, messages.Result, di.Result, ef.Result, serviceCalls.Result);
        }

        public async Task<ChangeImpact> BuildAsync(
            string scope, ImpactBase? baseInfo, ChangeMapping mapping, List<string> warnings, CancellationToken ct)
        {
            var changedIds = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<(ISymbol Symbol, SolutionView View, int Distance)>();

            // Roots: every changed symbol at distance 0.
            foreach (var changed in mapping.Changed.OrderBy(c => SymbolText.Id(c.Symbol), StringComparer.Ordinal))
            {
                var view = changed.OnOldSide ? _old : _new;
                var node = NodeFor(changed.Symbol, view, 0);
                node.Change = changed.Change;
                changedIds.Add(node.Id);
                if (IsPublicApi(changed.Symbol) && (changed.Change.SignatureChanged == true || changed.Change.Type != "modified"))
                    node.Tag("public-api");
                queue.Enqueue((changed.Symbol, view, 0));
            }

            // Who uses the changes: breadth-first so every node gets its shortest distance.
            while (queue.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (symbol, view, distance) = queue.Dequeue();
                await ExpandUpAsync(symbol, view, distance, queue, ct).ConfigureAwait(false);
            }

            // What the changes use.
            foreach (var changed in mapping.Changed.Where(c => !c.OnOldSide))
            {
                await EntityLinksAsync(changed, ct).ConfigureAwait(false);
                if (_calleeDepth > 0 && _nodes[SymbolText.Id(changed.Symbol)].Kind != "frontend")
                    await ExpandDownAsync(changed.Symbol, 0, ct).ConfigureAwait(false);
            }

            // Budget: keep changed nodes, then the nearest ones.
            var ordered = _nodes.Values
                .OrderBy(n => changedIds.Contains(n.Id) ? 0 : 1)
                .ThenBy(n => n.Distance ?? int.MaxValue)
                .ThenBy(n => n.Location?.Path ?? "~", StringComparer.Ordinal)
                .ThenBy(n => n.Location?.Line ?? 0)
                .ThenBy(n => n.Id, StringComparer.Ordinal)
                .ToList();
            var truncated = _walkTruncated;
            string? hint = null;
            var keep = Math.Max(_maxNodes, ordered.Count(n => changedIds.Contains(n.Id)));
            if (ordered.Count > keep)
            {
                var dropped = ordered.Count - keep;
                var beyond = ordered[keep].Distance ?? 0;
                ordered = ordered.Take(keep).ToList();
                truncated = true;
                hint = $"{dropped} more node(s) at distance {beyond}+; raise maxNodes or lower depth";
            }
            else if (_walkTruncated)
            {
                hint = "the walk stopped early on a large graph; raise maxNodes or lower depth";
            }

            var kept = ordered.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
            var edges = _edges
                .Where(e => kept.Contains(e.From) && kept.Contains(e.To))
                .OrderBy(e => e.From, StringComparer.Ordinal)
                .ThenBy(e => e.To, StringComparer.Ordinal)
                .ThenBy(e => e.Kind, StringComparer.Ordinal)
                .ToList();

            return new ChangeImpact
            {
                SolutionRoot = _new.RootDirectory,
                Scope = scope,
                Base = baseInfo,
                Summary = new ImpactSummary(
                    ordered.Count(n => n.Change is not null),
                    ordered.Count(n => n.Kind is "endpoint" or "handler" or "hostedService" || IsPage(n)),
                    ordered.Count(n => n.Kind == "entity")),
                Nodes = ordered,
                Edges = edges,
                Unmapped = mapping.Unmapped.Count > 0 ? mapping.Unmapped : null,
                Truncated = truncated ? true : null,
                TruncationHint = hint,
                Warnings = warnings.Count > 0 ? warnings : null,
            };
        }

        // ---- walking up -------------------------------------------------------------------------

        private async Task ExpandUpAsync(ISymbol symbol, SolutionView view, int distance, Queue<(ISymbol, SolutionView, int)> queue, CancellationToken ct)
        {
            var id = SymbolText.Id(symbol);
            if (!_expandedUp.Add(id)) return;
            if (await ClassifyEntryPointAsync(symbol, view, distance, queue, ct).ConfigureAwait(false)) return;
            if (distance >= _depth) return;
            if (_nodes.Count >= _walkCap)
            {
                _walkTruncated = true;
                return;
            }

            // Interface members it implements / base members it overrides: callers through those reach it too.
            if (symbol is IMethodSymbol or IPropertySymbol or IEventSymbol)
            {
                var bases = new List<(ISymbol Target, string Kind)>();
                if (Overridden(symbol) is { } overridden) bases.Add((overridden.OriginalDefinition, "overrides"));
                bases.AddRange(ImplementedInterfaceMembers(symbol).Select(i => (i.OriginalDefinition, "implements")));
                foreach (var (target, kind) in bases)
                {
                    if (!target.Locations.Any(l => l.IsInSource)) continue; // framework contract (IHostedService, IRequestHandler...)
                    var targetNode = NodeFor(target, view, distance + 1);
                    AddEdge(id, targetNode.Id, kind);
                    if (kind == "implements" && DiRegistrationFor(target.ContainingType, symbol.ContainingType) is { } reg)
                        AddEdge(targetNode.Id, id, "di_resolves", location: EdgeLocation(view, reg.Location));
                    queue.Enqueue((target, view, distance + 1));
                }
            }

            // Direct uses of the symbol itself.
            var references = await SymbolFinder.FindReferencesAsync(symbol, view.Solution, ct).ConfigureAwait(false);
            var edgeKind = symbol is INamedTypeSymbol ? "references_type" : "calls";
            foreach (var referenced in references)
            {
                if (SymbolText.Id(referenced.Definition) != id) continue; // cascaded interface/base definitions are walked separately
                foreach (var location in referenced.Locations.OrderBy(l => l.Document.FilePath, StringComparer.Ordinal).ThenBy(l => l.Location.SourceSpan.Start))
                {
                    if (location.IsImplicit || !location.Location.IsInSource) continue;
                    if (await ContainerSymbolAsync(location.Document, location.Location, ct).ConfigureAwait(false) is not { } container) continue;
                    var containerId = SymbolText.Id(container);
                    if (containerId == id) continue;
                    var project = location.Document.Project;
                    var isTest = view.IsTestProject(project);
                    if (isTest && !_request.IncludeTests)
                    {
                        _hiddenTestCallers.Add(containerId);
                        continue;
                    }

                    var node = NodeFor(container, view, distance + 1);
                    AddEdge(node.Id, id, edgeKind, location: EdgeLocation(view, location.Location));
                    queue.Enqueue((container, view, distance + 1));
                }
            }
        }

        /// <summary>
        /// Marks endpoints, message handlers, hosted services and the program entry point. Returns true
        /// when the walk should not continue through ordinary callers.
        /// </summary>
        private Task<bool> ClassifyEntryPointAsync(ISymbol symbol, SolutionView view, int distance, Queue<(ISymbol, SolutionView, int)> queue, CancellationToken ct)
        {
            _ = ct;
            // A page is opened by its URL; other components are walked up to the pages that show them.
            if (symbol is INamedTypeSymbol && IsPage(_nodes[SymbolText.Id(symbol)])) return Task.FromResult(true);
            if (symbol is not IMethodSymbol method) return Task.FromResult(false);
            if (IsTopLevel(method)) return Task.FromResult(true);
            var id = SymbolText.Id(method);
            var node = _nodes[id];

            // HTTP endpoints routed to this method (or to a lambda declared inside it).
            var endpoints = _endpoints.ForHandler(method).ToList();
            endpoints.AddRange(_endpoints.All.Where(e => e.Handler is null && DeclaredWithin(method, e.Location)));
            foreach (var endpoint in endpoints.Distinct())
            {
                var epNode = EndpointNode(endpoint, view, distance + 1);
                AddEdge(epNode.Id, id, "routes_to");

                // Code in the solution that calls the endpoint over HTTP is affected too.
                if (distance + 1 < _depth)
                    AddServiceCallers(_serviceCalls.CallsTo(endpoint), epNode.Id, "http_calls", "medium");
            }

            if (endpoints.Count > 0) return Task.FromResult(true);

            // A gRPC server method: its callers are the clients in other services.
            if (distance < _depth)
                AddServiceCallers(_serviceCalls.CallsTo(method), id, "calls", "high");

            // Hosted services: the host calls these.
            if (method.Name is "ExecuteAsync" or "StartAsync" or "StopAsync" && IsHostedService(method.ContainingType))
            {
                node.Kind = "hostedService";
                node.Tag("hosted-service");
                return Task.FromResult(true);
            }

            // Message handlers: reached through IMediator/ISender/IPublisher dispatches of their message.
            var handler = _messages.Handlers.FirstOrDefault(h => SymbolText.Id(h.Handle) == id);
            if (handler is not null)
            {
                node.Kind = "handler";
                var messageNode = NodeFor(handler.Message, view, distance + 1);
                AddEdge(id, messageNode.Id, "handles");
                if (distance < _depth)
                {
                    foreach (var dispatch in SendersOf(handler))
                    {
                        if (dispatch.Caller is null) continue;
                        var caller = NormalizeCallable(dispatch.Caller);
                        var callerLocation = dispatch.Location;
                        if (view.ProjectOf(callerLocation) is { } p && view.IsTestProject(p) && !_request.IncludeTests)
                        {
                            _hiddenTestCallers.Add(SymbolText.Id(caller));
                            continue;
                        }

                        var callerNode = NodeFor(caller, view, distance + 1);
                        AddEdge(callerNode.Id, id, "calls", "high", EdgeLocation(view, callerLocation));
                        queue.Enqueue((caller, view, distance + 1));
                    }
                }

                return Task.FromResult(true);
            }

            return Task.FromResult(false);

            void AddServiceCallers(IEnumerable<ServiceCall> calls, string target, string kind, string confidence)
            {
                foreach (var call in calls)
                {
                    if (view.ProjectOf(call.Location) is { } p && view.IsTestProject(p) && !_request.IncludeTests)
                    {
                        _hiddenTestCallers.Add(SymbolText.Id(call.Caller));
                        continue;
                    }

                    var hops = kind == "http_calls" ? distance + 2 : distance + 1;
                    var caller = ComponentOf(NormalizeCallable(call.Caller));
                    AddEdge(NodeFor(caller, view, hops).Id, target, kind, confidence, EdgeLocation(view, call.Location));
                    queue.Enqueue((caller, view, hops));
                }
            }
        }

        /// <summary>
        /// Where a handler's message is sent, including inside a generic wrapper whose handler sends it on
        /// (<c>Send(new IdentifiedCommand&lt;CreateOrderCommand, bool&gt;(...))</c>). The wrapper's own handler is one
        /// method shared by every message, so walking through it would connect unrelated senders.
        /// </summary>
        private IEnumerable<MessageDispatch> SendersOf(MessageHandler handler)
            => _messages.DispatchesOf(handler.Message)
                .Concat(_messages.ForwardedDispatchesOf(handler.Message)
                    .SelectMany(f => _messages.DispatchesOf(f.Wrapper.Message)
                        .Where(d => TypeBindings.Unify(f.Wrapper.Message, d.Message, new Dictionary<string, ITypeSymbol>(StringComparer.Ordinal)))));

        /// <summary>The component, for a method Razor generates from its markup; anything else unchanged.</summary>
        private static ISymbol ComponentOf(ISymbol symbol)
            => symbol is not INamedTypeSymbol && symbol.ContainingType is { } type
               && symbol.Locations.FirstOrDefault(l => l.IsInSource) is { } l && RazorMap.IsRazorOutput(l.SourceTree) && SolutionView.IsGenerated(l)
                ? type.OriginalDefinition
                : symbol;

        internal const string PageTag = "page ";

        /// <summary>A Razor component with a route: something a user opens.</summary>
        internal static bool IsPage(ImpactNode node)
            => node.Kind == "frontend" && node.Tags?.Any(t => t.StartsWith(PageTag, StringComparison.Ordinal)) == true;

        // ---- walking down -----------------------------------------------------------------------

        private async Task ExpandDownAsync(ISymbol symbol, int hops, CancellationToken ct)
        {
            if (hops >= _calleeDepth || !HasBody(symbol)) return;
            if (!_expandedDown.Add(SymbolText.Id(symbol))) return;
            if (_nodes.Count >= _walkCap)
            {
                _walkTruncated = true;
                return;
            }

            var fromId = SymbolText.Id(symbol);
            await EntityAccessesAsync(symbol, hops, ct).ConfigureAwait(false);

            foreach (var (callee, _) in await CollectCalleesAsync(_new, symbol, ct).ConfigureAwait(false))
            {
                if (!callee.Locations.Any(l => l.IsInSource)) continue; // framework/library calls are not part of the graph
                if (IsTestSymbol(callee) && !_request.IncludeTests) continue;
                var calleeNode = NodeFor(callee, _new, hops + 1);
                AddEdge(fromId, calleeNode.Id, "calls");

                var next = new List<ISymbol>();
                if (callee.ContainingType?.TypeKind == TypeKind.Interface)
                {
                    // The concrete code DI hands out for this interface (one extra hop, as in the contract example).
                    foreach (var reg in _di.Resolve(callee.ContainingType))
                    {
                        if (reg.Implementation?.OriginalDefinition is not { } implType) continue;
                        if (ImplementationIn(implType, callee) is not { } impl || !impl.Locations.Any(l => l.IsInSource)) continue;
                        var implNode = NodeFor(impl.OriginalDefinition, _new, hops + 2);
                        AddEdge(calleeNode.Id, implNode.Id, "di_resolves", location: EdgeLocation(_new, reg.Location));
                        AddEdge(implNode.Id, calleeNode.Id, "implements");
                        next.Add(impl.OriginalDefinition);
                    }
                }

                if (next.Count == 0) next.Add(callee);
                foreach (var target in next)
                    await ExpandDownAsync(target, hops + 1, ct).ConfigureAwait(false);
            }
        }

        /// <summary>DbSet / Set&lt;T&gt;() accesses in a member body become uses_entity edges.</summary>
        private async Task EntityAccessesAsync(ISymbol symbol, int hops, CancellationToken ct)
        {
            if (_ef.Contexts.Count == 0) return;
            var fromId = SymbolText.Id(symbol);
            foreach (var reference in symbol.DeclaringSyntaxReferences)
            {
                var syntax = await reference.GetSyntaxAsync(ct).ConfigureAwait(false);
                var document = _new.Solution.GetDocument(syntax.SyntaxTree);
                if (document is null) continue;
                var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                if (model is null) continue;
                foreach (var name in syntax.DescendantNodes().OfType<SimpleNameSyntax>())
                {
                    var target = model.GetSymbolInfo(name, ct).Symbol;
                    if (target is null || EfModelIndex.Classify(target) is not { Entity: { } entity }) continue;
                    if (!_ef.IsEntity(entity)) continue;
                    var entityNode = EntityNode(entity, hops + 1);
                    AddEdge(fromId, entityNode.Id, "uses_entity", location: EdgeLocation(_new, name.GetLocation()));
                }
            }
        }

        /// <summary>A changed entity, or a changed member of one: link it to the entity and flag a possible migration.</summary>
        private Task EntityLinksAsync(ChangedSymbol changed, CancellationToken ct)
        {
            _ = ct;
            var symbol = changed.Symbol;
            var entityType = symbol switch
            {
                INamedTypeSymbol t when _ef.IsEntity(t) => t,
                IPropertySymbol or IFieldSymbol when symbol.ContainingType is { } owner && _ef.IsEntity(owner) => owner,
                _ => null,
            };
            if (entityType is null) return Task.CompletedTask;

            var node = _nodes[SymbolText.Id(symbol)];
            var entityNode = EntityNode(entityType, 1);
            AddEdge(node.Id, entityNode.Id, "uses_entity");

            var shapeChanged = changed.Change.Type != "modified" || changed.Change.SignatureChanged == true;
            var persisted = symbol switch
            {
                IPropertySymbol p => !p.IsStatic && !IsComputed(p),
                IFieldSymbol f => !f.IsStatic && !f.IsConst && f.AssociatedSymbol is null,
                INamedTypeSymbol => true,
                _ => false,
            };
            if (shapeChanged && persisted)
            {
                node.Tag("migration?");
                entityNode.Tag("migration?");
            }

            return Task.CompletedTask;
        }

        // ---- nodes and edges --------------------------------------------------------------------

        private ImpactNode NodeFor(ISymbol symbol, SolutionView view, int distance)
        {
            symbol = symbol.OriginalDefinition;
            var id = SymbolText.Id(symbol);
            if (_nodes.TryGetValue(id, out var existing))
            {
                if (existing.Distance is null || distance < existing.Distance) existing.Distance = distance;
                return existing;
            }

            var location = PrimaryLocation(symbol);
            Project? project = location is null ? null : view.ProjectOf(location);
            var node = new ImpactNode
            {
                Id = id,
                Kind = NodeKind(symbol),
                Name = IsTopLevel(symbol) ? "(top-level statements)" : symbol is INamedTypeSymbol t ? SymbolText.TypeName(t) : SymbolText.MemberName(symbol),
                Signature = IsTopLevel(symbol) ? null : ChangeMapper.Signature(symbol),
                Project = project is null ? null : SolutionView.DisplayName(project),
                Location = location is null ? null : NodeLocation(view, symbol, location),
                Distance = distance,
            };
            if (project is not null && view.IsTestProject(project)) node.Tag("test");
            if (symbol is INamedTypeSymbol component && location is not null && RazorMap.Map(location) is { } razor)
            {
                node.Kind = "frontend";
                node.Name = Path.GetFileName(razor.Path);
                node.Signature = null;
                foreach (var route in component.GetAttributes().Where(a => a.AttributeClass?.Name == "RouteAttribute"))
                {
                    if (route.ConstructorArguments is [{ Value: string template }]) node.Tag(PageTag + template);
                }
            }

            _nodes[id] = node;
            return node;
        }

        private ImpactNode EndpointNode(Endpoint endpoint, SolutionView view, int distance)
        {
            var id = $"endpoint:{endpoint.Verb} {endpoint.Route}";
            if (_nodes.TryGetValue(id, out var existing))
            {
                if (existing.Distance is null || distance < existing.Distance) existing.Distance = distance;
                return existing;
            }

            var project = view.ProjectOf(endpoint.Location);
            var node = new ImpactNode
            {
                Id = id,
                Kind = "endpoint",
                Name = $"{endpoint.Verb} {endpoint.Route}",
                Project = project is null ? null : SolutionView.DisplayName(project),
                Location = endpoint.Location.IsInSource ? ToLocation(view, endpoint.Location) : null,
                Endpoint = new ImpactEndpoint(endpoint.Verb, endpoint.Route),
                Distance = distance,
                Tags = endpoint.Tags.Count > 0 ? [.. endpoint.Tags] : null,
            };
            _nodes[id] = node;
            return node;
        }

        private ImpactNode EntityNode(INamedTypeSymbol entity, int distance)
        {
            entity = entity.OriginalDefinition;
            var id = "entity:" + SymbolText.Id(entity)[2..];
            if (_nodes.TryGetValue(id, out var existing))
            {
                if (existing.Distance is null || distance < existing.Distance) existing.Distance = distance;
                return existing;
            }

            var location = PrimaryLocation(entity);
            var project = location is null ? null : _new.ProjectOf(location);
            var node = new ImpactNode
            {
                Id = id,
                Kind = "entity",
                Name = entity.Name,
                Project = project is null ? null : SolutionView.DisplayName(project),
                Location = location is null ? null : ToLocation(_new, location),
                Distance = distance,
                Tags = ["ef-entity"],
            };
            _nodes[id] = node;
            return node;
        }

        private void AddEdge(string from, string to, string kind, string? confidence = null, ImpactEdgeLocation? location = null)
        {
            if (from == to) return;
            if (_edgeKeys.Add((from, to, kind)))
                _edges.Add(new ImpactEdge(from, to, kind, confidence, location));
        }

        /// <summary>
        /// The member of <paramref name="type"/> implementing <paramref name="interfaceMember"/>. The two may come
        /// from different project compilations, so the interface member is matched by id inside the type's own view.
        /// </summary>
        private static ISymbol? ImplementationIn(INamedTypeSymbol type, ISymbol interfaceMember)
        {
            var ifaceId = SymbolText.Id(interfaceMember.ContainingType.OriginalDefinition);
            var memberId = SymbolText.Id(interfaceMember.OriginalDefinition);
            foreach (var iface in type.AllInterfaces)
            {
                if (SymbolText.Id(iface.OriginalDefinition) != ifaceId) continue;
                foreach (var member in iface.GetMembers(interfaceMember.Name))
                {
                    if (SymbolText.Id(member.OriginalDefinition) == memberId && type.FindImplementationForInterfaceMember(member) is { } impl)
                        return impl;
                }
            }

            return null;
        }

        private DiRegistration? DiRegistrationFor(INamedTypeSymbol? service, INamedTypeSymbol? implementation)
        {
            if (service is null || implementation is null) return null;
            var implId = SymbolText.Id(implementation.OriginalDefinition);
            return _di.Resolve(service).FirstOrDefault(r => r.Implementation is { } impl && SymbolText.Id(impl.OriginalDefinition) == implId);
        }

        private bool IsTestSymbol(ISymbol symbol)
            => PrimaryLocation(symbol) is { } l && _new.ProjectOf(l) is { } p && _new.IsTestProject(p);

        private static bool IsPublicApi(ISymbol symbol)
        {
            for (var s = symbol; s is not null and not INamespaceSymbol; s = s.ContainingSymbol)
            {
                if (s.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
                    return false;
            }

            return true;
        }

        private static bool IsHostedService(INamedTypeSymbol? type)
        {
            if (type is null) return false;
            for (var t = type.BaseType; t is not null; t = t.BaseType)
            {
                if (t.ToDisplayString() == "Microsoft.Extensions.Hosting.BackgroundService") return true;
            }

            return type.AllInterfaces.Any(i => i.ToDisplayString() == "Microsoft.Extensions.Hosting.IHostedService");
        }

        private static bool DeclaredWithin(IMethodSymbol method, Location location)
            => location.IsInSource && method.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == location.SourceTree && r.Span.Contains(location.SourceSpan));

        private static string NodeKind(ISymbol symbol) => symbol switch
        {
            INamedTypeSymbol => "type",
            IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } => "constructor",
            IMethodSymbol => "method",
            IPropertySymbol => "property",
            IFieldSymbol => "field",
            IEventSymbol => "event",
            _ => "external",
        };

        private static Location? PrimaryLocation(ISymbol symbol)
        {
            var source = symbol.Locations.Where(l => l.IsInSource).ToList();
            return source.FirstOrDefault(l => !SolutionView.IsGenerated(l)) ?? source.FirstOrDefault();
        }

        private static ImpactLocation NodeLocation(SolutionView view, ISymbol symbol, Location location)
        {
            var (path, line) = SolutionView.Position(location);
            var reference = symbol.DeclaringSyntaxReferences.FirstOrDefault(r => r.SyntaxTree == location.SourceTree);
            int? endLine = null;
            if (reference is not null)
            {
                // Same distance in the .razor file as in the generated one.
                var end = line + reference.SyntaxTree.GetLineSpan(reference.Span).EndLinePosition.Line - location.GetLineSpan().StartLinePosition.Line;
                if (end > line) endLine = end;
            }

            return new ImpactLocation(view.RelativePath(path), line, endLine);
        }

        private static ImpactLocation ToLocation(SolutionView view, Location location)
        {
            var (path, line) = SolutionView.Position(location);
            return new ImpactLocation(view.RelativePath(path), line);
        }

        private static ImpactEdgeLocation? EdgeLocation(SolutionView view, Location location)
        {
            if (!location.IsInSource) return null;
            var (path, line) = SolutionView.Position(location);
            return new ImpactEdgeLocation(view.RelativePath(path), line);
        }

        /// <summary>The member (or type) that contains a reference: what is affected when the referenced symbol changes.</summary>
        private static async Task<ISymbol?> ContainerSymbolAsync(Document document, Location location, CancellationToken ct)
        {
            var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
            var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
            if (root is null || model is null) return null;

            for (var node = root.FindToken(location.SourceSpan.Start).Parent; node is not null; node = node.Parent)
            {
                switch (node)
                {
                    case GlobalStatementSyntax global:
                        return model.GetEnclosingSymbol(global.Statement.SpanStart, ct) is { } main ? main.OriginalDefinition : null;
                    case BaseNamespaceDeclarationSyntax or CompilationUnitSyntax:
                        return null;
                }

                var symbol = node switch
                {
                    BaseFieldDeclarationSyntax field => model.GetDeclaredSymbol(field.Declaration.Variables[0], ct),
                    MemberDeclarationSyntax member => model.GetDeclaredSymbol(member, ct),
                    _ => null,
                };
                if (symbol is not null) return ComponentOf(NormalizeCallable(symbol));
            }

            return null;
        }
    }
}
