# Milestone 14 Design: ACP stdio Server (`Ideation/18.md`)

**Date:** 2026-12-13
**Branch:** `feat/acp-server` (from `main` @ `02a8d18`)

## Goal

Add `Dsh.Acp.Server`: automation-only ACP v1 JSON-RPC stdio server with a zero-option `--help` gate, full session control surface, semantic `session/update` notifications, fail-closed machine permission bridging, ordered shutdown, and `dsh --profile acp` wiring; verify with lifecycle plus in-memory ACP loopback tests.

## Verified Adjustments Against the Current Codebase

1. Cordis APIs: `ctx.On(..., Global: true)`, `root.Plugin(...).AwaitAsync()`; no `ctx.Events.On`/`PluginAsync`.
2. `IAgent` uses synchronous `Followup`/`Steer`/`Cancel(AgentCancelCause)`/`WhenIdleAsync`.
3. `AssistantStreamPayload` carries `AssistantStreamChunkFrame(AttemptId, Revision, Index, Time, StreamChunk)`.
4. `ISessionPersistence` / `ISessionHandle` contracts from `Dsh.Session.Persistence.Jsonl`.
5. `SubagentRunEndInfo` is in `Dsh.Sdk.Protocol`; `SdkServerSeamKeys.ApprovalRequest` answerers return `string?` outcomes.
6. `@dsh/*` catalog naming; `ProfileStore.ShippedTemplates["acp"]` already contains `["dsh-base","dsh-acp-app"]`.
7. AOT source-gen context `AcpServerJsonContext` with scoped `CA2255`.

## Task Breakdown

1. **Task 1 — Protocol, transport & startup guard.** `AcpServerProtocol`, `AcpStdioTransport`, `AcpAppStartupPlugin`, project scaffolding.
2. **Task 2 — Server bridge & plugin.** `AcpServerBridge` (initialize/new/list/resume/set_config/prompt/cancel/close, stream updates, approval bridge, shutdown), `AcpServerPlugin`.
3. **Task 3 — CLI wiring.** Project reference, catalog entries, AOT resolver, `dsh-acp-app` bundle with launcher hooks.
4. **Task 4 — Verification.** `Dsh.Acp.Server.Tests`: help gate, lifecycle, and in-memory loopback with `AcpSubagentProvider`; full suite; NativeAOT smoke; ADR.

## Verification

0 warnings/0 errors; 100% tests; NativeAOT publish clean.
