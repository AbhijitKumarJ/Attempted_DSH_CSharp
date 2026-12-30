using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dsh.Llm.Core;

public static class LlmFailureCodes
{
    public const string Auth = "AUTH";
    public const string Quota = "QUOTA";
    public const string RateLimit = "RATE_LIMIT";
    public const string ContextWindowExceeded = "CONTEXT_WINDOW_EXCEEDED";
    public const string ImageOffloadRequired = "IMAGE_OFFLOAD_REQUIRED";
    public const string InvalidRequest = "INVALID_REQUEST";
    public const string Server = "SERVER";
    public const string Timeout = "TIMEOUT";
    public const string Transport = "TRANSPORT";
    public const string Aborted = "ABORTED";
    public const string EmptyResponse = "EMPTY_RESPONSE";
    public const string ContentRefused = "CONTENT_REFUSED";
    public const string StreamClosed = "STREAM_CLOSED";
    public const string MalformedResponse = "MALFORMED_RESPONSE";
    public const string DuplicateAdapter = "DUPLICATE_ADAPTER";
    public const string UnknownProvider = "UNKNOWN_PROVIDER";
    public const string InvalidPreparedCall = "INVALID_PREPARED_CALL";
}

public sealed record LlmFailure(
    string Code,
    string Message,
    bool Retryable = false,
    int? HttpStatus = null,
    int? RetryAfterMs = null,
    string? ProviderRequestId = null,
    int? OffloadImages = null);

public sealed class LlmException(LlmFailure failure, Exception? inner = null)
    : HarnessException(failure.Message, failure.Code, inner)
{
    public LlmFailure Failure { get; } = failure;
}

public sealed record ReplayEnvelope(
    JsonElement? Response = null,
    IReadOnlyList<JsonElement?>? Blocks = null);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(StopFinish), "stop")]
[JsonDerivedType(typeof(MaxTokensFinish), "max-tokens")]
[JsonDerivedType(typeof(ToolCallsFinish), "tool-calls")]
[JsonDerivedType(typeof(ErrorFinish), "error")]
[JsonDerivedType(typeof(AbortedFinish), "aborted")]
public abstract record FinishReason;

public sealed record StopFinish : FinishReason;
public sealed record MaxTokensFinish : FinishReason;
public sealed record ToolCallsFinish : FinishReason;
public sealed record ErrorFinish(LlmFailure Failure) : FinishReason;
public sealed record AbortedFinish(LlmFailure Failure) : FinishReason;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(BlockStartChunk), "block-start")]
[JsonDerivedType(typeof(TextDeltaChunk), "text-delta")]
[JsonDerivedType(typeof(ReasoningDeltaChunk), "reasoning-delta")]
[JsonDerivedType(typeof(ToolCallDeltaChunk), "tool-call-delta")]
[JsonDerivedType(typeof(BlockEndChunk), "block-end")]
[JsonDerivedType(typeof(UsageChunk), "usage")]
[JsonDerivedType(typeof(FinishChunk), "finish")]
public abstract record StreamChunk;

public sealed record BlockStartChunk(int Index, string BlockType) : StreamChunk;
public sealed record TextDeltaChunk(int Index, string Text) : StreamChunk;
public sealed record ReasoningDeltaChunk(int Index, string Text) : StreamChunk;
public sealed record ToolCallDeltaChunk(int Index, string Id, string? Name, string ArgumentsDelta) : StreamChunk;
public sealed record BlockEndChunk(int Index, ContentBlock Block) : StreamChunk;
public sealed record UsageChunk(TokenUsage Usage) : StreamChunk;
public sealed record FinishChunk(FinishReason Reason, ReplayEnvelope? ReplayState = null) : StreamChunk;

public enum SystemPromptUpdateMode { ReplaceHead, InHistory }
public enum ToolUpdateMode { None, AdditionOnly, InHistory }

public sealed record ResolvedModelInfo(
    string Model,
    int? ContextWindow = null,
    int? DefaultMaxTokens = null,
    IReadOnlySet<string>? InputModalities = null,
    SystemPromptUpdateMode SystemPromptUpdate = SystemPromptUpdateMode.ReplaceHead,
    ToolUpdateMode ToolUpdate = ToolUpdateMode.None,
    IReadOnlyList<string>? SupportedReasoningEfforts = null,
    string? DefaultReasoningEffort = null)
{
    public bool SupportsImages => InputModalities?.Contains("image") ?? false;
}

public sealed record RetryPolicy(
    string Mode = "normal",
    int MaxRetries = 5,
    int BaseDelayMs = 500,
    int MaxDelayMs = 10_000);

public sealed record GenerateOptions(
    string Provider,
    string Model,
    IReadOnlyList<Message> Messages,
    IReadOnlyList<ToolSchema>? Tools = null,
    int? MaxTokens = null,
    string? ReasoningEffort = null,
    IReadOnlyList<string>? StopSequences = null,
    string? SessionId = null,
    string? Purpose = null,
    bool IsAgentLoopRequest = false,
    CancellationToken CancellationToken = default);
