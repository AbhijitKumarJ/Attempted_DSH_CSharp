using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Headless;

public sealed record HeadlessRunOutcome(
    string Text,
    TurnEndReason? Reason);

public sealed class HeadlessRunnerPlugin(HeadlessRunnerConfig? configOverride = null) : IPlugin
{
    public HeadlessRunnerPlugin() : this(null) { }

    public string Name => "headless-runner";

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var io = HeadlessStartupPlugin.ResolveIo(ctx);

        // If headless-startup did not publish (e.g. --help or usage error), stay inert.
        if (configOverride is null && !ctx.TryGet(HeadlessKeys.Startup, out _))
            return ValueTask.CompletedTask;

        var startup = ctx.TryGet(HeadlessKeys.Startup, out var s) ? s : null;
        var cfg = new HeadlessRunnerConfig(
            Task: configOverride?.Task ?? startup?.Task,
            SessionId: configOverride?.SessionId ?? startup?.SessionId,
            Json: configOverride?.Json ?? startup?.Json ?? false,
            PermissionMode: configOverride?.PermissionMode ?? startup?.PermissionMode,
            ApprovalPolicy: configOverride?.ApprovalPolicy ?? startup?.ApprovalPolicy);

        var additionalRoots = startup?.AdditionalWritableRoots;
        _ = RunWithFailLoudAsync(ctx, cfg, additionalRoots, io);
        return ValueTask.CompletedTask;
    }

    private static async Task RunWithFailLoudAsync(
        HarnessContext ctx,
        HeadlessRunnerConfig config,
        IReadOnlyList<string>? additionalRoots,
        HeadlessIo io)
    {
        try
        {
            await RunCoreAsync(ctx, config, additionalRoots, io).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Fail(io, ex, config.Json);
        }
    }

    private static async Task RunCoreAsync(
        HarnessContext ctx,
        HeadlessRunnerConfig config,
        IReadOnlyList<string>? additionalRoots,
        HeadlessIo io)
    {
        if (ctx.TryGet(HeadlessKeys.LoaderAwait, out var awaitLoader))
            await awaitLoader().ConfigureAwait(false);

        if (!ctx.TryGet(AgentKeys.Agents, out var agents)
            || !ctx.TryGet(HeadlessKeys.AgentDefaultModel, out var defaultModel)
            || !ctx.TryGet(SessionKeys.Sessions, out var sessions))
        {
            return;
        }

        ValidatePoliciesBeforeInput(ctx, config, additionalRoots, out var permissions, out var approval);

        var task = config.Task is null or "-"
            ? await io.ReadStdinAsync(CancellationToken.None).ConfigureAwait(false)
            : config.Task;

        if (string.IsNullOrWhiteSpace(task))
            throw new InvalidOperationException("a task is required, for example: dsh --profile headless \"run the tests\"");

        var selection = defaultModel.CurrentSelection();
        var agentOptions = new AgentOptions(
            Provider: selection.Provider,
            Model: selection.Model,
            ReasoningEffort: selection.ReasoningEffort);

        void SetupAgent(HarnessContext agentCtx, IAgent agent)
        {
            if (config.SessionId is not null)
            {
                var previous = agent.CurrentModel();
                var effectiveEffort = selection.ReasoningEffort;
                if (effectiveEffort is null
                    && previous is not null
                    && string.Equals(previous.Provider, selection.Provider, StringComparison.Ordinal)
                    && string.Equals(previous.Model, selection.Model, StringComparison.Ordinal)
                    && previous.ReasoningEffort is not null)
                {
                    effectiveEffort = previous.ReasoningEffort;
                }

                agent.SelectModel(new ModelSelection(selection.Provider, selection.Model, effectiveEffort));
            }
        }

        var sessionId = config.SessionId ?? $"session-{Guid.NewGuid():D}";
        var cwd = ctx.TryGet(HeadlessKeys.WorkspacePath, out var fs)
            ? await fs.ResolveCurrentDirectoryAsync().ConfigureAwait(false)
            : Environment.CurrentDirectory;

        await using var handle = config.SessionId is null
            ? await agents.CreateAsync(new CreateAgentOptions(
                SessionId: sessionId,
                Cwd: cwd,
                AgentOptions: agentOptions,
                Setup: SetupAgent)).ConfigureAwait(false)
            : await ResolveAdoptedAgentAsync(ctx, agents, sessionId, agentOptions, SetupAgent, cwd).ConfigureAwait(false);

        var agent = handle.Agent;
        await agent.WhenIdleAsync().ConfigureAwait(false);

        if (config.SessionId is not null)
            AssertAdoptable(agent.Session.Header, ReadLiveEvents(agent.Session), sessionId, cwd);

        if (config.PermissionMode is not null && permissions is not null)
            permissions.Set(agent.Session, config.PermissionMode);

        if (config.ApprovalPolicy is not null && approval is not null
            && !string.Equals(approval.OverrideOf(agent.Session), config.ApprovalPolicy, StringComparison.Ordinal))
        {
            approval.Set(agent.Session, config.ApprovalPolicy);
        }

        var firstSeq = agent.Session.Seq;
        var projection = config.Json ? new HeadlessJsonProjection(ctx, agent, io.Stdout, cwd) : null;
        var reasoning = projection is null ? new ReasoningStderrStreamer(ctx, agent, io.Stderr) : null;

        Exception? liveFailure = null;
        var failureAtOffset = -1;
        var failureGate = new Lock();

        var stopErrors = ctx.On(AgentKeys.Error, payload =>
        {
            if (!ReferenceEquals(payload.Agent, agent)) return;
            lock (failureGate)
            {
                liveFailure = payload.Error;
                failureAtOffset = agent.Session.Seq;
            }
        }, new EventOptions(Global: true));

        var stopTerminals = ctx.On(SessionKeys.Event, pair =>
        {
            if (!ReferenceEquals(pair.Session, agent.Session)) return;
            if (pair.Event.Type != SessionEventTypes.TurnEnd) return;
            lock (failureGate)
            {
                if (liveFailure is not null && pair.Event.Seq >= failureAtOffset)
                    liveFailure = null;
            }
        }, new EventOptions(Global: true));

        try
        {
            try
            {
                agent.Followup(new UserMessage(
                    Id: $"msg_{Guid.NewGuid():N}",
                    Content: [new TextBlock(task)],
                    Source: new UserMessageSource("user")));

                var subagents = ctx.TryGet(HeadlessKeys.SubagentBarrier, out var sb) ? sb : null;
                while (true)
                {
                    await agent.WhenIdleAsync().ConfigureAwait(false);
                    var idleSeq = agent.Session.Seq;

                    var childWorkRan = subagents is not null
                        && await subagents.WaitForTreeWorkAsync(agent).ConfigureAwait(false);

                    if (!childWorkRan && agent.Status == AgentStatus.Idle && agent.Session.Seq == idleSeq)
                        break;
                }
            }
            finally
            {
                if (reasoning is not null)
                    await reasoning.DisposeAsync().ConfigureAwait(false);
            }

            await sessions.FlushAsync(agent.Session).ConfigureAwait(false);

            Exception? unresolvedFailure;
            lock (failureGate) { unresolvedFailure = liveFailure; }
            if (unresolvedFailure is not null)
                throw unresolvedFailure;

            var outcome = SummarizeOwnedInterval(agent.Session, firstSeq);
            if (projection is null)
                io.Stdout.Write(outcome.Text + "\n");
            else
                projection.Finish(outcome.Text, outcome.Reason);

            if (outcome.Reason is { Kind: "error" } errReason)
            {
                var code = string.IsNullOrWhiteSpace(errReason.Code) ? "ERROR" : errReason.Code;
                io.Stderr.Write($"dsh: {code}: {errReason.Message}\n");
            }

            io.Exit(outcome.Reason?.Kind == "completed" ? 0 : 1);
        }
        finally
        {
            await stopErrors.DisposeAsync().ConfigureAwait(false);
            await stopTerminals.DisposeAsync().ConfigureAwait(false);
            if (projection is not null)
                await projection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static void ValidatePoliciesBeforeInput(
        HarnessContext ctx,
        HeadlessRunnerConfig config,
        IReadOnlyList<string>? additionalRoots,
        out IPermissionPresetService? permissions,
        out IApprovalPolicyService? approval)
    {
        permissions = null;
        approval = null;

        if (config.PermissionMode is not null)
        {
            if (!ctx.TryGet(HeadlessKeys.PermissionPresets, out permissions))
                throw new InvalidOperationException("--permission-mode requires the permissionPresets service.");
            if (!permissions.Exists(config.PermissionMode))
                throw new InvalidOperationException($"unknown permission mode \"{config.PermissionMode}\".");
        }

        if (config.ApprovalPolicy is not null)
        {
            if (!ctx.TryGet(HeadlessKeys.ApprovalPolicy, out approval))
                throw new InvalidOperationException("--approval-policy requires the approvalPolicy service.");
        }

        if (additionalRoots is { Count: > 0 })
        {
            if (!ctx.TryGet(HeadlessKeys.SandboxPolicy, out var sandbox))
                throw new InvalidOperationException("--add-dir requires the sandboxPolicy service.");

            var mounted = new HashSet<string>(sandbox.AdditionalWritableRoots, StringComparer.Ordinal);
            foreach (var required in additionalRoots)
            {
                if (!mounted.Contains(required))
                    throw new InvalidOperationException(
                        $"--add-dir path \"{required}\" was not wired into sandbox-policy additionalWritableRoots.");
            }
        }
    }

    private static async Task<AgentHandle> ResolveAdoptedAgentAsync(
        HarnessContext ctx,
        AgentRegistry agents,
        string sessionId,
        AgentOptions agentOptions,
        Action<HarnessContext, IAgent> setup,
        string cwd)
    {
        if (!ctx.TryGet(HeadlessKeys.SessionPersistence, out _))
            throw new InvalidOperationException("headless --session-id requires the sessionPersistence service; the Session would not survive this process");

        if (!ctx.TryGet(HeadlessKeys.SessionQuery, out var query))
            throw new InvalidOperationException("headless --session-id requires the sessionQuery service; dsh-base provides it");

        var live = agents.Get(sessionId);
        if (live is not null)
        {
            AssertAdoptable(live.Session.Header, ReadLiveEvents(live.Session), sessionId, cwd);
            throw new InvalidOperationException(
                $"session \"{sessionId}\" is live in this process, so the one-shot runner cannot own an exclusive run interval");
        }

        try
        {
            using var observation = await query.ObserveSessionAsync(sessionId).ConfigureAwait(false);
            AssertAdoptable(observation.Header, observation.Events, sessionId, cwd);

            var handle = await agents.CreateAsync(new CreateAgentOptions(
                SessionId: sessionId,
                Cwd: cwd,
                AgentOptions: agentOptions,
                Setup: setup,
                ResumeExisting: true)).ConfigureAwait(false);

            try
            {
                AssertAdoptable(handle.Agent.Session.Header, ReadLiveEvents(handle.Agent.Session), sessionId, cwd);
                return handle;
            }
            catch
            {
                await handle.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (SessionQueryException ex) when (ex.Code == SessionQueryException.SessionNotFound)
        {
            throw new InvalidOperationException(
                $"session \"{sessionId}\" does not exist; omit --session-id to start a new Session");
        }
    }

    public static void AssertAdoptable(
        SessionHeader header,
        IEnumerable<SessionEvent> events,
        string sessionId,
        string cwd)
    {
        var preset = ResolveCurrentPreset(header, events, sessionId);
        if (preset is not null)
        {
            throw new InvalidOperationException(
                $"session \"{sessionId}\" runs under agent preset \"{preset}\", which the one-shot runner does not compose");
        }

        if (string.Equals(header.Origin, "subagent", StringComparison.Ordinal))
            throw new InvalidOperationException($"session \"{sessionId}\" is a subagent session and cannot be driven directly");

        if (header.Cwd is null)
            throw new InvalidOperationException($"session \"{sessionId}\" recorded no working directory, so it cannot be adopted");

        if (!string.Equals(header.Cwd, cwd, StringComparison.Ordinal))
            throw new InvalidOperationException($"session \"{sessionId}\" was recorded in \"{header.Cwd}\", not \"{cwd}\"");
    }

    private static string? ResolveCurrentPreset(SessionHeader header, IEnumerable<SessionEvent> events, string sessionId)
    {
        var preset = header.AgentPreset;
        foreach (var ev in events)
        {
            if (!string.Equals(ev.Type, "agent-preset/selected", StringComparison.Ordinal))
                continue;

            if (ev.Data.ValueKind != JsonValueKind.Object
                || !ev.Data.TryGetProperty("agentPreset", out var prop)
                || prop.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(prop.GetString()))
            {
                throw new InvalidOperationException(
                    $"session \"{sessionId}\" records a malformed agent-preset/selected event and cannot be adopted");
            }

            preset = prop.GetString();
        }
        return preset;
    }

    /// <summary>
    /// Folds the owned durable interval [firstSeq .. session.Seq) into the last non-empty
    /// assistant text and final turn/end reason. An unclosed last turn clears any earlier
    /// completed outcome and returns Reason = null.
    /// </summary>
    public static HeadlessRunOutcome SummarizeOwnedInterval(Session session, int firstSeq)
    {
        var lastText = string.Empty;
        TurnEndReason? lastTurnReason = null;
        var hasOpenTurn = false;

        var end = session.Seq;
        for (var seq = firstSeq; seq < end; seq++)
        {
            var ev = session.EventAt(seq);
            if (ev is null) continue;

            if (ev.Type == SessionEventTypes.TurnStart)
            {
                hasOpenTurn = true;
                lastTurnReason = null;
            }
            else if (ev.Type == SessionEventTypes.AssistantMessage)
            {
                var msg = Dsh.Core.Session.LosslessJson.Deserialize<AssistantMessageEventData>(ev.Data);
                var text = string.Join("", msg.Message.Content.OfType<TextBlock>().Select(b => b.Text));
                if (text.Length > 0)
                    lastText = text;
            }
            else if (ev.Type == SessionEventTypes.TurnEnd)
            {
                var ended = Dsh.Core.Session.LosslessJson.Deserialize<TurnEndData>(ev.Data);
                hasOpenTurn = false;
                lastTurnReason = ended.Reason;
            }
        }

        return new HeadlessRunOutcome(lastText, hasOpenTurn ? null : lastTurnReason);
    }

    private static IEnumerable<SessionEvent> ReadLiveEvents(Session session)
    {
        var length = session.Seq;
        for (var seq = 0; seq < length; seq++)
        {
            yield return session.EventAt(seq)
                ?? throw new InvalidOperationException(
                    $"headless adoption cannot read seq {seq} below captured length {length}");
        }
    }

    private static void Fail(HeadlessIo io, Exception error, bool json)
    {
        var message = error.Message;
        if (json)
            io.Stdout.WriteLine(JsonLineBounder.BoundErrorLine(message));

        io.Stderr.WriteLine($"dsh: {message}");
        io.Exit(1);
    }
}
