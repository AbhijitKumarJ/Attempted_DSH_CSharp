using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Workspace;

public sealed record WorkspaceRecord(
    string WorkspaceId,
    string Title,
    string Path,
    IReadOnlyList<string> AdditionalDirectories,
    long CreatedAtMs,
    long UpdatedAtMs,
    bool Archived = false);

public sealed record SessionListQuery(
    string? WorkspaceId = null,
    bool Archived = false,
    int Limit = SessionQueryService.DefaultPageLimit,
    int Offset = 0);

public sealed record WorkspaceListItem(
    string WorkspaceId,
    string Title,
    string Path,
    string CreatedAt,
    string UpdatedAt);

public sealed record SessionListItem(
    string SessionId,
    string? Title,
    string CreatedAt,
    string UpdatedAt);

public sealed record ListWorkspacesArgs(int? Limit = null, int? Offset = null);
public sealed record ListWorkspacesOutput(IReadOnlyList<WorkspaceListItem> Items);
public sealed record ListSessionsArgs(string? WorkspaceId = null, bool? Archived = null, int? Limit = null, int? Offset = null);
public sealed record ListSessionsOutput(IReadOnlyList<SessionListItem> Items);
public sealed record SendSessionMessageArgs(string TargetSessionId, string Text);
public sealed record SendSessionMessageOutput(bool Accepted, string TargetSessionId);

public static class SessionMessageErrorCodes
{
    public const string Self = "SESSION_MESSAGE_SELF";
    public const string Archived = "SESSION_MESSAGE_ARCHIVED";
    public const string SubagentOwned = "SESSION_MESSAGE_SUBAGENT_OWNED";
}

public sealed class SessionMessageException(string message, string code, Exception? inner = null)
    : HarnessException(message, code, inner);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(WorkspaceRecord))]
[JsonSerializable(typeof(WorkspaceListItem))]
[JsonSerializable(typeof(SessionListItem))]
[JsonSerializable(typeof(ListWorkspacesArgs))]
[JsonSerializable(typeof(ListWorkspacesOutput))]
[JsonSerializable(typeof(ListSessionsArgs))]
[JsonSerializable(typeof(ListSessionsOutput))]
[JsonSerializable(typeof(SendSessionMessageArgs))]
[JsonSerializable(typeof(SendSessionMessageOutput))]
public sealed partial class WorkspaceJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
