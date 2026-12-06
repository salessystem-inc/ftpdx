# FTPDX 内部設計・アーキテクチャ仕様書

## 1. アーキテクチャ概要

FTPDX は UI 層（プレゼンテーション）と通信・転送エンジン層（ビジネスロジック）、永続化層を明確に分離した3層構造を採用している。

```text
+-----------------------------------------------------------------------+
|  UI Layer (WinForms STA Thread)                                       |
|  - MainForm.cs          : 2ペイン画面、操作イベント、100ms間引き描画   |
|  - ThemeManager.cs      : Dark/Light配色、BufferedListView、ソーター   |
+-----------------------------------+-----------------------------------+
                                    | async/await, Action callbacks, Events
                                    v
+-----------------------------------------------------------------------+
|  Core Engine Layer (ThreadPool / Async Tasks)                         |
|  - FtpTransferEngine.cs :                                             |
|      [1] Browse Client   (_browseLock排他 + 30秒Keep-Alive + Profile) |
|      [2] Scan Client     (抽出探索専用クライアント + 再接続リトライ)   |
|      [3] Worker Pool     (Channel<TransferJob> + N並列AsyncFtpClient) |
+-----------------------------------+-----------------------------------+
                                    |
                                    v
+-----------------------------------------------------------------------+
|  Persistence & Security Layer                                         |
|  - BookmarkManager.cs   : DPAPI暗号化 + アトミック保存 bookmarks.json  |
|  - FfftpIniMigrator.cs  : FFFTP互換 INI 読込/書出 + AES-256-CBC(0C)    |
|  - AppSettings.cs       : アトミック保存 settings.json                |
+-----------------------------------------------------------------------+
```

---

## 2. クラス別責務一覧

| クラス / レコード | ファイル | 主な責務 |
|---|---|---|
| `Program` | `Program.cs` | エンコーディング登録、グローバル未処理例外捕捉、アプリ起動 |
| `MainForm` | `MainForm.cs` | 画面構築、ショートカット・再入制御、非同期タスク調停、100msバッチUI更新 |
| `FtpTransferEngine` | `FtpTransferEngine.cs` | FTP/FTPS接続・プロファイルキャッシュ、Keep-Alive、再帰抽出、並列DL/UP、リトライ |
| `FtpConnectionInfo` | `FtpTransferEngine.cs` | イミュータブルな接続パラメータ定義 |
| `RemoteSelectionTarget` | `FtpTransferEngine.cs` | リモート選択対象（ファイル／フォルダ種別・サイズ含む） |
| `TransferJob` | `FtpTransferEngine.cs` | 1ファイル単位の転送ジョブ定義（DL/UP共通） |
| `FailedTransferItem` | `FtpTransferEngine.cs` | 失敗ジョブとエラー理由・発生時刻の記録 |
| `TransferResult` | `FtpTransferEngine.cs` | 転送完了・スキップ・失敗件数、中断/認証停止フラグ、失敗一覧の集計結果 |
| `BookmarkManager` / `FtpBookmark` | `BookmarkManager.cs` | ブックマークのJSONアトミック読み書きおよび DPAPI 暗号化・復号 |
| `FfftpIniMigrator` | `FfftpIniMigrator.cs` | FFFTP/FTPDX 互換 INI のパース・書き出し、文字コード自動判別、0C/0A パスワード復号・暗号化 |
| `AppSettingsManager` / `AppSettings` | `AppSettings.cs` | UI設定のアトミック保存・復元 |
| `ThemeManager` / `UiTheme` | `ThemeManager.cs` | ダーク／ライトテーマ定義およびボタンスタイル適用 |
| `BufferedListView` | `ThemeManager.cs` | `OptimizedDoubleBuffer` による描画チラつき防止 ListView |
| `FileListSorter` | `ThemeManager.cs` | フォルダ優先・数値サイズ・日時比較・名前タイブレーク対応の `IComparer` |

---

## 3. スレッドモデルと同期制御

### 3.1 スレッド分離ポリシー
- **UIスレッド (STA)**: 画面描画・イベント受付のみを担当。ネットワークI/O・ファイル探索は一切同期実行しない。
- **通信・転送ワーカー (ThreadPool)**: `Task.Run` と `async/await` により並列実行。
- **UI反映の安全性**:
  - `ConnectionStateChanged` イベントは `IsDisposed` / `IsHandleCreated` / `InvokeRequired` 確認のうえ `BeginInvoke` でマーシャリングし、フォーム終了時に購読解除する。
  - 進捗・ログはスレッドセーフな `ConcurrentQueue<string>`・`Volatile`・`Interlocked` を介して受け渡し、UIスレッド上のタイマー（100ms）が能動的に引き取る **Pull型更新** を採用。
  - リモート一覧取得の競合（高速ダブルクリック等）は単調増加シーケンス番号 `_remoteLoadSeq` により古い応答を破棄する。

### 3.2 排他制御・再入制御・キャンセル制御
- **ブラウズセッション排他**: `SemaphoreSlim _browseLock = new(1, 1)` により、Keep-Alive の `NOOP` とユーザー操作が同一ソケットへ同時コマンド送信する競合を完全に防止。
- **転送再入ガード**: `_isTransferring` フラグにより、ボタン・右クリックメニュー・D&D いずれの経路からも転送の二重起動を防止。
- **共有スロットリング**: `long _globalThrottleUntilTicks` を `Interlocked.CompareExchange` でロックフリー更新。いずれかのワーカーが `421` を検知すると全ワーカーの次ジョブ開始時刻を協調遅延させる。
- **キャンセル伝播**: ユーザーの中断ボタン（`_transferCts`）と認証エラー時の内部停止（`authErrorCts`）を `CreateLinkedTokenSource` で連結し、全ワーカーと待機中の `Task.Delay` を即座に停止させる。

---

## 4. 例外処理・クラッシュ防止ポリシー

1. **グローバル例外フック (`Program.cs`)**:
   - `Application.ThreadException`: UIスレッドの未捕捉例外をダイアログ表示し、アプリを継続動作させる。
   - `AppDomain.CurrentDomain.UnhandledException`: バックグラウンド致命的例外を通知。
   - `TaskScheduler.UnobservedTaskException`: 未観測タスク例外を `SetObserved()` で安全に処理。
2. **リソース解放 (`IAsyncDisposable`)**:
   - `Interlocked.Exchange(ref _disposed, 1)` による二重解放保護を備える。
   - アプリ終了時（`FormClosing`）に転送中なら確認ダイアログを表示し、イベント解除・設定保存・キャンセル通知後にタイムアウト付き（1.5秒）で `DisposeAsync()` を実行してソケット・タイマーを確実に解放する。
3. **一時ファイル掃除**:
   - ダウンロード中に例外またはキャンセルが発生した場合、`catch` ブロックで `.ftpdxtmp` 一時ファイルを必ず削除試行する。

---

## 5. 既知の制約と今後の拡張余地 (Roadmap)

- **SFTP (SSH File Transfer Protocol)**: v0.3.1 は FTP / FTPS 専用。将来的に `SSH.NET` (`Renci.SshNet`) を導入し、`ITransferClient` 抽象化で SFTP を統合可能。
- **転送キューの永続化**: 現在は失敗リストのみメモリ保持（同サイズスキップで実質レジューム可能）。今後、未完了キューのJSON保存に対応予定。
- **多言語対応 (i18n)**: 現在は日本語UI。リソースファイル（`.resx`）分離による英語UI切替への拡張が容易な構成となっている。
