# Milestone 11 Implementation Plan: Subagent Delegation

**Goal:** `ctx.subagents`, spawn/fork providers, model-facing tools, SDK notifications/approvals/wait/drain, CLI wiring and tests.
**Architecture:** 4 tasks on `feat/subagents`.
**Design Spec:** `docs/superpowers/specs/2026-12-12-milestone-11-subagent-delegation-design.md`

## Global Constraints
- net10.0 / C#14 / warnings-as-errors / AOT analyzers; zero IL suppressions; no new NuGet in src/.
- `@dsh/*` plugin specifiers; preserve Milestones 1–10 behavior.

## Task 1: Prerequisites & Scaffolding
1. Extend `SessionHeader`, `CreateSessionOptions`, `Session.CreateDetached`, `CreateAgentOptions` with lineage fields (`Origin`, `ParentSession`, `DelegationDepth`, `IsSeeded`, `InheritedEventCount`, `AgentPreset`, provider/model overrides).
2. Align `SubagentRunEndInfo` and add a default `IAgentFactory.ResumeAsync`; loop factory reuses existing sessions.
3. Create `Dsh.Subagent.Core`, `Dsh.Subagent.InProcess`, `Dsh.Tool.Subagent`, `Dsh.Subagent.Tests` projects; `Dsh.slnx`; CLI references.

## Task 2: `Dsh.Subagent.Core`
`SubagentTypes` (errors, capabilities, DTOs, keys, JSON context) and `SubagentRuntime` (provider registry, ancestry/naming, capacity/depth guards, durable catalog, local/external activations, completion notices, messaging/cold resume/interrupt, tree wait and child-first drain).

## Task 3: Providers & Tools
`spawn`/`fork` in-process providers with fork seed recovery closers; `subagent`/`subagent_fork` delegation tools with depth-gated admission; `send_message`/`list_agents`/`interrupt_agent` control tools; `SubagentToolsJsonContext`.

## Task 4: SDK Server, CLI, AOT & Tests
`subagent.started`/`finished` locality guards, descendant approval ownership, `session/wait` tree join, ordered shutdown drain; CLI catalog/bundle/resolvers; AOT verification; ADR; full suite.

## Acceptance
Build 0 warnings; 100% tests; NativeAOT dump-config with all subagent plugins.
