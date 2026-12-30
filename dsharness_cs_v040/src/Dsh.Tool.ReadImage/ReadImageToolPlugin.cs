using System.ComponentModel;
using System.Globalization;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Session.WorkingDirectory;

namespace Dsh.Tool.ReadImage;

public sealed record ReadImageConfig(
    string? AttachmentsDirectory = null,
    long MaxBytes = 10 * 1024 * 1024);

public sealed record ReadImageArgs(
    [property: Description("Path to a PNG, JPEG, GIF, or WebP image file (absolute or relative to the current working directory).")]
    string Path);

public sealed record ReadImageOutput(
    string AttachmentId,
    string MediaType,
    long ByteLength,
    string Path);

public sealed class ReadImageToolPlugin : IPlugin
{
    private const long DefaultMaxBytes = 10 * 1024 * 1024;

    public string Name => "@dsh/tool-read-image";
    public IReadOnlyList<string> Inject => ["tools"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cfg = ParseConfig(config);
        var attachmentsDir = Path.GetFullPath(cfg.AttachmentsDirectory!);
        var tools = ctx.Get(ToolsKeys.Tools);

        tools.Register(ToolBuilder.DefineTool<ReadImageArgs, ReadImageOutput>(
            name: "read_image",
            description: "Read a PNG, JPEG, GIF, or WebP image from disk and store it as an attachment block.",
            isConcurrencySafe: _ => true,
            execute: async (args, runContext) =>
            {
                if (string.IsNullOrWhiteSpace(args.Path))
                    throw new HarnessException("'path' is required.", ToolErrorCodes.InvalidArguments);

                var baseDir = ResolveBaseDirectory(ctx, runContext);
                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(args.Path, baseDir);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    throw new HarnessException($"Invalid image path '{args.Path}': {ex.Message}", ToolErrorCodes.InvalidArguments, ex);
                }

                if (!File.Exists(fullPath))
                    throw new HarnessException($"Image file does not exist: '{fullPath}'.", ToolErrorCodes.ExecutionFailed);

                var bytes = await ReadBoundedBytesAsync(fullPath, cfg.MaxBytes, runContext.CancellationToken).ConfigureAwait(false);
                if (!TryDetectImageFormat(bytes, out var mediaType, out var extension))
                {
                    throw new HarnessException(
                        $"Unsupported or invalid image format for '{fullPath}'. Only PNG, JPEG, GIF, and WebP are supported.",
                        ToolErrorCodes.InvalidArguments);
                }

                Directory.CreateDirectory(attachmentsDir);
                var attachmentId = $"att_{Guid.NewGuid():N}{extension}";
                var attachmentPath = Path.Combine(attachmentsDir, attachmentId);

                await using (var outStream = new FileStream(
                    attachmentPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    useAsync: true))
                {
                    await outStream.WriteAsync(bytes, runContext.CancellationToken).ConfigureAwait(false);
                }

                return new ReadImageOutput(attachmentId, mediaType, bytes.LongLength, fullPath);
            },
            render: (_, output) =>
            [
                new ImageBlock(output.AttachmentId, output.MediaType),
                new TextBlock($"Loaded image '{output.Path}' ({output.MediaType}, {output.ByteLength} bytes) as attachment '{output.AttachmentId}'.")
            ]));

        return ValueTask.CompletedTask;
    }

    private static ReadImageConfig ParseConfig(object? config)
    {
        if (config is ReadImageConfig typed)
        {
            if (typed.MaxBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(config), "MaxBytes must be positive.");
            var dir = string.IsNullOrWhiteSpace(typed.AttachmentsDirectory)
                ? DefaultAttachmentsDirectory()
                : typed.AttachmentsDirectory;
            return typed with { AttachmentsDirectory = dir };
        }

        if (config is null)
            return new ReadImageConfig(DefaultAttachmentsDirectory(), DefaultMaxBytes);

        if (config is not IReadOnlyDictionary<string, object?> map)
            throw new ArgumentException("ReadImageConfig or YAML config map is required.", nameof(config));

        var attachmentsDir = ReadNonEmptyString(map, "attachmentsDir")
            ?? ReadNonEmptyString(map, "attachmentsDirectory")
            ?? DefaultAttachmentsDirectory();

        var maxBytes = DefaultMaxBytes;
        if (map.TryGetValue("maxBytes", out var rawMaxBytes) && rawMaxBytes is not null)
        {
            maxBytes = Convert.ToInt64(rawMaxBytes, CultureInfo.InvariantCulture);
            if (maxBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(config), "maxBytes must be positive.");
        }

        return new ReadImageConfig(attachmentsDir, maxBytes);
    }

    private static string DefaultAttachmentsDirectory()
    {
        var dshHome = Environment.GetEnvironmentVariable("DSH_HOME");
        if (!string.IsNullOrWhiteSpace(dshHome))
            return Path.Combine(Path.GetFullPath(dshHome), "attachments", "v1");

        var home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return Path.Combine(Path.GetFullPath(home), ".dsh", "attachments", "v1");
    }

    private static string? ReadNonEmptyString(IReadOnlyDictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var raw) && raw is string s && !string.IsNullOrWhiteSpace(s)
            ? s
            : null;

    private static string ResolveBaseDirectory(HarnessContext ctx, ToolRunContext runContext)
    {
        if (ctx.TryGet(WorkingDirectoryKeys.WorkingDirectory, out var wd))
        {
            return runContext.Agent is IAgent ag
                ? wd.Get(ag.Session)
                : wd.DefaultWorkingDirectory;
        }

        if (runContext.Agent is IAgent agent
            && !string.IsNullOrWhiteSpace(agent.Session.Header.Cwd)
            && !string.Equals(agent.Session.Header.Cwd, "/", StringComparison.Ordinal)
            && Directory.Exists(agent.Session.Header.Cwd))
        {
            return agent.Session.Header.Cwd;
        }

        return Environment.CurrentDirectory;
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(string fullPath, long maxBytes, CancellationToken ct)
    {
        var info = new FileInfo(fullPath);
        if (info.Length > maxBytes)
        {
            throw new HarnessException(
                $"Image file '{fullPath}' ({info.Length} bytes) exceeds maximum allowed size of {maxBytes} bytes.",
                ToolErrorCodes.InvalidArguments);
        }

        await using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);

        using var ms = new MemoryStream((int)Math.Min(info.Length, maxBytes));
        var buffer = new byte[Math.Min(81920, (int)Math.Min(maxBytes + 1, 81920))];
        long total = 0;

        while (true)
        {
            var remainingAllowed = (int)Math.Min(buffer.Length, (maxBytes + 1) - total);
            if (remainingAllowed <= 0)
                break;

            var read = await stream.ReadAsync(buffer.AsMemory(0, remainingAllowed), ct).ConfigureAwait(false);
            if (read == 0)
                break;

            total += read;
            if (total > maxBytes)
            {
                throw new HarnessException(
                    $"Image file '{fullPath}' exceeds maximum allowed size of {maxBytes} bytes.",
                    ToolErrorCodes.InvalidArguments);
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private static bool TryDetectImageFormat(ReadOnlySpan<byte> bytes, out string mediaType, out string extension)
    {
        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (bytes.Length >= 8
            && bytes[0] == 0x89
            && bytes[1] == 0x50
            && bytes[2] == 0x4E
            && bytes[3] == 0x47
            && bytes[4] == 0x0D
            && bytes[5] == 0x0A
            && bytes[6] == 0x1A
            && bytes[7] == 0x0A)
        {
            mediaType = "image/png";
            extension = ".png";
            return true;
        }

        // JPEG: FF D8 FF
        if (bytes.Length >= 3
            && bytes[0] == 0xFF
            && bytes[1] == 0xD8
            && bytes[2] == 0xFF)
        {
            mediaType = "image/jpeg";
            extension = ".jpg";
            return true;
        }

        // GIF: "GIF87a" or "GIF89a"
        if (bytes.Length >= 6
            && bytes[0] == (byte)'G'
            && bytes[1] == (byte)'I'
            && bytes[2] == (byte)'F'
            && bytes[3] == (byte)'8'
            && (bytes[4] == (byte)'7' || bytes[4] == (byte)'9')
            && bytes[5] == (byte)'a')
        {
            mediaType = "image/gif";
            extension = ".gif";
            return true;
        }

        // WebP: "RIFF" at 0..4 and "WEBP" at 8..12
        if (bytes.Length >= 12
            && bytes[0] == (byte)'R'
            && bytes[1] == (byte)'I'
            && bytes[2] == (byte)'F'
            && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W'
            && bytes[9] == (byte)'E'
            && bytes[10] == (byte)'B'
            && bytes[11] == (byte)'P')
        {
            mediaType = "image/webp";
            extension = ".webp";
            return true;
        }

        mediaType = string.Empty;
        extension = string.Empty;
        return false;
    }
}
