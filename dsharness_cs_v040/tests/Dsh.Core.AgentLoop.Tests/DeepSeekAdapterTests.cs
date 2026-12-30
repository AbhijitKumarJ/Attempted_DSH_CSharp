using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis.Net;
using Dsh.Llm.Core;
using Xunit;

namespace Dsh.Llm.DeepSeek.Tests;

public sealed class DeepSeekAdapterTests
{
    private sealed class FakeHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return handler(request, cancellationToken);
        }
    }

    private sealed class HangingSseStream(byte[] initialBytes) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < initialBytes.Length)
            {
                var toCopy = Math.Min(buffer.Length, initialBytes.Length - _offset);
                initialBytes.AsMemory(_offset, toCopy).CopyTo(buffer);
                _offset += toCopy;
                return toCopy;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    [Fact]
    public void DeepSeekSerializer_HoistsLeadingSystemMessage_MergesSameRoleTurns_AndSerializesThinkingAndTools()
    {
        var toolParams = JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""").RootElement;

        var options = new GenerateOptions(
            Provider: "deepseek",
            Model: "deepseek-reasoner",
            Messages:
            [
                new SystemMessage("s1", [new TextBlock("System part 1")]),
                new SystemMessage("s2", [new TextBlock("System part 2")]),
                new UserMessage("u1", [new TextBlock("Hello")], new UserMessageSource("user")),
                new AssistantMessage("a1",
                [
                    new ReasoningBlock("Let me check", "sig-abc"),
                    new TextBlock("Calling tool"),
                    new ToolCallBlock("call_1", "read_file", """{"path":"README.md"}"""),
                    new ToolCallBlock("call_2", "pwd", "")
                ]),
                new ToolResultMessage("tr1", new ToolResultSource("call_1", "read_file"), [new TextBlock("file contents")]),
                new ToolResultMessage("tr2", new ToolResultSource("call_2", "pwd"), [new TextBlock("boom")], IsError: true),
                new SystemMessage("s3", [new TextBlock("Mid-turn guidance")])
            ],
            Tools:
            [
                new ToolSchema("read_file", "Read a file", toolParams)
            ],
            MaxTokens: null,
            ReasoningEffort: "high",
            StopSequences: ["DONE"]);

        var body = DeepSeekSerializer.SerializeRequest(options, defaultMaxTokens: 4096);

        Assert.Equal("deepseek-reasoner", body["model"]?.GetValue<string>());
        Assert.Equal(4096, body["max_tokens"]?.GetValue<int>());
        Assert.True(body["stream"]?.GetValue<bool>());
        Assert.Equal("System part 1\n\nSystem part 2", body["system"]?.GetValue<string>());

        var thinking = body["thinking"]?.AsObject();
        Assert.NotNull(thinking);
        Assert.Equal("enabled", thinking!["type"]?.GetValue<string>());
        Assert.Equal("high", body["output_config"]?["effort"]?.GetValue<string>());

        var stops = body["stop_sequences"]?.AsArray();
        Assert.NotNull(stops);
        Assert.Equal("DONE", Assert.Single(stops!)?.GetValue<string>());

        var tools = body["tools"]?.AsArray();
        Assert.NotNull(tools);
        var serializedTool = Assert.Single(tools!)!.AsObject();
        Assert.Equal("read_file", serializedTool["name"]?.GetValue<string>());
        Assert.Equal("Read a file", serializedTool["description"]?.GetValue<string>());
        Assert.Equal("object", serializedTool["input_schema"]?["type"]?.GetValue<string>());

        // Messages: user(Hello), assistant(4 blocks), user(merged: tool_result + tool_result(is_error) + system-update)
        var messages = body["messages"]?.AsArray();
        Assert.NotNull(messages);
        Assert.Equal(3, messages!.Count);

        var msg0 = messages[0]!.AsObject();
        Assert.Equal("user", msg0["role"]?.GetValue<string>());
        Assert.Single(msg0["content"]!.AsArray());
        Assert.Equal("Hello", msg0["content"]![0]!["text"]?.GetValue<string>());

        var msg1 = messages[1]!.AsObject();
        Assert.Equal("assistant", msg1["role"]?.GetValue<string>());
        var aContent = msg1["content"]!.AsArray();
        Assert.Equal(4, aContent.Count);
        Assert.Equal("thinking", aContent[0]!["type"]?.GetValue<string>());
        Assert.Equal("Let me check", aContent[0]!["thinking"]?.GetValue<string>());
        Assert.Equal("sig-abc", aContent[0]!["signature"]?.GetValue<string>());
        Assert.Equal("text", aContent[1]!["type"]?.GetValue<string>());
        Assert.Equal("tool_use", aContent[2]!["type"]?.GetValue<string>());
        Assert.Equal("call_1", aContent[2]!["id"]?.GetValue<string>());
        Assert.Equal("README.md", aContent[2]!["input"]?["path"]?.GetValue<string>());
        Assert.Equal("tool_use", aContent[3]!["type"]?.GetValue<string>());
        Assert.Empty(aContent[3]!["input"]!.AsObject());

        var msg2 = messages[2]!.AsObject();
        Assert.Equal("user", msg2["role"]?.GetValue<string>());
        var mergedContent = msg2["content"]!.AsArray();
        Assert.Equal(3, mergedContent.Count);
        Assert.Equal("tool_result", mergedContent[0]!["type"]?.GetValue<string>());
        Assert.Equal("call_1", mergedContent[0]!["tool_use_id"]?.GetValue<string>());
        Assert.Null(mergedContent[0]!["is_error"]);
        Assert.Equal("tool_result", mergedContent[1]!["type"]?.GetValue<string>());
        Assert.Equal("call_2", mergedContent[1]!["tool_use_id"]?.GetValue<string>());
        Assert.True(mergedContent[1]!["is_error"]?.GetValue<bool>());
        Assert.Equal("text", mergedContent[2]!["type"]?.GetValue<string>());
        Assert.Contains("<system-update>\nMid-turn guidance\n</system-update>", mergedContent[2]!["text"]?.GetValue<string>());

        // ReasoningEffort = "off" produces disabled thinking without output_config
        var offBody = DeepSeekSerializer.SerializeRequest(
            new GenerateOptions("deepseek", "deepseek-chat", [], ReasoningEffort: "off"));
        Assert.Equal("disabled", offBody["thinking"]?["type"]?.GetValue<string>());
        Assert.Null(offBody["output_config"]);
        Assert.Equal(8192, offBody["max_tokens"]?.GetValue<int>());
    }

    [Fact]
    public async Task DeepSeekSseTranslator_TranslatesTextThinkingToolUseAndUsage()
    {
        var ssePayload = string.Join("\n",
        [
            "event: message_start",
            """data: {"type":"message_start","message":{"usage":{"input_tokens":12,"output_tokens":0,"cache_read_input_tokens":4,"cache_creation_input_tokens":2}}}""",
            "",
            "event: content_block_start",
            """data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}""",
            "",
            "event: content_block_delta",
            """data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"step 1"}}""",
            "",
            "event: content_block_delta",
            """data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig-1"}}""",
            "",
            "event: content_block_stop",
            """data: {"type":"content_block_stop","index":0}""",
            "",
            "event: content_block_start",
            """data: {"type":"content_block_start","index":1,"content_block":{"type":"text","text":"Hi "}}""",
            "",
            "event: content_block_delta",
            """data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"there"}}""",
            "",
            "event: content_block_stop",
            """data: {"type":"content_block_stop","index":1}""",
            "",
            "event: content_block_start",
            """data: {"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"tc_1","name":"bash"}}""",
            "",
            "event: content_block_delta",
            """data: {"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{\"cmd\":\"ls\"}"}}""",
            "",
            "event: content_block_stop",
            """data: {"type":"content_block_stop","index":2}""",
            "",
            "event: message_delta",
            """data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":19}}""",
            "",
            "event: message_stop",
            """data: {"type":"message_stop"}""",
            "",
            ""
        ]);

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(ssePayload));
        var pulseCount = 0;
        var chunks = new List<StreamChunk>();
        await foreach (var chunk in DeepSeekSseTranslator.TranslateAsync(ms, () => pulseCount++))
            chunks.Add(chunk);

        Assert.True(pulseCount >= 12);
        Assert.Collection(chunks,
            c => Assert.Equal(new BlockStartChunk(0, "reasoning"), c),
            c => Assert.Equal(new ReasoningDeltaChunk(0, "step 1"), c),
            c => Assert.Equal(new BlockEndChunk(0, new ReasoningBlock("step 1", "sig-1")), c),
            c => Assert.Equal(new BlockStartChunk(1, "text"), c),
            c => Assert.Equal(new TextDeltaChunk(1, "Hi "), c),
            c => Assert.Equal(new TextDeltaChunk(1, "there"), c),
            c => Assert.Equal(new BlockEndChunk(1, new TextBlock("Hi there")), c),
            c => Assert.Equal(new BlockStartChunk(2, "tool-call"), c),
            c => Assert.Equal(new ToolCallDeltaChunk(2, "tc_1", "bash", string.Empty), c),
            c => Assert.Equal(new ToolCallDeltaChunk(2, "tc_1", null, """{"cmd":"ls"}"""), c),
            c => Assert.Equal(new BlockEndChunk(2, new ToolCallBlock("tc_1", "bash", """{"cmd":"ls"}""")), c),
            c => Assert.Equal(new UsageChunk(new TokenUsage(12, 19, 4, 2)), c),
            c => Assert.IsType<ToolCallsFinish>(Assert.IsType<FinishChunk>(c).Reason));
    }

    [Fact]
    public async Task DeepSeekSseTranslator_HandlesDoneMarker_ThrowsRefusal_AndWrapsMalformedJson()
    {
        // 1. [DONE] and ping frames are ignored without crash
        var doneAndPingSse = string.Join("\n",
        [
            "event: message_start",
            """data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":0}}}""",
            "",
            "event: ping",
            """data: {"type":"ping"}""",
            "",
            "data: [DONE]",
            "",
            "event: content_block_start",
            """data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
            "",
            "event: content_block_delta",
            """data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}""",
            "",
            "event: content_block_stop",
            """data: {"type":"content_block_stop","index":0}""",
            "",
            "event: message_delta",
            """data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}""",
            "",
            "event: message_stop",
            """data: {"type":"message_stop"}""",
            "",
            ""
        ]);

        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(doneAndPingSse)))
        {
            var chunks = new List<StreamChunk>();
            await foreach (var c in DeepSeekSseTranslator.TranslateAsync(ms, () => { }))
                chunks.Add(c);

            Assert.IsType<StopFinish>(Assert.IsType<FinishChunk>(chunks[^1]).Reason);
            Assert.Contains(chunks, c => c is TextDeltaChunk { Text: "ok" });
        }

        // 2. stop_reason: "refusal" emits UsageChunk and throws LlmFailureCodes.ContentRefused
        var refusalSse = string.Join("\n",
        [
            "event: message_start",
            """data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":0}}}""",
            "",
            "event: message_delta",
            """data: {"type":"message_delta","delta":{"stop_reason":"refusal"},"usage":{"output_tokens":2}}""",
            "",
            "event: message_stop",
            """data: {"type":"message_stop"}""",
            "",
            ""
        ]);

        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(refusalSse)))
        {
            var collected = new List<StreamChunk>();
            var ex = await Assert.ThrowsAsync<LlmException>(async () =>
            {
                await foreach (var c in DeepSeekSseTranslator.TranslateAsync(ms, () => { }))
                    collected.Add(c);
            });

            Assert.Equal(LlmFailureCodes.ContentRefused, ex.Failure.Code);
            var usage = Assert.IsType<UsageChunk>(Assert.Single(collected)).Usage;
            Assert.Equal(5, usage.InputTokens);
            Assert.Equal(2, usage.OutputTokens);
        }

        // 3. Invalid JSON throws LlmFailureCodes.MalformedResponse
        var invalidJsonSse = "data: {not-valid-json\n\n";
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(invalidJsonSse)))
        {
            var ex = await Assert.ThrowsAsync<LlmException>(async () =>
            {
                await foreach (var _ in DeepSeekSseTranslator.TranslateAsync(ms, () => { }))
                {
                }
            });

            Assert.Equal(LlmFailureCodes.MalformedResponse, ex.Failure.Code);
        }

        // 4. Truncated stream before message_stop throws LlmFailureCodes.StreamClosed
        var truncatedSse = "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":1,\"output_tokens\":0}}}\n\n";
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(truncatedSse)))
        {
            var ex = await Assert.ThrowsAsync<LlmException>(async () =>
            {
                await foreach (var _ in DeepSeekSseTranslator.TranslateAsync(ms, () => { }))
                {
                }
            });

            Assert.Equal(LlmFailureCodes.StreamClosed, ex.Failure.Code);
            Assert.True(ex.Failure.Retryable);
        }
    }

    [Fact]
    public async Task DeepSeekAdapter_MapsHttpErrors_AndTriggersIdleWatchdogTimeout()
    {
        // 1. HTTP 429 + Retry-After maps to RateLimit with RetryAfterMs and attribution headers
        var rateLimitHandler = new FakeHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"message":"Too many requests"}}""", Encoding.UTF8, "application/json")
            };
            resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
            return Task.FromResult(resp);
        });

        using (var httpClient = new HttpClient(rateLimitHandler))
        using (var adapter = new DeepSeekAdapter(
            new DeepSeekAdapterConfig(ApiKey: "secret-key", StreamIdleTimeoutMs: 5000),
            httpClient))
        {
            var ex = await Assert.ThrowsAsync<LlmException>(async () =>
            {
                await foreach (var _ in adapter.StreamAsync(new GenerateOptions(
                    Provider: "deepseek",
                    Model: "deepseek-chat",
                    Messages: [new UserMessage("u1", [new TextBlock("hi")], new UserMessageSource("user"))],
                    SessionId: "sess-123",
                    Purpose: "compaction")))
                {
                }
            });

            Assert.Equal(LlmFailureCodes.RateLimit, ex.Failure.Code);
            Assert.True(ex.Failure.Retryable);
            Assert.Equal(429, ex.Failure.HttpStatus);
            Assert.Equal(3000, ex.Failure.RetryAfterMs);

            var sentReq = Assert.Single(rateLimitHandler.Requests);
            Assert.Equal("secret-key", Assert.Single(sentReq.Headers.GetValues("x-api-key")));
            Assert.Equal("2023-06-01", Assert.Single(sentReq.Headers.GetValues("anthropic-version")));
            Assert.Equal("sess-123", Assert.Single(sentReq.Headers.GetValues("x-deepseek-harness-session-id")));
            Assert.Equal("1", Assert.Single(sentReq.Headers.GetValues("x-deepseek-harness-compact")));
        }

        // 2. Hanging SSE stream triggers idle watchdog timeout -> LlmFailureCodes.Timeout
        var initialFrame = Encoding.UTF8.GetBytes(
            "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":1,\"output_tokens\":0}}}\n\n");

        var hangingHandler = new FakeHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new HangingSseStream(initialFrame))
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(resp);
        });

        using (var httpClient = new HttpClient(hangingHandler))
        using (var adapter = new DeepSeekAdapter(
            new DeepSeekAdapterConfig(StreamIdleTimeoutMs: 50),
            httpClient))
        {
            var ex = await Assert.ThrowsAsync<LlmException>(async () =>
            {
                await foreach (var _ in adapter.StreamAsync(new GenerateOptions(
                    Provider: "deepseek",
                    Model: "deepseek-chat",
                    Messages: [])))
                {
                }
            });

            Assert.Equal(LlmFailureCodes.Timeout, ex.Failure.Code);
            Assert.True(ex.Failure.Retryable);
        }
    }

    [Fact]
    public async Task DeepSeekAdapter_ResolvesModel_PropagatesCallerCancellation_AndRegistersViaPlugin()
    {
        // Caller cancellation propagates OperationCanceledException (not Timeout)
        var initialFrame = Encoding.UTF8.GetBytes(
            "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":1,\"output_tokens\":0}}}\n\n");

        var hangingHandler = new FakeHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new HangingSseStream(initialFrame))
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(resp);
        });

        using (var httpClient = new HttpClient(hangingHandler))
        using (var adapter = new DeepSeekAdapter(new DeepSeekAdapterConfig(StreamIdleTimeoutMs: 5000), httpClient))
        {
            var info = await adapter.ResolveModelAsync("deepseek", "deepseek-chat");
            Assert.Equal("deepseek-chat", info.Model);
            Assert.Equal(128_000, info.ContextWindow);
            Assert.Equal(8192, info.DefaultMaxTokens);
            Assert.Equal(SystemPromptUpdateMode.InHistory, info.SystemPromptUpdate);
            Assert.Equal(ToolUpdateMode.None, info.ToolUpdate);
            Assert.False(info.SupportsImages);

            using var cts = new CancellationTokenSource(30);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var _ in adapter.StreamAsync(
                    new GenerateOptions("deepseek", "deepseek-chat", [], CancellationToken: cts.Token),
                    cts.Token))
                {
                }
            });
        }

        // DeepSeekApiKeyPlugin registers provider and removes it on unload
        var root = new HarnessContext();
        root.Plugin(new LlmRuntimePlugin());
        var pluginFiber = root.Plugin(new DeepSeekApiKeyPlugin(), new DeepSeekAdapterConfig(ProviderName: "deepseek-test", ApiKey: "k"));
        await root.Fiber.AwaitAsync();

        var llm = root.Get(LlmKeys.Llm);
        var prepared = await llm.PrepareCallAsync(new CallConfig("deepseek-test", "deepseek-chat"));
        Assert.Equal("deepseek-chat", prepared.ModelInfo.Model);

        await pluginFiber.DisposeAsync();
        await Assert.ThrowsAsync<LlmException>(() =>
            llm.PrepareCallAsync(new CallConfig("deepseek-test", "deepseek-chat")).AsTask());
    }

    [Theory]
    [InlineData("""{"type":123}""")]
    [InlineData("""{"type":"content_block_start","content_block":{"type":"text","text":"hi"}}""")]
    [InlineData("""{"type":"content_block_start","index":0}""")]
    [InlineData("""{"type":"content_block_start","index":0,"content_block":{"type":42}}""")]
    [InlineData("""{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"","name":"bash"}}""")]
    [InlineData("""{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"tc_1","name":""}}""")]
    [InlineData("""{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"tc_1"}}""")]
    public async Task DeepSeekSseTranslator_StructurallyMalformedValidJson_ThrowsMalformedResponse(string badFrameJson)
    {
        var sse = string.Join("\n",
        [
            "event: message_start",
            """data: {"type":"message_start","message":{"usage":{"input_tokens":1,"output_tokens":0}}}""",
            "",
            $"data: {badFrameJson}",
            "",
            ""
        ]);

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var ex = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in DeepSeekSseTranslator.TranslateAsync(ms, () => { }))
            {
            }
        });

        Assert.Equal(LlmFailureCodes.MalformedResponse, ex.Failure.Code);
    }

    [Fact]
    public async Task DeepSeekSseTranslator_MalformedUsageField_ThrowsMalformedResponse()
    {
        var sse = """data: {"type":"message_start","message":{"usage":{"input_tokens":"not-int","output_tokens":0}}}""" + "\n\n";
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var ex = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in DeepSeekSseTranslator.TranslateAsync(ms, () => { }))
            {
            }
        });

        Assert.Equal(LlmFailureCodes.MalformedResponse, ex.Failure.Code);
    }

    [Fact]
    public async Task DeepSeekAdapter_Non2xxHangingBody_ThrowsTimeout()
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StreamContent(new HangingSseStream(Encoding.UTF8.GetBytes("{\"error\":")))
            };
            return Task.FromResult(resp);
        });

        using var httpClient = new HttpClient(handler);
        using var adapter = new DeepSeekAdapter(new DeepSeekAdapterConfig(StreamIdleTimeoutMs: 50), httpClient);
        using var callerCts = new CancellationTokenSource(500);

        var ex = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in adapter.StreamAsync(
                new GenerateOptions("deepseek", "deepseek-chat", [], CancellationToken: callerCts.Token),
                callerCts.Token))
            {
            }
        });

        Assert.Equal(LlmFailureCodes.Timeout, ex.Failure.Code);
        Assert.True(ex.Failure.Retryable);
    }
}
