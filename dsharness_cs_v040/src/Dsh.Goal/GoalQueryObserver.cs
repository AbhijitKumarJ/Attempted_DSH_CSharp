using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Goal;

public sealed record GoalQueryCompletion(
    string FinishReason,
    string FinalResponse);

/// <summary>
/// Multi-round SDK query completion tracker. Latches the first durable goal termination and
/// waits for the model's closing wrap-up turn to reach idle before settling.
/// </summary>
public sealed class GoalQueryObserver : IAsyncDisposable
{
    private readonly HarnessContext _ctx;
    private readonly IAgent _agent;
    private readonly string _goalId;
    private readonly TaskCompletionSource<GoalQueryCompletion> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<EffectHandle> _subs = [];
    private readonly Lock _gate = new();

    private string? _firstGoalOutcome;
    private string _lastTurnReason = "completed";
    private string _lastAssistantText = string.Empty;
    private bool _closed;

    public GoalQueryObserver(HarnessContext ctx, IAgent agent, string goalId)
    {
        _ctx = ctx;
        _agent = agent;
        _goalId = goalId;

        _subs.Add(ctx.On(SessionKeys.Event, pair =>
        {
            if (!ReferenceEquals(pair.Session, _agent.Session)) return;
            OnSessionEvent(pair.Event);
        }, new EventOptions(Global: true)));

        _subs.Add(ctx.On(GoalKeys.Changed, payload =>
        {
            if (!ReferenceEquals(payload.Agent, _agent)) return;
            OnGoalChanged(payload.Change);
        }, new EventOptions(Global: true)));

        _subs.Add(ctx.On(GoalKeys.ActivationChanged, payload =>
        {
            if (!string.Equals(payload.SessionId, _agent.Id, StringComparison.Ordinal)) return;
            OnActivationChanged(payload.Goal);
        }, new EventOptions(Global: true)));

        _subs.Add(ctx.On(AgentKeys.Status, payload =>
        {
            if (!ReferenceEquals(payload.Agent, _agent)) return;
            if (payload.Status == AgentStatus.Idle)
                _ = CheckWhenIdleAsync();
        }, new EventOptions(Global: true)));

        _subs.Add(ctx.On(AgentKeys.Error, payload =>
        {
            if (!ReferenceEquals(payload.Agent, _agent)) return;
            lock (_gate)
            {
                if (!_closed)
                    _lastTurnReason = "error";
            }
        }, new EventOptions(Global: true)));

        _subs.Add(ctx.On(AgentKeys.Disposed, payload =>
        {
            if (!ReferenceEquals(payload.Agent, _agent)) return;
            Finish("error", "The Session Agent was disposed before the input finished.");
        }, new EventOptions(Global: true)));
    }

    public Task<GoalQueryCompletion> Completion => _tcs.Task;

    public void NotifyGoalServiceUnloaded() =>
        Finish("error", "The goal service was unloaded before the goal finished.");

    private void OnSessionEvent(SessionEvent ev)
    {
        lock (_gate)
        {
            if (_closed) return;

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
                _ = CheckWhenIdleAsync();
            }
        }
    }

    private void OnGoalChanged(GoalChanged change)
    {
        lock (_gate)
        {
            if (_closed) return;

            if (_firstGoalOutcome is null)
            {
                if (change.Operation == GoalOperations.Clear && change.Cleared?.Id == _goalId)
                {
                    _firstGoalOutcome = "aborted";
                }
                else if (change.Current is { Goal.Id: var id } && id == _goalId)
                {
                    _firstGoalOutcome = change.Current.Goal.Phase switch
                    {
                        GoalPhases.Complete => "completed",
                        GoalPhases.Paused => "aborted",
                        GoalPhases.Blocked => "error",
                        GoalPhases.Active when change.Current.Activation == GoalActivations.Disarmed => "error",
                        _ => null
                    };
                }
            }

            if (_firstGoalOutcome is not null)
                _ = CheckWhenIdleAsync();
        }
    }

    private void OnActivationChanged(GoalView? goal)
    {
        if (goal is null || goal.Goal.Id != _goalId || goal.Activation != GoalActivations.Disarmed)
            return;

        // Terminal mutations also disarm before their durable event arrives; only a
        // still-active goal being disarmed needs a failure latch here.
        string? currentPhase;
        try
        {
            currentPhase = _ctx.TryGet(GoalKeys.Goals, out var goals)
                ? goals.Get(_agent)?.Goal.Phase
                : goal.Goal.Phase;
        }
        catch
        {
            // The agent may no longer be the registry's live instance during unload/disposal.
            currentPhase = goal.Goal.Phase;
        }

        if (!string.Equals(currentPhase, GoalPhases.Active, StringComparison.Ordinal))
            return;

        lock (_gate)
        {
            if (_closed) return;
            _firstGoalOutcome ??= "error";
        }

        _ = CheckWhenIdleAsync();
    }

    private async Task CheckWhenIdleAsync()
    {
        await _agent.WhenIdleAsync().ConfigureAwait(false);

        string? reasonToFinish;
        string responseText;

        lock (_gate)
        {
            if (_closed || _firstGoalOutcome is null || _agent.Status != AgentStatus.Idle)
                return;

            reasonToFinish = _firstGoalOutcome == "completed" ? _lastTurnReason : _firstGoalOutcome;
            responseText = _lastAssistantText;
        }

        Finish(reasonToFinish, responseText);
    }

    private void Finish(string finishReason, string finalResponse)
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
        }

        _tcs.TrySetResult(new GoalQueryCompletion(finishReason, finalResponse));
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_closed)
            {
                _closed = true;
                _tcs.TrySetCanceled();
            }
        }

        for (var i = _subs.Count - 1; i >= 0; i--)
            await _subs[i].DisposeAsync().ConfigureAwait(false);
        _subs.Clear();
    }
}
