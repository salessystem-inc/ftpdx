<p align="right">
  <a href="../README.md">日本語</a> | <b>English</b>
</p>

# FTPDX Documentation Index (v2.6.31)

Welcome to the FTPDX technical documentation. Every document supports one-click switching between **English** and **日本語** via the switcher at the top right.

| No. | Document | Summary | 日本語 |
|---|---|---|---|
| 01 | [System Specification](./01_SYSTEM_SPECIFICATION.md) | Background, tech stack, directory structure, config schemas, security model | [システム全体仕様書](../01_SYSTEM_SPECIFICATION.md) |
| 02 | [Functional Specification](./02_FUNCTIONAL_SPECIFICATION.md) | Keep-Alive, selective folder extraction, parallel engine & retry, pre-upload auto-backup, UI/UX, installer, FFFTP INI migration, localization | [機能詳細仕様書](../02_FUNCTIONAL_SPECIFICATION.md) |
| 03 | [Architecture & Design](./03_DESIGN_AND_ARCHITECTURE.md) | 3-layer architecture, class responsibilities, threading, synchronization, exception handling, roadmap | [内部設計・アーキテクチャ仕様書](../03_DESIGN_AND_ARCHITECTURE.md) |
| 04 | [Build & Release Guide](./04_BUILD_AND_RELEASE_GUIDE.md) | Auto .NET SDK build scripts, GitHub publishing & CI/CD releases, troubleshooting | [ビルド・配布・運用ガイド](../04_BUILD_AND_RELEASE_GUIDE.md) |

- Repository Home: [`README.en.md`](../../README.en.md) | [`README.md`](../../README.md)
- Changelog: [`CHANGELOG.en.md`](../../CHANGELOG.en.md) | [`CHANGELOG.md`](../../CHANGELOG.md)
- Language Pack Guide: [`lang/README.txt`](../../lang/README.txt)

- **Official Website**: https://ftpdx.jp/
- [`05_AUTO_PIPELINE_DESIGN.md`](05_AUTO_PIPELINE_DESIGN.md) — v2.6.31 Auto-Pipeline Architecture & Design (6 Stages, Safety Barrier, Bounded Channel, Single-Flight MKD)
- [06_AUTO_COMMAND_2_DESIGN.md](06_AUTO_COMMAND_2_DESIGN.md) — **Auto-Command 2.0 (v2.6.31) Architecture, Command Deduplication & Protocol Matrix**
