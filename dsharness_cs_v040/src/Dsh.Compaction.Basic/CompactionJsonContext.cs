using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Dsh.Core.Session;

namespace Dsh.Compaction.Basic;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(ShadowedRange))]
[JsonSerializable(typeof(CompactionStartData))]
[JsonSerializable(typeof(CompactionSummaryData))]
[JsonSerializable(typeof(CompactionEndData))]
[JsonSerializable(typeof(CompactionPruneData))]
[JsonSerializable(typeof(ContextPressureState))]
[JsonSerializable(typeof(ContextPressureView))]
[JsonSerializable(typeof(IReadOnlyList<int>))]
public sealed partial class CompactionJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
