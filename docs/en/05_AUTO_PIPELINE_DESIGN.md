# FTPDX v2.2.0 Architecture Note: Auto-Pipeline

## 1. Purpose & Comparison with Previous Architecture

| Dimension | Legacy Pipeline (<= v2.1.0) | Auto-Pipeline (v2.2.0) |
|---|---|---|
| Queue Model | `Channel.CreateUnbounded` pre-populated with all jobs before workers start | `BoundedPipelineJobQueue<TJob>` (`Channel.CreateBounded`, default 256) with Backpressure |
| Stage Execution | Sequential Discovery -> Validation -> UpfrontMkdir -> Transfer -> Finalize | Overlapped Stage 1–6 execution via `AutoPipelineCoordinator` respecting strict safety invariants |
| Directory Prep | Waits for all missing directories | `SingleFlightDirectoryPreparer` deduplicates concurrent MKDs, enforces parent-before-child order, and isolates failed subtrees |
| Full-Batch Safety | Synchronous pre-stage blocking | `AutoPipelineSafetyBarrier` blocks mutating operations (MKD/STOR/RETR/RNTO/DELE) until full validation/approval finishes |
| Memory Control | Unbounded queue growth with job count | Bounded Ready Queue + Backpressure + automatic fallback under memory pressure (>= 512 MB) |

## 2. Six-Stage Pipeline & Safety Invariants

1. **Stage 1: Discovery** — Emits job batches (default 128) with cancellation & explicit error propagation.
2. **Stage 2: Validation & Safety Barrier** — Validates paths, case collisions, types, and approvals; holds mutating stages behind `AutoPipelineSafetyBarrier` whenever full-batch confirmation is required.
3. **Stage 3: Single-Flight Directory Preparation** — Deduplicates MKD calls per directory, guarantees parent creation before children, blocks child jobs of failed parents while letting healthy siblings proceed, and skips remote MKD on Amazon S3.
4. **Stage 4: Transfer** — Continuously feeds existing Auto-Turbo workers and idle connection pool without ever sharing one FTP control socket across workers.
5. **Stage 5: Safe Commit** — 100% preserves temp upload (Auto-Command), kind/size verification, pre-swap approval/backup checks, atomic rename, post-publish verification, and WAL 3.0 recovery journaling.
6. **Stage 6: Completion & Drain** — Drains producer/consumers cleanly, records all 20 diagnostics, releases resources, and refreshes GUI non-blockingly.

## 3. Eligibility, Automatic Fallback & Diagnostics

`AutoPipelinePolicy.EvaluateEligibility()` deterministically falls back to the sequential path with explicit reasons (`UserDisabled`, `SingleJobBatch`, `UnresolvedPathConflict`, `ServerOverloadCap`, `MemoryPressure`). `TransferPerformanceReport.AutoPipeline` exports all 20 metrics in text and JSON (`autoPipeline`), separating wall-clock vs accumulated durations and emitting `null` / `未計測` for unmeasured metrics.
