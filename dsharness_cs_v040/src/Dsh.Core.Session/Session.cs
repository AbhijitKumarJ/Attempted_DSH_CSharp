using System.Text.Json;
using Dsh.Llm.Core;

namespace Dsh.Core.Session;

public sealed class Session
{
    private readonly Lock _gate = new();
    private readonly Lock _publishGate = new();
    private readonly List<SessionEvent> _log = [];
    private readonly SurfaceManager _surface;

    // Incremental cache for DeriveMessages()
    private int _cachedContentGen = -1;
    private int _cachedNodeCount;
    private List<Message> _cachedMessages = [];
    private SessionStore.SessionEntry? _storeEntry;
    private SessionEvent? _currentBatchPublication;

    internal SessionStore.SessionEntry? StoreEntry
    {
        get => Volatile.Read(ref _storeEntry);
        set => Volatile.Write(ref _storeEntry, value);
    }

    public SessionHeader Header { get; }
    public string Id => Header.SessionId;
    public int Seq { get { lock (_gate) return _log.Count; } }
    public int InheritedEventCount { get; }
    public ISessionSurface Surface => _surface;
    public SessionEvent? CurrentBatchPublication
    {
        get => Volatile.Read(ref _currentBatchPublication);
        private set => Volatile.Write(ref _currentBatchPublication, value);
    }

    private Session(
        SessionHeader header,
        IReadOnlyList<SessionEvent>? seed,
        int inheritedEventCount,
        IEnumerable<ISessionMessageProjection>? projections)
    {
        Header = header;
        InheritedEventCount = inheritedEventCount;
        _surface = new SurfaceManager(_log, projections, _gate);

        if (seed is { Count: > 0 })
        {
            for (var i = 0; i < seed.Count; i++)
            {
                var ev = seed[i];
                if (ev.Seq != i)
                    throw new InvalidOperationException($"Seed events must be contiguous from seq 0 (expected {i}, got {ev.Seq}).");
                var plan = _surface.ValidateNext(ev, _log);
                _log.Add(ev);
                _surface.CommitSingle(ev, plan);
            }

            // Ensure a non-empty restored seed terminates with an end-seed boundary marker.
            var last = _log[^1];
            if (last.Type != SessionEventTypes.EndSeed)
            {
                var marker = new SessionEvent(
                    Seq: _log.Count,
                    Time: last.Time,
                    Type: SessionEventTypes.EndSeed,
                    Data: LosslessJson.Snapshot(new EndSeedData(Inherited: header.IsSeeded && inheritedEventCount == _log.Count ? true : null), "seed:end-seed"));
                var plan = _surface.ValidateNext(marker, _log);
                _log.Add(marker);
                _surface.CommitSingle(marker, plan);
            }
        }
    }

    public static Session CreateDetached(
        string sessionId,
        string cwd = "/",
        IReadOnlyList<SessionEvent>? seed = null,
        int inheritedEventCount = 0,
        bool isSeeded = false,
        IEnumerable<ISessionMessageProjection>? projections = null,
        string? origin = null,
        string? parentSession = null,
        int delegationDepth = 0,
        int? headerInheritedEventCount = null,
        string? agentPreset = null) =>
        new(new SessionHeader(
            sessionId,
            cwd,
            IsSeeded: isSeeded,
            Origin: origin,
            ParentSession: parentSession,
            DelegationDepth: delegationDepth,
            InheritedEventCount: headerInheritedEventCount,
            AgentPreset: agentPreset),
            seed,
            inheritedEventCount,
            projections);

    public bool IsOwnSeq(int seq) { lock (_gate) return seq >= InheritedEventCount && seq < _log.Count; }

    public SessionEvent? EventAt(int seq)
    {
        lock (_gate) return (uint)seq < (uint)_log.Count ? _log[seq] : null;
    }

    public IReadOnlyList<SessionEvent> SnapshotEvents(int fromSeq = 0, int? toSeqExclusive = null)
    {
        lock (_gate)
        {
            var end = Math.Min(toSeqExclusive ?? _log.Count, _log.Count);
            var start = Math.Clamp(fromSeq, 0, end);
            return _log.GetRange(start, end - start);
        }
    }

    public SessionEvent Append(string type, object data, SurfaceIntent? intent = null)
    {
        lock (_gate) { AssertWritable(); }
        var clonedData = LosslessJson.Snapshot(data, $"session event \"{type}\"");
        var sourceSeqs = intent?.SourceEventSeqs is null ? null : (int[])[.. intent.SourceEventSeqs];

        SessionEvent ev;
        SessionStore.SessionEntry? entry;
        lock (_publishGate)
        {
            lock (_gate)
            {
                AssertWritable();
                ev = new SessionEvent(
                    Seq: _log.Count,
                    Time: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Type: type,
                    Data: clonedData,
                    SurfaceOp: intent?.SurfaceOp,
                    SourceEventSeqs: sourceSeqs);

                var plan = _surface.ValidateNext(ev, _log);
                _log.Add(ev);
                _surface.CommitSingle(ev, plan);
                entry = StoreEntry;
            }

            entry?.PublishEvent(this, ev);
        }
        return ev;
    }

    public IReadOnlyList<SessionEvent> AppendBatch(IReadOnlyList<SessionEventInput> inputs)
    {
        lock (_gate) { AssertWritable(); }
        if (inputs.Count == 0) return [];

        var prepared = new (string Type, JsonElement Data, SurfaceOp? SurfaceOp, int[]? SourceEventSeqs)[inputs.Count];
        for (var i = 0; i < inputs.Count; i++)
        {
            var item = inputs[i];
            var cloned = LosslessJson.Snapshot(item.Data, $"session batch[{i}] (\"{item.Type}\")");
            var sourceSeqs = item.Intent?.SourceEventSeqs is null ? null : (int[])[.. item.Intent.SourceEventSeqs];
            prepared[i] = (item.Type, cloned, item.Intent?.SurfaceOp, sourceSeqs);
        }

        List<SessionEvent> built;
        SessionStore.SessionEntry? entry;
        lock (_publishGate)
        {
            lock (_gate)
            {
                AssertWritable();
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var startSeq = _log.Count;
                built = new List<SessionEvent>(prepared.Length);

                for (var i = 0; i < prepared.Length; i++)
                {
                    var p = prepared[i];
                    built.Add(new SessionEvent(
                        Seq: startSeq + i,
                        Time: now,
                        Type: p.Type,
                        Data: p.Data,
                        SurfaceOp: p.SurfaceOp,
                        SourceEventSeqs: p.SourceEventSeqs));
                }

                // Validate the entire batch against the surface BEFORE mutating the log.
                var commitSurface = _surface.PrepareBatch(built, _log);
                _log.AddRange(built);
                commitSurface();
                entry = StoreEntry;
            }

            if (entry is not null)
            {
                try
                {
                    foreach (var ev in built)
                    {
                        CurrentBatchPublication = ev;
                        entry.PublishEvent(this, ev);
                    }
                }
                finally
                {
                    CurrentBatchPublication = null;
                }
            }
        }

        return built;
    }

    /// <summary>
    /// Incrementally projects active surface nodes into an immutable Message list for the LLM.
    /// </summary>
    public IReadOnlyList<Message> DeriveMessages()
    {
        lock (_gate)
        {
            if (_cachedContentGen != _surface.ContentGenerationUnsafe)
            {
                _cachedMessages = [];
                _cachedNodeCount = 0;
                _cachedContentGen = _surface.ContentGenerationUnsafe;
            }

            var nodes = _surface.NodesUnsafe;
            for (var i = _cachedNodeCount; i < nodes.Count; i++)
            {
                var msg = SurfaceManager.DeriveEventMessage(_log[nodes[i]], _surface.ProjectedOverrides);
                if (msg is not null)
                    _cachedMessages.Add(msg);
            }
            _cachedNodeCount = nodes.Count;

            // Return a fresh array view over immutable Message records.
            return [.. _cachedMessages];
        }
    }

    public Message? DeriveEventMessage(SessionEvent ev)
    {
        lock (_gate) return SurfaceManager.DeriveEventMessage(ev, _surface.ProjectedOverrides);
    }

    public RequestHeaderEventData? LatestRequestHeader()
    {
        lock (_gate)
        {
            for (var i = _log.Count - 1; i >= 0; i--)
            {
                if (_log[i].Type == SessionEventTypes.RequestHeader)
                    return LosslessJson.Deserialize<RequestHeaderEventData>(_log[i].Data);
            }
            return null;
        }
    }

    internal void RegisterProjection(ISessionMessageProjection projection)
    {
        lock (_gate) { _surface.RegisterProjection(projection); }
    }

    private void AssertWritable()
    {
        if (StoreEntry is { IsDisposed: true })
            throw new InvalidOperationException($"Session '{Id}' has been disposed and can no longer accept events.");
        if (StoreEntry is { IsAnnouncing: true })
            throw new InvalidOperationException($"Session '{Id}' cannot append before session/created completes.");
    }
}
