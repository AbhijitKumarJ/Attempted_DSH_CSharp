# Milestone 22 Design: Dsh.Goal (`Ideation/22.md`)

**Date:** 2026-12-15
**Branch:** `feat/goal` (from `main` @ `edc0b70`)

## Goal

Add `Dsh.Goal`: event-sourced same-session goal state, automatic multi-round driver, model-facing `get_goal`/`update_goal` tools with guidance, native `/goal` + `/目标` command, and the SDK multi-round `GoalQueryObserver`. Wire all four plugins into `dsh-base` and `Dsh.Cli`.

## Verified Adjustments Against the Current Codebase

1. `Session.Events` does not exist; fold/snapshot via `Session.SnapshotEvents()`.
2. `SessionEvent` has `Seq`, `Type`, `Data` (JsonElement), `Time`.
3. `TurnEndData(int Turn, TurnEndReason Reason)`, `AssistantMessageEventData(Message, Turn, Step)` — test helpers need turn/step args.
4. `UserMessageSource(Kind, Label?)` has no `Meta`; attribution falls back to the structured `UserMessage.Id` tag, which the driver creates.
5. `ctx.Events.On(ctx, key, ...)` → `ctx.On(key, ..., new EventOptions(Global: true))`; `ctx.PluginAsync` → `ctx.Plugin(...).AwaitAsync()`; tests own `ctx.Fiber`.
6. `LosslessJson.Serialize(string)` does not exist; render via `SerializeToUtf8Bytes` + UTF8 decoding.
7. `ToolRunContext` is `(callId, toolName, scopeKey, agent, ct)`; `TypedToolDefinition` exposes `InvokeRawAsync`, not `ExecuteAndRenderAsync`.
8. `CommandsService.ExecuteAsync` returns `(CommandExecution Execution, bool StartedModelActivity)`; `CommandOutcome` is `(Success, Text, StartedModelActivity)`.
9. `ScopeRuntime.Target<object>(agent)` exists; `AgentRegistry.Get/List` exist; `SessionStore.FlushAsync(Session)` exists.
10. Source-gen context needs a scoped CA2255 pragma.
11. `SessionKeys.Event` payload is `(Session Session, SessionEvent Event)`.

## Invariants

- Durable `goal/change` events + process-local Armed/Disarmed authority; restored goals start disarmed.
- Strict compare-and-set `GoalRef`; strict fold rejects gaps, round gaps, stopped-phase rounds and cap overflow.
- Only `goal-round` attributed user messages advance `roundsStarted`; cap → blocked `round-limit`, resume rejected until cap raised.
- `/goal clear`/`pause` disarm without aborting an in-flight turn; `GoalQueryObserver` latches the first durable termination and waits for wrap-up idle.

## Tasks

1. **Task 1** — project, types, strict projection, event-sourced `GoalService`.
2. **Task 2** — round driver, tools, command, query observer, CLI/bundle wiring.
3. **Task 3** — `Dsh.Goal.Tests`, AOT assertions, ADR, full verification.

## Acceptance

0 warnings/errors; 100% tests; NativeAOT publish clean.
