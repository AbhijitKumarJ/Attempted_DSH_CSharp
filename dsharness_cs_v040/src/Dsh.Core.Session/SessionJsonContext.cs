using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dsh.Core.Session;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(EmptyJsonObject))]
[JsonSerializable(typeof(SessionHeader))]
[JsonSerializable(typeof(SurfaceOp))]
[JsonSerializable(typeof(AppendSurfaceOp))]
[JsonSerializable(typeof(ReplaceSurfaceOp))]
[JsonSerializable(typeof(SessionEvent))]
[JsonSerializable(typeof(List<SessionEvent>))]
[JsonSerializable(typeof(IReadOnlyList<SessionEvent>))]
[JsonSerializable(typeof(TurnEndReason))]
[JsonSerializable(typeof(TurnStartData))]
[JsonSerializable(typeof(TurnEndData))]
[JsonSerializable(typeof(StepStartData))]
[JsonSerializable(typeof(StepEndData))]
[JsonSerializable(typeof(EndSeedData))]
[JsonSerializable(typeof(SystemMessageEventData))]
[JsonSerializable(typeof(DeveloperMessageEventData))]
[JsonSerializable(typeof(UserMessageEventData))]
[JsonSerializable(typeof(AssistantMessageEventData))]
[JsonSerializable(typeof(ToolCallEventData))]
[JsonSerializable(typeof(ToolResultEventData))]
[JsonSerializable(typeof(RequestHeaderEventData))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
public sealed partial class SessionJsonContext : JsonSerializerContext;
