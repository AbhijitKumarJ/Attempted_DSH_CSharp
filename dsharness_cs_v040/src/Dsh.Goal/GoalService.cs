using System.Collections.Concurrent;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Scope;

namespace Dsh.Goal;

public sealed record GoalServiceConfig(int DefaultMaxGoalRounds = GoalValidation.DefaultMaxGoalRounds);

public sealed class GoalPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-goal";
    public IReadOnlyList<string> Inject => [AgentKeys.Agents.Name];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var defaultCap = GoalValidation.DefaultMaxGoalRounds;
        if (config is GoalServiceConfig typed)
            defaultCap = typed.DefaultMaxGoalRounds;
        else if (config is IReadOnlyDictionary<string, object?> map
            && map.TryGetValue("maxGoalRounds", out var raw) && raw is not null)
            defaultCap = Convert.ToInt32(raw);

        GoalValidation.RequireMaxRounds(defaultCap);
        ctx.Provide(GoalKeys.Goals, new GoalService(ctx, defaultCap));
        ctx.Effect(
            () =>
            {
                ctx.Root.Events.Emit(GoalKeys.Unloaded, new GoalServiceUnloadedPayload(
                    "The goal service was unloaded before the goal finished."));
                return ValueTask.CompletedTask;
            },
            "goal-service-unload-notify");
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Event-sourced goal state with process-local continuation authority. Durable phase and
/// revision live only in session events; Arming is keyed by live session id and is absent
/// after a restart until an explicit Resume.
/// </summary>
public sealed class GoalService : HarnessService
{
    private readonly int _defaultMaxGoalRounds;
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, string> _armedGoals = new(StringComparer.Ordinal);

    public GoalService(HarnessContext defContext, int defaultMaxGoalRounds = GoalValidation.DefaultMaxGoalRounds)
        : base(defContext)
    {
        _defaultMaxGoalRounds = GoalValidation.RequireMaxRounds(defaultMaxGoalRounds);
    }

    public GoalView? Get(IAgent agent)
    {
        AssertLiveAgent(agent);
        lock (_gate)
        {
            var durable = GoalProjection.Fold(agent.Session);
            return durable is null ? null : ToView(agent, durable);
        }
    }

    public GoalView? Disarm(IAgent agent)
    {
        AssertLiveAgent(agent);
        GoalView? view;
        bool removed;
        lock (_gate)
        {
            removed = _armedGoals.TryRemove(agent.Id, out _);
            var durable = GoalProjection.Fold(agent.Session);
            view = durable is null ? null : ToView(agent, durable);
        }

        if (removed)
        {
            try
            {
                var carrier = ScopeRuntime.Target<object>(agent);
                DefContext.Root.Events.Emit(
                    GoalKeys.ActivationChanged,
                    new GoalActivationChangedPayload(agent.Id, view),
                    carrier);
            }
            catch
            {
                // Listener failures are strictly contained.
            }
        }

        return view;
    }

    public GoalView Create(IAgent agent, CreateGoalRequest request)
    {
        AssertLiveAgent(agent);
        ArgumentNullException.ThrowIfNull(request);

        var objective = GoalValidation.RequireObjective(request.Objective);
        var maxRounds = GoalValidation.RequireMaxRounds(request.MaxGoalRounds ?? _defaultMaxGoalRounds);

        GoalView view;
        lock (_gate)
        {
            var current = GoalProjection.Fold(agent.Session);
            if (current is not null && current.Goal.Phase != GoalPhases.Complete)
            {
                throw new GoalException(
                    $"Cannot create goal while current goal '{current.Goal.Id}' is in phase '{current.Goal.Phase}'; pause/clear or resume it instead.",
                    GoalErrorCodes.AlreadyExists);
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var snapshot = new GoalSnapshot(
                Id: $"goal_{Guid.NewGuid():N}",
                Revision: 1,
                Objective: objective,
                Phase: GoalPhases.Active,
                MaxGoalRounds: maxRounds);

            agent.Session.Append(GoalEventTypes.Change, new GoalSnapshotChangeMeta(
                GoalEventTypes.Change, 1, GoalOperations.Create, snapshot, 0, now, now));
            _armedGoals[agent.Id] = snapshot.Id;

            view = new GoalView(snapshot, 0, GoalActivations.Armed, now, now);
        }

        EmitChanged(agent, new GoalChanged(GoalOperations.Create, Current: view));
        return view;
    }

    public GoalView Edit(IAgent agent, GoalRef expectedRef, EditGoalRequest request)
    {
        AssertLiveAgent(agent);
        ArgumentNullException.ThrowIfNull(request);

        if (request.Objective is null && request.MaxGoalRounds is null)
            throw new GoalException("Edit requires at least one of objective or maxGoalRounds.", GoalErrorCodes.InvalidRequest);

        var nextObjective = request.Objective is not null ? GoalValidation.RequireObjective(request.Objective) : null;
        int? nextCap = request.MaxGoalRounds is { } cap ? GoalValidation.RequireMaxRounds(cap) : null;

        GoalView view;
        lock (_gate)
        {
            var current = RequireCurrentMatching(agent, expectedRef);
            var effectiveCap = nextCap ?? current.Goal.MaxGoalRounds;
            if (effectiveCap < current.RoundsStarted)
            {
                throw new GoalException(
                    $"maxGoalRounds ({effectiveCap}) cannot be smaller than roundsStarted ({current.RoundsStarted}).",
                    GoalErrorCodes.InvalidRequest);
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var snapshot = current.Goal with
            {
                Revision = current.Goal.Revision + 1,
                Objective = nextObjective ?? current.Goal.Objective,
                MaxGoalRounds = effectiveCap
            };

            agent.Session.Append(GoalEventTypes.Change, new GoalSnapshotChangeMeta(
                GoalEventTypes.Change, 1, GoalOperations.Edit, snapshot, current.RoundsStarted, current.CreatedAt, now));

            view = ToView(agent, new DurableGoalState(snapshot, current.RoundsStarted, current.CreatedAt, now));
        }

        EmitChanged(agent, new GoalChanged(GoalOperations.Edit, Current: view));
        return view;
    }

    public GoalView Pause(IAgent agent, GoalRef expectedRef)
    {
        AssertLiveAgent(agent);
        GoalView view;
        lock (_gate)
        {
            var current = RequireCurrentMatching(agent, expectedRef);
            if (current.Goal.Phase != GoalPhases.Active)
            {
                throw new GoalException(
                    $"Only an active goal can be paused (current phase: '{current.Goal.Phase}').",
                    GoalErrorCodes.InvalidTransition);
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var snapshot = current.Goal with
            {
                Revision = current.Goal.Revision + 1,
                Phase = GoalPhases.Paused,
                BlockedReason = null
            };

            agent.Session.Append(GoalEventTypes.Change, new GoalSnapshotChangeMeta(
                GoalEventTypes.Change, 1, GoalOperations.Pause, snapshot, current.RoundsStarted, current.CreatedAt, now));

            _armedGoals.TryRemove(agent.Id, out _);
            view = new GoalView(snapshot, current.RoundsStarted, GoalActivations.Disarmed, current.CreatedAt, now);
        }

        EmitChanged(agent, new GoalChanged(GoalOperations.Pause, Current: view));
        return view;
    }

    public GoalView Resume(IAgent agent, GoalRef expectedRef)
    {
        AssertLiveAgent(agent);
        GoalView view;
        lock (_gate)
        {
            var current = RequireCurrentMatching(agent, expectedRef);
            if (current.Goal.Phase == GoalPhases.Complete)
            {
                throw new GoalException(
                    "Completed goals cannot be resumed; create a new goal instead.",
                    GoalErrorCodes.InvalidTransition);
            }

            if (current.RoundsStarted >= current.Goal.MaxGoalRounds)
            {
                throw new GoalException(
                    $"Cannot resume goal '{current.Goal.Id}': round budget exhausted ({current.RoundsStarted}/{current.Goal.MaxGoalRounds}). Edit maxGoalRounds first.",
                    GoalErrorCodes.RoundBudgetExhausted);
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var snapshot = current.Goal with
            {
                Revision = current.Goal.Revision + 1,
                Phase = GoalPhases.Active,
                BlockedReason = null
            };

            agent.Session.Append(GoalEventTypes.Change, new GoalSnapshotChangeMeta(
                GoalEventTypes.Change, 1, GoalOperations.Resume, snapshot, current.RoundsStarted, current.CreatedAt, now));

            _armedGoals[agent.Id] = snapshot.Id;
            view = new GoalView(snapshot, current.RoundsStarted, GoalActivations.Armed, current.CreatedAt, now);
        }

        EmitChanged(agent, new GoalChanged(GoalOperations.Resume, Current: view));
        return view;
    }

    public GoalView Complete(IAgent agent, GoalRef expectedRef)
    {
        AssertLiveAgent(agent);
        GoalView view;
        lock (_gate)
        {
            var current = RequireCurrentMatching(agent, expectedRef);
            if (current.Goal.Phase == GoalPhases.Complete)
                throw new GoalException("Goal is already complete.", GoalErrorCodes.InvalidTransition);

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var snapshot = current.Goal with
            {
                Revision = current.Goal.Revision + 1,
                Phase = GoalPhases.Complete,
                BlockedReason = null
            };

            agent.Session.Append(GoalEventTypes.Change, new GoalSnapshotChangeMeta(
                GoalEventTypes.Change, 1, GoalOperations.Complete, snapshot, current.RoundsStarted, current.CreatedAt, now));

            _armedGoals.TryRemove(agent.Id, out _);
            view = new GoalView(snapshot, current.RoundsStarted, GoalActivations.Disarmed, current.CreatedAt, now);
        }

        EmitChanged(agent, new GoalChanged(GoalOperations.Complete, Current: view));
        return view;
    }

    public GoalView Block(IAgent agent, GoalRef expectedRef, GoalBlockReason reason)
    {
        AssertLiveAgent(agent);
        var validReason = GoalValidation.ValidateBlockReason(reason);

        GoalView view;
        lock (_gate)
        {
            var current = RequireCurrentMatching(agent, expectedRef);
            if (current.Goal.Phase != GoalPhases.Active)
            {
                throw new GoalException(
                    $"Only an active goal can be blocked (current phase: '{current.Goal.Phase}').",
                    GoalErrorCodes.InvalidTransition);
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var snapshot = current.Goal with
            {
                Revision = current.Goal.Revision + 1,
                Phase = GoalPhases.Blocked,
                BlockedReason = validReason
            };

            agent.Session.Append(GoalEventTypes.Change, new GoalSnapshotChangeMeta(
                GoalEventTypes.Change, 1, GoalOperations.Block, snapshot, current.RoundsStarted, current.CreatedAt, now));

            _armedGoals.TryRemove(agent.Id, out _);
            view = new GoalView(snapshot, current.RoundsStarted, GoalActivations.Disarmed, current.CreatedAt, now);
        }

        EmitChanged(agent, new GoalChanged(GoalOperations.Block, Current: view));
        return view;
    }

    public GoalRef Clear(IAgent agent, GoalRef expectedRef)
    {
        AssertLiveAgent(agent);
        GoalRef tombstone;
        lock (_gate)
        {
            var current = RequireCurrentMatching(agent, expectedRef);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            tombstone = new GoalRef(current.Goal.Id, current.Goal.Revision + 1);

            agent.Session.Append(GoalEventTypes.Change, new GoalClearChangeMeta(
                GoalEventTypes.Change, 1, GoalOperations.Clear, tombstone, now));

            _armedGoals.TryRemove(agent.Id, out _);
        }

        EmitChanged(agent, new GoalChanged(GoalOperations.Clear, Cleared: tombstone));
        return tombstone;
    }

    private void AssertLiveAgent(IAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var registry = DefContext.Get(AgentKeys.Agents);
        var live = registry.Get(agent.Id);
        if (!ReferenceEquals(live, agent))
        {
            throw new GoalException(
                $"Agent '{agent.Id}' is not the registry's live instance.",
                GoalErrorCodes.NotLiveAgent);
        }
    }

    private static DurableGoalState RequireCurrentMatching(IAgent agent, GoalRef expectedRef)
    {
        var current = GoalProjection.Fold(agent.Session)
            ?? throw new GoalException("No current goal exists for this session.", GoalErrorCodes.NoCurrentGoal);

        if (current.Goal.Id != expectedRef.Id || current.Goal.Revision != expectedRef.Revision)
        {
            throw new GoalException(
                $"Goal revision mismatch: expected {expectedRef.Id}@{expectedRef.Revision}, actual {current.Goal.Id}@{current.Goal.Revision}.",
                GoalErrorCodes.RevisionConflict);
        }

        return current;
    }

    private GoalView ToView(IAgent agent, DurableGoalState durable)
    {
        var armed = durable.Goal.Phase == GoalPhases.Active
            && _armedGoals.TryGetValue(agent.Id, out var armedId)
            && armedId == durable.Goal.Id;

        return new GoalView(
            Goal: durable.Goal,
            RoundsStarted: durable.RoundsStarted,
            Activation: armed ? GoalActivations.Armed : GoalActivations.Disarmed,
            CreatedAt: durable.CreatedAt,
            UpdatedAt: durable.UpdatedAt);
    }

    private void EmitChanged(IAgent agent, GoalChanged change)
    {
        try
        {
            var carrier = ScopeRuntime.Target<object>(agent);
            DefContext.Root.Events.Emit(GoalKeys.Changed, new GoalChangedPayload(agent, change), carrier);
        }
        catch
        {
            // Listener failures are strictly contained after durable commit.
        }
    }
}
