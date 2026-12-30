using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using Cordis.Net;
using Cordis.Net.Loader;
using Dsh.Cli;
using Dsh.Core.Agent;
using Dsh.Core.AgentLoop;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Sdk.App;
using Dsh.Sdk.Client;
using Dsh.Sdk.Protocol;
using Dsh.Sdk.Server;
using Xunit;

namespace Dsh.SdkMinimal.Tests;

public sealed class SdkAppStartupTests
{
    private sealed class StubCmdlineArgs(IReadOnlyList<string> args, Action<int>? onExit = null) : ICmdlineArgs
    {
        public IReadOnlyList<string> Args { get; } = args;
        public List<int> ExitCodes { get; } = [];

        public void RequestExit(int exitCode)
        {
            ExitCodes.Add(exitCode);
            onExit?.Invoke(exitCode);
        }
    }

    private sealed class DummyAdapter : ILlmAdapter
    {
        public async IAsyncEnumerable<StreamChunk> StreamAsync(
            GenerateOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield return new TextDeltaChunk(0, "ok");
            yield return new FinishChunk(new StopFinish());
        }
    }

    [Fact]
    public async Task NoArgs_ProvidesStartupInfo_AndDoesNotRequestExit()
    {
        var root = new HarnessContext();
        var cmdline = new StubCmdlineArgs([]);
        await root.Plugin("cmdline", [], ctx => ctx.Provide(SdkAppKeys.CmdlineArgs, cmdline)).AwaitAsync();

        var writer = new StringWriter();
        await root.Plugin(new SdkAppStartupPlugin(), new SdkAppStartupConfig(Output: writer)).AwaitAsync();

        var info = root.Get(SdkAppKeys.Startup);
        Assert.False(info.ExitedEarly);
        Assert.Null(info.Model);
        Assert.Null(info.MaxTokens);
        Assert.Null(info.ReasoningEffort);
        Assert.Empty(cmdline.ExitCodes);
        Assert.Equal(string.Empty, writer.ToString());

        await root.Fiber.DisposeAsync();
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public async Task HelpFlag_WritesUsageAndRequestsExitZero(string flag)
    {
        var root = new HarnessContext();
        var cmdline = new StubCmdlineArgs([flag]);
        await root.Plugin("cmdline", [], ctx => ctx.Provide(SdkAppKeys.CmdlineArgs, cmdline)).AwaitAsync();

        var writer = new StringWriter();
        await root.Plugin(new SdkAppStartupPlugin(), new SdkAppStartupConfig(Output: writer)).AwaitAsync();

        var info = root.Get(SdkAppKeys.Startup);
        Assert.True(info.ExitedEarly);
        Assert.Equal([0], cmdline.ExitCodes);
        Assert.Contains("Usage:", writer.ToString());
        Assert.Contains("--model", writer.ToString());

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task VersionFlag_WritesVersionAndRequestsExitZero()
    {
        var root = new HarnessContext();
        var cmdline = new StubCmdlineArgs(["--version"]);
        await root.Plugin("cmdline", [], ctx => ctx.Provide(SdkAppKeys.CmdlineArgs, cmdline)).AwaitAsync();

        var writer = new StringWriter();
        await root.Plugin(new SdkAppStartupPlugin(), new SdkAppStartupConfig(Output: writer)).AwaitAsync();

        var info = root.Get(SdkAppKeys.Startup);
        Assert.True(info.ExitedEarly);
        Assert.Equal([0], cmdline.ExitCodes);
        Assert.Equal("dsh 0.1.0", writer.ToString().Trim());

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task ValidOverrides_ParseFlags_AndApplyModelToAgentsWithoutExplicitSelection()
    {
        var root = new HarnessContext();
        var cmdline = new StubCmdlineArgs(["--model", "deepseek-reasoner", "--max-tokens", "4096", "--reasoning-effort", "high"]);
        await root.Plugin("cmdline", [], ctx => ctx.Provide(SdkAppKeys.CmdlineArgs, cmdline)).AwaitAsync();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();
        root.Get(LlmKeys.Llm).RegisterAdapter(["deepseek"], new DummyAdapter());

        var siblingCalled = false;
        root.On<IAgent, object?>(AgentKeys.Created, _ =>
        {
            siblingCalled = true;
            return ValueTask.FromResult<object?>(null);
        }, new EventOptions(Global: true));

        var writer = new StringWriter();
        await root.Plugin(new SdkAppStartupPlugin(), new SdkAppStartupConfig(Output: writer)).AwaitAsync();

        var info = root.Get(SdkAppKeys.Startup);
        Assert.False(info.ExitedEarly);
        Assert.Equal("deepseek-reasoner", info.Model);
        Assert.Equal(4096, info.MaxTokens);
        Assert.Equal("high", info.ReasoningEffort);
        Assert.Empty(cmdline.ExitCodes);

        var agents = root.Get(AgentKeys.Agents);

        // Agent without explicit Model gets CLI override applied and sibling AgentKeys.Created still fires.
        await using var defaultAgent = await agents.CreateAsync(new CreateAgentOptions(
            SessionId: "s-default",
            Cwd: Environment.CurrentDirectory,
            AgentOptions: new AgentOptions(Provider: "deepseek")));

        Assert.True(siblingCalled);
        var selected = defaultAgent.Agent.CurrentModel();
        Assert.NotNull(selected);
        Assert.Equal("deepseek", selected!.Provider);
        Assert.Equal("deepseek-reasoner", selected.Model);
        Assert.Equal("high", selected.ReasoningEffort);

        // Agent with explicit Model keeps its explicit selection.
        await using var explicitAgent = await agents.CreateAsync(new CreateAgentOptions(
            SessionId: "s-explicit",
            Cwd: Environment.CurrentDirectory,
            AgentOptions: new AgentOptions(Provider: "deepseek", Model: "deepseek-chat", ReasoningEffort: "low")));

        var kept = explicitAgent.Agent.CurrentModel();
        Assert.NotNull(kept);
        Assert.Equal("deepseek-chat", kept!.Model);
        Assert.Equal("low", kept.ReasoningEffort);

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task StandaloneReasoningEffort_WithoutModelFlag_AppliesToAgentsWithNullEffort()
    {
        var root = new HarnessContext();
        var cmdline = new StubCmdlineArgs(["--reasoning-effort", "high", "--max-tokens", "2048"]);
        await root.Plugin("cmdline", [], ctx => ctx.Provide(SdkAppKeys.CmdlineArgs, cmdline)).AwaitAsync();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();
        root.Get(LlmKeys.Llm).RegisterAdapter(["deepseek"], new DummyAdapter());

        await root.Plugin(new SdkAppStartupPlugin(), new SdkAppStartupConfig(Output: new StringWriter())).AwaitAsync();

        var agents = root.Get(AgentKeys.Agents);

        await using var agentWithNullEffort = await agents.CreateAsync(new CreateAgentOptions(
            SessionId: "s-null-effort",
            Cwd: Environment.CurrentDirectory,
            AgentOptions: new AgentOptions(Provider: "deepseek", Model: "deepseek-chat", ReasoningEffort: null)));

        var updated = agentWithNullEffort.Agent.CurrentModel();
        Assert.NotNull(updated);
        Assert.Equal("deepseek-chat", updated!.Model);
        Assert.Equal("high", updated.ReasoningEffort);

        await using var agentWithExplicitEffort = await agents.CreateAsync(new CreateAgentOptions(
            SessionId: "s-explicit-effort",
            Cwd: Environment.CurrentDirectory,
            AgentOptions: new AgentOptions(Provider: "deepseek", Model: "deepseek-chat", ReasoningEffort: "low")));

        Assert.Equal("low", agentWithExplicitEffort.Agent.CurrentModel()!.ReasoningEffort);

        Assert.True(root.TryGet(SdkServerSeamKeys.StartupDefaults, out var seamDefaults));
        Assert.Equal(2048, seamDefaults!.MaxTokens);
        Assert.Equal("high", seamDefaults.ReasoningEffort);

        await root.Fiber.DisposeAsync();
    }

    private sealed class CapturingDeepSeekAdapter : ILlmAdapter
    {
        public List<GenerateOptions> CapturedOptions { get; } = [];

        public async IAsyncEnumerable<StreamChunk> StreamAsync(
            GenerateOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            CapturedOptions.Add(options);
            await Task.CompletedTask;
            yield return new TextDeltaChunk(0, "ok");
            yield return new FinishChunk(new StopFinish());
        }
    }

    [Fact]
    public async Task HarnessSdkJsonRpcServer_FlowsStartupDefaultsIntoGenerateOptions_AndAllowsClientOverride()
    {
        var adapter = new CapturingDeepSeekAdapter();
        var root = new HarnessContext();
        var cmdline = new StubCmdlineArgs(["--model", "deepseek-reasoner", "--max-tokens", "2048", "--reasoning-effort", "high"]);
        await root.Plugin("cmdline", [], ctx => ctx.Provide(SdkAppKeys.CmdlineArgs, cmdline)).AwaitAsync();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();
        root.Get(LlmKeys.Llm).RegisterAdapter(["deepseek-official"], adapter);
        await root.Plugin(new SdkAppStartupPlugin(), new SdkAppStartupConfig(Output: new StringWriter())).AwaitAsync();

        var c2s = new Pipe();
        var s2c = new Pipe();
        var serverTransport = new JsonRpcLineTransport(c2s.Reader, s2c.Writer);
        var server = new HarnessSdkJsonRpcServer(root, serverTransport);
        serverTransport.OnRequest((m, p, ct) => server.HandleRequestAsync(m, p, ct));
        serverTransport.Start();

        await using var client = new HarnessClient(new HarnessClientOptions(
            CustomPipeReader: s2c.Reader,
            CustomPipeWriter: c2s.Writer));

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.InitializeAsync(new InitializeParams(Environment.CurrentDirectory, "deepseek-official", ""), cts.Token);

            var receipt = await client.PromptAsync(
                new SessionPromptParams("s-seam-1", [LosslessJson.SerializeToElement<ContentBlock>(new TextBlock("hi"))]),
                cts.Token);
            Assert.NotEmpty(receipt.MessageId);
            await client.WaitAsync("s-seam-1", cts.Token);

            var captured = Assert.Single(adapter.CapturedOptions);
            Assert.Equal("deepseek-official", captured.Provider);
            Assert.Equal("deepseek-reasoner", captured.Model);
            Assert.Equal(2048, captured.MaxTokens);
            Assert.Equal("high", captured.ReasoningEffort);
        }
        finally
        {
            await client.CloseAsync();
            await server.ShutdownAsync();
            await serverTransport.CloseAsync();
            await root.Fiber.DisposeAsync();
        }
    }

    public static TheoryData<string[]> InvalidFlagCases =>
    [
        ["--unknown"],
        ["--model"],
        ["--model", "   "],
        ["--max-tokens"],
        ["--max-tokens", "0"],
        ["--max-tokens", "-10"],
        ["--max-tokens", "not-an-int"],
        ["--reasoning-effort"],
        ["--reasoning-effort", "  "],
        ["unexpected-positional"]
    ];

    [Theory]
    [MemberData(nameof(InvalidFlagCases))]
    public async Task InvalidFlags_CauseLoaderStartupFailure(string[] args)
    {
        var root = new HarnessContext();
        var cmdline = new StubCmdlineArgs(args);
        await root.Plugin("cmdline", [], ctx => ctx.Provide(SdkAppKeys.CmdlineArgs, cmdline)).AwaitAsync();

        var catalog = new PluginCatalog();
        catalog.Register<SdkAppStartupPlugin>("@dsh/sdk-app");

        var composed = new ComposedTree(
            Rows: [new PluginRow { Id = "sdk-app", Name = "@dsh/sdk-app", SourceLayer = "test" }],
            Warnings: []);

        var evalCtx = new ExpressionEvalContext(
            DshHome: Path.GetTempPath(),
            WorkingDirectory: Environment.CurrentDirectory,
            Environment: new Dictionary<string, string>(),
            ResolveService: name => root.Get(new ServiceKey<object>(name)));

        var loader = new CordisLoader(root, catalog, evalCtx);
        loader.MountTree(composed);

        var ex = await Assert.ThrowsAsync<StartupException>(() => loader.AwaitAndAuditAsync());
        Assert.Single(ex.Report.Failed);
        Assert.IsType<ArgumentException>(ex.Report.Failed[0].Error);

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task SessionCheckpointPolicyPlugin_FlushesSessionOnPreStepWaterfall_AndDelegatesToNext()
    {
        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();
        await root.Plugin(new SessionCheckpointPolicyPlugin()).AwaitAsync();
        root.Get(LlmKeys.Llm).RegisterAdapter(["deepseek"], new DummyAdapter());

        var flushedSessions = new List<string>();
        root.On<Dsh.Core.Session.Session>(
            SessionKeys.Flush,
            session =>
            {
                lock (flushedSessions) { flushedSessions.Add(session.Id); }
            },
            new EventOptions(Global: true));

        var agents = root.Get(AgentKeys.Agents);
        await using var handle = await agents.CreateAsync(new CreateAgentOptions(
            SessionId: "s-checkpoint",
            Cwd: Environment.CurrentDirectory,
            AgentOptions: new AgentOptions(Provider: "deepseek", Model: "deepseek-chat")));

        handle.Agent.Followup(new UserMessage("m1", [new TextBlock("hello")], new UserMessageSource("user")));
        await handle.Agent.WhenIdleAsync();

        Assert.Contains("s-checkpoint", flushedSessions);

        await root.Fiber.DisposeAsync();
    }
}
