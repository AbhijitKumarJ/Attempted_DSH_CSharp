# Milestone 8 Implementation Plan: Programmatic Tool Calling (`Ideation/12.md`)

**Goal:** Deliver `Dsh.Ptc.Runtime`, `Dsh.Core.ToolExecutor.Ptc`, `Dsh.Ptc.Runtime.Node`, `run_code`, TypeScript/Python SDK codegen, nested bridge, budgets, durable dispatch events, CLI wiring (PTC patch overlay) and `Dsh.Ptc.Tests`.

**Architecture:** 4 TDD tasks on `feat/ptc` using `superpowers:subagent-driven-development`.
**Design Spec:** `docs/superpowers/specs/2026-12-12-milestone-8-ptc-design.md`

## Global Constraints
- `net10.0`, C# 14, `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`, `IsAotCompatible=true`, trim/AOT analyzers on.
- Zero new external NuGet packages in `src/`. Zero `IL*` suppressions; only scoped `CA2255` around `[ModuleInitializer]`.
- `<JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>` in `Dsh.Ptc.Tests` and `Dsh.AotVerification.Tests`.
- Preserve all Milestone 1–7 behavior, especially `SdkMinimalEndToEndTests` and `SdkProfileEndToEndTests`.

## Task 1: Prerequisites & Project Scaffolding
1. Add `bool Interpolate = true` to `PromptSection`; honor it in `SystemPromptService.RenderPrompt`.
2. Add `JsonElement OutputSchema { get; }` to `IToolDefinition` and implement in `TypedToolDefinition` via `ExportSchema(typeof(TOutput))`; update any other implementers.
3. Create `src/Dsh.Ptc.Runtime`, `src/Dsh.Core.ToolExecutor.Ptc`, `src/Dsh.Ptc.Runtime.Node` and `tests/Dsh.Ptc.Tests` csproj skeletons; add to `Dsh.slnx`; add CLI project references; offline restore.
4. Acceptance: solution builds with 0 warnings; existing suites unchanged.

## Task 2: PTC Seam, Types & SDK Renderers
1. `Dsh.Ptc.Runtime/PtcRuntimeTypes.cs`: keys, enums, records, `IPtcRuntime`, `PtcRuntimeJsonContext`.
2. `Dsh.Core.ToolExecutor.Ptc/PtcExecutorTypes.cs`: constants, error codes, event types/keys, config, `ToolCallLimitExceededException`, `RunCodeArgs/Output` DTOs, `PtcExecutorJsonContext`.
3. `TypeScriptSdkRenderer` + `PythonSdkRenderer`: deterministic schema→type projection from `ParameterSchema`/`OutputSchema`, literal `{{...}}` preservation.
4. Acceptance: renderer unit tests (TS interface maps, Python TypedDicts, descriptions) pass under reflection-disabled serialization.

## Task 3: PTC Orchestration & TDD Tests
1. `PtcCalls`: active-run tracking, sandbox-mode invalidation on `sandbox/mode`, serialized resets, drain on unload.
2. `PtcSubCallScheduler`: submission-ordered IDs, timeout-scaled hard call budget, parallel/exclusive barriers, dispatch start/settle events, dispatch-log waterfall with fault containment, deferred image contexts.
3. `RunCodeToolFactory`: language-aware `run_code` tool, working-directory + escalation resolution, timeout validation, outcome/error mapping.
4. `PtcToolExecutorPlugin` + `PtcToolExecutor`: announced surface == callable surface, prompt sections, serial root execution.
5. `tests/Dsh.Ptc.Tests/PtcExecutorTests.cs`: direct-call denial, nested bridge with log waterfall + deferred images, budget exhaustion, Python renderer, sandbox invalidation.
6. Acceptance: TDD RED→GREEN; build 0 warnings; all tests pass.

## Task 4: Node Runtime, CLI Wiring, AOT & Docs
1. `Dsh.Ptc.Runtime.Node/NodePtcRuntime.cs`: NDJSON worker protocol, log capture, timeout/abort, process-tree teardown, `NodePtcWorkerJsonContext`.
2. `Dsh.Cli`: register `@dsh/ptc-runtime-node` + `@dsh/tool-executor-ptc`; register both JSON contexts; add a PTC patch overlay and verify `--profile sdk` with the patch.
3. `Dsh.AotVerification.Tests`: register new contexts and assert round-trips + schema descriptions for `run_code`.
4. Live Node subprocess E2E through `run_code` + nested tool; NativeAOT publish smoke.
5. `docs/architecture-decisions.md`: Milestone 8 (Complete) with verified counts.
6. Acceptance: full build 0 warnings, full test suite 100% green, NativeAOT binary verified.
