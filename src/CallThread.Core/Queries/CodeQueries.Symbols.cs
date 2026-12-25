using CallThread.Core.Formatting;
using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    private static readonly string[] KindFilters =
        ["class", "interface", "struct", "record", "enum", "delegate", "type", "method", "property", "field", "event", "ctor"];

    /// <summary>Fuzzy search for declarations by name (substring / camel-hump), ranked.</summary>
    public Task<string> FindSymbolAsync(string query, string? kind = null, string? project = null, int limit = 20, CancellationToken ct = default) => GuardWithIndex(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        query = query.Trim();
        if (query.Length == 0) return "Pass a name or part of a name.";

        kind = string.IsNullOrWhiteSpace(kind) ? null : kind.Trim().ToLowerInvariant();
        if (kind is not null && !KindFilters.Contains(kind))
            return $"Unknown kind '{kind}'. Use one of: {string.Join(", ", KindFilters)}.";

        Project? scope = null;
        if (!string.IsNullOrWhiteSpace(project))
        {
            scope = view.FindProject(project);
            if (scope is null)
                return $"No project named '{project}'. Projects: {string.Join(", ", view.PrimaryProjects.Select(SolutionView.DisplayName))}.";
        }

        // "OrderService.Place" → search "Place", keep symbols whose containers contain "OrderService".
        var parts = query.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var name = parts.Length > 0 ? parts[^1] : query;
        var qualifier = parts.Length > 1 ? string.Join('.', parts[..^1]) : null;

        var filter = kind switch
        {
            "method" or "property" or "field" or "event" or "ctor" => SymbolFilter.Member,
            null => SymbolFilter.TypeAndMember,
            _ => SymbolFilter.Type,
        };

        var found = kind == "ctor"
            ? await FindConstructorsAsync(view, name, ct).ConfigureAwait(false)
            : await SymbolFinder.FindSourceDeclarationsWithPatternAsync(view.Solution, name, filter, ct).ConfigureAwait(false);

        if (kind != "ctor")
        {
            found = found.Concat(await view.RazorDeclarationsAsync(n => n.Contains(name, StringComparison.OrdinalIgnoreCase), filter, ct).ConfigureAwait(false));
        }

        var matches = SymbolResolver.Dedupe(found)
            .Where(s => kind is null || KindMatches(s, kind))
            .Where(s => qualifier is null || ContainerPath(s).Contains(qualifier, StringComparison.OrdinalIgnoreCase))
            .Where(s => scope is null || s.Locations.Any(l => view.ProjectOf(l) is { } p && p.FilePath == scope.FilePath))
            .Select(s => (Symbol: s, Rank: Rank(s.Name, name)))
            .OrderBy(x => x.Rank)
            .ThenBy(x => qualifier is null || x.Symbol.ContainingSymbol?.Name.Equals(parts[^2], StringComparison.OrdinalIgnoreCase) == true ? 0 : 1)
            .ThenBy(x => x.Symbol is INamedTypeSymbol ? 0 : 1)
            .ThenBy(x => x.Symbol.Name.Length)
            .ThenBy(x => SymbolText.Id(x.Symbol), StringComparer.Ordinal)
            .Select(x => x.Symbol)
            .ToList();

        if (matches.Count == 0)
            return $"No declarations match '{query}'{(kind is null ? "" : $" (kind={kind})")}{(scope is null ? "" : $" in {project}")}.";

        limit = Math.Clamp(limit, 1, 200);
        var o = new Output(Budget);
        o.Line(matches.Count > limit
            ? $"{matches.Count} matches for '{query}', showing {limit}"
            : $"{Output.Plural(matches.Count, "match", "matches")} for '{query}'");
        var width = matches.Take(limit).Max(s => SymbolText.Kind(s).Length) + 2;
        foreach (var s in matches.Take(limit))
            o.Line($"{Output.Pad(SymbolText.Kind(s), width)}{SymbolText.Id(s)}  {view.Format(s)}");

        return o.Render("Narrow with kind=, project= or a qualified name (Type.Member).");
    }, index => index.FindSymbolAsync(query, kind, project, limit, Budget, ct));

    private static async Task<IEnumerable<ISymbol>> FindConstructorsAsync(SolutionView view, string typeName, CancellationToken ct)
    {
        var types = await SymbolFinder.FindSourceDeclarationsWithPatternAsync(view.Solution, typeName, SymbolFilter.Type, ct).ConfigureAwait(false);
        return types.OfType<INamedTypeSymbol>()
            .SelectMany(t => t.InstanceConstructors.Concat(t.StaticConstructors))
            .Where(c => !c.IsImplicitlyDeclared || IsPrimaryConstructor(c));
    }

    private static int Rank(string candidate, string query)
    {
        if (string.Equals(candidate, query, StringComparison.Ordinal)) return 0;
        if (string.Equals(candidate, query, StringComparison.OrdinalIgnoreCase)) return 1;
        if (candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 2;
        return candidate.Contains(query, StringComparison.OrdinalIgnoreCase) ? 3 : 4;
    }

    private static string ContainerPath(ISymbol symbol)
    {
        var names = new List<string>();
        for (var c = symbol.ContainingSymbol; c is not null and not INamespaceSymbol { IsGlobalNamespace: true }; c = c.ContainingSymbol)
            names.Add(c.Name);
        names.Reverse();
        return string.Join('.', names);
    }

    private static bool KindMatches(ISymbol s, string kind) => kind switch
    {
        "type" => s is INamedTypeSymbol,
        "class" => s is INamedTypeSymbol { TypeKind: TypeKind.Class, IsRecord: false },
        "record" => s is INamedTypeSymbol { IsRecord: true },
        "struct" => s is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsRecord: false },
        "interface" => s is INamedTypeSymbol { TypeKind: TypeKind.Interface },
        "enum" => s is INamedTypeSymbol { TypeKind: TypeKind.Enum },
        "delegate" => s is INamedTypeSymbol { TypeKind: TypeKind.Delegate },
        "method" => s is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.UserDefinedOperator or MethodKind.Conversion },
        "ctor" => s is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor },
        "property" => s is IPropertySymbol,
        "field" => s is IFieldSymbol,
        "event" => s is IEventSymbol,
        _ => true,
    };

    /// <summary>Declaration, docs, location and (for types) members of one symbol.</summary>
    public Task<string> DescribeSymbolAsync(string symbol, string members = "public", CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var (target, problem, several) = await ResolveForAnswerAsync(view, symbol, ct).ConfigureAwait(false);
        if (several is not null) return await AnswerEachAsync(symbol, several, id => DescribeSymbolAsync(id, members, ct)).ConfigureAwait(false);
        if (target is null) return problem!;

        members = (members ?? "public").Trim().ToLowerInvariant();
        if (members is not ("public" or "all" or "none"))
            return "members must be public, all or none.";

        var o = new Output(Budget);
        o.Line(SymbolText.Declaration(target));
        o.Line($"id: {SymbolText.Id(target)}");

        var locations = target.Locations.Where(l => l.IsInSource).ToArray();
        var projectName = locations.Length > 0 && view.ProjectOf(locations[0]) is { } proj ? ProjectLabel(view, proj) : target.ContainingAssembly?.Name;
        var written = locations.Where(l => !SolutionView.IsGenerated(l)).DistinctBy(SolutionView.Position).ToArray();
        var generatedCount = locations.Count(SolutionView.IsGenerated);
        o.Line(written.Length <= 1
            ? $"in {projectName} · {view.Format(target)}"
            : $"in {projectName} · {string.Join(", ", written.Select(view.Format))}" + (generatedCount > 0 ? $" (+{generatedCount} generated)" : ""));

        if (target is not INamedTypeSymbol && target.ContainingType is { } containing)
            o.Line($"member of {SymbolText.Kind(containing)} {SymbolText.TypeName(containing)}");

        if (SymbolText.Summary(target) is { } summary) o.Line($"summary: {summary}");
        var attributes = SymbolText.Attributes(target).ToArray();
        if (attributes.Length > 0) o.Line("attributes: " + string.Join(" ", attributes));

        foreach (var relation in Relations(target))
            o.Line(relation);

        if (target is INamedTypeSymbol type && members != "none")
            AppendMembers(o, view, type, members == "all");

        return o.Render("Use get_source for a member's code, or members=none to skip the member list.");
    });

    /// <summary>Implements / overrides / hides lines for members, base chain for types.</summary>
    private static IEnumerable<string> Relations(ISymbol symbol)
    {
        if (symbol is INamedTypeSymbol type)
        {
            // The declaration line already shows direct bases; only add what it can't: deeper chain and inherited interfaces.
            if (type.TypeKind == TypeKind.Class && type.BaseType is { SpecialType: not SpecialType.System_Object } bt
                && bt.BaseType is { SpecialType: not SpecialType.System_Object })
            {
                var chain = new List<string>();
                for (var b = bt; b is not null && b.SpecialType != SpecialType.System_Object; b = b.BaseType)
                    chain.Add(SymbolText.TypeName(b));
                yield return "base chain: " + string.Join(" → ", chain);
            }

            var inherited = type.AllInterfaces
                .Except(type.Interfaces, SymbolEqualityComparer.Default)
                .Cast<INamedTypeSymbol>()
                .Where(i => !SymbolText.IsRecordEquatable(type, i))
                .ToArray();
            if (inherited.Length > 0)
                yield return "inherited interfaces: " + string.Join(", ", inherited.Select(SymbolText.TypeName));

            if (type.TypeKind == TypeKind.Interface || type.IsAbstract)
                yield return "→ find_implementations lists implementing/derived types.";
            yield break;
        }

        if (symbol.ContainingType is not { } containingType) yield break;

        var overridden = symbol switch
        {
            IMethodSymbol m => (ISymbol?)m.OverriddenMethod,
            IPropertySymbol p => p.OverriddenProperty,
            IEventSymbol e => e.OverriddenEvent,
            _ => null,
        };
        if (overridden is not null)
            yield return $"overrides: {SymbolText.MemberName(overridden)}";

        var implemented = new List<ISymbol>();
        foreach (var iface in containingType.AllInterfaces)
        {
            foreach (var member in iface.GetMembers())
            {
                var impl = containingType.FindImplementationForInterfaceMember(member);
                if (impl is not null && SymbolEqualityComparer.Default.Equals(impl.OriginalDefinition, symbol.OriginalDefinition))
                    implemented.Add(member);
            }
        }

        if (implemented.Count > 0)
            yield return "implements: " + string.Join(", ", implemented.Select(SymbolText.MemberName));

        if (containingType.TypeKind == TypeKind.Interface || symbol.IsAbstract || symbol.IsVirtual)
            yield return "→ find_implementations lists implementations/overrides; find_references lists usages.";
    }

    private static void AppendMembers(Output o, SolutionView view, INamedTypeSymbol type, bool includeNonPublic)
    {
        var primaryFile = type.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree?.FilePath;
        var all = type.GetMembers()
            .Where(m => IsListable(m) && (includeNonPublic || IsVisibleOutside(m)))
            .Select(m => (Member: m, Location: m.Locations.FirstOrDefault(l => l.IsInSource)))
            .OrderBy(x => x.Location is null ? 2 : x.Location.SourceTree?.FilePath == primaryFile ? 0 : 1)
            .ThenBy(x => x.Location?.SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(x => x.Location?.SourceSpan.Start ?? 0)
            .ToList();

        var hidden = type.GetMembers().Count(m => IsListable(m) && !IsVisibleOutside(m));
        var header = includeNonPublic || hidden == 0
            ? $"members ({all.Count}):"
            : $"members ({all.Count} public/protected, {hidden} private hidden: members=all):";
        if (all.Count == 0)
        {
            o.Line(includeNonPublic || hidden == 0 ? "members: none" : $"members: none public ({hidden} private: members=all)");
            return;
        }

        o.Line(header);
        foreach (var (member, location) in all)
        {
            string where;
            if (location is null)
            {
                where = "     ";
            }
            else
            {
                var (path, line) = SolutionView.Position(location);
                where = location.SourceTree?.FilePath == primaryFile
                    ? $":{line}".PadRight(5)
                    : $"{Path.GetFileName(path)}:{line}";
            }

            o.Line($"  {where} {MemberDeclaration(member)}");
        }
    }

    private static string MemberDeclaration(ISymbol member)
        => member is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor && IsPrimaryConstructor(ctor)
            ? SymbolText.Declaration(member) + "  [primary ctor]"
            : SymbolText.Declaration(member);

    private static bool IsListable(ISymbol member)
    {
        if (member is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor && IsPrimaryConstructor(ctor)) return true;
        if (member.IsImplicitlyDeclared) return false;
        return member switch
        {
            IMethodSymbol m => m.MethodKind is MethodKind.Ordinary or MethodKind.Constructor or MethodKind.StaticConstructor
                or MethodKind.UserDefinedOperator or MethodKind.Conversion or MethodKind.Destructor,
            IFieldSymbol f => f.AssociatedSymbol is null,
            _ => true,
        };
    }

    private static bool IsVisibleOutside(ISymbol member)
        => member.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal
            || member.ContainingType?.TypeKind == TypeKind.Interface
            || (member.ContainingType?.TypeKind == TypeKind.Enum);

    /// <summary>Primary constructors are flagged implicit by Roslyn only for records' positional members; detect via syntax.</summary>
    private static bool IsPrimaryConstructor(IMethodSymbol ctor)
        => ctor.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax { ParameterList: not null });

    /// <summary>Types and member signatures declared in one file, with line numbers; no bodies.</summary>
    public Task<string> FileOutlineAsync(string path, CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var (document, problem) = FindDocument(view, path);
        if (document is null) return problem!;

        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
        if (root is null || model is null) return $"Could not parse {path}.";

        var o = new Output(Budget);
        o.Line($"{view.RelativePath(document.FilePath)}  ({ProjectLabel(view, document.Project)})");
        WalkOutline(o, root, model, depth: 0, ct);
        if (o.Count == 1) o.Line("(no type or member declarations)");
        return o.Render("Use describe_symbol on a type for its full member list.");
    });

    private static void WalkOutline(Output o, SyntaxNode node, SemanticModel model, int depth, CancellationToken ct)
    {
        foreach (var child in node.ChildNodes())
        {
            switch (child)
            {
                case BaseNamespaceDeclarationSyntax ns:
                    o.Line($"{Indent(depth)}namespace {ns.Name}");
                    WalkOutline(o, ns, model, depth + 1, ct);
                    break;
                case EnumDeclarationSyntax e:
                    var values = string.Join(", ", e.Members.Select(m => m.Identifier.Text));
                    var enumSymbol = model.GetDeclaredSymbol(e, ct);
                    var enumHead = enumSymbol is null ? $"enum {e.Identifier.Text}" : SymbolText.Declaration(enumSymbol);
                    o.Line($"{LineOf(e)} {Indent(depth)}{enumHead} {{ {values} }}");
                    break;
                case BaseTypeDeclarationSyntax t:
                    if (model.GetDeclaredSymbol(t, ct) is INamedTypeSymbol type)
                    {
                        var head = SymbolText.Declaration(type);
                        if (t is TypeDeclarationSyntax { ParameterList: { } plist })
                            head = InsertPrimaryParameters(head, type, plist, model, ct);
                        o.Line($"{LineOf(t)} {Indent(depth)}{head}");
                    }

                    WalkOutline(o, t, model, depth + 1, ct);
                    break;
                case DelegateDeclarationSyntax d when model.GetDeclaredSymbol(d, ct) is { } del:
                    o.Line($"{LineOf(d)} {Indent(depth)}{SymbolText.Declaration(del)}");
                    break;
                case FieldDeclarationSyntax or EventFieldDeclarationSyntax:
                    var variables = ((BaseFieldDeclarationSyntax)child).Declaration.Variables;
                    foreach (var v in variables)
                    {
                        if (model.GetDeclaredSymbol(v, ct) is { } field)
                            o.Line($"{LineOf(v)} {Indent(depth)}{SymbolText.Declaration(field)}");
                    }

                    break;
                case MemberDeclarationSyntax member when model.GetDeclaredSymbol(member, ct) is { } symbol:
                    o.Line($"{LineOf(member)} {Indent(depth)}{SymbolText.Declaration(symbol)}");
                    break;
                case GlobalStatementSyntax when depth == 0:
                    // Report top-level statements once.
                    if (child == node.ChildNodes().OfType<GlobalStatementSyntax>().First())
                        o.Line($"{LineOf(child)} {Indent(depth)}(top-level statements)");
                    break;
            }
        }
    }

    /// <summary>Puts "(params)" after the type name and before any base list: "class OrderService(IRepo repo) : IOrderService".</summary>
    private static string InsertPrimaryParameters(string head, INamedTypeSymbol type, ParameterListSyntax plist, SemanticModel model, CancellationToken ct)
    {
        var parameters = plist.Parameters
            .Select(p => model.GetDeclaredSymbol(p, ct) is { } ps ? $"{SymbolText.TypeName(ps.Type)} {ps.Name}" : p.ToString())
            .ToArray();
        var text = "(" + string.Join(", ", parameters) + ")";
        if (type.IsRecord) return head.Contains('(', StringComparison.Ordinal) ? head : AppendAfterName(head, text);
        return AppendAfterName(head, text);
    }

    private static string AppendAfterName(string head, string text)
    {
        var colon = head.IndexOf(" : ", StringComparison.Ordinal);
        var where = head.IndexOf(" where ", StringComparison.Ordinal);
        var cut = new[] { colon, where }.Where(i => i >= 0).DefaultIfEmpty(head.Length).Min();
        return head[..cut] + text + head[cut..];
    }

    private static string LineOf(SyntaxNode node)
        => SolutionView.Position(node is BaseTypeDeclarationSyntax type ? type.Identifier.GetLocation() : node.GetLocation()).Line.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(4);

    private static string Indent(int depth) => new(' ', depth * 2);

    /// <summary>Finds a document by absolute path, root-relative path or path suffix.</summary>
    private static (Document? Document, string? Problem) FindDocument(SolutionView view, string path)
    {
        path = path.Trim().Replace('\\', '/');
        if (path.Length == 0) return (null, "Pass a file path.");

        var documents = view.PrimaryProjects.SelectMany(p => p.Documents).Where(d => d.FilePath is not null).ToArray();
        var full = Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(view.RootDirectory, path));
        var exact = documents.Where(d => string.Equals(Path.GetFullPath(d.FilePath!), full, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (exact.Length > 0) return (exact[0], null);

        var suffix = "/" + path.TrimStart('/');
        var candidates = documents
            .Where(d => d.FilePath!.Replace('\\', '/').EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            .GroupBy(d => d.FilePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToArray();

        if (candidates.Length == 1) return (candidates[0], null);
        if (candidates.Length > 1)
        {
            var o = new Output(4000);
            o.Line($"'{path}' matches {candidates.Length} files. Pass one of:");
            foreach (var d in candidates.OrderBy(d => d.FilePath, StringComparer.Ordinal))
                o.Line("  " + view.RelativePath(d.FilePath));
            return (null, o.Render());
        }

        var name = Path.GetFileName(path);
        var similar = documents
            .Where(d => Path.GetFileName(d.FilePath!).Contains(Path.GetFileNameWithoutExtension(name), StringComparison.OrdinalIgnoreCase))
            .Select(d => view.RelativePath(d.FilePath))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Take(8)
            .ToArray();
        return (null, similar.Length == 0
            ? $"No C# file '{path}' in the solution."
            : $"No C# file '{path}' in the solution. Similar: {string.Join(", ", similar)}");
    }
}
