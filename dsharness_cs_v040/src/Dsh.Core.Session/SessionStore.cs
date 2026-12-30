using Cordis.Net;
using Dsh.Core.Scope;

namespace Dsh.Core.Session;

public static class SessionKeys
{
    public static readonly ServiceKey<SessionStore> Sessions = new("sessions");

    public static readonly EventKey<Session> Created = new("session/created");
    public static readonly EventKey<Session> Disposed = new("session/disposed");
    public static readonly EventKey<(Session Session, SessionEvent Event)> Event = new("session/event");
    public static readonly EventKey<Session> Flush = new("session/flush");
}

public sealed record CreateSessionOptions(
    string Cwd = "/",
    IReadOnlyList<SessionEvent>? Seed = null,
    int InheritedEventCount = 0,
    bool IsSeeded = false,
    string? Origin = null,
    string? ParentSession = null,
    int DelegationDepth = 0,
    int? HeaderInheritedEventCount = null,
    string? AgentPreset = null);

public sealed class SessionStorePlugin : IPlugin
{
    public string Name => "@dsh/session";
    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var store = new SessionStore(ctx);
        ctx.Provide(SessionKeys.Sessions, store);
        return ValueTask.CompletedTask;
    }
}

public sealed class SessionStore(HarnessContext defContext) : HarnessService(defContext)
{
    internal sealed class SessionEntry(Session session, HarnessContext ownerCtx, ScopeTarget<Session> carrier)
    {
        private volatile bool _isAnnouncing;
        private volatile bool _isDisposed;

        public Session Session { get; } = session;
        public HarnessContext OwnerContext { get; } = ownerCtx;
        public ScopeTarget<Session> Carrier { get; } = carrier;
        public bool IsAnnouncing { get => _isAnnouncing; set => _isAnnouncing = value; }
        public bool IsDisposed { get => _isDisposed; set => _isDisposed = value; }

        public void PublishEvent(Session s, SessionEvent ev)
        {
            OwnerContext.Root.Events.Emit(SessionKeys.Event, (s, ev), Carrier);
        }
    }

    private readonly Lock _gate = new();
    private readonly List<string> _order = [];
    private readonly Dictionary<string, SessionEntry> _entries = new(StringComparer.Ordinal);
    private readonly List<ISessionMessageProjection> _projections = [];

    public Session Create(string sessionId, CreateSessionOptions? options = null)
    {
        options ??= new CreateSessionOptions();
        List<ISessionMessageProjection> projSnapshot;
        lock (_gate) { projSnapshot = [.. _projections]; }

        var session = Session.CreateDetached(
            sessionId,
            options.Cwd,
            options.Seed,
            options.InheritedEventCount,
            options.IsSeeded,
            projSnapshot,
            options.Origin,
            options.ParentSession,
            options.DelegationDepth,
            options.HeaderInheritedEventCount,
            options.AgentPreset);

        return Enter(session);
    }

    public Session Enter(Session session)
    {
        var ownerCtx = UseContext;
        var carrier = ScopeRuntime.TargetFromContext<Session>(ownerCtx);
        var entry = new SessionEntry(session, ownerCtx, carrier) { IsAnnouncing = true };

        lock (_gate)
        {
            if (_entries.ContainsKey(session.Id))
                throw new InvalidOperationException($"Session '{session.Id}' is already live in SessionStore.");
            _entries[session.Id] = entry;
            _order.Add(session.Id);
            session.StoreEntry = entry;
        }

        // Announce session/created synchronously; a throw vetoes creation and rolls back with paired session/disposed.
        Exception? vetoError = null;
        DefContext.Root.Events.Emit(SessionKeys.Created, session, carrier, ex => vetoError ??= ex);

        if (vetoError is not null)
        {
            DisposeSession(session.Id);
            throw vetoError;
        }

        entry.IsAnnouncing = false;

        // Bind automatic disposal when the calling plugin/scope fiber unloads.
        ownerCtx.Effect(() => _ = DisposeSession(session.Id), $"session:{session.Id}");
        return session;
    }

    public Session? Get(string sessionId)
    {
        lock (_gate) { return _entries.TryGetValue(sessionId, out var e) ? e.Session : null; }
    }

    public IReadOnlyList<Session> List()
    {
        lock (_gate) { return _order.Select(id => _entries[id].Session).ToList(); }
    }

    public bool DisposeSession(string sessionId)
    {
        SessionEntry? removed;
        lock (_gate)
        {
            if (!_entries.Remove(sessionId, out removed))
                return false;
            _order.Remove(sessionId);
            removed.IsAnnouncing = false;
            removed.IsDisposed = true;
        }

        DefContext.Root.Events.Emit(SessionKeys.Disposed, removed.Session, removed.Carrier);
        return true;
    }

    public Session Fork(string sourceSessionId, int? boundarySeq = null, string? childSessionId = null)
    {
        var source = Get(sourceSessionId)
            ?? throw new KeyNotFoundException($"Cannot fork unknown live session '{sourceSessionId}'.");

        var events = source.SnapshotEvents();
        if (events.Count == 0)
            throw new InvalidOperationException($"Cannot fork empty session '{sourceSessionId}'.");

        var boundary = boundarySeq ?? (events.Count - 1);
        var forkSeed = SessionRepair.BuildForkSeed(events, boundary);
        var newId = childSessionId ?? $"{sourceSessionId}-fork-{Guid.NewGuid():N}";

        return Create(newId, new CreateSessionOptions(
            Cwd: source.Header.Cwd,
            Seed: forkSeed,
            InheritedEventCount: boundary + 1,
            IsSeeded: true));
    }

    public async Task FlushAsync(Session session)
    {
        SessionEntry entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(session.Id, out entry!))
                throw new InvalidOperationException($"Cannot flush non-live session '{session.Id}'.");
        }

        await DefContext.Root.Events.ParallelAsync(SessionKeys.Flush, session, entry.Carrier).ConfigureAwait(false);
    }

    public EffectHandle RegisterMessageProjection(ISessionMessageProjection projection)
    {
        List<Session> live;
        lock (_gate)
        {
            _projections.Add(projection);
            live = _order.Select(id => _entries[id].Session).ToList();
        }

        foreach (var s in live)
            s.RegisterProjection(projection);

        return UseContext.Effect(() =>
        {
            lock (_gate) { _projections.Remove(projection); }
        }, $"session-projection:{projection.EventType}");
    }
}
