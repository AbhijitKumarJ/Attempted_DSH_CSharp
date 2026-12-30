using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Scope;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;
using Dsh.Sdk.Server;

namespace Dsh.Interaction.UserQuestions;

public static class UserQuestionErrorCodes
{
    public const string EmptyQuestions = "EMPTY_QUESTIONS";
    public const string BadIntent = "BAD_INTENT";
    public const string BadAnswer = "BAD_ANSWER";
    public const string NoProvider = "NO_PROVIDER";
    public const string AskAborted = "ASK_ABORTED";
    public const string AskCancelled = "ASK_CANCELLED";
    public const string CallerNotLive = "CALLER_NOT_LIVE";
    public const string ProviderError = "PROVIDER_ERROR";
}

public static class UserQuestionKeys
{
    public static readonly ServiceKey<UserQuestionService> UserQuestions = new("userQuestions");
}

public sealed record UserQuestionAskRequest(
    IReadOnlyList<SdkUserQuestionItem> Questions,
    IAgent? Agent = null,
    CancellationToken CancellationToken = default);

public sealed record UserQuestionAnswerBatch(
    IReadOnlyList<SdkUserQuestionAnswerItem> Answers);

public sealed class UserQuestionsPlugin : IPlugin
{
    public string Name => "@dsh/user-questions";

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ctx.Provide(UserQuestionKeys.UserQuestions, new UserQuestionService(ctx));
        return ValueTask.CompletedTask;
    }
}

public sealed class UserQuestionService(HarnessContext defContext) : HarnessService(defContext)
{
    /// <summary>
    /// Validates questions and intents, dispatches through the scoped waterfall, and validates the answer batch.
    /// </summary>
    public async ValueTask<UserQuestionAnswerBatch> AskAsync(UserQuestionAskRequest request)
    {
        if (request.CancellationToken.IsCancellationRequested)
            throw new HarnessException("User question aborted before dispatch.", UserQuestionErrorCodes.AskAborted);

        ValidateQuestions(request.Questions);

        if (request.Agent is { } agent && DefContext.TryGet(AgentKeys.Agents, out var registry))
        {
            var live = registry.Get(agent.Session.Id);
            if (live is not null && !ReferenceEquals(live, agent))
            {
                throw new HarnessException(
                    "User question caller is not the live agent instance for this session.",
                    UserQuestionErrorCodes.CallerNotLive);
            }
        }

        if (request.Agent is null)
        {
            throw new HarnessException(
                "No interactive user-question channel is available without a live agent.",
                UserQuestionErrorCodes.NoProvider);
        }

        var scopeKey = ScopeRuntime.ScopeOf(request.Agent.Context) ?? request.Agent.Id;
        var carrier = ScopeRuntime.Target<object>(scopeKey);
        var payload = new UserQuestionWaterfallPayload(
            Agent: request.Agent,
            Questions: request.Questions,
            CancellationToken: request.CancellationToken);

        SdkUserQuestionResult? rawResult;
        try
        {
            rawResult = await DefContext.Root.Events.WaterfallAsync<UserQuestionWaterfallPayload, SdkUserQuestionResult?>(
                SdkServerSeamKeys.UserQuestionRequest,
                payload,
                () => ValueTask.FromResult<SdkUserQuestionResult?>(null),
                carrier).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw new HarnessException("User question aborted while awaiting answer.", UserQuestionErrorCodes.AskAborted, ex);
        }
        catch (HarnessException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new HarnessException($"User question provider failed: {ex.Message}", UserQuestionErrorCodes.ProviderError, ex);
        }

        if (rawResult is null)
        {
            throw new HarnessException(
                "No user-question provider is mounted or enabled for this session.",
                UserQuestionErrorCodes.NoProvider);
        }

        if (rawResult.Cancelled == true)
        {
            throw new HarnessException("The user dismissed the question without answering.", UserQuestionErrorCodes.AskCancelled);
        }

        return ValidateAnswerBatch(request.Questions, rawResult.Answers);
    }

    private static void ValidateQuestions(IReadOnlyList<SdkUserQuestionItem> questions)
    {
        if (questions is null || questions.Count == 0)
            throw new HarnessException("At least one question is required.", UserQuestionErrorCodes.EmptyQuestions);

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var q in questions)
        {
            if (string.IsNullOrWhiteSpace(q.Id))
                throw new HarnessException("Every question must have a non-empty id.", UserQuestionErrorCodes.EmptyQuestions);
            if (!seenIds.Add(q.Id))
                throw new HarnessException($"Duplicate question id '{q.Id}'.", UserQuestionErrorCodes.EmptyQuestions);
            if (string.IsNullOrWhiteSpace(q.Question))
                throw new HarnessException($"Question '{q.Id}' must have non-empty text.", UserQuestionErrorCodes.EmptyQuestions);

            if (q.Intent is { } intent)
                ValidateIntent(q, intent, questions.Count);
        }
    }

    private static void ValidateIntent(SdkUserQuestionItem q, SdkUserQuestionIntent intent, int batchCount)
    {
        var optionLabels = (q.Options ?? []).Select(o => o.Label).ToHashSet(StringComparer.Ordinal);

        if (intent.Kind == "plan-review")
        {
            if (string.IsNullOrWhiteSpace(q.Detail))
                throw new HarnessException("plan-review intent requires non-empty plan markdown in 'detail'.", UserQuestionErrorCodes.BadIntent);
            if (string.IsNullOrWhiteSpace(intent.Approve) || !optionLabels.Contains(intent.Approve))
                throw new HarnessException(
                    $"plan-review approve label '{intent.Approve}' must match one of the question's options.",
                    UserQuestionErrorCodes.BadIntent);
        }
        else if (intent.Kind == "approval")
        {
            if (batchCount != 1 || q.MultiSelect == true || string.IsNullOrWhiteSpace(q.Detail))
                throw new HarnessException("approval intent requires a single blocking single-select question with detail.", UserQuestionErrorCodes.BadIntent);
            if (string.IsNullOrWhiteSpace(intent.Approve) || string.IsNullOrWhiteSpace(intent.Reject))
                throw new HarnessException("approval intent requires distinct approve and reject labels.", UserQuestionErrorCodes.BadIntent);
        }
        else
        {
            throw new HarnessException($"Unsupported presentation intent kind '{intent.Kind}'.", UserQuestionErrorCodes.BadIntent);
        }
    }

    private static UserQuestionAnswerBatch ValidateAnswerBatch(
        IReadOnlyList<SdkUserQuestionItem> questions,
        IReadOnlyList<SdkUserQuestionAnswerItem>? answers)
    {
        if (answers is null)
            throw new HarnessException("Answer payload is missing 'answers'.", UserQuestionErrorCodes.BadAnswer);

        var expectedIds = questions.ToDictionary(q => q.Id, StringComparer.Ordinal);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var ans in answers)
        {
            if (!expectedIds.TryGetValue(ans.Id, out var q))
                throw new HarnessException($"Unexpected answer for unknown question id '{ans.Id}'.", UserQuestionErrorCodes.BadAnswer);
            if (!seenIds.Add(ans.Id))
                throw new HarnessException($"Duplicate answer for question id '{ans.Id}'.", UserQuestionErrorCodes.BadAnswer);

            var selected = ans.Selected ?? [];
            if (q.MultiSelect != true && selected.Count > 1)
                throw new HarnessException($"Single-select question '{q.Id}' received multiple selections.", UserQuestionErrorCodes.BadAnswer);

            if (q.Options is { Count: > 0 } opts && selected.Count > 0)
            {
                var allowed = opts.Select(o => o.Label).ToHashSet(StringComparer.Ordinal);
                foreach (var choice in selected)
                {
                    if (!allowed.Contains(choice))
                        throw new HarnessException($"Selected option '{choice}' is not valid for question '{q.Id}'.", UserQuestionErrorCodes.BadAnswer);
                }
            }
        }

        if (seenIds.Count != expectedIds.Count)
        {
            var missing = expectedIds.Keys.Except(seenIds, StringComparer.Ordinal);
            throw new HarnessException($"Missing answers for question id(s): {string.Join(", ", missing)}.", UserQuestionErrorCodes.BadAnswer);
        }

        return new UserQuestionAnswerBatch(answers);
    }
}
