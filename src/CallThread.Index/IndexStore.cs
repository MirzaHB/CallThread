using System.Globalization;
using System.Reflection;
using Microsoft.Data.Sqlite;

namespace CallThread.Index;

/// <summary>Creates, versions and opens the SQLite file.</summary>
public sealed class IndexStore(string path)
{
    /// <summary>Changes with every build of the tool; an index written by another version is rebuilt.</summary>
    public static string ToolVersion { get; } =
        typeof(IndexStore).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";

    public string Path { get; } = System.IO.Path.GetFullPath(path);

    public bool Exists => File.Exists(Path);

    /// <summary>
    /// Opens the index for writing, creating it (and the .callthread folder with its own
    /// .gitignore) when missing, and deleting it first when its schema or tool version differs.
    /// </summary>
    /// <returns>The open connection and whether the index started out empty.</returns>
    public (SqliteConnection Connection, bool Fresh) OpenForWrite()
    {
        var dir = System.IO.Path.GetDirectoryName(Path)!;
        Directory.CreateDirectory(dir);
        if (System.IO.Path.GetFileName(dir) == IndexOptions.FolderName)
        {
            var ignore = System.IO.Path.Combine(dir, ".gitignore");
            if (!File.Exists(ignore))
                File.WriteAllText(ignore, "# Created by CallThread: local index cache, never commit it.\n*\n");
        }

        if (Exists)
        {
            var connection = Open(readOnly: false);
            if (IsCurrent(connection))
                return (connection, false);

            connection.Dispose();
            Delete();
        }

        var fresh = Open(readOnly: false);
        using (var cmd = fresh.CreateCommand())
        {
            cmd.CommandText = IndexSchema.Create + $"\nPRAGMA user_version = {IndexSchema.Version};";
            cmd.ExecuteNonQuery();
        }

        SetMeta(fresh, "tool_version", ToolVersion);
        return (fresh, true);
    }

    /// <summary>Opens an existing index read-only, or returns null when there is none (or it is from another version).</summary>
    public SqliteConnection? OpenForRead()
    {
        if (!Exists) return null;
        try
        {
            var connection = Open(readOnly: true);
            if (IsCurrent(connection)) return connection;
            connection.Dispose();
            return null;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private SqliteConnection Open(bool readOnly)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            // No pooling: lets the file be deleted and rebuilt without lingering handles (Windows).
            Pooling = false,
            DefaultTimeout = 10,
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = readOnly ? "PRAGMA busy_timeout = 5000;" : "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 5000;";
        cmd.ExecuteNonQuery();
        return connection;
    }

    private static bool IsCurrent(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        if (Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) != IndexSchema.Version) return false;
        return GetMeta(connection, "tool_version") == ToolVersion;
    }

    private void Delete()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var file = Path + suffix;
            if (File.Exists(file)) File.Delete(file);
        }
    }

    internal static string? GetMeta(SqliteConnection connection, string key)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $key";
        cmd.Parameters.AddWithValue("$key", key);
        try
        {
            return cmd.ExecuteScalar() as string;
        }
        catch (SqliteException)
        {
            return null; // no meta table: not our schema
        }
    }

    internal static void SetMeta(SqliteConnection connection, string key, string value, SqliteTransaction? transaction = null)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "INSERT INTO meta (key, value) VALUES ($key, $value) ON CONFLICT (key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$value", value);
        cmd.ExecuteNonQuery();
    }
}
