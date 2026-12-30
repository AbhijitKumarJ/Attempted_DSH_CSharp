using System.Text.Json;
using Cordis.Net;
using Dsh.Llm.Core;

namespace Dsh.Core.Tools;

public sealed class NativeToolExecutorPlugin(Func<int>? maxParallelProvider = null) : IPlugin
{
    public string Name => "@dsh/tool-executor-native";
    public IReadOnlyList<string> Inject => ["tools"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ctx.Get(ToolsKeys.Tools).RegisterExecutor(new NativeToolExecutor(maxParallelProvider));
        return ValueTask.CompletedTask;
    }
}

public sealed class NativeToolExecutor(Func<int>? defaultMaxParallelProvider = null) : IToolExecutor
{
    public string Name => "native";

    public async ValueTask<ToolBatchResult> ExecuteBatchAsync(
        ToolBatchInput input,
        ResolvedToolSet resolved,
        ToolPipeline pipeline)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(resolved);
        ArgumentNullException.ThrowIfNull(pipeline);

        var calls = input.Calls;
        if (calls.Count == 0)
            return new ToolBatchResult([], [], false);

        var limit = input.MaxParallelToolCalls ?? defaultMaxParallelProvider?.Invoke() ?? 10;
        if (limit < 1)
            throw new ArgumentOutOfRangeException(nameof(input), "MaxParallelToolCalls must be a positive integer.");

        var results = new ToolExecutionResult[calls.Count];
        var index = 0;

        while (index < calls.Count)
        {
            if (limit > 1 && IsCallConcurrencySafe(calls[index], resolved))
            {
                var start = index;
                while (index < calls.Count && IsCallConcurrencySafe(calls[index], resolved))
                    index++;

                await RunParallelGroupAsync(calls, start, index, limit, input, resolved, pipeline, results).ConfigureAwait(false);
            }
            else
            {
                // Exclusive barrier: run strictly one call at a time.
                results[index] = await pipeline.ExecuteSingleAsync(
                    calls[index], resolved, input.ScopeKey, input.Agent, input.CancellationToken).ConfigureAwait(false);
                index++;
            }
        }

        var extraContexts = new List<UserMessage>();
        var turnConcluded = false;
        foreach (var r in results)
        {
            if (r.AdditionalContexts is { Count: > 0 })
                extraContexts.AddRange(r.AdditionalContexts);
            if (r.TurnConcluded)
                turnConcluded = true;
        }

        return new ToolBatchResult(results, extraContexts, turnConcluded);
    }

    private static async Task RunParallelGroupAsync(
        IReadOnlyList<ToolCallBlock> calls,
        int start,
        int endExclusive,
        int maxParallel,
        ToolBatchInput input,
        ResolvedToolSet resolved,
        ToolPipeline pipeline,
        ToolExecutionResult[] results)
    {
        using var semaphore = new SemaphoreSlim(maxParallel, maxParallel);
        var tasks = new Task[endExclusive - start];

        for (var i = start; i < endExclusive; i++)
        {
            var slot = i;
            tasks[slot - start] = Task.Run(async () =>
            {
                await semaphore.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    results[slot] = await pipeline.ExecuteSingleAsync(
                        calls[slot], resolved, input.ScopeKey, input.Agent, input.CancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    semaphore.Release();
                }
            });
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static bool IsCallConcurrencySafe(ToolCallBlock call, ResolvedToolSet resolved)
    {
        var tool = resolved.Get(call.Name);
        if (tool is null) return false; // Fail-closed

        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            return tool.IsConcurrencySafe(doc.RootElement);
        }
        catch
        {
            return false; // Fail-closed on malformed JSON
        }
    }
}
