# Milestone 24 Design: Agent Lifecycle Events (`Ideation/24.md`)

**Date:** 2026-12-15
**Branch:** `feat/agent-lifecycle-events` (from `main` @ `5c18008`)

## Goal

Split agent lifecycle emission: `AgentKeys.Error` from `ReactLoopAgent` turn/driver boundaries (never cancellation/disposal), and `AgentKeys.Disposed` from `AgentRegistry` teardown strictly after agent quiescence and before session detach. Add a contained per-agent `AgentEventDispatcher` and enforce entry-bound, rollback-safe detach with strict teardown ordering.

## Verified Adjustments Against the Current Codebase

1. Payloads/keys live in `Dsh.Core.Agent/AgentContracts.cs`, not `AgentTypes.cs`.
2. `AgentKeys.Disposed` is currently `EventKey<IAgent>`; changing to `EventKey<AgentDisposedPayload>` requires updating listeners in `Dsh.Goal`, `Dsh.Sdk.Server`, `Dsh.Sandbox.Policy`, `Dsh.Interaction.Approval`, `Dsh.Session.WorkingDirectory`, and tests.
3. `AgentRegistry.Enter` currently returns `void`; new single-shot `Action` detach is source-compatible with callers that ignore it.
4. `EventBus.Emit` already isolates per-listener exceptions (try/catch in `EventBus.Emit`); dispatcher still contains at its boundary.
5. `ReactLoopAgent` already emits `AgentKeys.Error` in the turn catch and `AgentKeys.Status` via `EmitStatus`; needs dispatcher reuse, `_activeStep`, and a driver-boundary catch with once-per-exception guard.
6. `ReactLoopAgent` has an existing status queue and idle-sequencing logic; driver `finally` must be preserved.
7. `CreateAgentOptions` has `ResumeExisting`, `Seed`, origin/parent fields that `AgentLoopPlugin` must retain.
8. Source-gen contexts unaffected (in-process events).

## Invariants

- Error emitted for non-cancellation failures at turn or driver boundary; cancellation/disposal silent.
- Disposed emitted only for announced entries, after idle + scope unwind, before session detach.
- Exact-entry detach closure; pre-announce rollback silent; announced-before-dispatch pairing; reentrant detach deferred until `agent/created` serial dispatch settles.
- Teardown memoized and ordered identically on rollback and normal paths.

## Tasks

1. **Task 1** — payload record + key type, dispatcher, registry entry/announce/detach state machine, update all listeners.
2. **Task 2** — `ReactLoopAgent` dispatcher/error wiring and `AgentLoopPlugin` teardown ordering.
3. **Task 3** — adapt existing tests, add `AgentLifecycleEventTests`, ADR, full verification.

## Acceptance

0 warnings/errors; 100% tests; NativeAOT publish clean.
