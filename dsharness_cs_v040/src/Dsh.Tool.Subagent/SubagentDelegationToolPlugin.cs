using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Subagent.Core;

namespace Dsh.Tool.Subagent;

public sealed record SubagentToolConfig(
    string Provider = "spawn",
    string ToolName = "subagent",
    int? MaxDepth = null);

public sealed record DelegateSubagentArgs(
    [property: Description("Clear, self-contained task prompt for the child agent.")]
    string Task,
    [property: Description("Optional short label (no slashes) used to address this child via send_message.")]
    string? Name = null,
    [property: Description("Optional working directory for the child agent (defaults to parent cwd).")]
    string? Cwd = null,
    [property: Description("Optional allowlist of tool names visible to the child agent.")]
    IReadOnlyList<string>? AllowedTools = null,
    [property: Description("Optional object-rooted JSON Schema that the child must satisfy via submit_structured_output.")]
    System.Text.Json.JsonElement? OutputSchema = null);

public sealed record DelegateSubagentOutput(
    string Name,
    string ChildId,
    string Provider,
    string? MessageId = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(DelegateSubagentArgs))]
[JsonSerializable(typeof(DelegateSubagentOutput))]
[JsonSerializable(typeof(SendMessageArgs))]
[JsonSerializable(typeof(SendMessageOutput))]
[JsonSerializable(typeof(ListAgentsArgs))]
[JsonSerializable(typeof(ListAgentsOutput))]
[JsonSerializable(typeof(InterruptAgentArgs))]
[JsonSerializable(typeof(InterruptAgentOutput))]
public sealed partial class SubagentToolsJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}

public sealed class SubagentDelegationToolPlugin : IPlugin
{
    public string Name => "@dsh/tool-subagent";
    public IReadOnlyList<string> Inject => ["tools", "subagents"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cfg = ParseConfig(config);
        var subagents = ctx.Get(SubagentKeys.Subagents);
        var tools = ctx.Get(ToolsKeys.Tools);

        var provider = subagents.GetProvider(cfg.Provider);
        var contextDesc = provider?.InheritsParentContext == true
            ? "The child inherits a forked copy of the current conversation history."
            : "The child starts with a fresh conversation and does not see prior parent messages.";

        var tool = ToolBuilder.DefineTool<DelegateSubagentArgs, DelegateSubagentOutput>(
            name: cfg.ToolName,
            description: $"Delegate a focused task to a managed child agent using provider '{cfg.Provider}'. {contextDesc} " +
                         "Returns the child's address immediately; results are delivered back as a notice when the child finishes, " +
                         "and you can steer or continue the child using send_message.",
            isConcurrencySafe: _ => true,
            execute: async (args, runCtx) =>
            {
                if (runCtx.Agent is not IAgent parent)
                    throw new HarnessException($"{cfg.ToolName} requires an active parent agent.", ToolErrorCodes.ExecutionFailed);

                ToolRestriction? filter = args.AllowedTools is { Count: > 0 } allow
                    ? new ToolRestriction(Allow: allow)
                    : null;

                var activation = await subagents.StartActivationAsync(new SubagentStartRequest(
                    Parent: parent,
                    ProviderName: cfg.Provider,
                    Task: args.Task,
                    Name: args.Name,
                    Cwd: args.Cwd,
                    MaxDepth: cfg.MaxDepth,
                    Delivery: SubagentDeliveryMode.Parent,
                    ToolFilter: filter,
                    OutputSchema: args.OutputSchema,
                    CancellationToken: runCtx.CancellationToken)).ConfigureAwait(false);

                return new DelegateSubagentOutput(
                    Name: activation.Name,
                    ChildId: activation.ChildId,
                    Provider: cfg.Provider,
                    MessageId: activation.MessageId);
            },
            render: (_, output) =>
            [
                new TextBlock(
                    $"Started subagent '{output.Name}' (id: {output.ChildId}, provider: {output.Provider}). " +
                    "You will receive its result when it finishes, or you can message it with send_message.")
            ]);

        tools.Register(tool, new ToolRegistrationOptions(
            When: resolveCtx =>
            {
                if (resolveCtx.Agent is not IAgent agent) return ValueTask.FromResult(false);
                if (subagents.GetProvider(cfg.Provider) is null) return ValueTask.FromResult(false);
                var limit = subagents.ResolveMaxDepth(cfg.MaxDepth);
                var allowed = limit is null || agent.Session.Header.DelegationDepth < limit;
                return ValueTask.FromResult(allowed);
            }));

        return ValueTask.CompletedTask;
    }

    private static SubagentToolConfig ParseConfig(object? config)
    {
        if (config is SubagentToolConfig typed) return typed;
        if (config is not IReadOnlyDictionary<string, object?> map) return new SubagentToolConfig();

        var provider = map.TryGetValue("provider", out var p) && p is string ps && !string.IsNullOrWhiteSpace(ps) ? ps : "spawn";
        var toolName = map.TryGetValue("toolName", out var t) && t is string ts && !string.IsNullOrWhiteSpace(ts) ? ts : "subagent";
        int? maxDepth = map.TryGetValue("maxDepth", out var m) && m is not null ? Convert.ToInt32(m) : null;
        return new SubagentToolConfig(provider, toolName, maxDepth);
    }
}
