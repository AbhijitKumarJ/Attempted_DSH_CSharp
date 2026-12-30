using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Goal;

public sealed class GoalRoundDriverPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-goal-round-driver";
    public IReadOnlyList<string> Inject => [SessionKeys.Sessions.Name, AgentKeys.Agents.Name, GoalKeys.Goals.Name];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var driver = new GoalRoundDriver(ctx);
        ctx.Effect(() => driver.DisposeAsync(), "goal-round-driver");
        return ValueTask.CompletedTask;
    }
}

internal sealed class GoalRoundDriver : IAsyncDisposable
{
    private readonly GoalService _goals;
    private readonly AgentRegistry _agents;
    private readonly SessionStore _sessions;
    private readonly List<EffectHandle> _subs = [];
    private readonly Dictionary<string, SemaphoreSlim> _agentGates = new(StringComparer.Ordinal);
    private readonly Lock _inFlightGate = new();
    private readonly List<Task> _inFlight = [];
    private int _disposed;

    public GoalRoundDriver(HarnessContext ctx)
    {
        _goals = ctx.Get(GoalKeys.Goals);
        _agents = ctx.Get(AgentKeys.Agents);
        _sessions = ctx.Get(SessionKeys.Sessions);

        _subs.Add(ctx.On(GoalKeys.Changed, payload =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (payload.Change.Current is { Goal.Phase: GoalPhases.Active, Activation: GoalActivations.Armed }
                && payload.Change.Operation is GoalOperations.Create or GoalOperations.Resume)
            {
                // A fresh arm invalidates any earlier turn's abnormal outcome.
                ScheduleCheck(payload.Agent, afterTurnEnd: false, turnEndKind: null);
            }
        }, new EventOptions(Global: true)));

        _subs.Add(ctx.On(SessionKeys.Event, pair =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (pair.Event.Type != SessionEventTypes.TurnEnd) return;

            var end = LosslessJson.Deserialize<TurnEndData>(pair.Event.Data);
            if (_agents.Get(pair.Session.Id) is { } agent)
                ScheduleCheck(agent, afterTurnEnd: true, turnEndKind: end.Reason.Kind);
        }, new EventOptions(Global: true)));
    }

    private void ScheduleCheck(IAgent agent, bool afterTurnEnd, string? turnEndKind)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        var task = Task.Run(async () =>
        {
            try { await CheckAndAdvanceAsync(agent, afterTurnEnd, turnEndKind).ConfigureAwait(false); }
            catch (Exception)
            {
                // Detached continuation: all failures are contained so no unobserved exception escapes.
            }
        });

        lock (_inFlightGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _inFlight.Add(task);
        }
        _ = task.ContinueWith(static (t, state) =>
        {
            var self = (GoalRoundDriver)state!;
            lock (self._inFlightGate) self._inFlight.Remove(t);
        }, this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task CheckAndAdvanceAsync(IAgent agent, bool afterTurnEnd, string? turnEndKind)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        SemaphoreSlim? gate = null;
        try
        {
            lock (_inFlightGate)
            {
                if (_disposed != 0) return;
                if (!_agentGates.TryGetValue(agent.Id, out gate))
                    _agentGates[agent.Id] = gate = new SemaphoreSlim(1, 1);
            }

            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                if (!ReferenceEquals(_agents.Get(agent.Id), agent)) return;

                await agent.WhenIdleAsync().ConfigureAwait(false);
                if (Volatile.Read(ref _disposed) != 0) return;

                try { await _sessions.FlushAsync(agent.Session).ConfigureAwait(false); } catch { }

                var view = _goals.Get(agent);
                if (view is null || view.Goal.Phase != GoalPhases.Active || view.Activation != GoalActivations.Armed)
                    return;

                // Only the turn that triggered this check can block the goal. A stale or
                // overwritten per-session "latest turn" must never blame a fresh arm.
                if (afterTurnEnd && turnEndKind is not null)
                {
                    if (turnEndKind == "error")
                    {
                        SafeBlock(agent, view.Goal.ToRef(), new GoalBlockReason(
                            GoalBlockCodes.TurnError,
                            "Goal stopped because the previous round ended with an error."));
                        return;
                    }

                    if (turnEndKind is "aborted" or "cancelled")
                    {
                        SafeBlock(agent, view.Goal.ToRef(), new GoalBlockReason(
                            GoalBlockCodes.TurnAborted,
                            "Goal stopped because the previous round was cancelled."));
                        return;
                    }
                }

                if (view.RoundsStarted >= view.Goal.MaxGoalRounds)
                {
                    SafeBlock(agent, view.Goal.ToRef(), new GoalBlockReason(
                        GoalBlockCodes.RoundLimit,
                        $"Reached maximum goal rounds ({view.RoundsStarted}/{view.Goal.MaxGoalRounds})."));
                    return;
                }

                var nextRound = view.RoundsStarted + 1;
                var msgId = GoalProjection.FormatGoalRoundMessageId(view.Goal.Id, view.Goal.Revision, nextRound);
                var promptText = BuildRoundPrompt(view, nextRound);
                var expectedRef = view.Goal.ToRef();

                // Re-validate immediately before enqueue. A Complete/Clear/Edit that landed
                // after the earlier view read invalidates this round.
                var latest = _goals.Get(agent);
                if (latest is null
                    || latest.Goal.Phase != GoalPhases.Active
                    || latest.Activation != GoalActivations.Armed
                    || latest.Goal.ToRef() != expectedRef)
                {
                    return;
                }

                var msg = new UserMessage(
                    Id: msgId,
                    Content: [new TextBlock(promptText)],
                    Source: new UserMessageSource(GoalEventTypes.RoundMessageSourceKind));

                if (Volatile.Read(ref _disposed) != 0) return;
                try { agent.Followup(msg); }
                catch (GoalException) { }
                catch (ObjectDisposedException) { }
            }
            finally
            {
                try { gate.Release(); } catch (ObjectDisposedException) { }
            }
        }
        catch (GoalException)
        {
            // Benign revision races or disposed agents.
        }
    }

    private void SafeBlock(IAgent agent, GoalRef expectedRef, GoalBlockReason reason)
    {
        try { _goals.Block(agent, expectedRef, reason); }
        catch (GoalException) { }
    }

    private static string BuildRoundPrompt(GoalView view, int nextRound) =>
        nextRound == 1
            ? $"""
              [Goal Round {nextRound}/{view.Goal.MaxGoalRounds}]
              Objective: {view.Goal.Objective}

              Work toward completing this objective. Verify all acceptance criteria before finishing.
              When the objective is completely verified, call `update_goal` with action "complete" (using `get_goal` if you need the current revision).
              If you hit a blocker requiring human intervention, call `update_goal` with action "block" and explain why.
              """
            : $"""
              [Goal Round {nextRound}/{view.Goal.MaxGoalRounds}]
              Objective: {view.Goal.Objective}

              Continue making progress from the previous round. Check remaining gaps and verify your changes.
              Call `update_goal` with action "complete" once verified, or "block" if human input is required.
              """;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        for (var i = _subs.Count - 1; i >= 0; i--)
            await _subs[i].DisposeAsync().ConfigureAwait(false);
        _subs.Clear();

        // Drain in-flight checks BEFORE disarming and disposing their gates so no round can
        // start after unload and no gate is released after disposal.
        Task[] pending;
        lock (_inFlightGate)
            pending = [.. _inFlight];
        try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }

        foreach (var agent in _agents.List())
        {
            try { _goals.Disarm(agent); } catch { }
        }

        lock (_inFlightGate)
        {
            foreach (var gate in _agentGates.Values)
                gate.Dispose();
            _agentGates.Clear();
        }
    }
}
