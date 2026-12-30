using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;

namespace Dsh.Interaction.UserQuestions;

public sealed record AskQuestionOptionInput(
    [property: Description("User-facing selectable option label.")]
    string Label,
    [property: Description("Optional brief explanation of this choice.")]
    string? Description = null);

public sealed record AskQuestionItemInput(
    [property: Description("Stable identifier for this question, echoed back in answers.")]
    string Id,
    [property: Description("The question to present to the user.")]
    string Question,
    [property: Description("Optional short heading label.")]
    string? Header = null,
    [property: Description("Optional list of selectable choices.")]
    IReadOnlyList<AskQuestionOptionInput>? Options = null,
    [property: Description("Set true to allow selecting multiple options (default: false).")]
    bool MultiSelect = false);

public sealed record AskUserQuestionToolArgs(
    [property: Description("Ordered list of structured questions to ask the user.")]
    IReadOnlyList<AskQuestionItemInput> Questions);

public sealed record AskUserQuestionToolOutput(
    IReadOnlyList<SdkUserQuestionAnswerItem> Answers);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(AskQuestionOptionInput))]
[JsonSerializable(typeof(AskQuestionItemInput))]
[JsonSerializable(typeof(AskUserQuestionToolArgs))]
[JsonSerializable(typeof(AskUserQuestionToolOutput))]
public sealed partial class UserQuestionsJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}

public sealed class AskUserQuestionToolPlugin : IPlugin
{
    public string Name => "@dsh/tool-ask-user";
    public IReadOnlyList<string> Inject => ["tools", "userQuestions"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var userQuestions = ctx.Get(UserQuestionKeys.UserQuestions);
        var tools = ctx.Get(ToolsKeys.Tools);

        tools.Register(ToolBuilder.DefineTool<AskUserQuestionToolArgs, AskUserQuestionToolOutput>(
            name: "ask_user_question",
            description: "Ask the user one or more structured questions when user-owned decisions or ambiguity cannot be resolved by inspecting the workspace.",
            isConcurrencySafe: _ => false,
            execute: async (args, runCtx) =>
            {
                var items = (args.Questions ?? []).Select(q => new SdkUserQuestionItem(
                    Id: q.Id,
                    Question: q.Question,
                    Header: q.Header,
                    Options: q.Options?.Select(o => new SdkUserQuestionOption(o.Label, o.Description)).ToList(),
                    MultiSelect: q.MultiSelect)).ToList();

                var batch = await userQuestions.AskAsync(new UserQuestionAskRequest(
                    Questions: items,
                    Agent: runCtx.Agent as IAgent,
                    CancellationToken: runCtx.CancellationToken)).ConfigureAwait(false);

                return new AskUserQuestionToolOutput(batch.Answers);
            },
            render: (_, output) =>
            {
                var sb = new StringBuilder("User answers:");
                foreach (var ans in output.Answers)
                {
                    sb.AppendLine();
                    var parts = new List<string>();
                    if (ans.Selected is { Count: > 0 }) parts.Add(string.Join(", ", ans.Selected));
                    if (!string.IsNullOrWhiteSpace(ans.Custom)) parts.Add($"Custom: {ans.Custom}");
                    var text = parts.Count > 0 ? string.Join(" | ", parts) : "(skipped)";
                    sb.Append($"- {ans.Id}: {text}");
                }
                return [new TextBlock(sb.ToString())];
            }));

        return ValueTask.CompletedTask;
    }
}
