using Microsoft.Data.Sqlite;
using CallThread.Core.Frameworks;

namespace CallThread.Index;

/// <summary>Row writer used inside one index transaction. Paths are solution-relative.</summary>
public sealed class IndexWriter : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction _transaction;
    private readonly Dictionary<string, SqliteCommand> _commands = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _files = new(StringComparer.Ordinal);

    internal IndexWriter(SqliteConnection connection)
    {
        _connection = connection;
        _transaction = connection.BeginTransaction();
    }

    internal int SymbolRows { get; private set; }

    internal int EdgeRows { get; private set; }

    public void AddEndpoint(int ordinal, EndpointRow row)
        => Run("INSERT INTO endpoints VALUES ($a, $b, $c, $d, $e, $f, $g, $h, $i)",
            ordinal, row.Verb, row.Route, row.HandlerId, row.HandlerDisplay, row.Kind, row.Project, row.Location,
            row.Tags.Count == 0 ? null : string.Join(',', row.Tags));

    public void AddDiRegistration(int ordinal, DiRow row)
        => Run("INSERT INTO di_registrations VALUES ($a, $b, $c, $d, $e, $f, $g, $h, $i, $j)",
            ordinal, row.ServiceId, row.ImplementationId, row.Lifetime, row.Kind, row.Text, row.Path, row.Line, row.Project, row.Via);

    public void AddMessage(int ordinal, MessageRow row)
    {
        Run("INSERT INTO messages VALUES ($a, $b, $c, $d, $e, $f)", ordinal, row.MessageId, row.Display, row.Kind, row.Response, row.Location);
        for (var i = 0; i < row.Handlers.Count; i++)
        {
            var h = row.Handlers[i];
            Run("INSERT INTO message_handlers VALUES ($a, $b, $c, $d, $e, $f)", row.MessageId, i, h.HandlerId, h.Display, h.Location, h.IsTest ? 1 : 0);
        }

        for (var i = 0; i < row.Dispatches.Count; i++)
        {
            var d = row.Dispatches[i];
            Run("INSERT INTO message_dispatches VALUES ($a, $b, $c, $d, $e)", row.MessageId, i, d.Verb, d.Caller, d.Location);
        }
    }

    /// <summary>Stores a framework fact that isn't a row (e.g. a count) under a meta key.</summary>
    public void SetFact(string key, string value) => SetMeta("fact." + key, value);

    internal void AddSymbol(string id, string kind, string name, string? containerId, string project, string file, int line, int endLine, string signature, string accessibility)
    {
        Run("INSERT INTO symbols VALUES ($a, $b, $c, $d, $e, $f, $g, $h, $i, $j)",
            id, kind, name, containerId, project, FileKey(file), line, endLine, signature, accessibility);
        SymbolRows++;
    }

    internal void AddEdge(string fromId, string toId, string kind, string file, int line)
    {
        Run("INSERT INTO edges VALUES ($a, $b, $c, $d, $e)", Name(fromId), Name(toId), kind, FileKey(file), line);
        EdgeRows++;
    }

    /// <summary>Records a file with its hash; must be called before edges are added for it.</summary>
    internal void SetFile(string path, string project, string hash, string indexedAt)
    {
        _files[path] = Scalar(
            "INSERT INTO files (path, project, content_hash, indexed_at) VALUES ($a, $b, $c, $d) "
            + "ON CONFLICT (path) DO UPDATE SET project = excluded.project, content_hash = excluded.content_hash, indexed_at = excluded.indexed_at "
            + "RETURNING key",
            path, project, hash, indexedAt);
    }

    private long FileKey(string path)
        => _files.TryGetValue(path, out var key) ? key : throw new InvalidOperationException($"SetFile was not called for {path}.");

    private long Name(string id)
    {
        if (!_names.TryGetValue(id, out var key))
        {
            key = Scalar("INSERT INTO names (id) VALUES ($a) ON CONFLICT (id) DO UPDATE SET id = excluded.id RETURNING key", id);
            _names[id] = key;
        }

        return key;
    }

    /// <summary>Drops interned ids no edge points at any more (after files changed or were removed).</summary>
    internal void PruneNames()
        => Run("DELETE FROM names WHERE key NOT IN (SELECT from_key FROM edges UNION SELECT to_key FROM edges)");

    /// <summary>Removes everything that came from one file (before re-indexing it, or when it was deleted).</summary>
    internal void DeleteFile(string path)
    {
        Run("DELETE FROM symbols WHERE file_key = (SELECT key FROM files WHERE path = $a)", path);
        Run("DELETE FROM edges WHERE file_key = (SELECT key FROM files WHERE path = $a)", path);
        Run("DELETE FROM files WHERE path = $a", path);
        _files.Remove(path);
    }

    internal void ReplaceProjects(IEnumerable<(string Name, string Path, string Tfms, string Kind, bool IsTest, string Refs, int Transitive)> projects)
    {
        Run("DELETE FROM projects");
        var ordinal = 0;
        foreach (var p in projects)
            Run("INSERT OR REPLACE INTO projects VALUES ($a, $b, $c, $d, $e, $f, $g, $h)", p.Name, p.Path, p.Tfms, p.Kind, p.IsTest ? 1 : 0, p.Refs, p.Transitive, ordinal++);
    }

    internal void ClearFrameworkFacts()
    {
        Run("DELETE FROM endpoints");
        Run("DELETE FROM di_registrations");
        Run("DELETE FROM message_handlers");
        Run("DELETE FROM messages");
        Run("DELETE FROM message_dispatches");
        Run("DELETE FROM meta WHERE key LIKE 'fact.%'");
    }

    internal void SetMeta(string key, string value) => IndexStore.SetMeta(_connection, key, value, _transaction);

    internal void Commit() => _transaction.Commit();

    private void Run(string sql, params object?[] values) => Command(sql, values).ExecuteNonQuery();

    private long Scalar(string sql, params object?[] values) => (long)Command(sql, values).ExecuteScalar()!;

    private SqliteCommand Command(string sql, object?[] values)
    {
        if (!_commands.TryGetValue(sql, out var cmd))
        {
            cmd = _connection.CreateCommand();
            cmd.Transaction = _transaction;
            cmd.CommandText = sql;
            for (var i = 0; i < values.Length; i++)
                cmd.Parameters.Add(new SqliteParameter("$" + (char)('a' + i), null));
            cmd.Prepare();
            _commands[sql] = cmd;
        }

        for (var i = 0; i < values.Length; i++)
            cmd.Parameters[i].Value = values[i] ?? DBNull.Value;
        return cmd;
    }

    public void Dispose()
    {
        foreach (var cmd in _commands.Values) cmd.Dispose();
        _transaction.Dispose();
    }
}
