using Cordis.Net;
using Dsh.Compaction.Basic;
using Dsh.Core.Commands;

namespace Dsh.Presets;

/// <summary>
/// Human-facing `/compact` slash command over the backend-independent compaction seam.
/// </summary>
public sealed class CompactCommandPlugin : IPlugin
{
    public const string Usage = "Usage: /compact (no arguments)";

    public string Name => "@deepseek-ai/dsh-command-compact";
    public IReadOnlyList<string> Inject => ["commands", "compaction"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var commands = ctx.Get(CommandKeys.Commands);
        var compaction = ctx.Get(CompactionKeys.Compaction);

        commands.Register(new CommandDefinition(
            Descriptor: new CommandDescriptor(
                Name: "compact",
                BuiltinId: "compact",
                Description: "Compact older conversation history"),
            Handler: async invocation =>
            {
                if (!string.IsNullOrWhiteSpace(invocation.RawArgs))
                    return new CommandOutcome(Success: false, Text: Usage);

                try
                {
                    var result = await compaction
                        .CompactNowAsync(invocation.Agent, ct: invocation.CancellationToken)
                        .ConfigureAwait(false);
                    if (result is null)
                        return new CommandOutcome(Success: true, Text: "No compactable history yet.");

                    return new CommandOutcome(
                        Success: true,
                        Text: $"Compacted {result.ShadowedSeqs.Count} history items (~{result.ShadowedTokenCount} tokens).");
                }
                catch (OperationCanceledException) when (invocation.CancellationToken.IsCancellationRequested)
                {
                    return new CommandOutcome(Success: false, Text: "Compaction cancelled.");
                }
                catch (ManualCompactionException ex)
                {
                    return ExpectedFailure(ex);
                }
            }));

        return ValueTask.CompletedTask;
    }

    private static CommandOutcome ExpectedFailure(ManualCompactionException error)
    {
        var text = error.Code switch
        {
            "busy" => "Compaction is unavailable because this process has an active compaction, or the agent is not idle.",
            "cancelled" => "Compaction cancelled.",
            "changed" => "The history selected for compaction changed before it could be replaced. The attempt is recorded in the session log.",
            "summary" => "Compaction could not produce a useful summary. The attempt is recorded in the session log.",
            "commit" => "Compaction did not finish cleanly; some session history may have changed. Inspect the current session state before retrying.",
            "persistence" => "Compaction finished, but the session could not be saved.",
            _ => error.Message
        };
        return new CommandOutcome(Success: false, Text: text);
    }
}
