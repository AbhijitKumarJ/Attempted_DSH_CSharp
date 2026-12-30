using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Session.Persistence
{
    public enum SessionAccess { Read, Write }

    public sealed record SessionLocation(string Kind, string Path);

    public sealed record SessionPersistenceSnapshot(
        string SessionId,
        SessionHeader Header,
        int InheritedEventCount,
        long SizeBytes,
        string Revision,
        SessionLocation? Location = null);

    public sealed record SessionReadResult(
        IReadOnlyList<SessionEvent> Events,
        bool HasTornTail,
        long ValidByteLength);

    // Distinct failure taxonomy: unsupported format is NOT corruption.
    public class SessionPersistenceException(string code, string message, Exception? inner = null)
        : HarnessException(message, code, inner);

    public sealed class SessionAlreadyExistsException(string id)
        : SessionPersistenceException("SESSION_ALREADY_EXISTS", $"Stored session '{id}' already exists.");

    public sealed class SessionNotFoundException(string id)
        : SessionPersistenceException("SESSION_NOT_FOUND", $"Stored session '{id}' was not found.");

    public sealed class SessionAlreadyOwnedException(string id)
        : SessionPersistenceException("SESSION_ALREADY_OWNED", $"Write ownership for session '{id}' is already held.");

    public sealed class SessionReadOnlyException(string id)
        : SessionPersistenceException("SESSION_READ_ONLY", $"Handle for session '{id}' is read-only.");

    public sealed class SessionHandleClosedException(string id)
        : SessionPersistenceException("SESSION_HANDLE_CLOSED", $"Handle for session '{id}' is already closed.");

    public sealed class SessionOwnershipLostException(string id)
        : SessionPersistenceException("SESSION_OWNERSHIP_LOST", $"Write ownership for session '{id}' was lost.");

    public sealed class SessionFormatUnsupportedException(string id, int version, string path)
        : SessionPersistenceException(
            "SESSION_FORMAT_UNSUPPORTED",
            $"Session '{id}' uses unsupported format version {version} ({path}).");

    public sealed class SessionPersistenceCorruptionException(string id, string detail, Exception? inner = null)
        : SessionPersistenceException("SESSION_CORRUPTION", $"Session '{id}' log is corrupt: {detail}", inner);

    /// <summary>
    /// Single-owner channel onto one stored session. CloseAsync is idempotent and uncancellable.
    /// </summary>
    public interface ISessionHandle : IAsyncDisposable
    {
        string Id { get; }
        SessionHeader Header { get; }
        int InheritedEventCount { get; }
        SessionAccess Access { get; }

        Task<SessionReadResult> ReadAsync(int offset = 0, int? length = null, CancellationToken ct = default);
        Task AppendAsync(IReadOnlyList<SessionEvent> events, CancellationToken ct = default);
        Task FlushAsync(CancellationToken ct = default);
        ValueTask CloseAsync();
    }

    public interface ISessionPersistence
    {
        Task<ISessionHandle> CreateAsync(SessionHeader header, int inheritedEventCount = 0, CancellationToken ct = default);
        Task<ISessionHandle> OpenAsync(string sessionId, SessionAccess access, CancellationToken ct = default);
        Task FlushAsync(CancellationToken ct = default);
        Task<SessionPersistenceSnapshot?> StatAsync(string sessionId, CancellationToken ct = default);
        Task<IReadOnlyList<SessionPersistenceSnapshot>> ListAsync(CancellationToken ct = default);

        /// <summary>
        /// Attaches a live write handle to the session/event write-behind router so post-commit appends
        /// drain asynchronously and session/flush drains durably to disk.
        /// </summary>
        void AttachLiveWriter(ISessionHandle writeHandle);
    }

    public interface ISessionDeletablePersistence
    {
        Task<bool> DeleteAsync(string sessionId, CancellationToken ct = default);
    }

    public static class PersistenceKeys
    {
        public static readonly ServiceKey<ISessionPersistence> SessionPersistence = new("sessionPersistence");
    }
}

namespace Dsh.Session.Persistence.Jsonl
{
    public enum JsonlCompressionMode
    {
        Zstd,
        None
    }
}
