using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.ToolExecutor.Ptc;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Ptc.Runtime;
using Dsh.Sandbox.Policy;
using Xunit;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Ptc.Tests;

internal sealed class FakePtcRuntime(
    string language = "typescript",
    string? sandboxModeCapability = null,
    int defaultTimeoutMs = 60_000) : IPtcRuntime
{
    private int _releases;

    public string Language { get; } = language;
    public string Isolation => "fake";
    public PtcProgramFormat ProgramFormat => PtcProgramFormat.FunctionBody;
    public PtcTimeoutCapabilities? Timeout => new(defaultTimeoutMs, 600_000);
    public string? SandboxModeCapability { get; } = sandboxModeCapability;
    public string? ExecutionInstructions => null;

    public PtcRunSpec? LastSpec { get; private set; }
    public int Releases => _releases;
    public bool ReleasedStateWasEscalated { get; private set; }
    public Func<PtcRunSpec, ValueTask<PtcRunResult>> Behavior { get; set; } =
        _ => ValueTask.FromResult(new PtcRunResult([]));

    public PtcRunSpec Resolve(PtcRunRequest request) => new(
        Program: request.Program,
        Bindings: request.Bindings,
        Cwd: request.Cwd ?? Directory.GetCurrentDirectory(),
        TimeoutMs: request.NoDeadline ? null : request.TimeoutMs ?? defaultTimeoutMs,
        StateOwner: request.StateOwner,
        SandboxPolicy: request.SandboxPolicy,
        CancellationToken: request.CancellationToken);

    public ValueTask<PtcRunResult> RunAsync(PtcRunSpec spec)
    {
        LastSpec = spec;
        return Behavior(spec);
    }

    public ValueTask ReleaseAsync(object stateOwner)
    {
        Interlocked.Increment(ref _releases);
        ReleasedStateWasEscalated = stateOwner is bool escalated && escalated;
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class PtcExecutorTests
{
    internal sealed class TestAgentStub(HarnessContext ctx, SessionModel session) : IAgent
    {
        private sealed class EmptyInbox : IAgentInbox
        {
            public IReadOnlyList<UserMessage> NextTurn => [];
            public IReadOnlyList<UserMessage> NextStep => [];
        }

        public string Id => session.Id;
        public SessionModel Session => session;
        public HarnessContext Context => ctx;
        public AgentOptions Options { get; } = new();
        public AgentStatus Status => AgentStatus.Running;
        public IAgentInbox Inbox { get; } = new EmptyInbox();

        public ModelSelection? CurrentModel() => null;
        public void SelectModel(ModelSelection selection) { }
        public void Send(UserMessage message, InboxTarget target, bool wakeup) { }
        public void Followup(UserMessage message) { }
        public void Steer(UserMessage message) { }
        public void Inject(UserMessage message) { }
        public void Cancel(AgentCancelCause cause, CancelOptions? options = null) { }
        public Task<T> RunMaintenanceAsync<T>(Func<CancellationToken, Task<T>> task) => task(CancellationToken.None);
        public Task WhenIdleAsync() => Task.CompletedTask;
    }

    private static async Task<(HarnessContext Ctx, FakePtcRuntime Runtime, SessionModel Session)> CreateFixtureAsync(
        string language = "typescript",
        PtcExecutorConfig? config = null,
        string? sandboxCap = null)
    {
        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new SandboxPolicyPlugin(), new SandboxPolicyConfig(SandboxMode.WorkspaceWrite)).AwaitAsync();

        var runtime = new FakePtcRuntime(language, sandboxCap);
        root.Provide(PtcRuntimeKeys.PtcRuntime, runtime);
        await root.Plugin(new PtcToolExecutorPlugin(), config ?? new PtcExecutorConfig()).AwaitAsync();

        var session = root.Get(SessionKeys.Sessions)
            .Create("sess-ptc-1", new CreateSessionOptions(Directory.GetCurrentDirectory()));
        return (root, runtime, session);
    }

    [Fact]
    public async Task AnnouncedSurfaceEqualsCallableSurface_DirectCallDeniedBeforePolicy()
    {
        var (ctx, _, _) = await CreateFixtureAsync();
        await using var fiber = ctx.Fiber;
        var preExecuteCalled = false;

        ctx.On<ToolExecutionRequest, PreToolDecision>(
            ToolsKeys.PreExecute,
            async (_, next) =>
            {
                preExecuteCalled = true;
                return await next().ConfigureAwait(false);
            },
            new EventOptions(Global: true));

        ctx.Get(ToolsKeys.Tools).Register(ToolBuilder.DefineTool<EchoArgs, EchoOutput>(
            name: "echo",
            description: "Echoes {{literal}} braces.",
            execute: (a, _) => ValueTask.FromResult(new EchoOutput(a.Value)),
            render: (_, o) => [new TextBlock(o.Echoed)],
            isConcurrencySafe: _ => true));

        var assembly = await ctx.Get(SystemPromptKeys.SystemPrompt).AssembleAsync();
        Assert.Equal([PtcConstants.RunCodeToolName], assembly.Tools.Select(t => t.Name));

        var renderedPrompt = SystemPromptService.RenderPrompt(assembly);
        Assert.Contains("`run_code` is the only tool you can call directly", renderedPrompt, StringComparison.Ordinal);
        Assert.Contains("Echoes {{literal}} braces.", renderedPrompt, StringComparison.Ordinal);
        Assert.Contains("interface ToolArgsMap", renderedPrompt, StringComparison.Ordinal);
        Assert.Contains("interface ToolOutputMap", renderedPrompt, StringComparison.Ordinal);

        var batch = await ctx.Get(ToolsKeys.Tools).ExecuteAsync(new ToolBatchInput(
            [new ToolCallBlock("call-direct", "echo", """{"value":"hi"}""")]));

        Assert.False(preExecuteCalled);
        Assert.True(batch.Results[0].IsError);
        Assert.Equal(ToolErrorCodes.NotFound, batch.Results[0].Error?.Code);
        Assert.Contains("only `run_code` is callable directly", batch.Results[0].Error?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NestedDispatch_BridgesPipeline_LogsEvents_RespectsLogWaterfall_AndDefersImages()
    {
        var (ctx, runtime, session) = await CreateFixtureAsync();
        await using var fiber = ctx.Fiber;
        var agent = new TestAgentStub(ctx, session);

        ctx.Get(ToolsKeys.Tools).Register(ToolBuilder.DefineTool<ImageToolArgs, ImageToolOutput>(
            name: "read_image",
            description: "Load an image.",
            execute: (a, _) => ValueTask.FromResult(new ImageToolOutput($"att-{a.Name}")),
            render: (_, o) => [new ImageBlock(o.AttachmentId, "image/png")],
            isConcurrencySafe: _ => true));

        // Spill-style listener replaces ONLY the durable log copy, not the canonical program value.
        ctx.On<PtcDispatchLogContext, IReadOnlyList<ContentBlock>>(
            PtcKeys.DispatchLog,
            (_, _) => ValueTask.FromResult<IReadOnlyList<ContentBlock>>([new TextBlock("[redacted-in-log]")]),
            new EventOptions(Global: true));

        JsonElement? valueSeenByProgram = null;
        runtime.Behavior = async spec =>
        {
            var toolsNs = Assert.Single(spec.Bindings, b => b.Name == "tools");
            Assert.False(toolsNs.Functions.ContainsKey(PtcConstants.RunCodeToolName));

            var argJson = JsonSerializer.SerializeToElement(new ImageToolArgs("chart"), PtcTestJsonContext.Default.ImageToolArgs);
            valueSeenByProgram = await toolsNs.Functions["read_image"](argJson, spec.CancellationToken).ConfigureAwait(false);
            return new PtcRunResult(["loaded"], Value: valueSeenByProgram);
        };

        var runArgs = JsonSerializer.Serialize(
            new RunCodeArgs("return await tools.read_image({ name: 'chart' })", "Load chart image"),
            PtcExecutorJsonContext.Default.RunCodeArgs);

        var batch = await ctx.Get(ToolsKeys.Tools).ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("call-root", PtcConstants.RunCodeToolName, runArgs)],
            Agent: agent));

        Assert.False(batch.Results[0].IsError);
        Assert.Equal("att-chart", valueSeenByProgram?.GetProperty("attachmentId").GetString());

        var events = session.SnapshotEvents();
        Assert.Single(events, e => e.Type == PtcEventTypes.DispatchStart);
        var settle = Assert.Single(events, e => e.Type == PtcEventTypes.DispatchSettled);
        var settledData = LosslessJson.Deserialize<PtcDispatchEventData>(settle.Data);
        Assert.Equal("call-root:ptc:1", settledData.SubCallId);
        Assert.Equal("[redacted-in-log]", Assert.IsType<TextBlock>(settledData.Content[0]).Text);

        var deferred = Assert.Single(batch.AdditionalContexts);
        Assert.Equal(PtcConstants.MessageSourceKind, deferred.Source.Kind);
        Assert.Contains(deferred.Content, b => b is ImageBlock img && img.AttachmentId == "att-chart");
    }

    [Fact]
    public async Task SubCallBudgetExhaustion_AbortsProgramAndReturnsCodeRunFailed()
    {
        var (ctx, runtime, _) = await CreateFixtureAsync(
            config: new PtcExecutorConfig(MaxSubCallsPerMinute: 2, MaxParallelSubCalls: 2));
        await using var fiber = ctx.Fiber;

        ctx.Get(ToolsKeys.Tools).Register(ToolBuilder.DefineTool<EchoArgs, EchoOutput>(
            name: "echo",
            description: "Echo.",
            execute: (a, _) => ValueTask.FromResult(new EchoOutput(a.Value)),
            render: (_, o) => [new TextBlock(o.Echoed)],
            isConcurrencySafe: _ => true));

        runtime.Behavior = async spec =>
        {
            var fn = spec.Bindings[0].Functions["echo"];
            var arg = JsonSerializer.SerializeToElement(new EchoArgs("x"), PtcTestJsonContext.Default.EchoArgs);
            await fn(arg, spec.CancellationToken).ConfigureAwait(false);
            await fn(arg, spec.CancellationToken).ConfigureAwait(false);
            try
            {
                await fn(arg, spec.CancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Even if user code catches the rejection, the host still fails the run.
            }
            return new PtcRunResult(["after-catch"]);
        };

        var runArgs = JsonSerializer.Serialize(
            new RunCodeArgs("loop", "Trigger budget limit"),
            PtcExecutorJsonContext.Default.RunCodeArgs);

        var batch = await ctx.Get(ToolsKeys.Tools).ExecuteAsync(new ToolBatchInput(
            [new ToolCallBlock("call-budget", PtcConstants.RunCodeToolName, runArgs)]));

        Assert.True(batch.Results[0].IsError);
        Assert.Equal(PtcErrorCodes.CodeRunFailed, batch.Results[0].Error?.Code);
        Assert.Contains("exceeded its limit of 2 tool calls", batch.Results[0].Error?.Message, StringComparison.Ordinal);
        Assert.Contains("infinite loop", batch.Results[0].Error?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SandboxModeChange_CancelsActiveRun_AndResetReleasesState()
    {
        var (ctx, runtime, session) = await CreateFixtureAsync();
        await using var fiber = ctx.Fiber;
        var calls = new PtcCalls(ctx);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runTask = calls.RunTrackedAsync(
            session.Id,
            SandboxMode.WorkspaceWrite,
            CancellationToken.None,
            async ct =>
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return "cancelled";
                }
                return "finished";
            });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.Append(SandboxEventTypes.ModeChanged, new SandboxModeEventData("danger-full-access"));

        var result = await runTask.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("cancelled", result);

        await calls.ResetSessionAsync(session.Id, true, runtime);
        Assert.Equal(1, runtime.Releases);
        Assert.True(runtime.ReleasedStateWasEscalated);
    }
}
