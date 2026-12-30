using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Dsh.Core.Session;

namespace Dsh.Milestone3.Tests;

internal sealed record CounterState(int Count, int HiddenCount);
internal sealed record OffloadImageData(int TargetSeq);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(CounterState))]
[JsonSerializable(typeof(OffloadImageData))]
internal sealed partial class Milestone3TestsJsonContext : JsonSerializerContext
{
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
}
