using System.Collections.Concurrent;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Subagent.Core;

namespace Dsh.Workflow;

public sealed record SubagentWorkflowEngineConfig(
    string DefaultProvider = "spawn",
    int DefaultMaxTotalAgents = 32,
    int MaxConcurrentAgents = 4);

public sealed class SubagentWorkflowEnginePlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-workflow-ptc";
    public IReadOnlyList<string> Inject => [SubagentKeys.Subagents.Name];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var cfg = ParseConfig(config);
        var engine = new SubagentWorkflowEngine(ctx, cfg, new NodePtcWorkflowScriptRunner());
        ctx.Provide(WorkflowKeys.Engine, engine);
        return ValueTask.CompletedTask;
    }

    private static SubagentWorkflowEngineConfig ParseConfig(object? config)
    {
        if (config is SubagentWorkflowEngineConfig typed) return typed;
        if (config is not IReadOnlyDictionary<string, object?> map) return new SubagentWorkflowEngineConfig();

        var provider = map.TryGetValue("provider", out var p) && p is string ps && !string.IsNullOrWhiteSpace(ps)
            ? ps : "spawn";
        var maxTotal = map.TryGetValue("maxTotalAgents", out var mt) && mt is not null
            ? Convert.ToInt32(mt) : 32;
        var maxConc = map.TryGetValue("maxConcurrentAgents", out var mc) && mc is not null
            ? Convert.ToInt32(mc) : 4;

        return new SubagentWorkflowEngineConfig(provider, maxTotal, maxConc);
    }
}

/// <summary>
/// Workflow engine backed by ctx.subagents. Children use Caller delivery so results settle
/// directly to the script rather than injecting notices into the parent agent's inbox.
/// </summary>
public sealed class SubagentWorkflowEngine : WorkflowEngine
{
    private readonly SubagentWorkflowEngineConfig _config;
    private readonly IWorkflowScriptRunner _runner;

    public SubagentWorkflowEngine(
        HarnessContext defContext,
        SubagentWorkflowEngineConfig? config = null,
        IWorkflowScriptRunner? runner = null)
        : base(defContext)
    {
        _config = config ?? new SubagentWorkflowEngineConfig();
        if (_config.DefaultMaxTotalAgents < 1)
            throw new ArgumentOutOfRangeException(nameof(config), "DefaultMaxTotalAgents must be >= 1.");
        if (_config.MaxConcurrentAgents < 1)
            throw new ArgumentOutOfRangeException(nameof(config), "MaxConcurrentAgents must be >= 1.");

        _runner = runner ?? new NodePtcWorkflowScriptRunner();
    }

    public override IWorkflowRun Start(WorkflowStartRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Script))
            throw new WorkflowException("Workflow script must be non-empty.", WorkflowErrorCodes.InvalidRequest);
        if (request.Parent is null)
            throw new WorkflowException("Workflow start request requires a live parent agent.", WorkflowErrorCodes.InvalidRequest);

        var validatedMeta = WorkflowValidation.ValidateAndCloneMeta(request.Meta);
        var argsSnapshot = SnapshotArgs(request.Args);

        var effectiveMaxTotal = request.MaxTotalAgents is { } requestedCap
            ? requestedCap < 1
                ? throw new WorkflowException("maxTotalAgents must be a positive integer.", WorkflowErrorCodes.InvalidRequest)
                : Math.Min(requestedCap, _config.DefaultMaxTotalAgents)
            : _config.DefaultMaxTotalAgents;

        var providerName = string.IsNullOrWhiteSpace(request.SubagentProvider)
            ? _config.DefaultProvider
            : request.SubagentProvider;

        var subagents = DefContext.Get(SubagentKeys.Subagents);
        var info = new WorkflowRunInfo($"wf_{Guid.NewGuid():N}", validatedMeta);

        return new LiveWorkflowRun(
            engine: this,
            subagents: subagents,
            runner: _runner,
            info: info,
            request: request,
            argsSnapshot: argsSnapshot,
            providerName: providerName,
            maxTotalAgents: effectiveMaxTotal,
            maxConcurrentAgents: _config.MaxConcurrentAgents);
    }

    private sealed class LiveWorkflowRun : IWorkflowRun, IWorkflowHostBridge
    {
        private sealed record ActiveMember(
            int Seq,
            string Label,
            string? Phase,
            SubagentActivation Activation);

        private readonly SubagentWorkflowEngine _engine;
        private readonly SubagentRuntime _subagents;
        private readonly IWorkflowScriptRunner _runner;
        private readonly WorkflowRunInfo _info;
        private readonly WorkflowStartRequest _request;
        private readonly string _providerName;
        private readonly bool _providerIsLocal;
        private readonly int _maxTotalAgents;

        private readonly SemaphoreSlim _concurrencyGate;
        private readonly CancellationTokenSource _runCts;
        private readonly CancellationTokenRegistration _callerCancelReg;
        private readonly ConcurrentDictionary<int, ActiveMember> _openMembers = new();
        private readonly ConcurrentDictionary<int, byte> _endedSeqs = new();

        private string? _currentPhase;
        private int _nextSeq;
        private int _reservedBudget;
        private int _hostStartedCount;
        private volatile string? _cancelReason;
        private int _endEmitted;
        private int _disposed;

        private readonly Task<WorkflowResult> _executionTask;
        private readonly TaskCompletionSource _startGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LiveWorkflowRun(
            SubagentWorkflowEngine engine,
            SubagentRuntime subagents,
            IWorkflowScriptRunner runner,
            WorkflowRunInfo info,
            WorkflowStartRequest request,
            JsonElement argsSnapshot,
            string providerName,
            int maxTotalAgents,
            int maxConcurrentAgents)
        {
            _engine = engine;
            _subagents = subagents;
            _runner = runner;
            _info = info;
            _request = request;
            _providerName = providerName;
            _providerIsLocal = subagents.GetProvider(providerName)?.PrepareContinuable is not null;
            _maxTotalAgents = maxTotalAgents;
            _concurrencyGate = new SemaphoreSlim(maxConcurrentAgents, maxConcurrentAgents);
            _runCts = new CancellationTokenSource();

            _callerCancelReg = request.CancellationToken.Register(() => Cancel("Caller cancelled workflow."));

            _engine.EmitStart(_info);
            _executionTask = RunCoreAsync(argsSnapshot);
        }

        public string Id => _info.Id;
        public WorkflowMeta Meta => _info.Meta;
        public Task<WorkflowResult> Result
        {
            get
            {
                // Callers subscribe to lifecycle events before awaiting Result; opening the
                // gate here guarantees agent-start/end cannot fire before those subscriptions.
                _startGate.TrySetResult();
                return _executionTask;
            }
        }

        public void Cancel(string? reason = null)
        {
            _cancelReason ??= string.IsNullOrWhiteSpace(reason) ? "Workflow cancelled." : reason;
            try { _runCts.Cancel(); } catch (ObjectDisposedException) { }

            foreach (var (_, member) in _openMembers)
            {
                try { _subagents.Interrupt(member.Activation.ChildId, _request.Parent); } catch { }
            }
        }

        public void ReportPhase(string title)
        {
            _currentPhase = title;
            _engine.EmitPhase(_info, title);
        }

        public void ReportLog(string message) => _engine.EmitLog(_info, message);

        public async Task<WorkflowAgentCallOutcome> InvokeAgentAsync(
            WorkflowAgentCallRequest call,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(call.Task))
                throw new WorkflowException("agent() requires a non-empty task.", WorkflowErrorCodes.InvalidRequest);

            if (call.OutputSchema is { } schema)
                JsonSchemaValidator.AssertObjectJsonSchema(schema);

            var reserved = Interlocked.Increment(ref _reservedBudget);
            if (reserved > _maxTotalAgents)
            {
                Interlocked.Decrement(ref _reservedBudget);
                throw new WorkflowException(
                    $"Workflow exceeded maxTotalAgents ceiling ({_maxTotalAgents}).",
                    WorkflowErrorCodes.BudgetExceeded);
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _runCts.Token);
            var slotAcquired = false;

            try
            {
                await _concurrencyGate.WaitAsync(linked.Token).ConfigureAwait(false);
                slotAcquired = true;

                SubagentActivation activation;
                try
                {
                    activation = await _subagents.StartActivationAsync(new SubagentStartRequest(
                        Parent: _request.Parent,
                        ProviderName: _providerName,
                        Task: call.Task,
                        Name: call.Name,
                        Cwd: call.Cwd,
                        ToolFilter: call.AllowedTools is { Count: > 0 } ? new ToolRestriction(Allow: call.AllowedTools) : null,
                        OutputSchema: call.OutputSchema,
                        Delivery: SubagentDeliveryMode.Caller,
                        CancellationToken: linked.Token)).ConfigureAwait(false);
                }
                catch
                {
                    // The reservation must not leak when publication fails.
                    Interlocked.Decrement(ref _reservedBudget);
                    throw;
                }

                var seq = Interlocked.Increment(ref _nextSeq);
                Interlocked.Increment(ref _hostStartedCount);
                var label = string.IsNullOrWhiteSpace(call.Name) ? $"agent-{seq}" : call.Name;
                var member = new ActiveMember(seq, label, _currentPhase, activation);

                _openMembers[seq] = member;
                _engine.EmitAgentStart(_info, new WorkflowAgentInfo(
                    Seq: seq,
                    Label: label,
                    Phase: member.Phase,
                    ChildId: activation.ChildId,
                    Provider: _providerName,
                    Local: _providerIsLocal));

                SubagentResult childResult;
                try
                {
                    childResult = await activation.Result.WaitAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { _subagents.Interrupt(activation.ChildId, _request.Parent); } catch { }
                    EmitMemberEndOnce(member, WorkflowStopReasons.Cancelled, "Workflow cancelled.");
                    throw;
                }
                finally
                {
                    _openMembers.TryRemove(seq, out _);
                }

                var outcome = MapChildOutcome(childResult.StopReason);
                EmitMemberEndOnce(member, outcome, childResult.Diagnostic);

                var text = string.Join("", childResult.Output.OfType<TextBlock>().Select(b => b.Text));
                return new WorkflowAgentCallOutcome(
                    ChildId: activation.ChildId,
                    Text: text,
                    StopReason: childResult.StopReason,
                    Structured: childResult.Structured?.Clone(),
                    Diagnostic: childResult.Diagnostic);
            }
            finally
            {
                if (slotAcquired)
                    _concurrencyGate.Release();
            }
        }

        private async Task<WorkflowResult> RunCoreAsync(JsonElement argsSnapshot)
        {
            await _startGate.Task.ConfigureAwait(false);

            WorkflowResult finalResult;
            try
            {
                if (_runCts.IsCancellationRequested)
                {
                    finalResult = new WorkflowResult(
                        Value: WorkflowValidation.JsonNull(),
                        StopReason: WorkflowStopReasons.Cancelled,
                        AgentsStarted: Volatile.Read(ref _hostStartedCount),
                        Error: _cancelReason ?? "Workflow cancelled.");
                }
                else
                {
                    var cwd = _request.Parent.Session.Header.Cwd;
                    var scriptOutcome = await _runner.ExecuteAsync(
                        _request.Script, argsSnapshot, cwd, this, _runCts.Token).ConfigureAwait(false);

                    // Use the actual activation count, not the script's accepted-call count:
                    // the script may count rejected or cancelled calls.
                    finalResult = new WorkflowResult(
                        Value: scriptOutcome.Value,
                        StopReason: WorkflowStopReasons.Completed,
                        AgentsStarted: Volatile.Read(ref _hostStartedCount));
                }
            }
            catch (OperationCanceledException)
            {
                finalResult = new WorkflowResult(
                    Value: WorkflowValidation.JsonNull(),
                    StopReason: WorkflowStopReasons.Cancelled,
                    AgentsStarted: Volatile.Read(ref _hostStartedCount),
                    Error: _cancelReason ?? "Workflow cancelled.");
            }
            catch (Exception ex)
            {
                finalResult = new WorkflowResult(
                    Value: WorkflowValidation.JsonNull(),
                    StopReason: WorkflowStopReasons.Error,
                    AgentsStarted: Volatile.Read(ref _hostStartedCount),
                    Error: ex.Message);
            }
            finally
            {
                await DrainOpenMembersAsync().ConfigureAwait(false);
            }

            EmitEndOnce(finalResult);
            return finalResult;
        }

        private async Task DrainOpenMembersAsync()
        {
            var open = _openMembers.Values.ToArray();
            if (open.Length == 0) return;

            foreach (var member in open)
            {
                try { _subagents.Interrupt(member.Activation.ChildId, _request.Parent); } catch { }
            }

            foreach (var member in open)
            {
                try { await member.Activation.Result.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
                _openMembers.TryRemove(member.Seq, out _);
                EmitMemberEndOnce(member, WorkflowStopReasons.Cancelled, _cancelReason ?? "Workflow terminated.");
            }
        }

        private void EmitMemberEndOnce(ActiveMember member, string outcome, string? diagnostic)
        {
            if (!_endedSeqs.TryAdd(member.Seq, 0)) return;
            _engine.EmitAgentEnd(_info, new WorkflowAgentEndInfo(
                Seq: member.Seq,
                Label: member.Label,
                Phase: member.Phase,
                ChildId: member.Activation.ChildId,
                Outcome: outcome,
                Diagnostic: diagnostic));
        }

        private void EmitEndOnce(WorkflowResult result)
        {
            if (Interlocked.Exchange(ref _endEmitted, 1) != 0) return;
            _engine.EmitEnd(_info, new WorkflowResultInfo(
                StopReason: result.StopReason,
                AgentsStarted: result.AgentsStarted,
                Error: result.Error));
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            Cancel("Workflow disposed.");
            _startGate.TrySetResult();
            try { await _executionTask.ConfigureAwait(false); } catch { }
            await DrainOpenMembersAsync().ConfigureAwait(false);

            await _callerCancelReg.DisposeAsync().ConfigureAwait(false);
            _runCts.Dispose();
            _concurrencyGate.Dispose();
        }

        private static string MapChildOutcome(string subagentStopReason) => subagentStopReason switch
        {
            SubagentStopReasons.Completed => WorkflowStopReasons.Completed,
            SubagentStopReasons.Aborted => WorkflowStopReasons.Cancelled,
            _ => WorkflowStopReasons.Error
        };
    }
}
