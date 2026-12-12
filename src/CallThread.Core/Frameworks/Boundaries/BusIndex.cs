using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using CallThread.Core.Symbols;

namespace CallThread.Core.Frameworks.Boundaries;

/// <summary>A message-bus (integration event) handler, e.g. <c>class X : IIntegrationEventHandler&lt;OrderPaid&gt;</c>.</summary>
/// <param name="Event">The event type the handler declares (its own project's copy).</param>
/// <param name="Handler">The handler class.</param>
/// <param name="Handle">The method the bus calls (Handle / Consume).</param>
/// <param name="Project">Display name of the handler's project.</param>
/// <param name="IsTest">Whether the handler lives in a test project.</param>
public sealed record BusHandler(INamedTypeSymbol Event, INamedTypeSymbol Handler, IMethodSymbol Handle, string Project, bool IsTest)
{
    /// <summary>"Catalog.API: OrderPaidHandler.Handle".</summary>
    public string Display => $"{Project}: {Handler.Name}.{Handle.Name}";
}

/// <summary>A subscription registration such as <c>AddSubscription&lt;OrderPaid, OrderPaidHandler&gt;()</c>.</summary>
/// <param name="Event">The event type argument.</param>
/// <param name="Handler">The handler type argument.</param>
/// <param name="Location">The registration call.</param>
public sealed record BusSubscription(ITypeSymbol Event, ITypeSymbol Handler, Location Location);

/// <summary>A place an event is published on the bus (<c>eventBus.PublishAsync(evt)</c>).</summary>
/// <param name="Event">Static type of the published argument (may be a base type such as <c>IntegrationEvent</c>).</param>
/// <param name="Method">The publish method name.</param>
/// <param name="Location">The call.</param>
/// <param name="Caller">The member containing the call.</param>
/// <param name="IsTest">Whether the call is in a test project.</param>
public sealed record BusPublish(ITypeSymbol Event, string Method, Location Location, ISymbol? Caller, bool IsTest);

/// <summary>
/// Message-bus handlers, subscriptions and publishers (eShop's RabbitMQ event bus, MassTransit's
/// <c>IConsumer&lt;T&gt;</c>, NServiceBus/Rebus <c>IHandleMessages&lt;T&gt;</c>), recognised by shape rather than
/// by library. Events are matched across projects by simple type <b>name</b>: services usually declare
/// their own copy of each event and the bus routes by name, so symbol identity would find nothing.
/// MediatR's interfaces are left to <see cref="MessageHandlerIndex"/>. Built once per solution snapshot.
/// </summary>
public sealed class BusIndex
{
    private static readonly ConditionalWeakTable<Solution, Task<BusIndex>> Cache = new();

    private static readonly HashSet<string> PublishNames = new(StringComparer.Ordinal)
    {
        "PublishAsync", "Publish", "AddAndSaveEventAsync", "SaveEventAndChangesAsync",
    };

    private static readonly HashSet<string> SubscribeNames = new(StringComparer.Ordinal) { "AddSubscription", "Subscribe" };

    private readonly HashSet<string> _eventBaseIds;

    private BusIndex(List<BusHandler> handlers, List<BusSubscription> subscriptions, List<BusPublish> publishes, HashSet<string> eventBaseIds)
    {
        Handlers = handlers;
        Subscriptions = subscriptions;
        Publishes = publishes;
        _eventBaseIds = eventBaseIds;
    }

    /// <summary>All handlers, by event name then project.</summary>
    public IReadOnlyList<BusHandler> Handlers { get; }

    /// <summary>All subscription registrations.</summary>
    public IReadOnlyList<BusSubscription> Subscriptions { get; }

    /// <summary>All publish calls whose argument is an event (or an event base type), in file order.</summary>
    public IReadOnlyList<BusPublish> Publishes { get; }

    /// <summary>Names of all events with a handler or a publisher, sorted.</summary>
    public IReadOnlyList<string> EventNames => Handlers.Select(h => h.Event.Name)
        .Concat(Publishes.Where(p => !IsDynamic(p.Event)).Select(p => p.Event.Name))
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    public static Task<BusIndex> GetAsync(SolutionView view, CancellationToken ct)
        => Cache.GetValue(view.Solution, _ => Task.Run(() => BuildAsync(view, CancellationToken.None), CancellationToken.None))
            .WaitAsync(ct);

    /// <summary>Handlers of an event, matched by simple type name across projects.</summary>
    public IReadOnlyList<BusHandler> HandlersOf(string eventName)
        => Handlers.Where(h => h.Event.Name == eventName).ToList();

    /// <summary>Publish calls whose argument is statically typed as an event with this name.</summary>
    public IReadOnlyList<BusPublish> PublishesOf(string eventName)
        => Publishes.Where(p => p.Event.Name == eventName).ToList();

    /// <summary>Subscription registrations for an event name.</summary>
    public IReadOnlyList<BusSubscription> SubscriptionsOf(string eventName)
        => Subscriptions.Where(s => s.Event.Name == eventName).ToList();

    /// <summary>Whether a type is a bus event: one with handlers, an event base type, or a type deriving from one.</summary>
    public bool IsEventType(ITypeSymbol type)
    {
        if (Handlers.Any(h => h.Event.Name == type.Name)) return true;
        for (var t = type; t is not null; t = t.BaseType)
        {
            if (_eventBaseIds.Contains(SymbolText.Id(t.OriginalDefinition))) return true;
        }

        return type.AllInterfaces.Any(i => _eventBaseIds.Contains(SymbolText.Id(i.OriginalDefinition)));
    }

    /// <summary>
    /// True for a published argument whose runtime type isn't known statically: an interface, abstract
    /// type or type parameter, or a base type other events derive from (eShop's <c>record IntegrationEvent</c>).
    /// </summary>
    public bool IsDynamic(ITypeSymbol type)
        => type is ITypeParameterSymbol || type.TypeKind == TypeKind.Interface || type.IsAbstract
           || _eventBaseIds.Contains(SymbolText.Id(type.OriginalDefinition));

    /// <summary>
    /// The event type of a bus publish call (<c>PublishAsync(x)</c>, <c>AddAndSaveEventAsync(x)</c>), or null when
    /// the call isn't one: wrong name, a MediatR dispatch, or an argument that isn't a bus event.
    /// </summary>
    public ITypeSymbol? PublishedType(InvocationExpressionSyntax invocation, SemanticModel model, CancellationToken ct)
    {
        if (MethodName(invocation) is not { } name || !PublishNames.Contains(name)) return null;
        if (invocation.ArgumentList.Arguments.Count == 0) return null;
        if (MessageHandlerIndex.TryGetDispatchedMessage(invocation, model, out _, out _, ct)) return null;
        if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol) return null;
        var type = model.GetTypeInfo(invocation.ArgumentList.Arguments[0].Expression, ct).Type;
        return type is not null && IsEventType(type) ? type : null;
    }

    private static string? MethodName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
        IdentifierNameSyntax i => i.Identifier.ValueText,
        MemberBindingExpressionSyntax b => b.Name.Identifier.ValueText,
        _ => null,
    };

    private static bool IsHandlerInterface(INamedTypeSymbol iface)
    {
        if (iface.TypeArguments.Length != 1 || iface.TypeArguments[0] is not INamedTypeSymbol) return false;
        if (iface.ContainingNamespace?.ToDisplayString() == "MediatR") return false;
        var name = iface.OriginalDefinition.MetadataName;
        return name.EndsWith("EventHandler`1", StringComparison.Ordinal) || name is "IConsumer`1" or "IHandleMessages`1";
    }

    private static IMethodSymbol? HandleMethod(INamedTypeSymbol type, INamedTypeSymbol iface)
    {
        foreach (var member in iface.GetMembers().OfType<IMethodSymbol>())
        {
            if (member.Name is not ("Handle" or "HandleAsync" or "Consume")) continue;
            if (type.FindImplementationForInterfaceMember(member) is IMethodSymbol impl) return impl;
        }

        return null;
    }

    private static async Task<BusIndex> BuildAsync(SolutionView view, CancellationToken ct)
    {
        var handlers = new Dictionary<string, BusHandler>(StringComparer.Ordinal);
        var eventBaseIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var project in view.PrimaryProjects)
        {
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            if (compilation is null) continue;
            var projectName = SolutionView.DisplayName(project);
            var isTest = view.IsTestProject(project);
            foreach (var type in AllTypes(compilation.Assembly.GlobalNamespace))
            {
                if (type.IsAbstract || type.TypeKind is not (TypeKind.Class or TypeKind.Struct)) continue;
                foreach (var iface in type.AllInterfaces)
                {
                    if (!IsHandlerInterface(iface) || HandleMethod(type, iface) is not { } handle) continue;
                    var evt = (INamedTypeSymbol)iface.TypeArguments[0];
                    handlers.TryAdd($"{SymbolText.Id(type)}|{SymbolText.Id(evt)}", new BusHandler(evt, type, handle, projectName, isTest));

                    // Base types and interfaces of events (IntegrationEvent): publishing one of those is a bus publish too.
                    for (var b = evt.BaseType; b is not null && b.SpecialType == SpecialType.None; b = b.BaseType)
                    {
                        if (b.Locations.Any(l => l.IsInSource)) eventBaseIds.Add(SymbolText.Id(b.OriginalDefinition));
                    }

                    foreach (var i in evt.AllInterfaces.Where(i => i.Locations.Any(l => l.IsInSource)))
                        eventBaseIds.Add(SymbolText.Id(i.OriginalDefinition));
                }
            }
        }

        var partial = new BusIndex(handlers.Values.ToList(), [], [], eventBaseIds);
        var subscriptions = new List<BusSubscription>();
        var publishes = new List<BusPublish>();
        foreach (var project in view.PrimaryProjects)
        {
            var isTestProject = view.IsTestProject(project);
            foreach (var document in project.Documents)
            {
                var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
                if (root is null) continue;
                SemanticModel? model = null;
                foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var name = MethodName(invocation);
                    if (name is null || !(PublishNames.Contains(name) || SubscribeNames.Contains(name))) continue;
                    model ??= await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                    if (model is null) break;

                    if (SubscribeNames.Contains(name))
                    {
                        if (model.GetSymbolInfo(invocation, ct).Symbol is IMethodSymbol { TypeArguments.Length: 2 } subscribe)
                            subscriptions.Add(new BusSubscription(subscribe.TypeArguments[0], subscribe.TypeArguments[1], invocation.GetLocation()));
                        continue;
                    }

                    if (partial.PublishedType(invocation, model, ct) is not { } published) continue;
                    var caller = model.GetEnclosingSymbol(invocation.SpanStart, ct);
                    while (caller is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction })
                        caller = caller.ContainingSymbol;
                    publishes.Add(new BusPublish(published, name, invocation.GetLocation(), caller, isTestProject));
                }
            }
        }

        return new BusIndex(
            handlers.Values
                .OrderBy(h => h.Event.Name, StringComparer.Ordinal)
                .ThenBy(h => h.Project, StringComparer.Ordinal)
                .ThenBy(h => h.Handler.Name, StringComparer.Ordinal)
                .ToList(),
            subscriptions
                .OrderBy(s => view.RelativePath(s.Location.SourceTree?.FilePath), StringComparer.Ordinal)
                .ThenBy(s => s.Location.SourceSpan.Start)
                .ToList(),
            publishes
                .OrderBy(p => view.RelativePath(p.Location.SourceTree?.FilePath), StringComparer.Ordinal)
                .ThenBy(p => p.Location.SourceSpan.Start)
                .ToList(),
            eventBaseIds);
    }

    private static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceSymbol ns)
    {
        foreach (var member in ns.GetMembers())
        {
            if (member is INamespaceSymbol child)
            {
                foreach (var t in AllTypes(child)) yield return t;
            }
            else if (member is INamedTypeSymbol type)
            {
                yield return type;
                foreach (var nested in type.GetTypeMembers()) yield return nested;
            }
        }
    }
}
