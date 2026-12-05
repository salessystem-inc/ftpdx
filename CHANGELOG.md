# Changelog

All notable changes to **FTPDX** will be documented in this file.

## [v0.1.3] - 2026-12-06

### Fixed
- **起動時の `SplitContainer` 致命的エラー（`SplitterDistance` 例外）を修正**: `MainForm` コンストラクタ内で親コンテナ配置前（初期サイズ 150×100）に `Panel1MinSize` / `Panel2MinSize` を設定していたため起動直後にクラッシュする不具合を解消。フォーム表示確定後（`Shown`）に実サイズへクランプして安全に適用する `ConfigureSplitContainerSafe` 方式へ変更。
- **連続転送時の `ProgressBar` 境界エラー対策**: 転送開始時の進捗バーリセットと `Maximum` 更新前のクランプ処理を追加。
- **スペースを含むローカルフォルダの「エクスプローラーで開く」対応**: 引数をクォートし `UseShellExecute = true` で起動するよう修正。

## [v0.1.2] - 2026-12-06

### Added
- **OS環境自動判別＋`.NET 8 SDK` 自動インストール (`build.bat` / `build_standalone.bat`)**:
  - 実行中 Windows のアーキテクチャ（`x64` / `arm64` / `x86`、WOW64 対応）を自動判別し、適合するターゲット（`win-x64` / `win-arm64` / `win-x86`）でビルドを実行。
  - `.NET 8 SDK` 未導入時は `winget` で自動インストールし、利用不可環境では Microsoft 公式 `dotnet-install.ps1` へ自動フォールバック（`DOTNET_ROOT` およびユーザー `PATH` も自動登録）。
- **`push_to_github.bat` の既存リポジトリ自動同期対応**:
  - ZIP を新規フォルダへ展開した場合でも、GitHub の既存 `main` 履歴をベースに自動差分コミット・プッシュできるよう改善。

### Fixed
- **バッチファイルの括弧パースエラーを完全解消**: `build.bat` / `build_standalone.bat` / `push_to_github.bat` をすべて安全な `goto` ラベル制御に統一し、Git / .NET の標準インストールパス自動検出を追加。

## [v0.1.1] - 2026-12-05

### Fixed
- **`push_to_github.bat` の `ERRORLEVEL` 評価不具合を修正**: `if (...)` ブロック内で `setlocal enabledelayedexpansion` を使わずに `%ERRORLEVEL%` を参照していたため、`git commit` 成功後でもエラー終了する致命的不具合を修正。
- **大量ファイル一覧の描画パフォーマンスを大幅改善**: `ListViewItemSorter` を常時有効のまま1件ずつ追加していた O(N²) ボトルネックを解消し、`AddRange` による O(N log N) 一括描画に変更。
- **高DPI・狭幅画面での接続ボタン見切れを修正**: ヘッダー・接続バー・転送バーを自動折り返し (`AutoSize` + `WrapContents`) 対応とし、125%/150% スケーリング環境でもボタンが隠れないように修正。
- **転送中の二重実行（D&D・右クリック経由）を防止**: 転送実行中の再入ガードを追加し、`_transferCts` の競合・リークを解消。
- **スキャン中の一時切断耐性と循環ディレクトリ保護を追加**: フォルダ探索 (`ScanRecursiveAsync`) にも最大2回の強制再接続リトライ、循環参照ガード、最大階層制限(64)を追加。
- **同サイズスキップ時の転送速度・件数表示を正確化**: スキップ件数を独立カウントし、実転送バイト数のみで速度算出するよう修正。
- **中断・530認証停止・0件終了時の結果保持と表示を修正**: 中断時や530停止時にも失敗リストを保持し、1時間超の転送経過時間も `HH:MM:SS` で正しく表示するよう修正。
- **一時ファイルの衝突防止と Windows 予約名対応**: 一時保存拡張子を `.{GUID}.ftpdxtmp` に変更し、サーバー上の実 `.tmp` ファイルとの衝突を防止。Windows 予約デバイス名（`CON`, `NUL` 等）や末尾ドット・空白も安全にサニタイズ。
- **アップロード時のアクセス不能フォルダ耐性・重複排除を追加**: `IgnoreInaccessible = true` とリモートパス重複排除を導入。
- **キーボードショートカット・テーマ統一・保存堅牢化**: `F5` 更新・`BackSpace` 親移動・`Delete` 削除・`Esc` 検索クリアを実装。入力ダイアログとタブのテーマ適用、Implicit FTPS 選択時のポート 990 自動補助、ブックマーク/設定ファイルの `.tmp` 経由アトミック保存、終了時のイベント解除・二重 Dispose 保護を追加。

### Improved
- **`FtpProfile` 再利用による並列ワーカー起動高速化**: 初回 `AutoConnect` でネゴシエーションした接続プロファイルをワーカー群で再利用し、接続オーバーヘッドとサーバー負荷を削減。

## [v0.1.0] - 2026-12-05

### Added
- Initial release of **FTPDX** (C# / .NET 8 WinForms parallel FTP/FTPS client).
