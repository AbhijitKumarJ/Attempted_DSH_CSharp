using System.ComponentModel;
using System.Text;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Subagent.Core;

namespace Dsh.Tool.Subagent;

public sealed record SubagentControlConfig(bool Interrupt = true);

public sealed record SendMessageArgs(
    [property: Description("Target agent reference: 'lead', a slash-separated child name, or a SessionId.")]
    string To,
    [property: Description("Message text to steer into a running agent or wake an idle/cold agent.")]
    string Message);

public sealed record SendMessageOutput(string TargetSessionId, string MessageId);

public sealed record ListAgentsArgs();

public sealed record ListAgentsOutput(
    string SelfName,
    string RootSessionId,
    string RootActivity,
    IReadOnlyList<SubagentDescendantEntry> Descendants);

public sealed record InterruptAgentArgs(
    [property: Description("Target child agent name or SessionId to interrupt.")]
    string Target);

public sealed record InterruptAgentOutput(string TargetSessionId, bool Signalled);

public sealed class SubagentControlToolPlugin : IPlugin
{
    public string Name => "@dsh/tool-subagent-control";
    public IReadOnlyList<string> Inject => ["tools", "subagents"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cfg = ParseConfig(config);
        var subagents = ctx.Get(SubagentKeys.Subagents);
        var tools = ctx.Get(ToolsKeys.Tools);

        tools.Register(ToolBuilder.DefineTool<SendMessageArgs, SendMessageOutput>(
            name: "send_message",
            description: "Send a message to another member of the current subagent tree ('lead', a child name, or a session id). Steers a running target, wakes an idle target, or cold-resumes a persisted local child.",
            isConcurrencySafe: _ => true,
            execute: async (args, runCtx) =>
            {
                if (runCtx.Agent is not IAgent sender)
                    throw new HarnessException("send_message requires an active agent.", ToolErrorCodes.ExecutionFailed);

                var targetId = await subagents.ResolveNameAsync(sender, args.To, runCtx.CancellationToken).ConfigureAwait(false);
                var msgId = await subagents.SendMessageAsync(
                    sender, targetId, [new TextBlock(args.Message)], runCtx.CancellationToken).ConfigureAwait(false);
                return new SendMessageOutput(targetId, msgId);
            },
            render: (_, output) =>
                [new TextBlock($"Message accepted for '{output.TargetSessionId}' (messageId: {output.MessageId}).")]));

        tools.Register(ToolBuilder.DefineTool<ListAgentsArgs, ListAgentsOutput>(
            name: "list_agents",
            description: "List the root agent ('lead') and all reachable descendants in this subagent tree with their current activity.",
            isConcurrencySafe: _ => true,
            execute: async (_, runCtx) =>
            {
                if (runCtx.Agent is not IAgent caller)
                    throw new HarnessException("list_agents requires an active agent.", ToolErrorCodes.ExecutionFailed);

                var root = subagents.RootOf(caller);
                var names = subagents.NamesOf(caller);
                var descendants = await subagents.ListDescendantsAsync(root.Session.Id, runCtx.CancellationToken).ConfigureAwait(false);
                var rootActivity = root.Status == AgentStatus.Running ? "running" : "inactive";
                return new ListAgentsOutput(names.Name, root.Session.Id, rootActivity, descendants);
            },
            render: (_, output) =>
            {
                var sb = new StringBuilder();
                sb.AppendLine($"You are '{output.SelfName}'.");
                sb.AppendLine($"- lead (id: {output.RootSessionId}, activity: {output.RootActivity})");
                foreach (var d in output.Descendants)
                    sb.AppendLine($"- {d.Name} (id: {d.ChildId}, mode: {d.Mode}, provider: {d.Provider}, depth: {d.Depth}, activity: {d.Activity})");
                return [new TextBlock(sb.ToString().TrimEnd())];
            }));

        if (cfg.Interrupt)
        {
            tools.Register(ToolBuilder.DefineTool<InterruptAgentArgs, InterruptAgentOutput>(
                name: "interrupt_agent",
                description: "Interrupt a live descendant subagent's current execution without deleting its history or queued inbox.",
                isConcurrencySafe: _ => false,
                execute: async (args, runCtx) =>
                {
                    if (runCtx.Agent is not IAgent caller)
                        throw new HarnessException("interrupt_agent requires an active agent.", ToolErrorCodes.ExecutionFailed);

                    var targetId = await subagents.ResolveNameAsync(caller, args.Target, runCtx.CancellationToken).ConfigureAwait(false);
                    subagents.Interrupt(targetId, caller, trustedUser: false);
                    return new InterruptAgentOutput(targetId, Signalled: true);
                },
                render: (_, output) =>
                    [new TextBlock($"Interrupt signal issued to '{output.TargetSessionId}'.")]));
        }

        return ValueTask.CompletedTask;
    }

    private static SubagentControlConfig ParseConfig(object? config)
    {
        if (config is SubagentControlConfig typed) return typed;
        if (config is not IReadOnlyDictionary<string, object?> map) return new SubagentControlConfig();
        var interrupt = !map.TryGetValue("interrupt", out var raw) || raw is null || Convert.ToBoolean(raw);
        return new SubagentControlConfig(interrupt);
    }
}
