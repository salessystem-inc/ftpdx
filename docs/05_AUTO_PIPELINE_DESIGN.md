# FTPDX v2.2.0 設計資料: Auto-Pipeline（次世代並列転送パイプラインエンジン）

## 1. 設計目的と旧方式とのアーキテクチャ比較

| 観点 | 旧方式（v2.1.0 以前） | 新方式（v2.2.0 Auto-Pipeline） |
|---|---|---|
| キュー構造 | `Channel.CreateUnbounded` に全ジョブを一括登録してからワーカー開始 | `BoundedPipelineJobQueue<TJob>`（`Channel.CreateBounded`、既定容量 256）による生産者・消費者モデル＋Backpressure |
| ステージ実行 | Discovery → Validation → UpfrontMkdir → Transfer → Finalize の直列進行 | Stage 1〜6 の依存関係を保持しつつ、安全条件を満たした単位から重複実行（`AutoPipelineCoordinator`） |
| フォルダ事前作成 | 全未作成フォルダ完了後に転送開始 | `SingleFlightDirectoryPreparer` により同一フォルダ重複 MKD を 1 回に集約、親→子順を厳守し、失敗サブツリーのみ遮断 |
| 全体安全確認 | 探索後に同期ブロック | `AutoPipelineSafetyBarrier` で全体検証・上書き承認完了まで変更操作（MKD/STOR/RETR/RNTO/DELE）を厳格遮断 |
| メモリ上限 | ジョブ数に比例して全件をキュー常駐 | Ready Queue 容量上限＋Backpressure＋512 MB ソフトリミット監視による自動フォールバック |

## 2. 6 ステージ構成と安全保証

1. **Stage 1: Discovery Pipeline** — バッチ単位（既定 128 件）で探索結果を供給。キャンセルおよび探索エラーを明示的に伝播。
2. **Stage 2: Validation Pipeline & Safety Barrier** — 大小文字衝突・パス正規化・種別確認・上書き承認を検証。全体確認が必要な場合は `AutoPipelineSafetyBarrier` が解放されるまで一切の変更ステージをブロック。
3. **Stage 3: Preparation Pipeline（Single-Flight Directory Preparation）** — 親フォルダから順に 1 回のみ作成し、作成失敗した親の配下ジョブは即座に安全失敗として `STOR` を抑止（健全な兄弟フォルダは継続）。Amazon S3 はオブジェクトキー特性に基づき MKD 準備を省略。
4. **Stage 4: Transfer Pipeline（Bounded Channel + Auto-Turbo）** — 既存 Auto-Turbo ワーカープールおよび 60 秒アイドル接続プールへ継続供給。同一 FTP 制御接続を複数ワーカーで共有しない。
5. **Stage 5: Commit Pipeline（既存安全確定の 100% 維持）** — 一時ファイル送信（Auto-Command `NoCheck`）→ 種別・サイズ検証 → 切替前最終承認・バックアップ確認 → 原子的リネーム → 公開後検証 → WAL 3.0 確定の順序を一切変更しない。
6. **Stage 6: Completion Pipeline** — 生産者タスクの確実なドレイン・全 20 診断項目のスナップショット確定・リソース解放・非ブロッキング GUI 更新。

## 3. 適用条件・自動フォールバック条件

`AutoPipelinePolicy.EvaluateEligibility()` が以下を決定論的に判定します：
- **ユーザー設定 OFF**: `FallbackReason = "UserDisabled"`
- **単一ファイル転送 (`total == 1`)**: `FallbackReason = "SingleJobBatch"`
- **未解決のパス衝突あり**: `FallbackReason = "UnresolvedPathConflict"`（Safety Barrier 強制有効）
- **サーバー過負荷・学習済み上限 1 並列以下**: `FallbackReason = "ServerOverloadCap"`
- **メモリ圧迫（512 MB 以上）**: `FallbackReason = "MemoryPressure"`
- フォールバック時は `DrainRemainingForFallback()` で未処理ジョブのみ回収し、完了・転送中ジョブの二重実行を防止します。

## 4. 詳細性能診断（全 20 項目・JSON / テキスト出力）

`TransferPerformanceReport.AutoPipeline`（JSON キー: `autoPipeline`）は、壁時計時間（`*WallSeconds`）・ワーカー累積時間（`*AccumulatedSeconds`）・観測値（`readyQueueAverageDepth` / `readyQueuePeakDepth` / `pipelinePeakMemoryBytes`）を明確に分離し、未計測項目は `null`（テキストでは `未計測`）として出力します。
