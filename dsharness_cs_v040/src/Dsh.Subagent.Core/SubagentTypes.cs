using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;

namespace Dsh.Subagent.Core;

public static class SubagentErrorCodes
{
    public const string UnsupportedCapability = "UNSUPPORTED_CAPABILITY";
    public const string ProviderNotFound = "PROVIDER_NOT_FOUND";
    public const string DuplicateProvider = "DUPLICATE_PROVIDER";
    public const string ProviderChanged = "PROVIDER_CHANGED";
    public const string PresetUnavailable = "PRESET_UNAVAILABLE";
    public const string PresetSelectionDisabled = "PRESET_SELECTION_DISABLED";
    public const string PresetNotAllowed = "PRESET_NOT_ALLOWED";
    public const string ModelSelectionDisabled = "MODEL_SELECTION_DISABLED";
    public const string InvalidModelSelectionSettings = "INVALID_MODEL_SELECTION_SETTINGS";
    public const string ModelRouteNotAllowed = "MODEL_ROUTE_NOT_ALLOWED";
    public const string ModelUnavailable = "MODEL_UNAVAILABLE";
    public const string LlmProviderNotFound = "LLM_PROVIDER_NOT_FOUND";
    public const string ModelDoesNotSupportImages = "MODEL_DOES_NOT_SUPPORT_IMAGES";
    public const string MaxDepthExceeded = "MAX_DEPTH_EXCEEDED";
    public const string InvalidDepth = "INVALID_DEPTH";
    public const string InvalidCwd = "INVALID_CWD";
    public const string CapacityExceeded = "CAPACITY_EXCEEDED";
    public const string DuplicateChild = "DUPLICATE_CHILD";
    public const string Draining = "DRAINING";
    public const string Cancelled = "CANCELLED";
    public const string AgentNameNotFound = "AGENT_NAME_NOT_FOUND";
    public const string InvalidAgentName = "INVALID_AGENT_NAME";
    public const string DuplicateAgentName = "DUPLICATE_AGENT_NAME";
    public const string Unauthorized = "UNAUTHORIZED";
    public const string NotResumable = "NOT_RESUMABLE";
    public const string NotContinuable = "NOT_CONTINUABLE";
    public const string ContinuationUnavailable = "CONTINUATION_UNAVAILABLE";
    public const string PersistenceUnavailable = "PERSISTENCE_UNAVAILABLE";
    public const string DeliveryUnavailable = "DELIVERY_UNAVAILABLE";
    public const string InvalidRequest = "INVALID_REQUEST";
}

public static class SubagentStopReasons
{
    public const string Completed = "completed";
    public const string Aborted = "aborted";
    public const string Error = "error";
    public const string MaxTokens = "max-tokens";
    public const string Refusal = "refusal";
}

public static class SubagentEventTypes
{
    public const string CatalogAdd = "subagent/catalog-add";
}

public static class SubagentConstants
{
    public const string Origin = "subagent";
    public const string RootName = "lead";
    public const string NoticeSourceKind = "subagent-notice";
    public const string MessageSourceKind = "subagent-message";
    public const int MaxDiagnosticBytes = 4096;
}

public sealed class SubagentException(string message, string code, Exception? inner = null)
    : HarnessException(message, code, inner);

[Flags]
public enum SubagentCapabilities
{
    None = 0,
    Continuable = 1 << 0,
    Cwd = 1 << 1,
    AgentOptions = 1 << 2,
    ToolFilter = 1 << 3,
    OutputSchema = 1 << 4,
    AgentPreset = 1 << 5
}

public enum SubagentDeliveryMode
{
    Parent,
    Caller
}

public sealed record ToolRestriction(
    IReadOnlyList<string>? Allow = null,
    IReadOnlyList<string>? Deny = null);

public sealed record SubagentResult(
    IReadOnlyList<ContentBlock> Output,
    string StopReason,
    JsonElement? Structured = null,
    string? Diagnostic = null);

public sealed record SubagentRouteDefaults(string Provider, string Model);

public sealed record SubagentStartRequest(
    IAgent Parent,
    string ProviderName,
    string Task,
    string? Name = null,
    string? Cwd = null,
    int? MaxDepth = null,
    SubagentDeliveryMode Delivery = SubagentDeliveryMode.Parent,
    ToolRestriction? ToolFilter = null,
    string? ProviderOverride = null,
    string? ModelOverride = null,
    string? AgentPreset = null,
    JsonElement? OutputSchema = null,
    string? ReservedChildId = null,
    CancellationToken CancellationToken = default);

public sealed record ResolvedSubagentStartRequest(
    string ChildId,
    IAgent Parent,
    string Task,
    string Cwd,
    int DelegationDepth,
    string? Name = null,
    ToolRestriction? ToolFilter = null,
    string? ProviderOverride = null,
    string? ModelOverride = null,
    string? AgentPreset = null,
    JsonElement? OutputSchema = null,
    CancellationToken CancellationToken = default);

public sealed record ContinuableCreateRequest(
    string SessionId,
    IAgent Parent,
    string Cwd,
    int DelegationDepth,
    CancellationToken CancellationToken = default);

public sealed record ContinuableCreateSpec(
    IReadOnlyList<SessionEvent>? Seed = null,
    bool IsSeeded = false,
    int? InheritedEventCount = null);

public interface ISubagentRun : IAsyncDisposable
{
    Task<SubagentResult> Result { get; }
    void Interrupt();
}

public interface ISubagentProvider
{
    string Name { get; }
    SubagentCapabilities Capabilities { get; }
    bool InheritsParentContext { get; }
    SubagentRouteDefaults? AgentRouteDefaults => null;
    Func<ContinuableCreateRequest, ValueTask<ContinuableCreateSpec>>? PrepareContinuable => null;
    Func<ResolvedSubagentStartRequest, ValueTask<ISubagentRun>>? Start => null;
}

public sealed record SubagentActivation(
    string ChildId,
    string Name,
    string? MessageId,
    Task<SubagentResult> Result,
    Func<ValueTask> DisposeAsync);

public sealed record SubagentMemberNames(string Name, string? CreatorName = null);

public sealed record SubagentCatalogEntry(
    string ChildId,
    string ParentSessionId,
    string Provider,
    string Mode,
    int Depth,
    string? Label = null);

public sealed record SubagentDescendantEntry(
    string ChildId,
    string ParentSessionId,
    string Name,
    string Provider,
    string Mode,
    int Depth,
    bool HasChildren,
    string Activity);

public sealed record SubagentRunInfo(
    string Provider,
    string Id,
    string ParentSessionId,
    string Name,
    bool Local);

public sealed record SubagentRuntimeConfig(
    int DefaultMaxDepth = 2,
    int MaxActiveChildrenPerTree = 16);

public static class SubagentKeys
{
    public static readonly ServiceKey<SubagentRuntime> Subagents = new("subagents");
    public static readonly EventKey<SubagentRunInfo> Start = new("subagent/start");
    public static readonly EventKey<SubagentRunEndInfo> End = new("subagent/end");
    public static readonly EventKey<ISubagentProvider> ProviderAdded = new("subagent/provider-added");
    public static readonly EventKey<string> ProviderRemoved = new("subagent/provider-removed");
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(SubagentCatalogEntry))]
[JsonSerializable(typeof(SubagentDescendantEntry))]
[JsonSerializable(typeof(SubagentRunInfo))]
public sealed partial class SubagentJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}

public sealed class AggregateErrorException(string message, IReadOnlyList<Exception> innerExceptions)
    : AggregateException(message, innerExceptions);
