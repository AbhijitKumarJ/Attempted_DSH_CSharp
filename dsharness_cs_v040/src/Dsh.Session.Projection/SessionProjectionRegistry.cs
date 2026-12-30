using System.Runtime.CompilerServices;
using Cordis.Net;
using Dsh.Core.Session;

namespace Dsh.Session.Projection;

public sealed class SessionProjectionPlugin : IPlugin
{
    public string Name => "@dsh/session-projection";
    public IReadOnlyList<string> Inject => ["sessions"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var registry = new SessionProjectionRegistry(ctx);
        ctx.Provide(ProjectionKeys.Projections, registry);

        // Single subscription driving every registered unit synchronously after commit.
        ctx.On<(Dsh.Core.Session.Session Session, SessionEvent Event)>(
            SessionKeys.Event,
            pair => registry.OnSessionEvent(pair.Session, pair.Event),
            new EventOptions(Global: true));
        return ValueTask.CompletedTask;
    }
}

public sealed class SessionProjectionRegistry(HarnessContext defContext) : HarnessService(defContext)
{
    private sealed class UnitCell(IProjectionDefinition definition, object state, int asOfSeq, object? lastView)
    {
        public IProjectionDefinition Definition { get; } = definition;
        public object State { get; set; } = state;
        public int AsOfSeq { get; set; } = asOfSeq;
        public object? LastView { get; set; } = lastView;
    }

    private sealed class RegisteredUnit(IProjectionDefinition definition)
    {
        public IProjectionDefinition Definition { get; } = definition;
        public int RefCount { get; set; } = 1;
    }

    private sealed class SessionCellTable
    {
        public Dictionary<string, UnitCell> LiveCells { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, UnitCell> ReleasedCells { get; } = new(StringComparer.Ordinal);
    }

    private sealed class HandleImpl<TState>(
        SessionProjectionRegistry registry,
        IProjectionDefinition<TState> definition,
        EffectHandle effect) : IProjectionHandle<TState> where TState : class
    {
        private readonly ConditionalWeakTable<Dsh.Core.Session.Session, UnitCell> _retainedFallback = new();
        private int _disposed;

        public string Key => definition.Key;

        public TState StateOf(Dsh.Core.Session.Session session) =>
            (TState)registry.ReadHandleState(session, definition, _retainedFallback, Volatile.Read(ref _disposed) != 0);

        public Func<TState> ReaderFor(Dsh.Core.Session.Session session) => () => StateOf(session);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                await effect.DisposeAsync().ConfigureAwait(false);
        }
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, RegisteredUnit> _units = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<Dsh.Core.Session.Session, SessionCellTable> _sessionCells = new();
    private readonly List<ProjectionChangeListener> _unitListeners = [];
    private readonly List<ProjectionEventChangeListener> _eventListeners = [];
    private HashSet<string> _summaryKeysCache = new(StringComparer.Ordinal);

    public IProjectionHandle<TState> Register<TState>(IProjectionDefinition<TState> definition) where TState : class
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(definition.Key))
            throw new ArgumentException("Projection key cannot be empty.", nameof(definition));
        if (definition.StateVersion < 0)
            throw new ArgumentOutOfRangeException(nameof(definition), "StateVersion must be non-negative.");

        // Validate caller fiber before mutating _units so an inactive fiber leaves no partial state.
        UseContext.Fiber.AssertActive();

        lock (_gate)
        {
            if (_units.TryGetValue(definition.Key, out var existing))
            {
                if (existing.Definition.StateVersion != definition.StateVersion)
                {
                    throw new InvalidOperationException(
                        $"Projection '{definition.Key}' already registered with version {existing.Definition.StateVersion} (attempted {definition.StateVersion}).");
                }
                existing.RefCount++;
            }
            else
            {
                _units[definition.Key] = new RegisteredUnit(definition);
                RebuildSummaryKeysLocked();
            }
        }

        EffectHandle effect;
        try
        {
            effect = UseContext.Effect(() => ReleaseUnit(definition.Key), $"projection:{definition.Key}");
        }
        catch
        {
            ReleaseUnit(definition.Key);
            throw;
        }
        return new HandleImpl<TState>(this, definition, effect);
    }

    public EffectHandle OnChanged(ProjectionChangeListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        UseContext.Fiber.AssertActive();
        lock (_gate) { _unitListeners.Add(listener); }
        try
        {
            return UseContext.Effect(() => { lock (_gate) { _unitListeners.Remove(listener); } }, "projection:onChanged");
        }
        catch
        {
            lock (_gate) { _unitListeners.Remove(listener); }
            throw;
        }
    }

    public EffectHandle OnEventChanged(ProjectionEventChangeListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        UseContext.Fiber.AssertActive();
        lock (_gate) { _eventListeners.Add(listener); }
        try
        {
            return UseContext.Effect(() => { lock (_gate) { _eventListeners.Remove(listener); } }, "projection:onEventChanged");
        }
        catch
        {
            lock (_gate) { _eventListeners.Remove(listener); }
            throw;
        }
    }

    public IReadOnlySet<string> SummaryKeys()
    {
        lock (_gate) { return _summaryKeysCache; }
    }

    public ProjectionSnapshot Snapshot(Dsh.Core.Session.Session session, IReadOnlySet<string>? keys = null)
    {
        List<IProjectionDefinition> selected;
        lock (_gate)
        {
            selected = _units.Values
                .Select(u => u.Definition)
                .Where(d => d.IsClientVisible && (keys is null || keys.Contains(d.Key)))
                .ToList();
        }

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var def in selected)
        {
            var cell = EnsureCellSynced(session, def);
            lock (cell)
            {
                values[def.Key] = cell.LastView;
            }
        }

        return new ProjectionSnapshot(session.Seq - 1, values);
    }

    public ProjectionCheckpoint Checkpoint(Dsh.Core.Session.Session session)
    {
        List<IProjectionDefinition> liveUnits;
        lock (_gate) { liveUnits = _units.Values.Select(u => u.Definition).ToList(); }

        var rows = new Dictionary<string, ProjectionCheckpointRow>(StringComparer.Ordinal);
        foreach (var def in liveUnits)
        {
            var cell = EnsureCellSynced(session, def);
            object state;
            int seq;
            lock (cell)
            {
                state = cell.State;
                seq = cell.AsOfSeq;
            }
            rows[def.Key] = new ProjectionCheckpointRow(
                def.StateVersion,
                seq,
                LosslessJson.Snapshot(state, $"projection-checkpoint:{def.Key}"));
        }

        // Preserve each Session's last released cell until the key registers again.
        if (_sessionCells.TryGetValue(session, out var table))
        {
            List<(string Key, int Version, int Seq, object State)> releasedSnapshots = [];
            lock (table)
            {
                foreach (var (key, released) in table.ReleasedCells)
                {
                    if (rows.ContainsKey(key)) continue;
                    lock (released)
                    {
                        releasedSnapshots.Add((key, released.Definition.StateVersion, released.AsOfSeq, released.State));
                    }
                }
            }

            foreach (var (key, version, seq, state) in releasedSnapshots)
            {
                rows[key] = new ProjectionCheckpointRow(
                    version,
                    seq,
                    LosslessJson.Snapshot(state, $"projection-checkpoint-released:{key}"));
            }
        }

        return new ProjectionCheckpoint(rows);
    }

    /// <summary>
    /// Returns one seq BELOW the lowest usable checkpoint watermark (or 0 if any live unit must refold).
    /// Returns null when no live units are registered.
    /// </summary>
    public int? RestoreFloor(ProjectionCheckpoint checkpoint)
    {
        List<IProjectionDefinition> liveUnits;
        lock (_gate) { liveUnits = _units.Values.Select(u => u.Definition).ToList(); }
        if (liveUnits.Count == 0) return null;

        int? minUsableSeq = null;
        foreach (var def in liveUnits)
        {
            if (!checkpoint.Rows.TryGetValue(def.Key, out var row) || row.Version != def.StateVersion || row.Seq < 0)
                return 0;

            minUsableSeq = minUsableSeq is null ? row.Seq : Math.Min(minUsableSeq.Value, row.Seq);
        }

        // One-below anchor proves the stored log still reaches the checkpointed watermark.
        return Math.Max(0, minUsableSeq!.Value - 1);
    }

    /// <summary>Zero-I/O read rung: serves schema-valid views directly from checkpoint rows.</summary>
    public IReadOnlyDictionary<string, object?> ViewCheckpoint(
        ProjectionCheckpoint checkpoint,
        IReadOnlySet<string>? keys = null)
    {
        List<IProjectionDefinition> selected;
        lock (_gate)
        {
            selected = _units.Values
                .Select(u => u.Definition)
                .Where(d => d.IsClientVisible && (keys is null || keys.Contains(d.Key)))
                .ToList();
        }

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var def in selected)
        {
            if (!checkpoint.Rows.TryGetValue(def.Key, out var row) || row.Version != def.StateVersion)
                continue;

            try
            {
                var state = def.DeserializeState(row.Value);
                if (state is not null)
                    values[def.Key] = def.ViewBoxed(state);
            }
            catch
            {
                // Malformed row is omitted so a fuller read path can refold it.
            }
        }

        return values;
    }

    public RestoreResult Restore(
        ProjectionCheckpoint checkpoint,
        IReadOnlyList<SessionEvent> events,
        int baseSeq,
        SessionHeader header,
        int inheritedEventCount)
    {
        List<IProjectionDefinition> liveUnits;
        lock (_gate) { liveUnits = _units.Values.Select(u => u.Definition).ToList(); }

        var endSeq = events.Count == 0 ? baseSeq - 1 : events[^1].Seq;
        var views = new Dictionary<string, object?>(StringComparer.Ordinal);
        var refreshedRows = new Dictionary<string, ProjectionCheckpointRow>(StringComparer.Ordinal);

        foreach (var def in liveUnits)
        {
            var (state, seq) = FoldUnitForRestore(def, checkpoint, events, baseSeq, endSeq, header, inheritedEventCount);

            if (def.IsClientVisible)
                views[def.Key] = def.ViewBoxed(state);

            refreshedRows[def.Key] = new ProjectionCheckpointRow(
                def.StateVersion,
                seq,
                LosslessJson.Snapshot(state, $"projection-restore:{def.Key}"));
        }

        return new RestoreResult(new ProjectionSnapshot(endSeq, views), new ProjectionCheckpoint(refreshedRows));
    }

    public ProjectionSnapshot Hydrate(
        Dsh.Core.Session.Session session,
        ProjectionCheckpoint checkpoint,
        IReadOnlyList<SessionEvent> events,
        int baseSeq)
    {
        List<IProjectionDefinition> liveUnits;
        lock (_gate) { liveUnits = _units.Values.Select(u => u.Definition).ToList(); }

        var endSeq = events.Count == 0 ? baseSeq - 1 : events[^1].Seq;
        var table = _sessionCells.GetOrCreateValue(session);
        var views = new Dictionary<string, object?>(StringComparer.Ordinal);

        foreach (var def in liveUnits)
        {
            var (state, seq) = FoldUnitForRestore(
                def, checkpoint, events, baseSeq, endSeq, session.Header, session.InheritedEventCount);

            var view = def.IsClientVisible ? def.ViewBoxed(state) : null;
            lock (table)
            {
                table.LiveCells[def.Key] = new UnitCell(def, state, seq, view);
                table.ReleasedCells.Remove(def.Key);
            }

            if (def.IsClientVisible)
                views[def.Key] = view;
        }

        return new ProjectionSnapshot(endSeq, views);
    }

    internal void OnSessionEvent(Dsh.Core.Session.Session session, SessionEvent ev)
    {
        List<IProjectionDefinition> liveUnits;
        List<ProjectionChangeListener> unitListeners;
        List<ProjectionEventChangeListener> eventListeners;

        lock (_gate)
        {
            liveUnits = _units.Values.Select(u => u.Definition).ToList();
            unitListeners = [.. _unitListeners];
            eventListeners = [.. _eventListeners];
        }

        if (liveUnits.Count == 0) return;

        var changedViews = new Dictionary<string, object?>(StringComparer.Ordinal);
        Exception? firstError = null;

        try
        {
            foreach (var def in liveUnits)
            {
                var cell = EnsureCellSynced(session, def, stopBeforeSeq: ev.Seq);
                object? changedNextView = null;
                var hasViewChange = false;

                lock (cell)
                {
                    if (cell.AsOfSeq >= ev.Seq) continue;

                    var prevState = cell.State;
                    var nextState = def.ApplyBoxed(prevState, ev);
                    cell.State = nextState;
                    cell.AsOfSeq = ev.Seq;

                    // Zero downstream work when reference is unchanged.
                    if (ReferenceEquals(prevState, nextState)) continue;

                    if (def.IsClientVisible)
                    {
                        var nextView = def.ViewBoxed(nextState);
                        if (!ReferenceEquals(cell.LastView, nextView) && !Equals(cell.LastView, nextView))
                        {
                            cell.LastView = nextView;
                            changedNextView = nextView;
                            hasViewChange = true;
                        }
                    }
                }

                if (hasViewChange)
                {
                    changedViews[def.Key] = changedNextView;
                    foreach (var listener in unitListeners)
                        listener(session, def.Key, changedNextView, ev.Seq);
                }
            }
        }
        catch (Exception ex)
        {
            firstError = ex;
        }
        finally
        {
            if (changedViews.Count > 0)
            {
                foreach (var listener in eventListeners)
                    listener(session, changedViews, ev.Seq);
            }
        }

        if (firstError is not null)
            throw firstError;
    }

    private object ReadHandleState(
        Dsh.Core.Session.Session session,
        IProjectionDefinition def,
        ConditionalWeakTable<Dsh.Core.Session.Session, UnitCell> retainedFallback,
        bool isDisposed)
    {
        bool isLiveSameUnit;
        lock (_gate)
        {
            isLiveSameUnit = _units.TryGetValue(def.Key, out var u) && ReferenceEquals(u.Definition, def);
        }

        if (!isDisposed && isLiveSameUnit)
        {
            var liveCell = EnsureCellSynced(session, def);
            lock (liveCell) { return liveCell.State; }
        }

        // Retained handle after unregistration: keep advancing the released/fallback cell synchronously.
        var table = _sessionCells.GetOrCreateValue(session);
        UnitCell cell;
        lock (table)
        {
            if (table.ReleasedCells.TryGetValue(def.Key, out var released) && ReferenceEquals(released.Definition, def))
            {
                cell = released;
            }
            else if (!retainedFallback.TryGetValue(session, out cell!))
            {
                var init = def.InitBoxed(session.Header, session.InheritedEventCount);
                cell = new UnitCell(def, init, -1, def.IsClientVisible ? def.ViewBoxed(init) : null);
                retainedFallback.Add(session, cell);
            }
        }

        AdvanceCell(session, cell, session.Seq);
        lock (cell) { return cell.State; }
    }

    private UnitCell EnsureCellSynced(Dsh.Core.Session.Session session, IProjectionDefinition def, int? stopBeforeSeq = null)
    {
        var table = _sessionCells.GetOrCreateValue(session);
        UnitCell cell;
        lock (table)
        {
            if (!table.LiveCells.TryGetValue(def.Key, out cell!) || !ReferenceEquals(cell.Definition, def))
            {
                var init = def.InitBoxed(session.Header, session.InheritedEventCount);
                cell = new UnitCell(def, init, -1, def.IsClientVisible ? def.ViewBoxed(init) : null);
                table.LiveCells[def.Key] = cell;
                table.ReleasedCells.Remove(def.Key);
            }
        }

        var targetExclusive = stopBeforeSeq ?? session.Seq;
        AdvanceCell(session, cell, targetExclusive);
        return cell;
    }

    private static void AdvanceCell(Dsh.Core.Session.Session session, UnitCell cell, int targetExclusive)
    {
        lock (cell)
        {
            var changed = false;
            for (var seq = cell.AsOfSeq + 1; seq < targetExclusive; seq++)
            {
                var ev = session.EventAt(seq);
                if (ev is null) break;
                var next = cell.Definition.ApplyBoxed(cell.State, ev);
                if (!ReferenceEquals(next, cell.State))
                {
                    cell.State = next;
                    changed = true;
                }
                cell.AsOfSeq = seq;
            }

            if (changed && cell.Definition.IsClientVisible)
                cell.LastView = cell.Definition.ViewBoxed(cell.State);
        }
    }

    private static (object State, int Seq) FoldUnitForRestore(
        IProjectionDefinition def,
        ProjectionCheckpoint checkpoint,
        IReadOnlyList<SessionEvent> events,
        int baseSeq,
        int endSeq,
        SessionHeader header,
        int inheritedEventCount)
    {
        var (state, seq) = SeedOrRejectForRestore(def, checkpoint, baseSeq, endSeq, header, inheritedEventCount);
        foreach (var ev in events)
        {
            if (ev.Seq <= seq) continue;
            state = def.ApplyBoxed(state, ev);
            seq = ev.Seq;
        }
        return (state, seq);
    }

    private static (object State, int Seq) SeedOrRejectForRestore(
        IProjectionDefinition def,
        ProjectionCheckpoint checkpoint,
        int baseSeq,
        int endSeq,
        SessionHeader header,
        int inheritedEventCount)
    {
        if (checkpoint.Rows.TryGetValue(def.Key, out var row) && row.Version == def.StateVersion)
        {
            // Reject stale row when stored log shrank below the checkpoint watermark (crash truncation).
            var inBounds = row.Seq >= baseSeq - 1 && row.Seq <= endSeq;
            if (inBounds)
            {
                try
                {
                    var deserialized = def.DeserializeState(row.Value);
                    if (deserialized is not null)
                        return (deserialized, row.Seq);
                }
                catch
                {
                    // Fall through to unusable row handling.
                }
            }
        }

        if (baseSeq > 0)
        {
            throw new InvalidOperationException(
                $"Projection '{def.Key}' checkpoint row is unusable for partial suffix starting at baseSeq {baseSeq} (endSeq={endSeq}); caller must re-read from seq 0.");
        }

        return (def.InitBoxed(header, inheritedEventCount), -1);
    }

    private void ReleaseUnit(string key)
    {
        lock (_gate)
        {
            if (!_units.TryGetValue(key, out var existing)) return;
            existing.RefCount--;
            if (existing.RefCount > 0) return;

            _units.Remove(key);
            RebuildSummaryKeysLocked();
        }

        // Move each live session's cell into ReleasedCells so Checkpoint() keeps its last state.
        foreach (var (_, table) in _sessionCells)
        {
            lock (table)
            {
                if (table.LiveCells.Remove(key, out var cell))
                    table.ReleasedCells[key] = cell;
            }
        }
    }

    private void RebuildSummaryKeysLocked()
    {
        _summaryKeysCache = _units.Values
            .Where(u => u.Definition.IncludeInSummary)
            .Select(u => u.Definition.Key)
            .ToHashSet(StringComparer.Ordinal);
    }
}
