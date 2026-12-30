using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Commands;
using Dsh.Core.Session;
using Dsh.Goal;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;

namespace Dsh.Sdk.Server;

/// <summary>
/// Observes one native command's SDK completion lifecycle from invocation through
/// quiescence, delegating multi-round /goal tracking to <see cref="GoalQueryObserver"/>.
/// </summary>
internal sealed class SdkQueryActivity : IAsyncDisposable
{
    private readonly HarnessContext _ctx;
    private readonly IAgent _agent;
    private readonly IJsonRpcTransportPeer _transport;
    private readonly Func<bool> _ownsInvocation;
    private readonly Action<SdkQueryActivity> _onClose;
    private readonly List<EffectHandle> _subs = [];
    private readonly CancellationTokenRegistration _lifetimeReg;
    private readonly Lock _gate = new();
    private Task? _cleanup;

    private string? _commandId;
    private CommandExecution? _execution;
    private bool _hasUserInput;
    private bool _startedActivity;
    private GoalQueryObserver? _goalObserver;
    private string _lastAssistantText = string.Empty;
    private string _lastTurnReason = "completed";
    private bool _closed;

    public SdkQueryActivity(
        HarnessContext ctx,
        IAgent agent,
        IJsonRpcTransportPeer transport,
        Func<bool> ownsInvocation,
        CancellationToken lifetimeToken,
        Action<SdkQueryActivity> onClose)
    {
        _ctx = ctx;
        _agent = agent;
        _transport = transport;
        _ownsInvocation = ownsInvocation;
        _onClose = onClose;

        _subs.Add(ctx.On(SessionKeys.Event, pair =>
        {
            if (!ReferenceEquals(pair.Session, _agent.Session)) return;
            OnSessionEvent(pair.Event);
        }, new EventOptions(Global: true)));

        _subs.Add(ctx.On(AgentKeys.Status, payload =>
        {
            if (!ReferenceEquals(payload.Agent, _agent)) return;
            if (payload.Status == AgentStatus.Idle)
                TryFinishNonGoalActivity();
        }, new EventOptions(Global: true)));

        _subs.Add(ctx.On(AgentKeys.Error, payload =>
        {
            if (!ReferenceEquals(payload.Agent, _agent)) return;
            lock (_gate)
            {
                if (!_closed && _goalObserver is null)
                    _lastTurnReason = "error";
            }
        }, new EventOptions(Global: true)));

        _subs.Add(ctx.On(AgentKeys.Disposed, payload =>
        {
            if (!ReferenceEquals(payload.Agent, _agent)) return;
            if (_goalObserver is null)
                Finish("error", "The Session Agent was disposed before the input finished.");
        }, new EventOptions(Global: true)));

        _lifetimeReg = lifetimeToken.Register(() => _ = DisposeAsync());
    }

    public void CompleteInvocation(CommandExecution execution, bool startedActivity)
    {
        var emitImmediateStateOnly = false;
        var immediateReason = "completed";
        var immediateText = string.Empty;

        lock (_gate)
        {
            if (_closed) return;

            _execution = execution;
            _commandId ??= execution.CommandId;
            _startedActivity = startedActivity;

            if (_goalObserver is not null)
                return;

            if (!_hasUserInput && !_startedActivity)
            {
                emitImmediateStateOnly = true;
                immediateReason = execution.Result.Kind == "success" ? "completed" : "error";
                immediateText = execution.Result.Text ?? string.Empty;
            }
        }

        if (emitImmediateStateOnly)
        {
            Finish(immediateReason, immediateText);
            return;
        }

        TryFinishNonGoalActivity();
    }

    public void NotifyGoalServiceUnloaded()
    {
        GoalQueryObserver? observer;
        lock (_gate) { observer = _goalObserver; }
        observer?.NotifyGoalServiceUnloaded();
    }

    private void OnSessionEvent(SessionEvent ev)
    {
        GoalQueryObserver? newlyAttached = null;

        lock (_gate)
        {
            if (_closed) return;

            var own = _execution is null && _ownsInvocation();

            if (own && ev.Type == CommandEventTypes.Run)
            {
                if (ev.Data.TryGetProperty("commandId", out var idProp) && idProp.GetString() is { Length: > 0 } id)
                    _commandId ??= id;
            }
            else if (ev.Type == SessionEventTypes.UserMessage)
            {
                // User messages are appended by the agent's driver, outside this
                // invocation's AsyncLocal flow, so do not gate on `own`.
                if (_execution is not null && HasUserMessageSource(ev.Data))
                    _hasUserInput = true;
            }
            else if (own && ev.Type == GoalEventTypes.Change && _goalObserver is null)
            {
                if (ev.Data.TryGetProperty("operation", out var opProp)
                    && opProp.GetString() is GoalOperations.Create or GoalOperations.Resume)
                {
                    var meta = LosslessJson.Deserialize<GoalSnapshotChangeMeta>(ev.Data);
                    // Attach synchronously inside the event handler so a fast model turn or
                    // immediate clear cannot slip between command settlement and attachment.
                    _goalObserver = new GoalQueryObserver(_ctx, _agent, meta.Goal.Id);
                    newlyAttached = _goalObserver;
                }
            }

            if (_goalObserver is null && (_hasUserInput || _startedActivity))
            {
                if (ev.Type == SessionEventTypes.AssistantMessage)
                {
                    var data = LosslessJson.Deserialize<AssistantMessageEventData>(ev.Data);
                    var text = string.Join("", data.Message.Content.OfType<TextBlock>().Select(b => b.Text));
                    if (text.Length > 0)
                        _lastAssistantText = text;
                }
                else if (ev.Type == SessionEventTypes.TurnEnd)
                {
                    var end = LosslessJson.Deserialize<TurnEndData>(ev.Data);
                    _lastTurnReason = end.Reason.Kind;
                }
            }
        }

        if (newlyAttached is not null)
        {
            _ = BridgeGoalObserverAsync(newlyAttached);
            return;
        }

        if (ev.Type == SessionEventTypes.TurnEnd)
            TryFinishNonGoalActivity();
    }

    private async Task BridgeGoalObserverAsync(GoalQueryObserver observer)
    {
        try
        {
            var completion = await observer.Completion.ConfigureAwait(false);
            Finish(completion.FinishReason, completion.FinalResponse);
        }
        catch (OperationCanceledException)
        {
            // Server shutdown or invocation abort cancelled observation silently.
        }
        catch (Exception ex)
        {
            Finish("error", ex.Message);
        }
    }

    private void TryFinishNonGoalActivity()
    {
        string? reason;
        string text;

        lock (_gate)
        {
            if (_closed || _execution is null || _goalObserver is not null)
                return;
            if (!_hasUserInput && !_startedActivity)
                return;
            if (_agent.Status != AgentStatus.Idle)
                return;

            reason = _lastTurnReason;
            text = _lastAssistantText;
        }

        Finish(reason!, text);
    }

    private void Finish(string finishReason, string finalResponse)
    {
        string? commandId;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            commandId = _commandId ?? _execution?.CommandId;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(commandId))
            {
                _transport.Notify(
                    SdkMethods.SessionQueryCompleted,
                    new SessionQueryCompletedNotification(
                        SessionId: _agent.Id,
                        CommandId: commandId,
                        FinalResponse: finalResponse,
                        FinishReason: finishReason));
            }
        }
        finally
        {
            _ = StartCleanup();
        }
    }

    private Task StartCleanup()
    {
        lock (_gate)
            return _cleanup ??= CleanupResourcesAsync().AsTask();
    }

    public async ValueTask DisposeAsync()
    {
        Task cleanup;
        lock (_gate)
        {
            _closed = true;
        }
        cleanup = StartCleanup();
        await cleanup.ConfigureAwait(false);
    }

    private async ValueTask CleanupResourcesAsync()
    {
        _onClose(this);
        await _lifetimeReg.DisposeAsync().ConfigureAwait(false);

        GoalQueryObserver? observer;
        lock (_gate)
        {
            observer = _goalObserver;
            _goalObserver = null;
        }

        if (observer is not null)
            await observer.DisposeAsync().ConfigureAwait(false);

        for (var i = _subs.Count - 1; i >= 0; i--)
            await _subs[i].DisposeAsync().ConfigureAwait(false);
        _subs.Clear();
    }

    private static bool HasUserMessageSource(JsonElement data)
    {
        var obj = data.TryGetProperty("message", out var nested) && nested.ValueKind == JsonValueKind.Object
            ? nested
            : data;

        if (!obj.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.Object)
            return false;

        return source.TryGetProperty("kind", out var kind)
            && kind.ValueKind == JsonValueKind.String
            && kind.GetString() is "user" or "sdk";
    }
}
