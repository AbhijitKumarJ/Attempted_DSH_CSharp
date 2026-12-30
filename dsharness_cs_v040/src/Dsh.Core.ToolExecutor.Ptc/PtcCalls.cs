using System.Collections.Concurrent;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Ptc.Runtime;
using Dsh.Sandbox.Policy;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Core.ToolExecutor.Ptc;

/// <summary>
/// Tracks in-flight <c>run_code</c> executions per session, aborts active runs when the
/// sandbox mode changes mid-program, serializes host resets, and drains all active runs on unload.
/// </summary>
public sealed class PtcCalls : IAsyncDisposable
{
    private sealed class ActiveCall(SandboxMode? mode, CancellationTokenSource cts)
    {
        public SandboxMode? Mode { get; } = mode;
        public CancellationTokenSource Cts { get; } = cts;
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ConcurrentDictionary<string, HashSet<ActiveCall>> _callsBySession = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _resetsBySession = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private volatile bool _disposed;

    public PtcCalls(HarnessContext ctx)
    {
        ctx.On<(SessionModel Session, SessionEvent Event)>(
            SessionKeys.Event,
            payload =>
            {
                if (string.Equals(payload.Event.Type, SandboxEventTypes.ModeChanged, StringComparison.Ordinal))
                {
                    var data = LosslessJson.Deserialize<SandboxModeEventData>(payload.Event.Data);
                    var newMode = SandboxModeParser.Parse(data.Mode);

                    lock (_gate)
                    {
                        if (_callsBySession.TryGetValue(payload.Session.Id, out var set))
                        {
                            foreach (var call in set)
                            {
                                if (call.Mode is not null && call.Mode != newMode)
                                    TryCancel(call.Cts);
                            }
                        }
                    }
                }
            },
            new EventOptions(Global: true));

        ctx.Effect(async () => await DisposeAsync().ConfigureAwait(false), "dispose-ptc-calls");
    }

    public async ValueTask<T> RunTrackedAsync<T>(
        string? sessionId,
        SandboxMode? enforcedMode,
        CancellationToken callerToken,
        Func<CancellationToken, ValueTask<T>> body)
    {
        if (_disposed)
            throw new HarnessException("PTC tool executor has been disposed.", PtcErrorCodes.CodeRunFailed);

        if (sessionId is not null && _resetsBySession.TryGetValue(sessionId, out var pendingReset))
            await pendingReset.ConfigureAwait(false);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        var entry = new ActiveCall(enforcedMode, linkedCts);
        var key = sessionId ?? "__unowned__";

        lock (_gate)
        {
            if (_disposed)
                throw new HarnessException("PTC tool executor has been disposed.", PtcErrorCodes.CodeRunFailed);

            if (!_callsBySession.TryGetValue(key, out var set))
            {
                set = [];
                _callsBySession[key] = set;
            }
            set.Add(entry);
        }

        try
        {
            return await body(linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (_callsBySession.TryGetValue(key, out var set))
                {
                    set.Remove(entry);
                    if (set.Count == 0) _callsBySession.TryRemove(key, out _);
                }
            }
            entry.Done.TrySetResult();
        }
    }

    public async ValueTask ResetSessionAsync(string sessionId, object stateOwner, IPtcRuntime runtime)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _resetsBySession[sessionId] = tcs.Task;

        try
        {
            List<Task> inflight;
            lock (_gate)
            {
                inflight = [];
                if (_callsBySession.TryGetValue(sessionId, out var set))
                {
                    foreach (var call in set)
                    {
                        TryCancel(call.Cts);
                        inflight.Add(call.Done.Task);
                    }
                }
            }

            if (inflight.Count > 0)
                await Task.WhenAll(inflight).ConfigureAwait(false);

            try
            {
                await runtime.ReleaseAsync(stateOwner).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                throw new HarnessException($"Failed to release retained PTC environment: {ex.Message}", PtcErrorCodes.CodeResetFailed, ex);
            }
        }
        finally
        {
            _resetsBySession.TryRemove(sessionId, out _);
            tcs.TrySetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        List<Task> pending = [];

        lock (_gate)
        {
            foreach (var set in _callsBySession.Values)
            {
                foreach (var call in set)
                {
                    TryCancel(call.Cts);
                    pending.Add(call.Done.Task);
                }
            }
        }

        pending.AddRange(_resetsBySession.Values);
        if (pending.Count > 0)
            await Task.WhenAll(pending).ConfigureAwait(false);
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
