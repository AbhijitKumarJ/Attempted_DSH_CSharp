using Cordis.Net;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Xunit;

namespace Dsh.BaseTools.Tests;

public sealed class ApprovalSeamTests
{
    private sealed class FakeApprovalService(Func<ApprovalRequest, ApprovalOutcome> handler) : IApprovalService
    {
        public List<ApprovalRequest> Requests { get; } = [];

        public ValueTask<ApprovalOutcome> RequestAsync(ApprovalRequest request)
        {
            Requests.Add(request);
            return ValueTask.FromResult(handler(request));
        }
    }

    private static async Task<(HarnessContext Root, ToolsService Tools, List<string> Executed, List<string> GuardCalls)> BootAsync(
        IApprovalService? approvalService = null,
        PreToolDecision.Deny? guardVerdict = null)
    {
        var root = new HarnessContext();
        await root.Plugin(new SystemPromptPlugin(), new SystemPromptConfig()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();

        if (approvalService is not null)
            root.Provide(ApprovalKeys.Approval, approvalService);

        var executed = new List<string>();
        var guardCalls = new List<string>();

        var tools = root.Get(ToolsKeys.Tools);
        tools.Register(ToolBuilder.DefineTool<EchoToolArgs, EchoToolOutput>(
            name: "echo_test",
            description: "Echo input value.",
            execute: (args, _) =>
            {
                executed.Add(args.Value);
                return ValueTask.FromResult(new EchoToolOutput(args.Value));
            },
            render: (_, output) => [new TextBlock(output.Echoed)]));

        tools.Guard(req =>
        {
            guardCalls.Add(req.CallId);
            return ValueTask.FromResult(guardVerdict);
        });

        return (root, tools, executed, guardCalls);
    }

    [Fact]
    public async Task Ask_WithoutApprovalService_FailsClosedWithApprovalUnavailable_AndSkipsGuardsAndExecution()
    {
        var (root, tools, executed, guardCalls) = await BootAsync(approvalService: null);
        root.On(ToolsKeys.PreExecute, (_, _) =>
            ValueTask.FromResult<PreToolDecision>(new PreToolDecision.Ask("Needs explicit approval", "Display reason")));

        var fakeAgent = new object();
        var batch = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("call-1", "echo_test", """{"value":"hello"}""")],
            Agent: fakeAgent));

        var result = Assert.Single(batch.Results);
        Assert.True(result.IsError);
        Assert.Equal(ToolErrorCodes.ApprovalUnavailable, result.Error?.Code);
        Assert.Equal("Needs explicit approval", result.Error?.Message);
        Assert.Empty(guardCalls);
        Assert.Empty(executed);
    }

    [Fact]
    public async Task Ask_WithNullAgent_FailsClosedWithApprovalUnavailable_WithoutCallingApprovalService()
    {
        var fakeApproval = new FakeApprovalService(_ => ApprovalOutcome.AllowedOnce);
        var (root, tools, executed, guardCalls) = await BootAsync(approvalService: fakeApproval);
        root.On(ToolsKeys.PreExecute, (_, _) =>
            ValueTask.FromResult<PreToolDecision>(new PreToolDecision.Ask()));

        var batch = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("call-2", "echo_test", """{"value":"hello"}""")],
            Agent: null));

        var result = Assert.Single(batch.Results);
        Assert.True(result.IsError);
        Assert.Equal(ToolErrorCodes.ApprovalUnavailable, result.Error?.Code);
        Assert.Contains("requires approval", result.Error?.Message);
        Assert.Empty(fakeApproval.Requests);
        Assert.Empty(guardCalls);
        Assert.Empty(executed);
    }

    [Theory]
    [InlineData(ApprovalOutcome.Rejected, ToolErrorCodes.ApprovalRejected)]
    [InlineData(ApprovalOutcome.Cancelled, ToolErrorCodes.ApprovalCancelled)]
    [InlineData(ApprovalOutcome.Unavailable, ToolErrorCodes.ApprovalUnavailable)]
    public async Task Ask_NonAllowedOutcome_MapsErrorCode_AndSkipsGuardsAndExecution(
        ApprovalOutcome outcome,
        string expectedErrorCode)
    {
        var fakeApproval = new FakeApprovalService(_ => outcome);
        var (root, tools, executed, guardCalls) = await BootAsync(approvalService: fakeApproval);
        root.On(ToolsKeys.PreExecute, (_, _) =>
            ValueTask.FromResult<PreToolDecision>(new PreToolDecision.Ask("Confirm write", "Write to disk")));

        var fakeAgent = new object();
        var batch = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("call-3", "echo_test", """{"value":"hello"}""")],
            Agent: fakeAgent));

        var result = Assert.Single(batch.Results);
        Assert.True(result.IsError);
        Assert.Equal(expectedErrorCode, result.Error?.Code);
        var req = Assert.Single(fakeApproval.Requests);
        Assert.Same(fakeAgent, req.Agent);
        Assert.Equal("echo_test", req.ToolName);
        Assert.Equal("call-3", req.CallId);
        Assert.Equal("Confirm write", req.Reason);
        Assert.Equal("Write to disk", req.DisplayReason);
        Assert.Empty(guardCalls);
        Assert.Empty(executed);
    }

    [Fact]
    public async Task Ask_AllowedOnce_ProceedsThroughMonotonicGuards_AndExecutesTool()
    {
        var fakeApproval = new FakeApprovalService(_ => ApprovalOutcome.AllowedOnce);
        var (root, tools, executed, guardCalls) = await BootAsync(approvalService: fakeApproval);
        root.On(ToolsKeys.PreExecute, (_, _) =>
            ValueTask.FromResult<PreToolDecision>(new PreToolDecision.Ask("Proceed?")));

        var fakeAgent = new object();
        var batch = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("call-4", "echo_test", """{"value":"ok"}""")],
            Agent: fakeAgent));

        var result = Assert.Single(batch.Results);
        Assert.False(result.IsError);
        Assert.Single(fakeApproval.Requests);
        Assert.Equal(["call-4"], guardCalls);
        Assert.Equal(["ok"], executed);
    }

    [Fact]
    public async Task Ask_AllowedOnce_StillBlockedIfMonotonicGuardDenies()
    {
        var fakeApproval = new FakeApprovalService(_ => ApprovalOutcome.AllowedOnce);
        var (root, tools, executed, guardCalls) = await BootAsync(
            approvalService: fakeApproval,
            guardVerdict: new PreToolDecision.Deny("Monotonic guard veto"));
        root.On(ToolsKeys.PreExecute, (_, _) =>
            ValueTask.FromResult<PreToolDecision>(new PreToolDecision.Ask("Proceed?")));

        var fakeAgent = new object();
        var batch = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("call-5", "echo_test", """{"value":"blocked"}""")],
            Agent: fakeAgent));

        var result = Assert.Single(batch.Results);
        Assert.True(result.IsError);
        Assert.Equal(ToolErrorCodes.Denied, result.Error?.Code);
        Assert.Equal("Monotonic guard veto", result.Error?.Message);
        Assert.Single(fakeApproval.Requests);
        Assert.Equal(["call-5"], guardCalls);
        Assert.Empty(executed);
    }
}
