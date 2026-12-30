using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Dsh.Core.Session;

namespace Dsh.Tool.Fs;

public sealed record ReadFileArgs(
    [property: Description("Path to the file to read (absolute or relative to the session working directory).")]
    string Path,
    [property: Description("1-based starting line number (default: 1).")]
    int? Offset = null,
    [property: Description("Maximum number of lines to return (default: 2000).")]
    int? Limit = null);

public sealed record ReadFileOutput(
    string Path,
    int Offset,
    int ReturnedLines,
    int TotalLines,
    bool TruncatedByBytes,
    string FormattedContent);

public sealed record WriteFileArgs(
    [property: Description("Target file path (absolute or relative to the session working directory).")]
    string Path,
    [property: Description("Complete UTF-8 text content to write to the file.")]
    string Content,
    [property: Description("Optional strictly-wider sandbox escalation target: 'workspace-write' or 'danger-full-access'.")]
    string? SandboxPermissions = null,
    [property: Description("Required non-empty justification when requesting wider sandbox_permissions.")]
    string? Justification = null);

public sealed record WriteFileOutput(
    string Path,
    bool Created,
    long BytesWritten,
    int LineCount);

public sealed record EditFileArgs(
    [property: Description("Target file path (absolute or relative to the session working directory).")]
    string Path,
    [property: Description("Exact literal text to find in the file.")]
    string OldString,
    [property: Description("Replacement text.")]
    string NewString,
    [property: Description("Replace all occurrences instead of requiring a unique match (default: false).")]
    bool ReplaceAll = false,
    [property: Description("Optional strictly-wider sandbox escalation target: 'workspace-write' or 'danger-full-access'.")]
    string? SandboxPermissions = null,
    [property: Description("Required non-empty justification when requesting wider sandbox_permissions.")]
    string? Justification = null);

public sealed record EditFileOutput(
    string Path,
    int Replacements,
    int FirstChangedLine,
    string DiffPreview);

public sealed record EditPresentationMeta(
    string Path,
    int Replacements,
    int FirstChangedLine,
    string DiffPreview);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(ReadFileArgs))]
[JsonSerializable(typeof(ReadFileOutput))]
[JsonSerializable(typeof(WriteFileArgs))]
[JsonSerializable(typeof(WriteFileOutput))]
[JsonSerializable(typeof(EditFileArgs))]
[JsonSerializable(typeof(EditFileOutput))]
[JsonSerializable(typeof(EditPresentationMeta))]
public sealed partial class ToolFsJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
