using System.Text;
using System.Text.Json;
using Dsh.Core.Session;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace Dsh.Session.Persistence.Jsonl;

internal sealed record JsonlScanResult(
    JsonlHeaderLine Header,
    List<SessionEvent> Events,
    bool HasTornTail,
    long TruncateByteLength,
    List<SessionEvent> RecoveredTailEvents,
    JsonlCompressionMode DetectedCompression);

internal static class JsonlFrameCodec
{
    // RFC 8878 Zstandard frame magic number (0xFD2FB528 little-endian).
    private static ReadOnlySpan<byte> ZstdMagic => [0x28, 0xB5, 0x2F, 0xFD];

    public static byte[] EncodeHeaderFrame(
        JsonlHeaderLine header,
        JsonlCompressionMode mode,
        int compressionLevel)
    {
        var plain = SerializeLine(header);
        return mode == JsonlCompressionMode.Zstd
            ? CompressChecksummedFrame(plain, compressionLevel)
            : plain;
    }

    public static byte[] EncodeEventsFrame(
        IReadOnlyList<SessionEvent> events,
        JsonlCompressionMode mode,
        int compressionLevel)
    {
        using var buffer = new MemoryStream(events.Count * 256);
        foreach (var ev in events)
        {
            LosslessJson.Serialize(buffer, ev);
            buffer.WriteByte((byte)'\n');
        }

        var plain = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
        return mode == JsonlCompressionMode.Zstd
            ? CompressChecksummedFrame(plain, compressionLevel)
            : plain.ToArray();
    }

    /// <summary>
    /// Reads ONLY frame 0 (Zstd) or line 0 (plain JSONL) for O(1) stat/list without a body scan.
    /// </summary>
    public static JsonlHeaderLine ReadHeaderOnly(string sessionId, string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length == 0)
            throw new SessionPersistenceCorruptionException(sessionId, "Log file is empty.");

        Span<byte> magic = stackalloc byte[4];
        var peeked = fs.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
        fs.Position = 0;

        if (peeked == 4 && magic.SequenceEqual(ZstdMagic))
            return ReadZstdHeaderFrame(sessionId, filePath, fs);

        using var reader = new StreamReader(fs, Encoding.UTF8);
        var line = reader.ReadLine()
            ?? throw new SessionPersistenceCorruptionException(sessionId, "Empty log file.");

        return ParseAndValidateHeaderLine(sessionId, filePath, Encoding.UTF8.GetBytes(line));
    }

    /// <summary>
    /// Full validated scan supporting both raw JSONL and concatenated checksummed Zstd frames.
    /// </summary>
    public static JsonlScanResult ScanFile(string sessionId, string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var ms = new MemoryStream(fs.CanSeek ? (int)Math.Min(fs.Length, int.MaxValue) : 0);
        fs.CopyTo(ms);
        if (ms.Length == 0)
            throw new SessionPersistenceCorruptionException(sessionId, "File is empty (missing header).");

        var raw = ms.ToArray();
        if (raw.Length >= 4 && raw.AsSpan(0, 4).SequenceEqual(ZstdMagic))
            return ScanZstdFrames(sessionId, filePath, raw);

        return ScanRawJsonl(sessionId, filePath, raw);
    }

    private static byte[] CompressChecksummedFrame(ReadOnlySpan<byte> plainUtf8, int compressionLevel)
    {
        using var compressor = new Compressor(compressionLevel);
        // RFC 8878 32-bit xxHash64 content checksum verified automatically on decompression.
        compressor.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
        return compressor.Wrap(plainUtf8).ToArray();
    }

    private static byte[] SerializeLine<T>(T value)
    {
        using var ms = new MemoryStream(256);
        LosslessJson.Serialize(ms, value);
        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    private static JsonlHeaderLine ReadZstdHeaderFrame(string sessionId, string filePath, FileStream fs)
    {
        // Frame 0 holds only the header (~200-500 bytes); grow dynamically only if a header carries huge metadata.
        var cap = (int)Math.Min(fs.Length, 8192);
        while (true)
        {
            var buf = new byte[cap];
            fs.Position = 0;
            var read = fs.ReadAtLeast(buf, cap, throwOnEndOfStream: false);

            if (TryFindCompleteFrameSize(sessionId, buf.AsSpan(0, read), out var frameSize))
            {
                using var decompressor = new Decompressor();
                byte[] plain;
                try
                {
                    plain = decompressor.Unwrap(buf.AsSpan(0, frameSize)).ToArray();
                }
                catch (ZstdException ex)
                {
                    throw new SessionPersistenceCorruptionException(
                        sessionId,
                        $"Header Zstd frame failed decompression/checksum: {ex.Message}",
                        ex);
                }

                var nl = Array.IndexOf(plain, (byte)'\n');
                if (nl < 0)
                    throw new SessionPersistenceCorruptionException(sessionId, "Header frame missing newline delimiter.");

                return ParseAndValidateHeaderLine(sessionId, filePath, plain.AsSpan(0, nl));
            }

            if (read < cap || read >= fs.Length)
                throw new SessionPersistenceCorruptionException(sessionId, "Header Zstd frame is truncated.");

            cap = (int)Math.Min(fs.Length, (long)cap * 2);
        }
    }

    private static JsonlScanResult ScanZstdFrames(string sessionId, string filePath, byte[] raw)
    {
        using var decompressor = new Decompressor();
        JsonlHeaderLine? header = null;
        var events = new List<SessionEvent>();
        var recoveredTail = new List<SessionEvent>();

        var offset = 0;
        long lastCompleteFrameEnd = 0;
        var hasTornTail = false;

        while (offset < raw.Length)
        {
            var remaining = raw.AsSpan(offset);

            // Detect trailing partial magic header (< 4 bytes at EOF) vs mid-stream garbage.
            if (remaining.Length < 4)
            {
                if (offset > 0 && remaining.SequenceEqual(ZstdMagic[..remaining.Length]))
                {
                    hasTornTail = true;
                    break;
                }
                throw new SessionPersistenceCorruptionException(
                    sessionId,
                    $"Unexpected trailing non-Zstd bytes at offset {offset}.");
            }

            if (!remaining[..4].SequenceEqual(ZstdMagic))
            {
                throw new SessionPersistenceCorruptionException(
                    sessionId,
                    $"Invalid Zstd frame magic at byte offset {offset}.");
            }

            if (TryFindCompleteFrameSize(sessionId, remaining, out var frameSize))
            {
                byte[] plain;
                try
                {
                    // Full-length frame: checksum mismatch or corrupt block MUST fail closed.
                    plain = decompressor.Unwrap(remaining[..frameSize]).ToArray();
                }
                catch (ZstdException ex)
                {
                    throw new SessionPersistenceCorruptionException(
                        sessionId,
                        $"Corrupt Zstd frame at byte offset {offset}: {ex.Message}",
                        ex);
                }

                if (header is null)
                {
                    header = ParseHeaderAndOptionalEvents(sessionId, filePath, plain, events);
                }
                else
                {
                    ParseCompleteEventBuffer(sessionId, plain, events, allowTrailingTornLine: false);
                }

                offset += frameSize;
                lastCompleteFrameEnd = offset;
                continue;
            }

            // Incomplete Zstd frame at EOF.
            if (offset == 0)
            {
                throw new SessionPersistenceCorruptionException(
                    sessionId,
                    "Header Zstd frame at offset 0 is truncated.");
            }

            hasTornTail = true;
            var partialPlain = TryPartialDecompress(raw, offset, raw.Length - offset);
            if (partialPlain.Length > 0)
            {
                var beforeCount = events.Count;
                ParseCompleteEventBuffer(sessionId, partialPlain, events, allowTrailingTornLine: true);
                for (var i = beforeCount; i < events.Count; i++)
                    recoveredTail.Add(events[i]);
            }
            break;
        }

        if (header is null)
            throw new SessionPersistenceCorruptionException(sessionId, "Missing session header frame.");

        return new JsonlScanResult(
            Header: header,
            Events: events,
            HasTornTail: hasTornTail,
            TruncateByteLength: lastCompleteFrameEnd,
            RecoveredTailEvents: recoveredTail,
            DetectedCompression: JsonlCompressionMode.Zstd);
    }

    private static JsonlScanResult ScanRawJsonl(string sessionId, string filePath, byte[] raw)
    {
        var firstNewline = Array.IndexOf(raw, (byte)'\n');
        if (firstNewline < 0)
            throw new SessionPersistenceCorruptionException(sessionId, "Header line is incomplete.");

        var header = ParseAndValidateHeaderLine(sessionId, filePath, raw.AsSpan(0, firstNewline));
        var events = new List<SessionEvent>();
        long validOffset = firstNewline + 1;
        var pos = firstNewline + 1;
        var hasTornTail = false;

        while (pos < raw.Length)
        {
            var nl = Array.IndexOf(raw, (byte)'\n', pos);
            if (nl < 0)
            {
                hasTornTail = true;
                break;
            }

            var lineSpan = raw.AsSpan(pos, nl - pos);
            var isLastLine = nl + 1 >= raw.Length;

            try
            {
                var ev = DeserializeContiguousEvent(sessionId, lineSpan, events.Count, pos);
                events.Add(ev);
                validOffset = nl + 1;
                pos = nl + 1;
            }
            catch (JsonException) when (isLastLine)
            {
                hasTornTail = true;
                break;
            }
            catch (JsonException ex)
            {
                throw new SessionPersistenceCorruptionException(
                    sessionId,
                    $"Mid-log JSON corruption at byte offset {pos}: {ex.Message}",
                    ex);
            }
        }

        return new JsonlScanResult(
            Header: header,
            Events: events,
            HasTornTail: hasTornTail,
            TruncateByteLength: validOffset,
            RecoveredTailEvents: [],
            DetectedCompression: JsonlCompressionMode.None);
    }

    /// <summary>
    /// Incrementally decodes a truncated Zstd frame via DecompressionStream so complete earlier
    /// blocks are salvaged before the truncated trailing block triggers a ZstdException.
    /// </summary>
    private static byte[] TryPartialDecompress(byte[] raw, int offset, int count)
    {
        using var input = new MemoryStream(raw, offset, count, writable: false);
        using var zstd = new DecompressionStream(input, bufferSize: 4096, leaveOpen: true);
        using var output = new MemoryStream();
        var chunk = new byte[4096];

        try
        {
            while (true)
            {
                var read = zstd.Read(chunk, 0, chunk.Length);
                if (read <= 0) break;
                output.Write(chunk, 0, read);
            }
        }
        catch (Exception ex) when (ex is ZstdException or EndOfStreamException or IOException)
        {
            // Expected at the physical truncation point; keep everything decoded up to this point.
        }

        return output.ToArray();
    }

    private static bool TryFindCompleteFrameSize(string sessionId, ReadOnlySpan<byte> data, out int frameSize)
    {
        nuint result;
        unsafe
        {
            fixed (byte* ptr = data)
            {
                result = Methods.ZSTD_findFrameCompressedSize(ptr, (nuint)data.Length);
            }
        }

        if (Methods.ZSTD_isError(result))
        {
            var errorCode = Methods.ZSTD_getErrorCode(result);
            if (errorCode == ZSTD_ErrorCode.ZSTD_error_srcSize_wrong)
            {
                frameSize = 0;
                return false;
            }

            throw new SessionPersistenceCorruptionException(
                sessionId,
                $"Corrupt Zstd frame descriptor ({errorCode}).");
        }

        if (result > (nuint)data.Length || result > int.MaxValue)
        {
            frameSize = 0;
            return false;
        }

        frameSize = (int)result;
        return true;
    }

    private static JsonlHeaderLine ParseHeaderAndOptionalEvents(
        string sessionId,
        string filePath,
        byte[] plain,
        List<SessionEvent> events)
    {
        var firstNl = Array.IndexOf(plain, (byte)'\n');
        if (firstNl < 0)
            throw new SessionPersistenceCorruptionException(sessionId, "Header frame has no newline terminator.");

        var header = ParseAndValidateHeaderLine(sessionId, filePath, plain.AsSpan(0, firstNl));

        if (firstNl + 1 < plain.Length)
            ParseCompleteEventBuffer(sessionId, plain.AsSpan(firstNl + 1), events, allowTrailingTornLine: false);

        return header;
    }

    private static void ParseCompleteEventBuffer(
        string sessionId,
        ReadOnlySpan<byte> plain,
        List<SessionEvent> events,
        bool allowTrailingTornLine)
    {
        var pos = 0;
        while (pos < plain.Length)
        {
            var relNl = plain[pos..].IndexOf((byte)'\n');
            if (relNl < 0)
            {
                if (allowTrailingTornLine) break;
                throw new SessionPersistenceCorruptionException(
                    sessionId,
                    $"Complete Zstd frame contains unterminated JSONL line at decoded offset {pos}.");
            }

            var line = plain.Slice(pos, relNl);
            try
            {
                var ev = DeserializeContiguousEvent(sessionId, line, events.Count, pos);
                events.Add(ev);
                pos += relNl + 1;
            }
            catch (JsonException ex)
            {
                if (allowTrailingTornLine) break;
                throw new SessionPersistenceCorruptionException(
                    sessionId,
                    $"Invalid JSONL event inside complete Zstd frame at decoded offset {pos}: {ex.Message}",
                    ex);
            }
        }
    }

    private static JsonlHeaderLine ParseAndValidateHeaderLine(
        string sessionId,
        string filePath,
        ReadOnlySpan<byte> lineBytes)
    {
        JsonlHeaderLine parsed;
        try
        {
            parsed = LosslessJson.Deserialize<JsonlHeaderLine>(lineBytes)
                ?? throw new InvalidDataException("Null header envelope.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
        {
            throw new SessionPersistenceCorruptionException(sessionId, $"Invalid header JSON: {ex.Message}", ex);
        }

        if (parsed.Kind != "header" || parsed.Header is null)
            throw new SessionPersistenceCorruptionException(sessionId, "Record 0 is not a valid session header.");

        if (parsed.Header.FormatVersion > SessionEventTypes.CurrentFormatVersion)
            throw new SessionFormatUnsupportedException(sessionId, parsed.Header.FormatVersion, filePath);

        return parsed;
    }

    private static SessionEvent DeserializeContiguousEvent(
        string sessionId,
        ReadOnlySpan<byte> lineBytes,
        int expectedSeq,
        int offset)
    {
        SessionEvent ev;
        try
        {
            ev = LosslessJson.Deserialize<SessionEvent>(lineBytes)
                ?? throw new JsonException("Null session event.");
        }
        catch (InvalidOperationException ex)
        {
            throw new JsonException($"Invalid session event: {ex.Message}", ex);
        }

        if (ev.Seq != expectedSeq)
        {
            throw new SessionPersistenceCorruptionException(
                sessionId,
                $"Non-contiguous seq at offset {offset}: expected {expectedSeq}, found {ev.Seq}.");
        }

        return ev;
    }
}
