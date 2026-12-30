using System.Text;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Session.Persistence;
using Dsh.Session.Persistence.Jsonl;
using Xunit;

namespace Dsh.Milestone3.Tests;

public sealed class PersistenceTests : IDisposable
{
    private readonly string _tempDir;

    public PersistenceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dsh-m3-persist-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // best effort cleanup
        }
    }

    [Fact]
    public async Task Persistence_WriteBehind_FlushAndTornTailTruncation_RecoversCleanly()
    {
        var root1 = new HarnessContext();
        await root1.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root1.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, JsonlCompressionMode.None, BatchWindowMs: 20)).AwaitAsync();

        var store1 = root1.Get(SessionKeys.Sessions);
        var persist1 = root1.Get(PersistenceKeys.SessionPersistence);

        var session = store1.Create("sess-crash");
        var writeHandle = await persist1.CreateAsync(session.Header);
        persist1.AttachLiveWriter(writeHandle);

        // Single-writer lock rejects a second write open while active.
        await Assert.ThrowsAsync<SessionAlreadyOwnedException>(() => persist1.OpenAsync("sess-crash", SessionAccess.Write));

        // Read handle succeeds alongside an active writer.
        await using (var concurrentRead = await persist1.OpenAsync("sess-crash", SessionAccess.Read))
        {
            Assert.Equal(SessionAccess.Read, concurrentRead.Access);
        }

        session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        await store1.FlushAsync(session); // Drains Channel + FlushToDisk

        // Read handle can read flushed events while writer is still active (FileShare.ReadWrite).
        await using (var activeRead = await persist1.OpenAsync("sess-crash", SessionAccess.Read))
        {
            var duringWrite = await activeRead.ReadAsync();
            Assert.False(duringWrite.HasTornTail);
            Assert.Single(duringWrite.Events);
        }

        await root1.Fiber.DisposeAsync();

        // Simulate power loss: append half-written JSON fragment without trailing newline.
        var logFile = Directory.GetFiles(_tempDir, "*.jsonl").Single();
        await File.AppendAllTextAsync(logFile, "{\"seq\":1,\"type\":\"assistant/attempt\",\"da");

        // Reopen in fresh context: reader hides torn tail; writer truncates before appending interrupted closers.
        var root2 = new HarnessContext();
        await root2.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root2.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, JsonlCompressionMode.None, BatchWindowMs: 10)).AwaitAsync();
        var persist2 = root2.Get(PersistenceKeys.SessionPersistence);

        await using var reopened = await persist2.OpenAsync("sess-crash", SessionAccess.Write);
        var read = await reopened.ReadAsync();
        Assert.True(read.HasTornTail);
        Assert.Single(read.Events);
        Assert.Equal(SessionEventTypes.TurnStart, read.Events[0].Type);

        var closers = SessionRepair.OpenTurnClosers(read.Events, "interrupted");
        await reopened.AppendAsync(closers);
        await reopened.FlushAsync();

        var verified = await reopened.ReadAsync();
        Assert.False(verified.HasTornTail);
        Assert.Equal([SessionEventTypes.TurnStart, SessionEventTypes.TurnEnd], verified.Events.Select(e => e.Type).ToArray());

        await root2.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task Persistence_WriteBehind_BatchesWithinWindow_AndStatListTrackSizeAndRevision()
    {
        var root = new HarnessContext();
        await using var _rootScope = root.Fiber;
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, BatchWindowMs: 30)).AwaitAsync();

        var store = root.Get(SessionKeys.Sessions);
        var persist = root.Get(PersistenceKeys.SessionPersistence);

        Assert.Null(await persist.StatAsync("does-not-exist"));

        var session = store.Create("sess-batch", new CreateSessionOptions(Cwd: "/work"));
        var writer = await persist.CreateAsync(session.Header, inheritedEventCount: 0);
        persist.AttachLiveWriter(writer);

        session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        session.Append(SessionEventTypes.UserMessage, new UserMessageEventData(new UserMessage("u1", [new TextBlock("hello")], new UserMessageSource("user"))),
            new SurfaceIntent(SurfaceOp.Append));
        session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("stop")));

        // Poll until write-behind window drains automatically without explicit FlushAsync.
        var deadline = DateTime.UtcNow.AddSeconds(3);
        SessionPersistenceSnapshot? snap = null;
        while (DateTime.UtcNow < deadline)
        {
            snap = await persist.StatAsync("sess-batch");
            if (snap is { SizeBytes: > 0 })
            {
                await using var probe = await persist.OpenAsync("sess-batch", SessionAccess.Read);
                var probeRead = await probe.ReadAsync();
                if (probeRead.Events.Count == 3)
                    break;
            }
            await Task.Delay(15);
        }

        Assert.NotNull(snap);
        Assert.True(snap!.SizeBytes > 0);
        Assert.Equal("/work", snap.Header.Cwd);

        var list = await persist.ListAsync();
        Assert.Single(list);
        Assert.Equal("sess-batch", list[0].SessionId);

        await using var reader = await persist.OpenAsync("sess-batch", SessionAccess.Read);
        var slice = await reader.ReadAsync(offset: 1, length: 1);
        Assert.Single(slice.Events);
        Assert.Equal(1, slice.Events[0].Seq);
        Assert.Equal(SessionEventTypes.UserMessage, slice.Events[0].Type);

        var pastEnd = await reader.ReadAsync(offset: 50);
        Assert.Empty(pastEnd.Events);

        var prevRev = snap.Revision;
        session.Append(SessionEventTypes.TurnStart, new TurnStartData(2));
        await persist.FlushAsync();

        var updatedSnap = await persist.StatAsync("sess-batch");
        Assert.NotNull(updatedSnap);
        Assert.True(updatedSnap!.SizeBytes > snap.SizeBytes);
        Assert.NotEqual(prevRev, updatedSnap.Revision);
    }

    [Fact]
    public async Task Persistence_UnmaterializedCreate_CloseAndReopenStatList_WorksWithoutFileOnDisk()
    {
        var root = new HarnessContext();
        await using var _rootScope = root.Fiber;
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, JsonlCompressionMode.None, BatchWindowMs: 25)).AwaitAsync();

        var persist = root.Get(PersistenceKeys.SessionPersistence);
        var header = new SessionHeader("sess-unmat", "/repo");

        var writer1 = await persist.CreateAsync(header, inheritedEventCount: 2);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.jsonl"));

        var statBefore = await persist.StatAsync("sess-unmat");
        Assert.NotNull(statBefore);
        Assert.Equal(0, statBefore!.SizeBytes);
        Assert.Equal(2, statBefore.InheritedEventCount);

        var listBefore = await persist.ListAsync();
        Assert.Contains(listBefore, s => s.SessionId == "sess-unmat" && s.SizeBytes == 0);

        await using var readHandle = await persist.OpenAsync("sess-unmat", SessionAccess.Read);
        var emptyRead = await readHandle.ReadAsync();
        Assert.Empty(emptyRead.Events);
        Assert.False(emptyRead.HasTornTail);
        Assert.Equal(0, emptyRead.ValidByteLength);

        // Close without appending or flushing; CloseAsync must be idempotent.
        await writer1.CloseAsync();
        await writer1.CloseAsync();
        Assert.Empty(Directory.GetFiles(_tempDir, "*.jsonl"));

        // Reopen unmaterialized session for write, then flush to materialize.
        await using var writer2 = await persist.OpenAsync("sess-unmat", SessionAccess.Write);
        await writer2.FlushAsync();
        await writer2.AppendAsync([new SessionEvent(0, 1, SessionEventTypes.TurnStart, LosslessJson.Snapshot(new TurnStartData(1), "u0"))]);

        Assert.Single(Directory.GetFiles(_tempDir, "*.jsonl"));
        var readAfterMaterialize = await readHandle.ReadAsync();
        Assert.Single(readAfterMaterialize.Events);

        var statAfter = await persist.StatAsync("sess-unmat");
        Assert.NotNull(statAfter);
        Assert.True(statAfter!.SizeBytes > 0);
        Assert.Equal(2, statAfter.InheritedEventCount);
    }

    [Fact]
    public async Task Persistence_ErrorTaxonomy_DistinguishesFormatVersionCorruptionReadOnlyAndClosed()
    {
        var root = new HarnessContext();
        await using var _rootScope = root.Fiber;
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, JsonlCompressionMode.None, BatchWindowMs: 25)).AwaitAsync();

        var persist = root.Get(PersistenceKeys.SessionPersistence);

        await Assert.ThrowsAsync<SessionNotFoundException>(() => persist.OpenAsync("missing", SessionAccess.Read));
        await Assert.ThrowsAsync<SessionNotFoundException>(() => persist.OpenAsync("missing", SessionAccess.Write));

        var writer = await persist.CreateAsync(new SessionHeader("sess-tax", "/"));
        await Assert.ThrowsAsync<SessionAlreadyExistsException>(() => persist.CreateAsync(new SessionHeader("sess-tax", "/")));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            writer.AppendAsync([new SessionEvent(Seq: 5, Time: 1, Type: SessionEventTypes.TurnStart, Data: LosslessJson.Snapshot(new TurnStartData(1), "t"))]));

        await writer.AppendAsync([new SessionEvent(Seq: 0, Time: 1, Type: SessionEventTypes.TurnStart, Data: LosslessJson.Snapshot(new TurnStartData(1), "t"))]);
        await writer.FlushAsync();

        await using (var readOnly = await persist.OpenAsync("sess-tax", SessionAccess.Read))
        {
            await Assert.ThrowsAsync<SessionReadOnlyException>(() => readOnly.AppendAsync([]));
            await Assert.ThrowsAsync<SessionReadOnlyException>(() => readOnly.FlushAsync());
            Assert.Throws<SessionReadOnlyException>(() => persist.AttachLiveWriter(readOnly));
        }

        await writer.CloseAsync();
        await Assert.ThrowsAsync<SessionHandleClosedException>(() => writer.ReadAsync());
        await Assert.ThrowsAsync<SessionHandleClosedException>(() => writer.AppendAsync([]));
        await Assert.ThrowsAsync<SessionHandleClosedException>(() => writer.FlushAsync());

        // Unsupported FormatVersion throws SessionFormatUnsupportedException (NOT corruption).
        var root2 = new HarnessContext();
        await using var _root2Scope = root2.Fiber;
        await root2.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root2.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, JsonlCompressionMode.None)).AwaitAsync();
        var persist2 = root2.Get(PersistenceKeys.SessionPersistence);

        var futureWriter = await persist2.CreateAsync(new SessionHeader("sess-future2", "/"));
        await futureWriter.FlushAsync();
        await futureWriter.CloseAsync();

        var futureFile = Directory.GetFiles(_tempDir, "sess-future2-*.jsonl").Single();
        var lines = await File.ReadAllLinesAsync(futureFile);
        lines[0] = lines[0].Replace($"\"formatVersion\":{SessionEventTypes.CurrentFormatVersion}", $"\"formatVersion\":{SessionEventTypes.CurrentFormatVersion + 5}");
        await File.WriteAllLinesAsync(futureFile, lines);

        await Assert.ThrowsAsync<SessionFormatUnsupportedException>(() => persist2.OpenAsync("sess-future2", SessionAccess.Write));
        await Assert.ThrowsAsync<SessionFormatUnsupportedException>(() => persist2.StatAsync("sess-future2"));

        // Non-contiguous seq fails closed with SessionPersistenceCorruptionException.
        var gapWriter = await persist2.CreateAsync(new SessionHeader("sess-gap", "/"));
        await gapWriter.AppendAsync([new SessionEvent(0, 1, SessionEventTypes.TurnStart, LosslessJson.Snapshot(new TurnStartData(1), "g0"))]);
        await gapWriter.CloseAsync();
        var gapFile = Directory.GetFiles(_tempDir, "sess-gap-*.jsonl").Single();
        var gapEventLine = Encoding.UTF8.GetString(LosslessJson.SerializeToUtf8Bytes(
            new SessionEvent(2, 2, SessionEventTypes.TurnEnd, LosslessJson.Snapshot(new TurnEndData(1, new TurnEndReason("stop")), "g2"))));
        await File.AppendAllTextAsync(gapFile, gapEventLine + "\n");
        await Assert.ThrowsAsync<SessionPersistenceCorruptionException>(() => persist2.OpenAsync("sess-gap", SessionAccess.Write));

        // Mid-log corruption fails closed with SessionPersistenceCorruptionException.
        var corruptWriter = await persist2.CreateAsync(new SessionHeader("sess-corrupt", "/"));
        await corruptWriter.AppendAsync(
        [
            new SessionEvent(0, 1, SessionEventTypes.TurnStart, LosslessJson.Snapshot(new TurnStartData(1), "c0")),
            new SessionEvent(1, 2, SessionEventTypes.TurnEnd, LosslessJson.Snapshot(new TurnEndData(1, new TurnEndReason("stop")), "c1")),
        ]);
        await corruptWriter.CloseAsync();

        var corruptFile = Directory.GetFiles(_tempDir, "sess-corrupt-*.jsonl").Single();
        var corruptLines = await File.ReadAllLinesAsync(corruptFile);
        corruptLines[1] = "{not-valid-json";
        await File.WriteAllLinesAsync(corruptFile, corruptLines);

        await Assert.ThrowsAsync<SessionPersistenceCorruptionException>(() => persist2.OpenAsync("sess-corrupt", SessionAccess.Write));

        // Corrupt final line WITH newline at EOF is classified as torn tail, not mid-log corruption.
        var tornWriter = await persist2.CreateAsync(new SessionHeader("sess-torn-nl", "/"));
        await tornWriter.AppendAsync([new SessionEvent(0, 1, SessionEventTypes.TurnStart, LosslessJson.Snapshot(new TurnStartData(1), "t0"))]);
        await tornWriter.CloseAsync();
        var tornFile = Directory.GetFiles(_tempDir, "sess-torn-nl-*.jsonl").Single();
        await File.AppendAllTextAsync(tornFile, "{broken-final-line\n");

        await using var tornHandle = await persist2.OpenAsync("sess-torn-nl", SessionAccess.Read);
        var tornRead = await tornHandle.ReadAsync();
        Assert.True(tornRead.HasTornTail);
        Assert.Single(tornRead.Events);
    }

    [Fact]
    public async Task Persistence_BackgroundWriteFailure_PausesAutoFlushAndRetainsOrderUntilExplicitFlush()
    {
        var root = new HarnessContext();
        await using var _rootScope = root.Fiber;
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, BatchWindowMs: 15)).AwaitAsync();

        var store = root.Get(SessionKeys.Sessions);
        var persist = root.Get(PersistenceKeys.SessionPersistence);

        var session = store.Create("sess-retry");
        var firstFailureObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var faulty = new FaultInjectingHandle(session.Header, () => firstFailureObserved.TrySetResult());
        persist.AttachLiveWriter(faulty);

        session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        await firstFailureObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(60);

        // Append while paused on failure; automatic background writes must stay paused.
        session.Append(SessionEventTypes.StepStart, new StepStartData(1, 1));
        await Task.Delay(80);
        Assert.Equal(1, faulty.AppendAttempts);
        Assert.Empty(faulty.Written);

        // Explicit flush retries and surfaces error loudly while still failing.
        await Assert.ThrowsAsync<IOException>(() => store.FlushAsync(session));
        Assert.Equal(2, faulty.AppendAttempts);
        Assert.Empty(faulty.Written);

        // Append another event, clear fault, and explicitly flush -> all 3 arrive in exact seq order.
        session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("stop")));
        faulty.ShouldFail = false;

        await store.FlushAsync(session);
        Assert.Equal([0, 1, 2], faulty.Written.Select(e => e.Seq).ToArray());
    }

    [Fact]
    public async Task Persistence_ShutdownAndDisposed_DrainsQueuedEventsWithoutDropAndReleasesOwnership()
    {
        // Part A: SessionStore.DisposeSession followed immediately by OpenAsync(..., Write) awaits close task cleanly.
        var root1 = new HarnessContext();
        await using (root1.Fiber)
        {
            await root1.Plugin(new SessionStorePlugin()).AwaitAsync();
            await root1.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, BatchWindowMs: 250)).AwaitAsync();

            var store1 = root1.Get(SessionKeys.Sessions);
            var persist1 = root1.Get(PersistenceKeys.SessionPersistence);

            var s1 = store1.Create("sess-dispose-race");
            var h1 = await persist1.CreateAsync(s1.Header);
            persist1.AttachLiveWriter(h1);

            s1.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
            s1.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("stop")));

            Assert.True(store1.DisposeSession("sess-dispose-race"));

            // Immediately reopen without waiting; must not throw SessionAlreadyOwnedException and must see drained events.
            await using var reopened = await persist1.OpenAsync("sess-dispose-race", SessionAccess.Write);
            var read = await reopened.ReadAsync();
            Assert.Equal([0, 1], read.Events.Select(e => e.Seq).ToArray());
        }

        // Part B: Root DisposeAsync drains queued events with long batch window without dropping batches.
        var root2 = new HarnessContext();
        await root2.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root2.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, BatchWindowMs: 500)).AwaitAsync();

        var store2 = root2.Get(SessionKeys.Sessions);
        var persist2 = root2.Get(PersistenceKeys.SessionPersistence);

        var s2 = store2.Create("sess-shutdown-drain");
        var h2 = await persist2.CreateAsync(s2.Header);
        persist2.AttachLiveWriter(h2);

        for (var i = 0; i < 5; i++)
            s2.Append(SessionEventTypes.TurnStart, new TurnStartData(i + 1));

        await root2.Fiber.DisposeAsync();

        var root3 = new HarnessContext();
        await using var _root3Scope = root3.Fiber;
        await root3.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root3.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir)).AwaitAsync();
        var persist3 = root3.Get(PersistenceKeys.SessionPersistence);

        await using var reader3 = await persist3.OpenAsync("sess-shutdown-drain", SessionAccess.Read);
        var read3 = await reader3.ReadAsync();
        Assert.Equal([0, 1, 2, 3, 4], read3.Events.Select(e => e.Seq).ToArray());
    }

    [Fact]
    public async Task Persistence_ConcurrentFlushAndCloseOrDispose_DrainsWithoutDropOrPrematureFlushReturn()
    {
        // Part A: Concurrent Close (via DisposeSession -> DetachAndDrain) + FlushAsync must not complete FlushAsync before pending events hit disk.
        var root1 = new HarnessContext();
        await root1.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root1.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, BatchWindowMs: 5)).AwaitAsync();

        var store1 = root1.Get(SessionKeys.Sessions);
        var persist1 = root1.Get(PersistenceKeys.SessionPersistence);

        var s1 = store1.Create("sess-concurrent-flush-close");
        var appendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAppend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingHandle = new BlockingAppendHandle(s1.Header, appendEntered, releaseAppend);
        persist1.AttachLiveWriter(blockingHandle);

        s1.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        await appendEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Enqueue a second event while AppendAsync #1 is paused, then trigger DetachAndDrain via DisposeSession.
        s1.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("stop")));
        Assert.True(store1.DisposeSession("sess-concurrent-flush-close"));

        // FlushAsync while StopAndDrainAsync is blocked must wait until all events reach the handle.
        var flushTask = persist1.FlushAsync();
        await Task.Delay(30);
        Assert.False(flushTask.IsCompleted);

        releaseAppend.TrySetResult();
        await flushTask.WaitAsync(TimeSpan.FromSeconds(3));
        await root1.Fiber.DisposeAsync();

        Assert.Equal([0, 1], blockingHandle.Written.Select(e => e.Seq).ToArray());
        Assert.False(blockingHandle.ClosedDuringAppend);

        // Part B: OperationCanceledException inside AppendAsync retains batch in FailedRetryBuffer instead of dropping it.
        var root2 = new HarnessContext();
        await using var _root2Scope = root2.Fiber;
        await root2.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root2.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, BatchWindowMs: 5)).AwaitAsync();

        var store2 = root2.Get(SessionKeys.Sessions);
        var persist2 = root2.Get(PersistenceKeys.SessionPersistence);
        var s2 = store2.Create("sess-cancel-retain");
        var cancelObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelHandle = new CancelOnceHandle(s2.Header, () => cancelObserved.TrySetResult());
        persist2.AttachLiveWriter(cancelHandle);

        s2.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        await cancelObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(30);

        cancelHandle.ShouldCancel = false;
        await store2.FlushAsync(s2);
        Assert.Equal([0], cancelHandle.Written.Select(e => e.Seq).ToArray());
    }

    [Fact]
    public async Task Persistence_ReadAsync_OnDeletedMaterializedEmptyLog_ThrowsCorruption()
    {
        var root = new HarnessContext();
        await using var _rootScope = root.Fiber;
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, JsonlCompressionMode.None)).AwaitAsync();

        var persist = root.Get(PersistenceKeys.SessionPersistence);
        await using var writer = await persist.CreateAsync(new SessionHeader("sess-deleted-mat", "/"));
        await writer.FlushAsync(); // Materialized with 0 events (_maxObservedCount == 0, _materialized == true).

        var logFile = Directory.GetFiles(_tempDir, "sess-deleted-mat-*.jsonl").Single();
        File.Delete(logFile);

        await Assert.ThrowsAsync<SessionPersistenceCorruptionException>(() => writer.ReadAsync());
    }

    private sealed class BlockingAppendHandle(
        SessionHeader header,
        TaskCompletionSource firstAppendEntered,
        TaskCompletionSource releaseFirstAppend) : ISessionHandle
    {
        private readonly Lock _gate = new();
        private int _appendCalls;
        private int _inFlightAppends;
        private volatile bool _closed;

        public List<SessionEvent> Written { get; } = [];
        public bool ClosedDuringAppend { get; private set; }
        public string Id => header.SessionId;
        public SessionHeader Header => header;
        public int InheritedEventCount => 0;
        public SessionAccess Access => SessionAccess.Write;

        public Task<SessionReadResult> ReadAsync(int offset = 0, int? length = null, CancellationToken ct = default) =>
            Task.FromResult(new SessionReadResult([], false, 0));

        public async Task AppendAsync(IReadOnlyList<SessionEvent> events, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _inFlightAppends);
            try
            {
                if (_closed) ClosedDuringAppend = true;
                if (Interlocked.Increment(ref _appendCalls) == 1)
                {
                    firstAppendEntered.TrySetResult();
                    await releaseFirstAppend.Task.WaitAsync(ct).ConfigureAwait(false);
                }

                if (_closed) ClosedDuringAppend = true;
                lock (_gate) { Written.AddRange(events); }
            }
            finally
            {
                Interlocked.Decrement(ref _inFlightAppends);
            }
        }

        public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask CloseAsync()
        {
            if (Volatile.Read(ref _inFlightAppends) > 0)
                ClosedDuringAppend = true;
            _closed = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => CloseAsync();
    }

    private sealed class CancelOnceHandle(SessionHeader header, Action onCanceled) : ISessionHandle
    {
        private readonly Lock _gate = new();
        public bool ShouldCancel { get; set; } = true;
        public List<SessionEvent> Written { get; } = [];

        public string Id => header.SessionId;
        public SessionHeader Header => header;
        public int InheritedEventCount => 0;
        public SessionAccess Access => SessionAccess.Write;

        public Task<SessionReadResult> ReadAsync(int offset = 0, int? length = null, CancellationToken ct = default) =>
            Task.FromResult(new SessionReadResult([], false, 0));

        public Task AppendAsync(IReadOnlyList<SessionEvent> events, CancellationToken ct = default)
        {
            if (ShouldCancel)
            {
                onCanceled();
                throw new OperationCanceledException("Simulated cancellation during write.");
            }
            lock (_gate) { Written.AddRange(events); }
            return Task.CompletedTask;
        }

        public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask CloseAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FaultInjectingHandle(SessionHeader header, Action onFailedAttempt) : ISessionHandle
    {
        private readonly Lock _gate = new();
        private int _attempts;

        public bool ShouldFail { get; set; } = true;
        public List<SessionEvent> Written { get; } = [];
        public int AppendAttempts => Volatile.Read(ref _attempts);

        public string Id => header.SessionId;
        public SessionHeader Header => header;
        public int InheritedEventCount => 0;
        public SessionAccess Access => SessionAccess.Write;

        public Task<SessionReadResult> ReadAsync(int offset = 0, int? length = null, CancellationToken ct = default) =>
            Task.FromResult(new SessionReadResult([], false, 0));

        public Task AppendAsync(IReadOnlyList<SessionEvent> events, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _attempts);
            if (ShouldFail)
            {
                onFailedAttempt();
                throw new IOException("Simulated disk write failure.");
            }

            lock (_gate)
            {
                Written.AddRange(events);
            }
            return Task.CompletedTask;
        }

        public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask CloseAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
