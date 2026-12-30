using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Llm.AuxiliaryModel;

public static class AuxiliaryModelErrorCodes
{
    public const string Unavailable = "AUXILIARY_MODEL_UNAVAILABLE";
    public const string TaskConflict = "AUXILIARY_TASK_CONFLICT";
    public const string InvalidSlotId = "AUXILIARY_SLOT_ID_INVALID";
}

public sealed class AuxiliaryModelException(string message, string code, Exception? inner = null)
    : HarnessException(message, code, inner);

public enum AuxiliaryDefaultModel
{
    Primary,
    Auxiliary
}

public enum AuxiliaryDefaultEffort
{
    Lowest,
    Inherit
}

public sealed record AuxiliaryRoute(string Provider, string Model);

public sealed record AuxiliarySlotDescriptor(
    string Id,
    string SettingsNs,
    AuxiliaryDefaultModel DefaultModel,
    AuxiliaryDefaultEffort DefaultEffort,
    string? Notice = null);

public sealed record AuxiliaryTaskPreference(
    AuxiliaryRoute? Model = null,
    string? ReasoningEffort = null,
    bool FollowAuxiliary = false,
    bool FollowPrimary = false);

public sealed record AuxiliaryModelConfig(
    AuxiliaryRoute? SharedDefault = null,
    string? ReasoningEffort = null,
    IReadOnlyList<AuxiliaryRoute>? Candidates = null);

public sealed record AuxiliarySelection(
    AuxiliaryRoute Route,
    string? RequestedEffort = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(AuxiliaryRoute))]
[JsonSerializable(typeof(AuxiliarySelection))]
public sealed partial class AuxiliaryModelJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
