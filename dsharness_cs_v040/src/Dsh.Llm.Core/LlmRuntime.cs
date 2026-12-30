using System.Runtime.CompilerServices;
using Cordis.Net;

namespace Dsh.Llm.Core;

public static class LlmKeys
{
    public static readonly ServiceKey<LlmRuntime> Llm = new("llm");
    public static readonly EventKey<GenerateOptions, IAsyncEnumerable<StreamChunk>> Stream = new("llm/stream");
    public static readonly EventKey<string> AdaptersUpdated = new("llm/adapters-updated");
}

public interface ILlmAdapter
{
    ValueTask<ResolvedModelInfo> ResolveModelAsync(string provider, string model, CancellationToken ct = default) =>
        ValueTask.FromResult(new ResolvedModelInfo(model));

    RetryPolicy GetRetryPolicy(string provider) => new();

    IAsyncEnumerable<StreamChunk> StreamAsync(GenerateOptions options, CancellationToken ct = default);
}

public sealed class PreparedLlmCall
{
    private readonly Func<GenerateOptions, IAsyncEnumerable<StreamChunk>> _invoke;
    private int _used;

    public CallConfig ResolvedConfig { get; }
    public ResolvedModelInfo ModelInfo { get; }
    public RetryPolicy RetryPolicy { get; }

    internal PreparedLlmCall(
        CallConfig resolvedConfig,
        ResolvedModelInfo modelInfo,
        RetryPolicy retryPolicy,
        Func<GenerateOptions, IAsyncEnumerable<StreamChunk>> invoke)
    {
        ResolvedConfig = resolvedConfig;
        ModelInfo = modelInfo;
        RetryPolicy = retryPolicy;
        _invoke = invoke;
    }

    public IAsyncEnumerable<StreamChunk> Stream(GenerateOptions options)
    {
        if (Interlocked.Exchange(ref _used, 1) != 0)
            throw new LlmException(new LlmFailure(LlmFailureCodes.InvalidPreparedCall, "PreparedLlmCall is strictly one-shot."));

        if (options.Provider != ResolvedConfig.Provider || options.Model != ResolvedConfig.Model)
            throw new LlmException(new LlmFailure(LlmFailureCodes.InvalidPreparedCall, "GenerateOptions provider/model drifted from PreparedLlmCall."));

        return _invoke(options);
    }
}

public sealed class LlmRuntimePlugin : IPlugin
{
    public string Name => "@dsh/llm";
    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ctx.Provide(LlmKeys.Llm, new LlmRuntime(ctx));
        return ValueTask.CompletedTask;
    }
}

public sealed class LlmRuntime(HarnessContext defContext) : HarnessService(defContext)
{
    private sealed record AdapterRegistration(ILlmAdapter Adapter, long Generation);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, AdapterRegistration> _adapters = new(StringComparer.Ordinal);
    private long _genSeq;

    public EffectHandle RegisterAdapter(IReadOnlyList<string> providers, ILlmAdapter adapter)
    {
        if (providers.Count == 0)
            throw new ArgumentException("At least one provider route is required.", nameof(providers));

        var gen = Interlocked.Increment(ref _genSeq);
        var reg = new AdapterRegistration(adapter, gen);

        lock (_gate)
        {
            foreach (var p in providers)
            {
                if (string.IsNullOrWhiteSpace(p))
                    throw new ArgumentException("Provider route name cannot be empty.", nameof(providers));
                if (_adapters.ContainsKey(p))
                    throw new LlmException(new LlmFailure(LlmFailureCodes.DuplicateAdapter, $"Provider '{p}' is already registered."));
            }

            foreach (var p in providers)
                _adapters[p] = reg;
        }

        DefContext.Root.Events.Emit(LlmKeys.AdaptersUpdated, string.Join(",", providers));

        return UseContext.Effect(() =>
        {
            lock (_gate)
            {
                foreach (var p in providers)
                {
                    if (_adapters.TryGetValue(p, out var current) && current.Generation == gen)
                        _adapters.Remove(p);
                }
            }
            DefContext.Root.Events.Emit(LlmKeys.AdaptersUpdated, string.Join(",", providers));
        }, $"llm-adapter:{string.Join(",", providers)}");
    }

    public async ValueTask<PreparedLlmCall> PrepareCallAsync(CallConfig proposed, CancellationToken ct = default)
    {
        var reg = RequireRegistration(proposed.Provider);
        var info = await reg.Adapter.ResolveModelAsync(proposed.Provider, proposed.Model, ct).ConfigureAwait(false);
        var policy = reg.Adapter.GetRetryPolicy(proposed.Provider);

        var maxTokens = proposed.MaxTokens ?? info.DefaultMaxTokens;
        var effort = proposed.ReasoningEffort ?? info.DefaultReasoningEffort;

        if (effort is not null && info.SupportedReasoningEfforts is { Count: > 0 } && !info.SupportedReasoningEfforts.Contains(effort))
            throw new LlmException(new LlmFailure(LlmFailureCodes.InvalidRequest, $"Unsupported reasoning effort '{effort}' for model '{proposed.Model}'."));

        var resolved = proposed with { MaxTokens = maxTokens, ReasoningEffort = effort };

        return new PreparedLlmCall(
            resolved,
            info,
            policy,
            options => StreamWithRegistrationAsync(options, reg, info));
    }

    public IAsyncEnumerable<StreamChunk> Stream(GenerateOptions options) =>
        StreamDeferredAsync(options);

    private async IAsyncEnumerable<StreamChunk> StreamDeferredAsync(
        GenerateOptions options,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(options.CancellationToken, ct);
        var prepared = await PrepareCallAsync(
            new CallConfig(options.Provider, options.Model, options.MaxTokens, options.ReasoningEffort),
            linked.Token).ConfigureAwait(false);

        await foreach (var chunk in prepared.Stream(options with { CancellationToken = linked.Token }).WithCancellation(linked.Token))
            yield return chunk;
    }

    private async IAsyncEnumerable<StreamChunk> StreamWithRegistrationAsync(
        GenerateOptions options,
        AdapterRegistration reg,
        ResolvedModelInfo modelInfo,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(options.CancellationToken, ct);
        var effectiveOptions = options with { CancellationToken = linked.Token };

        var stream = await DefContext.Root.Events.WaterfallAsync(
            LlmKeys.Stream,
            effectiveOptions,
            () => ValueTask.FromResult(AdapterBoundaryStreamAsync(effectiveOptions, reg, modelInfo, linked.Token))).ConfigureAwait(false);

        await foreach (var chunk in stream.WithCancellation(linked.Token))
            yield return chunk;
    }

    private static async IAsyncEnumerable<StreamChunk> AdapterBoundaryStreamAsync(
        GenerateOptions options,
        AdapterRegistration reg,
        ResolvedModelInfo modelInfo,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var projected = ProjectForRoute(options, modelInfo);
        IAsyncEnumerator<StreamChunk>? enumerator = null;
        var sawFinish = false;
        FinishChunk? terminalFallback = null;

        try
        {
            while (true)
            {
                StreamChunk current;
                try
                {
                    enumerator ??= reg.Adapter.StreamAsync(projected, ct).GetAsyncEnumerator(ct);
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                        break;
                    current = enumerator.Current;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    sawFinish = true;
                    terminalFallback = new FinishChunk(new AbortedFinish(new LlmFailure(LlmFailureCodes.Aborted, "LLM stream aborted by caller.")));
                    break;
                }
                catch (Exception ex)
                {
                    sawFinish = true;
                    terminalFallback = new FinishChunk(new ErrorFinish(NormalizeFailure(ex)));
                    break;
                }

                if (current is FinishChunk) sawFinish = true;
                yield return current;
                if (sawFinish) yield break;
            }
        }
        finally
        {
            if (enumerator is not null)
                await enumerator.DisposeAsync().ConfigureAwait(false);
        }

        if (terminalFallback is not null)
        {
            yield return terminalFallback;
            yield break;
        }

        if (!sawFinish)
        {
            yield return new FinishChunk(new ErrorFinish(
                new LlmFailure(LlmFailureCodes.StreamClosed, "Adapter stream ended without a terminal finish chunk.", Retryable: true)));
        }
    }

    private static GenerateOptions ProjectForRoute(GenerateOptions options, ResolvedModelInfo info)
    {
        var messages = new List<Message>(options.Messages.Count);
        foreach (var msg in options.Messages)
        {
            if (msg is DeveloperMessage && info.ToolUpdate == ToolUpdateMode.None)
                continue;

            messages.Add(msg switch
            {
                UserMessage u => u with { Content = ProjectBlocks(u.Content, info) },
                ToolResultMessage t => t with { Content = ProjectBlocks(t.Content, info) },
                _ => msg
            });
        }

        var tools = options.Tools;
        if (tools is not null && info.ToolUpdate == ToolUpdateMode.None)
            tools = tools.Select(t => t.DeferLoading ? t with { DeferLoading = false } : t).ToList();

        return options with { Messages = messages, Tools = tools };
    }

    private static IReadOnlyList<ContentBlock> ProjectBlocks(IReadOnlyList<ContentBlock> blocks, ResolvedModelInfo info)
    {
        var result = new List<ContentBlock>(blocks.Count);
        foreach (var b in blocks)
        {
            result.Add(b switch
            {
                FileBlock f => new TextBlock($"[Attached file: {f.FileName} ({f.MediaType}), id={f.AttachmentId}]"),
                ImageBlock img when img.Offloaded => new TextBlock($"[Offloaded image: id={img.AttachmentId} ({img.MediaType})]"),
                ImageBlock img when !info.SupportsImages => new TextBlock($"[Image omitted on text-only model: id={img.AttachmentId}]"),
                _ => b
            });
        }
        return result;
    }

    private AdapterRegistration RequireRegistration(string provider)
    {
        lock (_gate)
        {
            if (_adapters.TryGetValue(provider, out var reg))
                return reg;
        }
        throw new LlmException(new LlmFailure(LlmFailureCodes.UnknownProvider, $"No LLM adapter registered for provider '{provider}'."));
    }

    private static LlmFailure NormalizeFailure(Exception ex) => ex switch
    {
        LlmException le => le.Failure,
        HarnessException he => new LlmFailure(he.Code, he.Message),
        HttpRequestException http => new LlmFailure(LlmFailureCodes.Transport, http.Message, Retryable: true),
        TimeoutException te => new LlmFailure(LlmFailureCodes.Timeout, te.Message, Retryable: true),
        _ => new LlmFailure(LlmFailureCodes.Transport, ex.Message)
    };
}
