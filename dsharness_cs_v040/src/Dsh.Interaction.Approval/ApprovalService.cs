using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Scope;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Sdk.Server;

namespace Dsh.Interaction.Approval;

public enum ApprovalPolicyMode
{
    Ask,
    Never
}

public sealed record ApprovalConfig(ApprovalPolicyMode Policy = ApprovalPolicyMode.Ask);

public static class ApprovalEventTypes
{
    public const string PolicyChanged = "approval/policy";
    public const string Requested = "approval/requested";
    public const string Decided = "approval/decided";
}

public sealed record ApprovalPolicyEventData(string Policy);
public sealed record ApprovalRequestedEventData(string ToolName, string? CallId, string Reason);
public sealed record ApprovalDecidedEventData(string ToolName, string? CallId, string Outcome);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(ApprovalPolicyEventData))]
[JsonSerializable(typeof(ApprovalRequestedEventData))]
[JsonSerializable(typeof(ApprovalDecidedEventData))]
public sealed partial class ApprovalJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}

public sealed class UserApprovalPlugin : IPlugin
{
    public string Name => "@dsh/user-approval";
    public IReadOnlyList<string> Inject => ["sessions", "systemPrompt"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var defaultPolicy = ParsePolicy(config);
        var service = new ApprovalService(ctx, defaultPolicy);
        ctx.Provide(ApprovalKeys.Approval, service);

        if (ctx.Root.TryGet(AgentKeys.Agents, out var agents))
        {
            foreach (var existing in agents.List())
                service.PublishContext(existing);
        }

        ctx.On<Dsh.Core.Session.Session>(SessionKeys.Disposed, s =>
        {
            service.Forget(s.Id);
        }, new EventOptions(Global: true));

        ctx.On<IAgent, object?>(AgentKeys.Created, agent =>
        {
            service.PublishContext(agent);
            return ValueTask.FromResult<object?>(null);
        }, new EventOptions(Global: true));

        ctx.On<AgentDisposedPayload>(AgentKeys.Disposed, payload =>
        {
            service.RemoveContext(payload.Agent.Id);
        }, new EventOptions(Global: true));

        ctx.Effect(async () => await service.DisposeAllTrackedAsync().ConfigureAwait(false), "dispose-approval-policy-sections");

        return ValueTask.CompletedTask;
    }

    private static ApprovalPolicyMode ParsePolicy(object? config)
    {
        return config switch
        {
            null => ApprovalPolicyMode.Ask,
            ApprovalPolicyMode mode => mode,
            ApprovalConfig typed => typed.Policy,
            IReadOnlyDictionary<string, object?> map => ParsePolicyMap(map),
            _ => throw new ArgumentException($"Unsupported approval config type '{config.GetType().FullName}'.", nameof(config))
        };
    }

    private static ApprovalPolicyMode ParsePolicyMap(IReadOnlyDictionary<string, object?> map)
    {
        if (!map.TryGetValue("policy", out var raw) || raw is null)
            return ApprovalPolicyMode.Ask;

        if (raw is ApprovalPolicyMode mode)
            return mode;

        var str = raw.ToString()?.Trim();
        if (string.IsNullOrEmpty(str))
            return ApprovalPolicyMode.Ask;

        if (string.Equals(str, "ask", StringComparison.OrdinalIgnoreCase))
            return ApprovalPolicyMode.Ask;

        if (string.Equals(str, "never", StringComparison.OrdinalIgnoreCase))
            return ApprovalPolicyMode.Never;

        throw new ArgumentException($"Unsupported approval policy '{str}'. Expected 'ask' or 'never'.");
    }
}

public sealed class ApprovalService(HarnessContext defContext, ApprovalPolicyMode defaultPolicy)
    : HarnessService(defContext), IApprovalService
{
    private const string SectionId = "approval-policy";

    private sealed class TrackedAgent(IAgent agent)
    {
        public IAgent Agent { get; } = agent;
        public EffectHandle? Handle { get; set; }
    }

    private readonly ConcurrentDictionary<string, ApprovalPolicyMode> _policies = new(StringComparer.Ordinal);
    private readonly Lock _trackedGate = new();
    private readonly Dictionary<string, TrackedAgent> _tracked = new(StringComparer.Ordinal);

    public ApprovalPolicyMode GetPolicy(Dsh.Core.Session.Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return _policies.GetOrAdd(session.Id, _ => FoldPolicy(session, defaultPolicy));
    }

    public void SetPolicy(Dsh.Core.Session.Session session, ApprovalPolicyMode policy)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (GetPolicy(session) == policy) return;
        session.Append(ApprovalEventTypes.PolicyChanged, new ApprovalPolicyEventData(FormatPolicy(policy)));
        _policies[session.Id] = policy;

        List<IAgent> targets;
        lock (_trackedGate)
        {
            targets = _tracked.Values
                .Where(t => string.Equals(t.Agent.Session.Id, session.Id, StringComparison.Ordinal))
                .Select(t => t.Agent)
                .ToList();
        }

        if (DefContext.Root.TryGet(AgentKeys.Agents, out var agents) && agents.Get(session.Id) is { } primary
            && !targets.Contains(primary))
        {
            targets.Add(primary);
        }

        foreach (var target in targets)
            PublishContext(target);
    }

    public async ValueTask<ApprovalOutcome> RequestAsync(ApprovalRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Agent is not IAgent agent)
            return ApprovalOutcome.Unavailable;

        var reason = request.Reason ?? $"Approve {request.ToolName}";
        agent.Session.Append(ApprovalEventTypes.Requested, new ApprovalRequestedEventData(request.ToolName, request.CallId, reason));

        // Fail-closed under 'never' policy without asking any answerer.
        if (GetPolicy(agent.Session) == ApprovalPolicyMode.Never)
        {
            RecordDecision(agent.Session, request, ApprovalOutcome.Unavailable);
            return ApprovalOutcome.Unavailable;
        }

        if (request.CancellationToken.IsCancellationRequested)
        {
            RecordDecision(agent.Session, request, ApprovalOutcome.Cancelled);
            return ApprovalOutcome.Cancelled;
        }

        var payload = new ApprovalWaterfallPayload(
            Agent: agent,
            ToolName: request.ToolName,
            CallId: request.CallId,
            Reason: reason,
            Detail: request.Detail,
            CancellationToken: request.CancellationToken);

        string? wireOutcome;
        try
        {
            var carrier = ScopeRuntime.Target<object>(ScopeRuntime.ScopeOf(agent.Context));
            wireOutcome = await DefContext.Root.Events.WaterfallAsync<ApprovalWaterfallPayload, string?>(
                SdkServerSeamKeys.ApprovalRequest,
                payload,
                () => ValueTask.FromResult<string?>(null),
                carrier).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            RecordDecision(agent.Session, request, ApprovalOutcome.Cancelled);
            return ApprovalOutcome.Cancelled;
        }
        catch
        {
            // Any answerer / transport error fails closed as unavailable.
            RecordDecision(agent.Session, request, ApprovalOutcome.Unavailable);
            return ApprovalOutcome.Unavailable;
        }

        var outcome = wireOutcome switch
        {
            "allowed-once" => ApprovalOutcome.AllowedOnce,
            "rejected" => ApprovalOutcome.Rejected,
            "cancelled" => ApprovalOutcome.Cancelled,
            _ => ApprovalOutcome.Unavailable
        };

        RecordDecision(agent.Session, request, outcome);
        return outcome;
    }

    internal void PublishContext(IAgent agent)
    {
        var policy = GetPolicy(agent.Session);
        var text = policy == ApprovalPolicyMode.Ask
            ? "Current DSH approval policy: ask. Operations requiring elevated permissions will prompt the user for one-time approval."
            : "Current DSH approval policy: never. Operations requiring user approval are automatically unavailable.";

        EffectHandle? previousHandle;
        lock (_trackedGate)
        {
            if (agent.Context.Fiber.State != FiberState.Active ||
                !agent.Context.TryGet(SystemPromptKeys.SystemPrompt, out var sp))
            {
                return;
            }

            if (!_tracked.TryGetValue(agent.Id, out var entry))
            {
                entry = new TrackedAgent(agent);
                _tracked[agent.Id] = entry;
            }

            previousHandle = entry.Handle;
            entry.Handle = sp.RegisterContextSection(new ContextSection(
                Id: SectionId,
                Content: text,
                Priority: 115,
                Required: false));
        }

        if (previousHandle is not null)
            previousHandle.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    internal void RemoveContext(string agentId)
    {
        EffectHandle? handle = null;
        lock (_trackedGate)
        {
            if (_tracked.Remove(agentId, out var entry))
                handle = entry.Handle;
        }

        if (handle is not null)
            handle.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    internal async ValueTask DisposeAllTrackedAsync()
    {
        List<EffectHandle> handles = [];
        lock (_trackedGate)
        {
            foreach (var entry in _tracked.Values)
            {
                if (entry.Handle is not null)
                    handles.Add(entry.Handle);
            }
            _tracked.Clear();
        }

        foreach (var handle in handles)
            await handle.DisposeAsync().ConfigureAwait(false);
    }

    internal void Forget(string sessionId) => _policies.TryRemove(sessionId, out _);

    private static void RecordDecision(Dsh.Core.Session.Session session, ApprovalRequest req, ApprovalOutcome outcome)
    {
        var str = outcome switch
        {
            ApprovalOutcome.AllowedOnce => "allowed-once",
            ApprovalOutcome.Rejected => "rejected",
            ApprovalOutcome.Cancelled => "cancelled",
            _ => "unavailable"
        };
        session.Append(ApprovalEventTypes.Decided, new ApprovalDecidedEventData(req.ToolName, req.CallId, str));
    }

    private static ApprovalPolicyMode FoldPolicy(Dsh.Core.Session.Session session, ApprovalPolicyMode fallback)
    {
        ApprovalPolicyMode? latest = null;
        foreach (var ev in session.SnapshotEvents())
        {
            if (string.Equals(ev.Type, ApprovalEventTypes.PolicyChanged, StringComparison.Ordinal))
            {
                var data = LosslessJson.Deserialize<ApprovalPolicyEventData>(ev.Data);
                latest = string.Equals(data.Policy, "never", StringComparison.OrdinalIgnoreCase)
                    ? ApprovalPolicyMode.Never
                    : ApprovalPolicyMode.Ask;
            }
        }
        return latest ?? fallback;
    }

    private static string FormatPolicy(ApprovalPolicyMode mode) =>
        mode == ApprovalPolicyMode.Never ? "never" : "ask";
}
