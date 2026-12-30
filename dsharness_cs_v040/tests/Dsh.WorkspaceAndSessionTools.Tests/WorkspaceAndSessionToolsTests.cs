using System.Text.Json;
using Cordis.Net;
using Dsh.Cli;
using Dsh.Core.Session;
using Dsh.Session.Persistence.Jsonl;
using Dsh.Workspace;
using Xunit;

namespace Dsh.WorkspaceAndSessionTools.Tests;

public sealed class WorkspaceAndSessionToolsTests : IDisposable
{
    private readonly string _root;

    public WorkspaceAndSessionToolsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"dsh-ws-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void WorkspaceRegistry_CrudAndSessionAssignment_WorkInOrder()
    {
        var registry = new WorkspaceRegistry();
        var w1 = registry.Register("ws-1", "Main", "/tmp/main", ["/tmp/extra1"]);
        var w2 = registry.Register("ws-2", "Docs", "/tmp/docs");

        Assert.Equal(["ws-1", "ws-2"], registry.List().Select(w => w.WorkspaceId));
        Assert.Equal(["/tmp/extra1"], w1.AdditionalDirectories);

        registry.AssignSession("s1", "ws-1");
        Assert.Equal("ws-1", registry.WorkspaceOfSession("s1"));
        Assert.True(registry.Archive("ws-2"));
        Assert.True(registry.Get("ws-2")!.Archived);
    }

    [Fact]
    public void SessionTitleService_ExtractsTitleEventAndDeterministicFallback_WithoutNetwork()
    {
        var titles = new SessionTitleService();
        titles.SetTitle("s1", "Explicit Title");
        Assert.Equal("Explicit Title", titles.GetTitle("s1"));

        var fallback = SessionTitleService.DeriveFallbackTitle("  Build a clean vendor-neutral\nplugin architecture  ", maxBytes: 40);
        Assert.False(string.IsNullOrWhiteSpace(fallback));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(fallback) <= 40);
        Assert.DoesNotContain('\n', fallback);
    }

    [Fact]
    public async Task SessionQueryService_PaginatesFiltersSubagentsAndArchived()
    {
        var sessionsDir = Path.Combine(_root, "sessions");
        var ctx = new HarnessContext();
        await using var store = new JsonlSessionPersistence(ctx, new JsonlPersistenceConfig(sessionsDir));

        await using (var s1 = await store.CreateAsync(new SessionHeader("root-1", "/tmp/main")))
            await s1.FlushAsync();
        await using (var s2 = await store.CreateAsync(new SessionHeader("sub-1", "/tmp/main", Origin: "subagent", ParentSession: "root-1")))
            await s2.FlushAsync();
        await using (var s3 = await store.CreateAsync(new SessionHeader("root-2", "/tmp/docs")))
            await s3.FlushAsync();

        var ws = new WorkspaceRegistry();
        ws.Register("ws-1", "Main", "/tmp/main");
        ws.AssignSession("root-1", "ws-1");
        ws.ArchiveSession("root-2");

        var titles = new SessionTitleService();
        titles.SetTitle("root-1", "Alpha");

        var query = new SessionQueryService(store, ws, titles);
        var active = await query.ListSessionsAsync(new SessionListQuery(Archived: false, Limit: 20, Offset: 0));
        var item = Assert.Single(active);
        Assert.Equal("root-1", item.SessionId);
        Assert.Equal("Alpha", item.Title);

        var archived = await query.ListSessionsAsync(new SessionListQuery(Archived: true, Limit: 20, Offset: 0));
        Assert.Single(archived);
        Assert.Equal("root-2", archived[0].SessionId);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            query.ListSessionsAsync(new SessionListQuery(Limit: 101)));
    }

    [Fact]
    public void SessionControlGuards_RejectSelfArchivedAndSubagentOwned()
    {
        var ws = new WorkspaceRegistry();
        ws.ArchiveSession("arch-1");

        var selfEx = Assert.Throws<SessionMessageException>(() =>
            SessionControlGuards.ValidateTarget("s1", "s1", ws, isSubagentOwned: false));
        Assert.Equal(SessionMessageErrorCodes.Self, selfEx.Code);

        var archEx = Assert.Throws<SessionMessageException>(() =>
            SessionControlGuards.ValidateTarget("s1", "arch-1", ws, isSubagentOwned: false));
        Assert.Equal(SessionMessageErrorCodes.Archived, archEx.Code);

        var subEx = Assert.Throws<SessionMessageException>(() =>
            SessionControlGuards.ValidateTarget("s1", "sub-1", ws, isSubagentOwned: true));
        Assert.Equal(SessionMessageErrorCodes.SubagentOwned, subEx.Code);
    }

    [Fact]
    public void SessionEnvironmentFormatter_FormatsOtherDirectoriesWithoutInterpolation()
    {
        var text = SessionEnvironmentPlugin.FormatAdditionalDirectories(["/tmp/a", "/tmp/{{b}}"]);
        Assert.Contains("/tmp/a", text);
        Assert.Contains("/tmp/{{b}}", text);
    }

    [Fact]
    public void DefaultPluginCatalog_RegistersAllStep2aOptInPlugins()
    {
        var catalog = DefaultPluginCatalog.Create();
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-workspace"));
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-session-title"));
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-session-query"));
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-session-environment"));
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-tool-session-list"));
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-tool-session-control"));
    }
}
