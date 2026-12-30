using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Core.Agent;

public enum AgentStatus { Idle, Running }
public enum InboxTarget { NextTurn, NextStep }

public sealed record ModelSelection(string Provider, string Model, string? ReasoningEffort = null);

public sealed record AgentOptions(
    string? Provider = null,
    string? Model = null,
    string? ReasoningEffort = null,
    int? MaxTokens = null,
    int? MaxParallelToolCalls = null);

public sealed record CreateAgentOptions(
    string SessionId,
    string Cwd = "/",
    AgentOptions? AgentOptions = null,
    IReadOnlyList<SessionEvent>? Seed = null,
    object? ParentScopeKey = null,
    Action<HarnessContext, IAgent>? Setup = null,
    string? Origin = null,
    string? ParentSession = null,
    int DelegationDepth = 0,
    bool IsSeeded = false,
    int? InheritedEventCount = null,
    string? AgentPreset = null,
    string? ProviderOverride = null,
    string? ModelOverride = null,
    bool ResumeExisting = false);

public sealed record ResumeAgentOptions(
    string ResumeSessionId,
    string Cwd = "/",
    CancellationToken CancellationToken = default);

public sealed record AgentCancelCause(string Kind, string? Reason = null);
public sealed record CancelOptions(bool KeepInbox = false);

public interface IAgentInbox
{
    IReadOnlyList<UserMessage> NextTurn { get; }
    IReadOnlyList<UserMessage> NextStep { get; }
}

public interface IAgent
{
    string Id { get; }
    Session.Session Session { get; }
    HarnessContext Context { get; }
    AgentOptions Options { get; }
    AgentStatus Status { get; }
    IAgentInbox Inbox { get; }

    ModelSelection? CurrentModel();
    void SelectModel(ModelSelection selection);

    void Send(UserMessage message, InboxTarget target, bool wakeup);
    void Followup(UserMessage message);
    void Steer(UserMessage message);
    void Inject(UserMessage message);
    void Cancel(AgentCancelCause cause, CancelOptions? options = null);
    Task<T> RunMaintenanceAsync<T>(Func<CancellationToken, Task<T>> task);
    Task WhenIdleAsync();
}

/// <summary>
/// Capability handle returned only to the creator — bare IAgent never exposes DisposeAsync.
/// </summary>
public sealed class AgentHandle(IAgent agent, Func<ValueTask> dispose) : IAsyncDisposable
{
    public IAgent Agent { get; } = agent;
    public ValueTask DisposeAsync() => dispose();
}

public interface IAgentFactory
{
    Task<AgentHandle> CreateAsync(CreateAgentOptions options, CancellationToken ct = default);

    /// <summary>Reattaches a live agent to an existing detached session.</summary>
    Task<AgentHandle> ResumeAsync(ResumeAgentOptions options, CancellationToken ct = default) =>
        CreateAsync(new CreateAgentOptions(options.ResumeSessionId, options.Cwd, ResumeExisting: true), ct);
}

// --- Live Agent Event Payloads ---

public sealed record PreStepPayload(
    IAgent Agent,
    IReadOnlyList<UserMessage> Messages,
    int Turn,
    int Step,
    ModelSelection ModelSelection,
    CancellationToken CancellationToken);

public abstract record PreStepDecision
{
    public sealed record Reject(string? Reason = null) : PreStepDecision;
    public sealed record Enter(IReadOnlyList<UserMessage> Messages, bool StartsRequestSeries = false) : PreStepDecision;
}

public sealed record RequestErrorPayload(
    IAgent Agent,
    int Turn,
    int Step,
    string Provider,
    LlmFailure Failure,
    RetryPolicy RetryPolicy,
    CancellationToken CancellationToken);

public sealed record RequestErrorAction(string Kind)
{
    public static readonly RequestErrorAction Retry = new("retry");
}

[System.Text.Json.Serialization.JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(AssistantStreamStartFrame), "start")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(AssistantStreamChunkFrame), "chunk")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(AssistantStreamEndFrame), "end")]
public abstract record AssistantStreamFrame(string AttemptId, int Revision);

public sealed record AssistantStreamStartFrame(string AttemptId, int Revision, int Turn, int Step)
    : AssistantStreamFrame(AttemptId, Revision);

public sealed record AssistantStreamChunkFrame(string AttemptId, int Revision, int Index, long Time, StreamChunk Chunk)
    : AssistantStreamFrame(AttemptId, Revision);

public sealed record AssistantStreamEndOutcome(string Kind, string? EventType = null, int? Seq = null);

public sealed record AssistantStreamEndFrame(string AttemptId, int Revision, int Index, AssistantStreamEndOutcome Outcome)
    : AssistantStreamFrame(AttemptId, Revision);

public sealed record AssistantStreamPayload(IAgent Agent, AssistantStreamFrame Frame);
public sealed record AgentDisposedPayload(IAgent Agent);
public sealed record AgentStatusPayload(IAgent Agent, AgentStatus Status);
public sealed record TurnStoppingPayload(IAgent Agent, int Turn, CancellationToken CancellationToken);
public sealed record AgentErrorPayload(IAgent Agent, int Turn, int Step, Exception Error);

public static class AgentKeys
{
    public static readonly ServiceKey<AgentRegistry> Agents = new("agents");

    public static readonly EventKey<IAgent, object?> Created = new("agent/created");
    public static readonly EventKey<AgentDisposedPayload> Disposed = new("agent/disposed");
    public static readonly EventKey<AgentStatusPayload> Status = new("agent/status");
    public static readonly EventKey<PreStepPayload, PreStepDecision> PreStep = new("agent/pre-step");
    public static readonly EventKey<RequestErrorPayload, RequestErrorAction?> RequestError = new("agent/request-error");
    public static readonly EventKey<AssistantStreamPayload> AssistantStream = new("agent/assistant-stream");
    public static readonly EventKey<TurnStoppingPayload, object?> TurnStopping = new("agent/turn-stopping");
    public static readonly EventKey<AgentErrorPayload> Error = new("agent/error");
}
