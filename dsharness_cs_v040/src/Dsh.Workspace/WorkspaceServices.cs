using System.Text;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Session.Persistence;

namespace Dsh.Workspace;

public static class WorkspaceKeys
{
    public static readonly ServiceKey<WorkspaceRegistry> Workspaces = new("workspaceRegistry");
    public static readonly ServiceKey<SessionTitleService> Titles = new("sessionTitle");
    public static readonly ServiceKey<SessionQueryService> Query = new("sessionQuery");
}

/// <summary>
/// Vendor-neutral local workspace registry storing workspace paths, optional extra directories,
/// and session membership/archive state.
/// </summary>
public sealed class WorkspaceRegistry
{
    private readonly Lock _gate = new();
    private readonly List<WorkspaceRecord> _ordered = [];
    private readonly Dictionary<string, int> _indexById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sessionToWorkspace = new(StringComparer.Ordinal);
    private readonly HashSet<string> _archivedSessions = new(StringComparer.Ordinal);

    public WorkspaceRecord Register(
        string workspaceId,
        string title,
        string path,
        IReadOnlyList<string>? additionalDirectories = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var dirs = additionalDirectories?.Where(static d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.Ordinal).ToArray() ?? [];

        lock (_gate)
        {
            if (_indexById.TryGetValue(workspaceId, out var existingIdx))
            {
                var updated = _ordered[existingIdx] with
                {
                    Title = title,
                    Path = path,
                    AdditionalDirectories = dirs,
                    UpdatedAtMs = now
                };
                _ordered[existingIdx] = updated;
                return updated;
            }

            var created = new WorkspaceRecord(workspaceId, title, path, dirs, now, now);
            _indexById[workspaceId] = _ordered.Count;
            _ordered.Add(created);
            return created;
        }
    }

    public WorkspaceRecord? Get(string workspaceId)
    {
        lock (_gate)
            return _indexById.TryGetValue(workspaceId, out var idx) ? _ordered[idx] : null;
    }

    public IReadOnlyList<WorkspaceRecord> List(bool includeArchived = true)
    {
        lock (_gate)
        {
            return includeArchived
                ? _ordered.ToArray()
                : _ordered.Where(static w => !w.Archived).ToArray();
        }
    }

    public bool Archive(string workspaceId, bool archived = true)
    {
        lock (_gate)
        {
            if (!_indexById.TryGetValue(workspaceId, out var idx))
                return false;
            _ordered[idx] = _ordered[idx] with
            {
                Archived = archived,
                UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            return true;
        }
    }

    public void AssignSession(string sessionId, string workspaceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        lock (_gate)
            _sessionToWorkspace[sessionId] = workspaceId;
    }

    public string? WorkspaceOfSession(string sessionId)
    {
        lock (_gate)
            return _sessionToWorkspace.TryGetValue(sessionId, out var ws) ? ws : null;
    }

    public void ArchiveSession(string sessionId, bool archived = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_gate)
        {
            if (archived)
                _archivedSessions.Add(sessionId);
            else
                _archivedSessions.Remove(sessionId);
        }
    }

    public bool IsSessionArchived(string sessionId)
    {
        lock (_gate)
            return _archivedSessions.Contains(sessionId);
    }
}

/// <summary>
/// Deterministic local session title store with zero outbound LLM or network calls by default.
/// </summary>
public sealed class SessionTitleService
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _titles = new(StringComparer.Ordinal);

    public void SetTitle(string sessionId, string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (!string.IsNullOrWhiteSpace(title))
            _titles[sessionId] = title.Trim();
    }

    public string? GetTitle(string sessionId) =>
        _titles.TryGetValue(sessionId, out var title) ? title : null;

    public static string DeriveFallbackTitle(string promptText, int maxBytes = 40)
    {
        if (string.IsNullOrWhiteSpace(promptText) || maxBytes <= 0)
            return string.Empty;

        var singleLine = string.Join(' ', promptText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (Encoding.UTF8.GetByteCount(singleLine) <= maxBytes)
            return singleLine;

        var sb = new StringBuilder();
        var bytes = 0;
        foreach (var rune in singleLine.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (bytes + runeBytes > maxBytes)
                break;
            sb.Append(rune);
            bytes += runeBytes;
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Read-only paginated workspace and session metadata query service over <see cref="ISessionPersistence"/>.
/// </summary>
public sealed class SessionQueryService(
    ISessionPersistence persistence,
    WorkspaceRegistry workspaces,
    SessionTitleService titles)
{
    public const int DefaultPageLimit = 20;
    public const int MaxPageLimit = 100;

    private readonly ISessionPersistence _persistence = persistence ?? throw new ArgumentNullException(nameof(persistence));
    private readonly WorkspaceRegistry _workspaces = workspaces ?? throw new ArgumentNullException(nameof(workspaces));
    private readonly SessionTitleService _titles = titles ?? throw new ArgumentNullException(nameof(titles));

    public IReadOnlyList<WorkspaceListItem> ListWorkspaces(int limit = DefaultPageLimit, int offset = 0)
    {
        ValidatePagination(limit, offset);
        return _workspaces.List()
            .Skip(offset)
            .Take(limit)
            .Select(static w => new WorkspaceListItem(
                w.WorkspaceId,
                w.Title,
                w.Path,
                DateTimeOffset.FromUnixTimeMilliseconds(w.CreatedAtMs).ToString("O"),
                DateTimeOffset.FromUnixTimeMilliseconds(w.UpdatedAtMs).ToString("O")))
            .ToArray();
    }

    public async Task<IReadOnlyList<SessionListItem>> ListSessionsAsync(SessionListQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ValidatePagination(query.Limit, query.Offset);

        var snapshots = await _persistence.ListAsync(ct).ConfigureAwait(false);
        var nowIso = DateTimeOffset.UtcNow.ToString("O");

        return snapshots
            .Where(s => !string.Equals(s.Header.Origin, "subagent", StringComparison.Ordinal))
            .Where(s => _workspaces.IsSessionArchived(s.SessionId) == query.Archived)
            .Where(s => query.WorkspaceId is null
                || string.Equals(_workspaces.WorkspaceOfSession(s.SessionId), query.WorkspaceId, StringComparison.Ordinal))
            .OrderBy(s => s.SessionId, StringComparer.Ordinal)
            .Skip(query.Offset)
            .Take(query.Limit)
            .Select(s => new SessionListItem(s.SessionId, _titles.GetTitle(s.SessionId), nowIso, nowIso))
            .ToArray();
    }

    public static void ValidatePagination(int limit, int offset)
    {
        if (limit < 1 || limit > MaxPageLimit)
            throw new ArgumentOutOfRangeException(nameof(limit), $"limit must be between 1 and {MaxPageLimit}.");
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset), "offset cannot be negative.");
    }
}
