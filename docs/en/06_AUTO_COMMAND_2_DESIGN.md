# FTPDX v2.4.0 Auto-Command 2.0 Architecture & Design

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

| Phase | Legacy v2.3 | v2.4.0 Auto-Command 2.0 ON | Rationale |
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
