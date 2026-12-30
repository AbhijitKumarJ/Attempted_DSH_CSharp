using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Sandbox.Policy;

namespace Dsh.Ptc.Runtime;

public static class PtcRuntimeKeys
{
    public static readonly ServiceKey<IPtcRuntime> PtcRuntime = new("ptcRuntime");
}

public enum PtcProgramFormat
{
    FunctionBody,
    Repl,
    Script
}

public sealed record PtcTimeoutCapabilities(int DefaultMs, int MaxMs);

public sealed record PtcErrorClassSpec(string Name, string MemberNameProperty);

public delegate ValueTask<JsonElement> PtcBindingFunction(
    JsonElement arguments,
    CancellationToken cancellationToken);

public sealed record PtcBindingNamespace(
    string Name,
    PtcErrorClassSpec ErrorClass,
    IReadOnlyDictionary<string, PtcBindingFunction> Functions);

public sealed record PtcRunRequest(
    string Program,
    IReadOnlyList<PtcBindingNamespace> Bindings,
    string? Cwd = null,
    int? TimeoutMs = null,
    bool NoDeadline = false,
    object? StateOwner = null,
    SandboxExecutionPolicy? SandboxPolicy = null,
    CancellationToken CancellationToken = default);

public sealed record PtcRunSpec(
    string Program,
    IReadOnlyList<PtcBindingNamespace> Bindings,
    string Cwd,
    int? TimeoutMs,
    object? StateOwner = null,
    SandboxExecutionPolicy? SandboxPolicy = null,
    CancellationToken CancellationToken = default);

public sealed record PtcRunSandbox(string Mode, bool Denied, string? Enforcement = null);

public enum PtcRunFailureKind
{
    Abort,
    Timeout,
    Program,
    Substrate
}

public sealed record PtcRunFailure(
    PtcRunFailureKind Kind,
    string Message,
    string? Diagnostic = null);

public sealed record PtcRunResult(
    IReadOnlyList<string> Logs,
    JsonElement? Value = null,
    PtcRunSandbox? Sandbox = null,
    PtcRunFailure? Error = null);

/// <summary>
/// Capability seam separating PTC orchestration from concrete execution substrates
/// (Node subprocess, Python worker, or in-process test fake).
/// </summary>
public interface IPtcRuntime : IAsyncDisposable
{
    /// <summary>Target SDK language (e.g. "typescript" or "python").</summary>
    string Language { get; }

    /// <summary>Substrate descriptor (e.g. "node-subprocess", "fake").</summary>
    string Isolation { get; }

    PtcProgramFormat ProgramFormat { get; }

    /// <summary>Non-null when per-call timeoutMs overrides are supported.</summary>
    PtcTimeoutCapabilities? Timeout { get; }

    /// <summary>Non-null when the runtime enforces file-policy sandboxing.</summary>
    string? SandboxModeCapability { get; }

    /// <summary>Optional runtime-specific syntax/state instructions appended to run_code schema.</summary>
    string? ExecutionInstructions { get; }

    /// <summary>Validate options and apply provider defaults before execution.</summary>
    PtcRunSpec Resolve(PtcRunRequest request);

    /// <summary>Execute a resolved program spec; failures are returned in <see cref="PtcRunResult.Error"/>.</summary>
    ValueTask<PtcRunResult> RunAsync(PtcRunSpec spec);

    /// <summary>Release retained in-memory state for a state owner (no-op for stateless runtimes).</summary>
    ValueTask ReleaseAsync(object stateOwner) => ValueTask.CompletedTask;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(PtcRunSandbox))]
[JsonSerializable(typeof(PtcRunFailure))]
[JsonSerializable(typeof(PtcRunResult))]
public sealed partial class PtcRuntimeJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
