# Milestone 9 Design: OS-Level Subprocess Confinement (`Ideation/13.md`)

**Date:** 2026-12-12
**Branch:** `feat/sandbox-local` (from `main` @ `0f7a310`)
**Source Spec:** `Ideation/13.md`

## Goal

Add the `ISandboxProvider` seam to `Dsh.Sandbox.Policy`, implement `Dsh.Sandbox.Local` with Linux bwrap/Landlock, macOS Seatbelt and a NativeAOT-clean Windows WRITE_RESTRICTED token runner, then plug confinement into `Dsh.Tool.ShellPersistent` and `Dsh.Ptc.Runtime.Node`, wire the CLI trampoline/`sdk` profile, and verify with `Dsh.Sandbox.Local.Tests` — all reflection-free and NativeAOT-clean.

## Verified Adjustments Against the Current Codebase

1. Existing shell tool contracts are `ShellCommandArgs` / `ShellExecutionResult` (not the ideation's `PersistentShellToolArgs` / `PersistentShellToolOutput`); keep those records and add sandbox metadata to `ShellExecutionResult` instead of renaming.
2. `ShellKind` is the active dialect enum (not `ShellDialect`); use it in the confinement helper.
3. Existing Cordis APIs: `ctx.On(..., new EventOptions(Global: true))`, `root.Plugin(...).AwaitAsync()`; there is no `ctx.Events.On`.
4. `@dsh/*` catalog convention; register `@dsh/sandbox-local` (not the `@deepseek-ai/*` ideation name).
5. Windows ACL runner uses source-generated `[LibraryImport]` (never reflection) and is only entered on Windows; on Linux/macOS the trampoline flag exits 127 with a clear diagnostic.
6. Linux host has working `/usr/bin/bwrap`; Landlock launcher and macOS `sandbox-exec` are absent, so probe chains must fail closed and tests must use `LocalSandboxInternals` overrides for cross-platform coverage.
7. Only scoped `CA2255` pragmas are allowed; zero `IL*` suppressions.

## Task Breakdown

1. **Task 1 — Seam, profiles, provider & tests.** `SandboxConfinementContracts`, `SandboxProfiles`, `LocalSandboxProvider`, `LocalSandboxPlugin`, `Dsh.Sandbox.Local.Tests` (chain selection, profiles, classification, roots, custom runner), csproj/slnx/CLI reference scaffolding.
2. **Task 2 — Persistent shell confinement.** Confined spawn wrapper, mode-change recycling, one-time escalation path, denial/runner-failure classification, tests.
3. **Task 3 — Node runtime confinement.** Opportunistic `ISandboxProvider`, argv wrapping, stderr classification, `PtcRunSandbox` reporting, tests.
4. **Task 4 — CLI wiring, NativeAOT & docs.** `--windows-acl-run` trampoline, catalog/bundle wiring, AOT verification, ADR Milestone 9 status.

## Verification

- `dotnet build Dsh.slnx --no-restore -p:TreatWarningsAsErrors=true` → 0 warnings / 0 errors across all projects.
- `dotnet test Dsh.slnx ...` → 100% passing.
- Real bwrap confinement E2E on this Linux host (write outside workspace denied; workspace write allowed).
- NativeAOT publish smoke: `--profile sdk --dump-config` includes `@dsh/sandbox-local` active.
