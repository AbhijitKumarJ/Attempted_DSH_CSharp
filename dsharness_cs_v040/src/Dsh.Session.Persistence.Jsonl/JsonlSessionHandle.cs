using Dsh.Core.Session;
using Microsoft.Win32.SafeHandles;

namespace Dsh.Session.Persistence.Jsonl;

public sealed record JsonlHeaderLine(
    string Kind,
    SessionHeader Header,
    int InheritedEventCount);

internal sealed class JsonlSessionHandle : ISessionHandle
{
    private readonly JsonlSessionPersistence _owner;
    private readonly string _filePath;
    private readonly JsonlCompressionMode _compression;
    private readonly int _compressionLevel;
    private readonly FileStream? _crossProcessLock;
    private readonly SemaphoreSlim _ioGate = new(1, 1);

    private SafeFileHandle? _writeFileHandle;
    private bool _materialized;
    private bool _closed;
    private bool _hasPendingTornTail;
    private long _writeByteOffset;
    private List<SessionEvent> _pendingRecoveredTail;
    private int _nextSeq;
    private int _maxObservedCount;

    public string Id => Header.SessionId;
    public SessionHeader Header { get; }
    public int InheritedEventCount { get; }
    public SessionAccess Access { get; }

    internal JsonlSessionHandle(
        JsonlSessionPersistence owner,
        string filePath,
        SessionHeader header,
        int inheritedEventCount,
        SessionAccess access,
        JsonlCompressionMode compression,
        int compressionLevel,
        bool materialized,
        int initialEventCount,
        long truncateByteLength,
        bool hasPendingTornTail,
        List<SessionEvent>? recoveredTailEvents,
        FileStream? crossProcessLock)
    {
        _owner = owner;
        _filePath = filePath;
        Header = header;
        InheritedEventCount = inheritedEventCount;
        Access = access;
        _compression = compression;
        _compressionLevel = compressionLevel;
        _materialized = materialized;
        _nextSeq = initialEventCount;
        _maxObservedCount = initialEventCount;
        _writeByteOffset = truncateByteLength;
        _hasPendingTornTail = hasPendingTornTail;
        _pendingRecoveredTail = recoveredTailEvents ?? [];
        _crossProcessLock = crossProcessLock;
    }

    public async Task<SessionReadResult> ReadAsync(int offset = 0, int? length = null, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0) throw new ArgumentOutOfRangeException(nameof(length));

        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfClosed();
            if (!File.Exists(_filePath))
            {
                if (_materialized || _maxObservedCount > 0)
                {
                    throw new SessionPersistenceCorruptionException(
                        Id,
                        $"Log disappeared after materialization (maxObservedCount={_maxObservedCount}).");
                }
                return new SessionReadResult([], HasTornTail: false, ValidByteLength: 0);
            }

            _materialized = true;
            var scan = JsonlFrameCodec.ScanFile(Id, _filePath);

            // Monotonicity invariant: a handle never observes an older state than a prior read.
            if (scan.Events.Count < _maxObservedCount)
            {
                throw new SessionPersistenceCorruptionException(
                    Id,
                    $"Log shrank from {_maxObservedCount} to {scan.Events.Count} events during handle lifetime.");
            }

            _maxObservedCount = scan.Events.Count;

            if (offset >= scan.Events.Count)
                return new SessionReadResult([], scan.HasTornTail, scan.TruncateByteLength);

            var take = length is null
                ? scan.Events.Count - offset
                : Math.Min(length.Value, scan.Events.Count - offset);

            var slice = scan.Events.GetRange(offset, take);
            return new SessionReadResult(slice, scan.HasTornTail, scan.TruncateByteLength);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task AppendAsync(IReadOnlyList<SessionEvent> events, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfClosed();
            EnsureWritable();
            if (events.Count == 0) return;

            for (var i = 0; i < events.Count; i++)
            {
                var expected = _nextSeq + i;
                if (events[i].Seq != expected)
                {
                    throw new InvalidOperationException(
                        $"Session '{Id}' append seq mismatch: expected {expected}, got {events[i].Seq}.");
                }
            }

            EnsureMaterializedAndRepaired();

            var frameBytes = JsonlFrameCodec.EncodeEventsFrame(events, _compression, _compressionLevel);
            RandomAccess.Write(_writeFileHandle!, frameBytes, _writeByteOffset);
            _writeByteOffset += frameBytes.Length;
            _nextSeq += events.Count;
            _maxObservedCount = Math.Max(_maxObservedCount, _nextSeq);

            // Per-batch fsync durability on the physical append path.
            RandomAccess.FlushToDisk(_writeFileHandle!);
            _owner.NotifyMutated(Id, _writeByteOffset);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        // First drain any write-behind router buffer attached to this write handle.
        if (Access == SessionAccess.Write)
            await _owner.DrainRouterForSessionAsync(Id, ct).ConfigureAwait(false);

        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfClosed();
            EnsureWritable();

            // Even an empty created session becomes durably materialized on flush.
            EnsureMaterializedAndRepaired();
            RandomAccess.FlushToDisk(_writeFileHandle!);
            _owner.NotifyMutated(Id, _writeByteOffset);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async ValueTask CloseAsync()
    {
        // Idempotent and deliberately uncancellable: drains pending routed writes before releasing ownership.
        if (Access == SessionAccess.Write && !_closed)
        {
            try
            {
                await _owner.DetachAndDrainRouterAsync(Id).ConfigureAwait(false);
            }
            catch
            {
                // Release ownership cleanly even if the final drain fails.
            }
        }

        await _ioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_closed) return;
            _closed = true;

            if (_writeFileHandle is not null)
            {
                try { RandomAccess.FlushToDisk(_writeFileHandle); } catch { /* best effort on teardown */ }
                _writeFileHandle.Dispose();
                _writeFileHandle = null;
            }

            _crossProcessLock?.Dispose();
            _owner.ReleaseHandle(this);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public ValueTask DisposeAsync() => CloseAsync();

    private void EnsureMaterializedAndRepaired()
    {
        if (!_materialized)
        {
            // Crash-safe atomic materialization: write header frame to temp file, flush, then move into place.
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            var tempPath = $"{_filePath}.tmp.{Guid.NewGuid():N}";
            var headerBytes = JsonlFrameCodec.EncodeHeaderFrame(
                new JsonlHeaderLine("header", Header, InheritedEventCount),
                _compression,
                _compressionLevel);

            try
            {
                using (var tmpHandle = File.OpenHandle(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    RandomAccess.Write(tmpHandle, headerBytes, 0);
                    RandomAccess.FlushToDisk(tmpHandle);
                }

                File.Move(tempPath, _filePath, overwrite: false);
            }
            catch
            {
                try { File.Delete(tempPath); } catch { /* best effort */ }
                throw;
            }

            _writeByteOffset = headerBytes.Length;
            _materialized = true;
            _hasPendingTornTail = false;
            _pendingRecoveredTail.Clear();
        }

        _writeFileHandle ??= File.OpenHandle(
            _filePath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.ReadWrite);

        if (_hasPendingTornTail)
        {
            // Step 1: Truncate the torn physical tail back to the last intact frame/line boundary.
            RandomAccess.SetLength(_writeFileHandle, _writeByteOffset);

            // Step 2: Durably rewrite any complete records recovered from a torn Zstd frame
            // as a fresh, checksummed frame before the first new append lands.
            if (_pendingRecoveredTail.Count > 0)
            {
                var recoveredFrame = JsonlFrameCodec.EncodeEventsFrame(
                    _pendingRecoveredTail,
                    _compression,
                    _compressionLevel);

                RandomAccess.Write(_writeFileHandle, recoveredFrame, _writeByteOffset);
                _writeByteOffset += recoveredFrame.Length;
                _pendingRecoveredTail.Clear();
            }

            RandomAccess.FlushToDisk(_writeFileHandle);
            _hasPendingTornTail = false;
        }
    }

    private void EnsureWritable()
    {
        if (Access != SessionAccess.Write)
            throw new SessionReadOnlyException(Id);
    }

    private void ThrowIfClosed()
    {
        if (_closed)
            throw new SessionHandleClosedException(Id);
    }
}
