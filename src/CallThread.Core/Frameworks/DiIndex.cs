using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using CallThread.Core.Symbols;

namespace CallThread.Core.Frameworks;

/// <summary>
/// One dependency-injection registration found in source.
/// </summary>
/// <param name="Service">The service type as registered. Open generics (<c>typeof(IRepository&lt;&gt;)</c>) are unbound generic types.</param>
/// <param name="Implementation">Concrete type when known: the implementation type argument, the type a factory lambda returns, or the instance's type. Null for options.</param>
/// <param name="Lifetime">Singleton, Scoped or Transient.</param>
/// <param name="Kind">
/// type, factory, instance, enumerable, hosted, http-client, db-context or options; "try-" prefixed for TryAdd* calls
/// (only registered when the service isn't already).
/// </param>
/// <param name="Location">The registration call.</param>
/// <param name="Via">
/// When the registration sits inside a user-defined IServiceCollection extension, the call chain that reaches it,
/// e.g. <c>AddMessageHandlers ← AddApplication ← src/Shop.Api/Program.cs:10</c>; otherwise null.
/// </param>
public sealed record DiRegistration(
    INamedTypeSymbol Service,
    INamedTypeSymbol? Implementation,
    string Lifetime,
    string Kind,
    Location Location,
    string? Via);

/// <summary>
/// Every <c>IServiceCollection</c> registration in the solution, found by reading the code (not by
/// running it). Built once per <see cref="Solution"/> snapshot and cached.
/// </summary>
public sealed class DiIndex
{
    private const string ServiceCollectionName = "Microsoft.Extensions.DependencyInjection.IServiceCollection";
    private const string ServiceDescriptorName = "Microsoft.Extensions.DependencyInjection.ServiceDescriptor";

    private static readonly ConditionalWeakTable<Solution, Task<DiIndex>> Cache = new();

    private DiIndex(IReadOnlyList<DiRegistration> all) => All = all;

    /// <summary>All registrations, ordered by file path then position.</summary>
    public IReadOnlyList<DiRegistration> All { get; }

    /// <summary>Returns the index for the view's solution snapshot, building it on first use.</summary>
    public static Task<DiIndex> GetAsync(SolutionView view, CancellationToken ct)
        => Cache.GetValue(view.Solution, _ => Task.Run(() => BuildAsync(view, CancellationToken.None), CancellationToken.None))
            .WaitAsync(ct);

    /// <summary>
    /// Registrations that satisfy <paramref name="service"/>, in registration order. A closed generic
    /// (<c>IRepository&lt;Order&gt;</c>) matches both its exact registration and open-generic ones
    /// (<c>IRepository&lt;&gt;</c>, with the implementation closed over the same arguments). A generic
    /// definition (<c>IRepository&lt;T&gt;</c>) matches every registration of that generic.
    /// </summary>
    public IReadOnlyList<DiRegistration> Resolve(INamedTypeSymbol service)
    {
        var definitionKey = DefinitionKey(service);
        var isDefinition = service.IsGenericType && SymbolEqualityComparer.Default.Equals(service, service.OriginalDefinition);
        var exactKey = ExactKey(service);
        var result = new List<DiRegistration>();
        foreach (var reg in All)
        {
            if (DefinitionKey(reg.Service) != definitionKey) continue;
            if (isDefinition || !service.IsGenericType)
            {
                result.Add(reg);
            }
            else if (reg.Service.IsUnboundGenericType)
            {
                result.Add(reg with { Service = service, Implementation = CloseOver(reg.Implementation, service) });
            }
            else if (ExactKey(reg.Service) == exactKey)
            {
                result.Add(reg);
            }
        }

        return result;
    }

    private static INamedTypeSymbol? CloseOver(INamedTypeSymbol? implementation, INamedTypeSymbol closedService)
    {
        if (implementation is not { IsGenericType: true }) return implementation;
        var definition = implementation.OriginalDefinition;
        return definition.Arity == closedService.TypeArguments.Length
            ? definition.Construct([.. closedService.TypeArguments])
            : implementation;
    }

    /// <summary>Identity of the generic definition (or the type itself), stable across compilations.</summary>
    internal static string DefinitionKey(ITypeSymbol type) => SymbolText.Id(type.OriginalDefinition);

    private static string ExactKey(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    private sealed record RawRegistration(DiRegistration Registration, IMethodSymbol? Enclosing);

    private static async Task<DiIndex> BuildAsync(SolutionView view, CancellationToken ct)
    {
        var raw = new List<RawRegistration>();
        // Calls to user-defined IServiceCollection extensions: callee → call sites (enclosing method, location).
        // Keyed by documentation id: the same method seen from different project compilations is a different symbol instance.
        var extensionCalls = new Dictionary<string, List<(IMethodSymbol? Caller, Location Location)>>(StringComparer.Ordinal);

        var userExtensionNames = await FindUserExtensionNamesAsync(view, ct).ConfigureAwait(false);
        foreach (var project in view.PrimaryProjects)
        {
            foreach (var document in project.Documents)
            {
                if (document.SourceCodeKind != SourceCodeKind.Regular) continue;
                var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
                if (root is null) continue;

                SemanticModel? model = null;
                foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var name = InvokedName(invocation);
                    if (name is null || !IsCandidateName(name, userExtensionNames)) continue;

                    model ??= await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                    if (model is null) break;
                    if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol method) continue;
                    if (!ExtendsServiceCollection(method)) continue;

                    var enclosing = EnclosingMethod(model, invocation, ct);
                    var definition = method.ReducedFrom ?? method;
                    if (definition.DeclaringSyntaxReferences.Length > 0 && !IsFrameworkName(name))
                    {
                        var key = SymbolText.Id(definition);
                        if (!extensionCalls.TryGetValue(key, out var sites))
                            extensionCalls[key] = sites = [];
                        sites.Add((enclosing, invocation.GetLocation()));
                        continue;
                    }

                    if (Classify(method, invocation, model, ct) is { } registration)
                        raw.Add(new RawRegistration(registration, enclosing));
                }
            }
        }

        var all = raw
            .Select(r => r.Registration with { Via = ViaChain(r.Enclosing, extensionCalls, view) })
            .GroupBy(r => (r.Location.SourceTree?.FilePath, r.Location.SourceSpan.Start, ExactKey(r.Service)))
            .Select(g => g.First()) // multi-targeted projects report the same call once per target
            .OrderBy(r => view.RelativePath(r.Location.SourceTree?.FilePath), StringComparer.Ordinal)
            .ThenBy(r => r.Location.SourceSpan.Start)
            .ToList();
        return new DiIndex(all);
    }

    /// <summary>Names of static methods in source whose first parameter is <c>this IServiceCollection</c>.</summary>
    private static async Task<HashSet<string>> FindUserExtensionNamesAsync(SolutionView view, CancellationToken ct)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in view.PrimaryProjects)
        {
            foreach (var document in p.Documents)
            {
                var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
                if (root is null) continue;
                foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
                {
                    var first = method.ParameterList.Parameters.FirstOrDefault();
                    if (first is null || !first.Modifiers.Any(SyntaxKind.ThisKeyword)) continue;
                    var typeName = first.Type?.ToString() ?? "";
                    if (typeName.EndsWith("IServiceCollection", StringComparison.Ordinal))
                        names.Add(method.Identifier.ValueText);
                }
            }
        }

        return names;
    }

    private static string? InvokedName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax { Name: var n } => n.Identifier.ValueText,
        IdentifierNameSyntax id => id.Identifier.ValueText,
        GenericNameSyntax g => g.Identifier.ValueText,
        _ => null,
    };

    private static bool IsCandidateName(string name, HashSet<string> userExtensions)
        => IsFrameworkName(name) || userExtensions.Contains(name);

    private static bool IsFrameworkName(string name) => name switch
    {
        "AddScoped" or "AddSingleton" or "AddTransient"
            or "TryAddScoped" or "TryAddSingleton" or "TryAddTransient" or "TryAdd" or "TryAddEnumerable"
            or "AddHostedService" or "AddHttpClient"
            or "AddDbContext" or "AddDbContextPool" or "AddDbContextFactory" or "AddPooledDbContextFactory"
            or "AddOptions" or "Configure" => true,
        _ => false,
    };

    private static bool ExtendsServiceCollection(IMethodSymbol method)
    {
        var definition = method.ReducedFrom ?? method;
        if (!definition.IsExtensionMethod || definition.Parameters.Length == 0) return false;
        return IsServiceCollection(definition.Parameters[0].Type);
    }

    private static bool IsServiceCollection(ITypeSymbol type)
        => type.ToDisplayString() == ServiceCollectionName
            || type.AllInterfaces.Any(i => i.ToDisplayString() == ServiceCollectionName);

    private static IMethodSymbol? EnclosingMethod(SemanticModel model, SyntaxNode node, CancellationToken ct)
    {
        var symbol = model.GetEnclosingSymbol(node.SpanStart, ct);
        while (symbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction })
            symbol = symbol.ContainingSymbol;
        return symbol as IMethodSymbol;
    }

    /// <summary>Turns one framework registration call into a <see cref="DiRegistration"/>, or null if it isn't one we model.</summary>
    private static DiRegistration? Classify(IMethodSymbol method, InvocationExpressionSyntax invocation, SemanticModel model, CancellationToken ct)
    {
        var name = method.Name;
        var typeArgs = method.TypeArguments.OfType<INamedTypeSymbol>().ToArray();
        // For a reduced extension call the receiver isn't an argument; for a static call it is the first one.
        var args = invocation.ArgumentList.Arguments.Skip(method.ReducedFrom is null ? 1 : 0).ToArray();
        var location = invocation.GetLocation();
        var isTry = name.StartsWith("Try", StringComparison.Ordinal);
        string Kind(string kind) => isTry ? "try-" + kind : kind;

        switch (name)
        {
            case "AddScoped" or "AddSingleton" or "AddTransient" or "TryAddScoped" or "TryAddSingleton" or "TryAddTransient":
            {
                var lifetime = name[(isTry ? "TryAdd".Length : "Add".Length)..];
                return ServiceRegistration(typeArgs, args, lifetime, model, location, Kind, ct);
            }

            case "TryAddEnumerable" or "TryAdd":
            {
                // TryAddEnumerable(ServiceDescriptor.Transient<IFoo, Foo>())
                if (args.FirstOrDefault()?.Expression is InvocationExpressionSyntax inner
                    && model.GetSymbolInfo(inner, ct).Symbol is IMethodSymbol descriptor
                    && descriptor.ContainingType?.ToDisplayString() == ServiceDescriptorName
                    && descriptor.Name is "Scoped" or "Singleton" or "Transient")
                {
                    var innerTypeArgs = descriptor.TypeArguments.OfType<INamedTypeSymbol>().ToArray();
                    var innerArgs = inner.ArgumentList.Arguments.ToArray();
                    var kindName = name == "TryAddEnumerable" ? "enumerable" : null;
                    return ServiceRegistration(innerTypeArgs, innerArgs, descriptor.Name, model, location,
                        k => kindName ?? "try-" + k, ct);
                }

                return null;
            }

            case "AddHostedService" when typeArgs.Length == 1:
            {
                var hostedService = model.Compilation.GetTypeByMetadataName("Microsoft.Extensions.Hosting.IHostedService");
                return new DiRegistration(hostedService ?? typeArgs[0], typeArgs[0], "Singleton", "hosted", location, null);
            }

            case "AddHttpClient" when typeArgs.Length >= 1:
                return new DiRegistration(typeArgs[0], typeArgs.Length > 1 ? typeArgs[1] : typeArgs[0], "Transient", "http-client", location, null);

            case "AddDbContext" or "AddDbContextPool" when typeArgs.Length >= 1:
                return new DiRegistration(typeArgs[0], typeArgs.Length > 1 ? typeArgs[1] : typeArgs[0], "Scoped", "db-context", location, null);

            case "AddDbContextFactory" or "AddPooledDbContextFactory" when typeArgs.Length >= 1:
                return new DiRegistration(typeArgs[0], typeArgs[0], "Singleton", "db-context", location, null);

            case "AddOptions" or "Configure" when typeArgs.Length == 1:
                return new DiRegistration(typeArgs[0], null, "Singleton", "options", location, null);

            default:
                return null;
        }
    }

    private static DiRegistration? ServiceRegistration(
        INamedTypeSymbol[] typeArgs,
        ArgumentSyntax[] args,
        string lifetime,
        SemanticModel model,
        Location location,
        Func<string, string> kind,
        CancellationToken ct)
    {
        // AddScoped<IFoo, Foo>()
        if (typeArgs.Length == 2)
            return new DiRegistration(typeArgs[0], typeArgs[1], lifetime, kind("type"), location, null);

        // AddScoped(typeof(IFoo<>), typeof(Foo<>)) / AddScoped(typeof(Foo)) / AddScoped(typeof(IFoo), factory)
        var typeofArgs = args
            .Select(a => a.Expression is TypeOfExpressionSyntax t ? model.GetTypeInfo(t.Type, ct).Type as INamedTypeSymbol : null)
            .ToArray();
        INamedTypeSymbol? service;
        int nextArg;
        if (typeArgs.Length == 1)
        {
            service = typeArgs[0];
            nextArg = 0;
        }
        else if (typeofArgs.Length > 0 && typeofArgs[0] is { } fromTypeof)
        {
            service = fromTypeof;
            nextArg = 1;
        }
        else
        {
            return null;
        }

        if (args.Length <= nextArg)
            return new DiRegistration(service, service, lifetime, kind("type"), location, null);

        if (typeofArgs.ElementAtOrDefault(nextArg) is { } implFromTypeof)
            return new DiRegistration(service, implFromTypeof, lifetime, kind("type"), location, null);

        var expression = args[nextArg].Expression;
        if (expression is LambdaExpressionSyntax lambda)
            return new DiRegistration(service, LambdaReturnType(lambda, model, ct) ?? service, lifetime, kind("factory"), location, null);

        // AddSingleton<IFoo>(someMethodGroup) or AddSingleton<IFoo>(instance)
        var type = model.GetTypeInfo(expression, ct).Type as INamedTypeSymbol;
        return type is { TypeKind: TypeKind.Delegate }
            ? new DiRegistration(service, service, lifetime, kind("factory"), location, null)
            : new DiRegistration(service, type ?? service, lifetime, kind("instance"), location, null);
    }

    /// <summary>The static type a factory lambda returns (first return statement for block bodies).</summary>
    private static INamedTypeSymbol? LambdaReturnType(LambdaExpressionSyntax lambda, SemanticModel model, CancellationToken ct)
    {
        var returned = lambda.ExpressionBody
            ?? lambda.Block?.DescendantNodes(n => n is not LambdaExpressionSyntax and not LocalFunctionStatementSyntax)
                .OfType<ReturnStatementSyntax>()
                .Select(r => r.Expression)
                .FirstOrDefault(e => e is not null);
        return returned is null ? null : model.GetTypeInfo(returned, ct).Type as INamedTypeSymbol;
    }

    /// <summary>
    /// "AddMessageHandlers ← AddApplication ← src/Shop.Api/Program.cs:10" for a registration inside user
    /// extension methods; null when registered directly (e.g. in Program.cs).
    /// </summary>
    private static string? ViaChain(
        IMethodSymbol? enclosing,
        Dictionary<string, List<(IMethodSymbol? Caller, Location Location)>> calls,
        SolutionView view)
    {
        if (enclosing is null || !IsUserExtension(enclosing)) return null;

        var parts = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = enclosing;
        while (current is not null && IsUserExtension(current) && seen.Add(SymbolText.Id(current)))
        {
            parts.Add(current.Name);
            if (!calls.TryGetValue(SymbolText.Id(current), out var sites) || sites.Count == 0)
            {
                parts.Add("(never called)");
                break;
            }

            var site = sites
                .OrderBy(s => view.RelativePath(s.Location.SourceTree?.FilePath), StringComparer.Ordinal)
                .ThenBy(s => s.Location.SourceSpan.Start)
                .First();
            if (site.Caller is null || !IsUserExtension(site.Caller))
            {
                parts.Add(view.Format(site.Location));
                break;
            }

            current = site.Caller;
        }

        return string.Join(" ← ", parts);
    }

    private static bool IsUserExtension(IMethodSymbol method)
        => method.IsExtensionMethod && method.Parameters.Length > 0 && IsServiceCollection(method.Parameters[0].Type)
            && method.DeclaringSyntaxReferences.Length > 0;
}
