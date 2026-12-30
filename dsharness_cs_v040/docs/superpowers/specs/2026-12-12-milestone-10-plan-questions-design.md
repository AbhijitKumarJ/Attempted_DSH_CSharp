# Milestone 10 Design: Interactive Collaboration (`Ideation/14.md`)

**Date:** 2026-12-13
**Branch:** `feat/plan-questions` (from `main` @ `264e23d`)

## Goal

Deliver `Dsh.Core.Commands`, `Dsh.Interaction.UserQuestions`, `Dsh.Plan.Mode`, align the SDK user-question wire shapes with the official Python/TypeScript SDKs, route `/plan` through `session/query`, wire the CLI/`sdk` profile, and verify with `Dsh.PlanAndQuestions.Tests` — reflection-free and NativeAOT-clean.

## Verified Adjustments Against the Current Codebase

1. Cordis APIs: use `ctx.On(..., new EventOptions(Global: true))`, `ctx.Effect`, `root.Plugin(...).AwaitAsync()` — `ctx.Events.On` / `OnWaterfall` / `PluginAsync` do not exist.
2. `IAgent` is the full interface (`Send`, `Followup`, `Steer`, `Inject`, `Cancel(AgentCancelCause)`, `RunMaintenanceAsync`, `WhenIdleAsync`); test stubs must implement all members.
3. `PreStepPayload(Agent, Messages, Turn, Step, ModelSelection, CancellationToken)` — not the short ideation signature.
4. `Session.SnapshotEvents()` replaces `session.Events`; `RegisterSection` returns an `EffectHandle` that must be swapped/disposed per agent to avoid accumulation.
5. `@dsh/*` catalog naming; register `@dsh/commands`, `@dsh/user-questions`, `@dsh/tool-ask-user`, `@dsh/plan-mode`.
6. Wire alignment changes ripple into Milestone 4 tests (`SdkUserQuestionResult("dismissed")` → `(Cancelled: true)`, `SdkUserQuestionAnswer.QuestionId` → `Id`, `FreeText` → `Custom`, `CommandExecution.Status` → `Result`); update them in the same task that changes the protocol.
7. `SystemPromptService.RegisterSection` + `ToolsService.Register(..., ToolRegistrationOptions(When: ...))` provide the progressive-disclosure mechanism; `When` receives `ToolResolveContext` with `Agent`.

## Task Breakdown

1. **Task 1 — Wire alignment & commands.** Update `Dsh.Sdk.Protocol` / `Dsh.Sdk.Server` / affected tests; add `Dsh.Core.Commands` (scoped registry, events, `TryParseSdkCommand`, `ExecuteAsync`) and its tests.
2. **Task 2 — User questions.** `UserQuestionService` (validation, waterfall, typed errors) + `ask_user_question` tool + tests.
3. **Task 3 — Plan mode.** Durable `plan/mode` fold, pending transitions at pre-step, `plan:policy` section, progressive `exit_plan_mode`, `/plan` command + tests (approval/feedback/dismissal).
4. **Task 4 — Server routing & CLI.** `session/query` command routing + `session.query.completed`, CLI catalog/`sdk` bundle/AOT contexts, ADR, full verification.

## Verification

0 warnings/0 errors across all projects; 100% tests; NativeAOT publish with dump-config showing all four new plugins.
