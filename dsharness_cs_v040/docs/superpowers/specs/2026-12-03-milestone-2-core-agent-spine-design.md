# Milestone 2 Design: Core In-Memory Agent Spine

**Date:** 2026-12-03
**Status:** Approved
**Source Specifications:** [Ideation/3.md](../../../Ideation/3.md), [Ideation/4.md](../../../Ideation/4.md), [Ideation/5.md](../../../Ideation/5.md)
**Architecture Log:** [docs/architecture-decisions.md](../../architecture-decisions.md) (`ADR-010` – `ADR-014`)

## Intent & Why

Build the complete, runnable in-memory DeepSeek Harness agent spine on top of `Cordis.Net`, covering two-level scope overlays, the append-only session event ledger and surface projection engine, KV-cache-stable prompt assembly, typed tools with `.NET 10` JSON Schema generation and parallel/exclusive execution barriers, the streaming LLM runtime + direct-HTTP DeepSeek SSE adapter, and the `ReactLoopAgent` turn/step driver.

## Goals, Non-Goals & Anti-Goals

- **Goals:**
  - Extend `Cordis.Net.HarnessContext` with an immutable tag dictionary (`WithTag`, `TryGetTag`) without coupling `Cordis.Net` to `Dsh.Core.Scope`.
  - Implement 8 new libraries matching exact monorepo boundaries: `Dsh.Core.Scope`, `Dsh.Llm.Core`, `Dsh.Core.Session`, `Dsh.Core.SystemPrompt`, `Dsh.Core.Tools`, `Dsh.Llm.DeepSeek`, `Dsh.Core.Agent`, and `Dsh.Core.AgentLoop`.
  - Add 3 xUnit test suites (`Dsh.Core.Session.Tests`, `Dsh.Core.Tools.Tests`, `Dsh.Core.AgentLoop.Tests`) covering scope routing, surface/repair/forking, prompt assembly, tool pipeline/barriers, DeepSeek wire serialization + SSE parsing, and end-to-end ReAct multi-turn execution.
- **Non-Goals (Milestone 2):**
  - Disk persistence (`Dsh.Session.Persistence.Jsonl`), projections (`Dsh.Session.Projection`), and compaction (`Dsh.Compaction.Basic`) — deferred to Milestone 3.
  - Built-in concrete tool plugins (`@dsh/tool-bash`, `@dsh/tool-fs`) and wiring `@dsh/*` bundles into `Dsh.Cli` — deferred to Milestone 3/4.
  - Stdio JSON-RPC 2.0 SDK server/client — deferred to Milestone 4.
- **Anti-Goals:**
  - Mutating committed `SessionEvent` payloads or `Message` snapshots after append.
  - Allowing `ResolvedToolSet.ToSchemas()` to leak host callbacks, `When` predicates, or internal metadata.
  - Duplicating user prompt messages on in-step `agent/request-error` retries.

## Constraints

- Inherit [Directory.Build.props](../../../Directory.Build.props): `net10.0`, `LangVersion` 14, `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`.
- `Cordis.Net` and `Dsh.Core.Scope` depend only on the BCL (plus `Cordis.Net` for `Dsh.Core.Scope`).
- Use .NET 10 built-in `System.Text.Json.Schema.JsonSchemaExporter` and `System.Net.ServerSentEvents.SseParser` (zero external NuGet dependencies for Milestone 2 source projects).
- Test projects use `Microsoft.NET.Test.Sdk` (`17.13.0`), `xunit` (`2.9.3`), `xunit.runner.visualstudio` (`3.0.2`).

## Spec Fixes Incorporated into Design

1. **`ScopeRuntime.CreateScope` cleanup (`ADR-010`):** Register `UnbindScopeParent(key)` as an `inner.Effect(...)` inside the scope fiber (in addition to `ScopeHandle.DisposeAsync()`) so parent-fiber unloading never leaks parent links.
2. **`ToolPipeline` `TimeoutMs` enforcement (`ADR-012`):** Enforce `IToolDefinition.TimeoutMs` inside `ToolPipeline.RunToolBodyAsync` using `CancellationTokenSource.CreateLinkedTokenSource`, distinguishing caller cancellation (`ToolErrorCodes.Aborted`) from tool timeout (`ToolErrorCodes.ExecutionFailed` / `TimeoutException`).
3. **`DeepSeekSseTranslator` robustness & coverage (`ADR-013`):** Handle `[DONE]` SSE keepalives/sentinels and wrap invalid SSE `JsonException` as `LlmException(LlmFailureCodes.MalformedResponse)`, backed by direct unit tests for `DeepSeekSerializer` and `DeepSeekSseTranslator`.
4. **C# 14 compilation fixes (`ADR-014`):** Use `await using var watchSub = _root.On(...)` (`EffectHandle` is `IAsyncDisposable`) in `ReactLoopAgent.RunStepAsync`, and explicit `ContentBlock[]` typing in `SystemPromptProjection.Reconcile`.
