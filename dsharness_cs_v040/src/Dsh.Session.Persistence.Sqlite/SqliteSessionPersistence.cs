using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Session.Persistence;
using Dsh.Session.Persistence.Jsonl;
using Microsoft.Data.Sqlite;

namespace Dsh.Session.Persistence.Sqlite;

public sealed class SqliteSessionPersistencePlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-session-persistence-sqlite";
    public IReadOnlyList<string> Inject => ["sessions"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var cfg = ParseConfig(config);
        var service = new SqliteSessionPersistence(ctx, cfg);
        ctx.Provide(PersistenceKeys.SessionPersistence, service);

        ctx.On<(Dsh.Core.Session.Session Session, SessionEvent Event)>(
            SessionKeys.Event,
            pair => service.OnSessionEvent(pair.Session, pair.Event),
            new EventOptions(Global: true));
        ctx.On<Dsh.Core.Session.Session>(
            SessionKeys.Flush,
            async session => await service.OnSessionFlushAsync(session).ConfigureAwait(false),
            new EventOptions(Global: true));
        ctx.On<Dsh.Core.Session.Session>(
            SessionKeys.Disposed,
            session => service.TrackSessionDisposed(session),
            new EventOptions(Global: true));

        ctx.Effect(async () => await service.DisposeAsync().ConfigureAwait(false), "dispose-sqlite-persistence");
        return ValueTask.CompletedTask;
    }

    private static SqlitePersistenceConfig ParseConfig(object? config)
    {
        if (config is SqlitePersistenceConfig typed)
            return typed;
        if (config is not IReadOnlyDictionary<string, object?> map)
            return new SqlitePersistenceConfig();

        var dbPath = map.TryGetValue("databasePath", out var p) && p is string ps && !string.IsNullOrWhiteSpace(ps)
            ? ps
            : map.TryGetValue("path", out var p2) && p2 is string ps2 && !string.IsNullOrWhiteSpace(ps2)
                ? ps2
                : null;
        var batchMs = map.TryGetValue("batchWindowMs", out var bw) && bw is not null
            ? Convert.ToInt32(bw, System.Globalization.CultureInfo.InvariantCulture)
            : 25;
        var cap = map.TryGetValue("channelCapacity", out var cc) && cc is not null
            ? Convert.ToInt32(cc, System.Globalization.CultureInfo.InvariantCulture)
            : 4096;
        return new SqlitePersistenceConfig(dbPath, batchMs, cap);
    }
}

/// <summary>
/// Additive .NET-native SQLite session persistence backend implementing
/// <see cref="ISessionPersistence"/> and <see cref="ISessionDeletablePersistence"/>.
/// Never modifies or auto-migrates pre-existing <c>.jsonl</c> or <c>.jsonl.zst</c> files.
/// </summary>
public sealed class SqliteSessionPersistence : HarnessService, ISessionPersistence, ISessionDeletablePersistence, IAsyncDisposable
{
    private readonly string _dbPath;
    private readonly SessionWriteBehindRouter _router;
    private readonly ConcurrentDictionary<string, SqliteSessionHandle> _activeWriters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _closingTasks = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _dbGate = new(1, 1);
    private SqliteConnection _connection;
    private int _disposed;
    private Task? _disposeTask;

    public SqliteSessionPersistence(HarnessContext defContext, SqlitePersistenceConfig? config = null)
        : base(defContext)
    {
        var cfg = config ?? new SqlitePersistenceConfig();
        _dbPath = string.IsNullOrWhiteSpace(cfg.DatabasePath)
            ? DefaultDatabasePath()
            : string.Equals(cfg.DatabasePath, ":memory:", StringComparison.Ordinal)
                ? ":memory:"
                : Path.GetFullPath(cfg.DatabasePath);

        if (!string.Equals(_dbPath, ":memory:", StringComparison.Ordinal))
        {
            var dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
        }

        _router = new SessionWriteBehindRouter(TimeSpan.FromMilliseconds(cfg.BatchWindowMs), cfg.ChannelCapacity);
        var builder = new SqliteConnectionStringBuilder { DataSource = _dbPath };
        _connection = new SqliteConnection(builder.ConnectionString);
        try
        {
            _connection.Open();
            SqlitePersistenceSchema.Initialize(_connection);
        }
        catch
        {
            _connection.Dispose();
            _router.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    private void EnsureNotDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    public async Task<ISessionHandle> CreateAsync(SessionHeader header, int inheritedEventCount = 0, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(header);
        if (string.IsNullOrWhiteSpace(header.SessionId))
            throw new ArgumentException("SessionId cannot be empty or whitespace.", nameof(header));
        EnsureNotDisposed();
        ct.ThrowIfCancellationRequested();

        if (_activeWriters.ContainsKey(header.SessionId))
            throw new SessionAlreadyExistsException(header.SessionId);

        var headerJson = JsonSerializer.Serialize(header, SqlitePersistenceJsonContext.Default.SessionHeader);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var leaseToken = Guid.NewGuid().ToString("N");

        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var tx = _connection.BeginTransaction();
            using (var check = _connection.CreateCommand())
            {
                check.Transaction = tx;
                check.CommandText = "SELECT 1 FROM sessions WHERE session_id = $sid;";
                check.Parameters.AddWithValue("$sid", header.SessionId);
                if (check.ExecuteScalar() is not null)
                    throw new SessionAlreadyExistsException(header.SessionId);
            }

            using (var insert = _connection.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO sessions(session_id, header_json, inherited_event_count, revision, size_bytes, created_at, updated_at)
                    VALUES ($sid, $hdr, $inh, 1, $size, $now, $now);
                    """;
                insert.Parameters.AddWithValue("$sid", header.SessionId);
                insert.Parameters.AddWithValue("$hdr", headerJson);
                insert.Parameters.AddWithValue("$inh", inheritedEventCount);
                insert.Parameters.AddWithValue("$size", Encoding.UTF8.GetByteCount(headerJson));
                insert.Parameters.AddWithValue("$now", now);
                insert.ExecuteNonQuery();
            }

            using (var lease = _connection.CreateCommand())
            {
                lease.Transaction = tx;
                lease.CommandText = "INSERT OR REPLACE INTO session_leases(session_id, owner_token, acquired_at) VALUES ($sid, $tok, $now);";
                lease.Parameters.AddWithValue("$sid", header.SessionId);
                lease.Parameters.AddWithValue("$tok", leaseToken);
                lease.Parameters.AddWithValue("$now", now);
                lease.ExecuteNonQuery();
            }

            tx.Commit();

            var handle = new SqliteSessionHandle(this, header, inheritedEventCount, SessionAccess.Write, leaseToken);
            _activeWriters[header.SessionId] = handle;
            return handle;
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<ISessionHandle> OpenAsync(string sessionId, SessionAccess access, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        EnsureNotDisposed();
        ct.ThrowIfCancellationRequested();

        if (access == SessionAccess.Write && _closingTasks.TryGetValue(sessionId, out var closingTask))
            await closingTask.WaitAsync(ct).ConfigureAwait(false);

        if (access == SessionAccess.Write && _activeWriters.ContainsKey(sessionId))
            throw new SessionAlreadyOwnedException(sessionId);

        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            SessionHeader header;
            int inherited;
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = "SELECT header_json, inherited_event_count FROM sessions WHERE session_id = $sid;";
                cmd.Parameters.AddWithValue("$sid", sessionId);
                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                    throw new SessionNotFoundException(sessionId);
                header = JsonSerializer.Deserialize(reader.GetString(0), SqlitePersistenceJsonContext.Default.SessionHeader)
                    ?? throw new SessionPersistenceCorruptionException(sessionId, "Header JSON deserialized to null.");
                inherited = reader.GetInt32(1);
            }

            string? leaseToken = null;
            if (access == SessionAccess.Write)
            {
                if (_activeWriters.ContainsKey(sessionId))
                    throw new SessionAlreadyOwnedException(sessionId);

                leaseToken = Guid.NewGuid().ToString("N");
                using var lease = _connection.CreateCommand();
                lease.CommandText = "INSERT OR REPLACE INTO session_leases(session_id, owner_token, acquired_at) VALUES ($sid, $tok, $now);";
                lease.Parameters.AddWithValue("$sid", sessionId);
                lease.Parameters.AddWithValue("$tok", leaseToken);
                lease.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                lease.ExecuteNonQuery();
            }

            var handle = new SqliteSessionHandle(this, header, inherited, access, leaseToken);
            if (access == SessionAccess.Write)
                _activeWriters[sessionId] = handle;
            return handle;
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        EnsureNotDisposed();
        foreach (var writer in _activeWriters.Values.ToArray())
        {
            try
            {
                await writer.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (SessionHandleClosedException)
            {
                // Closed concurrently while draining.
            }
        }

        foreach (var attached in _router.GetAttachedHandles())
        {
            await _router.DrainAsync(attached.Id, ct).ConfigureAwait(false);
            try
            {
                await attached.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (SessionHandleClosedException)
            {
                // Closed concurrently while draining.
            }
        }
    }

    public async Task<SessionPersistenceSnapshot?> StatAsync(string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        EnsureNotDisposed();
        ct.ThrowIfCancellationRequested();

        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT header_json, inherited_event_count, revision, size_bytes FROM sessions WHERE session_id = $sid;";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return null;

            var header = JsonSerializer.Deserialize(reader.GetString(0), SqlitePersistenceJsonContext.Default.SessionHeader)
                ?? throw new SessionPersistenceCorruptionException(sessionId, "Header JSON deserialized to null.");
            var inherited = reader.GetInt32(1);
            var rev = reader.GetInt64(2);
            var size = reader.GetInt64(3);
            return new SessionPersistenceSnapshot(sessionId, header, inherited, size, rev.ToString(), new SessionLocation("sqlite", _dbPath));
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<IReadOnlyList<SessionPersistenceSnapshot>> ListAsync(CancellationToken ct = default)
    {
        EnsureNotDisposed();
        ct.ThrowIfCancellationRequested();
        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = new List<SessionPersistenceSnapshot>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT session_id, header_json, inherited_event_count, revision, size_bytes FROM sessions ORDER BY updated_at DESC;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var sid = reader.GetString(0);
                var header = JsonSerializer.Deserialize(reader.GetString(1), SqlitePersistenceJsonContext.Default.SessionHeader)
                    ?? throw new SessionPersistenceCorruptionException(sid, "Header JSON deserialized to null.");
                var inherited = reader.GetInt32(2);
                var rev = reader.GetInt64(3);
                var size = reader.GetInt64(4);
                list.Add(new SessionPersistenceSnapshot(sid, header, inherited, size, rev.ToString(), new SessionLocation("sqlite", _dbPath)));
            }
            return list;
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public async Task<bool> DeleteAsync(string sessionId, CancellationToken ct = default)
    {
        EnsureNotDisposed();
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("Session id cannot be empty or whitespace.", nameof(sessionId));

        if (_closingTasks.TryGetValue(sessionId, out var closingTask))
            await closingTask.WaitAsync(ct).ConfigureAwait(false);

        if (_activeWriters.ContainsKey(sessionId))
            throw new SessionAlreadyOwnedException(sessionId);

        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_activeWriters.ContainsKey(sessionId))
                throw new SessionAlreadyOwnedException(sessionId);

            using var tx = _connection.BeginTransaction();
            int removed;
            using (var del = _connection.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM sessions WHERE session_id = $sid;";
                del.Parameters.AddWithValue("$sid", sessionId);
                removed = del.ExecuteNonQuery();
            }
            using (var delLease = _connection.CreateCommand())
            {
                delLease.Transaction = tx;
                delLease.CommandText = "DELETE FROM session_leases WHERE session_id = $sid;";
                delLease.Parameters.AddWithValue("$sid", sessionId);
                delLease.ExecuteNonQuery();
            }
            tx.Commit();
            return removed > 0;
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public void AttachLiveWriter(ISessionHandle writeHandle) => _router.Attach(writeHandle);

    internal void OnSessionEvent(Dsh.Core.Session.Session session, SessionEvent ev) => _router.RouteEvent(session.Id, ev);

    internal async Task OnSessionFlushAsync(Dsh.Core.Session.Session session)
    {
        if (_activeWriters.TryGetValue(session.Id, out var handle))
        {
            await handle.FlushAsync().ConfigureAwait(false);
            return;
        }
        if (_router.TryGetHandle(session.Id, out var attached))
        {
            await _router.DrainAsync(session.Id, CancellationToken.None).ConfigureAwait(false);
            await attached.FlushAsync().ConfigureAwait(false);
        }
    }

    internal void TrackSessionDisposed(Dsh.Core.Session.Session session)
    {
        var task = OnSessionDisposedAsync(session);
        if (task.IsCompleted) return;
        _closingTasks[session.Id] = task;
        _ = task.ContinueWith(
            static (t, state) =>
            {
                var (dict, id) = ((ConcurrentDictionary<string, Task>, string))state!;
                dict.TryRemove(new KeyValuePair<string, Task>(id, t));
            },
            (_closingTasks, session.Id),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task OnSessionDisposedAsync(Dsh.Core.Session.Session session)
    {
        if (_activeWriters.TryGetValue(session.Id, out var handle))
            await handle.CloseAsync().ConfigureAwait(false);
        else
            await _router.DetachAndDrainAsync(session.Id).ConfigureAwait(false);
    }

    internal async Task<SessionReadResult> ReadEventsAsync(string sessionId, int offset, int? length, CancellationToken ct)
    {
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset), "Offset cannot be negative.");
        if (length is < 0)
            throw new ArgumentOutOfRangeException(nameof(length), "Length cannot be negative.");

        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var events = new List<SessionEvent>();
            long totalBytes = 0;
            using var cmd = _connection.CreateCommand();
            if (length is int len)
            {
                cmd.CommandText = "SELECT event_json, byte_length FROM session_events WHERE session_id = $sid AND seq >= $off ORDER BY seq ASC LIMIT $len;";
                cmd.Parameters.AddWithValue("$len", Math.Max(0, len));
            }
            else
            {
                cmd.CommandText = "SELECT event_json, byte_length FROM session_events WHERE session_id = $sid AND seq >= $off ORDER BY seq ASC;";
            }
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$off", Math.Max(0, offset));

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var ev = JsonSerializer.Deserialize(reader.GetString(0), SqlitePersistenceJsonContext.Default.SessionEvent)
                    ?? throw new SessionPersistenceCorruptionException(sessionId, "Event JSON deserialized to null.");
                events.Add(ev);
                totalBytes += reader.GetInt64(1);
            }
            return new SessionReadResult(events, HasTornTail: false, ValidByteLength: totalBytes);
        }
        finally
        {
            _dbGate.Release();
        }
    }

    internal async Task AppendEventsAsync(string sessionId, string leaseToken, IReadOnlyList<SessionEvent> events, CancellationToken ct)
    {
        if (events.Count == 0)
            return;

        await _dbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var tx = _connection.BeginTransaction();
            using (var checkLease = _connection.CreateCommand())
            {
                checkLease.Transaction = tx;
                checkLease.CommandText = "SELECT owner_token FROM session_leases WHERE session_id = $sid;";
                checkLease.Parameters.AddWithValue("$sid", sessionId);
                var currentOwner = checkLease.ExecuteScalar() as string;
                if (!string.Equals(currentOwner, leaseToken, StringComparison.Ordinal))
                    throw new SessionOwnershipLostException(sessionId);
            }

            int? expectedNextSeq;
            using (var maxCmd = _connection.CreateCommand())
            {
                maxCmd.Transaction = tx;
                maxCmd.CommandText = "SELECT MAX(seq) FROM session_events WHERE session_id = $sid;";
                maxCmd.Parameters.AddWithValue("$sid", sessionId);
                var scalar = maxCmd.ExecuteScalar();
                expectedNextSeq = scalar is DBNull or null ? null : Convert.ToInt32(scalar) + 1;
            }

            long addedBytes = 0;
            using (var insert = _connection.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO session_events(session_id, seq, event_json, byte_length)
                    VALUES ($sid, $seq, $json, $len);
                    """;
                var pSid = insert.Parameters.Add("$sid", SqliteType.Text);
                var pSeq = insert.Parameters.Add("$seq", SqliteType.Integer);
                var pJson = insert.Parameters.Add("$json", SqliteType.Text);
                var pLen = insert.Parameters.Add("$len", SqliteType.Integer);

                foreach (var ev in events)
                {
                    if (expectedNextSeq is int exp && ev.Seq != exp)
                    {
                        throw new SessionPersistenceException(
                            "SESSION_SEQ_MISMATCH",
                            $"Session '{sessionId}' expected seq {exp} but received {ev.Seq}.");
                    }
                    expectedNextSeq = ev.Seq + 1;

                    var json = JsonSerializer.Serialize(ev, SqlitePersistenceJsonContext.Default.SessionEvent);
                    var bytes = Encoding.UTF8.GetByteCount(json);
                    pSid.Value = sessionId;
                    pSeq.Value = ev.Seq;
                    pJson.Value = json;
                    pLen.Value = bytes;
                    insert.ExecuteNonQuery();
                    addedBytes += bytes;
                }
            }

            using (var bump = _connection.CreateCommand())
            {
                bump.Transaction = tx;
                bump.CommandText = """
                    UPDATE sessions
                    SET revision = revision + 1,
                        size_bytes = size_bytes + $added,
                        updated_at = $now
                    WHERE session_id = $sid;
                    """;
                bump.Parameters.AddWithValue("$added", addedBytes);
                bump.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                bump.Parameters.AddWithValue("$sid", sessionId);
                bump.ExecuteNonQuery();
            }

            tx.Commit();
        }
        finally
        {
            _dbGate.Release();
        }
    }

    internal Task DrainRouterForSessionAsync(string sessionId, CancellationToken ct) =>
        _router.DrainAsync(sessionId, ct);

    internal Task DetachAndDrainRouterAsync(string sessionId) =>
        _router.DetachAndDrainAsync(sessionId);

    internal void ReleaseHandle(SqliteSessionHandle handle, string? leaseToken)
    {
        if (handle.Access != SessionAccess.Write)
            return;

        _activeWriters.TryRemove(new KeyValuePair<string, SqliteSessionHandle>(handle.Id, handle));
        if (leaseToken is null || Volatile.Read(ref _disposed) != 0)
            return;

        _dbGate.Wait();
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            using var del = _connection.CreateCommand();
            del.CommandText = "DELETE FROM session_leases WHERE session_id = $sid AND owner_token = $tok;";
            del.Parameters.AddWithValue("$sid", handle.Id);
            del.Parameters.AddWithValue("$tok", leaseToken);
            del.ExecuteNonQuery();
        }
        catch (SqliteException)
        {
            // Best-effort lease cleanup on close.
        }
        finally
        {
            _dbGate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        Task? task;
        lock (_activeWriters)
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

        var closing = _closingTasks.Values.ToArray();
        if (closing.Length > 0)
            await Task.WhenAll(closing).ConfigureAwait(false);

        foreach (var writer in _activeWriters.Values.ToArray())
            await writer.CloseAsync().ConfigureAwait(false);

        foreach (var attached in _router.GetAttachedHandles())
        {
            await _router.DetachAndDrainAsync(attached.Id).ConfigureAwait(false);
            await attached.CloseAsync().ConfigureAwait(false);
        }

        await _router.DisposeAsync().ConfigureAwait(false);

        await _dbGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _connection.Dispose();
        }
        finally
        {
            _dbGate.Release();
        }
    }

    private static string DefaultDatabasePath()
    {
        var dshHome = Environment.GetEnvironmentVariable("DSH_HOME");
        if (string.IsNullOrWhiteSpace(dshHome))
        {
            var home = Environment.GetEnvironmentVariable("HOME")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            dshHome = Path.Combine(home, ".dsh");
        }
        return Path.Combine(dshHome, "sessions", "sessions.sqlite");
    }
}
