<p align="right">
  <a href="./README.md">日本語</a> | <b>English</b>
</p>

# FTPDX

[![Build and Release](https://github.com/salessystem-inc/ftpdx/actions/workflows/build-and-release.yml/badge.svg)](https://github.com/salessystem-inc/ftpdx/actions/workflows/build-and-release.yml)
[![Release](https://img.shields.io/github/v/release/salessystem-inc/ftpdx?include_prereleases)](https://github.com/salessystem-inc/ftpdx/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](./LICENSE)
[![.NET 10 LTS](https://img.shields.io/badge/.NET-10.0%20LTS-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Platform](https://img.shields.io/badge/Platform-Windows%20%7C%20macOS%20%7C%20Linux-0078D6)]()
[![Protocols](https://img.shields.io/badge/Protocols-FTP%20%7C%20FTPS%20%7C%20SFTP%20%7C%20WebDAV%20%7C%20S3-0EA5E9)]()
[![Website](https://img.shields.io/badge/Website-ftpdx.jp-10B981)](https://ftpdx.jp/)

**Move massive file batches faster—and safer.**  
A cross-platform parallel file transfer client (**Windows / macOS / Linux**) supporting **FTP / FTPS / SFTP / WebDAV / Amazon S3** (C# / .NET 10 LTS), combining **Auto-Turbo adaptive concurrency** with **pre-upload backups and production server protection**.

- **Version**: `v2.7.34`
- **Author**: [`salessystem-inc`](https://github.com/salessystem-inc)
- **Official Website**: https://ftpdx.jp/
- **Repository**: https://github.com/salessystem-inc/ftpdx
- **License**: MIT License

> [!NOTE]
> **Notice on Code Signing**  
> Organization verification for Windows (Azure Artifact Signing) and macOS (Apple Developer ID / Notarization) certificates is currently in progress. Until verification completes, current release binaries are temporarily published unsigned and may trigger OS security prompts on first launch. Once verification completes, subsequent releases will transition to signed and notarized binaries.
>
> - **Windows**: Verify the downloaded file against `SHA256SUMS.txt` on [Releases](https://github.com/salessystem-inc/ftpdx/releases), then click **More info → Run anyway** if SmartScreen prompts.
> - **macOS**: Allow launch via **System Settings → Privacy & Security → Open Anyway** on first launch.
> - All binaries are transparently built from this open-source (MIT) repository via GitHub Actions, and you may also build directly from source at any time.

---

## Key Features (v2.7.34)

| Feature | Description |
|---|---|
| **⚡ Auto-Turbo 2.0 (Throughput-Driven Adaptive Concurrency) & Performance Reports** | Starts safely at **5 workers** and dynamically optimizes concurrency using live **MB/s** and **files/s** throughput windows with file-size bucket awareness (**FTP / FTPS / SFTP: up to 32 workers**; HTTP-parallel **Amazon S3 / WebDAV: up to 64 workers**), stepping down automatically when throughput degrades and generating a phase-breakdown **Transfer Performance Report** (exportable locally as JSON/CSV). Immediately learns and caches per-server safe caps on `421` / `429` / `503` or connection limits (with TTL expiration and a menu action to reset caps). Includes 11+ manual high-concurrency warnings and preserves existing users' manual worker counts on upgrade. |
| **High-Speed Small-File Batches (Parent Cache & Upfront Mkdir)** | Pre-scans unique parent folders once shallow-to-deep and pre-creates missing directories upfront to cut redundant `MLST` / `LIST` / `SIZE` round-trips. Existing files, directory conflicts, symlinks, case-collisions, and unverified dotfiles are never skipped from live verification—keeping commit-time safety 100% intact. |
| **5 Protocols in One Client** | Supports **FTP (Plain)**, **FTPS (Auto / Explicit / Implicit, TLS 1.2/1.3 enforced, port 990 hint, ProFTPD empty-folder handling)**, **SFTP (SSH.NET, host-key fingerprint prompt, private key auth)**, **WebDAV (HTTP/HTTPS, custom base path)**, and **Amazon S3 (signed API, region, path-style, session token, case-sensitive diffing)**. |
| **Production Server Protection** | Configure per-bookmark **Production / Staging / Test / Dev** labels, custom accent color bars (WCAG >= 4.5:1 guaranteed), **Read-Only mode**, **mandatory pre-upload backup**, **strict upload confirmation**, and **local/remote workspace boundaries** in a 4-tab dialog. Always-visible session strip & async pending-recovery badge. |
| **Directory Diff Highlighting & Synchronized Browsing** | Highlights and filters new, modified, size-mismatch, and incomparable files across local and remote panes, paired with **Synchronized Browsing** that mirrors directory navigation across both panes automatically. |
| **Pre-Upload Local Backup, Server Archiving & Recovery Journal** | Downloads overwritten remote files to local backup storage in parallel before uploading (with `manifest.json` verification), plus optional server-side archiving (in-place rename or remote trash folder) and a **Recovery Journal** UI for safe rollback/recovery. |
| **Resilient Retry, Keep-Alive & Detailed Failure List** | 30-second `NOOP` keep-alive with forced reconnect, error-code exponential backoff with jitter, atomic `.ftpdxtmp` transfers, same-size skip, ownership-map local file protection, full cancellation recovery into retry lists, and an auto-sized failed list (preserving manual column drags) with full tooltips & copyable details on all 3 OSes. |
| **Refined FFFTP-Style 2-Pane UI (3 OSes)** | Shared `FTPDX.Core` (.NET 10 LTS) powering High-DPI WinForms on **Windows 10/11** and Avalonia UI 11.3.23 on **macOS 14+ (Apple Silicon / Intel)** & **Linux (x64)**. Features collapsible transfer settings (with live summary), collapsible bottom log panel (height persistence & High-DPI safe), top-level **Transfer Preview**, drag-and-drop, and Light/Dark themes. |
| **OS-Native Encrypted Bookmarks & FFFTP INI Migration** | Protects credentials via **Windows DPAPI**, **macOS Keychain**, or **Linux Secret Service (`libsecret`)** + AES-256-GCM. Instant prefix search (`Ctrl+B` / `Cmd+B`), FFFTP INI (`ffftp.ini`) import/export, Japanese/English instant toggle, and custom JSON language packs. |
| **3-OS Automated Testing & CI/CD** | Runs the cross-platform Core regression suite across Windows, macOS, and Ubuntu, plus real Linux Secret Service E2E tests and Windows-specific integration/installer tests, with NuGet vulnerability blocking (`NU1903`/`NU1904`). |

---

## Downloads & Installation (8 Release Assets + `SHA256SUMS.txt`)

Download prebuilt packages for your OS from [Releases](https://github.com/salessystem-inc/ftpdx/releases). Every release includes `SHA256SUMS.txt` for integrity verification.

| OS | Release Files | Notes & Requirements |
|---|---|---|
| **Windows 10 / 11 (x64)** | `FTPDX-Setup-win-x64-standalone.exe`<br>`FTPDX-win-x64-standalone.zip` | **Standalone (Recommended)**: Bundles `.NET 10 LTS` (no separate runtime needed). Setup EXE supports Desktop/Start Menu shortcuts, Launch at Windows Startup, and clean uninstall (no admin rights required). |
| **Windows 10 / 11 (x64)** | `FTPDX-Setup-win-x64-light.exe`<br>`FTPDX-win-x64-light.zip` | **Lightweight**: Smallest download; requires **`.NET 10 Desktop Runtime 10.0.15` or later** ([Official Download](https://dotnet.microsoft.com/download/dotnet/10.0)). |
| **macOS 14 (Sonoma) or later** | `FTPDX-macos-arm64.dmg` (Apple Silicon)<br>`FTPDX-macos-x64.dmg` (Intel) | **Self-Contained `.app` (Avalonia UI 11.3.23)**: Open the `.dmg` and drag `FTPDX.app` into `Applications`. |
| **Linux (x64)** | `FTPDX-linux-x64.deb` (Debian / Ubuntu)<br>`FTPDX-linux-x64.tar.gz` (Portable) | **Self-Contained (Avalonia UI 11.3.23)**: Install `.deb` via `sudo apt install ./FTPDX-linux-x64.deb` (launch via menu or `ftpdx`), or run portable via `tar -xzf FTPDX-linux-x64.tar.gz && ./ftpdx/FTPDX`. |

- **User Data Location**:
  - **Windows**: `%APPDATA%\FTPDX`
  - **macOS**: `~/Library/Application Support/FTPDX` (`0700` / `0600` POSIX permissions)
  - **Linux**: `~/.config/ftpdx` or `$XDG_CONFIG_HOME/ftpdx` (`0700` / `0600` POSIX permissions)

---

## Quick Start (Building from Source)

### Windows (Automatic .NET 10 SDK Setup)
1. Clone the repository:
   ```bat
   git clone https://github.com/salessystem-inc/ftpdx.git
   cd ftpdx
   ```
2. Double-click `build.bat` (or `build_installer.bat`) — or `build_standalone.bat` for self-contained builds with `.NET 10` bundled.
   - Automatically detects your Windows architecture (`x64` / `arm64` / `x86`), installs `.NET 10 SDK` if missing, and builds **both the Portable EXE and the Windows Setup Installer EXE**.
3. Run your preferred edition:
   - **Installer Edition**: `dist-installer\FTPDX_Setup_v2.7.34.exe` (or `dist-installer-standalone\FTPDX_Setup_v2.7.34_standalone.exe`)
   - **Portable Edition**: `dist\FTPDX.exe` (or `dist-standalone\FTPDX.exe`)

### macOS / Linux (.NET 10 SDK)
```bash
git clone https://github.com/salessystem-inc/ftpdx.git
cd ftpdx
dotnet test tests/FTPDX.Core.Tests/FTPDX.Core.Tests.csproj -c Release
dotnet run --project src/FTPDX.Desktop/FTPDX.Desktop.csproj -c Release
```

### GitHub Actions Automated Releases
Pushing any `v*` tag (e.g., `v2.7.34`) triggers `.github/workflows/build-and-release.yml` to run the cross-platform Core, Windows, and Linux Secret Service test suites across 3 OSes and publish all 8 release assets plus `SHA256SUMS.txt` to [Releases](https://github.com/salessystem-inc/ftpdx/releases). For enabling production code signing (Windows Azure Artifact Signing OIDC / macOS Developer ID + Notarization), see [`docs/en/04_BUILD_AND_RELEASE_GUIDE.md`](./docs/en/04_BUILD_AND_RELEASE_GUIDE.md).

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
