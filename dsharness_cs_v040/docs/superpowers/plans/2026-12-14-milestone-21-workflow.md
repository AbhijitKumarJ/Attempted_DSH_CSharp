# Milestone 21 Implementation Plan: Dsh.Workflow

**Goal:** Scripted multi-agent orchestration engine, Node PTC script worker, model-facing workflow tool and durable chat projection records.
**Architecture:** 3 tasks on `feat/workflow`.
**Design Spec:** `docs/superpowers/specs/2026-12-14-milestone-21-workflow-design.md`

## Global Constraints
- net10.0 / C#14 / warnings-as-errors / AOT analyzers; reflection-free JSON via `WorkflowJsonContext`.
- Preserve Milestones 1–20 behavior; local development only.

## Task 1: Types, Engine Seam & Script Host
`Dsh.Workflow.csproj`; `WorkflowTypes` (stop reasons, error codes, meta validation, observe-only and durable records, AOT context); `WorkflowEngine` (keys, start request, `IWorkflowRun`, cloned safe emission); `WorkflowScriptHost` (`IWorkflowHostBridge`, `IWorkflowScriptRunner`, scrubbed out-of-process Node NDJSON worker with phase/log/agent globals, cancellation teardown).

## Task 2: Subagent Engine, Tool & Wiring
`SubagentWorkflowEngine` (caller delivery, hidden provider, total cap, concurrency gate, paired agent events, cancellation drain, ordered disposal); `WorkflowToolPlugin` (workflow tool + `tool-workflow/*` ledger with failure latching); CLI project reference, AOT resolver, catalog registrations, `dsh-base` bundle mount, `Dsh.slnx` entries.

## Task 3: Verification
`Dsh.Workflow.Tests`: upfront validation, fan-out/fan-in with structured outputs and paired events, listener containment, budget ceiling, cancellation member-end synthesis, durable record ordering. AOT resolver/assertions. ADR; build/test/NativeAOT verification.

## Acceptance
Build 0 warnings; 100% tests; NativeAOT clean.
