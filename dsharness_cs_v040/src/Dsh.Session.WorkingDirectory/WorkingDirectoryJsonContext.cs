using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Dsh.Core.Session;

namespace Dsh.Session.WorkingDirectory;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(WorkingDirectoryChangedData))]
[JsonSerializable(typeof(GetWorkingDirectoryArgs))]
[JsonSerializable(typeof(GetWorkingDirectoryOutput))]
[JsonSerializable(typeof(ChangeWorkingDirectoryArgs))]
[JsonSerializable(typeof(ChangeWorkingDirectoryOutput))]
public sealed partial class WorkingDirectoryJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
