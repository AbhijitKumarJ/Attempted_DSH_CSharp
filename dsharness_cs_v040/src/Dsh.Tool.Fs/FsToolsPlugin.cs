using System.Text;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Tools;
using Dsh.Fs;
using Dsh.Llm.Core;
using Dsh.Sandbox.Policy;
using Dsh.Sdk.Server;
using Dsh.Tool.ReadImage;

namespace Dsh.Tool.Fs;

/// <summary>
/// Registers <c>read</c>, <c>write</c>, <c>edit</c> and (optionally) <c>read_image</c>, gated by
/// the plugin's YAML flags. The same plugin powers both <c>sdk-minimal</c> (image only) and
/// <c>dsh-base</c> (full file access).
/// </summary>
public sealed class FsToolsPlugin : IPlugin
{
    public string Name => "@dsh/tool-fs";
    public IReadOnlyList<string> Inject => ["tools", "fs"];

    public async ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var enableRead = true;
        var enableWrite = true;
        var enableEdit = true;
        var enableReadImage = true;

        if (config is IReadOnlyDictionary<string, object?> map)
        {
            if (map.TryGetValue("read", out var r) && r is bool br) enableRead = br;
            if (map.TryGetValue("write", out var w) && w is bool bw) enableWrite = bw;
            if (map.TryGetValue("edit", out var e) && e is bool be) enableEdit = be;
            if (map.TryGetValue("readImage", out var ri) && ri is bool bri) enableReadImage = bri;
        }

        var fs = ctx.Get(FsKeys.FileSystem);
        var tools = ctx.Get(ToolsKeys.Tools);

        if (enableRead) RegisterRead(ctx, fs, tools);
        if (enableWrite) RegisterWrite(ctx, fs, tools);
        if (enableEdit) RegisterEdit(ctx, fs, tools);
        if (enableReadImage)
            await new ReadImageToolPlugin().ApplyAsync(ctx, config).ConfigureAwait(false);
    }

    private static void RegisterRead(HarnessContext ctx, IFileSystem fs, ToolsService tools)
    {
        var tool = ToolBuilder.DefineTool<ReadFileArgs, ReadFileOutput>(
            name: "read",
            description: "Read a UTF-8 text file with 1-based line numbers. Supports offset and limit windowing.",
            isConcurrencySafe: _ => true,
            execute: async (args, runCtx) =>
            {
                var fullPath = await ResolvePathAsync(ctx, runCtx, args.Path).ConfigureAwait(false);
                var canonical = WritableRoots.CanonicalizeTargetPath(fullPath);

                try
                {
                    var outcome = await fs.ReadTextWindowAsync(
                        fullPath,
                        offset: args.Offset ?? 1,
                        limit: args.Limit ?? 2000,
                        ct: runCtx.CancellationToken).ConfigureAwait(false);

                    ctx.Root.Events.Emit(FsKeys.Observed, new FsObservedPayload(
                        canonical, new FsObservation.Present(outcome.Version), runCtx));

                    var formatted = FormatReadWindow(outcome);
                    return new ReadFileOutput(
                        outcome.Path, outcome.Offset, outcome.Lines.Count,
                        outcome.TotalLines, outcome.TruncatedByBytes, formatted);
                }
                catch (HarnessException ex) when (ex.Code == FsErrorCodes.NotFound)
                {
                    ctx.Root.Events.Emit(FsKeys.Observed, new FsObservedPayload(
                        canonical, FsObservation.ConfirmedAbsent, runCtx));
                    throw;
                }
            },
            render: (_, o) => [new TextBlock(o.FormattedContent)]);

        tools.Register(tool);
    }

    private static void RegisterWrite(HarnessContext ctx, IFileSystem fs, ToolsService tools)
    {
        var tool = ToolBuilder.DefineTool<WriteFileArgs, WriteFileOutput>(
            name: "write",
            description: "Create or overwrite a UTF-8 text file atomically. Subject to the session's file sandbox policy.",
            isConcurrencySafe: _ => false,
            execute: async (args, runCtx) =>
            {
                var fullPath = await ResolvePathAsync(ctx, runCtx, args.Path).ConfigureAwait(false);
                var canonical = WritableRoots.CanonicalizeTargetPath(fullPath);

                var guard = await ctx.Root.Events.WaterfallAsync<FsIntentPayload, FsMutationGuard?>(
                    FsKeys.WriteIntent,
                    new FsIntentPayload(canonical, runCtx),
                    () => ValueTask.FromResult<FsMutationGuard?>(FsMutationGuard.None)).ConfigureAwait(false)
                    ?? FsMutationGuard.None;

                var policy = await EscalationHelper.ResolveAndApproveAsync(
                    ctx, runCtx, args.SandboxPermissions, args.Justification).ConfigureAwait(false);

                var outcome = await fs.WriteTextAsync(
                    fullPath, args.Content, guard, policy, runCtx.CancellationToken).ConfigureAwait(false);

                ctx.Root.Events.Emit(FsKeys.Observed, new FsObservedPayload(
                    canonical, new FsObservation.Present(outcome.Version), runCtx));

                return new WriteFileOutput(outcome.Path, outcome.Created, outcome.BytesWritten, outcome.LineCount);
            },
            render: (_, o) =>
            [
                new TextBlock($"{(o.Created ? "Created" : "Wrote")} {o.Path} ({o.LineCount} lines, {o.BytesWritten} bytes).")
            ]);

        tools.Register(tool);
    }

    private static void RegisterEdit(HarnessContext ctx, IFileSystem fs, ToolsService tools)
    {
        var tool = ToolBuilder.DefineTool<EditFileArgs, EditFileOutput>(
            name: "edit",
            description: "Replace exact literal text in an existing UTF-8 file. Fails if old_string is missing or non-unique (unless replace_all=true). Subject to the session's file sandbox policy.",
            isConcurrencySafe: _ => false,
            presentationMeta: (_, o) => new EditPresentationMeta(o.Path, o.Replacements, o.FirstChangedLine, o.DiffPreview),
            execute: async (args, runCtx) =>
            {
                var fullPath = await ResolvePathAsync(ctx, runCtx, args.Path).ConfigureAwait(false);
                var canonical = WritableRoots.CanonicalizeTargetPath(fullPath);

                var guard = await ctx.Root.Events.WaterfallAsync<FsIntentPayload, FsMutationGuard?>(
                    FsKeys.EditIntent,
                    new FsIntentPayload(canonical, runCtx),
                    () => ValueTask.FromResult<FsMutationGuard?>(FsMutationGuard.None)).ConfigureAwait(false)
                    ?? FsMutationGuard.None;

                var policy = await EscalationHelper.ResolveAndApproveAsync(
                    ctx, runCtx, args.SandboxPermissions, args.Justification).ConfigureAwait(false);

                var outcome = await fs.EditTextAsync(
                    fullPath, args.OldString, args.NewString, args.ReplaceAll, guard, policy, runCtx.CancellationToken)
                    .ConfigureAwait(false);

                ctx.Root.Events.Emit(FsKeys.Observed, new FsObservedPayload(
                    canonical, new FsObservation.Present(outcome.Version), runCtx));

                return new EditFileOutput(outcome.Path, outcome.Replacements, outcome.FirstChangedLine, outcome.UnifiedDiffPreview);
            },
            render: (_, o) =>
            [
                new TextBlock($"Edited {o.Path} ({o.Replacements} replacement(s) starting at line {o.FirstChangedLine}):\n{o.DiffPreview}")
            ]);

        tools.Register(tool);
    }

    private static async ValueTask<string> ResolvePathAsync(HarnessContext ctx, ToolRunContext runCtx, string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            throw new HarnessException("'path' must be non-empty.", ToolErrorCodes.InvalidArguments);

        var baseDir = Directory.GetCurrentDirectory();
        if (runCtx.Agent is IAgent agent)
        {
            if (ctx.Root.TryGet(SdkServerSeamKeys.WorkingDirectory, out var wd))
                baseDir = await wd.GetAsync(agent.Session.Id, runCtx.CancellationToken).ConfigureAwait(false);
            else if (!string.IsNullOrWhiteSpace(agent.Session.Header.Cwd) &&
                     !string.Equals(agent.Session.Header.Cwd, "/", StringComparison.Ordinal) &&
                     Directory.Exists(agent.Session.Header.Cwd))
                baseDir = agent.Session.Header.Cwd;
        }

        try
        {
            return Path.IsPathRooted(rawPath)
                ? Path.GetFullPath(rawPath)
                : Path.GetFullPath(Path.Combine(baseDir, rawPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new HarnessException($"Invalid path '{rawPath}': {ex.Message}", ToolErrorCodes.InvalidArguments, ex);
        }
    }

    private static string FormatReadWindow(FileReadOutcome o)
    {
        var sb = new StringBuilder();
        var width = Math.Max(4, o.TotalLines.ToString().Length);
        foreach (var l in o.Lines)
            sb.AppendLine($"{l.LineNumber.ToString().PadLeft(width)} | {l.Text}");

        if (o.TotalLines == 0)
            sb.AppendLine("(empty file)");

        var endLine = o.Lines.Count > 0 ? o.Lines[^1].LineNumber : 0;
        if (o.TruncatedByBytes)
            sb.Append($"[Showing lines {o.Offset}-{endLine} of {o.TotalLines}; truncated by byte cap]");
        else if (endLine < o.TotalLines)
            sb.Append($"[Showing lines {o.Offset}-{endLine} of {o.TotalLines}]");

        return sb.ToString().TrimEnd();
    }
}
