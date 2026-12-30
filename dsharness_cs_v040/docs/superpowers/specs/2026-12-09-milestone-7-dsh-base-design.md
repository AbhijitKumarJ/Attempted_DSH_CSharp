# Milestone 7 Design: `dsh-base` Filesystem, Search, Sandbox Policy & Approval Stack (`Ideation/11.md`)

**Date:** 2026-12-09  
**Branch:** `feat/dsh-base` (from `main` @ `51f8916`)  
**Source Spec:** [`Ideation/11.md`](../../Ideation/11.md)

## Goal

Implement the full `dsh-base` stack (`Dsh.Sandbox.Policy`, `Dsh.Interaction.Approval`, `Dsh.Fs`, `Dsh.Tool.Fs`, `Dsh.Tool.FsSearch`), the `Dsh.Core.Tools` `PreToolDecision.Ask` approval seam, wire-aligned `ApprovalRequestResult.Outcome`, and `Dsh.Cli` wiring (`--profile sdk` / `dsh-base` + `dsh-sdk-app`) while keeping the entire solution 100% NativeAOT-clean (`<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, `<IsAotCompatible>true</IsAotCompatible>`, `<JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>`).

## Verified Adjustments Against Milestone 1–6 Codebase

1. **`Cordis.Net` & `Dsh.Core.Session` API Alignment:**
   - Replace `Ideation/11.md`'s `ctx.Events.On(ctx, ...)` / `ctx.Events.Waterfall(ctx, ...)` with `ctx.On(..., new EventOptions(Global: true))`.
   - `AgentKeys.Created` is dispatched via `EventBus.SerialAsync<IAgent, object?>`; listeners in `SandboxPolicyPlugin` and `UserApprovalPlugin` must return `ValueTask<object?>(null)` so sibling listeners execute without short-circuiting.
   - Replace `session.Events` with `session.SnapshotEvents()`, and replace `agent.ScopeKey` in `ApprovalService` with `ScopeRuntime.ScopeOf(agent.Context)`.
   - Guard `PublishContext(IAgent)` against inactive agent fibers (`agent.Context.Fiber.State == FiberState.Active`) and swap/dispose replaced `"sandbox-policy"` / `"approval-policy"` `EffectHandle` instances cleanly so standing policy updates never accumulate effects.

2. **`ApprovalRequestResult.Outcome` Wire Alignment (`Dsh.Sdk.Protocol`):**
   - Update `ApprovalRequestResult` from `(string Decision)` to `(string Outcome)` matching the wire spec (`{ "outcome": "allowed-once" | "rejected" | "cancelled" }`), updating `HarnessSdkJsonRpcServer`, `SdkServerTests`, and `SdkClientTests` accordingly.

3. **Security & Concurrency Hardening:**
   - **`WritableRoots.CanonicalizeTargetPath` dangling-symlink fix:** Checking `File.Exists(cursor) || Directory.Exists(cursor)` misses dangling symlinks (whose `LinkTarget` is non-null even though the target does not yet exist). `CanonicalizeTargetPath` must treat paths with a non-null `LinkTarget` as existing link entries and resolve symlink chains cleanly so dangling symlinks inside the workspace pointing outside cannot bypass `IsWithinRoots`.
   - **`EscalationHelper` / `FsToolsPlugin` / `FsSearchToolsPlugin` root service lookups:** Use `ctx.Root.TryGet(...)` for optional `SandboxPolicyKeys.SandboxPolicy`, `ApprovalKeys.Approval`, and `SdkServerSeamKeys.WorkingDirectory` at execution time so tools remain composable without forcing extra `Inject` entries.
   - **`FsSearchToolsPlugin.RunRipgrepAsync`:** Drain `StandardError` concurrently with `StandardOutput` to prevent pipe deadlock, await `WaitForExitAsync(ct)`, and surface exit code `2` (invalid pattern / I/O error) cleanly via `HarnessException` instead of returning silent empty matches.

4. **`Dsh.Cli` Plugin Names & Bundle Preservation:**
   - Preserve our `@dsh/*` catalog taxonomy (`@dsh/sandbox-policy`, `@dsh/user-approval`, `@dsh/fs-sandbox`, `@dsh/fs-local`, `@dsh/fs-observation-policy`, `@dsh/tool-fs`, `@dsh/tool-fs-search`) alongside the existing `@dsh/*` plugins from Milestones 5–6.
   - Keep `ShippedBundles.SdkMinimalBundleYaml` backwards-compatible for existing `SdkMinimalEndToEndTests` (`@dsh/tool-read-image`, `@dsh/tool-bash`, etc.), while adding `"dsh-base"` (`BaseBundleYaml`: `@dsh/token-meter`, `@dsh/compaction-tool-result-pruner`, `@dsh/compaction-basic`, `@dsh/sandbox-policy`, `@dsh/user-approval`, `@dsh/fs-sandbox`, `@dsh/fs-observation-policy` disabled, `@dsh/tool-fs`, `@dsh/tool-fs-search`, `@dsh/tool-shell-persistent`, `@dsh/tool-bash`/`@dsh/tool-pwsh`, `directory: !expr dshHomePath('sessions')`, `providerName: deepseek-official`) and `"dsh-sdk-app"` (`SdkAppBundleYaml`: `@dsh/sdk-app` `profile: sdk` + `sdk-jsonrpc-server` `disabled: !ctx sdkAppStartup.exitedEarly`).
   - Explicitly register all 4 new `JsonSerializerContext`s (`SandboxPolicyJsonContext`, `ApprovalJsonContext`, `ToolFsJsonContext`, `FsSearchJsonContext`) in `Program.cs` (and `[ModuleInitializer]` + `AotSerializationTests`).

## Verification

- `dotnet build Dsh.slnx --no-restore -p:TreatWarningsAsErrors=true` (`0` warnings, `0` errors across all projects).
- `dotnet test Dsh.slnx --no-build --no-restore -m:1 --blame-hang-timeout 10s` (`100%` passing across all 10 test projects including `Dsh.BaseTools.Tests` with `JsonSerializerIsReflectionEnabledByDefault=false` and `Dsh.AotVerification.Tests`).
- Offline NativeAOT publish verification (`ubuntu.24.04-x64`) + `dsh --profile sdk --dump-default-config` and live SDK turn smoke test.
