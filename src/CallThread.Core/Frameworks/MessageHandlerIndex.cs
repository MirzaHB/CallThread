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
}

/// <summary>A place where a message is sent or published (<c>mediator.Send(new PlaceOrderCommand(...))</c>).</summary>
/// <param name="Message">Static type of the message argument.</param>
/// <param name="Kind">request, notification or stream.</param>
/// <param name="Location">The Send/Publish call.</param>
/// <param name="Caller">The member containing the call, when known.</param>
public sealed record MessageDispatch(ITypeSymbol Message, string Kind, Location Location, ISymbol? Caller);

/// <summary>
/// MediatR-style message handlers and dispatch sites in the solution, matched by MediatR's interface
/// names (<c>MediatR.IRequestHandler`2</c> etc.), so look-alike in-house abstractions in the
/// <c>MediatR</c> namespace work too. Built once per <see cref="Solution"/> snapshot.
/// </summary>
public sealed class MessageHandlerIndex
{
    private const string MediatRNamespace = "MediatR";

    private static readonly ConditionalWeakTable<Solution, Task<MessageHandlerIndex>> Cache = new();

    private MessageHandlerIndex(IReadOnlyList<MessageHandler> handlers, IReadOnlyList<MessageDispatch> dispatches)
    {
        Handlers = handlers;
        Dispatches = dispatches;
    }

    /// <summary>All handlers, ordered by message name then handler name.</summary>
    public IReadOnlyList<MessageHandler> Handlers { get; }

    /// <summary>All Send/Publish/CreateStream call sites, ordered by file then position.</summary>
    public IReadOnlyList<MessageDispatch> Dispatches { get; }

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

        foreach (var project in view.PrimaryProjects)
        {
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            if (compilation is null) continue;

            foreach (var type in AllTypes(compilation.Assembly.GlobalNamespace))
            {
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

            foreach (var document in project.Documents)
            {
                var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
                if (root is null) continue;
                SemanticModel? model = null;
                foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var name = invocation.Expression switch
                    {
                        MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
                        _ => null,
                    };
                    if (name is not ("Send" or "Publish" or "CreateStream")) continue;
                    model ??= await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                    if (model is null) break;
                    if (!TryGetDispatchedMessage(invocation, model, out var message, out var kind, ct)) continue;

                    var caller = model.GetEnclosingSymbol(invocation.SpanStart, ct);
                    while (caller is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction })
                        caller = caller.ContainingSymbol;
                    var location = invocation.GetLocation();
                    dispatches.TryAdd((location.SourceTree?.FilePath, location.SourceSpan.Start),
                        new MessageDispatch(message, kind, location, caller));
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
                .ToList());
    }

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
