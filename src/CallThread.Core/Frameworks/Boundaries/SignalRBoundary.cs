using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using CallThread.Core.Symbols;

namespace CallThread.Core.Frameworks.Boundaries;

/// <summary>
/// SignalR by method-name strings: a C# client's <c>connection.InvokeAsync("Method")</c> links to the hub
/// method, and a hub's <c>Clients.All.SendAsync("Event")</c> (or typed <c>Clients.All.Event()</c>) links to
/// the C# clients' <c>connection.On("Event", handler)</c> handlers.
/// </summary>
public sealed class SignalRBoundary : IFlowBoundary
{
    private static readonly HashSet<string> ClientCalls = new(StringComparer.Ordinal)
    {
        "InvokeAsync", "InvokeCoreAsync", "SendAsync", "SendCoreAsync", "StreamAsync", "StreamAsyncCore", "StreamAsChannelAsync", "StreamAsChannelCoreAsync",
    };

    public async Task<IFlowBoundaryResolver> CreateAsync(FlowBoundaryContext context, CancellationToken ct)
        => new Resolver(await SignalRIndex.GetAsync(context.View, ct).ConfigureAwait(false));

    private sealed class Resolver(SignalRIndex index) : IFlowBoundaryResolver
    {
        public FlowLink? Classify(SyntaxNode node, SemanticModel model, ISymbol member, CancellationToken ct)
        {
            if (index.IsEmpty || node is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } invocation) return null;
            var name = access.Name.Identifier.ValueText;

            // Strongly typed hub client: Clients.All.FrameReady(id) on Hub<IRadarClient> / IHubContext<THub, IRadarClient>.
            if (!ClientCalls.Contains(name))
            {
                if (index.ClientInterfaces.Count == 0) return null;
                if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol typed || typed.ContainingType is null
                    || !index.ClientInterfaces.Contains(SymbolText.Id(typed.ContainingType.OriginalDefinition)))
                    return null;
                return SendLink(typed.Name);
            }

            if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol method) return null;
            var definition = method.ReducedFrom ?? method;
            var args = invocation.ArgumentList.Arguments;
            if (args.Count == 0 || model.GetConstantValue(args[0].Expression, ct).Value is not string target) return null;

            if (SignalRIndex.IsClientNamespace(definition.ContainingNamespace))
                return InvokeLink(target, HubUrl(access.Expression, model, ct));

            // IClientProxy.SendAsync("Event", ...) / SendCoreAsync: server to clients.
            if (name is "SendAsync" or "SendCoreAsync" && SignalRIndex.IsServerNamespace(definition.ContainingNamespace))
                return SendLink(target);
            return null;
        }

        private FlowLink InvokeLink(string target, string? url)
        {
            var text = $"[SignalR] invoke \"{target}\"";
            var methods = index.MethodsNamed(target, url);
            if (methods.Count == 0)
                return new FlowLink("signalr-invoke:" + target, text + " (no hub method found)", [], text);
            var targets = methods.Select(m => new FlowTarget(m.Method,
                $"{m.Hub.Name}.{m.Method.Name}{(index.RouteOf(m.Hub) is { } route ? $" (hub {route})" : "")}")).ToList();
            return new FlowLink("signalr-invoke:" + target, text, targets, text);
        }

        private FlowLink SendLink(string target)
        {
            var text = $"[SignalR] send \"{target}\" to clients";
            var handlers = index.HandlersNamed(target);
            if (handlers.Count == 0)
                return new FlowLink("signalr-send:" + target, text + " (no C# .On handler found; JavaScript clients aren't indexed)", [], text);

            var targets = new List<FlowTarget>();
            var unresolved = new List<string>();
            foreach (var h in handlers.DistinctBy(h => h.Handler.Target is null ? h.Handler.Display : SymbolText.Id(h.Handler.Target)))
            {
                var by = h.Registrar is null || h.Handler.Display.Contains("lambda in", StringComparison.Ordinal) ? "" : $" (.On in {SymbolText.MemberName(h.Registrar)})";
                if (h.Handler.Target is { } t) targets.Add(new FlowTarget(t, h.Handler.Display + by));
                else unresolved.Add(h.Handler.Display);
            }

            if (unresolved.Count > 0) text += $" (also: {string.Join(", ", unresolved)})";
            return new FlowLink("signalr-send:" + target, text, targets, $"[SignalR] send \"{target}\"");
        }

        /// <summary>
        /// The URL a HubConnection was built with, when it is a constant in <c>WithUrl(...)</c> at the
        /// connection's declaration or an assignment to it in the same type.
        /// </summary>
        private static string? HubUrl(ExpressionSyntax receiver, SemanticModel model, CancellationToken ct)
        {
            var symbol = model.GetSymbolInfo(receiver, ct).Symbol;
            if (symbol is not (IFieldSymbol or IPropertySymbol or ILocalSymbol)) return null;

            var candidates = new List<ExpressionSyntax>();
            foreach (var reference in symbol.DeclaringSyntaxReferences)
            {
                var syntax = reference.GetSyntax(ct);
                if (syntax is VariableDeclaratorSyntax { Initializer.Value: var init }) candidates.Add(init);
                if (syntax is PropertyDeclarationSyntax { Initializer.Value: var pinit }) candidates.Add(pinit);
            }

            var scope = symbol is ILocalSymbol
                ? receiver.FirstAncestorOrSelf<MemberDeclarationSyntax>()
                : symbol.ContainingType?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct);
            if (scope is not null && scope.SyntaxTree == model.SyntaxTree)
            {
                foreach (var assignment in scope.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                {
                    if (assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                        && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(assignment.Left, ct).Symbol, symbol))
                        candidates.Add(assignment.Right);
                }
            }

            foreach (var expression in candidates)
            {
                if (expression.SyntaxTree != model.SyntaxTree) continue;
                foreach (var call in expression.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
                {
                    if (call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "WithUrl" } && call.ArgumentList.Arguments.Count > 0)
                    {
                        var arg = call.ArgumentList.Arguments[0].Expression;
                        if (model.GetConstantValue(arg, ct).Value is string url) return url;
                        if (arg is InterpolatedStringExpressionSyntax interpolated)
                            return string.Concat(interpolated.Contents.OfType<InterpolatedStringTextSyntax>().Select(t => t.TextToken.ValueText));
                    }
                }
            }

            return null;
        }
    }
}
