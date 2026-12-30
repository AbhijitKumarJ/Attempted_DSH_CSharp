using Dsh.Llm.Core;

namespace Dsh.Core.SystemPrompt;

public sealed record PromptSection(
    string Id,
    string Content,
    int Priority = 0,
    bool Interpolate = true);

public sealed record ContextSection(
    string Id,
    string Content,
    int Priority = 0,
    bool Required = false,
    bool Interpolate = true);

public sealed record ToolProviderResult(
    IReadOnlyList<ToolSchema> Schemas,
    IReadOnlyList<PromptSection> Sections);

public sealed record SystemPromptConfig(
    bool IncludeHarnessIdentity = true,
    bool IncludeRuntimeContext = true,
    string? PersonaPrefix = null,
    string? PersonaSuffix = null);

public sealed record AssembleRequest(
    object? ScopeKey = null,
    object? Agent = null,
    string? Provider = null,
    string? Model = null,
    CancellationToken CancellationToken = default);

public sealed record PromptAssembly(
    string? HarnessIdentity,
    string? PersonaPrefix,
    string? PersonaSuffix,
    IReadOnlyDictionary<string, string> Variables,
    IReadOnlyList<PromptSection> Sections,
    IReadOnlyList<ContextSection> ContextSections,
    IReadOnlyList<ToolSchema> Tools);

public delegate ValueTask<ToolProviderResult> ToolProviderDelegate(AssembleRequest request);
