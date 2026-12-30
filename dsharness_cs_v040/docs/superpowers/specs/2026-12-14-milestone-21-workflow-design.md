# Milestone 21 Design: Dsh.Workflow (`Ideation/21.md`)

**Date:** 2026-12-14
**Branch:** `feat/workflow` (from `feat/cli-launcher` @ `a6965a4`)

## Goal

Add `Dsh.Workflow`: `WorkflowEngine` seam with upfront validation and observe-only cloned events, `SubagentWorkflowEngine` consuming `ctx.subagents` with caller delivery and strict agent accounting, a pluggable script runner including an out-of-process Node PTC worker, and a model-facing `workflow` tool with durable `tool-workflow/*` parent-session records. Wire into `Dsh.Cli` and `dsh-base`.

## Verified Adjustments Against the Current Codebase

1. Cordis: `ctx.Plugin(...).AwaitAsync()`; `ctx.On(EventKey<T>, Action<T>, new EventOptions(Global: true))`; `HarnessContext` is not `IAsyncDisposable` (tests own `ctx.Fiber`).
2. `LosslessJson` has no string `Serialize`; frame commands with `Encoding.UTF8.GetString(LosslessJson.SerializeToUtf8Bytes(value))`.
3. `ToolBuilder.DefineTool` yields `TypedToolDefinition<TArgs,TOutput>` with `InvokeRawAsync`, not `ExecuteAndRenderAsync`; tests invoke that with a real `ToolRunContext(callId, toolName, scopeKey, agent, ct)`.
4. `SubagentStartRequest.ToolFilter` is `ToolRestriction?` — map `AllowedTools` via `new ToolRestriction(Allow: ...)`.
5. `SubagentActivation` has no `Local`; derive locality from provider (`PrepareContinuable is not null`). `SubagentRuntime.Interrupt(childId, parent)` exists.
6. `SubagentStopReasons` uses `Aborted` (not `cancelled`) for cancellation.
7. `HarnessException(string, string, Exception?)`; `ToolErrorCodes.ExecutionFailed` exists.
8. `JsonSchemaValidator.AssertObjectJsonSchema` exists; `Session.Append(type, payload)` exists.
9. Source-gen contexts need `#pragma warning disable CA2255` around `[ModuleInitializer]`.
10. Catalog uses `Register<T>(name)`; bundle `dsh-base` is the mount point.

## Invariants

- One `WorkflowEngine` per context; `Start` validates meta/script/args/parent before publication.
- `IWorkflowRun.Result` never rejects (error/cancelled settle normally); disposal awaits script and child teardown.
- Observe-only event payloads are cloned; listener failures contained.
- Caller delivery, hidden provider override, per-run total cap, object-rooted output schemas, paired agent-start/end.
- Durable parent records in run-start → member-start/end → run-end order; first append failure latches writes off.

## Tasks

1. **Task 1** — project scaffolding, `WorkflowTypes`, `WorkflowEngine`, `WorkflowScriptHost` + Node worker.
2. **Task 2** — `SubagentWorkflowEngine`, `WorkflowToolPlugin`, CLI/bundle wiring, solution entries.
3. **Task 3** — `Dsh.Workflow.Tests`, AOT resolver/assertions, ADR, full verification.

## Acceptance

0 warnings/errors; 100% tests; NativeAOT publish clean.
