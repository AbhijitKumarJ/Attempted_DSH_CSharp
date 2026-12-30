using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Llm.Core;

namespace Dsh.Core.Tools;

public static class ToolErrorCodes
{
    public const string NotFound = "TOOL_NOT_FOUND";
    public const string InvalidArguments = "TOOL_INVALID_ARGUMENTS";
    public const string InvalidOutput = "TOOL_INVALID_OUTPUT";
    public const string Denied = "TOOL_DENIED";
    public const string Aborted = "TOOL_ABORTED";
    public const string AbortedBeforeDispatch = "TOOL_ABORTED_BEFORE_DISPATCH";
    public const string ExecutionFailed = "TOOL_EXECUTION_FAILED";
    public const string NoExecutor = "TOOL_NO_EXECUTOR";
    public const string ApprovalRejected = "APPROVAL_REJECTED";
    public const string ApprovalCancelled = "APPROVAL_CANCELLED";
    public const string ApprovalUnavailable = "APPROVAL_UNAVAILABLE";
}

public sealed record ToolResolveContext(
    object? ScopeKey = null,
    object? Agent = null,
    string? Provider = null,
    string? Model = null,
    CancellationToken CancellationToken = default);

public delegate ValueTask<bool> ToolWhenPredicate(ToolResolveContext context);

public sealed record ToolRegistrationOptions(
    ToolWhenPredicate? When = null);

public sealed class ToolRunContext(
    string callId,
    string toolName,
    object? scopeKey,
    object? agent,
    CancellationToken cancellationToken)
{
    private readonly List<UserMessage> _additionalContexts = [];

    public string CallId { get; } = callId;
    public string ToolName { get; } = toolName;
    public object? ScopeKey { get; } = scopeKey;
    public object? Agent { get; } = agent;
    public CancellationToken CancellationToken { get; private set; } = cancellationToken;
    public bool TurnConcluded { get; private set; }
    public IReadOnlyList<UserMessage> AdditionalContexts => _additionalContexts;

    public void AddContext(UserMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        _additionalContexts.Add(message);
    }

    public void ConcludeTurn() => TurnConcluded = true;

    internal IDisposable ScopeCancellationToken(CancellationToken scopedToken)
    {
        var previous = CancellationToken;
        CancellationToken = scopedToken;
        return new CancellationScope(this, previous);
    }

    private sealed class CancellationScope(ToolRunContext owner, CancellationToken previous) : IDisposable
    {
        public void Dispose() => owner.CancellationToken = previous;
    }
}

public interface IToolDefinition
{
    string Name { get; }
    string Description { get; }
    JsonElement ParameterSchema { get; }
    JsonElement OutputSchema { get; }
    bool DeferLoading { get; }
    int? TimeoutMs { get; }

    /// <summary>Pure synchronous classifier; defaults to false (fail-closed exclusive barrier).</summary>
    bool IsConcurrencySafe(JsonElement arguments);

    ValueTask<ToolInvokeOutcome> InvokeRawAsync(JsonElement arguments, ToolRunContext runContext);
}

public sealed record ToolInvokeOutcome(
    JsonElement CanonicalOutput,
    IReadOnlyList<ContentBlock> RenderedContent,
    JsonElement? PresentationMeta = null);

public sealed class TypedToolDefinition<TArgs, TOutput> : IToolDefinition
{
    private static readonly JsonSchemaExporterOptions ExporterOptions = new()
    {
        TreatNullObliviousAsNonNullable = true,
        TransformSchemaNode = static (context, schema) =>
        {
            var desc = context.PropertyInfo?.AttributeProvider?
                .GetCustomAttributes(typeof(DescriptionAttribute), inherit: false)
                .OfType<DescriptionAttribute>()
                .FirstOrDefault()?.Description;
            if (!string.IsNullOrWhiteSpace(desc) && schema is JsonObject obj)
                obj["description"] = desc;
            return schema;
        }
    };

    private readonly Func<TArgs, ToolRunContext, ValueTask<TOutput>> _execute;
    private readonly Func<TArgs, TOutput, IReadOnlyList<ContentBlock>> _render;
    private readonly Func<TArgs, bool>? _isConcurrencySafe;
    private readonly Func<TArgs, TOutput, object?>? _presentationMeta;

    public string Name { get; }
    public string Description { get; }
    public JsonElement ParameterSchema { get; }
    public JsonElement OutputSchema { get; }
    public bool DeferLoading { get; }
    public int? TimeoutMs { get; }

    public TypedToolDefinition(
        string name,
        string description,
        Func<TArgs, ToolRunContext, ValueTask<TOutput>> execute,
        Func<TArgs, TOutput, IReadOnlyList<ContentBlock>> render,
        Func<TArgs, bool>? isConcurrencySafe = null,
        Func<TArgs, TOutput, object?>? presentationMeta = null,
        bool deferLoading = false,
        int? timeoutMs = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(execute);
        ArgumentNullException.ThrowIfNull(render);

        Name = name;
        Description = description;
        _execute = execute;
        _render = render;
        _isConcurrencySafe = isConcurrencySafe;
        _presentationMeta = presentationMeta;
        DeferLoading = deferLoading;
        TimeoutMs = timeoutMs;
        ParameterSchema = ExportSchema(typeof(TArgs));
        OutputSchema = ExportSchema(typeof(TOutput));
    }

    public bool IsConcurrencySafe(JsonElement arguments)
    {
        if (_isConcurrencySafe is null || arguments.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return false;
        try
        {
            var args = LosslessJson.Deserialize<TArgs>(arguments);
            return args is not null && _isConcurrencySafe(args);
        }
        catch
        {
            return false; // Fail-closed on malformed arguments.
        }
    }

    public async ValueTask<ToolInvokeOutcome> InvokeRawAsync(JsonElement arguments, ToolRunContext runContext)
    {
        ArgumentNullException.ThrowIfNull(runContext);

        if (arguments.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            throw new HarnessException($"Tool '{Name}' received null arguments.", ToolErrorCodes.InvalidArguments);

        TArgs typedArgs;
        try
        {
            typedArgs = LosslessJson.Deserialize<TArgs>(arguments);
        }
        catch (JsonException ex)
        {
            throw new HarnessException($"Invalid arguments for tool '{Name}': {ex.Message}", ToolErrorCodes.InvalidArguments, ex);
        }

        var output = await _execute(typedArgs, runContext).ConfigureAwait(false);
        if (output is null)
            throw new HarnessException($"Tool '{Name}' returned null output.", ToolErrorCodes.InvalidOutput);

        // Canonical output must be losslessly JSON-serializable.
        var canonical = LosslessJson.Snapshot(output, $"tool:{Name}:output");
        var rendered = _render(typedArgs, output);
        var metaObj = _presentationMeta?.Invoke(typedArgs, output);
        var meta = metaObj is null ? (JsonElement?)null : LosslessJson.Snapshot(metaObj, $"tool:{Name}:meta");

        return new ToolInvokeOutcome(canonical, rendered, meta);
    }

    private static JsonElement ExportSchema(Type type)
    {
        var node = LosslessJson.Options.GetJsonSchemaAsNode(type, ExporterOptions);
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
    }
}

public static class ToolBuilder
{
    public static TypedToolDefinition<TArgs, TOutput> DefineTool<TArgs, TOutput>(
        string name,
        string description,
        Func<TArgs, ToolRunContext, ValueTask<TOutput>> execute,
        Func<TArgs, TOutput, IReadOnlyList<ContentBlock>> render,
        Func<TArgs, bool>? isConcurrencySafe = null,
        Func<TArgs, TOutput, object?>? presentationMeta = null,
        bool deferLoading = false,
        int? timeoutMs = null) =>
        new(name, description, execute, render, isConcurrencySafe, presentationMeta, deferLoading, timeoutMs);
}

// --- Pipeline Decision & Result Vocabulary ---

public sealed record ToolExecutionRequest(
    string CallId,
    string Name,
    JsonElement Arguments,
    IToolDefinition Tool,
    ToolRunContext RunContext);

public abstract record PreToolDecision
{
    public sealed record Allow : PreToolDecision;
    public sealed record Deny(string Reason, string Code = ToolErrorCodes.Denied) : PreToolDecision;
    public sealed record RewriteArguments(JsonElement UpdatedArguments) : PreToolDecision;
    public sealed record Ask(string? Reason = null, string? DisplayReason = null) : PreToolDecision;

    public static readonly Allow Allowed = new();
}

public enum ApprovalOutcome
{
    AllowedOnce,
    Rejected,
    Cancelled,
    Unavailable
}

public sealed record ApprovalRequest(
    object Agent,
    string ToolName,
    string? CallId,
    string? Reason = null,
    string? DisplayReason = null,
    JsonElement? Detail = null,
    CancellationToken CancellationToken = default);

public interface IApprovalService
{
    ValueTask<ApprovalOutcome> RequestAsync(ApprovalRequest request);
}

public static class ApprovalKeys
{
    public static readonly ServiceKey<IApprovalService> Approval = new("approval");
}

public sealed record ToolErrorInfo(string Name, string Code, string Message);

public sealed record ToolExecutionResult(
    string CallId,
    string ToolName,
    IReadOnlyList<ContentBlock> Content,
    bool IsError,
    JsonElement? CanonicalOutput = null,
    JsonElement? PresentationMeta = null,
    ToolErrorInfo? Error = null,
    IReadOnlyList<UserMessage>? AdditionalContexts = null,
    bool TurnConcluded = false);

public sealed record PostToolContext(
    ToolExecutionRequest Request,
    ToolExecutionResult Result);

public sealed record ToolBatchInput(
    IReadOnlyList<ToolCallBlock> Calls,
    ResolvedToolSet? ResolvedTools = null,
    object? ScopeKey = null,
    object? Agent = null,
    int? MaxParallelToolCalls = null,
    CancellationToken CancellationToken = default);

public sealed record ToolBatchResult(
    IReadOnlyList<ToolExecutionResult> Results,
    IReadOnlyList<UserMessage> AdditionalContexts,
    bool TurnConcluded);

/// <summary>Monotonic guard: returns null to allow, or a Deny decision to block permanently.</summary>
public delegate ValueTask<PreToolDecision.Deny?> ToolGuardDelegate(ToolExecutionRequest request);

public sealed class ResolvedToolSet
{
    private readonly Dictionary<string, IToolDefinition> _byName;
    private readonly List<IToolDefinition> _ordered;

    public IReadOnlyList<IToolDefinition> Tools => _ordered;

    public ResolvedToolSet(IEnumerable<IToolDefinition> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        _ordered = [.. tools];
        _byName = new Dictionary<string, IToolDefinition>(StringComparer.Ordinal);
        foreach (var t in _ordered)
            _byName[t.Name] = t;
    }

    public IToolDefinition? Get(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _byName.TryGetValue(name, out var t) ? t : null;
    }

    /// <summary>Strict allowlist projection for wire model schemas — host callbacks never leak.</summary>
    public IReadOnlyList<ToolSchema> ToSchemas() =>
        _ordered.Select(t => new ToolSchema(t.Name, t.Description, t.ParameterSchema, t.DeferLoading)).ToList();
}

public interface IToolExecutor
{
    string Name { get; }
    IReadOnlyList<PromptSection> GetPromptSections(ResolvedToolSet resolved) => [];
    IReadOnlyList<ToolSchema> GetWireSchemas(ResolvedToolSet resolved) => resolved.ToSchemas();
    ValueTask<ToolBatchResult> ExecuteBatchAsync(ToolBatchInput input, ResolvedToolSet resolved, ToolPipeline pipeline);
}
