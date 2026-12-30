using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Dsh.Core.Session;

namespace Dsh.Llm.Generic;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(OpenAiCompatibleConfig))]
[JsonSerializable(typeof(AnthropicCompatibleConfig))]
public sealed partial class GenericLlmJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
