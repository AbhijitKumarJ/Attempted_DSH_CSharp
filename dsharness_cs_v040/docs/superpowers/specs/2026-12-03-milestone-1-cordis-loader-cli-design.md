# Milestone 1 Design: `Cordis.Net`, `Cordis.Net.Loader`, and `Dsh.Cli`

**Date:** 2026-12-03
**Status:** Approved
**Source Specifications:** [Ideation/1.md](../../../Ideation/1.md), [Ideation/2.md](../../../Ideation/2.md)
**Architecture Log:** [docs/architecture-decisions.md](../../architecture-decisions.md)

## Intent & Why

Establish the foundational reactive runtime (`Cordis.Net`), YAML patch composition & deferred-expression loader (`Cordis.Net.Loader`), and CLI launcher skeleton (`Dsh.Cli`) in C# 14 / .NET 10 so that Milestones 2–4 (Scope, Session, Tools, LLM, Persistence, SDK) can mount onto a verified, hot-swappable plugin kernel.

## Goals, Non-Goals & Anti-Goals

- **Goals:**
  - Zero-dependency `Cordis.Net` micro-kernel implementing `HarnessContext`, `PluginFiber`, `EffectHandle`, `EffectTransaction`, `ServiceKey<T>`, `IsolationToken`, `EventBus` (5 dispatch modes + `IFilterCarrier`), and `HarnessService` (`DefContext` vs `UseContext`).
  - `Cordis.Net.Loader` implementing inert `ConfigValue` AST, `YamlPatchParser` (via `YamlDotNet 16.3.0`), `ProfileComposer` (4-layer precedence, whole-config replacement, provenance `--dump-config`), `ExpressionEvaluator` (`!env`, `!path`, `!platform`, `!cwd`, `!ctx`, `!expr`, `!!js`), `PluginCatalog`, and `CordisLoader` (`RowMountPlugin` deferred evaluation + quiescence audit).
  - `Dsh.Cli` (`dsh` binary) implementing `CliArgs`, `ProfileStore` (shipped templates + atomic `--from-default-profile`), `CmdlineService` (`cmdlineArgs` handoff), and `Program.cs` (boot, `Ctrl+C`/shutdown disposal, startup failure diagnostics log).
  - Comprehensive xUnit test coverage across kernel invariants, loader composition/evaluation, CLI parsing/store, and edge cases identified during spec review.
- **Non-Goals (Milestone 1):**
  - Implementing `@dsh/*` domain plugins (`@dsh/system-prompt`, `@dsh/tool-bash`, etc.) — deferred to Milestone 2+.
  - Roslyn source generator for `HarnessService` wrappers (using `AsyncLocal` per ADR-002; source generator remains a future NativeAOT enhancement).
  - File-watching HMR (`Dsh.Hmr`) — deferred until after Milestone 1 or later.
- **Anti-Goals:**
  - Using `Microsoft.Extensions.DependencyInjection` as the plugin container.
  - Deep-merging plugin `config` maps during YAML patching (violates `dsh` whole-config replacement invariant).
  - Evaluating `!env` / `!ctx` expressions during parsing or `--dump-config`.

## Constraints

- Target framework: `.NET 10` (`net10.0`), `LangVersion` 14, `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`.
- `Cordis.Net` must have zero NuGet dependencies.
- `Cordis.Net.Loader` uses `YamlDotNet` (`16.3.0`).
- Tests use `Microsoft.NET.Test.Sdk` (`17.13.0`), `xunit` (`2.9.3`), `xunit.runner.visualstudio` (`3.0.2`).

## Approaches Considered

1. **Standard `Microsoft.Extensions.DependencyInjection` + `IHostedService`:** Rejected because MS DI is immutable after build and lacks `Pending` reactive mounting, dependency-ordered teardown, and reversible effect scopes.
2. **`Cordis.Net` with Roslyn Source Generator upfront:** Deferred; adds build-time complexity before Milestone 1 kernel semantics are exercised.
3. **`Cordis.Net` with `HarnessService` `AsyncLocal` binding + repo-root `Dsh.slnx` (Selected):** Matches `Ideation/1.md` and `Ideation/2.md` cleanly, keeps the codebase minimal and idiomatic, and preserves the upgrade seam to source-generated facades later.

## Approved Design & Spec Fixes

- **Solution Layout (ADR-003):** Place `Dsh.slnx`, `Directory.Build.props`, `src/{Cordis.Net,Cordis.Net.Loader,Dsh.Cli}`, `tests/{Cordis.Net.Tests,Cordis.Net.Loader.Tests}`, and `docs/` at repository root.
- **Spec Fix 1 (ADR-005):** In `PluginFiber.UnloadAsync(bool keepFailedState = false)`, restore `FiberState.Failed` after cleanup completes when `keepFailedState` is `true` instead of leaving the fiber in `FiberState.Unloading`.
- **Spec Fix 2 (ADR-006):** In `CordisLoader.AwaitAndAuditAsync()`, loop until an entire pass completes with no fibers in `Loading`/`Unloading` and no newly added/transitioned fibers.
- **Spec Fix 3 (ADR-004):** In `YamlPatchParser.ParseValue`, ensure `double.TryParse` only creates `ConfigNumber` when `double.IsFinite(n)` so unquoted `NaN`/`Infinity` remain `ConfigString`.
