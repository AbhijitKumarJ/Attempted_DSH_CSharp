# Milestone 4 Design: Stdio JSON-RPC 2.0 SDK Stack (`Protocol`, `Server`, `Client`)

**Date:** 2026-12-06
**Status:** Approved
**Source Specification:** [Ideation/8.md](../../../Ideation/8.md)
**Architecture Log:** [docs/architecture-decisions.md](../../architecture-decisions.md) (`ADR-019`)

## Intent & Why

Implement the full bidirectional NDJSON JSON-RPC 2.0 SDK protocol stack so external hosts (and C# / Python SDK callers) can initialize, prompt, query, resume crash-repaired sessions, inspect/update working directories, answer interactive approval/user-question requests, observe filtered session trees, and tear down child runtimes cleanly.

## Goals, Non-Goals & Anti-Goals

- **Goals:**
  - Implement `Dsh.Sdk.Protocol` (`ProtocolTypes.cs`, `JsonRpcLineTransport.cs`) using .NET 10 `System.IO.Pipelines` with zero Cordis dependencies.
  - Implement `Dsh.Sdk.Server` (`SdkServerContracts.cs`, `SdkUserQuestionBridge.cs`, `HarnessSdkJsonRpcServer.cs`, `SdkJsonRpcServerPlugin.cs`) with optional Cordis seam bridging (`workingDirectory`, `approval/request`, `user-questions/request`, `subagent/end`, `sdkSessionActivation`), strict pre-initialize gating, crash repair on `session/resume`, and ordered memoized shutdown.
  - Implement `Dsh.Sdk.Client` (`ClientTypes.cs`, `ProcessTeardownLadder.cs`, `HarnessClient.cs`, `DeepSeekHarness.cs`) with zero Cordis dependency, client-side `subagent.started` session-tree subscriptions, 3-step OS teardown (`stdin` EOF -> POSIX `SIGTERM` -> `Process.Kill(true)`), and retry-safe lazy initialization.
  - Cover all transport, server, client, and end-to-end duplex `Pipe` + child-process teardown scenarios in `tests/Dsh.Milestone4.Tests`.
- **Non-Goals (Milestone 4):**
  - Wiring standalone CLI bundle plugins (`@dsh/tool-bash`, `workingDirectory` provider, `sdk-jsonrpc-server`) into `Dsh.Cli` — deferred to post-Milestone 4 CLI integration.
  - NativeAOT `JsonSerializerContext` source generation across all wire/session DTOs — deferred.
- **Anti-Goals:**
  - Disposing or completing `PipeWriter` before the `shutdown` JSON-RPC response frame has been written.
  - Leaking `.lock` write handles when `session/prompt`, `session/resume`, or `initialize` fails mid-setup.
  - Retrying `DeepSeekHarness.StartAsync` while cleanup from a failed handshake is still in progress.

## Spec Fixes Incorporated into Design (`ADR-019`)

1. **`Dsh.Sdk.Client.csproj` `[LibraryImport]`:** Enable `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` for `LibraryImport("libc", EntryPoint = "kill")` source generation.
2. **Cordis API alignment:** Subscribe via `HarnessContext.On(..., new EventOptions(Global: true))`, mount plugins via `ctx.Plugin(...).AwaitAsync()`, and pass `"interrupted"` (`string`) to `SessionRepair.OpenTurnClosers`.
3. **Deterministic shutdown ordering & memoized close:** Add `OnResponseSent` + single-flight `CloseAsync` on `JsonRpcLineTransport` so `SdkJsonRpcServerPlugin` runs `DisposeAndExitAsync()` *after* writing the `shutdown` response (plus idempotent `transport.OnClosed` EOF handling).
4. **Error cleanup & `-32602` validation:** Dispose partially created `ISessionHandle` / `AgentHandle` / `_fallbackLlmFiber` on error, validate malformed `ContentBlock` JSON as `-32602` (not `-32603`), validate non-empty `SessionId` on `wait`/`cwd` requests, avoid double-disposing `qCts`, and reset `DeepSeekHarness._initializedTask` atomically with `_client` swap.
