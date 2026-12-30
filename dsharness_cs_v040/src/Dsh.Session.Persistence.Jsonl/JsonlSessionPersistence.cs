using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Session.Persistence;

namespace Dsh.Session.Persistence.Jsonl;

public sealed record JsonlPersistenceConfig(
    string RootDirectory,
    JsonlCompressionMode Compression = JsonlCompressionMode.Zstd,
    int CompressionLevel = 3,
    int BatchWindowMs = 25,
    int ChannelCapacity = 4096);

public sealed class JsonlSessionPersistencePlugin : IPlugin
{
    public string Name => "@dsh/session-persistence-jsonl";
    public IReadOnlyList<string> Inject => ["sessions"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var cfg = ParseConfig(config);

        var service = new JsonlSessionPersistence(ctx, cfg);
        ctx.Provide(PersistenceKeys.SessionPersistence, service);

        // Single global subscription routing post-commit events, flush barriers, and disposal into active write handles.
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

        ctx.Effect(async () => await service.DisposeAsync().ConfigureAwait(false), "dispose-jsonl-persistence");
        return ValueTask.CompletedTask;
    }

    private static JsonlPersistenceConfig ParseConfig(object? config)
    {
        if (config is JsonlPersistenceConfig typed)
            return typed;

        var defaults = new JsonlPersistenceConfig(DefaultSessionsDirectory());
        if (config is null)
            return defaults;

        if (config is not IReadOnlyDictionary<string, object?> map)
            throw new ArgumentException("JsonlPersistenceConfig or YAML config map is required.", nameof(config));

        var directory = ReadNonEmptyString(map, "directory")
            ?? ReadNonEmptyString(map, "rootDirectory")
            ?? ReadNonEmptyString(map, "root")
            ?? defaults.RootDirectory;

        var compression = defaults.Compression;
        if (map.TryGetValue("compression", out var rawCompression) && rawCompression is not null)
        {
            compression = rawCompression switch
            {
                bool b => b ? JsonlCompressionMode.Zstd : JsonlCompressionMode.None,
                string s when string.Equals(s, "none", StringComparison.OrdinalIgnoreCase) => JsonlCompressionMode.None,
                string s when string.Equals(s, "zstd", StringComparison.OrdinalIgnoreCase) => JsonlCompressionMode.Zstd,
                _ => throw new ArgumentException($"Unsupported compression mode '{rawCompression}'.", nameof(config))
            };
        }

        var compressionLevel = ReadInt(map, "compressionLevel") ?? defaults.CompressionLevel;
        var batchWindowMs = ReadInt(map, "batchWindowMs") ?? defaults.BatchWindowMs;
        var channelCapacity = ReadInt(map, "channelCapacity") ?? defaults.ChannelCapacity;

        return new JsonlPersistenceConfig(
            RootDirectory: directory,
            Compression: compression,
            CompressionLevel: compressionLevel,
            BatchWindowMs: batchWindowMs,
            ChannelCapacity: channelCapacity);
    }

    private static string DefaultSessionsDirectory()
    {
        var home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".dsh", "sessions");
    }

    private static string? ReadNonEmptyString(IReadOnlyDictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var raw) && raw is string s && !string.IsNullOrWhiteSpace(s)
            ? s
            : null;

    private static int? ReadInt(IReadOnlyDictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var raw) && raw is not null
            ? Convert.ToInt32(raw, CultureInfo.InvariantCulture)
            : null;
}

public sealed class JsonlSessionPersistence : HarnessService, ISessionPersistence, ISessionDeletablePersistence, IAsyncDisposable
{
    private sealed record UnmaterializedEntry(
        SessionHeader Header,
        int InheritedEventCount,
        string Path,
        JsonlCompressionMode Compression);

    private readonly JsonlPersistenceConfig _config;
    private readonly SessionWriteBehindRouter _router;
    private readonly ConcurrentDictionary<string, JsonlSessionHandle> _activeWriters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, UnmaterializedEntry> _inProcessCreated = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _revisionCounter = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _closingTasks = new(StringComparer.Ordinal);

    public JsonlSessionPersistence(HarnessContext defContext, JsonlPersistenceConfig config)
        : base(defContext)
    {
        _config = config;
        _router = new SessionWriteBehindRouter(TimeSpan.FromMilliseconds(config.BatchWindowMs), config.ChannelCapacity);
        Directory.CreateDirectory(_config.RootDirectory);
    }

    public Task<ISessionHandle> CreateAsync(SessionHeader header, int inheritedEventCount = 0, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (_activeWriters.ContainsKey(header.SessionId)
            || _inProcessCreated.ContainsKey(header.SessionId)
            || ResolveExistingPath(header.SessionId) is not null)
        {
            throw new SessionAlreadyExistsException(header.SessionId);
        }

        var path = PathFor(header.SessionId, _config.Compression);
        var fileLock = AcquireProcessLock(header.SessionId);
        try
        {
            var handle = new JsonlSessionHandle(
                owner: this,
                filePath: path,
                header: header,
                inheritedEventCount: inheritedEventCount,
                access: SessionAccess.Write,
                compression: _config.Compression,
                compressionLevel: _config.CompressionLevel,
                materialized: false,
                initialEventCount: 0,
                truncateByteLength: 0,
                hasPendingTornTail: false,
                recoveredTailEvents: null,
                crossProcessLock: fileLock);

            if (!_activeWriters.TryAdd(header.SessionId, handle))
                throw new SessionAlreadyExistsException(header.SessionId);

            _inProcessCreated[header.SessionId] = new UnmaterializedEntry(header, inheritedEventCount, path, _config.Compression);
            return Task.FromResult<ISessionHandle>(handle);
        }
        catch
        {
            fileLock.Dispose();
            throw;
        }
    }

    public async Task<ISessionHandle> OpenAsync(string sessionId, SessionAccess access, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (access == SessionAccess.Write && _closingTasks.TryGetValue(sessionId, out var closingTask))
            await closingTask.WaitAsync(ct).ConfigureAwait(false);

        var existingPath = ResolveExistingPath(sessionId);
        var existsOnDisk = existingPath is not null;
        var existsInProcess = _inProcessCreated.TryGetValue(sessionId, out var created);

        if (!existsOnDisk && !existsInProcess)
            throw new SessionNotFoundException(sessionId);

        if (access == SessionAccess.Write)
        {
            if (_activeWriters.ContainsKey(sessionId))
                throw new SessionAlreadyOwnedException(sessionId);

            var fileLock = AcquireProcessLock(sessionId);
            try
            {
                if (existsOnDisk)
                {
                    var scan = JsonlFrameCodec.ScanFile(sessionId, existingPath!);
                    var handle = new JsonlSessionHandle(
                        owner: this,
                        filePath: existingPath!,
                        header: scan.Header.Header,
                        inheritedEventCount: scan.Header.InheritedEventCount,
                        access: SessionAccess.Write,
                        compression: scan.DetectedCompression, // Preserve file's existing framing on append.
                        compressionLevel: _config.CompressionLevel,
                        materialized: true,
                        initialEventCount: scan.Events.Count,
                        truncateByteLength: scan.TruncateByteLength,
                        hasPendingTornTail: scan.HasTornTail,
                        recoveredTailEvents: scan.RecoveredTailEvents,
                        crossProcessLock: fileLock);

                    if (!_activeWriters.TryAdd(sessionId, handle))
                        throw new SessionAlreadyOwnedException(sessionId);
                    return handle;
                }

                // Opening an unmaterialized in-process session after prior writer closed without materializing.
                var unmatHandle = new JsonlSessionHandle(
                    owner: this,
                    filePath: created!.Path,
                    header: created.Header,
                    inheritedEventCount: created.InheritedEventCount,
                    access: SessionAccess.Write,
                    compression: created.Compression,
                    compressionLevel: _config.CompressionLevel,
                    materialized: false,
                    initialEventCount: 0,
                    truncateByteLength: 0,
                    hasPendingTornTail: false,
                    recoveredTailEvents: null,
                    crossProcessLock: fileLock);

                if (!_activeWriters.TryAdd(sessionId, unmatHandle))
                    throw new SessionAlreadyOwnedException(sessionId);
                return unmatHandle;
            }
            catch
            {
                fileLock.Dispose();
                throw;
            }
        }

        // Read handle never takes ownership and decodes O(1) header only.
        if (existsOnDisk)
        {
            var hdr = JsonlFrameCodec.ReadHeaderOnly(sessionId, existingPath!);
            return new JsonlSessionHandle(
                owner: this,
                filePath: existingPath!,
                header: hdr.Header,
                inheritedEventCount: hdr.InheritedEventCount,
                access: SessionAccess.Read,
                compression: _config.Compression,
                compressionLevel: _config.CompressionLevel,
                materialized: true,
                initialEventCount: 0,
                truncateByteLength: 0,
                hasPendingTornTail: false,
                recoveredTailEvents: null,
                crossProcessLock: null);
        }

        return new JsonlSessionHandle(
            owner: this,
            filePath: created!.Path,
            header: created.Header,
            inheritedEventCount: created.InheritedEventCount,
            access: SessionAccess.Read,
            compression: created.Compression,
            compressionLevel: _config.CompressionLevel,
            materialized: false,
            initialEventCount: 0,
            truncateByteLength: 0,
            hasPendingTornTail: false,
            recoveredTailEvents: null,
            crossProcessLock: null);
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        var writers = _activeWriters.Values.ToArray();
        var flushedIds = new HashSet<string>(StringComparer.Ordinal);
        var errors = new List<Exception>();

        foreach (var writer in writers)
        {
            flushedIds.Add(writer.Id);
            try
            {
                await writer.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (SessionHandleClosedException)
            {
                // A handle closed concurrently counts as flushed because close drains durably.
            }
            catch (Exception ex)
            {
                errors.Add(new InvalidOperationException($"Flush failed for session '{writer.Id}': {ex.Message}", ex));
            }
        }

        foreach (var attached in _router.GetAttachedHandles())
        {
            if (!flushedIds.Add(attached.Id)) continue;
            try
            {
                await _router.DrainAsync(attached.Id, ct).ConfigureAwait(false);
                await attached.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (SessionHandleClosedException)
            {
                // Closed concurrently counts as flushed.
            }
            catch (Exception ex)
            {
                errors.Add(new InvalidOperationException($"Flush failed for session '{attached.Id}': {ex.Message}", ex));
            }
        }

        try
        {
            await _router.AwaitActiveDrainsAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            errors.Add(new InvalidOperationException($"Flush failed while awaiting active drains: {ex.Message}", ex));
        }

        if (errors.Count > 0)
            throw new AggregateException("One or more active sessions failed to flush.", errors);
    }

    public Task<SessionPersistenceSnapshot?> StatAsync(string sessionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var existingPath = ResolveExistingPath(sessionId);

        if (existingPath is not null)
        {
            var info = new FileInfo(existingPath);
            var hdr = JsonlFrameCodec.ReadHeaderOnly(sessionId, existingPath);
            var kind = existingPath.EndsWith(".zst", StringComparison.OrdinalIgnoreCase) ? "jsonl.zst" : "jsonl";
            var rev = ComputeRevision(sessionId, info.Length, info.LastWriteTimeUtc.Ticks);
            return Task.FromResult<SessionPersistenceSnapshot?>(
                new SessionPersistenceSnapshot(
                    sessionId,
                    hdr.Header,
                    hdr.InheritedEventCount,
                    info.Length,
                    rev,
                    new SessionLocation(kind, existingPath)));
        }

        if (_inProcessCreated.TryGetValue(sessionId, out var created))
        {
            var rev = ComputeRevision(sessionId, 0, 0);
            return Task.FromResult<SessionPersistenceSnapshot?>(
                new SessionPersistenceSnapshot(
                    sessionId,
                    created.Header,
                    created.InheritedEventCount,
                    0,
                    rev,
                    Location: null));
        }

        return Task.FromResult<SessionPersistenceSnapshot?>(null);
    }

    public async Task<IReadOnlyList<SessionPersistenceSnapshot>> ListAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var seen = new Dictionary<string, SessionPersistenceSnapshot>(StringComparer.Ordinal);

        if (Directory.Exists(_config.RootDirectory))
        {
            JsonlSessionDeletion.CleanupResidueDirectory(_config.RootDirectory);
            var files = Directory.EnumerateFiles(_config.RootDirectory, "*.jsonl.zst")
                .Concat(Directory.EnumerateFiles(_config.RootDirectory, "*.jsonl"));

            foreach (var file in files)
            {
                if (JsonlSessionDeletion.IsDeletionResidue(Path.GetFileName(file)))
                    continue;
                ct.ThrowIfCancellationRequested();
                var info = new FileInfo(file);
                var hdr = JsonlFrameCodec.ReadHeaderOnly(Path.GetFileNameWithoutExtension(file), file);
                var id = hdr.Header.SessionId;
                var kind = file.EndsWith(".zst", StringComparison.OrdinalIgnoreCase) ? "jsonl.zst" : "jsonl";
                var rev = ComputeRevision(id, info.Length, info.LastWriteTimeUtc.Ticks);
                seen.TryAdd(
                    id,
                    new SessionPersistenceSnapshot(
                        id,
                        hdr.Header,
                        hdr.InheritedEventCount,
                        info.Length,
                        rev,
                        new SessionLocation(kind, file)));
            }
        }

        foreach (var id in _inProcessCreated.Keys)
        {
            if (!seen.ContainsKey(id))
            {
                var snap = await StatAsync(id, ct).ConfigureAwait(false);
                if (snap is not null) seen[id] = snap;
            }
        }

        return seen.Values.ToList();
    }

    public async Task<bool> DeleteAsync(string sessionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("Session id cannot be empty or whitespace.", nameof(sessionId));

        if (_closingTasks.TryGetValue(sessionId, out var closingTask))
            await closingTask.WaitAsync(ct).ConfigureAwait(false);

        if (_activeWriters.ContainsKey(sessionId) || _router.TryGetHandle(sessionId, out _))
            throw new SessionAlreadyOwnedException(sessionId);

        var zstPath = PathFor(sessionId, JsonlCompressionMode.Zstd);
        var rawPath = PathFor(sessionId, JsonlCompressionMode.None);

        FileStream? fileLock = null;
        if (File.Exists(zstPath) || File.Exists(rawPath) || File.Exists(BasePathFor(sessionId) + ".lock"))
            fileLock = AcquireProcessLock(sessionId);

        var deleted = false;
        try
        {
            if (_activeWriters.ContainsKey(sessionId))
                throw new SessionAlreadyOwnedException(sessionId);

            if (_inProcessCreated.TryRemove(sessionId, out _))
                deleted = true;
            if (JsonlSessionDeletion.TryDeleteFileAtomically(zstPath))
                deleted = true;
            if (JsonlSessionDeletion.TryDeleteFileAtomically(rawPath))
                deleted = true;

            if (deleted)
                _revisionCounter.AddOrUpdate(sessionId, 1, (_, prev) => prev + 1);
        }
        finally
        {
            // Keep the lock inode in place to avoid POSIX unlink-then-recreate races across concurrent openers.
            fileLock?.Dispose();
        }

        return deleted;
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

    internal async Task OnSessionDisposedAsync(Dsh.Core.Session.Session session)
    {
        if (_activeWriters.TryGetValue(session.Id, out var handle))
            await handle.CloseAsync().ConfigureAwait(false);
        else
            await _router.DetachAndDrainAsync(session.Id).ConfigureAwait(false);
    }

    internal Task DrainRouterForSessionAsync(string sessionId, CancellationToken ct) =>
        _router.DrainAsync(sessionId, ct);

    internal Task DetachAndDrainRouterAsync(string sessionId) =>
        _router.DetachAndDrainAsync(sessionId);

    internal void NotifyMutated(string sessionId, long sizeBytes)
    {
        _inProcessCreated.TryRemove(sessionId, out _);
        _revisionCounter.AddOrUpdate(sessionId, 1, (_, prev) => prev + 1);
    }

    internal void ReleaseHandle(JsonlSessionHandle handle)
    {
        if (handle.Access == SessionAccess.Write)
            _activeWriters.TryRemove(new KeyValuePair<string, JsonlSessionHandle>(handle.Id, handle));
    }

    public async ValueTask DisposeAsync()
    {
        await AwaitClosingTasksAsync().ConfigureAwait(false);
        foreach (var writer in _activeWriters.Values.ToArray())
            await writer.CloseAsync().ConfigureAwait(false);
        foreach (var attached in _router.GetAttachedHandles())
        {
            await _router.DetachAndDrainAsync(attached.Id).ConfigureAwait(false);
            await attached.CloseAsync().ConfigureAwait(false);
        }
        await _router.DisposeAsync().ConfigureAwait(false);
        await AwaitClosingTasksAsync().ConfigureAwait(false);
    }

    private async Task AwaitClosingTasksAsync()
    {
        var closing = _closingTasks.Values.ToArray();
        if (closing.Length > 0)
            await Task.WhenAll(closing).ConfigureAwait(false);
    }

    private FileStream AcquireProcessLock(string sessionId)
    {
        var lockPath = BasePathFor(sessionId) + ".lock";
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new SessionAlreadyOwnedException(sessionId);
        }
    }

    private string? ResolveExistingPath(string sessionId)
    {
        var zstPath = PathFor(sessionId, JsonlCompressionMode.Zstd);
        if (File.Exists(zstPath)) return zstPath;

        var rawPath = PathFor(sessionId, JsonlCompressionMode.None);
        if (File.Exists(rawPath)) return rawPath;

        return null;
    }

    private string PathFor(string sessionId, JsonlCompressionMode mode) =>
        BasePathFor(sessionId) + (mode == JsonlCompressionMode.Zstd ? ".jsonl.zst" : ".jsonl");

    private string BasePathFor(string sessionId)
    {
        // Collision-free filename safe across Windows/macOS/Linux.
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)))[..16];
        var safePrefix = new string(sessionId.Take(32).Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        return Path.Combine(_config.RootDirectory, $"{safePrefix}-{hash}");
    }

    private string ComputeRevision(string sessionId, long sizeBytes, long mtimeTicks)
    {
        var gen = _revisionCounter.GetValueOrDefault(sessionId, 0);
        return $"{gen}:{sizeBytes}:{mtimeTicks}";
    }
}
