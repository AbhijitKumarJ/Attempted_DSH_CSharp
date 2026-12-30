using System.Text.Json;
using Cordis.Net;
using Dsh.Cli;
using Dsh.Core.Session;
using Dsh.Session.Persistence;
using Dsh.Session.Persistence.Jsonl;
using Dsh.Session.Search;
using Dsh.Session.Search.Sqlite;
using Xunit;

namespace Dsh.SessionSearch.Tests;

public sealed class SessionSearchSqliteTests : IDisposable
{
    private readonly string _root;

    public SessionSearchSqliteTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"dsh-search-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static SessionEvent Ev(int seq, string type, string json) =>
        new(seq, seq * 100L + 1000, type, JsonDocument.Parse(json).RootElement.Clone());

    private async Task WriteSessionAsync(JsonlSessionPersistence persistence, string id, params SessionEvent[] events)
    {
        await using var handle = await persistence.CreateAsync(new SessionHeader(id, "/tmp"));
        await handle.AppendAsync(events);
        await handle.FlushAsync();
    }

    [Fact]
    public async Task Search_IndexesBothJsonlAndZstd_AndReturnsHighlightedSpans()
    {
        var sessionsDir = Path.Combine(_root, "sessions");
        var indexDb = Path.Combine(_root, "cache", "search.sqlite");
        var ctx = new HarnessContext();
        await using var zstdStore = new JsonlSessionPersistence(ctx, new JsonlPersistenceConfig(sessionsDir, JsonlCompressionMode.Zstd));
        await using var rawStore = new JsonlSessionPersistence(ctx, new JsonlPersistenceConfig(sessionsDir, JsonlCompressionMode.None));

        await WriteSessionAsync(zstdStore, "sess-zst",
            Ev(0, SessionEventTypes.UserMessage, """{"message":{"content":[{"type":"text","text":"Explain quantum entanglement clearly"}]}}"""),
            Ev(1, SessionEventTypes.AssistantMessage, """{"message":{"content":[{"type":"thinking","thinking":"Bell inequality derivation"},{"type":"text","text":"Two particles share correlated state"}]}}"""));

        await WriteSessionAsync(rawStore, "sess-raw",
            Ev(0, SessionEventTypes.UserMessage, """{"message":{"content":[{"type":"text","text":"Search for nebula diagnostics"}]}}"""),
            Ev(1, SessionEventTypes.ToolCall, """{"name":"grep","argumentsJson":"{\"pattern\":\"nebula\"}"}"""),
            Ev(2, SessionEventTypes.ToolResult, """{"message":{"content":[{"type":"text","text":"Found nebula marker at line 42"}]}}"""));

        await using var search = new SqliteSessionSearchService(zstdStore, new SqliteSessionSearchConfig(indexDb, Warmup: false));

        var zstHits = await search.SearchSessionsAsync(new SessionSearchRequest("entanglement"));
        var zstHit = Assert.Single(zstHits);
        Assert.Equal("sess-zst", zstHit.SessionId);
        Assert.Equal(SessionSearchField.Prompt, zstHit.Field);
        Assert.NotEmpty(zstHit.Highlights);
        var span = zstHit.Highlights[0];
        Assert.Equal("entanglement", zstHit.Excerpt.Substring(span.Start, span.Length), ignoreCase: true);

        var rawHits = await search.SearchSessionsAsync(new SessionSearchRequest("nebula", Fields: [SessionSearchField.ToolResult]));
        Assert.Single(rawHits);
        Assert.Equal("sess-raw", rawHits[0].SessionId);
        Assert.Equal(SessionSearchField.ToolResult, rawHits[0].Field);
    }

    [Fact]
    public async Task Search_HandlesFtsSpecialCharacters_AndShortSubTrigramQueries()
    {
        var sessionsDir = Path.Combine(_root, "sessions");
        var indexDb = Path.Combine(_root, "cache", "search.sqlite");
        var ctx = new HarnessContext();
        await using var store = new JsonlSessionPersistence(ctx, new JsonlPersistenceConfig(sessionsDir, JsonlCompressionMode.Zstd));

        await WriteSessionAsync(store, "sess-special",
            Ev(0, SessionEventTypes.UserMessage, """{"message":{"content":[{"type":"text","text":"Look up \"foo*\" AND NEAR (xy)"}]}}"""));

        await using var search = new SqliteSessionSearchService(store, new SqliteSessionSearchConfig(indexDb));

        var specialHits = await search.SearchSessionsAsync(new SessionSearchRequest("\"foo*\" AND NEAR"));
        Assert.Single(specialHits);

        var shortHits = await search.SearchSessionsAsync(new SessionSearchRequest("xy"));
        Assert.Single(shortHits);
        Assert.Equal("sess-special", shortHits[0].SessionId);
    }

    [Fact]
    public async Task Search_SyncsAdditionsEditsAndDeletionsIncrementally()
    {
        var sessionsDir = Path.Combine(_root, "sessions");
        var indexDb = Path.Combine(_root, "cache", "search.sqlite");
        var ctx = new HarnessContext();
        await using var store = new JsonlSessionPersistence(ctx, new JsonlPersistenceConfig(sessionsDir, JsonlCompressionMode.Zstd));
        await using var search = new SqliteSessionSearchService(store, new SqliteSessionSearchConfig(indexDb));

        Assert.Empty(await search.SearchSessionsAsync(new SessionSearchRequest("zephyr")));

        await WriteSessionAsync(store, "sess-dyn",
            Ev(0, SessionEventTypes.UserMessage, """{"message":{"content":[{"type":"text","text":"First zephyr note"}]}}"""));
        Assert.Single(await search.SearchSessionsAsync(new SessionSearchRequest("zephyr")));

        await using (var writer = await store.OpenAsync("sess-dyn", SessionAccess.Write))
        {
            await writer.AppendAsync([Ev(1, SessionEventTypes.AssistantMessage, """{"message":{"content":[{"type":"text","text":"Appended solstice detail"}]}}""")]);
            await writer.FlushAsync();
        }
        Assert.Single(await search.SearchSessionsAsync(new SessionSearchRequest("solstice")));

        Assert.True(await ((ISessionDeletablePersistence)store).DeleteAsync("sess-dyn"));
        Assert.Empty(await search.SearchSessionsAsync(new SessionSearchRequest("solstice")));
    }

    [Fact]
    public async Task Search_EnforcesClosedErrorCodes_InvalidQueryInvalidLimitClosed()
    {
        var sessionsDir = Path.Combine(_root, "sessions");
        var indexDb = Path.Combine(_root, "cache", "search.sqlite");
        var ctx = new HarnessContext();
        await using var store = new JsonlSessionPersistence(ctx, new JsonlPersistenceConfig(sessionsDir));
        var search = new SqliteSessionSearchService(store, new SqliteSessionSearchConfig(indexDb));

        var exEmpty = await Assert.ThrowsAsync<SessionSearchException>(() => search.SearchSessionsAsync(new SessionSearchRequest("   ")));
        Assert.Equal(SessionSearchErrorCodes.InvalidQuery, exEmpty.Code);

        var exNul = await Assert.ThrowsAsync<SessionSearchException>(() => search.SearchSessionsAsync(new SessionSearchRequest("abc\0def")));
        Assert.Equal(SessionSearchErrorCodes.InvalidQuery, exNul.Code);

        var exLimitZero = await Assert.ThrowsAsync<SessionSearchException>(() => search.SearchSessionsAsync(new SessionSearchRequest("hello", Limit: 0)));
        Assert.Equal(SessionSearchErrorCodes.InvalidLimit, exLimitZero.Code);

        var exLimitHuge = await Assert.ThrowsAsync<SessionSearchException>(() => search.SearchSessionsAsync(new SessionSearchRequest("hello", Limit: 10_000)));
        Assert.Equal(SessionSearchErrorCodes.InvalidLimit, exLimitHuge.Code);

        var exBadField = await Assert.ThrowsAsync<SessionSearchException>(() => search.SearchSessionsAsync(new SessionSearchRequest("hello", Fields: [(SessionSearchField)999])));
        Assert.Equal(SessionSearchErrorCodes.InvalidFilter, exBadField.Code);

        await search.DisposeAsync();
        var exClosed = await Assert.ThrowsAsync<SessionSearchException>(() => search.SearchSessionsAsync(new SessionSearchRequest("hello")));
        Assert.Equal(SessionSearchErrorCodes.Closed, exClosed.Code);
    }

    [Fact]
    public async Task Search_HandlesTwoNonBmpEmojiQuery_ViaLikeFallback()
    {
        var sessionsDir = Path.Combine(_root, "sessions");
        var indexDb = Path.Combine(_root, "cache", "search.sqlite");
        var ctx = new HarnessContext();
        await using var store = new JsonlSessionPersistence(ctx, new JsonlPersistenceConfig(sessionsDir, JsonlCompressionMode.Zstd));
        await WriteSessionAsync(store, "sess-emoji",
            Ev(0, SessionEventTypes.UserMessage, """{"message":{"content":[{"type":"text","text":"Launch 🚀🔥 now"}]}}"""));

        await using var search = new SqliteSessionSearchService(store, new SqliteSessionSearchConfig(indexDb));
        var hits = await search.SearchSessionsAsync(new SessionSearchRequest("🚀🔥"));
        Assert.Single(hits);
        Assert.Equal("sess-emoji", hits[0].SessionId);
    }

    [Fact]
    public async Task Search_WrapsPreCanceledToken_AsSessionSearchAborted_AndAcceptsYamlConfigMap()
    {
        var sessionsDir = Path.Combine(_root, "sessions");
        var indexDb = Path.Combine(_root, "cache", "yaml-search.sqlite");
        var ctx = new HarnessContext();
        await ctx.Plugin(new SessionStorePlugin()).AwaitAsync();
        await ctx.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(sessionsDir)).AwaitAsync();
        await ctx.Plugin(new SqliteSessionSearchPlugin(), new Dictionary<string, object?>
        {
            ["indexPath"] = indexDb,
            ["maxLimit"] = 25,
            ["warmup"] = true,
        }).AwaitAsync();

        var search = ctx.Get(SessionSearchKeys.SessionSearch);
        Assert.Equal(25, search.Capabilities.MaxLimit);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var ex = await Assert.ThrowsAsync<SessionSearchException>(() => search.SearchSessionsAsync(new SessionSearchRequest("hello"), cts.Token));
        Assert.Equal(SessionSearchErrorCodes.Aborted, ex.Code);
    }

    [Fact]
    public void DefaultPluginCatalog_RegistersSqliteSessionSearchOptIn()
    {
        var catalog = DefaultPluginCatalog.Create();
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-session-search-sqlite"));
    }
}
