# Milestone 10 Implementation Plan: Interactive Collaboration

**Goal:** Commands registry, user-questions seam/tool, plan mode, wire alignment, `session/query` routing, CLI wiring and tests.
**Architecture:** 4 TDD tasks on `feat/plan-questions`.
**Design Spec:** `docs/superpowers/specs/2026-12-12-milestone-10-plan-questions-design.md`

## Global Constraints
- net10.0 / C#14 / warnings-as-errors / AOT + trim analyzers; zero `IL*` suppressions.
- Zero new external NuGet packages in `src/`; `@dsh/*` specifiers; preserve Milestone 1–9 behavior.

## Task 1: Wire Alignment & `Dsh.Core.Commands`
1. Align `SdkUserQuestionOption/Item/Request/Answer/Result/Cancelled` and `CommandExecution`/`CommandResultPayload` wire shapes; register new DTOs in `SdkProtocolJsonContext`; update `SdkUserQuestionBridge.ParseHostAnswer` and cancellation notifications.
2. Update Milestone 4 tests to the aligned wire contract.
3. Add `Dsh.Core.Commands` with `CommandsService` (scoped `NamedEntries`, aliases, `TryParseSdkCommand`, `ExecuteAsync` with `command/run`/`command/done` events) + `CommandsJsonContext`.
4. Add project/test scaffolding and tests for parsing/routing/events.

## Task 2: `Dsh.Interaction.UserQuestions`
1. `UserQuestionService`: validation of batches/intents/answers, live-agent check, scoped waterfall dispatch, typed error codes.
2. `ask_user_question` tool with DTOs + `UserQuestionsJsonContext`.
3. Tests: validation errors, structured answer return, cancellation/no-provider.

## Task 3: `Dsh.Plan.Mode`
1. `PlanModeTypes` (constants, default guidance, DTOs, `PlanModeJsonContext`).
2. `PlanModeController`: log fold, between-turn vs. in-turn transitions, pre-step application, plugin-sourced notices, per-agent `plan:policy` section with effect swapping.
3. `exit_plan_mode` with progressive `When` admission, approval/feedback/dismissal semantics.
4. `/plan` command (`/plan`, `/plan off`, `/plan <message>` with steer/followup).
5. Tests covering the full progressive-disclosure and review lifecycle.

## Task 4: Server Routing & CLI
1. `HandleSessionQueryAsync`: slash-command detection via `ctx.commands`, image attachments, command result vs. prompt path, `session.query.completed` notification.
2. CLI: project refs, catalog registrations, resolvers, `sdk` bundle rows with `PlanModeConstants.DefaultSection`.
3. `Dsh.PlanAndQuestions.Tests` final suite; AOT schema/round-trip verification; NativeAOT dump-config; ADR Milestone 10 Complete.

## Acceptance
- Build 0 warnings; 100% tests; NativeAOT clean.
