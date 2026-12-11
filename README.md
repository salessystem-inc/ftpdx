<p align="right">
  <b>日本語</b> | <a href="./README.en.md">English</a>
</p>

# FTPDX

[![Build and Release](https://github.com/salessystem-inc/ftpdx/actions/workflows/build-and-release.yml/badge.svg)](https://github.com/salessystem-inc/ftpdx/actions/workflows/build-and-release.yml)
[![Release](https://img.shields.io/github/v/release/salessystem-inc/ftpdx?include_prereleases)](https://github.com/salessystem-inc/ftpdx/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](./LICENSE)
[![.NET 10 LTS](https://img.shields.io/badge/.NET-10.0%20LTS-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Platform](https://img.shields.io/badge/Platform-Windows%20%7C%20macOS%20%7C%20Linux-0078D6)]()
[![Protocols](https://img.shields.io/badge/Protocols-FTP%20%7C%20FTPS%20%7C%20SFTP%20%7C%20WebDAV%20%7C%20S3-0EA5E9)]()
[![Website](https://img.shields.io/badge/Website-ftpdx.jp-10B981)](https://ftpdx.jp/)

**軽量・落ちない・切れない** を追求したクロスプラットフォーム並列ファイル転送クライアント（**Windows / macOS / Linux** 対応・**FTP / FTPS / SFTP / WebDAV / Amazon S3** 対応・C# / .NET 10 LTS）。

- **Version**: `v1.1.28`
- **Author**: [`salessystem-inc`](https://github.com/salessystem-inc)
- **公式サイト (Official Website)**: https://ftpdx.jp/
- **Repository**: https://github.com/salessystem-inc/ftpdx
- **License**: MIT License

> [!NOTE]
> **【コード署名に関するご案内】**  
> 現在、Windows（Azure Artifact Signing）および macOS（Apple Developer ID / 公証）の法人向けコード署名証明書の発行審査を進めているため、現行リリースは一時的に未署名バイナリとして公開しています。初回起動時に OS のセキュリティ警告が表示される場合がありますが、審査完了後のリリースより順次、署名・公証済み版へ切り替えます。
>
> - **Windows**: 「Windows によって PC が保護されました」と表示された場合、[Releases](https://github.com/salessystem-inc/ftpdx/releases) に公開されている `SHA256SUMS.txt` とハッシュ値が一致することを確認のうえ、「詳細情報」→「実行」で起動できます。
> - **macOS**: 初回起動時に警告が表示された場合は、macOS の「システム設定」→「プライバシーとセキュリティ」から「このまま開く」で実行を許可してください。
> - 本ソフトは MIT ライセンスのオープンソースであり、全配布バイナリは GitHub Actions 上で公開ソースコードから自動ビルドされています。より厳格に確認したい場合は、本リポジトリのソースコードから手元でビルドしてご利用いただくことも可能です。

---

## 主な機能（v1.1.28 最新版）

| 機能 | 概要 |
|---|---|
| **5 プロトコル統合対応** | **FTP（平文）**・**FTPS（自動判別 / Explicit / Implicit、TLS 1.2/1.3 強制・ポート 990 補助）**・**SFTP（SSH.NET・ホスト鍵指紋確認・秘密鍵認証）**・**WebDAV（HTTP/HTTPS・ベースパス指定）**・**Amazon S3（署名付き API・リージョン・Path-Style・セッショントークン・未対応キー保護）** を単一 UI で切り替え利用可能。 |
| **3 OS クロスプラットフォーム** | 共通コア `FTPDX.Core`（.NET 10 LTS）上に、**Windows 10/11** は高 DPI ネイティブ WinForms、**macOS 14 (Sonoma) 以降（Apple Silicon / Intel）**・**Linux (x64)** は Avalonia UI 11.3.23 で実装。 |
| **高速並列ワーカープール＆切れない接続** | 1〜16 並列で接続と交渉済みプロファイルを使い回すチャネル型ワーカープール。30 秒ごとの Keep-Alive（`NOOP`）と TCP ハーフオープン切断検知時の自動強制再接続を搭載。 |
| **アップロード前自動バックアップ（ローカル退避）** | 事前にローカル保存先を指定しておくと、アップロード直前にサーバー側の既存ファイルだけを並列退避（`保存先\サイト名\日時\リモート構造`）。保存先未設定・退避失敗・容量不足時は上書きせずに安全中断。ブックマーク個別設定にも対応。 |
| **サーバー側旧ファイル自動退避＆復旧ジャーナル** | 上書き前にサーバー側で既存ファイルを自動退避（**インプレース改名退避**／**指定ゴミ箱フォルダ移動**）。サイト別セキュリティ確認ダイアログと **復旧ジャーナル** により、異常終了後のロールバックや保留復旧も UI から安全に実行可能。 |
| **高耐久リトライ＆安全保存・衝突回避** | エラーコード別の指数バックオフ＋ジッター、`421` 動的スロットリング、専用 `.ftpdxtmp` アトミック保存、同サイズ差分スキップ、所有権マップによる既存ファイル保護＆衝突分離、大小文字違いファイルの送信先衝突ブロック（S3 除く）、失敗ファイル一括再試行を搭載。 |
| **誤操作防止＆FFFTP ライク 2 ペイン UI** | 左チェックで UP のみ有効・右チェックで DL のみ有効の排他制御、最上位階層ベースの **転送プレビュー**（確認時と実行時の接続セッション／フォルダ厳密照合付き）、FFFTP 互換の **アップロード上書き確認**（「今後確認なしで上書きする」＋メニューからの再有効化トグル）、リモート変更・復旧中の終了ガード、ドラッグ＆ドロップ対応、太陽／月アイコンでのライト／ダーク切替。 |
| **特定フォルダ一括抽出 DL** | 既定は全件転送の汎用設計。抽出 ON 時は `/` などファイル名に使えない記号で複数フォルダを指定可能（例: `data/images`）。探索リトライ＆循環保護付き。 |
| **OS ネイティブ暗号化ブックマーク＆前方一致検索** | **Windows DPAPI**、**macOS Keychain（`Security.framework` ネイティブ API 直接連携）**、**Linux Secret Service（`libsecret`・非破壊 `key_id` 管理＋ヘッドレス 0600 鍵ファイルフォールバック）** と AES-256-GCM（鍵 ID 紐付け・旧版安全移行）で認証情報を保護。大量ブックマークの前方一致検索（`Ctrl+B` / `Cmd+B`）、初期リモートフォルダ復元にも対応。 |
| **FFFTP 互換 INI 移行＆多言語 JSON 追加** | FFFTP の INI 設定ファイル（`ffftp.ini`）からのインポート／エクスポートに対応（マスターパスワード再入力キャンセル時の安全確認付き）。上部メニューの **地球アイコン** から日本語／English を即時切替、外部 JSON 言語ファイルの追加にも対応。 |
| **3 OS 自動テスト＆配布・署名パイプライン** | Windows・macOS・Ubuntu で計 **435 件の自動回帰テスト**（Ubuntu 日本語ロケール＋実 Secret Service 結合テスト含む）と NuGet 高重大度脆弱性監査（`NU1903`/`NU1904` ブロック）を毎ビルド実行。Windows（Azure Artifact Signing OIDC）・macOS（Developer ID 署名・公証）パイプライン内蔵。 |

---

## ダウンロード・インストール（全 8 配布アセット＋`SHA256SUMS.txt`）

[Releases](https://github.com/salessystem-inc/ftpdx/releases) ページから、ご利用の OS に合った配布物をダウンロードできます。すべてのリリースに検証用チェックサム（`SHA256SUMS.txt`）が付属します。

| OS | 配布ファイル | 特徴・動作要件 |
|---|---|---|
| **Windows 10 / 11 (x64)** | `FTPDX-Setup-win-x64-standalone.exe`<br>`FTPDX-win-x64-standalone.zip` | **完全単体版（推奨）**: `.NET 10 LTS` ランタイム同梱のため追加インストール不要。セットアップ EXE はデスクトップ／スタートメニューショートカット・Windows 起動時自動起動・安全なアンインストーラーに対応（管理者権限不要）。 |
| **Windows 10 / 11 (x64)** | `FTPDX-Setup-win-x64-light.exe`<br>`FTPDX-win-x64-light.zip` | **軽量版**: ファイルサイズ最小。実行 PC に **`.NET 10 Desktop Runtime 10.0.15` 以降**（[公式ダウンロード](https://dotnet.microsoft.com/download/dotnet/10.0)）が必要。 |
| **macOS 14 (Sonoma) 以降** | `FTPDX-macos-arm64.dmg`（Apple Silicon）<br>`FTPDX-macos-x64.dmg`（Intel） | **自己完結型 `.app`（Avalonia UI 11.3.23）**: DMG を開いて `FTPDX.app` を `Applications` フォルダへドラッグして起動。 |
| **Linux (x64)** | `FTPDX-linux-x64.deb`（Debian / Ubuntu）<br>`FTPDX-linux-x64.tar.gz`（ポータブル） | **自己完結型（Avalonia UI 11.3.23）**: `.deb` は `sudo apt install ./FTPDX-linux-x64.deb`（起動はアプリ一覧または `ftpdx`）、ポータブル版は `tar -xzf FTPDX-linux-x64.tar.gz && ./ftpdx/FTPDX`。 |

- **設定・ブックマーク保存先**:
  - **Windows**: `%APPDATA%\FTPDX`
  - **macOS**: `~/Library/Application Support/FTPDX`（`0700` / `0600` 権限）
  - **Linux**: `~/.config/ftpdx` または `$XDG_CONFIG_HOME/ftpdx`（`0700` / `0600` 権限）

---

## クイックスタート（ソースからビルドする場合）

### Windows（.NET 10 SDK 自動導入対応）
1. リポジトリを取得します:
   ```bat
   git clone https://github.com/salessystem-inc/ftpdx.git
   cd ftpdx
   ```
2. `build.bat`（または `build_installer.bat`）をダブルクリックします（`.NET` 未導入の別 PC 向け完全単体版は `build_standalone.bat`）。
   - 実行 OS のアーキテクチャ（`x64` / `arm64` / `x86`）を自動判別し、.NET 10 SDK が未導入なら自動でインストールしたうえで、**ポータブル版 EXE とインストールセットアップ EXE の両方**を自動生成します。
3. 用途に合わせて起動します:
   - **インストールして使う場合**: `dist-installer\FTPDX_Setup_v1.1.28.exe`（完全単体版は `dist-installer-standalone\FTPDX_Setup_v1.1.28_standalone.exe`）
   - **ポータブル起動する場合**: `dist\FTPDX.exe`（完全単体版は `dist-standalone\FTPDX.exe`）

### macOS / Linux（.NET 10 SDK）
```bash
git clone https://github.com/salessystem-inc/ftpdx.git
cd ftpdx
dotnet test tests/FTPDX.Core.Tests/FTPDX.Core.Tests.csproj -c Release
dotnet run --project src/FTPDX.Desktop/FTPDX.Desktop.csproj -c Release
```

### GitHub Actions 自動リリース
`v*` 形式のタグ（例: `v1.1.28`）をプッシュすると、`.github/workflows/build-and-release.yml` が自動実行され、3 OS 全テスト合格後に Windows 4 種・macOS 2 種・Linux 2 種の全 8 アセットと `SHA256SUMS.txt` が [Releases](https://github.com/salessystem-inc/ftpdx/releases) へ自動公開されます。本番コード署名（Windows: Azure Artifact Signing OIDC / macOS: Developer ID ＋ 公証）の有効化手順は [`docs/04_BUILD_AND_RELEASE_GUIDE.md`](./docs/04_BUILD_AND_RELEASE_GUIDE.md) を参照してください。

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
