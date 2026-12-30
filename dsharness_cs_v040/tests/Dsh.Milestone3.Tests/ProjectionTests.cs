using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Session.Projection;
using Xunit;

namespace Dsh.Milestone3.Tests;

public sealed class ProjectionTests
{
    private sealed class CounterWire(bool includeInSummary = true) : IProjectionWire<CounterState>
    {
        public int ViewCallCount { get; private set; }
        public bool IncludeInSummary { get; } = includeInSummary;

        public object? View(CounterState state)
        {
            ViewCallCount++;
            return state.Count;
        }
    }

    private sealed class CounterProjection(
        string key = "counter",
        int stateVersion = 1,
        CounterWire? wire = null) : IProjectionDefinition<CounterState>
    {
        public string Key { get; } = key;
        public int StateVersion { get; } = stateVersion;
        public CounterWire WireInstance { get; } = wire ?? new CounterWire();
        public IProjectionWire<CounterState>? Wire => WireInstance;

        public CounterState Init(SessionHeader header, int inheritedEventCount) => new(0, inheritedEventCount);

        public CounterState Apply(CounterState state, SessionEvent ev) => ev.Type switch
        {
            "counter/inc" => state with { Count = state.Count + 1 },
            "counter/hidden" => state with { HiddenCount = state.HiddenCount + 1 },
            _ => state // Exact same reference -> short-circuit.
        };
    }

    private static async Task<(HarnessContext Root, SessionStore Store, SessionProjectionRegistry Registry)> CreateHarnessAsync()
    {
        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SessionProjectionPlugin()).AwaitAsync();
        return (root, root.Get(SessionKeys.Sessions), root.Get(ProjectionKeys.Projections));
    }

    [Fact]
    public async Task Projections_EagerFold_RetainedHandleAfterDispose_AndRestoreFloorShrinkDetection()
    {
        var (root, store, registry) = await CreateHarnessAsync();

        var handle = registry.Register(TurnBoundaryProjection.Instance);
        var session = store.Create("sess-proj");

        session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        session.Append(SessionEventTypes.StepStart, new StepStartData(1, 1));
        Assert.Equal(new TurnBoundaryState(1, 1, 1), handle.StateOf(session));

        var checkpoint = registry.Checkpoint(session);
        Assert.Equal(0, registry.RestoreFloor(checkpoint)); // seq 1 -> anchor 1 - 1 = 0

        session.Append(SessionEventTypes.StepEnd, new StepEndData(1, 1));
        Assert.Equal(new TurnBoundaryState(1, null, 1), handle.StateOf(session));
        var checkpointAfterStepEnd = registry.Checkpoint(session);
        Assert.Equal(1, registry.RestoreFloor(checkpointAfterStepEnd)); // seq 2 -> anchor 2 - 1 = 1

        // Simulate shrunk log detection when partial suffix ends below checkpoint watermark.
        Assert.Throws<InvalidOperationException>(() =>
            registry.Restore(checkpointAfterStepEnd, [], baseSeq: 1, session.Header, 0));

        // Unregister unit; retained handle MUST continue folding new events synchronously.
        await handle.DisposeAsync();
        Assert.DoesNotContain(TurnBoundaryProjection.Instance.Key, registry.SummaryKeys());
        Assert.Empty(registry.Snapshot(session).Values);

        // Checkpoint MUST preserve the session's last released cell while unregistered.
        var checkpointWhileReleased = registry.Checkpoint(session);
        Assert.True(checkpointWhileReleased.Rows.ContainsKey(TurnBoundaryProjection.Instance.Key));
        Assert.Equal(2, checkpointWhileReleased.Rows[TurnBoundaryProjection.Instance.Key].Seq);

        session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("completed")));
        var retainedState = handle.StateOf(session);
        Assert.Null(retainedState.OpenTurn);
        Assert.Null(retainedState.OpenStep);
        Assert.Equal(1, retainedState.LastTurn);

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task Projections_ReferenceEqualityShortCircuit_AndUnchangingView_EmitZeroNotifications()
    {
        var (root, store, registry) = await CreateHarnessAsync();

        var wire = new CounterWire(includeInSummary: true);
        var counterDef = new CounterProjection("counter", 1, wire);
        var noSummaryDef = new CounterProjection("counterNoSummary", 1, new CounterWire(includeInSummary: false));

        await using var counterHandle = registry.Register(counterDef);
        await using var noSummaryHandle = registry.Register(noSummaryDef);

        Assert.Contains("counter", registry.SummaryKeys());
        Assert.DoesNotContain("counterNoSummary", registry.SummaryKeys());

        var unitEvents = new List<(string Key, object? Value, int Seq)>();
        var batchEvents = new List<(IReadOnlyDictionary<string, object?> Views, int Seq)>();

        await using var sub1 = registry.OnChanged((_, key, value, seq) => unitEvents.Add((key, value, seq)));
        await using var sub2 = registry.OnEventChanged((_, views, seq) =>
            batchEvents.Add((new Dictionary<string, object?>(views, StringComparer.Ordinal), seq)));

        var session = store.Create("sess-short-circuit");
        // Materialize initial cell (calls View once for Init) before testing event short-circuits.
        registry.Snapshot(session);
        var initialViewCalls = wire.ViewCallCount;
        Assert.Equal(1, initialViewCalls);

        // 1. Irrelevant event returns exact same reference: View() is NOT called and zero listeners fire.
        session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        Assert.Equal(initialViewCalls, wire.ViewCallCount);
        Assert.Empty(unitEvents);
        Assert.Empty(batchEvents);

        // 2. Hidden state change returns new state object whose View() equals previous view (0): zero listeners fire.
        session.Append("counter/hidden", EmptyJsonObject.Instance);
        Assert.Equal(initialViewCalls + 1, wire.ViewCallCount);
        Assert.Equal(1, counterHandle.StateOf(session).HiddenCount);
        Assert.Empty(unitEvents);
        Assert.Empty(batchEvents);

        // 3. View-changing event fires both OnChanged and OnEventChanged.
        session.Append("counter/inc", EmptyJsonObject.Instance);
        Assert.Equal(initialViewCalls + 2, wire.ViewCallCount);
        Assert.Equal(2, unitEvents.Count);
        Assert.Contains(unitEvents, e => e.Key == "counter" && Equals(e.Value, 1) && e.Seq == 2);
        Assert.Contains(unitEvents, e => e.Key == "counterNoSummary" && Equals(e.Value, 1) && e.Seq == 2);
        Assert.Single(batchEvents);
        Assert.Equal(2, batchEvents[0].Seq);
        Assert.Equal(1, batchEvents[0].Views["counter"]);
        Assert.Equal(1, batchEvents[0].Views["counterNoSummary"]);

        // 4. Snapshot includes all client-visible units unless filtered by keys.
        var fullSnap = registry.Snapshot(session);
        Assert.Equal(2, fullSnap.AsOfSeq);
        Assert.Equal(1, fullSnap.Values["counter"]);
        Assert.Equal(1, fullSnap.Values["counterNoSummary"]);

        var filteredSnap = registry.Snapshot(session, new HashSet<string>(StringComparer.Ordinal) { "counter" });
        Assert.Single(filteredSnap.Values);
        Assert.Equal(1, filteredSnap.Values["counter"]);

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task Projections_LazyMaterialization_RegisterAfterEvents_FoldsExistingLog()
    {
        var (root, store, registry) = await CreateHarnessAsync();

        var session = store.Create("sess-lazy");
        session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        session.Append(SessionEventTypes.StepStart, new StepStartData(1, 1));
        session.Append(SessionEventTypes.StepEnd, new StepEndData(1, 1));

        // Register AFTER events already exist in session log.
        await using var handle = registry.Register(TurnBoundaryProjection.Instance);
        var readState = handle.ReaderFor(session);

        Assert.Equal(new TurnBoundaryState(1, null, 1), readState());

        // Subsequent events keep updating via eager fold.
        session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("done")));
        Assert.Equal(new TurnBoundaryState(null, null, 1), readState());

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task Projections_RestoreFloor_ViewCheckpoint_Restore_AndHydrate()
    {
        var (root, store, registry) = await CreateHarnessAsync();

        // Empty registry -> RestoreFloor returns null.
        Assert.Null(registry.RestoreFloor(ProjectionCheckpoint.Empty));

        var counterA = new CounterProjection("counterA", 1);
        var counterB = new CounterProjection("counterB", 2);
        await using var handleA = registry.Register(counterA);
        await using var handleB = registry.Register(counterB);

        var session = store.Create("sess-restore");
        session.Append("counter/inc", EmptyJsonObject.Instance); // seq 0
        session.Append("counter/inc", EmptyJsonObject.Instance); // seq 1
        session.Append("counter/inc", EmptyJsonObject.Instance); // seq 2
        session.Append("counter/inc", EmptyJsonObject.Instance); // seq 3

        var checkpoint = registry.Checkpoint(session);
        Assert.Equal(2, registry.RestoreFloor(checkpoint)); // min seq 3 -> floor 3 - 1 = 2

        // Missing row -> floor 0
        var missingRowCp = new ProjectionCheckpoint(new Dictionary<string, ProjectionCheckpointRow>(StringComparer.Ordinal)
        {
            ["counterA"] = checkpoint.Rows["counterA"]
        });
        Assert.Equal(0, registry.RestoreFloor(missingRowCp));

        // Version mismatch -> floor 0
        var versionMismatchCp = new ProjectionCheckpoint(new Dictionary<string, ProjectionCheckpointRow>(StringComparer.Ordinal)
        {
            ["counterA"] = checkpoint.Rows["counterA"],
            ["counterB"] = checkpoint.Rows["counterB"] with { Version = 99 }
        });
        Assert.Equal(0, registry.RestoreFloor(versionMismatchCp));

        // Negative seq -> floor 0
        var negativeSeqCp = new ProjectionCheckpoint(new Dictionary<string, ProjectionCheckpointRow>(StringComparer.Ordinal)
        {
            ["counterA"] = checkpoint.Rows["counterA"],
            ["counterB"] = checkpoint.Rows["counterB"] with { Seq = -1 }
        });
        Assert.Equal(0, registry.RestoreFloor(negativeSeqCp));

        // Uneven watermarks: seq 3 and seq 2 -> floor 2 - 1 = 1
        var unevenCp = new ProjectionCheckpoint(new Dictionary<string, ProjectionCheckpointRow>(StringComparer.Ordinal)
        {
            ["counterA"] = checkpoint.Rows["counterA"],
            ["counterB"] = checkpoint.Rows["counterB"] with { Seq = 2 }
        });
        Assert.Equal(1, registry.RestoreFloor(unevenCp));

        // ViewCheckpoint serves valid rows and omits invalid/mismatched ones.
        var viewValid = registry.ViewCheckpoint(checkpoint);
        Assert.Equal(4, viewValid["counterA"]);
        Assert.Equal(4, viewValid["counterB"]);

        var malformedJson = JsonDocument.Parse("123").RootElement.Clone();
        var mixedCp = new ProjectionCheckpoint(new Dictionary<string, ProjectionCheckpointRow>(StringComparer.Ordinal)
        {
            ["counterA"] = checkpoint.Rows["counterA"],
            ["counterB"] = new ProjectionCheckpointRow(2, 3, malformedJson)
        });
        var viewMixed = registry.ViewCheckpoint(mixedCp);
        Assert.Single(viewMixed);
        Assert.Equal(4, viewMixed["counterA"]);

        // Restore with partial suffix starting at baseSeq = 2:
        // Checkpoint at seq 3 is valid only if events end >= 3. With suffix [seq 2, seq 3, seq 4], Restore advances to 4.
        var fullEvents = session.SnapshotEvents();
        var extraEvent = new SessionEvent(4, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "counter/inc", LosslessJson.Snapshot(EmptyJsonObject.Instance, "test"));
        var suffixEvents = new[] { fullEvents[2], fullEvents[3], extraEvent };

        var restored = registry.Restore(checkpoint, suffixEvents, baseSeq: 2, session.Header, 0);
        Assert.Equal(4, restored.Snapshot.AsOfSeq);
        Assert.Equal(5, restored.Snapshot.Values["counterA"]);
        Assert.Equal(5, restored.Snapshot.Values["counterB"]);
        Assert.Equal(4, restored.Checkpoint.Rows["counterA"].Seq);

        // Partial suffix with row.Seq < baseSeq - 1 -> rejects with InvalidOperationException.
        var staleCp = new ProjectionCheckpoint(new Dictionary<string, ProjectionCheckpointRow>(StringComparer.Ordinal)
        {
            ["counterA"] = checkpoint.Rows["counterA"] with { Seq = 0 },
            ["counterB"] = checkpoint.Rows["counterB"]
        });
        Assert.Throws<InvalidOperationException>(() =>
            registry.Restore(staleCp, suffixEvents, baseSeq: 2, session.Header, 0));

        // Partial suffix with version mismatch -> rejects with InvalidOperationException.
        Assert.Throws<InvalidOperationException>(() =>
            registry.Restore(versionMismatchCp, suffixEvents, baseSeq: 2, session.Header, 0));

        // Full log restore (baseSeq: 0) with version mismatch refolds cleanly from Init.
        var refolded = registry.Restore(versionMismatchCp, fullEvents, baseSeq: 0, session.Header, 0);
        Assert.Equal(3, refolded.Snapshot.AsOfSeq);
        Assert.Equal(4, refolded.Snapshot.Values["counterA"]);
        Assert.Equal(4, refolded.Snapshot.Values["counterB"]);

        // Hydrate a newly reopened session from checkpoint + suffix, then append incrementally.
        var reopened = store.Create("sess-reopened", new CreateSessionOptions(
            Seed: fullEvents,
            InheritedEventCount: 0,
            IsSeeded: false));
        // Note: Session.CreateDetached appends an EndSeed marker at seq 4 when Seed doesn't end with EndSeed.
        var allReopenedEvents = reopened.SnapshotEvents();
        var hydratedSnap = registry.Hydrate(reopened, checkpoint, [allReopenedEvents[2], allReopenedEvents[3], allReopenedEvents[4]], baseSeq: 2);
        Assert.Equal(4, hydratedSnap.AsOfSeq);
        Assert.Equal(4, hydratedSnap.Values["counterA"]);

        reopened.Append("counter/inc", EmptyJsonObject.Instance);
        Assert.Equal(5, handleA.StateOf(reopened).Count);

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task Projections_DuplicateRegistration_RefCount_VersionMismatch_AndInactiveFiber()
    {
        var (root, _, registry) = await CreateHarnessAsync();

        var defV1 = new CounterProjection("dupKey", stateVersion: 1);
        var defV2 = new CounterProjection("dupKey", stateVersion: 2);

        // Validation guards.
        Assert.Throws<ArgumentException>(() => registry.Register(new CounterProjection("  ", 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.Register(new CounterProjection("neg", -1)));

        // Version mismatch rejects with InvalidOperationException.
        var h1 = registry.Register(defV1);
        Assert.Throws<InvalidOperationException>(() => registry.Register(defV2));

        // Duplicate registration with matching version increments refcount.
        var h1Copy = registry.Register(defV1);
        await h1.DisposeAsync();
        Assert.Contains("dupKey", registry.SummaryKeys());

        await h1Copy.DisposeAsync();
        Assert.DoesNotContain("dupKey", registry.SummaryKeys());

        // Registering from an unloading/inactive plugin fiber must throw BEFORE mutating _units.
        CordisException? unloadEx = null;
        var tempFiber = root.Plugin("temp-caller", ["sessionProjections"], ctx =>
        {
            var bound = ctx.Get(ProjectionKeys.Projections);
            ctx.Effect(() =>
            {
                // Re-bind ambient UseContext to ctx while tempFiber is in FiberState.Unloading.
                var unloadingBound = ctx.Get(ProjectionKeys.Projections);
                Assert.Same(bound, unloadingBound);
                unloadEx = Assert.Throws<CordisException>(() =>
                    unloadingBound.Register(new CounterProjection("duringUnload", 1)));
            }, "test-inactive-during-unload");
        });
        await tempFiber.AwaitAsync();
        await tempFiber.DisposeAsync();

        Assert.NotNull(unloadEx);
        Assert.Equal(CordisErrorCode.InactiveEffect, unloadEx!.Code);
        Assert.DoesNotContain("duringUnload", registry.SummaryKeys());

        await root.Fiber.DisposeAsync();

        // Registering against a disposed root/service fiber must also throw InactiveEffect.
        var disposedEx = Assert.Throws<CordisException>(() =>
            registry.Register(new CounterProjection("afterDispose", 1)));
        Assert.Equal(CordisErrorCode.InactiveEffect, disposedEx.Code);
        Assert.DoesNotContain("afterDispose", registry.SummaryKeys());
    }

    [Fact]
    public async Task Projections_EffectRegistrationFailure_RollsBackUnitsAndListeners()
    {
        var (root, _, registry) = await CreateHarnessAsync();

        SessionProjectionRegistry? boundRegistry = null;
        HarnessContext? callerCtx = null;
        var callerFiber = root.Plugin("caller-plugin", ["sessionProjections"], ctx =>
        {
            callerCtx = ctx;
        });
        await callerFiber.AwaitAsync();

        Assert.NotNull(callerCtx);
        // Obtain the service via callerCtx.Get(...) on this async flow so AsyncLocal UseContext points at callerCtx.
        boundRegistry = callerCtx!.Get(ProjectionKeys.Projections);

        // Trigger fiber disposal right after AssertActive() succeeds and inside RebuildSummaryKeysLocked() before UseContext.Effect().
        var disposedOnWire = false;
        var poisonDef = new WireHookProjection("poisonKey", () =>
        {
            if (!disposedOnWire)
            {
                disposedOnWire = true;
                _ = callerCtx.Fiber.DisposeAsync();
            }
        });

        var ex = Assert.Throws<CordisException>(() => boundRegistry.Register(poisonDef));
        Assert.Equal(CordisErrorCode.InactiveEffect, ex.Code);
        Assert.DoesNotContain("poisonKey", registry.SummaryKeys());

        await root.Fiber.DisposeAsync();
    }

    private sealed class WireHookProjection(string key, Action onWireAccess) : IProjectionDefinition<CounterState>
    {
        private readonly CounterWire _wire = new(includeInSummary: true);

        public string Key { get; } = key;
        public int StateVersion => 1;
        public IProjectionWire<CounterState>? Wire
        {
            get
            {
                onWireAccess();
                return _wire;
            }
        }

        public CounterState Init(SessionHeader header, int inheritedEventCount) => new(0, inheritedEventCount);
        public CounterState Apply(CounterState state, SessionEvent ev) => state;
    }
}
