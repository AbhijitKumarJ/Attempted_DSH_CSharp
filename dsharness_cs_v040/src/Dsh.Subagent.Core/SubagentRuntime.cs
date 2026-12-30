using System.Collections.Concurrent;
using System.Text;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Scope;
using Dsh.Core.Session;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Subagent.Core;

public sealed class SubagentPlugin : IPlugin
{
    public string Name => "@dsh/subagent";
    public IReadOnlyList<string> Inject => ["sessions", "agents"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var cfg = ParseConfig(config);
        var runtime = new SubagentRuntime(ctx, cfg);
        ctx.Provide(SubagentKeys.Subagents, runtime);
        ctx.Effect(async () => await runtime.DisposeAsync().ConfigureAwait(false), "dispose-subagent-runtime");
        return ValueTask.CompletedTask;
    }

    private static SubagentRuntimeConfig ParseConfig(object? config)
    {
        if (config is SubagentRuntimeConfig typed) return typed;
        if (config is not IReadOnlyDictionary<string, object?> map) return new SubagentRuntimeConfig();

        var maxDepth = map.TryGetValue("defaultMaxDepth", out var d) && d is not null ? Convert.ToInt32(d) : 2;
        var maxActive = map.TryGetValue("maxActiveChildrenPerTree", out var c) && c is not null ? Convert.ToInt32(c) : 16;
        return new SubagentRuntimeConfig(maxDepth, maxActive);
    }
}

public sealed class SubagentRuntime(HarnessContext defContext, SubagentRuntimeConfig config)
    : HarnessService(defContext), IAsyncDisposable
{
    private sealed class ManagedActivation
    {
        public required string ChildId { get; init; }
        public required string ProviderName { get; init; }
        public required string ParentSessionId { get; init; }
        public required IAgent RootAgent { get; init; }
        public required string DisplayName { get; init; }
        public required string? CreatorName { get; init; }
        public required bool IsLocal { get; init; }
        public required SubagentDeliveryMode Delivery { get; init; }
        public StructuredOutputCapture? StructuredCapture { get; init; }

        public AgentHandle? LocalHandle { get; set; }
        public ISubagentRun? ExternalRun { get; set; }
        public CancellationTokenSource RunCts { get; } = new();
        public TaskCompletionSource<SubagentResult> ResultTcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public volatile bool Settled;
        public volatile bool Disposed;
        public Task? ActiveWorkTask { get; set; }
    }

    private readonly ConcurrentDictionary<string, ISubagentProvider> _providers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ManagedActivation> _activations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IAgent> _rootByMemberId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _drainingRoots = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    private static object ScopeKeyOf(IAgent agent) =>
        ScopeRuntime.ScopeOf(agent.Context) ?? agent.Id;

    public int? ResolveMaxDepth(int? configured = null, bool providerManaged = false) =>
        providerManaged ? null : configured ?? config.DefaultMaxDepth;

    public EffectHandle RegisterProvider(ISubagentProvider provider)
    {
        if (provider.PrepareContinuable is null && provider.Start is null)
            throw new SubagentException(
                $"Subagent provider '{provider.Name}' must implement PrepareContinuable or Start.",
                SubagentErrorCodes.UnsupportedCapability);

        if (!_providers.TryAdd(provider.Name, provider))
            throw new SubagentException($"Duplicate subagent provider '{provider.Name}'.", SubagentErrorCodes.InvalidRequest);

        DefContext.Root.Events.Emit(SubagentKeys.ProviderAdded, provider);
        return UseContext.Effect(() =>
        {
            if (_providers.TryRemove(provider.Name, out _))
                DefContext.Root.Events.Emit(SubagentKeys.ProviderRemoved, provider.Name);
        }, $"subagent-provider:{provider.Name}");
    }

    public ISubagentProvider? GetProvider(string name) =>
        _providers.TryGetValue(name, out var p) ? p : null;

    public IAgent RootOf(IAgent caller)
    {
        if (caller is null)
            throw new SubagentException("Caller agent is required.", SubagentErrorCodes.Unauthorized);

        if (_activations.TryGetValue(caller.Session.Id, out var act))
            return act.RootAgent;
        if (_rootByMemberId.TryGetValue(caller.Session.Id, out var root))
            return root;

        if (DefContext.TryGet(AgentKeys.Agents, out var registry))
        {
            var live = registry.Get(caller.Session.Id);
            if (live is not null && !ReferenceEquals(live, caller))
                throw new SubagentException("Caller is not the live agent instance.", SubagentErrorCodes.Unauthorized);
        }

        return caller;
    }

    public SubagentMemberNames NamesOf(IAgent agent)
    {
        var root = RootOf(agent);
        if (ReferenceEquals(root, agent))
            return new SubagentMemberNames(SubagentConstants.RootName, null);
        if (_activations.TryGetValue(agent.Session.Id, out var act))
            return new SubagentMemberNames(act.DisplayName, act.CreatorName);
        return new SubagentMemberNames(agent.Session.Id, SubagentConstants.RootName);
    }

    public ValueTask<string> ResolveNameAsync(IAgent caller, string reference, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var trimmed = reference?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            throw new SubagentException("Agent name cannot be empty.", SubagentErrorCodes.AgentNameNotFound);

        var root = RootOf(caller);
        if (string.Equals(trimmed, SubagentConstants.RootName, StringComparison.Ordinal))
            return ValueTask.FromResult(root.Session.Id);

        var isSlashPath = trimmed.Contains('/');
        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var currentSessionId = root.Session.Id;
        var matchedPath = true;

        foreach (var seg in segments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var catalog = ReadCatalog(currentSessionId);
            var match = catalog.FirstOrDefault(e =>
                string.Equals(e.Label, seg, StringComparison.Ordinal) ||
                string.Equals(e.ChildId, seg, StringComparison.Ordinal));
            if (match is null) { matchedPath = false; break; }
            currentSessionId = match.ChildId;
        }

        if (matchedPath) return ValueTask.FromResult(currentSessionId);
        if (!isSlashPath) return ValueTask.FromResult(trimmed);
        throw new SubagentException($"No agent found at path '{trimmed}'.", SubagentErrorCodes.AgentNameNotFound);
    }

    public async ValueTask<SubagentActivation> StartActivationAsync(SubagentStartRequest request)
    {
        request.CancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.Task))
            throw new SubagentException("Subagent task prompt must be non-empty.", SubagentErrorCodes.InvalidRequest);

        var provider = GetProvider(request.ProviderName)
            ?? throw new SubagentException($"Subagent provider '{request.ProviderName}' is not registered.", SubagentErrorCodes.ProviderNotFound);
        ValidateCapabilities(provider, request);

        var root = RootOf(request.Parent);
        if (_drainingRoots.ContainsKey(root.Session.Id))
            throw new SubagentException("Subagent tree is draining; new activations are closed.", SubagentErrorCodes.DeliveryUnavailable);

        var childDepth = request.Parent.Session.Header.DelegationDepth + 1;
        var maxDepth = ResolveMaxDepth(request.MaxDepth);
        if (maxDepth is { } limit && childDepth > limit)
            throw new SubagentException(
                $"Delegation depth {childDepth} exceeds maximum allowed depth {limit}.",
                SubagentErrorCodes.MaxDepthExceeded);

        var childId = string.IsNullOrWhiteSpace(request.ReservedChildId)
            ? $"sub_{Guid.NewGuid():N}"
            : request.ReservedChildId;
        var parentNames = NamesOf(request.Parent);
        var sanitizedLabel = SanitizeLabel(request.Name);
        var displayName = ComputeDisplayName(parentNames.Name, sanitizedLabel, childId);
        var resolvedCwd = string.IsNullOrWhiteSpace(request.Cwd)
            ? request.Parent.Session.Header.Cwd
            : Path.GetFullPath(request.Cwd);
        var isLocal = provider.PrepareContinuable is not null;

        if (request.OutputSchema is { } schema)
            JsonSchemaValidator.AssertObjectJsonSchema(schema);

        lock (_gate)
        {
            var activeInTree = _activations.Values.Count(a => ReferenceEquals(a.RootAgent, root) && !a.Disposed);
            if (activeInTree >= config.MaxActiveChildrenPerTree)
                throw new SubagentException(
                    $"Active subagent capacity ({config.MaxActiveChildrenPerTree}) exceeded for tree '{root.Session.Id}'.",
                    SubagentErrorCodes.CapacityExceeded);
            if (_activations.ContainsKey(childId))
                throw new SubagentException($"Subagent child id '{childId}' is already active.", SubagentErrorCodes.InvalidRequest);
        }

        var activation = new ManagedActivation
        {
            ChildId = childId,
            ProviderName = provider.Name,
            ParentSessionId = request.Parent.Session.Id,
            RootAgent = root,
            DisplayName = displayName,
            CreatorName = parentNames.Name,
            IsLocal = isLocal,
            Delivery = request.Delivery,
            StructuredCapture = isLocal && request.OutputSchema is { } outSchema
                ? new StructuredOutputCapture(outSchema)
                : null
        };

        if (!_activations.TryAdd(childId, activation))
            throw new SubagentException($"Subagent child id '{childId}' collided.", SubagentErrorCodes.InvalidRequest);
        _rootByMemberId[childId] = root;

        try
        {
            return isLocal
                ? await StartLocalActivationAsync(provider, request, activation, resolvedCwd, childDepth, sanitizedLabel).ConfigureAwait(false)
                : await StartExternalActivationAsync(provider, request, activation, resolvedCwd, childDepth, sanitizedLabel).ConfigureAwait(false);
        }
        catch
        {
            _activations.TryRemove(childId, out _);
            _rootByMemberId.TryRemove(childId, out _);
            activation.RunCts.Dispose();
            throw;
        }
    }

    private async ValueTask<SubagentActivation> StartLocalActivationAsync(
        ISubagentProvider provider,
        SubagentStartRequest request,
        ManagedActivation activation,
        string resolvedCwd,
        int childDepth,
        string? label)
    {
        var spec = await provider.PrepareContinuable!(new ContinuableCreateRequest(
            SessionId: activation.ChildId,
            Parent: request.Parent,
            Cwd: resolvedCwd,
            DelegationDepth: childDepth,
            CancellationToken: request.CancellationToken)).ConfigureAwait(false);

        request.Parent.Session.Append(
            SubagentEventTypes.CatalogAdd,
            new SubagentCatalogEntry(
                ChildId: activation.ChildId,
                ParentSessionId: request.Parent.Session.Id,
                Provider: provider.Name,
                Mode: "local",
                Depth: childDepth,
                Label: label));

        var agents = DefContext.Get(AgentKeys.Agents);
        var childProvider = request.ProviderOverride ?? provider.AgentRouteDefaults?.Provider;
        var childModel = request.ModelOverride ?? provider.AgentRouteDefaults?.Model;

        var handle = await agents.CreateAsync(new CreateAgentOptions(
            SessionId: activation.ChildId,
            Cwd: resolvedCwd,
            AgentOptions: new AgentOptions(Provider: childProvider, Model: childModel),
            Seed: spec.Seed,
            InheritedEventCount: spec.InheritedEventCount ?? 0,
            IsSeeded: spec.IsSeeded,
            Origin: SubagentConstants.Origin,
            ParentSession: request.Parent.Session.Id,
            DelegationDepth: childDepth,
            AgentPreset: request.AgentPreset,
            Setup: (childCtx, _) =>
            {
                if (request.ToolFilter is { } filter && childCtx.TryGet(ToolsKeys.Tools, out var tools))
                {
                    var effectiveFilter = activation.StructuredCapture is not null
                        ? StructuredOutputCapture.MergeToolFilter(filter)
                        : filter;
                    if (effectiveFilter.Allow is { Count: > 0 } allow)
                        tools.Restrict(allow);
                    if (effectiveFilter.Deny is { Count: > 0 } deny)
                        tools.Guard(req => ValueTask.FromResult<PreToolDecision.Deny?>(
                            deny.Contains(req.Name, StringComparer.Ordinal)
                                ? new PreToolDecision.Deny($"Tool '{req.Name}' is denied for this subagent.")
                                : null));
                }

                activation.StructuredCapture?.Install(childCtx);
            })).ConfigureAwait(false);

        activation.LocalHandle = handle;
        EmitScopedStart(activation);

        var initialMsg = new UserMessage(
            Id: $"msg_sub_{Guid.NewGuid():N}",
            Content: [new TextBlock(request.Task)],
            Source: new UserMessageSource(SubagentConstants.MessageSourceKind, activation.CreatorName ?? SubagentConstants.RootName));

        handle.Agent.Followup(initialMsg);
        activation.ActiveWorkTask = ObserveLocalTurnAsync(activation, handle.Agent, request.Parent);

        return new SubagentActivation(
            ChildId: activation.ChildId,
            Name: activation.DisplayName,
            MessageId: initialMsg.Id,
            Result: activation.ResultTcs.Task,
            DisposeAsync: () => DisposeActivationAsync(activation));
    }

    private async ValueTask<SubagentActivation> StartExternalActivationAsync(
        ISubagentProvider provider,
        SubagentStartRequest request,
        ManagedActivation activation,
        string resolvedCwd,
        int childDepth,
        string? label)
    {
        if (request.Delivery == SubagentDeliveryMode.Parent)
        {
            request.Parent.Session.Append(
                SubagentEventTypes.CatalogAdd,
                new SubagentCatalogEntry(
                    ChildId: activation.ChildId,
                    ParentSessionId: request.Parent.Session.Id,
                    Provider: provider.Name,
                    Mode: "external",
                    Depth: childDepth,
                    Label: label));
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.CancellationToken, activation.RunCts.Token);
        var run = await provider.Start!(new ResolvedSubagentStartRequest(
            ChildId: activation.ChildId,
            Parent: request.Parent,
            Task: request.Task,
            Cwd: resolvedCwd,
            DelegationDepth: childDepth,
            Name: label,
            ToolFilter: request.ToolFilter,
            ProviderOverride: request.ProviderOverride,
            ModelOverride: request.ModelOverride,
            AgentPreset: request.AgentPreset,
            OutputSchema: request.OutputSchema,
            CancellationToken: linked.Token)).ConfigureAwait(false);

        activation.ExternalRun = run;
        EmitScopedStart(activation);
        activation.ActiveWorkTask = ObserveExternalRunAsync(activation, run, request.Parent);

        return new SubagentActivation(
            ChildId: activation.ChildId,
            Name: activation.DisplayName,
            MessageId: null,
            Result: activation.ResultTcs.Task,
            DisposeAsync: () => DisposeActivationAsync(activation));
    }

    private async Task ObserveLocalTurnAsync(ManagedActivation activation, IAgent child, IAgent parent)
    {
        SubagentResult result;
        try
        {
            await child.WhenIdleAsync().ConfigureAwait(false);
            result = ExtractLocalResult(child.Session);

            if (activation.StructuredCapture is { } capture)
            {
                if (capture.TryGetCaptured(out var capturedValue))
                    result = result with { Structured = capturedValue };
                else if (result.StopReason == SubagentStopReasons.Completed)
                {
                    result = new SubagentResult(
                        Output: result.Output,
                        StopReason: SubagentStopReasons.Error,
                        Structured: null,
                        Diagnostic: "Subagent completed without submitting a valid structured output matching the requested outputSchema.");
                }
            }
        }
        catch (Exception ex)
        {
            result = new SubagentResult([], SubagentStopReasons.Error, Diagnostic: TruncateDiagnostic(ex.Message));
        }
        await SettleActivationAsync(activation, result, parent).ConfigureAwait(false);
    }

    private async Task ObserveExternalRunAsync(ManagedActivation activation, ISubagentRun run, IAgent parent)
    {
        SubagentResult result;
        try
        {
            result = await run.Result.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = new SubagentResult([], SubagentStopReasons.Aborted, Diagnostic: "External subagent cancelled.");
        }
        catch (Exception ex)
        {
            result = new SubagentResult([], SubagentStopReasons.Error, Diagnostic: TruncateDiagnostic(ex.Message));
        }
        await SettleActivationAsync(activation, result, parent).ConfigureAwait(false);
    }

    private async Task SettleActivationAsync(ManagedActivation activation, SubagentResult result, IAgent parent)
    {
        if (activation.Settled) return;
        activation.Settled = true;

        var endInfo = new SubagentRunEndInfo(
            Provider: activation.ProviderName,
            Id: activation.ChildId,
            ParentSessionId: activation.ParentSessionId,
            Local: activation.IsLocal,
            StopReason: result.StopReason,
            LastAssistantMessage: result.Output.Count > 0 ? result.Output : null,
            Diagnostic: TruncateDiagnostic(result.Diagnostic));

        DefContext.Root.Events.Emit(
            SubagentKeys.End,
            endInfo,
            ScopeRuntime.Target<object>(ScopeKeyOf(activation.RootAgent)));

        if (activation.Delivery == SubagentDeliveryMode.Parent && !_drainingRoots.ContainsKey(activation.RootAgent.Session.Id))
        {
            try
            {
                var notice = new UserMessage(
                    Id: $"msg_sub_done_{Guid.NewGuid():N}",
                    Content: [new TextBlock(FormatParentCompletionNotice(activation, result))],
                    Source: new UserMessageSource(SubagentConstants.NoticeSourceKind, activation.DisplayName));
                parent.Followup(notice);
            }
            catch
            {
                // Parent may already be disposed; never drop the captured result.
            }
        }

        if (!activation.IsLocal && activation.ExternalRun is { } ext)
        {
            try { await ext.DisposeAsync().ConfigureAwait(false); } catch { }
            activation.Disposed = true;
            _activations.TryRemove(activation.ChildId, out _);
        }

        if (activation.StructuredCapture is not null && activation.LocalHandle is { } structuredLocal)
        {
            try { await structuredLocal.DisposeAsync().ConfigureAwait(false); } catch { }
            activation.Disposed = true;
            _activations.TryRemove(activation.ChildId, out _);
        }

        activation.ResultTcs.TrySetResult(result);
    }

    public async ValueTask<string> SendMessageAsync(
        IAgent sender,
        string targetSessionId,
        IReadOnlyList<ContentBlock> content,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = RootOf(sender);
        var senderNames = NamesOf(sender);

        IAgent targetAgent;
        if (string.Equals(targetSessionId, root.Session.Id, StringComparison.Ordinal))
        {
            targetAgent = root;
        }
        else if (_activations.TryGetValue(targetSessionId, out var active))
        {
            if (!ReferenceEquals(active.RootAgent, root))
                throw new SubagentException($"Target '{targetSessionId}' belongs to a different subagent tree.", SubagentErrorCodes.Unauthorized);
            if (!active.IsLocal || active.LocalHandle is null)
                throw new SubagentException($"External subagent '{targetSessionId}' cannot receive follow-up messages.", SubagentErrorCodes.NotResumable);
            if (active.StructuredCapture is not null)
                throw new SubagentException(
                    $"Subagent '{targetSessionId}' was started with outputSchema; structured capture closes follow-up input for this activation.",
                    SubagentErrorCodes.NotResumable);
            targetAgent = active.LocalHandle.Agent;
        }
        else
        {
            var descendants = await ListDescendantsAsync(root.Session.Id, cancellationToken).ConfigureAwait(false);
            var entry = descendants.FirstOrDefault(d => string.Equals(d.ChildId, targetSessionId, StringComparison.Ordinal));
            if (entry is null)
                throw new SubagentException($"Target '{targetSessionId}' is not in the caller's subagent tree.", SubagentErrorCodes.Unauthorized);
            if (entry.Mode != "local")
                throw new SubagentException($"Target '{targetSessionId}' (mode: {entry.Mode}) cannot be resumed.", SubagentErrorCodes.NotResumable);

            var handle = await DefContext.Get(AgentKeys.Agents)
                .ResumeAsync(new ResumeAgentOptions(targetSessionId, CancellationToken: cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            var resumed = new ManagedActivation
            {
                ChildId = targetSessionId,
                ProviderName = entry.Provider,
                ParentSessionId = entry.ParentSessionId,
                RootAgent = root,
                DisplayName = entry.Name,
                CreatorName = null,
                IsLocal = true,
                Delivery = SubagentDeliveryMode.Parent,
                LocalHandle = handle
            };
            _activations[targetSessionId] = resumed;
            _rootByMemberId[targetSessionId] = root;
            targetAgent = handle.Agent;
        }

        var msg = new UserMessage(
            Id: $"msg_sub_send_{Guid.NewGuid():N}",
            Content: content,
            Source: new UserMessageSource(SubagentConstants.MessageSourceKind, senderNames.Name));

        if (targetAgent.Status == AgentStatus.Running) targetAgent.Steer(msg);
        else targetAgent.Followup(msg);

        if (_activations.TryGetValue(targetSessionId, out var act) && act.IsLocal && act.Settled)
        {
            act.Settled = false;
            var directParent = DefContext.Get(AgentKeys.Agents).Get(act.ParentSessionId) ?? root;
            act.ActiveWorkTask = ObserveLocalTurnAsync(act, targetAgent, directParent);
        }

        return msg.Id;
    }

    public void Interrupt(string targetSessionId, IAgent? ancestorAuthority, bool trustedUser = false)
    {
        if (!_activations.TryGetValue(targetSessionId, out var act))
            return;

        if (!trustedUser)
        {
            if (ancestorAuthority is null || !IsAncestorOf(ancestorAuthority.Session.Id, targetSessionId))
                throw new SubagentException($"Caller does not own live subagent '{targetSessionId}'.", SubagentErrorCodes.Unauthorized);
        }

        if (act.IsLocal && act.LocalHandle is { } local)
            local.Agent.Cancel(new AgentCancelCause("interrupted"));
        else
            act.ExternalRun?.Interrupt();

        try { act.RunCts.Cancel(); } catch (ObjectDisposedException) { }
    }

    public async ValueTask<bool> WaitForTreeWorkAsync(IAgent root)
    {
        var active = _activations.Values
            .Where(a => ReferenceEquals(a.RootAgent, root) && !a.Disposed)
            .ToList();

        var joined = false;
        foreach (var act in active)
        {
            if (act.IsLocal && act.LocalHandle is { } local)
            {
                if (local.Agent.Status == AgentStatus.Running || !act.Settled)
                {
                    joined = true;
                    await local.Agent.WhenIdleAsync().ConfigureAwait(false);
                    if (act.ActiveWorkTask is { } t) await t.ConfigureAwait(false);
                }
            }
            else if (act.ActiveWorkTask is { } extTask && !extTask.IsCompleted)
            {
                joined = true;
                await extTask.ConfigureAwait(false);
            }
        }
        return joined;
    }

    public async ValueTask DrainDescendantsAsync(IReadOnlyList<IAgent> roots)
    {
        var rootSet = new HashSet<string>(roots.Select(r => r.Session.Id), StringComparer.Ordinal);
        foreach (var id in rootSet) _drainingRoots[id] = true;

        var failures = new List<Exception>();
        var targets = _activations.Values
            .Where(a => rootSet.Contains(a.RootAgent.Session.Id))
            .OrderByDescending(a => a.LocalHandle?.Agent.Session.Header.DelegationDepth ?? 1)
            .ToList();

        foreach (var act in targets)
        {
            try { await DisposeActivationAsync(act).ConfigureAwait(false); }
            catch (Exception ex) { failures.Add(ex); }
        }

        if (failures.Count == 1) throw failures[0];
        if (failures.Count > 1) throw new AggregateErrorException("Subagent tree teardown failed.", failures);
    }

    public ValueTask<IReadOnlyList<SubagentDescendantEntry>> ListDescendantsAsync(
        string rootSessionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var results = new List<SubagentDescendantEntry>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { rootSessionId };

        void Traverse(string parentId, string parentNamePrefix, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entries = ReadCatalog(parentId);
            foreach (var entry in entries)
            {
                if (!visited.Add(entry.ChildId)) continue;
                var childName = ComputeDisplayName(parentNamePrefix, entry.Label, entry.ChildId);
                var subEntries = entry.Mode == "external" ? [] : ReadCatalog(entry.ChildId);
                results.Add(new SubagentDescendantEntry(
                    ChildId: entry.ChildId,
                    ParentSessionId: parentId,
                    Name: childName,
                    Provider: entry.Provider,
                    Mode: entry.Mode,
                    Depth: depth,
                    HasChildren: subEntries.Count > 0,
                    Activity: GetActivity(entry.ChildId)));
                if (entry.Mode != "external")
                    Traverse(entry.ChildId, childName, depth + 1);
            }
        }

        Traverse(rootSessionId, SubagentConstants.RootName, depth: 1);
        return ValueTask.FromResult<IReadOnlyList<SubagentDescendantEntry>>(results);
    }

    private async ValueTask DisposeActivationAsync(ManagedActivation act)
    {
        if (act.Disposed) return;
        act.Disposed = true;
        try { act.RunCts.Cancel(); } catch (ObjectDisposedException) { }

        try
        {
            if (act.LocalHandle is { } local) await local.DisposeAsync().ConfigureAwait(false);
            if (act.ExternalRun is { } ext) await ext.DisposeAsync().ConfigureAwait(false);
            if (act.ActiveWorkTask is { } task) await task.ConfigureAwait(false);
        }
        finally
        {
            _activations.TryRemove(act.ChildId, out _);
            _rootByMemberId.TryRemove(act.ChildId, out _);
            act.RunCts.Dispose();
        }
    }

    private IReadOnlyList<SubagentCatalogEntry> ReadCatalog(string sessionId)
    {
        var sessions = DefContext.Get(Dsh.Core.Session.SessionKeys.Sessions);
        var session = sessions.Get(sessionId);
        if (session is null) return [];

        var list = new List<SubagentCatalogEntry>();
        foreach (var ev in session.SnapshotEvents())
        {
            if (ev.Type == SubagentEventTypes.CatalogAdd)
                list.Add(LosslessJson.Deserialize<SubagentCatalogEntry>(ev.Data));
        }
        return list;
    }

    private string GetActivity(string childId)
    {
        if (_activations.TryGetValue(childId, out var act))
        {
            if (act.IsLocal && act.LocalHandle is { } local)
                return local.Agent.Status == AgentStatus.Running ? "running" : "inactive";
            return !act.Settled ? "running" : "inactive";
        }
        return "inactive";
    }

    private bool IsAncestorOf(string candidateAncestorId, string targetSessionId)
    {
        var current = targetSessionId;
        var guard = 0;
        while (_activations.TryGetValue(current, out var act) && guard++ < 64)
        {
            if (string.Equals(act.ParentSessionId, candidateAncestorId, StringComparison.Ordinal)) return true;
            if (string.Equals(act.RootAgent.Session.Id, candidateAncestorId, StringComparison.Ordinal)) return true;
            current = act.ParentSessionId;
        }
        return false;
    }

    private void EmitScopedStart(ManagedActivation act) =>
        DefContext.Root.Events.Emit(
            SubagentKeys.Start,
            new SubagentRunInfo(act.ProviderName, act.ChildId, act.ParentSessionId, act.DisplayName, act.IsLocal),
            ScopeRuntime.Target<object>(ScopeKeyOf(act.RootAgent)));

    private static void ValidateCapabilities(ISubagentProvider provider, SubagentStartRequest req)
    {
        if (req.Cwd is not null && !provider.Capabilities.HasFlag(SubagentCapabilities.Cwd))
            throw new SubagentException($"Provider '{provider.Name}' does not support cwd override.", SubagentErrorCodes.UnsupportedCapability);
        if (req.ToolFilter is not null && !provider.Capabilities.HasFlag(SubagentCapabilities.ToolFilter))
            throw new SubagentException($"Provider '{provider.Name}' does not support tool filtering.", SubagentErrorCodes.UnsupportedCapability);
        if ((req.ProviderOverride is not null || req.ModelOverride is not null) && !provider.Capabilities.HasFlag(SubagentCapabilities.AgentOptions))
            throw new SubagentException($"Provider '{provider.Name}' does not support model/provider overrides.", SubagentErrorCodes.UnsupportedCapability);
        if (req.OutputSchema is not null && !provider.Capabilities.HasFlag(SubagentCapabilities.OutputSchema))
            throw new SubagentException($"Provider '{provider.Name}' does not support structured outputSchema.", SubagentErrorCodes.UnsupportedCapability);
        if (req.AgentPreset is not null && !provider.Capabilities.HasFlag(SubagentCapabilities.AgentPreset))
            throw new SubagentException($"Provider '{provider.Name}' does not support independent agentPreset.", SubagentErrorCodes.UnsupportedCapability);
    }

    private static SubagentResult ExtractLocalResult(SessionModel session)
    {
        IReadOnlyList<ContentBlock> lastOutput = [];
        var stopReason = SubagentStopReasons.Completed;
        var events = session.SnapshotEvents();

        for (var i = events.Count - 1; i >= 0; i--)
        {
            var ev = events[i];
            if (ev.Type == Dsh.Core.Session.SessionEventTypes.TurnEnd && stopReason == SubagentStopReasons.Completed)
            {
                stopReason = LosslessJson.Deserialize<Dsh.Core.Session.TurnEndData>(ev.Data).Reason.Kind;
            }
            else if (ev.Type == Dsh.Core.Session.SessionEventTypes.AssistantMessage && lastOutput.Count == 0)
            {
                var msg = LosslessJson.Deserialize<Dsh.Core.Session.AssistantMessageEventData>(ev.Data);
                if (msg.Message.Content.Count > 0) lastOutput = msg.Message.Content;
            }
        }
        return new SubagentResult(lastOutput, stopReason);
    }

    private static string FormatParentCompletionNotice(ManagedActivation act, SubagentResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[subagent completed: {act.DisplayName} (id: {act.ChildId}, status: {result.StopReason})]");
        if (!string.IsNullOrWhiteSpace(result.Diagnostic)) sb.AppendLine($"Diagnostic: {result.Diagnostic}");
        var text = string.Join("\n", result.Output.OfType<TextBlock>().Select(b => b.Text)).Trim();
        sb.Append(text.Length > 0 ? text : "(subagent produced no assistant text)");

        if (result.Structured is { } structured)
        {
            sb.AppendLine();
            sb.AppendLine("Structured output:");
            sb.Append(structured.GetRawText());
        }

        return sb.ToString();
    }

    private static string? SanitizeLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var cleaned = raw.Trim().Replace('/', '-');
        return string.Equals(cleaned, SubagentConstants.RootName, StringComparison.OrdinalIgnoreCase) ? null : cleaned;
    }

    private static string ComputeDisplayName(string parentName, string? label, string childId)
    {
        if (string.IsNullOrWhiteSpace(label)) return childId;
        return string.Equals(parentName, SubagentConstants.RootName, StringComparison.Ordinal)
            ? label
            : $"{parentName}/{label}";
    }

    private static string? TruncateDiagnostic(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var bytes = Encoding.UTF8.GetBytes(text);
        return bytes.Length <= SubagentConstants.MaxDiagnosticBytes
            ? text
            : Encoding.UTF8.GetString(bytes, 0, SubagentConstants.MaxDiagnosticBytes);
    }

    public async ValueTask DisposeAsync()
    {
        var roots = _activations.Values.Select(a => a.RootAgent).Distinct().ToList();
        if (roots.Count > 0) await DrainDescendantsAsync(roots).ConfigureAwait(false);
    }
}
