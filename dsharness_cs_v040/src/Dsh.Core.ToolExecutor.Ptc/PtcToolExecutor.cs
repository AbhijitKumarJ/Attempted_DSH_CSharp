using Cordis.Net;
using Dsh.Core.Scope;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Ptc.Runtime;

namespace Dsh.Core.ToolExecutor.Ptc;

public sealed class PtcToolExecutorPlugin : IPlugin
{
    public string Name => "@dsh/tool-executor-ptc";

    // Activates only while tools, systemPrompt and ptcRuntime are all available.
    public IReadOnlyList<string> Inject => ["tools", "systemPrompt", "ptcRuntime"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cfg = ParseConfig(config);
        cfg.Validate();

        var executor = new PtcToolExecutor(ctx, cfg);
        ctx.Get(ToolsKeys.Tools).RegisterExecutor(executor);
        return ValueTask.CompletedTask;
    }

    private static PtcExecutorConfig ParseConfig(object? config)
    {
        if (config is PtcExecutorConfig typed) return typed;
        if (config is not IReadOnlyDictionary<string, object?> map) return new PtcExecutorConfig();

        var maxPerMin = map.TryGetValue("maxSubCallsPerMinute", out var m) && m is not null
            ? Convert.ToInt32(m)
            : 1024;
        var maxParallel = map.TryGetValue("maxParallelSubCalls", out var p) && p is not null
            ? Convert.ToInt32(p)
            : 10;

        return new PtcExecutorConfig(maxPerMin, maxParallel);
    }
}

public sealed class PtcToolExecutor : IToolExecutor
{
    private const string PtcOnlyInstruction =
        "`run_code` is the only tool you can call directly — a tool call naming any other tool fails. " +
        "Reach every tool the SDK declares below from inside the program.";

    private readonly HarnessContext _ctx;
    private readonly PtcExecutorConfig _config;
    private readonly PtcCalls _calls;

    public string Name => "ptc";
    public PtcCalls Calls => _calls;

    public PtcToolExecutor(HarnessContext ctx, PtcExecutorConfig? config = null)
    {
        _ctx = ctx;
        _config = config ?? new PtcExecutorConfig();
        _config.Validate();
        _calls = new PtcCalls(ctx);
    }

    public IReadOnlyList<ToolSchema> GetWireSchemas(ResolvedToolSet resolved)
    {
        var runtime = RunCodeToolFactory.RequireRuntime(_ctx);
        var placeholder = RunCodeToolFactory.Create(
            _ctx,
            pipeline: null!, // Never invoked during schema emission.
            programTools: resolved,
            config: _config,
            calls: _calls);

        return
        [
            new ToolSchema(
                Name: PtcConstants.RunCodeToolName,
                Description: RunCodeToolFactory.BuildToolDescription(runtime),
                Parameters: placeholder.ParameterSchema,
                DeferLoading: false)
        ];
    }

    public IReadOnlyList<PromptSection> GetPromptSections(ResolvedToolSet resolved)
    {
        var runtime = RunCodeToolFactory.RequireRuntime(_ctx);
        var sdkTools = resolved.Tools
            .Where(t => !string.Equals(t.Name, PtcConstants.RunCodeToolName, StringComparison.Ordinal))
            .ToList();

        var sdkText = runtime.Language switch
        {
            "typescript" => TypeScriptSdkRenderer.RenderSdk(sdkTools, runtime.ProgramFormat),
            "python" => PythonSdkRenderer.RenderSdk(sdkTools, runtime.ProgramFormat),
            _ => throw new HarnessException(
                $"No SDK renderer registered for runtime language \"{runtime.Language}\".",
                PtcErrorCodes.CodeRunFailed)
        };

        return
        [
            new PromptSection(
                Id: "tools:ptc-only",
                Content: PtcOnlyInstruction,
                Priority: PtcConstants.PtcOnlySectionPriority,
                Interpolate: false),
            new PromptSection(
                Id: "tools:sdk",
                Content: sdkText,
                Priority: PtcConstants.ToolsSdkSectionPriority,
                Interpolate: false)
        ];
    }

    public async ValueTask<ToolBatchResult> ExecuteBatchAsync(
        ToolBatchInput input,
        ResolvedToolSet resolved,
        ToolPipeline pipeline)
    {
        if (input.Calls.Count == 0)
            return new ToolBatchResult([], [], false);

        // Filter out run_code from the program's reachable tool set to prevent recursive dispatch.
        var programTools = new ResolvedToolSet(
            resolved.Tools.Where(t => !string.Equals(t.Name, PtcConstants.RunCodeToolName, StringComparison.Ordinal)));

        var results = new List<ToolExecutionResult>(input.Calls.Count);
        var extraContexts = new List<UserMessage>();
        var turnConcluded = false;
        var carrier = ScopeRuntime.Target<object>(input.ScopeKey);

        // Root run_code calls are exclusive and execute serially in model order.
        foreach (var call in input.Calls)
        {
            if (!string.Equals(call.Name, PtcConstants.RunCodeToolName, StringComparison.Ordinal))
            {
                // Deny direct calls to program-only SDK tools BEFORE policy so announced == callable surface.
                var deniedMsg =
                    $"Unknown tool \"{call.Name}\": only `{PtcConstants.RunCodeToolName}` is callable directly — " +
                    $"call `{call.Name}` from inside a `{PtcConstants.RunCodeToolName}` program instead.";

                var denied = new ToolExecutionResult(
                    CallId: call.Id,
                    ToolName: call.Name,
                    Content: [new TextBlock($"Error ({ToolErrorCodes.NotFound}): {deniedMsg}")],
                    IsError: true,
                    Error: new ToolErrorInfo("ToolNotFoundError", ToolErrorCodes.NotFound, deniedMsg));

                _ctx.Root.Events.Emit(ToolsKeys.Result, denied, carrier);
                results.Add(denied);
                continue;
            }

            var runCodeTool = RunCodeToolFactory.Create(_ctx, pipeline, programTools, _config, _calls);
            var transportSet = new ResolvedToolSet([runCodeTool]);

            var res = await pipeline.ExecuteSingleAsync(
                call,
                transportSet,
                input.ScopeKey,
                input.Agent,
                input.CancellationToken).ConfigureAwait(false);

            results.Add(res);
            if (res.AdditionalContexts is { Count: > 0 })
                extraContexts.AddRange(res.AdditionalContexts);
            if (res.TurnConcluded)
                turnConcluded = true;
        }

        return new ToolBatchResult(results, extraContexts, turnConcluded);
    }
}
