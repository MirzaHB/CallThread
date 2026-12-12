using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.Sqlite;
using CallThread.Core.Symbols;

namespace CallThread.Index;

/// <summary>What one index pass did.</summary>
public sealed record IndexBuildResult(int FilesIndexed, int FilesUnchanged, int FilesRemoved, int SymbolRows, int EdgeRows, TimeSpan Elapsed);

/// <summary>
/// Writes the symbol/edge tables for a solution snapshot. Incremental: files whose text hash is
/// unchanged since the last pass are skipped; rows from deleted files are removed.
/// </summary>
public sealed class IndexBuilder(IndexStore store, IEnumerable<IIndexContributor>? contributors = null)
{
    private readonly IReadOnlyList<IIndexContributor> _contributors = contributors?.ToArray() ?? [];

    public IndexStore Store => store;

    public async Task<IndexBuildResult> BuildAsync(SolutionView view, CancellationToken ct = default)
    {
        var timer = Stopwatch.StartNew();
        var (connection, fresh) = store.OpenForWrite();
        using (connection)
        {
            var known = fresh ? [] : ReadHashes(connection);
            var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

            using var writer = new IndexWriter(connection);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int indexed = 0, unchanged = 0;

            foreach (var project in view.PrimaryProjects)
            {
                var projectName = SolutionView.DisplayName(project);
                foreach (var document in project.Documents)
                {
                    ct.ThrowIfCancellationRequested();
                    if (document.FilePath is not { } fullPath || IsGeneratedPath(fullPath)) continue;
                    var path = view.RelativePath(fullPath);
                    if (!seen.Add(path)) continue; // linked file already indexed by another project

                    var text = await document.GetTextAsync(ct).ConfigureAwait(false);
                    var hash = Hash(text.ToString());
                    if (known.TryGetValue(path, out var previous) && previous == hash)
                    {
                        unchanged++;
                        continue;
                    }

                    writer.DeleteFile(path);
                    writer.SetFile(path, projectName, hash, now);
                    await IndexDocumentAsync(document, path, projectName, writer, ct).ConfigureAwait(false);
                    indexed++;
                }
            }

            var removed = 0;
            foreach (var path in known.Keys.Where(p => !seen.Contains(p)))
            {
                writer.DeleteFile(path);
                removed++;
            }

            if (indexed > 0 || removed > 0)
                writer.PruneNames();

            writer.ReplaceProjects(ProjectFacts.Collect(view));
            if (fresh || indexed > 0 || removed > 0)
            {
                writer.ClearFrameworkFacts();
                foreach (var contributor in _contributors)
                    await contributor.ContributeAsync(view, writer, ct).ConfigureAwait(false);
            }

            writer.SetMeta("built_at", now);
            writer.SetMeta("solution", view.RootDirectory);
            writer.Commit();
            return new IndexBuildResult(indexed, unchanged, removed, writer.SymbolRows, writer.EdgeRows, timer.Elapsed);
        }
    }

    private static Dictionary<string, string> ReadHashes(SqliteConnection connection)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT path, content_hash FROM files";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) result[reader.GetString(0)] = reader.GetString(1);
        return result;
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static bool IsGeneratedPath(string path)
    {
        var p = path.Replace('\\', '/');
        return p.Contains("/obj/", StringComparison.Ordinal) || p.Contains("/bin/", StringComparison.Ordinal)
            || p.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase);
    }

    // ---- Per-document pass ----------------------------------------------------------------

    private static async Task IndexDocumentAsync(Document document, string path, string project, IndexWriter writer, CancellationToken ct)
    {
        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
        if (root is null || model is null) return;

        var edges = new HashSet<(string From, string To, string Kind, int Line)>();

        foreach (var node in root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax or EnumDeclarationSyntax))
        {
            switch (node)
            {
                case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax:
                    if (model.GetDeclaredSymbol(node, ct) is INamedTypeSymbol type)
                    {
                        AddSymbol(writer, type, node, project, path);
                        TypeEdges(type, node, model, edges, ct);
                        if (node is TypeDeclarationSyntax { ParameterList: not null } && PrimaryConstructor(type, node) is { } primary)
                            AddSymbol(writer, primary, node, project, path);
                    }

                    break;

                case BaseFieldDeclarationSyntax field:
                    foreach (var variable in field.Declaration.Variables)
                    {
                        if (model.GetDeclaredSymbol(variable, ct) is not { } fieldSymbol) continue;
                        AddSymbol(writer, fieldSymbol, variable, project, path);
                        MemberEdges(fieldSymbol, variable, model, edges, ct);
                    }

                    break;

                case MemberDeclarationSyntax member and not BaseNamespaceDeclarationSyntax and not GlobalStatementSyntax:
                    if (model.GetDeclaredSymbol(member, ct) is { } memberSymbol)
                    {
                        AddSymbol(writer, memberSymbol, member, project, path);
                        MemberEdges(memberSymbol, member, model, edges, ct);
                    }

                    break;
            }
        }

        // Top-level statements belong to the synthesized entry point.
        if (root is CompilationUnitSyntax unit && unit.Members.OfType<GlobalStatementSyntax>().FirstOrDefault() is { } first
            && model.GetEnclosingSymbol(first.SpanStart, ct) is IMethodSymbol entry)
        {
            foreach (var statement in unit.Members.OfType<GlobalStatementSyntax>())
                CallEdges(SymbolText.Id(entry), statement, model, edges, ct);
        }

        foreach (var (from, to, kind, line) in edges.OrderBy(e => e.Line).ThenBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal))
            writer.AddEdge(from, to, kind, path, line);
    }

    private static IMethodSymbol? PrimaryConstructor(INamedTypeSymbol type, SyntaxNode declaration)
        => type.InstanceConstructors.FirstOrDefault(c => c.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == declaration.SyntaxTree && r.Span == declaration.Span));

    private static void AddSymbol(IndexWriter writer, ISymbol symbol, SyntaxNode node, string project, string path)
    {
        if (symbol.IsImplicitlyDeclared && symbol is not IMethodSymbol { MethodKind: MethodKind.Constructor }) return;
        var identifier = symbol.Locations.FirstOrDefault(l => l.SourceTree == node.SyntaxTree && node.Span.Contains(l.SourceSpan)) ?? node.GetLocation();
        var start = identifier.GetLineSpan().StartLinePosition.Line + 1;
        var end = node.GetLocation().GetLineSpan().EndLinePosition.Line + 1;
        writer.AddSymbol(
            SymbolText.Id(symbol),
            SymbolText.Kind(symbol),
            symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } ? symbol.ContainingType.Name : symbol.Name,
            symbol.ContainingType is { } container ? SymbolText.Id(container) : null,
            project,
            path,
            start,
            end,
            SymbolText.Declaration(symbol),
            Accessibility(symbol.DeclaredAccessibility));
    }

    private static string Accessibility(Microsoft.CodeAnalysis.Accessibility accessibility) => accessibility switch
    {
        Microsoft.CodeAnalysis.Accessibility.Public => "public",
        Microsoft.CodeAnalysis.Accessibility.Internal => "internal",
        Microsoft.CodeAnalysis.Accessibility.Protected => "protected",
        Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal => "protected internal",
        Microsoft.CodeAnalysis.Accessibility.ProtectedAndInternal => "private protected",
        Microsoft.CodeAnalysis.Accessibility.Private => "private",
        _ => "",
    };

    private static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    private static bool InSource(ISymbol symbol) => symbol.Locations.Any(l => l.IsInSource);

    /// <summary>inherits / implements edges, written once per type (at its first declaration).</summary>
    private static void TypeEdges(INamedTypeSymbol type, SyntaxNode node, SemanticModel model, HashSet<(string, string, string, int)> edges, CancellationToken ct)
    {
        var firstDeclaration = type.DeclaringSyntaxReferences.FirstOrDefault();
        var isFirst = firstDeclaration is null || (firstDeclaration.SyntaxTree == node.SyntaxTree && firstDeclaration.Span == node.Span);
        var id = SymbolText.Id(type);
        var line = Line(node);

        if (isFirst)
        {
            if (type.BaseType is { } baseType && InSource(baseType.OriginalDefinition))
                edges.Add((id, SymbolText.Id(baseType.OriginalDefinition), "inherits", line));
            foreach (var iface in type.Interfaces.Select(i => i.OriginalDefinition).Where(InSource))
                edges.Add((id, SymbolText.Id(iface), type.TypeKind == TypeKind.Interface ? "inherits" : "implements", line));
        }

        // Arguments passed to a base type's primary constructor: class B(int x) : A(x).
        if (node is TypeDeclarationSyntax { BaseList: { } baseList })
        {
            foreach (var call in baseList.Types.OfType<PrimaryConstructorBaseTypeSyntax>())
                CallEdges(id, call, model, edges, ct);
        }
    }

    /// <summary>calls / overrides / implements / references_type edges for one member.</summary>
    private static void MemberEdges(ISymbol member, SyntaxNode node, SemanticModel model, HashSet<(string, string, string, int)> edges, CancellationToken ct)
    {
        var id = SymbolText.Id(member);
        var line = member.Locations.FirstOrDefault(l => l.SourceTree == node.SyntaxTree)?.GetLineSpan().StartLinePosition.Line + 1 ?? Line(node);

        var overridden = member switch
        {
            IMethodSymbol m => (ISymbol?)m.OverriddenMethod,
            IPropertySymbol p => p.OverriddenProperty,
            IEventSymbol e => e.OverriddenEvent,
            _ => null,
        };
        if (overridden?.OriginalDefinition is { } o && InSource(o))
            edges.Add((id, SymbolText.Id(o), "overrides", line));

        if (member.ContainingType is { } containing && member is IMethodSymbol or IPropertySymbol or IEventSymbol)
        {
            foreach (var iface in containing.AllInterfaces)
            {
                foreach (var ifaceMember in iface.GetMembers())
                {
                    if (!InSource(ifaceMember.OriginalDefinition)) continue;
                    if (SymbolEqualityComparer.Default.Equals(containing.FindImplementationForInterfaceMember(ifaceMember), member))
                        edges.Add((id, SymbolText.Id(ifaceMember.OriginalDefinition), "implements", line));
                }
            }
        }

        foreach (var type in SignatureTypes(member).SelectMany(Unwrap).Distinct(SymbolEqualityComparer.Default).OfType<INamedTypeSymbol>())
        {
            if (InSource(type))
                edges.Add((id, SymbolText.Id(type), "references_type", line));
        }

        CallEdges(id, node, model, edges, ct);
    }

    private static IEnumerable<ITypeSymbol> SignatureTypes(ISymbol member) => member switch
    {
        IMethodSymbol m => m.Parameters.Select(p => p.Type).Append(m.ReturnType),
        IPropertySymbol p => p.Parameters.Select(x => x.Type).Append(p.Type),
        IFieldSymbol f => [f.Type],
        IEventSymbol e => [e.Type],
        _ => [],
    };

    private static IEnumerable<INamedTypeSymbol> Unwrap(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                foreach (var t in Unwrap(array.ElementType)) yield return t;
                break;
            case INamedTypeSymbol named:
                yield return named.OriginalDefinition;
                foreach (var arg in named.TypeArguments)
                    foreach (var t in Unwrap(arg)) yield return t;
                break;
        }
    }

    /// <summary>Invocations and object creations inside <paramref name="scope"/>, resolved to source methods.</summary>
    private static void CallEdges(string fromId, SyntaxNode scope, SemanticModel model, HashSet<(string, string, string, int)> edges, CancellationToken ct)
    {
        foreach (var node in scope.DescendantNodesAndSelf(n => n == scope || n is not BaseTypeDeclarationSyntax))
        {
            if (node is not (InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax or ConstructorInitializerSyntax or PrimaryConstructorBaseTypeSyntax))
                continue;

            var info = model.GetSymbolInfo(node, ct);
            var target = info.Symbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null);
            if (target is not IMethodSymbol method) continue;
            method = (method.ReducedFrom ?? method).OriginalDefinition;
            if (!InSource(method)) continue;
            edges.Add((fromId, SymbolText.Id(method), "calls", Line(node)));
        }
    }
}
