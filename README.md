<p align="right">
  <b>日本語</b> | <a href="./README.en.md">English</a>
</p>

# FTPDX

[![Build and Release](https://github.com/salessystem-inc/ftpdx/actions/workflows/build-and-release.yml/badge.svg)](https://github.com/salessystem-inc/ftpdx/actions/workflows/build-and-release.yml)
[![Release](https://img.shields.io/github/v/release/salessystem-inc/ftpdx?include_prereleases)](https://github.com/salessystem-inc/ftpdx/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](./LICENSE)
[![.NET 10 LTS](https://img.shields.io/badge/.NET-10.0%20LTS-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Platform](https://img.shields.io/badge/Platform-Windows%20%7C%20macOS%20%7C%20Linux-0078D6)]()
[![Website](https://img.shields.io/badge/Website-ftpdx.jp-10B981)](https://ftpdx.jp/)

**軽量・落ちない・切れない** を追求した Windows 向け並列 FTP / FTPS クライアント（C# / .NET 10 WinForms）。

- **Version**: `v1.1.4`
- **Author**: [`salessystem-inc`](https://github.com/salessystem-inc)
- **公式サイト (Official Website)**: https://ftpdx.jp/
- **Repository**: https://github.com/salessystem-inc/ftpdx
- **License**: MIT License

---

## 主な機能

| 機能 | 概要 |
|---|---|
| **高速並列ワーカープール** | 1〜16並列で接続と認証プロファイルを使い回すチャネル型ワーカープール。大量ファイル転送時のオーバーヘッドを最小化。 |
| **切れない接続 (Keep-Alive)** | 30秒ごとの `NOOP` 送信に加え、TCPハーフオープン切断検知時の自動強制再接続を搭載。 |
| **特定フォルダ一括抽出DL** | 既定は全件転送の汎用設計。抽出ON時は `/`（半角スラッシュ）などファイル名に使えない記号で複数フォルダを指定可能（例: `data/images`）。探索リトライ＆循環保護付き。 |
| **高耐久リトライ＆安全保存** | 指数バックオフ＋ジッター、`421` 動的スロットリング、専用 `.ftpdxtmp` アトミック保存、同サイズ差分スキップ、失敗ファイル一括再試行。 |
| **アップロード前自動バックアップ** | 事前にローカル保存先を指定しておくと、アップロード直前にサーバー側の既存ファイルだけを並列退避（`保存先\サイト名\日時\リモート構造`）。退避失敗・容量不足時は上書きせずに安全中断。ブックマーク個別設定にも対応。 |
| **誤操作防止＆FFFTPライクUI** | 左チェックでUPのみ有効・右チェックでDLのみ有効の排他制御、最上位階層ベースの **転送プレビュー**、FFFTP互換の **アップロード上書き確認（「今後確認なしで上書きする」対応）**、リモート改名上書き防止・DL衝突回避、太陽／月アイコンテーマ切替。 |
| **多言語対応＆外部JSON追加** | 上部メニューの **地球アイコン** から日本語／English を即時切替。JSON言語ファイルのアップロードまたは `lang/` 配置で他言語を簡単に追加可能。 |
| **暗号化ブックマーク＆前方一致検索** | Windows DPAPI (`ProtectedData`) でパスワードを暗号化保存。大量のブックマークも前方一致検索（`Ctrl+B`）＆自動サジェストで即座に呼び出し可能。 |
| **FFFTP互換 INI 移行** | FFFTP の INI 設定ファイル（`ffftp.ini`）からのインポートおよび FFFTP 互換 INI へのエクスポートに対応。 |
| **FTPS 対応＆高セキュリティ** | TLS 1.2 / 1.3 強制、自動判別 (`Auto`)・平文 FTP・Explicit / Implicit FTPS（ポート990補助付き）対応。パストラバーサル・CRLFインジェクション・リパースポイント防御搭載。 |
| **インストーラー版＆ポータブル版の両対応** | 本体デザイン統一・高DPI対応の Windows セットアップ EXE（Light/Dark・日英切替・3ステップUI・デスクトップ／スタートメニューショートカット・Windows起動時自動起動・安全なアンインストーラー付）と、インストール不要のポータブル版 EXE を同時に生成。 |

---

## クイックスタート

### ソースからビルドする場合（.NET 10 SDK 自動導入対応）
1. リポジトリを取得します:
   ```bat
   git clone https://github.com/salessystem-inc/ftpdx.git
   cd ftpdx
   ```
2. `build.bat`（または `build_installer.bat`）をダブルクリックします（`.NET` 未導入の別PC向け完全単体版は `build_standalone.bat`）。
   - 実行OSのアーキテクチャ（`x64` / `arm64` / `x86`）を自動判別し、.NET 10 SDK が未導入なら自動でインストールしたうえで、**ポータブル版 EXE とインストールセットアップ EXE の両方**を自動生成します。
3. 用途に合わせてどちらかを起動します:
   - **インストールして使う場合**: `dist-installer\FTPDX_Setup_v1.1.4.exe`（`build_standalone.bat` 時は `dist-installer-standalone\FTPDX_Setup_v1.1.4_standalone.exe`）を実行し、デスクトップショートカットや Windows 起動時自動起動のチェックを選んでインストールします。
   - **インストールせずに使う場合（ポータブル）**: `dist\FTPDX.exe`（または `dist-standalone\FTPDX.exe`）をそのまま起動します。

### Windows 配布版の起動要件・GitHub Actions 自動リリース
- **Windows 軽量版**（`FTPDX-win-x64-light.zip` / `FTPDX-Setup-win-x64-light.exe`）: 実行 PC に **`.NET 10 Desktop Runtime 10.0.15` 以降**（[公式ダウンロード](https://dotnet.microsoft.com/download/dotnet/10.0)）が必要です。
- **Windows 完全単体版**（`FTPDX-win-x64-standalone.zip` / `FTPDX-Setup-win-x64-standalone.exe`）: `.NET 10 LTS` ランタイム同梱のため追加インストール不要です。
- `v*` 形式のタグ（例: `v1.1.4`）をプッシュすると、`.github/workflows/build-and-release.yml` が自動実行され、Windows 4種・macOS 2種（`arm64` / `x64` `.dmg`）・Linux 2種（`.deb` / `.tar.gz`）の全 8 アセットと `SHA256SUMS.txt` が [Releases](https://github.com/salessystem-inc/ftpdx/releases) ページに自動公開されます。

---

## ドキュメント（日本語 / English 切替対応）

| ドキュメント | 日本語 | English |
|---|---|---|
| **ドキュメント目次** | [`docs/README.md`](./docs/README.md) | [`docs/en/README.md`](./docs/en/README.md) |
| **使い方マニュアル (テキスト版)** | [`README.txt`](./README.txt) | [`README.en.txt`](./README.en.txt) |
| **変更履歴 (Changelog)** | [`CHANGELOG.md`](./CHANGELOG.md) | [`CHANGELOG.en.md`](./CHANGELOG.en.md) |
| **コントリビューションガイド** | [`CONTRIBUTING.md`](./CONTRIBUTING.md) | [`CONTRIBUTING.en.md`](./CONTRIBUTING.en.md) |
| **システム全体仕様書** | [`docs/01_SYSTEM_SPECIFICATION.md`](./docs/01_SYSTEM_SPECIFICATION.md) | [`docs/en/01_SYSTEM_SPECIFICATION.md`](./docs/en/01_SYSTEM_SPECIFICATION.md) |
| **機能詳細仕様書** | [`docs/02_FUNCTIONAL_SPECIFICATION.md`](./docs/02_FUNCTIONAL_SPECIFICATION.md) | [`docs/en/02_FUNCTIONAL_SPECIFICATION.md`](./docs/en/02_FUNCTIONAL_SPECIFICATION.md) |
| **内部設計・アーキテクチャ仕様書** | [`docs/03_DESIGN_AND_ARCHITECTURE.md`](./docs/03_DESIGN_AND_ARCHITECTURE.md) | [`docs/en/03_DESIGN_AND_ARCHITECTURE.md`](./docs/en/03_DESIGN_AND_ARCHITECTURE.md) |
| **ビルド・配布・運用ガイド** | [`docs/04_BUILD_AND_RELEASE_GUIDE.md`](./docs/04_BUILD_AND_RELEASE_GUIDE.md) | [`docs/en/04_BUILD_AND_RELEASE_GUIDE.md`](./docs/en/04_BUILD_AND_RELEASE_GUIDE.md) |
| **言語ファイル追加ガイド** | [`lang/README.txt`](./lang/README.txt) | [`lang/README.txt`](./lang/README.txt) |

---

## Author & License

Copyright (c) 2026 **salessystem-inc**  
Released under the [MIT License](./LICENSE).

### macOS / Linux 版のインストール（Avalonia UI 11・自己完結型）

- **macOS 14 (Sonoma) 以降 (Apple Silicon / Intel)**:
  1. Releases から `FTPDX-macos-arm64.dmg`（Apple Silicon）または `FTPDX-macos-x64.dmg`（Intel）をダウンロードして開き、`FTPDX.app` を `Applications` フォルダへドラッグして起動します。
  2. Apple Developer ID 署名・公証済みの正式リリースでは追加操作なしで起動できます（※ローカル自己ビルドや未署名の検証版を利用する場合のみ、初回起動時に macOS の「システム設定 → プライバシーとセキュリティ」から実行を許可してください）。
- **Linux (Debian / Ubuntu / その他 x64)**:
  - `.deb` パッケージ: `sudo apt install ./FTPDX-linux-x64.deb`（インストール後はアプリ一覧または `ftpdx` コマンドで起動）
  - ポータブル `.tar.gz`: `tar -xzf FTPDX-linux-x64.tar.gz && ./ftpdx/FTPDX`
- **データ保存先**: macOS は `~/Library/Application Support/FTPDX`、Linux は `~/.config/ftpdx`（`$XDG_CONFIG_HOME/ftpdx`）へ `0700` / `0600` 権限で安全に保存されます（Windows 版の `%APPDATA%\FTPDX` とは独立）。
