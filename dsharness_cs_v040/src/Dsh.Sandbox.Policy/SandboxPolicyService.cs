using System.Collections.Concurrent;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;

namespace Dsh.Sandbox.Policy;

public sealed class SandboxPolicyPlugin : IPlugin
{
    public string Name => "@dsh/sandbox-policy";
    public IReadOnlyList<string> Inject => ["sessions", "systemPrompt"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cfg = ParseConfig(config);
        var service = new SandboxPolicyService(ctx, cfg);
        ctx.Provide(SandboxPolicyKeys.SandboxPolicy, service);

        if (ctx.Root.TryGet(AgentKeys.Agents, out var agents))
        {
            foreach (var existing in agents.List())
                service.PublishContext(existing);
        }

        ctx.On<Session>(SessionKeys.Disposed, session =>
        {
            service.Forget(session.Id);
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

        ctx.Effect(async () => await service.DisposeAllTrackedAsync().ConfigureAwait(false), "dispose-sandbox-policy-sections");

        return ValueTask.CompletedTask;
    }

    private static SandboxPolicyConfig ParseConfig(object? config)
    {
        if (config is SandboxPolicyConfig typed) return typed;
        if (config is not IReadOnlyDictionary<string, object?> map)
            return new SandboxPolicyConfig();

        var mode = SandboxMode.ReadOnly;
        if (map.TryGetValue("mode", out var m))
        {
            mode = m is SandboxMode sm
                ? sm
                : SandboxModeParser.Parse(m?.ToString(), SandboxMode.ReadOnly);
        }

        var root = map.TryGetValue("workspaceRoot", out var r) && r is string rs && !string.IsNullOrWhiteSpace(rs)
            ? Path.GetFullPath(rs)
            : Directory.GetCurrentDirectory();

        var extras = new List<string>();
        if (map.TryGetValue("additionalWritableRoots", out var extraObj) && extraObj is IEnumerable<object?> list)
        {
            foreach (var item in list)
            {
                if (item is string s && !string.IsNullOrWhiteSpace(s))
                    extras.Add(Path.GetFullPath(s));
            }
        }

        return new SandboxPolicyConfig(mode, root, extras);
    }
}

public sealed class SandboxPolicyService(HarnessContext defContext, SandboxPolicyConfig config)
    : HarnessService(defContext)
{
    private const string SectionId = "sandbox-policy";

    private sealed class TrackedAgent(IAgent agent)
    {
        public IAgent Agent { get; } = agent;
        public EffectHandle? Handle { get; set; }
    }

    private readonly ConcurrentDictionary<string, SandboxMode> _sessionModes = new(StringComparer.Ordinal);
    private readonly Lock _trackedGate = new();
    private readonly Dictionary<string, TrackedAgent> _tracked = new(StringComparer.Ordinal);
    private readonly SandboxPolicyConfig _config = config ?? throw new ArgumentNullException(nameof(config));
    private readonly string _fallbackRoot = string.IsNullOrWhiteSpace(config.WorkspaceRoot)
        ? Directory.GetCurrentDirectory()
        : Path.GetFullPath(config.WorkspaceRoot);
    private readonly IReadOnlyList<string> _extraRoots = config.AdditionalWritableRoots ?? [];

    public SandboxExecutionPolicy Resolve(Session? session = null, SandboxMode? approvedOverride = null)
    {
        var mode = approvedOverride ?? ResolveSessionMode(session);
        var root = session is not null && !string.IsNullOrWhiteSpace(session.Header.Cwd)
            ? Path.GetFullPath(session.Header.Cwd)
            : _fallbackRoot;

        return new SandboxExecutionPolicy(mode, root, _extraRoots);
    }

    public void SetMode(Session session, SandboxMode mode)
    {
        ArgumentNullException.ThrowIfNull(session);

        var current = ResolveSessionMode(session);
        if (current == mode) return;

        session.Append(SandboxEventTypes.ModeChanged, new SandboxModeEventData(SandboxModeParser.Format(mode)));
        _sessionModes[session.Id] = mode;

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

    public SandboxMode ResolveSessionMode(Session? session)
    {
        if (session is null) return _config.Mode;
        return _sessionModes.GetOrAdd(session.Id, _ => FoldModeFromLog(session, _config.Mode));
    }

    internal void PublishContext(IAgent agent)
    {
        var policy = Resolve(agent.Session);
        var narration = FormatContextNarration(policy);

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
                Content: narration,
                Priority: 110,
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

    internal void Forget(string sessionId) => _sessionModes.TryRemove(sessionId, out _);

    private static SandboxMode FoldModeFromLog(Session session, SandboxMode fallback)
    {
        SandboxMode? latest = null;
        foreach (var ev in session.SnapshotEvents())
        {
            if (string.Equals(ev.Type, SandboxEventTypes.ModeChanged, StringComparison.Ordinal))
            {
                var data = LosslessJson.Deserialize<SandboxModeEventData>(ev.Data);
                latest = SandboxModeParser.Parse(data.Mode, fallback);
            }
        }
        return latest ?? fallback;
    }

    private static string FormatContextNarration(SandboxExecutionPolicy policy) => policy.Mode switch
    {
        SandboxMode.ReadOnly =>
            "Current DSH file policy: read-only. Operations enforced by the DSH file sandbox cannot modify files.",
        SandboxMode.DangerFullAccess =>
            "Current DSH file policy: danger-full-access. The DSH file sandbox does not restrict file modifications by available operations.",
        SandboxMode.WorkspaceWrite when policy.AdditionalWritableRoots.Count > 0 =>
            $"Current DSH file policy: workspace-write. Any available operation enforced by the DSH file sandbox may modify files under the session workspace: \"{policy.WorkspaceRoot}\". Additional writable directories: [{string.Join(", ", policy.AdditionalWritableRoots.Select(r => $"\"{r}\""))}]. Some platform temporary areas may also be writable.",
        _ =>
            $"Current DSH file policy: workspace-write. Any available operation enforced by the DSH file sandbox may modify files under the session workspace: \"{policy.WorkspaceRoot}\". Some platform temporary areas may also be writable."
    };
}
