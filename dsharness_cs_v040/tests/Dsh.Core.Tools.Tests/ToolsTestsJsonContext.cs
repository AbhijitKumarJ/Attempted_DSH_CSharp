using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Dsh.Core.Session;

namespace Dsh.Core.Tools.Tests;

internal sealed record GreetArgs(string Name);
internal sealed record GreetOutput(string Greeting, int Length);
internal sealed record SlowReadArgs(string Label, int DelayMs);
internal sealed record DelayArgs(int DelayMs);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(GreetArgs))]
[JsonSerializable(typeof(GreetOutput))]
[JsonSerializable(typeof(SlowReadArgs))]
[JsonSerializable(typeof(DelayArgs))]
internal sealed partial class ToolsTestsJsonContext : JsonSerializerContext
{
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
}
