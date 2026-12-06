<p align="right">
  <a href="./README.md">日本語</a> | <b>English</b>
</p>

# FTPDX

[![Build and Release](https://github.com/salessystem-inc/ftpdx/actions/workflows/build-and-release.yml/badge.svg)](https://github.com/salessystem-inc/ftpdx/actions/workflows/build-and-release.yml)
[![Release](https://img.shields.io/github/v/release/salessystem-inc/ftpdx?include_prereleases)](https://github.com/salessystem-inc/ftpdx/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](./LICENSE)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![Platform](https://img.shields.io/badge/Platform-Windows%20x64-0078D6)]()

A **lightweight, crash-proof, always-connected** multi-connection parallel FTP / FTPS client for Windows built with C# (.NET 8 WinForms).

- **Version**: `v0.5.3`
- **Author**: [`salessystem-inc`](https://github.com/salessystem-inc)
- **Repository**: https://github.com/salessystem-inc/ftpdx
- **License**: MIT License

---

## Key Features

| Feature | Description |
|---|---|
| **High-Speed Parallel Worker Pool** | Channel-based worker pool (1–16 concurrent connections) reusing connections and negotiated FTPS profiles to minimize overhead across tens of thousands of files. |
| **Always-On Keep-Alive & Auto-Reconnect** | 30-second periodic `NOOP` heartbeat plus forced reconnect on TCP half-open drops so long idle sessions stay alive. |
| **Selective Folder Extraction Download** | Off and empty by default for general-purpose use. When enabled, separate multiple folder names with `/` or other invalid filename characters (e.g. `data/images`) to extract matching subfolders while preserving hierarchy. |
| **Resilient Retry & Safe Persistence** | Exponential backoff with jitter, global dynamic throttling on FTP `421`, atomic `.ftpdxtmp` downloads, same-size resume skip, and a Failed tab with one-click batch retry. |
| **Mistake-Proof FFFTP-Style 2-Pane UI** | Exclusive check gating (Local=Upload only / Remote=Download only), top-level **Transfer Preview**, FFFTP-style **Upload Overwrite Confirmation** (with 'Overwrite without asking in the future'), rename overwrite protection, download collision disambiguation, and Sun/Moon theme buttons. |
| **Multi-Language & Custom JSON Packs** | Switch between Japanese and English via the top-right Globe menu, or add any new language simply by uploading a JSON file (or dropping it into `lang/`). |
| **Encrypted Bookmarks & Prefix Search** | Passwords encrypted via Windows DPAPI (`ProtectedData`). Instant prefix search (`Ctrl+B`) with live filtering and autocomplete for large host lists. |
| **FFFTP-Compatible INI Migration** | Import hosts directly from FFFTP's INI export (`ffftp.ini`) and export bookmarks back to FFFTP-compatible INI format. |
| **Full FTPS Support** | Supports Auto negotiation, Plain FTP, Explicit FTPS, and Implicit FTPS (with automatic port 990 hint). |

---

## Quick Start

### Building from Source (Automatic .NET 8 SDK Setup)
1. Clone the repository:
   ```bat
   git clone https://github.com/salessystem-inc/ftpdx.git
   cd ftpdx
   ```
2. Double-click `build.bat` (or `build_standalone.bat` for a self-contained EXE with .NET 8 bundled).
   - Automatically detects your Windows architecture (`x64` / `arm64` / `x86`) and installs the matching .NET 8 SDK automatically if missing.
3. Launch `dist\FTPDX.exe`.

### GitHub Actions Automated Releases
Pushing any `v*` tag (e.g. `v0.5.3`) triggers `.github/workflows/build-and-release.yml` to automatically build and publish both lightweight and standalone Windows x64 ZIP archives (including `README.txt`, `README.en.txt`, and `lang/`) on the [Releases](https://github.com/salessystem-inc/ftpdx/releases) page.

---

## Documentation (Japanese / English)

| Document | English | 日本語 |
|---|---|---|
| **Documentation Index** | [`docs/en/README.md`](./docs/en/README.md) | [`docs/README.md`](./docs/README.md) |
| **User Manual (Plain Text)** | [`README.en.txt`](./README.en.txt) | [`README.txt`](./README.txt) |
| **Changelog** | [`CHANGELOG.en.md`](./CHANGELOG.en.md) | [`CHANGELOG.md`](./CHANGELOG.md) |
| **Contributing Guide** | [`CONTRIBUTING.en.md`](./CONTRIBUTING.en.md) | [`CONTRIBUTING.md`](./CONTRIBUTING.md) |
| **System Specification** | [`docs/en/01_SYSTEM_SPECIFICATION.md`](./docs/en/01_SYSTEM_SPECIFICATION.md) | [`docs/01_SYSTEM_SPECIFICATION.md`](./docs/01_SYSTEM_SPECIFICATION.md) |
| **Functional Specification** | [`docs/en/02_FUNCTIONAL_SPECIFICATION.md`](./docs/en/02_FUNCTIONAL_SPECIFICATION.md) | [`docs/02_FUNCTIONAL_SPECIFICATION.md`](./docs/02_FUNCTIONAL_SPECIFICATION.md) |
| **Architecture & Design** | [`docs/en/03_DESIGN_AND_ARCHITECTURE.md`](./docs/en/03_DESIGN_AND_ARCHITECTURE.md) | [`docs/03_DESIGN_AND_ARCHITECTURE.md`](./docs/03_DESIGN_AND_ARCHITECTURE.md) |
| **Build & Release Guide** | [`docs/en/04_BUILD_AND_RELEASE_GUIDE.md`](./docs/en/04_BUILD_AND_RELEASE_GUIDE.md) | [`docs/04_BUILD_AND_RELEASE_GUIDE.md`](./docs/04_BUILD_AND_RELEASE_GUIDE.md) |
| **Language Pack Guide** | [`lang/README.txt`](./lang/README.txt) | [`lang/README.txt`](./lang/README.txt) |

---

## Author & License

Copyright (c) 2026 **salessystem-inc**  
Released under the [MIT License](./LICENSE).
