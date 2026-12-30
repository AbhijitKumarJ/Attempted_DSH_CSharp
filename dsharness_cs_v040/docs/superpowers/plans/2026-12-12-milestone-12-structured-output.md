# Milestone 12 Implementation Plan: Structured Subagent Output

**Goal:** Raw JSON Schema validation, scoped structured capture, provider/tool capability wiring and tests.
**Architecture:** 4 tasks on `feat/structured-output`.
**Design Spec:** `docs/superpowers/specs/2026-12-12-milestone-12-structured-output-design.md`

## Global Constraints
- net10.0 / C#14 / warnings-as-errors / AOT analyzers; zero IL suppressions; no new NuGet in src/.
- Preserve Milestones 1–11 behavior; no new plugins.

## Task 1: Shared Schema Boundary
1. `Dsh.Core.Tools/JsonSchemaValidator.cs` (supported subset, object-root guard, value validation, exact-one `oneOf`, deep equality).
2. `Dsh.Core.Tools/RawSchemaToolDefinition.cs` (exact `JsonElement` schemas, argument/output validation, `InvokeRawAsync`).
3. Add `Deny` to `ToolRestriction`.

## Task 2: Capture & Runtime
1. `Dsh.Subagent.Core/StructuredOutputCapture.cs` (single activation slot, `submit_structured_output` raw-schema tool, prompt section, `ConcludeTurn`, duplicate rejection, `MergeToolFilter`).
2. `SubagentRuntime`: upfront `AssertObjectJsonSchema`, capture wiring in child `Setup`, settlement enforcement, closed input while active, release on settle, structured JSON in parent notice.
3. Project reference to `Dsh.Core.SystemPrompt`.

## Task 3: Providers & Tools
`SubagentCapabilities.OutputSchema` on spawn/fork; `DelegateSubagentArgs.OutputSchema` forwarded to `SubagentStartRequest`.

## Task 4: Verification
`SubagentStructuredOutputTests` (validator, self-correction, missing capture, closed input/cold resume, upfront rejection, tool filter composition), AOT round-trips, ADR, full suite, NativeAOT smoke.

## Acceptance
Build 0 warnings; 100% tests; NativeAOT clean.
