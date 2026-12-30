using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Subagent.Core;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Subagent.InProcess;

public sealed record InProcessProviderConfig(string ProviderName);

public sealed class SpawnInProcessSubagentPlugin : IPlugin
{
    public string Name => "@dsh/subagent-spawn-in-process";
    public IReadOnlyList<string> Inject => ["subagents"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ctx.Get(SubagentKeys.Subagents).RegisterProvider(new SpawnSubagentProvider(ExtractName(config, "spawn")));
        return ValueTask.CompletedTask;
    }

    internal static string ExtractName(object? config, string fallback)
    {
        if (config is InProcessProviderConfig typed && !string.IsNullOrWhiteSpace(typed.ProviderName))
            return typed.ProviderName;
        if (config is IReadOnlyDictionary<string, object?> map
            && map.TryGetValue("providerName", out var raw)
            && raw is string s && !string.IsNullOrWhiteSpace(s))
            return s;
        return fallback;
    }
}

public sealed class ForkInProcessSubagentPlugin : IPlugin
{
    public string Name => "@dsh/subagent-fork-in-process";
    public IReadOnlyList<string> Inject => ["subagents"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ctx.Get(SubagentKeys.Subagents).RegisterProvider(
            new ForkSubagentProvider(SpawnInProcessSubagentPlugin.ExtractName(config, "fork")));
        return ValueTask.CompletedTask;
    }
}

public sealed class SpawnSubagentProvider(string name = "spawn") : ISubagentProvider
{
    public string Name { get; } = name;
    public SubagentCapabilities Capabilities =>
        SubagentCapabilities.Continuable |
        SubagentCapabilities.Cwd |
        SubagentCapabilities.AgentOptions |
        SubagentCapabilities.ToolFilter |
        SubagentCapabilities.AgentPreset |
        SubagentCapabilities.OutputSchema;
    public bool InheritsParentContext => false;

    public Func<ContinuableCreateRequest, ValueTask<ContinuableCreateSpec>> PrepareContinuable =>
        req =>
        {
            req.CancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new ContinuableCreateSpec());
        };
}

public sealed class ForkSubagentProvider(string name = "fork") : ISubagentProvider
{
    public string Name { get; } = name;
    public SubagentCapabilities Capabilities =>
        SubagentCapabilities.Continuable |
        SubagentCapabilities.Cwd |
        SubagentCapabilities.AgentOptions |
        SubagentCapabilities.ToolFilter |
        SubagentCapabilities.OutputSchema;
    public bool InheritsParentContext => true;

    public Func<ContinuableCreateRequest, ValueTask<ContinuableCreateSpec>> PrepareContinuable =>
        req =>
        {
            req.CancellationToken.ThrowIfCancellationRequested();
            var (seed, inheritedCount) = BuildForkSeed(req.Parent.Session);
            return ValueTask.FromResult(new ContinuableCreateSpec(seed, true, inheritedCount));
        };

    private static (IReadOnlyList<SessionEvent> Seed, int InheritedCount) BuildForkSeed(SessionModel parent)
    {
        var snapshot = parent.SnapshotEvents().ToList();
        var inheritedCount = snapshot.Count;
        var nextSeq = inheritedCount;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var requestedCalls = new List<(string Id, string Name)>();
        var startedIds = new HashSet<string>(StringComparer.Ordinal);
        var answeredIds = new HashSet<string>(StringComparer.Ordinal);
        var lastTurn = 0;
        var lastStep = 0;
        var turnOpen = false;

        foreach (var ev in snapshot)
        {
            switch (ev.Type)
            {
                case SessionEventTypes.TurnStart:
                    lastTurn = LosslessJson.Deserialize<TurnStartData>(ev.Data).Turn;
                    turnOpen = true;
                    break;
                case SessionEventTypes.TurnEnd:
                    turnOpen = false;
                    break;
                case SessionEventTypes.StepStart:
                    lastStep = LosslessJson.Deserialize<StepStartData>(ev.Data).Step;
                    break;
                case SessionEventTypes.AssistantMessage:
                    var am = LosslessJson.Deserialize<AssistantMessageEventData>(ev.Data);
                    foreach (var block in am.Message.Content.OfType<ToolCallBlock>())
                        requestedCalls.Add((block.Id, block.Name));
                    break;
                case SessionEventTypes.ToolCall:
                    startedIds.Add(LosslessJson.Deserialize<ToolCallEventData>(ev.Data).CallId);
                    break;
                case SessionEventTypes.ToolResult:
                    answeredIds.Add(LosslessJson.Deserialize<ToolResultEventData>(ev.Data).Message.Source.CallId);
                    break;
            }
        }

        foreach (var (callId, toolName) in requestedCalls)
        {
            if (answeredIds.Contains(callId)) continue;
            var started = startedIds.Contains(callId);
            var code = started ? "TOOL_OUTCOME_UNKNOWN" : "TOOL_NOT_STARTED";
            var text = started
                ? $"Error ({code}): Forked from parent while '{toolName}' was in flight; its outcome is unknown. Retry only read-only or idempotent operations after verifying external state."
                : $"Error ({code}): Forked from parent before '{toolName}' started. Retry only if read-only/idempotent or after verifying external state.";
            var msg = new ToolResultMessage(
                callId,
                new ToolResultSource(callId, toolName),
                [new TextBlock(text)],
                IsError: true,
                ErrorCode: code);

            snapshot.Add(new SessionEvent(
                Type: SessionEventTypes.ToolResult,
                Seq: nextSeq++,
                Time: now,
                Data: LosslessJson.SerializeToElement(new ToolResultEventData(msg, lastTurn, lastStep)),
                SurfaceOp: SurfaceOp.Append));
        }

        if (turnOpen)
        {
            snapshot.Add(new SessionEvent(
                Type: SessionEventTypes.TurnEnd,
                Seq: nextSeq++,
                Time: now,
                Data: LosslessJson.SerializeToElement(new TurnEndData(lastTurn, new TurnEndReason("completed")))));
        }

        return (snapshot, inheritedCount);
    }
}
