# Milestone 2 (Core In-Memory Agent Spine) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Implement the complete in-memory DeepSeek Harness agent spine across `Cordis.Net` tags, `Dsh.Core.Scope`, `Dsh.Llm.Core`, `Dsh.Core.Session`, `Dsh.Core.SystemPrompt`, `Dsh.Core.Tools`, `Dsh.Llm.DeepSeek`, `Dsh.Core.Agent`, and `Dsh.Core.AgentLoop` with full unit and integration test coverage.

**Architecture:** `Cordis.Net` remains dependency-free while adding an immutable tag dictionary (`WithTag`/`TryGetTag`) that `Dsh.Core.Scope` uses for downward layer inheritance and upward `ScopeTarget<T>` event routing. `Dsh.Core.Session` maintains an append-only, losslessly JSON-cloned event ledger with validated `SurfaceManager` splicing, incremental `DeriveMessages()`, and `SessionRepair` crash/fork closers. `Dsh.Core.SystemPrompt` and `Dsh.Core.Tools` provide KV-cache-stable prompt ordering, `.NET 10` `JsonSchemaExporter` schemas, a 4-stage `ToolPipeline` with linked-CTS `TimeoutMs` enforcement, and `NativeToolExecutor` parallel/exclusive barriers. `Dsh.Llm.Core`, `Dsh.Llm.DeepSeek`, `Dsh.Core.Agent`, and `Dsh.Core.AgentLoop` complete the ReAct loop with `.NET 10` `SseParser`, aligned replay pruning, delta-packed stream persistence, durable `ReactLoopInbox`, and `AsyncLocal` initiator attribution.

**Tech Stack:** .NET 10 (`net10.0`), C# 14 (`System.Threading.Lock`), `System.Text.Json.Schema.JsonSchemaExporter`, `System.Net.ServerSentEvents.SseParser`, `Microsoft.NET.Test.Sdk 17.13.0`, `xunit 2.9.3`, `xunit.runner.visualstudio 3.0.2`.

**Spec:** [docs/superpowers/specs/2026-12-03-milestone-2-core-agent-spine-design.md](../specs/2026-12-03-milestone-2-core-agent-spine-design.md)
**Architecture Decisions:** [docs/architecture-decisions.md](../../architecture-decisions.md) (`ADR-010` – `ADR-014`)

## Global Constraints

- Inherit [Directory.Build.props](../../../Directory.Build.props): `TargetFramework`: `net10.0`, `LangVersion`: `14`, `Nullable`: `enable`, `ImplicitUsings`: `enable`, `TreatWarningsAsErrors`: `true`.
- Zero new external NuGet packages for `src/` projects (`Cordis.Net`, `Dsh.Core.Scope`, `Dsh.Llm.Core`, `Dsh.Core.Session`, `Dsh.Core.SystemPrompt`, `Dsh.Core.Tools`, `Dsh.Llm.DeepSeek`, `Dsh.Core.Agent`, `Dsh.Core.AgentLoop`).
- Test projects use `Microsoft.NET.Test.Sdk` (`17.13.0`), `xunit` (`2.9.3`), `xunit.runner.visualstudio` (`3.0.2`).
- `Cordis.Net` must never reference `Dsh.Core.Scope` or any `Dsh.*` assembly.
- All `SessionEvent` payloads must be losslessly JSON-cloned via `LosslessJson.Snapshot` (`JsonNumberHandling.Strict`, rejecting `NaN`/`Infinity`).
- `ResolvedToolSet.ToSchemas()` must project strictly from allowlisted fields (`Name`, `Description`, `ParameterSchema`, `DeferLoading`).
- All tests run with `--no-restore --blame-hang-timeout 10s` after package restore and must pass with `0` warnings.

## Review Focus

- **Scope parent-fiber teardown & unscoped isolation:** Disposing a scope's parent `HarnessContext` fiber directly (without calling `ScopeHandle.DisposeAsync()`) must still unbind the scope parent via `inner.Effect`, and `ScopeTarget(null)` must never match a scoped listener. (Task 2)
- **Batch append atomicity & lossless JSON NaN guard:** A `Session.AppendBatch` call where item 2 has an invalid `ReplaceSurfaceOp` range, attempts to overwrite node-0 `system/message`, or contains `double.NaN` must leave `_log` and `_surface` untouched. (Task 3 & Task 4)
- **`ToolPipeline` `TimeoutMs` vs caller cancel & fail-closed arguments:** Exceeding `IToolDefinition.TimeoutMs` must fail with `ToolErrorCodes.ExecutionFailed` without overriding caller cancellation (`ToolErrorCodes.Aborted`), and invalid JSON arguments must return `ToolErrorCodes.InvalidArguments` without invoking `InvokeRawAsync` and act as an exclusive barrier in `NativeToolExecutor`. (Task 6)
- **`BlockAssembler` `MaxTokensFinish` replay alignment & SSE robustness:** On `MaxTokensFinish`, `BlockAssembler` drops `ToolCallBlock`s and prunes `ReplayEnvelope.Blocks` identically (or nulls misaligned envelopes); `DeepSeekSseTranslator` ignores `[DONE]`/empty keepalives, throws `LlmFailureCodes.ContentRefused` on `refusal`, and throws `LlmFailureCodes.MalformedResponse` on corrupt SSE JSON. (Task 7 & Task 8)
- **`ReactLoopAgent` mid-stream cancellation & mid-step tool crash recovery:** Cancelling mid-stream persists delivered text/reasoning blocks with `Interrupted: true` and `TurnEndReason("aborted")`; an exception thrown mid-step after `ToolCall` logs `TOOL_OUTCOME_UNKNOWN` `ToolResult` closers and closes `StepEnd`/`TurnEnd`. (Task 10)

## File Structure

- Modify: `Dsh.slnx` — add 8 `src/` projects and 3 `tests/` projects.
- Modify: `src/Cordis.Net/HarnessContext.cs` — add `_tags`, `WithTag`, `TryGetTag`.
- Create: `tests/Cordis.Net.Tests/HarnessContextTagTests.cs` — tests tag immutability across `WithTag`, `Isolate`, and child fibers.
- Create: `src/Dsh.Core.Scope/Dsh.Core.Scope.csproj`, `ScopeRuntime.cs`, `ScopedLayers.cs`.
- Create: `src/Dsh.Llm.Core/Dsh.Llm.Core.csproj`, `MessageTypes.cs`, `HarnessException.cs`, `StreamTypes.cs`, `BlockAssembler.cs`, `AssistantStream.cs`, `LlmRuntime.cs`.
- Create: `src/Dsh.Core.Session/Dsh.Core.Session.csproj`, `SessionTypes.cs`, `LosslessJson.cs`, `SurfaceManager.cs`, `SessionRepair.cs`, `Session.cs`, `SessionStore.cs`.
- Create: `tests/Dsh.Core.Session.Tests/Dsh.Core.Session.Tests.csproj`, `ScopeAndSessionTests.cs`.
- Create: `src/Dsh.Core.SystemPrompt/Dsh.Core.SystemPrompt.csproj`, `PromptTypes.cs`, `SystemPromptService.cs`.
- Create: `src/Dsh.Core.Tools/Dsh.Core.Tools.csproj`, `ToolContracts.cs`, `ToolPipeline.cs`, `ToolsService.cs`, `NativeToolExecutor.cs`.
- Create: `tests/Dsh.Core.Tools.Tests/Dsh.Core.Tools.Tests.csproj`, `SystemPromptAndToolsTests.cs`.
- Create: `src/Dsh.Llm.DeepSeek/Dsh.Llm.DeepSeek.csproj`, `DeepSeekSerializer.cs`, `DeepSeekSseTranslator.cs`, `DeepSeekAdapter.cs`.
- Create: `src/Dsh.Core.Agent/Dsh.Core.Agent.csproj`, `AgentContracts.cs`, `AgentRegistry.cs`.
- Create: `src/Dsh.Core.AgentLoop/Dsh.Core.AgentLoop.csproj`, `ReactLoopInbox.cs`, `AssistantStreamAttempt.cs`, `SystemPromptProjection.cs`, `ReactLoopAgent.cs`, `AgentLoopPlugin.cs`.
- Create: `tests/Dsh.Core.AgentLoop.Tests/Dsh.Core.AgentLoop.Tests.csproj`, `LlmCoreTests.cs`, `DeepSeekAdapterTests.cs`, `AgentRegistryTests.cs`, `AgentLoopIntegrationTests.cs`.

---

### Task 1: Solution Scaffolding & `Cordis.Net` Immutable Context Tags

**Files:**
- Modify: `Dsh.slnx`
- Modify: `src/Cordis.Net/HarnessContext.cs`
- Create: `src/Dsh.Core.Scope/Dsh.Core.Scope.csproj`
- Create: `src/Dsh.Llm.Core/Dsh.Llm.Core.csproj`
- Create: `src/Dsh.Core.Session/Dsh.Core.Session.csproj`
- Create: `src/Dsh.Core.SystemPrompt/Dsh.Core.SystemPrompt.csproj`
- Create: `src/Dsh.Core.Tools/Dsh.Core.Tools.csproj`
- Create: `src/Dsh.Llm.DeepSeek/Dsh.Llm.DeepSeek.csproj`
- Create: `src/Dsh.Core.Agent/Dsh.Core.Agent.csproj`
- Create: `src/Dsh.Core.AgentLoop/Dsh.Core.AgentLoop.csproj`
- Create: `tests/Dsh.Core.Session.Tests/Dsh.Core.Session.Tests.csproj`
- Create: `tests/Dsh.Core.Tools.Tests/Dsh.Core.Tools.Tests.csproj`
- Create: `tests/Dsh.Core.AgentLoop.Tests/Dsh.Core.AgentLoop.Tests.csproj`
- Create: `tests/Cordis.Net.Tests/HarnessContextTagTests.cs`

**Interfaces:**
- Consumes: `Cordis.Net.HarnessContext`.
- Produces:
  - `HarnessContext.WithTag(object key, object value) -> HarnessContext`
  - `HarnessContext.TryGetTag<T>(object key, out T? value) -> bool`
  - All Milestone 2 `.csproj` files wired in `Dsh.slnx`.

- [ ] **Step 1: Write failing tag tests in `tests/Cordis.Net.Tests/HarnessContextTagTests.cs`**

Verify `WithTag` returns a new context without mutating the parent, preserves tags across `Isolate(...)` and mounted child `Plugin(...)` contexts, and `TryGetTag<T>` returns `false` for missing or mismatched types.

- [ ] **Step 2: Run `Cordis.Net.Tests` to verify RED**

Run: `dotnet test tests/Cordis.Net.Tests/Cordis.Net.Tests.csproj --no-restore`
Expected: FAIL to compile (`WithTag` and `TryGetTag` not found).

- [ ] **Step 3: Add `_tags`, `WithTag`, and `TryGetTag` to `src/Cordis.Net/HarnessContext.cs`, scaffold Milestone 2 `.csproj` files and update `Dsh.slnx`**

Use exact project references from [Ideation/3.md](../../../Ideation/3.md), [Ideation/4.md](../../../Ideation/4.md), and [Ideation/5.md](../../../Ideation/5.md). Copy `_tags` (`new(_tags)`) in `CreateChildForFiber` and `Isolate`.

- [ ] **Step 4: Build solution and run `Cordis.Net.Tests` for GREEN**

Run: `dotnet build Dsh.slnx && dotnet test tests/Cordis.Net.Tests/Cordis.Net.Tests.csproj --no-restore`
Expected: `Build succeeded.` with `0` warnings and `Cordis.Net.Tests` passing all tests.

- [ ] **Step 5: Commit Task 1**

```bash
git add Dsh.slnx src/ tests/
git commit -m "chore: scaffold Milestone 2 projects and add HarnessContext tag bag"
```

---

### Task 2: `Dsh.Core.Scope` — Directional Routing & Two-Level Scoped Layers

**Files:**
- Create: `src/Dsh.Core.Scope/ScopeRuntime.cs`
- Create: `src/Dsh.Core.Scope/ScopedLayers.cs`
- Create: `tests/Dsh.Core.Session.Tests/ScopeAndSessionTests.cs` (scope test methods first)

**Interfaces:**
- Consumes: `Cordis.Net` (`HarnessContext.WithTag`, `TryGetTag`, `IFilterCarrier`, `PluginFiber`, `EffectHandle`).
- Produces:
  - `ScopeHandle`, `ScopeParentBinding`, `ScopeTarget<TSubject>`
  - `ScopeRuntime` (`ScopeOf`, `ScopeChainOf`, `BindScopeParent`, `UnbindScopeParent`, `CreateScope`, `Target<T>`, `TargetFromContext<T>`)
  - `IScopeLayer`, `NamedEntries<TValue>`, `AnonymousEntries<TValue>`, `ScopedLayers<TLayer>`

- [ ] **Step 1: Write failing scope tests in `tests/Dsh.Core.Session.Tests/ScopeAndSessionTests.cs`**

Include:
- `Scope_DownwardInheritance_UpwardEvents_AndCycleDetection` (from `Ideation/3.md`)
- `Scope_ParentFiberDisposal_UnbindsParentLink_AndUnscopedEventNeverMatchesScopedListener` (Review Focus #1: disposes `parentScope.DisposeAsync()` directly after creating child scope under `parentCtx`, asserting `ScopeChainOf(childKey)` drops `parentKey`; verifies `ScopeTarget<object>(null)` does not deliver to a scoped listener)
- `ScopedLayers_PruneIfEmpty_RemovesEmptyLayersAndPreservesGlobal`

- [ ] **Step 2: Run `Dsh.Core.Session.Tests` to verify RED**

Run: `dotnet test tests/Dsh.Core.Session.Tests/Dsh.Core.Session.Tests.csproj --no-restore`
Expected: FAIL to compile (`Dsh.Core.Scope` types missing).

- [ ] **Step 3: Implement `ScopeRuntime.cs` and `ScopedLayers.cs` in `src/Dsh.Core.Scope/`**

Implement per `Ideation/3.md` §2, applying `ADR-010`: inside `ScopeRuntime.CreateScope`, register `inner.Effect(() => UnbindScopeParent(key), "scope-unbind")` so both `ScopeHandle.DisposeAsync()` and parent-fiber disposal clean up parent links.

- [ ] **Step 4: Run `Dsh.Core.Session.Tests` to verify GREEN**

Run: `dotnet test tests/Dsh.Core.Session.Tests/Dsh.Core.Session.Tests.csproj --no-restore`
Expected: PASS (`3 passed, 0 failed`).

- [ ] **Step 5: Commit Task 2**

```bash
git add src/Dsh.Core.Scope/ tests/Dsh.Core.Session.Tests/
git commit -m "feat(scope): implement ScopeRuntime directional routing and ScopedLayers"
```

---

### Task 3: `Dsh.Llm.Core` Shared Vocabulary & `Dsh.Core.Session` Types / Lossless JSON

**Files:**
- Create: `src/Dsh.Llm.Core/MessageTypes.cs`
- Create: `src/Dsh.Llm.Core/HarnessException.cs`
- Create: `src/Dsh.Core.Session/SessionTypes.cs`
- Create: `src/Dsh.Core.Session/LosslessJson.cs`
- Modify: `tests/Dsh.Core.Session.Tests/ScopeAndSessionTests.cs` (add `LosslessJson` & `SessionTypes` tests)

**Interfaces:**
- Consumes: `System.Text.Json`.
- Produces:
  - `ContentBlock` (`TextBlock`, `ReasoningBlock`, `ToolCallBlock`, `ImageBlock`, `FileBlock`)
  - `Message` (`SystemMessage`, `DeveloperMessage`, `UserMessage`, `AssistantMessage`, `ToolResultMessage`), `TokenUsage`, `UserMessageSource`, `ToolResultSource`, `ToolSchema`, `CallConfig`
  - `HarnessException(string message, string code, Exception? innerException = null)`
  - `SessionEventTypes`, `SessionHeader`, `SurfaceOp` (`AppendSurfaceOp`, `ReplaceSurfaceOp`), `SurfaceIntent`, `SessionEvent`, `SessionEventInput`, typed event data records
  - `LosslessJson` (`Options`, `Snapshot`, `Deserialize<T>`)

- [ ] **Step 1: Write failing tests in `tests/Dsh.Core.Session.Tests/ScopeAndSessionTests.cs`**

Test `LosslessJson.Snapshot` rejects `null` (`ArgumentNullException`) and `double.NaN`/`double.PositiveInfinity` (`InvalidOperationException`), clones `JsonElement` detached from caller `JsonDocument`, round-trips polymorphic `Message` / `ContentBlock` / `SurfaceOp` records, and verifies `SessionEventTypes.IsSurfaceEligible`.

- [ ] **Step 2: Run `Dsh.Core.Session.Tests` to verify RED**

Run: `dotnet test tests/Dsh.Core.Session.Tests/Dsh.Core.Session.Tests.csproj --no-restore`
Expected: FAIL to compile (`MessageTypes`, `LosslessJson`, `SessionEventTypes` missing).

- [ ] **Step 3: Implement `MessageTypes.cs`, `HarnessException.cs`, `SessionTypes.cs`, and `LosslessJson.cs`**

Follow `Ideation/3.md` §3 & §4.1–4.2 and `Ideation/4.md` `HarnessException.cs`.

- [ ] **Step 4: Run `Dsh.Core.Session.Tests` to verify GREEN**

Run: `dotnet test tests/Dsh.Core.Session.Tests/Dsh.Core.Session.Tests.csproj --no-restore`
Expected: PASS.

- [ ] **Step 5: Commit Task 3**

```bash
git add src/Dsh.Llm.Core/ src/Dsh.Core.Session/ tests/Dsh.Core.Session.Tests/
git commit -m "feat(session): add Llm.Core message vocabulary, SessionTypes, and LosslessJson"
```

---

### Task 4: `Dsh.Core.Session` — `SurfaceManager`, `SessionRepair`, `Session`, and `SessionStore`

**Files:**
- Create: `src/Dsh.Core.Session/SurfaceManager.cs`
- Create: `src/Dsh.Core.Session/SessionRepair.cs`
- Create: `src/Dsh.Core.Session/Session.cs`
- Create: `src/Dsh.Core.Session/SessionStore.cs`
- Modify: `tests/Dsh.Core.Session.Tests/ScopeAndSessionTests.cs`

**Interfaces:**
- Consumes: `Cordis.Net`, `Dsh.Core.Scope`, `Dsh.Llm.Core`, `SessionTypes`, `LosslessJson`.
- Produces:
  - `SurfaceFoldReplacement`, `SurfaceFoldResult`, `ISessionMessageProjection`, `ISessionSurface`, `SurfaceManager`
  - `SessionRepair` (`ToolNotStartedCode`, `ToolOutcomeUnknownCode`, `ToolCallRecovery`, `OpenTurnClosers`, `InterruptedTurnClosers`, `BuildForkSeed`)
  - `Session` (`CreateDetached`, `Append`, `AppendBatch`, `DeriveMessages`, `SnapshotEvents`, `EventAt`, `IsOwnSeq`)
  - `SessionKeys`, `CreateSessionOptions`, `SessionStorePlugin`, `SessionStore`

- [ ] **Step 1: Write failing tests in `tests/Dsh.Core.Session.Tests/ScopeAndSessionTests.cs`**

Include:
- `Surface_ReplacementSplicing_SystemHeadProtection_AndMessageProjection` (`Ideation/3.md`)
- `Fork_ClosesOpenToolCalls_InsertsEndSeed_AndPreservesLineage` (`Ideation/3.md`)
- `SessionStore_VetoOnCreatedRollsBack_AndFlushRunsInParallel` (`Ideation/3.md`)
- `Session_AppendBatch_IsAtomicOnInvalidSurfaceOrNaNPayload` (Review Focus #2: batch with valid item 0 + invalid `ReplaceSurfaceOp` or `double.NaN` in item 1 throws without incrementing `session.Seq` or changing `Surface.Nodes`)

- [ ] **Step 2: Run `Dsh.Core.Session.Tests` to verify RED**

Run: `dotnet test tests/Dsh.Core.Session.Tests/Dsh.Core.Session.Tests.csproj --no-restore`
Expected: FAIL to compile (`SessionStorePlugin`, `SessionKeys`, `SessionRepair` missing).

- [ ] **Step 3: Implement `SurfaceManager.cs`, `SessionRepair.cs`, `Session.cs`, and `SessionStore.cs`**

Follow `Ideation/3.md` §4.3–4.6. Note in `SessionStore.Enter`: pass `() => _ = DisposeSession(session.Id)` to `ownerCtx.Effect(...)` cleanly.

- [ ] **Step 4: Run `Dsh.Core.Session.Tests` to verify GREEN**

Run: `dotnet test tests/Dsh.Core.Session.Tests/Dsh.Core.Session.Tests.csproj --no-restore --blame-hang-timeout 10s`
Expected: PASS (`0` warnings).

- [ ] **Step 5: Commit Task 4**

```bash
git add src/Dsh.Core.Session/ tests/Dsh.Core.Session.Tests/
git commit -m "feat(session): implement SurfaceManager, SessionRepair, Session, and SessionStore"
```

---

### Task 5: `Dsh.Core.SystemPrompt` — Scoped Prompt & Runtime Context Assembly

**Files:**
- Create: `src/Dsh.Core.SystemPrompt/PromptTypes.cs`
- Create: `src/Dsh.Core.SystemPrompt/SystemPromptService.cs`
- Create: `tests/Dsh.Core.Tools.Tests/SystemPromptAndToolsTests.cs` (prompt tests first)

**Interfaces:**
- Consumes: `Cordis.Net`, `Dsh.Core.Scope`, `Dsh.Llm.Core`.
- Produces:
  - `PromptSection`, `ContextSection`, `ToolProviderResult`, `SystemPromptConfig`, `AssembleRequest`, `PromptAssembly`, `ToolProviderDelegate`
  - `SystemPromptKeys`, `SystemPromptPlugin`, `SystemPromptService` (`RegisterSection`, `RegisterContextSection`, `SetVariable`, `RegisterToolProvider`, `OverrideConfig`, `AssembleAsync`, `RenderPrompt`, `RenderContextSections`)

- [ ] **Step 1: Write failing prompt assembly tests in `tests/Dsh.Core.Tools.Tests/SystemPromptAndToolsTests.cs`**

Cover:
- Deterministic `(Priority, Order)` section sorting, variable `{{name}}` substitution, `IncludeHarnessIdentity`, `PersonaPrefix`/`PersonaSuffix`, and separate `RenderContextSections`.
- `system-prompt/assemble` waterfall interception and `OverrideConfig` in a child `ScopeRuntime` scope.

- [ ] **Step 2: Run `Dsh.Core.Tools.Tests` to verify RED**

Run: `dotnet test tests/Dsh.Core.Tools.Tests/Dsh.Core.Tools.Tests.csproj --no-restore`
Expected: FAIL to compile (`SystemPromptPlugin`, `SystemPromptKeys`, `PromptSection` missing).

- [ ] **Step 3: Implement `PromptTypes.cs` and `SystemPromptService.cs`**

Follow `Ideation/4.md` §2. Ensure `[GeneratedRegex(@"\{\{([A-Za-z0-9_.-]+)\}\}")]` compiles cleanly on `partial class SystemPromptService`.

- [ ] **Step 4: Run `Dsh.Core.Tools.Tests` to verify GREEN**

Run: `dotnet test tests/Dsh.Core.Tools.Tests/Dsh.Core.Tools.Tests.csproj --no-restore`
Expected: PASS.

- [ ] **Step 5: Commit Task 5**

```bash
git add src/Dsh.Core.SystemPrompt/ tests/Dsh.Core.Tools.Tests/
git commit -m "feat(system-prompt): implement KV-cache-stable SystemPromptService"
```

---

### Task 6: `Dsh.Core.Tools` — Typed Tools, 4-Stage Pipeline & `NativeToolExecutor`

**Files:**
- Create: `src/Dsh.Core.Tools/ToolContracts.cs`
- Create: `src/Dsh.Core.Tools/ToolPipeline.cs`
- Create: `src/Dsh.Core.Tools/ToolsService.cs`
- Create: `src/Dsh.Core.Tools/NativeToolExecutor.cs`
- Modify: `tests/Dsh.Core.Tools.Tests/SystemPromptAndToolsTests.cs`

**Interfaces:**
- Consumes: `Cordis.Net`, `Dsh.Core.Scope`, `Dsh.Core.Session` (`LosslessJson`), `Dsh.Core.SystemPrompt`, `Dsh.Llm.Core`.
- Produces:
  - `ToolErrorCodes`, `ToolResolveContext`, `ToolWhenPredicate`, `ToolRegistrationOptions`, `ToolRunContext`, `IToolDefinition`, `ToolInvokeOutcome`, `TypedToolDefinition<TArgs, TOutput>`, `ToolBuilder`
  - `ToolExecutionRequest`, `PreToolDecision`, `ToolErrorInfo`, `ToolExecutionResult`, `PostToolContext`, `ToolBatchInput`, `ToolBatchResult`, `ToolGuardDelegate`, `ResolvedToolSet`, `IToolExecutor`
  - `ToolPipeline`, `ToolsKeys`, `ToolsPlugin`, `ToolsService`, `NativeToolExecutorPlugin`, `NativeToolExecutor`

- [ ] **Step 1: Add failing tools tests to `tests/Dsh.Core.Tools.Tests/SystemPromptAndToolsTests.cs`**

Include:
- `SystemPrompt_DeterministicOrdering_VariableSubstitution_AndToolSchemas` (`Ideation/4.md`)
- `Tools_ConditionalWhen_ScopeRestriction_Guards_AndPipelineInterception` (`Ideation/4.md`, plus testing `Restrict(...)` intersection and `tools/pre-execute` `RewriteArguments`)
- `NativeToolExecutor_OverlapsParallelRuns_AndEnforcesExclusiveBarrier` (`Ideation/4.md`)
- `ToolPipeline_EnforcesTimeoutMs_PreservesCallerAbort_AndFailsClosedOnBadJson` (Review Focus #3: tool with `TimeoutMs = 30` delaying `200ms` returns `IsError == true` with `ToolErrorCodes.ExecutionFailed` timeout message; pre-cancelled caller token returns `AbortedBeforeDispatch`; mid-run caller cancel returns `Aborted`; malformed JSON arguments return `InvalidArguments` without running `execute` and run as an exclusive barrier)

- [ ] **Step 2: Run `Dsh.Core.Tools.Tests` to verify RED**

Run: `dotnet test tests/Dsh.Core.Tools.Tests/Dsh.Core.Tools.Tests.csproj --no-restore`
Expected: FAIL to compile (`ToolsPlugin`, `ToolBuilder`, `NativeToolExecutorPlugin` missing).

- [ ] **Step 3: Implement `ToolContracts.cs`, `ToolPipeline.cs`, `ToolsService.cs`, and `NativeToolExecutor.cs`**

Follow `Ideation/4.md` §3, applying `ADR-012`:
- In `ToolPipeline.RunToolBodyAsync(ToolExecutionRequest req)`, if `req.Tool.TimeoutMs is { } timeoutMs and > 0`, create `using var timeoutCts = new CancellationTokenSource(timeoutMs); using var linked = CancellationTokenSource.CreateLinkedTokenSource(req.RunContext.CancellationToken, timeoutCts.Token);`, temporarily scope `req.RunContext.CancellationToken` to `linked.Token` via an `internal` helper on `ToolRunContext` during `InvokeRawAsync` (preserving `AdditionalContexts` and `TurnConcluded` on the same `ToolRunContext`), and catch `OperationCanceledException` when `!callerCt.IsCancellationRequested && timeoutCts.IsCancellationRequested` to throw `HarnessException($"Tool '{req.Name}' timed out after {timeoutMs}ms.", ToolErrorCodes.ExecutionFailed)`.
- Verify `JsonSchemaExporter.GetJsonSchemaAsNode(SchemaOptions, type)` / `SchemaOptions.GetJsonSchemaAsNode(type)` compiles cleanly on `.NET 10`.

- [ ] **Step 4: Run `Dsh.Core.Tools.Tests` to verify GREEN**

Run: `dotnet test tests/Dsh.Core.Tools.Tests/Dsh.Core.Tools.Tests.csproj --no-restore --blame-hang-timeout 10s`
Expected: PASS (`0` warnings).

- [ ] **Step 5: Commit Task 6**

```bash
git add src/Dsh.Core.Tools/ tests/Dsh.Core.Tools.Tests/
git commit -m "feat(tools): implement DefineTool, ToolPipeline with TimeoutMs, ToolsService, and NativeToolExecutor"
```

---

### Task 7: `Dsh.Llm.Core` — Streaming Protocol, `BlockAssembler`, `AssistantStreamAccumulator`, `LlmRuntime`

**Files:**
- Create: `src/Dsh.Llm.Core/StreamTypes.cs`
- Create: `src/Dsh.Llm.Core/BlockAssembler.cs`
- Create: `src/Dsh.Llm.Core/AssistantStream.cs`
- Create: `src/Dsh.Llm.Core/LlmRuntime.cs`
- Create: `tests/Dsh.Core.AgentLoop.Tests/LlmCoreTests.cs`

**Interfaces:**
- Consumes: `Cordis.Net`, `Dsh.Llm.Core` (`MessageTypes`, `HarnessException`).
- Produces:
  - `LlmFailureCodes`, `LlmFailure`, `LlmException`, `ReplayEnvelope`, `FinishReason` subtypes, `StreamChunk` subtypes, `SystemPromptUpdateMode`, `ToolUpdateMode`, `ResolvedModelInfo`, `RetryPolicy`, `GenerateOptions`
  - `BlockAssembler` (`Push`, `Blocks`, `ReplayState`, `InterruptedBlocks`)
  - `TimedStreamChunk`, `AssistantStreamRecord` subtypes, `AssistantStreamAccumulator` (`Push`, `Snapshot`, `Assemble`, `Expand`)
  - `LlmKeys`, `ILlmAdapter`, `PreparedLlmCall`, `LlmRuntimePlugin`, `LlmRuntime`

- [ ] **Step 1: Write failing tests in `tests/Dsh.Core.AgentLoop.Tests/LlmCoreTests.cs`**

Cover:
- `BlockAssembler_PrunesToolCallsAndReplayBlocksOnMaxTokens_AndIgnoresStragglersAfterBlockEnd` (Review Focus #4a: `MaxTokensFinish` strips `ToolCallBlock` and aligns `ReplayEnvelope.Blocks`, or nulls misaligned envelopes; `InterruptedBlocks` preserves non-whitespace text/reasoning and omits whitespace/tool-calls).
- `AssistantStreamAccumulator_CoalescesAndExpandsExactTimedDeltas`
- `LlmRuntime_OneShotPreparedCall_RouteProjection_AndNormalizedStreamFailures` (verifies `PreparedLlmCall` throws `InvalidPreparedCall` on second `Stream()` or drifted model; verifies `ProjectForRoute` strips `DeveloperMessage` and `DeferLoading` when `ToolUpdate == None` and replaces `ImageBlock`/`FileBlock` on text-only routes; verifies missing `FinishChunk` emits `StreamClosed` error chunk).

- [ ] **Step 2: Run `Dsh.Core.AgentLoop.Tests` to verify RED**

Run: `dotnet test tests/Dsh.Core.AgentLoop.Tests/Dsh.Core.AgentLoop.Tests.csproj --no-restore`
Expected: FAIL to compile (`BlockAssembler`, `AssistantStreamAccumulator`, `LlmRuntime` missing).

- [ ] **Step 3: Implement `StreamTypes.cs`, `BlockAssembler.cs`, `AssistantStream.cs`, and `LlmRuntime.cs`**

Follow `Ideation/5.md` §2.1–2.4.

- [ ] **Step 4: Run `Dsh.Core.AgentLoop.Tests` to verify GREEN**

Run: `dotnet test tests/Dsh.Core.AgentLoop.Tests/Dsh.Core.AgentLoop.Tests.csproj --no-restore --blame-hang-timeout 10s`
Expected: PASS.

- [ ] **Step 5: Commit Task 7**

```bash
git add src/Dsh.Llm.Core/ tests/Dsh.Core.AgentLoop.Tests/LlmCoreTests.cs
git commit -m "feat(llm-core): implement streaming types, BlockAssembler, AssistantStreamAccumulator, and LlmRuntime"
```

---

### Task 8: `Dsh.Llm.DeepSeek` — Direct HTTP Serializer, `.NET 10` `SseParser`, and Adapter

**Files:**
- Create: `src/Dsh.Llm.DeepSeek/DeepSeekSerializer.cs`
- Create: `src/Dsh.Llm.DeepSeek/DeepSeekSseTranslator.cs`
- Create: `src/Dsh.Llm.DeepSeek/DeepSeekAdapter.cs`
- Create: `tests/Dsh.Core.AgentLoop.Tests/DeepSeekAdapterTests.cs`

**Interfaces:**
- Consumes: `Cordis.Net`, `Dsh.Llm.Core`, `System.Net.ServerSentEvents.SseParser`.
- Produces:
  - `DeepSeekSerializer.SerializeRequest(GenerateOptions options, int defaultMaxTokens = 8192) -> JsonObject`
  - `DeepSeekSseTranslator.TranslateAsync`, `ClassifyProviderError`
  - `DeepSeekAdapterConfig`, `DeepSeekAdapter`, `DeepSeekApiKeyPlugin`

- [ ] **Step 1: Write failing tests in `tests/Dsh.Core.AgentLoop.Tests/DeepSeekAdapterTests.cs`**

Cover:
- `DeepSeekSerializer_HoistsLeadingSystemMessage_MergesSameRoleTurns_AndSerializesThinkingAndTools`
- `DeepSeekSseTranslator_TranslatesTextThinkingToolUseAndUsage` (feeds UTF-8 SSE frames through `MemoryStream`)
- `DeepSeekSseTranslator_HandlesDoneMarker_ThrowsRefusal_AndWrapsMalformedJson` (Review Focus #4b: `[DONE]` or `ping` ignored without crash, `stop_reason: "refusal"` throws `LlmFailureCodes.ContentRefused`, invalid JSON throws `LlmFailureCodes.MalformedResponse`)
- `DeepSeekAdapter_MapsHttpErrors_AndTriggersIdleWatchdogTimeout` (uses a fake `HttpMessageHandler` returning 429 + `Retry-After` and a hanging SSE stream with `StreamIdleTimeoutMs = 50` -> verifies `LlmFailureCodes.RateLimit` and `LlmFailureCodes.Timeout`)

- [ ] **Step 2: Run `Dsh.Core.AgentLoop.Tests` to verify RED**

Run: `dotnet test tests/Dsh.Core.AgentLoop.Tests/Dsh.Core.AgentLoop.Tests.csproj --no-restore`
Expected: FAIL to compile (`DeepSeekSerializer`, `DeepSeekSseTranslator`, `DeepSeekAdapter` missing).

- [ ] **Step 3: Implement `DeepSeekSerializer.cs`, `DeepSeekSseTranslator.cs`, and `DeepSeekAdapter.cs`**

Follow `Ideation/5.md` §3, applying `ADR-013`:
- In `DeepSeekSseTranslator.TranslateAsync`, ignore `sse.Data.Trim() == "[DONE]"` and catch `JsonException` on `JsonDocument.Parse(sse.Data)` wrapping as `Malformed("Invalid JSON in SSE frame")`.

- [ ] **Step 4: Run `Dsh.Core.AgentLoop.Tests` to verify GREEN**

Run: `dotnet test tests/Dsh.Core.AgentLoop.Tests/Dsh.Core.AgentLoop.Tests.csproj --no-restore --blame-hang-timeout 10s`
Expected: PASS.

- [ ] **Step 5: Commit Task 8**

```bash
git add src/Dsh.Llm.DeepSeek/ tests/Dsh.Core.AgentLoop.Tests/DeepSeekAdapterTests.cs
git commit -m "feat(llm-deepseek): implement DeepSeekSerializer, SseParser translator, and DeepSeekAdapter"
```

---

### Task 9: `Dsh.Core.Agent` — Agent Contracts & `AgentRegistry`

**Files:**
- Create: `src/Dsh.Core.Agent/AgentContracts.cs`
- Create: `src/Dsh.Core.Agent/AgentRegistry.cs`
- Create: `tests/Dsh.Core.AgentLoop.Tests/AgentRegistryTests.cs`

**Interfaces:**
- Consumes: `Cordis.Net`, `Dsh.Core.Scope`, `Dsh.Core.Session`, `Dsh.Llm.Core`.
- Produces:
  - `AgentStatus`, `InboxTarget`, `ModelSelection`, `AgentOptions`, `CreateAgentOptions`, `AgentCancelCause`, `CancelOptions`, `IAgentInbox`, `IAgent`, `AgentHandle`, `IAgentFactory`
  - `PreStepPayload`, `PreStepDecision`, `RequestErrorPayload`, `RequestErrorAction`, `AssistantStreamFrame` subtypes, `AssistantStreamEndOutcome`, `AssistantStreamPayload`, `AgentStatusPayload`, `TurnStoppingPayload`, `AgentErrorPayload`, `AgentKeys`
  - `AgentRegistryPlugin`, `AgentRegistry`

- [ ] **Step 1: Write failing tests in `tests/Dsh.Core.AgentLoop.Tests/AgentRegistryTests.cs`**

Verify `AgentRegistry.WithInitiatorAsync` nests/restores `CurrentInitiator` across `await` boundaries, `SetFactory` rejects duplicate factories and unregisters on effect disposal, `Enter`/`Leave` prevents duplicate IDs and emits `AgentKeys.Disposed`, and `CreateAsync` fails clearly when no factory is mounted.

- [ ] **Step 2: Run `Dsh.Core.AgentLoop.Tests` to verify RED**

Run: `dotnet test tests/Dsh.Core.AgentLoop.Tests/Dsh.Core.AgentLoop.Tests.csproj --no-restore`
Expected: FAIL to compile (`AgentRegistryPlugin`, `AgentKeys` missing).

- [ ] **Step 3: Implement `AgentContracts.cs` and `AgentRegistry.cs`**

Follow `Ideation/5.md` §4.

- [ ] **Step 4: Run `Dsh.Core.AgentLoop.Tests` to verify GREEN**

Run: `dotnet test tests/Dsh.Core.AgentLoop.Tests/Dsh.Core.AgentLoop.Tests.csproj --no-restore`
Expected: PASS.

- [ ] **Step 5: Commit Task 9**

```bash
git add src/Dsh.Core.Agent/ tests/Dsh.Core.AgentLoop.Tests/AgentRegistryTests.cs
git commit -m "feat(agent): implement IAgent contracts and AgentRegistry initiator scope"
```

---

### Task 10: `Dsh.Core.AgentLoop` — `ReactLoopAgent`, Durable Inbox & End-to-End Integration

**Files:**
- Create: `src/Dsh.Core.AgentLoop/ReactLoopInbox.cs`
- Create: `src/Dsh.Core.AgentLoop/AssistantStreamAttempt.cs`
- Create: `src/Dsh.Core.AgentLoop/SystemPromptProjection.cs`
- Create: `src/Dsh.Core.AgentLoop/ReactLoopAgent.cs`
- Create: `src/Dsh.Core.AgentLoop/AgentLoopPlugin.cs`
- Create: `tests/Dsh.Core.AgentLoop.Tests/AgentLoopIntegrationTests.cs`

**Interfaces:**
- Consumes: `Cordis.Net`, `Dsh.Core.Scope`, `Dsh.Core.Session`, `Dsh.Core.SystemPrompt`, `Dsh.Core.Tools`, `Dsh.Core.Agent`, `Dsh.Llm.Core`.
- Produces:
  - `InboxSpliceData`, `AssistantAttemptData`, `AssistantMessageWithStreamData`
  - `AgentLoopPlugin` (`@dsh/agent-loop` registering `IAgentFactory` on `AgentKeys.Agents`)

- [ ] **Step 1: Write failing integration tests in `tests/Dsh.Core.AgentLoop.Tests/AgentLoopIntegrationTests.cs`**

Include:
- `FullLoop_MultiStepToolCall_LiveFrames_AndCompactStreamReplay` (`Ideation/5.md`)
- `InStepRetry_LogsAssistantAttempt_AndDoesNotDuplicateUserMessage` (`Ideation/5.md`)
- `TurnStopping_SteeringExtendsTurnWithoutListenerOrderCoupling` (`Ideation/5.md`)
- `MidStreamCancel_CommitsDeliveredTextAndSetsAbortedTurnEnd` (Review Focus #5a: cancels via `agent.Cancel(new AgentCancelCause("user"))` mid-stream after first text delta -> asserts `AssistantMessage` committed with `Interrupted: true`, visible text preserved, and `TurnEnd` reason `"aborted"`)
- `MidStepToolCrash_SynthesizesOutcomeUnknownToolResultAndClosesStep` (Review Focus #5b: `tools/execute` middleware throws after `ToolCall` is logged -> asserts `TOOL_OUTCOME_UNKNOWN` `ToolResult` closer committed, `StepEnd` and `TurnEnd` closed, and `AgentKeys.Error` emitted)

- [ ] **Step 2: Run `Dsh.Core.AgentLoop.Tests` to verify RED**

Run: `dotnet test tests/Dsh.Core.AgentLoop.Tests/Dsh.Core.AgentLoop.Tests.csproj --no-restore`
Expected: FAIL to compile (`AgentLoopPlugin` missing).

- [ ] **Step 3: Implement `ReactLoopInbox.cs`, `AssistantStreamAttempt.cs`, `SystemPromptProjection.cs`, `ReactLoopAgent.cs`, and `AgentLoopPlugin.cs`**

Follow `Ideation/5.md` §5, applying `ADR-014`:
- Use `await using var watchSub = _root.On(SessionKeys.Event, ...);` in `ReactLoopAgent.RunStepAsync`.
- Use explicit `ContentBlock[]` target typing in `SystemPromptProjection.Reconcile`.

- [ ] **Step 4: Run full solution test suite**

Run: `dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s`
Expected: ALL test projects (`Cordis.Net.Tests`, `Cordis.Net.Loader.Tests`, `Dsh.Core.Session.Tests`, `Dsh.Core.Tools.Tests`, `Dsh.Core.AgentLoop.Tests`) pass with `0` failed, `0` skipped, and `0` warnings.

- [ ] **Step 5: Update `docs/architecture-decisions.md` Milestone 2 status and commit Task 10**

```bash
git add src/Dsh.Core.AgentLoop/ tests/Dsh.Core.AgentLoop.Tests/AgentLoopIntegrationTests.cs docs/architecture-decisions.md
git commit -m "feat(agent-loop): implement ReactLoopAgent, durable inbox, and end-to-end spine tests"
```
