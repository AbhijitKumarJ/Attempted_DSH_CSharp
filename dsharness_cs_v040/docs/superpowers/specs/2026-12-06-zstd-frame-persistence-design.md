# Zstandard Frame Persistence Design (`Ideation/7.md`)

**Date:** 2026-12-06
**Status:** Approved
**Source Specification:** [Ideation/7.md](../../../Ideation/7.md)
**Architecture Log:** [docs/architecture-decisions.md](../../architecture-decisions.md) (`ADR-018`)

## Intent & Why

Upgrade `Dsh.Session.Persistence.Jsonl` from raw line-delimited JSONL alone to concatenated, xxHash64-checksummed RFC 8878 Zstd frames via `ZstdSharp.Port` (`0.8.5`) while preserving 100% compatibility with existing raw `.jsonl` session logs and Milestone 3 crash-recovery/teardown guarantees.

## Key Design Points & Spec Fixes
1. **Managed Zstd Framing (`ZstdSharp.Port 0.8.5`):** Enable `AllowUnsafeBlocks` strictly in `Dsh.Session.Persistence.Jsonl.csproj` for the single `fixed` call to `ZSTD_findFrameCompressedSize`. Set `ZSTD_c_checksumFlag = 1` on every encoded frame (`EncodeHeaderFrame`, `EncodeEventsFrame`).
2. **Magic Auto-Detection & Coexistence:** Detect `28 B5 2F FD` on disk so `.jsonl` and `.jsonl.zst` files are decoded by content regardless of configured `JsonlCompressionMode` (`Zstd` default for new sessions, `None` for raw NDJSON), and preserve each file's detected framing when reopened for write.
3. **$O(1)$ Header Reads & Torn-Tail Recovery:** `JsonlFrameCodec.ReadHeaderOnly` reads only frame 0 / line 0 using `FileShare.ReadWrite`. `ScanZstdFrames` checks `ZSTD_getErrorCode` when `ZSTD_findFrameCompressedSize` errors so mid-file frame corruption fails closed (`SessionPersistenceCorruptionException`) instead of silently treating a corrupted earlier frame as a torn tail; genuine incomplete trailing Zstd frames salvage complete earlier blocks/lines via `DecompressionStream` (`_pendingRecoveredTail`), which `EnsureMaterializedAndRepaired` truncates and rewrites as a fresh checksummed frame before new appends.
4. **Preservation of Milestone 3 Concurrency Hardening:** Preserve `HarnessContext.On` (`Global: true`), `TrackSessionDisposed` / `_closingTasks`, `AwaitActiveDrainsAsync`, closing writers before `_router.DisposeAsync()`, `FileShare.ReadWrite` scans, and `_materialized` deleted-file detection across `JsonlSessionHandle` and `JsonlSessionPersistence`.
