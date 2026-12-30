using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Ptc.Runtime;

namespace Dsh.Core.ToolExecutor.Ptc;

public static class PtcConstants
{
    public const string RunCodeToolName = "run_code";
    public const string MessageSourceKind = "ptc-mode";
    public const int PtcOnlySectionPriority = 800;
    public const int ToolsSdkSectionPriority = 5000;
}

public static class PtcErrorCodes
{
    public const string CodeRunFailed = "CODE_RUN_FAILED";
    public const string CodeResetFailed = "CODE_RESET_FAILED";
}

public static class PtcEventTypes
{
    public const string DispatchStart = "tool/ptc-dispatch-start";
    public const string DispatchSettled = "tool/ptc-dispatch";
}

public static class PtcKeys
{
    /// <summary>
    /// Waterfall allowing policy/spill plugins to reshape the durable log copy of a settled
    /// PTC sub-dispatch without altering the canonical JSON value returned to the program.
    /// </summary>
    public static readonly EventKey<PtcDispatchLogContext, IReadOnlyList<ContentBlock>> DispatchLog =
        new("tools/ptc-dispatch-log");
}

public sealed record PtcExecutorConfig(
    int MaxSubCallsPerMinute = 1024,
    int MaxParallelSubCalls = 10)
{
    public void Validate()
    {
        if (MaxSubCallsPerMinute < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxSubCallsPerMinute), "Must be a positive integer.");
        if (MaxParallelSubCalls < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxParallelSubCalls), "Must be a positive integer.");
    }
}

public sealed class ToolCallLimitExceededException(int limit, int callNumber, int callsPerMinute)
    : HarnessException(
        $"run_code exceeded its limit of {limit} tool calls ({callsPerMinute} per minute of its timeout); " +
        $"call {callNumber} was not dispatched. The run_code program may contain an infinite loop. " +
        "Check loop termination or split the work into smaller run_code calls.",
        PtcErrorCodes.CodeRunFailed)
{
    public int Limit { get; } = limit;
    public int CallNumber { get; } = callNumber;
    public int CallsPerMinute { get; } = callsPerMinute;
}

public sealed record PtcDispatchLogContext(
    string ParentCallId,
    string SubCallId,
    string ToolName,
    object? Agent,
    bool IsError,
    IReadOnlyList<ContentBlock> Content);

public sealed record PtcDispatchStartEventData(
    string ParentCallId,
    string SubCallId,
    string Name,
    JsonElement Arguments);

public sealed record PtcDispatchErrorData(
    string Name,
    string Code,
    string? Reason = null);

public sealed record PtcDispatchEventData(
    string ParentCallId,
    string SubCallId,
    string Name,
    JsonElement Arguments,
    bool IsError,
    IReadOnlyList<ContentBlock> Content,
    JsonElement? Meta = null,
    PtcDispatchErrorData? Error = null);

public sealed record RunCodeArgs(
    [property: Description("The program to execute against the declared tools SDK.")]
    string Code,
    [property: Description("A short human-readable summary of what this program does.")]
    string Description,
    [property: Description("Optional timeout override in milliseconds (when supported by the active PTC runtime).")]
    int? TimeoutMs = null,
    [property: Description("Optional strictly-wider sandbox escalation target: 'workspace-write' or 'danger-full-access'.")]
    [property: JsonPropertyName("sandbox_permissions")]
    string? SandboxPermissions = null,
    [property: Description("Required non-empty justification in the user's language when requesting wider sandbox_permissions.")]
    string? Justification = null);

public sealed record RunCodeOutput(
    IReadOnlyList<string> Logs,
    JsonElement? Result = null,
    PtcRunSandbox? Sandbox = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(RunCodeArgs))]
[JsonSerializable(typeof(RunCodeOutput))]
[JsonSerializable(typeof(PtcDispatchStartEventData))]
[JsonSerializable(typeof(PtcDispatchEventData))]
[JsonSerializable(typeof(PtcDispatchErrorData))]
public sealed partial class PtcExecutorJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
