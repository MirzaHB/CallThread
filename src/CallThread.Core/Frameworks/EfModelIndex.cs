using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using CallThread.Core.Symbols;

namespace CallThread.Core.Frameworks;

/// <summary>A navigation property from one entity to another.</summary>
/// <param name="Name">Property name.</param>
/// <param name="Target">The entity type it points to (the element type for collections).</param>
/// <param name="IsCollection">True for collection navigations (one-to-many / many-to-many).</param>
/// <param name="Owned">True when configured with OwnsOne/OwnsMany.</param>
public sealed record EfNavigation(string Name, INamedTypeSymbol Target, bool IsCollection, bool Owned);

/// <summary>An entity type in an EF Core model.</summary>
/// <param name="Type">The CLR type.</param>
/// <param name="DbSetNames">DbSet properties exposing it on the context (empty for entities reached only through navigations or <c>Entity&lt;T&gt;()</c>).</param>
/// <param name="Key">Key property name(s), from [Key], HasKey or the Id / {Type}Id convention; null when none was found (e.g. owned types).</param>
/// <param name="Table">Table name from ToTable or [Table], when configured.</param>
/// <param name="Owned">True when the type is only used as an owned type.</param>
/// <param name="ScalarCount">Mapped non-navigation properties.</param>
/// <param name="Navigations">Navigation properties, in declaration order.</param>
public sealed record EfEntity(
    INamedTypeSymbol Type,
    IReadOnlyList<string> DbSetNames,
    string? Key,
    string? Table,
    bool Owned,
    int ScalarCount,
    IReadOnlyList<EfNavigation> Navigations);

/// <summary>A DbContext and the entities its model contains.</summary>
public sealed record EfContext(INamedTypeSymbol Type, IReadOnlyList<EfEntity> Entities, Location Location);

/// <summary>How a member access touches EF Core, for flow tracing.</summary>
/// <param name="Kind">"dbset" (a DbSet property or Set&lt;T&gt;()) or "save" (SaveChanges/SaveChangesAsync).</param>
/// <param name="Entity">The entity for DbSet access; null for saves.</param>
/// <param name="Context">The DbContext type the member belongs to.</param>
public sealed record EfAccess(string Kind, INamedTypeSymbol? Entity, INamedTypeSymbol Context);

/// <summary>
/// EF Core models found in source: DbContext subclasses, their DbSets, entities reachable from
/// them, keys, navigations and the bits of OnModelCreating / IEntityTypeConfiguration that are
/// easy to read statically (ToTable, HasKey, Ignore, OwnsOne/OwnsMany). Built once per solution snapshot.
/// </summary>
public sealed class EfModelIndex
{
    private const string DbContextName = "Microsoft.EntityFrameworkCore.DbContext";
    private static readonly ConditionalWeakTable<Solution, Task<EfModelIndex>> Cache = new();

    private readonly Dictionary<string, EfContext> _contextByEntityId;

    private EfModelIndex(IReadOnlyList<EfContext> contexts)
    {
        Contexts = contexts;
        _contextByEntityId = new(StringComparer.Ordinal);
        foreach (var context in contexts)
        {
            foreach (var entity in context.Entities)
                _contextByEntityId.TryAdd(SymbolText.Id(entity.Type), context);
        }
    }

    /// <summary>DbContexts sorted by name.</summary>
    public IReadOnlyList<EfContext> Contexts { get; }

    public static Task<EfModelIndex> GetAsync(SolutionView view, CancellationToken ct)
    {
        var task = Cache.GetValue(view.Solution, _ => Task.Run(() => BuildAsync(view, CancellationToken.None)));
        return task.WaitAsync(ct);
    }

    /// <summary>True when the type is an entity of any context in the solution.</summary>
    public bool IsEntity(ITypeSymbol type) => _contextByEntityId.ContainsKey(SymbolText.Id(type.OriginalDefinition));

    /// <summary>The (first) context whose model contains this entity.</summary>
    public EfContext? ContextFor(ITypeSymbol entity) => _contextByEntityId.GetValueOrDefault(SymbolText.Id(entity.OriginalDefinition));

    /// <summary>
    /// Classifies an accessed member: a DbSet&lt;T&gt; property or <c>Set&lt;T&gt;()</c> call is "dbset",
    /// <c>SaveChanges</c>/<c>SaveChangesAsync</c> is "save". Anything else returns null. Works without the index.
    /// </summary>
    public static EfAccess? Classify(ISymbol member)
    {
        switch (member)
        {
            case IPropertySymbol property when IsDbSet(property.Type, out var entity)
                                               && FindContextBase(property.ContainingType) is not null:
                return new EfAccess("dbset", entity, property.ContainingType);
            case IMethodSymbol method when FindContextBase(method.ContainingType) is not null || IsDbContextType(method.ContainingType):
            {
                var context = method.ReceiverType as INamedTypeSymbol ?? method.ContainingType;
                if (method.Name is "SaveChanges" or "SaveChangesAsync")
                    return new EfAccess("save", null, context);
                if (method.Name == "Set" && method.TypeArguments is [INamedTypeSymbol setEntity])
                    return new EfAccess("dbset", setEntity, context);
                return null;
            }
            default:
                return null;
        }
    }

    private static async Task<EfModelIndex> BuildAsync(SolutionView view, CancellationToken ct)
    {
        var contexts = new List<EfContext>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in view.PrimaryProjects)
        {
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            if (compilation?.GetTypeByMetadataName(DbContextName) is null) continue;

            var configurations = new ModelConfiguration();
            var contextTypes = new List<INamedTypeSymbol>();
            foreach (var tree in compilation.SyntaxTrees)
            {
                var model = compilation.GetSemanticModel(tree);
                var root = await tree.GetRootAsync(ct).ConfigureAwait(false);
                foreach (var declaration in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    if (model.GetDeclaredSymbol(declaration, ct) is not INamedTypeSymbol type) continue;
                    if (!type.IsAbstract && FindContextBase(type) is not null && seen.Add(SymbolText.Id(type)))
                        contextTypes.Add(type);
                }

                configurations.Read(model, root, ct);
            }

            foreach (var type in contextTypes)
                contexts.Add(BuildContext(type, configurations));
        }

        return new EfModelIndex(contexts.OrderBy(c => c.Type.Name, StringComparer.Ordinal).ToList());
    }

    private static EfContext BuildContext(INamedTypeSymbol context, ModelConfiguration config)
    {
        var dbSets = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var roots = new List<INamedTypeSymbol>();
        for (var t = context; t is not null && !IsDbContextType(t); t = t.BaseType)
        {
            foreach (var property in t.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsStatic || !IsDbSet(property.Type, out var entity)) continue;
                var id = SymbolText.Id(entity);
                if (!dbSets.TryGetValue(id, out var names))
                {
                    dbSets[id] = names = [];
                    roots.Add(entity);
                }

                names.Add(property.Name);
            }
        }

        roots.AddRange(config.ConfiguredEntities);

        // Entities reachable through navigations become part of the model, as EF's conventions do.
        var entities = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        var queue = new Queue<INamedTypeSymbol>(roots);
        while (queue.Count > 0)
        {
            var type = queue.Dequeue();
            if (!entities.TryAdd(SymbolText.Id(type), type)) continue;
            foreach (var nav in Navigations(type, config))
                queue.Enqueue(nav.Target);
        }

        var result = entities.Values
            .Select(type =>
            {
                var id = SymbolText.Id(type);
                var navigations = Navigations(type, config);
                var owned = config.OwnedTypes.Contains(id) && !dbSets.ContainsKey(id);
                var scalars = MappedProperties(type, config).Count(p => !navigations.Any(n => n.Name == p.Name));
                return new EfEntity(
                    type,
                    dbSets.GetValueOrDefault(id) ?? [],
                    owned ? null : Key(type, config),
                    config.Tables.GetValueOrDefault(id) ?? TableAttribute(type),
                    owned,
                    scalars,
                    navigations);
            })
            .OrderBy(e => e.DbSetNames.Count == 0 ? 1 : 0)
            .ThenBy(e => e.Type.Name, StringComparer.Ordinal)
            .ToList();

        var location = context.Locations.FirstOrDefault(l => l.IsInSource) ?? Location.None;
        return new EfContext(context, result, location);
    }

    private static List<EfNavigation> Navigations(INamedTypeSymbol type, ModelConfiguration config)
    {
        var result = new List<EfNavigation>();
        var ownerId = SymbolText.Id(type);
        foreach (var property in MappedProperties(type, config))
        {
            var (target, isCollection) = NavigationTarget(property.Type);
            if (target is null) continue;
            var owned = config.OwnedNavigations.Contains(ownerId + "." + property.Name);
            result.Add(new EfNavigation(property.Name, target, isCollection, owned));
        }

        return result;
    }

    /// <summary>Instance properties EF maps by convention: auto-properties or ones with a setter, minus [NotMapped] and Ignore().</summary>
    private static IEnumerable<IPropertySymbol> MappedProperties(INamedTypeSymbol type, ModelConfiguration config)
    {
        var ignored = config.Ignored.GetValueOrDefault(SymbolText.Id(type));
        var chain = new List<INamedTypeSymbol>();
        for (var t = type; t is not null && t.SpecialType != SpecialType.System_Object; t = t.BaseType) chain.Add(t);
        chain.Reverse();

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in chain)
        {
            var backed = t.GetMembers().OfType<IFieldSymbol>()
                .Select(f => f.AssociatedSymbol).OfType<IPropertySymbol>()
                .ToHashSet<IPropertySymbol>(SymbolEqualityComparer.Default);
            foreach (var property in t.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsStatic || property.IsIndexer || property.DeclaredAccessibility != Accessibility.Public) continue;
                if (property.IsImplicitlyDeclared || property.Name == "EqualityContract") continue;
                if (property.SetMethod is null && !backed.Contains(property)) continue;
                if (property.GetAttributes().Any(a => a.AttributeClass?.Name == "NotMappedAttribute")) continue;
                if (ignored?.Contains(property.Name) == true) continue;
                if (names.Add(property.Name)) yield return property;
            }
        }
    }

    private static (INamedTypeSymbol? Target, bool IsCollection) NavigationTarget(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol) return (null, false);
        if (type is not INamedTypeSymbol named) return (null, false);
        if (named.SpecialType == SpecialType.System_String) return (null, false);

        var enumerable = named.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
            ? named
            : named.AllInterfaces.FirstOrDefault(i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T);
        if (enumerable is not null)
        {
            var element = enumerable.TypeArguments[0] as INamedTypeSymbol;
            return element is not null && IsEntityCandidate(element) ? (element, true) : (null, false);
        }

        return IsEntityCandidate(named) ? (named, false) : (null, false);
    }

    /// <summary>A source-defined class or record (not a value type, enum, or framework type).</summary>
    private static bool IsEntityCandidate(INamedTypeSymbol type)
        => type.TypeKind == TypeKind.Class
           && type.Locations.Any(l => l.IsInSource)
           && type.SpecialType == SpecialType.None
           && FindContextBase(type) is null;

    private static string? Key(INamedTypeSymbol type, ModelConfiguration config)
    {
        if (config.Keys.TryGetValue(SymbolText.Id(type), out var configured)) return configured;
        var properties = MappedProperties(type, config).ToList();
        var attributed = properties.Where(p => p.GetAttributes().Any(a => a.AttributeClass?.Name == "KeyAttribute")).Select(p => p.Name).ToList();
        if (attributed.Count > 0) return string.Join(", ", attributed);
        return properties.FirstOrDefault(p => p.Name.Equals("Id", StringComparison.OrdinalIgnoreCase))?.Name
            ?? properties.FirstOrDefault(p => p.Name.Equals(type.Name + "Id", StringComparison.OrdinalIgnoreCase))?.Name;
    }

    private static string? TableAttribute(INamedTypeSymbol type)
        => type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "TableAttribute")?.ConstructorArguments.FirstOrDefault().Value as string;

    private static bool IsDbSet(ITypeSymbol type, out INamedTypeSymbol entity)
    {
        entity = null!;
        if (type is INamedTypeSymbol { IsGenericType: true } named
            && named.OriginalDefinition.ToDisplayString() == "Microsoft.EntityFrameworkCore.DbSet<TEntity>"
            && named.TypeArguments[0] is INamedTypeSymbol e)
        {
            entity = e;
            return true;
        }

        return false;
    }

    private static bool IsDbContextType(INamedTypeSymbol? type) => type?.ToDisplayString() == DbContextName;

    private static INamedTypeSymbol? FindContextBase(INamedTypeSymbol? type)
    {
        for (var t = type?.BaseType; t is not null; t = t.BaseType)
        {
            if (IsDbContextType(t)) return t;
        }

        return null;
    }

    /// <summary>Facts read from fluent configuration calls on EntityTypeBuilder&lt;T&gt; anywhere in source.</summary>
    private sealed class ModelConfiguration
    {
        public Dictionary<string, string> Tables { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Keys { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<string>> Ignored { get; } = new(StringComparer.Ordinal);
        public HashSet<string> OwnedNavigations { get; } = new(StringComparer.Ordinal);
        public HashSet<string> OwnedTypes { get; } = new(StringComparer.Ordinal);
        public List<INamedTypeSymbol> ConfiguredEntities { get; } = [];

        public void Read(SemanticModel model, SyntaxNode root, CancellationToken ct)
        {
            foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (invocation.Expression is not MemberAccessExpressionSyntax access) continue;
                var name = access.Name.Identifier.ValueText;
                if (name is not ("ToTable" or "HasKey" or "Ignore" or "OwnsOne" or "OwnsMany" or "Entity")) continue;

                var receiverType = model.GetTypeInfo(access.Expression, ct).Type as INamedTypeSymbol;
                if (name == "Entity")
                {
                    // modelBuilder.Entity<T>() registers T even without a DbSet.
                    if (receiverType?.ToDisplayString() == "Microsoft.EntityFrameworkCore.ModelBuilder"
                        && model.GetSymbolInfo(invocation, ct).Symbol is IMethodSymbol { TypeArguments: [INamedTypeSymbol configured] })
                        ConfiguredEntities.Add(configured);
                    continue;
                }

                if (receiverType is not { IsGenericType: true }
                    || receiverType.OriginalDefinition.ToDisplayString() is not ("Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<TEntity>"
                        or "Microsoft.EntityFrameworkCore.Metadata.Builders.OwnedNavigationBuilder<TOwnerEntity, TDependentEntity>"))
                    continue;
                if (receiverType.TypeArguments[^1] is not INamedTypeSymbol entity) continue;
                var id = SymbolText.Id(entity);
                var firstArg = invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression;

                switch (name)
                {
                    case "ToTable" when firstArg is not null && model.GetConstantValue(firstArg, ct).Value is string table:
                        Tables[id] = table;
                        break;
                    case "HasKey" when LambdaMembers(firstArg) is { Count: > 0 } keys:
                        Keys[id] = string.Join(", ", keys);
                        break;
                    case "Ignore":
                        var ignored = LambdaMembers(firstArg);
                        if (ignored.Count == 0 && firstArg is not null && model.GetConstantValue(firstArg, ct).Value is string ignoredName)
                            ignored = [ignoredName];
                        if (ignored.Count > 0)
                        {
                            if (!Ignored.TryGetValue(id, out var set)) Ignored[id] = set = new(StringComparer.Ordinal);
                            set.UnionWith(ignored);
                        }

                        break;
                    case "OwnsOne" or "OwnsMany" when LambdaMembers(firstArg) is [var navigation]:
                        OwnedNavigations.Add(id + "." + navigation);
                        if (model.GetSymbolInfo(invocation, ct).Symbol is IMethodSymbol { TypeArguments: [.., INamedTypeSymbol ownedType] })
                            OwnedTypes.Add(SymbolText.Id(ownedType));
                        break;
                }
            }
        }

        /// <summary>Property names in <c>x => x.A</c> or <c>x => new { x.A, x.B }</c>.</summary>
        private static List<string> LambdaMembers(ExpressionSyntax? expression)
        {
            var body = (expression as LambdaExpressionSyntax)?.ExpressionBody;
            return body switch
            {
                MemberAccessExpressionSyntax m => [m.Name.Identifier.ValueText],
                AnonymousObjectCreationExpressionSyntax anon => anon.Initializers
                    .Select(i => (i.Expression as MemberAccessExpressionSyntax)?.Name.Identifier.ValueText)
                    .OfType<string>().ToList(),
                _ => [],
            };
        }
    }
}
