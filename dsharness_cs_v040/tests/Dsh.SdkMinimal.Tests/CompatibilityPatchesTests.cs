using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Cordis.Net;
using Cordis.Net.Loader;
using Dsh.Core.Agent;
using Dsh.Core.AgentLoop;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Llm.DeepSeek;
using Dsh.Sdk.Protocol;
using Dsh.Sdk.Server;
using Dsh.Session.Persistence;
using Dsh.Session.Persistence.Jsonl;
using Xunit;

namespace Dsh.SdkMinimal.Tests;

public sealed class CompatibilityPatchesTests : IDisposable
{
    private readonly string _tempDir;

    public CompatibilityPatchesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dsh-m5-t1-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class DummyService(string label)
    {
        public string Label { get; } = label;
    }

    private sealed class MockLlmAdapter : ILlmAdapter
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
    public async Task HarnessContext_TryGetOutOverload_HandlesPresentAbsentAndIsolated()
    {
        var key = new ServiceKey<DummyService>("dummy");
        var root = new HarnessContext();

        Assert.False(root.TryGet(key, out var missing));
        Assert.Null(missing);

        await root.Plugin("provider", [], ctx => ctx.Provide(key, new DummyService("root"))).AwaitAsync();

        Assert.True(root.TryGet(key, out var present));
        Assert.Equal("root", present.Label);

        var isolated = root.Isolate("dummy");
        Assert.False(isolated.TryGet(key, out var isolatedMissing));
        Assert.Null(isolatedMissing);

        await isolated.Plugin("isolated-provider", [], ctx => ctx.Provide(key, new DummyService("isolated"))).AwaitAsync();
        Assert.True(isolated.TryGet(key, out var isolatedPresent));
        Assert.Equal("isolated", isolatedPresent.Label);
        Assert.True(root.TryGet(key, out var rootStillPresent));
        Assert.Equal("root", rootStillPresent.Label);

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public void ExpressionEvaluator_DshHomePath_SupportsSingleDoubleNestedAndCompound()
    {
        var evalCtx = new ExpressionEvalContext(
            DshHome: Path.Combine(_tempDir, ".dsh"),
            WorkingDirectory: _tempDir,
            Environment: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["SUBDIR"] = "custom-sessions"
            },
            ResolveService: _ => null);

        Assert.Equal(
            Path.Combine(evalCtx.DshHome, "sessions"),
            ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!expr", "dshHomePath('sessions')"), evalCtx));

        Assert.Equal(
            Path.Combine(evalCtx.DshHome, "attachments", "v1"),
            ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!!js", "dshHomePath(\"attachments/v1\")"), evalCtx));

        Assert.Equal(
            evalCtx.DshHome,
            ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!expr", "dshHomePath('')"), evalCtx));

        Assert.Equal(
            Path.Combine(evalCtx.DshHome, "custom-sessions"),
            ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!!js", "dshHomePath(process.env.SUBDIR ?? 'sessions')"), evalCtx));

        Assert.Equal(
            Path.Combine(evalCtx.DshHome, "fallback"),
            ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!!js", "process.env.MISSING_OVERRIDE ?? dshHomePath('fallback')"), evalCtx));
    }

    [Fact]
    public async Task SystemPromptService_RetainsRequiredContextSections_EvenWhenRuntimeContextDisabled()
    {
        var root = new HarnessContext();
        await root.Plugin(new SystemPromptPlugin(), new SystemPromptConfig(IncludeRuntimeContext: false)).AwaitAsync();
        var prompts = root.Get(SystemPromptKeys.SystemPrompt);

        // No required sections -> remains empty when IncludeRuntimeContext == false
        prompts.RegisterContextSection(new ContextSection("optional-1", "Optional 1", Priority: 1));
        var emptyAssembly = await prompts.AssembleAsync();
        Assert.Empty(emptyAssembly.ContextSections);

        // Add Required: true sections out of priority order -> retained & ordered by Priority then Order
        prompts.RegisterContextSection(new ContextSection("req-late", "Required Late", Priority: 10, Required: true));
        prompts.RegisterContextSection(new ContextSection("req-early", "Required Early", Priority: 1, Required: true));
        prompts.RegisterContextSection(new ContextSection("req-tie-1", "Tie 1", Priority: 5, Required: true));
        prompts.RegisterContextSection(new ContextSection("req-tie-2", "Tie 2", Priority: 5, Required: true));

        var assembly = await prompts.AssembleAsync();
        Assert.Equal(
            ["req-early", "req-tie-1", "req-tie-2", "req-late"],
            assembly.ContextSections.Select(s => s.Id));

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task DeepSeekApiKeyPlugin_BindsYamlMap_AndDeduplicatesDefaultRoute()
    {
        // 1. Default providerName == "deepseek" -> deduplicated ["deepseek"], no DuplicateAdapter
        var root1 = new HarnessContext();
        await root1.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root1.Plugin(new DeepSeekApiKeyPlugin(), new Dictionary<string, object?>
        {
            ["providerName"] = "deepseek",
            ["baseUrl"] = "https://example.invalid/anthropic",
            ["apiKey"] = "sk-test-1",
            ["contextWindow"] = 256000d,
            ["defaultMaxTokens"] = "4096",
            ["streamIdleTimeoutMs"] = 60000
        }).AwaitAsync();

        var llm1 = root1.Get(LlmKeys.Llm);
        var prepared1 = await llm1.PrepareCallAsync(new CallConfig("deepseek", "deepseek-chat"));
        Assert.Equal(256000, prepared1.ModelInfo.ContextWindow);
        Assert.Equal(4096, prepared1.ModelInfo.DefaultMaxTokens);
        await root1.Fiber.DisposeAsync();

        // 2. Custom providerName -> registers both custom name and "deepseek" alias
        var root2 = new HarnessContext();
        await root2.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root2.Plugin(new DeepSeekApiKeyPlugin(), new Dictionary<string, object?>
        {
            ["providerName"] = "deepseek-custom",
            ["apiKey"] = "sk-test-2"
        }).AwaitAsync();

        var llm2 = root2.Get(LlmKeys.Llm);
        var preparedCustom = await llm2.PrepareCallAsync(new CallConfig("deepseek-custom", "deepseek-chat"));
        var preparedAlias = await llm2.PrepareCallAsync(new CallConfig("deepseek", "deepseek-chat"));
        Assert.Equal("deepseek-chat", preparedCustom.ModelInfo.Model);
        Assert.Equal("deepseek-chat", preparedAlias.ModelInfo.Model);
        await root2.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task JsonlSessionPersistencePlugin_BindsYamlMapAndNullDefault()
    {
        var sessionsDir = Path.Combine(_tempDir, "yaml-sessions");
        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new JsonlSessionPersistencePlugin(), new Dictionary<string, object?>
        {
            ["directory"] = sessionsDir,
            ["compression"] = false,
            ["compressionLevel"] = 1,
            ["batchWindowMs"] = 10d,
            ["channelCapacity"] = "512"
        }).AwaitAsync();

        var store = root.Get(SessionKeys.Sessions);
        var persistence = root.Get(PersistenceKeys.SessionPersistence);
        var session = store.Create("sess-yaml-1", new CreateSessionOptions(Cwd: _tempDir));
        var writeHandle = await persistence.CreateAsync(session.Header);
        persistence.AttachLiveWriter(writeHandle);
        session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        await store.FlushAsync(session);

        var stat = await persistence.StatAsync("sess-yaml-1");
        Assert.NotNull(stat);
        Assert.NotNull(stat!.Location);
        Assert.Equal("jsonl", stat.Location!.Kind);
        Assert.True(File.Exists(stat.Location.Path));

        await root.Fiber.DisposeAsync();

        // Also verify null config defaults to $HOME/.dsh/sessions
        var fakeHome = Path.Combine(_tempDir, "fake-home");
        var prevHome = Environment.GetEnvironmentVariable("HOME");
        Environment.SetEnvironmentVariable("HOME", fakeHome);
        try
        {
            var rootNull = new HarnessContext();
            await rootNull.Plugin(new SessionStorePlugin()).AwaitAsync();
            await rootNull.Plugin(new JsonlSessionPersistencePlugin(), null).AwaitAsync();
            Assert.True(Directory.Exists(Path.Combine(fakeHome, ".dsh", "sessions")));
            await rootNull.Fiber.DisposeAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", prevHome);
        }
    }

    [Fact]
    public async Task SdkJsonRpcServerPlugin_BindsYamlMap_AndHandlesLifecycleCleanly()
    {
        var c2s = new Pipe();
        var s2c = new Pipe();
        var exitCodes = new List<int>();
        var exitCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();
        root.Get(LlmKeys.Llm).RegisterAdapter(["mock"], new MockLlmAdapter());

        await root.Plugin(new SdkJsonRpcServerPlugin(), new Dictionary<string, object?>
        {
            ["maxTokensAsSuccess"] = false,
            ["pipeReader"] = c2s.Reader,
            ["pipeWriter"] = s2c.Writer,
            ["exit"] = (Action<int>)(code =>
            {
                lock (exitCodes) { exitCodes.Add(code); }
                exitCalled.TrySetResult();
            })
        }).AwaitAsync();

        var client = new JsonRpcLineTransport(s2c.Reader, c2s.Writer);
        try
        {
            var finished = new List<SubagentFinishedNotification>();
            var oneFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.OnNotification((method, parameters) =>
            {
                if (method == SdkMethods.SubagentFinished && parameters is not null)
                {
                    lock (finished)
                    {
                        finished.Add(LosslessJson.Deserialize<SubagentFinishedNotification>(parameters.Value));
                        oneFinished.TrySetResult();
                    }
                }
            });
            client.Start();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.RequestAsync(SdkMethods.Initialize, new InitializeParams(_tempDir, "mock", "mock-v1"), cts.Token);

            root.Events.Emit(SdkServerSeamKeys.SubagentEnd, new SubagentRunEndInfo(Provider: "mock", Id: "child-max", ParentSessionId: "root-1", Local: true, StopReason: "max-tokens", LastAssistantMessage: [new TextBlock("partial")]));
            await oneFinished.Task.WaitAsync(cts.Token);

            lock (finished)
            {
                Assert.Single(finished);
                Assert.Equal("error", finished[0].Status);
            }

            await client.RequestAsync(SdkMethods.Shutdown, EmptyJsonObject.Instance, cts.Token);
            await exitCalled.Task.WaitAsync(cts.Token);
            Assert.Equal([0], exitCodes);
        }
        finally
        {
            await client.CloseAsync();
        }
    }
}
