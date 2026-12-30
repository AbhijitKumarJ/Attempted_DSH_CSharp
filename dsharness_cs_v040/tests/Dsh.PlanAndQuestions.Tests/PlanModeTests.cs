using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Commands;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Plan.Mode;
using Dsh.Sdk.Protocol;
using Dsh.Sdk.Server;
using Xunit;

namespace Dsh.PlanAndQuestions.Tests;

public sealed class PlanModeTests
{
    [Fact]
    public async Task ProgressiveDisclosure_And_PlanReview_Approval_Feedback_Dismissal()
    {
        var (ctx, agent) = await Fixture.CreateAsync();
        await using var fiber = ctx.Fiber;
        var planMode = ctx.Get(PlanModeKeys.PlanMode);
        var sp = ctx.Get(SystemPromptKeys.SystemPrompt);
        var tools = ctx.Get(ToolsKeys.Tools);

        var initial = await sp.AssembleAsync(new AssembleRequest(ScopeKey: agent.Id, Agent: agent));
        Assert.DoesNotContain(initial.Tools, t => t.Name == PlanModeConstants.ExitToolName);
        Assert.DoesNotContain("You are in plan mode.", SystemPromptService.RenderPrompt(initial), StringComparison.Ordinal);

        var commands = ctx.Get(CommandKeys.Commands);
        var parsed = commands.TryParseSdkCommand(agent, "/plan");
        Assert.NotNull(parsed);
        var (exec, startedActivity) = await commands.ExecuteAsync(agent, parsed!.Value.Definition, parsed.Value.RawArgs);
        Assert.Equal("success", exec.Result.Kind);
        Assert.False(startedActivity);
        Assert.True(planMode.Get(agent).Active);

        var inPlan = await sp.AssembleAsync(new AssembleRequest(ScopeKey: agent.Id, Agent: agent));
        Assert.Contains(inPlan.Tools, t => t.Name == PlanModeConstants.ExitToolName);
        Assert.Contains("You are in plan mode.", SystemPromptService.RenderPrompt(inPlan), StringComparison.Ordinal);

        agent.Session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        var planArgs = JsonSerializer.Serialize(
            new ExitPlanModeArgs("# My Plan\n\n- Step 1"), PlanModeJsonContext.Default.ExitPlanModeArgs);

        SdkUserQuestionResult? reply = new SdkUserQuestionResult(
            Answers: [new SdkUserQuestionAnswerItem("plan-review", [PlanModeConstants.KeepPlanningLabel], "Add rollback steps.")]);
        ctx.On<UserQuestionWaterfallPayload, SdkUserQuestionResult?>(
            SdkServerSeamKeys.UserQuestionRequest,
            (req, _) =>
            {
                Assert.Equal("plan-review", req.Questions[0].Intent?.Kind);
                Assert.Contains("# My Plan", req.Questions[0].Detail, StringComparison.Ordinal);
                return ValueTask.FromResult<SdkUserQuestionResult?>(reply);
            },
            new EventOptions(Global: true));

        var rejected = await tools.ExecuteAsync(new ToolBatchInput(
            [new ToolCallBlock("c1", PlanModeConstants.ExitToolName, planArgs)], ScopeKey: agent.Id, Agent: agent));
        Assert.True(rejected.Results[0].IsError);
        Assert.Contains("Add rollback steps.", rejected.Results[0].Error?.Message, StringComparison.Ordinal);
        Assert.True(planMode.Get(agent).Active);
        Assert.False(rejected.TurnConcluded);

        reply = new SdkUserQuestionResult(Cancelled: true);
        var dismissed = await tools.ExecuteAsync(new ToolBatchInput(
            [new ToolCallBlock("c2", PlanModeConstants.ExitToolName, planArgs)], ScopeKey: agent.Id, Agent: agent));
        Assert.False(dismissed.Results[0].IsError);
        Assert.True(dismissed.TurnConcluded);
        Assert.True(planMode.Get(agent).Active);

        reply = new SdkUserQuestionResult(
            Answers: [new SdkUserQuestionAnswerItem("plan-review", [PlanModeConstants.ApproveLabel])]);
        var approved = await tools.ExecuteAsync(new ToolBatchInput(
            [new ToolCallBlock("c3", PlanModeConstants.ExitToolName, planArgs)], ScopeKey: agent.Id, Agent: agent));
        Assert.False(approved.Results[0].IsError);
        Assert.Equal(false, planMode.Get(agent).Pending);
        Assert.True(planMode.Get(agent).Active);

        await ctx.Events.WaterfallAsync<PreStepPayload, PreStepDecision>(
            AgentKeys.PreStep,
            new PreStepPayload(agent, [], 1, 2, new ModelSelection("provider", "model"), CancellationToken.None),
            () => ValueTask.FromResult<PreStepDecision>(new PreStepDecision.Enter([])));
        Assert.False(planMode.Get(agent).Active);
        Assert.Null(planMode.Get(agent).Pending);

        var afterExit = await sp.AssembleAsync(new AssembleRequest(ScopeKey: agent.Id, Agent: agent));
        Assert.Contains(afterExit.Tools, t => t.Name == PlanModeConstants.ExitToolName);
        Assert.DoesNotContain("You are in plan mode.", SystemPromptService.RenderPrompt(afterExit), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlanCommand_WithMessage_EntersPlanModeAndFollowsUp()
    {
        var (ctx, agent) = await Fixture.CreateAsync();
        await using var fiber = ctx.Fiber;
        var commands = ctx.Get(CommandKeys.Commands);

        var parsed = commands.TryParseSdkCommand(agent, "/plan Refactor auth middleware");
        Assert.NotNull(parsed);
        var (exec, started) = await commands.ExecuteAsync(agent, parsed!.Value.Definition, parsed.Value.RawArgs);

        Assert.Equal("success", exec.Result.Kind);
        Assert.True(started);
        Assert.True(ctx.Get(PlanModeKeys.PlanMode).Get(agent).Active);
        var queued = Assert.Single(agent.Followups);
        Assert.Equal("Refactor auth middleware", Assert.IsType<TextBlock>(queued.Content[0]).Text);
    }

    [Fact]
    public async Task PlanModeState_FoldsFromDurableLogAcrossControllerInstances()
    {
        var (ctx, agent) = await Fixture.CreateAsync();
        await using var fiber = ctx.Fiber;
        var controller = ctx.Get(PlanModeKeys.PlanMode);

        Assert.True(controller.Set(agent, true) == PlanSetOutcome.Committed);
        Assert.True(controller.Get(agent).Active);
        Assert.Contains(agent.Session.SnapshotEvents(), e => e.Type == PlanModeConstants.EventType);

        Assert.Equal(PlanSetOutcome.Committed, controller.Set(agent, false));
        Assert.False(controller.Get(agent).Active);
    }
}
