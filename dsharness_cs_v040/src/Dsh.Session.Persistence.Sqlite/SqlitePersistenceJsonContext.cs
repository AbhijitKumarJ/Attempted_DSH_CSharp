using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Dsh.Core.Session;

namespace Dsh.Session.Persistence.Sqlite;

public sealed record SqlitePersistenceConfig(
    string? DatabasePath = null,
    int BatchWindowMs = 25,
    int ChannelCapacity = 4096);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(SessionHeader))]
[JsonSerializable(typeof(SessionEvent))]
[JsonSerializable(typeof(SurfaceOp))]
[JsonSerializable(typeof(AppendSurfaceOp))]
[JsonSerializable(typeof(ReplaceSurfaceOp))]
public sealed partial class SqlitePersistenceJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
