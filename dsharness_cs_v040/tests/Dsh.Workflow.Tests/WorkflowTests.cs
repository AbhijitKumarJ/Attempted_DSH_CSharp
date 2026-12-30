using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Subagent.Core;
using Dsh.Workflow;
using Xunit;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Workflow.Tests;

public sealed class WorkflowTests
{
    [Fact]
    public async Task Start_RejectsInvalidMetaSynchronously_WithoutEmittingStart()
    {
        var (ctx, engine, root, _) = await BootAsync(new DelegateScriptRunner((_, _, _, _, _) =>
            Task.FromResult(new ScriptExecutionOutcome(WorkflowValidation.JsonNull()))));
        await using var fiber = ctx.Fiber;

        var started = false;
        ctx.On(WorkflowKeys.Start, _ => started = true, new EventOptions(Global: true));

        var ex = Assert.Throws<WorkflowException>(() => engine.Start(new WorkflowStartRequest(
            Script: "return 1;",
            Meta: new WorkflowMeta("Invalid Name With Spaces", "desc"),
            Parent: root)));

        Assert.Equal(WorkflowErrorCodes.InvalidRequest, ex.Code);
        Assert.False(started);
    }

    [Fact]
    public async Task Workflow_FanOutFanIn_WithStructuredOutputs_EmitsPairedEventsAndSkipsParentInbox()
    {
        var runner = new DelegateScriptRunner(async (_, _, _, host, ct) =>
        {
            host.ReportPhase("analyze");
            host.ReportLog("starting two parallel reviewers");

            using var schemaDoc = JsonDocument.Parse("""{"type":"object","properties":{"score":{"type":"integer"}},"required":["score"]}""");
            var schema = schemaDoc.RootElement.Clone();

            var t1 = host.InvokeAgentAsync(new WorkflowAgentCallRequest("review A", Name: "rev-a", OutputSchema: schema), ct);
            var t2 = host.InvokeAgentAsync(new WorkflowAgentCallRequest("review B", Name: "rev-b", OutputSchema: schema), ct);
            var outcomes = await Task.WhenAll(t1, t2);

            var sum = outcomes.Sum(o => o.Structured!.Value.GetProperty("score").GetInt32());
            using var resDoc = JsonDocument.Parse("{\"totalScore\":" + sum + ",\"count\":" + outcomes.Length + "}");
            return new ScriptExecutionOutcome(resDoc.RootElement.Clone(), ScriptAcceptedAgentCount: 2);
        });

        var (ctx, engine, root, fakeParent) = await BootAsync(runner);
        await using var fiber = ctx.Fiber;

        var phases = new List<string>();
        var logs = new List<string>();
        var starts = new List<WorkflowAgentInfo>();
        var ends = new List<WorkflowAgentEndInfo>();
        WorkflowResultInfo? endInfo = null;

        // A throwing listener must be contained without blocking sibling observers.
        ctx.On(WorkflowKeys.Phase, _ => throw new InvalidOperationException("bad subscriber"), new EventOptions(Global: true));
        ctx.On(WorkflowKeys.Phase, ev => phases.Add(ev.Title), new EventOptions(Global: true));
        ctx.On(WorkflowKeys.Log, ev => logs.Add(ev.Message), new EventOptions(Global: true));
        ctx.On(WorkflowKeys.AgentStart, ev => starts.Add(ev.Agent), new EventOptions(Global: true));
        ctx.On(WorkflowKeys.AgentEnd, ev => ends.Add(ev.Agent), new EventOptions(Global: true));
        ctx.On(WorkflowKeys.End, ev => endInfo = ev.Result, new EventOptions(Global: true));

        await using var run = engine.Start(new WorkflowStartRequest(
            Script: "// delegate-driven",
            Meta: new WorkflowMeta("code-review", "Parallel review"),
            Parent: root));

        var result = await run.Result;

        Assert.Equal(WorkflowStopReasons.Completed, result.StopReason);
        Assert.Equal(2, result.AgentsStarted);
        Assert.Equal(20, result.Value.GetProperty("totalScore").GetInt32());

        Assert.Equal(new[] { "analyze" }, phases);
        Assert.Equal(new[] { "starting two parallel reviewers" }, logs);
        Assert.Equal(2, starts.Count);
        Assert.Equal(starts.Select(s => s.Seq).Order(), ends.Select(e => e.Seq).Order());
        Assert.All(ends, e => Assert.Equal(WorkflowStopReasons.Completed, e.Outcome));
        Assert.NotNull(endInfo);
        Assert.Equal(WorkflowStopReasons.Completed, endInfo!.StopReason);

        Assert.Empty(fakeParent.ReceivedMessages);
    }

    [Fact]
    public async Task Workflow_EnforcesHiddenMaxTotalAgentsCeiling()
    {
        var runner = new DelegateScriptRunner(async (_, _, _, host, ct) =>
        {
            await host.InvokeAgentAsync(new WorkflowAgentCallRequest("first"), ct);
            await host.InvokeAgentAsync(new WorkflowAgentCallRequest("second-over-limit"), ct);
            return new ScriptExecutionOutcome(WorkflowValidation.JsonNull());
        });

        var (ctx, engine, root, _) = await BootAsync(runner);
        await using var fiber = ctx.Fiber;

        await using var run = engine.Start(new WorkflowStartRequest(
            Script: "// budget test",
            Meta: new WorkflowMeta("budget-check", "Tests agent cap"),
            Parent: root,
            MaxTotalAgents: 1));

        var result = await run.Result;

        Assert.Equal(WorkflowStopReasons.Error, result.StopReason);
        Assert.Equal(1, result.AgentsStarted);
        Assert.Contains("maxTotalAgents", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Workflow_CancelSynthesizesCancelledMemberEnd_AndSettlesWithoutRejecting()
    {
        var childStartedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var runner = new DelegateScriptRunner(async (_, _, _, host, ct) =>
        {
            await host.InvokeAgentAsync(new WorkflowAgentCallRequest("hang-forever", Name: "slow"), ct);
            return new ScriptExecutionOutcome(WorkflowValidation.JsonNull());
        });

        var (ctx, engine, root, _) = await BootAsync(runner, hangChild: true, onChildStart: () => childStartedGate.TrySetResult());
        await using var fiber = ctx.Fiber;

        var ended = new List<WorkflowAgentEndInfo>();
        ctx.On(WorkflowKeys.AgentEnd, ev => ended.Add(ev.Agent), new EventOptions(Global: true));

        await using var run = engine.Start(new WorkflowStartRequest(
            Script: "// hang",
            Meta: new WorkflowMeta("cancel-check", "Cancels active child"),
            Parent: root));

        var resultTask = run.Result;
        await childStartedGate.Task.WaitAsync(TimeSpan.FromSeconds(2));
        run.Cancel("user aborted");

        var result = await resultTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(WorkflowStopReasons.Cancelled, result.StopReason);
        var memberEnd = Assert.Single(ended);
        Assert.Equal(WorkflowStopReasons.Cancelled, memberEnd.Outcome);
    }

    [Fact]
    public async Task WorkflowTool_AppendsOrderedDurableChatRecords_ToParentSession()
    {
        var runner = new DelegateScriptRunner(async (_, _, _, host, ct) =>
        {
            host.ReportPhase("step-1");
            await host.InvokeAgentAsync(new WorkflowAgentCallRequest("work", Name: "worker-1"), ct);
            using var doc = JsonDocument.Parse("""{"ok":true}""");
            return new ScriptExecutionOutcome(doc.RootElement.Clone(), ScriptAcceptedAgentCount: 1);
        });

        var (ctx, _, root, _) = await BootAsync(runner);
        await using var fiber = ctx.Fiber;

        await ctx.Plugin(new WorkflowToolPlugin()).AwaitAsync();

        var tools = ctx.TryGet(ToolsKeys.Tools) ?? throw new InvalidOperationException("no tools service");
        var resolved = await tools.ResolveAsync();
        var wfTool = Assert.Single(resolved.Tools, t => t.Name == "workflow");

        using var argsDoc = JsonDocument.Parse("""
            {
              "script": "return { ok: true };",
              "meta": { "name": "durable-test", "description": "Verifies parent chat records" }
            }
            """);

        var outcome = await wfTool.InvokeRawAsync(
            argsDoc.RootElement.Clone(),
            new ToolRunContext("tc_wf_1", "workflow", null, root, CancellationToken.None));

        Assert.Equal("completed", outcome.CanonicalOutput.GetProperty("stopReason").GetString());

        var wfEventTypes = root.Session.SnapshotEvents()
            .Where(e => e.Type.StartsWith("tool-workflow/", StringComparison.Ordinal))
            .Select(e => e.Type)
            .ToList();

        Assert.Equal(
            new[]
            {
                WorkflowSessionEventTypes.RunStart,
                WorkflowSessionEventTypes.MemberStart,
                WorkflowSessionEventTypes.MemberEnd,
                WorkflowSessionEventTypes.RunEnd
            },
            wfEventTypes);
    }

    // --- Test Harness Helpers ---

    private static async Task<(HarnessContext Ctx, SubagentWorkflowEngine Engine, IAgent Root, RecordingRootAgent FakeRoot)>
        BootAsync(IWorkflowScriptRunner runner, bool hangChild = false, Action? onChildStart = null)
    {
        var ctx = new HarnessContext();
        await ctx.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await ctx.Plugin(new ToolsPlugin()).AwaitAsync();
        await ctx.Plugin(new SessionStorePlugin()).AwaitAsync();
        await ctx.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await ctx.Plugin(new SubagentPlugin()).AwaitAsync();

        var subagents = ctx.Get(SubagentKeys.Subagents);
        subagents.RegisterProvider(new FakeSubagentProvider(hangChild, onChildStart));

        var engine = new SubagentWorkflowEngine(ctx, new SubagentWorkflowEngineConfig(DefaultProvider: "fake"), runner);
        ctx.Provide(WorkflowKeys.Engine, engine);

        var session = ctx.Get(SessionKeys.Sessions).Create("root_wf", new CreateSessionOptions(Path.GetTempPath()));
        var root = new RecordingRootAgent(session, ctx);
        return (ctx, engine, root, root);
    }

    private sealed class DelegateScriptRunner(
        Func<string, JsonElement, string, IWorkflowHostBridge, CancellationToken, Task<ScriptExecutionOutcome>> fn)
        : IWorkflowScriptRunner
    {
        public Task<ScriptExecutionOutcome> ExecuteAsync(
            string script,
            JsonElement args,
            string workingDirectory,
            IWorkflowHostBridge host,
            CancellationToken ct) => fn(script, args, workingDirectory, host, ct);
    }

    private sealed class FakeSubagentProvider(bool hang, Action? onStart) : ISubagentProvider
    {
        public string Name => "fake";
        public SubagentCapabilities Capabilities => SubagentCapabilities.Cwd | SubagentCapabilities.OutputSchema;
        public bool InheritsParentContext => false;

        public Func<ResolvedSubagentStartRequest, ValueTask<ISubagentRun>> Start => req =>
        {
            onStart?.Invoke();
            return ValueTask.FromResult<ISubagentRun>(new FakeSubagentRun(req, hang));
        };

        private sealed class FakeSubagentRun : ISubagentRun
        {
            private readonly CancellationTokenSource _cts = new();
            public Task<SubagentResult> Result { get; }

            public FakeSubagentRun(ResolvedSubagentStartRequest req, bool hang)
            {
                if (hang)
                {
                    Result = WaitUntilCancelledAsync();
                }
                else
                {
                    JsonElement? structured = null;
                    if (req.OutputSchema is not null)
                    {
                        using var doc = JsonDocument.Parse("""{"score":10}""");
                        structured = doc.RootElement.Clone();
                    }

                    Result = Task.FromResult(new SubagentResult(
                        Output: [new TextBlock($"done:{req.Task}")],
                        StopReason: SubagentStopReasons.Completed,
                        Structured: structured));
                }
            }

            private async Task<SubagentResult> WaitUntilCancelledAsync()
            {
                try { await Task.Delay(Timeout.Infinite, _cts.Token); }
                catch (OperationCanceledException) { }
                return new SubagentResult([], SubagentStopReasons.Aborted, Diagnostic: "interrupted");
            }

            public void Interrupt() { try { _cts.Cancel(); } catch { } }
            public ValueTask DisposeAsync() { Interrupt(); _cts.Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class RecordingRootAgent(SessionModel session, HarnessContext ctx) : IAgent
    {
        public List<UserMessage> ReceivedMessages { get; } = [];
        public string Id => session.Id;
        public SessionModel Session => session;
        public HarnessContext Context => ctx;
        public AgentOptions Options => new();
        public AgentStatus Status => AgentStatus.Idle;
        public IAgentInbox Inbox => throw new NotSupportedException();
        public ModelSelection? CurrentModel() => null;
        public void SelectModel(ModelSelection selection) { }
        public void Send(UserMessage message, InboxTarget target, bool wakeup) => ReceivedMessages.Add(message);
        public void Followup(UserMessage message) => ReceivedMessages.Add(message);
        public void Steer(UserMessage message) => ReceivedMessages.Add(message);
        public void Inject(UserMessage message) => ReceivedMessages.Add(message);
        public void Cancel(AgentCancelCause cause, CancelOptions? options = null) { }
        public Task<T> RunMaintenanceAsync<T>(Func<CancellationToken, Task<T>> task) => task(CancellationToken.None);
        public Task WhenIdleAsync() => Task.CompletedTask;
    }
}
