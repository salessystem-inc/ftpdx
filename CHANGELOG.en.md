## [2.7.42] - 2026-12-31

### Fix `V2740_O1` Deferred-Resume Phase Transition in Test Fixture (1,043 Core / 49 Windows Tests Full Pass, Production Code Unchanged)
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - Updated `V2740_O1_ProductionUploadPathsAsync_TempResumeRntoAndFinallyReleaseFault_ClassifiesAsPublishedPendingVerifyOnce` to advance its loopback FTP fault phase immediately when Attempt 1 enters the deferred reverify queue (`[遅延再検証キュー移行`), preventing the 451 pre-swap reply from leaking into Attempt 2's `ConfirmOverwriteIfExistsAsync` probe before `TryRecoverBlockingEntryForReuploadAsync` executes `RNTO` and hits the `finally` `ReleaseClaimStrict` fault.
- Production code (`src/`, `installer/`, `MainForm.cs`), Journal Schema 14, and Manifest Schema 3 remain unchanged from v2.7.40 / v2.7.41.

## [2.7.41] - 2026-12-31

### Fix `V2740_O1` Loopback FTP Test Fixture for Two-Stage Staging (1,043 Core / 49 Windows Tests Full Pass, Production Code Unchanged)
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - Updated `V2740_O1_ProductionUploadPathsAsync_TempResumeRntoAndFinallyReleaseFault_ClassifiesAsPublishedPendingVerifyOnce`'s loopback FTP `customReply` to return `550 File already exists` when `RNTO` targets an existing file, so `ProbeDirectOverwriteRenameCapabilityOnceAsync` resolves `ConfirmedUnsupported` and production `UploadPathsAsync` enters the intended two-stage `OldStagedConfirmed` -> resume `RNTO` -> post-publish unknown + `finally` `ReleaseClaimStrict` fault path, while excluding `_ftpdx_cap_` probe files from command counts.
- Production code (`src/`, `installer/`, `MainForm.cs`), Journal Schema 14, and Manifest Schema 3 remain unchanged from v2.7.40.

## [2.7.40] - 2026-12-31

### Complete O1 Final Classification for Post-Publish `finally` Faults & Expand Real-Path, Two-Process, Concurrent Scope & Installer Regression Tests
- **O1 Final Classification Fix (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - Updated `ExecuteJobsAsync`'s `else if (retryRes.IsJournalFatal)` branch to inspect `jobRemoteStages[jobIndex]` and leave `UploadJobRemoteStage.PublishedPendingVerify` jobs as `Pending` for `CollectUnfinishedJobsWithSafetyFlagsDetailed`, accurately surfacing `PublishedPendingVerifyCount`, `SafeUploadOutcome.CommitStateUnknown`, and `SourceIdentity` without double-counting into `Failed`.
  - Re-threw `NonRetryableTransferException` with `JournalFailureKind != None` in `TryRecoverBlockingEntryForReuploadAsync` catch blocks so journal faults during resume never collapse into `StillBlocked`/`TransientDeferred`.
- **Expanded Regression & Integration Tests (Core 1,037 -> 1,043; Windows 48 -> 49)**:
  - `Schema13UpgradeCompatibilityTests.cs`: Added end-to-end production `UploadPathsAsync` O1 test, delayed old catch after new claim completion test, repair-snapshot vs. newer-pending-token interleaving test, true two-OS-process (`dotnet vstest` distinct PID) claim exclusion test, and 4-thread concurrent Upload/Download batch scope tests with real data/WAL and `End` lock failure recovery.
  - `installer/SetupForm.cs` / `WindowsInstallerAndIntegrationTests.cs`: Added `V2740_SetupForm_HeaderRunningLongPathAndLiveLanguageToggle_NeverClipsOrOverlaps` covering header subtitle, `Running` stage, long/invalid paths, and live JA/EN switching.
- Preserves all J1/R1/R2/O2/N1/N2/F4/F5 guarantees, Journal Schema 14, and Manifest Schema 3.

## [2.7.39] - 2026-12-30

### Fix Windows Setup Installer Footer Text Clipping & Button Mis-Wrapping
- **`installer/SetupForm.cs`**:
  - Explicitly set `_footerButtons.WrapContents = false` in side-by-side mode so WinForms `TableLayoutPanel` `AutoSize` probing no longer wraps the `Cancel` button below `Install Now`, which pushed `_lblFooterHint` vertically down and clipped it at the bottom edge of the window.
  - Switched `_footerPanel` and `_headerPanel` from `AutoSize = true` (with `Dock = Fill` child tables) to deterministic height calculation from real `GetPreferredSize` metrics + DPI-scaled padding + safety margin, ensuring zero clipping across 100%–250% DPI, normal/narrow stacked widths, JA/EN, and Configure/Completed/Uninstall stages.
  - Triggered `UpdateWrapWidths()` immediately on `SwitchStage()` and `ApplyLocalization()`.
- **`tests/FTPDX.Tests/FTPDX.Tests.csproj` / `WindowsInstallerAndIntegrationTests.cs`**:
  - Linked `installer/SetupForm.cs` and added real-HWND regression test `V2739_SetupForm_FooterLayout_NeverClipsHintOrSecondaryButtonAcrossNormalNarrowLanguagesAndModes` (Windows tests 47 -> 48; all 1,037 Core tests, Schema 14, and v2.7.37/v2.7.38 fixes remain intact).

## [2.7.38] - 2026-12-30

### Baseline-Relative & Per-ID Retirement Assertions for J1 Tests and `IOException` Match in `V2737_J1_C3` (1,037 Core Tests Full Pass)
- **`src/FTPDX.Core/UploadRecoveryJournal.cs`**:
  - Added read-only diagnostic helper `IsEntryTrackedInClaimLifecycleForTest(string entryId)` (no test-only clear helper; J1/R2 production logic and Schema 14 remain unchanged from v2.7.37).
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - Updated J1/R1/O1/R2-T04 lifecycle assertions to verify both zero net growth relative to test-start `baselineTracked` (unaffected by earlier xUnit tests that intentionally simulate mid-upload crashes without releasing) and per-ID absence via `IsEntryTrackedInClaimLifecycleForTest(id) == false`.
  - Aligned `V2737_J1_C3` save-failure assertions to `Assert.Throws<IOException>` matching `SaveDocumentStrictUnlocked`.
- All v2.7.37 J1/O1/R1/R2 production fixes, Journal Schema 14, and Manifest Schema 3 remain intact.

## [2.7.37] - 2026-12-29

### Fix v2.7.36 Review Finding J1 (P2) Safe Lifecycle Retirement of Claim Generation Records, Harden O1 Post-Publish `finally` Boundary & Expand Real-Path Integration Tests
- **J1 (P2) Reference-Counted Safe Retirement for Claim Generation Tracking (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - Consolidated `ActiveInProcessClaims`, `LatestIssuedClaimTokens`, and `PendingClaimReleaseRepairs` into a single `Dictionary<string, ClaimLifecycleState> LocalClaimStates` under `LocalClaimSync` tracking `LatestIssuedToken`, `ActiveToken`, `PendingRepairToken`, and `InFlightReleaseCount`.
  - Added `TryRetireClaimStateLocked` to retire entries immediately once `ActiveToken == 0 && PendingRepairToken == 0 && InFlightReleaseCount <= 0`, eliminating unbounded memory growth across repeated normal uploads while keeping `_nextLocalClaimToken` strictly monotonic.
  - `ReleaseClaimStrict` holds `InFlightReleaseCount` across `try/catch/finally` so delayed old catches cannot revive obsolete repairs and delayed outer `finally` blocks cannot unmark reclaimed entries.
  - Wired explicit claim tokens through `PreservedReuploadHandoverToken.PriorClaimToken` and `RenameItemAsync`/`DeleteItemAsync` `PathOperationLock`.
- **O1 (Supplement) Preserve Published Stage Across `finally` Release Fault (`FtpTransferEngine.cs`)**:
  - Added `onPublishedToMain` to `TryRecoverBlockingEntryForReuploadAsync`, firing immediately after `TEMP -> MAIN` `RenameAsync` succeeds so `UploadJobRemoteStage.PublishedPendingVerify` is preserved even if `finally` `ReleaseClaimStrict` throws.
- **Tests (1,030 -> 1,037 Core Tests)**: Added actual foreign-instance owner verification to `V2733_R2_T04` and 7 new tests covering J1 (C1–C6), R1 production `UploadPathsAsync`/`ExecuteJobsAsync` integration, and O1 real loopback `TryRecoverBlockingEntryForReuploadAsync` 3-way contrast.

## [2.7.36] - 2026-12-29

### Fix `V2733_R1_T06` & `V2733_O2_T13` Test Fixtures (1,030 Core Tests Full Pass, Production Code Unchanged)
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - `V2733_R1_T06`: Added `PostPublishVerifyStageTimeout = TimeSpan.FromSeconds(5)` on `SafeUploadRemoteOps` so `BoundedStageTimeoutExecutor.ExecuteAsync` takes the bounded production path catching `IOException` into `IsTransientDeferredRecoverable`.
  - `V2733_O2_T13`: Updated `CountDownTimeoutLockService` from `allowBeforeTimeout: 1` to `2` so both `LoadSnapshotIndexStrict()` calls succeed and lock timeout fires specifically on `DownloadPathOwnershipMap.BeginBatchCommitScope()`.
- Production code (`src/`, `MainForm.cs`), Journal Schema 14, and Manifest Schema 3 remain unchanged from v2.7.34 / v2.7.35.

## [2.7.35] - 2026-12-29

### Fix CS0117 Test Build Error in `Schema13UpgradeCompatibilityTests.cs` (Production Code Unchanged)
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - Removed nonexistent `AutoRecoveryMode` initializer on `SafeUploadRemoteOps` in `V2733_R1_T06` (resolving CS0117) and passed `effectiveRecoveryMode: AutoRecoveryMode.Standard` to `ExecuteSafeUploadCoreAsync`.
- Production code (`src/`, `MainForm.cs`), Journal Schema 14, and Manifest Schema 3 remain unchanged from v2.7.34.

## [2.7.34] - 2026-12-29

### Fix CS0841 Local Variable Declaration Order in `FtpTransferEngine.cs`
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Moved the `postCommitJournalKind` / `postCommitJournalMsg` propagation from `if (!dispatchAllowed)` (before declaration, causing CS0841) to its intended `if (retryRes.AbortedByLimitForRequeue)` branch, restoring the `journalFatalFlag` check in `if (!dispatchAllowed)`.
- Preserves all v2.7.33 R2/R1/O1/O2 fixes, Journal Schema 14, Manifest Schema 3, and all 1,030 Core tests.

## [2.7.33] - 2026-12-29

### Resolve All v2.7.32 Deep Review Findings (R2, R1 P2x2 + O1, O2) & Expand Regression Tests
- **R2 (P2) Generation-Scoped Claim Token Management for Release, Repair & Reclaim (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - Replaced entry-ID-only active/pending repair maps with monotonic per-claim tokens (`ActiveInProcessClaims`, `LatestIssuedClaimTokens`, `PendingClaimReleaseRepairs` under `LocalClaimSync`) while preserving full Journal Schema 14 / Schema 13 compatibility.
  - Re-claim (`TryClaimForRecoveryStrict`, `TryClaimForManualResolutionWithTokenStrict`, `RegisterNewStrict`, `RegisterNewReplacingPreservedReuploadStrict`) atomically invalidates stale pending repairs after durable save and returns the new `claimToken`.
  - `RepairPendingClaimReleasesUnlocked` skips active or superseded claims and removes only token-matched entries after durable save; `ReleaseClaimStrict(entryId, expectedClaimToken)` and `UnmarkActiveInProcess(entryId, expectedClaimToken)` protect active re-claims from delayed old releases and delayed outer `finally` blocks across all engine callers.
- **R1 (P2) Propagate Common Journal Stop From Post-Publish Defer + Release Fault to Pool (`TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - Linked `ExecuteJobsAsync`'s `dispatchStopCts` directly into `RunManagedWorkerPoolWithSlotAsync` via `externalDispatchStopToken` and `externalJournalFatalStateProvider` (kept separate from in-flight mutation `ct`).
  - Propagated `postCommitJournalKind` through `deferredReverifyRequested` and `AbortedByLimitForRequeue` returns, and reordered pool post-job handling so fatal stops (`IsAuthFatal`, `IsSecurityRejected`, `IsJournalFatal`, external stop) take precedence over `DeferForReverify` and `RequeueJob`.
- **O1 (Supplement) Propagate `PublishedToMain` Stage From Resume-From-TEMP Deferrals (`AutoRecovery2Engine.cs` / `FtpTransferEngine.cs`)**:
  - Added `ReuploadPreRecoveryResult.PublishedToMain` so only confirmed post-swap resume deferrals advance `UploadJobRemoteStage` to `PublishedPendingVerify`.
- **O2 (Supplement) Separate Download Start Lock Failure From Post-Download Ownership Finalization Failure (`FtpTransferEngine.cs` / `MainForm.cs` / `MainWindow.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - Added `TransferResult.DownloadOwnershipStartFailed` and `msg.transfer_download_ownership_start_blocked` (JA/EN) so start-time lock failures never display the post-download "files saved" warning.
- **Tests (1,023 -> 1,030 Core Tests)**: Added 7 regression tests covering R2 (T01–T04), R1 (T06–T07), O1 (T11), and O2/F4 overlapping scopes (T12–T13) in `Schema13UpgradeCompatibilityTests.cs`.

## [2.7.32] - 2026-12-29

### Harden Loopback FTP Test Server Against Concurrent Rename Races on macOS (3-OS Core 1,023 Full Pass)
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - Hardened `StartMinimalLoopbackFtpServer` to match `AutoCommand2Tests` (per-entry `try/catch` on `MLST`/`SIZE`/`MDTM`/`MLSD`/`LIST` against concurrent `.ftpdxtmp` renames across 4 parallel workers, `MDTM` handler, `LIST` flag stripping, explicit data stream disposal, `leaveOpen: true`, and 120s server timeout), preventing mid-command control-socket drops that caused a 30s stall (`19/20`) on macOS.
- **`src/FTPDX.Core/TransferPerformanceEngine.cs`**:
  - Removed duplicate `Volatile.Read(ref journalFatalFlag) == 0` check at line 2231.
- Journal Schema 14, Manifest Schema 3, and all v2.7.28 F1–F5 fixes and 1,023 Core tests remain intact.

## [2.7.31] - 2026-12-29

### Fix `totalJobCount` in `V2728_F1` Test Fixture (1,023 Core Tests Full Pass, Production Code Unchanged)
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - Changed `totalJobCount: 1` to `totalJobCount: 2` in `V2728_F1_PreConnectThrottleWait_WakesImmediatelyOnJournalFatal_ZeroSecondConnect` so `RunManagedWorkerPoolWithSlotAsync` spawns both Worker A and Worker B (`Math.Min(fixedMaxWorkers, totalJobCount)`).
- Production code (`src/`, `MainForm.cs`), Journal Schema 14, and Manifest Schema 3 remain unchanged from v2.7.28–v2.7.30.

## [2.7.30] - 2026-12-29

### Fix `V2728_F1` & `V2728_F5` Test Fixtures (1,023 Core Tests Full Pass, Production Code Unchanged)
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - `V2728_F1_PreConnectThrottleWait_WakesImmediatelyOnJournalFatal_ZeroSecondConnect`: Kept the channel empty with `initialStaggerMs: 0` until Worker A has connected and Worker B is deterministically blocked inside pre-connect `waitIfGloballyThrottledAsync` before dispatching job 0.
  - `V2728_F5_DownloadFilteredAsync_FlushAndSidecarFailures_PreserveFilesAndSurfaceFinalizationFailure`: Updated downloaded file verification paths to match `BuildSafeLocalPath(localBaseDir, "/site/a.txt")` (`localDir/site/a.txt`).
- Production code (`src/`, `MainForm.cs`), Journal Schema 14, and Manifest Schema 3 remain unchanged from v2.7.28 / v2.7.29.

## [2.7.29] - 2026-12-28

### Fix Test Build Errors & `V2728_F3` Two-Stage Mock in `Schema13UpgradeCompatibilityTests.cs` (Production Code Unchanged)
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - Added `using FluentFTP;` (resolving CS0103 for `FtpStatus`).
  - Qualified `FtpTransferEngine.JobLifecycleState` (resolving CS0246 / CS0103 / CS1503) and fixed `UploadedStreamSha256Record` constructor arguments to match its exact signature (resolving CS1739).
  - Updated `V2728_F3` mock to track `stagedOld` across `RenameAsync`/`CheckMainExistsAsync` and use `CountDownTimeoutLockService` so `UpsertStrict(OldCleanupPending)` succeeds and only `ReleaseClaimStrict` in `finally` hits the injected lock timeout.
- Production code (`src/`, `MainForm.cs`), Journal Schema 14, and Manifest Schema 3 remain unchanged from v2.7.28.

## [2.7.28] - 2026-12-28

### Resolve All 5 P2 Issues From v2.7.27 Deep Review (F1–F5) & Expand Regression Tests
- **F1 (P2) Propagate Common Journal Stop to Pre-Connect Waits & Internal Dispatch Gate (`TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - Wired `dispatchCt` into initial stagger, pre-connect throttle, and worker connect with post-connect fatal-stop checks, and added `dispatchStopCts` to `TryAcquireTransferDispatchGateAsync` so waiting workers wake immediately without cancelling already-started remote mutations.
- **F2 (P2) Separate Unsent Held, Post-Transmission Uncertain & Published-Pending-Verify (`FtpTransferEngine.cs` / `MainForm.cs` / `MainWindow.cs` / `lang/*.json`)**:
  - Added monotonic `UploadJobRemoteStage` tracking (emitting `UploadStor` before `UploadTempAsync`, including 0-byte uploads), `CollectUnfinishedJobsWithSafetyFlagsDetailed`, `TransferResult.PostTransmissionUncertainCount` / `PublishedPendingVerifyCount`, and WinForms/Desktop breakdown (`msg.transfer_journal_uncertain_suffix`).
- **F3 (P2) Structured Notification & Deferred Claim Repair for Standalone `ReleaseClaimStrict` Faults (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - Added `PendingClaimReleaseRepairIds` + `RepairPendingClaimReleasesStrict()` (also invoked in `PreflightCheckAndMigrateStrict` / `FinalizeBatchUnderCrossProcessLockUnlocked`) and `SafeUploadRemoteOps.OnPostCommitJournalFault` so completed files stay `Completed` while propagating `IsJournalFatal` to stop unsent jobs.
- **F4 (P2) Separate Local Batch Scope Ownership From External Lock Finalization (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - Decoupled `_localActiveBatchScopeCount` / `_localActiveBatchCommitScopeCount` from `_pendingBatchFinalization` / `_pendingBatchCommitFinalization` in both `UploadRecoveryJournal` and `DownloadPathOwnershipMap` so an `End` lock failure never leaks depth or disables future batch finalizations.
- **F5 (P2) Surface Download Ownership Metadata Finalization Failures to Results & Both GUIs (`FtpTransferEngine.cs` / `MainForm.cs` / `MainWindow.cs` / `lang/*.json`)**:
  - Replaced silent `catch { }` on `dlOwnershipBatchScope.Dispose()` (and protected `BeginBatchCommitScope`) with `TransferResult.DownloadOwnershipFinalizationFailed` / `DownloadOwnershipFinalizationError` and dedicated WinForms/Desktop status (`msg.transfer_download_ownership_warning`) while preserving saved files.
- **Tests (1,017 -> 1,023 Core Tests)**: Added 6 targeted F1–F5 regression tests in `Schema13UpgradeCompatibilityTests.cs`.

## [2.7.27] - 2026-12-28

### Narrow `UploadRecoveryJournal.ExecuteWithLock` Exception Wrapping (Fix `V2310_P1_03`) & Clear 5 `CS8602` Warnings
- **`src/FTPDX.Core/UploadRecoveryJournal.cs`**:
  - Added `enteredAction` tracking in `ExecuteWithLock` so only lock-acquisition failures (`!enteredAction`: `TimeoutException`, `IOException`, `UnauthorizedAccessException`) are wrapped into `NonRetryableTransferException(JournalLoadFailureKind.IoOrPermissionError)`, allowing exceptions thrown by callbacks/test hooks inside `action()` (such as `OnBeforeAtomicPreservedHandoverSaveForTest`) to propagate with their original type (`V2310_P1_03_AtomicHandover_ReuploadPendingToReuploadLinked_CrashBeforeSavePreservesPrior_AndResumeDetectsMainTampering`).
  - Existing `IoOrPermissionError` classifications on dir prep, `.bak` copy, primary/WAL/generation I/O operations remain unchanged.
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Added a defensive `transferPoolSummary ??= new ManagedWorkerPoolSummary(...)` immediately after the `try/finally` block in `ExecuteJobsAsync`, clearing all 5 `CS8602` nullable warnings.
- All v2.7.26 N1–N6 fixes (1,017 Core tests, 47 Windows tests, 2 Linux Secret Service tests, Journal Schema 14, Manifest Schema 3) remain intact.

## [2.7.26] - 2026-12-28

### Resolve All 6 P2 Issues From v2.7.25 Deep Review (N1–N6) & Expand Regression Tests
- **N1 (P2) Prevent Stale Local Flag From Deleting Another Process's Current-Gen WAL (`UploadRecoveryJournal.cs`)**:
  - Removed blind WAL deletion based on `_walAppendBlockedByStaleWalFile` in `EndBatchScopeStrict`; always invalidates cache and reloads latest primary + WAL under cross-process lock, compacting any current-gen records appended by another process before cleanup.
- **N2 (P2) Guarantee Durable `Flush(true)` Before Remote Archive Rename (`UploadRecoveryJournal.cs`)**:
  - Added `requireDurableFlush` to `SaveDocumentStrictUnlocked` and passed `forceCompactWal: true, requireDurableFlush: true` from `TryCommitReservedOldRemotePathStrict` so archived old path + `OldStagedPending` are durably flushed before `RenameAsync(MAIN, OLD)` even on size-unchanged batch uploads.
- **N3 (P2) Uniform Structured Classification for `.bak` Copy, Dir Prep & Mutex Timeout (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - Classified `ExecuteWithLock` lock timeouts/raw I/O exceptions and `SaveDocumentStrictUnlocked` dir-prep/`.bak` copy failures as `JournalLoadFailureKind.IoOrPermissionError`, and prevented `ReleaseClaimStrict` failures in `finally` from masking primary exceptions.
- **N4 (P2) Wake Waiting Workers, Block Post-Stop Jobs & Separate Journal Hold From True Deferred Expiry (`TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - Added `stopNewDispatchCts` inside `RunManagedWorkerPoolWithSlotAsync` (and immediate `pipelineProducerCts.Cancel()` on `journalFatal`), waking idle channel/throttle/deferred waits, re-checking fatal stop flags immediately after awaits before invoking `processJobAsync`, and keeping pre-deadline deferred items as held instead of `DeferredReverifyExpired`.
- **N5 (P2) Protect `BeginBatchScope` Acquisition Inside `try/finally` Cleanup & Result Return (`FtpTransferEngine.cs`)**:
  - Moved upload/download batch scope acquisition inside `try/finally` so mutex failures cleanly cancel/drain producers, heartbeat, and pooled clients and return a structured `BlockedByJournal` `TransferResult` with all unsent jobs held.
- **N6 (P2) Scoped Multi-Window Auto-Turbo Exclusion for Long Recovery Preservation (`TransferPerformanceMonitor.cs` / `FtpTransferEngine.cs`)**:
  - Added `BeginRecoveryPreservationScope()` backed by `_activeRecoveryPreservationCount` so every window (including across forced stabilization resets) overlapping an active preservation is excluded until the first completely clean window after all scopes dispose.
- **Tests (1,011 -> 1,017 Core Tests)**: Added 6 targeted regression tests covering N1–N6 in `Schema13UpgradeCompatibilityTests.cs`.

## [2.7.25] - 2026-12-28

### Fix Atomic Window Baseline Initialization in `V2723_Perf` Test (1,011 Core Tests Full Pass, Production Code Unchanged)
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - Initialized the atomic performance window baseline (`forceResetOnly: true`) at `t=0` before recording recovery-preservation overhead in `V2723_Perf_RecoveryPreservationExcludesWindow_AndUnrelatedRiskyEntryStillUsesWalFastAppend`.
- Production code (`src/`, `MainForm.cs`), Journal Schema 14, and Manifest Schema 3 remain unchanged from v2.7.24.

## [2.7.24] - 2026-12-28

### Fix 2 Build Errors (CS1061 ×2) in `FtpTransferEngine.cs` and `Schema13UpgradeCompatibilityTests.cs`
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Replaced undefined `jobSourceState.HasTransmittedAnyBytes` at line 32629 with `prevRep > 0 || (jobSourceState != null && jobSourceState.ProofState != UploadSourceProofState.NotYetTransmitted)` and guarded null `jobSourceState` safely.
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - Fixed `win.HadRetryOrRollback` -> `win.HasRetryOrRollbackInWindow` in `V2723_Perf_RecoveryPreservationExcludesWindow_AndUnrelatedRiskyEntryStillUsesWalFastAppend`.
- All v2.7.23 R1–R6 fixes, Auto-Turbo recovery-preservation window exclusion, and Journal WAL/fsync optimizations (1,011 Core tests, 47 Windows tests, 2 Linux Secret Service tests, Journal Schema 14, Manifest Schema 3) remain intact.

## [2.7.23] - 2026-12-28

### Resolve All 6 P2 Issues From v2.7.22 Review (R1–R6) + 2 Real-Device Performance Optimizations
- **R1 (P2) Prevent WAL Generation Mixing When Old WAL Deletion Fails (`UploadRecoveryJournal.cs`)**:
  - Added `_walAppendBlockedByStaleWalFile` across migration, normal compaction, and cold replay so new-generation records are never appended into an undeleted stale WAL file.
- **R2 (P2) Batch-Wide Hold & Guaranteed Final Result on Mid-Transfer Journal Failures (`UploadRecoveryJournal.cs` / `TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - Tagged all generation sidecar, current WAL read/parse/integrity, and WAL append exceptions with `JournalLoadFailureKind`, propagated `IsJournalFatal` through worker pool to `TransferResult`, and captured `EndBatchScopeStrict` disposal errors into the returned `TransferResult` so completed counts and held queues are never lost.
- **R3 (P2) Dedicated Journal-Held UI Status in WinForms & Desktop (`MainForm.cs` / `MainWindow.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - Added `msg.transfer_journal_held` (JA/EN) and handled `res.BlockedByJournal` before zero-file and 100%-complete checks in both UIs (and preserved flags across `MergeOneTimeAutoRetryResult`).
- **R4 (P2) Early Journal Preflight in `RetryFailedItemsAsync` & `ExecutePreparedJobsAsync` (`FtpTransferEngine.cs`)**:
  - Executed common journal preflight before remote pre-scan and backup across all upload entry points, eliminating wasted `MLST`/`LIST`/`RETR`/`STOR` on unhealthy journals.
- **R5 (P2) Off-UI-Thread Async Journal Preflight (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - Added `PreflightCheckAndMigrateAsync(ct)` keeping Mutex acquisition, read/backup/migration, and release on a single background thread.
- **R6 (P2) Fail-Closed Pre-Migration Bundle Preservation (`UploadRecoveryJournal.cs`)**:
  - Replaced silent `TryPreservePreMigrationBundleUnlocked` with `PreservePreMigrationBundleStrictUnlocked`, verifying copy sizes and keeping all original files untouched on failure.
- **Performance Optimization #1: Auto-Turbo Recovery-Preservation Window Exclusion (`TransferPerformanceMonitor.cs` / `FtpTransferEngine.cs`)**:
  - Added `RecordRecoveryPreservationOverhead()` so evaluation windows containing past-recovery `RETR` preservation bursts do not trigger false Auto-Turbo downscales.
- **Performance Optimization #2: Journal WAL 3.0 Eligibility & fsync Reduction (`UploadRecoveryJournal.cs`)**:
  - Scoped risky-entry WAL bypass to the mutated entry itself so unrelated persisted `ManualReviewRequired` entries do not disable WAL 3.0 fast-append for normal uploads, and reserved full `Flush(true)` for migrations, forced compactions, and non-batch writes.
- **Tests (1,005 -> 1,011 Core Tests)**: Added 6 regression tests covering R1, R2, R4, R5, R6, Auto-Turbo window exclusion, and WAL fast-append with unrelated risky entries.

## [2.7.22] - 2026-12-28

### Fix `Host`/`User` Consistency in `Schema13UpgradeCompatibilityTests.cs` Fixture (1,005 Core Tests Full Pass, Production Code Unchanged)
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - Updated `LegacyEntry` helper to accept `host`, `port`, and `user` so `Host`/`Port`/`User` match `ResourceKey` (`other-host.example|21|other`) when resolved by `UploadRecoveryJournal.ResolveEntryResourceKey`.
- Production code (`src/`, `MainForm.cs`), Journal Schema 14, and Manifest Schema 3 remain unchanged from v2.7.21.

## [2.7.21] - 2026-12-28

### Fix Test Build Errors (CS7036 ×2) & Cross-Platform I/O Test in `Schema13UpgradeCompatibilityTests.cs`
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - Fixed `new UploadOverwritePolicy { AlwaysOverwrite = true }` -> `new UploadOverwritePolicy(alwaysOverwrite: true)` at lines 293 and 313 (resolving CS7036 ×2).
  - Updated `SharedLockIoError_IsClassifiedAsIoOrPermissionError_NotCorrupt` to use `FileShare.None` on Windows and a deterministic directory-at-path open failure on macOS/Linux.
- **`src/FTPDX.Core/UploadRecoveryJournal.cs`**:
  - Tagged `PathExistsOrThrowIfInaccessible` exceptions with `JournalLoadFailureKind.IoOrPermissionError`.
- All v2.7.20 Schema 14 upgrade, lossless Schema 13 + WAL migration, and preflight fixes (1,005 Core tests, 47 Windows tests, 2 Linux Secret Service tests) remain intact.

## [2.7.20] - 2026-12-28

### Fix Real-Device Full Upload Failure (Legacy Schema 13 Compatibility Defect & Shared Journal Error Amplification)
- **Upgrade to Schema 14 with Lossless Auto-Migration for Both Shipped Schema 13 Layouts + WAL (`src/FTPDX.Core/UploadRecoveryJournal.cs`)**:
  - Added frozen DTOs and WAL records for both pre-v2.7.8 Schema 13 (47 properties, without `OriginJobId`: `UploadJournalEntryV13Pre278`) and v2.7.8–v2.7.19 Schema 13 (48 properties, with `OriginJobId`: `UploadJournalEntryV13WithOriginJobId`).
  - Advanced `UploadJournalDocument.CurrentSchemaVersion` to `14` with `WrittenByAppVersion` persistence; verifies primary & pending WAL (`U` / `D`) against each layout's authentic serialization before migrating to Schema 14 without inventing `OriginJobId` on pre-v2.7.8 records.
  - Preserves pre-migration bundles under `migration_backups/` and enforces crash-safe write ordering (flushed primary -> flushed generation sidecar -> old WAL deletion).
- **Structured Journal Diagnostics & Verified Diagnostic Copies (`src/FTPDX.Core/UploadRecoveryJournal.cs`)**:
  - Added `JournalLoadFailureKind` distinguishing `UnsupportedFutureSchema`, `JsonSyntaxError`, `IntegrityHashMismatch`, `InvalidSchemaStructureOrEnum`, `GenerationMismatch`, `MissingPrimaryWithHistoryTrace`, `WalParseError`, `WalIntegrityMismatch`, and `IoOrPermissionError`.
  - Stopped misclassifying I/O/permission errors and future schemas as corruption, verified diagnostic `.corrupt` copy success before reporting backup paths, and deduplicated repeated copies of unchanged corrupt files.
- **Batch-Level Journal Preflight & Elimination of 774-File Failure Amplification (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - Wired `UploadRecoveryJournal.PreflightCheckAndMigrateStrict()` into `ConnectAsync`, `UploadPathsAsync` (before remote `MLST` pre-scan and backup), and `ExecuteJobsAsync`.
  - Valid legacy journals auto-migrate in place and proceed directly to upload; unreadable shared journals stop once with `TransferResult.BlockedByJournal = true`, `HeldCount = N`, `Failed = 0`, and all unsent jobs retained in `CanceledItems` for immediate resume after repair.
- **New Upgrade & E2E Compatibility Suite (995 -> 1,005 Core Tests)**:
  - Added `tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs` (10 tests covering both Schema 13 layouts, empty primary + legacy `U` WAL, `D` WAL, invalid checksum, future schema, sharing-violation I/O error, crash before WAL delete, and real loopback FTP upload batch block + repair + full upload completion).

## [2.7.19] - 2026-12-28

### Resolve All 5 Issues From v2.7.18 Deep Review (N1–N5 P2×5) & Expand Integration Tests
- **N1 (P2) Bounded Quarantine, Force-Dispose & Concurrency Cap for Abandoned Fresh Probes (`FtpTransferEngine.cs`)**:
  - Added `QuarantineStandaloneClientBounded`, `MaxActiveAbandonedFreshProbes = 4`, and exclusive ownership transfer (`TryClaimFreshOwnership`) so abandoned fresh-probe clients are force-disposed strictly once within the bounded ceiling with balanced connection accounting even when underlying I/O never returns.
- **N2 (P2) Detach & Quarantine Hung Browse Client During Capability-Probe Cleanup Drain (`FtpTransferEngine.cs`)**:
  - Wired `onAbandonedPendingTask` into both existence check and `DeleteFileAsync` inside `DrainPendingCapabilityProbeCleanupDetailedAsync`, aborting further ticket calls immediately and detaching `_browseClient` inside `DrainCapabilityProbeCleanupOnBrowseClientAsync` so subsequent browse calls always acquire a healthy connection.
- **N3 (P2) Scope `InFlightPathOperationGuard` by `(resourceKey, canonicalRemotePath)` (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - Added `BuildScopedKey(resourceKey, canonicalRemotePath)` across upload, post-publish verify, OLD cleanup, capability probe, and cleanup drain so server A's quarantined `/index.html` never defers server B's `/index.html` while preserving protection across reconnects and engine instances for the same resource.
- **N4 (P2) Canonical Path Contract & Legacy Virtual Ticket Migration for WebDAV Cleanup (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - Added explicit `PathFormatVersion` (`0` = legacy virtual, `2` = canonical) to `CapabilityProbeCleanupTicket`, unifying storage/guarding on `ToCanonicalRemotePath` and converting at the client boundary via `TryToVirtualRemotePath` so non-root WebDAV base paths (`/dav` + `/folder` and `/dav` + `/dav/folder`) match exact HTTP URIs and migrate legacy tickets safely.
- **N5 (P2) Lossless, Fail-Closed, Cross-Process-Locked Cleanup Store (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - Removed silent 256-ticket eviction, separated per-drain cap (`MaxTicketsPerDrainPass = 32`) from lossless persistence, added `PlatformServices.CrossProcessLock` + `Flush(true)` atomic saves, prevented corrupt/unreadable JSON from being overwritten as empty, and prevented capability probe `STOR` from starting when ticket persistence fails.
- **CI & Tests (990 -> 995 Core Tests, 47 Windows Tests + Linux Secret Service TRX Artifact Upload)**.

## [2.7.18] - 2026-12-28

### Fix Missing `onDeferredQueueCountChanged` Notification in Idle Deferred Drain Loop (990 Core Tests Stable Across All 3 OSes)
- **`src/FTPDX.Core/TransferPerformanceEngine.cs`**:
  - Fixed `RunManagedWorkerPoolWithSlotAsync` idle-worker deferred drain loop (L2203–2235) to invoke `onDeferredQueueCountChanged` whenever `deferredItems` count changes due to expiration, promotion, cancellation, or auth/security stop (eliminating stale `liveDeferredQueueCount` in production and the timing-dependent failure in `V275_P1_02` on macOS).
- All v2.7.16–v2.7.17 F1–F7 fixes (990 Core tests, 47 Windows tests, Core & Windows TRX artifact uploads, Journal Schema 13, Manifest Schema 3) remain intact.

## [2.7.17] - 2026-12-28

### Fix 2 Build Errors (CS0103 / CS0120) in `FtpTransferEngine.cs`
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Replaced `_client` with `_browseClient` (guarded by `_browseLock` only when pending cleanup tickets exist) in `ConnectAsync` capability-probe cleanup draining (resolving CS0103).
  - Changed `_inFlightPathGuard` to `private static readonly InFlightPathOperationGuard` (matching `_directOverwriteCapabilityCache`) for access from `DrainPendingCapabilityProbeCleanupAsync` and `ProbeDirectOverwriteRenameCapabilityOnceAsync` (resolving CS0120).
- All v2.7.16 F1–F7 fixes (990 Core tests, 47 Windows tests, Windows TRX artifact upload, Journal Schema 13, Manifest Schema 3) remain intact.

## [2.7.16] - 2026-12-28

### Resolve All 7 Issues From v2.7.15 Deep Review (F1 P1×1, F2–F7 P2×6) & Expand Integration Tests
- **F1 (P1) Prevent Late Adoption of Expired Fresh Probe Client (`TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - Added lock-synchronized `LeaseVersion` / `AdvanceLeaseVersion()` and atomic `TryReplaceIfCurrentAndVersionAsync(expectedCurrent, expectedLeaseVersion, newClient, isStillAuthorized)` to `WorkerClientSlot<TClient>`.
  - Tracked per-probe adoption tickets across `UploadFileAtomicSafeAsync`, `EnsureMainStillAbsentBeforeFinalSwapAsync`, and `ExecuteJobsAsync`, immediately revoking adoption and releasing `_freshSwapProbeGate` on timeout, cancellation, or attempt end so late fresh probes never dispose or replace a subsequent job's active connection.
- **F2 (P2) Transfer `PendingTask` Ownership & Quarantine Before Throwing on User Cancel (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - Added `onAbandonedPendingTask` to `BoundedStageTimeoutExecutor.ExecuteAsync`, invoking unobserved-fault registration and quarantine handoff *before* `userCt.ThrowIfCancellationRequested()` whenever an operation remains non-cooperatively running, preventing `finally` cleanup from calling `DeleteFileAsync` on hung clients.
- **F3 (P2) Link `userCt` to Pre-Publish TEMP Resume Probes & Guard Rename (`FtpTransferEngine.cs`)**:
  - Linked `prePublishCts = CreateLinkedTokenSource(userCt, reuploadBudgetCts.Token)` across all pre-Rename checks in `TryRecoverBlockingEntryForReuploadAsync` and enforced `userCt.ThrowIfCancellationRequested()` immediately before `RenameAsync`, while preserving bounded post-rename safety completion once `RenameAsync` has been issued.
- **F4 (P2) Enforce `allowSharedParentListing: false` on Re-Backup `afterProbe` & Download Final Skip (`FtpTransferEngine.cs`)**:
  - Explicitly passed `allowSharedParentListing: false` to `afterProbe` in `VerifyOrRebackupBeforeOverwriteAsync` and `liveProbe` in download final skip verification.
- **F5 (P2) Restore Single-RPC 5-Arg `ProbeRemoteFileMetadataAtomicAsync` for SFTP, WebDAV & S3 (`RemoteStorageClients.cs`)**:
  - Implemented the 5-argument `ProbeRemoteFileMetadataAtomicAsync` overload on `SftpRemoteStorageClient`, `WebDavRemoteStorageClient`, and `S3RemoteStorageClient`, restoring single-RPC dispatch (`LSTAT` / `PROPFIND` / `HEAD` = 1, `FromSingleAtomicCommand = true`) through `IRemoteStorageClient`.
- **F6 (P2) Preserve Upload Byte Credit Across Worker Requeue (`FtpTransferEngine.cs`)**:
  - Kept upload `jobReportedStreamBytes[jobIndex]` intact across `AbortedByLimitForRequeue` so subsequent verify-only completion (`PublishedAndVerified`) never double-counts measured bytes or fabricates retried bytes.
- **F7 (P2) Persistent Capability-Probe Cleanup Tickets & Production Reclaimer (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - Implemented crash-safe persistent `CapabilityProbeCleanupStore` (`capability_probe_cleanup_tickets.json`, bounded to 256 entries, exponential backoff, `DirectoryConflict` hold) and wired `DrainPendingCapabilityProbeCleanupAsync` (coordinated with `_inFlightPathGuard.IsPathQuarantined`) into production `ConnectAsync`.
- **CI & Tests (985 -> 990 Core Tests, 47 Windows Tests + Windows TRX Artifact Upload)**.

## [2.7.15] - 2026-12-28

### Fix Authentic Backup Snapshot Fixture in `V2712_R3` Case (3b) (985 Core Tests Full Pass, Production Code Unchanged)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Created an authentic backup snapshot fixture (`{snapDir}/manifest.json`, `files/` subdirectory, `LocalBackupSnapshotDir`, and `LocalBackupManifestPath`) in `V2712_R3_*` case (3b) as required by `UpdateBackupManifestAfterAutoRecoveryStrict`, verifying `.bak` `RETR` re-acquisition to `c2.php.recovered_*`, SHA-256 match, `manifest.json` update, and zero `DELE` on `.bak`.
- Production code (`src/`, `MainForm.cs`), Journal Schema 13, and Manifest Schema 3 remain unchanged from v2.7.14.

## [2.7.14] - 2026-12-28

### Fix 3 Test Build Errors (CS1739 / CS1061 ×2) in `AutoRecovery3Tests.cs`
- **`src/FTPDX.Core/TransferPerformanceMonitor.cs`**:
  - Exposed `internal long MeasuredThroughputBytes => Interlocked.Read(ref _measuredThroughputBytes);` for direct verification in unit tests.
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Fixed parameter name `alreadyReportedBytes:` -> `alreadyStreamedBytes:` in `RecordFileCompleted` (resolving CS1739).
  - Updated assertions from `rep.DetailedDiagnostics!.RetriedBytes` / `MeasuredThroughputBytes` to `rep.RetriedBytes`, `mon.MeasuredThroughputBytes`, and `rep.DetailedDiagnostics!.LogicalTransferredBytes` (resolving CS1061 ×2).
- All v2.7.12–v2.7.13 R1–R7 fixes (985 Core tests, 47 Windows tests, TRX artifact upload, Journal Schema 13, Manifest Schema 3) remain intact.

## [2.7.13] - 2026-12-28

### Fix 2 Build Errors (CS0019) & 2 Nullable Warnings (CS8602) in `FtpTransferEngine.cs`
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Fixed `TryRecoverBlockingEntryForReuploadAsync` pre-/post-swap PC backup re-acquisition (L12860 / L12900) to handle `LocalBackupRecoveryResult` from `recOps.TryRecoverLocalBackupFromOldAsync` (`TransientNetworkError`/`TransientIoError` -> `TransientDeferred`, `MatchedOriginal` + intact check -> proceed, otherwise `ManualReviewRequired`), resolving both CS0019 errors.
  - Added `existingClient != null` guards in `TryRollbackStagedOldFileAsync` (L28299) and `TryDeleteTempRemoteWithReconnectAsync` (L28339), resolving both CS8602 warnings and preventing null dereference when called with a quarantined `null` client.
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Expanded `V2712_R3_*` case (3) to verify both missing backup destination (`ManualReviewRequired`) and valid-destination backup re-acquisition from `.bak` via `RETR` (`PublishedAndVerified` + restored local backup SHA-256 + `.bak` retained with zero `DELE`).
- All v2.7.12 R1–R7 fixes (985 Core tests, 47 Windows tests, TRX artifact upload, Journal Schema 13, Manifest Schema 3) remain intact.

## [2.7.12] - 2026-12-28

### Resolve All 7 Issues From v2.7.11 Deep Review (R1–R4 P1×4, R5–R7 P2×3) & Expand Integration Tests
- **R1 (P1) Propagate Freshness Requirement (`allowSharedParentListing: false`) Through Atomic Probe & All Fallbacks (`RemoteStorageClients.cs` / `FtpTransferEngine.cs`)**:
  - Added `allowSharedParentListing` overload to `IRemoteStorageClient.ProbeRemoteFileMetadataAtomicAsync` and `FtpRemoteStorageClient`, enforcing fresh live checks across `ProbeMainMetadataAtomicAsync`, `CheckTempExistsAsync`, `VerifyOrRebackupBeforeOverwriteAsync`, `ReadLiveOverwriteMetadataAsync`, `ConfirmOverwriteIfExistsAsync(allowBatchCache: false)`, and `CheckRemoteFileExistsThreeStateAsync`.
  - Rejected stale coalesced / `StaleGeneration` listings in `FtpRemoteStorageClient.CheckFileExistsThreeStateAsync` instead of returning stale snapshots to callers.
- **R2 (P1) Align TEMP Resume Final MAIN Verification Order With Two-Stage Swap (`FtpTransferEngine.cs`)**:
  - Reordered `OldStagedConfirmed` TEMP resume to verify TEMP existence & size and required PC backup/preservation integrity *first*, then perform a fresh MAIN check immediately before `RenameAsync`, protecting third-party file D created during TEMP checks (`ManualReviewRequired`, `RNTO = 0`).
- **R3 (P1) Unify Post-Publish OLD Retention, Linked Preservation & Required PC Backup Handling (`FtpTransferEngine.cs`)**:
  - Enforced `RetainOnServerWhenNonAtomic` (zero `DELE`, records `RetainedServerAuxiliaryPaths`), `VerifiedCleanupForManagedAux` (blocks deletion on same-size different-content OLD), server archive + required PC backup re-acquisition/protection, and `TryWritePreservationOutcomeRecordStrict` before `RemoveStrict`.
- **R4 (P1) Immediate Client Quarantine & Revocation (`FtpTransferEngine.cs`)**:
  - Detached and quarantined hung clients immediately via `QuarantineClientImmediately` and blocked post-quarantine calls through `IsCurrentActiveClientQuarantined()` across capability-probe continuation, catch-block `IsMainConfirmedPresentAsync`, `TryDeleteTempWithReconnectAsync`, and `TryRollbackOldAsync`.
- **R5 (P2) Single Shared Total Deadline Across Entire Capability Probe (`FtpTransferEngine.cs`)**:
  - Bounded `STOR A`, `STOR B`, `Rename`, and cleanup under one shared deadline with `BoundedStageTimeoutExecutor`, sharing `Unknown` across concurrent workers, preventing parallel `DELE` on hung clients, and recording leftover remote temp paths in `_pendingCapabilityProbeCleanupPaths`.
- **R6 (P2) Transfer Upload Byte Credit Only Right Before Real New STOR (`FtpTransferEngine.cs`)**:
  - Preserved upload `jobReportedStreamBytes` across verify-only internal retries (rolling back only right before a real new `UploadFileAtomicSafeAsync`) and added terminal credit settlement for deferred expirations and unfinished canceled jobs.
- **R7 (P2) Separate Observer Attachment From Live Connection Counting & Extract `UiLogFlushLagTracker` (`FtpTransferEngine.cs` / `AutoRecovery3Engine.cs` / `MainForm.cs`)**:
  - Added `markConnected: false` to `AttachClientDiagnostics` for pre-connect fresh probes so failed connects never leak into live connection counts, moved normal worker decrement to post-`DisposeAsync`, and consolidated WinForms oldest-item log lag tracking into `UiLogFlushLagTracker`.
- **CI, Docs & Tests (979 -> 985 Core Tests, 46 -> 47 Windows Tests)**:
  - Added `allowOverwriteRename` mode to `StartLoopbackFtpServer`, 6 Core integration tests for R1–R7, 1 Windows `UiLogFlushLagTracker` test (T24), TRX artifact upload in `build-and-release.yml`, and updated the outdated `809 tests` wording in `README.en.md`.

## [2.7.11] - 2026-12-28

### Fix Test Preconditions in 2 Core Tests (979 Core Tests Full Pass, Production Code Unchanged)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `V275_P2_03_04_DirectOverwriteCapabilityCacheSingleFlight_AndAccurateConcurrentConnectionsAndWatchdogDiagnostics`: Passed `connectionGeneration: 1` in step (2) so the 8-worker Single-Flight check runs on a fresh generation instead of hitting step (1)'s v2.7.8 P2-02 30-second `Unknown` cooldown.
  - `V278_P1_02_TempResume_PreservesServerArchiveBakAndTrashFolderWithZeroDele_AndKeepsJournalOnUnknownManagedOld`: Updated the fault-injection hook in case (3) so that once the `._ftpdx_unkold3.ftpdxold` probe starts, parent-directory `MLSD`/`LIST` fallbacks also return `421`, ensuring true `RemoteFileExistence.Unknown` (plus added a zero-`DELE` assertion).
- Production code (`src/`, `MainForm.cs`), Journal Schema 13, and Manifest Schema 3 remain unchanged from v2.7.10.

## [2.7.10] - 2026-12-28

### Fix Policy Class Name in `AutoRecovery3Tests.cs` (Resolve CS0103 Across All 3 OSes)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Fixed `AutoCommand2PolicyEngine.Evaluate(...)` -> `AdaptiveCommandPolicy.Evaluate(...)` at line 6412 in `V278_P2_03_05_ProductionFtpClientUsesSharedParentListingOnAmbiguous550_AndNullableUiLogLagDiagnostics` (resolving CS0103).
- `FTPDX.Core` production code is unchanged; all 8 v2.7.8–v2.7.9 fixes (P1×3, P2×5, 979 Core tests, 46 Windows tests, Journal Schema 13, Manifest Schema 3) remain intact.

## [2.7.9] - 2026-12-28

### Fix `FTPDX.Core` Build Errors (Resolve CS0029 / CS1662 / CS8130 / CS4010 / CS0149 Across All 3 OSes)
- **`src/FTPDX.Core/AutoCommand2Engine.cs` / `src/FTPDX.Core/RemoteStorageClients.cs`**:
  - Added dedicated `ExistenceListingCoalescer` (`SingleFlightCoalescer<string, (FtpListItem[] Items, bool HasDotVisibility)>`) synchronized with all invalidation paths, properly deconstructed `(listed, wasCoalesced, isStillFresh)` from `ExecuteAsync`, and explicitly typed nullable tuple returns in `FtpRemoteStorageClient.CheckFileExistsThreeStateAsync` (resolving CS0029, CS1662, CS8130, CS4010).
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Replaced both immediately-invoked `await (async () => { ... })()` blocks in `EnsureTempReadyBeforeSwapAsync` with clean `if / else` blocks (resolving CS0149).
- All 8 v2.7.8 fixes (P1×3, P2×5, 979 Core tests, 46 Windows tests, Journal Schema 13, Manifest Schema 3) remain intact.

## [2.7.8] - 2026-12-28

### Resolve All 8 Issues From v2.7.7 Deep Review (P1×3, P2×5) & Add End-to-End Integration Tests
- **P1-01 Decouple Job Origin From Connection `OwnerSessionId` (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - Added immutable `OriginJobId` to `UploadJournalEntry` (Schema 13 backward-compatible; never overwritten by `TryClaimForRecoveryStrict` / `ReleaseClaimStrict`).
  - Restricted `PublishedAndVerified` STOR skipping to entries whose immutable `OriginJobId` matches the active job AND whose non-empty `ExpectedNewSha256` matches the current job's proven stream SHA-256, eliminating false success on same-size different-content new uploads on the same connection or claimed legacy entries.
- **P1-02 Preserve Server-Archived Old Files & Track Unknown OLD on TEMP Resume (`FtpTransferEngine.cs`)**:
  - Enforced `IsManagedInternalOldTempPath()` in the `OldStagedConfirmed` TEMP resume path so server-saved `.bak` and archive-folder copies are never deleted (`DELE = 0`).
  - Kept `OldCleanupPending` journal tracking whenever a managed `.ftpdxold` probe returns `Unknown` or `DirectoryConflict` or fails backup/preservation checks.
- **P1-03 Independent Single-Owner Client Quarantine Across All Outcomes (`AutoCommand2Engine.cs` / `FtpTransferEngine.cs`)**:
  - Decoupled connection health from file outcome via `OnActiveClientNeedsQuarantine` / `FlushQuarantinedClientIfNeeded`: even when OLD cleanup hangs non-cooperatively on a `Completed` file, or StrictSafe `PostPublishVerify` hangs, or user cancels, the client is detached and transferred with its real `PendingTask` to `QuarantineClientUntilCompleted()` (bounded force-dispose + single `onDisposed` callback).
- **P2-01 Enforce Stage Timeouts on TempVerify & FinalSwap Existence Probes (`FtpTransferEngine.cs`)**:
  - Routed post-STOR `VerifyUploadedTempSizeAsync`, `EnsureTempReadyBeforeSwapAsync`, and `EnsureMainStillAbsentBeforeFinalSwapAsync` through `BoundedStageTimeoutExecutor` with client quarantine on non-cooperative hangs.
- **P2-02 Generation-Scoped Single-Flight Capability Probe With Unknown Sharing & Bounded Cleanup (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - Upgraded `DirectOverwriteCapabilityCache` to share `Unknown` across concurrent workers with a 30s cooldown, scope entries by `(siteKey, connectionGeneration)`, rethrow fatal auth/security exceptions, bound `finally` cleanup within the 6s budget, and classify HTTP 429/503 & FTP 550 Permission denied strictly as `Unknown` (only HTTP 412 / non-permission FTP 550/553 as `ConfirmedUnsupported`).
- **P2-03 Wire Shared Parent Listing Into Production `FtpRemoteStorageClient` (`RemoteStorageClients.cs` / `FtpTransferEngine.cs`)**:
  - Connected `tryGetSharedParentListingAsync` via `MetadataCache` + `ListingCoalescer` in `FtpRemoteStorageClient.CheckFileExistsThreeStateAsync` for ambiguous 550 replies while disabling cached parent reuse (`allowSharedParentListing: false`) on mandatory live pre-swap checks.
- **P2-04 Eliminate Byte Double-Counting Across Deferred Re-Entry (`FtpTransferEngine.cs`)**:
  - Persisted per-job `jobReportedStreamBytes[jobIndex]` across deferred reverify re-entries so zero-re-STOR `PublishedAndVerified` completions never double-count `totalBytes` or `perfMonitor` throughput (rolling back to `RecordRetriedBytes` only when a genuine new upload attempt begins).
- **P2-05 Wire Oldest-Item UI Log Flush Lag & Fix Live Connection Accounting (`MainForm.cs` / `AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - Timestamped every `_logQueue` entry in `MainForm`, wired `OnTransferBatchResetUiLogLag` / `UiLogMaxFlushLagProvider` into `FtpTransferEngine` with nullable `UiLogMaxFlushLagSeconds` (`null` when unmeasured vs measured seconds).
  - Eliminated double-counting on fresh-probe client adoption, premature decrements on quarantine/idle return, attached wire telemetry before fresh-probe execution, always recorded probe duration in `finally`, and cleared `pendingPostVerifyPaths` on immediate failure.
- **Added 5 End-to-End Integration Tests (974 -> 979 Core Tests, 46 Windows Tests Preserved)**.

## [2.7.7] - 2026-12-28

### Fix Setup in 2 New v2.7.5 Integration Tests (974 Core Tests Full Pass, Production Code Unchanged)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `V275_P1_02_DeferredReverifyExpired_PreservesProvenSourceIdentityAndProofState`: Called `state.BeginExecutionAndSnapshot(...)` before `RecordAttemptStreamOutcome(...)` to match production execution order.
  - `V275_P2_01_CurrentSessionSwappedAndOldStagedResumeWithoutSecondStor_WhileLegacySessionStillReuploads`: Replaced the inline mini FTP server (which lacked `MLSD`/`LIST` handlers, causing a 20s timeout) with the shared `StartLoopbackFtpServer` + `faultInjectHook` `STOR` counter.
- Production sources (`src/`, `MainForm.cs`), Journal Schema 13, and Manifest Schema 3 remain unchanged from v2.7.6.

## [2.7.6] - 2026-12-28

### Fix 2 Build Errors in `FtpTransferEngine.cs` (Resolve CS0841 & CS0029 Across All 3 OSes)
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Moved the misplaced `if (observedResolutionConfirmedSwapped)` check out of the early `PathOperationLock` branch in `RecoverSinglePendingUploadCoreV2Async` to the final `RemoveStrict` completion block after the variable's declaration (resolving CS0841).
  - Fixed `await recOps.EnsureRemoteFileDeletedStrictAsync(...)` (which returns `Task`, not `Task<bool>`) in the `OldStagedConfirmed` resume path using `try`/`catch` to set `oldCleaned = false` on non-fatal deletion errors (resolving CS0029).
- All v2.7.5 improvements (P1×2, P2×4, 974 Core tests, 46 Windows tests, Journal Schema 13, Manifest Schema 3) remain intact.

## [2.7.5] - 2026-12-28

### Complete High-Speed Transfer & In-Batch Auto-Recovery Pathways (v2.7.4 Review P1×2, P2×4 Resolved)
- **P1-01 Eliminate False NotFound Classification on Ambiguous FTP 550 Replies (`FtpTransferEngine.cs`)**:
  - Removed ambiguous phrases (`Can't check for file existence`, `cannot stat`) from `IsExplicitPositiveFtpNotFoundMessage()` and introduced structured `Ftp550ReplyKind` classification (`ConfirmedNotFound`, `PermissionDenied`, `CommandUnsupported`, `AmbiguousOrStatUnavailable`).
  - Added `tryGetSharedParentListingAsync` fast strict resolution on ambiguous 550 replies so existing files are never misclassified as missing without incurring per-file `CWD`/`SIZE`/`MLSD` storms.
- **P1-02 Preserve Source Identity Proof on Deferred Reverify Expiration (`FtpTransferEngine.cs`)**:
  - Updated `onDeferredReverifyExpired` to call `UploadJobSourceIdentityState.BuildFailedItemSourceProof()` and preserve `SourceIdentity` (proven SHA-256) and `SourceProofState` on `FailedTransferItem`.
- **P2-01 Eliminate Redundant Re-Uploads (2nd STOR) After In-Batch Recovery (`AutoRecovery2Engine.cs` / `FtpTransferEngine.cs`)**:
  - Separated `ReuploadPreRecoveryOutcome` into `PublishedAndVerified`, `TempReadyForCommit`, `RolledBackNeedsUpload`, `CleanupOnly`, `TransientDeferred`, and `ManualReviewRequired`.
  - Distinguished current-session journals (`OwnerSessionId == activeSessionId`) from legacy prior-session entries: already-published verified files complete via `PublishedAndVerified` with zero 2nd `STOR`, and complete verified `TEMP` files in `OldStagedConfirmed` resume directly from final swap without re-uploading `TEMP`.
- **P2-02 Stage Timeouts, Non-Cooperative Hang Recovery & Single-Owner Client Quarantine (`AutoRecovery3Engine.cs` / `TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - Added `BoundedStageTimeoutExecutor`, `InFlightPathOperationGuard`, and `WorkerClientSlot.DetachWithoutDispose()`.
  - Applied stage timeout budgets across ExistenceProbe, PostPublishVerify (direct & two-stage), and TempCleanup, safely freeing workers even when a socket call ignores `CancellationToken`, handing the actual pending `Task` to `QuarantineClientUntilCompleted()` without double-disposal, and blocking only the quarantined path while non-conflicting files proceed.
- **P2-03 Accurate Performance Telemetry & Live Heartbeat Counters (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs` / `MainForm.cs`)**:
  - Replaced post-hoc synthetic peak connection counting with real-time open/close lifecycle tracking across all workers, reuses, reconnects, and recovery connections (`PeakConcurrentConnections`).
  - Attributed actual sent wire commands to the worker's live stage (`StageWireCommandCounts`).
  - Switched 5-second heartbeats to live pending post-verify and deferred queue counts, exported `WatchdogHeartbeatCount` and `WatchdogLongestLogSilenceSeconds` to the final report/JSON, and added `MaxObservedUiLogFlushLag` tracking in `MainForm`.
- **P2-04 Pre-Verified `StandardSafe` Direct Overwrite Rename Capability Cache (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - Added Single-Flight `DirectOverwriteCapabilityCache` and `ProbeDirectOverwriteRenameCapabilityOnceAsync()` using managed internal temp files (never user files), keeping transient errors as `Unknown` and only using direct rename when `ConfirmedSupported`.
- **Added Integration & Regression Tests (969 -> 974 Core Tests, 46 Windows Tests Preserved)**:
  - Corrected `V270_P1_04` ambiguous 550 assertions and added 5 comprehensive integration tests covering P1-01, P1-02, P2-01 (real loopback FTP zero-2nd-STOR), P2-02 (non-cooperative hang + single-owner quarantine + path isolation), and P2-03/P2-04.
- Journal Schema 13, Manifest Schema 3, GUI layouts, and manual recovery fixes remain preserved.

## [2.7.4] - 2026-12-28

### Preserve `InnerException` on `PostPublishVerify` Failures (969 Core Tests Full Pass)
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Preserved the underlying `IOException` / `OperationCanceledException` thrown by `VerifyPublishedMainSizeAsync` as `NonRetryableTransferException.InnerException` across both DirectSwap and TwoStage `PostPublishVerify` paths (improving failure diagnostics and passing `ExecuteSafeUploadCoreAsync_RecordsSubPhaseDurationsAndOutcomesOnExceptionAndCancellation`).
- All v2.7.0–v2.7.3 transfer speedups, 5-second watchdog heartbeats, stage-timeout socket quarantine, deferred reverify queue, Auto-Turbo 1-worker recovery, GUI fixes, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.7.3] - 2026-12-28

### Add Missing `using System.Diagnostics;` in `AutoRecovery3Tests.cs` (Resolve CS0103 Across All 3 OSes)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Added `using System.Diagnostics;` for `Stopwatch.StartNew()` in `V270_P1_02_03_StandardSafe_PostPublishVerifyTimeoutAndFinalSwapUnknown_MarkDeferredRecoverableAndPreserveOld` (resolving CS0103).
- All v2.7.0–v2.7.2 transfer speedups, 5-second watchdog heartbeats, stage-timeout socket quarantine, deferred reverify queue, Auto-Turbo 1-worker recovery, GUI fixes, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.7.2] - 2026-12-28

### Fix `AutoCommand2SessionContext.QuarantineClientUntilCompleted` Method Name (Resolve CS1061, 969 Core + 46 Windows Tests)
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Fixed the timed-out client quarantine call introduced in v2.7.1 (L30885) from `QuarantineClient(...)` to `autoCommand2Ctx.QuarantineClientUntilCompleted(clientSlot.Current, Task.CompletedTask)` (resolving CS1061).
- All v2.7.0 / v2.7.1 transfer speedup, watchdog heartbeat, stage-timeout socket isolation, deferred reverify queue, Auto-Turbo 1-worker recovery, GUI fixes, Journal Schema 13, and Manifest Schema 3 remain intact.

## [2.7.1] - 2026-12-27

### Post-v2.7.0 Deep Audit Hardening (Full Watchdog Wiring, Timed-Out Socket Quarantine, DirectSwap Parity & Windows Restore Test Fix)
- **`src/FTPDX.Core/FtpTransferEngine.cs`** (Complete `TransferStageWatchdog` Wiring & Idle Cleanup):
  - Wired `onStageChanged` through `UploadFileAtomicSafeAsync` to `stageWatchdog` across `SizeVerify`, `ExistenceProbe`, `FinalSwap`, `PostPublishVerify`, and `AutoRecovery`.
  - Added `stageWatchdog.TouchDataProgress(workerIdx)` in `streamProgress` and `stageWatchdog.MarkWorkerIdle(workerIdx)` in `processJobAsync`'s `finally` block so completed workers never linger as stale waits in 5-second heartbeats.
- **`src/FTPDX.Core/UploadRecoveryJournal.cs` / `TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`** (Timed-Out Client Socket Quarantine):
  - Added `RequiresClientReset` to `NonRetryableTransferException` and `RetryExecutionResult`. On `PostPublishVerify` stage timeout, the worker quarantines and disposes the potentially desynchronized control socket before taking the next file.
- **`src/FTPDX.Core/FtpTransferEngine.cs`** (DirectSwap Unverified Size Deferral Parity):
  - Aligned `StandardSafe` DirectSwap `directPublishedSz < 0` handling with two-stage deferral (`Swapped` + deferred reverify queue), while preserving immediate `ManualReviewRequired` under `StrictSafe`.
- **`tests/FTPDX.Tests/WindowsInstallerAndIntegrationTests.cs`** (Fix `UpdatedAtUtc` Snapshot After `UpsertStrict`):
  - Passed `entryOld.UpdatedAtUtc` / `entryTmp.UpdatedAtUtc` / `entryBadTmp.UpdatedAtUtc` captured *after* `UploadRecoveryJournal.UpsertStrict()` in `V270_P2_01_WindowsManualRecoveryRestore_...`.
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`** (968 -> 969 Core Tests):
  - Added `V271_StageTimeoutRequiresClientReset_DirectSwapUnverifiedSizeDefersInStandardMode_AndWatchdogIdleCleanup`.

## [2.7.0] - 2026-12-27

### Major High-Speed Transfer & In-Batch Auto-Recovery Overhaul Based on Real 757-File Plesk Telemetry (P1×5, P2×1 + 2 GUI Fixes)
- **P1-01 Eliminate Silent Transfer Hangs With Stage Watchdog, 5s Heartbeat & Stage Timeouts (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs` / `MainForm.cs`)**:
  - Added `TransferStageWatchdog` tracking per-worker stage, elapsed wait, and data progress, emitting 5-second aggregated `[転送状況]` heartbeat logs so transfers never go silent for minutes.
  - Added dynamic RTT-aware stage timeout budgets (`ComputeStageTimeoutBudget()`): large `UploadStor` / `DownloadRetr` transfers remain uncapped, while `PostPublishVerify` is bounded (5–10s in `StandardSafe`, 12–25s in `StrictSafe`).
  - Added UI log enqueue/flush timestamp tracking in WinForms `MainForm`.
- **P1-02 High-Speed `StandardSafe` Overwrite Fast Path (`FtpTransferEngine.cs`)**:
  - Disabled forced `PreferTwoStageOverwriteStaging` in `StandardSafe` when no local backup, server archive, or linked preservation is required — using atomic `TEMP -> MAIN` direct rename first and auto-learning servers that require two-stage fallback (`StrictSafe` preserves synchronous two-stage staging).
  - Decoupled slow `PostPublishVerify` timeouts in `StandardSafe` to the deferred verification queue while keeping `OLD` protected so workers immediately continue transferring remaining files.
- **P1-03 Activate In-Batch Auto-Recovery Deferred Reverify Queue (`UploadRecoveryJournal.cs` / `TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - Added `IsTransientDeferredRecoverable` and `DeferReverifyUntilUtc` to `NonRetryableTransferException` and `RetryExecutionResult`, routing `StandardSafe` `FinalSwapPreCheck` transient unknowns and `PostPublishVerify` timeouts directly to `ManagedWorkerPool`'s deferred reverify queue (`DeferForReverify = true`) while keeping real conflicts, mutations, and auth/security rejections permanently protected.
- **P1-04 Cut Redundant Auto-Command Verification Traffic (`FtpTransferEngine.cs`)**:
  - Eliminated the duplicate `getFileSizeAsync` (`SIZE`) call immediately following `fileExists == false` in `CheckRemoteFileExistsThreeStateFtpCoreAsync`.
  - Extended `IsExplicitPositiveFtpNotFoundMessage()` with Pure-FTPd / Plesk 550 not-found replies (`Can't check for file existence`, `cannot stat`) while keeping ambiguous/permission 550 strict.
  - Propagated `parentDirGuaranteedAccessible` into `CheckMainExistsWithFreshConnectionAsync` and recorded probe commands, peak concurrent connections, and per-stage command counts in `AutoRecovery3SessionDiagnostics`.
- **P1-05 Fix Auto-Turbo Recovery From Temporary 1-Worker Collapse (`TransferPerformanceMonitor.cs` / `FtpTransferEngine.cs`)**:
  - Updated `ThroughputAutoTurboOptimizer` to cleanly re-accelerate from a temporary 1-worker throttled state once clean completion windows resume (while strictly honoring confirmed server caps).
  - Separated single verification-probe timeouts from confirmed 421/429/503 server concurrency limits.
- **Integrated Remaining 2 GUI Fixes (`ThemePalette.cs` / `MainForm.cs` / `DesktopDialogs.cs`)**:
  - Fixed swapped `(cand.Kind, cand.RemotePath)` arguments in WinForms `btnRestoreSelected.Click` via named-argument `MainForm.InvokeManualRecoveryRestoreAsync()` (and converted all other `ResolveRecovery*Async` calls on Windows & Avalonia to named arguments).
  - Applied `InvalidateAndRefreshAfterRecoveryFailureCoreAsync()` across all 6 recovery mutation failure paths on both Windows and Avalonia so stale verification caches are immediately cleared and never resurrected even if reload fails.
- **Added Regression Tests (964 -> 968 Core Tests, 44 -> 46 Windows Tests)**:
  - Core: `TransferStageWatchdog` + dynamic budgets, `StandardSafe` `PostPublishVerify` timeout deferral, duplicate-`SIZE` elimination & Plesk 550 classification, and Auto-Turbo 1-worker recovery.
  - Windows (`FTPDX.Tests`): real loopback WebDAV + real `FtpTransferEngine` + real `UploadRecoveryJournal` test invoking production `MainForm.InvokeManualRecoveryRestoreAsync` for OLD/TEMP restore & TEMP size guard, plus mutation/reload failure cache invalidation tests.
- Journal Schema 13, Manifest Schema 3, TLS/SSH security guards, and popup layouts remain preserved.

## [2.6.45] - 2026-12-27

### Fix Avalonia Post-Text-Change Layout Measurement Timing & Stale Inspection Cache Invalidation on Failure (GUI P2×2, Core Engine Untouched)
- **P2-01 Eliminate Stale Pre-Layout Height Readings After Avalonia Warning/Detail Changes (`ThemePalette.cs` / `DesktopDialogs.cs`)**:
  - Added `measuredLayoutIsCurrent` parameter to `RecoveryAndDetailLayoutHelper.ComputeAvaloniaRecoveryPaneLayout()` so immediate text/visibility updates never trust stale pre-layout `Bounds.Height` values and instead use fresh wrapped-text estimates until Avalonia finishes measuring.
  - Wired coalesced post-layout `Dispatcher.UIThread.Post(..., DispatcherPriority.Background)` plus `SizeChanged` listeners on `hintScroll`, `lblHint`, `selectedPendingDetail`, `descScroll`, `actionWrap`, and `tabs` (with close/re-entrancy guards and the existing 12 DIP hysteresis band).
- **P2-02 Invalidate Stale Cached Inspection Results on Single & Batch Inspection Failure (`ThemePalette.cs` / `DesktopDialogs.cs` / `MainForm.cs`)**:
  - Added `InvalidateInspectionCacheOnSingleFailure()` and `InvalidateInspectionCacheOnBatchFailure()` to `RecoveryAndDetailLayoutHelper`.
  - Updated both WinForms (`MainForm.cs`) and Avalonia (`DesktopDialogs.cs`) so single inspection failures invalidate only the failed entry's `batchLiveStatuses` entry (without overwriting another selected entry's view) and batch failures invalidate all unverified targets, immediately syncing candidates, details, warnings, and action buttons so deselect/reselect never resurrects pre-failure status.
- **Added Regression Tests (962 -> 964 Core Tests, 43 -> 44 Windows Tests)**:
  - Core: non-resize short↔long warning compact switch ignoring stale pre-layout height + delayed measurement confirmation, plus single/batch/partial inspection failure cache invalidation & retry recovery tests.
  - Windows (`FTPDX.Tests`): real-HWND end-to-end test covering single failure invalidation, deselect/reselect non-resurrection, non-overwrite of another selected entry, batch failure invalidation, and retry recovery.
- **Core / Transfer Engine Unchanged**: `FtpTransferEngine.cs`, `RemoteStorageClients.cs`, and `TransferPerformanceEngine.cs` are byte-identical to v2.6.44 / v2.6.42 (`FtpTransferEngine.cs` untouched since v2.6.34); Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.44] - 2026-12-27

### Create Real Win32 `ListView` HWND for Selection Event Regression Test (962 Core + 43 Windows Tests, Core Engine Untouched)
- **`tests/FTPDX.Tests/WindowsInstallerAndIntegrationTests.cs`**:
  - Updated `V2643_WinFormsRecoveryBoundaryAndSelectionSync_EnforcesMinHeightsAtExactBoundary_PreventsStaleAsyncOverwrite_AndClearsOnDeselect` to force native HWND creation (`_ = lv.Handle; _ = lvCand.Handle; _ = txtDetail.Handle;`) and pump `Application.DoEvents()` so Win32 `SysListView32` raises `LVN_ITEMCHANGED` / `SelectedIndexChanged` during selection, stale async inspection guard, and deselection assertions.
- `FtpTransferEngine.cs`, `RemoteStorageClients.cs`, and `TransferPerformanceEngine.cs` remain byte-identical to v2.6.42 (`FtpTransferEngine.cs` untouched since v2.6.34); all v2.6.43 GUI fixes, Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.43] - 2026-12-27

### Align Compact Recovery Threshold With Minimum-First Height Allocation & Sync Async Inspection / Selection State (GUI P2×2, Core Engine Untouched)
- **P2-01 Consistent Compact Threshold & Minimum-First 3-Pane Height Allocation (`ThemePalette.cs` / `DesktopDialogs.cs`)**:
  - Updated `DialogLayoutPolicy.ComputeResponsiveRecoveryPaneHeights()` and `RecoveryAndDetailLayoutHelper.ComputeRecoveryPaneLayout()` to reserve practical minimum heights first (72 / 72 / 54 × scale) and distribute only the surplus via 40% / 38% / 22%, guaranteeing all 3 panes meet their minimums whenever normal mode is active (e.g., 198px @ 100% -> 72 / 72 / 54).
  - Added `ComputeAvaloniaRecoveryPaneLayout()` accounting for actual/estimated warning, detail strip, description, and footer heights with a 12 DIP hysteresis band and re-entrancy guard, re-evaluating layout even when warning/detail visibility changes without window resize.
- **P2-02 Synchronize Async Inspection Results & Selection State (`ThemePalette.cs` / `DesktopDialogs.cs` / `MainForm.cs`)**:
  - Added `ShouldApplyAsyncInspectionResultToView()`, `ResolveReloadSelectedEntryIndex()`, and `ResolveCompactPendingRecoveryDetail()`.
  - Updated both Avalonia (`DesktopDialogs.cs`) and WinForms (`MainForm.cs`) so stale async inspection results for entry A arriving after switching to entry B update cache only without overwriting B's view, deselection clears stale warnings/candidates/details, reload re-selects the same entry ID if still present, and compact subtab switches sync the detail strip.
- **Added Regression Tests (960 -> 962 Core Tests, 42 -> 43 Windows Tests)**:
  - Core: exact boundary sweep (`minTotal - 1`, `minTotal`, `minTotal + 1`) across 100%/150%/200%/250%, Avalonia long-warning non-resize compact switch + hysteresis stability, stale async inspection guard, same-ID reload re-selection, and compact subtab detail sync.
  - Windows (`FTPDX.Tests`): real-HWND height sweep verifying all 3 panes >= 72/72/54 in normal mode + 5-button containment, stale async inspection guard, and deselection clearing on real `ListView`.
- **Core / Transfer Engine Unchanged**: `FtpTransferEngine.cs`, `RemoteStorageClients.cs`, and `TransferPerformanceEngine.cs` are byte-identical to v2.6.42 (`FtpTransferEngine.cs` untouched since v2.6.34); Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.42] - 2026-12-27

### Fix S3 Test Method Name (`DeleteFileAsync`) & Refine Physical 200% DPI Test Coordinates (960 Core + 42 Windows Tests)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Fixed 2 calls in `V2641_P2_01_S3ServerErrorXmlAndCopyObjectErrorXml_NeverMisclassifyFreeformServerMessageAsSecurityRejection` from `DeleteItemAsync` to `S3RemoteStorageClient.DeleteFileAsync(...)` (resolving CS1061).
- **`tests/FTPDX.Tests/WindowsInstallerAndIntegrationTests.cs`**:
  - Split compact viewport verification in `V2641_WinFormsProductionRecoveryLayoutCore_...` into both 600×340@100% (96 DPI) and physical 1220×580@200% (192 DPI) matching real WinForms coordinates.
- `FtpTransferEngine.cs` remains byte-identical to v2.6.34; all v2.6.41 fixes, Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.41] - 2026-12-27

### Structured S3 Server Message Separation, Compact Tabbed Recovery Mode & Unified Selection Detail Sync (P2×3)
- **P2-01 Eliminate Security Rejection False Positives From S3 Freeform Server Error Messages (`RemoteStorageClients.cs` / `TransferPerformanceEngine.cs`)**:
  - Added structured `HttpStatusCode`, `ProtocolErrorCode`, and `ServerMessage` fields to `RemotePathOperationIOException`, separating display messages from classification metadata.
  - Added `S3RemoteStorageClient.IsS3AuthenticationErrorCode()` and `ParseCopyObjectResultXmlDetailed()` so both `ThrowIfS3ErrorAsync()` and `CopyObject` Error XML classify S3 auth codes structurally while keeping freeform `<Message>` text out of security-rejection heuristics.
  - Excluded `RemotePathOperationIOException` from freeform keyword matching in `TransferPerformanceEngine.IsStructuredOrTransportSecurityRejection()` (while still traversing `InnerException` for wrapped `AuthenticationException` / `RemoteSecurityRejectionException`).
- **P2-02 Automatic Compact Tabbed Mode for Recovery Dialog on Tiny / High-DPI Viewports (`ThemePalette.cs` / `MainForm.cs` / `DesktopDialogs.cs`)**:
  - Added `RecoveryAndDetailLayoutHelper.ComputeRecoveryPaneLayout()`: keeps the existing 3-pane layout on spacious viewports and switches to a 3-subtab compact layout only when practical minimum heights (72/72/54 × scale) cannot fit (e.g., 1280×720@200%/250%).
  - Wrapped WinForms `ShowPendingRecoveryDialog` description in a bounded scrollable `descHost` and added lossless `ApplyPendingRecoveryLayoutCore()` reparenting the same controls across normal ↔ compact switches; mirrored in Avalonia `DesktopDialogs.cs`.
- **P2-03 Synchronize Full-Path Detail Strips Across Selection Clear, Reload, Tab Switch & Verification (`ThemePalette.cs` / `DesktopDialogs.cs`)**:
  - Added `ResolveDetailStripState()` / `ResolvePendingRecoveryDetail()` and unified detail syncing across Transfer Preview, Pending Recovery/Candidates, and Retained Preservation History so stale details immediately clear and collapse on deselection, empty reload, recovery completion, or tab switch, and refresh in-place after retained history re-verification.
- **Strengthened Regression Tests (958 -> 960 Core Tests, 41 -> 42 Windows Tests)**:
  - Core: real loopback S3 500 `InternalError` XML with whitespace host-key/cert-validation `<Message>` vs 403 `ExpiredToken`, CopyObject Error XML parsing, compact layout threshold, and detail sync state tests.
  - Windows (`FTPDX.Tests`): real-HWND test calling production `MainForm.ApplyPendingRecoveryLayoutCore` with real long description and all 5 action buttons across JA/EN normal (900×620@100%) ↔ compact (600×340@200%) transitions.
- `FtpTransferEngine.cs` remains byte-identical to v2.6.34; Auto-Recovery 3.0, Auto-Command 2.0, Auto-Pipeline, Auto-Turbo, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.40] - 2026-12-27

### Fix Tiny-Viewport Recovery Pane Height Clamping & WinForms `TabControl` Real-HWND Layout Test (958 Core + 41 Windows Tests)
- **`src/FTPDX.Core/ThemePalette.cs`**:
  - Fixed `DialogLayoutPolicy.ComputeResponsiveRecoveryPaneHeights()` so very small viewports (< 90px usable height) no longer inflate `usable` to 90px and squeeze the docked Entries list; panes now strictly partition actual usable height (40% / 38% / 22%).
- **`MainForm.cs`**:
  - Added explicit `tabPending.PerformLayout()` after updating `lvCandidates.Height` and `txtDetail.Height` inside `SyncPendingRecoveryPaneHeights()`.
- **`tests/FTPDX.Tests/WindowsInstallerAndIntegrationTests.cs`**:
  - Updated `V2638_WinFormsRecoveryDialogLayout_KeepsEntriesCandidatesDetailAndFooterButtonsVisibleAtCompactHighDpiHeight` to create real Win32 HWNDs for `TabControl` and `TabPage` (`tabs.Handle`, `tabPending.Handle`) and call `tabPending.PerformLayout()` so `TCM_ADJUSTRECT` sizes the tab page before measuring.
- `FtpTransferEngine.cs` remains untouched (identical to v2.6.34); all v2.6.38 S3/WebDAV structured exception fixes, Recovery/Avalonia layout improvements, Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.39] - 2026-12-27

### Align WebDAV 207 Listing Tests With `RemotePathOperationIOException` Subclass (958 Core + 41 Windows Tests)
- **`tests/FTPDX.Core.Tests/CoreSafetyAndRecoveryTests.cs`**:
  - Updated 2 exact-type `Assert.Throws<IOException>` assertions (`WebDavListing_207SelfFolder403Or423OrMissingSelf_ThrowsErrorInsteadOfEmptyFolder` and `WebDavListing_207SelfFolderMissingResourceTypeOrFileType_ThrowsIOExceptionInsteadOfEmptyFolder`) to `Assert.Throws<RemotePathOperationIOException>` + `Assert.IsAssignableFrom<IOException>` to match the v2.6.38 structured path-separated exception thrown by `ParsePropfindListingDetailedXml()`.
- All v2.6.38 S3/WebDAV structured exception fixes, Recovery/Avalonia layout improvements, untouched `FtpTransferEngine.cs`, Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.38] - 2026-12-27

### Structured S3/WebDAV Path Exceptions & Adaptive Recovery / Avalonia Narrow-Width Layout Hardening (P2×3)
- **P2-01 Migrate Remaining S3 & WebDAV Path-Bearing Exceptions to `RemotePathOperationIOException` (`RemoteStorageClients.cs` / `TransferPerformanceEngine.cs`)**:
  - Converted 14 remaining path-bearing `IOException` throws (S3 CopyObject XML/dest/size/ETag verification, WebDAV 207 Multi-Status validation, WebDAV listing parsing, WebDAV rename) to `RemotePathOperationIOException`, separating structured error `Reason` from `RemotePath`.
  - Extended `PathSuffixAfterColonRegex` to also strip bucket-prefixed S3 paths (`mybucket/assets/...`) on unstructured exceptions while preserving genuine certificate, host-key, and plaintext-downgrade security stops.
- **P2-02 Adaptive Viewport Allocation for Pending Recovery, Transfer Preview & Site Protection (`ThemePalette.cs` / `MainForm.cs` / `DesktopDialogs.cs`)**:
  - Added `DialogLayoutPolicy.ComputeResponsiveRecoveryPaneHeights()` and applied proportional height allocation to WinForms `ShowPendingRecoveryDialog` (plus `retainedBar.WrapContents = true` and dynamic wrap tracking) so Entries, Candidates, and Detail panes stay usable at 1280×720@200% while preserving spacious defaults on large monitors.
  - Replaced Avalonia `lvEntries` fixed `Height = 170` with proportional Star rows + draggable `GridSplitter` + bounded scrollable headers/warnings across Pending Recovery, Transfer Preview, and Site Protection dialogs.
- **P2-03 Avalonia Narrow-Width SFTP Key Row, List Full-Path Viewing & Wrapped Dynamic Button Text (`DesktopDialogs.cs`)**:
  - Stacked SFTP private key `TextBox` full-width above a `WrapPanel` for Browse/Clear buttons and added `TextWrapping.Wrap` to all Protocol Advanced labels (including WebDAV base path hint).
  - Enabled horizontal scrolling (`ScrollBarVisibility.Auto`) and selectable full-path detail strips on all 5 list views (Transfer Preview top/files, Pending Recovery entries/candidates, Retained Preservation history).
  - Added `SetButtonText()` to update `TextBlock.Text` in-place so dynamically toggled buttons (`btnVerifyFullAsync`) retain `TextWrapping.Wrap`.
- **Added Regression Tests (956 -> 958 Core Tests, 40 -> 41 Windows Tests)**:
  - Core: bucket-prefixed whitespace S3 path & WebDAV 207 Multi-Status / PROPFIND non-misclassification test, and `ComputeResponsiveRecoveryPaneHeights` compact/wide/250% DPI test.
  - Windows (`FTPDX.Tests`): real-HWND compact-height Recovery dialog layout test verifying non-collapsed Entries/Candidates/Detail panes and non-overlapping footer buttons.
- `FtpTransferEngine.cs` remains untouched (identical to v2.6.34); Auto-Recovery 3.0, Auto-Command 2.0, Auto-Pipeline, Auto-Turbo, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.37] - 2026-12-27

### Fix WinForms Dialog Position Clamping Before Handle Creation & Real-HWND Regression Test (956 Core + 40 Windows Tests)
- **`MainForm.cs`**:
  - Fixed `ApplyResponsiveDialogBoundsCore()` so position clamping (`dlg.Location` into `workingArea`) always runs when `allowShrinkToFit` is true, regardless of whether the Win32 handle has been created yet.
- **`tests/FTPDX.Tests/WindowsInstallerAndIntegrationTests.cs`**:
  - Updated `V2635_WinFormsGuiRegression_ButtonBoundsContainmentNonOverlap_LocationChangedSameDpiShrink_LongHeaderAndJaEnNarrowCheckbox` to force real Win32 HWND creation (`_ = moveDlg.Handle`, `_ = btnDlg.Handle`) instead of `CreateControl()` (which is a no-op on hidden forms), verifying full 4-edge containment on real HWNDs.
- All v2.6.35 Core whitespace-path fixes, 3-OS popup/installer layout hardening, Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.36] - 2026-12-27

### Fix Language Switch Method Name in Windows GUI Regression Test (`LocalizationManager.SetLanguage` — 956 Core + 40 Windows Tests)
- **`tests/FTPDX.Tests/WindowsInstallerAndIntegrationTests.cs`**:
  - Fixed 2 calls in `V2635_WinFormsGuiRegression_ButtonBoundsContainmentNonOverlap_LocationChangedSameDpiShrink_LongHeaderAndJaEnNarrowCheckbox` from `LoadLanguage` to `LocalizationManager.SetLanguage(...)` (resolving CS0117).
- All v2.6.35 Core whitespace-path fixes, 3-OS popup/installer layout hardening, Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.35] - 2026-12-27

### Core Whitespace-Path Security Classification Fix & 3-OS Popup / Installer Boundary Hardening (P2×4)
- **P2-01 Eliminate Security Rejection False Positives on Whitespace File Paths (`RemoteStorageClients.cs` / `TransferPerformanceEngine.cs`)**:
  - Introduced `RemotePathOperationIOException : IOException` separating `Reason` from `RemotePath`, and migrated WebDAV `PropfindSingleDetailedAsync` 4xx to `RemoteProtocolRejectionException` and 5xx / malformed-response / S3 server errors to `RemotePathOperationIOException`.
  - Updated `StripPathAndFileNameTokensForSecurityCheck()` to strip full whitespace-containing paths (e.g., `/assets/my host key backup.txt`, `/docs/old certificate validation notes.pdf`, `/documents/古い 証明書検証 資料.pdf`) prior to token splitting.
- **P2-02 Same-DPI Multi-Monitor Move & Display/Work-Area Change Tracking (`ThemePalette.cs` / `MainForm.cs` / `DesktopDialogs.cs` / `installer/SetupForm.cs`)**:
  - Added `DialogMonitorSignature` and `DialogLayoutPolicy.HasMonitorOrWorkAreaChanged()` with re-entrancy guards so dialogs shrink and clamp cleanly when moved to a smaller same-DPI monitor or when display settings/work area change without redundant drag recalculations.
  - Wired `LocationChanged` + `SystemEvents.DisplaySettingsChanged` (unsubscribed on close/dispose) in WinForms (`MainForm.cs`, `SetupForm.cs`), and `PositionChanged` + `Screens.Changed` (unsubscribed on close) in Avalonia (`DesktopDialogs.cs`).
- **P2-03 Narrow-Width Control Clamping, Dialog-Own DPI, Button Wrapping & Installer Responsive Footer (`MainForm.cs` / `DesktopDialogs.cs` / `installer/SetupForm.cs`)**:
  - Removed forced minimum widths larger than available parent width in `MainForm.ApplyWrappingSizeToCheckableControl` and `AttachDialogWrapTracking`, switched to dialog-own `DeviceDpi`, and added `ClampFooterButtonsToPanelWidth()`.
  - Enabled wrapped button captions in Avalonia `DesktopDialogs.MakeButton`, converted all remaining horizontal `StackPanel` footers and Chmod/Recovery rows to `WrapPanel`, and updated `SetupForm.cs` footer buttons to `WrapContents = true` with automatic vertical 2-row stacking on narrow/high-DPI screens.
- **P2-04 Prevent Long Headers From Squeezing Body & Action Buttons (`MainForm.cs` / `DesktopDialogs.cs`)**:
  - Moved variable-length headers, warning banners, and ZIP progress summaries into unified scrollable bodies across Strict Upload Confirm, Upload Confirm, and ZIP Progress dialogs (both WinForms and Avalonia) while pinning action buttons and progress bars at the bottom.
- **Strengthened Regression Tests (954 -> 956 Core Tests, 39 -> 40 Windows Tests)**:
  - Core: whitespace-path security classifier + real WebDAV PROPFIND 403/500 test, and `DialogMonitorSignature` change-detection test.
  - Windows (`FTPDX.Tests`): full 4-button `Bounds` containment & non-overlap verification, real `LocationChanged` same-DPI shrink test, long-header scrollable body + pinned footer non-overlap test, and JA/EN narrow-width 200% DPI checkbox wrap verification.
- Auto-Recovery 3.0, Auto-Command 2.0, Auto-Pipeline, Auto-Turbo, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.34] - 2026-12-27

### Fix WinForms Multi-Line CheckBox & RadioButton Wrapping (`ApplyWrappingSizeToCheckableControl` — 954 Core + 39 Windows Tests)
- **`MainForm.cs`**:
  - Real Windows Forms CI layout testing caught that WinForms `CheckBox` / `RadioButton` with `AutoSize = true` + `MaximumSize` still clips at single-line height (22px).
  - Added `ApplyWrappingSizeToCheckableControl()` using `TextRenderer.MeasureText(..., TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl)` with `AutoSize = false` and `ContentAlignment.TopLeft` alignment so long captions genuinely wrap to multiple lines and dynamically adjust on resize/DPI change.
  - Applied uniformly across `AttachDialogWrapTracking()` and all WinForms dialog checkboxes/radios (Upload Confirm, ZIP Extract, Site Protection, INI Import/Export, Overwrite Confirm, Remote Archive, Chmod).
- **`tests/FTPDX.Tests/WindowsInstallerAndIntegrationTests.cs`**:
  - Updated `V2632_WinFormsDialogLayout_ClampsToSmallAndHighDpiWorkingArea_AndWrapsLongCheckboxAndFourButtonsWithoutClipping` to exercise `MainForm.ApplyWrappingSizeToCheckableControl` directly (verifying multi-line wrap when narrow and height shrink when widened).
- All v2.6.32 Core P2×2 fixes, Avalonia/Installer responsive layout improvements, Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.33] - 2026-12-27

### Fix Missing `FluentFTP.Exceptions` Import in Core Regression Test (954 Core + 39 Windows Tests)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Added `using FluentFTP.Exceptions;` to resolve CS0246 for `FtpCommandException` and `FtpAuthenticationException` in `V2632_P2_01_SecurityRejectionClassifier_DoesNotMisclassifyFileNamesOrPaths_WhilePreservingRealRejections`.
- All v2.6.32 Core P2×2 fixes, 3-OS popup/installer responsive layout improvements, Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.32] - 2026-12-26

### Core P2×2 Fixes & Unified 3-OS Popup / Installer Responsive Layout Overhaul (P2×6)
- **P2-01 Eliminate Filename/Path False Positives in Security Rejection Classification (`RemoteStorageClients.cs` / `TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - Added structured `RemoteSecurityRejectionException` (`CertificateValidationFailed`, `HostKeyVerificationFailed`, `PlaintextDowngradeBlocked`) and migrated TLS/FTPS plaintext-downgrade blocks to it.
  - Unified `IsSecurityRejectionConnectError()` and `IsSessionFatalAuthOrSecurityException()` to prioritize structured exception types, exclude file/command protocol exceptions from keyword matching, and strip path/filename tokens so paths like `/assets/certificate.png`, `/js/fingerprint.js`, and `/documents/証明書.pdf` never trigger session-wide security stops.
- **P2-02 Propagate S3 Bucket-Root `HEAD` Auth Expiration (`RemoteStorageClients.cs`)**:
  - Updated `S3RemoteStorageClient.CheckDirectoryExistsStrictlyAsync()` bucket-root `HEAD` handling to run `ThrowIfS3ErrorAsync()` on non-2xx/non-404 replies so `401` and `403 ExpiredToken` propagate as `RemoteAuthenticationException`, while per-bucket `403 AccessDenied` remains `RemoteDirectoryExistence.Unknown`.
- **P2-03 Unified Working-Area & High-DPI Dialog Clamping (`ThemePalette.cs` / `DesktopDialogs.cs` / `MainForm.cs`)**:
  - Added shared `DialogLayoutPolicy` in `FTPDX.Core` enforcing `Min <= Initial <= Max <= WorkingArea` across all resolutions and DPI scales (100%–250%).
  - Updated Avalonia `DesktopDialogs.CreateBaseDialog` (logical DIP clamping via screen working area / scaling + `Opened`/`ScalingChanged` re-clamp) and WinForms `MainForm.ApplyResponsiveDialogBounds` across all 18 WinForms popups.
- **P2-04 Eliminate Text Clipping Across All Popups (`DesktopDialogs.cs` / `MainForm.cs`)**:
  - Converted fixed-height / non-scrolling popups (Overwrite, Input/Password, INI Import/Export, Chmod, Remote Archive, Strict Confirm, Upload Confirm) to resizable dialogs with scrollable bodies, fixed footers, and selectable wrapped paths.
- **P2-05 Eliminate Horizontal Clipping on Buttons, CheckBoxes & RadioButtons (`DesktopDialogs.cs` / `MainForm.cs`)**:
  - Enabled `WrapContents = true` in WinForms `CreateDialogButtonPanel`, migrated Avalonia dialog footers and Chmod/Protocol rows to `WrapPanel`, and enabled full text wrapping on long CheckBox/RadioButton captions (including the INI export weak-key warning).
- **P2-06 ZIP Extraction Progress & Windows Installer Sizing (`MainForm.cs` / `DesktopDialogs.cs` / `installer/SetupForm.cs`)**:
  - Separated summary status and scrollable/selectable current entry path in both WinForms and Avalonia ZIP progress dialogs with pinned progress bar and Cancel button.
  - Updated `SetupForm.cs` with strict working-area clamping (`ComputeClampedInstallerBounds`) supporting shrinking across monitors/DPI changes while keeping body scrollable and action buttons visible.
- **Added Regression Tests (951 -> 954 Core Tests, 37 -> 39 Windows Tests)**:
  - Core: P2-01 path non-misclassification, P2-02 S3 bucket-root `HEAD` auth vs access-denied, P2-03 `DialogLayoutPolicy` matrix (1280×720..3840×2160 × 100%..250%).
  - Windows (`FTPDX.Tests`): real WinForms working-area clamping, monitor shrink, 4-button wrap footer, and long checkbox wrap verification.
- Auto-Recovery 3.0, Auto-Command 2.0, Auto-Pipeline, Auto-Turbo, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.31] - 2026-12-26

### Fix Regression Test Nested Type Qualification & Option Parameter Name (951 Core Tests)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Qualified 3 occurrences of `FtpTransferEngine.AutoRecoveryRemoteOps` and fixed the `AutoRecovery2Options` named parameter to `InitialReverifyDelayMs` in `V2630_P2_02_MidSessionAuthAndSecurityRejections_PropagateThroughProbesClientsOnDemandAndFastTempFallback_WithoutBreakingNormalTransientRecovery` (resolving CS0246 / CS1739 across all 3 OSes).
- All v2.6.30 P2-01 / P2-02 production fixes, Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.30] - 2026-12-26

### Auto-Recovery 3.0 Targeted P2×2 Fixes (Manual Retry Origin After Auto-Retry Failure & Fatal Auth/Security Propagation Through Recovery Probes)
- **P2-01 Update Retry Origin on Manual Retry After Unattended Auto-Retry Failure (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - Updated `AttachPreservedSourceIdentityToRetryJob()` so an explicit `TransferRetryOrigin.ManualUserRetry` always updates `job.RetryOrigin` to `ManualUserRetry` regardless of prior origin (`NormalOrUnattended` or `UnattendedAutoRetry`), while preserving `ExpectedSourceIdentity`, SHA-256 verification, `IsExplicitlyApprovedManualRetry`, and unattended auto-retry blocking across both WinForms and Avalonia UIs.
- **P2-02 Propagate Definitive Auth & Security Rejections Across Probes, Clients, On-Demand Recovery & Fast-Temp Fallback (`src/FTPDX.Core/FtpTransferEngine.cs` / `src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - Added `IsSessionFatalAuthOrSecurityException()` to strictly distinguish definitive authentication failures (530 / 401 / S3 token or key errors / SFTP auth failure) and certificate/host-key/plaintext-downgrade rejections from transient I/O errors (421 / 450 / timeout) and per-file permission denials (403 / 550).
  - Propagated fatal auth/security exceptions without swallowing to `Unknown` across `SafeProbeAsync`, `ProbeVerifiedSizeWithBoundedReverifyAsync`, `ProbeRemoteSha256WithBoundedReverifyAsync`, `ResolveRemoteFileSha256StrictAsync`, `TryExecuteFullCandidatePreservationReuploadCoreAsync`, `TryRecoverBlockingEntryForReuploadAsync`, `UploadTempWithFastPathGuardCoreAsync`, and FTP / SFTP / WebDAV / S3 existence & metadata probes so `HandleSessionFatalAuthOrSecurityStopAsync` fires consistently.
  - Extended S3 `ThrowIfS3ErrorAsync` to also inspect `x-amz-err-code` headers on empty-body `HEAD` responses for auth expiry codes (`ExpiredToken`, etc.) while keeping per-file `403 AccessDenied` separate.
- **Added 2 Comprehensive Regression Tests (949 -> 951 Core Tests in `AutoRecovery3Tests.cs`)**:
  - `V2630_P2_01_AutoRetryFailureFedDirectlyIntoManualRetry_UpdatesOriginAndResolvesJournalWhilePreservingSha256AndAutoRetryBlock`.
  - `V2630_P2_02_MidSessionAuthAndSecurityRejections_PropagateThroughProbesClientsOnDemandAndFastTempFallback_WithoutBreakingNormalTransientRecovery`.
- Auto-Recovery 3.0, Auto-Command 2.0, Auto-Pipeline, Auto-Turbo, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.29] - 2026-12-26

### Fix `V2627_P2_01` Test Setup for Synchronous Connect-Time 530 & TLS Rejection (949 Core Tests)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Fixed `V2627_P2_01_ConnectTimeAndManualBatchRecovery_SuppressBackgroundResumeOnAuth530AndSecurityRejection` where seeding all 36 entries as low-priority `OldCleanupPending` caused `deferLowPriorityWhenLarge` to defer all entries before opening a recovery connection; seeding entry #0 as high-priority `OldStagedConfirmed` (+ 35 deferred low-priority entries) ensures connect-time synchronous recovery connects, hits 530, and suppresses background recovery launch.
  - Updated `StartLoopbackExplicitFtpsServer` to consume `ClientHello` before sending the TLS 1.2 `bad_certificate` fatal alert and isolated per-subtest TLS attempt counters for deterministic cross-OS behavior on Windows, macOS, and Linux.
- All v2.6.27 P1-01 / P2-01 / P2-02 / P2-03 production fixes, Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.28] - 2026-12-26

### Fix Regression Test Method Name (`RunOnDemandAutoRecoveryAsync` — 949 Core Tests)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Fixed `V2627_P2_01_ConnectTimeAndManualBatchRecovery_SuppressBackgroundResumeOnAuth530AndSecurityRejection` to invoke the actual `FtpTransferEngine.RunOnDemandAutoRecoveryAsync(reevaluateManualReview: true, log: ..., ct: ...)` method (resolving CS1061 across all 3 OSes).
- All v2.6.27 P1-01 / P2-01 / P2-02 / P2-03 fixes, Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.27] - 2026-12-26

### Auto-Recovery 3.0 Final Hardening (P1×1, P2×3 — Unified Fallback Guard, Fatal Stop & Manual Retry Origin)
- **P1-01 Guard Fast-Temp Upload Fallback on Non-Success Status & Separate `BytesRead` from `HashedBytes` (`RemoteStorageClients.cs` / `AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - Separated `BytesRead` from `HashedBytes` in `HashingReadStream` and added `BytesRead` + `HasAnyBytesRead` to `UploadedStreamSha256Record` across FTP, FTPS, SFTP, WebDAV, and Amazon S3 so partial reads remain tracked even if seek disables linear hashing.
  - Consolidated `UploadTempAsync` into `UploadTempWithFastPathGuardCoreAsync`, blocking fallback to `UploadFileAsync` on *both* exceptions and non-`Success` return values (e.g., `FtpStatus.Failed`) whenever `HasAnyBytesRead` is true, preserving source proof for engine-level safety checks.
- **P2-01 Unify Fatal Auth / Security Stop Across Connect-Time & Manual Batch Recovery (`FtpTransferEngine.cs` / `TransferPerformanceEngine.cs`)**:
  - Wired `FatalAuthFailed || FatalSecurityRejected` from `RecoverPendingJournalEntriesAsync` to `HandleSessionFatalAuthOrSecurityStopAsync` in both `ConnectAsync` and `RunOnDemandAutoRecoveryAsync`, preventing background recovery launch/resumption after connect-time or manual recovery auth/TLS rejections.
  - Added plaintext downgrade rejection keywords to `IsSecurityRejectionConnectError`.
- **P2-02 Separate Retry Origin from Source-Change Approval (`FtpTransferEngine.cs` / `MainForm.cs` / `src/FTPDX.Desktop/MainWindow.cs`)**:
  - Introduced `TransferRetryOrigin` (`NormalOrUnattended`, `UnattendedAutoRetry`, `ManualUserRetry`) on `TransferJob` and `RetryFailedItemsAsync`, explicitly wired in both WinForms (`MainForm.cs`) and Avalonia (`MainWindow.cs`).
  - Unchanged files retried manually (`ManualUserRetry`) now proceed to safe on-demand recovery with full SHA-256 verification intact, while unattended auto-retries (`UnattendedAutoRetry`) remain strictly blocked by pending recovery journals.
- **P2-03 Preserve Fatal Auth / Security State Under Pre-Upload Backup Compound Failures (`FtpTransferEngine.cs`)**:
  - Finalized `authFailed` / `securityRejected` and invoked `HandleSessionFatalAuthOrSecurityStopAsync` before attempting `WriteBackupManifestStrict`, ensuring manifest save failures or concurrent cancellations never erase `AuthFailed` / `SecurityRejected` in `UploadBackupSummary` or `TransferResult`.
- **Added 5 Comprehensive Regression Tests (944 -> 949 Core Tests in `AutoRecovery3Tests.cs`)**:
  - Covers non-throwing `FtpStatus.Failed` fast-temp fallback guard, Auto-Command 2.0 fast-temp 450 + same-size/same-timestamp mutation, Explicit FTPS hidden `STOR` guard & data-socket release, normal 10-file StandardSafe performance parity, connect-time 530 & TLS/cert rejections + manual batch recovery security rejection, unchanged manual retry vs. unattended auto-retry, and backup 530 + manifest save compound failure.
- Auto-Recovery 3.0, Auto-Command 2.0, Auto-Pipeline, Auto-Turbo, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.26] - 2026-12-26

### Wire-Level Pre-STOR Blocking of Hidden FluentFTP Post-Partial Retries & `FtpDataStream` Leak Fix (944 Core Tests)
- **`src/FTPDX.Core/RemoteStorageClients.cs`**:
  - Fixed a root issue where FluentFTP 52.1.0's clamped `RetryAttempts` opened a second `STOR` data stream *before* rewinding `HashingReadStream`, causing a leaked `FtpDataStream` and locked temp file (`450 File busy`) on Windows when the rewind threw.
  - Added `SetActiveUploadCommandGuard` to `FtpWireTelemetryLogger` and a linked `singleShotCts` in `UploadStreamWithSha256Async()` that cancels immediately and throws `IOException` if FluentFTP attempts any post-partial reconnect/data-channel/upload command (`USER`/`AUTH`/`EPSV`/`PASV`/`PORT`/`EPRT`/`STOR`/`APPE`/`STOU`) after `hashing.HashedBytes > 0`.
  - Made `HashingReadStream.HashedBytes` thread-safe using `Interlocked.Add` / `Interlocked.Read`.
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Added a 5s per-read idle timeout to `StartLoopbackFtpServer`'s `STOR` copy loop so abandoned client data sockets never keep a server-side `FileStream` locked for 120s.
  - Added `Assert.Equal(1, Volatile.Read(ref p2Body))` in `V2620_P1_01` to directly assert zero hidden second `STOR` after partial abort.
- Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.25] - 2026-12-26

### Block Hidden FluentFTP Post-Partial Rewind Retries, Guard `UploadTempAsync` Fallback & Fix `V2620_P1_01` (944 Core Tests)
- **`src/FTPDX.Core/RemoteStorageClients.cs`**:
  - Identified that FluentFTP 52.1.0 clamps `Config.RetryAttempts = 0` to `1`, causing hidden internal `STOR` retries with stream rewind after mid-stream resets that bypassed `UploadJobSourceIdentityState` and left partial locked temp files on Windows.
  - Added `bool blockRewindAfterRead = false` to `HashingReadStream` and enabled it in `FtpRemoteStorageClient.UploadStreamWithSha256Async()`, throwing `IOException` immediately if any library attempts to rewind the upload stream after bytes have been read (`HashedBytes > 0`).
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Updated fallback `catch` blocks in `UploadTempAsync` to rethrow immediately when `activeClient.LastUploadedStreamSha256Record is { HashedBytes: > 0 }`, preventing a silent second `UploadFileAsync` after partial transmission.
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Fixed `StartLoopbackFtpServer` `DELE` handler to retry `File.Delete` on transient Windows `IOException` and return `"450 File busy"` instead of falsely reporting `"250 Deleted"`.
  - Updated `V2620_P1_01` to release the seeded claim cleanly via `ReleaseClaimStrict` and directly verify `HashingReadStream(blockRewindAfterRead: true)`.
- Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.24] - 2026-12-26

### Fast Cleanup Fallback After Mid-Stream Drops, Tainted Pool Client Guard & `V2620_P1_01` Stabilization (944 Core Tests)
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Applied a 5s bounded timeout to `existingClient` probes/deletes in `IsMainFileConfirmedPresentAsync()` and `TryDeleteTempRemoteWithReconnectAsync()` (and fell back to a fresh connection on `Unknown`), preventing 30s `ReadTimeout` stalls on desynchronized control channels after mid-stream socket resets.
  - Added `taintedPoolClients` in `ExecuteJobsAsync()` so worker clients that experienced transfer failures are never returned to `_idleFtpPool` to poison subsequent manual retries or batches.
  - Canonicalized remote path lookups via `ToCanonicalRemotePath()` in `ExecuteJobsAsync()` and `TryRecoverBlockingEntryForReuploadAsync()`.
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Closed the loopback control socket cleanly after `426` in `StartLoopbackFtpServer` (`bodyMode == 2`), eliminating the 30s control-channel desync wait across `V2616_P1_01`, `V2618_P1_01`, and `V2620_P1_01`.
  - Explicitly verified `TempPendingCleanup` resolution during approved manual retry (`IsExplicitlyApprovedManualRetry`) in `V2620_P1_01` with engine log capture on failure.
- Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.23] - 2026-12-26

### Fix Blocking of Explicitly Approved Manual Retries on Pending Recovery Journals (944 Core Tests)
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Added `bool IsExplicitlyApprovedManualRetry = false` to `TransferJob` and set it to `true` on items approved via `ApproveChangedSourcesForManualRetryDetailed()`.
  - Updated the pre-upload recovery journal guard in `ExecuteJobsAsync()` from `job.ExpectedSourceIdentity != null` to `job.ExpectedSourceIdentity != null && !job.IsExplicitlyApprovedManualRetry`, preserving strict unattended auto-retry blocking (`V258_P1_01`) while allowing explicitly approved manual retries to proceed through on-demand recovery (`TryRecoverBlockingEntryForReuploadAsync`) with full SHA-256 verification intact (fixing `V2620_P1_01`).
- Auto-Recovery 3.0, High-DPI layout fixes, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.22] - 2026-12-26

### Integration Fault-Injection Test Data-Socket Recv Window Scoping Fix (944 Core Tests)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Added an explicit `constrainDataRecvBuffer` predicate to `StartLoopbackFtpServer` so the 4 KB `ReceiveBufferSize` cap applies strictly during partial-abort phases (`bodyMode == 2`), rather than throttling the clean 12 MB manual retry upload in `V2620_P1_01` phase 3 (which stalled into 30s timeouts and +2.5 min runtime). Enabled `dCli.NoDelay = true` for normal data transfers.
  - Cleaned up `v2620-reg-*` entries before sub-test (2) in `V2620_P2_01`.
- `FTPDX.Core`, GUI, Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.21] - 2026-12-26

### Test Build Fix (`FtpTransferEngine.JobLifecycleState` Qualification in `AutoRecovery3Tests.cs`)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**: Qualified nested enum `JobLifecycleState` as `FtpTransferEngine.JobLifecycleState` on lines 2595 and 2620, resolving `CS0246` / `CS0103` / `CS1503`.
- `FTPDX.Core`, all 3 v2.6.20 review fixes, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.20] - 2026-12-26

### Auto-Recovery 3.0 Boundary Integrity Completion — All 3 v2.6.19 Review Findings (1 P1 + 2 P2) Resolved (Journal Schema 13 & Manifest Schema 3 Preserved)
- **P1-01 (Source Proof Preservation Across Safety Stops, Partial Transfers, Cancellations & Worker Crashes)**: Added `FailedTransferItem.SourceProofState` and `UploadJobSourceIdentityState.BuildFailedItemSourceProof()`. Decoupled proof preservation from auto-retry eligibility across `ExecuteJobsAsync()` failure recording and `CollectUnfinishedJobsWithSafetyFlags()` (cancellations, worker crashes, auth/security stops). Proven SHA-256 and `PartialTransmittedUnproven` states now flow through to `DetectChangedUploadSourcesForManualRetry()` / `ApproveChangedSourcesForManualRetryDetailed()` on Windows and Avalonia without fabricating post-failure hashes, while `TryPrepareSafeOneTimeAutoRetryCandidate()` strictly blocks auto-retry for unproven/mutated items.
- **P2-01 (Unified Generation & CTS Ownership Across Background Task Registration & Completion)**: Re-verified `_backgroundRecoveryLifecycleGeneration` and `_backgroundRecoveryCts` ownership inside the final task registration lock and before diagnostics/resume-flag/completion updates in `StartBackgroundConnectRecoveryTask()`, eliminating stale-generation registration or state overwrite (with callbacks invoked outside locks).
- **P2-02 (Unified Fatal Auth/Security Stop Across Pre-Upload Backup & Background Recovery)**: Added `HandleSessionFatalAuthOrSecurityStopAsync()` shared by `ExecuteJobsAsync()`, `BackupExistingRemoteFilesBeforeUploadAsync()` (covering upload, preview, and manual retry paths), and `StartBackgroundConnectRecoveryTask()` / `RecoverPendingJournalEntriesAsync()` (`FatalAuthFailed` / `FatalSecurityRejected`), strictly separated from transient network failures.
- **Regression Suite (`AutoRecovery3Tests.cs`, 22 `[Fact]` tests, +3)**: Added end-to-end tests covering safety-stop & partial-transfer manual retry confirmation, canceled/worker-crash proof preservation, pre-registration & pre-completion generation fences, and pre-backup / recovery 530 auth stop suppression vs. transient failure separation.

## [2.6.19] - 2026-12-26

### Linux Loopback FTP Test Determinism Fix (TCP NoDelay & Pre-Listen Recv Window; 941 Core Tests)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Set `tcp.NoDelay = true` in `StartLoopbackFtpServer` to eliminate Linux's 40ms TCP delayed ACK penalty that caused 95-entry serial recovery (`V2618_P2_03`) to overrun its 30s timeout and 150ms throttle window, and constrained `dataL.Server.ReceiveBufferSize = 4096` prior to `dataL.Start()` with 12 MB payloads so mid-stream RST aborts (`V2616_P1_01`, `V2618_P1_01`) occur strictly before EOF on Linux loopback.
  - Strengthened `V2618_P2_01_02` to exercise `OnBeforeBackgroundResumeTaskCreationForTest` end-to-end and assert `hookFired == 1` with zero orphan task launched.
  - Adjusted `V2618_P2_03` recovery budget to 60s and throttle interval to 500ms.
- `FTPDX.Core`, GUI, Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.18] - 2026-12-26

### Auto-Recovery 3.0 Final Stabilization — All 4 v2.6.17 Review Findings (1 P1 + 3 P2) Resolved (Journal Schema 13 & Manifest Schema 3 Preserved)
- **P1-01 (Multi-Retry & Auto-Turbo Requeue Source Identity Guarantee)**: Added `UploadSourceProofState` and job-scoped `UploadJobSourceIdentityState` keyed by `jobIndex` in `ExecuteJobsAsync()`, decoupling proof capture from `currentUploadAttempt == 1`. Protects attempt 3+ after attempt 1 pre-transfer failure and attempt 2 partial transfer or full-stream mutation, persists across Auto-Turbo `RequeueJob`, never overwrites already-proven hashes, and adds zero disk reads on normal successful uploads.
- **P2-01 (Generation-Fenced Background Recovery Stop vs. Resume)**: Added `_backgroundRecoveryLifecycleGeneration` and `_isManualRecoveryInProgress` across disconnect, server switch, manual recovery (`RunOnDemandAutoRecoveryAsync`), and `DisposeAsync()`, rejecting any stale resume request whose generation changed before task creation.
- **P2-02 (Suppress Resume Event on Auth Failure & Security Rejection)**: Added `AutoRecovery3TransferBatchFence.MarkSuppressResumeEvent()` and `SuppressBackgroundRecoveryForFatalStop()` invoked before `activeTransferBatchFence.Dispose()` on `authFailed || SecurityRejected`, eliminating post-stop background recovery relaunches.
- **P2-03 (O(n) Incremental Recovery Accounting, Unprocessed/Evaluated Separation & 150ms Progress Throttling)**: Added `AutoRecovery3DispositionTracker` (O(1) per transition, single verified final pass), separated `UnprocessedCount` and `EvaluatedCount` from `TransientReverifyPendingCount`, and throttled mid-run progress callbacks to 150ms.
- **Regression Suite (`AutoRecovery3Tests.cs`, 19 `[Fact]` tests, +3)**: Added multi-retry composite fault-injection & requeue-state test, resume-vs-stop generation fence & 530 auth/security suppression test, and 100,000-entry O(n) tracker + 95-entry 150ms throttled progress test.

## [2.6.17] - 2026-12-26

### Event-Driven Background Recovery Auto-Resume & Deterministic Fault-Injection Test Fix (938 Core Tests)
- **`src/FTPDX.Core/AutoRecovery3Engine.cs`, `FtpTransferEngine.cs`**: Added `AutoRecovery3BackgroundCoordinator.AllActiveTransferBatchesReleased` wired to `TryResumeBackgroundRecoveryIfNeeded()`, ensuring pending background recovery resumes deterministically regardless of whether transfers or recovery finish first.
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs` (`V2616_P1_01`)**:
  - Triggered the same-size/same-timestamp in-place mutation strictly after attempt 1 finishes streaming all original bytes (`onAfterStorDataCopied`) rather than before `150 Ok`, ensuring attempt 1 hashes the original content and attempt 2 catches the SHA-256 mismatch.
  - Increased the partial-transfer test payload to 8 MB with a 4 KB receive buffer so mid-stream RST reliably aborts before EOF even on fast Windows loopback buffers.
- Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.16] - 2026-12-26

### Auto-Recovery 3.0 Edge-Case & Concurrency Stabilization — All 5 v2.6.15 Review Findings (2 P1 + 3 P2) Resolved (Journal Schema 13 & Manifest Schema 3 Preserved)
- **P1-01 (Internal-Retry Protection When Initial SHA-256 Is Unproven)**: Extended `UploadedStreamSha256Record` (`IsComplete`, `HashedBytes`, `ExpectedLength`) across FTP/SFTP/WebDAV/S3 clients to distinguish pre-transfer failures from mid-stream partial transfers without full SHA-256 proof. Blocks internal retry when partial transfer occurred without full SHA-256, enforces SHA-256 check (catching same-size/same-timestamp edits) when complete hash is proven, and allows clean retry on pre-transfer failures with zero extra disk reads on normal uploads.
- **P1-02 (Safe Manual-Retry Approval on Read Failure / Mid-Dialog Edits)**: Captured `DetectedCurrentIdentity` on `ManualRetrySourceChangeNotice` and added `ApproveChangedSourcesForManualRetryDetailed()` (wired into `MainForm.cs` & `MainWindow.cs`). On capture failure, disappearance, mid-dialog re-edit, or recreation after missing, preserves original `SourceIdentity` / `ExpectedSourceIdentity` intact and isolates ONLY that item into `HeldItems` while continuing approved/unchanged items.
- **P2-01 (Race-Free Background Recovery Auto-Resume)**: Unified `TryResumeBackgroundRecoveryIfNeeded()` across both transfer completion (including canceled transfers on live connections) and background task `finally` completion, bounded by `MaxBackgroundAutoResumeAttempts = 3`, Circuit Breaker cooldown, and active session ID.
- **P2-02 (Non-Blocking Per-Job Background Conflict Deferral)**: Removed batch-wide pre-start wait in `ExecuteJobsAsync()`. Non-conflicting jobs start transferring immediately at full speed while only conflicting jobs wait off worker threads and enqueue as soon as their claim releases (both `AutoPipeline` ON & OFF).
- **P2-03 (Unified Dispositions-Driven Recovery Progress & Counts)**: Added `AutoRecovery3BatchBreakdown.TotalUnresolvedCount`, `ToBackgroundProgress()`, and `onBreakdownProgress`, driving mid-run GUI ticks, completion events, logs, and summary counts from the single `dispositions` map with explicit separation of unresolved total, auto-reverifiable, manual-review, other-process, and preservation-protected counts.
- **Regression Tests (`AutoRecovery3Tests.cs`, 16 `[Fact]` tests, +4)**: Added integration & fault-injection tests covering same-size/same-timestamp mutation, mid-stream partial abort, pre-transfer 450 retry, approval-time disappearance/re-edit/recreation holding, 1-of-15 conflict non-blocking batch transfer, early transfer completion auto-resume, and 95-entry live-tick/final breakdown parity.

## [2.6.15] - 2026-12-26

### Fault-Injection Test Phase Transition Fix (`V2612_P2_03_04` 120s Timeout; 934 Core Tests)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Fixed `V2612_P2_03_04` where `SIZE -> 421` caused `CheckRemoteFileExistsThreeStateFtpCoreAsync` to return `Unknown` immediately before reaching `MLSD`/`LIST`, leaving `subPhase == 1` stuck until the 120s server timeout. Transitioning `subPhase` from `1` to `2` upon the fallback `STOR` command makes both the safe-upload fallback and post-`STOR` unverified-size verification fast and deterministic.
  - Used FTP `450` transient replies in `V2612_P1_01` to preserve exact `TransientRetryable` coverage without redundant 421 throttle waits.
- `FTPDX.Core`, GUI, Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.14] - 2026-12-26

### Integration Fault-Injection Hook Fix & `xUnit2000` Warning Cleanup (934 Core Tests, 0 Warnings)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Fixed `V2612_P1_01` fault-injection hook to intercept `STOR` by phase/count rather than final filename (since `StandardSafe` uploads to randomized `/.ftpdxtmp_*` paths), reliably triggering Job #2 pre-transfer `421` and Job #3 attempt-1 `421` + local mutation.
  - Fixed `V2612_P2_03_04` fault-injection hook so `fb_direct.php` pre-check returns `421` across `MLST`/`SIZE`/`MLSD`/`LIST` (reliably triggering `Unknown` -> safe two-stage fallback), and `unver_size.php` rejects all post-`STOR` size probes (`MLST`/`SIZE`/`MLSD`/`LIST`) so `DirectOverwriteUnverifiedSizeCount == 1` is exercised deterministically.
  - Swapped `Assert.Equal(sum, 95)` to `Assert.Equal(95, sum)` on line 1031 to eliminate warning `xUnit2000`.
- `FTPDX.Core`, GUI, Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.13] - 2026-12-26

### Build Fix (`TransferResult.DirectOverwriteUnverifiedSizeCount` Parameter Placement)
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: Moved `int DirectOverwriteUnverifiedSizeCount = 0` from `UploadBackupSummary` to `TransferResult`, resolving `CS0117` / `CS1061` / `CS1739`.
- All 6 v2.6.12 review fixes, 4 integration/fault-injection tests, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.12] - 2026-12-26

### Auto-Recovery 3.0 Stabilization — All 6 v2.6.11 Review Findings (2 P1 + 4 P2) Resolved + Integration & Fault-Injection Tests (Journal Schema 13 & Manifest Schema 3 Preserved)
- **P1-01 (Internal-Retry Source Identity Guarantee & No Stale Client Hash Bleed)**: Added `UploadedStreamSha256Record(Sha256, LocalPath, RemotePath, SequenceId)` and `ClearLastUploadedStreamSha256()` across FTP/SFTP/WebDAV/S3 clients (including S3 post-EOF `try/finally` capture). Cleared client hash before each upload attempt, accepted attempt-1 hashes only when `LocalPath` matches, and enforced source identity checks on internal retries (`attempt >= 2`) with zero extra reads on normal successful uploads.
- **P1-02 (Manual Retry `SourceIdentity` Propagation & Approval-Time Identity Lock-in)**: Added `AttachPreservedSourceIdentityToRetryJob()` in `RetryFailedItemsAsync()` so items carrying only `SourceIdentity` are verified on execution. `ApproveChangedSourcesForManualRetry()` now locks in the fresh SHA-256 identity at approval time (catching subsequent edits before upload) while keeping unchanged items' identities intact.
- **P2-01 (True Background Recovery & Normal Transfer Coexistence + Auto-Resume)**: Stopped cancelling non-conflicting background recovery in `ExecuteJobsAsync()`, waiting strictly on conflicting path claims, auto-resuming deferred recovery after transfers complete (`TryResumeBackgroundRecoveryAfterTransferIfNeeded()`), and tracking all background tasks for clean drain on disconnect/server switch.
- **P2-02 (Protocol-Canonical Exclusion Keys for WebDAV & S3)**: Unified exclusion keys via `BuildBackgroundCoordinationKey()` / `AutoRecovery3BackgroundCoordinator.BuildScopedKey(sessionId, resourceKey, canonicalPath)` so WebDAV base paths and S3 buckets match identically between virtual transfer jobs and canonical journal records.
- **P2-03 (Direct Overwrite Transient `Unknown` Fallback & Unverified-Size Surfacing)**: Added `allowTransientUnknownFallback` to `ConfirmOverwriteIfExistsAsync()` for pre-direct-overwrite transient `Unknown` fallback into two-stage `ExecuteSafeUploadCoreAsync` (still blocking `DirectoryConflict`/symlinks/permission errors immediately), and surfaced `TransferResult.DirectOverwriteUnverifiedSizeCount` in Windows/macOS/Linux UI and logs.
- **P2-04 (Single-Source-of-Truth Recovery Accounting)**: Tracked every entry in `pending` inside `dispositions` (including `PreservationProtected` and `InProgressOtherProcess`) and synchronized `AutoRecovery2Diagnostics`, `OnDemandAutoRecoverySummary`, `AutoRecovery3BatchBreakdown`, logs, and GUI progress to the exact same population.
- **Integration & Fault-Injection Tests (`AutoRecovery3Tests.cs`, 12 `[Fact]` tests, +4)**: Added end-to-end loopback FTP fault-injection tests covering stale hash isolation, internal-retry mutation blocking, `SourceIdentity`-only & post-approval re-mutation blocking, WebDAV/S3 canonical keys, 40-entry background coexistence, direct-overwrite `Unknown` fallback, unverified-size reporting, and 95-entry mixed population accounting.

## [2.6.11] - 2026-12-25

### Test Build Fix (CS1739 / CS0117 in `AutoRecovery3Tests.cs`)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Line 771: Switched `ConfirmOverwriteAsync` to an `UploadOverwritePolicy` object initializer returning `UploadOverwriteDecision.SkipOnce` (`CS1739`).
  - Lines 964 & 1008: Fixed named parameter `cachedProfile:` to `profile:` in `RecoverPendingJournalEntriesAsync` calls (`CS1739`).
  - Line 1035: Fixed `UploadRecoveryJournal.CurrentSchemaVersion` to `UploadJournalDocument.CurrentSchemaVersion` (`CS0117`).
- `FTPDX.Core`, all 6 v2.6.10 review fixes, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.10] - 2026-12-25

### Auto-Recovery 3.0 Review Remediation (All 3 P1 + 3 P2 Findings Resolved; Journal Schema 13 & Manifest Schema 3 Preserved)
- **P1-01 (`StrictSafe` Effective Recovery Mode Enforcement)**: Added `AutoRecovery3Classifier.ResolveEffectiveRecoveryMode()` and `FtpTransferEngine.EffectiveAutoRecoveryMode`, applying `AutoRecoveryMode.Strict` consistently across connect, background, upload, pre-reupload, and on-demand recovery whenever `StrictSafe` is selected (even if global mode is `Standard`), and preserved `StrictSafe` on `StrictConfirm`/`ReadOnly` bookmarks.
- **P1-02 (`DirectOverwriteFast` Safety Callback Enforcement & Safe Fallback)**: Updated `TryUploadFileDirectOverwriteFastAsync()` to run pre-overwrite confirmation, approved remote version checks, backup re-verification/re-backup, and local backup integrity checks—automatically falling back to full two-stage `ExecuteSafeUploadCoreAsync` whenever safety preconditions cannot be proven—and separated verified vs. unverified post-upload size checks (`DirectOverwriteUnverifiedSizeFiles`).
- **P1-03 (No Post-Failure SHA-256 Fabrication)**: Preserved complete linear stream SHA-256 in `RemoteStorageClients.cs` (`finally` when EOF reached) and restricted auto-retry identity recording in `ExecuteJobsAsync` strictly to stream-proven SHA-256 (never hashing a potentially mutated live file post-failure; zero extra reads on normal uploads).
- **P2-01 (Unified Per-Path Background Recovery Coordination)**: Added `AutoRecovery3BackgroundCoordinator` wired into `ExecuteJobsAsync()` (covering normal upload, preview transfer, failed retry, and downloads), letting non-conflicting paths proceed immediately while waiting deterministically (>2s if needed) for active conflicting background claims to release, with strict session isolation on reconnect/disconnect.
- **P2-02 (Exact Per-Entry Recovery Disposition Accounting)**: Added `AutoRecovery3EntryDisposition` and `AutoRecovery3BatchBreakdown` to count every entry accurately on budget timeout, connect failure, low-priority deferral, other-process lock, transient hold, manual review, and auto-resolution.
- **P2-03 (Scoped Manual-Retry Approval)**: Updated `ApproveChangedSourcesForManualRetry(items, approvedNotices)` (wired in `MainForm.cs` & `MainWindow.cs`) to refresh only explicitly approved modified files while preserving `SourceIdentity` / `ExpectedSourceIdentity` on all unchanged files.
- **Regression Suite (`AutoRecovery3Tests.cs`, 8 `[Fact]` tests, +4)**: Added tests covering all 6 fixes, >2s background claim release, 95-entry timeout/connect-failure accounting, 1-of-100 scoped approval, and Schema 13 / Manifest Schema 3 invariants.

## [2.6.9] - 2026-12-25

### Fix Parallel xUnit Test Race on Static `JournalDirectoryOverride` (Unified `FtpdxSequentialTests` Collection)
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`, `AutoRecovery3Tests.cs`**: Unified `[Collection("JournalAndSettingsIsolated")]` and `[Collection("JournalSerial")]` onto `[Collection("FtpdxSequentialTests")]` (shared with `CoreSafetyAndRecoveryTests`, `AutoRecovery2Tests`, and `PlatformServicesTests`), eliminating cross-collection parallel execution that concurrently overwrote and deleted process-global `UploadRecoveryJournal.JournalDirectoryOverride` during `AC2_14` and `AR3_TestA`.
- `FTPDX.Core`, GUI, Auto-Recovery 3.0, High-DPI popup layout fixes, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.8] - 2026-12-25

### Prevent Premature TEMP Deletion on Standard Final-Swap `Unknown` (926 Core Tests)
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: Explicitly set `needsTempCleanup = false;` in `EnsureMainStillAbsentBeforeFinalSwapAsync()` when `Standard` mode preserves `UploadJournalState.OldStagedConfirmed` on communication `Unknown`, preventing the `ExecuteSafeUploadCoreAsync()` `catch` block from deleting `TEMP` and ensuring all candidates (`MAIN` / `OLD` / `TEMP`) remain intact for recovery (`SafeUploadCore_MainBecomesNonNotFoundAfterStagingToOld` + strengthened `AR3_TestC`).
- Auto-Recovery 3.0, High-DPI popup layout fixes, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.7] - 2026-12-25

### Background Connect Recovery vs. Active Upload Journal Claim Race Fix (926 Core Tests)
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Fixed `ConnectAsync()` launching `StartBackgroundConnectRecoveryTask()` even when all entries had already finished evaluation (leaving only `ManualReviewRequired`), which previously raced 400ms later against active upload workers (`V238_P2_01`, `V2310_P2_06`). Background recovery now runs only when `connectRecSummary.StillPendingCount > 0` (deferred low-priority cleanup or connect-budget overflow on large `>32`-entry backlogs).
  - Added `StopBackgroundConnectRecoveryAsync()` invoked before `ExecuteJobsAsync()` workers start and during `DisconnectAsync()`, preventing background recovery from ever holding journal claims against active uploads.
- Auto-Recovery 3.0, High-DPI popup layout fixes, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.6] - 2026-12-25

### Test Patch Location Fix (CS0103 in `CoreSafetyAndRecoveryTests.cs`)
- **`tests/FTPDX.Core.Tests/CoreSafetyAndRecoveryTests.cs`**: Reverted the accidental patch on line 2651 (`SafeUploadCore_RollbackOutcomeUnknown_...`) and applied the Auto-Recovery 3.0 `Standard` vs `Strict` `Unknown` assertion solely to line 5442 (`SafeUploadCore_MainBecomesNonNotFoundAfterStagingToOld_...`), resolving `CS0103`.
- `FTPDX.Core`, Auto-Recovery 3.0, High-DPI popup layout fixes, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.5] - 2026-12-25

### Post-Throttle Stabilization Fix & Auto-Recovery 3.0 Test Parity (926 Core Tests)
- **`src/FTPDX.Core/TransferPerformanceMonitor.cs`**: Moved `_postThrottleCleanWindowsRequired = 1;` outside the `else` branch in `NotifyServerThrottleOrSafetyBackoff()` so post-backoff stabilization applies unconditionally even when current byte/file counts are provided (fixing `AR3_TestC`).
- **`tests/FTPDX.Core.Tests/CoreSafetyAndRecoveryTests.cs`**: Updated the `RemoteFileExistence.Unknown` case of `SafeUploadCore_MainBecomesNonNotFoundAfterStagingToOld_ProtectsAllCandidatesWithoutOverwriteOrRollback` to verify both Auto-Recovery 3.0 `Standard` recoverable `OldStagedConfirmed` preservation and `Strict` mode `ManualReviewRequired` lock-in.
- Auto-Recovery 3.0, High-DPI popup layout fixes, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.4] - 2026-12-25

### Linux / macOS Desktop Build Fix (CS1519 in `MainWindow.cs`)
- **`src/FTPDX.Desktop/MainWindow.cs`**:
  - Removed stray `_editUploadTransferMode = UploadTransferMode.StandardSafe;` appended to the field declaration on line 211, resolving `CS1519`.
  - Properly placed `_editUploadTransferMode = UploadTransferMode.StandardSafe;` inside `ResetEditSiteProtectionFields()` (and mirrored in `MainForm.cs`).
- `FTPDX.Core`, Auto-Recovery 3.0, High-DPI popup layout fixes, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.3] - 2026-12-25

### Test Build Fix (CS1503 / CS1061 in `AutoRecovery3Tests.cs`)
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - Lines 441 & 474: Renamed single lambda parameter `(p, _)` to `(p, _ct)` so `out _` resolves as a discard rather than `CancellationToken` (`CS1503`).
  - Lines 504 & 511: Fixed `AutoTurboSpeedDecision.ProposedTargetWorkers` to `TargetWorkers` (`CS1061`).
- `FTPDX.Core`, Auto-Recovery 3.0, High-DPI popup layout fixes, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.2] - 2026-12-25

### Build Fix (CS1061 / CS0841 / CS0103 in `FtpTransferEngine.cs`)
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Line 7680: Fixed `bgSummary.EvaluatedCount` to `bgSummary.Diagnostics.EvaluatedEntries` (`CS1061`).
  - Line 12445: Declared `skippedManualCount` before the `deferLowPriorityWhenLarge` early return (`CS0841`).
  - Line 29853: Fixed `poolSummary` / `runtimePoolCounters` to `transferPoolSummary?.MaxConcurrentActive ?? 0` / `poolCounters.MaxConcurrentActive` (`CS0103`).
- All v2.6.0 Auto-Recovery 3.0 features, v2.6.1 High-DPI popup layout fixes, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.1] - 2026-12-25

### High-DPI Popup Dialog Layout & Clipping Fix (Windows / macOS / Linux)
- **`MainForm.cs` (Windows WinForms High-DPI)**:
  - Added `ScaleDpi()`, `CreateDialogButton()`, and auto-sizing `CreateDialogButtonPanel()` (`AutoSize = true, GrowAndShrink`), eliminating bottom button clipping caused by fixed-height `FlowLayoutPanel` footers across all 8 dialogs at 125%–200% DPI.
  - **ZIP Extraction Dialog (`ExtractSelectedLocalZipPromptAsync`)**: Switched to a scrollable `TableLayoutPanel`, resizable dialog, dynamic label wrap widths, and automatic initial height growth so long filenames/paths never clip horizontally or overlap bottom buttons.
  - **Upload Confirmation Dialog (`ConfirmUpload`)**: Applied DPI-scaled window dimensions, dynamic headline/checkbox wrap widths, and auto-sized footer buttons.
  - **ZIP Progress, SFTP Known Hosts, Unknown Targets Confirm, Failure Detail, Strict Upload Confirm & Site Protection Dialogs**: Unified onto DPI-scaled dimensions and auto-sizing button bars.
- **`src/FTPDX.Desktop/DesktopDialogs.cs` (macOS / Linux Avalonia)**: Wrapped ZIP dialog content in a `ScrollViewer` with resizable min bounds and increased default heights for Upload Confirm and ZIP Progress dialogs.
- Core Auto-Recovery 3.0, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.6.0] - 2026-12-25

### Auto-Recovery 3.0 — Eliminating Excessive Safety Stops, Non-Blocking Connect Recovery, Auto-Turbo Stabilization, Optional Direct Overwrite Mode & Field Diagnostics (Journal Schema 13 & Manifest Schema 3 Compatible)
- **Resolved Permanent `TransientUnknown` Lock-in (`AutoRecovery3Engine.cs`, `FtpTransferEngine.cs`)**: In `Standard` mode, transient communication `Unknown` during final swap preserves recoverable `OldStagedConfirmed` instead of permanent `ManualReviewRequired`, and managed `.ftpdxold` entries from past `TransientUnknown` timeouts (size matched, backup not required, no recorded hash) restore safely instead of blocking forever (`Strict` mode, `SizeOrContentMismatch`, `UnspecifiedLegacy`, and hash-verified paths remain strictly guarded).
- **Prioritized Non-Blocking Connect Recovery**: Classified recovery entries (`UrgentMainAbsent` > `NormalTransient` > `LowCleanupOnly`), capped interactive `Standard` connect recovery at 5 seconds, and delegated remaining items to a session-bound background recovery task with GUI progress reporting on Windows, macOS, and Linux.
- **Fixed Auto-Turbo `0 files/s` Re-Acceleration & Reconnect Stampede**: Blocked `RampUp` on zero-completion / `<0.05 MB/s` windows, added a post-throttle stabilization window, and bounded concurrent fresh swap-probe reconnects to 2 slots (`_freshSwapProbeGate`).
- **Optional Per-Bookmark Direct Overwrite Mode (`UploadTransferMode`)**: Added `StandardSafe` (default), `StrictSafe`, and `DirectOverwriteFast` (opt-in, default OFF, explicit risk warning) in site protection settings on Windows/macOS/Linux; strictly blocked on `StrictConfirm`, `ReadOnly`, active remote archiving, missing required backups, or blocking recovery journals.
- **Field Diagnostics (`AutoRecovery3SessionDiagnostics`)**: Added structured diagnostic metrics (version, protocol, FTP codes, exception types, stages, worker/recovery connections, probe counts/times, stop-reason breakdown) in text & JSON reports and clarified `Unknown` vs. actual file-change log messages.
- **Added Practical Regression Suite (`AutoRecovery3Tests.cs`, 4 `[Fact]` tests)**: Covered Standard vs. DirectOverwrite loopback speedup, 95-entry priority sorting & `TransientUnknown` rescue, Auto-Turbo zero-fps guard & Standard final-swap `Unknown`, safety gates, and diagnostics export.

## [2.5.9] - 2026-12-25

### Text Performance Report Fix (Independent `AutoCommand2` Section & Footer Placement)
- **`src/FTPDX.Core/TransferPerformanceMonitor.cs`**: Moved the `AutoCommand2` block in `FormatTextReport()` outside `if (DetailedDiagnostics is { HasAnyMetrics: true } diag)` so `Auto-Command 2.0` and `AvgCmdPerFile` render even when `DetailedDiagnostics` is null, and placed `[Initial Pass]` / `[Auto-Retry 1/1]` lines cleanly before the closing `==========================` footer (Journal Schema 13, Manifest Schema 3, and all v2.5.8 fixes unchanged).

## [2.5.8] - 2026-12-25

### v2.5 Final Stabilization Complete — Transmitted-Stream SHA-256 Verification, Explicit Manual-Retry Approval, Structured Transient Classifier, Scoped Perf Merging & ZIP Cancel Counts (All 1 P1 + 4 P2 Findings Resolved; Journal Schema 13 & Manifest Schema 3 Preserved)
- **P1-01 (Auto-Retry Expected vs. Actual Transmitted Stream SHA-256 Verification)**: Threaded `expectedSourceSha256` into `UploadFileAtomicSafeAsync()` / `ExecuteSafeUploadCoreAsync()` and verified against `GetLastUploadedStreamSha256` before swap. Mismatches or missing stream hashes stop safely without mutating MAIN or adopting altered content as expected SHA-256. Missing initial `SourceIdentity` and pre-worker blocking journal entries on auto-retry stop safely without auto-unlocking.
- **P2-01 (Explicit User Approval for Modified Sources on Manual Retry)**: Added `DetectChangedUploadSourcesForManualRetry()` and `ApproveChangedSourcesForManualRetry()` wired into `MainForm.RetryFailedAsync()` and `MainWindow.RetryFailedAsync()` so stale `ExpectedSourceIdentity` is refreshed ONLY after explicit user confirmation.
- **P2-02 (Structured-Only Transient Communication Classifier)**: Decoupled `IsConfirmedTransientRetryableException()` from string-based `AutoRecovery2Classifier` and blanket `HttpRequestException`, accepting only structured protocol status codes and transport exception types (Circuit Breaker unchanged).
- **P2-03 (Consistent Measurement Scope in Merged Performance Reports)**: Added `AutoCommand2Diagnostics.MergeWith()` and tracked `InitialPassPerformanceReport`, `AutoCommand2MeasurementScope`, and `AutoCommand2ScopedCompletedFiles` across text logs, JSON, and CSV so wire commands are never divided by mismatched completed-file counts.
- **P2-04 (Existing-Folder ZIP Cancellation Counts & Pre-Move Cancel Check)**: Added `LocalZipExtractCanceledException` and pre-`File.Move` cancellation checks; surfaced applied/remaining file counts in Windows/macOS/Linux UI and logs while preserving user files.

## [2.5.7] - 2026-12-25

### Deterministic macOS CI Test Fix (`V252_P2_03_04` Async `Progress<T>` Race)
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**: Replaced ThreadPool-dispatched `System.Progress<LocalZipExtractProgress>` with synchronous `SyncProgress<LocalZipExtractProgress>` in `V252_P2_03_04_LocalZipExtractor_AtomicRollback_ByteCap_AndMidFileCancelWithProgress` so `cts.Cancel()` fires deterministically on the first 512 KB chunk even on fast Apple Silicon NVMe runners (`FTPDX.Core`, GUI, Journal Schema 13, and Manifest Schema 3 unchanged).

## [2.5.6] - 2026-12-25

### v2.5 Final Stabilization — Pre-Retry Source Identity Verification, Strict Transient Classification, Disjoint Cancel Lists, Merged Perf Report Sync, Select-All Parity & ZIP Pre-Conflict Validation (All 1 P1 + 5 P2 Findings Resolved; Journal Schema 13 & Manifest Schema 3 Preserved)
- **P1-01 (Pre-Retry Source Identity Verification)**: Added `UploadSourceFileIdentity` and `ReverifyAutoRetryCandidatesBeforeExecution()`. Zero hashing overhead on normal successful uploads; failed transient candidates capture SHA-256 and are re-verified after the 1.5s delay and immediately before upload for size, timestamps, SHA-256 (catching same-size different-content edits), deletion/recreation, and journal holds.
- **P2-01 (Strict Transient Communication Classification)**: Removed blanket `IOException` acceptance in `IsConfirmedTransientRetryableException()`, explicitly rejecting local disk/sharing errors and leveraging `AutoRecovery2Classifier`. `RunManagedReconnectStepAsync()` now preserves the actual failure kind on final reconnect failure instead of unconditionally returning `TransientRetryable`.
- **P2-02 (Disjoint Failures & CanceledItems)**: Kept `Failures` and `CanceledItems` strictly disjoint in `BuildResultAfterAbortedAutoRetry()` and `MergeOneTimeAutoRetryResult()`, and applied `CombineUnresolvedItemsUnique()` in both `MainForm.FinishTransfer()` and `MainWindow.ApplyTransferResult()`.
- **P2-03 (Merged Performance Report GUI/JSON/CSV Sync)**: Added `FtpTransferEngine.AdoptMergedPerformanceReport()` to keep `LastTransferPerformanceReport` synchronized after auto-retry/abort, and exposed `autoRetryPerformance` / `AutoRetry*` fields in `ToJson()` and `ToCsv()`.
- **P2-04 (Select-All Auto-Check State Promotion)**: Cleared `_autoCheckedLocalPaths`/`_autoCheckedRemotePaths` in `MainForm.ToggleSelectAll()` and `MainWindow.ToggleSelectAllLocal()`/`ToggleSelectAllRemote()`, and added `PaneSelectionCheckCoordinator`.
- **P2-05 (Comprehensive ZIP Pre-Conflict Validation & Partial Count Reporting)**: Pre-validates OS-aware duplicate entry paths, file-vs-directory conflicts, file-as-parent structures, and existing-destination type conflicts before any write; surfaces `LocalZipExtractPartialException` with applied/remaining counts on mid-way existing-folder errors without deleting user data.

## [2.5.5] - 2026-12-25

### Test Build Fix (CS0117 `UploadJournalEntry` Initializer & CS8600 Nullable Warning)
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**:
  - Removed non-existent `LocalPath` property from `UploadJournalEntry` initializer on line 2090 and set `Host`/`Port`/`User`, resolving `CS0117`.
  - Changed `string runId` on line 2432 to `string? runId` to eliminate `CS8600`.
  - `FTPDX.Core`, Journal Schema 13, and Manifest Schema 3 remain unchanged.

## [2.5.4] - 2026-12-25

### Test Build Fix (CS1513 `with` Expression Initializer Syntax in `AutoCommand2Tests.cs`)
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**: Fixed `AverageMBps: 1.0, PeakObservedMBps: 3.2` to `AverageMBps = 1.0, PeakObservedMBps = 3.2` inside the record `with { ... }` expression on line 2146, resolving the `FTPDX.Core.Tests` syntax errors (`FTPDX.Core`, Journal Schema 13, and Manifest Schema 3 unchanged).

## [2.5.3] - 2026-12-25

### Build Fix (CS0117/CS1061 `UploadBackupSummary.CheckedCount`, CS8604 Warning & Test `AbortReason` Arg)
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: Fixed `TotalChecked` on line 19519 in `MergeOneTimeAutoRetryResult()` to `CheckedCount`, resolving `CS0117` and `CS1061`.
- **`src/FTPDX.Core/LocalZipExtractor.cs`**: Passed non-null `rawEntry` instead of `entry.FullName` on line 370 to eliminate `CS8604`.
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**: Supplied required `AbortReason: null` to `UploadBackupSummary` in `V252_P2_01_02_AutoRetryCancelPreservation_AndFullPerformanceBackupResultMerge` (preventing `CS7036`).
- Journal Schema 13, Manifest Schema 3, and all v2.5.2 security and stability fixes remain unchanged.

## [2.5.2] - 2026-12-25

### Security & Stability Hardening for v2.5 UI/UX Features (All 2 P1 + 5 P2 Findings Resolved; Journal Schema 13 & Manifest Schema 3 Preserved)
- **P1-01 (ZIP Symlink/Junction/Reparse/Broken-Link/Reserved-Name/ADS Defense)**: Hardened `LocalZipExtractor` to validate the entire destination path chain and target file against symlinks, Windows junctions, reparse points, dangling symlinks, Windows reserved device names, ADS (`:`), and ZIP-internal Unix symlink entries, enforcing `FileMode.CreateNew` + non-overwrite moves when overwrite is OFF.
- **P1-02 (Structured Allowlist-Only Auto-Retry)**: Introduced `TransferFailureKind` on `RetryExecutionResult` and `FailedTransferItem`. Replaced language-dependent string blocklists with strict allowlist matching (`FailureKind == TransientRetryable`, `NonRetryableOutcome == null`, no `FatalAbortReason`, zero unexpected worker exceptions, unchanged source size, no blocking journal entry).
- **P2-01 (Preserve First-Pass Results on Auto-Retry Cancel/Error)**: Added `FtpTransferEngine.BuildResultAfterAbortedAutoRetry()` and wrapped the 1.5s wait & retry call in both `MainForm.cs` and `MainWindow.cs` so first-pass results and pending failures are always surfaced.
- **P2-02 (Complete Result Merging After Auto-Retry)**: Extended `MergeOneTimeAutoRetryResult()` and added `TransferPerformanceReport.MergeWithAutoRetryReport()` (recomputing averages from combined totals while preserving `AutoRetryPerformanceReport` separately, propagating retry backup aborts, `ScanErrorCount`, `UnexpectedWorkerExceptionCount`, `CanceledItems`, and `FatalAbortReason`).
- **P2-03 (Atomic ZIP Staging & Existing-File Protection)**: Added full pre-validation, sibling staging directory + atomic move for new destinations, and per-file temp extraction + atomic replacement for existing destinations (protecting user's existing files/folders on error/cancel).
- **P2-04 (ZIP Byte Cap, Disk Space Check, Mid-File Cancel, Progress & Concurrency Lock)**: Added declared + streaming byte caps (16 GiB default), `DriveInfo` free space check, 64 KB chunked cancellation, progress/cancel dialogs, and `_isLocalZipExtracting` busy lock on Windows and macOS/Linux.
- **P2-05 (Auto-Checked vs. Manually-Checked Row Selection Separation)**: Added `_autoCheckedLocalPaths` / `_autoCheckedRemotePaths` on Windows and macOS/Linux so normal clicks switch the auto-checked row without accumulating unintended items while preserving explicit manual checkboxes and Ctrl/Shift multi-select.

## [2.5.1] - 2026-12-25

### Build Fix (CS0117 `TransferJobKind.FileTransfer` Enum Member, Test Arg Order & Local Sort Placement)
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: Fixed `TransferJobKind.File` on line 19332 in `IsSafeForOneTimeUploadAutoRetry()` to `TransferJobKind.FileTransfer`, resolving `CS0117`.
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**: Fixed `TransferJob` constructor arguments in `V250_LocalZipExtractor_UploadConfirmSettings_AndOneTimeAutoRetryPartition` to use explicit named arguments (`RemotePath`, `LocalPath`, `Size`, `IsUpload`).
- **`MainForm.cs`**: Moved local-pane Modified-Descending sort reset from the diff-filter handler to `LoadLocalDirectory()`.
- Journal Schema 13, Manifest Schema 3, and all v2.5.0 features remain unchanged.

## [2.5.0] - 2026-12-24

### 5 Usability Enhancements + Auto-Command 2.0 Final Stabilization (All 3 v2.4.10 P2 Findings Resolved; Journal Schema 13 & Manifest Schema 3 Preserved)
- **Local Pane Sorted by Modified Time (Newest First)**: Defaulted the local file pane on Windows (`MainForm.cs`) and macOS/Linux (`MainWindow.cs`) to Modified Descending on load and directory refresh.
- **Auto-Check Checkbox on Row Selection**: Selecting items in either the local or remote file list automatically checks their checkboxes (excluding `..`, while preserving explicit checkbox unchecking, `Esc` / Clear Selection, and Ctrl/Shift multi-select).
- **Safe One-Time Automatic Upload Retry**: Added `FtpTransferEngine.PartitionSafeOneTimeAutoRetryUploadFailures()` and `MergeOneTimeAutoRetryResult()` so transient upload failures automatically retry once after a 1.5s cooldown at low concurrency (max 2 workers) without ever retrying safety stops (`ManualReviewRequired`, `550`, `530`, cancellations, workspace violations, or missing source files).
- **In-Place Local ZIP Extraction (Editable Folder Name & Scatter Prevention)**: Added `LocalZipExtractor` (`src/FTPDX.Core/LocalZipExtractor.cs`) and local context menu item "Extract ZIP Here..." on Windows/macOS/Linux; always extracts into a named subfolder (default = ZIP stem, customizable) to prevent scattering files into the parent directory, with Zip Slip (`../`) blocking and CP932/UTF-8 filename support.
- **Upload Confirmation Dialog with Bookmark Name & Optional "Skip Future" Persistence**: Added `AppSettings.ConfirmBeforeUpload` (default `true`); displays `"Overwrite-upload to "<Bookmark>" — are you sure?"` or `"Upload to "<Bookmark>" — are you sure?"` with a `"Skip this confirmation from next time"` checkbox and transfer-settings toggle (`StrictConfirm` protected servers always remain enforced).
- **v2.4.10 Review P2 Fixes (3/3)**:
  - **P2-01**: Token-verified `MarkDirectoryEnsuredWithOutcome()` under the cache lock (`TryVerifyVersionAndExecuteLocked()`).
  - **P2-02**: Separated `ActualTransferredBytes` from `VerifiedDataBytes` and `PeakWorkingSetMiB` from `EndWorkingSetMiB` in benchmarks.
  - **P2-03**: Auto-generated unique run-ID output folders (`v2.5.0_<timestamp>_<files>files_<workers>w_<id>/results.csv` & `results.json`) in both PowerShell and Shell benchmark scripts.

## [2.4.10] - 2026-12-24

### Auto-Command 2.0 Final Stabilization — Generation-Fenced Oversized Rejections, Reconnect PreScan Invalidation & Benchmark Error Accuracy (All 3 v2.4.9 P2 Findings Resolved; Journal Schema 13 & Manifest Schema 3 Preserved)
- **P2-01 (Structured Outcome & Pre-Oversized Generation Check)**: Introduced `MetadataCacheStoreOutcome` (`Stored` / `OversizedFresh` / `StaleGeneration`) and `BoundedSmartMetadataCache.TryStoreDirectoryListingWithOutcome()`. Generation tokens and site connection generations are always validated BEFORE oversized rejection, and `_ensuredDirGenerations` updates/invalidations execute atomically under the cache lock (eliminating global `StaleStoreRejectionCount` delta guessing).
- **P2-02 (Reconnect PreScan Invalidation & Per-Site Min Generation)**: Added per-site `_minValidGenerationBySite` fencing to `BoundedSmartMetadataCache.InvalidateScopeGeneration()` (expiring even in-flight old-generation probes without affecting other sites) and wired `UploadBatchOptimizationContext.NotifyConnectionGenerationChanged()` on both transfer and backup worker reconnects.
- **P2-03 (Benchmark Failure/Timeout Telemetry, Atomic JSON & Exit Status)**: Updated `AutoCommand2Tests.cs` and `benchmarks/run_ftpdx_v2410_benchmark.ps1`/`.sh` to capture actual elapsed time, server command count, and process working set on timeout/failure; record unmeasured values as `null`/`N/A`; calculate `MiB/s` from actual transferred bytes; separate `UnprocessedCount` and `Sha256Status` (`Verified`/`Mismatch`/`Unverified`); write JSON atomically via `.tmp` + move; print `Total/Succeeded/Failed/TimedOut`; and exit non-zero when any run fails/times out while preserving all raw data.
- **Added Regression Tests (`AutoCommand2Tests.cs`, 23 `[Fact]` tests)**: Added 3 tests covering P2-01 (100,005-entry mid-fetch invalidation + concurrent worker isolation), P2-02 (reconnect PreScan invalidation + in-flight old-gen rejection + site isolation + 16-worker stress), and P2-03 (timeout/partial-failure metric accuracy).

## [2.4.9] - 2026-12-24

### Mock FTP Server Concurrency Hardening, Backup Observer Detach & Cache Limit Alignment (Stabilizing All 905 Core Tests; Journal Schema 13 & Manifest Schema 3 Preserved)
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**:
  - Hardened `StartMiniLoopbackFtpServer` (`MLSD`, `LIST`, `MLST`, `SIZE`, `MDTM`, `RETR`, `RNTO`, `DELE`) against concurrent `FileNotFoundException`/`IOException` races on `.ftpdx_tmp_*`/`.ftpdx_old_*` files that previously aborted the control socket after `150` (causing 30s stalls or `V241_P2_06` failures under `NewUpload` + concurrent workers).
  - Added `EPSV` (`229`) support and ensured data socket and listener cleanup prior to sending `226 Transfer complete`.
  - Added full run context (`transferMode`, `backupOn`, `simDelayMs`, `ac2Mode`), `res.Failures[0]`, and `FatalAbortReason` to benchmark error details and CI smoke assertions.
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: Detached `WireCommandObservationObserver` and `WireCommandDetailObserver` when returning healthy backup clients to `preConnectedClients`.
- **`src/FTPDX.Core/AutoCommand2Engine.cs` & `src/FTPDX.Core/TransferPerformanceEngine.cs`**: Exposed `MaxDirectories`/`MaxTotalEntries` on `BoundedSmartMetadataCache` and updated `UploadBatchOptimizationContext.StoreExistingDirectoryListing()` to check `_backingCache.MaxTotalEntries` and exact stale-token rejection deltas.

## [2.4.8] - 2026-12-23

### Auto-Command 2.0 Stabilization — Unified Bounded Cache, Streaming Wire Telemetry & Long-Running WAN Benchmark (All 5 v2.4.7 P2 Findings Resolved; Journal Schema 13 & Manifest Schema 3 Preserved)
- **P2-01 (Unified Bounded PreScan + Smart Metadata Cache)**: Backed `UploadBatchOptimizationContext` directly with `BoundedSmartMetadataCache`, eliminating duplicate entry retention and enforcing >100,000-entry single-directory rejection across both caches with safe fallback.
- **P2-02 (Unified Site, Subtree & Single-Flight Invalidation)**: Added `InvalidateAll()` / `InvalidateSubtree()`, pre-PreScan context registration & token fencing, and active `AutoCommand2SessionContext` invalidation so site-wide invalidations, directory delete/rename subtrees, and Single-Flight coalescers stay strictly synchronized.
- **P2-03 (Pre-PreScan Observed Directory Scale Statistics)**: Added bounded TTL `SiteDirectoryScaleCache` (1,024 entries, 15 min) recording observed entry counts (including oversized rejections) and listing duration so `AdaptiveCommandPolicy` skips PreScan on known huge sparse directories prior to listing.
- **P2-04 (Constant-Memory Streaming Telemetry & S3 Prefix Attribution)**: Replaced `ConcurrentQueue<WireCommandObservation>` buffering with `StreamingWireTelemetryAggregator` (O(verbs) memory) and isolated `PrefixHasAnyObjectAsync()` errors to `S3_LIST_PREFIX:syn_500` without duplicating `S3_HEAD`.
- **P2-05 (Configurable Benchmark Timeout & Incremental Persistence)**: Separated CI 120s timeout from configurable/auto-scaled benchmark timeouts, added per-run incremental CSV/JSON persistence with `RunStatus`/`PeakWorkingSetMiB`, recorded `N/A`/`null` backup integrity when no backup targets exist, and clarified `MeasuredNoopResponseMs` vs. `SimulatedCommandDelayMs`.
- **Added Regression Tests (`AutoCommand2Tests.cs`, 20 `[Fact]` tests)**: Added 4 tests covering 100,005-entry PreScan bounds, unified site/subtree/PreScan/Single-Flight invalidation, `SiteDirectoryScaleCache` pre-PreScan adaptation & TTL/cap, and streaming O(verbs) telemetry plus mock-HTTP S3 `HEAD` 404 + Prefix 500 attribution.

## [2.4.7] - 2026-12-23

### Test Build Fix (CS1061 `TransferPerformanceReport.PhaseWallDurations` Property Name)
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**: Fixed `perf.PhaseDurations` references on lines 1445–1446 to `perf.PhaseWallDurations`, resolving all 4 `CS1061` test build errors (`FTPDX.Core`, Journal Schema 13, and Manifest Schema 3 unchanged).

## [2.4.6] - 2026-12-22

### Build Fix (CS0103 `try`/`finally` Variable Scoping & `disposeClientAsync` Quarantine Guard Placement)
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Hoisted `batchOptCtx`, `batchAc2Cache`, `batchPreparedAc2Cache`, and `batchRetryAc2Cache` before the outer `try` blocks in `UploadPathsAsync()`, `ExecutePreparedJobsAsync()`, and `RetryFailedItemsAsync()` so their `finally` blocks can safely remove them.
  - Restored `disposeClientAsync: (c, _) => c.DisposeAsync()` in `BackupExistingRemoteFilesBeforeUploadAsync()` and placed the `autoCommand2Ctx.IsClientQuarantined(c)` guard on `disposeClientAsync` inside `ExecuteJobsAsync()` where `autoCommand2Ctx` is in scope.
  - Journal Schema 13, Manifest Schema 3, and all v2.4.4/v2.4.5 features and tests remain unchanged.

## [2.4.5] - 2026-12-22

### Build Fix (CS0051 Accessibility Alignment in `AutoCommand2SessionContext`)
- **`src/FTPDX.Core/AutoCommand2Engine.cs`**: Changed `QuarantineClientUntilCompleted()` (line 1091) and `IsClientQuarantined()` (line 1114) from `public` to `internal` to match the `internal` accessibility of `IRemoteStorageClient`, resolving both `CS0051` errors while keeping access intact for `FTPDX`, `FTPDX.Desktop`, and `FTPDX.Core.Tests` via `InternalsVisibleTo` (Journal Schema 13 & Manifest Schema 3 preserved).

## [2.4.4] - 2026-12-22

### Auto-Command 2.0 Stabilization, Telemetry Accuracy & Non-FTP Recursion Fix (All 5 v2.4.3 P2 Findings Addressed; Journal Schema 13 & Manifest Schema 3 Preserved)
- **Critical Fix (`src/FTPDX.Core/RemoteStorageClients.cs`)**: Eliminated infinite self-recursion in `EmitNonFtpProbeObservation()` across `SftpRemoteStorageClient`, `WebDavRemoteStorageClient`, and `S3RemoteStorageClient`.
- **P2-01 (Abandoned Single-Flight Quarantine & Freshness Check)**: Added `onLeaderAbandonedWhileRunning` and `QuarantineClientUntilCompleted()` (async disposal after completion, blocking pool reuse and premature disposal) and enforced `isStillFresh` checks on `DirectoryEnsureCoalescer`.
- **P2-02 (Single-Directory & Mutation-Version Caps + Active Batch Invalidation)**: Rejected single directories exceeding `_maxTotalEntries`, capped `_dirMutationVersions` (default `16,384` with `_versionEvictionEpoch`), captured PreScan tokens before probing, and tracked active batch caches for invalidation on manual/recovery mutations.
- **P2-03 (Adaptive Policy Wiring)**: Uses pre-observed RTT and prior failure rate prior to PreScan, removes unused `EnableDownloadMetadataCaching`, and records `ActualStrategyExecuted` / `ActualPreScanExecuted`.
- **P2-04 (Phase & Synthetic Status Code Accuracy)**: Added `IsSyntheticStatusCode` and `Phase` (`PreScan` / `Backup` / `Transfer`) to `WireCommandObservation`, separated `S3_LIST_PREFIX` from `S3_HEAD` (`FromSingleAtomicCommand = false`), and tracked atomic vs. multi-RTT probe counts.
- **P2-05 (Multi-Mode Benchmark Engine)**: Added `MeasureControlNoopRttMsAsync()` (`null`/`unmeasured` on failure), `NewUpload`/`OverwriteUpload`/`NewDownload`/`OverwriteDownload`, Backup ON/OFF, per-phase timings, backup SHA-256 checks, and `median`/`min`/`max`/`spread` stats (`benchmarks/run_ftpdx_v244_benchmark.ps1` / `.sh`).

## [2.4.3] - 2026-12-22

### 1-RTT Atomic Probe for Pre-Upload Backup & Post-Rebackup Verification (Zero Unnecessary `MDTM` / `SIZE` Calls; All 897 Core Tests Passing)
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - Upgraded `BackupExistingRemoteFilesBeforeUploadAsync()` to use single-RTT `ProbeRemoteFileMetadataAtomicAsync()` when Auto-Command 2.0 is enabled, compressing `EXIST` + `SIZE` + `MDTM` (3 RTTs) into 1 `MLST` / `LSTAT` / `PROPFIND` / `HEAD` RTT (falling back individually only when size or modify is absent).
  - Upgraded post-rebackup metadata verification in `VerifyOrRebackupBeforeOverwriteAsync()` to use single-RTT `ProbeRemoteFileMetadataAtomicAsync()`.
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**: Closed data sockets prior to sending `226 Transfer complete` in `StartMiniLoopbackFtpServer` (`MLSD` / `LIST` / `RETR`) to follow RFC 959 EOF ordering cleanly and reduce CI test runtime.

## [2.4.2] - 2026-12-22

### Build Fix (CS0103 Batch Metadata Cache Variable Scoping & `ExecuteJobsAsync` Handoff)
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: Hoisted `batchAc2Cache`, `batchPreparedAc2Cache`, and `batchRetryAc2Cache` out of the PreScan `try` blocks in `UploadPathsAsync()`, `ExecutePreparedJobsAsync()`, and `RetryFailedItemsAsync()`, removed the unintended argument from `BackupExistingRemoteFilesBeforeUploadAsync()`, and wired it to `ExecuteJobsAsync(..., batchSmartMetadataCache: ...)` across all three entry points (Journal Schema 13 & Manifest Schema 3 preserved).

## [2.4.1] - 2026-12-22

### Auto-Command 2.0 Safety Hardening, Accurate Wire Telemetry & Real WAN Benchmark Engine (All 8 v2.4.0 Review Findings Resolved; Journal Schema 13 & Manifest Schema 3 Preserved)
- **P1-01 (Fresh Pre-Staging Atomic Probe)**: Removed stale `lastFreshPreSwapMainProbe` reuse in `ExecuteSafeUploadCoreAsync()`; now runs a fresh 1-RTT `ProbeMainMetadataAtomicAsync()` immediately before `MAIN -> OLD` staging so mid-flight directory replacements or size changes are always caught before renaming.
- **P1-02 (Live Final Download Skip Check)**: Removed cached-size returns from `ShouldSkipSameSizeDownloadWithLiveRemoteSizeAsync`; always probes live server state (1-RTT atomic probe when Auto-Command 2.0 is ON) so externally updated files are never skipped.
- **P2-01 (Windows Auto-Command 2.0 OFF Persistence)**: Fixed `MainForm.cs` startup initialization via shared `ApplyTransferSettings(_settings)` and `_chkAutoCommand2.Checked = _settings.EnableAutoCommand2`, removed stray line in `_chkAutoPipeline.CheckedChanged`, and persisted in `SaveCurrentSettings()`.
- **P2-02 (Atomic Versioned Cache Stores, Full Invalidation & Connection-Safe Single-Flight)**: Added `CaptureStoreToken()`/`TryStoreDirectoryListingIfVersionMatches()`, `ClearAll()` epoch fencing, batch-scoped caches, worker reconnect generation bumps, invalidation on manual delete/rename/mkdir/refresh/recovery, and `bindLeaderLifetime` leader-cancel safety in `SingleFlightCoalescer`.
- **P2-03 (RFC 3659 MLST `modify` Parsing)**: Added `TryParseMlstModifyUtc()` in `ParseRawMlstReply()` (UTC + fractional seconds) eliminating unnecessary `MDTM` commands when MLST returns `modify`, and tracked `UsedSingleRawMlst` accurately in `TryExecuteRawMlstObjectInfoDetailedAsync()`.
- **P2-04 (Wired Adaptive Command Optimization)**: Probed real server structured-listing capability (`DetectActiveServerStructuredListingSupport`), honored `PreferDirectoryListingPreScan` before PreScan, and wired `DirectoryEnsureCoalescer`.
- **P2-05 (Accurate Wire Command Telemetry)**: Introduced `WireCommandObservation` separating `SentCount`, `ReplyCount`, `FinalReplyCount`, initial vs. completion latency, per-batch cache deltas, and zero AC2 attribution when OFF.
- **P2-06 (Configurable Real WAN Benchmark Engine)**: Updated `benchmarks/run_ftpdx_v241_benchmark.ps1` and `.sh` to run the real loopback WAN benchmark engine (`FTPDX_BENCH_RUN=1`) across configurable RTTs (`0..200ms`), file counts, and iterations, exporting transfer wall time, measured RTT, wire command counts, files/s, MiB/s, SHA-256 verification, and raw CSV/JSON.

## [2.4.0] - 2026-12-22

### Auto-Command 2.0 — Protocol Command & RTT Optimization Across All 5 Protocols (Auto-Recovery 2.1, Journal Schema 13 & Manifest Schema 3 Fully Preserved)
- **New `src/FTPDX.Core/AutoCommand2Engine.cs` (8 Integrated Optimization Components)**:
  - **Command Deduplication & PreSwap Optimization**: Implemented single-RTT `ProbeRemoteFileMetadataAtomicAsync()` across FTP/FTPS (raw `MLST`), SFTP (`LSTAT`), WebDAV (`PROPFIND Depth:0`), and Amazon S3 (`HEAD`), compressing `VerifyOrRebackupBeforeOverwriteAsync()` (3 RTTs -> 1 RTT), `ReadLiveOverwriteMetadataAsync()`, and PreSwap -> Two-Stage OLD staging size checks without sacrificing safety.
  - **Command Coalescing (`SingleFlightCoalescer<TKey, TValue>`)**: Merges concurrent identical parent-directory listings and probes across workers with isolated single-waiter cancellation, non-cached errors, and mutation-version freshness checks.
  - **Bounded Smart Metadata Cache (`BoundedSmartMetadataCache`)**: Strictly scoped by host, port, account, protocol, `ResourceKey`, `SiteKey`, connection generation, WebDAV base path, S3 bucket, and path with bounded LRU limits (4,096 dirs / 100,000 entries) and immediate invalidation on writes, deletes, renames, disconnects, and reconnects.
  - **Capability Optimization (`SiteCapabilityRegistry`)**: Tracks confirmed unsupported commands per `(SiteKey, ConnectionGeneration)` while never confusing `550` not-found/permission-denied or `4xx` transient errors with unsupported commands.
  - **Adaptive Command Optimization (`AdaptiveCommandPolicy`)**: Automatically chooses between batch directory listing sharing and targeted probes using measured RTT, files-per-directory density, server features, and failure rate.
  - **Performance Intelligence**: Extended `FtpWireTelemetryLogger` and `TransferPerformanceMonitor` with per-verb wire command counts/latencies, `command:5xx` breakdowns, and measured Auto-Command 2.0 deduplication/coalescing/cache/skip/reuse/fallback/mandatory-safety counters in text, JSON, and AI diagnostic reports.
- **Settings & Bilingual UI (`EnableAutoCommand2` default ON, `SettingsVersion = 9`)**: Added `⚡ Auto-Command 2.0` toggle to both WinForms (`MainForm.cs`) and Avalonia (`MainWindow.cs`) with JA/EN localization and seamless fallback to v2.3 command behavior when OFF.
- **Safety Guarantees Preserved**: Final pre-swap absence checks, post-publish verification, pre-delete/pre-restore SHA-256 guards, Journal Schema 13, Manifest Schema 3, Auto-Recovery 2.1, and Circuit Breaker remain completely intact.
- **Tests, Architecture Docs & Benchmark Scripts**: Added `tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`, bilingual `docs/06_AUTO_COMMAND_2_DESIGN.md` & `docs/en/06_AUTO_COMMAND_2_DESIGN.md`, and reproducible benchmark scripts under `benchmarks/`.

## [2.3.33] - 2026-12-21

### Targeted Preservation History Maintenance Fixes (Both v2.3.32 P2 Findings Resolved; Schema 13 & Manifest Schema 3 Preserved)
- **P2-01 (Validate Ancestor Hierarchy Above Preservation Root & `ManifestPath` Against Symlinks/Junctions)**: Added `ValidatePreservationPathNoReparsePointStrict()` built on existing `ValidateNoReparsePointFromRoot()` and `LinkTarget`, integrating it into both `LoadRetainedPreservationRecordsInternalDetailed()` (covering ancestors above `recovery_preserved`) and `VerifyPreservationManifestCore()` (covering `ManifestPath` and its ancestors) while continuing to permit allowed OS system symlinks and non-symlinked relocated directories.
- **P2-02 (Unified WebDAV/S3 Storage-Boundary Rules for Key-Filter History API)**: Updated `EvaluateConnectionScopeDetailed()` to use `TargetRequiresSiteKeyForStorageBoundary()` and `TryExtractS3BucketFromSiteKey()` regardless of whether `FtpConnectionInfo` or raw `(hostFilter, resourceKeyFilter, siteKeyFilter)` was passed, treating SiteKey-less WebDAV records and unverified SiteKey-less S3 records as `UnverifiableMissingScope` while keeping disconnected/global diagnostics intact.
- **Added Regression Tests (113 tests in `AutoRecovery2Tests.cs`)**: Added 2 tests covering symlinked/junctioned preservation root parent hierarchies, symlinked `ManifestPath` targets, legitimate relocated roots, and key-filter API parity for SiteKey-less WebDAV and S3 legacy records.

## [2.3.32] - 2026-12-21

### WebDAV Trailing-Whitespace Preservation, Preservation BFS Link/Cycle Protection & SiteKey-Less WebDAV/S3 Error Isolation (All 3 v2.3.31 Findings Resolved; Schema 13 & Manifest Schema 3 Preserved)
- **P1-01 (Preserve Trailing & Space-Only WebDAV Base Paths)**: Removed segment-stripping `.Trim()` from `WebDavRemoteStorageClient.NormalizeWebDavBasePath()`, added `NormalizeWebDavBasePathUserInput()` and `ValidateWebDavBasePath()`, and aligned `BookmarkManager.HasSameConnectionIdentity()`, `DesktopDialogs.cs`, and bookmark save/reload helpers so `/project%20` (`/project `), `/project%20%20` (`/project  `), and `/%20` (`/ `) remain consistent across request URIs, `SiteKey`, canonical paths, and bookmarks while rejecting invalid paths (`..`, `//`, control characters) and preserving legacy bookmarks.
- **P2-01 (Symlink / Junction & Out-of-Root Protection in Preservation Folder BFS)**: Integrated existing `IsReparsePointStrict()`, `IsPathUnderDirectory()`, `NormalizeDirectoryPathPreservingRoot()`, `IsAllowedOsSystemSymlink()`, and `LinkTarget` checks into `LoadRetainedPreservationRecordsInternalDetailed()` across the root, host directories, child directories, and completion files so cyclic or escaping links are excluded and recorded as unverifiable without halting healthy sibling folders.
- **P2-02 (Treat SiteKey-Less WebDAV/S3 Error Records as Unscoped)**: Added `TargetRequiresSiteKeyForStorageBoundary()` in `IsUnverifiableRecordScopedToTarget()` so WebDAV (base-path boundary) and S3 (bucket boundary) never confirm scope from `ResourceKey` alone when `SiteKey` is missing, preventing foreign base-path or bucket paths from leaking into scoped AI diagnostic reports while keeping counts, reason summaries, explicit global diagnostics, and FTP isolation intact.
- **Added Regression Tests (111 tests in `AutoRecovery2Tests.cs`)**: Added 3 tests covering `/project%20`, `/project%20%20`, and `/%20` URI/SiteKey/bookmark parity, cyclic & outside-root symlinks/junctions with healthy sibling retrieval, and SiteKey-less WebDAV base-path & S3 bucket error-record diagnostic isolation.

## [2.3.31] - 2026-12-21

### WebDAV URL Double-Encoding Fix, `host:port` / IPv6 Parsing & Resilient Scoped Preservation History Traversal (All 3 v2.3.30 Findings Resolved; Schema 13 & Manifest Schema 3 Preserved)
- **P1-01 (Prevent WebDAV URL Double-Encoding & Parse Schemeless `host:port` / IPv6 Safely)**:
  - Added `WebDavRemoteStorageClient.TryParseAndDecodeWebDavUrlPath()` to validate and single-decode WebDAV URL segments into internal unencoded `WebDavBasePath` values so spaces (`%20`), Japanese names, and literal percent signs (`%25`) are encoded once in `BuildWebDavUri()`, while rejecting malformed escapes, encoded separators (`%2F`, `%5C`), and traversal segments (`.`, `..`) with localized JA/EN errors (`msg.conn_invalid_webdav_url_path`).
  - Added `FtpTransferEngine.TryParseSchemelessHostAndPort()` and IPv6-safe `NormalizeHostOnly()` so `dav.example.com:8443`, `[::1]:8443`, and bare `::1` preserve host/port accurately and trigger port-conflict errors against conflicting explicit port fields (`msg.conn_invalid_host_port_input` for malformed inputs; legacy bookmarks preserved).
- **P2-01 (Per-Directory BFS Preservation Traversal & Root Error Classification)**: Replaced `Directory.GetFiles(..., AllDirectories)`, `Directory.Exists()`, and the empty outer `catch { }` in `LoadRetainedPreservationRecordsInternalDetailed()` with `File.GetAttributes()` root validation and per-directory BFS traversal so an unreadable subfolder only records itself as unverifiable while sibling healthy folders still load completely.
- **P2-02 (Protect Unscoped Unverifiable Detail Paths in Scoped AI Diagnostic Reports)**: Added `UnverifiablePreservationHistoryItem.IsScopeConfirmedForConnection` and `ResolvedScopeDetail` so conflicting/unscoped records never leak foreign account paths into another account's scoped AI diagnostic report, showing only counts and reason summaries unless an explicit global diagnostic (`includeUnscopedUnverifiableDetails: true` or disconnected mode) is requested.
- **Added Regression Tests (108 tests in `AutoRecovery2Tests.cs`)**: Added 3 tests covering WebDAV space/Japanese/`%25` request URI verification & ambiguous URL rejection & `host:port` conflicts & IPv6 compatibility, single-subfolder access denial with healthy sibling retrieval & root access denial classification, and cross-account diagnostic isolation with explicit global inspection.

## [2.3.30] - 2026-12-21

### Unscoped Preservation History Manifest Error Classification Fix (All 877 Core Tests Passing)
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: Updated the unscoped branch in `EvaluateConnectionScopeDetailed()` so global/disconnected queries and AI diagnostic reports invoke `ResolveCompletionRecordScopeKeysDetailed()` and accurately classify `AccessDenied`, `TransientIoError`, and `ManifestCorrupt` manifests into `UnverifiableItems`, while preserving `MatchedUnverifiedManifestMissing` for missing-manifest records.

## [2.3.29] - 2026-12-21

### Final Connection Settings & Preservation History Polish (All 3 v2.3.28 Findings Resolved; Schema 13 & Manifest Schema 3 Preserved)
- **P1-01 (Omitted-Port & Explicit-Root URL Conflict Detection + Persisted Bookmark Explicit Flags)**: Updated `ResolveConnectionInfoFromInputs()` so port-omitted full URLs (`https://dav.example.com/staging`) check their scheme default port (443/80) against an explicitly configured port (e.g., 8443) with localized JA/EN conflict messages (`msg.conn_conflict_url_default_port`), and added `TryHasExplicitUrlRootPath()` so explicit root URLs (`https://dav.example.com/`) detect conflicts against an explicit base path (e.g., `/production`). Added backward-compatible nullable flags (`PortExplicitlyConfigured`, `WebDavBasePathExplicitlyConfigured`, `S3UseHttpExplicitlyConfigured`) to `FtpBookmark` so explicit 443, `"/"`, and S3 HTTPS (`S3UseHttp=false`) survive bookmark save/reload without altering legacy bookmarks, and guarded WinForms programmatic S3 port switches from falsely marking explicit edits.
- **P2-01 (One-Shot Verification Run Token Scope)**: Removed persistent `activeVerifyRunToken` from `MainForm.cs` and `DesktopDialogs.cs`, passing `oneShotFreshRunToken` only to the immediate post-verification refresh while normal/canceled/error refreshes pass `null`, ensuring subsequent refreshes honestly downgrade to `CachedPastFullSha256Verified` even after same-size/same-timestamp content edits (pre-delete/pre-restore strict guards untouched).
- **P2-02 (Structured Manifest Error Classification During History Loading & Unverifiable Reporting)**: Added `CompletionScopeEvaluationKind`, `UnverifiablePreservationHistoryItem`, `RetainedPreservationLoadResult`, and `LoadRetainedPreservationRecordsDetailed()` using `VerifyPreservationManifestMetadataOnlyWithStatusStrict()` without `File.Exists()` masking. True connection mismatches (`ExcludedDifferentConnection`) remain strictly isolated, while unreadable/corrupt/unscoped items are reported with counts and reasons in WinForms, Avalonia, and AI diagnostic reports without aborting healthy records.
- **Added Regression Tests (105 tests in `AutoRecovery2Tests.cs`)**: Added 3 tests covering explicit 8443→omitted-port URL conflict (JA/EN), explicit `/production`→explicit root URL conflict, bookmark explicit-default persistence, one-shot token expiry after same-size/same-timestamp edits, and detailed history loading across locked/access-denied/corrupt manifests without cross-account leakage.

## [2.3.28] - 2026-12-20

### Connection Settings & Preservation Verification Display Polish (All 3 v2.3.27 Findings Resolved; Schema 13 & Manifest Schema 3 Preserved)
- **P1-01 (Explicit Standard URL Ports, Explicit Root `/` & Explicit S3 HTTPS Conflict Detection)**: Added `TryExtractExplicitUrlPort()` so explicit default ports (`:443`, `:80`, including IPv6 literals) are detected instead of bypassed by `Uri.IsDefaultPort`. Introduced shared `FtpTransferEngine.ConnectionUiExplicitState` across both WinForms (`MainForm.cs`) and Avalonia (`MainWindow.cs`) to distinguish explicit port, WebDAV root `"/"`, and S3 HTTPS (`S3UseHttp = false`) settings from defaults/URL auto-extractions, blocking mismatches with localized JA/EN conflict messages (`msg.conn_conflict_*`).
- **P2-01 (Remove Stale GUI Verification Cache & Always Evaluate Latest Metadata)**: Removed GUI-side `lastFreshVerifyResults` from `MainForm.cs` and `DesktopDialogs.cs` in favor of Core `EvaluatePreservationRecordMetadataFast(hr, activeVerifyRunToken)`, ensuring live file deletions/modifications immediately appear on refresh and canceled re-verifications honestly downgrade prior runs to `CachedPastFullSha256Verified` without synchronous large-file reads.
- **P2-02 (Accurate Manifest & Candidate Access/I/O Error Classification)**: Replaced `File.Exists()`-based missing assumptions in `VerifyPreservationManifestCore()` and `ComputePreservedFilesStatFingerprint()` with direct file open / `File.GetAttributes()` exception classification (`ManifestMissing`, `ManifestCorrupt`, `AccessDenied`, `TransientIoError`, `MissingPreservedFiles`) via `VerifyPreservationManifestMetadataOnlyWithStatusStrict()`, keeping batch verification resilient and pre-delete/pre-restore guards strictly fail-closed.
- **Added Regression Tests (102 tests in `AutoRecovery2Tests.cs`)**: Added 3 tests covering 8443→explicit `:443` URL switching & localized conflict detection, explicit `"/"` & S3 HTTPS conflicts, bookmark round-trips, live refresh after deletion & canceled re-verify downgrade, and manifest missing/corrupt/locked/access-denied classification with strict guard checks.

## [2.3.27] - 2026-12-20

### URL-Change Setting Isolation, Honest Past-Verification Cache Display & Per-Record Fault Tolerance (All 3 v2.3.26 Findings Resolved; Schema 13 & Manifest Schema 3 Preserved)
- **P1-01 (Separate Auto-Extracted URL Settings from Explicit Settings & Block Conflicts)**: Added `FtpTransferEngine.ResolveConnectionInfoFromInputs()` (`ConnectionResolutionResult`) distinguishing URL-extracted WebDAV base paths and S3 HTTP flags from explicit user/bookmark settings. Stopped `MainWindow.SaveCurrentBookmarkAsync()` from overwriting `_advancedOptions` with auto-extracted URL values, wired `ApplyNormalizedConnectionInfoToBookmark()` across both Avalonia (`MainWindow.cs`) and WinForms (`MainForm.cs`), and blocked conflicting URL vs. explicit settings on connect/save with consistent security-flag warnings.
- **P2-01 (Honest Past-Cache Labeling with Full UTC Date & Mid-Verification Drift Detection)**: Added `CachedPastFullSha256Verified`, `CachedPastContentHashMismatch`, `ReverificationRequired`, and `FileChangedDuringVerification` statuses so cached hits explicitly display full `yyyy-MM-dd HH:mm:ssZ` timestamps and note that content was not re-verified now, while comparing pre/post file stats during full SHA-256 verification (pre-delete/pre-restore `VerifyFullCandidatePreservationManifestStrict()` remains strictly uncached).
- **P2-02 (Continue Batch Verification Across Per-File Access/I/O Errors & Responsive Chunked Cancellation)**: Classified missing files, `AccessDenied`, `TransientIoError`, and `ContentHashMismatch` per record so a single unreadable file never aborts remaining records, switched full verification to 64 KiB chunked `IncrementalHash` async reads for prompt mid-file cancellation, added `SummarizePreservationVerificationResults()` counts to WinForms/Avalonia UI and AI diagnostics, and wrapped background diagnostic copy calls in `try/catch`.
- **Added Regression Tests (99 tests in `AutoRecovery2Tests.cs`)**: Added 3 tests covering WebDAV `production`→`staging` and S3 `http`→`https` switching plus explicit-setting preservation & conflict blocking, same-size/same-timestamp tamper cache labeling & real-guard enforcement, and per-record batch fault tolerance plus deterministic mid-file chunk cancellation.

## [2.3.26] - 2026-12-20

### Connection Bookmark Parity & Non-Blocking Preservation Verification (All 4 v2.3.25 Findings Resolved; Schema 13 & Manifest Schema 3 Preserved)
- **P1-01 (Unified Connection Normalization for Bookmark Save & Security Notices on macOS/Linux and Windows)**: Added shared `FtpTransferEngine.NormalizeConnectionInfoFromInputs()`, `ApplyNormalizedConnectionInfoToBookmark()`, and `CreateConnectionInfoFromBookmark()` and updated both Avalonia (`MainWindow.cs`) and WinForms (`MainForm.cs`) so bookmark saving and HTTP security notices use normalized `info.Host`, `info.Port`, `info.WebDavBasePath`, and `info.S3UseHttp` without altering explicit legacy bookmark settings.
- **P2-01 (Always Cross-Check Completion Records Against Verified Manifest + Nested WebDAV Scope Protection)**: Removed early return in `ResolveCompletionRecordScopeKeys()` so completion records carrying both `ResourceKey` and `SiteKey` are still cross-checked against the SHA-256-verified manifest snapshot whenever a manifest exists on disk. Missing manifests remain viewable as unverified, and SiteKey-less legacy WebDAV records no longer rely on ambiguous base-path prefix matching across nested WebDAV paths.
- **P2-02 (Fast O(1) Metadata Verification for Diagnostics/UI + Async Cancellable Full SHA-256 Verification)**: Replaced synchronous full-file hashing in `BuildAiRecoveryDiagnosticReport()` with O(1) `EvaluatePreservationRecordMetadataFast()` (manifest integrity + file existence/size only) and added background, cancellable `VerifyRetainedPreservationRecordsFullAsync()` with a localized PC Preservation status column and async verify/cancel button in both WinForms and Avalonia dialogs, while keeping pre-delete/pre-restore `VerifyFullCandidatePreservationManifestStrict()` untouched.
- **P2-03 (Legacy `host:port` Preservation Directory Compatibility)**: Extended `DoesLegacyPreservationHostDirectoryMatch()` to match schemeless `host_port` folders (e.g., `dav.example.com_8443`) while still enforcing strict `ResourceKey`/`SiteKey` scope verification.
- **Added Regression Tests (96 tests in `AutoRecovery2Tests.cs`)**: Added 4 tests covering WebDAV URL basePath & S3 HTTP bookmark round-trips, completion-vs-manifest mismatch rejection & nested WebDAV isolation, non-blocking metadata check & async cancellable full SHA-256 verification, and legacy `host_port` directory retrieval.

## [2.3.25] - 2026-12-20

### Preservation History Verification, Compatibility & Protocol Host Normalization Finalization (All 3 v2.3.24 P2 Findings Resolved; Schema 13 & Manifest Schema 3 Preserved)
- **P2-01 (Use SHA-256-Verified `OriginalSnapshotV3` & Validate Scope Key Consistency)**: Hardened `VerifyFullCandidatePreservationManifestStrict()` and added `VerifyPreservationManifestMetadataOnlyStrict()` to verify outer duplicate fields (`ResourceKey`, `RemotePath`, `OriginalJournalEntry`) against SHA-256-verified `OriginalSnapshotV3` (Schema 3) and verified legacy DTOs (Schema 1/2). Updated `ResolveCompletionRecordScopeKeys()` to derive Schema 3 scope strictly from `OriginalSnapshotV3`, validate `ResourceKey`/`SiteKey` consistency via `AreResourceKeyAndSiteKeyConsistent()`, block unidentifiable records from leaking across accounts, and distinguish verified vs. unverified PC preservation files in diagnostics.
- **P2-02 (Distinguish Legacy S3/WebDAV Virtual Paths from Canonical Paths)**: Added `ResolveRetainedPathForDisplay()` (`RetainedPathFormatKind`: `Direct`, `Canonical`, `LegacyVirtual`, `Unconfirmed`) so legacy virtual paths whose prefix collides with an S3 bucket name or WebDAV base path are never mis-stripped, while unconfirmable paths stay raw with `[形式未確認]` instead of being destructively rewritten.
- **P2-03 (Unified Protocol-Aware Host Normalization & Legacy URL-Folder Compatibility)**: Aligned `NormalizePreservationHostDirectoryName()` with `BuildResourceKey()` protocol host extraction, aligned Avalonia `MainWindow.BuildConnectionInfoFromUi()` with WinForms URL host extraction, and updated `LoadRetainedPreservationRecordsInternal()` to scan legacy mixed-case and URL-prefixed (`https___...` / `http___...`) preservation directories while maintaining strict `ResourceKey`/`SiteKey` isolation.
- **Added Regression Tests (92 tests in `AutoRecovery2Tests.cs`)**: Added 3 tests covering outer Schema 3 metadata tampering, completion key conflicts, unidentifiable history isolation, PC file missing verification status, S3/WebDAV bucket/basePath-colliding legacy virtual paths & `Unconfirmed` handling, and WebDAV/S3 URL-form vs. host-form legacy folder lookup.

## [2.3.24] - 2026-12-20

### macOS CI 528-File Cancel/Re-Upload Test Alignment for Non-Atomic Retained Candidates (861/861 Across All 3 OSes)
- **`tests/FTPDX.Core.Tests/AutoRecovery2Tests.cs`**: Isolated `RecoveryPreservationDirectoryOverride` inside `RealLoopbackFtp_528FileOverwrite_TwoStageNoOverwriteServer_WanLatency_CancelAndSameProcessReupload_NoManualRecovery_FullSha256()` and verified that when Pass 1 cancellation hits mid-final-`RNTO` and Pass 2 rescues via Stage-2 Full-Candidate Preservation on plain FTP, every remaining `*ftpdx*` file on the server matches `LoadRetainedPreservationRecords()` with a strictly verified PC preservation manifest and zero untracked leftovers.

## [2.3.23] - 2026-12-20

### Regression Test Log Label Alignment (All 861 Core Tests Passing)
- **`tests/FTPDX.Core.Tests/AutoRecovery2Tests.cs`**: Updated the expected warning log label in `V2311_P1_02_PreservedAuxCleanup_RetainPolicyPreservesNonAtomicCandidate_AndPreDeleteDriftAbortsVerifiedDelete()` (L6652) to match the unified `公開Web要確認警告` wording introduced in v2.3.22 (P2-01).

## [2.3.22] - 2026-12-20

### Preservation History Management Final Polish (All 3 v2.3.21 P2 Findings Resolved; Schema 13 & Manifest Schema 3 Preserved)
- **P2-01 (Web-Exposure Review Warnings for Random-Named Auxiliary Files & Public Web Directories)**: Extended `IsWebSensitiveAuxiliaryPath(remotePath, originalTargetRemotePath)` and added `IsUnderPublicWebDirectory()` so random-named `._ftpdx_<guid>.ftpdxold` files inherit sensitivity from original targets (`.php`, `.json`, `.env`, `.config`, `.yml`, `.xml`, `.htaccess`, etc.) and flag auxiliary files under common public web directories (`httpdocs`, `public_html`, `www`, `htdocs`, etc.) consistently across transfer logs, next-connect recovery logs, AI diagnostics, WinForms (`MainForm.cs`), and Avalonia (`DesktopDialogs.cs`), without asserting actual web server exposure from FTP metadata alone.
- **P2-02 (Unified Canonical Path Storage for S3 & WebDAV Retained Candidates)**: Recorded newly staged retained `OLD` paths in `ExecuteSafeUploadCoreAsync()` using the canonical journal path (`journal.OldRemotePath` / `ToCanonicalRemotePath()`) rather than virtual `oldRemote`, and added `FormatRetainedPathForDisplay()` for clean UI display and diagnostic annotation while preserving legacy record compatibility.
- **P2-03 (Case-Normalized Host Preservation Directories & Legacy Mixed-Case Lookup)**: Unified preservation host directory naming via `NormalizePreservationHostDirectoryName()` (trimmed lowercase), updated `LoadRetainedPreservationRecordsInternal()` to scan all case-insensitive matching legacy host folders on case-sensitive Linux/macOS filesystems, and hardened legacy manifest scope fallback with `VerifyFullCandidatePreservationManifestStrict()` and conflict rejection.
- **Added Regression Tests (89 tests in `AutoRecovery2Tests.cs`)**: Added 3 tests covering random-named PHP/JSON/.env and public web directory warnings, S3 & WebDAV canonical retained paths and display formatting, mixed-case legacy host folder retrieval, WebDAV distinct base-path isolation, and corrupt legacy manifest fallback rejection.

## [2.3.21] - 2026-12-20

### Test Assertion Alignment (All 858 Core Tests Passing)
- **`tests/FTPDX.Core.Tests/AutoRecovery2Tests.cs`**: Updated the expected diagnostic string in `V2318_P2_01_LoadRetainedPreservationRecords_AndAiDiagnosticReport_ExposeRetainedPathsWithWebExposureWarnings()` to match the `[履歴記録]` tag introduced in v2.3.19 (P2-02).

## [2.3.20] - 2026-12-20

### GitHub Actions Build Fix (.NET 10 Compilation)
- **`src/FTPDX.Core/FtpTransferEngine.cs` (CS0120 / CS0103)**: Passed the `preservedAuxCleanupPolicy` parameter inside static `UploadFileAtomicSafeAsync()` (wired from instance `ExecuteJobsAsync()`) and added the missing `preservedAuxCleanupPolicy` parameter to `ExecuteSafeUploadCoreAsync()`.
- **`MainForm.cs` & `src/FTPDX.Desktop/DesktopDialogs.cs`**: Replaced malformed interpolated quote arguments in the "Open PC Preservation Folder" `explorer.exe` launch with `ProcessStartInfo.ArgumentList.Add(targetDir)`.

## [2.3.19] - 2026-12-20

### Auto-Recovery 2.1 Final Safety & Preservation History Management (All 4 Review Findings Resolved, Schema 13 Preserved)
- **P1-01 (Unified Non-Atomic Delete Avoidance for Newly Staged `OLD` on Preserved Re-Uploads)**: Applied `ResolveEffectivePreservedAuxCleanupPolicy()` to newly created `OLD` files in both `ExecuteSafeUploadCoreAsync()` and next-connect `RecoverSinglePendingUploadCoreV2Async()`. On non-atomic protocols, newly staged `OLD` is safely retained on the server and persisted to `RetainedServerAuxiliaryPaths` and `preservation_completion.json` without blocking future normal re-uploads. Under explicit `VerifiedCleanupForManagedAux`, missing SHA-256 callbacks, `Unsupported`, and unavailable results never permit deletion (zero overhead on normal transfers).
- **P2-01 (Two-Tab Pending Recovery & Preserved History Dialog Accessible at 0 Pending)**: Added `CanOpenRecoveryOrPreservationDialog()` and updated both WinForms (`MainForm.cs`) and Avalonia (`DesktopDialogs.cs`) dialogs with two tabs (`Pending Recovery` / `Preserved History`), enabling opening the dialog, opening the PC preservation folder, inspecting web-exposure warnings, and copying the full AI diagnostic report even when pending entries reach 0 (bilingual JA/EN, no unsafe batch delete).
- **P2-02 (Strict `ResourceKey` / `SiteKey` Isolation & Unlimited Diagnostic Output)**: Persisted backward-compatible `ResourceKey` and `SiteKey` in `PreservationCompletionRecord` (with manifest fallback for older records), isolating accounts on the same host, ports, protocols, S3 buckets, and WebDAV base paths in `LoadRetainedPreservationRecords(FtpConnectionInfo)`. Removed the `.Take(50)` truncation from `BuildAiRecoveryDiagnosticReport()` and explicitly labeled entries as recorded history (live server existence unverified).
- **P2-03 (Complete Raw-JSON Completion Record Verification in `RemoveStrict()`)**: Validated explicit presence of required JSON properties (`SchemaVersion` 1-2, `FinalPhase`, `Outcome`, IDs, `RemotePath`, `ManifestPath`, `ManifestContentSha256`) via `JsonDocument` to block default `Outcome=Completed` bypasses, and verified every journal `RetainedServerAuxiliaryPaths` entry is persisted in `preservation_completion.json`.
- **Expanded Regression Suite (86 tests in `AutoRecovery2Tests.cs`)**: Updated the 534-file test to verify all 66 tracked retained candidates (34 legacy + 32 newly staged `OLD`), zero untracked leftovers, and clean follow-up normal re-upload, plus added targeted tests for P1-01, P2-01, P2-02 (55+ records & account/bucket isolation), and P2-03.

## [2.3.18] - 2026-12-20

### Auto-Recovery 2.1 Final Safety & Preservation Management Hardening (All 6 Review Findings Resolved, Schema 13 Preserved)
- **P1-01 (No Protocol-Name Assumption for WebDAV / S3 Conditional Delete)**: Updated `ResolveEffectivePreservedAuxCleanupPolicy()` so `AutoByProtocol` selects `RetainOnServerWhenNonAtomic` across all protocols (including WebDAV and S3) unless `serverSupportsAtomicConditionalDelete == true` is explicitly confirmed.
- **P1-02 (Protect Newly Created `OLD` & Unpreserved Newly Appeared `MAIN` on Preserved Re-Uploads)**: Added pre-delete live size and SHA-256 verification of newly staged `OLD` against the preserved `MAIN` record in both `ExecuteSafeUploadCoreAsync()` and next-connect `RecoverSinglePendingUploadCoreV2Async()`, and protected newly appeared unpreserved `MAIN` when `MAIN` was absent at preservation time (zero overhead on normal transfers).
- **P2-01 (Retained Server Auxiliary History Visibility & Web Exposure Warnings)**: Added `FtpTransferEngine.LoadRetainedPreservationRecords()` and `IsWebSensitiveAuxiliaryPath()`, integrating retained path counts, PC preservation locations, and `[公開Web注意]` warnings into `BuildAiRecoveryDiagnosticReport()`, `MainForm.cs`, and `DesktopDialogs.cs` without unsafe batch deletion.
- **P2-02 (Two-Stage Pre-Final-Swap Preservation Integrity Guard)**: Enforced `IsLinkedPreservationIntactForEntry()` immediately before two-stage final `RenameCommit`, rolling back cleanly via `TempIntegrityBeforeFinalSwapException` if PC preservation data is missing or corrupted (independent of regular auto-backup settings).
- **P2-03 (Full Content Validation in `UploadRecoveryJournal.RemoveStrict()`)**: Replaced `File.Exists()`-only check with `ValidatePreservationCompletionRecordForRemovalUnlocked()`, parsing `preservation_completion.json` and validating `PriorPreservedEntryId`, `LinkedUploadJournalId`, `RemotePath`, `ManifestContentSha256`, `ManifestPath`, `FinalPhase`, and `Outcome`.
- **P2-04 (Frozen Fixtures for v2.3.8-v2.3.11 Legacy Manifests + 4 New Tests, 83 in `AutoRecovery2Tests.cs`)**: Expanded `V2312_P2_01` with raw JSON fixtures for v2.3.8 (Schema 1), v2.3.9 (Schema 2/V10), v2.3.10 (Schema 2/V11), and v2.3.11 (Schema 2/V12) plus tamper checks, and added targeted tests for P1-02, P2-01, P2-02, and P2-03.

## [2.3.17] - 2026-12-20

### macOS CI Hang Protection, Child-Process Lifecycle Hardening & Zero Compiler Warnings
- **`.github/workflows/build-and-release.yml`**: Added `--blame-hang-timeout 3m --blame-hang-dump-type none --logger "console;verbosity=normal"` to `FTPDX.Core.Tests` so test progress streams live and any hang immediately reports the exact test instead of stalling until the 30-minute job timeout.
- **`tests/FTPDX.Core.Tests/AutoRecovery2Tests.cs`**: Bounded `V2311_RealOsProcessKillChildWorker` sleep (2m → 25s) and `V2312_RealFtpUploadKillChildWorker` upload token (`CancellationToken.None` → 30s CTS), terminated the detached `testhost` worker PID before the `dotnet` wrapper on macOS, and drained redirected stdout/stderr pipes with bounded timeouts.
- **`src/FTPDX.Core/FtpTransferEngine.cs` (CS8601 / CS8604)**: Added explicit null-coalescing (`?? ""`) for `entry.Id`, `entry.ResourceKey`, and `entry.PreservationManifestSha256` in `TryExecuteFullCandidatePreservationReuploadCoreAsync()`.

## [2.3.16] - 2026-12-20

### Fix Concurrent Preservation Directory Name Collision
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: Fixed a concurrency bug in `TryExecuteFullCandidatePreservationReuploadCoreAsync()` where truncating `entry.Id` to its first 12 characters caused parallel workers handling entries with a shared prefix within the same millisecond to collide on the same `presDir` and overwrite each other's `preservation_manifest.json`. Appended a sanitized ID suffix (up to 16 chars) plus a 12-hex GUID nonce to guarantee distinct preservation directories under parallel execution.

## [2.3.15] - 2026-12-20

### Windows (WinForms), macOS & Linux (Avalonia) Build Fixes
- **`MainForm.cs` & `src/FTPDX.Desktop/DesktopDialogs.cs` (CS0117)**: Replaced 3 references to non-existent `LocalizationManager.CurrentLanguage` with `LocalizationManager.CurrentCode`.
- **`src/FTPDX.Desktop/DesktopDialogs.cs` (CS1039 / CS1010)**: Escaped the literal newline inside the interpolated string in `UpdateHintForEntry()` (L827) as `
`.

## [2.3.14] - 2026-12-20

### GitHub Actions Test Suite Stabilization (All 7 Failures & CS8604 Warning Resolved)
- **`RemoteStorageClients.cs` (Non-Compliant FTP `HASH`/`XSHA256` Fallback)**: Updated `ProbeFtpSha256CoreAsync()` to classify digest-less `2xx` replies (e.g., `200 OK` from non-compliant proxies) to `HASH` / `XSHA256` as `Unsupported` instead of `Unknown`, enabling targeted download SHA-256 fallback safely.
- **`AutoRecovery2Tests.cs` (All 7 CI Test Failures & CS8604 Resolved)**:
  - Standardized loopback mock FTP servers across `V236`, `V237`, `V238`, `V2310`, and `V2312` to RFC 959 (`502` on unknown commands, `NOOP`/`OPTS UTF8`, `LIST`/`MLSD`/`RETR`, and `cwd` tracking) and added child `stdout`/`stderr` diagnostics to `V2312`.
  - Updated `V233_P1_01` Case 3 to return `LocalBackupRecoveryStatus.TransientNetworkError` matching its transient communication error intent.
  - Updated `V239_P2_03` simulated network exceptions to include `"connection reset"` so `IsCommunicationCircuitBreakerError` classifies them as network failures rather than local I/O errors.
  - Resolved CS8604 nullable warning in `WriteValidPreservationManifestV3()`.

## [2.3.13] - 2026-12-20

### GitHub Actions Build Fix (.NET 10 Compilation)
- **`UploadRecoveryJournal.cs` (CS1061)**: Removed misplaced higher-schema enum checks (`PriorStateBeforeManualReview` in V8 WAL replay and `PreservationPhase` in V9 WAL replay) and moved both checks into current Schema 13 `ApplyWalIfPresentStrictUnlocked()`.
- **`FtpTransferEngine.cs` (CS0165 / CS8601)**: Initialized `ManagedWorkerPoolSummary? transferPoolSummary = null;` prior to `try/finally` in `ExecuteJobsAsync()` and added null-coalescing for `SiteKey`, `Host`, and `User` in `entrySnapshotForManifest`.
- **`AutoRecovery2Tests.cs` (CS9035)**: Added required `GetVerifiedRemoteSizeAsync` initializer to `ManualRestoreRemoteOps` in `V2312_P2_03_ManualRestoreWithCorruptPreservationManifest_AbortsBeforeTouchingServer()`.

## [2.3.12] - 2026-12-20

### Auto-Recovery 2.1 Final Integration & Upgrade Compatibility (All 7 Review Findings Resolved)
- **P2-01 (Schema-Versioned Preservation Manifest Compatibility)**: Introduced immutable `PreservationManifestOriginalSnapshotV3` (`CurrentManifestSchemaVersion = 3`) so future journal schema additions never invalidate existing manifests, and added fixed-DTO canonical verification for legacy v2.3.8 (Schema 1 / V9), v2.3.9 (Schema 2 / V10), v2.3.10 (Schema 2 / V11), and v2.3.11 (Schema 2 / V12) manifests while failing closed on tampering.
- **P1-01 (Enforce Preservation Integrity Guard Across All Paths Regardless of Regular Backup Setting)**: Added `IsLinkedPreservationIntactForEntry()` and applied it before final swap, before OLD deletion (even when regular auto-backup is OFF), inside `DeleteOldAndVerifyGoneAsync`, and during next-connect `ReuploadLinked` auto-recovery.
- **P1-02 (Protocol-Aware `AutoByProtocol` Default & Strict Pre-Delete Verification)**: Made `PreservedAuxCleanupPolicy.AutoByProtocol` the production default so non-atomic protocols (FTP/FTPS/SFTP) automatically select `RetainOnServerWhenNonAtomic` and persist `RetainedServerAuxiliaryPaths` through Schema 13 journals into `preservation_completion.json`. Hardened `VerifiedCleanupForManagedAux` to block on unavailable size (`-1`), detect same-size different-content pre-delete changes, and require full preservation verification instead of `File.Exists`.
- **P2-02 (Structural `RemoveStrict` Completion Guard & Observed Outcome Tracking, Schema 12 → 13)**: Enforced `preservation_completion.json` existence directly inside `UploadRecoveryJournal.RemoveStrict()`, unified `DirectSwapPending` incomplete cleanup and direct-swap truncated removal onto `TryWritePreservationOutcomeRecordStrict()`, derived final outcomes from actual observed recovery results + `PriorStateBeforeManualReview`, and added lossless Schema 12 → 13 WAL migration.
- **P2-03 (Pre-Mutation Preservation Validation in Manual Recovery)**: Wired `ValidatePreservationBeforeManualServerMutationStrict()` BEFORE server mutations across all 5 manual recovery methods, blocking destructive operations when preservation data is corrupt while allowing non-destructive unlock with warning.
- **P2-04 (Exact Transmitted-Stream SHA-256 via `HashingReadStream`)**: Added zero-copy `HashingReadStream` across FTP/FTPS, SFTP, WebDAV, and S3 uploads (`IRemoteStorageClient.LastUploadedStreamSha256`) so `journal.ExpectedNewSha256` reflects exact transmitted bytes (or stays empty when unavailable, with no extra file copies or network round-trips).
- **P2-05 (Expanded Fault-Injection & Real-FTP Separate-OS-Process Hard-Kill Suite, 79 tests in `AutoRecovery2Tests.cs`)**: Updated the 534-file test for `AutoByProtocol` (`RetainedServerAuxiliaryPaths` verification with zero untracked leftovers) and added tests for legacy v2.3.9/v2.3.10 manifest verification, PC preservation deletion protection, same-size pre-delete drift & negative-size deferral, `RemoveStrict` structural guard & post-retry `Completed` retention, pre-mutation manual corrupt-manifest block, `HashingReadStream`, a real separate OS process hard-killed mid-loopback-FTP-upload with full restart recovery & SHA-256 verification, and Schema 12 → 13 WAL migration.

## [2.3.11] - 2026-12-19

### Auto-Recovery 2.1 Final Integration & Stabilization (All 7 Review Findings Resolved)
- **P2-01 (Separate Missing Expected SHA-256 & Missing Backup Destination from Actual Mismatch)**: Expanded `LocalBackupRecoveryStatus` to 7 states (`ExpectedHashMissingUnverifiable`, `MissingBackupDestination`, etc.). Missing expected SHA-256 with matching size is preserved safely without escalating to `SizeOrContentMismatch`, and missing `LocalBackupPath` avoids infinite transient loops so Stage-2 Full-Candidate Preservation can safely rescue both.
- **P1-01 (Final-Swap Preserved `MAIN` Content Verification)**: Added `SafeUploadRemoteOps.ResolveRemoteFileSha256ForPreservationAsync` (zero overhead when `preservedHandover == null`). Verifies live `MAIN` before direct swap and staged `oldRemote` after two-stage staging against the preserved `MAIN` size and SHA-256 regardless of `AlwaysOverwrite` or regular backup settings, rolling back and protecting on third-party changes.
- **P1-02 (Non-Atomic Protocol Aux Cleanup Policy & Minimized Delete Window)**: Added `PreservedAuxCleanupPolicy` (`VerifiedCleanupForManagedAux` and `RetainOnServerWhenNonAtomic`). Moved local PC preservation verification before server SHA-256 check to remove heavy local I/O between server verification and delete, added an immediate pre-delete size check, and enabled non-destructive retention with web-exposure warnings for non-atomic protocols.
- **P2-02 (Complete `ReuploadLinked` Lifecycle & Schema 11 → 12)**: Added `UploadJournalEntry.PriorPreservedEntryId` (`SchemaVersion = 12` with lossless `UploadJournalEntryV11` / `UploadJournalWalRecordV11` WAL migration across Schema 6–11) and `TryWritePreservationOutcomeRecordStrict()` (`Completed` / `RolledBack` / `Aborted` / `ManualResolved`), enforced before every journal removal with fail-closed protection on write errors.
- **P2-03 (Unified Preservation Termination Across All 5 Manual Recovery Paths)**: Wired `FinalizePreservationBeforeManualJournalRemovalStrict()` into all 5 manual recovery methods to verify manifests and durably record `ManualResolved` outcomes before removing journals.
- **P2-04 (Snapshot-Verified `ExpectedNewSha256`)**: Verified `(Length, LastWriteTimeUtc, SHA-256)` before and after `UploadTempAsync` and only persisted `journal.ExpectedNewSha256` when unchanged, preventing stale hashes from concurrent same-size local edits.
- **P2-05 (Real Separate OS Process Kill & Restart Test + Expanded Suite, 70 tests in `AutoRecovery2Tests.cs`)**: Upgraded the 534-file test to cover `Required` (hashless & missing path) plus full `preservation_completion.json` content assertions across all 32 entries, and added a real separate OS process (`dotnet vstest` + `Process.Kill(entireProcessTree: true)`) recovery test along with targeted tests for P1-01 through P2-04 and Schema 11 → 12 WAL migration.

## [2.3.10] - 2026-12-19

### Auto-Recovery 2.1 Full Preservation Transaction Integration & Final Stabilization (All 9 Review Findings Resolved)
- **P1-01 (Per-Candidate Integrated Re-Verify + Delete)**: Merged split verify/delete loops in `CleanupPending` so each auxiliary candidate undergoes PC preservation guard + live server size/SHA-256 verification immediately before its own delete (keeping candidates intact whenever identity cannot be verified).
- **P1-02 (Unified `PreservationPhase` Guard Across All Recovery Paths)**: Added `UploadRecoveryJournal.IsActivePreservationTransaction()` across V1, V2, connect-time, on-demand batch, and manual recovery paths so active preservation transactions (`PreservationPending`..`ReuploadPending`) are never bypassed or mutated by standard recovery before explicit re-upload resumption.
- **P1-03 (Atomic Old-to-New Journal Handover & `ReuploadLinked`/`Completed` Lifecycle)**: Added `UploadRecoveryJournal.RegisterNewReplacingPreservedReuploadStrict()` to atomically swap `ReuploadPending` into the new upload entry (`PreservationPhase = ReuploadLinked`) in a single mutex-protected write, re-verifying live server state on `ReuploadPending` resume and writing durable `preservation_completion.json` (`Completed`) on upload success.
- **P2-01 (Fix Hardcoded Schema Assertions & Audit All Schema Migration Tests)**: Fixed hardcoded Schema 9/10 assertions in `AutoRecovery2Tests.cs` to validate legacy input schema vs. `UploadJournalDocument.CurrentSchemaVersion` cleanly across Schema 6/7/8/9/10/11.
- **P2-02 (Separate Past `ExpectedNewSha256` from Current Re-Upload Source, Schema 10 → 11)**: Added `UploadJournalEntry.ExpectedNewSha256` (`SchemaVersion = 11` with lossless `UploadJournalEntryV10` / `UploadJournalWalRecordV10` WAL replay), stopped substituting current re-upload source files as past expected targets, and unified `mustVerifyOldContentByHash` across all past `ManualReviewRequired` `OLD` restores.
- **P2-03 (Size-Proportional Budget for Post-Preservation SHA-256 Re-Verification)**: Added `ReadLiveServerCandidateSha256BoundedAsync()` applying size-proportional timeouts to post-preservation live SHA-256 re-verification and mapping internal timeouts cleanly to `TransientDeferred`.
- **P2-04 (Pre-Reconnect Active Epoch Propagation)**: Propagated the newly acquired reconnect lease's `AcquiredEpoch` via `onActiveAttemptEpochChanged` immediately before `await reconnect(ct)` so reconnect failures also use the live attempt Epoch.
- **P2-05 (Separate SHA-256 `Unknown`/Unavailable from `ThirdPartyConcurrentModification`)**: Mapped `Unknown`/`Unsupported`/unavailable SHA-256 probes during pre-delete checks to `TransientDeferred` without poisoning `ManualReviewReasonCode` with `ThirdPartyConcurrentModification` (reserved strictly for observed SHA-256 mismatches).
- **P2-06 (Strengthened Fault-Injection & Integration Tests, 61 tests in `AutoRecovery2Tests.cs`)**: Fixed cleared-path OLD/TEMP assertions, added `preservation_completion.json` assertions to the 534-file test, and added 8 new tests covering P1-01..P2-06 including real 16-worker once-only batch preservation approval and Schema 10 → 11 WAL migration.

## [2.3.9] - 2026-12-19

### Auto-Recovery 2.1 Full-Candidate Preservation Integration & Final Stabilization (All 9 Review Findings Resolved)
- **P1-01 (Apply Missing-Original Protection to Stage 2)**: Updated `TryExecuteFullCandidatePreservationReuploadCoreAsync()` to detect missing-original suspects whenever `OriginalSize >= 0` and both `MAIN` and `OLD` are absent, regardless of leftover `TEMP`.
- **P1-02 (Pre-Delete Live Server Content Re-Verification)**: Re-verifies live server size and SHA-256 right before deleting preserved auxiliary candidates, aborting to `ThirdPartyConcurrentModification` if same-size different-content edits or concurrent updates occurred.
- **P1-03 (Structured `RecoveryContentMatch` Per-Phase Proof)**: Replaced boolean `orig || new` with `RecoveryContentMatch` (`MatchesOriginal`, `MatchesExpectedNew`, `MatchesBoth`, `Mismatch`, `Unverifiable`, `TransientError`), enforcing `MatchesExpectedNew` for `Swapped`/`OldCleanupPending` and `MatchesOriginal` for `OldStagedConfirmed`/`RollbackPending`.
- **P1-04 (Durable Flush, Recomputed Manifest Verification & Resumable Schema 9 → 10 State Machine)**: Added explicit `Flush(flushToDisk: true)` for preserved files and manifest, recomputed canonical manifest SHA-256 plus disk re-verification of every preserved file on read-back, and tracked durable `PreservationPhase` (`PreservationPending` → `PreservationVerified` → `CleanupPending` → `ReuploadPending` → `Completed`) and `LinkedPriorPreservationManifestPath` (Schema 10) while preserving Schema 6/7/8/9 hash-chained WAL compatibility.
- **P2-01 (Resolve Existing Backup Guard Conflict)**: Added independent `VerifyFullCandidatePreservationForCandidateIntact()` for Stage-2 auxiliary cleanup so `LocalBackupRequirement.Unknown` legacy entries can safely clean `OLD` once preservation is verified, without weakening `IsJournalLocalBackupIntact()` or mutating `LocalBackupRequirement`.
- **P2-02 (Dedicated Size-Based Preservation Timeout Budget)**: Separated 8s metadata probe timeouts from size-proportional data preservation timeouts (`ComputePreservationDataTimeout`: 60s..1800s) and mapped internal preservation timeouts to `TransientDeferred`.
- **P2-03 (Per-Attempt Live Epoch Propagation)**: Added `onActiveAttemptEpochChanged` to `ExecuteWithRetryDetailedAsync()` so retries/reconnects propagate the active attempt lease's live Epoch to pre-recovery and failure callbacks.
- **P2-04 (Explicit Approval, One-Time Batch Confirmation & Strict Mode Wiring)**: Removed `overwritePolicy == null` implicit approval and wired `AllowFullCandidatePreservationReupload`, `ConfirmBatchPreservationReuploadAsync`, and `ConfirmStrictServerMutationAsync` across `UploadOverwritePolicy`, `ExecuteJobsAsync`, `TryRecoverBlockingEntryForReuploadAsync`, `MainForm.cs`, and `MainWindow.cs`.
- **P2-05 (Expanded Fault-Injection Test Suite, 53 tests in `AutoRecovery2Tests.cs`)**: Upgraded the 534-file hashless test to verify `MAIN`, `OLD`, and `TEMP` SHA-256 and strict manifest recomputation, and added 7 fault-injection/integration tests covering P1-01 through P2-04 and Schema 9 → 10 WAL migration.

## [2.3.8] - 2026-12-19

### Auto-Recovery 2.1 Final Stabilization & Full-Candidate Preservation Re-Upload (All 7 Review Findings Resolved)
- **BUILD-01 (Fix New-Connect Gate Parameter Placement)**: Removed erroneously placed `acquireCircuitBreakerLeaseAsync` and `onConnectCommunicationError` from `CreateClient()` and added them to `ConnectWorkerWithRetryAsync()` forwarding to `ConnectWorkerWithRetryStructuredCoreAsync()`.
- **BUILD-02 (Fix `remainingJobs` Declaration Order)**: Moved `int remainingJobs = totalJobCount;` before `TryScheduleDeferredReverify()` in `TransferPerformanceEngine.RunManagedWorkerPoolWithSlotAsync()`.
- **P1-01 (Enforce SHA-256 Content Proof Across All Past `ManualReviewRequired` Branches)**: Applied `VerifyLegacyMainContentStrictAsync()` uniformly across `Swapped`, `OldCleanupPending`, `OldStagedConfirmed`, and `RollbackPending` past-`ManualReviewRequired` re-evaluation paths (both MAIN+OLD and MAIN-only), preventing size-match-only deletion of `OLD` or unlock without content verification (zero overhead on normal transfers).
- **P2-01 (Stage-2 Full-Candidate Preservation Re-Upload)**: Added `TryExecuteFullCandidatePreservationReuploadCoreAsync()` for explicit user-approved overwrite re-uploads when legacy entries lack comparable original SHA-256 hashes. Downloads all live server candidates (`MAIN`/`OLD`/`TEMP`) into `%APPDATA%/FTPDX/recovery_preserved/<site>/<timestamp>_<id>/`, verifies sizes and SHA-256, atomically writes and re-verifies `preservation_manifest.json`, and only then cleans owned auxiliary files and transitions into standard safe two-stage upload. Strictly protects missing-original, third-party-modified, mismatched, directory-conflict, `.ftpdxcur`, unapproved Strict, disk-full, I/O-error, disconnect, and canceled cases.
- **P2-02 (Per-Job First-Deferred Deadline Management)**: Switched delayed re-verification expiration in `RunManagedWorkerPoolWithSlotAsync()` from worker-pool start time to each job's `FirstDeferredUtc`, enforced uniformly on schedule, promotion, and drain with exact `remainingJobs` accounting.
- **P2-03 (Strict Stale-Epoch No-Op & Atomic Snapshot in Auto-Turbo)**: Added `CircuitBreakerSnapshot` / `RecoveryCircuitBreaker.CaptureSnapshot()` and unified `_lastAppliedCircuitBreakerEpoch` across all states in `AutoTurboConcurrencyController.ApplyCircuitBreakerState()` / `ApplyCircuitBreakerSnapshot()`, so stale `Open` notifications arriving after `Closed` recovery are complete no-ops.
- **P2-04 (End-to-End Communication-Start Epoch Propagation)**: Eliminated all current-Epoch fallbacks (`?? cb.Epoch`, `siteCircuitBreaker?.Epoch`) in failure/throttle paths; all failure notifications use strictly captured start-of-operation Epochs.
- **Regression Suite Expansion & Alignment (`AutoRecovery2Tests.cs`, 46 tests total)**: Added targeted tests for P1-01 (all 4 `PriorStateBeforeManualReview` states), P2-01 (534-file upload with 32 hashless legacy Schema 6 entries + disk-full/I/O/disconnect/cancel preservation abort tests), P2-02 (120s transfer with first defer at 90s), P2-03 (stale `Open` after `Closed`), P2-04 (real `ExecuteWithRetryDetailedAsync` stale-epoch isolation), and aligned WAN latency (30ms & 100ms) + 5/16/18/32 concurrency cap tests with their names and docs.

## [2.3.7] - 2026-12-19

### Auto-Recovery 2.1 Full Stabilization (All 10 Review Findings Resolved)
- **BUILD-01 (Compile Error Fix & V1 Independent Protection)**: Removed out-of-scope V2 variables from `RecoverSinglePendingUploadCoreAsync()` while preserving independent missing-original protection in both V1 and V2.
- **P1-01 (Forbid Auto-Unlock When Original File Is Missing)**: Strictly prevented auto-resolution and journal deletion in both V1 and V2 whenever `OriginalSize >= 0` and `MAIN`/`OLD`/`TEMP` are all `NotFound` (distinguished cleanly from new uploads where `OriginalSize < 0`).
- **P1-02 (Strict SHA-256 Content Proof for Legacy Rescue)**: Replaced size-only rescue with `VerifyLegacyMainContentStrictAsync()` and `ResolveRemoteFileSha256StrictAsync()` (supporting targeted download-and-hash fallback on non-HASH servers without impacting normal transfers). Same-size different-content files and entries lacking any comparable trusted SHA-256 remain strictly protected.
- **P2-01 (Unified Circuit Breaker Gate Across New Worker Connects)**: Applied `acquireCircuitBreakerLeaseAsync` to `ConnectWorkerWithRetryStructuredCoreAsync`, `ConnectWorkerWithRetryAsync`, and `ExecuteJobsAsync.connectWorkerAsync`, suppressing new connects while `Open` and removing priority-wait timeout bypasses.
- **P2-02 (Epoch-Scoped Failure Reporting Everywhere)**: Ensured every `RecordFailure()` call passes captured `expectedEpoch` and kept failure reporting active during re-upload pre-recovery without double-acquiring Half-Open leases.
- **P2-03 (Unique Trip-Epoch Idempotency in Auto-Turbo)**: Added `circuitBreakerEpoch` and `_lastAppliedCircuitBreakerTripEpoch` to `AutoTurboConcurrencyController.ApplyCircuitBreakerState()` so 16/32 concurrent workers decelerate strictly once per trip.
- **P2-04 (Auto-Recovery From Transient `-2` Size Probe When Regular File Exists)**: Classified `-2` with confirmed regular file existence as `TransientError` with `NextReverifyAfterUtc` instead of permanent `AmbiguousServerState`.
- **P2-05 (5-State `LocalBackupRecoveryStatus`)**: Added `TransientNetworkError` and `TransientIoError` so transient backup re-acquisition errors keep `Swapped`/`OldCleanupPending`/`OldStagedConfirmed` pending for automatic recovery while `PreservedDifferentVersion`/`Failed` keep `OLD` protected.
- **P2-06 (Unified `TransitionToManualReview` Across All 46 Sites)**: Audited and replaced every raw `.State = UploadJournalState.ManualReviewRequired` assignment across V1, V2, manual recovery, and normal upload paths, plus added `ClearManualReviewMetadata()`.
- **P2-07 (Real Delayed Re-Verification Queue)**: Implemented a deduplicated, bounded delayed re-verification queue in `RunManagedWorkerPoolWithSlotAsync()` using `WorkerJobResult.DeferForReverify` / `DeferReverifyUntilUtc`, releasing workers immediately for normal files and reporting communication failures, deferred re-verifications, and permanent ManualReview blocks separately.
- **8 Additional Regression Tests (`AutoRecovery2Tests.cs`, 40 total)**: Added targeted tests for P1-01, P1-02, P2-01, P2-03 (32 concurrent workers), P2-04, P2-05, P2-07, and 100ms WAN + 421 + disconnect real loopback FTP.

## [2.3.6] - 2026-12-19

### Auto-Recovery 2.1 (Live-State Safe Rescue of Legacy Pending Entries & Simplified Recovery Dialog)
- **Live-State Safe Rescue of Legacy `ManualReviewRequired` Entries (`FtpTransferEngine.cs`)**: Separated read-only re-verification permission from mutation/unlock permission. Entries marked `UnspecifiedLegacy`, `None`, `AmbiguousServerState`, or `LocalBackupVerificationFailed` are now live-verified against current server state (MAIN/OLD/TEMP/CUR, sizes, ownership, SHA-256, and backup integrity) and automatically rescued when proven safe, while genuinely hazardous states (third-party modifications, directory conflicts, `.ftpdxcur`, unconfirmed MAIN+OLD coexistence) remain strictly protected.
- **Preserved Prior Recovery State & Schema 8 → 9 Lossless WAL Migration (`UploadRecoveryJournal.cs`)**: Added `PriorStateBeforeManualReview`, `LastVerifiedServerSummary`, and `ManualReviewBlockingReason`, and unified all 12 `ManualReviewRequired` transitions in `ExecuteSafeUploadCoreAsync` via `TransitionToManualReview()`. Preserved full hash-chained WAL verification and replay compatibility for Schema 6, 7, and 8.
- **Transient Deferral on Re-Upload Pre-Recovery (`FtpTransferEngine.cs`)**: Upgraded `TryRecoverBlockingEntryForReuploadAsync()` to 3-state `ReuploadPreRecoveryOutcome` (`Cleared` / `TransientDeferred` / `StillBlocked`) so transient network errors retry cleanly instead of failing permanently.
- **Simplified Pending Recovery Dialog (`MainForm.cs` & `DesktopDialogs.cs`)**: Replaced 8 flat buttons with a clear 5-button workflow (`1. Safe Batch Auto-Recover`, `2. Re-verify All Live States`, `Individual Actions ▾` dropdown menu for the 7 per-item operations, `Copy AI Diagnostic Log`, `Close`) with plain-language stop reason descriptions, prior states, and blocking reasons.
- **Structured Diagnostic Reporting & Real 534-File Legacy-32 Regression Suite (`AutoRecovery2Tests.cs`, 32 tests total)**: Added real loopback FTP test starting from 32 legacy Schema 6 `ManualReviewRequired` entries + 534-file upload (zero manual intervention, 534/534 success, v1 backup & v2 server SHA-256 verification, restart re-upload, backup/Auto-Turbo ON/OFF, 5/16/18/32 concurrency), hazardous-case protection tests, and Schema 8 → 9 WAL migration tests.

## [2.3.5] - 2026-12-19

### Auto-Recovery 2.0 Deep Audit & Final Hardening (6 Subtle Concurrency & Edge-Case Fixes)
- **Eliminated Half-Open Probe Self-Deadlock (`FtpTransferEngine.cs`)**: Transferred ownership of the initial worker lease into `ExecuteWithRetryDetailedAsync()` via `initialCircuitBreakerLease` and explicitly disposed it prior to post-exception reconnects, preventing a worker holding a Half-Open probe from deadlocking on itself on non-CB retryable errors. Added `callerHoldsCircuitBreakerLease` to `TryRecoverBlockingEntryForReuploadAsync()` to prevent re-entrant Half-Open slot contention.
- **Blocked Stale-Epoch Failures & Reset Cooldown Backoff on Recovery (`AutoRecovery2Engine.cs`)**: Ignored any `RecordFailure` whose `expectedEpoch != _epoch` across all states (preventing stale failures from re-opening `HalfOpen` or polluting recovered `Closed` state). Separated `_consecutiveTrips` backoff exponent (reset on `Closed` recovery) from cumulative `TripCount`, eliminated 421/429/503 double-counting, and prevented skipped jobs from closing `HalfOpen`.
- **Idempotent Auto-Turbo `ApplyCircuitBreakerState` (`TransferPerformanceEngine.cs`)**: Fixed repeated `Open` dispatch-gate polls (`isFreshTrip: false`) from halving `_currentLimit` (`8 -> 4 -> 2 -> 1`) on every poll iteration.
- **Schema 8 WAL Enum Validation & Normalization (`UploadRecoveryJournal.cs`)**: Enforced full 5-enum `Enum.IsDefined` checks and string/list normalization during current Schema 8 WAL replay (`ApplyWalIfPresentStrictUnlocked`), matching Schema 6/7 migration and `TryParseJournalFile`.
- **Unified `PendingStrictApproval` Risky-Entry Accounting (`UploadRecoveryJournal.cs`)**: Added `IsRiskyJournalEntry()` so `PendingStrictApproval` entries are consistently treated as risky across cache counts, WAL bypass, and immediate durable `SaveDocumentStrictUnlocked` flushes.
- **Auth/Security Exception Filter in Recovery Loop (`FtpTransferEngine.cs`)**: Used `IsCommunicationCircuitBreakerError()` in `RecoverPendingJournalEntriesAsync` catch blocks so auth/certificate/host-key rejections never trip the Circuit Breaker.
- **5 Additional Regression Tests (`AutoRecovery2Tests.cs`, 29 total)**: Added targeted tests for Half-Open non-CB retry non-deadlock, stale-epoch failure isolation & cooldown reset, `ApplyCircuitBreakerState` idempotency, Schema 8 invalid-enum WAL fail-closed handling, and skipped-job Half-Open probe release.

## [2.3.4] - 2026-12-19

### Auto-Recovery 2.0 Final Stabilization (All 3 Remaining P2 Findings Resolved)
- **P2-01 (Unified Circuit Breaker & Reconnect Permission Control)**: Enforced `acquireCircuitBreakerLeaseForRetryAsync` before post-exception normal reconnects inside `ExecuteWithRetryDetailedAsync()`, eliminating any path where normal reconnect runs while the Circuit Breaker is `Open`. Carried acquired reconnect leases safely into the next attempt with `finally` cleanup, and classified/reported reconnect communication failures to the Circuit Breaker while keeping safety restore/commit paths prioritized.
- **P2-02 (Structured SHA-256 Probe Integration in Auto-Recovery)**: Added `ProbeRemoteFileSha256WithStatusAsync` to `AutoRecoveryRemoteOps` and integrated `ProbeRemoteSha256WithBoundedReverifyAsync()` into `TrySafeRestoreOldToMainAsync()`. Explicitly distinguishes `Succeeded` (match vs mismatch), `Unsupported` (safe size/ownership/backup fallback), and `TransientError`/`Unknown` (bounded timed re-verify and pending retention without ever assuming content match).
- **P2-03 (Unified Size-Unavailable vs. Actual Size-Mismatch Separation)**: Consolidated all 8 remote size checks in `RecoverSinglePendingUploadCoreV2Async()` onto `ProbeVerifiedSizeWithBoundedReverifyAsync()` and `HandleUnverifiedRemoteSizeAsync()`. Transient size unavailability (`-1` or network errors) during post-swap cleanup (`Swapped`/`OldCleanupPending`) or post-restore verification (`OldStagedConfirmed`/`RollbackPending`) now preserves the original journal state for automatic recovery instead of permanently escalating to `SizeOrContentMismatch`.
- **Expanded Regression Suite**: Added tests for Open-CB zero-reconnect suppression, reconnect-failure CB tripping, structured SHA-256 `Unsupported`/`TransientError`/mismatch handling, and post-swap/post-restore temporary size unavailability recovery while preserving the 528-file real FTP test and Schema 6/7/8 WAL compatibility tests.

## [2.3.3] - 2026-12-19

### Auto-Recovery 2.0 Final Stabilization (All 1 P1 & 4 P2 Review Findings Resolved)
- **P1-01 (Forbid Auto-Restore on Old File Content/SHA-256 Mismatch)**: Inspected `LocalBackupRecoveryResult` (`PreservedDifferentVersion` / `Failed` / `MatchedOriginal`) and optional server-side `TryGetRemoteFileSha256Async` inside `TrySafeRestoreOldToMainAsync()`. Confirmed content mismatches abort restore immediately (`ManualReviewRequired` + `SizeOrContentMismatch`), while transient verification errors remain safely pending.
- **P2-01 (Circuit Breaker Epoch Tracking & Retry/Reconnect Permission Control)**: Added monotonic `Epoch` / `AcquiredEpoch` to `RecoveryCircuitBreaker` and `CircuitBreakerRequestLease` so stale in-flight successes from before a fault cannot prematurely close a newer `Open` or `Half-Open` state. Wired `acquireCircuitBreakerLeaseForRetryAsync` into `ExecuteWithRetryDetailedAsync` while keeping safety rollback/commit ops unblocked.
- **P2-02 (Healthy Fresh Connection Handoff on Final-Swap Unknown)**: `UploadFileAtomicSafeAsync()` now adopts the healthy fresh connection established by `CheckMainExistsWithFreshConnectionAsync` into `WorkerClientSlot` via `replaceActiveClientAsync`, disposing the broken connection while preserving total connection count and executing final `RenameAsync` / `PostPublishVerify` / `DeleteOld` on the verified healthy socket.
- **P2-03 (Independent Strict Approval State & Lossless Schema 7 → 8 WAL Migration)**: Added `PendingStrictApproval` and `PendingStrictApprovalOperation` (`SchemaVersion = 8`) so Strict approval waits never overwrite original journal states (`Swapped`, `OldCleanupPending`, `OldStagedConfirmed`, `TempPendingCleanup`). Preserved full hash-chained WAL verification and replay migration for both Schema 6 and Schema 7.
- **P2-04 (Shared Unknown Classification & Bounded Re-Verification Inside Recovery)**: Added `ProbeSinglePathWithBoundedReverifyAsync` and `RecordTransientUnknownPending` so transient `Unknown` during pre/post-restore checks is never misclassified as `ThirdPartyConcurrentModification` and stays eligible for automatic recovery.
- **Additional Regression Tests**: Added targeted unit and real loopback FTP integration tests for P1-01, P2-01, P2-02, P2-03 (including Schema 7 WAL -> Schema 8 migration), and P2-04 while preserving all 786 existing Core tests.

## [2.3.2] - 2026-12-18

### Auto-Recovery 2.0 Hardening (All 1 P1 & 7 P2 Review Findings Resolved)
- **P1-01 (Pre-Rename OLD Integrity Verification & Strict Ordering)**: Reordered `TrySafeRestoreOldToMainAsync()` to validate OLD ownership, regular-file kind, and `OriginalSize` BEFORE checking `MAIN == NotFound` immediately prior to rename, followed by post-rename verification.
- **P2-01 (Enforced Circuit Breaker & Priority Gate Suppression)**: Added `TryAcquireTransferDispatchGateAsync()` so normal transfer workers never bypass an active recovery priority gate or an Open/Half-Open-busy Circuit Breaker.
- **P2-02 (Accurate Failure Classification, Recovery Reset & Half-Open Lease Cleanup)**: Added `CircuitBreakerRequestLease` to guarantee Half-Open probe slot release on success, failure, cancellation, or exception; excluded auth/security/local/skip errors from failure accounting; reset `ConsecutiveFailures` on real transfer success even when `Closed`.
- **P2-03 (Fresh Independent Reconnect on Final-Swap Unknown)**: `EnsureMainStillAbsentBeforeFinalSwapAsync()` now verifies via `CheckMainExistsWithFreshConnectionAsync` on retry attempts, notifies Auto-Turbo via `OnUnknownCommunicationFailure`, and propagates auth/security errors immediately.
- **P2-04 (Durable Persistence of Restored State Before TEMP Cleanup)**: Persists `OldRemotePath = ""` and `State = TempPendingCleanup`/`Completed` immediately after `OLD -> MAIN` restore so subsequent TEMP cleanup failures never re-escalate restored files to `ManualReviewRequired`.
- **P2-05 (Durable `UserCanceled` Persistence & Seamless Re-Upload)**: Guarantees `UserCanceled` durability on cancellation and allows `UserCanceledIncomplete` safe cleanup/restore during re-upload without ever auto-publishing canceled new files.
- **P2-06 (End-to-End Total Recovery Budget Enforcement)**: Linked `totalBudgetToken` into `TransferCancellationContext` and capped all per-operation timeouts to remaining budget across recovery, re-upload pre-recovery, and final-swap re-verification.
- **P2-07 (Strict Mode Re-Approval Workflow)**: Separated `StrictModeApprovalRequired` from hazardous `ManualReviewRequired` entries so GUI on-demand recovery with approval callback can safely re-approve, re-verify ownership/path, and resolve them.
- **Production-Grade Regression Suite**: Added 528-file real loopback FTP test with non-overwrite RNTO rejection (forcing two-stage swap), 30ms WAN delay, local backup v1 SHA-256 verification, mid-transfer cancel, zero-manual-recovery same-process re-upload, and full v2 SHA-256 verification, plus targeted tests for P1-01, P2-01..P2-07, and corrupt Schema v6 WAL protection.

## [2.3.1] - 2026-12-18

### Critical & Important Fixes (All 4 P1 & 8 P2 Review Items Resolved)
- **P1-01 (Forbid Size-Match-Only TEMP Promotion)**: Removed unverified TEMP-to-MAIN auto-promotion and persisted `UploadJournalEntry.UserCanceled` so user-canceled new uploads are never published automatically.
- **P1-02 (Forbid Deleting OLD on Unspecified Prior `ManualReviewRequired`)**: Added `ManualReviewReasonCode`; legacy/unverified `ManualReviewRequired` entries never delete `.ftpdxold` by size match alone.
- **P1-03 (Verify & Replay Pending Schema v6 WAL Before v7 Migration)**: Added `UploadJournalWalRecordV6` and `ApplyLegacyV6WalBeforeMigrationStrictUnlocked` to validate SHA-256 hash chains and replay uncompacted v6 WAL records prior to Schema v7 conversion and save.
- **P1-04 (Pre-Restore Live Absence Recheck & Size Verification)**: Rechecks `MAIN == NotFound` and `OLD == Exists` immediately before `OLD -> MAIN` rename and verifies restored size against `OriginalSize`.
- **P2-01 (Integrate Timed Unknown Re-Verification into Final Swap)**: `EnsureMainStillAbsentBeforeFinalSwapAsync` now classifies `Unknown` causes and runs bounded exponential backoff re-verification before escalating.
- **P2-02 (On-Demand Recovery Before Re-Upload)**: Automatically runs `TryRecoverBlockingEntryForReuploadAsync` when re-uploading a path with a dead pending journal entry.
- **P2-03 / P2-05 (Live Auto-Turbo Throttling, Circuit Breaker Suppression & Priority Gate)**: Wired `RecoveryCircuitBreaker`, `ApplyCircuitBreakerState`, `SetRecoveryPriorityPaused`, and `RecoveryConnectionPriorityGate` directly into `ExecuteJobsAsync` and recovery probes.
- **P2-04 (Separated Safe Recovery CancellationToken)**: Added bounded `SafeRecoveryToken` to `TransferCancellationContext` to protect critical restore/cleanup operations from mid-operation user cancellation.
- **P2-06 (Total Timeout, Schedule & Reconnect Budgets)**: Enforced `TotalRecoveryTimeoutMs`, `PerOperationTimeoutMs`, `MaxReconnectAttempts`, and `NextReverifyAfterUtc` scheduling.
- **P2-07 (Strict Mode Mutation Approval Gate)**: Required explicit approval before any server-mutating recovery operation in `Strict` mode, wired to WinForms and Avalonia confirmation dialogs.
- **P2-08 (UI On-Demand Recovery Lifecycle Management)**: Added single-flight busy guard, session-ID check, dedicated `CancellationTokenSource`, and app-closing cancellation in `MainForm.cs` and `MainWindow.cs`.
- **Real Loopback FTP 528-File E2E Test & Schema v6 WAL Migration Test**: Added real TCP FTP 528-file overwrite + cancel + same-process re-upload + SHA-256 verification and Schema v6 pending WAL replay tests in `AutoRecovery2Tests.cs`.

## [2.3.0] - 2026-12-18

### Added & Improved (Auto-Recovery 2.0: Interruption & Re-Upload Stability)
- **16-Cause Unknown Classification & Timed Re-Verification (`AutoRecovery2Engine`)**: Classifies transient `Unknown` states (TCP reset, timeout, 421/429 throttling, control desync, TLS/SSH drops, inconclusive EXIST/SIZE probes, internal switch cancellations, etc.) into 16 structured causes and runs backoff re-verification before escalating, preventing premature `ManualReviewRequired`.
- **Refined MAIN / OLD / TEMP Recovery Rules & Minimal Main Absence**: Introduces `Standard` (default) and `Strict` modes. `Standard` safely promotes verified complete new-file temp files, cleans size-verified leftover `.ftpdxtmp`/`.ftpdxold`, and minimizes main-file absence on `OLD -> MAIN` restore while strictly preserving safety invariants (`DirectoryConflict`, `.ftpdxcur`, `LocalBackupRequirement`, S3 `DirectSwapPending`).
- **Strict CancellationToken Separation (`TransferCancellationContext`)**: Separates user cancellation from internal timeouts/connection switches.
- **Same-Process, On-Demand, and Prior `ManualReviewRequired` Re-Evaluation**: Supports immediate recovery within the same process without restarting FTPDX, plus GUI controls (Windows WinForms & cross-platform Avalonia Desktop) for `Auto-Recovery Strict` mode and on-demand recovery execution.
- **Circuit Breaker + Auto-Turbo Throttling + Connection-Priority Recovery**: Prevents failure cascades during 421/Unknown bursts and prioritizes recovery connections over normal worker spawns.
- **Lossless Schema v6 -> v7 & Settings v7 -> v8 Migration**: Preserves SHA-256 verification via fixed `UploadJournalEntryV6` DTO and full WAL 3.0 compatibility.
- **Diagnostics & 528-File Reproduction Tests**: Integrates `AutoRecovery2Diagnostics` into text/JSON transfer reports and adds `AutoRecovery2Tests.cs` including a full 528-file interruption and same-process recovery reproduction test.

## [v2.2.0] - 2026-12-17 (Auto-Pipeline Next-Generation Parallel Transfer Engine + v2.1.0 Review Fixes for P2-01, P2-02 & P3-01)

### Fixed (All v2.1.0 Review Findings Resolved First)
- **[P2-01] Exact cumulative wire FTP command/reply telemetry (`RemoteStorageClients.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Replaced FluentFTP's 5-item `LastReplies` ring buffer sampling with an `IFtpLogger` implementation (`FtpWireTelemetryLogger`) attached to `InnerClient.Logger`, accurately counting all sent commands (`WireFtpCommandCount`) and received replies (`WireFtpReplyCount`, split into success / 4xx transient / 5xx permanent) without truncation.
- **[P2-02] Granular Auto-Command outcome breakdown (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`, `TransferPerformanceMonitor.cs`)**: Added `AutoCommandEventKind` tracking `NoCheckAttempts`, `NoCheckSucceeded`, `NoCheckFallbacks`, `RawMlstAttempts`, `RawMlstSucceeded`, `RawMlstNotFound`, `RawMlstFallbacks`, and `RawMlstFailed` (JSON: `autoCommandBreakdown`).
- **[P3-01] Immediate WAL 3.0 scratch buffer trimming (`UploadRecoveryJournal.cs`)**: Added `TrimOversizedWalScratchBuffersUnlocked()` inside `finally` of `TryAppendWalMutationUnlocked()` to immediately release buffers exceeding 64 KB after large record writes.

### Added (Auto-Pipeline — 100% Preservation of Atomic Swap, Backups & Crash Recovery)
- **[Auto-Pipeline Core Engine] (`src/FTPDX.Core/AutoPipelineEngine.cs`, `FtpTransferEngine.cs`)**: Implemented 6-stage `AutoPipelineCoordinator`, `AutoPipelineSafetyBarrier`, `BoundedPipelineJobQueue<TJob>` (Bounded Channel + Backpressure + session isolation + key deduplication + safe fallback drain), `SingleFlightDirectoryPreparer` (deduplicated parent-before-child MKD with failed-subtree isolation and S3 skip), and deterministic `AutoPipelinePolicy` (default ON with safe fallback).
- **[20 Auto-Pipeline Diagnostics] (`TransferPerformanceMonitor.cs`, `AutoPipelineEngine.cs`)**: Added `AutoPipelineDiagnostics` separating wall-clock vs accumulated durations and emitting `null` / `未計測` for unmeasured metrics in text and JSON (`autoPipeline`).
- **[GUI, Settings v7, Localization & Design Docs]**: Added `EnableAutoPipeline` (default ON) to `AppSettings` v7, WinForms (`MainForm.cs`), Avalonia (`MainWindow.cs`), JA/EN dictionaries, indeterminate discovering-and-transferring progress state, and `docs/05_AUTO_PIPELINE_DESIGN.md` + `docs/en/05_AUTO_PIPELINE_DESIGN.md`.
- **[Tests]** Added 14 deterministic `[Fact]` tests including real loopback TCP FTP server tests for >5 wire command/reply counting and Auto-Pipeline ON vs OFF identical SHA-256 E2E parity (809 total cases: 772 Core on 3 OSes + 37 Windows).

## [v2.1.0] - 2026-12-17 (Auto-Command & Auto-Journal WAL 3.0 Major Release: Safe Pre-STOR Redundant FileExists Elimination via FtpRemoteExists.NoCheck for Fresh Temp Files, Lightweight Direct Raw MLST with size= Parsing, Wire FTP Reply Telemetry, and Zero-Allocation Reusable-Buffer WAL 3.0 with Adaptive Compaction)

### Auto-Command & Auto-Journal (WAL 3.0) — Per-File Overhead Reduction (100% Preservation of Atomic Swap, Existing-File Protection & Crash Recovery)
- **[Auto-Command: Pre-STOR Redundant Command Elimination] (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**: Added `IRemoteStorageClient.UploadTempFileFastAsync()` guarded strictly by `FtpTransferEngine.IsFreshManagedInternalTempUploadPath()` (`._ftpdx_<32 lowercase hex>.ftpdxtmp`). Uses FluentFTP 52.1.0 `FtpRemoteExists.NoCheck` ONLY for freshly generated internal temp uploads to eliminate FluentFTP's redundant internal `FileExists` round-trip before `STOR` (user files, `.ftpdxold`, and fallback paths always retain `FtpRemoteExists.Overwrite`).
- **[Auto-Command: Direct Raw `MLST` + `size=` Fact Parsing] (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**: Extended `ParseRawMlstReply()` to parse RFC 3659 `size=` facts (defaulting to `-1` when omitted) and added `TryExecuteRawMlstObjectInfoAsync()` to bypass FluentFTP's heavyweight `GetObjectInfo()` parser for both `CheckRemoteFileExistsThreeStateFtpAsync()` and `VerifyRemoteFileKindAndSizeFtpAsync()`, falling back cleanly only on non-standard 2xx replies.
- **[Auto-Command: Wire FTP Reply Telemetry] (`RemoteStorageClients.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Added `WireFtpReplyCount`, `AutoCommandNoCheckUploads`, and `AutoCommandRawMlstHits` captured from `InnerClient.LastReplies` and exported in text reports and JSON (`wireFtpReplyCount`, `autoCommandNoCheckUploads`, `autoCommandRawMlstHits`).
- **[Auto-Journal (WAL 3.0)] (`UploadRecoveryJournal.cs`)**: Reused 3 lock-guarded `ArrayBufferWriter<byte>` buffers + `Utf8JsonWriter.Reset()` (64 KB cap) with direct UTF-8 `Utf8Formatter` + `SHA256.HashData(..., stackalloc byte[32])` hashing (zero intermediate string/byte[] allocations, 100% hash-chain compatible, zero open handles retained across calls) and added adaptive compaction threshold (`1024` records when active entries <= 32, `256` when > 32; risky states and scope exit still compact immediately).
- **[Tests]** Added 7 deterministic `[Fact]` tests including real loopback TCP FTP server wire-command verification of `NoCheck` (zero pre-STOR `SIZE`/`MLST`/`NLST`) and single-command raw `MLST`, WAL 3.0 Unicode cold-replay & tamper detection, adaptive compaction threshold, Auto-Command telemetry export, and `ParseRawMlstReply` size parsing (795 total cases: 758 Core on 3 OSes + 37 Windows).

## [v2.0.3] - 2026-12-17 (v2.0.2 Re-Review P2 Fixes: Unified Pool-Owned Disposal Tracking & Session Validation Across All Pool Operations, and Identical Sub-Phase Measurement Criteria Across Direct & Two-Stage Commit Paths)

### Fixed & Hardened (2 Remaining P2 Findings — No Unrelated Features, v2.0.0 Speedups Preserved)
- **[P2-01] Unified disposal tracking & session-scoped guards in `IdleFtpConnectionPool` (`FtpTransferEngine.cs`)**: Tracked ALL pool-owned disposals (`EvictExpiredAsync`, `SuspendReturnsAndPurgeAsync`, `PurgeAllAsync`, `DrainMatchingIntoAsync` stale disposals, `CloseAndPurgeAsync`) via `_inFlightDisposals` + `AwaitAllInFlightDisposalsAsync()`, ensuring `CloseAndPurgeAsync()` and `DisposeAsync()` await even fire-and-forget Auto-Turbo throttle purges. Validated `(expectedSiteKey, expectedSessionId)` on `SuspendReturnsAndPurgeAsync`, `PurgeAllAsync`, and `DrainMatchingIntoAsync` so delayed notifications from old sessions never affect a newly connected session.
- **[P2-02] Unified measurement criteria across direct & two-stage commits (`FtpTransferEngine.cs`, `TransferPerformanceMonitor.cs`)**: Separated and aligned metrics identically across direct and two-stage paths into `RenameCommit` (rename call itself only), `CommitOutcomeVerification` (post-exception state verification), `TempCleanup` (`TryDeleteTempWithReconnectAsync`), and `RollbackAndRecovery`, exporting `commitOutcomeVerificationSeconds` and `tempCleanupSeconds` in text reports and JSON.
- **[Tests]** Added 5 deterministic `[Fact]` regression tests covering close/dispose awaiting fire-and-forget throttle purges, stale-session suspend/purge/drain isolation, direct vs two-stage parity on post-exception confirmed success, direct vs two-stage parity on copy-succeeded/delete-failed fallback, and new sub-phase report/JSON serialization (788 total cases: 751 Core on 3 OSes + 37 Windows).

## [v2.0.2] - 2026-12-17 (v2.0.1 Re-Review P2 Fixes: Non-Stalling Eviction Loop with In-Flight Shutdown Await, Atomic Pool-Owned Return Gate & Active Session Binding, Unified try/finally Sub-Phase Timing with Success/Failure/Canceled Breakdown, and 6 Regression Tests Including Real FTP Socket TTL Expiry)

### Fixed & Hardened (3 Remaining P2 Findings — No Unrelated Features, v2.0.0 Speedups Preserved)
- **[P2-01] Non-stalling proactive eviction loop & in-flight disposal await (`FtpTransferEngine.cs`)**: Rebuilt `IdleFtpConnectionPool.EvictExpiredAsync()` around `_activeEvictionTask` + `_evictionRescanRequested` + `RunEvictionLoopAsync()` so slow socket disposal never drops subsequent TTL evictions, and ensured `PurgeAllAsync()`, `SuspendReturnsAndPurgeAsync()`, `CloseAndPurgeAsync()`, and `DisposeAsync()` await any in-flight eviction task.
- **[P2-02] Atomic pool-owned return gate, return epoch, and active session binding (`FtpTransferEngine.cs`)**: Centralized `_activeSiteKey`, `_activeSessionId`, `_returnsAllowed`, and `_returnEpoch` under `_sync`; bound `ConnectAsync()` via `ReopenForSession(siteKey, sessionId)`; gated `ExecuteJobsAsync()` via `TryBeginReturnWindow(..., out epoch)` and `SuspendReturnsAndPurgeAsync()` on Auto-Turbo throttle/backoff so concurrent or stale-session returns are atomically rejected.
- **[P2-03] Unified try/finally upload sub-phase timing & outcome breakdown (`FtpTransferEngine.cs`, `TransferPerformanceMonitor.cs`)**: Wrapped all direct, two-stage, cleanup, and rollback sub-phases in unified `try/finally` helpers recording elapsed time and `UploadSubPhaseOutcome` (`Succeeded` / `Failed` / `Canceled`), exported via `UploadSubPhaseStats` (`uploadSubPhaseStats` in JSON).
- **[Tests]** Added all 6 recommended `[Fact]` regression tests covering staggered TTL + slow disposal, shutdown awaiting in-flight eviction, Auto-Turbo suspend vs concurrent return race, stale session rejection after reconnect, real loopback TCP FTP socket auto-disconnect on TTL expiry, and exception/cancellation sub-phase timing & outcome counts (783 total cases: 746 Core on 3 OSes + 37 Windows).

## [v2.0.1] - 2026-12-17 (v2.0.0 Review P2 Fixes: Strict Separation of Error/Reconnect Disposal vs Clean Idle Pool Return, Proactive 60s Idle Pool Eviction Timer & Lifecycle Closing Guard, Complete Two-Stage/Rollback Upload Sub-Phase Instrumentation with Null Unmeasured Reporting, and Reserved Production Mutex Cache Slots)

### Fixed & Hardened (3 P2 Review Findings + 1 Minor Hardening — v2.0.0 Speedups Preserved)
- **[P2-01] Separated hard error/reconnect/retirement disposal from clean-exit idle pool return (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: `WorkerClientSlot.DisposeCurrentAsync()` / `ReplaceAsync()` now ALWAYS hard-dispose sockets; only clean queue-drain exits invoke `TryReleaseForReuseOrDisposeAsync()`. Auto-Turbo server limit / congestion signals immediately purge `_idleFtpPool` and suppress pool returns to respect server connection caps.
- **[P2-02] Proactive 60s TTL eviction timer & disconnect lifecycle guard (`FtpTransferEngine.cs`)**: Added lazy `System.Threading.Timer` + `EvictExpiredAsync()` in `IdleFtpConnectionPool` so expired connections close automatically when TTL elapses (zero timer ticks when empty), and added `CloseAndPurgeAsync()` / `ReopenForSession()` / `IAsyncDisposable` so no concurrent `TryReturn` can slip in during disconnect or shutdown.
- **[P2-03] Complete two-stage & rollback upload sub-phase timings + unmeasured `null` reporting (`FtpTransferEngine.cs`, `TransferPerformanceMonitor.cs`)**: Instrumented `TwoStageStaging`, `RenameCommit`, `PostPublishVerify`, `TempVerify`, `PreSwapCheck`, and `RollbackAndRecovery` across both direct and two-stage overwrite/rollback paths, emitting `null` / `未計測` for unexecuted sub-phases instead of `0.000s`.
- **[Minor] Reserved production Mutex cache slots (`PlatformServices.cs`)**: Isolated the two default production cross-process Mutex names from custom/test lock names (capped at 16) so custom locks never evict or block production handle reuse.
- **[Tests]** Added 6 deterministic `[Fact]` tests covering slot disposal separation, pool reconnect vs clean return, real connected idle-pool timer eviction + cross-site/session rejection + close guard, two-stage overwrite sub-phase timings, rollback sub-phase timing, and unmeasured `null` vs measured `0` reporting (777 total cases: 740 Core on 3 OSes + 37 Windows).

## [v2.0.0] - 2026-12-17 (Next-Generation Low-Latency & WAN Transfer Engine: Single-Pass WAL + Bounded Named Mutex Handle Reuse, 60s Site-Scoped Idle FTP Connection Pool + Zero-Stagger Reused Workers, Depth-Level Parallel Upfront MKD, Low-Latency Initial Worker Tuning, Granular Upload Sub-Phase Diagnostics, and Non-Blocking Post-Transfer GUI Refresh)

### Low-Latency & WAN High-Speed Engine — v2.0.0 (100% Preservation of Atomic Swap, Existing-File Protection, Backup & Crash Recovery)
- **[Detailed Sub-Phase Diagnostics & Connection Reuse Rate] (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`, `UploadRecoveryJournal.cs`)**: Added cumulative upload sub-phase timings (`JournalOperationDuration`, `TempUploadIoDuration`, `TempVerifyDuration`, `PreSwapCheckDuration`, `RenameCommitDuration`, `PostPublishVerifyDuration`) and `ConnectionReuseRatePercent` to text reports and JSON (`uploadSubPhaseSeconds`, `connectionReuseRatePercent`).
- **[WAL Lock, Serialization & I/O Optimization] (`UploadRecoveryJournal.cs`, `PlatformServices.cs`)**:
  - Added a bounded (max 32) named-Mutex handle reuse cache in `WindowsNamedMutexCrossProcessLock` to eliminate thousands of kernel handle create/close syscalls during large batches.
  - Eliminated double JSON serialization in `UploadRecoveryJournal.TryAppendWalMutationUnlocked()` via single-pass `Utf8JsonWriter.WriteRawValue()` + `ArrayBufferWriter<byte>`.
  - Added O(1) entry index, O(1) risky-state counter, and single-`FileInfo.Exists` / `walOnlyUpdate` stat checks (~60% fewer stat syscalls with full cross-process visibility preserved).
- **[60s Idle FTP Connection Pool & Zero-Stagger Reused Workers] (`FtpTransferEngine.cs`, `TransferPerformanceEngine.cs`)**: Added `IdleFtpConnectionPool` (max 4 healthy FTP/FTPS connections, 60s TTL, isolated by `(siteKey, sessionId)`, purged on disconnect/auth-error/dispose) and `shouldSkipInitialStaggerForWorker` so reused sockets start at 0 ms without artificial stagger delays.
- **[Depth-Level Parallel Upfront MKD] (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Added `PreCreateMissingDirectoriesParallelByDepthCoreAsync()` so `PreCreateMissingUploadDirectoriesAsync()` creates sibling directories across up to 4 reused PreScan connections per depth level (parents strictly before children).
- **[Low-Latency Initial Worker Selection] (`FtpTransferEngine.cs`)**: Added `SelectSmartAutoTurboInitialWorkers()` — starts at 3 workers for unlearned ultra-low-latency (`CmdRTT <= 5 ms`) small-file uploads, seeds learned optimal counts (2–8) directly on repeat transfers, and keeps 5 workers on WAN links.
- **[Non-Blocking GUI Finalization] (`MainForm.cs`)**: Switched post-listing `RefreshDiffComparisonAsync()` in `LoadRemoteDirectoryAsync()` to non-blocking fire-and-forget (matching `LoadLocalDirectory()`) and refreshed `_progressBar` immediately inside `FinishTransfer()`.
- **[Tests]** Added 8 deterministic `[Fact]` tests covering single-pass WAL + timing, parallel depth-level MKD ordering, smart initial worker selection, zero-stagger reused workers, upload sub-phase & reuse-rate diagnostics, `ExecuteSafeUploadCoreAsync` sub-phase hooks, high-frequency Mutex reuse, and idle pool isolation (771 total cases: 734 Core on 3 OSes + 37 Windows).

## [v1.9.0] - 2026-12-16 (Upload Engine Optimization / Auto-Turbo 3.0 Major Release: Full 3-Entry Upload Connection Reuse, Hash-Chained Append-Only Upload Recovery Journal WAL, Single-RTT Temp Kind+Size Verification & Duplicate Pre-Swap Elimination, Fast GUI Finalization, and Adaptive Upload Workers)

### Upload Engine Optimization — Auto-Turbo 3.0 (100% Preservation of Existing File Protection, Backup, Atomic Swap & Crash Recovery)
- **[Connection Reuse] (`FtpTransferEngine.cs`)**: Wired established PreScan FTP connections through all 3 upload entry points (`UploadPathsAsync`, `ExecutePreparedJobsAsync`, `RetryFailedAsync`), `BackupExistingRemoteFilesBeforeUploadAsync`, and `PreCreateMissingUploadDirectoriesAsync` straight into `ExecuteJobsAsync` with guaranteed `finally` disposal on cancellation/errors.
- **[Upload Journal WAL] (`UploadRecoveryJournal.cs`)**: Added SHA-256 hash-chained append-only WAL (`recovery_journal.wal`) for high-frequency normal upload state transitions inside `BeginBatchScope()`, compacting atomically into `recovery_journal.json` every 256 records, immediately on any risky/recovery state, and on scope exit, with strict crash replay and tamper detection in `LoadDocumentStrictUnlocked()`.
- **[Smart Metadata Verification] (`FtpTransferEngine.cs`)**: Added `SafeUploadRemoteOps.VerifyTempKindAndSizeAtomicAsync` to combine temp kind and size checks into 1 single `MLST` round-trip in `EnsureTempReadyBeforeSwapAsync`, and eliminated duplicate live `CheckMainExistsAsync` when `AlwaysOverwrite` + no backup are active (still always executing live pre-swap existence check).
- **[Fast Finalization] (`MainForm.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Flushed all pending logs and refreshed `_lblStatus` synchronously inside `FinishTransfer()` before remote/local directory refresh, increased timer drain from 60 to 500 lines/tick, and added `FinalizationDuration` (`finalizationMs`) telemetry.
- **[Adaptive Upload Workers] (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Added `isUploadWorkload` tuning to `ThroughputAutoTurboOptimizer` (soft cap 6 workers on ultra-low-latency small-file uploads to curb journal/disk lock contention, with `+1` re-evaluation on strong sustained gains; full WAN ramping preserved).
- **[Tests]** Added 7 deterministic `[Fact]` tests covering WAL append/compaction, crash replay & tamper detection, risky-state immediate compaction, single-RTT atomic temp verify (pass & block), upload-specific low-latency Auto-Turbo tuning, and finalization timing telemetry (763 total cases: 726 Core on 3 OSes + 37 Windows).

## [v1.8.2] - 2026-12-16 (v1.8.1 Review P1 + 3 P2 Fixes: Positive-Only MLST 550 NotFound Classification, Wired Production Diagnostics with Unmeasured vs Zero Distinction, Separated Connect Setup vs Protocol RTT with Reuse Handoff & Above-8 Re-Evaluation, and Atomic Pending-Flag Preservation on WAL Flush Failure)

### Fixed & Hardened (1 P1 + 3 P2 Items Resolved — Zero Unrelated UI/Feature Changes, Speedups Preserved)
- **[P1-01] Positive-only MLST 550 NotFound allowlist (`FtpTransferEngine.cs`)**: Added `IsExplicitPositiveFtpNotFoundMessage()` so ambiguous RFC 959 `550` replies (`Action not taken`, `File unavailable`, empty messages, etc.) always fall back to strict existence verification instead of assuming NotFound from the absence of English permission keywords.
- **[P2-01] Wired production lock-wait & wire-byte diagnostics with explicit unmeasured state (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`, `UploadRecoveryJournal.cs`, `RemoteStorageClients.cs`)**: Connected `RecordLockWaitDuration()` to ownership-map, recovery-journal, and overwrite-prompt locks; connected `RecordWireBytesTransferred()` to WebDAV compressed downloads and uncompressed transfers while reporting `null` / `WireTransferredBytesMeasured=false` when unavailable (e.g., SFTP compressed); labeled API operation counts (`LibraryApiOperations`) and scope explicitly.
- **[P2-02] Separated ConnectSetupMs vs ProtocolRoundTripMs + reuse handoff + above-8 re-evaluation (`TransferPerformanceMonitor.cs`, `RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**: Distinguished connection setup duration from lightweight command round-trip latency, handed off both metrics across reused pre-scan connections, and allowed gentle `+1` re-evaluation above 8 workers on low-latency small-file workloads when throughput continues improving strongly.
- **[P2-03] Preserved pending WAL state on flush/sidecar failure (`FtpTransferEngine.cs`)**: Cleared `_batchUnflushedWalRecords` and `_batchSidecarDirty` only AFTER both `fs.Flush(true)` and `WriteGenSidecarStrictUnlocked()` succeed, added `FlushPendingBatchCommitStrict()` for retry recovery, and documented OS page-cache vs disk-durability boundaries.
- **[Tests]** Added 6 deterministic unit & integration `[Fact]` tests covering ambiguous 550 fallback, unmeasured vs zero diagnostics, real batch-scope lock-wait wiring, separated ConnectSetup vs CmdRTT + above-8 re-evaluation, reuse metric handoff, and WAL/sidecar flush failure recovery (756 total cases: 719 Core on 3 OSes + 37 Windows).

## [v1.8.1] - 2026-12-16 (Pre-Release Deep Audit Hardening: Restored Unconditional Pre-Direct Temp Verification, Zero-Leak Short-Lived WAL Appends for Cross-Process Safety, Non-Regressing Journal Sidecar Sync, Early-Return Connection Cleanup & Learned-Cap Compliance, and Space-Path MLST Fallback)

### Fixed & Hardened (All 5 Issues Found in Deep Pre-Release Audit Resolved)
- **[P0 Safety Regression Fixed] Unconditional `EnsureTempReadyBeforeSwapAsync()` before direct swap (`FtpTransferEngine.cs`)**: Restored unconditional pre-direct temp kind/size re-verification so temp-tamper and concurrent-file-D guards remain 100% intact across all safety regression tests.
- **[P1 Cross-Process & Crash Safety Fixed] Short-lived WAL stream writes in `DownloadPathOwnershipMap` (`FtpTransferEngine.cs`)**: Eliminated persistent open WAL handles across Mutex boundaries so sibling FTPDX processes never hit sharing violations and WAL records reach the OS page cache immediately; preserved batch fsync deferral (every 64 records & scope exit), full `StatFileStrict` cross-process sync, and non-regressing `.gen` sidecar updates.
- **[P2 Journal Sidecar Hardening] (`UploadRecoveryJournal.cs`)**: Validated both `.json` and `.gen` stats before using batch cache, tracked `_batchHighestPersistedGen` independently of cache invalidation, and prevented `EndBatchScopeStrict()` from ever regressing a higher external `.gen` generation.
- **[P2 Connection Lifecycle & Learned-Cap Compliance] (`FtpTransferEngine.cs`)**: Disposed `preConnectedClients` on all early returns (`total == 0` / pre-transfer cancel), clamped `ScanDirectoryTreeParallelBfsAsync` by `_learnedConcurrencyCache`, reused queued scan connections across multi-target selections, and fell back gracefully to `primaryHolder` on extra-connect failures.
- **[P2 Protocol Compatibility & Diagnostics] (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**: Reset `_mlstConfirmedWorking` on client replacement, excluded space-containing paths from the `MLST 550` shortcut, and recorded `MKD` / `RNTO` diagnostics.
- **[Tests]** Added 3 deterministic `[Fact]` tests verifying exclusive WAL access mid-batch, recovery journal sidecar sync, and safe space-path `MLST` fallback (750 total cases: 713 Core on 3 OSes + 37 Windows).

## [v1.8.0] - 2026-12-16 (Transfer Engine Optimization Major Release: Batched Download Ownership Commit, Parallel Remote Scan & Connection Reuse, Proven-MLST Single-RTT Verification Eliminating Redundant CWD/MLSD, Batched Recovery Journal, 128 KB Buffers, Low-Latency Auto-Turbo Adaptation, and Detailed Diagnostics)

### Performance & Architecture Optimization (100% Safety, Integrity, Backup, and Auto-Compression Preservation)
- **[Download Commit I/O] `DownloadPathOwnershipMap.BeginBatchCommitScope()` (`FtpTransferEngine.cs`)**: Groups WAL flushes and `.gen` sidecar updates for brand-new, non-conflicting files inside active download batches while keeping immediate `WriteThrough` + `Flush(true)` on any conflict, overwrite, error, compaction, read sync, or scope exit.
- **[Parallel Download Scan & Connection Reuse] (`FtpTransferEngine.cs`)**: Added `ScanDirectoryTreeParallelBfsAsync()` (up to 4 concurrent directory scanners) and passed healthy scan / PreScan / UpfrontMkdir FTP connections directly into `ExecuteJobsAsync()` to minimize redundant FTP logins.
- **[Upload FTP Round-Trip Reduction] (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**:
  - `VerifyRemoteFileKindAndSizeFtpCoreAsync()` verifies both `type=file` and `Size >= 0` from a single `MLST` reply without an extra `SIZE` round-trip.
  - `CheckRemoteFileExistsThreeStateFtpCoreAsync()` fast-paths explicit `550` NotFound when `MLST` is confirmed working on the session and the parent directory is verified accessible, eliminating redundant `CWD`×2 / `FileExists` / `SIZE` / parent `MLSD` sequences.
  - Removed duplicate immediate temp-file re-verification right after `VerifyUploadedTempSizeAsync` in `ExecuteSafeUploadCoreAsync()`.
- **[Upload Recovery Journal Batching] `UploadRecoveryJournal.BeginBatchScope()` (`UploadRecoveryJournal.cs`)**: Caches validated in-memory journal documents inside active upload batches and defers intermediate `.bak` copies / `.gen` renames until risky states or scope completion while maintaining atomic per-transition JSON persistence.
- **[Buffers, Locality & Progress Throttling] (`FtpTransferEngine.cs`, `TransferPerformanceEngine.cs`)**: Tuned `TransferChunkSize` and `LocalFileBufferSize` to 128 KB, grouped jobs by parent directory (`OrderByDirectoryLocality`), and throttled chunk-level progress callbacks to 50 ms (immediate on completion/error/cancel).
- **[Low-Latency Auto-Turbo & Detailed Diagnostics] (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Added gentle small-file low-latency ramping (`ObserveConnectLatencyMs`) and lock-free `TransferDetailedDiagnostics` (per-command counts/wait times, connections established/reused, disk I/O, lock wait, connect RTT, logical vs wire bytes).
- **[Tests]** Added 7 deterministic `[Fact]` tests covering batched ownership commits + external-conflict protection, batched recovery journal sync, proven-MLST 550 zero-CWD/MLSD fast path, single-RTT MLST size verification, directory-locality job ordering, low-latency Auto-Turbo gentle step, and detailed diagnostics separation (747 total cases: 710 Core on 3 OSes + 37 Windows).

## [v1.7.11] - 2026-12-16 (Both v1.7.10 Review P2 Fixes: Zero-Gap Throughput Byte Handoff Across Window Rollovers & Restored Confirmed Sample Persistence on Approved Downward Probes)

### Fixed & Hardened (Both P2 Items Resolved — Zero New Features, Zero UI Changes, Zero Broad Refactoring)
- **[P2-01] Zero-gap measured-byte handoff and atomic retry-flag alignment across window boundaries (`TransferPerformanceMonitor.cs`)**:
  - Synchronized `RecordBytesProgress()` updates to `_transferredBytes`, `_measuredThroughputBytes`, and `_windowHadRetryOrRollback` inside `_sync` so retry/rollback flags and throughput bytes align atomically with window boundaries.
  - Passed `nowMeasuredBytes` directly into `ResetWindowStateUnlocked()` so the exact end value of window $N$ becomes the start value of window $N+1$ with zero dropped or double-counted bytes under high concurrency.
- **[P2-02] Restored confirmed performance sample attachment across all downward-probe branches (`TransferPerformanceMonitor.cs`)**:
  - Wrapped all 5 return paths inside `if (_isProbingDown)` (continued downward improvement, optimal lock, steady lock, rollback restore, and queue-tail convergence) with `AttachCandidateSample()`, preserving confirmed `_confirmedByWorkers` samples on approval while still leaving learning untouched on rejection.
- **[Tests]** Added 4 deterministic `[Fact]` tests covering concurrent 4-thread byte conservation across window rollovers, retry/rollback boundary alignment, confirmed sample persistence across all approved downward-probe branches, and zero sample mutation on rejected downward-probe proposals (740 total cases: 703 Core on 3 OSes + 37 Windows).

## [v1.7.10] - 2026-12-16 (Both v1.7.9 Review P2 Fixes: Side-Effect-Free Proposal Generation for Clean Rejection, and Separated Progress vs. Throughput Accounting with Retry/Rollback Window Exclusion)

### Fixed & Hardened (Both P2 Items Resolved — Zero New Features, Zero UI Changes, Zero Broad Refactoring)
- **[P2-01] Pure side-effect-free proposal generation (`TransferPerformanceMonitor.cs`)**:
  - Removed all direct mutations of `_confirmedByWorkers`, `_hasBaseline`, `_baseline*`, `_best*`, `_consecutiveDegradations`, and `_isProbingDown` from `EvaluateWindowBodyUnlocked()`, carrying them as candidate fields (`CandidateSample*`) on `ThroughputAdjustmentProposal` and applying them exclusively in `CommitProposalOutcome()` once approved with matching `CompressionEpoch` and `SafetyEpoch`.
  - Preserved normal learning updates for valid non-adjustment (`Action == None`) steady windows.
- **[P2-02] Separated progress rollback from throughput measurement & retry-window exclusion (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - Added monotonic `_measuredThroughputBytes` independent of display `_transferredBytes` and tracked `_windowHadRetryOrRollback` on `RecordBytesProgress(< 0)`, `RecordRetriedBytes`, `RecordDiscardedBytes`, `RecordRetry`, and `RecordReconnect`.
  - Excluded windows with `AtomicPerformanceWindowSnapshot.HasRetryOrRollbackInWindow == true` from both Auto-Turbo and Auto-Compression evaluation/learning across normal transfers and backups while preserving exact progress and final report totals.
- **[Tests]** Added 4 deterministic `[Fact]` tests covering zero learning mutation on safety/compression proposal rejection, valid non-adjustment steady learning, cross-window `-80 MB` retry rollback separation & exclusion + clean next-window recovery, and reconnect window contamination (736 total cases: 699 Core on 3 OSes + 37 Windows).

## [v1.7.9] - 2026-12-16 (Both v1.7.8 Review P2 Fixes: Indivisible Sequence/Worker Snapshot Pairs at Window Reset & Close, and End-to-End SafetyEpoch Validation in Final Proposal Commit)

### Fixed & Hardened (Both P2 Items Resolved — Zero New Features, Zero UI Changes, Zero Broad Refactoring)
- **[P2-01] Atomic `(Sequence, ElapsedSec, ProcessingWorkers)` consistency across window reset and close (`TransferPerformanceMonitor.cs`, `TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - Added `WorkerPoolRuntimeCounters.CaptureProcessingSnapshotWithTimestamp()` and `TransferPerformanceMonitor.ResetPerformanceWindowBaselineFromLiveSnapshot()`.
  - Hardened `ResetWindowStateUnlocked()` so a stale caller snapshot (`callerSeq < _latestProcessingSeq`) never pairs old worker counts with a newer sequence number.
  - Captured live processing snapshots inside monitor `_sync` during `TryConsumeAtomicPerformanceWindow()` across normal/backup and auto/manual paths, immediately detecting unarrived transitions (`HasConsistentWorkerHistory = false`) and rolling over cleanly to a consistent next-window start pair.
- **[P2-02] Consistent `SafetyEpoch` validation through final `CommitProposalOutcome()` (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - Added `SafetyEpochAtProposal` and `_lastAppliedSafetyEpoch` to `ThroughputAutoTurboOptimizer` and verified `SafetyEpoch == safetyEpochAtProposal` inside both `IsTxContextConsistent()` / `IsBkContextConsistent()` and `verifyStillCurrentSafetyState` so safety events that leave `CurrentLimit` unchanged (e.g., coalesced throttles) still reject stale optimization proposals.
- **[Tests]** Added 4 deterministic `[Fact]` tests covering stale-snapshot reset protection, in-lock live-snapshot unarrived-transition detection + clean next-window rollover, coalesced-throttle `SafetyEpoch`-only rejection in `ManagedWorkerPool`, and standalone optimizer `SafetyEpochAtProposal` rejection (732 total cases: 695 Core on 3 OSes + 37 Windows).

## [v1.7.8] - 2026-12-16 (Both v1.7.7 Review P2 Fixes: Exact Chronological Worker-History Replay & Gap Invalidation, and Post-Commit Rejection Rollback Feedback)

### Fixed & Hardened (Both P2 Items Resolved — Zero New Features, Zero UI Changes, Zero Broad Refactoring)
- **[P2-01] Exact chronological worker-history reconstruction & gap invalidation (`TransferPerformanceMonitor.cs`, `TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`, `PlatformServicesTests.cs`)**:
  - Separated latest-state tracking (`_latestProcessingWorkers`) from per-window chronological event replay (`_windowProcessingEvents`), so out-of-order events within the window (e.g., `seq=1 @ 0s (12w)`, `seq=3 @ 2s (12w)`, `seq=2 @ 1s (4w)`) reconstruct the true `Min=4` and time-weighted `Avg=10.0` while keeping `End=12`.
  - Added `WorkerPoolRuntimeCounters.CaptureProcessingSnapshot()` and `AtomicPerformanceWindowSnapshot.HasConsistentWorkerHistory` so any sequence gap or unarrived transition excludes the window from both Auto-Turbo and Auto-Compression evaluation/learning.
  - Prevented unsequenced polling samples from polluting active sequenced histories and corrected the out-of-order test expectations to the true mathematical values (`Min=4`, `Avg=10.0`).
- **[P2-02] Rollback feedback when `CommitProposalOutcome()` rejects a proposal (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - Added `ManagedThroughputProposal.OnSafetyOutcomeWithCommitResult` so `RunManagedWorkerPoolWithSlotAsync()` receives the final optimizer commit result for both normal transfers and backups, immediately rolling back `_currentLimit`, `_peakLimitReached`, and `_lastAdjustUtc` (without overriding urgent safety caps) and suppressing `onRampUp` whenever `CommitProposalOutcome()` rejects.
- **[Tests]** Updated the out-of-order history test to verify exact `Min=4, Avg=10.0, End=12` and added 3 deterministic `[Fact]` tests covering sequence-gap / unarrived-event invalidation, post-pool-check commit rejection rollback, and commit rejection racing with urgent safety backoff (728 total cases: 691 Core on 3 OSes + 37 Windows).

## [v1.7.7] - 2026-12-15 (All 3 v1.7.6 Review P2 Fixes + Additional Hardening: Full Mid-Spawn/Pre-Commit Concurrency & Peak Rollback, Monotonically Sequenced & Timestamped Processing-Worker Notifications, Accurate Observed-Zero Minimum Tracking vs. Unmeasured State, and In-Lock CompressionEpoch Validation in EvaluateMeasuredPerformance)

### Fixed & Hardened (All 3 P2 Items + Additional Check Resolved — Zero New Features, Zero UI Changes)
- **[P2-01] Complete concurrency limit, peak, and timestamp rollback across all post-apply stages (`TransferPerformanceEngine.cs`)**: Introduced `ThroughputAdjustmentRollbackToken` and verified `IsContextStillValid` before apply, post-apply, pre-spawn, mid-spawn, post-spawn, and pre-commit; safely restored `_currentLimit`, `_peakLimitReached`, and `_lastAdjustUtc` whenever `CompressionEpoch` changed without overriding urgent safety backoffs.
- **[P2-02] Monotonically sequenced & lock-timestamped processing-worker notifications (`TransferPerformanceEngine.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Captured `_processingChangeSequence` and exact transition elapsed time inside `WorkerPoolRuntimeCounters._sync` and rejected out-of-order stale updates (`sequence <= _lastProcessingEventSeq`) in `TransferPerformanceMonitor.RecordProcessingWorkersChangedSequenced()` across normal/backup and auto/manual modes.
- **[P2-03] Explicit distinction between unmeasured state and observed 0 processing workers (`TransferPerformanceMonitor.cs`)**: Added `_windowHasObservedProcessingWorkers` so observed `0` workers are accurately recorded into `MinProcessingWorkers` (rejecting transient pauses like 4.5s @ 12w + 0.5s @ 0w) while unmeasured resets never inject synthetic zeros.
- **[Additional Check] In-lock `expectedCompressionEpoch` verification (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**: Passed `EndCompressionEpoch` into `EvaluateMeasuredPerformance()` so epoch shifts between caller check and tracker lock never contaminate evaluation or learning.
- **[Tests]** Added 4 deterministic `[Fact]` tests covering mid-spawn rollback + peak restoration, out-of-order sequenced worker notification rejection, real-monitor observed-0 rejection vs. unmeasured distinction, and full `WorkerPoolRuntimeCounters -> TransferPerformanceMonitor -> TransferCompressionRuntimeTracker -> SiteCompressionCapabilityCache` end-to-end integration (725 total cases: 688 Core on 3 OSes + 37 Windows).

## [v1.7.6] - 2026-12-15 (All 3 v1.7.5 Review P2 Fixes: Pre-Apply CompressionEpoch Gating & Safe Rollback on Actual Concurrency Changes, Epoch-Bound Performance Windows with Immediate Invalidation, and Unified Strict Steady-Window Validation for Manual Concurrency Learning)

### Fixed & Hardened (All 3 P2 Items Resolved — Zero New Features, Zero UI Changes)
- **[P2-01] Prevent stale concurrency proposals from mutating actual limits or spawning workers (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Added `ManagedThroughputProposal.IsContextStillValid`, in-lock `verifyContextStillValid` in `TryApplyThroughputAdjustmentWithEpoch()`, and safety-preserving `TryRollbackStaleThroughputAdjustment()`, verifying both `SafetyEpoch` and `CompressionEpoch` before limit mutation and before worker spawning.
- **[P2-02] Bind `CompressionEpoch` directly to performance windows with immediate invalidation (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Added `StartCompressionEpoch`, `EndCompressionEpoch`, `HasConsistentCompressionEpoch`, and `NotifyCompressionEpochChanged()` so compression changes immediately discard pre-change window data even when no stabilization callback runs, and excluded cross-epoch or rejected-proposal windows from both Auto-Turbo and Auto-Compression evaluation/learning (transfers + backups).
- **[P2-03] Unified strict steady-window qualification for manual concurrency learning (`TransferPerformanceMonitor.cs`, `TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Extracted shared `IsProcessingWindowSustained()` and added `IsManualLearningWindowSustained()` (verifying min >= 80%, avg 85%–108%, max <= target, end >= 85%, remaining >= target, and consistent epoch), plus baseline resets on manual-mode throttles and reconnects while preserving both-OFF uncompressed learning.
- **[Tests]** Added 4 deterministic `[Fact]` tests including end-to-end `ManagedWorkerPool` pre-apply epoch gating, safety-preserving rollback, zero-callback window invalidation + cross-epoch rejection, and manual-mode ramp-up/queue-tail rejection (721 total cases: 684 Core on 3 OSes + 37 Windows).

## [v1.7.5] - 2026-12-15 (All 6 v1.7.4 Review P2 Fixes: Monotonic CompressionEpoch Transition Ordering, In-Flight SFTP Connect & Late-Arrival Tracking, Proposal CompressionEpoch Validation, Per-Request In-Flight WebDAV Transition Gating, Dynamic Post-Ramp-Up Baseline Resolution, and Uncompressed Learning When Both Features Are OFF)

### Fixed & Hardened (All 6 P2 Items Resolved — Zero New Features, Zero UI Changes)
- **[P2-01] Monotonic `CompressionEpoch` transition ordering (`TransferCompressionEngine.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Assigned monotonic `_compressionEpoch` values inside `TransferCompressionRuntimeTracker` and rejected stale/out-of-order notifications (`compressionEpoch <= _lastAppliedCompressionEpoch`) in `ThroughputAutoTurboOptimizer.NotifyCompressionModeChanged()`.
- **[P2-02] Atomic in-flight SFTP compressed connect tracking (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**: Added `TryBeginCompressedConnectAttempt()` / `EndCompressedConnectAttempt()` (guaranteed `finally` cleanup) and prevented late-completing compressed connections from overwriting `DisabledByPerformanceGuard` or closing transitions prematurely.
- **[P2-03] `CompressionEpochAtProposal` gating in Auto-Turbo commits (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Stamped every `ThroughputAdjustmentProposal` with the active `CompressionEpoch` and discarded stale proposals in `CommitProposalOutcome()` whenever the compression generation changed mid-flight.
- **[P2-04] Per-request in-flight WebDAV compressed GET tracking (`RemoteStorageClients.cs`, `TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**: Added `TryBeginWebDavCompressedRequest()` / `EndWebDavCompressedRequest()` with `try/finally` cleanup so transitions wait until every concurrent compressed GET finishes, fails, cancels, or falls back.
- **[P2-05] Dynamic uncompressed baseline re-resolution after Auto-Turbo ramp-up (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**: Added `dynamicUncompressedBaselineResolver` and live cache lookup in `EvaluateMeasuredPerformance()` so ramped worker counts (e.g., 12/16 workers) compare against matching uncompressed baselines (transfers + backups).
- **[P2-06] Uncompressed baseline learning when both Auto-Turbo and Auto-Compression are OFF (`FtpTransferEngine.cs`)**: Decoupled manual-mode steady-window measurement from `EnableAutoCompression` so zero compression runs when OFF while pure uncompressed steady baselines are still recorded locally.
- **[Tests]** Added 6 deterministic concurrency & integration `[Fact]` tests covering out-of-order epoch rejection, in-flight/late SFTP connects, mid-flight proposal epoch invalidation, 2-concurrent-GET real loopback WebDAV transition barrier, post-ramp-up dynamic baseline lookup, and both-OFF manual uncompressed learning (717 total cases: 680 Core on 3 OSes + 37 Windows).

## [v1.7.4] - 2026-12-15 (All 6 v1.7.3 Review P2 Fixes: Unified Compression Transition State Machine, Retry-Persistent Mode-Switch Completion, Worker-Scoped Performance Avoidance Status, Strict Zero-Failure Steady-Window-Only Learning, Explicit Non-Evaluated Streak Reset, and Conservative Uncompressed WebDAV Fallback on Unknown Plaintext Size)

### Fixed & Hardened (All 6 P2 Items Resolved — Zero New Features, Zero UI Changes)
- **[P2-01] Retry-persistent mode-switch completion (`FtpTransferEngine.cs`)**: Maintained `modeSwitchPending` across retry iterations in `ExecuteWithRetryDetailedAsync()` so a transient reconnect failure on attempt 0 still triggers `onModeSwitchReconnectCompleted()` and finishes the Auto-Turbo transition once a subsequent retry succeeds (normal transfers + backups).
- **[P2-02] Unified compression state-transition callback across all disable/fallback/exit paths (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**: Centralized transition start/completion notifications in `TransferCompressionRuntimeTracker.onCompressionModeTransitionChanged`, ensuring SFTP connect/reconnect fallbacks, WebDAV decompression fallbacks, performance guards, mode switches, and worker exits consistently notify `ThroughputAutoTurboOptimizer.NotifyCompressionModeChanged()`.
- **[P2-03] Worker-scoped performance avoidance & distinct `AvoidedByPerformanceHistory` status (`TransferCompressionEngine.cs`)**: Keyed `_conditionAvoidance` by `(site, protocol, direction, bucket, workers)` with `AreWorkersComparable()` matching and separated `TransferCompressionStatus.AvoidedByPerformanceHistory` from `ServerUnsupported`.
- **[P2-04] Strict steady-window-only & zero-failure learning (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**: Added `RecordSteadyThroughputForLearning()` and disallowed falling back to overall report averages (`finalPerfReport.AverageMBps`) or unmeasured manual worker limits when zero steady windows exist, while requiring `FailedFiles == 0` and `CanceledFiles == 0`.
- **[P2-05] Explicit reset of consecutive degradation streak on skipped/zero/stabilization/throttle windows (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**: Added `NotifyNonEvaluatedWindowReset()` and invoked it on stabilization delays, zero-delta windows, and server throttles.
- **[P2-06] Conservative uncompressed WebDAV GET when plaintext size is unknown (`RemoteStorageClients.cs`)**: Disabled HTTP compression (`requestFileCompression = false`) in `DownloadFileCoreAsync()` whenever `expectedPlaintextSize` and `PROPFIND getcontentlength` cannot establish the entity's plaintext size.
- **[Tests]** Added 5 deterministic `[Fact]` tests covering retry-failed mode-switch completion, fallback-driven Auto-Turbo baseline reset, worker-scoped avoidance status, zero-steady-window learning rejection + non-evaluated streak reset, and unknown-size WebDAV conservative uncompressed GET (711 total cases: 674 Core on 3 OSes + 37 Windows).

## [v1.7.3] - 2026-12-15 (All 6 v1.7.2 Review P2 Fixes: Unified Retry-Managed SFTP Mode-Switch Reconnect, Worker-Matched & Metric-Matched Compression Baselines, Manual-Mode Compression Learning Persistence, Strict Degradation Streak Reset, Post-Switch Auto-Turbo Re-Baselining, and WebDAV Decompressed Plaintext Size Integrity Verification)

### Fixed & Hardened (All 6 P2 Items Resolved — Zero New Features, Zero UI Changes)
- **[P2-01] Unified SFTP mode-switch reconnect via `ExecuteWithRetryDetailedAsync` (`FtpTransferEngine.cs`)**: Replaced direct ad-hoc client disposal/reconnect with `shouldReconnectForModeSwitch` and `onModeSwitchReconnectCompleted` inside `RunManagedReconnectStepAsync` for both normal transfers and backups, ensuring consistent reconnecting worker states, limit-shrink retirement, global throttle waits, and reconnect telemetry.
- **[P2-02] Worker-matched & metric-matched compression baseline comparison (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**: Stored `Workers`, `CompressedFilesPerSec`, `UncompressedFilesPerSec`, and independent timestamps in `ThroughputComparisonEntry`, enforcing `AreWorkersComparable()` and comparing `files/s` for `Small` files vs. `MB/s` for larger buckets.
- **[P2-03] Manual-mode (Auto-Turbo OFF) compression learning persistence (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**: Decoupled `RecordFinalThroughputForLearning()` from `throughputOptimizer != null` so both Auto-Turbo ON and OFF runs persist pure compressed/uncompressed steady-state metrics.
- **[P2-04] Strict reset of `_consecutiveDegradations` on non-evaluated or condition-shifted windows (`TransferCompressionEngine.cs`)**: Reset `_consecutiveDegradations` to `0` whenever a window is unsustained, parallel-adjusting, throttled, non-steady, or shifts size bucket / worker count.
- **[P2-05] Compression-transition Auto-Turbo hold & re-baselining (`TransferPerformanceMonitor.cs`, `TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**: Added `NotifyCompressionModeChanged()` and `IsTransitioningCompression` to pause Auto-Turbo probing while active compressed workers transition and clear stale compressed baselines once switched.
- **[P2-06] WebDAV compressed download plaintext & wire integrity verification (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**: Rejected unsupported/multi-value `Content-Encoding` headers, verified compressed wire length against `Content-Length`, and verified decompressed plaintext byte length against known/PROPFIND entity size via `DownloadFileCoreAsync()`.
- **[Tests]** Added 5 deterministic `[Fact]` tests including end-to-end worker-pool SFTP mode-switch reconnect, cross-concurrency baseline isolation, manual-mode learning + streak reset, post-switch Auto-Turbo re-baselining, and truncated WebDAV compressed stream rejection (706 total cases: 669 Core on 3 OSes + 37 Windows).

## [v1.7.2] - 2026-12-15 (All 8 v1.7.1 Review P2 Fixes: Leak-Proof PreScan Cancel Cleanup, RFC 1950 HTTP Deflate [ZLibStream] & Corrupt-Stream Fallback, Full WebDAV Mixed-Batch Observation, Manual-Mode Auto-Compression Optimization, Conflict-Free Concurrency/Compression Gating, Condition-Scoped Avoidance, Monotonic Telemetry Sequencing, and Safe Boundary Switching for Existing Connections)

### Fixed & Hardened (All 8 P2 Items Resolved — Zero New Features, Zero UI Changes)
- **[P2-01] Leak-proof parallel PreScan connection ownership (`FtpTransferEngine.cs`)**: Extracted `ConnectPreScanClientsParallelCoreAsync()` to register each established client immediately under lock and dispose 100% of connected/late-completing clients on cancellation or failure.
- **[P2-02] RFC 1950 HTTP `deflate` (`ZLibStream`) & automatic decompression fallback (`RemoteStorageClients.cs`)**: Switched HTTP `deflate` decompression from `DeflateStream` to `ZLibStream` and added automatic uncompressed GET fallback on `InvalidDataException` while deleting incomplete temp output.
- **[P2-03] Full WebDAV transfer observation for accurate `Mixed` classification (`RemoteStorageClients.cs`, `TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**: Observed every WebDAV download (including non-compressible `.gz`/`.jpg` files) with an explicit `compressionWasRequested` flag so mixed batches never pollute `PureCompressed` learning.
- **[P2-04] Manual-mode (Auto-Turbo OFF) Auto-Compression evaluation (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Added `onEvaluateManualCompression` and periodic triggers for both normal transfers and pre-upload backups when `controller == null`.
- **[P2-05] Strictly separated concurrency and compression optimization (`TransferPerformanceMonitor.cs`, `TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**: Added `ThroughputAdjustmentProposal.WindowWasSustained` and evaluated compression only after `OnSafetyOutcome` confirms a sustained window with zero parallel adjustment, zero active safety throttle/cooldown, and comparable bucket/worker baselines.
- **[P2-06] Separated server capability from condition-scoped performance avoidance (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**: Split `SiteCompressionCapabilityCache` into `_serverCapabilities` and `_conditionAvoidance[site|protocol|direction|bucket]` and stopped intentional uncompressed client connections (`compressionWasRequested=false`) from marking servers unsupported.
- **[P2-07] Monotonic `SequenceNumber` telemetry ordering & final report sync (`TransferCompressionEngine.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Guarded `SetCompressionTelemetry()` against stale out-of-order snapshots and synchronized the final tracker snapshot before `BuildFinalReport()`.
- **[P2-08] Safe file-boundary transition to standard transfer for existing connections (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `TransferCompressionEngine.cs`)**: Transitioned existing SFTP workers via safe pre-file reconnect and WebDAV workers via live per-GET gating, separating `DisableDecisionCount` from `AppliedStandardSwitchCount`.
- **[Tests]** Added 5 deterministic `[Fact]` tests including PreScan mid-connect cancellation, real loopback HTTP WebDAV RFC 1950 deflate + corrupt fallback + `Mixed` classification, manual-mode Auto-Compression evaluation, conflict-free condition-scoped gating, and out-of-order telemetry rejection (701 total cases: 664 Core on 3 OSes + 37 Windows).

## [v1.7.1] - 2026-12-15 (All 7 v1.7.0 Review P2 Fixes: Strict Per-File WebDAV Streaming Decompression & Telemetry, Pure vs. Mixed Compression Learning Isolation, Unified Reconnect Compression Tracking, Runtime Performance/CPU Adaptive Auto-Compression, Strict Max/Min Worker Bounds & Universal Queue-Tail Lock, and Parallel PreScan Handshakes)

### Fixed & Hardened (All 7 P2 Items Resolved + Parallel PreScan Connect)
- **[P2-01] Full WebDAV compression telemetry & wire-byte reporting (`TransferCompressionEngine.cs`, `RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**: Added `TransferCompressionRuntimeTracker` so WebDAV download compression state, algorithm (`http-gzip`/`http-deflate`), measured wire bytes, original plaintext bytes, and savings percentage propagate consistently to logs, final reports, JSON, and backup reports.
- **[P2-02] Strict compressed vs. uncompressed learning isolation (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**: Consulted compressed profiles only when `IsConfirmedCompressionSupported()` is true, classified transfers into `PureCompressed` / `PureUncompressed` / `Mixed`, and excluded `Mixed` transfers from updating learning caches.
- **[P2-03] Unified initial-connect & reconnect compression state tracking (`FtpTransferEngine.cs`, `TransferCompressionEngine.cs`)**: Routed both initial connections and reconnects (transfer + backup) through `TransferCompressionRuntimeTracker` for live compression selection, fallback recording, and negotiated state updates.
- **[P2-04] Adaptive runtime Auto-Compression & stratified large-queue sampling (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**: Upgraded batch sampling to uniform stride sampling across the full queue (>4,000 jobs) and added `EvaluateMeasuredPerformance()` to automatically disable compression for subsequent connections after 2 consecutive degraded/high-CPU/low-savings windows in steady state (`Optimized`/`Manual`, never competing with Auto-Turbo 2.0 ramping).
- **[P2-05] Strict max/min/time-weighted processing-worker window bounds (`TransferPerformanceMonitor.cs`)**: Enforced both `windowMaxActiveWorkers` (rejecting unfinished scale-downs) and `windowMinActiveWorkers` (rejecting <60% ramp-up transients) alongside the 85%–108% time-weighted average check.
- **[P2-06] Universal queue-tail lock across all exploration paths (`TransferPerformanceMonitor.cs`)**: Applied unified `isQueueTail` convergence to initial baseline, downward probing, and upward/normal exploration while keeping server-throttle safety backoff instant.
- **[P2-07] Strict per-file WebDAV streaming decompression matching specification (`RemoteStorageClients.cs`, `docs/en/01_SYSTEM_SPECIFICATION.md`)**: Kept `SocketsHttpHandler.AutomaticDecompression = None` globally and explicitly stream-decompressed only verified `Content-Encoding` (`gzip`/`deflate`) responses on compressible `GET` downloads, guaranteeing `.gz`/`.zip` archives and all uploads remain untouched raw bytes.
- **[PreScan Optimization]** Parallelized multi-client PreScan handshakes (up to 4 connections with 50ms stagger).
- **[Tests]** Added 5 deterministic `[Fact]` tests including a real loopback HTTP WebDAV server integration test (SHA-256 verification of gzipped HTML & untouched `.gz` archive) and a 500-file / 18 MB controlled benchmark (696 total cases: 659 Core on 3 OSes + 37 Windows).

## [v1.7.0] - 2026-12-15 (Auto-Compression [Default ON] + Production Auto-Turbo 2.0 Anti-Oscillation Tuning & Depth-Level Parallel Parent PreScan)

### Added & Improved
- **Auto-Compression (Default ON, Transparent Wire Compression) (`TransferCompressionEngine.cs`, `RemoteStorageClients.cs`, `FtpTransferEngine.cs`, `AppSettings.cs`)**:
  - Requires zero server software or config changes and never alters stored filenames, sizes, or SHA-256 hashes; automatically enables wire compression only for batches with high compressible text/code ratios while keeping already-compressed media/archives on standard transfer.
  - **SFTP**: Prioritizes delayed post-auth `zlib@openssh.com` (`zlib` secondary, automatic `none` fallback on `SshConnectionException` with 60-minute TTL `SiteCompressionCapabilityCache`).
  - **WebDAV Download**: Transparent HTTP `gzip`/`deflate` response decompression on compressible `GET` downloads only (uploads remain uncompressed to protect stored bytes).
  - **FTP / FTPS & Amazon S3**: Safely maintains standard transfer (`FluentFTP 52.1.0` lacks native `MODE Z` data-stream compression; S3 preserves object `Content-Encoding`) and reports exact status clearly.
  - **Clean Minimal UI (`MainForm.cs`, `MainWindow.cs`)**: Adds a single `Auto-Compression` checkbox beside `Auto-Turbo` across Windows, macOS, and Linux (default ON; explicit OFF preserved across restarts/upgrades).
- **Real-World Upload Log Bottleneck Fixes (`TransferPerformanceMonitor.cs`, `TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - **Auto-Turbo 2.0 Anti-Oscillation (`ThroughputAutoTurboOptimizer.CreateForProduction`)**: Adds a 25-second hold window after `Optimized`, requires 3 consecutive sustained drops before downward probing, locks concurrency in the queue tail (`2x` workers), applies 8%/15% hysteresis (while keeping server-throttle safety backoff instant), logs explicit `(files/s)` / `(MB/s)` basis, and tracks `OptimizationChangeCount`.
  - **Depth-Level Parallel PreScan (`PreScanParentDirectoriesParallelByDepthCoreAsync`)**: Scans independent sibling parent directories in parallel (up to 4 workers) level-by-level while skipping subtrees of confirmed-absent parents, significantly cutting multi-folder PreScan overhead.
  - **Isolated Compressed vs. Uncompressed Learning**: Separated `SitePerformanceProfileCache` keys by `CompressionActive`.
- **[Tests]** Added 7 deterministic `[Fact]` tests covering Auto-Compression policy/SSH algorithm ordering/settings migration, anti-oscillation production tuning, depth-level parallel PreScan, profile isolation, and report telemetry (691 total cases: 654 Core on 3 OSes + 37 Windows).

## [v1.6.4] - 2026-12-15 (All 7 v1.6.3 Review P2 Fixes: Atomic Performance Window Rollover, Time-Weighted Processing-Worker Telemetry, Post-Apply Safety-Generation Verification, Backup Performance Report Propagation, Unified TransferSessionClock, In-Flight Size Classification & Consistent Learning, and Isolated Benchmark File Protection)

### Fixed & Hardened (All 7 P2 Items Resolved)
- **[P2-01] Single-lock atomic window capture/rollover & synchronized throttle baseline reset (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Added `TryConsumeAtomicPerformanceWindow()` / `AtomicPerformanceWindowSnapshot` so elapsed time, bytes, completed counts, size buckets, and time-weighted processing counts roll over atomically inside one lock; updated `NotifyServerThrottleOrSafetyBackoff()` and `ResetPerformanceWindowBaseline()` so pre-throttle bytes never bleed into post-throttle speed calculations.
- **[P2-02] Pure `ProcessingWorkers` evaluation & step-function time-weighted averaging (`TransferPerformanceEngine.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Removed `Math.Max(Processing, Active)` so idle connected workers no longer inflate processing concurrency, and integrated exact processing-worker transitions over monotonic time (`TimeWeightedAverageProcessingWorkers`).
- **[P2-03] Post-apply safety-epoch & limit re-verification (`TransferPerformanceEngine.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Added `TryApplyThroughputAdjustmentWithEpoch()`, `IsSafetyStateStillMatching()`, and `CommitProposalOutcome(..., verifyStillCurrentSafetyState)` so concurrent throttles during worker spawning supersede stale ramp-up commits cleanly.
- **[P2-04] Full backup performance report propagation (`FtpTransferEngine.cs`, `TransferPerformanceMonitor.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Propagated `UploadBackupSummary.PerformanceReport` into `TransferPerformanceReport.BackupPerformanceReport`, text logs, JSON/CSV exports, and `transfer_result.json`.
- **[P2-05] Unified `TransferSessionClock` & `ParentPreScan` cancel duration preservation (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Eliminated future-shifted `FinishedAtUtc` timestamps across all 4 entry points and preserved elapsed `ParentPreScan` duration on cancellation.
- **[P2-06] In-flight job size-bucket tracking & consistent optimal-window learning (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Added `RecordJobStarted()` / `RecordJobEnded()` so large files transferring with 0 completions classify accurately as `Large`/`Huge`, and used `TryGetBestProfileSnapshot()` to store consistent optimal-window metrics in `SitePerformanceProfileCache`.
- **[P2-07] Isolated per-run benchmark directory & strict `BenchmarkIntegrityStatus` separation (`TransferPerformanceMonitor.cs`)**: Always isolated disk benchmark files inside `ftpdx_bench_run_<guid>` so pre-existing user files are never overwritten/deleted, and separated `JobsAllCompleted` from `IntegrityStatus` (`NotVerified` / `Verified` / `Failed`).
- **[Tests]** Added 7 deterministic `[Fact]` tests covering all 11 review verification points (684 total cases: 647 Core on 3 OSes + 37 Windows).

## [v1.6.3] - 2026-12-15 (All 7 v1.6.2 Review P2 Fixes: 3-Stage Propose/SafetyGate/Commit Concurrency Control, Exact Worker State Accounting, Live Backup Stream Progress Optimization, Frozen Report Consistency Across JSON/CSV/Log, Scan Cancel & Error Reporting, and Real-Transition Disk-Verified Benchmark)

### Fixed & Hardened (All 7 P2 Items Resolved)
- **[P2-01] Synchronized window consumption & scale-down upper-bound guard (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Reset monitor window stats on every consumed window (`WindowConsumed == true`), including no-op and stabilization windows, and rejected scale-down windows while active workers still exceed the lower target.
- **[P2-02] 3-stage `Propose -> SafetyGate -> Commit` protocol (`TransferPerformanceMonitor.cs`, `TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Separated `ProposeWindowAdjustment()` from `CommitProposalOutcome()` so safety-rejected proposals never mutate optimizer phase state or emit misleading ramp-up logs.
- **[P2-03] Exact per-worker state separation (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Upgraded `WorkerPoolRuntimeCounters` to track `ConnectingWorkers`, `ActiveWorkers`, `ProcessingWorkers`, `ReconnectingWorkers`, and `DisconnectingWorkers` by worker ID—immediately excluding reconnecting and disconnecting workers from active/processing counts while still holding server slots through disconnect.
- **[P2-04] Full live progress & periodic Auto-Turbo 2.0 during pre-upload backups (`FtpTransferEngine.cs`)**: Wired `SyncProgress<FtpProgress>`, 1s periodic evaluation, `WaitBackupGlobalThrottleTrackedAsync`, `onRetryAttempt`, `onReconnectAttempt`, `MarkReconnecting`, and `CommitAndSwap` timing into `BackupExistingRemoteFilesBeforeUploadAsync()`.
- **[P2-05] Frozen report parity across JSON, CSV, and UI log (`FtpTransferEngine.cs`, `TransferPerformanceMonitor.cs`)**: Froze `TransferPerformanceReport` right after `BackupReconciliation` before writing `transfer_result.json` (no post-save wall-time mutation), and saved full `performancePhaseWallSeconds` and `performanceWorkerSubPhaseSeconds` into `transfer_result.json`.
- **[P2-06] Complete scan-cancel & scan-error report integration (`FtpTransferEngine.cs`, `TransferPerformanceMonitor.cs`)**: Added `BuildScanCanceledPerformanceReport()` and `TransferPerformanceReport.ScanErrorCount` / `WithScanErrors()`, ensuring every scan or upfront-mkdir cancel produces a fresh report and scan failures match `TransferResult`.
- **[P2-07] Benchmark transition tracking & real disk temp-file SHA-256 round-trip (`TransferPerformanceMonitor.cs`)**: Wired 3-stage Auto-Turbo 2.0 into `TransferBenchmarkHarness`, recorded `RampUpCount`, `StepDownCount`, and `ConcurrencyHistory`, and explicitly separated `SimulatedBufferSha256Verified` from `RealDiskFileSha256Verified`.
- **[Tests]** Added 6 deterministic `[Fact]` tests covering all 7 P2 items (677 total cases: 640 Core on 3 OSes + 37 Windows).

## [v1.6.2] - 2026-12-15 (All 7 v1.6.1 Review P2 Fixes: Bidirectional Auto-Turbo 2.0 Probing, Window-Local Telemetry, SafetyEpoch Concurrency Guard, Backup Auto-Turbo 2.0, Unified 11-Phase Report Consistency, Accurate Manual-Mode & Cancel Byte Accounting, and Live Auto-Turbo 2.0 Benchmark Harness)

### Fixed & Hardened (All 7 P2 Items Resolved)
- **[P2-01] Bidirectional downward probing (`ProbeDown`) & periodic mid-transfer evaluation (`TransferPerformanceMonitor.cs`, `TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Enabled `ThroughputAutoTurboOptimizer` to probe lower worker counts when throughput drops after optimization due to network changes, and added `WorkerPoolRuntimeCounters.RequestThroughputEvaluation()` for ~1s periodic evaluation during long large-file transfers.
- **[P2-02] Window-local file-size bucket & active-worker sustainability checks + clean throttle cap reset (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Added `CaptureWindowObservation()` tracking window-only size buckets and min/avg active workers, and fixed `NotifyServerThrottleOrSafetyBackoff()` so unmeasured lower worker caps never inherit stale speed figures from higher concurrencies.
- **[P2-03] Atomic `SafetyEpoch` & temporary-backoff cooldown gating (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Added monotonic `SafetyEpoch` and cooldown checks inside `TryApplyThroughputAdjustment()` so stale throughput decisions or step-ups during temporary backoffs / active global throttles are discarded cleanly.
- **[P2-04] Independent Auto-Turbo 2.0 speed optimization for pre-upload backups (`FtpTransferEngine.cs`)**: Wired `TransferPerformanceMonitor`, `ThroughputAutoTurboOptimizer`, `WorkerPoolRuntimeCounters`, and an independent `"Backup"` `SitePerformanceProfileCache` key into `BackupExistingRemoteFilesBeforeUploadAsync()`.
- **[P2-05] Complete 11-phase telemetry, single authoritative report emission & early-abort report refresh (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Measured `JobBuild` and `ResultSave` as wall phases and `ServerConnect`/`CommitAndSwap` as separate worker-accumulated sub-phases (`WorkerSubPhaseDurations`); unified upload completion via `FinalizeUploadPostTransferAsync()` so log, `LastTransferPerformanceReport`, `TransferResult`, and `transfer_result.json` match identically; generated fresh reports on early cancel/abort.
- **[P2-06] Exact active-worker counting across manual & Auto-Turbo modes + cancel/failure `DiscardedBytes` separation (`TransferPerformanceEngine.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Replaced manual-mode fixed-worker estimates with `WorkerPoolRuntimeCounters.ActiveWorkers`, deducted mid-stream canceled/failed bytes into `DiscardedBytes` separate from `RetriedBytes`, and added `CanceledFiles` and `SpeedImprovementBasis` (`MB/s` vs `files/s`).
- **[P2-07] Genuine Auto-Turbo 2.0 benchmark harness with SHA-256 payload verification (`TransferPerformanceMonitor.cs`)**: Wired `ThroughputAutoTurboOptimizer` directly into `TransferBenchmarkHarness.RunControlledPoolBenchmarkAsync()`, verified deterministic payload SHA-256 hashes per job, and explicitly marked `IsSimulatedBenchmark = true`.
- **[Tests]** Added 6 deterministic `[Fact]` tests covering all 7 P2 items (671 total cases: 634 Core on 3 OSes + 37 Windows).

## [v1.6.1] - 2026-12-15 (Comprehensive v1.6.0 Deep Audit Hardening: Auto-Turbo 2.0 State Transitions & Stabilization Reset, End-to-End Phase/Retry/Reconnect Telemetry, Live Metrics Across All Modes, 3-OS Detailed Log Toggle & Zero CS0414 Warnings)

### Fixed & Hardened
- **Auto-Turbo 2.0 State & Transient Isolation (`TransferPerformanceMonitor.cs`)**: Fixed `BackingOff`/`Throttled` settling cleanly into `Optimized` once throughput stabilizes, properly reset sample baselines during stabilization delays to prevent old-worker byte bleed, removed 2 write-only fields (zero CS0414 warnings), and connected `SitePerformanceProfileCache` hints safely within server caps.
- **Full End-to-End Phase, Retry, Reconnect, Throttle-Wait & Retried-Bytes Telemetry (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Wired `LocalScan`, `RemoteScan`, `ParentPreScan`, `PreUploadBackup`, and post-upload `BackupReconciliation` (`WithPostPhaseDuration`) into `TransferPerformanceReport`; eliminated byte double-counting on retries/skips/failures while tracking `RetriedBytes`, `RetryCount`, `ReconnectCount`, and `TotalGlobalThrottleWait`.
- **Live Metrics & Status Reset Order (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`)**: Emitted throttled live speed/files-per-sec snapshots during both Auto-Turbo and manual parallel modes, fixed final status-bar hint reset ordering, and eliminated duplicate ramp-up log lines.
- **3-OS Menu & UI Parity (`MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Wired the **Show Detailed Performance Log** menu toggle to `AppSettings.EnableDetailedPerformanceLog` across all 3 OSes, added **Export Last Performance Report** to macOS `NativeMenu`, stripped `(&R)`/`(&P)` mnemonics cleanly, and unified `TopLevel.StorageProvider` usage.
- **[Tests]** Added 4 deterministic `[Fact]` tests (665 total cases: 628 Core on 3 OSes + 37 Windows).

## [v1.6.0] - 2026-12-15 (Next-Gen High-Speed Architecture: Transfer Performance Monitor, Auto-Turbo 2.0 Throughput Optimization, Live Optimization Logs & Performance Reports + All Remaining v1.5.5 Review P2 Fixes)

### Added (v1.6.0 Performance Monitor & Auto-Turbo 2.0)
- **Transfer Performance Measurement Engine (`TransferPerformanceMonitor`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**: Low-overhead monotonic-clock telemetry tracking instant/moving-average/peak **MB/s** & **files/s**, 11-phase wall-clock breakdown, file-size buckets (`Small`/`Medium`/`Large`/`Huge`), active/peak workers, retry/failure/throttle rates, and working-set memory.
- **Auto-Turbo 2.0 Throughput Optimizer (`ThroughputAutoTurboOptimizer`, `TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Layered strictly below all safety controls (Cancel > Auth/Security > Server Limits > Protocol Ceilings 32/64), automatically ramping up on sustained improvement (+5%) and gracefully stepping down to the best concurrency on degradation (-10%) with size-bucket isolation, hysteresis, stabilization delays, and real-time optimization logs.
- **Per-Site Performance Profile Cache, Completion Performance Report & Local JSON/CSV Export (`MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Displays compact live speed/files-per-sec/workers/Auto-Turbo state during transfers, emits `===== Transfer Performance Report =====` on completion, and lets users export reports locally as JSON or CSV.
- **Developer Benchmark Harness (`TransferBenchmarkHarness`)**: Reproducible in-Core harness comparing fixed concurrency vs Auto-Turbo 2.0 on the production managed worker pool.

### Fixed & Hardened (All Remaining v1.5.5 Review P2 Fixes — Auto-Turbo Default ON Preserved)
- **[P2-02] Surfaced backup failed/unverified counts on final UI across all 3 OSes (`ServerProtectionPolicy.cs`, `MainForm.cs`, `MainWindow.cs`)**: Added shared `FormatBackupFinalStatusSuffix()` displaying `BackupSummary.FailedCount` independently of post-upload reconciliation status.
- **[P2-03] Unified pre-upload backup abort/cancel finalization & `transfer_result.json` recording (`FtpTransferEngine.cs`, `MainWindow.cs`)**: Added `SecurityRejected` / `UnexpectedWorkerExceptionCount` to `UploadBackupSummary` and routed all 3 upload entry points through `FinalizeBackupAbortedOrCanceledUploadResultAsync()`, writing `transfer_result.json` on aborts/cancels and unifying macOS/Linux abort display with Windows.
- **[Tests]** Added 6 deterministic `[Fact]` tests covering P2-02, P2-03, performance measurement, Auto-Turbo 2.0 speed optimization, safety-ceiling precedence, and the benchmark harness (661 total cases: 624 Core on 3 OSes + 37 Windows).

## [v1.5.5] - 2026-12-15 (Real-World Tuning: 32/64 Max Concurrency & Auto-Turbo Default ON + All 3 v1.5.4 Review P2 Fixes)

### Added & Tuned
- **Higher Protocol Concurrency Ceilings (`TransferPerformanceEngine.cs`, `FfftpIniMigrator.cs`, `LocalizationManager.cs`, `lang/*.json`, `README*.md`)**: Raised max parallel workers from 16 → **32** for FTP/FTPS/SFTP and from 32 → **64** for WebDAV/Amazon S3 (keeping default 5 workers and 11+ manual high-concurrency warnings). Updated INI import/export clamping to match protocol limits.
- **Auto-Turbo Default ON Migration (`AppSettings.cs`, `MainForm.cs`, `MainWindow.cs`)**: Bumped `CurrentSettingsVersion = 5` and added `UserExplicitlyConfiguredAutoTurbo` so fresh installs and existing untouched-default (`DefaultWorkers == 5`) installations default to Auto-Turbo ON, while honoring explicit UI toggles and preserving legacy custom manual worker counts.

### Fixed & Hardened
- **[P2-01] Preserved pre-upload backup failure/unverified counts (`FtpTransferEngine.cs`)**: Added `BuildCompletedUploadBackupSummary()` so continuing after backup failure never zeroes `UploadBackupSummary.FailedCount` and never logs "no existing files" when checks failed or remained unverified.
- **[P2-02] Unified global throttle waits across connected HTTP 429/503 retries (`FtpTransferEngine.cs`)**: Enforced `waitIfGloballyThrottledAsync(ct)` before every retry attempt (`attempt > 0`) in `ExecuteWithRetryDetailedAsync()`, including connected S3/WebDAV retries.
- **[P2-03] Individual prioritized termination reasons & `transfer_result.json` recording (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Tracked `AuthFailureMessage`, `SecurityRejectedMessage`, `UnexpectedExceptionMessage`, and `ReplacementLimitMessage` separately with `ResolvePrioritizedReason()` (Auth > Security > WorkerException > ReplacementLimit), and persisted `securityRejected`, `fatalAbortReason`, `unexpectedWorkerExceptionCount`, and `backupFailedCount` into `transfer_result.json`.
- **[Tests]** Added 5 `[Fact]` tests and hardened the P1-01 bounded-time termination test with `Task.Run` (655 total cases: 618 Core on 3 OSes + 37 Windows).

## [v1.5.4] - 2026-12-15 (All v1.5.3 Review P1 + 4 P2 Fixes: Enforcing the 4 Managed Worker Pool Invariants — Guaranteed Termination, Zero Dropped Jobs, Slot Held Through Disconnect & Unified Rate-Limit Gating)

### Fixed & Hardened
- **[P1-01] Eliminated potential infinite loop when replacement worker cap is reached (`TransferPerformanceEngine.cs`)**: Updated `SpawnAdditionalLocked()` to return the actual spawned count and break cleanly when 0 workers can be spawned for remaining requeued jobs (`ReplacementLimitReached = true`, `RemainingRequeuedJobs`), ensuring unfinished jobs flow into failure collection deterministically.
- **[P2-01] Held connection slots for retiring workers until disconnect completes (`TransferPerformanceEngine.cs`)**: Added `_retiringWorkerIds` (`RetiringWorkerCount`) included in `InFlightWorkerCount` so `TryRetireIfExcessWorker()` keeps holding the server slot until `clientSlot.DisposeCurrentAsync()` finishes and `MarkWorkerExited()` runs.
- **[P2-02] Eliminated ad-hoc reconnect bypasses (`FtpTransferEngine.cs`)**: Removed direct `ConnectClientAsync()` paths inside transfer/backup actions and routed all disconnected-client recoveries through `ExecuteWithRetryDetailedAsync()`'s unified `RunManagedReconnectStepAsync()` (`isClientConnected` + global throttle wait + latest limit check).
- **[P2-03] Propagated security rejections, worker exceptions, and fatal abort reasons to final results and UI (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Extended `TransferResult` (`SecurityRejected`, `FatalAbortReason`, `UnexpectedWorkerExceptionCount`) and `CollectUnfinishedJobsWithSafetyFlags()` so users see exact stop reasons instead of generic failure text.
- **[P2-04] Prevented false server-cap learning on non-concurrency limits (`TransferPerformanceEngine.cs`)**: Replaced overly broad `"maximum number of"` matching with connection/session-specific phrases plus `IsNonConcurrencyResourceLimitMessage()` and protocol status guards (`550`/`552`/`452`/`413`).
- **[Tests]** Added 5 `[Fact]` tests including a bounded-time termination test for P1-01 (650 total cases: 613 Core on 3 OSes + 37 Windows).

## [v1.5.3] - 2026-12-15 (All 6 v1.5.2 Review P2 Fixes: Unified Client Ownership & Slot Lifecycle, Structured Security-Stop & Worker Exception Recovery, and Refined Auto-Turbo Cap Classification)

### Fixed & Hardened
- **[P2-01] Unified connection client ownership (`WorkerClientSlot<TClient>`) (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Pool-owned client slots register newly created reconnect clients immediately so normal completion, errors, and mid-job cancellations always dispose the latest client without resource leaks.
- **[P2-02] Unified pool-wide stop on mid-transfer reconnect security rejections (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Added `RetryExecutionResult`, `ExecuteWithRetryDetailedAsync()`, and `WorkerJobResult.IsSecurityRejected` so TLS/host-key rejections during reconnect trigger the same pool-wide safety stop as initial connect rejections.
- **[P2-03] Full connection-slot lifecycle through disconnect + pre-reconnect limit check + extended global throttle loop (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Held worker slots until `DisposeCurrentAsync()` finishes, checked limits & requeued jobs cleanly before excess reconnects, and converted `WaitIfGloballyThrottledCoreAsync()` into a loop honoring mid-wait deadline extensions.
- **[P2-04] Accurate learned-cap tightening inside coalesce windows (`TransferPerformanceEngine.cs`)**: Updated `RecordThrottleSignal()` to check `!_hasLearnedCap || _currentLimit < _effectiveCeiling` so confirmed limits following temporary slowdowns tighten existing higher learned caps (e.g., 8 → 7).
- **[P2-05] Refined concurrency error classification (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Added `ConcurrencyErrorSeverity.ClientResourceExhaustion` (e.g., `TooManyOpenSockets`), reclassified generic FTP `421 Service not available` / idle timeouts and `ConnectionRefused` as `TemporaryCongestion`, and used word-boundary matching to avoid false positives on filenames/ports.
- **[P2-06] Deterministic worker exception harvesting (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Captured all unexpected worker exceptions in `ManagedWorkerPoolSummary.UnexpectedExceptions` and awaited all spawned tasks sequentially so unfinished job collection never gets bypassed.
- **[Tests]** Added all 7 recommended `[Fact]` tests (645 total cases: 608 Core on 3 OSes + 37 Windows).

## [v1.5.2] - 2026-12-14 (All 4 v1.5.1 Review P2 Fixes + Unified Production Managed Worker Pool Across Transfer, Backup & Tests)

### Fixed & Hardened
- **[P2-01] Pre-connect limit re-check for reserved workers (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Added `TryCancelConnectingIfExcess()` and global throttle waits before opening sockets or retrying connects so workers reserved prior to a limit shrink abort cleanly without opening superfluous connections.
- **[P2-02] Unified reconnect error classification & reconnecting-state tracking (`FtpTransferEngine.cs`, `TransferPerformanceEngine.cs`)**: Replaced swallowed `reconnect(ct)` catches in `ExecuteWithRetryAsync` with full auth-fatal, security-rejection, and throttle propagation, plus `MarkWorkerReconnecting()` / `MarkWorkerConnected()` state tracking.
- **[P2-03] Structured connect outcomes preventing retries/replenishment on auth or security errors (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Introduced `WorkerConnectOutcomeKind` and `ConnectWorkerWithRetryStructuredCoreAsync()` so `AuthenticationFailed` and `SecurityRejected` stop retries immediately on attempt 0 and never spawn replacement workers.
- **[P2-04] Separated temporary congestion from confirmed server caps + burst coalescing (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Introduced `ConcurrencyErrorSeverity` (`ConfirmedServerLimit` vs `TemporaryCongestion`) and a 2-second coalesce window in `RecordThrottleSignal()` so transient `ConnectionReset`/`503` glitches do not poison the 30-minute site cap cache and simultaneous multi-worker waves step down only once.
- **[Architecture & Tests]** Unified `ExecuteJobsAsync`, `BackupExistingRemoteFilesBeforeUploadAsync` (now also supporting safe Auto-Turbo ramp-up on actual backups), and regression tests onto the single production `RunManagedWorkerPoolAsync` engine, adding 5 `[Fact]` tests (638 total cases: 601 Core on 3 OSes + 37 Windows).

## [v1.5.1] - 2026-12-14 (All 5 v1.5.0 Review P2 Fixes: Active-Worker Auto-Turbo Backoff, Unified Immediate Throttle Detection, Learned-Cap Ramp-Up + TTL/Menu Reset, Pre-Transfer Cancel Recovery, Upgrade Compatibility & README Refresh)

### Fixed & Hardened
- **[P2-01] Active-worker-based Auto-Turbo retirement (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**: Replaced worker-index retirement with atomic active-worker tracking (`TryRetireIfExcessWorker`, `TryBeginWorkerConnect`, `ComputeWorkersToSpawn`) so failed early connects never cause healthy workers to retire down to 0 or leave orphaned jobs.
- **[P2-02] Unified immediate throttle/connection-limit detection (`FtpTransferEngine.cs`)**: Updated `ConnectWorkerWithRetryCoreAsync`, `ExecuteWithRetryAsync` (including final retry attempts for 421/429/503), and `BackupExistingRemoteFilesBeforeUploadAsync` so real server limits trigger immediate backoff while plain transient timeouts do not falsely lower caps.
- **[P2-03] Learned-cap ramp-up up to ceiling + 30-minute TTL + GUI reset menu (`TransferPerformanceEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Allowed Auto-Turbo to ramp from 5 up to learned caps (e.g., 12) without ever exceeding them, added TTL expiry for recovery re-evaluation, and exposed **Reset Auto-Turbo Learned Caps** in the Command menu on all 3 OSes.
- **[P2-04] Full cancellation recovery during PreScan & PreCreate (`FtpTransferEngine.cs`)**: Added `BuildPreTransferCanceledResult()` across `UploadPathsAsync`, `ExecutePreparedJobsAsync`, `RetryFailedItemsAsync`, and `ExecuteJobsAsync` so canceling during upfront scan/mkdir returns all pending jobs in `CanceledItems` without deleting backups or already-created folders.
- **[P2-05] Upgrade-safe settings migration (`AppSettings.cs`)**: Bumped `CurrentSettingsVersion` to `4` and added `DeserializeWithMigration()` so upgrades from v1.4.x preserve existing users' manual `DefaultWorkers` (`EnableAutoTurboConcurrency = false`), while fresh installs default to Auto-Turbo ON.
- **[Docs]** Updated GitHub top `README.md` and `README.en.md` to showcase v1.5.1 capabilities.
- **[Tests]** Added 6 `[Fact]` tests including a real multi-worker pool integration test (633 total cases: 596 Core on 3 OSes + 37 Windows).

## [v1.5.0] - 2026-12-14 (High-Speed Safe Upload Architecture: Auto-Turbo Adaptive Concurrency, Batch Parent Listing Cache & Upfront Folder Pre-Creation, 32-Worker S3/WebDAV Support & 11+ Concurrency Warnings)

### Added & Performance (Zero Compromise on File Integrity & Atomic Safety)
- **⚡ Auto-Turbo (Adaptive Parallel) Mode (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`, `AppSettings.cs`, `MainForm.cs`, `MainWindow.cs`)**:
  - Starts safely at 5 workers and ramps up automatically on consecutive successes toward the protocol ceiling (**16** for FTP/FTPS/SFTP, **32** for Amazon S3 / WebDAV).
  - On the first `421` / `429` / `503` / `MaxStartups` or connection refusal, immediately learns and caches the per-site safe maximum (`LearnedSiteConcurrencyCache`) and retires excess workers cleanly after completing in-flight files.
- **Protocol-Aware Concurrency Limits & 11+ Confirmation Warning (`TransferConcurrencyPolicy`, `MainForm.cs`, `MainWindow.cs`)**:
  - Keeps default workers at **5**, maintains max **16** for FTP/FTPS/SFTP, raises max to **32** for Amazon S3 / WebDAV, and warns users whenever manually setting **11+** workers.
- **Batch Parent Directory Cache & Upfront Missing Folder Pre-Creation (`UploadBatchOptimizationContext`, `FtpTransferEngine.cs`)**:
  - Pre-scans unique parent directories shallow-to-deep once per upload batch and pre-creates missing directories upfront so workers avoid redundant `MLST`/`LIST`/`SIZE` and `createRemoteDir` round-trips (with instant cache invalidation fallback if a folder disappears mid-batch).
  - **100% Integrity Preserved**: Existing files, directory conflicts, symlinks, case-collisions, and unverified dotfiles are never skipped from live verification, and commit-time `BeforeCommitSwapAsync` / `CheckMainExistsAsync`, pre-upload backups, and recovery journals remain strictly enforced.
- **[Tests]** Added 6 `[Fact]` tests covering protocol limits, Auto-Turbo ramp-up & throttle learning, per-site cap cache, batch parent-cache safety guards, upfront mkdir & invalidation, and UI summary badges (627 total cases: 590 Core on 3 OSes + 37 Windows).

## [v1.4.5] - 2026-12-14 (All 3 v1.4.4 Review P2 Fixes + 2 P3 Improvements: Unified 6-State FTP Response Policy, ProFTPD Empty-Dir Consistency Across Connect/Browse, Resilient Read-Only Connect & 3-OS Failure Details)

### Fixed & Hardened
- **[P2-01] Unified 6-state FTP listing/path response policy (`FtpTransferEngine.cs`)**: Added `FtpListingResponseCategory` and `ClassifyFtpListingResponse()` so `550 Permission denied`, `550 Failed to open directory`, `501 Option -a not supported`, and ambiguous `cannot be listed` are never misclassified as `PathNotFound`. Upgraded `CheckRemoteDirectoryExistsStrictlyFtpCoreAsync()` to verify missing ancestors via upper directory listings rather than blindly returning `NotFound`.
- **[P2-02] Unified ProFTPD empty-directory (`450 No files found`) handling across Connect, Browse, and Recursive CHMOD (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**: Added `ValidateAndFinalizeFtpListingOutcomeAsync()` verifying `DirectoryExists` before accepting `450` empty directory listings, while preserving errors for non-existent paths and permission denials.
- **[P2-03] Prevented Core/GUI connection-state mismatch on Read-Only recovery check failures (`FtpTransferEngine.cs`)**: Added `EvaluateReadOnlyConnectRecoveryDeferralAsync()` and `LastConnectRecoveryCheckState` so journal read failures during Read-Only connect never skip KeepAlive or leave inconsistent connection state.
- **[P3 Polish]** Added `LocalPath` and a dedicated Copy button (`ShowTransferFailureDetailDialogAsync`) to macOS/Linux failure details for 3-OS parity, and preserved manually dragged column widths on Windows `_lvFailed` (`MainForm.cs`, `PaneItems.cs`, `DesktopDialogs.cs`, `MainWindow.cs`).
- **[Tests]** Added 4 `[Fact]` tests covering 6-state FTP classification, strict directory existence checks, ProFTPD empty-dir listing finalization, and Read-Only connect recovery failure resilience (621 total cases: 584 Core on 3 OSes + 37 Windows).

## [v1.4.4] - 2026-12-14 (Fixed New File / New Folder Upload Failures on ProFTPD & Parallel Uploads + Auto-Sized Failed Transfer List with Full-Detail View)

### Fixed & Improved
- **Fixed New File & New Folder Uploads (`FtpTransferEngine.cs`)**:
  - Recognized unambiguous ProFTPD/Plesk `450 No files found` / `450 ... No such file or directory` listing responses while strictly rejecting permission errors and transient `450 Temporarily unavailable` responses.
  - Allowed protocol rejections from `GetObjectInfo` / `FileExists` on non-existent parent directories to fall through to authoritative parent-directory listing verification instead of aborting immediately as `Unknown`.
  - Handled concurrent parallel folder-creation races by re-verifying once when the parent entry is confirmed as a real directory (preserving full symlink and file-conflict protection).
- **Improved Failed List Readability (`MainForm.cs`, `MainWindow.cs`, `ServerProtectionPolicy.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Added automatic DPI-aware column sizing (`AdjustFailedListColumns` / `ComputeFailedListColumnWidths`) on Windows and proportional headers on macOS/Linux so remote paths and error messages display cleanly without manual header dragging.
  - Added full-text row tooltips and double-click failure detail dialogs (with Copy button).
- **[Tests]** Added 4 `[Fact]` tests covering ProFTPD 450 classification, new/empty folder existence checks, concurrent mkdir races vs symlink safety, and failed-list column auto-sizing (617 total cases: 580 Core on 3 OSes + 37 Windows).

## [v1.4.3] - 2026-12-14 (All 3 v1.4.2 Review P2 Fixes: Fully Async Recovery Checks Across Connect & Dialogs, Mathematical WCAG >= 4.5:1 Contrast for All 24-bit Colors & Unified 100–600 Bottom-Log Height Bounds)

### Fixed & Hardened
- **[P2-01] Eliminated all remaining synchronous recovery-journal reads on GUI threads (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`)**: Added `GetPendingRecoveryEntriesAsync()`, reused a single awaited `RefreshPendingRecoveryBadgeAsync()` result for both the badge and post-connect prompt (preventing unhandled exceptions on macOS/Linux), and converted recovery dialog initial load and reloads to async on all 3 OSes.
- **[P2-02] Guaranteed WCAG >= 4.5:1 contrast across all 24-bit accent colors (`ServerProtectionPolicy.cs`, `MainForm.cs`, `DesktopDialogs.cs`)**: Extended `SelectReadableForegroundHex()` with pure black (`#000000`) fallback for mid-tone backgrounds (`#777777`, `#7B7B7B`, `#808080`) and applied the computed foreground to both strict confirmation headers and primary confirm buttons.
- **[P2-03] Unified `BottomPanelHeight` bounds (100–600) across load, save, collapse, and restore (`AppSettings.cs`, `MainForm.cs`, `MainWindow.cs`)**: Added `AppSettings.NormalizeBottomPanelHeight()` and `_suppressBottomSplitterTracking` so user preferences (e.g. `550`) are preserved across restarts independently of temporary viewport clamping.
- **[Tests]** Added 3 `[Fact]` tests including an exhaustive 256-level grayscale + mid-tone WCAG sweep (613 total cases: 576 Core on 3 OSes + 37 Windows).

## [v1.4.2] - 2026-12-14 (All 4 v1.4.1 Review P2 Fixes: Strict Unsaved-State Tracking, Async Non-Blocking Recovery Badge, Windows Bottom-Log Height Restoration & High-Contrast Fixed-Action Session Strip)

### Fixed & Hardened
- **[P2-01] Preserved unsaved protection indicator (`*`) on canceled or failed bookmark saves (`MainForm.cs`, `MainWindow.cs`, `ServerProtectionPolicy.cs`)**: Always marks settings unsaved before persistence and clears `_hasUnsavedSiteProtectionChanges` strictly after `BookmarkManager.UpsertAtomic()` succeeds.
- **[P2-02] Async non-blocking pending recovery badge with distinct failure status (`FtpTransferEngine.cs`, `ServerProtectionPolicy.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Added `CheckPendingRecoveryBadgeAsync()` and `PendingRecoveryBadgeState` (`Unknown`/`Loaded`/`Failed`) so normal navigation and theme updates never block the GUI thread on cross-process recovery journal locks, surfacing `⚠ Recovery Status Unavailable` distinctly from zero pending items.
- **[P2-03] Restored saved bottom log height on Windows & DPI-scaled collapsed header (`MainForm.cs`, `ServerProtectionPolicy.cs`)**: Added `ComputeRestoredBottomSplitterDistance()` and `ComputeCollapsedBottomHeaderHeight()`, restoring `BottomPanelHeight` on startup (instead of fixed 0.64 ratio) and scaling collapsed header height cleanly at 125%–200% DPI.
- **[P2-04] Overflow-safe session strip & WCAG-guaranteed text contrast (`MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`, `ServerProtectionPolicy.cs`)**: Rebuilt the session strip using a 3-column `TableLayoutPanel` (WinForms) and `DockPanel` (Avalonia) with ellipsized text + full tooltips so the Pending Recovery button is never pushed off-screen; confined custom accent colors to stripes/dots while using theme foreground text and `SelectReadableForegroundHex()` (>= 4.5:1 WCAG contrast) for strict confirmation banners.
- **[Tests]** Added all 6 recommended `[Fact]` tests (610 total cases: 573 Core on 3 OSes + 37 Windows).

## [v1.4.1] - 2026-12-14 (v1.4.0 Deep Audit Polish — 6 Fixes Across Resource Cleanup, Flyout Localization/Locking, Live Status Sync, Collapsible Log Resize & Dark Mode Dialog Polish)

### Fixed & Polished
- **[P1-01] Removed unparented legacy WinForms bookmark buttons & themed Manage menu (`MainForm.cs`)**: Removed orphaned `_btnDeleteBookmark`, `_btnImportIni`, and `_btnExportIni` controls and applied `ThemeColorTable` plus immediate v1.4.0 label/badge restyling inside `ApplyTheme()`.
- **[P1-02] Synced Avalonia `Manage ▾` flyout language & enabled states (`MainWindow.cs`)**: Promoted `_miBmManageDelete`, `_miBmManageImport`, and `_miBmManageExport` to fields, re-translating them in `ApplyLocalizedTexts()` and locking Delete/Import while connected or busy.
- **[P1-03] Live UI synchronization after protocol, archive, and recovery changes (`MainForm.cs`, `MainWindow.cs`)**: Refreshed security flags on protocol switches, refreshed the compact transfer summary after Avalonia remote archive changes, and updated/disabled the session-strip pending recovery button after dialog completion and during busy operations.
- **[P2-01] Collapsible bottom log resize stability & live height persistence (`MainForm.cs`, `MainWindow.cs`)**: Locked `_mainSplit.FixedPanel = FixedPanel.Panel2` while collapsed in WinForms and captured live `RowDefinitions[2].ActualHeight` on Avalonia window close.
- **[P2-02] 4-Tab Site Protection dialog Dark Mode polish & 1-click workspace buttons (`MainForm.cs`, `DesktopDialogs.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Styled WinForms ComboBoxes for Dark Mode and added `Add Current Local Folder` and `Use Current Remote Path` helper buttons on all 3 OSes.
- **[Tests]** Added 3 `[Fact]` tests covering manifest relative-path mismatch, `UpsertAtomic` workspace root isolation persistence, and transfer summary edge cases (604 total cases: 567 Core on 3 OSes + 37 Windows).

## [v1.4.0] - 2026-12-14 (3-OS Desktop UI/UX Redesign + All 3 v1.3.3 Review P2 Fixes)

### UI/UX Improvements (Windows WinForms & macOS/Linux Avalonia UI — 100% Feature Parity Preserved)
- **Organized Bookmark & Connection Bars**: Grouped Delete / INI Import / INI Export into a compact `Manage ▾` menu while keeping search, selection, Save, and Site Env/Protection always visible; separated Connection Bar with live security indicators (disabled cert check, plaintext HTTP, SSH key).
- **Active Session & Protection Strip**: Dedicated compact bar shown only while connected, displaying live session bookmark/environment/host/protocol/protection/backup-required state, current remote path, and instant Pending Recovery button.
- **Streamlined Transfer Toolbar & Collapsible Transfer Settings**: Kept Upload / Download / Preview / Cancel front and center while grouping detailed options (filters, workers, skip-same-size, backup dir, remote archive) into a toggleable panel with persisted expand/collapse state and an always-visible clickable summary that warns on backup-required conflicts.
- **View/Compare Bar & Compact Diff Summary**: Placed Diff / Filter / Sync Browse / Show Hidden / Legend toggle right above the dual panes with a 1-line compact diff summary (including estimated case-mode warnings) and expandable full legend.
- **Unified 2-Row Dual-Pane Toolbars**: Symmetrical Path row (Up + full-width Path + Folder action + Refresh) and Search/Selection row (Search + Clear + Select All + Clear Selection) on both Local and Remote panes.
- **Collapsible Bottom Log & Failed Alert Badge**: Collapsible Log/Failed tabs with persisted state/height while keeping progress bar, status text, and red Failed count badge always visible.
- **4-Tab Site Env & Protection Dialog**: Grouped into `A. Environment & Color`, `B. Server Protection`, `C. Workspace Limits` (folder picker add/remove list), and `D. Compare & Browsing` (Amazon S3 case-sensitive lock), with explicit `Apply to Form (Unsaved)` vs `Apply & Save Bookmark` actions and `*` unsaved indicator.

### Fixed & Hardened (All 3 v1.3.3 Review P2 Items)
- **[P2-01] Manifest Entry Mismatch Detection (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`)**: Added `BackupReconciliationStatus.ManifestMismatch` and `MismatchedManifestEntryCount` so fallback to an intact in-memory file never masks a mismatched disk `manifest.json` as `Verified`.
- **[P2-02] Independent Protected Workspace Roots (`BookmarkManager.cs`, `FfftpIniMigrator.cs`, `ServerProtectionPolicy.cs`, `MainForm.cs`, `MainWindow.cs`)**: Added `WorkspaceRootsExplicitlyConfigured` one-time migration so subsequent edits to initial Local/Remote folders never alter protected boundaries.
- **[P2-03] Enforced Case-Sensitive Diff on Amazon S3 (`DirectoryDiffEngine.cs`, `MainForm.cs`, `DesktopDialogs.cs`, `MainWindow.cs`)**: Prioritized S3 case sensitivity ahead of per-bookmark overrides and locked the UI option for S3 bookmarks.
- **[Tests]** Added 5 `[Fact]` tests covering all 3 P2 fixes, transfer settings summary warnings, and v1.4.0 UI layout settings compatibility (601 total cases: 564 Core on 3 OSes + 37 Windows).

## [v1.3.3] - 2026-12-14 (All 3 v1.3.2 Review P2 Fixes: Manifest Entry-Omission Detection, Distinct Unset vs Explicit `/` Remote Workspace Root & Per-Bookmark Case-Sensitivity Rules with Estimated Badge)

### Fixed & Hardened
- **[P2-01] Separated backup file integrity from manifest entry completeness (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Added `BackupReconciliationStatus.ManifestIncomplete` and `UploadBackupSummary.MissingManifestEntryCount` (persisted in `transfer_result.json`) so omitted manifest entries are never reported as `Verified` even when physical backup files are intact.
- **[P2-02] Distinguished unset remote workspace root from explicit `/` root permission (`BookmarkManager.cs`, `ServerProtectionPolicy.cs`, `FfftpIniMigrator.cs`, `MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`)**: Added dedicated `FtpBookmark.RemoteWorkspaceRoot` (blank = unset, `"/"` = explicit root allowed) separate from `InitialRemoteDir`, with INI round-trip support (`FTPDX_RemoteWorkspaceRoot`) and fail-closed Warn/Block enforcement.
- **[P2-03] Per-bookmark filename case-sensitivity mode & estimated indicator (`DirectoryDiffEngine.cs`, `BookmarkManager.cs`, `ServerProtectionPolicy.cs`, `FfftpIniMigrator.cs`, `MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`)**: Added `FilenameCaseSensitivityMode` (`Auto` / `CaseSensitive` / `CaseInsensitive`) to bookmarks, settings dialogs, and INI migration (`FTPDX_FilenameCaseSensitivity`), plus `ResolveCaseSensitivityDetailed()` displaying `(Estimated)` in the diff legend whenever auto-inferred.
- **[Tests]** Added 4 `[Fact]` tests covering missing valid manifest entries, unset vs explicit `/` remote workspace root, INI round-trip preservation, and per-bookmark case-sensitivity overrides (596 total cases: 559 Core on 3 OSes + 37 Windows).

## [v1.3.2] - 2026-12-14 (All v1.3.1 Review Fixes — 2 P1 + 4 P2 Resolved: Unified Retry Destinations, Read-Only Recovery Enforcement, Fail-Closed Workspace Guard, Server-Aware Case-Sensitive Diff & Strict Backup Anomaly Reporting)

### Fixed & Hardened
- **[P1-01] Unified retry upload confirmation & protection with actual failed-job remote destinations (`ServerProtectionPolicy.cs`, `FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`)**: Extracted actual remote destination directories from failed jobs (including multi-folder retries) and validated all of them across UI confirmation, `UploadTransferPlanGuard.ExpectedRemoteDestinations`, multi-remote `ValidateWorkspacePaths`, and `RetryFailedItemsAsync`.
- **[P1-02] Enforced Read-Only mode uniformly across auto-recovery and manual recovery (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`)**: Bound `activeBookmark` protection inside `ConnectAsync` before auto-recovery, deferred server-mutating auto-recovery in Read-Only mode while safely preserving journals, enforced `ReadOnlyServerBlockedException` on all 5 mutating manual recovery APIs, and disabled mutating recovery UI buttons in Read-Only mode.
- **[P2-01] Made empty workspace roots fail-closed (`ServerProtectionPolicy.cs`, `BookmarkManager.cs`, `MainForm.cs`, `DesktopDialogs.cs`)**: Blocked/warned in Core when `LocalWorkspaceMode` is `Block`/`Warn` with no configured workspace roots and prevented saving incomplete rules in the settings dialog.
- **[P2-02] Server-aware case-sensitive diff comparison (`DirectoryDiffEngine.cs`, `RemoteStorageClients.cs`, `FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`)**: Added `DirectoryDiffEngine.ResolveCaseSensitivity()` so S3, SFTP, WebDAV, and Linux/unknown FTP servers compare case-sensitively instead of falsely marking `Index.php` and `index.php` as matching.
- **[P2-03 / P2-04] Strict backup manifest and file-integrity anomaly detection (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Added `BackupReconciliationStatus.ManifestMissing` and `BackupIntegrityFailed` plus `UploadBackupSummary.CorruptedOrMissingCount`, flagged partial corrupt manifest entries as `ManifestReadFailed`, distinguished missing manifests when backups exist from new-files-only uploads, and surfaced backup file anomalies clearly in UI and `transfer_result.json`.
- **[Tests]** Added all 8 recommended `[Fact]` tests (592 total cases: 555 Core on 3 OSes + 37 Windows).

## [v1.3.1] - 2026-12-14 (Deep Audit Hardening — 12 P1/P2 Fixes Across Select-All Sync, Sync-Browse Init, Multi-Level Symlink Workspace Guard & 3-OS UI Polish)

### Fixed & Hardened
- **[P1-01] Fixed Select-All / Clear-Selection backing-set synchronization (`MainForm.cs`, `MainWindow.cs`)**: Updated `ToggleSelectAll`, `ClearPaneSelection`, `ToggleSelectAllLocal`, and `ToggleSelectAllRemote` to synchronize `_checkedLocalPaths` / `_checkedRemotePaths`, pruned stale paths on reload, and updated `GetRemoteChmodTargetItems` for filtered selections.
- **[P1-02] Fixed synchronized-browsing root clobbering on connect (`MainForm.cs`, `MainWindow.cs`)**: Added `_suppressSyncToggleEvent` so initial remote directory loading finishes before locking `_syncLocalRoot` / `_syncRemoteRoot` and enabling synchronized browsing.
- **[P1-03] Hardened workspace symlink escape detection & expanded upload validation (`ServerProtectionPolicy.cs`, `FtpTransferEngine.cs`)**: Upgraded `ResolveCanonicalRealPath()` to walk every ancestor segment and validated all expanded `uniqueJobs` inside `UploadPathsAsync()` against workspace block boundaries.
- **[P2 Polish]** Blocked Read-Only D&D early in both UIs, applied `StrictConfirm` to Avalonia preview execution and upload retries on all OSes, added compact active-server tags to normal upload confirm / transfer progress / completion banners, updated Avalonia `ApplyLocalizedTexts` / `SortLocalBy` / `Recalculate*ColumnWidths` (`DisplayTypeLabel`) / `OnWindowClosing`, and prevented stale bookmark protection settings after deletion or manual host edits.
- **[Tests]** Added 4 `[Fact]` tests covering deep ancestor symlink escape blocking, mandatory backup & compact server tags, timezone-normalized diff comparison, and deep synchronized-browsing parent alignment (584 total cases: 547 Core on 3 OSes + 37 Windows).

## [v1.3.0] - 2026-12-14 (7 Major Productivity & Anti-Misupload Features Across Windows, macOS & Linux)

### Added (Shared Core + Windows WinForms / macOS & Linux Avalonia UI)
- **[1. Color-Coded File Diff View]** (`DirectoryDiffEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `PaneItems.cs`): Async non-blocking comparison classifying Local Only, Remote Only, Size Diff, Time Diff, Type Mismatch, Size & Time Match (explicitly noting content equality is unverified), and Incomparable with accessible Light/Dark colors, badges, tooltips, legend bar, 6 diff filters, and hidden-checked counters.
- **[2. Synchronized Browsing]** (`SynchronizedBrowsingHelper.cs`, `MainForm.cs`, `MainWindow.cs`): Bi-directional folder navigation across distinct local/remote root paths without auto-creating missing directories, pausing diff view when out of alignment, with per-bookmark defaults.
- **[3. Local File List Filtering]** (`DirectoryDiffEngine.MatchesNameFilter`, `MainForm.cs`, `MainWindow.cs`): Instant case-insensitive partial, Japanese, and `*`/`?` wildcard filtering with clear button and filtered/total count unified with remote search.
- **[4. Hidden Files Toggle]** (`DirectoryDiffEngine.cs`, `FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`): Toggle visibility of Windows `Hidden` attributes and dot-files (`.htaccess`, `.env`, `.git`) independently from transfer exclusions, showing incomplete-listing server notices and hidden-file counts in transfer preview.
- **[5. Site Environment & Accent Color]** (`ServerProtectionPolicy.cs`, `BookmarkManager.cs`, `FfftpIniMigrator.cs`, `MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`): Per-bookmark environment tags (Production/Staging/Development/Other/Unset) and customizable `#RRGGBB` accent colors rendered from the live session context across connection bar, remote header, window title, preview, and dialogs without ever displaying secrets.
- **[6. Important Server Protection & Anti-Misupload Guards]** (`ServerProtectionPolicy.cs`, `FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`): Normal, Strict Confirmation, and Read-Only levels (Core-enforced `ReadOnlyServerBlockedException` on all write APIs), dedicated strict upload confirmation dialog, mandatory pre-upload backup option, and 9-point `UploadTransferPlanGuard` across all upload pathways.
- **[7. Workspace Folder Association]** (`ServerProtectionHelper.ValidateWorkspacePaths`, `BookmarkManager.cs`, `MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`): Multi-root local workspace and remote root boundary modes (Unrestricted / Warn / Block) with canonical path & symlink resolution preventing prefix traps.
- **[Compatibility & Tests]** Preserved full backward compatibility with legacy v1.2 settings/bookmarks, added INI round-trip persistence for v1.3.0 fields, and added 11 `[Fact]` tests (580 total cases: 543 Core on 3 OSes + 37 Windows).

## [v1.2.15] - 2026-12-14 (All v1.2.14 Review Fixes — P2-01 + P2-02: Explicit Backup Reconciliation Termination States, Cancellable Manifest Lock Wait & Upload-vs-Reconciliation Cancel Separation)

### Fixed & Improved (P2: All 2 Resolved)
- **[P2-01] Distinguished normal completion from retry-cap deferral, manifest read/parse failure, and lock failure (`FtpTransferEngine.cs`)**:
  - Added `BackupReconciliationStatus` (`NotRun`, `Verified`, `DeferredConcurrentUpdate`, `ManifestReadFailed`, `LockFailed`, `Canceled`, `Incomplete`) plus `ReconciliationStatus` and `ReconciliationNote` on `UploadBackupSummary` (also recorded in `transfer_result.json` and surfaced in WinForms/Avalonia UI).
  - Updated `TryReadManifestRawUnderShortLock()` and `ParseManifestEntriesUnlocked()` to distinguish `NotFound`, `LockFailed`, and `ReadFailed`/parse errors, and ensured hitting the 3-pass concurrent-update cap returns `DeferredConcurrentUpdate` without committing stale snapshots.
- **[P2-02] Propagated `CancellationToken` through manifest lock waiting and separated upload completion from post-upload verification cancellation (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Added 50ms cooperative cancellation polling to `ExecuteWithBackupManifestLock()` and added pre-commit `ct.ThrowIfCancellationRequested()` checks after the final manifest read.
  - Added `ApplyPostUploadBackupReconciliationResult()` so canceling post-upload backup reconciliation never retroactively flips a completed `TransferResult.WasCanceled` to `true`, keeping transfer completion and verification cancellation cleanly separated.
- **[Tests]** Added 5 `[Fact]` tests covering continuous concurrent updates hitting the 3-pass retry cap, `ManifestReadFailed` vs `LockFailed` classification, prompt cancellation during manifest lock wait, cancellation right before final commit, and upload-completion vs verification-cancellation separation (569 total cases: 532 Core on 3 OSes + 37 Windows).

## [v1.2.14] - 2026-12-14 (v1.2.13 Review P2-01 Fix: Single-Pass Off-UI-Thread Cancellable Backup Reconciliation, Sub-Millisecond Manifest Lock Hold & Concurrent-Update Delta Re-Check)

### Fixed & Improved (P2: Resolved + Desktop Progress Polish)
- **[P2-01] Eliminated redundant 3x SHA-256 hashing, GUI-thread blocking, and long lock holds during post-transfer backup reconciliation (`FtpTransferEngine.cs`)**:
  - Added `ReconcileBackupSummaryWithLiveFilesAsync()` (offloaded via `Task.Run`) and 256 KB chunked `ComputeFileSha256Cancellable()`, wiring all upload entry points (`UploadPathsAsync`, `ExecutePreparedJobsAsync`, `RetryFailedItemsAsync`) asynchronously off the GUI thread.
  - Added single-pass SHA-256 memoization keyed by `(normalizedPath, length, lastWriteUtcTicks)` so each backup file is hashed **at most once** across manifest sync, memory sync, and final tallying.
  - Minimized cross-process manifest lock hold time to raw `manifest.json` reads only (`<1ms`), running all file SHA-256 verification completely unlocked and performing up to 2 bounded delta re-check passes only if `manifest.json` changes concurrently.
  - Added `onBackupProgress` reporting and cooperative `CancellationToken` cancellation (reporting only verified intact backups on cancel).
- **[Desktop UI Polish]** Fixed swapped `savedCount` / `totalCount` arguments in Avalonia `onBackupProgress` callbacks and wired `onBackupProgress` in `MainWindow.RetryFailedAsync` (`src/FTPDX.Desktop/MainWindow.cs`).
- **[Tests]** Added 5 `[Fact]` tests covering 1x-per-file SHA-256 verification on multi-MB backups, non-blocking execution off a simulated GUI `SynchronizationContext`, prompt mid-verification cancellation, concurrent auto-recovery during unlocked hashing with delta re-verification, and `CancellationToken` enforcement in `IsExistingLocalBackupFileIntact` (564 total cases: 527 Core on 3 OSes + 37 Windows).

## [v1.2.13] - 2026-12-14 (All v1.2.12 Review Fixes — P2-01 + P2-02: UTF-8 Byte-Bounded Directory Sanitization & 3-Way Disk/Memory/Summary Backup Consistency)

### Fixed & Improved (P2: All 2 Resolved)
- **[P2-01] Applied UTF-8 byte & UTF-16 char limits uniformly to directory name sanitization (`FtpTransferEngine.cs`)**: Routed the directory branch of `SanitizeWindowsSegmentWithHash()` through `BuildBoundedDirectoryNameWithSuffix()` (bounded to <= 240 UTF-16 chars and <= 240 UTF-8 bytes), bounded segments exceeding 240 UTF-8 bytes even without invalid characters, and applied the same helper to backup site folder names (`safeSite`).
- **[P2-02] Synchronized on-disk `manifest.json`, in-memory `snapshots`, and final `UploadBackupSummary` counts (`FtpTransferEngine.cs`)**: Added `TryParseBackupSnapshotFromManifestEntry()` and `SyncSnapshotsWithOnDiskManifestForReconcile()` so `WriteBackupManifestStrict()` syncs merged on-disk entries back into `snapshots`, and `ReconcileBackupSummaryWithLiveFiles()` reconciles against the locked on-disk `manifest.json` before reporting `BackedUpCount`, `TotalBytes`, and `ManifestPath`.
- **[Tests]** Added 5 `[Fact]` tests covering long Japanese directory sanitization, downloading into a long Japanese directory, pre-upload backup into a long Japanese directory, post-auto-recovery in-memory `snapshots` sync, and `ReconcileBackupSummaryWithLiveFiles()` count/byte accuracy after auto-recovery (559 total cases: 522 Core on 3 OSes + 37 Windows).

## [v1.2.12] - 2026-12-14 (All v1.2.11 Review Fixes — P2-01 + P2-02 + True 2-Process Integration Test: Unified Locked Read-Merge-Verify Manifest Engine & UTF-8/UTF-16 Bounded Auto-Recovery Filenames)

### Fixed & Improved (P2: All 2 Resolved)
- **[P2-01] Unified normal backup and auto-recovery `manifest.json` updates under a single read-merge-write-verify engine (`FtpTransferEngine.cs`)**: Added `MutateBackupManifestLockedStrict()` and refactored both `WriteBackupManifestStrict()` and `UpdateBackupManifestAfterAutoRecoveryStrict()` to read the latest on-disk manifest inside `ExecuteWithBackupManifestLock()`, merge updates without clobbering concurrent or auto-recovered entries, atomically replace, and re-read verify inside the lock.
- **[P2-02] Bounded auto-recovery and alternate-version filenames by both UTF-16 char count and UTF-8 byte length (`FtpTransferEngine.cs`)**: Added surrogate-safe `TruncateStringToUtf16AndUtf8Limits()` inside `BuildBoundedFileNameWithSuffix()` (and directory/prefix helpers) with an 8-hex hash suffix on truncation, and routed both `.recovered_*` and `.different_version_*` paths in `TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync()` through it so 240-byte ASCII and multi-byte Japanese filenames never trigger `ENAMETOOLONG`.
- **[Tests]** Added 6 `[Fact]` tests covering mixed concurrent normal + auto-recovery manifest updates, a true independent 2-OS-process (`dotnet vstest`, distinct PIDs) concurrent manifest integration test, 240-byte ASCII auto-recovery, 239-byte Japanese UTF-8 auto-recovery, and long-filename alternate-version preservation (554 total cases: 517 Core on 3 OSes + 37 Windows).

## [v1.2.11] - 2026-12-13 (All v1.2.10 Review Fixes — P2-01 + P2-02: Unified Cross-Process Manifest Locking & Unlimited-Depth Fail-Closed Legacy Snapshot Resolution)

### Fixed & Improved (P2: All 2 Resolved)
- **[P2-01] Added unified cross-process and cross-thread manifest-level locking (`FtpTransferEngine.cs`)**: Introduced `BuildBackupManifestLockIdentity()` and `ExecuteWithBackupManifestLock()` backed by `PlatformServices.CrossProcessLock` (Named Mutex on Windows, `flock` on macOS/Linux) and wrapped the entire read-validate-merge-atomic-replace-verify sequence in `UpdateBackupManifestAfterAutoRecoveryStrict()` as well as `WriteBackupManifestStrict()`, preventing lost updates under concurrent/multi-process recovery.
- **[P2-02] Removed the 16-level ancestor cap and eliminated speculative manifest creation for legacy entries (`FtpTransferEngine.cs`)**: Updated `ResolveBackupManifestLocationForRecovery()` to traverse all ancestors up to the filesystem root with cycle detection, accept only a uniquely identified authentic existing FTPDX `manifest.json` when journal snapshot coordinates are absent, and fail closed (preserving server `OldRemotePath` under `ManualReviewRequired`) if ownership cannot be definitively established.
- **[Tests]** Added 4 `[Fact]` tests covering 8-way concurrent same-snapshot manifest updates, cross-process lock wait & timeout fail-closed behavior, 22-level deep legacy backup recovery alongside a decoy user PWA `manifest.json`, and fail-closed protection when no authentic snapshot manifest exists (548 total cases: 511 Core on 3 OSes + 37 Windows).

## [v1.2.10] - 2026-12-13 (All v1.2.9 Review Fixes — P1-01 + P2-01 + Comprehensive Recovery Matrix Tests: SchemaVersion 6 Conservative Migration for V1..V5 Including v1.2.8-Migrated V5, Authoritative Snapshot/Manifest Persistence & User PWA manifest.json Separation)

### Security & Critical Fixes (P1)
- **[P1-01] Applied conservative backup protection uniformly across all legacy journals including v1.2.8-migrated SchemaVersion 5 entries (`UploadRecoveryJournal.cs`)**: Added frozen `UploadJournalEntryV5` DTO and bumped the journal to **SchemaVersion 6**. Every legacy conversion (`Array`, `V2_076`, `V2_077`, `V3`, `V4`, `V5`) now maps only `PathOperationLock` to `NotRequired` and verified path+SHA-256 entries to `Required`, upgrading any ambiguous upload entry (including v1.2.8-migrated `V5.NotRequired`) to `LocalBackupRequirement.Unknown` so server old versions remain protected.

### Fixed & Improved (P2)
- **[P2-01] Eliminated filename-based guessing for backup `manifest.json` and validated snapshot ownership (`UploadRecoveryJournal.cs`, `FtpTransferEngine.cs`)**: Added `LocalBackupSnapshotDir` and `LocalBackupManifestPath` to `UploadJournalEntry` (SchemaVersion 6) and wired `GetCurrentLocalBackupSnapshotLocation` from `UploadBackupSummary`. Added `IsAuthenticFtpdxBackupManifestObject()` checking `schemaVersion`, `filesSubdirectory`, `entries`, `host`, `port`, `user`, and `encryption` so user website PWA `manifest.json` files inside `files/` and manifests belonging to other hosts/snapshots are never confused with or overwritten as backup management manifests.
- **[Tests]** Added 6 `[Fact]` tests covering v1.2.8-migrated V5->V6 protection, V1..V5 systematic migration parity, user PWA `manifest.json` separation (both explicit & fallback paths), foreign-host manifest rejection, crash-between-manifest-and-journal idempotency, and multi-file recovery within one snapshot (544 total cases: 507 Core on 3 OSes + 37 Windows).

## [v1.2.9] - 2026-12-13 (All v1.2.8 Review Fixes — P1-01 + P2-01 + P2-02: Conservative V3->V4->V5 Staged Migration, End-to-End Structured Metadata Probe Propagation & Strict Auto-Recovery manifest.json Synchronization)

### Security & Critical Fixes (P1)
- **[P1-01] Preserved backup protection across staged `v3 -> v4 -> v5` journal migrations (`UploadRecoveryJournal.cs`)**: Updated `ConvertV4ToCurrent()` so only `PathOperationLock` maps to `NotRequired`; upload entries with `LocalBackupRequired == false` in SchemaVersion 4 (which could have been migrated from SchemaVersion 3 by v1.2.7) now conservatively map to `LocalBackupRequirement.Unknown`, preventing automatic deletion of server old versions.

### Fixed & Improved (P2)
- **[P2-01] Eliminated transient-error loss across lower-level SIZE/LIST and HASH/XSHA256 metadata probes (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**: Added `FtpTransferEngine.ProbeFileSizeWithListFallbackCoreAsync()`, `IRemoteStorageClient.ProbeFileSizeWithListFallbackAsync()`, and `FtpRemoteStorageClient.ProbeFtpSha256CoreAsync()` so `TransientError` from any probe step is never masked by a subsequent `502` (`Unsupported`) reply or swallowed catch block.
- **[P2-02] Synchronized `manifest.json` atomically after auto-recovery PC backup restoration (`FtpTransferEngine.cs`)**: Added `ResolveBackupManifestLocationForRecovery()` and `UpdateBackupManifestAfterAutoRecoveryStrict()` inside `TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync()`, updating `relativeBackupPath`, `originalSize`, `sha256`, and `recoveredByAutoRecovery` while preserving sibling entries — and failing closed (preserving server `OldRemotePath` under `ManualReviewRequired`) if manifest update or verification fails.
- **[Tests]** Added 6 `[Fact]` tests covering `v3->v4->v5` staged migration, SIZE/LIST transient propagation, HASH/XSHA256 transient propagation & caching, manifest synchronization, manifest-failure old-file protection, and fallback status consistency (538 total cases: 501 Core on 3 OSes + 37 Windows).

## [v1.2.8] - 2026-12-13 (All v1.2.7 Review Fixes — P1-01, P1-02, P2-01, P2-02 + Real-Function Auto-Recovery Tests: 3-State Backup Requirement & SchemaVersion 5, 3-State Backup Recovery Outcome, New-Upload Backup Separation, 4-State Metadata Probe & Explicit Warning)

### Security & Critical Fixes (P1: All 2 Resolved)
- **[P1-01] Preserved backup protection across legacy journal migrations (`UploadRecoveryJournal.cs`, `FtpTransferEngine.cs`)**: Introduced 3-state `LocalBackupRequirement` (`Unknown` / `NotRequired` / `Required`) and upgraded the journal to **SchemaVersion 5** (freezing `UploadJournalEntryV4`). Entries migrated from SchemaVersion <= 3 or legacy arrays now default to `Unknown`, preventing automatic deletion of server `OldRemotePath` and escalating safely to `ManualReviewRequired`.
- **[P1-02] Separated SHA-256 mismatch alternate-version preservation from verified original recovery (`FtpTransferEngine.cs`)**: Added 3-state `LocalBackupRecoveryStatus` (`MatchedOriginal` / `PreservedDifferentVersion` / `Failed`). When `TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync()` downloads a file whose SHA-256 or size differs from the recorded original, it preserves the file under `.different_version_*` WITHOUT overwriting `entry.LocalBackupSha256`, returns `PreservedDifferentVersion`, and keeps server `OldRemotePath` protected under `ManualReviewRequired`.

### Fixed & Improved (P2: All 2 Resolved + Tests)
- **[P2-01] Separated backup feature toggle from existing-file backup requirement (`FtpTransferEngine.cs`)**: Brand-new uploads now persist `LocalBackupRequirement.NotRequired` even when PC backup is enabled, allowing post-swap crash auto-recovery to complete cleanly without false `ManualReviewRequired`.
- **[P2-02] Distinguished permanent metadata `Unsupported` from `TransientError` and `Unknown` (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`, `MainForm.cs`, `DesktopDialogs.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Added 4-state `RemoteMetadataProbeStatus` and `RemoteOverwriteMetadataSnapshot`, displayed an explicit warning (`overwrite.no_metadata_warn`) in both WinForms and Avalonia overwrite dialogs on permanently metadata-unsupported servers, and ensured transient/unknown probe failures never relax overwrite verification.
- **[Tests]** Made external `lang/*.json` discovery mandatory in the 516-key dictionary test and added 5 `[Fact]` tests covering legacy `Unknown` protection, direct integration testing of `TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync` (match / mismatch / failure), new-upload crash auto-recovery, 4-state metadata probe classification & matching, and SchemaVersion 4->5 migration (532 total cases: 495 Core on 3 OSes + 37 Windows).

## [v1.2.7] - 2026-12-13 (All v1.2.6 Review Fixes — P1-01 + P2-01 + Full 515-Key Dictionary Regression Test: Crash Auto-Recovery PC Backup Integrity & SchemaVersion 4 Migration, Metadata-Restricted Server Overwrite Compatibility)

### Security & Critical Fixes (P1)
- **[P1-01] Extended PC backup integrity verification and old-file protection to post-crash auto-recovery (`UploadRecoveryJournal.cs`, `FtpTransferEngine.cs`)**: Upgraded the persistent recovery journal to **SchemaVersion 4** (`LocalBackupRequired`, `LocalBackupPath`, `LocalBackupSha256`, `LocalBackupSize`) with frozen `UploadJournalEntryV3` lossless migration, synced backup metadata at every upload state transition, and enforced `IsJournalLocalBackupIntact()` + server-old recovery (`TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync`) + pre-delete guard in `RecoverSinglePendingUploadCoreAsync` so server old versions are never deleted without an intact local backup.

### Fixed & Improved (P2 & Tests)
- **[P2-01] Preserved overwrite compatibility on legacy/restricted servers lacking SIZE/MDTM/SHA-256 metadata (`FtpTransferEngine.cs`)**: Added `LIST`-based size fallback in `ReadLiveOverwriteMetadataAsync`, allowed explicit same-attempt `OverwriteOnce` confirmation to proceed when a server exposes no metadata (while keeping retries and metadata changes strictly re-confirmed), and distinguished unreadable-metadata vs continuous-update error messages.
- **[Tests]** Expanded `LocalizationManager_BuiltInJaAndEnDictionaries_HaveIdenticalKeysAndMatchingPlaceholderCounts` to validate all 515 built-in and JSON keys (key parity, placeholder index parity, non-empty values, and `string.Format` safety), and added 4 `[Fact]` tests covering SchemaVersion 3->4 migration, auto-recovery backup protection & recovery, journal metadata persistence, and metadata-unavailable server overwrite compatibility (527 total cases: 490 Core on 3 OSes + 37 Windows).

## [v1.2.6] - 2026-12-13 (All 3 P1 + All 6 P2 v1.2.5 Review Fixes: Post-Swap Prefix Verification & Concurrent-Edit Protection, Live Re-Check After Overwrite Prompt, SHA-256 Retry Approval Binding, Safe Negative-Code Handling, Two-Stage Overwrite Default, S3 Copy Size Check, Server-Archive PC Backup Recovery, Avalonia Progress Arg Order Fix & Post-Publish Cancel Clarity)

### Security & Critical Fixes (P1: All 3 Resolved)
- **[P1-01] Stopped renaming or deleting concurrent writes (`D`) published right after swap (`FtpTransferEngine.cs`)**: Added `VerifyRemoteFileMatchesLocalPrefixAsync()`. Only a confirmed truncated prefix (`0 < publishedSize < expectedLocalSize` matching local source bytes) is quarantined and rolled back; larger or non-matching files (`D`) and `oldRemote` (`A`) are both preserved under `ManualReviewRequired`.
- **[P1-02] Re-verified remote version immediately after single overwrite approval and before swap (`FtpTransferEngine.cs`)**: Re-checked remote size/mtime/SHA-256 right after `OverwriteOnce` inside `ConfirmOverwriteIfExistsAsync` (re-prompting if updated while the dialog was open) and added `VerifyApprovedExistingVersionStillMatchesAsync` to `RunPreSwapApprovalAndVerifyMainAsync`.
- **[P1-03] Prevented automatic retries from reusing `OverwriteOnce` on same-second same-size edits or missing-mtime servers (`FtpTransferEngine.cs`)**: Upgraded `DoesSingleOverwriteApprovalStillMatch()` to require matching server SHA-256 on retries (`isRetryAttempt == true`) and detect content changes via SHA-256 whenever available.

### Fixed & Improved (P2: All 6 Resolved)
- **[P2-01] Preserved valid published files and replaced directories when post-swap verification returns `< 0` (`FtpTransferEngine.cs`)**: Separated lookup failures (`-1`/`-2`) from size mismatches so neither `remotePath` nor `oldRemote` is renamed or deleted.
- **[P2-02] Preferred 2-stage staging for existing-file overwrites and removed confirmed truncated new files (`FtpTransferEngine.cs`)**: Added `PreferTwoStageOverwriteStaging = !connInfo.Encryption.IsS3()` so overwrites retain rollback capability even without backups, and removed confirmed truncated new files on direct swap.
- **[P2-03] Verified `VerifiedDestinationSize` on S3 copy-succeeded/delete-failed exceptions (`FtpTransferEngine.cs`)**: Prevented truncated S3 copies from returning `Completed` when source temp cleanup fails.
- **[P2-04] Re-fetched missing PC backups from archived `oldRemote` even when server-side archiving is also enabled (`FtpTransferEngine.cs`)**.
- **[P2-05] Fixed swapped progress callback parameters in Avalonia (`MainWindow.cs`, `FtpTransferEngine.cs`)**: Aligned `OnTransferProgress` with `(completed, skipped, failed, total, bytes)` via shared `ComputeTransferProgressMetrics()`.
- **[P2-06] Distinguished post-publish verification cancellation from pre-publish incomplete cancellation (`FtpTransferEngine.cs`)**: Persisted `Swapped` right after rename and reported `CommitStateUnknown` ("already published; verification canceled") instead of generic incomplete.
- **[Tests]** Added 10 `[Fact]` tests in `PlatformServicesTests.cs` covering all 9 fixes and JA/EN dictionary consistency (523 total cases: 486 Core on 3 OSes + 37 Windows).

## [v1.2.5] - 2026-12-13 (All 3 P1 + All 5 P2 v1.2.4 Review Fixes: Pre-Direct & Post-Hash Concurrent Write Protection, Version-Bound Single Overwrite Approval, Post-Swap Published Size Verification, Pre-Delete Backup Guard, CHMOD 421->550 Uncertainty Tracking & Avalonia Format String Fixes)

### Security & Critical Fixes (P1: All 3 Resolved)
- **[P1-01] Prevented silent overwrite of concurrent files (`D`) appearing during pre-direct temp size verification (`FtpTransferEngine.cs`)**: Moved `EnsureTempReadyBeforeSwapAsync` ahead of `RunPreSwapApprovalAndVerifyMainAsync` on the direct-rename path so any newly created file triggers overwrite confirmation and backup/archive staging.
- **[P1-02] Eliminated race window for concurrent file `D` during large local backup SHA-256 verification (`FtpTransferEngine.cs`)**: Removed the redundant slow local hash check between `EnsureMainStillAbsentBeforeFinalSwapAsync` and `RenameAsync(tempRemote, remotePath)` so `EnsureMainStillAbsentBeforeFinalSwapAsync` immediately precedes the rename.
- **[P1-03] Bound single overwrite approval (`OverwriteOnce`) to the approved file version across automatic retries (`FtpTransferEngine.cs`)**: Added `DoesSingleOverwriteApprovalStillMatch()` verifying remote size and UTC modified timestamp before reusing single approval, forcing re-confirmation whenever the remote file changes.

### Fixed & Improved (P2: All 5 Resolved + Minor Polish)
- **[P2-01] Verified published file size immediately after rename and rolled back on truncation (`FtpTransferEngine.cs`)**: Added `SafeUploadRemoteOps.VerifyPublishedMainSizeAsync` so a temp file truncated during final checks is quarantined and rolled back to `oldRemote` instead of being published as `Completed`.
- **[P2-02] Guarded `DeleteFileAsync(oldRemote)` right after pre-delete existence check (`FtpTransferEngine.cs`)**: Added `verifyPreDeleteCondition` / `PreDeleteBackupGuardFailedException` to `TryDeleteManagedFileStrictCoreAsync` so losing the local backup during pre-delete checks aborts deletion, re-backs up `oldRemote`, or preserves `oldRemote` under `ManualReviewRequired`.
- **[P2-03] Preserved first-attempt CHMOD uncertainty when reconnect retry fails with `550` (`FtpTransferEngine.cs`)**: Added `RemoteChmodPriorAttemptUncertainException` so `421` -> retry `550` still triggers live permission probe, restore, and `UncertainCount` reporting.
- **[P2-04] Fixed raw `{0:N0}` placeholders in macOS/Linux transfer progress (`src/FTPDX.Desktop/MainWindow.cs`)**: Passed `speed` as the 7th format argument to `status.progress`.
- **[P2-05] Fixed raw placeholders in macOS/Linux download preview summary (`src/FTPDX.Desktop/DesktopDialogs.cs`)**: Passed `toDownloadCount` as the 5th argument to `preview.summary_download`.
- **[Polish]** Reconciled `NewFileCount` and `ManifestPath` on late backups in `ReconcileBackupSummaryWithLiveFiles()`, and added exact `256x256` `packaging/linux/ftpdx-256.png` for Linux `.deb` packages.
- **[Tests]** Added 8 `[Fact]` tests in `PlatformServicesTests.cs` covering P1-01 through P1-03, P2-01 through P2-05, and late backup summary reconciliation (513 total cases: 476 Core on 3 OSes + 37 Windows).

## [v1.2.4] - 2026-12-12 (Official App/Title-Bar Icons & Branded Help/About Dialogs + All 3 P1 & 4 P2 v1.2.3 Review Fixes)

### Branding & UI Enhancements
- **[Official App Icons & Logos across Windows / macOS / Linux / Installer]** Embedded multi-resolution `assets/favicon.ico` (16–256px) and `logo_icon.png` / `logo_lightmode.png` / `logo_darkmode.png` across `FTPDX.csproj`, `installer/FTPDX.Setup.csproj`, and `src/FTPDX.Desktop/FTPDX.Desktop.csproj`. Set EXE icons, main/dialog title-bar icons, macOS `AppIcon.icns`, and Linux `ftpdx.png` desktop icons, and replaced plain About / Quick Help dialogs with themed branded dialogs displaying the light/dark FTPDX logo + text.

### Security & Critical Fixes (P1: All 3 Resolved)
- **[P1-01] Protected concurrent writes (`D`) created during final temp-size check or backup re-fetch (`FtpTransferEngine.cs`)**: Reordered `ExecuteSafeUploadCoreAsync` so `EnsureTempReadyBeforeSwapAsync` and any backup re-fetch complete before the final `EnsureMainStillAbsentBeforeFinalSwapAsync` check immediately preceding `RenameAsync(tempRemote, remotePath)`.
- **[P1-02] Prevented excluded conflicting items from replacing a moved primary item (`FtpTransferEngine.cs`)**: Added `PartitionApprovedUploadTopTargets()` upfront before filesystem existence checks in `BuildUploadPreviewAsync` and `UploadPathsAsync` so conflict exclusions (`TransferJobKind.UploadConflict`) stay locked even if either item is moved during confirmation.
- **[P1-03] Prevented scan cancellation + batch retry from uploading excluded conflicting items (`FtpTransferEngine.cs`)**: Pre-partitioning top-level conflicts before scan guarantees canceled items only come from approved primary targets.

### Fixed & Improved (P2: All 4 Resolved)
- **[P2-01] Re-verified temp file size after pre-swap backup re-fetch (`FtpTransferEngine.cs`)**: Re-ran `EnsureTempReadyBeforeSwapAsync` after `BackupStagedOldBeforeFinalSwapAsync` so mid-refetch temp truncation triggers automatic rollback instead of publishing truncated content.
- **[P2-02] Removed `.Take(8)` cap on upload conflict details (`MainForm.cs`, `MainWindow.cs`)**: Displayed all conflict pairs in scrollable confirmation dialogs when 5+ conflicts occur.
- **[P2-03] Preserved non-retryable conflict/unsupported rows in the Failed list after batch retry (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`)**: Added `MergePreservedNonRetryableAfterRetry()`.
- **[P2-04] Treated direct FTP `421` replies on `SITE CHMOD` as uncertain (`IOException`) rather than definite rejections (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**: Ensured post-421 live verification, restoration, and `UncertainCount` reporting.
- **[Tests]** Added 6 `[Fact]` tests in `PlatformServicesTests.cs` covering P1-01 through P1-03 and P2-01, P2-03, P2-04 (505 total cases: 468 Core on 3 OSes + 37 Windows).

## [v1.2.3] - 2026-12-12 (All 2 P1 + All 5 P2 v1.2.2 Review Fixes + CS8604 Clean Build: Pre-Swap & Pre-Delete Local Backup Re-Verification, Strict Same-Named Folder Exclusion, Non-Retryable UploadConflict, Distinguishing Parent Hierarchy & Conflict Details, Disconnect Temp-Unlock Uncertainty & Unified MLSD/LIST Fallback)

### Security & Critical Fixes (P1)
- **[P1-01] Re-verified local backup integrity immediately before final rename and before deleting staged `oldRemote` (`FtpTransferEngine.cs`)**: Added `VerifyLocalBackupStillIntactBeforeSwap` and `ReconcileBackupSummaryWithLiveFiles()`, re-backing up from `oldRemote` if the local copy was modified/deleted during final checks, preserving `oldRemote` under `ManualReviewRequired` if post-swap recovery fails, and reporting only intact local backups in `BackedUpCount`.
- **[P1-02] Excluded entire conflicting 2nd same-named folders during preview and upload (`FtpTransferEngine.cs`)**: Added `TryRegisterTopLevelUploadDestinationOrRecordConflict()` so selecting `one/assets` and `two/assets` uploads only `one/assets` and never enumerates or uploads unique files from `two/assets`.

### Fixed & Improved (P2)
- **[P2-01] Excluded conflict-skipped items from batch "Retry Failed" (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `PaneItems.cs`)**: Added `TransferJobKind.UploadConflict` (rendered with `-CONFLICT` tag) and excluded it from `PartitionRetryItemsWithUnsupported()` and UI retry triggers so batch retries never overwrite adopted files.
- **[P2-02] Distinguished same-named parent folders and always displayed conflicts past item #8 in upload confirmation (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Computed the minimum distinguishing ancestor path (e.g. `one/data/info.txt` vs `two/data/info.txt`) and surfaced explicit `[Adopted]` / `[Conflict - Skipped]` lines in the confirmation dialog.
- **[P2-03] Reported `UncertainCount` when recursive CHMOD temporary unlock encounters disconnect + reconnect failure (`FtpTransferEngine.cs`)**: Treated non-protocol-rejection unlock exceptions as uncertain dispatches, attempting verification/restore and recording `UncertainPaths` when unverified.
- **[P2-04] Propagated `550`/`501`/`553` fallback errors over `MLSD` `502` so new subfolder uploads climb to parent directory listing (`FtpTransferEngine.cs`)**.
- **[P2-05] Unified `MLST`-advertised and legacy FTP `LIST -a` empty-reply fallback to plain `LIST` (`FtpTransferEngine.cs`)**: Cross-checked empty `LIST -a` against plain `LIST` regardless of `MLST` advertisement so visible temp files verify and swap cleanly.
- **[Tests & Warnings]** Fixed `CS8604` in `PlatformServicesTests.cs` and added 6 `[Fact]` tests covering P1-01, P1-02, and P2-01 through P2-05 (499 total cases: 462 Core on 3 OSes + 37 Windows).

## [v1.2.2] - 2026-12-12 (All 2 P1 + All 4 P2 v1.2.1 Review Fixes: Post-SHA-256 Local Backup Re-Check, Trailing-Space Safe D&D, In-Flight Temp-Unlock Restore, Same-Destination Conflict Reporting, 501 Ancestor Check & Legacy Plain-LIST Upload Fallback)

### Security & Critical Fixes (P1)
- **[P1-01] Re-verified local backup integrity after receiving server SHA-256 reply (`FtpTransferEngine.cs`)**: Re-ran `IsExistingLocalBackupFileIntact()` immediately after `TryGetRemoteFileSha256Async()` returns so local tampering or deletion during the SHA-256 round-trip cancels the fast-path skip and downloads `stagedOldRemotePath` cleanly.
- **[P1-02] Preserved leading/trailing ASCII and full-width (`\u3000`) spaces in drag-and-drop paths (`FtpTransferEngine.cs`)**: Removed `.Trim()` from `CaptureDroppedLocalPaths()` so trailing-space files and folders are never rewritten to a sibling file without spaces.

### Fixed & Improved (P2)
- **[P2-01] Tracked and restored in-flight canceled recursive CHMOD temporary unlocks (`FtpTransferEngine.cs`)**: Registered `activeTempUnlocks` with `FromUncertainDispatch=true` on in-flight cancellation, re-probing and restoring `0700 -> 0200` (or incrementing `UncertainCount` and reporting errors if unverified/denied).
- **[P2-02] Surfaced same-destination upload collisions from different local folders (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Added `FormatUploadConfirmDisplayItems()` showing parent folder names and a conflict warning when leaf names collide, and recorded un-adopted conflicting files in `ScanErrors` so total received items equal completed + failed.
- **[P2-03] Allowed ancestor directory existence verification on `501`/`553` listing replies (`FtpTransferEngine.cs`)**: Added `IsMissingDirectoryListingCode()` so servers like `pyftpdlib` returning `501 No such directory.` on uncreated subfolders verify absence via an accessible parent directory and proceed to create the folder.
- **[P2-04] Added strict `LIST -a` -> plain `LIST` fallback for FTP existence and temp-file verification (`FtpTransferEngine.cs`)**: Added `GetFtpListingForExistenceCheckCoreAsync()` across `CheckRemoteFileExistsThreeStateFtpAsync`, `CheckRemoteDirectoryExistsStrictlyFtpAsync`, and `VerifyRemoteFileKindAndSizeFtpAsync` so legacy FTP servers rejecting `LIST -a` with `550`/`501` verify visible temp files and complete uploads cleanly.
- **[UX]** Updated WinForms `_lvLocal.ItemDrag` so dragging an unchecked row uploads the dragged row rather than an unrelated checked row (`MainForm.cs`).
- **[Tests]** Added 5 `[Fact]` tests in `PlatformServicesTests.cs` covering P1-01, P1-02, and P2-01 through P2-04 (493 total cases: 456 Core on 3 OSes + 37 Windows).

## [v1.2.1] - 2026-12-12 (All 4 v1.1.36 Review P2 Fixes: Full Temp-Unlock Rollback & Live Conflict Guard, Single-Item Live Permission Probe & Explicit Input on Unknown, and Server-Side SHA-256 Backup Fast-Path)

### Fixed & Improved (P2: All 4 Resolved)
- **[P2-01] Restored temporarily unlocked parent directories on cancellation and final-apply rejection (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**: Tracked all active temporary unlocks (`activeTempUnlocks`) until final permissions succeed and restored remaining entries child-to-parent with post-restore verification.
- **[P2-02] Verified live permissions immediately before temporary unlock and refused stale/concurrent overwrites (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**: Added `TryGetLivePermissionsAsync()` to fetch live basic+special permissions before any temporary unlock, aborting with a reload hint if the server mode differs from the listed mode (e.g. `0260` vs `0200`) and skipping overwrite during restore if modified externally.
- **[P2-03] Probed single unknown items before opening CHMOD and left the numeric box blank when still unknown (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Added a single live probe when a lone selected item lacks list permissions (accurately showing `000 (---------)` for `0000` folders) and removed implicit `755`/`644` autofill on truly unknown items.
- **[P2-04] Shortened overwrite switchover window via server-side SHA-256 verification (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**: Added `TryGetRemoteFileSha256Async()` (`OPTS HASH SHA-256` + `HASH` and `XSHA256`) so `VerifyAndBackupStagedOldBeforeFinalSwapAsync()` skips redundant re-downloads when server SHA-256 matches the verified intact local backup, while continuing full download + rollback protection on mismatch or unsupported servers.
- **[Tests]** Added 5 `[Fact]` tests in `PlatformServicesTests.cs` covering P2-01 through P2-04 (488 total cases: 451 Core on 3 OSes + 37 Windows).

## [v1.2.0] - 2026-12-12 (UI/UX Improvements: Reliable Windows Explorer & In-App Drag-and-Drop Upload + Always Default FTP Encryption to Auto (Recommended))

### Fixed & Improved
- **[Windows Explorer & In-App Drag-and-Drop Upload]** Attached recursive `DragEnter` / `DragOver` / `DragDrop` handlers across the entire WinForms right pane (`_remotePane`) and Avalonia remote pane (`Border`), activated the window on drop so confirmation dialogs appear in front of Explorer, added `_lvLocal.ItemDrag` for direct left-to-right pane uploads, and updated the Windows installer (`InstallerEngine.BuildPostInstallLaunchStartInfo` / `SetupForm.cs`) to launch `FTPDX.exe` de-elevated via `explorer.exe` when elevated so Windows UIPI never blocks Explorer drag-and-drop.
- **[Default FTP Encryption to Auto (Recommended)]** Added `FtpBookmark.LockFtpEncryption` (default `false`) and `BookmarkManager.ResolveEffectiveUiEncryption()` so selecting legacy or FFFTP-imported FTP bookmarks defaults the top Encryption dropdown to `Auto (Recommended)` instead of auto-switching to a non-working FTPS mode unless explicitly locked and saved by the user (preserving SFTP / WebDAV / S3 protocols). Also blocked accidental mouse-wheel changes on closed `_cmbEncryption` in WinForms.
- **[Tests]** Added 4 `[Fact]` tests covering `ResolveEffectiveUiEncryption`, FFFTP INI import default-to-Auto, `CaptureDroppedLocalPaths`, and de-elevated post-install launch (483 total cases: 446 Core on 3 OSes + 37 Windows).

## [v1.1.36] - 2026-12-12 (All 2 P1 + All 8 P2 Fixes: Staged Pre-Overwrite SHA-256 Backup & Local Hash Verification, Strict Download Listing with Hidden Files, MDTM UTC Fix, Special-Bit Extraction, Multi-Folder CHMOD Safeguards, Transient 450 Protection, Empty LIST -a Check & Raw MLST O(1) Probe)

### Security & Critical Fixes (P1)
- **[P1-01] Fixed loss of same-second, same-size server edits when local automatic backup is enabled (`FtpTransferEngine.cs`)**: Forced 2-stage staging (`remotePath -> oldRemote`) whenever local backup is enabled on an existing file, and added `VerifyAndBackupStagedOldBeforeFinalSwapAsync()` to download and SHA-256 verify the isolated pre-overwrite file before swapping `tempRemote -> remotePath` (rolling back `oldRemote -> remotePath` on backup failure).
- **[P1-02] Enforced SHA-256 verification on local backup files before overwrite (`FtpTransferEngine.cs`)**: Updated `IsExistingLocalBackupFileIntact()` to verify actual file SHA-256 against `snap.Sha256` (and reject empty hashes) so same-length tampered/corrupted local backups always trigger re-backup.

### Fixed & Improved (P2)
- **[P2-01] Stopped treating `550 Permission denied` subdirectory listings as empty folders during browse and download (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**: Unified browse and download scan on `GetListingAllEntriesStrictAsync()` throwing `RemoteProtocolRejectionException` on 5xx listing rejections.
- **[P2-02] Included hidden dot-files and dot-folders in legacy FTP downloads (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**: Reused `GetListingAllEntriesStrictAsync()` (`MLSD` -> `LIST -a` -> `LIST` + warning) across browse, download scan, and recursive CHMOD.
- **[P2-03] Fixed 9-hour JST timestamp shift on overwrite confirmation dialogs (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `DesktopDialogs.cs`)**: Added `NormalizeFtpMdtmToUtc()` to avoid double-subtracting the local timezone offset on `DateTimeKind.Unspecified` MDTM replies, and unified WinForms/Avalonia display via `FormatRemoteModifiedForLocalDisplay()`.
- **[P2-04] Preserved existing FTP special bits (`SpecialPermissions` / `UNIX.mode=0000..7777`) when extracting item modes (`FtpTransferEngine.cs`)**: Integrated `FtpListItem.SpecialPermissions` and explicit raw `UNIX.mode` (including `0000`) into `RemotePermissionHelper.TryExtractFromFtpListItem()`.
- **[P2-05] Replaced hardcoded `644` multi-folder CHMOD default with common-mode / explicit-input rules and search-bit removal confirmation (`FtpTransferEngine.cs`, `MainForm.cs`, `DesktopDialogs.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**.
- **[P2-06] Prevented transient `450` directory listing errors from modifying parent permissions during recursive CHMOD (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`)**: Restricted minimal owner `r+x` temp-unlock strictly to verified permission denials on directories lacking owner `r+x`, restoring original permissions if re-listing still fails.
- **[P2-07] Detected contradictory empty `LIST -a` responses on legacy FTP servers (`RemoteStorageClients.cs`)**: Cross-checked empty `LIST -a` against plain `LIST`, returning visible items with a hidden-items warning when contradicted.
- **[P2-08] Eliminated quadratic parent `LIST` fetches on 4-digit `UNIX.mode` FTP servers (`RemoteStorageClients.cs`)**: Added `ParseRawMlstReply()` executing raw `MLST <exactPath>` directly so explicit 4-digit `UNIX.mode=XXXX` servers complete 1,000 sibling folder probes with 0 parent `LIST` calls.
- **[Tests]** Updated 2 backup integrity tests for SHA-256 and added 10 `[Fact]` tests in `PlatformServicesTests.cs` covering P1-01, P1-02, and P2-01 through P2-08 (479 total cases: 443 Core on 3 OSes + 36 Windows).

## [v1.1.35] - 2026-12-12 (P1 + All 3 P2 + All 2 P3 Fixes: Prevent Unintended Recursive Special-Bit Overwrite, Post-LIST MLST TOCTOU Check, Hidden Dot-File Recursive CHMOD, O(1) Single-Item MLST Mode & Linear Scan, Post-Listing Cancel Accounting & Localized Type-Mismatch Error)

### Security & Critical Fixes (P1)
- **[P1-01] Fixed unintended bulk overwrite of special bits when "Also modify special bits" is unchecked (`FtpTransferEngine.cs`, `MainForm.cs`, `DesktopDialogs.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Added shared `ChmodDialogInputHelper` used by both WinForms and Avalonia dialogs so the numeric editor always displays 3 digits (`BasicOctalText`) whenever "Also modify special bits" is off (even if the initial target is `2755`), resets back to 3 digits when unchecked, and refuses contradictory 4-digit confirmation with `SpecialBitsConflict` instead of silently forcing `ApplySpecialBits = true`.

### Fixed & Improved (P2 & P3)
- **[P2-01] Re-verified `MLST` after ambiguous FluentFTP double-name single-item `LIST` (`RemoteStorageClients.cs`)**: When single-item `LIST` matches `/work/box/box`, re-verifies `MLST` after `LIST` and falls back to parent `LIST` if the entry changed to a directory mid-probe.
- **[P2-02] Included hidden dot-files in recursive FTP CHMOD and warned when `LIST -a` is rejected (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Added `GetListingForRecursiveChmodAsync` (`MLSD` -> `LIST -a` -> `LIST` + `RemoteChmodResult.Warnings`) so hidden files are processed when supported and unverified dot-file coverage is surfaced in both UIs when `LIST -a` is rejected.
- **[P2-03] Improved batch FTP directory CHMOD performance while preserving live special-bit freshness (`RemoteStorageClients.cs`)**: Added `TryExtractReliableSingleItemMlstProbe()` using single-item 4-digit `UNIX.mode` from `MLST` (0 parent `LIST` calls across 1,000 sibling directories) and eliminated full `Dictionary` rebuilds on `bypassCacheRead` parent scans.
- **[P3-01] Fixed dropped remaining counts when canceling right after directory listing returns (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`)**: Classified already-received directory items in memory before checking cancellation and shared `ComputeCanceledTopTargetCounts()` with both UIs.
- **[P3-02] Localized type-mismatch CHMOD errors and removed duplicate paths (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Added `RemoteTargetKindMismatchException` and `chmod.err_type_mismatch` in JA/EN.
- **[Tests]** Added 6 `[Fact]` tests in `PlatformServicesTests.cs` covering P1-01, P2-01 through P2-03, P3-01, and P3-02 (469 total cases: 433 Core on 3 OSes + 36 Windows).

## [v1.1.34] - 2026-12-12 (All 2 P2 + 2 P3 CHMOD Fixes: Per-Target Live FTP Special-Bit Refresh, Live File/Directory Kind Verification on FTP & SFTP, MLST-Confirmed Single-File LIST & Separate Unscanned Directory Count)

### Fixed & Improved
- **[P2-01] Removed stale update-phase parent-listing reuse in FTP/FTPS CHMOD (`RemoteStorageClients.cs`)**: Kept `FtpChmodDirCache` for pre-check filtering only and always bypassed cache on directory/fallback update probes so mid-batch SetGID/Sticky changes (e.g. `2755`) on sibling items are never overwritten with stale `755`.
- **[P2-02] Enforced live File-vs-Directory kind matching immediately before CHMOD on both FTP/FTPS and SFTP (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**: Added `BuildTargetKindMismatchMessage()`, `FtpChmodProbeStatus.TypeMismatch`, and `SftpNonFollowingInspectStatus.TypeMismatch` so items swapped between file and directory mid-batch abort cleanly with path and reason instead of applying a file-only `644` mode to a directory.
- **[P3-01] Eliminated extra parent `LIST` calls for normal FTP files via `MLST` non-directory confirmation (`RemoteStorageClients.cs`)**: Combined `GetObjectInfo` (`MLST`) with `MatchesFluentFtpConfirmedSingleFileListEntry()` so FluentFTP 52.1.0's `/file/file` single-file `LIST` path is safely accepted once `MLST` confirms `File` while preserving `LIST` symlink detection and same-named child-file safety.
- **[P3-02] Separated `UnscannedDirectoryCount` from confirmed `UnprocessedCount` on recursive CHMOD cancellation (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Added `RemoteChmodResult.UnscannedDirectoryCount` and `chmod.unscanned_dirs_note` so "Files only" cancellations accurately distinguish 0 confirmed unprocessed files from remaining unscanned folders.
- **[Tests]** Added 4 `[Fact]` tests in `PlatformServicesTests.cs` covering P2-01, P2-02 (FTP & SFTP), P3-01, and P3-02 (463 total cases: 427 Core on 3 OSes + 36 Windows).

## [v1.1.33] - 2026-12-12 (All 4 P2 + 1 P3 CHMOD Fixes: Strict FTP Target Identity, SFTP Parent-Swap Detection & Trailing-Space Preservation, Bounded FTP Batch Directory Refresh & Scope-Aware Cancel Counting)

### Fixed & Improved
- **[P2-01] Prevented FTP single-item `LIST` from confusing a same-named child file with its parent directory (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**: Propagated `targetIsDirectory` into `SetPermissionsAsync` / `ProbeFtpSingleTargetFreshCoreAsync` (including after reconnect) and tightened `MatchesSingleItemListEntry()` to require exact `ValidateExactRemotePath(item.FullName) == exactPath`.
- **[P2-02] Blocked SFTP parent-directory symlink swaps occurring before first canonical resolution (`RemoteStorageClients.cs`)**: Verified `live.CanonicalFullName` directly against the `READDIR`-verified normalized target path instead of adopting a post-scan `REALPATH(parentDir)` as the baseline, invalidating all ancestor caches on mismatch.
- **[P2-03] Preserved trailing spaces in SFTP CHMOD canonical path comparisons (`RemoteStorageClients.cs`)**: Replaced `.Trim()` on `live.CanonicalFullName` with `FtpTransferEngine.ValidateExactRemotePath()`.
- **[P2-04] Eliminated $O(N^2)$ parent listings on batch FTP directory CHMOD (`RemoteStorageClients.cs`)**: Added bounded fresh-update snapshot reuse (`IsFreshUpdateSnapshot`, 2s TTL, max 256 reuses) in `FtpChmodDirCache`, guaranteeing a live refresh from pre-check while cutting 1,000 sibling folders from 1,000 parent `LIST` calls down to 4 refreshes.
- **[P3-01] Excluded out-of-scope parent directories from recursive CHMOD `UnprocessedCount` on cancellation (`FtpTransferEngine.cs`)**: Added `CountRemainingStackWork()` / `CountRemainingTopTargets()` so "Files only" cancellations never count already-scanned parent directories as unprocessed.
- **[Tests]** Added 5 `[Fact]` tests in `PlatformServicesTests.cs` covering P2-01 through P2-04 and P3-01 (459 total cases: 423 Core on 3 OSes + 36 Windows).

## [v1.1.32] - 2026-12-12 (All 4 CHMOD P2 Fixes: Fresh Per-Target Pre-Update Verification, Transient SFTP Error Recovery, Post-Reconnect Cache Renewal & Uncertain In-Flight Cancel Reporting)

### Fixed & Improved
- **[P2-01] Added fresh per-target type & special-bit verification immediately before CHMOD while maintaining $O(N)$ parent-listing efficiency (`RemoteStorageClients.cs`)**:
  - **FTP/FTPS**: Added `ProbeFtpSingleTargetFreshCoreAsync()` probing single-item `LIST` first (falling back to cache-bypassed parent `LIST` for directories or unsupported servers) so mid-batch sticky-bit additions and symlink swaps are never missed.
  - **SFTP**: Added `InspectAndVerifyFreshTargetForChmodCoreAsync()` keeping ancestor `READDIR` checks cached while querying live single-item attributes + canonical path verification immediately before `SetAttributes` to preserve mid-batch special-bit changes and block symlink swaps.
- **[P2-02] Stopped caching transient directory listing failures and fixed SFTP `CommunicationError` exception classification (`RemoteStorageClients.cs`)**: Cached only successful listings and ensured `CommunicationError` throws `IOException` instead of `RemoteProtocolRejectionException("550")` so automatic reconnect & retry recovers subsequent items cleanly.
- **[P2-03] Renewed CHMOD operation caches on newly created clients after reconnect (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**: Updated `ChangePermissionsAsync` to dispose the old scope and call `BeginChmodOperationScope()` on the reconnected client (and made `ResetChmodOperationScopeCache()` lazily initialize missing caches).
- **[P2-04] Distinguished in-flight canceled CHMOD items ("Uncertain") from pre-dispatch canceled items ("Unprocessed") (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Added `RemoteChmodCanceledBeforeDispatchException`, `RemoteChmodDispatchUncertainException`, and `RemoteChmodResult.UncertainCount` / `UncertainPaths`, surfaced clearly in both WinForms and Avalonia cancellation dialogs.
- **[Tests]** Added 5 `[Fact]` tests in `PlatformServicesTests.cs` covering P2-01 through P2-04 (454 total cases: 418 Core on 3 OSes + 36 Windows).

## [v1.1.31] - 2026-12-12 (All 4 CHMOD P2 Fixes: Flagless LIST Symlink & Live Special-Bit Verification, Distinct SFTP Inspection Error Reporting, O(1) Scoped Batch Cache & Cancel Support)

### Fixed & Improved
- **[P2-01] Enforced live `LIST` symlink verification on both standard and explicit special-bit FTP/FTPS CHMOD paths (`RemoteStorageClients.cs`)**: Added `ProbeFtpEntryForChmodCoreAsync()` so `applySpecialBits=true` also verifies entry type via `LIST` (not `MLSD` alone) and fails closed if entry type cannot be reliably verified.
- **[P2-02] Added flagless `LIST` (`FtpListOption.ForceList`) probing and removed stale special-bit fallback (`RemoteStorageClients.cs`)**: Probed flagless `ForceList` alongside `ForceList | AllFiles` so servers rejecting `LIST -a` still yield live `1777` modes, and never fell back to stale UI/scan `knownExistingSpecialBits` when live special bits are unavailable.
- **[P2-03] Separated SFTP ancestor permission/I/O/duplicate errors from symlink skips (`RemoteStorageClients.cs`)**: Split `SftpNonFollowingInspectStatus` into `PermissionDenied`, `CommunicationError`, `Ambiguous`, `NotFound`, and `SymbolicLink` so only genuine symlinks increment `SkippedSymlinkCount` while errors increment `FailedCount` with diagnostic reasons.
- **[P2-04] Eliminated $O(N^2)$ parent listings in batch CHMOD and added UI cancel support (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**: Added per-operation scoped caches (`SftpDirectoryLookupCache` / `FtpChmodDirCache`) so 1,000 sibling files list each ancestor/parent directory once, and wired `_remoteMutationCts` + Cancel button reporting applied/failed/unprocessed counts.
- **[Tests]** Added 4 `[Fact]` tests in `PlatformServicesTests.cs` covering P2-01, P2-02, P2-03, and P2-04 (449 total cases: 413 Core on 3 OSes + 36 Windows).

## [v1.1.30] - 2026-12-11 (P1 + All 2 P2 Fixes: Chronological FluentFTP LastReplies Normalization, Non-Following SFTP READDIR Symlink Verification & Fail-Closed Unknown FTP Special Bits)

### Critical Bug Fixes (P1)
- **[P1-01] Normalized FluentFTP 52.1.0 newest-first `LastReplies` into chronological order before validating listing replies (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**:
  - Added `NormalizeFluentFtpLastRepliesChronological()` and `ValidateFluentFtpListingClientOutcome()`, shared across both Auto-Connect probing and `FtpRemoteStorageClient.GetListingStrictAsync()`, fixing false failures on normal `MLSD` (`226 -> 125 -> 229 -> 200`) and `EPSV`-to-`PASV` recoveries while still rejecting `550` denials and `426` aborts.

### Fixed & Improved (P2)
- **[P2-01] Replaced `REALPATH`-resolving SFTP `GetAsync` checks with `READDIR`-based non-following segment inspection and pre-descend recursive symlink checks (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**:
  - Added `SftpRemoteStorageClient.InspectPathSegmentsWithoutFollowingAsync()` verifying every path segment from `/` to leaf via parent `ListDirectoryAsync` (`READDIR`/`lstat`) without resolving symlinks, skipping symlinks and uncertain entries safely, and invoking `checkIsSymlinkAsync` prior to descending into each subdirectory in `ProcessDirectoryPostOrderAsync()`.
- **[P2-02] Distinguished unknown (`null`) from verified-zero (`0`) FTP special bits and aborted safely when preserving unknown special bits (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `MainWindow.cs`)**:
  - Changed `KnownSpecialBits` to `int?`, probed `ForceList | AllFiles` (`LIST`) immediately before `SITE CHMOD` when preserving special bits, and added `RemotePermissionHelper.ResolveFtpSiteChmodModeArg()` to preserve verified bits (`1755`/`755`) and abort with an actionable explanation if special bits cannot be determined.
- **[Tests]** Added 4 `[Fact]` tests in `PlatformServicesTests.cs` covering P1-01, P2-01, and P2-02 (445 total cases: 409 Core on 3 OSes + 36 Windows).

## [v1.1.29] - 2026-12-11 (P1 + All 6 P2 Fixes: Unconditional Plaintext Consent in Auto-Connect, PASV Recovery After EPSV Reject, Hard-Link Safe Trash, Post-Order Recursive CHMOD, Direct Symlink Exclusion, 12-Bit Special Permissions & Synchronized Narrow-Pane Scroll)

### Security & Critical Fixes (P1)
- **[P1-01] Required explicit user consent before attempting plaintext FTP after any FTPS failure in Auto mode (`FtpTransferEngine.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Ordered all encrypted candidates (including `Implicit FTPS (PASV)` on custom ports) ahead of plaintext FTP in `BuildAutoConnectCandidates()`, and enforced `confirmPlaintextFallback` prior to any plaintext attempt regardless of whether FTPS failed at `AUTH TLS`, post-auth `PBSZ`/`PROT P`, or directory listing.

### Fixed & Improved (P2)
- **[P2-01] Accepted PASV listing recovery after EPSV/MLSD rejection (`FtpTransferEngine.cs`)**: Rewrote `ValidateAutoConnectListingOutcome()` as a chronological reply state machine so `500`/`502` EPSV/MLSD rejections followed by `227`+`150`/`125`+`226`/`250` succeed while swallowed `550 Permission denied` + `250 CWD` still fails.
- **[P2-02] Preserved hard-linked file permissions in Linux/macOS fallback Trash (`PlatformServices.cs`)**: Removed post-move file inode chmod so unselected hard links keep their original mode, relying on owner-only `0700` Trash directories and `0600` `.trashinfo`.
- **[P2-03] Switched recursive CHMOD to post-order (children before parent) and strict FTP directory listing (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**: Added `GetListingStrictAsync()` and `ProcessDirectoryPostOrderAsync()` so `chmod -R 000` updates all descendants before restricting the parent and denied directory listings are reported as failures.
- **[P2-04] Excluded directly selected and live-detected symlinks from CHMOD (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `MainWindow.cs`)**: Preserved `IsSymlink` on `RemoteSelectionTarget`, added pre-apply `IsSymbolicLinkAsync()` / SFTP `lstat` guard, and surfaced skipped symlink counts in UI results.
- **[P2-05] Preserved and supported 12-bit special permissions (`SetUID`/`SetGID`/`Sticky`) (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `DesktopDialogs.cs`, `MainWindow.cs`)**: Extended `RemotePermissions` and `SftpRemoteStorageClient` (`SetAttributes`) to display `1777 (rwxrwxrwt)` and preserve existing special bits unless explicitly modified in the CHMOD dialog.
- **[P2-06] Fixed narrow-pane Permissions column clipping in Avalonia and column calculator (`PlatformServices.cs`, `PaneItems.cs`, `MainWindow.cs`)**: Compacted auxiliary excess width in `PaneColumnLayoutCalculator` and wrapped Avalonia column headers + `ListBox` in a synchronized horizontal `ScrollViewer` when narrower than minimum column widths.
- **[Tests]** Added 6 `[Fact]` tests in `PlatformServicesTests.cs` covering P1-01 and P2-01 through P2-06 (441 total cases: 405 Core on 3 OSes + 36 Windows).

## [v1.1.28] - 2026-12-11 (UI Fix: Prioritize Keeping All Columns Visible Inside Viewport on Long Filenames + Preserve Manual Header Drag & Item Tooltips)

### Fixed & Improved
- **[Viewport-Priority Column Layout]** Updated `PaneColumnLayoutCalculator.Compute()` so auxiliary columns (`Size`, `Modified`, `Type`, `Permissions`) always fit cleanly inside the visible pane and `Name` takes strictly the remaining viewport width instead of expanding past the pane and pushing other columns off-screen (`PlatformServices.cs`).
- **[Preserve Manual Column Resize & Full-Name Tooltips]** In WinForms (`MainForm.cs`), guarded `SizeChanged` auto-fit on `ClientSize.Width` changes so manually dragging the column header divider wider (even when it introduces a horizontal scrollbar) never snaps back; also enabled `ShowItemToolTips = true` with per-item full-name tooltips. In Avalonia (`MainWindow.cs`), disabled horizontal scrollbars on `_lvLocal` / `_lvRemote` so auxiliary columns always remain visible.
- **[Tests]** Updated and added column-layout regression tests verifying 4-column local and 5-column remote panes fit strictly inside the viewport even with very long filenames (435 total cases: 399 Core on 3 OSes + 36 Windows).

## [v1.1.27] - 2026-12-11 (New Feature: Server-Side File Permissions Display & CHMOD Dialog for FTP/FTPS/SFTP on WinForms & Avalonia)

### New Features
- **[Permissions Column & 5-Column Auto-Fit]** Added a sortable `Permissions` column (`755 (rwxr-xr-x)`) to the remote file pane on both WinForms and Avalonia, populated `Chmod`/`RawPermissions` in `SftpRemoteStorageClient.GetListingAsync`, and extended `PaneColumnLayoutCalculator` / `PaneColumnWidthsState` for 5-column dynamic sizing (`MainForm.cs`, `MainWindow.cs`, `PaneItems.cs`, `ThemeManager.cs`, `PlatformServices.cs`, `RemoteStorageClients.cs`).
- **[CHMOD Engine & Protocol Support]** Added `RemotePermissions`, `RemotePermissionHelper`, and `FtpTransferEngine.ChangePermissionsAsync` supporting `SITE CHMOD` on FTP/FTPS and `ChangePermissions` on SFTP (with `SupportsChmod = false` on WebDAV/S3), single/multi-item selection, and safe recursive application (all / files only / folders only, skipping symlinks, blocking `/`, and preventing directory cycles).
- **[CHMOD Dialog & Context Menu]** Added "Change Permissions (CHMOD)..." to the remote context menu with a dedicated dialog on both WinForms and Avalonia featuring a 3x3 Owner/Group/Others matrix, bidirectional 3-digit octal input (`000`-`777`), live symbolic preview, quick presets (`755`, `644`, `600`, `700`), recursive scope controls, session guard, and automatic remote list refresh (`MainForm.cs`, `DesktopDialogs.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`).
- **[Tests]** Added 4 `[Fact]` tests in `PlatformServicesTests.cs` covering permission parsing, recursive scope & symlink safety, root-block & per-item error collection, and 5-column layout calculation (434 total cases: 398 Core on 3 OSes + 36 Windows).

## [v1.1.26] - 2026-12-11 (P1 + All 3 P2 Fixes: Block Silent Post-Auth Plaintext Fallback, Strict Listing Reply Validation, 0700/0600 Linux Trash Permissions & Backslash Restore Path Fix)

### Security & Critical Fixes (P1)
- **[P1-01] Blocked silent plaintext FTP fallback after FTPS authentication succeeded (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Split `SelectWorkingAutoResourceAsync` / `SelectWorkingAutoCandidateAsync` into distinct connect/login and listing-verification phases so post-auth FTPS listing failures restrict automatic retries to encrypted candidates only.
  - Added mandatory pre-send user confirmation dialogs (defaulting safely to No) on both WinForms and Avalonia before attempting plaintext FTP after FTPS authentication, failing closed when declined or when no confirmation handler is provided.

### Fixed & Improved (P2)
- **[P2-01] Strictly validated FTP listing replies during Auto-Connect (`FtpTransferEngine.cs`)**:
  - Added `ValidateAutoConnectListingOutcome()` inspecting all `LastReplies` received during `GetListing()` to distinguish genuine empty directories (`226`/`250` or unambiguous `550 No files found`) from swallowed `550 Permission denied`, `425`/`426`, incomplete `227`/`150`, or disconnected sessions.
- **[P2-02] Enforced owner-only (`0700`/`0600`) permissions on Linux/macOS fallback Trash directories, `.trashinfo`, and moved private files (`PlatformServices.cs`)**:
  - Added `EnsureSecureUserTrashDirectory()` verifying symlink-free paths, owner UID match, and `0700` permissions on `Trash`/`files`/`info`; created `.trashinfo` atomically with `0600`; and tightened moved entry permissions to never exceed the original parent directory's group/other mask.
- **[P2-03] Preserved literal backslashes in Linux/macOS `.trashinfo` restore paths (`PlatformServices.cs`)**:
  - Added `EncodeXdgTrashInfoPath()` splitting strictly on `/` on Unix so literal `\` in filenames encodes as `%5C` per the FreeDesktop Trash 1.0 specification.
- **[Tests]** Added 4 `[Fact]` tests in `PlatformServicesTests.cs` covering P1-01, P2-01, P2-02, and P2-03 (430 total cases: 394 Core on 3 OSes + 36 Windows).

## [v1.1.25] - 2026-12-11 (v1.1.24 Audit Hardening: Native IntPtr Double-NUL Recycle Bin Safety, Clean Per-Candidate Auto-Connect Probing & Avalonia Dynamic Sync)

### Hardening & Bug Fixes
- **[Recycle Bin Hardening]** Switched `SHFILEOPSTRUCTW` `pFrom` to explicit `IntPtr` UTF-16LE double-NUL buffers via `Marshal.AllocHGlobal`, added `ValidateWindowsRecycleBinPreconditions()` to reject non-Fixed drives (USB/Network/CDRom), UNC paths, and wildcards before calling `shell32`, kept `FOF_WANTNUKEWARNING` effective without `FOF_NOERRORUI`, drained stdout/stderr asynchronously with timeout kill for `osascript`/`gio trash`, and rejected paths already inside Trash (`PlatformServices.cs`).
- **[Smart Auto-Connect Hardening]** Allocated a fresh `AsyncFtpClient` per candidate via `SelectWorkingAutoResourceAsync` / `ConnectRawFtpClientWithFreshAutoAsync` so failed FTPS attempts never pollute subsequent candidates, used shorter probe timeouts (6s connect / 8s read & data) restored to 10s/30s upon selection, explicitly applied `cachedProfile.DataConnection` on workers, and logged negotiation decisions (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`).
- **[UI/UX Polish]** Added dynamic language re-translation for Avalonia column headers and context menus plus `ContextMenu.Opening` enable-state synchronization (`MainWindow.cs`), re-adjusted WinForms columns on theme change (`MainForm.cs`), and displayed folder markers & full paths in single-item local delete confirmations on both UIs.
- **[Tests]** Added 4 `[Fact]` tests in `PlatformServicesTests.cs` covering Windows double-NUL/drive preconditions, in-Trash path rejection, fresh-client Auto-Connect disposal/logging, and narrow/oversized column calculator bounds (426 total cases: 390 Core on 3 OSes + 36 Windows).

## [v1.1.24] - 2026-12-11 (Real-Device UX & Reliability Improvements: Auto-Fit Pane Columns, Listing-Verified Smart Auto-Connect, Clear Selection & Local Delete to Recycle Bin)

### New Features & UX Improvements
- **[1. Auto-Fit Pane Columns]** Added `PaneColumnLayoutCalculator` and dynamic column auto-sizing in both WinForms (`MainForm.cs`) and Avalonia (`MainWindow.cs`, `PaneItems.cs`) so auxiliary columns fit their header and cell text without clipping while the Name column uses maximum available pane width and expands cleanly for long filenames.
- **[2. Listing-Verified Smart Auto-Connect]** Replaced raw FluentFTP `AutoConnect()` in `EncryptionOption.Auto` with `BuildAutoConnectCandidates()` / `SelectWorkingAutoCandidateAsync()` (`FtpTransferEngine.cs`), verifying both login and working-directory listing (`PWD` + `GetListing`) so servers whose FTPS data channel fails do not get stuck in a broken FTPS mode, while stopping immediately on definitive FTPS authentication errors (`530`) without leaking credentials to plaintext FTP.
- **[3. One-Click Clear Selection]** Added toolbar "Deselect" buttons, context-menu "Clear Selection (Esc)" items, and `Esc` keyboard shortcuts on both local and remote panes across WinForms and Avalonia.
- **[4. Local Right-Click Delete to OS Recycle Bin / Trash]** Added `PlatformServices.RecycleBin` (`DefaultRecycleBinService` supporting Windows `SHFileOperationW` `FOF_ALLOWUNDO`, macOS Trash, and Linux `gio trash` / XDG Trash with `.trashinfo` metadata, never falling back to permanent deletion) plus right-click menu / `Delete` key confirmation dialogs on both UIs.
- **[Tests]** Added 4 `[Fact]` tests in `PlatformServicesTests.cs` covering column layout math, smart Auto-Connect fallback and 530 auth guard, and Recycle Bin move/collision/safety checks (422 total cases: 386 Core on 3 OSes + 36 Windows).

## [v1.1.23] - 2026-12-11 (All 2 P2 Fixes: Truncated INI Completeness Validation Before Save & Generic INI Plaintext 0C-Hex Restoration)

### Fixed & Improved
- **[P2-01] Added strict completeness validation for truncated INIs in both `InspectIniFile` and `ImportFromIni` (`FfftpIniMigrator.cs`)**:
  - Added `ValidateIniCompletenessOrThrow()` verifying declared host counts (`SetNum`/`HostCount`), contiguous `Host0..Host{N-1}` sections, malformed/truncated non-`=` lines, version-specific required header keys, and all mandatory per-host keys for FTPDX-generated INIs (plus insufficient host count vs `SetNum` for official FFFTP INIs), throwing `InvalidDataException` before save/merge/replace-all can ever overwrite existing passwords or bookmarks.
- **[P2-02] Fixed false-positive corruption classification on generic headerless INI plaintext hex passwords starting with `0C` (`FfftpIniMigrator.cs`)**:
  - Scoped `LooksLikeCorruptedEncryptedPassword()` to explicit colon-delimited structures (`0C<16+ hex IV>:...`, `0C:...`, `0A:...`, `0B:...`), preserving 16-char hex plaintext passwords like `0C0123456789ABCD` in generic INIs while continuing to reject them inside encrypted-header INIs via `IsEncryptedPasswordDocument()`.
- **[Tests]** Added 2 `[Fact]` tests in `PlatformServicesTests.cs` covering P2-01 and P2-02 (418 total cases: 382 Core on 3 OSes + 36 Windows).

## [v1.1.22] - 2026-12-11 (P2-01 Fix: Treat Corrupted/Truncated Encrypted Password Fields as Undecrypted to Protect Existing Saved Passwords)

### Fixed & Improved
- **[P2-01] Prevented corrupted or truncated encrypted INI password fields from being treated as plaintext and silently overwriting existing saved passwords (`FfftpIniMigrator.cs`)**:
  - Added `IsEncryptedPasswordDocument()` so INIs generated by FTPDX (`Generator=FTPDX ...`) or carrying FFFTP crypto headers (`CredentialCheck`, `CredentialSalt`, `EncryptAllDetector`, `EncryptAll`, `EncryptAllChecksum`) require non-empty `Password` values to be valid encrypted tokens rather than falling back to plaintext.
  - Added `LooksLikeCorruptedEncryptedPassword()` so truncated/malformed `0C`, `0A:`, or `0B:` tokens are rejected even in generic headerless INIs and standalone `TryDecryptPassword()` calls, while preserving generic plaintext password imports (including `"0Apple"`).
  - Corrupted fields are now reported as undecrypted (`UndecryptedHostNames`) with an empty password, triggering UI confirmation and preserving existing saved passwords in `BookmarkManager.ImportAtomic` across both Merge and ReplaceAll modes.
- **[Tests]** Added 2 `[Fact]` tests in `PlatformServicesTests.cs` verifying Merge/ReplaceAll password preservation across 5 truncation/corruption variants and generic plaintext compatibility (416 total cases: 380 Core on 3 OSes + 36 Windows).

## [v1.1.21] - 2026-12-11 (P2-01 Fix: Unified Non-Control UTF-8 Connection Password Restoration for Header-Verified Official INIs)

### Fixed & Improved
- **[P2-01] Aligned connection-password decryption character rules with export for header-verified official FFFTP INIs (`FfftpIniMigrator.cs`)**:
  - Scoped strictly to verified official headers (`trustOfficialKeyRandomTail == true`), passed `strictUnicodeCategory: false` while retaining strict UTF-8 decoding, NUL termination, `U+FFFD` rejection, and full C0/DEL/C1 control-character rejection (`Rune.IsControl`).
  - Resolves restoration failures for `EnclosingMark` sequences (keycap emojis `1️⃣`/`#️⃣` `U+20E3`, combining enclosing circle `U+20DD`), `Format` sequences (`U+200C`/`U+200D`, Unicode tag flags), and any other non-control UTF-8 characters exported by FTPDX, while keeping unverified/standalone decryption strictly category-filtered.
- **[Tests]** Added a `[Fact]` test in `PlatformServicesTests.cs` covering keycap emojis, enclosing circles, ZWJ/ZWNJ, Unicode tag flags, wrong master rejection, unverified standalone rejection, and C1 control-character rejection (414 total cases: 378 Core on 3 OSes + 36 Windows).

## [v1.1.20] - 2026-12-11 (All 2 P2 Fixes: Explicit Consent for Manual DefaultPassword Input & ZWJ/ZWNJ Connection Password Round-Trip)

### Fixed & Improved
- **[P2-01] Required explicit compatibility-mode consent when `"DefaultPassword"` is typed manually (`FfftpIniMigrator.cs`, `MainForm.cs`, `DesktopDialogs.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Added `FfftpIniMigrator.IsDefaultWeakMasterPassword()` and enforced `allowDefaultWeakMasterPassword: true` in `ExportToIni(includePasswords: true)` whenever the input is empty or equals `"DefaultPassword"`, with clear user explanation in both WinForms and Avalonia dialogs (password-excluded exports continue to work normally).
- **[P2-02] Preserved ZWJ (`U+200D`, e.g., combined emojis) and ZWNJ (`U+200C`) in connection passwords decrypted from header-verified official INIs (`FfftpIniMigrator.cs`)**:
  - Threaded `allowZeroWidthJoiners` only on verified official decryption paths while keeping control-character rejection and unverified strict filtering unchanged.
- **[Note on v1.1.19]** Official FFFTP v5.8 omitted-salt `CredentialCheck` hashes include the terminating NUL byte (`SHA-1(UTF8(master) || 0x00)`); the non-NUL variant accepted alongside it is a compatibility allowance.
- **[Tests]** Added 2 `[Fact]` tests in `PlatformServicesTests.cs` covering P2-01 and P2-02 (413 total cases: 377 Core on 3 OSes + 36 Windows).

## [v1.1.19] - 2026-12-11 (All 3 P2 Fixes: Omitted vs Explicit-0 CredentialSalt, FFFTP Master Password Export Validation & Ignore Stale Master When Excluding Passwords)

### Fixed & Improved
- **[P2-01] Strictly distinguished omitted `CredentialSalt` (`null`) from explicit `CredentialSalt=0` (`0u`) (`FfftpIniMigrator.cs`)**:
  - Added `TryParseCredentialSalt` and updated `ComputeOfficialCredentialCheck` / `VerifyOfficialCredentialCheck` so unsalted INIs verify without appending 4 zero salt bytes while explicit `CredentialSalt=0` requires the 4-byte zero salt.
- **[P2-02] Validated export master passwords against FFFTP's standard UI rules before writing (`FfftpIniMigrator.cs`, `MainForm.cs`, `DesktopDialogs.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Added `ValidateExportMasterPassword()` enforcing no leading/trailing ASCII spaces and a maximum of 128 UTF-8 bytes (`MaxFfftpMasterPasswordUtf8Bytes`), enforced in both `ExportToIni` and WinForms/Avalonia dialogs.
- **[P2-03] Ignored stale custom master passwords when `includePasswords` is disabled (`FfftpIniMigrator.cs`, `MainForm.cs`, `DesktopDialogs.cs`)**:
  - Forced `DefaultMasterPassword` in `ExportToIni` whenever `includePasswords == false` and cleared disabled master input values in both UIs so password-free shared INIs always open cleanly under FFFTP's default key.
- **[Tests]** Added 3 `[Fact]` tests in `PlatformServicesTests.cs` covering P2-01, P2-02, and P2-03 (411 total cases: 375 Core on 3 OSes + 36 Windows).

## [v1.1.18] - 2026-12-10 (P2-01 Complete: Full Official FFFTP CredentialSalt & CredentialCheck 40-Char Hash Read/Write Parity)

### Fixed & Improved
- **[P2-01] Implemented full read/write support for FFFTP v5.8 official `CredentialSalt` and `CredentialCheck` (40-char `'@'..'O'` encoded `SHA-1(UTF8(masterPassword) || 0x00 || BigEndianUInt32(CredentialSalt))`) (`FfftpIniMigrator.cs`)**:
  - **Export (`ExportToIni`)**: Emits `CredentialSalt`, `CredentialCheck`, `EncryptAll=0`, `EncryptAllDetector`, and `EncryptAllChecksum` under `[FFFTP]`, enabling official FFFTP startup to cleanly prompt for custom master passwords without triggering corruption warnings.
  - **Import (`ImportFromIni`)**: Verifies official `CredentialCheck` with constant-time comparison (`CryptographicOperations.FixedTimeEquals`) before decrypting host passwords, failing closed on mismatch or malformed verifier values.
- **[Tests]** Added 2 `[Fact]` tests in `PlatformServicesTests.cs` covering golden vectors, signed/unsigned salt parsing, custom-master export/import round-trip, standalone `CredentialCheck` verification, and malformed-verifier fail-closed behavior (408 total cases: 372 Core on 3 OSes + 36 Windows).

## [v1.1.17] - 2026-12-10 (P1 Security & Data-Safety Fixes: Fail-Closed Block on EncryptedOptions INIs + Eliminate Plaintext UserMail Export for Anonymous Passwords)

### Security & Critical Fixes (P1)
- **[P1-01] Blocked unsupported FFFTP full-settings-encrypted INIs (`EncryptedOptions` / `EncryptAll=1` / `CredentialCheck1` / `EncryptAllDetector`=`"1"`) at detection time (`FfftpIniMigrator.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Added `IsFullSettingsEncryptedDocument()`. `InspectIniFile` now returns `IsEncryptedAllSettings=true` with `HostCount=0`, `ImportFromIni` throws `NotSupportedException`, and both WinForms and Avalonia UIs abort immediately with clear guidance before reaching save or ReplaceAll.
- **[P1-02] Eliminated plaintext `UserMail=` export of saved anonymous FTP passwords (`FfftpIniMigrator.cs`)**:
  - Removed the logic that wrote `anonymous` bookmarks' saved passwords in plaintext as `UserMail=`. When exporting with encrypted passwords, any non-empty anonymous bookmark password is now always encrypted in its per-host `Password=0C...` field with `Anonymous=0` (and `Anonymous=1` with empty `Password=` only when omitted or empty).
- **[Tests]** Updated and added regression tests for P1-01 and P1-02 in `PlatformServicesTests.cs` (406 total cases: 370 Core on 3 OSes + 36 Windows).

## [v1.1.16] - 2026-12-10 (P2 Fixes: Anonymous/Regular FTP Credentials, Legacy C:\5C-work Path, EncryptedOptions Full-Encryption INI Support & EncryptAll Consistency)

### Fixed & Improved
- **[P2-01]** Emitted `EncryptAll=0` under `[FFFTP]` and enforced `EncryptAll` vs `EncryptAllDetector` mode consistency during import (`FfftpIniMigrator.cs`).
- **[P2-02]** Aligned anonymous host detection with FFFTP's official `Anonymous` flag so regular `ftp` accounts inherited from `DefaultHost` stay `ftp`, imported `[FFFTP\Options]` `UserMail` as the anonymous password without inheriting `DefaultHost.Password`, and exported anonymous passwords via `UserMail` with `Anonymous=1`/`Password=` (using `Anonymous=0`/`Password=0C...` only for secondary anonymous hosts with distinct passwords) (`FfftpIniMigrator.cs`).
- **[P2-03]** Parsed `[FFFTP]` `Generator=FTPDX <version>` to skip unescaping for pre-v1.1.14 legacy FTPDX exports and tightened `IsValidFfftpEscapedWindowsPath` so raw `C:\5C-work` is preserved intact with or without a `Generator` header (`FfftpIniMigrator.cs`).
- **[P2-04]** Added `[FFFTP\EncryptedOptions]` / `DefaultHost` / `HostN` recognition, `IniPreviewSummary.IsEncryptedAllSettings` detection, field-level `0C` decryption in `ImportFromIni`, and dedicated UI abort/guidance when 0 entries can be decrypted (`FfftpIniMigrator.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`).
- **[Tests]** Added 5 `[Fact]` tests in `PlatformServicesTests.cs` (405 total cases: 369 Core on 3 OSes + 36 Windows).

## [v1.1.15] - 2026-12-10 (P1 Anonymous FTP Credential Isolation + P2 Fixes: Root [FFFTP] EncryptAllDetector, Empty/Combining-Mark Passwords & Legacy Windows Paths)

### Security & Critical Fixes (P1)
- **[P1] Prevented `DefaultHost` passwords from leaking into anonymous FTP hosts (`FfftpIniMigrator.cs`)**:
  - Added `IsAnonymousHost()` in both `InspectIniFile` and `ImportFromIni` to evaluate `Anonymous=1` and `anonymous`/`ftp` users before `DefaultHost` fallback, blocking password and non-anonymous username inheritance for anonymous entries (and emitting `Anonymous=0`/`1` on export).

### Fixed & Improved (P2)
- **[P2-01]** Moved `0C`-encrypted `EncryptAllDetector` (`"0"`) to the official `[FFFTP]` root section for both password-included and password-excluded INI exports (`FfftpIniMigrator.cs`).
- **[P2-02]** Prioritized `[FFFTP]` root verification, added `CredentialCheck` key scanning, narrowed official key derivation candidates to official UTF-8/CP932 keys, and tightened unverified random-tail minimum length (`FfftpIniMigrator.cs`).
- **[P2-03]** Supported decrypting official empty `0C` passwords with random tail bytes (`\0<random>`) under verified headers and added `NonSpacingMark` / `SpacingCombiningMark` support for combining dakuten/handakuten Japanese passwords (`FfftpIniMigrator.cs`).
- **[P2-04]** Preserved legacy raw Windows paths like `C:\2026`, `C:\ab\cd`, and `\\server\2026` intact by requiring escaped drive separators (`\\` or `\5C`) or 4-backslash escaped UNC prefixes before applying `\HH` unescaping (`FfftpIniMigrator.cs`).
- **[Tests]** Added 4 `[Fact]` tests in `PlatformServicesTests.cs` (400 total cases: 364 Core on 3 OSes + 36 Windows).

## [v1.1.14] - 2026-12-10 (P1 FFFTP v5.8 Normal INI Password Migration + P2 Fixes: Encrypted EncryptAllDetector, DefaultHost Inheritance & Windows Path Escaping)

### Critical Fixes (P1)
- **[P1] Fixed FFFTP v5.8 normal INI `EncryptAllDetector` (`"0"`) verification and random tail bytes after NUL in `0C` decryption (`FfftpIniMigrator.cs`)**:
  - Updated `VerifyFileMasterPasswordIfPresent` / `TryVerifyOfficialEncryptAllDetector` to accept both `"0"` (default FFFTP normal mode) and `"1"` (EncryptAll mode) decrypted with the official 16-byte key, rejecting all `0C` host passwords when the master password mismatches.
  - Updated `TryDecryptAes0CRaw` to allow FFFTP's random padding bytes following the `\0` string terminator so short ASCII, Japanese, fixed-buffer, and block-boundary (16/32-byte no-NUL) `0C` passwords all decrypt reliably.

### Fixed & Improved (P2)
- **[P2-01]** Emitted `EncryptAllDetector` in `[FFFTP\Options]` as `0C`-encrypted `"0"` instead of plaintext `"1"` so official FFFTP does not flag exported INIs as corrupted (`FfftpIniMigrator.cs`).
- **[P2-02]** Inherited `HostAdrs`, `UserName`, and `Password` from `[FFFTP\Options\DefaultHost]` in both `InspectIniFile` and `ImportFromIni` (`FfftpIniMigrator.cs`).
- **[P2-03]** Fixed official FFFTP Windows `LocalDir` unescaping when `\\` and `\HH` appear together (eliminating leftover doubled backslashes) and added `EscapeFfftpIniValue` (`\` -> `\\`) on export so digit/hex-prefixed folder names (e.g., `C:\01_work\2026`) survive FFFTP's `\HH` reader (`FfftpIniMigrator.cs`).
- **[Tests]** Added 4 `[Fact]` tests in `PlatformServicesTests.cs` (396 total cases: 360 Core on 3 OSes + 36 Windows).

## [v1.1.13] - 2026-12-10 (P1 Connection-Identity Credential Isolation, Official FFFTP v5.8 INI Parity & P2/P3 Fixes)

### Security & Critical Fixes (P1)
- **[P1-01] Prevented saved passwords from transferring to a different connection target on undecrypted same-name INI imports (`BookmarkManager.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Added strict `HasSameConnectionIdentity` matching (Host, Port, User, Encryption, AllowInvalidCert, and protocol-specific fields). Same-target rows preserve the existing bookmark intact; different-target rows preserve the existing record and import the incoming row separately (`... (imported)`) with an empty password in both merge and replace-all modes.

### Fixed & Improved (P2 & P3)
- **[P2-01]** Added support for official FFFTP v5.8 encryption keys (`NoEncryption`, `FTPES`, `FTPIS`) and `[FFFTP\Options\DefaultHost]` inheritance alongside legacy `Use*` keys (`FfftpIniMigrator.cs`).
- **[P2-02]** Fixed official FFFTP group bit detection (`Set` = `0x8000` / `0x7FFF` vs legacy `Level` = `0x80` / `0x7F`) and implemented version-aware `\HH` 2-digit hex byte escape decoding for both UTF-8 (`Version >= 1980`) and Shift_JIS CP932 (`Version < 1980`, including ASCII 2nd-byte sequences like `\8AJ\94\AD`) (`FfftpIniMigrator.cs`).
- **[P2-03]** Emitted `EncryptAllDetector=1` and official connection flags (`NoEncryption`, `FTPES`, `FTPIS`, `SFTP`) in `ExportToIni` (`FfftpIniMigrator.cs`).
- **[P2-04]** Supported official FFFTP v5.8 zero-padded `0C` decryption for Japanese UTF-8/CP932 and exact 16/32-byte block-boundary passwords with strict Unicode-category validation and header master-password verifier pre-check (`FfftpIniMigrator.cs`).
- **[P2-06]** Included `bookmarks.json.bak` and `bookmarks.json.corrupt.*` in `HasExistingKeyringOrLegacyEncryptedBookmarks` so Linux backup recovery never silently switches to `.master.key` (`PlatformServices.cs`).
- **[P3]** Updated WinGet SDK ID to `Microsoft.DotNet.SDK.10` in all 3 `build*.bat` scripts, improved Ubuntu `ja_JP.UTF-8` locale diagnostic logging, added optional `vars.WIN_SIGN_EXPECTED_SUBJECT` Authenticode publisher check in CI, and removed a stray literal NUL byte from `CHANGELOG.md`.
- **[Tests]** Added 4 `[Fact]` tests in `PlatformServicesTests.cs` (392 total cases: 356 Core on 3 OSes + 36 Windows).

## [v1.1.12] - 2026-12-10 (P1 Official FFFTP v5.8 0C Key Salts & Format Fix, P2 Fixes & 388 Tests)

### Security & Critical Fixes (P1)
- **[P1] Fixed FFFTP v5.8 `0C` key derivation salts and plaintext format (`FfftpIniMigrator.cs`)**:
  - Removed the unintended extra space from both 16-byte official FFFTP `0C` key derivation salts (`>g^r=@N7=//z<[`:` and `VG77dO1#EyC]$|C@`), appended NUL termination (`0x00`) on `EncryptPasswordAes0C`, and supported both `0C<IV>:<Cipher>` and colon-less `0C<IV><Cipher>` while preserving backward compatibility.

### Fixed & Improved (P2)
- **[P2-01]** Prevented FTPS-only FFFTP entries (`UseNoEncryption=0`) from ever downgrading to `Auto` or `PlainFtp` (`FfftpIniMigrator.cs`).
- **[P2-02]** Fixed BOM-less valid UTF-8 mojibake (e.g., `"開発"` -> `"髢狗匱"`), prioritized official `Set` key for group hierarchy restoration, and added safe FFFTP INI escape decoding (`\uHHHH`, `\UHHHHHHHH`, `\xHHHH`, `\xHH`, `\OOO`, `\\`, `\"`) without breaking Windows `LocalDir` paths (`FfftpIniMigrator.cs`).
- **[P2-03]** Emitted official FFFTP INI keys (`SetNum`, `Set=0`, `Password=`) in `ExportToIni` (`FfftpIniMigrator.cs`).
- **[P2-04]** Added pre-save confirmation listing undecrypted hosts on both Windows and Avalonia UIs and preserved existing saved `EncryptedPassword` in `BookmarkManager.ImportAtomic` for matching bookmark names (`BookmarkManager.cs`, `MainForm.cs`, `MainWindow.cs`).
- **[P2-05]** Documented required GitHub `release` environment protection rules (Required reviewers + `v*` tag restriction) prior to adding signing credentials (`docs/04_BUILD_AND_RELEASE_GUIDE*.md`).
- **[P2-06]** Separated `KeyringLookupStatus.ServiceUnavailable` from `ErrorOrLocked` so fresh Linux installs without an active Secret Service daemon safely fall back to a `0600` key file with disclosed path, while keeping existing Secret Service users and locked keyrings fail-closed (`PlatformServices.cs`).
- **[Tests]** Added 5 `[Fact]` tests in `PlatformServicesTests.cs` (388 total cases: 352 Core on 3 OSes + 36 Windows).

## [v1.1.11] - 2026-12-10 (FFFTP v5.8 INI Migration Fixes: Japanese HostName Mojibake & 0C/0A Password Decryption)

### Fixed (2 Real-World FFFTP INI Migration Bugs)
- **[Fix 1] Fixed garbled Japanese host names when importing FFFTP v5.8 UTF-8 INI files (`FfftpIniMigrator.cs`)**:
  - Replaced whole-file strict UTF-8 decoding (where a single non-UTF-8 byte in another section forced the entire file to Shift_JIS CP932) with line-level UTF-8 / CP932 hybrid detection and Japanese readability scoring, plus BOM-less UTF-16 LE/BE detection, automatic `CodePagesEncodingProvider` registration, and quoted key unquoting.
- **[Fix 2] Fixed FFFTP v5.8 `PassWord=0C...` passwords not being imported (`FfftpIniMigrator.cs`)**:
  - Implemented the authentic FFFTP v1.98b–v5.8 `0C` AES-256-CBC key derivation (two salted SHA-1 digests concatenated to 32 bytes with 4-byte word endianness swap) and NUL-terminated buffer extraction, while preserving backward compatibility with legacy FTPDX SHA-256 `0C` exports and updating `ExportToIni` to emit FFFTP-compatible `0C` ciphertext.
  - Also implemented authentic FFFTP `0A` bit-rotation password decryption.
- **[Tests]** Added 5 `[Fact]` regression tests in `PlatformServicesTests.cs` (383 total cases: 347 Core on 3 OSes + 36 Windows).

## [v1.1.10] - 2026-12-10 (All 5 P2 Fixes: WebDAV/S3 Redirect Lockdown, Protected `release` CI Environment, macOS Pre-Build Notarization Gate, Atomic Push & `libsecret-tools`)

### Fixed & Improved (All 5 P2 Findings)
- **[P2-01] Blocked cross-host redirects on WebDAV and Amazon S3 (`RemoteStorageClients.cs`)**:
  - Set `AllowAutoRedirect = false` on both `WebDavRemoteStorageClient` and `S3RemoteStorageClient` `SocketsHttpHandler` instances so uploaded payloads, Basic credentials, and `x-amz-security-token` are never forwarded to another host.
  - Added `HttpRedirectSecurityHelper` to strictly verify scheme, host, and port (and forbid userinfo) before allowing WebDAV trailing-slash collection `PROPFIND` retries; all other `3xx` redirects on WebDAV and S3 raise `RemoteProtocolRejectionException`.
- **[P2-02] Isolated production signing jobs into protected GitHub Environment `release` (`build-and-release.yml`)**:
  - Separated unsigned CI jobs (`build`, `build-macos`) for `main`, PRs, and fork PRs from production signing jobs (`build-windows-release`, `build-macos-release`), which run only on `v*` tags or explicit `workflow_dispatch` (`enable_signing=true`) under `environment: release`.
- **[P2-03] Enforced all-or-nothing Apple signing & notarization validation prior to macOS DMG creation (`build-and-release.yml`)**:
  - `build-macos-release` validates all 6 Apple signing/notarization secrets up front and fails fast before `dotnet publish` or `hdiutil create` if only a subset is configured, preventing signed-but-unnotarized DMGs from ever being published.
- **[P2-04] Pre-verified tags and switched to atomic branch+tag push in `push_to_github.bat`**:
  - Verifies remote and local tag consistency before pushing `main`, then publishes both via `git push --atomic -u origin main "refs/tags/%VERSION_TAG%"`.
- **[P2-05] Added `libsecret-tools` to Linux `.deb` `Depends` and disclosed key-file fallback path (`build-and-release.yml`, `PlatformServices.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Added `libsecret-tools` to `.deb` `Depends` (`Recommends: gnome-keyring | kwalletmanager`) with `command -v secret-tool` CI verification, and added `ISecretProtector.GetCredentialStorageStatus()` to explicitly log and notify the exact `.master.key` file path whenever file fallback is used.
- **[Tests]** Added 4 `[Fact]` tests in `PlatformServicesTests.cs` covering redirect origin validation, live dual-socket WebDAV & S3 `307`/`301` redirect blocking, and key-file storage status disclosure (378 total cases: 342 Core on 3 OSes + 36 Windows).

## [v1.1.9] - 2026-12-10 (Updated GitHub README & Bundled Manuals With Latest Features and Code Signing Notice)

### Documentation & Release Packaging
- **Refreshed GitHub repository landing pages (`README.md`, `README.en.md`) and bundled user manuals (`README.txt`, `README.en.txt`)**:
  - Added a prominent **Notice on Code Signing** callout explaining that organization verification for Windows (Azure Artifact Signing) and macOS (Apple Developer ID / Notarization) is in progress, along with `SHA256SUMS.txt` verification and safe first-launch guidance.
  - Updated feature tables and download matrix to reflect all current capabilities (3 OSes, 5 protocols FTP/FTPS/SFTP/WebDAV/Amazon S3, server-side archiving & Recovery Journal, OS-native keyrings, 8 release assets, 374 automated tests).
- **Bumped release version & `push_to_github.bat` tag to `v1.1.9`** so pushing immediately updates `main` and publishes a fresh release without colliding with any existing `v1.1.8` tag.
- **Preserved all application code, Azure Artifact Signing OIDC workflow, and 374 regression tests unchanged from v1.1.8**.

## [v1.1.8] - 2026-12-10 (Windows: Azure Artifact Signing OIDC & RFC 3161 Timestamp Verification)

### Added & Improved (CI/CD Signing Pipeline)
- **Integrated Azure Artifact Signing via GitHub OIDC in the Windows release job (`.github/workflows/build-and-release.yml`)**:
  - Granted job-scoped `id-token: write` on the `build` job and added automatic mode detection (`azure` / `pfx` / `none`) with fail-fast partial-configuration detection and `REQUIRE_PRODUCTION_SIGNING=true` gating.
  - Signs portable `FTPDX.exe` (lightweight & standalone) via `azure/login@v3` (Node 24) and `azure/artifact-signing-action@v2` with RFC 3161 timestamping (`http://timestamp.acs.microsoft.com`, `SHA256`) before packaging portable ZIPs and Setup payloads, then signs both Setup Installer EXEs.
  - Verifies valid Authenticode signatures AND embedded RFC 3161 `TimeStamperCertificate` (required for Azure Artifact Signing's short-lived certificates) on all 4 final Windows release assets (both Setup EXEs and `FTPDX.exe` extracted from both ZIPs).
  - Installs `.NET 8` runtime conditionally ahead of `.NET 10 LTS` SDK only when `mode == 'azure'` for `artifact-signing-action` CLI compatibility while keeping `.NET 10 LTS` as the active build/publish SDK.
- **Updated Japanese & English Build/Release Guides (`docs/04_BUILD_AND_RELEASE_GUIDE.md`, `docs/en/04_BUILD_AND_RELEASE_GUIDE.md`)** with Azure Artifact Signing OIDC setup instructions.
- **Refreshed `README.md`, `README.en.md`, `README.txt`, and `README.en.txt`** with full current feature coverage (3 OSes, 5 protocols, server-side archiving & Recovery Journal, OS-native keyrings, 374 tests) and a clear code-signing verification-in-progress notice.
- **Preserved all application code and 374 automated regression tests unchanged from v1.1.7**.

## [v1.1.7] - 2026-12-10 (P2 Fix: Bookmark Re-Save During Legacy Migration With Locked Keyring Sibling, 374 Tests)

### Fixed & Improved (P2)
- **[P2-01] Fixed bookmark re-save failure during Linux legacy migration when `.master.meta` does not exist yet and another keyring item is locked (`BookmarkManager.cs`, `PlatformServices.cs`, `MainWindow.cs`)**:
  - Added `BookmarkManager.ResolveEncryptedSecretForSave` and tracked loaded bookmark credential snapshots in `FTPDX.Desktop.MainWindow`: when credentials are unchanged on re-save, the original ciphertext is preserved directly without unnecessary re-encryption or keyring re-querying.
  - Updated `UnixAesGcmSecretProtector` to record keys cryptographically verified via AES-GCM authenticated decryption (`TryUnprotect` for both `enc:v1:aesgcm:` and `enc:v2:`). During legacy migration when another keyring item is locked, `LoadOrInitializePersistentMasterKeyLocked` re-verifies that exact existing key via `LookupKeyringKeyDetailed(verifiedKeyId)`, reuses it without calling `store`, and persists `.master.meta` — while keeping unverified fresh key creation strictly fail-closed.
- **[CI]** Installed `language-pack-ja-base` and exported `LANGUAGE=ja_JP:ja` in the Ubuntu Japanese-locale test step so GNU gettext translations are actively exercised.
- **[Tests]** Added 2 `[Fact]` tests and expanded partial-locked migration coverage in `PlatformServicesTests.cs` (374 total cases: 338 Core on 3 OSes + 36 Windows).

## [v1.1.6] - 2026-12-10 (P1 Localized Linux `stat` Fix, P2 Mixed Locked-Keyring Decryption & Test Isolation, 372 Tests)

### Security & Critical Fixes (P1)
- **[P1] Fixed credential save failure on non-English (e.g. `ja_JP.UTF-8`) Linux locales (`PlatformServices.cs`)**:
  - Replaced GNU `stat %F` translated string matching with locale-independent numeric `st_mode` parsing (`stat -c "%u:%f"` hex on Linux, `stat -f "%u:%p"` octal on macOS, checking `(rawMode & 0xF000) == 0x4000` for `S_IFDIR`) plus `LC_ALL=C` defense-in-depth.
  - Enabled `language-pack-ja` + `ja_JP.UTF-8` in `ubuntu-latest` CI to execute real Secret Service first-store, post-restart decryption, and migration tests under Japanese locale.

### Fixed & Improved (P2)
- **[P2-01]** Allowed decryption (`LookupLinuxSecretServiceDetailed(preferredKeyId)` and `EnumerateAllExistingKeyringKeys()`) to inspect and use readable stdout keys verified by key ID / AES-GCM authentication even when another locked item emits an error on stderr, while keeping new key creation (`preferredKeyId == null`) strictly fail-closed (`PlatformServices.cs`).
- **[P2-02]** Isolated the real Secret Service integration test with a dedicated per-run test attribute (`LinuxSecretToolAppAttributeOverrideForTest = "ftpdx-ci-test-<guid>"`) and strict `IsIsolatedRealSecretServiceTestEnvironment` guards (`FTPDX_ISOLATED_TEST_DBUS=1`, isolated `XDG_DATA_HOME`/`XDG_STATE_HOME` outside `$HOME/.local/*`, non-production attribute) so a user's real `ftpdx` keyring entry can never be cleared (`PlatformServices.cs`, `PlatformServicesTests.cs`, `build-and-release.yml`).
- **[P2-03]** Strengthened CI signature verification to check final release artifacts directly (including `FTPDX.exe` extracted from both Windows portable ZIPs and `FTPDX.app` mounted inside both macOS DMGs) whenever signing Secrets / `REQUIRE_PRODUCTION_SIGNING=true` are configured.
- **[Tests]** Added 3 `[Fact]` tests in `PlatformServicesTests.cs` (372 total cases: 336 Core on 3 OSes + 36 Windows).

## [v1.1.5] - 2026-12-10 (P1 Linux `secret-tool` stderr Regression Fix, Real Secret Service CI Test & P2 Fixes)

### Security & Critical Fixes (P1)
- **[P1] Fixed Linux `secret-tool search --all` misclassifying normal `attribute.*` stderr output as failure (`PlatformServices.cs`)**:
  - Added `HasRealSecretToolStdErr` to distinguish libsecret's normal `attribute.<key> = <val>` lines on stderr from real D-Bus/keyring errors, and updated `ParseSecretToolSearchEntries` to combine stdout item blocks (`secret`, `created`) with stderr `attribute.key_id` tags.
  - Added a real Linux Secret Service CI test step on `ubuntu-latest` (`dbus-run-session` + unlocked `gnome-keyring-daemon` + real `secret-tool`) covering first-time store, post-restart decryption, and legacy keyless migration with coexisting keys.

### Fixed & Improved (P2)
- **[P2-01]** Fixed old+new key coexistence lookup and libsecret timestamp parsing (`PlatformServices.cs`):
  - Enumerates every item from `secret-tool search --all` individually and matches each item's computed key ID (and enumerates all unlocked keys for legacy v1 decryption), preventing a newer key from shadowing an older key.
  - Added `TryParseSecretToolTimestampTicks` supporting libsecret's `yyyy-MM-dd HH:mm:ss` / ISO-8601 date strings as well as Unix epoch integers.
- **[P2-02]** Removed shared `/tmp` fallback for Linux user-global keyring locks and added strict owner/symlink/`0700` verification (`PlatformServices.cs`):
  - Uses verified `XDG_RUNTIME_DIR` (current UID, non-symlink, `0700`) or falls back strictly to user-private home state directories (`$XDG_STATE_HOME/ftpdx/keyring-locks` / `~/.local/state/ftpdx/keyring-locks`; `~/Library/Application Support/FTPDX/.keyring-locks` on macOS), failing closed via `EnsureUserPrivateLockDirectoryStrict` on UID mismatch, symlink, or permission errors.
- **[Tests]** Added 4 `[Fact]` tests in `PlatformServicesTests.cs` (369 total cases: 333 Core on 3 OSes + 36 Windows, including real `gnome-keyring-daemon` E2E test on Linux CI).

## [v1.1.4] - 2026-12-10 (P1 Non-Destructive Linux Secret Service Key Init, All 4 P2 Fixes & 365 Tests)

### Security & Critical Fixes (P1)
- **[P1] Eliminated Linux Secret Service first-time key overwrite races (`PlatformServices.cs`)**:
  - Added a user-global cross-process lock (`UserGlobalKeyringLockName` -> per-`keyDir` lock) to serialize OS keyring initialization even across distinct config directories.
  - Stored new Linux Secret Service master keys with unique `key_id` attributes (`application=ftpdx, purpose=masterkey, key_id=<keyId8>`) so `secret-tool store` can never overwrite legacy keyless items or concurrently registered keys.
  - Added mandatory post-store re-fetch (`search --all` + `lookup`) to deterministically adopt the canonical existing key (legacy item first, then earliest `created`, then lowest `key_id`) before committing `.master.meta`, and enabled direct `key_id` lookup on decryption.

### Fixed & Improved (All 4 P2 Findings)
- **[P2-01]** Applied `SeparateCaseOnlyUploadCollisions` in `RetryFailedItemsAsync` prior to pre-upload backup and transfer execution so case-colliding upload items blocked initially are never sent via retry on non-S3 servers (`FtpTransferEngine.cs`).
- **[P2-02]** Kept `_isConnecting` active through the initial `LoadRemoteDirectoryAsync` in `FTPDX.Desktop`, guarded `finally` cleanup with monotonic `_connectOpSeq`, and unified all menu/toolbar/drag-and-drop entry guards via `TransferSessionGuard.CanStartRemoteOperation` (`MainWindow.cs`, `FtpTransferEngine.cs`).
- **[P2-03]** Added `spctl --assess` and DMG `codesign --verify` checks for signed macOS releases, added explicit CI warnings on unsigned `v*` tags, updated macOS installation instructions in `README*.md` to standard signed-app steps, and documented signing Secrets + `REQUIRE_PRODUCTION_SIGNING=true` in `docs/04_BUILD_AND_RELEASE_GUIDE*.md`.
- **[P2-04]** Updated leftover `.NET 8` badges/links in `README*.md` and `CONTRIBUTING*.md` to `.NET 10 LTS`, and explicitly documented `.NET 10 Desktop Runtime 10.0.15 or later` for Windows lightweight editions across all README and guide files.
- **[Tests]** Added 4 `[Fact]` tests in `PlatformServicesTests.cs` covering Linux Secret Service lookup-to-store races, user-global locking across config dirs, end-to-end `RetryFailedItemsAsync` collision blocking, and connection transition gating (365 total cases: 329 Core on 3 OSes + 36 Windows).

## [v1.1.3] - 2026-12-09 (All 2 P1 + 9 P2 Fixes: Legacy Key Migration Safety, Avalonia 11.3.23 CVE Fix & .NET 10 Patch Verification)

### Security & Critical Fixes (All 2 P1 Findings)
- **[P1-01] Eliminated legacy master-key overwrite paths during macOS/Linux migration (`PlatformServices.cs`)**:
  - Separated keyring lookup into 4 states (`Found`, `NotFound`, `NotInstalled`, `ErrorOrLocked`); macOS treats only `ErrSecItemNotFound (-25300)` as absent, and Linux cross-checks `secret-tool search --all` before assuming absence.
  - Failed closed on unreadable/corrupt `.master.meta`, locked keyrings, or D-Bus/Keychain errors; on duplicate races (`ErrSecDuplicateItem -25299` or pre-store detection), re-fetches and adopts the existing key without ever overwriting it.
- **[P1-02] Unified Windows installer `WFO1000` fixes (14 `DesignerSerializationVisibility.Hidden` annotations) and CI exit-code checks in the single release source tree**.

### Fixed & Improved (All 9 P2 Findings)
- **[P2-01]** Upgraded Avalonia UI from `11.1.3` to **`11.3.23`** (bringing `Tmds.DBus.Protocol >= 0.21.3` to fix `NU1903` / CVE-2026-39959) and enforced `NuGetAudit=true`, `NuGetAuditLevel=high`, and `WarningsAsErrors` (`NU1903;NU1904`) across all 4 app/core projects.
- **[P2-02]** Enabled `TargetLatestRuntimePatch=true`, passed the runner's latest installed `Microsoft.NETCore.App` 10.0.x patch via `-p:RuntimeFrameworkVersion`, and verified bundled runtime versions in `FTPDX.deps.json` across Windows, macOS, and Linux self-contained builds.
- **[P2-03]** Moved bookmark password & S3 token encryption inside the `try/catch` block in `MainWindow.SaveCurrentBookmarkAsync` so locked keyrings never leak unhandled exceptions.
- **[P2-04]** Updated `CaptureLocalSelectionTargets` for case-sensitive volumes and added `SeparateCaseOnlyUploadCollisions` to detect and block colliding case-only upload targets (`/dir/App.js` vs `/dir/app.js`) across preview, upload, and prepared-job execution for non-S3 protocols.
- **[P2-05]** Guarded `ConnectAsync` and `DisconnectAsync` against overlapping invocations and synchronized toolbar, menu, and macOS `NativeMenu` enabled states.
- **[P2-06]** Declared complete Linux `.deb` runtime `Depends` (ICU, OpenSSL, zlib, ca-certificates, X11, fontconfig), added strict `ldd` failure enforcement, and verified clean `apt-get install ./FTPDX-linux-x64.deb` in CI.
- **[P2-07]** Added `packaging/macos/entitlements.plist` (.NET JIT Hardened Runtime entitlements), switched to inside-out `codesign` (without deprecated `--deep`), added Windows `Get-AuthenticodeSignature` checks, and added an optional `REQUIRE_PRODUCTION_SIGNING=true` CI gate.
- **[P2-08]** Shared plan-scoped `DirectoryEntryLookupCache` across `ScanRecursiveAsync`, `BuildDownloadPreviewAsync`, `DownloadFilteredAsync`, and `RetryFailedItemsAsync` while preserving live disk checks at commit time.
- **[P2-09]** Updated `packaging/macos/Info.plist` `LSMinimumSystemVersion` to `14.0` (macOS 14+ per .NET 10 support policy) and aligned all `docs/` and `README*` files to `.NET 10 LTS`.
- **[Tests]** Added 5 `[Fact]` tests in `PlatformServicesTests.cs` (361 total cases: 325 Core on 3 OSes + 36 Windows).

## [v1.1.2] - 2026-12-09 (All 3 P1 + 14 P2 Audit Fixes, .NET 10 LTS Migration & Production Hardening)

### Security & Critical Fixes (All 3 P1 Findings)
- **[P1-01] Bound upload & preview targets strictly to confirmed session & directory on macOS/Linux (`MainWindow.cs`, `FtpTransferEngine.cs`)**: Ported `_remoteLoadedSessionId`, `_remoteLoadedPath`, `IsRemoteViewBoundToActiveSession`, and `TransferSessionGuard.CanProceedWithConfirmedTarget` so confirmation target and execution target can never diverge.
- **[P1-02] Blocked uploads when pre-upload backup is enabled with an empty/invalid destination (`MainWindow.cs`, `FtpTransferEngine.cs`)**: Added `UploadBackupConfigValidator.TryValidate` and `TryPrepareUploadBackupConfigAsync` across upload, preview execution, and retry.
- **[P1-03] Hardened Unix master key persistence, concurrency, and failure protection (`PlatformServices.cs`, `BookmarkManager.cs`, `MainWindow.cs`)**: Introduced key-tagged `enc:v2:<source>:<keyId8>:<base64>` format (v1 compatible), serialized key creation with `CrossProcessLock` + `.master.meta` source pinning, and added `TryUnprotect` to preserve undecryptable ciphertext and alert the user.

### Fixed & Improved (All 14 P2 Findings + Node 24 CI)
- **[P2-01]** Migrated all 6 projects, build scripts, and CI workflows from EOL .NET 8 to **.NET 10 LTS** (`net10.0` / `net10.0-windows`).
- **[P2-02]** Preserved case-distinct files (`App.js` vs `app.js`) on case-sensitive filesystems via `DeduplicateLocalSelectionTargets`.
- **[P2-03]** Restored bookmark `InitialRemoteDir` automatically on connect in `FTPDX.Desktop`.
- **[P2-04]** Enforced server-side archive security confirmation on upload retries.
- **[P2-05]** Added `menu.cmd.confirm_overwrite` toggle to re-enable upload overwrite prompts in `FTPDX.Desktop`.
- **[P2-06]** Prompted explicitly to abort or continue undecrypted when canceling FFFTP INI master-password retry.
- **[P2-07]** Applied a single end-to-end async timeout across stdout/stderr reading and process exit in `TryRunCommandBounded`.
- **[P2-08]** Replaced macOS `/usr/bin/security -w` CLI calls with direct `Security.framework` P/Invoke (`SecKeychainFindGenericPassword` / `SecKeychainAddGenericPassword`) so master keys never appear in process arguments.
- **[P2-09 / P2-10]** Added exclusive left/right pane checkbox selection and $O(N)$ batched Select All via `_suppressItemCheckEvents`.
- **[P2-11]** Added `DirectoryEntryLookupCache` during download planning/preview to eliminate repeated parent-directory disk enumerations while keeping live commit checks.
- **[P2-12]** Blocked closing `MainWindow` during active remote mutations (delete/rename/mkdir) and recovery operations.
- **[P2-13]** Declared explicit native runtime `Depends` in Linux `.deb` control metadata and added `ldd` audit output in CI.
- **[P2-14 / CI]** Added optional Secret-gated macOS Developer ID signing/notarization and Windows Authenticode signing steps, and upgraded all GitHub Actions to Node 24 releases (`checkout@v6`, `setup-dotnet@v5`, `upload-artifact@v6`, `download-artifact@v7`, `action-gh-release@v3`).
- **[Tests]** Added 6 `[Fact]` tests in `PlatformServicesTests.cs` (356 total cases: 320 Core on 3 OSes + 36 Windows).

## [v1.1.1] - 2026-12-09 (Cross-Platform Audit Fixes & Step 3 Feature Parity)

### Critical Cross-Platform Fixes
- **[P1] Fixed case-sensitive filesystem (Linux `ext4`) file-vs-directory cross-session collision detection (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - Updated `HasDirConflict`, `HasLocalDirConflict`, and `HasConflictAt` to cross-check `ownershipIndex` file/directory owners and use `EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive }`, guaranteeing consistent separation between `/App` (file) and `/app/index.php` (directory) across Windows, macOS, and Linux.
- **[P2] Isolated Unix lock files into `.locks/` with canonical paths (`src/FTPDX.Core/Platform/PlatformServices.cs`)**:
  - Normalized `UnixFileCrossProcessLock.ResolveLockFilePath` under `<dir>/.locks/` via `Path.GetFullPath`, keeping data directories clean and slot keys consistent.
- **[P2] Fixed opening folders containing spaces on macOS/Linux (`src/FTPDX.Desktop/MainWindow.cs`)**:
  - Switched `OpenInOsFileManager` to `ProcessStartInfo.ArgumentList.Add(path)`.
- **[P2] Fixed Avalonia `ListBox` checkbox synchronization & added SFTP UI-thread deadlock guard (`src/FTPDX.Desktop/MainWindow.cs`)**:
  - Switched pane checkboxes to two-way `Binding` and guarded `confirmSftp` with `Dispatcher.UIThread.CheckAccess()`.

### Added (Complete Windows Parity, Packaging Verification & Docs)
- Added password show/hide toggle, local/remote Select All buttons, clickable column sorting (Name/Type/Size/Modified), Open Backup Folder & Open Server Trash Folder actions, startup menu checkmark, `ConfirmResolvedUnknownTargetsAsync` integration for upload/retry, and FFFTP INI custom master-password retry loop.
- Added `Icon=network-transmit-receive` to `ftpdx.desktop`, CI output checks (`test -s` / `dpkg-deb --info`), macOS/Linux installation guides in `README.md`/`README.en.md`, and 2 new `[Fact]` tests in `PlatformServicesTests.cs` (350 total cases: 314 Core on 3 OSes + 36 Windows).

## [v1.1.0] - 2026-12-09 (Step 2: Avalonia UI 11 Desktop Client for macOS / Linux & 3-OS Release Pipeline)

### Added (macOS / Linux Avalonia UI Desktop Client — Windows WinForms Preserved 100%)
- **Implemented cross-platform desktop UI `src/FTPDX.Desktop` (Avalonia UI 11.1.3 / MIT) for macOS & Linux**:
  - Shared `ThemePalette` (`src/FTPDX.Core/ThemePalette.cs`) ensures identical Light/Dark HEX colors and byte formatting between Windows WinForms and Avalonia UI.
  - `MainWindow.cs`: Menu bar + macOS `NativeMenu`, prefix bookmark search (`Cmd+B`/`Ctrl+B`), all 8 protocol modes (FTP/FTPS/SFTP/WebDAV/Amazon S3), dual-pane file browsing, OS file manager integration (`open` / `xdg-open`), drag-and-drop (local folder selection & quick upload), parallel transfer progress, live logs, retryable failure list (`DL-UNSUP` safe handling), live JA/EN & custom JSON language switching, and OS startup toggling.
  - `DesktopDialogs.cs`: Full workflow dialogs for protocol advanced settings, SFTP TOFU host key confirmation & known-hosts manager, transfer preview, upload overwrite confirmation, server-side old-file archive settings (with security acknowledgement), pending recovery inspection/export/restore/delete/unlock, and FFFTP-compatible INI import/export.
- **3-OS Packaging & GitHub Actions Release Automation (`.github/workflows/build-and-release.yml`)**:
  - **Windows (existing WinForms + Setup unchanged)**: 4 release assets (`light.zip`, `standalone.zip`, `Setup-light.exe`, `Setup-standalone.exe`).
  - **macOS (new self-contained Avalonia `.app` / `.dmg`)**: `FTPDX-macos-arm64.dmg` (Apple Silicon) and `FTPDX-macos-x64.dmg` (Intel) using `packaging/macos/Info.plist`.
  - **Linux (new self-contained Avalonia `.deb` / `.tar.gz`)**: `FTPDX-linux-x64.deb` and `FTPDX-linux-x64.tar.gz` using `packaging/linux/ftpdx.desktop`.
  - Automatically generates `SHA256SUMS.txt` and attaches all 9 files to GitHub Releases. Updated `THIRD_PARTY_NOTICES.md` with Avalonia UI 11.1.3 (MIT).
- **[Tests]** Added 4 `[Fact]` tests in `PlatformServicesTests.cs` (bringing total suite to 348 cases: 312 cross-platform Core cases on 3 OSes + 36 Windows cases).

## [v1.0.0] - 2026-12-09 (Step 1: Cross-Platform `FTPDX.Core` Extraction & 3-OS CI Matrix)

### Architecture & Cross-Platform Foundation (Step 1)
- **Extracted OS-independent `src/FTPDX.Core` (`net8.0`) while preserving 100% Windows WinForms parity**:
  - Moved transfer engine, multi-protocol clients (FTP/FTPS/SFTP/WebDAV/Amazon S3), recovery journal, download ownership map, bookmarks, FFFTP INI migrator, settings, localization, and `LogSanitizer` into `FTPDX.Core` (`net8.0`), referenced by the existing Windows WinForms app (`FTPDX.csproj`) and `FTPDX.sln`.
- **Abstracted all 5 OS-specific dependencies in `PlatformServices` (`src/FTPDX.Core/Platform/PlatformServices.cs`)**:
  1. **`IAppDataPathProvider`**: Windows `%APPDATA%\FTPDX`, macOS `~/Library/Application Support/FTPDX`, Linux `$XDG_CONFIG_HOME/ftpdx` (`~/.config/ftpdx`) with `0700`/`0600` POSIX permissions on Unix.
  2. **`ICrossProcessLock`**: Windows named `Mutex` (`Local\FTPDX.*`, unchanged) and Unix reentrant `Monitor` + OS-kernel exclusive file lock (`FileStream` + `FileShare.None` / `flock`).
  3. **`ISecretProtector`**: Windows DPAPI (100% existing `bookmarks.json` compatible) and macOS Keychain / Linux `libsecret` + `AesGcm` (`enc:v1:aesgcm:...`) with PBKDF2 master password support and `0600` key-file fallback for headless environments.
  4. **`IPlatformPathService`**: Cross-OS portable filename sanitization, live directory case-sensitivity detection, and strict symlink validation allowing only macOS SIP system links (`/var`, `/tmp`, `/etc` -> `private/*`).
  5. **`IStartupManager`**: Windows registry (`WindowsStartupProvider.cs` via `[ModuleInitializer]`), macOS LaunchAgents plist, and Linux XDG `.desktop` autostart.
- **3-OS GitHub Actions Matrix & Split Test Suites (344 total test cases)**:
  - `tests/FTPDX.Core.Tests` (`net8.0`, 314 cases including 8 new `PlatformServicesTests`) runs on **`windows-latest`, `macos-latest`, and `ubuntu-latest`**.
  - `tests/FTPDX.Tests` (`net8.0-windows`, 30 cases covering `InstallerEngine`, Windows DPAPI, and Registry startup) runs on `windows-latest` alongside the 4 Windows release assets.

## [v0.9.9] - 2026-12-09

### Fixed & Improved (P2-01 Fix + 334 xUnit Test Cases)
- **[P2-01] Replaced hardcoded UTF-8 HTTP body decoding with BOM- and `Content-Type` `charset`-aware decoding (`RemoteStorageClients.cs`)**:
  - Added `HttpStreamTransferHelper.DecodeBufferedHttpBodyString` inside `ReadStringWithIdleReadTimeoutAsync`, preserving all idle timeout, 64 KB error cap, and user-cancellation guarantees while accurately decoding UTF-8, UTF-8 with BOM, UTF-16 LE, UTF-16 BE, UTF-32, and explicit HTTP `charset` headers (e.g., `iso-8859-1`, `shift_jis`).
  - Stripped BOM bytes cleanly prior to XML parsing so RFC 4918 WebDAV servers returning UTF-16 or BOM-prefixed XML work reliably.
- **[Tests]** Added 2 `[Fact]` tests covering UTF-8, UTF-8 BOM, UTF-16 LE, UTF-16 BE, ISO-8859-1, and end-to-end local HTTP WebDAV UTF-16 LE/BE `PROPFIND` listings (bringing `SafetyAndRecoveryTests.cs` to 223 `[Fact]` + 12 `[Theory]` = 334 test cases).

## [v0.9.8] - 2026-12-09

### Fixed & Improved (P2-01 Fix — Unified HTTP Timeout & Cancellation Handling Across WebDAV & S3 + 332 xUnit Test Cases)
- **[P2-01] Removed fixed 30-minute upload cutoff and unified timeout vs. user-cancellation handling across all WebDAV and S3 HTTP operations (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**:
  - Set `HttpClient.Timeout = Timeout.InfiniteTimeSpan` on both `WebDavRemoteStorageClient` and `S3RemoteStorageClient` so all timeouts are managed centrally by `HttpStreamTransferHelper`.
  - Added `HttpStreamTransferHelper.SendUploadWithIdleTimeoutAsync` with per-chunk send-activity callbacks on `ProgressStreamContent` (default 60s idle write timeout + 120s post-upload response wait), allowing active large uploads exceeding 30 minutes to complete uninterrupted while converting stalls into retryable `IOException(TimeoutException)`.
  - Routed all remaining WebDAV/S3 HTTP requests (`PROPFIND`, `OPTIONS`, `MKCOL`, `DELETE`, `MOVE`, `ListBuckets`, `ListObjectsV2`, `HeadObject`, `CopyObject`) through `SendRequestWithTimeoutAsync` and `ReadStringWithIdleReadTimeoutAsync` so timeouts never leak as `OperationCanceledException`.
  - Tightened `FtpTransferEngine.ExecuteWithRetryAsync` and `ScanRecursiveAsync` to only treat `OperationCanceledException` as user cancellation when `ct.IsCancellationRequested` is true.
- **[Tests]** Added 4 real-socket local HTTP server integration `[Fact]` tests covering stalled WebDAV/S3 uploads, active slow uploads exceeding the idle window, user cancellation during upload, and stalled `PROPFIND` retry (bringing `SafetyAndRecoveryTests.cs` to 221 `[Fact]` + 12 `[Theory]` = 332 test cases).

## [v0.9.7] - 2026-12-09

### Fixed & Improved (P2-01 Fix + 328 xUnit Test Cases)
- **[P2-01] Applied idle read timeout, body size cap, and user-cancellation propagation to S3 error response handling (`RemoteStorageClients.cs`)**:
  - Added `HttpStreamTransferHelper.ReadBoundedStringWithIdleReadTimeoutAsync` (default 60s idle timeout, 64 KB cap) and wired it into `S3RemoteStorageClient.ThrowIfS3ErrorAsync`.
  - If an S3 server or proxy stalls while sending an error XML body (e.g., HTTP 503 or 403), FTPDX now times out cleanly and falls back to HTTP status classification (retrying transient 5xx errors and failing closed on 4xx/auth errors) instead of hanging indefinitely.
  - Preserved user-initiated `OperationCanceledException` during error body reads so cancellations propagate immediately without being converted into retryable server errors.
- **[Tests]** Added 3 `[Fact]` tests including real-socket local HTTP server tests for stalled 503/403 S3 error XML and user cancellation (bringing `SafetyAndRecoveryTests.cs` to 217 `[Fact]` + 12 `[Theory]` = 328 test cases).

## [v0.9.6] - 2026-12-09

### Fixed & Improved (P2-01 Fix + 325 xUnit Test Cases)
- **[P2-01] Added idle read timeout for stalled WebDAV and Amazon S3 downloads (`RemoteStorageClients.cs`)**:
  - Added `HttpStreamTransferHelper` (default 60s per-read idle timeout) and applied it to response header receipt and response body streaming in both `WebDavRemoteStorageClient.DownloadFileAsync` and `S3RemoteStorageClient.DownloadFileAsync`.
  - Stalled connections throw retryable `IOException` wrapping `TimeoutException` (distinct from user-initiated `OperationCanceledException`) so `ExecuteWithRetryAsync` reconnects and retries cleanly, while actively streaming large files continue indefinitely without triggering a whole-transfer timeout.
- **[Tests]** Added 3 real-socket local HTTP server integration `[Fact]` tests (bringing `SafetyAndRecoveryTests.cs` to 214 `[Fact]` + 12 `[Theory]` = 325 test cases).

## [v0.9.5] - 2026-12-09

### Fixed & Improved (All 2 P2 Findings + 322 xUnit Test Cases)
- **[P2-01] Validated self-directory status inside WebDAV `Depth: 1` PROPFIND 207 responses instead of treating errors as empty folders (`RemoteStorageClients.cs`)**:
  - Updated `ParsePropfindDetailedXml` and `ParsePropfindListingDetailedXml` to inspect the requested directory's own `<d:response>` before excluding it from child items, throwing appropriate authentication/protocol/I/O exceptions on self `401`/`403`/`404`/`423`, missing self responses, or unconfirmed collection types.
- **[P2-02] Preserved unknown-type WebDAV entries in scan error reporting when folder extraction filter is active (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**:
  - Added `bool IsTypeUnknown = false` to `UnsupportedRemoteEntry`, marked non-trailing-slash failed WebDAV children and missing-`resourcetype` children as `IsTypeUnknown: true`, and updated `RecordUnsupportedListingEntriesAsScanErrors` so only confirmed regular files are skipped outside target filter folders while confirmed directories and unknown-type items are always reported.
- **[Tests]** Added 4 `[Fact]` tests (bringing `SafetyAndRecoveryTests.cs` to 211 `[Fact]` + 12 `[Theory]` = 322 test cases).

## [v0.9.4] - 2026-12-09

### Fixed & Improved (All 3 P2 Findings + 318 xUnit Test Cases)
- **[P2-01] Excluded unsupported S3 keys from automatic retry expansion and preserved bucket context in multi-bucket mode (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`)**:
  - Added `TransferJobKind.UnsupportedRemoteEntry` and `PartitionRetryItemsWithUnsupported` so unsupported keys (e.g., `/data//`) are never retried as `DirectoryScan` (preventing path normalization to `/data`), displayed them as `DL-UNSUP` in the Failed list, and preserved `<bucket>/<key>` in `ParseListObjectsV2XmlDetailed` when `includeBucketInFullName` is true.
- **[P2-02] Reported WebDAV child resources with failed attribute retrieval (e.g., 403) or unknown `resourcetype` instead of silently dropping them (`RemoteStorageClients.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Implemented `LastListingUnsupportedEntries` and `ParsePropfindListingDetailedXml` on `WebDavRemoteStorageClient` so inaccessible or unknown-type children surface in logs, the status bar, and batch download `scanErrors`.
- **[P2-03] Detected and reported non-empty trailing-slash S3 objects instead of treating them as 0-byte folder markers (`RemoteStorageClients.cs`)**:
  - Parsed `<Size>` before checking `key.EndsWith('/')` in `ParseListObjectsV2XmlDetailed`; 0-byte folder markers remain cleanly ignored while trailing-slash objects with `Size > 0` are explicitly recorded as `UnsupportedRemoteEntry`.
- **[Tests]** Added 5 `[Fact]` tests (bringing `SafetyAndRecoveryTests.cs` to 207 `[Fact]` + 12 `[Theory]` = 318 test cases).

## [v0.9.3] - 2026-12-09

### Security & Critical Fixes (1 P1 Fix)
- **[P1-01] Automatic, tamper-verified migration for legacy v0.9.0 S3 & WebDAV recovery journals and download ownership maps (`UploadRecoveryJournal.cs`, `FtpTransferEngine.cs`)**:
  - Added `TryParseLegacyV090MultiProtocolResourceKey` and `MigrateLegacyV090MultiProtocolEntryInPlace` to detect legacy v0.9.0 S3 (5-field bucket-embedded) and WebDAV (4-field basePath-embedded) `ResourceKey` records.
  - After passing full SHA-256 and generation anti-rollback checks inside the cross-process mutex, automatically expands bucket/basePath prefixes across all entry paths (`RemotePath`, `SecondaryRemotePath`, `TempRemotePath`, `OldRemotePath`, `StagedCurrentMainRemotePath`, `StagedCurrentMainHistory`) and persists the upgraded format idempotently.
  - Also added `DownloadPathOwnershipMap.TryMigrateLegacyV090MultiProtocolSourceKey` to automatically migrate v0.9.0 S3/WebDAV entries in `download_path_map.json`/WAL after integrity verification so folder reuse and same-size skips continue seamlessly across upgrades.

### Fixed & Improved (2 P2 Fixes + 310 xUnit Test Cases)
- **[P2-02] Separated WebDAV property-level 404 (`<d:propstat>`) from resource-level 404 (`RemoteStorageClients.cs`)**:
  - Added `IsResourceNotFound` on `WebDavPropfindItem` plus `ClassifySinglePropfindFileExistence` / `ClassifySinglePropfindDirectoryExistence` so missing-property 404 responses safely return `Unknown` rather than `NotFound`.
- **[P2-03] Explicit reporting, download failure aggregation, and pre-delete validation for unsupported S3 keys (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`, `MainForm.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Introduced `UnsupportedRemoteEntry` and `ParseListObjectsV2XmlDetailed` to warn users in logs and the status bar whenever keys containing `//` or `.`/`..` are excluded from listing.
  - Aggregated unsupported keys into `scanErrors` (`RecordUnsupportedListingEntriesAsScanErrors`) during batch downloads and previews so skipped objects are never silently missed.
  - Added upfront `ValidateS3KeysForBatchDelete` in `S3RemoteStorageClient.DeleteDirectoryAsync` before deleting any object.
- **[Tests]** Added 7 `[Fact]` tests (bringing `SafetyAndRecoveryTests.cs` to 202 `[Fact]` + 12 `[Theory]` = 313 test cases).

## [v0.9.2] - 2026-12-09

### Security & Critical Fixes (2 P1 Fixes)
- **[P1-01] Unified canonical-path matching across S3/WebDAV download ownership, same-size skip, and directory reuse (`FtpTransferEngine.cs`)**:
  - Updated `IsSameSizeLocalFile`, `ShouldSkipSameSizeDownload*`, `CaptureInitialDownloadStartState`, and `DeduplicateAndResolveDownloadCollisions` to match canonical remote paths consistently with `CommitDownloadedFileAtomically`.
  - Aligned prefix offsets in `ResolveDownloadLocalPathWithOwnershipMap` and `RemoteDirectoryLocalPathMapper` (`remoteDirPrefixBase`) so pinned S3 buckets and WebDAV base paths reuse their confirmed local folders and same-size skips without spurious `_<hash>` aliasing.
- **[P1-02] Fixed S3 final-swap residual-temp recovery with server archiving and fail-closed S3 `DirectSwapPending` recovery (`FtpTransferEngine.cs`)**:
  - Kept `journal.State = Swapped` when final-swap temp cleanup is deferred so auto-recovery preserves server-side `.bak`/trash archives while cleaning residual `TEMP` cleanly instead of escalating to `ManualReviewRequired`.
  - Updated `RecoverSinglePendingUploadCoreAsync` to protect S3 `DirectSwapPending` entries as `ManualReviewRequired` when both `MAIN` and `TEMP` coexist.

### Fixed & Improved (3 P2 Fixes + 306 xUnit Test Cases)
- **[P2-03]** Added strict `CheckMainExistsAsync` validation in post-archive-reservation recheck when `GetVerifiedRemoteSizeAsync` returns `-1`.
- **[P2-04]** Prioritized exact-case (`Ordinal`) self matching in `WebDavRemoteStorageClient.ParsePropfindDetailedXml` and added safe `PROPFIND Depth: 0` trailing-slash retry on `301`/`302`/`307`/`308` redirects.
- **[P2-05]** Added destination prefix collision guard (`409`) and unsupported-key pre-validation (`400`) before S3 virtual folder renames.
- **[Tests]** Added 5 `[Fact]` tests (bringing `SafetyAndRecoveryTests.cs` to 195 `[Fact]` + 12 `[Theory]` = 306 test cases).

## [v0.9.1] - 2026-12-09

### Security & Critical Fixes (All 2 P1 Findings)
- **[P1-01] Strictly separated S3 single-object vs virtual-folder renames (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**:
  - Extended `IRemoteStorageClient.RenameAsync` with `bool? isDirectory = null`, propagated the UI selection type through `FtpTransferEngine.RenameAsync`, and added `ResolveS3RenameTargetIsDirectory` so renaming a virtual folder never touches a coexisting object of the same name (and ambiguous `null` calls fail closed with 409).
- **[P1-02] Unified recovery, locking, and ownership tracking across S3 bucket modes and WebDAV base paths (`FtpTransferEngine.cs`, `MainForm.cs`)**:
  - Separated connection-config `BuildSiteKey` from server-level `BuildResourceKey` and mapped virtual paths via `ToCanonicalRemotePath` / `TryToVirtualRemotePath` so the same physical S3 object or WebDAV file shares recovery journal locks and ownership regardless of bucket pinning or base path configuration.

### Fixed & Improved (All 7 P2 Findings + 301 xUnit Test Cases)
- **[P2-03]** Added structured `CopyObject` XML/ETag/size verification (`ParseCopyObjectResultXml`), `RemoteRenameCopySucceededDeleteFailedException` handling (recording `TempPendingCleanup` / `CommitStateUnknown` instead of misclassifying as unswapped), and fail-closed S3 handling in `VerifyDirectSwapOutcomeAsync`.
- **[P2-04]** Added `ValidateMultiStatusMutationResponse` for WebDAV 207 DELETE/MOVE partial failures and `ParsePropfindDetailedXml` to reject non-200 `propstat` fallbacks and unknown attributes.
- **[P2-05]** Hardened `SftpKnownHostsStore` to fail closed on corrupt/unreadable files (`LoadStrictUnlocked`) and prevent concurrent first-time key overwrites (`TryTrustIfUnchanged`).
- **[P2-06]** Added `ShouldEnablePreemptiveBasicAuth` so WebDAV never sends Basic credentials after Digest authentication succeeds.
- **[P2-07]** Restricted `FfftpIniMigrator.ExportToIni` to FTP/FTPS bookmarks, returning `IniExportResult` and informing the user of excluded SFTP/WebDAV/S3 entries.
- **[P2-08]** Added `ValidateS3ObjectKeySupported` and exact single-trailing-slash trimming in `ParseListObjectsV2Xml` so `//` and `./..` S3 keys are never silently collapsed.
- **[P2-09]** Added post-archive-reservation `MAIN` size/existence recheck and re-backup in `ExecuteSafeUploadCoreAsync` before staging rename.
- **[Tests]** Added 9 `[Fact]` tests (bringing `SafetyAndRecoveryTests.cs` to 190 `[Fact]` + 12 `[Theory]` = 301 test cases).

## [v0.9.0] - 2026-12-09

### Added (Multi-Protocol Support: SFTP (SSH), WebDAV (HTTPS/HTTP), and Amazon S3 / S3-Compatible)
- **[Unified Multi-Protocol Engine]** Introduced `IRemoteStorageClient` (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`) bringing FTPDX's atomic safe uploads, rollback, server-side old file archiving, PC pre-upload backups, and download ownership protection to all 8 connection modes:
  - **SFTP (SSH)** (`SSH.NET 2026.0.1`, MIT): Password, keyboard-interactive, and private key authentication (with passphrase), 64 KB chunked progress transfers, `SftpKnownHostsStore` SHA-256 TOFU host-key verification with MITM mismatch blocking, and a trusted SSH host key manager dialog.
  - **WebDAV (HTTPS / HTTP)** (zero extra dependencies using .NET `HttpClient` + XML): Basic/Digest auth, `PROPFIND`/`MKCOL`/`GET`/`PUT`/`MOVE`/`DELETE`/`OPTIONS`, and custom base paths (Nextcloud, ownCloud, Apache `mod_dav`, etc.).
  - **Amazon S3 / S3-Compatible** (zero extra dependencies using .NET `HttpClient` + AWS SigV4): Supports AWS S3, Cloudflare R2, MinIO, Wasabi, and other S3-compatible services with optional bucket pinning or bucket listing, automatic/forced Path-Style URLs, DPAPI-encrypted STS session tokens, paginated `ListObjectsV2`, verified `CopyObject` renames, and SHA-256 signed streaming transfers.
- **[Adaptive UI/UX & Bookmarks]** (`MainForm.cs`, `BookmarkManager.cs`, `LocalizationManager.cs`, `lang/*.json`):
  - Automatically switches default ports (21/990/22/443/80), field labels, and placeholders per protocol, while revealing a compact protocol-specific options bar only for SFTP, WebDAV, and S3 (keeping FTP/FTPS clean).
  - Persists all protocol-specific fields in `bookmarks.json` with full backward compatibility and protocol-scoped `ResourceKey` / `SiteKey` isolation (`sftp:`, `webdav:`, `s3:`).
- **[Tests]** Added 10 `[Fact]` tests (bringing `SafetyAndRecoveryTests.cs` to 181 `[Fact]` + 12 `[Theory]` = 292 test cases).

## [v0.8.2] - 2026-12-08

### Security & Critical Fixes (P1: 1 Finding)
- **[P1-01] Separated remote archive candidate reservation from recovery target commitment to prevent false restores on mid-reservation crashes (`UploadRecoveryJournal.cs`, `FtpTransferEngine.cs`)**:
  - Replaced direct `OldRemotePath` writes with two-phase cross-process Mutex operations: `TryReserveArchiveCandidatePathStrict` (reserves exclusively in `SecondaryRemotePath` while keeping `OldRemotePath` untouched and `State = TempUploaded`), `TryCommitReservedOldRemotePathStrict` (atomically promotes to `OldRemotePath` + `OldStagedPending` only after server `NotFound` verification), and `ClearReservedArchiveCandidatePathStrict`.

### Fixed & Improved (All 2 P2 Findings + 282 xUnit Test Cases)
- **[P2-02] Scoped remote archive security acknowledgments per FTP connection (`ResourceKey`) and case-sensitive trash path (`AppSettings.cs`, `FtpTransferEngine.cs`, `MainForm.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Added `AppSettings.AcknowledgedRemoteArchiveScopes` and `BuildRemoteArchiveAckScopeKey` using `StringComparison.Ordinal` so confirmations never leak across different hosts, ports, users, or case-distinct Linux folders (`/Private` vs `/private`), and displayed the target server in the warning dialog.
- **[P2-03] Shared batch-created trash directory state across workers so hidden files (`.htaccess`) archive cleanly in the same batch (`FtpTransferEngine.cs`)**:
  - Added `RemoteArchiveBatchContext` to track directories newly created by the current upload batch while preserving strict fail-closed protection for pre-existing trash directories.
- **[Tests]** Added 3 `[Fact]` tests (bringing `SafetyAndRecoveryTests.cs` to 171 `[Fact]` + 12 `[Theory]` = 282 test cases).

## [v0.8.1] - 2026-12-08

### Security & Critical Fixes (All 2 P1 Findings)
- **[P1-01] Added explicit security risk confirmation and upload warnings for server-side old file archiving in public web folders (`AppSettings.cs`, `FtpTransferEngine.cs`, `MainForm.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Added `RequiresRemoteArchiveSecurityConfirmation` and `EnsureRemoteArchiveSecurityAcknowledged` across the action bar, settings dialog, and upload preparation paths—requiring explicit user confirmation (default No) when first enabling `RenameInPlace` (`.bak` is not access control and may expose raw PHP/config source code or be executed) and whenever a new/changed `MoveToTrashDir` path is configured (FTP `/` may be the public HTTP root).
  - Added concise security warnings to the upload confirmation dialog and updated the settings tip.
- **[P1-02] Unified cross-process archive destination conflict check and reservation inside the existing recovery journal Mutex (`UploadRecoveryJournal.cs`, `FtpTransferEngine.cs`)**:
  - Added `UploadRecoveryJournal.TryReserveOldRemotePathStrict` and called it inside `ResolveUniqueRemoteArchiveDestinationAsync` before server existence checks so concurrent FTPDX processes never claim the same remote archive destination.

### Fixed & Improved (All 2 P2 Findings + 279 xUnit Test Cases)
- **[P2-03] Distinguished newly created vs pre-existing trash directories for hidden-file checks and added unique batch tags (`FtpTransferEngine.cs`)**:
  - Changed `EnsureRemoteDirectoryAsync` to return `Task<bool>` (`true` = newly created empty dir, `false` = pre-existing dir) so hidden files in pre-existing trash directories retain strict non-MLST verification (`Unknown` fails closed).
  - Added `BuildRemoteArchiveBatchTag()` (`yyyyMMdd_HHmmss_<6hex>`) to prevent same-second batch collisions.
- **[P2-04] Enforced UTF-8 byte-length truncation with deterministic hashes for multibyte archive filenames (`FtpTransferEngine.cs`)**:
  - Added Rune-aware `TruncateUtf8Safe` and UTF-8 byte-bounded `BuildBoundedBackupFileNameWithTrailingSuffix` / `BuildBoundedRemoteArchiveFileNameWithSuffix` (`<= 240` UTF-8 bytes) so long Japanese/emoji filenames rename cleanly on Linux (255-byte `NAME_MAX`) without truncation collisions.
- **[Tests]** Added 5 `[Fact]` tests (bringing `SafetyAndRecoveryTests.cs` to 168 `[Fact]` + 12 `[Theory]` = 279 test cases).

## [v0.8.0] - 2026-12-08

### Added (Server-side Old File Auto-Archive Before Overwrite — FTP & FTPS)
- **[Server-side Old File Auto-Archive]** Added 3 configurable modes to automatically preserve overwritten files on the remote server (`FtpTransferEngine.cs`, `MainForm.cs`, `AppSettings.cs`, `BookmarkManager.cs`):
  - **Off (default)**: Standard atomic overwrite without keeping old files on the server.
  - **Rename in place (`RenameInPlace`)**: Renames existing files to `<filename>.YYYYMMDD_HHMMSS.bak` (with `_2.bak` collision numbering and 240-char cap) before placing the new file.
  - **Move to server trash (`MoveToTrashDir`)**: Moves existing files into a configured trash folder (default `/.ftpdx_trash`) preserving batch timestamp and original folder hierarchy (e.g., `/.ftpdx_trash/20261208_195730/public_html/index.php`).
- **[Safety & Recovery Integration]**:
  - Automatically bypasses direct overwrite rename when archiving an existing file, rolls back cleanly from the archived path on swap failure, and protects user archive files from deletion during `Swapped` crash auto-recovery (`IsManagedInternalOldTempPath`) while keeping `UploadJournalDocument` SchemaVersion=3 intact.
  - Strictly validates trash paths (blocking `/`, `..`, `\`, control chars), blocks recursive uploads into the trash directory, and prevents concurrent archive path collisions across parallel workers.
- **[UI/UX & Persistence]**:
  - Added compact action-bar controls (mode dropdown, trash folder field, Options dialog with live destination preview and instant validation, and one-click Trash folder navigation), Command menu entries, Upload confirmation status display, per-bookmark & app-wide persistence, and full JA/EN localization.
- **[Tests]** Added 10 `[Fact]` tests (bringing `SafetyAndRecoveryTests.cs` to 163 `[Fact]` + 12 `[Theory]` = 274 test cases).

## [v0.7.32] - 2026-12-08

### Security & Critical Fixes (P1: 1 Finding)
- **[P1-01] Unified download start-existence capture into a single snapshot so external-file protection cannot be bypassed by dual checks (`FtpTransferEngine.cs`)**:
  - Added `CaptureInitialDownloadStartState` in `ExecuteJobsAsync` to load `DownloadOwnershipIndex` once and capture both `RequireNonOverwriteAtStart` and `PreexistingLocalPathsPerJob` in a single pass without checking `File.Exists(job.LocalPath)` twice.
  - Added fail-safe `IsTrustedPreexistingAtStart` in both `CommitDownloadedFileAtomically` and `ResolveDownloadLocalPathWithOwnershipMap` so any contradiction where `candidateExistedBeforeDownload == false` always favors safety and persists `ExternalFileOwnerSentinel`.

### Fixed & Improved (P2: 1 Finding + 264 xUnit Test Cases)
- **[P2-02] Resolved file-vs-directory name collisions (both case-insensitive and sanitization-hash collisions) across downloads and backups (`FtpTransferEngine.cs`)**:
  - Extended `RemoteDirectoryLocalPathMapper` with reserved-file tracking (`RegisterReservedFilePath` / `IsReservedDirectoryPath` / `IsReservedFilePath`) and `File.Exists` checks, and updated `EnsureUniqueLocalPath`, `ResolveDownloadLocalPathWithOwnershipMap`, `BuildUniqueBackupDestinationPath`, `DeduplicateAndResolveDownloadCollisions`, and `BuildDownloadPreviewAsync` to separate colliding files and folders in either order and across sessions.
- **[Tests]** Added 3 new `[Fact]` tests (bringing `SafetyAndRecoveryTests.cs` to 153 `[Fact]` + 12 `[Theory]` = 264 test cases).

## [v0.7.31] - 2026-12-08

### Fixed & Improved (All 2 P2 Findings + 261 xUnit Test Cases)
- **[P2-01] Preserved legitimate confirmed download ownership via per-path start-existence tracking (`FtpTransferEngine.cs`)**:
  - Added `CaptureInitialPreexistingLocalPathsPerJob` in `ExecuteJobsAsync` and `preexistingLocalPathsAtStart` in `CommitDownloadedFileAtomically` / `ResolveDownloadLocalPathWithOwnershipMap` so preexisting confirmed alternative destinations are reused cleanly without being invalidated to `ExternalFileOwnerSentinel`, preserving same-size skipping and preventing alias proliferation while still protecting newly appearing external files.
- **[P2-02] Prevented distinct remote directories from merging into the same local folder across backups, downloads, and restarts (`FtpTransferEngine.cs`)**:
  - Added `RemoteDirectoryLocalPathMapper`, `BuildUniqueBackupDestinationPath`, `BuildBoundedDirectoryNameWithSuffix`, `DownloadPathOwnershipMap.TrySplitSourceKey`, and O(1) directory-level ownership tracking in `DownloadOwnershipIndex`.
  - Separated case-colliding folders (`/App/config.php` vs `/app/index.php`) and Windows-sanitization-colliding folders (`/data:a/config.php` vs `/data_a_4abbbad1/index.php`) consistently across initial backups, pre-overwrite re-backups, download previews, batch collision resolution, and cross-session post-restart downloads.
- **[Tests]** Added 3 new `[Fact]` tests (bringing `SafetyAndRecoveryTests.cs` to 150 `[Fact]` + 12 `[Theory]` = 261 test cases).

## [v0.7.30] - 2026-12-08

### Security & Critical Fixes (All 2 P1 Findings + 258 xUnit Test Cases)
- **[P1-01] Established bidirectional recovery-journal mutual exclusion between v0.7.26 (or older) and v0.7.30 (`UploadRecoveryJournal.cs`)**:
  - Separated persisted legacy-compatible resource keys (`ResolvePersistedCompatibleResourceKey`: `host|port|user`) from internal canonical keys (`ResolveEntryResourceKey`: collision-free `v2:...` derived from `Host`/`Port`/`User`), with `EnsureHostFieldsFromStructuredResourceKey` ensuring structured host fields are preserved before persistence.
  - Entries written by v0.7.30 are now immediately recognized and enforced by actual v0.7.26 processes (passing SchemaVersion=3 and `EntriesSha256` validation), while v0.7.30 retains unambiguous canonical matching internally.
- **[P1-02] Persisted external-file protection across all conflicted alternative destination paths while preserving unrelated legitimate ownership (`FtpTransferEngine.cs`)**:
  - Extended `ResolveDownloadLocalPathWithOwnershipMap` with `detectedExternalConflictPaths` and updated `CommitDownloadedFileAtomically` to invalidate stale confirmed ownership to `ExternalFileOwnerSentinel` (`Confirmed = false`) across all conflicted candidate/alternative paths and same-directory newly occupied confirmed paths of the same remote source, without ever invalidating another remote source's or another directory's confirmed ownership.
- **[Tests]** Added 3 new `[Fact]` tests (bringing `SafetyAndRecoveryTests.cs` to 147 `[Fact]` + 12 `[Theory]` = 258 test cases) verifying bidirectional compatibility against verbatim v0.7.26 matching logic, multi-path external file protection across multiple restarts and downloads, and preservation of legitimate ownership.

## [v0.7.29] - 2026-12-08

### Security & Critical Fixes (All 2 P1 Findings)
- **[P1-01] Restored full compatibility between legacy recovery journals and structured `v2:` resource keys (`UploadRecoveryJournal.cs`, `FtpTransferEngine.cs`)**:
  - Updated `ResolveEntryResourceKey` to derive the canonical `ResourceKey` from `Host`/`Port`/`User` when present instead of trusting stale flat keys, and added `EntryMatchesResourceKey` (`BuildLegacyResourceKey` / `TryDecodeStructuredResourceKey`) across `LoadForResourceStrict`, `FindBlockingEntryForResourcePath`, `RegisterNewStrict`, and `TryClaimForManualResolutionStrict` (including host-less legacy entries).
  - Preserved non-empty `ResourceKey` values of other running legacy processes during `TryParseJournalFile` to maintain cross-version exclusion.
- **[P1-02] Persisted external-file protection across subsequent downloads and restarts (`FtpTransferEngine.cs`)**:
  - Added `DownloadPathOwnershipMap.ExternalFileOwnerSentinel` (`Confirmed = false`) persisted to WAL whenever an external file appears at a previously absent candidate path (during conflict redirection or `File.Move` race), invalidating stale confirmed ownership so 3rd+ downloads, restarts, and same-size skip checks never overwrite or false-skip the protected external file.

### Fixed & Improved (All 2 P2 Findings + v0.7.28 Installer Fix Maintained + 255 xUnit Test Cases)
- **[P2-03]** Returned `(RemoteFileExistence Existence, long VerifiedSize)` from `VerifyOrRebackupBeforeOverwriteAsync` and `EnsureBackupMatchesSizeBeforeStagingAsync`, updating `curOrig` and `journal.OriginalSize` with the latest verified re-backup size so rollback size checks stay accurate (`FtpTransferEngine.cs`).
- **[P2-04]** Moved pre-final-rename `CheckMainExistsAsync` (`NotFound` verification) and `EnsureTempReadyBeforeSwapAsync(..., allowRollbackOnFailure: stagedOldConfirmed)` outside `if (stagedOldConfirmed)` so final safety checks run even when `MAIN` vanished before staging (`FtpTransferEngine.cs`).
- **[Tests]** Expanded `DownloadOwnership_PastOwnershipWithDeletedLocalFile_NeverOverwritesNewlyCreatedExternalFile` through alias deletion, cold reload, same-size skip check, and 3rd download, and added 4 new test methods bringing `SafetyAndRecoveryTests.cs` to 144 `[Fact]` + 12 `[Theory]` methods (255 test cases).

## [v0.7.28] - 2026-12-08

### Fixed (GitHub Actions CI Fix: 3-State Manifest Check Under Exclusive Lock)
- **[CI / Uninstall Recovery Fix]** Fixed premature deletion of `._ftpdx_del_*.json` proof metadata when `install_manifest.txt` is exclusively locked on Windows (`installer/InstallerEngine.cs`):
  - Added 3-state `CheckManifestMentionsFtpdxExecutableState` (`Matched` / `Mismatched` / `Unreadable`) so an `IOException` / `UnauthorizedAccessException` while reading a locked manifest never collapses to `false` and always retains `._ftpdx_del_*.json` until the manifest is unlocked and cleaned up.
  - Resolved the GitHub Actions failure in `Installer_RecoveryCleanupWithLockedManifest_RetainsProofMetadataAndRecoversAfterUnlock` (and added a 2nd-pass lock assertion).

## [v0.7.27] - 2026-12-08

### Security & Critical Fixes (All 2 P1 Findings)
- **[P1-01] Invalidated individual overwrite approval whenever `NotFound` is observed during final existence checks or pre-staging rechecks (`FtpTransferEngine.cs`)**:
  - Added `SafeUploadRemoteOps.OnMainConfirmedNotFound` wired to `() => approvedForExistingOverwrite = false` and invoked it whenever `RunPreSwapApprovalAndVerifyMainAsync` or pre-staging rechecks observe `RemoteFileExistence.NotFound`, preventing stale approval reuse when falling back from direct rename to staged-old swap.
- **[P1-02] Verified backup snapshot consistency against live remote size right before staging `MAIN -> OLD` (`FtpTransferEngine.cs`)**:
  - Added `DoesBackupSnapshotMatchLiveSize` and `SafeUploadRemoteOps.EnsureBackupMatchesSizeBeforeStagingAsync` so any size change detected right before staging triggers `VerifyOrRebackupBeforeOverwriteAsync` (or aborts safely before staging).
  - Enhanced `VerifyOrRebackupBeforeOverwriteAsync` to verify regular-file kind, size, and modified timestamp before and after downloading the re-backup.

### Fixed & Improved (All 2 P2 Findings + Release Management R-01 + CI Fixes + 247 xUnit Test Cases)
- **[P2-03]** Kept `._ftpdx_del_*.json` proof metadata on disk in `CleanupVerifiedOrphanedTxTempFilesUnlocked` until BOTH leftover `install_manifest.txt` and `FTPDX_Uninstaller.exe` are deleted, and recognized post-uninstaller-delete recovery states in `IsOfficialFtpdxInstallDir` so crashes or manifest locks during recovery itself never block reinstall (`installer/InstallerEngine.cs`).
- **[P2-04]** Eliminated `|` delimiter collisions in `BuildResourceKey`, `BuildSiteKey`, and `BuildSourceKey` using unambiguous length-prefixed `v2:` encoding whenever `|` or `v2:` appears while preserving legacy compatibility for clean keys, and enforced strict protection on ambiguous legacy keys via `IsAmbiguousLegacySourceKey` / `IsExactTrustedOwnerMatch` (`FtpTransferEngine.cs`).
- **[R-01]** Updated `push_to_github.bat` to verify both remote and local tag targets against `HEAD` and exit non-zero prompting a version bump on mismatch instead of silently succeeding or force-pushing published tags.
- **[CI / Build Fixes Maintained]** Kept `_theme.BgWindow` (`CS1061`) and `snapshots` (`CS8604`) fixes.
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` to 142 `[Fact]` + 10 `[Theory]` methods (247 test cases).

## [v0.7.26] - 2026-12-08

### Security & Critical Fixes (All 2 P1 Findings)
- **[P1-01] Propagated backup-check `NotFound` accurately and invalidated individual overwrite approval on disappearance (`FtpTransferEngine.cs`)**:
  - Changed `VerifyOrRebackupBeforeOverwriteAsync` to return `RemoteFileExistence?` (`null` when backup disabled), cleared `approvedForExistingOverwrite` whenever `NotFound` is observed, and unified approval + backup verification in `EvaluateBeforeCommitSwapCoreAsync` so a newly appearing file after disappearance always triggers fresh approval and re-backup.
- **[P1-02] Verified `MAIN` remains `NotFound` after `MAIN -> OLD` staging and immediately before final `TEMP -> MAIN` rename (`FtpTransferEngine.cs`)**:
  - When `MAIN` unexpectedly becomes `Exists`, `DirectoryConflict`, or `Unknown` after staging, `ExecuteSafeUploadCoreAsync` blocks both final rename and forced rollback, preserving `MAIN`, `OLD`, and `TEMP` safely in `ManualReviewRequired`.

### Fixed & Improved (All 5 P2 Findings + GitHub Actions CI Fixes + 241 xUnit Test Cases)
- **[P2-03 / P2-04]** Moved `ResolveAndConfirmUnknownLocalTargetsCoreAsync` onto background `Task.Run` using `EnumerateLocalDirectoryExplicit`, stopped swallowing `OperationCanceledException`, froze the exact approved `TransferJob` list without re-scanning after approval, and replaced the 10-item truncated `MessageBox` in `MainForm.cs` with a scrollable dialog displaying all targets and scan error counts.
- **[P2-05 / CI Fix]** Verified `install_manifest.txt` consistency (`ManifestMentionsFtpdxExecutable`) alongside SHA-256-verified deferred cleanup metadata in `IsOfficialFtpdxInstallDir` / `CleanupVerifiedOrphanedTxTempFilesUnlocked`, and tested both Windows-registered and unregistered uninstall crash scenarios (`installer/InstallerEngine.cs`).
- **[P2-06]** Distinguished `-2` (regular-file verification failure) from `-1` (size unavailable) before and after downloading recovery candidates (`ValidateExportCandidateKindBeforeDownload` / `ValidateExportCandidateAfterDownload`) (`FtpTransferEngine.cs`).
- **[P2-07]** Verified local backup file existence, readability, and size (`IsExistingLocalBackupFileIntact`) right before overwrite in `VerifyOrRebackupBeforeOverwriteAsync`, triggering re-backup or safe abort if the local backup vanished or became inaccessible (`FtpTransferEngine.cs`).
- **[CI / Auto-Recovery & Warnings]** Fixed `RecoverSinglePendingUploadCoreAsync` to transition `Swapped` / `OldCleanupPending` with both `MAIN` and `OLD` `NotFound` to `ManualReviewRequired`, and eliminated all 4 CS8604 nullable warnings in `SafetyAndRecoveryTests.cs`.
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` to 138 `[Fact]` + 9 `[Theory]` methods (241 test cases).

## [v0.7.25] - 2026-12-08

### Security & Critical Fixes (All 3 P1 Findings)
- **[P1-01] Linked final main-file existence verification with overwrite approval and backup state (`FtpTransferEngine.cs`)**:
  - Updated `ConfirmOverwriteIfExistsAsync` and `VerifyOrRebackupBeforeOverwriteAsync` to return observed `RemoteFileExistence`, and added `RunPreSwapApprovalAndVerifyMainAsync` in `ExecuteSafeUploadCoreAsync` so if `MAIN` changes from `NotFound` at approval time to `Exists` at final verification, approval & re-backup are re-executed before either direct rename or staged-old fallback.
- **[P1-02] Stopped ignoring regular-file kind check failures (`-2`) before staging the old file (`FtpTransferEngine.cs`)**:
  - Separated `-2` (not verified regular file) from `-1` (verified regular file, size unknown) in `VerifyRemoteFileKindAndSizeAsync` (using `isManagedInternalTempFile: false` for user targets) and re-verified `CheckMainExistsAsync` before staging `MAIN -> OLD`, blocking `DirectoryConflict` (`RecoveryRequired`) and `Unknown` (`CommitStateUnknown`).
- **[P1-03] Enforced `StrictUntrackedExistingProtection = true` on `SchemaVersion = 2` maps carrying legacy migration hashes even when `.gen` exists and the old WAL was already deleted (`FtpTransferEngine.cs`)**.

### Fixed & Improved (All 4 P2 Findings + Test Alignment + 230 xUnit Test Cases)
- **[P2-04]** Re-verified temporary file type, existence, and size after staging `MAIN -> OLD` and immediately before final `TEMP -> MAIN` rename (`EnsureTempReadyBeforeSwapAsync(..., allowRollbackOnFailure: true)`), routing failures through `TempIntegrityBeforeFinalSwapException` into `TryRollbackOldAsync` to restore the original `MAIN` file cleanly (`FtpTransferEngine.cs`).
- **[P2-05]** Aligned the 64-case `AutoRecovery_Swapped` `[Theory]` all-`NotFound` expectation with production `UploadJournalState.ManualReviewRequired`, and persisted the unconfirmed-reservation positive test fixture to disk storage (`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs`).
- **[P2-06]** Flagged `IsTypeUnknown` items in `ConfirmUpload` and required explicit scope confirmation (`ResolveAndConfirmUnknownLocalTargetsCoreAsync` / `ConfirmResolvedUnknownTargetsAsync`) with resolved folder file counts and byte totals before uploading previously unknown drag-and-drop or `MissingLocalPath` retry targets (`FtpTransferEngine.cs`, `MainForm.cs`, `LocalizationManager.cs`, `lang/*.json`).
- **[P2-07]** Persisted SHA-256-signed deferred cleanup metadata (`TryPrepareDeferredCleanupMetadata` with `WriteThrough` + `Flush(true)`) **before** deleting `install_manifest.txt` or Windows Apps & Features registry entries when uninstalling from `FTPDX_Uninstaller.exe`, enabling cryptographically verified recovery and reinstall into the same folder after mid-uninstall crashes (`installer/InstallerEngine.cs`).
- **[Tests]** Added 6 test methods (bringing `SafetyAndRecoveryTests.cs` to 133 `[Fact]` + 8 `[Theory]` = 230 test cases) covering all 7 v0.7.24 review findings.

## [v0.7.24] - 2026-12-08

### Security & Critical Fixes (All 4 P1 Findings)
- **[P1-01] Safely compacted mixed/unchained legacy WALs before enabling `RequireWalHashChain` (`FtpTransferEngine.cs`)**:
  - Tracked `sawAnyUnchainedRecord` in `ApplyWalBytesStrict`. When an active WAL contains any unchained record (all-unchained or mixed unchained+chained), `LoadBaseAndWalFullUnlocked` compacts it cleanly into `baseGen + 1` with `RequireWalHashChain = true` before deleting the old WAL, ensuring multi-restart compatibility while enforcing hash chains from Seq 1 onward on the new generation.
- **[P1-02] Enforced `StrictUntrackedExistingProtection = true` on `SchemaVersion = 2` post-sidecar interrupted migration recovery (`FtpTransferEngine.cs`)**:
  - Updated `matchesMigratedLegacyWal` cleanup when `parsedSchemaVersion == 2` to activate and persist `StrictUntrackedExistingProtection = true` before deleting the legacy WAL even when `.gen` already exists.
- **[P1-03] Preserved user-selected item type (`LocalSelectionTarget`) across upload, preview, drag-and-drop, and retry (`FtpTransferEngine.cs`, `MainForm.cs`)**:
  - Introduced `LocalSelectionTarget(LocalPath, IsDirectory, IsTypeUnknown)` and wired `GetCheckedLocalTargets` / `CaptureLocalSelectionTargets` into `BuildUploadPreviewAsync` and `UploadPathsAsync`, blocking file-to-directory expansion and directory-to-file swaps before enumeration and restricting `MissingLocalPath` solely to truly unknown-type paths.
- **[P1-04] Blocked unconfirmed ownership reservations (`Confirmed = false`) from authorizing overwrites (`FtpTransferEngine.cs`)**:
  - Required `previousCopy is { Confirmed: true }` in `CommitDownloadedFileAtomically` (`!hasUnconfirmedReservation`) and treated `!entry.Confirmed && existsOnDisk` as a conflict in `ResolveDownloadLocalPathWithOwnershipMap`, protecting externally created files regardless of `StrictUntrackedExistingProtection`.

### Fixed & Improved (All 3 P2 Findings + Full Normal-Case Assertions in 64-Case Theory + 220 Test Cases)
- **[P2-05]** Removed the `isManagedInternalTempFile` SIZE-only bypass in `ResolveNonMlstFileExistence` and MLST-null shortcut in `CheckRemoteFileExistsThreeStateAsync` so internal managed files follow the same strict regular-file verification as user files.
- **[P2-06]** Added upfront `CheckRemoteFileExistsThreeStateAsync` verification in `VerifyUploadedTempFileSizeAsync` and `CheckTempExistsAsync` / `EnsureTempReadyBeforeSwapAsync` checks immediately before both direct rename and staged-old fallback in `ExecuteSafeUploadCoreAsync`.
- **[P2-07]** Tracked `_cachedInitializationPending` and finalized `InitializationPending = false` (clearing `MigratedLegacy*Sha256`) inside `TryClearStaleWalBeforeGenerationMutationUnlocked` before permitting any new WAL appends after delayed stale-WAL deletion.
- **[Tests]** Added 8 test methods (bringing `SafetyAndRecoveryTests.cs` to 129 `[Fact]` + 6 `[Theory]` = 220 test cases) and added full final-state, rename/delete count, and journal-state assertions for all 8 normal cases in the 64-case `AutoRecovery_Swapped` matrix.

## [v0.7.23] - 2026-12-08

### Security & Critical Fixes (All 2 P1 Findings)
- **[P1-01] Fixed persistence order during `SchemaVersion = 2` legacy recovery so mid-recovery crashes can never drop `StrictUntrackedExistingProtection` (`FtpTransferEngine.cs`)**:
  - Across both WAL-present and WAL-absent recovery paths, persisted `SchemaVersion = 3` with `StrictUntrackedExistingProtection = true` and `InitializationPending = true` **before** writing `.gen` or deleting the old WAL, finalizing `InitializationPending = false` only after sidecar and WAL cleanup complete.
- **[P1-02] Eliminated unintended folder-wide uploads when retrying a failed single-file upload (`FtpTransferEngine.cs`, `MainForm.cs`)**:
  - Added `TransferJobKind.MissingLocalPath` for local paths already missing before scan. Restricted `PartitionRetryItems` directory-scan promotion strictly to `MissingLocalPath`; `FileTransfer` jobs replaced by a directory are never promoted and fail closed in `ValidateUploadSourceFilePath`.

### Fixed & Improved (All 4 P2 Findings + Combinatorial `[Theory]` Regression Suite)
- **[P2-03]** Verified ALL related candidates (`MAIN`, `OLD`, `TEMP`, `CUR`, and `StagedCurrentMainHistory`) upfront in `RecoverSinglePendingUploadCoreAsync` before executing any delete or rename, moving immediately to `ManualReviewRequired` on any `DirectoryConflict` and preserving without mutation on any `Unknown` (`FtpTransferEngine.cs`).
- **[P2-04]** Separated `SIZE` from object-type verification via `ResolveNonMlstFileExistence` in `CheckRemoteFileExistsThreeStateAsync` (requiring `LIST` confirmation of `FtpObjectType.File` for non-MLST user targets even when `SIZE >= 0`) and required `FtpObjectType.File` in `TryExtractTempFileSizeFromListing` (`FtpTransferEngine.cs`).
- **[P2-05]** Unified pre-delete existence & type verification (`TryDeleteManagedFileStrictCoreAsync`) across `DeleteOldAndVerifyGoneAsync`, `TryDeleteTempRemoteWithReconnectAsync` (both existing and fresh connections), and `RecoverSinglePendingUploadCoreAsync` (`FtpTransferEngine.cs`).
- **[P2-06]** Persisted `RequireWalHashChain` inside `DownloadOwnershipBaseDocument` and bound it cryptographically into `PolicySha256`, rejecting all-unchained WALs starting at Seq 1 while maintaining backward compatibility with existing v0.7.20–v0.7.22 `SchemaVersion = 3` stores (`FtpTransferEngine.cs`).
- **[Tests]** Added 8 test methods (including `[Theory]`/`[MemberData]` matrices covering all 16 rollback states, all 64 `Swapped` auto-recovery states, all 4 strict-cleanup states, and crash-point tests after every persistence step during WAL-present and WAL-absent Schema 2 recovery) to `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs`.

## [v0.7.22] - 2026-12-08

### Security & Critical Fixes (All 2 P1 Findings)
- **[P1-01] Unified 4-state `RemoteFileExistence` (`DirectoryConflict`-aware) safety across auto-recovery, rollback, deletion, and rename (`FtpTransferEngine.cs`)**:
  - Extracted `TryRollbackStagedOldFileCoreAsync` enforcing positive-only precondition `mainEx == NotFound && oldEx == Exists` before any rename.
  - Extracted `RecoverSinglePendingUploadCoreAsync` protecting `DirectoryConflict` entries directly into `ManualReviewRequired` without renaming or deleting.
  - Blocked `DirectoryConflict` in `EnsureRemoteFileDeletedStrictAsync` and `ExecuteRenameOnceWithVerificationAsync`.
- **[P1-02] Enforced `StrictUntrackedExistingProtection = true` when recovering `SchemaVersion = 2` with missing `.gen` and existing old WAL (`FtpTransferEngine.cs`)**:
  - Applied strict untracked-file protection consistently across both WAL-less and WAL-present `SchemaVersion = 2` ambiguous recovery paths, persisting it immediately even if old WAL deletion fails.

### Fixed & Improved (All 3 P2 Findings + GitHub Actions CI Fix + 118 xUnit Regression Tests)
- **[P2-03]** Restricted manual restore button enablement in `MainForm.cs` (`st.MainExistence is Exists or NotFound`) and rejected `DirectoryConflict` / non-file-or-absent states in `ResolveRecoveryRestoreCandidateCoreAsync`.
- **[P2-04]** Enforced both `DirectoryConflict` and `Unknown` (symlink / indeterminate object type) checks before `AlwaysOverwrite` / confirmation-skip shortcuts in `ConfirmOverwriteIfExistsAsync`, and blocked `Unknown` before direct rename in `ExecuteSafeUploadCoreAsync`.
- **[P2-05]** Tracked monotonic hash-chain activation (`seenChainedRecord` / `_cachedWalChainedMode`) in `ApplyWalBytesStrict` so unchained records after chained records are rejected on both cold load and delta sync while preserving legacy-only and legacy-to-chained migration.
- **[CI Fix]** Allowed post-`.gen` / pre-WAL-delete cleanup for `SchemaVersion = 2` migrations with matching `MigratedLegacyWalSha256` strictly when `!sidecarRequiresCurrentGenWal`, fixing the GitHub Actions regression while maintaining P1-01 rollback protection.
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` from 112 to 118 tests covering the CI fix and all 5 v0.7.21 review findings via production core paths.

## [v0.7.21] - 2026-12-07

### Security & Critical Fixes (All 3 P1 Findings)
- **[P1-01] Stopped stale-WAL cleanup from rolling back sidecar `LatestSeq` when current-generation WAL is required (`FtpTransferEngine.cs`)**:
  - In `LoadBaseAndWalFullUnlocked`, when `sidecar.Exists && sidecar.Generation == baseGen && (sidecar.LatestSeq > baseSeq || sidecar.HasWal)`, previous-generation WALs are never treated as compacted cleanup artifacts and `.gen` is never overwritten, preserving failure detection across subsequent restarts.
- **[P1-02] Prevented regular file uploads from staging or replacing existing remote directories (`FtpTransferEngine.cs`, `MainForm.cs`)**:
  - Added `RemoteFileExistence.DirectoryConflict` and strict object-type classification across MLST (`GetObjectInfo`), `SIZE`, `DirectoryExists`, and `LIST` (`ClassifyFtpObjectTypeForFile`, `ClassifyRemoteListingEntriesForFile`).
  - Enforced `DirectoryConflict` blocking across `ConfirmOverwriteIfExistsAsync` (even with `AlwaysOverwrite = true` and backup disabled), `BackupExistingRemoteFilesBeforeUploadAsync`, `VerifyOrRebackupBeforeOverwriteAsync`, and `ExecuteSafeUploadCoreAsync` (before both direct rename and staged-old fallback).
- **[P1-03] Prevented ambiguous `SchemaVersion = 2` legacy migration states from dropping untracked-file protection (`FtpTransferEngine.cs`)**:
  - Stopped marking `SchemaVersion = 2` maps with existing `.gen` sidecars as `initializationPending`; when recovering a `SchemaVersion = 2` base-only state with missing `.gen` and WAL, enforced `StrictUntrackedExistingProtection = true`.

### Fixed & Improved (All 3 P2 Findings + GitHub Actions CI Fix + 112 xUnit Regression Tests)
- **[P2-04 / GitHub Actions CI Fix]** Separated read-only verified cache lookups from mutation blocking when `_cachedStaleWalBlocksAppend == true` in `EnsureSyncedIndexUnlocked` so locked stale WALs never break warm-cache ownership reads while still blocking writes and disk generation advances (`FtpTransferEngine.cs`).
- **[P2-05]** Changed pre-rename persisted state for `mainEx == RemoteFileExistence.NotFound` in `ResolveRecoveryRestoreCandidateCoreAsync` from `ManualRestoreStaging` to `ManualReviewRequired`, preventing auto-recovery from either deleting remaining candidates or erroneously restoring a historical `StagedCurrentMainRemotePath` (`FtpTransferEngine.cs`).
- **[P2-06]** Added chained SHA-256 (`PrevH` / `H`) to `DownloadOwnershipWalRecord` plus O(1) `IncrementalHash` prefix verification during external WAL delta sync to detect any modification or substitution of previously read WAL records (`FtpTransferEngine.cs`).
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` from 106 to 112 tests covering all 6 findings.

## [v0.7.20] - 2026-12-07

### Security & Critical Fixes (All 2 P1 Findings)
- **[P1-01] Upgraded download ownership storage to `SchemaVersion = 3` with mandatory `StrictUntrackedExistingProtection` and `PolicySha256` verification (`FtpTransferEngine.cs`)**:
  - Added required `StrictUntrackedExistingProtection` (bool), `InitializationPending` (bool), and `PolicySha256` (covering `SchemaVersion|Generation|BaseSeq|StrictUntrackedExistingProtection|InitializationPending|EntriesSha256`).
  - Older portable versions (v0.7.16–v0.7.19) reject `SchemaVersion = 3` instead of silently stripping `StrictUntrackedExistingProtection` during compaction; existing `SchemaVersion = 2` maps upgrade automatically while preserving `StrictUntrackedExistingProtection`.
- **[P1-02] Persisted `UploadJournalState.ManualRestoreStaging` before any remote mutation during manual restore even when the main file is absent (`FtpTransferEngine.cs`)**:
  - Consolidated `ResolveRecoveryRestoreCandidateAsync` into testable production core `ResolveRecoveryRestoreCandidateCoreAsync`, persisting `ManualRestoreStaging` before `Rename(candidate -> main)` regardless of main file existence, preventing auto-recovery from deleting remaining candidates after a mid-restore crash. Also persisted `ManualReviewRequired` before remote deletion in `ResolveRecoveryDeleteSingleCandidateAsync`.

### Fixed & Improved (All 2 P2 Findings + 106 xUnit Regression Tests)
- **[P2-03]** Added `InitializationPending` lifecycle finalization so legacy migration and initial empty-base creation clear `InitializationPending = false` and `MigratedLegacy*Sha256 = ""` before normal operation begins; post-completion loss of WAL + `.gen` always fails closed instead of rolling back (`FtpTransferEngine.cs`).
- **[P2-04]** Unified stale-WAL protection (`TryClearStaleWalBeforeGenerationMutationUnlocked` / `EnsureNoStaleWalBlocksGenerationMutationUnlocked`) across WAL appends, compaction, and NAS re-canonicalization so disk generation never advances while a previous-generation WAL remains locked, while still protecting reads in memory and resuming cleanly once unlocked (`FtpTransferEngine.cs`).
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` from 100 to 106 tests covering all 4 findings via production code paths.

## [v0.7.19] - 2026-12-07

### Security & Critical Fixes (All 2 P1 Findings)
- **[P1-01] Made base-missing legacy WAL migration conditional with strict protection for untracked existing files (`FtpTransferEngine.cs`, `MainForm.cs`)**:
  - Added persisted `StrictUntrackedExistingProtection` to `DownloadOwnershipBaseDocument` and `DownloadOwnershipIndex` (preserved across compactions and reloads).
  - When migrating an ambiguous WAL-only legacy state without a base JSON, tracked files keep working normally while untracked existing files are never silently overwritten (redirected with `overwrite: false`) and never skipped on same-size across preview summary, preview details, and live transfer.
- **[P1-02] Automatically re-canonicalized offline NAS keys when NAS reconnects while cache remains warm (`FtpTransferEngine.cs`)**:
  - Added `LocalPathCanonicalizer.IsPotentiallyRecanonicalizableKey`, per-index `_recanonicalizableKeys` tracking, and `DownloadPathOwnershipMap.RecanonicalizeCachedIndexIfNeededUnlocked` so fixed local drives retain O(1) fast paths while reconnected network drives immediately re-canonicalize and persist without cache invalidation.

### Fixed & Improved (All 3 P2 Findings + 100 xUnit Regression Tests)
- **[P2-03]** Added `MigratedLegacyBaseSha256` and `VerifyBaseOnlyLegacyMigrationCrashMatch` so crashes between writing the new `SchemaVersion = 2` base JSON and writing `.gen` during WAL-less base-only legacy migrations resume safely after verifying `.legacy.bak` SHA-256 and canonicalized `EntriesSha256`.
- **[P2-04]** Upgraded `CreateLegacyBackupStrict` to verify existing `.legacy.bak` size + SHA-256 against the source, write backups atomically via `WriteThrough` temp files + `Flush(flushToDisk: true)`, and abort migration on any integrity mismatch.
- **[P2-05]** Blocked warm-cache reuse and incremental WAL delta sync whenever `download_path_map.gen` is missing (`baseStat.Exists && !genStat.Exists`), routing directly to fail-closed full verification and requiring `sidecar.Exists && !sidecar.IsLegacy3Field` for delta sync.
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` from 93 to 100 tests covering all 5 findings including warm-cache NAS reconnect and warm-cache missing-sidecar scenarios.

## [v0.7.18] - 2026-12-07

### Build Fixes (P0 / GitHub Actions CI: All 2 Errors Fixed)
- **[P0-01 / CS1503]** Changed `CollectUnfinishedJobsWithSafetyFlags` parameter 2 from `JobLifecycleState[]` to `IDictionary<int, JobLifecycleState>` to match `ConcurrentDictionary<int, JobLifecycleState>` in `ExecuteJobsAsync`, updated tests to use `ConcurrentDictionary`, and preserved `RequireNonOverwriteOnRetry` on pre-canceled batches (`FtpTransferEngine.cs`, `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs`).
- **[CI / CS0117]** Fixed undefined enum members `RollbackOutcome.Ambiguous` -> `RollbackOutcome.Unknown` and `OldStageConfirmation.NotStaged` -> `OldStageConfirmation.ConfirmedNotStaged`.

### Security & Critical Fixes (All 3 P1 Findings)
- **[P1-02]** Added migration support for authentic pre-compaction v0.7.16 ownership states (3-field `.gen` `1|0|1` with G=1 WAL, with or without a legacy flat base JSON) (`FtpTransferEngine.cs`).
- **[P1-03]** Reordered legacy migration to load base JSON and replay all legacy WAL records using raw keys first, and canonicalize keys only on the final post-WAL state (`CanonicalizeEntriesSafely`), eliminating cross-alias deletion loss (`FtpTransferEngine.cs`).
- **[P1-04]** Added post-verification canonicalization for `SchemaVersion = 2` entries (e.g., compacted v0.7.16 `Z:\` keys or offline NAS keys once back online), persisting a new generation with updated `EntriesSha256` and conflict protection (`FtpTransferEngine.cs`).

### Fixed & Improved (All 3 P2 Findings + Official Website Link + 93 xUnit Regression Tests)
- **[P2-05]** Made `.legacy.bak` backup creation fail-closed (`CreateLegacyBackupStrict`) and stored `MigratedLegacyWalSha256` in `DownloadOwnershipBaseDocument` so crashes at any point during legacy migration resume cleanly (`FtpTransferEngine.cs`).
- **[P2-06]** Failed closed when `download_path_map.gen` is missing alongside a populated `SchemaVersion = 2` base JSON, preventing silent rollback from base-only restores (`FtpTransferEngine.cs`).
- **[P2-07]** Added `ResolveRecoveryCloseWhenAllGoneAsync` and the "Finish Recovery & Unlock (None Left)" action in `MainForm.cs` so users can explicitly unlock recovery once main and all auxiliary candidates are confirmed `NotFound` (while still blocking if any candidate is `Exists` or `Unknown`).
- **[Official Website]** Added `https://ftpdx.jp/` across GitHub READMEs, docs, `FTPDX.csproj`, `installer/InstallerEngine.cs`, and app About dialogs.
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` from 84 to 93 tests covering every v0.7.18 fix.

## [v0.7.17] - 2026-12-07

### Security & Critical Fixes (All 5 P1 Findings)
- **[P1-01] Added clean migration for authentic v0.7.15 WAL files (`G`/`Seq`-less) (`FtpTransferEngine.cs`)**:
  - Added `LooksLikeLegacyV0715Wal` and `ApplyLegacyV0715WalBytesStrict` to load legacy base JSON + legacy WAL (or WAL-only environments) together, create `.legacy.bak` backups, write `SchemaVersion = 2` base JSON with `EntriesSha256` and 4-field `.gen` sidecar, and clean up the legacy WAL.
- **[P1-02] Initialized `SchemaVersion = 2` base JSON and `.gen` sidecar before the very first WAL append (`FtpTransferEngine.cs`)**:
  - Added `EnsureSchema2BaseInitializedBeforeWriteUnlocked` so old-version coexistence protection takes effect immediately on the first download rather than waiting for the 2,000-line compaction threshold.
- **[P1-03] Canonicalized legacy NAS/network-drive ownership keys during migration without silent overwrites (`FtpTransferEngine.cs`)**:
  - Added `MergeCanonicalEntrySafely` applying `LocalPathCanonicalizer` during legacy migration; conflicting owners normalizing to the same canonical key are preserved as `__CONFLICT__|...` (`Confirmed = false`) so neither owner can overwrite or falsely skip the file, while offline NAS keys are preserved intact.
- **[P1-04] Propagated `RequireNonOverwriteOnRetry` across cancellation, auth-fatal, and all unfinished-job recovery paths (`FtpTransferEngine.cs`)**:
  - Added `CaptureInitialNonOverwriteFlags` and `CollectUnfinishedJobsWithSafetyFlags` in `ExecuteJobsAsync` plus scan-cancel flag propagation in `DownloadFilteredAsync`.
- **[P1-05] Detected missing Generation-1 base JSON, base entry tampering, and `BaseSeq` mismatches (`FtpTransferEngine.cs`)**:
  - Added deterministic `EntriesSha256` (`ComputeEntriesSha256`) to `DownloadOwnershipBaseDocument`, failed closed whenever `sidecar.Exists && !baseStat.Exists` (including Generation 1 / BaseSeq 0), and strictly verified `Generation`, `BaseSeq`, and `EntriesSha256` (with automatic upgrade from v0.7.16 3-field sidecar environments).

### Fixed & Improved (All 4 P2 Findings + 84 Production-Path xUnit Regression Tests)
- **[P2-06]** Extended `download_path_map.gen` to 4 fields (`Generation|BaseSeq|LatestSeq|HasWal`), updating `LatestSeq` in O(1) on every WAL append and failing closed whenever `currentSeq < sidecar.LatestSeq` (detecting complete tail-record loss/rollback).
- **[P2-07]** Tracked `_cachedStaleWalBlocksAppend` when old-generation WAL deletion fails during compaction or startup, refusing any new-generation WAL append until the old WAL is successfully deleted after lock release.
- **[P2-08]** Restored `journal.State = UploadJournalState.TempUploaded` once direct-rename rejection is confirmed (`confirmedStillTemp == true`) in `ExecuteSafeUploadCoreAsync` (used directly by `UploadFileAtomicSafeAsync`) so user skip/cancel during fallback confirmation cleanly deletes the temp file and removes the recovery journal lock while keeping `CommitStateUnknown` intact on ambiguous failures.
- **[P2-09]** Added 2-stage `ShouldSkipSameSizeDownloadWithLiveRemoteSizeAsync` querying `TryGetVerifiedRemoteFileSizeAsync` exclusively for skip candidates before confirming a same-size skip (falling back to normal download when remote size changed or cannot be verified).
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` from 74 to 84 tests exercising production paths for all 9 findings.

## [v0.7.16] - 2026-12-07

### Security & Critical Fixes (All 5 P1 Findings)
- **[P1-01 / P2-08] Added generation tracking, strict WAL integrity validation, and old-version conflict detection (`FtpTransferEngine.cs`)**:
  - Upgraded `download_path_map.json` to `SchemaVersion = 2` (`Generation`, `BaseSeq`, `Entries`), paired with `download_path_map.gen` (`Generation|BaseSeq|HasWal`), WAL per-record generation (`G`) and strict monotonic sequence (`Seq`), trailing `
` truncation checks, and `FileOptions.WriteThrough` + `Flush(flushToDisk: true)`.
  - Fails closed with `.corrupt` backup on missing WAL, truncated/non-newline WAL, wrong-generation WAL, sequence gaps, or legacy downgrade overwrites; cleanly finishes interrupted compaction when an already-compacted previous-generation WAL remains on disk.
- **[P1-02] Stopped historical ownership records from overwriting newly created external files (`FtpTransferEngine.cs`)**:
  - When `candidateExistedBeforeDownload == false` (or when resolved to an alternative path), `CommitDownloadedFileAtomically` and `ResolveDownloadLocalPathWithOwnershipMap` treat any newly appeared file as a conflict and enforce `overwrite: false`, even if a past ownership record matches.
  - Added `TransferJob.RequireNonOverwriteOnRetry` so manual retries from the failed-items list preserve non-overwrite safety.
- **[P1-03] Re-ran overwrite confirmation / re-backup and refreshed `OriginalSize` when falling back from direct rename to staged-old swap (`FtpTransferEngine.cs`)**:
  - Re-invoked `beforeCommitSwapAsync` and unconditionally updated `journal.OriginalSize` from live remote size before renaming `remotePath -> oldRemote` in `UploadFileAtomicSafeAsync`.
- **[P1-04] Blocked normal downloads and recovery exports from overwriting FTPDX's own safety management files (`FtpTransferEngine.cs`)**:
  - Added `DownloadPathOwnershipMap.IsProtectedFtpdxSafetyFilePath` / `ValidateNotProtectedFtpdxSafetyFilePath` guarding `download_path_map.*` and `recovery_journal.*` inside `%AppData%\FTPDX` and test override directories.
- **[P1-05] Canonicalized mapped network drives (`Z:\`) to UNC paths (`\\NAS\share\`) and expanded Windows 8.3 short paths (`FtpTransferEngine.cs`)**:
  - Added `LocalPathCanonicalizer` using Win32 `WNetGetConnectionW` and `GetLongPathNameW` so mapped drives and UNC paths share identical ownership keys.

### Fixed & Improved (All 6 P2 Findings + 74 xUnit Integration & Regression Tests)
- **[P2-06]** Converted `CheckDeferredCleanupMetaMatchFileSha256` to 3-state (`Matched` / `Mismatched` / `Unreadable`) so an exclusively locked `FTPDX_Uninstaller.exe` never causes its `._ftpdx_del_*.json` metadata to be deleted (`installer/InstallerEngine.cs`).
- **[P2-07]** Passed `candidateExistedBeforeDownload` into `ShouldSkipSameSizeDownloadLiveVerified` so files appearing during download retries are never falsely skipped (`FtpTransferEngine.cs`).
- **[P2-09]** Decoupled all local/remote temp filenames from original filenames (`BuildIndependentLocalTempPath`, `BuildIndependentRemoteTempPath`) and bounded all suffixed/prefixed filenames to `<= 240` chars (`BuildBoundedFileNameWithSuffix`, `BuildBoundedFileNameWithPrefix`) across upload, download, backup, re-backup, and recovery export (`FtpTransferEngine.cs`).
- **[P2-10]** Offloaded local folder re-enumeration in `RetryFailedItemsAsync` onto `Task.Run` to keep the UI responsive and cancelable (`FtpTransferEngine.cs`).
- **[P2-11]** Acquired both RecoveryJournal and DownloadOwnership Mutexes in fixed order during `UninstallCore`, abolished `Directory.Delete(UserDataDir, recursive: true)`, and used `TryDeleteEmptyDirectory` after deleting only non-protected items (`installer/InstallerEngine.cs`).
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` from 64 to 74 tests covering all 11 findings using real `File.Move(..., overwrite: allowOverwrite)`.

## [v0.7.15] - 2026-12-07

### Security & Critical Fixes (All 2 P1 Findings)
- **[P1-01] Preserved newly-created file overwrite protection across automatic download retries (`FtpTransferEngine.cs`)**:
  - Moved `existedAtFirstAttempt = !job.IsUpload && File.Exists(job.LocalPath)` outside `ExecuteWithRetryAsync` in `ExecuteJobsAsync` so transient FTP retries never relax overwrite protection.
  - Wrapped `File.Move(..., overwrite: false)` destination-conflict `IOException` inside `CommitDownloadedFileAtomically` as `NonRetryableTransferException` so destination races are never retried as transient network errors.
- **[P1-02] Prevented batch-collision aliases from overwriting or falsely skipping unrelated existing files (`FtpTransferEngine.cs`)**:
  - Added `IsCollisionAlias` to `TransferJob` (default `false`) and `IsJobAliasOrTransformedPath`.
  - Upgraded `EnsureUniqueLocalPath` to check `DownloadOwnershipIndex` and on-disk `File.Exists` for every generated alias, preventing selection of paths occupied by untracked files.
  - Enforced `!wasTransformed` in `CommitDownloadedFileAtomically` and blocked untracked same-size skips for transformed/aliased paths in `IsSameSizeLocalFile`.

### Fixed & Improved (All 4 P2 Findings + 64 xUnit Integration & Regression Tests)
- **[P2-03]** Added 2-stage `ShouldSkipSameSizeDownloadLiveVerified` so batch snapshots accelerate non-skipping files while skip candidates re-verify live ownership under Mutex, eliminating stale-snapshot false skips across concurrent FTPDX processes (`FtpTransferEngine.cs`).
- **[P2-04]** Updated `CleanupVerifiedOrphanedTxTempFilesUnlocked` to handle `FTPDX_Uninstaller.exe` and its SHA-256-matched `._ftpdx_del_<id>.json` atomically—removing the EXE first and only deleting metadata once the EXE is confirmed gone (`installer/InstallerEngine.cs`).
- **[P2-05]** Added `NormalizeDirectoryPathPreservingRoot` (`Path.TrimEndingDirectorySeparator`) and `EnsureTrailingDirectorySeparator` across ownership normalization, relative-path containment, and reparse-point checks so Windows drive roots (`C:\`, `D:\`) and UNC share roots (`\server\share\`) are preserved safely (`FtpTransferEngine.cs`).
- **[P2-06]** Replaced per-file full-JSON reads/writes in `DownloadPathOwnershipMap` with an O(1) append-only WAL (`download_path_map.wal`) + Mutex-validated incremental in-memory cache + atomic periodic compaction (every 2,000 WAL lines), preserving 2-phase commit safety, cross-process delta sync, and zero auto-eviction; also added `download_path_map.wal*` to uninstall protection (`FtpTransferEngine.cs`, `installer/InstallerEngine.cs`).
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` from 57 to 64 tests, including end-to-end retry, batch-alias collision, live 2-stage skip, full `Validate -> Cleanup -> Recover -> Revalidate` install sequence, drive/UNC root paths, 20,000-entry O(1) WAL performance/compaction, and WAL cross-process delta sync / corruption tests.

## [v0.7.14] - 2026-12-07

### Security & Critical Fixes (All 2 P1 Findings)
- **[P1-01] Fixed ownership verification bypass for legitimate `..`-prefixed filenames/folders (`..report.csv`, `..config/app.php`) (`FtpTransferEngine.cs`)**:
  - Replaced `relPath.StartsWith("..")` in `ResolveDownloadLocalPathWithOwnershipMap` with strict path-escape checks (`Path.IsPathRooted(relPath) || relPath == ".." || relPath.StartsWith(".." + Path.DirectorySeparatorChar) || relPath.StartsWith(".." + Path.AltDirectorySeparatorChar)`), and failed closed with `IOException` on true escapes instead of returning the unverified candidate path.
- **[P1-02] Abolished automatic ownership-map pruning to prevent data-protection loss on NAS disconnects or permission errors (`FtpTransferEngine.cs`)**:
  - Removed the `> 20,000` `!File.Exists(...)` deletion loop in `DownloadPathOwnershipMap.SaveStrictUnlocked`, ensuring offline NAS shares and temporarily inaccessible drives never lose ownership protection.

### Fixed & Improved (All 5 P2 Findings + 57 xUnit Regression Tests)
- **[P2-03]** Changed `DownloadOwnershipEntry.Confirmed` default to `false`, migrated legacy v0.7.12 string entries as `Confirmed = false` (preserving overwrite protection while preventing false same-size skips), and required an explicit boolean `Confirmed` field in object entries (`FtpTransferEngine.cs`).
- **[P2-04]** Added `download_path_map.json` and `download_path_map.json.corrupt.*` to `IsProtectedSafetyDataFileName` so uninstallation with user-data removal preserves download ownership protection alongside recovery journals (`installer/InstallerEngine.cs`).
- **[P2-05]** Introduced `DownloadOwnershipIndex` with an O(1) reverse-lookup dictionary (`ConfirmedPathsBySourceKey`) loaded once per scan/preview/retry/download batch, eliminating per-file full JSON reads and O(N) scans (`FtpTransferEngine.cs`).
- **[P2-06]** Covered all 4 deferred-cleanup crash states (`._ftpdx_del_<32hex>.json.<32hex>.tmp` + `FTPDX_Uninstaller.exe`, verified SHA-256 `FTPDX_Uninstaller.exe` + `.json`, staged `.exe` + `.json`, and `.json` only) via verification and user-approved quarantine (`installer/InstallerEngine.cs`).
- **[P2-07]** Recorded `existedBeforeDownload` before starting each download in `ExecuteJobsAsync`, redirecting to a safe alternative path and enforcing `overwrite: false` if an untracked file appears while the download is in flight (`FtpTransferEngine.cs`).
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` from 50 to 57 regression tests covering all v0.7.14 fixes.

## [v0.7.13] - 2026-12-07

### Security & Critical Fixes (All 2 P1 Findings)
- **[P1-01] Hardened `DownloadPathOwnershipMap` fail-closed error handling & eliminated destructive 20,000-entry eviction (`FtpTransferEngine.cs`)**:
  - Removed silent empty-map / swallow-save / fallback-to-candidate paths on corruption, permission errors, save failure, Mutex timeout, or alternative-name exhaustion; all fail closed with `.corrupt` preservation and explicit exceptions.
  - Above 20,000 entries, pruning now removes **only** entries whose local files no longer exist (`!File.Exists`), preserving ownership protection for every existing local file indefinitely.
- **[P1-02] Implemented two-phase reservation & atomic commit for download ownership (`FtpTransferEngine.cs`)**:
  - Added `DownloadPathOwnershipMap.CommitDownloadedFileAtomically` executing `Reserve (Confirmed=false, PreviousSourceKey)` → `File.Move` → `Confirm (Confirmed=true)` under the cross-process Mutex, rolling back reservations if `File.Move` fails and preventing `IsSameSizeLocalFile` from ever skipping unconfirmed entries (backward-compatible with v0.7.12 string maps).

### Fixed & Improved (All 5 P2 Findings + 50 xUnit Regression Tests)
- **[P2-03]** Loaded the full ownership map in `ResolveDownloadLocalPathForDisk` and `DeduplicateAndResolveDownloadCollisions` and added reverse-lookup reuse so re-downloading a conflicting remote file reuses its existing hashed alternative path instead of proliferating `_2`, `_3` copies.
- **[P2-04]** Added `ResourceKey` to `TransferPreviewResult`, unified `ShowTransferPreviewDialog` detail-list skip checks with summary & actual transfer (`IsSameSizeLocalFile(..., resourceKey, ownershipSnapshot)`), reflected redirected folder destinations in directory preview rows, and logged commit-time destination changes.
- **[P2-05]** Added `PartitionRetryItems` in `RetryFailedItemsAsync` so previously vanished local directories (recorded as `FileTransfer`) automatically promote to `DirectoryScan` once restored.
- **[P2-06]** Reordered `TryStageUninstallerForDeferredDelete` to persist SHA-256 metadata `.json` atomically **before** moving the uninstaller EXE, and allowed user-approved quarantine (without deletion) of unverified stray `._ftpdx_del_<32hex>.exe/.json` crash artifacts (`installer/InstallerEngine.cs`).
- **[P2-07 / CI Test Fix]** Switched `IsSameSizeLocalFile_DoesNotSkipWhenOwnedByDifferentRemoteFile` from BOM-emitting `Encoding.UTF8` (13 bytes) to `new UTF8Encoding(false)` (10 bytes) with explicit length assertion.
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` from 43 to 50 regression tests covering all v0.7.13 fixes.

## [v0.7.12] - 2026-12-07

### Build Fix (GitHub Actions CI)
- **[CI Build Fix]** Fixed `error CS0103` (`RunKeyPath` / `UninstallKeyPath` missing in `RealWindowsIntegrationService`) in `installer/InstallerEngine.cs` and removed unused duplicate constants from `InstallerEngine`.
- **[CI Warning Fix]** Fixed `warning xUnit2009` in `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` by using `Assert.EndsWith`.

### Security & Critical Fixes (All 1 P1 Finding)
- **[P1-01] Eliminated cross-batch hashed-filename collisions, parent-directory case collisions, and false same-size skips (`FtpTransferEngine.cs`)**:
  - Added cross-process Mutex-protected `DownloadPathOwnershipMap` (`%AppData%\FTPDX\download_path_map.json`) mapping saved local paths to exact `ResourceKey|RemotePath` owners.
  - Upgraded `ResolveDownloadLocalPathWithOwnershipMap` to check every parent directory segment for on-disk case mismatches (`/App/config.php` vs `/app/config.php`), detect literal-vs-sanitized filename collisions (`data:a.csv` -> `data_a_<hash>.csv` vs literal `data_a_<hash>.csv`), claim ownership atomically before commit, and guard `IsSameSizeLocalFile` against skipping files owned by a different remote path.

### Fixed & Improved (All 7 P2 Findings + 43 xUnit Regression Tests)
- **[P2-02]** Enforced `IsRemoteViewBoundToActiveSession()` and session/path matching in `_lvRemote.DragEnter`, `_lvRemote.DragDrop`, `ExecuteUploadAsync`, and `StartDownloadAsync`, and invalidated `_remoteListValid` immediately at the start of `LoadRemoteDirectoryAsync` (`MainForm.cs`, `LocalizationManager.cs`, `lang/*.json`).
- **[P2-03]** Scoped `await using (var scanHolder = ...)` in `DownloadFilteredAsync` strictly to the scanning block so the dedicated scan FTP connection is released before parallel download workers start (`FtpTransferEngine.cs`).
- **[P2-04]** Replaced `StageUninstallerForDeferredDelete` with `TryStageUninstallerForDeferredDelete` returning `bool` (never falling back to fixed `FTPDX_Uninstaller.exe`), paired staged `.exe` with SHA-256 verified `.json` metadata (`IsVerifiedDeferredCleanupArtifact`), guarded `ScheduleSelfCleanupAfterExit`, and surfaced `DeferredCleanupWarning` in `SetupForm.cs`.
- **[P2-05]** Added `ExpectedExistence` to `ExpectedCandidateMetadata` and included `NotFound` candidates in `BuildExpectedMetadataForPaths` so a main file appearing after inspection (`NotFound -> Exists`) aborts safely (`FtpTransferEngine.cs`, `MainForm.cs`).
- **[P2-06]** Recorded disappeared local source files/folders as scan errors (`FailedTransferItem`) in both `UploadPathsAsync` and `BuildUploadPreviewAsync` instead of silently dropping them (`FtpTransferEngine.cs`).
- **[P2-07]** Updated `BuildDownloadPreviewAsync` single-file preview `DestPath` to display the resolved `uniqueLocal` destination (`FtpTransferEngine.cs`).
- **[P2-08]** Added `RemoteDirectoryExistence` (`DirectoryExists`, `FileConflict`, `NotFound`, `Unknown`) and `CheckRemoteDirectoryExistsStrictlyAsync` so `CreateDirectoryAsync` never mistakes a conflicting regular file for a created directory, and checked its return value in `MainForm.cs`.
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` from 36 to 43 tests covering all v0.7.12 fixes.

## [v0.7.11] - 2026-12-07

### Build Fix (GitHub Actions CI)
- **[Build Fix]** Fixed `error CS0117: 'FtpCapability' does not contain a definition for 'MLSD'` in `FtpTransferEngine.cs` (in FluentFTP 52.1.0 / RFC 3659, `FtpCapability.MLST` covers both `MLST` and `MLSD`).

### Security & Critical Fixes (All 3 P1 Findings)
- **[P1-01] Stopped blindly auto-retrying mutating FTP commands (`Delete`, `Rename`, `CreateDirectory`) on connection drops (`FtpTransferEngine.cs`)**:
  - Separated read-only `ExecuteBrowseReadWithAutoReconnectAsync` from mutating `ExecuteBrowseMutationLockedAsync` + `FtpSafeMutationExecutor`. On response loss, deletes are never re-issued automatically (preventing accidental deletion of externally recreated files), and renames/mkdirs verify post-disconnect 3-state existence before deciding outcome.
- **[P1-02] Enforced 3-state destination existence verification inside `RenameAsync`'s cross-process lock (`FtpTransferEngine.cs`, `MainForm.cs`)**:
  - Checks both files and directories via `CheckRemoteItemExistsThreeStateAsync` after acquiring `PathOperationLock`, rejecting both `Exists` and `Unknown`.
- **[P1-03] Eliminated cross-batch download filename collisions and false `skipSameSize` skips (`FtpTransferEngine.cs`)**:
  - Appended a deterministic 8-char SHA-256 hash only when Windows sanitization alters a remote segment (e.g., `/data:a.csv` vs `/data?a.csv`), keeping standard filenames clean while `ResolveDownloadLocalPathForDisk` disambiguates on-disk case-variant collisions across batches.

### Fixed & Improved (All 9 P2 Findings + 36 xUnit Fault-Injection & Regression Tests)
- **[P2-04]** Verified pre/post remote size and modified time against downloaded temp files before moving recovery exports to their final path, rolling back the file if manifest persistence fails and recording `integrityVerification` + `matchedInspectedSize`.
- **[P2-05]** Passed inspected `ExpectedCandidateMetadata` (`Size`, `ModifiedUtc`) into all manual recovery actions and aborted before modifying anything if remote content changed after inspection.
- **[P2-06]** Added `InvalidateAndRefreshAfterRecoveryFailure` in `MainForm.cs` so failed recovery operations immediately clear stale candidate states and disable mutation buttons if reload fails.
- **[P2-07]** Converted journal-preserving exceptions in `UploadFileAtomicSafeAsync` into `NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired)` to prevent redundant auto-retries.
- **[P2-08]** Tracked `_remoteListValid`, `_remoteLoadedSessionId`, `_remoteLoadedPath`, and `_isRemoteMutationRunning` in `MainForm.cs`, invalidating stale views on disconnect or listing failure, binding preview sessions/destinations to confirmation dialogs, and locking remote mutations.
- **[P2-09]** Introduced `DisposableConnectionHolder<AsyncFtpClient>` across `ScanRecursiveAsync` and all callers so replacement connections created during retries are deterministically disposed on cancellation or exceptions.
- **[P2-10]** Preserved all unexecuted upload and mixed download jobs in `TransferResult.Failures` (`BuildAbortedBackupRetryItems`) when pre-upload backup aborts, and populated the retry list in `FinishTransfer`.
- **[P2-11]** Staged the running uninstaller to a unique `._ftpdx_del_<32hex>.exe` name before deferred cleanup and acquired `Local\FTPDX.Setup.Lock` Mutex inside the PowerShell cleanup loop so immediate reinstalls are never disrupted.
- **[P2-12]** Validated every `install_manifest.txt` entry and deletion target through `IsAllowedFtpdxDistributionRelativePath` during uninstall to protect unrelated user files.
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` from 27 to 36 tests, including simulated network-drop fault-injection tests for delete/rename, connection-holder disposal, cross-batch collisions, metadata drift detection, deferred cleanup staging, and tampered-manifest protection.

## [v0.7.10] - 2026-12-07

### Security & Critical Fixes (All 2 P1 Findings)
- **[P1-01] Preserved restore-source metadata when restoring a staged current `.ftpdxcur` file (`UploadRecoveryJournal.cs`, `FtpTransferEngine.cs`)**:
  - Added `UploadRecoveryJournal.PreserveCurrentStagedBeforeOverwrite` so any existing `StagedCurrentMainRemotePath`—even when selected as the restore source—is persisted into `StagedCurrentMainHistory` before staging the new `.ftpdxcur`, keeping SchemaVersion 3 fully compatible and ensuring no reference is lost on disconnect or failure.
- **[P1-02] Stopped auto-deleting the displaced main file after manual restore (`FtpTransferEngine.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Removed post-restore auto-deletion of `stagedCurrentMain` in `ResolveRecoveryRestoreCandidateAsync`; the previous main file is preserved as a `.ftpdxcur` candidate matching the confirmation prompt, and can be deleted explicitly via single-candidate delete or Keep Main.

### Fixed & Improved (All 6 P2 Findings + 27 xUnit Regression Tests)
- **[P2-03]** Blocked closing the Recovery Manager dialog (`×` / `Alt+F4`) and locked MainForm connect/disconnect/transfer/exit via `_isRecoveryOperationRunning` while a recovery action is executing.
- **[P2-04]** Enforced atomic verification of `expectedResourceKey`, `expectedUpdatedAtUtc`, and auxiliary candidate membership inside `TryClaimForManualResolutionStrict` across all manual recovery actions.
- **[P2-05]** Added user-approved quarantine (`FindUnverifiedOrphanedTxTempFiles` + `QuarantineUnverifiedTxTempFiles`) so 0-byte or partial initial `._ftpdx_tx.json.<32hex>.tmp` crash artifacts are safely moved outside the install directory without deletion, enabling clean reinstallation.
- **[P2-06]** Updated `DownloadRecoveryCandidatesToLocalAsync` to compute real saved file sizes and SHA-256 hashes and incrementally update `recovery_export_manifest.json` (`completedAll`, `savedCount`, `failedCount`, per-file errors) after each candidate.
- **[P2-07]** Prevented deleting `.ftpdxtmp` in `UploadFileAtomicSafeAsync`'s `finally` block when upload succeeded (`tempUploadTransferReturnedSuccess`) but size verification failed, or when local source integrity and main file existence cannot be verified.
- **[P2-08]** Added `throwIfCleanupIncomplete: true` in `ExecuteWindowsRegistrationAndCleanup` during recovery plus explicit `._ftpdx_tx.json` guards in `InstallCore` and `UninstallCore` so a new transaction can never overwrite an unfinished `CleanupPending` marker.
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` from 22 to 27 regression tests covering all v0.7.10 fixes.

## [v0.7.9] - 2026-12-07

### Build Fix (P0: 1 Finding)
- **[P0-01] Fixed C# string literal syntax error in `installer/InstallerEngine.cs` (`IsVerifiedOrphanedTxTempFile`)** and hardened validation into strict JSON `InstallTransactionRecord` parsing.

### Security & Critical Fixes (All 4 P1 Findings)
- **[P1-02] Preserved corrupt, hash-mismatched, and stale recovery journals during uninstallation (`installer/InstallerEngine.cs`)**:
  - Upgraded `CheckPendingRecoveryJournal` to validate `SchemaVersion`, `Generation`, `EntriesSha256` (including exact SHA-256 verification of empty arrays), and `recovery_journal.gen` regression; `UninstallCore` now always excludes `recovery_journal.*` artifacts from user-data deletion.
- **[P1-03] Blocked shared user-data deletion while any portable/other FTPDX instance is running & unified journal Mutex (`installer/InstallerEngine.cs`)**:
  - Checks `IsAnyFtpdxProcessRunning()` before deleting `%AppData%\FTPDX` and acquires the shared `Local\FTPDX.RecoveryJournal.Lock` cross-process Mutex.
- **[P1-04] Eliminated unapproved candidate deletions in manual recovery (`FtpTransferEngine.cs`, `MainForm.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `ResolveRecoveryKeepAllUnlockAsync` deletes zero server files; `ResolveRecoveryRestoreCandidateAsync` preserves all other existing candidates (including `StagedCurrentMainHistory`); `ResolveRecoveryKeepMainAsync` deletes only auxiliary paths explicitly listed and approved in the confirmation dialog.
- **[P1-05] Isolated automated tests from real Windows Registry & shortcuts via `IWindowsIntegrationService` (`installer/InstallerEngine.cs`, `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs`)**:
  - Extracted Registry, shortcut, and process checks behind `IWindowsIntegrationService` and injected `FakeWindowsIntegrationService` in xUnit tests so developer machines are never modified.

### Fixed & Improved (All 5 P2 Findings + 22 xUnit Regression Tests)
- **[P2-06]** Added per-candidate Recovery Manager UI listing Main, `.ftpdxold`, `.ftpdxtmp`, `.ftpdxcur`, and every `StagedCurrentMainHistory` item for individual restore, delete, and local export.
- **[P2-07]** Added collision-free `DownloadRecoveryCandidatesToLocalAsync` using unique `FTPDX_Recovery_{timestamp}_{entryId}_{guid}` directories, sanitized filenames, `overwrite: false`, and `recovery_export_manifest.json`.
- **[P2-08]** Unified normal-upload `finally` temp cleanup so complete `.ftpdxtmp` files are only deleted when main file existence is verified (`IsMainFileConfirmedPresentAsync`) or the user explicitly canceled/skipped before staging.
- **[P2-09]** Tightened `IsVerifiedOrphanedTxTempFile` to reject 0-byte, whitespace, partial, and wrong-target `.tmp` files, accepting only complete valid `InstallTransactionRecord` JSON matching `installDir`.
- **[P2-10]** Prevented auto-deleting `.ftpdxold` during `Swapped` / `OldCleanupPending` auto-recovery when `ExpectedNewSize < 0` or live main size cannot be verified.

## [v0.7.8] - 2026-12-07

### Security & Critical Fixes (All 4 P1 Findings)
- **[P1-01] Fixed v0.7.6 / v0.7.7 recovery journal hash incompatibility (`UploadRecoveryJournal.cs`)**:
  - Bumped `UploadJournalDocument.CurrentSchemaVersion` to `3` and added immutable legacy DTOs (`UploadJournalEntryV2_076` and `UploadJournalEntryV2_077`) to verify authentic SchemaVersion 2 SHA-256 hashes before migrating cleanly to SchemaVersion 3.
- **[P1-02] Prevented losing existing `.ftpdxcur` staged-file records on manual restore retry (`UploadRecoveryJournal.cs`, `FtpTransferEngine.cs`)**:
  - Added `StagedCurrentMainHistory` protected by `EntryBlocksOperation`; `ResolveRecoveryRestoreOldAsync` now checks for any existing `.ftpdxcur` on the server before staging a new one, preserving it in history and halting safely rather than overwriting the reference.
- **[P1-03] Prevented auto-recovery from deleting sole remaining complete `.ftpdxtmp` files (`FtpTransferEngine.cs`)**:
  - Always verifies main file existence before temp cleanup; when both main and `.ftpdxold` are absent and a complete (or size-unverified) `.ftpdxtmp` remains, preserves it under `ManualReviewRequired` instead of auto-deleting.
- **[P1-04] Protected unresolved/unreadable recovery journals during uninstallation (`installer/InstallerEngine.cs`, `installer/SetupForm.cs`)**:
  - Added `CheckPendingRecoveryJournal` warning before uninstall and excluded `recovery_journal.json`, `.bak`, `.gen`, and `.corrupt.*` from user-data deletion whenever unresolved or unreadable entries exist.

### Fixed & Improved (All 7 P2 Findings + 21 xUnit Regression Tests)
- **[P2-05]** Required `ExpectedNewSize >= 0` and exact size match for `ResolveRecoveryRestoreFromTempAsync`, and added **Save Candidates Locally...** (`DownloadRecoveryCandidateToLocalAsync`) for safe offline inspection.
- **[P2-06]** Added full 4th-file (`.ftpdxcur`) inspection to `RecoveryRemoteStatus`, added **Restore Staged Current (.ftpdxcur)** (`ResolveRecoveryRestoreFromStagedCurrentAsync`), and enforced `.ftpdxcur` resolution across all manual actions.
- **[P2-07]** Fixed legacy v0.7.4/v0.7.5 installer marker re-recovery after `RollbackFailed` by persisting `IsLegacyMigrated` and deriving `TransactionId` from the original rollback folder suffix.
- **[P2-08]** Made `BackedUpFileMetadata` (Size + SHA-256) mandatory for all `BackedUpRelativePaths` in SchemaVersion 2 non-legacy installer records and failed closed in `ExecuteVerifiedRollback` whenever missing.
- **[P2-09]** Blocked unversioned legacy array journal auto-migration when `recovery_journal.gen` already exists, closing generation-rollback bypasses.
- **[P2-10]** Added signature-verified recognition and safe cleanup (`IsVerifiedOrphanedTxTempFile`) for orphaned initial `._ftpdx_tx.json.<32hex>.tmp` files after mid-write crashes.
- **[P2-11]** Added pre-uninstall incomplete transaction recovery in `UninstallCore` so residual installer transactions and rollback directories are cleanly resolved before removing binaries.
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` from 15 to 21 regression tests covering authentic v0.7.6/v0.7.7 hash migration, invalid numeric & string states, sidecar-blocked legacy array rollback, legacy installer `RollbackFailed` re-recovery, missing SHA-256 rejection, orphaned `.tmp` recovery, and uninstall recovery-journal protection.

## [v0.7.7] - 2026-12-07

### Security & Critical Fixes (All 5 P1 Findings)
- **[P1-01] Eliminated direct pre-delete in manual recovery (`FtpTransferEngine.cs`, `UploadRecoveryJournal.cs`)**:
  - `ResolveRecoveryRestoreOldAsync` now stages an existing main file to a journaled `.ftpdxcur` path (`ManualRestoreStaging`) before renaming `.ftpdxold` into place, rolls back `.ftpdxcur` if the rename fails, and aborts safely if main file state is `Unknown`.
- **[P1-02] Hardened 'Keep Both' & live-status UI gating + added 'Restore From Temp' (`FtpTransferEngine.cs`, `MainForm.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `ResolveRecoveryKeepBothUnlockAsync` strictly verifies both main and `.ftpdxold` exist before unlocking, preventing deletion of a sole remaining `.ftpdxtmp`. Recovery dialog buttons now enable strictly from live server inspection results, plus added `ResolveRecoveryRestoreFromTempAsync`.
- **[P1-03] Verified installer rollback integrity without silent skip (`installer/InstallerEngine.cs`)**:
  - Recorded `BackedUpFileMetadata` (Size + SHA-256) and unified `ExecuteVerifiedRollback` across live failure and restart recovery; missing backup files never skip silently and preserve `RollbackFailed` state + rollback directory.
- **[P1-04] Strict installer transaction allow-list & schema validation (`installer/InstallerEngine.cs`)**:
  - Enforced `SchemaVersion`, defined enum `State`, `TransactionId` binding in stage/rollback folder names, official FTPDX distribution allow-list (`IsAllowedFtpdxDistributionRelativePath`), non-empty allow-list on non-Preparing states, and disjointness of backed-up vs. newly-created lists.
- **[P1-05] Blocked remote path alias bypass in lock/recovery protection (`UploadRecoveryJournal.cs`)**:
  - Added lock-comparison canonicalization (`CanonicalizeRemotePathForLockComparison`) resolving `.`, `..`, duplicate `//`, and conservative case-insensitive matching while preserving exact remote paths for actual FTP commands.

### Fixed & Improved (All 7 P2 Findings + Expanded xUnit Tests)
- **[P2-06]** Unified strict post-delete verification (`EnsureRemoteFileDeletedStrictAsync`) across automatic and manual recovery so `Unknown` never clears the journal.
- **[P2-07]** Prevented deleting `.ftpdxtmp` during `DirectSwapPending` recovery or `finally` when main file existence is unconfirmed or commit state is ambiguous.
- **[P2-08]** Required non-empty `EntriesSha256`, `Generation >= 1`, defined `State` values, and strict error detection for corrupt `recovery_journal.gen` sidecars.
- **[P2-09]** Persisted `Preparing` transaction marker **before** creating `stageDir` so crashes during staging recover cleanly.
- **[P2-10]** Tracked `NewlyCreatedRelativeDirs` and removed empty created directories (e.g., `lang`) on new-install rollback so reinstalls succeed immediately.
- **[P2-11]** Added safe detection and validated migration (`TryMigrateLegacyV074OrV075Transaction`) for v0.7.4/v0.7.5 installer transaction markers.
- **[P2-12]** Resumed Windows registration, startup, and shortcuts via `ExecuteWindowsRegistrationAndCleanup` when recovering from `Committed` or `Registering` states instead of skipping directly to cleanup.
- **[Tests]** Expanded `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` to 15 regression tests covering path aliases, missing SHA-256, corrupt sidecars, Preparing recovery, empty subdir cleanup, missing-backup rollback fail-closed, and legacy v0.7.5 marker migration.

## [v0.7.6] - 2026-12-07

### Build Fix (P0: 1 Finding)
- **[P0-01] Fixed CS0103 compile error in `UploadRecoveryJournal` calling private `FtpTransferEngine.TryDeleteFile` (`UploadRecoveryJournal.cs`)**:
  - Extracted recovery journal into its own clean module `UploadRecoveryJournal.cs` with dedicated `TryDeleteLocalTempFile`.

### Security & Critical Fixes (All 8 P1 Findings)
- **[P1-02] Restored v0.7.4 numeric enum compatibility & versioned journal schema (`UploadRecoveryJournal.cs`)**:
  - Fixed `UploadJournalState` numeric values `0..6` to match v0.7.4 exactly, serialized enums as strings inside `UploadJournalDocument` (`SchemaVersion = 2`, `Generation`, `EntriesSha256`), auto-migrated v0.7.4 legacy arrays, and safely isolated ambiguous v0.7.5 numeric entries as `ManualReviewRequired`.
- **[P1-03] Distinguished direct-rename response loss from explicit rejection (`FtpTransferEngine.cs`)**:
  - Persists `DirectSwapPending` + `ExpectedNewSize` before direct rename, separated journal removal from the rename `try` block, and verifies temp/main existence and size (`VerifyDirectSwapOutcomeAsync`) before falling back to `.ftpdxold` staging or halting as `CommitStateUnknown`.
- **[P1-04] Implemented 3-state rollback verification (`RollbackOutcome`: `Restored` / `Failed` / `Unknown`) (`FtpTransferEngine.cs`)**:
  - Never treats `main == Exists` alone as restored; renames only when `old == Exists && main == NotFound`, verifies `main == Exists && old == NotFound` and original size match afterward, and preserves `OldRemotePath` on `Unknown` (`ManualReviewRequired`).
- **[P1-05] Prevented silent rollback to stale `.bak` journal on primary corruption (`UploadRecoveryJournal.cs`)**:
  - Added generation sidecar (`recovery_journal.gen`), `EntriesSha256` verification, and direct `File.GetAttributes` checks; fails closed and preserves `.corrupt` rather than silently loading an older generation.
- **[P1-06] Prevented concurrent multi-process recovery of the same job (`UploadRecoveryJournal.cs`, `FtpTransferEngine.cs`)**:
  - Added 3-state owner liveness (`Live` / `Dead` / `Unknown`) and atomic Mutex-protected `TryClaimForRecoveryStrict` / `ReleaseClaimStrict`.
- **[P1-07] Blocked parent directory delete/rename & direct temp/old file tampering on protected paths (`UploadRecoveryJournal.cs`, `FtpTransferEngine.cs`)**:
  - Unified `EntryBlocksOperation` across `RemotePath`, `TempRemotePath`, `OldRemotePath`, ancestor directories, and rename targets, with cross-process `PathOperationLock` in `RenameAsync` and `DeleteItemAsync`.
- **[P1-08] Eliminated accidental post-commit rollback in installer (`installer/InstallerEngine.cs`)**:
  - Added `InstallTransactionState` (`Preparing` → `Installing` → `Committed` → `Registering` → `CleanupPending` → `Completed` / `RollbackFailed`); residual rollback directories after `Committed` trigger cleanup only, never rollback.
- **[P1-09] Hardened incomplete-transaction validation & added post-recovery directory re-validation (`installer/InstallerEngine.cs`)**:
  - Requires a valid `._ftpdx_tx.json` with matching `TargetInstallDir` and verified direct-child stage/rollback paths; re-runs `ValidateTargetDirectoryForInstall` after recovery completes.

### Fixed & Improved (All 6 P2 Findings + Automated xUnit Suite)
- **[P2-10 / P2-11]** Upgraded 3-state existence checks with `MLST` / `MLSD` capability awareness and separate handling for FTPDX-managed `.ftpdxtmp`/`.ftpdxold` files so cleanup never stalls in `Unknown`.
- **[P2-12]** Added **Pending Recovery Manager** GUI (`Commands → Pending Recovery Manager...`) with live remote inspection, Restore Original, Keep Current Main, and Keep Both & Unlock actions, plus automatic prompt on connect.
- **[P2-13]** Fixed local scan cancel prefix bug (`C:\data` vs `C:\database\config.php`) using `IsPathUnderDirectory`.
- **[P2-14]** Separated retry-verification `SiteKey` from encryption-independent remote-lock `ResourceKey`.
- **[P2-15]** Brought Windows Apps & Features registration inside transaction state (`Registering`) and treated optional shortcut errors as non-fatal warnings.
- **[Automated Tests]** Added xUnit regression test suite (`tests/FTPDX.Tests/`) and wired `dotnet test` into `.github/workflows/build-and-release.yml`.

## [v0.7.5] - 2026-12-07

### Security & Critical Fixes (All 6 P1 Findings + Build Fix)
- **[P1-01] Strict pre-operation journal persistence with `.bak` backup & corrupt detection (`FtpTransferEngine.cs`)**:
  - Removed silent `catch { }` in `UploadRecoveryJournal`. Persists `TempUploadPending` **before** uploading any temp file and aborts remote operations if journal write fails. Maintains `.bak` of valid journal JSON and distinguishes corrupt/unreadable journals from empty ones.
- **[P1-02] Prevented premature journal deletion when recovery is unconfirmed (`FtpTransferEngine.cs`)**:
  - `RecoverPendingJournalEntriesAsync` now removes entries **only** when main file state, temp file absence, and old-staged file resolution are all deterministically verified. Retains entries on `Unknown`, dual-existence (`ManualReviewRequired`), or failed post-swap `.ftpdxold` cleanup (`OldCleanupPending`).
- **[P1-03] Excluded ambiguous/recovery-pending outcomes from auto-retry & blocked unsafe path ops (`FtpTransferEngine.cs`)**:
  - Added `SafeUploadOutcome`, `NonRetryableTransferException`, and 3-state `OldStageConfirmation` so `RecoveryRequired` and `CommitStateUnknown` are never auto-retried, and blocked concurrent upload/rename/delete on paths with unresolved journal entries.
- **[P1-04] Cross-process Mutex & live-owner protection for recovery journal (`FtpTransferEngine.cs`)**:
  - Replaced process-local lock with `Local\FTPDX.RecoveryJournal.Lock` `Mutex` and recorded `OwnerProcessId`, `OwnerProcessStartUtcTicks`, `OwnerInstanceId`, and `OwnerSessionId` so another FTPDX instance never interferes with active transfers.
- **[P1-05] Transactional manifest commit preventing retry bypass (`FtpTransferEngine.cs`)**:
  - Updated `WriteBackupManifestStrict` to commit in-memory `Snapshots` **only after** `manifest.json` is atomically saved, throwing `NonRetryableTransferException` on failure so auto-retry cannot bypass manifest persistence.
- **[P1-06] Collision-free multi-instance backup folders (`FtpTransferEngine.cs`)**:
  - Named backup snapshots `{yyyyMMdd_HHmmss}_{8-char-GUID}` so simultaneous uploads from multiple FTPDX processes never share a directory.
- **[Build Fix]** Added missing `using System.Text;` and `using System.Diagnostics;` to `FtpTransferEngine.cs`.

### Fixed & Improved (All 9 P2 Findings)
- **[P2-07]** Separated existing-overwrite user approval from initial `NotFound` and re-verified overwrite consent right before commit swap if a file was created during upload.
- **[P2-08]** Forced re-backup whenever **either** file size or modified timestamp is missing or differs by any amount.
- **[P2-09]** Hardened parent-directory absence checks with `FtpListOption.AllFiles`, case-insensitive collision guards (`Unknown`), and hidden-dotfile visibility checks.
- **[P2-10]** Preserved `InsideTargetFolder` on `TransferJob` so retrying failed filtered-download scans never drops matched subfolder contents.
- **[P2-11]** Preserved unfinished `CanceledItems` when canceling during local scan, remote scan, pre-upload backup, or retry re-scan.
- **[P2-12]** Checked incomplete installer transactions (`._ftpdx_tx.json`) before normal folder validation and added automatic recovery (`RecoverIncompleteTransactionUnlocked`) using incrementally persisted transaction records.
- **[P2-13]** Added cross-process `Local\FTPDX.Setup.Lock` `Mutex` across installer and uninstaller operations.
- **[P2-14]** Replaced `File.Exists`/`Directory.Exists` guards with direct `File.GetAttributes` calls (failing closed on access-denied/broken links) in both `FtpTransferEngine` and `InstallerEngine`.
- **[P2-15]** Rejected any negative uploaded temp file size (`uploadedSize < 0`, including `-1`) instead of committing swap.

## [v0.7.4] - 2026-12-07

### Security & Critical Fixes (All 6 P1 Findings)
- **[P1-01] Eliminated cross-account retry between case-variant FTP usernames & encryption modes (`FtpTransferEngine.cs`, `MainForm.cs`)**:
  - Updated `BuildSiteKey` to lowercase only hostnames while preserving exact case-sensitive usernames (`Ordinal`) and `EncryptionOption`, switched `_failedItemsBySite` to `StringComparer.Ordinal`, rejected empty `SiteKey`s, and enforced strict matching in both UI and engine (`RetryFailedItemsAsync`).
- **[P1-02] Persistent recovery journal & reconnect-backed rollback for atomic uploads (`FtpTransferEngine.cs`)**:
  - Added `%AppData%\FTPDX\recovery_journal.json` tracking temp/staged-old states, reconnect-backed rollback when swap fails on dropped sockets, and automatic startup/connect recovery (`RecoverPendingJournalEntriesAsync`).
- **[P1-03] Fail-closed 3-state remote existence verification (`FtpTransferEngine.cs`)**:
  - Stopped treating FTP `550` or unsupported `SIZE` as `NotFound`; `NotFound` is now returned only when listing the nearest existing ancestor directory confirms absence, returning `Unknown` otherwise.
- **[P1-04] Isolated backup files under `files/` & serialized manifest updates (`FtpTransferEngine.cs`)**:
  - Stored actual backed-up files under `{snapshotDir}\files\...` so root-level `manifest.json` / `transfer_result.json` on the server can never collide with metadata; added `ManifestSyncRoot` locking and shared `UsedBackupLocalPaths` reuse during re-backup.
- **[P1-05] Full ancestor-to-root ReparsePoint verification & fail-closed attribute checks (`FtpTransferEngine.cs`, `installer/InstallerEngine.cs`)**:
  - Walked every existing segment from drive/UNC root down to the target path (`ValidateNoReparsePointFromRoot`), failing closed if attributes cannot be read.
- **[P1-06] Preserved rollback folder on partial rollback failure (`installer/InstallerEngine.cs`, `installer/SetupForm.cs`)**:
  - Tracked per-file rollback results and preserved `._ftpdx_rollback_*` whenever any file fails to restore, surfacing exact recovery details; added incomplete transaction detection (`._ftpdx_tx.json`).

### Fixed & Improved (All 11 P2 Findings + P3 Enhancements)
- **[P2-07]** Moved pre-overwrite remote change verification to execute **after** temp file upload and **immediately before** commit swap, treating unavailable metadata as changed.
- **[P2-08]** Enforced backup file size validation, strict SHA-256 hashing, mandatory manifest persistence (aborts upload on write failure), and `GetListing` fallback size checks for uploaded temp files.
- **[P2-09]** Separated `TransferJobKind.DirectoryScan` from `FileTransfer` so retrying failed directory scans re-scans the directory properly.
- **[P2-10]** Replaced `IgnoreInaccessible = true` with explicit per-directory enumeration to record every access-denied folder/file, and propagated preview `ScanErrors` into final `TransferResult`.
- **[P2-11]** Returned `CanceledItems` on transfer cancellation so users can resume only unfinished/canceled jobs via Retry, and displayed remaining count in status.
- **[P2-12]** Removed backslash replacement from `ValidateExactRemotePath` and restricted `NormalizeRemotePath` solely to user-typed path bar / initial paths.
- **[P2-13]** Fixed `BookmarkManager` executing saves when `Mutex.WaitOne` timed out; now throws `TimeoutException` safely.
- **[P2-14]** Stored original `LocalBaseDir` per `TransferJob` so retrying failed downloads works even after navigating the Local pane elsewhere.
- **[P2-15]** Deferred deleting `install_manifest.txt`, `FTPDX_Uninstaller.exe`, and registry entries until all core files succeed during uninstall.
- **[P2-16]** Registered `.ftpdxtmp` for immediate cleanup before upload starts, with reconnect cleanup and journal-backed deferred recovery on drops.
- **[P2-17]** Restricted installs to empty directories or verified existing FTPDX installations to prevent overwriting unrelated files.
- **[P3]** Replaced `Progress<FtpProgress>` with synchronous `SyncProgress<T>` to eliminate post-completion byte double-counting, expanded `THIRD_PARTY_NOTICES.md` with full MIT notices, and bundled it into all portable ZIPs and Setup EXEs.

## [v0.7.3] - 2026-12-07

### Security & Critical Fixes (All 6 P1 Findings)
- **[P1-01] Blocked cross-server retry of failed transfers (`FtpTransferEngine.cs`, `MainForm.cs`)**:
  - Attached `SiteKey`, `Host`, `Port`, `User`, and `SessionId` to `FailedTransferItem`, scoped failed lists per site (`_failedItemsBySite`), cleared visible failures on disconnect, and strictly enforced site matching before retrying.
- **[P1-02] Prevented bookmark/host mismatch while connected (`MainForm.cs`, `FtpTransferEngine.cs`)**:
  - Locked connection inputs and bookmark switching while connected or transferring, displayed the actual connected target (`user@host:port`) in upload, preview, rename, and delete dialogs, and anchored backup site labels to the actual connected server.
- **[P1-03] Atomic safe upload to prevent remote file corruption on drops (`FtpTransferEngine.cs`)**:
  - Implemented `UploadFileAtomicSafeAsync`: uploads to `.ftpdxtmp`, verifies size, renames into place, and falls back to `.ftpdxold` staging with automatic rollback on servers that reject direct overwrite-renames.
- **[P1-04] Enabled TLS certificate verification by default (`MainForm.cs`, `BookmarkManager.cs`, `FtpTransferEngine.cs`, `FfftpIniMigrator.cs`)**:
  - Changed default `AllowInvalidCert` from `true` to `false` for new connections, bookmarks, and INI imports while preserving existing saved bookmarks.
- **[P1-05] Defended against junction/symlink out-of-root writes across all paths (`FtpTransferEngine.cs`, `installer/InstallerEngine.cs`)**:
  - Added `ValidateNoReparsePointInPathHierarchy` across downloads, pre-upload backups, and installer/uninstaller file operations.
- **[P1-06] Eliminated weak default-key password exports (`MainForm.cs`, `FfftpIniMigrator.cs`)**:
  - Defaulted INI export to excluding passwords; including passwords now requires a custom master password or explicit opt-in to FFFTP fixed-key compatibility mode.

### Fixed & Improved (All 13 P2 + 4 P3 Findings)
- **[P2-07 / P2-08]** Added backup `manifest.json` (original remote paths, relative backup paths, SHA-256, rename flags) + `transfer_result.json`, and pre-overwrite change detection with automatic re-backup.
- **[P2-09]** Added 3-state remote existence checks (`Exists` / `NotFound` / `Unknown`) so indeterminate server responses fail safely instead of treating existing files as new.
- **[P2-10]** Tracked and surfaced directory scan failures (550, access denied, max depth, timeouts) in final failure counts and the Failed Transfers list.
- **[P2-11]** Blocked directly selected symlink/junction roots and re-verified `ReparsePoint` right before upload.
- **[P2-12]** Added unified `JobLifecycleState` tracking so canceled or auth-stopped transfers never lose in-flight or pending jobs.
- **[P2-13]** Separated user input normalization (`NormalizeRemotePath`) from exact server path validation (`ValidateExactRemotePath`), preserving trailing spaces while rejecting control characters (`CR`/`LF`/`NUL`) with exceptions.
- **[P2-14]** Locked established Explicit/Implicit FTPS encryption modes per session to block plaintext downgrade on reconnects or workers.
- **[P2-15]** Updated `FluentFTP` to `52.1.0` (socket-timeout crash fix, improved existence checks, improved reconnect stability).
- **[P2-16]** Moved local upload enumeration off the UI thread (`Task.Run`) with live scan progress and cancellation support.
- **[P2-17]** Added cross-process `Mutex` locking, reload-and-merge atomic operations (`UpsertAtomic` / `DeleteAtomic` / `ImportAtomic`), and valid-JSON-only `.bak` rotation in `BookmarkManager`.
- **[P2-18 / P2-19]** Upgraded `InstallerEngine` to transactional staging with full rollback on install failure, strict manifest write checks, and verified deletion tracking that preserves Windows Apps & Features registration if core files remain locked.
- **[P3-20 / 21 / 22 / 25]** Forced final progress bar sync on completion, wired `IProgress<FtpProgress>` for real-time large-file throughput/progress, unified secret masking via `LogSanitizer`, and added `THIRD_PARTY_NOTICES.md`.

## [v0.7.2] - 2026-12-07

### Fixed
- **Fixed status bar & progress bar clobbering during `FinishTransfer` modal dialogs (`MainForm.cs`)**:
  - Added `_isProgressDisplayActive` guard so the 100ms UI timer cannot overwrite the final abort/completion status back to in-progress backup/transfer text while an alert dialog or post-upload refresh is active.
- **Preserved Failed Transfers list if Pre-Upload Backup aborts during Retry (`MainForm.cs`)**:
  - When retrying failed uploads and pre-upload backup aborts before any upload starts, the existing Failed tab items are preserved instead of being cleared so users can retry again after resolving the issue.
- **Fixed `ArgumentException` when using UNC network shares (`\\server\share\...`) as backup root (`FtpTransferEngine.cs`, `MainForm.cs`)**:
  - Scoped `DriveInfo` free-space checks strictly to drive-letter roots (`C:\`, etc.) so NAS / UNC backup paths work cleanly.
- **Avoided premature backup folder creation before upload confirmation (`MainForm.cs`)**:
  - Deferred `Directory.CreateDirectory` until backup execution actually starts so canceling the upload confirmation prompt leaves no stray folders behind.
- **Prevented concurrent `File.Move` collisions in parallel pre-upload backup (`FtpTransferEngine.cs`)**:
  - Deduplicates upload targets and pre-resolves collision-free destination paths via `EnsureUniqueLocalPath` before enqueuing into backup workers.
- **Fixed installer mode badge flipping when toggling language/theme on the Completion screen (`installer/SetupForm.cs`)**:
  - Scoped `RefreshDirectoryStatus` strictly to the Configure stage.

## [v0.7.1] - 2026-12-07

### Fixed & Improved
- **Hardened pre-upload backup edge cases, UI/INI parity, and full documentation sync (`FtpTransferEngine.cs`, `MainForm.cs`, `FfftpIniMigrator.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - **Same-Second Snapshot Collision Guard**: Automatically appends milliseconds/sequence (`yyyyMMdd_HHmmss_fff`) when consecutive uploads occur within the same second so backup snapshots never merge.
  - **Incomplete Verification Abort Guard**: Safely aborts upload if backup workers exit before verifying every target file (`checked < total`).
  - **Accurate Unset Backup Status in Preview & Confirm Dialogs**: Fixed an issue where enabling Pre-Upload Backup without choosing a folder yet displayed as `OFF` in transfer preview/confirmation; now accurately displays `ON (folder not set yet)`.
  - **Theme Consistency & INI Migration Parity**: Registered backup Browse/Open buttons in `_neutralButtons`, and added `FTPDX_EnableUploadBackup` / `FTPDX_UploadBackupDir` support in `FfftpIniMigrator` for lossless cross-PC bookmark migration.
  - **Full README, In-App Help & Docs Sync**: Updated in-app `help.body` (JA/EN), `README.md`, `README.en.md`, `README.txt`, `README.en.txt`, and all Japanese/English documents under `docs/` with the v0.6.4–v0.7.1 High-DPI installer, pre-upload auto-backup workflows, and updated `settings.json` / `bookmarks.json` schemas.

## [v0.7.0] - 2026-12-07

### Added
- **Automatic Pre-Upload Remote Backup (`FtpTransferEngine.cs`, `MainForm.cs`, `AppSettings.cs`, `BookmarkManager.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - **Fast Parallel Backup of Overwritten Files Only**: When **Pre-Upload Backup** is enabled with a local destination folder, FTPDX checks the server before every upload (direct upload, preview-confirmed upload, or upload retry) and automatically downloads only existing remote files in parallel before overwriting them. Brand-new files are skipped without creating empty snapshot folders.
  - **Collision-Free Versioned Snapshot Layout**: Automatically organizes backups under `{BackupRoot}\{BookmarkOrHost}\{yyyyMMdd_HHmmss}\{RemoteRelativePath}` using `BuildSafeLocalPath` and atomic `.ftpdxtmp` writes so you can roll back cleanly at any time.
  - **Strict Fail-Safe Protection**: Validates backup folder availability and free disk space (>= 20 MB) beforehand; if any backup download fails or is canceled, the upload is safely aborted before any file on the server is overwritten.
  - **Persistent & Per-Bookmark Settings + Full UI Integration**: Added checkbox, folder path input, Browse, and Open controls to the action bar and **Command** menu, persisted in `settings.json` and optionally per bookmark. Displays active backup destination in both the upload confirmation dialog and transfer preview, plus live backup progress in the status bar.

## [v0.6.6] - 2026-12-07

### Fixed
- **Fixed silent startup crash in `FTPDX_Setup_v0.6.5.exe` (`installer/SetupForm.cs`, `installer/Program.cs`)**:
  - Fixed `PillLabel` constructor calling `BackColor = Color.Transparent` before `SetStyle(ControlStyles.SupportsTransparentBackColor, true)`, which threw `ArgumentException` during field initialization before the message loop started.
  - Wrapped `Application.Run(new SetupForm(...))` in `installer/Program.cs` with `try/catch` so startup exceptions always surface a clear error dialog instead of exiting silently.

## [v0.6.5] - 2026-12-07

### Fixed
- **Fixed installer window clipping on High-DPI displays (150%–200%+ scaling) (`installer/SetupForm.cs`)**:
  - Introduced explicit `DeviceDpi`-based scaling (`ApplyDpiMetrics`, `FitWindowToContent`, and live `DpiChanged` handling) so window dimensions, card paddings, button minimum heights, and vector icons scale cleanly at any Windows display scale.
  - Upgraded `PillLabel` to measure exact text width via `TextRenderer.MeasureText`, fixing right-edge truncation on badges such as `新規インストール` / `Fresh Install`.
  - Updated `StepIndicatorBar` to scale badge circles and connectors dynamically based on DPI and measured label widths.
  - Computed wrap `MaximumSize` dynamically from current client width, preventing clipped footer buttons and hidden option rows, while making the dialog resizable with working-area clamping and `AutoScroll` fallback for compact screens.

## [v0.6.4] - 2026-12-06

### Improved
- **Complete UI/UX overhaul of the Windows Installer & Uninstaller with unified FTPDX design language (`installer/SetupForm.cs`, `installer/InstallerEngine.cs`)**:
  - **Unified Color System & Light/Dark Theme Switching**: Adopts the exact `ThemeManager` Light/Dark color palettes from the main FTPDX app, automatically reads `%AppData%\FTPDX\settings.json` for theme preference, and provides vector Sun/Moon theme buttons (with native Windows 10/11 dark title bar support via DWM) alongside a Globe language toggle button (`EN` / `日本語`).
  - **Gradient Hero Header & 3-Step Progress Bar**: Adds a GDI+ vector FTPDX brand emblem, rounded version & mode pills (`Fresh Install` / `Upgrade` / `Uninstall`), and a custom 3-step indicator (`Configure` → `Install / Uninstall` → `Complete`).
  - **Card-Based DPI-Safe Layout & Live Preflight Checks**: Rebuilt with `TableLayoutPanel`-based rounded cards for **Installation Folder** (real-time path safety validation, existing installation detection, estimated required size vs. drive free space, and Reset to Default button) and **Setup Options** (descriptive hints with full-row hover highlight and click toggling) to prevent clipping or overlap at any DPI or language.
  - **Smooth Custom Progress Bar, Live Log & Dedicated Completion Screen**: Replaces the legacy progress bar and popup completion dialog with a rounded gradient progress bar (with smooth indeterminate animation during uninstall), live timestamped log view, and a dedicated completion card featuring a green checkmark badge, installed location box, **Open Installation Folder** button, and launch checkbox.
  - Preserves all v0.6.2 security hardening including injection-free deferred self-cleanup, Zip Bomb/Zip Slip guards, and safe path validation.

## [v0.6.3] - 2026-12-06

### Fixed
- **Fixed `MSB1001: Unknown switch --no-incremental` when building Setup EXEs (`build.bat`, `build_installer.bat`, `build_standalone.bat`, `.github/workflows/build-and-release.yml`)**:
  - Removed the unsupported `--no-incremental` flag from `dotnet publish` and cleaned both `installer\obj` and `installer\bin` beforehand so the freshly generated `payload.zip` is always embedded cleanly.
- **Fixed `'Portable' is not recognized` error in `build_installer.bat`**:
  - Replaced the unescaped `&` in the header `echo` line with `+` and validated all `.bat` `echo` lines against unescaped shell metacharacters.

## [v0.6.2] - 2026-12-06

### Security
- **Eliminated uninstaller shell injection & `%TEMP%` TOCTOU (`installer/InstallerEngine.cs`)**:
  - Removed temporary `.cmd` script generation and `cmd.exe` execution. Now invokes absolute-path `System32\WindowsPowerShell\v1.0\powershell.exe` using `ArgumentList` with a fixed script and paths passed strictly via environment variables (`FTPDX_CLEANUP_EXE`, `FTPDX_CLEANUP_DIR`), making metacharacter injection (`&`, `|`, `^`, `!`, `)`, `;`) impossible.
- **Enforced TLS 1.2 / 1.3 & added connection security warnings (`FtpTransferEngine.cs`)**:
  - Forces `SslProtocols.Tls12 | SslProtocols.Tls13` on both initial connections and cached profile reconnects to prevent SSL3/TLS 1.0/1.1 downgrades, and logs explicit warnings for plain FTP or unverified certificate modes.
- **Blocked unintended uploads via local symlinks/junctions (`FtpTransferEngine.cs`)**:
  - Added `AttributesToSkip = FileAttributes.ReparsePoint` to upload enumeration and preview scans to prevent escaping outside the chosen folder or hitting circular junctions.
- **Added FTP CRLF command-injection & defense-in-depth path traversal guards (`FtpTransferEngine.cs` / `MainForm.cs`)**:
  - Rejects/strips `\r`, `\n`, `\0`, and control characters in hostnames, usernames, remote paths, and mkdir/rename inputs, and enforces final `Path.GetFullPath` base-directory containment inside `BuildSafeLocalPath`.
- **Hardened installer target validation, Zip Bomb limits & reparse safety (`installer/InstallerEngine.cs`)**:
  - Blocked quotes, control chars, and direct installation into shared root directories (`Program Files`, `UserProfile`, `Desktop`, `AppData`, `TEMP`, etc.).
  - Enforced payload caps (max 500 entries, max 500 MB uncompressed) and checked `FileAttributes.ReparsePoint` before deleting `%AppData%\FTPDX` on uninstall.
- **Hardened external parsers, process launches, error logs & GitHub Actions**:
  - Added file size / key count limits to INI import (10 MB) and language JSON import (2 MB / 2,000 keys + containment check).
  - Switched `explorer.exe` launches to full system path + `UseShellExecute = false` + `ArgumentList` and validated `StartupManager` registry paths.
  - Added 1 MB rotation and credential masking (`PASS` / `password`) to `%AppData%\FTPDX\error.log`.
  - Split GitHub Actions into least-privilege `build` (`contents: read`) and tag-only `release` (`contents: write`), plus `dotnet-install.ps1` temp cleanup in `build*.bat`.

## [v0.6.1] - 2026-12-06

### Fixed
- **Fixed stale `installer\obj` cache causing outdated or missing `payload.zip` embedding (`build.bat`, `build_installer.bat`, `build_standalone.bat`, GitHub Actions)**:
  - Cleans `installer\obj` and passes `--no-incremental` right before publishing `FTPDX.Setup.csproj`, guaranteeing the freshly generated `payload.zip` is always embedded.
  - Replaced `Compress-Archive` wildcard path handling with `[System.IO.Compression.ZipFile]::CreateFromDirectory` so repository paths containing `[` or `]` never break packaging, and added strict error/output checks.
- **Fixed uninstaller self-cleanup running before the completion dialog closed and holding directory locks (`installer/InstallerEngine.cs`, `installer/SetupForm.cs`, `installer/Program.cs`)**:
  - Deferred `ScheduleSelfCleanupAfterExit` until right before process exit (after the user dismisses the completion dialog), set `WorkingDirectory` to `%TEMP%`, and added a retry loop to remove `FTPDX_Uninstaller.exe` and the empty install folder reliably.
- **Fixed COM STA threading for `WScript.Shell` shortcut creation (`installer/InstallerEngine.cs`)**:
  - Added `CreateShortcutSafeSta` to marshal `WScript.Shell` COM calls onto a dedicated STA thread whenever invoked from `Task.Run` (MTA).
- **Hardened install path validation, locked-EXE detection & shortcut hygiene (`installer/InstallerEngine.cs`)**:
  - Added `ValidateInstallDirectory` to block drive roots (e.g. `C:\`) and Windows system directories.
  - Added a `FileShare.None` lock check on existing `FTPDX.exe` to catch running elevated processes reliably before extraction or removal.
  - Cleaned opposite-language Start Menu uninstall shortcuts on reinstall and preserved existing tracked shortcut paths.

### Improved
- **Smaller standalone builds (`build_standalone.bat`, GitHub Actions)**: Enabled `-p:EnableCompressionInSingleFile=true` on self-contained publishes to cut standalone EXE & Setup EXE sizes roughly in half.
- **Setup GUI & in-app startup sync (`installer/Program.cs`, `installer/SetupForm.cs`, `MainForm.cs`)**: Added global exception handling in Setup, disabled gray-out button styling while busy, `PerformLayout()` on language toggle, startup payload validation, proper `Font` disposal, and live `DropDownOpening` sync for the `View` startup checkmark.

## [v0.6.0] - 2026-12-06

### Added
- **Native Windows Setup Installer & Uninstaller (`installer/FTPDX.Setup.csproj`)**:
  - Pure .NET 8 WinForms Setup EXE requiring zero third-party installer tools, featuring bilingual Japanese/English UI (auto-detected with live switcher) and high-DPI support.
  - Configurable setup checkboxes:
    - Custom installation folder (default `%LocalAppData%\Programs\FTPDX`, no admin rights required)
    - Create Desktop shortcut
    - Create Start Menu shortcuts (FTPDX + Uninstaller)
    - **Launch FTPDX automatically when Windows starts** (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run\FTPDX`)
    - Launch FTPDX after installation
  - Registers in Windows **Settings → Apps → Installed apps** with a safe uninstaller (`--uninstall` / `--uninstall --quiet`) that removes only manifest-tracked files and preserves `%AppData%\FTPDX` bookmarks/settings by default.
- **Dual Portable + Installer Builds (`build.bat` / `build_installer.bat` / `build_standalone.bat` / GitHub Actions)**:
  - `build.bat` (and `build_installer.bat`) generates BOTH the existing no-install portable EXE (`dist\FTPDX.exe`) and the Setup Installer EXE (`dist-installer\FTPDX_Setup_v0.6.0.exe`).
  - `build_standalone.bat` generates BOTH self-contained portable and self-contained Setup EXEs for PCs without .NET installed.
  - GitHub Actions publishes all 4 release assets automatically on tag push.
- **In-App Windows Startup Toggle (`StartupManager.cs` / `MainForm.cs`)**:
  - Added `View → Launch automatically when Windows starts` so users can toggle startup anytime after installing or when using the portable edition.

## [v0.5.3] - 2026-12-06

### Fixed
- **Fixed startup `NullReferenceException` (`Object reference not set to an instance of an object.`) (`ThemeManager.cs` / `MainForm.cs`)**:
  - Pre-populating a `CheckBoxes = true` `ListView` before Win32 handle creation caused `LVN_ITEMCHANGED` notifications during `OnHandleCreated` to fire `OnItemCheck` / `ItemChecked` while managed item lookup tables were still initializing.
  - Guarded `BufferedListView.OnHandleCreated`, `OnItemCheck`, and `OnItemChecked` against handle-creation events and null items, moved initial `LoadLocalDirectory` to the `Form.Load` event (after handle creation), replaced all `CheckedItems` lookups with null-safe `Items` scans, and sanitized nullable string properties on `BookmarkManager` JSON load.

### Improved
- **Crash Diagnostic Logging (`Program.cs`)**: Writes full exception stack traces to `%AppData%\FTPDX\error.log` whenever an unhandled exception is caught.

## [v0.5.2] - 2026-12-06

### Added
- **FFFTP-Style Per-File Upload Overwrite Confirmation (`FtpTransferEngine.cs` / `MainForm.cs` / `AppSettings.cs`)**:
  - When uploading a file that already exists on the remote FTP server, displays a confirmation dialog comparing local vs remote size and modified timestamp (`Overwrite`, `Skip`, `Skip All`, `Cancel Transfer`).
  - Includes an **"Overwrite without asking in the future"** checkbox persisted to `settings.json` (`AlwaysOverwriteOnUpload`), and a toggleable menu item (`Commands → Confirm Before Overwriting on Upload`) to re-enable prompts anytime.
  - Serializes prompts across parallel workers via `SemaphoreSlim` so multiple workers never pop duplicate dialogs and immediately honor "Overwrite without asking", "Skip All", or "Cancel Transfer".

### Fixed (Critical Data-Loss & Unintended Overwrite Prevention)
- **Prevented silent file loss from Windows case/sanitization collisions on download (`FtpTransferEngine.cs`)**:
  - Automatically detects distinct remote files mapping to the same case-insensitive Windows local path (e.g. `README.txt` and `readme.txt` on Linux servers) and disambiguates them (`name (2).ext`) consistently in both Preview and Download.
- **Prevented silent remote file overwrite during `Rename` (`MainForm.cs` / `FtpTransferEngine.cs`)**:
  - Checks target existence via `RemoteItemExistsAsync` before renaming on POSIX FTP servers, blocking accidental overwrites; also blocks `.` and `..` names in mkdir/rename.
- **Guarded missing local upload sources & local file/directory conflicts (`FtpTransferEngine.cs`)**:
  - Verifies local file existence before upload, detects local file/directory collisions before download move, and logs warnings when multi-path uploads share a duplicate remote target.
- **Hardened destructive confirmation defaults (`MainForm.cs`)**:
  - Set `MessageBoxDefaultButton.Button2` (`No`) on remote delete, bookmark delete, and in-progress transfer exit prompts to prevent accidental Enter confirmation.
- **Protected bookmark data with rolling `.bak` backups & corrupt-file recovery (`BookmarkManager.cs` / `AppSettings.cs`)**:
  - Copies `bookmarks.json` to `.bak` before saving, preserves corrupted JSON as `.corrupt.<timestamp>`, automatically recovers from `.bak`, and uses unique GUID temp files for atomic saves.

## [v0.5.1] - 2026-12-06

### Fixed
- **Fixed WinForms `ListView` double-click accidentally toggling checkboxes (`ThemeManager.cs`)**: Intercepted `WM_LBUTTONDBLCLK` in `BufferedListView.WndProc` so double-clicking a folder or file label opens/navigates cleanly without toggling its checkbox or unexpectedly clearing checks in the opposite pane. Also blocked `..` parent item checking directly in `OnItemCheck`.
- **Fixed Windows Explorer freezing during right-pane D&D upload confirmation (`MainForm.cs`)**: Deferred `ExecuteUploadAsync` via `BeginInvoke` inside `_lvRemote.DragDrop` so the OLE drop operation returns immediately to Explorer before the modal confirmation prompt opens.
- **Added live scan progress to Upload Preview & eliminated redundant rescans (`FtpTransferEngine.cs` / `MainForm.cs`)**: Wired `onScanProgress` into `BuildUploadPreviewAsync` and reused pre-scanned jobs via `ExecutePreparedUploadAsync` (while still enforcing the mandatory upload confirmation dialog).
- **Accurate matched filter folder badges in Download Preview (`FtpTransferEngine.cs`)**: Only shows matched filter subfolder names when at least one file was actually found inside them.
- **Hardened connection re-entrancy & UI edge cases (`MainForm.cs`)**: Added `_isConnecting` guard, truncated long folder filter labels on the Download button (>20 chars with `…`), fixed drive-root display (e.g. `D:\`) in upload confirmation, and immediately grayed out Cancel upon click.

### Improved
- **Enhanced Transfer Preview dialog (`MainForm.cs` / `ThemeManager.cs`)**: Added dynamic summary text wrapping on window resize and column-click sorting (numeric & text via `GenericListViewSorter`) on both Top-Level Summary and File List tabs.

## [v0.5.0] - 2026-12-06

### Added
- **Exclusive Local / Remote Check Gating for Transfer Buttons**:
  - Checking items in the Local (left) pane automatically clears Remote checks and enables **Upload only** (Download is visually grayed out).
  - Checking items in the Remote (right) pane automatically clears Local checks and enables **Download only** (Upload is visually grayed out).
- **Top-Level Transfer Preview Feature**:
  - Added a **Preview** button right next to "Skip same-size files" (also accessible under the Commands menu).
  - Previews upload or download targets grouped by top-level folders/files (name, matched filter subfolders, type, file count, skip count, total size, destination path) plus a detailed File List tab (first 2,000 files), with direct transfer launch (downloads reuse scanned jobs without rescanning).
- **Mandatory Upload Confirmation Dialog**:
  - Prompts "Are you sure you want to upload the selected folders and files?" (defaulting to Cancel) before any upload (button, menu, context menu, drag & drop, or preview launch). Downloads proceed immediately without confirmation.

### Changed
- **General-Purpose Defaults for Folder Extraction**: "Extract folders only" now defaults to unchecked with an empty folder name field (includes `AppSettings` v3 migration for default v0.4.x profiles, plus updated `FtpBookmark` and INI import defaults).
- **Slash & Invalid-Character Multi-Folder Delimiters**: Multiple folder names in "Extract folders only" can now be separated by `/` or any invalid Windows filename character (`/`, `\`, `|`, `:`, `*`, `?`, `<`, `>`) as well as `,`, `;`, `、` (e.g. `data/images/logs`).

## [v0.4.1] - 2026-12-06

### Fixed
- **Fixed blank initial connection badge at startup (`MainForm.cs`)**: `UpdateConnectionBadge` previously returned early when `!IsHandleCreated` during construction; now allows direct UI-thread updates before handle creation so initial disconnected status always renders.
- **Fixed "Reload Language List" not updating live UI (`MainForm.cs`)**: Re-applies full UI localization immediately after reloading external JSON packs.
- **Hardened `LocalizationManager.cs` concurrency & validation**: Switched to atomic immutable dictionary snapshot swaps for thread safety, ignored empty `strings` JSON files during folder scans, and blocked Windows reserved device names (`CON`, `NUL`, etc.) as language codes.
- **Fixed transfer engine edge cases (`FtpTransferEngine.cs`)**:
  - Sanitized multi-dot Windows reserved filenames (e.g. `CON.tar.gz` -> `_CON.tar.gz`).
  - Measured actual downloaded file size on disk when servers return `-1` in directory listings so throughput and transferred bytes stay accurate.
  - Switched channel seeding to `TryWrite` for clean early cancellation and guarded per-file `UnauthorizedAccessException`/`IOException` during local upload scans.
- **Fixed bookmark persistence safety & local selection preservation (`MainForm.cs`)**: Skips redundant local directory reloads when the target path matches the current folder, and commits bookmark edits/deletes/INI replacements to memory only after atomic disk writes succeed.
- **Avoided access-denied errors in system folders (`MainForm.cs`)**: Applied `EnumerationOptions { IgnoreInaccessible = true }` when listing local directories such as `C:\`.

### Improved
- **High-DPI toolbar icons, instant theme persistence & menu state sync (`ThemeManager.cs` / `MainForm.cs`)**:
  - Scaled Sun/Moon/Globe icons by `DeviceDpi` (with `DpiChanged` redraw).
  - Persisted Light/Dark theme changes immediately to `settings.json`, styled `StatusStrip` and menu checkmarks cleanly in Dark Mode, and synchronized all top menu `Enabled` states with connection and transfer status.

## [v0.4.0] - 2026-12-06

### Added
- **Sun / Moon Theme Toggle Buttons in Top Menu Bar**:
  - Added crisp GDI+ **Sun (Light Mode)** and **Moon (Dark Mode)** icon buttons on the right side of the top menu bar with active state highlighting for intuitive one-click switching.
- **Live Japanese / English Switching & Custom JSON Language Pack System (`LocalizationManager.cs`)**:
  - Added a **Globe** language menu on the top-right menu bar to switch the entire UI (menus, buttons, labels, columns, tabs, context menus, dialogs, tooltips) dynamically without restarting.
  - Added "Add Language File (JSON)...", "Export Language Template (JSON)...", "Open Languages Folder", and "Reload Language List" so users can add any language simply by uploading a JSON file or placing it in `lang/`.
  - Bundled `lang/ja.json`, `lang/en.json`, and `lang/README.txt` in source, local publish output, and GitHub Releases archives.
- **Bilingual Documentation Switcher (Japanese / English)**:
  - Added paired English documentation (`README.en.md`, `README.en.txt`, `CHANGELOG.en.md`, `CONTRIBUTING.en.md`, and `docs/en/*`) with top-of-page language switch links across all manuals and specifications.

### Improved
- **Language-Independent Sorting & Summaries**: Updated `FileListSorter` and pane folder/file counters to use icon/tag metadata instead of localized text comparisons.

## [v0.3.2] - 2026-12-06

### Added
- **Bookmark Prefix Search**:
  - Added `BookmarkManager.FilterByPrefix` (priority: display name prefix → FFFTP group child name prefix → host address prefix).
  - Added dedicated prefix search box (`Ctrl+B`) with match counter, `Enter` quick-apply, `Down Arrow` dropdown open, `Esc` clear, combo autocomplete, and dynamic dropdown width adjustment.

## [v0.3.1] - 2026-12-06

### Fixed
- Fixed 9 unescaped literal newlines in `MainForm.cs` string literals (CS1010 compile error).
- Fixed plaintext password misdetection, UNC path unquoting corruption, and duplicate host name collisions in `FfftpIniMigrator.cs`.
- Added master password retry loop (up to 3 attempts), shared file read (`FileShare.ReadWrite`) for open FFFTP INI files, and UTF-16LE decrypted password validation.

## [v0.3.0] - 2026-12-06

### Added
- **FFFTP-Compatible INI Migration (`FfftpIniMigrator.cs`)**: Import hosts from FFFTP INI files (`ffftp.ini`) with auto-encoding detection, group hierarchy support, `0C`/`0A` password decryption, and DPAPI re-encryption; export bookmarks back to FFFTP-compatible INI format.

## [v0.2.0] - 2026-12-06

### Added
- **Explorer Folder Drag & Drop onto Local Pane (FFFTP-Compatible)**: Drop any folder (or file) from Explorer anywhere on the left pane to set the local download destination / upload source immediately.

## [v0.1.4] - 2026-12-06

### Fixed & Changed
- Eliminated all high-DPI text clipping across buttons, labels, and dropdowns (`AutoScaleMode.Dpi` + `AutoSize`).
- Made Light Mode the default theme and refreshed the UI to an intuitive FFFTP-style 2-pane layout with top menu bar, `..` parent item, and 16×16 file/folder icons.

## [v0.1.3] - 2026-12-06

### Fixed
- Fixed startup `SplitContainer` (`SplitterDistance`) crash via deferred `Shown` clamping (`ConfigureSplitContainerSafe`), `ProgressBar` bounds clamping, and quoted Explorer launch paths.

## [v0.1.2] - 2026-12-06

### Added & Fixed
- Added automatic OS architecture detection and `.NET 8 SDK` auto-installation (`winget` + Microsoft `dotnet-install.ps1` fallback) to `build.bat` and `build_standalone.bat`.
- Upgraded `push_to_github.bat` to auto-sync with existing remote `main` history using safe `goto`-based batch control.

## [v0.1.1] - 2026-12-05

### Fixed & Improved
- Implemented $O(N \log N)$ batch `ListView` rendering, `FtpProfile` reuse, scan retry + cycle guard, separated skip counter, `.ftpdxtmp` atomic temp extension, Windows reserved device name sanitization, and keyboard shortcuts.

## [v0.1.0] - 2026-12-05

### Added
- Initial release of **FTPDX** (C# / .NET 8 WinForms parallel FTP/FTPS client).
