# Milestone 4 (SDK Protocol, Server & Client) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task.

**Goal:** Implement `Dsh.Sdk.Protocol`, `Dsh.Sdk.Server`, `Dsh.Sdk.Client`, and `Dsh.Milestone4.Tests` matching `Ideation/8.md` and `ADR-019`.

**Spec:** [docs/superpowers/specs/2026-12-06-milestone-4-sdk-protocol-server-client-design.md](../specs/2026-12-06-milestone-4-sdk-protocol-server-client-design.md)
**Architecture Decisions:** [docs/architecture-decisions.md](../../architecture-decisions.md) (`ADR-019`)
**Source Blueprint:** [Ideation/8.md](../../../Ideation/8.md)

## Global Constraints
- Inherit `Directory.Build.props` (`net10.0`, `LangVersion` 14, `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`).
- Zero new external NuGet packages in `src/` projects (`Dsh.Sdk.Protocol` depends only on `Dsh.Core.Session` & `Dsh.Llm.Core`; `Dsh.Sdk.Client` has zero Cordis dependency; `Dsh.Sdk.Client.csproj` sets `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` strictly for `[LibraryImport("libc")]`).
- Test projects use `Microsoft.NET.Test.Sdk` (`17.13.0`), `xunit` (`2.9.3`), `xunit.runner.visualstudio` (`3.0.2`).
- Use `HarnessContext.On(..., new EventOptions(Global: true))`, `ctx.Plugin(...).AwaitAsync()`, and `SessionRepair.OpenTurnClosers(events, "interrupted")`.
- All tests run with `--no-restore --blame-hang-timeout 10s` after Task 1 package restore and must pass with `0` warnings.

## Review Focus
- **Deterministic `shutdown` response ordering & idempotent close:** `JsonRpcLineTransport.OnResponseSent` triggers `SdkJsonRpcServerPlugin.DisposeAndExitAsync()` *after* writing the `shutdown` response frame, and `JsonRpcLineTransport.CloseAsync` is single-flight (`Task` memoized) without double-disposing `_lifetimeCts`.
- **Resource & lock safety on failed setup:** `CreateSessionInternalAsync` disposes opened `ISessionHandle` / `AgentHandle` on failure, `HandleInitializeAsync` disposes `_fallbackLlmFiber` if `PrepareCallAsync` fails after mounting it, and `GetOrCreateSessionAsync` rejects shutdown races.
- **Client retry & cancellation separation:** `DeepSeekHarness.InitializeInternalAsync` resets `_initializedTask = null` atomically alongside `_client = _clientFactory()` after closing the failed client; `HarnessClient.HandleServerRequestAsync` owns `qCts` disposal cleanly without races against `PerformCloseAsync`.

---

### Task 1: Solution Scaffolding & `Dsh.Sdk.Protocol` (`ProtocolTypes`, `JsonRpcLineTransport`)
- Modify `Dsh.slnx` to add `src/Dsh.Sdk.Protocol`, `src/Dsh.Sdk.Server`, `src/Dsh.Sdk.Client`, and `tests/Dsh.Milestone4.Tests`.
- Create `.csproj` scaffolds (`AllowUnsafeBlocks=true` on `Dsh.Sdk.Client.csproj`), restore solution (`dotnet restore Dsh.slnx` / initial build).
- Follow TDD: write `tests/Dsh.Milestone4.Tests/ProtocolTransportTests.cs`, verify RED, then implement `src/Dsh.Sdk.Protocol/ProtocolTypes.cs` and `src/Dsh.Sdk.Protocol/JsonRpcLineTransport.cs` (single-flight `CloseAsync`, `OnResponseSent` callback, `" \t\r"u8` line trim, concurrent request dispatch, immediate abort removal, `FlushAsync()`), verify GREEN (`dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s`, 0 warnings), commit.

### Task 2: `Dsh.Sdk.Server` (`SdkServerContracts`, `SdkUserQuestionBridge`, `HarnessSdkJsonRpcServer`, `SdkJsonRpcServerPlugin`)
- Follow TDD: write `tests/Dsh.Milestone4.Tests/SdkServerTests.cs` covering initialize gating, fallback DeepSeek adapter mount & failure cleanup, prompt/query/wait/cwd validation (`-32602` on bad blocks / blank sessionIds), persisted resume with `OpenTurnClosers(..., "interrupted")` + leak-free error recovery, approval & user-question bidirectional bridges, locality-guarded `subagent.finished`, and `shutdown` response before `DisposeAndExitAsync`.
- Verify RED, implement `src/Dsh.Sdk.Server/*.cs` per `Ideation/8.md` §3 + `ADR-019` fixes, verify GREEN (0 warnings), commit.

### Task 3: `Dsh.Sdk.Client` (`ClientTypes`, `ProcessTeardownLadder`, `HarnessClient`, `DeepSeekHarness`)
- Follow TDD: write `tests/Dsh.Milestone4.Tests/SdkClientTests.cs` covering `ProcessTeardownLadder`, `RequestTimeoutError` vs caller cancel, `TransportClosedError` on closed/broken pipe, `SubscribeSessionTree` descendant filtering across `subagent.started`, `DeepSeekHarness` lazy `StartAsync` failed-init cleanup + retry safety (concurrent `StartAsync`), and `HarnessSession.RunAsync`.
- Verify RED, implement `src/Dsh.Sdk.Client/*.cs` per `Ideation/8.md` §4 + `ADR-019` fixes, verify GREEN (0 warnings), commit.

### Task 4: End-to-End Integration Suite (`Milestone4Tests.cs`) & Docs Verification
- Implement end-to-end duplex `Pipe` integration tests + real child-process teardown escalation test + `stdin` EOF cooperative exit test in `tests/Dsh.Milestone4.Tests/Milestone4Tests.cs` (per `Ideation/8.md` §5 with `Plugin().AwaitAsync()`, `OpenTurnClosers(..., "interrupted")`, and real `DeepSeekHarness.RunAsync` usage instead of unused locals).
- Verify GREEN (`dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s`, 0 warnings), update `docs/architecture-decisions.md` Milestone 4 completion counts strictly from observed output, and commit.
