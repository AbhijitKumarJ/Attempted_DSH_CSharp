# Milestone 8 Design: Programmatic Tool Calling (`run_code`) (`Ideation/12.md`)

**Date:** 2026-12-12
**Branch:** `feat/ptc` (from `main`)
**Source Spec:** [`Ideation/12.md`](../../Ideation/12.md)

## Goal

Add the full PTC stack: abstract `ctx.ptcRuntime` seam (`Dsh.Ptc.Runtime`), the `run_code` executor with deterministic TypeScript/Python SDK codegen, nested tool bridge, call budgets, durable dispatch events, deferred image context and sandbox invalidation (`Dsh.Core.ToolExecutor.Ptc`), the out-of-process Node.js TypeScript provider (`Dsh.Ptc.Runtime.Node`), CLI wiring with a PTC patch overlay, and `tests/Dsh.Ptc.Tests` — all 100% NativeAOT-clean (`TreatWarningsAsErrors`, AOT/trim analyzers, `JsonSerializerIsReflectionEnabledByDefault=false`, source-generated contexts only).

## Verified Adjustments Against the Milestone 1–7 Codebase

1. **Cordis.Net API alignment (same as Milestone 7):** use `ctx.On(..., new EventOptions(Global: true))` — `ctx.Events.On` / `OnWaterfall` / `PluginAsync` do not exist. Use `root.Plugin(plugin, config).AwaitAsync()`. Use `Session.SnapshotEvents()` (not `session.Events`) and `ctx.Effect` for cleanup.
2. **`@dsh/*` catalog taxonomy:** register `@dsh/ptc-runtime-node` and `@dsh/tool-executor-ptc` (not the `@deepseek-ai/*` specifiers in the ideation proposal).
3. **AOT source-gen:** every public `JsonSerializerContext` uses `[ModuleInitializer]` wrapped in scoped `#pragma warning disable CA2255`; no `IL*` suppressions. Dynamic `JsonSerializer.Deserialize/Serialize` calls in the Node worker use the generated `NodePtcWorkerJsonContext.Default` / `PtcExecutorJsonContext.Default.String`.
4. **Plugin activation:** `PtcToolExecutorPlugin.Inject => ["tools", "systemPrompt", "ptcRuntime"]` so the executor withdraws cleanly when any required seam unloads (no manual service-watch scaffolding needed).
5. **Tool surface:** add `OutputSchema` to `IToolDefinition` and `TypedToolDefinition` via the existing `ExportSchema(typeof(TOutput))` helper; add `bool Interpolate = true` to `PromptSection` and honor it in `SystemPromptService.RenderPrompt` so literal `{{...}}` SDK declarations survive rendering.
6. **Sandbox state:** `SandboxEventTypes.ModeChanged` events are appended to sessions; observe them via `ctx.On(SessionKeys.Event, ...)` (the actual Cordis event key) instead of the ideation's nonexistent `SessionKeys.EventAppended`.
7. **Node runtime:** Node v24.14.1 is installed, so `node --experimental-strip-types` / native `.mts` stripping is available. Worker protocol is newline-delimited JSON over stdio; stderr drained concurrently; process tree killed on abort/dispose.

## Task Breakdown

1. **Task 1 — Prerequisites & scaffolding.** `PromptSection.Interpolate`, `IToolDefinition.OutputSchema`, 4 new csproj + `Dsh.slnx` + CLI refs, offline restore.
2. **Task 2 — `Dsh.Ptc.Runtime` seam, executor types & SDK renderers.** `PtcRuntimeTypes`, `PtcExecutorTypes`, `TypeScriptSdkRenderer`, `PythonSdkRenderer`.
3. **Task 3 — PTC orchestration.** `PtcCalls`, `PtcSubCallScheduler`, `RunCodeToolFactory`, `PtcToolExecutor` + strict TDD tests with a scriptable `FakePtcRuntime`.
4. **Task 4 — Node runtime, CLI wiring, AOT verification & docs.** `NodePtcRuntime`, catalog/bundles/patch overlay, four AOT resolver registrations, AOT serialization/schema tests, ADR Milestone 8 status.

## Verification

- `dotnet build Dsh.slnx --no-restore -p:TreatWarningsAsErrors=true` → 0 warnings / 0 errors across all projects.
- `dotnet test Dsh.slnx --no-build --no-restore -m:1 --blame-hang-timeout 10s` → 100% passing across all test assemblies.
- NativeAOT `dsh` publishes cleanly offline and emits the PTC plugins under `--profile sdk` with the PTC patch applied.
- A live Node subprocess smoke test executes a program that calls a nested tool through the NDJSON bridge.
