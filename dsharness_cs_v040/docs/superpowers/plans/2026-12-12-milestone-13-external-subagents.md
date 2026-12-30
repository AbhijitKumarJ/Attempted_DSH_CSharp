# Milestone 13 Implementation Plan: External Subagent Providers

**Goal:** ACP NDJSON and generic CLI one-shot `ISubagentProvider` backends, shared safety primitives, CLI wiring and tests.
**Architecture:** 4 tasks on `feat/external-subagents`.
**Design Spec:** `docs/superpowers/specs/2026-12-12-milestone-13-external-subagents-design.md`

## Global Constraints
- net10.0 / C#14 / warnings-as-errors / AOT analyzers; zero IL suppressions; no new NuGet in src/.
- Reflection-free JSON via `AcpJsonContext`/`LosslessJson`; `@dsh/*` plugin names.
- Preserve Milestones 1–12 behavior.

## Task 1: Project & Primitives
`Dsh.Subagent.External.csproj`; `ProcessScrubber` (DSH_*/secrets removal, strict executable resolution), `ExternalProcessTeardown` (stdin EOF → SIGTERM → tree kill with genuine exit wait), `DiagnosticSanitizer` (secret regex + 4096-byte UTF-8 cap), `AcpProtocol` (wire DTOs + `AcpJsonContext`), `AcpNdjsonConnection` (correlated requests, notifications, inbound request handling).

## Task 2: Providers
`AcpSubagentProvider` (`Start`, scrubbed spawn, bounded stderr, initialize + session/new handshake, streamed chunks, permission policy, stop-reason mapping, pre-publication cleanup, post-publication settlement, interrupt/dispose) and `SubprocessSubagentProvider` (stdin/argv prompt, bounded output, optional structured JSON, teardown).

## Task 3: CLI & AOT
CLI project reference, catalog registrations, AOT resolver, patch overlay guidance; `Dsh.slnx` entry.

## Task 4: Verification
`Dsh.Subagent.External.Tests`: in-memory ACP streaming/permission/failure/interrupt, real subprocess structured output, sanitizer test; full suite; NativeAOT smoke; ADR.

## Acceptance
Build 0 warnings; 100% tests; NativeAOT clean.
