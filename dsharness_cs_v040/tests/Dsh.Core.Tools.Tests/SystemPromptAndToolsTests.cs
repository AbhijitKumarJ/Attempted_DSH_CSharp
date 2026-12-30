using System.Collections.Concurrent;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Scope;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Xunit;

namespace Dsh.Core.Tools.Tests;

public sealed class SystemPromptAndToolsTests
{
    private static async Task<HarnessContext> BootHarnessAsync(SystemPromptConfig? promptCfg = null)
    {
        var root = new HarnessContext();
        await root.Plugin(new SystemPromptPlugin(), promptCfg ?? new SystemPromptConfig()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        return root;
    }
    [Fact]
    public async Task SystemPrompt_DeterministicOrdering_VariableSubstitution_AndContextSeparation()
    {
        var root = new HarnessContext();
        var pluginFiber = root.Plugin(
            new SystemPromptPlugin(),
            new SystemPromptConfig(
                IncludeHarnessIdentity: true,
                IncludeRuntimeContext: true,
                PersonaPrefix: "  Prefix for {{agent_name}}  ",
                PersonaSuffix: "Suffix {{unknown_var}}"));
        await pluginFiber.AwaitAsync();

        var prompts = root.Get(SystemPromptKeys.SystemPrompt);

        prompts.RegisterSection(new PromptSection("tail", "Tail {{role}}", Priority: 20));
        prompts.RegisterSection(new PromptSection("second-p10", "Second equal {{role}}", Priority: 10));
        prompts.RegisterSection(new PromptSection("blank", "   ", Priority: 0));
        prompts.RegisterSection(new PromptSection("first-p10", "First equal {{role}}", Priority: 10));
        prompts.RegisterSection(new PromptSection("head", "Head {{role}}", Priority: -5));

        prompts.SetVariable("agent_name", "dsh");
        prompts.SetVariable("role", "engineer");
        prompts.SetVariable("cwd", "/workspace/repo");

        prompts.RegisterContextSection(new ContextSection("time", "Time: 12:00Z", Priority: 5));
        prompts.RegisterContextSection(new ContextSection("cwd", "Cwd: {{cwd}}", Priority: 1));

        var assembly1 = await prompts.AssembleAsync();
        var assembly2 = await prompts.AssembleAsync();

        Assert.Equal(SystemPromptService.DefaultHarnessIdentity, assembly1.HarnessIdentity);
        Assert.Equal(["head", "blank", "second-p10", "first-p10", "tail"], assembly1.Sections.Select(s => s.Id));
        Assert.Equal(["cwd", "time"], assembly1.ContextSections.Select(c => c.Id));

        var renderedPrompt1 = SystemPromptService.RenderPrompt(assembly1);
        var renderedPrompt2 = SystemPromptService.RenderPrompt(assembly2);

        Assert.Equal(renderedPrompt1, renderedPrompt2);
        Assert.Equal(
            string.Join("\n\n", [
                SystemPromptService.DefaultHarnessIdentity,
                "Prefix for dsh",
                "Head engineer",
                "Second equal engineer",
                "First equal engineer",
                "Tail engineer",
                "Suffix {{unknown_var}}"
            ]),
            renderedPrompt1);

        var renderedContext = SystemPromptService.RenderContextSections(assembly1);
        Assert.Equal("Cwd: /workspace/repo\n\nTime: 12:00Z", renderedContext);
    }

    [Fact]
    public async Task SystemPrompt_ScopedOverrides_ToolProviders_AndWaterfallInterception()
    {
        var root = new HarnessContext();
        await root.Plugin(
            new SystemPromptPlugin(),
            new SystemPromptConfig(
                IncludeHarnessIdentity: true,
                IncludeRuntimeContext: true,
                PersonaPrefix: "GlobalPrefix")).AwaitAsync();

        var globalPrompts = root.Get(SystemPromptKeys.SystemPrompt);
        globalPrompts.RegisterSection(new PromptSection("rules", "global-rules", Priority: 10));
        globalPrompts.RegisterSection(new PromptSection("after", "global-after", Priority: 10));
        globalPrompts.RegisterContextSection(new ContextSection("env", "global-env", Priority: 0));
        globalPrompts.SetVariable("v", "global");

        var childKey = new object();
        var grandChildKey = new object();
        var siblingKey = new object();

        await using var childScope = ScopeRuntime.CreateScope(root, childKey);
        await using var grandChildScope = ScopeRuntime.CreateScope(root, grandChildKey, parentKey: childKey);
        await using var siblingScope = ScopeRuntime.CreateScope(root, siblingKey);

        var readSchema = new ToolSchema(
            "read_file",
            "Read a file",
            JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone());

        await childScope.Context.Plugin("child-prompt-config", [SystemPromptKeys.SystemPrompt.Name], ctx =>
        {
            var childPrompts = ctx.Get(SystemPromptKeys.SystemPrompt);
            childPrompts.RegisterSection(new PromptSection("rules", "child-rules {{v}}", Priority: 10));
            childPrompts.SetVariable("v", "child");
            childPrompts.OverrideConfig(new SystemPromptConfig(
                IncludeHarnessIdentity: false,
                IncludeRuntimeContext: true,
                PersonaPrefix: "ChildPrefix",
                PersonaSuffix: "ChildSuffix"));
            childPrompts.RegisterToolProvider(_ => ValueTask.FromResult(new ToolProviderResult(
                Schemas: [readSchema],
                Sections: [new PromptSection("tool-notes", "Use read_file carefully.", Priority: 30)])));
        }).AwaitAsync();

        childScope.Context.On(SystemPromptKeys.Assemble, async (assembly, next) =>
        {
            var current = await next();
            return current with { PersonaSuffix = "InterceptedSuffix" };
        });

        siblingScope.Context.On(SystemPromptKeys.Assemble, (_, _) =>
            throw new InvalidOperationException("Unrelated sibling scope listener must not fire."));

        var grandChildAssembly = await globalPrompts.AssembleAsync(new AssembleRequest(ScopeKey: grandChildKey));

        Assert.Null(grandChildAssembly.HarnessIdentity);
        Assert.Equal("ChildPrefix", grandChildAssembly.PersonaPrefix);
        Assert.Equal("InterceptedSuffix", grandChildAssembly.PersonaSuffix);
        Assert.Equal(["rules", "after", "tool-notes"], grandChildAssembly.Sections.Select(s => s.Id));
        Assert.Single(grandChildAssembly.Tools);
        Assert.Equal("read_file", grandChildAssembly.Tools[0].Name);
        Assert.Single(grandChildAssembly.ContextSections);

        var rendered = SystemPromptService.RenderPrompt(grandChildAssembly);
        Assert.Equal(
            "ChildPrefix\n\nchild-rules child\n\nglobal-after\n\nUse read_file carefully.\n\nInterceptedSuffix",
            rendered);

        // Grandchild overrides IncludeRuntimeContext = false without touching child's sections.
        await grandChildScope.Context.Plugin("grandchild-prompt-config", [SystemPromptKeys.SystemPrompt.Name], ctx =>
        {
            var grandChildPrompts = ctx.Get(SystemPromptKeys.SystemPrompt);
            grandChildPrompts.OverrideConfig(new SystemPromptConfig(
                IncludeHarnessIdentity: false,
                IncludeRuntimeContext: false,
                PersonaPrefix: "GrandPrefix",
                PersonaSuffix: "GrandSuffix"));
        }).AwaitAsync();

        var suppressedContextAssembly = await globalPrompts.AssembleAsync(new AssembleRequest(ScopeKey: grandChildKey));
        Assert.Empty(suppressedContextAssembly.ContextSections);
        Assert.Equal(string.Empty, SystemPromptService.RenderContextSections(suppressedContextAssembly));

        // Global assembly remains unaffected by scoped registrations.
        var globalAssembly = await globalPrompts.AssembleAsync();
        Assert.Equal(SystemPromptService.DefaultHarnessIdentity, globalAssembly.HarnessIdentity);
        Assert.Equal(["rules", "after"], globalAssembly.Sections.Select(s => s.Id));
        Assert.Empty(globalAssembly.Tools);
        Assert.Equal(
            $"{SystemPromptService.DefaultHarnessIdentity}\n\nGlobalPrefix\n\nglobal-rules\n\nglobal-after",
            SystemPromptService.RenderPrompt(globalAssembly));
    }

    [Fact]
    public async Task SystemPrompt_DictionaryConfig_AndEffectDisposal()
    {
        var root = new HarnessContext();
        await root.Plugin(
            new SystemPromptPlugin(),
            new Dictionary<string, object?>
            {
                ["includeHarnessIdentity"] = false,
                ["includeRuntimeContext"] = false,
                ["personaPrefix"] = "MapPre",
                ["personaSuffix"] = "MapSuf"
            }).AwaitAsync();

        var prompts = root.Get(SystemPromptKeys.SystemPrompt);
        var sectionHandle = prompts.RegisterSection(new PromptSection("temp", "Temp {{x}}", Priority: 1));
        var varHandle = prompts.SetVariable("x", "val");
        var ctxHandle = prompts.RegisterContextSection(new ContextSection("ctx", "Ctx", Priority: 1));

        var before = await prompts.AssembleAsync();
        Assert.Null(before.HarnessIdentity);
        Assert.Empty(before.ContextSections); // includeRuntimeContext = false
        Assert.Equal("MapPre\n\nTemp val\n\nMapSuf", SystemPromptService.RenderPrompt(before));

        await sectionHandle.DisposeAsync();
        await varHandle.DisposeAsync();
        await ctxHandle.DisposeAsync();

        var after = await prompts.AssembleAsync();
        Assert.Empty(after.Sections);
        Assert.Equal("MapPre\n\nMapSuf", SystemPromptService.RenderPrompt(after));
    }

    [Fact]
    public async Task SystemPrompt_DeterministicOrdering_VariableSubstitution_AndToolSchemas()
    {
        var root = await BootHarnessAsync(new SystemPromptConfig(
            IncludeHarnessIdentity: true,
            PersonaPrefix: "Workspace: {{cwd}}",
            PersonaSuffix: "Stay concise."));

        var sp = root.Get(SystemPromptKeys.SystemPrompt);
        var tools = root.Get(ToolsKeys.Tools);

        sp.SetVariable("cwd", "/repo");
        sp.RegisterSection(new PromptSection("late", "Second section", Priority: 20));
        sp.RegisterSection(new PromptSection("early", "First section", Priority: 5));
        sp.RegisterContextSection(new ContextSection("env", "OS: Linux"));

        tools.Register(ToolBuilder.DefineTool<GreetArgs, GreetOutput>(
            name: "greet",
            description: "Greet a person.",
            execute: (args, _) => ValueTask.FromResult(new GreetOutput($"Hello, {args.Name}!", args.Name.Length)),
            render: (_, output) => [new TextBlock(output.Greeting)],
            isConcurrencySafe: _ => true));

        var assembly = await sp.AssembleAsync();
        var prompt = SystemPromptService.RenderPrompt(assembly);
        var runtimeCtx = SystemPromptService.RenderContextSections(assembly);

        var expected = string.Join("\n\n", [
            SystemPromptService.DefaultHarnessIdentity,
            "Workspace: /repo",
            "First section",
            "Second section",
            "Stay concise."
        ]);

        Assert.Equal(expected, prompt);
        Assert.Equal("OS: Linux", runtimeCtx);
        var schema = Assert.Single(assembly.Tools);
        Assert.Equal("greet", schema.Name);
        Assert.Equal("object", schema.Parameters.GetProperty("type").GetString());
        Assert.True(schema.Parameters.GetProperty("properties").TryGetProperty("name", out _));
    }

    [Fact]
    public async Task Tools_ConditionalWhen_ScopeRestriction_Guards_AndPipelineInterception()
    {
        var root = await BootHarnessAsync();
        var tools = root.Get(ToolsKeys.Tools);

        tools.Register(ToolBuilder.DefineTool<GreetArgs, string>(
            name: "greet",
            description: "Greet.",
            execute: (args, runCtx) =>
            {
                runCtx.AddContext(new UserMessage("ctx-1", [new TextBlock($"note:{args.Name}")], new UserMessageSource("tool")));
                runCtx.ConcludeTurn();
                return ValueTask.FromResult($"Hi {args.Name}");
            },
            render: (_, v) => [new TextBlock(v)]));

        tools.Register(ToolBuilder.DefineTool<GreetArgs, string>(
            name: "extra",
            description: "Extra tool.",
            execute: (args, _) => ValueTask.FromResult($"Extra {args.Name}"),
            render: (_, v) => [new TextBlock(v)]));

        tools.Register(ToolBuilder.DefineTool<GreetArgs, string>(
            name: "vision_only",
            description: "Needs vision model.",
            execute: (_, _) => ValueTask.FromResult("seen"),
            render: (_, v) => [new TextBlock(v)]),
            new ToolRegistrationOptions(When: ctx => ValueTask.FromResult(ctx.Model == "deepseek-vision")));

        // Conditional admission hides vision_only on text-only models.
        var textResolved = await tools.ResolveAsync(new ToolResolveContext(Model: "deepseek-chat"));
        Assert.Equal(["greet", "extra"], textResolved.Tools.Select(t => t.Name));
        var visionResolved = await tools.ResolveAsync(new ToolResolveContext(Model: "deepseek-vision"));
        Assert.Equal(["greet", "extra", "vision_only"], visionResolved.Tools.Select(t => t.Name));

        // Scoped Restrict(...) intersection across parent and child scopes.
        var parentKey = new object();
        var agentKey = new object();
        await using var parentScope = ScopeRuntime.CreateScope(root, parentKey);
        await using var agentScope = ScopeRuntime.CreateScope(root, agentKey, parentKey: parentKey);

        await parentScope.Context.Plugin("parent-tools-config", [ToolsKeys.Tools.Name], ctx =>
        {
            ctx.Get(ToolsKeys.Tools).Restrict(["greet", "extra"]);
        }).AwaitAsync();

        await agentScope.Context.Plugin("agent-tools-config", [ToolsKeys.Tools.Name], ctx =>
        {
            var scopedTools = ctx.Get(ToolsKeys.Tools);
            scopedTools.Restrict(["greet", "vision_only"]);
            scopedTools.Guard(req =>
                req.Arguments.TryGetProperty("name", out var n) && n.GetString() == "root"
                    ? ValueTask.FromResult<PreToolDecision.Deny?>(new PreToolDecision.Deny("Blocked by guard"))
                    : ValueTask.FromResult<PreToolDecision.Deny?>(null));
        }).AwaitAsync();

        var intersected = await tools.ResolveAsync(new ToolResolveContext(ScopeKey: agentKey, Model: "deepseek-vision"));
        var onlyGreet = Assert.Single(intersected.Tools);
        Assert.Equal("greet", onlyGreet.Name);

        // tools/pre-execute RewriteArguments transforms arguments before guards and execute run.

        agentScope.Context.On(ToolsKeys.PreExecute, async (req, next) =>
        {
            if (req.Arguments.TryGetProperty("name", out var n) && n.GetString() == "alias")
            {
                using var doc = JsonDocument.Parse("{\"name\":\"Cordis\"}");
                return new PreToolDecision.RewriteArguments(doc.RootElement.Clone());
            }
            return await next();
        });

        var observed = new List<ToolExecutionResult>();
        agentScope.Context.On(ToolsKeys.Result, r => observed.Add(r));

        var batch = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [
                new ToolCallBlock("c1", "greet", "{\"name\":\"alias\"}"),
                new ToolCallBlock("c2", "greet", "{\"name\":\"root\"}"),
                new ToolCallBlock("c3", "extra", "{\"name\":\"blocked_by_restrict\"}")
            ],
            ScopeKey: agentKey));

        Assert.Equal(3, batch.Results.Count);
        Assert.False(batch.Results[0].IsError);
        Assert.Equal("Hi Cordis", ((TextBlock)batch.Results[0].Content[0]).Text);
        Assert.Equal("\"Hi Cordis\"", batch.Results[0].CanonicalOutput!.Value.GetRawText());
        Assert.True(batch.TurnConcluded);
        var extraMsg = Assert.Single(batch.AdditionalContexts);
        Assert.Equal("note:Cordis", ((TextBlock)extraMsg.Content[0]).Text);

        Assert.True(batch.Results[1].IsError);
        Assert.Equal(ToolErrorCodes.Denied, batch.Results[1].Error!.Code);

        // extra was filtered out by Restrict(...) intersection in agentKey
        Assert.True(batch.Results[2].IsError);
        Assert.Equal(ToolErrorCodes.NotFound, batch.Results[2].Error!.Code);

        Assert.Equal(3, observed.Count);
    }

    [Fact]
    public async Task NativeToolExecutor_OverlapsParallelRuns_AndEnforcesExclusiveBarrier()
    {
        var root = await BootHarnessAsync();
        var tools = root.Get(ToolsKeys.Tools);

        var timeline = new ConcurrentQueue<string>();
        var activeParallel = 0;
        var maxObservedParallel = 0;

        tools.Register(ToolBuilder.DefineTool<SlowReadArgs, string>(
            name: "read",
            description: "Parallel-safe read.",
            isConcurrencySafe: _ => true,
            execute: async (args, _) =>
            {
                var current = Interlocked.Increment(ref activeParallel);
                int prev;
                while (current > (prev = Volatile.Read(ref maxObservedParallel)))
                    Interlocked.CompareExchange(ref maxObservedParallel, current, prev);

                timeline.Enqueue($"start:{args.Label}");
                await Task.Delay(args.DelayMs);
                timeline.Enqueue($"end:{args.Label}");
                Interlocked.Decrement(ref activeParallel);
                return args.Label;
            },
            render: (_, v) => [new TextBlock(v)]));

        tools.Register(ToolBuilder.DefineTool<SlowReadArgs, string>(
            name: "write",
            description: "Exclusive write barrier.",
            isConcurrencySafe: _ => false,
            execute: async (args, _) =>
            {
                Assert.Equal(0, Volatile.Read(ref activeParallel));
                timeline.Enqueue($"start:{args.Label}");
                await Task.Delay(args.DelayMs);
                timeline.Enqueue($"end:{args.Label}");
                return args.Label;
            },
            render: (_, v) => [new TextBlock(v)]));

        var batch = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [
                new ToolCallBlock("1", "read", "{\"label\":\"r1\",\"delayMs\":60}"),
                new ToolCallBlock("2", "read", "{\"label\":\"r2\",\"delayMs\":60}"),
                new ToolCallBlock("3", "write", "{\"label\":\"w1\",\"delayMs\":20}"),
                new ToolCallBlock("4", "read", "{\"label\":\"r3\",\"delayMs\":10}")
            ],
            MaxParallelToolCalls: 4));

        // 1. Order preserved regardless of completion order.
        Assert.Equal(["1", "2", "3", "4"], batch.Results.Select(r => r.CallId));

        // 2. r1 and r2 overlapped concurrently.
        Assert.True(maxObservedParallel >= 2);

        // 3. w1 started strictly after both r1 and r2 ended, and r3 started after w1 ended.
        var events = timeline.ToList();
        var wStart = events.IndexOf("start:w1");
        var wEnd = events.IndexOf("end:w1");
        Assert.True(events.IndexOf("end:r1") < wStart);
        Assert.True(events.IndexOf("end:r2") < wStart);
        Assert.True(wEnd < events.IndexOf("start:r3"));
    }

    [Fact]
    public async Task ToolPipeline_EnforcesTimeoutMs_PreservesCallerAbort_AndFailsClosedOnBadJson()
    {
        var root = await BootHarnessAsync();
        var tools = root.Get(ToolsKeys.Tools);

        var safeToolExecuted = 0;
        var activeConcurrent = 0;
        var maxConcurrent = 0;
        var timeline = new ConcurrentQueue<string>();

        tools.Register(ToolBuilder.DefineTool<DelayArgs, string>(
            name: "timed_tool",
            description: "Tool with short TimeoutMs.",
            timeoutMs: 30,
            execute: async (args, runCtx) =>
            {
                await Task.Delay(args.DelayMs, runCtx.CancellationToken);
                return "done";
            },
            render: (_, v) => [new TextBlock(v)]));

        tools.Register(ToolBuilder.DefineTool<DelayArgs, string>(
            name: "slow_abortable",
            description: "Tool with generous TimeoutMs for testing caller abort.",
            timeoutMs: 5000,
            execute: async (args, runCtx) =>
            {
                await Task.Delay(args.DelayMs, runCtx.CancellationToken);
                return "done";
            },
            render: (_, v) => [new TextBlock(v)]));

        tools.Register(ToolBuilder.DefineTool<SlowReadArgs, string>(
            name: "safe_tool",
            description: "Parallel-safe unless arguments are malformed.",
            isConcurrencySafe: _ => true,
            execute: async (args, _) =>
            {
                Interlocked.Increment(ref safeToolExecuted);
                var nowActive = Interlocked.Increment(ref activeConcurrent);
                int prevMax;
                do
                {
                    prevMax = Volatile.Read(ref maxConcurrent);
                    if (nowActive <= prevMax) break;
                } while (Interlocked.CompareExchange(ref maxConcurrent, nowActive, prevMax) != prevMax);
                timeline.Enqueue($"start:{args.Label}");
                await Task.Delay(args.DelayMs);
                timeline.Enqueue($"end:{args.Label}");
                Interlocked.Decrement(ref activeConcurrent);
                return args.Label;
            },
            render: (_, v) => [new TextBlock(v)]));

        // 1. TimeoutMs = 30 on a 200ms delay -> IsError with ExecutionFailed timeout message.
        var timeoutBatch = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("t1", "timed_tool", "{\"delayMs\":200}")]));

        var timeoutRes = Assert.Single(timeoutBatch.Results);
        Assert.True(timeoutRes.IsError);
        Assert.NotNull(timeoutRes.Error);
        Assert.Equal(ToolErrorCodes.ExecutionFailed, timeoutRes.Error.Code);
        Assert.Contains("timed out after 30ms", timeoutRes.Error.Message);

        // 2. Pre-cancelled caller token -> AbortedBeforeDispatch without executing.
        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            var preBatch = await tools.ExecuteAsync(new ToolBatchInput(
                Calls: [new ToolCallBlock("a0", "safe_tool", "{\"label\":\"never\",\"delayMs\":10}")],
                CancellationToken: preCancelled.Token));

            var preRes = Assert.Single(preBatch.Results);
            Assert.True(preRes.IsError);
            Assert.Equal(ToolErrorCodes.AbortedBeforeDispatch, preRes.Error!.Code);
            Assert.Equal(0, safeToolExecuted);
        }

        // 3. Mid-run caller cancel -> Aborted (not masked as timeout).
        using (var midRunCts = new CancellationTokenSource(25))
        {
            var abortBatch = await tools.ExecuteAsync(new ToolBatchInput(
                Calls: [new ToolCallBlock("a1", "slow_abortable", "{\"delayMs\":500}")],
                CancellationToken: midRunCts.Token));

            var abortRes = Assert.Single(abortBatch.Results);
            Assert.True(abortRes.IsError);
            Assert.Equal(ToolErrorCodes.Aborted, abortRes.Error!.Code);
        }

        // 4. Malformed JSON arguments -> InvalidArguments without running execute,
        // and fail-closed as an exclusive barrier (no overlap with adjacent parallel calls).
        var observedBadJsonEvents = new List<ToolExecutionResult>();
        root.On(ToolsKeys.Result, r =>
        {
            if (r.CallId == "bad")
                timeline.Enqueue("emit:bad");
            observedBadJsonEvents.Add(r);
        });

        var badJsonBatch = await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [
                new ToolCallBlock("ok1", "safe_tool", "{\"label\":\"s1\",\"delayMs\":40}"),
                new ToolCallBlock("bad", "safe_tool", "{not valid json"),
                new ToolCallBlock("ok2", "safe_tool", "{\"label\":\"s2\",\"delayMs\":10}")
            ],
            MaxParallelToolCalls: 4));

        Assert.Equal(3, badJsonBatch.Results.Count);
        Assert.False(badJsonBatch.Results[0].IsError);
        Assert.True(badJsonBatch.Results[1].IsError);
        Assert.Equal(ToolErrorCodes.InvalidArguments, badJsonBatch.Results[1].Error!.Code);
        Assert.False(badJsonBatch.Results[2].IsError);

        // Execute ran only for ok1 and ok2 (not bad), and never overlapped across the exclusive barrier.
        Assert.Equal(2, safeToolExecuted);
        Assert.Equal(0, Volatile.Read(ref activeConcurrent));
        Assert.Equal(1, Volatile.Read(ref maxConcurrent));
        Assert.Equal(["ok1", "bad", "ok2"], observedBadJsonEvents.Select(r => r.CallId));

        // Barrier check: s1 ended before bad emitted result, and s2 started after bad emitted result.
        var badTimeline = timeline.ToList();
        var badIdx = badTimeline.IndexOf("emit:bad");
        Assert.True(badIdx > 0);
        Assert.True(badTimeline.IndexOf("end:s1") < badIdx);
        Assert.True(badIdx < badTimeline.IndexOf("start:s2"));
    }
}
