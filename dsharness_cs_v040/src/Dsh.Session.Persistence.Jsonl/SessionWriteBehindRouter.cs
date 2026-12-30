using System.Collections.Concurrent;
using System.Threading.Channels;
using Dsh.Core.Session;
using Dsh.Session.Persistence;

namespace Dsh.Session.Persistence.Jsonl;

public sealed class SessionWriteBehindRouter(TimeSpan batchWindow, int channelCapacity = 4096) : IAsyncDisposable
{
    private sealed class WriterLane
    {
        public ISessionHandle Handle { get; }
        public Channel<SessionEvent> Channel { get; }
        public List<SessionEvent> FailedRetryBuffer { get; } = [];
        public Task WorkerTask { get; }
        public SemaphoreSlim FlushGate { get; } = new(1, 1);

        private readonly CancellationTokenSource _stopCts = new();
        private readonly TimeSpan _window;
        private volatile bool _pausedOnFailure;
        private Exception? _lastBackgroundError;
        private TaskCompletionSource? _wakeFlushTcs;
        private readonly Lock _stateLock = new();

        public WriterLane(ISessionHandle handle, TimeSpan window, int capacity)
        {
            Handle = handle;
            _window = window;
            Channel = System.Threading.Channels.Channel.CreateBounded<SessionEvent>(new BoundedChannelOptions(capacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
            WorkerTask = Task.Run(RunLoopAsync);
        }

        public void Enqueue(SessionEvent ev)
        {
            try
            {
                // Synchronous non-blocking fast path; falls back to blocking write only if channel hits capacity.
                if (!Channel.Writer.TryWrite(ev))
                    Channel.Writer.WriteAsync(ev).AsTask().GetAwaiter().GetResult();
            }
            catch (ChannelClosedException)
            {
                // Concurrent detach/dispose completed the channel after RouteEvent looked up the lane.
            }
        }

        public async Task DrainAndFlushAsync(CancellationToken ct)
        {
            // Cancel any open batching wait immediately.
            SignalImmediateFlush();

            await FlushGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Drain every queued event + any retained failed batch in exact seq order.
                var batch = CollectAllPending();
                if (batch.Count > 0)
                {
                    try
                    {
                        await Handle.AppendAsync(batch, ct).ConfigureAwait(false);
                        lock (_stateLock)
                        {
                            FailedRetryBuffer.Clear();
                            _pausedOnFailure = false;
                            _lastBackgroundError = null;
                        }
                    }
                    catch (Exception ex)
                    {
                        lock (_stateLock)
                        {
                            // Retain failed events in order for the next explicit retry.
                            FailedRetryBuffer.Clear();
                            FailedRetryBuffer.AddRange(batch);
                            _pausedOnFailure = true;
                            _lastBackgroundError = ex;
                        }
                        throw;
                    }
                }
                else
                {
                    Exception? lingering;
                    lock (_stateLock) { lingering = _lastBackgroundError; }
                    if (lingering is not null) throw lingering;
                }
            }
            finally
            {
                FlushGate.Release();
            }
        }

        public async Task StopAndDrainAsync()
        {
            Channel.Writer.TryComplete();
            SignalImmediateFlush();
            await _stopCts.CancelAsync().ConfigureAwait(false);

            try { await WorkerTask.ConfigureAwait(false); } catch { /* handled on final drain */ }

            try
            {
                await DrainAndFlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _stopCts.Dispose();
            }
        }

        public async Task DiscardAsync()
        {
            Channel.Writer.TryComplete();
            SignalImmediateFlush();
            await _stopCts.CancelAsync().ConfigureAwait(false);
            try { await WorkerTask.ConfigureAwait(false); } catch { /* discarded */ }
            _stopCts.Dispose();
        }

        private async Task RunLoopAsync()
        {
            var reader = Channel.Reader;
            try
            {
                while (await reader.WaitToReadAsync(_stopCts.Token).ConfigureAwait(false))
                {
                    if (_pausedOnFailure)
                    {
                        await Task.Delay(50, _stopCts.Token).ConfigureAwait(false);
                        continue;
                    }

                    // Fixed batching window from the FIRST arriving event (not reset by subsequent events).
                    if (_window > TimeSpan.Zero)
                    {
                        var wakeTask = ArmWakeSignal();
                        var delayTask = Task.Delay(_window, _stopCts.Token);
                        await Task.WhenAny(delayTask, wakeTask).ConfigureAwait(false);
                    }

                    await FlushGate.WaitAsync(_stopCts.Token).ConfigureAwait(false);
                    try
                    {
                        if (_pausedOnFailure) continue;
                        var batch = CollectAllPending();
                        if (batch.Count == 0) continue;

                        try
                        {
                            // Zero-drop shutdown: once dequeued from Channel, finish writing without _stopCts abort.
                            await Handle.AppendAsync(batch, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            lock (_stateLock)
                            {
                                FailedRetryBuffer.Clear();
                                FailedRetryBuffer.AddRange(batch);
                                _pausedOnFailure = true;
                                _lastBackgroundError = ex;
                            }
                        }
                    }
                    finally
                    {
                        FlushGate.Release();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown; StopAndDrainAsync flushes the remainder.
            }
        }

        private List<SessionEvent> CollectAllPending()
        {
            var batch = new List<SessionEvent>();
            lock (_stateLock)
            {
                if (FailedRetryBuffer.Count > 0)
                    batch.AddRange(FailedRetryBuffer);
            }

            while (Channel.Reader.TryRead(out var ev))
                batch.Add(ev);

            return batch;
        }

        private Task ArmWakeSignal()
        {
            lock (_stateLock)
            {
                _wakeFlushTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _wakeFlushTcs.Task;
            }
        }

        private void SignalImmediateFlush()
        {
            TaskCompletionSource? tcs;
            lock (_stateLock)
            {
                tcs = _wakeFlushTcs;
                _wakeFlushTcs = null;
            }
            tcs?.TrySetResult();
        }
    }

    private readonly ConcurrentDictionary<string, WriterLane> _lanes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _drainingLanes = new(StringComparer.Ordinal);
    private readonly Lock _transitionLock = new();

    public void Attach(ISessionHandle writeHandle)
    {
        if (writeHandle.Access != SessionAccess.Write)
            throw new SessionReadOnlyException(writeHandle.Id);

        lock (_transitionLock)
        {
            if (_lanes.ContainsKey(writeHandle.Id))
                throw new SessionAlreadyOwnedException(writeHandle.Id);

            var lane = new WriterLane(writeHandle, batchWindow, channelCapacity);
            if (!_lanes.TryAdd(writeHandle.Id, lane))
            {
                _ = lane.DiscardAsync();
                throw new SessionAlreadyOwnedException(writeHandle.Id);
            }
        }
    }

    public bool TryGetHandle(string sessionId, out ISessionHandle handle)
    {
        if (_lanes.TryGetValue(sessionId, out var lane))
        {
            handle = lane.Handle;
            return true;
        }
        handle = null!;
        return false;
    }

    public IReadOnlyList<ISessionHandle> GetAttachedHandles() =>
        _lanes.Values.Select(l => l.Handle).ToArray();

    public void RouteEvent(string sessionId, SessionEvent ev)
    {
        if (_lanes.TryGetValue(sessionId, out var lane))
            lane.Enqueue(ev);
    }

    public async Task DrainAsync(string sessionId, CancellationToken ct)
    {
        WriterLane? lane;
        Task? activeDrain;
        lock (_transitionLock)
        {
            _lanes.TryGetValue(sessionId, out lane);
            _drainingLanes.TryGetValue(sessionId, out activeDrain);
        }

        if (lane is not null)
            await lane.DrainAndFlushAsync(ct).ConfigureAwait(false);

        if (activeDrain is not null)
        {
            await activeDrain.WaitAsync(ct).ConfigureAwait(false);
            return;
        }

        Task? postDrain;
        lock (_transitionLock)
        {
            _drainingLanes.TryGetValue(sessionId, out postDrain);
        }
        if (postDrain is not null)
            await postDrain.WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task AwaitActiveDrainsAsync(CancellationToken ct)
    {
        Task[] activeDrains;
        lock (_transitionLock)
        {
            activeDrains = _drainingLanes.Values.ToArray();
        }
        if (activeDrains.Length > 0)
            await Task.WhenAll(activeDrains).WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task DetachAndDrainAsync(string sessionId)
    {
        Task drainTask;
        lock (_transitionLock)
        {
            if (_lanes.TryGetValue(sessionId, out var lane))
            {
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _drainingLanes[sessionId] = tcs.Task;
                _lanes.TryRemove(sessionId, out _);
                drainTask = RunTrackedDrainAsync(sessionId, lane, tcs);
            }
            else if (_drainingLanes.TryGetValue(sessionId, out var activeDrain))
            {
                drainTask = activeDrain;
            }
            else
            {
                return;
            }
        }

        await drainTask.ConfigureAwait(false);
    }

    private async Task RunTrackedDrainAsync(string sessionId, WriterLane lane, TaskCompletionSource tcs)
    {
        try
        {
            await lane.StopAndDrainAsync().ConfigureAwait(false);
            tcs.TrySetResult();
        }
        catch (Exception ex)
        {
            tcs.TrySetException(ex);
            throw;
        }
        finally
        {
            lock (_transitionLock)
            {
                _drainingLanes.TryRemove(new KeyValuePair<string, Task>(sessionId, tcs.Task));
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        string[] ids;
        Task[] activeDrains;
        lock (_transitionLock)
        {
            ids = _lanes.Keys.ToArray();
            activeDrains = _drainingLanes.Values.ToArray();
        }

        foreach (var id in ids)
        {
            try
            {
                await DetachAndDrainAsync(id).ConfigureAwait(false);
            }
            catch
            {
                // Best effort drain across all lanes on teardown.
            }
        }

        if (activeDrains.Length > 0)
        {
            try
            {
                await Task.WhenAll(activeDrains).ConfigureAwait(false);
            }
            catch
            {
                // Best effort drain across all active drains on teardown.
            }
        }
    }
}
