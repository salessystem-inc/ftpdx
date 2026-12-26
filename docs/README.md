<p align="right">
  <b>日本語</b> | <a href="./en/README.md">English</a>
</p>

# FTPDX ドキュメント一覧 (v2.6.21)

FTPDX の仕様書・設計書・運用ガイドの目次です。すべてのドキュメントはページ右上のリンクから **日本語 / English** を切り替えられます。

| No. | ドキュメント名 | 内容 | English |
|---|---|---|---|
| 01 | [システム全体仕様書](./01_SYSTEM_SPECIFICATION.md) | 開発背景、技術スタック、ファイル構成、設定スキーマ、セキュリティ仕様 | [System Specification](./en/01_SYSTEM_SPECIFICATION.md) |
| 02 | [機能詳細仕様書](./02_FUNCTIONAL_SPECIFICATION.md) | Keep-Alive、特定フォルダ抽出、並列転送・リトライ、アップロード前自動バックアップ、UI/UX、インストーラー、FFFTP INI移行、多言語仕様 | [Functional Specification](./en/02_FUNCTIONAL_SPECIFICATION.md) |
| 03 | [内部設計・アーキテクチャ仕様書](./03_DESIGN_AND_ARCHITECTURE.md) | 3層アーキテクチャ、クラス責務、スレッドモデル、同期・例外設計、ロードマップ | [Architecture & Design](./en/03_DESIGN_AND_ARCHITECTURE.md) |
| 04 | [ビルド・配布・運用ガイド](./04_BUILD_AND_RELEASE_GUIDE.md) | 自動.NET導入ビルド、GitHub公開・自動リリース、トラブルシューティング | [Build & Release Guide](./en/04_BUILD_AND_RELEASE_GUIDE.md) |

- リポジトリトップ: [`README.md`](../README.md) | [`README.en.md`](../README.en.md)
- 変更履歴: [`CHANGELOG.md`](../CHANGELOG.md) | [`CHANGELOG.en.md`](../CHANGELOG.en.md)
- 言語パックガイド: [`lang/README.txt`](../lang/README.txt)

- **公式サイト**: https://ftpdx.jp/
- [`05_AUTO_PIPELINE_DESIGN.md`](05_AUTO_PIPELINE_DESIGN.md) — v2.6.21 Auto-Pipeline 設計資料（6ステージ・Safety Barrier・Bounded Channel・Single-Flight MKD）
- [06_AUTO_COMMAND_2_DESIGN.md](06_AUTO_COMMAND_2_DESIGN.md) — **Auto-Command 2.0（v2.6.21）設計書・通信コマンド最適化・プロトコル別対応**
