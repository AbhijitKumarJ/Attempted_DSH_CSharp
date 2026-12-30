# Milestone 19 Design: ACP MCP Binder (`Ideation/19.md`)

**Date:** 2026-12-14
**Branch:** `feat/acp-mcp-binder` (from `main` @ `a01f639`)

## Goal

Add an `AcpMcpBinder` under `Dsh.Acp.Server` that connects per-session ACP v1 `stdio` and Streamable `http` MCP declarations during `session/new` / `session/resume`, registers discovered tools/instructions/resources only on the session's `agentCtx`, and unwinds everything deterministically on `session/close`, partial startup failure, or server shutdown. Verify with declaration-validation, in-memory stdio, Streamable HTTP, rollback, and end-to-end bridge tests.

## Verified Adjustments Against the Current Codebase

1. `IAcpMcpBinder` and `AcpAppKeys.McpBinder` already exist in `AcpServerProtocol.cs` with the exact `BindAsync(string, HarnessContext, IReadOnlyList<JsonElement>, CancellationToken)` signature; `AcpServerBridge.OpenSessionAsync` already calls it and disposes the returned binding on failure, close, and shutdown. No bridge change required.
2. `AcpRpcException(int Code, string Message, Exception? inner)` exists; the parser uses it for `-32602` validation failures.
3. Cordis: `IPlugin` has `Name`, `Inject`, `ApplyAsync`; mounting is `ctx.Plugin(...).AwaitAsync()` (no `ctx.PluginAsync`); `HarnessContext` is not `IAsyncDisposable` — tests own `ctx.Fiber`.
4. Catalog uses `Register<T>(name)`, not `Add<T>`; plugin name is `@deepseek-ai/dsh-acp-mcp-binder`.
5. `LosslessJson` exposes `SerializeToElement`, `SerializeToUtf8Bytes`, `Deserialize<T>`, `RegisterResolver`; there is no string-returning `Serialize` — frame with `Encoding.UTF8.GetString(LosslessJson.SerializeToUtf8Bytes(value))`.
6. `ContentBlock`/`TextBlock`/`ImageBlock` live in `Dsh.Llm.Core`; `ImageBlock(AttachmentId, MediaType, Offloaded = false)`.
7. `ProcessScrubber.BuildScrubbedEnvironment`/`ResolveExecutable`, `ExternalProcessTeardown.DisposeProcessAsync` and `DiagnosticSanitizer.Sanitize` live in `Dsh.Subagent.External`; add that project reference (no cycle).
8. Source-gen context `McpJsonContext` mirrors `AcpServerJsonContext` with a scoped `#pragma warning disable CA2255` around `[ModuleInitializer]`.
9. Test helpers use `new CreateSessionOptions(cwd)`, `ctx.Plugin(...).AwaitAsync()`, `AgentHandle(agent, () => ValueTask.CompletedTask)`.
10. `AcpNewSessionRequest(Cwd, McpServers)` and `AcpResumeSessionRequest(SessionId, Cwd, McpServers)` already carry declaration arrays.

## Invariants

- Fail-closed validation before any process/socket opens: reject `sse`, duplicate names, non-HTTP(S) URLs, relative commands with separators, and more than `MaxServersPerSession` declarations.
- Atomic startup + rollback: connect + `initialize` → `notifications/initialized` → initial `tools/list` before returning; any failure/cancellation unwinds every opened client LIFO.
- Isolated scope: tools, instructions and resource providers attach only to `agentCtx` via `McpSeamKeys`; disposal removes them; `notifications/tools/list_changed` fetches first and retains prior generation on failure.
- Environment scrubbing and safe teardown via `ProcessScrubber`/`ExternalProcessTeardown`; Streamable HTTP uses `AllowAutoRedirect = false` and best-effort `DELETE` with `Mcp-Session-Id`.

## Task Breakdown

1. **Task 1 — Protocol, parser & transports.** `McpSeamContracts`, `McpProtocol` (+ `McpJsonContext`), `AcpMcpDeclaration`, `IMcpTransport`, `StdioMcpTransport`, `StreamableHttpMcpTransport`; add `Dsh.Subagent.External` reference.
2. **Task 2 — Session client & binder.** `McpSessionClient` (handshake, discovery, tool adaptation, `list_changed`, resources, LIFO disposal) and `AcpMcpBinder` (validation, cwd resolution, rollback, composite binding, `AcpMcpBinderPlugin`).
3. **Task 3 — CLI wiring.** `McpJsonContext.Default` resolver, catalog registration, `acp-mcp-binder` in the shipped `acp` bundle, AOT test resolver registration.
4. **Task 4 — Verification.** `AcpMcpBinderTests` (parser rejection, in-memory stdio handshake/refresh/invoke/unwind, Streamable HTTP JSON+SSE+session id+DELETE, partial rollback, bridge new/close/resume), AOT acp-profile assertions, full build/test/NativeAOT publish, ADR.

## Verification

0 warnings/0 errors with `TreatWarningsAsErrors=true`; 100% of tests passing; fresh offline NativeAOT publish clean.
