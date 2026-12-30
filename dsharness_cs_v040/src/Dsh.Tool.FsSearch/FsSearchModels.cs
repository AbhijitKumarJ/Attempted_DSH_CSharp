using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Dsh.Core.Session;

namespace Dsh.Tool.FsSearch;

public sealed record GlobArgs(
    [property: Description("Glob pattern to match relative file paths (e.g. '**/*.cs', 'src/**/*.ts').")]
    string Pattern,
    [property: Description("Root directory to search (defaults to session working directory).")]
    string? Path = null,
    [property: Description("Maximum number of paths to return (default: 200).")]
    int? MaxResults = null);

public sealed record GlobOutput(
    string Root,
    IReadOnlyList<string> Matches,
    bool Truncated);

public sealed record GrepArgs(
    [property: Description("Regular expression pattern to search for.")]
    string Pattern,
    [property: Description("File or directory path to search (defaults to session working directory).")]
    string? Path = null,
    [property: Description("Optional file glob filter (e.g. '*.cs', '**/*.json').")]
    string? Glob = null,
    [property: Description("Case-insensitive search (default: false).")]
    bool IgnoreCase = false,
    [property: Description("Return only matching file paths (default: false).")]
    bool FilesOnly = false,
    [property: Description("Maximum number of matches to return (default: 200).")]
    int? MaxMatches = null);

public sealed record GrepMatch(string File, int Line, string Text);

public sealed record GrepOutput(
    string Root,
    IReadOnlyList<GrepMatch> Matches,
    IReadOnlyList<string> MatchingFiles,
    bool Truncated,
    string Engine);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(GlobArgs))]
[JsonSerializable(typeof(GlobOutput))]
[JsonSerializable(typeof(GrepArgs))]
[JsonSerializable(typeof(GrepMatch))]
[JsonSerializable(typeof(GrepOutput))]
public sealed partial class FsSearchJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
