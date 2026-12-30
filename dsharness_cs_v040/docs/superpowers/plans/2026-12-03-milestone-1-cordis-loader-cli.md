# Milestone 1 (`Cordis.Net`, `Cordis.Net.Loader`, `Dsh.Cli`) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Implement the zero-dependency `Cordis.Net` reactive micro-kernel, `Cordis.Net.Loader` YAML patch composition & deferred expression evaluator, and `Dsh.Cli` launcher skeleton with full xUnit test coverage.

**Architecture:** `Cordis.Net` provides a deterministic fiber state machine (`PluginFiber`), atomic LIFO effects (`EffectHandle`, `EffectTransaction`), two-site service binding (`HarnessService` with `DefContext` + `AsyncLocal` `UseContext`), isolation scopes, and a 5-mode typed `EventBus`. `Cordis.Net.Loader` parses YAML patches into an inert `ConfigValue` AST, composes 4 precedence layers with whole-config replacement, and mounts fibers via `RowMountPlugin` so expressions evaluate only after `inject` dependencies become active. `Dsh.Cli` parses launcher flags, manages `$DSH_HOME/profiles/<name>`, forwards unconsumed args via `CmdlineKeys.Args`, and logs startup diagnostics on failure.

**Tech Stack:** .NET 10 (`net10.0`), C# 14 (`System.Threading.Lock`), `YamlDotNet 16.3.0`, `Microsoft.NET.Test.Sdk 17.13.0`, `xunit 2.9.3`, `xunit.runner.visualstudio 3.0.2`.

**Spec:** [docs/superpowers/specs/2026-12-03-milestone-1-cordis-loader-cli-design.md](../specs/2026-12-03-milestone-1-cordis-loader-cli-design.md)
**Architecture Decisions:** [docs/architecture-decisions.md](../../architecture-decisions.md)

## Global Constraints

- `TargetFramework`: `net10.0`, `LangVersion`: `14`, `Nullable`: `enable`, `ImplicitUsings`: `enable`, `TreatWarningsAsErrors`: `true`.
- `Cordis.Net` must have zero NuGet package dependencies.
- `Cordis.Net.Loader` uses `YamlDotNet` version `16.3.0`.
- Test projects use `Microsoft.NET.Test.Sdk` (`17.13.0`), `xunit` (`2.9.3`), `xunit.runner.visualstudio` (`3.0.2`).
- Patch operations replace the target row's complete `Config` (never deep-merge).
- YAML expressions are never evaluated during parsing or `--dump-config`, and are rejected in `id`, `name`, and `inject`.
- All changes must compile cleanly with zero warnings under `TreatWarningsAsErrors=true`.

## Review Focus

- `PluginFiber` failure recovery: A plugin that throws in `ApplyAsync` must unwind its partial effects, transition to `FiberState.Failed` (not stay stuck in `Unloading`), latch `_error`, and recover to `FiberState.Active` when `UpdateAsync(newConfig)` succeeds. (Tested in Task 3)
- `EventBus.WaterfallAsync` single-shot `next()` and veto: Calling `next()` twice throws `CordisException(CordisErrorCode.NextCalledMultipleTimes)` and omitting `next()` vetoes inner handlers. (Tested in Task 2)
- `YamlPatchParser` non-finite scalars & structural tag guards: Unquoted `NaN` / `Infinity` / `-Infinity` must parse as `ConfigString` rather than `ConfigNumber`, and expression tags in `id`, `name`, or `inject` must throw `FormatException`. (Tested in Task 4)
- `CordisLoader.AwaitAndAuditAsync` transitive activation & failure diagnostics: Multi-hop `inject` chains (`C -> B -> A`) settle cleanly regardless of mount order, and a failing fiber produces `StartupException` listing both failed and still-pending fibers. (Tested in Task 6)
- `CliArgs` and `ProfileStore` boundary conditions: Reserved `desktop` profile, missing unknown profile, `--dump-config` combined with app args, and atomic `--from-default-profile` overwrite/reset. (Tested in Task 7)

## File Structure

- Create: `.gitignore` — ignore `bin/`, `obj/`, `.vs/`, `.superpowers/`, `.worktrees/`.
- Create: `Directory.Build.props` — shared .NET 10 / C# 14 / warning-as-error settings.
- Create: `Dsh.slnx` — XML solution file registering `src/*` and `tests/*`.
- Create: `src/Cordis.Net/Cordis.Net.csproj`
- Create: `src/Cordis.Net/CordisError.cs` — `FiberState`, `CordisErrorCode`, `CordisException`.
- Create: `src/Cordis.Net/EffectScope.cs` — `EffectHandle`, `EffectTransaction`.
- Create: `src/Cordis.Net/EventBus.cs` — `IFilterCarrier`, `EventOptions`, `EventKey<TArgs>`, `EventKey<TArgs, TResult>`, `EventBus`.
- Create: `src/Cordis.Net/ServiceRegistry.cs` — `ServiceKey<T>`, `IsolationToken`, `ServiceImpl`, `ServiceStore`.
- Create: `src/Cordis.Net/PluginFiber.cs` — `IPlugin`, `DelegatePlugin`, `PluginFiber`.
- Create: `src/Cordis.Net/HarnessContext.cs` — `CordisEvents`, `HarnessContext`.
- Create: `src/Cordis.Net/HarnessService.cs` — `HarnessService`.
- Create: `tests/Cordis.Net.Tests/Cordis.Net.Tests.csproj`
- Create: `tests/Cordis.Net.Tests/CordisPrimitivesTests.cs` — tests for `EffectScope` and `EventBus`.
- Create: `tests/Cordis.Net.Tests/CordisKernelTests.cs` — tests for `PluginFiber`, `HarnessContext`, `HarnessService`, isolation, failure recovery.
- Create: `src/Cordis.Net.Loader/Cordis.Net.Loader.csproj`
- Create: `src/Cordis.Net.Loader/ConfigValue.cs` — inert AST records, `PluginRow`, `PatchOp`, `PatchLayer`, `ComposedTree`.
- Create: `src/Cordis.Net.Loader/YamlPatchParser.cs` — tag-preserving YAML patch parser.
- Create: `src/Cordis.Net.Loader/ProfileComposer.cs` — 4-layer composer and `--dump-config` renderer.
- Create: `src/Cordis.Net.Loader/ExpressionEvaluator.cs` — `IExpressionServiceReader`, `ExpressionEvalContext`, `ExpressionEvaluator`.
- Create: `src/Cordis.Net.Loader/PluginCatalog.cs` — built-in registry + collectible `AssemblyLoadContext` fallback.
- Create: `src/Cordis.Net.Loader/CordisLoader.cs` — `StartupDiagnosticsReport`, `StartupException`, `CordisLoader`, `RowMountPlugin`.
- Create: `src/Dsh.Cli/Dsh.Cli.csproj`
- Create: `src/Dsh.Cli/CmdlineService.cs` — `CmdlineService`, `CmdlineKeys`.
- Create: `src/Dsh.Cli/CliArgs.cs` — `CliMode`, `CliInvocation`, `CliArgs`.
- Create: `src/Dsh.Cli/ProfileStore.cs` — `ProfileManifest`, `ProfileStore`.
- Create: `src/Dsh.Cli/Program.cs` — launcher entrypoint and startup diagnostics logger.
- Create: `tests/Cordis.Net.Loader.Tests/Cordis.Net.Loader.Tests.csproj`
- Create: `tests/Cordis.Net.Loader.Tests/YamlPatchParserTests.cs`
- Create: `tests/Cordis.Net.Loader.Tests/LoaderTests.cs`
- Create: `tests/Cordis.Net.Loader.Tests/CliAndProfileStoreTests.cs`

---

### Task 1: Branch Setup and Solution Scaffolding

**Files:**
- Create: `.gitignore`
- Create: `Directory.Build.props`
- Create: `Dsh.slnx`
- Create: `src/Cordis.Net/Cordis.Net.csproj`
- Create: `src/Cordis.Net.Loader/Cordis.Net.Loader.csproj`
- Create: `src/Dsh.Cli/Dsh.Cli.csproj`
- Create: `tests/Cordis.Net.Tests/Cordis.Net.Tests.csproj`
- Create: `tests/Cordis.Net.Loader.Tests/Cordis.Net.Loader.Tests.csproj`

**Interfaces:**
- Produces: Compilable `.NET 10` solution `Dsh.slnx` with all 5 projects wired.

- [ ] **Step 1: Create feature branch and `.gitignore`**

Run: `git checkout -b feat/milestone-1`
Create `.gitignore` ignoring `bin/`, `obj/`, `.vs/`, `.superpowers/`, `.worktrees/`, `*.user`.

- [ ] **Step 2: Write `Directory.Build.props`, `Dsh.slnx`, and the 5 `.csproj` files**

Use the exact XML configuration from [Ideation/1.md](../../../Ideation/1.md) and [Ideation/2.md](../../../Ideation/2.md) (with `net10.0`, `LangVersion` 14, `Nullable` enable, `ImplicitUsings` enable, `TreatWarningsAsErrors` true; `YamlDotNet 16.3.0` on `Cordis.Net.Loader`; `Microsoft.NET.Test.Sdk 17.13.0`, `xunit 2.9.3`, `xunit.runner.visualstudio 3.0.2` on both test projects; `Dsh.Cli` referencing `Cordis.Net` and `Cordis.Net.Loader`; `Cordis.Net.Loader.Tests` referencing `Cordis.Net.Loader` and `Dsh.Cli`).

- [ ] **Step 3: Restore and verify solution builds empty projects**

Run: `dotnet build Dsh.slnx`
Expected: `Build succeeded.` with `0 Warning(s)` and `0 Error(s)` (note: `Dsh.Cli` requires a minimal `Program.cs` placeholder or we defer full `dotnet build` until `Program.cs` exists; create a temporary `Console.WriteLine();` or keep `Program.cs` minimal until Task 7 — actually `Dsh.Cli` is `OutputType=Exe` so an empty `return 0;` in `Program.cs` lets `dotnet build Dsh.slnx` succeed cleanly right away).

- [ ] **Step 4: Commit scaffolding and docs**

```bash
git add .gitignore Directory.Build.props Dsh.slnx src/ tests/ docs/
git commit -m "chore: scaffold Dsh.slnx .NET 10 solution and architecture docs"
```

---

### Task 2: `Cordis.Net` Foundation Primitives (`CordisError`, `EffectScope`, `EventBus`)

**Files:**
- Create: `src/Cordis.Net/CordisError.cs`
- Create: `src/Cordis.Net/EffectScope.cs`
- Create: `src/Cordis.Net/EventBus.cs`
- Test: `tests/Cordis.Net.Tests/CordisPrimitivesTests.cs`

**Interfaces:**
- Consumes: None.
- Produces:
  - `FiberState`, `CordisErrorCode`, `CordisException(CordisErrorCode code, string message)`
  - `EffectHandle` (`IAsyncDisposable`, `string Label`, `ValueTask DisposeAsync()`)
  - `EffectTransaction` (`Add(Action)`, `Add(Func<ValueTask>)`, `Add(EffectHandle)`, `internal ValueTask RollbackAsync()`)
  - `IFilterCarrier` (`bool Matches(HarnessContext listenerContext)`)
  - `EventOptions(bool Prepend = false, bool Global = false)`
  - `EventKey<TArgs>(string Name)`, `EventKey<TArgs, TResult>(string Name)`
  - `EventBus` (`Emit`, `ParallelAsync`, `SerialAsync`, `Bail`, `WaterfallAsync`, `internal EffectHandle Register(...)`)

Note: `EventBus.Register` and `IFilterCarrier` reference `HarnessContext`; include a minimal stub `HarnessContext` in Task 2 only if needed for compilation, OR define `EventBus` alongside a minimal `HarnessContext` shell that only exposes `Effect(...)` so `CordisPrimitivesTests` can compile and test `EffectHandle`, `EffectTransaction`, and `EventBus` first. Better: implement `CordisError.cs` + `EffectScope.cs` first with `CordisPrimitivesTests`, then `EventBus.cs` once `HarnessContext.Effect` exists in Task 3 — OR write `EffectScope` tests first (no dependency on `HarnessContext`), then `EventBus` + `PluginFiber` + `HarnessContext` in Task 3. Actually, `EventBus.Register` only calls `owner.Effect(...)` and `IFilterCarrier.Matches(HarnessContext)`. Creating `HarnessContext` in Task 3 and testing `EffectHandle` + `EffectTransaction` here in Task 2 keeps every test compiling cleanly with zero throwaway stubs!

Let's keep Task 2 strictly `CordisError.cs` + `EffectScope.cs` + `CordisPrimitivesTests.cs`, and put `EventBus.cs` in Task 3 (or Task 3a/3b) where `HarnessContext` exists. Let's structure cleanly:
- Task 2: `CordisError.cs` + `EffectScope.cs` (`EffectHandle` single-shot idempotency & concurrent callers awaiting same task, `EffectTransaction` LIFO rollback & `AggregateException` aggregation).
- Task 3: `ServiceRegistry.cs` + `EventBus.cs` + `PluginFiber.cs` + `HarnessContext.cs` + `HarnessService.cs` (tested by `EventBusTests.cs` and `CordisKernelTests.cs`).

Let's write Task 2 steps:

- [ ] **Step 1: Write failing tests for `EffectHandle`, `EffectTransaction`, and `CordisException` in `tests/Cordis.Net.Tests/CordisPrimitivesTests.cs`**

```csharp
using Cordis.Net;
using Xunit;

namespace Cordis.Net.Tests;

public sealed class CordisPrimitivesTests
{
    [Fact]
    public void CordisException_ExposesCodeAndMessage()
    {
        var ex = new CordisException(CordisErrorCode.MissingInjection, "missing svc");
        Assert.Equal(CordisErrorCode.MissingInjection, ex.Code);
        Assert.Equal("missing svc", ex.Message);
    }

    [Fact]
    public async Task EffectHandle_IsSingleShotAndConcurrentCallersAwaitSameRun()
    {
        var tcs = new TaskCompletionSource();
        var calls = 0;
        var handle = new EffectHandle(async () =>
        {
            Interlocked.Increment(ref calls);
            await tcs.Task;
        }, "test-effect");

        var first = handle.DisposeAsync().AsTask();
        var second = handle.DisposeAsync().AsTask();
        Assert.Equal(1, calls);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);

        tcs.SetResult();
        await Task.WhenAll(first, second);
        await handle.DisposeAsync();
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task EffectTransaction_RollsBackInLifoOrderAndAggregatesErrors()
    {
        var log = new List<string>();
        var tx = new EffectTransaction();
        tx.Add(() => log.Add("first"));
        tx.Add(() => throw new InvalidOperationException("boom-2"));
        tx.Add(async () => { await Task.Yield(); log.Add("third"); });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await tx.RollbackAsync());
        Assert.Equal("boom-2", ex.Message);
        Assert.Equal(["third", "first"], log);

        // Multiple errors throw AggregateException
        var tx2 = new EffectTransaction();
        tx2.Add(() => throw new InvalidOperationException("e1"));
        tx2.Add(() => throw new ArgumentException("e2"));
        var agg = await Assert.ThrowsAsync<AggregateException>(async () => await tx2.RollbackAsync());
        Assert.Equal(2, agg.InnerExceptions.Count);
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests/Cordis.Net.Tests/Cordis.Net.Tests.csproj`
Expected: FAIL to compile (`CordisException`, `EffectHandle`, `EffectTransaction` not found).

- [ ] **Step 3: Implement `CordisError.cs` and `EffectScope.cs` in `src/Cordis.Net/`**

Implement `FiberState`, `CordisErrorCode`, `CordisException`, `EffectHandle` (internal constructor, `InternalsVisibleTo("Cordis.Net.Tests")` in `Cordis.Net.csproj` or `AssemblyInfo` so tests can verify `EffectHandle` and `EffectTransaction.RollbackAsync` directly), and `EffectTransaction`.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test tests/Cordis.Net.Tests/Cordis.Net.Tests.csproj`
Expected: PASS (`3 passed, 0 failed`).

- [ ] **Step 5: Commit Task 2**

```bash
git add src/Cordis.Net/ tests/Cordis.Net.Tests/
git commit -m "feat(cordis): add error types and atomic LIFO effect scopes"
```

---

### Task 3: `Cordis.Net` Reactive Kernel & EventBus (`ServiceRegistry`, `EventBus`, `PluginFiber`, `HarnessContext`, `HarnessService`)

**Files:**
- Create: `src/Cordis.Net/ServiceRegistry.cs`
- Create: `src/Cordis.Net/EventBus.cs`
- Create: `src/Cordis.Net/PluginFiber.cs`
- Create: `src/Cordis.Net/HarnessContext.cs`
- Create: `src/Cordis.Net/HarnessService.cs`
- Test: `tests/Cordis.Net.Tests/EventBusTests.cs`
- Test: `tests/Cordis.Net.Tests/CordisKernelTests.cs`

**Interfaces:**
- Consumes: `FiberState`, `CordisErrorCode`, `CordisException`, `EffectHandle`, `EffectTransaction`.
- Produces:
  - `ServiceKey<T>(string Name) where T : class`
  - `IsolationToken(string name)`
  - `IFilterCarrier`, `EventOptions`, `EventKey<TArgs>`, `EventKey<TArgs, TResult>`, `EventBus`
  - `IPlugin`, `DelegatePlugin`, `PluginFiber`
  - `CordisEvents`, `HarnessContext`
  - `HarnessService`

- [ ] **Step 1: Write failing tests in `tests/Cordis.Net.Tests/EventBusTests.cs` and `tests/Cordis.Net.Tests/CordisKernelTests.cs`**

Include all 4 kernel tests from `Ideation/1.md` (`ReactiveLifecycle_PendingToActiveAndReloadOnProviderSwap`, `DependencyOrderedTeardown_DependentCleansUpWhileProviderStillAlive`, `TwoSiteContext_ServiceUsesDefContextForDepsAndUseContextForEffects`, `EventBus_WaterfallShortCircuitAndFilterCarrier`) plus Review Focus tests:
- `EventBus_WaterfallThrowsIfNextCalledMultipleTimes`: asserts `CordisException` with `CordisErrorCode.NextCalledMultipleTimes`.
- `EventBus_EmitParallelSerialBailBehavior`: verifies error containment in `Emit`, `AggregateException` in `ParallelAsync`, short-circuit on non-null/non-false in `SerialAsync` and `Bail`, and `Prepend` ordering.
- `PluginFiber_FailurePreservesFailedStateRollsBackEffectsAndRecoversOnUpdate`: verifies a failing plugin ends in `FiberState.Failed` (not `Unloading`), rolls back effects registered before throwing, throws stored exception from `AwaitAsync()`, and transitions to `FiberState.Active` after `UpdateAsync(newConfig)` fixes it.
- `IsolationScope_SeparatesServiceRegistrationsAndStrictInjection`: verifies `HarnessContext.Isolate` keeps two providers of the same `ServiceKey<T>` isolated and accessing an undeclared service throws `CordisException(CordisErrorCode.MissingInjection)`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/Cordis.Net.Tests/Cordis.Net.Tests.csproj`
Expected: FAIL to compile (`HarnessContext`, `EventBus`, `PluginFiber`, etc. missing).

- [ ] **Step 3: Implement `ServiceRegistry.cs`, `EventBus.cs`, `PluginFiber.cs`, `HarnessContext.cs`, `HarnessService.cs`**

Implement per `Ideation/1.md`, applying ADR-005 in `PluginFiber.UnloadAsync(bool keepFailedState = false)`:
- Transition to `FiberState.Unloading` during dependent drainage & LIFO cleanup.
- After releasing `Committed` dependencies, if `keepFailedState` is `true`, set `SetState(FiberState.Failed)` instead of leaving `State` at `FiberState.Unloading`.
- Ensure `PluginFiber.AwaitAsync` throws `_error` after inertia completes if `_error is not null`.

- [ ] **Step 4: Run tests to verify all pass**

Run: `dotnet test tests/Cordis.Net.Tests/Cordis.Net.Tests.csproj`
Expected: PASS (all tests in `CordisPrimitivesTests`, `EventBusTests`, `CordisKernelTests` green, `0` warnings).

- [ ] **Step 5: Commit Task 3**

```bash
git add src/Cordis.Net/ tests/Cordis.Net.Tests/
git commit -m "feat(cordis): implement reactive PluginFiber, HarnessContext, EventBus, and two-site HarnessService"
```

---

### Task 4: `Cordis.Net.Loader` Inert AST & YAML Patch Parser (`ConfigValue`, `YamlPatchParser`)

**Files:**
- Create: `src/Cordis.Net.Loader/ConfigValue.cs`
- Create: `src/Cordis.Net.Loader/YamlPatchParser.cs`
- Test: `tests/Cordis.Net.Loader.Tests/YamlPatchParserTests.cs`

**Interfaces:**
- Consumes: `YamlDotNet.RepresentationModel`.
- Produces:
  - `ConfigValue` hierarchy (`ConfigNull`, `ConfigBool`, `ConfigNumber`, `ConfigString`, `ConfigList`, `ConfigMap`, `ConfigExpression`)
  - `PluginRow`, `PatchOp`, `PatchLayer`, `ComposedTree`
  - `YamlPatchParser.Parse(string yamlText, string sourceLabel) -> IReadOnlyList<PatchOp>`

- [ ] **Step 1: Write failing tests in `tests/Cordis.Net.Loader.Tests/YamlPatchParserTests.cs`**

Cover:
- Parsing `insert` rows and targeted patch ops (`id`, `name`, `inject`, `disabled`, `config`).
- Preserving expression tags (`!env`, `!path`, `!platform`, `!cwd`, `!ctx`, `!expr`, `!!js`) as inert `ConfigExpression` without evaluating them.
- Rejecting expression tags inside `id`, `name`, and `inject` with `FormatException`.
- Rejecting non-boolean/non-null/non-expression values in `disabled` with `FormatException`.
- Parsing unquoted `NaN`, `Infinity`, `-Infinity` as `ConfigString` (not `ConfigNumber`), and quoted `"123"` / `"true"` as `ConfigString`.
- Returning empty list for blank/whitespace YAML.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test tests/Cordis.Net.Loader.Tests/Cordis.Net.Loader.Tests.csproj`
Expected: FAIL to compile (`ConfigValue`, `YamlPatchParser` missing).

- [ ] **Step 3: Implement `ConfigValue.cs` and `YamlPatchParser.cs`**

Follow `Ideation/2.md`, adding the ADR-004 guard: `double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n)` so non-finite floats remain `ConfigString`.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test tests/Cordis.Net.Loader.Tests/Cordis.Net.Loader.Tests.csproj`
Expected: PASS.

- [ ] **Step 5: Commit Task 4**

```bash
git add src/Cordis.Net.Loader/ConfigValue.cs src/Cordis.Net.Loader/YamlPatchParser.cs tests/Cordis.Net.Loader.Tests/YamlPatchParserTests.cs
git commit -m "feat(loader): add inert ConfigValue AST and tag-preserving YamlPatchParser"
```

---

### Task 5: `Cordis.Net.Loader` Profile Composer & `--dump-config` Renderer (`ProfileComposer`)

**Files:**
- Create: `src/Cordis.Net.Loader/ProfileComposer.cs`
- Test: `tests/Cordis.Net.Loader.Tests/LoaderTests.cs` (composer & render dump tests)

**Interfaces:**
- Consumes: `ConfigValue`, `PluginRow`, `PatchOp`, `PatchLayer`, `ComposedTree`.
- Produces:
  - `ProfileComposer.Compose(IEnumerable<PatchLayer> layers) -> ComposedTree`
  - `ProfileComposer.RenderDump(ComposedTree tree, string profileName, bool defaultOnly) -> string`

- [ ] **Step 1: Write failing tests in `tests/Cordis.Net.Loader.Tests/LoaderTests.cs`**

Include `ProfileComposer_ReplacesWholeConfigAndTracksProvenance`, `RenderDump_KeepsExpressionsUnevaluatedAndPrintsSourceComments`, plus a test verifying an empty `ComposedTree` renders `[]` and a non-insert patch missing `id` records a warning.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/Cordis.Net.Loader.Tests/Cordis.Net.Loader.Tests.csproj`
Expected: FAIL to compile (`ProfileComposer` missing).

- [ ] **Step 3: Implement `ProfileComposer.cs`**

Implement `Compose` and `RenderDump` per `Ideation/2.md` §2.3 (whole-config replacement, provenance tracking, warning emission, unevaluated expression rendering). Also ensure `WriteValue` handles nested `ConfigList` items that are themselves `ConfigList` cleanly without dropping nesting.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test tests/Cordis.Net.Loader.Tests/Cordis.Net.Loader.Tests.csproj`
Expected: PASS.

- [ ] **Step 5: Commit Task 5**

```bash
git add src/Cordis.Net.Loader/ProfileComposer.cs tests/Cordis.Net.Loader.Tests/LoaderTests.cs
git commit -m "feat(loader): add ProfileComposer with whole-config replacement and provenance dump"
```

---

### Task 6: `Cordis.Net.Loader` Expression Evaluator, Catalog & Tree Loader (`ExpressionEvaluator`, `PluginCatalog`, `CordisLoader`)

**Files:**
- Create: `src/Cordis.Net.Loader/ExpressionEvaluator.cs`
- Create: `src/Cordis.Net.Loader/PluginCatalog.cs`
- Create: `src/Cordis.Net.Loader/CordisLoader.cs`
- Modify: `tests/Cordis.Net.Loader.Tests/LoaderTests.cs`

**Interfaces:**
- Consumes: `Cordis.Net` (`HarnessContext`, `PluginFiber`, `IPlugin`, `ServiceKey<T>`, `CordisException`), `ConfigValue`, `PluginRow`, `ComposedTree`.
- Produces:
  - `IExpressionServiceReader`
  - `ExpressionEvalContext(string DshHome, string WorkingDirectory, IReadOnlyDictionary<string, string> Environment, Func<string, object?> ResolveService)`
  - `ExpressionEvaluator.EvaluateValue(ConfigValue?, ExpressionEvalContext)`, `EvaluateDisabled(ConfigValue?, ExpressionEvalContext)`, `EvaluateExpression(ConfigExpression, ExpressionEvalContext)`
  - `PluginCatalog` (`Register`, `Register<TPlugin>`, `Resolve`)
  - `StartupDiagnosticsReport`, `StartupException`, `CordisLoader` (`ServiceKey`, `MountTree`, `AwaitAndAuditAsync`)

- [ ] **Step 1: Write failing tests in `tests/Cordis.Net.Loader.Tests/LoaderTests.cs`**

Include `CordisLoader_WaitsForInjectedServiceBeforeEvaluatingExpressions` plus Review Focus tests:
- `ExpressionEvaluator_SupportsEnvPathPlatformCwdCtxAndJsFallbacks`: verifies `!env`, `!path`, `!platform`, `!cwd`, `!ctx`, and `!!js` (`Number(process.env.X ?? 1000000)`, `process.platform === ...`, `!==`, `||`).
- `CordisLoader_SkipsStaticDisabledAndResolvesTransitiveChains`: verifies `disabled: true` never creates/resolves a fiber, and a 3-hop chain (`row-c` -> `row-b` -> `row-a` mounted in reverse order) converges to `Active`.
- `CordisLoader_ThrowsStartupExceptionWithFailedAndPendingDiagnostics`: verifies a throwing plugin + a blocked consumer produces `StartupException` with both in `Report.Failed` and `Report.Pending`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/Cordis.Net.Loader.Tests/Cordis.Net.Loader.Tests.csproj`
Expected: FAIL to compile (`ExpressionEvaluator`, `PluginCatalog`, `CordisLoader` missing).

- [ ] **Step 3: Implement `ExpressionEvaluator.cs`, `PluginCatalog.cs`, `CordisLoader.cs`**

Implement per `Ideation/2.md` §2.4–2.5, applying ADR-006 in `CordisLoader.AwaitAndAuditAsync`:
- Loop until a pass visits all fibers with none in `Loading`/`Unloading` and the fiber count / state snapshot did not change during the pass.
- Note: When `RowMountPlugin` mounts `inner` via `ctx.Plugin(inner, resolvedConfig)`, wait for `childFiber.AwaitAsync()`; if `inner` throws, `childFiber.AwaitAsync()` rethrows so `RowMountPlugin` is recorded in `Failed` cleanly.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test tests/Cordis.Net.Loader.Tests/Cordis.Net.Loader.Tests.csproj`
Expected: PASS.

- [ ] **Step 5: Commit Task 6**

```bash
git add src/Cordis.Net.Loader/ tests/Cordis.Net.Loader.Tests/LoaderTests.cs
git commit -m "feat(loader): add ExpressionEvaluator, PluginCatalog, and CordisLoader"
```

---

### Task 7: `Dsh.Cli` Launcher, Profile Store & CLI Verification (`CmdlineService`, `CliArgs`, `ProfileStore`, `Program`)

**Files:**
- Create: `src/Dsh.Cli/CmdlineService.cs`
- Create: `src/Dsh.Cli/CliArgs.cs`
- Create: `src/Dsh.Cli/ProfileStore.cs`
- Create: `src/Dsh.Cli/Program.cs`
- Create: `tests/Cordis.Net.Loader.Tests/CliAndProfileStoreTests.cs`
- Modify: `tests/Cordis.Net.Loader.Tests/LoaderTests.cs` (add `ProfileStore_PrecedenceOrder_BundleThenProfileThenHomeThenCliPatch`)

**Interfaces:**
- Consumes: `Cordis.Net`, `Cordis.Net.Loader`.
- Produces:
  - `CmdlineService(IReadOnlyList<string> args, Action<int> requestExit)`, `CmdlineKeys.Args`
  - `CliMode`, `CliInvocation`, `CliArgs.Parse(string[] argv)`
  - `ProfileManifest`, `ProfileStore` (`ShippedTemplates`, `ResolveDshHome`, `InitializeFromDefault`, `CollectLayers`)
  - `dsh` executable entrypoint (`Program.cs`)

- [ ] **Step 1: Write failing tests in `CliAndProfileStoreTests.cs` and `LoaderTests.cs`**

Cover:
- `ProfileStore_PrecedenceOrder_BundleThenProfileThenHomeThenCliPatch` (from `Ideation/2.md`).
- `CliArgs_ParsesShorthandProfileFlagsAndDoubleDashAppArgs`
- `CliArgs_RejectsMissingProfileReservedDesktopAndDumpConfigWithAppArgs`
- `ProfileStore_FromDefaultProfileAtomicallyReplacesExistingCustomProfile`
- `ProfileStore_ThrowsForUnknownNonTemplateProfile`
- `CmdlineService_ForwardsExitCodeCallback`

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test tests/Cordis.Net.Loader.Tests/Cordis.Net.Loader.Tests.csproj`
Expected: FAIL to compile (`CliArgs`, `ProfileStore`, `CmdlineService` missing).

- [ ] **Step 3: Implement `CmdlineService.cs`, `CliArgs.cs`, `ProfileStore.cs`, and `Program.cs`**

Follow `Ideation/2.md` §3.1–3.4 cleanly, ensuring `Program.cs` uses top-level statements returning `int` exit code (`0` on `--dump-config` / clean exit, `1` on argument or startup error).

- [ ] **Step 4: Run full test suite & CLI `--dump-config` smoke check**

Run:
- `dotnet test Dsh.slnx`
- `DSH_HOME=/tmp/dsh-smoke-test dotnet run --project src/Dsh.Cli -- sdk-minimal --dump-default-config` (clean up `/tmp/dsh-smoke-test` afterwards)
Expected: All tests pass with `0` warnings; `--dump-default-config` exits `0` and prints `# source: dsh-sdk-minimal` with unevaluated `!env` / `!platform` tags.

- [ ] **Step 5: Commit Task 7 and update `docs/architecture-decisions.md`**

Update Milestone 1 status in `docs/architecture-decisions.md` (plus any rulings made during implementation).

```bash
git add src/Dsh.Cli/ tests/Cordis.Net.Loader.Tests/ docs/architecture-decisions.md
git commit -m "feat(cli): implement Dsh.Cli launcher, ProfileStore, and end-to-end tests"
```
