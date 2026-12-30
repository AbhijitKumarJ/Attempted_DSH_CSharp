# DeepSeek Harness v0.4.0-rc.1 Additive .NET Migration — Design

**Date:** 2026-12-29
**Status:** Ready for approval (builder check resolved)
**Target repository:** `/media/abhijit/22e2764f-e5ef-4ef1-85c1-6af2142bfe90/VideosNew/ds_harness/dsharness_cs_v040`

## Sources

- **Baseline upstream (`0.2.2-rc.5`):** `/media/abhijit/22e2764f-e5ef-4ef1-85c1-6af2142bfe90/VideosNew/ds_harness/dsharness` (388 workspace packages)
- **Previous .NET port (reference & seed):** `/media/abhijit/22e2764f-e5ef-4ef1-85c1-6af2142bfe90/VideosNew/ds_harness/dsharness_cs` (`main` at `410e683`, Milestones 1–25 complete, 61 projects: 41 `src/`, 20 `tests/`, 367 tests)
- **New upstream (`0.4.0-rc.1`):** `/media/abhijit/22e2764f-e5ef-4ef1-85c1-6af2142bfe90/VideosNew/ds_harness/deepseek-harness-dsh-v0.4.0-rc.1` (472 workspace packages: +110 added, −26 removed, 362 common)

## Intent & Why

Bring `dsharness_cs`'s existing .NET 10 NativeAOT port up to parity with the new `v0.4.0-rc.1` features that fit its current **CLI / SDK / ACP / Headless** surface, while **preserving every existing behavior and custom extension** from `dsharness_cs` (including features removed or refactored upstream).

The user's conflict rule is binding across every milestone:
> Keep `dsharness_cs` behavior by default and flag every upstream conflict in ADRs rather than overwriting or removing custom work.

## Goals, Non-Goals & Anti-Goals

### Goals
- Seed `dsharness_cs_v040` cleanly from `dsharness_cs` tracked files (`410e683`) without modifying `dsharness_cs` and without copying generated `TestResults/` (~9.5 GB).
- Preserve all 61 baseline projects, 367 tests, ADRs 001–025, `Cordis.Net` zero-DI micro-kernel, global trim/AOT cleanliness, Zstd frame persistence (`.jsonl.zst`), dangling-symlink sandbox guard, Windows ACL trampoline, `Dsh.Workflow`, `Dsh.Session.WorkingDirectory` (`tool-working-directory`), and `Dsh.Subagent` M12 structured output.
- Port the **in-scope `v0.4.0-rc.1` feature delta** (Milestones 26–30 below) using the existing `dsharness_cs` conventions: TDD, source-generated `LosslessJson` (zero reflection), `TreatWarningsAsErrors=true`, trim/AOT analyzers, and ADR logging (continuing from ADR-026).

### Non-Goals
- Porting brand-new `v0.4.0-rc.1` subsystems outside `dsharness_cs`'s CLI/SDK/ACP/Headless surface: `account/*`, `connector/*`, `computer-use/*`, `shared-texture/*`, `host/*`, `boot/remote-config`, `document/tool-document`, `fs/fs-exec-host`, `mcp/mcp-account`, `telemetry/host-environment`, `experimental/*` (IM, voice TTS/STT, exec-host, gitlab forge, timeline, etc.), `client/*` UI, `vendor/im/*`, `apps/desktop-publisher`.
- Porting unported `0.2.2-rc.5` foundations (`workspace`, `credentials`, `storage`, `skill`, `todo`, `lsp`, `schedule`, `jobs`, `team`, `web`, `mcp-manager`, `session-query-sqlite`, `repeat-tool-reminder`, `attachment-local`).
- Re-architecting `Dsh.Core.Session` or `Dsh.Core.Tools` to mirror upstream's `session-data`/`session-store`/`session-data-persisted` or `tool-registry-native`/`tool-registry-ptc` package splits.

### Anti-Goals
- Removing or disabling `Dsh.Workflow`, `tool-working-directory`, Zstd frame persistence, dangling-symlink checks, or M12 structured subagent output.
- Silently changing existing default behavior of `tool-result-pruner` or `Dsh.Sandbox.Local` to match upstream.
- Introducing reflection-based JSON serialization, runtime code generation, or breaking NativeAOT publish compatibility.
- Inventing throwaway shims for unported `0.2.2` foundations (`dsh-workspace`, `dsh-api-session-controller`, `dsh-session-title`, `dsh-session-query`).
- Modifying the source `dsharness_cs`, `dsharness`, or `deepseek-harness-dsh-v0.4.0-rc.1` directories.

## Constraints

- **Toolchain:** `.NET 10.0.116`, C# 14, `TreatWarningsAsErrors=true`, `IsAotCompatible=true`, `EnableTrimAnalyzer=true`, `EnableAotAnalyzer=true` (inherited from `Directory.Build.props`).
- **Offline NuGet cache:** Work strictly with already-cached packages (`Microsoft.Data.Sqlite`, `SQLitePCLRaw.bundle_e_sqlite3`, `YamlDotNet`, `ZstdSharp.Port`, `xunit.v3`).
- **Solution format:** `Dsh.slnx` at repo root; all new projects go under `src/` and tests under `tests/`.
- **Existing repo state:** `dsharness_cs_v040` already has an `init` commit (`965af07`) containing `.gitignore` and `dsharness_cs_040.code-workspace`, plus untracked `idea.txt`. Preserve `idea.txt` and `dsharness_cs_040.code-workspace`.
- **M27–M30 `ISessionPersistence` contract (non-breaking):** `ISessionPersistence` lives in `Dsh.Session.Persistence.Jsonl/PersistenceAbstractions.cs` (namespace `Dsh.Session.Persistence`) and already provides `CreateAsync`, `OpenAsync`, `FlushAsync`, `StatAsync`, `ListAsync`, `AttachLiveWriter`, and `SessionPersistenceSnapshot(SessionId, Header, InheritedEventCount, SizeBytes, Revision, Location)`. It is **not** modified with breaking members. Session deletion is added via a separate optional capability interface `ISessionDeletablePersistence` (`Task<bool> DeleteAsync(string sessionId, CancellationToken ct = default)`) implemented by both `JsonlSessionPersistence` (M27) and `SqliteSessionPersistence` (M30).
- **Default bundle activation rule (our call):** To strictly honor "keep `dsharness_cs` behavior by default", **every new plugin in M26–M30 is registered in `DefaultPluginCatalog` as opt-in** (activatable via a patch overlay) rather than altering default prompt output, transcript contents, or `--dump-config` rows of `sdk`, `acp`, `sdk-minimal`, or `headless`. Prompt/transcript-mutating plugins (`working-directory-context`, `progress-updates`, `latest-reminder`), unused slot hosts (`auxiliary-model`), `action-cards`, `session-search-sqlite`, and `session-persistence-sqlite` are all opt-in. `Dsh.Cli` references the SQLite projects so the catalog can resolve them and therefore bundles native `e_sqlite3`, verified via NativeAOT publish.
- **Verification bar (every milestone):**
  1. `dotnet build Dsh.slnx --no-restore -p:TreatWarningsAsErrors=true` (0 warnings, 0 errors).
  2. Full `dotnet test Dsh.slnx --no-build` (all 367 baseline tests + new milestone tests pass).
  3. For milestones touching `Dsh.Cli`, AOT contexts, SQLite native bindings, or bundled plugins: offline NativeAOT publish of `Dsh.Cli` verifying `--profile sdk`, `--profile acp`, and `--profile headless` `--dump-config` remain clean (and verifying native `libe_sqlite3` loads cleanly under NativeAOT in M29/M30).

## Approaches

### Approach 1 — Milestone-by-milestone additive port on a clean snapshot *(Selected)*
Seed `dsharness_cs_v040` from `dsharness_cs` tracked files (`git -C dsharness_cs archive 410e683`), commit as baseline, and implement M26–M30 sequentially with TDD, ADRs, and NativeAOT verification. Defer the 4 packages blocked on unported `0.2.2` foundations.
- **Pros:** Leaves `dsharness_cs` untouched, avoids 9.5 GB of `TestResults/`, matches `dsharness_cs`'s exact M1–M25 workflow, zero invented shims, cleanly reversible milestone commits.
- **Cons:** Does not carry `dsharness_cs`'s prior git commit history inside `dsharness_cs_v040` (history remains readable in `../dsharness_cs`).

### Approach 2 — Import `dsharness_cs`'s full git history
Fetch/merge `dsharness_cs` git history onto `dsharness_cs_v040`, then implement M26–M30.
- **Pros:** Keeps `git blame` for M1–M25 in the new repo.
- **Cons:** Complicates `dsharness_cs_v040`'s existing `init` commit (`965af07`) and workspace files with an unrelated root history merge for little practical gain.

### Approach 3 — Approach 1 plus thin local shims for the 4 blocked packages
Add minimal local substitutes for `workspace`, `session-title`, `session-query`, and presets so `session-environment`, `tool-session-control`, `tool-session-list`, and `sdk-preset` wire up immediately.
- **Pros:** Slightly wider `v0.4.0` package checklist.
- **Cons:** Invents non-upstream seams that will collide if those `0.2.2` packages are ported later. Rejected because it violates the additive/clean-parity goal.

## Preserved `dsharness_cs` Behavior & Upstream Conflict Log

Every conflict below keeps `dsharness_cs`'s implementation and must be recorded in `docs/architecture-decisions.md` (ADR-026 onward):

| Area | `v0.4.0-rc.1` Change | Decision in `dsharness_cs_v040` |
|---|---|---|
| `packages/workflow/*` | Removed upstream | **Keep** `Dsh.Workflow` and its `dsh-base` wiring intact. |
| `packages/session/tool-working-directory` | Removed, replaced by `working-directory-context` | **Keep** `Dsh.Session.WorkingDirectory` (`tool-working-directory`) and **add** `working-directory-context` alongside it. |
| `packages/core/session` & `tool-executor-*` | Split into `session-data`, `session-store`, `session-data-persisted`, `tool-registry-native`, `tool-registry-ptc` | **Keep** `Dsh.Core.Session` and `Dsh.Core.Tools` contracts intact; do not rename or break existing plugin IDs. |
| `packages/subagent/subagent/src/structured.ts` | Removed upstream | **Keep** M12 structured subagent output (`submit_structured_output`, `OutputSchema`, `RawSchemaToolDefinition`). |
| `packages/compaction/compaction-tool-result-pruner` | Shifted from proactive pruning to overflow/summary-only | **Keep** existing default behavior; expose any new overflow/summary-only trigger as opt-in configuration only. |
| `packages/sandbox/*` | Windows ACL cleanup/refactor + `remote-policy.ts` | **Keep** ADR-025 dangling-symlink guard and Windows `WRITE_RESTRICTED` ACL trampoline intact. |
| `packages/ptc-runtime-node` | Replaced evaluators with `scoped-repl` + `node-api-policy` | **Keep** M8/M9 Node NDJSON worker and sandbox confinement intact; port only additive `ptc-runtime` helpers (`image.ts`, `inspectable-value.ts`). Defer evaluator replacement unless explicitly requested later. |

## Architecture & Milestone Plan

### Milestone 0 — Clean Baseline Seed
- Export tracked files from `dsharness_cs` (`410e683`) into `dsharness_cs_v040` (excluding `dsharness_cs.code-workspace` and preserving `dsharness_cs_v040`'s `dsharness_cs_040.code-workspace`, `idea.txt`, and `.gitignore`).
- Verify `dotnet restore` (offline), `dotnet build Dsh.slnx --no-restore -p:TreatWarningsAsErrors=true`, and baseline 367 tests pass before any v0.4.0 changes.
- Keep `docs/architecture-decisions.md` and `Ideation/` from baseline; start new v0.4.0 ADRs at **ADR-026**.

### Milestone 26 — Context, Reminders & Pure Utilities
New projects under `src/` (zero missing upstream deps):
1. **`Dsh.Context`** (or small focused projects — builder's choice; keep consistent with `Dsh.*` naming):
   - `working-directory-context` (`@deepseek-ai/dsh-working-directory-context`, ~75 LOC): scoped runtime-context entry `working-directory:current` (`required` defaults `true`), validates via existing `workingDirectory` service. Coexists with `tool-working-directory`.
   - `progress-updates` (`@deepseek-ai/dsh-progress-updates`, ~21 LOC): prompt section `behavior:progress-updates`.
   - `latest-reminder` (`@deepseek-ai/dsh-latest-reminder`, ~162 LOC): durable per-turn user metadata reminder with the 8-language vocabulary (`zh`, `en`, `ja`, `es`, `fr`, `de`, `ru`, `pt`).
2. **`Dsh.Util.Text`**:
   - `text-detection` (~33 LOC): Git-rule text/binary detection and strict UTF-8 decoding.
   - `text-secrets` (~603 LOC): published-format credential pattern recognition and redaction (additive library; do not silently alter existing `Dsh.Subagent.External` sanitizer behavior unless strictly additive).
   - `text-search` (~290 LOC): multilingual fuzzy filtering for in-memory lists.
- Register `working-directory-context`, `progress-updates`, and `latest-reminder` in `DefaultPluginCatalog` as opt-in plugins (preserving `tool-working-directory` and leaving existing default bundle prompts/snapshots unchanged).
- Note: `packages/util/bwrap` (~56 LOC) is only checked for missing diagnostic constants against `Dsh.Sandbox.Local`; do not replace existing confinement logic.
- Tests: new xUnit v3 test project `tests/Dsh.ContextAndUtil.Tests`.

### Milestone 27 — Targeted Additive Updates in Already-Ported Packages
Read the exact `dsharness` vs `v0.4.0-rc.1` diffs for each file before editing; apply only additive, non-conflicting capabilities:
- **`Dsh.Session.Persistence.Jsonl`**: implement optional `ISessionDeletablePersistence` (session deletion based on `session-persistence-jsonl/src/deletion.ts`) coexisting with both `.jsonl` and `.jsonl.zst` files (atomic delete, torn/missing tolerance, refusing deletion when a live write handle holds ownership). Does not break `ISessionPersistence`.
- **`Dsh.Interaction.UserQuestions`**: host deadline/timeout support (`question-deadline.ts`).
- **`Dsh.Plan.Mode`**: structured error type (`plan-mode/src/error.ts`) and non-breaking mode guards from `plan-mode/src/index.ts`.
- **`Dsh.Goal`**: `tool-goal/src/projection.ts` additive projection helpers.
- **`Dsh.Sdk.Server` / `Dsh.Sdk.App`**: `process-events.ts` helper and `startupWaitMs` config (default `5000` ms wait before first prompt for MCP servers connecting during initialize).
- **`Dsh.Subagent.Core`**: `model-selection.ts` additive route/model selection helper (preserving M12 structured output).
- **`Dsh.Llm.Core`**: `output-cap.ts` and `request-images.ts` additive helpers (preserving existing `DeepSeekAdapter` contracts).
- **`Dsh.Ptc.Runtime`**: `image.ts` and `inspectable-value.ts` additive types/helpers (preserving M8/M9 worker).
- **`Dsh.Headless`**: inspect `bundle/headless/cordis.patch.yml` (`agent-preset-registry` hook); since `agent-preset-registry` is not ported, record as a no-op/deferred hook rather than inventing a fake registry.
- Tests: extend each package's existing test project (`Dsh.Milestone3.Tests`, `Dsh.PlanAndQuestions.Tests`, `Dsh.Goal.Tests`, `Dsh.Milestone4.Tests`, `Dsh.Subagent.Tests`, `Dsh.Ptc.Tests`, `Dsh.Headless.Tests`, `Dsh.Core.AgentLoop.Tests`).

### Milestone 28 — Auxiliary Model, Action Cards & Compaction Additions
1. **`Dsh.Llm.AuxiliaryModel`** (`@deepseek-ai/dsh-auxiliary-model`, ~354 LOC):
   - `IAuxiliaryModelService` / `AuxiliaryModel` resolving model + reasoning effort per named slot (`session-title`, `timeline-report`, `translation`, `auto-review`) with fallback to primary model, duplicate-task conflict error, and unavailable error.
   - Register plugin + slot plugin entries in `DefaultPluginCatalog` (opt-in; no unused startup rows added to `dsh-base` until consumers exist).
2. **`Dsh.Interaction.ActionCards`** (`@deepseek-ai/dsh-action-cards`, ~639 LOC):
   - Self-contained library + opt-in Cordis plugin: `action-card` fenced block parser, proposal/decision state, projection fold, user action state machine, and status notices.
   - Replace `@deepseek-ai/dsh-typert-protocol` peer with source-generated `LosslessJson` contracts (zero reflection).
   - No live SDK/ACP/Headless RPC endpoint changes in M28 (no producer exists yet); register in `DefaultPluginCatalog` as opt-in. Upstream `typert` wire-envelope parity is deferred.
3. **`Dsh.Compaction.Basic`** additive features:
   - Port `answered-route.ts`, `output-cap.ts`, and `recent-messages.ts` helpers and any additive config options.
   - Keep existing `ToolResultPrunerPlugin` default behavior intact; expose upstream's overflow/summary-only shift only as an opt-in config flag and log the conflict in ADR.
- Tests: new test project `tests/Dsh.M28.Tests` (or split per domain — builder's choice) + existing `Dsh.Milestone3.Tests`.

### Milestone 29 — Standalone SQLite Session Search (`session-search` + `session-search-sqlite`)
1. **`Dsh.Session.Search`** (`@deepseek-ai/dsh-session-search`, ~370 LOC):
   - `ISessionSearchService`, closed `SessionSearchErrorCode` enum/constants, searchable field kinds (`title`, `prompt`, `response`, `thinking`, `tool-call`, `tool-result`), streamed session hits, single-session event hits, highlighted match spans.
2. **`Dsh.Session.Search.Sqlite`** (`@deepseek-ai/dsh-session-search-sqlite`, ~3,244 LOC):
   - Uses cached `Microsoft.Data.Sqlite` + `SQLitePCLRaw.bundle_e_sqlite3` with FTS5 trigram index stored in a disposable cache DB path (defaulting under `DSH_HOME` cache dir).
   - Discovers sessions via `ISessionPersistence.ListAsync()`, detects additions/edits/deletions via `SessionPersistenceSnapshot(SessionId, Revision, SizeBytes)`, and reads events via `OpenAsync(..., SessionAccess.Read)` (automatically indexing both `.jsonl` and `.jsonl.zst` sessions without touching persistence format, and working identically over SQLite in M30).
   - Populates the `title` field only when title metadata is present on a session's header/events (gracefully empty without `dsh-session-title`).
   - Registered in `DefaultPluginCatalog` as opt-in; configurable `warmup` defaults to `false`.
   - Verify NativeAOT compatibility with `SQLitePCLRaw` native `e_sqlite3` binding during `Dsh.Cli` publish test!
- Tests: `tests/Dsh.SessionSearch.Tests` (including FTS5 trigram substring matching, `.jsonl` + `.jsonl.zst` indexing, excerpt highlighting, invalid-query/closed/aborted errors, disposal).

### Milestone 30 — Additive SQLite Session Persistence Backend (`session-persistence-sqlite`)
1. **`Dsh.Session.Persistence.Sqlite`** (`@deepseek-ai/dsh-session-persistence-sqlite`, ~3,818 LOC):
   - Implements the existing `Dsh.Session.Persistence.ISessionPersistence` and optional `ISessionDeletablePersistence` contracts so callers can opt into SQLite session storage via profile/patch overlay while **JSONL + Zstd remains the default** backend for `dsh-base`, `sdk`, `sdk-minimal`, `acp`, and `headless`.
   - **Schema decision (our call):** Uses a **.NET-native SQLite schema** storing `SessionHeader` and `SessionEvent` payloads via `LosslessJson`, with WAL mode, single-writer lease table, revision tracking, cold-read path, and session deletion. Does **not** attempt on-disk schema parity with Node `v0.4.0-rc.1`'s SQLite DB (which depends on `session-format-v3-to-v4` and `session-store`/`session-data` refactors incompatible with `dsharness_cs`'s custom events). Cross-runtime Node SQLite DB interoperability is explicitly deferred.
   - **Legacy JSONL/Zstd coexistence (our call):** When enabled on a `DSH_HOME` containing pre-existing `.jsonl` / `.jsonl.zst` files, SQLite leaves those files untouched — no automatic migration, overwrite, or fallback write.
   - Uses cached `Microsoft.Data.Sqlite` + `SQLitePCLRaw.bundle_e_sqlite3`.
   - Register in `DefaultPluginCatalog` (`@deepseek-ai/dsh-session-persistence-sqlite`) without altering existing default bundle rows.
- Tests: `tests/Dsh.SessionPersistenceSqlite.Tests` (append/read/resume/delete/concurrency/cold-read/lossless round-trip + parity check against `JsonlSessionPersistence` + full NativeAOT publish verification).

## Deferred Items (Explicitly Out of Scope for M26–M30)

Blocked on unported `0.2.2-rc.5` foundations (logged in ADRs so they are never silently dropped):
- `packages/session/session-environment` (requires `dsh-workspace`)
- `packages/session/tool-session-control` (requires `dsh-api-session-controller` + `dsh-workspace`)
- `packages/session-query/tool-session-list` (requires `dsh-session-query` + `dsh-workspace` + `dsh-session-title`)
- `packages/bundle/sdk-preset` (presets reference unported `agent-instructions`, `command-compact`, `persona`, `plugin-manager`, `skill-filesystem`, `terminal`, `time-context`, `todo`, `jobs`, `schedule`, `web`, `document`)
- `packages/util/file-operations` (wraps `dsh-fs-patch`; existing `Dsh.Fs` covers local confined operations)
- `packages/bundle/sdk-app` additions tied to unported rows: `creation-recommendations`, `plugin-recommendations`, `tool-document`, `cordis-host-runner`, `tool-cordis`, `mcp-manager`, `dsh-agent-preset` skills dir.
- All Group 2 subsystems (`account`, `connector`, `computer-use`, `shared-texture`, `host`, `boot/remote-config`, `document/tool-document`, `fs/fs-exec-host`, `mcp/mcp-account`, `telemetry/host-environment`, `experimental/*`, `client/*`, `vendor/im/*`, `apps/desktop-publisher`).
- Cross-runtime on-disk interoperability between `Dsh.Session.Persistence.Sqlite` and Node `v0.4.0-rc.1` SQLite session databases (and automatic migration of `.jsonl` / `.jsonl.zst` logs into SQLite).
- Upstream `typert` wire-envelope / RPC endpoints for `Dsh.Interaction.ActionCards` (deferred until a producer exists).

## What's Left to the Builder

- Exact C# namespace, class, record, and file layout within each new project (following `dsharness_cs` naming and `LosslessJson` conventions).
- Whether `M26` uses two projects (`Dsh.Context`, `Dsh.Util.Text`) or finer-grained projects (`Dsh.Context.WorkingDirectory`, etc.) — prefer fewer clean projects matching `dsharness_cs`'s granularity.
- Exact `Microsoft.Data.Sqlite` / `SQLitePCLRaw` version strings pinned from the local `~/.nuget/packages` cache.
- Exact internal decomposition of `session-search-sqlite` and `session-persistence-sqlite` (porting the upstream semantics cleanly to idiomatic C# 14 while matching `ISessionPersistence` and `LosslessJson`).
- Whether `Dsh.ActionCards` is mounted disabled-by-default or omitted from `sdk-app` until a recommendation producer exists (either way it must not alter existing SDK outputs).
- Exact ADR numbering starting at ADR-026 in `docs/architecture-decisions.md`.
- Detailed test case design for each milestone (TDD: failing test first, verify green, keep all 367 baseline tests passing).
