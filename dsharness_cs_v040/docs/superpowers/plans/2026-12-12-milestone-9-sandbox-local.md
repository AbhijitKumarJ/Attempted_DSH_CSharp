# Milestone 9 Implementation Plan: OS-Level Subprocess Confinement

**Goal:** Deliver `Dsh.Sandbox.Policy` confinement seam, `Dsh.Sandbox.Local` (bwrap/Landlock/Seatbelt/Windows ACL), shell + Node integration, CLI trampoline, and `Dsh.Sandbox.Local.Tests`.
**Architecture:** 4 TDD tasks on `feat/sandbox-local`.
**Design Spec:** `docs/superpowers/specs/2026-12-12-milestone-9-sandbox-local-design.md`

## Global Constraints
- net10.0 / C#14 / nullable / warnings-as-errors / AOT + trim analyzers; zero `IL*` suppressions.
- Zero new external NuGet packages in `src/`.
- `@dsh/*` plugin specifiers; `@dsh/sandbox-local` active in the shipped `sdk` bundle.
- Preserve Milestone 1–8 behavior (all existing suites stay green).

## Task 1: Seam, Profiles, Provider & Tests
1. `SandboxConfinementContracts.cs` in `Dsh.Sandbox.Policy`: `SandboxKeys`, preparation error codes, `SandboxEnforcement`, `RunnerFailureRule`, `ConfinedArgv`, `SandboxWrapContext`, `ISandboxProvider`, stderr classification, `SandboxOutcomeClassifier` (runner-failure rules before denial signatures; root derivation helpers).
2. New `Dsh.Sandbox.Local` project with `AllowUnsafeBlocks`, refs to Cordis.Net / Dsh.Core.Session / Dsh.Llm.Core / Dsh.Sandbox.Policy.
3. `SandboxProfiles.cs` (bwrap/Landlock/Seatbelt argv + SBPL), `LocalSandboxProvider.cs` (platform chains, probe caching, custom runner override, Windows session temp lifecycle, fail-closed).
4. `WindowsAclRunner.cs` (SID helper, source-generated P/Invoke restricted-token runner + trampoline) — Windows-only execution, compiles everywhere.
5. `tests/Dsh.Sandbox.Local.Tests` with `LocalSandboxInternals` overrides; add projects to `Dsh.slnx` + CLI reference; offline restore.

## Task 2: Persistent Shell Confinement
1. Add sandbox metadata to `ShellExecutionResult`; extend `ShellCommandArgs` with `sandbox_permissions` / `justification`.
2. `ConfinedShellRunner`: raw argv builder + ephemeral confined execution + classification (`SANDBOX_UNAVAILABLE` on runner failure, denial hint on kernel denial).
3. `PersistentShellProcess` / `PersistentShellService`: wrap standing shell spawn argv, recycle on `sandbox/mode` change, route escalated calls through ephemeral runner.
4. Tests: standing confinement, mode-change recycling, one-time escalation, denial classification.

## Task 3: Node Runtime Confinement
1. `NodePtcRuntime(ctx)` consumes optional `SandboxKeys.Sandbox`, advertises `SandboxModeCapability`.
2. Wrap worker argv via `ConfineAsync`; classify stderr; attach `PtcRunSandbox` on all result paths.
3. Tests with a fake provider: wrapped argv, runner failure → Substrate, denial → `Sandbox.Denied`.

## Task 4: CLI Wiring, NativeAOT & Docs
1. `--windows-acl-run` trampoline at top of `Program.cs`; catalog `@dsh/sandbox-local`; active row in `BaseBundleYaml`.
2. AOT verification: dump-config shows `@dsh/sandbox-local` active; NativeAOT publish smoke.
3. `docs/architecture-decisions.md` Milestone 9 Complete with verified counts.

## Acceptance
- Build 0 warnings; 100% tests; real bwrap confinement E2E on Linux; NativeAOT clean.
