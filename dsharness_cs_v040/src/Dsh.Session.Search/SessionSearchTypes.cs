using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Session.Search;

public enum SessionSearchField
{
    Title,
    Prompt,
    Response,
    Thinking,
    ToolCall,
    ToolResult
}

public static class SessionSearchErrorCodes
{
    public const string Aborted = "SESSION_SEARCH_ABORTED";
    public const string Closed = "SESSION_SEARCH_CLOSED";
    public const string Disabled = "SESSION_SEARCH_DISABLED";
    public const string IndexFailed = "SESSION_SEARCH_INDEX_FAILED";
    public const string InvalidConfig = "SESSION_SEARCH_INVALID_CONFIG";
    public const string InvalidFilter = "SESSION_SEARCH_INVALID_FILTER";
    public const string InvalidLimit = "SESSION_SEARCH_INVALID_LIMIT";
    public const string InvalidQuery = "SESSION_SEARCH_INVALID_QUERY";
}

public sealed class SessionSearchException(string message, string code, Exception? inner = null)
    : HarnessException(message, code, inner);

public sealed record MatchSpan(int Start, int Length);

public sealed record SessionSearchCapabilities(bool Enabled, int MaxLimit);

public sealed record SessionSearchRequest(
    string Query,
    int Limit = 50,
    IReadOnlyList<SessionSearchField>? Fields = null,
    string? SessionId = null);

public sealed record SessionSearchHit(
    string SessionId,
    int Seq,
    long Time,
    SessionSearchField Field,
    string Excerpt,
    IReadOnlyList<MatchSpan> Highlights);

public interface ISessionSearchService : IAsyncDisposable
{
    SessionSearchCapabilities Capabilities { get; }
    Task<IReadOnlyList<SessionSearchHit>> SearchSessionsAsync(SessionSearchRequest request, CancellationToken ct = default);
}

public static class SessionSearchKeys
{
    public static readonly ServiceKey<ISessionSearchService> SessionSearch = new("sessionSearch");
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(MatchSpan))]
[JsonSerializable(typeof(SessionSearchCapabilities))]
[JsonSerializable(typeof(SessionSearchRequest))]
[JsonSerializable(typeof(SessionSearchHit))]
public sealed partial class SessionSearchJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
