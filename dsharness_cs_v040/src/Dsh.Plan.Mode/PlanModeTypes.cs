using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Cordis.Net;
using Dsh.Core.Session;

namespace Dsh.Plan.Mode;

public static class PlanModeConstants
{
    public const string EventType = "plan/mode";
    public const string SectionId = "plan:policy";
    public const int SectionPriority = 50;
    public const string ExitToolName = "exit_plan_mode";
    public const string MessageSourceKind = "plan-mode";
    public const string ApproveLabel = "Approve";
    public const string KeepPlanningLabel = "Keep planning";

    /// <summary>Shipped dsh-base plan guidance text.</summary>
    public const string DefaultSection = """
        You are in plan mode. Stay in plan mode until the user approves your plan through exit_plan_mode or switches the session mode. Imperative language to implement changes means plan the implementation, not execute it. A user's conversational agreement — including an answer confirming something you asked — approves nothing and does not end plan mode; fold the confirmed decision into the plan and submit it through exit_plan_mode.

        Explore first. Use non-mutating reads, searches, static analysis, and checks to ground the plan in the actual repository. Do not edit or write files, change configuration, run formatters or code generation that rewrites tracked files, commit, or otherwise carry out the plan. Prefer existing functions and patterns over new machinery.

        The tool catalog stays the same across modes for request-cache stability. These plan-mode rules override any later tool description or guidance that suggests using mutation tools; those tools remain listed only to keep the request shape stable. Do not use todo_write to track this planning phase: it tracks implementation after an approved plan, while the plan itself belongs in exit_plan_mode.

        Resolve discoverable facts by inspection. Use ask_user_question only for user-owned choices or material ambiguity that inspection cannot answer. Do not ask the user where code lives or how current behavior works when you can find out.

        Make the plan decision-complete: state the goal and success criteria; group implementation changes by subsystem; identify public API, schema, and data-flow changes; cover edge cases, failure modes, tests, acceptance criteria, and explicit assumptions. Keep it concise enough to review but detailed enough that another engineer can implement it without making design decisions.

        When ready, call exit_plan_mode with the complete plan markdown, starting with a # title. Make exit_plan_mode the only and final tool call in that assistant response: it presents the plan for approval, and implementation begins only in a later step after approval. Do not paste the final plan as a plain reply or ask "should I proceed?" through prose or ask_user_question. If review rejects it, incorporate the feedback and present again. If the review channel is unavailable or aborted, stay in plan mode and ask the user to switch modes manually; do not proceed with implementation.
        """;
}

public static class PlanModeKeys
{
    public static readonly ServiceKey<PlanModeController> PlanMode = new("planMode");
}

public enum PlanSetOutcome
{
    Committed,
    Queued,
    Cancelled,
    Noop
}

public sealed record PlanModeConfig(string Section);
public sealed record PlanModeEventData(bool Active);
public sealed record PlanModeStateView(bool Active, bool? Pending = null);

public sealed record ExitPlanModeArgs(
    [property: Description("Complete, decision-complete plan in Markdown starting with a '# ' heading.")]
    string Plan);

public sealed record ExitPlanModeOutput(bool Approved);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(PlanModeEventData))]
[JsonSerializable(typeof(ExitPlanModeArgs))]
[JsonSerializable(typeof(ExitPlanModeOutput))]
public sealed partial class PlanModeJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}
