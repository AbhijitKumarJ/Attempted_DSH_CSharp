# Milestone 24 Implementation Plan: Agent Lifecycle Events

**Goal:** Exact, ordered agent/error/disposed lifecycle notifications with contained dispatch and strict teardown.
**Architecture:** 3 tasks on `feat/agent-lifecycle-events`.
**Design Spec:** `docs/superpowers/specs/2026-12-15-milestone-24-agent-lifecycle-events-design.md`

## Global Constraints
- net10.0 / C#14 / warnings-as-errors / AOT analyzers; preserve Milestones 1–23.

## Task 1: Payloads, Dispatcher & Registry
`AgentDisposedPayload` + typed `AgentKeys.Disposed`; `AgentEventDispatcher` bound to agent scope carrier with contained emits; `AgentRegistry` entry state (`Announced`/`Announcing`/`DetachRequested`), single-shot `Action` from `Enter`, announce marking before serial dispatch, deferred reentrant detach, disposed emission only for announced exact entries. Update every `AgentKeys.Disposed` listener to payload form.

## Task 2: ReactLoopAgent & Teardown
`ReactLoopAgent` uses dispatcher for status/assistant-stream/error, tracks `_activeStep`, emits errors once per exception at both turn and driver boundaries, never on cancellation/disposal. `AgentLoopPlugin` uses entry-bound detach and a memoized teardown: agent quiescence → detach (disposed) → session dispose, on both rollback and normal paths.

## Task 3: Verification
Adapt existing registry/lifecycle tests to payload form and announce semantics; add `AgentLifecycleEventTests` (step error payload, disposal silence on cancellation, strict ordering, pre/post-announce rollback pairing). ADR; full build/test/NativeAOT verification.

## Acceptance
Build 0 warnings; 100% tests; NativeAOT clean.
