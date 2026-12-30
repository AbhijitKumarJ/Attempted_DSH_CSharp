using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Goal;

public static class GoalPhases
{
    public const string Active = "active";
    public const string Paused = "paused";
    public const string Blocked = "blocked";
    public const string Complete = "complete";
}

public static class GoalOperations
{
    public const string Create = "create";
    public const string Edit = "edit";
    public const string Pause = "pause";
    public const string Resume = "resume";
    public const string Complete = "complete";
    public const string Block = "block";
    public const string Clear = "clear";
}

public static class GoalActivations
{
    public const string Armed = "armed";
    public const string Disarmed = "disarmed";
}

public static class GoalBlockCodes
{
    public const string RoundLimit = "round-limit";
    public const string TurnError = "turn-error";
    public const string TurnAborted = "turn-aborted";
    public const string ModelBlocked = "model-blocked";
}

public static class GoalErrorCodes
{
    public const string InvalidRequest = "GOAL_INVALID_REQUEST";
    public const string NotLiveAgent = "GOAL_NOT_LIVE_AGENT";
    public const string NoCurrentGoal = "GOAL_NOT_FOUND";
    public const string AlreadyExists = "GOAL_ALREADY_EXISTS";
    public const string RevisionConflict = "GOAL_REVISION_CONFLICT";
    public const string InvalidTransition = "GOAL_INVALID_TRANSITION";
    public const string RoundBudgetExhausted = "GOAL_ROUND_BUDGET_EXHAUSTED";
    public const string CorruptHistory = "GOAL_CORRUPT_HISTORY";
}

public static class GoalEventTypes
{
    public const string Change = "goal/change";
    public const string RoundMessageSourceKind = "goal-round";
}

public sealed class GoalException(string message, string code, Exception? inner = null)
    : HarnessException(message, code, inner);

public sealed record GoalRef(
    string Id,
    int Revision);

public sealed record GoalBlockReason(
    string Code,
    string Message);

public sealed record GoalSnapshot(
    string Id,
    int Revision,
    string Objective,
    string Phase,
    int MaxGoalRounds,
    GoalBlockReason? BlockedReason = null)
{
    public GoalRef ToRef() => new(Id, Revision);
}

public sealed record GoalView(
    GoalSnapshot Goal,
    int RoundsStarted,
    string Activation,
    long CreatedAt,
    long UpdatedAt);

/// <summary>Full-snapshot durable payload written by non-clear goal/change events.</summary>
public sealed record GoalSnapshotChangeMeta(
    string Kind,
    int Version,
    string Operation,
    GoalSnapshot Goal,
    int RoundsStarted,
    long CreatedAt,
    long UpdatedAt);

/// <summary>Tombstone payload written when the current goal is cleared.</summary>
public sealed record GoalClearChangeMeta(
    string Kind,
    int Version,
    string Operation,
    GoalRef Cleared,
    long ClearedAt);

/// <summary>Continuation payload stored on admitted goal-round user messages.</summary>
public sealed record GoalRoundAttribution(
    string GoalId,
    int Revision,
    int Round);

public sealed record CreateGoalRequest(
    string Objective,
    int? MaxGoalRounds = null);

public sealed record EditGoalRequest(
    string? Objective = null,
    int? MaxGoalRounds = null);

public sealed record GoalChanged(
    string Operation,
    GoalView? Current = null,
    GoalRef? Cleared = null);

public sealed record GoalChangedPayload(
    IAgent Agent,
    GoalChanged Change);

public sealed record GoalActivationChangedPayload(
    string SessionId,
    GoalView? Goal);

public sealed record GoalServiceUnloadedPayload(
    string Reason);

// --- Model-Facing Tool DTOs ---

public sealed record GetGoalToolArgs();

public sealed record GetGoalToolOutput(
    GoalSnapshot? Goal,
    int RoundsStarted,
    string Activation);

public sealed record UpdateGoalToolArgs(
    [property: JsonPropertyName("goal_id"), Description("The current goal id returned by get_goal.")]
    string GoalId,
    [property: JsonPropertyName("revision"), Description("Expected current revision for compare-and-set.")]
    int Revision,
    [property: JsonPropertyName("action"), Description("Lifecycle transition to apply: 'complete' or 'block'.")]
    string Action,
    [property: JsonPropertyName("code"), Description("Lower-kebab-case block code (required when action is 'block', defaults to 'model-blocked').")]
    string? Code = null,
    [property: JsonPropertyName("message"), Description("Human-readable explanation (required when action is 'block').")]
    string? Message = null);

public sealed record UpdateGoalToolOutput(
    GoalSnapshot Goal,
    int RoundsStarted,
    string Activation);

public static class GoalKeys
{
    public static readonly ServiceKey<GoalService> Goals = new("goals");
    public static readonly EventKey<GoalChangedPayload> Changed = new("goal/changed");
    public static readonly EventKey<GoalActivationChangedPayload> ActivationChanged = new("goal/activation-changed");
    public static readonly EventKey<GoalServiceUnloadedPayload> Unloaded = new("goal/service-unloaded");
}

public static partial class GoalValidation
{
    public const int DefaultMaxGoalRounds = 12;
    public const int AbsoluteMaxGoalRounds = 256;

    [GeneratedRegex(@"^[a-z0-9]+(?:-[a-z0-9]+)*$")]
    private static partial Regex LowerKebabRegex();

    public static string RequireObjective(string? objective)
    {
        if (string.IsNullOrWhiteSpace(objective))
            throw new GoalException("Goal objective must be non-empty.", GoalErrorCodes.InvalidRequest);
        return objective.Trim();
    }

    public static int RequireMaxRounds(int maxGoalRounds)
    {
        if (maxGoalRounds < 1 || maxGoalRounds > AbsoluteMaxGoalRounds)
        {
            throw new GoalException(
                $"maxGoalRounds must be between 1 and {AbsoluteMaxGoalRounds} (got {maxGoalRounds}).",
                GoalErrorCodes.InvalidRequest);
        }
        return maxGoalRounds;
    }

    public static GoalBlockReason ValidateBlockReason(GoalBlockReason? reason)
    {
        if (reason is null)
            throw new GoalException("Block reason is required.", GoalErrorCodes.InvalidRequest);

        if (string.IsNullOrWhiteSpace(reason.Code) || !LowerKebabRegex().IsMatch(reason.Code))
        {
            throw new GoalException(
                $"Blocked reason code '{reason.Code}' must be lower-kebab-case.",
                GoalErrorCodes.InvalidRequest);
        }

        if (string.IsNullOrWhiteSpace(reason.Message))
            throw new GoalException("Blocked reason message must be non-empty.", GoalErrorCodes.InvalidRequest);

        return new GoalBlockReason(reason.Code, reason.Message.Trim());
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(GoalRef))]
[JsonSerializable(typeof(GoalBlockReason))]
[JsonSerializable(typeof(GoalSnapshot))]
[JsonSerializable(typeof(GoalView))]
[JsonSerializable(typeof(GoalSnapshotChangeMeta))]
[JsonSerializable(typeof(GoalClearChangeMeta))]
[JsonSerializable(typeof(GoalRoundAttribution))]
[JsonSerializable(typeof(GetGoalToolArgs))]
[JsonSerializable(typeof(GetGoalToolOutput))]
[JsonSerializable(typeof(UpdateGoalToolArgs))]
[JsonSerializable(typeof(UpdateGoalToolOutput))]
public sealed partial class GoalJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
