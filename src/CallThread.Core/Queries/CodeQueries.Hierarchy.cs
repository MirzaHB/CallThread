using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using CallThread.Core.Formatting;
using CallThread.Core.Symbols;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>
    /// Inheritance around a type (base chain, interfaces, derived/implementing types as a tree) or a
    /// member (what it overrides/implements, and what overrides/implements it).
    /// </summary>
    public Task<string> TypeHierarchyAsync(string symbol, string direction = "both", CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var (target, problem, several) = await ResolveForAnswerAsync(view, symbol, ct).ConfigureAwait(false);
        if (several is not null) return await AnswerEachAsync(symbol, several, id => TypeHierarchyAsync(id, direction, ct)).ConfigureAwait(false);
        if (target is null) return problem!;

        var dir = (direction ?? "both").Trim().ToLowerInvariant();
        if (dir is not ("both" or "up" or "down"))
            return $"Unknown direction '{direction}'. Use both, up or down.";
        var up = dir is "both" or "up";
        var down = dir is "both" or "down";

        var o = new Output(Budget);
        o.Line($"{SymbolText.Kind(target)} {SymbolText.Id(target)}  {view.Format(target)}");

        switch (target)
        {
            case INamedTypeSymbol type:
                if (up) TypeAncestors(view, o, type);
                if (down) await TypeDescendantsAsync(view, o, type, ct).ConfigureAwait(false);
                break;
            case IMethodSymbol or IPropertySymbol or IEventSymbol:
                if (up) MemberAncestors(view, o, target);
                if (down) await MemberDescendantsAsync(view, o, target, ct).ConfigureAwait(false);
                break;
            default:
                return $"{SymbolText.MemberName(target)} is a {SymbolText.Kind(target)}; type_hierarchy works on types, methods, properties and events.";
        }

        return o.Render("Use direction=up or down, or a more derived starting type.");
    });

    /// <summary>Above this many descendants, trees become folder-grouped lists.</summary>
    private const int WideListing = 6;

    private static void TypeAncestors(SolutionView view, Output o, INamedTypeSymbol type)
    {
        var chain = new List<INamedTypeSymbol>();
        for (var bt = type.BaseType; bt is not null && bt.SpecialType != SpecialType.System_Object; bt = bt.BaseType)
        {
            if (type.TypeKind != TypeKind.Class && bt.SpecialType is SpecialType.System_ValueType or SpecialType.System_Enum or SpecialType.System_MulticastDelegate)
                break;
            chain.Add(bt);
        }

        // One line each: ancestors are few and only need naming; derived types are the wide part.
        if (chain.Count > 0)
            o.Line("bases: " + string.Join(" → ", chain.Select(bt => InlineLabel(view, bt))));

        var interfaces = type.AllInterfaces
            .Where(i => !SymbolText.IsRecordEquatable(type, i))
            .OrderBy(i => type.Interfaces.Contains(i, SymbolEqualityComparer.Default) ? 0 : 1)
            .ThenBy(i => SymbolText.TypeName(i), StringComparer.Ordinal)
            .ToList();
        if (interfaces.Count > 0)
        {
            o.Line("interfaces: " + string.Join(", ", interfaces.Select(iface =>
                InlineLabel(view, iface)
                + (type.Interfaces.Contains(iface, SymbolEqualityComparer.Default) ? "" : $" via {InterfaceSource(type, iface)}"))));
        }

        if (chain.Count == 0 && interfaces.Count == 0)
            o.Line("bases: none");
    }

    /// <summary>Names the base class or interface that brings an inherited interface into a type.</summary>
    private static string InterfaceSource(INamedTypeSymbol type, INamedTypeSymbol iface)
    {
        foreach (var direct in type.Interfaces)
        {
            if (direct.AllInterfaces.Contains(iface, SymbolEqualityComparer.Default))
                return SymbolText.TypeName(direct);
        }

        for (var bt = type.BaseType; bt is not null; bt = bt.BaseType)
        {
            if (bt.Interfaces.Contains(iface, SymbolEqualityComparer.Default)
                || bt.Interfaces.Any(i => i.AllInterfaces.Contains(iface, SymbolEqualityComparer.Default)))
                return SymbolText.TypeName(bt);
        }

        return "base";
    }

    private static async Task TypeDescendantsAsync(SolutionView view, Output o, INamedTypeSymbol type, CancellationToken ct)
    {
        var solution = view.Solution;
        var found = new List<ISymbol>();
        if (type.TypeKind == TypeKind.Interface)
        {
            found.AddRange(await SymbolFinder.FindDerivedInterfacesAsync(type, solution, transitive: true, cancellationToken: ct).ConfigureAwait(false));
            found.AddRange(await SymbolFinder.FindImplementationsAsync(type, solution, transitive: true, cancellationToken: ct).ConfigureAwait(false));
        }
        else if (type.TypeKind == TypeKind.Class && !type.IsSealed && !type.IsStatic)
        {
            found.AddRange(await SymbolFinder.FindDerivedClassesAsync(type, solution, transitive: true, cancellationToken: ct).ConfigureAwait(false));
        }

        var types = SymbolResolver.Dedupe(found).OfType<INamedTypeSymbol>().ToList();
        if (types.Count == 0)
        {
            o.Line(type.IsSealed || type.IsStatic || type.TypeKind is TypeKind.Struct or TypeKind.Enum
                ? $"derived: none ({(type.IsStatic ? "static" : type.TypeKind == TypeKind.Class ? "sealed" : SymbolText.Kind(type))})"
                : "derived: none in the solution");
            return;
        }

        // Each type hangs under its nearest ancestor that is also in the set: its base class first, then a direct interface.
        var ids = types.ToDictionary(SymbolText.Id, t => t, StringComparer.Ordinal);
        var rootId = SymbolText.Id(type);
        string ParentId(INamedTypeSymbol t)
        {
            if (t.BaseType is { } bt && ids.ContainsKey(SymbolText.Id(bt))) return SymbolText.Id(bt);
            foreach (var i in t.Interfaces)
            {
                var id = SymbolText.Id(i);
                if (id == rootId || ids.ContainsKey(id)) return id;
            }

            return rootId;
        }

        if (types.Count > WideListing)
        {
            // Wide hierarchies (dozens of controllers or handlers) read better, and much shorter, grouped by folder.
            o.Line(type.TypeKind == TypeKind.Interface
                ? $"implemented/extended by ({types.Count}), by folder; \": X\" = via X, otherwise direct:"
                : $"derived ({types.Count}), by folder; \": X\" = derives from X, otherwise directly:");
            RenderGrouped(view, o, types.Select(t =>
            {
                var parent = ParentId(t);
                return new ListedSymbol(t, parent == rootId ? "" : $"  : {SymbolText.TypeName(ids[parent])}");
            }), "  ");
            return;
        }

        var byParent = types.GroupBy(ParentId).ToDictionary(g => g.Key, g => g.OrderBy(SymbolText.Id, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
        var root = new TreeNode("");
        var visited = new HashSet<string>(StringComparer.Ordinal);
        void Build(TreeNode node, string id)
        {
            if (!byParent.TryGetValue(id, out var children)) return;
            foreach (var child in children)
            {
                var childId = SymbolText.Id(child);
                if (!visited.Add(childId)) continue;
                Build(node.Add($"{SymbolText.Kind(child)} {HierarchyLabel(view, child)}"), childId);
            }
        }

        Build(root, rootId);
        o.Line(type.TypeKind == TypeKind.Interface
            ? $"implemented/extended by ({types.Count}):"
            : $"derived ({types.Count}):");
        RenderTree(o, root, "  ");
    }

    private static void MemberAncestors(SolutionView view, Output o, ISymbol member)
    {
        var lines = new List<string>();
        for (var overridden = Overridden(member); overridden is not null; overridden = Overridden(overridden))
            lines.Add($"  overrides {HierarchyLabel(view, overridden)}");

        foreach (var iface in ImplementedInterfaceMembers(member))
            lines.Add($"  implements {HierarchyLabel(view, iface)}");

        if (lines.Count == 0)
        {
            o.Line("up: overrides/implements nothing");
            return;
        }

        o.Line("up:");
        foreach (var line in lines) o.Line(line);
    }

    private static ISymbol? Overridden(ISymbol member) => member switch
    {
        IMethodSymbol m => m.OverriddenMethod,
        IPropertySymbol p => p.OverriddenProperty,
        IEventSymbol e => e.OverriddenEvent,
        _ => null,
    };

    /// <summary>Interface members that this member is the implementation of (implicitly or explicitly).</summary>
    private static List<ISymbol> ImplementedInterfaceMembers(ISymbol member)
    {
        var result = new List<ISymbol>();
        var type = member.ContainingType;
        if (type is null || type.TypeKind == TypeKind.Interface) return result;
        foreach (var iface in type.AllInterfaces)
        {
            foreach (var candidate in iface.GetMembers(member.Name.Contains('.', StringComparison.Ordinal) ? member.Name[(member.Name.LastIndexOf('.') + 1)..] : member.Name))
            {
                if (SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(candidate), member))
                    result.Add(candidate);
            }
        }

        return result;
    }

    private static async Task MemberDescendantsAsync(SolutionView view, Output o, ISymbol member, CancellationToken ct)
    {
        var solution = view.Solution;
        var found = new List<ISymbol>();
        if (member.ContainingType?.TypeKind == TypeKind.Interface)
        {
            var impls = await SymbolFinder.FindImplementationsAsync(member, solution, cancellationToken: ct).ConfigureAwait(false);
            found.AddRange(impls);
            foreach (var impl in impls.Where(i => i.IsVirtual || i.IsAbstract || i.IsOverride))
                found.AddRange(await SymbolFinder.FindOverridesAsync(impl, solution, cancellationToken: ct).ConfigureAwait(false));
        }
        else if (member.IsVirtual || member.IsAbstract || member.IsOverride)
        {
            found.AddRange(await SymbolFinder.FindOverridesAsync(member, solution, cancellationToken: ct).ConfigureAwait(false));
        }
        else
        {
            o.Line("down: none (not virtual, abstract or an interface member)");
            return;
        }

        var members = SymbolResolver.Dedupe(found);
        if (members.Count == 0)
        {
            o.Line("down: none in the solution");
            return;
        }

        var ids = members.Select(SymbolText.Id).ToHashSet(StringComparer.Ordinal);
        var rootId = SymbolText.Id(member);
        string ParentId(ISymbol m) => Overridden(m) is { } ov && ids.Contains(SymbolText.Id(ov)) ? SymbolText.Id(ov) : rootId;

        if (members.Count > WideListing)
        {
            o.Line(member.ContainingType?.TypeKind == TypeKind.Interface
                ? $"implemented by ({members.Count}), by folder; \": X\" = overrides X, otherwise implements it directly:"
                : $"overridden by ({members.Count}), by folder; \": X\" = overrides X, otherwise overrides it directly:");
            var byId = members.ToDictionary(SymbolText.Id, m => m, StringComparer.Ordinal);
            RenderGrouped(view, o, members.Select(m =>
            {
                var parent = ParentId(m);
                return new ListedSymbol(m, parent == rootId ? "" : $"  : {SymbolText.MemberName(byId[parent])}");
            }), "  ");
            return;
        }

        var byParent = members.GroupBy(ParentId).ToDictionary(g => g.Key, g => g.OrderBy(SymbolText.Id, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
        var root = new TreeNode("");
        var visited = new HashSet<string>(StringComparer.Ordinal);
        void Build(TreeNode node, string id)
        {
            if (!byParent.TryGetValue(id, out var children)) return;
            foreach (var child in children)
            {
                var childId = SymbolText.Id(child);
                if (!visited.Add(childId)) continue;
                Build(node.Add(HierarchyLabel(view, child)), childId);
            }
        }

        Build(root, rootId);
        o.Line(member.ContainingType?.TypeKind == TypeKind.Interface
            ? $"implemented by ({members.Count}):"
            : $"overridden by ({members.Count}):");
        RenderTree(o, root, "  ");
    }

    /// <summary>"Name  path:line" with [test]/[abstract] tags; ids only on the root line keep trees short.</summary>
    /// <summary>"Name (path:line) [abstract]" for inline lists; library types are just named.</summary>
    private static string InlineLabel(SolutionView view, ISymbol symbol)
    {
        var name = symbol is ITypeSymbol t ? SymbolText.TypeName(t) : SymbolText.MemberName(symbol);
        if (symbol.IsAbstract && symbol is INamedTypeSymbol { TypeKind: not TypeKind.Interface })
            name += " [abstract]";
        return symbol.Locations.Any(l => l.IsInSource) ? $"{name} ({view.Format(symbol)})" : name;
    }

    private static string HierarchyLabel(SolutionView view, ISymbol symbol)
    {
        var name = symbol is ITypeSymbol t ? SymbolText.TypeName(t) : SymbolText.MemberName(symbol);
        var label = $"{name}  {view.Format(symbol)}";
        if (symbol.IsAbstract && symbol is not INamedTypeSymbol { TypeKind: TypeKind.Interface }
            && symbol.ContainingType?.TypeKind != TypeKind.Interface)
            label += " [abstract]";
        var location = symbol.Locations.FirstOrDefault(l => l.IsInSource);
        if (location is not null && view.ProjectOf(location) is { } project && view.IsTestProject(project))
            label += " [test]";
        return label;
    }
}
