<p align="right">
  <a href="./README.md">日本語</a> | <b>English</b>
</p>

# FTPDX

[![Build and Release](https://github.com/salessystem-inc/ftpdx/actions/workflows/build-and-release.yml/badge.svg)](https://github.com/salessystem-inc/ftpdx/actions/workflows/build-and-release.yml)
[![Release](https://img.shields.io/github/v/release/salessystem-inc/ftpdx?include_prereleases)](https://github.com/salessystem-inc/ftpdx/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](./LICENSE)
[![.NET 10 LTS](https://img.shields.io/badge/.NET-10.0%20LTS-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Platform](https://img.shields.io/badge/Platform-Windows%20%7C%20macOS%20%7C%20Linux-0078D6)]()
[![Website](https://img.shields.io/badge/Website-ftpdx.jp-10B981)](https://ftpdx.jp/)

A **lightweight, crash-proof, always-connected** multi-connection parallel FTP / FTPS client for Windows built with C# (.NET 10 WinForms).

- **Version**: `v1.1.5`
- **Author**: [`salessystem-inc`](https://github.com/salessystem-inc)
- **Official Website**: https://ftpdx.jp/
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
| **Automatic Pre-Upload Remote Backup** | Specify a local backup root once to automatically download existing server files in parallel before overwriting (`BackupRoot\Site\YYYYMMDD_HHMMSS\remote-path`). Aborts safely if backup fails or disk space is low; supports per-bookmark settings. |
| **Mistake-Proof FFFTP-Style 2-Pane UI** | Exclusive check gating (Local=Upload only / Remote=Download only), top-level **Transfer Preview**, FFFTP-style **Upload Overwrite Confirmation** (with 'Overwrite without asking in the future'), rename overwrite protection, download collision disambiguation, and Sun/Moon theme buttons. |
| **Multi-Language & Custom JSON Packs** | Switch between Japanese and English via the top-right Globe menu, or add any new language simply by uploading a JSON file (or dropping it into `lang/`). |
| **Encrypted Bookmarks & Prefix Search** | Passwords encrypted via Windows DPAPI (`ProtectedData`). Instant prefix search (`Ctrl+B`) with live filtering and autocomplete for large host lists. |
| **FFFTP-Compatible INI Migration** | Import hosts directly from FFFTP's INI export (`ffftp.ini`) and export bookmarks back to FFFTP-compatible INI format. |
| **Full FTPS & Security Hardening** | Enforces TLS 1.2 / 1.3; supports Auto, Plain FTP, Explicit / Implicit FTPS (port 990 hint). Includes path-traversal, CRLF injection, and symlink/reparse-point defenses. |
| **Installer & Portable Dual Editions** | Builds both a unified-design High-DPI Windows Setup EXE (Light/Dark + JA/EN toggle, 3-step card UI, Desktop/Start Menu shortcuts, Launch at Windows Startup, safe uninstaller) and a no-install Portable EXE. |

---

## Quick Start

### Building from Source (Automatic .NET 10 SDK Setup)
1. Clone the repository:
   ```bat
   git clone https://github.com/salessystem-inc/ftpdx.git
   cd ftpdx
   ```
2. Double-click `build.bat` (or `build_installer.bat`) — or `build_standalone.bat` for self-contained builds with .NET 10 bundled.
   - Automatically detects your Windows architecture (`x64` / `arm64` / `x86`), installs `.NET 10 SDK` if missing, and builds **both the Portable EXE and the Windows Setup Installer EXE**.
3. Choose either edition:
   - **Installer Edition**: Run `dist-installer\FTPDX_Setup_v1.1.5.exe` (or `dist-installer-standalone\FTPDX_Setup_v1.1.5_standalone.exe`) to choose Desktop/Start Menu shortcuts and Windows startup auto-launch.
   - **Portable Edition (No Install)**: Run `dist\FTPDX.exe` (or `dist-standalone\FTPDX.exe`) directly.

### Windows Runtime Requirements & Automated Releases
- **Windows Lightweight Editions** (`FTPDX-win-x64-light.zip` / `FTPDX-Setup-win-x64-light.exe`): Require **`.NET 10 Desktop Runtime 10.0.15` or later** ([Official Download](https://dotnet.microsoft.com/download/dotnet/10.0)).
- **Windows Standalone Editions** (`FTPDX-win-x64-standalone.zip` / `FTPDX-Setup-win-x64-standalone.exe`): Bundle `.NET 10 LTS` (no separate runtime required).
- Pushing any `v*` tag (e.g. `v1.1.5`) triggers `.github/workflows/build-and-release.yml` to automatically publish all 8 assets plus `SHA256SUMS.txt` on [Releases](https://github.com/salessystem-inc/ftpdx/releases): Windows (4), macOS `.dmg` (`arm64` / `x64`), and Linux (`.deb` / `.tar.gz`).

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

### macOS / Linux Installation (Avalonia UI 11, Self-Contained)

- **macOS 14 (Sonoma) or later (Apple Silicon / Intel)**:
  1. Download `FTPDX-macos-arm64.dmg` (Apple Silicon) or `FTPDX-macos-x64.dmg` (Intel) from Releases, open the disk image, and drag `FTPDX.app` into `Applications`.
  2. Official Developer ID signed and notarized releases launch directly without extra steps. (For local self-built or unsigned preview builds only, allow launch via macOS System Settings → Privacy & Security.)
- **Linux (Debian / Ubuntu / Portable x64)**:
  - `.deb` package: `sudo apt install ./FTPDX-linux-x64.deb` (launch via application menu or `ftpdx`)
  - Portable `.tar.gz`: `tar -xzf FTPDX-linux-x64.tar.gz && ./ftpdx/FTPDX`
- **User Data Location**: macOS stores settings in `~/Library/Application Support/FTPDX` and Linux in `~/.config/ftpdx` (`$XDG_CONFIG_HOME/ftpdx`) with `0700`/`0600` POSIX permissions.
