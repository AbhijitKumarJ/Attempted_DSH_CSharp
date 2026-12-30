# Milestone 14 Implementation Plan: ACP stdio Server

**Goal:** Full ACP v1 stdio server and `dsh --profile acp` application bundle with lifecycle, permission bridge, ordered shutdown and tests.
**Architecture:** 4 tasks on `feat/acp-server`.
**Design Spec:** `docs/superpowers/specs/2026-12-12-milestone-14-acp-server-design.md`

## Global Constraints
- net10.0 / C#14 / warnings-as-errors / AOT analyzers; zero IL suppressions; no new NuGet in src/.
- `@dsh/*` plugin names; stdout carries only JSON-RPC frames; reflection-free JSON via `AcpServerJsonContext`.
- Preserve Milestones 1–13 behavior.

## Task 1: Protocol, Transport & Startup Guard
`Dsh.Acp.Server.csproj`; ACP wire DTOs + context; `AcpStdioTransport` (serialized stdout writes, correlated outbound requests, concurrent inbound dispatch, EOF trigger); `AcpAppStartupPlugin` (`--help` prints usage and exits 0 without publishing readiness; unexpected args exit 2).

## Task 2: Server Bridge & Plugin
`AcpServerBridge` with session records, config options, prompt gating, assistant/tool update notifications, approval waterfall answerer for owned agents/descendants, resume with turn closers (no history replay), and ordered shutdown (subscriptions → subagent drain → session records → persistence). `AcpServerPlugin` injects sessions/agents/startup-ready and owns stdio.

## Task 3: CLI Wiring
CLI project reference, catalog entries `@dsh/acp-app-startup`/`@dsh/acp-server`, AOT resolver, launcher hooks with bounded exit, `dsh-acp-app` bundle (HMR disabled, persona, no model-generated titles).

## Task 4: Verification
`Dsh.Acp.Server.Tests`: `--help` gate, ACP lifecycle (config options, streaming, permission, close), in-memory loopback with `AcpSubagentProvider`, EOF clean exit; full suite; NativeAOT smoke; ADR.

## Acceptance
Build 0 warnings; 100% tests; NativeAOT clean.
