using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Dsh.Core.Session;

namespace Dsh.Presets;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(AgentInstructionsConfig))]
[JsonSerializable(typeof(PersonaConfig))]
[JsonSerializable(typeof(SkillFilesystemConfig))]
[JsonSerializable(typeof(SkillCandidate))]
[JsonSerializable(typeof(SkillDefinition))]
[JsonSerializable(typeof(PresetDescriptor))]
public sealed partial class PresetsJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
