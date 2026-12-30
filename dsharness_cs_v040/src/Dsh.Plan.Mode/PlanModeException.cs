using Dsh.Llm.Core;

namespace Dsh.Plan.Mode;

/// <summary>
/// Closed plan-mode failure codes ported from <c>@deepseek-ai/dsh-plan-mode/error</c>.
/// </summary>
public static class PlanModeErrorCodes
{
    public const string NotActive = "PLAN_NOT_ACTIVE";
    public const string ReviewInterrupted = "PLAN_REVIEW_INTERRUPTED";
    public const string RevisionRequested = "PLAN_REVISION_REQUESTED";
    public const string StateUnavailable = "PLAN_STATE_UNAVAILABLE";
}

/// <summary>
/// Typed plan-mode failure carrying one <see cref="PlanModeErrorCodes"/> constant.
/// </summary>
public sealed class PlanModeException(string message, string code, Exception? inner = null)
    : HarnessException(message, code, inner);
