## [2.7.42] - 2026-12-31

### `V2740_O1` 本番貫通テストの遅延再開フェーズ切替修正（Core 1,043 件・Windows 49 件全合格対応・本番コード非変更）
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - `V2740_O1_ProductionUploadPathsAsync_TempResumeRntoAndFinallyReleaseFault_ClassifiesAsPublishedPendingVerifyOnce` において、初回試行の `OldStagedConfirmed` 遅延移行（`[遅延再検証キュー移行` ログ）直後にテストフェーズを切替済み状態（`phase = 2`）へ進めるよう修正。
  - これにより 2 秒後の再入時に先行する `ConfirmOverwriteIfExistsAsync` へ誤って `451` が返る現象を解消し、`TryRecoverBlockingEntryForReuploadAsync` → 実 `RNTO`（`TEMP -> MAIN`）→ 公開後確認不明＋`finally` `ReleaseClaimStrict` 障害 → 最終 `TransferResult`（`PublishedPendingVerifyCount == 1`・`Failed == 0`）の本番経路へ確実に到達するよう整合。
- 本番コード（`src/`・`installer/`・`MainForm.cs`）・Schema 14・保全マニフェスト Schema 3 は v2.7.40 / v2.7.41 から非変更。

## [2.7.41] - 2026-12-31

### `V2740_O1` 本番貫通テストのループバック FTP サーバー設定修正（Core 1,043 件・Windows 49 件全合格対応・本番コード非変更）
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - `V2740_O1_ProductionUploadPathsAsync_TempResumeRntoAndFinallyReleaseFault_ClassifiesAsPublishedPendingVerifyOnce` で、ループバック FTP サーバーが既存ファイルへの直接 `RNTO` 上書きを許可していたため `ProbeDirectOverwriteRenameCapabilityOnceAsync` が `ConfirmedSupported` と判定し二段階退避（`MAIN -> .ftpdxold`）に入らず正常完了していた点を修正。
  - テスト用 `customReply` で既存先への `RNTO` を `550 File already exists` 拒否にして実際の二段階切替経路（`OldStagedConfirmed` → 遅延再開 `RNTO` → 公開後確認不明＋`finally` `ReleaseClaimStrict` 障害）へ到達させ、能力プローブ一時ファイル（`_ftpdx_cap_`）をテストのコマンド件数カウントから除外。
- 本番コード（`src/`・`installer/`・`MainForm.cs`）・Schema 14・保全マニフェスト Schema 3 は v2.7.40 から非変更。

## [2.7.40] - 2026-12-31

### O1 公開後 `finally` 障害の最終分類反映＆回帰・実 2 プロセス・並行スコープ・インストーラー統合テスト拡充
- **O1 補完修正 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `ExecuteJobsAsync` の `else if (retryRes.IsJournalFatal)` において、`jobRemoteStages[jobIndex] == UploadJobRemoteStage.PublishedPendingVerify` のジョブを先に `Failed` へ回収せず `Pending` のまま最終コレクター（`CollectUnfinishedJobsWithSafetyFlagsDetailed`）へ委ねるよう修正。同一ジョブの送信済み TEMP から `RNTO` 公開後に確認不明＋`finally` `ReleaseClaimStrict` 障害が重なった場合も、二重計上なく `PublishedPendingVerifyCount`・`SafeUploadOutcome.CommitStateUnknown`・`SourceIdentity` として最終 `TransferResult` へ正確に反映。
  - `TryRecoverBlockingEntryForReuploadAsync` の内外 `catch` 節で `JournalFailureKind != None` の `NonRetryableTransferException` を再送出し、復旧再開中のジャーナル共通障害が `StillBlocked` / `TransientDeferred` へ握りつぶされず共通停止へ伝播するよう統一。
- **回帰・実経路・実 2 プロセス・並行スコープ・インストーラー試験拡充（Core 1,037 → 1,043 件・Windows 48 → 49 件）**:
  - `Schema13UpgradeCompatibilityTests.cs`:
    - `V2740_O1_ProductionUploadPathsAsync_TempResumeRntoAndFinallyReleaseFault_ClassifiesAsPublishedPendingVerifyOnce`: 本番 `UploadPathsAsync` → `ExecuteJobsAsync` → `OldStagedConfirmed` 再開 → 実 `RNTO` → `finally` `ReleaseClaimStrict` タイムアウトを通し、`PublishedPendingVerifyCount == 1`・`Failed == 0`・`CommitStateUnknown`・`SourceIdentity` 保持・`STOR == 1` / `RNTO == 2` を検証。
    - `V2740_J1_DelayedOldCatchAfterNewClaimCompleted_NeverRevivesPending_AndRetiresCleanly`: 新世代 claim が取得・完了解放した後に遅延旧 `catch` が戻っても修復予約を復活させず退役することを確認。
    - `V2740_J1_RepairSnapshotInterleavedWithNewerPendingToken_NeverRemovesNewerPending`: 修復 snapshot 後に新世代の修復予約が発生しても、旧 snapshot の commit で新予約を削除しないことを確認。
    - `V2740_R2_TwoIndependentOsProcesses_ClaimExclusion_BlocksSecondPidUntilLegitimateRelease`（＋子ワーカー）: `dotnet vstest` で独立した別 PID の OS 子プロセスを起動し、所有中の競合 claim 拒否・正当解放後の取得成功を検証。
    - `V2740_F4_ConcurrentMultiThreadBatchScopes_WithRealDataWalAndEndFailure_RecoversCleanly`: Upload / Download 双方で実データ・WAL を伴う 4 スレッド並行 `Begin`/`End` スコープ交差と `End` ロック失敗からの回復を検証。
  - `installer/SetupForm.cs` / `WindowsInstallerAndIntegrationTests.cs`:
    - 読取専用テストヘルパーを追加し、`V2740_SetupForm_HeaderRunningLongPathAndLiveLanguageToggle_NeverClipsOrOverlaps` でヘッダー字幕・実行中画面（進捗／ログ）・長パス／エラー文・ライブ日英切替の見切れゼロを検証（静的監査通過・CI 実行および実機検証はプッシュ後確認）。
- J1 ライフサイクル回収・R1 共通停止・R2 世代保護・O2・Schema 14・保全マニフェスト Schema 3・N1/N2・F4/F5 はすべて維持。

## [2.7.39] - 2026-12-30

### Windows セットアップ画面（インストーラー）下部フッター文字見切れ・ボタン誤折り返し修正
- **`installer/SetupForm.cs`**:
  - 2 列横並び表示時に `_footerButtons`（`FlowLayoutPanel`）の `WrapContents = false` を明示設定し、`TableLayoutPanel` の `AutoSize` 列計測で「キャンセル」ボタンが「インストール開始」ボタンの下へ 2 段折り返しされて左側のヒント文（`管理者権限不要・ユーザー領域へ安全に配置`）が下端で切れる不具合を解消。
  - `_footerPanel` および `_headerPanel` の高さを `AutoSize = true`＋`Dock = Fill` 子要素任せにせず、実フォント・DPI 計測値（`GetPreferredSize`）＋上下余白＋安全マージンから決定論的に明示設定する構成へ統一（100%〜250% DPI・通常幅／狭幅スタック・日英切替・設定／完了・アンインストール画面のすべてで見切れ・重なりを防止）。
  - `SwitchStage()` と `ApplyLocalization()` でも `UpdateWrapWidths()` を即時実行し、画面遷移や言語切替時のフッター・ヘッダー高さを自動追従。
- **`tests/FTPDX.Tests/FTPDX.Tests.csproj` / `WindowsInstallerAndIntegrationTests.cs`**:
  - `installer/SetupForm.cs` をテストプロジェクトへリンクし、実 WinForms HWND でインストール／アンインストール × 日英 × 通常幅／狭幅／完了画面のフッター文字・ボタン見切れゼロ・横並び維持を検証する回帰テスト `V2739_SetupForm_FooterLayout_NeverClipsHintOrSecondaryButtonAcrossNormalNarrowLanguagesAndModes` を追加（Windows テスト 47 → 48 件、Core 1,037 件・Schema 14・v2.7.37/v2.7.38 の全修正は非変更維持）。

## [2.7.38] - 2026-12-30

### J1 ライフサイクル回収テストのベースライン相対検証・ID 個別検証化＆ `V2737_J1_C3` 例外型整合（Core 1,037 件全合格対応）
- **`src/FTPDX.Core/UploadRecoveryJournal.cs`**:
  - 読取専用診断ヘルパー `IsEntryTrackedInClaimLifecycleForTest(string entryId)` を追加（本番ロジック・Schema 14・J1/R2 退役アルゴリズムは v2.7.37 から非変更。辞書のクリア用テストヘルパーは追加しない）。
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - 同一 xUnit プロセス内の先行テスト群が中断シミュレーションのため解放せずに登録した静的 claim 件数（基準値）に影響されないよう、J1/R1/O1/R2-T04 の 7 テストを「テスト開始時 `baselineTracked` からの増分 0（`TrackedClaimLifecycleCount == baselineTracked`）」および「テスト生成 ID 個別の `IsEntryTrackedInClaimLifecycleForTest(id) == false`」の二重検証へ強化。
  - `V2737_J1_C3` で `OnBeforeSaveDocumentForTest` の保存失敗時に `SaveDocumentStrictUnlocked` が直接送出する例外型に合わせて `Assert.Throws<IOException>` へ整合。
- v2.7.37 の J1・O1・R1/R2 本番修正、Schema 14、保全マニフェスト Schema 3 はすべて維持。

## [2.7.37] - 2026-12-29

### v2.7.36 徹底レビュー指摘 J1 (P2) 完了済み世代管理記録の安全な自動退役・O1 公開後 `finally` 例外境界補強＆実経路統合試験拡充
- **J1 (P2) claim 世代管理の参照カウント付き安全な退役 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - 旧 3 辞書（`ActiveInProcessClaims` / `LatestIssuedClaimTokens` / `PendingClaimReleaseRepairs`）を、`LocalClaimSync` ロック下の単一 `Dictionary<string, ClaimLifecycleState> LocalClaimStates`（`LatestIssuedToken`・`ActiveToken`・`PendingRepairToken`・`InFlightReleaseCount`）へ統合。
  - `ActiveToken == 0 && PendingRepairToken == 0 && InFlightReleaseCount <= 0` を満たした瞬間にのみ辞書から完全回収する `TryRetireClaimStateLocked` を導入し、通常転送の累積件数に比例するメモリ保持を解消。単調増加カウンタ `_nextLocalClaimToken` はリセットしないため、退役後の再取得でも旧世代との大小関係を維持。
  - `ReleaseClaimStrict` は実行中 `InFlightReleaseCount` で退役を抑止し、遅延 `catch` による古い修復予約の復活や遅延外側 `finally` による新 claim 解除を防止。
  - `PreservedReuploadHandoverToken.PriorClaimToken` と `RenameItemAsync` / `DeleteItemAsync` の `PathOperationLock` にも明示トークンを配線し、全呼出し元の寿命管理を統一。
- **O1 (低優先補強) 公開後 `finally` の解除失敗時でも公開段階を保持 (`FtpTransferEngine.cs`)**:
  - `TryRecoverBlockingEntryForReuploadAsync` に `onPublishedToMain` コールバックを追加し、`OldStagedConfirmed` からの `TEMP -> MAIN` の `RNTO` 成功・`Swapped` 確定直後に単調通知することで、後続 `finally` の `ReleaseClaimStrict` が例外を投げても `UploadJobRemoteStage.PublishedPendingVerify` が失われないよう補強。
- **回帰・実経路統合テスト拡充（Core 1,030 → 1,037 件）**:
  - `Schema13UpgradeCompatibilityTests.cs` の `V2733_R2_T04` へ実際の foreign instance owner 不変検証を追加し、J1（C1〜C6：1,000 件 × 3 バッチのゼロ蓄積、遅延 `Release`/`catch` 競合、repair/新規 claim 保存失敗、handover/`PathOperationLock`、実ループバック FTP 複数バッチ＋再接続）、R1（本番 `UploadPathsAsync` → `ExecuteJobsAsync` → `RunManagedWorkerPoolWithSlotAsync` 貫通）、O1（実ループバック `TryRecoverBlockingEntryForReuploadAsync` の公開前 defer・公開後 defer・`finally` 解除失敗の 3 対照）の 7 テストを追加（静的監査通過・CI 実行および実機検証はプッシュ後確認）。

## [2.7.36] - 2026-12-29

### `V2733_R1_T06` / `V2733_O2_T13` テストフィクスチャ修正（Core 1,030 件全合格対応・本番コード非変更）
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - `V2733_R1_T06_RealSafeUploadPostPublishDeferAndReleaseFault_WakesWaitingPoolWorkerWithoutUserCancel`: `SafeUploadRemoteOps` 初期化子へ `PostPublishVerifyStageTimeout = TimeSpan.FromSeconds(5)` を設定し、`BoundedStageTimeoutExecutor.ExecuteAsync` が本番同様に `VerifyPublishedMainSizeAsync` の `IOException` を `directPostVerifyTimedOut = true`（`IsTransientDeferredRecoverable`）として処理する経路へ整合。
  - `V2733_O2_T13_And_F4_T12_DownloadBeginLockFailure_ZeroRetr_StartFailedFlag_AndNestedScopesZeroDepth`: `DownloadFilteredAsync`（#1）と `ExecuteJobsAsync`（#2）の `LoadSnapshotIndexStrict()` を通過させて 3 回目の `DownloadPathOwnershipMap.BeginBatchCommitScope()` で厳密にロック失敗させるため、`allowBeforeTimeout: 1` → `2` へ修正。
- 本番コード（`src/`・`MainForm.cs`）・Schema 14・保全マニフェスト Schema 3 は v2.7.34 / v2.7.35 から非変更。

## [2.7.35] - 2026-12-29

### `Schema13UpgradeCompatibilityTests.cs` の `V2733_R1_T06` テストビルドエラー（CS0117）修正（本番コード非変更）
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - `V2733_R1_T06_RealSafeUploadPostPublishDeferAndReleaseFault_WakesWaitingPoolWorkerWithoutUserCancel`（L1901）で存在しない `SafeUploadRemoteOps.AutoRecoveryMode` プロパティを指定していたビルドエラー（CS0117）を解消し、本来の引数 `ExecuteSafeUploadCoreAsync(..., effectiveRecoveryMode: AutoRecoveryMode.Standard)` へ修正。
- 本番コード（`src/`・`MainForm.cs`）・Schema 14・保全マニフェスト Schema 3 は v2.7.34 から非変更（`FTPDX.Core` は全 3 OS で警告 0・エラー 0 でビルド通過済み）。

## [2.7.34] - 2026-12-29

### `FtpTransferEngine.cs` ローカル変数宣言順のビルドエラー（CS0841）修正
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - v2.7.33 で `AbortedByLimitForRequeue` 分岐へ配置すべき `postCommitJournalKind` / `postCommitJournalMsg` 参照が、宣言前の `if (!dispatchAllowed)` 側へ誤配置されていたビルドエラー（CS0841）を修正し、`if (!dispatchAllowed)` は `journalFatalFlag` 確認へ、`if (retryRes.AbortedByLimitForRequeue)` 側へ `hasRequeuePostCommitFault` 伝播を正しく配置。
- v2.7.33 の R2・R1・O1・O2 全修正、Schema 14、保全マニフェスト Schema 3、および Core 1,030 件テスト構成はすべて維持。

## [2.7.33] - 2026-12-29

### v2.7.32 徹底レビュー全件（R2・R1 P2×2 ＋ O1・O2 補足）完全修正＆回帰テスト拡充
- **R2 (P2) claim 世代トークンによる所有権解除・修復・再取得の厳密管理 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - 単調増加するローカル claim 世代トークン（`LocalClaimSync` 下の `ActiveInProcessClaims` / `LatestIssuedClaimTokens` / `PendingClaimReleaseRepairs`）を導入（既存 Schema 14・Schema 13 互換を完全維持）。
  - 再取得確定時（`TryClaimForRecoveryStrict` / `TryClaimForManualResolutionWithTokenStrict` / `RegisterNewStrict` / `RegisterNewReplacingPreservedReuploadStrict`）に旧解除失敗予約を排他下で無効化し、新世代トークンを発行。
  - `RepairPendingClaimReleasesUnlocked` は稼働中または新世代移行済みの claim のディスク所有権を絶対に消去せず、保存成功後に対象トークン一致分のみを削除（一括 snapshot 削除を廃止）。
  - `ReleaseClaimStrict(entryId, expectedClaimToken)` と `UnmarkActiveInProcess(entryId, expectedClaimToken)` を全復旧・手動解決・SafeUpload 呼出し元へ配線し、遅延した旧 Release や旧外側 `finally` が再取得済み新 claim を誤解除する競合を根絶。
- **R1 (P2) 公開後再検証待ち＋解除失敗時の共通停止を pool へ即時伝達 (`TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - `RunManagedWorkerPoolWithSlotAsync` に `externalDispatchStopToken` と `externalJournalFatalStateProvider` を新設し、`ExecuteJobsAsync` の `dispatchStopCts` を pool 側の `stopNewDispatchCts` へ直結（実行中リモート変更の整合用 `ct` とは分離）。
  - `ExecuteJobsAsync` の `deferredReverifyRequested` および `AbortedByLimitForRequeue` 早期 return からも `postCommitJournalKind` を `IsJournalFatal` として返却し、pool 側では `IsAuthFatal` / `IsSecurityRejected` / `IsJournalFatal` / 外部停止通知を `DeferForReverify` / `RequeueJob` より先に評価するよう分岐順を修正。
- **O1 (補足) TEMP 工程再開からの公開切替段階通知 (`AutoRecovery2Engine.cs` / `FtpTransferEngine.cs`)**:
  - `ReuploadPreRecoveryResult` に `PublishedToMain` を追加し、`OldStagedConfirmed` からの `TEMP -> MAIN` 公開成功後に一時再待機となった場合のみ `UploadJobRemoteStage.PublishedPendingVerify` へ昇格（公開前 defer は昇格させない）。
- **O2 (補足) ダウンロード開始ロック失敗と保存後記録確定失敗の厳密分離 (`FtpTransferEngine.cs` / `MainForm.cs` / `MainWindow.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - `TransferResult.DownloadOwnershipStartFailed` と専用文言 `msg.transfer_download_ownership_start_blocked`（日英）を追加し、開始前ロック失敗時に「本体は保存済み」と誤表示しないよう分離。
- **回帰・結合テスト拡充（Core 1,023 → 1,030 件）**: `Schema13UpgradeCompatibilityTests.cs` に R2（T01〜T04）・R1（T06〜T07）・O1（T11）・O2/F4 重複スコープ（T12〜T13）の 7 テストを追加（静的検証通過・CI 実行はプッシュ後確認）。

## [2.7.32] - 2026-12-29

### macOS 並列ループバック FTP テストサーバーの競合耐性強化（全 3 OS Core 1,023 件安定合格対応）
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - `StartMinimalLoopbackFtpServer` において、4 並列アップロード中の `MLST`・`SIZE`・`MLSD`/`LIST` で他ワーカーの一時ファイルリネーム（`.ftpdxtmp` → 本番名）と重なった際に未捕捉の `FileNotFoundException` で制御接続が途中切断され 30 秒タイムアウト（`Completed=19/20`）を起こしていた競合を修正（`AutoCommand2Tests` と同等の個別 `try/catch` 保護、`MDTM` 応答実装、`LIST` 引数オプション除去、データストリーム明示解放、`leaveOpen: true`、120 秒サーバー上限へ統一）。
- **`src/FTPDX.Core/TransferPerformanceEngine.cs`**:
  - L2231 の重複していた `Volatile.Read(ref journalFatalFlag) == 0` 条件式を整理。
- Schema 14・保全マニフェスト Schema 3・v2.7.28 の F1〜F5 全修正および全テスト（Core 1,023 件・Windows 47 件・Linux Secret Service 2 件）はすべて維持。

## [2.7.31] - 2026-12-29

### `V2728_F1` テストの `totalJobCount` 引数修正（Core 1,023 件全合格対応・本番コード非変更）
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - `V2728_F1_PreConnectThrottleWait_WakesImmediatelyOnJournalFatal_ZeroSecondConnect`（L1096）で `totalJobCount: 1` を渡していたため、`RunManagedWorkerPoolWithSlotAsync` の初期ワーカー起動上限 `Math.Min(fixedMaxWorkers, totalJobCount)` が 1 となり Worker B が起動されずタイムアウトしていたフィクスチャ不備を `totalJobCount: 2` へ修正。
- 本番コード（`src/`・`MainForm.cs`）・Schema 14・保全マニフェスト Schema 3 は v2.7.28〜v2.7.30 から非変更。

## [2.7.30] - 2026-12-29

### `V2728_F1` / `V2728_F5` テストフィクスチャ修正（Core 1,023 件全合格対応・本番コード非変更）
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - `V2728_F1_PreConnectThrottleWait_WakesImmediatelyOnJournalFatal_ZeroSecondConnect`: 既定の `initialStaggerMs` により Worker 0 のジョブループ内スロットル呼出が 2 回目として先にカウントされていた競合を解消。`initialStaggerMs: 0` とし、Worker A の接続完了と Worker B の接続前スロットル待機到達の両方が確定してからジョブを投入する決定論的同期へ修正。
  - `V2728_F5_DownloadFilteredAsync_FlushAndSidecarFailures_PreserveFilesAndSurfaceFinalizationFailure`: `DownloadFilteredAsync` の保存先パス仕様（`BuildSafeLocalPath(localBaseDir, "/site/a.txt")` → `localDir/site/a.txt`）に合わせてファイル内容照合パスを修正。
- 本番コード（`src/`・`MainForm.cs`）・Schema 14・保全マニフェスト Schema 3 は v2.7.28 / v2.7.29 から非変更。

## [2.7.29] - 2026-12-28

### `Schema13UpgradeCompatibilityTests.cs` ビルドエラー解消＆ `V2728_F3` 二段階ステージングモック整合（本番コード非変更）
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - `using FluentFTP;` を追加し、`FtpStatus` 未解決（CS0103）を解消。
  - `V2728_F2` の `JobLifecycleState` をネスト型名 `FtpTransferEngine.JobLifecycleState` へ修正（CS0246 / CS0103 / CS1503 解消）し、`UploadedStreamSha256Record` のコンストラクタ引数を実定義（`Sha256`, `LocalPath`, `RemotePath`, `SequenceId`, `IsComplete`, `HashedBytes`, `ExpectedLength`, `BytesRead`）へ整合（CS1739 解消）。
  - `V2728_F3` のモックで二段階退避後の `CheckMainExistsAsync`（`stagedOld` 遷移）と `CountDownTimeoutLockService`（`OldCleanupPending` の `UpsertStrict` 成功直後の `ReleaseClaimStrict` のみをタイムアウトさせる）を正確に構成。
- 本番コード（`src/`・`MainForm.cs`）・Schema 14・保全マニフェスト Schema 3 は v2.7.28 から非変更（`FTPDX.Core` は警告 0・エラー 0 でビルド通過済み）。

## [2.7.28] - 2026-12-28

### v2.7.27 徹底レビュー全 5 件（F1〜F5 P2×5）完全修正＆回帰テスト拡充
- **F1 (P2) 共通停止を接続前待機・内部送信許可ゲートまで伝達 (`TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - 初期 stagger・接続前スロットル・接続処理へ専用 `dispatchCt` を配線し、接続完了直後の再確認を追加。
  - `ExecuteJobsAsync` に `dispatchStopCts` を新設して `TryAcquireTransferDispatchGateAsync` の各待機前後で `journalFatalFlag` を確認・即時起床させ、共通停止後に未変更ジョブが新規転送を開始する経路を遮断（実行中リモート変更の整合継続用トークンとは分離）。
- **F2 (P2) 未送信保留・送信後結果要確認・公開後確認待ちの厳密分離 (`FtpTransferEngine.cs` / `MainForm.cs` / `MainWindow.cs` / `lang/*.json`)**:
  - 単調段階追跡 `UploadJobRemoteStage`（`NotStarted` / `TransmissionStarted` / `PublishedPendingVerify` / `Completed`）を導入（0 バイトファイル含む `UploadStor` 開始通知を追加）。
  - `CollectUnfinishedJobsWithSafetyFlagsDetailed`・`TransferResult`（`PostTransmissionUncertainCount` / `PublishedPendingVerifyCount`）・両 GUI（`msg.transfer_journal_uncertain_suffix`）で、公開切替済み／送信開始済み項目が「未送信保留」へ混入しないよう分離表示。
- **F3 (P2) `ReleaseClaimStrict` 単独障害の構造化通知＆自プロセス claim 遅延修復 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - `PendingClaimReleaseRepairIds` と `RepairPendingClaimReleasesStrict()` を導入し、ロック／I/O 障害で解除失敗した自プロセス終了済み claim を保存回復後に自動修復。
  - `SafeUploadRemoteOps.OnPostCommitJournalFault` により公開完了済みファイルの `Completed` は維持したまま共通停止と `JournalFailureKind` を伝播。
- **F4 (P2) Upload / Download 両バッチスコープのローカル所有数と外部ロック確定を分離 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - ローカルスコープ所有数（`_localActiveBatchScopeCount` / `_localActiveBatchCommitScopeCount`）と外部ロック確定未了フラグ（`_pendingBatchFinalization` / `_pendingBatchCommitFinalization`）を分離。`End` のロック失敗で深度が 1 に残留して次回以降の通常終了確定が動かなくなるリークを根絶。
- **F5 (P2) ダウンロード所有管理記録の開始・終了失敗を最終結果＆両 GUI へ反映 (`FtpTransferEngine.cs` / `MainForm.cs` / `MainWindow.cs` / `lang/*.json`)**:
  - `dlOwnershipBatchScope` の `Begin`／`Dispose` 失敗を握り潰さず `TransferResult`（`DownloadOwnershipFinalizationFailed` / `DownloadOwnershipFinalizationError`）へ統合し、ダウンロード本体完了件数を維持したまま両 GUI へ専用警告（`msg.transfer_download_ownership_warning`）を表示。
- **回帰・結合テスト拡充（Core 1,017 → 1,023 件）**: `Schema13UpgradeCompatibilityTests.cs` に F1〜F5（Upload・Download 両バッチスコープ復旧＆実ループバック FTP ダウンロード `wal_flush`/`sidecar_write` 障害注入含む）の 6 テストを追加。

## [2.7.27] - 2026-12-28

### `UploadRecoveryJournal.ExecuteWithLock` 例外ラッピング範囲修正（`AutoRecovery2Tests` 1 件復旧）＋ `CS8602` 警告 5 件解消
- **`src/FTPDX.Core/UploadRecoveryJournal.cs`**:
  - `ExecuteWithLock`（L1820〜1882）に `enteredAction` フラグを導入し、排他ロック取得自体（`!enteredAction`）で発生した `TimeoutException`・`IOException`・`UnauthorizedAccessException` のみを `NonRetryableTransferException(JournalLoadFailureKind.IoOrPermissionError)` へ分類するよう修正。`action()` 内のコールバック／テストフック（`OnBeforeAtomicPreservedHandoverSaveForTest` 等）が送出した生の `IOException` を誤ってラップしないよう是正（`V2310_P1_03_AtomicHandover_ReuploadPendingToReuploadLinked_CrashBeforeSavePreservesPrior_AndResumeDetectsMainTampering` 復旧）。
  - 保存前ディレクトリ準備・`.bak` コピー・主ファイル／WAL／世代サイドカーの各種 I/O 障害に対する `IoOrPermissionError` 分類は引き続き維持。
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - `ExecuteJobsAsync` の `try/finally` 直後に `transferPoolSummary ??= new ManagedWorkerPoolSummary(...)` の防御的フォールバックを追加し、L33145〜L33181 の `CS8602` 警告 5 件を解消。
- v2.7.26 の N1〜N6 全修正（Core 1,017 件・Windows 47 件・Linux Secret Service 2 件・Schema 14・保全マニフェスト Schema 3）はすべて維持。

## [2.7.26] - 2026-12-28

### v2.7.25 徹底レビュー全 6 件（N1〜N6 P2×6）完全修正＆結合テスト拡充
- **N1 (P2) 複数起動時の古いローカルフラグによる他プロセス現世代 WAL 誤削除を根絶 (`UploadRecoveryJournal.cs`)**:
  - `EndBatchScopeStrict` で `_walAppendBlockedByStaleWalFile` だけを根拠に同名 WAL を削除する分岐を廃止。排他ロック内で必ずキャッシュを破棄して最新主ファイル＋WAL を再読込し、他プロセスが追記した現世代 WAL があれば主ファイルへ統合保存してから整理する構造へ修正。
- **N2 (P2) サーバー旧ファイル退避 (Rename) 前のディスク同期保存 (`Flush(true)`) を保証 (`UploadRecoveryJournal.cs`)**:
  - `SaveDocumentStrictUnlocked` に `requireDurableFlush` を追加し、`TryCommitReservedOldRemotePathStrict` から `forceCompactWal: true, requireDurableFlush: true` を明示指定して、サイズ不変の通常バッチ経路でも `RenameAsync(MAIN, OLD)` より前に主ファイル・世代サイドカーを必ずディスク同期。
- **N3 (P2) `.bak` コピー・ディレクトリ準備・排他ロック取得の例外を構造化共通障害へ統一分類 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - `ExecuteWithLock` の `TimeoutException`・生 `IOException`/`UnauthorizedAccessException` および `SaveDocumentStrictUnlocked` のディレクトリ準備・`.bak` コピー失敗を `JournalLoadFailureKind.IoOrPermissionError` へ分類。`ExecuteSafeUploadCoreAsync` の `finally` 内 `ReleaseClaimStrict` 失敗で主原因が上書きされないよう保護。
- **N4 (P2) 共通停止時の待機ワーカー即時起床・後着ジョブ抑止・期限前遅延項目の誤分類解消 (`TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - `RunManagedWorkerPoolWithSlotAsync` に専用 `stopNewDispatchCts` を導入し、認証失敗・セキュリティ拒否・共通ジャーナル障害で空チャネル待機・スロットル待機・アイドル待機およびプロデューサー (`pipelineProducerCts`) を即時起床。`await` 復帰直後の再確認で停止後の新規ジョブ開始を遮断し、共通ジャーナル停止時の遅延再検証項目を `DeferredReverifyExpired` 失敗ではなく共通保留 (`Held`) へ正しく回収。
- **N5 (P2) `BeginBatchScope` 取得失敗時の後始末＆保留結果返却を保証 (`FtpTransferEngine.cs`)**:
  - `UploadRecoveryJournal.BeginBatchScope`・`DownloadPathOwnershipMap.BeginBatchCommitScope` を `try/finally` 保護範囲内へ移設し、ロック取得失敗時もプロデューサー・ハートビート・共有接続を確実回収して `TransferResult(BlockedByJournal: true, HeldCount: N, CanceledItems: all)` を返却。
- **N6 (P2) 複数評価区間にまたがる長い復旧保全の完全除外 (`TransferPerformanceMonitor.cs` / `FtpTransferEngine.cs`)**:
  - 進行中カウンタ付き `BeginRecoveryPreservationScope()` を導入し、ウィンドウリセットや強制 stabilization リセットを跨ぐ長時間保全の全重複区間を除外、全保全終了後の最初の完全正常区間から Auto-Turbo 比較を再開。
- **回帰・統合テスト拡充（Core 1,011 → 1,017 件）**: `Schema13UpgradeCompatibilityTests.cs` に N1〜N6 の 6 結合・障害注入テストを追加。

## [2.7.25] - 2026-12-28

### `V2723_Perf` テストのウィンドウ基準初期化修正（Core 1,011 件全合格対応・本番コード非変更）
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - `V2723_Perf_RecoveryPreservationExcludesWindow_AndUnrelatedRiskyEntryStillUsesWalFastAppend`（L666）において、`TryConsumeAtomicPerformanceWindow` の初回呼び出し仕様（基準ウィンドウの初期化のため `false` を返す）に合わせて、計測前に `forceResetOnly: true` で基準ウィンドウを初期化するよう修正。
- 本番コード（`src/`・`MainForm.cs`）・Schema 14・保全マニフェスト Schema 3 は v2.7.24 から非変更。

## [2.7.24] - 2026-12-28

### `FtpTransferEngine.cs`・`Schema13UpgradeCompatibilityTests.cs` ビルドエラー（CS1061 ×2）解消
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - L32629 の `jobSourceState.HasTransmittedAnyBytes` を実定義の `prevRep > 0 || (jobSourceState != null && jobSourceState.ProofState != UploadSourceProofState.NotYetTransmitted)` へ修正し、`jobSourceState == null` 時も安全化（CS1061 解消）。
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - `V2723_Perf_RecoveryPreservationExcludesWindow_AndUnrelatedRiskyEntryStillUsesWalFastAppend` の `win.HadRetryOrRollback` を実定義の `win.HasRetryOrRollbackInWindow` へ修正（CS1061 事前解消）。
- v2.7.23 の R1〜R6 全修正・Auto-Turbo 復旧保全ウィンドウ除外・Journal WAL 3.0／fsync 最適化（Core 1,011 件・Windows 47 件・Linux Secret Service 2 件・Schema 14・保全マニフェスト Schema 3）はすべて維持。

## [2.7.23] - 2026-12-28

### v2.7.22 徹底レビュー全 6 件（R1〜R6 P2×6）＋実機性能改善 2 件（Auto-Turbo 誤減速防止・Journal 負荷最適化）
- **R1 (P2) 旧 WAL 削除失敗時の世代混在自己生成を完全防止 (`UploadRecoveryJournal.cs`)**:
  - `_walAppendBlockedByStaleWalFile` を導入し、移行時・通常コンパクション時・cold replay 時の 3 経路すべてで旧 WAL の削除失敗を検知した場合は同一ファイルへの新世代追記を禁止し、削除完了まで安全な原子ベース保存へ退避。
- **R2 (P2) 転送開始後の共通ジャーナル障害の一括保留＆終了統合失敗時の最終結果保証 (`UploadRecoveryJournal.cs` / `TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - 世代サイドカー読込／書込・現行 WAL 読込／解析／整合性／追記の全例外へ `JournalLoadFailureKind` を付与。
  - `RetryExecutionResult` → `WorkerJobResult` → `RunManagedWorkerPoolWithSlotAsync` → `TransferResult` へ `IsJournalFatal` を伝播し、検知時点で新規投入を停止・未着手ジョブを一括保留 (`BlockedByJournal=true` / `HeldCount` / `CanceledItems`)。
  - `ExecuteJobsAsync` の `ulJournalBatchScope.Dispose()` 失敗も捕捉して最終 `TransferResult` へ統合し、完了件数・未完了キュー・原因が GUI へ必ず返る構造へ改善。
- **R3 (P2) WinForms / Desktop 両 GUI の保留表示＆再開導線対応 (`MainForm.cs` / `MainWindow.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - `msg.transfer_journal_held` を日英追加し、両 GUI で対象 0 件・通常完了 100% 判定より前に `res.BlockedByJournal` を処理して未送信保留件数・原因・再確認／再開案内を正しく表示（`MergeOneTimeAutoRetryResult` 引き継ぎも整合）。
- **R4 (P2) 手動再試行 (`RetryFailedItemsAsync`)・プレビュー確定転送 (`ExecutePreparedJobsAsync`) の早期事前確認 (`FtpTransferEngine.cs`)**:
  - リモート事前スキャン・事前バックアップより前に共通プリフライト検証を実行し、不健全な履歴での不要な `MLST`/`LIST`/`RETR`/`STOR` をゼロ化。
- **R5 (P2) 同期排他・移行 I/O の UI スレッド外実行 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - `PreflightCheckAndMigrateAsync(ct)` を新設し、名前付き Mutex 取得〜読み込み・原本保全・移行〜解放を UI 外の単一ワーカースレッド上で完結。
- **R6 (P2) 移行前原本一式の厳格保全 (`UploadRecoveryJournal.cs`)**:
  - `PreservePreMigrationBundleStrictUnlocked` でディレクトリ作成・存在確認・コピーサイズ検証を厳格化し、失敗時は原本（`json`/`wal`/`gen`/`bak`）を一切変更せず `IoOrPermissionError` として安全保留。
- **実機性能改善 ① Auto-Turbo の復旧保全混入ウィンドウ除外 (`TransferPerformanceMonitor.cs` / `FtpTransferEngine.cs`)**:
  - `RecordRecoveryPreservationOverhead()` を新設し、過去保留の保全ダウンロード (`RETR`) が発生した評価ウィンドウを速度比較から除外して 8→5 並列への誤減速ロックを解消。
- **実機性能改善 ② 復旧ジャーナルの WAL 3.0 活用拡大＆fsync 負荷最適化 (`UploadRecoveryJournal.cs`)**:
  - 既に主ファイルへ永続化済みの無関係な過去リスクエントリが存在しても、今回の対象エントリが通常状態であれば WAL 3.0 高速追記を維持するよう対象単位判定へ適正化。通常バッチ内の冗長な都度 `Flush(true)`・重複 `.bak` コピーを整理しつつ、スキーマ移行・リスク遷移・バッチ終了確定時の完全永続性を維持。
- **回帰・統合テスト拡充（Core 1,005 → 1,011 件）**: `Schema13UpgradeCompatibilityTests.cs` に R1・R2・R4・R5・R6・Auto-Turbo／WAL 最適化の 6 テストを追加。

## [2.7.22] - 2026-12-28

### `Schema13UpgradeCompatibilityTests.cs` テストフィクスチャの `Host`/`User` 一致修正（Core 1,005 件全合格対応・本番コード非変更）
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - `LegacyEntry` ヘルパーが `other-host.example|21|other` 指定時にも `Host = "journal.test"` / `User = "user"` を固定設定していたため、`ResolveEntryResourceKey` の正規化結果と照合先 `otherRes` が食い違っていたフィクスチャ不備を修正（`host` / `port` / `user` を一致生成）。
- 本番コード（`src/`・`MainForm.cs`）・Schema 14・保全マニフェスト Schema 3 は v2.7.21 から非変更。

## [2.7.21] - 2026-12-28

### `Schema13UpgradeCompatibilityTests.cs` ビルドエラー修正（CS7036 ×2 解消・3 OS I/O テスト整合）
- **`tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs`**:
  - L293・L313 の `new UploadOverwritePolicy { AlwaysOverwrite = true }` を必須コンストラクタ引数付きの `new UploadOverwritePolicy(alwaysOverwrite: true)` へ修正（CS7036 ×2 解消）。
  - `SharedLockIoError_IsClassifiedAsIoOrPermissionError_NotCorrupt` を Windows では `FileShare.None` 共有違反、macOS / Linux では同パスディレクトリによる決定的な I/O 読取失敗で検証するよう 3 OS 安定化。
- **`src/FTPDX.Core/UploadRecoveryJournal.cs`**:
  - `PathExistsOrThrowIfInaccessible` の例外送出にも `journalFailureKind: JournalLoadFailureKind.IoOrPermissionError` を付与。
- v2.7.20 の Schema 14 昇格・旧 Schema 13（2 形式）＋WAL 無損失自動移行・転送前プリフライト検証（Core 1,005 件・Windows 47 件・Linux Secret Service 2 件）はすべて維持。

## [2.7.20] - 2026-12-28

### 実機全件アップロード失敗（旧 Schema 13 互換性欠陥＆共通障害増幅）の根本修正
- **Schema 14 昇格と出荷済み Schema 13（2 形式）＋未反映 WAL の無損失自動移行 (`src/FTPDX.Core/UploadRecoveryJournal.cs`)**:
  - v2.7.7 以前（47 プロパティ・`OriginJobId` なし）および v2.7.8〜v2.7.19（48 プロパティ・`OriginJobId` あり）の Schema 13 固定 DTO（`UploadJournalEntryV13Pre278` / `UploadJournalEntryV13WithOriginJobId`）と対応 WAL レコードを追加。
  - `UploadJournalDocument.CurrentSchemaVersion` を `14` へ昇格し、`WrittenByAppVersion` を永続記録。旧形式の非空主ファイル・空主ファイル＋旧 `U` WAL・エントリなし `D` WAL のいずれも実際の保存形式で SHA-256 検証・再生して Schema 14 へ自動移行（旧データにない `OriginJobId` は `""` のまま維持し現在ジョブ ID を補完しない）。
  - 移行前に `migration_backups/` へ `json`/`wal`/`gen`/`bak` 一式を保全し、保存順序を「主ファイル原子保存 (`Flush(true)`) → 世代サイドカー原子更新 (`Flush(true)`) → 旧 WAL 削除」へ是正して移行途中の強制終了にも対応。
- **構造化障害分類と正確な退避コピー (`src/FTPDX.Core/UploadRecoveryJournal.cs`)**:
  - `JournalLoadFailureKind`（`UnsupportedFutureSchema` / `JsonSyntaxError` / `IntegrityHashMismatch` / `InvalidSchemaStructureOrEnum` / `GenerationMismatch` / `MissingPrimaryWithHistoryTrace` / `WalParseError` / `WalIntegrityMismatch` / `IoOrPermissionError`）を新設。
  - 未対応将来スキーマおよび権限・共有違反・I/O 障害を「破損・改ざん」と誤表示せず `.corrupt` コピーも作成しないよう修正。退避コピーは一意名＋成功確認＋同一ファイル重複コピー抑止付きに変更。
- **転送開始前の共通プリフライト検証と 774 件失敗増幅の解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `UploadRecoveryJournal.PreflightCheckAndMigrateStrict()` を `ConnectAsync`・`UploadPathsAsync`（事前 `MLST` スキャン・バックアップ前）・`ExecuteJobsAsync` へ接続。
  - 正常な旧形式履歴は AppData 削除不要で自動移行し、そのまま実アップロードを完走。回復不能な共通障害時は 774 件を個別失敗へ増幅せず、単一の共通状態（`TransferResult.BlockedByJournal = true`・`HeldCount`・`Failed = 0`・`CanceledItems` へ未実行保持）で安全停止し、修復後は失敗キャッシュを残さず即再開可能。
- **回帰・受入テスト拡充（Core 995 → 1,005 件）**:
  - `tests/FTPDX.Core.Tests/Schema13UpgradeCompatibilityTests.cs` を新設（旧 Schema 13 非空移行、空主ファイル＋旧 `U` WAL、OriginJobId 付き Schema 13、`D` WAL、改ざん拒否、未対応将来スキーマ保護、共有違反 I/O 分類、WAL 削除前クラッシュ復帰、破損ジャーナルでのバッチ一括保留＆修復後 20 ファイル実 FTP アップロード完走）。

## [2.7.19] - 2026-12-28

### v2.7.18 徹底レビュー全 5 件（N1〜N5 P2×5）完全修正＆結合テスト拡充
- **N1 (P2) 期限切れ・取消された未完了 fresh 接続の有界隔離・強制破棄＆同時残存上限 (`FtpTransferEngine.cs`)**:
  - `QuarantineStandaloneClientBounded` と同時残存上限 `MaxActiveAbandonedFreshProbes = 4`、および排他的な所有権移転 (`TryClaimFreshOwnership`) を導入。
  - fresh 照会が非協調タイムアウトまたはユーザー取消された際、未完了タスクとともに fresh client の破棄責任を有界隔離（既定 30 秒上限で強制 `DisposeAsync`＋同時接続数減算 1 回のみ）へ移管し、元通信が戻らない場合のソケット／接続枠蓄積と二重破棄を解消。
- **N2 (P2) 残置 TEMP 回収時の非協調タイムアウト／取消での browse 接続切り離し・隔離 (`FtpTransferEngine.cs`)**:
  - `DrainPendingCapabilityProbeCleanupDetailedAsync` の存在確認・`DeleteFileAsync` 両方へ `onAbandonedPendingTask` を接続し、非協調タイムアウトやユーザー取消時は即座に後続チケットへの呼出を打ち切って `CapabilityProbeCleanupDrainResult(ClientRequiresQuarantine: true)` と隔離通知を返却。
  - `ConnectAsync` から呼ぶ `DrainCapabilityProbeCleanupOnBrowseClientAsync` で `_browseClient` を即座に切り離して有界隔離へ移管し、次の一覧操作へ未完了接続が再利用されないよう保証。
- **N3 (P2) 隔離ガード `_inFlightPathGuard` を資源識別子 (`BuildResourceKey`)＋正規パスで厳密スコープ化 (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - `InFlightPathOperationGuard` に `(resourceKey, canonicalRemotePath)` スコープキー（`BuildScopedKey`）を導入し、通常アップロード・公開後確認・OLD 清掃・能力プローブ・残置回収の全経路へ適用。別サーバーの同名パス（例: `/index.html`）への誤保留を根絶しつつ、同一資源の再接続・別エンジン間では保護を維持。
- **N4 (P2) WebDAV 能力プローブ残置回収のパス契約統一＆旧仮想形式チケット移行 (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - `CapabilityProbeCleanupTicket` に明示的 `PathFormatVersion`（`0` = 旧 v2.7.18 仮想形式、`2` = 正規パス形式）を追加。登録・削除・ガードはすべて `ToCanonicalRemotePath` へ統一し、クライアント境界でのみ `TryToVirtualRemotePath` で変換。非ルート `WebDavBasePath`（`/dav`）配下の `/folder`・`/dav/folder` 両条件および旧形式移行で作成先と回収先の HTTP URI が完全一致。
- **N5 (P2) 能力プローブ永続回収台帳の無欠損化・フェイルクローズ化・プロセス間排他 (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - 256 件超過時の未回収チケット切り捨て (`Take(256)`) を完全廃止し、1 回の回収件数上限 (`MaxTicketsPerDrainPass = 32`) と永続保持を分離。
  - `PlatformServices.CrossProcessLock.ExecuteWithLock` によるプロセス間排他と `Flush(true)` 原子保存を導入。読込／JSON 解析失敗を空一覧扱いせず既存台帳を保全し、永続登録失敗時は未記録の能力プローブ `STOR` を開始せず安全に `Unknown`（通常二段階方式）へフォールバック。
- **CI・テスト拡充（Core 990 → 995 件、Windows 47 件維持、Linux Secret Service TRX 保存追加）**:
  - N1〜N5 の結合テスト 5 件（有界強制破棄・browse 切り離し・別サーバー分離・実 WebDAV 非ルート base 2 条件＋旧移行・260 件無欠損＋並列排他＋JSON 破損保全＋書込不能時 STOR 0 回）を追加し、`.github/workflows/build-and-release.yml` へ Linux Secret Service テストの TRX アーティファクト保存を追加。

## [2.7.18] - 2026-12-28

### アイドル遅延再検証ドレイン経路での `onDeferredQueueCountChanged` 通知漏れ修正（全 3 OS Core 990 件安定合格）
- **`src/FTPDX.Core/TransferPerformanceEngine.cs`**:
  - `RunManagedWorkerPoolWithSlotAsync` のアイドルワーカー待機ドレインループ（L2203〜2235）において、遅延キュー内の項目が期限超過・昇格・キャンセル／認証停止で `deferredItems` から除去された際に `onDeferredQueueCountChanged` が未通知だった不具合を修正（本番 `liveDeferredQueueCount` の残留および macOS CI での `V275_P1_02` タイミング競合失敗を根本解消）。
- v2.7.16〜v2.7.17 の F1〜F7 全修正（Core 990 件・Windows 47 件・Core/Windows TRX アーティファクト保存・Schema 13・保全マニフェスト Schema 3）はすべて維持。

## [2.7.17] - 2026-12-28

### `FtpTransferEngine.cs` ビルドエラー 2 箇所（CS0103 / CS0120）解消
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - `ConnectAsync`（L7768〜7772）の残置能力プローブ一時ファイル回収呼び出しで誤記していた `_client` を実フィールド名 `_browseClient` へ修正し、未回収チケットが存在する場合のみ `_browseLock` 配下で安全実行するよう整備（CS0103 解消）。
  - `_inFlightPathGuard` を `_directOverwriteCapabilityCache` と同様に `private static readonly InFlightPathOperationGuard` へ変更し、`DrainPendingCapabilityProbeCleanupAsync`（L25384）および `ProbeDirectOverwriteRenameCapabilityOnceAsync`（L25495）からの参照を統一（CS0120 解消）。
- v2.7.16 の F1〜F7 全修正（Core 990 件・Windows 47 件・Windows TRX アーティファクト保存・Schema 13・保全マニフェスト Schema 3）はすべて維持。

## [2.7.16] - 2026-12-28

### v2.7.15 徹底レビュー全 7 件（F1 P1×1・F2〜F7 P2×6）修正＆結合テスト拡充
- **F1 (P1) 期限切れ fresh 照会の遅延採用による後続ジョブ接続破棄を防止 (`TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - `WorkerClientSlot<TClient>` にロック同期済みの所有世代 (`LeaseVersion` / `AdvanceLeaseVersion()`) と原子的条件付置換 `TryReplaceIfCurrentAndVersionAsync(expectedCurrent, expectedLeaseVersion, newClient, isStillAuthorized)` を実装。
  - `UploadFileAtomicSafeAsync`・`EnsureMainStillAbsentBeforeFinalSwapAsync`・`ExecuteJobsAsync` 間で fresh 照会ごとの採用チケットを管理し、タイムアウト・取消・試行終了・別ジョブ移行時に即時失効＋`_freshSwapProbeGate` 解放を実施。遅延完了した旧 fresh 接続は採用されず自身の所有者により 1 回のみ破棄される。
- **F2 (P2) ユーザー取消時にも未完了通信の所有移管・即時隔離を保証 (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - `BoundedStageTimeoutExecutor.ExecuteAsync` に `onAbandonedPendingTask` コールバックを追加し、`userCt` 取消時でも操作が非協調のまま未完了であれば、未観測例外保護と `onAbandonedPendingTask(opTask)` を `ThrowIfCancellationRequested()` より先に実行。能力プローブおよび全確認・清掃経路で未完了通信が残る client への後続 `DeleteFileAsync` 呼出を遮断。
- **F3 (P2) TEMP 再開の公開前確認へ利用者取消 (`userCt`) を連結＆Rename 直前停止確認 (`FtpTransferEngine.cs`)**:
  - `TryRecoverBlockingEntryForReuploadAsync` に `prePublishCts = CreateLinkedTokenSource(userCt, reuploadBudgetCts.Token)` を導入し、TEMP 存在・サイズ確認、事前 PC バックアップ再取得、Rename 直前 MAIN 確認のすべてを停止要求へ連結。新規 `RenameAsync` 発行直前にも `userCt.ThrowIfCancellationRequested()` を強制し、発行済みの Rename 後確認のみ上限付き `reuploadBudgetCts` で安全完了させる設計へ整理。
- **F4 (P2) 再バックアップ後の `afterProbe` ＆ダウンロード最終スキップ確認へ `allowSharedParentListing: false` を適用 (`FtpTransferEngine.cs`)**:
  - `VerifyOrRebackupBeforeOverwriteAsync` の `afterProbe` およびダウンロード最終スキップの `liveProbe` で共有親一覧キャッシュを使わない最新照会を明示。
- **F5 (P2) SFTP / WebDAV / S3 の 5 引数 `ProbeRemoteFileMetadataAtomicAsync` を単一往復プローブへ直接実装 (`RemoteStorageClients.cs`)**:
  - `SftpRemoteStorageClient`・`WebDavRemoteStorageClient`・`S3RemoteStorageClient` へ 5 引数オーバーロードを追加し、`IRemoteStorageClient` 経由呼出時の 3 往復退行を解消（SFTP `LSTAT` 1 回・WebDAV `PROPFIND` 1 回・S3 `HEAD` 1 回・`FromSingleAtomicCommand = true` を回復）。
- **F6 (P2) ワーカー再配分 (`AbortedByLimitForRequeue`) 時のアップロード送信済みクレジット保持 (`FtpTransferEngine.cs`)**:
  - アップロード (`job.IsUpload`) ではワーカー再配分時に `jobReportedStreamBytes[jobIndex]` を消去せず保持し、次ワーカーの verify-only 完了 (`PublishedAndVerified`) で二重計測・架空再送量が発生しないよう修正（実 STOR 開始直前にのみ再送振替）。
- **F7 (P2) 能力プローブ残置一時ファイルの永続回収チケット化＆本番リクレイマー接続 (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - `CapabilityProbeCleanupStore`（`capability_probe_cleanup_tickets.json`・上限 256 件・原子置換保存・再試行バックオフ・`DirectoryConflict` 保護）を実装し、作成開始前に登録・同期削除成功時に解除。
  - 健全接続から上限付きで安全回収する `DrainPendingCapabilityProbeCleanupAsync`（`_inFlightPathGuard.IsPathQuarantined` 連携）を `ConnectAsync` 本番経路へ接続。
- **CI・テスト拡充（Core 985 → 990 件、Windows 47 件維持、Windows TRX アーティファクト保存追加）**。

## [2.7.15] - 2026-12-28

### `V2712_R3` テスト Case (3b) の正規バックアップスナップショット準備修正（Core 985 件全合格対応・本番エンジン非変更）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `V2712_R3_TempResumeEnforcesLinkedPreservationRetain_VerifiedCleanupShaMismatch_AndArchivePlusRequiredPcBackup` の Case (3b) において、本番の `UpdateBackupManifestAfterAutoRecoveryStrict` が要求する正規スナップショット構造（`{snapDir}/manifest.json`・`files/` サブディレクトリ・`LocalBackupSnapshotDir` / `LocalBackupManifestPath`）を正しく用意し、`.bak` からの `RETR` 再取得ファイル（`c2.php.recovered_*`）生成・SHA-256 一致・`manifest.json` 更新・`.bak` 保持（`DELE = 0`）を検証するよう修正。
- 本番コード（`src/`・`MainForm.cs`）・Schema 13・保全マニフェスト Schema 3 は v2.7.14 から非変更。

## [2.7.14] - 2026-12-28

### `AutoRecovery3Tests.cs` ビルドエラー 3 件（CS1739 / CS1061 ×2）解消
- **`src/FTPDX.Core/TransferPerformanceMonitor.cs`**:
  - テストから実測スループット累積バイトを直接検証できるよう `internal long MeasuredThroughputBytes => Interlocked.Read(ref _measuredThroughputBytes);` を公開。
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `V2712_R6_R7_SingleCountedVerifyOnlyCompletion_AndSingleDisposeQuarantineOnDisposedAccounting`（L6977〜6981）の引数名 `alreadyReportedBytes:` を `alreadyStreamedBytes:` へ修正（CS1739 解消）。
  - `rep.DetailedDiagnostics!.RetriedBytes` / `MeasuredThroughputBytes` を実定義の `rep.RetriedBytes`・`mon.MeasuredThroughputBytes`・`rep.DetailedDiagnostics!.LogicalTransferredBytes` へ修正（CS1061 ×2 解消）。
- v2.7.12〜v2.7.13 の R1〜R7 全修正（Core 985 件・Windows 47 件・TRX アーティファクト保存・Schema 13・保全マニフェスト Schema 3）はすべて維持。

## [2.7.13] - 2026-12-28

### `FtpTransferEngine.cs` ビルドエラー 2 件（CS0019）＆ Null 警告 2 件（CS8602）解消
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - `TryRecoverBlockingEntryForReuploadAsync` の TEMP 再開前後バックアップ再取得（L12860 / L12900）で、`LocalBackupRecoveryResult` を返す `recOps.TryRecoverLocalBackupFromOldAsync(...)` を `bool` 評価していた箇所を通常復旧と同一の構造化判定（`TransientNetworkError` / `TransientIoError` は `TransientDeferred`、`MatchedOriginal` かつ整合確認通過時のみ継続、それ以外は `ManualReviewRequired`）へ修正（CS0019 ×2 解消）。
  - `TryRollbackStagedOldFileAsync`（L28299）および `TryDeleteTempRemoteWithReconnectAsync`（L28339）に `existingClient != null && existingClient.IsConnected` ガードを追加（CS8602 ×2 解消・隔離済み接続への `null` 渡し時の安全性を確保）。
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `V2712_R3_*` の Case (3) を「保存先欠落で再取得不能時は `ManualReviewRequired` 保護 (3a)」および「有効保存先で欠損時はサーバー `.bak` から `RETR` 再取得＋SHA-256 検証で復元完了＆`.bak` 保持 (3b)」の両面検証へ拡充。
- v2.7.12 の R1〜R7 全修正（Core 985 件・Windows 47 件・TRX アーティファクト保存・Schema 13・保全マニフェスト Schema 3）はすべて維持。

## [2.7.12] - 2026-12-28

### v2.7.11 徹底レビュー全 7 件（R1〜R4 P1×4・R5〜R7 P2×3）修正＆受入結合テスト拡充
- **R1 (P1) 最終確認の鮮度要件 (`allowSharedParentListing: false`) を全 API・フォールバックへ伝播 (`RemoteStorageClients.cs` / `FtpTransferEngine.cs`)**:
  - `IRemoteStorageClient.ProbeRemoteFileMetadataAtomicAsync` および `FtpRemoteStorageClient.ProbeRemoteFileMetadataAtomicAsync` へ `allowSharedParentListing` オーバーロードを追加し、最終確認 (`ProbeMainMetadataAtomicAsync` / `CheckTempExistsAsync` / `VerifyOrRebackupBeforeOverwriteAsync` / `ReadLiveOverwriteMetadataAsync` / `ConfirmOverwriteIfExistsAsync(allowBatchCache: false)` / `CheckRemoteFileExistsThreeStateAsync`) で古い共有親一覧へ戻る経路を遮断。
  - `FtpRemoteStorageClient.CheckFileExistsThreeStateAsync` の共有親一覧コールバックで `isStillFresh == false` または `MetadataCacheStoreOutcome.StaleGeneration` を検出した場合は古い結果を呼出元へ返さずライブ確認へフォールバック。
- **R2 (P1) TEMP 再開時の最終 MAIN 確認順序を通常二段階切替と統一 (`FtpTransferEngine.cs`)**:
  - `TryRecoverBlockingEntryForReuploadAsync` の `OldStagedConfirmed` TEMP 再開で「TEMP 存在・サイズ確認 → 必須 PC バックアップ／連携保全確認 → Rename 直前の最新 MAIN 不在確認 → Rename」の順へ是正。待機中に出現した第三者ファイル D を保護（`ManualReviewRequired`・`RNTO = 0`）。
- **R3 (P1) TEMP 再開後の旧版保持・連携保全・必須 PC バックアップ・完了履歴を共通方針へ統一 (`FtpTransferEngine.cs`)**:
  - `ReuploadLinked` の既定／明示保持方針 (`RetainOnServerWhenNonAtomic`) では管理用 OLD にも `DELE` を発行せず `RetainedServerAuxiliaryPaths` へ記録。`VerifiedCleanupForManagedAux` でも現在 OLD のサイズ＋SHA-256 が保全済み MAIN と一致しない限り削除禁止。
  - サーバー旧版保存（`.bak` / 退避フォルダ）と必須 PC バックアップ併用時も消失・破損時の再取得または `ManualReviewRequired` 保護を適用し、`preservation_completion.json` 書込成功後にのみジャーナルを削除。
- **R4 (P1) 隔離決定と同時の旧接続切り離し＆利用禁止 (`FtpTransferEngine.cs`)**:
  - `ExecuteJobsAsync` で `QuarantineClientImmediately` を即時実行して `clientSlot` から所有移管し、`UploadFileAtomicSafeAsync` 内の `IsCurrentActiveClientQuarantined()` により、能力プローブ清掃タイムアウト後の本アップロード続行や `catch` ブロック内の `IsMainConfirmedPresentAsync`・`TryDeleteTempWithReconnectAsync`・`TryRollbackOldAsync` が隔離済み旧接続へ通信しないよう遮断。
- **R5 (P2) 直接置換能力プローブ本体＋清掃の単一全体期限 (`FtpTransferEngine.cs`)**:
  - `ProbeDirectOverwriteRenameCapabilityOnceAsync` で `STOR A`・`STOR B`・`Rename`・同期清掃の全工程を単一の全体予算（既定 6 秒）＋`BoundedStageTimeoutExecutor` で管理。非協調ハング時は `Unknown` を全待機ワーカーへ共有して旧接続を隔離し、同一接続での並走 `DELE` を禁止して残置管理一時ファイルを `_pendingCapabilityProbeCleanupPaths` へ追跡記録。
- **R6 (P2) 遅延再入中の内部リトライでの架空再送量・速度水増し解消 (`FtpTransferEngine.cs`)**:
  - アップロードの保持バイト (`jobReportedStreamBytes`) の振替を「新規 STOR 開始直前のみ」へ限定し、遅延再入中の確認・再接続の内部リトライで再送扱いへ誤振替される問題を解消。遅延再検証期限超過・途中キャンセル時の残クレジット精算も整備。
- **R7 (P2) 接続失敗した fresh probe の同時接続数リーク解消＆UI ログ滞留トラッカー本番共通化 (`FtpTransferEngine.cs` / `AutoRecovery3Engine.cs` / `MainForm.cs`)**:
  - `AttachClientDiagnostics(..., markConnected: false)` で観測装着と接続成功加算を分離し、fresh probe 接続失敗時の接続カウント残留を解消。通常ワーカー破棄も実 `DisposeAsync` 完了後に減算。
  - `MainForm` の最古未表示ログ滞留計測を本番共通クラス `UiLogFlushLagTracker` へ集約。
- **CI・ドキュメント・テスト拡充（Core 979 → 985 件、Windows 固有 46 → 47 件）**:
  - `StartLoopbackFtpServer` へ `allowOverwriteRename` モードを追加し、R1〜R7 の結合テスト 6 件（Core）＋本番 `UiLogFlushLagTracker` テスト 1 件（Windows）を追加。
  - `.github/workflows/build-and-release.yml` の Core テストジョブへ TRX 結果の Actions artifact 保存を追加。`README.en.md` の旧 `809 tests` 表記を更新。

## [2.7.11] - 2026-12-28

### 回帰テスト 2 件の前提条件修正（Core 979 件全合格対応・本番エンジン非変更）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `V275_P2_03_04_DirectOverwriteCapabilityCacheSingleFlight_AndAccurateConcurrentConnectionsAndWatchdogDiagnostics`: v2.7.8 (P2-02) で導入した `Unknown` 30 秒クールダウンが Step (1) 実行後の同一接続世代 (`connectionGeneration: 0`) に効く仕様へ合わせ、Step (2) の 8 並列 Single-Flight 検証を新世代 (`connectionGeneration: 1`) で実行するよう整合。
  - `V278_P1_02_TempResume_PreservesServerArchiveBakAndTrashFolderWithZeroDele_AndKeepsJournalOnUnknownManagedOld`: Case (3) で管理用 OLD (`._ftpdx_unkold3.ftpdxold`) への `MLST 421` 後に親フォルダ `/site` の `MLSD`/`LIST` フォールバックが成功してしまっていた障害注入フックを修正し、OLD 照会開始後の親一覧にも `421` を返して真の `RemoteFileExistence.Unknown` を再現（対象 OLD への `DELE` ゼロ検証も追加）。
- 本番コード（`src/`・`MainForm.cs`）・Schema 13・保全マニフェスト Schema 3 は v2.7.10 から非変更。

## [2.7.10] - 2026-12-28

### `AutoRecovery3Tests.cs` のクラス名修正（CS0103 解消・全 3 OS ビルド対応）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `V278_P2_03_05_ProductionFtpClientUsesSharedParentListingOnAmbiguous550_AndNullableUiLogLagDiagnostics`（L6412）内の `AutoCommand2PolicyEngine.Evaluate(...)` を実定義クラス名 `AdaptiveCommandPolicy.Evaluate(...)` へ修正（CS0103 解消）。
- `FTPDX.Core` 本体は変更なし。v2.7.8〜v2.7.9 の全 8 件修正（P1×3・P2×5・Core 979 件・Windows 46 件・Schema 13・保全マニフェスト Schema 3）はすべて維持。

## [2.7.9] - 2026-12-28

### `FTPDX.Core` ビルドエラー修正（CS0029 / CS1662 / CS8130 / CS4010 / CS0149 解消・全 3 OS ビルド対応）
- **`src/FTPDX.Core/AutoCommand2Engine.cs` / `src/FTPDX.Core/RemoteStorageClients.cs`**:
  - `SingleFlightCoalescer` が `(TValue Value, bool WasCoalesced, bool IsStillFresh)` の 3 要素タプルを返す仕様に合わせ、存在確認の共有親ディレクトリ一覧専用の `ExistenceListingCoalescer`（`SingleFlightCoalescer<string, (FtpListItem[] Items, bool HasDotVisibility)>`）を追加して全無効化箇所と同期。`FtpRemoteStorageClient.CheckFileExistsThreeStateAsync` のラムダ戻り値型も明示化（CS0029 / CS1662 / CS8130 / CS4010 解消）。
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - `EnsureTempReadyBeforeSwapAsync` 内の即時実行ラムダ `await (async () => { ... })()` 2 箇所を標準的な `if / else` ブロックへ書き換え（CS0149 解消）。
- v2.7.8 の全 8 件修正（P1×3・P2×5・Core 979 件・Windows 46 件・Schema 13・保全マニフェスト Schema 3）はすべて維持。

## [2.7.8] - 2026-12-28

### v2.7.7 徹底レビュー全 8 件（P1×3・P2×5）の完全修正および実エンジン結合試験追加
- **P1-01 ジョブ由来を接続ID (`OwnerSessionId`) から完全分離 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - `UploadJournalEntry` に作成時のみ設定され claim で上書きされない不変の `OriginJobId` を追加（Schema 13 後方互換）。
  - `PublishedAndVerified` による STOR 省略条件を「不変 `OriginJobId` が現在ジョブIDと一致 かつ 現在ジョブ自身が送信証明した SHA-256 とジャーナル `ExpectedNewSha256` が両方非空で完全一致 かつ ローカル送信元変更なし」へ厳格化。同一接続での別バッチ（同サイズ異内容 B）や過去エントリーの claim 再入で STOR を省略する誤認定を根絶。
- **P1-02 TEMP 工程再開時のサーバー保存用旧版保護＆OLD 確認不能追跡維持 (`FtpTransferEngine.cs`)**:
  - `OldStagedConfirmed` の TEMP 再開経路で `IsManagedInternalOldTempPath()` を厳格判定し、サーバー保存用旧版（`.bak`・退避フォルダ）への DELE を完全ゼロ化。
  - 管理用一時 OLD の存在確認が `Unknown` / `DirectoryConflict` またはバックアップ／保全整合 NG の場合はジャーナルを削除せず `OldCleanupPending` として追跡を維持。
- **P1-03 未完了通信が残る接続の独立・単一所有隔離 (`AutoCommand2Engine.cs` / `FtpTransferEngine.cs`)**:
  - ファイル成否・モード（StandardSafe / StrictSafe）・ユーザーキャンセルと独立した接続隔離通知 `OnActiveClientNeedsQuarantine` / `FlushQuarantinedClientIfNeeded` を実装。
  - OLD 清掃の非協調ハング（ファイル自体は `Completed`）や StrictSafe 公開後確認ハングでも確実にクライアントを `DetachWithoutDispose()` で切り離し、`QuarantineClientUntilCompleted()` へ実 `PendingTask` と破棄上限時間（最大 30 秒）および実破棄コールバック `onDisposed` を一元移管。
- **P2-01 存在確認・TEMP サイズ確認への工程全体タイムアウト＋非協調打ち切り接続 (`FtpTransferEngine.cs`)**:
  - `VerifyUploadedTempSizeAsync`・`EnsureTempReadyBeforeSwapAsync`・`EnsureMainStillAbsentBeforeFinalSwapAsync` を `BoundedStageTimeoutExecutor` 経由へ接続し、非協調ハング時も工程予算内でワーカー解放・接続隔離を実施。
- **P2-02 直接置換能力プローブの `Unknown` 共有・クールダウン・接続世代寿命・清掃予算・厳密例外分類 (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - `DirectOverwriteCapabilityCache` を接続世代 `(siteKey, connectionGeneration)` 付き Single-Flight へ刷新し、`Unknown` 結果も待機ワーカー全員で共有＋30 秒クールダウンを適用。
  - `finally` の管理一時ファイル削除も 6 秒全体予算内に制限し、`ClassifyDirectOverwriteRenameException()` で HTTP 429/503・FTP 4xx・FTP 550 権限拒否を `Unknown`、HTTP 412・FTP 550 既存宛先拒否のみ `ConfirmedUnsupported` へ厳密分離。
- **P2-03 共有親一覧の高速経路を本番 `FtpRemoteStorageClient` へ接続 (`RemoteStorageClients.cs` / `FtpTransferEngine.cs`)**:
  - `CheckRemoteFileExistsThreeStateFtpAsync` と `FtpRemoteStorageClient.CheckFileExistsThreeStateAsync` へ `tryGetSharedParentListingAsync` を本番結線し、曖昧 550 受信時に `MetadataCache`＋`ListingCoalescer`（Single-Flight）で共有親一覧を活用（切替直前の最新確認では `allowSharedParentListing: false` で古い一覧を流用しない）。
- **P2-04 遅延再入時の転送バイト二重計上解消 (`FtpTransferEngine.cs`)**:
  - ジョブ単位の `jobReportedStreamBytes[jobIndex]` を遅延再検証越しに保持し、再送なし復旧（`PublishedAndVerified`）で `totalBytes` や `perfMonitor` が二重加算されないよう修正（正当な再送開始時のみ前回分を `RecordRetriedBytes` へ振替）。
- **P2-05 UI ログ最古未表示滞留計測の本番接続＆実同時接続数・確認待ち件数の整合 (`MainForm.cs` / `AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - `MainForm` の `_logQueue` で各ログ項目の投入時刻を保持して最古未表示ログの実滞留時間をバッチ単位計測し、`FtpTransferEngine.UiLogMaxFlushLagProvider` 経由で `AutoRecovery3DiagnosticsSnapshot.UiLogMaxFlushLagSeconds`（未計測 `null` vs 実測秒数）へ本番接続。
  - 新規確認接続の引継ぎ時二重加算・隔離時早すぎ減算・アイドル返却時早すぎ減算を解消し、確認接続コマンド観測・失敗時確認時間計上・即時失敗時の `pendingPostVerifyPaths` 削除を整備。
- **回帰・結合テスト拡充（Core 974 → 979 件、Windows 46 件維持）**:
  - 実 `UploadPathsAsync`＋実ループバック FTP での同サイズ異内容 B 非スキップ、`.bak`/退避フォルダ DELE 0回＆Unknown OLD 追跡、非協調 OLD 清掃／StrictSafe 公開後確認／TEMP 検証の隔離、8並列 Unknown 共有＆世代更新＆例外分類、本番 `FtpRemoteStorageClient` の共有親一覧コマンド削減＆nullable UI 遅延診断の 5 結合テストを追加。

## [2.7.7] - 2026-12-28

### v2.7.5 新規結合テスト 2 件のテスト初期化修正（Core 974 件全合格対応・本番エンジン非変更）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `V275_P1_02_DeferredReverifyExpired_PreservesProvenSourceIdentityAndProofState`: 本番と同じ手順で `state.BeginExecutionAndSnapshot(...)` を呼んで初期観察同一性を記録してから `RecordAttemptStreamOutcome(...)` を検証するよう修正。
  - `V275_P2_01_CurrentSessionSwappedAndOldStagedResumeWithoutSecondStor_WhileLegacySessionStillReuploads`: `MLSD` / `LIST` 未実装だった簡易テスト用サーバーを廃止し、全 FTP コマンド対応の既存 `StartLoopbackFtpServer`＋`faultInjectHook` による `STOR` 計数へ統一（20 秒タイムアウト起因の誤失敗を解消）。
- 本番コード（`src/`・`MainForm.cs`）・Schema 13・保全マニフェスト Schema 3 は v2.7.6 から非変更。

## [2.7.6] - 2026-12-28

### `FtpTransferEngine.cs` ビルドエラー 2 件修正（CS0841 / CS0029 解消・全 3 OS ビルド対応）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - `RecoverSinglePendingUploadCoreV2Async` 冒頭の `PathOperationLock` 分岐へ誤挿入されていた `if (observedResolutionConfirmedSwapped)` を除去し、本来の復旧完了箇所（`observedResolutionConfirmedSwapped` 宣言後の最終 `RemoveStrict` 直前）へ正しく配置（CS0841 解消）。
  - `TryRecoverBlockingEntryForReuploadAsync` の `OldStagedConfirmed` 工程再開経路において、`Task` 返却の `recOps.EnsureRemoteFileDeletedStrictAsync(...)` の戻り値を `bool` 代入していた箇所を `await`＋例外捕捉による `oldCleaned = false` 判定へ修正（CS0029 解消）。
- v2.7.5 の全機能改善（P1×2・P2×4・Core 974 件・Windows 46 件・Schema 13・マニフェスト Schema 3）はすべて維持。

## [2.7.5] - 2026-12-28

### 高速転送・転送中自動復旧経路の完成（v2.7.4 徹底レビュー P1×2・P2×4 完全解消）
- **P1-01 曖昧な FTP 550 応答の不存在誤判定を解消 (`FtpTransferEngine.cs`)**:
  - `IsExplicitPositiveFtpNotFoundMessage()` から曖昧な応答文（`Can't check for file existence`・`cannot stat` 等）を撤去し、構造化分類 `Ftp550ReplyKind`（`ConfirmedNotFound` / `PermissionDenied` / `CommandUnsupported` / `AmbiguousOrStatUnavailable`）を導入。
  - 曖昧な 550 受信時は共有親ディレクトリ一覧（`tryGetSharedParentListingAsync`）を優先活用して不要な `CWD`/`SIZE`/`MLSD` 往復を抑えつつ既存ファイルを厳格保護。
- **P1-02 遅延再検証期限超過時の送信元証明情報保持 (`FtpTransferEngine.cs`)**:
  - `onDeferredReverifyExpired` でも `UploadJobSourceIdentityState.BuildFailedItemSourceProof()` を適用し、`FailedTransferItem` へ `SourceIdentity`（確定済み SHA-256）および `SourceProofState` を一貫して引き継ぐよう修正。
- **P2-01 復旧済み／TEMP 完了済みファイルの不要な再アップロード（2 回目 STOR）廃止 (`AutoRecovery2Engine.cs` / `FtpTransferEngine.cs`)**:
  - `ReuploadPreRecoveryOutcome` を `PublishedAndVerified`・`TempReadyForCommit`・`RolledBackNeedsUpload`・`CleanupOnly`・`TransientDeferred`・`ManualReviewRequired` へ分離。
  - 今回転送セッション自身のジャーナル（`OwnerSessionId == activeSessionId`）について、既に公開済みで整合確認が完了した場合は `PublishedAndVerified` として再 `STOR` なしで完了確定、また `OldStagedConfirmed` で完全な `TEMP` が残存している場合は `TEMP → MAIN` 最終切替工程から再開して再 `STOR` を回避（過去セッションの残存ジャーナルとは明確に区別）。
- **P2-02 工程全体タイムアウト拡充＆非協調キャンセル対応・単一所有クライアント隔離 (`AutoRecovery3Engine.cs` / `TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - `BoundedStageTimeoutExecutor`・`InFlightPathOperationGuard`・`WorkerClientSlot.DetachWithoutDispose()` を実装。
  - 存在確認（`EnsureMainStillAbsentBeforeFinalSwapAsync`）・公開後確認（直接／2 段階双方）・一時ファイル清掃（`DeleteOldAndVerifyGoneAsync`）へ工程別時間予算を適用し、`CancellationToken` に応答しない通信タスクでも上限時間で確実にワーカーを解放。
  - 隔離時には実際の未完了 `Task` を `QuarantineClientUntilCompleted()` へ単一所有移管して二重破棄を排除し、同一パスの重複変更のみを遮断しつつ他の非競合ファイルの転送を継続。
- **P2-03 性能診断・ハートビートの正確性改善 (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs` / `MainForm.cs`)**:
  - 転送終了時の擬似ループ計上を廃止し、全接続（通常・再利用・再接続・復旧追加接続）の確立／終了イベントで実同時総接続数（`PeakConcurrentConnections`）を実測。
  - `WireCommandObservation` 受信時に各ワーカーの現在工程を紐づけて工程別実ワイヤーコマンド数（`StageWireCommandCounts`）を集計。
  - 5 秒ハートビートへ累積数ではなく現在待機中の確認待ち・遅延再検証キュー実件数を表示し、`WatchdogHeartbeatCount`・`WatchdogLongestLogSilenceSeconds` を最終性能レポート／JSON へ出力。`MainForm` に UI ログ最大排出遅延（`MaxObservedUiLogFlushLag`）診断を追加。
- **P2-04 StandardSafe の安全な直接置換リネーム能力の事前検証キャッシュ (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - `DirectOverwriteCapabilityCache` と `ProbeDirectOverwriteRenameCapabilityOnceAsync()` を実装し、利用者ファイルに触れず管理用一時ファイルペアでサイト／セッション単位 Single-Flight 1 回のみ能力検証（`ConfirmedSupported` のみ直接改名を使用、一時通信障害では `ConfirmedUnsupported` へ誤学習しない）。
- **回帰テスト拡充（Core 969 → 974 件、Windows 固有 46 件維持）**:
  - `V270_P1_04` の曖昧 550 期待値を是正するとともに、曖昧 550 の共有親一覧保護、遅延再検証期限超過の証明保持、実ループバック FTP での `PublishedAndVerified`／`OldStagedConfirmed` 再 `STOR` ゼロ再開＆過去セッション分離、非協調ハング隔離・パス別遮断・二重破棄ゼロ、Single-Flight 能力キャッシュ＆実同時接続・工程別実コマンド・Watchdog 出力の 5 統合テストを追加。
- ジャーナル Schema 13・保全マニフェスト Schema 3・GUI レイアウトおよび手動復元修正は維持。

## [2.7.4] - 2026-12-28

### `PostPublishVerify` 例外捕捉時の `InnerException` 保持修正（Core 969 件全合格対応）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - 直接切替・2 段階切替双方の `PostPublishVerify` において、`VerifyPublishedMainSizeAsync` が送出した元の例外（`IOException`・`OperationCanceledException` 等）を `NonRetryableTransferException.InnerException` へ確実に引き継ぐよう修正（原因例外の診断性を改善するとともに `ExecuteSafeUploadCoreAsync_RecordsSubPhaseDurationsAndOutcomesOnExceptionAndCancellation` の `InnerException` 検証へ適合）。
- v2.7.0〜v2.7.3 の高速化・5 秒ハートビート・工程上限タイムアウト・ソケット隔離・遅延再検証キュー投入・Auto-Turbo 1 並列縮退復帰・GUI 手動復元引数順序＆失敗キャッシュ無効化および Schema 13・マニフェスト Schema 3 は維持。

## [2.7.3] - 2026-12-28

### `AutoRecovery3Tests.cs` の `using System.Diagnostics;` 補完（CS0103 解消・全 3 OS ビルド対応）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `V270_P1_02_03_StandardSafe_PostPublishVerifyTimeoutAndFinalSwapUnknown_MarkDeferredRecoverableAndPreserveOld` 内の `Stopwatch.StartNew()` に対する `using System.Diagnostics;` を追加（CS0103 解消）。
- v2.7.0〜v2.7.2 の高速転送・5 秒ハートビート・工程上限タイムアウト・ソケット隔離・遅延再検証キュー投入・Auto-Turbo 1 並列縮退復帰・GUI 手動復元引数順序＆失敗キャッシュ無効化および Schema 13・マニフェスト Schema 3 は維持。

## [2.7.2] - 2026-12-28

### `AutoCommand2SessionContext.QuarantineClientUntilCompleted` 呼び出し修正（CS1061 解消・Core 969 件＋Windows 46 件ビルド対応）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - v2.7.1 で追加した工程タイムアウト後のクライアント隔離呼び出し（L30885）のメソッド名を実定義の `autoCommand2Ctx.QuarantineClientUntilCompleted(clientSlot.Current, Task.CompletedTask)` へ修正（CS1061 解消）。
- v2.7.0 / v2.7.1 の高速化（`StandardSafe` 直接切替優先・重複 `SIZE` 撤廃・Plesk 550 分類・`TransferStageWatchdog` 5秒ハートビート・`PostPublishVerify` 上限タイムアウト＆ソケット隔離・遅延再検証キュー投入・Auto-Turbo 1並列縮退復帰・GUI 手動復元引数順序＆失敗キャッシュ無効化）および Schema 13・マニフェスト Schema 3 は維持。

## [2.7.1] - 2026-12-27

### v2.7.0 精査監査による重要修正 4 件（工程監視完全結線・タイムアウトソケット隔離・直接切替公開後確認整合・Windows 手動復元結合テスト修正）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**（`TransferStageWatchdog` 完全結線＆アイドル解放）:
  - `UploadFileAtomicSafeAsync` へ `onStageChanged` を追加して `ExecuteJobsAsync` の `stageWatchdog` と全工程（`SizeVerify` / `ExistenceProbe` / `FinalSwap` / `PostPublishVerify` / `AutoRecovery`）を結線。
  - `streamProgress` 内で `stageWatchdog.TouchDataProgress(workerIdx)` を更新し、`processJobAsync` の `finally` で `stageWatchdog.MarkWorkerIdle(workerIdx)` を確実に呼び出すことで、完了済みワーカーがハートビートログ上で「待機中」と誤表示され続ける不具合を解消。
- **`src/FTPDX.Core/UploadRecoveryJournal.cs` / `TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`**（タイムアウト接続のソケット不整合防止）:
  - `NonRetryableTransferException` および `RetryExecutionResult` に `RequiresClientReset` を追加。`PostPublishVerify` 工程タイムアウト時は `requiresClientReset: true` を設定し、`ExecuteJobsAsync` 側で該当クライアントを `QuarantineClient`＋`DisposeCurrentAsync` で安全隔離・破棄してから次ジョブへ進むよう強化（制御ソケットの未読応答汚染を防止）。
- **`src/FTPDX.Core/FtpTransferEngine.cs`**（直接切替時の公開後確認 `-1/-2` 挙動統一）:
  - `StandardSafe` の直接切替（`TEMP -> MAIN`）で `VerifyPublishedMainSizeAsync` が例外ではなく `-1`/`-2` を返した場合も、2 段階切替と同一に `Swapped` 状態のまま遅延再検証キューへ投入するよう統一（`StrictSafe` は従来どおり即時 `ManualReviewRequired` で保護）。
- **`tests/FTPDX.Tests/WindowsInstallerAndIntegrationTests.cs`**（手動復元結合テストの `UpdatedAtUtc` 整合修正）:
  - `V270_P2_01_WindowsManualRecoveryRestore_...` で `UploadRecoveryJournal.UpsertStrict()` が内部で更新した後の `entry.UpdatedAtUtc` を `expectedUpdatedAtUtc` へ渡すよう修正（マイクロ秒差による CI 誤失敗を未然解消）。
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**（Core 968 → 969 件）:
  - `V271_StageTimeoutRequiresClientReset_DirectSwapUnverifiedSizeDefersInStandardMode_AndWatchdogIdleCleanup` を追加。

## [2.7.0] - 2026-12-27

### 実機757ファイル転送解析に基づく抜本高速化＆転送中自動復旧実用化（P1×5・P2×1＋GUI残存2件統合）
- **P1-01 ログ無出力根絶・工程監視・工程全体タイムアウト (`AutoRecovery3Engine.cs` / `FtpTransferEngine.cs` / `MainForm.cs`)**:
  - `TransferStageWatchdog`（ワーカー別現在工程・開始時刻・実データ進捗・5秒間隔集約ハートビートログ `[転送状況]`）を実装。
  - 実測 RTT とモードに応じた工程全体の上限予算 `ComputeStageTimeoutBudget()` を導入し、大容量ファイル送信 (`UploadStor` / `DownloadRetr`) には一律総時間上限を課さず、公開後確認 (`PostPublishVerify`) のみを StandardSafe で動的 5〜10 秒上限（StrictSafe は 12〜25 秒）へ制限。
  - Windows 版 `MainForm` へ UI ログ投入／排出時刻トラッキングを追加し、エンジン沈黙と UI タイマー停止を切り分け可能化。
- **P1-02 StandardSafe 正常上書き経路の抜本高速化 (`FtpTransferEngine.cs`)**:
  - `StandardSafe`（旧版退避・ローカルバックアップ・連携保全不要時）では `PreferTwoStageOverwriteStaging` を既定オフとし、安全な `TEMP → MAIN` 直接改名切替を優先（POSIX 置換非対応サーバーはセッション内で自動学習して 2 段階安全切替へフォールバック）。`StrictSafe` は従来の同期 2 段階安全切替を維持。
  - 公開後サイズ確認 (`PostPublishVerify`) が上限時間を超過した場合、`StandardSafe` ではワーカーを長時間占有せず旧版保護のまま確認待ちキューへ移行し他ファイルの転送を継続。
- **P1-03 Auto-Recovery 転送中自動復旧キューの接続 (`UploadRecoveryJournal.cs` / `TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - `NonRetryableTransferException` と `RetryExecutionResult` に `IsTransientDeferredRecoverable`・`DeferReverifyUntilUtc` を追加し、`StandardSafe` の `FinalSwapPreCheck` 通信応答不明および `PostPublishVerify` タイムアウトを失敗確定にせず `ManagedWorkerPool` の遅延再検証キュー (`DeferForReverify = true`) へ自動投入するよう接続（実競合・改変・認証拒否・証明書拒否の保護停止は維持）。
- **P1-04 Auto-Command 確認コマンド大幅削減 (`FtpTransferEngine.cs`)**:
  - `CheckRemoteFileExistsThreeStateFtpCoreAsync` で `fileExists == false` 直後の重複 `getFileSizeAsync` (`SIZE` 二重発行) を撤廃。
  - `IsExplicitPositiveFtpNotFoundMessage()` に Pure-FTPd / ProFTPD (Plesk) の明確な 550 不在応答（`Can't check for file existence`・`cannot stat` 等）を追加。
  - `CheckMainExistsWithFreshConnectionAsync` へ `parentDirGuaranteedAccessible` を伝播し、復旧プローブコマンド数・時間・同時総接続数・工程別コマンド内訳を `AutoRecovery3SessionDiagnostics` へ正確に計上。
- **P1-05 Auto-Turbo 1並列縮退からの自動再加速＆プローブ遅延分離 (`TransferPerformanceMonitor.cs` / `FtpTransferEngine.cs`)**:
  - `ThroughputAutoTurboOptimizer` でサーバー上限確定ではない一時縮退後、健全な完了ウィンドウを確認した際に 1 並列固定に陥らず段階的に自動再加速するよう改善（サーバー上限確定時は上限厳守）。
  - 単発の確認プローブ遅延だけで Auto-Turbo を即時縮退させず、真の 421/429/503 と連続プローブタイムアウトを分離。
- **GUI 残存 2 件統合修正 (`ThemePalette.cs` / `MainForm.cs` / `DesktopDialogs.cs`)**:
  - Windows 版手動復元ボタン (`btnRestoreSelected.Click`) の引数順序逆転（`cand.Kind`, `cand.RemotePath`）を修正し、名前付き引数で `ResolveRecoveryRestoreCandidateAsync` を呼ぶ `MainForm.InvokeManualRecoveryRestoreAsync()` へ統一（他 4 種の手動復旧呼び出しも名前付き引数化）。
  - Windows / Avalonia 双方の復旧操作 6 種（復元・個別削除・本ファイル採用・全保持ロック解除・対象なしクローズ・一括自動復旧）失敗時に、共通ヘルパー `InvalidateAndRefreshAfterRecoveryFailureCoreAsync()` で古い検証キャッシュを即座に無効化し最新ジャーナルを再読み込み（再読み込み失敗時も旧キャッシュ復活を防止）。
- **回帰テスト拡充（Core 964 → 968 件、Windows 固有 44 → 46 件）**:
  - Core: `TransferStageWatchdog`・`PostPublishVerify` 遅延確認待ち分離・重複 `SIZE` 撤廃＆Plesk 550 分類・Auto-Turbo 1並列縮退からの自動再加速の 4 試験を追加。
  - Windows (`FTPDX.Tests`): 実ループバック WebDAV＋実 `FtpTransferEngine`＋実 `UploadRecoveryJournal` 上で本番 `MainForm.InvokeManualRecoveryRestoreAsync` による OLD/TEMP 復元＆TEMP サイズ検証、および復旧操作失敗・再読込失敗時のキャッシュ無効化 2 試験を追加。
- ジャーナル Schema 13・保全マニフェスト Schema 3・TLS/SSH セキュリティ保護・既存ポップアップレイアウトは維持。

## [2.6.45] - 2026-12-27

### Avalonia 警告文変更後の遅延レイアウト再計測＆再検証失敗時の古い検証キャッシュ完全無効化（GUI P2×2 解消・Core エンジン非変更）
- **P2-01 Avalonia 警告文・詳細欄変更直後の古い高さ誤参照の解消 (`ThemePalette.cs` / `DesktopDialogs.cs`)**:
  - `RecoveryAndDetailLayoutHelper.ComputeAvaloniaRecoveryPaneLayout()` に `measuredLayoutIsCurrent` 引数を追加し、警告文・詳細欄の変更直後（Avalonia レイアウト計測完了前）は変更前の古い `Bounds.Height` を参照せず最新テキスト推定高を優先するよう修正。
  - `DesktopDialogs.cs` に遅延ポスト（`Dispatcher.UIThread.Post(..., DispatcherPriority.Background)`＋合流フラグ `postLayoutSyncQueued`＋クローズガード）と `hintScroll` / `lblHint` / `selectedPendingDetail` / `descScroll` / `actionWrap` / `tabs` の `SizeChanged` 監視を追加し、既存の 12 DIP ヒステリシス・再帰ガードを維持したまま最新計測値へ追従。
- **P2-02 個別／一括再検証失敗時の古い検証キャッシュ無効化 (`ThemePalette.cs` / `DesktopDialogs.cs` / `MainForm.cs`)**:
  - `RecoveryAndDetailLayoutHelper.InvalidateInspectionCacheOnSingleFailure()` / `InvalidateInspectionCacheOnBatchFailure()` を追加。
  - Windows (`MainForm.cs`)・Avalonia (`DesktopDialogs.cs`) 双方で、個別再検証失敗時は対象エントリ ID のみ、一括再検証失敗時は未検証の対象全エントリ ID の `batchLiveStatuses` を確実に無効化。同一エントリ選択中なら候補一覧・警告／詳細・操作ボタンを即座に未検証へ同期し、再選択しても失敗前の検証結果が復活しないよう修正（別エントリ選択中は画面非上書き）。
- **回帰テスト追加（Core 962 → 964 件、Windows 固有 43 → 44 件）**:
  - Core: ウィンドウサイズ不変のまま短文↔長文警告切替時に古い `measuredWarningHeight` を無視してコンパクト切替・通常復帰・遅延計測反映を確認する試験、および個別／一括／部分再検証失敗キャッシュ無効化・非上書き・再成功復帰試験を追加。
  - Windows (`FTPDX.Tests`): 実 Win32 HWND 上での個別再検証失敗→選択解除・再選択での非復活→別エントリ非上書き→一括失敗無効化→再成功復帰の一連フローを検証。
- **Core・転送エンジン非変更確認**: `FtpTransferEngine.cs`・`RemoteStorageClients.cs`・`TransferPerformanceEngine.cs` は v2.6.44 / v2.6.42 とバイト単位で完全一致（`FtpTransferEngine.cs` は v2.6.34 以降非変更）。Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.44] - 2026-12-27

### WinForms `ListView` 実 HWND 生成による選択イベント検証修正（Core 962 件＋Windows 43 件全合格対応・Core エンジン非変更）
- **`tests/FTPDX.Tests/WindowsInstallerAndIntegrationTests.cs`**:
  - `V2643_WinFormsRecoveryBoundaryAndSelectionSync_EnforcesMinHeightsAtExactBoundary_PreventsStaleAsyncOverwrite_AndClearsOnDeselect` において、WinForms `ListView` はネイティブ HWND 未生成状態では `SelectedIndexChanged`（`LVN_ITEMCHANGED`）を発火しないため、選択試験直前に `_ = lv.Handle; _ = lvCand.Handle; _ = txtDetail.Handle;` および `Application.DoEvents()` を追加し、実 Win32 `SysListView32` 上で選択・非同期結果非上書き・選択解除クリアを検証するよう修正。
- `FtpTransferEngine.cs`・`RemoteStorageClients.cs`・`TransferPerformanceEngine.cs` は v2.6.42 とバイト単位で完全一致維持（`FtpTransferEngine.cs` は v2.6.34 以降非変更）。v2.6.43 のコンパクト判定／最低高さ配分整合・非同期再検証同期・Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.43] - 2026-12-27

### 復旧保留確認のコンパクト判定／最低高さ配分の完全整合＆非同期再検証・選択状態の完全同期（GUI P2×2 解消・Core エンジン非変更）
- **P2-01 コンパクト表示判定と 3 領域最低高さ配分の整合 (`ThemePalette.cs` / `DesktopDialogs.cs`)**:
  - `DialogLayoutPolicy.ComputeResponsiveRecoveryPaneHeights()` および `RecoveryAndDetailLayoutHelper.ComputeRecoveryPaneLayout()` を「最低実用高さ（保留 72 / 候補 72 / 詳細 54 × 倍率）を先に確保し、余剰領域を既存比率（40% / 38% / 22%）で配分」する方式へ統一。100% 表示・利用可能高 198px ちょうどでも `72 / 72 / 54` を保証し、通常 3 領域表示でいずれの領域も最低高を下回らないことを保証。
  - Avalonia 版向けに `ComputeAvaloniaRecoveryPaneLayout()` を新設し、上部説明・警告文・選択行詳細・フッターの実高さ（およびコンパクト中非表示タブの推定高さ）と 12 DIP ヒステリシス・再帰防止ガードを適用。ウィンドウサイズ変更を伴わない長文警告／詳細欄の表示変化でも即座に再評価。
- **P2-02 復旧一覧の非同期再検証結果と選択状態の完全同期 (`ThemePalette.cs` / `DesktopDialogs.cs` / `MainForm.cs`)**:
  - `RecoveryAndDetailLayoutHelper` に `ShouldApplyAsyncInspectionResultToView()`・`ResolveReloadSelectedEntryIndex()`・`ResolveCompactPendingRecoveryDetail()` を追加。
  - Avalonia (`DesktopDialogs.cs`)・Windows (`MainForm.cs`) 双方で、個別再検証中に別エントリへ選択変更された場合はキャッシュのみ更新して現在選択中の復旧候補・警告・詳細を上書きしないよう修正。
  - 選択解除時の旧警告（`lblHint` / `txtDetail`）・旧候補・旧詳細の完全消去、一覧再読み込み時の同一エントリ ID 再選択、および Avalonia コンパクトサブタブ切替時の全文詳細同期を統一実装。
- **回帰テスト追加（Core 960 → 962 件、Windows 固有 42 → 43 件）**:
  - Core: 100%/150%/200%/250% の境界値（`minTotal - 1`, `minTotal`, `minTotal + 1`）・198px→72/72/54 検証・Avalonia 非リサイズ長文警告コンパクト切替＆非振動検証、および非同期再検証 ID 照合・再読込同一 ID 再選択・コンパクトサブタブ同期テストを追加。
  - Windows (`FTPDX.Tests`): 実 Win32 HWND 上でコンパクト〜通常境界スイープ（通常時は全 3 領域 72/72/54 以上＋5 ボタン非重複）および実 `ListView` 選択変更・非同期結果非上書き・選択解除クリア検証を追加。
- **Core・転送エンジン非変更確認**: `FtpTransferEngine.cs`・`RemoteStorageClients.cs`・`TransferPerformanceEngine.cs` は v2.6.42 とバイト単位で完全一致（`FtpTransferEngine.cs` は v2.6.34 以降非変更）。Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.42] - 2026-12-27

### S3 回帰テストのメソッド名修正（`DeleteFileAsync`）＆Windows 実物理 200% DPI 検証精緻化（Core 960 件＋Windows 42 件全合格対応）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `V2641_P2_01_S3ServerErrorXmlAndCopyObjectErrorXml_NeverMisclassifyFreeformServerMessageAsSecurityRejection` における `S3RemoteStorageClient` の削除呼び出し 2 箇所を実メソッド名 `DeleteFileAsync(...)` へ修正（CS1061 解消）。
- **`tests/FTPDX.Tests/WindowsInstallerAndIntegrationTests.cs`**:
  - `V2641_WinFormsProductionRecoveryLayoutCore_...` でコンパクト 600×340@100%（96 DPI）と実物理 1280×720@200%（1220×580 px / 192 DPI）を分離して両方検証するよう精緻化。
- `FtpTransferEngine.cs` は変更なし（v2.6.34 とバイト単位で完全一致維持）。v2.6.41 の S3 サーバー応答文分離・コンパクトタブ切替・詳細同期・Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.41] - 2026-12-27

### S3 サーバー応答文の構造分離＆極小画面コンパクト切替・一覧選択詳細の完全同期（P2×3 解消）
- **P2-01 S3 サーバー自由記述メッセージによるセキュリティ拒否誤判定の根絶 (`RemoteStorageClients.cs` / `TransferPerformanceEngine.cs`)**:
  - `RemotePathOperationIOException` に構造化フィールド `HttpStatusCode`・`ProtocolErrorCode`・`ServerMessage` を追加し、ログ表示用 `Message` とエラー分類用情報を分離。
  - `S3RemoteStorageClient.ThrowIfS3ErrorAsync()` および `CopyObject` 応答 XML 解析（`ParseCopyObjectResultXmlDetailed()` 新設）で、構造化エラーコード（`IsS3AuthenticationErrorCode()`）による認証失効判定を維持しつつ、自由記述 `<Message>` をセキュリティ拒否判定へ混入させないよう修正。
  - `TransferPerformanceEngine.IsStructuredOrTransportSecurityRejection()` で `RemotePathOperationIOException` を構造化パス操作例外としてメッセージ文字列推定から除外（内部に `AuthenticationException` / `RemoteSecurityRejectionException` を内包する場合は従来どおり安全停止）。
- **P2-02 極小画面・高 DPI 環境での復旧保留確認コンパクトタブ切替 (`ThemePalette.cs` / `MainForm.cs` / `DesktopDialogs.cs`)**:
  - `RecoveryAndDetailLayoutHelper.ComputeRecoveryPaneLayout()` を追加し、通常画面では既存の 3 領域表示を維持しつつ、3 領域の実用最小高さ（保留 72 / 候補 72 / 詳細 54 × 倍率）を確保できない極小画面・高 DPI（1280×720@200%/250% 等）のみコンパクトな 3 サブタブ切替へ自動移行。
  - Windows 版（`MainForm.cs`）では上部説明欄を上限高さ付きスクロール領域 `descHost` へ収め、同一コントロールインスタンスのまま通常↔コンパクト切替する `ApplyPendingRecoveryLayoutCore()` を実装して選択状態・復旧状態を完全維持。
  - Avalonia 版（`DesktopDialogs.cs`）も `Opened` / `SizeChanged` / `ScalingChanged` で同一コントロールを無損失でコンパクトサブタブへ切替。
- **P2-03 一覧選択状態と全文詳細表示の一元同期 (`ThemePalette.cs` / `DesktopDialogs.cs`)**:
  - `RecoveryAndDetailLayoutHelper.ResolveDetailStripState()` / `ResolvePendingRecoveryDetail()` を追加し、転送プレビュー（最上位／ファイル）・復旧保留／復旧候補・保全履歴の 3 画面すべてで、選択解除・一覧再読み込み・復旧完了（空一覧）・タブ切替時に古い詳細を即座に消去・非表示化し、空いた領域を一覧へ返却。
  - 保全履歴の再検証完了時は選択行を同一キーで再選択し、最新の検証ステータスを全文詳細欄へ即反映。
- **回帰テスト強化（Core 958 → 960 件、Windows 固有 41 → 42 件）**:
  - Core: 実ループバック S3 500 `InternalError` 自由記述 `<Message>`（空白含有 `host key` / `certificate validation` パス）＋CopyObject Error XML 構造分類テスト、およびコンパクト切替閾値・詳細同期テストを追加。
  - Windows (`FTPDX.Tests`): 本番 `MainForm.ApplyPendingRecoveryLayoutCore` を長文説明＋5 操作ボタン＋実 Win32 HWND で直接実行し、日英両言語で通常（900×620@100%）↔コンパクト（600×340@200%）切替・選択状態保持・全 5 ボタンの親内収容／非重複を検証。
- `FtpTransferEngine.cs` は変更なし（v2.6.34 とバイト単位で完全一致維持）。Auto-Recovery 3.0・Auto-Command 2.0・Auto-Pipeline・Auto-Turbo・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.40] - 2026-12-27

### 極小縦幅時の復旧ペイン高さ配分修正＆WinForms `TabControl` 実 HWND レイアウト検証修正（Core 958 件＋Windows 41 件全合格対応）
- **`src/FTPDX.Core/ThemePalette.cs`**:
  - `DialogLayoutPolicy.ComputeResponsiveRecoveryPaneHeights()` で `usable` が 90px 未満の極小縦幅時に `Math.Max(90, ...)` で過大見積もりし、保留一覧（`Dock.Fill`）の領域を圧迫していた計算を修正。常に実際の利用可能高 `usable` に厳密比例配分（40% / 38% / 22%）するよう改善。
- **`MainForm.cs`**:
  - `ShowPendingRecoveryDialog()` の `SyncPendingRecoveryPaneHeights()` 内で候補一覧・詳細欄の高さ更新直後に `tabPending.PerformLayout()` を明示呼び出しするよう改善。
- **`tests/FTPDX.Tests/WindowsInstallerAndIntegrationTests.cs`**:
  - `V2638_WinFormsRecoveryDialogLayout_KeepsEntriesCandidatesDetailAndFooterButtonsVisibleAtCompactHighDpiHeight` において、非表示フォームの `TabControl` が `TCM_ADJUSTRECT` で `TabPage` 領域を算出できるよう `tabs.Handle`・`tabPending.Handle` 生成および `tabPending.PerformLayout()` を実行するよう修正。
- `FtpTransferEngine.cs` は変更なし（v2.6.34 と同一維持）。v2.6.38 の S3／WebDAV 構造化例外・復旧保留確認および Avalonia 狭幅レイアウト改善・Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.39] - 2026-12-27

### WebDAV 一覧 207 例外テストの派生型整合（`RemotePathOperationIOException`・Core 958 件＋Windows 41 件全合格対応）
- **`tests/FTPDX.Core.Tests/CoreSafetyAndRecoveryTests.cs`**:
  - v2.6.38 で `WebDavRemoteStorageClient.ParsePropfindListingDetailedXml()` が構造化派生例外 `RemotePathOperationIOException : IOException` を送出するよう強化したことに合わせ、xUnit の厳密一致 `Assert.Throws<IOException>` 2 箇所（`WebDavListing_207SelfFolder403Or423OrMissingSelf_ThrowsErrorInsteadOfEmptyFolder` / `WebDavListing_207SelfFolderMissingResourceTypeOrFileType_ThrowsIOExceptionInsteadOfEmptyFolder`）を `Assert.Throws<RemotePathOperationIOException>`＋`Assert.IsAssignableFrom<IOException>` へ更新。
- v2.6.38 の S3／WebDAV 構造化例外・復旧保留確認および Avalonia 狭幅レイアウト改善・`FtpTransferEngine.cs` 変更なし・Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.38] - 2026-12-27

### S3／WebDAV 残存パス例外の構造化＆復旧保留確認・Avalonia 狭幅レイアウト仕上げ（P2×3 解消）
- **P2-01 Amazon S3 コピー検証・WebDAV 207 Multi-Status・一覧／改名の残存パス例外を構造化 (`RemoteStorageClients.cs` / `TransferPerformanceEngine.cs`)**:
  - S3 `CopyObject` 検証（XML 不正・移動先不在・サイズ不一致・ETag 不一致）4 箇所、WebDAV `ValidateMultiStatusMutationResponse` 4 箇所、`ParsePropfindListingDetailedXml` 4 箇所、WebDAV 改名 2 箇所の計 14 箇所の `IOException` を `RemotePathOperationIOException`（理由と対象パスを構造分離）へ統一。
  - `TransferPerformanceEngine.PathSuffixAfterColonRegex` にバケット名付き S3 パス接尾辞（`mybucket/assets/...` 等）除去も追加し、非構造化例外経由でも空白含有 S3 パスによる誤分類を防止。
- **P2-02 復旧保留確認・転送プレビュー・サイト保護設定の表示領域確保 (`ThemePalette.cs` / `MainForm.cs` / `DesktopDialogs.cs`)**:
  - `DialogLayoutPolicy.ComputeResponsiveRecoveryPaneHeights()` を追加し、高 DPI・小解像度（1280×720@200% 等）でも「保留一覧」「復旧候補一覧」「詳細表示」がいずれも潰れず比例配分されるよう Windows 版（`MainForm.cs`）へ適用（`retainedBar.WrapContents = true`・`lblRetainedDesc` 動的折り返し含む）。
  - Avalonia 版（`DesktopDialogs.cs`）の復旧保留確認で固定高 `Height = 170` を廃止して比例 Star 行＋ドラッグ可能 `GridSplitter`＋上限高スクロール説明／警告へ改修。転送プレビューおよびサイト保護設定の可変長ヘッダーも上限高付きスクロール（`WrapHeaderInBoundedScroll`）へ統一。
- **P2-03 Avalonia 狭幅レイアウト・一覧全文閲覧・動的ボタン文言折り返し維持 (`DesktopDialogs.cs`)**:
  - プロトコル詳細設定の SFTP 秘密鍵欄を全幅 `TextBox`＋下部 `WrapPanel`（参照・クリア）へ再配置し、WebDAV ベースパス説明を含む全ラベルへ `TextWrapping.Wrap` を適用。
  - 転送プレビュー（最上位／ファイル一覧）・復旧保留一覧・復旧候補一覧・保全履歴一覧の全 5 一覧に横スクロール（`ScrollBarVisibility.Auto`）と、選択行の全文パス・状態を選択コピー可能な下部詳細欄を追加。
  - 動的ボタン文言更新用ヘルパー `SetButtonText()` を導入し、保全履歴の完全検証ボタン（`btnVerifyFullAsync`）切替時にも `TextBlock(TextWrapping.Wrap)` を破壊しないよう修正。
- **回帰テスト追加（Core 956 → 958 件、Windows 固有 40 → 41 件）**:
  - Core: バケット名付き空白含有 S3 パス＋WebDAV 207 Multi-Status／PROPFIND 誤分類防止試験、`ComputeResponsiveRecoveryPaneHeights` の 1280×720@200%・1920×1080@100%/250% 検証試験を追加。
  - Windows (`FTPDX.Tests`): 実 Win32 HWND 上でのコンパクト高 DPI 復旧保留確認 3 領域＋フッター非重複・最小保証高さ検証を追加。
- `FtpTransferEngine.cs` は変更なし（v2.6.34 と同一維持）。Auto-Recovery 3.0・Auto-Command 2.0・Auto-Pipeline・Auto-Turbo・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.37] - 2026-12-27

### WinForms ダイアログ位置クランプのハンドル未生成時漏れ解消＆実 HWND 回帰テスト強化（Core 956 件＋Windows 40 件全合格対応）
- **`MainForm.cs`**:
  - `ApplyResponsiveDialogBoundsCore()` において、位置クランプ（`dlg.Location` の作業領域内収容）が `else if (allowShrinkToFit)`（ハンドル生成済み分岐のみ）の内側にあったため、ハンドル未生成状態で位置変更・再クランプされた際に位置補正がスキップされる問題を修正。`allowShrinkToFit == true` の場合はハンドル生成有無にかかわらず確実に作業領域内へ位置クランプするよう改善。
- **`tests/FTPDX.Tests/WindowsInstallerAndIntegrationTests.cs`**:
  - `V2635_WinFormsGuiRegression_ButtonBoundsContainmentNonOverlap_LocationChangedSameDpiShrink_LongHeaderAndJaEnNarrowCheckbox` で `CreateControl()`（非表示フォームではハンドル未生成）の代わりに `_ = moveDlg.Handle` / `_ = btnDlg.Handle` で実 Win32 HWND を確実に生成し、実 HWND 上でのモニター移動縮小・位置クランプ（4 辺すべて作業領域内）と 4 ボタン非重複を直接検証。
- v2.6.35 の Core 空白パス誤判定修正・3 OS ポップアップ／インストーラー境界改善・Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.36] - 2026-12-27

### Windows GUI 回帰テストの言語切替メソッド名修正（`LocalizationManager.SetLanguage`・Core 956 件＋Windows 40 件全合格対応）
- **`tests/FTPDX.Tests/WindowsInstallerAndIntegrationTests.cs`**:
  - `V2635_WinFormsGuiRegression_ButtonBoundsContainmentNonOverlap_LocationChangedSameDpiShrink_LongHeaderAndJaEnNarrowCheckbox` における言語切替呼び出し 2 箇所を `LocalizationManager.SetLanguage(...)` へ修正（CS0117 解消）。
- v2.6.35 の Core 空白パス誤判定修正・3 OS ポップアップ／インストーラー境界改善・Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.35] - 2026-12-27

### Core 空白パス誤判定修正＆3OS ポップアップ／インストーラー境界条件仕上げ（P2×4 解消）
- **P2-01 空白を含むファイルパスによるセキュリティ拒否誤判定の根絶 (`RemoteStorageClients.cs` / `TransferPerformanceEngine.cs`)**:
  - エラー理由と対象パスを構造分離する `RemotePathOperationIOException : IOException` を導入し、WebDAV `PropfindSingleDetailedAsync` の 4xx を `RemoteProtocolRejectionException`、5xx・応答不整合・S3 サーバーエラー等を `RemotePathOperationIOException` へ統一。
  - `StripPathAndFileNameTokensForSecurityCheck()` で空白分割より前に空白含有パス全体（`: /assets/my host key backup.txt`・`(/documents/古い 証明書検証 資料.pdf)`・インラインパス等）を正規表現で除去するよう強化。
- **P2-02 同一 DPI の別解像度モニター移動・解像度／作業領域変更への追従 (`ThemePalette.cs` / `MainForm.cs` / `DesktopDialogs.cs` / `installer/SetupForm.cs`)**:
  - `DialogMonitorSignature` と `DialogLayoutPolicy.HasMonitorOrWorkAreaChanged()` を追加し、同一モニター内ドラッグでの不要な再計算や再帰ループを防ぎつつ、所属モニター・作業領域・DPI 変化時のみ安全に縮小・位置補正。
  - WinForms（`MainForm.cs`・`SetupForm.cs`）へ `LocationChanged`＋`SystemEvents.DisplaySettingsChanged`（クローズ／破棄時に解除）、Avalonia（`DesktopDialogs.cs`）へ `PositionChanged`＋`Screens.Changed`（クローズ時に解除）を適用。
- **P2-03 狭幅時のコントロール幅・ダイアログ固有 DPI・ボタン折り返し＆インストーラーフッター縦再配置 (`MainForm.cs` / `DesktopDialogs.cs` / `installer/SetupForm.cs`)**:
  - `MainForm.cs` の `ApplyWrappingSizeToCheckableControl()`・`AttachDialogWrapTracking()` で親利用可能幅を超える最小幅強制を撤廃し、ダイアログ自身の `DeviceDpi` 基準へ統一するとともに、`ClampFooterButtonsToPanelWidth()` で狭幅フッター内ボタンを親幅内へ収容。
  - `DesktopDialogs.cs` の `MakeButton()` に `TextBlock(TextWrapping.Wrap)` を適用し、残存していた横並び `StackPanel` フッター・パーミッション数値行・保全履歴下部行をすべて `WrapPanel` へ統一。
  - `installer/SetupForm.cs` の `_footerButtons` を `WrapContents = true` へ変更し、高 DPI（200%/250%）や狭幅時は `_footerGrid` を縦 2 段（説明文上・ボタン群下）へ自動切替。
- **P2-04 長いヘッダーによる本文・操作ボタン圧迫の防止 (`MainForm.cs` / `DesktopDialogs.cs`)**:
  - 厳格安全転送確認・アップロード確認・ZIP 展開進捗画面（WinForms / Avalonia 双方）で、可変長ヘッダー・警告バナー・進捗サマリーを統合スクロール領域内へ移設し、下部操作ボタン（OK / 続行 / キャンセル）とプログレスバーを常時固定表示。
- **回帰テスト強化（Core 954 → 956 件、Windows 固有 39 → 40 件）**:
  - Core: 空白含有パス＋実 WebDAV PROPFIND 403/500 試験、`DialogMonitorSignature` 変化検知試験を追加。
  - Windows (`FTPDX.Tests`): 全 4 ボタンの `Bounds` 親内収容・非重複検証、同一 DPI 小型モニターへの実 `LocationChanged` 縮小＆非再帰検証、長文ヘッダー＋スクロール本文＋固定フッター非重複検証、日英両言語の 210px 狭幅 200% DPI チェックボックス折り返し検証を追加。
- Auto-Recovery 3.0・Auto-Command 2.0・Auto-Pipeline・Auto-Turbo・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.34] - 2026-12-27

### WinForms 長文チェックボックス／ラジオボタンの実複数行折り返し修正（`ApplyWrappingSizeToCheckableControl`・Core 954 件＋Windows 39 件全合格対応）
- **`MainForm.cs`**:
  - Windows CI の実 WinForms レイアウト試験で、`CheckBox` / `RadioButton` は `AutoSize = true`＋`MaximumSize` の組み合わせだけでは単一行（高さ 22px）のまま横方向に見切れる WinForms 固有挙動を検出。
  - `ApplyWrappingSizeToCheckableControl()` を新設し、`TextRenderer.MeasureText(..., TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl)` で複数行の必要高さを実測し、`AutoSize = false`＋`CheckAlign = TopLeft` / `TextAlign = TopLeft` で確実に折り返し表示するよう修正。
  - `AttachDialogWrapTracking()` およびアップロード確認（`chkSkipFuture`）・ZIP 展開設定（`chkOverwrite`）・サイト保護設定（`chkReqBk` / `chkSyncDef`）・INI インポート／エクスポート・上書き確認・サーバー退避設定・パーミッション変更の全 `CheckBox` / `RadioButton` へ統一適用。
- **`tests/FTPDX.Tests/WindowsInstallerAndIntegrationTests.cs`**:
  - `V2632_WinFormsDialogLayout_ClampsToSmallAndHighDpiWorkingArea_AndWrapsLongCheckboxAndFourButtonsWithoutClipping` を本番 `MainForm.ApplyWrappingSizeToCheckableControl` の実呼び出し（狭幅での複数行折り返し＋広幅時の高さ縮小復帰検証）へ更新。
- v2.6.32 の Core P2×2 修正・Avalonia / インストーラー改善・Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.33] - 2026-12-27

### 回帰テストの名前空間インポート修正（`FluentFTP.Exceptions`・Core 954 件＋Windows 39 件全合格対応）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `using FluentFTP.Exceptions;` を追加し、`V2632_P2_01_SecurityRejectionClassifier_DoesNotMisclassifyFileNamesOrPaths_WhilePreservingRealRejections` の `FtpCommandException` / `FtpAuthenticationException` 参照（CS0246）を解消。
- v2.6.32 の Core P2×2 修正・全 3 OS ポップアップ／インストーラーのレイアウト改善・Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.32] - 2026-12-26

### Core 残存 2 件修正＆全 3 OS ポップアップ／インストーラーのレイアウト品質統一（P2×6 解消）
- **P2-01 ファイル名／パスによるセキュリティ拒否誤判定の根絶 (`RemoteStorageClients.cs` / `TransferPerformanceEngine.cs` / `FtpTransferEngine.cs`)**:
  - 構造化例外 `RemoteSecurityRejectionException`（`CertificateValidationFailed` / `HostKeyVerificationFailed` / `PlaintextDowngradeBlocked`）を新設し、TLS/FTPS 平文ダウングレード拒否を同例外へ移行。
  - `IsSecurityRejectionConnectError()`・`IsSessionFatalAuthOrSecurityException()` を共通化し、`RemoteProtocolRejectionException`・`FtpCommandException`・SFTP ファイル系例外でのメッセージキーワード推定を廃止。非構造化トランスポート例外でもパス／ファイル名トークン（`/assets/certificate.png`・`/js/fingerprint.js`・`/documents/証明書.pdf` 等）を除外した明確なセキュリティ拒否フレーズのみを判定。
- **P2-02 Amazon S3 バケットルート `HEAD` の認証失効伝播 (`RemoteStorageClients.cs`)**:
  - `S3RemoteStorageClient.CheckDirectoryExistsStrictlyAsync()` のバケットルート `HEAD` で `404`・`2xx` 以外の応答へ `ThrowIfS3ErrorAsync()` を適用。`401` および `403`＋`ExpiredToken` 等の認証失効は `RemoteAuthenticationException` として上位へ伝播し、単なる `403 AccessDenied` は `Unknown` に留める厳格分離を統一。
- **P2-03 全ポップアップの画面有効領域・DPI・マルチモニター共通クランプ (`ThemePalette.cs` / `DesktopDialogs.cs` / `MainForm.cs`)**:
  - OS 非依存の共通計算ポリシー `DialogLayoutPolicy`（`ComputeClampedDialogBounds` / `ComputeAvaloniaLogicalBounds` / `ComputeWinFormsClampedBounds`）を新設。
  - Avalonia 版 `DesktopDialogs.CreateBaseDialog` にオーナー画面の作業領域÷拡大率による論理クランプと `Opened` / `ScalingChanged` 時の縮小追従を適用。WinForms 版 `MainForm.ApplyResponsiveDialogBounds` を全 18 ポップアップへ適用。
- **P2-04 長文説明・警告・ファイルパスの文字切れ根本解消 (`DesktopDialogs.cs` / `MainForm.cs`)**:
  - 上書き確認・入力／パスワード入力・INI インポート／エクスポート・パーミッション変更・サーバー退避設定・厳格安全転送確認・アップロード確認等の全画面で、リサイズ可能化・本文スクロール（`ScrollViewer` / `Panel(AutoScroll=true)`）・固定フッター・長いパスの折り返し／選択コピー対応（`SelectableTextBlock` / 読み取り専用 `TextBox`）を統一。
- **P2-05 ボタン・チェックボックス・ラジオボタンの横方向見切れ解消 (`DesktopDialogs.cs` / `MainForm.cs`)**:
  - WinForms `CreateDialogButtonPanel` を `WrapContents = true` へ変更し、Avalonia 全ダイアログフッターおよびパーミッション変更の特殊権限・プリセット・再帰範囲・プロトコル詳細設定を `WrapPanel` へ統一。
  - 長文チェックボックス／ラジオボタン（INI エクスポート既定固定鍵互換モード注意文等）を Avalonia `MakeWrapCheckBox`/`MakeWrapRadioButton`、WinForms `AttachDialogWrapTracking` で完全折り返し対応。
- **P2-06 ZIP 展開進捗画面＆Windows インストーラー改善 (`MainForm.cs` / `DesktopDialogs.cs` / `installer/SetupForm.cs`)**:
  - WinForms・Avalonia 双方の ZIP 展開進捗画面で、進捗サマリーと長い処理中ファイル名（独立した折り返し・選択コピー・スクロール領域）を分離し、プログレスバーとキャンセルボタンを下部固定。
  - `SetupForm.cs` で作業領域を絶対上限とする `ComputeClampedInstallerBounds` を導入し、小解像度・高 DPI モニター移動時の縮小と `_contentHost.AutoScroll` 本文スクロール・操作ボタン常時表示を実現。
- **回帰テスト追加（Core 951 → 954 件、Windows 固有 37 → 39 件）**:
  - Core: P2-01 ファイル名誤判定防止、P2-02 S3 バケットルート `HEAD`（200/404/401/403 `ExpiredToken`/403 `AccessDenied`）、P2-03 `DialogLayoutPolicy` 全解像度（1280×720〜3840×2160）×全拡大率（100%〜250%）マトリクス検証。
  - Windows (`FTPDX.Tests`): 実 WinForms `Form` クランプ・縮小追従・4 ボタン折り返し・長文チェックボックス折り返し検証。
- Auto-Recovery 3.0・Auto-Command 2.0・Auto-Pipeline・Auto-Turbo・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.31] - 2026-12-26

### 回帰テストのネスト型修飾・オプション引数名修正（Core 951 件全合格対応）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `V2630_P2_02_MidSessionAuthAndSecurityRejections_PropagateThroughProbesClientsOnDemandAndFastTempFallback_WithoutBreakingNormalTransientRecovery` におけるネスト型 `AutoRecoveryRemoteOps` の参照 3 箇所を `FtpTransferEngine.AutoRecoveryRemoteOps` へ、および `AutoRecovery2Options` の引数名を `InitialReverifyDelayMs` へ修正（CS0246 / CS1739 解消）。
- v2.6.30 の P2-01 / P2-02 本番修正・Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.30] - 2026-12-26

### Auto-Recovery 3.0 残存 P2×2 限定修正（自動再送失敗後の手動再送実行元更新・復旧プローブ／クライアント間の致命的認証・セキュリティ拒否伝播）
- **P2-01 自動再送失敗後の手動再送実行元の正確な更新 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `AttachPreservedSourceIdentityToRetryJob()` において、`batchRetryOrigin == TransferRetryOrigin.ManualUserRetry` の場合は前回の `job.RetryOrigin`（`NormalOrUnattended` / `UnattendedAutoRetry` 等）にかかわらず `ManualUserRetry` へ更新するよう修正（Windows 版・Avalonia 版双方で反映）。
  - 既存の `ExpectedSourceIdentity`・SHA-256 検証・`IsExplicitlyApprovedManualRetry`・復旧保留／上書き承認／保全ハンドオーバーおよび無人自動再送の安全停止はすべて維持。
- **P2-02 復旧内部プローブ・通信クライアント・オンデマンド復旧・高速 TEMP フォールバックにおける致命的認証・セキュリティ拒否の一貫伝播 (`src/FTPDX.Core/FtpTransferEngine.cs` / `src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - 一時通信障害やファイル単位の権限不足（403 / 550）と明確な認証失敗（530 / 401 / S3 認証失効 / SFTP 認証失敗）・セキュリティ検証拒否（証明書 / SSH ホスト鍵 / 平文ダウングレード拒否）を厳密分離する `IsSessionFatalAuthOrSecurityException()` を導入。
  - `RecoverSinglePendingUploadCoreV2Async`（`SafeProbeAsync`・`ProbeVerifiedSizeWithBoundedReverifyAsync`・`ProbeRemoteSha256WithBoundedReverifyAsync`・`ResolveRemoteFileSha256StrictAsync`）、`TryExecuteFullCandidatePreservationReuploadCoreAsync`、`TryRecoverBlockingEntryForReuploadAsync`、`UploadTempWithFastPathGuardCoreAsync`、および FTP / SFTP / WebDAV / Amazon S3 各クライアントの存在・サイズ・ハッシュ確認で致命的認証・セキュリティ例外を `Unknown` へ握りつぶさず上位の共通安全停止処理 (`HandleSessionFatalAuthOrSecurityStopAsync`) へ一貫伝播。
  - Amazon S3 `ThrowIfS3ErrorAsync` では `401`・XML エラーコードに加え空ボディ `HEAD` 応答の `x-amz-err-code` ヘッダー（`ExpiredToken` 等）も認証失効として検出しつつ、ファイル単位の `403 AccessDenied` はセッション全体停止へ誤分類しないよう区別を維持。
- **回帰テスト 2 件追加（Core テスト 949 → 951 件、`AutoRecovery3Tests.cs`）**:
  - `V2630_P2_01_AutoRetryFailureFedDirectlyIntoManualRetry_UpdatesOriginAndResolvesJournalWhilePreservingSha256AndAutoRetryBlock`（同一ファイルの自動再送失敗結果をそのまま手動再送する結合テスト＋事後改変 SHA-256 検知）。
  - `V2630_P2_02_MidSessionAuthAndSecurityRejections_PropagateThroughProbesClientsOnDemandAndFastTempFallback_WithoutBreakingNormalTransientRecovery`（FTP 接続後 530、WebDAV 接続後 401 vs 403、S3 接続後 401 / `ExpiredToken` vs `AccessDenied`、証明書・SSH ホスト鍵拒否、高速 TEMP 認証拒否、通常 421 一時障害からの自動復旧維持）。
- Auto-Recovery 3.0・Auto-Command 2.0・Auto-Pipeline・Auto-Turbo・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.29] - 2026-12-26

### `V2627_P2_01` テスト条件の厳密化（接続直後同期復旧での 530・TLS 拒否検証／Core 949 件全合格対応）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `V2627_P2_01_ConnectTimeAndManualBatchRecovery_SuppressBackgroundResumeOnAuth530AndSecurityRejection` において、36 件全件を低優先度 (`OldCleanupPending`) にしていたため `deferLowPriorityWhenLarge` により接続時同期復旧が接続を行わず即リターンしていたテスト条件を修正。先頭 1 件を高優先度 (`OldStagedConfirmed`)、残余 35 件を低優先度 (`OldCleanupPending`) として、接続時同期復旧が確実に 530 認証失敗を受け取りバックグラウンド復旧開始を抑止することを直接検証。
  - `StartLoopbackExplicitFtpsServer` の TLS Fatal Alert 送出前に `ClientHello` を読取消費＋送信側シャットダウンを行い、Windows / macOS / Linux 全 3 OS で TCP RST によるアラート消失を防ぎつつサブテストごとの接続カウンタを独立化。
- v2.6.27 の P1-01 / P2-01 / P2-02 / P2-03 本番修正・Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.28] - 2026-12-26

### 回帰テストのメソッド名修正（`RunOnDemandAutoRecoveryAsync`・Core 949 件全合格対応）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `V2627_P2_01_ConnectTimeAndManualBatchRecovery_SuppressBackgroundResumeOnAuth530AndSecurityRejection` における手動一括復旧の呼び出し名を `FtpTransferEngine` の実メソッド名 `RunOnDemandAutoRecoveryAsync(reevaluateManualReview: true, log: ..., ct: ...)` へ修正（CS1061 解消）。
- v2.6.27 の P1-01 / P2-01 / P2-02 / P2-03 修正・Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.27] - 2026-12-26

### Auto-Recovery 3.0 最終仕上げ（P1×1・P2×3 解消、全経路での再送保護・致命的エラー安全停止・手動再送分離を一貫化）
- **P1-01 高速 TEMP 転送の失敗戻り値によるフォールバック再送遮断＆読取量・ハッシュ量分離 (`RemoteStorageClients.cs` / `AutoRecovery3Engine.cs` / `FtpTransferEngine.cs`)**:
  - `HashingReadStream` で実データ読取量 (`BytesRead`) と線形ハッシュ計算量 (`HashedBytes`) を独立管理し、`UploadedStreamSha256Record` へ `BytesRead` と `HasAnyBytesRead` を追加（FTP / FTPS / SFTP / WebDAV / Amazon S3 全 4 クライアント統一）。Seek 等でハッシュ計算が無効化された場合でも実データ読取の事実を失わず、巻き戻し遮断・ワイヤーコマンドガード・`UploadJobSourceIdentityState` に一貫適用。
  - `UploadFileAtomicSafeAsync` の `UploadTempAsync` を `UploadTempWithFastPathGuardCoreAsync` へ集約し、例外送出時だけでなく `FtpStatus.Failed` 等の非成功戻り値時にも `HasAnyBytesRead == true` であればフォールバック再送（`UploadFileAsync`）を遮断し、証明情報を保持したままエンジン側の同一性検証・安全停止へ制御を戻すよう修正。
- **P2-01 接続直後の同期復旧および手動一括復旧の致命的認証・セキュリティ拒否停止統一 (`FtpTransferEngine.cs` / `TransferPerformanceEngine.cs`)**:
  - `ConnectAsync` の接続時同期復旧および `RunOnDemandAutoRecoveryAsync` の手動一括復旧で `FatalAuthFailed || FatalSecurityRejected` を検査し、`HandleSessionFatalAuthOrSecurityStopAsync` を確実に実行。接続直後の致命的エラー時に `_backgroundRecoverySuppressedByFatalError` を `false` へ戻してバックグラウンド復旧を開始する経路を根絶。
  - `IsSecurityRejectionConnectError` に平文ダウングレード拒否メッセージ（`"平文ダウングレード"` / `"plaintext downgrade"`）も追加。
- **P2-02 「再送の実行元」と「送信元内容の変更承認」の分離 (`FtpTransferEngine.cs` / `MainForm.cs` / `src/FTPDX.Desktop/MainWindow.cs`)**:
  - `TransferRetryOrigin`（`NormalOrUnattended` / `UnattendedAutoRetry` / `ManualUserRetry`）を `TransferJob`・`RetryFailedItemsAsync`・`AttachPreservedSourceIdentityToRetryJob` へ導入。WinForms 版・Avalonia 版の双方で自動 1 回リトライには `UnattendedAutoRetry`、手動再試行には `ManualUserRetry` を明示指定。
  - 内容未変更かつ確定 SHA-256 を持つファイルの手動再送でも、SHA-256 検証と復旧・上書き保護を維持したまま安全なオンデマンド復旧へ進行可能としつつ、無人自動再送の復旧保留安全停止は完全維持。
- **P2-03 事前バックアップの複合障害（認証・セキュリティ拒否＋マニフェスト保存失敗／キャンセル）での致命的状態保持 (`FtpTransferEngine.cs`)**:
  - `BackupExistingRemoteFilesBeforeUploadAsync` で致命的認証失敗・セキュリティ拒否の確定と `HandleSessionFatalAuthOrSecurityStopAsync` をマニフェスト保存より前に実行し、マニフェスト保存失敗やキャンセルが併発しても `AuthFailed` / `SecurityRejected` を絶対に消去しないよう修正（`FinalizeBackupAbortedOrCanceledUploadResultAsync` の併発伝播含む）。
- **回帰テスト 5 件追加（Core テスト 944 → 949 件、`AutoRecovery3Tests.cs`）**:
  - `FtpStatus.Failed` 非例外戻り値フォールバック遮断、Auto-Command 2.0 高速 TEMP 経路での 450＋同サイズ同日時変更、Explicit FTPS 隠れ `STOR` 遮断＋データソケット解放、正常 10 ファイル StandardSafe 性能非劣化、接続直後 530・証明書／TLS 拒否・手動一括復旧セキュリティ拒否、未変更手動再送 vs 無人自動再送、バックアップ 530＋マニフェスト保存失敗の複合障害をすべて追加。
- Auto-Recovery 3.0・Auto-Command 2.0・Auto-Pipeline・Auto-Turbo・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.26] - 2026-12-26

### ワイヤーコマンド監視による部分送信後の FluentFTP 隠れ 2 回目 `STOR` 事前遮断・`FtpDataStream` リーク根絶（Core 944 件全合格対応）
- **`src/FTPDX.Core/RemoteStorageClients.cs`**:
  - FluentFTP 52.1.0 の `UploadStream` 内部リトライが `HashingReadStream` 巻き戻しより先に `OpenWrite`（再接続＋2 回目 `STOR`）を発行し、巻き戻し例外時に `FtpDataStream` が未解放となってサーバー側一時ファイルロック（`450 File busy`）を残留させる挙動を根本対策。
  - `FtpWireTelemetryLogger` に `SetActiveUploadCommandGuard` を追加し、`UploadStreamWithSha256Async()` 実行中に `hashing.HashedBytes > 0` となった状態で `USER`/`AUTH`/`EPSV`/`PASV`/`PORT`/`EPRT`/`STOR`/`APPE`/`STOU` が発行されようとした瞬間に `singleShotCts` をキャンセルして `IOException` へ変換。2 回目 `STOR` 自体をワイヤー手前で事前遮断。
  - `HashingReadStream.HashedBytes` の更新・読取を `Interlocked.Add` / `Interlocked.Read` によるスレッドセーフ実装へ強化。
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `StartLoopbackFtpServer` の `STOR` 受信ループへ 5 秒のアイドル読取タイムアウトを追加し、クライアント異常終了時にテストサーバー側 `FileStream` が 120 秒間ファイルロックを保持し続ける問題を防止。
  - `V2620_P1_01` に `Assert.Equal(1, Volatile.Read(ref p2Body))` を追加し、部分転送中断後に隠れ 2 回目 `STOR` が一切発行されないことを直接検証。
- Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.25] - 2026-12-26

### 部分転送後の FluentFTP 隠れ内部リトライ遮断・`UploadTempAsync` 部分送信後フォールバック防止・`V2620_P1_01` 完全解消（Core 944 件全合格対応）
- **`src/FTPDX.Core/RemoteStorageClients.cs`**:
  - FluentFTP 52.1.0 では `Config.RetryAttempts = 0` が内部的に `1` へクランプされ、データソケット途中切断時にストリーム巻き戻しを伴う隠れ内部リトライが `UploadJobSourceIdentityState` を迂回して 2 回目の `STOR` を発行してしまう問題を特定。
  - `HashingReadStream` に `bool blockRewindAfterRead = false`（既定 `false`・後方互換）を追加し、`FtpRemoteStorageClient.UploadStreamWithSha256Async()` から `blockRewindAfterRead: true` で生成。実データ読取（`HashedBytes > 0`）後の巻き戻し（`Seek` / `Position` 変更）を `IOException` で即時遮断し、必ずエンジン側の `UploadJobSourceIdentityState` 安全停止へ制御を戻すよう強化。
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - `UploadTempAsync` の 2 箇所のフォールバック `catch` で、`activeClient.LastUploadedStreamSha256Record is { HashedBytes: > 0 }` の場合は例外を握りつぶして 2 回目の `UploadFileAsync` へ進まず即時再送出（`throw;`）するよう修正。
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `StartLoopbackFtpServer` の `DELE` で Windows ファイルロック起因の `IOException` を握りつぶして `"250 Deleted"` を偽装していた処理を、15 回リトライ＋失敗時 `"450 File busy"` 返却へ修正。
  - `V2620_P1_01` に `HashingReadStream(blockRewindAfterRead: true)` の巻き戻し遮断検証および `ReleaseClaimStrict` 呼び出しを追加。
- Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.24] - 2026-12-26

### 途中切断後の一時清掃タイムアウト短縮・障害接続のアイドルプール返却防止・`V2620_P1_01` 完全安定化（Core 944 件全合格対応）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - `IsMainFileConfirmedPresentAsync()`・`TryDeleteTempRemoteWithReconnectAsync()` において、転送例外直後の既存接続 (`existingClient`) に対するプローブ・清掃へ 5 秒上限の `CancellationTokenSource` を適用し、応答ずれ・`Unknown` 応答時は 30 秒待機せず即座にクリーンな新規接続へフォールバックするよう修正。
  - `ExecuteJobsAsync()` へ `taintedPoolClients` を導入し、転送失敗や部分転送中断を経験したクライアント接続が `tryReturnHealthyClientOnCleanExitAsync` 経由で `_idleFtpPool` へ返却されて後続バッチ（手動再試行等）へ持ち越される不具合を根絶。
  - `ExecuteJobsAsync()`・`TryRecoverBlockingEntryForReuploadAsync()` の復旧保留ジャーナル照会に `ToCanonicalRemotePath()` を適用し、WebDAV ベースパス／S3 バケット配下でも一貫照合。
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `StartLoopbackFtpServer` の部分転送中断モード（`bodyMode == 2`）で RST＋`426` 応答後に制御ソケットを確実にクローズし、`V2616_P1_01`・`V2618_P1_01`・`V2620_P1_01` で発生していた 30 秒制御チャネル応答ずれ待機を解消。
  - `V2620_P1_01` で `TempPendingCleanup` ジャーナル存在下の明示承認済み手動再試行がオンデマンド復旧経由で正常完了し残留ジャーナル 0 件となることを直接検証＋失敗時のエンジンログ出力を追加。
- Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.23] - 2026-12-26

### 明示承認済み手動再試行における復旧保留ジャーナルの誤ブロック修正（Core 944 件全合格対応）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - `TransferJob` に `bool IsExplicitlyApprovedManualRetry = false`（後方互換）を追加し、`ApproveChangedSourcesForManualRetryDetailed()` で利用者が確認・承認した手動再送項目へ `true` を付与。
  - `ExecuteJobsAsync()`（L30018）で `ExpectedSourceIdentity != null` のみで無人自動リトライと判定していた条件を `job.ExpectedSourceIdentity != null && !job.IsExplicitlyApprovedManualRetry` へ修正。これにより、`V258_P1_01` 等の無人自動リトライ保護（復旧保留ジャーナル存在時の安全停止）を一切弱体化せず、明示承認済みの手動再試行では `ExpectedSourceIdentity` の SHA-256 検証を維持したままオンデマンド復旧（`TryRecoverBlockingEntryForReuploadAsync`）経由で安全に完了可能とした（`V2620_P1_01` 失敗解消）。
- Auto-Recovery 3.0・高 DPI レイアウト修正・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.22] - 2026-12-26

### 結合障害注入テストのデータソケット 4 KB 受信ウィンドウ適用範囲修正（Core 944 件全合格対応）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `StartLoopbackFtpServer`: `ReceiveBufferSize = 4096` の縮小制限が `storBodyFaultMode != null` の全フェーズに一律適用されていたため、`V2620_P1_01` のフェーズ 3（12 MB 正常手動再送）でも 4 KB 受信ウィンドウで詰まり 30 秒タイムアウト×リトライ（約 2.5 分遅延＋失敗）を起こしていた問題を修正。新たに `constrainDataRecvBuffer` 述語を導入して部分転送中断フェーズのみへ 4 KB 制限を限定し、正常転送フェーズでは `dCli.NoDelay = true`＋OS 標準バッファで高速完了するよう修正。
  - `V2620_P2_01`: サブテスト (1) の残留エントリをサブテスト (2) の前に整理し、テスト間の独立性を向上。
- `FTPDX.Core`・GUI・Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は無変更。

## [2.6.21] - 2026-12-26

### テストビルド修正（`AutoRecovery3Tests.cs` の `JobLifecycleState` 型修飾修正）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**: L2595・L2620 でネスト列挙型 `JobLifecycleState` を未修飾で参照していた箇所を `FtpTransferEngine.JobLifecycleState` へ修正し、`CS0246` / `CS0103` / `CS1503` を解消。
- `FTPDX.Core` は v2.6.20 時点でエラー 0・警告 0。v2.6.20 の全 3 件レビュー修正（P1×1・P2×2）・ジャーナル Schema 13・保全マニフェスト Schema 3 は無変更。

## [2.6.20] - 2026-12-26

### Auto-Recovery 3.0 境界整合完成 ― v2.6.19 徹底レビュー全 3 件（P1×1・P2×2）修正（Schema 13 / マニフェスト Schema 3 維持）
- **P1-01（安全停止・部分転送・キャンセル・ワーカー異常終了を通じた送信元証明状態の引き継ぎ）**: `FailedTransferItem` へ `SourceProofState` を追加し、`UploadJobSourceIdentityState.BuildFailedItemSourceProof()` を新設。`ExecuteJobsAsync()` の失敗記録と `CollectUnfinishedJobsWithSafetyFlags()`（キャンセル・ワーカー異常終了・認証／セキュリティ停止）の双方で「自動再送の許可条件」と「証明情報の保存条件」を完全分離。確定済み SHA-256 は `NonRetryableSafetyStop`・内容変更検知・キャンセル後も消去せず保持し、部分転送未証明（`PartialTransmittedUnproven`）も後付けハッシュを捏造せず状態を維持。`TryPrepareSafeOneTimeAutoRetryCandidate()` で未証明／改竄検知項目の自動再送を厳格拒否しつつ、`DetectChangedUploadSourcesForManualRetry()` / `ApproveChangedSourcesForManualRetryDetailed()` で Windows・Avalonia 双方の手動再送時に専用確認・再承認を確実に実行。
- **P2-01（バックグラウンド復旧タスク登録・完了コミットの世代所有権統一）**: `StartBackgroundConnectRecoveryTask()` で CTS・タスク・世代番号の所有権を統一。タスク登録ロック内で世代番号と CTS 所有権を再照合し、停止済み世代のタスクが新世代参照を上書きしたり孤児登録される競合を根絶。完了通知・`LastAutoRecoveryDiagnostics`・`_backgroundRecoveryNeedsResumeAfterTransfer` 更新・`catch`・`finally` のすべてで同一世代・所有権を検証（コールバックはロック外実行でデッドロック回避）。
- **P2-02（事前バックアップ・バックグラウンド復旧を含む認証／セキュリティ拒否の共通安全停止）**: `HandleSessionFatalAuthOrSecurityStopAsync()` を新設し、通常転送（`ExecuteJobsAsync`）だけでなく事前バックアップ（`BackupExistingRemoteFilesBeforeUploadAsync` ― 通常アップロード・プレビュー転送・手動再送の 3 経路を包含）およびバックグラウンド復旧自身（`RecoverPendingJournalEntriesAsync` / `StartBackgroundConnectRecoveryTask`）で 530 認証失敗・証明書／SSH ホスト鍵拒否が発生した場合にも統一適用（通常の一時通信障害とは厳密分離）。
- **回帰テスト拡充（`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs` 計 22 `[Fact]`、v2.6.19 比 +3 件）**: 完全 SHA-256 後改竄の安全停止→手動確認→再送成功、部分転送中断の未証明保持→手動確認→再送成功、キャンセル後改竄検知＆ワーカー異常終了時証明維持、CTS 登録後・タスク登録前／完了コミット前の停止割り込み世代フェンス、事前バックアップ 530 認証失敗＆復旧 530 認証失敗時の再開抑止と一時障害分離を検証。

## [2.6.19] - 2026-12-26

### Linux ループバック FTP テストの TCP 遅延 ACK・バッファ決定論化（全 3 OS 941 件 Core テスト全合格対応）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `StartLoopbackFtpServer`: 制御ソケットに `tcp.NoDelay = true` を設定して Linux 環境特有の 40ms TCP 遅延 ACK による 95 件直列復旧テストの 30 秒予算超過・進捗間引き失敗（`V2618_P2_03`）を解消。あわせて部分転送障害注入時は `dataL.Start()` 前に `ReceiveBufferSize = 4096` を適用し、ペイロードを 12 MB へ拡大して Linux ループバック大容量 TCP バッファ上でも EOF 未到達の RST 中断（`V2616_P1_01`・`V2618_P1_01`）を 100% 決定論化。
  - `V2618_P2_01_02`: `OnBeforeBackgroundResumeTaskCreationForTest` 割り込みフックが実際に発火して孤児バックグラウンドタスク生成が世代フェンスで遮断されることを端から端まで検証するよう強化。
  - `V2618_P2_03`: 95 件間引き検証の制限時間を 60 秒・間引き間隔を 500ms へ調整。
- `FTPDX.Core`・GUI・Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は無変更。

## [2.6.18] - 2026-12-26

### Auto-Recovery 3.0 仕上げ安定化 ― v2.6.17 徹底レビュー全 4 件（P1×1・P2×3）修正（Schema 13 / マニフェスト Schema 3 維持）
- **P1-01（複数回の内部リトライおよび Auto-Turbo ワーカー再配分を通じた送信元同一性保証）**: `UploadSourceProofState`（`NotYetTransmitted` / `PartialTransmittedUnproven` / `FullHashProven` / `SourceMutationDetected`）およびジョブ単位ステートマシン `UploadJobSourceIdentityState` を `AutoRecovery3Engine.cs` へ追加し、`ExecuteJobsAsync()` で `jobIndex` 単位に管理。試行回数（`currentUploadAttempt == 1`）への依存を撤廃し、1 回目が送信前失敗・2 回目が部分転送失敗または完全送信後改竄となった場合や Auto-Turbo 並列縮退による他ワーカー再配分（`RequeueJob`）を経由した場合も送信元証明情報を維持して保護停止（一度確定したハッシュは後続試行で上書きせず、正常成功転送への追加読み込み 0 件を維持）。
- **P2-01（バックグラウンド復旧の停止・再開タイミング競合解消）**: 復旧専用ライフサイクル世代 `_backgroundRecoveryLifecycleGeneration` および `_isManualRecoveryInProgress` を導入。切断・別サーバー接続・手動一括復旧（`RunOnDemandAutoRecoveryAsync`）・破棄（`DisposeAsync`）時に世代を単調増加させ、ロック外でジャーナル読込中だった旧再開要求が後から新規バックグラウンドタスクを起動する競合を構造的に根絶。
- **P2-02（認証失敗・セキュリティ拒否時の復旧再開イベント抑止）**: `AutoRecovery3TransferBatchFence.MarkSuppressResumeEvent()` および `SuppressBackgroundRecoveryForFatalStop()` を追加。認証失敗（530）や証明書・SSH ホスト鍵拒否（`SecurityRejected`）発生時は `activeTransferBatchFence.Dispose()` より前にイベント発火を抑止し、`AllActiveTransferBatchesReleased` 経由の不要な復旧再開を完全に防止。
- **P2-03（復旧進捗集計の O(1) 差分更新化・未評価件数の厳格分離・GUI 進捗通知の間引き）**: `AutoRecovery3DispositionTracker` を新設し、状態遷移ごとの O(1) 差分集計で 10,000〜100,000 件規模でも全体計算量 O(n) を実現（最終結果のみ 1 回の全件照合で整合保証）。`AutoRecovery3BatchBreakdown` / `AutoRecovery3BackgroundProgress` へ `UnprocessedCount` と `EvaluatedCount` を分離追加して未評価件数が評価済み・一時再検証待ちへ誤計上されないよう修正し、GUI 進捗通知を 150ms 間隔へ間引き。
- **回帰テスト拡充（`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs` 計 19 `[Fact]`、v2.6.17 比 +3 件）**: 1 回目送信前 450→2 回目部分転送中断／完全送信後同サイズ同日時改竄の複合障害注入テスト＆ワーカー再配分状態保持テスト、再開決定直後の停止割り込み競合テスト＆530 認証失敗・セキュリティ拒否後の再開抑止テスト、10 万件 O(n) 集計性能・95 件 150ms 間引き＆未評価/評価済み厳格分離テストを追加。

## [2.6.17] - 2026-12-26

### バックグラウンド復旧再開トリガー完全化・障害注入テスト決定論化（Core 938 件全合格対応）
- **`src/FTPDX.Core/AutoRecovery3Engine.cs`・`FtpTransferEngine.cs`**: `AutoRecovery3BackgroundCoordinator.AllActiveTransferBatchesReleased` イベントを追加し、最後のアクティブ転送バッチ保護スコープが解放されたタイミングで自動的に `TryResumeBackgroundRecoveryIfNeeded()` を評価するよう強化（転送バッチ終了とバックグラウンド復旧終了のどちらが先でも自動再開を取りこぼさない構造へ完全統一）。
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`（`V2616_P1_01`）**:
  - 同サイズ・同タイムスタンプ改竄テストで、`STOR` 実行前ではなくデータストリーム全バイトの読取・ハッシュ確定完了後（`onAfterStorDataCopied`）にインプレース上書き＋タイムスタンプ復元を行うよう修正し、attempt 1 確定ハッシュと attempt 2 改竄内容の SHA-256 不一致検知を確実に検証。
  - 部分転送中断テストのペイロードを 8 MB＋受信バッファ 4 KB 制限へ拡張し、高速な Windows ループバック TCP バッファ上でも EOF 未到達のまま確実に RST 切断されるよう決定論化。
- Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.16] - 2026-12-26

### Auto-Recovery 3.0 境界条件・競合解消 ― v2.6.15 徹底レビュー全 5 件（P1×2・P2×3）修正・結合／障害注入回帰テスト拡充（Schema 13 / マニフェスト Schema 3 維持）
- **P1-01（初回 SHA-256 未取得時の内部リトライ保護）**: `UploadedStreamSha256Record` へ `IsComplete`・`HashedBytes`・`ExpectedLength` を追加し、FTP/SFTP/WebDAV/S3 全 4 クライアントで「データ送信開始前の失敗」と「部分送信開始後に EOF 未到達で SHA-256 未証明となった失敗」を明確分離。部分転送が発生して完全な SHA-256 を証明できなかった場合は内部リトライでの無条件再送を安全停止し、完全ストリーム SHA-256 確定時は同サイズ・同タイムスタンプの内容変更も確実に検出・遮断（送信開始前の通信障害は通常どおり高速リトライ、通常成功時の追加ディスク読み込み 0 件を維持）。
- **P1-02（手動再送承認時の同一性取得失敗・確認中再変更対策）**: `ManualRetrySourceChangeNotice` に確認ダイアログ表示時点の `DetectedCurrentIdentity`（SHA-256 含む）を保持させ、`ApproveChangedSourcesForManualRetryDetailed()` を新設。承認時に読取失敗・ファイル消失・確認画面表示中の再変更・不在からの再生成を検知した場合でも `SourceIdentity` / `ExpectedSourceIdentity` を `null` へ解除せず、該当ファイルのみ `HeldItems` として再確認保留へ分離し、他の承認済み・未変更項目の転送を継続（`MainForm.cs`・`MainWindow.cs` 双方へ適用）。
- **P2-01（バックグラウンド復旧の自動再開タイミング競合解消）**: `TryResumeBackgroundRecoveryIfNeeded()` を通常転送終了時（接続維持中のキャンセル時含む）とバックグラウンド復旧タスクの `finally` 終了時の双方から一元呼び出し。通常転送がバックグラウンド復旧より先に完了しても取りこぼさず自動再開し、セッション一致・Circuit Breaker クールダウン・上限 3 回の再開制限で無限リトライや重複起動を防止。
- **P2-02（1 件の復旧競合による大量転送バッチ全体の待機解消）**: `ExecuteJobsAsync()` からバッチ開始前の全件待機を廃止し、実際にバックグラウンド復旧が claim 中の個別ジョブのみを非ブロッキング保留キューへ分離。非競合ファイル（例: 10,000 件中 9,999 件）は待機ゼロで即座に並列転送を開始し、競合ジョブはワーカー枠を一切占有せずに claim 解放と同時に転送キューへ自動投入（`AutoPipeline` ON/OFF 双方対応）。
- **P2-03（復旧進捗表示・残存件数の単一ソース統一）**: `AutoRecovery3BatchBreakdown.TotalUnresolvedCount` / `ToBackgroundProgress()` および `RecoverPendingJournalEntriesAsync` の `onBreakdownProgress` を追加し、処理中の進捗通知と完了通知の双方を `dispositions` マップから直接生成。未解決総件数・自動再検証可能件数・手動確認待ち件数・他プロセス処理中件数・保全保護中件数を Windows・macOS/Linux の GUI・ログ・最終集計で完全一致。
- **回帰テスト拡充（`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs` 計 16 `[Fact]`、v2.6.15 比 +4 件）**: 同サイズ同タイムスタンプ改竄・部分転送中断・送信前 450 正常リトライの実ループバック FTP 障害注入テスト、承認時消失／確認中再変更／不在後再生成の個別保留テスト、1 件競合中の非競合バッチ即時並列転送＆早期転送終了後のバックグラウンド自動再開テスト、95 件混在候補の全進捗ティック＆最終集計一致テストを追加。

## [2.6.15] - 2026-12-26

### 障害注入テストのフェーズ遷移修正（`V2612_P2_03_04` の 120 秒タイムアウト解消・Core 934 件全合格対応）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `V2612_P2_03_04_DirectOverwriteTransientUnknownFallback_UnverifiedSizeCount_AndUnified95PopulationAccounting`: `subPhase == 1` で `SIZE -> 421` を返した際に `CheckRemoteFileExistsThreeStateFtpCoreAsync` が `MLSD`/`LIST` へ到達する前に即 `Unknown` を返していたため、`fbListFailDone` が進まず `subPhase == 1` のまま 120 秒タイムアウトまで継続していたテストフックのフェーズ遷移を修正。フォールバック後の `STOR` 到達時点で確実に `subPhase = 2`（通常応答）へ遷移させ、二段階安全切替の完了とサイズ未確認カウントの双方を高速・決定論的に検証するよう修正。
  - `V2612_P1_01`: 4xx 一時障害応答を `450` に統一して不要なグローバルスロットル待機を削減しつつ `TransientRetryable` 検証条件を維持。
- `FTPDX.Core`・GUI・Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は無変更。

## [2.6.14] - 2026-12-26

### 結合障害注入テストの FTP モックフック修正・`xUnit2000` 警告解消（Core 934 件全合格・警告 0 対応）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - `V2612_P1_01_InternalRetryDetectsLocalMutation_AndPreventsStaleClientHashBleedFromPriorJob`: `StandardSafe` の二段階切替では `STOR` 先が一時ファイル名（`/.ftpdxtmp_*`）となるため、`arg` ファイル名一致ではなくフェーズ・`STOR` 回数基準で Job #2 の送信前 `421` 失敗および Job #3 attempt 1 の `421`＋ローカル改竄を確実に注入するよう修正。
  - `V2612_P2_03_04_DirectOverwriteTransientUnknownFallback_UnverifiedSizeCount_AndUnified95PopulationAccounting`: `fb_direct.php` の事前存在確認で `MLST` だけでなくフォールバック `MLSD`/`LIST`/`SIZE` へも `421` を返して確実に `Unknown`→二段階安全切替フォールバックを発動させ、`unver_size.php` の `STOR` 完了後は `MLST`/`SIZE`/`MLSD`/`LIST` すべてへ `502` を返してサイズ未確認カウント（`DirectOverwriteUnverifiedSizeCount == 1`）を正確に検証するよう修正。
  - L1031 の `Assert.Equal(sum, 95)` を `Assert.Equal(95, sum)` へ入替え、`xUnit2000` 警告を解消。
- `FTPDX.Core`・GUI・Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 は無変更。

## [2.6.13] - 2026-12-26

### ビルド修正（`TransferResult.DirectOverwriteUnverifiedSizeCount` 定義位置修正）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: v2.6.12 で直前の `UploadBackupSummary` レコード末尾へ誤追加されていた `int DirectOverwriteUnverifiedSizeCount = 0` を取り除き、本来の対象である `TransferResult` レコード（L759）へ正しく定義して `CS0117` / `CS1061` / `CS1739` コンパイルエラーを解消。
- v2.6.12 の全 6 件レビュー修正（P1×2・P2×4）・結合／障害注入回帰テスト 4 件・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.12] - 2026-12-26

### Auto-Recovery 3.0 統合安定化 ― v2.6.11 レビュー全 6 件（P1×2・P2×4）完全修正・結合／障害注入回帰テスト拡充（Schema 13 / マニフェスト Schema 3 維持）
- **P1-01（内部リトライを含む送信元同一性保証・クライアント間ハッシュ誤引き継ぎ根絶）**: `RemoteStorageClients.cs`（FTP/SFTP/WebDAV/S3 全 4 クライアント）に `UploadedStreamSha256Record(Sha256, LocalPath, RemotePath, SequenceId)` および `ClearLastUploadedStreamSha256()` を実装（S3 の EOF 後 `try/finally` ハッシュ保持も含む）。`ExecuteJobsAsync()` では毎試行開始時にクライアント保持ハッシュを消去し、attempt 1 かつ `LocalPath` 一致レコードのみを初回確定ハッシュとして採用。内部リトライ（attempt >= 2）実行直前にも初回同一性（サイズ・日時・初回確定 SHA-256）を検証して変更後の誤送信を防止（通常成功転送への追加読み込み 0 件を維持）。
- **P1-02（手動リトライの `SourceIdentity` 実行経路反映・変更承認時の新同一性確定）**: `AttachPreservedSourceIdentityToRetryJob()` を追加して `RetryFailedItemsAsync()` で `SourceIdentity` のみ保持する失敗項目も `TransferJob.ExpectedSourceIdentity` へ確実に引き継ぎ。`ApproveChangedSourcesForManualRetry()` は変更承認されたファイルについて同一性情報を消去せず承認時点の最新 SHA-256 を確定保持し、承認後の再改竄も実行直前に検知・停止。
- **P2-01（バックグラウンド復旧と通常転送の真の共存・自動再開・ライフサイクル統一）**: `ExecuteJobsAsync()` が非競合のバックグラウンド復旧をキャンセルせず、競合パスの claim 解放待機のみを行うよう修正。競合回避で後回しになった項目がある場合は通常転送終了後に `TryResumeBackgroundRecoveryAfterTransferIfNeeded()` で自動再開。切断・別サーバー切替・手動一括復旧時のみ `StopBackgroundConnectRecoveryAsync()` で全追跡タスクを確実に停止・解放待機。
- **P2-02（WebDAV ベースパス / S3 バケットを含むプロトコル共通排他キー）**: `BuildBackgroundCoordinationKey()` および `AutoRecovery3BackgroundCoordinator.BuildScopedKey()` を導入し、通常転送ジョブ（仮想パス）と復旧ジャーナル（正規化パス）の双方を `SessionId + ResourceKey + ToCanonicalRemotePath()` で統一。WebDAV ベースパスや S3 バケット配下でも完全一致させ、別セッション誤競合も防止。
- **P2-03（直接上書きモードの一時 `Unknown` 安全フォールバック・サイズ未確認表示）**: `ConfirmOverwriteIfExistsAsync()` に `allowTransientUnknownFallback` を追加し、直接上書き開始前の一時通信 `Unknown` を構造化返却して二段階安全切替（`ExecuteSafeUploadCoreAsync`）へ自動フォールバック（`DirectoryConflict`・シンボリックリンク・権限拒否等の危険状態は即時停止を維持）。`TransferResult.DirectOverwriteUnverifiedSizeCount` を追加し、Windows（`MainForm.cs`）・macOS/Linux（`MainWindow.cs`）の結果表示とログへサイズ未確認件数を明示。
- **P2-04（復旧状態集計の単一ソース化）**: `RecoverPendingJournalEntriesAsync()` で `pending` 全件（`PreservationProtected`・`InProgressOtherProcess`・`ManualReviewRequired`・`DeferredLowPriority`・`TimedOutUnprocessed`・`ConnectFailedUnprocessed`・`TransientReverifyPending`・`AutoResolved`）を単一の `dispositions` マップで網羅管理し、`AutoRecovery3BatchBreakdown`・`OnDemandAutoRecoverySummary`・`AutoRecovery2Diagnostics`・GUI 進捗・ログの母集団と内訳を完全一致。
- **結合／障害注入回帰テスト拡充（`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs` 計 12 `[Fact]`、v2.6.11 比 +4 件）**: 実ループバック FTP 障害注入サーバーにより、別ジョブハッシュ誤引き継ぎ防止・内部リトライ前改竄停止、`SourceIdentity` のみ失敗項目の手動リトライ保護＆変更承認後再改竄停止、WebDAV/S3 正規化キー一致＆40 件バックグラウンド復旧と非競合アップロード共存、直接上書き `Unknown` フォールバック・サイズ未確認カウント・95 件混在母集団の単一ソース集計を検証。

## [2.6.11] - 2026-12-25

### テストビルド修正（`AutoRecovery3Tests.cs` の CS1739 / CS0117 解消）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - L771: `UploadOverwritePolicy` の `ConfirmOverwriteAsync` をオブジェクト初期化子へ変更し、戻り値型も正しい `UploadOverwriteDecision.SkipOnce` へ修正（`CS1739` 解消）。
  - L964・L1008: `RecoverPendingJournalEntriesAsync` の名前付き引数 `cachedProfile:` を正しい `profile:` へ修正（`CS1739` 解消）。
  - L1035: `UploadRecoveryJournal.CurrentSchemaVersion` を正しい定義クラス `UploadJournalDocument.CurrentSchemaVersion` へ修正（`CS0117` 解消）。
- `FTPDX.Core` は v2.6.10 時点でエラー 0・警告 0。全 6 件のレビュー修正（P1×3・P2×3）・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.10] - 2026-12-25

### Auto-Recovery 3.0 徹底レビュー全 6 件（P1×3・P2×3）修正・3 転送モード完全分離・回帰テスト拡充（Schema 13 / マニフェスト Schema 3 維持）
- **P1-01（`StrictSafe` 厳格安全転送モードの実効復旧モード一元反映）**: `AutoRecovery3Classifier.ResolveEffectiveRecoveryMode()` および `FtpTransferEngine.EffectiveAutoRecoveryMode` を新設。グローバル設定が `Standard` であっても、ブックマークで `StrictSafe` が選択されていれば接続時復旧・バックグラウンド復旧・通常アップロード・再アップロード前検証・手動一括復旧の全経路で `AutoRecoveryMode.Strict` を一貫適用（`StrictConfirm` / `ReadOnly` ブックマークでも `StrictSafe` 設定を保持するよう `ServerProtectionPolicy`・Windows/Avalonia サイト保護設定を修正）。
- **P1-02（`DirectOverwriteFast` 直接上書き高速モードにおける既存安全設定の完全遵守）**: `TryUploadFileDirectOverwriteFastAsync()` で、直前の既存ファイル出現に対する上書き承認（`beforeCommitSwapAsync`）、承認済みバージョン照合（`verifyApprovedExistingVersionStillMatchesAsync`）、バックアップ再照合＆再取得（`ensureBackupMatchesSizeBeforeStagingAsync`）、ローカルバックアップ完全性確認（`verifyLocalBackupStillIntactBeforeSwap`）を実行し、安全前提を確認できない場合は通常の二段階安全切替（`ExecuteSafeUploadCoreAsync`）へ自動フォールバック。転送後サイズ確認も検証済み成功と未確認成功（`DirectOverwriteUnverifiedSizeFiles`）へ明確分離。
- **P1-03（初回転送失敗後のローカル変更による誤自動再送の根絶）**: `RemoteStorageClients.cs`（FTP/SFTP/WebDAV）の `HashingReadStream` 完了時ハッシュを応答待ち切断時も保持し、`ExecuteJobsAsync` 失敗時は初回試行のストリーム送信で実際に確定できた SHA-256（または既存の `ExpectedSourceIdentity.Sha256`）のみを信頼。失敗後のローカルファイルから後付けで SHA-256 を再計算・捏造せず、初回の完全内容を証明できない場合は自動リトライ対象外（手動確認）へ移行（通常成功転送の追加ディスク読み込み 0 件を維持）。
- **P2-01（バックグラウンド復旧と全転送経路のパス単位排他制御・セッション分離）**: `AutoRecovery3BackgroundCoordinator` を新設し、共通エンジン入口 `ExecuteJobsAsync()` で通常アップロード・プレビュー転送（`ExecutePreparedJobsAsync`）・失敗ファイル再送（`RetryFailedItemsAsync`）・ダウンロードの全経路を保護。競合しない別パスの転送は待たずに高速実行しつつ、同一パスのバックグラウンド claim に対しては 2 秒で打ち切らず解放完了まで待機。切断・別サーバー接続時のセッション分離も強化。
- **P2-02（大量復旧保留のエントリ単位正確集計）**: `AutoRecovery3EntryDisposition` および `AutoRecovery3BatchBreakdown` を導入し、時間切れ・接続確立失敗・後回し低優先・他プロセス処理中・一時保留・手動確認待ち・自動解決の全件をエントリ単位で正確に集計（時間切れ時に残余 75 件が 1 件へ潰れたり、接続失敗時に `StillPendingCount == 0` となる不具合を解消）。
- **P2-03（手動リトライ変更承認のスコープ限定）**: `ApproveChangedSourcesForManualRetry(items, approvedNotices)` で、利用者が明示承認した変更対象ファイルのみ同一性情報を更新し、未変更・承認対象外ファイルの `SourceIdentity` / `ExpectedSourceIdentity` は一切解除せず維持（`MainForm.cs`・`MainWindow.cs` 双方へ反映）。
- **回帰テスト拡充（`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`・計 8 `[Fact]`、v2.6.9 比 +4 件）**: `StrictSafe` 実効適用、直接上書きの遅発ファイル確認＆第三者更新再バックアップ、初回未証明失敗時の同サイズ同日時改竄拒否＆100 件中 1 件承認時の残り 99 件保護、バックグラウンド復旧の 2 秒超 claim 解放待機・非競合即時通過・95 件接続失敗/時間切れ正確集計・Schema 13 / マニフェスト Schema 3 互換を検証。

## [2.6.9] - 2026-12-25

### テスト並列実行時のプロセス共通ジャーナル上書き競合を解消（全 5 Core テストクラスの xUnit コレクション統一）
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`・`AutoRecovery3Tests.cs`**: 既存の `CoreSafetyAndRecoveryTests` / `AutoRecovery2Tests` / `PlatformServicesTests` が `[Collection("FtpdxSequentialTests")]`（並列実行無効）に属していたのに対し、`AutoCommand2Tests` が別名 `"JournalAndSettingsIsolated"`、`AutoRecovery3Tests` が別名 `"JournalSerial"` に分かれていたため、xUnit がこれらを並列実行してプロセス共通の静的 `UploadRecoveryJournal.JournalDirectoryOverride` を互いに上書き・削除し合い、`AC2_14` や `AR3_TestA` 等で断続的なテスト失敗を引き起こしていた根本原因を特定・修正。全 5 Core テストクラスを `[Collection("FtpdxSequentialTests")]` へ統一。
- `FTPDX.Core`・GUI・Auto-Recovery 3.0・高 DPI ポップアップレイアウト修正・ジャーナル Schema 13・保全マニフェスト Schema 3 は無変更。

## [2.6.8] - 2026-12-25

### 最終切替直前の通信応答不明 (`Unknown`) における TEMP 誤削除防止修正（Core 926 件全合格対応）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: `EnsureMainStillAbsentBeforeFinalSwapAsync()` で `Standard` モードの通信応答不明 (`Unknown`) 時に `journal.State = UploadJournalState.OldStagedConfirmed` を保持して一時停止する際、`needsTempCleanup = false` を明示設定。これにより `ExecuteSafeUploadCoreAsync()` の `catch` 節で `OldStagedConfirmed` 状態かつ `IsMainConfirmedPresentAsync` が true を返した場合に `TEMP` が誤削除されてしまう経路を塞ぎ、全候補（MAIN / OLD / TEMP）を確実に保護（`SafeUploadCore_MainBecomesNonNotFoundAfterStagingToOld` の `Unknown` ケースおよび強化版 `AR3_TestC` に対応）。
- Auto-Recovery 3.0・高 DPI ポップアップレイアウト修正・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.7] - 2026-12-25

### バックグラウンド接続復旧と通常アップロード間のジャーナル排他競合を修正（Core 926 件全合格対応）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - `ConnectAsync()`: 接続時検証で既に全候補を評価済み（`ManualReviewRequired` のみ残存）の場合に不要な `StartBackgroundConnectRecoveryTask()` が 400ms 後に再起動し、直後に開始されたアップロードワーカーとジャーナル claim を奪い合っていた競合を解消（実際に繰越または予算超過で `StillPendingCount > 0` が生じた場合のみバックグラウンド復旧を起動）。
  - `StopBackgroundConnectRecoveryAsync()` を新設し、`ExecuteJobsAsync()` の転送開始前および `DisconnectAsync()` 時に進行中のバックグラウンド接続復旧を確実に停止・待機してジャーナル claim 競合を構造的に根絶。
  - 通常件数（32 件以下）の接続時復旧は 25 秒上限で全件即時完了し、大量保留（32 件超、例: 95 件）では 6 秒上限＋低優先清掃の後回しで即座に操作を開放するよう調整。
- Auto-Recovery 3.0・高 DPI ポップアップレイアウト修正・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.6] - 2026-12-25

### テストパッチ適用箇所修正（`CoreSafetyAndRecoveryTests.cs` の CS0103 解消）
- **`tests/FTPDX.Core.Tests/CoreSafetyAndRecoveryTests.cs`**: v2.6.5 で同一文脈パターンにより誤って L2651（`SafeUploadCore_RollbackOutcomeUnknown_...`）へ置換適用されていた Auto-Recovery 3.0 検証ブロックを元へ戻し、本来の対象である L5442（`SafeUploadCore_MainBecomesNonNotFoundAfterStagingToOld_...`）のみへ正確に適用して `CS0103` を解消。
- `FTPDX.Core`・Auto-Recovery 3.0・高 DPI ポップアップレイアウト修正・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.5] - 2026-12-25

### 減速後安定化カウンタ適用修正・Auto-Recovery 3.0 テスト期待値整合（Core 926 件全合格対応）
- **`src/FTPDX.Core/TransferPerformanceMonitor.cs`**: `NotifyServerThrottleOrSafetyBackoff()` で `_postThrottleCleanWindowsRequired = 1;` が `else` 分岐内のみに配置されていた不具合を修正し、バイト数・完了件数が渡された場合でも減速後に最低 1 回の有効完了ウィンドウで安定確認してから再加速するよう修正（`AR3_TestC` 合格化）。
- **`tests/FTPDX.Core.Tests/CoreSafetyAndRecoveryTests.cs`**: `SafeUploadCore_MainBecomesNonNotFoundAfterStagingToOld_ProtectsAllCandidatesWithoutOverwriteOrRollback` の `RemoteFileExistence.Unknown` ケースを Auto-Recovery 3.0 仕様へ整合させ、`Standard` モードでは復旧可能な `OldStagedConfirmed` を保持し、`Strict` モードでは従来どおり `ManualReviewRequired` となる双方を検証するよう拡充（`Exists` / `DirectoryConflict` の厳格停止検証は維持）。
- Auto-Recovery 3.0・高 DPI ポップアップレイアウト修正・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.4] - 2026-12-25

### Linux / macOS デスクトップビルド修正（`MainWindow.cs` の CS1519 解消）
- **`src/FTPDX.Desktop/MainWindow.cs`**:
  - L211 のフィールド宣言末尾へ誤混入していた `_editUploadTransferMode = UploadTransferMode.StandardSafe;` を除去し、`CS1519` コンパイルエラーを解消。
  - `ResetEditSiteProtectionFields()` へ `_editUploadTransferMode = UploadTransferMode.StandardSafe;` の初期化を正しく配置（`MainForm.cs` 側にも同様に反映）。
- `FTPDX.Core`・Auto-Recovery 3.0・高 DPI ポップアップレイアウト修正・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.3] - 2026-12-25

### テストビルド修正（`AutoRecovery3Tests.cs` の CS1503 / CS1061 解消）
- **`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`**:
  - L441・L474: ラムダ `(p, _) => { fs.TryRemove(p, out _); ... }` で単一パラメータ `_` が `out _` ディスカードをシャドーイングしていた問題を `(p, _ct)` へ修正（`CS1503` 解消）。
  - L504・L511: `AutoTurboSpeedDecision.ProposedTargetWorkers` を正しいプロパティ名 `TargetWorkers` へ修正（`CS1061` 解消）。
- `FTPDX.Core` は v2.6.2 時点でエラー 0・警告 0。v2.6.0 の Auto-Recovery 3.0・v2.6.1 の高 DPI ポップアップレイアウト修正・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.2] - 2026-12-25

### ビルド修正（`FtpTransferEngine.cs` の CS1061 / CS0841 / CS0103 解消）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - L7680: `bgSummary.EvaluatedCount` を `bgSummary.Diagnostics.EvaluatedEntries` へ修正（`CS1061` 解消）。
  - L12445: `int skippedManualCount` の宣言を `deferLowPriorityWhenLarge` 早期返却分岐より前へ移動し、`rawCandidates` 基準で算出するよう修正（`CS0841` 解消）。
  - L29853: `poolSummary` / `runtimePoolCounters` を正しいローカル変数 `transferPoolSummary?.MaxConcurrentActive ?? 0` / `poolCounters.MaxConcurrentActive` へ修正（`CS0103` 解消）。
- v2.6.0 の Auto-Recovery 3.0 および v2.6.1 の高 DPI ポップアップレイアウト修正・ジャーナル Schema 13・保全マニフェスト Schema 3 は維持。

## [2.6.1] - 2026-12-25

### 高 DPI 環境でのポップアップダイアログ見切れ・重なりレイアウト修正（Windows / macOS / Linux）
- **`MainForm.cs`（Windows WinForms 高 DPI 対応）**:
  - `ScaleDpi()`・`CreateDialogButton()`・`CreateDialogButtonPanel()`（`AutoSize = true` / `GrowAndShrink`）を新設し、125%〜200% DPI スケーリング環境で固定高さ `FlowLayoutPanel`（`Height = 40〜46`）によりボタン下部が切れていた不具合を全 8 ダイアログで解消。
  - **ZIP ファイルの展開ダイアログ（`ExtractSelectedLocalZipPromptAsync`）**: `TableLayoutPanel`（`AutoScroll = true`）＋リサイズ対応（`FormBorderStyle.Sizable`）＋全ラベル（ファイル名・展開先パス・注意文・チェックボックス）の動的折り返し幅制御＆初回表示時の高さ自動拡張へ刷新し、長いファイル名・パスの右見切れやボタンとの重なりを解消。
  - **アップロード確認ダイアログ（`ConfirmUpload`）**: DPI スケーリング済みウィンドウサイズ・見出し／チェックボックスの動的折り返し・自動高さフッターボタンバーへ修正し、`OK` / `キャンセル` ボタンの見切れを解消。
  - **ZIP 展開進捗・SFTP 既知ホスト・未確定対象確認・失敗詳細・重要サーバー確認・サイト保護設定ダイアログ**: 同様に DPI スケーリング済みサイズ・動的折り返し・自動高さボタンバーへ統一。
- **`src/FTPDX.Desktop/DesktopDialogs.cs`（macOS / Linux Avalonia）**: ZIP 展開ダイアログへ `ScrollViewer` とリサイズ対応・最小サイズを追加し、アップロード確認・ZIP 進捗ダイアログの高さ・最小サイズも最適化。
- Auto-Recovery 3.0・ジャーナル Schema 13・保全マニフェスト Schema 3 のコア仕様は維持。

## [2.6.0] - 2026-12-25

### Auto-Recovery 3.0 ― 過剰な安全停止の解消・非ブロッキング接続復旧・Auto-Turbo 安定化・任意直接上書きモード・実機障害診断強化（Schema 13 / マニフェスト Schema 3 後方互換維持）
- **過去の `TransientUnknown` 永久ブロック解消（`src/FTPDX.Core/AutoRecovery3Engine.cs`・`FtpTransferEngine.cs`）**:
  - `Standard` モードの最終切替直前で一時的な通信応答不明 (`Unknown`) が発生しても即座に恒久的な `ManualReviewRequired` へ固定せず、`OldStagedConfirmed`（一時保留）を保持して通信回復後の自動再検証・復元へ接続。
  - 過去の一時通信障害 (`TransientUnknown`) 由来で管理 `.ftpdxold` がサイズ一致・バックアップ不要・期待ハッシュ未記録で残存している候補について、`Standard` モードでは安全に `OLD → MAIN` 復元できるよう改善（`Strict` モード・`SizeOrContentMismatch`・`ThirdPartyConcurrentModification`・`UnspecifiedLegacy`・期待ハッシュ記録済みケースの厳格保護は完全維持）。
- **接続時の優先度付き・非ブロッキング復旧（§6）**: `AutoRecovery3Classifier.ClassifyPriority()` で復旧候補を `UrgentMainAbsent` ＞ `NormalTransient` ＞ `LowCleanupOnly` に分類。`Standard` モードの接続時は短時間パス（最大 5 秒・大量時の低優先清掃スキップ）で即座に操作を開放し、残余候補をセッション連動のバックグラウンド復旧（Windows / macOS / Linux ステータスバー進捗表示付き）へ委譲。
- **`Auto-Turbo` の `0 files/s` 再加速バグ修正・減速後安定化（`TransferPerformanceMonitor.cs`）**: 完了件数 0 かつ極小帯域 (`<0.05 MB/s`) の無実績ウィンドウでの `RampUp` を禁止し、一時減速後は最低 1 回の有効完了ウィンドウを確認してから再加速するよう修正。あわせて `CheckMainExistsWithFreshConnectionAsync` の同時新規再接続を最大 2 枠へ制限し、サーバーへの再接続集中を防止。
- **任意の直接上書きモード `UploadTransferMode`（`BookmarkManager.cs`・`ServerProtectionPolicy.cs`・`MainForm.cs`・`MainWindow.cs`・`DesktopDialogs.cs`）**: ブックマーク単位で `StandardSafe`（既定）／`StrictSafe`／`DirectOverwriteFast`（速度優先・既定 OFF・リスク明示）を選択可能に。`StrictConfirm`・`ReadOnly`・サーバー退避有効・必須バックアップ未成立・未解決復旧ジャーナル存在時は強制無効化。
- **実機障害診断強化（`AutoRecovery3SessionDiagnostics`）**: バージョン・プロトコル・FTP 応答コード・例外型・発生工程・実稼働並列数・復旧追加接続数・確認コマンド数・検証時間・復旧待機時間・再開件数・実競合停止／一時停止／過去保留停止件数・未処理候補数を記録し、性能レポート（テキスト・JSON）へ統合出力。確認不能 (`Unknown`) のログ文言も「本ファイルパスの変化を検知」から明確に分離。
- **新規実用性回帰テスト（`tests/FTPDX.Core.Tests/AutoRecovery3Tests.cs`・4 `[Fact]`）**: 大量上書き `StandardSafe` vs `DirectOverwriteFast` 比較、95 件優先度ソート＆`TransientUnknown` 自動救済、`Auto-Turbo` `0 files/s` 非加速＆`Standard` 最終切替 `Unknown` 一時保留、直接上書き安全ゲート＆診断レポート出力を検証。

## [2.5.9] - 2026-12-25

### テキスト性能レポート出力修正（`AutoCommand2` 独立表示・フッター位置整理）
- **`src/FTPDX.Core/TransferPerformanceMonitor.cs`**: `FormatTextReport()` で `AutoCommand2` 出力ブロックが `DetailedDiagnostics` の `if` 内に入っていたため `DetailedDiagnostics == null` の場合に `Auto-Command 2.0` / `AvgCmdPerFile` 行が出力されなかった不具合を修正（`DetailedDiagnostics` から独立化）。あわせて `[Initial Pass]` / `[Auto-Retry 1/1]` 行を終了区切り線 `==========================` の直前へ配置整理（ジャーナル Schema 13・保全マニフェスト Schema 3・v2.5.8 の全修正内容は維持）。

## [2.5.8] - 2026-12-25

### v2.5 系最終安定化完了 ― 自動リトライ実送信 SHA-256 照合・手動リトライ明示承認・構造化通信分類・性能レポート計測範囲整合・ZIP キャンセル件数表示（v2.5.7 レビュー P1 1件・P2 全4件対応・Schema 13 / マニフェスト Schema 3 維持）
- **P1-01（自動リトライ時の期待 SHA-256 と実送信ストリーム SHA-256 の厳密照合）**: `UploadFileAtomicSafeAsync()`・`ExecuteSafeUploadCoreAsync()` へ `expectedSourceSha256` を引き継ぎ、`GetLastUploadedStreamSha256` と比較。不一致または取得不能時は `MAIN` へ一切切替せず・変更後の内容を期待値承認せず安全停止。初回同一性情報（`SourceIdentity`）が未確定の失敗項目は自動リトライ対象外とし、ワーカー開始直前に復旧保留ジャーナルが存在する場合も自動リトライでは自動解除せず安全停止。
- **P2-01（自動リトライと手動リトライの明確分離・明示承認フロー）**: `DetectChangedUploadSourcesForManualRetry()`・`ApproveChangedSourcesForManualRetry()` を追加し、Windows（`MainForm.RetryFailedAsync`）・macOS/Linux（`MainWindow.RetryFailedAsync`）双方で送信元変更項目を明示確認ダイアログで提示し、利用者の承認後にのみ古い `ExpectedSourceIdentity` を更新して手動再試行を実行（自動解除は禁止）。
- **P2-02（一時通信障害の許可判定から文言依存分類を完全分離）**: `IsConfirmedTransientRetryableException()` から `AutoRecovery2Classifier` 呼び出しと無条件 `HttpRequestException` 許可を撤廃し、構造化されたプロトコルエラーコード（FTP 4xx・HTTP 408/429/502/503/504）・ネットワーク例外型（`SocketException` / `TimeoutException` / `SshConnectionException` / `SshOperationTimeoutException` / `HttpRequestError` 通信種別）のみで判定（既存 Circuit Breaker は無変更）。
- **P2-03（統合性能レポートの計測範囲整合）**: `AutoCommand2Diagnostics.MergeWith()` を追加し、`MergeWithAutoRetryReport()` で初回＋再試行双方の `AutoCommand2` を合算（`Combined(Initial+AutoRetry)`）または単一パス（`InitialPassOnly` / `AutoRetryOnly`）の母数 `AutoCommand2ScopedCompletedFiles` を厳格管理。初回のコマンド数を統合後の成功件数で割る不整合を解消し、テキストログ・JSON（`initialPassPerformance` / `autoRetryPerformance`）・CSV の計測範囲を統一。
- **P2-04（既存フォルダへの ZIP 展開中断時の反映済み・未処理件数表示）**: `LocalZipExtractCanceledException` を導入し、既存フォルダ展開時の各ファイル最終 `File.Move` 直前にも `ct.ThrowIfCancellationRequested()` を追加。Windows・macOS/Linux 双方の GUI・ログで反映済み件数・未処理件数を明示表示（既存ファイル・フォルダは保持）。
- **回帰テスト追加（`AutoCommand2Tests.cs` 計 37 `[Fact]`）**: 実送信ストリーム SHA 不一致・欠落・初回同一性欠落・ワーカー直前復旧保留・実ループバック FTP 正常自動リトライの検証、手動リトライ明示承認テスト、文言依存排除＆恒久 HTTP 拒否テスト、統合レポート計測範囲＆既存フォルダ ZIP キャンセル件数テストの 4 件を追加。

## [2.5.7] - 2026-12-25

### macOS CI テスト決定論化修正（`V252_P2_03_04` の非同期 `Progress<T>` 競合解消）
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**: `V252_P2_03_04_LocalZipExtractor_AtomicRollback_ByteCap_AndMidFileCancelWithProgress` で `System.Progress<T>`（ThreadPool へ非同期ディスパッチ）を使っていたため、高速な macOS ランナー上で 2 MB 展開が `cts.Cancel()` 発火より先に完了していたテスト競合を解消。同期 `IProgress<T>` 実装である `SyncProgress<LocalZipExtractProgress>` へ変更し、先頭 512 KB チャンク時点で決定論的に途中キャンセルされるよう修正（`FTPDX.Core`・GUI・ジャーナル Schema 13・保全マニフェスト Schema 3 は無変更）。

## [2.5.6] - 2026-12-25

### v2.5 系最終安定化 ― 自動リトライ送信元同一性検証・通信障害分類厳格化・キャンセル重複排除・性能レポート連携・全選択整合・ZIP事前衝突検証（v2.5.5 レビュー P1 1件・P2 全5件対応・Schema 13 / マニフェスト Schema 3 維持）
- **P1-01（自動リトライ直前の送信元同一性検証）**: `UploadSourceFileIdentity`（サイズ・更新日時・作成日時・SHA-256）および `ReverifyAutoRetryCandidatesBeforeExecution()` を導入。通常成功転送にはハッシュ計算負荷を一切増やさず、一時障害で失敗した項目のみ SHA-256 を確定し、1.5 秒待機完了直後および `ExecuteJobsAsync` 実行直前にサイズ変化・同サイズ異内容・削除再作成・ジャーナル保留を再検証。同一性を証明できない項目は自動再送せず手動確認へ移行。
- **P2-01（一時通信障害の分類精度向上）**: `IsConfirmedTransientRetryableException()` から無条件の一般 `IOException` 許可を廃止し、ローカルディスク障害・共有違反・容量不足等を除外のうえ `AutoRecovery2Classifier` 等の確定通信障害のみ許可。`RunManagedReconnectStepAsync()` でも最終再接続失敗の実原因を引き継ぎ、不明障害は `TransferFailureKind.Unclassified` として自動リトライ対象外に。
- **P2-02（キャンセル項目の二重登録防止）**: `BuildResultAfterAbortedAutoRetry()`・`MergeOneTimeAutoRetryResult()` で `Failures` と `CanceledItems` を厳密に排他管理し、さらに `CombineUnresolvedItemsUnique()` を `MainForm.FinishTransfer()`・`MainWindow.ApplyTransferResult()` へ適用して未解決一覧の重複計上を根絶。
- **P2-03（統合性能レポートの GUI・JSON/CSV エクスポート連携）**: `FtpTransferEngine.AdoptMergedPerformanceReport()` を追加し、自動リトライ完了・中断後の統合性能レポートを `_engine.LastTransferPerformanceReport` へ同期。`TransferPerformanceMonitor` の `ToJson()` / `ToCsv()` にも `autoRetryPerformance` / `AutoRetry*` 列を出力。
- **P2-04（全選択後の自動チェック管理整合）**: `MainForm.ToggleSelectAll()`・`MainWindow.ToggleSelectAllLocal()` / `ToggleSelectAllRemote()` で全選択・全解除時に `_autoCheckedLocalPaths` / `_autoCheckedRemotePaths` を確実に消去し、全選択後の行移動でチェックが外れる不具合を解消（共通コーディネータ `PaneSelectionCheckCoordinator` を追加）。
- **P2-05（ZIP 展開の包括事前衝突検証と途中停止件数明示）**: `LocalZipExtractor` の事前検証で、OS の大小文字区別を考慮した ZIP 内重複パス・ファイル⇔フォルダ種類衝突・ファイルを親フォルダ扱いする不正構成・既存展開先との種類衝突を書き込み開始前に全件検出。既存フォルダ展開の途中失敗時は `LocalZipExtractPartialException` で反映済み件数・未処理件数を明示（既存ファイル・フォルダは無条件削除しない）。
- **回帰テスト追加（`AutoCommand2Tests.cs` 計 33 `[Fact]`）**: 送信元変更 4 パターン＆不変時許可テスト、ローカル `IOException`・不正再接続の `Unclassified` 判定＆キャンセル非重複＆統合レポート出力テスト、`PaneSelectionCheckCoordinator` 全選択維持テスト、ZIP 重複・親衝突・既存ディスク種類衝突の事前検証テストの 4 件を追加。

## [2.5.5] - 2026-12-25

### テストビルド修正（CS0117 `UploadJournalEntry` 初期化子修正・CS8600 警告解消）
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**:
  - L2090 の `UploadJournalEntry` 初期化子から存在しない `LocalPath` を除去し、`Host` / `Port` / `User` を設定するよう修正（`CS0117` 解消）。
  - L2432 の `string runId = Environment.GetEnvironmentVariable(...)` を `string? runId` へ変更し、`CS8600` 警告を解消。
  - `FTPDX.Core`・ジャーナル Schema 13・保全マニフェスト Schema 3 は無変更。

## [2.5.4] - 2026-12-25

### テストビルド修正（CS1513 `AutoCommand2Tests.cs` の `with` 式構文修正）
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**: L2146 のレコード `with { ... }` 初期化子内で `AverageMBps: 1.0, PeakObservedMBps: 3.2` とコロン表記になっていた箇所を `AverageMBps = 1.0, PeakObservedMBps = 3.2` へ修正し、`FTPDX.Core.Tests` のコンパイルエラーを解消（`FTPDX.Core` は v2.5.3 時点でエラー 0・警告 0、ジャーナル Schema 13・マニフェスト Schema 3 維持）。

## [2.5.3] - 2026-12-25

### ビルド修正（CS0117/CS1061 `UploadBackupSummary.CheckedCount`・CS8604 警告解消・テスト `AbortReason` 引数補完）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: `MergeOneTimeAutoRetryResult()`（L19519）の `TotalChecked` 参照を正しいプロパティ名 `CheckedCount` へ修正し、`CS0117` / `CS1061` コンパイルエラーを解消。
- **`src/FTPDX.Core/LocalZipExtractor.cs`**: L370 の `ValidateSinglePathSegmentStrict(seg, entry.FullName)` を非 null の `rawEntry` へ変更し、`CS8604` 警告を解消。
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**: `V252_P2_01_02_AutoRetryCancelPreservation_AndFullPerformanceBackupResultMerge` 内の `UploadBackupSummary` 生成呼び出しへ必須引数 `AbortReason: null` を補完（`CS7036` 予防）。
- ジャーナル Schema 13・保全マニフェスト Schema 3・v2.5.2 の全修正およびテスト内容は維持。

## [2.5.2] - 2026-12-25

### 新規 UI/UX 機能の安全性確立・最終安定化（v2.5.1 レビュー P1 全2件・P2 全5件対応・Schema 13 / マニフェスト Schema 3 維持）
- **P1-01（ローカル ZIP 展開のリンク経由脱出・予約名・ADS 完全防御）**: `src/FTPDX.Core/LocalZipExtractor.cs` で展開先ルート・全子階層・出力ファイル自身のシンボリックリンク・Windows ジャンクション・リパースポイント・リンク切れシンボリックリンクを厳格検証。Windows 予約デバイス名（`CON`/`NUL`/`COM1` 等）・代替データストリーム（`:`）・ZIP 内 Unix シンボリックリンクエントリをブロックし、上書き OFF 時は `FileMode.CreateNew`＋非上書き移動で競合上書きを防止。
- **P1-02（自動リトライのホワイトリスト構造化判定・安全停止保護）**: `TransferFailureKind` を導入し、`RetryExecutionResult`・`FailedTransferItem` に失敗種別と `NonRetryableOutcome` を構造化保持。言語依存のエラー文字列除外を廃止し、`FailureKind == TransientRetryable`・`NonRetryableOutcome == null`・`FatalAbortReason` なし・`UnexpectedWorkerExceptionCount == 0`・送信元サイズ不変・ジャーナル保留なしをすべて満たす一時障害のみ 1 回自動リトライを許可（`CommitStateUnknown`/`RecoveryRequired`/`ManualReviewRequired`/`DeferredReverifyExpired`/`Unclassified` 等は一切自動再試行しない）。
- **P2-01（自動リトライ待機中・実行中キャンセル時の初回転送結果保持）**: `FtpTransferEngine.BuildResultAfterAbortedAutoRetry()` を追加し、Windows（`MainForm.cs`）・macOS/Linux（`MainWindow.cs`）の双方で 1.5 秒待機中または再試行中にキャンセル・例外が発生しても初回転送の成功件数と未解決失敗項目を確実に結果一覧へ反映。
- **P2-02（自動リトライ後の性能レポート・バックアップ結果・例外数の完全統合）**: `TransferPerformanceReport.MergeWithAutoRetryReport()`（平均速度を加算せず合算時間・合算バイトから再算出し、`AutoRetryPerformanceReport` を別枠保持）および `MergeOneTimeAutoRetryResult()` を拡張し、`BackupSummary`（再試行時のバックアップ中断理由伝播含む）・`ScanErrorCount`・`UnexpectedWorkerExceptionCount`・`CanceledItems`・`FatalAbortReason` を漏れなく統合。
- **P2-03（ZIP 展開失敗・中断時の不完全ファイル残存防止）**: 全エントリ事前検証のうえ、新規フォルダは一時ステージングフォルダへ全件展開後に原子移動（失敗・キャンセル時はステージング削除のみ）、既存フォルダは各ファイルを一時ファイルへ完全展開してから置換（上書き失敗時も元ファイルを保護し既存フォルダ・既存ファイルは一切削除しない）。
- **P2-04（ZIP 展開容量上限・空きディスク検証・途中キャンセル・進捗・排他制御）**: 予定総容量上限（既定 16 GiB）・空きディスク容量事前確認・64 KB チャンクコピー中の実展開バイト監視（ZIP 爆弾防御）＆途中キャンセルを実装。Windows・macOS/Linux 双方に進捗／キャンセルダイアログと `_isLocalZipExtracting` 操作中ロックを追加し、重複展開・展開中フォルダの誤アップロードを防止。
- **P2-05（行選択の自動チェックと手動チェックの分離）**: `_autoCheckedLocalPaths` / `_autoCheckedRemotePaths` を導入し、通常クリックで別行へ移動した際は前の自動チェックのみ自動解除して無意識の蓄積を防止しつつ、チェックボックス直接クリックや全選択による明示的手動チェック・Ctrl/Shift 複数選択・`Esc`/解除はそのまま維持。
- **回帰テスト追加（`AutoCommand2Tests.cs` 計 29 `[Fact]`）**: リンク／ジャンクション／リンク切れ／予約名／ADS／ZIP 内リンク検証、実エンジン `ExecuteWithRetryDetailedAsync` からの安全停止分類＋ホワイトリスト判定、自動リトライ中断結果保持＆完全統合、ZIP 原子ロールバック・容量上限・途中キャンセルの 4 テストを追加。

## [2.5.1] - 2026-12-25

### ビルド修正（CS0117 `TransferJobKind.FileTransfer` 列挙子修正・テスト引数順修正・ローカルソート配置整理）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: `IsSafeForOneTimeUploadAutoRetry()`（L19332）の `TransferJobKind.File` 参照を正しい列挙子 `TransferJobKind.FileTransfer` へ修正し、`CS0117` コンパイルエラーを解消。
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**: `V250_LocalZipExtractor_UploadConfirmSettings_AndOneTimeAutoRetryPartition` 内の `TransferJob` 生成引数を明示名前付き引数（`RemotePath`, `LocalPath`, `Size`, `IsUpload`）へ修正。
- **`MainForm.cs`**: ローカル一覧の更新日時降順リセットを差分フィルタ切替ハンドラから本来の `LoadLocalDirectory()` へ配置修正。
- ジャーナル Schema 13・保全マニフェスト Schema 3・v2.5.0 の全機能およびテスト内容は維持。

## [2.5.0] - 2026-12-24

### 使い勝手大幅改善 5 項目 ＋ Auto-Command 2.0 最終安定化（v2.4.10 レビュー P2 全3件完了・Schema 13 / マニフェスト Schema 3 維持）
- **① 左ペイン（ローカル）を常に更新日時順（新しい順）で表示**: Windows 版（`MainForm.cs`）および macOS・Linux 版（`MainWindow.cs`）のローカル一覧の既定ソートを更新日時・降順へ統一し、フォルダ切替・更新時も常に新しいファイルが上部に並ぶよう改善。
- **② 行選択でチェックボックスを自動 ON**: ローカル／リモート双方の一覧でファイル・フォルダ行を選択すると左側のチェックボックスが自動で ON になるよう改善（チェックボックス直接クリックによる手動解除、`..` 親フォルダ除外、選択解除／`Esc`、Ctrl/Shift 複数選択と両立）。
- **③ アップロードエラー時の安全な 1 回自動リトライ**: 転送完了後に一時的な通信エラー等で失敗が残った場合、認証失敗・セキュリティ拒否・キャンセル・バックアップ中断・`ManualReview`/復旧保留・550 永続拒否・送信元不在等の安全停止項目を除外したうえで、1.5 秒待機後に最大 2 並列で 1 回だけ自動再試行する処理を追加（`FtpTransferEngine.PartitionSafeOneTimeAutoRetryUploadFailures` / `MergeOneTimeAutoRetryResult`）。
- **④ ローカル ZIP のその場展開（名前変更可・ファイル散乱防止）**: `LocalZipExtractor`（`src/FTPDX.Core/LocalZipExtractor.cs`）を新設し、ローカル一覧で `.zip` を右クリック →「ZIP をここに展開...」から展開可能に。親フォルダへの大量ファイル散乱を防ぐため常に指定サブフォルダ（既定＝ZIP名と同名、自由に変更可能）配下へ展開し、Zip Slip（`../` 脱出）防御・Shift_JIS (CP932) / UTF-8 両対応を実装。
- **⑤ アップロード前確認ダイアログの強化（既定 ON・ブックマーク名表示・省略設定保存）**: `AppSettings.ConfirmBeforeUpload`（既定 `true`、既存設定移行時も既定 ON）を追加。上書き候補ありなら「（ブックマーク名）に上書きアップロードしますが間違いありませんか？」、上書きなしなら「（ブックマーク名）にアップロードしますが間違いありませんか？」を表示し、「次回からこの確認を省略する（設定に保存）」チェックおよび転送設定パネルから ON/OFF 切替可能に（`StrictConfirm` 保護サーバーでは引き続き厳格確認を維持）。
- **v2.4.10 レビュー P2 全 3 件の修正**:
  - **P2-01**: `BoundedSmartMetadataCache.TryVerifyVersionAndExecuteLocked()` と `UploadBatchOptimizationContext.MarkDirectoryEnsuredWithOutcome()` により、Single-Flight 確認・フォールバック転送・事前作成の `MarkDirectoryEnsured` でも開始前世代トークンをキャッシュロック内で原子検証。
  - **P2-02**: ベンチマークで `ActualTransferredBytes`（転送カウンター実測値、0 は 0・未計測は `null`/`N/A`）と `VerifiedDataBytes`（SHA-256 照合容量）、および `PeakWorkingSetMiB` と `EndWorkingSetMiB` を完全分離。
  - **P2-03**: ベンチマーク実行ごとに実行 ID 付きの独立サブフォルダ（`v2.5.0_<日時>_<件数>files_<並列>w_<id>/results.csv` / `results.json`）を自動生成し、再実行時の過去結果上書きを防止（PowerShell / Shell 統一）。
- **回帰テスト追加（`AutoCommand2Tests.cs` 計 26 `[Fact]`）**: `MarkDirectoryEnsured` 世代トークン検証、ベンチマーク実転送量／照合量＆ピーク／終了メモリ分離、`LocalZipExtractor`（展開・改名・Zip Slip 遮断）・`ConfirmBeforeUpload` 移行・1 回自動リトライ仕分けのテスト 3 件を追加。

## [2.4.10] - 2026-12-24

### Auto-Command 2.0 最終安定化 ― 巨大フォルダ世代判定・再接続時 PreScan 無効化・ベンチマーク異常時精度確立（v2.4.9 レビュー P2 全3件対応・Schema 13 / マニフェスト Schema 3 維持）
- **P2-01（巨大ディレクトリ拒否時の世代確認と構造化結果）**: `MetadataCacheStoreOutcome`（`Stored` / `OversizedFresh` / `StaleGeneration`）および `BoundedSmartMetadataCache.TryStoreDirectoryListingWithOutcome()` を導入。100,000 件超の巨大一覧であっても必ずロック内で世代トークン・接続世代を先に検証し、`onAcceptedLocked` / `onInvalidatedLocked` によって `UploadBatchOptimizationContext` の `_ensuredDirGenerations` 更新・無効化とキャッシュ操作を同一ロック下で原子実行（累積カウンター `StaleStoreRejectionCount` 差分による失敗理由推定を完全廃止）。
- **P2-02（ワーカー再接続時の旧 PreScan 確認情報無効化・接続世代同期）**: `BoundedSmartMetadataCache.InvalidateScopeGeneration()` にサイト別最小有効接続世代 `_minValidGenerationBySite` を導入し、未格納の取得途中プローブも含めて旧接続世代を他サイトへ波及させず失効。`UploadBatchOptimizationContext.NotifyConnectionGenerationChanged()` を通常転送およびバックアップ双方の `onReconnectAttempt` へ接続し、再接続後に古い確認済みフラグや `parentDirGuaranteedAccessible` が残らないよう修正（サイト別無効化フィルタも厳格化）。
- **P2-03（ベンチマーク異常時の実測精度・原子的 JSON 保存・非 0 終了コード）**: `AutoCommand2Tests.cs` および `benchmarks/run_ftpdx_v2410_benchmark.ps1` / `.sh` で、タイムアウト・失敗時にも実経過時間・実サーバー受信コマンド数・プロセス実メモリを取得、未計測項目は `null` / `N/A`、実転送バイト数に基づく `MiB/s`、`UnprocessedCount`、`Sha256Status`（`Verified` / `Mismatch` / `Unverified`）を記録。JSON は `.tmp` 経由の原子的置換で保護し、全条件終了後に `Total/Succeeded/Failed/TimedOut` を出力して失敗があれば非 0 終了コードを返すよう修正。
- **回帰テスト追加（`AutoCommand2Tests.cs` 計 23 `[Fact]`）**: 100,005 件巨大フォルダ取得中無効化＆並列ワーカー非混同テスト、再接続時の旧 PreScan 確認情報失効＆進行中旧世代拒否＆他サイト分離＆16 並列再接続ストレステスト、ベンチマーク異常時メトリクス計算テストの 3 件を追加。

## [2.4.9] - 2026-12-24

### 模擬 FTP サーバー競合耐性強化・バックアップ接続オブザーバ解除・キャッシュ上限参照統一（全 905 Core テスト安定化・Schema 13 / マニフェスト Schema 3 維持）
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**:
  - `StartMiniLoopbackFtpServer` の `MLSD` / `LIST` / `MLST` / `SIZE` / `MDTM` で並列ワーカーが一時ファイルをリネーム／削除した直後に `FileInfo.Length` が `FileNotFoundException`（`IOException`）を送出して `150` 送出後に制御接続が切断・30 秒停滞または失敗していた競合を解消（`IOException` / `UnauthorizedAccessException` 保護、および `RNTO` / `DELE` / `RETR` の安全なプロトコル応答返却）。
  - `EPSV` コマンド（`229`）対応および `MLSD` / `LIST` / `STOR` / `RETR` におけるデータソケット・リスナーの `226` 送出前クローズを徹底。
  - ベンチマークスモーク失敗時に条件（`transferMode` / `backupOn` / `simDelayMs` / `ac2Mode`）・`res.Failures` 先頭エラー詳細・`FatalAbortReason` を必ず診断出力するよう改善。
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: `BackupExistingRemoteFilesBeforeUploadAsync()` で健全クライアントを再利用キューへ戻す際に `AttachWireCommandObservationObserver(null)` / `AttachWireCommandDetailObserver(null)` も解除し、フェーズ計測の混線を防止。
- **`src/FTPDX.Core/AutoCommand2Engine.cs`・`src/FTPDX.Core/TransferPerformanceEngine.cs`**: `BoundedSmartMetadataCache` へ `MaxDirectories` / `MaxTotalEntries` プロパティを公開し、`UploadBatchOptimizationContext.StoreExistingDirectoryListing()` が固定の `DefaultMaxTotalEntries` ではなくインスタンスの `_backingCache.MaxTotalEntries` と正確なトークン拒否判定を参照するよう統一。

## [2.4.8] - 2026-12-23

### Auto-Command 2.0 最終安定化 ― 新旧キャッシュ統合・ストリーミング計測・長時間 WAN ベンチマーク対応（v2.4.7 レビュー P2 全5件対応・Schema 13 / マニフェスト Schema 3 維持）
- **P2-01（旧 PreScan キャッシュと新 Smart Cache の統合・上限厳守）**: `UploadBatchOptimizationContext` の内部バックエンドを `BoundedSmartMetadataCache` へ統一し、メタデータの二重保持を撤廃。単一 100,000 件超の巨大フォルダ一覧は新旧双方で格納拒否し、個別ライブ検証へ安全フォールバック。
- **P2-02（サイト全体・サブツリー・Single-Flight の無効化統一）**: `UploadBatchOptimizationContext.InvalidateAll()` / `InvalidateSubtree()`、`BoundedSmartMetadataCache.InvalidateSubtree()`、およびアクティブ `AutoCommand2SessionContext` 追跡を追加。PreScan 開始前から旧キャッシュを追跡＋取得開始前トークン検証を適用し、サイト全体無効化・ディレクトリ削除／改名時の子階層無効化・Single-Flight 鮮度失効を完全統一。
- **P2-03（PreScan 実行前の観測ディレクトリ規模統計活用）**: 有界容量（1,024 件）・TTL 15 分の `SiteDirectoryScaleCache` を追加し、巨大フォルダ格納拒否時も含めて観測件数と一覧取得時間を記録。次回 PreScan 実行前に大規模疎フォルダの一覧取得を回避し、`scale:unknown`・既知規模・実行戦略／推奨戦略を明確区別。
- **P2-04（O(コマンド種別) ストリーミング通信計測・S3 Prefix 失敗の独立計上）**: PreScan / Backup のイベント蓄積 `ConcurrentQueue` を廃止し、`StreamingWireTelemetryAggregator` による発生時点の定数メモリ集計へ置換。S3 の `HEAD` 404 後に `PrefixHasAnyObjectAsync()` が例外を送出した場合も `S3_HEAD` を二重計上せず `S3_LIST_PREFIX:syn_500` として正確に記録。
- **P2-05（大量ファイルベンチマークの 120 秒制限解消・逐次保存・`N/A` 整合表記）**: `StartMiniLoopbackFtpServer` に設定可能タイムアウト（本格ベンチマーク時は自動算出または `FTPDX_BENCH_TIMEOUT_SECONDS` 指定）を導入。各試行完了ごとに CSV / JSON を逐次保存して途中終了時の結果消失を防止し、バックアップ対象なし条件（`NewUpload` / Backup OFF）は `N/A` / `null` として記録、`MeasuredNoopResponseMs`・`PeakWorkingSetMiB`・`RunStatus` を追加。
- **回帰テスト追加（`AutoCommand2Tests.cs` 計 20 `[Fact]`）**: 実 PreScan 経路の 100,005 件単一フォルダ上限テスト、サイト全体＆サブツリー＆PreScan 取得中＆Single-Flight 無効化テスト、`SiteDirectoryScaleCache` 事前判定＆TTL＆上限テスト、`StreamingWireTelemetryAggregator` 定数メモリ＆実 HTTP モックによる S3 `HEAD` 404＋Prefix 500 分離テストの 4 件を追加。

## [2.4.7] - 2026-12-23

### テストビルド修正（CS1061 `TransferPerformanceReport.PhaseWallDurations` プロパティ名修正）
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**: L1445〜1446 の `perf.PhaseDurations` 参照を正しいプロパティ名 `perf.PhaseWallDurations` へ修正し、`FTPDX.Core.Tests` の `CS1061` コンパイルエラーを解消（`FTPDX.Core`・ジャーナル Schema 13・マニフェスト Schema 3 は無変更）。

## [2.4.6] - 2026-12-22

### ビルド修正（CS0103 バッチキャッシュ変数の `try`/`finally` スコープ修正・`disposeClientAsync` 隔離ガード配置修正）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - `UploadPathsAsync()`・`ExecutePreparedJobsAsync()`・`RetryFailedItemsAsync()` の 3 箇所で、`batchOptCtx` および `batchAc2Cache` / `batchPreparedAc2Cache` / `batchRetryAc2Cache` の宣言を `try` ブロック外（`finally` から参照可能なスコープ）へ引き上げ。
  - `BackupExistingRemoteFilesBeforeUploadAsync()` 内の `disposeClientAsync` に誤配置されていた `autoCommand2Ctx.IsClientQuarantined(c)` ガードを元の `c.DisposeAsync()` へ戻し、本来の `ExecuteJobsAsync()` 内の `disposeClientAsync` へ正しく配置。
  - ジャーナル Schema 13・マニフェスト Schema 3・v2.4.4/v2.4.5 の機能およびテスト内容は維持。

## [2.4.5] - 2026-12-22

### ビルド修正（CS0051 `AutoCommand2SessionContext` のアクセス可能性整合）
- **`src/FTPDX.Core/AutoCommand2Engine.cs`**: `internal` 型 `IRemoteStorageClient` を引数に取る `QuarantineClientUntilCompleted()`（L1091）および `IsClientQuarantined()`（L1114）を `public` から `internal` へ変更し、`CS0051` コンパイルエラーを解消（`InternalsVisibleTo` により `FTPDX` / `FTPDX.Desktop` / `FTPDX.Core.Tests` から引き続き利用可能）。ジャーナル Schema 13・マニフェスト Schema 3・v2.4.4 の機能およびテスト内容は維持。

## [2.4.4] - 2026-12-22

### Auto-Command 2.0 安定化・計測精度確立・非 FTP 自己再帰不具合修正（v2.4.3 レビュー P2 全5件対応・Schema 13 / マニフェスト Schema 3 維持）
- **重大修正（`src/FTPDX.Core/RemoteStorageClients.cs`）**: `SftpRemoteStorageClient` / `WebDavRemoteStorageClient` / `S3RemoteStorageClient` の `EmitNonFtpProbeObservation()` 自己再帰（`StackOverflowException`）を解消し、各詳細オブザーバ呼び出しへ修正。
- **P2-01（Single-Flight 接続隔離と鮮度検証）**: `SingleFlightCoalescer` へ `onLeaderAbandonedWhileRunning` を追加し、キャンセル後 250ms 超過の接続を `AutoCommand2SessionContext.QuarantineClientUntilCompleted()` で隔離してプール返却・早期 `Dispose` を防止（完了後に非同期破棄）。`DirectoryEnsureCoalescer` の `isStillFresh` 検証を本番経路へ反映。
- **P2-02（巨大単一フォルダ拒否・管理辞書上限・バッチ無効化連携）**: `_maxTotalEntries` 超の単一ディレクトリ一覧を格納拒否（`OversizedListingRejectionCount`）、変更世代辞書 `_dirMutationVersions` の上限管理（既定 `16,384` 件＋`_versionEvictionEpoch`）、PreScan 取得開始前の `CacheVersionToken` キャプチャ、アクティブなバッチキャッシュのエンジン側追跡と変更／再読込／復旧時の無効化連携を実装。
- **P2-03（Adaptive Command Optimization 実処理連携）**: PreScan 判定前に既存観測 RTT と直近サイト失敗率を参照し、`ActualStrategyExecuted` / `ActualPreScanExecuted` を診断出力。未使用フラグ `EnableDownloadMetadataCaching` を整理。
- **P2-04（計測範囲・合成コード・S3 HEAD+Prefix 分離）**: `WireCommandObservation` へ `IsSyntheticStatusCode` と `Phase`（`PreScan` / `Backup` / `Transfer`）を追加し、S3 `HEAD`＋`PrefixHasAnyObjectAsync` を別計測（`S3_LIST_PREFIX`）・`FromSingleAtomicCommand = false` に修正。
- **P2-05（実用 WAN ベンチマーク拡張）**: 純粋 `NOOP` 計測の `MeasureControlNoopRttMsAsync()`（失敗時 `null`/`unmeasured`）、アップロード／ダウンロードの新規・上書き全 4 モード、Backup ON/OFF、工程別計測、反復時の `median`/`min`/`max`/`spread` 集計を `AutoCommand2Tests.cs` および `benchmarks/run_ftpdx_v244_benchmark.ps1` / `.sh` に実装。
- **回帰テスト追加（`AutoCommand2Tests.cs` 計 16 `[Fact]`）**: P2-01（遅延キャンセル隔離＆鮮度喪失）・P2-02（巨大単一フォルダ＆管理辞書上限＆取得中無効化）・P2-03（Adaptive 戦略＆`NOOP` RTT）・P2-04（合成コード・フェーズ別・単一/複数プローブ）を追加。

## [2.4.3] - 2026-12-22

### 上書き前バックアップおよび再バックアップ検証の 1-RTT 統合プローブ化（不要 `MDTM` / `SIZE` の完全削減・全 897 Core テスト PASS 対応）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**:
  - `BackupExistingRemoteFilesBeforeUploadAsync()` で Auto-Command 2.0 有効時に従来の 3 RTT（`CheckRemoteFileExistsThreeStateAsync`＋`GetFileSizeAsync`＋`GetModifiedTimeUtcAsync`）を 1 RTT の `ProbeRemoteFileMetadataAtomicAsync()` へ統合。MLST の `type` / `size` / `modify` が揃うサーバーではバックアップ事前確認時の不要な `SIZE` および `MDTM` 発行を完全に排除（属性欠落時のみ従来フォールバック）。
  - `VerifyOrRebackupBeforeOverwriteAsync()` の再バックアップ直後のメタデータ再照合にも 1 RTT の `ProbeRemoteFileMetadataAtomicAsync()` を適用（`MLST`＋`MDTM` の 2 RTT → 1 RTT へ短縮）。
- **`tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`**: ループバック模擬 FTP サーバーの `MLSD` / `LIST` / `RETR` でデータソケットを `226 Transfer complete` 送出前に明示クローズするよう整理し、CI テストの待機時間を短縮。

## [2.4.2] - 2026-12-22

### ビルド修正（CS0103 バッチキャッシュ変数スコープおよび `ExecuteJobsAsync` 引き渡し修正）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: `UploadPathsAsync()`・`ExecutePreparedJobsAsync()`・`RetryFailedItemsAsync()` の 3 箇所で、`BoundedSmartMetadataCache` 変数（`batchAc2Cache` / `batchPreparedAc2Cache` / `batchRetryAc2Cache`）を `try` ブロック外へ引き上げ、誤って `BackupExistingRemoteFilesBeforeUploadAsync()` へ渡されていた引数を本来の `ExecuteJobsAsync(..., batchSmartMetadataCache: ...)` へ正しく接続（全 3 OS ビルド通過・ジャーナル Schema 13 / マニフェスト Schema 3 維持）。

## [2.4.1] - 2026-12-22

### Auto-Command 2.0 安全性確立・計測精度向上・実測 WAN ベンチマーク完成（v2.4.0 レビュー P1×2・P2×6 全8件の完全修正・Schema 13 / マニフェスト Schema 3 維持）
- **P1-01（旧ファイル退避直前の最新統合プローブ化）**: `ExecuteSafeUploadCoreAsync()` で過去の `lastFreshPreSwapMainProbe` 再利用を完全廃止し、`MAIN -> OLD` 退避直前に最新の `ProbeMainMetadataAtomicAsync()` を必ず実行。存在・通常ファイル種別・最新サイズを 1 RTT で取得し、途中ディレクトリ置換やサイズ変化を確実に検知・保護。
- **P1-02（ダウンロード最終スキップ判定のライブ確認強制）**: `ShouldSkipSameSizeDownloadWithLiveRemoteSizeAsync` へ渡すサイズ照会から古いキャッシュ返却を完全除去し、毎回最新のサーバー状態（Auto-Command 2.0 ON 時は 1 RTT 統合プローブ）を確認して外部更新ファイルの見逃しスキップを根絶。
- **P2-01（Windows 版 Auto-Command 2.0 OFF 設定の再起動後反映）**: `MainForm.cs` 起動時に共通の `_engine.ApplyTransferSettings(_settings)` と `_chkAutoCommand2.Checked = _settings.EnableAutoCommand2` を適用し、`_chkAutoPipeline.CheckedChanged` に混入していた不要更新を除去、`SaveCurrentSettings()` へ保存を追加して Windows・macOS・Linux の設定動作を統一。
- **P2-02（原子的世代検証キャッシュ・全操作無効化・Single-Flight 接続寿命保護）**: `BoundedSmartMetadataCache` へ `CaptureStoreToken()`＋`TryStoreDirectoryListingIfVersionMatches()` および `ClearAll()` エポックを導入して無効化後の古い結果復活を遮断。転送バッチ単位のキャッシュ隔離・ワーカー再接続時の接続世代更新・手動削除／リネーム／フォルダ作成／一覧再読込／復旧時の即時無効化・`SingleFlightCoalescer` の `bindLeaderLifetime` による接続競合防止を実装。
- **P2-03（MLST `modify` 属性解析と不要 `MDTM` 削減）**: `FtpRemoteStorageClient.ParseRawMlstReply()` へ RFC 3659 UTC 時刻＋小数秒解析（`TryParseMlstModifyUtc`）を追加し、MLST 応答で必要属性が揃う場合の不要な `MDTM` 発行を排除（`TryExecuteRawMlstObjectInfoDetailedAsync` によりフォールバック時は `FromSingleAtomicCommand = false` を正確に記録）。
- **P2-04（Adaptive Command Optimization の実処理連動）**: `DetectActiveServerStructuredListingSupport()` により実際のサーバー対応機能・ディレクトリ規模を取得し、PreScan 実行判断（`PreferDirectoryListingPreScan`）および `DirectoryEnsureCoalescer` を実転送経路へ接続。
- **P2-05（通信コマンド送信数・応答数・完了応答数の厳密分離）**: `WireCommandObservation` により `Command:` 送信時点で `SentCount` を計上（未応答失敗コマンドも含む）、`150`＋`226` 等の複数応答を `ReplyCount` / `FinalReplyCount`・初期応答待ち／完了待ちへ分離。キャッシュ統計をバッチ単位の純増集計とし、OFF 時の誤計上を禁止。
- **P2-06（実用的な WAN ベンチマークエンジンとスクリプト完成）**: `benchmarks/run_ftpdx_v241_benchmark.ps1` / `.sh` から `FTPDX_BENCH_RUN=1` で起動し、RTT 0/1/10/30/50/100/200ms・任意ファイル数（534/1,000/10,000 等）・反復回数で実転送時間・実測 RTT・サーバー受信コマンド数・files/s・MiB/s・SHA-256 一致率を CSV/JSON 出力する実測エンジンを実装。
- **回帰テスト追加（`AutoCommand2Tests.cs` 計 12 `[Fact]`）**: P1-01（退避直前ディレクトリ置換・サイズ変化検知）、P1-02（100KB→200KB 外部更新時のスキップ防止）、P2-01/02/03/04/05（起動設定反映・原子的世代拒否・リーダー中断再選出・MLST `modify` 解析＆`MDTM`=0 検証・`STOR` 150/226 正確集計）、P2-06（WAN ベンチマークエンジン CSV/JSON 出力）を追加。

## [2.4.0] - 2026-12-22

### Auto-Command 2.0 ― 通信コマンド・ネットワーク往復回数の徹底最適化（Auto-Recovery 2.1・Schema 13 / マニフェスト Schema 3 完全維持）
- **新設 `src/FTPDX.Core/AutoCommand2Engine.cs`（8 大最適化機構を共通基盤として実装）**:
  - **Command Deduplication & PreSwap Optimization**: 全 5 プロトコル（FTP/FTPS 生 `MLST`・SFTP `LSTAT`・WebDAV `PROPFIND Depth:0`・Amazon S3 `HEAD`）で単一往復の `ProbeRemoteFileMetadataAtomicAsync()` を実装。`VerifyOrRebackupBeforeOverwriteAsync()`（3 RTT→1 RTT）、`ReadLiveOverwriteMetadataAsync()`、`RunPreSwapApprovalAndVerifyMainAsync()` → 二段階退避前サイズ確認、および事前 `GetInitialOriginalSizeAsync()` の重複プローブを安全に統合。
  - **Command Coalescing（`SingleFlightCoalescer<TKey, TValue>`）**: 複数ワーカーの同一親フォルダ一覧・フォルダ確認・メタデータ照会を 1 回に統合。単一ワーカーキャンセルの非波及、失敗の非キャッシュ、書込変更時の鮮度無効化を厳守。
  - **Bounded Smart Metadata Cache（`BoundedSmartMetadataCache`）**: ホスト・ポート・アカウント・プロトコル・`ResourceKey`・`SiteKey`・接続世代・WebDAV ベースパス・S3 バケット・リモートパスで厳密分離し、有界容量 LRU（既定 4,096 フォルダ / 100,000 エントリ）でメモリ無制限増加を防止。書込・削除・リネーム・切断・再接続時に即時無効化。
  - **Capability Optimization（`SiteCapabilityRegistry`）**: 接続世代単位で非対応コマンド（`MLST`・`HASH SHA-256`・`XSHA256` 等）を記憶し、`550` 不在／権限不足や `4xx` 一時障害を非対応と誤認しない厳格分類を実装。
  - **Adaptive Command Policy（`AdaptiveCommandPolicy`）**: 実測 RTT・フォルダ当たりファイル密度・サーバー対応機能・失敗率からバッチ一覧共有と個別統合プローブを自動選択。
  - **Performance Intelligence（実測テレメトリ強化）**: `FtpWireTelemetryLogger` と `TransferPerformanceMonitor` を拡張し、実プロトコルコマンド種別別の発行数・平均／累積応答時間・5xx コマンド:コード別内訳、および Auto-Command 2.0 の重複削減・同時統合・キャッシュヒット率・非対応省略・接続再利用・フォールバック・必須最新安全確認件数をレポート・JSON・AI 診断ログへ出力。
- **設定・UI 対応（Windows / macOS / Linux・日英両対応）**: `AppSettings`（`SettingsVersion = 9`・`EnableAutoCommand2` 既定 ON・明示 OFF 互換保持）と WinForms（`MainForm.cs`）・Avalonia（`MainWindow.cs`）の `⚡ Auto-Command 2.0` トグルを追加。OFF 時は従来 v2.3 系同等の安全通信経路へ切替。
- **安全性維持（非削減事項）**: 切替直前の最新不在確認（`EnsureMainStillAbsentBeforeFinalSwapAsync`）・公開後サイズ検証（`PostPublishVerify`）・削除／復元前の厳格な保全／バックアップ SHA-256 ガード・ジャーナル Schema 13・保全マニフェスト Schema 3・Auto-Recovery 2.1・Circuit Breaker は一切弱体化せず維持。
- **回帰テスト・設計書・ベンチマーク資産**: 新規 `tests/FTPDX.Core.Tests/AutoCommand2Tests.cs`（20 必須シナリオを網羅する 8 `[Fact]` テスト）、日英設計書 `docs/06_AUTO_COMMAND_2_DESIGN.md` / `docs/en/06_AUTO_COMMAND_2_DESIGN.md`、再現可能なベンチマークスクリプト `benchmarks/run_ftpdx_v240_benchmark.ps1` / `.sh` を同梱。

## [2.3.33] - 2026-12-21

### 保全履歴取得の限定保守修正（v2.3.32 レビュー P2 全2件の完全修正・Schema 13 / マニフェスト Schema 3 維持）
- **P2-01（保全ルート親階層および `ManifestPath` 参照先のリンク検証追加）**: 既存の `ValidateNoReparsePointFromRoot()` および `LinkTarget` 判定を用いた `ValidatePreservationPathNoReparsePointStrict()` を新設し、`LoadRetainedPreservationRecordsInternalDetailed()`（保全ルートより上位の親階層を含む全祖先チェック）および `VerifyPreservationManifestCore()`（マニフェスト参照先とその全親階層チェック）へ統合。macOS の許可済み OS システムリンク（`/var`・`/tmp`・`/etc`）や正当な非リンク移設フォルダの動作を維持しつつ、親階層リンクやリンクされたマニフェスト参照を安全に遮断。
- **P2-02（キー直接指定の履歴取得 API における WebDAV / S3 ストレージ境界判定統一）**: `EvaluateConnectionScopeDetailed()` のストレージ境界チェックを `connInfo != null` 限定から `TargetRequiresSiteKeyForStorageBoundary()`＋`TryExtractS3BucketFromSiteKey()` へ統一し、`LoadRetainedPreservationRecordsDetailed(hostFilter, resourceKeyFilter, siteKeyFilter)` 経由でも `FtpConnectionInfo` 経由と同一の判定を実施。`SiteKey` および検証済みマニフェスト双方を欠く WebDAV / S3 旧履歴は未特定（`UnverifiableMissingScope`）として別接続先詳細への混入を防止（未接続・明示全体診断は維持）。
- **回帰テスト追加（`AutoRecovery2Tests.cs` 計 113 件）**: 保全ルート親階層のシンボリックリンク／ジャンクション遮断＆正当な実フォルダ読込＆リンク経由マニフェスト拒否、およびキー直接指定 API（`hostFilter` / `resourceKeyFilter` / `siteKeyFilter`）での `SiteKey` 未記録 WebDAV・S3 旧履歴分離の 2 件を追加。

## [2.3.32] - 2026-12-21

### WebDAV 末尾空白ベースパス保全・保全フォルダ走査リンク防御・WebDAV/S3 異常履歴分離（v2.3.31 レビュー全3件の完全修正・Schema 13 / マニフェスト Schema 3 維持）
- **P1-01（WebDAV 末尾空白・空白のみベースパスの消失防止）**: `WebDavRemoteStorageClient.NormalizeWebDavBasePath()` からセグメント内空白を削る `.Trim()` を廃止し、`NormalizeWebDavBasePathUserInput()` および `ValidateWebDavBasePath()` を整備。`/project%20`（`/project `）・`/project%20%20`（`/project  `）・`/%20`（`/ `）がリクエスト URI（`BuildWebDavUri`）・`BuildSiteKey()`・正規パス・`BookmarkManager.HasSameConnectionIdentity()`・ブックマーク保存／再読込・Avalonia 詳細設定ダイアログすべてで一貫保持され、相対参照（`..`）や制御文字等の不正パスは接続・保存前に拒否（空白のみ入力や既存正常ブックマークとの互換維持）。
- **P2-01（保全フォルダ BFS 走査のシンボリックリンク／ジャンクション・ルート外参照防御）**: `LoadRetainedPreservationRecordsInternalDetailed()` へ既存の `IsReparsePointStrict()`・`IsPathUnderDirectory()`・`NormalizeDirectoryPathPreservingRoot()`・`IsAllowedOsSystemSymlink()` および `LinkTarget` 判定を統合。保全ルート・サブフォルダ・終了履歴ファイルのシンボリックリンク／ジャンクションや保全ルート外への脱出を走査入口で遮断し、除外したリンクのみを検証不能へ記録して正常な兄弟フォルダの探索を継続。
- **P2-02（`SiteKey` 未記録の WebDAV・S3 異常履歴の接続先未特定扱い）**: `TargetRequiresSiteKeyForStorageBoundary()` を導入し、`IsUnverifiableRecordScopedToTarget()` で WebDAV（ベースパス境界）および S3（バケット境界）については `ResourceKey` のみの一致で接続先範囲を確定しないよう修正。`SiteKey` 未記録かつマニフェスト異常の WebDAV・S3 履歴は接続先未特定として扱い、別ベースパス／別バケットの接続先別診断ログへ詳細パスが混入する経路を遮断（件数・種別要約表示および明示全体診断での詳細確認・FTP アカウント分離は維持）。
- **回帰テスト追加（`AutoRecovery2Tests.cs` 計 111 件）**: `/project%20`・`/project%20%20`・`/%20` の URI / SiteKey / 正規パス / ブックマーク往復一致、循環シンボリックリンク・ジャンクション＆保全ルート外リンクの遮断と健全兄弟フォルダ取得、`SiteKey` 未記録の WebDAV 異なるベースパス間および S3 異なるバケット間の異常履歴診断ログ分離の 3 件を追加。

## [2.3.31] - 2026-12-21

### WebDAV URL 二重エンコード・`host:port` 解析修正および保全履歴走査・診断ログ分離の強化（v2.3.30 レビュー全3件の完全修正・Schema 13 / マニフェスト Schema 3 維持）
- **P1-01（WebDAV URL パスの二重エンコード防止とスキームなし `host:port` / IPv6 の厳密解析）**:
  - `WebDavRemoteStorageClient.TryParseAndDecodeWebDavUrlPath()` を新設し、WebDAV URL の生パス部からセグメント単位で 1 回のみ安全デコードして内部非エンコード形式の `WebDavBasePath` へ変換（スペース `%20`・日本語・リテラル `%25` が `BuildWebDavUri()` で二重エンコードされないことを保証）。不正パーセント表記（`%ZZ` / 生 `%`）、エンコード済み区切り文字（`%2F` / `%5C`）、相対参照（`.` / `..`）は曖昧入力として接続・保存前に日英メッセージ（`msg.conn_invalid_webdav_url_path`）で拒否。
  - `FtpTransferEngine.TryParseSchemelessHostAndPort()` および IPv6 対応の `NormalizeHostOnly()` により、スキームなし `dav.example.com:8443`・`[::1]:8443`・`::1` を正確に解析し、明示ポート入力欄との矛盾を検出・ブロック（不正ポート・スキームなしパス混在は `msg.conn_invalid_host_port_input` で拒否、旧ブックマークは破壊せず互換維持）。
- **P2-01（保全履歴フォルダ走査の BFS 分離とルートフォルダ障害分類）**: `LoadRetainedPreservationRecordsInternalDetailed()` から一括の `Directory.GetFiles(..., SearchOption.AllDirectories)`・`Directory.Exists()`・空 `catch { }` を廃止し、ルートフォルダは `File.GetAttributes()` で不在・アクセス拒否・I/O 障害を分離、配下はフォルダ単位の BFS 走査で 1 つのサブフォルダ障害が兄弟・他フォルダの正常履歴取得を止めない構造へ改善。
- **P2-02（接続先未特定履歴の接続先別診断ログからの詳細パス保護）**: `UnverifiablePreservationHistoryItem.IsScopeConfirmedForConnection` と `ResolvedScopeDetail` を導入し、完了履歴とマニフェストの接続識別キー矛盾で無関係な別アカウントへ詳細パスが混入する経路を遮断。接続先別の `BuildAiRecoveryDiagnosticReport()` では接続先未特定の検証不能履歴について詳細パスを省略し件数・種別内訳のみを表示（未接続または `includeUnscopedUnverifiableDetails: true` の明示全体診断で詳細確認可能）。
- **回帰テスト追加（`AutoRecovery2Tests.cs` 計 108 件）**: WebDAV スペース・日本語・`%25` URL のリクエスト URI 非二重エンコード＆曖昧 URL 拒否＆`host:port` 矛盾＆IPv6 互換、1 サブフォルダアクセス拒否時の兄弟 4 フォルダ正常取得＆ルートアクセス拒否分類、接続キー矛盾・未特定履歴の別アカウント診断ログ非漏洩＆明示全体診断詳細出力の 3 件を追加。

## [2.3.30] - 2026-12-21

### 未接続・全体保全履歴取得時のマニフェスト異常分類修正（Core テスト全 877 件 PASS 対応）
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: `EvaluateConnectionScopeDetailed()` で接続先未指定（全体参照・未接続時の AI 診断ログ生成）の早期 return がマニフェスト検証をスキップしていた箇所を修正し、`ResolveCompletionRecordScopeKeysDetailed()` によりアクセス拒否（`AccessDenied`）・一時 I/O 障害（`TransientIoError`）・破損/矛盾（`ManifestCorrupt`）を `UnverifiableItems` へ正確に分類・報告するよう統一（マニフェスト不在 `ManifestMissing` は既存テスト互換どおり `MatchedUnverifiedManifestMissing` として保持）。

## [2.3.29] - 2026-12-21

### 接続設定・保全履歴表示の最終確定修正（v2.3.28 レビュー P1/P2 全3件の完全修正・Schema 13 / マニフェスト Schema 3 維持）
- **P1-01（ポート省略 URL・明示ルート URL の矛盾検出とブックマーク明示フラグ永続化）**: `ResolveConnectionInfoFromInputs()` でポートを省略した完全な URL（例: `https://dav.example.com/staging`）もスキーム標準ポート（443 / 80）と明示ポート入力欄（例: 8443）の矛盾を日英メッセージ（`msg.conn_conflict_url_default_port`）で検出し、`TryHasExplicitUrlRootPath()` により明示的なルート URL（`https://dav.example.com/`）と以前の明示ベースパス（例: `/production`）の矛盾もブロック。あわせて `FtpBookmark` に後方互換の nullable 明示フラグ（`PortExplicitlyConfigured` / `WebDavBasePathExplicitlyConfigured` / `S3UseHttpExplicitlyConfigured`）を追加し、明示 443・ルート `"/"`・S3 HTTPS（`S3UseHttp=false`）の意味と優先順位を保存・再読込後も維持（旧版ブックマークの `null` は既存規則で互換動作・`MainForm.cs` の S3 HTTP 切替時のプログラム的ポート更新も明示操作誤認を防止）。
- **P2-01（完全検証実行トークンのワンショット化）**: Windows（`MainForm.cs`）および macOS・Linux（`DesktopDialogs.cs`）の常駐変数 `activeVerifyRunToken` を廃止し、`refreshRetainedHistoryUi(oneShotFreshRunToken)` へ変更。完全検証完了直後の 1 回表示のみ実行トークンを渡し、その後の通常更新・キャンセル・異常時は常に `null` で評価することで、同サイズ・同更新日時の変更後でも過去の完全検証結果を「過去の完全検証（今回は内容未再検証）」として誠実に表示（削除・復元前の厳格ガード未変更）。
- **P2-02（履歴取得時の構造化マニフェスト障害分類と検証不能件数・理由の可視化）**: `CompletionScopeEvaluationKind`・`UnverifiablePreservationHistoryItem`・`RetainedPreservationLoadResult` および `LoadRetainedPreservationRecordsDetailed()` を追加し、履歴取得時の接続先照合でも `File.Exists()` 依存を廃止して `VerifyPreservationManifestMetadataOnlyWithStatusStrict()` を直接使用。本当の接続先不一致（`ExcludedDifferentConnection`）は別接続先へ一切混入させず、アクセス拒否・一時 I/O 障害・マニフェスト不整合・接続先未特定による検証不能履歴は正常履歴の読み込みを継続したうえで除外件数・内訳・理由を Windows・macOS・Linux の GUI と AI 診断ログへ明示表示。
- **回帰テスト追加（`AutoRecovery2Tests.cs` 計 105 件）**: 8443 明示→ポート省略 HTTPS URL 矛盾（日英）・明示 `/production`→明示ルート URL 矛盾・明示 443 / `"/"` / S3 HTTPS のブックマーク保存再読込維持、ワンショット実行トークン失効後の同サイズ・同更新日時変更時の過去キャッシュ降格表示、履歴取得時のマニフェスト排他ロック／権限拒否／破損の分類＆健全履歴継続＆別アカウント非混入の 3 件を追加。

## [2.3.28] - 2026-12-20

### 接続設定・保全履歴表示の最終限定修正（v2.3.27 レビュー P1/P2 全3件の完全修正・Schema 13 / マニフェスト Schema 3 維持）
- **P1-01（URL 明示標準ポート・明示ルート `/`・明示 HTTPS の矛盾検出と GUI 状態共有）**: `TryExtractExplicitUrlPort()` を新設して `Uri.IsDefaultPort` 制約を解消し、`https://dav.example.com:443/staging` や `http://...:80` のように標準ポート番号を明示した URL を正確に解析。あわせて Windows（`MainForm.cs`）と macOS・Linux（`MainWindow.cs`）共通の `FtpTransferEngine.ConnectionUiExplicitState` を導入し、ポート番号・WebDAV ルートベースパス `"/"`・S3 HTTPS（`S3UseHttp = false`）の明示設定と初期値／自動抽出を厳密分離。矛盾時は日英ローカライズ済みメッセージ（`msg.conn_conflict_*`）で接続・保存をブロックし、保存済みブックマークの整合性を維持。
- **P2-01（GUI 独自の完全検証キャッシュ廃止と最新メタデータ検証の一貫利用）**: `MainForm.cs` および `DesktopDialogs.cs` の独自キャッシュ `lastFreshVerifyResults` を廃止し、一覧更新時は常に Core 側の `EvaluatePreservationRecordMetadataFast(hr, activeVerifyRunToken)` を実行するよう修正。同一画面を開いたまま保全ファイルが削除・変更された場合も即座に欠損／再検証要を反映し、2 回目の完全検証を途中キャンセルした場合も 1 回目の結果を今回の検証済みとして誤表示せず「過去の完全検証（今回は内容未再検証）」へ正確に降格表示（大容量ファイルの同期読込なし・削除／復元前ガード未変更）。
- **P2-02（マニフェストおよび保全ファイルへのアクセス障害・一時 I/O 障害の正確な分類）**: `VerifyPreservationManifestCore()` と `ComputePreservedFilesStatFingerprint()` で `File.Exists()` による欠損誤分類を廃止し、直接ファイルオープン／`File.GetAttributes()` の OS 例外から `ManifestMissing`・`ManifestCorrupt`・`AccessDenied`・`TransientIoError`・`MissingPreservedFiles` を厳密分離。`VerifyPreservationManifestMetadataOnlyWithStatusStrict()` により 1 件のマニフェスト障害でも全件検証を止めず、削除・復元前の厳格ガードは引き続き安全側へ停止。
- **回帰テスト追加（`AutoRecovery2Tests.cs` 計 102 件）**: 8443→明示標準ポート 443 の URL 切替＆矛盾検出（日英）・明示 `"/"` と URL パスの矛盾・明示 S3 HTTPS と `http://` URL の矛盾・ブックマーク往復一致、完全検証後のファイル削除即時検知＆再検証途中キャンセル後の過去キャッシュ降格表示、マニフェスト欠損・JSON 破損・アクセス拒否／排他ロック（`AccessDenied` / `TransientIoError`）の厳密分類と厳格ガード維持の 3 件を追加。

## [2.3.27] - 2026-12-20

### 接続 URL 変更時の設定分離・保全検証キャッシュ表示改善・個別エラー耐性強化（v2.3.26 レビュー全3件の完全修正・Schema 13 / マニフェスト Schema 3 維持）
- **P1-01（URL 自動抽出設定と明示設定の厳密分離・矛盾ブロック）**: `FtpTransferEngine.ResolveConnectionInfoFromInputs()`（`ConnectionResolutionResult`）を新設し、WebDAV URL から自動抽出したベースパスや S3 HTTP URL から自動設定した `S3UseHttp` を利用者の明示設定と明確に分離。macOS/Linux（`MainWindow.cs`）の `SaveCurrentBookmarkAsync()` で編集画面側の `_advancedOptions` を自動抽出値で汚染しないよう修正し、ブックマーク保存後に別 URL（例: `/production` → `/staging`、`http://` → `https://`）へ変更しても旧接続設定が残らない構造へ統一。Windows（`MainForm.cs`）にも同一の明示フラグ追跡・`ApplyNormalizedConnectionInfoToBookmark()` 共通化・矛盾時の接続／保存ブロックと警告表示を適用。
- **P2-01（完全検証キャッシュの誠実な表示と検証中変更検知）**: `PreservationVerificationStatus` に `CachedPastFullSha256Verified` / `CachedPastContentHashMismatch` / `ReverificationRequired` / `FileChangedDuringVerification` を追加。キャッシュヒット時は「過去の完全検証: 内容SHA-256一致 (`yyyy-MM-dd HH:mm:ssZ` / 今回は内容未再検証)」と年月日付きで明示し、サイズ・更新日時変更時は「再検証が必要」を表示。完全検証前後でファイル状態を再比較して検証中の変更も検出（削除・復元前の完全ガード `VerifyFullCandidatePreservationManifestStrict()` は従来どおり完全検証を維持）。
- **P2-02（個別ファイルアクセス／I/O 障害での全件検証停止を根絶＋チャンク非同期キャンセル対応）**: `ComputePreservedFilesStatFingerprint()`・`EvaluatePreservationRecordMetadataFast()`・`VerifyPreservationRecordFullAsync()`・`VerifyRetainedPreservationRecordsFullAsync()` で欠損・アクセス拒否（`AccessDenied`）・一時 I/O 障害（`TransientIoError`）・内容不一致を個別結果へ分類し、1 件の異常で残余履歴の検証が止まらない構造へ改善。64 KiB チャンクの `IncrementalHash` 非同期読込により大容量ファイル検証途中のキャンセルへ即時応答し、Windows・macOS・Linux 双方の UI と AI 診断ログへ「検証済み / 過去検証 / 未検証 / 異常・検証不能」の内訳件数と例外安全処理を追加。
- **回帰テスト追加（`AutoRecovery2Tests.cs` 計 99 件）**: WebDAV `production`→`staging` 変更・S3 `http`→`https` 変更・明示ベースパス維持＆矛盾検出、同サイズ・同更新日時変更時の過去キャッシュ表示＆実削除ガード維持、1 件アクセス／I/O 異常時のバッチ継続検証＆512 KiB ファイルのチャンク途中キャンセルの 3 件を追加（534/528 件回帰テスト・既存全テスト維持）。

## [2.3.26] - 2026-12-20

### 接続設定・ブックマーク保存整合および保全履歴の非同期検証対応（v2.3.25 レビュー P1/P2 全4件の完全修正・Schema 13 / マニフェスト Schema 3 維持）
- **P1-01（macOS・Linux および Windows の URL 接続設定とブックマーク保存の完全統一）**: 共通正規化メソッド `FtpTransferEngine.NormalizeConnectionInfoFromInputs()`・`ApplyNormalizedConnectionInfoToBookmark()`・`CreateConnectionInfoFromBookmark()` を新設し、macOS/Linux（`MainWindow.cs`）および Windows（`MainForm.cs`）双方で `SaveCurrentBookmark*()` と `UpdateConnectionSecurityFlagsUi()` が正規化後の `info.Host` / `info.Port` / `info.WebDavBasePath` / `info.S3UseHttp` を一貫使用するよう修正。WebDAV の URL ベースパス抽出や S3 HTTP 判定がブックマーク保存・再読込・再接続後も確実に維持され、旧版ブックマークの明示設定も破壊しない。
- **P2-01（終了履歴と検証済みマニフェストの接続先常時照合＋入れ子 WebDAV 境界保護）**: `ResolveCompletionRecordScopeKeys()` で完了履歴に `ResourceKey` と `SiteKey` の双方が存在する場合でも早期 return せず、マニフェストが存在すれば検証済みスナップショット（Schema 3 は `OriginalSnapshotV3`）と常時照合して接続先矛盾を遮断。マニフェスト欠損時は履歴を破棄せず未検証扱いとし、また `SiteKey` 不在の旧 WebDAV 履歴は入れ子ベースパス（例：`/storage` と `/storage/customer`）誤混入防止のため前方一致のみで接続先を確定しない安全仕様へ統一。
- **P2-02（診断ログ・保全履歴画面の非ブロッキング軽量メタデータ検証と非同期キャンセル可能 SHA-256 検証）**: 高速・O(1) の `EvaluatePreservationRecordMetadataFast()`（マニフェスト整合＋PC ファイル存在・サイズ確認のみ、大容量ファイル読み込みゼロ）を通常の保全履歴画面および AI 診断ログ生成へ適用し、GUI スレッドの長時間ブロックを根絶。あわせてバックグラウンド実行・進捗通知・キャンセル対応の `VerifyRetainedPreservationRecordsFullAsync()` と「PC保全状態」列・「内容SHA-256を非同期検証」ボタンを Windows（WinForms）および macOS/Linux（Avalonia）双方の日英 UI へ追加（削除・復元前の完全ガード `VerifyFullCandidatePreservationManifestStrict()` は一切弱めず維持）。
- **P2-03（旧保全フォルダの `ホスト名:ポート` 形式互換検索）**: `DoesLegacyPreservationHostDirectoryMatch()` で URL スキームなしの `dav.example.com:8443` 由来フォルダ（`dav.example.com_8443` 等）も検索対象に含めつつ、最終判定は常に `ResourceKey` / `SiteKey` / マニフェスト照合で厳密分離。
- **回帰テスト追加（`AutoRecovery2Tests.cs` 計 96 件）**: WebDAV URL ベースパス＆S3 HTTP のブックマーク往復一致、終了履歴・マニフェスト不一致遮断＆入れ子 WebDAV 保護、軽量メタデータ検証の非読込性と非同期完全 SHA-256 検証・改変検知・キャンセル、`host:port` 旧保全フォルダ互換の 4 件を追加。

## [2.3.25] - 2026-12-20

### 保全履歴の検証・互換性・プロトコル正規化の最終完成（v2.3.24 レビュー P2 全3件の完全修正・Schema 13 / マニフェスト Schema 3 維持）
- **P2-01（旧マニフェストからの接続先補完に検証済みスナップショットを厳密使用）**: `VerifyFullCandidatePreservationManifestStrict()` および新設の `VerifyPreservationManifestMetadataOnlyStrict()` で、Schema 3 の外側重複メタデータ（`ResourceKey`・`RemotePath`・`OriginalJournalEntry`）が SHA-256 検証済みの `OriginalSnapshotV3` と矛盾していないか厳密照合するよう強化。`ResolveCompletionRecordScopeKeys()` でも Schema 3 は `OriginalSnapshotV3` のみを信頼根拠とし、完了履歴自身の `ResourceKey` / `SiteKey` の相互整合（`AreResourceKeyAndSiteKeyConsistent()`）を検証。接続先を確定できない履歴は別接続先へ一切混入させず、PC 側保全ファイルのみ欠損した履歴については検証済み／未検証を明確に区別表示。
- **P2-02（旧版 S3・WebDAV 仮想パスと現行正規パスの厳密区別）**: `ResolveRetainedPathForDisplay()`（`RetainedPathFormatKind`: `Direct` / `Canonical` / `LegacyVirtual` / `Unconfirmed`）を新設し、S3 バケット名や WebDAV ベースパスと同名のフォルダが配下に存在するケースでも、元対象 `RemotePath` の正規／仮想親ディレクトリおよび検証済みマニフェストとの照合により旧版仮想パスの誤変換（プレフィックス誤除去）を防止。形式を確定できない場合は無理に変換せず記録元パス＋`[形式未確認]` として安全表示。
- **P2-03（WebDAV・S3 の URL 形式／ホスト名形式の正規化統一と旧版フォルダ互換）**: `NormalizePreservationHostDirectoryName()` を `BuildResourceKey()` と同一のプロトコル別ホスト抽出規則へ統一し、Avalonia 版 `MainWindow.BuildConnectionInfoFromUi()` でも WinForms 版と同一の URL ホスト抽出を適用。履歴検索でも大文字混在フォルダ（`FTP.Example.Com`）に加え、旧版が生成した URL 形式フォルダ（`https___dav.example.com` 等）も漏れなく検出し、`ResourceKey` / `SiteKey` でアカウント・ポート・プロトコル・S3 バケット・WebDAV ベースパスを厳密分離。
- **回帰テスト追加（`AutoRecovery2Tests.cs` 計 92 件）**: Schema 3 外側重複メタデータ改ざん検出・`ResourceKey`/`SiteKey` 矛盾検出・未特定履歴の非混入・PC 保全ファイル欠損時の未検証表示、S3 バケット同名フォルダ＆WebDAV ベースパス同名フォルダの旧仮想パス非誤変換＆`Unconfirmed` 表示、WebDAV/S3 の URL 形式 vs ホスト名形式・旧版 URL フォルダ互換の 3 件を追加（既存 861 Core テスト・534/528 ファイル実 FTP テスト・Windows 固有 37 テスト全維持）。

## [2.3.24] - 2026-12-20

### macOS CI 528 ファイル中断再アップロード試験の非原子的保持整合（全 3 OS 861 件 PASS 対応）
- **`tests/FTPDX.Core.Tests/AutoRecovery2Tests.cs`**: `RealLoopbackFtp_528FileOverwrite_TwoStageNoOverwriteServer_WanLatency_CancelAndSameProcessReupload_NoManualRecovery_FullSha256()` で `RecoveryPreservationDirectoryOverride` をテスト専用一時フォルダへ隔離。あわせて Pass 1 のキャンセルが最終 `RNTO` 応答待機直前に重なり Pass 2 で第 2 段階の全候補保全（非原子的削除回避）が発動した場合でも、サーバー上の全 `*ftpdx*` ファイルが PC 側の検証済み保全マニフェストおよび `RetainedServerAuxiliaryPaths` に 100% 記録され未追跡残留が 0 件であることを厳密照合するよう修正。

## [2.3.23] - 2026-12-20

### 回帰テストログ文言整合（Core テスト全 861 件 PASS 対応）
- **`tests/FTPDX.Core.Tests/AutoRecovery2Tests.cs`**: v2.3.22（P2-01）で公開 Web 警告ログのラベルを `[Auto-Recovery 2.1 公開Web要確認警告]` へ統一したことに合わせ、`V2311_P1_02_PreservedAuxCleanup_RetainPolicyPreservesNonAtomicCandidate_AndPreDeleteDriftAbortsVerifiedDelete()` L6652 の期待文字列を整合。

## [2.3.22] - 2026-12-20

### 保全履歴管理の最終仕上げ（v2.3.21 レビュー P2 全3件の完全修正・Schema 13 / マニフェスト Schema 3 維持）
- **P2-01（ランダム名補助ファイルに対する公開 Web 要確認警告の統一）**: `IsWebSensitiveAuxiliaryPath(remotePath, originalTargetRemotePath)` および `IsUnderPublicWebDirectory()` を導入し、ランダム名（`._ftpdx_<guid>.ftpdxold`）の補助ファイルでも元の対象ファイル（`.php` / `.json` / `.env` / `.config` / `.yml` / `.xml` / `.htaccess` 等）および一般的な公開 Web ディレクトリ（`httpdocs` / `public_html` / `www` / `htdocs` 等）を併用して注意判定するよう修正。通常転送ログ・次回接続復旧ログ・AI 診断ログ・Windows（WinForms）・macOS / Linux（Avalonia）の保全履歴画面すべてに一貫反映（FTP 情報のみから Web 公開有無を断定しない文言へ統一・一括強制削除は禁止維持）。
- **P2-02（S3・WebDAV の保持候補パスを正規パス形式へ統一）**: `ExecuteSafeUploadCoreAsync()` で全候補保全後の新規 `OLD` を `RetainedServerAuxiliaryPaths` へ記録する際、仮想パス（`oldRemote`）ではなく既存復旧ジャーナルと同一の正規パス（`journal.OldRemotePath` / `ToCanonicalRemotePath()`）へ統一。UI 表示および診断ログ併記用に `FormatRetainedPathForDisplay()` を追加し、S3 バケット・WebDAV ベースパスを含めた厳密な一貫性と旧版履歴互換を両立。
- **P2-03（ホスト名フォルダの正規化と旧版大文字・小文字フォルダ検索互換）**: 共通正規化関数 `NormalizePreservationHostDirectoryName()`（トリム＋小文字化）を保全フォルダ作成・検索双方へ適用し、`LoadRetainedPreservationRecordsInternal()` では旧バージョンが大文字混在（例：`FTP.Example.Com`）で作成したフォルダも含め大文字・小文字区別の Linux / macOS 環境で漏れなく走査。旧版完了履歴のマニフェスト補完でも `VerifyFullCandidatePreservationManifestStrict()` による整合検証と接続先識別情報の矛盾検出を徹底。
- **回帰テスト追加（`AutoRecovery2Tests.cs` 計 89 件）**: ランダム名旧 PHP/JSON/.env と公開 Web ディレクトリ警告試験、S3・WebDAV 正規パス保持＆表示変換試験、大文字混在ホスト旧フォルダ取得・WebDAV 異なるベースパス分離・改ざん旧マニフェスト補完拒否試験の 3 件を追加（534 ファイル回帰テスト・既存 858 Core テスト・Windows 固有 37 テスト全維持）。

## [2.3.21] - 2026-12-20

### 回帰テスト表記整合（Core テスト全 858 件 PASS 対応）
- **`tests/FTPDX.Core.Tests/AutoRecovery2Tests.cs`**: v2.3.19（P2-02）で AI 診断ログ出力に `[履歴記録]` 区分タグを追加したことに合わせ、`V2318_P2_01_LoadRetainedPreservationRecords_AndAiDiagnosticReport_ExposeRetainedPathsWithWebExposureWarnings()` の期待文字列を `[公開Web注意] [履歴記録] /httpdocs/.index.php.0001.ftpdxold` へ整合。

## [2.3.20] - 2026-12-20

### GitHub Actions コンパイルエラー完全修正（.NET 10 ビルド対応）
- **`src/FTPDX.Core/FtpTransferEngine.cs`（CS0120 / CS0103 修正）**: `UploadFileAtomicSafeAsync()`（static メソッド）からインスタンスプロパティ `PreservedAuxCleanupPolicy` を直接参照していた箇所を引数 `preservedAuxCleanupPolicy` へ修正し、`ExecuteJobsAsync()` からインスタンス値を引き渡すよう接続。あわせて `ExecuteSafeUploadCoreAsync()` のシグネチャへ `preservedAuxCleanupPolicy` 引数を正しく追加。
- **`MainForm.cs` / `src/FTPDX.Desktop/DesktopDialogs.cs`（先行修正）**: 「PC 保全フォルダを開く」ボタンの `explorer.exe` 起動箇所にあった文字列クォート不備を `ProcessStartInfo.ArgumentList.Add(targetDir)` へ修正。

## [2.3.19] - 2026-12-20

### Auto-Recovery 2.1 最終安全性・保全履歴管理完成（v2.3.18 レビュー指摘 全4件の完全修正・Schema 13 維持）
- **P1-01（全候補保全後の新規 `OLD` への非原子的削除回避ポリシー統一適用）**: `ExecuteSafeUploadCoreAsync()`（通常実行）および `RecoverSinglePendingUploadCoreV2Async()`（次回接続時の自動復旧）の双方で、全候補保全から引き継いだ新規 `OLD` にも `ResolveEffectivePreservedAuxCleanupPolicy()` を統一適用。原子的条件付き削除を保証できない環境では自動削除せずサーバー上へ安全保持し `RetainedServerAuxiliaryPaths` と終了履歴へ永続記録（通常の再アップロードは妨げない）。明示的に `VerifiedCleanupForManagedAux` を選択した場合も、SHA-256 確認コールバック不在・`Unsupported`・取得不能を絶対に削除許可としない設計へ統一（通常の正常転送への追加処理なし）。
- **P2-01（復旧保留 0 件でも保全済み履歴を確認・整理できる 2 タブ GUI 対応）**: `FtpTransferEngine.CanOpenRecoveryOrPreservationDialog()` を追加し、Windows（WinForms `MainForm.cs`）および macOS・Linux（Avalonia `DesktopDialogs.cs`）の既存復旧確認画面へ「復旧保留 / 保全済み履歴」の 2 タブ構成を導入。復旧保留が 0 件でも保全済み履歴が存在すれば画面を開いて保全済み履歴タブを自動表示し、サーバー側保持候補（履歴記録）・公開 Web 注意区分・PC 保全先フォルダを開く操作・AI 診断ログコピーを利用可能（日英対応・一括強制削除は禁止）。
- **P2-02（保全履歴の `ResourceKey` / `SiteKey` 厳密分離と全件出力）**: `PreservationCompletionRecord` に後方互換の `ResourceKey` / `SiteKey` を記録し（旧版履歴は保全マニフェストから補完）、`LoadRetainedPreservationRecords(FtpConnectionInfo)` で同一ホスト内の別 FTP アカウント・ポート・プロトコル・S3 バケット・WebDAV ベースパスを完全分離。あわせて `BuildAiRecoveryDiagnosticReport()` の `.Take(50)` 省略を撤廃して全件出力とし、「履歴記録（現在のサーバー実在未確認）」であることを明記。
- **P2-03（`RemoveStrict()` 終了履歴ガードの生 JSON 厳密検証完成）**: `ValidatePreservationCompletionRecordForRemovalUnlocked()` で `JsonDocument` により必須プロパティ（`SchemaVersion` 1〜2、`FinalPhase`、`Outcome`、`PriorPreservedEntryId`、`LinkedUploadJournalId`、`RemotePath`、`ManifestPath`、`ManifestContentSha256`）の実在を検証し、`Outcome` 欠落時のデフォルト `Completed` 通過を遮断。さらにジャーナルに記録された `RetainedServerAuxiliaryPaths` が終了履歴へ漏れなく引き継がれていることも照合。
- **回帰テスト拡充（`AutoRecovery2Tests.cs` 計 86 件）**: 534 ファイルテストで 66 件（旧補助 34＋新規 `OLD` 32）の全追跡＋未追跡残留 0 件＋保持状態での後続通常再アップロード成功を検証したほか、新規 `OLD` 保持＆`Unsupported` 削除禁止テスト、保留 0 件での履歴表示・同一ホスト別アカウント＆別 S3 バケット分離・55 件全件出力テスト、`Outcome` 欠落・不正 `SchemaVersion`・保持パス欠落拒否テストを追加。

## [2.3.18] - 2026-12-20

### Auto-Recovery 2.1 最終安全性・保全管理仕上げ（v2.3.17 レビュー指摘 全6件の完全修正・Schema 13 維持）
- **P1-01（WebDAV / S3 の条件付き削除前提を撤廃）**: `ResolveEffectivePreservedAuxCleanupPolicy()` でプロトコル名のみを根拠に `VerifiedCleanupForManagedAux` を選択する処理を削除し、実際に条件付き削除のサーバー対応が確認された場合（`serverSupportsAtomicConditionalDelete == true`）のみ自動削除を許可。未確認環境では FTP/FTPS/SFTP と同様に WebDAV・S3 でも安全にサーバー上へ保持（`RetainOnServerWhenNonAtomic`）。
- **P1-02（全候補保全後の新規 `OLD` および新規出現 `MAIN` の保護徹底）**: 全候補保全から引き継いだアップロードにおいて、①新規 `OLD` 削除直前（通常実行および次回接続時の `ReuploadLinked` 自動復旧双方）にサーバー上 `OLD` の実サイズ・実 SHA-256 を保全済み `MAIN` と再照合し、退避後の外部変更（同サイズ異内容含む）を検知した場合は削除せず保護停止、②保全時点で `MAIN` 不在だったにもかかわらず切替直前に未保全の `MAIN` が出現した場合も無確認上書きせずロールバック／保護停止するよう修正（通常転送への追加処理なし）。
- **P2-01（サーバー上へ保持した補助候補の履歴確認と公開 Web 注意喚起）**: `FtpTransferEngine.LoadRetainedPreservationRecords()` と `IsWebSensitiveAuxiliaryPath()` を追加し、`BuildAiRecoveryDiagnosticReport()` および既存の復旧保留画面（WinForms `MainForm.cs`・Avalonia `DesktopDialogs.cs`）から保持済み候補の件数・全パス・PC 保全先・公開 Web 要注意ファイル（`.php` / `.json` / `.env` / `.config` 等）を確認できるよう整備（一括強制削除は禁止）。
- **P2-02（二段階切替の最終公開直前における復旧専用保全ガード追加）**: `ExecuteSafeUploadCoreAsync()` の二段階切替でも最終公開リネーム直前に通常バックアップ設定と独立した `IsLinkedPreservationIntactForEntry()` を検証し、PC 側保全データの消失・破損検知時は新ファイルを公開せず安全にロールバック復元するよう統一。
- **P2-03（`RemoveStrict()` 終了履歴ガードの厳密 JSON 内容検証化）**: `UploadRecoveryJournal.RemoveStrict()` で `preservation_completion.json` の存在確認だけでなく JSON を実際に解析し、`PriorPreservedEntryId`・`LinkedUploadJournalId`・`RemotePath`・`ManifestContentSha256`・`ManifestPath`・`FinalPhase`・`Outcome` の全一致を検証（空ファイル・破損 JSON・別エントリの終了履歴・ハッシュ不一致はすべて削除拒否）。
- **P2-04（旧保全マニフェスト 4 世代の固定 JSON フィクスチャ回帰テスト＋新規 4 テスト追加 / `AutoRecovery2Tests.cs` 計 83 件）**: `V2312_P2_01` で v2.3.8（Schema 1）・v2.3.9（Schema 2/V10）・v2.3.10（Schema 2/V11）・v2.3.11（Schema 2/V12）の全 4 形式の固定 JSON フィクスチャ検証＋改ざん拒否を追加し、さらに P1-02・P2-01・P2-02・P2-03 を直接検証する 4 件の回帰テストを追加。

## [2.3.17] - 2026-12-20

### macOS CI ハング対策・別 OS プロセス終了安全化・コンパイル警告 3 件解消
- **`.github/workflows/build-and-release.yml`**: `FTPDX.Core.Tests` 実行へ `--blame-hang-timeout 3m --blame-hang-dump-type none --logger "console;verbosity=normal"` を追加し、各テストのリアルタイム進行表示とハング発生時の該当テスト即時特定・安全打ち切りを有効化。
- **`tests/FTPDX.Core.Tests/AutoRecovery2Tests.cs`（macOS 別 OS プロセス試験の安全化）**: `V2311_RealOsProcessKillChildWorker` の待機時間を 2 分から 25 秒へ、`V2312_RealFtpUploadKillChildWorker` の `CancellationToken.None` を 30 秒の有界 `CancellationTokenSource` へ変更。親プロセス側も実際の `testhost` ワーカー PID を先に強制終了してから `dotnet` ラッパーを終了し、標準出力／標準エラーパイプを有界待機で確実に回収するよう修正。
- **`src/FTPDX.Core/FtpTransferEngine.cs`（警告 CS8601 / CS8604 解消）**: `TryExecuteFullCandidatePreservationReuploadCoreAsync()` 内の `entry.Id` / `entry.ResourceKey` / `entry.PreservationManifestSha256` に明示的な null 合体（`?? ""`）を適用し、ビルド警告 0 件を達成。

## [2.3.16] - 2026-12-20

### 並列全候補保全時の保全フォルダ名衝突バグ修正
- **`src/FTPDX.Core/FtpTransferEngine.cs`**: `TryExecuteFullCandidatePreservationReuploadCoreAsync()` の復旧専用保全ディレクトリ生成で `entry.Id` の先頭 12 文字のみを切り出していたため、共通プレフィックスを持つ複数エントリを 16 並列ワーカーが同一ミリ秒内に同時保全すると同一 `presDir` へ衝突し `preservation_manifest.json` が競合する問題を修正。サニタイズ済み末尾 ID（最大 16 文字）＋ 12 桁の GUID ノンスを必ず付与し、並列実行時のフォルダ衝突を構造的に根絶。

## [2.3.15] - 2026-12-20

### Windows（WinForms）・macOS・Linux（Avalonia）ビルドエラー完全修正
- **`MainForm.cs` / `src/FTPDX.Desktop/DesktopDialogs.cs`（CS0117 修正）**: 誤ったプロパティ名 `LocalizationManager.CurrentLanguage`（計 3 箇所）を正しい `LocalizationManager.CurrentCode` へ修正。
- **`src/FTPDX.Desktop/DesktopDialogs.cs`（CS1039 / CS1010 修正）**: `UpdateHintForEntry()` L827 の補間文字列内に混入していた生改行を `
` エスケープへ修正。

## [2.3.14] - 2026-12-20

### GitHub Actions 回帰テスト 7 件全解消・非準拠 FTP サーバー向け `HASH` 応答フォールバック強化
- **`RemoteStorageClients.cs`（非準拠 FTP サーバー耐性強化）**: `ProbeFtpSha256CoreAsync()` で `HASH` / `XSHA256` に対してハッシュ値を含まない `2xx`（例: `200 OK`）を返す非準拠 FTP サーバー・プロキシを `Unknown` ではなく `Unsupported` と分類するよう改善し、対象限定ダウンロードによる SHA-256 算出フォールバックへ安全に移行できるよう修正。
- **`AutoRecovery2Tests.cs`（CI 失敗 7 件＋警告 CS8604 の完全解消）**:
  - `V236` / `V237` / `V238` / `V2310` / `V2312` の各ループバックモック FTP サーバーを RFC 959 準拠（未知コマンド `502`、`NOOP` / `OPTS UTF8` 対応、`LIST` / `MLSD` / `RETR` / `cwd` 追跡補完）へ統一し、ハッシュ非対応時のダウンロード検証・`PrepareUploadBatchOptimizationPreScanAsync`・別 OS プロセス実 FTP 強制終了試験が正常完走するよう修正。
  - `V233_P1_01_OldContentMismatch...` Case 3（一時通信障害テスト）を v2.3.11 以降の正式ステータス `LocalBackupRecoveryStatus.TransientNetworkError` へ整合。
  - `V239_P2_03_RetriedAttempt_PropagatesLiveNewEpoch...` の擬似障害メッセージを通信障害キーワード（`connection reset`）へ整合し、Circuit Breaker 計上を正しく検証。
  - `WriteValidPreservationManifestV3()` の `entry.RemotePath ?? ""` による CS8604 警告を解消。

## [2.3.13] - 2026-12-20

### GitHub Actions ビルドエラー完全修正（.NET 10 コンパイル対応）
- **`UploadRecoveryJournal.cs`（CS1061 修正）**: 旧 Schema 8 / Schema 9 WAL 再生メソッド（`ApplyLegacyV8WalBeforeMigrationStrictUnlocked` / `ApplyLegacyV9WalBeforeMigrationStrictUnlocked`）に誤って混入していた上位スキーマ用プロパティ参照（`PriorStateBeforeManualReview` / `PreservationPhase`）を除去し、現行 Schema 13 の `ApplyWalIfPresentStrictUnlocked()` へ正しく移動。
- **`FtpTransferEngine.cs`（CS0165 / CS8601 修正）**: `ExecuteJobsAsync()` の `ManagedWorkerPoolSummary? transferPoolSummary = null;` を明示初期化して `finally` ブロック内の未割り当て参照エラーを解消。あわせて `entrySnapshotForManifest` 生成時の `Host` / `SiteKey` / `User` の null 許容警告（CS8601）を解消。
- **`AutoRecovery2Tests.cs`（CS9035 先行修正）**: `V2312_P2_03_ManualRestoreWithCorruptPreservationManifest_AbortsBeforeTouchingServer()` の `ManualRestoreRemoteOps` 初期化子に必須メンバー `GetVerifiedRemoteSizeAsync` を補完。

## [2.3.12] - 2026-12-20

### Auto-Recovery 2.1 最終統合・アップデート互換性確立（v2.3.11 レビュー指摘 全7件の完全修正）
- **P2-01（旧保全マニフェストの Schema 互換性修正・最優先）**: 不変 DTO `PreservationManifestOriginalSnapshotV3`（`RecoveryPreservationManifest.CurrentManifestSchemaVersion = 3`）を新設し、将来のジャーナル拡張で既存マニフェストの正規化 SHA-256 が変化しない設計へ刷新。あわせて `VerifyFullCandidatePreservationManifestStrict()` で v2.3.8（Schema 1 / V9）・v2.3.9（Schema 2 / V10）・v2.3.10（Schema 2 / V11）・v2.3.11（Schema 2 / V12）の過去マニフェストを作成時点の固定 DTO で厳密再計算して無損失検証（改ざん時は安全停止）。
- **P1-01（復旧専用保全ガードの全経路適用）**: `IsLinkedPreservationIntactForEntry()` を新設し、通常バックアップが OFF であっても全候補保全から引き継いだアップロードでは「最終切替直前」「`EnsureLocalBackupIntactOrProtectOldAsync`（旧退避削除直前）」「`DeleteOldAndVerifyGoneAsync`」「次回接続時の `ReuploadLinked` 自動復旧」の全経路で PC 側保全データの存在・サイズ・SHA-256・マニフェスト整合を必須検証（破損・消失時はサーバー旧版を削除せず保護）。
- **P1-02（非原子的削除ポリシーの本番適用と同サイズ異内容競合対策）**: `PreservedAuxCleanupPolicy.AutoByProtocol` を本番既定とし、`ResolveEffectivePreservedAuxCleanupPolicy()` で標準 FTP/FTPS/SFTP 等の非原子的プロトコルに対し自動的に `RetainOnServerWhenNonAtomic` を選択。保持した補助候補パスは `UploadJournalEntry.RetainedServerAuxiliaryPaths`（`SchemaVersion = 13`）および `preservation_completion.json` へ永続記録し、通常の再アップロードを妨げずに後から確認可能。`VerifiedCleanupForManagedAux` 側でもサイズ取得不能（`-1`）時の削除抑止、削除直前の同サイズ異内容 SHA-256 再確認、および完全な保全整合ガード（`File.Exists` 簡易確認の廃止）を徹底。
- **P2-02（保全終了履歴の全経路強制・Schema 12 → 13）**: `UploadRecoveryJournal.RemoveStrict()` に `preservation_completion.json` 実在ガードを組み込み、終了履歴未保存のままのジャーナル削除を構造的に禁止。`DirectSwapPending` 未完了一時清掃・公開後不完全撤去を含む全終了経路へ `TryWritePreservationOutcomeRecordStrict()` を統一し、終了結果（`Completed` / `RolledBack` / `Aborted` / `ManualResolved`）も実観測結果と `PriorStateBeforeManualReview` から正確に確定。固定 DTO `UploadJournalEntryV12` / `UploadJournalWalRecordV12` により Schema 6〜12 の WAL 互換を維持。
- **P2-03（手動復旧における保全検証の事前実行化）**: `ValidatePreservationBeforeManualServerMutationStrict()` を手動復旧全 5 経路のサーバー変更**前**へ統合。保全マニフェスト不整合時は破壊的変更（候補復元・削除）をサーバーへ触れる前に安全停止して非破壊操作（ローカル保存・全保持ロック解除）へ誘導。
- **P2-04（実転送ストリームからの SHA-256 算出）**: `HashingReadStream` を新設し、FTP/FTPS・SFTP・WebDAV・S3 の実アップロードストリームから送信バイト列そのものの SHA-256 を追加ファイル複製ゼロで算出（`IRemoteStorageClient.LastUploadedStreamSha256`）。ストリーム実測値が得られない経路では推測ハッシュを永続保存しない設計へ統一。
- **P2-05（障害注入・実 FTP 別 OS プロセス強制終了テスト拡充 / `AutoRecovery2Tests.cs` 計 79 件）**: 534 ファイルテストで本番 `AutoByProtocol`（`RetainedServerAuxiliaryPaths` 34 件一致＋未追跡残留ゼロ）を検証したほか、v2.3.9/v2.3.10 固定旧マニフェスト互換テスト、PC 保全データ消失保護テスト、削除直前の同サイズ異内容／サイズ取得不能ブロックテスト、`RemoveStrict` 構造ガード＆再試行後 `Completed` 維持テスト、手動復旧前破損検知テスト、`HashingReadStream` 単体テスト、実ループバック TCP FTP 転送を行う別 OS プロセスを切替後・OLD 削除直前に `Process.Kill` で強制終了して別プロセスから完全復旧＆実ストリーム `ExpectedNewSha256` 一致を検証する実プロセス試験、Schema 12→13 WAL 移行テストを追加。

## [2.3.11] - 2026-12-19

### Auto-Recovery 2.1 最終統合・安定化（v2.3.10 レビュー指摘 全7件の完全修正）
- **P2-01（期待 SHA-256 未記録・保存先欠落と内容不一致の完全分離・最優先）**: `LocalBackupRecoveryStatus` を 7 状態（`MatchedOriginal` / `PreservedDifferentVersion` / `ExpectedHashMissingUnverifiable` / `MissingBackupDestination` / `TransientNetworkError` / `TransientIoError` / `Failed`）へ拡張。`TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync()` で期待 SHA-256 が未記録かつサイズ一致のケースを `PreservedDifferentVersion`（`SizeOrContentMismatch`）と誤判定せず `ExpectedHashMissingUnverifiable` として安全保全し、保存先パス欠落も `MissingBackupDestination` として一時障害の無限リトライから分離して第 2 段階の全候補保全へ安全接続。
- **P1-01（全候補保全後の最終切替における MAIN 内容保護）**: `SafeUploadRemoteOps` へ `ResolveRemoteFileSha256ForPreservationAsync` を追加（`preservedHandover != null` 時のみ有効で通常転送の往復増ゼロ）。`ExecuteSafeUploadCoreAsync()` で直接切替直前の `MAIN` および二段階切替退避直後の `oldRemote` が保全済み `MAIN` のサイズ・SHA-256 と一致することを `AlwaysOverwrite` や通常バックアップ OFF にかかわらず厳格検証し、新規アップロード中の第三者改変を検知した場合はロールバック保護＋`ThirdPartyConcurrentModification` で停止。
- **P1-02（非原子的削除プロトコル向け補助候補ポリシーと削除直前遅延の極小化）**: `PreservedAuxCleanupPolicy`（`VerifiedCleanupForManagedAux` / `RetainOnServerWhenNonAtomic`）を導入。`VerifiedCleanupForManagedAux` では PC 側保全整合確認をサーバー SHA-256 検証より**前**へ移動し、検証〜削除間のローカルハッシュ計算遅延を排除＋削除直前サイズ再確認を追加。`RetainOnServerWhenNonAtomic` では標準 FTP 等の非原子的プロトコルで補助候補を削除せず保全維持（公開 Web フォルダの機密ソース拡張子には警告ログ出力）。
- **P2-02（`ReuploadLinked` の全終了経路履歴管理と Schema 11 → 12）**: `UploadJournalEntry.PriorPreservedEntryId` を追加（`SchemaVersion = 12`・固定 DTO `UploadJournalEntryV11` / `UploadJournalWalRecordV11` による Schema 6〜11 無損失 WAL 移行維持）し、`TryWritePreservationOutcomeRecordStrict()` で `Completed` / `RolledBack` / `Aborted` / `ManualResolved` を物理永続化（再読込検証付き）。正常完了・次回接続時の自動復旧・ロールバック・中断のすべてで `RemoveStrict` 前に記録し、保存失敗時はジャーナルを削除せず保護。
- **P2-03（手動復旧全 5 経路への保全トランザクション終了統合）**: `FinalizePreservationBeforeManualJournalRemovalStrict()` を新設し、手動復元・個別候補削除・本ファイル採用・全保持ロック解除・全候補不在クローズの全 5 経路で保全マニフェスト検証と `ManualResolved` 終了履歴の永続化を統一。
- **P2-04（`ExpectedNewSha256` と実転送内容の同一スナップショット保証）**: `ExecuteSafeUploadCoreAsync()` で転送開始前と `UploadTempAsync` 完了直後のローカルファイル `(Length, LastWriteTimeUtc, SHA-256)` を照合し、完全一致した場合のみ `journal.ExpectedNewSha256` へ記録（転送中の同サイズ異内容編集時は空文字のままにし誤ハッシュの永続化を防止）。
- **P2-05（実 OS プロセス強制終了＆再起動テスト・障害注入テスト拡充 / `AutoRecovery2Tests.cs` 計 70 件）**: 534 ファイルテストへ `LocalBackupRequirement.Required`（ハッシュなし・保存先なし含む）および全 32 件の `preservation_completion.json` 完全内容照合を追加。さらに別 OS プロセスを `dotnet vstest` で起動して `Process.Kill(entireProcessTree: true)` で強制終了後に別プロセスで復旧再開・完了履歴生成を検証する実プロセス試験を含む計 8 件（Child Worker 含む）の新規回帰テストを追加。

## [2.3.10] - 2026-12-19

### Auto-Recovery 2.1 全候補保全トランザクション完全統合・最終安定化（v2.3.9 レビュー指摘 全9件の完全修正）
- **P1-01（保全後の候補ごとの内容再検証と削除の一体化）**: `TryExecuteFullCandidatePreservationReuploadCoreAsync()` の `CleanupPending` で別ループだった一括検証と一括削除を統合し、補助候補 1 件ごとに「PC 側保全整合ガード＋最新サーバーサイズ・SHA-256 再検証→直後に削除」を一体化実行（標準 FTP では原子的条件付き削除を保証できないため、内容確認不能・不一致時は削除せず候補を保全維持）。
- **P1-02（全復旧経路への `PreservationPhase` 共通ガード適用）**: `UploadRecoveryJournal.IsActivePreservationTransaction()` を新設し、V1 復旧・V2 復旧・接続時自動復旧・手動一括復旧・手動復旧の全経路で進行中の保全トランザクション（`PreservationPending`〜`ReuploadPending`）を保護。通常復旧では読み取り専用の保全マニフェスト確認のみ行い、明示的な再アップロード再開まで変更・削除・解除を禁止。
- **P1-03（旧保全ジャーナルと新規アップロードの原子的引き継ぎ・`ReuploadLinked` / `Completed` 完結）**: `UploadRecoveryJournal.RegisterNewReplacingPreservedReuploadStrict()` を新設し、`ReuploadPending` の旧保全エントリを単一クロスプロセス Mutex・単一原子書き込みで新規アップロードエントリ（`PreservationPhase = ReuploadLinked`）へ直接置換（旧ジャーナル削除〜新ジャーナル登録間のクラッシュ消失区間をゼロ化）。再開時のサーバー状態再検証および転送完了時の `preservation_completion.json` 物理永続化（`PreservationTransactionPhase.Completed`）も実装。
- **P2-01（Schema 更新に伴う既存テスト固定値アサーションの修正と全移行テスト監査）**: `AutoRecovery2Tests.cs` のハードコード `Assert.Equal(9/10, CurrentSchemaVersion)` を入力旧 Schema と現行 `CurrentSchemaVersion` の比較へ修正し、Schema 6・7・8・9・10→11 の全移行および WAL 検証テストを統一。
- **P2-02（過去の期待新 SHA-256 と現在の再アップロード元の完全分離・Schema 10 → 11）**: `UploadJournalEntry.ExpectedNewSha256` を追加（`SchemaVersion = 11`・固定 `UploadJournalEntryV10` / `UploadJournalWalRecordV10` 無損失 WAL 移行付き、4MB 以下の通常アップロード開始時に軽量記録）。`TryRecoverBlockingEntryForReuploadAsync()` で現在の再アップロード元ファイルを過去の期待新ファイルとして流用する経路を廃止し、旧版由来 `OLD` 復元時のハッシュ必須判定も理由コード依存を撤廃して全過去 `ManualReviewRequired` へ統一。
- **P2-03（保全後の SHA-256 再検証へのサイズ比例タイムアウト予算適用）**: `ReadLiveServerCandidateSha256BoundedAsync()` を新設し、保全後のサーバー SHA-256 再検証（HASH 非対応時の限定ダウンロード比較含む）にもサイズ比例の専用予算を適用。内部予算超過はユーザーキャンセルと分離して `TransientDeferred` へ退避。
- **P2-04（再接続開始前のアクティブ Epoch 即時伝播）**: `ExecuteWithRetryDetailedAsync()` の `RunManagedReconnectStepAsync()` で再接続用リース取得直後・`await reconnect(ct)` 開始前に `onActiveAttemptEpochChanged` を発火させ、再接続自体が失敗した場合も新リース世代が即座に反映されるよう修正。
- **P2-05（SHA-256 `Unknown` / 取得不能と `ThirdPartyConcurrentModification` の完全分離）**: 保全後再検証で SHA-256 が `Unknown` / `Unsupported` / タイムアウト等で取得不能だった場合は `ThirdPartyConcurrentModification` にせず元の保護理由を保持したまま `TransientDeferred` へ退避し、次回からの第 2 段階救済が永久拒否されない構造へ修正（実測 SHA-256 の明確な不一致時のみ `ThirdPartyConcurrentModification`）。
- **P2-06（障害注入・統合回帰テストの拡充 / `AutoRecovery2Tests.cs` 計 61 件）**: クリア前の元 `OLD` / `TEMP` パス変数保持による削除検証修正、534 件テストでの `preservation_completion.json` 全 32 件確認に加え、候補ごとの削除前改変ブロック・接続時自動復旧からの進行中保全保護・`ReuploadPending` 再開時改変検知＆原子引き継ぎクラッシュ耐性・現/旧ソース同サイズ異内容分離・再接続失敗時新 Epoch 伝播・SHA-256 `Unknown`/タイムアウトからの復帰・16 並列ワーカーでの一括承認 1 回検証・Schema 10→11 WAL 移行の 8 件の新規テストを追加。

## [2.3.9] - 2026-12-19

### Auto-Recovery 2.1 全候補保全トランザクション統合・最終安定化（v2.3.8 レビュー指摘 全9件の完全修正）
- **P1-01（元ファイル消失保護の第2段階適用）**: `TryExecuteFullCandidatePreservationReuploadCoreAsync()` で `OriginalSize >= 0` かつ `MAIN`・`OLD` がともに不在の場合、`TEMP` の残存有無にかかわらず元ファイル消失疑いとして保護を維持するよう修正（第1段階の保護を迂回させない）。
- **P1-02（保全後・削除直前のサーバー内容 SHA-256 再検証）**: 補助候補削除・解除の直前にサーバー上の各候補のサイズおよび実 SHA-256（HASH 優先・非対応時は限定ダウンロード比較）を保全済み記録と再照合し、保全後の同サイズ異内容改変や第三者更新を検知した場合は削除・解除を即中止して `ThirdPartyConcurrentModification` として保護。
- **P1-03（構造化 `RecoveryContentMatch` による工程別 SHA-256 内容証明）**: `EvaluateLegacyMainContentStrictAsync()` へ `RecoveryContentMatch`（`MatchesOriginal` / `MatchesExpectedNew` / `MatchesBoth` / `Mismatch` / `Unverifiable` / `TransientError`）を導入。`Swapped` / `OldCleanupPending` では新ファイル一致を、`OldStagedConfirmed` / `RollbackPending` では元ファイル一致を厳密要求し、旧版由来 `OLD` 復元時も比較ハッシュ不在で無条件復元しないよう強化。
- **P1-04（全候補保全の物理永続化と再開可能トランザクション・Schema 9 → 10）**: 保全ファイル・マニフェスト双方に `Flush(flushToDisk: true)` を適用し、`VerifyFullCandidatePreservationManifestStrict()` で読み戻した内容から正規化 SHA-256 を再計算＋全保全ファイルの実 SHA-256 を再検証。`UploadJournalEntry` へ `PreservationPhase`（`PreservationPending` → `PreservationVerified` → `CleanupPending` → `ReuploadPending` → `Completed`）と `LinkedPriorPreservationManifestPath` を追加（`SchemaVersion = 10`）し、途中クラッシュ後の安全な再開と Schema 6/7/8/9 WAL 互換性を完全維持。
- **P2-01（既存バックアップ保護機構との競合解消）**: 通常の `IsJournalLocalBackupIntact()` を一切弱めず、独立した復旧専用保全ガード `VerifyFullCandidatePreservationForCandidateIntact()` を新設して第2段階の補助候補削除へ接続。`LocalBackupRequirement.Unknown` の旧版保留でも、全候補の物理保全・SHA-256 検証が完了していれば安全に `OLD` 清掃・再アップロードへ進めるよう解決。
- **P2-02（データ保全専用タイムアウト予算の分離）**: 第1段階の 20 秒予算から分離し、サイズ比例のデータ保全予算 `ComputePreservationDataTimeout()`（最小 60 秒〜最大 30 分）とメタデータ確認タイムアウト（8 秒）を独立管理。内部タイムアウトとユーザーキャンセルを分離し、内部期限超過時は `TransientDeferred` として遅延再検証キューへ退避。
- **P2-03（再試行単位の実 Epoch 伝播）**: `ExecuteWithRetryDetailedAsync()` に `onActiveAttemptEpochChanged` を追加し、初回・再試行・再接続ごとに現在試行のリース Epoch を `ExecuteJobsAsync()` へ動的伝播。新世代での再試行障害が旧世代と誤認されず正確に計上されるよう修正。
- **P2-04（全候補保全の明示承認・バッチ一括承認・Strict モード実統合）**: `overwritePolicy == null` を明示承認とみなす経路を廃止し、`UploadOverwritePolicy` へ `AllowFullCandidatePreservationReupload`・`ConfirmBatchPreservationReuploadAsync`（1 バッチ最大 1 回確認）・`ConfirmStrictServerMutationAsync` を追加して WinForms（`MainForm.cs`）・Avalonia（`MainWindow.cs`）および `TryRecoverBlockingEntryForReuploadAsync()` へ完全統合。
- **P2-05（障害注入回帰テストの大幅強化 / `AutoRecovery2Tests.cs` 計 53 件）**: 534 ファイルハッシュなしテストで `MAIN` / `OLD` / `TEMP` 全候補の SHA-256 とマニフェスト再計算検証を追加したほか、TEMP のみ残存保護・保全後 OLD 同サイズ異内容改変ブロック・工程不一致ハッシュ保護・OLD 保存途中キャンセル・マニフェスト保存前クラッシュ・マニフェスト破損検知・OLD 削除後クラッシュ再開・Schema 9→10 WAL 移行・大容量保全タイムアウト・再試行新 Epoch 伝播・Strict 承認／拒否の 7 件の新規回帰テストを追加。

## [2.3.8] - 2026-12-19

### Auto-Recovery 2.1 最終安定化・全候補保全型の再アップロード実装（v2.3.7 レビュー指摘 全7件の完全修正）
- **BUILD-01（新規接続ゲートの引数追加先修正）**: `CreateClient()` に誤って追加されていた `acquireCircuitBreakerLeaseAsync` / `onConnectCommunicationError` の 2 引数を削除し、本来の `ConnectWorkerWithRetryAsync()` へ正しく定義して `ConnectWorkerWithRetryStructuredCoreAsync()` へ受け渡すよう修正。
- **BUILD-02（遅延再検証キューの変数宣言順序修正）**: `TransferPerformanceEngine.cs` の `RunManagedWorkerPoolWithSlotAsync()` で `int remainingJobs = totalJobCount;` を `TryScheduleDeferredReverify()` ローカル関数より前へ移動。
- **P1-01（過去 `ManualReviewRequired` の SHA-256 内容証明を全解除・清掃経路へ徹底）**: `RecoverSinglePendingUploadCoreV2Async()` において、元工程が `Swapped`・`OldCleanupPending`（MAIN+OLD 並存および OLD 不在）・`OldStagedConfirmed`・`RollbackPending` のいずれであっても、過去の `ManualReviewRequired` 再評価時はサイズ一致のみで旧ファイル削除やロック解除へ進まず、共通の `VerifyLegacyMainContentStrictAsync()`（サーバー HASH または限定ダウンロード SHA-256 算出）を必須実行するよう統一（通常の正常転送への追加往復なし）。
- **P2-01（第2段階救済「全候補保全型の再アップロード」の実装）**: 過去の旧版保留等で比較可能な期待 SHA-256 が記録されておらず第1段階の自動内容証明が成立しない場合でも、利用者の明示的な上書き再アップロード時に限り、サーバー上に実在する `MAIN` / `OLD` / `TEMP` 全候補を PC 側の専用復旧保全フォルダ（`%APPDATA%\FTPDX
ecovery_preserved\<site>\<timestamp>_<id>\`）へダウンロードし、全件のサイズ・SHA-256 検証および `preservation_manifest.json` の原子的永続保存・再読込確認が完了した後にのみ所有権確認済みの補助候補清掃・ジャーナル解除・安全な2段階アップロードへ移行する `TryExecuteFullCandidatePreservationReuploadCoreAsync()` を実装。元ファイル消失疑い・第三者変更確定・内容不一致確定・ディレクトリ衝突・`.ftpdxcur` 残存・Strict モード未承認・空き容量不足・I/O 異常・通信切断・キャンセル時は一切削除・解除せず保護を維持。
- **P2-02（遅延再検証キューのジョブ単位期限管理）**: `RunManagedWorkerPoolWithSlotAsync()` の遅延待機期限を「ワーカープール開始時」基準から「各ジョブの最初の復旧待ち登録時刻（`FirstDeferredUtc`）」基準へ刷新し、登録・昇格・ドレインの全 3 経路で同一の期限判定ルールと正確な `remainingJobs` 管理を適用（120 秒超の長時間転送の 90 秒時点で発生した復旧待ちも 45 秒の個別予算で正常に再検証可能）。
- **P2-03（Auto-Turbo 旧世代状態通知の完全遮断と原子スナップショット）**: `RecoveryCircuitBreaker.CaptureSnapshot()`（`CircuitBreakerSnapshot`）を新設し、`AutoTurboConcurrencyController.ApplyCircuitBreakerState()` / `ApplyCircuitBreakerSnapshot()` で全状態共通の `_lastAppliedCircuitBreakerEpoch` を管理。`Closed` 復帰後に旧 Epoch の `Open` 通知が遅延到着しても内部状態を一切書き換えない完全 no-op とした。
- **P2-04（通信開始時 Epoch の完全伝播）**: 障害・スロットル通知時の `?? cb.Epoch` や `siteCircuitBreaker?.Epoch` による現在 Epoch 代用を全面廃止し、通信開始時に確定したリースまたは `recoveryStartEpoch` / `jobDispatchEpoch` / `entryCbEpoch` のみを伝播。
- **回帰テストの追加・整合化（`AutoRecovery2Tests.cs` / 計 46件）**: P1-01（`PriorStateBeforeManualReview` 4 種での同サイズ異内容保護）、P2-01（元 SHA-256 なし旧版 32 件を含む 534 ファイル全候補保全型再アップロード、および容量不足・I/O エラー・切断・キャンセル時の保護）、P2-02（120 秒転送中 90 秒時点発生の遅延再検証）、P2-03（`Closed` 復帰後の旧 Epoch `Open` 完全無視）、P2-04（実 `ExecuteWithRetryDetailedAsync` 経由の旧世代障害無効化）、および 30ms/100ms WAN・5/16/18/32 並列上限＋実測並列数検証を追加・整備。

## [2.3.7] - 2026-12-19

### Auto-Recovery 2.1 完全安定化（v2.3.6 レビュー指摘 全10件の根本修正）
- **BUILD-01（コンパイル阻害の解消と V1 復旧の独立安全化）**: `RecoverSinglePendingUploadCoreAsync()` に誤混入していた未定義変数（`isPriorManualReviewReevaluation` / `metrics`）を除去し、V1・V2 双方で独立して元ファイル消失保護が機能するよう修正。
- **P1-01（元ファイル消失疑い時の誤解除防止）**: `OriginalSize >= 0` で `MAIN` / `OLD` / `TEMP` がすべて不在の場合、V1・V2 双方で自動解決・ジャーナル削除を厳格禁止し、`ManualReviewRequired`（`AmbiguousServerState`）として保護継続（新規アップロード `OriginalSize < 0` と明確分離）。
- **P1-02（サイズ一致のみによる過去保留救済の禁止・SHA-256 内容証明の徹底）**: 過去の `ManualReviewRequired` 救済に `VerifyLegacyMainContentStrictAsync()` および `ResolveRemoteFileSha256StrictAsync()` を導入。リモート `HASH`/`XSHA256` 非対応サーバーでも対象ファイル限定のダウンロード算出（`ComputeRemoteFileSha256ByDownloadAsync`）により期待 SHA-256（バックアップまたは再アップロード元ローカルファイル）との厳密一致を検証。同サイズ・異内容の第三者改変や比較可能な信頼済みハッシュが存在しない場合はサイズ一致のみで解除せず保護継続（通常転送への追加往復なし）。
- **P2-01（新規ワーカー接続を含む全通常経路への Circuit Breaker 統一適用）**: `ConnectWorkerWithRetryStructuredCoreAsync` / `ConnectWorkerWithRetryAsync` / `ExecuteJobsAsync` へ共通通信許可ゲート `acquireCircuitBreakerLeaseAsync` を統合し、`Open` 状態中の新規ワーカー接続も抑止。`WaitGlobalThrottleTrackedAsync` も優先復旧継続中のタイムアウト通過を廃止。
- **P2-02（全通信障害通知への Epoch 引き継ぎ徹底）**: `FtpTransferEngine.cs` 内の全 `RecordFailure()` 呼び出しで事前取得 `expectedEpoch` を必須化し、親ワーカーリース保持時の再アップロード前検証でも `callerCircuitBreakerEpoch` 付きで障害通知を維持。
- **P2-03（Auto-Turbo 減速の Trip Epoch 一意冪等化）**: `AutoTurboConcurrencyController.ApplyCircuitBreakerState()` へ `circuitBreakerEpoch` と `_lastAppliedCircuitBreakerTripEpoch` を導入し、16・32 ワーカーから同時に `Open` 通知されてもロック内で厳密に 1 回だけ減速・集計。
- **P2-04（通常ファイル実在時のサイズ取得 `-2` を一時障害として自動回復）**: `ProbeVerifiedSizeWithBoundedReverifyAsync()` で `sz == -2` かつ `SafeProbeAsync` が通常ファイル `Exists` を確認した場合は `TransientError`（`SizeVerificationUnavailable`）＋ `NextReverifyAfterUtc` 設定として自動再確認可能状態を維持。
- **P2-05（ローカルバックアップ再取得失敗の 5 状態原因別分類）**: `LocalBackupRecoveryStatus` に `TransientNetworkError`・`TransientIoError` を追加し、一時障害時は `Swapped` / `OldCleanupPending` / `OldStagedConfirmed` の元工程を維持して自動再検証へ接続（`PreservedDifferentVersion` / `Failed` は旧ファイルを厳格保護）。
- **P2-06（全 46 箇所の `ManualReviewRequired` 代入を `TransitionToManualReview` へ横断統一）**: V1 復旧・V2 復旧・手動復元・通常転送の全経路で元工程（`PriorStateBeforeManualReview`）と理由コード・ブロック理由の保存を統一し、次フェーズ進行時の `ClearManualReviewMetadata()` を追加。
- **P2-07（`NextReverifyAfterUtc` に基づく実遅延再検証キューの実装）**: `RunManagedWorkerPoolWithSlotAsync()` に重複防止・総待機上限・キャンセル対応の遅延再検証キューを実装。`TransientDeferred` 時に例外を投げずワーカーと接続を即座に他の正常ファイルへ解放し、予定時刻到来後に自動再投入。転送完了時に「通信/その他失敗」「遅延再検証キュー投入」「恒久保護停止(ManualReview)」を分離ログ出力。
- **回帰テスト 8件追加（`AutoRecovery2Tests.cs` / 計 40件）**: P1-01（全候補不在保護）、P1-02（同サイズ異内容拒否・ハッシュ不在拒否・限定ダウンロード SHA-256 救済）、P2-01（Open 時新規接続 0 回抑止）、P2-03（32 並列同時トリップ 1 回減速）、P2-04（サイズ `-2` 一時障害からの自動回復）、P2-05（バックアップ再取得一時障害からの自動回復）、P2-07（遅延再検証キューの正常ファイル優先＋自動再実行）、100ms WAN 遅延＋421＋途中切断・16 並列実 FTP テストを追加。

## [2.3.6] - 2026-12-19

### Auto-Recovery 2.1（旧版復旧保留の自動救済＋「復旧保留の確認・解決」画面の大幅簡素化）
- **旧バージョン由来を含む過去 `ManualReviewRequired` の現在状態ベース安全救済（`FtpTransferEngine.cs`）**: 「読み取り専用の再検証許可」と「サーバー変更／解除許可」を分離。`UnspecifiedLegacy`・`None`・`AmbiguousServerState`・`LocalBackupVerificationFailed` 等を停止理由コードだけで門前払いせず、最新サーバー状態（MAIN/OLD/TEMP/CUR・サイズ・所有権・SHA-256・ローカルバックアップ）を照合し、①本ファイルが無傷（元サイズまたはバックアップ安全な期待新サイズ）で旧退避なし、②本ファイル不在かつ整合確認済み旧退避ファイルあり（安全復元）、③新規アップロードで全ファイル不在のいずれかが証明できた場合に自動で安全解決（および自一時ファイルの清掃）を実施。第三者変更・ディレクトリ衝突・`.ftpdxcur` 存在・未確定の MAIN+OLD 並存などの真に危険な状態は従来どおり厳格保護。
- **元の復旧工程とブロック理由の独立永続管理（`UploadRecoveryJournal.cs` Schema 8 → 9）**: `PriorStateBeforeManualReview`・`LastVerifiedServerSummary`・`ManualReviewBlockingReason` を追加し、`TransitionToManualReview()` により `ExecuteSafeUploadCoreAsync` 全 12 箇所の理由コード設定漏れと元工程消失を根絶。Schema 6・7・8 の固定 DTO およびハッシュチェーン付き未反映 WAL の無損失検証・再生移行を完全維持。
- **再アップロード前オンデマンド検証の一時障害退避（`FtpTransferEngine.cs`）**: `TryRecoverBlockingEntryForReuploadAsync()` を 3 状態（`Cleared` / `TransientDeferred` / `StillBlocked`）へ拡張し、一時的な通信障害時は恒久失敗にせずリトライ経路へ戻して他ファイルの転送を継続。
- **「コマンド → 復旧保留の確認・解決...」画面の大幅簡素化（`MainForm.cs` / `DesktopDialogs.cs` 両対応）**: 迷いやすかった 8 個の並列ボタンを **`① 安全に一括自動復旧`**・**`② 全件の状態を再検証`**・**`詳細・個別操作 ▾`**（既存 7 操作をドロップダウン集約）・**`AI診断ログをコピー`**・**`閉じる`** の 5 ボタン構成へ刷新。一覧と詳細欄に停止理由コード＋わかりやすい日本語／英語説明、元工程、最新サーバー状態、自動復旧できない具体的理由を表示（一括強制削除や無確認ロック解除は禁止）。
- **構造化診断ログと実機再現回帰テストの追加（`AutoRecovery2Tests.cs` / 計 32 件）**: 停止理由別内訳ログ出力と AI 相談用診断レポート生成を追加。旧版 Schema 6 由来の `ManualReviewRequired` 32 件が存在する状態から 534 ファイルを実ループバック FTP へアップロードし、手動操作なしで全 534 件成功・失敗 0・新旧バックアップ SHA-256 一致・アプリ再起動後の再アップロード・バックアップ ON/OFF・Auto-Turbo ON/OFF・5/16/18/32 並列・危険ケース保護・Schema 8→9 未反映 WAL 移行を検証するテストを追加。

## [2.3.5] - 2026-12-19

### Auto-Recovery 2.0 徹底監査・最終ハードニング（潜在デッドロック・並行境界バグ 6件の修正）
- **Half-Open プローブ自己デッドロックの根絶（`FtpTransferEngine.cs`）**: `ExecuteJobsAsync()` の初回通信許可リース所有権を `initialCircuitBreakerLease` 経由で `ExecuteWithRetryDetailedAsync()` の初回試行スコープへ移管し、非 Circuit-Breaker 例外や再接続遷移の前に必ず初回リースを解放するよう構造修正。あわせて `TryRecoverBlockingEntryForReuploadAsync()` へ `callerHoldsCircuitBreakerLease` を導入し、Half-Open 枠保持中の再入リース待機によるタイムアウト／競合を解消。
- **Circuit Breaker 旧世代（Stale Epoch）失敗の完全遮断とクールダウン指数リセット（`AutoRecovery2Engine.cs`）**: `RecordFailure(cause, expectedEpoch)` で `expectedEpoch != _epoch` の旧世代遅延失敗を状態にかかわらず無視するよう統一し、回復確認中の `Half-Open` 誤再オープンや回復済み `Closed` の汚染を防止。あわせて指数バックオフ用カウンタ（`_consecutiveTrips`）を診断累計（`TripCount`）から分離し、正常復帰時にクールダウンを初期値へリセット。また 421/429/503 発生時の二重カウントおよびスキップジョブによる Half-Open 誤解除も解消。
- **Auto-Turbo `ApplyCircuitBreakerState` の冪等化（`TransferPerformanceEngine.cs`）**: 既に `Open` 状態かつ `!isFreshTrip` の重複ポーリング呼び出し時に並列上限が `8 → 4 → 2 → 1` へ連続半減し続けるバグを修正し、1 回のトリップにつき 1 回のみ安全減速するよう修正。
- **現行 Schema 8 WAL 再生の Enum 検証・null 正規化統一（`UploadRecoveryJournal.cs`）**: `ApplyWalIfPresentStrictUnlocked()` でも `TryParseJournalFile()` および Schema 6/7 移行 WAL 再生と同一の全 5 Enum 型検証・文字列正規化を適用。
- **`PendingStrictApproval` の Risky State 永続化統一（`UploadRecoveryJournal.cs`）**: `IsRiskyJournalEntry()` を新設し、`PendingStrictApproval == true` のエントリをキャッシュ集計・WAL バイパス・`SaveDocumentStrictUnlocked`（即時バックアップ＆`.gen` サイドカー確定）の全経路で一貫して保護対象化。
- **復旧ループ例外時の認証／セキュリティ例外の誤トリップ防止（`FtpTransferEngine.cs`）**: `RecoverPendingJournalEntriesAsync()` の catch 経路で `IsCommunicationCircuitBreakerError()` を適用し、認証エラー・証明書／ホスト鍵拒否による Circuit Breaker 誤トリップを遮断。
- **回帰テスト 5件追加（`AutoRecovery2Tests.cs` / 計 29件）**: Half-Open 非CB例外再試行の非デッドロック検証、旧世代遅延失敗遮断＆クールダウン指数リセット検証、`ApplyCircuitBreakerState` 冪等性検証、Schema 8 不正 Enum WAL の安全停止検証、スキップジョブによる Half-Open 枠解放・非クローズ検証を追加。

## [2.3.4] - 2026-12-19

### Auto-Recovery 2.0 最終安定化（v2.3.3 レビュー指摘 P2 3件の完全修正）
- **P2-01（Circuit Breaker と再接続制御の完全統一）**: `ExecuteWithRetryDetailedAsync()` において、例外発生後の通常再接続（`RunManagedReconnectStepAsync`）の前にも必ず `acquireCircuitBreakerLeaseForRetryAsync` で通信許可リースを取得し、Circuit Breaker `Open` 時は通常再接続そのものを実行せず安全に再配分するよう修正。取得したリースは次試行へ `carriedLease` として引き継ぎ、`finally` で確実に解放する構造へ統一。また再接続失敗時の通信例外も原因分類のうえ Circuit Breaker リースおよび監視コールバックへ通知するよう強化（既存ファイルの安全復元・ロールバック通信は優先維持）。
- **P2-02（構造化 SHA-256 照会 `ProbeRemoteFileSha256WithStatusAsync` の自動復旧統合）**: `AutoRecoveryRemoteOps` へ `ProbeRemoteFileSha256WithStatusAsync` を追加し、自動復旧（接続時・オンデマンド・再アップロード前）で `Succeeded` / `Unsupported` / `TransientError` / `Unknown` の 4 状態を厳格区別。不一致時は保護停止、一時障害・不明時は制限時間付き再確認および再確認待ち保留とし、`Unsupported` の場合のみ確認済み元サイズ・所有権・ローカルバックアップ保護による安全な代替確認へフォールバック（取得不能を内容一致とみなさない）。
- **P2-03（サイズ確認不能と実サイズ不一致の完全分離）**: `RecoverSinglePendingUploadCoreV2Async()` 内の全 8 箇所のサイズ検証を共通ヘルパー `ProbeVerifiedSizeWithBoundedReverifyAsync()` / `HandleUnverifiedRemoteSizeAsync()` へ統一。切替完了後の旧ファイル清掃（`Swapped` / `OldCleanupPending`）や復元済み本ファイル確認（`OldStagedConfirmed` / `RollbackPending`）等で一時的なサイズ取得不能（`-1` やタイムアウト・切断例外）が発生しても `SizeOrContentMismatch` へ誤昇格させず、元のジャーナル状態を維持した再確認待ちとして次回自動回復できるよう修正。
- **回帰テストの拡充**: Circuit Breaker `Open` 時の通常再接続 0 回抑止、再接続失敗時の原因分類と `Open` 遷移、構造化 SHA-256 照会の `Unsupported` / `TransientError` 再確認・保留 / 実不一致停止、切替完了後および復元後の一時サイズ取得不能からの回復テストを追加（既存 528 ファイル実 FTP テストおよび Schema 6・7・8 WAL 互換テストを維持）。

## [2.3.3] - 2026-12-19

### Auto-Recovery 2.0 最終安定化（v2.3.2 レビュー指摘 P1 1件・P2 4件の完全修正）
- **P1-01（旧ファイル内容不一致時の自動復元禁止）**: `TrySafeRestoreOldToMainAsync()` で `TryRecoverLocalBackupFromOldAsync()` の戻り値（`PreservedDifferentVersion` / `Failed` / `MatchedOriginal`）を厳格判定するよう修正。期待 SHA-256 との内容不一致（`PreservedDifferentVersion` またはサーバー側 `TryGetRemoteFileSha256Async` の不一致）を検出した場合はリネームせず `ManualReviewRequired` / `SizeOrContentMismatch` で全候補を保護し、通信障害による検証失敗（`Failed`）は一時保留として明確分離。
- **P2-01（Circuit Breaker 世代番号 Epoch 導入と再試行・再接続の通信抑止統合）**: `RecoveryCircuitBreaker` および `CircuitBreakerRequestLease` に単調増加する `Epoch` / `AcquiredEpoch` を導入し、障害発生前に開始された並列通信の遅延成功が新しい `Open` / `Half-Open` 状態を早期解除しない構造へ刷新。さらに `ExecuteWithRetryDetailedAsync` へ `acquireCircuitBreakerLeaseForRetryAsync` を統合し、既存ジョブ内部の再試行・再接続にも通信許可制御を適用（既存ファイルの安全確定・ロールバック処理は非抑止を維持）。
- **P2-02（Unknown 再確認時の正常新規接続への処理引き継ぎ）**: `UploadFileAtomicSafeAsync()` で `activeClient` を可変管理し、`CheckMainExistsWithFreshConnectionAsync` が確立した正常な新規接続で確定応答を得た場合、`replaceActiveClientAsync`（`WorkerClientSlot.ReplaceAsync`）経由でワーカー所有枠のまま旧異常接続を破棄して新規接続へ引き継ぎ、後続の最終 `RenameAsync`・`PostPublishVerify`・`DeleteOld` を同一の健全接続で一貫実行。
- **P2-03（Strict モード承認状態の独立管理と Schema 7 → 8 無損失 WAL 移行）**: `UploadJournalEntry` に `PendingStrictApproval` / `PendingStrictApprovalOperation` を追加（`SchemaVersion = 8`）し、Strict モードの承認待ちへ移行しても元の復旧状態（`Swapped` / `OldCleanupPending` / `OldStagedConfirmed` / `TempPendingCleanup` 等）を破壊しない構造へ刷新。旧版 Schema 6 および Schema 7 の固定 DTO・未反映 WAL ハッシュチェーン検証・再生移行を完全維持。
- **P2-04（復旧処理内の Unknown 原因分類・共通再確認の適用）**: `RecoverSinglePendingUploadCoreV2Async` に共通の時間差再検証ヘルパー `ProbeSinglePathWithBoundedReverifyAsync` と `RecordTransientUnknownPending` を導入し、復元直前・復元後の存在確認／サイズ照会で発生した一時的 `Unknown` を `ThirdPartyConcurrentModification` へ誤分類せず、元の復旧状態を保持した安全な再確認待ちとして管理。
- **回帰テストの追加**: P1-01（別版 SHA-256 不一致ブロック・一時障害分離）、P2-01（並列旧世代成功の無効化・再試行ゲート抑止）、P2-02（実ループバック FTP での異常接続破棄→健全接続引継による最終切替＋SHA-256 検証）、P2-03（Strict モード `Swapped` 状態保持・承認後清掃・Schema 7 未反映 WAL → Schema 8 移行）、P2-04（復元前 `Unknown` の一時保留→再試行自動復元）を追加。

## [2.3.2] - 2026-12-18

### Auto-Recovery 2.0 徹底安定化（v2.3.1 レビュー指摘 P1 1件・P2 7件の完全修正）
- **P1-01（リネーム前の OLD 整合性検証と直前 MAIN 不在確認の順序厳格化）**: `TrySafeRestoreOldToMainAsync()` の処理順序を「OLD 所有権・存在種別・リネーム前 `OriginalSize` 整合確認 → 必要バックアップ確認 → Strict 追加承認 → 直前の `MAIN` 最新不存在確認 → リネーム（応答喪失時も再検証） → 復元後整合確認」へ刷新し、破損・サイズ異常の退避ファイルを誤って本番復元するリスクを排除。
- **P2-01（Circuit Breaker 通信抑止・接続優先ゲートの実転送強制）**: `TryAcquireTransferDispatchGateAsync()` を導入し、接続優先復旧継続中または Circuit Breaker が `Open` / `Half-Open` ビジーの間は通常通信を開始せず余剰ワーカーの安全縮退または待機へ制御。
- **P2-02（障害信号分類・回復リセット・Half-Open 枠解放の厳密化）**: `CircuitBreakerRequestLease` を新設し、Half-Open 回復確認枠が成功・失敗・キャンセル・例外のすべてで確実に解放されるよう修正。`ExecuteWithRetryDetailedAsync` へ `onRetryableCommunicationError` を追加して非通信エラー・認証失敗・セキュリティ拒否・スキップを除外し、正常通信成功時は `Closed` 時も含め連続障害回数をリセット。
- **P2-03（Unknown 時の新規独立接続による再確認と自動減速連携）**: `EnsureMainStillAbsentBeforeFinalSwapAsync()` の 2 回目以降の再確認で異常接続を使い回さず `CheckMainExistsWithFreshConnectionAsync` による新規接続確認を実施し、通信障害由来の `Unknown` を `OnUnknownCommunicationFailure` 経由で Auto-Turbo 自動減速へ通知（認証・証明書・ホスト鍵拒否は即時伝播、Unknown の NotFound 扱いは厳禁）。
- **P2-04（OLD 復元成功状態の永続保存と清掃失敗耐性）**: `OLD -> MAIN` 復元成功直後に `OldRemotePath = ""`・`State = TempPendingCleanup`（または `Completed`）をジャーナルへ永続確定してから TEMP 清掃へ進み、直後の切断・クラッシュでも正常復元済みファイルが `ManualReviewRequired` へ逆戻りしないよう修正（ジャーナル保存前クラッシュ時の元サイズ整合検出にも対応）。
- **P2-05（通常キャンセル後の永続化と即時再アップロード回復）**: ユーザーキャンセル残存時の `UserCanceled = true` 永続保存を保証し、`UserCanceledIncomplete` を再アップロード前オンデマンド復旧の対象へ追加（キャンセル済み新規ファイルの自動公開は厳禁のまま安全清掃・OLD 復元を実施）。
- **P2-06（総制限時間・個別タイムアウト予算の貫徹）**: `TransferCancellationContext` へ `totalBudgetToken` 連結を追加し、復旧処理・再アップロード前オンデマンド復旧・最終切替直前再確認のすべてで各操作タイムアウトを残余時間内にキャップ。
- **P2-07（Strict モード承認待ち項目の GUI 再承認対応）**: `StrictModeApprovalRequired` を危険な `ManualReviewRequired` と分離し、GUI 等の承認コールバック付き復旧で再承認・所有権／対象パス再検証のうえ安全解決できるよう修正。
- **実機相当回帰テストの大幅拡充**: 直接上書きリネーム非対応 FTP サーバー（二段階切替強制）＋ 30ms WAN 遅延模擬 ＋ ローカルバックアップ v1 SHA-256 保護確認 ＋ 途中キャンセル ＋ 追加手動復旧なし即時再アップロード ＋ 全 528 ファイル v2 SHA-256 検証テスト、および P1-01 / P2-01〜P2-07 / 破損 WAL 保護テストを追加。

## [2.3.1] - 2026-12-18

### 重要修正（v2.3.0 レビュー指摘 P1 4件・P2 8件の完全修正）
- **P1-01（サイズ一致だけの TEMP 自動昇格を禁止）**: `RecoverSinglePendingUploadCoreV2Async` で本ファイル不在・一時ファイル残存時にサイズ一致のみで正式ファイルへ昇格する経路を廃止。ユーザーキャンセルを `UploadJournalEntry.UserCanceled` へ永続記録し、意図的に中断された未公開新規ファイルが次回接続時に誤公開されないよう保護。
- **P1-02（過去 `ManualReviewRequired` のサイズ一致のみによる OLD 削除を禁止）**: `ManualReviewReasonCode` を導入し、旧版由来（`UnspecifiedLegacy`）や理由不明・切替未確定状態の旧退避ファイル削除を厳格禁止。
- **P1-03（Schema 6 → 7 移行時の未反映 WAL 保護・再生）**: `UploadJournalWalRecordV6` と `ApplyLegacyV6WalBeforeMigrationStrictUnlocked` を実装し、旧版 v1.9.0〜v2.2.0 からのアップデート時に未反映 `recovery_journal.wal` の SHA-256 ハッシュチェーン検証・再生を完了してから Schema 7 へ無損失移行保存するよう修正。
- **P1-04（復元リネーム直前の最新不在再確認と復元後サイズ整合）**: `OLD -> MAIN` 復元直前に最新の `MAIN` 不在・`OLD` 存在を再検証し、第三者作成ファイルの上書きを防止。復元後も `OriginalSize` 整合を検証。
- **P2-01（`EnsureMainStillAbsentBeforeFinalSwapAsync` の Unknown 再検証統合）**: 通常アップロードの最終切替直前に `Unknown` が発生した場合、Auto-Recovery 2.0 の 16 分類＋制限時間付き指数バックオフ再検証を実行し、`NotFound` 確定時は安全に切替継続。
- **P2-02（再アップロード時のオンデマンド自動復旧統合）**: 同一パスに既存復旧保留がある場合の再アップロードで `TryRecoverBlockingEntryForReuploadAsync` を先行実行し、安全復旧成功後に通常アップロードへ自動移行。
- **P2-03 / P2-05（Auto-Turbo 並列減速・Circuit Breaker 実抑止・接続優先ゲートの実転送統合）**: `ExecuteJobsAsync` へサイト別 `RecoveryCircuitBreaker`・`ApplyCircuitBreakerState`・`SetRecoveryPriorityPaused`・`RecoveryConnectionPriorityGate` を統合し、Open 状態時は新規通信要求を実際に抑止・自動減速。
- **P2-04（安全な CancellationToken 分離の適用）**: `TransferCancellationContext` に `SafeRecoveryToken` を追加し、ユーザーキャンセル直後のクリティカル復元・保護区間と通常待機を分離。
- **P2-06（総制限時間・再確認予定時刻・再接続上限の強制管理）**: `TotalRecoveryTimeoutMs`・`PerOperationTimeoutMs`・`MaxReconnectAttempts`・`NextReverifyAfterUtc` によるスケジュール制御を実装。
- **P2-07（Strict モードのサーバー変更追加承認）**: `AutoRecoveryMode.Strict` では削除・リネーム等のサーバー変更直前に承認コールバックを必須とし、WinForms / Avalonia 双方の GUI へ確認ダイアログを接続。
- **P2-08（GUI オンデマンド復旧のライフサイクル管理）**: `MainForm.cs`・`MainWindow.cs` に二重起動防止・転送排他・セッション ID 一致確認・専用 `CancellationTokenSource`・アプリ終了時キャンセル連携を実装。
- **実ループバック FTP 528 ファイル統合テスト＋Schema 6 未反映 WAL 移行テスト追加**: `AutoRecovery2Tests.cs` に実 TCP FTP サーバー上での 528 ファイル上書き転送・途中キャンセル・同一プロセス再アップロード・全件 SHA-256 検証テストおよび Schema 6 + 未反映 WAL 移行テストを追加。

## [2.3.0] - 2026-12-18

### 追加・改善（Auto-Recovery 2.0：中断・再アップロード安定性の抜本強化）
- **Unknown 16分類・時間差再検証 (`AutoRecovery2Engine`)**: 528ファイル一括アップロードの中断・再アップロード検証で顕在化した通信断・421/429制限・応答欠落・内部タイムアウト等の Unknown 状態を16種に分類し、指数バックオフ付き時間差再検証を実施。早すぎる `ManualReviewRequired` 化を防止。
- **MAIN / OLD / TEMP 統合復旧ルールとメイン不在時間最小化**: `Standard`（既定）/ `Strict` モードを導入。`Standard` モードでは新規ファイルの完全一時ファイル昇格、サイズ整合確認済みの `DirectSwapPending` / `Swapped` / 残留 `.ftpdxold`・`.ftpdxtmp` の安全自動回収を行い、`OLD -> MAIN` 復元時の不在時間を最小化。`DirectoryConflict`・`.ftpdxcur`・`LocalBackupRequirement(Required/Unknown)`・S3 `DirectSwapPending` の安全不変条件は両モードで厳守。
- **CancellationToken 厳格分離 (`TransferCancellationContext`)**: ユーザー操作によるキャンセルと内部タイムアウト／接続切替による中断を分離し、内部中断をユーザーキャンセルや手動確認待ちと誤認しない設計へ刷新。
- **同一プロセス復旧・オンデマンド復旧・過去 `ManualReviewRequired` 安全再評価**: 再起動不要で同一プロセス内の中断エントリを即時復旧可能にし、GUI（Windows WinForms / macOS・Linux Avalonia Desktop）へ「Auto-Recovery 2.0 を今すぐ実行...」および `Auto-Recovery Strict` 切替を追加。
- **Circuit Breaker + Auto-Turbo 並列抑止 + 接続優先復旧 (`RecoveryCircuitBreaker` / `RecoveryConnectionPriorityGate`)**: 連続障害・421/Unknown バースト時に新規ワーカー投入を抑止して障害連鎖を防ぎ、復旧処理へサーバー接続枠を優先配分。
- **ジャーナル SchemaVersion 7 / 設定 SettingsVersion 8 無損失移行**: `UploadJournalEntryV6` 固定 DTO による SHA-256 検証付き無損失移行と WAL 3.0 互換性を維持。
- **パフォーマンス・AI診断ログ拡充＆528ファイル再現テスト**: `TransferPerformanceReport`（テキスト／JSON）へ `AutoRecovery2Diagnostics` を統合し、528ファイル中断・再アップロード再現テストを含む単体・回帰テスト（`AutoRecovery2Tests.cs`）を追加。

## [v2.2.0] - 2026-12-17 (Auto-Pipeline 次世代並列転送パイプラインエンジン実装 ＋ v2.1.0 レビュー指摘 P2 全 2 件・P3 1 件の完全修正)

### Fixed (v2.1.0 レビュー指摘 P2 全 2 件＋P3 1 件を先行完全修正)
- **【P2-01】実ワイヤ FTP コマンド送信数・応答受信数の累積計測へ刷新 (`RemoteStorageClients.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - FluentFTP 52.1.0 の直近 5 件リングバッファ (`LastReplies`) 依存を廃止し、公式 `IFtpLogger` 実装 (`FtpWireTelemetryLogger`) を `InnerClient.Logger` へ常時接続（接続ネゴシエーション後のクライアント差し替え時も引き継ぎ）。
  - 接続準備・ディレクトリ操作・転送・リネームの全コマンドを漏れなく累積計測し、送信コマンド数 (`WireFtpCommandCount`) と受信応答数 (`WireFtpReplyCount`：成功 1xx/2xx/3xx・一時エラー 4xx・恒久エラー 5xx を分離集計) をテキスト＆JSON へ出力。
- **【P2-02】Auto-Command の成功・不在・フォールバック・失敗を 8 項目へ厳密分離 (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`, `TransferPerformanceMonitor.cs`)**:
  - `AutoCommandEventKind` を新設し、`NoCheckAttempts` / `NoCheckSucceeded` / `NoCheckFallbacks` / `RawMlstAttempts` / `RawMlstSucceeded` / `RawMlstNotFound` / `RawMlstFallbacks` / `RawMlstFailed` を厳密集計（JSON: `autoCommandBreakdown`）。
- **【P3-01】WAL 3.0 巨大スクラッチバッファの即時解放 (`UploadRecoveryJournal.cs`)**:
  - `TryAppendWalMutationUnlocked()` の `finally` ブロックで `TrimOversizedWalScratchBuffersUnlocked()` を即時実行し、64 KB を超えた一時バッファが次回呼び出しまで残留しないよう改善。

### Added (Auto-Pipeline — 既存安全機構・原子的切替・バックアップ・復旧ジャーナルを 100% 維持)
- **【Auto-Pipeline コアエンジン新設】(`src/FTPDX.Core/AutoPipelineEngine.cs`, `FtpTransferEngine.cs`)**:
  - **6 ステージ構成 (`AutoPipelineCoordinator`)**: Discovery → Validation / Safety Barrier → Single-Flight Preparation → Bounded Transfer → Safe Commit → Completion Drain。
  - **Safety Barrier (`AutoPipelineSafetyBarrier`)**: 全体検証・衝突確認・上書き承認が必要な場合に、完了まで変更ステージ（MKD/STOR/RETR/RNTO/DELE）の開始を厳格遮断。
  - **Bounded Channel ＋ Backpressure (`BoundedPipelineJobQueue<TJob>`)**: 容量上限付きキュー（既定 256 件・バッチ 128 件）＋セッション ID 分離＋ジョブキー重複抑止＋未処理ジョブ安全回収 (`DrainRemainingForFallback`)。
  - **Single-Flight Directory Preparation (`SingleFlightDirectoryPreparer`)**: 同一フォルダの重複 MKD を 1 回に集約、親→子作成順を厳守し、親失敗時は配下サブツリーのみ安全停止（Amazon S3 は仮想ディレクトリ特性に基づき自動省略）。
  - **自動適用＆安全フォールバック (`AutoPipelinePolicy`)**: 既定 ON。ユーザー OFF・単一ジョブ・未解決パス衝突・サーバー過負荷 (`learnedServerCap <= 1`)・メモリ圧迫 (512 MB 以上) 時は自動で従来方式へ切替。
- **【詳細性能診断 全 20 項目】(`TransferPerformanceMonitor.cs`, `AutoPipelineEngine.cs`)**:
  - `AutoPipelineDiagnostics`（JSON: `autoPipeline`）で壁時計時間・累積時間・観測値を明確分離し、未計測項目は `null` / `未計測` で出力。
- **【GUI・設定・多言語・設計資料】(`AppSettings.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`, `docs/05_AUTO_PIPELINE_DESIGN.md`)**:
  - `AppSettings` v7 へ移行し `EnableAutoPipeline`（既定 ON）を追加。Windows (WinForms) と macOS/Linux (Avalonia) の双方へ `Auto-Pipeline` チェックボックス・ツールチップ・探索＆転送重複時の不定進捗表示を追加。
  - 設計資料 `docs/05_AUTO_PIPELINE_DESIGN.md`（日本語）および `docs/en/05_AUTO_PIPELINE_DESIGN.md`（英語）を新規作成。
- **【回帰・実ソケットテスト拡充】実ループバック FTP サーバーでの 5 件超ワイヤコマンド/応答実測一致・Auto-Command 8 項目分離・WAL 3.0 64 KB 即時トリム・探索/準備/転送の重複実行・Safety Barrier 変更遮断＆未確定ジョブ除外・Single-Flight MKD 重複排除＆親子順＆親失敗サブツリー停止・Bounded Queue 容量上限/Backpressure/600件無欠落/重複・旧セッション拒否・キャンセル/例外伝播・フォールバック二重転送防止・5 プロトコル判定・全 20 診断項目 `null` 区別・設定 v7 マイグレーション・実ループバック FTP サーバーでの Auto-Pipeline ON/OFF SHA-256 完全一致の 14 件を追加（計 809 実行ケース：3 OS Core 772 ケース ＋ Windows 37 ケース）**。

## [v2.1.0] - 2026-12-17 (Auto-Command & Auto-Journal WAL 3.0 メジャーリリース: FluentFTP 内部の重複 FileExists 往復を新規内部一時ファイル限定 FtpRemoteExists.NoCheck で安全削減・生 MLST 直接発行＆size= 軽量解析・実ワイヤ FTP 応答数計測・WAL 3.0 バッファ再利用＆直接 UTF-8 SHA-256 算出＆適応的コンパクション)

### Auto-Command & Auto-Journal (WAL 3.0) — 低遅延＆WAN 双方での 1 ファイルあたり処理徹底軽量化（安全性・原子的切替・復旧保証を 100% 維持）
- **【Auto-Command①：FluentFTP 内部の重複存在確認コマンド削減】(`RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**:
  - `IRemoteStorageClient.UploadTempFileFastAsync()` と厳格パスガード `FtpTransferEngine.IsFreshManagedInternalTempUploadPath()` を新設。
  - `BuildIndependentRemoteTempPath(..., ".ftpdxtmp")` で新規採番された 128bit GUID 内部一時ファイル（`._ftpdx_<32桁16進>.ftpdxtmp`）への初回送信時のみ FluentFTP 52.1.0 の `FtpRemoteExists.NoCheck` を適用し、従来の `FtpRemoteExists.Overwrite` が `STOR` 直前に内部発行していた重複 `FileExists` (`SIZE`/`MLST`/`NLST`) 往復を 1 ファイルあたり 1 往復削減（ユーザーファイルや `.ftpdxold`、フォールバック経路は常に `FtpRemoteExists.Overwrite` を維持）。
- **【Auto-Command②：生 `MLST` 直接発行＆RFC 3659 `size=` 軽量解析】(`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**:
  - `FtpRemoteStorageClient.ParseRawMlstReply()` に `size=` ファクト解析を追加（省略時は `-1` で安全フォールバック）。
  - `FtpTransferEngine.TryExecuteRawMlstObjectInfoAsync()` を新設し、`CheckRemoteFileExistsThreeStateFtpAsync()` および `VerifyRemoteFileKindAndSizeFtpAsync()` で FluentFTP の重量級 `GetObjectInfo()` を経由せず単一の生 `MLST` コマンドを直接発行・軽量解析（非標準 2xx 応答時のみ `GetObjectInfo()` へ安全フォールバック）。
- **【Auto-Command③：実ワイヤ FTP 応答数＆最適化ヒット数テレメトリ】(`RemoteStorageClients.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `InnerClient.LastReplies` から実測した `WireFtpReplyCount`・`AutoCommandNoCheckUploads`・`AutoCommandRawMlstHits` を `TransferDetailedDiagnostics` へ記録し、テキスト性能レポート（`Auto-Command：WireReplies=... / NoCheckUpload=... / RawMLST=...`）および JSON（`wireFtpReplyCount` / `autoCommandNoCheckUploads` / `autoCommandRawMlstHits`）へ出力。
- **【Auto-Journal (WAL 3.0)：バッファ再利用・直接 UTF-8 ハッシュ・適応的コンパクション】(`UploadRecoveryJournal.cs`)**:
  - 排他ロック保護下の再利用 `ArrayBufferWriter<byte>` 3 本＋`Utf8JsonWriter.Reset()`（64 KB 上限トリム付き）により、WAL 追記時の中間 `entryJson` 文字列・ハッシュ入力文字列・`byte[]` 確保を根絶。`Utf8Formatter`＋`SHA256.HashData(ReadOnlySpan<byte>, stackalloc byte[32])` で直接 UTF-8 ハッシュチェーンを算出（既存 WAL 形式と 100% バイト互換、ファイルハンドルは従来通り追記ごとに即クローズしクロスプロセス安全を維持）。
  - 適応的コンパクション閾値 (`ResolveEffectiveWalCompactionThreshold`) を導入し、稼働エントリ数 32 件以下の通常バッチでは 1,024 レコード毎（33 件以上は 256 件毎、異常／復旧保留状態およびバッチ終了時は即時コンパクション）へ最適化し、525〜10,000 ファイル転送時の途中全件 JSON 再書込を約 75% 削減。
- **【回帰・実ソケットテスト拡充】一時ファイルパス厳格ガード・実ループバック FTP サーバーでの `FtpRemoteExists.NoCheck` コマンド監査（`SIZE`/`MLST`/`NLST` 0 回証明）・実ループバック FTP サーバーでの単一 生 `MLST` 検証＆550 即確定・WAL 3.0 日本語パス直接 UTF-8 ハッシュチェーン冷起動再生＆改ざん検知・適応的コンパクション閾値検証・Auto-Command テレメトリ出力・`ParseRawMlstReply` サイズ解析の 7 件を追加（計 795 実行ケース：3 OS Core 758 ケース ＋ Windows 37 ケース）**。

## [v2.0.3] - 2026-12-17 (v2.0.2 再レビュー残存 P2 全 2 件の限定・完全修正: アイドル接続プールの全解放タスク一元追跡＆セッション ID 検証・直接確定／二段階確定の性能計測基準完全統一)

### Fixed & Hardened (P2: 2 件 — 新機能追加なし・v2.0.0 高速化機構を 100% 維持)
- **【P2-01】アイドル接続プールの全接続解放タスクを一元管理し、旧セッション遅延通知による新セッション影響も遮断 (`FtpTransferEngine.cs`)**:
  - `IdleFtpConnectionPool` に `_inFlightDisposals`（`StartTrackedDisposalLocked()` / `AwaitAllInFlightDisposalsAsync()`）を導入し、TTL タイマー解放だけでなく `SuspendReturnsAndPurgeAsync()`・`PurgeAllAsync()`・`DrainMatchingIntoAsync()` の古い接続破棄・`CloseAndPurgeAsync()` を含むプール所有の全解放処理を統一追跡。
  - `CloseAndPurgeAsync()` および `DisposeAsync()` は、`NotifyAutoTurboThrottle()` 経由の非同期 `SuspendReturnsAndPurgeAsync()` を含む先行解放タスクの完了をすべて待機してから終了するよう強化。
  - `SuspendReturnsAndPurgeAsync(expectedSiteKey, expectedSessionId)`・`PurgeAllAsync(...)`・`DrainMatchingIntoAsync(...)` のすべてで有効セッション ID を検証し、旧セッションから遅れて届いた減速通知や取り出し要求が新セッションのプール状態へ一切干渉しないよう遮断。
- **【P2-02】直接確定と二段階確定の性能計測集計基準を 4 項目へ分離し完全統一 (`FtpTransferEngine.cs`, `TransferPerformanceMonitor.cs`)**:
  - 両経路の集計範囲を以下の共通基準へ統一：
    - `RenameCommit`：リネーム操作そのもの（`ops.RenameAsync(tempRemote, remotePath, ct)`）のみ
    - `CommitOutcomeVerification`：例外発生後の確定状態確認（`ops.VerifyDirectSwapOutcomeAsync` / `ops.ConfirmOldStagedAsync`）
    - `TempCleanup`：一時ファイルの清掃（`ops.TryDeleteTempWithReconnectAsync`）
    - `RollbackAndRecovery`：ロールバック・復旧（`ops.TryRollbackOldAsync`）
  - `TransferDetailedDiagnostics`・テキストレポート（`CommitVerify` / `TempClean`）・JSON（`commitOutcomeVerificationSeconds` / `tempCleanupSeconds`・`uploadSubPhaseStats`）へ出力。
- **【回帰テスト拡充】fire-and-forget 減速解放に対する `CloseAndPurgeAsync` 完了待機・旧セッション遅延減速/パージ/取り出しの完全遮断・直接確定 vs 二段階確定の例外後確定成功パリティ・直接確定 vs 二段階確定のコピー成功後削除失敗パリティ・`CommitOutcomeVerification` / `TempCleanup` レポート出力の 5 件を追加（計 788 実行ケース：3 OS Core 751 ケース ＋ Windows 37 ケース）**。

## [v2.0.2] - 2026-12-17 (v2.0.1 再レビュー残存 P2 全 3 件の限定・完全修正: アイドル接続自動解放ループの遅延切断後再評価＆終了時完了待機・返却許可＆有効セッション ID のプール内原子一元管理・全アップロードサブフェーズの try/finally 計測統一＆成功/失敗/キャンセル分離集計＋実 FTP ソケット含む 6 回帰テスト追加)

### Fixed & Hardened (P2: 3 件 — 新機能追加なし・v2.0.0 高速化機構を 100% 維持)
- **【P2-01】アイドル接続の自動解放タイマー停止リスクを根絶し、終了時の実行中破棄完了を待機 (`FtpTransferEngine.cs`)**:
  - `IdleFtpConnectionPool.EvictExpiredAsync()` を `_activeEvictionTask`＋`_evictionRescanRequested`＋`RunEvictionLoopAsync()` 構成へ刷新。遅延切断完了後に必ず残存接続の TTL を再評価して即時再実行またはタイマー再設定を行い、複数接続の TTL 満了と遅延切断が重なっても自動解放が絶対に停止しないよう修正。
  - `PurgeAllAsync()`・`SuspendReturnsAndPurgeAsync()`・`CloseAndPurgeAsync()`・`DisposeAsync()` が実行中の解放タスク (`_activeEvictionTask`) の完了を必ず待機するよう強化。
- **【P2-02】Auto-Turbo 減速時の返却競合と旧セッション接続の遅れ返却をプール内排他制御で原子的に根絶 (`FtpTransferEngine.cs`)**:
  - `IdleFtpConnectionPool` 内に `_activeSiteKey` / `_activeSessionId` / `_returnsAllowed` / `_returnEpoch` を一元管理。`ConnectAsync()` 時に `ReopenForSession(siteKey, sessionId)` で有効セッションを登録し、`ExecuteJobsAsync()` で `TryBeginReturnWindow(..., out idleReturnEpoch)` を開始。
  - `NotifyAutoTurboThrottle()` の制限検知・減速時に `SuspendReturnsAndPurgeAsync()` が同一排他ロック内で返却禁止・エポック更新・全接続パージを原子実行し、並行中のワーカー返却や旧セッションからの遅延返却を `TryReturn(..., expectedEpoch)` で確実に遮断。
- **【P2-03】全アップロードサブフェーズの例外・キャンセル経路を共通 `try/finally` 計測へ統一し、成功／失敗／キャンセル回数を分離集計 (`FtpTransferEngine.cs`, `TransferPerformanceMonitor.cs`)**:
  - `ExecuteSafeUploadCoreAsync()` に共通 `MeasureSubPhaseAsync()` / `MeasureSubPhaseVoidAsync()` を導入し、一時ファイル Upload・初回サイズ検証・切替前検証・直接リネーム・直接公開後検証・二段階確定・旧ファイル削除・ロールバックの全経路で正常／失敗／キャンセルを問わず所要時間と `UploadSubPhaseOutcome` を記録。
  - `TransferDetailedDiagnostics.UploadSubPhaseStats`（JSON: `uploadSubPhaseStats`）を追加し、サブフェーズ別の `totalSeconds`・`successCount`・`failureCount`・`canceledCount` を出力。
- **【回帰・実ソケットテスト拡充】複数接続 TTL 満了×遅延切断競合・タイマー動作中のプール終了待機・Auto-Turbo 減速×返却競合・再接続後の旧セッション返却拒否・実ループバック TCP/FTP ソケットによる TTL 自動切断・通信失敗/キャンセル時の全サブフェーズ計測＆結果種別集計の 6 件を追加（計 783 実行ケース：3 OS Core 746 ケース ＋ Windows 37 ケース）**。

## [v2.0.1] - 2026-12-17 (v2.0.0 重点レビュー P2 全 3 件＋Mutex 枠分離の限定・完全修正: 再接続／縮小ワーカー破棄と正常プール返却の厳密分離・アイドル接続 60 秒タイマー自動解放＆切断競合遮断・二段階確定／ロールバック経路の詳細計測補完と未計測 null 明示)

### Fixed & Hardened (P2: 3 件＋軽微改善 1 件 — v2.0.0 高速化機構を 100% 維持)
- **【P2-01】再接続・異常終了・ワーカー縮小時の強制破棄と、正常キュー完了時のアイドルプール返却を完全分離 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `WorkerClientSlot<TClient>` の `DisposeCurrentAsync()` / `ReplaceAsync()` は常に完全切断 (`disposeClientAsync`) を実行するよう固定し、新設 `TryReleaseForReuseOrDisposeAsync()` 経由で正常キュー完了 (`cleanQueueDrainExit`) 時のみアイドルプールへ返却するよう分離。
  - `NotifyAutoTurboThrottle` でサーバー制限 (`ConfirmedServerLimit`) または一時輻輳 (`TemporaryCongestion`) を検知した瞬間にアイドル接続プールも即時 `PurgeAllAsync()` で全解放し、同セッション中のプール返却も抑止してサーバー総接続数を厳密管理。
- **【P2-02】60 秒 TTL 経過時の能動タイマー自動切断＆切断／終了競合遮断 (`FtpTransferEngine.cs`)**:
  - `IdleFtpConnectionPool` に遅延生成の自動失効タイマー (`System.Threading.Timer`＋`EvictExpiredAsync()`) を追加し、次回転送を待たず 60 秒経過時点で期限切れ接続を自動切断・解放（空プール時はタイマー停止でゼロ負荷）。
  - `CloseAndPurgeAsync()` / `DisposeAsync()` で `_closingOrClosed` フラグを先に立ててからパージすることで、切断・終了処理と並行した新規返却の滑り込みを構造的に遮断し、`ConnectAsync()` 開始時に `ReopenForSession()` で安全再開。
- **【P2-03】二段階上書き・退避削除・ロールバック経路のアップロード詳細計測を網羅し、未計測と実測 0 秒を厳密区別 (`FtpTransferEngine.cs`, `TransferPerformanceMonitor.cs`)**:
  - `ExecuteSafeUploadCoreAsync()` で `EnsureTempReadyBeforeSwapAsync()`・`RunPreSwapApprovalAndVerifyMainAsync()`・`EnsureMainStillAbsentBeforeFinalSwapAsync()`・二段階 `MAIN->OLD` 退避 (`TwoStageStaging`)・最終 `TEMP->MAIN` 切替 (`RenameCommit`)・二段階公開後確認 (`PostPublishVerify`)・`DeleteOldAndVerifyGoneAsync`・`TryRollbackOldAsync` (`RollbackAndRecovery`) の全経路を漏れなく計測。
  - `TransferDetailedDiagnostics` に `TwoStageStagingDuration` / `RollbackAndRecoveryDuration` と各フェーズの実測回数管理を追加し、未実行フェーズは JSON で `null`・テキストで `未計測` として実測 `0.000s` と明確に分離。
- **【軽微改善】`WindowsNamedMutexCrossProcessLock` の本番既定ロック 2 件を専用キャッシュ枠へ分離 (`PlatformServices.cs`)**:
  - テストやカスタムディレクトリ由来の任意ロック名（上限 16 件）によって本番既定ロック枠が圧迫されないよう分離。
- **【回帰・安全テスト拡充】`WorkerClientSlot` 破棄分離・プール再接続破棄 vs 正常返却・実接続アイドルプールの 60 秒タイマー自動解放＆別サイト遮断＆終了後返却拒否・二段階上書き詳細計測・ロールバック計測・未計測 `null` vs 実測 `0` 検証の 6 件を追加（計 777 実行ケース：3 OS Core 740 ケース ＋ Windows 37 ケース）**。

## [v2.0.0] - 2026-12-17 (低遅延＆WAN両立 次世代高速エンジンメジャーリリース: WAL単一パス化＆Mutexハンドル再利用キャッシュ・60秒アイドル接続プール＆再利用ワーカー即起動・深さ階層別並列フォルダ事前作成・低遅延初期3並列Auto-Turbo・アップロード詳細サブフェーズ計測＆接続再利用率・GUI完了処理非ブロッキング化)

### Low-Latency & WAN High-Speed Engine — v2.0.0 (安全機能・原子的切替・既存ファイル保護・クラッシュ復旧を 100% 維持)
- **【最優先：各処理フェーズの詳細計測＆接続再利用率】(`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`, `UploadRecoveryJournal.cs`)**:
  - `TransferDetailedDiagnostics` にアップロード詳細サブフェーズ累積時間（`JournalOperationDuration` / `TempUploadIoDuration` / `TempVerifyDuration` / `PreSwapCheckDuration` / `RenameCommitDuration` / `PostPublishVerifyDuration`）と `ConnectionReuseRatePercent` を追加し、テキスト性能レポート＆ JSON (`uploadSubPhaseSeconds` / `connectionReuseRatePercent`) へ出力。
- **【最優先：WAL のロック・シリアライズ・ファイル I/O 徹底最適化】(`UploadRecoveryJournal.cs`, `PlatformServices.cs`)**:
  - `WindowsNamedMutexCrossProcessLock` に上限 32 件の Mutex ハンドル再利用キャッシュを導入し、大量ファイル転送時の毎遷移カーネルオブジェクト生成・破棄オーバーヘッドを削減（上限超過時は短命 Mutex へ安全フォールバック）。
  - `UploadRecoveryJournal.TryAppendWalMutationUnlocked()` で `UploadJournalEntry` のシリアライズを 1 回のみとし、`Utf8JsonWriter.WriteRawValue()` ＋ `ArrayBufferWriter<byte>` で単一パス書込へ刷新（二重 JSON シリアライズと中間文字列確保を根絶）。
  - `FileInfo.Exists` 単一 stat 化・`walOnlyUpdate` 高速統計更新・O(1) エントリ索引＆O(1) リスク状態カウンタにより、クロスプロセス整合性を維持したままファイルシステム stat 呼び出しを約 60% 削減。
- **【高：60 秒サイト別アイドル接続プール＆再利用ワーカー遅延ゼロ起動】(`FtpTransferEngine.cs`, `TransferPerformanceEngine.cs`)**:
  - 正常完了した最大 4 本の FTP/FTPS 接続を `(siteKey, sessionId)` 単位で 60 秒間保持再利用する `IdleFtpConnectionPool` を新設（切断・認証／セキュリティエラー・`Dispose` 時は即時全解放）。連続転送時の再ログインと終了時 `QUIT` 待ちを大幅削減。
  - `RunManagedWorkerPoolWithSlotAsync` に `shouldSkipInitialStaggerForWorker` を追加し、引き継ぎ済み再利用ソケットの初期 80/160/240 ms スタガー待機をゼロ化。`PrepareUploadBatchOptimizationPreScanAsync` もアイドルプール接続を最優先再利用し、新規接続スタガーも 50 ms → 15 ms へ短縮。
- **【高：深さ階層別の並列フォルダ事前作成】(`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `PreCreateMissingDirectoriesParallelByDepthCoreAsync()` を新設し、`PreCreateMissingUploadDirectoriesAsync()` が PreScan から引き継いだ複数接続（最大 4 本）で同一階層の兄弟フォルダを並列作成（親階層完了後にのみ子階層へ進行し競合ゼロ）。
- **【高：Auto-Turbo 3.0 低遅延時の初期並列数最適化】(`FtpTransferEngine.cs`)**:
  - `SelectSmartAutoTurboInitialWorkers()` を新設。PreScan 観測の `CmdRTT <= 5 ms` かつ未学習の小容量アップロードでは初期 3 並列から開始してロック／リネーム競合を抑制（4 本目の引き継ぎ接続も加速時に即再利用可能）。学習済み最適候補がある場合は 2〜8 並列で即適用し、WAN 高遅延環境では従来通り 5 並列開始を維持。
- **【高：GUI 完了処理＆画面更新の軽量化】(`MainForm.cs`)**:
  - `LoadRemoteDirectoryAsync()` 末尾の `RefreshDiffComparisonAsync()` を `LoadLocalDirectory()` と同様の非同期更新へ統一し、転送完了時の UI 状態復帰が差分計算でブロックされないよう改善。`FinishTransfer()` でプログレスバーも即時 `Refresh()`。
- **【回帰・性能テスト拡充】単一パス WAL ハッシュ整合＆ジャーナル時間計測・階層別並列フォルダ作成の親子順検証・低遅延／WAN／学習済み初期並列選択・再利用ワーカー即起動・アップロード詳細サブフェーズ＆接続再利用率・`ExecuteSafeUploadCoreAsync` サブフェーズ通知・Mutex 高頻度排他・アイドル接続プール検証の 8 件を追加（計 771 実行ケース：3 OS Core 734 ケース ＋ Windows 37 ケース）**。

## [v1.9.0] - 2026-12-16 (Upload Engine Optimization / Auto-Turbo 3.0 メジャーリリース: アップロード全 3 入口の接続完全再利用・復旧ジャーナル SHA-256 チェーン追記型 WAL 化・一時ファイル種別＆サイズ単一往復統合検証・不要な切替前二重確認排除・GUI 完了即時反映＆終了時間分離計測・アップロード専用低遅延 Auto-Turbo 適応)

### Upload Engine Optimization — Auto-Turbo 3.0 (既存の安全性・既存ファイル保護・バックアップ・誤上書き防止・クラッシュ復旧を 100% 維持)
- **【改善策①：接続再利用の完全実装 (Connection Reuse)】(`FtpTransferEngine.cs`)**:
  - `UploadPathsAsync()`・`ExecutePreparedJobsAsync()`・`RetryFailedAsync()` の全 3 アップロード入口で、`PrepareUploadBatchOptimizationPreScanAsync()` が確立した正常 FTP 接続を破棄せず `BackupExistingRemoteFilesBeforeUploadAsync()`・`PreCreateMissingUploadDirectoriesAsync()`・`ExecuteJobsAsync()` のワーカープールまで一貫して引き継ぎ・再利用。
  - `PreCreateMissingUploadDirectoriesAsync()` が新規作成した接続も正常維持されていればワーカープールへ還流し、キャンセル・異常中断時は `finally` で確実に全解放。
- **【改善策②：復旧ジャーナルの追記型 WAL 化 (Upload Journal WAL)】(`UploadRecoveryJournal.cs`)**:
  - `recovery_journal.wal`（SHA-256 ハッシュチェーン＋世代番号＋連番検証付き JSON Lines）を新設。
  - `BeginBatchScope()` 内の通常状態遷移（`TempUploadPending` / `TempUploaded` / `DirectSwapPending` / `Swapped` / `Remove`）を全件 JSON 再書込から 1 行追記へ進化させ、256 レコード毎・異常／復旧保留状態遷移時・バッチ終了時に `recovery_journal.json` へ原子的にコンパクション＆`.wal` 清掃。
  - 強制終了後の再起動時は `LoadDocumentStrictUnlocked()` が未コンパクションの WAL をハッシュチェーン厳格検証のうえ自動再生し、改ざん・世代逆行は従来通り安全停止。
- **【改善策③：FTP コマンド往復のさらなる削減 (Smart Metadata Verification)】(`FtpTransferEngine.cs`)**:
  - `SafeUploadRemoteOps.VerifyTempKindAndSizeAtomicAsync` を新設し、`EnsureTempReadyBeforeSwapAsync()` で一時ファイルの「通常ファイル種別確認」と「期待サイズ確認」を単一 `MLST` 往復へ統合（非対応サーバーや既存単体テストは従来フォールバックを維持）。
  - `AlwaysOverwrite` かつバックアップ無効時に `BeforeCommitSwapAsync` と `CheckMainExistsAsync` で重複発行していた切替直前の同一 `MLST` 確認を統合し、切替直前のライブ存在確認・2 段階退避保護を維持したまま 1 ファイルあたり 2 往復の通信を削減。
- **【改善策④：GUI 完了処理の高速化＆終了区間計測 (Fast Finalization)】(`MainForm.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `MainForm.FinishTransfer()` で最終ステータスと未出力ログ全件を `FlushAllPendingLogsNow()` ＋ `_lblStatus.Refresh()` で 100ms タイマーやディレクトリ再読込を待たず即時反映し、通常ティックのログ排出上限も 60 行 → 500 行へ拡大。
  - `TransferDetailedDiagnostics.FinalizationDuration`（JSON: `finalizationMs`）を追加し、エンジン終了処理と GUI 側一覧再読込を明確分離して計測可能に。
- **【改善策⑤：Auto-Turbo 3.0 アップロード専用適応最適化 (Adaptive Upload Workers)】(`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `ThroughputAutoTurboOptimizer` に `isUploadWorkload` を導入し、極低遅延（実測 `CmdRTT <= 15ms`）＋小容量ファイルアップロードではディスク／復旧ジャーナル競合を抑えるソフト上限 6 並列を適用（強い継続改善時は `+1` 並列ずつ安全再評価）。WAN 高遅延環境では従来通り高速加速を維持。
- **【回帰・安全テスト拡充】復旧ジャーナル WAL 追記＆コンパクション検証・クラッシュ再生＆改ざん検知・リスク状態即時コンパクション・単一往復一時ファイル検証（正常／異常ブロック）・アップロード専用低遅延 Auto-Turbo 収束＆再評価・終了処理時間計測の 7 件を追加（計 763 実行ケース：3 OS Core 726 ケース ＋ Windows 37 ケース）**。

## [v1.8.2] - 2026-12-16 (v1.8.1 徹底レビュー P1 1 件＋P2 3 件の限定・完全修正: MLST 550 肯定的不存在判定への厳格化・詳細性能診断の本番接続＆未計測明示・接続セットアップ時間とプロトコル往復時間の分離＆再利用引き継ぎ＆8並列超再評価・WAL 一括永続化失敗時の未確定状態保持)

### Fixed & Hardened (P1: 1 件 / P2: 3 件 — 新機能追加なし・UI 変更なし・高速化機能維持)
- **【P1-01】MLST 550 高速経路の存在判定を「肯定的な不存在メッセージ許可リスト」へ厳格化 (`FtpTransferEngine.cs`)**:
  - RFC 959 における 550 応答の多義性（権限不足・ロック・汎用失敗等）を踏まえ、`IsExplicitPositiveFtpNotFoundMessage()` を新設。`no such file` / `file not found` / `does not exist` 等の純粋な不存在を示す肯定的文言に一致する場合のみ 1 RTT で `NotFound` と確定し、曖昧な 550（`Action not taken`, `File unavailable`, 空文字等）は必ず従来の厳格な存在確認へフォールバック。
- **【P2-01】詳細性能診断のロック待機・実通信量を本番転送・バックアップ・再接続へ完全接続し、未計測と実測 0 を厳密区別 (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`, `UploadRecoveryJournal.cs`, `RemoteStorageClients.cs`)**:
  - `DownloadPathOwnershipMap.BeginBatchCommitScope()`・`UploadRecoveryJournal.BeginBatchScope()`・`overwritePromptLock` から実ロック待機時間を `RecordLockWaitDuration()` へ接続。
  - WebDAV 圧縮 DL および非圧縮転送の実通信量を `RecordWireBytesTransferred()` へ接続し、取得不能プロトコル（SFTP 圧縮有効時等）は `WireTransferredBytesMeasured = false`（JSON で `null`）として未計測を明示。
  - `CommandMeasurementKind = "LibraryApiOperations"` と `MeasurementScope`（`PreScan+Workers+Reconnect` / `BackupWorkers+Reconnect`）を明示し、ライブラリ API 呼び出し回数と実 FTP コマンド数を区別。
- **【P2-02】接続セットアップ時間とプロトコル往復時間 (CmdRTT) を完全分離し、探索済み接続再利用時の引き継ぎと 8 並列超の再評価経路を実装 (`TransferPerformanceMonitor.cs`, `RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**:
  - `MeasuredConnectSetupMs` と `MeasuredProtocolRoundTripMs` を分離し、`ThroughputAutoTurboOptimizer` の低遅延判定は実測プロトコル往復時間 (`ObserveProtocolRoundTripMs`) のみに基づくよう修正。
  - 探索接続再利用時に `LastConnectSetupDuration` と `MinObservedCommandRoundTrip` をモニター・オプティマイザー双方へ引き継ぎ。
  - 低遅延＋小容量環境でも 8 並列到達後に実測性能が強く改善し続けている場合は `+1` 並列ずつ安全再評価できる経路を追加。
- **【P2-03】所有権 WAL 一括永続化失敗時の未確定状態保持と再試行復旧を保証 (`FtpTransferEngine.cs`)**:
  - `DownloadPathOwnershipMap.FlushBatchCommitStateUnlocked()` で `fs.Flush(flushToDisk: true)` および `WriteGenSidecarStrictUnlocked()` の全完了後にのみ `_batchUnflushedWalRecords` / `_batchSidecarDirty` を解除するよう修正（失敗時は未確定状態を保持し、`FlushPendingBatchCommitStrict()` で確実に再試行・確定可能）。
  - OS ページキャッシュ書込とディスク永続化の保証境界（定期 64 レコード毎・バッチ終了時 `Flush(true)`）を明文化。
- **【回帰・結合テスト拡充】曖昧 550 フォールバック検証・未計測 vs 実測 0 検証・本番バッチスコープからの実ロック待機計測結合テスト・接続セットアップ vs プロトコル RTT 分離＆8並列超再評価検証・再利用時メトリクス引き継ぎ検証・WAL フラッシュ／サイドカー書込失敗時の未確定状態保持＆再試行復旧テストの 6 件を追加（計 756 実行ケース：3 OS Core 719 ケース ＋ Windows 37 ケース）**。

## [v1.8.1] - 2026-12-16 (v1.8.0 リリース前徹底監査による全 5 件の安全・競合・回帰修正: 直接リネーム前の一時ファイル再検証完全復元・所有権 WAL 短命クローズによるクロスプロセス共有違反＆クラッシュ喪失根絶・復旧ジャーナル世代サイドカー逆行防止・探索接続リーク＆学習上限順守・スペース含みパス MLST 安全フォールバック)

### Fixed & Hardened (v1.8.0 徹底自己監査で検出した P0/P1/P2 全 5 件を完全解消)
- **【P0：既存安全検証の完全維持】`ExecuteSafeUploadCoreAsync()` で直接リネーム直前の `EnsureTempReadyBeforeSwapAsync()` を常時実行へ復元 (`FtpTransferEngine.cs`)**:
  - `expectedLocalSize >= 0` でも一時ファイル差し替え検知・途中出現ファイル D 保護の再検証がスキップされないよう復元（既存の全 4 件の安全回帰テストと完全整合）。
- **【P1：クロスプロセス共有違反＆クラッシュ時 WAL 喪失の根絶】`DownloadPathOwnershipMap` のバッチグループコミットを短命 `FileStream` 方式へ刷新 (`FtpTransferEngine.cs`)**:
  - ロック外へ開いたままの `_batchWalStream` を撤廃し、各 WAL レコードを短命ストリームで即時 OS ページキャッシュへ書き込んでクローズ（別プロセスとの共有違反ゼロ・強制終了時のユーザー空間バッファ喪失ゼロ・64 件毎および終了時 fsync による高速化は維持）。
  - `EnsureSyncedIndexUnlocked()` で常に `base`/`wal`/`gen` のファイル統計を検証し、`FlushBatchCommitStateUnlocked()` でも別プロセスが進めた世代・`LatestSeq` を絶対に巻き戻さないガードを追加。
- **【P2：復旧ジャーナル世代サイドカー整合強化】`UploadRecoveryJournal` バッチキャッシュで `.json`＋`.gen` 両方の統計を照合し、終了時の世代逆行を防止 (`UploadRecoveryJournal.cs`)**:
  - `_batchHighestPersistedGen` を独立追跡してキャッシュ無効化後も `.gen` 同期漏れを根絶し、外部プロセスが上位世代へ進めている場合は上書きしないよう保護。
- **【P2：探索接続リーク防止・学習済み並列上限順守・フォールバック強化】(`FtpTransferEngine.cs`)**:
  - `ExecuteJobsAsync()` の `total == 0` および事前キャンセルの早期リターンでも `preConnectedClients` を確実に解放。
  - `DownloadFilteredAsync()` の並列探索ワーカー数を `_learnedConcurrencyCache` で上限制限し、複数フォルダ選択時は既存接続を再利用、追加接続失敗時は既存接続で安全継続するよう修正。
- **【P2：FTP 互換性＆コマンド統計拡充】(`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**:
  - 再接続時の `_mlstConfirmedWorking` リセット、スペースを含むパスでの `MLST 550` ショートカット回避、および `MKD` / `RNTO` の詳細診断計測を追加。
- **【回帰テスト拡充】バッチ所有権 WAL の排他オープン検証・復旧ジャーナル外部サイドカー変更検知・スペース含みパスの `MLST` フォールバック検証の 3 件を追加（計 750 実行ケース：3 OS Core 713 ケース ＋ Windows 37 ケース）**。

## [v1.8.0] - 2026-12-16 (転送エンジン高速化・最適化メジャーリリース: ダウンロード確定グループコミット・並列リモート探索＆接続再利用・MLST 単一往復化による CWD/MLSD 激減・復旧ジャーナルバッチ最適化・128KB 転送バッファ・Auto-Turbo 低遅延適応・詳細性能診断強化)

### Performance & Architecture Optimization (安全機能・完全性保護・バックアップ・Auto-Compression を 100% 維持)
- **【最優先：ダウンロード確定 I/O 高速化】`DownloadPathOwnershipMap.BeginBatchCommitScope()` によるグループコミット導入 (`FtpTransferEngine.cs`)**:
  - バッチ内の新規・非衝突ファイルに対する毎ファイル 4 回直列 `Flush(true)`＋2 回 `.gen` サイドカー一時ファイル生成／リネームを、共有バッファ WAL＋定期／終了時一括フラッシュへ集約（外部ファイル衝突・上書き・失敗ロールバック・読取同期・コンパクション・バッチ終了時は従来どおり即時 `Flush(true)`＋サイドカー確定を厳守）。
- **【ダウンロード並列探索＆接続再利用】`ScanDirectoryTreeParallelBfsAsync()` の導入と探索接続のワーカープール引き継ぎ (`FtpTransferEngine.cs`)**:
  - 複数サブフォルダの事前探索を階層別最大 4 並列 BFS で実行し、確立済みの正常 FTP 接続をそのまま `ExecuteJobsAsync()` のワーカープールへ引き継ぐことで不要な再ログインを削減。
- **【アップロード FTP コマンド往復の劇的削減】`MLST` 単一往復検証と実証済み `MLST 550` 高速経路 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**:
  - `VerifyRemoteFileKindAndSizeFtpCoreAsync()` で `MLST` 応答に `type=file` と有効サイズ (`Size >= 0`) が含まれる場合は追加の `SIZE` 発行を省略。
  - 同一セッションで `MLST` 動作が実証済みかつ親フォルダ存在確認済みの環境では、`MLST` の明示的 `550` 不在応答で `NotFound` を即確定し、新規ファイルごとの `DirectoryExists` (`CWD`×2)＋`FileExists`＋`SIZE`＋親 `MLSD` の重複発行を完全排除（非対応サーバー・曖昧応答時は従来どおり厳格フォールバック）。
  - `ExecuteSafeUploadCoreAsync()` で `VerifyUploadedTempSizeAsync` 直後の重複一時ファイル検証を統合。
  - `PrepareUploadBatchOptimizationPreScanAsync()` → `PreCreateMissingUploadDirectoriesAsync()` → `ExecuteJobsAsync()` の全工程で確立済み FTP 接続を共有・再利用し、不要な再ログインを削減。
- **【復旧ジャーナルのバッチ最適化】`UploadRecoveryJournal.BeginBatchScope()` の導入 (`UploadRecoveryJournal.cs`)**:
  - ファイル統計一致検証付きのメモリキャッシュにより毎遷移のフル JSON 再読込を削減し、正常中間状態での重複 `.bak` コピー・`.gen` 再リネームをバッチ境界へ集約（各遷移の原子的 JSON 保存・異常時の即時退避・終了時サイドカー確定・クラッシュ復旧保証は完全維持）。
- **【転送バッファ・ディレクトリ局所性・GUI 進捗集約】(`FtpTransferEngine.cs`, `TransferPerformanceEngine.cs`)**:
  - FluentFTP の `TransferChunkSize` / `LocalFileBufferSize` を 128 KB へ最適化。
  - `TransferConcurrencyPolicy.OrderByDirectoryLocality()` で親フォルダ単位の連続処理順へ整列（各フォルダ内の相対順維持）。
  - ストリームチャンク進捗通知を 50ms 間隔で集約（完了・エラー・キャンセル・最終結果は即時反映）。
- **【Auto-Turbo 低遅延環境適応＆詳細性能診断】(`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - 接続確立 RTT (`<= 15ms`)＋小容量ファイル環境での穏やかな増速ステップ (`+1` / 上限抑制) を導入し、低遅延ループバック環境での過剰並列オーバーヘッドを抑制。
  - `TransferDetailedDiagnostics` / `ProtocolCommandStat` を新設し、コマンド別回数＆待機時間・接続確立／再利用数・ディスク I/O 累積時間・ロック待機時間・論理／実通信量を壁時計時間と明確分離して記録（外部送信なし・低負荷）。
- **【回帰テスト拡充】バッチ所有権コミット＆外部衝突保護・復旧ジャーナルバッチ整合・実証済み `MLST 550` ゼロ CWD/MLSD 検証・単一 `MLST` サイズ検証・ディレクトリ局所性整列・低遅延小容量 Auto-Turbo 収束・詳細診断計測の 7 件の `[Fact]` テストを追加（計 747 実行ケース：3 OS Core 710 ケース ＋ Windows 37 ケース）**。

## [v1.7.11] - 2026-12-16 (v1.7.10 徹底レビュー P2 全 2 件の限定・完全修正: 性能計測区間境界での転送バイト数欠落・重複ゼロ保証およびリトライフラグ整合化・減速探索全経路の承認時性能学習サンプル保存復旧)

### Fixed & Hardened (P2: 全 2 件完了 — 新機能追加なし・UI 変更なし・大規模リファクタリングなし)
- **【P2-01】性能計測区間の切り替え境界における転送バイト数欠落・重複を根絶 (`TransferPerformanceMonitor.cs`)**:
  - `RecordBytesProgress()` による進捗用 `_transferredBytes`・性能計測用 `_measuredThroughputBytes`・巻き戻しフラグ `_windowHadRetryOrRollback` の更新を単一ロック `_sync` 内に統一し、リトライ巻き戻しフラグと転送量の区間所属を原子的に一致させた。
  - `ResetWindowStateUnlocked()` へ `nowMeasuredBytes` を明示引き継ぎするよう変更し、`TryConsumeAtomicPerformanceWindow()` で読み取った前区間の終了値を再取得なしでそのまま次区間の開始値へ引き継ぐことで、高速並列転送時の境界バイト欠落・重複を構造的に防止。
- **【P2-02】減速探索 (`_isProbingDown`) の全 5 分岐へ性能学習候補 (`AttachCandidateSample`) を適用し、承認時の確定済みサンプル保存を完全復旧 (`TransferPerformanceMonitor.cs`)**:
  - 減速探索中の改善継続 (`ProbeDown`)・最適化確定 (`LockOptimal`)・安定確定 (`LockOptimal`)・元並列数復帰 (`RampUp`)・終盤収束 (`LockOptimal`) の全経路に `AttachCandidateSample()` を適用し、承認時のみ `_confirmedByWorkers` へ保存（棄却時は非保存）するよう整合化。
- **【決定論的並行・回帰テスト拡充】4 並列プロデューサー同時加算＋連続ウィンドウロールオーバーでの総バイト数 100% 一致検証・リトライ巻き戻し境界のバイト保存＆フラグ分離検証・減速探索全分岐の承認時 `_confirmedByWorkers` 保存検証・減速探索提案棄却時の非保存検証の 4 件の `[Fact]` テストを追加（計 740 実行ケース：3 OS Core 703 ケース ＋ Windows 37 ケース）**。

## [v1.7.10] - 2026-12-16 (v1.7.9 徹底レビュー P2 全 2 件の限定・完全修正: 提案生成段階の副作用排除による棄却時学習汚染の根絶・進捗用転送量と性能計測用転送量の分離およびリトライ/巻き戻し汚染ウィンドウの評価・学習除外)

### Fixed & Hardened (P2: 全 2 件完了 — 新機能追加なし・UI 変更なし・大規模リファクタリングなし)
- **【P2-01】提案棄却時に生成段階で更新した性能学習データが残存する問題を根絶 (`TransferPerformanceMonitor.cs`)**:
  - `EvaluateWindowBodyUnlocked()` から `_confirmedByWorkers`・`_hasBaseline`・`_baseline*`・`_best*`・`_consecutiveDegradations`・`_isProbingDown` への直接書き込みを完全撤去し、すべて候補データ（`CandidateSample*` 等）として `ThroughputAdjustmentProposal` へ保持する純粋構造へ刷新。
  - `CommitProposalOutcome()` で `CompressionEpoch`・`SafetyEpoch`・`safetyApproved` がすべて承認された場合のみ学習データを確定反映し、棄却された計測値がサイト別性能キャッシュへ残存する経路を遮断（並列変更を伴わない有効な定常ウィンドウの正常な学習更新は維持）。
- **【P2-02】進捗表示用転送量と性能評価用転送量を分離し、リトライ・巻き戻し・再接続を含む計測区間を評価・学習から除外 (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `TransferPerformanceMonitor` に進捗表示用の `_transferredBytes` とは独立した単調増加の性能計測用カウンタ `_measuredThroughputBytes` とウィンドウ汚染フラグ `_windowHadRetryOrRollback` を導入。
  - 負の `RecordBytesProgress`（巻き戻し）・`RecordRetriedBytes`・`RecordDiscardedBytes`・`RecordRetry`・`RecordReconnect` が発生したウィンドウへ `AtomicPerformanceWindowSnapshot.HasRetryOrRollbackInWindow = true` を刻印し、通常転送・事前バックアップ双方の Auto-Turbo 2.0 および Auto-Compression の評価・学習から確実に除外（進捗表示・最終転送量・再転送量・成功/失敗件数の集計は完全維持）。
- **【決定論的回帰テスト拡充】安全世代・圧縮世代変化による提案棄却時の学習データ無汚染検証・並列変更なしの正常定常学習検証・計測区間を跨ぐ -80MB 巻き戻しリトライでの進捗正確性＆評価除外＆次区間復帰検証・再接続リトライのウィンドウ汚染検出の 4 件の `[Fact]` テストを追加（計 736 実行ケース：3 OS Core 699 ケース ＋ Windows 37 ケース）**。

## [v1.7.9] - 2026-12-16 (v1.7.8 徹底レビュー P2 全 2 件の限定・完全修正: 計測区間リセット・確定時のシーケンス＆ワーカー数不可分ペア保証およびライブスナップショット原子取得・最終確定時の SafetyEpoch 一致照合)

### Fixed & Hardened (P2: 全 2 件完了 — 新機能追加なし・UI 変更なし・大規模リファクタリングなし)
- **【P2-01】性能計測区間のリセット・確定時におけるシーケンス番号と実稼働ワーカー数のスナップショット不整合を根絶 (`TransferPerformanceMonitor.cs`, `TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `WorkerPoolRuntimeCounters.CaptureProcessingSnapshotWithTimestamp()` を新設し、`(Sequence, ElapsedSec, ProcessingWorkers)` を単一ロック内で同一時点の不可分な組として取得。
  - `TransferPerformanceMonitor.ResetWindowStateUnlocked()` を修正し、モニターが既に新しいシーケンスを受信済み (`callerSeq < _latestProcessingSeq`) の場合は古いワーカー数引数を破棄して最新ペア `(_latestProcessingSeq, _latestProcessingWorkers)` を厳守（`seq=101` と古い `12並列` のような不整合混在を構造的に禁止）。
  - `TryConsumeAtomicPerformanceWindow()` および `ResetPerformanceWindowBaselineFromLiveSnapshot()` でモニターロック内からライブスナップショットを直接取得し、スナップショット取得からウィンドウ確定・リセットまでの間の未通知状態変化を確実に検出して保守的に `HasConsistentWorkerHistory = false` として評価・学習から除外（通常転送・事前バックアップ、自動・手動並列のすべてへ適用）。
- **【P2-02】最終確定処理 (`CommitProposalOutcome`) における `SafetyEpoch` 一致照合を通常転送・事前バックアップ双方へ徹底 (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `ThroughputAdjustmentProposal` へ `SafetyEpochAtProposal`、`ThroughputAutoTurboOptimizer` へ `_lastAppliedSafetyEpoch` を追加し、`NotifyServerThrottleOrSafetyBackoff()` および `CommitProposalOutcome()` で安全世代を厳密照合。
  - 通常転送・事前バックアップ双方の `IsTxContextConsistent()` / `IsBkContextConsistent()` および `verifyStillCurrentSafetyState` で `CurrentLimit` だけでなく `SafetyEpoch == safetyEpochAtProposal` を照合し、並列上限が変わらない集約スロットル等の安全イベントでも古い最適化提案を確実に棄却。
- **【決定論的回帰テスト拡充】古いスナップショットリセット時の最新ペア保護・ウィンドウ確定時の未到着状態変化検出＆次ウィンドウ正常ロールオーバー・並列上限不変で `SafetyEpoch` のみ進んだ場合の提案棄却（ワーカープール経由およびオプティマイザー単体）の 4 件の `[Fact]` テストを追加（計 732 実行ケース：3 OS Core 695 ケース ＋ Windows 37 ケース）**。

## [v1.7.8] - 2026-12-16 (v1.7.7 徹底レビュー P2 全 2 件の限定・完全修正: 時系列ワーカー稼働履歴の順序復元＆欠番ウィンドウ除外・最終確定棄却結果のワーカープール還流と即時ロールバック)

### Fixed & Hardened (P2: 全 2 件完了 — 新機能追加なし・UI 変更なし・大規模リファクタリングなし)
- **【P2-01】通知順序逆転時のワーカー稼働履歴消失を根絶し、欠番・未到着ウィンドウを確実に除外 (`TransferPerformanceMonitor.cs`, `TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`, `PlatformServicesTests.cs`)**:
  - `TransferPerformanceMonitor` で最新状態 (`_latestProcessingWorkers`) とウィンドウ内時系列イベント履歴 (`_windowProcessingEvents`) を分離管理。同一ウィンドウ内で順序逆転到着したイベント（例: `seq=1 (0s, 12w)` → `seq=3 (2s, 12w)` → `seq=2 (1s, 4w)`）を破棄せずシーケンス順へ復元し、真の最小値 `4`・時間加重平均 `10.0`・終了時 `12` を正確に算出。
  - シーケンス欠番（例: `seq=2` 未到着）や `WorkerPoolRuntimeCounters.CaptureProcessingSnapshot()` との未到着差分があるウィンドウは `AtomicPerformanceWindowSnapshot.HasConsistentWorkerHistory = false` として Auto-Turbo 2.0 および Auto-Compression の双方の評価・学習から確実に除外。
  - シーケンス通知稼働中のポーリング由来非シーケンス更新による履歴汚染を遮断し、既存テストの期待値も真の計算値（最小 4・平均 10.0）へ是正。
- **【P2-02】オプティマイザー最終確定処理 (`CommitProposalOutcome`) で提案が棄却された場合もワーカープール側で即座にロールバック (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `ManagedThroughputProposal` へ確定結果を返す `OnSafetyOutcomeWithCommitResult` を追加し、通常転送・事前バックアップ双方の `CommitProposalOutcome()` 棄却結果を `RunManagedWorkerPoolWithSlotAsync()` へ還流。
  - 最終確定で棄却された場合は緊急安全減速 (`SafetyEpoch`) を上書きしない条件で `_currentLimit`・`_peakLimitReached`・`_lastAdjustUtc` を即座にロールバックし、`onRampUp` 通知も確定成功後のみ実行するよう統一。
- **【決定論的回帰テスト拡充】順序逆転時の正確な時系列復元（最小 4・平均 10.0）検証への是正に加え、シーケンス欠番＆未到着通知のウィンドウ無効化・最終確定処理内での棄却時ロールバック＆ピーク復元・確定棄却と緊急安全減速の同時競合保護の 3 件の `[Fact]` テストを追加（計 728 実行ケース：3 OS Core 691 ケース ＋ Windows 37 ケース）**。

## [v1.7.7] - 2026-12-15 (v1.7.6 徹底レビュー P2 全 3 件＋追加確認事項の完全修正: ワーカー追加中・確定直前の並列上限＆ピーク並列数ロールバック完全化・単調増加シーケンス＆実変化時刻付きワーカー数通知・未計測と実測 0 の厳密分離による最小値集計精度向上・圧縮評価ロック内での圧縮世代再検証)

### Fixed & Hardened (P2: 全 3 件完了 ＋ 追加確認事項対応 — 新機能追加なし・UI 変更なし)
- **【P2-01】ワーカー追加中・最終確定直前の圧縮世代変化でも並列上限・ピーク並列数・最終調整時刻を漏れなくロールバック (`TransferPerformanceEngine.cs`)**:
  - `ThroughputAdjustmentRollbackToken` を導入し、並列上限適用前・適用直後・追加前・追加中・追加後・最終確定直前の全段階で `IsContextStillValid` を照合。
  - 圧縮世代変化時は緊急安全減速 (`SafetyEpoch`) が介在していない場合に限り `_currentLimit`・`_peakLimitReached`・`_lastAdjustUtc` を一貫復元し、`onRampUp` の誤発火や余剰接続の残存を防止。
- **【P2-02】実稼働ワーカー数通知へ単調増加シーケンス番号とロック内実変化時刻を導入し通知順序逆転を根絶 (`TransferPerformanceEngine.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `WorkerPoolRuntimeCounters` のロック内で `_processingChangeSequence` と実経過時刻 (`_elapsedProvider`) を原子取得し、`TransferPerformanceMonitor.RecordProcessingWorkersChangedSequenced()` へ通知。
  - 遅延到着した古い通知 (`sequence <= _lastProcessingEventSeq`) を確実に棄却し、通常転送・事前バックアップ・自動並列・手動並列すべてで時間加重平均・最大・最小・終了時実稼働数の正確性を保証。
- **【P2-03】未計測状態と実測ワーカー数 0 を厳密分離し、一時停止・立ち上げ途中の実測 0 を最小値集計へ正確に反映 (`TransferPerformanceMonitor.cs`)**:
  - `_windowHasObservedProcessingWorkers` フラグを導入し、`IntegrateProcessingWorkersUnlocked()` および `TryConsumeAtomicPerformanceWindow()` で実測 0 を最小値から除外しない構造へ修正。
  - `NotifyCompressionEpochChanged()` でも未計測時や稼働中ワーカー数を保持し、偽の 0 を混入させないよう整合。
- **【追加確認事項】`TransferCompressionRuntimeTracker.EvaluateMeasuredPerformance()` へ `expectedCompressionEpoch` を追加し、ロック内で圧縮世代一致と非移行状態を原子再検証 (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**。
- **【エンドツーエンド結合・競合テスト拡充】ワーカー追加中の圧縮世代変化による上限＆ピーク並列数ロールバック・シーケンス逆転ワーカー通知の拒否・実 `TransferPerformanceMonitor` での 0.5 秒停止（平均 10.8 / 最小 0）の定常除外＆未計測識別・実 `WorkerPoolRuntimeCounters` → `TransferPerformanceMonitor` → `EvaluateMeasuredPerformance` → 学習キャッシュ保存の一貫結合テストの 4 件の `[Fact]` テストを追加（計 725 実行ケース：3 OS Core 688 ケース ＋ Windows 37 ケース）**。

## [v1.7.6] - 2026-12-15 (v1.7.5 徹底レビュー P2 全 3 件の完全修正: 実並列上限変更・ワーカー追加前の圧縮世代照合＆安全ロールバック・性能計測ウィンドウ本体への CompressionEpoch 紐付け＆即座リセット・手動並列定常判定の Auto-Turbo 基準統一)

### Fixed & Hardened (P2: 全 3 件完了 — 新機能追加なし・UI 変更なし・CompressionEpoch を計測区間〜実並列適用まで貫通)
- **【P2-01】古い並列調整提案による実並列上限変更・追加ワーカー起動を適用前に完全阻止 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `ManagedThroughputProposal` へ `IsContextStillValid`、`AutoTurboConcurrencyController.TryApplyThroughputAdjustmentWithEpoch()` へロック内照合引数 `verifyContextStillValid`、および緊急安全減速を保護しつつ旧適用のみ巻き戻せる `TryRollbackStaleThroughputAdjustment()` を追加。
  - `RunManagedWorkerPoolWithSlotAsync()` で並列上限変更前・ロック内適用時・追加ワーカー起動前の全段階で `SafetyEpoch` と `CompressionEpoch` の双方を照合し、圧縮世代変化後の古い提案によって実際の並列数やワーカー数が一切変わらないことを保証（緊急安全減速の優先度は維持）。
- **【P2-02】`CompressionEpoch` を性能計測区間そのものへ紐付け、世代変化時に旧ウィンドウを即座無効化 (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `AtomicPerformanceWindowSnapshot` へ `StartCompressionEpoch`・`EndCompressionEpoch`・`HasConsistentCompressionEpoch` を追加し、`TransferPerformanceMonitor.NotifyCompressionEpochChanged()` により圧縮方式変更の瞬間に旧世代ウィンドウを即座リセット（安定化待機中に評価コールバックが 1 回も走らない場合でも旧データの混入ゼロ）。
  - 圧縮世代をまたいだウィンドウや棄却された古い提案の計測区間は、Auto-Turbo 2.0 および Auto-Compression の双方の評価・学習から確実に除外（通常転送・事前バックアップ双方）。
- **【P2-03】手動並列モード（Auto-Turbo OFF）の定常稼働判定を Auto-Turbo 基準へ統一・厳密化 (`TransferPerformanceMonitor.cs`, `TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - 共通の `IsProcessingWindowSustained()` および手動学習専用の `IsManualLearningWindowSustained()` を導入し、残件数・圧縮世代一貫性・最大/最小（80% 以上）/時間加重平均（85%〜108%）/終了時点（85% 以上）のすべてを検証して接続立ち上げ中（0→12 変動等）や終了間際の非定常区間を学習から除外。
  - 手動並列時のスロットル発生および再接続時も `ResetPerformanceWindowBaseline()` と `NotifyNonEvaluatedWindowReset()` を実行するよう統一（両機能 OFF 時の正常な非圧縮性能学習は維持）。
- **【決定論的ワーカープール結合・回帰テスト拡充】実ワーカープールでの圧縮世代変化による実並列変更・追加ワーカー起動阻止・`TryRollbackStaleThroughputAdjustment` の安全減速保護・`NotifyCompressionEpochChanged` による安定化無コールバック時の旧データ完全破棄＆世代跨ぎウィンドウ拒否・手動並列のランプアップ変動＆終盤除外検証の 4 件の `[Fact]` テストを追加（計 721 実行ケース：3 OS Core 684 ケース ＋ Windows 37 ケース）**。

## [v1.7.5] - 2026-12-15 (v1.7.4 徹底レビュー P2 全 6 件の完全修正: 単調増加 CompressionEpoch による圧縮状態遷移順序保証・接続確立中 SFTP ワーカー＆遅着圧縮接続管理・圧縮世代照合による旧並列調整提案の棄却・WebDAV 実行中圧縮リクエスト単位の移行完了管理・Auto-Turbo 加速後の比較ベースライン動的再取得・両機能 OFF 時の非圧縮性能学習対応)

### Fixed & Hardened (P2: 全 6 件完了 — 新機能追加なし・UI 変更なし・CompressionEpoch 一貫世代管理へ統合)
- **【P2-01】単調増加 `CompressionEpoch` により並行ワーカー間の圧縮状態遷移通知の順序逆転を完全防止 (`TransferCompressionEngine.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `TransferCompressionRuntimeTracker` でロック内単調増加する `_compressionEpoch` を採番し、`onCompressionModeTransitionChangedWithEpoch(long epoch, bool inProgress)` で通知。
  - `ThroughputAutoTurboOptimizer.NotifyCompressionModeChanged()` が `compressionEpoch <= _lastAppliedCompressionEpoch` の遅延・重複通知を拒否し、古い移行状態による上書き・永久停止を構造的に防止。
- **【P2-02】SFTP の接続確立中ワーカーを原子的に追跡し、圧縮解除決定後に遅れて成立した圧縮接続による不整合を解消 (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**:
  - `TryBeginCompressedConnectAttempt()` / `EndCompressedConnectAttempt()` を新設し、接続確立中 (`_inFlightCompressedConnectIds`) も移行完了条件に含めて管理（接続失敗・キャンセル時も `finally` で確実に解放）。
  - 圧縮解除決定後に遅れて成立した圧縮接続では `DisabledByPerformanceGuard` / `FallbackToStandard` のステータスを `NegotiatedActive` へ上書きせず、移行状態を維持・再開して次ファイル境界で安全に通常接続へ切替。
- **【P2-03】Auto-Turbo 並列調整提案へ `CompressionEpochAtProposal` を刻印し、確定前の圧縮世代変化時に旧提案を確実に棄却 (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `ProposeFromAtomicWindow()` / `ProposeWindowAdjustment()` の全提案に現在の `CompressionEpoch` を刻印し、`CommitProposalOutcome()` および `verifyStillCurrentSafetyState` の双方で世代一致を検証。世代不一致時は旧圧縮基準の再設定・誤加速を確実にブロック。
- **【P2-04】WebDAV の実行中圧縮 HTTP リクエスト数をリクエスト単位で管理し、全リクエスト完了まで移行状態を維持 (`RemoteStorageClients.cs`, `TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**:
  - `TryBeginWebDavCompressedRequest()` / `EndWebDavCompressedRequest()` を `WebDavRemoteStorageClient.DownloadFileCoreAsync()` の `try / finally` へ統合し、並列実行中の全圧縮 GET が正常終了・キャンセル・失敗・フォールバックするまで移行完了を待機。
- **【P2-05】Auto-Turbo 加速後の現在並列数・サイズ区分に応じて非圧縮比較ベースラインを動的再取得 (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**:
  - `dynamicUncompressedBaselineResolver` と `SiteCompressionCapabilityCache` の動的照会により、転送開始時（例: 5 並列）だけでなく加速後（例: 12 並列・16 並列）の現在並列数に一致する非圧縮実績で公平に圧縮性能を比較（通常転送・事前バックアップ双方）。
- **【P2-06】Auto-Turbo OFF かつ Auto-Compression OFF 時も非圧縮定常性能を独立学習 (`FtpTransferEngine.cs`)**:
  - 手動並列時の定常ウィンドウ計測条件から `EnableAutoCompression` 依存を外し、圧縮処理は一切実行しないまま有効定常区間の非圧縮ベースラインのみをローカルキャッシュへ蓄積。
- **【決定論的並行競合・結合テスト拡充】遷移通知順序逆転の拒否・接続確立中 SFTP ワーカー＆遅着圧縮接続・圧縮世代変化時の旧並列調整提案棄却・実ループバック HTTP WebDAV での 2 並列同時圧縮 GET 移行完了待機・Auto-Turbo 加速後の動的ベースライン再取得・両機能 OFF 時の非圧縮性能学習の 6 件の `[Fact]` テストを追加（計 717 実行ケース：3 OS Core 680 ケース ＋ Windows 37 ケース）**。

## [v1.7.4] - 2026-12-15 (v1.7.3 徹底レビュー P2 全 6 件の完全修正: 圧縮切替の統一状態遷移管理・再接続失敗リトライ横断の移行完了保証・並列数別圧縮回避＆ステータス分離・有効定常区間限定＆失敗ゼロ学習・評価対象外ウィンドウ明示リセット・WebDAV サイズ未知時の保守的通常転送)

### Fixed & Hardened (P2: 全 6 件完了 — 新機能追加なし・UI 変更なし・状態遷移を単一管理へ統合)
- **【P2-01】圧縮解除時の初回再接続失敗→再試行成功でも移行完了通知・実切替回数・Auto-Turbo 移行完了を 100% 保証 (`FtpTransferEngine.cs`)**:
  - `ExecuteWithRetryDetailedAsync()` にリトライループ横断の `modeSwitchPending` 状態を導入し、初回再接続で旧圧縮接続を切断後に一時失敗した場合も、次回以降の通常再接続成功時に確実に `onModeSwitchReconnectCompleted()` を発火（通常転送・バックアップ双方）。
- **【P2-02】圧縮フォールバック（SFTP 接続/再接続失敗・WebDAV 展開失敗）を含む全経路の圧縮状態遷移を単一管理へ統合 (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**:
  - `TransferCompressionRuntimeTracker` へ統一コールバック `onCompressionModeTransitionChanged(bool transitionInProgress)` を新設。実測性能低下・`RecordFallback()`・`RecordAppliedStandardSwitch()`・`ObserveSftpConnectionNegotiated()`・`MarkWorkerExited()` の全経路が単一ロック配下で状態遷移し、Auto-Turbo 2.0 へ漏れなく移行開始／基準初期化を通知。
- **【P2-03】性能低下による圧縮回避キャッシュへ並列数を追加し、`ServerUnsupported` と `AvoidedByPerformanceHistory` を明確に分離 (`TransferCompressionEngine.cs`)**:
  - `_conditionAvoidance` を `(サイト, プロトコル, 方向, サイズ区分, 並列数)` 単位へ分離し、`AreWorkersComparable()` を満たす同等並列数の条件のみへ適用（例: 20 並列の CPU 負荷回避が 5 並列へ波及しない）。
  - `TransferCompressionStatus.AvoidedByPerformanceHistory` を新設し、サーバー非対応と性能学習による回避をレポート・JSON で明確に区別。
- **【P2-04】無効な性能計測値（定常ウィンドウ 0 件の全体平均値・未計測手動並列数・部分失敗あり）の学習保存を厳禁化 (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**:
  - `RecordSteadyThroughputForLearning()` を新設し、有効な定常ウィンドウが 1 件以上存在しない場合は代替値（`finalPerfReport.AverageMBps` 等）を保存しない。
  - 通常転送・バックアップ双方で `FailedFiles == 0`・`CanceledFiles == 0` を学習保存の必須条件に追加し、手動並列モードも時間加重実処理ワーカー数で記録。
- **【P2-05】転送量ゼロ・安定化待機・スロットル発生時の連続低下カウントリセット漏れを根絶 (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**:
  - `NotifyNonEvaluatedWindowReset()` を新設し、安定化待機 (`inStab`)・転送量ゼロ区間・サーバー制限スロットル発生時に明示的に `_consecutiveDegradations = 0` へリセット。
- **【P2-06】WebDAV ダウンロードで `PROPFIND` によっても元ファイルサイズが確認できない場合は保守的に通常（非圧縮）GET を選択 (`RemoteStorageClients.cs`)**:
  - `DownloadFileCoreAsync()` で `resolvedExpectedSize < 0` のまま確定できない場合、展開後の完全性サイズ検証ができないため `Accept-Encoding` を付与せず通常の非圧縮 `GET` で安全に取得。
- **【自動回帰テスト・状態遷移統合テスト拡充】圧縮解除の初回再接続失敗→再試行成功での移行完了検証・WebDAV フォールバック時の Auto-Turbo 基準初期化・並列数別圧縮回避＆ステータス分離・定常ウィンドウ 0 件学習拒否＆非評価ウィンドウリセット・元サイズ未知 WebDAV の保守的通常 GET の 5 件の `[Fact]` テストを追加（計 711 実行ケース：3 OS Core 674 ケース ＋ Windows 37 ケース）**。

## [v1.7.3] - 2026-12-15 (v1.7.2 徹底レビュー P2 全 6 件の完全修正: SFTP 圧縮解除再接続の共通再接続管理統合・同等並列数＆指標一致の圧縮比較キャッシュ・手動並列時の圧縮性能学習保存・評価対象外/条件変化時の連続低下リセット・圧縮切替後の Auto-Turbo 基準再確立・WebDAV 圧縮ダウンロードの元サイズ＆エンコーディング完全性検証)

### Fixed & Hardened (P2: 全 6 件完了 — 新機能追加なし・UI 変更なし・結合テスト拡充)
- **【P2-01】SFTP 圧縮解除時の再接続を共通再接続管理 (`ExecuteWithRetryDetailedAsync`) へ完全統合 (`FtpTransferEngine.cs`)**:
  - 個別切断・再確立コードを廃止し、`shouldReconnectForModeSwitch` と `onModeSwitchReconnectCompleted` により従来の `RunManagedReconnectStepAsync` を経由（再接続中ワーカー状態更新・最新並列上限確認と余剰縮退・グローバル待機・再接続回数計測を通常転送・バックアップ双方で統一）。
- **【P2-02】圧縮・非圧縮の比較キャッシュへ並列数・MB/s・files/s・個別 TTL を保持し同等条件のみで厳密比較 (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**:
  - `ThroughputComparisonEntry` に `Workers`・`CompressedFilesPerSec`・`UncompressedFilesPerSec` とそれぞれの計測時刻を保存し、`AreWorkersComparable()`（完全一致または ±1 / ±15% 以内）を満たす有効期限内のベースラインのみを比較。小容量（`Small`）は `files/s`、それ以外は `MB/s` で評価。
- **【P2-03】Auto-Turbo OFF（手動並列）時も通常転送・バックアップの圧縮／非圧縮実測性能を独立学習保存 (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**:
  - `RecordFinalThroughputForLearning()` の呼び出しを `throughputOptimizer != null` から分離し、有効定常ウィンドウの重み付き平均（`MB/s`・`files/s`・並列数・サイズ区分）を `Auto-Turbo ON/OFF` 双方で `SiteCompressionCapabilityCache` へ保存。
- **【P2-04】評価対象外ウィンドウや条件変化時に連続性能低下カウント (`_consecutiveDegradations`) を確実にリセット (`TransferCompressionEngine.cs`)**:
  - 持続性不足・並列数変更・安全制御中・Auto-Turbo 探索中のウィンドウ、および前回評価時からサイズ区分または並列数が変化した場合に `_consecutiveDegradations = 0` へリセットし、同一条件の連続低下のみで圧縮解除を実行。
- **【P2-05】圧縮切替移行中の Auto-Turbo 探索保留と切替後の評価基準再確立 (`TransferPerformanceMonitor.cs`, `TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**:
  - `ThroughputAutoTurboOptimizer.NotifyCompressionModeChanged()` および `IsTransitioningCompression` を導入し、既存圧縮ワーカーの移行中は通常の性能探索を保留、移行完了後は古い圧縮ベースラインをクリアして新しい通常通信条件で評価基準を再確立（サーバー制限時の安全減速は従来どおり即時実行）。
- **【P2-06】WebDAV 圧縮ダウンロードの未対応エンコーディング拒否・ワイヤー長＆展開後元ファイルサイズ完全性検証 (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**:
  - `CopyResponseBodyWithIdleReadTimeoutAsync()` で多重／未対応 `Content-Encoding` を拒否し、圧縮時のワイヤー受信サイズと展開後の元ファイルサイズ（`DownloadFileCoreAsync` へ渡す既知サイズまたは `PROPFIND getcontentlength`）を検証。不一致時は一時ファイルを削除して既存ファイルを保護。
- **【自動回帰テスト・ワーカープール結合テスト拡充】実ワーカープール経由の SFTP 圧縮解除＆統一再接続検証・異並列数誤比較防止＆小容量 `files/s` 評価・手動並列時の学習保存＆連続低下リセット・圧縮切替後の Auto-Turbo 基準再確立・WebDAV 圧縮サイズ切り詰め検出の 5 件の `[Fact]` テストを追加（計 706 実行ケース：3 OS Core 669 ケース ＋ Windows 37 ケース）**。

## [v1.7.2] - 2026-12-15 (v1.7.1 徹底レビュー P2 全 8 件の完全修正: PreScan 中断時接続解放保証・WebDAV RFC 1950 deflate［ZLibStream］＆破損時フォールバック・WebDAV 全実転送観測による混在学習精度・手動並列 Auto-Compression 最適化・並列/圧縮非競合評価・条件別圧縮回避分離・単調シーケンス番号による並行テレメトリー順序保証・既存接続のファイル境界通常転送移行)

### Fixed & Hardened (P2: 全 8 件完了 — 新機能追加なし・UI 変更なし・安定性＆整合性に集中)
- **【P2-01】PreScan 並列接続確立の中断・例外時における接続リークを根絶 (`FtpTransferEngine.cs`)**:
  - `ConnectPreScanClientsParallelCoreAsync()` を新設し、接続成功直後に排他ロック配下へ所有権登録。キャンセルや全失敗時は全タスク終了後に成功済み接続および遅延完了接続を 100% 確実に `DisposeAsync()` する構造へ刷新。
- **【P2-02】WebDAV の HTTP 標準 `deflate`（RFC 9110 / RFC 1950 zlib 形式）完全対応＆展開失敗時の安全フォールバック (`RemoteStorageClients.cs`)**:
  - `HttpStreamTransferHelper` の `deflate` 展開を `DeflateStream` から .NET 標準の `ZLibStream` へ修正。
  - `WebDavRemoteStorageClient.DownloadFileAsync()` で `InvalidDataException` 等の展開エラーが発生した場合は不完全ファイルを削除し、非圧縮 `GET` へ自動フォールバックしてファイル完全性を維持。
- **【P2-03】WebDAV の非圧縮対象ファイルも含む全実ダウンロードを観測して `Mixed` 混在分類を厳密化 (`RemoteStorageClients.cs`, `TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**:
  - `CopyResponseBodyWithIdleReadTimeoutAsync()` が全ダウンロードで観測通知を発行し、`compressionWasRequested` フラグで「意図的な通常転送（`.gz`/`.jpg` 等）」と「サーバー非対応応答」を厳密区別したうえで `Mixed` 混在学習除外を正確に適用。
- **【P2-04】Auto-Turbo OFF（手動並列）時も通常転送・事前バックアップ双方で Auto-Compression 実測最適化が動作するよう独立経路を実装 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `RunManagedWorkerPoolWithSlotAsync()` へ `onEvaluateManualCompression` を追加し、ジョブ完了時および 1 秒周期評価トリガーの双方で手動並列時の実測圧縮性能評価を実行。
- **【P2-05】並列数最適化と圧縮最適化の同時変更・無効ウィンドウ評価・不当条件比較を構造的に禁止 (`TransferPerformanceMonitor.cs`, `TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**:
  - `ThroughputAdjustmentProposal.WindowWasSustained` を追加し、圧縮評価を並列最適化確定後 (`OnSafetyOutcome`) へ移動。持続済み・並列変更なし・安全制御なし・`Optimized`（または `Manual`）かつ同サイズ区分・近傍並列数の比較可能条件を満たすウィンドウのみで圧縮評価を実行。
- **【P2-06】サーバーの圧縮対応能力と転送条件別の圧縮性能回避を完全分離 (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**:
  - `SiteCompressionCapabilityCache` を `_serverCapabilities`（サイト×プロトコル）と `_conditionAvoidance`（サイト×プロトコル×方向×サイズ区分）へ完全分離し、特定条件の性能低下が別方向・別サイズ区分へ波及する問題を解消。またクライアント側が意図的に選んだ非圧縮接続 (`compressionWasRequested=false`) をサーバー非対応として誤記録しないよう修正。
- **【P2-07】単調増加 `SequenceNumber` による圧縮テレメトリー並行更新の順序保証＆終了時確定同期 (`TransferCompressionEngine.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `TransferCompressionTelemetry.SequenceNumber` を導入し、`TransferPerformanceMonitor.SetCompressionTelemetry()` で古いスナップショットによる巻き戻り上書きを拒否。さらに通常転送・バックアップ双方の `BuildFinalReport()` 直前にランタイムトラッカーの最終状態を強制同期。
- **【P2-08】圧縮解除を既存接続にもファイル境界で安全反映＆判断回数と実切替回数を分離 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `TransferCompressionEngine.cs`)**:
  - SFTP は既存圧縮接続を次ファイル開始前の安全な境界で切断→非圧縮再接続へ順次移行、WebDAV はライブ判定により次ファイルから即座に通常 `GET` へ移行（実行中ファイルの中断・破損・二重転送ゼロ）。`DisableDecisionCount` と `AppliedStandardSwitchCount` を明確に分離出力。
- **【自動回帰テスト・実通信結合テスト拡充】PreScan 中断時リーク 0 検証・実ループバック HTTP WebDAV サーバー（RFC 1950 deflate・破損 deflate フォールバック・混在 `Mixed` 分類）・手動並列 Auto-Compression 評価・非競合＆条件別回避＆実切替カウント・並行テレメトリー順序保証の 5 件の `[Fact]` テストを追加（計 701 実行ケース：3 OS Core 664 ケース ＋ Windows 37 ケース）**。

## [v1.7.1] - 2026-12-15 (v1.7.0 徹底レビュー P2 全 7 件の完全修正: WebDAV 厳密ファイル単位透過圧縮＆実測テレメトリー統合・純粋/混在圧縮学習分離・再接続時圧縮状態共通化・実測性能/CPU 負荷による Auto-Compression 自動最適化・Auto-Turbo 最大/最小稼働数厳密検証＆全経路終盤ロック・PreScan 並列ハンドシェイク)

### Fixed & Hardened (P2: 全 7 件完了 ＋ PreScan 接続並列化)
- **【P2-01】WebDAV ダウンロードの圧縮適用状態・実測通信量を性能レポート・ログ・JSON・性能学習へ一貫反映 (`TransferCompressionEngine.cs`, `RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**:
  - `TransferCompressionRuntimeTracker` を新設し、WebDAV ダウンロードの実測圧縮エンコーディング (`http-gzip` / `http-deflate`)・実測圧縮通信量 (`MeasuredCompressedWireBytes`)・元データ量 (`MeasuredOriginalBytes`)・通信量削減率を通常転送および事前バックアップ双方の性能レポート・ログ・`transfer_result.json` へ一貫反映。
- **【P2-02】圧縮時・非圧縮時の性能学習混在を根絶 (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**:
  - 読み込み時は `SiteCompressionCapabilityCache.IsConfirmedCompressionSupported()` により実際に圧縮対応が確認済みのサイトでのみ圧縮プロファイルを参照。
  - 保存時は `CompressionLearningState`（`PureCompressed` / `PureUncompressed` / `Mixed`）で分類し、再接続フォールバックや動的切替で圧縮・非圧縮が混在した転送 (`Mixed`) は学習キャッシュへの汚染を防ぐため確実に除外。
- **【P2-03】初回接続と再接続の圧縮状態・フォールバック計測・キャッシュ更新を完全共通化 (`FtpTransferEngine.cs`, `TransferCompressionEngine.cs`)**:
  - 通常転送・事前バックアップ双方の初回接続と再接続が同一の `TransferCompressionRuntimeTracker` 経由で `ShouldUseCompressionForNewConnection()`・`RecordFallback()`・`ObserveSftpConnectionNegotiated()`・`ObserveWebDavDownloadTransfer()` を実行。
- **【P2-04】Auto-Compression へ実測性能・CPU 負荷による動的自動解除と均等ストライド大量サンプリングを実装 (`TransferCompressionEngine.cs`, `FtpTransferEngine.cs`)**:
  - 4,000 件超の大量転送でも先頭だけでなくキュー全体を均等ストライドサンプリングして圧縮適性を偏りなく判定。
  - `EvaluateMeasuredPerformance()` により、Auto-Turbo 2.0 の探索と競合しない定常状態 (`Optimized` / `Manual`) で非圧縮実績比 -15% 以上の速度低下・プロセス CPU 負荷 85% 以上・実測圧縮削減率 5% 未満が 2 連続ウィンドウ続いた場合、以降の接続を自動で通常転送へ切り替え (`DisabledByPerformanceGuard`)、サイト別比較キャッシュ（TTL 60 分）へ学習。
- **【P2-05】Auto-Turbo 2.0 の実処理ワーカー数上限・下限・時間加重平均検証を厳密化 (`TransferPerformanceMonitor.cs`)**:
  - `windowMaxActiveWorkers` および `windowMinActiveWorkers` を実際に適用し、減速途中の最大超過（例: 目標 9 に対し最大 12）や増速途中の最小未達（60% 未満）が混在した区間を確実に除外。
- **【P2-06】転送終盤の探索抑制を初期探索・上方向探索・下方向探索の全経路へ統一適用 (`TransferPerformanceMonitor.cs`)**:
  - 統一 `isQueueTail` 判定により、初期ベースライン確立時や下方向探索中に転送終盤へ移行した場合も追加の並列変更を行わず安全に `LockOptimal` へ収束（サーバー制限時の安全減速は従来どおり即時実行）。
- **【P2-07】WebDAV の HTTP 自動展開をクライアント全体 OFF へ変更し、圧縮適性 GET のみ厳密ストリーミング展開 (`RemoteStorageClients.cs`, `docs/01_SYSTEM_SPECIFICATION.md`)**:
  - `SocketsHttpHandler.AutomaticDecompression = DecompressionMethods.None` を常時維持し、圧縮適性ファイルの `GET` のみ明示的に `Accept-Encoding` を付与して実 `Content-Encoding` (`gzip`/`deflate`) を `GZipStream` / `DeflateStream` でストリーミング展開。`.gz`/`.zip` 等は一切展開せず生バイト列を 100% そのまま保存。
- **【PreScan 追加高速化】`PrepareUploadBatchOptimizationPreScanAsync()` の事前スキャン用複数接続（最大 4 本）の確立自体も 50ms ずらしで並列化 (`FtpTransferEngine.cs`)**。
- **【自動回帰テスト・実通信結合テスト・500 ファイルベンチマーク拡充】実ループバック HTTP WebDAV サーバー結合テスト（`gzip` HTML と生 `.gz` の SHA-256 検証）・混在学習除外＆再接続フォールバック・均等ストライド＆実測動的自動解除・厳密ワーカー上下限＆全経路終盤ロック・500 ファイル/18 MB ベンチマークの 5 件の `[Fact]` テストを追加（計 696 実行ケース：3 OS Core 659 ケース ＋ Windows 37 ケース）**。

## [v1.7.0] - 2026-12-15 (Auto-Compression［通信時自動圧縮・既定 ON］＋実環境ログ分析に基づく Auto-Turbo 2.0 過剰振動根絶＆親フォルダ事前スキャン最大 4 並列化)

### Added & Improved (安定性維持・内部高速化メイン・シンプル UI)
- **Auto-Compression（通信時自動圧縮・既定 ON）を新規実装 (`TransferCompressionEngine.cs`, `RemoteStorageClients.cs`, `FtpTransferEngine.cs`, `AppSettings.cs`)**:
  - サーバー側への追加ソフト設置・設定変更ゼロ、保存ファイルの内容・拡張子・サイズ・ハッシュ値改変ゼロを絶対条件とし、テキスト・HTML・CSS・JS・PHP・JSON・CSV・SQL 等の圧縮適性比率が一定以上のバッチのみ透過圧縮を適用（ZIP・画像・動画中心のバッチは自動で通常転送を選択）。
  - **SFTP**: `SSH.NET` 標準の認証後遅延圧縮（`zlib@openssh.com` 最優先、`zlib` 次点、非対応サーバーは自動 `none`）に対応。圧縮接続例外時は即座に通常接続へ安全フォールバックし、サイト別キャッシュ（TTL 60 分・永久固定なし）へ記録。
  - **WebDAV ダウンロード**: 圧縮適性ファイルの `GET` レスポンスのみ HTTP 標準 `gzip` / `deflate` の透過展開を適用（アップロードは保存内容保護のため非圧縮維持）。
  - **FTP / FTPS・Amazon S3**: `FluentFTP 52.1.0` の `MODE Z` データストリーム未対応および S3 オブジェクト表現保護の観点から安全に通常転送を維持し、レポートに状態を明示。
  - **性能学習の分離**: `SitePerformanceProfileCache` に `CompressionActive` を追加し、圧縮時と非圧縮時の最適並列学習が混在しないよう分離。
  - **最小限のシンプル UI (`MainForm.cs`, `MainWindow.cs`)**: 3 OS 共通で折りたたみ転送設定パネル内（`Auto-Turbo` の横）に `Auto-Compression` チェックボックス 1 個（既定 ON、明示 OFF は再起動・更新後も維持）のみを追加。
- **実環境アップロードログ（519 ファイルで 39 回振動・PreScan 31.2 秒）に基づく本質的高速化 (`TransferPerformanceMonitor.cs`, `TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - **Auto-Turbo 2.0 過剰探索・往復振動の根絶 (`ThroughputAutoTurboOptimizer.CreateForProduction`)**: 最適化確定後の最低維持時間（25 秒）・3 連続ウィンドウでの持続的低下でのみ下方向再探索・キュー終盤ロック（残件数 < 並列数×2）・8%改善 / 15%低下ヒステリシスを導入（サーバー接続制限時の安全減速は従来どおり即時実行）。
  - **最適化根拠指標の明示＆並列変更回数計測**: 最適化ログへ `(files/s)` / `(MB/s)` の判定根拠を明示し、性能レポートと `transfer_result.json` へ `OptimizationChangeCount` および `CompressionTelemetry` を追加。
  - **親フォルダ事前スキャン (`PreScan`) の深さ階層別・最大 4 並列化 (`PreScanParentDirectoriesParallelByDepthCoreAsync`)**: 浅い階層から順に独立フォルダを最大 4 並列でスキャンしつつ、不在確定した親配下のサブフォルダはサーバー問い合わせなしで即スキップ（失敗時は自動フォールバック）。
- **【自動回帰テスト拡充】Auto-Compression 判定＆キャッシュ・SSH 圧縮アルゴリズム優先順・設定移行＆明示 OFF 保持・本番 Auto-Turbo 2.0 振動抑止・深さ階層別並列 PreScan・圧縮/非圧縮学習分離・圧縮テレメトリ出力の 7 件の `[Fact]` テストを追加（計 691 実行ケース：3 OS Core 654 ケース ＋ Windows 37 ケース）**。

## [v1.6.4] - 2026-12-15 (v1.6.3 徹底レビュー P2 全 7 件の完全修正: 原子的性能計測スナップショット・時間加重実処理並列数・適用後安全世代再照合・バックアップ詳細性能レポート引き継ぎ・転送セッション統一時計・転送中サイズ判定＆一貫学習・ベンチマーク既存ファイル隔離保護)

### Fixed & Hardened (P2: 全 7 件完了 — 性能計測・Auto-Turbo 2.0 基盤を完全安定化)
- **【P2-01】単一ロックでの原子的評価区間取得＆ロールオーバー＋スロットル時のバイト/件数基点同時リセット (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `TryConsumeAtomicPerformanceWindow()` / `AtomicPerformanceWindowSnapshot` を新設し、経過時間・バイト増分・完了件数・ウィンドウサイズ構成・時間加重実処理数を単一ロック内で原子的に取得＆次区間へ切替（取得〜リセット間の並行完了取りこぼしを根絶）。
  - `NotifyServerThrottleOrSafetyBackoff()` へ最新バイト数・完了件数を同時反映し、`ResetPerformanceWindowBaseline()` と合わせて減速前データの混入を完全に遮断。
- **【P2-02】実処理並列数 (`ProcessingWorkers`) の純粋使用＋ステップ遷移による時間加重平均積分 (`TransferPerformanceEngine.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `RunManagedWorkerPoolWithSlotAsync` から `Math.Max(Processing, Active)` を撤廃し、実際にジョブ処理中の `ProcessingWorkers` を直接評価へ供給。
  - `WorkerPoolRuntimeCounters` の状態変化コールバックと `RecordProcessingWorkersChanged()` により、通知頻度の偏りに左右されない正確な時間加重平均 (`TimeWeightedAverageProcessingWorkers`) を算出。
- **【P2-03】安全判定適用後・ワーカー起動後の世代番号 (`AppliedSafetyEpoch`) ＆現在並列数の最終再照合 (`TransferPerformanceEngine.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `TryApplyThroughputAdjustmentWithEpoch()` と `IsSafetyStateStillMatching()` を新設し、適用後のワーカー起動中に別ワーカーから安全減速が発生した場合でも `CommitProposalOutcome()` で古い加速状態・誤ログを確実に棄却。
- **【P2-04】事前バックアップ専用の詳細性能レポートを最終レポート・ログ・JSON・CSV へ完全引き継ぎ (`FtpTransferEngine.cs`, `TransferPerformanceMonitor.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `UploadBackupSummary.PerformanceReport` および `TransferPerformanceReport.BackupPerformanceReport` を新設し、バックアップの平均/最大速度・最適並列候補・再試行・再接続・待機時間・廃棄バイト数を最終レポートおよび `transfer_result.json` へ独立出力。
- **【P2-05】転送セッション統一時計 (`TransferSessionClock`) による開始・終了日時の完全一致＆親フォルダ事前確認キャンセル時の経過時間保持 (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - 全 4 エントリポイント開始時に `TransferSessionClock` を生成して引き継ぎ、事前工程分の未来方向ズレを根絶。親フォルダ事前確認 (`ParentPreScan`) 中のキャンセルでも経過時間を確実に保存。
- **【P2-06】転送中ジョブのサイズ区分 (`RecordJobStarted` / `RecordJobEnded`) 追跡＆同一最適条件からの一貫性能学習 (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - 完了 0 件の大容量ファイル転送中でも転送中ジョブのバイト量から `Large` / `Huge` を正確に判定（`Small` 誤判定を解消）。
  - `ThroughputAutoTurboOptimizer.TryGetBestProfileSnapshot()` により、最適候補が得られた同一評価条件の `(Bucket, OptimalWorkers, OptimalMBps, OptimalFps, ValidWindows)` を一貫して `SitePerformanceProfileCache` へ保存。
- **【P2-07】開発者ベンチマークの一意隔離サブディレクトリ保護＆完走 (`JobsAllCompleted`) と整合性検証 (`BenchmarkIntegrityStatus`) の厳密分離 (`TransferPerformanceMonitor.cs`)**:
  - 指定ディレクトリ配下に毎回 `ftpdx_bench_run_<guid>` を作成して既存ファイルへの上書き・削除を構造的に防止。SHA-256 検証無効時は `IntegrityStatus == NotVerified` / `IntegrityVerified == false`（`JobsAllCompleted == true`）と明確に区別。
- **【自動回帰テスト拡充】レビュー指定の全 11 観点を網羅する 7 件の決定論的 `[Fact]` テストを追加（計 684 実行ケース：3 OS Core 647 ケース ＋ Windows 37 ケース）**。

## [v1.6.3] - 2026-12-15 (v1.6.2 徹底レビュー P2 全 7 件の完全修正: 3 段階並列数調整［提案→安全判定→確定］・厳密状態別ワーカー計測・バックアップ長時間進捗評価・性能レポート全出力完全一致・探索キャンセル/失敗統合・本番 Auto-Turbo 2.0＋実ディスク検証ベンチマーク)

### Fixed & Hardened (P2: 全 7 件完了 — 3 領域の整合性を完全確立)
- **【P2-01】評価区間とローカル集計区間の完全同期＆縮退完了前ウィンドウの除外 (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `ThroughputAdjustmentProposal.WindowConsumed` を新設し、調整なし (`Action == None`) や安定化待機を含めウィンドウ消費時は必ずモニターの区間サイズ構成・実稼働並列数集計を同期リセット。
  - `PerformanceWindowObservation` に `MaxActiveWorkers` を追加し、12→9 並列への減速直後に 12 ワーカーが残存稼働中のウィンドウを 9 並列性能として誤学習しない上限検証を追加。
- **【P2-02】3 段階プロトコル（提案 → 安全判定 → 確定）による状態・ログ・実並列数の完全一致 (`TransferPerformanceMonitor.cs`, `TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `ProposeWindowAdjustment()` → `controller.TryApplyThroughputAdjustment()` → `CommitProposalOutcome()` の 3 段階へ分離。安全制御（`SafetyEpoch`・クールダウン・グローバル待機）で変更が拒否された場合、最適化エンジンの状態遷移や自動加速ログを一切発生させない構造へ刷新。
- **【P2-03】再接続中・縮退切断中ワーカーを実稼働数から厳密分離 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `WorkerPoolRuntimeCounters` をワーカー ID ベースの厳密状態集合（`ConnectingWorkers` / `ActiveWorkers` / `ProcessingWorkers` / `ReconnectingWorkers` / `DisconnectingWorkers`）へ刷新。再接続中およびクライアント切断処理開始直後に実稼働数から即時除外（サーバー接続枠は切断完了まで保持）。
- **【P2-04】事前バックアップへのライブ進捗コールバック・定期 Auto-Turbo 2.0 評価・再試行/再接続/待機計測の完全統合 (`FtpTransferEngine.cs`)**:
  - `BackupExistingRemoteFilesBeforeUploadAsync()` の `DownloadFileAsync` へ `SyncProgress<FtpProgress>` を接続し、大容量バックアップ中も約 1 秒間隔で Auto-Turbo 2.0 定期評価を実行。`WaitBackupGlobalThrottleTrackedAsync`・`onRetryAttempt`・`onReconnectAttempt`・`MarkReconnecting`・`CommitAndSwap` 計測も通常転送と完全統一。
- **【P2-05】性能レポート確定時点の凍結による JSON / CSV / 画面ログの完全一致＋全工程内訳の JSON 保存 (`FtpTransferEngine.cs`, `TransferPerformanceMonitor.cs`)**:
  - `FinalizeUploadPostTransferAsync()` で `BackupReconciliation` 完了後にレポートを凍結し、`transfer_result.json` 保存後に総所要時間を事後改変しないよう修正。`BuildTransferResultMetadataJson()` へ `performancePhaseWallSeconds`・`performanceWorkerSubPhaseSeconds`・`performanceScanErrorCount`・`performanceCanceledFiles` を完全記録。
- **【P2-06】探索キャンセル・探索失敗・フォルダ事前作成キャンセルの性能レポート統合 (`FtpTransferEngine.cs`, `TransferPerformanceMonitor.cs`)**:
  - `BuildScanCanceledPerformanceReport()` および `TransferPerformanceReport.ScanErrorCount` / `WithScanErrors()` を新設。ローカル探索・リモート探索・不明対象・フォルダ事前作成キャンセルの全経路で当該転送のレポートを生成して `LastTransferPerformanceReport` を更新し、探索エラー件数もレポートへ一貫反映。
- **【P2-07】ベンチマークハーネスの 3 段階 Auto-Turbo 2.0 遷移追跡＆実ディスク一時ファイル保存 SHA-256 検証 (`TransferPerformanceMonitor.cs`)**:
  - `BenchmarkRunMetrics` に `RampUpCount` / `StepDownCount` / `FinalTargetWorkers` / `ConcurrencyHistory` / `SimulatedBufferSha256Verified` / `RealDiskFileSha256Verified` を追加し、模擬メモリ比較と実ディスク一時ファイル＋原子リネーム＋SHA-256 検証を明確に区別。
- **【自動回帰テスト拡充】P2 全 7 件（無調整区間リセット＆縮退未完了除外・安全拒否時の無ログ/状態不変・再接続中＆切断中の実稼働数 0・JSON/CSV/ログ完全一致＆探索エラー統合・探索キャンセルレポート・実 Auto-Turbo 2.0 遷移＆実ディスク SHA-256 検証）の 6 件の `[Fact]` テストを追加（計 677 実行ケース：3 OS Core 640 ケース ＋ Windows 37 ケース）**。

## [v1.6.2] - 2026-12-15 (v1.6.1 徹底レビュー P2 全 7 件の完全修正: Auto-Turbo 2.0 双方向探索・区間ローカル計測・SafetyEpoch 競合根絶・事前バックアップ Auto-Turbo 2.0 対応・全 11 工程計測＆ログ/保存完全一致・実稼働数＆キャンセル廃棄量分離・本番 Auto-Turbo 2.0 ベンチマーク直結)

### Fixed & Hardened (P2: 全 7 件完了)
- **【P2-01】最適化完了後の環境変化に伴う低並列方向への再探索 (`ProbeDown`) ＋大容量ファイル転送中の定期速度評価 (`TransferPerformanceMonitor.cs`, `TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `ThroughputAutoTurboOptimizer` に下方向探索 (`AutoTurboSpeedAction.ProbeDown`) を追加。最適化完了後に通信環境が悪化した場合、現在より少ない並列数へ探索し、低並列の方が高速なら新最適値へ追従（下げすぎで低下した場合は直前の並列数へ復帰して振動を防止）。
  - `WorkerPoolRuntimeCounters.RequestThroughputEvaluation()` により、大容量ファイルの長尺転送中でも約 1 秒間隔の進捗通知から定期的な Auto-Turbo 2.0 評価を実行。
- **【P2-02】評価区間ローカルのサイズ区分・区間実稼働並列数検証＆サーバー制限時の旧速度値流用防止 (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `TransferPerformanceMonitor.CaptureWindowObservation()` により、累積件数ではなく「現在ウィンドウ内のみのファイルサイズ構成」と「ウィンドウ内の最小／平均実稼働並列数」を一体サンプルとして評価し、立ち上げ途中の未達サンプルを除外。
  - `NotifyServerThrottleOrSafetyBackoff()` で `safeLimit` 超のサンプルを破棄し、未計測の並列数へ高並列時の `BestMBps` が残る不整合を解消。
- **【P2-03】単調増加 `SafetyEpoch` と一時減速クールダウンによる性能最適化と安全制御の競合根絶 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `AutoTurboConcurrencyController` に `SafetyEpoch` および `IsInTemporaryBackoffCooldown` を導入。`TryApplyThroughputAdjustment()` 適用直前にエポック一致・グローバル待機・一時減速クールダウンを原子検証し、評価途中で安全減速が発生した古い性能判断を確実に破棄。
- **【P2-04】事前バックアップへの独立 Auto-Turbo 2.0 実効速度最適化の全面適用 (`FtpTransferEngine.cs`)**:
  - `BackupExistingRemoteFilesBeforeUploadAsync()` に独立した `TransferPerformanceMonitor`・`ThroughputAutoTurboOptimizer`・`WorkerPoolRuntimeCounters` および `Direction = "Backup"` の独立性能学習プロファイルを導入。
- **【P2-05】全 11 工程の計測完備・ログ／保存レポートの完全一致・早期中断時のレポート更新 (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `JobBuild`・`ResultSave` を実時間フェーズとして計測し、並行ワーカー内部の `ServerConnect`・`CommitAndSwap` を独立したワーカー累積内訳 (`WorkerSubPhaseDurations`) として計測（`TotalWallDuration` との矛盾を防止）。
  - 共通集約 `FinalizeUploadPostTransferAsync()` により、`BackupReconciliation` 完了後に単一の確定レポートをログ・`LastTransferPerformanceReport`・`TransferResult`・`transfer_result.json` へ一括反映。早期中断・キャンセル時も当該転送のレポートを生成して前回レポートの残留を解消。
- **【P2-06】手動モード含む全モードの実稼働並列数計測・キャンセル廃棄量 (`DiscardedBytes`) 分離・`CanceledFiles` ＆改善率基準 (`MB/s` / `files/s`) 明示 (`TransferPerformanceEngine.cs`, `TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `WorkerPoolRuntimeCounters` により手動並列モードでも設定並列数ではなく実際の接続稼働数・接続中数・最大実稼働数を正確に計測。
  - ストリーム転送中のキャンセルおよび最終失敗で廃棄された途中バイトを `totalBytes` / `perfMonitor` から確実に減算して `DiscardedBytes` へ分離計上し、`RetriedBytes`（再試行重複量）と明確に区別。
- **【P2-07】開発者ベンチマークハーネスへの本番 Auto-Turbo 2.0 直結＆SHA-256 ペイロード整合性検証 (`TransferPerformanceMonitor.cs`)**:
  - `TransferBenchmarkHarness.RunControlledPoolBenchmarkAsync()` で実際に `ThroughputAutoTurboOptimizer` と `WorkerPoolRuntimeCounters` を稼働させ、`VerifyPayloadSha256` による実バイト列ハッシュ一致検証と `IsSimulatedBenchmark = true` の明示を追加。
- **【自動回帰テスト拡充】P2 全 7 件（下方向探索・ウィンドウローカル計測＆スロットル時クリア・SafetyEpoch 競合破棄・手動モード実稼働数＆定期評価・早期中断レポート＆ワーカーサブフェーズ分離・本番 Auto-Turbo 2.0 ベンチマーク＆SHA-256 検証）の 6 件の `[Fact]` テストを追加（計 671 実行ケース：3 OS Core 634 ケース ＋ Windows 37 ケース）**。

## [v1.6.1] - 2026-12-15 (v1.6.0 徹底自己監査による全面強化: Auto-Turbo 2.0 状態遷移＆過渡期リセット・全 11 工程実測統合・Retry/Reconnect/重複通信量計測・3 OS 詳細性能ログ＆macOS メニュー完備・CS0414 警告 0 件化)

### Fixed & Hardened (v1.6.0 監査で検出した全 10 項目の修正)
- **Auto-Turbo 2.0 状態遷移＆過渡期リセットの厳密化 (`TransferPerformanceMonitor.cs`)**:
  - 速度低下による自動減速 (`BackingOff`) またはスロットル (`Throttled`) 後に最適並列数で速度が安定した際、確実に `Optimized` 状態へ確定遷移するよう修正（`BackingOff` 張り付き不具合を解消）。
  - 並列数変更直後の安定化待機期間（`_stabilizationDelay`）中はサンプル基点を最新値へリセットし、旧並列数の過渡期バイト数が次ウィンドウの評価を汚染しないよう修正。
  - 書き込み専用の未使用フィールド 2 件（`_consecutiveImprovements`, `_lastEvaluatedWorkers`）を除去し、コンパイル警告（CS0414）ゼロを保証。
  - 過去の信頼できる性能学習プロファイル (`SitePerformanceProfileCache`) がある場合、5 並列開始＆安全上限厳守を維持しつつ段階加速のステップを効率的に誘導するよう接続。
- **全工程の実時間計測＆Retry / Reconnect / ThrottleWait / 重複通信量 (`RetriedBytes`) の完全配線 (`TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - `UploadPathsAsync` / `DownloadFilteredAsync` / `ExecutePreparedJobsAsync` / `RetryFailedItemsAsync` で先行工程（`LocalScan` / `RemoteScan` / `ParentPreScan` / `PreUploadBackup`）および後続工程（`BackupReconciliation`）の実時間を計測・統合（`WithPostPhaseDuration`）し、レポートと `transfer_result.json` の全工程内訳が実測どおりに記録されるよう修正。
  - リトライ・スキップ・失敗・縮退再キュー時のバイト数二重計上を解消し、`RetriedBytes`（重複通信量）・`RetryCount`・`ReconnectCount`・`TotalGlobalThrottleWait` をすべて実測接続。
- **ライブ性能表示の全モード対応・終了時ステータスバー復元・重複加速ログ解消 (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`)**:
  - `ReportProgressNow()` から 350ms 間引きでライブ速度・`files/s` を配信し、手動並列モードや大容量単一ファイル転送中でもリアルタイム表示に対応。
  - `EmitLivePerformanceSnapshotThrottled(force: true)` の後に `AutoTurboStatusChanged?.Invoke("")` を呼び出し、さらに両 OS の転送完了処理でもステータスバーのヒント文を確実に初期状態へ復元。
  - Auto-Turbo 2.0 稼働時の重複加速ログを解消。
- **3 OS UI・メニュー統一 (`MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - 3 OS の「表示」メニューへ「詳細性能計測ログを表示」トグルを追加し、`AppSettings.EnableDetailedPerformanceLog` とエンジンへ双方向接続。
  - macOS `NativeMenu` へ「直近の転送性能レポートを保存」を追加し、`CleanMnemonic()` へ `(&R)`・`(&P)` を追加してニーモニック残留を解消。`ExportLastPerformanceReportAsync()` の `StorageProvider` 取得とバックアップ中断警告表示も安全化。
- **【自動回帰テスト拡充】BackingOff→Optimized 遷移＆過渡期リセット・RetriedBytes＆前後工程統合・Retry/Reconnect 計測フック・性能学習ヒント安全上限厳守の 4 件の `[Fact]` テストを追加（計 665 実行ケース：3 OS Core 628 ケース ＋ Windows 37 ケース）**。

## [v1.6.0] - 2026-12-15 (次世代高速転送基盤: 転送性能計測エンジン・Auto-Turbo 2.0 実効速度最適化・最適化ログ＆転送性能レポート・ベンチマーク基盤 ＋ v1.5.5 レビュー残 P2 全 2 件修正)

### Added (v1.6.0 転送性能計測エンジン & Auto-Turbo 2.0)
- **転送性能計測エンジン `TransferPerformanceMonitor` を新設 (`src/FTPDX.Core/TransferPerformanceMonitor.cs`, `FtpTransferEngine.cs`)**:
  - 単調クロック＆固定長リングバッファにより、瞬間／移動平均／平均／最大転送速度（**MB/s** & **files/s**）、全 11 工程の実時間内訳、サイズ区分（Small / Medium / Large / Huge）、実稼働ワーカー数・最大稼働数、再試行率・失敗率・スロットル待機時間・メモリ使用量を低負荷で計測。
- **Auto-Turbo 2.0（実効速度ベース自動加速・減速・最適固定）を実装 (`ThroughputAutoTurboOptimizer`, `TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - 既存の安全制御（キャンセル ＞ 認証／セキュリティ ＞ サーバー制限 ＞ プロトコル上限 32/64）の下位レイヤーとして動作し、安全上限を絶対に超えずに実効速度（小容量は `files/s` 重視、大容量は `MB/s` 重視）が最大化する並列数を自動探索。
  - 実稼働ワーカー数が目標に到達した区間のみを採用し、ファイルサイズ区分変化時の誤学習防止・ヒステリシス（+5% 加速／-10% 減速）・安定化待機・転送終盤の不要探索抑制を搭載。
  - 速度低下検知時は進行中ファイルを中断せず最適候補へ安全縮退。最適化過程は `[速度計測]` `[⚡ 自動加速]` `[速度向上]` `[速度低下]` `[自動減速]` `[最適化完了]` としてリアルタイムにログ出力。
- **サーバー別性能プロファイルキャッシュ (`SitePerformanceProfileCache`)・完了時「転送性能レポート」＆ JSON / CSV ローカル保存 (`MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - 転送中はステータスバーへコンパクトな実効速度・`files/s`・稼働並列数・Auto-Turbo 状態を表示。
  - 完了時に `===== 転送性能レポート =====` をログ出力し、コマンドメニューの「📊 直近の転送性能レポートを保存」からローカルへ JSON / CSV 保存可能（外部送信なし）。
- **開発者向け再現ベンチマークハーネス (`TransferBenchmarkHarness`) を Core へ新設**。

### Fixed & Hardened (v1.5.5 徹底レビュー残 P2 全 2 件完了 — Auto-Turbo 既定 ON 仕様は厳守)
- **【P2-02】バックアップの失敗・未確認件数を Windows・macOS・Linux すべての最終画面へ明示表示 (`ServerProtectionPolicy.cs`, `MainForm.cs`, `MainWindow.cs`)**:
  - 共通ヘルパー `ServerProtectionHelper.FormatBackupFinalStatusSuffix()` を新設。`ReconciliationStatus == Verified` の場合でも `BackupSummary.FailedCount > 0` であれば失敗・未確認件数と新規件数を独立して最終ステータスへ表示。
- **【P2-03】事前バックアップ中の安全停止・キャンセル時の結果引き継ぎと `transfer_result.json` 保存を全経路へ統一 (`FtpTransferEngine.cs`, `MainWindow.cs`)**:
  - `UploadBackupSummary` に `SecurityRejected` / `UnexpectedWorkerExceptionCount` を追加し、共通集約 `FinalizeBackupAbortedOrCanceledUploadResultAsync()` を `UploadPathsAsync` / `ExecutePreparedJobsAsync` / `RetryFailedItemsAsync` のすべてへ適用。保存先が存在する場合は中断・キャンセル時も `transfer_result.json` を確実に記録し、macOS / Linux 版でもバックアップ中断理由を Windows 版と統一表示。
- **【自動回帰テスト拡充】P2-02・P2-03・性能計測エンジン・Auto-Turbo 2.0 加速/減速/サイズ変化耐性・安全上限優先＆性能プロファイル TTL・ベンチマークハーネス結合の 6 件の `[Fact]` テストを追加（計 661 実行ケース：3 OS Core 624 ケース ＋ Windows 37 ケース）**。

## [v1.5.5] - 2026-12-15 (実機テスト反映: 最大並列 32/64 開放＆Auto-Turbo 既定 ON 移行 ＋ v1.5.4 徹底レビュー P2 全 3 件の完全修正)

### Added & Tuned (実機フィードバック反映)
- **プロトコル別最大並列数の大幅拡張 (`TransferPerformanceEngine.cs`, `FfftpIniMigrator.cs`, `LocalizationManager.cs`, `lang/*.json`, `README*.md`)**:
  - 通常プロトコル（**FTP / FTPS / SFTP**）の最大並列数を **16 → 32 並列** へ引き上げ（既定 5 並列・11 以上高並列警告は維持）。
  - HTTP 並列に強い **WebDAV / Amazon S3** の最大並列数を **32 → 64 並列** へ引き上げ。
  - FFFTP INI インポート／エクスポートの並列数クランプもプロトコル別上限（32 / 64）へ対応。
- **Auto-Turbo 既定 ON の自然な適用 (`AppSettings.cs`, `MainForm.cs`, `MainWindow.cs`)**:
  - `SettingsVersion = 5` および `UserExplicitlyConfiguredAutoTurbo` フラグを導入。新規インストールおよび既定並列数（5）のまま未変更だった既存環境では Auto-Turbo を既定 ON とし、GUI で明示的に OFF を選んだユーザーや v1.4.x 以前で既定以外の手動並列数（例: 2〜3 並列）を設定していた環境の設定は引き続き保護。

### Fixed & Hardened (v1.5.4 レビュー P2 全 3 件完了)
- **【P2-01】事前バックアップの失敗・未確認件数が最終結果で 0 へ戻る不具合を修正 (`FtpTransferEngine.cs`)**:
  - `BuildCompletedUploadBackupSummary()` を新設。バックアップ失敗時の継続設定が有効な場合も `FailedCount = Math.Max(finalFailed, total - finalChecked)` を正確に保持し、確認失敗・未確認が残っている場合に「サーバー上に既存ファイルはありませんでした」と誤ログ出力しないよう修正。
- **【P2-02】HTTP 系（S3 / WebDAV）の接続済み 429 / 503 再試行でも最新のグローバル待機期限を必ず尊重 (`FtpTransferEngine.cs`)**:
  - `ExecuteWithRetryDetailedAsync()` で `attempt > 0` の全再試行（接続済み HTTP クライアントの 429 / 503 再試行を含む）の直前に `waitIfGloballyThrottledAsync(ct)` を必須実行するよう統一。
- **【P2-03】競合する異常終了理由の個別保持・優先度解決および `transfer_result.json` への完全記録 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `ManagedWorkerPoolSummary` に `AuthFailureMessage` / `SecurityRejectedMessage` / `UnexpectedExceptionMessage` / `ReplacementLimitMessage` を個別保持し、`ResolvePrioritizedReason()`（認証失敗 ＞ セキュリティ拒否 ＞ ワーカー異常 ＞ 補充上限）で一貫解決。
  - `BuildTransferResultMetadataJson()`（`transfer_result.json`）へ `securityRejected` / `fatalAbortReason` / `unexpectedWorkerExceptionCount` / `backupCheckedCount` / `backupBackedUpCount` / `backupNewFileCount` / `backupFailedCount` をすべて記録。
- **【自動回帰テスト拡充】P2 全 3 件・32/64 並列 INI 往復・v1.5.5 Auto-Turbo マイグレーションの 5 件の `[Fact]` テストを追加し、P1-01 無限ループ回帰テストのタイムアウト耐性も強化（計 655 実行ケース：3 OS Core 618 ケース ＋ Windows 37 ケース）**。

## [v1.5.4] - 2026-12-15 (v1.5.3 徹底レビュー P1 1 件 ＋ P2 全 4 件の完全修正: 共通ワーカープールの 4 不変条件［必ず終了・取りこぼしゼロ・解放完了まで枠保持・全接続経路の制限遵守］を確立)

### Fixed & Hardened (P1: 1 件 ＋ P2: 全 4 件完了)
- **【P1-01】ワーカー補充上限到達時の無限ループを根絶 (`TransferPerformanceEngine.cs`)**:
  - `SpawnAdditionalLocked()` が実際に起動したワーカー数を返すよう変更し、再キュー済みジョブが残って稼働ワーカー 0 件となった際に補充上限で 0 台しか起動できなかった場合は即座に安全終了 (`ReplacementLimitReached = true`, `RemainingRequeuedJobs` 記録) して従来の未完了ジョブ回収へ確実に引き継ぐよう修正。
- **【P2-01】縮退決定済みワーカーの接続枠を切断完了まで確実に保持 (`TransferPerformanceEngine.cs`)**:
  - `AutoTurboConcurrencyController` に `_retiringWorkerIds` (`RetiringWorkerCount`) を新設。`TryRetireIfExcessWorker()` で稼働集合から縮退中集合へ移管し、`clientSlot.DisposeCurrentAsync()` 完了後の `MarkWorkerExited()` まで `InFlightWorkerCount`（接続枠）を解放しない構造へ厳格化。
- **【P2-02】未接続状態からの復帰接続を共通再接続パイプラインへ完全統一 (`FtpTransferEngine.cs`)**:
  - `BackupExistingRemoteFilesBeforeUploadAsync()` および `ExecuteJobsAsync()` 内の直接 `ConnectClientAsync()` バイパス経路を廃止し、`ExecuteWithRetryDetailedAsync()` 内の `RunManagedReconnectStepAsync()`＋`isClientConnected` ゲートへ一元化。すべての接続復帰で最新のグローバル待機期限と並列上限確認を必須適用。
- **【P2-03】セキュリティ拒否・ワーカー異常終了・補充上限到達の具体的理由を最終転送結果と両 OS の画面表示へ反映 (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `TransferResult` に `SecurityRejected` / `FatalAbortReason` / `UnexpectedWorkerExceptionCount` を追加し、`CollectUnfinishedJobsWithSafetyFlags()`・バックアップ中断判定・両 OS の完了ステータス／ログへ明確に伝播。
- **【P2-04】ファイル数上限・ディスク容量・クォータ超過等の非並列エラーの誤学習を防止 (`TransferPerformanceEngine.cs`)**:
  - 広すぎた `"maximum number of"` 一致を同時接続・セッション固有文言へ絞り込み、`IsNonConcurrencyResourceLimitMessage()` とステータスコード (`550`/`552`/`452`/`413` 等) ガードを導入してファイル操作エラーによる並列上限キャッシュ汚染を根絶。
- **【自動回帰テスト拡充】P1-01 有限時間終了（タイムアウト検証付き）・縮退ワーカー切断中の枠保持・未接続状態からの共通再接続ゲート・安全停止／異常終了／補充上限の失敗リスト反映・非並列リソース上限エラー分類の 5 件の `[Fact]` テストを追加（計 650 実行ケース：3 OS Core 613 ケース ＋ Windows 37 ケース）**。

## [v1.5.3] - 2026-12-15 (v1.5.2 徹底レビュー P2 全 6 件の完全修正: 接続ライフサイクル一元管理・終了結果の構造化＆例外回収・Auto-Turbo 学習精度の厳格化)

### Fixed & Hardened (P2: 全 6 件完了)
- **【P2-01】接続クライアント所有権の一元管理による再接続後キャンセル時の解放漏れ根絶 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - 共通ワーカープール所有の `WorkerClientSlot<TClient>` を新設し、再接続で生成した新クライアントを即座にスロットへ登録。正常終了・失敗・キャンセル・予期しない例外のいずれでも最新クライアントが 100% 確実に解放される構造へ刷新。
- **【P2-02】再接続時のセキュリティ拒否をワーカープール全体の安全停止へ統一伝播 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `RetryExecutionResult`（`IsSecurityRejected` / `AbortedByLimitForRequeue`）と `ExecuteWithRetryDetailedAsync()`、`WorkerJobResult.IsSecurityRejected` を新設。転送・バックアップ途中の再接続で TLS 証明書不一致やホスト鍵拒否が発生した場合も、初期接続時と同様にワーカープール全体を即座に安全停止。
- **【P2-03】切断完了までの接続枠保持・再接続前上限確認（安全再キュー）・延長対応グローバルスロットル待機 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `RunManagedWorkerPoolWithSlotAsync()` の `finally` で `clientSlot.DisposeCurrentAsync()` の完了後にのみ `MarkWorkerExited()` を呼ぶよう順序を厳格化。
  - 再接続開始前にもグローバルスロットル待機と `TryRetireIfExcessWorker()` を検証し、上限縮小で余剰となったワーカーは新規接続を開かずにジョブを他ワーカーへ安全再配分 (`RequeueJob`)。
  - `WaitIfGloballyThrottledCoreAsync()` をループ化し、待機中に他ワーカーが延長したスロットル期限も確実に尊重。
- **【P2-04】既存学習上限がある状態での新たな確定上限反映を修正 (`TransferPerformanceEngine.cs`)**:
  - クールダウン窓内の `RecordThrottleSignal()` で `_hasLearnedCap` の有無ではなく「現在の安全上限 (`_effectiveCeiling`) より低い確定制限か否か」を判定するよう修正（例: 学習上限 8 → 一時減速 7 → 直後の確定制限で上限を確実に 7 へ更新）。
- **【P2-05】汎用 FTP 421 サービス停止・ローカルソケット枯渇・接続拒否の誤学習を排除 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `ConcurrencyErrorSeverity.ClientResourceExhaustion` を追加し、`SocketError.TooManyOpenSockets` 等をサーバー上限から分離。
  - FTP `421` のうち明確な同時接続・レート制限文言のみを `ConfirmedServerLimit` とし、`421 Service not available` / `Idle timeout` や `ConnectionRefused` / `503` は `TemporaryCongestion` へ分類。ファイル名中の数字誤爆を防ぐ単語境界判定も導入。
- **【P2-06】ワーカーの予期しない例外の全件回収と未完了ジョブ保全 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `RunManagedWorkerPoolWithSlotAsync()` 内で全ワーカーの予期しない例外を構造化回収 (`UnexpectedExceptions`) し、`!t.IsCompleted` フィルタを廃止して全ワーカータスクを順次確実に回収。`CollectUnfinishedJobsWithSafetyFlags()` による未完了ジョブ回収が常に実行されるよう保証。
- **【自動回帰テスト拡充】レビュー推奨の全 7 観点（再接続後キャンセル解放・再接続セキュリティ拒否全体停止・切断完了までの枠保持・スロットル期限延長ループ・既存学習上限 8→7 更新・汎用 421/ローカル枯渇分離・予期しないワーカー例外回収）の `[Fact]` テストを追加（計 645 実行ケース：3 OS Core 608 ケース ＋ Windows 37 ケース）**。

## [v1.5.2] - 2026-12-14 (v1.5.1 徹底レビュー P2 全 4 件の完全修正 ＋ 通常転送・バックアップ共通ワーカープール統合)

### Fixed & Hardened (P2: 全 4 件 ＋ 本番ワーカープール統合完了)
- **【P2-01】並列上限縮小後の予約済み接続待ちワーカーを接続開始前に自動中止 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `AutoTurboConcurrencyController.TryCancelConnectingIfExcess()` を新設し、スタッガー待機・グローバルスロットル待機・再試行前のすべてのタイミングで最新上限を再検証。上限縮小により余剰となった予約ワーカーはソケット接続自体を開かずに安全退出。
- **【P2-02】転送・バックアップ途中の再接続エラー分類・制限通知・再接続中状態の厳密管理 (`FtpTransferEngine.cs`, `TransferPerformanceEngine.cs`)**:
  - `ExecuteWithRetryAsync()` の `reconnect(ct)` 例外握りつぶしを廃止し、再接続時の認証失敗 (530)・セキュリティ拒否・接続制限 (`421`/`429`/`503`) を確実に分類・通知。
  - 再接続中は `MarkWorkerReconnecting()` により稼働ワーカー集合 (`_activeWorkerIds`) から分離管理し、接続復帰後に `MarkWorkerConnected()` で戻す一貫ライフサイクルを確立。
- **【P2-03】初期接続結果の構造化による認証エラー・セキュリティ拒否時の再試行＆補充即時停止 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `WorkerConnectOutcomeKind` (`Succeeded` / `AuthenticationFailed` / `SecurityRejected` / `ConcurrencyLimited` / `AbortedByLimit` / `TransientFailed` / `Canceled`) と `ConnectWorkerWithRetryStructuredCoreAsync()` を新設。認証失敗やホスト鍵・TLS 証明書拒否では 1 回目で即座に再試行・ワーカー補充を停止し全転送を安全中止。
- **【P2-04】一時混雑とサーバー固有上限の分離＆重複バースト通知の集約 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - `ConcurrencyErrorSeverity` (`ConfirmedServerLimit` vs `TemporaryCongestion`) を導入。`SocketError.ConnectionReset` や `503 Service Unavailable` 等の一時混雑は現バッチの一時減速に留めて 30 分学習キャッシュを汚染せず、回復後の再加速を許可。
  - 同一クールダウン窓（既定 2 秒）内に複数ワーカーから同時到達した制限通知を 1 回へ集約 (`RecordThrottleSignal`) し、過剰な連続縮退（8→7→6→5→4）を根絶。
- **【共通ワーカープール統合＆テスト強化】通常転送 (`ExecuteJobsAsync`)・事前バックアップ (`BackupExistingRemoteFilesBeforeUploadAsync`)・回帰テストのすべてが同一の本番エンジン `RunManagedWorkerPoolAsync` を使用する構成へ統一（バックアップの安全な動的加速にも対応）し、5 件の新規 `[Fact]` テスト（予約中止・再接続 421/530 伝播・認証＆セキュリティ無補充停止・一時障害補充完走・バースト集約＆一時混雑分離）を追加（計 638 実行ケース：3 OS Core 601 ケース ＋ Windows 37 ケース）**。

## [v1.5.1] - 2026-12-14 (v1.5.0 徹底レビュー P2 全 5 件の完全修正: Auto-Turbo 稼働状態ベース縮退・全経路接続制限即時検知・学習済み上限活用＆TTL/手動リセット・前処理キャンセル回収・旧版設定マイグレーション ＋ README 全面刷新)

### Fixed & Hardened (P2: 全 5 件完了)
- **【P2-01】Auto-Turbo 縮退時に稼働中の正常ワーカーまで終了する不具合を解消 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`)**:
  - 縮退判定をワーカー番号 (`workerIndex >= limit`) から **実稼働ワーカー集合 (`_activeWorkerIds` / `TryRetireIfExcessWorker`)** 基準へ刷新。初期接続失敗で欠番が生じても正常ワーカーが必要数だけ維持され、未処理ジョブを残さず完走（不足時の安全補充対応）。
- **【P2-02】接続制限の即時検知・上限学習を初期接続・通常転送・事前バックアップ・最終リトライの全経路へ統一 (`FtpTransferEngine.cs`)**:
  - `ConnectWorkerWithRetryCoreAsync()` で 1 回目の `421` / `429` / `MaxStartups` 接続制限を即座に通知し余剰リトライを打ち切る一方、通常の通信タイムアウト等では誤学習しないよう分離。
  - `ExecuteWithRetryAsync()` で最終リトライ失敗時も接続制限を通知し、`BackupExistingRemoteFilesBeforeUploadAsync()` にも Auto-Turbo 制御と制限通知を統一適用。
- **【P2-03】学習済み並列上限 (例: 12 並列) の範囲内加速を許可＋TTL 有効期限 (30 分) ＆GUI リセットメニュー追加 (`TransferPerformanceEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `AutoTurboConcurrencyController.RecordSuccess()` で `_hasLearnedCap` による無条件停止を撤廃し、次回以降も 5 並列から学習済み上限（`_effectiveCeiling`）まで安全に自動加速（上限超過は禁止）。
  - `LearnedSiteConcurrencyCache` へ既定 30 分の有効期限 (TTL) を追加し、3 OS のコマンドメニューに「⚡ Auto-Turbo 学習上限をリセット」を新設。
- **【P2-04】親フォルダ事前スキャン・新規フォルダ事前作成中のキャンセルを `CanceledItems` 再試行リストへ確実に回収 (`FtpTransferEngine.cs`)**:
  - 共通ヘルパー `BuildPreTransferCanceledResult()` を新設し、`UploadPathsAsync` / `ExecutePreparedJobsAsync` / `RetryFailedItemsAsync` / `ExecuteJobsAsync` すべての前処理キャンセルで既存バックアップや作成済みフォルダを破壊せず全未実行ジョブを再試行可能として返却。
- **【P2-05】既存ユーザーの手動並列設定を保護する設定マイグレーション (`AppSettings.cs`)**:
  - `SettingsVersion = 4` と `DeserializeWithMigration()` を導入。新規インストールは Auto-Turbo 既定 ON のまま、v1.4.x 以前からのアップデート時は既存ユーザーの手動 `DefaultWorkers` を勝手に Auto-Turbo へ切り替えず確実に維持。
- **【ドキュメント刷新】GitHub トップ `README.md` / `README.en.md` を v1.5.1 の全最新機能（Auto-Turbo・16/32 並列・親フォルダキャッシュ＆事前作成・重要サーバー保護・差分比較・連動移動・UI/UX 刷新）へ全面更新**。
- **【自動回帰テスト拡充】実マルチワーカープール結合テスト・接続制限即時検知＆最終試行通知・学習上限 12 加速＆TTL 失効・前処理キャンセル回収・v1.4.x アップグレード互換の 6 件の `[Fact]` テストを追加（計 633 実行ケース：3 OS Core 596 ケース ＋ Windows 37 ケース）**。

## [v1.5.0] - 2026-12-14 (最高速＆安全アップロード世代: Auto-Turbo 自動最適並列エンジン・親フォルダ一覧キャッシュ＆新規フォルダ事前一括作成・S3/WebDAV 32 並列開放＆11 以上高並列警告)

### Added & Performance (ファイル保全・安全性を一切犠牲にしない高速化アーキテクチャ)
- **【看板機能】⚡ Auto-Turbo（自動最適並列）モードを新設 (`TransferPerformanceEngine.cs`, `FtpTransferEngine.cs`, `AppSettings.cs`, `MainForm.cs`, `MainWindow.cs`)**:
  - デフォルト 5 並列の安全値から開始し、エラーなく連続成功すれば段階的に並列数を自動昇格（FTP/FTPS/SFTP: 最大 **16 並列**、Amazon S3 / WebDAV: 最大 **32 並列**）。
  - `421 Too many connections` / `HTTP 429` / `503` / `MaxStartups`・接続拒否を 1 回でも検知した瞬間に、そのサーバー (`SiteKey`) 固有の安全上限を自動学習・記憶 (`LearnedSiteConcurrencyCache`) し、余剰ワーカーを現在ファイル完了後に安全退出させて安定高速転送を維持。
  - 既定 ON（チェック解除で従来の手動固定並列も利用可能）、転送中はステータスバーへリアルタイムの Auto-Turbo 並列数／学習状態を表示。
- **プロトコル別の最大並列数管理＆ 11 以上設定時の警告ダイアログ (`TransferConcurrencyPolicy`, `MainForm.cs`, `MainWindow.cs`)**:
  - デフォルト並列数は **5** を維持しつつ、FTP / FTPS / SFTP は最大 **16**、HTTP 並列に強い **Amazon S3 / WebDAV は最大 32** へプロトコル連動切替。
  - 手動設定で **11 以上** へ引き上げようとした際は、接続制限・IP ブロック（Fail2ban）・レート制限のリスクを案内する確認警告ダイアログを表示（キャンセル時は元の安全値へ復元）。
- **バッチ親フォルダ一覧キャッシュ＆新規フォルダ事前一括作成による通信往復の大幅削減 (`UploadBatchOptimizationContext`, `FtpTransferEngine.cs`)**:
  - 複数ファイルアップロード開始時に親ディレクトリ一覧を浅い順に 1 回だけ事前スキャンしてキャッシュし、不在確定フォルダの配下への重複 `MLST` / `LIST` / `SIZE` 往復を大幅削減（事前バックアップ・事前上書き確認・`GetInitialOriginalSizeAsync` へ横断適用）。
  - 未作成の新規フォルダ群はワーカー起動前に浅い順で一括事前作成し、各ワーカーは `createRemoteDir: false` で高速送信（外部削除検知時は即座にキャッシュを無効化して `createRemoteDir: true` へ安全フォールバック）。
  - **ファイル保全 100% 維持**: 既存ファイル・同名ディレクトリ・シンボリックリンク・大小文字衝突・可視性未確認のドットファイルは一切キャッシュ省略せず、さらにコミット直前 (`BeforeCommitSwapAsync` / `CheckMainExistsAsync`) のライブ検証・上書き確認・事前バックアップ・復旧ジャーナルは 1 項目も省略しません。
- **【自動回帰テスト拡充】プロトコル別並列上限＆11 以上警告・Auto-Turbo 加速＆421 上限学習・サイト別学習キャッシュ・親フォルダキャッシュの安全性検証（既存/リンク/ドットファイル保護）・新規フォルダ事前一括作成＆無効化・要約表示の 6 件の `[Fact]` テストを追加（計 627 実行ケース：3 OS Core 590 ケース ＋ Windows 37 ケース）**。

## [v1.4.5] - 2026-12-14 (v1.4.4 徹底レビュー P2 全 3 件 ＋ P3 改善 2 件の完全修正: FTP 応答 6 状態統一分類・ProFTPD 空フォルダ対応の接続/閲覧統一・読み取り専用接続時の復旧失敗耐性・3 OS 失敗詳細統一＆手動列幅維持)

### Fixed & Hardened (P2: 全 3 件 ＋ P3: 2 件完了)
- **【P2-01】FTP 応答の 6 状態統一分類とディレクトリ存在確認の厳密化 (`FtpTransferEngine.cs`)**:
  - `FtpListingResponseCategory`（`EmptyDirectory` / `PathNotFound` / `PermissionOrAccessDenied` / `UnsupportedOrSyntax` / `TransientOrServerError` / `Unknown`）と `ClassifyFtpListingResponse()` を新設。
  - `550 Permission denied` / `550 Failed to open directory` / `501 Option -a not supported` / 曖昧な `"cannot be listed"` を決して `PathNotFound` や `EmptyDirectory` へ誤分類しないよう厳格化。
  - `CheckRemoteDirectoryExistsStrictlyFtpCoreAsync()` を新設し、親ディレクトリが不在の場合も上位階層の一覧確認（または既存空フォルダ確認）で確定できた場合のみ `NotFound` とし、権限拒否・シンボリックリンク・矛盾時は安全側 `Unknown` を維持。
- **【P2-02】ProFTPD 空フォルダ応答 (`450 No files found` 等) の対応を接続・通常閲覧・再帰 CHMOD 全体へ統一 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**:
  - 共通ヘルパー `ValidateAndFinalizeFtpListingOutcomeAsync()` を新設し、`ConnectClientAsync` の初期フォルダ検証および `FtpRemoteStorageClient.GetListingStrictAsync`（通常閲覧・全件取得・再帰 CHMOD）の双方へ統一適用。`DirectoryExists` で実在フォルダと確認できた場合のみ正常な空一覧として受理し、不在フォルダや権限拒否は確実にエラーを維持。
- **【P2-03】読み取り専用接続時の復旧ジャーナル取得失敗による接続状態不整合を解消 (`FtpTransferEngine.cs`)**:
  - `EvaluateReadOnlyConnectRecoveryDeferralAsync()` と `LastConnectRecoveryCheckState` を新設。読み取り専用接続時に復旧ジャーナル取得が失敗しても未処理例外で `ConnectAsync` を中断せず、読み取り専用保護と KeepAlive を正常維持したまま `Failed` 状態を記録・通知。
- **【P3 改善】3 OS の失敗詳細ダイアログ統一＆Windows 失敗リストの手動列幅維持 (`MainForm.cs`, `PaneItems.cs`, `DesktopDialogs.cs`, `MainWindow.cs`)**:
  - macOS / Linux 版の失敗詳細ダイアログにローカルパス表示・専用「コピー」ボタン（`ShowTransferFailureDetailDialogAsync`）を追加し Windows 版と機能統一。
  - Windows 版でユーザーが失敗リストの列境界を手動ドラッグした後は、タブ切替や再描画で手動幅がリセットされないよう `_failedColumnsManuallyResized` で保持。
- **【自動回帰テスト拡充】FTP 6 状態分類・ディレクトリ厳密確認（権限拒否 vs 不在 vs 空親）・ProFTPD 接続/閲覧共通ヘルパー・読み取り専用接続時の復旧取得失敗耐性の 4 件の `[Fact]` テストを追加（計 621 実行ケース：3 OS Core 584 ケース ＋ Windows 37 ケース）**。

## [v1.4.4] - 2026-12-14 (新規ファイル・新規フォルダのアップロード失敗修正［ProFTPD 450・並列フォルダ作成競合・プロトコルフォールバック］＆ 失敗リスト自動列幅調整・詳細表示)

### Fixed & Improved
- **【新規ファイル・新規フォルダのアップロード修正】(`FtpTransferEngine.cs`)**:
  - ProFTPD（Plesk 等）が未作成フォルダ・空フォルダへの `LIST` / `LIST -a` で返す **`450 No files found` / `450 ... No such file or directory`** 応答を明確な不在・空応答として正しく分類（権限不足や `450 Temporarily unavailable` 等の異常は引き続き安全停止を維持）。
  - `MLST` (`GetObjectInfo`) や `FileExists` (`NLST` / `SIZE`) が未作成フォルダ配下などで 450/5xx プロトコルエラーを返した場合も即座に `Unknown` で停止せず、厳格な親ディレクトリ一覧検証へフォールバックするよう修正。
  - 並列ワーカーが新規フォルダを作成した直後の競合ケースでも、親が通常ディレクトリと確認できた場合は 1 回再検証して正常にアップロードを継続（シンボリックリンク・同名ファイル衝突・権限不足の保護は完全維持）。
- **【失敗リストの表示改善】(`MainForm.cs`, `src/FTPDX.Desktop/MainWindow.cs`, `ServerProtectionPolicy.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Windows 版に `AdjustFailedListColumns()`（共通計算 `ComputeFailedListColumnWidths`）を新設し、失敗リスト描画時・タブ切替時・リサイズ時に「方向」「時刻」を最小必要幅へ合わせ、「リモートパス」と「エラー内容」を文字切れしにくい最適幅へ自動調整（手動リサイズも妨げない設計）。
  - Windows 版・macOS/Linux 版ともに全行ホバー時の全文ツールチップ表示、および行ダブルクリックでの失敗詳細ダイアログ（コピー機能付き）を追加。
- **【自動回帰テスト拡充】ProFTPD 450 応答分類・新規フォルダ＆既存空フォルダ判定・並列フォルダ作成競合＆シンボリックリンク保護・失敗リスト自動列幅計算の 4 件の `[Fact]` テストを追加（計 617 実行ケース：3 OS Core 580 ケース ＋ Windows 37 ケース）**。

## [v1.4.3] - 2026-12-14 (v1.4.2 徹底レビュー P2 全 3 件の完全修正: 接続後＆復旧画面の完全非同期化・全 24bit カラー WCAG 4.5:1 コントラスト保証・下部ログ高さ 100～600 許容範囲の 3 OS 統一)

### Fixed & Hardened (P2: 全 3 件完了)
- **【P2-01】接続直後の復旧確認と復旧ダイアログの読込・再読込を完全非同期化 (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`)**:
  - `GetPendingRecoveryEntriesAsync()` を新設し、GUI スレッドからの同期 `GetPendingRecoveryEntries()` 呼び出しを WinForms / Avalonia 双方から完全に排除（0 箇所）。
  - 接続完了後は `RefreshPendingRecoveryBadgeAsync()` の戻り値を接続後確認プロンプトとバッジ表示で共用し、macOS / Linux での未捕捉例外リスクも解消（取得失敗時は `Failed` 状態としてログ＆赤色バッジで明示）。
- **【P2-02】任意 24bit 環境カラーに対する確認画面の WCAG 4.5:1 以上コントラスト完全保証 (`ServerProtectionPolicy.cs`, `MainForm.cs`, `DesktopDialogs.cs`)**:
  - `SelectReadableForegroundHex()` で `#FFFFFF` / `#111827` の双方が 4.5:1 未満となる中間色（`#777777` / `#7B7B7B` / `#808080` 等）で黒 (`#000000`) を選択するフォールバックを追加し、全 16,777,216 色で 4.58:1 以上を数学的に保証。
  - 重要サーバー確認ダイアログのヘッダー帯だけでなく実行ボタンの文字色にも同一の高コントラスト前景色を適用。
- **【P2-03】下部ログ領域の高さ (`BottomPanelHeight`) の許容範囲 (100～600) を 3 OS 共通定数へ統一 (`AppSettings.cs`, `MainForm.cs`, `MainWindow.cs`)**:
  - `AppSettings.NormalizeBottomPanelHeight()`（`MinBottomPanelHeight = 100`, `MaxBottomPanelHeight = 600`）を新設し、読込・保存・折りたたみ・展開のすべての経路で統一。プログラム側からのビューポート制限適用時は `_suppressBottomSplitterTracking` により利用者の希望高さ（例: 550）を上書きしない設計へ改善。
- **【自動回帰テスト拡充】非同期復旧取得・全 256 階調グレースケール＆中間色 WCAG 網羅検証・ログ高さ 100～600 保存復元検証の 3 件の `[Fact]` テストを追加（計 613 実行ケース：3 OS Core 576 ケース ＋ Windows 37 ケース）**。

## [v1.4.2] - 2026-12-14 (v1.4.1 徹底レビュー P2 全 4 件の完全修正: 未保存保護マークの厳格管理・復旧件数確認の非同期化＆異常区別・Windows ログ領域高さ復元＆高 DPI 対応・接続先ストリップ固定配置＆高コントラスト保証)

### Fixed & Hardened (P2: 全 4 件完了)
- **【P2-01】環境・保護設定の保存中断・失敗時に未保存マーク (`*`) を確実に維持 (`MainForm.cs`, `src/FTPDX.Desktop/MainWindow.cs`, `ServerProtectionPolicy.cs`)**:
  - 「反映してブックマーク保存」選択時も一旦未保存状態 (`_hasUnsavedSiteProtectionChanges = true`) を立て、実際の `BookmarkManager.UpsertAtomic()` 成功後のみ解除するよう修正。ホスト未入力・macOS/Linux のブックマーク名入力キャンセル・保存例外発生時は未保存マークが維持され、保存済み誤認を防止。
- **【P2-02】復旧ジャーナル確認を GUI スレッドから完全非同期化＆取得失敗を 0 件と区別 (`FtpTransferEngine.cs`, `ServerProtectionPolicy.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `CheckPendingRecoveryBadgeAsync()` / `PendingRecoveryBadgeState` (`Unknown` / `Loaded` / `Failed`) を新設し、バックグラウンドスレッドで実行。通常のフォルダ移動・テーマ切替・一覧更新では同期ロック取得を行わずキャッシュ状態のみを描画。
  - ロックタイムアウトや読込失敗時は「⚠ 復旧状態の確認不可」ボタンを表示して正常な 0 件と明確に区別。
- **【P2-03】Windows 版起動時の下部ログ領域高さ復元と高 DPI 折りたたみ対応 (`MainForm.cs`, `ServerProtectionPolicy.cs`)**:
  - `ComputeRestoredBottomSplitterDistance()` および `ComputeCollapsedBottomHeaderHeight()` を新設。Windows 版起動時に固定比率 `0.64` ではなく保存済みの `BottomPanelHeight` を復元し、ドラッグ調整した高さも即時保存。さらに折りたたみ時の高さを実測高さ＋DPI スケール基準で算出するよう改善。
- **【P2-04】長い接続先表示でも復旧ボタンが押し出されない構造＆任意環境カラーのコントラスト保証 (`MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`, `ServerProtectionPolicy.cs`)**:
  - WinForms は 3 列 `TableLayoutPanel`（ドット＋`AutoEllipsis` 可変幅ラベル＋固定右端ボタン）、Avalonia は `DockPanel`（左ドット＋右固定ボタン＋省略付きテキスト＋全文ツールチップ）へ改修し、長いホスト名・パスでも復旧ボタンを常時確保。
  - 任意環境カラーはアクセント帯と識別ドットのみに使用し、重要文字はテーマ高コントラスト色を保証。確認強化ダイアログのヘッダー文字色も WCAG 2.1 相対輝度計算 (`SelectReadableForegroundHex`) により任意背景色で常時 4.5:1 以上を確保。
- **【自動回帰テスト拡充】レビュー推奨の 6 件の `[Fact]` テスト（未保存維持・非同期バックグラウンド実行・取得失敗 vs 0 件区別・ログ高さ復元＆高 DPI 計算・WCAG コントラスト保証・長ホスト名セッション整形）を追加（計 610 実行ケース：3 OS Core 573 ケース ＋ Windows 37 ケース）**。

## [v1.4.1] - 2026-12-14 (v1.4.0 自己徹底監査による UI/UX・テーマ・リソース管理・状態同期の全 6 件仕上げ修正)

### Fixed & Polished (WinForms / Avalonia 双方の細部監査修正)
- **【P1-01】WinForms 側の未使用・未親付けボタンの完全整理＆ダークテーマ対応 (`MainForm.cs`)**:
  - 「管理 ▾」ドロップダウンへ統合した旧ボタン (`_btnDeleteBookmark` / `_btnImportIni` / `_btnExportIni`) の未親付けコントロール残留を除去し、`_bmManageMenu` へのテーマレンダラー・配色適用および `ApplyTheme` 時の全 v1.4.0 ラベル・バッジ即時再配色を追加。
- **【P1-02】Avalonia「管理 ▾」メニューの動的言語切替と接続中・実行中の有効／無効同期 (`src/FTPDX.Desktop/MainWindow.cs`)**:
  - `_miBmManageDelete` / `_miBmManageImport` / `_miBmManageExport` を保持し、`ApplyLocalizedTexts()` での再翻訳および `UpdateActionButtons()` での接続中・転送中ロック同期を Windows 版と完全統一。
- **【P1-03】プロトコル切替・旧版退避設定・復旧ダイアログ終了後の即時 UI 再同期 (`MainForm.cs`, `MainWindow.cs`)**:
  - プロトコル変更時にセキュリティ状態フラグ (`UpdateConnectionSecurityFlagsUi`) を即時更新、Avalonia のサーバー旧版退避設定変更時に転送設定要約 (`UpdateTransferSettingsSummary`) を即時更新、復旧ダイアログ閉鎖後に上部セッションストリップの未解決復旧ボタン (`UpdateActiveServerVisualIdentity`) を即時更新し、操作実行中は同ボタンを無効化。
- **【P2-01】下部ログ領域の折りたたみ時リサイズ固定とドラッグ高さ永続化 (`MainForm.cs`, `MainWindow.cs`)**:
  - WinForms 折りたたみ時に `_mainSplit.FixedPanel = FixedPanel.Panel2` を設定してウィンドウ拡大時の帯伸びを防止。Avalonia 終了時に実際のドラッグ済み行高 (`ActualHeight`) を `BottomPanelHeight` へ保存。
- **【P2-02】4 タブ環境・保護設定ダイアログのダークモード配色修正＆作業フォルダワンクリック設定 (`MainForm.cs`, `DesktopDialogs.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - WinForms 4 タブ設定ダイアログ内 ComboBox のダークモード配色を修正し、両 OS の「C. 作業フォルダ制限」タブへ「現在のローカルフォルダを追加」「現在のリモートパスをセット」の補助ボタンを追加。
- **【自動回帰テスト拡充】マニフェスト相対パス不一致 (`ManifestMismatch`)・`UpsertAtomic` 往復後の保護範囲独立・バックアップ保存先未指定警告＆長フィルタ省略表示の 3 件の `[Fact]` テストを追加（計 604 実行ケース：3 OS Core 567 ケース ＋ Windows 37 ケース）**。

## [v1.4.0] - 2026-12-14 (3 OS UI/UX 全面整理＆視認性向上 ＋ v1.3.3 レビュー P2 全 3 件の完全修正)

### UI/UX Improvements (Windows WinForms / macOS・Linux Avalonia UI 共通・既存機能 100% 維持)
- **ブックマークバー・接続バーの階層整理**:
  - 頻繁に使う検索・選択・件数・保存・環境/保護設定を常時表示しつつ、「削除」「INI読込」「INI出力」を「管理 ▾」ドロップダウンへ集約（既存メニュー・ショートカットも完全維持）。
  - 接続情報バーを独立段へ整理し、証明書検証スキップ・平文 HTTP・SSH 秘密鍵指定などのセキュリティ状態フラグを詳細画面を閉じたまま常時確認可能に。
- **接続中セッション・環境区分・保護状態ストリップの新設**:
  - 接続中のみ実セッション確定情報（ブックマーク名・環境区分・実ホスト・接続方式・保護レベル・バックアップ必須・現在リモートパス・未解決復旧ボタン）をアクセントライン付きでコンパクト表示し、切断時に自動非表示。
- **転送ツールバーの整理＆展開式「転送設定」パネル**:
  - 主要 4 操作（アップロード・ダウンロード・プレビュー・中断）を常時表示し、詳細設定（抽出フィルタ・並列数・同サイズ除外・バックアップ保存先・サーバー旧版退避）を展開式パネルへ整理（開閉状態を `settings.json` へ永続保存し、従来通りの展開固定表示にも対応）。
  - 閉じた状態でもクリック可能な設定要約（例: `事前バックアップ: 有効 | 並列: 5 | 同サイズ除外: 有効`）を常時表示し、バックアップ必須設定との矛盾時は赤色で即時警告。
- **比較・閲覧操作バー＆コンパクト差分要約**:
  - ファイル一覧直上へ差分比較・絞り込み・左右連動・隠しファイル・凡例トグルを集約。差分比較有効時は件数と大小比較ルール（推定表示含む）を 1 行要約し、詳細凡例はワンクリック展開式へ。
- **左右ペイン統一 2 段ツールバー**:
  - 上段に「上へ＋幅優先パス欄＋フォルダ操作＋更新」、下段に「絞り込み検索＋クリア＋全選択＋解除」を左右対称配置し、狭いウィンドウでもパス入力欄の視認性を確保。
- **下部ログ・失敗リストの折りたたみ対応＆失敗件数強調バッジ**:
  - 進捗バーとステータス行・失敗件数バッジを常時残したままログ・失敗リストタブをワンクリック折りたたみ可能に（折りたたみ状態・高さを永続保存）。
- **環境・保護設定ダイアログの 4 タブ整理**:
  - `A. 環境・識別`（カラースウォッチ付き）／`B. サーバー保護`／`C. 作業フォルダ制限`（複数ローカルフォルダの参照追加・削除リスト対応）／`D. 比較・操作設定`（Amazon S3 選択時は大小区別ロック表示）の 4 タブへ分類し、「画面へ反映（後で保存）」と「反映してブックマーク保存」を明示分離、未保存時はボタンへ `*` を表示。

### Fixed & Hardened (v1.3.3 レビュー P2 全 3 件完了)
- **【P2-01】バックアップ管理情報 (`manifest.json`) と実ファイルの不一致を `ManifestMismatch` として厳密検出 (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`)**: メモリ上の健全ファイルへフォールバックした場合でも、ディスク上マニフェストの記録不一致件数 (`MismatchedManifestEntryCount`) を記録・通知し、`Verified` 扱いしないよう修正。
- **【P2-02】旧ブックマークからの保護範囲 1 回移行と初期フォルダ変更からの完全独立 (`BookmarkManager.cs`, `FfftpIniMigrator.cs`, `ServerProtectionPolicy.cs`, `MainForm.cs`, `MainWindow.cs`)**: `WorkspaceRootsExplicitlyConfigured` フラグを追加し、移行・保存後は通常の初期ローカル／リモートフォルダ変更で保護範囲が一切変化しないことを保証。
- **【P2-03】Amazon S3 における大文字・小文字区別の完全固定 (`DirectoryDiffEngine.cs`, `MainForm.cs`, `DesktopDialogs.cs`, `MainWindow.cs`)**: S3 ではオブジェクトキー仕様に従い明示設定より優先して常に `CaseSensitive = true / IsEstimated = false` を強制し、設定画面でもロック表示。
- **【自動回帰テスト拡充】P2 全 3 件および転送設定要約・UI 設定互換の 5 件の `[Fact]` テストを追加（計 601 実行ケース：3 OS Core 564 ケース ＋ Windows 37 ケース）**。

## [v1.3.3] - 2026-12-14 (v1.3.2 徹底レビュー P2 全 3 件の完全修正: マニフェスト管理エントリ欠落検知・リモート起点フォルダ未設定と明示ルート許可の分離・接続先別ファイル名大文字小文字比較ルール設定＆推定表示)

### Fixed & Hardened (P2: 全 3 件完了)
- **【P2-01】バックアップ管理ファイル (`manifest.json`) の正常エントリ欠落を実ファイル健全性と分離して検出 (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `BackupReconciliationStatus.ManifestIncomplete` および `UploadBackupSummary.MissingManifestEntryCount`（`transfer_result.json` 記録含む）を新設。
  - 実ファイルがすべて健全であっても、メモリ上でバックアップ済みのファイルに対応する管理エントリが `manifest.json` から欠落している場合は `Verified` にせず `ManifestIncomplete` として両 OS の完了表示へ明示通知。
- **【P2-02】リモート起点フォルダの「未設定」と「明示的なルート (`/`) 許可」を厳密分離 (`BookmarkManager.cs`, `ServerProtectionPolicy.cs`, `FfftpIniMigrator.cs`, `MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`)**:
  - ブックマークに接続開始位置 (`InitialRemoteDir`) とは独立した保護専用プロパティ **`RemoteWorkspaceRoot`**（既定値 `""`＝未設定）を追加し、INI エクスポート／インポート (`FTPDX_RemoteWorkspaceRoot`) および設定画面の専用入力欄へ対応。
  - 保護レベルが「警告／禁止」で `RemoteWorkspaceRoot` 未設定の場合は Fail-Closed で警告／ブロックし、利用者が明示的に `"/"` を指定した場合のみルート配下を許可。
- **【P2-03】接続先ごとのファイル名大文字・小文字比較ルール選択と推定表示 (`DirectoryDiffEngine.cs`, `BookmarkManager.cs`, `ServerProtectionPolicy.cs`, `FfftpIniMigrator.cs`, `MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`)**:
  - `FilenameCaseSensitivityMode`（`Auto` 自動判定（推奨）／`CaseSensitive` 区別する／`CaseInsensitive` 区別しない）をブックマーク・保護設定ダイアログ・INI 移行 (`FTPDX_FilenameCaseSensitivity`) へ追加。
  - `DirectoryDiffEngine.ResolveCaseSensitivityDetailed()` により確定／推定 (`IsEstimated`) を判別し、自動判定時は安全側を維持しつつ差分凡例バーへ比較ルールと「（推定）」表示を明示。
- **【自動回帰テスト拡充】マニフェスト正常エントリ欠落検知・リモート起点未設定 vs 明示 `/` 分離・INI 往復互換・接続先別大文字小文字オーバーライド＆推定判定の 4 件の `[Fact]` テストを追加（計 596 実行ケース：3 OS Core 559 ケース ＋ Windows 37 ケース）**。

## [v1.3.2] - 2026-12-14 (v1.3.1 徹底レビュー P1 全 2 件・P2 全 4 件の完全修正: 再試行実転送先統一・読み取り専用復旧保護・作業フォルダ未登録 Fail-Closed・大文字小文字差分比較・バックアップ管理情報＆実ファイル異常検出)

### Fixed & Hardened (P1: 全 2 件 ＋ P2: 全 4 件完了)
- **【P1-01】失敗アップロードの再試行時に、確認画面・保護検証と実際の転送先ジョブを完全統一 (`ServerProtectionPolicy.cs`, `FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`)**:
  - `ExtractDistinctRemoteDestinationDirectories()` により失敗ジョブ自身が保持する実転送先フォルダ（複数フォルダ含む）を唯一の正しい情報源として抽出し、`UploadTransferPlanGuard.ExpectedRemoteDestinations`・複数リモート先対応 `ValidateWorkspacePaths`・確認強化ダイアログ・Core `RetryFailedItemsAsync`（展開前後双方）のすべてで一致検証。
- **【P1-02】読み取り専用モードを接続時の自動復旧・手動復旧のすべてへ統一適用 (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`)**:
  - `ConnectAsync` に `activeBookmark` 引数を追加し、接続確立および自動復旧より前に `ActiveServerContext` を適用。
  - 読み取り専用モードではサーバーを変更する自動復旧を保留し、復旧ジャーナルを削除せず安全に保持したうえでユーザーへ通知。
  - 5 つのサーバー／ジャーナル変更系手動復旧 API すべてに Core 層 `ReadOnlyServerBlockedException` チェックを統一実装し、両 OS の復旧ダイアログでも変更ボタンを無効化（状態確認・ローカル退避ダウンロードは引き続き利用可能）。
- **【P2-01】作業フォルダ未登録時の保護設定を Fail-Closed 化 (`ServerProtectionPolicy.cs`, `BookmarkManager.cs`, `MainForm.cs`, `DesktopDialogs.cs`)**:
  - `LocalWorkspaceMode` が `Block` / `Warn` なのに許可済み作業フォルダが未登録の場合は `Unrestricted` 扱いへ逃がさず、Core 層で確実にブロック／警告。設定ダイアログ保存時にも未登録を検出して保存を防止。
- **【P2-02】接続方式とサーバー OS に応じた大文字・小文字区別の差分比較へ修正 (`DirectoryDiffEngine.cs`, `RemoteStorageClients.cs`, `FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`)**:
  - `DirectoryDiffEngine.ResolveCaseSensitivity()` を新設し、Amazon S3・SFTP・WebDAV・Linux/UNIX/種別不明 FTP サーバーでは大文字・小文字を区別（Windows FTP 明示判別時のみ非区別）して `Index.php` / `index.php` の誤一致を解消。
- **【P2-03 / P2-04】バックアップ管理情報の消失・部分破損およびバックアップ実ファイル異常の厳密検出と通知 (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `BackupReconciliationStatus` に **`ManifestMissing`** および **`BackupIntegrityFailed`** を新設し、`UploadBackupSummary.CorruptedOrMissingCount`（`transfer_result.json` 記録含む）を追加。
  - `ParseManifestEntriesUnlocked()` で部分破損エントリを検出して `ManifestReadFailed` へ分類し、バックアップ対象があるのに `manifest.json` が無い場合は `ManifestMissing`（新規ファイルのみの場合は正常 `Verified`）、実ファイルの欠損・SHA-256 異常が 1 件でもあれば `BackupIntegrityFailed` として両 OS の完了通知へ明示。
- **【自動回帰テスト拡充】レビュー推奨の 8 件の `[Fact]` テスト（再試行実転送先・複数フォルダ再試行保護・読み取り専用自動復旧保留・読み取り専用手動復旧 5 API 拒否・作業フォルダ未登録 Fail-Closed・大文字小文字比較解決・マニフェスト消失＆部分破損・実ファイル改ざん検知）を追加（計 592 実行ケース：3 OS Core 555 ケース ＋ Windows 37 ケース）**。

## [v1.3.1] - 2026-12-14 (v1.3.0 自己徹底監査による P1/P2 全 12 件の不具合修正・保護強化・3 OS UI 仕上げ)

### Fixed & Hardened (P1: 4 件 ＋ P2: 8 件を全件解消)
- **【P1-01】「全選択」「選択解除」と非表示選択保持セットの同期欠落を修正 (`MainForm.cs`, `src/FTPDX.Desktop/MainWindow.cs`)**:
  - `ToggleSelectAll` / `ClearPaneSelection` (WinForms) および `ToggleSelectAllLocal` / `ToggleSelectAllRemote` (Avalonia) がイベント抑制中に `_checkedLocalPaths` / `_checkedRemotePaths` を更新していなかった問題を解消し、全選択→アップロード／ダウンロードが確実に動作するよう修正。さらにファイル削除・再読込時の残存パス自動剪定および `GetRemoteChmodTargetItems` の絞り込み時チェック参照にも対応。
- **【P1-02】左右連動既定 ON ブックマーク接続時の起点フォルダ上書き・誤連動を修正 (`MainForm.cs`, `src/FTPDX.Desktop/MainWindow.cs`)**:
  - `ConnectAsync` で初期リモートフォルダ取得完了前に `_chkSyncBrowse` のイベントが発火して `_syncRemoteRoot` が `"/"` へ上書きされる問題を解消。`_suppressSyncToggleEvent` を導入し、初回一覧取得完了後に確定済みパスで連動起点を初期化。
- **【P1-03】多階層シンボリックリンク脱出＆フォルダ展開後ファイルの作業フォルダ境界検証を強化 (`src/FTPDX.Core/ServerProtectionPolicy.cs`, `src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `ResolveCanonicalRealPath()` をルート〜末端の全階層セグメント走査へ拡張し、2 階層以上上の親ディレクトリに仕掛けられたシンボリックリンク脱出も確実に検知。さらに `UploadPathsAsync()` でフォルダ展開後の全個別ファイル (`uniqueJobs`) に対しても作業フォルダ境界を Core 層で検証。
- **【P2 仕上げ（全 8 件）】**:
  - 読み取り専用モード時の D&D アップロードを UI 層でも即時拒否（`CanAcceptRemoteUploadDrop` / `OnRemotePaneDrop`）。
  - 確認強化モードを Avalonia プレビュー実行および WinForms / Avalonia の失敗アップロード再試行にも一貫適用。
  - 通常アップロード確認・転送進捗・転送完了（WinForms / Avalonia 双方）へ接続先識別タグを表示し、要件 7-3 の全 8 箇所を網羅。
  - Avalonia 版の動的言語切替 (`ApplyLocalizedTexts`)・`SortLocalBy`（ディスク再読込廃止）・列幅計測（`DisplayTypeLabel` 対応）・終了時設定保存 (`ShowHiddenFiles` / `EnableDiffHighlight`) を修正。
  - ブックマーク削除時の編集中保護設定リセット、および手動ホスト変更時に旧選択ブックマーク名・作業フォルダが誤継承されないようホスト一致検証を追加。
- **【自動回帰テスト拡充】多階層シンボリックリンク脱出検知・バックアップ必須／コンパクト識別タグ・タイムゾーン差吸収比較・深階層連動整合の 4 件の `[Fact]` テストを追加（計 584 実行ケース：3 OS Core 547 ケース ＋ Windows 37 ケース）**。

## [v1.3.0] - 2026-12-14 (ファイル差分色分け・左右連動移動・ローカル絞り込み・隠しファイル切替・環境区分＆識別カラー・重要サーバー保護＆誤アップロード防止・作業フォルダ関連付けの 7 大機能追加)

### Added (3 OS 共通 Core ＋ Windows WinForms / macOS・Linux Avalonia UI)
- **【1. ファイルの違いを色分け表示】** (`src/FTPDX.Core/DirectoryDiffEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `PaneItems.cs`):
  - 既存左右ペインの一覧情報をもとに非同期比較 (`CompareAsync`) を実行し、ローカルのみ（緑）・リモートのみ（紫）・サイズ相違（青）・更新日時相違（オレンジ）・種類相違（赤）・サイズ/日時一致（※内容同一未保証をツールチップ＆凡例で明示）・比較不能（グレー）をライト／ダーク両テーマの色覚配慮配色＋識別バッジで表示。
  - ツールバーに「差分比較」切替・6 種の差分絞り込み（すべて／差分のみ／ローカルのみ／リモートのみ／更新ファイル／比較不能）・色分け凡例バーを追加。絞り込み中も選択済みチェック状態を保持し、非表示の選択済み件数を明示。
- **【2. 左右ペインの連動移動】** (`src/FTPDX.Core/SynchronizedBrowsingHelper.cs`, `MainForm.cs`, `MainWindow.cs`):
  - 異なる絶対パス起点（例：`C:\Website\ProjectA` ↔ `/httpdocs/`）間でサブフォルダ／親フォルダ移動を双方向連動。対応フォルダ未存在時は自動作成せず通知し、対応関係が崩れた場合は差分比較を一時停止。ブックマークごとの既定連動設定を保存可能。
- **【3. ローカル一覧の絞り込み】** (`DirectoryDiffEngine.MatchesNameFilter`, `MainForm.cs`, `MainWindow.cs`):
  - ローカルペインへ入力同時絞り込み（部分一致・大文字小文字無視・日本語・`*`/`?` ワイルドカード）・クリアボタン (`×`)・表示件数／全件数表示を追加し、リモート側検索と UI/UX を統一。
- **【4. 隠しファイルの表示切り替え】** (`DirectoryDiffEngine.IsHiddenLocalItem/RemoteItem`, `FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`):
  - Windows の `Hidden` 属性および全 OS のドット始まりファイル（`.htaccess`, `.env`, `.git` 等）の表示切替に対応。サーバー仕様により隠し一覧が不完全な場合の注記表示、および転送プレビューでの隠しファイル含み件数 (`HiddenFileCount`) 明示を追加。
- **【5. 接続先の環境区分・カラー設定】** (`src/FTPDX.Core/ServerProtectionPolicy.cs`, `BookmarkManager.cs`, `FfftpIniMigrator.cs`, `MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`):
  - 本番環境（赤）・テスト環境（オレンジ）・開発環境（緑）・その他（青）・未設定（標準）の環境区分と任意 `#RRGGBB` カラーをブックマークごとに保存（既存ブックマークは未設定を維持）。実接続セッション確定情報のみに基づき、接続バー・リモートペインアクセント帯・ウィンドウタイトル・プレビュー・アップロード／上書き確認画面へ機密情報なしで表示し、切断時に確実に解除。
- **【6. 重要サーバーの保護設定・誤アップロード防止】** (`ServerProtectionPolicy.cs`, `FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`):
  - 通常／確認強化／読み取り専用の 3 保護レベルを追加。読み取り専用モードは GUI 無効化に加え、Core エンジン層でもアップロード・作成・改名・削除・パーミッション変更のすべてを `ReadOnlyServerBlockedException` で拒否。
  - 確認強化モードでは接続先環境名入りの専用確認ダイアログ（アクション明示ボタン・未探索時は推測件数非表示・バックアップ OFF 警告）を表示し、重要サーバーでの「上書き時 PC 側自動バックアップ必須」設定にも対応。
  - セッション・ホスト・方式・ポート・ユーザー・ルート/バケット・転送先・保護設定・送信元の 9 項目を紐付ける `UploadTransferPlanGuard` を通常アップロード・プレビュー実行・再試行・D&D の全経路へ適用。
- **【7. 接続先ごとのローカル作業フォルダ関連付け・不一致警告】** (`ServerProtectionHelper.ValidateWorkspacePaths`, `BookmarkManager.cs`, `MainForm.cs`, `MainWindow.cs`, `DesktopDialogs.cs`):
  - ブックマークの初期ローカルフォルダ＋追加許可フォルダ一覧、およびリモート起点フォルダに対し「制限なし／警告／禁止」を設定可能。前方一致トラップ（`SiteA` vs `SiteA_Backup`）やシンボリックリンク先脱出を防止する厳密検証を Core 層へ実装。
- **【互換性＆自動回帰テスト拡充】** 旧形式 `bookmarks.json` / `settings.json` の完全後方互換、FFFTP 互換 INI での v1.3.0 設定エクスポート／インポート往復対応、および全 7 機能を網羅する 11 件の `[Fact]` テストを追加（計 580 実行ケース：3 OS Core 543 ケース ＋ Windows 37 ケース）。

## [v1.2.15] - 2026-12-14 (v1.2.14 徹底レビュー P2 全 2 件修正: バックアップ最終検証の厳密終了状態区分・再検証上限到達時の保留明示、排他ロック待機中の協調キャンセル＆アップロード完了との状態分離)

### Fixed & Improved (P2: 全 2 件完了)
- **【P2-01】バックアップ最終検証で並行更新が再検証上限（3 回）に到達した場合や `manifest.json` 読込・ロック失敗時に、古い情報で正常完了してしまう問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - 終了状態列挙型 **`BackupReconciliationStatus`（`NotRun` / `Verified` / `DeferredConcurrentUpdate` / `ManifestReadFailed` / `LockFailed` / `Canceled` / `Incomplete`）** および `UploadBackupSummary.ReconciliationStatus` / `ReconciliationNote` を新設し、`transfer_result.json` および UI 完了通知（WinForms / Avalonia）へも反映。
  - `TryReadManifestRawUnderShortLock()` で `Found` / `NotFound` / `LockFailed` / `ReadFailed` を厳密区別し、`ParseManifestEntriesUnlocked()` の JSON 解析失敗も `ManifestReadFailed` として分離。
  - 再検証上限（3 回）到達時に並行更新が継続していた場合は、未確定の古いスナップショットをメモリへ上書き反映せず **`DeferredConcurrentUpdate`** として保留明示。
- **【P2-02】バックアップ最終検証の排他ロック待機中および最終確定直前のキャンセルが反映されない問題を解消し、アップロード完了状態と最終検証中断状態を明確に分離 (`src/FTPDX.Core/FtpTransferEngine.cs`, `MainForm.cs`, `src/FTPDX.Desktop/MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `ExecuteWithBackupManifestLock()` へ `CancellationToken` を追加し、排他ロック待機中も 50ms 刻みの協調ポーリングで即座にキャンセル中断可能化（最大 15 秒ブロックを解消）。
  - 最終 `manifest.json` 確認直後・結果確定直前にも `ct.ThrowIfCancellationRequested()` を徹底。
  - `ApplyPostUploadBackupReconciliationResult()` により、アップロード自体が完了済み（`TransferResult.WasCanceled == false`）の後にバックアップ最終検証のみがキャンセルされた場合でも、アップロード全体をキャンセル扱いへ巻き戻さず、`BackupSummary.ReconciliationStatus = Canceled` として明確に区別。
- **【自動回帰テスト拡充】再検証上限（3 回）まで並行更新が継続する際の `DeferredConcurrentUpdate` 保留、JSON 破損 (`ManifestReadFailed`)・ロックタイムアウト (`LockFailed`) の区別、排他ロック待機中の即時キャンセル、全ファイル検証後・確定直前のキャンセル、およびアップロード完了と最終検証中断の状態分離を検証する 5 件の `[Fact]` テストを追加（計 569 実行ケース：3 OS Core 532 ケース ＋ Windows 37 ケース）**。

## [v1.2.14] - 2026-12-14 (v1.2.13 徹底レビュー P2 全 1 件修正: バックアップ最終集計の SHA-256 重複計算撤廃・GUI スレッド完全分離・排他ロック最小化・進捗＆キャンセル対応・並行更新差分再検証 ＋ macOS/Linux 事前バックアップ進捗引数順修正)

### Fixed & Improved (P2: 全 1 件完了 ＋ 進捗表示改善)
- **【P2-01】大容量バックアップ時の転送完了集計で発生していた SHA-256 の重複計算（最大 3 回）・GUI スレッド同期ブロック・排他ロック長時間保持・キャンセル非対応を全面解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `ReconcileBackupSummaryWithLiveFilesAsync()` および 256 KB チャンク単位のキャンセル対応ハッシュ関数 `ComputeFileSha256Cancellable()` を新設し、`UploadPathsAsync`・`ExecutePreparedJobsAsync`・`RetryFailedItemsAsync` のすべてでバックグラウンドスレッド (`Task.Run`) へ完全移譲。
  - 同一物理ファイル `(正規化パス, バイト長, UTC 更新時刻)` に対する SHA-256 メモ化キャッシュを導入し、ディスク `manifest.json` 照合・メモリ同期・最終件数集計を通じて **1 ファイルあたり最大 1 回** のハッシュ計算へ削減（10 GB 転送時の読込量を 30 GB → 10 GB へ 1/3 化）。
  - クロスプロセス排他ロックの保持を `manifest.json` のバイト読込のみ (`<1ms`) へ最小化し、全ファイル検証はロック外で実行。検証後に `manifest.json` の SHA-256 が並行更新されていた場合のみ、未検証の差分ファイルだけを追加再検証（最大 2 回、キャッシュ済み無変更ファイルは再計算なし）。
  - 最終検証中も `onBackupProgress` で進捗を通知し、`CancellationToken` による即時中断時は検証済み健全件数のみを正確に返却。
- **【macOS・Linux 進捗表示改善】Avalonia 版 (`src/FTPDX.Desktop/MainWindow.cs`) の `onBackupProgress` コールバック引数順 `(checkedCount, savedCount, totalCount, cur)` を `status.backing_up` の書式順へ整合修正し、`RetryFailedAsync` にも `onBackupProgress` を接続**。
- **【自動回帰テスト拡充】大容量複数ファイルの 1 回限定 SHA-256 検証、カスタム `SynchronizationContext` 下での GUI スレッド非ブロック検証、検証途中の即時キャンセル＆確認済み件数報告、検証中の並行自動復旧（ロック非保持＋差分再検証＋無変更ファイル再計算ゼロ）、およびチャンク単位キャンセル検証の 5 件の `[Fact]` テストを追加（計 564 実行ケース：3 OS Core 527 ケース ＋ Windows 37 ケース）**。

## [v1.2.13] - 2026-12-14 (v1.2.12 徹底レビュー P2 全 2 件修正: 長い日本語フォルダ名変換の UTF-8 バイト長制限統一、ディスク manifest.json・メモリ snapshots・最終退避集計の 3 者間整合統一)

### Fixed & Improved (P2: 全 2 件完了)
- **【P2-01】長い日本語フォルダ名の互換変換処理に UTF-8 バイト長制限を適用し、ダウンロード・事前バックアップでの `File name too long` を根絶 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `SanitizeWindowsSegmentWithHash()` のフォルダ名分岐（`preserveExtension == false`）を従来の UTF-16 文字数切り詰めから共通関数 `BuildBoundedDirectoryNameWithSuffix()` へ統一し、UTF-16 文字数上限 (240) と UTF-8 バイト長上限 (240) の双方をサロゲートペア非分断で保証。
  - 無効文字を含まない 240 バイト超の長いフォルダ名・ファイル名にも決定論的ハッシュ付き切り詰めを適用し、バックアップのサイト別フォルダ名（`safeSite`）にも統一適用。
- **【P2-02】自動復旧後の最新バックアップ情報をディスク `manifest.json`・メモリ `snapshots`・最終退避集計の 3 者間で完全統一 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `TryParseBackupSnapshotFromManifestEntry()` および `SyncSnapshotsWithOnDiskManifestForReconcile()` を新設。
  - `WriteBackupManifestStrict()` で `MutateBackupManifestLockedStrict()` の統合保存・再検証が成功した直後に、自動復旧や他プロセスにより更新された最新エントリ群をメモリ上の `snapshots` 辞書へ一貫同期。
  - `ReconcileBackupSummaryWithLiveFiles()` でもクロスプロセス排他ロック下で最新の `manifest.json` と `summary.Snapshots` を同期したうえで `BackedUpCount`・`TotalBytes`・`ManifestPath` を集計するよう統一。
- **【自動回帰テスト拡充】長い日本語フォルダ名の互換変換＆衝突回避、長い日本語フォルダ内への通常ダウンロード、長い日本語フォルダ内への事前バックアップ、自動復旧後の `WriteBackupManifestStrict` メモリ同期整合、および `ReconcileBackupSummaryWithLiveFiles` の自動復旧後件数・容量集計の 5 件の `[Fact]` テストを追加（計 559 実行ケース：3 OS Core 522 ケース ＋ Windows 37 ケース）**。

## [v1.2.12] - 2026-12-14 (v1.2.11 徹底レビュー P2 全 2 件修正＋実 2 プロセス結合テスト拡充: 通常転送・自動復旧の manifest.json 統合更新エンジン統一、UTF-8 バイト長＆UTF-16 文字長対応の長いファイル名自動復旧・別版保全)

### Fixed & Improved (P2: 全 2 件完了)
- **【P2-01】通常転送 (`WriteBackupManifestStrict`) と自動復旧 (`UpdateBackupManifestAfterAutoRecoveryStrict`) の間で `manifest.json` の更新内容が失われる可能性を構造的に解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - 共通の統合更新エンジン **`MutateBackupManifestLockedStrict()`** を新設し、通常転送・自動復旧の双方を「クロスプロセス排他ロック取得 → ディスク上の最新 `manifest.json` 読込 → 帰属検証 → 差分マージ統合 → 一時ファイル原子置換 → ロック内再読込照合」の単一経路へ統一。
  - 通常転送側でも、他プロセスや自動復旧が既に復元済みの健全なエントリ（`recoveredByAutoRecovery == true`）やディスク上の別エントリをメモリ上の古い `snapshots` で巻き戻さず確実に保持。
- **【P2-02】長いファイル名（半角英数字 240 バイト・日本語マルチバイト UTF-8 239 バイト等）のバックアップ自動復元および別版保全が `File name too long` で失敗する問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `TruncateStringToUtf16AndUtf8Limits()` を新設し、`BuildBoundedFileNameWithSuffix()`・`BuildBoundedDirectoryNameWithSuffix()`・`BuildBoundedFileNameWithPrefix()` のすべてで **UTF-16 文字数上限 (240)** と **UTF-8 バイト長上限 (240)** の双方をサロゲートペア非分断で厳密制限するよう強化（切り詰め時は元ファイル名の 8 桁ハッシュを自動付与して衝突を防止）。
  - `TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync()` の `.recovered_*` および `.different_version_*` の双方で `BuildBoundedFileNameWithSuffix(..., preserveExtension: false)` を使用するよう統一。
- **【自動回帰テスト拡充・実 2 プロセス結合検証】通常転送＋自動復旧の混合並行更新＆古いメモリ巻き戻し防止、独立した 2 つの OS プロセス (`dotnet vstest`) による同一 `manifest.json` 同時更新検証（異なる PID を確認）、240 バイト ASCII ファイル名自動復旧、239 バイト日本語ファイル名自動復旧、および長ファイル名の別版保全テストの 6 件の `[Fact]` を追加（計 554 実行ケース：3 OS Core 517 ケース ＋ Windows 37 ケース）**。

## [v1.2.11] - 2026-12-13 (v1.2.10 徹底レビュー P2 全 2 件修正: マニフェスト単位のクロスプロセス排他制御統一、旧形式バックアップの無制限階層探索＆特定不能時フェイルクローズ保護)

### Fixed & Improved (P2: 全 2 件完了)
- **【P2-01】複数の自動復旧処理（複数スレッド／複数プロセス）による `manifest.json` 同時更新時のロストアップデートを構造的に防止 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `BuildBackupManifestLockIdentity()` および `ExecuteWithBackupManifestLock()`（`PlatformServices.CrossProcessLock` ベース：Windows 名前付き Mutex ／ macOS・Linux `flock`）を新設。
  - `UpdateBackupManifestAfterAutoRecoveryStrict()` の読込・帰属検証・マージ更新・原子的置換・再読込照合の全体をスナップショット単位のクロスプロセス排他ロックで保護し、通常アップロード側の `WriteBackupManifestStrict()` でも同一ロックを共有するよう統一（ロック取得タイムアウト時はフェイルクローズでサーバー旧版を保護）。
- **【P2-02】16 階層を超える深いフォルダ構成の旧形式バックアップで管理用 `manifest.json` を特定できない問題、および特定不能時の不確実な推測作成を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `ResolveBackupManifestLocationForRecovery()` の固定 16 階層上限を撤廃し、循環検知付きでファイルシステムルートまで全階層を走査するよう改善。
  - ジャーナルにスナップショット先が未記録の旧形式エントリでは、実在かつ接続先帰属が一致する正当な FTPDX 管理用 `manifest.json` を一意に確定できた場合のみ採用し、特定不能・複数候補競合時は別フォルダへの推測新規作成を一切行わず例外送出（フェイルクローズ）してサーバー上の旧退避ファイルを `ManualReviewRequired` で保護。
- **【自動回帰テスト拡充】同一スナップショット 8 エントリ同時並行復旧、クロスプロセスロック待機＆タイムアウト時フェイルクローズ、22 階層ネスト＋利用者 PWA `manifest.json` 共存時の旧形式復旧、および正当なマニフェスト不在時の推測禁止＆旧版保護の 4 件の `[Fact]` テストを追加（計 548 実行ケース：3 OS Core 511 ケース ＋ Windows 37 ケース）**。

## [v1.2.10] - 2026-12-13 (v1.2.9 徹底レビュー P1 1件＋P2 1件＋体系的テスト拡充: SchemaVersion 6 ＆ v1.2.8 移行済み V5 を含む全旧バージョンジャーナルの一括保守保護、スナップショット／管理用 manifest.json の明示永続化＆利用者 PWA manifest.json 非誤認・帰属検証)

### Security & Critical Fixes (P1: 全 1 件完了)
- **【P1-01】v1.2.8 で既に `SchemaVersion=5` へ移行済みの未解決ジャーナルを含む、すべての旧バージョン由来ジャーナルへバックアップ保護を一貫適用 (`src/FTPDX.Core/UploadRecoveryJournal.cs`)**:
  - `UploadJournalEntryV5` 固定 DTO を追加し、永続復旧ジャーナルを **SchemaVersion 6** へ更新。
  - `ConvertV5ToCurrent()` を含む全旧バージョン移行（旧配列・V2_076・V2_077・V3・V4・V5）で統一の保守ルールを適用：`PathOperationLock` のみ `NotRequired`、パス＋SHA-256 記録済みの `Required` のみ `Required` とし、v1.2.8 で誤って `NotRequired` へ移行済みだった V5 エントリを含む由来不確定の未解決アップロードは一律 **`LocalBackupRequirement.Unknown`** としてサーバー旧版を保護。

### Fixed & Improved (P2: 全 1 件完了)
- **【P2-01】バックアップ実ファイル内の利用者 `manifest.json`（PWA マニフェスト等）と FTPDX 管理用 `manifest.json` の誤認を構造的に防止し、スナップショット帰属検証を追加 (`src/FTPDX.Core/UploadRecoveryJournal.cs`, `src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `UploadJournalEntry`（SchemaVersion 6）に **`LocalBackupSnapshotDir`** および **`LocalBackupManifestPath`** を追加し、アップロード時に確定したスナップショットディレクトリ・管理用マニフェストパスを直接永続化（ファイル名推測への依存を解消）。
  - `IsAuthenticFtpdxBackupManifestObject()` を新設し、`schemaVersion`・`filesSubdirectory == "files"`・`entries`・`host`・`port`・`user`・`encryption` の一致を厳密検証。旧エントリ向けフォールバックでも `files/` 配下の利用者 `manifest.json` を一切採用せず、別ホスト／別ユーザーの管理用マニフェストへの誤更新もブロックしてサーバー旧版を保護。
- **【自動回帰テスト拡充】v1.2.8 移行済み V5→V6 保護、全旧スキーマ（未バージョン配列・V2_076・V2_077・V3・V4・V5）一括整合検証、利用者 PWA `manifest.json` 共存時の識別（明示パス・旧フォールバック双方）、別ホスト／別ユーザーのマニフェスト拒否、マニフェスト更新〜ジャーナル更新間の異常終了再実行冪等性、および同一スナップショット内複数バックアップ復旧整合の 6 件の `[Fact]` テストを追加（計 544 実行ケース：3 OS Core 507 ケース ＋ Windows 37 ケース）**。

## [v1.2.9] - 2026-12-13 (v1.2.8 徹底レビュー P1 1件＋P2 2件 全 3 件修正: v3→v4→v5 段階移行時のバックアップ保護徹底、最下層 SIZE/LIST・SHA-256 からの一時障害状態一貫伝播、自動復旧バックアップ再取得後の manifest.json 厳密原子更新)

### Security & Critical Fixes (P1: 全 1 件完了)
- **【P1-01】v1.2.7 (`SchemaVersion=4`) を経由した旧形式ジャーナル (`v3 → v4 → v5`) の段階的移行でバックアップ保護が無効化される問題を解消 (`src/FTPDX.Core/UploadRecoveryJournal.cs`)**:
  - v1.2.7 の旧形式移行では不明なバックアップ要否が `LocalBackupRequired = false` で記録されていたため、`ConvertV4ToCurrent()` で確実にバックアップ対象外と証明できる `PathOperationLock` のみを `NotRequired` とし、`LocalBackupRequired == false` を含む未解決アップロードエントリは保守的に **`LocalBackupRequirement.Unknown`** として移行するよう修正（旧版の自動削除を防止し `ManualReviewRequired` で保護）。

### Fixed & Improved (P2: 全 2 件完了)
- **【P2-01】メタデータ取得の最下層（`SIZE`→`LIST` フォールバックおよび `HASH`/`XSHA256` 複数試行）で一時的通信障害 (`TransientError`) の情報が失われる問題を解消 (`src/FTPDX.Core/RemoteStorageClients.cs`, `src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `FtpTransferEngine.ProbeFileSizeWithListFallbackCoreAsync()` および `IRemoteStorageClient.ProbeFileSizeWithListFallbackAsync()` を新設し、`ReadLiveOverwriteMetadataAsync()` が例外を握りつぶす `TryGetVerifiedRemoteFileSizeAsync()` ではなく構造化 4 状態プローブを直接使用するよう統一。
  - `FtpRemoteStorageClient.ProbeFtpSha256CoreAsync()` を新設し、RFC `HASH` と `XSHA256` の複数試行中に発生した `TransientError`（`IOException` / `TimeoutException` / `450` / `421` 等）が後続コマンドの `502` (`Unsupported`) で上書き消失しないよう構造化伝播を徹底（両方式とも明確に `Unsupported` な場合のみキャッシュ）。
- **【P2-02】自動復旧で PC バックアップをサーバー旧版から再取得した後に `manifest.json` が更新されない問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `ResolveBackupManifestLocationForRecovery()` および `UpdateBackupManifestAfterAutoRecoveryStrict()` を新設。`TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync()` で元の期待 SHA-256 と一致するファイルを取得した直後に、既存の他エントリを保持したまま対象エントリの `relativeBackupPath`・`originalSize`・`sha256`・`recoveredByAutoRecovery` を原子的（一時ファイル→`File.Move`）に更新して再読込照合。
  - マニフェスト更新・照合に失敗した場合は復元失敗 (`Failed`) として扱い、サーバー上の旧退避ファイルを削除せず `ManualReviewRequired` で保護。
- **【自動回帰テスト拡充】`v3 → v4 → v5` 段階移行＋旧版保護、`SIZE`/`LIST` フォールバック一時障害伝播、`HASH`/`XSHA256` 一時障害伝播＆キャッシュ整合、自動再取得後の `manifest.json` 整合、マニフェスト更新失敗時の旧版保護、およびメタデータ切替整合の 6 件の `[Fact]` テストを追加（計 538 実行ケース：3 OS Core 501 ケース ＋ Windows 37 ケース）**。

## [v1.2.8] - 2026-12-13 (v1.2.7 徹底レビュー P1 2件＋P2 2件＋実関数結合テスト拡充: バックアップ要否 3 状態化＆SchemaVersion 5 移行、自動復旧再取得の 3 状態判定＆SHA-256 不一致時旧版保護、新規アップロードの不要な保留解消、メタデータ取得 4 状態分離＆非対応警告表示)

### Security & Critical Fixes (P1: 全 2 件完了)
- **【P1-01】旧バージョンからの復旧ジャーナル移行時にバックアップ保護が無効化される問題を解消 (`src/FTPDX.Core/UploadRecoveryJournal.cs`, `src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - PC 側バックアップ要否を 3 状態列挙型 **`LocalBackupRequirement`（`Unknown` / `NotRequired` / `Required`）** へ拡張し、永続復旧ジャーナルを **SchemaVersion 5** へ更新（v1.2.7 の `SchemaVersion 4` 向けに固定 DTO `UploadJournalEntryV4` を追加し、V2 / V3 / V4 / 旧配列すべてを厳密 SHA-256 検証のうえ無損失移行）。
  - `SchemaVersion <= 3` および旧配列から移行された未解決エントリは一律 **`Unknown`** として扱い、自動復旧時にサーバー上の旧退避ファイルを自動削除せず `ManualReviewRequired` で旧版保全を最優先。
- **【P1-02】自動復旧でサーバー旧版の SHA-256 が元の期待値と一致しない場合でも「復元成功」として処理されていた問題を修正 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `LocalBackupRecoveryStatus`（`MatchedOriginal` / `PreservedDifferentVersion` / `Failed`）および `LocalBackupRecoveryResult` を新設。
  - `TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync()` でダウンロードした旧版の SHA-256（またはサイズ）が元の期待値と一致しない場合は、`.different_version_...` として別名保全しつつも **元の期待 `LocalBackupSha256`・パス・サイズを上書きせず** `PreservedDifferentVersion` を返却。`RecoverSinglePendingUploadCoreAsync` は `MatchedOriginal` かつ健全性検証成功時のみ旧退避ファイル削除を許可し、別版時はサーバー旧版も削除せず `ManualReviewRequired` で保護。

### Fixed & Improved (P2: 全 2 件完了 ＋ テスト強化)
- **【P2-01】PC バックアップ有効時の新規アップロードで存在しない旧版のバックアップを要求する問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - 「バックアップ機能が有効であること」と「対象ファイルに退避すべき既存ファイルが存在すること」を分離。新規アップロードでは `LocalBackupRequirement.NotRequired` を永続化し、公開切替後に異常終了しても自動復旧が不要な `ManualReviewRequired` にならず正常完了するよう修正。
- **【P2-02】メタデータ非対応サーバーと一時的な取得障害・不明状態を厳密分離し、非対応時は確認画面で明示警告を表示 (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`, `MainForm.cs`, `src/FTPDX.Desktop/DesktopDialogs.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - 4 状態列挙型 **`RemoteMetadataProbeStatus`（`Succeeded` / `Unsupported` / `TransientError` / `Unknown`）** および `RemoteOverwriteMetadataSnapshot` を新設し、`IRemoteStorageClient` / `FtpRemoteStorageClient` に状態付きプローブメソッドを実装。
  - サーバーが全メタデータに恒久非対応（`IsConfirmedMetadataUnsupported`）な場合に限り、WinForms・Avalonia 双方の上書き確認ダイアログへ警告文（`overwrite.no_metadata_warn`）を表示したうえで同一試行の明示承認を許可。一時障害（`450`/`421`/タイムアウト等）や `Unknown` 時は絶対に安全確認を緩和せず再試行／再確認へ接続。
- **【自動回帰テスト拡充・実関数結合検証】外部 `lang/*.json` の存在を必須検証へ厳格化し、実関数 `TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync` を直接検証する結合テスト（SHA-256 一致・不一致別版保全・破損失敗）、旧形式移行 `Unknown` 保護、新規アップロード自動復旧、4 状態メタデータ判定、および SchemaVersion 4→5 移行の 5 件の `[Fact]` テストを追加（計 532 実行ケース：3 OS Core 495 ケース ＋ Windows 37 ケース）**。

## [v1.2.7] - 2026-12-13 (v1.2.6 徹底レビュー P1 1件＋P2 1件＋辞書全項目検証拡充: 異常終了後の自動復旧への PC 側バックアップ健全性確認引き継ぎ・SchemaVersion 4 無損失移行、メタデータ非対応サーバー互換性改善、日英全 515 項目辞書自動回帰テスト化)

### Security & Critical Fixes (P1: 全 1 件完了)
- **【P1-01】異常終了後の自動復旧へ PC 側バックアップの健全性確認・再取得・旧版保護を一貫引き継ぎ (`src/FTPDX.Core/UploadRecoveryJournal.cs`, `src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - 永続復旧ジャーナルを **SchemaVersion 4** へ拡張し、`UploadJournalEntry` に `LocalBackupRequired`・`LocalBackupPath`・`LocalBackupSha256`・`LocalBackupSize` を追加（既存の v0.7.8〜v1.2.6 SchemaVersion 3 ジャーナルは固定 DTO `UploadJournalEntryV3` で厳密 SHA-256 検証のうえ無損失自動移行）。
  - 通常アップロード（`ExecuteSafeUploadCoreAsync`）の各段階（初期登録・退避完了・再退避・`Swapped`・清掃保留）で最新の PC 側バックアップ情報をジャーナルへ同期永続化。
  - 再接続・再起動後の自動復旧（`RecoverSinglePendingUploadCoreAsync` / `RecoverPendingJournalEntriesAsync`）で、`LocalBackupRequired == true` のエントリについて通常転送と同一基準の SHA-256 整合確認（`IsJournalLocalBackupIntact`）を実施。消失・改変時はサーバー上の旧版から再取得を試み（`TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync`）、再取得不能時や削除直前ガード失敗時は旧退避ファイルを絶対に削除せず `ManualReviewRequired` へ保護。

### Fixed & Improved (P2: 全 1 件完了 ＋ テスト拡充)
- **【P2-01】サイズ・更新日時・SHA-256 を取得できない制限環境で正常な上書き操作まで 3 回確認→安全停止となる互換性問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `ReadLiveOverwriteMetadataAsync` で `SIZE` 非対応サーバー向けにディレクトリ一覧経由のサイズ取得（`TryGetVerifiedRemoteFileSizeAsync`）へフォールバック。
  - `DoesSingleOverwriteApprovalStillMatch()` に `allowWhenMetadataUnavailableOnSameAttempt` を追加し、サーバーが一切のメタデータを提供しない環境では「同一試行内で利用者が不明表示を明示承認した直後」に限り続行を許可（自動再試行時およびメタデータ出現・変化時は従来どおり必ず再確認）。あわせて 3 回超過時のエラー文言を「メタデータ取得不能」と「継続的更新」で明確に分離。
- **【日英辞書全項目の自動回帰テスト化】`LocalizationManager.BuiltInJaStrings` / `BuiltInEnStrings` を公開し、`LocalizationManager_BuiltInJaAndEnDictionaries_HaveIdenticalKeysAndMatchingPlaceholderCounts` で組込辞書および外部 `lang/ja.json`・`lang/en.json` の全 515 項目のキー完全一致・非空・プレースホルダ番号一致・`string.Format` 正常性を自動検証するよう拡張 (`src/FTPDX.Core/LocalizationManager.cs`, `tests/FTPDX.Core.Tests/PlatformServicesTests.cs`)**。
- **【自動回帰テスト拡充】SchemaVersion 3→4 無損失移行、自動復旧時の PC バックアップ破損保護＆再取得、ジャーナルへのバックアップ情報永続化、およびメタデータ非対応サーバー互換性の 4 件の `[Fact]` テストを追加（計 527 実行ケース：3 OS Core 490 ケース ＋ Windows 37 ケース）**。

## [v1.2.6] - 2026-12-13 (v1.2.5 徹底レビュー P1 3件＋P2 6件 全 9 件修正: 公開直後の同時更新保護＆先頭バイト一致判定、確認画面表示中の更新再確認、再試行時の SHA-256 内容照合必須化、サイズ照会不能時の誤撤回防止、2 段階退避優先、S3 コピー後サイズ検証、サーバー旧版併用時の PC 控え再取得、macOS/Linux 進捗引数順修正、公開後キャンセル明示)

### Security & Critical Fixes (P1: 全 3 件完了)
- **【P1-01】公開直後に別担当者が保存した正当な版 D を、不完全ファイルと誤認して改名・自動削除してしまう問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `VerifyRemoteFileMatchesLocalPrefixAsync()` を新設。公開後サイズが期待より大きい場合 (`publishedSize > expectedLocalSize`)、または期待より短くても送信元の先頭バイト列と一致しない（別内容の D）場合は、絶対に公開先を改名・削除せず、`oldRemote`（旧版 A）も保持したまま `ManualReviewRequired` で競合を通知。送信元の先頭プレフィックスとバイト単位で一致した短縮ファイルのみ隔離・ロールバック。
- **【P1-02】上書き確認画面の表示中や直後の確認待ちにリモートファイルが別版へ更新された際、表示していない版をそのまま上書きする問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `ConfirmOverwriteIfExistsAsync` でユーザーが `OverwriteOnce` を選んだ直後にリモートメタデータ（サイズ・更新日時・SHA-256）を再照合し、表示中から変化していれば新しい情報で再確認するよう修正。さらに `SafeUploadRemoteOps.VerifyApprovedExistingVersionStillMatchesAsync` により `RunPreSwapApprovalAndVerifyMainAsync` でも最終存在確認後に承認済み版の同一性を再検証。
- **【P1-03】同じ秒・同じサイズで更新された別内容（または更新時刻欠落サーバー）に対して、自動再試行が単発承認 (`OverwriteOnce`) を流用する問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `DoesSingleOverwriteApprovalStillMatch()` を強化し、`approvedRemoteSha256` と `approvedAttemptNumber` を追跡。自動再試行 (`isRetryAttempt == true`) ではサーバー側 SHA-256 で内容一致を証明できる場合のみ単発承認を再利用し、SHA-256 非対応（秒精度・時刻欠落）や内容不一致時は必ず再確認を実施。

### Fixed & Improved (P2: 全 6 件完了)
- **【P2-01】公開後のサイズ／種別照会が一時エラー (`-1` / `-2`) または別フォルダ化となった際、良品撤回や他者のフォルダ改名を行う問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `publishedSize < 0` を実サイズ不一致と明確に分離し、現在の公開先を一切改名・削除せず `oldRemote` も保持して `ManualReviewRequired` で検証保留。
- **【P2-02】PC／サーバー控えともに無効な直接切替で不完全なファイルが公開され旧版も失われる問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `SafeUploadRemoteOps.PreferTwoStageOverwriteStaging` を新設し、S3 以外の既存ファイル上書きでは 2 段階退避 (`MAIN -> OLD`) を優先して短縮検知時に旧版へロールバック可能化。元の既存ファイルがない新規送信で短縮が確定した場合も、公開先から不完全ファイルを撤去し既存ファイル不在の旨を明示。
- **【P2-03】Amazon S3 でコピー後の移動元削除に失敗 (`RemoteRenameCopySucceededDeleteFailedException`) した際、短縮コピーでも `Completed` を返していた問題を修正 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `copyDelEx.VerifiedDestinationSize` を直接切替・2 段階切替の双方で `expectedLocalSize` と必ず照合し、不一致時は完了扱いにせず `ManualReviewRequired` / ロールバックへ接続。
- **【P2-04】サーバー側旧版保存を併用している場合に、消失・改変した PC 側バックアップが再取得されない問題を修正 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `EnsureLocalBackupIntactOrProtectOldAsync` を `preserveOldOnServer == true` の経路でも実行し、消失した PC 控えを保存済み `oldRemote` から自動再取得（再取得不能時は未完了を通知）。
- **【P2-05】macOS・Linux 版（Avalonia）で転送成功 2 件が「失敗 2 件」と表示される不具合を修正 (`src/FTPDX.Desktop/MainWindow.cs`, `src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `MainWindow.OnTransferProgress` の引数順を Core の通知順 `(completed, skipped, failed, total, bytes)` へ修正し、共通計算ヘルパー `FtpTransferEngine.ComputeTransferProgressMetrics()` を導入。
- **【P2-06】公開切替完了後のサイズ確認中にキャンセルした際、公開済みファイルに「キャンセルにより転送中断（未完了）」と表示される問題を修正 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `RenameAsync` 成功直後に `journal.State = Swapped` を永続記録し、後続のサイズ確認中キャンセルは `CommitStateUnknown`（「公開切替済み・確認中断（反映済みの可能性あり）」）として通常の未公開中断と明確に区別。
- **【自動回帰テスト拡充】P1-01〜P1-03・P2-01〜P2-06 の全 9 件および日英辞書整合を検証する 10 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 523 実行ケース：3 OS Core 486 ケース ＋ Windows 37 ケース）**。

## [v1.2.5] - 2026-12-13 (v1.2.4 徹底レビュー P1 3件＋P2 5件 全 8 件修正: 新規直接切替＆大容量バックアップ照合中の同時更新保護、単発上書き承認の版バインド、公開直後サイズ検証＆ロールバック、旧版削除直前ガード、CHMOD 421→550 結果不確定伝播、macOS/Linux 進捗＆ダウンロードプレビュー書式修正)

### Security & Critical Fixes (P1: 全 3 件完了)
- **【P1-01】新規アップロードの直接切替直前（サイズ照会中）に他担当者が作成した同名ファイル D を無確認・無退避で上書きする問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `ExecuteSafeUploadCoreAsync` で `EnsureTempReadyBeforeSwapAsync("直接リネーム")` を `RunPreSwapApprovalAndVerifyMainAsync("直接リネーム")` より先へ移動。サイズ照会中に出現した D を確実に検知して個別上書き確認を出し、スキップ時は D を保持、承認時は PC バックアップ／サーバー旧版保存（2 段階退避）へ自動移行。
- **【P1-02】旧版退避後の大容量ローカル控え照合（96 MiB SHA-256 算出等）中に他担当者が配置した別版 D が消失する問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `EnsureMainStillAbsentBeforeFinalSwapAsync` と `RenameAsync(tempRemote, remotePath)` の間に挟まっていた重複ローカル SHA-256 照合を除去し、最終不在確認の直後に即座に切替へ進む順序へ統一。大容量照合中に出現した D を最終不在確認で確実に検知し `ManualReviewRequired` で D・旧版・一時ファイルの全候補を保護。
- **【P1-03】単発の上書き承認 (`OverwriteOnce`) が自動再試行時の更新後の別ファイルにも流用される問題を修正 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `DoesSingleOverwriteApprovalStillMatch()` を新設し、`OverwriteOnce` 承認時に確認したリモートサイズおよび UTC 更新日時を保持。自動再試行または転送中に別版へ更新されていた場合は単発承認を失効させて再確認を実施（未変化の再試行および明示的な `AlwaysOverwrite` は従来どおり動作）。

### Fixed & Improved (P2: 全 5 件完了 ＋ 補足改善)
- **【P2-01】最終の本体名不在確認中に一時ファイルが短縮されても不完全な内容で公開・成功扱いになる問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `SafeUploadRemoteOps.VerifyPublishedMainSizeAsync` を新設し、リネーム直後・旧版削除前に公開先 `remotePath` の実サイズを期待サイズと照合。不一致時は不完全ファイルを隔離して `oldRemote -> remotePath` へ自動ロールバックし、隔離不能時は `oldRemote` を削除せず `ManualReviewRequired` で保護。
- **【P2-02】サーバー旧版の削除前存在照会中に PC 控えが消失・改変されてもサーバー旧版が削除される問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `TryDeleteManagedFileStrictCoreAsync` へ `DeleteFileAsync` 実行直前ガード (`verifyPreDeleteCondition` / `PreDeleteBackupGuardFailedException`) を追加。削除前照会中に PC 控えが失われた場合は削除を実行せず中断し、サーバー上の `oldRemote` から再退避（不能時は `ManualReviewRequired` で旧版を保護）。
- **【P2-03】再帰 CHMOD の一時解除で 1 回目に `421`、再接続後の 2 回目に `550` を受けた際に一時属性が残っても未確認 0 件になる問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `RemoteChmodPriorAttemptUncertainException` を新設し、1 回目が `421`／通信断等の結果不確定エラーだった事実を 2 回目拒否後も保持。`ChangePermissionsCoreAsync` で必ず実属性再照会・復元（不能時は `UncertainCount` / `UncertainPaths` 計上）を実行。
- **【P2-04】macOS・Linux 版（Avalonia）の転送進捗欄に `{0:N0}` 等の書式記号が表示される不具合を修正 (`src/FTPDX.Desktop/MainWindow.cs`)**:
  - `OnTransferProgress` で `status.progress` の第 7 引数（`{6}`）へ `speed` を正しく渡すよう修正。
- **【P2-05】macOS・Linux 版（Avalonia）のダウンロードプレビュー概要が書式記号のまま表示される不具合を修正 (`src/FTPDX.Desktop/DesktopDialogs.cs`)**:
  - `ShowTransferPreviewDialogAsync` で `preview.summary_download` の第 5 引数（転送予定件数 `toDownloadCount`）を正しく渡すよう修正。あわせて全ソース横断の `T(...)` プレースホルダ引数整合チェックを検証スイートへ常設。
- **【補足改善】`ReconcileBackupSummaryWithLiveFiles` で後発退避時の `NewFileCount`・`ManifestPath` を整合更新し、Linux `.deb` 用の `256x256` アイコン (`packaging/linux/ftpdx-256.png`) を実寸 `256x256` へ最適化**。
- **【自動回帰テスト拡充】P1-01〜P1-03・P2-01〜P2-05 および後発退避集計を検証する 8 件の `[Fact]` テストを追加（計 513 実行ケース：3 OS Core 476 ケース ＋ Windows 37 ケース）**。

## [v1.2.4] - 2026-12-12 (公式アプリアイコン・タイトルバーアイコン・ヘルプ／バージョン情報ロゴ刷新 ＋ v1.2.3 徹底レビュー P1 3件・P2 4件 全 7 件修正)

### Branding & UI Enhancements
- **【公式アイコン・ロゴ全面反映（Windows / macOS / Linux / インストーラー）】(`assets/`, `FTPDX.csproj`, `installer/FTPDX.Setup.csproj`, `installer/SetupForm.cs`, `src/FTPDX.Desktop/FTPDX.Desktop.csproj`, `MainForm.cs`, `src/FTPDX.Desktop/MainWindow.cs`, `src/FTPDX.Desktop/DesktopDialogs.cs`, `packaging/macos/Info.plist`, `packaging/linux/ftpdx.desktop`, `.github/workflows/build-and-release.yml`)**:
  - マルチ解像度 `assets/favicon.ico`（16〜256px）および `assets/logo_icon.png` / `logo_lightmode.png` / `logo_darkmode.png` を各実行ファイルへ埋め込みリソースとして組み込み。
  - Windows 本体 EXE・セットアップ EXE のファイルアイコン（`<ApplicationIcon>`）、WinForms / Avalonia メインウィンドウおよび各子ダイアログのタイトルバーアイコン、macOS `.app` バンドルアイコン（`AppIcon.icns`）、Linux `.deb` / `.desktop` アイコン（`ftpdx.png`）をすべて公式アイコンへ統一。
  - 「ヘルプ → バージョン情報」「ヘルプ → 使い方ガイド」をライト／ダークテーマに応じた公式 FTPDX ロゴ（`logo_lightmode.png` / `logo_darkmode.png`）＋テキスト表示の専用ダイアログへ刷新。

### Security & Critical Fixes (P1: 全 3 件完了)
- **【P1-01】アップロード最終サイズ確認・再退避中に他担当者が作成したファイル D が無確認上書きされる問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `ExecuteSafeUploadCoreAsync` で `EnsureTempReadyBeforeSwapAsync` と再退避を先に完了し、最終リネーム（`RenameAsync(tempRemote, remotePath)`）の直前に `EnsureMainStillAbsentBeforeFinalSwapAsync` を実行する順序へ刷新。待機中に他担当者が配置した新ファイル D を確実に検知して `ManualReviewRequired` で保護停止。
- **【P1-02】確認画面表示中に送信元を移動した際、「未送信」と表示された競合側が代替送信・再試行される問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `PartitionApprovedUploadTopTargets()` を新設し、ローカル存在確認やフォルダ探索の前に確認画面と同一順序で最上位の同一宛先競合を事前確定。先頭が移動されても 2 番目以降を代替送信せず、除外側が移動→復元されても `TransferJobKind.UploadConflict` のまま維持。
- **【P1-03】フォルダ探索中にキャンセルして一括再試行した際、競合除外側が送信される問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `UploadPathsAsync` で探索開始前に `PartitionApprovedUploadTopTargets()` で除外側を分離するため、どの時点で中断・再試行しても再試行対象は承認済みの先頭項目のみに限定。

### Fixed & Improved (P2: 全 4 件完了)
- **【P2-01】バックアップ再取得中にサーバー上の一時ファイルが短縮・破損した場合に不完全な内容で公開される問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - 切替前の再退避（`BackupStagedOldBeforeFinalSwapAsync`）実行直後に `EnsureTempReadyBeforeSwapAsync` を再実行し、サイズ不一致時は切替を中止して `oldRemote -> remotePath` へ自動ロールバック。
- **【P2-02】同名競合が 5 組以上ある場合に 5 組目以降が確認画面で省略される問題を修正 (`MainForm.cs`, `src/FTPDX.Desktop/MainWindow.cs`)**:
  - Avalonia の確認画面および WinForms のスクロール可能確認ダイアログで `conflictDetails` の 8 件打ち切り（`.Take(8)`）を撤廃し、全競合組の採用側・未送信側を承認前に確認可能化。
- **【P2-03】「失敗ファイルを一括再試行」後に、再送していない競合項目が失敗一覧から消える問題を修正 (`FtpTransferEngine.cs`, `MainForm.cs`, `src/FTPDX.Desktop/MainWindow.cs`)**:
  - `MergePreservedNonRetryableAfterRetry()` を新設し、再試行から除外した `UploadConflict` / `UnsupportedRemoteEntry` 項目を再試行後の失敗一覧へ確実に合流保持。
- **【P2-04】再帰 CHMOD の一時解除 (`SITE CHMOD`) にサーバーから直接 `421` が返った場合に未確認 0 件となる問題を修正 (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**:
  - `FtpRemoteStorageClient.SetPermissionsAsync` で `5xx` の明確な拒否のみを `RemoteProtocolRejectionException` とし、`421` 等の非 `5xx` 応答は結果不確定の `IOException` として送出（`IsFtpProtocolRejection` でも `421` を除外）。実状態再照会・復元、確認不能時の `UncertainCount` / `UncertainPaths` 計上を確実に発動。
- **【自動回帰テスト拡充】P1-01・P1-02・P1-03・P2-01・P2-03・P2-04 を検証する 6 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 505 実行ケース：3 OS Core 468 ケース ＋ Windows 37 ケース）**。

## [v1.2.3] - 2026-12-12 (v1.2.2 徹底レビュー P1 2件＋P2 5件 全 7 件修正＋CS8604 警告解消: 最終切替前・旧版削除前のローカル退避再検証、同名フォルダ一括送信の 2 番目以降完全除外、競合除外項目の一括再試行遮断、親階層自動遡及表示＆競合詳細常時表示、一時解除切断時の未確認計上、MLSD 502＋LIST 550 新規フォルダ対応＆MLST 通知時空 LIST -a フォールバック統一)

### Security & Critical Fixes (P1: 全 2 件完了)
- **【P1-01】バックアップ照合後の最終確認待ち・切替直後にローカル退避ファイルが改変・削除されてもサーバー上の旧版を失わないよう保護 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `SafeUploadRemoteOps.VerifyLocalBackupStillIntactBeforeSwap` を新設し、最終リネーム（`tempRemote -> remotePath`）直前およびサーバー上の旧退避ファイル削除（`DeleteOldAndVerifyGoneAsync`）直前の双方でローカル控えの SHA-256 整合を再検証。
  - 最終切替前に控えが失われていれば `oldRemote` から再退避（失敗時は `oldRemote -> remotePath` へ自動ロールバック）、切替後に控えが失われ再退避不能だった場合はサーバー上の `oldRemote` を絶対に削除せず `ManualReviewRequired` として保護・案内。あわせて `ReconcileBackupSummaryWithLiveFiles()` により実際に健全な控えの件数のみを `BackedUpCount` へ反映。
- **【P1-02】同名フォルダの一括送信で確認画面が「先頭項目のみ送信」と予告した 2 番目以降のフォルダ配下も送信されていた問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `TryRegisterTopLevelUploadDestinationOrRecordConflict()` を新設し、`BuildUploadPreviewAsync` と `UploadPathsAsync` の双方で最上位の同名フォルダ（例：`one/assets` と `two/assets`）が競合した場合、2 番目以降のフォルダは配下を一切列挙・送信せず `TransferJobKind.UploadConflict` として記録。

### Fixed & Improved (P2: 全 5 件完了 ＋ ビルド警告 0 化)
- **【P2-01】「失敗ファイルを一括再試行」で同名競合により除外したファイルが再送され採用済みファイルを上書きする問題を解消 (`FtpTransferEngine.cs`, `MainForm.cs`, `src/FTPDX.Desktop/MainWindow.cs`, `src/FTPDX.Desktop/Models/PaneItems.cs`)**:
  - `TransferJobKind.UploadConflict` を新設し、`PartitionRetryItemsWithUnsupported()` および WinForms / Avalonia 両 UI の一括再試行対象・ボタン活性判定から競合除外項目を除外（失敗リストには `-CONFLICT` タグで明示保持）。
- **【P2-02】親フォルダ名まで同一の競合（例：`one/data/info.txt` と `two/data/info.txt`）や 9 件目以降の競合を確認画面で確実に判別可能化 (`FtpTransferEngine.cs`, `MainForm.cs`, `src/FTPDX.Desktop/MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `FormatUploadConfirmDisplayItems()` で競合グループ内の全項目が一意に識別できる上位階層まで自動的に遡って表示し、9 件目以降の競合でも採用側 (`[採用・送信]`) と未送信側 (`[競合・未送信]`) の一覧を確認ダイアログへ常時表示（非競合時は従来どおり追加表示なし）。
- **【P2-03】再帰 CHMOD の一時解除 (`0200 -> 0700`) 直後に通信切断＋再接続失敗が起きた際に `UncertainCount = 0` となる問題を修正 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - 一時解除の非プロトコル拒否例外（通信断・`421`・タイムアウト等）でも `activeTempUnlocks` へ登録して実状態確認・復元を試み、復元不能・確認不能時は `UncertainCount` / `UncertainPaths` およびエラー詳細へ確実に計上。
- **【P2-04】`MLSD` が `502`、通常 `LIST` が `550` を返すサーバーで新規フォルダアップロードが親階層確認に進めず中止される問題を修正 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `GetFtpListingForExistenceCheckCoreAsync()` で `MLSD` 拒否時のフォールバック失敗例外（`550`/`501`/`553`）を初期の `502` で上書きせず優先送出するよう修正し、上位親階層の一覧確認による不在確定・新規作成へ正しく進行可能化。
- **【P2-05】`MLST` 対応を通知しつつ `MLSD` 不可・`LIST -a` が空で成功するサーバーで一時ファイル検証が完了しない問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `GetFtpListingForExistenceCheckCoreAsync()` の `MLST` 通知時と非対応時のフォールバック経路を完全統一し、`MLSD` 拒否後の空 `LIST -a` でも通常 `LIST` と照合して一時ファイル（`._ftpdx_...ftpdxtmp`）を正常検証・切替完了可能化。
- **【ビルド警告ゼロ化 ＆ 自動回帰テスト拡充】`PlatformServicesTests.cs` の `CS8604` 警告を解消し、P1-01・P1-02・P2-01〜P2-05 の全 7 件を検証する 6 件の `[Fact]` テストを追加（計 499 実行ケース：3 OS Core 462 ケース ＋ Windows 37 ケース）**。

## [v1.2.2] - 2026-12-12 (v1.2.1 徹底レビュー P1 2件＋P2 4件 全 6 件修正: SHA-256 応答後のローカル退避再検証、D&D 末尾空白保持、一時解除応答待ち中断の復元＆未確認計上、別フォルダ同名衝突の事前警告＆結果報告、501 新規フォルダ＆旧式 FTP LIST -a 非対応時のアップロード完走)

### Security & Critical Fixes (P1: 全 2 件完了)
- **【P1-01】サーバー側 SHA-256 の応答待機中にローカル退避ファイルが変更・削除されても再転送を省略して旧版が失われる問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `VerifyAndBackupStagedOldBeforeFinalSwapAsync()` でサーバーから一致する SHA-256 を受信した直後にも `IsExistingLocalBackupFileIntact()` を再検証し、待機中の改変・削除・読取不能を検知したら再転送省略を取り消して隔離済み直前版 (`stagedOldRemotePath`) を確実に再退避・SHA-256 検証・マニフェスト保存するよう修正。
- **【P1-02】ドラッグ＆ドロップ時にファイル名・フォルダ名末尾の半角／全角空白 (`\u3000`) が削られて別ファイルが送信される問題を修正 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `CaptureDroppedLocalPaths()` の `.Trim()` を廃止し、ドロップされたローカルパスを一切改変せず保持（重複排除はボリュームの大小文字区別に従う `DeduplicateLocalSelectionTargets` へ委譲）。

### Fixed & Improved (P2: 全 4 件完了)
- **【P2-01】再帰 CHMOD の一時解除 (`0200 -> 0700`) でサーバー適用後・応答待ち中に中断された場合の一時値残存を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - 一時解除コマンド送信後の応答待ち中断でも `activeTempUnlocks` へ登録して最終後始末（実属性再照会 → `0700` なら `0200` へ復元＆検証）を必ず実行し、復元不能・確認不能時は `UncertainCount` / `UncertainPaths` およびエラー一覧へ正確に計上。
- **【P2-02】別フォルダの同名ファイル（例：`one/info.txt` と `two/info.txt`）を同時送信した際に片方が警告なしで消える問題を修正 (`FtpTransferEngine.cs`, `MainForm.cs`, `src/FTPDX.Desktop/MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `FormatUploadConfirmDisplayItems()` を新設し、確認ダイアログで同名競合がある場合のみ親フォルダ名付き表示と競合警告を表示（非競合時は操作を増やさない）。
  - アップロード探索・プレビュー・再探索の全経路で `seenRemoteToLocal` 辞書により「同一ファイルの重複」と「別フォルダ同名ファイルの宛先衝突」を区別し、未採用ファイルをエラー一覧へ明確に記録して受付件数と結果合計を一致化。
- **【P2-03】未作成フォルダの一覧取得へ `501`（`pyftpdlib` 等）を返す FTP/FTPS で新規フォルダアップロードが失敗する問題を修正 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `IsMissingDirectoryListingCode()` により `550` だけでなく `501` / `553` でも参照可能な上位階層の一覧から対象フォルダの不在を確認するよう改善（`501` を一律 `NotFound` と決めつけず上位一覧で確認不能時は安全停止を維持）。
- **【P2-04】`MLST`/`MLSD` 非対応かつ `LIST -a` を `550`/`501` で拒否する旧式 FTP でアップロードが完了せず一時ファイルが残る問題を修正 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `GetFtpListingForExistenceCheckCoreAsync()` を新設し、厳密応答検証（吸収済み `550` を空配列扱いしない）と `LIST -a` → 通常 `LIST` フォールバックを存在確認・ディレクトリ確認・一時ファイルサイズ確認の全経路へ適用。通常 `LIST` に表示されるファイルおよび一時ファイルを確実に検証して切替完了可能化（通常 `LIST` フォールバック時のドットファイル非表示に対する安全側 `Unknown` 保護も維持）。
- **【操作性改善】Windows 左ペインのアプリ内ドラッグ開始（`_lvLocal.ItemDrag`）で、未チェックの行を掴んでドラッグした場合はチェック済みの別行ではなく実際に掴んだ行をドラッグするよう改善 (`MainForm.cs`)**。
- **【自動回帰テスト拡充】P1-01・P1-02・P2-01〜P2-04 の全 6 件を検証する 5 件の `[Fact]` テストを追加（計 493 実行ケース：3 OS Core 456 ケース ＋ Windows 37 ケース）**。

## [v1.2.1] - 2026-12-12 (v1.1.36 徹底レビュー P2 全 4 件修正: 再帰 CHMOD 一時解除の中断／拒否時完全復元＆直前実属性競合検知、属性不明単一選択時の個別照会＆空欄必須入力、サーバー側 SHA-256 照合による自動バックアップ切替時間短縮)

### Fixed & Improved (P2: 全 4 件完了)
- **【P2-01】再帰 CHMOD の一時解除後に中断・最終適用拒否が起きた際、一時権限が残らないよう完全復元を実装 (`src/FTPDX.Core/FtpTransferEngine.cs`, `src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - 一時解除に成功した親フォルダを最終確定まで個別追跡 (`activeTempUnlocks`) し、中断・再列挙失敗・最終親適用拒否のいずれの終了経路でも **子→親の逆順** で元の権限へ復元し、復元結果まで検証（復元失敗・確認不能なフォルダのみエラー報告）。
- **【P2-02】一時解除・復元で古い一覧値を使わず、操作直前の実属性確認と競合ガードを実装 (`src/FTPDX.Core/FtpTransferEngine.cs`, `src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `IRemoteStorageClient.TryGetLivePermissionsAsync()` を新設し、一時解除が必要になった対象のみ操作直前の実属性（基本 9bit＋特殊 3bit）をサーバーから直接取得。
  - 一覧取得時の値と現在の実体が異なる場合（例：一覧 `0260` / 実体 `0200`）や取得不能時は競合として一時解除を保留・再読込案内し、復元直前にも他処理による変更が割り込んでいれば上書きを見送るよう安全化。
- **【P2-03】単一選択で属性が不明なフォルダ／ファイルに対し、個別照会および空欄必須入力を徹底 (`src/FTPDX.Core/FtpTransferEngine.cs`, `MainForm.cs`, `src/FTPDX.Desktop/MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - 単一選択で一覧情報から属性を取得できない場合（`MLSD` で `0000` が欠落した場合等）のみ、CHMOD ダイアログ表示前に `FtpTransferEngine.TryGetLivePermissionsAsync()` で 1 回だけ個別照会して `000 (---------)` を正確に表示。
  - それでも属性が不明な場合は `755` / `644` を勝手に補完せず、数値欄を空欄 (`RequiresExplicitInput = true`) にして利用者が明示入力またはプリセット選択した値のみを確定可能化。
- **【P2-04】自動バックアップ有効時の上書きで、サーバー側 SHA-256 照合による再転送省略（切替時間短縮）を実装 (`src/FTPDX.Core/FtpTransferEngine.cs`, `src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `IRemoteStorageClient.TryGetRemoteFileSha256Async()` および `FtpRemoteStorageClient.TryParseFtpSha256Reply()`（RFC draft `HASH SHA-256` および `XSHA256` 対応）を新設。
  - `VerifyAndBackupStagedOldBeforeFinalSwapAsync()` で、ローカル退避ファイルの SHA-256 整合を実ファイル再計算で確認したうえで、サーバー側 `oldRemote` の SHA-256 と完全一致すれば再ダウンロードを省略して即座に `tempRemote -> remotePath` へ切替完了（非対応・不一致時は従来どおり `oldRemote` を退避保全し、失敗時は自動ロールバック）。
- **【自動回帰テスト拡充】P2-01（中断・最終拒否時の `0700 -> 0200` 復元）、P2-02（選択時 `0260`／実体 `0200` 競合保留および他処理変更 `0755` 非上書き）、P2-03（単一不明時の空欄必須化＆個別照会 `000` 表示）、P2-04（`HASH SHA-256`/`XSHA256` パース＆一致時再ダウンロード 0 回・不一致時内容 C 再退避）の 5 件の `[Fact]` テストを追加（計 488 実行ケース：3 OS Core 451 ケース ＋ Windows 37 ケース）**。

## [v1.2.0] - 2026-12-12 (UI/UX 改善: Windows エクスプローラー＆左ペインからの直接 D&D アップロード完全対応、暗号化選択の「自動 (推奨)」デフォルト徹底＆意図しない FTPS 切替防止)

### Fixed & Improved
- **【エクスプローラー＆アプリ内 D&D アップロード完全対応（FFFTP 互換）】(`MainForm.cs`, `src/FTPDX.Desktop/MainWindow.cs`, `src/FTPDX.Core/FtpTransferEngine.cs`, `installer/InstallerEngine.cs`, `installer/SetupForm.cs`)**:
  - WinForms 版（`MainForm.cs`）の右ペイン全体（`_remotePane`・リモートファイル一覧・バナー・フッター）へ `DragEnter` / `DragOver` / `DragDrop` を再帰設定し、開いているリモートフォルダへ Windows エクスプローラーから選択したファイル／フォルダを直接ドラッグ＆ドロップでアップロード可能化。ドロップ時にウィンドウを前面化（`Activate()`）し、確認ダイアログが裏へ隠れる問題を防止。
  - `_lvLocal` へ `ItemDrag` を実装し、FTPDX 内の左ペインから右ペインへの直接ドラッグ＆ドロップアップロードにも対応。
  - Avalonia 版（`MainWindow.cs`）でも右ペイン全体（`Border` / `ListBox`）へドロップ受付を拡張。
  - Windows インストーラー（`InstallerEngine.BuildPostInstallLaunchStartInfo` / `SetupForm.cs`）で管理者権限昇格時の完了後 `FTPDX.exe` 起動を `explorer.exe` 経由の通常権限へ切り替え、Windows UIPI によるエクスプローラー D&D 遮断を根本解消（手動で管理者起動した場合もログへ案内を出力）。
- **【「暗号化」の自動 (推奨) デフォルト徹底 ＆ 繋がらない FTPS への自動切替防止】(`src/FTPDX.Core/BookmarkManager.cs`, `MainForm.cs`, `src/FTPDX.Desktop/MainWindow.cs`)**:
  - `FtpBookmark.LockFtpEncryption`（既定 `false`）および `BookmarkManager.ResolveEffectiveUiEncryption()` を新設。FFFTP INI から取り込んだブックマークや既存 FTP 系ブックマークを選択しても、ユーザーが明示的に特定方式で固定保存した場合を除き、上部の「暗号化」欄は常に **`自動 (推奨)`** を選択するよう修正（SFTP / WebDAV / Amazon S3 は従来どおりプロトコルを維持）。
  - WinForms 版で `_cmbEncryption` がドロップダウン展開されていない状態での誤マウスホイール切替を抑止。
- **【自動回帰テスト拡充】`ResolveEffectiveUiEncryption`、FFFTP INI 移行後の自動 (推奨) 既定、`CaptureDroppedLocalPaths`、および Windows インストーラーの非昇格起動の 4 件の `[Fact]` テストを追加（計 483 実行ケース：3 OS Core 446 ケース ＋ Windows 37 ケース）**。

## [v1.1.36] - 2026-12-12 (P1 2件＋P2 8件 全 10 件修正: ローカル自動バックアップの 2 段階隔離＆SHA-256 実内容照合、ダウンロード 550 拒否＆ドット項目対応、MDTM UTC 時刻修正、FTP 特殊権限・複数フォルダ初期値・450 一時障害保護・空 LIST -a 矛盾検知・生 MLST O(1) 照会)

### Security & Critical Fixes (P1: 全 2 件完了)
- **【P1-01】ローカル自動バックアップ有効時に、同一秒・同サイズでの別更新が退避されずに失われる問題を解消 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - ローカル自動バックアップが有効かつ既存ファイルがある場合、`ExecuteSafeUploadCoreAsync` が直接リネームをスキップして必ず **2 段階退避 (`remotePath -> oldRemote`)** へ進むよう変更。
  - 新設の `VerifyAndBackupStagedOldBeforeFinalSwapAsync()` により、サーバー上で隔離・固定された直前版 (`oldRemote`) を取得して SHA-256 を検証。初回スナップショットと内容が異なる（同一秒・同サイズ更新含む）場合は別名で退避保存・SHA-256 検証・`manifest.json` 永続化を完了してから切替へ進み、退避失敗時は `oldRemote -> remotePath` へ自動ロールバックして直前版を保護。
- **【P1-02】ローカル退避ファイルが同サイズの別内容へ変わっても上書きを続行する問題を修正 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `IsExistingLocalBackupFileIntact()` を強化し、存在・読取・サイズ確認に加えて実ファイルの SHA-256 と `snap.Sha256` の完全一致（および `snap.Sha256` 非空）を必須検証。不一致や欠損時は再退避を強制。

### Fixed & Improved (P2: 全 8 件完了)
- **【P2-01】配下フォルダの `550` 一覧取得拒否が空フォルダ扱いされダウンロードが失敗 0 件になる問題を修正 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**:
  - `ListDirectoryAsync`（閲覧）および `ScanRemoteDirectoryRecursiveAsync`（ダウンロード／プレビュー探索）を厳密応答検証付き一覧取得 (`GetListingAllEntriesStrictAsync`) へ統一し、`ValidateAutoConnectListingOutcome` が 5xx 拒否時に `RemoteProtocolRejectionException` を送出するよう修正。
- **【P2-02】旧式 FTP でのサイト一式ダウンロードでドットファイル・隠しフォルダが漏れる問題を修正 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**:
  - 全件列挙（`MLSD` → `LIST -a` → `LIST`＋警告）を `GetListingAllEntriesStrictAsync` として共通化し、閲覧・ダウンロード探索・再帰 CHMOD すべてで隠し項目を取得可能化。
- **【P2-03】日本時間の上書き確認画面でサーバー更新日時の新旧が 9 時間ずれる問題を修正 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `DesktopDialogs.cs`)**:
  - `FtpTransferEngine.NormalizeFtpMdtmToUtc()` を新設し、FluentFTP が `DateTimeKind.Unspecified` で返す MDTM の UTC 時刻へ `.ToUniversalTime()` を掛けて 9 時間二重減算していた不具合を解消。WinForms / Avalonia 両上書き確認ダイアログの表示も `FormatRemoteModifiedForLocalDisplay()` でローカル時刻変換へ統一。
- **【P2-04】FTP で `MLSD` の `UNIX.mode=2755` 等から特殊権限が落ち、Sticky 追加時に SetGID が消える問題を修正 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `RemotePermissionHelper.TryExtractFromFtpListItem()` で `item.SpecialPermissions`（`SetUserID`/`SetGroupID`/`Sticky`）および生行の `UNIX.mode=0000..7777`（明示的な `0000` 含む）を統合抽出するよう修正。
- **【P2-05】複数フォルダ選択時の CHMOD 初期値が一律 `644` になる問題を修正 (`FtpTransferEngine.cs`, `MainForm.cs`, `DesktopDialogs.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `ChmodDialogInputHelper.ResolveInitialDialogState()` を新設し、複数選択時は全対象の基本権限が同一なら共通値（例：`755`）、混在または不明時は空欄として明示入力を必須化。さらにフォルダの全検索権限 (`x`) を外す指定時は確認ダイアログを表示。
- **【P2-06】一覧取得の一時障害 (`450`) で親フォルダの権限が先に変更される問題を修正 (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`)**:
  - `IsDirectoryListingPermissionDenied()` と `RemoteSelectionTarget.KnownBasicMode` を導入し、親権限の一時解除は明確な権限拒否（`550 Permission denied` 等）かつ実際に所有者 `r+x` を欠いている場合のみ最小限 (`owner | 5`) で実行し、再列挙失敗時は元の権限へ復元して結果を報告。
- **【P2-07】`LIST -a` が空で正常終了した旧式 FTP で可視ファイルまでスキップされる回帰を修正 (`src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `LIST -a` が 0 件を返した場合に通常 `LIST` と照合し、通常 `LIST` に項目がある矛盾を検知したら通常 `LIST` の結果を採用しつつ隠し項目未確認の警告を出力。
- **【P2-08】4 桁 `UNIX.mode` を返す FTP でも 1,000 フォルダ照会で親一覧 100 万行が発生していた問題を解消 (`src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `FtpRemoteStorageClient.ParseRawMlstReply()` を新設し、`InnerClient.Execute($"MLST {exactPath}")` の生応答から対象パス一致・種別・リンク・明示 4 桁 `UNIX.mode=XXXX` を直接解析。4 桁応答サーバーでは 1,000 フォルダでも親 `LIST` 0 回で完結。
- **【自動回帰テスト拡充】P1-01・P1-02・P2-01〜P2-08 の全 10 件を検証する 10 件の `[Fact]` テストを追加（計 479 実行ケース：3 OS Core 443 ケース ＋ Windows 36 ケース）**。

## [v1.1.35] - 2026-12-12 (P1 1件＋P2 3件＋P3 2件 全修正: CHMOD 特殊権限の意図しない一括上書き防止、FTP 単体照会 TOCTOU 再検証、再帰 CHMOD の隠しファイル対応、MLST 4桁単体照会＋O(1)親照合最適化、一覧受領直後の中断集計修正、英語種別エラー＆パス重複修正)

### Security & Critical Fixes (P1: 1件修正)
- **【P1-01】CHMOD ダイアログで「特殊権限も変更する」がオフのまま 4 桁の特殊権限が配下へ一括上書きされる問題を根本修正 (`FtpTransferEngine.cs`, `MainForm.cs`, `DesktopDialogs.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - 共通コアヘルパー `ChmodDialogInputHelper` を新設し、WinForms / Avalonia 両ダイアログの書式・確定判定を統一。
  - 「特殊権限も変更する」がオフの間は、初期値が `2755` や `1755` であっても数値欄には必ず 3 桁（`BasicOctalText`：`755`）のみを表示し、現在の特殊権限は上部の「現在の属性」欄でのみ表示。チェックをオンからオフへ戻した際も即座に 3 桁へ復元。
  - 確定時は `ChmodDialogInputHelper.TryConfirmSelection()` により画面の最終状態を厳密検証し、チェックがオフのまま 4 桁が残る矛盾状態は暗黙に `ApplySpecialBits=true` にせずエラー（`chmod.special_conflict`）で確定を阻止。

### Fixed & Improved (P2: 全 3 件 ＋ P3: 全 2 件 完了)
- **【P2-01】FTP の単体照会 (`MLST`) と単体 `LIST` の間で対象が同名子ファイル入りフォルダへ変化したケースを検出 (`src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - FluentFTP の二重名（`/work/box/box`）で一致した場合、単体 `LIST` の直後にも `MLST` で対象自身が依然 `File` であることを再確認し、変化・確認不能時は親一覧の最新確認へフォールバックして種別不一致で安全中止。
- **【P2-02】MLSD 非対応 FTP サーバーでの再帰 CHMOD で隠しファイル（ドット始まり）が漏れる問題を修正 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `IRemoteStorageClient.GetListingForRecursiveChmodAsync()` および `FtpRemoteStorageClient.GetFtpListingForRecursiveChmodCoreAsync()` を新設。`MLSD` 対応時は `MLSD`、非対応時は `LIST -a`（`ForceList | AllFiles`）を優先実行して隠しファイル・隠しフォルダを重複なしで確実に走査。
  - サーバーが `LIST -a` を拒否して通常 `LIST` へフォールバックした場合は、`RemoteChmodResult.Warnings` を通じて両 UI の結果画面へ「隠し項目を確認できなかった」旨の警告を明示表示。
- **【P2-03】FTP フォルダ一括 CHMOD の大量処理性能を改善 (`src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `TryExtractReliableSingleItemMlstProbe()` を新設し、`MLST` が 4 桁 `UNIX.mode=XXXX` または完全なシンボリック権限を返すサーバーでは、ファイルだけでなくディレクトリも単体 `MLST` 1 回（親一覧 0 回）で最新種別・特殊ビットを確定。
  - 親一覧の再取得が必要なサーバー（`bypassCacheRead: true`）でも全件の辞書再構築を廃止し、対象名のみの O(1) メモリ線形照合＋重複検知＋キャンセル即時応答へ最適化。
- **【P3-01】一覧受領直後の中断で未処理ファイル数・未走査フォルダ数が 0 件になる集計漏れを修正 (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`)**:
  - 受領済み配列の分類をメモリ上で完了してから中断判定を行う順序へ変更し、直後中断でも正確な未処理ファイル数と未走査フォルダ数を報告。UI 側の早期中断フォールバックも共通の `ComputeCanceledTopTargetCounts()` へ統一。
- **【P3-02】英語表示での種別不一致エラーの日本語混在とパス重複を修正 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - 構造化例外 `RemoteTargetKindMismatchException` および日英リソース `chmod.err_type_mismatch` を新設し、英語設定時は完全な英語メッセージで対象パスを 1 回のみ表示。
- **【自動回帰テスト拡充】P1-01・P2-01・P2-02・P2-03・P3-01・P3-02 の全 6 件を検証する 6 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 469 実行ケース：3 OS Core 433 ケース ＋ Windows 36 ケース）**。

## [v1.1.34] - 2026-12-12 (CHMOD P2 全 2 件＋P3 全 2 件 全修正: FTP 特殊権限保持の毎対象最新取得、FTP/SFTP 更新直前のファイル／フォルダ実種別照合、MLST 確認付き通常ファイル単体 LIST 最適化、中断時の未走査フォルダ数分離表示)

### Fixed & Improved (P2: 全 2 件 ＋ P3: 全 2 件 完了)
- **【P2-01】FTP/FTPS の特殊権限保持時に、親一覧キャッシュの再利用による古い特殊ビット（SetGID 等）上書きを根絶 (`src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `FtpChmodDirCache` の更新フェーズ共有（2 秒／256 件再利用）を廃止し、事前チェック（候補絞り込み）のみキャッシュを利用するよう分離。
  - 更新直前プローブ (`ProbeFtpSingleTargetFreshCoreAsync`) で単項目 `LIST` から確定できない対象（フォルダ等）は常にキャッシュをバイパス (`bypassCacheRead: true`) して直前応答から最新特殊ビットを確定し、同一バッチの別項目更新中に変化した SetGID (`2755`) 等を確実に保持。
- **【P2-02】FTP/FTPS・SFTP 双方で、更新直前に現在のファイル／フォルダ実種別が適用対象種別 (`targetIsDirectory`) と一致するか照合 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**:
  - `RemotePermissionHelper.BuildTargetKindMismatchMessage()`、`FtpChmodProbeStatus.TypeMismatch`、`SftpNonFollowingInspectStatus.TypeMismatch` を新設。
  - バッチ途中でファイルがフォルダへ（またはフォルダがファイルへ）差し替わった場合は `SITE CHMOD` / `SetAttributes` 実行前に `InvalidOperationException` で安全中止し、対象パスと理由を結果画面へ明示報告（再接続リトライ対象外）。
- **【P3-01】通常ファイルでの単体 `LIST` を `MLST` 確認と組み合わせて採用し、不要な親一覧 `LIST` 取得を解消 (`src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `ProbeFtpMlstObjectTypeAsync()`（`HasFeature(FtpCapability.MLST)` ＋ `GetObjectInfo`）および `MatchesFluentFtpConfirmedSingleFileListEntry()` を新設。
  - `MLST` で対象がディレクトリでないこと (`File`) を事前確認できた場合に限り、FluentFTP 52.1.0 が単項目 `LIST` で生成する `FullName == "/example.txt/example.txt"` を対象ファイル自身として受理し（同名子ファイル誤認防止と両立しつつ、単体 `LIST` によるリンク検知・特殊権限取得も維持）、通常ファイル一括処理時の親一覧取得を 0 回へ削減。
- **【P3-02】再帰 CHMOD 中断時に「確認済み未処理件数」と「未走査フォルダ数」を厳密分離して表示 (`FtpTransferEngine.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `RemoteChmodResult.UnscannedDirectoryCount` および日英メッセージ `chmod.unscanned_dirs_note` を新設。
  - 「ファイルのみ」で全ファイル適用後に未走査の空フォルダが残る中断ケースでも、確認済み未処理 `0` 件・未走査フォルダ `1` 件として正確に区別表示。
- **【自動回帰テスト拡充】P2-01（事前チェックキャッシュ維持＋同一バッチ次項目での SetGID `2755` 変化検知）、P2-02（FTP・SFTP 双方のファイル↔フォルダ種別変化拒否）、P3-01（`MLST`＋FluentFTP 単項目 `LIST` で 32 ファイルの親一覧 0 回＋リンク検知）、P3-02（「ファイルのみ」中断時の `UnprocessedCount=0` / `UnscannedDirectoryCount=1` 分離）の 4 件の `[Fact]` テストを追加（計 463 実行ケース：3 OS Core 427 ケース ＋ Windows 36 ケース）**。

## [v1.1.33] - 2026-12-12 (CHMOD P2 全 4 件＋P3 1 件 全修正: FTP フォルダ同名子ファイル誤認解消・SFTP 親リンク差し替え検知＆末尾空白保持・FTP フォルダ一括の親一覧最適化・再帰中断の適用対象外除外)

### Fixed & Improved (P2: 全 4 件 ＋ P3: 1 件 完了)
- **【P2-01】FTP/FTPS の単体 `LIST` でフォルダ自身と配下の同名子ファイルを取り違える問題を解消 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**:
  - `IRemoteStorageClient.SetPermissionsAsync` および `ProbeFtpSingleTargetFreshCoreAsync` へ `targetIsDirectory` を引き継ぎ、再接続直後でキャッシュが空の場合でも対象フォルダに対して単項目 `LIST` を発行せず親一覧からフォルダ自身の属性を確定するよう修正。
  - `MatchesSingleItemListEntry()` も名前一致だけの判定を廃止し、`ValidateExactRemotePath(item.FullName) == exactPath` の厳密一致のみ受理するよう変更（配下の同名子ファイル `/shared/shared` を `/shared` と誤認しない）。
- **【P2-02】SFTP で初回解決時の親リンク差し替えを見落とす経路を遮断 (`src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `InspectAndVerifyFreshTargetForChmodCoreAsync()` で後出しの親 `REALPATH` 結果を期待基準へ採用する処理を廃止し、非リンク `READDIR` 検証済みの正規パス (`normalized`) 自身を期待基準とするよう刷新。
  - 応答パス不一致または不在時は全祖先キャッシュを破棄して `/` から非リンク `READDIR` を再検証し、親ディレクトリがリンクへ差し替わっていた場合も確実に更新を中止。
- **【P2-03】SFTP の末尾空白を含むファイル名・フォルダ名が正規パス比較で拒否される問題を修正 (`src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `live.CanonicalFullName` への `.Trim()` を廃止し、要求側と同じ `FtpTransferEngine.ValidateExactRemotePath()` で比較することで末尾空白を含む正当な名前をそのまま処理可能化。
- **【P2-04】FTP/FTPS のフォルダ一括 CHMOD での親一覧重複取得 ($O(N^2)$) を解消 (`src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `FtpChmodDirCache` に更新フェーズ専用の有界スナップショット管理（`IsFreshUpdateSnapshot`・TTL 2 秒・最大 256 件再利用）を導入。事前チェックキャッシュからは必ず 1 回リフレッシュして最新属性を取り直しつつ、同一親の 1,000 フォルダ一括更新でも親 `LIST` を計 4〜5 回へ大幅削減。
- **【P3-01】再帰 CHMOD 中断時に適用対象外の親フォルダが未処理件数へ含まれないよう修正 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `CountRemainingStackWork()` / `CountRemainingTopTargets()` を導入し、「ファイルのみ」モードでは適用対象外の親フォルダを未処理件数へ計上しないよう修正（対象ファイル全件適用後の中断は未処理 0 件）。
- **【自動回帰テスト拡充】P2-01（空キャッシュ＋同名子ファイル `/shared/shared` に対する `/shared` 1755 確定）、P2-02（初回解決前の親リンク差し替え検知）、P2-03（末尾空白 `/app/report ` 受理）、P2-04（1,000 兄弟フォルダで親 `LIST` 5 回）、P3-01（「ファイルのみ」再帰中断での未処理 0/1 件精度）の 5 件の `[Fact]` テストを追加（計 459 実行ケース：3 OS Core 423 ケース ＋ Windows 36 ケース）**。

## [v1.1.32] - 2026-12-12 (CHMOD P2 全 4 件修正: 適用直前の対象単体最新確認、SFTP 一時通信エラー非キャッシュ＆再接続回復、再接続後のキャッシュ自動再開、送信済み・応答未確認項目の「結果未確認」分離表示)

### Fixed & Improved (P2: 全 4 件完了)
- **【P2-01】一括 CHMOD の効率 ($O(N)$) を維持したまま、適用直前に対象単体の最新種別と特殊権限を直接確認 (`src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - **FTP/FTPS**: `ProbeFtpSingleTargetFreshCoreAsync()` を新設。通常ファイルには対象単体への `LIST`（1 行応答の O(1) 転送）を優先試行し、ディレクトリや単項目 `LIST` 非対応時はキャッシュをバイパスして親の最新 `LIST` を再取得。操作中に追加された sticky bit (`1755`) やシンボリックリンク差し替えを確実に捕捉。
  - **SFTP**: `InspectAndVerifyFreshTargetForChmodCoreAsync()` を新設。親ディレクトリまでの祖先経路はキャッシュ付き `READDIR` で O(1) 検証しつつ、更新直前の最終対象は単項目 `GetAsync` で最新属性（最新 sticky/setuid/setgid 含む）と正規パス一致を確認し、途中でリンクへ差し替わった場合や壊れたリンクに変わった場合も確実に検知・スキップ。
- **【P2-02】SFTP / FTP の一時的な列挙エラーをキャッシュに残さず、自動再接続＆リトライ対象へ修正 (`src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `InspectPathSegmentsWithoutFollowingAsync` および `ProbeFtpEntryForChmodCoreAsync` で正常取得結果のみをキャッシュし、`CommunicationError` 等の一時障害を後続項目へ固定しないよう修正。
  - `SftpRemoteStorageClient.SetPermissionsAsync` で `CommunicationError` / `Ambiguous` が `RemoteProtocolRejectionException("550")` に誤分類される分岐順を修正し、`IOException` として自動再接続・再試行が正常発動するよう改善。
- **【P2-03】自動再接続後に新しいクライアントインスタンス上で CHMOD キャッシュを確実に再開 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**:
  - `ChangePermissionsAsync` の再接続ヘルパー `ReconnectAndRenewChmodScopeAsync()` で旧クライアントのスコープを破棄し、新クライアントで `BeginChmodOperationScope()` を即座に再開始（`ResetChmodOperationScopeCache()` 単独呼出時も `null` ならキャッシュを新規作成）。
- **【P2-04】CHMOD 中断時に「送信前（未処理）」と「送信済み・応答未確認（結果未確認）」を厳密分離して表示 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `RemoteChmodCanceledBeforeDispatchException` / `RemoteChmodDispatchUncertainException` および `RemoteChmodResult.UncertainCount` / `UncertainPaths` を新設。
  - プローブ中の中断は「未処理」、`SITE CHMOD` / `SetAttributes` 実行中の中断は「結果未確認（送信済みの可能性あり）」へ正確に分類し、Windows・Avalonia 両 UI の中断ダイアログへ件数と対象パス一覧を明示表示。
- **【自動回帰テスト拡充】P2-01（FTP/SFTP の途中 sticky bit 変更・リンク差し替え検知と親キャッシュ維持）、P2-02（SFTP 一時通信エラー非キャッシュ＆回復）、P2-03（再接続後新クライアントでのキャッシュ再開）、P2-04（応答待ち中断の `UncertainCount=1` 分離 vs 送信前中断の `UnprocessedCount` 分離）の 5 件の `[Fact]` テストを追加（計 454 実行ケース：3 OS Core 418 ケース ＋ Windows 36 ケース）**。

## [v1.1.31] - 2026-12-12 (CHMOD P2 全 4 件修正: FTP フラグなし LIST によるリンク＆最新特殊権限検証、SFTP 列挙エラーとリンク除外の厳密分離、一括 CHMOD の O(1) キャッシュ最適化＆中断ボタン対応)

### Fixed & Improved (P2: 全 4 件完了)
- **【P2-01】FTP/FTPS の通常変更・特殊権限明示変更の双方で、MLSD に依存せず最新 `LIST` によるリンク確認を必須化 (`src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `FtpRemoteStorageClient.ProbeFtpEntryForChmodCoreAsync()` を新設し、通常変更・特殊権限明示変更（`applySpecialBits == true`）の双方で適用直前に `LIST` 応答からリンク種別を検証。
  - `LIST` でリンク確認できないサーバーや取得不能時は安全にエラー中止し、`MLSD` がリンクを通常ファイルと返すサーバーで参照先の権限が変わる経路を遮断。
- **【P2-02】FTP/FTPS の最新モード確認へフラグなし `LIST` (`ForceList`) を追加し、保持モードでの古い値フォールバックを廃止 (`src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `BuildFtpChmodProbeOptions()` で通常項目はフラグなし `ForceList` → `ForceList | AllFiles`、ドットファイルは `ForceList | AllFiles` → `ForceList` の順で照会（`LIST -a` を `550` で拒否するサーバーでもフラグなし `LIST` から `1777` 等を取得可能）。
  - 特殊権限保持モード（`!applySpecialBits`）では、画面や走査時の古いキャッシュ値 (`knownExistingSpecialBits`) へのフォールバックを完全に廃止し、最新の `LIST` 実測値のみを採用（取得不能時は理由を表示して安全中止）。
- **【P2-03】SFTP の祖先列挙エラー・通信エラー・重複エントリをシンボリックリンク除外と厳密分離 (`src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `SftpNonFollowingInspectStatus` を `RegularEntry` / `SymbolicLink` / `NotFound` / `PermissionDenied` / `CommunicationError` / `Ambiguous` へ細分化し、実際のシンボリックリンクのみ `SkippedSymlinkCount` へ加算。権限拒否・通信エラー・重複は詳細な原因メッセージ付きで `FailedCount` とエラー一覧へ報告。
- **【P2-04】一括 CHMOD の親ディレクトリ一覧重複取得 ($O(N^2)$) を操作スコープ O(1) キャッシュで解消し、両 UI に中断操作を追加 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `IRemoteStorageClient.BeginChmodOperationScope()` / `ResetChmodOperationScopeCache()` および `SftpDirectoryLookupCache` / `FtpChmodDirCache` を導入。同一フォルダ内の 1,000 ファイル一括 CHMOD でも親・祖先ディレクトリの一覧取得を各 1 回のみ（再接続時は自動リセット）へ削減。
  - WinForms (`MainForm.cs`)・Avalonia (`MainWindow.cs`) 双方に CHMOD 用 `_remoteMutationCts` と「中断」ボタン連動を追加し、中断時は `RemoteChmodResult.IsCanceled` / `UnprocessedCount` により適用済み・失敗・未処理件数を明示表示。
- **【自動回帰テスト拡充】P2-01/P2-02（`LIST -a` 550 時のフラグなし `LIST` によるリンク検知＆`1777` 取得＆キャッシュ共有）、P2-03（SFTP 祖先権限拒否・通信エラーの `FailedCount=1`/`SkippedSymlinkCount=0` 分離）、P2-04（1,000 ファイル一括検査での親一覧 3 回固定＆途中中断カウント検証）の 4 件の `[Fact]` テストを追加（計 449 実行ケース：3 OS Core 413 ケース ＋ Windows 36 ケース）**。

## [v1.1.30] - 2026-12-11 (P1 1件＋P2 2件 全修正: FluentFTP LastReplies の新しい順→古い順正規化・SFTP READDIR 非解決リンク確認＆再帰降下前検証・FTP 未知特殊権限の安全中止)

### Critical Bug Fixes (P1: 1件修正)
- **【P1-01】FluentFTP 52.1.0 の `LastReplies` が新しい順 (newest-first) である仕様に合わせて古い順へ正規化し、自動接続および FTP 厳密一覧取得の回帰を解消 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**:
  - `NormalizeFluentFtpLastRepliesChronological()` および `ValidateFluentFtpListingClientOutcome()` を新設し、自動接続プローブ（`ConnectRawFtpClientWithFreshAutoAsync`）と FTP/FTPS の CHMOD 用厳密一覧取得（`FtpRemoteStorageClient.GetListingStrictAsync`）の双方で `LastReplies` を必ず時系列順（古い順）へ反転してから `ValidateAutoConnectListingOutcome()` を評価するよう統一。
  - これにより実際の `MLSD` 応答（`226 → 125 → 229 → 200`）および `EPSV` 拒否後の `PASV` 回復（`226 → 150 → 227 → 500 → 200`）が正しく成功と判定され、権限拒否 `550`・転送中断 `426` は引き続き確実に失敗判定となる。

### Fixed & Improved (P2: 全 2 件完了)
- **【P2-01】SFTP の直前リンク確認を `REALPATH` 非依存の `READDIR` ベース全セグメント検証へ刷新し、再帰 CHMOD 降下前チェックも追加 (`RemoteStorageClients.cs`, `FtpTransferEngine.cs`)**:
  - `SftpRemoteStorageClient.InspectPathSegmentsWithoutFollowingAsync()` を新設し、SSH.NET の `GetAsync`（内部で `REALPATH` によりリンクを解決）を使わず、ルート `/` から最終要素まで親ディレクトリの `ListDirectoryAsync` (`READDIR` / サーバー側 `lstat`) で各セグメントの種別・属性を確認。途中セグメントまたは最終要素がリンク、あるいは安全に判定不能（重複・取得不可）な場合は参照先へ一切触れずスキップ。
  - `ChangePermissionsCoreAsync` の `ProcessDirectoryPostOrderAsync()` でサブディレクトリへ降りる直前にも `checkIsSymlinkAsync` を実行し、一覧取得後のリンク差し替えによる再帰逸脱を防止。
- **【P2-02】FTP/FTPS で特殊権限を取得できなかった場合に `0` 扱いせず安全中止するよう修正 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `MainWindow.cs`)**:
  - `RemoteSelectionTarget.KnownSpecialBits` および `IRemoteStorageClient.SetPermissionsAsync` の `knownExistingSpecialBits` を `int?`（`null`＝未知、`0..7`＝確認済み）へ変更。
  - `FtpRemoteStorageClient.SetPermissionsAsync` では既存特殊ビット保持時（`applySpecialBits == false`）に適用直前へ `ForceList | AllFiles`（標準 `LIST`）で最新の特殊ビット・リンク種別を取得。`RemotePermissionHelper.ResolveFtpSiteChmodModeArg()` により確認できた特殊ビットを保持し、取得不能 (`null`) の場合は sticky bit 等の意図しない消失を防ぐため理由を明示して安全中止。
- **【自動回帰テスト拡充】P1-01（実際の FluentFTP 降順 `FtpReply` 配列での通常完了・PASV 回復・550 拒否・426 中断）、P2-01（`READDIR` 全セグメント非解決検証・再帰降下前リンク検知）、P2-02（未知特殊ビット中止・確認済み `1`/`0` 保持・明示 4 桁指定）の 4 件の `[Fact]` テストを追加（計 445 実行ケース：3 OS Core 409 ケース ＋ Windows 36 ケース）**。

## [v1.1.29] - 2026-12-11 (P1 1件＋P2 6件 全修正: 自動接続の平文同意必須化・EPSV→PASV回復受理・Linuxハードリンク権限保持・再帰CHMOD後順化＆厳密列挙・シンボリックリンク完全除外・特殊権限12bit保持＆設定・Avalonia狭小ペイン同期横スクロール)

### Security & Critical Fixes (P1: 1件修正)
- **【P1-01】自動接続 (`Auto`) で暗号化候補が失敗した全経路（認証後の `PBSZ`/`PROT P` 失敗・TLS 拒否・一覧失敗）において、平文 FTP 送信前に利用者の明示同意を必須化 (`FtpTransferEngine.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `BuildAutoConnectCandidates()` ですべての暗号化候補を必ず平文 FTP 候補より先へ配置（21・990 以外のポートにも `Implicit FTPS (PASV)` を追加）。
  - `SelectWorkingAutoResourceAsync()` で暗号化候補を試行した後は、失敗段階を問わず平文 FTP へ認証情報を送る前に必ず `confirmPlaintextFallback` による明示承認を要求し、未指定・拒否時は即座に安全中止するよう修正。

### Fixed & Improved (P2: 全 6 件完了)
- **【P2-01】IPv4 `AutoPassive` で先行する `EPSV` 拒否後に `PASV` で回復・完了した候補を正当に受理 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `ValidateAutoConnectListingOutcome()` を時系列状態遷移へ刷新し、`500`/`502` の `EPSV`/`MLSD` 拒否の後に `227`＋`150`/`125`＋`226`/`250` で完了した候補を受理しつつ、`550 Permission denied` 後の単独 `250 CWD` や `426` 未完了は引き続き確実に拒否。
- **【P2-02】Linux（および macOS 代替経路）のごみ箱移動で未選択ハードリンクの権限が変わらないよう修正 (`src/FTPDX.Core/Platform/PlatformServices.cs`)**:
  - 移動後のファイル実体に対する権限変更を廃止し、`Trash` / `files` / `info` の `0700` および `.trashinfo` の `0600` によってアクセス保護を行いつつ、ファイル実体とハードリンクの権限をそのまま保持。
- **【P2-03】再帰 CHMOD を後順（配下を先に変更し親ディレクトリを最後に変更）へ変更し、FTP 列挙拒否も厳密検出 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**:
  - `ProcessDirectoryPostOrderAsync()` により `000` 等の探索権限を外すモードでも全配下を更新してから親ディレクトリを変更（既に読取不可のフォルダへ所有者 `r+x` を付与する回復ケースのみ 1 回解除再試行）。
  - `IRemoteStorageClient.GetListingStrictAsync()` を新設し、FTP で `550 Permission denied` が空一覧に吸収されて「成功・失敗 0 件」と誤表示される経路を完全に遮断。
- **【P2-04】直接選択・チェック混在のシンボリックリンクも CHMOD 対象から完全除外 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `MainWindow.cs`)**:
  - `RemoteSelectionTarget.IsSymlink` の引き継ぎに加え、`IRemoteStorageClient.IsSymbolicLinkAsync()` と SFTP 適用直前の `GetAsync` (`lstat`) 確認により、直接選択・混在選択・再帰走査のすべてでシンボリックリンクをスキップしてリンク先権限の誤変更を防止し、除外件数を完了画面へ明示表示。
- **【P2-05】SFTP/FTP の特殊権限（SetUID / SetGID / Sticky Bit：`1777` 等）の表示・保持・明示変更に対応 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `DesktopDialogs.cs`, `MainWindow.cs`)**:
  - `RemotePermissions` / `RemotePermissionHelper` を 4 桁 12 ビット（`0000`〜`7777`・`rwsr-sr-t` 等）へ拡張し、`SftpRemoteStorageClient` の一覧取得・`SetAttributes` 更新時に `IsUIDBitSet` / `IsGroupIDBitSet` / `IsStickyBitSet` を正確に表示・保持。
  - WinForms / Avalonia 両 CHMOD ダイアログに「特殊権限も変更する」チェックと `SetUID (4000)` / `SetGID (2000)` / `Sticky (1000)` 欄を追加し、未チェック時は対象ごとの既存特殊ビットを保持。
- **【P2-06】狭いペインでも属性列が見切れないよう補助列圧縮とヘッダー同期横スクロールを実装 (`PlatformServices.cs`, `PaneItems.cs`, `MainWindow.cs`)**:
  - `PaneColumnLayoutCalculator.Compute()` でペイン幅不足時に補助列の余剰幅を圧縮するよう改善。
  - Avalonia 版の左右ペインで列ヘッダーと `ListBox` を共通の横スクロール可能 `ScrollViewer` に収め、十分な幅では横スクロールなし、極狭ペイン（318px 等）ではヘッダーと行が完全同期した横スクロールで属性列まで確実に参照可能化。
- **【自動回帰テスト拡充】P1-01・P2-01〜P2-06 の全 7 件を検証する 6 件の `[Fact]` テストを追加（計 441 実行ケース：3 OS Core 405 ケース ＋ Windows 36 ケース）**。

## [v1.1.28] - 2026-12-11 (UI 改善: 長いファイル名でも全カラムを画面内に収める項目優先レイアウト＆手動ドラッグ幅保持・ツールチップ表示)

### Fixed & Improved
- **【左右ファイル一覧の項目表示優先化】長いファイル名があっても横スクロールで「サイズ・更新日時・種類・属性」が画面外へ押し出されないよう修正 (`PlatformServices.cs`, `MainForm.cs`, `MainWindow.cs`)**:
  - `PaneColumnLayoutCalculator.Compute()` で、補助列（サイズ・更新日時・種類・属性）を文字切れゼロの最適幅に確保したうえで、名前列には **ペイン表示幅の残り領域のみ** を割り当てるよう変更（長いファイル名によって既定で横スクロールが発生し他項目が見えなくなる問題を解消）。
  - WinForms 版（`MainForm.cs`）では `SizeChanged` 時に `ClientSize.Width` が変化した場合のみ自動再調整するよう改善し、**1 行目の列ヘッダー境界をドラッグして名前列を手動で広げた際に横スクロールバー出現で幅が元に戻ってしまう現象を防止**。あわせて `ShowItemToolTips = true`＋各行への `ToolTipText` 設定により、省略された長いファイル名もマウスホバーで全文確認可能化。
  - Avalonia 版（`MainWindow.cs`）でも左右リストの横スクロールを無効化し、すべての項目列を常に画面内へ収めるよう統一。
- **【自動回帰テスト更新・拡充】4 列ローカル・5 列リモート双方で極長ファイル名があっても全列合計がペイン幅内に収まることを検証するテストを更新・追加（計 435 実行ケース：3 OS Core 399 ケース ＋ Windows 36 ケース）**。

## [v1.1.27] - 2026-12-11 (新機能: サーバー側ファイルのパーミッション（属性）表示・変更 (CHMOD) を WinForms / Avalonia 両版および FTP/FTPS/SFTP へ実装)

### New Features
- **【リモート一覧への「属性」列追加 ＆ ソート／自動幅最適化対応】(`MainForm.cs`, `MainWindow.cs`, `PaneItems.cs`, `ThemeManager.cs`, `PlatformServices.cs`, `RemoteStorageClients.cs`)**:
  - WinForms 版・Avalonia 版双方のサーバー側ファイル一覧へ **「属性 (Permissions)」列** を追加し、`755 (rwxr-xr-x)` 形式で 8 進数とシンボリック権限を一覧表示。
  - SFTP (`SftpRemoteStorageClient.GetListingAsync`) でも `ISftpFile` の Owner/Group/Others 権限から `Chmod` / `RawPermissions` を自動構築して FTP/FTPS と同一形式で表示。
  - 数値順ソートおよび 5 列構成でのペイン最大幅自動計算に対応。
- **【パーミッション変更 (CHMOD) コア＆プロトコル対応】(`src/FTPDX.Core/FtpTransferEngine.cs`, `src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `RemotePermissions` / `RemotePermissionHelper`（`000`〜`777` 8 進数・先頭 `0` 付き 4 桁・シンボリック表記の相互解析・検証）および `FtpTransferEngine.ChangePermissionsAsync` / `ChangePermissionsCoreAsync` を新設。
  - **FTP / FTPS**: `SITE CHMOD <mode> <path>` による属性変更を実装。
  - **SFTP**: `SftpClient.ChangePermissions` による属性変更を実装。
  - **WebDAV / Amazon S3**: `SupportsChmod = false` とし、UI メニューを自動無効化（直接呼出時は `NotSupportedException`）。
  - 単一選択・複数チェック選択・サブフォルダ再帰適用（すべて／ファイルのみ／フォルダのみ）に対応し、再帰実行時はルート `/` 拒否・循環パス防止・シンボリックリンク除外（リンク先への誤変更防止）を徹底。
- **【CHMOD 設定ダイアログ ＆ 右クリックメニュー】(`MainForm.cs`, `DesktopDialogs.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - リモート一覧の右クリックメニューに **「属性変更 (CHMOD)...」** を追加。
  - 所有者・グループ・その他の **3×3 チェックボックス**、**3 桁 8 進数入力（双方向即時連動）**、**シンボリック即時プレビュー**、**プリセットボタン (`755` / `644` / `600` / `700`)**、およびフォルダ選択時の **再帰適用・対象スコープ切替** を備えた専用ダイアログを Windows / Avalonia 両版へ実装。適用前にセッション一致を確認し、完了後はリモート一覧を自動更新。
- **【自動回帰テスト拡充】パーミッション解析・検証、非再帰／再帰（ファイルのみ・フォルダのみ・シンボリックリンク除外）、ルート `/` 拒否・エラー集約、5 列カラム幅計算の 4 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 434 実行ケース：3 OS Core 398 ケース ＋ Windows 36 ケース）**。

## [v1.1.26] - 2026-12-11 (P1 1件＋P2 3件 全修正: FTPS認証後の無断平文フォールバック防止・一覧完了応答の厳格検証・Linuxごみ箱権限0700/0600保護＆バックスラッシュ復元修正)

### Security & Critical Fixes (P1: 1件修正)
- **【P1-01】FTPS ログイン成功後の一覧取得失敗による平文 FTP への無断フォールバックを完全に遮断 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `SelectWorkingAutoResourceAsync` / `SelectWorkingAutoCandidateAsync` を **接続・認証フェーズ (`tryConnectAndLoginAsync`)** と **一覧検証フェーズ (`verifyListingAsync`)** の 2 段階へ分離。
  - FTPS で認証に成功した後に一覧取得エラー（タイムアウト等）が発生した場合は、自動リトライを暗号化候補のみ（例：`Explicit FTPS (PASV)`）に限定。
  - すべての暗号化候補で一覧取得に失敗し平文 FTP 候補へ進む場合は、**平文へ認証情報を送信する前**に Windows / Avalonia 両 UI でセキュリティ警告確認ダイアログ（安全な既定ボタン＝「いいえ」）を必須表示し、未承認・ハンドラ未指定時は平文接続せず安全中止するよう修正。

### Fixed & Improved (P2: 全 3 件完了)
- **【P2-01】FluentFTP が権限拒否 `550` 等を吸収して空一覧を返すケースを厳格に検出・拒否 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `ValidateAutoConnectListingOutcome()` を新設し、`GetListing()` 実行中にサーバーから受信した全応答列（`LastReplies` / `LastReply`）および接続状態を検証。
  - 正常な空フォルダー（`226`/`250` 完了応答、または権限拒否語句を含まない明確な `550 No files found` 等）と、権限拒否 `550`・データ接続失敗 `425`/`426`・未完了応答（`227`/`150` 止まり）を厳密に区別し、一覧取得に失敗した候補が「最適な接続方式」として誤採用されないよう修正。
- **【P2-02】Linux（および macOS 代替経路）のごみ箱移動でアクセス範囲が広がらないよう所有者専用権限 (`0700` / `0600`) を徹底 (`src/FTPDX.Core/Platform/PlatformServices.cs`)**:
  - `EnsureSecureUserTrashDirectory()` を新設し、`Trash` / `files` / `info`（および `~/.Trash`）の新規作成を `0700` で行い、既存ディレクトリはシンボリックリンク拒否・所有者 UID 一致・`0700` 権限を検証してから保存。
  - `.trashinfo` は `FileStreamOptions.UnixCreateMode = 0600` で原子的作成し、元の親ディレクトリが `0700` 等の非公開権限だった場合は移動後のファイル本体も同範囲へ引き締めて他ローカルユーザーからの閲覧を防止。
- **【P2-03】Linux ごみ箱代替処理でバックスラッシュを含むファイル名の復元先パスが変化する問題を修正 (`src/FTPDX.Core/Platform/PlatformServices.cs`)**:
  - `EncodeXdgTrashInfoPath()` を新設し、Linux / macOS では `/` のみで分割してファイル名内の `\` をディレクトリ区切りへ置換せず `%5C` として正確にエンコード。
- **【自動回帰テスト拡充】P1-01（FTPS 認証後一覧失敗時の無断平文拒否・否認時中止・承認後のみ平文進行）、P2-01（`226`/`250`/`550 No files` 許可 vs `550 Permission denied`/`425`/`227`/`150` 拒否）、P2-02（`0700`/`0600` 検証＆他ユーザー所有拒否）、P2-03（`\` → `%5C` 往復検証）の 4 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 430 実行ケース：3 OS Core 394 ケース ＋ Windows 36 ケース）**。

## [v1.1.25] - 2026-12-11 (v1.1.24 精査・堅牢化: ごみ箱移動のネイティブ構造体・非対応ドライブ保護、自動接続の候補別クリーン再生成＆高速プローブ、Avalonia 列・メニュー動的同期)

### Hardening & Bug Fixes
- **【ごみ箱移動の安全性・確実性強化】Windows `SHFileOperationW` のダブル NUL バッファ明示確保と非対応ドライブ事前拒否 (`src/FTPDX.Core/Platform/PlatformServices.cs`)**:
  - `SHFILEOPSTRUCTW64` / `SHFILEOPSTRUCTW32` の `pFrom` を `string` から `IntPtr` へ変更し、`Marshal.AllocHGlobal` で UTF-16LE＋ダブル NUL (`\0\0`) を確実に渡すよう修正（.NET 文字列マーシャリングによるダブル NUL 切り捨てリスクを根絶）。
  - `ValidateWindowsRecycleBinPreconditions()` を新設し、UNC パス・ワイルドカード (`*`, `?`)・固定ドライブ以外（USB リムーバブル・ネットワーク・光学ドライブ等）を事前拒否するとともに、`FOF_NOERRORUI` を外して `FOF_WANTNUKEWARNING` を確実に有効化。
  - macOS (`osascript`) / Linux (`gio trash`) 呼び出し時の `stdout`/`stderr` 非同期ドレインとタイムアウト時強制終了を追加し、パイプ満杯デッドロックを解消。また既にごみ箱ディレクトリ自身・配下にある項目の移動を拒否。
- **【自動接続 (`Auto`) の状態汚染排除・高速化・透明性向上】候補ごとに新規 `AsyncFtpClient` を生成して検証 (`FtpTransferEngine.cs`, `RemoteStorageClients.cs`)**:
  - `FtpRemoteStorageClient` の内部クライアント差し替えおよび `SelectWorkingAutoResourceAsync` / `ConnectRawFtpClientWithFreshAutoAsync` を新設。FTPS で失敗したクライアントを次候補へ使い回さず即座に破棄し、候補ごとに真っさらな `AsyncFtpClient` で接続＋`PWD`＋`GetListing` を検証。
  - 自動接続プローブ中のみ短めのタイムアウト（接続 6 秒 / 読取・データ 8 秒）を適用し、確定後に通常タイムアウト（10 秒 / 30 秒）へ復元することで、FTPS データチャネルが応答しないサーバーでの待機時間を大幅に短縮。
  - 採用したデータ接続方式 (`DataConnectionType`) をワーカー接続へも明示反映し、自動接続の試行・確定ログを転送ログへ詳細出力。
- **【UI/UX 仕上げ】WinForms / Avalonia 両版のカラム・コンテキストメニュー・削除確認を統一強化 (`MainForm.cs`, `src/FTPDX.Desktop/MainWindow.cs`)**:
  - Avalonia 版で列ヘッダーボタンとローカル／リモートコンテキストメニューの言語切替時リアルタイム再翻訳、および `ContextMenu.Opening` 時の有効/無効状態同期を追加。
  - WinForms 版でテーマ・DPI 変更時にも `AdjustFileListColumns` を再実行。両 UI のローカル削除確認ダイアログでフォルダ種別 (`[フォルダ]`) および単一削除時のフルパスを明示。
- **【自動回帰テスト拡充】Windows ごみ箱ダブル NUL・ドライブ種別事前検証、ごみ箱内パス拒否、自動接続の候補別クライアント破棄＆ログ出力、狭小・極大ペイン幅境界の 4 件の `[Fact]` テストを追加（計 426 実行ケース：3 OS Core 390 ケース ＋ Windows 36 ケース）**。

## [v1.1.24] - 2026-12-11 (実機 UX・接続安定性 4 点改善: 左右カラム幅の自動最適化・自動接続のフォルダ一覧確認つき最適選択・選択一括解除・ローカルファイルのごみ箱移動)

### New Features & UX Improvements
- **【1. 左右ファイル一覧のカラム幅自動最適化】ペイン最大幅＋文字幅に応じた動的カラムレイアウトを実装 (`PlatformServices.cs`, `MainForm.cs`, `PaneItems.cs`, `MainWindow.cs`)**:
  - `PaneColumnLayoutCalculator` を新設。WinForms 版では `TextRenderer.MeasureText` によるヘッダー・表示項目の実測幅から補助列（サイズ・更新日時・種類）を文字切れゼロに保ちつつペインの残り最大領域を名前列へ自動配分（長いファイル名は文字数に応じて自動拡張、フォルダ読込・スプリッタ移動・ウィンドウリサイズ・言語切替・DPI 変更時に即時追従）。
  - Avalonia 版でも `PaneColumnWidthsState` によりヘッダーと全行の列幅を文字数に応じて動的同期し、名前列が最大領域を使うよう改善。
- **【2. 自動選択 (`Auto`) 接続の最適化】フォルダ一覧取得まで動作する接続方式を自動選択 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `BuildAutoConnectCandidates()` / `SelectWorkingAutoCandidateAsync()` を新設し、自動選択時はログインだけでなく `PWD`＋ディレクトリ一覧取得（データチャネル＆操作権限）まで実際に成功した方式のみを採用（ポート 21 等は `Explicit FTPS (AutoPassive)` → `Explicit FTPS (PASV)` → `Plain FTP (AutoPassive)` → `Plain FTP (PASV)`、ポート 990 は `Implicit FTPS` 優先）。
  - 制御チャネルだけ FTPS で通ってフォルダ表示ができないサーバーで FTPS に固定される現象を解消しつつ、FTPS 上で明確な認証エラー (`530`) が出た場合は平文へパスワードを流さず即座に停止する安全制御を維持。
- **【3. ファイル選択の一括解除】ツールバー・右クリックメニュー・`Esc` キーに対応 (`MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - ローカル・リモート両ペインのツールバーに「選択解除」ボタン、右クリックメニューに「選択をすべて解除 (Esc)」を追加し、チェック状態および行選択をワンクリックまたは `Esc` キーで一括解除可能化。
- **【4. ローカルファイルの右クリック削除（確認ダイアログ＋ごみ箱移動）】完全削除せず復旧可能な OS ごみ箱へ移動 (`PlatformServices.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `IRecycleBinService` / `DefaultRecycleBinService` (`PlatformServices.RecycleBin`) を新設（Windows は 64/32bit 対応 `SHFileOperationW` `FOF_ALLOWUNDO`、macOS は Finder Trash / `~/.Trash`、Linux は `gio trash` / FreeDesktop XDG Trash `.trashinfo` 生成。ごみ箱非対応の UNC パスや移動失敗時に完全削除へフォールバックしない安全設計）。
  - ローカル一覧の右クリックメニュー（および `Delete` キー）から「ローカルPCからこのファイルを削除します（ゴミ箱に移動します）がよろしいですか？」の確認ダイアログを経てごみ箱へ移動し、一覧を即時更新。
- **【自動回帰テスト拡充】カラム幅計算・自動接続フォールバック＆`530`保護・ごみ箱移動＆衝突回避＆安全拒否の 4 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 422 実行ケース：3 OS Core 386 ケース ＋ Windows 36 ケース）**。

## [v1.1.23] - 2026-12-11 (P2 全 2 件修正: 途中欠損 INI の宣言件数・必須項目検証による保存前中止 + 汎用 INI の 0C 始まり平文 16 進パスワード保護)

### Fixed & Improved (P2: 全 2 件完了)
- **【P2-01】途中で切れた INI の取り込みを保存前に検出・中止し、既存の接続パスワードやブックマークの消失を防止 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `ValidateIniCompletenessOrThrow()` を新設し、`InspectIniFile()`・`ImportFromIni()` の双方で検証を実行。
  - FTPDX が出力した INI (`Generator=FTPDX ...`) について、宣言件数 (`SetNum` / `HostCount`) の一致・連続セクション (`Host0..HostN-1`)・各ホストに必ず出力される必須項目（`Set`/`Level`, `HostName`, `HostAdrs`, `UserName`, `Password`/`PassWord`, `LocalDir`, `RemoteDir`, `Port`, 暗号化フラグ, `FTPDX_Encryption`, `FTPDX_AllowInvalidCert`, `FTPDX_EnableFolderFilter`, `FTPDX_FilterFolder`, `FTPDX_Workers`, バージョン別必須項目）・不完全行 (`HasMalformedNonEmptyLine`) を検証し、欠落時は `InvalidDataException` で即座に中止（1 件出力が `Password=` 直前で切れたケースや 2 件出力の 2 件目欠落も確実に遮断）。
  - 公式 FFFTP INI でも `[FFFTP\Options]` の `SetNum` に対してホストセクション数が不足している場合は途中欠損として安全中止。
- **【P2-02】暗号化ヘッダーのない汎用 INI で `0C` 始まりの平文 16 進パスワードが破損扱いされる回帰を修正 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `LooksLikeCorruptedEncryptedPassword()` を明示的な区切り構造（`0C<16桁以上HexIV>:...`, `0C:...`, `0A:...`, `0B:...`）の検出へ絞り込み、`0C` と 16 進文字の並びだけ（例: 16 桁の平文パスワード `0C0123456789ABCD`）は暗号化ヘッダーのない汎用 INI では平文として復元するよう修正（FTPDX 出力 INI・暗号化ヘッダー付き INI では `IsEncryptedPasswordDocument()` によりコロンなし欠損も引き続き厳密拒否）。
- **【自動回帰テスト拡充】P2-01（2 件・1 件 FTPDX バックアップの `Password=` 直前欠損・2 件目欠落・行途中欠損・公式 `SetNum` 不足の全パターン中止と既存ブックマーク保護）および P2-02（汎用 INI での `0C` 始まり 16 桁平文復元 vs 暗号化ヘッダー付き INI での拒否）の 2 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 418 実行ケース：3 OS Core 382 ケース ＋ Windows 36 ケース）**。

## [v1.1.22] - 2026-12-11 (P2-01 修正: 破損・途中欠損した暗号化パスワード欄を未復号として扱い、既存ブックマークの保存済みパスワード上書きを防止)

### Fixed & Improved (P2-01 完了)
- **【P2-01】破損・途中欠損した暗号化パスワード欄を取り込んでも平文誤認せず、未復号ホストとして既存の保存済みパスワードを保護 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `IsEncryptedPasswordDocument()` を新設し、FTPDX 自身が出力した INI (`Generator=FTPDX ...`) や FFFTP の暗号化ヘッダー（`CredentialCheck` / `CredentialSalt` / `EncryptAllDetector` / `EncryptAll` / `EncryptAllChecksum`）を持つ INI では非空の `Password` 欄が暗号化形式であることを必須化。
  - `LooksLikeCorruptedEncryptedPassword()` を新設し、暗号化ヘッダーのない汎用 INI や単体 `TryDecryptPassword()` でも途中で欠損・破損した `0C` / `0A:` / `0B:` 文字列を平文パスワードと誤認せず拒否（汎用 INI の通常平文パスワードや `"0Apple"` の取り込みは従来どおり維持）。
  - 破損した暗号化欄は `InspectIniFile` で暗号化件数に計上し、`ImportFromIni` でパスワード空欄＋未復号ホスト一覧（`UndecryptedHostNames`）へ登録することで、Windows / Avalonia 両 UI の確認ダイアログおよび `BookmarkManager.ImportAtomic`（結合・全置換の双方）による既存保存済みパスワード保護経路が確実に動作するよう修正。
- **【自動回帰テスト拡充】破損・途中欠損した暗号化欄 5 パターンにおける結合・全置換双方での既存パスワード保護と、汎用 INI での平文維持＋欠損 `0C` 拒否を検証する 2 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 416 実行ケース：3 OS Core 380 ケース ＋ Windows 36 ケース）**。

## [v1.1.21] - 2026-12-11 (P2-01 修正: マスター照合済み公式 INI におけるキーキャップ絵文字・囲み記号など全非制御 UTF-8 接続パスワードの復元統一)

### Fixed & Improved (P2-01 完了)
- **【P2-01】マスター照合済みの公式 INI で、キーキャップ絵文字 (`1️⃣` / `#️⃣` の `U+20E3`) や囲み丸 (`U+20DD`) 等を含む接続パスワードを漏れなく復元できるよう文字条件を統一 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - ヘッダー確認値でマスターパスワードを照合できた公式形式（`trustOfficialKeyRandomTail == true`）に限定し、厳密な UTF-8 復号・NUL 終端処理・`U+FFFD` および全制御文字（C0/DEL/C1 `Rune.IsControl`）の拒否を維持したまま、狭い Unicode カテゴリ許可リスト（`strictUnicodeCategory`）を外すよう修正。
  - これにより `EnclosingMark`（`U+20E3` / `U+20DD`）・`Format`（`U+200C` / `U+200D` / サブディビジョン国旗タグ文字等）を含むすべての非制御 UTF-8 接続パスワードが出力・再取り込み間で一貫して復元可能化。
  - マスター確認がない形式（単体 `TryDecryptPassword` やヘッダーなし INI）では従来どおり `strictUnicodeCategory: true` の厳格判定を維持。
- **【自動回帰テスト拡充】キーキャップ絵文字 (`1️⃣` / `#️⃣`)・囲み丸 (`U+20DD`)・`U+200C`/`U+200D`・タグ国旗絵文字の往復復元、誤マスター拒否、未検証単体復号の厳格維持、および C1 制御文字 (`U+0085`) 拒否を検証する `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 414 実行ケース：3 OS Core 378 ケース ＋ Windows 36 ケース）**。

## [v1.1.20] - 2026-12-11 (P2 全 2 件修正: 既定固定鍵の手入力時明示同意必須化・結合絵文字 ZWJ/ZWNJ 接続パスワードの復元対応)

### Fixed & Improved (P2: 全 2 件完了)
- **【P2-01】公開既定固定鍵 (`DefaultPassword`) を手入力した場合も、コアと両 UI で互換モードの明示同意を必須化 (`FfftpIniMigrator.cs`, `MainForm.cs`, `DesktopDialogs.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `FfftpIniMigrator.IsDefaultWeakMasterPassword()` を新設し、空欄だけでなく `"DefaultPassword"` の手入力時も `ExportToIni(includePasswords: true)` で `allowDefaultWeakMasterPassword: true` の明示指定を必須化。
  - Windows 版（`MainForm.cs`）・Avalonia 版（`DesktopDialogs.cs`）の双方で、`"DefaultPassword"` 入力時にも互換モードチェックを有効化し、未チェックで確定しようとした場合は公開既定固定鍵である旨と理由を明示案内するよう修正（パスワード除外出力時は従来どおり既定鍵ヘッダーで共有用 INI を出力可能）。
- **【P2-02】マスター照合済みの公式 INI で、結合絵文字等に含まれるゼロ幅接合子 (`U+200D`)・ゼロ幅非接合子 (`U+200C`) を含む接続パスワードを復元可能化 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `TryDecryptAes0CRaw` / `TryValidateDecryptedText` / `IsPlausiblePasswordString` に `allowZeroWidthJoiners` を追加し、ヘッダーでマスターパスワードを照合できた公式形式（`trustOfficialKeyRandomTail == true`）に限定して `U+200C` / `U+200D` を保持。
  - 制御文字（`Rune.IsControl` / `U+FFFD` 等）の拒否およびマスター確認がない形式の厳格判定はそのまま維持。
- **【自動回帰テスト拡充】P2-01（`"DefaultPassword"` 手入力の拒否・明示同意時の成功・パスワード除外時の許可）および P2-02（結合絵文字 `👨‍👩‍👧‍👦` / `👩‍💻`・`U+200C` の往復復元・誤マスター拒否・未検証単体復号の厳格維持・制御文字拒否）の 2 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 413 実行ケース：3 OS Core 377 ケース ＋ Windows 36 ケース）**。

## [v1.1.19] - 2026-12-11 (P2 全 3 件修正: CredentialSalt 省略と明示 0 の厳密区別・FFFTP 標準画面のマスター入力検証・パスワード除外時の独自マスター無視)

### Fixed & Improved (P2: 全 3 件完了)
- **【P2-01】`CredentialSalt` 省略 INI と明示値 `CredentialSalt=0` を厳密区別して照合 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `TryParseCredentialSalt` を新設し、ソルト省略 (`null`)・明示値 `0` (`0u`)・不正文字列 (`false`) を厳密に分離。
  - `ComputeOfficialCredentialCheck` / `VerifyOfficialCredentialCheck` で、`CredentialSalt` が省略された INI ではソルト 4 バイトを付けない公式ハッシュ（公式仕様の終端 NUL 付き `SHA-1(UTF8(master) || 0x00)` および互換上の許容形式である終端 NUL なし `SHA-1(UTF8(master))`）で照合し、明示 `CredentialSalt=0` では 4 バイトゼロソルト付きのみを照合するよう修正。
- **【P2-02】FFFTP 標準画面で復元できないマスターパスワードの事前検証を追加 (`FfftpIniMigrator.cs`, `MainForm.cs`, `DesktopDialogs.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `ValidateExportMasterPassword()`（`MaxFfftpMasterPasswordUtf8Bytes = 128`）を新設し、パスワードを含める INI 出力時に **先頭・末尾の半角空白** または **UTF-8 で 128 バイト超（例: 日本語 43 文字 = 129 バイト）** をコア (`ExportToIni`)・Windows UI・Avalonia UI のすべてで出力前に拒否するよう修正。
- **【P2-03】パスワード除外時に入力済みの独自マスターパスワードを完全に無視 (`FfftpIniMigrator.cs`, `MainForm.cs`, `DesktopDialogs.cs`)**:
  - `ExportToIni` で `includePasswords == false` の場合は渡された独自マスターを無視して既定鍵（`DefaultPassword`）で `CredentialCheck` / `EncryptAllDetector` を生成するよう修正。
  - Windows 版（`MainForm.cs`）・Avalonia 版（`DesktopDialogs.cs`）の双方でも、チェックオフ時は無効化された入力欄の文字列を出力処理へ渡さないよう修正（共有用 INI を FFFTP の初期状態でそのまま開けることを確認）。
- **【自動回帰テスト拡充】P2-01（ソルト省略 vs 明示 `0` の厳密区別と復元）・P2-02（128B 許容 / 129B 日本語・前後半角空白拒否）・P2-03（パスワード除外時の独自マスター無視と既定鍵ヘッダー検証）の 3 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 411 実行ケース：3 OS Core 375 ケース ＋ Windows 36 ケース）**。

## [v1.1.18] - 2026-12-10 (P2-01 完了: FFFTP 公式マスターパスワード確認値 CredentialSalt / CredentialCheck 40文字ハッシュの双方向読み書きを完全実装)

### Fixed & Improved (P2-01 完了)
- **【P2-01】FFFTP v5.8 公式のマスターパスワード確認値（`CredentialSalt` ＋ `CredentialCheck` 40 文字ハッシュ）の読み書きを完全実装 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - 実 INI との照合で確定した公式アルゴリズム `SHA-1(UTF8(masterPassword) || 0x00 || BigEndianUInt32(CredentialSalt))`（20 バイトを 4 ビット単位で `'@'`〜`'O'` の 40 文字へ符号化）を `ComputeOfficialCredentialCheck()` / `VerifyOfficialCredentialCheck()` として実装。
  - **出力 (`ExportToIni`)**: ルートセクション `[FFFTP]` へランダムな 31 ビット正整数 `CredentialSalt`・`CredentialCheck`・`EncryptAll=0`・`EncryptAllDetector`・`EncryptAllChecksum` を公式仕様どおりに出力。これにより独自マスターパスワード付き INI でも FFFTP 標準起動時にマスターパスワード入力画面へ正常遷移する。
  - **取り込み (`ImportFromIni`)**: `VerifyFileMasterPasswordIfPresent()` で `CredentialCheck`（40 文字ハッシュ＋`CredentialSalt`）を定数時間比較（`CryptographicOperations.FixedTimeEquals`）で最優先照合。不一致や破損形式は即座にフェイルクローズ拒否し、誤ったマスターパスワードによる誤復号を完全に排除。
- **【自動回帰テスト拡充】`CredentialCheck` ゴールデンベクタ・負値塩 (`int32`) 互換・独自マスター往復・`CredentialCheck` 単独 INI（日本語＆空欄乱数終端復号／誤マスター拒否／破損形式フェイルクローズ）の 2 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 408 実行ケース：3 OS Core 372 ケース ＋ Windows 36 ケース）**。

## [v1.1.17] - 2026-12-10 (P1 全件修正: 全設定暗号化 INI の誤取り込み・全置換防止 + 匿名 FTP パスワード平文 UserMail 出力の完全廃止)

### Security & Critical Fixes (P1: 2件修正)
- **【P1-01】FFFTP の全設定暗号化 INI (`EncryptedOptions` / `EncryptAll=1` / `CredentialCheck1` / `EncryptAllDetector`=`"1"`) を検出時点で安全中止するよう修正 (`FfftpIniMigrator.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `IsFullSettingsEncryptedDocument()` を新設し、全設定暗号化形式を検出した場合は `InspectIniFile` が `IsEncryptedAllSettings=true`・`HostCount=0` を返し、`ImportFromIni` も `NotSupportedException` を送出して即座に中止するよう変更。
  - Windows 版（`MainForm.cs`）・Avalonia 版（`MainWindow.cs`）の双方で、検出時点で未対応形式である旨と FFFTP 側での一時解除手順を案内して終了することで、不完全な復号結果による保存・全置換（既存ブックマーク喪失）経路を完全に遮断。
- **【P1-02】「パスワードを暗号化して含める」INI 出力で匿名 FTP のパスワードが平文 `UserMail` へ出力される問題を根絶 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `ExportToIni` からブックマークのパスワードを平文 `UserMail=` へ書き出す処理を全面廃止。
  - パスワードを暗号化して含める場合、ユーザー名が `anonymous` のブックマークであっても保存済みパスワードが存在すれば **`Anonymous=0`＋ホスト個別の暗号化 `Password=0C...`** として出力（平文漏洩をゼロにしつつ、FFFTP 読込時および FTPDX 再取り込み時の双方でログイン情報を保持）。パスワード除外時または空欄時のみ `Anonymous=1`・`Password=` とする。
- **【自動回帰テスト拡充】P1-01（変換済み `EncryptedOptions` 4 ホスト・`EncryptAll=1`・`CredentialCheck1`・`EncryptAllDetector`=`"1"` の全経路検出＆`NotSupportedException` 中止）および P1-02（独自マスターパスワード含む匿名 FTP パスワードの非平文化・`UserMail=` 非出力・暗号化往復）を検証するテストを更新・追加（計 406 実行ケース：3 OS Core 370 ケース ＋ Windows 36 ケース）**。

## [v1.1.16] - 2026-12-10 (P2 修正: 匿名/通常FTPログイン情報整合・旧版 C:\5C-work 保護・全設定暗号化 EncryptedOptions 対応・EncryptAll=0 整合検証)

### Fixed & Improved
- **【P2-01】`[FFFTP]` ルートセクションへの `EncryptAll=0` 出力および `EncryptAll` / `EncryptAllDetector` 整合照合を追加 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `ExportToIni` で `[FFFTP]` に `EncryptAll=0` を併記し、`VerifyFileMasterPasswordIfPresent` で `EncryptAll` と `EncryptAllDetector` 復号値（`"0"` / `"1"`）の一致を厳格検証。
  - ※公式 `CredentialCheck` / `CredentialCheck1`（40 文字ハッシュ）の算出式は未照合のため、次版で公式実装と照合次第追加予定。
- **【P2-02】匿名・通常 FTP のログイン情報（`Anonymous` / `ftp` アカウント / `UserMail`）の双方向整合を修正 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `IsAnonymousHost` を公式の `Anonymous` フラグ基準へ統一し、共通ホスト設定の通常アカウント `ftp` を継承したホストが `anonymous` へ変わる不具合を解消。
  - 取り込み時、匿名ホスト（`Anonymous=1`）は `DefaultHost.Password` を継承せず、`[FFFTP\Options]` / `[FFFTP\EncryptedOptions]` の公式 `UserMail` を匿名パスワードとして取得。
  - 出力時（`includePasswords=true`）、匿名ブックマークのパスワードを `[FFFTP\Options]` の `UserMail=` へ出力し、一致する匿名ホストは `Anonymous=1`・`Password=`（空欄）として FFFTP 公式読込規則に準拠（異なるパスワードを持つ別匿名ホストがある場合は `Anonymous=0`・暗号化 `Password` として損失なく出力）。
- **【P2-03】旧版 FTPDX 出力の `C:\5C-work` 誤変換を修正 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `[FFFTP]` の `Generator=FTPDX <version>` を解析し、`v1.1.14` 未満の旧 FTPDX 出力 INI ではエスケープ展開をスキップして生文字列を完全保持。
  - `Generator` ヘッダーがない INI でも `C:\5C-work` を誤展開しないよう `IsValidFfftpEscapedWindowsPath` の判定を厳格化。
- **【P2-04】FFFTP の全設定暗号化 INI (`[FFFTP\EncryptedOptions]`) のプレビュー・復号取り込みおよび安全中止に対応 (`FfftpIniMigrator.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `HostSectionRegex` および `ParseIniDocument` が `[FFFTP\EncryptedOptions]` / `DefaultHost` / `HostN` を認識し、`IniPreviewSummary.IsEncryptedAllSettings` で全設定暗号化 INI を明示検出。
  - `ImportFromIni` で `EncryptedOptions` 内の `0C` 暗号化フィールド（`Set`, `HostName`, `HostAdrs`, `UserName`, `Password`, `LocalDir`, `Port`, `NoEncryption`, `FTPES`, `FTPIS`, `Anonymous`, `UserMail`）をマスターパスワードで復号。誤マスター時は壊れた暗号文をブックマーク化せず、Windows / Avalonia UI の再入力および 0 件時の既存ブックマーク保護中止に対応。
- **【自動回帰テスト拡充】`EncryptAll` 整合、通常 `ftp` 継承＆`UserMail` 往復、`C:\5C-work` 保護、`EncryptedOptions` プレビュー・完全復号・誤マスター拒否の 5 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 405 実行ケース：3 OS Core 369 ケース ＋ Windows 36 ケース）**。

## [v1.1.15] - 2026-12-10 (P1 匿名FTPへの共通パスワード混入防止 + P2 4件修正: [FFFTP]検査欄配置・空欄/結合濁点復号・旧版Windowsパス保護・照合強化)

### Security & Critical Fixes (P1: 1件修正)
- **【P1】匿名 FTP ホストへ共通ホスト (`DefaultHost`) のパスワードが引き継がれる問題を遮断 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `IsAnonymousHost()` を新設し、`InspectIniFile`・`ImportFromIni` 双方で `Anonymous=1`（個別設定優先・`DefaultHost` 継承）および `UserName=anonymous`/`ftp` を先に判定。
  - 匿名ホストでは `DefaultHost` の `Password` および一般 `UserName` を一切引き継がないよう修正（`ExportToIni` でも `Anonymous=0`/`1` を明示出力）。

### Fixed & Improved (P2: コード修正 4 件)
- **【P2-01】FFFTP 向け INI 出力の `EncryptAllDetector` を公式のルートセクション `[FFFTP]` 直下へ配置 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - パスワードを含む場合・含まない場合の双方で、`[FFFTP]` セクションに `0C` 暗号化済み `EncryptAllDetector`（復号値 `"0"`）を出力するよう修正。
- **【P2-02】マスターパスワード照合と誤鍵拒否の強化 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `VerifyFileMasterPasswordIfPresent` の優先順位を `[FFFTP]` ルートセクション先頭とし、`CredentialCheck` 系キーの `0C` 検査を追加。公式鍵候補から非公式 UTF-16LE を外し、ヘッダー未検証時のランダム終端最小長を 3 バイトへ厳格化。
- **【P2-03】空の `0C` パスワード（乱数終端付き）および結合濁点付き日本語パスワードの復号に対応 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - ヘッダー照合済み環境で `"\0<random...>"` 形式の空パスワードを正常に `""` として復号するよう修正。
  - `IsPlausiblePasswordString` に `UnicodeCategory.NonSpacingMark` / `SpacingCombiningMark` を追加し、結合濁点・半濁点（`U+3099` / `U+309A` 等）を含む日本語パスワードを正常復号可能化。
- **【P2-04】旧版 FTPDX 出力の未エスケープ Windows パス (`C:\2026` 等) の誤変換を修正 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `IsValidFfftpEscapedWindowsPath` / `LooksLikeFullyDoubledBackslashPath` で、ドライブ直後が `\\` でも `\5C` でもない単独 `\` パス（`C:\2026`, `C:\ab\cd`）および生 UNC パス（`\\server\2026`）を非エスケープ生パスとしてそのまま保持するよう修正。
- **【自動回帰テスト拡充】匿名 FTP パスワード非継承、`[FFFTP]` 直下 `EncryptAllDetector` 出力、空 `0C` パスワード＆結合濁点復号、および `C:\2026` / UNC 生パス保護の 4 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 400 実行ケース：3 OS Core 364 ケース ＋ Windows 36 ケース）**。

## [v1.1.14] - 2026-12-10 (P1 FFFTP v5.8 通常 INI パスワード移行修正 + P2 3件修正: 暗号化 EncryptAllDetector・共通ホスト継承・Windows パス入出力エスケープ)

### Critical Fixes (P1: 1件修正)
- **【P1】FFFTP v5.8 通常 INI の `EncryptAllDetector` (`"0"`) 検証と、文字列終端後乱数パディング付き `0C` パスワード復号を修正 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `VerifyFileMasterPasswordIfPresent` / `TryVerifyOfficialEncryptAllDetector` で、FFFTP v5.8 が通常設定時に保存する復号値 `"0"`（および全暗号化時の `"1"`）の双方を公式 16 バイト鍵で検証するよう修正（誤ったマスターパスワード時は全 `0C` ホストを確実に未復号拒否）。
  - `TryDecryptAes0CRaw` で FFFTP 公式が NUL 終端 (`\0`) 以降に詰める乱数バイトを許容するよう修正し、短い ASCII・日本語・固定長バッファ・ブロック境界（16/32 バイト NUL なし）のすべての公式 `0C` パスワードを正しく復号可能化。

### Fixed & Improved (P2: コード修正 3 件)
- **【P2-01】FFFTP 向け INI 出力の検査欄 (`EncryptAllDetector`) を `0C` 暗号化値 (`"0"`) として出力 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - 平文 `EncryptAllDetector=1` 出力を廃止し、`[FFFTP\Options]` へ `EncryptPasswordAes0C("0", effectiveMaster)` を出力することで FFFTP 公式読込処理での設定破損誤判定を解消。
- **【P2-02】共通ホスト設定 (`[FFFTP\Options\DefaultHost]`) からの `HostAdrs`・`UserName`・`Password` 継承を追加 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `InspectIniFile` および `ImportFromIni` の双方で、ホスト個別設定が省略している `HostAdrs`・`UserName`・`Password` を `DefaultHost` から引き継ぐよう修正。
- **【P2-03】Windows 初期ディレクトリ (`LocalDir`) の双方向エスケープ整合を修正 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - 入力側: `C:\\Users\\\E9\96\8B\E7\99\BA\\01_data` のようにパス区切り二重化 (`\\`) とバイトエスケープ (`\HH`) が混在する公式 FFFTP 入力で二重バックスラッシュが残らないよう `IsValidFfftpEscapedWindowsPath` / `UnescapeFfftpIniValue` を修正（非エスケープの通常パス `C:\Users\new\test` / `C:\01data` も非破壊維持）。
  - 出力側: `EscapeFfftpIniValue` を新設し、バックスラッシュを `\\` へエスケープ出力することで、`C:\01_work\2026_release` のように数字や 16 進文字で始まるフォルダを含むパスが FFFTP 読込規則で変化する問題を解消。
- **【自動回帰テスト拡充】FFFTP v5.8 通常 INI (`EncryptAllDetector`=`"0"`/`"1"`＋終端後乱数付き短い ASCII／日本語／固定長 32B／誤マスター拒否)、`DefaultHost` 継承 (`HostAdrs`/`UserName`/`Password`)、および Windows `LocalDir` 双方向エスケープの 4 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 396 実行ケース：3 OS Core 360 ケース ＋ Windows 36 ケース）**。

## [v1.1.13] - 2026-12-10 (P1 未復号同名別接続先へのパスワード移譲防止 + FFFTP v5.8 公式 INI 仕様完全準拠 & P2/P3 全件修正)

### Security & Critical Fixes (P1: 1件修正)
- **【P1-01】未復号ホスト取り込み時に保存済みパスワードが同名の別接続先へ引き継がれる問題を根絶 (`BookmarkManager.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - `BookmarkManager.HasSameConnectionIdentity()` を新設し、ホスト・ポート・ユーザー・暗号化方式・証明書検証条件（`AllowInvalidCert`）・SFTP/WebDAV/S3 固有設定を厳密照合。
  - 同一接続先の同名レコードのみ既存レコードごと安全保持し、接続先が異なる同名行は結合・全置換いずれの場合も既存レコードを保護したまま、取り込み側を認証情報空欄の別ブックマーク（`... (imported)`）として分離登録。

### Fixed & Improved (P2: コード修正 5 件 ＋ P3: 4 件)
- **【P2-01】FFFTP v5.8 公式暗号化項目名 (`NoEncryption` / `FTPES` / `FTPIS`) と共通ホスト設定 (`[FFFTP\Options\DefaultHost]`) 継承に対応 (`FfftpIniMigrator.cs`)**:
  - 公式項目名と `DefaultHost` 継承を優先解釈し、平文禁止（`NoEncryption=0`）の FTPS 専用設定が `Auto` に落ちないよう修正（従来の `Use*` キーとも後方互換）。
- **【P2-02】公式グループフラグ (`0x8000`) と `\HH` 2 桁 16 進バイトエスケープ展開を実装 (`FfftpIniMigrator.cs`)**:
  - 公式 `Set` キーは `0x8000`（深さ `0x7FFF`）、旧 `Level` キーは `0x80`（深さ `0x7F`）で形式別判定。
  - INI の `Version`（`>= 1980` は UTF-8、`< 1980` は Shift_JIS CP932）に従って `\HH` バイト列を一括復元（Shift_JIS の ASCII 第 2 バイト混在 `\8AJ\94\AD` やエスケープ済み `LocalDir` にも対応し、通常 Windows パスは非破壊）。
- **【P2-03】FFFTP 出力 INI へ `EncryptAllDetector=1` および公式接続方式キー (`NoEncryption` / `FTPES` / `FTPIS` / `SFTP`) を追加 (`FfftpIniMigrator.cs`)**。
- **【P2-04】公式 `0C` ゼロパディング復号の日本語・16/32 バイト境界（NUL なし）対応とヘッダー確認情報の事前照合 (`FfftpIniMigrator.cs`)**:
  - `TryDecryptAes0CZeroPadded` を最優先化し、Unicode カテゴリ厳密検証により日本語 UTF-8/CP932 および 16/32 バイト境界パスワードを復号しつつ誤鍵を確実に拒否。`EncryptPasswordAes0C` も公式互換ゼロパディングへ統一。
  - INI ヘッダーの `0C` 暗号化確認情報（`EncryptAllDetector` 等）が存在する場合はホスト個別復号前に事前照合。
- **【P2-06】Linux バックアップ復旧時の鍵ファイル誤切替を遮断 (`PlatformServices.cs`)**:
  - `HasExistingKeyringOrLegacyEncryptedBookmarks` が `bookmarks.json` に加えて `bookmarks.json.bak` および `bookmarks.json.corrupt.*` も検査するよう修正。
- **【P3 改善 4 件】**:
  - `build.bat` / `build_installer.bat` / `build_standalone.bat` の WinGet 自動導入 ID を `Microsoft.DotNet.SDK.10` へ修正。
  - Ubuntu CI の `ja_JP.UTF-8` 診断ログを明確化し、Windows 署名検証へ任意の想定発行者チェック（`vars.WIN_SIGN_EXPECTED_SUBJECT`）を追加（`.github/workflows/build-and-release.yml`）。
  - `CHANGELOG.md` 内に混入していたリテラル NUL バイトを除去。
- **【自動回帰テスト拡充】P1-01 / P2-01 / P2-02 / P2-03 / P2-04 / P2-06 を網羅する 4 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 392 実行ケース：3 OS Core 356 ケース ＋ Windows 36 ケース）**。

## [v1.1.12] - 2026-12-10 (P1 FFFTP v5.8 公式 0C 鍵定数・格納形式修正 & P2 5件修正 + 388回帰テスト)

### Security & Critical Fixes (P1: 1件修正)
- **【P1】FFFTP v5.8 の `0C` パスワード鍵導出定数および格納形式を公式仕様へ完全一致化 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - v1.1.11 の鍵導出ソルト 2 種に含まれていた余分な空白 1 バイトずつを除去し、FFFTP 公式の 16 バイト定数（`>g^r=@N7=//z<[`:` / `VG77dO1#EyC]$|C@`）へ修正。
  - `EncryptPasswordAes0C` で終端 NUL バイト（`0x00`）を含む C 文字列バッファ形式で暗号化するよう修正し、FFFTP 公式の `0C<IV>:<Cipher>` およびコロンなし `0C<IV><Cipher>` の双方で相互読み書き可能化（旧 FTPDX SHA-256 鍵および v1.1.11 出力の後方互換も維持）。

### Fixed & Improved (P2: コード修正 5 件 ＋ ドキュメント 1 件)
- **【P2-01】FTPS 専用設定（`UseNoEncryption=0`）が `Auto` に変わる不具合を修正 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `UseNoEncryption=0` の場合は `UseFTPES=1` / `UseFTPIS=1` の組み合わせや単独指定であっても絶対に `Auto` / `PlainFtp` へ落とさず、ポート番号（`990` は `ImplicitFtps`、それ以外は `ExplicitFtps`）およびフラグに応じて FTPS 専用設定を維持。
- **【P2-02】BOM なし正常 UTF-8（「開発」→「髢狗匱」）の誤判定・グループ復元・エスケープ表記を修正 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - ファイル全体が厳密 UTF-8 として妥当な場合は CP932 との漢字数比較を行わず即座に UTF-8 確定するよう修正。
  - FFFTP 公式 INI のグループ／階層キー **`Set`**（`Set & 0x80` がグループ、`Set & 0x7F` が階層）を `Level` より優先して解析。
  - `UnescapeFfftpIniValue` を追加し、`\uHHHH`・`\UHHHHHHHH`・`\xHHHH`・`\xHH`・`\OOO`・`\\`・`\"` を安全展開（Windows `LocalDir` の通常パスは非破壊）。
- **【P2-03】FFFTP 公式 INI 出力形式へ準拠 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - `[FFFTP\Options]` に **`SetNum=<件数>`**、各ホストに **`Set=0`** および **`Password=`** を出力し、FFFTP 本体がそのままホスト一覧として読み込める形式へ統一。
- **【P2-04】未復号ホスト取り込み時の既存ブックマークパスワード保護 (`BookmarkManager.cs`, `MainForm.cs`, `MainWindow.cs`, `LocalizationManager.cs`, `lang/*.json`)**:
  - Windows / Avalonia 双方で保存前に未復号ホスト一覧を示して続行可否を確認し、`BookmarkManager.ImportAtomic` で同名既存ブックマークの保存済み `EncryptedPassword` を空欄で上書きせず自動保護。
- **【P2-05】保護付き GitHub `release` 環境の必須承認者・`v*` タグ限定ルール設定手順を明記 (`docs/04_BUILD_AND_RELEASE_GUIDE.md`, `docs/en/04_BUILD_AND_RELEASE_GUIDE.md`)**。
- **【P2-06】Linux で `secret-tool` 導入済みかつ Secret Service 未稼働時の初回保存フォールバックを実装 (`PlatformServices.cs`)**:
  - `KeyringLookupStatus.ServiceUnavailable` を新設し、D-Bus / `org.freedesktop.secrets` 未提供状態と既存鍵ロック中（`ErrorOrLocked`）を厳密分離。`.master.meta` 未作成かつ既存 Secret Service / 旧 v1 暗号化ブックマークがない初回保存のみ `0600` 鍵ファイルへ安全フォールバック（保存先パスも明示）。既存 Secret Service 利用環境・ロック時は引き続きフェイルクローズを維持。
- **【自動回帰テスト拡充】P1 / P2-01 / P2-02 / P2-03 / P2-04 / P2-06 を網羅する 5 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 388 実行ケース：3 OS Core 352 ケース ＋ Windows 36 ケース）**。

## [v1.1.11] - 2026-12-10 (FFFTP v5.8 INI 移行不具合修正: 日本語ホスト名文字化け解消 & 0C/0A パスワード完全復号対応)

### Fixed (実機検証で検出された FFFTP INI 移行不具合 2 件を修正)
- **【修正1】FFFTP v5.8 の UTF-8 INI 読み込み時にホスト設定名の日本語が文字化けする不具合を解消 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - BOM なし INI ファイル全体の一括厳密 UTF-8 判定を廃止し、**行単位の UTF-8 / Shift_JIS (CP932) ハイブリッド判別＋日本語妥当性スコアリング** へ刷新。別セクションや旧版引き継ぎ項目に非 UTF-8 バイトが混在していても、UTF-8 の日本語ホスト名が CP932 へ誤フォールバックして文字化けしないよう修正。
  - BOM なし UTF-16 LE / BE 検出、`CodePagesEncodingProvider` 自動登録、引用符付きキー名（`"HostName"` 等）にも対応。
- **【修正2】FFFTP v5.8 の `PassWord=0C...` 暗号化パスワードが読み込まれない不具合を解消 (`src/FTPDX.Core/FfftpIniMigrator.cs`)**:
  - FFFTP Ver.1.98b〜v5.8 公式の `0C` AES-256-CBC 鍵導出（マスターパスワード＋2 種固有ソルトの SHA-1 連結先頭 32 バイトを 4 バイト単位でエンディアン反転）および復号後の先頭 NUL（`\0`）終端抽出を実装（既定 `DefaultPassword` およびユーザー指定マスターパスワード双方に対応）。
  - 既存の FTPDX v0.9〜v1.1.10 エクスポート済み `0C`（SHA-256 鍵）との後方互換も維持しつつ、`ExportToIni` の `0C` 暗号化出力も FFFTP 公式互換鍵へ統一。
  - あわせて FFFTP 従来形式（`0A` 独自ビット回転エンコード）の正規復号も実装。
- **【自動回帰テスト拡充】FFFTP v5.8 `0C` ゴールデンベクタ復号＆後方互換、混在 UTF-8 INI の日本語ホスト名保持、純 Shift_JIS・BOM なし UTF-16LE、エクスポート往復、および `0A` 公式形式復号の 5 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 383 実行ケース：3 OS Core 347 ケース ＋ Windows 36 ケース）**。

## [v1.1.10] - 2026-12-10 (P2 全5件修正: WebDAV/S3 リダイレクト制限・保護付き release 環境分離・macOS 公証事前検証・atomic push & libsecret-tools 依存)

### Fixed & Improved (P2: 5件すべて修正)
- **【P2-01】WebDAV・Amazon S3 の別ホストへの自動リダイレクト追従を禁止 (`src/FTPDX.Core/RemoteStorageClients.cs`)**:
  - `WebDavRemoteStorageClient` および `S3RemoteStorageClient` の `SocketsHttpHandler` で `AllowAutoRedirect = false` を明示設定し、アップロード内容や S3 セッショントークン（`x-amz-security-token`）・Basic 認証ヘッダーが利用者の指定外ホストへ転送される経路を遮断。
  - `HttpRedirectSecurityHelper` を新設し、WebDAV のコレクション末尾スラッシュ再要求（`PROPFIND`）に限ってスキーム・ホスト・ポート一致（およびユーザー情報非含有）を厳格照合。それ以外の全 `3xx` リダイレクト（WebDAV / S3 双方）は `RemoteProtocolRejectionException` で安全拒否。
- **【P2-02】本番署名ジョブを保護付き GitHub Environment (`release`) へ分離し通常 CI・フォーク PR を保護 (`.github/workflows/build-and-release.yml`)**:
  - 通常の `main` / PR / フォーク PR 向け非署名ビルド（`build` / `build-macos`）から本番署名 Secrets・Azure OIDC ログイン・`REQUIRE_PRODUCTION_SIGNING` 判定を完全分離。
  - 本番署名ジョブ（`build-windows-release` / `build-macos-release`）を `v*` タグプッシュおよび手動 `workflow_dispatch`（`enable_signing=true` 指定時）に限定し、保護付き GitHub Environment `release` に紐付け。
- **【P2-03】macOS 署名・公証の部分設定による未公証 DMG 公開を事前ブロック (`.github/workflows/build-and-release.yml`)**:
  - `build-macos-release` でビルド・DMG 生成を開始する前に Apple 署名＆公証用 Secrets 全 6 項目を全一致チェックし、証明書のみ等の部分設定時は DMG 生成前に即座に失敗停止するよう修正。
- **【P2-04】公開スクリプト (`push_to_github.bat`) のタグ事前検証と `--atomic` 一括プッシュ化 (`push_to_github.bat`)**:
  - `main` をプッシュする前にリモート・ローカル双方のタグ整合性を確認し、衝突時は `main` を一切変更せず停止。整合確認後は `git push --atomic -u origin main "refs/tags/%VERSION_TAG%"` でブランチとタグを一括更新。
- **【P2-05】Linux `.deb` へ `libsecret-tools` 依存を追加し、鍵ファイル保存時の保存先パスを明示 (`build-and-release.yml` / `PlatformServices.cs` / `MainWindow.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - `.deb` の `Depends` に `libsecret-tools`（および `Recommends: gnome-keyring | kwalletmanager`）を追加し、CI で導入後の `command -v secret-tool` を検証。
  - `ISecretProtector.GetCredentialStorageStatus()` を新設し、ローカル鍵ファイル（`.master.key`）フォールバック使用時は起動ログおよびブックマーク保存時に正確な鍵ファイル保存先パスを明示通知。
- **【自動回帰テスト拡充】`HttpRedirectSecurityHelper`、WebDAV／S3 の別ホスト `307`/`301` リダイレクト遮断（実デュアルソケット検証）、および鍵ファイル保存先明示の 4 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 378 実行ケース：3 OS Core 342 ケース ＋ Windows 36 ケース）**。

## [v1.1.9] - 2026-12-10 (GitHub リポジトリトップ README・同梱マニュアル最新化 & コード署名審査中案内反映リリース)

### Documentation & Release Packaging
- **GitHub リポジトリトップ（`README.md` / `README.en.md`）および配布同梱マニュアル（`README.txt` / `README.en.txt`）を最新仕様へ全面更新**:
  - ページ最上部に **コード署名証明書（Windows: Azure Artifact Signing / macOS: Apple Developer ID・公証）審査中のご案内** と、`SHA256SUMS.txt` ハッシュ照合・初回起動時の安全な確認手順を明記。
  - 最新の全機能（3 OS 対応・5 プロトコル FTP/FTPS/SFTP/WebDAV/Amazon S3・サーバー側旧ファイル自動退避＆復旧ジャーナル・OS ネイティブ暗号化鍵管理・全 8 配布アセット・374 自動回帰テスト）へ情報を刷新。
- **ワンクリック公開対応（`push_to_github.bat` → `v1.1.9`）**: 既に `v1.1.8` タグが公開済みの場合でもタグ衝突なしでそのまま `main` 反映と新リリース生成が行えるようバージョンを `v1.1.9` へ更新。
- **アプリ本体ソースコード・Azure Artifact Signing OIDC ワークフロー・全 374 自動回帰テストは v1.1.8 から無劣化維持**。

## [v1.1.8] - 2026-12-10 (Windows: Azure Artifact Signing OIDC 自動署名・RFC 3161 タイムスタンプ検証対応)

### Added & Improved (CI/CD 署名パイプライン対応)
- **Windows リリースジョブへ Azure Artifact Signing（OIDC）自動署名を統合 (`.github/workflows/build-and-release.yml`)**:
  - `build` ジョブへ最小権限の `id-token: write` を付与し、Secrets（`AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`）と Variables（`AZURE_SIGNING_ENDPOINT`, `AZURE_SIGNING_ACCOUNT`, `AZURE_SIGNING_PROFILE`）が揃った場合に `azure/login@v3`（Node 24 対応）＋ `azure/artifact-signing-action@v2` で自動署名を実行（部分設定ミスは即時エラー検知、後方互換として PFX フォールバックも維持）。
  - 署名順序を厳密化し、ポータブル版 `FTPDX.exe` 2 本を署名してから ZIP・Setup ペイロードへ格納し、続いて `FTPDX-Setup-win-x64-light.exe` / `FTPDX-Setup-win-x64-standalone.exe` の 2 本を署名。
  - 短命証明書（3 日間有効）に必須の RFC 3161 タイムスタンプ（`http://timestamp.acs.microsoft.com` / `SHA256`）を付与し、最終検証ステップで全 4 配布物（Setup EXE 2 点＋両 ZIP 内の `FTPDX.exe` 2 点）の `Get-AuthenticodeSignature`（`Status == Valid` および `TimeStamperCertificate != null`）を自動検証。
  - Azure Artifact Signing ツール互換性のため、Azure 署名有効時のみ `.NET 8` ランタイムを先行導入したうえで `.NET 10 LTS` SDK を既定としてビルド・テストを実行。
- **ビルド・リリースガイド（日英）へ Azure Artifact Signing（OIDC）設定手順を追記 (`docs/04_BUILD_AND_RELEASE_GUIDE.md` / `docs/en/04_BUILD_AND_RELEASE_GUIDE.md`)**。
- **GitHub リポジトリトップ（`README.md` / `README.en.md`）および同梱マニュアル（`README.txt` / `README.en.txt`）を最新機能仕様（3 OS・5 プロトコル・サーバー側旧ファイル退避＆復旧ジャーナル・OS ネイティブ鍵管理・374 自動テスト）へ全面刷新し、コード署名証明書審査中のご案内を追記**。
- **アプリ本体ソースコード・全 374 自動回帰テストは v1.1.7 から無劣化維持**。

## [v1.1.7] - 2026-12-10 (P2 旧版移行直後のロック混在ブックマーク再保存修正 & 374回帰テスト)

### Fixed & Improved (P2: 修正対応)
- **【P2-01】Linux 旧版移行環境（`.master.meta` 未作成・別キーリング項目ロック混在時）でのブックマーク再保存失敗を解消 (`src/FTPDX.Core/BookmarkManager.cs`, `src/FTPDX.Core/Platform/PlatformServices.cs`, `src/FTPDX.Desktop/MainWindow.cs`)**:
  - `BookmarkManager.ResolveEncryptedSecretForSave` を新設し、ブックマーク選択時の復号済みパスワード／S3 トークンと元暗号文を `MainWindow` で保持。認証情報を変更せずに再保存する場合は不要な再暗号化・キーリング再検索を行わず、元の暗号文をそのまま引き継ぐよう改善。
  - `UnixAesGcmSecretProtector` で `TryUnprotect`（旧形式 `enc:v1:aesgcm:` および現行 `enc:v2:` 双方）の AES-GCM 認証付き復号に成功した既存鍵を検証済み鍵として記録。`.master.meta` 未作成の移行時に別項目ロックで全件検索が `ErrorOrLocked` となっても、検証済み既存鍵がキーリングに現存することを `LookupKeyringKeyDetailed(verifiedKeyId)` で再確認できた場合のみ新規鍵を生成せずその既存鍵を再利用・`.master.meta` 確定する構造へ改善（未検証の新規環境で新規鍵を生成しないフェイルクローズ保護は完全維持）。
- **【CI 強化】Ubuntu 日本語ロケール検証で `language-pack-ja-base` と `LANGUAGE=ja_JP:ja` を明示設定し、GNU `stat` の翻訳環境での動作検証精度を向上 (`.github/workflows/build-and-release.yml`)**。
- **【自動回帰テスト拡充】未変更認証情報の元暗号文引き継ぎ検証、および旧形式 `v1` 復号→別項目ロック混在での再保存＆再起動移行検証の 2 件の `[Fact]` を追加（計 374 実行ケース：3 OS Core 338 ケース ＋ Windows 36 ケース）**。

## [v1.1.6] - 2026-12-10 (P1 日本語ロケール Linux 鍵保存回帰修正・P2 ロック項目混在復号/テスト隔離修正 & 372回帰テスト)

### Security & Critical Fixes (P1: 1件修正)
- **【P1】日本語等の非英語ロケール有効な Linux で認証情報を保存できない回帰を解消 (`src/FTPDX.Core/Platform/PlatformServices.cs`)**:
  - GNU `stat` の翻訳される `%F`（日本語環境では `ディレクトリ`）への依存を完全廃止し、ロケール非依存の数値 `st_mode`（Linux: `stat -c "%u:%f"` 16進、macOS: `stat -f "%u:%p"` 8進）から `S_IFMT == S_IFDIR (0x4000)` および権限ビットを判定する `TryParseStatNumericOutput` を実装（さらに `stat` 実行時は `LC_ALL=C` / `LANG=C` も強制設定）。
  - `ubuntu-latest` CI で `language-pack-ja` ＋ `ja_JP.UTF-8` ロケールを有効化し、`LANG=ja_JP.UTF-8 LC_ALL=ja_JP.UTF-8` 下で初回保存・再起動復号・旧版移行を実テスト検証。

### Fixed & Improved (P2: 修正対応)
- **【P2-01】別項目がロック中の Linux Secret Service でも取得済みの旧鍵・対象鍵で復号できるよう改善 (`src/FTPDX.Core/Platform/PlatformServices.cs`)**:
  - `LookupLinuxSecretServiceDetailed(preferredKeyId)` および `EnumerateAllExistingKeyringKeys()`（`enc:v1` 旧形式復号）で、`secret-tool search --all` の stderr に別項目の読み取りエラーが出ていても stdout 側で取得できた鍵を先に検査・採用するよう修正（鍵 ID 一致または AES-GCM 認証タグで検証）。
  - 一方、新規鍵作成前の状態確認（`preferredKeyId == null`）は引き続きフェイルクローズを維持し、ストア状態が確定できない状況での新規鍵作成を阻止。
- **【P2-02】実 Secret Service 結合テストが通常ログインセッションの実ユーザー鍵を削除できないよう二重隔離 (`src/FTPDX.Core/Platform/PlatformServices.cs` / `PlatformServicesTests.cs` / `.github/workflows/build-and-release.yml`)**:
  - `UnixAesGcmSecretProtector.LinuxSecretToolAppAttributeOverrideForTest` を追加し、結合テストでは実運用の `application=ftpdx` ではなくテスト専用属性（`ftpdx-ci-test-<guid>`）のみを使用。
  - さらに `IsIsolatedRealSecretServiceTestEnvironment` により、`FTPDX_ISOLATED_TEST_DBUS=1`・`DBUS_SESSION_BUS_ADDRESS`・実ホーム外の一時 `XDG_DATA_HOME` / `XDG_STATE_HOME`・非本番属性のすべてを確認できない場合は削除・保存前に即座に停止。
- **【P2-03】署名有効時の最終配布物（ZIP 内 `FTPDX.exe`・Setup EXE・DMG マウント内 `FTPDX.app`）への直接署名検証を CI へ強化 (`.github/workflows/build-and-release.yml`)**。
- **【自動回帰テスト拡充】ロケール非依存 `stat` 数値モード検証、別項目ロック混在時の復号成功＆新規鍵作成フェイルクローズ検証、結合テスト隔離ガード検証の 3 件の `[Fact]` を追加（計 372 実行ケース：3 OS Core 336 ケース ＋ Windows 36 ケース）**。

## [v1.1.5] - 2026-12-10 (P1 Linux `secret-tool` stderr 回帰修正・実 Secret Service CI テスト・P2 修正 & 369回帰テスト)

### Security & Critical Fixes (P1: 1件修正)
- **【P1】Linux `secret-tool search --all` の正常な属性出力（stderr）をエラーと誤判定する回帰を解消 (`src/FTPDX.Core/Platform/PlatformServices.cs`)**:
  - `libsecret` (`secret-tool search --all`) が正常終了時も項目の `attribute.* = ...` を標準エラー出力（stderr）へ書き出す実仕様に対応し、`HasRealSecretToolStdErr` で通常の属性行と実際の D-Bus / キーリングエラーを厳密分離。
  - `ParseSecretToolSearchEntries` で stdout の `[path]` / `secret` / `created` と stderr の `attribute.key_id` を統合解析し、新規ユーザーの初回鍵保存・保存直後の再取得確認・旧形式（`enc:v1:aesgcm:`）復号のすべてが正常動作するよう修正。
  - **実 Secret Service 結合テストの CI 追加 (`.github/workflows/build-and-release.yml` / `PlatformServicesTests.cs`)**: `ubuntu-latest` CI 上で `dbus-run-session` ＋ `gnome-keyring-daemon --replace --unlock --components=secrets` を起動し、実 `secret-tool` を使った初回保存・再起動復号・旧版無タグ鍵からの移行および新旧鍵共存テストを自動実行。

### Fixed & Improved (P2: 修正対応)
- **【P2-01】旧鍵と新鍵が共存する環境での復号取り逃しと作成日時パース不具合を解消 (`src/FTPDX.Core/Platform/PlatformServices.cs`)**:
  - `LookupLinuxSecretServiceDetailed(preferredKeyId)` で `key_id` 付き直接照会が未ヒット時は `search --all` で全項目を列挙し、各項目の `secret` から算出した鍵 ID を個別に全件照合（新鍵が先に返る環境でも旧鍵を確実取得）。`EnumerateExistingCandidateKeysForLegacyV1` も全アンロック済み鍵を列挙。
  - `TryParseSecretToolTimestampTicks` により、`libsecret` が返す日時文字列（`yyyy-MM-dd HH:mm:ss` / ISO-8601）および Unix 秒整数の双方を UTC ticks へ正しく変換して最古項目を選別。
- **【P2-02】Linux ユーザー共通キーリングロックの共有 `/tmp` 依存を完全廃止し、所有者 UID・非リンク・`0700` 権限を厳格検証 (`src/FTPDX.Core/Platform/PlatformServices.cs`)**:
  - `ResolveUserGlobalKeyringLockDirectory` から `Path.GetTempPath()` への退避を完全削除。`XDG_RUNTIME_DIR` は非シンボリックリンク・現在 UID 所有・`0700` 権限を検証できた場合のみ使用し、利用不可時はユーザー専用ホーム配下（`$XDG_STATE_HOME/ftpdx/keyring-locks` または `~/.local/state/ftpdx/keyring-locks`、macOS は `~/Library/Application Support/FTPDX/.keyring-locks`）を使用。
  - `EnsureUserPrivateLockDirectoryStrict` により、作成・利用前に `lstat` (`stat`) で所有者 UID (`getuid()`)・非リンク・`0700` 権限を厳格検証し、不一致・設定失敗時は即座に `UnauthorizedAccessException` で安全停止。
- **【自動回帰テスト拡充】`secret-tool` stderr 属性行／実エラー分離、旧鍵＋新鍵共存と ISO 日時選別、ユーザー専用ロックディレクトリ検証（`/tmp` 非使用・他ユーザー UID 拒否）、実 `gnome-keyring-daemon` E2E テストの 4 件の `[Fact]` を追加（計 369 実行ケース：3 OS Core 333 ケース ＋ Windows 36 ケース）**。

## [v1.1.4] - 2026-12-10 (P1 Linux Secret Service 非破壊鍵保存・P2 全4件修正 & 365回帰テスト)

### Security & Critical Fixes (P1: 1件修正)
- **【P1】Linux Secret Service での初回鍵保存競合による既存鍵上書きを根絶 (`src/FTPDX.Core/Platform/PlatformServices.cs`)**:
  - 同一ユーザー内の異なる設定ディレクトリ間でも OS キーリング初期化を直列化するユーザー共通排他ロック（`UserGlobalKeyringLockName` -> `keyDir` ロックの固定順）を導入。
  - Linux `secret-tool store` の登録属性へ一意の `key_id`（`application=ftpdx, purpose=masterkey, key_id=<keyId8>`）を必ず付与する非破壊方式へ変更し、旧版（`key_id` なし）や他プロセス並行登録の既存項目を上書き置換しない構造へ刷新。
  - 保存直後に Secret Service を再照会（`search --all` ＋ `lookup`）して正規の保存済み鍵（旧版項目優先 → 作成時刻最古 → `key_id` 辞書順最小）を再取得・検証してから `.master.meta` を確定。`TryResolveExistingKeyForSource` も指定 `key_id` で直接照会し、競合発生時も双方の暗号文が復号可能であることを保証。

### Fixed & Improved (P2: 4件対応)
- **【P2-01】再試行 (`RetryFailedItemsAsync`) での大小文字アップロード衝突ブロックを追加 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - 名前衝突で止めたファイルが再試行からそのまま送信・バックアップされないよう、バックアップおよび送信処理に入る前に `SeparateCaseOnlyUploadCollisions` を適用（厳密区別の Amazon S3 は除外）。
- **【P2-02】macOS / Linux の接続操作で初回一覧取得完了まで排他を維持し、全入口を共通状態判定へ統一 (`src/FTPDX.Desktop/MainWindow.cs` / `FtpTransferEngine.cs`)**:
  - `ConnectAsync` で初回 `LoadRemoteDirectoryAsync(..., allowDuringInitialConnect: true)` が完了するまで `_isConnecting` を維持し、単調増加 ID (`_connectOpSeq`) により古い `finally` が後続接続のフラグを誤解除しないよう保護。
  - `TransferSessionGuard.CanStartRemoteOperation` / `CanStartRemoteTransferOrMutation()` を新設し、接続中・切断中・転送中・変更中・復旧中の全入口（ボタン・メニュー・ドラッグ＆ドロップ）を統一ガード。
- **【P2-03】正式配布コード署名・macOS 公証パイプラインの検証強化と README・ガイド整備 (`.github/workflows/build-and-release.yml` / `README*.md` / `docs/04_BUILD_AND_RELEASE_GUIDE*.md`)**:
  - 署名済み macOS ビルドへの `spctl --assess`・DMG `codesign --verify` 検証と、未署名タグ実行時の明示警告を追加。README の macOS 導入手順を署名・公証済み版の標準インストール手順へ更新し、ビルドガイドへ GitHub Secrets・`REQUIRE_PRODUCTION_SIGNING=true` 設定手順を明記。
- **【P2-04】Windows ダウンロード要件・バッジ・CONTRIBUTING を `.NET 10 LTS` (`10.0.15` 以降) へ完全統一 (`README*.md` / `README*.txt` / `CONTRIBUTING*.md` / `docs/04_BUILD_AND_RELEASE_GUIDE*.md`)**:
  - 日英 README の `.NET 8` バッジおよびリンク、`CONTRIBUTING*.md` の `.NET 8 SDK` を `.NET 10 LTS` へ修正し、Windows 軽量版の最小要件（**`.NET 10 Desktop Runtime 10.0.15` 以降**）を明記。
- **【自動回帰テスト拡充】Linux Secret Service の lookup-to-store 競合・旧版鍵保護・異設定ディレクトリ間ユーザー共通ロック、`RetryFailedItemsAsync` の大小文字衝突実ソケット検証、`TransferSessionGuard.CanStartRemoteOperation` の 4 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 365 実行ケース：3 OS Core 329 ケース ＋ Windows 36 ケース）**。

## [v1.1.3] - 2026-12-09 (P1 全2件 + P2 全9件修正・旧版鍵移行保護・Avalonia 11.3.23 脆弱性解消 & 最新 .NET 10 パッチ検証)

### Security & Critical Fixes (P1: 2件全件修正)
- **【P1-01】macOS / Linux 旧版移行時の認証鍵上書きリスクを根絶 (`src/FTPDX.Core/Platform/PlatformServices.cs`)**:
  - キーリング照会を 4 状態（`Found` / `NotFound` / `NotInstalled` / `ErrorOrLocked`）へ厳密分離。macOS は `ErrSecItemNotFound (-25300)` のみ不存在と判定し、Linux は `secret-tool lookup` に加え `secret-tool search --all` でロック中エントリの存在有無を検証。
  - `.master.meta` 破損・読み取り不能時およびキーリングのロック／一時障害時は「不存在」と扱わず即座に安全停止（フェイルクローズ）し、既存鍵の上書きを完全に禁止。
  - macOS の `ErrSecDuplicateItem (-25299)` や Linux の競合時は既存項目を上書き更新せず、既存鍵を再取得して採用するよう変更。
- **【P1-02】完全ソース ZIP と GitHub リリースタグの完全一致保証 (`installer/SetupForm.cs` / `.github/workflows/build-and-release.yml`)**:
  - Windows インストーラーの .NET 10 `WFO1000` 対策（`[DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]` 14 箇所）および `$LASTEXITCODE` チェックを単一の最新ソースツリーへ完全統合。

### Fixed & Improved (P2: 9件全件修正)
- **【P2-01】`Tmds.DBus.Protocol` の高重大度脆弱性 (`NU1903` / CVE-2026-39959) を解消**: Avalonia UI を `11.1.3` → **`11.3.23`**（`Tmds.DBus.Protocol >= 0.21.3` 採用）へ更新し、全 4 本体 `.csproj` へ `NuGetAudit=true`・`NuGetAuditLevel=high`・`WarningsAsErrors` (`NU1903;NU1904`) を設定して高重大度以上の警告残存時はビルド・公開を自動停止。
- **【P2-02】自己完結型配布物の .NET 10 最新パッチ同梱を強制・検証**: `<TargetLatestRuntimePatch>true</TargetLatestRuntimePatch>` を設定し、CI で SDK の最新 `Microsoft.NETCore.App` 10.0.x パッチを検出して `-p:RuntimeFrameworkVersion` 指定＋`FTPDX.deps.json` 内バンドルバージョンを自動検証。
- **【P2-03】ブックマーク保存時の暗号化例外漏洩を防止 (`MainWindow.cs`)**: パスワードおよび S3 セッショントークンの暗号化を `SaveCurrentBookmarkAsync` の `try/catch` 内へ移動し、キーリングロック時も既存データを保護してエラー表示。
- **【P2-04】大小文字のみ異なるローカルファイルの送信先衝突を検出・安全ブロック (`FtpTransferEngine.cs`)**: `CaptureLocalSelectionTargets` を大小文字区別対応へ統一し、`SeparateCaseOnlyUploadCollisions` により WebDAV / FTP / FTPS / SFTP 等での同一バッチ内衝突（`/dir/App.js` vs `/dir/app.js`）をプレビュー・通常送信・準備済み実行の全経路で事前ブロック（厳密区別の Amazon S3 は除外）。
- **【P2-05】macOS / Linux メニューからの接続・切断重複実行を排他化 (`MainWindow.cs`)**: `_isDisconnecting` フラグと `ConnectAsync` / `DisconnectAsync` 入口での厳格排他ガードを追加し、ツールバー・通常メニュー・macOS `NativeMenu` の有効状態を同期。
- **【P2-06】Linux `.deb` 実行時依存関係 (`ICU` / `OpenSSL` / `zlib` / `ca-certificates` / `X11` / `fontconfig`) の明示と CI クリーン導入・`ldd` 厳格検証を追加**。
- **【P2-07】macOS .NET 10 JIT Entitlements (`packaging/macos/entitlements.plist`) 追加・`--deep` 非使用の内側からの正規署名手順へ刷新・`REQUIRE_PRODUCTION_SIGNING` ゲート＆Windows `Get-AuthenticodeSignature` 検証を追加**。
- **【P2-08】大量ダウンロードの探索段階 (`ScanRecursiveAsync` / `DownloadFilteredAsync` / `BuildDownloadPreviewAsync` / `RetryFailedItemsAsync`) から計画単位の `DirectoryEntryLookupCache` を共有し、ファイルごとの反復列挙を解消（コミット直前の実ディスク確認は維持）**。
- **【P2-09】`packaging/macos/Info.plist` の最小対応 OS を `14.0`（macOS 14 Sonoma 以降）へ更新し、全 `docs/`・`README*` のランタイム表記を `.NET 10 LTS` へ統一**。
- **【自動回帰テスト拡充】旧版鍵移行（ロック・破損メタ・重複競合）、大小文字アップロード衝突、探索＋衝突解決共有キャッシュの 5 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 361 実行ケース：3 OS Core 325 ケース ＋ Windows 36 ケース）**。

## [v1.1.2] - 2026-12-09 (P1 全3件 + P2 全14件対応・.NET 10 LTS 移行 & 3 OS 本番品質仕上げ)

### Security & Critical Fixes (P1: 3件全件修正)
- **【P1-01】macOS / Linux で確認したアップロード先と実送信先がずれる不具合・プレビュー実行時のセッション照合漏れを解消 (`src/FTPDX.Desktop/MainWindow.cs` / `src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - Windows 版の `_remoteLoadedSessionId` / `_remoteLoadedPath` / `IsRemoteViewBoundToActiveSession()` / `InvalidateRemoteView()` を Avalonia 版へ完全移植し、一覧取得中・接続中は送信操作を無効化。
  - 確認ダイアログ・プレビュー作成前にセッション ID と確定済みリモートパスを固定し、実行直前に `TransferSessionGuard.CanProceedWithConfirmedTarget` で一致を厳密検証（不一致時は安全中止）。
- **【P1-02】macOS / Linux でアップロード前バックアップ ON かつ保存先空欄時に上書きまで進行する不具合を解消 (`src/FTPDX.Desktop/MainWindow.cs` / `src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `UploadBackupConfigValidator.TryValidate` と `TryPrepareUploadBackupConfigAsync` を導入し、通常アップロード・プレビュー実行・再試行の全 3 経路で空欄・不正パス・リパースポイントを確実に停止。
- **【P1-03】macOS / Linux の認証情報復号不能（鍵ソース切替・並行初回生成レース・失敗時消失リスク）を根本解決 (`src/FTPDX.Core/Platform/PlatformServices.cs` / `BookmarkManager.cs` / `MainWindow.cs`)**:
  - 暗号文へ鍵ソースと鍵 ID を結び付ける `enc:v2:<source>:<keyId8>:<base64>` 形式を導入（旧 `enc:v1:aesgcm:` 後方互換維持）。
  - 初回鍵生成・保存を `PlatformServices.CrossProcessLock` でプロセス間直列化し、`.master.meta` へ利用ソースを固定して無言の鍵切替を禁止。
  - `ISecretProtector.TryUnprotect` / `BookmarkManager.TryUnprotect` を追加し、復号失敗時は既存暗号文を消去せず保護したまま利用者へ明示通知。

### Fixed & Improved (P2: 14件全件対応 & Node 24 CI 対応)
- **【P2-01】.NET 10 LTS へ完全移行**: サポート終了した .NET 8 から全 6 プロジェクト（`net10.0` / `net10.0-windows`）・`build*.bat`・CI (`dotnet-version: '10.0.x'`) を .NET 10 LTS へ移行。
- **【P2-02】大文字・小文字が異なるローカルファイル (`App.js` vs `app.js`) の無言除外を解消**: `FtpTransferEngine.DeduplicateLocalSelectionTargets` により区別ファイルシステムでは `StringComparer.Ordinal` で両方保持（D&D・プレビュー・通常アップロード全 3 経路）。
- **【P2-03】macOS / Linux でブックマーク保存済みの初期リモートフォルダ (`InitialRemoteDir`) を接続直後に復元**。
- **【P2-04】再試行 (`RetryFailedAsync`) でもサーバー側旧ファイル退避のセキュリティ確認を必須化**。
- **【P2-05】macOS / Linux コマンドメニューへ「アップロード時に上書き確認する (`menu.cmd.confirm_overwrite`)」チェック切替を追加**。
- **【P2-06】FFFTP INI 取り込みのマスターパスワード再入力キャンセル時に、取り込み中止か未復号続行かを明示確認**。
- **【P2-07】外部鍵保管ツール実行 (`TryRunCommandBounded`) の stdout/stderr 読み取りを含む全体を単一タイムアウト期限で制限**。
- **【P2-08】macOS Keychain 読み書きを `Security.framework` ネイティブ API (`SecKeychainFindGenericPassword` / `SecKeychainAddGenericPassword`) の直接 P/Invoke へ移行し、子プロセス起動引数への鍵露出を根絶**。
- **【P2-09 / P2-10】左右ペインの排他チェック選択を移植し、一括全選択を `_suppressItemCheckEvents` で $O(N)$ 化**。
- **【P2-11】大量ダウンロードの計画段階へ `DirectoryEntryLookupCache` を導入し、同一親フォルダの重複列挙を解消（コミット時の実ディスクライブ確認は維持）**。
- **【P2-12】リモート削除・改名・フォルダ作成・復旧操作の実行中にウィンドウを閉じられないよう終了ガードを移植**。
- **【P2-13】Linux `.deb` パッケージへ `Depends: libc6, libgcc-s1, libstdc++6, libfontconfig1, libx11-6, libice6, libsm6` を明示宣言し、CI で `ldd` 検証を追加**。
- **【P2-14 / CI】GitHub Secrets 設定時に自動有効化される macOS Developer ID 署名＆公証 (`codesign` / `notarytool`)・Windows Authenticode 署名 (`signtool`) を CI へ組み込み、全 Action を Node 24 対応版（`checkout@v6` / `setup-dotnet@v5` / `upload-artifact@v6` / `download-artifact@v7` / `action-gh-release@v3`）へ更新**。
- **【自動回帰テスト拡充】優先 3 テストを含む 6 件の `[Fact]` テストを `PlatformServicesTests.cs` へ追加（計 356 実行ケース：3 OS Core 320 ケース ＋ Windows 36 ケース）**。

## [v1.1.1] - 2026-12-09 (クロスプラットフォーム徹底監査修正 & Step 3 パリティ完成版)

### Critical Cross-Platform Fixes (Linux / macOS 実機・CI 障害の事前根絶)
- **【P1】Linux 大文字小文字区別ファイルシステム (`ext4` 等) での通常ファイル vs フォルダの大文字小文字衝突検知を修正 (`src/FTPDX.Core/FtpTransferEngine.cs`)**:
  - `HasDirConflict` / `HasLocalDirConflict` で `ownershipIndex.Entries.ContainsKey(normTestDir)` と `MatchCasing.CaseInsensitive` ファイル確認を追加し、`HasConflictAt` で `ownershipIndex.HasDifferentRemoteDirOwner(normKey, "")` と大文字小文字無視の既存フォルダ確認を追加。`/App`（ファイル）と `/app/index.php`（フォルダ）のクロスセッション衝突を Windows・macOS・Linux すべてで一貫分離。
- **【P2】Unix 排他ロックファイルの `.locks/` サブディレクトリ隔離とパス正規化 (`src/FTPDX.Core/Platform/PlatformServices.cs`)**:
  - `UnixFileCrossProcessLock.ResolveLockFilePath` が常に `<dir>/.locks/` 配下のフルパスを使用するよう修正し、データディレクトリ直下への `.lock` 混在と相対パス表記揺れによるスロット不一致を防止。
- **【P2】macOS / Linux でスペースを含むフォルダパスをファイルマネージャで開けない不具合を修正 (`src/FTPDX.Desktop/MainWindow.cs`)**:
  - `OpenInOsFileManager` を `ProcessStartInfo.ArgumentList.Add(path)` へ変更し、`~/Library/Application Support/FTPDX` 等のスペース含有パスを安全に開けるよう修正。
- **【P2】Avalonia `ListBox` チェックボックス双方向バインディング修正 ＆ SFTP TOFU デッドロック防止 (`src/FTPDX.Desktop/MainWindow.cs`)**:
  - `CheckBox` を `[!ToggleButton.IsCheckedProperty] = new Binding(..., BindingMode.TwoWay)` へ変更し、全選択や仮想化再利用時のチェック表示ズレを解消。SFTP ホスト鍵確認コールバックにも `Dispatcher.UIThread.CheckAccess()` ガードを追加。

### Added (Windows 版との細部パリティ完成 & ドキュメント・CI 強化)
- **Avalonia UI (`src/FTPDX.Desktop`) へ残余の Windows パリティ機能をすべて実装**:
  - パスワード表示／隠す切替ボタン、ローカル／リモート両ペインの全選択ボタン＆カラムクリック昇順・降順ソート、バックアップ先フォルダを開く／サーバーのごみ箱フォルダを開くボタン、自動起動メニューの ON/OFF チェック（`✓`）表示を追加。
  - 消失後に再出現した種類不明ローカルターゲットの確認ダイアログ（`DesktopDialogs.ConfirmResolvedUnknownTargetsAsync`）を `UploadPathsAsync` / `RetryFailedItemsAsync` へ接続。
  - FFFTP INI インポートで既定鍵復号に失敗した場合のカスタムマスターパスワード再入力ループを実装。
- **パッケージング検証・導入ガイド・回帰テスト拡充（計 350 実行ケース）**:
  - `packaging/linux/ftpdx.desktop` へアイコン指定を追加、CI へ `.dmg` / `.deb` / `.tar.gz` の成果物検証を追加、`README.md` / `README.en.md` へ macOS・Linux 導入ガイド（Gatekeeper 回避手順含む）を追記。
  - `PlatformServicesTests.cs` に 2 件の `[Fact]` テスト（`.locks/` 隔離検証、Linux 大文字小文字区別環境でのファイル vs フォルダ衝突分離）を追加（3 OS Core 314 ケース ＋ Windows 36 ケース＝計 350 ケース）。

## [v1.1.0] - 2026-12-09 (Step 2: macOS / Linux 向け Avalonia UI 11 デスクトップ版 & 3 OS フル配布ビルド)

### Added (macOS / Linux Avalonia UI Desktop Client — Windows WinForms 版は 100% 無劣化維持)
- **macOS / Linux 向けクロスプラットフォーム デスクトップ UI `src/FTPDX.Desktop` (Avalonia UI 11.1.3 / MIT) を実装**:
  - `src/FTPDX.Core/ThemePalette.cs` により、Windows WinForms 版と同一のライト／ダーク配色（HEX 定義）およびサイズ書式を共通化。
  - `MainWindow.cs`: メニューバー（macOS はグローバル `NativeMenu` 統合＋`Cmd+B` ショートカット対応）、ブックマーク前方一致検索、全 8 プロトコル（FTP/FTPS/SFTP/WebDAV/Amazon S3）切替、2 ペインファイル操作、Finder／Linux ファイルマネージャ連携、ドラッグ＆ドロップ（左ペイン：フォルダ指定／右ペイン：即時アップロード）、並列転送進捗・リアルタイムログ・失敗再試行（`DL-UNSUP` 除外対応）、JA/EN 動的言語切替＋外部 JSON 言語追加、OS 別スタートアップ自動起動を実装。
  - `DesktopDialogs.cs`: 接続詳細設定（SFTP 秘密鍵 / WebDAV ベースパス / S3 バケット・リージョン・Path-Style）、SFTP ホスト鍵初回信頼確認（TOFU）＆SSH 鍵管理、転送プレビュー（上位階層＋ファイル詳細）、アップロード上書き確認、サーバー側旧ファイル自動保存設定（セキュリティ確認連動）、復旧保留の確認・解決（候補検証・ローカル退避・復元・個別削除・ロック解除）、FFFTP 互換 INI インポート／エクスポートの全主要ダイアログを完備。
- **3 OS フルパッケージング ＆ GitHub Actions 自動リリース拡張 (`.github/workflows/build-and-release.yml`)**:
  - **Windows（現行 WinForms＋インストーラー維持）**: `FTPDX-win-x64-light.zip` / `FTPDX-win-x64-standalone.zip` / `FTPDX-Setup-win-x64-light.exe` / `FTPDX-Setup-win-x64-standalone.exe`
  - **macOS（新規・Avalonia UI 自己完結型）**: `packaging/macos/Info.plist` による `.app` バンドル生成＋`FTPDX-macos-arm64.dmg`（Apple Silicon）・`FTPDX-macos-x64.dmg`（Intel）
  - **Linux（新規・Avalonia UI 自己完結型）**: `packaging/linux/ftpdx.desktop` 同梱の `FTPDX-linux-x64.deb`（Debian/Ubuntu）・`FTPDX-linux-x64.tar.gz`（ポータブル）
  - タグプッシュ時の GitHub Release へ全 8 アセット＋`SHA256SUMS.txt` を自動公開。`THIRD_PARTY_NOTICES.md` に Avalonia UI 11.1.3（MIT）を追記。
- **【自動回帰テスト拡充】`tests/FTPDX.Core.Tests/PlatformServicesTests.cs` に 4 件の `[Fact]` テストを追加（計 348 実行ケース：3 OS マトリクス Core 312 ケース ＋ Windows 36 ケース）**。

## [v1.0.0] - 2026-12-09 (Step 1: クロスプラットフォーム `FTPDX.Core` 分離 & 3 OS 並列 CI 対応)

### Architecture & Cross-Platform Foundation (Step 1)
- **OS 非依存コアライブラリ `src/FTPDX.Core` (`net8.0`) を分離し、Windows WinForms 版の機能を 100% 無劣化維持**:
  - 転送エンジン・マルチプロトコル（FTP/FTPS/SFTP/WebDAV/Amazon S3）・復旧ジャーナル・ダウンロード所有権マップ・ブックマーク・FFFTP INI 移行・設定・多言語・ログサニタイザを `FTPDX.Core` (`net8.0`) へ分離し、既存 Windows 版（`FTPDX.csproj` / `net8.0-windows`）およびインストーラー（`FTPDX.Setup.csproj`）は `FTPDX.Core` を参照する構成へ移行。`FTPDX.sln` を追加。
- **5 つのプラットフォーム固有依存を `PlatformServices` (`src/FTPDX.Core/Platform/PlatformServices.cs`) へ抽象化**:
  1. **`IAppDataPathProvider`**: Windows (`%APPDATA%\FTPDX`)・macOS (`~/Library/Application Support/FTPDX`)・Linux (`$XDG_CONFIG_HOME/ftpdx` / `~/.config/ftpdx`) の各 OS 標準保存先へ自動切替し、Unix 環境ではディレクトリ `0700`・機密ファイル `0600` 権限を自動適用。
  2. **`ICrossProcessLock`**: Windows は従来の `Local\FTPDX.*` 名前付き `Mutex` を完全維持し、macOS / Linux は同一スレッド再入対応 `Monitor`＋OS カーネル管理の排他ファイルロック（`FileStream` + `FileShare.None` / `flock`）へ切替。
  3. **`ISecretProtector`**: Windows は従来の DPAPI（既存 `bookmarks.json` 100% 互換）を維持し、macOS（Keychain）および Linux（`libsecret` / Secret Service＋PBKDF2 マスターパスワード対応＋`0600` 鍵ファイルフォールバック）は単一 256-bit マスター鍵＋`AesGcm`（`enc:v1:aesgcm:...`）で保護。
  4. **`IPlatformPathService`**: 全 OS 共通のポータブル禁止文字サニタイズ（`GetPortableInvalidFileNameChars`）、実ボリュームの大文字小文字区別判定（`IsDirectoryCaseSensitive`）、および macOS SIP 保護システムシンボリックリンク（`/var`, `/tmp`, `/etc` -> `private/*`）のみを明示許可しつつユーザー作成リンクを厳格遮断する `IsAllowedOsSystemSymlink` を実装。
  5. **`IStartupManager`**: Windows は `WindowsStartupProvider.cs`（`[ModuleInitializer]`）で従来の `HKCU\...\Run` レジストリ自動起動を維持し、macOS は `~/Library/LaunchAgents/jp.ftpdx.desktop.plist`、Linux は `~/.config/autostart/ftpdx.desktop` を管理。
- **GitHub Actions 3 OS マトリクス CI ＆ テストプロジェクト分離（計 344 実行ケース）**:
  - `tests/FTPDX.Core.Tests`（`net8.0`：コア 207 メソッド／306 ケース ＋ 新規 `PlatformServicesTests` 8 件＝計 314 ケース）を **`windows-latest` / `macos-latest` / `ubuntu-latest` の 3 OS マトリクス** で自動実行。
  - `tests/FTPDX.Tests`（`net8.0-windows`：`InstallerEngine` 28 件 ＋ Windows DPAPI / スタートアップ結合テスト 2 件＝計 30 ケース）を `windows-latest` で実行し、全 4 種の Windows 配布アセット生成・自動リリースを継続維持。

## [v0.9.9] - 2026-12-09

### Fixed & Improved (P2: 1件修正 ＋ xUnit 回帰テスト 334 ケースへ拡充)
- **【P2-01】HTTP 応答本文の文字コード変換を UTF-8 固定から BOM・`Content-Type` `charset` 準拠の自動判定へ修正 (`RemoteStorageClients.cs`)**:
  - `HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync` に `DecodeBufferedHttpBodyString` を導入し、既存のアイドルタイムアウト・64 KB 上限・ユーザーキャンセル制御をそのまま維持しつつ、UTF-8・UTF-8 BOM 付き・UTF-16 LE・UTF-16 BE・UTF-32 および各種 `charset`（`ISO-8859-1` / `Shift_JIS` 等）の HTTP 応答を正確に文字列変換するよう修正。
  - BOM バイト列をデコード前に除去するため、WebDAV（RFC 4918）で UTF-16 や BOM 付き XML を返すサーバーに対しても `XDocument.Parse` がエラーなく解析可能。
- **【自動回帰テスト拡充】UTF-8 / UTF-8 BOM / UTF-16 LE / UTF-16 BE / ISO-8859-1 の網羅検証テストおよび実ローカル HTTP WebDAV サーバーでの UTF-16 LE/BE `PROPFIND` 結合テストの 2 件を追加（`[Fact]` 223 件 ＋ `[Theory]` 12 メソッド・計 334 実行ケース）**。

## [v0.9.8] - 2026-12-09

### Fixed & Improved (P2: 1件修正 — HTTP 通信全体のタイムアウト・キャンセル管理を完全統一 ＋ xUnit 回帰テスト 332 ケースへ拡充)
- **【P2-01】WebDAV・Amazon S3 の固定 30 分アップロード制限を撤廃し、全 HTTP 通信のタイムアウトとユーザーキャンセル判定を一元化 (`RemoteStorageClients.cs` / `FtpTransferEngine.cs`)**:
  - `WebDavRemoteStorageClient` および `S3RemoteStorageClient` の `HttpClient.Timeout` を `Timeout.InfiniteTimeSpan` へ変更し、すべてのタイムアウト制御を `HttpStreamTransferHelper` へ統合。
  - `HttpStreamTransferHelper.SendUploadWithIdleTimeoutAsync` と `ProgressStreamContent` の送信チャンク連動タイマー（既定 60 秒アイドル送信タイムアウト＋送信完了後の応答待機 120 秒タイムアウト）を実装。正常にデータ送信が続いている限り 30 分を超える大容量アップロードも中断せず継続可能とし、送信停止や応答待機停止時は `IOException`（`InnerException: TimeoutException`）へ変換して自動再接続・再試行へ移行。
  - 一覧取得（`PROPFIND` / `ListBuckets` / `ListObjectsV2`）・存在確認（`HeadObject` / `PROPFIND Depth: 0`）・フォルダ作成・削除・移動／コピー（`CopyObject` はサーバー側コピー向け 5 分タイムアウト）のすべての HTTP リクエストを `SendRequestWithTimeoutAsync` ＋ `ReadStringWithIdleReadTimeoutAsync` へ統一し、タイムアウトとユーザーキャンセルを全経路で厳密分離。
  - 多層防御として `FtpTransferEngine.ExecuteWithRetryAsync` および `ScanRecursiveAsync` でも `catch (OperationCanceledException) when (ct.IsCancellationRequested)` へ厳密化し、ユーザー自身のキャンセル以外のキャンセル例外でワーカーが誤終了しないよう保護。
- **【自動回帰テスト拡充】ローカル `TcpListener` HTTP サーバーを用いたアップロード応答停止リトライ（WebDAV / S3）、アイドル時間超過の長尺アップロード継続＋ユーザーキャンセル区別、`PROPFIND` タイムアウト再試行の実ソケット結合テスト 4 件を追加（`[Fact]` 221 件 ＋ `[Theory]` 12 メソッド・計 332 実行ケース）**。

## [v0.9.7] - 2026-12-09

### Fixed & Improved (P2: 1件修正 ＋ xUnit 回帰テスト 328 ケースへ拡充)
- **【P2-01】Amazon S3 の共通エラー応答処理 (`ThrowIfS3ErrorAsync`) へアイドル読み取りタイムアウト・最大読み取り上限・ユーザーキャンセル伝播を適用 (`RemoteStorageClients.cs`)**:
  - `HttpStreamTransferHelper.ReadBoundedStringWithIdleReadTimeoutAsync`（既定 60 秒アイドルタイムアウト・64 KB 上限）を追加し、`S3RemoteStorageClient.ThrowIfS3ErrorAsync` のエラー XML 本文読み取りへ適用。
  - `HttpCompletionOption.ResponseHeadersRead` を使用するダウンロード・アップロード・削除・フォルダ作成で、503 等の一時エラー後にエラー XML 送信途中で通信停止してもハングせず、タイムアウト後に HTTP ステータスコードへ基づいて自動再接続・再試行（5xx）または安全停止（401 / 403 / 4xx）へ確実に移行。
  - エラー応答読み取り中にユーザー自身がキャンセルした場合は `OperationCanceledException` を握りつぶさずそのまま伝播させ、キャンセルがサーバーエラーとして誤再試行される経路を完全に遮断。
- **【自動回帰テスト拡充】ローカル `TcpListener` HTTP サーバーを用いた S3 エラー応答の実ソケット結合テスト 3 件を `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` へ追加（`[Fact]` 217 件 ＋ `[Theory]` 12 メソッド・計 328 実行ケース）**。

## [v0.9.6] - 2026-12-09

### Fixed & Improved (P2: 1件修正 ＋ xUnit 回帰テスト 325 ケースへ拡充)
- **【P2-01】WebDAV・Amazon S3 ダウンロード中の無通信（通信停止）に対するアイドル読み取りタイムアウトを追加 (`RemoteStorageClients.cs`)**:
  - `HttpStreamTransferHelper`（既定アイドルタイムアウト 60 秒）を新設し、`WebDavRemoteStorageClient.DownloadFileAsync` と `S3RemoteStorageClient.DownloadFileAsync` の応答ヘッダー待機・本文ストリーム読み取りの双方へ適用。
  - `HttpCompletionOption.ResponseHeadersRead` 使用時に本文受信が途中停止しても永久ハングせず、`OperationCanceledException` ではなく `IOException`（`InnerException: TimeoutException`）を送出することで、ユーザー自身のキャンセルと厳密区別しながら既存の自動再接続・再試行経路（`ExecuteWithRetryAsync`）へ安全に移行。
  - 正常にデータを受信し続けている間は毎回タイマーを更新するため、大容量ファイルの長時間転送は時間上限なく継続可能（ローカルディスク書き込み中はタイマーを一時停止し誤発火を防止）。
- **【自動回帰テスト拡充】ローカル `TcpListener` HTTP サーバーを用いた実ソケット結合テスト 3 件を `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` へ追加（`[Fact]` 214 件 ＋ `[Theory]` 12 メソッド・計 325 実行ケース）**。

## [v0.9.5] - 2026-12-09

### Fixed & Improved (P2: 2件全件修正 ＋ xUnit 回帰テスト 322 ケースへ拡充)
- **【P2-01】WebDAV のフォルダ一覧取得 (`Depth: 1` PROPFIND) で対象フォルダ自体のエラー応答を空フォルダと誤認しないよう厳格検証 (`RemoteStorageClients.cs`)**:
  - `ParsePropfindListingDetailedXml` で対象フォルダ自身の `<d:response>` を除外する前にステータスおよび `collection` 種別を必ず検証するよう修正。
  - HTTP 207 Multi-Status 内に含まれる対象フォルダ自身の `401` / `403` / `404` / `423` 等のエラーや自己応答欠落・種別未確認を探索エラーとして送出し、アクセス不能フォルダを空フォルダとして無言スキップする問題を解消。
- **【P2-02】フォルダ抽出フィルタ有効時に、WebDAV の種類不明項目（フォルダの可能性あり）が失敗集計から漏れないよう 3 値分類へ拡張 (`RemoteStorageClients.cs` / `FtpTransferEngine.cs`)**:
  - `UnsupportedRemoteEntry` に `bool IsTypeUnknown = false` を追加し、「通常ファイル確定」「フォルダ確定 (`IsDirectoryPrefix`)」「ファイル／フォルダ種類不明 (`IsTypeUnknown`)」の 3 種類を厳密区別。
  - `WebDavRemoteStorageClient.ParsePropfindListingDetailedXml` で末尾 `/` なしの 403/423 エラー項目および `resourcetype` 欠落項目へ `IsTypeUnknown: true` を付与し、`RecordUnsupportedListingEntriesAsScanErrors` がフォルダ抽出フィルタ有効・対象フォルダ外でも種類不明項目を探索不可エラーとして確実に集計するよう修正（既存の S3 フィルタ動作は完全維持）。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` に 4 件の `[Fact]` テストを追加（`[Fact]` 211 件 ＋ `[Theory]` 12 メソッド・計 322 実行ケース）**。

## [v0.9.4] - 2026-12-09

### Fixed & Improved (P2: 3件全件修正 ＋ xUnit 回帰テスト 318 ケースへ拡充)
- **【P2-01】S3 の未対応キーを再試行対象から分離し、別フォルダへの誤再探索を防止 ＋ 全バケット一覧でのバケット情報保持 (`FtpTransferEngine.cs` / `RemoteStorageClients.cs` / `MainForm.cs`)**:
  - 専用の失敗種別 `TransferJobKind.UnsupportedRemoteEntry` と `PartitionRetryItemsWithUnsupported` を導入し、未対応キー（例：`/data//`）が再試行時に `DirectoryScan` として `/data` へ正規化・誤再探索される不具合を完全に遮断（失敗タブでは `DL-UNSUP` として区別表示し、未対応項目のみの場合は再試行ボタンを無効化）。
  - 全バケット一覧モード（`S3Bucket` 未指定）では `ParseListObjectsV2XmlDetailed` で未対応キーにバケット名プレフィックス（例：`prod/data//`）を保持し、バケット識別情報の欠落を防止。
- **【P2-02】WebDAV の一括一覧取得（`Depth: 1`）で属性取得失敗（403 等）や種別不明（`resourcetype` 欠落）の子リソースを無言除外せず警告・失敗集計へ計上 (`RemoteStorageClients.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - `WebDavRemoteStorageClient` へ `LastListingUnsupportedEntries` と `ParsePropfindListingDetailedXml` を実装し、リソース自体の 404 を除く属性取得失敗および種別不明の子リソースを S3 と共通の未対応項目警告・失敗集計経路へ統合。
- **【P2-03】実データを持つ末尾スラッシュ付き S3 オブジェクト（例：`data/archive/`・50 KB）を無言除外せず未対応項目として明示通知・失敗集計 (`RemoteStorageClients.cs`)**:
  - `ParseListObjectsV2XmlDetailed` で `key.EndsWith('/')` 判定の前に `<Size>` を解析し、0 バイトの通常フォルダマーカーと実データ（`Size > 0`）を持つオブジェクトを厳密に区別。データ付き末尾スラッシュオブジェクトはサイズ明記のうえ未対応項目として警告・失敗計上。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` に 5 件の `[Fact]` テストを追加（`[Fact]` 207 件 ＋ `[Theory]` 12 メソッド・計 318 実行ケース）**。

## [v0.9.3] - 2026-12-09

### Security & Critical Fixes (P1: 1件)
- **【P1-01】v0.9.0 からアップデートした際に既存の S3 / WebDAV 復旧ジャーナルおよびダウンロード所有権マップを認識できない不具合を解消 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - `TryParseLegacyV090MultiProtocolResourceKey` および `MigrateLegacyV090MultiProtocolEntryInPlace` を実装し、v0.9.0 が保存した旧形式の S3（5フィールド：バケット名込み）および WebDAV（4フィールド：ベースパス込み）の `ResourceKey` を検出。
  - 既存の SHA-256 改ざん検証および世代番号逆行チェックを通過した後にのみ、バケット名・ベースパスを全パス項目（`RemotePath` / `SecondaryRemotePath` / `TempRemotePath` / `OldRemotePath` / `StagedCurrentMainRemotePath` / `StagedCurrentMainHistory`）へ展開し、クロスプロセス Mutex 内で安全に新形式へ移行保存（冪等・無損失）。
  - あわせて `DownloadPathOwnershipMap.TryMigrateLegacyV090MultiProtocolSourceKey` を実装し、v0.9.0 でダウンロードした S3 / WebDAV の所有権記録（`download_path_map.json` / WAL）も改ざん・ハッシュ連鎖検証後に自動移行することで、アップデート後の再ダウンロードでのフォルダ再利用・同一サイズスキップを継続維持。

### Fixed & Improved (P2: 2件 ＋ xUnit 回帰テスト 310 ケースへ拡充)
- **【P2-02】WebDAV `PROPFIND` の属性 404 (`propstat`) をファイル自体の不存在 (`NotFound`) と誤認しないよう修正 (`RemoteStorageClients.cs`)**:
  - `WebDavPropfindItem` にリソース自体の `<d:status>404</d:status>` のみを表す `IsResourceNotFound` を分離し、`ClassifySinglePropfindFileExistence` / `ClassifySinglePropfindDirectoryExistence` により属性欠落の `<d:propstat>404</d:propstat>` を安全側（`Unknown`）として厳密判定。
- **【P2-03】S3 の未対応オブジェクトキー（連続スラッシュ `//` や `.` / `..`）を無言除外せず警告・失敗集計・削除前事前検証へ対応 (`RemoteStorageClients.cs` / `FtpTransferEngine.cs` / `MainForm.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - `UnsupportedRemoteEntry` と `ParseListObjectsV2XmlDetailed` を導入し、一覧取得時に除外した未対応キーと理由をログおよびステータスバーへ明示通知。
  - 一括ダウンロード／プレビュー（`ScanRecursiveAsync`）では `RecordUnsupportedListingEntriesAsScanErrors` により未取得の未対応キーを `scanErrors`（失敗件数・一覧）へ確実に計上し、取得漏れの見落としを防止。
  - フォルダ一括削除（`DeleteDirectoryAsync`）でも改名処理と同様に、1 件も削除する前に `ValidateS3KeysForBatchDelete` で配下の全キーを事前検証するよう統一。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` に 7 件の `[Fact]` テストを追加（`[Fact]` 202 件 ＋ `[Theory]` 12 メソッド・計 313 実行ケース）**。

## [v0.9.2] - 2026-12-09

### Security & Critical Fixes (P1: 2件)
- **【P1-01】S3（バケット指定）および WebDAV（ベースパス指定）のダウンロード所有権・同一サイズスキップ・フォルダ再利用の不整合を完全解消 (`FtpTransferEngine.cs`)**:
  - `IsSameSizeLocalFile` / `ShouldSkipSameSizeDownloadLiveVerified` / `ShouldSkipSameSizeDownloadWithLiveRemoteSizeAsync` / `CaptureInitialDownloadStartState` / `DeduplicateAndResolveDownloadCollisions` へ正規パス照合を導入し、`CommitDownloadedFileAtomically` と 100% 同一の正規パス（`/prod/...`・`/dav/...`）で比較するよう統一。
  - `ResolveDownloadLocalPathWithOwnershipMap` および `RemoteDirectoryLocalPathMapper`（`remoteDirPrefixBase`）で、正規リモートパスの先頭プレフィックス分（S3 バケット／WebDAV ベースパス）をオフセット整列させ、再ダウンロード時に既存フォルダが別名フォルダ（`_<hash>`）へ誤分離される不具合と同一サイズスキップ無効化を解消。
- **【P1-02】S3 最終切替時のコピー済み・TEMP 削除失敗とサーバー側旧ファイル自動保存の併用時、および S3 `DirectSwapPending` クラッシュ時の自動復旧を安全化 (`FtpTransferEngine.cs`)**:
  - 最終切替でコピー検証完了後に TEMP 削除のみ失敗した場合、ジャーナル状態を `TempPendingCleanup` ではなく `Swapped` のまま保持することで、サーバー側アーカイブ（`.bak` / ごみ箱）が残存していても次回自動復旧が `ManualReviewRequired` へ誤昇格せずアーカイブ保護＋残留 TEMP 清掃を完了できるよう修正。
  - `RecoverSinglePendingUploadCoreAsync` で S3 の `DirectSwapPending` 中断時に `MAIN` と `TEMP` が双方残存している場合は「未切替」と断定せず `ManualReviewRequired` へ保護。

### Fixed & Improved (P2: 3件 ＋ xUnit 回帰テスト 306 ケースへ拡充)
- **【P2-03】退避先確保後の直前再確認でサイズ取得不能 (`-1`) 時の厳格存在確認を追加 (`FtpTransferEngine.cs`)**: `postReserveOrig == -1` の場合も `CheckMainExistsAsync` で `NotFound` / `DirectoryConflict` / `Unknown` を検証するよう初回確認と基準を統一。
- **【P2-04】WebDAV `PROPFIND` の大文字小文字区別環境における自己応答誤認防止＆ディレクトリ末尾 `/` リダイレクト安全追従 (`RemoteStorageClients.cs`)**: `ParsePropfindDetailedXml` で厳密大文字小文字一致（`Ordinal`）を優先し、`PropfindSingleDetailedAsync` で `301`/`302`/`307`/`308` リダイレクト時に `PROPFIND Depth: 0` のまま末尾 `/` 付きで安全再試行。
- **【P2-05】S3 仮想フォルダ改名時の移動先衝突二重ガードおよび配下未対応キー (`//`) の事前検証 (`RemoteStorageClients.cs`)**: フォルダ改名コピー開始前に移動先プレフィックス衝突を `409` で拒否し、移動元配下に未対応キーが含まれる場合も `400` で安全停止。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` に 5 件の `[Fact]` テストを追加（`[Fact]` 195 件 ＋ `[Theory]` 12 メソッド・計 306 実行ケース）**。

## [v0.9.1] - 2026-12-09

### Security & Critical Fixes (P1: 2件全件修正)
- **【P1-01】Amazon S3 で仮想フォルダ改名時に同名単一オブジェクトを誤移動する不具合を解消 (`RemoteStorageClients.cs` / `FtpTransferEngine.cs`)**:
  - `IRemoteStorageClient.RenameAsync` に `bool? isDirectory = null` を追加し、`MainForm` の選択種別を `S3RemoteStorageClient.RenameAsync` まで一貫伝達。
  - `isDirectory == true` 時はプレフィックス配下のみ、`false` 時は単一オブジェクトのみを対象とし、`null` かつ同名オブジェクトと仮想フォルダが共存する場合は `409` で安全停止する `ResolveS3RenameTargetIsDirectory` を実装。
- **【P1-02】同一 S3 オブジェクト・WebDAV ファイルに対する復旧・排他・所有権管理を接続方式横断で統一 (`FtpTransferEngine.cs` / `MainForm.cs`)**:
  - 接続設定識別子（`BuildSiteKey`：バケット指定・ベースパスを区別）と実リソースサーバー識別子（`BuildResourceKey`：S3 バケット非依存・WebDAV ベースパス非依存）を分離し、`ToCanonicalRemotePath` / `TryToVirtualRemotePath` により実体パス（例：`/prod/app/config.json`・`/dav/app/config.php`）ベースで復旧ジャーナル・排他制御・ダウンロード所有権・サーバーごみ箱確認を統一管理。

### Fixed & Improved (P2: 7件全件修正 ＋ xUnit 回帰テスト 301 ケースへ拡充)
- **【P2-03】S3 コピー成功・削除失敗時の状態管理と CopyObject XML/ETag/サイズ厳格検証 (`RemoteStorageClients.cs` / `FtpTransferEngine.cs`)**: `ParseCopyObjectResultXml`（構造化 XML 検証）・ETag/サイズ照合・`RemoteRenameCopySucceededDeleteFailedException` を導入し、コピー検証済み・削除失敗を「未切替」と誤認せず `TempPendingCleanup`（退避時は `CommitStateUnknown`）で安全保護。S3 の `VerifyDirectSwapOutcomeAsync` も `TEMP` 残存時に安全側へ倒すよう修正。
- **【P2-04】WebDAV 207 Multi-Status の部分失敗検出と PROPFIND 属性の厳格判定 (`RemoteStorageClients.cs`)**: `ValidateMultiStatusMutationResponse` により DELETE / MOVE の 207 応答内 403 / 423 Locked 等の個別失敗を確実にエラー化。`ParsePropfindDetailedXml` で非 200 `propstat` のフォールバック採用および `resourcetype` / `getcontentlength` 欠落時の 0 バイト通常ファイル誤認を廃止。
- **【P2-05】SSH ホスト鍵ストア破損時の安全停止と並行初回登録の上書き防止 (`RemoteStorageClients.cs`)**: `SftpKnownHostsStore.LoadStrictUnlocked` でファイル不存在と読み込み失敗・JSON 破損を分離し、`TryTrustIfUnchanged` により同一 Mutex 内で既存鍵を再確認して並行登録時の無条件上書きを禁止。
- **【P2-06】WebDAV の Digest 認証成功後に Basic 認証を先行送信しないよう修正 (`RemoteStorageClients.cs`)**: `ShouldEnablePreemptiveBasicAuth` を導入し、`401 Unauthorized` で Basic のみが提示された場合以外に Basic 先行送信を有効化しないよう修正。
- **【P2-07】FFFTP 互換 INI エクスポートを FTP / FTPS に限定し除外ブックマークを明示案内 (`FfftpIniMigrator.cs` / `MainForm.cs` / `LocalizationManager.cs` / `lang/*.json`)**: `IniExportResult` を導入して SFTP / WebDAV / Amazon S3 ブックマークの誤変換出力を防止し、除外件数・名称および `bookmarks.json` 移行案内を表示。
- **【P2-08】S3 オブジェクトキーの連続スラッシュ (`//`) や `.` / `..` に対する厳格検証 (`RemoteStorageClients.cs`)**: `ValidateS3ObjectKeySupported` で未対応キーの無言変換を禁止し、`ParseListObjectsV2Xml` で `TrimEnd('/')` を廃止して末尾 1 文字の `/` のみ除去。
- **【P2-09】サーバー側退避先確保・予約後の旧ファイルサイズ直前再確認＆再バックアップ (`FtpTransferEngine.cs`)**: `ExecuteSafeUploadCoreAsync` で `ResolveUniqueRemoteArchiveDestinationAsync` 完了後に `GetVerifiedRemoteSizeAsync` を再確認し、変更検知時は再バックアップおよび `journal.OriginalSize` 更新を実施。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` に 9 件の `[Fact]` テストを追加（`[Fact]` 190 件 ＋ `[Theory]` 12 メソッド・計 301 実行ケース）**。

## [v0.9.0] - 2026-12-09

### Added (新機能: SFTP (SSH) / WebDAV (HTTPS・HTTP) / Amazon S3 (S3互換含む) 接続に全面対応)
- **【マルチプロトコル抽象化】`IRemoteStorageClient` を導入し、FTPDX の安全アップロード・ロールバック・サーバー側旧ファイル自動保存・PC側事前バックアップ・ダウンロード所有権マップを全 8 接続方式で共通利用可能に (`RemoteStorageClients.cs` / `FtpTransferEngine.cs`)**:
  - **SFTP (SSH)**（`SSH.NET 2026.0.1` / MIT ライセンス）: パスワード認証・Keyboard-Interactive 認証・秘密鍵認証（パスフレーズ対応）、64KB チャンク進捗通知付き並列転送に対応。さらに `SftpKnownHostsStore` による **SSH ホスト鍵 SHA-256 フィンガープリント確認（TOFU）＆鍵変更時の MITM 遮断**、および「接続 → SSH ホスト鍵の管理...」ダイアログを実装。
  - **WebDAV (HTTPS / HTTP)**（.NET 8 標準 `HttpClient` + XML パーサーによる外部依存ゼロ実装）: Basic / Digest 認証、`PROPFIND` / `MKCOL` / `GET` / `PUT` / `MOVE` / `DELETE` / `OPTIONS`、Nextcloud / ownCloud 等向けのベースパス指定に対応。
  - **Amazon S3 / S3 互換ストレージ**（.NET 8 標準 `HttpClient` + AWS Signature Version 4 署名による外部依存ゼロ実装）: AWS S3 に加え Cloudflare R2 / MinIO / Wasabi / さくらのオブジェクトストレージ等に対応。バケット指定・全バケット一覧の両対応、Virtual-Hosted / Path-Style 自動切替＆強制指定、STS 一時セッショントークン（DPAPI 暗号化保存）、`ListObjectsV2` ページング・`CopyObject` 安全リネーム・SHA-256 署名付きストリーミング転送を実装。
- **【使いやすい UI/UX とブックマーク連携】(`MainForm.cs` / `BookmarkManager.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - 接続方式プルダウンからプロトコルを選ぶと、デフォルトポート（21 / 990 / 22 / 443 / 80）および入力ラベル・プレースホルダー（例：S3 選択時は「エンドポイント / Access Key / Secret Key」）を自動切替。
  - FTP / FTPS 選択時は従来どおりスッキリ表示を維持し、SFTP / WebDAV / Amazon S3 選択時のみ接続バー直下に専用オプションバーを自動展開。
  - ブックマーク（`bookmarks.json`）へ各プロトコル設定（SFTP 秘密鍵パス・WebDAV ベースパス・S3 バケット／リージョン／Path-Style／HTTP／DPAPI 暗号化セッショントークン）を保存・復元（既存ブックマークと完全後方互換）。
  - 接続識別キー（`BuildResourceKey` / `BuildSiteKey`）をプロトコル別（`sftp:` / `webdav:` / `s3:`）へ厳密分離し、復旧ジャーナル・ダウンロード所有権・サーバー側旧ファイル保存のセキュリティ確認をプロトコル／バケット／ベースパス単位で独立管理。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` に 10 件の `[Fact]` テストを追加（`[Fact]` 181 件 ＋ `[Theory]` 12 メソッド・計 292 実行ケース）**。

## [v0.8.2] - 2026-12-08

### Security & Critical Fixes (P1: 1件)
- **【P1-01】サーバー側退避先の「排他予約」と「復旧対象としての確定」を 2 段階分離し、予約途中の異常終了による誤復元を根絶 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - `UploadRecoveryJournal.TryReserveArchiveCandidatePathStrict`（排他予約のみを `SecondaryRemotePath` へ記録し、`OldRemotePath` と `State = TempUploaded` は未変更）、`TryCommitReservedOldRemotePathStrict`（サーバー上の不存在 `NotFound` 確認後にのみ `OldRemotePath` + `OldStagedPending` へ原子昇格）、`ClearReservedArchiveCandidatePathStrict` を導入。
  - 既存のクロスプロセス Mutex 排他制御を維持したまま、サーバー存在確認前の強制終了時にも未確認の候補パスが自動復旧で `MAIN` へ誤復元・削除される経路を完全に遮断（`UploadJournalDocument` SchemaVersion=3 維持）。

### Fixed & Improved (P2: 2件 ＋ xUnit 回帰テスト 282 ケースへ拡充)
- **【P2-02】サーバー側旧ファイル保存のセキュリティ確認結果を FTP 接続先（`ResourceKey`）・退避先パス（大文字小文字区別）単位で管理 (`AppSettings.cs` / `FtpTransferEngine.cs` / `MainForm.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - `AppSettings.AcknowledgedRemoteArchiveScopes` および `BuildRemoteArchiveAckScopeKey`（`StringComparison.Ordinal` による大文字小文字厳密比較）を導入し、接続先ホスト・ポート・アカウント・ごみ箱パス（例：`/Private` vs `/private`）ごとに確認結果を独立管理。
  - 異なる FTP サーバーや失敗転送の再試行時にも未確認サーバーへ確認結果を引き継がず、対象接続先名を明示した警告ダイアログで確実に確認。
- **【P2-03】同一バッチ内で新規作成したごみ箱フォルダの状態を共有し、2 件目以降の隠しファイル（`.htaccess` 等）の安全な退避に対応 (`FtpTransferEngine.cs`)**:
  - `RemoteArchiveBatchContext` を新設し、同一バッチ内の全ワーカー間で「このバッチが新規作成した空フォルダか、バッチ前から既存だったフォルダか」を排他共有。同一バッチ 2 件目以降の隠しファイル退避を正常化しつつ、バッチ開始前から存在していた既存ごみ箱フォルダ内の隠しファイル保護（`Unknown` 停止）は厳格維持。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` に 3 件の `[Fact]` テストを追加（`[Fact]` 171 件 ＋ `[Theory]` 12 メソッド・計 282 実行ケース）**。

## [v0.8.1] - 2026-12-08

### Security & Critical Fixes (P1: 2件全件修正)
- **【P1-01】Web公開フォルダにおけるサーバー側旧ファイル保存の機密情報漏洩リスクに対する明示警告・利用者確認を導入 (`AppSettings.cs` / `FtpTransferEngine.cs` / `MainForm.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - `RequiresRemoteArchiveSecurityConfirmation` と `EnsureRemoteArchiveSecurityAcknowledged` を追加し、アクションバー・詳細設定ダイアログ・アップロード開始時の全経路で、「同フォルダに改名 (`.bak`)」初回有効化時および「サーバーごみ箱へ移動」の未確認／変更済み退避フォルダに対して具体的なセキュリティ警告とユーザー明示確認（既定ボタン＝「いいえ」）を必須化。
  - `.bak` はアクセス制御ではないこと（Web サーバー設定により生の PHP ソースコードや DB パスワード等が配信・実行され得ること）、および FTP 上の `/` は Web 公開ルートと同一の場合があることを明記し、アップロード確認ダイアログにも注意書きを併記。
- **【P1-02】複数プロセス間でのサーバー側退避先の排他予約を既存クロスプロセス Mutex 内で一体化 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - `UploadRecoveryJournal.TryReserveOldRemotePathStrict` を新設し、既存のクロスプロセス Mutex 内で「他プロセス・他エントリとの競合確認」と「`journal.OldRemotePath` の永続予約」を原子的に実行してからサーバー存在確認を行う構成へ修正。同一 v0.8.1 の複数プロセス同時稼働時でも同一退避先への衝突・上書きを根絶。

### Fixed & Improved (P2: 2件全件修正 ＋ xUnit 回帰テスト 279 ケースへ拡充)
- **【P2-03】既存ごみ箱ディレクトリ内の隠しファイルに対する厳格判定を維持＋バッチ識別子へ固有 ID を追加 (`FtpTransferEngine.cs`)**:
  - `EnsureRemoteDirectoryAsync` の戻り値を `Task<bool>`（新規作成で空確定=`true` / 既存ディレクトリ=`false`）へ拡張し、新規作成が確定した空ディレクトリのみドットファイルの空 `LIST` を `NotFound` と受理（既存ごみ箱ディレクトリ内の隠しファイルは従来どおり厳格判定を維持し、`Unknown` 時は安全停止）。
  - `BuildRemoteArchiveBatchTag` で `yyyyMMdd_HHmmss_<6桁Hex>` の固有バッチタグを生成し、同秒開始バッチ間の衝突を軽減。
- **【P2-04】日本語等のマルチバイトファイル名を UTF-8 バイト数基準で安全に切り詰め＋切り詰め時ハッシュ付与 (`FtpTransferEngine.cs`)**:
  - `Rune` ベースの `TruncateUtf8Safe` と UTF-8 バイト数上限（240 バイト以内）に基づく `BuildBoundedBackupFileNameWithTrailingSuffix` / `BuildBoundedRemoteArchiveFileNameWithSuffix` を導入。Linux（255 バイト上限）での日本語長名ファイルの退避リネーム失敗と切り詰め衝突を同時に解消。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` に 5 件の `[Fact]` テストを追加（`[Fact]` 168 件 ＋ `[Theory]` 12 メソッド・計 279 実行ケース）**。

## [v0.8.0] - 2026-12-08

### Added (新機能: 上書き前のサーバー側旧ファイル自動保存 — FTP / FTPS 両対応)
- **【サーバー側旧ファイル自動保存】アップロード上書き前に既存ファイルをサーバー上へ自動で残せる 3 モードを搭載 (`FtpTransferEngine.cs` / `MainForm.cs` / `AppSettings.cs` / `BookmarkManager.cs`)**:
  - **残さない（`Off`・既定）**: 従来どおり安全アトミック上書きのみ実行。
  - **同フォルダに改名して残す（`RenameInPlace`）**: 既存ファイルを `<元ファイル名>.YYYYMMDD_HHMMSS.bak`（衝突時は `_2.bak` 連番、240 文字上限対応）へ改名してから新ファイルを配置。末尾 `.bak` 付与により PHP 等の意図しない Web 実行や内部一時ファイル `.ftpdxold` との衝突を防止。
  - **サーバー上の退避フォルダ／ごみ箱へ移動（`MoveToTrashDir`）**: 指定した退避フォルダ（既定 `/.ftpdx_trash`）配下にバッチ単位の日時＋元フォルダ階層（例：`/.ftpdx_trash/20261208_195730/public_html/index.php`）を自動作成して移動保存。
- **【安全設計・既存保護との完全統合】**:
  - 既存ファイルが存在しサーバー側保存が有効な場合は直接リネームを自動スキップして 2 段階退避経路へ移行し、切替失敗時はアーカイブ先から元ファイルを自動ロールバック。
  - 切替完了（`Swapped`）後の自動復旧でも `IsManagedInternalOldTempPath` により内部一時退避（`.ftpdxold`）とユーザー向けアーカイブを厳密に区別し、サーバー上のアーカイブファイルを誤削除せず保護（`UploadJournalEntry` SchemaVersion=3 を維持し後方互換）。
  - 退避フォルダパスの厳密検証（`/` 単体・`..`・`\`・制御文字の拒否）、退避フォルダ配下への循環アップロード遮断、並列ワーカー間の重複予約防止を実装。
- **【使いやすい UI/UX とサイト別設定記憶】**:
  - アクションバーに「サーバー旧版」モード選択・退避フォルダ欄・「詳細...」ボタン・ワンクリックでサーバー上の退避フォルダを開ける「ごみ箱」ボタンを追加（コマンドメニュー・ライト／ダークテーマ・JA/EN 多言語完全対応）。
  - リアルタイム保存先プレビュー・即時バリデーション・Web 公開フォルダ向け安全ヒントを備えた詳細設定ダイアログを搭載。
  - アップロード確認ダイアログに PC 側バックアップと並べてサーバー側旧ファイル保存の状態を明示表示し、アプリ全体設定（`settings.json`）およびブックマーク（`bookmarks.json`）の双方で記憶。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` に 10 件の `[Fact]` テストを追加（`[Fact]` 163 件 ＋ `[Theory]` 12 メソッド・計 274 実行ケース）**。

## [v0.7.32] - 2026-12-08

### Security & Critical Fixes (P1: 1件)
- **【P1-01】転送開始時の存在確認を単一スナップショットへ統一し、二重確認間の外部ファイル出現による永続保護漏れを解消 (`FtpTransferEngine.cs`)**:
  - `CaptureInitialDownloadStartState` を導入し、`ExecuteJobsAsync` で所有権スナップショット読込後に「初回非上書き保護フラグ（`RequireNonOverwriteAtStart`）」と「パス別開始時実在セット（`PreexistingLocalPathsPerJob`）」を単一パスで一括確定（同一の `job.LocalPath` に対する二重 `File.Exists` を廃止）。
  - `CaptureInitialPreexistingLocalPathsPerJob` も初回非上書きフラグを受け取れるよう拡張し、`CommitDownloadedFileAtomically` / `ResolveDownloadLocalPathWithOwnershipMap` の双方に `IsTrustedPreexistingAtStart` 防御ガードを導入。仮に矛盾する開始状態（`candidateExistedBeforeDownload == false` かつ `preexistingLocalPathsAtStart` に元候補含有）が渡されても安全側を優先し、`ExternalFileOwnerSentinel` を確実に WAL へ永続保存。

### Fixed & Improved (P2: 1件 ＋ xUnit 回帰テスト 264 ケースへ拡充)
- **【P2-02】ファイル名とフォルダ名の衝突（大文字小文字差異・ハッシュ変換後衝突の双方）を通常ダウンロードおよびバックアップの両経路で自動分離 (`FtpTransferEngine.cs`)**:
  - `RemoteDirectoryLocalPathMapper` に予約済みファイルパス追跡（`RegisterReservedFilePath` / `IsReservedDirectoryPath` / `IsReservedFilePath`）と `File.Exists` 検査を追加。
  - `EnsureUniqueLocalPath`・`ResolveDownloadLocalPathWithOwnershipMap`・`BuildUniqueBackupDestinationPath`・`DeduplicateAndResolveDownloadCollisions`・`BuildDownloadPreviewAsync` の全経路で、ファイル⇔フォルダの相互衝突（例：`/App` と `/app/index.php`、`/data:a` と `/data_a_4abbbad1/index.php`、および逆順・別セッション既存ファイル／フォルダ）をハッシュ付き別名へ自動分離し、転送・バックアップ失敗を防止。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を `[Fact]` 153 件 ＋ `[Theory]` 12 メソッド（計 264 実行ケース）へ拡充**（二重存在確認間レース＆矛盾状態での外部ファイル永続保護・再起動後検証テスト、およびバックアップ／通常ダウンロード双方におけるファイル⇔フォルダ衝突テストを追加）。

## [v0.7.31] - 2026-12-08

### Fixed & Improved (P2: 2件全件修正 ＋ xUnit 回帰テスト 261 ケースへ拡充)
- **【P2-01】転送開始時の保存先ごとの存在状態保持により、正常な確定済みダウンロード所有権の誤無効化を解消 (`FtpTransferEngine.cs`)**:
  - `CaptureInitialPreexistingLocalPathsPerJob` を新設し、バッチ開始時点（`ExecuteJobsAsync`）で各ダウンロードジョブの対象パス本体および同一リモートソースの確定済み保存先ごとに「転送開始時に実在していたか」をスナップショット保持。
  - `CommitDownloadedFileAtomically` / `ResolveDownloadLocalPathWithOwnershipMap` へ `preexistingLocalPathsAtStart` を受け渡し、転送開始前から存在していた正常な確定済み代替保存先は外部ファイル扱いせず正当に再利用（`allowOverwrite = true`）し、同一サイズスキップ機能と不要な別名ファイル増殖防止を両立。開始時に不存在だった保存先へ転送中に出現した外部ファイルのみ確実に `ExternalFileOwnerSentinel` で永続保護。
- **【P2-02】フォルダ階層単位のリモート⇔ローカル対応管理を導入し、異なるリモートフォルダの同一ローカルフォルダへの統合を根絶 (`FtpTransferEngine.cs`)**:
  - `RemoteDirectoryLocalPathMapper`・`BuildUniqueBackupDestinationPath`・`BuildBoundedDirectoryNameWithSuffix`・`DownloadPathOwnershipMap.TrySplitSourceKey`、および `DownloadOwnershipIndex` の O(1) 階層別フォルダ所有権インデックス（`_confirmedRemoteDirCountsByLocalDir` / `_confirmedLocalDirsByRemoteDir`）を導入。
  - バックアップ（`BackupExistingRemoteFilesBeforeUploadAsync`）・上書き直前再バックアップ（`VerifyOrRebackupBeforeOverwriteAsync`）・通常ダウンロード（`DeduplicateAndResolveDownloadCollisions` / `BuildDownloadPreviewAsync` / `ResolveDownloadLocalPathWithOwnershipMap`）の全経路で、大文字小文字差異（`/App/config.php` vs `/app/index.php`）および Windows 向けハッシュ変換衝突（`/data:a/config.php` vs `/data_a_4abbbad1/index.php`）による別フォルダ統合を同一バッチ・別セッション再起動後・ネスト階層を含め完全に分離（既存確定フォルダの再利用も維持）。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を `[Fact]` 150 件 ＋ `[Theory]` 12 メソッド（計 261 実行ケース）へ拡充**（P2-01 の転送開始時実在代替パスの保全・再利用・同一サイズスキップ維持テスト、および P2-02 のバックアップ／ダウンロード双方における大文字小文字衝突・サニタイズ変換衝突・再起動後再利用テストを追加）。

## [v0.7.30] - 2026-12-08

### Security & Critical Fixes (P1: 2件全件修正 ＋ xUnit 回帰テスト 258 ケースへ拡充)
- **【P1-01】旧版（v0.7.26 以前）と新版間の復旧ジャーナル双方向互換・相互排他を確立 (`UploadRecoveryJournal.cs`)**:
  - 永続保存用の旧版互換キー（`ResolvePersistedCompatibleResourceKey`: `host|port|user`）と、新版内部の正規化キー（`ResolveEntryResourceKey`: `Host`/`Port`/`User` 由来の `v2:...` 構造化形式）を分離。
  - `EnsureHostFieldsFromStructuredResourceKey` を導入し、ディスクへ永続保存する `UploadJournalEntry.ResourceKey` には常に旧版（v0.7.26 以前）が照合可能な形式を保存しつつ、新版内部では `Host`/`Port`/`User` から導出した衝突しない `v2:...` キーで厳密な排他・識別を実行。
  - これにより、v0.7.26 以前の旧版と v0.7.30 を同時稼働させても、同一 FTP アカウント・リモートパスに対する復旧保護と排他制御が双方向で完全に成立。
- **【P1-02】複数の代替保存先における外部ファイル保護の永続化および正常所有権の保全 (`FtpTransferEngine.cs`)**:
  - `ResolveDownloadLocalPathWithOwnershipMap` へ `detectedExternalConflictPaths` 収集引数を追加し、元の保存先候補だけでなく代替保存先（`firstAlt` / `nextAlt`）の探索中に衝突した全パス、および同一ディレクトリ内で転送中に出現した過去の確定済み保存先の古い確定済み所有権をすべて無効化して `ExternalFileOwnerSentinel`（`Confirmed = false`）を WAL へ永続保存。
  - 別のリモートファイルが保有する正常な確定済み所有権や他ディレクトリの確定済み所有権は一切無効化しないよう厳密ガードを追加（並行ダウンロード時に他サイトの所有権を上書き保護してしまう潜在経路も同時解消）。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を `[Fact]` 147 件 ＋ `[Theory]` 12 メソッド（計 258 実行ケース）へ拡充**（実際の v0.7.26 照合ロジックによる双方向互換・相互排他・`EntriesSha256` 検証テスト、3 パス同時外部ファイル出現後の複数回再起動・複数回転送・同一サイズ誤スキップ防止テスト、および他リモートファイル・他サブディレクトリの正常所有権保全テストを追加）。

## [v0.7.29] - 2026-12-08

### Security & Critical Fixes (P1: 2件全件修正)
- **【P1-01】旧版復旧ジャーナルと新形式接続識別キー（`v2:...`）の完全互換性を確保 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - `ResolveEntryResourceKey` で `Host`・`Port` が記録されているエントリは旧形式 `ResourceKey` を優先せず `BuildResourceKey` から正規キーを確定するよう変更。
  - `EntryMatchesResourceKey`（および `BuildLegacyResourceKey` / `TryDecodeStructuredResourceKey`）を導入し、`LoadForResourceStrict`・`FindBlockingEntryForResourcePath`・`RegisterNewStrict`・`TryClaimForManualResolutionStrict` の全経路で旧形式／新形式キーを相互照合（`Host` 未記録の超旧版エントリも保護）。
  - `TryParseJournalFile` 読込時に他稼働中旧版プロセスが作成した既存 `ResourceKey` を不用意に上書きしないよう保護し、旧版・新版混在時のプロセス間排他を維持。
- **【P1-02】一度保護した外部アプリ作成ファイルが次回ダウンロードや再起動後に上書き・誤スキップされないよう保護状態を永続化 (`FtpTransferEngine.cs`)**:
  - `DownloadPathOwnershipMap.ExternalFileOwnerSentinel` を導入し、ダウンロード開始時に不存在だった保存先候補へ外部ファイルが出現して別名退避した際（および `File.Move` 直前の外部レース検知時）に、元の保存先候補の古い確定済み所有権を無効化して `ExternalFileOwnerSentinel`（`Confirmed = false`）を WAL へ永続保存。
  - `IsExactTrustedOwnerMatch` と `ResolveDownloadLocalPathWithOwnershipMap` で `ExternalFileOwnerSentinel` パスに実ファイルが存在する限り衝突として別名保存へ分離し、別名ファイル削除後の 3 回目ダウンロードや再起動後でも外部ファイルの上書き・同一サイズ誤スキップを完全に防止。

### Fixed & Improved (P2: 2件全件修正 ＋ v0.7.28 インストーラー修正維持 ＋ xUnit 回帰テスト 255 ケースへ拡充)
- **【P2-03】退避直前の再バックアップで確定した最新サイズを復旧ジャーナルへ反映 (`FtpTransferEngine.cs`)**: `VerifyOrRebackupBeforeOverwriteAsync` および `SafeUploadRemoteOps.EnsureBackupMatchesSizeBeforeStagingAsync` が `(RemoteFileExistence Existence, long VerifiedSize)` を返すよう拡張し、退避直前の再バックアップ後に確定した最新サイズで `curOrig` / `journal.OriginalSize` を更新してロールバック時のサイズ照合不整合を解消。
- **【P2-04】旧ファイル退避なし（`stagedOldConfirmed == false`）の経路でも最終リネーム直前に `MAIN`・`TEMP` の安全確認を必ず実施 (`FtpTransferEngine.cs`)**: `ExecuteSafeUploadCoreAsync` で `CheckMainExistsAsync`（`NotFound` 確認）と `EnsureTempReadyBeforeSwapAsync("最終切替", allowRollbackOnFailure: stagedOldConfirmed)` を `if (stagedOldConfirmed)` の外へ移動し、途中消失等で退避をスキップした経路でも再出現ファイル上書きや破損一時ファイル切替を確実に遮断。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を `[Fact]` 144 件 ＋ `[Theory]` 12 メソッド（計 255 実行ケース）へ拡充**（既存 `DownloadOwnership_PastOwnershipWithDeletedLocalFile_NeverOverwritesNewlyCreatedExternalFile` への 3 回目ダウンロード・再起動・同一サイズスキップ検証追加に加え、旧形式復旧ジャーナル互換・旧版混在排他、再バックアップ最新サイズでのロールバック、および旧ファイル退避なし経路での `MAIN` 再出現／`TEMP` 変異テストを追加）。

## [v0.7.28] - 2026-12-08

### Fixed (GitHub Actions CI テスト修正: ロック中マニフェストに対する 3 状態判定)
- **【CI / アンインストール復旧修正】排他ロック中の `install_manifest.txt` に対して証拠メタデータ（`._ftpdx_del_*.json`）が誤削除される不具合を修正 (`installer/InstallerEngine.cs`)**:
  - `CheckManifestMentionsFtpdxExecutableState`（`Matched` / `Mismatched` / `Unreadable` の 3 状態判定）を導入。
  - `install_manifest.txt` が他プロセスによって排他ロックされ `IOException` / `UnauthorizedAccessException` で読み取れない場合（`Unreadable`）は「無関係ファイル（`false`）」と誤認せず「未清掃・要保持」として扱い、`._ftpdx_del_*.json` 証拠メタデータを確実に保持してロック解除後の再インストール復旧を保証。
  - これにより GitHub Actions で失敗していた `Installer_RecoveryCleanupWithLockedManifest_RetainsProofMetadataAndRecoversAfterUnlock` を解消（2 回連続清掃試行時のメタデータ保持検証も追加）。

## [v0.7.27] - 2026-12-08

### Security & Critical Fixes (P1: 2件全件修正)
- **【P1-01】最終存在確認および旧ファイル退避直前の再確認で `NotFound` を取得した場合も個別上書き承認を確実に無効化 (`FtpTransferEngine.cs`)**:
  - `SafeUploadRemoteOps` に `OnMainConfirmedNotFound` を追加し、`ExecuteJobsAsync` の `() => approvedForExistingOverwrite = false` と接続。
  - `RunPreSwapApprovalAndVerifyMainAsync` の最終存在確認（`liveMainEx == NotFound`）および退避直前再確認（`recheckMain == NotFound`）で `NotFound` を検出した瞬間に個別承認を解除し、直接リネーム失敗後の退避方式切替時に新しく出現したファイルへ古い承認が流用される経路を根絶。
- **【P1-02】旧ファイル退避直前に取得したリモートサイズをバックアップスナップショットと照合し、不一致時は再バックアップを実行 (`FtpTransferEngine.cs`)**:
  - `DoesBackupSnapshotMatchLiveSize` と `SafeUploadRemoteOps.EnsureBackupMatchesSizeBeforeStagingAsync` を導入。`ExecuteSafeUploadCoreAsync` で `MAIN -> OLD` の退避リネームを実行する直前に実サイズ（`curOrig`）と直近のバックアップスナップショット（存在・サイズ・ローカル実ファイル）を照合し、不一致時は `VerifyOrRebackupBeforeOverwriteAsync` で再退避（失敗時は退避・削除を行わず安全停止）。
  - あわせて `VerifyOrRebackupBeforeOverwriteAsync` 自体もダウンロード前後のリモートサイズ・更新日時・通常ファイル種別を比較し、バックアップ実行中のリモート変更を検知するよう強化。

### Fixed & Improved (P2: 2件 ＋ リリース管理 R-01 ＋ CI ビルド修正維持 ＋ xUnit 回帰テスト 247 ケースへ拡充)
- **【P2-03】アンインストール中断からの復旧処理自体が中断・マニフェストロックされても再インストール可能に (`installer/InstallerEngine.cs`)**:
  - `CleanupVerifiedOrphanedTxTempFilesUnlocked` で「残留 `install_manifest.txt` → 固定名 `FTPDX_Uninstaller.exe` → 最後に証拠メタデータ `._ftpdx_del_*.json`」の順で清掃し、マニフェスト削除失敗や途中強制終了時は証拠メタデータを保持。
  - `IsOfficialFtpdxInstallDir` でも「固定名アンインストーラー削除済み・`install_manifest.txt` 残存・検証済み `._ftpdx_del_*.json` 残存」の復旧途中状態を認定して再開可能に。
- **【P2-04】所有権識別キー（`BuildResourceKey` / `BuildSiteKey` / `BuildSourceKey`）の区切り文字 `|` による衝突を根絶 (`FtpTransferEngine.cs`)**:
  - ホスト名・ユーザー名・リモートパスに `|` または `v2:` プレフィックスが含まれる場合は長さプレフィックス付き単射形式（`v2:<len>:<val>|...`）を生成し、通常の `|` 非含有キーは既存互換形式を維持。
  - `IsAmbiguousLegacySourceKey` / `IsExactTrustedOwnerMatch` を全所有権照合箇所へ統一適用し、旧形式で `|` を 4 個以上含む曖昧キーに対しては厳格保護（非スキップ・非上書き）を維持。
- **【R-01 / リリース管理】`push_to_github.bat` で既存タグ（リモート／ローカル）と現在の `HEAD` の参照先を照合 (`push_to_github.bat`)**: 同名タグが別コミットを指している場合は成功扱いせずバージョン更新を促して非ゼロ終了（公開済みタグの強制上書きは禁止）。
- **【CI / ビルド修正維持】`MainForm.cs` の `CS1061`（`_theme.BgWindow`）および `FtpTransferEngine.cs` の `CS8604` 警告解消を維持**。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を `[Fact]` 142 件 ＋ `[Theory]` 10 メソッド（計 247 実行ケース）へ拡充**。

## [v0.7.26] - 2026-12-08

### Security & Critical Fixes (P1: 2件全件修正)
- **【P1-01】バックアップ確認時の不存在（`NotFound`）判定を最新状態として正しく反映し、消失後の新規出現ファイルへの無確認上書きを根絶 (`FtpTransferEngine.cs`)**:
  - `VerifyOrRebackupBeforeOverwriteAsync` の戻り値を `RemoteFileExistence?` へ変更（バックアップ有効時の `NotFound` とバックアップ無効時の `null` を分離）。
  - `ConfirmOverwriteIfExistsAsync` で `NotFound` 検知時に個別上書き承認（`approvedForExistingOverwrite`）を即座に無効化するよう修正し、承認確認とバックアップ確認を共通コア `EvaluateBeforeCommitSwapCoreAsync` へ集約。
  - 承認後にバックアップ確認で `NotFound` を検出した場合は古い `Exists` を引き継がず個別承認を解除して `NotFound` を返し、最終確認までに別ファイルが出現した場合は確実に再承認＋再バックアップを実行。
- **【P1-02】`MAIN -> OLD` 退避完了後、`TEMP -> MAIN` の最終リネーム直前にも `MAIN` が引き続き `NotFound` であることを確認 (`FtpTransferEngine.cs`)**:
  - `ExecuteSafeUploadCoreAsync` で退避成功後に `CheckMainExistsAsync` を実行し、`MAIN` が `Exists`（新規出現ファイル）・`DirectoryConflict`・`Unknown` のいずれかであれば最終リネームも強制ロールバックも行わず、`MAIN`・`OLD`・`TEMP` の全候補を `ManualReviewRequired` で安全保護。

### Fixed & Improved (P2: 5件全件修正 ＋ GitHub Actions CI 修正 ＋ xUnit 回帰テスト 241 ケースへ拡充)
- **【P2-03 / P2-04】種類不明（`IsTypeUnknown` / `MissingLocalPath`）だった送信対象の承認前集計をバックグラウンド化＋確定ジョブ固定＋全件スクロール承認ダイアログ化 (`FtpTransferEngine.cs` / `MainForm.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - `ResolveAndConfirmUnknownLocalTargetsCoreAsync` を `Task.Run`＋共通 `EnumerateLocalDirectoryExplicit` で実行し、UI フリーズを解消するとともに `OperationCanceledException` を握りつぶさず呼び出し元へ伝播（キャンセル時は承認画面を表示せず未実行対象を保持）。
  - 承認後に再探索せず「承認画面に表示した件数・サイズと完全一致する確定済み `TransferJob` 一覧」をそのまま送信に使用し、承認後に追加された未確認ファイルの混入を根絶。
  - `MainForm.ConfirmResolvedUnknownTargetsAsync` を `Take(10)` 省略の `MessageBox` から全件スクロール確認可能な専用ダイアログへ刷新し、部分探索エラー件数も明示。
- **【P2-05 / CI 修正】アンインストール中断復旧の整合性確認とテスト条件を修正 (`installer/InstallerEngine.cs` / `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs`)**:
  - `IsOfficialFtpdxInstallDir` で「`install_manifest.txt`（FTPDX 実行ファイル記載を `ManifestMentionsFtpdxExecutable` で照合）＋ SHA-256 検証済み `FTPDX_Uninstaller.exe`（`._ftpdx_del_*.json` 一致）」を認定し、`CleanupVerifiedOrphanedTxTempFilesUnlocked` でも `FTPDX.exe` 不在時の残留 `install_manifest.txt` を安全清掃。Windows 登録あり／なし双方の 6 ケースを検証。
- **【P2-06】復旧候補エクスポート時に通常ファイル確認失敗（`-2`）を単なるサイズ不明（`-1`）と区別して拒否 (`FtpTransferEngine.cs`)**: `ValidateExportCandidateKindBeforeDownload` / `ValidateExportCandidateAfterDownload` を導入し、ダウンロード前後のいずれかで `-2` を検出した場合は正常保存とせず失敗記録へ隔離。
- **【P2-07】上書き直前にバックアップ実ファイルの存在・読み取り可否・サイズ一致を再確認 (`FtpTransferEngine.cs`)**: `IsExistingLocalBackupFileIntact` を導入し、初回バックアップ後にローカル実ファイルが削除・移動・破損・NAS 切断等で確認不能になっていた場合は再バックアップ（または失敗時の安全停止）を実行。
- **【CI / 自動復旧＆警告解消】`RecoverSinglePendingUploadCoreAsync` の `Swapped / OldCleanupPending` で `MAIN`・`OLD` 双方が不在の場合に `ManualReviewRequired` へ遷移するよう修正し、`SafetyAndRecoveryTests.cs` の CS8604 警告 4 件も解消**。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を `[Fact]` 138 件 ＋ `[Theory]` 9 メソッド（計 241 実行ケース）へ拡充**。

## [v0.7.25] - 2026-12-08

### Security & Critical Fixes (P1: 3件全件修正)
- **【P1-01】上書き確認・バックアップ確認後に新しく出現した既存ファイルの無確認置換を根絶 (`FtpTransferEngine.cs`)**:
  - `ConfirmOverwriteIfExistsAsync` と `VerifyOrRebackupBeforeOverwriteAsync` が確認時点の `RemoteFileExistence` を返却するよう拡張し、`ExecuteSafeUploadCoreAsync` に共通ヘルパー `RunPreSwapApprovalAndVerifyMainAsync` を導入。
  - 承認・バックアップ確認時は `NotFound` だったのに最終存在確認（`CheckMainExistsAsync`）で `Exists` を検出した場合、直接リネーム前・旧ファイル退避切替前の双方で上書き確認および再バックアップを強制再実行（不一致継続またはスキップ時はリネームを行わず安全停止）。
- **【P1-02】旧ファイル退避直前の通常ファイル種類確認失敗（`-2`）を無視してリネームしないよう修正 (`FtpTransferEngine.cs`)**:
  - `VerifyRemoteFileKindAndSizeAsync` を導入し、通常ファイル未確認（`-2`）と通常ファイル確認済み・サイズ取得不能（`-1`）を明確に分離（ユーザー対象は `isManagedInternalTempFile: false` で検証）。
  - `ExecuteSafeUploadCoreAsync` の旧ファイル退避直前で `curOrig < -1`（`-2`）または `curOrig == -1` を検知した場合、必ず `CheckMainExistsAsync` で再確認し、`DirectoryConflict` は `RecoveryRequired`、種類不明は `CommitStateUnknown` で退避リネームを中止（`NotFound` 時は状態再評価）。
- **【P1-03】旧版（Schema 2）の移行用ハッシュ残存データでは旧 WAL 削除済み・サイドカーあり状態でも厳格保護を有効化 (`FtpTransferEngine.cs`)**:
  - `LoadBaseAndWalFullUnlocked` の `SchemaVersion = 2` 読込で `MigratedLegacyBaseSha256` または `MigratedLegacyWalSha256` が存在する場合、サイドカーおよび旧 WAL の有無にかかわらず `StrictUntrackedExistingProtection = true` を適用して `SchemaVersion = 3` へ昇格。

### Fixed & Improved (P2: 4件全件修正 ＋ テスト期待値整合 ＋ xUnit 回帰テスト拡充)
- **【P2-04】旧ファイル退避後（`MAIN -> OLD` 後）、最終切替（`TEMP -> MAIN`）直前にも一時ファイルの種類・存在・サイズを再検証し、異常時は安全ロールバックへ接続 (`FtpTransferEngine.cs`)**: `EnsureTempReadyBeforeSwapAsync("最終切替", allowRollbackOnFailure: true)` と `TempIntegrityBeforeFinalSwapException` を導入。`MAIN` 退避後に `TEMP` が `DirectoryConflict` / `Unknown` / サイズ不一致へ変化していた場合は、既存の `TryRollbackOldAsync` で `MAIN` を復元したうえで `CommitStateUnknown` により安全停止。
- **【P2-05】64 ケース自動復旧 `[Theory]` テストの期待値不一致を修正 (`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs`)**: `Swapped` 状態で `MAIN`・`OLD`・`TEMP` がすべて `NotFound` のケースについて、本番の状態遷移に合わせて期待値を `UploadJournalState.ManualReviewRequired` へ修正。あわせて未確定所有権テストのポジティブケースも実ストレージ（`download_path_map.json` / `.gen`）へ永続保存して検証するよう改善。
- **【P2-06】種類不明（`IsTypeUnknown` / `MissingLocalPath`）だったドラッグ＆ドロップ対象および再試行対象について、送信範囲確定後の明示承認を必須化 (`FtpTransferEngine.cs` / `MainForm.cs` / `LocalizationManager.cs` / `lang/*.json`)**: 送信確認画面に `[種別未確認]` タグを明示し、`ResolveAndConfirmUnknownLocalTargetsCoreAsync` と `ConfirmResolvedUnknownTargetsAsync` でフォルダ配下ファイル件数・合計サイズを表示してユーザー承認を得た場合のみ送信を許可（未承認・拒否時は保留）。
- **【P2-07】アンインストール途中の強制終了で同一フォルダへ再インストール不能になる問題を解消 (`installer/InstallerEngine.cs`)**: インストール済み `FTPDX_Uninstaller.exe` 自身からのアンインストール時は、`install_manifest.txt` 削除および `WinIntegration.DeleteUninstallEntry()` より**前に** `TryPrepareDeferredCleanupMetadata` で SHA-256 署名付きメタデータ（`._ftpdx_del_<32hex>.json`）を `WriteThrough` + `Flush(true)` でアトミック永続保存。固定名 EXE の無条件削除を許さず、暗号学的ハッシュ照合による安全な復旧・再インストールを実現。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` に 6 メソッド（`[Fact]` 133 件 ＋ `[Theory]` 8 メソッド・計 230 実行ケース）を追加**。

## [v0.7.24] - 2026-12-08

### Security & Critical Fixes (P1: 4件全件修正)
- **【P1-01】旧形式と新形式が混在する正常な WAL を安全にコンパクションしてからハッシュ必須化 (`FtpTransferEngine.cs`)**:
  - `ApplyWalBytesStrict` で `sawAnyUnchainedRecord` を追跡。旧形式レコードを含む WAL（全件旧形式または旧新混在）が存在する場合は、同一世代のまま `RequireWalHashChain = true` を書き換えずに次世代（`baseGen + 1`）へ安全にコンパクションしてから `RequireWalHashChain = true` を有効化するよう修正。複数回再起動しても正常読み込みを維持しつつ、新世代以降は先頭からハッシュ連鎖を必須化。
- **【P1-02】旧版（Schema 2）のサイドカー保存済み移行中断状態でも厳格保護を強制適用 (`FtpTransferEngine.cs`)**:
  - `LoadBaseAndWalFullUnlocked` で `parsedSchemaVersion == 2 && matchesMigratedLegacyWal` の場合、サイドカーが存在していても旧 WAL 削除前に `StrictUntrackedExistingProtection = true` を有効化して `SchemaVersion = 3` を永続保存するよう修正。
- **【P1-03】ユーザー選択時のファイル／フォルダ種別（`LocalSelectionTarget`）を探索・プレビュー・D&D・再試行の全段階で保持 (`FtpTransferEngine.cs` / `MainForm.cs`)**:
  - `LocalSelectionTarget(LocalPath, IsDirectory, IsTypeUnknown)` を導入し、`MainForm` のチェック選択（`GetCheckedLocalTargets`）・ドラッグ＆ドロップ（`CaptureLocalSelectionTargets`）・プレビュー・通常アップロードのすべてで選択時の種別を固定して渡すよう統一。
  - 通常ファイル選択後に探索前でフォルダへ変化していた場合は即座に安全停止し、探索前に消失した場合も `FileTransfer` / `DirectoryScan` の元の種別を維持（本当に種別不明な場合のみ `MissingLocalPath` を使用）。
- **【P1-04】未確定の所有権予約（`Confirmed = false`）による既存ファイル上書き保護突破を根絶 (`FtpTransferEngine.cs`)**:
  - `CommitDownloadedFileAtomically` の `sameOwnerOverwrite` に `previousCopy is { Confirmed: true }` を必須化し、`hasUnconfirmedReservation` 時は上書きを禁止。あわせて `ResolveDownloadLocalPathWithOwnershipMap` でも未確定予約パスに実ファイルが存在する場合は衝突として扱い、厳格保護の ON/OFF を問わず別名保存で既存ファイルを保護。

### Fixed & Improved (P2: 3件全件修正 ＋ 64ケース自動復旧テスト正常系アサーション拡充 ＋ xUnit テスト拡充)
- **【P2-05】内部管理ファイルに対しても `SIZE` のみによる通常ファイル確定および MLST `null` 単体での不存在断定を廃止 (`FtpTransferEngine.cs`)**: `ResolveNonMlstFileExistence` の内部管理ファイル例外を撤廃し、`LIST` 未確認の `SIZE >= 0` は内部管理ファイルでも `Unknown` として保護。
- **【P2-06】安全アップロードの直接リネーム・旧ファイル退避切替の直前に一時ファイルの種類・存在・サイズを検証 (`FtpTransferEngine.cs`)**: `VerifyUploadedTempFileSizeAsync` で `CheckRemoteFileExistsThreeStateAsync` による通常ファイル確認を先行実施し、さらに `SafeUploadRemoteOps.CheckTempExistsAsync` と `EnsureTempReadyBeforeSwapAsync` を導入して直接リネーム前・退避方式切替前の双方で一時ファイルの種別とサイズを再検証。
- **【P2-07】旧 WAL の遅延清掃完了後に `InitializationPending = false` を永続確定してから通常運用を開始 (`FtpTransferEngine.cs`)**: `_cachedInitializationPending` を追跡し、`TryClearStaleWalBeforeGenerationMutationUnlocked` で旧 WAL 削除成功時に即座に `InitializationPending = false`・`MigratedLegacy*Sha256 = ""`・`RequireWalHashChain = true` を永続保存。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` に 8 メソッド（`[Fact]` 129 件 ＋ `[Theory]` 6 件・計 220 実行ケース）を追加・拡充**（64 ケース自動復旧 `[Theory]` への正常系 8 ケース完全アサーション追加、旧新混在 WAL・全旧形式 WAL のコンパクション＆複数回再起動、Schema 2 サイドカー保存済み中断復旧の厳格保護、`LocalSelectionTarget` のファイル→フォルダ／フォルダ→ファイル変化・消失保護、未確定所有権予約後の実 `File.Move` 非上書き保護、内部管理ファイルの `SIZE` 単独非確定、一時ファイル種別変化時の直接リネーム／退避切替停止、キャッシュ維持状態での旧 WAL 遅延清掃＋`InitializationPending` 永続確定）。

## [v0.7.23] - 2026-12-08

### Security & Critical Fixes (P1: 2件全件修正)
- **【P1-01】旧版所有権データ（Schema 2）移行復旧の永続保存順序を修正し、途中強制終了でも厳格保護設定が失われないよう徹底 (`FtpTransferEngine.cs`)**:
  - 旧 WAL あり・旧 WAL なしのいずれの復旧経路でも、`WriteGenSidecarStrictUnlocked` や旧 WAL 削除より**先に** `StrictUntrackedExistingProtection = true` かつ `InitializationPending = true` の `SchemaVersion = 3` ベース JSON を永続保存し、サイドカー確定・旧 WAL 清掃完了後に `InitializationPending = false` へ確定する順序へ統一。
  - どの永続操作の直後で電源断・強制終了しても、`StrictUntrackedExistingProtection = true` が確実に維持された状態で再開可能。
- **【P1-02】失敗した通常ファイルジョブの再試行によって未選択フォルダ全体が送信される問題を根絶 (`FtpTransferEngine.cs` / `MainForm.cs`)**:
  - `TransferJobKind` に `MissingLocalPath` を追加。探索開始前に消失して種類不明だった対象のみ `MissingLocalPath` として記録し、`PartitionRetryItems` では `MissingLocalPath` のみがフォルダ復帰時に `DirectoryScan` へ昇格するよう厳格化。
  - 元々通常ファイル（`FileTransfer`）として選択されていたジョブは、再試行時に同名フォルダへ変化していても絶対に `DirectoryScan` へ昇格せず、`ValidateUploadSourceFilePath` により `NonRetryableTransferException` で安全停止。

### Fixed & Improved (P2: 4件全件修正 ＋ 組み合わせ `[Theory]` 回帰テスト追加)
- **【P2-03】自動復旧時に全候補（MAIN / OLD / TEMP / CUR / CUR履歴）の安全確認を完了してから削除・復元を実行 (`FtpTransferEngine.cs`)**: `RecoverSinglePendingUploadCoreAsync` の冒頭で全候補を一括検証し、1 件でも `DirectoryConflict` があれば不可逆な削除・リネームを一切行わず即座に `ManualReviewRequired` へ保護（`Unknown` 時は変更なしで保持）。`TEMP` が `DirectoryConflict` の状態で `OLD` を先に削除する経路や、`ManualRestoreStaging` で `OLD` 異常時に自動復元する経路を完全に解消。
- **【P2-04】`SIZE` コマンドの成功だけで通常ファイルと確定しないよう存在・種類・サイズ確認を分離 (`FtpTransferEngine.cs`)**: `CheckRemoteFileExistsThreeStateAsync`（MLST 非対応経路）に `ResolveNonMlstFileExistence` を導入し、`DirectoryExists` と親ディレクトリ `LIST` によるオブジェクト種別検証を必ず経由（シンボリックリンク等で `SIZE >= 0` でも `LIST` が `File` を確認できないユーザー対象は `Unknown` として保護）。あわせて `VerifyUploadedTempFileSizeAsync` でも `TryExtractTempFileSizeFromListing` により `FtpObjectType.File` のみを受理。
- **【P2-05】一時ファイル・旧退避ファイルの全清掃経路で削除前の存在・種類確認を共通化 (`FtpTransferEngine.cs`)**: `TryDeleteManagedFileStrictCoreAsync` を導入し、`DeleteOldAndVerifyGoneAsync`（通常切替後の旧退避ファイル清掃）、`TryDeleteTempRemoteWithReconnectAsync`（既存接続・再接続後の一時ファイル清掃）、および自動復旧の全清掃処理で「削除前存在・種類確認 → `Exists` のみ削除 → 削除後 `NotFound` 確認」を統一適用。
- **【P2-06】WAL のハッシュ連鎖必須状態（`RequireWalHashChain`）を永続管理＋`PolicySha256` で保護 (`FtpTransferEngine.cs`)**: `DownloadOwnershipBaseDocument` に `RequireWalHashChain` を追加し、`PolicySha256` の計算対象へ組み込み。`RequireWalHashChain = true` の世代では先頭レコード（Seq 1）から `PrevH` / `H` を必須とし、WAL 全レコードがハッシュなし形式へ置換された場合や `RequireWalHashChain` の改変・削除もフェイルクローズ検知（旧 v0.7.20〜v0.7.22 の `SchemaVersion = 3` との後方互換性も維持）。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` に 8 件の新規テスト（`[Fact]` 122 件 ＋ `[Theory]` 5 件・計 89 組み合わせケース）を追加**（ロールバック 4×4=16 通りの全状態組み合わせ、自動復旧 `Swapped` 4×4×4=64 通りの全状態組み合わせ、`ManualRestoreStaging` の他候補異常保護、Schema 2 復旧の各永続保存ステップ直後クラッシュ試験（WAL あり 3 段階・WAL なし 2 段階）、`FileTransfer`→フォルダ変化時の送信範囲保護、`SIZE` 成功時の種別分離、厳格清掃コア 4 状態検証、全レコード無ハッシュ WAL および `RequireWalHashChain` 改ざん検知）。

## [v0.7.22] - 2026-12-08

### Security & Critical Fixes (P1: 2件全件修正)
- **【P1-01】自動復旧・ロールバックの `RemoteFileExistence` 4 状態（`DirectoryConflict` 含む）厳格判定を統一 (`FtpTransferEngine.cs`)**:
  - `TryRollbackStagedOldFileAsync` を本番共通コア `TryRollbackStagedOldFileCoreAsync` へ抽出し、否定条件の列挙を廃止して `mainEx == RemoteFileExistence.NotFound && oldEx == RemoteFileExistence.Exists` のみ復元リネームを許可（`DirectoryConflict` / `Unknown` 等では一切リネームせず `RollbackOutcome.Unknown` を返却）。
  - `RecoverPendingJournalEntriesAsync` を `RecoverSinglePendingUploadCoreAsync` へ抽出し、本ファイル・退避ファイル・一時ファイルのいずれかに `DirectoryConflict` を検知した場合はリネーム・削除を一切行わず `ManualReviewRequired` へ保護。
  - 横断対策として `EnsureRemoteFileDeletedStrictAsync` および `ExecuteRenameOnceWithVerificationAsync` でも `DirectoryConflict` を拒否。
- **【P1-02】`SchemaVersion = 2`（v0.7.18/v0.7.19）の旧 WAL 残存＋サイドカー消失状態からの復旧でも厳格保護を強制適用 (`FtpTransferEngine.cs`)**:
  - 旧 WAL が存在する中断復旧分岐でも `parsedSchemaVersion == 2` の場合は `StrictUntrackedExistingProtection = true` を強制有効化して永続保存（旧 WAL の即時削除に失敗した場合も即時永続化）。

### Fixed & Improved (P2: 3件全件修正 ＋ GitHub Actions CI 修正 ＋ xUnit 回帰テスト 118件へ拡充)
- **【P2-03】手動復元画面および手動復元実行処理の両方で `DirectoryConflict` を拒否 (`MainForm.cs` / `FtpTransferEngine.cs`)**: `SyncRecoveryActionButtons` の復元ボタン有効条件を `st.MainExistence is RemoteFileExistence.Exists or RemoteFileExistence.NotFound` へ限定し、`ResolveRecoveryRestoreCandidateCoreAsync` でも `DirectoryConflict` および `Exists` / `NotFound` 以外を `IOException` で遮断。
- **【P2-04】上書き確認省略・常時許可設定でも `Unknown`（シンボリックリンク・種別不明等）の安全確認を省略しないよう修正 (`FtpTransferEngine.cs`)**: `ConfirmOverwriteIfExistsAsync` で `AlwaysOverwrite` / `overwritePolicy == null` 判定より前に `DirectoryConflict` と `Unknown` の双方を必ずチェックして安全停止。`ExecuteSafeUploadCoreAsync` の直接リネーム直前でも `preDirectMainEx == RemoteFileExistence.Unknown` を `CommitStateUnknown` として遮断。
- **【P2-05】WAL でハッシュ連鎖レコード出現後にハッシュ項目のない旧形式レコードへの逆行を禁止 (`FtpTransferEngine.cs`)**: `ApplyWalBytesStrict` とキャッシュ（`_cachedWalChainedMode`）で連鎖モード移行を追跡し、連鎖レコード後に `PrevH` / `H` 欠落レコードが出現した場合は増分同期・全件読込の双方で `InvalidDataException` により拒否（旧形式のみ・旧→新切替の互換性は維持）。
- **【CI 修正】`SchemaVersion = 2`（v0.7.18/v0.7.19）移行で `.gen` 保存直後・旧 WAL 削除前に中断した状態の再開処理を修正 (`FtpTransferEngine.cs`)**: サイドカーが現世代 WAL を要求していない（`LatestSeq == baseSeq && !HasWal`）かつ `MigratedLegacyWalSha256` が一致する場合に限り旧 WAL を安全清掃して `SchemaVersion = 3` へ確定し、GitHub Actions テスト失敗を解消。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を 112件 → 118件へ拡充**（自動復旧／ロールバックの `DirectoryConflict` 非リネーム検証、`SchemaVersion = 2` 旧 WAL 残存復旧時の厳格保護、手動復元時の `DirectoryConflict` 拒否、直接リネーム直前 `Unknown` 時の非リネーム＆一時ファイル保護、連鎖 WAL 後の無ハッシュレコード拒否、および `SchemaVersion = 2` 現世代 WAL 必須時の旧 WAL 拒否を追加）。

## [v0.7.21] - 2026-12-07

### Security & Critical Fixes (P1: 3件全件修正)
- **【P1-01】旧 WAL 清掃処理が最新の世代サイドカー（`LatestSeq`）を巻き戻す不具合を修正 (`FtpTransferEngine.cs`)**:
  - `LoadBaseAndWalFullUnlocked` で `sidecar.Exists && sidecar.Generation == baseGen && (sidecar.LatestSeq > baseSeq || sidecar.HasWal)`（現世代 WAL が必須の状態）の場合は、前世代 WAL をコンパクション済み清掃対象として扱わず、`.gen` の巻き戻しも WAL 削除も一切行わずフェイルクローズ停止するよう修正。異常検知後も管理情報が保持され、次回起動時も確実に欠落を検知。
- **【P1-02】通常ファイルアップロード先に同名のリモートディレクトリが存在する場合の誤退避・置換を根絶 (`FtpTransferEngine.cs` / `MainForm.cs`)**:
  - `RemoteFileExistence` に `DirectoryConflict` を追加し、`CheckRemoteFileExistsThreeStateAsync` で MLST（`GetObjectInfo`）・SIZE・`DirectoryExists`・LIST（`ClassifyFtpObjectTypeForFile` / `ClassifyRemoteListingEntriesForFile`）の全経路で通常ファイル・ディレクトリ・シンボリックリンクを厳格判別。
  - `ConfirmOverwriteIfExistsAsync`（上書き常時許可・バックアップ無効時含む）、`BackupExistingRemoteFilesBeforeUploadAsync`、`VerifyOrRebackupBeforeOverwriteAsync`、`ExecuteSafeUploadCoreAsync`（直接リネーム前および旧ファイル退避方式切替前）の全経路で `DirectoryConflict` 検知時に即座に `NonRetryableTransferException` で安全停止し、ディレクトリのリネーム・置換を一切行わないよう徹底。
- **【P1-03】`SchemaVersion = 2`（v0.7.18/v0.7.19）移行時に完了済み旧移行の欠落を未完了と誤認しないよう修正 (`FtpTransferEngine.cs`)**:
  - `.gen` が存在する場合は `MigratedLegacy*Sha256` 残存だけで `initializationPending = true` にしないよう修正。`.gen` と WAL がともに欠落し「移行中断」と「完了後消失」を判別不能な `SchemaVersion = 2` ベースのみ状態では、条件付き復旧として `StrictUntrackedExistingProtection = true` を強制有効化して所有権不明の既存ファイルを保護。

### Fixed & Improved (P2: 3件全件修正 ＋ GitHub Actions テスト失敗解消 ＋ xUnit 回帰テスト 112件へ拡充)
- **【P2-04 / GitHub Actions CI 修正】旧 WAL の排他ロック中に確認済み所有権キャッシュを安全に読み取れるよう修正 (`FtpTransferEngine.cs`)**: `EnsureSyncedIndexUnlocked` で `_cachedStaleWalBlocksAppend == true` かつベース・サイドカー・旧 WAL いずれも無変更の場合、読取専用（`forMutation == false`）では確認済みの現世代キャッシュを利用（NAS 復帰時はディスク世代を変えずメモリ保護のみ）し、書込・世代変更（`forMutation == true`）のみ旧 WAL 削除完了まで禁止するよう分離。これにより GitHub Actions で失敗していた `DownloadOwnership_StaleWalLockedDuringNasReconnect_BlocksGenerationAdvanceAndResumesCleanlyAfterUnlock` を解消。
- **【P2-05】本ファイル不存在時の手動復元中断で過去の退避候補（`.ftpdxcur`）が意図せず自動復元されないよう修正 (`FtpTransferEngine.cs`)**: `ResolveRecoveryRestoreCandidateCoreAsync` で `mainEx == RemoteFileExistence.NotFound` の場合、リネーム前に保存する状態を `ManualRestoreStaging` から `ManualReviewRequired` へ変更。他候補の自動削除防止を維持しつつ、過去の `StagedCurrentMainRemotePath` の誤自動復元を根絶。
- **【P2-06】WAL 増分同期時に既読レコード部分の改ざん・バックアップ置換を検知 (`FtpTransferEngine.cs`)**: `DownloadOwnershipWalRecord` に連鎖 SHA-256（`PrevH` / `H`）を追加し、さらに `IncrementalHash`（`_cachedWalPrefixHasher`）で既読範囲 `[0 .. offset)` の SHA-256 を O(1) 維持。他プロセスによる増分同期時は既読プレフィックスの一致と連鎖ハッシュの双方を検証し、既存部分の改変・置換を確実にフェイルクローズ検知。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を 106件 → 112件へ拡充**。

## [v0.7.20] - 2026-12-07

### Security & Critical Fixes (P1: 2件全件修正)
- **【P1-01】ダウンロード所有権マップを `SchemaVersion = 3` へ昇格し、`StrictUntrackedExistingProtection` を必須検証＆改ざん検知対象化 (`FtpTransferEngine.cs`)**:
  - `DownloadOwnershipBaseDocument.CurrentSchemaVersion` を `3` へ昇格し、`StrictUntrackedExistingProtection`・`InitializationPending`・`EntriesSha256`・`PolicySha256`（`SchemaVersion|Generation|BaseSeq|StrictUntrackedExistingProtection|InitializationPending|EntriesSha256` の SHA-256）を必須検証化。
  - これにより、v0.7.16〜v0.7.19 の旧ポータブル版が v0.7.20 の所有権マップを誤読・コンパクションして厳格保護設定を消失させる経路を遮断（旧版側も `SchemaVersion != 2` により安全停止）。v0.7.16〜v0.7.19 の `SchemaVersion = 2` からは自動で `SchemaVersion = 3` へ昇格（既存の `StrictUntrackedExistingProtection` を継承）。
  - ※旧ポータブル版との混在利用は非推奨（ダウングレード時は `download_path_map.json.legacy.bak` からの手動復元または別ユーザーデータ環境での利用が必要）。
- **【P1-02】本ファイル不存在時の手動復元でも最初のリモート変更前に `ManualRestoreStaging` を永続保存 (`FtpTransferEngine.cs`)**:
  - `ResolveRecoveryRestoreCandidateAsync` を本番共通コア `ResolveRecoveryRestoreCandidateCoreAsync` へ集約し、本ファイルが存在しない場合（`mainEx == RemoteFileExistence.NotFound`）でも `Rename(candidateRemotePath -> entry.RemotePath)` の直前に必ず `entry.State = UploadJournalState.ManualRestoreStaging` を永続保存。
  - リネーム直後・完了保存前に強制終了しても次回自動復旧が旧状態（`OldStagedPending` 等）のまま他候補を自動削除することを根絶。あわせて `ResolveRecoveryDeleteSingleCandidateAsync` でもリモート削除前に `ManualReviewRequired` を永続化。

### Fixed & Improved (P2: 2件全件修正 + xUnit 回帰テスト 106件へ拡充)
- **【P2-03】移行・初回初期化の中断復旧条件を通常運用開始前に確定解除 (`FtpTransferEngine.cs`)**: `DownloadOwnershipBaseDocument.InitializationPending` を導入。移行・初回空ベース作成中のみ `InitializationPending = true` とし、`.gen` 作成と旧 WAL 清掃が完了した時点で `InitializationPending = false`・`MigratedLegacyBaseSha256 = ""`・`MigratedLegacyWalSha256 = ""` を永続確定。通常運用開始後に WAL とサイドカーが同時消失しても旧データへの巻き戻りを許容せずフェイルクローズ停止。
- **【P2-04】旧 WAL 残存中のすべての世代変更操作（WAL追記・コンパクション・NAS再正規化）を共通ガードで禁止 (`FtpTransferEngine.cs`)**: `TryClearStaleWalBeforeGenerationMutationUnlocked` / `EnsureNoStaleWalBlocksGenerationMutationUnlocked` を全世代更新経路で共通化。旧 WAL ロック中に NAS がオンライン復帰しても読取はメモリ上で正規化保護しつつディスク世代を絶対に進めず（書込・コンパクションは安全停止）、ロック解除後に旧 WAL 清掃と新世代確定を安全に再開。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を 100件 → 106件へ拡充**（`SchemaVersion = 3` の `StrictUntrackedExistingProtection` 改変／欠落／`PolicySha256` 欠落拒否＆v0.7.19 昇格、本ファイル不存在時の OLD／TEMP 手動復元でのリネーム前 `ManualRestoreStaging` 永続化＆直後クラッシュ保護、移行完了後および初回空ベース確定後の WAL・サイドカー消失フェイルクローズ、旧 WAL ロック中の NAS 復帰による世代変更ブロック＆解除後再開を追加）。

## [v0.7.19] - 2026-12-07

### Security & Critical Fixes (P1: 2件全件修正)
- **【P1-01】v0.7.16 からの移行時にベース JSON が存在しない環境を条件付き移行とし、所有権不明の既存ファイルを保護 (`FtpTransferEngine.cs` / `MainForm.cs`)**:
  - `DownloadOwnershipBaseDocument` と `DownloadOwnershipIndex` に `StrictUntrackedExistingProtection` を追加（コンパクションや再起動後も永続継承）。
  - ベース JSON なし・旧 WAL のみの移行（新規利用かベース消失かを旧データだけでは区別不能なケース）では `StrictUntrackedExistingProtection = true` を設定し、WAL で所有権が確認できるファイルは通常通り扱う一方、所有権不明な既存ファイルへの無確認上書きを禁止（別名保存へ分離＋`overwrite: false`）し、同一サイズスキップも禁止（プレビュー集計・プレビュー詳細一覧・実転送で統一判定）。
- **【P1-02】NAS 接続復帰時にキャッシュ維持状態でも旧所有権キーを即時再正規化し保護を維持 (`FtpTransferEngine.cs`)**:
  - `LocalPathCanonicalizer.IsPotentiallyRecanonicalizableKey` と `DownloadOwnershipIndex` 内の `_recanonicalizableKeys` 追跡、および `DownloadPathOwnershipMap.RecanonicalizeCachedIndexIfNeededUnlocked` を導入。
  - ローカル固定ドライブ（`C:\` 等）の O(1) 高速経路を維持しつつ、オフラインだったネットワークドライブ（`Z:\` 等）がキャッシュ維持中・バッチ実行中にオンライン復帰した瞬間に再正規化＋新世代永続化を実行し、UNC 経由の別サーバーによる上書きを防止。

### Fixed & Improved (P2: 3件全件修正 + xUnit 回帰テスト 100件へ拡充)
- **【P2-03】WAL が存在しない旧ベース JSON のみの移行途中で強制終了しても安全に再開できるよう修正 (`FtpTransferEngine.cs`)**: `DownloadOwnershipBaseDocument` に `MigratedLegacyBaseSha256` を追加し、`VerifyBaseOnlyLegacyMigrationCrashMatch` で `.legacy.bak` の SHA-256 と再正規化後の `EntriesSha256` が完全一致することを検証した場合のみ世代サイドカーを復元して再開（不一致・改変時はフェイルクローズ停止）。
- **【P2-04】移行前バックアップ（`.legacy.bak`）のアトミック保存＋原本とのサイズ・SHA-256 完全一致検証を必須化 (`FtpTransferEngine.cs`)**: `CreateLegacyBackupStrict` で既存 `.legacy.bak` の存在だけを信用せずサイズと SHA-256 を検証。不完全・古い `.legacy.bak` は一時ファイル（`FileOptions.WriteThrough` + `Flush(flushToDisk: true)`）経由で安全に再作成・検証し、検証失敗時は移行を中止。
- **【P2-05】世代サイドカー（`.gen`）消失時にキャッシュの増分同期を許可していた抜け道を完全に塞ぐ (`FtpTransferEngine.cs`)**: `EnsureSyncedIndexUnlocked` で `baseStat.Exists && !genStat.Exists` の場合はキャッシュ破棄のうえ厳格な全件検証（`LoadBaseAndWalFullUnlocked`）へ落とし、増分同期も `sidecar.Exists && !sidecar.IsLegacy3Field` を必須条件に統一。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を 93件 → 100件へ拡充**（v0.7.16 ベースなし条件付き移行の所有権不明ファイル保護＆コンパクション永続確認、キャッシュ非破棄状態での NAS オンライン復帰再正規化、WAL なし旧ベース移行の途中強制終了再開、部分書込 `.legacy.bak` の検出・置換・失敗中止、キャッシュ維持中の `.gen` 消失および WAL 末尾欠落時の増分同期拒否を追加）。

## [v0.7.18] - 2026-12-07

### Build Fixes (P0 / GitHub Actions CI: 2件全件修正)
- **【P0-01 / CS1503】`CollectUnfinishedJobsWithSafetyFlags` の引数型不一致を修正 (`FtpTransferEngine.cs` / `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs`)**: 第2引数を `JobLifecycleState[]` から `IDictionary<int, JobLifecycleState>` へ変更し、本番の `ConcurrentDictionary<int, JobLifecycleState>` と一致。テスト側も本番と同じ `ConcurrentDictionary` を使用するよう統一。あわせて `ExecuteJobsAsync` の早期キャンセル分岐でも `RequireNonOverwriteOnRetry` を保持。
- **【CI / CS0117】未定義列挙値参照を修正 (`FtpTransferEngine.cs` / `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs`)**: `RollbackOutcome.Ambiguous` を正しい `RollbackOutcome.Unknown` へ、`OldStageConfirmation.NotStaged` を `OldStageConfirmation.ConfirmedNotStaged` へ修正。

### Security & Critical Fixes (P1: 3件全件修正)
- **【P1-02】v0.7.16 の初回コンパクション前所有権データ（ベース JSON なし＋3項目 `.gen`＋世代付き WAL／旧フラット JSON＋3項目 `.gen`＋世代付き WAL）を安全に移行できるよう修正 (`FtpTransferEngine.cs`)**。
- **【P1-03】旧形式 WAL の削除レコード（`Op == "D"`）による別表記所有権の誤消失を根絶 (`FtpTransferEngine.cs`)**: 旧ベース JSON 読込と旧 WAL 全レコード適用を元のキーのまま完了させてから、残存エントリを一括で正規化（`CanonicalizeEntriesSafely`）する順序へ統一。
- **【P1-04】`SchemaVersion = 2` の旧 NAS 所有権キーもハッシュ検証・WAL 適用後に自動正規化移行 (`FtpTransferEngine.cs`)**: v0.7.16 でコンパクション済みの `Z:\...` キーやオフライン移行後にオンライン復帰した NAS キーを安全に UNC 実体キーへ正規化し、異なる所有者衝突時は `__CONFLICT__|...`（`Confirmed = false`）として保護しつつ新世代＋新 `EntriesSha256` で保存。

### Fixed & Improved (P2: 3件全件修正 ＋ 公式サイトリンク追加 ＋ xUnit 回帰テスト 93件へ拡充)
- **【P2-05】旧版所有権移行の途中強制終了・バックアップ失敗への耐性を確立 (`FtpTransferEngine.cs`)**: `CreateLegacyBackupStrict` で `.legacy.bak` 作成失敗時は即座に移行を安全中止。さらに `DownloadOwnershipBaseDocument.MigratedLegacyWalSha256` を記録し、新ベース保存後〜`.gen` 保存前／旧 WAL 削除前のどのタイミングで強制終了しても次回起動時に暗号学的 SHA-256 照合で安全再開可能に。
- **【P2-06】`SchemaVersion = 2` ベース JSON 存在時の世代サイドカー（`.gen`）消失を検知してフェイルクローズ停止 (`FtpTransferEngine.cs`)**: ベース JSON のみ旧バックアップから復元された巻き戻り状態を許容せず安全停止（移行中断・空初回作成の正当な途中状態のみ再開許可）。
- **【P2-07】手動復旧で本ファイルおよび全補助候補が存在しない場合に承認付きでロック解除できる機能を追加 (`FtpTransferEngine.cs` / `MainForm.cs` / `LocalizationManager.cs` / `lang/*.json`)**: `ResolveRecoveryCloseWhenAllGoneAsync` と「復旧対象なし・ロック解除」ボタンを追加。本ファイルおよび全補助候補がすべて確実に `NotFound` の場合のみユーザー承認でロック解除し、`Exists` / `Unknown` が 1 件でもあれば解除を拒否。
- **【公式サイトリンク追加】公式サイト `https://ftpdx.jp/` を GitHub 公開ドキュメント・メタデータ・アプリ情報へ追加**（`README.md` / `README.en.md` / `README.txt` / `README.en.txt` / `docs/01_SYSTEM_SPECIFICATION.md` / `docs/en/01_SYSTEM_SPECIFICATION.md` / `docs/README.md` / `docs/en/README.md` / `FTPDX.csproj` / `installer/InstallerEngine.cs` / `LocalizationManager.cs` / `lang/*.json`）。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を 84件 → 93件へ拡充**。

## [v0.7.17] - 2026-12-07

### Security & Critical Fixes (P1: 5件全件修正)
- **【P1-01】v0.7.15 の旧形式 WAL（`G` / `Seq` なし）を安全に読み込み・移行できるよう修正 (`FtpTransferEngine.cs`)**:
  - `LooksLikeLegacyV0715Wal` および `ApplyLegacyV0715WalBytesStrict` を導入し、旧形式のベース JSON と旧形式 WAL（または WAL のみ存在）を一体読み込みしてバックアップ（`.legacy.bak`）のうえ、`SchemaVersion = 2`（`EntriesSha256` 付き）＋ 4 項目 `.gen` サイドカーへ安全移行。
- **【P1-02】初回 WAL 追記前に新形式ベース JSON（`SchemaVersion = 2`）と世代サイドカーを即時確定 (`FtpTransferEngine.cs`)**:
  - `EnsureSchema2BaseInitializedBeforeWriteUnlocked` により、初回コンパクション（2,000 行）を待たず最初の 1 件目の追記前から `SchemaVersion = 2` ベース JSON と `.gen` サイドカーを作成し、旧ポータブル版混在による WAL 無視上書きを防止。
- **【P1-03】旧版の NAS ネットワークドライブ所有権キーを正規化移行＆衝突保護 (`FtpTransferEngine.cs`)**:
  - `MergeCanonicalEntrySafely` により旧版フラット JSON・旧 WAL のキーを `LocalPathCanonicalizer`（ネットワークドライブ→UNC・8.3 短縮パス展開）で正規化移行。異なる所有者が同一正規化キーへ衝突した場合は後勝ち上書きを禁止し、`__CONFLICT__|...`（`Confirmed = false`）として両所有者からの誤上書き・誤スキップを防止（NAS オフライン時は元キーを消さず保持）。
- **【P1-04】キャンセル・認証エラー停止・未完了回収のすべての終了経路で `RequireNonOverwriteOnRetry` を引き継ぐよう修正 (`FtpTransferEngine.cs`)**:
  - `CaptureInitialNonOverwriteFlags` と `CollectUnfinishedJobsWithSafetyFlags` を導入し、バッチ開始時に全ダウンロードジョブの初回存在状態を確定。通常失敗・ユーザーキャンセル・認証エラー停止・探索キャンセルのいずれから手動再試行しても非上書き保護を維持。
- **【P1-05】初回世代のベース JSON 消失・エントリ改変・`BaseSeq` 不一致を厳格検知 (`FtpTransferEngine.cs`)**:
  - `DownloadOwnershipBaseDocument` に決定論的 `EntriesSha256` を追加（`ComputeEntriesSha256`）。`sidecar.Exists && !baseStat.Exists` は第 1 世代（`Generation = 1, BaseSeq = 0`）でも無条件フェイルクローズとし、`Generation`・`BaseSeq`・`EntriesSha256` のすべてを照合（v0.7.16 の 3 項目サイドカー＋ハッシュなしベース JSON からの自動アップグレードも対応）。

### Fixed & Improved (P2: 4件全件修正 + xUnit 本番経路回帰テスト 84件へ拡充)
- **【P2-06】WAL 末尾の完全なレコード単位での欠落・巻き戻りを検知 (`FtpTransferEngine.cs`)**: `download_path_map.gen` を 4 項目（`Generation|BaseSeq|LatestSeq|HasWal`）へ拡張し、各 WAL 追記後に O(1) で `LatestSeq` を更新。再起動時・増分同期時に `currentSeq < sidecar.LatestSeq` を検知してフェイルクローズ停止。
- **【P2-07】コンパクション時・起動時の旧 WAL 削除失敗による新旧世代混在を防止 (`FtpTransferEngine.cs`)**: `TryDeleteStaleWalFile` が失敗した場合は `_cachedStaleWalBlocksAppend = true` を設定し、削除完了を確認できるまで `AppendWalRecordStrictUnlocked` での新世代追記を拒否（ロック解除後は自動清掃して再開可能）。
- **【P2-08】安全アップロードで直接リネーム拒否から退避方式へ切替時のスキップ・キャンセルで不要な復旧ロックが残らないよう修正 (`FtpTransferEngine.cs`)**: 直接リネーム未実行・一時ファイル残存が確定（`confirmedStillTemp == true`）した時点で `journal.State = UploadJournalState.TempUploaded` を永続記録し、後続の `beforeCommitSwapAsync` でスキップ／キャンセル時に一時ファイル清掃とジャーナル解除を確実に実行（結果不明時の `CommitStateUnknown` 保護は維持）。あわせて `UploadFileAtomicSafeAsync` を `ExecuteSafeUploadCoreAsync` 経由とし、本番状態遷移そのものを xUnit で検証可能化。
- **【P2-09】同一サイズスキップ確定直前にリモートの現在サイズを確認 (`FtpTransferEngine.cs`)**: `ShouldSkipSameSizeDownloadWithLiveRemoteSizeAsync` を導入。スキップ候補についてのみ `TryGetVerifiedRemoteFileSizeAsync` で最新サイズを確認し、サイズ変更または取得不能（`-1`）時はスキップせず通常ダウンロードを実行（非スキップ対象への追加通信ゼロ）。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を 74件 → 84件へ拡充**（v0.7.15 実形式フィクスチャ移行、WAL のみ旧環境移行、初回書込時 SchemaVersion=2 初期化、旧 NAS キー正規化＆衝突保護、第 1 世代ベース消失・`EntriesSha256` 改変・`BaseSeq` 不一致・WAL 末尾欠落検知、旧 WAL ロック時追記禁止＆解除後再開、キャンセル・認証停止時の `RequireNonOverwriteOnRetry` 引き継ぎ、本番 `ExecuteSafeUploadCoreAsync` による切替時スキップ・結果不明保護・退避切替成功、ライブ遠隔サイズ再確認スキップを追加）。

## [v0.7.16] - 2026-12-07

### Security & Critical Fixes (P1: 5件全件修正)
- **【P1-01 / P2-08】所有権ストレージの世代管理・WAL厳格検証・旧版混在検知を導入 (`FtpTransferEngine.cs`)**:
  - `download_path_map.json` を `SchemaVersion = 2` 封筒形式（`Generation` / `BaseSeq` / `Entries`）へ昇格し、世代サイドカー `download_path_map.gen`（`Generation|BaseSeq|HasWal`）と WAL レコードの `G`（世代）・`Seq`（厳密連続番号）・末尾改行（`
`）チェック・`FileOptions.WriteThrough` + `Flush(flushToDisk: true)` を導入。
  - WAL 消失、末尾改行欠落（途中切断）、別世代 WAL、連番欠落、旧バージョンによるベース JSON 書き戻し／世代巻き戻しをすべて検知してフェイルクローズ停止（`.corrupt` 保全）。一方、コンパクションで新世代ベース JSON が確定した直後に旧世代 WAL 削除前で中断したケースは安全に自動清掃して復旧。
  - ※v0.7.16 以降の所有権形式と v0.7.14 以前の旧ポータブル版の混在利用は非推奨（旧版側も `SchemaVersion` 数値によりフェイルクローズし、WAL 無視によるサイレント上書きを防止）。v0.7.12〜v0.7.15 からの初回アップグレードは自動移行対応。
- **【P1-02】過去の所有権記録による新規作成外部ファイルの上書きを根絶 (`FtpTransferEngine.cs`)**:
  - `CommitDownloadedFileAtomically` および `ResolveDownloadLocalPathWithOwnershipMap` で、`candidateExistedBeforeDownload == false` の場合は過去の所有権が一致していてもディスク上に出現したファイルを衝突として保護し、`allowOverwrite = false` を強制（代替パスへ切り替わった場合も同様）。
  - さらに `TransferJob.RequireNonOverwriteOnRetry` を追加し、初回不存在のまま失敗したダウンロードをユーザーが手動再試行する場合も非上書き安全条件を引き継ぐよう修正。
- **【P1-03】安全アップロードで直接リネームから旧ファイル退避方式へ切替時の上書き確認・再バックアップ漏れを修正 (`FtpTransferEngine.cs`)**:
  - `UploadFileAtomicSafeAsync` で直接リネームが拒否され旧ファイル退避方式（`OldStagedPending`）へ移行する境界でも、`beforeCommitSwapAsync`（上書き確認・変更検知に伴う再バックアップ）を再実行し、実際に退避するリモートファイルの最新サイズを `journal.OriginalSize` へ常に更新するよう修正（`ExecuteDirectToStagedFallbackGuardAsync` で共通検証）。
- **【P1-04】通常ダウンロードによる FTPDX 自身の安全管理ファイル上書きを禁止 (`FtpTransferEngine.cs`)**:
  - `DownloadPathOwnershipMap.IsProtectedFtpdxSafetyFilePath` / `ValidateNotProtectedFtpdxSafetyFilePath` を追加し、`%AppData%\FTPDX` 等に保存される `download_path_map.*`・`recovery_journal.*` への書き込みを通常ダウンロード・所有権確定・復旧エクスポートの全経路で `NonRetryableTransferException` により遮断。
- **【P1-05】NAS のネットワークドライブ割当（`Z:\`）と UNC パス（`\\NAS\share\`）・Windows 8.3 短縮パスの表記揺れによる所有権保護突破を防止 (`FtpTransferEngine.cs`)**:
  - `LocalPathCanonicalizer` を導入し、Windows 上でネットワークドライブを `WNetGetConnectionW` により UNC 実体パスへ正規化、8.3 短縮パスを `GetLongPathNameW` で展開した統一キーで所有権を照合・逆引き。

### Fixed & Improved (P2: 6件全件修正 + xUnit 統合回帰テスト 74件へ拡充)
- **【P2-06】固定名アンインストーラー排他ロック時に復旧メタデータを削除しないよう修正 (`installer/InstallerEngine.cs`)**: `CheckDeferredCleanupMetaMatchFileSha256` を 3 状態（`Matched` / `Mismatched` / `Unreadable`）化し、ロック等でハッシュ確認不能な `Unreadable` 時は対応する `._ftpdx_del_*.json` を削除せず確実に保持。
- **【P2-07】自動再試行時の同一サイズ誤スキップを防止 (`FtpTransferEngine.cs`)**: `ShouldSkipSameSizeDownloadLiveVerified` に `candidateExistedBeforeDownload` を渡し、初回不存在だった保存先へ再試行中に出現した外部ファイルを誤スキップしないよう統一。
- **【P2-09】230 文字以上の長い正常ファイル名での転送失敗を解消 (`FtpTransferEngine.cs`)**: `BuildIndependentLocalTempPath`・`BuildIndependentRemoteTempPath` により通常アップロード／ダウンロード／バックアップ／再バックアップ／復旧退避・エクスポートの全一時ファイル名を元ファイル名から完全独立化（固定 49 文字以下）。さらに `BuildBoundedFileNameWithSuffix` / `BuildBoundedFileNameWithPrefix` でハッシュ・連番・再バックアップ日時付与後も 240 文字以内に収まるよう統一。
- **【P2-10】失敗ジョブ再試行時のローカルフォルダ再探索をバックグラウンド実行化 (`FtpTransferEngine.cs`)**: `RetryFailedItemsAsync` の `EnumerateLocalDirectoryExplicit` を `await Task.Run(..., ct)` へ移し、NAS 等の大量フォルダ再探索中も UI 応答性とキャンセル操作を維持。
- **【P2-11】アンインストール時のユーザーデータ削除と WAL 更新の競合を根絶 (`installer/InstallerEngine.cs`)**: `UninstallCore` で復旧ジャーナル Mutex と所有権マップ Mutex の両方を固定順序で取得し、`Directory.Delete(UserDataDir, recursive: true)` を完全廃止。非保護ファイルのみ個別削除したうえで空フォルダ時のみ `TryDeleteEmptyDirectory` を実行。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を 64件 → 74件へ拡充**。

## [v0.7.15] - 2026-12-07

### Security & Critical Fixes (P1: 2件全件修正)
- **【P1-01】自動再試行によって新規作成ファイルの上書き防止が解除される不具合を修正 (`FtpTransferEngine.cs`)**:
  - `ExecuteJobsAsync` における初回保存先存在確認（`existedAtFirstAttempt = !job.IsUpload && File.Exists(job.LocalPath)`）を `ExecuteWithRetryAsync` の外側へ移動し、通信切断後の自動再試行でも初回の不存在状態を確実に維持。
  - さらに `CommitDownloadedFileAtomically` で `!allowOverwrite` の `File.Move` が外部プロセス競合による保存先衝突で失敗した場合は `NonRetryableTransferException` へ変換し、一時的な FTP 通信障害としての自動再試行を確実に停止。
- **【P1-02】同一バッチ内の衝突回避名が無関係な既存ファイルを上書き・誤スキップする不具合を根絶 (`FtpTransferEngine.cs`)**:
  - `TransferJob` に `IsCollisionAlias` フラグ（後方互換の既定値 `false`）と `IsJobAliasOrTransformedPath` を追加。
  - `EnsureUniqueLocalPath` でも使用済みパス一覧だけでなく `DownloadOwnershipIndex` とディスク上の既存ファイル有無を照合し、所有権未登録の既存ファイルへ衝突する代替名を絶対に採用しないよう修正。
  - 最終確定（`CommitDownloadedFileAtomically`）では変換名・衝突回避別名（`wasTransformed == true`）に対する未登録ファイル上書きを禁止（`!wasTransformed`）し、`IsSameSizeLocalFile` でも変換名・別名に対する未登録ファイルの誤スキップを禁止。

### Fixed & Improved (P2: 4件全件修正 + xUnit 統合回帰テスト 64件へ拡充)
- **【P2-03】古い所有権スナップショットによる同一サイズ誤スキップを根絶 (`FtpTransferEngine.cs`)**: `ShouldSkipSameSizeDownloadLiveVerified` による 2 段階判定を導入。バッチ開始時スナップショットで高速に非スキップを除外しつつ、スキップ候補のみ最新所有権をプロセス間 Mutex 下で再検証してからスキップ確定。
- **【P2-04】アンインストーラー固定名 EXE と復旧メタデータの清掃順序を修正 (`installer/InstallerEngine.cs`)**: `CleanupVerifiedOrphanedTxTempFilesUnlocked` で `FTPDX_Uninstaller.exe` と SHA-256 一致する `._ftpdx_del_<id>.json` を一体管理し、必ず EXE の削除完了を確認した後にのみメタデータを削除（ロック等で EXE が消えない場合はメタデータを保持）。
- **【P2-05】Windows ドライブルート（`C:\`, `D:\`）・UNC 共有ルート（`\server\share\`）のパス正規化を修正 (`FtpTransferEngine.cs`)**: `NormalizeDirectoryPathPreservingRoot`（`Path.TrimEndingDirectorySeparator`）および `EnsureTrailingDirectorySeparator` を導入し、`DownloadPathOwnershipMap.NormalizeLocalKey`・`ResolveDownloadLocalPathWithOwnershipMap`・`ValidateNoReparsePointFromRoot`・`ValidateNoReparsePointInPathHierarchy`・`BuildSafeLocalPath`・`IsPathUnderDirectory` でルート末尾区切り文字を破壊しないよう統一。
- **【P2-06】大量転送時の所有権マップ全件 JSON 保存ボトルネックを Append-Only WAL 方式で解消 (`FtpTransferEngine.cs` / `installer/InstallerEngine.cs`)**: `download_path_map.wal` への O(1) 追記（予約・ロールバック・確定）＋ Mutex 下 stat 検証付きインクリメンタルキャッシュ＋定期アトミックコンパクション（2,000 行ごと）を導入。2 相トランザクション安全性・他プロセス増分同期・自動削除廃止を 100% 維持したまま、ファイルごとの全件 JSON 読込・全件保存を完全排除。アンインストール保護対象にも `download_path_map.wal*` を追加。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を 57件 → 64件へ拡充**（`ExecuteWithRetryAsync` を通した再試行時上書き防止＆競合非リトライ、バッチ内衝突回避名と既存未登録ファイルの保護、他プロセス更新後の 2 段階ライブスキップ検証、`Validate -> Cleanup -> Recover -> Revalidate` 一連のインストール復旧シーケンス、ドライブルート／UNC ルート正規化、20,000 件ベース上での 200 ファイル O(1) WAL コミット＆コンパクション、他プロセス WAL 増分同期＆破損 WAL フェイルクローズを追加）。

## [v0.7.14] - 2026-12-07

### Security & Critical Fixes (P1: 2件全件修正)
- **【P1-01】`..` から始まる正常なファイル名・フォルダ名（`..report.csv`, `..config/app.php` 等）の所有権検証突破を根絶 (`FtpTransferEngine.cs`)**:
  - `ResolveDownloadLocalPathWithOwnershipMap` の `relPath.StartsWith("..")` 判定を厳密な階層脱出判定（`Path.IsPathRooted(relPath) || relPath == ".." || relPath.StartsWith(".." + Path.DirectorySeparatorChar) || relPath.StartsWith(".." + Path.AltDirectorySeparatorChar)`）へ修正し、実際に基準フォルダ外へ脱出する場合も元パスへ戻さず `IOException` でフェイルクローズ停止。
- **【P1-02】NAS 切断・アクセス権限不足による所有権情報の誤削除を根絶 (`FtpTransferEngine.cs`)**:
  - `DownloadPathOwnershipMap.SaveStrictUnlocked` にあった 20,000 件超過時の `!File.Exists(...)` 自動整理を完全廃止。オフラインの NAS や一時アクセス不能ドライブ上の既存ファイル保護情報が削除されるリスクを構造的に排除。

### Fixed & Improved (P2: 5件全件修正 + xUnit 回帰テスト 57件へ拡充)
- **【P2-03】v0.7.12 旧形式の所有権移行を未検証（`Confirmed = false`）とし、新形式でも `Confirmed` を必須検証 (`FtpTransferEngine.cs`)**: `DownloadOwnershipEntry.Confirmed` の既定値を `false` に変更。旧形式移行データによる別ファイル上書き防止を維持しつつ、未確定ファイルに対する誤スキップを防止。新形式 JSON で `Confirmed` が欠落・非 bool の場合は破損としてフェイルクローズ停止。
- **【P2-04】アンインストール時のユーザーデータ削除からダウンロード所有権マップを保護 (`installer/InstallerEngine.cs`)**: `IsProtectedSafetyDataFileName` に `download_path_map.json` および `download_path_map.json.corrupt.*` を追加し、復旧ジャーナルと共通の保護対象として `%AppData%\FTPDX` 配下に保持。
- **【P2-05】大量ダウンロード時の所有権マップ処理を O(1) 逆引き＆バッチ単位 1 回読込へ最適化 (`FtpTransferEngine.cs`)**: `DownloadOwnershipIndex`（正引き＋`ConfirmedPathsBySourceKey` 逆引き辞書）を導入し、`BuildDownloadPreviewAsync`・`DownloadFilteredAsync`・`ScanRecursiveAsync`・`DeduplicateAndResolveDownloadCollisions`・`RetryFailedItemsAsync`・`ExecuteJobsAsync` でファイルごとの全件 JSON 読込と O(N) 走査を排除。
- **【P2-06】アンインストーラー退避処理の全 4 種強制終了状態からの再インストール復旧を確立 (`installer/InstallerEngine.cs`)**: `MatchesDeferredCleanupMetaTempName`（`._ftpdx_del_<32桁Hex>.json.<32桁Hex>.tmp`）を追加し、メタデータ確定後・EXE 移動前クラッシュ時の `FTPDX_Uninstaller.exe` も SHA-256 一致検証で認定。未検証の退避中断ファイル（メタデータ `.tmp` ＋対になる `FTPDX_Uninstaller.exe`）も削除せずユーザー承認で安全隔離可能に。
- **【P2-07】ダウンロード開始後に外部アプリが新規作成した所有権未登録ファイルへの無確認上書きを防止 (`FtpTransferEngine.cs`)**: `ExecuteJobsAsync` で転送開始前の `File.Exists(job.LocalPath)` を記録して `CommitDownloadedFileAtomically` へ渡し、当初不存在だった保存先へ新規ファイルが出現した場合は衝突として別名保存へ分離しつつ `File.Move(..., overwrite: false)` で保護。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を 50件 → 57件へ拡充**（`..report.csv`/`..config` 所有権検証＆実脱出拒否、NAS オフライン 20,000 件超の完全保持、v0.7.12 未確定移行＆`Confirmed` 欠落拒否、アンインストール時の `download_path_map.json` 保護、500 ファイルバッチの JSON 読込 1 回＆O(1) 再利用、退避クラッシュ全 4 状態、転送中新規作成ファイルの非上書き保護を追加）。

## [v0.7.13] - 2026-12-07

### Security & Critical Fixes (P1: 2件全件修正)
- **【P1-01】`DownloadPathOwnershipMap` の異常系フェイルクローズ化＆ 20,000 件超過時の保護情報維持 (`FtpTransferEngine.cs`)**:
  - 所有権マップ（`download_path_map.json`）の破損・読込不能・保存失敗・Mutex 取得タイムアウト時に、空マップや元パスへフォールバックせず確実に例外停止（`.corrupt` 退避＋`NonRetryableTransferException` / `TimeoutException`）するよう刷新。
  - `ResolveDownloadLocalPathWithOwnershipMap` の全代替候補衝突時も元パスへ戻さず `IOException` で安全停止。
  - 20,000 件超過時の自動整理では、ディスク上に実ファイルが存在する保護エントリは一切削除せず、既に削除済みのローカルファイル（`!File.Exists`）のみ整理するよう変更。
- **【P1-02】ダウンロード所有権の 2 相トランザクション確定（予約 → 配置 → 確定）を実装 (`FtpTransferEngine.cs`)**:
  - `DownloadPathOwnershipMap.CommitDownloadedFileAtomically` を導入し、Mutex 排他下で「`Confirmed = false`（`PreviousSourceKey` 保持）の予約保存 → 実ファイル `File.Move` → `Confirmed = true` の確定保存」を一貫実行。`File.Move` 失敗時は予約をロールバックし、`IsSameSizeLocalFile` でも未確定エントリ（`Confirmed == false`）を絶対にスキップしない設計へ統一（v0.7.12 の文字列マップ形式とも後方互換維持）。

### Fixed & Improved (P2: 5件全件修正 + xUnit 回帰テスト 50件へ拡充)
- **【P2-03】同じリモートファイルの再ダウンロード時に別名ファイルが増殖する不具合を解消 (`FtpTransferEngine.cs`)**: `ResolveDownloadLocalPathForDisk` / `DeduplicateAndResolveDownloadCollisions` で完全な所有権マップを参照し、同一リモートファイルが過去に保存した確定済み代替パスを逆引き再利用。
- **【P2-04】プレビュー集計・詳細一覧・実転送のスキップ判定と保存先表示を統一 (`MainForm.cs` / `FtpTransferEngine.cs`)**: `TransferPreviewResult` に `ResourceKey` を保持し、プレビュー詳細一覧でも同一の `IsSameSizeLocalFile(..., resourceKey, ownershipSnapshot)` を使用。フォルダプレビューでも衝突分離先を明示し、実転送の確定時変更も `[保存先変更]` ログへ記録。
- **【P2-05】探索前に消失したローカルフォルダが復元された後に再探索できるよう修正 (`FtpTransferEngine.cs`)**: `PartitionRetryItems` を導入し、再試行時に `Directory.Exists(job.LocalPath)` が成立するアップロードジョブを自動的に `DirectoryScan` へ昇格して再探索。
- **【P2-06】アンインストーラー退避メタデータの先行永続化＆未検証退避ファイルの安全隔離対応 (`installer/InstallerEngine.cs`)**: `TryStageUninstallerForDeferredDelete` で SHA-256 署名付き `.json` メタデータを先にアトミック保存してから EXE を移動する順序へ変更。さらに未検証の孤立 `._ftpdx_del_<32桁Hex>.exe/.json` もユーザー承認のうえで削除せず退避フォルダへ安全隔離可能に。
- **【P2-07 / CI テスト修正】`IsSameSizeLocalFile_DoesNotSkipWhenOwnedByDifferentRemoteFile` の UTF-8 BOM 3 バイト混入（13 バイト vs 10 バイト）を `new UTF8Encoding(false)` へ修正 (`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs`)**。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を 43件 → 50件へ拡充**（マップ破損・Mutex タイムアウト・20,000 件超実ファイル維持・`File.Move` 失敗時ロールバック＆未確定スキップ禁止・同一代替名の再利用・復元フォルダの `DirectoryScan` 昇格・退避前クラッシュ孤立メタデータ検証・未検証退避 EXE 安全隔離を追加）。

## [v0.7.12] - 2026-12-07

### Build Fix (GitHub Actions CI)
- **【CI ビルド修正】`installer/InstallerEngine.cs` の `error CS0103`（`RunKeyPath` / `UninstallKeyPath` 未定義）を修正**: `RealWindowsIntegrationService` 内へ定数定義を復元し、`InstallerEngine` 側の不要な重複定数を削除。
- **【CI 警告修正】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` の `warning xUnit2009` を解消**（`Assert.EndsWith` へ修正）。

### Security & Critical Fixes (P1: 1件修正)
- **【P1-01】別バッチ間のハッシュ付きファイル名衝突・親フォルダ大小文字衝突・同一サイズ誤スキップを根絶 (`FtpTransferEngine.cs`)**:
  - プロセス間 Mutex 保護付きの所有権マップ `DownloadPathOwnershipMap`（`%AppData%\FTPDX\download_path_map.json`）を導入し、ダウンロード済みローカルパスと元の `ResourceKey|RemotePath` の対応を永続管理。
  - `ResolveDownloadLocalPathWithOwnershipMap` で親ディレクトリ階層の大小文字衝突（`/App/config.php` vs `/app/config.php`）および変換後ハッシュ名と通常ファイル名の一致（`data:a.csv` → `data_a_<hash>.csv` vs 実際の `data_a_<hash>.csv`）を検出し、衝突しない保存先へ自動分離。ダウンロード確定直前にも原子的に所有権を確保し、`IsSameSizeLocalFile` でも別リモートファイル由来の誤スキップを防止。

### Fixed & Improved (P2: 7件全件修正 + xUnit 回帰テスト 43件へ拡充)
- **【P2-02】ドラッグ＆ドロップおよび全転送入口でリモート表示有効性（`IsRemoteViewBoundToActiveSession`）とセッション一致を厳格検証 (`MainForm.cs` / `LocalizationManager.cs` / `lang/*.json`)**: `LoadRemoteDirectoryAsync` 開始時点で `_remoteListValid` を即時無効化し、D&D・`ExecuteUploadAsync`・`StartDownloadAsync` すべてで未取得／不一致セッションからの転送を遮断。
- **【P2-03】探索専用 FTP 接続のライフタイムを探索フェーズのみに限定 (`FtpTransferEngine.cs`)**: `DownloadFilteredAsync` の `await using (var scanHolder = ...)` を探索ブロックへ限定し、ダウンロード開始前に接続を確実に解放。
- **【P2-04】アンインストーラー退避失敗時に固定パスへフォールバックしない設計＆署名メタデータ検証を導入 (`installer/InstallerEngine.cs` / `installer/SetupForm.cs`)**: `TryStageUninstallerForDeferredDelete` は改名失敗時に `false` を返して遅延削除を行わず警告案内し、成功時は SHA-256 署名付き `.json` メタデータを併用して所有物と確認できた `._ftpdx_del_<32桁Hex>.exe` のみ操作許可。
- **【P2-05】復旧画面で不存在（`NotFound`）だった本ファイルの確認後新規出現を検知 (`FtpTransferEngine.cs` / `MainForm.cs`)**: `ExpectedCandidateMetadata` へ `ExpectedExistence` を追加し、`NotFound -> Exists` の状態変化を操作前に確実に遮断。
- **【P2-06】探索開始前に移動・削除されたローカルファイルを無報告で除外しないよう修正 (`FtpTransferEngine.cs`)**: `UploadPathsAsync` と `BuildUploadPreviewAsync` 双方の `else` 分岐で `FailedTransferItem` として探索エラーを記録。
- **【P2-07】ダウンロードプレビューの表示保存先（`DestPath`）を衝突解決後の実保存先（`uniqueLocal`）と一致 (`FtpTransferEngine.cs`)**。
- **【P2-08】フォルダ作成の結果確認で通常ファイルをフォルダと誤認しない厳密判定（`RemoteDirectoryExistence` / `CheckRemoteDirectoryExistsStrictlyAsync`）を導入 (`FtpTransferEngine.cs` / `MainForm.cs`)**: 通常ファイル衝突を `FileConflict` としてエラー報告し、UI でも `CreateDirectoryAsync` の戻り値を確認してログ出力。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を 36件 → 43件へ拡充**。

## [v0.7.11] - 2026-12-07

### Build Fix (GitHub Actions CI)
- **【ビルド修正】`FtpTransferEngine.cs` の `error CS0117`（`FtpCapability.MLSD` 未定義）を修正**: FluentFTP 52.1.0 では RFC 3659 準拠の `FtpCapability.MLST` が `MLST`/`MLSD` 双方を表すため、存在しない `FtpCapability.MLSD` 参照を撤去。

### Security & Critical Fixes (P1: 3件全件修正)
- **【P1-01】通常の削除・改名・フォルダ作成命令で通信異常時の無条件自動再実行を廃止 (`FtpTransferEngine.cs`)**:
  - 読み取り専用（`ExecuteBrowseReadWithAutoReconnectAsync`）と変更操作（`ExecuteBrowseMutationLockedAsync` + `FtpSafeMutationExecutor`）を厳格分離。削除・改名中の通信断では命令を自動再送せず、再接続後に3状態存在確認で実状態を検証して安全に報告（改名完了が確認できた場合のみ成功、削除は再作成ファイルの誤削除防止のため再実行禁止）。
- **【P1-02】改名先の存在確認をプロセス間排他ロック取得後に3状態確認で実施 (`FtpTransferEngine.cs` / `MainForm.cs`)**:
  - `RenameAsync` の `PathOperationLock` 取得後に `CheckRemoteItemExistsThreeStateAsync` でファイル・フォルダ両方を検証し、`Exists` / `Unknown` のいずれでも改名を安全中止。
- **【P1-03】別バッチ間のダウンロードファイル名衝突・上書き・誤スキップを根絶 (`FtpTransferEngine.cs`)**:
  - Windows 禁止文字・末尾空白/ドット・予約名による変換が発生したセグメントへ元セグメント由来の決定論的8桁 SHA-256 ハッシュを付与（例: `data:a.csv` → `data_a_<hash1>.csv`、`data?a.csv` → `data_a_<hash2>.csv`）。通常ファイル名は無変換のまま維持しつつ、`ResolveDownloadLocalPathForDisk` により既存ファイルとの大文字・小文字違い衝突も自動分離。

### Fixed & Improved (P2: 9件全件修正 + xUnit 異常系・回帰テスト 36件へ拡充)
- **【P2-04】復旧候補ローカル保存時の完全性検証を強化 (`FtpTransferEngine.cs`)**: ダウンロード前後のリモートサイズ・更新日時と一時ファイル実サイズ・SHA-256 を検証してから最終ファイルへ移動し、マニフェスト保存失敗時は移動ファイルを取り消して整合性を保証。`integrityVerification`・`matchedInspectedSize` も記録。
- **【P2-05】手動復旧操作直前にサーバー上の候補内容変更を検知 (`FtpTransferEngine.cs` / `MainForm.cs`)**: 確認画面で取得した各候補の `Size`・`ModifiedUtc`（`ExpectedCandidateMetadata`）を実行直前にライブ状態と照合し、外部クライアントによる書き換えや消失があれば変更前に安全中止。
- **【P2-06】手動復旧失敗時に画面の古い候補状態を即時無効化＆再取得 (`MainForm.cs`)**: `InvalidateAndRefreshAfterRecoveryFailure` を追加し、失敗時や再取得失敗時に古いボタン操作を確実に無効化。
- **【P2-07】一時ファイル保護によりジャーナルを保持した場合の不要な自動再試行を停止 (`FtpTransferEngine.cs`)**: `UploadFileAtomicSafeAsync` でジャーナルを残存保護した場合は `NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired)` を送出して自動再試行を即停止。
- **【P2-08】接続先・リモート一覧表示・プレビュー・変更操作のセッション整合性を強化 (`MainForm.cs`)**: `_remoteListValid`・`_remoteLoadedSessionId`・`_remoteLoadedPath`・`_isRemoteMutationRunning` を導入。切断時・一覧取得失敗時に表示と操作対象を即時無効化し、プレビュー確認画面と実行先をセッションID＋実パスで厳密一致。
- **【P2-09】再帰探索中の FTP 接続リソース解放漏れを解消 (`FtpTransferEngine.cs`)**: `DisposableConnectionHolder<AsyncFtpClient>` を導入し、再接続で差し替えたクライアントもキャンセル・例外時に確実に破棄。
- **【P2-10】事前バックアップ失敗により未実行となった全ジョブを再試行一覧へ保持 (`FtpTransferEngine.cs` / `MainForm.cs`)**: `BuildAbortedBackupRetryItems` でアップロード・混在ダウンロード対象を探索エラーと合算して返却し、`FinishTransfer` で再試行一覧へ反映。
- **【P2-11】アンインストール後の遅延削除が直後の再インストールに干渉しないよう修正 (`installer/InstallerEngine.cs`)**: 実行中アンインストーラーを一意退避名（`._ftpdx_del_<32桁Hex>.exe`）へ改名してから遅延削除へ渡し、PowerShell スクリプト側でも共通の `Local\FTPDX.Setup.Lock` Mutex を取得。
- **【P2-12】アンインストール時の `install_manifest.txt` および削除対象を `IsAllowedFtpdxDistributionRelativePath` で厳格検証 (`installer/InstallerEngine.cs`)**: 破損・改変マニフェストによる無関係ユーザーファイル削除を完全防止。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を 27件 → 36件へ拡充**（削除／改名の通信切断異常系シミュレーション、別バッチ間のファイル名衝突、候補変更検知、接続ホルダー破棄、バックアップ失敗時ジョブ保持、遅延削除退避＆Mutex、改変マニフェスト防御を追加）。

## [v0.7.10] - 2026-12-07

### Security & Critical Fixes (P1: 2件全件修正)
- **【P1-01】退避カレント(`.ftpdxcur`)自身を復元元にした際の管理情報消失を根絶 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - `UploadRecoveryJournal.PreserveCurrentStagedBeforeOverwrite` を追加し、復元前に現在の本ファイルを新しい `.ftpdxcur` へ退避する際、既存の `StagedCurrentMainRemotePath` が復元元自身であっても必ず `StagedCurrentMainHistory` へ永続保全するよう修正。復元元の参照はリモート切替完了・不在確認後まで絶対に削除されず、SchemaVersion 3 互換性も完全維持。
- **【P1-02】手動復元成功後に元の本ファイルを自動削除せず安全保持する仕様へ統一 (`FtpTransferEngine.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - `ResolveRecoveryRestoreCandidateAsync` で復元成功後に退避した元の本ファイル(`.ftpdxcur`)を自動削除する処理を撤廃し、確認ダイアログの説明どおり復旧候補一覧へ保持する動作へ統一（不要な場合はユーザーが既存の個別削除または「本ファイル採用」から明示的に削除可能）。

### Fixed & Improved (P2: 6件全件修正 + xUnit 回帰テスト 27件へ拡充)
- **【P2-03】復旧処理実行中のダイアログ終了(`×` / `Alt+F4`)・メイン画面操作競合を完全防止 (`MainForm.cs`)**:
  - 復旧ダイアログへ `FormClosing` キャンセル制御と `ControlBox` 無効化を追加し、メイン画面側にも `_isRecoveryOperationRunning` を導入して転送・接続・切断・アプリ終了との排他を統一。
- **【P2-04】手動復旧実行直前の所属・最新状態・リソース一致を原子的に検証 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs` / `MainForm.cs`)**:
  - `TryClaimForManualResolutionStrict` へ `expectedResourceKey`・`expectedUpdatedAtUtc`・`requiredAuxiliaryCandidates` 検証を統合し、別プロセス変更後の古い画面情報や所属外パスの操作を拒否。
- **【P2-05】初回インストール記録書込中断時の 0 バイト・部分書込 `.tmp` からの安全な再インストール復旧を追加 (`installer/InstallerEngine.cs` / `installer/SetupForm.cs`)**:
  - `FindUnverifiedOrphanedTxTempFiles` と `QuarantineUnverifiedTxTempFiles` を新設し、確認不能な一時ファイルを無断削除せずユーザー承認のもと専用退避フォルダへ安全移動してから再インストール可能に。
- **【P2-06】復旧候補ローカル保存マニフェストの実ファイル整合＆逐次更新 (`FtpTransferEngine.cs`)**:
  - `DownloadRecoveryCandidatesToLocalAsync` で実際に保存されたファイルの `actualSize`・`sha256` を計測し、1件保存／失敗ごとに `recovery_export_manifest.json`（`completedAll`・`savedCount`・`failedCount`・`error`）をアトミック更新。
- **【P2-07】一時ファイル転送成功後のサイズ検証失敗時など完全性確認前の異常終了で一時ファイルを誤削除しないよう修正 (`FtpTransferEngine.cs`)**:
  - `tempUploadTransferReturnedSuccess` と `tempConfirmedIncomplete` およびローカル送信元残存確認（`IsLocalSourceStillIntact`）を導入し、不完全と確定した場合以外は本ファイル不在時に一時ファイルを `ManualReviewRequired` として保護。
- **【P2-08】インストール後処理(`CleanupPending`)が未完了のまま次トランザクションへ進む経路を遮断 (`installer/InstallerEngine.cs`)**:
  - `ExecuteWindowsRegistrationAndCleanup(..., throwIfCleanupIncomplete: true)` および `InstallCore` / `UninstallCore` の `._ftpdx_tx.json` 残存ガードにより、前回後処理が完全終了するまで新規トランザクション開始を禁止。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を 22件 → 27件へ拡充**。

## [v0.7.9] - 2026-12-07

### Build Fix (P0: 1件)
- **【P0-01】`installer/InstallerEngine.cs` (`IsVerifiedOrphanedTxTempFile`) の C# 文字列リテラル構文エラーを修正**:
  - エスケープ漏れ・リテラル内改行を解消し、同時に P2-09 の厳密 JSON デシリアライズ検証へ刷新。

### Security & Critical Fixes (P1: 4件全件修正)
- **【P1-02】破損・ハッシュ不一致・世代逆行の復旧ジャーナルをアンインストール時に絶対削除しないよう修正 (`installer/InstallerEngine.cs`)**:
  - `CheckPendingRecoveryJournal` で `SchemaVersion`・`Generation`・`EntriesSha256`（空配列時の実 SHA-256 一致含む）・`recovery_journal.gen` 世代逆行を厳格検証し、さらに `UninstallCore` ではユーザーデータ削除を選択しても復旧ジャーナル関連ファイル（`recovery_journal.json` / `.bak` / `.gen` / `.corrupt.*`）は常に保護対象として除外。
- **【P1-03】ポータブル版等の他 FTPDX インスタンス実行中の共有ユーザーデータ削除を禁止＆共通 Mutex 排他 (`installer/InstallerEngine.cs`)**:
  - `IsAnyFtpdxProcessRunning()` で別パスの FTPDX 起動中を検出して共有 `%AppData%\FTPDX` 削除を拒否し、ジャーナル検証・削除を本体と共通のプロセス間 Mutex（`Local\FTPDX.RecoveryJournal.Lock`）下で実行。
- **【P1-04】手動復旧でユーザーへ明示していない候補ファイルを自動削除しないよう全面改善 (`FtpTransferEngine.cs` / `MainForm.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - 「全ファイルを保持してロック解除」（`ResolveRecoveryKeepAllUnlockAsync`）はサーバー上のファイルを1件も削除せず保護ロックのみ解除。
  - 「選択候補を本ファイルへ復元」（`ResolveRecoveryRestoreCandidateAsync`）も他の既存候補（過去履歴や一時ファイル）を自動削除せず保持し、「本ファイル採用」（`ResolveRecoveryKeepMainAsync`）は確認ダイアログに列挙・承認されたパスのみを削除。
- **【P1-05】自動テストが実 Windows レジストリ・実ショートカットを操作しないよう `IWindowsIntegrationService` を導入 (`installer/InstallerEngine.cs` / `tests/FTPDX.Tests/SafetyAndRecoveryTests.cs`)**:
  - レジストリ（`Run` / `Uninstall`）・ショートカット・プロセス確認を `IWindowsIntegrationService` へ分離し、テストではサンドボックス実装（`FakeWindowsIntegrationService`）を注入して開発者PCの既存環境を一切変更しない設計へ刷新。

### Fixed & Improved (P2: 5件全件修正 + xUnit 自動回帰テスト 22件)
- **【P2-06】候補ファイル単位の復旧管理 UI を実装 (`MainForm.cs` / `FtpTransferEngine.cs`)**: 本ファイル・`.ftpdxold`・`.ftpdxtmp`・`.ftpdxcur` および全 `StagedCurrentMainHistory`（`HIST#1..`）を個別行で一覧表示し、過去履歴の個別復元・個別削除・一括ローカル保存に対応。
- **【P2-07】復旧候補ローカル保存先の衝突・上書きを解消 (`FtpTransferEngine.cs`)**: `DownloadRecoveryCandidatesToLocalAsync` で `FTPDX_Recovery_{yyyyMMdd_HHmmss}_{entryId}_{6桁GUID}` フォルダ＋Windows ファイル名サニタイズ＋`File.Move(..., overwrite: false)`＋`recovery_export_manifest.json` 出力を実装。
- **【P2-08】通常アップロード終了処理（`finally`）での完全な一時ファイル保護を統一 (`FtpTransferEngine.cs`)**: `TempUploaded` / `OldStagedPending` / `OldStagedConfirmed` 等は本ファイルの存在（`IsMainFileConfirmedPresentAsync`）が確認できた場合またはユーザー明示キャンセル時のみ削除し、本ファイル不在・不明時は `ManualReviewRequired` として完全な一時ファイルを保護。
- **【P2-09】孤立一時ファイル `._ftpdx_tx.json.<32桁Hex>.tmp` の厳密判定 (`installer/InstallerEngine.cs`)**: 0バイト・空白のみ・単一キーワード含有ファイルを拒否し、完全な JSON `InstallTransactionRecord` として `SchemaVersion`・`TransactionId`・`State`・`TargetInstallDir` 一致を確認できた場合のみ回収許可。
- **【P2-10】旧版移行などで期待サイズ不明（`ExpectedNewSize < 0`）または実サイズ取得不能な `Swapped` / `OldCleanupPending` 記録では旧退避ファイルを自動削除せず `ManualReviewRequired` へ保護 (`FtpTransferEngine.cs`)**。

## [v0.7.8] - 2026-12-07

### Security & Critical Fixes (P1: 4件全件修正)
- **【P1-01】v0.7.6 / v0.7.7 の正常な復旧ジャーナルを破損扱いしてしまうハッシュ互換性不具合を解消 (`UploadRecoveryJournal.cs`)**:
  - `UploadJournalDocument.CurrentSchemaVersion` を `3` へ更新。v0.7.6 専用固定 DTO（`UploadJournalEntryV2_076`）と v0.7.7 専用固定 DTO（`UploadJournalEntryV2_077`）を用意し、SchemaVersion 2 の `EntriesSha256` を当時の正確なシリアライズ形式で検証してから SchemaVersion 3 へ無損失移行するよう修正。
- **【P1-02】手動復旧の再実行による既存 `.ftpdxcur` 退避ファイル情報の消失を防止 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - `StagedCurrentMainHistory` を追加し、排他保護判定（`EntryBlocksOperation`）へ組み込み。`ResolveRecoveryRestoreOldAsync` の開始前に既存の `.ftpdxcur` がサーバー上に残存していないか厳密確認し、残存時は新しい退避名で上書きせず履歴保全のうえ安全停止。
- **【P1-03】自動復旧で本ファイルの存在を確認せずに一時ファイルを削除してしまう不具合を修正 (`FtpTransferEngine.cs`)**:
  - `RecoverPendingJournalEntriesAsync` で `oldEx == NotFound` や `OldRemotePath` 空の場合でも必ず本ファイルの存在（`mainCheck`）を確認。本ファイル・旧ファイルがともに不在で一時ファイルのみが残存している場合は、不完全な途中ファイルと証明できる場合を除き削除せず `ManualReviewRequired` として保護。
- **【P1-04】アンインストール時のユーザーデータ削除で未解決の復旧ジャーナルが消える不具合を修正 (`installer/InstallerEngine.cs` / `installer/SetupForm.cs`)**:
  - `CheckPendingRecoveryJournal` を追加し、アンインストール確認画面で未解決件数・対象サーバーを警告表示。ユーザーデータ削除が選択されても、未解決または読取不能な `recovery_journal.json` / `.bak` / `.gen` / `.corrupt.*` は削除対象から完全除外して保護。

### Fixed & Improved (P2: 7件全件修正 + xUnit 回帰テスト 21件へ拡充)
- **【P2-05】一時ファイルの期待サイズ不明（`ExpectedNewSize < 0`）での本ファイル昇格復元を禁止 (`FtpTransferEngine.cs` / `MainForm.cs`)**: 期待サイズ記録済みかつ実サイズ一致の場合のみ復元ボタンを有効化し、内容確認用の「候補をローカル保存...」（`DownloadRecoveryCandidateToLocalAsync`）を追加。
- **【P2-06】4種類目の復旧候補 `.ftpdxcur` のライブ状態表示＆手動復元機能を追加 (`FtpTransferEngine.cs` / `MainForm.cs` / `LocalizationManager.cs` / `lang/*.json`)**: `RecoveryRemoteStatus` へ `.ftpdxcur` の存在・サイズ・更新日時・過去履歴を追加し、「退避カレント(.ftpdxcur)から復元」（`ResolveRecoveryRestoreFromStagedCurrentAsync`）と全4候補の完了検証を実装。
- **【P2-07】旧 v0.7.4 / v0.7.5 インストーラー記録の移行後に再復旧できなくなる不具合を修正 (`installer/InstallerEngine.cs`)**: `IsLegacyMigrated` フラグと旧フォルダ名からの `TransactionId` 導出を導入し、`RollbackFailed` 保存後の再実行でもフォルダ名不一致にならないよう修正。
- **【P2-08】現行 SchemaVersion 2 インストーラー記録で全 `BackedUpRelativePaths` の SHA-256 メタデータを必須化 (`installer/InstallerEngine.cs`)**: メタデータ欠落時は読み込み・ロールバックともにフェイルクローズで拒否。
- **【P2-09】新形式の世代サイドカー（`recovery_journal.gen`）が存在する環境での旧配列JSON自動移行を禁止 (`UploadRecoveryJournal.cs`)**: 古いバックアップ配列への巻き戻りによる世代逆行検証突破を遮断。
- **【P2-10】初回トランザクション記録書込途中の強制終了で残留した `._ftpdx_tx.json.<32桁Hex>.tmp` を署名検証のうえ安全回収 (`installer/InstallerEngine.cs`)**。
- **【P2-11】アンインストール開始前に未完了インストールトランザクションを検査・修復するよう修正 (`installer/InstallerEngine.cs`)**: 未完了マーカーや退避フォルダが残ったまま本体だけ消える不整合を防止。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を 15件 → 21件へ拡充**（v0.7.6 / v0.7.7 実ハッシュ互換移行、不正数値／文字列 `State` 拒否、世代サイドカー存在時の旧配列拒否、旧 v0.7.5 マーカーの `RollbackFailed` 再復旧、SHA-256 欠落拒否、孤立 `.tmp` 認識、アンインストール時の未完了修復＆復旧ジャーナル保護を網羅）。

## [v0.7.7] - 2026-12-07

### Security & Critical Fixes (P1: 5件全件修正)
- **【P1-01】手動復旧時に現在の本ファイルを直接削除しない安全退避切替方式へ刷新 (`FtpTransferEngine.cs` / `UploadRecoveryJournal.cs`)**:
  - `ResolveRecoveryRestoreOldAsync` の事前 `DeleteFile` を完全廃止。現在の本ファイルが存在する場合は、まずジャーナルに `ManualRestoreStaging`＋`StagedCurrentMainRemotePath`（`.ftpdxcur`）を永続記録して別名退避→旧ファイル復元→検証→退避削除（切替失敗時は退避カレントをロールバック、中断時は次回接続時に自動復旧）する設計へ統一。本ファイル確認不能（`Unknown`）時は即座に安全中止。
- **【P1-02】「両方保持してロック解除」の実行条件を厳格化＆ライブ状態連動 UI＋「一時ファイルから復元」追加 (`FtpTransferEngine.cs` / `MainForm.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - `ResolveRecoveryKeepBothUnlockAsync` で「本ファイル存在 AND 旧退避ファイル存在」の直前確認を必須化し、一時ファイルしか残っていない状態で唯一のファイルを削除する事故を完全防止。
  - 手動復旧画面の各ボタンを「サーバー状態を確認」で取得した実状態に応じて自動有効／無効化するよう改善し、一時ファイルのみ残存時の安全な「一時ファイル(.ftpdxtmp)から復元」機能を追加。
- **【P1-03】インストール復元不能時のサイレントスキップ＆復旧情報削除を根絶 (`installer/InstallerEngine.cs`)**:
  - 退避時に元ファイルのサイズ・SHA-256（`BackedUpFileMetadata`）を記録し、通常例外時と再起動後で共通の `ExecuteVerifiedRollback` を使用。退避元が不在でも盲目スキップせず復元先の存在＋ハッシュ一致を検証し、復元不能時は `RollbackFailed` として退避フォルダ・マーカーを保持。
- **【P1-04】インストール復旧マーカーの厳格検証 (`installer/InstallerEngine.cs`)**:
  - `TryReadValidatedTransaction` で `SchemaVersion`・定義済み `State`・`TransactionId` と `StageDir`/`RollbackDir` 名の完全紐付け・正当な FTPDX 配布ファイル限定（`IsAllowedFtpdxDistributionRelativePath`）・非空許可リスト・`BackedUp`/`NewlyCreated` の排他整合を必須検証。
- **【P1-05】リモートパスの別表記による排他・復旧保護突破を防止 (`UploadRecoveryJournal.cs`)**:
  - 排他比較専用の `CanonicalizeRemotePathForLockComparison`（`.`・`..`・重複 `//` 解決＋保守的 `OrdinalIgnoreCase` 比較）を導入し、`/app/./config.php`・`/other/../app/config.php`・`/app//config.php`・`/APP/CONFIG.PHP` 等での保護突破を防御（FTP 実送信パスは末尾空白等を含め無改変のまま維持）。

### Fixed & Improved (P2: 7件全件修正 + xUnit 回帰テスト拡充)
- **【P2-06】自動復旧・手動復旧の共通削除確認（`EnsureRemoteFileDeletedStrictAsync`）を導入 (`FtpTransferEngine.cs`)**: 一時ファイルや退避ファイルが `Unknown`（確認不能）の場合は処理済みとみなさず例外送出してジャーナルを保持。
- **【P2-07】`DirectSwapPending` 復旧時および `finally` での一時ファイル誤削除を防止 (`FtpTransferEngine.cs`)**: 本ファイル残存が確定した場合のみ未切替一時ファイルを回収し、切替結果不明・本ファイル不在時は復旧候補の一時ファイルを保護。
- **【P2-08】復旧ジャーナルの SHA-256 必須化・不正 `State` 拒否・破損世代サイドカー検知 (`UploadRecoveryJournal.cs`)**: `EntriesSha256` 空欄や `Generation < 1` や破損した `recovery_journal.gen` を確実に拒否。
- **【P2-09】ステージング作成前に `Preparing` トランザクション記録を永続保存 (`installer/InstallerEngine.cs`)**: 展開途中での強制終了後も正常に自動修復・再インストール可能。
- **【P2-10】新規インストール時に作成したディレクトリ（`NewlyCreatedRelativeDirs`）をロールバック時に空確認削除 (`installer/InstallerEngine.cs`)**: 新規インストール中断後の再インストール拒否を解消。
- **【P2-11】旧 v0.7.4 / v0.7.5 インストール復旧記録の安全な識別・検証・移行（`TryMigrateLegacyV074OrV075Transaction`）を追加 (`installer/InstallerEngine.cs`)**。
- **【P2-12】`Committed` / `Registering` 状態からの復旧時は共通 `ExecuteWindowsRegistrationAndCleanup` で Windows アプリ登録・自動起動・ショートカット登録を再開・完了させてから清掃するよう修正 (`installer/InstallerEngine.cs`)**。
- **【自動回帰テスト拡充】`tests/FTPDX.Tests/SafetyAndRecoveryTests.cs` を 15 テストケースへ拡充**（パス別表記衝突・SHA-256 欠落／世代ファイル破損拒否・`Preparing` 中断修復・新規ロールバック後再インストール・退避欠落フェイルクローズ・旧 v0.7.5 マーカー移行等を網羅）。

## [v0.7.6] - 2026-12-07

### Build Fix (P0: 1件)
- **【P0-01】`UploadRecoveryJournal` から別クラス `FtpTransferEngine` の private メソッド `TryDeleteFile` を呼んでいたコンパイルエラー(CS0103)を修正 (`UploadRecoveryJournal.cs` 独立分離)**:
  - 復旧ジャーナル一式を独立ファイル `UploadRecoveryJournal.cs` へ分離し、専用の一時ファイル削除メソッド `TryDeleteLocalTempFile` を実装。

### Security & Critical Fixes (P1: 8件全件修正)
- **【P1-02】v0.7.4 / v0.7.5 復旧ジャーナルとのバージョン互換性を完全修正 (`UploadRecoveryJournal.cs`)**:
  - `UploadJournalState` の既存値（`0..6`）を v0.7.4 と完全同一に固定し、新規状態は `7` 以降へ配置。さらに `JsonStringEnumConverter`＋`UploadJournalDocument`（`SchemaVersion = 2`・`Generation`・`EntriesSha256`）へ刷新。旧 v0.7.4 配列は自動移行し、数値シフトの恐れがある v0.7.5 旧レコードは誤復元・誤削除を防ぐため自動で `ManualReviewRequired` へ保護。
- **【P1-03】直接リネーム成功後の応答消失とリネーム拒否を厳密分離 (`FtpTransferEngine.cs`)**:
  - 直接リネーム実行前に `DirectSwapPending`＋`ExpectedNewSize` を永続記録し、ジャーナル削除をリネーム `try` ブロック外へ分離。例外時は `VerifyDirectSwapOutcomeAsync` で一時ファイル残存・本ファイル存在・サイズ一致を確認し、一時ファイル残存が確定した場合のみ退避方式へ移行、結果不明なら `CommitStateUnknown` で自動再試行を停止。
- **【P1-04】3状態ロールバック（`RollbackOutcome`: `Restored` / `Failed` / `Unknown`）を実装 (`FtpTransferEngine.cs`)**:
  - 本ファイルの存在だけで復元成功と判定する不具合を解消。`oldEx == Exists && mainEx == NotFound` のみ安全リネームを実行し、実行後に `main == Exists && old == NotFound` および元サイズ一致を確認できた場合のみ `Restored` と判定。`Unknown` 時は `OldRemotePath` を消去せず `ManualReviewRequired` として保持。
- **【P1-05】古い `.bak` ジャーナルへの無条件復元による最新復旧情報の消失を防止 (`UploadRecoveryJournal.cs`)**:
  - 世代サイドカー（`recovery_journal.gen`）と `EntriesSha256` 完全性検証および `File.GetAttributes` 直接確認を導入。メインジャーナルの破損・欠落・世代逆行時は古い `.bak` を無条件採用せず `.corrupt` 退避のうえ安全停止。
- **【P1-06】複数プロセスによる同一ジョブの同時復旧を防止 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - 3状態プロセス生存判定（`Live` / `Dead` / `Unknown`）と、Mutex 内での原子的所有権取得（`TryClaimForRecoveryStrict`）および終了時解放（`ReleaseClaimStrict`）を実装。
- **【P1-07】親フォルダの削除・改名および一時／退避ファイル直接操作による復旧保護突破を完全防御 (`UploadRecoveryJournal.cs` / `FtpTransferEngine.cs`)**:
  - `RemotePath`・`TempRemotePath`・`OldRemotePath`・親ディレクトリ・改名先競合を一括検証する `EntryBlocksOperation` を実装し、`RenameAsync` / `DeleteItemAsync` でも共通のプロセス間操作ロック（`PathOperationLock`）を取得。
- **【P1-08】インストール正常完了後の次回起動時誤ロールバックを根絶 (`installer/InstallerEngine.cs`)**:
  - `InstallTransactionState`（`Preparing` → `Installing` → `Committed` → `Registering` → `CleanupPending` → `Completed` / `RollbackFailed`）を導入。`Committed` 以降に残存した一時フォルダは絶対にロールバックせず清掃のみ再実行。
- **【P1-09】未完了インストール判定の厳格化＆復旧後の再検証 (`installer/InstallerEngine.cs`)**:
  - 単に `._ftpdx_stage_*` があるだけでは正式な未完了トランザクションと認めず、`._ftpdx_tx.json` の `TransactionId`・`TargetInstallDir`・直下パス安全性・許可ファイル一覧を厳格検証。復旧完了後に通常のインストール先検証を再実行。

### Fixed & Improved (P2: 6件全件修正 + xUnit 自動回帰テスト導入)
- **【P2-10 / P2-11】`MLST` / `MLSD` 対応＆管理一時ファイル判定分離による 3 状態存在確認の改善 (`FtpTransferEngine.cs`)**: FTPDX 自身の `.ftpdxtmp` / `.ftpdxold` 回収確認がドットファイル不在で永久 `Unknown` になる不具合を解消しつつ、ユーザー対象ドットファイルの保護を維持。
- **【P2-12】「復旧保留の確認・解決」GUI（`コマンド → 復旧保留の確認・解決...`）を新設 (`MainForm.cs` / `FtpTransferEngine.cs` / `LocalizationManager.cs` / `lang/*.json`)**: 接続時の未解決通知に加え、サーバー実状態のライブ比較・旧ファイル復元・本ファイル採用・両方保持してロック解除を GUI から安全に実行可能。
- **【P2-13】ローカル探索キャンセル時の前方一致バグ（`C:\data` vs `C:\database\x`）を `IsPathUnderDirectory` で修正 (`FtpTransferEngine.cs`)**。
- **【P2-14】誤再送防止用 `SiteKey` とリモート排他・復旧用 `ResourceKey`（接続方式非依存）を分離 (`FtpTransferEngine.cs` / `UploadRecoveryJournal.cs`)**。
- **【P2-15】Windows アプリ一覧登録をトランザクション管理（`Registering` 状態）へ統合し、任意ショートカット作成失敗は警告扱いとして登録不整合を防止 (`installer/InstallerEngine.cs`)**。
- **【自動テスト追加】xUnit 回帰テストプロジェクト `tests/FTPDX.Tests/` を新設し、GitHub Actions（`.github/workflows/build-and-release.yml`）のビルド前自動テストへ組み込み**。

## [v0.7.5] - 2026-12-07

### Security & Critical Fixes (P1: 6件全件修正 + ビルド修正)
- **【P1-01】復旧ジャーナルの厳格永続化＆リモート操作前の事前記録 (`FtpTransferEngine.cs`)**:
  - `UploadRecoveryJournal` の保存／読込失敗の握りつぶし（`catch { }`）を完全撤廃。一時ファイル送信**前**に `TempUploadPending` を永続記録し、保存失敗時はリモート操作を一切開始しない設計へ刷新。さらに正常ジャーナルの `.bak` 世代バックアップと破損ファイル `.corrupt` 退避・復旧を実装し、破損／読込不能を空扱いしないよう厳格化。
- **【P1-02】復旧未完了状態でのジャーナル誤削除を根絶 (`FtpTransferEngine.cs`)**:
  - `RecoverPendingJournalEntriesAsync` で、本ファイル確定・一時ファイル不在確定・退避ファイル処理確定のすべてが検証できた場合のみジャーナルを削除するよう修正。`Unknown` 状態や本ファイル＋退避ファイル併存状態（`ManualReviewRequired`）・切替後の旧ファイル削除失敗（`OldCleanupPending`）時は必ずジャーナルを保持。
- **【P1-03】結果不明・復旧保留時の自動再試行禁止＆対象パス操作ブロック (`FtpTransferEngine.cs`)**:
  - `SafeUploadOutcome`（`Completed` / `RetryableFailure` / `RecoveryRequired` / `CommitStateUnknown`）と `NonRetryableTransferException` を導入し、ロールバック失敗や退避状態不明（3状態 `OldStageConfirmation`）を `ExecuteWithRetryAsync` の自動再試行対象から完全除外。さらに未解決リカバリが残るパスへの再アップロード・リネーム・削除をブロック。
- **【P1-04】複数起動時の復旧ジャーナル排他制御＆他プロセス実行中ジョブ保護 (`FtpTransferEngine.cs`)**:
  - プロセス間 `Mutex`（`Local\FTPDX.RecoveryJournal.Lock`）へ刷新し、各エントリへ `OwnerProcessId` / `OwnerProcessStartUtcTicks` / `OwnerInstanceId` / `OwnerSessionId` を記録。生存中の別 FTPDX プロセスが実行中のジョブには自動復旧が一切干渉せず、同一サイト・同一パスへの同時上書きも原子的にブロック。
- **【P1-05】マニフェスト保存失敗後の再試行による安全確認突破を根絶 (`FtpTransferEngine.cs`)**:
  - `WriteBackupManifestStrict` で `manifest.json` の永続保存に成功した後にのみメモリ上の `Snapshots` を確定するトランザクション方式へ修正し、マニフェスト保存失敗時は `NonRetryableTransferException` で自動再試行も禁止。
- **【P1-06】複数起動時のバックアップ保存先衝突を完全防止 (`FtpTransferEngine.cs`)**:
  - スナップショットフォルダ名を `{yyyyMMdd_HHmmss}_{8桁GUID}` に変更し、同一秒に複数ウィンドウから同時バックアップしても保存先とマニフェストが一切衝突しないよう修正。
- **【ビルド修正】`FtpTransferEngine.cs` の `using System.Text;` / `using System.Diagnostics;` 不足を修正**。

### Fixed & Improved (P2: 9件全件修正)
- **【P2-07】転送中に新規作成されたファイルへの無確認上書きを防止 (`FtpTransferEngine.cs`)**: 初回不存在を既存上書き承認（`approvedForExistingOverwrite`）と分離し、一時ファイル転送完了後・本ファイル切替直前に存在を再確認して新規出現時は上書き確認を実施。
- **【P2-08】メタデータ一部欠落時（サイズまたは更新日時のいずれかが取得不能）および1秒未満含む任意の差異でも安全側に再退避 (`FtpTransferEngine.cs`)**。
- **【P2-09】親ディレクトリ一覧による不存在判定を厳格化 (`FtpTransferEngine.cs`)**: `FtpListOption.AllFiles` を併用し、大文字小文字差異衝突や隠しドットファイル未返却時は `Unknown`（安全側）を返すよう強化。
- **【P2-10】フォルダ条件付きダウンロードの再探索漏れを修正 (`FtpTransferEngine.cs`)**: `TransferJob` に `InsideTargetFolder` を保持し、再試行時に元のフィルタ内部状態を正しく復元。
- **【P2-11】ローカル探索中・リモート探索中・バックアップ中・再探索中のキャンセルでも未実行ジョブを `CanceledItems` として保持し再試行可能に (`FtpTransferEngine.cs` / `MainForm.cs`)**。
- **【P2-12】インストール中の強制終了後に修復可能に (`installer/InstallerEngine.cs` / `installer/SetupForm.cs`)**: `HasIncompleteTransaction` チェックを通常のインストール先検証より前に実行し、`._ftpdx_tx.json` に退避／新規ファイル一覧を逐次永続保存して自動修復（`RecoverIncompleteTransactionUnlocked`）を実施。
- **【P2-13】インストーラー／アンインストーラーの同時実行を共通プロセス間 `Mutex`（`Local\FTPDX.Setup.Lock`）で排他制御 (`installer/InstallerEngine.cs`)**。
- **【P2-14】リパースポイント検査で `File.Exists`/`Directory.Exists` による属性取得スキップを撤廃し、`File.GetAttributes` 直接呼び出しでフェイルクローズ化 (`FtpTransferEngine.cs` / `installer/InstallerEngine.cs`)**。
- **【P2-15】一時ファイルのサイズ取得結果が負の値（`-1` を含むすべて）の場合は確認不能として本ファイル切替を中止 (`FtpTransferEngine.cs`)**。

## [v0.7.4] - 2026-12-07

### Security & Critical Fixes (P1: 6件全件修正)
- **【P1-01】大文字・小文字の異なる FTP アカウントおよび接続方式違いへの誤再送を完全防止 (`FtpTransferEngine.cs` / `MainForm.cs`)**:
  - `BuildSiteKey` でホスト名のみ小文字正規化し、FTP ユーザー名（`Ordinal` 厳密区別）と接続方式（`EncryptionOption`）を含めるよう修正。`_failedItemsBySite` も `StringComparer.Ordinal` へ変更し、空 `SiteKey` を禁止したうえで UI・エンジン双方で一致を必須検証。
- **【P1-02】安全アップロード切替失敗時の既存ファイル消失を防止する永続復旧ジャーナル＆再接続ロールバック (`FtpTransferEngine.cs`)**:
  - `%AppData%\FTPDX\recovery_journal.json` に一時ファイル・退避ファイル・状態（`TempPendingCleanup` / `OldStagedPending` / `OldStagedConfirmed` / `Swapped` / `RollbackPending`）を永続記録。切替や応答消失で通信断が起きても別接続を再確立してロールバック・検証し、即時復旧不能時は次回接続時に `RecoverPendingJournalEntriesAsync` で自動復元・一時ファイル回収を実行。
- **【P1-03】ファイル存在確認不能時の上書き保護突破を解消 (`FtpTransferEngine.cs`)**:
  - `CheckRemoteFileExistsThreeStateAsync` で 550 応答や `SIZE` 非対応を安易に `NotFound` と判定しないよう修正。最も近い既存の親ディレクトリ一覧を取得して対象不在を確定できた場合のみ `NotFound` とし、権限不足や一覧取得不能時はすべて `Unknown`（安全停止）へ厳格化。
- **【P1-04】バックアップ実ファイルと管理情報（`manifest.json` / `transfer_result.json`）の保存領域を完全分離 (`FtpTransferEngine.cs`)**:
  - 実ファイル保存先を `{snapshotDir}\files\...` に分離し、サーバールートに `manifest.json` 等が存在しても上書き衝突しない構造へ刷新。さらにマニフェスト更新の排他ロック（`ManifestSyncRoot`）と衝突管理セット（`UsedBackupLocalPaths`）の共有により、並列再退避時の上書き競合を解消。
- **【P1-05】ドライブルート／UNC 共有ルートからの全親階層リパースポイント検証＆フェイルクローズ化 (`FtpTransferEngine.cs` / `installer/InstallerEngine.cs`)**:
  - 指定ルートより上の親階層も含めて全階層を検証する `ValidateNoReparsePointFromRoot` を導入し、属性取得不能時も安全扱い（`false`）せず例外で安全停止するよう強化。
- **【P1-06】インストール失敗時のロールバック失敗で旧ファイルを削除しないよう修正 (`installer/InstallerEngine.cs` / `installer/SetupForm.cs`)**:
  - ファイル単位で復元成否を記録し、1件でも復元に失敗した場合はロールバックフォルダ（`._ftpdx_rollback_*`）を削除せず場所と原因をユーザーへ通知。さらに未完了トランザクションマーカー（`._ftpdx_tx.json`）でプロセス強制終了後の次回起動時検知を追加。

### Fixed & Improved (P2: 11件全件修正 + P3改善)
- **【P2-07】上書き直前のリモート変更検知を「一時ファイル転送完了後・本ファイル置換直前」へ移動 (`FtpTransferEngine.cs`)**: 大容量アップロード中の外部更新も検知し、メタデータ取得不能時も再退避を実行。
- **【P2-08】バックアップ整合性検証＆マニフェスト保存の必須化 (`FtpTransferEngine.cs`)**: 退避サイズ検証・厳密 SHA-256 計算・マニフェスト保存失敗時の安全中断・`GetListing` フォールバック付き一時ファイルサイズ検証を実装。
- **【P2-09】フォルダ探索失敗とファイル転送失敗を `TransferJobKind`（`FileTransfer` / `DirectoryScan`）で分離 (`FtpTransferEngine.cs` / `MainForm.cs`)**: `RetryFailedItemsAsync` で `DirectoryScan` 失敗をフォルダ再探索から正しく再実行し、アップロード探索失敗時も正確なリモートパスを記録。
- **【P2-10】明示的ディレクトリ走査によるアクセス拒否・探索エラーの完全集計＆プレビュー引き継ぎ (`FtpTransferEngine.cs` / `MainForm.cs`)**: `IgnoreInaccessible = true` を廃止し全フォルダを明示列挙してエラー集計。プレビュー時の `ScanErrors` も実行後の最終結果へ引き継ぐよう修正。
- **【P2-11】キャンセル時の未実行・中断ジョブを再試行可能に (`FtpTransferEngine.cs` / `MainForm.cs`)**: `TransferResult.CanceledItems` を返却し、キャンセル後も成功済みを除いた残り未完了ジョブだけをワンクリックで再開可能に。
- **【P2-12】サーバー取得リモートパスの無改変検証 (`FtpTransferEngine.cs` / `MainForm.cs`)**: `ValidateExactRemotePath` からバックスラッシュ置換を撤廃し、`LoadRemoteDirectoryAsync` もユーザー手入力時のみ正規化するよう分離。
- **【P2-13】`BookmarkManager` の Mutex 取得タイムアウト時にロックなしで保存していた不具合を修正 (`BookmarkManager.cs`)**: 取得失敗時は `TimeoutException` を送出しデータ競合を防止。
- **【P2-14】ローカルフォルダ移動後の失敗ジョブ再試行が可能に (`FtpTransferEngine.cs`)**: 各 `TransferJob` に作成時の `LocalBaseDir` を保持し、再試行時の安全パス検証に元ルートを使用。
- **【P2-15】アンインストール失敗時に `install_manifest.txt` と `FTPDX_Uninstaller.exe` が先に消える不具合を修正 (`installer/InstallerEngine.cs`)**: 全主要ファイルの削除完了確認後にのみマニフェスト・アンインストーラー・アプリ一覧登録を削除するよう順序を厳格化。
- **【P2-16】アップロード途中切断時のリモート一時ファイル（`.ftpdxtmp`）を即時削除＆切断時は次回接続時に自動回収 (`FtpTransferEngine.cs`)**。
- **【P2-17】無関係な既存ファイルを含むフォルダへの誤インストール上書きを禁止 (`installer/InstallerEngine.cs` / `installer/SetupForm.cs`)**: 空フォルダまたは正式な FTPDX インストール先のみ許可。
- **【P3 改善】同期進捗コールバック（`SyncProgress<T>`）による転送完了後バイト二重計上競合の解消、および `THIRD_PARTY_NOTICES.md` の著作権・MIT全文整備＆各 `build*.bat` / GitHub Actions 配布物への同梱対応**。

## [v0.7.3] - 2026-12-07

### Security & Critical Fixes (P1: 6件一括修正)
- **【P1-01】別サーバーへの失敗ファイル誤再送を完全遮断 (`FtpTransferEngine.cs` / `MainForm.cs`)**:
  - `FailedTransferItem` へ `SiteKey` / `Host` / `Port` / `User` / `SessionId` を記録し、失敗リストをサイト別（`_failedItemsBySite`）に管理。切断時は表示リストをクリアし、別サーバー接続中に元の接続先と異なる失敗ジョブの再試行を構造的にブロック。
- **【P1-02】接続中のブックマーク／接続先変更による取り違え誤転送を防止 (`MainForm.cs` / `FtpTransferEngine.cs`)**:
  - 接続中・転送中は接続設定入力欄およびブックマーク切替をロックし、アップロード確認・転送プレビュー・リモート改名・削除確認ダイアログへ**実際の接続先（`user@host:port`）**を明示。バックアップ先サイト名も実際の接続先から決定するよう統一。
- **【P1-03】アップロード通信断による既存ファイル破損を防止するアトミック安全アップロード (`FtpTransferEngine.cs`)**:
  - `UploadFileAtomicSafeAsync` を実装し、一時ファイル（`.<name>.<id>.ftpdxtmp`）へ送信→サイズ整合検証→`Rename` で本ファイルへ切替（直接置換不可サーバーでは `.ftpdxold` 退避＋切替失敗時の自動ロールバック付き）する方式へ刷新。
- **【P1-04】TLS 証明書検証をデフォルト有効化 (`MainForm.cs` / `BookmarkManager.cs` / `FtpTransferEngine.cs` / `FfftpIniMigrator.cs`)**:
  - 新規接続・新規ブックマーク・INI インポート時の `AllowInvalidCert` 既定値を `false`（証明書検証 ON）へ変更（既存保存ブックマークの設定は破壊せず維持）。
- **【P1-05】ジャンクション／シンボリックリンク経由の範囲外書き込みを全経路で防御 (`FtpTransferEngine.cs` / `installer/InstallerEngine.cs`)**:
  - ダウンロード・事前バックアップ・インストーラー／アンインストーラーの全ファイル操作で親階層の `ReparsePoint` を検証する `ValidateNoReparsePointInPathHierarchy` を導入。
- **【P1-06】INI エクスポート時の固定鍵によるパスワード出力リスクを解消 (`MainForm.cs` / `FfftpIniMigrator.cs`)**:
  - INI 出力の既定を「パスワードを含めない」に変更。パスワードを含める場合は任意のマスターパスワード入力を必須化し、FFFTP 既定固定鍵は明示的同意チェック付きの互換モードへ分離。

### Fixed & Improved (P2: 13件 + P3: 4件)
- **【P2-07 / P2-08】バックアップの復元マニフェスト出力＆上書き直前の変更検知・再退避 (`FtpTransferEngine.cs`)**:
  - スナップショットごとに `manifest.json`（元リモートパス・相対退避パス・サイズ・SHA-256・Windows変換有無）および `transfer_result.json` を自動出力。さらに上書き直前にリモート変更有無を再検証し、変更・新規作成を検知した場合は自動再退避を実行。
- **【P2-09】3状態ファイル存在確認 (`RemoteFileExistence`: `Exists` / `NotFound` / `Unknown`)**: サーバー異常・権限エラー等で確認不能な場合に新規ファイルと誤認せず安全停止。
- **【P2-10】探索失敗（550・アクセス拒否・最大階層超過・タイムアウト）を最終エラー件数＆失敗一覧へ正確に反映**。
- **【P2-11】直接選択したルートファイル／フォルダおよびアップロード直前にも `ReparsePoint` 検査を追加**。
- **【P2-12】全ジョブのライフサイクル状態を一元管理 (`JobLifecycleState`)**: キャンセル・認証停止時にもワーカー内中断ジョブや未着手ジョブの消失をゼロ化。
- **【P2-13】正確なリモートパス検証 (`ValidateExactRemotePath`)**: ユーザー入力正規化とサーバー取得パス検証を分離し、末尾空白を含む Linux ファイル名等を改変せず、制御文字（CR/LF/NUL）は黙って除去せず例外拒否。
- **【P2-14】FTPS 再接続・ワーカー接続時の暗号化モード固定**: 確立済み Explicit/Implicit FTPS セッションからの平文ダウングレードを完全遮断。
- **【P2-15】`FluentFTP` を `52.1.0` へ更新**（ソケットタイムアウトクラッシュ修正・存在確認改善・自動再接続改善を取り込み）。
- **【P2-16】通常アップロードのローカルファイル列挙をバックグラウンドスレッド（`Task.Run`）へ移行**し、大量ファイル／NAS 走査時の UI フリーズを解消。
- **【P2-17】複数起動時のブックマーク消失を防止 (`BookmarkManager.cs`)**: プロセス間 `Mutex`（`Local\FTPDX.Bookmarks.Lock`）・保存直前リロード差分マージ（`UpsertAtomic` / `DeleteAtomic` / `ImportAtomic`）・正常 JSON 時のみ `.bak` 更新を実装。
- **【P2-18 / P2-19】インストーラーのステージング＋ロールバック＆アンインストール失敗検知 (`installer/InstallerEngine.cs`)**:
  - ステージング展開→検証→既存ファイル退避→切替→失敗時旧バージョン復元を実装し、`install_manifest.txt` 書き込み失敗もエラー扱い化。
  - アンインストール時の削除失敗を集計し、主要ファイルの削除に失敗した場合は Windows アプリ一覧の登録を維持してエラーを通知。
- **【P3-20 / 21 / 22 / 25】完了時プログレスバー確定反映、`IProgress<FtpProgress>` による大容量転送中のリアルタイム進捗・速度更新、共通 `LogSanitizer` による UI ログ＆エラーログの機密マスキング統一、`THIRD_PARTY_NOTICES.md` 追加**。

## [v0.7.2] - 2026-12-07

### Fixed
- **バックアップ安全中断時・完了時のステータスバー上書き不具合を修正 (`MainForm.cs`)**:
  - `FinishTransfer` 実行直後（エラーダイアログ表示中やリモート再読込中）に 100ms タイマーが進行中ステータス（「事前バックアップ中...」等）で最終ステータスやプログレスバーを上書きしてしまうレース条件を `_isProgressDisplayActive` フラグで解消。
- **リトライ時のバックアップ安全中断で失敗リストが消える不具合を修正 (`MainForm.cs`)**:
  - 「失敗ファイルを再試行」中に事前バックアップが失敗・中断しアップロード未実行となった場合、既存の失敗リスト（`_failedItems`）を空で上書きせずそのまま保持し、原因解消後にすぐ再試行できるよう修正。
- **NAS / UNC ネットワーク共有パス（`\\server\share\...`）をバックアップ先に指定した際の例外を修正 (`FtpTransferEngine.cs` / `MainForm.cs`)**:
  - `DriveInfo` による空き容量チェックをローカル／マップドドライブ文字（`C:\` 等）のみに限定し、UNC 共有フォルダをバックアップ先に指定した場合に `ArgumentException` で失敗する問題を解消。
- **アップロード確認キャンセル時の不要なフォルダ作成を防止 (`MainForm.cs`)**:
  - 確認ダイアログ表示前の事前検証では `Directory.CreateDirectory` を行わず、実際にバックアップを開始するタイミングでのみフォルダを作成するよう修正。
- **並列バックアップ時の重複・大文字小文字衝突による `File.Move` 競合を防止 (`FtpTransferEngine.cs`)**:
  - バックアップ対象をワーカー投入前に `RemotePath` 重複排除＆ `EnsureUniqueLocalPath` で事前確定するよう改善。
- **インストーラー完了画面での言語／テーマ切替時のバッジ誤更新を修正 (`installer/SetupForm.cs`)**:
  - 実行中・完了画面では `RefreshDirectoryStatus` による状態バッジ再判定をスキップするよう修正。

## [v0.7.1] - 2026-12-07

### Fixed & Improved
- **アップロード前自動バックアップの堅牢性強化＆UI/INI整合性修正 (`FtpTransferEngine.cs` / `MainForm.cs` / `FfftpIniMigrator.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - **同一秒内の連続アップロード衝突防止**: 1秒以内に連続してアップロードした場合でも既存スナップショットフォルダと混在しないよう、ミリ秒・連番（`yyyyMMdd_HHmmss_fff`）で自動分離するよう改善。
  - **全件確認未達時の安全中断ガード**: バックアップワーカーが予期せず途中終了し全対象の確認が完了しなかった場合（`checked < total`）も上書き保護のため確実にアップロードを安全中断するよう強化。
  - **保存先未指定時のプレビュー／確認表示を修正**: 「アップロード前バックアップ」が ON のまま保存先フォルダが未入力の状態でプレビューや確認画面を開いた際、誤って「OFF」と表示されていた不具合を「ON（保存先未指定・実行前に選択）」と正確に表示するよう修正。
  - **テーマ統一＆FFFTP INI 移行の完全対応**: バックアップ「参照...」「開く」ボタンを `_neutralButtons` に登録してテーマ切替の統一性を向上。さらに `FfftpIniMigrator` で `FTPDX_EnableUploadBackup` / `FTPDX_UploadBackupDir` の入出力にも対応し、別PC移行時もバックアップ設定を欠損なく引き継げるよう改善。
  - **アプリ内ヘルプ・全 README・設計ドキュメントを最新化**: アプリ内クイックガイド（日英）、`README.md` / `README.en.md` / `README.txt` / `README.en.txt`、および `docs/`（日英全8文書）へ v0.6.4〜v0.7.1 のリッチ高DPIインストーラー・アップロード前自動バックアップ機能・設定スキーマ（`bookmarks.json` / `settings.json`）を完全反映。

## [v0.7.0] - 2026-12-07

### Added
- **アップロード前のサーバー既存ファイル自動バックアップ機能を追加 (`FtpTransferEngine.cs` / `MainForm.cs` / `AppSettings.cs` / `BookmarkManager.cs` / `LocalizationManager.cs` / `lang/*.json`)**:
  - **上書き対象のみ高速並列退避**: 「アップロード前バックアップ」を ON にしてローカル保存先フォルダを指定しておくと、通常アップロード・プレビュー経由アップロード・失敗再試行の直前に、サーバー側に**すでに存在するファイルだけ**を設定ワーカー数（最大 16）で自動ダウンロード退避してからアップロードを実行（新規ファイルは退避スキップし、既存ファイル 0 件なら空フォルダも生成しない）。
  - **サイト別・日時別の世代管理フォルダ構成**: `{バックアップ先ルート}\{ブックマーク名またはホスト名}\{yyyyMMdd_HHmmss}\{リモート相対パス}` へ自動振り分け保存し、既存 `BuildSafeLocalPath` と一時ファイル経由のアトミック保存でパストラバーサルや途中破損を防止。退避フォルダをそのまま再アップロードするだけで元状態へロールバック可能。
  - **安全側フェイルセーフ（退避失敗時は上書き中止）**: 保存先未設定・無効パス・ドライブ空き容量不足（20MB 未満）・退避ダウンロード中のエラーや認証エラー発生時は、サーバー上の既存ファイルを一切上書きせずにアップロードを自動中断し、原因を通知。
  - **設定永続化・ブックマーク個別対応＆UI統合**: 2 段目アクションバーおよび「コマンド」メニューにトグル／フォルダ参照／フォルダを開く操作を追加。`settings.json` への自動保存に加え、ブックマークごとの個別バックアップ設定も保存・復元可能。アップロード確認ダイアログ・転送プレビュー画面・ステータスバー・完了ログへバックアップ状況を明示。

## [v0.6.6] - 2026-12-07

### Fixed
- **`FTPDX_Setup_v0.6.5.exe` が起動直後に無言終了する致命的不具合を修正 (`installer/SetupForm.cs` / `installer/Program.cs`)**:
  - `PillLabel`（`Control` 継承）のコンストラクタ内で `SetStyle(ControlStyles.SupportsTransparentBackColor, true)` より先に `BackColor = Color.Transparent` を設定していたため、`ArgumentException` が発生しフォーム生成前にクラッシュしていた問題を修正。
  - `installer/Program.cs` の `Application.Run(new SetupForm(...))` を `try/catch` で保護し、万一初期化例外が発生した場合も無言終了せずエラーダイアログを表示するよう改善。

## [v0.6.5] - 2026-12-07

### Fixed
- **高 DPI 環境（150%〜200%+ スケーリング）でインストーラーのウィンドウが小さすぎて各要素が見切れる不具合を修正 (`installer/SetupForm.cs`)**:
  - `DeviceDpi` に基づく明示的な DPI スケーリング（`ApplyDpiMetrics` / `FitWindowToContent` / `DpiChanged` 対応）を導入し、ウィンドウサイズ・カード余白・ボタン最小高さ・ベクターアイコン（エンブレム／太陽／三日月／地球／完了チェック）を現在の表示倍率に合わせて自動最適化。
  - ヘッダーのピルバッジ（`PillLabel`）が `TextRenderer.MeasureText` で正確な幅を算出するよう改善し、「新規インストール」等の右端切れを解消。
  - `StepIndicatorBar` のステップ円・余白・接続線を DPI スケール＆実測テキスト幅ベースで描画するよう修正。
  - 全折り返しラベルの `MaximumSize` をウィンドウ幅から動的計算し、フッターボタン（「キャンセル」「インストール開始」）の下切れやセットアップオプション 4 項目の見切れを解消。ウィンドウはリサイズ可能かつ画面作業領域内に収まるよう自動調整（小画面時は `AutoScroll` で安全にスクロール可能）。

## [v0.6.4] - 2026-12-06

### Improved
- **Windows インストーラー／アンインストーラーの UI/UX を全面刷新し、FTPDX 本体とのデザイン統一感を実現 (`installer/SetupForm.cs` / `installer/InstallerEngine.cs`)**:
  - **本体デザインシステム完全踏襲＆Light/Dark テーマ対応**: `ThemeManager` と完全同一の配色パレットを採用。既存 `%AppData%\FTPDX\settings.json` のテーマ設定を自動読込し、ヘッダー右上の太陽／三日月ベクターボタンから Light／Dark テーマ（Windows 10/11 ダークタイトルバー連動）を即時切替可能に。地球アイコンボタンによる日本語／English 即時切替も統一デザインへ刷新。
  - **グラデーションヒーローヘッダー＆ステップインジケーター**: GDI+ ベクター描画の FTPDX エンブレム・角丸バージョンピル（`v0.6.4`）・状態ピル（`新規インストール`／`上書きアップデート`／`アンインストール`）と、現在地がひと目で分かる 3 ステップバー（`設定` → `インストール／アンインストール` → `完了`）を搭載。
  - **カード型レイアウト＆リアルタイム検証**: 「インストール先フォルダカード」（パス妥当性チェック・既存環境自動検出・必要容量＆ドライブ空き容量のリアルタイム表示・既定パス復帰ボタン）と「セットアップオプションカード」（補足説明付き・行全体クリック＆ホバーハイライト対応）の 2 カード構成へ再設計。すべて `TableLayoutPanel` ベースとし、高 DPI 環境や日英切替時の文字切れ・重なりを根絶。
  - **カスタム角丸プログレスバー＆ライブ処理ログ＋専用完了画面**: Windows 標準プログレスバーと完了 `MessageBox` を廃止し、滑らかな角丸グラデーションプログレスバー＋進捗％表示＋タイムスタンプ付き実行ログを備えた実行画面と、緑チェックアイコン・インストール先表示・「インストールフォルダを開く」ボタン・起動チェックボックスを備えたシームレスな完了画面へ刷新。
  - アンインストール時の安全な遅延自己削除（環境変数＋固定 PowerShell スクリプト）およびパス検証・Zip Bomb 防御などのセキュリティ設計をそのまま維持。

## [v0.6.3] - 2026-12-06

### Fixed
- **セットアップ EXE ビルド時の `MSB1001: 不明なスイッチ --no-incremental` エラーを修正 (`build.bat` / `build_installer.bat` / `build_standalone.bat` / `.github/workflows/build-and-release.yml`)**:
  - `dotnet publish` が非対応の `--no-incremental` スイッチを削除し、ビルド直前に `installer\obj` と `installer\bin` の両方をクリーン削除することで、常に最新の `payload.zip` を確実に埋め込んでビルドできるよう修正。
- **`build_installer.bat` の `echo` 行の未エスケープ `&` による `'Portable' is not recognized` エラーを修正**:
  - タイトル表示の `&` を `+` へ変更し、全 `.bat` ファイルの `echo` 行に未エスケープのシェル特殊文字がないことを自動検証。

## [v0.6.2] - 2026-12-06

### Security
- **【高】アンインストーラーのコマンドインジェクション＆`%TEMP%` TOCTOU リスクを根絶 (`installer/InstallerEngine.cs`)**:
  - 一時 `.cmd` ファイル生成および `cmd.exe` 呼び出しを廃止し、絶対パス指定の `System32\WindowsPowerShell\v1.0\powershell.exe` へ環境変数（`FTPDX_CLEANUP_EXE`, `FTPDX_CLEANUP_DIR`）＋固定スクリプト＋`ArgumentList` で渡す方式へ刷新。パスに `& | ^ ! ) ;` 等が含まれていてもコマンドインジェクション不可能に。
- **【高】FTPS 通信の TLS 1.2 / 1.3 強制＆セキュリティ警告を追加 (`FtpTransferEngine.cs`)**:
  - `SslProtocols.Tls12 | SslProtocols.Tls13` を接続およびプロファイル復元時に強制し、脆弱な SSL3 / TLS 1.0 / 1.1 ダウングレードを遮断。平文 FTP 接続や自己署名証明書許可時は接続ログへ警告を明示。
- **【高】ローカルシンボリックリンク／ジャンクション追従による意図外アップロードを防止 (`FtpTransferEngine.cs`)**:
  - アップロード走査・プレビュー時の `EnumerationOptions` へ `AttributesToSkip = FileAttributes.ReparsePoint` を設定し、リンク経由でのフォルダ外ファイル送信や循環ループを防止。
- **【高】FTP CRLF コマンドインジェクション防御＆パストラバーサル多層防御 (`FtpTransferEngine.cs` / `MainForm.cs`)**:
  - `Host`・`User`・全リモートパスおよびフォルダ作成／リネーム入力で制御文字（`\r`, `\n`, `\0` 等）を拒否・除去。
  - `BuildSafeLocalPath` に `Path.GetFullPath` ベースの最終包含アサート検証を追加。
- **【高】インストーラーの誤配置防止・Zip Bomb 防御・リパースポイント保護 (`installer/InstallerEngine.cs`)**:
  - `ValidateInstallDirectory` で引用符・制御文字に加え、`Program Files`・`UserProfile`・`Desktop`・`AppData`・`TEMP` 等の共有フォルダ直下への直接インストールを拒否。
  - `payload.zip` のエントリ数上限（500件）・総展開サイズ上限（500MB）を追加。アンインストール時の `%AppData%\FTPDX` 削除前にリパースポイント判定を行い、リンク先への誤削除を防止。
- **【中】外部ファイル DoS 対策・プロセス起動安全化・エラーログ保護・CI 最小権限化**:
  - INI ファイル上限（10MB）、言語 JSON 上限（2MB・2,000キー・保存先パス包含検証）を追加（`FfftpIniMigrator.cs` / `LocalizationManager.cs`）。
  - `explorer.exe` を絶対パス＋`UseShellExecute = false`＋`ArgumentList` 起動へ変更し、`StartupManager` 書き込み前の実行パス検証を追加（`MainForm.cs` / `StartupManager.cs`）。
  - `error.log` の 1MB 自動ローテーションおよび `PASS` / `password` 文字列の自動マスキングを追加（`Program.cs`）。
  - GitHub Actions を `build`（`contents: read`）とタグ専用 `release`（`contents: write`）へ分離し、最小権限の原則に準拠（`.github/workflows/build-and-release.yml`）。`build*.bat` での一時 `dotnet-install.ps1` 自動削除も追加。

## [v0.6.1] - 2026-12-06

### Fixed
- **【致命的】ビルド時の `installer\obj` キャッシュ残留による `payload.zip` 未更新・不整合を修正 (`build.bat` / `build_installer.bat` / `build_standalone.bat` / GitHub Actions)**:
  - セットアップ EXE ビルド直前に `installer\obj` をクリアし `--no-incremental` を付与することで、最新の `payload.zip` が常に確実に埋め込まれるよう修正。
  - パスに `[` `]` を含むフォルダでも失敗しない `[System.IO.Compression.ZipFile]::CreateFromDirectory` 方式へ変更し、`xcopy` や生成 EXE 存在チェックを追加。
- **【致命的】アンインストール完了画面表示中に遅延削除が先走り `FTPDX_Uninstaller.exe` とフォルダが残る不具合を修正 (`installer/InstallerEngine.cs` / `installer/SetupForm.cs` / `installer/Program.cs`)**:
  - 遅延削除の起動を完了メッセージ表示後（プロセス終了直前）へ変更し、作業フォルダを `%TEMP%` に設定したリトライ付きスクリプトで自身と空フォルダを確実に掃除するよう修正。
- **【重要】`WScript.Shell` COM ショートカット作成の STA スレッド安全性を修正 (`installer/InstallerEngine.cs`)**:
  - `Task.Run`（MTA スレッド）から呼ばれた場合でも専用 STA スレッドで `CreateShortcut` を実行する `CreateShortcutSafeSta` を実装し、環境依存の COM 例外を解消。
- **【重要】インストール先検証・昇格プロセスロック検知・ショートカット整理を強化 (`installer/InstallerEngine.cs`)**:
  - ドライブ直下（`C:\` 等）や Windows システムフォルダ配下への誤インストールをブロックする `ValidateInstallDirectory` を追加。
  - 既存 `FTPDX.exe` に対する `FileShare.None` ロック検査を追加し、権限昇格中の実行プロセスも確実に検知。
  - 言語切替再インストール時に日英アンインストールショートカットが重複残留しないよう整理し、既存ショートカットの追跡情報を保持。

### Improved
- **完全単体 EXE の容量を大幅削減 (`build_standalone.bat` / GitHub Actions)**: `-p:EnableCompressionInSingleFile=true` を有効化し、スタンドアロン版ポータブル＆セットアップ EXE のサイズを約半分へ圧縮。
- **セットアップ GUI・メニュー同期の改善 (`installer/Program.cs` / `installer/SetupForm.cs` / `MainForm.cs`)**: セットアップの未処理例外ハンドラ追加、処理中ボタンのグレーアウト表示、言語切替時の `PerformLayout()`、内蔵ペイロード事前検査、カスタムフォントの `Dispose`、および本体「表示」メニュー展開時の自動起動チェックマーク即時同期を追加。

## [v0.6.0] - 2026-12-06

### Added
- **Windows インストーラー版セットアップ EXE の追加 (`installer/FTPDX.Setup.csproj`)**:
  - 外部ツール（Inno Setup 等）不要、`.NET 8 SDK` のみでビルドできるネイティブ Windows セットアップ＆アンインストーラーを新規実装（日本語／English 自動判別＆ワンクリック切替対応、高DPI対応）。
  - インストール時のチェックオプションを搭載:
    - インストール先フォルダの指定（既定 `%LocalAppData%\Programs\FTPDX`、管理者権限不要）
    - デスクトップショートカットの作成
    - スタートメニューショートカット（本体＋アンインストーラー）の作成
    - **Windows 起動時の自動起動**（`HKCU\Software\Microsoft\Windows\CurrentVersion\Run\FTPDX`）
    - インストール完了後の FTPDX 起動
  - Windows の「設定 → アプリ → インストールされているアプリ」へ正規登録し、安全なアンインストーラー（追跡マニフェストに基づく本体ファイルのみ削除・ユーザー設定／ブックマークの既定保護・空フォルダのみ除去）を搭載。
- **ポータブル版（インストール不要）とインストーラー版の同時ビルド対応 (`build.bat` / `build_installer.bat` / `build_standalone.bat` / GitHub Actions)**:
  - `build.bat`（および `build_installer.bat`）で従来のポータブル版 `dist\FTPDX.exe` とセットアップ版 `dist-installer\FTPDX_Setup_v0.6.0.exe` の両方を自動生成。
  - `build_standalone.bat` で .NET 未導入PC向けの完全単体ポータブル版と完全単体セットアップ版の両方を自動生成。
  - GitHub Actions リリースでもポータブル版 ZIP 2種＋セットアップ EXE 2種の計4アセットを自動公開。
- **アプリ本体のメニューに Windows 自動起動切替を追加 (`StartupManager.cs` / `MainForm.cs`)**:
  - メニュー「`表示 → Windows 起動時に自動起動する`」からインストール後やポータブル利用時でもワンクリックで自動起動の ON/OFF を変更可能。

## [v0.5.3] - 2026-12-06

### Fixed
- **【致命的】起動直後の `NullReferenceException`（`Object reference not set to an instance of an object.`）を修正 (`ThemeManager.cs` / `MainForm.cs`)**:
  - `CheckBoxes = true` の `ListView` へハンドル生成前にアイテムを追加していたため、`Application.Run` 時の `OnHandleCreated` 中に Win32 の `LVN_ITEMCHANGED` 通知が発火し、未登録状態の `Items[index]`・`e.Item`・`CheckedItems` 参照で `NullReferenceException` が発生する不具合を解消。
  - `BufferedListView` で `OnHandleCreated` 中の `OnItemCheck` / `OnItemChecked` を安全に抑止・null ガードし、初回 `LoadLocalDirectory` の実行タイミングをハンドル生成完了後の `Load` イベントへ移動。
  - すべての `ListView.CheckedItems` 参照を null 安全な `Items` 走査へ置換し、`BookmarkManager` の JSON 読み込み時 null フィールド正規化も追加。

### Improved
- **診断ログ出力を追加 (`Program.cs`)**: 万一未処理例外が発生した場合に `%AppData%\FTPDX\error.log` へ完全なスタックトレースを自動記録するように改善。

## [v0.5.2] - 2026-12-06

### Added
- **FFFTP 互換のアップロード時ファイル上書き確認機能 (`FtpTransferEngine.cs` / `MainForm.cs` / `AppSettings.cs`)**:
  - FTP アップロード時にリモートサーバー上に同名ファイルが既に存在する場合、ローカルとリモートのファイルサイズ・更新日時を比較できる **「ファイル上書き確認」ダイアログ** を表示（`上書き` / `スキップ` / `すべてスキップ` / `転送中止`）。
  - **「今後確認なしで上書きする」** チェックボックスを搭載。チェックして上書きすると設定を永続化し、以降のアップロードでは確認なしで上書きを実行。
  - 上部メニュー「`コマンド → アップロード時に上書き確認する`」からいつでも確認の ON/OFF を切り替え可能。
  - 並列ワーカー間の確認ダイアログは `SemaphoreSlim` で直列化し、重複ポップアップを防止しつつ「今後確認なしで上書きする」「すべてスキップ」「転送中止」を全ワーカーへ即時伝播。

### Fixed (データ消失・無断上書き防止の重要修正)
- **【致命的・データ消失防止】ダウンロード時の Windows 大文字小文字／サニタイズ衝突による無断上書き消失を修正 (`FtpTransferEngine.cs`)**:
  - Linux サーバー上の `README.txt` と `readme.txt` 等、Windows 上で同一パスへ解決される複数ファイルを自動検出し、`name (2).ext` へ自動連番して両ファイルを保護（プレビュー・実転送の両方で一貫適用）。
- **【致命的・上書き防止】リモート「名前の変更」時の同名無断上書き消失を修正 (`MainForm.cs` / `FtpTransferEngine.cs`)**:
  - 変更先パスの存在を `RemoteItemExistsAsync` で事前検証し、同名ファイル・フォルダが存在する場合は名前変更をブロックして消失を防止。`.` / `..` 指定もブロック。
- **【重要・データ消失防止】送信元ローカルファイル不在時・同名フォルダ衝突時の安全保護 (`FtpTransferEngine.cs`)**:
  - アップロード前のローカルファイル存在検証（不在時は即エラーとしリモート上書きを防止）、ダウンロード前のローカル同名フォルダ／ファイル衝突検証、および複数パスアップロード時の重複リモートパス警告ログを追加。
- **【重要・誤操作防止】削除・終了確認ダイアログの既定ボタンをすべて安全側（いいえ）に固定 (`MainForm.cs`)**:
  - リモート削除確認・ブックマーク削除確認・転送中終了確認で誤って Enter キーを押しても削除／中断が実行されないよう `MessageBoxDefaultButton.Button2` を明示設定。
- **【重要・設定保護】ブックマーク消失防止のローリング `.bak` バックアップと破損ファイル自動退避 (`BookmarkManager.cs` / `AppSettings.cs`)**:
  - `bookmarks.json` 上書き前に `.bak` へ自動バックアップし、万一破損時は `.corrupt.<時刻>` へ原本を保全しつつ `.bak` から自動復旧。`settings.json` / `bookmarks.json` とも GUID 付き一時ファイルによる安全なアトミック保存へ統一。

## [v0.5.1] - 2026-12-06

### Fixed
- **【重要・UI】フォルダダブルクリック時にチェックが意図せず反転する WinForms 挙動を修正 (`ThemeManager.cs`)**: `BufferedListView` の `WndProc` で `WM_LBUTTONDBLCLK` を処理し、チェックボックス以外の領域をダブルクリックした際の意図しないチェック反転（および反対ペインのチェック自動解除）を完全に防止。親フォルダ `..` へのスペースキー等によるチェックも `OnItemCheck` で未然防止。
- **【重要・D&D】リモートへのドラッグ＆ドロップ時にエクスプローラーが一時フリーズする不具合を修正 (`MainForm.cs`)**: `DragDrop` ハンドラから `BeginInvoke` で非同期実行するように改め、確認ダイアログ表示前に OLE ドロップ処理を即時完了させることでエクスプローラーの応答停止を解消。
- **【中】大規模ローカルフォルダのアップロードプレビュー中スキャン進捗を改善 (`FtpTransferEngine.cs` / `MainForm.cs`)**: `BuildUploadPreviewAsync` に進捗コールバックを追加し、大量ファイル走査中も検出ファイル数と位置をリアルタイム表示。プレビューからそのままアップロード実行時はスキャン済みジョブを再利用し、重複走査を排除（確認ダイアログは引き続き必須表示）。
- **【中】抽出フォルダ一致表示の正確化 (`FtpTransferEngine.cs`)**: プレビューの上位階層 `[フォルダ名]` バッジについて、実際にファイルが存在した抽出フォルダのみ表示するよう修正。
- **【中】接続中の再入防止・ボタン表示・キャンセル表示を改善 (`MainForm.cs`)**: `_isConnecting` ガード追加、長い抽出フォルダ名指定時のダウンロードボタン文字省略（20文字超で `…`）、ドライブ直下（例: `D:\`）のアップロード確認表示修正、中断押下時のボタン即時グレーアウトを追加。

### Improved
- **プレビュー画面の操作性向上 (`MainForm.cs` / `ThemeManager.cs`)**: プレビュー画面のサマリー長文をウィンドウ幅に応じて自動折り返しし、上位階層タブ・ファイル一覧タブともに列クリックによる数値／文字列ソート（`GenericListViewSorter`）に対応。

## [v0.5.0] - 2026-12-06

### Added
- **ローカル／リモート排他チェックによる転送ボタン制御**:
  - 左ペイン（ローカル）にチェックを入れると右ペインのチェックを自動解除し、**アップロードボタンのみ有効化**（ダウンロードボタンは明確にグレーアウト）。
  - 右ペイン（リモート）にチェックを入れると左ペインのチェックを自動解除し、**ダウンロード（抽出DL）ボタンのみ有効化**（アップロードボタンは明確にグレーアウト）。
- **最上位階層ベースの転送「プレビュー」機能**:
  - 「同サイズをスキップ」の隣に **「プレビュー」ボタン** を追加（コマンドメニューからも実行可能）。
  - 実行前にチェック済みの最上位フォルダ／ファイル単位で、対象名（抽出ON時はヒットしたサブフォルダ名も表示）・種類・ファイル数・スキップ予定数・合計サイズ・転送先パスを事前確認可能。詳細タブで個別ファイル一覧（先頭 2,000 件）も閲覧でき、そのまま転送実行も可能（ダウンロードは再スキャンなし）。
- **アップロード実行前の確認ダイアログ**:
  - クリティカルな操作であるアップロード実行時（ボタン・メニュー・右クリック・D&D・プレビューからの実行）に必ず確認ダイアログ（「選択したフォルダやファイルを本当にアップロードしますか？」・既定キャンセル）を表示。ダウンロードは確認なしで即時開始。

### Changed
- **「特定フォルダのみ抽出」の既定を汎用化**: デフォルトでチェック OFF・フォルダ名欄を空欄に変更（`AppSettings` v3 自動マイグレーション対応、`FtpBookmark`・FFFTP INI インポート既定値も統一）。
- **抽出フォルダの複数指定に `/` 等のファイル名禁止文字を採用**: `/`（半角スラッシュ）をはじめファイル名に使えない記号（`/`, `\`, `|`, `:`, `*`, `?`, `<`, `>`）および従来の `,`, `;`, `、` で複数フォルダを指定可能に（例: `data/images/logs`）。

## [v0.4.1] - 2026-12-06

### Fixed
- **起動直後の接続状態バッジ空白不具合を修正 (`MainForm.cs`)**: ハンドル生成前（コンストラクタ内）の `UpdateConnectionBadge` 呼び出しが `!IsHandleCreated` でスキップされていた問題を修正し、初回表示時から「● 未接続」および下部ステータスが正しく表示されるように修正。
- **「言語リストを再読込」の即時UI反映を修正 (`MainForm.cs`)**: 外部 JSON 言語ファイル編集後の再読込時にメニューだけでなく全画面へ即時反映するよう修正。
- **多言語管理のスレッド安全性と入力防御を強化 (`LocalizationManager.cs`)**: 不変スナップショット差し替え方式によるスレッドセーフ化、`strings` 空の壊れた JSON の除外、および `CON`/`NUL` 等 Windows 予約デバイス名の言語コード拒否を追加。
- **FTP転送エンジンのエッジケース不具合を修正 (`FtpTransferEngine.cs`)**:
  - `CON.tar.gz` 等の複数ドット付き Windows 予約デバイス名を先頭ドット前で正しく安全化。
  - `LIST` 応答でサイズ `-1` を返すサーバーでも、ダウンロード完了後の実ファイルサイズから転送量・速度を正確に集計。
  - チャネル投入時の開始直後キャンセル耐性（`TryWrite`）およびアップロード走査時のアクセス不能ファイル個別保護を追加。
- **ブックマーク保存時の左ペイン再読込とトランザクション安全性を修正 (`MainForm.cs`)**: 同一ローカルフォルダへの無駄な再読込によるチェック解除を防ぎ、保存・削除・INI全置換はディスク書き込み成功後のみメモリ状態へ反映するよう修正。
- **システムフォルダ閲覧時の権限エラーを回避 (`MainForm.cs`)**: ローカル一覧読込へ `EnumerationOptions { IgnoreInaccessible = true }` を適用。

### Improved
- **高DPIアイコン描画・即時設定保存・メニュー状態完全同期 (`ThemeManager.cs` / `MainForm.cs`)**:
  - 太陽・月・地球アイコンを `DeviceDpi` に応じてスケーリング描画（`DpiChanged` 再描画対応）。
  - 太陽／月切替時の `settings.json` 即時保存、`StatusStrip` ダークモード配色およびメニューチェックマーク配色を補完。
  - 接続・転送状態に合わせて上部メニュー全項目の `Enabled` 状態をツールバーと完全同期。

## [v0.4.0] - 2026-12-06

### Added
- **上部メニューバーに太陽／月アイコンのテーマ切替ボタンを追加**:
  - メニューバー右端に GDI+ 描画の **太陽（ライトモード）**・**月（ダークモード）** アイコンボタンを配置し、現在のアクティブ状態をハイライト表示しながらワンクリックで直感的に切り替え可能に。
- **日本語・English のライブ言語切替＆外部 JSON 言語ファイル追加機能 (`LocalizationManager.cs`)**:
  - 上部メニューバー右端に **地球アイコン** の言語メニューを配置し、再起動なしで全画面・メニュー・ダイアログ・列ヘッダ・ツールチップを即時切替可能に。
  - 「言語ファイルを追加 (JSON)...」「言語テンプレートを出力 (JSON)...」「言語フォルダを開く」「言語リストを再読込」を実装。JSON ファイルをアップロード（または `lang/` フォルダへ配置）するだけで任意の言語を簡単に追加可能。
  - `lang/ja.json`・`lang/en.json`・`lang/README.txt` を同梱し、ビルドおよび GitHub Releases へ自動パッケージ化。
- **ドキュメント・マニュアル・更新履歴の日本語／English 切替対応**:
  - `README.md` / `README.en.md`、`README.txt` / `README.en.txt`、`CHANGELOG.md` / `CHANGELOG.en.md`、`CONTRIBUTING.md` / `CONTRIBUTING.en.md`、および `docs/` と `docs/en/` の全仕様書に相互言語切替リンクを整備。

### Improved
- **ソート・件数集計の言語非依存化**: `FileListSorter` およびペイン集計ロジックをアイコン／タグ判定へ変更し、どの言語へ切り替えてもフォルダ優先ソートと件数表示が正確に動作するよう改善。

## [v0.3.2] - 2026-12-06

### Added
- **FTP ブックマークの前方一致検索機能を追加**:
  - `BookmarkManager.FilterByPrefix` を実装（優先度: 表示名 → FFFTP グループ配下ホスト名 → ホストアドレス）。
  - 専用の前方一致検索欄（`Ctrl+B`）・件数インジケータ・`Enter` 即適用・`↓` キー展開・`Esc` 解除、プルダウン自体の前方一致サジェスト＆動的幅調整を追加。

## [v0.3.1] - 2026-12-06

### Fixed
- `MainForm.cs` の文字列リテラル生改行（CS1010 ビルドエラー）9箇所を修正。
- `FfftpIniMigrator.cs` の平文パスワード誤検知・UNC パス破損・INI 内同名ホスト重複欠損を修正。
- カスタムマスターパスワード誤入力時の再試行（最大3回）、FFFTP 起動中の共有読み取り（`FileShare.ReadWrite`）、UTF-16LE 復号検証を追加。

## [v0.3.0] - 2026-12-06

### Added
- **FFFTP 互換 INI 設定移行機能 (`FfftpIniMigrator.cs`)**: FFFTP の INI（`ffftp.ini`）からのインポート（文字コード自動判別・グループ階層対応・`0C`/`0A` パスワード復号・DPAPI 再暗号化）および FFFTP 互換 INI エクスポートを実装。

## [v0.2.0] - 2026-12-06

### Added
- **ローカルペインへのエクスプローラー フォルダD&D指定に対応 (FFFTP互換)**: 左ペイン全域へフォルダをドロップしてダウンロード先／アップロード元を即指定可能に。

## [v0.1.4] - 2026-12-06

### Fixed & Changed
- 高DPI環境でのボタン・ラベル文字切れを全面解消（`AutoScaleMode.Dpi`・`AutoSize` 化）。
- ライトモードをデフォルト化し、メニューバー・2ペイン・`..` 親移動・16×16アイコンを備えた FFFTP ライク UI/UX へ刷新。

## [v0.1.3] - 2026-12-06

### Fixed
- 起動時の `SplitContainer`（`SplitterDistance`）致命的例外を修正。`ProgressBar` 境界保護とスペース含みパスのエクスプローラー起動を修正。

## [v0.1.2] - 2026-12-06

### Added & Fixed
- `build.bat` / `build_standalone.bat` に OS アーキテクチャ自動判別＋`.NET 8 SDK` 自動インストール（`winget` / `dotnet-install.ps1`）を追加。
- `push_to_github.bat` を既存 GitHub リポジトリ自動同期対応＋安全な `goto` 制御へ改修。

## [v0.1.1] - 2026-12-05

### Fixed & Improved
- `ListView` の $O(N \log N)$ 一括描画化、`FtpProfile` 再利用、探索リトライ＆循環防止、スキップ件数分離、`.ftpdxtmp` 専用拡張子、Windows 予約名対策、キーボードショートカットを実装。

## [v0.1.0] - 2026-12-05

### Added
- **FTPDX** 初回リリース（C# / .NET 8 WinForms 並列 FTP/FTPS クライアント）。
