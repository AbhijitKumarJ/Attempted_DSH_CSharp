using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Dsh.Core.Session.Tests;

internal sealed record ScorePayload(double Score);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(ScorePayload))]
internal sealed partial class SessionTestsJsonContext : JsonSerializerContext
{
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
}
