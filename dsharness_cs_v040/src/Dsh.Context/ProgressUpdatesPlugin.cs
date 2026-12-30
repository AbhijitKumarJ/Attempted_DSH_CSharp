using Cordis.Net;
using Dsh.Core.SystemPrompt;

namespace Dsh.Context;

/// <summary>
/// Opt-in progress guidance plugin ported from <c>@deepseek-ai/dsh-progress-updates</c>.
/// </summary>
public sealed class ProgressUpdatesPlugin : IPlugin
{
    public const string SectionId = "behavior:progress-updates";
    public const string GuidanceText =
        "Send the user a 1–2 sentence update before starting and at natural checkpoints so they can follow along. Say what you just found or finished, and what you're doing next.";

    public string Name => "@deepseek-ai/dsh-progress-updates";
    public IReadOnlyList<string> Inject => ["systemPrompt"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var prompt = ctx.Get(SystemPromptKeys.SystemPrompt);
        prompt.RegisterSection(new PromptSection(
            Id: SectionId,
            Content: GuidanceText,
            Priority: 20,
            Interpolate: false));
        return ValueTask.CompletedTask;
    }
}
