# Milestone 11 Design: Subagent Delegation (`Ideation/15.md`)

**Date:** 2026-12-13
**Branch:** `feat/subagents` (from `main` @ `67aa82c`)

## Goal

Deliver `Dsh.Subagent.Core` (`ctx.subagents`), `Dsh.Subagent.InProcess` (`spawn`/`fork`), `Dsh.Tool.Subagent` (delegation + control tools), SDK server notifications/approval ownership/session-wait/shutdown drain, CLI wiring and `Dsh.Subagent.Tests` — NativeAOT-clean with source-generated contexts.

## Verified Adjustments Against the Current Codebase

1. Cordis APIs: `ctx.On(..., Global: true)`, `root.Plugin(...).AwaitAsync()`; no `ctx.Events.On`/`PluginAsync`.
2. `IAgent` has synchronous `Followup`/`Steer`/`Cancel(AgentCancelCause)`/`WhenIdleAsync` — not the ideation's `*Async` variants; adapt all runtime calls.
3. `IAgentFactory` implements only `CreateAsync`; add a default `ResumeAsync` and let the loop factory reuse an existing detached session.
4. `ToolsService.Restrict(IEnumerable<string>)` is the active tool-filter API (no `ToolRestriction` record); keep a compatibility `ToolRestriction` DTO with `Allow` and project to that call.
5. `session.Events` → `SnapshotEvents()`; no public `AppendRaw` — use `CreateSessionOptions.Seed` for forked history.
6. `@dsh/*` catalog names (`@dsh/subagent`, `@dsh/subagent-spawn-in-process`, `@dsh/subagent-fork-in-process`, `@dsh/tool-subagent`, `@dsh/tool-subagent-control`, plus the fork delegation row).
7. `SubagentRunEndInfo` uses structured `IReadOnlyList<ContentBlock> LastAssistantMessage` and provider/id fields.

## Task Breakdown

1. **Task 1 — Prerequisites & scaffolding.** Session/agent lineage fields, wire alignment, project skeletons, CLI references, offline restore.
2. **Task 2 — `Dsh.Subagent.Core`.** Types, provider registry, tree naming, local/external activation, catalog, messaging, interrupt, drain, `SubagentJsonContext`.
3. **Task 3 — In-process providers & tools.** `spawn`/`fork`, `subagent`/`subagent_fork`, `send_message`/`list_agents`/`interrupt_agent`, `SubagentToolsJsonContext`.
4. **Task 4 — SDK server, CLI, AOT & tests.** Notifications, descendant approvals, `session/wait` tree join, ordered shutdown, CLI/AOT wiring, ADR, full verification.

## Verification

0 warnings/0 errors across all projects; 100% tests including real factory-backed local child lifecycles; NativeAOT dump-config shows all subagent plugins.
