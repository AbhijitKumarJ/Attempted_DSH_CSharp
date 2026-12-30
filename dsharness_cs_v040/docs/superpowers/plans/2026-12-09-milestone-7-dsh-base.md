# Milestone 7 Implementation Plan: `dsh-base` Stack (`Ideation/11.md`)

**Goal:** Deliver `Dsh.Sandbox.Policy`, `Dsh.Interaction.Approval`, `Dsh.Fs`, `Dsh.Tool.Fs`, `Dsh.Tool.FsSearch`, `PreToolDecision.Ask`, `ApprovalRequestResult.Outcome` alignment, `Dsh.Cli` `dsh-base`/`sdk` bundle wiring, and `Dsh.BaseTools.Tests`.

**Architecture:** 4 TDD tasks on `feat/dsh-base` using `superpowers:subagent-driven-development`.

**Design Spec:** `docs/superpowers/specs/2026-12-09-milestone-7-dsh-base-design.md`

---

## Global Constraints
- `net10.0`, C# 14, `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`, `IsAotCompatible=true`, `EnableTrimAnalyzer=true`, `EnableAotAnalyzer=true`.
- Zero new external NuGet packages in `src/`. Zero `#pragma warning disable IL...` or `<NoWarn>` AOT/trim suppressions (only scoped `CA2255` around `[ModuleInitializer]`).
- `<JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>` enforced in `Dsh.BaseTools.Tests.csproj`, `Dsh.AotVerification.Tests.csproj`, and `Dsh.Cli.csproj`.
- Keep all Milestone 1–6 behavior intact (`SdkMinimalEndToEndTests`, `SdkServerTests`, `SdkClientTests`, `AotSerializationTests`).

---

## Task 1: Project Scaffolding, `ApprovalRequestResult.Outcome` & `Dsh.Core.Tools` `PreToolDecision.Ask` Seam

**Scope:**
1. Create the 6 new `.csproj` files (`src/Dsh.Sandbox.Policy`, `src/Dsh.Interaction.Approval`, `src/Dsh.Fs`, `src/Dsh.Tool.Fs`, `src/Dsh.Tool.FsSearch`, `tests/Dsh.BaseTools.Tests` with `<JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>`) and add them to `Dsh.slnx`. Add project references to `src/Dsh.Cli/Dsh.Cli.csproj` and `tests/Dsh.AotVerification.Tests/Dsh.AotVerification.Tests.csproj` (if testing new contexts there).
2. Restore offline (`dotnet restore Dsh.slnx --source /home/abhijit/.nuget/packages` or local cache).
3. Update `ApprovalRequestResult(string Outcome)` in `src/Dsh.Sdk.Protocol/ProtocolTypes.cs`, `src/Dsh.Sdk.Server/HarnessSdkJsonRpcServer.cs`, and `tests/Dsh.Milestone4.Tests/SdkServerTests.cs` / `SdkClientTests.cs` (`Outcome` instead of `Decision`).
4. Add `ApprovalRejected` / `ApprovalCancelled` / `ApprovalUnavailable` to `ToolErrorCodes`, `Ask` to `PreToolDecision`, `ApprovalOutcome`, `ApprovalRequest`, `IApprovalService`, and `ApprovalKeys` in `src/Dsh.Core.Tools/ToolContracts.cs`.
5. Handle `PreToolDecision.Ask` in `src/Dsh.Core.Tools/ToolPipeline.cs` right after `tools/pre-execute` settles (before monotonic guards).
6. Add TDD unit tests in `tests/Dsh.BaseTools.Tests/ApprovalSeamTests.cs` covering `PreToolDecision.Ask` (`AllowedOnce`, `Rejected`, `Cancelled`, `Unavailable`, missing `IApprovalService`, null `Agent`).

**Acceptance Criteria:**
- Offline restore, `dotnet build Dsh.slnx --no-restore -p:TreatWarningsAsErrors=true` (`0` warnings), and `dotnet test Dsh.slnx --no-build --no-restore -m:1 --blame-hang-timeout 10s` pass cleanly.

---

## Task 2: `Dsh.Sandbox.Policy` & `Dsh.Interaction.Approval`

**Scope:**
1. **`src/Dsh.Sandbox.Policy/`:**
   - `SandboxTypes.cs`: `SandboxErrorCodes`, `SandboxEventTypes`, `SandboxMode`, `SandboxModeEventData`, `SandboxExecutionPolicy`, `SandboxPolicyConfig`, `SandboxModeParser`, `SandboxPolicyKeys`, `SandboxPolicyJsonContext` (`[ModuleInitializer]`).
   - `WritableRoots.cs`: `Resolve` & `IsWithinRoots` & `CanonicalizeTargetPath` (closing dangling-symlink ancestor escapes by resolving non-null `LinkTarget` segments even when destination doesn't exist yet!).
   - `SandboxPolicyService.cs`: `SandboxPolicyPlugin` (`@dsh/sandbox-policy`, `Inject => ["sessions", "systemPrompt"]`, `ctx.On(..., Global: true)`), `SandboxPolicyService` (`Session.SnapshotEvents()`, `SetMode`, active-fiber context update replacing prior `EffectHandle` cleanly).
   - `EscalationHelper.cs`: strictly-wider escalation ladder (`read-only -> workspace-write -> danger-full-access`), justification validation, `ctx.Root.TryGet(...)` lookups, per-call policy escalation without mutating standing session mode.
2. **`src/Dsh.Interaction.Approval/`:**
   - `ApprovalService.cs`: `ApprovalPolicyMode`, `ApprovalEventTypes`, `*EventData`, `ApprovalJsonContext` (`[ModuleInitializer]`), `UserApprovalPlugin` (`@dsh/user-approval`, `Inject => ["sessions", "systemPrompt"]`), `ApprovalService : HarnessService, IApprovalService` (using `Session.SnapshotEvents()`, `ScopeRuntime.ScopeOf(agent.Context)`, audit events `approval/requested` + `approval/decided`, `SdkServerSeamKeys.ApprovalRequest` waterfall, fail-closed `Never` & error handling).
3. **Tests (`tests/Dsh.BaseTools.Tests/SandboxAndApprovalTests.cs`):**
   - Strictly TDD: `WritableRoots` (relative/missing/symlinked explicit root errors, existing symlink escape, dangling symlink escape, temp dir allowance), `SandboxPolicyService` (`SetMode` persistence & log folding on resume, context narration), `EscalationHelper` (equal/narrower/missing-justification errors, rejected/cancelled/unavailable outcomes, no standing mode leak), and `ApprovalService` (`Ask`/`Never` persistence, audit trail, SDK waterfall integration).

**Acceptance Criteria:**
- TDD RED->GREEN verified; `dotnet build` (`0` warnings) & `dotnet test` pass 100%.

---

## Task 3: `Dsh.Fs`, `Dsh.Tool.Fs`, & `Dsh.Tool.FsSearch`

**Scope:**
1. **`src/Dsh.Fs/`:**
   - `FsContracts.cs`: `FsErrorCodes`, `FsVersion`, `FsObservation`, `FsMutationGuard`, `FsIntentPayload`, `FsObservedPayload`, `FileTextLine`, `FileReadOutcome`, `FileWriteOutcome`, `FileEditOutcome`, `IFileSystem`, `FsKeys`.
   - `SandboxedFileSystem.cs`: `SandboxedFileSystemPlugin` (`@dsh/fs-sandbox`), `LocalFileSystemPlugin` (`@dsh/fs-local` — alias or distinct `IPlugin` registering `@dsh/fs-local`), `SandboxedFileSystem : IFileSystem` (`ReadTextWindowAsync` line window + byte cap + SHA-256 `FsVersion`, `WriteTextAsync` + `EditTextAsync` with `AssertWritePermitted`, guard verification, atomic temp-file + `File.Move(overwrite: true)`).
   - `FsObservationPolicyPlugin.cs`: `@dsh/fs-observation-policy` (`Inject => ["fs"]`) using `ctx.On(..., Global: true)` on `FsKeys.Observed`, `FsKeys.WriteIntent`, `FsKeys.EditIntent` with `ConditionalWeakTable` keyed by owner `Session`.
2. **`src/Dsh.Tool.Fs/`:**
   - `FsToolModels.cs` + `ToolFsJsonContext` (`[ModuleInitializer]`): `ReadFile*`, `WriteFile*`, `EditFile*`, `EditPresentationMeta`.
   - `FsToolsPlugin.cs` (`@dsh/tool-fs`, `Inject => ["tools", "fs"]`): registers `read`, `write`, `edit`, and `read_image` (delegating to `new ReadImageToolPlugin().ApplyAsync(ctx, config)`) gated by YAML bool config (`read`, `write`, `edit`, `readImage`), resolving relative paths via `ctx.Root.TryGet(SdkServerSeamKeys.WorkingDirectory, ...)` and resolving mutations via `EscalationHelper.ResolveAndApproveAsync`.
3. **`src/Dsh.Tool.FsSearch/`:**
   - `FsSearchModels.cs` + `FsSearchJsonContext` (`[ModuleInitializer]`): `GlobArgs/Output`, `GrepArgs/Match/Output`.
   - `FsSearchToolsPlugin.cs` (`@dsh/tool-fs-search`, `Inject => ["tools"]`, 30s cooperative `timeoutMs`): registers parallel-safe `glob` and `grep` (`rg` when available with concurrent stderr drain + `WaitForExitAsync` + exit code `2` handling, transparent managed `Regex` fallback skipping binaries and `.git`/`node_modules`/`bin`/`obj`/symlinks).
4. **Tests (`tests/Dsh.BaseTools.Tests/BaseToolsAndApprovalTests.cs`):**
   - Strictly TDD covering `WorkspaceWrite_DeniesOutsideWrite_ThenAllowsOneTimeApprovedEscalation`, `FsObservationPolicy_EnforcesReadBeforeEdit_AndDetectsExternalModification`, symlink escape denial in `write`/`edit`, `read` offset/limit/byte-truncation, and `glob`/`grep` (managed fallback + `FilesOnly` + `IgnoreCase` + invalid regex error).

**Acceptance Criteria:**
- TDD RED->GREEN verified; `dotnet build` (`0` warnings) & `dotnet test` pass 100%.

---

## Task 4: `Dsh.Cli` Wiring (`dsh-base` & `sdk` Profile), `Dsh.AotVerification.Tests`, & NativeAOT Binary E2E

**Scope:**
1. **`src/Dsh.Cli/`:**
   - `DefaultPluginCatalog.cs`: register `@dsh/sandbox-policy`, `@dsh/user-approval`, `@dsh/fs-sandbox`, `@dsh/fs-local`, `@dsh/fs-observation-policy`, `@dsh/tool-fs`, `@dsh/tool-fs-search`.
   - `ShippedBundles.cs`: add `BaseBundleYaml` (`"dsh-base"`) and `SdkAppBundleYaml` (`"dsh-sdk-app"`), preserving `SdkMinimalBundleYaml` (`"dsh-sdk-minimal"`) compatibility.
   - `Program.cs`: register `SandboxPolicyJsonContext.Default`, `ApprovalJsonContext.Default`, `ToolFsJsonContext.Default`, `FsSearchJsonContext.Default` explicitly at startup.
2. **Verification (`tests/Dsh.BaseTools.Tests` + `tests/Dsh.AotVerification.Tests`):**
   - Add `dsh --profile sdk --dump-default-config` and live `dsh sdk` stdio JSON-RPC E2E tests (`ApprovalRequests: true`, `read`, `write` denied outside workspace then escalated via `approval/request` -> `edit`, `glob`, `grep`).
   - Extend `tests/Dsh.AotVerification.Tests/AotSerializationTests.cs` to cover round-trips & schema `[Description]` export for `SandboxPolicyJsonContext`, `ApprovalJsonContext`, `ToolFsJsonContext` (`read`, `write`, `edit`), and `FsSearchJsonContext` (`glob`, `grep`), plus publish and verify NativeAOT binary (`--profile sdk --dump-config` and live `sdk` session).
3. **`docs/architecture-decisions.md`:**
   - Mark `Milestone 7 (Complete)` with verified solution-wide test counts and NativeAOT publish results.

**Acceptance Criteria:**
- `dotnet build Dsh.slnx --no-restore -p:TreatWarningsAsErrors=true` -> `0` warnings, `0` errors across all projects.
- `dotnet test Dsh.slnx --no-build --no-restore -m:1 --blame-hang-timeout 10s` -> `100%` passing across all 10 test suites.
- NativeAOT `dsh` binary compiles and passes both `--profile sdk --dump-config` and live `dsh sdk` E2E verification.
