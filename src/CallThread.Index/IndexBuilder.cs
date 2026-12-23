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
public sealed record IndexBuildResult(int FilesIndexed, int FilesUnchanged, int FilesRemoved, int SymbolRows, TimeSpan Elapsed);

/// <summary>
/// Writes the symbol table for a solution snapshot. Incremental: files whose text hash is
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
            return new IndexBuildResult(indexed, unchanged, removed, writer.SymbolRows, timer.Elapsed);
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

        foreach (var node in root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax or EnumDeclarationSyntax))
        {
            switch (node)
            {
                case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax:
                    if (model.GetDeclaredSymbol(node, ct) is INamedTypeSymbol type)
                    {
                        AddSymbol(writer, type, node, project, path);
                        if (node is TypeDeclarationSyntax { ParameterList: not null } && PrimaryConstructor(type, node) is { } primary)
                            AddSymbol(writer, primary, node, project, path);
                    }

                    break;

                case BaseFieldDeclarationSyntax field:
                    foreach (var variable in field.Declaration.Variables)
                    {
                        if (model.GetDeclaredSymbol(variable, ct) is not { } fieldSymbol) continue;
                        AddSymbol(writer, fieldSymbol, variable, project, path);
                    }

                    break;

                case MemberDeclarationSyntax member and not BaseNamespaceDeclarationSyntax and not GlobalStatementSyntax:
                    if (model.GetDeclaredSymbol(member, ct) is { } memberSymbol)
                    {
                        AddSymbol(writer, memberSymbol, member, project, path);
                    }

                    break;
            }
        }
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
}
