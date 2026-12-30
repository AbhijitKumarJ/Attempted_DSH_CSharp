using System.Text.Json;
using Cordis.Net;
using Dsh.Cli;
using Dsh.Core.Session;
using Dsh.Session.Persistence;
using Dsh.Session.Persistence.Jsonl;
using Dsh.Session.Persistence.Sqlite;
using Dsh.Session.Search;
using Dsh.Session.Search.Sqlite;
using Xunit;

namespace Dsh.SessionPersistenceSqlite.Tests;

public sealed class SqliteSessionPersistenceTests : IDisposable
{
    private readonly string _root;

    public SqliteSessionPersistenceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"dsh-sqlite-pers-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static SessionEvent Ev(int seq, string type, string json) =>
        new(seq, seq * 50L + 100, type, JsonDocument.Parse(json).RootElement.Clone(),
            SurfaceOp: type == SessionEventTypes.UserMessage ? SurfaceOp.Append : null);

    [Fact]
    public async Task RoundTrip_CreateAppendReadReopenColdRead_PreservesCustomEvents()
    {
        var dbPath = Path.Combine(_root, "sessions.sqlite");
        var ctx = new HarnessContext();
        var header = new SessionHeader("sql-1", "/tmp/work", Origin: "subagent", ParentSession: "root", DelegationDepth: 1);

        await using (var store = new SqliteSessionPersistence(ctx, new SqlitePersistenceConfig(dbPath)))
        {
            await using var writer = await store.CreateAsync(header, inheritedEventCount: 0);
            await writer.AppendAsync([
                Ev(0, SessionEventTypes.UserMessage, """{"message":{"content":[{"type":"text","text":"Run custom workflow"}]}}"""),
                Ev(1, "tool-workflow/started", """{"runId":"wf-1","maxAgents":4}"""),
                Ev(2, "working-directory/changed", """{"path":"/tmp/work/sub","source":"user"}"""),
            ]);
            await writer.FlushAsync();

            var partial = await writer.ReadAsync(offset: 1, length: 2);
            Assert.Equal(2, partial.Events.Count);
            Assert.Equal("tool-workflow/started", partial.Events[0].Type);
            Assert.Equal("working-directory/changed", partial.Events[1].Type);
        }

        // Cold reopen against the same database file.
        await using (var reopened = new SqliteSessionPersistence(ctx, new SqlitePersistenceConfig(dbPath)))
        {
            var snap = await reopened.StatAsync("sql-1");
            Assert.NotNull(snap);
            Assert.Equal("subagent", snap!.Header.Origin);
            Assert.Equal("root", snap.Header.ParentSession);
            Assert.Equal("sqlite", snap.Location?.Kind);

            await using var reader = await reopened.OpenAsync("sql-1", SessionAccess.Read);
            var all = await reader.ReadAsync();
            Assert.Equal(3, all.Events.Count);
            Assert.False(all.HasTornTail);
            Assert.IsType<AppendSurfaceOp>(all.Events[0].SurfaceOp);
            Assert.Equal("wf-1", all.Events[1].Data.GetProperty("runId").GetString());
        }
    }

    [Fact]
    public async Task OwnershipAndErrorTaxonomy_MatchJsonlContract()
    {
        var dbPath = Path.Combine(_root, "errors.sqlite");
        var ctx = new HarnessContext();
        await using var store = new SqliteSessionPersistence(ctx, new SqlitePersistenceConfig(dbPath));

        await Assert.ThrowsAsync<SessionNotFoundException>(() => store.OpenAsync("missing", SessionAccess.Read));

        var writer = await store.CreateAsync(new SessionHeader("owned-1", "/tmp"));
        await Assert.ThrowsAsync<SessionAlreadyExistsException>(() => store.CreateAsync(new SessionHeader("owned-1", "/tmp")));
        await Assert.ThrowsAsync<SessionAlreadyOwnedException>(() => store.OpenAsync("owned-1", SessionAccess.Write));
        await Assert.ThrowsAsync<SessionAlreadyOwnedException>(() => store.DeleteAsync("owned-1"));

        await using (var reader = await store.OpenAsync("owned-1", SessionAccess.Read))
        {
            await Assert.ThrowsAsync<SessionReadOnlyException>(() => reader.AppendAsync([Ev(0, SessionEventTypes.UserMessage, "{}")]));
        }

        await writer.CloseAsync();
        await writer.CloseAsync(); // idempotent
        await Assert.ThrowsAsync<SessionHandleClosedException>(() => writer.AppendAsync([Ev(0, SessionEventTypes.UserMessage, "{}")]));

        Assert.True(await store.DeleteAsync("owned-1"));
        Assert.False(await store.DeleteAsync("owned-1"));
        Assert.Null(await store.StatAsync("owned-1"));

        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateAsync(new SessionHeader("  ", "/tmp")));

        await using (var seqWriter = await store.CreateAsync(new SessionHeader("seq-1", "/tmp")))
        {
            await seqWriter.AppendAsync([Ev(0, SessionEventTypes.UserMessage, "{}")]);
            var seqEx = await Assert.ThrowsAsync<SessionPersistenceException>(() => seqWriter.AppendAsync([Ev(5, SessionEventTypes.UserMessage, "{}")]));
            Assert.Equal("SESSION_SEQ_MISMATCH", seqEx.Code);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => seqWriter.ReadAsync(offset: -1));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => seqWriter.ReadAsync(offset: 0, length: -2));
        }
    }

    [Fact]
    public async Task Coexistence_LeavesExistingJsonlAndZstdUntouched_AndIntegratesWithM29Search()
    {
        var sessionsDir = Path.Combine(_root, "sessions");
        var ctx = new HarnessContext();
        await using (var jsonl = new JsonlSessionPersistence(ctx, new JsonlPersistenceConfig(sessionsDir, JsonlCompressionMode.Zstd)))
        {
            await using var w = await jsonl.CreateAsync(new SessionHeader("legacy-1", "/tmp"));
            await w.AppendAsync([Ev(0, SessionEventTypes.UserMessage, """{"message":{"content":[{"type":"text","text":"legacy data"}]}}""")]);
            await w.FlushAsync();
        }

        var legacyFile = Directory.EnumerateFiles(sessionsDir, "*.jsonl.zst").Single();
        var bytesBefore = await File.ReadAllBytesAsync(legacyFile);

        var sqlitePath = Path.Combine(sessionsDir, "sessions.sqlite");
        var searchPath = Path.Combine(_root, "search.sqlite");
        await using var sqliteStore = new SqliteSessionPersistence(ctx, new SqlitePersistenceConfig(sqlitePath));
        await using (var w = await sqliteStore.CreateAsync(new SessionHeader("sql-search-1", "/tmp")))
        {
            await w.AppendAsync([Ev(0, SessionEventTypes.UserMessage, """{"message":{"content":[{"type":"text","text":"Findable aurora signal inside sqlite"}]}}""")]);
            await w.FlushAsync();
        }

        var bytesAfter = await File.ReadAllBytesAsync(legacyFile);
        Assert.Equal(bytesBefore, bytesAfter);

        await using var search = new SqliteSessionSearchService(sqliteStore, new SqliteSessionSearchConfig(searchPath));
        var hits = await search.SearchSessionsAsync(new SessionSearchRequest("aurora"));
        Assert.Single(hits);
        Assert.Equal("sql-search-1", hits[0].SessionId);
    }

    [Fact]
    public async Task ReadHandle_FlushThrowsReadOnly_AndPluginParsesYamlConfig_AndInMemoryDatabasesAreIsolated()
    {
        var ctx = new HarnessContext();
        await using var a = new SqliteSessionPersistence(ctx, new SqlitePersistenceConfig(":memory:"));
        await using var b = new SqliteSessionPersistence(ctx, new SqlitePersistenceConfig(":memory:"));
        await using (var wa = await a.CreateAsync(new SessionHeader("iso-1", "/tmp")))
            await wa.FlushAsync();
        Assert.Null(await b.StatAsync("iso-1"));

        await using (var ra = await a.OpenAsync("iso-1", SessionAccess.Read))
            await Assert.ThrowsAsync<SessionReadOnlyException>(() => ra.FlushAsync());

        var dbPath = Path.Combine(_root, "yaml;semi.sqlite");
        var host = new HarnessContext();
        await host.Plugin(new SessionStorePlugin()).AwaitAsync();
        await host.Plugin(new SqliteSessionPersistencePlugin(), new Dictionary<string, object?>
        {
            ["databasePath"] = dbPath,
            ["batchWindowMs"] = 10,
        }).AwaitAsync();
        Assert.True(File.Exists(dbPath));
    }

    [Fact]
    public void DefaultPluginCatalog_RegistersSqlitePersistenceOptIn()
    {
        var catalog = DefaultPluginCatalog.Create();
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-session-persistence-sqlite"));
    }
}
