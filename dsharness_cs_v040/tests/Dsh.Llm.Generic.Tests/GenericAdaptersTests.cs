using System.Net;
using System.Text;
using System.Text.Json;
using Cordis.Net;
using Dsh.Cli;
using Dsh.Llm.Core;
using Dsh.Llm.Generic;
using Xunit;

namespace Dsh.Llm.Generic.Tests;

public sealed class GenericAdaptersTests
{
    [Fact]
    public async Task OpenAiAdapter_StreamsTextReasoningToolCallsAndUsage_WithBearerAuth()
    {
        HttpRequestMessage? capturedReq = null;
        string? capturedBody = null;

        const string sse = """
            data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"think "},"finish_reason":null}]}

            data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{"content":"Hello "},"finish_reason":null}]}

            data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{"content":"world"},"finish_reason":null}]}

            data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"read","arguments":"{\"path\":"}}]},"finish_reason":null}]}

            data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"a.txt\"}"}}]},"finish_reason":"tool_calls"}]}

            data: {"id":"chatcmpl-1","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":8,"prompt_tokens_details":{"cached_tokens":4}}}

            data: [DONE]


            """;

        using var handler = new StubHandler(async (req, ct) =>
        {
            capturedReq = req;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });
        using var http = new HttpClient(handler);
        using var adapter = new OpenAiCompatibleAdapter(new OpenAiCompatibleConfig(
            ProviderName: "local-openai",
            BaseUrl: "http://localhost:11434/v1",
            ApiKey: "sk-test-123"), http);

        var opts = new GenerateOptions(
            Provider: "local-openai",
            Model: "qwen2.5",
            Messages: [
                new SystemMessage("s1", [new TextBlock("Be terse.")]),
                new UserMessage("u1", [new TextBlock("Read a.txt")], new UserMessageSource("user"))
            ],
            Tools: [new ToolSchema("read", "Read a file", JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone())],
            ReasoningEffort: "high");

        var chunks = new List<StreamChunk>();
        await foreach (var c in adapter.StreamAsync(opts))
            chunks.Add(c);

        Assert.NotNull(capturedReq);
        Assert.Equal("http://localhost:11434/v1/chat/completions", capturedReq!.RequestUri!.ToString());
        Assert.Equal("Bearer", capturedReq.Headers.Authorization?.Scheme);
        Assert.Equal("sk-test-123", capturedReq.Headers.Authorization?.Parameter);
        Assert.NotNull(capturedBody);
        Assert.Contains("\"model\":\"qwen2.5\"", capturedBody);
        Assert.Contains("\"reasoning_effort\":\"high\"", capturedBody);
        Assert.DoesNotContain("x-deepseek-harness", capturedReq.Headers.ToString(), StringComparison.OrdinalIgnoreCase);

        Assert.Contains(chunks, c => c is ReasoningDeltaChunk r && r.Text == "think ");
        Assert.Contains(chunks, c => c is TextDeltaChunk t && t.Text == "Hello ");
        Assert.Contains(chunks, c => c is TextDeltaChunk t && t.Text == "world");
        var toolEnd = Assert.Single(chunks.OfType<BlockEndChunk>(), e => e.Block is ToolCallBlock);
        var tc = Assert.IsType<ToolCallBlock>(toolEnd.Block);
        Assert.Equal("call_1", tc.Id);
        Assert.Equal("read", tc.Name);
        Assert.Equal("{\"path\":\"a.txt\"}", tc.ArgumentsJson);
        var usage = Assert.Single(chunks.OfType<UsageChunk>()).Usage;
        Assert.Equal(new TokenUsage(12, 8, CacheReadTokens: 4), usage);
        Assert.IsType<ToolCallsFinish>(Assert.Single(chunks.OfType<FinishChunk>()).Reason);
    }

    [Fact]
    public async Task OpenAiAdapter_RequiresExplicitBaseUrl_AndMapsContentFilterRefusal()
    {
        using var adapter = new OpenAiCompatibleAdapter(new OpenAiCompatibleConfig(BaseUrl: ""));
        var opts = new GenerateOptions("openai", "m", [new UserMessage("u1", [new TextBlock("hi")], new UserMessageSource("user"))]);
        var ex = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in adapter.StreamAsync(opts)) { }
        });
        Assert.Equal(LlmFailureCodes.InvalidRequest, ex.Failure.Code);

        const string refusalSse = """
            data: {"id":"1","choices":[{"index":0,"delta":{"content":"nope"},"finish_reason":"content_filter"}]}

            data: [DONE]


            """;
        using var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(refusalSse, Encoding.UTF8, "text/event-stream")
        }));
        using var http = new HttpClient(handler);
        using var refusalAdapter = new OpenAiCompatibleAdapter(new OpenAiCompatibleConfig(BaseUrl: "http://127.0.0.1:9"), http);
        var refusal = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in refusalAdapter.StreamAsync(opts)) { }
        });
        Assert.Equal(LlmFailureCodes.ContentRefused, refusal.Failure.Code);
    }

    [Fact]
    public async Task AnthropicAdapter_StreamsMessagesWithNoDeepSeekHeaders_AndRequiresBaseUrl()
    {
        using var emptyAdapter = new AnthropicCompatibleAdapter(new AnthropicCompatibleConfig(BaseUrl: ""));
        var opts = new GenerateOptions(
            Provider: "local-anthropic",
            Model: "claude-compatible",
            Messages: [new UserMessage("u1", [new TextBlock("hello")], new UserMessageSource("user"))],
            SessionId: "sess-123",
            Purpose: "compaction");
        var missing = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in emptyAdapter.StreamAsync(opts)) { }
        });
        Assert.Equal(LlmFailureCodes.InvalidRequest, missing.Failure.Code);

        HttpRequestMessage? capturedReq = null;
        const string sse = """
            event: message_start
            data: {"type":"message_start","message":{"usage":{"input_tokens":10,"output_tokens":0,"cache_read_input_tokens":2}}}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"reasoning"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig1"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":0}

            event: content_block_start
            data: {"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"done"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":1}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":5}}

            event: message_stop
            data: {"type":"message_stop"}


            """;

        using var handler = new StubHandler((req, _) =>
        {
            capturedReq = req;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            });
        });
        using var http = new HttpClient(handler);
        using var adapter = new AnthropicCompatibleAdapter(new AnthropicCompatibleConfig(
            ProviderName: "local-anthropic",
            BaseUrl: "http://localhost:8080/v1",
            ApiKey: "ak-test"), http);

        var chunks = new List<StreamChunk>();
        await foreach (var c in adapter.StreamAsync(opts))
            chunks.Add(c);

        Assert.NotNull(capturedReq);
        Assert.Equal("http://localhost:8080/v1/messages", capturedReq!.RequestUri!.ToString());
        Assert.Equal("ak-test", capturedReq.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", capturedReq.Headers.GetValues("anthropic-version").Single());
        Assert.DoesNotContain("x-deepseek-harness", capturedReq.Headers.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("deepseek-harness-dotnet", capturedReq.Headers.UserAgent.ToString(), StringComparison.OrdinalIgnoreCase);

        var rEnd = Assert.Single(chunks.OfType<BlockEndChunk>(), e => e.Block is ReasoningBlock);
        Assert.Equal("sig1", ((ReasoningBlock)rEnd.Block).Signature);
        var tEnd = Assert.Single(chunks.OfType<BlockEndChunk>(), e => e.Block is TextBlock);
        Assert.Equal("done", ((TextBlock)tEnd.Block).Text);
        Assert.Equal(new TokenUsage(10, 5, CacheReadTokens: 2), Assert.Single(chunks.OfType<UsageChunk>()).Usage);
        Assert.IsType<StopFinish>(Assert.Single(chunks.OfType<FinishChunk>()).Reason);
    }

    [Fact]
    public void ShippedBundles_OmitDeepSeekByDefault_AndCliProviderFlagSelectsExplicitly()
    {
        Assert.DoesNotContain("llm-deepseek", ShippedBundles.SdkMinimalBundleYaml, StringComparison.Ordinal);
        Assert.DoesNotContain("deepseek-official", ShippedBundles.SdkMinimalBundleYaml, StringComparison.Ordinal);
        Assert.DoesNotContain("llm-deepseek", ShippedBundles.BaseBundleYaml, StringComparison.Ordinal);
        Assert.DoesNotContain("deepseek-official", ShippedBundles.BaseBundleYaml, StringComparison.Ordinal);
        Assert.DoesNotContain("deepseek-official", ShippedBundles.AcpAppBundleYaml, StringComparison.Ordinal);

        var parsedOpenAi = CliArgs.Parse(["--profile", "sdk", "--provider", "openai", "--dump-config"]);
        Assert.Equal("openai", parsedOpenAi.Provider);

        var parsedAnthropic = CliArgs.Parse(["--profile", "sdk", "--provider", "anthropic", "--dump-config"]);
        Assert.Equal("anthropic", parsedAnthropic.Provider);

        var parsedDeepSeek = CliArgs.Parse(["--profile", "sdk", "--provider", "deepseek", "--dump-config"]);
        Assert.Equal("deepseek", parsedDeepSeek.Provider);

        var catalog = DefaultPluginCatalog.Create();
        Assert.NotNull(catalog.Resolve("@dsh/llm-openai-compatible"));
        Assert.NotNull(catalog.Resolve("@dsh/llm-anthropic-compatible"));
        Assert.NotNull(catalog.Resolve("@dsh/llm-deepseek-api-key"));
    }

    [Fact]
    public async Task BothAdapters_HandleNullUsageFieldsGracefully()
    {
        const string anthropicSse = """
            event: message_start
            data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":null,"cache_read_input_tokens":null,"cache_creation_input_tokens":null}}}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"OK"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":0}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1,"cache_read_input_tokens":null}}

            event: message_stop
            data: {"type":"message_stop"}


            """;
        using var anHandler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(anthropicSse, Encoding.UTF8, "text/event-stream")
        }));
        using var anHttp = new HttpClient(anHandler);
        using var anAdapter = new AnthropicCompatibleAdapter(new AnthropicCompatibleConfig(BaseUrl: "http://127.0.0.1:9"), anHttp);
        var opts = new GenerateOptions("anthropic", "m", [new UserMessage("u1", [new TextBlock("hi")], new UserMessageSource("user"))]);
        var anChunks = new List<StreamChunk>();
        await foreach (var c in anAdapter.StreamAsync(opts)) anChunks.Add(c);
        Assert.Equal(new TokenUsage(5, 1), Assert.Single(anChunks.OfType<UsageChunk>()).Usage);

        const string openAiSse = """
            data: {"id":"1","choices":[{"index":0,"delta":{"content":"OK"},"finish_reason":"stop"}]}

            data: {"id":"1","choices":[],"usage":{"prompt_tokens":5,"completion_tokens":null,"prompt_tokens_details":{"cached_tokens":null}}}

            data: [DONE]


            """;
        using var oaHandler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(openAiSse, Encoding.UTF8, "text/event-stream")
        }));
        using var oaHttp = new HttpClient(oaHandler);
        using var oaAdapter = new OpenAiCompatibleAdapter(new OpenAiCompatibleConfig(BaseUrl: "http://127.0.0.1:9"), oaHttp);
        var oaChunks = new List<StreamChunk>();
        await foreach (var c in oaAdapter.StreamAsync(opts)) oaChunks.Add(c);
        Assert.Equal(new TokenUsage(5, 0), Assert.Single(oaChunks.OfType<UsageChunk>()).Usage);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
