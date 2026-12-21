<p align="right">
  <b>日本語</b> | <a href="./en/03_DESIGN_AND_ARCHITECTURE.md">English</a> | <a href="./README.md">目次</a>
</p>

# FTPDX 内部設計・アーキテクチャ仕様書

## 1. アーキテクチャ概要

FTPDX は UI 層、通信・転送エンジン層、永続化・ローカライズ層を分離した3層構造を採用している。

```text
+-----------------------------------------------------------------------+
|  UI Layer (WinForms STA Thread)                                       |
|  - MainForm.cs            : FFFTPライク2ペイン画面、100ms間引き描画    |
|  - ThemeManager.cs        : Light/Dark配色、太陽/月/地球アイコン       |
+-----------------------------------+-----------------------------------+
                                    | async/await, Callbacks, Events
                                    v
+-----------------------------------------------------------------------+
|  Core Engine Layer (ThreadPool / Async Tasks)                         |
|  - FtpTransferEngine.cs   :                                           |
|      [1] Browse Client     (_browseLock排他 + 30秒Keep-Alive + Profile)|
|      [2] Scan Client       (抽出探索専用クライアント + 再接続リトライ)  |
|      [3] Worker Pool       (Channel<TransferJob> + N並列AsyncFtpClient)|
+-----------------------------------+-----------------------------------+
                                    |
                                    v
+-----------------------------------------------------------------------+
|  Persistence, Migration & Localization Layer                          |
|  - BookmarkManager.cs     : DPAPI暗号化 + 前方一致検索 bookmarks.json  |
|  - FfftpIniMigrator.cs    : FFFTP互換 INI 読込/書出 + AES-256-CBC(0C)  |
|  - LocalizationManager.cs : 組込(ja/en) + 外部JSON言語パック動的読込   |
|  - AppSettings.cs         : アトミック保存 settings.json               |
+-----------------------------------------------------------------------+
```

---

## 2. クラス別責務一覧

| クラス / レコード | ファイル | 主な責務 |
|---|---|---|
| `Program` | `Program.cs` | エンコーディング登録、グローバル未処理例外捕捉、`error.log` 1MBローテーション＆認証情報マスキング |
| `MainForm` | `MainForm.cs` | 画面構築、ライブ言語・テーマ切替、ショートカット・再入制御、100msバッチUI更新 |
| `FtpTransferEngine` | `FtpTransferEngine.cs` | FTP/FTPS接続・プロファイルキャッシュ、Keep-Alive、再帰抽出（`/` 等複数区切り）、最上位階層ベース転送プレビュー、アップロード前自動並列バックアップ（フェイルセーフ中断付）、並列DL/UP、リトライ |
| `BookmarkManager` / `FtpBookmark` | `BookmarkManager.cs` | ブックマークのJSONアトミック読み書き、DPAPI暗号化・復号、優先度付き前方一致検索 |
| `FfftpIniMigrator` | `FfftpIniMigrator.cs` | FFFTP/FTPDX 互換 INI のパース・書出、文字コード自動判別、0C/0A パスワード復号・暗号化 |
| `LocalizationManager` | `LocalizationManager.cs` | 多言語辞書管理（組込 `ja`/`en`＋外部 `lang/*.json`）、言語ファイル検証・インポート・テンプレート出力 |
| `AppSettingsManager` / `AppSettings` | `AppSettings.cs` | テーマ・言語・ウィンドウサイズ・アップロード前バックアップ設定等のアトミック保存・復元 |
| `StartupManager` | `StartupManager.cs` | Windows 起動時自動起動（`HKCU\...\Run`）の読み書き |
| `InstallerEngine` / `SetupForm` | `installer/*.cs` | 内蔵 ZIP 展開（Zip Slip/Zip Bomb防御）、STA-COM `.lnk` 生成、自動起動・アプリ一覧登録、環境変数PowerShell方式の安全アンインストール |
| `ThemeManager` / `UiTheme` / `ThemedColorTable` | `ThemeManager.cs` | ライト／ダークテーマ定義、太陽/月/地球・ファイルアイコン生成、メニュー配色 |
| `BufferedListView` / `FileListSorter` | `ThemeManager.cs` | ダブルバッファリング描画および言語非依存コンパレータ |

---

## 3. スレッドモデルと同期制御

- **スレッド分離**: UI スレッド（STA）は描画と操作受付のみを行い、ネットワーク I/O・再帰探索はすべて `async/await`＋ThreadPool で実行。
- **Pull 型 UI 更新**: 進捗（`Volatile` / `Interlocked`）とログ（`ConcurrentQueue<string>`）を 100ms 周期の `Timer` が能動的に引き取ることで UI フリーズを排除。
- **排他・再入・キャンセル制御**: `_browseLock`（`SemaphoreSlim(1,1)`）による制御チャネル競合防止、`_isTransferring` 再入ガード、`_remoteLoadSeq` による古い応答破棄、`_globalThrottleUntilTicks` のロックフリー更新、`CreateLinkedTokenSource` による即時キャンセル伝播を実装。
- **GDI リソース管理**: テーマ切替時に再生成される太陽／月／地球 `Bitmap` は `ReplaceToolStripImage` で旧画像を即時 `Dispose` し、終了時にも全アイコンと `ImageList` を解放。

---

## 4. 今後の拡張余地 (Roadmap)

- **SFTP (SSH File Transfer Protocol)**: v2.3.33 は FTP / FTPS 専用。将来的に `SSH.NET` を導入し共通インターフェースで統合可能。
- **転送キューの永続化**: 未完了キューの JSON 保存による電源断後レジューム。
- **コミュニティ言語パック拡充**: `lang/` 配下への多言語 JSON 拡充。

## v1.3.0 アーキテクチャ拡張
- 差分比較・連動移動・サーバー保護判定をすべて `FTPDX.Core` に集約し、Windows (WinForms) と macOS / Linux (Avalonia UI) 双方から共通利用する設計とし、将来のミラーリング・除外フィルター・CLI・ローカル MCP 連携へ直接転用可能にした。
