using System.Collections.Concurrent;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Sdk.Server;
using Dsh.Session.Persistence;
using Dsh.Subagent.Core;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Acp.Server;

public sealed record AcpServerConfig(
    string DefaultProvider = "",
    string DefaultModel = "",
    string? DefaultReasoningEffort = null,
    IReadOnlyList<string>? AdvertisedModels = null,
    IReadOnlyList<string>? AdvertisedReasoningEfforts = null);

public sealed class AcpServerBridge : IAsyncDisposable
{
    private sealed class AcpSessionRecord(
        string sessionId,
        AgentHandle handle,
        ISessionHandle? persistenceHandle,
        IAsyncDisposable? mcpBinding,
        string cwd,
        string provider,
        string model,
        string? reasoningEffort)
    {
        public string SessionId { get; } = sessionId;
        public AgentHandle Handle { get; } = handle;
        public ISessionHandle? PersistenceHandle { get; } = persistenceHandle;
        public IAsyncDisposable? McpBinding { get; set; } = mcpBinding;
        public string Cwd { get; } = cwd;
        public string Provider { get; set; } = provider;
        public string Model { get; set; } = model;
        public string? ReasoningEffort { get; set; } = reasoningEffort;
        public SemaphoreSlim PromptGate { get; } = new(1, 1);
        public volatile bool PromptActive;
        public volatile bool CancelRequested;
        public volatile bool SuppressUpdates;
        public int PromptStartSeq;
    }

    private readonly HarnessContext _ctx;
    private readonly AcpServerConfig _config;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly ConcurrentDictionary<string, AcpSessionRecord> _sessions = new(StringComparer.Ordinal);
    private readonly List<EffectHandle> _subscriptions = [];
    private readonly Lock _gate = new();

    private AcpStdioTransport? _transport;
    private bool _initialized;
    private bool _shuttingDown;
    private Task? _shutdownTask;

    public AcpServerBridge(HarnessContext ctx, AcpServerConfig? config = null)
    {
        _ctx = ctx;
        _config = config ?? new AcpServerConfig();
        InstallEventBridges();
    }

    public void AttachTransport(AcpStdioTransport transport) => _transport = transport;

    private void InstallEventBridges()
    {
        _subscriptions.Add(_ctx.On<AssistantStreamPayload>(
            AgentKeys.AssistantStream,
            payload =>
            {
                if (_transport is null) return;
                if (!_sessions.TryGetValue(payload.Agent.Id, out var rec) || !rec.PromptActive || rec.SuppressUpdates)
                    return;
                if (payload.Frame is not AssistantStreamChunkFrame frame) return;

                AcpUpdateBody? update = frame.Chunk switch
                {
                    TextDeltaChunk td when td.Text.Length > 0 =>
                        new AcpUpdateBody("agent_message_chunk", Content: new AcpContentBlock("text", td.Text)),
                    ReasoningDeltaChunk rd when rd.Text.Length > 0 =>
                        new AcpUpdateBody("agent_thought_chunk", Content: new AcpContentBlock("text", rd.Text)),
                    _ => null
                };
                if (update is not null)
                    _ = _transport.NotifyAsync(AcpMethods.SessionUpdate, new AcpSessionUpdateNotification(rec.SessionId, update));
            },
            new EventOptions(Global: true)));

        _subscriptions.Add(_ctx.On<(SessionModel Session, SessionEvent Event)>(
            SessionKeys.Event,
            pair =>
            {
                if (_transport is null) return;
                if (!_sessions.TryGetValue(pair.Session.Id, out var rec) || !rec.PromptActive || rec.SuppressUpdates)
                    return;

                if (pair.Event.Type == SessionEventTypes.ToolCall)
                {
                    var root = pair.Event.Data;
                    var callId = TryGetString(root, "callId") ?? $"tc_{pair.Event.Seq}";
                    var name = TryGetString(root, "name") ?? TryGetString(root, "toolName") ?? "tool";
                    JsonElement? args = root.TryGetProperty("arguments", out var a)
                        ? a.Clone()
                        : root.TryGetProperty("args", out var a2) ? a2.Clone() : null;
                    _ = _transport.NotifyAsync(
                        AcpMethods.SessionUpdate,
                        new AcpSessionUpdateNotification(
                            rec.SessionId,
                            new AcpUpdateBody("tool_call", ToolCallId: callId, Title: name, Status: "in_progress", RawInput: args)));
                }
                else if (pair.Event.Type == SessionEventTypes.ToolResult)
                {
                    var root = pair.Event.Data;
                    var callId = TryGetString(root, "toolCallId") ?? TryGetString(root, "callId") ?? $"tc_{pair.Event.Seq}";
                    _ = _transport.NotifyAsync(
                        AcpMethods.SessionUpdate,
                        new AcpSessionUpdateNotification(
                            rec.SessionId,
                            new AcpUpdateBody("tool_call_update", ToolCallId: callId, Status: "completed")));
                }
            },
            new EventOptions(Global: true)));

        _subscriptions.Add(_ctx.On<ApprovalWaterfallPayload, string?>(
            SdkServerSeamKeys.ApprovalRequest,
            async (payload, next) =>
            {
                if (_transport is null || !TryResolveOwnedRootSessionId(payload.Agent, out var rootSessionId))
                    return await next().ConfigureAwait(false);

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(payload.CancellationToken, _lifetimeCts.Token);
                var permReq = new AcpRequestPermissionRequest(
                    rootSessionId,
                    new AcpPermissionToolCall(
                        payload.CallId ?? $"perm_{Guid.NewGuid():N}",
                        string.IsNullOrWhiteSpace(payload.Reason) ? payload.ToolName : $"{payload.ToolName}: {payload.Reason}",
                        "execute",
                        payload.Detail),
                    [
                        new AcpPermissionOption("allow_once", "Allow once", "allow_once"),
                        new AcpPermissionOption("reject_once", "Reject once", "reject_once")
                    ]);

                try
                {
                    var reply = await _transport.RequestAsync<AcpRequestPermissionRequest, AcpRequestPermissionResponse>(
                        AcpMethods.SessionRequestPermission, permReq, linked.Token).ConfigureAwait(false);
                    return reply.Outcome.Outcome switch
                    {
                        "selected" when reply.Outcome.OptionId == "allow_once" => "allowed-once",
                        "selected" when reply.Outcome.OptionId == "reject_once" => "rejected",
                        "cancelled" => "cancelled",
                        _ => "rejected"
                    };
                }
                catch (OperationCanceledException) { return "cancelled"; }
                catch { return "rejected"; }
            },
            new EventOptions(Global: true)));
    }

    public Task<JsonElement?> HandleRequestAsync(string method, JsonElement? parameters, CancellationToken ct) =>
        method switch
        {
            AcpMethods.Initialize => Serialize(HandleInitializeAsync(RequireParams<AcpInitializeRequest>(parameters, method), ct)),
            AcpMethods.SessionNew => Serialize(HandleSessionNewAsync(RequireParams<AcpNewSessionRequest>(parameters, method), ct)),
            AcpMethods.SessionList => Serialize(ListSessionsAsync(parameters, ct)),
            AcpMethods.SessionResume => Serialize(HandleSessionResumeAsync(RequireParams<AcpResumeSessionRequest>(parameters, method), ct)),
            AcpMethods.SessionSetConfigOption => Serialize(HandleSetConfigOptionAsync(RequireParams<AcpSetConfigOptionRequest>(parameters, method))),
            AcpMethods.SessionPrompt => Serialize(HandleSessionPromptAsync(RequireParams<AcpPromptRequest>(parameters, method), ct)),
            AcpMethods.SessionClose => Serialize(HandleSessionCloseAsync(RequireParams<AcpCloseSessionRequest>(parameters, method))),
            _ => throw new AcpRpcException(-32601, $"Unsupported ACP method '{method}'.")
        };

    private async Task<AcpListSessionsResponse> ListSessionsAsync(JsonElement? parameters, CancellationToken ct) =>
        await HandleSessionListAsync(
            parameters is { ValueKind: JsonValueKind.Object }
                ? LosslessJson.Deserialize<AcpListSessionsRequest>(parameters.Value)
                : new AcpListSessionsRequest(),
            ct).ConfigureAwait(false);

    private static async Task<JsonElement?> Serialize<T>(Task<T> task) =>
        LosslessJson.SerializeToElement(await task.ConfigureAwait(false));

    private static async Task<JsonElement?> Serialize<T>(ValueTask<T> task) =>
        LosslessJson.SerializeToElement(await task.ConfigureAwait(false));

    public void HandleNotification(string method, JsonElement? parameters)
    {
        if (method != AcpMethods.SessionCancel || parameters is not { ValueKind: JsonValueKind.Object }) return;
        try
        {
            var cancel = LosslessJson.Deserialize<AcpCancelNotification>(parameters.Value);
            if (_sessions.TryGetValue(cancel.SessionId, out var rec))
            {
                rec.CancelRequested = true;
                rec.Handle.Agent.Cancel(new AgentCancelCause("cancelled", "ACP session/cancel"));
            }
        }
        catch { }
    }

    private async Task<AcpInitializeResponse> HandleInitializeAsync(AcpInitializeRequest req, CancellationToken ct)
    {
        if (req.ProtocolVersion < 1)
            throw new AcpRpcException(-32602, $"Unsupported ACP protocolVersion {req.ProtocolVersion}.");
        lock (_gate)
        {
            if (_shuttingDown) throw new AcpRpcException(-32000, "ACP server is shutting down.");
            if (_initialized) throw new AcpRpcException(-32600, "ACP server is already initialized.");
        }

        await EnsureDefaultModelRouteReadyAsync(ct).ConfigureAwait(false);
        lock (_gate) { _initialized = true; }

        var hasPersistence = _ctx.TryGet(PersistenceKeys.SessionPersistence) is not null;
        return new AcpInitializeResponse(
            1,
            new AcpAgentCapabilities(
                LoadSession: false,
                PromptCapabilities: new AcpPromptCapabilities(Image: true),
                McpCapabilities: new AcpMcpCapabilities(),
                SessionCapabilities: new AcpSessionCapabilities(
                    List: hasPersistence ? new AcpSessionCapabilityEntry() : null,
                    Resume: hasPersistence ? new AcpSessionCapabilityEntry() : null,
                    Close: new AcpSessionCapabilityEntry())),
            new AcpPeerInfo("dsh-acp", "1.0.0"));
    }

    private async Task<AcpNewSessionResponse> HandleSessionNewAsync(AcpNewSessionRequest req, CancellationToken ct)
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(req.Cwd) || !Path.IsPathRooted(req.Cwd))
            throw new AcpRpcException(-32602, "session/new requires an absolute cwd path.");

        var record = await OpenSessionAsync(
            $"acp_{Guid.NewGuid():N}", Path.GetFullPath(req.Cwd), req.McpServers, false, ct).ConfigureAwait(false);
        return new AcpNewSessionResponse(record.SessionId, BuildConfigOptions(record));
    }

    private async Task<AcpListSessionsResponse> HandleSessionListAsync(AcpListSessionsRequest req, CancellationToken ct)
    {
        EnsureInitialized();
        var results = new List<AcpSessionSummary>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (_ctx.TryGet(PersistenceKeys.SessionPersistence) is { } persistence)
        {
            foreach (var info in await persistence.ListAsync(ct).ConfigureAwait(false))
            {
                if (!string.IsNullOrWhiteSpace(req.Cwd)
                    && !string.Equals(Path.GetFullPath(info.Header.Cwd), Path.GetFullPath(req.Cwd), StringComparison.Ordinal))
                    continue;
                if (seen.Add(info.SessionId))
                    results.Add(new AcpSessionSummary(info.SessionId, info.Header.Cwd));
            }
        }

        foreach (var (id, rec) in _sessions)
        {
            if (!seen.Add(id)) continue;
            if (!string.IsNullOrWhiteSpace(req.Cwd)
                && !string.Equals(rec.Cwd, Path.GetFullPath(req.Cwd), StringComparison.Ordinal))
                continue;
            results.Add(new AcpSessionSummary(id, rec.Cwd));
        }

        return new AcpListSessionsResponse(results);
    }

    private async Task<AcpResumeSessionResponse> HandleSessionResumeAsync(AcpResumeSessionRequest req, CancellationToken ct)
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(req.SessionId))
            throw new AcpRpcException(-32602, "session/resume requires a non-empty sessionId.");
        if (_sessions.TryGetValue(req.SessionId, out var live))
            return new AcpResumeSessionResponse(BuildConfigOptions(live));

        var record = await OpenSessionAsync(req.SessionId, req.Cwd, req.McpServers, true, ct).ConfigureAwait(false);
        return new AcpResumeSessionResponse(BuildConfigOptions(record));
    }

    private ValueTask<AcpSetConfigOptionResponse> HandleSetConfigOptionAsync(AcpSetConfigOptionRequest req)
    {
        EnsureInitialized();
        if (!_sessions.TryGetValue(req.SessionId, out var rec))
            throw new AcpRpcException(-32004, $"Unknown ACP session '{req.SessionId}'.");

        if (string.Equals(req.ConfigId, "model", StringComparison.Ordinal))
        {
            var advertised = GetAdvertisedModels();
            if (advertised.Count > 0 && !advertised.Contains(req.Value, StringComparer.Ordinal))
                throw new AcpRpcException(-32602, $"Model '{req.Value}' is not in the advertised model list.");
            var slash = req.Value.IndexOf('/');
            if (slash > 0 && slash < req.Value.Length - 1)
            {
                rec.Provider = req.Value[..slash];
                rec.Model = req.Value[(slash + 1)..];
            }
            else rec.Model = req.Value;
            rec.Handle.Agent.SelectModel(new ModelSelection(rec.Provider, rec.Model, rec.ReasoningEffort));
        }
        else if (string.Equals(req.ConfigId, "reasoning_effort", StringComparison.Ordinal))
        {
            if (!GetAdvertisedReasoningEfforts().Contains(req.Value, StringComparer.Ordinal))
                throw new AcpRpcException(-32602, $"Unsupported reasoning_effort '{req.Value}'.");
            rec.ReasoningEffort = req.Value == "default" ? null : req.Value;
            rec.Handle.Agent.SelectModel(new ModelSelection(rec.Provider, rec.Model, rec.ReasoningEffort));
        }
        else throw new AcpRpcException(-32602, $"Unknown config option '{req.ConfigId}'.");

        return ValueTask.FromResult(new AcpSetConfigOptionResponse(BuildConfigOptions(rec)));
    }

    private async Task<AcpPromptResponse> HandleSessionPromptAsync(AcpPromptRequest req, CancellationToken ct)
    {
        EnsureInitialized();
        if (!_sessions.TryGetValue(req.SessionId, out var rec))
            throw new AcpRpcException(-32004, $"Unknown ACP session '{req.SessionId}'.");
        if (req.Prompt is null || req.Prompt.Count == 0)
            throw new AcpRpcException(-32602, "session/prompt requires at least one content block.");
        if (!await rec.PromptGate.WaitAsync(0, ct).ConfigureAwait(false))
            throw new AcpRpcException(-32005, $"Session '{req.SessionId}' already has an active prompt.");

        try
        {
            rec.CancelRequested = false;
            rec.SuppressUpdates = false;
            rec.PromptStartSeq = rec.Handle.Agent.Session.Seq;
            rec.PromptActive = true;

            rec.Handle.Agent.Followup(new UserMessage(
                $"acp_msg_{Guid.NewGuid():N}", ConvertPromptBlocks(req.Prompt), new UserMessageSource("acp")));

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
            while (true)
            {
                await rec.Handle.Agent.WhenIdleAsync().WaitAsync(linked.Token).ConfigureAwait(false);
                var idleSeq = rec.Handle.Agent.Session.Seq;
                var waitedChildren = _ctx.TryGet(SubagentKeys.Subagents, out var subagents)
                    && await subagents.WaitForTreeWorkAsync(rec.Handle.Agent).ConfigureAwait(false);
                if (!waitedChildren && rec.Handle.Agent.Status == AgentStatus.Idle && rec.Handle.Agent.Session.Seq == idleSeq)
                    break;
            }

            if (rec.PersistenceHandle is not null)
                await rec.PersistenceHandle.FlushAsync(linked.Token).ConfigureAwait(false);

            var (stopReason, fallbackText) = InspectPromptInterval(rec.Handle.Agent.Session, rec.PromptStartSeq);
            if (!string.IsNullOrEmpty(fallbackText) && !HadStreamedText(rec.Handle.Agent.Session, rec.PromptStartSeq) && _transport is not null)
            {
                await _transport.NotifyAsync(
                    AcpMethods.SessionUpdate,
                    new AcpSessionUpdateNotification(
                        rec.SessionId,
                        new AcpUpdateBody("agent_message_chunk", Content: new AcpContentBlock("text", fallbackText))),
                    CancellationToken.None).ConfigureAwait(false);
            }

            if (rec.CancelRequested && stopReason == AcpStopReasons.EndTurn)
                stopReason = AcpStopReasons.Cancelled;
            return new AcpPromptResponse(stopReason);
        }
        catch (OperationCanceledException)
        {
            rec.Handle.Agent.Cancel(new AgentCancelCause("cancelled", "ACP prompt cancelled"));
            return new AcpPromptResponse(AcpStopReasons.Cancelled);
        }
        finally
        {
            rec.PromptActive = false;
            rec.PromptGate.Release();
        }
    }

    private async Task<AcpEmptyResponse> HandleSessionCloseAsync(AcpCloseSessionRequest req)
    {
        EnsureInitialized();
        if (_sessions.TryRemove(req.SessionId, out var rec))
            await DisposeSessionRecordAsync(rec).ConfigureAwait(false);
        return new AcpEmptyResponse();
    }

    private async Task<AcpSessionRecord> OpenSessionAsync(
        string sessionId,
        string? cwd,
        IReadOnlyList<JsonElement>? mcpServers,
        bool resumeFromPersistence,
        CancellationToken ct)
    {
        var agents = _ctx.Get(AgentKeys.Agents);
        var persistence = _ctx.TryGet(PersistenceKeys.SessionPersistence);
        ISessionHandle? writeHandle = null;
        IReadOnlyList<SessionEvent>? seed = null;
        var resolvedCwd = cwd ?? Directory.GetCurrentDirectory();

        if (persistence is not null)
        {
            if (resumeFromPersistence)
            {
                writeHandle = await persistence.OpenAsync(sessionId, SessionAccess.Write, ct).ConfigureAwait(false);
                var read = await writeHandle.ReadAsync(ct: ct).ConfigureAwait(false);
                resolvedCwd = string.IsNullOrWhiteSpace(cwd) ? writeHandle.Header.Cwd : Path.GetFullPath(cwd);
                var closers = SessionRepair.OpenTurnClosers(read.Events, "interrupted");
                if (closers.Count > 0)
                {
                    await writeHandle.AppendAsync(closers, ct).ConfigureAwait(false);
                    await writeHandle.FlushAsync(ct).ConfigureAwait(false);
                }
                var combined = new List<SessionEvent>(read.Events.Count + closers.Count);
                combined.AddRange(read.Events);
                combined.AddRange(closers);
                seed = combined;
            }
            else
            {
                writeHandle = await persistence.CreateAsync(new SessionHeader(sessionId, resolvedCwd), ct: ct).ConfigureAwait(false);
            }
        }
        else if (resumeFromPersistence)
        {
            throw new AcpRpcException(-32004, $"Cannot resume '{sessionId}': session persistence is not mounted.");
        }

        IAsyncDisposable? mcpBinding = null;
        HarnessContext? capturedAgentCtx = null;
        try
        {
            var handle = await agents.CreateAsync(new CreateAgentOptions(
                SessionId: sessionId,
                Cwd: resolvedCwd,
                AgentOptions: new AgentOptions(_config.DefaultProvider, _config.DefaultModel, _config.DefaultReasoningEffort),
                Seed: seed,
                Setup: (agentCtx, _) => capturedAgentCtx = agentCtx), ct).ConfigureAwait(false);
            try
            {
                if (mcpServers is { Count: > 0 } && capturedAgentCtx is not null && _ctx.TryGet(AcpAppKeys.McpBinder, out var binder))
                    mcpBinding = await binder.BindAsync(sessionId, capturedAgentCtx, mcpServers, ct).ConfigureAwait(false);

                if (writeHandle is not null)
                {
                    var storedCount = seed?.Count ?? 0;
                    var suffix = handle.Agent.Session.SnapshotEvents(storedCount);
                    if (suffix.Count > 0)
                    {
                        await writeHandle.AppendAsync(suffix, ct).ConfigureAwait(false);
                        await writeHandle.FlushAsync(ct).ConfigureAwait(false);
                    }
                    persistence!.AttachLiveWriter(writeHandle);
                }

                var current = handle.Agent.CurrentModel();
                var record = new AcpSessionRecord(
                    sessionId,
                    handle,
                    writeHandle,
                    mcpBinding,
                    resolvedCwd,
                    current?.Provider ?? _config.DefaultProvider,
                    current?.Model ?? _config.DefaultModel,
                    current?.ReasoningEffort ?? _config.DefaultReasoningEffort)
                {
                    SuppressUpdates = true // Never emit historical seed events during resume.
                };
                if (!_sessions.TryAdd(sessionId, record))
                    throw new AcpRpcException(-32005, $"Session '{sessionId}' is already open.");
                return record;
            }
            catch
            {
                if (mcpBinding is not null) try { await mcpBinding.DisposeAsync().ConfigureAwait(false); } catch { }
                try { await handle.DisposeAsync().ConfigureAwait(false); } catch { }
                throw;
            }
        }
        catch
        {
            if (writeHandle is not null) try { await writeHandle.CloseAsync().ConfigureAwait(false); } catch { }
            throw;
        }
    }

    public Task ShutdownAsync()
    {
        lock (_gate) { _shutdownTask ??= PerformShutdownAsync(); return _shutdownTask; }
    }

    public async ValueTask DisposeAsync() => await ShutdownAsync().ConfigureAwait(false);

    private async Task PerformShutdownAsync()
    {
        lock (_gate) { _shuttingDown = true; }
        await _lifetimeCts.CancelAsync().ConfigureAwait(false);

        for (var i = _subscriptions.Count - 1; i >= 0; i--)
            await _subscriptions[i].DisposeAsync().ConfigureAwait(false);
        _subscriptions.Clear();

        var records = _sessions.Values.ToList();
        _sessions.Clear();
        var errors = new List<Exception>();

        if (records.Count > 0 && _ctx.TryGet(SubagentKeys.Subagents, out var subagents))
        {
            try
            {
                await subagents.DrainDescendantsAsync(records.Select(r => r.Handle.Agent).ToList()).ConfigureAwait(false);
            }
            catch (Exception ex) { errors.Add(ex); }
        }

        foreach (var rec in records)
        {
            try { await DisposeSessionRecordAsync(rec).ConfigureAwait(false); }
            catch (Exception ex) { errors.Add(ex); }
        }

        _lifetimeCts.Dispose();
        if (errors.Count > 0) throw new AggregateException("ACP server teardown encountered errors.", errors);
    }

    private static async Task DisposeSessionRecordAsync(AcpSessionRecord rec)
    {
        rec.SuppressUpdates = true;
        var errors = new List<Exception>();
        try { await rec.Handle.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { errors.Add(ex); }
        if (rec.McpBinding is not null)
        {
            try { await rec.McpBinding.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { errors.Add(ex); }
        }
        if (rec.PersistenceHandle is not null)
        {
            try { await rec.PersistenceHandle.CloseAsync().ConfigureAwait(false); }
            catch (Exception ex) { errors.Add(ex); }
        }
        rec.PromptGate.Dispose();
        if (errors.Count == 1) throw errors[0];
        if (errors.Count > 1) throw new AggregateException("ACP session disposal failed.", errors);
    }

    private async Task EnsureDefaultModelRouteReadyAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_config.DefaultProvider)
            || string.Equals(_config.DefaultProvider, "unconfigured", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(_config.DefaultModel))
        {
            return;
        }

        if (!_ctx.TryGet(LlmKeys.Llm, out var llm)) return;
        await llm.PrepareCallAsync(new CallConfig(_config.DefaultProvider, _config.DefaultModel, null, _config.DefaultReasoningEffort), ct).ConfigureAwait(false);
    }

    private bool TryResolveOwnedRootSessionId(IAgent agent, out string rootSessionId)
    {
        if (_sessions.TryGetValue(agent.Id, out var direct) && ReferenceEquals(direct.Handle.Agent, agent))
        {
            rootSessionId = direct.SessionId;
            return true;
        }

        if (_ctx.TryGet(SubagentKeys.Subagents, out var subagents))
        {
            try
            {
                var root = subagents.RootOf(agent);
                if (_sessions.TryGetValue(root.Id, out var rootRec) && ReferenceEquals(rootRec.Handle.Agent, root))
                {
                    rootSessionId = rootRec.SessionId;
                    return true;
                }
            }
            catch (SubagentException ex) when (ex.Code == SubagentErrorCodes.Unauthorized) { }
        }

        rootSessionId = string.Empty;
        return false;
    }

    private IReadOnlyList<AcpSessionConfigOption> BuildConfigOptions(AcpSessionRecord rec)
    {
        var modelOptions = GetAdvertisedModels().Select(m => new AcpConfigOptionValue(m, m)).ToList();
        var effortOptions = GetAdvertisedReasoningEfforts().Select(e => new AcpConfigOptionValue(e, e)).ToList();
        return
        [
            new AcpSessionConfigOption("model", "Model", "select", rec.Model, modelOptions, "model"),
            new AcpSessionConfigOption("reasoning_effort", "Reasoning Effort", "select",
                rec.ReasoningEffort ?? "default", effortOptions, "thought_level")
        ];
    }

    private IReadOnlyList<string> GetAdvertisedModels() =>
        _config.AdvertisedModels is { Count: > 0 } list ? list : [_config.DefaultModel];

    private IReadOnlyList<string> GetAdvertisedReasoningEfforts() =>
        _config.AdvertisedReasoningEfforts is { Count: > 0 } list ? list : ["default", "low", "medium", "high"];

    private void EnsureInitialized()
    {
        if (!_initialized) throw new AcpRpcException(-32002, "ACP server is not initialized; call initialize first.");
        if (_shuttingDown) throw new AcpRpcException(-32000, "ACP server is shutting down.");
    }

    private static IReadOnlyList<ContentBlock> ConvertPromptBlocks(IReadOnlyList<AcpContentBlock> blocks)
    {
        var result = new List<ContentBlock>(blocks.Count);
        foreach (var b in blocks)
        {
            if (b.Type == "text") result.Add(new TextBlock(b.Text ?? string.Empty));
            else if (b.Type == "image" && !string.IsNullOrEmpty(b.Data))
                result.Add(new ImageBlock($"acp_img_{Guid.NewGuid():N}", b.MimeType ?? "image/png"));
            else throw new AcpRpcException(-32602, $"Unsupported ACP prompt content block type '{b.Type}'.");
        }
        return result;
    }

    private static (string StopReason, string? FallbackText) InspectPromptInterval(SessionModel session, int startSeq)
    {
        var stopReason = AcpStopReasons.EndTurn;
        string? lastText = null;
        var events = session.SnapshotEvents();
        for (var i = events.Count - 1; i >= 0; i--)
        {
            var ev = events[i];
            if (ev.Seq < startSeq) break;
            if (ev.Type == SessionEventTypes.TurnEnd && stopReason == AcpStopReasons.EndTurn)
            {
                stopReason = MapTurnReason(LosslessJson.Deserialize<TurnEndData>(ev.Data).Reason.Kind);
            }
            else if (ev.Type == SessionEventTypes.AssistantMessage && lastText is null)
            {
                var msg = LosslessJson.Deserialize<AssistantMessageEventData>(ev.Data);
                var text = string.Join("", msg.Message.Content.OfType<TextBlock>().Select(t => t.Text));
                if (text.Length > 0) lastText = text;
            }
        }
        return (stopReason, lastText);
    }

    private static bool HadStreamedText(SessionModel session, int startSeq)
    {
        var events = session.SnapshotEvents();
        for (var i = events.Count - 1; i >= 0; i--)
        {
            var ev = events[i];
            if (ev.Seq < startSeq) break;
            if (ev.Type == SessionEventTypes.AssistantMessage
                && ev.Data.ValueKind == JsonValueKind.Object
                && ev.Data.TryGetProperty("streamed", out var s)
                && s.ValueKind == JsonValueKind.True)
                return true;
        }
        return false;
    }

    private static string MapTurnReason(string kind) => kind switch
    {
        "completed" => AcpStopReasons.EndTurn,
        "max-tokens" => AcpStopReasons.MaxTokens,
        "refusal" => AcpStopReasons.Refusal,
        "aborted" or "cancelled" or "interrupted" => AcpStopReasons.Cancelled,
        _ => AcpStopReasons.EndTurn
    };

    private static string? TryGetString(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static T RequireParams<T>(JsonElement? parameters, string method)
    {
        if (parameters is null || parameters.Value.ValueKind != JsonValueKind.Object)
            throw new AcpRpcException(-32602, $"Method '{method}' requires an object params payload.");
        return LosslessJson.Deserialize<T>(parameters.Value);
    }
}
