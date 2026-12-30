# Milestone 25 Implementation Plan: Dsh.Headless

**Goal:** One-shot headless profile with strict CLI grammar, stderr reasoning, bounded NDJSON, session adoption and durable exit mapping.
**Architecture:** 3 tasks on `feat/headless`.
**Design Spec:** `docs/superpowers/specs/2026-12-15-milestone-25-headless-runner-design.md`

## Global Constraints
- net10.0 / C#14 / warnings-as-errors / AOT analyzers; preserve Milestones 1–24.

## Task 1: Core Types, Startup, Streamer, Projection
`Dsh.Headless.csproj`; `HeadlessTypes` (keys, optional seams, AOT context); `HeadlessStartupPlugin` with exact grammar/policy validation; `ReasoningStderrStreamer` with single section and boundary closing; `JsonLineBounder` (8 KiB strings/keys, depth 64, 32 KiB lines, tiered fallback) and `HeadlessJsonProjection` from committed session events.

## Task 2: Runner & CLI Wiring
`HeadlessRunnerPlugin` with loader settlement, policy validation before stdin, fresh/adopted session handling, error-offset tracking, subagent drain, owned-interval summarization and exit mapping; register `headless-startup`/`headless-runner`, `dsh-headless` bundle, and launcher IO/exit/cmdline hooks in `ProfileBootRunner`; AOT resolver.

## Task 3: Verification
`Dsh.Headless.Tests` for parse edge cases, JSON error events, adoption guards, NDJSON bounding, tool argument/result projection and interval summarization. ADR; build/test/NativeAOT verification.

## Acceptance
Build 0 warnings; 100% tests; NativeAOT clean.
