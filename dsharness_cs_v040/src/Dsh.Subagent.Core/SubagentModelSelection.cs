using Dsh.Core.Agent;

namespace Dsh.Subagent.Core;

/// <summary>
/// Model-selection guards for subagent startup and restoration, ported from
/// <c>@deepseek-ai/dsh-subagent/model-selection</c>.
/// M12 structured output remains intact alongside these helpers.
/// </summary>
public static class SubagentModelSelection
{
    public const string ModelUnavailableCode = "MODEL_UNAVAILABLE";

    public static ModelSelection RequireInitialModel(string? provider, string? model, string? reasoningEffort = null)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
        {
            throw new SubagentException(
                "subagent startup requires a provider and model; select both before creating a child",
                ModelUnavailableCode);
        }

        return new ModelSelection(provider, model, reasoningEffort);
    }

    public static ModelSelection ResolveRestoration(
        string? descriptorProvider,
        string? descriptorModel,
        ModelSelection? recorded,
        ModelSelection? selecting,
        string? descriptorReasoningEffort = null)
    {
        if (recorded is not null)
            return recorded;

        if (!string.IsNullOrWhiteSpace(descriptorProvider) && !string.IsNullOrWhiteSpace(descriptorModel))
            return new ModelSelection(descriptorProvider, descriptorModel, descriptorReasoningEffort);

        if (selecting is not null)
            return selecting;

        throw new SubagentException(
            "subagent has no complete saved model selection and cannot be resumed; select its model or create a new child",
            SubagentErrorCodes.NotResumable);
    }
}
