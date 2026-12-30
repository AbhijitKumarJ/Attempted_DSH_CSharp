# Milestone 20 Implementation Plan: Unified Dsh.Cli Launcher

**Goal:** Single-flight bounded shutdown, deduplicated signals, non-stealing stdin EOF, explicit DSH_HOME, strict CLI grammar, testable boot host.
**Architecture:** 3 tasks on `feat/cli-launcher`.
**Design Spec:** `docs/superpowers/specs/2026-12-14-milestone-20-cli-launcher-design.md`

## Global Constraints
- net10.0 / C#14 / warnings-as-errors / AOT analyzers; no new NuGet in src/.
- Preserve Milestones 1–19 behavior; local development only.
- stdout purity: diagnostics and startup logs only on stderr.

## Task 1: Shutdown & CLI Primitives
`ProcessShutdown` (single-flight `ShutdownAsync`, `Interrupt` escalation, 5 s watchdog, `WhenCompleted`), `PosixSignalHost` (SIGINT 130 / SIGTERM 0, no double wiring), `EofNotifyingTextReader` (pull-safe decorator, single EOF notification), `AppReadyGate`, extended `CmdlineService` with `Ready`/`AppExit` keys, strict `CliArgs` grammar (`Help`/`Version`/`Profile`/`DumpConfig`/`DumpConfigSchema`).

## Task 2: Boot Host & Entrypoint
`ProfileBootRunner.RunAsync` with injectable stdio/exit callbacks, explicit DSH_HOME gate, composition + warnings, dump modes, signal ownership before mounting, fail-loud handlers, launcher services (cmdline, ready, exit, loader, ACP hooks), post-boot readiness commit, EOF guard. `Program.cs` reduced to AOT resolver registration + delegation. Add `Dsh.Cli.Tests` project and `Dsh.slnx` entries; update existing CLI tests.

## Task 3: Verification
`ProcessShutdownTests`: coalescing, second-signal escalation, stuck-normal shutdown escalation, timeout force-exit, EOF frame preservation + single-flight shutdown, CLI grammar. Update ADR; build/test/NativeAOT verification.

## Acceptance
Build 0 warnings; 100% tests; NativeAOT clean.
