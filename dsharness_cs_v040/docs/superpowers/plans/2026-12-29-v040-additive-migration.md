# DeepSeek Harness v0.4.0-rc.1 Additive .NET Migration Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Seed `dsharness_cs_v040` from `dsharness_cs` (`410e683`) and additively port the in-scope `deepseek-harness-dsh-v0.4.0-rc.1` features across Milestones 26–30 while preserving every custom extension, default behavior, and NativeAOT guarantee.

**Architecture:** Start from a clean tracked-file snapshot of `dsharness_cs` (`410e683`, excluding `TestResults/`/`bin/`/`obj/`). Keep `Dsh.Core.Session`, `Dsh.Core.Tools`, `Dsh.Session.Persistence.ISessionPersistence`, `Dsh.Workflow`, `Dsh.Session.WorkingDirectory`, M12 structured subagent output, Zstd frame persistence, and `Dsh.Sandbox.Local` guards unchanged. Add new capabilities as focused `net10.0` NativeAOT-clean projects (`Dsh.Util.Text`, `Dsh.Context`, `Dsh.Llm.AuxiliaryModel`, `Dsh.Interaction.ActionCards`, `Dsh.Session.Search`, `Dsh.Session.Search.Sqlite`, `Dsh.Session.Persistence.Sqlite`), register every new plugin in `DefaultPluginCatalog` as **opt-in**, and verify with `TreatWarningsAsErrors=true`, xUnit `2.9.3` tests, and offline NativeAOT publish of `Dsh.Cli`.

**Tech Stack:** .NET `10.0.116`, C# 14, `Cordis.Net`, `System.Text.Json` source generation (`LosslessJson`), `Microsoft.Data.Sqlite` `10.0.14` + `SQLitePCLRaw.bundle_e_sqlite3` `2.1.13`, `ZstdSharp.Port` `0.8.5`, `YamlDotNet` `16.3.0`, `xunit` `2.9.3` + `xunit.runner.visualstudio` `3.0.2` + `Microsoft.NET.Test.Sdk` `17.13.0`.

**Spec:** [docs/superpowers/specs/2026-12-29-v040-additive-migration-design.md](../specs/2026-12-29-v040-additive-migration-design.md)

## Global Constraints

- Target framework `net10.0`, C# 14, `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`, `IsAotCompatible=true`, `EnableTrimAnalyzer=true`, `EnableAotAnalyzer=true` (inherited from `Directory.Build.props`).
- Test projects set `<IsPackable>false</IsPackable>` and `<JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>`, using `Microsoft.NET.Test.Sdk` `17.13.0`, `xunit` `2.9.3`, `xunit.runner.visualstudio` `3.0.2`.
- Offline NuGet only: pin `Microsoft.Data.Sqlite` `10.0.14` (pulls cached `SQLitePCLRaw.bundle_e_sqlite3` `2.1.13`). Never run network restores.
- Never modify `/media/abhijit/22e2764f-e5ef-4ef1-85c1-6af2142bfe90/VideosNew/ds_harness/dsharness`, `.../dsharness_cs`, or `.../deepseek-harness-dsh-v0.4.0-rc.1`.
- Preserve `dsharness_cs_v040`'s `idea.txt`, `dsharness_cs_040.code-workspace`, and `.gitignore`.
- `ISessionPersistence` in `Dsh.Session.Persistence.Jsonl/PersistenceAbstractions.cs` stays **unmodified**; deletion uses optional `ISessionDeletablePersistence`.
- All new M26–M30 plugins are registered in `DefaultPluginCatalog` as **opt-in**; existing `sdk`, `acp`, `sdk-minimal`, and `headless` default bundle rows and prompt outputs stay unchanged.
- All new JSON wire/storage DTOs register a `[JsonSerializable]` context with `LosslessJson.RegisterResolver(Default)` via `[ModuleInitializer]` (matching `WorkingDirectoryJsonContext`).
- Upstream source of truth for exact semantics during implementation: `/media/abhijit/22e2764f-e5ef-4ef1-85c1-6af2142bfe90/VideosNew/ds_harness/deepseek-harness-dsh-v0.4.0-rc.1` (diffed against `.../dsharness`).
- Every milestone records its decisions/conflicts in `docs/architecture-decisions.md` starting at **ADR-026**.

## Review Focus

1. **Deleting a session while a live write handle holds ownership (M27a & M30):** Both `JsonlSessionPersistence.DeleteAsync` and `SqliteSessionPersistence.DeleteAsync` must throw `SessionAlreadyOwnedException` (not delete underneath an active writer) and return `false` cleanly when the session does not exist.
2. **Invalid UTF-8, NUL bytes, and oversized inputs in `Dsh.Util.Text` & `Dsh.Session.Search.Sqlite` (M26a & M29):** `TextDetection` must classify NUL-containing buffers as binary and reject invalid UTF-8 strictly; `SessionSearchService` must reject empty or NUL-containing queries with `SESSION_SEARCH_INVALID_QUERY` and non-positive or `> maxLimit` limits with `SESSION_SEARCH_INVALID_LIMIT`.
3. **FTS5 special characters & short/Unicode queries in `session-search-sqlite` (M29):** Substring queries containing quotes (`"`), SQL/FTS operators (`AND`, `NEAR`, `*`), or fewer than 3 characters (below trigram token length) must never throw SQL syntax errors or return corrupted highlights; they must escape cleanly and match via fallback scan when shorter than 3 chars.
4. **NativeAOT SQLite binding & zero-reflection JSON (M29, M30, Task 11):** Publishing `Dsh.Cli` with `-p:PublishAot=true` offline must bundle/load `e_sqlite3` cleanly and execute a real FTS5 + SQLite session round-trip without `JsonSerializer` reflection errors or trim/AOT warnings.
5. **Dual-format coexistence & zero silent mutation (M27a, M29, M30):** Deleting a `.jsonl.zst` session removes only that session's files (leaving sibling `.jsonl`/`.jsonl.zst` untouched); indexing in M29 handles both `.jsonl` and `.jsonl.zst`; enabling M30 SQLite on a directory containing `.jsonl`/`.jsonl.zst` files leaves those files untouched and readable.

---

### Task 0: Clean Baseline Seed (Milestone 0)

**Files:**
- Export tracked files from `dsharness_cs` (`410e683`) into `/home/abhijit/Videos/ds_harness/dsharness_cs_v040` (excluding `dsharness_cs.code-workspace`, preserving `idea.txt`, `dsharness_cs_040.code-workspace`, `.gitignore`).

**Interfaces:**
- Produces: Complete 61-project baseline (`Dsh.slnx`, `Directory.Build.props`, `src/`, `tests/`, `docs/`, `Ideation/`, `ptc.patch.yml`, `acp-subagent.patch.yml`) passing 367 tests.

- [ ] **Step 1: Export tracked files from `dsharness_cs` `410e683` without touching `dsharness_cs`**

Run:
```bash
git -C /media/abhijit/22e2764f-e5ef-4ef1-85c1-6af2142bfe90/VideosNew/ds_harness/dsharness_cs archive --format=tar 410e683 | tar -x -C /home/abhijit/Videos/ds_harness/dsharness_cs_v040 --exclude=dsharness_cs.code-workspace --exclude=.gitignore
```
Expected: Exit 0; `src/` (41 dirs), `tests/` (20 dirs), `Dsh.slnx`, `Directory.Build.props`, `docs/`, `Ideation/` present; `idea.txt`, `dsharness_cs_040.code-workspace`, `.gitignore` preserved; no `TestResults/` copied.

- [ ] **Step 2: Offline restore, zero-warning build, and full baseline test run**

Run:
```bash
dotnet restore Dsh.slnx --source ~/.nuget/packages --no-http-cache && dotnet build Dsh.slnx --no-restore -p:TreatWarningsAsErrors=true && dotnet test Dsh.slnx --no-build
```
Expected: `0 Warning(s), 0 Error(s)` across 61 projects; **367 tests passing**. (If `restore` needs any local NuGet source path flag, check `dotnet nuget locals all --list` and restore offline strictly from local cache.)

- [ ] **Step 3: Commit baseline seed**

```bash
git add -A
git commit -m "chore: seed baseline from dsharness_cs (410e683, M1-M25)"
```
*(Keep `idea.txt` tracked or leave as user prefers — include only if appropriate; never drop it.)*

---

### Task 1: Pure Text Utilities (`Dsh.Util.Text` — M26a)

**Files:**
- Create: `src/Dsh.Util.Text/Dsh.Util.Text.csproj`
- Create: `src/Dsh.Util.Text/TextDetection.cs` (ported from `packages/util/text-detection/src/index.ts`)
- Create: `src/Dsh.Util.Text/TextSecrets.cs` (ported from `packages/util/text-secrets/src/*.ts`)
- Create: `src/Dsh.Util.Text/TextSearch.cs` (ported from `packages/util/text-search/src/index.ts`)
- Modify: `Dsh.slnx` (add `src/Dsh.Util.Text/Dsh.Util.Text.csproj` and `tests/Dsh.ContextAndUtil.Tests/Dsh.ContextAndUtil.Tests.csproj`)
- Test: `tests/Dsh.ContextAndUtil.Tests/Dsh.ContextAndUtil.Tests.csproj`
- Test: `tests/Dsh.ContextAndUtil.Tests/TextUtilitiesTests.cs`

**Interfaces:**
- Produces:
  - `Dsh.Util.Text.TextDetection`:
    - `static bool IsBinary(ReadOnlySpan<byte> bytes, int sampleLength = 8000)`
    - `static string? TryDecodeUtf8Strict(ReadOnlySpan<byte> bytes)` (returns `null` on invalid UTF-8 or NUL byte per Git rule)
  - `Dsh.Util.Text.TextSecrets`:
    - `sealed record SecretMatch(string Kind, int Start, int End, string Value)`
    - `static IReadOnlyList<SecretMatch> FindSecrets(string input)`
    - `static string RedactSecrets(string input, string replacement = "[REDACTED]")`
    - Port all published-format regex/prefix detectors from `packages/util/text-secrets/src/` (read all 4 files first).
  - `Dsh.Util.Text.TextSearch`:
    - `static IReadOnlyList<T> FilterFuzzy<T>(IEnumerable<T> items, string query, Func<T, string> selector)` (ported scoring/matching rules from `packages/util/text-search/src/index.ts`, supporting Latin + CJK).

- [ ] **Step 1: Read upstream `packages/util/text-{detection,secrets,search}/src/*.ts` completely** so every pattern, sample length, and scoring tie-break matches v0.4.0-rc.1 verbatim.
- [ ] **Step 2: Scaffold `Dsh.Util.Text` and `Dsh.ContextAndUtil.Tests`, add both to `Dsh.slnx`, and write failing tests in `TextUtilitiesTests.cs`** covering:
  - `IsBinary` returns `true` for NUL byte inside sample window, `false` for clean ASCII/UTF-8.
  - `TryDecodeUtf8Strict` returns `null` for lone continuation byte `0x80` and for NUL-containing input, exact string for valid multilingual UTF-8.
  - `FindSecrets` / `RedactSecrets` detect and redact representative upstream formats (API keys/tokens from `text-secrets`) without mutating ordinary text.
  - `FilterFuzzy` preserves exact-match > prefix > subsequence ranking and handles CJK substrings + empty query returning input order.
- [ ] **Step 3: Run tests to verify failure**
  Run: `dotnet test tests/Dsh.ContextAndUtil.Tests/Dsh.ContextAndUtil.Tests.csproj`
  Expected: FAIL (types not yet implemented).
- [ ] **Step 4: Implement `TextDetection.cs`, `TextSecrets.cs`, and `TextSearch.cs`** (zero reflection, `[GeneratedRegex]` for NativeAOT speed & trim safety).
- [ ] **Step 5: Build & run tests**
  Run: `dotnet build Dsh.slnx --no-restore -p:TreatWarningsAsErrors=true && dotnet test tests/Dsh.ContextAndUtil.Tests/Dsh.ContextAndUtil.Tests.csproj --no-build`
  Expected: 0 warnings, 0 errors, all tests PASS.
- [ ] **Step 6: Commit**
  `git commit -m "feat(m26): add Dsh.Util.Text (text-detection, text-secrets, text-search)"`

---

### Task 2: Context & Reminder Plugins (`Dsh.Context` — M26b)

**Files:**
- Create: `src/Dsh.Context/Dsh.Context.csproj` (refs: `Cordis.Net`, `Dsh.Core.Agent`, `Dsh.Core.Scope`, `Dsh.Core.SystemPrompt`, `Dsh.Session.WorkingDirectory`, `Dsh.Llm.Core`)
- Create: `src/Dsh.Context/WorkingDirectoryContextPlugin.cs` (`@deepseek-ai/dsh-working-directory-context`, `working-directory:current`, `required = true`)
- Create: `src/Dsh.Context/ProgressUpdatesPlugin.cs` (`@deepseek-ai/dsh-progress-updates`, `behavior:progress-updates`)
- Create: `src/Dsh.Context/LatestReminderPlugin.cs` (`@deepseek-ai/dsh-latest-reminder`, 8 languages `zh|en|ja|es|fr|de|ru|pt`)
- Modify: `src/Dsh.Cli/Dsh.Cli.csproj` (add `ProjectReference` to `Dsh.Context`)
- Modify: `src/Dsh.Cli/DefaultPluginCatalog.cs` (register all 3 plugins as **opt-in**; do **not** modify `ShippedBundles.cs`)
- Modify: `Dsh.slnx` (add `src/Dsh.Context/Dsh.Context.csproj`)
- Test: `tests/Dsh.ContextAndUtil.Tests/ContextPluginsTests.cs`

**Interfaces:**
- Consumes: `WorkingDirectoryKeys.WorkingDirectory`, `SystemPromptKeys.SystemPrompt`, `ScopeRuntime.ScopeOf` (read exact baseline method names in `Dsh.Core.SystemPrompt` and `Dsh.Session.WorkingDirectory` before coding).
- Produces:
  - `WorkingDirectoryContextPlugin` (`@deepseek-ai/dsh-working-directory-context`)
  - `ProgressUpdatesPlugin` (`@deepseek-ai/dsh-progress-updates`)
  - `LatestReminderPlugin` (`@deepseek-ai/dsh-latest-reminder`)
  - `LatestReminderFormatter.Format(ReminderInput input) -> string` (8-language weekday & language name table verbatim from `packages/context/latest-reminder/src/reminder.ts`).

- [ ] **Step 1: Read upstream `packages/context/latest-reminder/src/{index,reminder}.ts` and baseline `Dsh.Core.SystemPrompt` + `Dsh.Session.WorkingDirectory` APIs** to align event names, section order constants, and `ensure`/disposal behavior.
- [ ] **Step 2: Scaffold `Dsh.Context`, wire into `Dsh.slnx`, and write failing tests in `ContextPluginsTests.cs`** covering:
  - `WorkingDirectoryContextPlugin` registers `working-directory:current` with `required = true` and `interpolate: false`, renders `Current working directory: "<json-escaped>".`, and fails in-flight assembly cleanly on disposal.
  - `ProgressUpdatesPlugin` registers `behavior:progress-updates` with the exact upstream sentence.
  - `LatestReminderFormatter` renders all 8 languages (`zh`, `en`, `ja`, `es`, `fr`, `de`, `ru`, `pt`) with exact weekday and language names and falls back cleanly when optional metadata is absent.
  - `DefaultPluginCatalog.Create()` resolves all 3 plugin IDs without altering shipped bundle rows.
- [ ] **Step 3: Run tests to verify failure.**
- [ ] **Step 4: Implement all 3 plugins, update `DefaultPluginCatalog.cs`, add `Dsh.Context` ref to `Dsh.Cli.csproj`.** (Also check `packages/util/bwrap/src/index.ts` for any missing diagnostic constants vs `Dsh.Sandbox.Local`; record findings in ADR.)
- [ ] **Step 5: Run full solution build and `Dsh.ContextAndUtil.Tests` + `Dsh.Cli.Tests`.**
  Expected: 0 warnings, 0 errors, all tests PASS.
- [ ] **Step 6: Commit**
  `git commit -m "feat(m26): add Dsh.Context opt-in plugins and register in DefaultPluginCatalog"`

---

### Task 3: Optional Session Deletion for JSONL/Zstd (`Dsh.Session.Persistence.Jsonl` — M27a)

**Files:**
- Modify: `src/Dsh.Session.Persistence.Jsonl/PersistenceAbstractions.cs` (add `ISessionDeletablePersistence` **without** touching `ISessionPersistence`)
- Create: `src/Dsh.Session.Persistence.Jsonl/JsonlSessionDeletion.cs` (ported from `packages/session/session-persistence-jsonl/src/deletion.ts`)
- Modify: `src/Dsh.Session.Persistence.Jsonl/JsonlSessionPersistence.cs` (implement `ISessionDeletablePersistence`)
- Test: `tests/Dsh.Milestone3.Tests/JsonlSessionDeletionTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  public interface ISessionDeletablePersistence
  {
      Task<bool> DeleteAsync(string sessionId, CancellationToken ct = default);
  }
  ```
  (in namespace `Dsh.Session.Persistence`, alongside `ISessionPersistence`).

- [ ] **Step 1: Read upstream `packages/session/session-persistence-jsonl/src/deletion.ts` and `JsonlSessionPersistence.cs`.**
- [ ] **Step 2: Write failing tests in `JsonlSessionDeletionTests.cs`** covering:
  - Deleting an existing `.jsonl` session returns `true` and removes it from `ListAsync()` / `StatAsync()`.
  - Deleting an existing `.jsonl.zst` session returns `true`, removes only that session's files, and leaves sibling `.jsonl`/`.jsonl.zst` sessions intact.
  - Deleting a non-existent session returns `false` (no exception).
  - Deleting a session with an active live write handle throws `SessionAlreadyOwnedException` and leaves data intact.
  - Deleting an invalid/traversal session id throws `ArgumentException` / `SessionPersistenceException` without touching paths outside root.
- [ ] **Step 3: Run tests to verify failure.**
- [ ] **Step 4: Add `ISessionDeletablePersistence` and implement atomic, ownership-checked deletion in `JsonlSessionDeletion.cs` + `JsonlSessionPersistence.cs`.**
- [ ] **Step 5: Run `dotnet build Dsh.slnx --no-restore -p:TreatWarningsAsErrors=true && dotnet test tests/Dsh.Milestone3.Tests/Dsh.Milestone3.Tests.csproj --no-build`.**
- [ ] **Step 6: Commit**
  `git commit -m "feat(m27): add ISessionDeletablePersistence for JSONL and Zstd sessions"`

---

### Task 4: User Questions Deadline, Plan Mode Error & Goal Projection (M27b)

**Files:**
- Modify: `src/Dsh.Interaction.UserQuestions/*` (add `QuestionDeadline.cs` ported from `packages/interaction/user-questions/src/question-deadline.ts`, wire optional deadline into dispatch without altering existing callers)
- Modify: `src/Dsh.Plan.Mode/*` (add `PlanModeException.cs` ported from `packages/plan/plan-mode/src/error.ts` and additive guards from `plan-mode/src/index.ts` diff)
- Modify: `src/Dsh.Goal/*` (add `GoalProjectionHelpers.cs` ported from `packages/goal/tool-goal/src/projection.ts` additive helpers)
- Test: `tests/Dsh.PlanAndQuestions.Tests/QuestionDeadlineAndPlanErrorTests.cs`
- Test: `tests/Dsh.Goal.Tests/GoalProjectionHelpersTests.cs`

- [ ] **Step 1: Diff `dsharness` vs `v0.4.0-rc.1` for `user-questions/src/{index,question-deadline}.ts`, `plan-mode/src/{index,error}.ts`, and `tool-goal/src/projection.ts`.**
- [ ] **Step 2: Write failing tests** covering:
  - `QuestionDeadline` cancels/times out a blocking question after its deadline while preserving caller cancellation precedence and zero-overhead no-deadline behavior.
  - `PlanModeException` carries closed error codes matching upstream `plan-mode/src/error.ts`.
  - Goal projection helpers compute expected read-only summaries from baseline `Goal` events without changing `GoalService` fold behavior.
- [ ] **Step 3: Run tests to verify failure.**
- [ ] **Step 4: Implement minimal additive changes in `Dsh.Interaction.UserQuestions`, `Dsh.Plan.Mode`, and `Dsh.Goal`.**
- [ ] **Step 5: Run `dotnet test tests/Dsh.PlanAndQuestions.Tests/ tests/Dsh.Goal.Tests/`.**
- [ ] **Step 6: Commit**
  `git commit -m "feat(m27): add user-question deadline, plan-mode error type, and goal projection helpers"`

---

### Task 5: SDK `startupWaitMs` + `process-events`, Subagent Model Selection, LLM & PTC Helpers (M27c)

**Files:**
- Modify: `src/Dsh.Sdk.Server/*` (add `ProcessEvents.cs` ported from `packages/sdk/server/src/process-events.ts`, optional `StartupWaitMs` default `5000` handling)
- Modify: `src/Dsh.Sdk.App/*` (wire optional `StartupWaitMs` config, defaulting to `5000` ms wait before first prompt for MCP servers connecting during initialize — only waits when an async MCP startup task is registered, so zero slowdown for existing tests/SDK runs!)
- Modify: `src/Dsh.Subagent.Core/*` (add `SubagentModelSelection.cs` ported from `packages/subagent/subagent/src/model-selection.ts`; **preserve M12 structured output intact**)
- Modify: `src/Dsh.Llm.Core/*` (add `OutputCap.cs` and `RequestImages.cs` ported from `packages/llm/llm/src/{output-cap,request-images}.ts`)
- Modify: `src/Dsh.Ptc.Runtime/*` (add `PtcImage.cs` and `InspectableValue.cs` ported from `packages/ptc-runtime/ptc-runtime/src/{image,inspectable-value}.ts`; **preserve M8/M9 Node worker intact**)
- Test: extend `tests/Dsh.Milestone4.Tests/`, `tests/Dsh.Subagent.Tests/`, `tests/Dsh.Core.AgentLoop.Tests/`, `tests/Dsh.Ptc.Tests/`.

- [ ] **Step 1: Diff `dsharness` vs `v0.4.0-rc.1` for each target file above** (and read `bundle/headless/cordis.patch.yml` to confirm `agent-preset-registry` note for ADR).
- [ ] **Step 2: Write failing tests** covering:
  - `ProcessEvents` ordering/forwarding and `StartupWaitMs` waiting up to configured cap for pending startup hook, returning immediately when none registered, timing out gracefully without deadlocking first prompt.
  - `SubagentModelSelection` route/model selection precedence while keeping `OutputSchema` / `submit_structured_output` untouched.
  - `OutputCap` clamp/resolve rules and `RequestImages` validation/policy helpers.
  - `PtcImage` and `InspectableValue` lossless formatting/bounds.
- [ ] **Step 3: Run tests to verify failure.**
- [ ] **Step 4: Implement additive helpers with `[JsonSerializable]` contexts registered via `LosslessJson` where any DTO is serialized.**
- [ ] **Step 5: Run full solution build and affected test suites (`Milestone4`, `Subagent`, `Core.AgentLoop`, `Ptc`, `Headless`, `SdkMinimal`).**
- [ ] **Step 6: Commit**
  `git commit -m "feat(m27): add additive SDK, subagent, LLM, and PTC helpers from v0.4.0"`

---

### Task 6: Auxiliary Model Service (`Dsh.Llm.AuxiliaryModel` — M28a)

**Files:**
- Create: `src/Dsh.Llm.AuxiliaryModel/Dsh.Llm.AuxiliaryModel.csproj` (refs: `Cordis.Net`, `Dsh.Llm.Core`)
- Create: `src/Dsh.Llm.AuxiliaryModel/AuxiliaryModelTypes.cs`
- Create: `src/Dsh.Llm.AuxiliaryModel/AuxiliaryModelService.cs`
- Create: `src/Dsh.Llm.AuxiliaryModel/AuxiliaryModelPlugin.cs` (`@deepseek-ai/dsh-auxiliary-model` + `@deepseek-ai/dsh-auxiliary-model/slot`)
- Create: `src/Dsh.Llm.AuxiliaryModel/AuxiliaryModelJsonContext.cs`
- Modify: `src/Dsh.Cli/Dsh.Cli.csproj`, `src/Dsh.Cli/DefaultPluginCatalog.cs` (opt-in registration), `Dsh.slnx`
- Test: `tests/Dsh.M28.Tests/Dsh.M28.Tests.csproj`
- Test: `tests/Dsh.M28.Tests/AuxiliaryModelTests.cs`

**Interfaces:**
- Produces:
  - `AuxiliaryModelErrorCode`: `AUXILIARY_MODEL_UNAVAILABLE`, `AUXILIARY_TASK_CONFLICT`
  - `AuxiliaryModelException : HarnessException`
  - `AuxiliaryModelKeys.AuxiliaryModel` (`ServiceKey<AuxiliaryModelService>`)
  - `AuxiliaryModelService`: slot declaration (`RegisterSlot`), live resolution to `(Provider, Model, ReasoningEffort)` falling back from task override → shared auxiliary default → primary model, throwing `AUXILIARY_TASK_CONFLICT` on duplicate task id and `AUXILIARY_MODEL_UNAVAILABLE` when no primary model resolves.

- [ ] **Step 1: Read all 4 files under `packages/llm/auxiliary-model/src/`.**
- [ ] **Step 2: Scaffold `Dsh.Llm.AuxiliaryModel` and `Dsh.M28.Tests`, update `Dsh.slnx`, and write failing tests** for fallback chain, duplicate slot conflict, missing primary model error, and opt-in catalog registration.
- [ ] **Step 3: Run tests to verify failure.**
- [ ] **Step 4: Implement service, slot plugin, JSON context, and `DefaultPluginCatalog` registration.**
- [ ] **Step 5: Build solution and run `Dsh.M28.Tests`.**
- [ ] **Step 6: Commit**
  `git commit -m "feat(m28): add Dsh.Llm.AuxiliaryModel opt-in plugin"`

---

### Task 7: Action Cards Library & Opt-In Plugin (`Dsh.Interaction.ActionCards` — M28b)

**Files:**
- Create: `src/Dsh.Interaction.ActionCards/Dsh.Interaction.ActionCards.csproj` (refs: `Cordis.Net`, `Dsh.Core.Session`, `Dsh.Llm.Core`, `Dsh.Session.Projection`)
- Create: `src/Dsh.Interaction.ActionCards/ActionCardTypes.cs`
- Create: `src/Dsh.Interaction.ActionCards/ActionCardFenceParser.cs` (ported from `packages/interaction/action-cards/src/fence.ts`)
- Create: `src/Dsh.Interaction.ActionCards/ActionCardProjection.cs` (ported from `projection.ts`)
- Create: `src/Dsh.Interaction.ActionCards/ActionCardJsonContext.cs` (`LosslessJson` resolver, replacing `@deepseek-ai/dsh-typert-protocol`)
- Create: `src/Dsh.Interaction.ActionCards/ActionCardsPlugin.cs` (`@deepseek-ai/dsh-action-cards`)
- Modify: `src/Dsh.Cli/Dsh.Cli.csproj`, `src/Dsh.Cli/DefaultPluginCatalog.cs` (opt-in registration; **no RPC surface changes**), `Dsh.slnx`
- Test: `tests/Dsh.M28.Tests/ActionCardsTests.cs`

- [ ] **Step 1: Read all 4 files under `packages/interaction/action-cards/src/`.**
- [ ] **Step 2: Write failing tests** covering `action-card` fenced block parsing (valid, malformed JSON, nested/missing closing fence, multiple cards), proposal admission, decision phase transitions incl. `dismissed`, projection fold, and zero-reflection `LosslessJson` round-trip.
- [ ] **Step 3: Run tests to verify failure.**
- [ ] **Step 4: Implement library, plugin, `LosslessJson` context, and opt-in catalog registration.**
- [ ] **Step 5: Build solution and run `Dsh.M28.Tests`.**
- [ ] **Step 6: Commit**
  `git commit -m "feat(m28): add Dsh.Interaction.ActionCards opt-in library and plugin"`

---

### Task 8: Compaction-Basic Additive Helpers (`Dsh.Compaction.Basic` — M28c)

**Files:**
- Modify: `src/Dsh.Compaction.Basic/*` (add `AnsweredRoute.cs`, `CompactionOutputCap.cs`, `RecentMessages.cs` ported from `packages/compaction/compaction-basic/src/{answered-route,output-cap,recent-messages}.ts`, plus opt-in `OverflowOnlyPruning` flag on `ToolResultPruner` config defaulting to `false` to preserve baseline behavior!)
- Test: `tests/Dsh.Milestone3.Tests/CompactionV040AdditionsTests.cs`

- [ ] **Step 1: Read upstream `answered-route.ts`, `output-cap.ts`, `recent-messages.ts` and diff `compaction-basic/src/{config,region,summarizer,index}.ts`.**
- [ ] **Step 2: Write failing tests** covering `AnsweredRoute`, `CompactionOutputCap`, `RecentMessages` windowing, and verifying `ToolResultPruner` keeps existing default behavior when `OverflowOnlyPruning = false` and defers pruning to overflow/summary mode when `true`.
- [ ] **Step 3: Run tests to verify failure.**
- [ ] **Step 4: Implement additive helpers and opt-in config flag.**
- [ ] **Step 5: Build solution and run `Dsh.Milestone3.Tests`.**
- [ ] **Step 6: Commit**
  `git commit -m "feat(m28): add v0.4.0 compaction-basic helpers and opt-in overflow-only pruner flag"`

---

### Task 9: Standalone SQLite FTS5 Session Search (`Dsh.Session.Search` + `Dsh.Session.Search.Sqlite` — M29)

**Files:**
- Create: `src/Dsh.Session.Search/Dsh.Session.Search.csproj` (refs: `Cordis.Net`, `Dsh.Core.Session`)
- Create: `src/Dsh.Session.Search/SessionSearchTypes.cs` (closed `SessionSearchErrorCode`, `SessionSearchField`, `SessionSearchHit`, `SessionEventHit`, `MatchSpan`, `SessionSearchCapabilities`, `ISessionSearchService`, `SessionSearchKeys`)
- Create: `src/Dsh.Session.Search/SessionSearchJsonContext.cs`
- Create: `src/Dsh.Session.Search.Sqlite/Dsh.Session.Search.Sqlite.csproj` (`PackageReference` `Microsoft.Data.Sqlite` `10.0.14`; refs: `Cordis.Net`, `Dsh.Core.Session`, `Dsh.Session.Persistence.Jsonl`, `Dsh.Session.Search`)
- Create: `src/Dsh.Session.Search.Sqlite/SqliteSearchSchema.cs` (FTS5 trigram virtual table + metadata table keyed by `(SessionId, Revision, SizeBytes)`)
- Create: `src/Dsh.Session.Search.Sqlite/SessionContentExtractor.cs` (extracts `title` if present in header/events, `prompt`, `response`, `thinking`, `tool-call`, `tool-result` cleanly without requiring `dsh-session-title`)
- Create: `src/Dsh.Session.Search.Sqlite/SearchQueryPlanner.cs` (escaping, FTS5 trigram query builder for `>= 3` chars + safe literal fallback for `< 3` chars, excerpt windowing & highlight spans)
- Create: `src/Dsh.Session.Search.Sqlite/SqliteSessionSearchService.cs` (discovers/syncs via `ISessionPersistence.ListAsync()` + `OpenAsync(..., Read)`, detects additions/edits/deletions, `warmup = false` default, cancellation/closed guards)
- Create: `src/Dsh.Session.Search.Sqlite/SqliteSessionSearchPlugin.cs` (`@deepseek-ai/dsh-session-search-sqlite`)
- Modify: `src/Dsh.Cli/Dsh.Cli.csproj`, `src/Dsh.Cli/DefaultPluginCatalog.cs` (opt-in registration), `Dsh.slnx`
- Test: `tests/Dsh.SessionSearch.Tests/Dsh.SessionSearch.Tests.csproj`
- Test: `tests/Dsh.SessionSearch.Tests/SessionSearchSqliteTests.cs`

- [ ] **Step 1: Read `packages/session-search/session-search/src/*.ts` and key files of `session-search-sqlite/src/` (`database.ts`, `extract.ts`, `match.ts`, `query-plan.ts`, `sql.ts`, `text.ts`)** to align error codes, field names, folded substring matching, and highlight spans.
- [ ] **Step 2: Scaffold projects, add to `Dsh.slnx`, and write failing tests** covering:
  - Indexes both `.jsonl` and `.jsonl.zst` sessions via `ISessionPersistence.ListAsync()`.
  - FTS5 trigram substring matching across `prompt`, `response`, `thinking`, `tool-call`, `tool-result`, and optional `title` (empty when absent).
  - Special FTS5 characters (`"`, `*`, `AND`, `NEAR`, parens) and short `< 3`-char queries succeed without SQL errors and produce accurate highlight spans.
  - Incremental re-index detects new sessions, appended events (revision/size change), and deleted sessions.
  - Error codes: `SESSION_SEARCH_INVALID_QUERY` (empty, whitespace-only per spec, NUL byte), `SESSION_SEARCH_INVALID_LIMIT` (`<= 0`, `> maxLimit`), `SESSION_SEARCH_ABORTED`, `SESSION_SEARCH_CLOSED`.
  - Disposing releases SQLite handle cleanly.
- [ ] **Step 3: Run tests to verify failure.**
- [ ] **Step 4: Implement `Dsh.Session.Search`, `Dsh.Session.Search.Sqlite`, and opt-in `DefaultPluginCatalog` registration.**
- [ ] **Step 5: Build solution and run `Dsh.SessionSearch.Tests`.**
- [ ] **Step 6: Commit**
  `git commit -m "feat(m29): add Dsh.Session.Search and FTS5 trigram Dsh.Session.Search.Sqlite"`

---

### Task 10: Additive SQLite Session Persistence Backend (`Dsh.Session.Persistence.Sqlite` — M30)

**Files:**
- Create: `src/Dsh.Session.Persistence.Sqlite/Dsh.Session.Persistence.Sqlite.csproj` (`PackageReference` `Microsoft.Data.Sqlite` `10.0.14`; refs: `Cordis.Net`, `Dsh.Core.Session`, `Dsh.Llm.Core`, `Dsh.Session.Persistence.Jsonl`)
- Create: `src/Dsh.Session.Persistence.Sqlite/SqlitePersistenceSchema.cs` (.NET-native WAL schema: `sessions`, `session_events`, `session_leases`)
- Create: `src/Dsh.Session.Persistence.Sqlite/SqliteSessionHandle.cs` (single-writer ownership, read/append/flush/close, `SessionReadOnlyException`, `SessionHandleClosedException`, `SessionOwnershipLostException`)
- Create: `src/Dsh.Session.Persistence.Sqlite/SqliteSessionPersistence.cs` (implements `ISessionPersistence` + `ISessionDeletablePersistence`, `LosslessJson` event/header codec, cold-read path, revision/size snapshots, leaves any `.jsonl`/`.jsonl.zst` files untouched)
- Create: `src/Dsh.Session.Persistence.Sqlite/SqliteSessionPersistencePlugin.cs` (`@deepseek-ai/dsh-session-persistence-sqlite`)
- Create: `src/Dsh.Session.Persistence.Sqlite/SqlitePersistenceJsonContext.cs`
- Modify: `src/Dsh.Cli/Dsh.Cli.csproj`, `src/Dsh.Cli/DefaultPluginCatalog.cs` (opt-in registration; JSONL+Zstd remains default in all shipped bundles), `Dsh.slnx`
- Test: `tests/Dsh.SessionPersistenceSqlite.Tests/Dsh.SessionPersistenceSqlite.Tests.csproj`
- Test: `tests/Dsh.SessionPersistenceSqlite.Tests/SqliteSessionPersistenceTests.cs`

- [ ] **Step 1: Read `src/Dsh.Session.Persistence.Jsonl/JsonlSessionPersistence.cs` and `JsonlSessionHandle.cs`** to match every exception code, snapshot invariant, `AttachLiveWriter` contract, and `CloseAsync` idempotency.
- [ ] **Step 2: Scaffold projects, add to `Dsh.slnx`, and write failing tests** covering:
  - Create / append / read / offset+length / flush / stat / list / cold-read after reopen.
  - Lossless round-trip of headers and complex `SessionEvent` payloads (incl. `Dsh.Workflow` / `tool-working-directory` / M12 structured output event types).
  - Duplicate create throws `SessionAlreadyExistsException`; missing open throws `SessionNotFoundException`; double write-open throws `SessionAlreadyOwnedException`; append on read handle throws `SessionReadOnlyException`; post-close throws `SessionHandleClosedException`.
  - `DeleteAsync` removes session rows, returns `false` when absent, throws `SessionAlreadyOwnedException` when a live writer holds ownership.
  - Coexistence: enabling SQLite on a directory containing pre-existing `.jsonl` / `.jsonl.zst` files leaves those files untouched and byte-identical.
  - End-to-end integration: `SqliteSessionSearchService` (M29) indexes and searches sessions stored in `SqliteSessionPersistence` (M30).
- [ ] **Step 3: Run tests to verify failure.**
- [ ] **Step 4: Implement schema, handle, persistence service, plugin, JSON context, and opt-in `DefaultPluginCatalog` registration.**
- [ ] **Step 5: Build solution and run `Dsh.SessionPersistenceSqlite.Tests`.**
- [ ] **Step 6: Commit**
  `git commit -m "feat(m30): add additive Dsh.Session.Persistence.Sqlite backend"`

---

### Task 11: ADRs, Full Verification & Offline NativeAOT Publish

**Files:**
- Modify: `docs/architecture-decisions.md` (add ADRs starting at ADR-026 documenting: v0.4.0 conflict resolutions, opt-in bundle policy, `ISessionDeletablePersistence`, .NET-native SQLite schema & legacy JSONL/Zstd coexistence, deferred items list, and Milestone 26–30 progress summary).

- [ ] **Step 1: Update `docs/architecture-decisions.md`** with ADR-026+ and M26–M30 completion notes (exact project & test counts).
- [ ] **Step 2: Full clean build and solution-wide test run**
  Run:
  ```bash
  dotnet build Dsh.slnx --no-restore -p:TreatWarningsAsErrors=true && dotnet test Dsh.slnx --no-build
  ```
  Expected: `0 Warning(s), 0 Error(s)`; all 367 baseline tests + all new M26–M30 tests PASS.
- [ ] **Step 3: Offline NativeAOT publish of `Dsh.Cli` and smoke verification**
  Run `dotnet publish src/Dsh.Cli/Dsh.Cli.csproj -c Release -r linux-x64 --no-restore -p:PublishAot=true` (check the exact RID cached in `~/.nuget/packages` — e.g. `ubuntu.24.04-x64` or `linux-x64` as used in M25). Verify:
  - Published ELF64 binary runs `--profile sdk --dump-config`, `--profile acp --dump-config`, and `--profile headless --dump-config` cleanly with exit 0 and unchanged default rows.
  - Native `libe_sqlite3.so` is present alongside the binary (or linked) and loads cleanly under NativeAOT.
- [ ] **Step 4: Commit**
  `git commit -m "docs: record ADR-026+ and verify v0.4.0 additive migration (M26-M30)"`
