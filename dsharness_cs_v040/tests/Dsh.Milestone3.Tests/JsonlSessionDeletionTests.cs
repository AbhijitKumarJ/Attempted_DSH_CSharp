using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Session.Persistence;
using Dsh.Session.Persistence.Jsonl;
using Xunit;

namespace Dsh.Milestone3.Tests;

public sealed class JsonlSessionDeletionTests : IDisposable
{
    private readonly string _rootDir;

    public JsonlSessionDeletionTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), $"dsh-del-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
            Directory.Delete(_rootDir, recursive: true);
    }

    private JsonlSessionPersistence CreatePersistence(JsonlCompressionMode mode = JsonlCompressionMode.Zstd)
    {
        var root = new HarnessContext();
        return new JsonlSessionPersistence(root, new JsonlPersistenceConfig(_rootDir, Compression: mode));
    }

    [Fact]
    public async Task DeleteAsync_RemovesExistingJsonlSession_AndReturnsTrue()
    {
        await using var persistence = CreatePersistence(JsonlCompressionMode.None);
        var deletable = Assert.IsAssignableFrom<ISessionDeletablePersistence>(persistence);
        var header = new SessionHeader("del-raw-1", "/tmp");

        await using (var handle = await persistence.CreateAsync(header))
        {
            await handle.AppendAsync([new SessionEvent(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "user/message", JsonDocument.Parse("{}").RootElement.Clone())]);
            await handle.FlushAsync();
        }

        Assert.NotNull(await persistence.StatAsync("del-raw-1"));
        Assert.True(await deletable.DeleteAsync("del-raw-1"));
        Assert.Null(await persistence.StatAsync("del-raw-1"));
        Assert.Empty(await persistence.ListAsync());
    }

    [Fact]
    public async Task DeleteAsync_RemovesOnlyTargetZstdSession_LeavesSiblingsIntact()
    {
        await using var persistence = CreatePersistence(JsonlCompressionMode.Zstd);
        var deletable = Assert.IsAssignableFrom<ISessionDeletablePersistence>(persistence);
        var h1 = new SessionHeader("zst-target", "/tmp");
        var h2 = new SessionHeader("zst-sibling", "/tmp");

        await using (var w1 = await persistence.CreateAsync(h1))
        {
            await w1.AppendAsync([new SessionEvent(0, 1, "user/message", JsonDocument.Parse("{}").RootElement.Clone())]);
            await w1.FlushAsync();
        }
        await using (var w2 = await persistence.CreateAsync(h2))
        {
            await w2.AppendAsync([new SessionEvent(0, 2, "user/message", JsonDocument.Parse("{}").RootElement.Clone())]);
            await w2.FlushAsync();
        }

        Assert.True(await deletable.DeleteAsync("zst-target"));
        Assert.Null(await persistence.StatAsync("zst-target"));
        Assert.NotNull(await persistence.StatAsync("zst-sibling"));
        Assert.Single(await persistence.ListAsync());
    }

    [Fact]
    public async Task DeleteAsync_ReturnsFalse_WhenSessionDoesNotExist()
    {
        await using var persistence = CreatePersistence();
        var deletable = Assert.IsAssignableFrom<ISessionDeletablePersistence>(persistence);
        Assert.False(await deletable.DeleteAsync("no-such-session"));
    }

    [Fact]
    public async Task DeleteAsync_ThrowsAlreadyOwned_WhenLiveWriterHoldsSession()
    {
        await using var persistence = CreatePersistence(JsonlCompressionMode.Zstd);
        var deletable = Assert.IsAssignableFrom<ISessionDeletablePersistence>(persistence);
        var header = new SessionHeader("live-owned", "/tmp");

        await using var writer = await persistence.CreateAsync(header);
        await writer.AppendAsync([new SessionEvent(0, 1, "user/message", JsonDocument.Parse("{}").RootElement.Clone())]);
        await writer.FlushAsync();

        await Assert.ThrowsAsync<SessionAlreadyOwnedException>(() => deletable.DeleteAsync("live-owned"));
        Assert.NotNull(await persistence.StatAsync("live-owned"));
    }

    [Fact]
    public async Task DeleteAsync_DoesNotEvictUnmaterializedEntry_WhenLiveWriterThrows()
    {
        await using var persistence = CreatePersistence(JsonlCompressionMode.Zstd);
        var deletable = Assert.IsAssignableFrom<ISessionDeletablePersistence>(persistence);
        var header = new SessionHeader("unmat-owned", "/tmp");

        await using var writer = await persistence.CreateAsync(header);
        await Assert.ThrowsAsync<SessionAlreadyOwnedException>(() => deletable.DeleteAsync("unmat-owned"));
        // Unmaterialized entry MUST still be visible in StatAsync.
        Assert.NotNull(await persistence.StatAsync("unmat-owned"));
    }

    [Fact]
    public async Task DeleteAsync_RejectsEmptyOrWhitespaceSessionId()
    {
        await using var persistence = CreatePersistence();
        var deletable = Assert.IsAssignableFrom<ISessionDeletablePersistence>(persistence);
        await Assert.ThrowsAsync<ArgumentException>(() => deletable.DeleteAsync("   "));
    }
}
