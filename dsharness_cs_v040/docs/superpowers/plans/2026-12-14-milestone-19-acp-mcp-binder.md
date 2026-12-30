# Milestone 19 Implementation Plan: ACP MCP Binder

**Goal:** Per-session ACP v1 MCP binder connecting stdio and Streamable HTTP servers with fail-closed validation, atomic rollback, isolated scoped registrations, and deterministic teardown.
**Architecture:** 4 tasks on `feat/acp-mcp-binder`.
**Design Spec:** `docs/superpowers/specs/2026-12-14-milestone-19-acp-mcp-binder-design.md`

## Global Constraints
- net10.0 / C#14 / warnings-as-errors / AOT analyzers; reflection-free JSON via `McpJsonContext` + `LosslessJson`.
- `IAcpMcpBinder`/`AcpAppKeys.McpBinder` contracts are fixed; bridge already consumes them.
- Seams only: no coupling to concrete tool/prompt/resource implementations.
- Preserve Milestones 1–18 behavior; local development only (no push).

## Task 1: Protocol, Parser & Transports
`Dsh.Acp.Server.csproj` gains `Dsh.Subagent.External`. `Mcp/` files: seam contracts + keys; MCP JSON-RPC DTOs + `McpJsonContext` (camelCase, strict numbers, CA2255 pragma); strict ACP `mcpServers` parser (`-32602` on `sse`/duplicate/relative-command/non-HTTP(S)); `IMcpTransport`; `StdioMcpTransport` (scrubbed spawn, correlated ids, cancellation notification, 3-stage teardown, stream constructor); `StreamableHttpMcpTransport` (no auto-redirect, headers, `Mcp-Session-Id`, JSON/SSE parsing, `DELETE` teardown).

## Task 2: Session Client & Binder
`McpSessionClient`: `initialize` → `notifications/initialized` → paginated `tools/list`; publish literal instructions within `MaxInstructionBytes`; register `mcp__<server>__<tool>` tool proxies; register resource provider when advertised; atomic `list_changed` refresh retaining prior generation on failure; LIFO disposal. `AcpMcpBinder`: parse all before opening, resolve session cwd, startup timeout, rollback on any failure/cancel, idempotent composite binding, and `AcpMcpBinderPlugin` providing `AcpAppKeys.McpBinder`.

## Task 3: CLI Wiring
Register `McpJsonContext.Default` with `LosslessJson`, register `@deepseek-ai/dsh-acp-mcp-binder` in `DefaultPluginCatalog`, insert `acp-mcp-binder` ahead of `acp-server` in `dsh-acp-app`, update AOT test resolver and dump-config assertions.

## Task 4: Verification
`AcpMcpBinderTests`: parser rejection (`sse`, relative command, `ftp` URL); in-memory stdio handshake/instructions/tools/resources/tool-call/failed-refresh/successful-swap/dispose; Streamable HTTP JSON + SSE + session-id propagation + `DELETE`; rollback when second server fails; bridge `session/new` → `session/close` → `session/resume` rebinding. AOT acp-profile dump-config includes new plugin. Full build/test/NativeAOT publish; ADR.

## Acceptance
Build 0 warnings; 100% tests; NativeAOT clean.
