# Milestone 5 Implementation Plan: Standalone `sdk-minimal` Binary (`Ideation/9.md`)

**Goal:** Deliver the complete `sdk-minimal` profile, working-directory management, persistent `bash`/`pwsh` shell execution, `read_image` binary attachment ingestion, `Dsh.Sdk.App` CLI startup guards, `SessionCheckpointPolicyPlugin`, and full unit + subprocess E2E test coverage.

**Architecture:** Execute incrementally across 4 independent, TDD-verified tasks on branch `feat/sdk-minimal` using `superpowers:subagent-driven-development`.

**Design Spec:** `docs/superpowers/specs/2026-12-07-milestone-5-sdk-minimal-design.md`

---

## Global Constraints
- Target `net10.0`, C# 14, `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`.
- **Zero new NuGet packages** in `src/` projects (only `Microsoft.NET.Test.Sdk` / `xunit` / `xunit.runner.visualstudio` matching existing test projects in `tests/Dsh.SdkMinimal.Tests`).
- Strict TDD per new component: write failing tests first, verify failure, implement, run full relevant suite, and ensure `dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s` stays green with 0 warnings.
- Never leak non-protocol diagnostics to `stdout` during `dsh sdk-minimal` execution; write warnings/errors to `stderr` only.

---

## Task 1: Compatibility Patches + Project Scaffolding (`Cordis.Net`, `Cordis.Net.Loader`, `Dsh.Core.SystemPrompt`, `Dsh.Llm.DeepSeek`, `Dsh.Session.Persistence.Jsonl`, `Dsh.Sdk.Server`)

**Scope:**
1. Create project skeletons (`src/Dsh.Session.WorkingDirectory`, `src/Dsh.Tool.ReadImage`, `src/Dsh.Tool.ShellPersistent`, `src/Dsh.Sdk.App`, `tests/Dsh.SdkMinimal.Tests`) and register all 5 new projects in `Dsh.slnx`.
2. Patch `src/Cordis.Net/HarnessContext.cs` to add `public bool TryGet<T>(ServiceKey<T> key, [NotNullWhen(true)] out T? service) where T : class`.
3. Patch `src/Cordis.Net.Loader/ExpressionEvaluator.cs` to support `dshHomePath('sub/path')` inside `!expr` / `!!js` expressions, combining `evalCtx.DshHome` cleanly.
4. Patch `src/Dsh.Core.SystemPrompt/PromptTypes.cs` and `SystemPromptService.cs` to add `bool Required = false` on `ContextSection` and retain required context sections even when `IncludeRuntimeContext == false`.
5. Patch `src/Dsh.Llm.DeepSeek/DeepSeekAdapter.cs` (`DeepSeekApiKeyPlugin`) to parse dictionary YAML config (`apiKey`, `baseUrl`, `providerName`, `contextWindow`, `defaultMaxTokens`, `streamIdleTimeoutMs`) with invariant-culture parsing, environment fallbacks (`DEEPSEEK_API_KEY`, `DEEPSEEK_BASE_URL`), and deduplicated adapter route registration.
6. Patch `src/Dsh.Session.Persistence.Jsonl/JsonlSessionPersistence.cs` (`JsonlSessionPersistencePlugin`) to parse dictionary YAML config (`directory` or `rootDirectory`, `compression`, `compressionLevel`, `batchWindowMs`, `channelCapacity`) while preserving ALL existing ADR-015 & ADR-018 behavior (`Global: true`, `TrackSessionDisposed`, `_closingTasks`, `AwaitActiveDrainsAsync`, Zstd default).
7. Patch `src/Dsh.Sdk.Server/SdkJsonRpcServerPlugin.cs` to parse dictionary YAML config (`maxTokensAsSuccess`) alongside typed `SdkJsonRpcServerConfig`.
8. Write focused unit tests in `tests/Dsh.SdkMinimal.Tests/CompatibilityPatchesTests.cs` covering all patches (`TryGet` `out` overload, `dshHomePath`, `ContextSection.Required`, YAML config binding on `DeepSeekApiKeyPlugin`, `JsonlSessionPersistencePlugin`, and `SdkJsonRpcServerPlugin`).

**Acceptance Criteria:**
- Existing tests across all 7 prior test suites + new `CompatibilityPatchesTests` pass via `dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s`.

---

## Task 2: `Dsh.Session.WorkingDirectory` & `Dsh.Tool.ReadImage`

**Scope:**
1. Implement `src/Dsh.Session.WorkingDirectory/`:
   - `WorkingDirectoryConfig(string? DefaultWorkingDirectory = null)`
   - `WorkingDirectoryKeys` (`ServiceKey<WorkingDirectoryService> WorkingDirectory = new("workingDirectory")`)
   - `WorkingDirectoryEventTypes` (`WorkingDirectoryChanged = "working-directory/changed"`, `WorkingDirectoryChangedData(string Path, string Source)`)
   - `WorkingDirectoryService : HarnessService` managing per-session working directories:
     - `DefaultWorkingDirectory`: normalized existing directory fallback to `Environment.CurrentDirectory`.
     - `Get(Session)` / `ResolveLoggedDirectory(Session)` (using `Session.SnapshotEvents()`).
     - `SetAsync(Session, string path, string source = "user")`: resolves relative paths against current directory, validates `Directory.Exists`, updates map, appends `WorkingDirectoryChanged` event to session, flushes session via `Root.Events.ParallelAsync(SessionKeys.Flush, ...)`, and fires callback/updates per-agent context handle if active.
   - `WorkingDirectoryServicePlugin` (`@dsh/working-directory`, `Inject => ["sessions"]`): subscribes `SessionKeys.Disposed` via `ctx.On<Session>(..., new EventOptions(Global: true))`.
   - `WorkingDirectoryToolPlugin` (`@dsh/tool-working-directory`, `Inject => ["workingDirectory", "agents", "tools", "sessions", "systemPrompt"]`):
     - Tracks `AgentKeys.Created` (`SerialAsync`-compatible return type returning `ValueTask.FromResult<object?>(null)`) to attach `Required: true` `working-directory` `ContextSection` into agent scope (and disposes/replaces prior handle cleanly).
     - Registers `get_working_directory` (concurrency-safe) and `change_working_directory` tools via `ToolBuilder.DefineTool` and updates the agent's `working-directory` `ContextSection` when `change_working_directory` mutates cwd.
2. Implement `src/Dsh.Tool.ReadImage/`:
   - `ReadImageConfig(string? AttachmentsDirectory = null, long MaxBytes = 10 * 1024 * 1024)`
   - `ReadImageToolPlugin` (`@dsh/tool-read-image`, `Inject => ["tools"]` + optional `ctx.TryGet(WorkingDirectoryKeys.WorkingDirectory, out var wdSvc)`):
     - Registers `read_image` (`concurrencySafe: true`): resolves relative path against active agent's working directory (or `wdSvc?.DefaultWorkingDirectory ?? Environment.CurrentDirectory`), enforces size cap, detects MIME type strictly by file magic bytes (PNG, JPEG, GIF87a/89a, WebP; rejects unsupported/corrupt headers), writes binary payload into configured attachments directory (default `$DSH_HOME/attachments/v1`) as `att_<guid><ext>` with durable write, returns `[ImageBlock(attachmentId, mimeType), TextBlock(...)]` + structured canonical output (`AttachmentId`, `MediaType`, `ByteLength`, `ResolvedPath`).
3. Write thorough tests in `tests/Dsh.SdkMinimal.Tests/WorkingDirectoryAndReadImageTests.cs` covering:
   - Session cwd initialization, relative/absolute resolution, validation on nonexistent directories, persistence/restoration from `Session.SnapshotEvents()`, agent `working-directory` required `ContextSection` updates across turns.
   - `read_image` magic-byte detection for PNG/JPEG/WebP/GIF, relative path resolution via `WorkingDirectoryService`, rejection of invalid/spoofed extensions or oversized files, and verifying `$DSH_HOME/attachments/v1` stored bytes.

**Acceptance Criteria:**
- TDD tests fail first, then pass after implementation; full `dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s` passes cleanly.

---

## Task 3: `Dsh.Tool.ShellPersistent`

**Scope:**
1. Implement `src/Dsh.Tool.ShellPersistent/`:
   - `ShellPersistentConfig(int TimeoutMs = 300_000, int MaxOutputBytes = 256 * 1024, string? ShellExecutable = null)`
   - `ShellKeys` (`ServiceKey<PersistentShellService> Shell = new("persistentShell")`)
   - `PersistentShellProcess : IAsyncDisposable`:
     - Spawns long-lived OS shell process (`bash --norc --noprofile` on Linux/macOS or configured executable; `pwsh -NoLogo -NoProfile -NonInteractive -Command -` or sentinel protocol for PowerShell).
     - Serializes commands per session via `SemaphoreSlim` (non-concurrent within a session, isolated processes across sessions).
     - Synchronizes shell `cwd` with `WorkingDirectoryService` before command execution (only `cd`ing when needed or explicitly tracked) and reads post-command `pwd` back via unique random per-command sentinel delimiter (`__DSH_DONE_<nonce>__`), extracting exit code cleanly.
     - Handles timeouts (from tool invocation or `ShellPersistentConfig.TimeoutMs`) and `CancellationToken` by killing the entire process tree (`Kill(entireProcessTree: true)`), resetting broken shell state so subsequent invocations respawn cleanly.
     - Bounds stdout/stderr output cleanly at `MaxOutputBytes` without losing sentinel detection.
   - `PersistentShellService` & `PersistentShellServicePlugin` (`@dsh/tool-shell-persistent`, `Inject => ["sessions"]`):
     - Maps `sessionId -> PersistentShellProcess` lazily, attaches optional `WorkingDirectoryService` via `TryGet`.
     - Subscribes to `SessionKeys.Disposed` via `ctx.On<Session>(..., new EventOptions(Global: true))` tracking async disposal tasks so `DisposeAsync()` drains all spawned shell processes cleanly (zero orphaned children).
   - `BashToolPlugin` (`@dsh/tool-bash`, `Inject => ["tools", "persistentShell"]`) and `PwshToolPlugin` (`@dsh/tool-pwsh`, `Inject => ["tools", "persistentShell"]`):
     - Register `bash` and `pwsh` tools forwarding `TimeoutMs` to `ToolBuilder.DefineTool(..., timeoutMs: cfg.TimeoutMs)`.
2. Write tests in `tests/Dsh.SdkMinimal.Tests/PersistentShellTests.cs` covering:
   - State preservation across commands (exported env vars, shell `cd` persisting & syncing back into `WorkingDirectoryService` if registered).
   - Non-zero exit codes captured accurately without tearing down the shell.
   - Timeout & cancellation process-tree killing + automatic shell respawn on next command.
   - Session disposal killing underlying shell process and `DisposeAsync()` awaiting teardown.

**Acceptance Criteria:**
- TDD tests fail first, then pass after implementation; full `dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s` passes cleanly.

---

## Task 4: `Dsh.Sdk.App`, `Dsh.Cli` Wiring, `sdk-minimal` Bundle & End-to-End Subprocess Tests

**Scope:**
1. Implement `src/Dsh.Sdk.App/`:
   - `ICmdlineArgs` (`IReadOnlyList<string> Args`, `void RequestExit(int exitCode)`) and `SdkAppKeys` (`CmdlineArgs`, `SdkAppStartup`).
   - `SdkAppStartupInfo(string? Model, int? MaxTokens, string? ReasoningEffort, bool ExitedEarly)`
   - `SdkAppStartupPlugin` (`@dsh/sdk-app`, `Inject => ["cmdlineArgs"]` and optional `ctx.TryGet(AgentKeys.Agents, out var agents)` / `"agents"` handling):
     - Parses app flags `--help` / `-h`, `--version`, `--model <name>`, `--max-tokens <int>`, `--reasoning-effort <level>`.
     - On `--help`/`--version`, writes concise output and calls `cmdline.RequestExit(0)` (recording `ExitedEarly = true`).
     - On unknown flag or invalid flag value (e.g. non-positive `--max-tokens`), throws `ArgumentException` / startup failure cleanly (propagated by `CordisLoader` so CLI exits non-zero with stderr diagnostic).
     - Applies default `AgentOptions` when `AgentKeys.Agents` / agent creation runs or stores parsed defaults in `SdkAppStartupInfo` for `HarnessSdkJsonRpcServer` / launcher defaults. (Let's check whether `@dsh/sdk-app` also sets default model options on newly created agents via `AgentKeys.Created` if not specified explicitly on `session/create`!)
2. Update `src/Dsh.Cli/`:
   - `CmdlineService` implements `Dsh.Sdk.App.ICmdlineArgs` (`CmdlineKeys.Args` kept or aliased cleanly without breaking callers).
   - Add `SessionCheckpointPolicyPlugin` (`@dsh/session-checkpoint-policy`, `Inject => ["agents"]`):
     - Registers waterfall listener via `ctx.On<PreStepPayload, PreStepDecision>(AgentKeys.PreStep, async (payload, next) => { await ctx.Root.Events.ParallelAsync(SessionKeys.Flush, payload.Agent.Session).ConfigureAwait(false); return await next().ConfigureAwait(false); }, new EventOptions(Global: true));`
   - Add `ShippedBundles.cs` defining `dsh-sdk-minimal` with all 18 plugins (`@dsh/agent`, `@dsh/llm`, `@dsh/llm-deepseek-api-key`, `@dsh/session`, `@dsh/session-persistence-jsonl`, `@dsh/session-checkpoint-policy`, `@dsh/system-prompt`, `@dsh/tools`, `@dsh/tool-executor-native`, `@dsh/working-directory`, `@dsh/tool-working-directory`, `@dsh/tool-shell-persistent`, `@dsh/tool-bash`, `@dsh/tool-pwsh`, `@dsh/tool-read-image`, `@dsh/agent-loop`, `sdk-jsonrpc-server`, `@dsh/sdk-app`).
   - Add `DefaultPluginCatalog.cs` registering every shipped plugin cleanly.
   - Update `Program.cs` and `Dsh.Cli.csproj` to wire `DefaultPluginCatalog`, `ShippedBundles.Builtins`, provide `CmdlineService` as both `SdkAppKeys.CmdlineArgs` (`"cmdlineArgs"`), support `dsh --version` or `dsh sdk-minimal -- --version` / `--dump-config` cleanly, mount and await tree settlement cleanly (`await loader.AwaitAndAuditAsync()`), and cleanly await exit + `root.Fiber.DisposeAsync()`.
3. Write `tests/Dsh.SdkMinimal.Tests/SdkMinimalEndToEndTests.cs` and `SdkAppStartupTests.cs`:
   - `SdkAppStartupPlugin` unit tests (`--help`, `--version`, `--model`, `--max-tokens`, invalid flag errors).
   - Real `dsh` subprocess E2E test over `DeepSeekHarness` / `JsonRpcStdioTransport` pointing to a mock in-process ASP.NET Core / `HttpListener` / `TcpListener` HTTP SSE server for `DEEPSEEK_BASE_URL` (zero external network calls!), verifying:
     - `initialize`, `session.create`, multi-step prompt exercising `bash`, `change_working_directory` / `get_working_directory`, and `read_image`, verifying `.jsonl.zst` session checkpoint persistence and clean 3-step `shutdown` exit (`0`).

**Acceptance Criteria:**
- All unit + subprocess E2E tests pass in `dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s` with 0 warnings and zero orphaned child processes.
