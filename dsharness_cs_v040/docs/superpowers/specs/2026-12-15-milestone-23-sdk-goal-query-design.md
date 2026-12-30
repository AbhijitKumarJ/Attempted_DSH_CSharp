# Milestone 23 Design: SDK Goal Query Completion (`Ideation/23.md`)

**Date:** 2026-12-15
**Branch:** `feat/sdk-goal-query` (from `feat/goal` @ `334e19a`)

## Goal

Wire `GoalQueryObserver` into `Dsh.Sdk.Server` so `session/query` slash commands emit `session.query.completed` only after a goal terminates and the agent's wrap-up reaches idle. Harden `Dsh.Goal` for disarm/unload/agent-disposal, and keep minimal compositions working without `GoalPlugin`.

## Verified Adjustments Against the Current Codebase

1. `SdkMethods.SessionQueryCompleted` and `SessionQueryCompletedNotification` already exist and are registered on `SdkProtocolJsonContext` — no protocol changes needed.
2. `IJsonRpcTransportPeer` requires `Notify`, `RequestAsync` and `FlushAsync`.
3. `AgentKeys.Error` is `EventKey<AgentErrorPayload>` (`Agent`, `Turn`, `Step`, `Error`); `AgentKeys.Disposed` is `EventKey<IAgent>`; `AgentKeys.Status` is `EventKey<AgentStatusPayload>`.
4. `SessionEventTypes.InboxSpliced` does not exist; use `SessionEventTypes.UserMessage` + `UserMessageEventData` source kind to detect invocation input.
5. `CommandsService.TryParseSdkCommand` returns a nullable tuple `(Definition, RawArgs)`; no out-parameter overload.
6. `ctx.Events.On(ctx, ...)` → `ctx.On(..., new EventOptions(Global: true))`; `HarnessContext` is not `IAsyncDisposable`.
7. `Dsh.Sdk.Server` already references `Dsh.Core.Commands`; add `Dsh.Goal` only (acyclic: Goal references Sdk.Protocol, not Sdk.Server).
8. `HandleSessionQueryAsync` currently has an `ObserveCommandCompletionAsync` best-effort path that must be superseded by tracked `SdkQueryActivity`.
9. Source-gen contexts for new internal event payloads are not needed (in-process only), but CA2255 pragma pattern applies to any context additions.

## Invariants

- One `SdkQueryActivity` per native command invocation, tracked via `AsyncLocal` for ownership and concurrent dictionary for lifecycle.
- Observer attached synchronously inside the `goal/change` session event handler (create/resume) — no gap between command settlement and attachment.
- `session.query.completed` emitted once with first-terminal outcome and wrap-up text; state-only commands settle immediately; goal-service unload and agent disposal produce error completions.
- Shutdown drains command tasks then activities before disposing subscriptions.

## Tasks

1. **Task 1** — Goal hardening: new activation/unload events, `Disarm` emission, observer listeners and disposal semantics.
2. **Task 2** — `SdkQueryActivity`, server references/fields/subscription, `HandleSessionQueryAsync` + `ExecuteTrackedCommandAsync`, shutdown drain.
3. **Task 3** — Goal SDK query tests (recording transport, multi-round completion, late-clear preservation, unload error, state-only), ADR, full verification.

## Acceptance

0 warnings/errors; 100% tests including `sdk-minimal` (no GoalPlugin); NativeAOT publish clean.
