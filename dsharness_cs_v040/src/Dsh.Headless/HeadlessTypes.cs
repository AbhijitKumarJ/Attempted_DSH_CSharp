using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;

namespace Dsh.Headless;

public sealed record HeadlessStartupValues(
    string? Task,
    string? SessionId,
    bool Json,
    string? PermissionMode = null,
    string? ApprovalPolicy = null,
    IReadOnlyList<string>? AdditionalWritableRoots = null);

public sealed record HeadlessRunnerConfig(
    string? Task = null,
    string? SessionId = null,
    bool Json = false,
    string? PermissionMode = null,
    string? ApprovalPolicy = null);

/// <summary>Injectable process I/O and exit hooks provided by Dsh.Cli or test harnesses.</summary>
public sealed record HeadlessIo(
    TextWriter Stdout,
    TextWriter Stderr,
    Func<CancellationToken, Task<string>> ReadStdinAsync,
    Func<bool> StdinIsTty,
    Action<int> Exit);

/// <summary>Optional session-query seam required for --session-id adoption.</summary>
public interface ISessionQueryService
{
    Task<SessionObservation> ObserveSessionAsync(string sessionId, CancellationToken ct = default);
}

public sealed record SessionObservation(
    SessionHeader Header,
    IReadOnlyList<SessionEvent> Events) : IDisposable
{
    public void Dispose() { }
}

public sealed class SessionQueryException(string code, string message) : Exception(message)
{
    public const string SessionNotFound = "SESSION_QUERY_SESSION_NOT_FOUND";
    public string Code { get; } = code;
}

public interface IWorkspacePathResolver
{
    Task<string> ResolveCurrentDirectoryAsync(CancellationToken ct = default);
}

public interface IAgentDefaultModelService
{
    ModelSelection CurrentSelection();
}

public interface IPermissionPresetService
{
    bool Exists(string preset);
    void Set(Session session, string preset);
}

public interface IApprovalPolicyService
{
    string? OverrideOf(Session session);
    void Set(Session session, string policy);
}

public interface ISubagentTreeBarrier
{
    Task<bool> WaitForTreeWorkAsync(IAgent parent, CancellationToken ct = default);
}

public interface ISandboxPolicyInspector
{
    IReadOnlyList<string> AdditionalWritableRoots { get; }
}

public static class HeadlessKeys
{
    public static readonly ServiceKey<HeadlessStartupValues> Startup = new("headlessStartup");
    public static readonly ServiceKey<HeadlessIo> Io = new("headlessIo");
    public static readonly ServiceKey<Action<int>> AppExit = new("appExit");
    public static readonly ServiceKey<IReadOnlyList<string>> CmdlineArgs = new("cmdlineArgs");
    public static readonly ServiceKey<Func<Task>> LoaderAwait = new("loaderAwait");

    public static readonly ServiceKey<ISessionQueryService> SessionQuery = new("sessionQuery");
    public static readonly ServiceKey<object> SessionPersistence = new("sessionPersistence");
    public static readonly ServiceKey<IWorkspacePathResolver> WorkspacePath = new("headlessWorkspacePath");
    public static readonly ServiceKey<IAgentDefaultModelService> AgentDefaultModel = new("agentDefaultModel");
    public static readonly ServiceKey<IPermissionPresetService> PermissionPresets = new("permissionPresets");
    public static readonly ServiceKey<IApprovalPolicyService> ApprovalPolicy = new("approvalPolicy");
    public static readonly ServiceKey<ISubagentTreeBarrier> SubagentBarrier = new("headlessSubagentBarrier");
    public static readonly ServiceKey<ISandboxPolicyInspector> SandboxPolicy = new("headlessSandboxPolicy");
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(HeadlessJsonErrorEvent))]
[JsonSerializable(typeof(HeadlessJsonSessionEvent))]
[JsonSerializable(typeof(HeadlessJsonFinalEvent))]
[JsonSerializable(typeof(HeadlessJsonTruncatedFallback))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
public sealed partial class HeadlessJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}

public sealed record HeadlessJsonErrorEvent(string Type, string Message);
public sealed record HeadlessJsonSessionEvent(string Type, string SessionId, string Cwd);
public sealed record HeadlessJsonFinalEvent(string Type, string SessionId, TurnEndReason? Reason, string Text);
public sealed record HeadlessJsonTruncatedFallback(string Type, bool Truncated);
