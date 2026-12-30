using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Sdk.Protocol;

namespace Dsh.Sdk.Server;

public interface IWorkingDirectoryService
{
    ValueTask<string> GetAsync(string sessionId, CancellationToken ct = default);
    ValueTask<string> SetAsync(string sessionId, string directory, CancellationToken ct = default);
}

public interface ISdkStartupDefaults
{
    string? Model { get; }
    int? MaxTokens { get; }
    string? ReasoningEffort { get; }
}

public sealed record ApprovalWaterfallPayload(
    IAgent Agent,
    string ToolName,
    string? CallId,
    string Reason,
    JsonElement? Detail,
    CancellationToken CancellationToken);

public sealed record UserQuestionWaterfallPayload(
    IAgent Agent,
    IReadOnlyList<SdkUserQuestionItem> Questions,
    CancellationToken CancellationToken);

public sealed record SdkActivationMarker(bool Ready);

public static class SdkServerSeamKeys
{
    public static readonly ServiceKey<IWorkingDirectoryService> WorkingDirectory = new("workingDirectory");
    public static readonly ServiceKey<SdkActivationMarker> SdkSessionActivation = new("sdkSessionActivation");
    public static readonly ServiceKey<ISdkStartupDefaults> StartupDefaults = new("sdkAppStartup");

    public static readonly EventKey<ApprovalWaterfallPayload, string?> ApprovalRequest = new("approval/request");
    public static readonly EventKey<UserQuestionWaterfallPayload, SdkUserQuestionResult?> UserQuestionRequest = new("user-questions/request");
    public static readonly EventKey<SubagentRunEndInfo> SubagentEnd = new("subagent/end");
}
