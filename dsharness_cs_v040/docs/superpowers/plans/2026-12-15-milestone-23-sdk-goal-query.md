# Milestone 23 Implementation Plan: SDK Goal Query Completion

**Goal:** Track native command invocations and emit `session.query.completed` after goal termination and wrap-up idle.
**Architecture:** 3 tasks on `feat/sdk-goal-query`.
**Design Spec:** `docs/superpowers/specs/2026-12-15-milestone-23-sdk-goal-query-design.md`

## Global Constraints
- net10.0 / C#14 / warnings-as-errors / AOT analyzers; preserve Milestones 1–22.
- `Dsh.Sdk.Server` → `Dsh.Goal` dependency only; `GoalService` optional at runtime via `TryGet`.

## Task 1: Goal Hardening
Add `GoalActivationChangedPayload`/`GoalServiceUnloadedPayload` and keys; emit unload effect from `GoalPlugin`; emit activation-changed only when an armed goal was actually removed; extend `GoalQueryObserver` with activation/agent-status/error/disposed listeners, guarded disarm interpretation and cancel-on-dispose.

## Task 2: Activity & Server Wiring
Implement `SdkQueryActivity` with `AsyncLocal` ownership, synchronous observer attachment on `goal/change`, state-only immediate settlement, goal-observer bridging, transport notification and LIFO cleanup. Wire into `HarnessSdkJsonRpcServer`: fields, unload subscription, command branch in `HandleSessionQueryAsync`, tracked execution, and shutdown drain of command tasks + activities.

## Task 3: Verification
Add `SdkServerGoalQueryTests` with recording transport: multi-round completion, late-clear preservation, goal-service unload mid-run, state-only immediate completion. ADR; full build/test/NativeAOT verification including `sdk-minimal` boot without GoalPlugin.

## Acceptance
Build 0 warnings; 100% tests; NativeAOT clean.
