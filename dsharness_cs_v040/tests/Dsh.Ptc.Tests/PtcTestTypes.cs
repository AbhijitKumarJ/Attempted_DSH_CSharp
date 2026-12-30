using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Dsh.Core.Session;

namespace Dsh.Ptc.Tests;

public sealed record EchoArgs(string Value);
public sealed record EchoOutput(string Echoed);
public sealed record ImageToolArgs(string Name);
public sealed record ImageToolOutput(string AttachmentId);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(EchoArgs))]
[JsonSerializable(typeof(EchoOutput))]
[JsonSerializable(typeof(ImageToolArgs))]
[JsonSerializable(typeof(ImageToolOutput))]
internal sealed partial class PtcTestJsonContext : JsonSerializerContext
{
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
}
