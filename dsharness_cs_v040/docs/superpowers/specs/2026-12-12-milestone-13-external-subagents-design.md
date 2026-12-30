# Milestone 13 Design: External Subagent Providers (`Ideation/17.md`)

**Date:** 2026-12-13
**Branch:** `feat/external-subagents` (from `main` @ `a6d266e`)

## Goal

Add `Dsh.Subagent.External` with an ACP NDJSON stdio one-shot provider and a generic CLI subprocess one-shot provider, sharing environment scrubbing, strict executable resolution, a three-stage teardown ladder, and safe diagnostic sanitization; wire both into the CLI and verify with in-memory ACP pipes and a real subprocess.

## Verified Adjustments Against the Current Codebase

1. Cordis APIs: `ctx.On(..., Global: true)`, `root.Plugin(...).AwaitAsync()`; no `ctx.Events.On`.
2. `IAgent` is the 13-member interface with synchronous `Followup`/`Steer` and `WhenIdleAsync`; test stubs adapt.
3. `SubagentRunEndInfo` lives in `Dsh.Sdk.Protocol` (since Milestone 11); tests use that namespace.
4. `@dsh/*` catalog naming: `@dsh/subagent-acp`, `@dsh/subagent-subprocess`.
5. Source-gen JSON: register `AcpJsonContext` with scoped `CA2255`; use `LosslessJson.SerializeToElement`/`Serialize` with generated metadata only.
6. Pre-publication failures reap the process before `Start` throws; post-publication failures settle via `Result` with bounded, redacted diagnostics.

## Task Breakdown

1. **Task 1 — Project & safety primitives.** csproj, `ProcessScrubber`, `ExternalProcessTeardown`, `DiagnosticSanitizer`, `AcpProtocol`, `AcpNdjsonConnection`.
2. **Task 2 — Providers.** `AcpSubagentProvider` (handshake, streaming, permission policy, interrupt, teardown) and `SubprocessSubagentProvider` (stdin/argv prompt, bounded output, structured JSON, teardown).
3. **Task 3 — CLI wiring & AOT.** Project reference, plugin catalog, AOT resolver, patch overlay guidance.
4. **Task 4 — Verification.** `Dsh.Subagent.External.Tests` with in-memory ACP pipes and a real subprocess; full suite; NativeAOT smoke; ADR.

## Verification

0 warnings/0 errors; 100% tests; NativeAOT publish clean.
