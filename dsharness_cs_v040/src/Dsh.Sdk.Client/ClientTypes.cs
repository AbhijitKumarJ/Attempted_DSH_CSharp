using System.IO.Pipelines;
using System.Text.Json;
using Dsh.Core.Session;
using Dsh.Sdk.Protocol;

namespace Dsh.Sdk.Client;

public sealed record HarnessNotification(string Method, JsonElement? Params);

public delegate bool NotificationFilter(HarnessNotification notification);
public delegate Task<string> ApprovalHandler(ApprovalRequestParams request, CancellationToken ct);
public delegate Task<SdkUserQuestionResult> UserQuestionHandler(SdkUserQuestionRequest request, CancellationToken ct);

public sealed record HarnessClientOptions(
    string? ExecutablePath = null,
    IReadOnlyList<string>? LaunchArguments = null,
    string Profile = "sdk",
    IReadOnlyList<string>? Patches = null,
    string? DshHome = null,
    string? ProcessCwd = null,
    IReadOnlyDictionary<string, string?>? Environment = null,
    int InitializeTimeoutMs = 10_000,
    int? RequestTimeoutMs = null,
    int ShutdownTimeoutMs = 1_000,
    int DisposeEofGraceMs = 6_000,
    int DisposeGraceMs = 3_000,
    ApprovalHandler? OnApprovalRequest = null,
    UserQuestionHandler? OnUserQuestion = null,
    // In-process pipe overrides for unit/integration testing without spawning a subprocess.
    PipeReader? CustomPipeReader = null,
    PipeWriter? CustomPipeWriter = null);

public sealed record DeepSeekHarnessOptions(
    string? Cwd = null,
    string Provider = "",
    string Model = "",
    string? ReasoningEffort = null,
    int? MaxTokens = null,
    bool? ApprovalRequests = null,
    HarnessClientOptions? ClientOptions = null);

public sealed record RunResult(
    string SessionId,
    string MessageId,
    string FinalText,
    TurnEndReason? TurnEndReason,
    IReadOnlyList<SessionEvent> Events);

// --- Typed Client Failure Classes ---

public sealed class RequestTimeoutError(string method, int timeoutMs, string stderrTail)
    : TimeoutException($"SDK request '{method}' timed out after {timeoutMs}ms.{(string.IsNullOrEmpty(stderrTail) ? "" : $"\nstderr:\n{stderrTail}")}")
{
    public string Method { get; } = method;
    public int TimeoutMs { get; } = timeoutMs;
    public string StderrTail { get; } = stderrTail;
}

public sealed class SdkProtocolError(string message) : Exception(message);

public sealed class TransportClosedError(string message, int? exitCode, string stderrTail, Exception? inner = null)
    : Exception($"{message} (exitCode={exitCode?.ToString() ?? "null"}){(string.IsNullOrEmpty(stderrTail) ? "" : $"\nstderr:\n{stderrTail}")}", inner)
{
    public int? ExitCode { get; } = exitCode;
    public string StderrTail { get; } = stderrTail;
}
