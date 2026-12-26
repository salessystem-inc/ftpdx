# FTPDX v2.6.33 Auto-Command 2.0 Architecture & Design

## 1. Overview & Objective
**Auto-Command 2.0** reduces unnecessary protocol commands and network round-trips (RTTs) without weakening any Auto-Recovery 2.1 safety guarantee (Journal Schema 13, Preservation Manifest Schema 3, safe two-stage swap, pre-overwrite auto-backup, and mis-upload protection). It is enabled by default (`EnableAutoCommand2 = true`) and can be toggled OFF to revert cleanly to the v2.3 command path.

## 2. Eight Optimization Pillars (`src/FTPDX.Core/AutoCommand2Engine.cs`)
1. **Command Deduplication**: Consolidates repeated `EXIST`/`SIZE`/`MDTM`/`MLST` probes within the same upload/backup phase via single-RTT `ProbeRemoteFileMetadataAtomicAsync()`.
2. **Command Coalescing (Single-Flight)**: `SingleFlightCoalescer<TKey, TValue>` merges concurrent identical parent-directory listings and probes across workers; single-waiter cancellation never aborts siblings, errors are never cached, and concurrent mutations invalidate freshness.
3. **Bounded Smart Metadata Cache**: `BoundedSmartMetadataCache` (default 4,096 directories / 100,000 entries LRU) strictly isolates entries by host, port, account, protocol, `ResourceKey`, `SiteKey`, connection generation, WebDAV base path, S3 bucket, and path, invalidating immediately on writes, deletes, renames, disconnects, reconnects, and failures.
4. **Capability Optimization**: `SiteCapabilityRegistry` caches confirmed unsupported commands per `(SiteKey, ConnectionGeneration)`, strictly distinguishing `500`/`502`/`504` unsupported replies from `550` not-found/permission-denied or `4xx` transient errors.
5. **PreSwap Optimization**: Unifies `RunPreSwapApprovalAndVerifyMainAsync()` and `VerifyOrRebackupBeforeOverwriteAsync()` (3 RTTs -> 1 RTT) and carries forward fresh verified sizes into two-stage OLD staging without redundant size re-probes.
6. **Connection Optimization**: Tracks pooled/pre-connected client reuse cleanly without unsafe protocol pipelining or TLS downgrades.
7. **Adaptive Command Optimization**: `AdaptiveCommandPolicy.Evaluate()` adapts between batch directory listing pre-scan + Single-Flight and targeted probes based on measured RTT, files-per-directory density, server features, and failure rate.
8. **Performance Intelligence**: Records measured wire command counts, per-verb latency, `command:5xx` breakdowns, deduplication/coalescing/cache/fallback/mandatory-safety counters in text reports, JSON exports, and AI diagnostic logs.

## 3. Command Reduction vs. Mandatory Safety Matrix

| Phase | Legacy v2.3 | v2.6.33 Auto-Command 2.0 ON | Rationale |
| :--- | :--- | :--- | :--- |
| Pre-upload check (`AlwaysOverwrite`) | Per-file `EXIST` + `SIZE` | Smart Metadata Cache hit (**0 RTT**) | Reuses structured PreScan listing; falls back on case collisions or uncertain dot-file visibility |
| Pre-overwrite backup verify | `EXIST` + `SIZE` + `MDTM` (**3 RTT**) | Single atomic probe (**1 RTT**) | One `MLST`/`LSTAT`/`PROPFIND`/`HEAD` fetches existence, type, size, and mtime |
| PreSwap + Two-Stage OLD staging size | `CheckMainExists` + `GetVerifiedRemoteSize` (**2+ RTT**) | Atomic PreSwap probe reused (**1 RTT**) | Eliminates duplicate size lookup immediately after fresh PreSwap check |
| Interactive overwrite metadata | `SIZE` + `MDTM` + `HASH` (**3+ RTT**) | Single atomic probe + skip confirmed unsupported `HASH` (**1 RTT**) | Eliminates repeated `5xx` hash probes on unsupported servers |
| Download skip-same-size check | Per-file live size check (N RTT) | Single-Flight parent listing + Smart Metadata Cache (**1 RTT/dir**) | Coalesces concurrent worker checks while preserving ownership rules |
| Final `EnsureMainStillAbsentBeforeFinalSwap` | Live check (mandatory) | **Unchanged (never cached/skipped)** | Prevents silent overwrite of third-party file appearing mid-swap |
| `PostPublishVerify` | Live check (mandatory) | **Unchanged (never cached/skipped)** | Detects truncated publish and triggers prefix-verified rollback |
| Pre-delete / pre-restore backup & preservation guards | Full SHA-256 verification | **Unchanged (never cached/skipped)** | Protects local/server data integrity before destructive cleanup |
| Journal / WAL atomic persistence | Schema 13 / Manifest Schema 3 | **Unchanged** | Guarantees crash-safe recovery |

## 4. Protocol & Direction Matrix

| Protocol | Upload Optimization | Download Optimization | Atomic 1-RTT Probe |
| :--- | :--- | :--- | :--- |
| **FTP / FTPS** | Raw `MLST`, NoCheck TEMP, Smart Cache, Capability skip, per-verb wire telemetry | Single-Flight parent listing + Smart Cache + wire telemetry | Raw `MLST` |
| **SFTP** | 1-RTT `SFTP_LSTAT` (eliminates parent `LIST` while keeping symlink protection) | Single-Flight parent listing + Smart Cache | `ISftpClient.GetAsync` |
| **WebDAV** | 1-RTT `PROPFIND Depth:0`, basePath-isolated Smart Cache | Single-Flight parent listing + Smart Cache | `PropfindSingleDetailedAsync` |
| **Amazon S3** | 1-RTT `S3_HEAD`, bucket-isolated Smart Cache | Bucket-isolated Smart Cache + live fallback | `HeadObjectAsync` |

## 5. v2.6.33 Safety Hardening & Telemetry Accuracy Updates
- **P1-01 (Fresh Pre-Staging Atomic Probe)**: Eliminated stale PreSwap probe reuse before `MAIN -> OLD` staging; performs a fresh 1-RTT `ProbeMainMetadataAtomicAsync()` immediately before staging to catch mid-flight directory replacements or size changes.
- **P1-02 (Live Final Download Skip Verification)**: Download final skip verification never trusts cached sizes; always executes a fresh live 1-RTT probe (or verified fallback).
- **P2-01 (Windows OFF Setting Persistence)**: Fixed `MainForm.cs` startup initialization via shared `ApplyTransferSettings(_settings)`, removed stray assignment from `_chkAutoPipeline`, and persisted `EnableAutoCommand2` in `SaveCurrentSettings()`.
- **P2-02 (Atomic Versioned Cache Stores & Leader-Bound Single-Flight)**: Added `CaptureStoreToken()`/`TryStoreDirectoryListingIfVersionMatches()`, `ClearAll()` epoch fencing, batch-scoped caches, `bindLeaderLifetime` connection-safe coalescing, and invalidation across manual delete/rename/mkdir/refresh/recovery/reconnect.
- **P2-03 (RFC 3659 MLST `modify` Parsing)**: Parses UTC timestamps with optional fractional seconds in `ParseRawMlstReply()`, eliminating redundant `MDTM` commands when MLST already returns `modify`.
- **P2-04 (Wired Adaptive Command Policy)**: Probes actual server structured-listing capability, honors `PreferDirectoryListingPreScan` before PreScan, and wires `DirectoryEnsureCoalescer`.
- **P2-05 (Exact Wire Telemetry)**: Separates `SentCount`, `ReplyCount`, `FinalReplyCount`, initial vs. completion latency, per-batch cache deltas, and zero AC2 attribution when OFF.
- **P2-06 (Configurable WAN Benchmark Engine)**: `benchmarks/run_ftpdx_v2633_benchmark.ps1`/`.sh` drive the real loopback WAN benchmark engine with configurable RTTs (`0..200ms`), file counts, iterations, real transfer wall time, measured RTT, wire command counts, SHA-256 verification, and raw CSV/JSON export.

## 6. v2.6.33 Stabilization, Telemetry Accuracy & Recursion Fix
- **Additional Critical Fix (`RemoteStorageClients.cs`)**: Fixed infinite self-recursion in `EmitNonFtpProbeObservation()` across `SftpRemoteStorageClient`, `WebDavRemoteStorageClient`, and `S3RemoteStorageClient`.
- **P2-01 (Quarantine Abandoned Single-Flight Clients & Freshness Check)**: Added `onLeaderAbandonedWhileRunning` + `QuarantineClientUntilCompleted()` (async completion-gated disposal; blocks pool return and premature disposal) and enforced `isStillFresh` checks on `DirectoryEnsureCoalescer`.
- **P2-02 (Bounded Single-Directory & Mutation-Version Caps + Active Batch Invalidation)**: Rejected single directories exceeding `_maxTotalEntries`, capped `_dirMutationVersions` (default `16,384` with `_versionEvictionEpoch`), captured PreScan tokens before probing, and tracked active batch caches for manual/recovery invalidation.
- **P2-03 (Adaptive Policy Wiring)**: Uses pre-observed RTT and prior failure rate before PreScan, removes unused `EnableDownloadMetadataCaching`, and reports `ActualStrategyExecuted` / `ActualPreScanExecuted`.
- **P2-04 (Phase & Synthetic Status Accuracy)**: Added `IsSyntheticStatusCode` and `Phase` (`PreScan`/`Backup`/`Transfer`) to `WireCommandObservation`, separated `S3_LIST_PREFIX` from `S3_HEAD` (`FromSingleAtomicCommand = false`), and tracked atomic vs. multi-RTT probes.
- **P2-05 (Multi-Mode Benchmark Engine)**: Added pure `NOOP` RTT measurement (`null`/`unmeasured` on failure), `NewUpload`/`OverwriteUpload`/`NewDownload`/`OverwriteDownload`, Backup ON/OFF, per-phase timings, backup SHA-256 verification, and `median`/`min`/`max`/`spread` summaries (`benchmarks/run_ftpdx_v2633_benchmark.ps1`/`.sh`).

## 7. v2.6.33 Unified Bounded Cache, Streaming Telemetry & Long-Running Benchmark Support
- **P2-01 (Unified Cache Backing & Strict Memory Cap)**: Backed `UploadBatchOptimizationContext` directly with `BoundedSmartMetadataCache`, eliminating duplicate entry storage and enforcing >100,000-entry single-directory rejection across both PreScan and Smart Cache.
- **P2-02 (Unified Site/Subtree/Single-Flight Invalidation)**: Added `InvalidateAll()`/`InvalidateSubtree()`, pre-PreScan registration & token fencing, active `AutoCommand2SessionContext` tracking, and child-subtree invalidation on directory delete/rename.
- **P2-03 (Pre-PreScan Directory Scale Statistics)**: Added bounded TTL `SiteDirectoryScaleCache` (1,024 entries / 15 min) capturing observed entry counts even on oversized rejections so `AdaptiveCommandPolicy` avoids huge sparse listings before PreScan runs.
- **P2-04 (Constant-Memory Streaming Telemetry & S3 Prefix Separation)**: Replaced `ConcurrentQueue<WireCommandObservation>` buffering with `StreamingWireTelemetryAggregator` (O(verbs) memory) and isolated S3 `PrefixHasAnyObjectAsync()` exceptions to `S3_LIST_PREFIX` without duplicating `S3_HEAD`.
- **P2-05 (Configurable Benchmark Timeout & Incremental Persistence)**: Separated CI 120s timeout from configurable/auto-scaled benchmark timeouts, added per-run incremental CSV/JSON flushing, `N/A`/`null` backup integrity when no targets exist, `PeakWorkingSetMiB`, and `MeasuredNoopResponseMs` labeling.

## 8. v2.6.33 Generation-Fenced Oversized Rejections, Reconnect Sync & Benchmark Failure Accuracy
- **P2-01 (Structured Store Outcome & Atomic Generation Check)**: Added `MetadataCacheStoreOutcome` (`Stored` / `OversizedFresh` / `StaleGeneration`) and `TryStoreDirectoryListingWithOutcome()` checking version tokens & connection generation BEFORE oversized rejection, updating `_ensuredDirGenerations` atomically inside the cache lock via `onAcceptedLocked`.
- **P2-02 (Reconnect PreScan Invalidation & Per-Site Min Generation)**: Added `UploadBatchOptimizationContext.NotifyConnectionGenerationChanged()` and per-site `_minValidGenerationBySite` fencing in `BoundedSmartMetadataCache` so reconnects clear stale confirmed directories and expire in-flight old-generation probes without affecting other sites/accounts.
- **P2-03 (Benchmark Error/Timeout Accuracy & Exit Status)**: Preserved actual elapsed time, server command counts, and working set on timeout/failure; recorded unmeasured fields as `null`/`N/A`; computed `MiB/s` from actual transferred bytes; separated `UnprocessedCount` and `Sha256Status` (`Verified`/`Mismatch`/`Unverified`); used atomic `.tmp`->`.json` writes; and surfaced failure counts in benchmark exit status after persisting all raw data.

## 9. v2.6.33 Auto-Command 2.0 Feature Freeze, Final P2 Fixes & UX Enhancements
- **P2-01 (Atomic Token-Verified `MarkDirectoryEnsured`)**: Added `TryVerifyVersionAndExecuteLocked()` and `MarkDirectoryEnsuredWithOutcome()` so Single-Flight directory checks, fallback uploads, and pre-creation verify pre-check tokens under the cache lock.
- **P2-02 (Separated Transfer vs. Verified Bytes & Peak vs. End Memory)**: Separated `ActualTransferredBytes` from `VerifiedDataBytes` and `PeakWorkingSetMiB` from `EndWorkingSetMiB`.
- **P2-03 (Unique Run-ID Benchmark Output Folders)**: Generates unique `v2.6.33_<timestamp>_<files>files_<workers>w_<id>/results.csv` & `results.json` per run across both PowerShell and Shell scripts.
