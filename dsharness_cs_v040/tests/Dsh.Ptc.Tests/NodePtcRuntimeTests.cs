using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.ToolExecutor.Ptc;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Ptc.Runtime;
using Dsh.Ptc.Runtime.Node;
using Dsh.Sandbox.Policy;
using Xunit;

namespace Dsh.Ptc.Tests;

public sealed class NodePtcRuntimeTests
{
    [Fact]
    public async Task NodeRuntime_ExecutesRunCodeWithNestedToolOverNdjson()
    {
        var root = new HarnessContext();
        await using var fiber = root.Fiber;
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new SandboxPolicyPlugin(), new SandboxPolicyConfig(SandboxMode.WorkspaceWrite)).AwaitAsync();

        var runtime = new NodePtcRuntime(new NodePtcRuntimeConfig(DefaultTimeoutMs: 30_000));
        root.Provide(PtcRuntimeKeys.PtcRuntime, runtime);
        await root.Plugin(new PtcToolExecutorPlugin()).AwaitAsync();

        var session = root.Get(SessionKeys.Sessions)
            .Create("sess-node", new CreateSessionOptions(Environment.CurrentDirectory));
        var agent = new PtcExecutorTests.TestAgentStub(root, session);

        root.Get(ToolsKeys.Tools).Register(ToolBuilder.DefineTool<EchoArgs, EchoOutput>(
            name: "echo",
            description: "Echo a value.",
            execute: (a, _) => ValueTask.FromResult(new EchoOutput(a.Value)),
            render: (_, o) => [new Dsh.Llm.Core.TextBlock(o.Echoed)],
            isConcurrencySafe: _ => true));

        var runArgs = JsonSerializer.Serialize(
            new RunCodeArgs("return await tools.echo({ value: 'node-ok' })", "Echo via Node"),
            PtcExecutorJsonContext.Default.RunCodeArgs);

        var batch = await root.Get(ToolsKeys.Tools).ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("node-run", PtcConstants.RunCodeToolName, runArgs)],
            Agent: agent));

        Assert.False(batch.Results[0].IsError, batch.Results[0].Error?.Message);
        Assert.Contains("node-ok", batch.Results[0].Content.OfType<Dsh.Llm.Core.TextBlock>().First().Text, StringComparison.Ordinal);

        var events = session.SnapshotEvents();
        Assert.Single(events, e => e.Type == PtcEventTypes.DispatchStart);
        Assert.Single(events, e => e.Type == PtcEventTypes.DispatchSettled);

        await runtime.DisposeAsync();
    }
}
