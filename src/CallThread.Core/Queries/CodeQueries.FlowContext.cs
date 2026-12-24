using CallThread.Core.Formatting;
using CallThread.Core.Frameworks;
using CallThread.Core.Frameworks.Boundaries;
using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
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
}
