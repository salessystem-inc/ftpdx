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

**大量ファイルを、もっと速く、もっと安全に。**  
接続先に応じて並列数を自動最適化する **Auto-Turbo** と、上書き前の **自動バックアップ＆重要サーバー保護** を両立した、クロスプラットフォーム並列ファイル転送クライアント（**Windows / macOS / Linux** 対応・**FTP / FTPS / SFTP / WebDAV / Amazon S3** 対応・C# / .NET 10 LTS）。

- **Version**: `v2.6.13`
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

## 主な機能（v2.6.13 最新版）

| 機能 | 概要 |
|---|---|
| **⚡ Auto-Turbo 2.0（実効速度ベース自動最適並列）＆転送性能レポート** | 安全な **5 並列** から開始し、実効転送速度（**MB/s** と **files/s**）とファイルサイズ区分をリアルタイム計測しながら最適並列数を自動探索・維持（**FTP / FTPS / SFTP: 最大 32 並列**、HTTP 並列に強い **Amazon S3 / WebDAV: 最大 64 並列**）。速度低下時は自動減速し、完了時には工程別内訳付きの **転送性能レポート（JSON / CSV ローカル保存対応）** を出力。`421` / `429` / `503`・接続制限を検知した瞬間にサーバー別の安全上限を自動学習して減速（TTL 有効期限付き・メニューから手動リセット可）。手動設定で 11 以上にする際の警告や、既存ユーザーの手動並列設定を維持する安全なアップグレード移行にも対応。 |
| **大量小ファイルの高速化（親フォルダキャッシュ＆事前一括作成）** | アップロード開始時に親フォルダ一覧を浅い順で 1 回事前キャッシュし、未作成の新規フォルダを事前一括作成することで、`MLST` / `LIST` / `SIZE` の重複往復を大幅削減。既存ファイル・同名ディレクトリ・シンボリックリンク・大小文字衝突・可視性未確認ドットファイルはキャッシュ省略せず、コミット直前のライブ検証とファイル保全を 100% 維持。 |
| **5 プロトコル統合対応** | **FTP（平文）**・**FTPS（自動判別 / Explicit / Implicit、TLS 1.2/1.3 強制・ポート 990 補助・ProFTPD 空フォルダ応答対応）**・**SFTP（SSH.NET・ホスト鍵指紋確認・秘密鍵認証）**・**WebDAV（HTTP/HTTPS・ベースパス指定）**・**Amazon S3（署名付き API・リージョン・Path-Style・セッショントークン・大文字小文字区別比較）** を単一 UI で切り替え利用可能。 |
| **重要サーバー保護（環境区分・読み取り専用・作業フォルダ制限）** | ブックマークごとに **本番 / ステージング / 検証 / 開発** の環境区分・カスタムカラー帯（WCAG 4.5:1 以上コントラスト保証）・**読み取り専用モード**・**上書き時バックアップ必須**・**確認強化ダイアログ**・**ローカル／リモート作業フォルダ制限** を 4 タブ画面で設定可能。接続先ストリップと未解決復旧バッジで安全状態を常時可視化。 |
| **ディレクトリ差分ハイライト比較＆左右フォルダ連動移動** | 左右ペインのファイル差分（新規・更新・サイズ差・比較不可）を色分けハイライト表示＆フィルタ抽出。さらに **左右フォルダ連動移動（Synchronized Browsing）** により片方の移動に追従して反対側も自動移動。 |
| **アップロード前自動バックアップ＆サーバー側退避・復旧ジャーナル** | 上書き直前にサーバー側の既存ファイルをローカルへ自動並列退避（`manifest.json` 整合検証付き）＋サーバー側での旧ファイル自動退避（インプレース改名／退避フォルダ移動）。**復旧ジャーナル** と専用 UI により異常終了後のロールバック・保留復旧も安全に実行可能。 |
| **高耐久リトライ・切れない接続＆失敗リスト詳細** | 30 秒ごとの Keep-Alive（`NOOP`）＋自動強制再接続、エラーコード別指数バックオフ＋ジッター、専用 `.ftpdxtmp` アトミック保存、同サイズ差分スキップ、所有権マップ保護、**キャンセル時の一括再試行回収**、自動列幅調整（手動幅保持対応）・全文ツールチップ・ダブルクリック詳細コピー付きの失敗リストを搭載。 |
| **洗礼された FFFTP ライク 2 ペイン UI（3 OS 共通）** | 共通コア `FTPDX.Core`（.NET 10 LTS）上に **Windows 10/11** は高 DPI ネイティブ WinForms、**macOS 14+（Apple Silicon / Intel）**・**Linux (x64)** は Avalonia UI 11.3.23 で実装。折りたたみ可能な転送設定（要約表示付き）と下部ログ領域（高さ復元・高 DPI 対応）、最上位階層ベースの **転送プレビュー**、ドラッグ＆ドロップ、ライト／ダーク切替を完備。 |
| **OS ネイティブ暗号化ブックマーク＆FFFTP INI 移行** | **Windows DPAPI**・**macOS Keychain**・**Linux Secret Service (`libsecret`)** ＋ AES-256-GCM で認証情報を安全保管。前方一致検索（`Ctrl+B` / `Cmd+B`）、FFFTP INI（`ffftp.ini`）入出力、日本語／English 即時切替＆外部 JSON 言語追加に対応。 |
| **3 OS 自動回帰テスト＆配布パイプライン** | Windows・macOS・Ubuntu で計 **809 件の自動回帰テスト**（Core 772 件 × 3 OS ＋ Linux 実 Secret Service 結合 2 件 ＋ Windows 固有 37 件）と NuGet 脆弱性監査（`NU1903`/`NU1904`）を毎ビルド実行。 |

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
   - **インストールして使う場合**: `dist-installer\FTPDX_Setup_v2.6.13.exe`（完全単体版は `dist-installer-standalone\FTPDX_Setup_v2.6.13_standalone.exe`）
   - **ポータブル起動する場合**: `dist\FTPDX.exe`（完全単体版は `dist-standalone\FTPDX.exe`）

### macOS / Linux（.NET 10 SDK）
```bash
git clone https://github.com/salessystem-inc/ftpdx.git
cd ftpdx
dotnet test tests/FTPDX.Core.Tests/FTPDX.Core.Tests.csproj -c Release
dotnet run --project src/FTPDX.Desktop/FTPDX.Desktop.csproj -c Release
```

### GitHub Actions 自動リリース
`v*` 形式のタグ（例: `v2.6.13`）をプッシュすると、`.github/workflows/build-and-release.yml` が自動実行され、3 OS 全テスト合格後に Windows 4 種・macOS 2 種・Linux 2 種の全 8 アセットと `SHA256SUMS.txt` が [Releases](https://github.com/salessystem-inc/ftpdx/releases) へ自動公開されます。本番コード署名（Windows: Azure Artifact Signing OIDC / macOS: Developer ID ＋ 公証）の有効化手順は [`docs/04_BUILD_AND_RELEASE_GUIDE.md`](./docs/04_BUILD_AND_RELEASE_GUIDE.md) を参照してください。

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
