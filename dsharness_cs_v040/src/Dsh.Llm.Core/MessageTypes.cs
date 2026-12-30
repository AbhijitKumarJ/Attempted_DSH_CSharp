using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dsh.Llm.Core;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TextBlock), "text")]
[JsonDerivedType(typeof(ReasoningBlock), "reasoning")]
[JsonDerivedType(typeof(ToolCallBlock), "tool-call")]
[JsonDerivedType(typeof(ImageBlock), "image")]
[JsonDerivedType(typeof(FileBlock), "file")]
public abstract record ContentBlock;

public sealed record TextBlock(string Text) : ContentBlock;
public sealed record ReasoningBlock(string Text, string? Signature = null) : ContentBlock;
public sealed record ToolCallBlock(string Id, string Name, string ArgumentsJson) : ContentBlock;
public sealed record ImageBlock(string AttachmentId, string MediaType, bool Offloaded = false) : ContentBlock;
public sealed record FileBlock(string AttachmentId, string FileName, string MediaType) : ContentBlock;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "role")]
[JsonDerivedType(typeof(SystemMessage), "system")]
[JsonDerivedType(typeof(DeveloperMessage), "developer")]
[JsonDerivedType(typeof(UserMessage), "user")]
[JsonDerivedType(typeof(AssistantMessage), "assistant")]
[JsonDerivedType(typeof(ToolResultMessage), "tool")]
public abstract record Message(string Id);

public sealed record SystemMessage(string Id, IReadOnlyList<ContentBlock> Content) : Message(Id);
public sealed record DeveloperMessage(string Id, IReadOnlyList<ContentBlock> Content) : Message(Id);

public sealed record UserMessageSource(string Kind, string? Label = null);
public sealed record UserMessage(string Id, IReadOnlyList<ContentBlock> Content, UserMessageSource Source) : Message(Id);

public sealed record TokenUsage(int InputTokens, int OutputTokens, int CacheReadTokens = 0, int CacheWriteTokens = 0);

public sealed record AssistantMessage(
    string Id,
    IReadOnlyList<ContentBlock> Content,
    bool Interrupted = false,
    TokenUsage? Usage = null) : Message(Id);

public sealed record ToolResultSource(string CallId, string ToolName);

public sealed record ToolResultMessage(
    string Id,
    ToolResultSource Source,
    IReadOnlyList<ContentBlock> Content,
    bool IsError = false,
    string? ErrorCode = null) : Message(Id);

public sealed record ToolSchema(
    string Name,
    string Description,
    JsonElement Parameters,
    bool DeferLoading = false);

public sealed record CallConfig(
    string Provider,
    string Model,
    int? MaxTokens = null,
    string? ReasoningEffort = null);
