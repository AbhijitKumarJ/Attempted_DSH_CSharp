using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Session.Persistence;
using Dsh.Session.Persistence.Jsonl;
using Xunit;

namespace Dsh.Milestone3.Tests;

public sealed class ZstdPersistenceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"dsh-zstd-{Guid.NewGuid():N}");

    public ZstdPersistenceTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // best effort cleanup
        }
    }

    [Fact]
    public async Task ZstdFrames_MultiBatchRoundTrip_CompressesSignificantlyAndReadsHeaderInO1()
    {
        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, JsonlCompressionMode.Zstd)).AwaitAsync();

        var store = root.Get(SessionKeys.Sessions);
        var persist = root.Get(PersistenceKeys.SessionPersistence);

        var session = store.Create("sess-zstd-1");
        var handle = await persist.CreateAsync(session.Header);
        persist.AttachLiveWriter(handle);

        // Append two separate flushed batches -> 3 concatenated Zstd frames (header + batch1 + batch2).
        session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        session.Append(
            SessionEventTypes.UserMessage,
            new UserMessageEventData(new UserMessage("u1", [new TextBlock(new string('X', 32_000))], new UserMessageSource("user"))),
            new SurfaceIntent(SurfaceOp.Append));
        await store.FlushAsync(session);

        session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("completed")));
        await store.FlushAsync(session);

        var stat = await persist.StatAsync("sess-zstd-1");
        Assert.NotNull(stat);
        Assert.NotNull(stat!.Location);
        Assert.Equal("jsonl.zst", stat.Location!.Kind);
        Assert.EndsWith(".jsonl.zst", stat.Location.Path, StringComparison.OrdinalIgnoreCase);
        Assert.True(stat.SizeBytes < 2048, $"Expected heavy compression on repetitive payload, got {stat.SizeBytes} bytes.");

        var list = await persist.ListAsync();
        var listed = Assert.Single(list);
        Assert.Equal("sess-zstd-1", listed.SessionId);
        Assert.NotNull(listed.Location);
        Assert.Equal("jsonl.zst", listed.Location!.Kind);
        Assert.Equal(stat.Location.Path, listed.Location.Path);

        await using var reader = await persist.OpenAsync("sess-zstd-1", SessionAccess.Read);
        var read = await reader.ReadAsync();
        Assert.False(read.HasTornTail);
        Assert.Equal(3, read.Events.Count);
        Assert.Equal([SessionEventTypes.TurnStart, SessionEventTypes.UserMessage, SessionEventTypes.TurnEnd],
            read.Events.Select(e => e.Type).ToArray());

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task ZstdFrames_TornMultiBlockFrame_PartiallyDecodesCompleteEventsAndRewritesDurably()
    {
        // Lifecycle 1: Write a large multi-block batch (>256 KB uncompressed so Zstd emits multiple 128 KB blocks).
        var root1 = new HarnessContext();
        await root1.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root1.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, JsonlCompressionMode.Zstd, CompressionLevel: 1)).AwaitAsync();

        var persist1 = root1.Get(PersistenceKeys.SessionPersistence);
        var header = new SessionHeader("sess-torn-zstd", "/work");
        await using (var writer1 = await persist1.CreateAsync(header))
        {
            var session = Dsh.Core.Session.Session.CreateDetached(header.SessionId, header.Cwd);
            session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
            await writer1.AppendAsync(session.SnapshotEvents()); // Frame 1 (intact)

            // Frame 2: 20 incompressible-ish events totaling >260 KB -> multiple Zstd blocks.
            var rng = new Random(42);
            var batch2 = new List<SessionEvent>();
            for (var i = 0; i < 20; i++)
            {
                var payload = Convert.ToBase64String(NextBytes(rng, 10_000));
                var ev = session.Append(
                    SessionEventTypes.UserMessage,
                    new UserMessageEventData(new UserMessage($"u-{i}", [new TextBlock(payload)], new UserMessageSource("user"))),
                    new SurfaceIntent(SurfaceOp.Append));
                batch2.Add(ev);
            }
            await writer1.AppendAsync(batch2);
            await writer1.FlushAsync();
        }
        await root1.Fiber.DisposeAsync();

        // Simulate crash mid-write: slice off the last 2000 bytes of Frame 2.
        var file = Directory.GetFiles(_tempDir, "*.jsonl.zst").Single();
        var fullBytes = await File.ReadAllBytesAsync(file);
        await File.WriteAllBytesAsync(file, fullBytes[..^2000]);

        // Lifecycle 2: Reopen write handle; partial decode salvages complete events from Frame 2's earlier blocks.
        var root2 = new HarnessContext();
        await root2.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root2.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, JsonlCompressionMode.Zstd)).AwaitAsync();
        var persist2 = root2.Get(PersistenceKeys.SessionPersistence);

        await using var writer2 = await persist2.OpenAsync("sess-torn-zstd", SessionAccess.Write);
        var cold = await writer2.ReadAsync();

        Assert.True(cold.HasTornTail);
        Assert.True(cold.Events.Count > 1, "Expected partial decode to recover events from earlier complete Zstd blocks.");
        Assert.True(cold.Events.Count < 21, "Expected truncated trailing event(s) to be discarded.");

        // Appending interrupted closer triggers truncate + durable rewrite of recovered events + new frame.
        var closers = SessionRepair.OpenTurnClosers(cold.Events, "interrupted");
        await writer2.AppendAsync(closers);
        await writer2.FlushAsync();

        var repaired = await writer2.ReadAsync();
        Assert.False(repaired.HasTornTail);
        Assert.Equal(cold.Events.Count + closers.Count, repaired.Events.Count);
        Assert.Equal(SessionEventTypes.TurnEnd, repaired.Events[^1].Type);

        await root2.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task ZstdFrames_ChecksumCorruptionInCompleteFrame_FailsClosed()
    {
        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, JsonlCompressionMode.Zstd)).AwaitAsync();
        var persist = root.Get(PersistenceKeys.SessionPersistence);

        var header = new SessionHeader("sess-corrupt", "/work");
        await using (var writer = await persist.CreateAsync(header))
        {
            var s = Dsh.Core.Session.Session.CreateDetached(header.SessionId, header.Cwd);
            var e0 = s.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
            await writer.AppendAsync([e0]);
            await writer.FlushAsync();
        }

        // Flip a bit inside the final frame's 4-byte xxHash64 checksum (last byte of file).
        var file = Directory.GetFiles(_tempDir, "*.jsonl.zst").Single();
        var bytes = await File.ReadAllBytesAsync(file);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(file, bytes);

        await using var reader = await persist.OpenAsync("sess-corrupt", SessionAccess.Read);
        await Assert.ThrowsAsync<SessionPersistenceCorruptionException>(() => reader.ReadAsync());

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task ZstdFrames_CorruptedFrameHeaderInMiddleOfMultiFrameFile_FailsClosed()
    {
        var root = new HarnessContext();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, JsonlCompressionMode.Zstd)).AwaitAsync();
        var persist = root.Get(PersistenceKeys.SessionPersistence);

        var header = new SessionHeader("sess-mid-corrupt", "/work");
        await using (var writer = await persist.CreateAsync(header))
        {
            var s = Dsh.Core.Session.Session.CreateDetached(header.SessionId, header.Cwd);
            // Frame 0 (header) + Frame 1 (ev 0) + Frame 2 (ev 1) + Frame 3 (ev 2).
            await writer.AppendAsync([s.Append(SessionEventTypes.TurnStart, new TurnStartData(1))]);
            await writer.AppendAsync([s.Append(SessionEventTypes.StepStart, new StepStartData(1, 1))]);
            await writer.AppendAsync([s.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("completed")))]);
            await writer.FlushAsync();
        }

        var file = Directory.GetFiles(_tempDir, "*.jsonl.zst").Single();
        var originalBytes = await File.ReadAllBytesAsync(file);

        // Locate all Zstd frame magic positions (28 B5 2F FD).
        byte[] magic = [0x28, 0xB5, 0x2F, 0xFD];
        var frameOffsets = new List<int>();
        for (var i = 0; i <= originalBytes.Length - 4; i++)
        {
            if (originalBytes.AsSpan(i, 4).SequenceEqual(magic))
                frameOffsets.Add(i);
        }
        Assert.True(frameOffsets.Count >= 4, $"Expected at least 4 concatenated frames, found {frameOffsets.Count}.");
        var middleFrameOffset = frameOffsets[2];

        // Case A: Corrupt the middle frame's Frame_Header_Descriptor (set reserved bit 0x08 -> ZSTD_error_frameParameter_unsupported).
        var corruptDescriptorBytes = (byte[])originalBytes.Clone();
        corruptDescriptorBytes[middleFrameOffset + 4] |= 0x08;
        await File.WriteAllBytesAsync(file, corruptDescriptorBytes);

        await using (var readerA = await persist.OpenAsync("sess-mid-corrupt", SessionAccess.Read))
            await Assert.ThrowsAsync<SessionPersistenceCorruptionException>(() => readerA.ReadAsync());
        await Assert.ThrowsAsync<SessionPersistenceCorruptionException>(() => persist.OpenAsync("sess-mid-corrupt", SessionAccess.Write));

        // Case B: Corrupt the middle frame's 4-byte Zstd magic header.
        var corruptMagicBytes = (byte[])originalBytes.Clone();
        corruptMagicBytes[middleFrameOffset] ^= 0xFF;
        await File.WriteAllBytesAsync(file, corruptMagicBytes);

        await using (var readerB = await persist.OpenAsync("sess-mid-corrupt", SessionAccess.Read))
            await Assert.ThrowsAsync<SessionPersistenceCorruptionException>(() => readerB.ReadAsync());
        await Assert.ThrowsAsync<SessionPersistenceCorruptionException>(() => persist.OpenAsync("sess-mid-corrupt", SessionAccess.Write));

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task Persistence_MixedRawAndZstdFiles_CoexistAndPreserveExistingEncoding()
    {
        // Create one raw .jsonl session and one .jsonl.zst session in the same directory.
        var rootRaw = new HarnessContext();
        await rootRaw.Plugin(new SessionStorePlugin()).AwaitAsync();
        await rootRaw.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, JsonlCompressionMode.None)).AwaitAsync();
        await using (var h = await rootRaw.Get(PersistenceKeys.SessionPersistence).CreateAsync(new SessionHeader("raw-sess", "/")))
            await h.FlushAsync();
        await rootRaw.Fiber.DisposeAsync();

        var rootZstd = new HarnessContext();
        await rootZstd.Plugin(new SessionStorePlugin()).AwaitAsync();
        await rootZstd.Plugin(new JsonlSessionPersistencePlugin(), new JsonlPersistenceConfig(_tempDir, JsonlCompressionMode.Zstd)).AwaitAsync();
        var persist = rootZstd.Get(PersistenceKeys.SessionPersistence);

        await using (var h = await persist.CreateAsync(new SessionHeader("zstd-sess", "/")))
            await h.FlushAsync();

        var rawStat = await persist.StatAsync("raw-sess");
        Assert.NotNull(rawStat?.Location);
        Assert.Equal("jsonl", rawStat!.Location!.Kind);
        Assert.EndsWith(".jsonl", rawStat.Location.Path, StringComparison.OrdinalIgnoreCase);

        var zstdStat = await persist.StatAsync("zstd-sess");
        Assert.NotNull(zstdStat?.Location);
        Assert.Equal("jsonl.zst", zstdStat!.Location!.Kind);
        Assert.EndsWith(".jsonl.zst", zstdStat.Location.Path, StringComparison.OrdinalIgnoreCase);

        var list = await persist.ListAsync();
        Assert.Equal(2, list.Count);
        Assert.Contains(list, s => s.SessionId == "raw-sess" && s.Location is { Kind: "jsonl" } && s.Location.Path == rawStat.Location.Path);
        Assert.Contains(list, s => s.SessionId == "zstd-sess" && s.Location is { Kind: "jsonl.zst" } && s.Location.Path == zstdStat.Location.Path);

        // Reopening the raw session under a Zstd-default service still appends raw NDJSON cleanly.
        await using (var rawWriter = await persist.OpenAsync("raw-sess", SessionAccess.Write))
        {
            var s = Dsh.Core.Session.Session.CreateDetached("raw-sess", "/");
            await rawWriter.AppendAsync([s.Append(SessionEventTypes.TurnStart, new TurnStartData(1))]);
            var read = await rawWriter.ReadAsync();
            Assert.Single(read.Events);
        }

        // Confirm the raw file remains plain NDJSON (not Zstd) after reopen & append.
        var rawLines = await File.ReadAllLinesAsync(rawStat.Location.Path);
        Assert.Equal(2, rawLines.Length);
        Assert.Contains("\"kind\":\"header\"", rawLines[0], StringComparison.Ordinal);

        await rootZstd.Fiber.DisposeAsync();
    }

    private static byte[] NextBytes(Random rng, int length)
    {
        var b = new byte[length];
        rng.NextBytes(b);
        return b;
    }
}
