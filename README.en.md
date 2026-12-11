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

A **lightweight, crash-proof, always-connected** cross-platform parallel file transfer client for **Windows, macOS, and Linux** supporting **FTP / FTPS / SFTP / WebDAV / Amazon S3** (built with C# / .NET 10 LTS).

- **Version**: `v1.1.33`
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

## Key Features (v1.1.33)

| Feature | Description |
|---|---|
| **5 Protocols in One Client** | Supports **FTP (Plain)**, **FTPS (Auto / Explicit / Implicit, TLS 1.2/1.3 enforced, port 990 hint)**, **SFTP (SSH.NET, host-key fingerprint prompt, private key auth)**, **WebDAV (HTTP/HTTPS, custom base path)**, and **Amazon S3 (signed API, region, path-style, session token, unsupported-key protection)**. |
| **3-OS Cross-Platform Architecture** | Built on shared `FTPDX.Core` (.NET 10 LTS) with native High-DPI WinForms on **Windows 10/11** and Avalonia UI 11.3.23 on **macOS 14+ (Apple Silicon / Intel)** and **Linux (x64)**. |
| **High-Speed Parallel Worker Pool & Keep-Alive** | Channel-based worker pool (1–16 concurrent connections) reusing connections and negotiated profiles, paired with 30-second `NOOP` keep-alive and automatic forced reconnect on TCP half-open drops. |
| **Automatic Pre-Upload Remote Backup (Local)** | Automatically downloads existing server files in parallel before overwriting (`BackupRoot\Site\YYYYMMDD_HHMMSS\remote-path`). Aborts safely if destination is unset, backup fails, or disk space is low; supports per-bookmark settings. |
| **Server-Side Old File Archiving & Recovery Journal** | Archives overwritten remote files on the server (**in-place timestamp rename** or **move to remote trash folder**) with per-site security acknowledgement and a **Recovery Journal** UI for safe rollback or pending recovery resolution. |
| **Resilient Retry, Atomic Save & Collision Defense** | Error-code-aware exponential backoff with jitter, dynamic `421` throttling, atomic `.ftpdxtmp` downloads, same-size skip, ownership-map protection for existing local files, case-only upload collision blocking (non-S3), and one-click batch retry. |
| **Mistake-Proof FFFTP-Style 2-Pane UI** | Exclusive check gating (Local = Upload only / Remote = Download only), top-level **Transfer Preview** with strict confirmation-to-execution session & path binding, FFFTP-style **Upload Overwrite Confirmation** (with "Always overwrite" and menu toggle to re-enable), close guards during remote mutations/recovery, drag-and-drop support, and Sun/Moon theme buttons. |
| **Selective Folder Extraction Download** | Off and empty by default for general-purpose use. When enabled, separate multiple folder names with `/` (e.g., `data/images`) to extract matching subfolders with loop protection and scan retries. |
| **OS-Native Encrypted Bookmarks & Prefix Search** | Protects credentials using **Windows DPAPI**, **macOS Keychain (native `Security.framework` P/Invoke)**, or **Linux Secret Service (`libsecret` non-destructive `key_id` storage + headless `0600` key-file fallback)** with AES-256-GCM key-ID binding and safe legacy migration. Includes instant prefix search (`Ctrl+B` / `Cmd+B`) and automatic initial remote folder restore. |
| **FFFTP-Compatible INI Migration & Custom Languages** | Import and export FFFTP INI (`ffftp.ini`) with explicit cancel-vs-continue confirmation on undecrypted passwords. Switch Japanese / English instantly via the Globe menu or drop/upload custom JSON language packs. |
| **3-OS Automated Testing & Signing CI/CD** | Runs **459 automated regression tests** across Windows, macOS, and Ubuntu (including real Linux Secret Service E2E under `ja_JP.UTF-8` locale) plus NuGet high-severity vulnerability enforcement (`NU1903`/`NU1904`). Built-in Windows Azure Artifact Signing (OIDC) and macOS Developer ID signing/notarization pipeline. |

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
   - **Installer Edition**: `dist-installer\FTPDX_Setup_v1.1.33.exe` (or `dist-installer-standalone\FTPDX_Setup_v1.1.33_standalone.exe`)
   - **Portable Edition**: `dist\FTPDX.exe` (or `dist-standalone\FTPDX.exe`)

### macOS / Linux (.NET 10 SDK)
```bash
git clone https://github.com/salessystem-inc/ftpdx.git
cd ftpdx
dotnet test tests/FTPDX.Core.Tests/FTPDX.Core.Tests.csproj -c Release
dotnet run --project src/FTPDX.Desktop/FTPDX.Desktop.csproj -c Release
```

### GitHub Actions Automated Releases
Pushing any `v*` tag (e.g., `v1.1.33`) triggers `.github/workflows/build-and-release.yml` to run all 459 tests across 3 OSes and publish all 8 release assets plus `SHA256SUMS.txt` to [Releases](https://github.com/salessystem-inc/ftpdx/releases). For enabling production code signing (Windows Azure Artifact Signing OIDC / macOS Developer ID + Notarization), see [`docs/en/04_BUILD_AND_RELEASE_GUIDE.md`](./docs/en/04_BUILD_AND_RELEASE_GUIDE.md).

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
