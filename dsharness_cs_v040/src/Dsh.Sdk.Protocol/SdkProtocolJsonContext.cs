using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Sdk.Protocol;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(SdkHostCapabilities))]
[JsonSerializable(typeof(InitializeParams))]
[JsonSerializable(typeof(ServerInfo))]
[JsonSerializable(typeof(InitializeResult))]
[JsonSerializable(typeof(SdkEncodedImageBlock))]
[JsonSerializable(typeof(SessionPromptParams))]
[JsonSerializable(typeof(SessionPromptResult))]
[JsonSerializable(typeof(CommandResultPayload))]
[JsonSerializable(typeof(CommandExecution))]
[JsonSerializable(typeof(SessionQueryParams))]
[JsonSerializable(typeof(SessionQueryResult))]
[JsonSerializable(typeof(SessionResumeParams))]
[JsonSerializable(typeof(SessionWaitParams))]
[JsonSerializable(typeof(SessionWorkingDirectoryParams))]
[JsonSerializable(typeof(SessionWorkingDirectorySetParams))]
[JsonSerializable(typeof(SessionWorkingDirectoryResult))]
[JsonSerializable(typeof(ApprovalRequestParams))]
[JsonSerializable(typeof(ApprovalRequestResult))]
[JsonSerializable(typeof(SdkUserQuestionOption))]
[JsonSerializable(typeof(SdkUserQuestionIntent))]
[JsonSerializable(typeof(SdkUserQuestionItem))]
[JsonSerializable(typeof(IReadOnlyList<SdkUserQuestionOption>))]
[JsonSerializable(typeof(IReadOnlyList<SdkUserQuestionItem>))]
[JsonSerializable(typeof(SdkUserQuestionRequest))]
[JsonSerializable(typeof(SdkUserQuestionAnswerItem))]
[JsonSerializable(typeof(IReadOnlyList<SdkUserQuestionAnswerItem>))]
[JsonSerializable(typeof(SdkUserQuestionResult))]
[JsonSerializable(typeof(SdkUserQuestionCancelled))]
[JsonSerializable(typeof(SessionEventNotification))]
[JsonSerializable(typeof(SessionStatusNotification))]
[JsonSerializable(typeof(SessionQueryCompletedNotification))]
[JsonSerializable(typeof(SubagentStartedNotification))]
[JsonSerializable(typeof(SubagentFinishedNotification))]
[JsonSerializable(typeof(JsonRpcErrorObject))]
[JsonSerializable(typeof(JsonRpcRequestFrame))]
[JsonSerializable(typeof(JsonRpcNotificationFrame))]
[JsonSerializable(typeof(JsonRpcResponseFrame))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(IReadOnlyList<JsonElement>))]
[JsonSerializable(typeof(IReadOnlyList<ContentBlock>))]
public sealed partial class SdkProtocolJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
