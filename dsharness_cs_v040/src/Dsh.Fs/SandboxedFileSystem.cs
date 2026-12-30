using System.Security.Cryptography;
using System.Text;
using Cordis.Net;
using Dsh.Llm.Core;
using Dsh.Sandbox.Policy;

namespace Dsh.Fs;

/// <summary>Provides the sandboxed <c>ctx.fs</c> seam for <c>dsh-base</c>.</summary>
public sealed class SandboxedFileSystemPlugin : IPlugin
{
    public string Name => "@dsh/fs-sandbox";

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ctx.Provide(FsKeys.FileSystem, new SandboxedFileSystem());
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Alias plugin for <c>sdk-minimal</c> compatibility: provides the same <c>ctx.fs</c> seam.
/// </summary>
public sealed class LocalFileSystemPlugin : IPlugin
{
    public string Name => "@dsh/fs-local";

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ctx.Provide(FsKeys.FileSystem, new SandboxedFileSystem());
        return ValueTask.CompletedTask;
    }
}

public sealed class SandboxedFileSystem : IFileSystem
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public async ValueTask<FileReadOutcome> ReadTextWindowAsync(
        string fullPath,
        int offset = 1,
        int limit = 2000,
        int maxBytes = 65_536,
        CancellationToken ct = default)
    {
        var path = Path.GetFullPath(fullPath);
        if (Directory.Exists(path))
            throw new HarnessException($"'{path}' is a directory, not a regular file.", FsErrorCodes.NotRegularFile);
        if (!File.Exists(path))
            throw new HarnessException($"File not found: '{path}'.", FsErrorCodes.NotFound);

        byte[] rawBytes;
        try
        {
            rawBytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new HarnessException($"Permission denied reading '{path}'.", FsErrorCodes.PermissionDenied, ex);
        }
        catch (IOException ex)
        {
            throw new HarnessException($"I/O error reading '{path}': {ex.Message}", FsErrorCodes.IoError, ex);
        }

        var version = ComputeVersion(path, rawBytes);
        var text = Encoding.UTF8.GetString(rawBytes);

        var startLine = Math.Max(1, offset);
        var maxLines = Math.Max(1, limit);
        var selected = new List<FileTextLine>();
        var totalLines = 0;
        var accumulatedBytes = 0;
        var truncatedByBytes = false;

        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            totalLines++;
            if (totalLines < startLine || selected.Count >= maxLines || truncatedByBytes)
                continue;

            var lineBytes = Encoding.UTF8.GetByteCount(line) + 1;
            if (selected.Count > 0 && accumulatedBytes + lineBytes > maxBytes)
            {
                truncatedByBytes = true;
                continue; // Continue scanning so totalLines remains exact.
            }

            selected.Add(new FileTextLine(totalLines, line));
            accumulatedBytes += lineBytes;
        }

        return new FileReadOutcome(path, startLine, selected, totalLines, truncatedByBytes, version);
    }

    public async ValueTask<FileWriteOutcome> WriteTextAsync(
        string fullPath,
        string content,
        FsMutationGuard guard,
        SandboxExecutionPolicy policy,
        CancellationToken ct = default)
    {
        var path = Path.GetFullPath(fullPath);
        AssertWritePermitted(path, policy);

        if (Directory.Exists(path))
            throw new HarnessException($"Cannot overwrite directory '{path}'.", FsErrorCodes.NotRegularFile);

        var exists = File.Exists(path);
        await VerifyGuardAsync(path, exists, guard, ct).ConfigureAwait(false);

        var parentDir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        var bytes = Utf8NoBom.GetBytes(content);
        await AtomicWriteBytesAsync(path, bytes, ct).ConfigureAwait(false);

        var version = ComputeVersion(path, bytes);
        var lineCount = CountLines(content);
        return new FileWriteOutcome(path, Created: !exists, bytes.LongLength, lineCount, version);
    }

    public async ValueTask<FileEditOutcome> EditTextAsync(
        string fullPath,
        string oldString,
        string newString,
        bool replaceAll,
        FsMutationGuard guard,
        SandboxExecutionPolicy policy,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(oldString))
            throw new HarnessException("'old_string' must be non-empty.", FsErrorCodes.EditNotFound);
        if (string.Equals(oldString, newString, StringComparison.Ordinal))
            throw new HarnessException("'new_string' must differ from 'old_string'.", FsErrorCodes.EditNotFound);

        var path = Path.GetFullPath(fullPath);
        AssertWritePermitted(path, policy);

        if (Directory.Exists(path))
            throw new HarnessException($"'{path}' is a directory, not a regular file.", FsErrorCodes.NotRegularFile);
        if (!File.Exists(path))
            throw new HarnessException($"File not found: '{path}'.", FsErrorCodes.NotFound);

        var originalBytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        await VerifyGuardAsync(path, exists: true, guard, ct, originalBytes).ConfigureAwait(false);

        var originalText = Encoding.UTF8.GetString(originalBytes);
        var firstIdx = originalText.IndexOf(oldString, StringComparison.Ordinal);
        if (firstIdx < 0)
            throw new HarnessException($"'old_string' was not found in '{path}'.", FsErrorCodes.EditNotFound);

        var secondIdx = originalText.IndexOf(oldString, firstIdx + oldString.Length, StringComparison.Ordinal);
        if (!replaceAll && secondIdx >= 0)
        {
            throw new HarnessException(
                $"'old_string' matched multiple locations in '{path}'. Provide more surrounding context or set replace_all=true.",
                FsErrorCodes.EditNotUnique);
        }

        var firstChangedLine = 1 + originalText.AsSpan(0, firstIdx).Count('\n');
        int replacements;
        string updatedText;
        if (replaceAll)
        {
            var sb = new StringBuilder(originalText.Length);
            var pos = 0;
            replacements = 0;
            while (true)
            {
                var next = originalText.IndexOf(oldString, pos, StringComparison.Ordinal);
                if (next < 0)
                {
                    sb.Append(originalText.AsSpan(pos));
                    break;
                }

                sb.Append(originalText.AsSpan(pos, next - pos));
                sb.Append(newString);
                pos = next + oldString.Length;
                replacements++;
            }
            updatedText = sb.ToString();
        }
        else
        {
            replacements = 1;
            updatedText = string.Concat(
                originalText.AsSpan(0, firstIdx),
                newString,
                originalText.AsSpan(firstIdx + oldString.Length));
        }

        var updatedBytes = Utf8NoBom.GetBytes(updatedText);
        await AtomicWriteBytesAsync(path, updatedBytes, ct).ConfigureAwait(false);

        var version = ComputeVersion(path, updatedBytes);
        var preview = BuildCompactDiff(oldString, newString, firstChangedLine);
        return new FileEditOutcome(path, replacements, firstChangedLine, preview, version);
    }

    private static void AssertWritePermitted(string targetPath, SandboxExecutionPolicy policy)
    {
        if (policy.Mode == SandboxMode.DangerFullAccess)
            return;

        if (policy.Mode == SandboxMode.ReadOnly)
        {
            throw new HarnessException(
                $"Sandbox denied write to '{targetPath}' under read-only policy. Retry with sandbox_permissions='workspace-write' (or 'danger-full-access') and a justification if approval is appropriate.",
                FsErrorCodes.SandboxDenied);
        }

        var roots = WritableRoots.Resolve(policy);
        if (!WritableRoots.IsWithinRoots(targetPath, roots))
        {
            throw new HarnessException(
                $"Sandbox denied write to '{targetPath}': outside workspace-write roots ({policy.WorkspaceRoot}). Retry with sandbox_permissions='danger-full-access' and a justification if approval is appropriate.",
                FsErrorCodes.SandboxDenied);
        }
    }

    private static async ValueTask VerifyGuardAsync(
        string path,
        bool exists,
        FsMutationGuard guard,
        CancellationToken ct,
        byte[]? cachedBytes = null)
    {
        switch (guard)
        {
            case FsMutationGuard.Unconditional:
                return;

            case FsMutationGuard.CreateIfAbsent:
                if (exists)
                {
                    throw new HarnessException(
                        $"Target '{path}' already exists; read the file before overwriting it.",
                        FsErrorCodes.NotObserved);
                }
                return;

            case FsMutationGuard.ReplaceIfVersion rv:
                if (!exists)
                    throw new HarnessException($"Target '{path}' no longer exists on disk.", FsErrorCodes.StaleVersion);

                var currentBytes = cachedBytes ?? await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
                var currentVersion = ComputeVersion(path, currentBytes);
                if (!string.Equals(currentVersion.Sha256Hex, rv.ExpectedVersion.Sha256Hex, StringComparison.Ordinal))
                {
                    throw new HarnessException(
                        $"Target '{path}' changed on disk since it was last read. Re-read before editing.",
                        FsErrorCodes.StaleVersion);
                }
                return;
        }
    }

    private static async ValueTask AtomicWriteBytesAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(path) ?? ".";
        var tmp = Path.Combine(dir, $".dsh-tmp-{Guid.NewGuid():N}");
        try
        {
            await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new HarnessException($"Permission denied writing '{path}'.", FsErrorCodes.PermissionDenied, ex);
        }
        catch (IOException ex)
        {
            throw new HarnessException($"I/O error writing '{path}': {ex.Message}", FsErrorCodes.IoError, ex);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private static FsVersion ComputeVersion(string path, byte[] bytes)
    {
        var info = new FileInfo(path);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return new FsVersion(bytes.LongLength, info.LastWriteTimeUtc.Ticks, hash);
    }

    private static int CountLines(string text)
    {
        if (text.Length == 0) return 0;
        var count = 1 + text.AsSpan().Count('\n');
        return text.EndsWith('\n') ? count - 1 : count;
    }

    private static string BuildCompactDiff(string oldStr, string newStr, int startLine)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"@@ line {startLine} @@");
        foreach (var l in oldStr.Split('\n').Take(10)) sb.AppendLine($"- {l.TrimEnd('\r')}");
        foreach (var l in newStr.Split('\n').Take(10)) sb.AppendLine($"+ {l.TrimEnd('\r')}");
        return sb.ToString().TrimEnd();
    }
}
