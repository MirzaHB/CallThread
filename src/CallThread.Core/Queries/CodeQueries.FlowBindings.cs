using System.Collections.Immutable;
using CallThread.Core.Frameworks;
using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>
    /// Type-parameter substitutions carried along a flow path, so code inside a generic member is read
    /// with the type arguments it was reached with: inside <c>IdentifiedCommandHandler&lt;T, R&gt;.Handle</c>
    /// reached from <c>Send(new IdentifiedCommand&lt;CancelOrderCommand, bool&gt;(...))</c>,
    /// <c>Send(message.Command)</c> (typed <c>T</c>) dispatches <c>CancelOrderCommand</c>.
    /// Keys are "declaring symbol id`ordinal", so bindings work across projects' compilations.
    /// </summary>
    private sealed class TypeBindings
    {
        public static readonly TypeBindings Empty = new(ImmutableSortedDictionary<string, ITypeSymbol>.Empty.WithComparers(StringComparer.Ordinal), null);

        private readonly ImmutableSortedDictionary<string, ITypeSymbol> _map;

        private TypeBindings(ImmutableSortedDictionary<string, ITypeSymbol> map, INamedTypeSymbol? thisType)
        {
            _map = map;
            ThisType = thisType;
        }

        /// <summary>
        /// The concrete type of <c>this</c> when it is known to be more derived than the member's own type:
        /// inside <c>IdentifiedCommandHandler&lt;T, R&gt;.Handle</c> reached as <c>CreateOrderIdentifiedCommandHandler</c>,
        /// a virtual or abstract call on <c>this</c> runs that class's override.
        /// </summary>
        public INamedTypeSymbol? ThisType { get; }

        /// <summary>These bindings with <paramref name="thisType"/> as the receiver type (null clears it).</summary>
        public TypeBindings WithThis(INamedTypeSymbol? thisType)
            => SymbolEqualityComparer.Default.Equals(thisType, ThisType) ? this : new(_map, thisType);

        /// <summary>Appended to a member's id for the "already expanded" and recursion checks: empty when nothing is bound.</summary>
        public string Signature => (_map.IsEmpty
            ? ""
            : "<" + string.Join(",", _map.Select(kv => kv.Key + "=" + FullName(kv.Value))) + ">")
            + (ThisType is null ? "" : "|this=" + SymbolText.Id(ThisType.OriginalDefinition));

        public static TypeBindings From(IReadOnlyDictionary<string, ITypeSymbol> map)
            => new(ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, map), null);

        public static string KeyOf(ITypeParameterSymbol parameter)
        {
            ISymbol owner = (ISymbol?)parameter.DeclaringMethod ?? parameter.DeclaringType ?? parameter.ContainingSymbol;
            return $"{SymbolText.Id(owner)}`{parameter.Ordinal}";
        }

        /// <summary>The type with every bound type parameter replaced (deeply, for constructed generics).</summary>
        public ITypeSymbol Substitute(ITypeSymbol type)
        {
            if (_map.IsEmpty) return type;
            switch (type)
            {
                case ITypeParameterSymbol p:
                    return _map.TryGetValue(KeyOf(p), out var bound) ? bound : p;
                case INamedTypeSymbol { IsGenericType: true } named when named.ContainingType is not { IsGenericType: true }:
                    {
                        var args = named.TypeArguments.Select(Substitute).ToArray();
                        if (args.SequenceEqual(named.TypeArguments, SymbolEqualityComparer.Default)) return named;
                        try
                        {
                            return named.ConstructedFrom.Construct(args);
                        }
                        catch (ArgumentException)
                        {
                            return named;
                        }
                    }

                default:
                    return type;
            }
        }

        /// <summary>
        /// Bindings for the body of <paramref name="callee"/> as it is called here (its constructed form):
        /// the containing types' and its own type arguments, read through the current bindings.
        /// </summary>
        public TypeBindings ForCallee(ISymbol callee)
        {
            var map = new Dictionary<string, ITypeSymbol>(StringComparer.Ordinal);
            for (var t = callee.ContainingType; t is not null; t = t.ContainingType)
                Bind(map, t.OriginalDefinition.TypeParameters, t.TypeArguments);
            if (callee is IMethodSymbol { IsGenericMethod: true, ReducedFrom: null } method)
                Bind(map, method.OriginalDefinition.TypeParameters, method.TypeArguments);
            return map.Count == 0 ? Empty : From(map);
        }

        private void Bind(Dictionary<string, ITypeSymbol> map, ImmutableArray<ITypeParameterSymbol> parameters, ImmutableArray<ITypeSymbol> arguments)
        {
            if (parameters.Length != arguments.Length) return;
            for (var i = 0; i < parameters.Length; i++)
            {
                var value = Substitute(arguments[i]);
                if (value is ITypeParameterSymbol) continue; // still open: nothing learned
                map[KeyOf(parameters[i])] = value;
            }
        }

        /// <summary>
        /// Matches a handler's message type (which may mention the handler's own type parameters) against
        /// the dispatched type, binding those parameters. An unbound type parameter on the dispatch side
        /// matches anything (the caller decides).
        /// </summary>
        public static bool Unify(ITypeSymbol pattern, ITypeSymbol actual, Dictionary<string, ITypeSymbol> bound)
        {
            if (pattern is ITypeParameterSymbol p)
            {
                var key = KeyOf(p);
                if (bound.TryGetValue(key, out var existing))
                    return actual is ITypeParameterSymbol || FullName(existing) == FullName(actual);
                if (actual is not ITypeParameterSymbol) bound[key] = actual;
                return true;
            }

            if (actual is ITypeParameterSymbol) return true;
            if (pattern is INamedTypeSymbol pn && actual is INamedTypeSymbol an)
            {
                if (SymbolText.Id(pn.OriginalDefinition) != SymbolText.Id(an.OriginalDefinition)) return false;
                if (pn.TypeArguments.Length != an.TypeArguments.Length) return false;
                for (var i = 0; i < pn.TypeArguments.Length; i++)
                {
                    if (!Unify(pn.TypeArguments[i], an.TypeArguments[i], bound)) return false;
                }

                return true;
            }

            return FullName(pattern) == FullName(actual);
        }

        /// <summary>Bindings for following a handler's Handle method, given the bindings its message match produced.</summary>
        public static TypeBindings ForHandler(MessageHandler handler, Dictionary<string, ITypeSymbol> bound)
            => From(bound).ForCallee(handler.Handle);

        /// <summary>A message type as the flow shows it: the name, with type arguments when it's generic.</summary>
        public static string Display(ITypeSymbol type)
            => type is INamedTypeSymbol { IsGenericType: true } ? SymbolText.TypeName(type) : type.Name;

        private static string FullName(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }
}
