<p align="right">
  <b>日本語</b> | <a href="./CHANGELOG.en.md">English</a>
</p>

# 変更履歴 (Changelog)

**FTPDX** のバージョン別変更履歴です。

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
