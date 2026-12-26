# FTPDX Auto-Recovery 3.0 Design Specification (v2.6.19)

## 1. Core Shift
Auto-Recovery 3.0 shifts from "stop and hold on any unknown state" to **"prioritize safe automatic resolution and transfer continuation on transient unknowns, reserving hard stops strictly for verified hazards or unresolvable conflicts."**

## 2. Root Causes Identified from Field Logs (`v2_5_9ログ.txt`) & Fixes
1. **Permanent `ManualReviewRequired` Lock-in on `TransientUnknown`**:
   - Kept `OldStagedConfirmed` (recoverable) instead of permanent `ManualReviewRequired` when `EnsureMainStillAbsentBeforeFinalSwapAsync` hits a transient communication `Unknown` in `Standard` mode, and added `AutoRecovery3Classifier.IsSafeStandardTransientOldRestoreEligible()` to safely restore managed `.ftpdxold` entries created by past `TransientUnknown` timeouts when size matches and backup was not required (preserving strict hash checks for `Strict` mode, `SizeOrContentMismatch`, `UnspecifiedLegacy`, and recorded hashes).
2. **60-Second Blocking Connect Recovery**:
   - Classified entries into `UrgentMainAbsent` > `NormalTransient` > `LowCleanupOnly`; capped interactive `Standard` connect recovery at 5 seconds (deferring large low-priority cleanup queues) and delegated remaining items to a session-bound background recovery task with UI progress reporting.
3. **Auto-Turbo `0.0 files/s` Ramp-Up Oscillation**:
   - Blocked `RampUp` on zero-completion / `<0.05 MB/s` windows and required 1 clean post-backoff stabilization window with real progress before ramping up again.
4. **Concurrent Reconnect Stampede & Misleading Log Wording**:
   - Bounded concurrent fresh-reconnect probes (`_freshSwapProbeGate`, max 2), separated "unverifiable (`Unknown`)" vs. "actual file change" messages, and added `AutoRecovery3SessionDiagnostics` (text + JSON).

## 3. Optional Direct Overwrite Mode (`UploadTransferMode`)
Per-bookmark `StandardSafe` (default), `StrictSafe`, or `DirectOverwriteFast` (opt-in, default OFF), strictly blocked on `StrictConfirm`, `ReadOnly`, active remote archiving, missing required backups, or blocking recovery journals.
