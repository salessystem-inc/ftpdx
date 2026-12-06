# FTPDX

[![Build and Release](https://github.com/salessystem-inc/ftpdx/actions/workflows/build-and-release.yml/badge.svg)](https://github.com/salessystem-inc/ftpdx/actions/workflows/build-and-release.yml)
[![Release](https://img.shields.io/github/v/release/salessystem-inc/ftpdx?include_prereleases)](https://github.com/salessystem-inc/ftpdx/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](./LICENSE)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![Platform](https://img.shields.io/badge/Platform-Windows%20x64-0078D6)]()

**軽量・落ちない・切れない** を追求した Windows 向け並列 FTP / FTPS クライアント（C# / .NET 8 WinForms）。  
A lightweight, resilient, multi-connection parallel FTP/FTPS client for Windows built with C# (.NET 8 WinForms).

- **Version**: `v0.3.1`
- **Author**: [`salessystem-inc`](https://github.com/salessystem-inc)
- **Repository**: https://github.com/salessystem-inc/ftpdx
- **License**: MIT License

---

## 主な機能 / Key Features

| 機能 | 概要 |
|---|---|
| **高速並列ワーカープール** | 1〜16並列で接続と認証プロファイルを使い回すチャネル型ワーカープール。大量ファイル転送時のオーバーヘッドを最小化。 |
| **切れない接続 (Keep-Alive)** | 30秒ごとの `NOOP` 送信に加え、TCPハーフオープン切断検知時の自動強制再接続を搭載。 |
| **特定フォルダ一括抽出DL** | 複数選択したリモートフォルダ配下から指定名（例: `data`、カンマ区切りで複数可）だけを構造維持のまま一括取得。探索リトライ＆循環保護付き。 |
| **高耐久リトライ＆安全保存** | 指数バックオフ＋ジッター、`421` 動的スロットリング、専用 `.ftpdxtmp` アトミック保存、同サイズ差分スキップ、失敗ファイル一括再試行。 |
| **モダン2ペインUI** | ライトモード既定（ダーク切替可）、FFFTPライクなメニュー＋2ペインUI、高DPI文字切れ防止設計、O(N log N) 一括描画、列ソート、リアルタイム絞り込み、左ペインへのフォルダD&D指定、右ペインへのD&D即アップロード、キーボード操作（F5/BackSpace/Delete）。 |
| **暗号化ブックマーク** | Windows DPAPI (`ProtectedData`) でパスワードを暗号化し `%AppData%\FTPDX\bookmarks.json` にアトミック保存。 |
| **FFFTP互換 INI 移行** | FFFTP の INI 設定ファイル（`ffftp.ini`）からのインポートおよび FFFTP 互換 INI へのエクスポートに対応。 |
| **FTPS 対応** | 自動判別 (`Auto`)・平文 FTP・Explicit FTPS・Implicit FTPS（ポート990補助付き）に対応。 |

---

## クイックスタート / Quick Start

### ソースからビルドする場合（.NET 8 SDK 自動導入対応）
1. リポジトリを取得します:
   ```bat
   git clone https://github.com/salessystem-inc/ftpdx.git
   cd ftpdx
   ```
2. `build.bat` をダブルクリックします（`.NET` 未導入の別PC配布用単体版は `build_standalone.bat`）。
   - 実行OSのアーキテクチャ（`x64` / `arm64` / `x86`）を自動判別し、.NET 8 SDK が未導入なら自動でインストールしたうえでビルドまで完了します。
3. `dist\FTPDX.exe` を起動します。

### GitHub Actions 自動リリース
`v*` 形式のタグ（例: `v0.3.1`）をプッシュすると、`.github/workflows/build-and-release.yml` が自動実行され、Windows 64bit 用の軽量版・完全単体版 ZIP が [Releases](https://github.com/salessystem-inc/ftpdx/releases) ページに自動公開されます。

---

## ドキュメント / Documentation

- 使い方マニュアル: [`README.txt`](./README.txt)
- 変更履歴: [`CHANGELOG.md`](./CHANGELOG.md)
- システム全体仕様書: [`docs/01_SYSTEM_SPECIFICATION.md`](./docs/01_SYSTEM_SPECIFICATION.md)
- 機能詳細仕様書: [`docs/02_FUNCTIONAL_SPECIFICATION.md`](./docs/02_FUNCTIONAL_SPECIFICATION.md)
- 内部設計・アーキテクチャ仕様書: [`docs/03_DESIGN_AND_ARCHITECTURE.md`](./docs/03_DESIGN_AND_ARCHITECTURE.md)
- ビルド・配布・運用ガイド: [`docs/04_BUILD_AND_RELEASE_GUIDE.md`](./docs/04_BUILD_AND_RELEASE_GUIDE.md)

---

## Author & License

Copyright (c) 2026 **salessystem-inc**  
Released under the [MIT License](./LICENSE).
