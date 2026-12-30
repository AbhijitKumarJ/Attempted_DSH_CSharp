using System.Text;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Scope;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;

namespace Dsh.Core.AgentLoop;

internal sealed class ReactLoopAgent : IAgent
{
    public const string ModelSelectionEventType = "model/selection";

    private readonly HarnessContext _root;
    private readonly ScopeHandle _scope;
    private readonly ReactLoopInbox _inbox;
    private readonly SystemPromptProjection _systemPromptProj;
    private readonly ScopeTarget<IAgent> _carrier;
    private readonly AgentEventDispatcher _dispatch;
    private readonly Lock _driverGate = new();

    private ModelSelection? _modelSelection;
    private string? _lastHeaderFingerprint;
    private string? _lastRuntimeContext;
    private int _turnCounter;
    private int _attemptCounter;
    private int _frameRevision;
    private bool _disposed;

    private Task? _driverTask;
    private CancellationTokenSource? _activeTurnCts;
    private AgentCancelCause? _cancelCause;
    private bool _maintenanceRunning;
    private int _activeStep;
    private Exception? _lastEmittedError;
    private TaskCompletionSource? _maintenanceTcs;
    private TaskCompletionSource _idleTcs = CreateCompletedTcs();
    private TaskCompletionSource? _retiringIdleTcs;
    private readonly Queue<(AgentStatus Status, TaskCompletionSource? IdleTcs)> _statusQueue = new();
    private bool _drainingStatus;

    public string Id => Session.Id;
    public Session.Session Session { get; }
    public HarnessContext Context => _scope.Context;
    public AgentOptions Options { get; }
    public AgentStatus Status { get; private set; } = AgentStatus.Idle;
    public IAgentInbox Inbox => _inbox;

    public ReactLoopAgent(HarnessContext loopCtx, Session.Session session, AgentOptions options, object? parentScopeKey)
    {
        _root = loopCtx.Root;
        Session = session;
        Options = options;
        _scope = ScopeRuntime.CreateScope(loopCtx, this, parentScopeKey);
        _carrier = ScopeRuntime.Target<IAgent>(this);
        _dispatch = new AgentEventDispatcher(loopCtx, this, _carrier);
        _inbox = new ReactLoopInbox(session);
        _systemPromptProj = new SystemPromptProjection(session);

        // Restore turn counter and model selection from any existing log.
        foreach (var ev in session.SnapshotEvents())
        {
            if (ev.Type == SessionEventTypes.TurnStart)
                _turnCounter = Math.Max(_turnCounter, LosslessJson.Deserialize<TurnStartData>(ev.Data).Turn);
            else if (ev.Type == ModelSelectionEventType)
                _modelSelection = LosslessJson.Deserialize<ModelSelection>(ev.Data);
        }

        if (_modelSelection is null && options.Provider is not null && options.Model is not null)
            _modelSelection = new ModelSelection(options.Provider, options.Model, options.ReasoningEffort);
    }

    public ModelSelection? CurrentModel() => _modelSelection;

    public void SelectModel(ModelSelection selection)
    {
        Session.Append(ModelSelectionEventType, selection);
        _modelSelection = selection;
    }

    public void Send(UserMessage message, InboxTarget target, bool wakeup)
    {
        lock (_driverGate)
        {
            if (_disposed) throw new ObjectDisposedException($"Agent '{Id}' is disposed.");
        }
        _inbox.Enqueue(message, target);
        if (wakeup) EnsureDriverRunning();
    }

    public void Followup(UserMessage message) => Send(message, InboxTarget.NextTurn, wakeup: true);
    public void Steer(UserMessage message) => Send(message, InboxTarget.NextStep, wakeup: true);
    public void Inject(UserMessage message) => Send(message, InboxTarget.NextStep, wakeup: false);

    public void Cancel(AgentCancelCause cause, CancelOptions? options = null)
    {
        CancellationTokenSource? cts;
        lock (_driverGate)
        {
            _cancelCause = cause;
            cts = _activeTurnCts;
        }

        if (options?.KeepInbox != true)
            _inbox.ClearAll();

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Raced with turn or maintenance completion disposing cts after snapshotting.
        }
    }

    public async Task<T> RunMaintenanceAsync<T>(Func<CancellationToken, Task<T>> task)
    {
        await WhenIdleAsync().ConfigureAwait(false);
        CancellationTokenSource cts;
        TaskCompletionSource maintenanceDone;
        lock (_driverGate)
        {
            if (_disposed)
                throw new ObjectDisposedException($"Agent '{Id}' is disposed.");
            if (Status != AgentStatus.Idle || _maintenanceRunning)
                throw new InvalidOperationException($"Agent '{Id}' must be idle to run maintenance.");
            _maintenanceRunning = true;
            _idleTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _retiringIdleTcs = null;
            cts = new CancellationTokenSource();
            _activeTurnCts = cts;
            maintenanceDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _maintenanceTcs = maintenanceDone;
        }

        try
        {
            return await task(cts.Token).ConfigureAwait(false);
        }
        finally
        {
            TaskCompletionSource? startGate = null;
            lock (_driverGate)
            {
                _maintenanceRunning = false;
                _activeTurnCts = null;
                _maintenanceTcs = null;
                if (!_disposed && _inbox.HasAny)
                    startGate = TryStartDriverLocked();
                else
                    _idleTcs.TrySetResult();
            }

            cts.Dispose();
            maintenanceDone.TrySetResult();

            try
            {
                DrainStatusEmissions();
            }
            finally
            {
                startGate?.TrySetResult();
            }
        }
    }

    public Task WhenIdleAsync()
    {
        lock (_driverGate) { return _idleTcs.Task; }
    }

    public async ValueTask DisposeInternalAsync()
    {
        lock (_driverGate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        Cancel(new AgentCancelCause("disposed"));

        Task? runningDriver;
        Task? runningMaintenance;
        lock (_driverGate)
        {
            runningDriver = _driverTask;
            runningMaintenance = _maintenanceTcs?.Task;
        }

        if (runningMaintenance is not null)
        {
            try { await runningMaintenance.ConfigureAwait(false); } catch { /* drained */ }
        }
        if (runningDriver is not null)
        {
            try { await runningDriver.ConfigureAwait(false); } catch { /* drained */ }
        }

        await _scope.DisposeAsync().ConfigureAwait(false);
    }

    private void EnsureDriverRunning()
    {
        TaskCompletionSource? startGate;
        lock (_driverGate)
        {
            startGate = TryStartDriverLocked();
        }

        try
        {
            DrainStatusEmissions();
        }
        finally
        {
            startGate?.TrySetResult();
        }
    }

    private TaskCompletionSource? TryStartDriverLocked()
    {
        if (_disposed || _maintenanceRunning || _driverTask is not null)
            return null;

        if (_idleTcs.Task.IsCompleted || ReferenceEquals(_idleTcs, _retiringIdleTcs))
        {
            _idleTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _retiringIdleTcs = null;
        }

        if (Status != AgentStatus.Running)
        {
            Status = AgentStatus.Running;
            _statusQueue.Enqueue((AgentStatus.Running, null));
        }

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _driverTask = Task.Run(async () =>
        {
            await startGate.Task.ConfigureAwait(false);
            await RunDriverLoopAsync().ConfigureAwait(false);
        });
        return startGate;
    }

    private async Task RunDriverLoopAsync()
    {
        var registry = _root.Get(AgentKeys.Agents);
        await registry.WithInitiatorAsync(this, async () =>
        {
            try
            {
                while (true)
                {
                    lock (_driverGate)
                    {
                        if (_disposed || !_inbox.HasAny) break;
                    }
                    await RunTurnAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Cancellation and disposal never emit agent/error.
            }
            catch (Exception ex)
            {
                // Failures outside an open turn still surface through agent/error before
                // the driver returns the agent to Idle.
                EmitErrorOnce(_turnCounter, _activeStep, ex);
            }
            finally
            {
                TaskCompletionSource? startGate = null;
                lock (_driverGate)
                {
                    _driverTask = null;
                    if (!_disposed && _inbox.HasAny)
                    {
                        startGate = TryStartDriverLocked();
                    }
                    else
                    {
                        var completedTcs = _idleTcs;
                        _retiringIdleTcs = completedTcs;
                        if (Status != AgentStatus.Idle)
                        {
                            Status = AgentStatus.Idle;
                            _statusQueue.Enqueue((AgentStatus.Idle, completedTcs));
                        }
                        else
                        {
                            _retiringIdleTcs = null;
                            completedTcs.TrySetResult();
                        }
                    }
                }

                try
                {
                    DrainStatusEmissions();
                }
                finally
                {
                    startGate?.TrySetResult();
                }
            }
        }).ConfigureAwait(false);
    }

    private async Task RunTurnAsync()
    {
        var turn = ++_turnCounter;
        using var turnCts = new CancellationTokenSource();
        lock (_driverGate)
        {
            _activeTurnCts = turnCts;
            _cancelCause = null;
        }

        Session.Append(SessionEventTypes.TurnStart, new TurnStartData(turn));
        TurnEndReason? endReason = null;
        var stickyMaxTokens = false;
        var step = 0;

        try
        {
            while (true)
            {
                step++;
                _activeStep = step;
                var claimBoundary = step == 1 ? InboxTarget.NextTurn : InboxTarget.NextStep;
                var claimed = _inbox.Claim(claimBoundary);

                var selection = CurrentModel()
                    ?? throw new InvalidOperationException($"Agent '{Id}' has no provider/model configured.");

                var toolsSvc = _root.Get(ToolsKeys.Tools);
                var spSvc = _root.Get(SystemPromptKeys.SystemPrompt);

                var resolvedTools = await toolsSvc.ResolveAsync(new ToolResolveContext(
                    ScopeKey: this,
                    Agent: this,
                    Provider: selection.Provider,
                    Model: selection.Model,
                    CancellationToken: turnCts.Token)).ConfigureAwait(false);

                var assembly = await spSvc.AssembleAsync(new AssembleRequest(
                    ScopeKey: this,
                    Agent: this,
                    Provider: selection.Provider,
                    Model: selection.Model,
                    CancellationToken: turnCts.Token)).ConfigureAwait(false);

                // Phase 1: agent/pre-step waterfall (default injects changed runtime context).
                var prePayload = new PreStepPayload(this, claimed, turn, step, selection, turnCts.Token);
                var decision = await _root.Events.WaterfallAsync<PreStepPayload, PreStepDecision>(
                    AgentKeys.PreStep,
                    prePayload,
                    () => ValueTask.FromResult<PreStepDecision>(new PreStepDecision.Enter(AppendRuntimeContextIfChanged(claimed, assembly))),
                    _carrier).ConfigureAwait(false);

                if (decision is PreStepDecision.Reject rej)
                {
                    endReason = new TurnEndReason("blocked", rej.Reason);
                    break;
                }

                var enter = (PreStepDecision.Enter)decision;
                if (step == 1 && enter.Messages.Count == 0)
                {
                    endReason = new TurnEndReason("completed");
                    break;
                }

                // Phase 2-4: Execute one step (supporting in-step retries).
                var outcome = await RunStepAsync(turn, step, selection, enter, assembly, resolvedTools, turnCts.Token).ConfigureAwait(false);

                if (outcome.WasMaxTokens) stickyMaxTokens = true;
                if (outcome.Aborted)
                {
                    endReason = new TurnEndReason("aborted", _cancelCause?.Reason);
                    break;
                }

                if (outcome.ContinueToNextStep && !outcome.TurnConcluded)
                    continue;

                if (_inbox.NextStep.Count > 0)
                    continue;

                // Phase 5: agent/turn-stopping checkpoint (data decides: listeners steer to continue).
                await _root.Events.SerialAsync<TurnStoppingPayload, object?>(
                    AgentKeys.TurnStopping,
                    new TurnStoppingPayload(this, turn, turnCts.Token),
                    _carrier).ConfigureAwait(false);

                if (_inbox.NextStep.Count > 0)
                    continue;

                endReason = stickyMaxTokens
                    ? new TurnEndReason("max-tokens")
                    : new TurnEndReason("completed");
                break;
            }
        }
        catch (OperationCanceledException) when (turnCts.IsCancellationRequested)
        {
            endReason = new TurnEndReason("aborted", _cancelCause?.Reason);
        }
        catch (Exception ex)
        {
            EmitErrorOnce(turn, step, ex);
            var code = ex is HarnessException he ? he.Code : null;
            endReason = new TurnEndReason("error", ex.Message, code);
        }
        finally
        {
            _activeStep = 0;
            lock (_driverGate) { _activeTurnCts = null; }
            Session.Append(SessionEventTypes.TurnEnd, new TurnEndData(turn, endReason ?? new TurnEndReason("completed")));
        }
    }

    private void EmitErrorOnce(int turn, int step, Exception error)
    {
        if (ReferenceEquals(Volatile.Read(ref _lastEmittedError), error))
            return;
        Volatile.Write(ref _lastEmittedError, error);
        _dispatch.EmitError(turn, step, error);
    }

    private sealed record StepOutcome(bool ContinueToNextStep, bool TurnConcluded, bool WasMaxTokens, bool Aborted);

    private async Task<StepOutcome> RunStepAsync(
        int turn,
        int step,
        ModelSelection selection,
        PreStepDecision.Enter enter,
        PromptAssembly assembly,
        ResolvedToolSet resolvedTools,
        CancellationToken ct)
    {
        Session.Append(SessionEventTypes.StepStart, new StepStartData(turn, step));
        var recovery = new SessionRepair.ToolCallRecovery("interrupted");
        await using var watchSub = _root.On(SessionKeys.Event, pair =>
        {
            if (ReferenceEquals(pair.Session, Session)) recovery.Observe(pair.Event);
        });

        var stepReason = "completed";
        var firstAttempt = true;
        AssistantStreamAttempt? currentAttempt = null;

        try
        {
            var llm = _root.Get(LlmKeys.Llm);
            var toolsSvc = _root.Get(ToolsKeys.Tools);

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                // 1. Bind adapter generation BEFORE committing step inputs (cancellation-safe).
                var callConfig = new CallConfig(selection.Provider, selection.Model, Options.MaxTokens, selection.ReasoningEffort);
                var prepared = await llm.PrepareCallAsync(callConfig, ct).ConfigureAwait(false);

                // 2. Synchronous admission into the durable log.
                var startsSeries = firstAttempt && enter.StartsRequestSeries;
                var renderedPrompt = SystemPromptService.RenderPrompt(assembly);
                _systemPromptProj.Reconcile(Session, renderedPrompt, prepared.ModelInfo.SystemPromptUpdate, startsSeries);

                if (firstAttempt)
                {
                    foreach (var msg in enter.Messages)
                    {
                        Session.Append(
                            SessionEventTypes.UserMessage,
                            new UserMessageEventData(msg),
                            new SurfaceIntent(SurfaceOp.Append));
                    }
                    firstAttempt = false;
                }

                // 3. Log request/header if config or tools changed, then derive messages strictly from the log.
                var activeSchemas = assembly.Tools;
                LogHeaderIfChanged(prepared.ResolvedConfig, activeSchemas, startsSeries);

                var derivedMessages = Session.DeriveMessages();
                var genOptions = new GenerateOptions(
                    Provider: prepared.ResolvedConfig.Provider,
                    Model: prepared.ResolvedConfig.Model,
                    Messages: derivedMessages,
                    Tools: activeSchemas,
                    MaxTokens: prepared.ResolvedConfig.MaxTokens,
                    ReasoningEffort: prepared.ResolvedConfig.ReasoningEffort,
                    SessionId: Session.Id,
                    IsAgentLoopRequest: true,
                    CancellationToken: ct);

                // 4. Stream through llm/stream waterfall + AssistantStreamAttempt.
                var attempt = new AssistantStreamAttempt(
                    Session.Id,
                    ++_attemptCounter,
                    () => Interlocked.Increment(ref _frameRevision),
                    turn,
                    step,
                    frame => _dispatch.EmitAssistantStream(frame));
                currentAttempt = attempt;

                try
                {
                    await foreach (var chunk in prepared.Stream(genOptions).WithCancellation(ct).ConfigureAwait(false))
                        attempt.Push(chunk);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    CommitAbortedAttempt(attempt, turn, step, new LlmFailure(LlmFailureCodes.Aborted, "Aborted"));
                    stepReason = "aborted";
                    return new StepOutcome(ContinueToNextStep: false, TurnConcluded: false, WasMaxTokens: false, Aborted: true);
                }

                // 5. Handle failed/aborted finish via agent/request-error waterfall (in-step retry).
                if (attempt.Finish is ErrorFinish ef)
                {
                    var attemptEv = Session.Append(
                        SessionEventTypes.AssistantAttempt,
                        new AssistantAttemptData(turn, step, attempt.AttemptId, attempt.CompactStream(), ef, attempt.Usage));
                    attempt.SettleCommitted(SessionEventTypes.AssistantAttempt, attemptEv.Seq);

                    var errAction = await _root.Events.WaterfallAsync<RequestErrorPayload, RequestErrorAction?>(
                        AgentKeys.RequestError,
                        new RequestErrorPayload(this, turn, step, selection.Provider, ef.Failure, prepared.RetryPolicy, ct),
                        () => ValueTask.FromResult<RequestErrorAction?>(null),
                        _carrier).ConfigureAwait(false);

                    if (errAction?.Kind == "retry")
                        continue; // Retry inside the SAME open step!

                    stepReason = "error";
                    throw new LlmException(ef.Failure);
                }

                if (attempt.Finish is AbortedFinish af)
                {
                    CommitAbortedAttempt(attempt, turn, step, af.Failure);
                    stepReason = "aborted";
                    return new StepOutcome(ContinueToNextStep: false, TurnConcluded: false, WasMaxTokens: false, Aborted: true);
                }

                // 6. Commit successful assistant/message BEFORE settling live frame.
                var blocks = attempt.Blocks();
                var asstMsg = new AssistantMessage($"asst-{Guid.NewGuid():N}", blocks, Interrupted: false, Usage: attempt.Usage);
                var asstEv = Session.Append(
                    SessionEventTypes.AssistantMessage,
                    new AssistantMessageWithStreamData(asstMsg, turn, step, attempt.CompactStream(), attempt.ReplayState),
                    new SurfaceIntent(SurfaceOp.Append));
                attempt.SettleCommitted(SessionEventTypes.AssistantMessage, asstEv.Seq);

                var wasMaxTokens = attempt.Finish is MaxTokensFinish;
                var toolCalls = blocks.OfType<ToolCallBlock>().ToList();
                if (toolCalls.Count == 0)
                    return new StepOutcome(ContinueToNextStep: false, TurnConcluded: false, WasMaxTokens: wasMaxTokens, Aborted: false);

                // 7. Log tool/call records and dispatch batch through ctx.tools.
                foreach (var tc in toolCalls)
                    Session.Append(SessionEventTypes.ToolCall, new ToolCallEventData(tc.Id, tc.Name, tc.ArgumentsJson, turn, step));

                var batchResult = await toolsSvc.ExecuteAsync(new ToolBatchInput(
                    Calls: toolCalls,
                    ResolvedTools: resolvedTools,
                    ScopeKey: this,
                    Agent: this,
                    MaxParallelToolCalls: Options.MaxParallelToolCalls,
                    CancellationToken: ct)).ConfigureAwait(false);

                foreach (var res in batchResult.Results)
                {
                    var trMsg = new ToolResultMessage(
                        Id: $"tr-{res.CallId}",
                        Source: new ToolResultSource(res.CallId, res.ToolName),
                        Content: res.Content,
                        IsError: res.IsError,
                        ErrorCode: res.Error?.Code);

                    Session.Append(
                        SessionEventTypes.ToolResult,
                        new ToolResultEventData(trMsg, turn, step),
                        new SurfaceIntent(SurfaceOp.Append));
                }

                if (ct.IsCancellationRequested)
                {
                    stepReason = "aborted";
                    return new StepOutcome(ContinueToNextStep: false, TurnConcluded: false, WasMaxTokens: wasMaxTokens, Aborted: true);
                }

                // Enqueue any post-execute additionalContexts for the next step.
                foreach (var extra in batchResult.AdditionalContexts)
                    _inbox.Enqueue(extra, InboxTarget.NextStep);

                return new StepOutcome(
                    ContinueToNextStep: true,
                    TurnConcluded: batchResult.TurnConcluded,
                    WasMaxTokens: wasMaxTokens,
                    Aborted: false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            currentAttempt?.Abandon();
            SynthesizeToolClosers(recovery);
            stepReason = "aborted";
            throw;
        }
        catch
        {
            currentAttempt?.Abandon();
            SynthesizeToolClosers(recovery);
            stepReason = "error";
            throw;
        }
        finally
        {
            Session.Append(SessionEventTypes.StepEnd, new StepEndData(turn, step, stepReason));
        }
    }

    private void CommitAbortedAttempt(AssistantStreamAttempt attempt, int turn, int step, LlmFailure failure)
    {
        var partial = attempt.InterruptedBlocks();
        if (partial.Count > 0)
        {
            var interruptedMsg = new AssistantMessage($"asst-{Guid.NewGuid():N}", partial, Interrupted: true, Usage: attempt.Usage);
            var ev = Session.Append(
                SessionEventTypes.AssistantMessage,
                new AssistantMessageWithStreamData(interruptedMsg, turn, step, attempt.CompactStream()),
                new SurfaceIntent(SurfaceOp.Append));
            attempt.SettleCommitted(SessionEventTypes.AssistantMessage, ev.Seq);
        }
        else
        {
            var ev = Session.Append(
                SessionEventTypes.AssistantAttempt,
                new AssistantAttemptData(turn, step, attempt.AttemptId, attempt.CompactStream(),
                    new AbortedFinish(failure), attempt.Usage));
            attempt.SettleCommitted(SessionEventTypes.AssistantAttempt, ev.Seq);
        }
    }

    private void SynthesizeToolClosers(SessionRepair.ToolCallRecovery recovery)
    {
        foreach (var closer in recovery.BuildClosers().Where(e => e.Type == SessionEventTypes.ToolResult))
        {
            var data = LosslessJson.Deserialize<ToolResultEventData>(closer.Data);
            Session.Append(SessionEventTypes.ToolResult, data, new SurfaceIntent(SurfaceOp.Append));
        }
    }

    private IReadOnlyList<UserMessage> AppendRuntimeContextIfChanged(IReadOnlyList<UserMessage> claimed, PromptAssembly assembly)
    {
        var rendered = SystemPromptService.RenderContextSections(assembly);
        if (string.IsNullOrWhiteSpace(rendered) || string.Equals(rendered, _lastRuntimeContext, StringComparison.Ordinal))
            return claimed;

        _lastRuntimeContext = rendered;
        var ctxMsg = new UserMessage(
            Id: $"rtctx-{Guid.NewGuid():N}",
            Content: [new TextBlock($"<runtime-context>\n{rendered}\n</runtime-context>")],
            Source: new UserMessageSource("runtime-context"));

        return [.. claimed, ctxMsg];
    }

    private void LogHeaderIfChanged(CallConfig config, IReadOnlyList<ToolSchema> tools, bool forceNewSeries)
    {
        var payload = new RequestHeaderEventData(config, tools);
        var fp = Encoding.UTF8.GetString(LosslessJson.SerializeToUtf8Bytes(payload));
        if (!forceNewSeries && string.Equals(fp, _lastHeaderFingerprint, StringComparison.Ordinal))
            return;

        _lastHeaderFingerprint = fp;
        Session.Append(SessionEventTypes.RequestHeader, payload);
    }

    private void DrainStatusEmissions()
    {
        lock (_driverGate)
        {
            if (_drainingStatus || _statusQueue.Count == 0)
                return;
            _drainingStatus = true;
        }

        try
        {
            while (true)
            {
                (AgentStatus Status, TaskCompletionSource? IdleTcs) next;
                lock (_driverGate)
                {
                    if (_statusQueue.Count == 0)
                    {
                        _drainingStatus = false;
                        return;
                    }
                    next = _statusQueue.Dequeue();
                }

                try
                {
                    EmitStatus(next.Status);
                }
                finally
                {
                    if (next.IdleTcs is not null)
                    {
                        lock (_driverGate)
                        {
                            if (ReferenceEquals(_retiringIdleTcs, next.IdleTcs))
                                _retiringIdleTcs = null;
                        }
                        next.IdleTcs.TrySetResult();
                    }
                }
            }
        }
        catch
        {
            lock (_driverGate) { _drainingStatus = false; }
            throw;
        }
    }

    private void EmitStatus(AgentStatus next) => _dispatch.EmitStatus(next);

    private static TaskCompletionSource CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }
}
