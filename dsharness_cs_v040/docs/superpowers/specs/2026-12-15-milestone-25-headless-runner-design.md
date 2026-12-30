# Milestone 25 Design: Dsh.Headless (`Ideation/25.md`)

**Date:** 2026-12-15
**Branch:** `feat/headless` (from `main` @ `6b4c576`)

## Goal

Add `Dsh.Headless`: a one-shot `dsh --profile headless` runner with strict app-arg grammar, live stderr reasoning, commit-point `--json` NDJSON projection with UTF-8/line bounding, strict `--session-id` adoption, and owned-interval exit mapping. Wire into `Dsh.Cli`.

## Verified Adjustments Against the Current Codebase

1. `IPlugin.ApplyAsync(HarnessContext, object?)` has no CancellationToken; runner uses the config/IO hooks instead.
2. `SessionStore` requires `HarnessContext` in tests; `Session` (not `ISession`) exposes `Seq`/`EventAt`.
3. `SessionHeader(SessionId, Cwd, ...)` has no timestamp argument; `AssistantMessageEventData` needs turn/step.
4. `SessionStore.FlushAsync(Session)` and `IAgent.WhenIdleAsync()` take no CancellationToken.
5. `AgentRegistry.ResumeAsync` cannot carry `AgentOptions`/`Setup`; adoption uses `CreateAsync` with `ResumeExisting: true`.
6. Stream frames are `AssistantStreamStartFrame`/`ChunkFrame`/`EndFrame` with `ReasoningDeltaChunk`, `BlockStartChunk(Index, BlockType)`, `BlockEndChunk(Index, ContentBlock)`, `UsageChunk`, `TextDeltaChunk`, `ToolCallDeltaChunk`, `FinishChunk`.
7. `ShippedTemplates["headless"]` = `["dsh-base","dsh-headless"]` but `dsh-headless` is not in `ShippedBundles.Builtins` — add it.
8. Optional seams resolved via `TryGet`; `HeadlessKeys.SessionPersistence`/`SubagentBarrier`/`SandboxPolicy` use existing service names.
9. Source-gen context needs CA2255 pragma.
10. `HeadlessStartupPlugin` and `HeadlessRunnerPlugin` must stay inert when startup did not provide `headlessStartup` (e.g. `--help`).

## Invariants

- Help/usage errors never provide startup; `--json` errors emit bounded error event on stdout and exit 1.
- Stderr reasoning sections open once, close on non-reasoning boundaries, ignore usage frames.
- NDJSON emits only committed durable events; strings/keys ≤8 KiB UTF-8, depth ≤64, lines ≤32 KiB; `final` lossless/uncapped.
- Adoption enforces persistence + query seams, non-live exclusivity, cwd/origin/preset checks at three points.
- Exit 0 iff final owned-interval turn reason is `completed`.

## Tasks

1. **Task 1** — project, types, strict startup parser, reasoning streamer, JSON projection/bounder.
2. **Task 2** — runner plugin (adoption/error tracking/subagent drain/summary/exit), CLI catalog, bundle, boot hooks, AOT resolver.
3. **Task 3** — `Dsh.Headless.Tests`, ADR, full verification.

## Acceptance

0 warnings/errors; 100% tests; NativeAOT publish clean.
