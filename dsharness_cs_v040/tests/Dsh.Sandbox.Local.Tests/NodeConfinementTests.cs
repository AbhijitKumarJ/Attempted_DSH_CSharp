using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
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

namespace Dsh.Sandbox.Local.Tests;

public sealed partial class NodeConfinementTests
{
    [Fact]
    public async Task NodeRuntime_ConfinesWorkerArgv_AndReportsEnforcement()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/bin/bash"))
            return;

        var root = new HarnessContext();
        await using var fiber = root.Fiber;
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new SandboxPolicyPlugin(), new SandboxPolicyConfig(SandboxMode.WorkspaceWrite, Directory.GetCurrentDirectory())).AwaitAsync();

        var sandbox = new RecordingSandboxProvider();
        root.Provide(SandboxKeys.Sandbox, sandbox);
        await root.Plugin(new NodePtcRuntimePlugin()).AwaitAsync();
        await root.Plugin(new PtcToolExecutorPlugin()).AwaitAsync();

        var session = root.Get(SessionKeys.Sessions)
            .Create("s-node-sbx", new CreateSessionOptions(Directory.GetCurrentDirectory()));
        var agent = new ShellConfinementTests.TestAgent(root, session);
        root.Get(ToolsKeys.Tools).Register(ToolBuilder.DefineTool<EchoArgs, EchoOutput>(
            name: "echo",
            description: "Echo.",
            execute: (a, _) => ValueTask.FromResult(new EchoOutput(a.Value)),
            render: (_, o) => [new TextBlock(o.Echoed)],
            isConcurrencySafe: _ => true));

        var runArgs = JsonSerializer.Serialize(
            new RunCodeArgs("return await tools.echo({ value: 'ok' })", "Echo"),
            PtcExecutorJsonContext.Default.RunCodeArgs);

        var batch = await root.Get(ToolsKeys.Tools).ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c1", PtcConstants.RunCodeToolName, runArgs)],
            Agent: agent));

        Assert.False(batch.Results[0].IsError, batch.Results[0].Error?.Message);
        Assert.Single(sandbox.RawArgvCalls);
        Assert.Contains("--no-warnings", sandbox.RawArgvCalls[0]);
        Assert.Equal(SandboxMode.WorkspaceWrite, sandbox.Contexts[0].Policy.Mode);

        var sandboxOut = batch.Results[0].CanonicalOutput!.Value.GetProperty("sandbox");
        Assert.Equal("workspace-write", sandboxOut.GetProperty("mode").GetString());
        Assert.False(sandboxOut.GetProperty("denied").GetBoolean());
        Assert.Equal("full", sandboxOut.GetProperty("enforcement").GetString());
    }

    [Fact]
    public async Task NodeRuntime_ClassifiesRunnerFailureAndDenial()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/bin/bash") || !File.Exists("/usr/bin/node"))
            return;

        var cwd = Directory.GetCurrentDirectory();
        var policy = new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, cwd, []);

        var failureProvider = new RecordingSandboxProvider
        {
            Wrapped = new ConfinedArgv(
                ["/bin/bash", "-c", "echo 'runner: backend failed' >&2; exit 127"],
                SandboxEnforcement.Partial,
                ["permission denied"],
                [new RunnerFailureRule(["runner: "], [127])])
        };
        var ctx1 = new HarnessContext();
        ctx1.Provide(SandboxKeys.Sandbox, failureProvider);
        var runtimeWithSandbox1 = new NodePtcRuntime(new NodePtcRuntimeConfig(DefaultTimeoutMs: 30_000), ctx1);
        var spec1 = runtimeWithSandbox1.Resolve(new PtcRunRequest(
            "return 1;", [], cwd, SandboxPolicy: policy));
        var failedWithSandbox = await runtimeWithSandbox1.RunAsync(spec1);
        Assert.Equal(PtcRunFailureKind.Substrate, failedWithSandbox.Error?.Kind);
        Assert.Contains("backend failed", failedWithSandbox.Error!.Diagnostic ?? failedWithSandbox.Error.Message, StringComparison.Ordinal);

        var denialProvider = new RecordingSandboxProvider
        {
            Wrapped = new ConfinedArgv(
                ["/bin/bash", "-c", "echo 'write failed: Permission denied' >&2; exit 1"],
                SandboxEnforcement.Full,
                ["permission denied"],
                [])
        };
        var ctx2 = new HarnessContext();
        ctx2.Provide(SandboxKeys.Sandbox, denialProvider);
        var runtime2 = new NodePtcRuntime(new NodePtcRuntimeConfig(DefaultTimeoutMs: 30_000), ctx2);
        var spec2 = runtime2.Resolve(new PtcRunRequest("return 1;", [], cwd, SandboxPolicy: policy));
        var denied = await runtime2.RunAsync(spec2);
        Assert.True(denied.Sandbox?.Denied);
        Assert.Equal("full", denied.Sandbox?.Enforcement);
    }

    public sealed record EchoArgs(string Value);
    public sealed record EchoOutput(string Echoed);

    [JsonSourceGenerationOptions(
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.Strict)]
    [JsonSerializable(typeof(EchoArgs))]
    [JsonSerializable(typeof(EchoOutput))]
    public sealed partial class NodeTestJsonContext : JsonSerializerContext
    {
        [ModuleInitializer]
        internal static void Register() => LosslessJson.RegisterResolver(Default);
    }
}
