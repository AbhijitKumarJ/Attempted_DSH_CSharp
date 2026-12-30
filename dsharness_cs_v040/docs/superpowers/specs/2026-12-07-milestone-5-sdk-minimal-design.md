# Milestone 5 Design: Standalone `sdk-minimal` Binary (`Ideation/9.md`)

**Date:** 2026-12-07  
**Branch:** `feat/sdk-minimal` (from `main` @ `87e77dd`)  
**Source Spec:** [`Ideation/9.md`](../../Ideation/9.md)

## Goal

Promote `dsh` from a Milestone 1 stub launcher into a complete, self-contained .NET 10 binary serving the `sdk-minimal` shipped profile over JSON-RPC 2.0 on stdio, bundling all core plugins, working-directory management, persistent cross-platform shell execution (`bash` / `pwsh`), binary image attachment ingestion (`read_image`), CLI flag handling, and pre-step session flushing.

## Verified Adjustments Against Milestone 1–4 Codebase

Several API and behavioral mismatches exist between the pseudocode in `Ideation/9.md` and our hardened Milestone 1–4 runtime:

1. **Cordis `TryGet` & `On` signatures:**
   - Add a 2-arg `public bool TryGet<T>(ServiceKey<T> key, [NotNullWhen(true)] out T? service) where T : class` overload to `HarnessContext` alongside the existing 1-arg `T? TryGet<T>(ServiceKey<T>)`.
   - `ctx.Events.On(...)` / `ctx.Events.OnAsync(...)` do not exist publicly (`EventBus.Register` is `internal`); all plugins use `ctx.On(..., new EventOptions(Global: true))`.
   - `AgentKeys.Created` is dispatched via `EventBus.SerialAsync<IAgent, object?>`, so listeners must return `ValueTask<object?>` or `object?` (returning `null` to avoid short-circuiting sibling listeners).
   - `AgentKeys.PreStep` is dispatched via `EventBus.WaterfallAsync<PreStepPayload, PreStepDecision>`, so `SessionCheckpointPolicyPlugin` must register `(payload, next)` via `ctx.On<PreStepPayload, PreStepDecision>(AgentKeys.PreStep, ..., new EventOptions(Global: true))`, flush `SessionKeys.Flush` on `payload.Agent.Session`, and delegate `return await next().ConfigureAwait(false)`.

2. **Session snapshot & async disposal draining:**
   - `Dsh.Core.Session.Session` exposes `SnapshotEvents()`, not a `Session.Events` property. `WorkingDirectoryService.ResolveLoggedDirectory` must scan `session.SnapshotEvents()`.
   - `PersistentShellService` and `JsonlSessionPersistence` must track in-flight asynchronous session teardown tasks launched from synchronous `SessionKeys.Disposed` handlers so plugin `DisposeAsync()` awaits complete process/handle cleanup.
   - `JsonlSessionPersistence.cs` must preserve all ADR-015 & ADR-018 fixes (`TrackSessionDisposed`, `_closingTasks`, `AwaitActiveDrainsAsync`, `_materialized`, `FileShare.ReadWrite`, Zstd default) when adding dictionary YAML config binding (`directory`/`rootDirectory`, `compression`, `compressionLevel`, `batchWindowMs`, `channelCapacity`).

3. **Duplicate LLM adapter route protection:**
   - `LlmRuntime.RegisterAdapter([cfg.ProviderName, "deepseek"], adapter)` throws `LlmException(LlmFailureCodes.DuplicateAdapter)` when `cfg.ProviderName == "deepseek"`. `DeepSeekApiKeyPlugin` must deduplicate alias routes (`string.Equals(cfg.ProviderName, "deepseek", StringComparison.Ordinal) ? [cfg.ProviderName] : [cfg.ProviderName, "deepseek"]`).

4. **Required runtime `ContextSection` entries & dynamic cwd updates:**
   - `ContextSection` gains `bool Required = false` (defaulting to `false` so `IncludeRuntimeContext = false` behavior in existing tests remains unchanged), and `SystemPromptService.AssembleAsync` preserves sections where `IncludeRuntimeContext || x.Section.Required`.
   - `WorkingDirectoryToolPlugin` registers a `Required: true` `working-directory` context section per agent on `AgentKeys.Created` and updates it when `change_working_directory` commits a new directory (disposing the previous handle so stale effects do not accumulate).

5. **`ICmdlineArgs` & `Cordis.Net.Loader` startup ordering:**
   - Define `ICmdlineArgs` and `SdkAppKeys.CmdlineArgs = new ServiceKey<ICmdlineArgs>("cmdlineArgs")` in `Dsh.Sdk.App` (with `Dsh.Cli.CmdlineService` implementing `ICmdlineArgs`) to avoid circular project references.
   - In `Program.cs` and E2E harnesses, `await root.Plugin(...).AwaitAsync()` must complete before `loader.MountTree(composed)` so `cmdlineArgs`, `loader`, and optional app services are committed before dependent fibers activate, and teardown disposes `root.Fiber.DisposeAsync()`.
   - Preserve all Milestone 1 `CliArgs` and `ProfileStore` contracts tested in `tests/Cordis.Net.Loader.Tests/CliAndProfileStoreTests.cs`.

## Scope & Architecture

- **Modified existing projects:** `Cordis.Net`, `Cordis.Net.Loader`, `Dsh.Core.SystemPrompt`, `Dsh.Llm.DeepSeek`, `Dsh.Session.Persistence.Jsonl`, `Dsh.Sdk.Server`, `Dsh.Cli`.
- **New `src/` projects (zero new NuGet packages):** `Dsh.Session.WorkingDirectory`, `Dsh.Tool.ReadImage`, `Dsh.Tool.ShellPersistent`, `Dsh.Sdk.App`.
- **New `tests/` project:** `Dsh.SdkMinimal.Tests`.
- **Verification:** Full solution build with `TreatWarningsAsErrors=true`, all existing 178 tests + new component & real-subprocess `dsh sdk-minimal` E2E tests passing cleanly.
