# Milestone 20 Design: Unified Dsh.Cli Launcher (`Ideation/20.md`)

**Date:** 2026-12-14
**Branch:** `feat/cli-launcher` (from `main` @ `048acab`)

## Goal

Refactor `Dsh.Cli` into a thin entrypoint plus a testable `ProfileBootRunner`, with single-flight bounded shutdown, deduplicated POSIX signal handling, a pull-safe stdin EOF observer, launcher-owned readiness, explicit `DSH_HOME`, strict pass-through CLI grammar, and stderr-only diagnostics. Add `Dsh.Cli.Tests`.

## Verified Adjustments Against the Current Codebase

1. `HarnessContext` has no `DisposeAsync`; use `root.Fiber.DisposeAsync().AsTask()` for the single disposal promise.
2. `CordisLoader.AwaitAndAuditAsync()` takes no `CancellationToken`; signal-cancel is handled by awaiting `shutdown.WhenCompleted` on cancellation.
3. `ProfileStore.ResolveDshHome()` falls back to `~/.dsh`; M20 requires an explicit `DSH_HOME` (missing → exit 2).
4. `ShippedBundles.Builtins` exists (no `CreateAll()`).
5. Real keys: `SdkAppKeys.CmdlineArgs`, `CordisLoader.ServiceKey`, `CmdlineKeys.Args`; add `CmdlineKeys.Ready`/`AppExit`.
6. `IPluginCatalog` does not exist; `CliHostOptions.CatalogOverride` is `PluginCatalog?`.
7. `StartupException` carries `.Report` (`Failed`, `Pending`).
8. `CliArgs.Parse` must accept `IReadOnlyList<string>`; existing `CliAndProfileStoreTests` need updating for pass-through `--` semantics.
9. `DefaultPluginCatalog.Create(waitForTreeSettlementAsync, onExit)` remains; pass a settled TCS and exit callback wired to shutdown.
10. ACP launcher hooks already accept `InputOverride`/`OutputOverride` — wire them to the shared EOF reader/stdout.

## Invariants

- `ShutdownAsync` coalesces to one disposal; `WhenCompleted` yields the exit code; `Interrupt` forces immediate exit when disposal is already running.
- Signals attached before `MountTree`; first signal starts graceful disposal, second escalates.
- EOF is observed without consuming frames; armed only after `AppReady.Commit()`.
- All diagnostics/warnings/logs go to stderr; stdout stays JSON-RPC/JSON only.

## Tasks

1. **Task 1** — `ProcessShutdown`, `PosixSignalHost`, `EofNotifyingTextReader`, `AppReady`, `CmdlineService`, `CliArgs`.
2. **Task 2** — `ProfileBootRunner`, thin `Program.cs`, catalog/CLI updates, test project + solution wiring.
3. **Task 3** — `ProcessShutdownTests` (coalescing, escalation, timeout, EOF non-stealing, CLI grammar), ADR, full verification.

## Acceptance

0 warnings/errors with warnings-as-errors; all tests pass; NativeAOT publish clean.
