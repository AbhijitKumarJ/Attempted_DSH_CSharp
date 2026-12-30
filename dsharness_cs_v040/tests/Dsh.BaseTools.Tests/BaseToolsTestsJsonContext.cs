using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Dsh.Core.Session;

namespace Dsh.BaseTools.Tests;

internal sealed record EchoToolArgs(string Value);
internal sealed record EchoToolOutput(string Echoed);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(EchoToolArgs))]
[JsonSerializable(typeof(EchoToolOutput))]
internal sealed partial class BaseToolsTestsJsonContext : JsonSerializerContext
{
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
}
