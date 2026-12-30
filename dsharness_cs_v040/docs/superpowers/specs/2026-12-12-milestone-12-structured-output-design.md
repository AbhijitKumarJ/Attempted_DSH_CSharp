# Milestone 12 Design: Structured Subagent Output (`Ideation/16.md`)

**Date:** 2026-12-13
**Branch:** `feat/structured-output` (from `main` @ `f1b5fa8`)

## Goal

Add a shared raw JSON Schema validator and raw-schema tool definition in `Dsh.Core.Tools`, a scoped structured-output capture tool in `Dsh.Subagent.Core`, advertise `OutputSchema` on both in-process providers, accept `outputSchema` on delegation tools, and verify validation/self-correction/input-closure/cold-resume semantics with `Dsh.Subagent.Tests`.

## Verified Adjustments Against the Current Codebase

1. `IToolDefinition` requires `InvokeRawAsync` returning `ToolInvokeOutcome`; `RawSchemaToolDefinition` implements it from `ExecuteAndRenderAsync`.
2. `ToolRestriction` currently has only `Allow`; add `Deny` and apply it via `ToolsService.Guard` (no native deny-list API).
3. Cordis APIs: `ctx.On(..., Global: true)`, `root.Plugin(...).AwaitAsync()`; no `ctx.Events.On`.
4. `IAgent` uses synchronous `Followup`/`Steer` and `WhenIdleAsync`, not the ideation's `*Async` variants; test scripts adapt.
5. Capture installs inside the child activation scope; `SystemPromptService.RegisterSection` returns an `EffectHandle` that is disposed with the child scope.
6. `@dsh/*` naming unchanged; no new plugins, only tool DTO/capability changes.

## Task Breakdown

1. **Task 1 — Shared schema boundary.** `JsonSchemaValidator`, `RawSchemaToolDefinition`, `ToolRestriction.Deny`, validator tests.
2. **Task 2 — Capture & runtime wiring.** `StructuredOutputCapture`, runtime validation/capture/settlement/input-closure/notice changes; `SystemPrompt` project reference.
3. **Task 3 — Providers/tools.** `OutputSchema` capability on spawn/fork, `outputSchema` on `DelegateSubagentArgs` forwarded into `SubagentStartRequest`.
4. **Task 4 — Verification.** `SubagentStructuredOutputTests`, AOT round-trips, full suite and NativeAOT smoke, ADR.

## Verification

0 warnings/0 errors; 100% tests; NativeAOT publish clean.
