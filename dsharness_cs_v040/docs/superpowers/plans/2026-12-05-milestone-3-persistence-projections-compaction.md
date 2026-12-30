# Milestone 3 (Persistence, Projections & Basic Compaction) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Implement crash-safe JSONL session persistence (`Dsh.Session.Persistence.Jsonl`), eager pure projection read models (`Dsh.Session.Projection`), and KV-cache-preserving context compaction (`Dsh.Compaction.Basic`), plus two thread-safe read helpers in `Dsh.Core.Session` (`DeriveEventMessage` and `LatestRequestHeader`) backed by comprehensive tests in `Dsh.Core.Session.Tests` and `Dsh.Milestone3.Tests`.

**Architecture:** `Dsh.Session.Persistence.Jsonl` subscribes once globally to `SessionKeys.Event`, `SessionKeys.Flush`, and `SessionKeys.Disposed` to drive an ordered write-behind `Channel<SessionEvent>` router into single-owner `ISessionHandle` writers with atomic temp-file header creation, `RandomAccess.SetLength` torn-tail repair, and `RandomAccess.FlushToDisk`. `Dsh.Session.Projection` subscribes once globally to `SessionKeys.Event` to advance registered pure `IProjectionDefinition<TState>` units synchronously with reference-equality change suppression, lazy catch-up folding, retained handles after unregistration, and `RestoreFloor` safety. `Dsh.Compaction.Basic` layers `ToolPairingBalance` (`cutBalanced`), `TokenMeterService` + $O(1)$ `ContextPressureProjection` shadow-price enforcement, `Rune`-safe `ToolResultPruner`, `KvCacheSummarizer`, and bracket-first `BasicCompactionEngine` (`AgentKeys.PreStep` + `AgentKeys.RequestError` + manual `CompactNowAsync`/`CompactRegionAsync`).

**Tech Stack:** .NET 10 (`net10.0`), C# 14 (`System.Threading.Lock`, `System.Text.Rune`), `System.Threading.Channels`, `System.IO.RandomAccess`, `Microsoft.NET.Test.Sdk 17.13.0`, `xunit 2.9.3`, `xunit.runner.visualstudio 3.0.2`.

**Spec:** [docs/superpowers/specs/2026-12-05-milestone-3-persistence-projections-compaction-design.md](../specs/2026-12-05-milestone-3-persistence-projections-compaction-design.md)
**Architecture Decisions:** [docs/architecture-decisions.md](../../architecture-decisions.md) (`ADR-015` – `ADR-017`)
**Source Blueprint:** [Ideation/6.md](../../../Ideation/6.md)

## Global Constraints

- Inherit [Directory.Build.props](../../../Directory.Build.props): `TargetFramework`: `net10.0`, `LangVersion`: `14`, `Nullable`: `enable`, `ImplicitUsings`: `enable`, `TreatWarningsAsErrors`: `true`.
- Zero new external NuGet packages for `src/` projects (`Dsh.Core.Session`, `Dsh.Session.Persistence.Jsonl`, `Dsh.Session.Projection`, `Dsh.Compaction.Basic`).
- Test projects use `Microsoft.NET.Test.Sdk` (`17.13.0`), `xunit` (`2.9.3`), `xunit.runner.visualstudio` (`3.0.2`).
- Use `HarnessContext.On` (not non-existent `ctx.Events.On`/`OnAsync`/`OnWaterfall`) with `new EventOptions(Global: true)` for global event listeners, `root.Plugin(plugin, cfg).AwaitAsync()` in tests, and `SessionRepair.OpenTurnClosers(events, "interrupted")`.
- Guard `Session.DeriveEventMessage` and `Session.LatestRequestHeader` under `Session._gate`.
- All tests run with `--no-restore --blame-hang-timeout 10s` after Task 1 package restore and must pass with `0` warnings.

## Review Focus

- **Persistence teardown, crash tail & error recovery:** `SessionWriteBehindRouter.WriterLane.RunLoopAsync` completes already-dequeued disk writes with `CancellationToken.None` (never dropping batches on shutdown), pauses background auto-flushes on I/O failure while retaining pending batches in seq order for `FlushAsync` retry, hides torn trailing JSON fragments on `ReadAsync` while truncating via `RandomAccess.SetLength` before first append, and tracks `SessionKeys.Disposed` close tasks so `OpenAsync(..., Write)` / `DisposeAsync()` never race. (Task 2)
- **Projection safety & shrunk-log rejection:** `SessionProjectionRegistry` reads `(AsOfSeq, State, LastView)` under `lock (cell)`, retains synchronous folding on disposed `IProjectionHandle<TState>` handles, and fails closed when `Restore`/`Hydrate` receives `baseSeq > 0` with logs truncated below `RestoreFloor`. (Task 3)
- **Surrogate-safe pruning & strict shadow-price adjacency:** `ToolResultPruner` slices text by `Rune` without orphaning UTF-16 surrogates, preserves non-text block order, and `ContextPressureProjection` rejects non-adjacent `compaction/summary` or `compaction/prune` events without a matching `ReplaceSurfaceOp`. (Task 4)
- **KV-cache replay & ReAct recovery loop:** `KvCacheSummarizer` replays surface node-0 `SystemMessage`, `LatestRequestHeader().Tools`, and shadowed messages with `Purpose: "compaction"`; `BasicCompactionEngine` closes `compaction/end` once on error/shrink-failure, recovers inside the open bracket via `CompactionKeys.SummaryError`, and recovers from `ContextWindowExceeded` via `AgentKeys.RequestError` returning `RequestErrorAction.Retry`. (Task 5)

## File Structure

- Modify: `Dsh.slnx` — add `src/Dsh.Session.Persistence.Jsonl`, `src/Dsh.Session.Projection`, `src/Dsh.Compaction.Basic`, and `tests/Dsh.Milestone3.Tests`.
- Modify: `src/Dsh.Core.Session/Session.cs` — add lock-guarded `DeriveEventMessage(SessionEvent)` and `LatestRequestHeader()`.
- Modify: `tests/Dsh.Core.Session.Tests/ScopeAndSessionTests.cs` — test `DeriveEventMessage` and `LatestRequestHeader`.
- Create: `src/Dsh.Session.Persistence.Jsonl/Dsh.Session.Persistence.Jsonl.csproj`, `PersistenceAbstractions.cs`, `JsonlSessionHandle.cs`, `SessionWriteBehindRouter.cs`, `JsonlSessionPersistence.cs`.
- Create: `src/Dsh.Session.Projection/Dsh.Session.Projection.csproj`, `ProjectionTypes.cs`, `SessionProjectionRegistry.cs`, `BuiltinProjections.cs`.
- Create: `src/Dsh.Compaction.Basic/Dsh.Compaction.Basic.csproj`, `CompactionTypes.cs`, `ToolPairingBalance.cs`, `TokenMeterService.cs`, `ToolResultPruner.cs`, `KvCacheSummarizer.cs`, `BasicCompactionEngine.cs`.
- Create: `tests/Dsh.Milestone3.Tests/Dsh.Milestone3.Tests.csproj`, `PersistenceTests.cs`, `ProjectionTests.cs`, `PruningAndMeterTests.cs`, `CompactionIntegrationTests.cs`.

---

### Task 1: Solution Scaffolding & `Dsh.Core.Session` Read Helpers

**Files:**
- Modify: `Dsh.slnx`
- Modify: `src/Dsh.Core.Session/Session.cs`
- Modify: `tests/Dsh.Core.Session.Tests/ScopeAndSessionTests.cs`
- Create: `src/Dsh.Session.Persistence.Jsonl/Dsh.Session.Persistence.Jsonl.csproj`
- Create: `src/Dsh.Session.Projection/Dsh.Session.Projection.csproj`
- Create: `src/Dsh.Compaction.Basic/Dsh.Compaction.Basic.csproj`
- Create: `tests/Dsh.Milestone3.Tests/Dsh.Milestone3.Tests.csproj`

**Interfaces:**
- Produces:
  - `Session.DeriveEventMessage(SessionEvent ev) -> Message?` (guarded under `_gate`).
  - `Session.LatestRequestHeader() -> RequestHeaderEventData?` (guarded under `_gate`).
  - Restored solution build (`Dsh.slnx`) including the 3 new `src/` projects and `tests/Dsh.Milestone3.Tests`.

- [ ] **Step 1: Add `.csproj` scaffolds and register in `Dsh.slnx`**

Create the 3 `src/` `.csproj` files (`Dsh.Session.Persistence.Jsonl` referencing `Cordis.Net`, `Dsh.Core.Session`, `Dsh.Llm.Core`; `Dsh.Session.Projection` referencing `Cordis.Net`, `Dsh.Core.Session`, `Dsh.Llm.Core`; `Dsh.Compaction.Basic` referencing `Cordis.Net`, `Dsh.Core.Session`, `Dsh.Core.Agent`, `Dsh.Llm.Core`, `Dsh.Session.Projection`) and `tests/Dsh.Milestone3.Tests/Dsh.Milestone3.Tests.csproj` (with `Microsoft.NET.Test.Sdk 17.13.0`, `xunit 2.9.3`, `xunit.runner.visualstudio 3.0.2`, and references to `Cordis.Net`, `Dsh.Core.Session`, `Dsh.Core.Agent`, `Dsh.Core.AgentLoop`, `Dsh.Core.SystemPrompt`, `Dsh.Core.Tools`, `Dsh.Llm.Core`, `Dsh.Session.Persistence.Jsonl`, `Dsh.Session.Projection`, `Dsh.Compaction.Basic`).

- [ ] **Step 2: Write failing tests in `tests/Dsh.Core.Session.Tests/ScopeAndSessionTests.cs`**

Verify `Session.DeriveEventMessage` applies registered `ISessionMessageProjection` overrides (and returns `null` for log-only events), and `Session.LatestRequestHeader()` returns `null` when absent and returns the most recently appended `RequestHeaderEventData`.

- [ ] **Step 3: Run `Dsh.Core.Session.Tests` to verify RED (compile failure on missing methods)**

- [ ] **Step 4: Implement `DeriveEventMessage` and `LatestRequestHeader` in `src/Dsh.Core.Session/Session.cs` under `lock (_gate)`**

- [ ] **Step 5: Run `dotnet build Dsh.slnx` (once to restore assets for `Dsh.Milestone3.Tests` as needed) and `dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s`, then commit**

---

### Task 2: `Dsh.Session.Persistence.Jsonl` (Handles, Write-Behind Router, Torn-Tail Repair & Plugin)

**Files:**
- Create: `src/Dsh.Session.Persistence.Jsonl/PersistenceAbstractions.cs`
- Create: `src/Dsh.Session.Persistence.Jsonl/JsonlSessionHandle.cs`
- Create: `src/Dsh.Session.Persistence.Jsonl/SessionWriteBehindRouter.cs`
- Create: `src/Dsh.Session.Persistence.Jsonl/JsonlSessionPersistence.cs`
- Create: `tests/Dsh.Milestone3.Tests/PersistenceTests.cs`

**Interfaces:**
- Consumes: `Cordis.Net` (`HarnessContext.On` with `EventOptions(Global: true)`), `Dsh.Core.Session` (`SessionKeys`, `Session`, `SessionHeader`, `SessionEvent`, `LosslessJson`), `Dsh.Llm.Core` (`HarnessException`).
- Produces: `ISessionHandle`, `ISessionPersistence`, `PersistenceKeys.SessionPersistence`, `JsonlSessionPersistencePlugin`, `JsonlPersistenceConfig`, persistence exception taxonomy.

- [ ] **Step 1: Write failing tests in `tests/Dsh.Milestone3.Tests/PersistenceTests.cs`**

Cover:
1. Write-behind channel batching, `SessionStore.FlushAsync` -> `RandomAccess.FlushToDisk` durability, and single-writer lock (`SessionAlreadyOwnedException`) while concurrent read handles (`SessionAccess.Read`) succeed.
2. Crash torn-tail recovery: incomplete trailing line without `\n` AND corrupt last JSON line hidden from `ReadAsync` (`HasTornTail: true`), truncated via `RandomAccess.SetLength` before first append, followed by `SessionRepair.OpenTurnClosers(read.Events, "interrupted")`.
3. Distinct error taxonomy (`SessionFormatUnsupportedException` vs mid-log `SessionPersistenceCorruptionException`, `SessionNotFoundException`, `SessionAlreadyExistsException`, `SessionReadOnlyException`, `SessionHandleClosedException`, monotonicity shrink check).
4. Unmaterialized `CreateAsync` -> `CloseAsync` -> `OpenAsync`/`StatAsync`/`ListAsync` lifecycle.
5. Background write-behind failure pausing automatic flushes while preserving failed + subsequent events in exact `Seq` order until explicit `FlushAsync` retries and succeeds.
6. Shutdown (`DisposeAsync` / `SessionKeys.Disposed`) draining queued events cleanly without losing batches or racing immediate `OpenAsync(..., Write)`.

- [ ] **Step 2: Run `Dsh.Milestone3.Tests` to verify RED**

- [ ] **Step 3: Implement `PersistenceAbstractions.cs`, `JsonlSessionHandle.cs`, `SessionWriteBehindRouter.cs`, and `JsonlSessionPersistence.cs` per `Ideation/6.md` §2 + `ADR-015` fixes**

- [ ] **Step 4: Run `dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s` to verify GREEN (0 warnings), then commit**

---

### Task 3: `Dsh.Session.Projection` (Pure Fold Registry, Watermarks, `RestoreFloor` & `TurnBoundaryProjection`)

**Files:**
- Create: `src/Dsh.Session.Projection/ProjectionTypes.cs`
- Create: `src/Dsh.Session.Projection/SessionProjectionRegistry.cs`
- Create: `src/Dsh.Session.Projection/BuiltinProjections.cs`
- Create: `tests/Dsh.Milestone3.Tests/ProjectionTests.cs`

**Interfaces:**
- Consumes: `Cordis.Net` (`HarnessContext.On` Global), `Dsh.Core.Session` (`SessionKeys`, `Session`, `LosslessJson`).
- Produces: `IProjectionDefinition<TState>`, `IProjectionWire<TState>`, `IProjectionHandle<TState>`, `ProjectionSnapshot`, `ProjectionCheckpoint`, `RestoreResult`, `ProjectionKeys.Projections`, `SessionProjectionPlugin`, `SessionProjectionRegistry`, `TurnBoundaryProjection`.

- [ ] **Step 1: Write failing tests in `tests/Dsh.Milestone3.Tests/ProjectionTests.cs`**

Cover:
1. Eager fold on `session/event` with `TurnBoundaryProjection`, `OnChanged` / `OnEventChanged` firing ONLY when state reference changes AND client view changes (`ReferenceEquals` suppression test).
2. Lazy materialization when registering after events have already been appended.
3. Unregistering (`IProjectionHandle<TState>.DisposeAsync`) preserves retained handle synchronous folding while dropping key from `SummaryKeys`/`Snapshot` and retaining `ReleasedCells` in `Checkpoint`.
4. `RestoreFloor` (`minUsableSeq - 1`), `ViewCheckpoint` zero-I/O read, `Restore` throwing `InvalidOperationException` when partial suffix (`baseSeq > 0`) falls short of watermark, and `Hydrate` seeding live session cells.
5. `Register` rejecting duplicate key with mismatched `StateVersion` and guarding inactive `UseContext.Fiber`.

- [ ] **Step 2: Run `Dsh.Milestone3.Tests` to verify RED**

- [ ] **Step 3: Implement `ProjectionTypes.cs`, `SessionProjectionRegistry.cs`, and `BuiltinProjections.cs` per `Ideation/6.md` §3 + `ADR-016` fixes**

- [ ] **Step 4: Run `dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s` to verify GREEN (0 warnings), then commit**

---

### Task 4: `Dsh.Compaction.Basic` Part 1 (`ToolPairingBalance`, `TokenMeterService` + `ContextPressureProjection`, `ToolResultPruner`)

**Files:**
- Create: `src/Dsh.Compaction.Basic/CompactionTypes.cs`
- Create: `src/Dsh.Compaction.Basic/ToolPairingBalance.cs`
- Create: `src/Dsh.Compaction.Basic/TokenMeterService.cs`
- Create: `src/Dsh.Compaction.Basic/ToolResultPruner.cs`
- Create: `tests/Dsh.Milestone3.Tests/PruningAndMeterTests.cs`

**Interfaces:**
- Consumes: `Cordis.Net`, `Dsh.Core.Session` (`Session`, `DeriveEventMessage`, `LatestRequestHeader`), `Dsh.Core.Agent`, `Dsh.Llm.Core`, `Dsh.Session.Projection`.
- Produces: `CompactionEventTypes`, `CompactionKeys`, `ICompactionEngine`, `ToolPairingBalance`, `TokenMeterPlugin`, `TokenMeterService`, `ContextPressureProjection`, `ToolResultPrunerPlugin`, `ToolResultPruner`.

- [ ] **Step 1: Write failing tests in `tests/Dsh.Milestone3.Tests/PruningAndMeterTests.cs`**

Cover:
1. `ToolPairingBalance`: balanced cuts around user/assistant messages, returning `false` between `tool-call` and `tool/result`, cache rebuild on `Surface.ReplaceGeneration` change, and throwing on unmatched `tool/result`.
2. `TokenMeterService`: route/heuristic estimation, tool schema overhead, and provider `TokenUsage` anchoring (`anchorUsage >= prefixEstimate` vs tail delta).
3. `ContextPressureProjection`: atomic `compaction/prune` + `ReplaceSurfaceOp` updating `ProjectedSurfaceTokens` and clearing `PendingClaim`, and throwing `InvalidOperationException` when a claim is NOT followed immediately by matching `ReplaceSurfaceOp`.
4. `ToolResultPruner`: `Rune`-safe slicing keeping UTF-16 surrogate pairs (`🚀`) valid, preserving non-text `ImageBlock` relative order around pruned text, and verifying `ReadContextPressure(session)` drops immediately.

- [ ] **Step 2: Run `Dsh.Milestone3.Tests` to verify RED**

- [ ] **Step 3: Implement `CompactionTypes.cs`, `ToolPairingBalance.cs`, `TokenMeterService.cs`, and `ToolResultPruner.cs` per `Ideation/6.md` §4.1–§4.4 + `ADR-017` sync fix**

- [ ] **Step 4: Run `dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s` to verify GREEN (0 warnings), then commit**

---

### Task 5: `Dsh.Compaction.Basic` Part 2 (`KvCacheSummarizer`, `BasicCompactionEngine` & End-to-End AgentLoop Integration)

**Files:**
- Create: `src/Dsh.Compaction.Basic/KvCacheSummarizer.cs`
- Create: `src/Dsh.Compaction.Basic/BasicCompactionEngine.cs`
- Create: `tests/Dsh.Milestone3.Tests/CompactionIntegrationTests.cs`

**Interfaces:**
- Consumes: `Dsh.Llm.Core` (`LlmRuntime`, `LlmKeys`), `Dsh.Core.Agent` (`IAgent`, `AgentKeys`), `Dsh.Core.AgentLoop` (for full integration tests), `Dsh.Core.Session` (`Session`, `LatestRequestHeader`, `DeriveEventMessage`), `Dsh.Session.Projection`, `Dsh.Compaction.Basic` Part 1.
- Produces: `KvCacheSummarizer`, `BasicCompactionPlugin`, `BasicCompactionConfig`, `ModelCompactPolicy`, `BasicCompactionEngine` implementing `ICompactionEngine`.

- [ ] **Step 1: Write failing tests in `tests/Dsh.Milestone3.Tests/CompactionIntegrationTests.cs`**

Cover:
1. `BasicCompaction_ReplaysExactSystemAndHistoryPrefix_WithCompactionPurpose` (node 0 `SystemMessage`, `LatestRequestHeader().Tools`, shadowed span, `Purpose == "compaction"`, `<compacted-summary>` checkpoint source, token shrink).
2. `CompactNowAsync` running inside `RunMaintenanceAsync` with `turn: null`, tolerant of append-only tail growth outside selected span (`StabilityMode.SelectedSpan`), and calling `store.FlushAsync`.
3. `CompactionKeys.SummaryError` waterfall recovery retrying inside the same `compaction/start..end` bracket; shrink-check failure (`summary-failed`) and concurrent lock (`busy`) closing cleanly; forked session (`EndSeed`) clearing unmatched prior compaction lock.
4. Full `ReactLoopAgent` integration:
   - `AgentKeys.PreStep` pressure compaction (both prune-only avoiding LLM summary call, and full prune + summarize path),
   - `AgentKeys.RequestError` `ContextWindowExceeded` recovery returning `RequestErrorAction.Retry` and succeeding on the retried step.

- [ ] **Step 2: Run `Dsh.Milestone3.Tests` to verify RED**

- [ ] **Step 3: Implement `KvCacheSummarizer.cs` and `BasicCompactionEngine.cs` per `Ideation/6.md` §4.5–§4.6 + `ADR-017` fixes**

- [ ] **Step 4: Run full `dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s` to verify GREEN (0 warnings), update `docs/architecture-decisions.md` Milestone 3 status after verification, and commit**
