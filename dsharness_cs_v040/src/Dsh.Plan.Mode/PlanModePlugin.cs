using System.Collections.Concurrent;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Commands;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Interaction.UserQuestions;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Plan.Mode;

public sealed class PlanModePlugin : IPlugin
{
    public string Name => "@dsh/plan-mode";
    public IReadOnlyList<string> Inject => ["sessions", "systemPrompt", "tools", "agents"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cfg = ParseConfig(config);
        var controller = new PlanModeController(ctx, cfg);
        ctx.Provide(PlanModeKeys.PlanMode, controller);
        controller.InstallHooks();
        return ValueTask.CompletedTask;
    }

    private static PlanModeConfig ParseConfig(object? config)
    {
        string? section = null;
        if (config is PlanModeConfig typed)
        {
            section = typed.Section;
        }
        else if (config is IReadOnlyDictionary<string, object?> map)
        {
            foreach (var key in map.Keys)
            {
                if (!string.Equals(key, "section", StringComparison.Ordinal))
                    throw new ArgumentException($"dsh-plan-mode: unknown config key '{key}'.");
            }

            if (map.TryGetValue("section", out var raw) && raw is string s)
                section = s;
        }
        else if (config is null)
        {
            section = PlanModeConstants.DefaultSection;
        }

        if (string.IsNullOrWhiteSpace(section))
            throw new ArgumentException("dsh-plan-mode: config.section must be a non-blank string.");

        return new PlanModeConfig(section);
    }
}

public sealed class PlanModeController(HarnessContext defContext, PlanModeConfig config)
    : HarnessService(defContext)
{
    private sealed record PendingSelection(bool TargetActive, bool Silent);

    private readonly ConcurrentDictionary<string, PendingSelection> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _everActive = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, EffectHandle> _sectionHandles = new(StringComparer.Ordinal);
    private readonly Lock _sectionGate = new();

    internal void InstallHooks()
    {
        var ctx = DefContext;

        // Keep the prompt section in sync when agents are created.
        ctx.On<IAgent, object?>(
            AgentKeys.Created,
            agent =>
            {
                SyncPromptSection(agent);
                return ValueTask.FromResult<object?>(null);
            },
            new EventOptions(Global: true));

        // Apply queued transitions only at an accepted in-turn pre-step.
        ctx.On<PreStepPayload, PreStepDecision>(
            AgentKeys.PreStep,
            async (payload, next) =>
            {
                ApplyPendingAtPreStep(payload.Agent);
                SyncPromptSection(payload.Agent);
                return await next().ConfigureAwait(false);
            },
            new EventOptions(Global: true));

        ctx.On<SessionModel>(
            SessionKeys.Disposed,
            session =>
            {
                _pending.TryRemove(session.Id, out _);
                _everActive.TryRemove(session.Id, out _);
                RemoveSectionHandle(session.Id);
            },
            new EventOptions(Global: true));

        RegisterExitPlanModeTool(ctx);

        if (ctx.TryGet(CommandKeys.Commands, out var commands))
            RegisterPlanCommand(commands);

        ctx.Effect(() =>
        {
            foreach (var handle in _sectionHandles.Values)
                handle.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _sectionHandles.Clear();
        }, "dispose-plan-mode-sections");
    }

    public PlanModeStateView Get(IAgent agent)
    {
        var committed = FoldCommittedActive(agent.Session);
        return _pending.TryGetValue(agent.Session.Id, out var pending)
            ? new PlanModeStateView(committed, pending.TargetActive)
            : new PlanModeStateView(committed);
    }

    public PlanSetOutcome Set(IAgent agent, bool active) => SetInternal(agent, active, silent: false);

    private PlanSetOutcome SetInternal(IAgent agent, bool active, bool silent)
    {
        var session = agent.Session;
        var committed = FoldCommittedActive(session);
        var hasPending = _pending.TryGetValue(session.Id, out var existingPending);

        if (active) _everActive[session.Id] = true;

        if (hasPending && existingPending!.TargetActive == active)
            return PlanSetOutcome.Noop;
        if (!hasPending && committed == active)
            return PlanSetOutcome.Noop;

        if (hasPending && committed == active)
        {
            _pending.TryRemove(session.Id, out _);
            SyncPromptSection(agent);
            return PlanSetOutcome.Cancelled;
        }

        if (!IsTurnOpen(session) && !silent)
        {
            CommitTransition(agent, active, silent: false);
            SyncPromptSection(agent);
            return PlanSetOutcome.Committed;
        }

        _pending[session.Id] = new PendingSelection(active, silent);
        return PlanSetOutcome.Queued;
    }

    private void ApplyPendingAtPreStep(IAgent agent)
    {
        if (!_pending.TryRemove(agent.Session.Id, out var pending))
            return;

        try
        {
            var committed = FoldCommittedActive(agent.Session);
            if (committed == pending.TargetActive) return;

            CommitTransition(agent, pending.TargetActive, pending.Silent);
        }
        catch
        {
            _pending.TryAdd(agent.Session.Id, pending);
        }
    }

    private void CommitTransition(IAgent agent, bool active, bool silent)
    {
        var session = agent.Session;
        var lastHeaderActive = FoldActiveAtLatestRequestHeader(session);

        session.Append(PlanModeConstants.EventType, new PlanModeEventData(active));
        if (active) _everActive[session.Id] = true;

        if (!silent && lastHeaderActive is { } prev && prev != active)
        {
            var noticeText = active
                ? "[plan mode enabled: plan the requested work without mutating files; submit the complete plan via exit_plan_mode when ready]"
                : "[plan mode disabled: you may now execute changes normally according to the active workspace and approval policy]";

            var notice = new UserMessage(
                Id: $"msg_plan_{Guid.NewGuid():N}",
                Content: [new TextBlock(noticeText)],
                Source: new UserMessageSource(PlanModeConstants.MessageSourceKind, active ? "entered" : "exited"));

            session.Append(
                SessionEventTypes.UserMessage,
                new UserMessageEventData(notice),
                new SurfaceIntent(SurfaceOp.Append));
        }
    }

    private void SyncPromptSection(IAgent agent)
    {
        if (agent.Context.Fiber.State != FiberState.Active ||
            !agent.Context.TryGet(SystemPromptKeys.SystemPrompt, out var sp))
            return;

        var active = GetEffectiveActiveForPrompt(agent);
        var section = new PromptSection(
            Id: PlanModeConstants.SectionId,
            Content: active ? config.Section : string.Empty,
            Priority: PlanModeConstants.SectionPriority,
            Interpolate: false);

        EffectHandle? previous;
        lock (_sectionGate)
        {
            previous = _sectionHandles.TryGetValue(agent.Id, out var old) ? old : null;
            _sectionHandles[agent.Id] = sp.RegisterSection(section);
        }
        previous?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private void RemoveSectionHandle(string sessionId)
    {
        EffectHandle? handle;
        lock (_sectionGate)
        {
            _sectionHandles.TryRemove(sessionId, out handle);
        }
        handle?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private bool GetEffectiveActiveForPrompt(IAgent agent)
    {
        var state = Get(agent);
        return state.Pending ?? state.Active;
    }

    private bool WasEverActive(SessionModel session)
    {
        if (_everActive.ContainsKey(session.Id)) return true;
        if (_pending.TryGetValue(session.Id, out var p) && p.TargetActive) return true;

        foreach (var ev in session.SnapshotEvents())
        {
            if (ev.Type == PlanModeConstants.EventType
                && LosslessJson.Deserialize<PlanModeEventData>(ev.Data).Active)
            {
                _everActive[session.Id] = true;
                return true;
            }
        }
        return false;
    }

    private static bool FoldCommittedActive(SessionModel session)
    {
        var active = false;
        foreach (var ev in session.SnapshotEvents())
        {
            if (ev.Type == PlanModeConstants.EventType)
                active = LosslessJson.Deserialize<PlanModeEventData>(ev.Data).Active;
        }
        return active;
    }

    private static bool? FoldActiveAtLatestRequestHeader(SessionModel session)
    {
        var currentActive = false;
        bool? atHeader = null;
        foreach (var ev in session.SnapshotEvents())
        {
            if (ev.Type == PlanModeConstants.EventType)
                currentActive = LosslessJson.Deserialize<PlanModeEventData>(ev.Data).Active;
            else if (ev.Type == SessionEventTypes.RequestHeader)
                atHeader = currentActive;
        }
        return atHeader;
    }

    private static bool IsTurnOpen(SessionModel session)
    {
        var open = false;
        foreach (var ev in session.SnapshotEvents())
        {
            if (ev.Type == SessionEventTypes.TurnStart) open = true;
            else if (ev.Type == SessionEventTypes.TurnEnd) open = false;
        }
        return open;
    }

    private void RegisterExitPlanModeTool(HarnessContext ctx)
    {
        var tools = ctx.Get(ToolsKeys.Tools);

        var tool = ToolBuilder.DefineTool<ExitPlanModeArgs, ExitPlanModeOutput>(
            name: PlanModeConstants.ExitToolName,
            description: "Submit the complete Markdown plan (starting with a '# ' title) for user review in order to exit plan mode and proceed to implementation.",
            isConcurrencySafe: _ => false,
            execute: async (args, runCtx) =>
            {
                if (runCtx.Agent is not IAgent agent)
                    throw new HarnessException("exit_plan_mode requires an active agent.", ToolErrorCodes.ExecutionFailed);

                if (!FoldCommittedActive(agent.Session))
                    throw new HarnessException("Cannot call exit_plan_mode while plan mode is not active.", ToolErrorCodes.ExecutionFailed);

                var plan = args.Plan?.Trim() ?? string.Empty;
                if (plan.Length == 0 || !plan.StartsWith("# ", StringComparison.Ordinal))
                {
                    throw new HarnessException(
                        "exit_plan_mode requires a complete Markdown plan starting with a '# ' heading.",
                        ToolErrorCodes.InvalidArguments);
                }

                if (!ctx.TryGet(UserQuestionKeys.UserQuestions, out var userQuestions))
                {
                    throw new HarnessException(
                        "Plan review channel is unavailable; staying in plan mode. Ask the user to switch modes manually.",
                        UserQuestionErrorCodes.NoProvider);
                }

                var reviewQuestion = new SdkUserQuestionItem(
                    Id: "plan-review",
                    Question: "Review the proposed plan and choose whether to approve it or keep planning.",
                    Detail: plan,
                    Header: "Plan Review",
                    Options:
                    [
                        new SdkUserQuestionOption(PlanModeConstants.ApproveLabel, "Exit plan mode and begin implementation."),
                        new SdkUserQuestionOption(PlanModeConstants.KeepPlanningLabel, "Stay in plan mode and revise the plan.")
                    ],
                    MultiSelect: false,
                    Intent: new SdkUserQuestionIntent(
                        Kind: "plan-review",
                        Approve: PlanModeConstants.ApproveLabel,
                        CallId: runCtx.CallId));

                UserQuestionAnswerBatch batch;
                try
                {
                    batch = await userQuestions.AskAsync(new UserQuestionAskRequest(
                        Questions: [reviewQuestion],
                        Agent: agent,
                        CancellationToken: runCtx.CancellationToken)).ConfigureAwait(false);
                }
                catch (HarnessException ex) when (ex.Code == UserQuestionErrorCodes.AskCancelled)
                {
                    runCtx.ConcludeTurn();
                    return new ExitPlanModeOutput(Approved: false);
                }

                var answer = batch.Answers[0];
                var approved = answer.Selected is { Count: > 0 }
                    && answer.Selected.Contains(PlanModeConstants.ApproveLabel, StringComparer.Ordinal)
                    && string.IsNullOrWhiteSpace(answer.Custom);

                if (approved)
                {
                    SetInternal(agent, active: false, silent: true);
                    return new ExitPlanModeOutput(Approved: true);
                }

                var feedback = !string.IsNullOrWhiteSpace(answer.Custom)
                    ? answer.Custom.Trim()
                    : "The user asked to keep planning without approving the plan.";

                throw new HarnessException(
                    $"Plan not approved — stay in plan mode, incorporate the feedback, and resubmit via exit_plan_mode. Feedback: {feedback}",
                    ToolErrorCodes.Denied);
            },
            render: (_, output) => output.Approved
                ? [new TextBlock("Plan approved. Exiting plan mode on the next step — you may now begin implementation.")]
                : [new TextBlock("Plan review dismissed. Staying in plan mode and ending this turn until the user's next message.")]);

        tools.Register(tool, new ToolRegistrationOptions(
            When: resolveCtx =>
            {
                if (resolveCtx.Agent is not IAgent agent) return ValueTask.FromResult(false);
                var admitted = GetEffectiveActiveForPrompt(agent) || WasEverActive(agent.Session);
                return ValueTask.FromResult(admitted);
            }));
    }

    private void RegisterPlanCommand(CommandsService commands)
    {
        commands.Register(new CommandDefinition(
            Descriptor: new CommandDescriptor(
                Name: "plan",
                BuiltinId: "plan",
                Description: "Enter or exit plan mode (`/plan`, `/plan off`, or `/plan <task>`).",
                Aliases: ["计划"]),
            Handler: async invocation =>
            {
                var arg = invocation.RawArgs.Trim();

                if (string.Equals(arg, "off", StringComparison.OrdinalIgnoreCase))
                {
                    if (invocation.Attachments.Count > 0)
                        return new CommandOutcome(Success: false, Text: "`/plan off` does not accept image attachments.");

                    var outcome = Set(invocation.Agent, active: false);
                    var text = outcome switch
                    {
                        PlanSetOutcome.Committed => "Plan mode exited.",
                        PlanSetOutcome.Queued => "Plan mode exit queued for the next step.",
                        PlanSetOutcome.Cancelled => "Pending plan mode entry cancelled.",
                        _ => "Plan mode is already inactive."
                    };
                    return new CommandOutcome(Success: true, Text: text, StartedModelActivity: false);
                }

                var enterOutcome = Set(invocation.Agent, active: true);
                var hasBody = arg.Length > 0 || invocation.Attachments.Count > 0;

                if (!hasBody)
                {
                    var text = enterOutcome switch
                    {
                        PlanSetOutcome.Committed => "Plan mode entered.",
                        PlanSetOutcome.Queued => "Plan mode entry queued for the next step.",
                        PlanSetOutcome.Cancelled => "Pending plan mode exit cancelled.",
                        _ => "Plan mode is already active."
                    };
                    return new CommandOutcome(Success: true, Text: text, StartedModelActivity: false);
                }

                var blocks = new List<ContentBlock>(invocation.Attachments);
                if (arg.Length > 0) blocks.Add(new TextBlock(arg));

                var msg = new UserMessage(
                    Id: $"msg_user_{Guid.NewGuid():N}",
                    Content: blocks,
                    Source: new UserMessageSource("user"));

                if (invocation.Agent.Status == AgentStatus.Running)
                    invocation.Agent.Steer(msg);
                else
                    invocation.Agent.Followup(msg);

                return new CommandOutcome(Success: true, Text: "Plan mode entered.", StartedModelActivity: true);
            }));
    }
}
