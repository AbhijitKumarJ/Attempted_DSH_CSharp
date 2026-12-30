using Cordis.Net;
using Dsh.Core.Commands;

namespace Dsh.Goal;

public sealed class GoalCommandPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-command-goal";
    public IReadOnlyList<string> Inject => [CommandKeys.Commands.Name, GoalKeys.Goals.Name];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var commands = ctx.Get(CommandKeys.Commands);
        var goals = ctx.Get(GoalKeys.Goals);

        commands.Register(new CommandDefinition(
            Descriptor: new CommandDescriptor(
                Name: "goal",
                BuiltinId: "goal",
                Description: "Create, inspect, pause, resume, edit, complete, or clear a multi-round session goal.",
                Aliases: ["目标"]),
            Handler: invocation => HandleAsync(goals, invocation)));

        return ValueTask.CompletedTask;
    }

    private static ValueTask<CommandOutcome> HandleAsync(GoalService goals, CommandInvocation invocation)
    {
        var agent = invocation.Agent;
        var raw = invocation.RawArgs.Trim();

        if (raw.Length == 0)
        {
            var view = goals.Get(agent);
            return ValueTask.FromResult(new CommandOutcome(true,
                view is null ? "No active goal." : FormatStatus(view),
                StartedModelActivity: false));
        }

        var (head, tail) = SplitFirstToken(raw);

        switch (head.ToLowerInvariant())
        {
            case "status" or "show":
            {
                var view = goals.Get(agent);
                return ValueTask.FromResult(new CommandOutcome(
                    true,
                    view is null ? "No active goal." : FormatStatus(view),
                    StartedModelActivity: false));
            }

            case "pause":
            {
                var current = goals.Get(agent)
                    ?? throw new GoalException("No current goal to pause.", GoalErrorCodes.NoCurrentGoal);
                var updated = goals.Pause(agent, current.Goal.ToRef());
                return ValueTask.FromResult(new CommandOutcome(
                    true,
                    $"Goal paused ({updated.RoundsStarted}/{updated.Goal.MaxGoalRounds} rounds).",
                    StartedModelActivity: false));
            }

            case "resume":
            {
                var current = goals.Get(agent)
                    ?? throw new GoalException("No current goal to resume.", GoalErrorCodes.NoCurrentGoal);
                var updated = goals.Resume(agent, current.Goal.ToRef());
                return ValueTask.FromResult(new CommandOutcome(
                    true,
                    $"Goal resumed ({updated.RoundsStarted}/{updated.Goal.MaxGoalRounds} rounds).",
                    StartedModelActivity: true));
            }

            case "complete":
            {
                var current = goals.Get(agent)
                    ?? throw new GoalException("No current goal to complete.", GoalErrorCodes.NoCurrentGoal);
                goals.Complete(agent, current.Goal.ToRef());
                return ValueTask.FromResult(new CommandOutcome(true, "Goal marked complete.", StartedModelActivity: false));
            }

            case "clear":
            {
                var current = goals.Get(agent)
                    ?? throw new GoalException("No current goal to clear.", GoalErrorCodes.NoCurrentGoal);
                goals.Clear(agent, current.Goal.ToRef());
                return ValueTask.FromResult(new CommandOutcome(true, "Goal cleared.", StartedModelActivity: false));
            }

            case "edit":
            {
                var current = goals.Get(agent)
                    ?? throw new GoalException("No current goal to edit.", GoalErrorCodes.NoCurrentGoal);
                var (maxRounds, objective) = ParseMaxRoundsPrefix(tail);
                var updated = goals.Edit(
                    agent,
                    current.Goal.ToRef(),
                    new EditGoalRequest(
                        Objective: string.IsNullOrWhiteSpace(objective) ? null : objective,
                        MaxGoalRounds: maxRounds));
                return ValueTask.FromResult(new CommandOutcome(
                    true,
                    $"Goal updated: {FormatStatus(updated)}",
                    StartedModelActivity: false));
            }

            default:
            {
                var (maxRounds, objective) = ParseMaxRoundsPrefix(raw);
                var created = goals.Create(agent, new CreateGoalRequest(objective, maxRounds));
                return ValueTask.FromResult(new CommandOutcome(
                    true,
                    $"Goal set ({created.Goal.MaxGoalRounds} max rounds): {created.Goal.Objective}",
                    StartedModelActivity: true));
            }
        }
    }

    private static (int? MaxRounds, string Remainder) ParseMaxRoundsPrefix(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
            return (null, trimmed);

        // Accept both `--max-rounds 5` and `--max-rounds=5` with an exact flag token.
        string flag;
        string afterFlag;
        var eq = trimmed.IndexOf('=');
        if (eq >= 0)
        {
            flag = trimmed[..eq];
            afterFlag = trimmed[(eq + 1)..].Trim();
        }
        else
        {
            (flag, afterFlag) = SplitFirstToken(trimmed);
        }

        var isCapFlag = string.Equals(flag, "--max-rounds", StringComparison.OrdinalIgnoreCase)
            || string.Equals(flag, "--rounds", StringComparison.OrdinalIgnoreCase);
        if (!isCapFlag)
            return (null, trimmed);

        var (numToken, remainder) = SplitFirstToken(afterFlag);
        if (!int.TryParse(numToken, out var parsed) || parsed < 1)
            throw new GoalException($"Invalid round cap '{numToken}'.", GoalErrorCodes.InvalidRequest);

        return (parsed, remainder.Trim());
    }

    private static (string Head, string Tail) SplitFirstToken(string input)
    {
        var s = input.Trim();
        var idx = s.IndexOfAny([' ', '\t', '\r', '\n']);
        return idx < 0 ? (s, string.Empty) : (s[..idx], s[(idx + 1)..].Trim());
    }

    private static string FormatStatus(GoalView view)
    {
        var block = view.Goal.BlockedReason is { } b ? $" [{b.Code}: {b.Message}]" : string.Empty;
        return $"Goal {view.Goal.Id} ({view.Goal.Phase}/{view.Activation}, round {view.RoundsStarted}/{view.Goal.MaxGoalRounds}){block}: {view.Goal.Objective}";
    }
}
