using System.Globalization;
using Microsoft.Data.Sqlite;
using CallThread.Core.Formatting;
using CallThread.Core.Frameworks;
using CallThread.Core.Queries;

namespace CallThread.Index;

/// <summary>Answers find_symbol / project_graph from the persisted index while the live workspace loads.</summary>
public sealed class IndexReader(IndexStore store) : IIndexReader
{
    private static readonly Dictionary<string, string[]> KindGroups = new(StringComparer.Ordinal)
    {
        ["type"] = ["class", "interface", "struct", "record", "record struct", "enum", "delegate"],
        ["class"] = ["class"],
        ["record"] = ["record", "record struct"],
        ["struct"] = ["struct"],
        ["interface"] = ["interface"],
        ["enum"] = ["enum"],
        ["delegate"] = ["delegate"],
        ["method"] = ["method", "operator"],
        ["ctor"] = ["ctor"],
        ["property"] = ["property", "indexer"],
        ["field"] = ["field", "const", "enum member"],
        ["event"] = ["event"],
    };

    private static readonly string[] TypeKinds = KindGroups["type"];

    public string Path => store.Path;

    public DateTimeOffset? BuiltAt
    {
        get
        {
            using var connection = store.OpenForRead();
            return connection is null ? null : ReadBuiltAt(connection);
        }
    }

    public string? StatusLine()
    {
        using var connection = store.OpenForRead();
        if (connection is null) return null;
        var builtAt = ReadBuiltAt(connection);
        if (builtAt is null) return null;
        var symbols = Scalar(connection, "SELECT COUNT(DISTINCT id) FROM symbols");
        var edges = Scalar(connection, "SELECT COUNT(*) FROM edges");
        var files = Scalar(connection, "SELECT COUNT(*) FROM files");
        var size = new FileInfo(store.Path).Length;
        return $"Index: {symbols} symbols, {edges} edges, {files} files · {size / 1024.0:F0} KB · updated {builtAt.Value.ToLocalTime():HH:mm:ss} · {store.Path}";
    }

    public Task<string?> FindSymbolAsync(string query, string? kind, string? project, int limit, int budget, CancellationToken ct)
    {
        using var connection = store.OpenForRead();
        if (connection is null) return Task.FromResult<string?>(null);

        query = query.Trim();
        kind = string.IsNullOrWhiteSpace(kind) ? null : kind.Trim().ToLowerInvariant();
        if (query.Length == 0 || (kind is not null && !KindGroups.ContainsKey(kind))) return Task.FromResult<string?>(null);

        var parts = query.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var name = parts.Length > 0 ? parts[^1] : query;
        var qualifier = parts.Length > 1 ? string.Join('.', parts[..^1]) : null;

        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, kind, name, file, line, project, COUNT(*) OVER (PARTITION BY id) AS parts
            FROM symbol_list WHERE name LIKE $pattern ESCAPE '\' AND ($project IS NULL OR project = $project COLLATE NOCASE)
            ORDER BY id, length(file), file
            """;
        cmd.Parameters.AddWithValue("$pattern", "%" + name.Replace(@"\", @"\\", StringComparison.Ordinal).Replace("%", @"\%", StringComparison.Ordinal).Replace("_", @"\_", StringComparison.Ordinal) + "%");
        cmd.Parameters.AddWithValue("$project", (object?)project ?? DBNull.Value);

        var rows = new List<(string Id, string Kind, string Name, string Location)>();
        string? lastId = null;
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var id = reader.GetString(0);
                if (id == lastId) continue; // partial declarations: first file wins, others counted
                lastId = id;
                var rowKind = reader.GetString(1);
                if (kind is not null ? !KindGroups[kind].Contains(rowKind) : rowKind == "ctor") continue; // like the live tool: ctors only with kind=ctor
                if (qualifier is not null && !ContainerPath(id).Contains(qualifier, StringComparison.OrdinalIgnoreCase)) continue;
                var partCount = reader.GetInt32(6);
                var location = $"{reader.GetString(3)}:{reader.GetInt32(4)}" + (partCount > 1 ? $" (+{partCount - 1} partial)" : "");
                rows.Add((id, rowKind, reader.GetString(2), location));
            }
        }

        if (rows.Count == 0) return Task.FromResult<string?>(null);

        var ranked = rows
            .OrderBy(r => Rank(r.Name, name))
            .ThenBy(r => TypeKinds.Contains(r.Kind) ? 0 : 1)
            .ThenBy(r => r.Name.Length)
            .ThenBy(r => r.Id, StringComparer.Ordinal)
            .ToList();

        limit = Math.Clamp(limit, 1, 200);
        var o = new Output(budget);
        o.Line(ranked.Count > limit
            ? $"{ranked.Count} matches for '{query}', showing {limit}"
            : $"{Output.Plural(ranked.Count, "match", "matches")} for '{query}'");
        var width = ranked.Take(limit).Max(r => r.Kind.Length) + 2;
        foreach (var r in ranked.Take(limit))
            o.Line($"{Output.Pad(r.Kind, width)}{r.Id}  {r.Location}");
        return Task.FromResult<string?>(o.Render("Narrow with kind=, project= or a qualified name (Type.Member)."));
    }

    public Task<string?> ProjectGraphAsync(int budget, CancellationToken ct)
    {
        using var connection = store.OpenForRead();
        if (connection is null) return Task.FromResult<string?>(null);

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name, path, tfms, kind, is_test, refs, transitive FROM projects ORDER BY ordinal";
        var projects = new List<(string Label, string Path, string Tfms, string Kind, string Refs, int Transitive)>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var label = reader.GetString(0) + (reader.GetInt32(4) == 1 ? " [test]" : "");
                projects.Add((label, reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(5), reader.GetInt32(6)));
            }
        }

        if (projects.Count == 0) return Task.FromResult<string?>(null);

        var o = new Output(budget);
        o.Line($"{Output.Plural(projects.Count, "project")} in dependency order (→ = direct project references)");
        var width = projects.Max(p => p.Label.Length) + 2;
        foreach (var p in projects)
        {
            var line = $"{Output.Pad(p.Label, width)}{Output.Pad(p.Kind, 6)}{p.Tfms}";
            if (p.Refs.Length > 0) line += "  → " + p.Refs.Replace(",", ", ", StringComparison.Ordinal);
            if (p.Transitive > 0) line += $" (+{p.Transitive} transitive)";
            o.Line(line);
            o.Line($"  {p.Path}");
        }

        return Task.FromResult<string?>(o.Render());
    }

    public Task<string?> EndpointsAsync(string? filter, string? project, int limit, int budget, CancellationToken ct)
    {
        using var connection = store.OpenForRead();
        if (connection is null) return Task.FromResult<string?>(null);

        var rows = new List<EndpointRow>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT verb, route, handler_id, handler_display, kind, location, project, tags FROM endpoints ORDER BY ordinal";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(new EndpointRow(
                    reader.GetString(0), reader.GetString(1), NullableString(reader, 2), reader.GetString(3), reader.GetString(4),
                    reader.GetString(5), NullableString(reader, 6),
                    NullableString(reader, 7)?.Split(',') ?? []));
            }
        }

        IReadOnlyList<EndpointRow> list = string.IsNullOrWhiteSpace(filter) ? rows : FrameworkRows.Filter(rows, filter);
        if (!string.IsNullOrWhiteSpace(project))
        {
            if (CanonicalProject(connection, project) is not { } name) return Task.FromResult<string?>(null);
            list = list.Where(r => r.Project == name).ToList();
        }

        var conventional = int.TryParse(IndexStore.GetMeta(connection, "fact.endpoints.conventional"), CultureInfo.InvariantCulture, out var c) ? c : 0;
        return Task.FromResult<string?>(FrameworkRows.RenderEndpoints(list, rows.Count, conventional, filter, limit, budget));
    }

    public Task<string?> DiRegistrationsAsync(string? project, int limit, int budget, CancellationToken ct)
    {
        using var connection = store.OpenForRead();
        if (connection is null) return Task.FromResult<string?>(null);

        string? projectName = null;
        if (!string.IsNullOrWhiteSpace(project) && (projectName = CanonicalProject(connection, project)) is null)
            return Task.FromResult<string?>(null);

        var rows = new List<DiRow>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT service_id, impl_id, lifetime, kind, text, file, line, project, via FROM di_registrations
                WHERE $project IS NULL OR project = $project ORDER BY ordinal
                """;
            cmd.Parameters.AddWithValue("$project", (object?)projectName ?? DBNull.Value);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(new DiRow(
                    reader.GetString(0), NullableString(reader, 1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.GetString(5), reader.GetInt32(6), NullableString(reader, 7), NullableString(reader, 8)));
            }
        }

        return Task.FromResult<string?>(FrameworkRows.RenderRegistrations(rows, projectName, limit, budget));
    }

    public Task<string?> MessageHandlersAsync(string? message, int limit, int budget, CancellationToken ct)
    {
        using var connection = store.OpenForRead();
        if (connection is null) return Task.FromResult<string?>(null);

        var messages = new List<(string Id, string Display, string Kind, string? Response, string Location)>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT message_id, display, kind, response, location FROM messages ORDER BY ordinal";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                messages.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), NullableString(reader, 3), reader.GetString(4)));
        }

        var handlers = ReadGrouped(connection, "SELECT message_id, handler_id, display, location, is_test FROM message_handlers ORDER BY message_id, ordinal",
            r => new MessageHandlerRow(r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4) == 1));
        var dispatches = ReadGrouped(connection, "SELECT message_id, verb, caller, location FROM message_dispatches ORDER BY message_id, ordinal",
            r => new MessageDispatchRow(r.GetString(1), r.GetString(2), r.GetString(3)));

        var rows = messages.Select(m => new MessageRow(
                m.Id, m.Display, m.Kind, m.Response, m.Location,
                handlers.GetValueOrDefault(m.Id) ?? [], dispatches.GetValueOrDefault(m.Id) ?? []))
            .ToList();

        if (!string.IsNullOrWhiteSpace(message))
        {
            // Only answer when the name picks out messages unambiguously; otherwise wait for the live resolver.
            var name = message.Trim();
            var byMessage = rows.Where(r => NameMatches(r.MessageId, r.Display, name)).ToList();
            var byHandler = rows.Where(r => r.Handlers.Any(h => NameMatches(h.HandlerId, null, name))).ToList();
            List<MessageRow> picked = byMessage.Count == 1 && byHandler.Count == 0 ? byMessage
                : byMessage.Count == 0 && byHandler.Count > 0 ? byHandler
                : [];
            if (picked.Count == 0) return Task.FromResult<string?>(null);
            return Task.FromResult<string?>(FrameworkRows.RenderMessages(picked, 0, forOneMessage: true, limit, budget));
        }

        var handlerCount = int.TryParse(IndexStore.GetMeta(connection, "fact.messages.handlers"), CultureInfo.InvariantCulture, out var n) ? n : 0;
        return Task.FromResult<string?>(FrameworkRows.RenderMessages(rows, handlerCount, forOneMessage: false, limit, budget));
    }

    /// <summary>Matches a type by documentation id, full name, simple name or display ("IRepository&lt;T&gt;").</summary>
    private static bool NameMatches(string id, string? display, string query)
    {
        if (string.Equals(id, query, StringComparison.Ordinal)) return true;
        if (display is not null && string.Equals(display, query, StringComparison.OrdinalIgnoreCase)) return true;
        var full = id.Length > 2 && id[1] == ':' ? id[2..] : id;
        var tick = full.IndexOf('`', StringComparison.Ordinal);
        if (tick >= 0) full = full[..tick];
        var q = query;
        var angle = q.IndexOf('<', StringComparison.Ordinal);
        if (angle >= 0) q = q[..angle];
        return string.Equals(full, q, StringComparison.OrdinalIgnoreCase)
            || full.EndsWith("." + q, StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, List<T>> ReadGrouped<T>(SqliteConnection connection, string sql, Func<SqliteDataReader, T> map)
    {
        var result = new Dictionary<string, List<T>>(StringComparer.Ordinal);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0);
            if (!result.TryGetValue(key, out var list)) result[key] = list = [];
            list.Add(map(reader));
        }

        return result;
    }

    /// <summary>The project's display name as stored, matched case-insensitively; null when unknown.</summary>
    private static string? CanonicalProject(SqliteConnection connection, string name)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM projects WHERE name = $name COLLATE NOCASE LIMIT 1";
        cmd.Parameters.AddWithValue("$name", name.Trim());
        return cmd.ExecuteScalar() as string;
    }

    private static string? NullableString(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTimeOffset? ReadBuiltAt(SqliteConnection connection)
        => IndexStore.GetMeta(connection, "built_at") is { } text
           && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at
            : null;

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static int Rank(string candidate, string query)
    {
        if (string.Equals(candidate, query, StringComparison.Ordinal)) return 0;
        if (string.Equals(candidate, query, StringComparison.OrdinalIgnoreCase)) return 1;
        if (candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 2;
        return 3;
    }

    /// <summary>"M:Ns.Type.Member(args)" → "Ns.Type" (the containers, for qualifier matching).</summary>
    private static string ContainerPath(string id)
    {
        var body = id.Length > 2 ? id[2..] : id;
        var paren = body.IndexOf('(', StringComparison.Ordinal);
        if (paren >= 0) body = body[..paren];
        var dot = body.LastIndexOf('.');
        return dot > 0 ? body[..dot] : "";
    }
}
