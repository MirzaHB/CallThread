using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using CallThread.Core.Symbols;

namespace CallThread.Core.Frameworks;

/// <summary>A MediatR-style handler.</summary>
/// <param name="Message">The request/notification type handled.</param>
/// <param name="Handler">The handler class.</param>
/// <param name="Handle">The handler's Handle method.</param>
/// <param name="Kind">request, notification or stream.</param>
public sealed record MessageHandler(INamedTypeSymbol Message, INamedTypeSymbol Handler, IMethodSymbol Handle, string Kind)
{
    /// <summary>Response type for requests/streams (<c>IRequestHandler&lt;TReq, TRes&gt;</c>), else null.</summary>
    public ITypeSymbol? Response { get; init; }

    /// <summary>
    /// "Handler.Handle", or "Handler.Handle (inherited from Base&lt;A, B&gt;)" when the Handle method is
    /// declared on a generic base class (eShop's <c>IdentifiedCommandHandler&lt;T, R&gt;</c> pattern).
    /// </summary>
    public string Display => SymbolText.Id(Handle.ContainingType) == SymbolText.Id(Handler)
        ? SymbolText.MemberName(Handle)
        : $"{Handler.Name}.{Handle.Name} (inherited from {SymbolText.TypeName(Handle.ContainingType)})";
}

/// <summary>A place where a message is sent or published (<c>mediator.Send(new PlaceOrderCommand(...))</c>).</summary>
/// <param name="Message">Static type of the message argument.</param>
/// <param name="Kind">request, notification or stream.</param>
/// <param name="Location">The Send/Publish call.</param>
/// <param name="Caller">The member containing the call, when known.</param>
public sealed record MessageDispatch(ITypeSymbol Message, string Kind, Location Location, ISymbol? Caller);

/// <summary>A <c>new SomeNotification(...)</c> expression: where a notification object is created (e.g. raised as a domain event).</summary>
/// <param name="Message">The notification type created.</param>
/// <param name="Location">The object creation.</param>
/// <param name="Caller">The member containing it, when known.</param>
public sealed record MessageCreation(INamedTypeSymbol Message, Location Location, ISymbol? Caller);

/// <summary>
/// MediatR-style message handlers and dispatch sites in the solution, matched by MediatR's interface
/// names (<c>MediatR.IRequestHandler`2</c> etc.), so look-alike in-house abstractions in the
/// <c>MediatR</c> namespace work too. Built once per <see cref="Solution"/> snapshot.
/// </summary>
public sealed class MessageHandlerIndex
{
    private const string MediatRNamespace = "MediatR";

    private static readonly ConditionalWeakTable<Solution, Task<MessageHandlerIndex>> Cache = new();

    private MessageHandlerIndex(IReadOnlyList<MessageHandler> handlers, IReadOnlyList<MessageDispatch> dispatches, IReadOnlyList<MessageCreation> creations)
    {
        Handlers = handlers;
        Dispatches = dispatches;
        Creations = creations;
    }

    /// <summary>All handlers, ordered by message name then handler name.</summary>
    public IReadOnlyList<MessageHandler> Handlers { get; }

    /// <summary>All Send/Publish/CreateStream call sites, ordered by file then position.</summary>
    public IReadOnlyList<MessageDispatch> Dispatches { get; }

    /// <summary>All <c>new X(...)</c> of notification types, ordered by file then position.</summary>
    public IReadOnlyList<MessageCreation> Creations { get; }

    public static Task<MessageHandlerIndex> GetAsync(SolutionView view, CancellationToken ct)
        => Cache.GetValue(view.Solution, _ => Task.Run(() => BuildAsync(view, CancellationToken.None), CancellationToken.None))
            .WaitAsync(ct);

    /// <summary>Handlers for a message type (by identity across projects).</summary>
    public IReadOnlyList<MessageHandler> ForMessage(ITypeSymbol message)
    {
        var key = SymbolText.Id(message.OriginalDefinition);
        return Handlers.Where(h => SymbolText.Id(h.Message.OriginalDefinition) == key).ToList();
    }

    /// <summary>Where a message type is sent or published.</summary>
    public IReadOnlyList<MessageDispatch> DispatchesOf(ITypeSymbol message)
    {
        var key = SymbolText.Id(message.OriginalDefinition);
        return Dispatches.Where(d => SymbolText.Id(d.Message.OriginalDefinition) == key).ToList();
    }

    /// <summary>
    /// Where a message is re-sent by a generic wrapper handler: <c>Send(message.Command)</c> typed as the type
    /// parameter <c>T</c> of <c>IdentifiedCommandHandler&lt;T, R&gt;</c>, in a closed handler
    /// (<c>: IdentifiedCommandHandler&lt;CancelOrderCommand, bool&gt;</c>) that binds <c>T</c> to the message.
    /// </summary>
    public IReadOnlyList<(MessageDispatch Dispatch, MessageHandler Wrapper)> ForwardedDispatchesOf(ITypeSymbol message)
    {
        var key = SymbolText.Id(message.OriginalDefinition);
        var result = new List<(MessageDispatch, MessageHandler)>();
        foreach (var d in Dispatches)
        {
            if (d.Message is not ITypeParameterSymbol parameter || d.Caller is null) continue;
            var callerId = SymbolText.Id(d.Caller);
            foreach (var wrapper in Handlers.Where(w => SymbolText.Id(w.Handle) == callerId))
            {
                if (BoundTypeArgument(wrapper.Handle.ContainingType, parameter) is { } sent && SymbolText.Id(sent.OriginalDefinition) == key)
                    result.Add((d, wrapper));
            }
        }

        return result;
    }

    /// <summary>The type argument <paramref name="parameter"/> (of a type in <paramref name="type"/>'s containing chain) is bound to there.</summary>
    public static ITypeSymbol? BoundTypeArgument(INamedTypeSymbol? type, ITypeParameterSymbol parameter)
    {
        if (parameter.DeclaringType is not { } owner) return null;
        var ownerId = SymbolText.Id(owner);
        for (var t = type; t is not null; t = t.ContainingType)
        {
            if (SymbolText.Id(t.OriginalDefinition) != ownerId || parameter.Ordinal >= t.TypeArguments.Length) continue;
            return t.TypeArguments[parameter.Ordinal] is ITypeParameterSymbol ? null : t.TypeArguments[parameter.Ordinal];
        }

        return null;
    }

    /// <summary>Where a notification type is created with <c>new</c>.</summary>
    public IReadOnlyList<MessageCreation> CreationsOf(ITypeSymbol message)
    {
        var key = SymbolText.Id(message.OriginalDefinition);
        return Creations.Where(c => SymbolText.Id(c.Message) == key).ToList();
    }

    /// <summary>
    /// Dispatches whose argument is typed as a base type, interface or type parameter the message can
    /// be passed as, e.g. <c>publisher.Publish(domainEvent)</c> with <c>domainEvent</c> typed <c>INotification</c>.
    /// </summary>
    public IReadOnlyList<MessageDispatch> DynamicDispatchesOf(ITypeSymbol message)
        => Dispatches.Where(d => IsDynamic(d.Message) && IsAssignable(message, d.Message)).ToList();

    /// <summary>True for a message argument whose runtime type is not known statically (interface, abstract type, type parameter).</summary>
    public static bool IsDynamic(ITypeSymbol type)
        => type is ITypeParameterSymbol || type.TypeKind == TypeKind.Interface || type.IsAbstract;

    /// <summary>Whether a value of <paramref name="type"/> can be passed where <paramref name="target"/> is expected (by identity across projects).</summary>
    public static bool IsAssignable(ITypeSymbol type, ITypeSymbol target)
    {
        if (target is ITypeParameterSymbol parameter)
            return parameter.ConstraintTypes.Length > 0 && parameter.ConstraintTypes.All(c => IsAssignable(type, c));
        var key = SymbolText.Id(target.OriginalDefinition);
        for (var t = type; t is not null; t = t.BaseType)
        {
            if (SymbolText.Id(t.OriginalDefinition) == key) return true;
        }

        return type.AllInterfaces.Any(i => SymbolText.Id(i.OriginalDefinition) == key);
    }

    /// <summary>A concrete class/struct implementing MediatR's <c>INotification</c>.</summary>
    public static bool IsNotification(ITypeSymbol type)
        => type is INamedTypeSymbol { IsAbstract: false, TypeKind: TypeKind.Class or TypeKind.Struct } named
           && named.AllInterfaces.Any(i => IsMediatRType(i, "INotification"));

    /// <summary>
    /// Recognises <c>ISender.Send</c>, <c>IPublisher.Publish</c> and <c>ISender.CreateStream</c> (including through
    /// <c>IMediator</c> or an implementing class) and returns the static type of the message argument.
    /// </summary>
    /// <param name="invocation">The call to inspect.</param>
    /// <param name="model">Semantic model of the call's document.</param>
    /// <param name="message">Static type of the message argument.</param>
    /// <param name="kind">request, notification or stream.</param>
    /// <param name="ct">Cancellation.</param>
    public static bool TryGetDispatchedMessage(
        InvocationExpressionSyntax invocation,
        SemanticModel model,
        out ITypeSymbol message,
        out string kind,
        CancellationToken ct = default)
    {
        message = null!;
        kind = "";
        if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol method) return false;
        if (!IsDispatchMethod(method, out kind)) return false;
        var argument = invocation.ArgumentList.Arguments.FirstOrDefault();
        if (argument is null || model.GetTypeInfo(argument.Expression, ct).Type is not { } type) return false;
        message = type;
        return true;
    }

    /// <inheritdoc cref="TryGetDispatchedMessage(InvocationExpressionSyntax, SemanticModel, out ITypeSymbol, out string, CancellationToken)"/>
    public static bool TryGetDispatchedMessage(IInvocationOperation invocation, out ITypeSymbol message, out string kind)
    {
        message = null!;
        kind = "";
        if (!IsDispatchMethod(invocation.TargetMethod, out kind)) return false;
        var argument = invocation.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 0);
        var value = argument?.Value is IConversionOperation conversion ? conversion.Operand : argument?.Value;
        if (value?.Type is not { } type) return false;
        message = type;
        return true;
    }

    private static bool IsDispatchMethod(IMethodSymbol method, out string kind)
    {
        kind = method.Name switch
        {
            "Send" => "request",
            "Publish" => "notification",
            "CreateStream" => "stream",
            _ => "",
        };
        if (kind.Length == 0 || method.Parameters.Length == 0) return false;

        var owner = method.ContainingType;
        if (owner is null) return false;
        return IsMediatRType(owner, "ISender") || IsMediatRType(owner, "IPublisher") || IsMediatRType(owner, "IMediator")
            || owner.AllInterfaces.Any(i => IsMediatRType(i, "ISender") || IsMediatRType(i, "IPublisher"));
    }

    private static bool IsMediatRType(INamedTypeSymbol type, string name)
        => type.Name == name && type.ContainingNamespace?.ToDisplayString() == MediatRNamespace;

    private static async Task<MessageHandlerIndex> BuildAsync(SolutionView view, CancellationToken ct)
    {
        var handlers = new Dictionary<string, MessageHandler>(StringComparer.Ordinal);
        var dispatches = new Dictionary<(string?, int), MessageDispatch>();
        var creations = new Dictionary<(string?, int), MessageCreation>();
        var notificationNames = new HashSet<string>(StringComparer.Ordinal);

        // Pass 1: handlers and notification type names (a notification declared in one project is often created in another).
        foreach (var project in view.PrimaryProjects)
        {
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            if (compilation is null) continue;

            foreach (var type in AllTypes(compilation.Assembly.GlobalNamespace))
            {
                if (IsNotification(type)) notificationNames.Add(type.Name);
                if (type.IsAbstract || type.TypeKind is not (TypeKind.Class or TypeKind.Struct)) continue;
                foreach (var iface in type.AllInterfaces)
                {
                    if (HandlerKind(iface) is not { } kind) continue;
                    var interfaceHandle = iface.GetMembers("Handle").OfType<IMethodSymbol>().FirstOrDefault();
                    if (interfaceHandle is null || iface.TypeArguments[0] is not INamedTypeSymbol message) continue;
                    if (type.FindImplementationForInterfaceMember(interfaceHandle) is not IMethodSymbol handle) continue;
                    var handler = new MessageHandler(message, type, handle, kind)
                    {
                        Response = iface.TypeArguments.Length > 1 ? iface.TypeArguments[1] : null,
                    };
                    handlers.TryAdd($"{SymbolText.Id(type)}|{SymbolText.Id(message)}", handler);
                }
            }
        }

        // Pass 2: Send/Publish/CreateStream calls, and `new SomeNotification(...)`.
        foreach (var project in view.PrimaryProjects)
        {
            foreach (var document in project.Documents)
            {
                var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
                if (root is null) continue;
                SemanticModel? model = null;
                foreach (var node in root.DescendantNodes())
                {
                    if (node is ObjectCreationExpressionSyntax creation)
                    {
                        if (!notificationNames.Contains(RightmostName(creation.Type))) continue;
                        model ??= await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                        if (model is null) break;
                        if (model.GetTypeInfo(creation, ct).Type is not INamedTypeSymbol created || !IsNotification(created)) continue;
                        var at = creation.GetLocation();
                        creations.TryAdd((at.SourceTree?.FilePath, at.SourceSpan.Start), new MessageCreation(created, at, EnclosingMember(model, creation, ct)));
                        continue;
                    }

                    if (node is not InvocationExpressionSyntax invocation) continue;
                    var name = invocation.Expression switch
                    {
                        MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
                        _ => null,
                    };
                    if (name is not ("Send" or "Publish" or "CreateStream")) continue;
                    model ??= await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                    if (model is null) break;
                    if (!TryGetDispatchedMessage(invocation, model, out var message, out var kind, ct)) continue;

                    var location = invocation.GetLocation();
                    dispatches.TryAdd((location.SourceTree?.FilePath, location.SourceSpan.Start),
                        new MessageDispatch(message, kind, location, EnclosingMember(model, invocation, ct)));
                }
            }
        }

        return new MessageHandlerIndex(
            handlers.Values
                .OrderBy(h => h.Message.Name, StringComparer.Ordinal)
                .ThenBy(h => h.Handler.Name, StringComparer.Ordinal)
                .ToList(),
            dispatches.Values
                .OrderBy(d => view.RelativePath(d.Location.SourceTree?.FilePath), StringComparer.Ordinal)
                .ThenBy(d => d.Location.SourceSpan.Start)
                .ToList(),
            creations.Values
                .OrderBy(c => view.RelativePath(c.Location.SourceTree?.FilePath), StringComparer.Ordinal)
                .ThenBy(c => c.Location.SourceSpan.Start)
                .ToList());
    }

    private static ISymbol? EnclosingMember(SemanticModel model, SyntaxNode node, CancellationToken ct)
    {
        var caller = model.GetEnclosingSymbol(node.SpanStart, ct);
        while (caller is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction })
            caller = caller.ContainingSymbol;
        return caller;
    }

    private static string RightmostName(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax q => RightmostName(q.Right),
        AliasQualifiedNameSyntax a => RightmostName(a.Name),
        GenericNameSyntax g => g.Identifier.ValueText,
        IdentifierNameSyntax i => i.Identifier.ValueText,
        _ => "",
    };

    private static string? HandlerKind(INamedTypeSymbol iface)
    {
        if (iface.ContainingNamespace?.ToDisplayString() != MediatRNamespace) return null;
        return iface.OriginalDefinition.MetadataName switch
        {
            "IRequestHandler`1" or "IRequestHandler`2" => "request",
            "INotificationHandler`1" => "notification",
            "IStreamRequestHandler`2" => "stream",
            _ => null,
        };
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
                foreach (var nested in Nested(type)) yield return nested;
            }
        }
    }

    private static IEnumerable<INamedTypeSymbol> Nested(INamedTypeSymbol type)
    {
        foreach (var nested in type.GetTypeMembers())
        {
            yield return nested;
            foreach (var deeper in Nested(nested)) yield return deeper;
        }
    }
}
