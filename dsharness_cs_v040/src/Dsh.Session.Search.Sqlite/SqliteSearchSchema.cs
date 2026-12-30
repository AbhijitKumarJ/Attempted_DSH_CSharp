using Microsoft.Data.Sqlite;

namespace Dsh.Session.Search.Sqlite;

internal static class SqliteSearchSchema
{
    public static void Initialize(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;

            CREATE TABLE IF NOT EXISTS indexed_sessions (
                session_id TEXT PRIMARY KEY,
                revision TEXT NOT NULL,
                size_bytes INTEGER NOT NULL,
                updated_at INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS search_docs (
                doc_id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id TEXT NOT NULL,
                seq INTEGER NOT NULL,
                time INTEGER NOT NULL,
                field INTEGER NOT NULL,
                body TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_search_docs_session ON search_docs(session_id);

            CREATE VIRTUAL TABLE IF NOT EXISTS search_fts USING fts5(
                body,
                content='search_docs',
                content_rowid='doc_id',
                tokenize='trigram'
            );

            CREATE TRIGGER IF NOT EXISTS search_docs_ai AFTER INSERT ON search_docs BEGIN
                INSERT INTO search_fts(rowid, body) VALUES (new.doc_id, new.body);
            END;

            CREATE TRIGGER IF NOT EXISTS search_docs_ad AFTER DELETE ON search_docs BEGIN
                INSERT INTO search_fts(search_fts, rowid, body) VALUES ('delete', old.doc_id, old.body);
            END;
            """;
        cmd.ExecuteNonQuery();
    }
}
