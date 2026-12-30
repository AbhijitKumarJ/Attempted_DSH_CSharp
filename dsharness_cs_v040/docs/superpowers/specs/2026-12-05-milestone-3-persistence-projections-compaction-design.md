# Milestone 3 Design: Persistence, Projections & Basic Compaction

**Date:** 2026-12-05
**Status:** Approved
**Source Specification:** [Ideation/6.md](../../../Ideation/6.md)
**Architecture Log:** [docs/architecture-decisions.md](../../architecture-decisions.md) (`ADR-015` – `ADR-017`)

## Intent & Why

Add crash-safe JSONL session durability, eager log-derived projection read models with `RestoreFloor` recovery anchors, and KV-cache-preserving context condensation (`cutBalanced`, shadow-priced token accounting, Unicode-scalar tool-result pruning, and bracketed LLM summarization) on top of Milestone 2's `SessionKeys` and `AgentKeys` event buses — keeping `Dsh.Core.Session` free of disk I/O and compaction policy state.

## Goals, Non-Goals & Anti-Goals

- **Goals:**
  - Expose thread-safe read helpers `Session.DeriveEventMessage(SessionEvent)` and `Session.LatestRequestHeader()` in `Dsh.Core.Session`.
  - Implement `Dsh.Session.Persistence.Jsonl`: `ISessionPersistence`, `ISessionHandle`, distinct persistence exception taxonomy, bounded write-behind `Channel<SessionEvent>` router, atomic temp-file header materialization, `FileShare.None` `.lock` write ownership, `RandomAccess.SetLength` torn-tail repair, and `RandomAccess.FlushToDisk` durability barriers.
  - Implement `Dsh.Session.Projection`: single-subscription `SessionProjectionRegistry`, reference-equality change suppression, lazy catch-up folding, retained `IProjectionHandle<TState>` evaluation after unregistration, `RestoreFloor` shrunk-log rejection, and `TurnBoundaryProjection`.
  - Implement `Dsh.Compaction.Basic`: `ToolPairingBalance` (`cutBalanced`), `TokenMeterService` + $O(1)$ `ContextPressureProjection` enforcing adjacent `ShadowPriceClaim` pairs, `ToolResultPruner` (`Rune`-safe head/middle/tail pruning preserving rich blocks), `KvCacheSummarizer` (`"compaction"` purpose prefix replay), and bracket-first `BasicCompactionEngine` (`PreStep` + `RequestError` recovery + manual `CompactNowAsync` / `CompactRegionAsync`).
  - Add comprehensive unit and end-to-end integration tests in `tests/Dsh.Milestone3.Tests` and `tests/Dsh.Core.Session.Tests`.
- **Non-Goals (Milestone 3):**
  - Zstandard frame compression (`ZstdSharp.Port`) — deferred beyond Milestone 3 baseline.
  - Stdio JSON-RPC 2.0 SDK protocol/server/client (`Dsh.Sdk.*`) — deferred to Milestone 4.
  - Built-in CLI tool plugins (`@dsh/tool-bash`, `@dsh/tool-fs`) and `Dsh.Cli` bundle wiring — deferred to Milestone 3/4 follow-up.
- **Anti-Goals:**
  - Adding disk I/O or compaction policy state inside `Dsh.Core.Session`.
  - Breaking UTF-16 surrogate pairs when pruning oversized tool results.
  - Separating `tool-call` blocks from their matching `tool/result` nodes during compaction cuts.
  - Silently ignoring a shrunk physical log on partial checkpoint restore (`RestoreFloor` must force full seq-0 re-read).

## Constraints

- Inherit [Directory.Build.props](../../../Directory.Build.props): `TargetFramework`: `net10.0`, `LangVersion` 14, `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`.
- Zero new external NuGet packages in `src/` projects (`Dsh.Session.Persistence.Jsonl`, `Dsh.Session.Projection`, `Dsh.Compaction.Basic`).
- Test projects use `Microsoft.NET.Test.Sdk` (`17.13.0`), `xunit` (`2.9.3`), `xunit.runner.visualstudio` (`3.0.2`).

## Spec Fixes Incorporated into Design

1. **Thread-safe `Session` helpers (`ADR-015`):** Guard `Session.DeriveEventMessage` and `Session.LatestRequestHeader` under `Session._gate` to prevent races with concurrent `ReactLoopAgent` appends.
2. **Cordis `EventBus` API alignment & global event visibility (`ADR-015`, `ADR-016`, `ADR-017`):** Use `HarnessContext.On` (with `Func<Session, ValueTask>` for `SessionKeys.Flush` and waterfall overloads for `AgentKeys.PreStep`/`AgentKeys.RequestError`) and `new EventOptions(Global: true)` instead of non-existent `ctx.Events.On` / `ctx.Events.OnAsync` / `ctx.Events.OnWaterfall` and `root.Plugin(...).AwaitAsync()` instead of `root.PluginAsync(...)`; pass `"interrupted"` (`string`) to `SessionRepair.OpenTurnClosers`.
3. **Zero event drop & race-free teardown in write-behind router (`ADR-015`):** Pass `CancellationToken.None` to in-flight `Handle.AppendAsync` inside `WriterLane.RunLoopAsync` once a batch is dequeued from `Channel`, open `ScanFile` with `FileShare.ReadWrite`, and track background `SessionKeys.Disposed` close tasks in `JsonlSessionPersistence` so `DisposeAsync()` and `OpenAsync(..., Write)` never race.
4. **Atomic cell & `cutBalanced` synchronization (`ADR-016`, `ADR-017`):** Check `UseContext.Fiber.AssertActive()` before `_units` mutation in `SessionProjectionRegistry.Register`, read `(cell.AsOfSeq, cell.State, cell.LastView)` under `lock (cell)` in `Checkpoint` / `Snapshot`, and synchronize `ToolPairingBalance.SyncCache` against concurrent `Surface` updates.
