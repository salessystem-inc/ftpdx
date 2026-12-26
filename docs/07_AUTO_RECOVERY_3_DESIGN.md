# FTPDX Auto-Recovery 3.0 設計仕様書 (v2.6.28)

## 1. 開発方針の転換
Auto-Recovery 3.0 では、従来の「不明な状態を検出したら即時停止・保護する」から、**「不明な状態を検出したら安全に解決できる方法を優先探索し、可能な限り自動復旧して転送を継続する（安全停止は他の安全な解決手段がない場合の最終手段）」**へ方針を刷新しました。

### 3 状態の厳格分離
- **A. 正常状態**: 不要な詳細検証を省略し、Auto-Command 2.0 / Auto-Pipeline による高速転送を実行。
- **B. 一時的な通信障害・確認不能状態 (`Unknown`)**: 通信タイムアウトや切断を直ちに恒久的な `ManualReviewRequired` へ固定せず、復旧可能状態 (`OldStagedConfirmed` 等) を保持して通信回復後に自動再検証・自動復元・転送再開。
- **C. 実際に危険な競合・内容不一致状態**: 第三者による本ファイル変更・ディレクトリ衝突・保全データ破損・認証／権限／セキュリティ拒否は従来どおり厳格停止。

## 2. 実機ログ (`v2_5_9ログ.txt`) から特定した 4 つの根本原因と対策
1. **`TransientUnknown` の永久 `ManualReviewRequired` 化**:
   - 従来は `EnsureMainStillAbsentBeforeFinalSwapAsync` が 8 秒内に `Unknown` で終わると即座に `ManualReviewRequired (TransientUnknown)` を書き込み、さらに `RecoverSinglePendingUploadCoreV2Async` が過去 `ManualReviewRequired` に対しバックアップ OFF 時でも期待 SHA-256 を必須要求していたため、通信回復後も永久停止していました。
   - **対策**: `Standard` モードでは最終切替直前の通信 `Unknown` を `OldStagedConfirmed`（一時保留）のまま保持し、さらに過去の `ManualReviewRequired (TransientUnknown)` かつ管理 `.ftpdxold`・サイズ一致・バックアップ不要・期待ハッシュ未記録の候補は安全に `OLD → MAIN` 復元する経路（`AutoRecovery3Classifier.IsSafeStandardTransientOldRestoreEligible`）を追加しました。
2. **接続時の 60 秒ブロッキング復旧**:
   - **対策**: 復旧候補を `UrgentMainAbsent` ＞ `NormalTransient` ＞ `LowCleanupOnly` に優先度分類し、`Standard` モードの接続時は短時間パス（最大 5 秒・低優先清掃は大量時スキップ）で即座に操作を開放、残余はセッション連動のバックグラウンド復旧（進捗通知付き）へ委譲しました。
3. **`Auto-Turbo` の `0.0 files/s` 再加速振動**:
   - **対策**: `ThroughputAutoTurboOptimizer` で完了 0 件かつ極小帯域 (`<0.05 MB/s`) の無実績ウィンドウでの `RampUp` を禁止し、一時減速後は最低 1 回の有効完了ウィンドウで安定動作を確認してから再加速するよう修正しました。
4. **同時再接続集中と誤解を招くログ表記**:
   - **対策**: `CheckMainExistsWithFreshConnectionAsync` に同時再接続上限（`SemaphoreSlim(2, 2)`）を設け、ログ表記で「確認不能 (`Unknown`)」と「実際の本ファイル変化」を明確に分離し、`AutoRecovery3SessionDiagnostics` を新設しました。

## 3. 任意の直接上書きモード (`UploadTransferMode`)
ブックマーク単位で `StandardSafe`（既定）／`StrictSafe`／`DirectOverwriteFast`（任意・既定 OFF）を選択可能としました。`StrictConfirm`・`ReadOnly`・サーバー退避有効・必須バックアップ未成立・未解決復旧ジャーナル存在時は `AutoRecovery3Classifier.EvaluateDirectOverwriteFast()` により自動的に無効化されます。
