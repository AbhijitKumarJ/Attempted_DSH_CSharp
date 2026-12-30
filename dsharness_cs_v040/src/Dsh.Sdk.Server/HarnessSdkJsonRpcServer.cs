using System.Collections.Concurrent;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Commands;
using Dsh.Core.Session;
using Dsh.Goal;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;
using Dsh.Session.Persistence;
using Dsh.Subagent.Core;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Sdk.Server;

public sealed record HarnessSdkJsonRpcServerOptions(bool MaxTokensAsSuccess = true);

public sealed class HarnessSdkJsonRpcServer
{
    private sealed class SessionRecord(AgentHandle handle, ISessionHandle? persistenceHandle, string cwd)
    {
        public AgentHandle Handle { get; } = handle;
        public ISessionHandle? PersistenceHandle { get; } = persistenceHandle;
        public string WorkingDirectory { get; set; } = cwd;
    }

    private readonly HarnessContext _ctx;
    private readonly IJsonRpcTransportPeer _transport;
    private readonly HarnessSdkJsonRpcServerOptions _options;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly SdkUserQuestionBridge _userQuestions;
    private readonly List<EffectHandle> _subscriptions = [];
    private readonly AsyncLocal<SdkQueryActivity?> _queryInvocation = new();
    private readonly ConcurrentDictionary<SdkQueryActivity, byte> _queryActivities = new();
    private readonly ConcurrentDictionary<Task, byte> _commandTasks = new();

    private readonly ConcurrentDictionary<string, SessionRecord> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<SessionRecord>> _sessionCreations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _subagentParents = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _pendingCwds = new(StringComparer.Ordinal);

    private string _cwd = Directory.GetCurrentDirectory();
    private string _provider = string.Empty;
    private string _model = string.Empty;
    private string? _reasoningEffort;
    private int? _maxTokens;
    private volatile bool _approvalRequests;
    private bool _initializing;
    private bool _initialized;
    private bool _shuttingDown;
    private Task? _shutdownTask;
    private readonly Lock _gate = new();

    public HarnessSdkJsonRpcServer(
        HarnessContext ctx,
        IJsonRpcTransportPeer transport,
        HarnessSdkJsonRpcServerOptions? options = null)
    {
        _ctx = ctx;
        _transport = transport;
        _options = options ?? new HarnessSdkJsonRpcServerOptions();
        _userQuestions = new SdkUserQuestionBridge(transport, _lifetimeCts.Token);

        // 1. Unfiltered durable session/event and whole-agent status broadcasts.
        _subscriptions.Add(ctx.On(SessionKeys.Event, pair =>
            _transport.Notify(SdkMethods.SessionEvent, new SessionEventNotification(pair.Session.Id, pair.Event)),
            new EventOptions(Global: true)));

        _subscriptions.Add(ctx.On(AgentKeys.Status, payload =>
            _transport.Notify(
                SdkMethods.SessionStatus,
                new SessionStatusNotification(
                    payload.Agent.Id,
                    payload.Status == AgentStatus.Running ? "running" : "idle")),
            new EventOptions(Global: true)));

        // 2a. subagent.started: only delegated children with explicit lineage.
        _subscriptions.Add(ctx.On<SessionModel>(
            SessionKeys.Created,
            session =>
            {
                if (!string.Equals(session.Header.Origin, SubagentConstants.Origin, StringComparison.Ordinal)
                    || string.IsNullOrEmpty(session.Header.ParentSession))
                    return;

                _transport.Notify(
                    SdkMethods.SubagentStarted,
                    new SubagentStartedNotification(session.Header.ParentSession, session.Id));
            },
            new EventOptions(Global: true)));

        _subscriptions.Add(ctx.On<SubagentRunInfo>(
            SubagentKeys.Start,
            info => _subagentParents[info.Id] = info.ParentSessionId,
            new EventOptions(Global: true)));

        // 2. Subagent lineage notifications (strictly guarded by local == true on finish).
        _subscriptions.Add(ctx.On(SdkServerSeamKeys.SubagentEnd, info =>
        {
            if (!info.Local) return;
            var status = MapSuccessStatus(info.StopReason, _options);
            _transport.Notify(
                SdkMethods.SubagentFinished,
                new SubagentFinishedNotification(
                    info.Id,
                    info.ParentSessionId,
                    status,
                    info.StopReason,
                    string.Join("\n", (info.LastAssistantMessage ?? []).OfType<TextBlock>().Select(b => b.Text))));
        }, new EventOptions(Global: true)));

        // 3. Server-to-client approval/request waterfall bridge.
        _subscriptions.Add(ctx.On(SdkServerSeamKeys.ApprovalRequest, async (payload, next) =>
        {
            if (!_approvalRequests || !OwnsAgent(payload.Agent.Id))
                return await next().ConfigureAwait(false);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(payload.CancellationToken, _lifetimeCts.Token);
            var raw = await _transport.RequestAsync(
                SdkMethods.ApprovalRequest,
                new ApprovalRequestParams(payload.Agent.Id, payload.ToolName, payload.CallId, payload.Reason, payload.Detail),
                linked.Token).ConfigureAwait(false);

            var parsed = raw is { ValueKind: JsonValueKind.Object } el
                ? LosslessJson.Deserialize<ApprovalRequestResult>(el)
                : null;
            if (parsed?.Outcome is not ("allowed-once" or "rejected" or "cancelled"))
                throw new InvalidOperationException($"Invalid approval decision from SDK host: '{parsed?.Outcome}'.");

            return parsed.Outcome;
        }, new EventOptions(Global: true)));

        // 4. Server-to-client user-question/ask waterfall bridge (exact SDK-owned root agents only).
        _subscriptions.Add(ctx.On(SdkServerSeamKeys.UserQuestionRequest, async (payload, next) =>
        {
            if (!_userQuestions.Enabled || !_sessions.ContainsKey(payload.Agent.Id))
                return await next().ConfigureAwait(false);

            return await _userQuestions.AskHostAsync(payload.Agent.Id, payload.Questions, payload.CancellationToken)
                .ConfigureAwait(false);
        }, new EventOptions(Global: true)));

        // 5. Goal service unload propagates to every in-flight query activity.
        _subscriptions.Add(ctx.On(GoalKeys.Unloaded, _ =>
        {
            foreach (var activity in _queryActivities.Keys)
                activity.NotifyGoalServiceUnloaded();
        }, new EventOptions(Global: true)));
    }

    public void RecordSubagentStart(string childSessionId, string parentSessionId, string? name = null)
    {
        _subagentParents[childSessionId] = parentSessionId;
        _transport.Notify(SdkMethods.SubagentStarted, new SubagentStartedNotification(childSessionId, parentSessionId, name));
    }

    public async Task<object?> HandleRequestAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        return method switch
        {
            SdkMethods.Initialize => await HandleInitializeAsync(RequireParams<InitializeParams>(parameters, method), ct).ConfigureAwait(false),
            SdkMethods.SessionPrompt => await HandleSessionPromptAsync(RequireParams<SessionPromptParams>(parameters, method), ct).ConfigureAwait(false),
            SdkMethods.SessionQuery => await HandleSessionQueryAsync(RequireParams<SessionQueryParams>(parameters, method), ct).ConfigureAwait(false),
            SdkMethods.SessionResume => await HandleSessionResumeAsync(RequireParams<SessionResumeParams>(parameters, method), ct).ConfigureAwait(false),
            SdkMethods.SessionWait => await HandleSessionWaitAsync(RequireParams<SessionWaitParams>(parameters, method), ct).ConfigureAwait(false),
            SdkMethods.WorkingDirectoryGet => await HandleGetCwdAsync(RequireParams<SessionWorkingDirectoryParams>(parameters, method), ct).ConfigureAwait(false),
            SdkMethods.WorkingDirectorySet => await HandleSetCwdAsync(RequireParams<SessionWorkingDirectorySetParams>(parameters, method), ct).ConfigureAwait(false),
            SdkMethods.Shutdown => await HandleShutdownRpcAsync().ConfigureAwait(false),
            _ => throw new JsonRpcResponseError(-32601, $"Unknown SDK method '{method}'.")
        };
    }

    private async Task<InitializeResult> HandleInitializeAsync(InitializeParams p, CancellationToken ct)
    {
        var startup = _ctx.TryGet(SdkServerSeamKeys.StartupDefaults);
        var effectiveProvider = p.Provider;
        var effectiveModel = !string.IsNullOrWhiteSpace(p.Model) ? p.Model : startup?.Model;
        var effectiveMaxTokens = p.MaxTokens ?? startup?.MaxTokens;
        var effectiveReasoning = p.ReasoningEffort is not null ? p.ReasoningEffort : startup?.ReasoningEffort;

        if (string.IsNullOrWhiteSpace(p.Cwd))
            throw new JsonRpcResponseError(-32602, "initialize.cwd must be a non-empty path.");
        if (string.IsNullOrWhiteSpace(effectiveProvider) || string.IsNullOrWhiteSpace(effectiveModel))
            throw new JsonRpcResponseError(-32602, "initialize.provider and initialize.model are required.");
        if (p.ReasoningEffort is not null && string.IsNullOrWhiteSpace(p.ReasoningEffort))
            throw new JsonRpcResponseError(-32602, "initialize.reasoningEffort cannot be blank.");
        if (effectiveMaxTokens is <= 0)
            throw new JsonRpcResponseError(-32602, "initialize.maxTokens must be a positive integer.");

        lock (_gate)
        {
            if (_shuttingDown)
                throw new JsonRpcResponseError(-32000, "Server is shutting down.");
            if (_initialized)
                throw new JsonRpcResponseError(-32600, "Server is already initialized.");
            if (_initializing)
                throw new JsonRpcResponseError(-32600, "Server initialization is already in progress.");
            _initializing = true;
        }

        try
        {
            // Validate route through LlmRuntime before storing defaults; never auto-mount an implicit vendor adapter.
            var llm = _ctx.TryGet(LlmKeys.Llm)
                ?? throw new JsonRpcResponseError(-32603, "LlmRuntime service is not mounted.");

            try
            {
                await llm.PrepareCallAsync(new CallConfig(effectiveProvider, effectiveModel, effectiveMaxTokens, effectiveReasoning), ct).ConfigureAwait(false);
            }
            catch (LlmException ex) when (ex.Failure.Code == LlmFailureCodes.UnknownProvider)
            {
                throw new JsonRpcResponseError(
                    -32602,
                    $"No LLM adapter is registered for provider '{effectiveProvider}'. Configure one explicitly with --provider <openai|anthropic|deepseek>, $DSH_PROVIDER, or --patch <provider.patch.yml>.");
            }

            lock (_gate)
            {
                if (_shuttingDown)
                    throw new JsonRpcResponseError(-32000, "Server is shutting down.");
                if (_initialized)
                    throw new JsonRpcResponseError(-32600, "Server is already initialized.");

                _cwd = Path.GetFullPath(p.Cwd);
                _provider = effectiveProvider;
                _model = effectiveModel;
                _reasoningEffort = effectiveReasoning;
                _maxTokens = effectiveMaxTokens;
                _approvalRequests = p.ApprovalRequests ?? false;
                _userQuestions.Enabled = p.Capabilities?.UserQuestions ?? false;
                _initialized = true;
            }

            return new InitializeResult(new ServerInfo(SdkProtocolConstants.ServerName, SdkProtocolConstants.ServerVersion));
        }
        finally
        {
            lock (_gate) { _initializing = false; }
        }
    }

    private async Task<SessionPromptResult> HandleSessionPromptAsync(SessionPromptParams p, CancellationToken ct)
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(p.SessionId))
            throw new JsonRpcResponseError(-32602, "sessionId is required.");
        if (p.ContentBlocks is null)
            throw new JsonRpcResponseError(-32602, "contentBlocks is required.");

        var blocks = ConvertPromptBlocks(p.ContentBlocks);
        var record = await GetOrCreateSessionAsync(p.SessionId, ct).ConfigureAwait(false);
        var messageId = $"msg_{Guid.NewGuid():N}";
        var userMessage = new UserMessage(messageId, blocks, new UserMessageSource("sdk"));

        record.Handle.Agent.Followup(userMessage);
        return new SessionPromptResult(messageId);
    }

    private async Task<SessionQueryResult> HandleSessionQueryAsync(SessionQueryParams p, CancellationToken ct)
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(p.SessionId))
            throw new JsonRpcResponseError(-32602, "sessionId is required.");

        var blocks = p.ContentBlocks is { Count: > 0 }
            ? ConvertPromptBlocks(p.ContentBlocks)
            : [new TextBlock(p.Input ?? string.Empty)];

        var record = await GetOrCreateSessionAsync(p.SessionId, ct).ConfigureAwait(false);
        var agent = record.Handle.Agent;

        if (TryExtractCommandInput(blocks, out var commandText, out var images)
            && _ctx.TryGet(CommandKeys.Commands, out var commands))
        {
            var parsed = commands.TryParseSdkCommand(agent, commandText);
            if (parsed is not null)
            {
                SdkQueryActivity? activity = null;
                activity = new SdkQueryActivity(
                    _ctx,
                    agent,
                    _transport,
                    ownsInvocation: () => ReferenceEquals(_queryInvocation.Value, activity),
                    lifetimeToken: _lifetimeCts.Token,
                    onClose: closed => _queryActivities.TryRemove(closed, out _));

                _queryActivities[activity] = 0;

                var executionTask = ExecuteTrackedCommandAsync(
                    activity, commands, agent, parsed.Value.Definition, parsed.Value.RawArgs, images, ct);
                _commandTasks[executionTask] = 0;

                try
                {
                    var (execution, startedActivity) = await executionTask.ConfigureAwait(false);
                    activity.CompleteInvocation(execution, startedActivity);
                    return new SessionQueryResult("command", Execution: execution);
                }
                catch
                {
                    await activity.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    _commandTasks.TryRemove(executionTask, out _);
                }
            }
        }

        var messageId = $"msg_{Guid.NewGuid():N}";
        agent.Followup(new UserMessage(messageId, blocks, new UserMessageSource("sdk")));
        return new SessionQueryResult("prompt", MessageId: messageId);
    }

    private async Task<(CommandExecution Execution, bool StartedActivity)> ExecuteTrackedCommandAsync(
        SdkQueryActivity activity,
        CommandsService commands,
        IAgent agent,
        CommandDefinition definition,
        string rawArgs,
        IReadOnlyList<ImageBlock> images,
        CancellationToken ct)
    {
        var previous = _queryInvocation.Value;
        _queryInvocation.Value = activity;
        try
        {
            return await commands.ExecuteAsync(agent, definition, rawArgs, images, ct).ConfigureAwait(false);
        }
        finally
        {
            _queryInvocation.Value = previous;
        }
    }

    private static bool TryExtractCommandInput(
        IReadOnlyList<ContentBlock> blocks,
        out string commandText,
        out IReadOnlyList<ImageBlock> images)
    {
        commandText = string.Empty;
        images = [];

        string? soleText = null;
        List<ImageBlock>? foundImages = null;

        foreach (var block in blocks)
        {
            switch (block)
            {
                case TextBlock tb:
                    if (soleText is not null)
                        return false;
                    soleText = tb.Text.TrimStart();
                    break;

                case ImageBlock img:
                    foundImages ??= [];
                    foundImages.Add(img);
                    break;

                default:
                    return false;
            }
        }

        if (soleText is null || !soleText.StartsWith('/'))
            return false;

        commandText = soleText;
        images = foundImages is null ? [] : foundImages;
        return true;
    }

    private async Task<object> HandleSessionResumeAsync(SessionResumeParams p, CancellationToken ct)
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(p.SessionId))
            throw new JsonRpcResponseError(-32602, "sessionId is required.");

        if (_sessions.ContainsKey(p.SessionId))
            return EmptyJsonObject.Instance;

        await GetOrCreateSessionAsync(p.SessionId, ct, resumeFromPersistence: true).ConfigureAwait(false);
        return EmptyJsonObject.Instance;
    }

    private async Task<object> HandleSessionWaitAsync(SessionWaitParams p, CancellationToken ct)
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(p.SessionId))
            throw new JsonRpcResponseError(-32602, "sessionId is required.");

        if (_sessions.TryGetValue(p.SessionId, out var record))
        {
            var agent = record.Handle.Agent;
            while (true)
            {
                await agent.WhenIdleAsync().WaitAsync(ct).ConfigureAwait(false);
                var idleSeq = agent.Session.Seq;
                var waitedChildren = _ctx.TryGet(SubagentKeys.Subagents, out var subagents)
                    && await subagents.WaitForTreeWorkAsync(agent).ConfigureAwait(false);

                if (!waitedChildren && agent.Status == AgentStatus.Idle && agent.Session.Seq == idleSeq)
                    break;
            }
        }
        return EmptyJsonObject.Instance;
    }

    private async Task<SessionWorkingDirectoryResult> HandleGetCwdAsync(SessionWorkingDirectoryParams p, CancellationToken ct)
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(p.SessionId))
            throw new JsonRpcResponseError(-32602, "sessionId is required.");

        if (_ctx.TryGet(SdkServerSeamKeys.WorkingDirectory) is { } wd)
            return new SessionWorkingDirectoryResult(await wd.GetAsync(p.SessionId, ct).ConfigureAwait(false));

        var dir = _sessions.TryGetValue(p.SessionId, out var rec)
            ? rec.WorkingDirectory
            : _pendingCwds.TryGetValue(p.SessionId, out var pending)
                ? pending
                : _cwd;
        return new SessionWorkingDirectoryResult(dir);
    }

    private async Task<SessionWorkingDirectoryResult> HandleSetCwdAsync(SessionWorkingDirectorySetParams p, CancellationToken ct)
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(p.SessionId))
            throw new JsonRpcResponseError(-32602, "sessionId is required.");
        if (string.IsNullOrWhiteSpace(p.Directory))
            throw new JsonRpcResponseError(-32602, "directory is required.");

        if (_ctx.TryGet(SdkServerSeamKeys.WorkingDirectory) is { } wd)
            return new SessionWorkingDirectoryResult(await wd.SetAsync(p.SessionId, p.Directory, ct).ConfigureAwait(false));

        var resolved = Path.GetFullPath(p.Directory, _cwd);
        lock (_gate)
        {
            if (_sessions.TryGetValue(p.SessionId, out var rec))
                rec.WorkingDirectory = resolved;
            else
                _pendingCwds[p.SessionId] = resolved;
        }

        return new SessionWorkingDirectoryResult(resolved);
    }

    private async Task<object> HandleShutdownRpcAsync()
    {
        await ShutdownAsync().ConfigureAwait(false);
        return EmptyJsonObject.Instance;
    }

    public Task ShutdownAsync()
    {
        lock (_gate)
        {
            _shutdownTask ??= PerformShutdownAsync();
            return _shutdownTask;
        }
    }

    private async Task PerformShutdownAsync()
    {
        lock (_gate) { _shuttingDown = true; }

        // Snapshot before cancellation: activity cleanup removes itself from the registry,
        // so a snapshot taken afterwards could observe an empty set and skip real teardown.
        var activities = _queryActivities.Keys.ToArray();

        await _lifetimeCts.CancelAsync().ConfigureAwait(false);
        _userQuestions.Close();

        // 1. Wait for any in-flight session creations.
        var pendingCreations = _sessionCreations.Values.ToArray();
        if (pendingCreations.Length > 0)
            try { await Task.WhenAll(pendingCreations).ConfigureAwait(false); } catch { }

        // 2. Drain tracked command executions and their query activities before unwinding subscriptions.
        var pendingCommands = _commandTasks.Keys.ToArray();
        if (pendingCommands.Length > 0)
            try { await Task.WhenAll(pendingCommands).ConfigureAwait(false); } catch { }

        foreach (var activity in activities)
            await activity.DisposeAsync().ConfigureAwait(false);
        _queryActivities.Clear();

        // 3. Unwind event subscriptions in LIFO order.
        for (var i = _subscriptions.Count - 1; i >= 0; i--)
            await _subscriptions[i].DisposeAsync().ConfigureAwait(false);
        _subscriptions.Clear();

        // 3. Close subagent admission and drain descendants child-first before root handles.
        var errors = new List<Exception>();
        if (_ctx.TryGet(SubagentKeys.Subagents, out var subagents))
        {
            var rootAgents = _sessions.Values.Select(r => r.Handle.Agent).ToList();
            if (rootAgents.Count > 0)
            {
                try { await subagents.DrainDescendantsAsync(rootAgents).ConfigureAwait(false); }
                catch (Exception ex) { errors.Add(ex); }
            }
        }

        // 4. Dispose every owned AgentHandle, persistence write handle, and fallback LLM fiber.
        foreach (var (_, record) in _sessions.ToArray())
        {
            try { await record.Handle.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { errors.Add(ex); }

            if (record.PersistenceHandle is not null)
            {
                try { await record.PersistenceHandle.CloseAsync().ConfigureAwait(false); }
                catch (Exception ex) { errors.Add(ex); }
            }
        }
        _sessions.Clear();
        _pendingCwds.Clear();

        _lifetimeCts.Dispose();

        if (errors.Count > 0)
            throw new AggregateException("SDK server teardown encountered errors.", errors);
    }

    private async Task<SessionRecord> GetOrCreateSessionAsync(string sessionId, CancellationToken ct, bool resumeFromPersistence = false)
    {
        Task<SessionRecord> creationTask;
        lock (_gate)
        {
            if (_shuttingDown)
                throw new JsonRpcResponseError(-32000, "SDK server is shutting down.");

            if (_sessions.TryGetValue(sessionId, out var existing))
                return existing;

            if (resumeFromPersistence && _ctx.TryGet(PersistenceKeys.SessionPersistence) is null)
                throw new JsonRpcResponseError(-32004, $"Cannot resume '{sessionId}': no sessionPersistence backend is mounted.");

            var lifetimeToken = _lifetimeCts.Token;
            creationTask = _sessionCreations.GetOrAdd(
                sessionId,
                _ => CreateSessionInternalAsync(sessionId, resumeFromPersistence, lifetimeToken));
        }

        try
        {
            return await creationTask.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (creationTask.IsCompleted)
                _sessionCreations.TryRemove(KeyValuePair.Create(sessionId, creationTask));
        }
    }

    private async Task<SessionRecord> CreateSessionInternalAsync(string sessionId, bool resumeFromPersistence, CancellationToken ct)
    {
        ISessionHandle? writeHandle = null;
        AgentHandle? handle = null;
        try
        {
            ct.ThrowIfCancellationRequested();

            var agents = _ctx.Get(AgentKeys.Agents);
            var persistence = _ctx.TryGet(PersistenceKeys.SessionPersistence);
            IReadOnlyList<SessionEvent>? seed = null;
            var sessionCwd = !resumeFromPersistence && _pendingCwds.TryGetValue(sessionId, out var pendingCwd)
                ? pendingCwd
                : _cwd;

            if (persistence is not null)
            {
                if (resumeFromPersistence)
                {
                    writeHandle = await persistence.OpenAsync(sessionId, SessionAccess.Write, ct).ConfigureAwait(false);
                    var read = await writeHandle.ReadAsync(ct: ct).ConfigureAwait(false);
                    sessionCwd = writeHandle.Header.Cwd;

                    // Semantic crash repair: seal any unclosed tools/step/turn as "interrupted" before publishing.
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
                    writeHandle = await persistence.CreateAsync(new SessionHeader(sessionId, sessionCwd), ct: ct).ConfigureAwait(false);
                }
            }
            else if (resumeFromPersistence)
            {
                throw new JsonRpcResponseError(-32004, $"Cannot resume '{sessionId}': no sessionPersistence backend is mounted.");
            }

            var agentOpts = new AgentOptions(
                Provider: _provider,
                Model: _model,
                ReasoningEffort: _reasoningEffort,
                MaxTokens: _maxTokens);

            handle = await agents.CreateAsync(new CreateAgentOptions(
                SessionId: sessionId,
                Cwd: sessionCwd,
                AgentOptions: agentOpts,
                Seed: seed), ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            if (writeHandle is not null)
            {
                // Persist any constructor-added end-seed marker before attaching the live write-behind router.
                var storedCount = seed?.Count ?? 0;
                var liveSuffix = handle.Agent.Session.SnapshotEvents(storedCount);
                if (liveSuffix.Count > 0)
                {
                    await writeHandle.AppendAsync(liveSuffix, ct).ConfigureAwait(false);
                    await writeHandle.FlushAsync(ct).ConfigureAwait(false);
                }
                persistence!.AttachLiveWriter(writeHandle);
            }

            var record = new SessionRecord(handle, writeHandle, sessionCwd);
            lock (_gate)
            {
                if (!resumeFromPersistence && _pendingCwds.TryRemove(sessionId, out var latestPending))
                    record.WorkingDirectory = latestPending;
                else
                    _pendingCwds.TryRemove(sessionId, out _);
                _sessions[sessionId] = record;
            }
            return record;
        }
        catch
        {
            if (handle is not null)
            {
                try { await handle.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (writeHandle is not null)
            {
                try { await writeHandle.CloseAsync().ConfigureAwait(false); } catch { }
            }
            throw;
        }
        finally
        {
            _sessionCreations.TryRemove(sessionId, out _);
        }
    }

    private bool OwnsAgent(string sessionId) =>
        _sessions.ContainsKey(sessionId) || _sessions.Keys.Any(rootId => IsDescendantOf(sessionId, rootId));

    private bool IsDescendantOf(string candidateId, string ancestorId)
    {
        var cur = candidateId;
        var guard = 0;
        while (_subagentParents.TryGetValue(cur, out var parent) && guard++ < 64)
        {
            if (parent == ancestorId) return true;
            cur = parent;
        }
        return false;
    }

    private void EnsureInitialized()
    {
        lock (_gate)
        {
            if (!_initialized)
                throw new JsonRpcResponseError(-32002, "SDK server is not initialized; call initialize first.");
            if (_shuttingDown)
                throw new JsonRpcResponseError(-32000, "SDK server is shutting down.");
        }
    }

    private static IReadOnlyList<ContentBlock> ConvertPromptBlocks(IReadOnlyList<JsonElement> rawBlocks)
    {
        var result = new List<ContentBlock>(rawBlocks.Count);
        foreach (var el in rawBlocks)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String)
                throw new JsonRpcResponseError(-32602, "Every content block must be an object with a string 'type'.");

            var type = t.GetString()!;
            if (type == "image" && el.TryGetProperty("data", out var dataProp) && el.TryGetProperty("mimeType", out var mimeProp))
            {
                if (dataProp.ValueKind != JsonValueKind.String ||
                    dataProp.GetString() is null ||
                    mimeProp.ValueKind != JsonValueKind.String ||
                    mimeProp.GetString() is not { Length: > 0 } mimeType)
                {
                    throw new JsonRpcResponseError(-32602, "Inline image content block requires string 'data' and non-empty string 'mimeType'.");
                }

                // Convert wire SdkEncodedImageBlock into a durable reference block.
                var attachmentId = $"att_{Guid.NewGuid():N}";
                result.Add(new ImageBlock(attachmentId, mimeType));
                continue;
            }

            ContentBlock? block;
            try
            {
                block = el.Deserialize(LosslessJson.GetRequiredTypeInfo<ContentBlock>());
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                throw new JsonRpcResponseError(-32602, $"Unsupported content block type '{type}': {ex.Message}");
            }

            if (block is null)
                throw new JsonRpcResponseError(-32602, $"Unsupported content block type '{type}'.");

            if (block is ImageBlock img && (string.IsNullOrWhiteSpace(img.AttachmentId) || string.IsNullOrWhiteSpace(img.MediaType)))
                throw new JsonRpcResponseError(-32602, "Image content block requires either ('data' and 'mimeType') or ('attachmentId' and 'mediaType').");
            if (block is TextBlock txt && txt.Text is null)
                throw new JsonRpcResponseError(-32602, "Text content block requires a string 'text'.");

            result.Add(block);
        }

        return result;
    }

    private static T RequireParams<T>(JsonElement? parameters, string method)
    {
        if (parameters is null || parameters.Value.ValueKind != JsonValueKind.Object)
            throw new JsonRpcResponseError(-32602, $"Method '{method}' requires an object params payload.");

        try
        {
            return parameters.Value.Deserialize(LosslessJson.GetRequiredTypeInfo<T>())
                ?? throw new JsonRpcResponseError(-32602, $"Invalid params payload for '{method}'.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new JsonRpcResponseError(-32602, $"Invalid params payload for '{method}': {ex.Message}");
        }
    }

    private static string MapSuccessStatus(string stopReason, HarnessSdkJsonRpcServerOptions opts) =>
        stopReason == "completed" || (stopReason == "max-tokens" && opts.MaxTokensAsSuccess)
            ? "ok"
            : "error";
}
