using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Sandbox.Policy;

public static class SandboxErrorCodes
{
    public const string InvalidRoot = "SANDBOX_INVALID_ROOT";
    public const string EscalationInvalid = "SANDBOX_ESCALATION_INVALID";
    public const string Unavailable = "SANDBOX_UNAVAILABLE";
}

public static class SandboxEventTypes
{
    public const string ModeChanged = "sandbox/mode";
}

public enum SandboxMode
{
    ReadOnly = 0,
    WorkspaceWrite = 1,
    DangerFullAccess = 2
}

public sealed record SandboxModeEventData(string Mode);

public sealed record SandboxExecutionPolicy(
    SandboxMode Mode,
    string WorkspaceRoot,
    IReadOnlyList<string> AdditionalWritableRoots);

public sealed record SandboxPolicyConfig(
    SandboxMode Mode = SandboxMode.ReadOnly,
    string? WorkspaceRoot = null,
    IReadOnlyList<string>? AdditionalWritableRoots = null);

public static class SandboxModeParser
{
    public static SandboxMode Parse(string? raw, SandboxMode fallback = SandboxMode.ReadOnly) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            "read-only" => SandboxMode.ReadOnly,
            "workspace-write" => SandboxMode.WorkspaceWrite,
            "danger-full-access" => SandboxMode.DangerFullAccess,
            null or "" => fallback,
            _ => throw new HarnessException($"Unsupported sandbox mode '{raw}'.", SandboxErrorCodes.EscalationInvalid)
        };

    public static string Format(SandboxMode mode) => mode switch
    {
        SandboxMode.ReadOnly => "read-only",
        SandboxMode.WorkspaceWrite => "workspace-write",
        SandboxMode.DangerFullAccess => "danger-full-access",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}

public static class SandboxPolicyKeys
{
    public static readonly ServiceKey<SandboxPolicyService> SandboxPolicy = new("sandboxPolicy");
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(SandboxModeEventData))]
public sealed partial class SandboxPolicyJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
