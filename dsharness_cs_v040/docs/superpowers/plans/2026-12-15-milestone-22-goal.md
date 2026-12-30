# Milestone 22 Implementation Plan: Dsh.Goal

**Goal:** Same-session multi-round goals with durable event-sourced state, automatic round scheduling, model tools, native slash command and SDK query completion observer.
**Architecture:** 3 tasks on `feat/goal`.
**Design Spec:** `docs/superpowers/specs/2026-12-15-milestone-22-goal-design.md`

## Global Constraints
- net10.0 / C#14 / warnings-as-errors / AOT analyzers; reflection-free JSON via `GoalJsonContext`.
- Preserve Milestones 1–21 behavior; local development only.

## Task 1: Core State
`Dsh.Goal.csproj`; `GoalTypes` (constants, CAS ref, snapshots, change/tombstone payloads, validation, AOT context); `GoalProjection` strict fold over `Session.SnapshotEvents()` including goal-round attribution via structured message id; `GoalService` with live-agent membership checks, CAS mutations, process-local activation, scope-filtered `goal/changed`.

## Task 2: Driver, Tools, Command, Observer & Wiring
`GoalRoundDriverPlugin` (turn/end scheduling, round-limit/error blocking, flush checkpoint, LIFO disposal + disarm); `GoalToolPlugin` (`get_goal`/`update_goal` + guidance section); `GoalCommandPlugin` (`/goal`, `/目标`, grammar incl. `--max-rounds`); `GoalQueryObserver` first-termination latching + wrap-up wait; CLI project reference, AOT resolver, catalog registrations, `dsh-base` bundle, solution entries.

## Task 3: Verification
`Dsh.Goal.Tests`: multi-round completion via tools with late-clear wrap-up preservation, automatic round-limit blocking and resume rejection until cap raised, restored active goal disarmed, clear during active turn. AOT dump-config + context assertions. ADR; build/test/NativeAOT verification.

## Acceptance
Build 0 warnings; 100% tests; NativeAOT clean.
