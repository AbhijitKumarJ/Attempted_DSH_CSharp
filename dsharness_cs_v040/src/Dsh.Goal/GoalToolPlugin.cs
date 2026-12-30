using System.Text;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;

namespace Dsh.Goal;

public sealed class GoalToolPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-tool-goal";
    public IReadOnlyList<string> Inject => [ToolsKeys.Tools.Name, GoalKeys.Goals.Name, SystemPromptKeys.SystemPrompt.Name];

    private const string GuidanceSection = """
        Same-session goals: When a goal is active, inspect it with `get_goal` to read its id, revision, and round budget.
        Do not declare the goal finished until you have verified the objective; once verified, call `update_goal` with `action: "complete"`.
        If an external dependency or ambiguity prevents completion, call `update_goal` with `action: "block"` and a clear message.
        """;

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var tools = ctx.Get(ToolsKeys.Tools);
        var goals = ctx.Get(GoalKeys.Goals);
        var systemPrompt = ctx.Get(SystemPromptKeys.SystemPrompt);

        systemPrompt.RegisterSection(new PromptSection(
            Id: "tool:goal",
            Content: GuidanceSection,
            Priority: 750));

        tools.Register(ToolBuilder.DefineTool<GetGoalToolArgs, GetGoalToolOutput>(
            name: "get_goal",
            description: "Read the current same-session goal snapshot, round progress, and armed activation state.",
            isConcurrencySafe: _ => true,
            execute: (_, runCtx) =>
            {
                if (runCtx.Agent is not IAgent agent)
                    throw new HarnessException("get_goal requires a live calling agent.", ToolErrorCodes.ExecutionFailed);

                var view = goals.Get(agent);
                var output = view is null
                    ? new GetGoalToolOutput(null, 0, GoalActivations.Disarmed)
                    : new GetGoalToolOutput(view.Goal, view.RoundsStarted, view.Activation);

                return ValueTask.FromResult(output);
            },
            render: (_, output) => [new TextBlock(ToJson(output))]));

        tools.Register(ToolBuilder.DefineTool<UpdateGoalToolArgs, UpdateGoalToolOutput>(
            name: "update_goal",
            description: "Mark the current same-session goal complete or blocked using compare-and-set goal_id and revision.",
            isConcurrencySafe: _ => false,
            execute: (args, runCtx) =>
            {
                if (runCtx.Agent is not IAgent agent)
                    throw new HarnessException("update_goal requires a live calling agent.", ToolErrorCodes.ExecutionFailed);

                var goalRef = new GoalRef(args.GoalId, args.Revision);
                GoalView updated = args.Action switch
                {
                    "complete" => goals.Complete(agent, goalRef),
                    "block" => goals.Block(agent, goalRef, new GoalBlockReason(
                        Code: string.IsNullOrWhiteSpace(args.Code) ? GoalBlockCodes.ModelBlocked : args.Code,
                        Message: string.IsNullOrWhiteSpace(args.Message) ? "Goal blocked by agent." : args.Message)),
                    _ => throw new GoalException(
                        $"Unsupported update_goal action '{args.Action}'; expected 'complete' or 'block'.",
                        GoalErrorCodes.InvalidRequest)
                };

                return ValueTask.FromResult(new UpdateGoalToolOutput(updated.Goal, updated.RoundsStarted, updated.Activation));
            },
            render: (_, output) => [new TextBlock(ToJson(output))]));

        return ValueTask.CompletedTask;
    }

    private static string ToJson<T>(T value) =>
        Encoding.UTF8.GetString(LosslessJson.SerializeToUtf8Bytes(value));
}
