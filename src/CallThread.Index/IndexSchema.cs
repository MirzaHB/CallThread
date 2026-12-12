namespace CallThread.Index;

/// <summary>DDL for the index. Bump <see cref="Version"/> on any change: older files are deleted and rebuilt.</summary>
internal static class IndexSchema
{
    /// <summary>Stored in <c>PRAGMA user_version</c>.</summary>
    public const int Version = 2;

    public const string Create = """
        CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);

        CREATE TABLE files (
            key INTEGER PRIMARY KEY,
            path TEXT NOT NULL UNIQUE,       -- relative to the solution folder, forward slashes
            project TEXT NOT NULL,
            content_hash TEXT NOT NULL,      -- SHA-256 of the file text
            indexed_at TEXT NOT NULL);

        -- Symbol ids are long (namespaces, parameter types) and edges repeat them, so edges store
        -- integer keys into this table. Use the edge_list view to read edges with their text ids.
        CREATE TABLE names (key INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE);

        CREATE TABLE projects (
            name TEXT PRIMARY KEY,
            path TEXT NOT NULL,
            tfms TEXT NOT NULL,
            kind TEXT NOT NULL,              -- web | exe | lib | worker | razor | blazor-wasm
            is_test INTEGER NOT NULL,
            refs TEXT NOT NULL,              -- direct project references, comma separated
            transitive INTEGER NOT NULL,     -- further projects referenced only transitively
            ordinal INTEGER NOT NULL);       -- position in dependency order

        CREATE TABLE symbols (               -- one row per declaration: a partial type has a row per file
            id TEXT NOT NULL,                -- documentation comment id, as the tools print it
            kind TEXT NOT NULL,
            name TEXT NOT NULL,
            container_id TEXT,
            project TEXT NOT NULL,
            file_key INTEGER NOT NULL,       -- files.key
            line INTEGER NOT NULL,
            end_line INTEGER NOT NULL,
            signature TEXT NOT NULL,
            accessibility TEXT NOT NULL);

        CREATE VIEW symbol_list AS
            SELECT s.id, s.kind, s.name, s.container_id, s.project, files.path AS file, s.line, s.end_line, s.signature, s.accessibility
            FROM symbols s JOIN files ON files.key = s.file_key;

        CREATE TABLE edges (
            from_key INTEGER NOT NULL,       -- names.key
            to_key INTEGER NOT NULL,         -- names.key
            kind TEXT NOT NULL,              -- calls | implements | inherits | overrides | references_type
            file_key INTEGER NOT NULL,       -- files.key
            line INTEGER NOT NULL);

        CREATE VIEW edge_list AS
            SELECT f.id AS from_id, t.id AS to_id, e.kind, files.path AS file, e.line
            FROM edges e
            JOIN names f ON f.key = e.from_key
            JOIN names t ON t.key = e.to_key
            JOIN files ON files.key = e.file_key;

        -- Framework facts, written by IIndexContributor implementations.
        -- Display columns (handler_display, text, location...) hold the exact strings the live tools print,
        -- so cold-start answers match them. "location" columns are "path:line" as printed.
        CREATE TABLE endpoints (
            ordinal INTEGER NOT NULL,        -- order the live tool lists them in
            verb TEXT NOT NULL, route TEXT NOT NULL, handler_id TEXT, handler_display TEXT NOT NULL,
            kind TEXT NOT NULL,              -- controller | minimal
            project TEXT, location TEXT NOT NULL,
            tags TEXT);                      -- comma separated (auth, ...)
        CREATE TABLE di_registrations (
            ordinal INTEGER NOT NULL,
            service_id TEXT NOT NULL, impl_id TEXT, lifetime TEXT NOT NULL, kind TEXT NOT NULL,
            text TEXT NOT NULL,              -- "IOrderService ⇒ OrderService" (+ "  [kind]")
            file TEXT NOT NULL, line INTEGER NOT NULL, project TEXT, via TEXT);
        CREATE TABLE messages (
            ordinal INTEGER NOT NULL,
            message_id TEXT NOT NULL, display TEXT NOT NULL,
            kind TEXT NOT NULL,              -- request | notification | stream | message
            response TEXT, location TEXT NOT NULL);
        CREATE TABLE message_handlers (
            message_id TEXT NOT NULL, ordinal INTEGER NOT NULL,
            handler_id TEXT NOT NULL, display TEXT NOT NULL, location TEXT NOT NULL, is_test INTEGER NOT NULL);
        CREATE TABLE message_dispatches (
            message_id TEXT NOT NULL, ordinal INTEGER NOT NULL,
            verb TEXT NOT NULL,              -- sent | published | streamed
            caller TEXT NOT NULL, location TEXT NOT NULL);
        CREATE INDEX ix_di_service ON di_registrations (service_id);
        CREATE INDEX ix_endpoints_handler ON endpoints (handler_id);

        CREATE INDEX ix_symbols_name ON symbols (name COLLATE NOCASE);
        CREATE INDEX ix_symbols_id ON symbols (id);
        CREATE INDEX ix_symbols_file ON symbols (file_key);
        CREATE INDEX ix_edges_to ON edges (to_key);
        CREATE INDEX ix_edges_from ON edges (from_key);
        CREATE INDEX ix_edges_file ON edges (file_key);
        """;
}
