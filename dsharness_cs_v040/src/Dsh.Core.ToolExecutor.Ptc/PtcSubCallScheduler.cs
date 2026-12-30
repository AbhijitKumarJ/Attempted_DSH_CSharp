using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Scope;
using Dsh.Core.Session;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Ptc.Runtime;

namespace Dsh.Core.ToolExecutor.Ptc;

internal sealed class PtcSubCallScheduler : IAsyncDisposable
{
    private sealed class QueuedCall(
        string subCallId,
        string toolName,
        JsonElement normalizedArgs,
        bool isParallelSafe,
        CancellationToken callToken)
    {
        public string SubCallId { get; } = subCallId;
        public string ToolName { get; } = toolName;
        public JsonElement NormalizedArgs { get; } = normalizedArgs;
        public bool IsParallelSafe { get; } = isParallelSafe;
        public CancellationToken CallToken { get; } = callToken;
        public TaskCompletionSource<JsonElement> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly HarnessContext _ctx;
    private readonly ToolPipeline _pipeline;
    private readonly ResolvedToolSet _programTools;
    private readonly ToolRunContext _outerRunCtx;
    private readonly int _maxParallel;
    private readonly int _callsPerMinute;
    private readonly int? _callLimit;
    private readonly Action<ToolCallLimitExceededException> _onLimitExceeded;
    private readonly CancellationToken _runToken;

    private readonly Lock _gate = new();
    private readonly Queue<QueuedCall> _queue = new();
    private readonly List<Task> _activeTasks = [];
    private readonly List<UserMessage> _deferredContexts = [];

    private int _nextCallNumber;
    private int _runningParallel;
    private bool _runningExclusive;
    private bool _limitExceeded;
    private bool _turnConcluded;

    public PtcSubCallScheduler(
        HarnessContext ctx,
        ToolPipeline pipeline,
        ResolvedToolSet programTools,
        ToolRunContext outerRunCtx,
        int maxParallelSubCalls,
        int maxSubCallsPerMinute,
        int? resolvedTimeoutMs,
        Action<ToolCallLimitExceededException> onLimitExceeded,
        CancellationToken runToken)
    {
        _ctx = ctx;
        _pipeline = pipeline;
        _programTools = programTools;
        _outerRunCtx = outerRunCtx;
        _maxParallel = maxParallelSubCalls;
        _callsPerMinute = maxSubCallsPerMinute;
        _callLimit = resolvedTimeoutMs is { } ms
            ? Math.Max(1, (int)Math.Floor(ms / 60_000.0 * maxSubCallsPerMinute))
            : null;
        _onLimitExceeded = onLimitExceeded;
        _runToken = runToken;
    }

    public bool TurnConcluded
    {
        get { lock (_gate) return _turnConcluded; }
    }

    public IReadOnlyList<UserMessage> DrainDeferredContexts()
    {
        lock (_gate) return [.. _deferredContexts];
    }

    /// <summary>Builds the runtime's <c>tools</c> binding namespace (excluding run_code).</summary>
    public PtcBindingNamespace BuildBindingNamespace()
    {
        var functions = new Dictionary<string, PtcBindingFunction>(StringComparer.Ordinal);
        foreach (var tool in _programTools.Tools)
        {
            if (string.Equals(tool.Name, PtcConstants.RunCodeToolName, StringComparison.Ordinal))
                continue;

            var toolName = tool.Name;
            functions[toolName] = (args, ct) => EnqueueSubCallAsync(toolName, args, ct);
        }

        return new PtcBindingNamespace(
            Name: "tools",
            ErrorClass: new PtcErrorClassSpec("ToolCallError", "toolName"),
            Functions: functions);
    }

    private ValueTask<JsonElement> EnqueueSubCallAsync(string toolName, JsonElement rawArgs, CancellationToken callToken)
    {
        int callNumber;
        lock (_gate)
        {
            callNumber = ++_nextCallNumber;
            if (_limitExceeded || (_callLimit is { } limit && callNumber > limit))
            {
                _limitExceeded = true;
                var err = new ToolCallLimitExceededException(_callLimit ?? 0, callNumber, _callsPerMinute);
                AbandonQueueLocked(err);
                _onLimitExceeded(err);
                return ValueTask.FromException<JsonElement>(err);
            }
        }

        if (_runToken.IsCancellationRequested || callToken.IsCancellationRequested)
            return ValueTask.FromException<JsonElement>(new OperationCanceledException("run_code was cancelled."));

        JsonElement normalizedArgs;
        try
        {
            normalizedArgs = rawArgs.ValueKind == JsonValueKind.Undefined
                ? JsonDocument.Parse("{}").RootElement.Clone()
                : LosslessJson.Snapshot(rawArgs, $"ptc:{toolName}:args");
        }
        catch (Exception ex)
        {
            return ValueTask.FromException<JsonElement>(
                new HarnessException($"Tool '{toolName}' arguments must be lossless JSON: {ex.Message}", ToolErrorCodes.InvalidArguments, ex));
        }

        var tool = _programTools.Get(toolName);
        var isSafe = _maxParallel > 1 && tool is not null && tool.IsConcurrencySafe(normalizedArgs);
        var subCallId = $"{_outerRunCtx.CallId}:ptc:{callNumber}";
        var item = new QueuedCall(subCallId, toolName, normalizedArgs, isSafe, callToken);

        lock (_gate)
        {
            if (_limitExceeded || _runToken.IsCancellationRequested)
                return ValueTask.FromException<JsonElement>(new OperationCanceledException("run_code was cancelled."));

            _queue.Enqueue(item);
            PumpLocked();
        }

        return new ValueTask<JsonElement>(item.Completion.Task);
    }

    private void PumpLocked()
    {
        while (_queue.Count > 0)
        {
            if (_limitExceeded || _runToken.IsCancellationRequested)
            {
                AbandonQueueLocked(new OperationCanceledException("run_code was cancelled."));
                return;
            }

            var next = _queue.Peek();
            if (next.IsParallelSafe)
            {
                if (_runningExclusive || _runningParallel >= _maxParallel)
                    return;

                _queue.Dequeue();
                _runningParallel++;
                StartCallLocked(next);
            }
            else
            {
                // Exclusive barrier: wait until all active calls finish, then run strictly alone.
                if (_runningExclusive || _runningParallel > 0)
                    return;

                _queue.Dequeue();
                _runningExclusive = true;
                StartCallLocked(next);
                return;
            }
        }
    }

    private void StartCallLocked(QueuedCall item)
    {
        var task = Task.Run(() => ExecuteStartedCallAsync(item));
        _activeTasks.Add(task);
    }

    private async Task ExecuteStartedCallAsync(QueuedCall item)
    {
        var agent = _outerRunCtx.Agent as IAgent;
        var session = agent?.Session;

        try
        {
            // Log-only start event recorded ONLY when the scheduler actually starts the call.
            session?.Append(
                PtcEventTypes.DispatchStart,
                new PtcDispatchStartEventData(_outerRunCtx.CallId, item.SubCallId, item.ToolName, item.NormalizedArgs));

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_runToken, item.CallToken);
            var callBlock = new ToolCallBlock(item.SubCallId, item.ToolName, item.NormalizedArgs.GetRawText());

            var result = await _pipeline.ExecuteSingleAsync(
                callBlock,
                _programTools,
                _outerRunCtx.ScopeKey,
                _outerRunCtx.Agent,
                linkedCts.Token).ConfigureAwait(false);

            var loggedContent = await RunDispatchLogWaterfallAsync(item, result).ConfigureAwait(false);

            session?.Append(
                PtcEventTypes.DispatchSettled,
                new PtcDispatchEventData(
                    ParentCallId: _outerRunCtx.CallId,
                    SubCallId: item.SubCallId,
                    Name: item.ToolName,
                    Arguments: item.NormalizedArgs,
                    IsError: result.IsError,
                    Content: loggedContent,
                    Meta: result.PresentationMeta,
                    Error: result.Error is null
                        ? null
                        : new PtcDispatchErrorData(result.Error.Name, result.Error.Code, result.Error.Message)));

            CollectPostCallContexts(item.ToolName, result);

            if (result.IsError)
            {
                var errMsg = result.Error?.Message
                    ?? string.Join("\n", result.Content.OfType<TextBlock>().Select(b => b.Text));
                if (string.IsNullOrWhiteSpace(errMsg))
                    errMsg = $"Tool '{item.ToolName}' failed.";

                item.Completion.TrySetException(new PtcSubToolCallException(item.ToolName, errMsg));
            }
            else
            {
                var value = result.CanonicalOutput ?? JsonDocument.Parse("null").RootElement.Clone();
                item.Completion.TrySetResult(value);
            }
        }
        catch (Exception ex)
        {
            item.Completion.TrySetException(ex);
        }
        finally
        {
            lock (_gate)
            {
                if (item.IsParallelSafe) _runningParallel--;
                else _runningExclusive = false;

                PumpLocked();
            }
        }
    }

    private async ValueTask<IReadOnlyList<ContentBlock>> RunDispatchLogWaterfallAsync(
        QueuedCall item,
        ToolExecutionResult result)
    {
        try
        {
            var carrier = ScopeRuntime.Target<object>(_outerRunCtx.ScopeKey);
            var logPayload = new PtcDispatchLogContext(
                ParentCallId: _outerRunCtx.CallId,
                SubCallId: item.SubCallId,
                ToolName: item.ToolName,
                Agent: _outerRunCtx.Agent,
                IsError: result.IsError,
                Content: result.Content);

            return await _ctx.Root.Events.WaterfallAsync(
                PtcKeys.DispatchLog,
                logPayload,
                () => ValueTask.FromResult(result.Content),
                carrier).ConfigureAwait(false);
        }
        catch
        {
            // Fault containment: a throwing log listener falls back to the original settled content.
            return result.Content;
        }
    }

    private void CollectPostCallContexts(string toolName, ToolExecutionResult result)
    {
        lock (_gate)
        {
            if (result.TurnConcluded)
                _turnConcluded = true;

            if (result.AdditionalContexts is { Count: > 0 })
                _deferredContexts.AddRange(result.AdditionalContexts);

            if (!result.IsError)
            {
                var images = result.Content.OfType<ImageBlock>().ToList();
                if (images.Count > 0)
                {
                    var blocks = new List<ContentBlock>(images.Count + 1)
                    {
                        new TextBlock($"Image returned by `{toolName}` inside `run_code`:")
                    };
                    blocks.AddRange(images);

                    _deferredContexts.Add(new UserMessage(
                        Id: $"msg_ptc_{Guid.NewGuid():N}",
                        Content: blocks,
                        Source: new UserMessageSource(PtcConstants.MessageSourceKind, toolName)));
                }
            }
        }
    }

    private void AbandonQueueLocked(Exception reason)
    {
        // Abandoned queued calls never emit tool/ptc-dispatch-start or tool/ptc-dispatch.
        while (_queue.Count > 0)
            _queue.Dequeue().Completion.TrySetException(reason);
    }

    /// <summary>Drains every started nested tool call before run_code returns.</summary>
    public async ValueTask DrainAsync()
    {
        Task[] snapshot;
        lock (_gate)
        {
            AbandonQueueLocked(new OperationCanceledException("run_code completed."));
            snapshot = [.. _activeTasks];
        }

        if (snapshot.Length > 0)
            await Task.WhenAll(snapshot).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => DrainAsync();
}

public sealed class PtcSubToolCallException(string toolName, string message) : Exception(message)
{
    public string ToolName { get; } = toolName;
}
