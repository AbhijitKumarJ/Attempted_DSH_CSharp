using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Session.Persistence;
using Dsh.Session.Search;
using Microsoft.Data.Sqlite;

namespace Dsh.Session.Search.Sqlite;

public sealed record SqliteSessionSearchConfig(
    string? IndexPath = null,
    bool Warmup = false,
    int MaxLimit = 200);

public sealed class SqliteSessionSearchPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-session-search-sqlite";
    public IReadOnlyList<string> Inject => ["sessionPersistence"];

    public async ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var persistence = ctx.Get(PersistenceKeys.SessionPersistence);
        var cfg = ParseConfig(config);
        var service = new SqliteSessionSearchService(persistence, cfg);
        ctx.Provide(SessionSearchKeys.SessionSearch, service);
        ctx.Effect(async () => await service.DisposeAsync().ConfigureAwait(false), "dispose-sqlite-session-search");
        if (cfg.Warmup)
            await service.WarmupAsync().ConfigureAwait(false);
    }

    private static SqliteSessionSearchConfig ParseConfig(object? config)
    {
        if (config is SqliteSessionSearchConfig typed)
            return typed;
        if (config is not IReadOnlyDictionary<string, object?> map)
            return new SqliteSessionSearchConfig();

        var indexPath = map.TryGetValue("indexPath", out var ip) && ip is string ips && !string.IsNullOrWhiteSpace(ips)
            ? ips
            : map.TryGetValue("path", out var p) && p is string ps && !string.IsNullOrWhiteSpace(ps)
                ? ps
                : null;
        var warmup = map.TryGetValue("warmup", out var w) && w is bool wb && wb;
        var maxLimit = map.TryGetValue("maxLimit", out var ml) && ml is not null
            ? Convert.ToInt32(ml, System.Globalization.CultureInfo.InvariantCulture)
            : 200;
        return new SqliteSessionSearchConfig(indexPath, warmup, maxLimit);
    }
}

/// <summary>
/// Standalone FTS5 trigram SQLite session search over any <see cref="ISessionPersistence"/> backend.
/// Automatically indexes <c>.jsonl</c>, <c>.jsonl.zst</c>, and SQLite sessions without mutating them.
/// </summary>
public sealed class SqliteSessionSearchService : ISessionSearchService
{
    private readonly ISessionPersistence _persistence;
    private readonly SqliteSessionSearchConfig _config;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SqliteConnection? _connection;
    private int _disposed;
    private Task? _disposeTask;

    public SqliteSessionSearchService(ISessionPersistence persistence, SqliteSessionSearchConfig? config = null)
    {
        _persistence = persistence ?? throw new ArgumentNullException(nameof(persistence));
        _config = config ?? new SqliteSessionSearchConfig();
        if (_config.MaxLimit <= 0)
            throw new SessionSearchException("MaxLimit must be positive.", SessionSearchErrorCodes.InvalidConfig);

        var dbPath = string.IsNullOrWhiteSpace(_config.IndexPath)
            ? DefaultIndexPath()
            : string.Equals(_config.IndexPath, ":memory:", StringComparison.Ordinal)
                ? ":memory:"
                : Path.GetFullPath(_config.IndexPath);

        if (!string.Equals(dbPath, ":memory:", StringComparison.Ordinal))
        {
            var dir = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
        }

        SqliteConnection? conn = null;
        try
        {
            var builder = new SqliteConnectionStringBuilder { DataSource = dbPath };
            conn = new SqliteConnection(builder.ConnectionString);
            conn.Open();
            SqliteSearchSchema.Initialize(conn);
            _connection = conn;
        }
        catch (SqliteException ex)
        {
            conn?.Dispose();
            throw new SessionSearchException("Failed to initialize SQLite session search index.", SessionSearchErrorCodes.IndexFailed, ex);
        }
    }

    public SessionSearchCapabilities Capabilities => new(Enabled: Volatile.Read(ref _disposed) == 0, MaxLimit: _config.MaxLimit);

    public async Task WarmupAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || _connection is null)
            return;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _connection is null)
                return;
            await SyncIndexAsync(_connection, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SessionSearchHit>> SearchSessionsAsync(
        SessionSearchRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ct.IsCancellationRequested)
            throw new SessionSearchException("Search aborted.", SessionSearchErrorCodes.Aborted);
        if (Volatile.Read(ref _disposed) != 0 || _connection is null)
            throw new SessionSearchException("Session search service is closed.", SessionSearchErrorCodes.Closed);

        ValidateRequest(request);

        var gateAcquired = false;
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;

            if (Volatile.Read(ref _disposed) != 0 || _connection is null)
                throw new SessionSearchException("Session search service is closed.", SessionSearchErrorCodes.Closed);

            await SyncIndexAsync(_connection, ct).ConfigureAwait(false);
            return ExecuteQuery(_connection, request, ct);
        }
        catch (OperationCanceledException ex)
        {
            throw new SessionSearchException("Search aborted.", SessionSearchErrorCodes.Aborted, ex);
        }
        catch (SqliteException ex)
        {
            throw new SessionSearchException("SQLite session search failed.", SessionSearchErrorCodes.IndexFailed, ex);
        }
        finally
        {
            if (gateAcquired)
                _gate.Release();
        }
    }

    private void ValidateRequest(SessionSearchRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Query) || request.Query.Contains('\0'))
            throw new SessionSearchException("Search query must be non-empty and must not contain NUL bytes.", SessionSearchErrorCodes.InvalidQuery);

        if (request.Limit <= 0 || request.Limit > _config.MaxLimit)
            throw new SessionSearchException($"Search limit must be between 1 and {_config.MaxLimit}.", SessionSearchErrorCodes.InvalidLimit);

        if (request.Fields is not null)
        {
            foreach (var field in request.Fields)
            {
                if (!Enum.IsDefined(field))
                    throw new SessionSearchException($"Unknown search field value '{field}'.", SessionSearchErrorCodes.InvalidFilter);
            }
        }
    }

    private async Task SyncIndexAsync(SqliteConnection conn, CancellationToken ct)
    {
        var snapshots = await _persistence.ListAsync(ct).ConfigureAwait(false);
        var current = new Dictionary<string, (string Revision, long SizeBytes)>(StringComparer.Ordinal);

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT session_id, revision, size_bytes FROM indexed_sessions;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                current[reader.GetString(0)] = (reader.GetString(1), reader.GetInt64(2));
        }

        var liveIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var snap in snapshots)
        {
            ct.ThrowIfCancellationRequested();
            liveIds.Add(snap.SessionId);
            if (current.TryGetValue(snap.SessionId, out var existing)
                && string.Equals(existing.Revision, snap.Revision, StringComparison.Ordinal)
                && existing.SizeBytes == snap.SizeBytes)
            {
                continue;
            }

            IReadOnlyList<SessionEvent> events;
            try
            {
                await using var handle = await _persistence.OpenAsync(snap.SessionId, SessionAccess.Read, ct).ConfigureAwait(false);
                var read = await handle.ReadAsync(ct: ct).ConfigureAwait(false);
                events = read.Events;
            }
            catch (SessionNotFoundException)
            {
                RemoveSession(conn, snap.SessionId);
                continue;
            }

            ReplaceSessionDocs(conn, snap, events);
        }

        foreach (var staleId in current.Keys.Where(id => !liveIds.Contains(id)))
            RemoveSession(conn, staleId);
    }

    private static void ReplaceSessionDocs(SqliteConnection conn, SessionPersistenceSnapshot snap, IReadOnlyList<SessionEvent> events)
    {
        using var tx = conn.BeginTransaction();
        DeleteSessionRows(conn, tx, snap.SessionId);

        using (var insertDoc = conn.CreateCommand())
        {
            insertDoc.Transaction = tx;
            insertDoc.CommandText = "INSERT INTO search_docs(session_id, seq, time, field, body) VALUES ($sid, $seq, $time, $field, $body);";
            var pSid = insertDoc.Parameters.Add("$sid", SqliteType.Text);
            var pSeq = insertDoc.Parameters.Add("$seq", SqliteType.Integer);
            var pTime = insertDoc.Parameters.Add("$time", SqliteType.Integer);
            var pField = insertDoc.Parameters.Add("$field", SqliteType.Integer);
            var pBody = insertDoc.Parameters.Add("$body", SqliteType.Text);

            foreach (var doc in SessionContentExtractor.Extract(snap.Header, events))
            {
                pSid.Value = snap.SessionId;
                pSeq.Value = doc.Seq;
                pTime.Value = doc.Time;
                pField.Value = (int)doc.Field;
                pBody.Value = doc.Body;
                insertDoc.ExecuteNonQuery();
            }
        }

        using (var upsert = conn.CreateCommand())
        {
            upsert.Transaction = tx;
            upsert.CommandText = """
                INSERT INTO indexed_sessions(session_id, revision, size_bytes, updated_at)
                VALUES ($sid, $rev, $size, $now)
                ON CONFLICT(session_id) DO UPDATE SET revision = excluded.revision, size_bytes = excluded.size_bytes, updated_at = excluded.updated_at;
                """;
            upsert.Parameters.AddWithValue("$sid", snap.SessionId);
            upsert.Parameters.AddWithValue("$rev", snap.Revision);
            upsert.Parameters.AddWithValue("$size", snap.SizeBytes);
            upsert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            upsert.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private static void RemoveSession(SqliteConnection conn, string sessionId)
    {
        using var tx = conn.BeginTransaction();
        DeleteSessionRows(conn, tx, sessionId);
        tx.Commit();
    }

    private static void DeleteSessionRows(SqliteConnection conn, SqliteTransaction tx, string sessionId)
    {
        using (var delDocs = conn.CreateCommand())
        {
            delDocs.Transaction = tx;
            delDocs.CommandText = "DELETE FROM search_docs WHERE session_id = $sid;";
            delDocs.Parameters.AddWithValue("$sid", sessionId);
            delDocs.ExecuteNonQuery();
        }
        using (var delIdx = conn.CreateCommand())
        {
            delIdx.Transaction = tx;
            delIdx.CommandText = "DELETE FROM indexed_sessions WHERE session_id = $sid;";
            delIdx.Parameters.AddWithValue("$sid", sessionId);
            delIdx.ExecuteNonQuery();
        }
    }

    private static List<SessionSearchHit> ExecuteQuery(SqliteConnection conn, SessionSearchRequest request, CancellationToken ct)
    {
        var useFts = SearchQueryPlanner.CanUseTrigramFts(request.Query);
        using var cmd = conn.CreateCommand();
        var conditions = new List<string>();

        if (useFts)
        {
            cmd.CommandText = """
                SELECT d.session_id, d.seq, d.time, d.field, d.body
                FROM search_fts f
                JOIN search_docs d ON d.doc_id = f.rowid
                """;
            conditions.Add("search_fts MATCH $match");
            cmd.Parameters.AddWithValue("$match", SearchQueryPlanner.ToFts5Phrase(request.Query));
        }
        else
        {
            cmd.CommandText = "SELECT d.session_id, d.seq, d.time, d.field, d.body FROM search_docs d";
            conditions.Add("d.body LIKE $like ESCAPE '\\'");
            cmd.Parameters.AddWithValue("$like", $"%{SearchQueryPlanner.EscapeLike(request.Query)}%");
        }

        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            conditions.Add("d.session_id = $sid");
            cmd.Parameters.AddWithValue("$sid", request.SessionId);
        }

        if (request.Fields is { Count: > 0 } fields)
        {
            var placeholders = new List<string>(fields.Count);
            for (var i = 0; i < fields.Count; i++)
            {
                var pName = $"$f{i}";
                placeholders.Add(pName);
                cmd.Parameters.AddWithValue(pName, (int)fields[i]);
            }
            conditions.Add($"d.field IN ({string.Join(", ", placeholders)})");
        }

        cmd.CommandText += " WHERE " + string.Join(" AND ", conditions) + " ORDER BY d.time DESC, d.seq DESC LIMIT $limit;";
        cmd.Parameters.AddWithValue("$limit", request.Limit);

        var hits = new List<SessionSearchHit>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var body = reader.GetString(4);
            var (excerpt, spans) = SearchQueryPlanner.BuildExcerpt(body, request.Query);
            hits.Add(new SessionSearchHit(
                SessionId: reader.GetString(0),
                Seq: reader.GetInt32(1),
                Time: reader.GetInt64(2),
                Field: (SessionSearchField)reader.GetInt32(3),
                Excerpt: excerpt,
                Highlights: spans));
        }

        return hits;
    }

    public ValueTask DisposeAsync()
    {
        Task? task;
        lock (_config)
        {
            if (_disposeTask is null)
                _disposeTask = DisposeCoreAsync();
            task = _disposeTask;
        }
        return new ValueTask(task);
    }

    private async Task DisposeCoreAsync()
    {
        Volatile.Write(ref _disposed, 1);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _connection?.Dispose();
            _connection = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string DefaultIndexPath()
    {
        var dshHome = Environment.GetEnvironmentVariable("DSH_HOME");
        if (string.IsNullOrWhiteSpace(dshHome))
        {
            var home = Environment.GetEnvironmentVariable("HOME")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            dshHome = Path.Combine(home, ".dsh");
        }
        return Path.Combine(dshHome, "cache", "session-search.sqlite");
    }
}
