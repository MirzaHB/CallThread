using CallThread.Core.Formatting;
using CallThread.Core.Frameworks;
using CallThread.Core.Frameworks.Boundaries;
using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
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
