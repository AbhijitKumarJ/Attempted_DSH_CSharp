using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;

namespace Dsh.Cli;

public sealed class SessionCheckpointPolicyPlugin : IPlugin
{
    public string Name => "@dsh/session-checkpoint-policy";
    public IReadOnlyList<string> Inject => ["sessions", "agents"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        ctx.On<PreStepPayload, PreStepDecision>(
            AgentKeys.PreStep,
            async (payload, next) =>
            {
                await ctx.Root.Events.ParallelAsync(SessionKeys.Flush, payload.Agent.Session).ConfigureAwait(false);
                return await next().ConfigureAwait(false);
            },
            new EventOptions(Global: true));

        return ValueTask.CompletedTask;
    }
}
