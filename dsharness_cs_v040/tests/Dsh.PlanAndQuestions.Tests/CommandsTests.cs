using Cordis.Net;
using Dsh.Core.Commands;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;
using Xunit;

namespace Dsh.PlanAndQuestions.Tests;

public sealed class CommandsTests
{
    [Fact]
    public async Task CommandsRegistry_ParsesAliases_ExecutesAndLogsEvents()
    {
        var (ctx, agent) = await Fixture.CreateAsync();
        await using var fiber = ctx.Fiber;
        var commands = ctx.Get(CommandKeys.Commands);

        commands.Register(new CommandDefinition(
            new CommandDescriptor("deploy", "custom", "Deploy", ["ship"]),
            inv => ValueTask.FromResult(new CommandOutcome(true, $"deployed:{inv.RawArgs}"))));

        var byAlias = commands.Resolve(agent, "ship");
        Assert.NotNull(byAlias);

        var (execution, started) = await commands.ExecuteAsync(agent, byAlias!, "prod");
        Assert.False(started);
        Assert.Equal("cmd_", execution.CommandId[..4]);
        Assert.Equal("success", execution.Result.Kind);
        Assert.Equal("deployed:prod", execution.Result.Text);

        var events = agent.Session.SnapshotEvents();
        Assert.Contains(events, e => e.Type == CommandEventTypes.Run);
        var done = Assert.Single(events, e => e.Type == CommandEventTypes.Done);
        Assert.Equal("success", LosslessJson.Deserialize<CommandDoneEventData>(done.Data).Kind);

        var slash = commands.TryParseSdkCommand(agent, "/plan");
        Assert.NotNull(slash);
        Assert.Equal(string.Empty, slash!.Value.RawArgs);
        Assert.Null(commands.TryParseSdkCommand(agent, "/unknown"));
    }
}
