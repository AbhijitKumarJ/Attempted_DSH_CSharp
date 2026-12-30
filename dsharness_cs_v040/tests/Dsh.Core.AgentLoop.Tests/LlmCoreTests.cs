using System.Runtime.CompilerServices;
using System.Text.Json;
using Cordis.Net;
using Xunit;

namespace Dsh.Llm.Core.Tests;

public sealed class LlmCoreTests
{
    private sealed class FakeAdapter : ILlmAdapter
    {
        public Func<string, string, CancellationToken, ValueTask<ResolvedModelInfo>> OnResolveModel { get; set; } =
            (_, model, _) => ValueTask.FromResult(new ResolvedModelInfo(model));

        public Func<string, RetryPolicy> OnGetRetryPolicy { get; set; } = _ => new RetryPolicy();

        public Func<GenerateOptions, CancellationToken, IAsyncEnumerable<StreamChunk>> OnStream { get; set; } =
            (_, _) => EmptyStream();

        public List<GenerateOptions> CapturedOptions { get; } = [];

        public ValueTask<ResolvedModelInfo> ResolveModelAsync(string provider, string model, CancellationToken ct = default) =>
            OnResolveModel(provider, model, ct);

        public RetryPolicy GetRetryPolicy(string provider) => OnGetRetryPolicy(provider);

        public IAsyncEnumerable<StreamChunk> StreamAsync(GenerateOptions options, CancellationToken ct = default)
        {
            CapturedOptions.Add(options);
            return OnStream(options, ct);
        }

        private static async IAsyncEnumerable<StreamChunk> EmptyStream()
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private static async IAsyncEnumerable<StreamChunk> YieldChunks(
        IEnumerable<StreamChunk> chunks,
        Exception? throwAfter = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            yield return chunk;
            await Task.Yield();
        }
        if (throwAfter is not null)
            throw throwAfter;
    }

    private static async Task<List<StreamChunk>> DrainAsync(IAsyncEnumerable<StreamChunk> stream, CancellationToken ct = default)
    {
        var list = new List<StreamChunk>();
        await foreach (var chunk in stream.WithCancellation(ct))
            list.Add(chunk);
        return list;
    }

    [Fact]
    public void BlockAssembler_PrunesToolCallsAndReplayBlocksOnMaxTokens_AndIgnoresStragglersAfterBlockEnd()
    {
        var assembler = new BlockAssembler();

        // Block 0: reasoning closed, then straggler delta ignored
        assembler.Push(new BlockStartChunk(0, "reasoning"));
        assembler.Push(new ReasoningDeltaChunk(0, "thinking"));
        assembler.Push(new BlockEndChunk(0, new ReasoningBlock("thinking", "sig-0")));
        assembler.Push(new ReasoningDeltaChunk(0, " straggler"));

        // Block 1: text closed, then straggler delta ignored
        assembler.Push(new BlockStartChunk(1, "text"));
        assembler.Push(new TextDeltaChunk(1, "partial answer"));
        assembler.Push(new BlockEndChunk(1, new TextBlock("partial answer")));
        assembler.Push(new TextDeltaChunk(1, " ignored"));

        // Block 2: open tool-call truncated by max-tokens
        assembler.Push(new BlockStartChunk(2, "tool-call"));
        assembler.Push(new ToolCallDeltaChunk(2, "call_2", "read_file", "{\"path\":"));

        // Block 3: whitespace-only text block (for InterruptedBlocks check)
        assembler.Push(new BlockStartChunk(3, "text"));
        assembler.Push(new TextDeltaChunk(3, "   \n\t "));

        var usage = new TokenUsage(10, 20, 2, 1);
        assembler.Push(new UsageChunk(usage));

        var r0 = JsonDocument.Parse("""{"idx":0}""").RootElement.Clone();
        var r1 = JsonDocument.Parse("""{"idx":1}""").RootElement.Clone();
        var r2 = JsonDocument.Parse("""{"idx":2}""").RootElement.Clone();
        var r3 = JsonDocument.Parse("""{"idx":3}""").RootElement.Clone();
        var resp = JsonDocument.Parse("""{"id":"resp_1"}""").RootElement.Clone();

        assembler.Push(new FinishChunk(
            new MaxTokensFinish(),
            new ReplayEnvelope(resp, [r0, r1, r2, r3])));

        Assert.Equal(usage, assembler.Usage);
        Assert.IsType<MaxTokensFinish>(assembler.Finish);

        var blocks = assembler.Blocks();
        Assert.Equal(3, blocks.Count);
        var rb = Assert.IsType<ReasoningBlock>(blocks[0]);
        Assert.Equal("thinking", rb.Text);
        Assert.Equal("sig-0", rb.Signature);
        var tb = Assert.IsType<TextBlock>(blocks[1]);
        Assert.Equal("partial answer", tb.Text);
        var wsTb = Assert.IsType<TextBlock>(blocks[2]);
        Assert.Equal("   \n\t ", wsTb.Text);

        var replay = assembler.ReplayState;
        Assert.NotNull(replay);
        Assert.Equal("resp_1", replay!.Response!.Value.GetProperty("id").GetString());
        Assert.NotNull(replay.Blocks);
        Assert.Equal(3, replay.Blocks!.Count);
        Assert.Equal(0, replay.Blocks[0]!.Value.GetProperty("idx").GetInt32());
        Assert.Equal(1, replay.Blocks[1]!.Value.GetProperty("idx").GetInt32());
        Assert.Equal(3, replay.Blocks[2]!.Value.GetProperty("idx").GetInt32());

        // InterruptedBlocks preserves non-whitespace text/reasoning and omits whitespace and tool calls
        var interrupted = assembler.InterruptedBlocks();
        Assert.Equal(2, interrupted.Count);
        Assert.Equal("thinking", Assert.IsType<ReasoningBlock>(interrupted[0]).Text);
        Assert.Equal("partial answer", Assert.IsType<TextBlock>(interrupted[1]).Text);

        // Misaligned ReplayEnvelope.Blocks length is nulled out
        assembler.Push(new FinishChunk(
            new MaxTokensFinish(),
            new ReplayEnvelope(resp, [r0, r1])));
        Assert.Null(assembler.ReplayState);

        // Non-max-tokens finish preserves ToolCallBlock and all ReplayEnvelope.Blocks
        assembler.Push(new FinishChunk(
            new ToolCallsFinish(),
            new ReplayEnvelope(resp, [r0, r1, r2, r3])));
        var allBlocks = assembler.Blocks();
        Assert.Equal(4, allBlocks.Count);
        var tc = Assert.IsType<ToolCallBlock>(allBlocks[2]);
        Assert.Equal("call_2", tc.Id);
        Assert.Equal("read_file", tc.Name);
        Assert.Equal("{\"path\":", tc.ArgumentsJson);
        Assert.Equal(4, assembler.ReplayState!.Blocks!.Count);
    }

    [Fact]
    public void AssistantStreamAccumulator_CoalescesAndExpandsExactTimedDeltas()
    {
        var acc = new AssistantStreamAccumulator();

        var input = new List<TimedStreamChunk>
        {
            new(100, new BlockStartChunk(0, "reasoning")),
            new(105, new ReasoningDeltaChunk(0, "step 1 ")),
            new(120, new ReasoningDeltaChunk(0, "step 2")),
            new(125, new BlockEndChunk(0, new ReasoningBlock("step 1 step 2"))),
            new(130, new BlockStartChunk(1, "text")),
            new(135, new TextDeltaChunk(1, "Hello ")),
            new(150, new TextDeltaChunk(1, "world")),
            new(155, new TextDeltaChunk(1, "!")),
            new(160, new BlockEndChunk(1, new TextBlock("Hello world!"))),
            new(170, new BlockStartChunk(2, "tool-call")),
            new(175, new ToolCallDeltaChunk(2, "tc1", "bash", "{\"cmd\":")),
            new(190, new ToolCallDeltaChunk(2, "tc1", "bash", "\"ls\"}")),
            new(195, new ToolCallDeltaChunk(2, "", null, "")), // empty Id is stored as raw
            new(200, new UsageChunk(new TokenUsage(5, 12))),
            new(210, new FinishChunk(new ToolCallsFinish()))
        };

        foreach (var item in input)
        {
            var pushed = acc.Push(item);
            Assert.Equal(item, pushed);
        }

        var snapshot = acc.Snapshot();
        Assert.Equal(11, snapshot.Count);
        Assert.IsType<RawStreamRecord>(snapshot[0]);
        var rc = Assert.IsType<ReasoningChunksRecord>(snapshot[1]);
        Assert.Equal(105, rc.Time0);
        Assert.Equal([15L], rc.Dt);
        Assert.Equal(["step 1 ", "step 2"], rc.Texts);

        var tc = Assert.IsType<TextChunksRecord>(snapshot[4]);
        Assert.Equal(135, tc.Time0);
        Assert.Equal([15L, 5L], tc.Dt);
        Assert.Equal(["Hello ", "world", "!"], tc.Texts);

        var tcc = Assert.IsType<ToolCallChunksRecord>(snapshot[7]);
        Assert.Equal(175, tcc.Time0);
        Assert.Equal([15L], tcc.Dt);
        Assert.Equal("tc1", tcc.Id);
        Assert.Equal("bash", tcc.Name);
        Assert.Equal(["{\"cmd\":", "\"ls\"}"], tcc.Args);

        Assert.IsType<RawStreamRecord>(snapshot[8]); // empty-Id delta
        Assert.IsType<RawStreamRecord>(snapshot[9]); // UsageChunk
        Assert.IsType<RawStreamRecord>(snapshot[10]); // FinishChunk

        var expanded = AssistantStreamAccumulator.Expand(snapshot);
        Assert.Equal(input.Count, expanded.Count);
        for (var i = 0; i < input.Count; i++)
            Assert.Equal(input[i], expanded[i]);

        var assembled = AssistantStreamAccumulator.Assemble(snapshot);
        var blocks = assembled.Blocks();
        Assert.Equal(3, blocks.Count);
        Assert.Equal("step 1 step 2", Assert.IsType<ReasoningBlock>(blocks[0]).Text);
        Assert.Equal("Hello world!", Assert.IsType<TextBlock>(blocks[1]).Text);
        var toolBlock = Assert.IsType<ToolCallBlock>(blocks[2]);
        Assert.Equal("tc1", toolBlock.Id);
        Assert.Equal("bash", toolBlock.Name);
        Assert.Equal("{\"cmd\":\"ls\"}", toolBlock.ArgumentsJson);
        Assert.IsType<ToolCallsFinish>(assembled.Finish);

        // Malformed compact record throws FormatException on Expand
        Assert.Throws<FormatException>(() =>
            AssistantStreamAccumulator.Expand([new TextChunksRecord(0, 0, [10L], ["only-one"])]));
    }

    [Fact]
    public async Task LlmRuntime_OneShotPreparedCall_RouteProjection_AndNormalizedStreamFailures()
    {
        var root = new HarnessContext();
        root.Plugin(new LlmRuntimePlugin());
        await root.Fiber.AwaitAsync();

        var llm = root.Get(LlmKeys.Llm);

        // Unknown provider fails fast
        var unknownEx = await Assert.ThrowsAsync<LlmException>(() =>
            llm.PrepareCallAsync(new CallConfig("missing", "m1")).AsTask());
        Assert.Equal(LlmFailureCodes.UnknownProvider, unknownEx.Failure.Code);

        var adapter = new FakeAdapter
        {
            OnResolveModel = (_, model, _) => ValueTask.FromResult(new ResolvedModelInfo(
                Model: model,
                DefaultMaxTokens: 4096,
                InputModalities: new HashSet<string> { "text" },
                ToolUpdate: ToolUpdateMode.None,
                SupportedReasoningEfforts: ["low", "high"],
                DefaultReasoningEffort: "low")),
            OnStream = (_, ct) => YieldChunks(
                [new TextDeltaChunk(0, "ok")], // intentionally missing FinishChunk
                ct: ct)
        };

        var regHandle = llm.RegisterAdapter(["deepseek"], adapter);

        // Duplicate registration throws DuplicateAdapter
        var dupEx = Assert.Throws<LlmException>(() => llm.RegisterAdapter(["deepseek"], adapter));
        Assert.Equal(LlmFailureCodes.DuplicateAdapter, dupEx.Failure.Code);

        // Unsupported reasoning effort throws InvalidRequest
        var badEffortEx = await Assert.ThrowsAsync<LlmException>(() =>
            llm.PrepareCallAsync(new CallConfig("deepseek", "ds-chat", ReasoningEffort: "extreme")).AsTask());
        Assert.Equal(LlmFailureCodes.InvalidRequest, badEffortEx.Failure.Code);

        // PrepareCallAsync fills model defaults and enforces one-shot + model/provider match
        var prepared = await llm.PrepareCallAsync(new CallConfig("deepseek", "ds-chat"));
        Assert.Equal(4096, prepared.ResolvedConfig.MaxTokens);
        Assert.Equal("low", prepared.ResolvedConfig.ReasoningEffort);

        var driftedOptions = new GenerateOptions("deepseek", "other-model", []);
        var driftEx = Assert.Throws<LlmException>(() => prepared.Stream(driftedOptions));
        Assert.Equal(LlmFailureCodes.InvalidPreparedCall, driftEx.Failure.Code);

        // Note: calling Stream even when drifted consumed the one-shot; prepare a fresh call for actual stream
        prepared = await llm.PrepareCallAsync(new CallConfig("deepseek", "ds-chat"));

        var schemaParams = JsonDocument.Parse("{\"type\":\"object\"}").RootElement;
        var opts = new GenerateOptions(
            Provider: "deepseek",
            Model: "ds-chat",
            Messages:
            [
                new SystemMessage("s1", [new TextBlock("sys")]),
                new DeveloperMessage("d1", [new TextBlock("dev-update")]),
                new UserMessage("u1",
                    [
                        new TextBlock("hi"),
                        new ImageBlock("img1", "image/png", Offloaded: false),
                        new ImageBlock("img2", "image/jpeg", Offloaded: true),
                        new FileBlock("f1", "notes.txt", "text/plain")
                    ],
                    new UserMessageSource("user")),
                new ToolResultMessage("tr1", new ToolResultSource("c1", "view"),
                    [new ImageBlock("img3", "image/webp", Offloaded: false)])
            ],
            Tools: [new ToolSchema("bash", "run shell", schemaParams, DeferLoading: true)]);

        var chunks = await DrainAsync(prepared.Stream(opts));

        // Second call to Stream() throws InvalidPreparedCall
        var secondEx = Assert.Throws<LlmException>(() => prepared.Stream(opts));
        Assert.Equal(LlmFailureCodes.InvalidPreparedCall, secondEx.Failure.Code);

        // Missing FinishChunk emits StreamClosed error finish
        Assert.Equal(2, chunks.Count);
        Assert.Equal("ok", Assert.IsType<TextDeltaChunk>(chunks[0]).Text);
        var finish = Assert.IsType<FinishChunk>(chunks[1]);
        var errFinish = Assert.IsType<ErrorFinish>(finish.Reason);
        Assert.Equal(LlmFailureCodes.StreamClosed, errFinish.Failure.Code);
        Assert.True(errFinish.Failure.Retryable);

        // Route projection stripped DeveloperMessage, DeferLoading, FileBlock, and ImageBlocks on text-only route
        var projected = Assert.Single(adapter.CapturedOptions);
        Assert.DoesNotContain(projected.Messages, m => m is DeveloperMessage);
        Assert.Equal(3, projected.Messages.Count);
        var uMsg = Assert.IsType<UserMessage>(projected.Messages[1]);
        Assert.Equal(4, uMsg.Content.Count);
        Assert.Equal("hi", Assert.IsType<TextBlock>(uMsg.Content[0]).Text);
        Assert.Contains("Image omitted on text-only model", Assert.IsType<TextBlock>(uMsg.Content[1]).Text);
        Assert.Contains("Offloaded image", Assert.IsType<TextBlock>(uMsg.Content[2]).Text);
        Assert.Contains("Attached file: notes.txt", Assert.IsType<TextBlock>(uMsg.Content[3]).Text);
        var trMsg = Assert.IsType<ToolResultMessage>(projected.Messages[2]);
        Assert.Contains("Image omitted on text-only model", Assert.IsType<TextBlock>(trMsg.Content[0]).Text);
        Assert.False(Assert.Single(projected.Tools!).DeferLoading);

        // Exception normalization + waterfall + cancellation
        adapter.OnStream = (_, _) => YieldChunks([], throwAfter: new HttpRequestException("net down"));
        var httpChunks = await DrainAsync(llm.Stream(new GenerateOptions("deepseek", "ds-chat", [])));
        var httpErr = Assert.IsType<ErrorFinish>(Assert.IsType<FinishChunk>(Assert.Single(httpChunks)).Reason);
        Assert.Equal(LlmFailureCodes.Transport, httpErr.Failure.Code);
        Assert.True(httpErr.Failure.Retryable);

        adapter.OnStream = (_, _) => YieldChunks([], throwAfter: new TimeoutException("slow"));
        var timeoutChunks = await DrainAsync(llm.Stream(new GenerateOptions("deepseek", "ds-chat", [])));
        var timeoutErr = Assert.IsType<ErrorFinish>(Assert.IsType<FinishChunk>(Assert.Single(timeoutChunks)).Reason);
        Assert.Equal(LlmFailureCodes.Timeout, timeoutErr.Failure.Code);
        Assert.True(timeoutErr.Failure.Retryable);

        adapter.OnStream = (_, _) => YieldChunks([], throwAfter: new HarnessException("custom", "CUSTOM_CODE"));
        var harnessChunks = await DrainAsync(llm.Stream(new GenerateOptions("deepseek", "ds-chat", [])));
        var harnessErr = Assert.IsType<ErrorFinish>(Assert.IsType<FinishChunk>(Assert.Single(harnessChunks)).Reason);
        Assert.Equal("CUSTOM_CODE", harnessErr.Failure.Code);
        Assert.False(harnessErr.Failure.Retryable);

        // Multimodal + ToolUpdate.InHistory preserves DeveloperMessage, DeferLoading, and non-offloaded ImageBlock
        adapter.CapturedOptions.Clear();
        adapter.OnResolveModel = (_, model, _) => ValueTask.FromResult(new ResolvedModelInfo(
            Model: model,
            InputModalities: new HashSet<string> { "text", "image" },
            ToolUpdate: ToolUpdateMode.InHistory));
        adapter.OnStream = (_, _) => YieldChunks([new FinishChunk(new StopFinish())]);
        await DrainAsync(llm.Stream(opts));
        var richProjected = Assert.Single(adapter.CapturedOptions);
        Assert.Contains(richProjected.Messages, m => m is DeveloperMessage);
        var richUser = Assert.IsType<UserMessage>(richProjected.Messages[2]);
        Assert.IsType<ImageBlock>(richUser.Content[1]); // non-offloaded preserved
        Assert.IsType<TextBlock>(richUser.Content[2]);  // offloaded still replaced
        Assert.IsType<TextBlock>(richUser.Content[3]);  // file still replaced
        Assert.True(Assert.Single(richProjected.Tools!).DeferLoading);

        using var cts = new CancellationTokenSource();
        adapter.OnStream = (_, ct) =>
        {
            cts.Cancel();
            return YieldChunks([new TextDeltaChunk(0, "never")], ct: ct);
        };
        var abortChunks = await DrainAsync(llm.Stream(new GenerateOptions("deepseek", "ds-chat", [], CancellationToken: cts.Token)));
        var abortFinish = Assert.IsType<AbortedFinish>(Assert.IsType<FinishChunk>(Assert.Single(abortChunks)).Reason);
        Assert.Equal(LlmFailureCodes.Aborted, abortFinish.Failure.Code);

        // Waterfall interception works on llm/stream
        await using var streamHook = root.On(LlmKeys.Stream, async (args, next) =>
        {
            var inner = await next();
            return InterceptAsync(inner);

            static async IAsyncEnumerable<StreamChunk> InterceptAsync(IAsyncEnumerable<StreamChunk> src)
            {
                yield return new TextDeltaChunk(0, "prefix:");
                await foreach (var c in src) yield return c;
            }
        });
        adapter.OnStream = (_, _) => YieldChunks([new TextDeltaChunk(0, "body"), new FinishChunk(new StopFinish())]);
        var wfChunks = await DrainAsync(llm.Stream(new GenerateOptions("deepseek", "ds-chat", [])));
        Assert.Equal(3, wfChunks.Count);
        Assert.Equal("prefix:", Assert.IsType<TextDeltaChunk>(wfChunks[0]).Text);
        Assert.Equal("body", Assert.IsType<TextDeltaChunk>(wfChunks[1]).Text);
        Assert.IsType<StopFinish>(Assert.IsType<FinishChunk>(wfChunks[2]).Reason);

        // Disposing registration handle removes provider
        await regHandle.DisposeAsync();
        await Assert.ThrowsAsync<LlmException>(() => llm.PrepareCallAsync(new CallConfig("deepseek", "ds-chat")).AsTask());
    }
}
