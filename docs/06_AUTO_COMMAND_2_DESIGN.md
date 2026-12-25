# FTPDX v2.6.13 Auto-Command 2.0 設計書

## 1. 概要と目的
**Auto-Command 2.0** は、Auto-Recovery 2.1 で確立したデータ保護・安全性（ジャーナル Schema 13・保全マニフェスト Schema 3・安全な二段階切替・自動バックアップ・誤アップロード防止）を一切犠牲にすることなく、不要な通信コマンド発行回数とネットワーク往復回数（RTT）を構造的に削減する共通最適化基盤です（既定 ON・UI/設定から OFF 切替可能）。

## 2. 8つの最適化コンポーネント（`src/FTPDX.Core/AutoCommand2Engine.cs`）
1. **Command Deduplication（重複コマンド排除）**: 同一切替工程内での `EXIST` / `SIZE` / `MDTM` / `MLST` の重複発行を統合し、単一往復の `ProbeRemoteFileMetadataAtomicAsync()`（FTP `MLST`・SFTP `LSTAT`・WebDAV `PROPFIND Depth:0`・S3 `HEAD`）で存在・種別・サイズ・更新日時を一括取得します。
2. **Command Coalescing（Single-Flight 同時問い合わせ統合）**: `SingleFlightCoalescer<TKey, TValue>` により複数ワーカーの同一親フォルダ一覧・フォルダ確認・メタデータ照会を 1 回へ統合。1 ワーカーのキャンセルが他ワーカーを停止させず、エラーは非キャッシュ、進行中の書込変更は `InvalidateKey()` により鮮度不一致としてキャッシュ汚染を防止します。
3. **Smart Metadata Cache（有界容量 LRU キャッシュ）**: `BoundedSmartMetadataCache`（既定上限 4,096 フォルダ / 100,000 エントリ）により、ホスト・ポート・アカウント・プロトコル・`ResourceKey`・`SiteKey`・接続世代・WebDAV ベースパス・S3 バケット・リモートパスで厳密分離。書込・削除・リネーム・フォルダ作成・切断・再接続時に即時無効化します。
4. **Capability Optimization（サーバー機能キャッシュ）**: `SiteCapabilityRegistry` で接続世代単位の非対応コマンド（`MLST`・`HASH SHA-256`・`XSHA256` 等）を記憶。`550`（ファイル不在・権限不足）や `4xx` 一時障害は絶対に非対応と誤認しません。
5. **PreSwap Optimization（切替前確認の効率化）**: `RunPreSwapApprovalAndVerifyMainAsync()` と `VerifyOrRebackupBeforeOverwriteAsync()` を単一往復プローブへ統合し、直後の二段階退避前サイズ再取得および 3 RTT バックアップ確認（`EXIST` + `SIZE` + `MDTM`）を 1 RTT へ圧縮します。
6. **Connection Optimization（接続再利用の可視化と安全な管理）**: 既存の `IdleFtpConnectionPool` と PreScan 接続再利用のテレメトリ連携を強化し、プロトコル・TLS ダウングレードや非標準パイプライン化は行いません。
7. **Adaptive Command Optimization（通信環境への自動適応）**: `AdaptiveCommandPolicy.Evaluate()` が実測 RTT・親フォルダ当たりファイル密度・サーバー機能・失敗率から「バッチ一覧共有＋Single-Flight」と「個別統合プローブ」を自動選択します。
8. **Performance Intelligence（実測ベースの性能計測）**: `FtpWireTelemetryLogger` と `TransferPerformanceMonitor` により、コマンド種別別の発行数・平均／累積応答時間・5xx コマンド:コード別内訳・重複削減数・同時統合数・キャッシュヒット率・必須最新安全確認数を実測値のみでレポート（テキスト・JSON・AI 診断ログ）出力します。

## 3. 通信コマンド分類（削減・統合 vs 安全性維持のため非削減）

| 処理フェーズ | v2.3 系（従来） | v2.6.13 Auto-Command 2.0 ON | 削減・統合の根拠 |
| :--- | :--- | :--- | :--- |
| **事前存在確認（上書き一括時）** | ファイルごとに `EXIST` (`MLST`/LIST) + `SIZE` | Smart Metadata Cache ヒットで **0 RTT**（サイズも引継） | PreScan 取得済みの構造化一覧を再利用（大小文字衝突・ドット不可視時はライブ検証へフォールバック） |
| **バックアップ直前検証 (`VerifyOrRebackup`)** | `EXIST` + `SIZE` + `MDTM`（**3 RTT**） | `ProbeRemoteFileMetadataAtomicAsync`（**1 RTT**） | 単一 `MLST` / `LSTAT` / `PROPFIND` / `HEAD` で全属性を同時確定 |
| **PreSwap 承認＋二段階退避前サイズ確認** | `CheckMainExists` + `GetVerifiedRemoteSize`（**2+ RTT**） | 単一 `ProbeMainMetadataAtomicAsync` のサイズを引継（**1 RTT**） | 同一切替ステップ直前の最新プローブ結果を再利用 |
| **個別上書き承認メタデータ確認** | `SIZE` + `MDTM` + `HASH`（**3+ RTT**、非対応時 5xx） | 単一プローブ 1 RTT + 非対応 `HASH` 省略（**1 RTT**） | `SiteCapabilityRegistry` により確認済み非対応コマンドの 5xx 往復を排除 |
| **ダウンロード同サイズスキップ確認** | ファイルごとに `TryGetVerifiedRemoteFileSize`（N RTT） | Single-Flight 親一覧共有＋Smart Metadata Cache（**1 RTT / 親フォルダ**） | 複数ワーカーの同一親フォルダ照会を 1 回へ統合（所有権・厳格保護は維持） |
| **最終切替直前の MAIN 不在確認 (`EnsureMainStillAbsent`)** | ライブ確認（必須） | **変更なし（毎回ライブ確認・削減禁止）** | 第三者の新規ファイル出現に対する無確認上書き防止のため必須 |
| **公開直後のサイズ確認 (`PostPublishVerify`)** | ライブ確認（必須） | **変更なし（毎回ライブ確認・削減禁止）** | 短縮アップロード検知・プレフィックス検証・自動ロールバックのため必須 |
| **削除・復元前の保全／バックアップ検証ガード** | 厳格検証（必須） | **変更なし（キャッシュ不使用・削減禁止）** | データ消失防止のため毎回ローカル実ファイル SHA-256 を検証 |
| **ジャーナル／WAL 永続化順序** | Schema 13 原子的永続化 | **変更なし（Schema 13 / マニフェスト Schema 3 維持）** | クラッシュ後の完全復旧保証のため必須 |

## 4. プロトコル別・方向別実装状況

| プロトコル | アップロード最適化 | ダウンロード最適化 | 統合 1-RTT プローブ |
| :--- | :--- | :--- | :--- |
| **FTP / FTPS** | 生 `MLST` 統合プローブ・NoCheck TEMP・PreScan Smart Cache・Capability スキップ・コマンド別ワイヤー計測 | Single-Flight 親一覧統合・Smart Metadata Cache・コマンド別ワイヤー計測 | 生 `MLST` (`type` / `size` / `modify`) |
| **SFTP** | 1-RTT `SFTP_LSTAT` 統合プローブ（親 LIST 排除・シンボリックリンク保護維持）・PreSwap 統合 | Single-Flight 親一覧統合・Smart Metadata Cache | `ISftpClient.GetAsync` (`LSTAT`) |
| **WebDAV** | 1-RTT `PROPFIND Depth:0` 統合プローブ・PreSwap 統合・ベースパス分離キャッシュ | Single-Flight 親一覧統合・Smart Metadata Cache | `PropfindSingleDetailedAsync` |
| **Amazon S3** | 1-RTT `S3_HEAD` 統合プローブ・PreSwap 統合・バケット分離キャッシュ | バケット分離 Smart Metadata Cache・必須ライブフォールバック | `HeadObjectAsync` (+ 不在時のみプレフィックス衝突確認) |

## 5. 残存ボトルネックと v2.6.13 以降の改善候補
1. **二段階切替時の `EnsureTempReadyBeforeSwapAsync` 2 回実行の精査**: 既存ファイル上書きで直接切替をスキップする場合、バックアップ再退避を伴わない経路での TEMP 再検証の統合可否を実機ログで評価する余地があります。
2. **ジャーナルバッチ書込（WAL グループコミット）**: 高速回線・高並列時のローカルディスク `Flush(true)` 競合（前回実機ログ 38.654s 累積）は、耐障害性不変条件を保ったまま I/O ロック競合を緩和する研究余地があります。
3. **実機 WAN ベンチマークによる定量的チューニング**: `benchmarks/` 同梱スクリプトを用いて、通常 534 ファイルおよび 1,000〜10,000 ファイル環境（RTT 0〜200ms）で FileZilla / WinSCP / FFFTP との実測比較を実施し、AdaptiveCommandPolicy の閾値を最適化します。

## 6. v2.6.13 安全性確立・計測精度強化の更新点
- **P1-01（退避直前の最新統合プローブ化）**: 旧ファイル退避 (`MAIN -> OLD`) 直前に必ず最新の `ProbeMainMetadataAtomicAsync()` を実行し、過去プローブ結果の再利用を廃止。存在・通常ファイル種別・最新サイズを 1 RTT で検証し、途中ディレクトリ化やサイズ変化を確実に検知。
- **P1-02（ダウンロード最終スキップの最新確認強制）**: `ShouldSkipSameSizeDownloadWithLiveRemoteSizeAsync` でキャッシュサイズを一切返却せず、1 RTT の最新ライブプローブで存在・通常ファイル種別・最新サイズを毎回確認。
- **P2-01（Windows 版 OFF 設定永続化）**: `MainForm.cs` 起動時の `ApplyTransferSettings(_settings)` 適用・保存漏れ修正・`_chkAutoPipeline` イベントからの不要コード除去により Windows/macOS/Linux の設定動作を統一。
- **P2-02（原子的世代検証キャッシュ・全操作無効化・Single-Flight 接続寿命保護）**: `CaptureStoreToken()`＋`TryStoreDirectoryListingIfVersionMatches()`・`ClearAll()` エポック・`bindLeaderLifetime` による先行ワーカー中断時の接続競合防止・転送バッチ単位キャッシュ隔離・手動削除／リネーム／フォルダ作成／再読込／復旧／再接続時の無効化を実装。
- **P2-03（MLST `modify` 解析）**: RFC 3659 UTC 時刻＋小数秒を `ParseRawMlstReply()` で解析し、MLST 応答のみで必要属性が揃う場合の不要な `MDTM` 発行を排除。
- **P2-04（Adaptive Command Optimization 実反映）**: 実サーバーの構造化一覧対応（`DetectActiveServerStructuredListingSupport`）・ディレクトリ規模を判定へ反映し、`PreferDirectoryListingPreScan` を実際の PreScan 実行可否および `DirectoryEnsureCoalescer` へ接続。
- **P2-05（実送信コマンド数・応答数・完了応答数の厳密分離）**: `WireCommandObservation` により `STOR` (`150`+`226`) 等を `SentCount=1, ReplyCount=2, FinalReplyCount=1` として正確計上、未応答失敗コマンドも `SentCount` へ含め、バッチ単位キャッシュ統計と OFF 時非計上を徹底。
- **P2-06（実測 WAN ベンチマークエンジン）**: `FTPDX_BENCH_RUN=1` 連携により、RTT 0/1/10/30/50/100/200ms・534/1,000/10,000 ファイル条件で実転送時間・実測 RTT・サーバー受信コマンド数・files/s・MiB/s・SHA-256 一致率を CSV/JSON へ直接出力。

## 7. v2.6.13 安定化・計測精度強化・再帰不具合修正
- **追加重大修正（`RemoteStorageClients.cs`）**: `SftpRemoteStorageClient` / `WebDavRemoteStorageClient` / `S3RemoteStorageClient` の `EmitNonFtpProbeObservation()` 自己再帰（`StackOverflowException`）を解消し、各詳細オブザーバ呼び出しへ修正。
- **P2-01（Single-Flight 接続隔離と鮮度検証）**: `SingleFlightCoalescer` の `onLeaderAbandonedWhileRunning` 経由で有限待機時間内に終了確認できない接続を `QuarantineClientUntilCompleted()` で隔離し、プール返却・早期 `Dispose` を防止（完了後に非同期破棄）。`DirectoryEnsureCoalescer` の `isStillFresh` を判定へ反映。
- **P2-02（巨大単一フォルダ拒否・管理辞書上限・バッチ無効化連携）**: `_maxTotalEntries` 超の単一フォルダ一覧を格納拒否し、変更世代辞書 `_dirMutationVersions` にも上限（既定 `16,384` 件＋`_versionEvictionEpoch`）を設定。PreScan の `CacheVersionToken` を取得開始前にキャプチャし、アクティブなバッチキャッシュをエンジン側で追跡・無効化。
- **P2-03（Adaptive Command Optimization 接続）**: PreScan 判定前に観測済み RTT（`_browseClient` / 再利用接続）と直近失敗率を参照し、`ActualStrategyExecuted` / `ActualPreScanExecuted` を診断出力。未使用フラグ `EnableDownloadMetadataCaching` を整理。
- **P2-04（計測範囲・合成コード・S3 HEAD+Prefix 分離）**: `WireCommandObservation` に `IsSyntheticStatusCode` と `Phase`（`PreScan`/`Backup`/`Transfer`）を追加し、S3 `HEAD` + `PrefixHasAnyObjectAsync` を `S3_LIST_PREFIX` 別計測かつ `FromSingleAtomicCommand=false` に修正。
- **P2-05（ベンチマーク拡張）**: `MeasureControlNoopRttMsAsync()`（純粋 `NOOP` RTT、失敗時 `null`/`unmeasured`）、`NewUpload`/`OverwriteUpload`/`NewDownload`/`OverwriteDownload`、Backup ON/OFF、工程別計測、5 回反復 `median`/`min`/`max`/`spread` 集計を追加（`benchmarks/run_ftpdx_v2613_benchmark.ps1`/`.sh`）。

## 8. v2.6.13 新旧キャッシュ統合・省メモリ計測・長時間ベンチマーク対応
- **P2-01（新旧キャッシュ統合・上限厳守）**: `UploadBatchOptimizationContext` の内部バックエンドを `BoundedSmartMetadataCache` へ統合し、新旧キャッシュ間のメタデータ二重保持を撤廃。単一 100,000 件超の巨大フォルダは新旧双方で格納拒否し、個別ライブ検証へ安全フォールバック。
- **P2-02（サイト全体・サブツリー・Single-Flight 無効化統一）**: `UploadBatchOptimizationContext.InvalidateAll()` / `InvalidateSubtree()`、`BoundedSmartMetadataCache.InvalidateSubtree()`、およびアクティブ `AutoCommand2SessionContext` 追跡を追加。PreScan 開始前から旧キャッシュを登録・トークン検証し、ディレクトリ削除／改名時の子階層無効化と Single-Flight 鮮度失効を統一。
- **P2-03（PreScan 前の観測ディレクトリ規模活用）**: 有界容量（1,024 件）・TTL 15 分の `SiteDirectoryScaleCache` を追加し、巨大フォルダ格納拒否時も含めて観測規模・一覧取得時間を記録。次回 PreScan 実行前に大規模疎フォルダの一覧取得を回避し、`scale:unknown` と既知規模を区別。
- **P2-04（O(コマンド種別) ストリーミング集計・S3 Prefix 失敗分離）**: PreScan / Backup のイベント蓄積 `ConcurrentQueue` を廃止し、`StreamingWireTelemetryAggregator` による定数メモリ集計へ置換。S3 `HEAD` 404 後の `PrefixHasAnyObjectAsync()` 失敗を `S3_LIST_PREFIX` として独立計上し、`S3_HEAD` の二重計上を解消。
- **P2-05（長時間ベンチマーク対応・逐次保存）**: `StartMiniLoopbackFtpServer` の 120 秒固定制限を分離し、本格ベンチマークでは自動算出または `FTPDX_BENCH_TIMEOUT_SECONDS` 指定の制限時間を使用。1 試行ごとに CSV/JSON を逐次保存し、対象外バックアップは `N/A`/`null`、模擬遅延込み `MeasuredNoopResponseMs` とメモリ使用量（`PeakWorkingSetMiB`）を記録。

## 9. v2.6.13 残存競合解消・ベンチマーク異常時精度確立
- **P2-01（巨大フォルダ拒否時の構造化世代判定）**: `MetadataCacheStoreOutcome`（`Stored` / `OversizedFresh` / `StaleGeneration`）と `TryStoreDirectoryListingWithOutcome()` を導入し、100,000 件超の巨大一覧であっても必ずロック内で世代トークン・接続世代を先に検証。`onAcceptedLocked` により `_ensuredDirGenerations` 更新とキャッシュ無効化を同一ロック下で原子実行し、累積カウンター参照によるワーカー間混同と確認済みフラグ復活を根絶。
- **P2-02（再接続時の旧 PreScan 確認情報無効化・接続世代同期）**: `UploadBatchOptimizationContext.NotifyConnectionGenerationChanged()` および `BoundedSmartMetadataCache` のサイト別最小有効世代 `_minValidGenerationBySite` を導入。ワーカー再接続時（通常転送・事前バックアップ双方）に新旧キャッシュの接続世代を同期し、旧世代の確認済みフラグおよび未格納の進行中プローブを他サイトへ波及させず確実に失効。
- **P2-03（ベンチマーク異常時の実測精度と終了コード反映）**: タイムアウト・失敗時にも実経過時間・実サーバー受信コマンド数・実メモリを取得し、未計測項目は `null`/`N/A`、実転送バイト数に基づく `MiB/s`、`UnprocessedCount`、`Sha256Status`（`Verified`/`Mismatch`/`Unverified`）、`.tmp`→`.json` の原子的保存、終了サマリー出力および失敗時の非 0 終了コード反映を実装。

## 10. v2.6.13 Auto-Command 2.0 機能凍結・P2 全 3 件完了・UX 改善
- **P2-01（`MarkDirectoryEnsured` の原子的トークン検証）**: `BoundedSmartMetadataCache.TryVerifyVersionAndExecuteLocked()` と `UploadBatchOptimizationContext.MarkDirectoryEnsuredWithOutcome()` により、Single-Flight 確認やフォールバック転送・事前作成の開始前トークンをキャッシュロック内で検証してから確認済みフラグを更新。
- **P2-02（実転送バイト数 vs 照合容量・ピーク vs 終了メモリの分離）**: ベンチマークで `ActualTransferredBytes`（転送カウンター実測値、0 は 0・未計測は `null`/`N/A`）と `VerifiedDataBytes`（SHA-256 照合容量）、および `PeakWorkingSetMiB` と `EndWorkingSetMiB` を完全分離。
- **P2-03（実行 ID 付き出力フォルダ自動生成）**: ベンチマーク実行ごとに `v2.6.13_<日時>_<件数>files_<並列>w_<id>/results.csv` / `results.json` を生成し、再実行時の過去結果上書きを防止。
