# Zstandard Frame Persistence Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task.

**Goal:** Add checksummed concatenated RFC 8878 Zstd frame persistence (`ZstdSharp.Port` `0.8.5`) to `Dsh.Session.Persistence.Jsonl` with $O(1)$ frame-0 header reads, partial torn multi-block frame salvage + durable rewrite, and `.jsonl` / `.jsonl.zst` coexistence without regressing Milestone 3 teardown/concurrency hardening.

**Spec:** [docs/superpowers/specs/2026-12-06-zstd-frame-persistence-design.md](../specs/2026-12-06-zstd-frame-persistence-design.md)
**Architecture Decisions:** [docs/architecture-decisions.md](../../architecture-decisions.md) (`ADR-018`)
**Source Blueprint:** [Ideation/7.md](../../../Ideation/7.md)

## Global Constraints
- Inherit `Directory.Build.props` (`net10.0`, `LangVersion` 14, `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`).
- Only `src/Dsh.Session.Persistence.Jsonl/Dsh.Session.Persistence.Jsonl.csproj` adds `ZstdSharp.Port` (`0.8.5`) and `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`.
- Preserve all Milestone 3 fixes (`HarnessContext.On` Global, `_closingTasks`, `AwaitActiveDrainsAsync`, closing writers before `_router.DisposeAsync()`, `FileShare.ReadWrite`, `_materialized` missing-file guard).
- All tests run with `--no-restore --blame-hang-timeout 10s` after Task 1 `dotnet restore Dsh.slnx`, passing with `0` warnings.

---

### Task 1: Package Upgrade, `SessionLocation` Contract & `JsonlFrameCodec`
**Files:**
- Modify: `src/Dsh.Session.Persistence.Jsonl/Dsh.Session.Persistence.Jsonl.csproj`
- Modify: `src/Dsh.Session.Persistence.Jsonl/PersistenceAbstractions.cs`
- Create: `src/Dsh.Session.Persistence.Jsonl/JsonlFrameCodec.cs`
- Create (internal unit tests via `InternalsVisibleTo` or tested through codec helper tests in Task 2 — or test `SessionLocation` / `JsonlFrameCodec` directly if clean): wait — let's keep `JsonlFrameCodec` `internal` as in `Ideation/7.md` and test Task 1 build + smoke tests cleanly, or test `JsonlFrameCodec` directly if `[assembly: InternalsVisibleTo("Dsh.Milestone3.Tests")]` is useful, OR run TDD in Task 2 against the full public seam while Task 1 verifies compilation and codec behavior! Actually adding `[assembly: InternalsVisibleTo("Dsh.Milestone3.Tests")]` or direct public surface tests lets Task 1 have direct RED->GREEN tests for `SessionLocation` and `JsonlFrameCodec`! Even cleaner: verify `JsonlHeaderLine` stays `internal` and test `JsonlFrameCodec` directly in `ZstdPersistenceTests.cs` (Task 1 adds initial codec roundtrip/corruption unit test or Task 2 tests full persistence). Wait: keeping `JsonlFrameCodec` unit-tested in Task 1 (via `InternalsVisibleTo` in `Dsh.Session.Persistence.Jsonl.csproj` `<AssemblyAttribute Include="System.Runtime.CompilerServices.InternalsVisibleToAttribute"><_Parameter1>Dsh.Milestone3.Tests</_Parameter1></AssemblyAttribute>`? Even simpler: keep `JsonlFrameCodecTests` in `ZstdPersistenceTests.cs` without needing csproj hacks, or add `InternalsVisibleTo` only if needed — `Ideation/7.md` tests everything cleanly through the public `ISessionPersistence` / `ISessionHandle` seam in `ZstdPersistenceTests.cs`!). Let's verify `SessionLocation` + `JsonlFrameCodec` compile & run against `ZstdSharp.Port 0.8.5` in Task 1, then wire + test end-to-end in Task 2!

### Task 2: Wire `JsonlFrameCodec` into `JsonlSessionHandle` & `JsonlSessionPersistence` + Full Tests
**Files:**
- Modify: `src/Dsh.Session.Persistence.Jsonl/JsonlSessionHandle.cs`
- Modify: `src/Dsh.Session.Persistence.Jsonl/JsonlSessionPersistence.cs`
- Modify: `tests/Dsh.Milestone3.Tests/PersistenceTests.cs` (pass explicit `JsonlCompressionMode.None` on raw NDJSON fixtures)
- Create: `tests/Dsh.Milestone3.Tests/ZstdPersistenceTests.cs` (all 4 `Ideation/7.md` tests using `root.Plugin(...).AwaitAsync()` & `SessionRepair.OpenTurnClosers(..., "interrupted")` + mid-frame header corruption test)
- Modify: `docs/architecture-decisions.md` (update extension test counts after verification)
