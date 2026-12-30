using Cordis.Net;

namespace Dsh.Fs;

public static class FsErrorCodes
{
    public const string NotFound = "FS_NOT_FOUND";
    public const string PermissionDenied = "FS_PERMISSION_DENIED";
    public const string NotRegularFile = "FS_NOT_REGULAR_FILE";
    public const string NotDirectory = "FS_NOT_DIRECTORY";
    public const string SandboxDenied = "FS_SANDBOX_DENIED";
    public const string NotObserved = "FS_NOT_OBSERVED";
    public const string StaleVersion = "FS_STALE_VERSION";
    public const string AlreadyExists = "FS_ALREADY_EXISTS";
    public const string EditNotFound = "FS_EDIT_NOT_FOUND";
    public const string EditNotUnique = "FS_EDIT_NOT_UNIQUE";
    public const string IoError = "FS_IO_ERROR";
}

public sealed record FsVersion(long Length, long LastWriteUtcTicks, string Sha256Hex);

public abstract record FsObservation
{
    public sealed record Present(FsVersion Version) : FsObservation;
    public sealed record Absent : FsObservation;

    public static readonly Absent ConfirmedAbsent = new();
}

public abstract record FsMutationGuard
{
    public sealed record Unconditional : FsMutationGuard;
    public sealed record CreateIfAbsent : FsMutationGuard;
    public sealed record ReplaceIfVersion(FsVersion ExpectedVersion) : FsMutationGuard;

    public static readonly Unconditional None = new();
    public static readonly CreateIfAbsent CreateOnly = new();
}

public sealed record FsIntentPayload(string CanonicalPath, object? Actor);
public sealed record FsObservedPayload(string CanonicalPath, FsObservation Observation, object? Actor);

public sealed record FileTextLine(int LineNumber, string Text);

public sealed record FileReadOutcome(
    string Path,
    int Offset,
    IReadOnlyList<FileTextLine> Lines,
    int TotalLines,
    bool TruncatedByBytes,
    FsVersion Version);

public sealed record FileWriteOutcome(
    string Path,
    bool Created,
    long BytesWritten,
    int LineCount,
    FsVersion Version);

public sealed record FileEditOutcome(
    string Path,
    int Replacements,
    int FirstChangedLine,
    string UnifiedDiffPreview,
    FsVersion Version);

public interface IFileSystem
{
    ValueTask<FileReadOutcome> ReadTextWindowAsync(
        string fullPath,
        int offset = 1,
        int limit = 2000,
        int maxBytes = 65_536,
        CancellationToken ct = default);

    ValueTask<FileWriteOutcome> WriteTextAsync(
        string fullPath,
        string content,
        FsMutationGuard guard,
        Dsh.Sandbox.Policy.SandboxExecutionPolicy policy,
        CancellationToken ct = default);

    ValueTask<FileEditOutcome> EditTextAsync(
        string fullPath,
        string oldString,
        string newString,
        bool replaceAll,
        FsMutationGuard guard,
        Dsh.Sandbox.Policy.SandboxExecutionPolicy policy,
        CancellationToken ct = default);
}

public static class FsKeys
{
    public static readonly ServiceKey<IFileSystem> FileSystem = new("fs");
    public static readonly EventKey<FsIntentPayload, FsMutationGuard?> WriteIntent = new("fs/write-intent");
    public static readonly EventKey<FsIntentPayload, FsMutationGuard?> EditIntent = new("fs/edit-intent");
    public static readonly EventKey<FsObservedPayload> Observed = new("fs/observed");
}
