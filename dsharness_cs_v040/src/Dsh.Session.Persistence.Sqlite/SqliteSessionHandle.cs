using Dsh.Core.Session;
using Dsh.Session.Persistence;

namespace Dsh.Session.Persistence.Sqlite;

public sealed class SqliteSessionHandle : ISessionHandle
{
    private readonly SqliteSessionPersistence _owner;
    private readonly string? _leaseToken;
    private int _closed;

    internal SqliteSessionHandle(
        SqliteSessionPersistence owner,
        SessionHeader header,
        int inheritedEventCount,
        SessionAccess access,
        string? leaseToken)
    {
        _owner = owner;
        Header = header;
        InheritedEventCount = inheritedEventCount;
        Access = access;
        _leaseToken = leaseToken;
    }

    public string Id => Header.SessionId;
    public SessionHeader Header { get; }
    public int InheritedEventCount { get; }
    public SessionAccess Access { get; }

    public Task<SessionReadResult> ReadAsync(int offset = 0, int? length = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        return _owner.ReadEventsAsync(Id, offset, length, ct);
    }

    public Task AppendAsync(IReadOnlyList<SessionEvent> events, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        if (Access != SessionAccess.Write)
            throw new SessionReadOnlyException(Id);

        return _owner.AppendEventsAsync(Id, _leaseToken!, events, ct);
    }

    public Task FlushAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        if (Access != SessionAccess.Write)
            throw new SessionReadOnlyException(Id);
        return _owner.DrainRouterForSessionAsync(Id, ct);
    }

    public async ValueTask CloseAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;

        try
        {
            if (Access == SessionAccess.Write)
                await _owner.DetachAndDrainRouterAsync(Id).ConfigureAwait(false);
        }
        finally
        {
            _owner.ReleaseHandle(this, _leaseToken);
        }
    }

    public ValueTask DisposeAsync() => CloseAsync();

    private void EnsureOpen()
    {
        if (Volatile.Read(ref _closed) != 0)
            throw new SessionHandleClosedException(Id);
    }
}
