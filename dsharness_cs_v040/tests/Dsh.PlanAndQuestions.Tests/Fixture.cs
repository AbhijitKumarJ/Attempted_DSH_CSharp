using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Commands;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Interaction.UserQuestions;
using Dsh.Plan.Mode;

namespace Dsh.PlanAndQuestions.Tests;

internal static class Fixture
{
    public static async Task<(HarnessContext Ctx, TestAgent Agent)> CreateAsync(string? section = null)
    {
        var ctx = new HarnessContext();
        await ctx.Plugin(new SessionStorePlugin()).AwaitAsync();
        await ctx.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await ctx.Plugin(new ToolsPlugin()).AwaitAsync();
        await ctx.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await ctx.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await ctx.Plugin(new CommandsPlugin()).AwaitAsync();
        await ctx.Plugin(new UserQuestionsPlugin()).AwaitAsync();
        await ctx.Plugin(new AskUserQuestionToolPlugin()).AwaitAsync();
        await ctx.Plugin(new PlanModePlugin(), new PlanModeConfig(section ?? "You are in plan mode.")).AwaitAsync();

        var session = ctx.Get(SessionKeys.Sessions)
            .Create("sess-plan-1", new CreateSessionOptions(Directory.GetCurrentDirectory()));
        var agent = new TestAgent(ctx, session);
        var registry = ctx.Get(AgentKeys.Agents);
        registry.Enter(agent);
        await registry.AnnounceCreatedAsync(agent);
        return (ctx, agent);
    }
}
