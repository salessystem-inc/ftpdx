<p align="right">
  <a href="../01_SYSTEM_SPECIFICATION.md">日本語</a> | <b>English</b> | <a href="./README.md">Index</a>
</p>

# FTPDX System Specification

- **Product**: FTPDX
- **Version**: v2.3.23
- **Author**: salessystem-inc
- **Official Website**: https://ftpdx.jp/
- **Repository**: https://github.com/salessystem-inc/ftpdx
- **Target OS**: Windows 10 / Windows 11 (x64 / ARM64 / x86)
- **License**: MIT License

---

## 1. Background & Objectives

Traditional Windows FTP clients (such as FFFTP) frequently encounter operational bottlenecks when transferring tens of thousands of files or maintaining long-running sessions:

1. Severe UI slowdown or freezing caused by per-file synchronous operations and unthrottled UI repaints.
2. Frequent idle disconnects from FTP servers requiring manual reconnection or application restart.
3. Lack of built-in selective bulk extraction (e.g., downloading only `data` subfolders across many remote project directories).

**FTPDX** solves these challenges from first principles as a lightweight, crash-proof, always-connected, multi-language open-source Windows application.

---

## 2. System Requirements & Tech Stack

| Category | Specification |
|---|---|
| Language | C# 14 (.NET 10 LTS) |
| UI Framework | .NET 10 LTS (`net10.0-windows` WinForms / `net10.0` Avalonia UI 11.3.23 for macOS 14+ & Linux) |
| FTP/FTPS Engine | FluentFTP 52.1.0 |
| Credential Encryption | `System.Security.Cryptography.ProtectedData` 8.0.0 (Windows DPAPI) / FFFTP-compatible AES-256-CBC (0C) |
| Character Encodings | UTF-8 + `System.Text.Encoding.CodePages` 8.0.0 (Shift_JIS / CP932 support) |
| Localization | Built-in `ja` / `en` + external JSON language packs (`lang\*.json`, `%AppData%\FTPDX\lang\*.json`) |
| Build Pipeline | Single-click `.bat` with auto OS arch detection, auto `.NET 10 SDK` installation, and single-file `.exe` publish |
| CI/CD | GitHub Actions (`windows-latest`) automated build & tagged release packaging |
| Distribution | Portable EXE (`dist\FTPDX.exe`, `dist-standalone\FTPDX.exe`) and native Windows Setup Installer EXE (`dist-installer\FTPDX_Setup_v2.3.23.exe`, `dist-installer-standalone\FTPDX_Setup_v2.3.23_standalone.exe`) |

---

## 3. Repository & Directory Structure

```text
ftpdx/
├── .github/
│   ├── ISSUE_TEMPLATE/
│   │   ├── bug_report.md                 # Bug report template
│   │   └── feature_request.md            # Feature request template
│   └── workflows/
│       └── build-and-release.yml         # GitHub Actions CI/CD workflow
├── docs/
│   ├── README.md                         # Documentation Index (Japanese)
│   ├── 01_SYSTEM_SPECIFICATION.md        # System Specification (Japanese)
│   ├── 02_FUNCTIONAL_SPECIFICATION.md    # Functional Specification (Japanese)
│   ├── 03_DESIGN_AND_ARCHITECTURE.md     # Architecture & Design (Japanese)
│   ├── 04_BUILD_AND_RELEASE_GUIDE.md     # Build & Release Guide (Japanese)
│   └── en/
│       ├── README.md                     # Documentation Index (English)
│       ├── 01_SYSTEM_SPECIFICATION.md    # This document
│       ├── 02_FUNCTIONAL_SPECIFICATION.md# Functional Specification (English)
│       ├── 03_DESIGN_AND_ARCHITECTURE.md # Architecture & Design (English)
│       └── 04_BUILD_AND_RELEASE_GUIDE.md # Build & Release Guide (English)
├── lang/
│   ├── ja.json                           # Japanese language pack
│   ├── en.json                           # English language pack
│   └── README.txt                        # Language pack creation guide
├── installer/
│   ├── FTPDX.Setup.csproj                # Native .NET 10 LTS Windows Setup & Uninstaller project
│   ├── Program.cs                        # Installer entry point (--uninstall / --quiet flags)
│   ├── InstallerEngine.cs                # Extraction, shortcuts, startup, registry & safe uninstall
│   └── SetupForm.cs                      # Unified-design (Light/Dark, JA/EN, 3-step card UI) DPI-safe Setup & Uninstall GUI
├── FTPDX.csproj                          # Main app project file, NuGet refs, lang bundling
├── StartupManager.cs                     # Windows login auto-start (HKCU Run) helper
├── build.bat                             # Standard build (Portable EXE + Setup EXE)
├── build_installer.bat                   # Dedicated Installer + Portable build script
├── build_standalone.bat                  # Self-contained build (Standalone Portable + Setup EXE)
├── Program.cs                            # Entry point, global exception hooks, codepages init
├── AppSettings.cs                        # Atomic persistence for theme, language, and UI prefs
├── BookmarkManager.cs                    # DPAPI-encrypted bookmarks + prefix search
├── FfftpIniMigrator.cs                   # FFFTP-compatible INI import/export migrator
├── LocalizationManager.cs                # Built-in & external JSON localization engine
├── ThemeManager.cs                       # Light/Dark themes, Sun/Moon/Globe icons, sorter
├── UploadRecoveryJournal.cs              # Persistent recovery journal (schema/gen/SHA-256/Mutex/resource locks)
├── FtpTransferEngine.cs                  # Keep-Alive, recursive scan, parallel transfer, retry
├── tests/FTPDX.Tests/                    # Automated xUnit regression test suite
├── MainForm.cs                           # FFFTP-like 2-pane UI and event orchestration
├── README.md / README.en.md              # GitHub homepages (JA / EN)
├── README.txt / README.en.txt            # End-user manuals (JA / EN)
├── CHANGELOG.md / CHANGELOG.en.md        # Changelogs (JA / EN)
├── CONTRIBUTING.md / CONTRIBUTING.en.md  # Contributing guides (JA / EN)
├── LICENSE                               # MIT License
├── THIRD_PARTY_NOTICES.md                # Third-party open-source notices
├── .gitignore / .gitattributes           # Git exclusions & line-ending rules
```

---

## 4. Configuration & Data Schemas

All user settings, encrypted bookmarks, and imported language packs are stored atomically under `%AppData%\FTPDX\` to prevent accidental repository commits and avoid UAC permission issues.

### 4.1 Bookmarks (`%AppData%\FTPDX\bookmarks.json`)

| Field | Type | Description |
|---|---|---|
| `Name` | string | Bookmark display name (case-insensitive unique key) |
| `Host` | string | FTP server hostname or IP address |
| `Port` | int | Port number (1–65535, default: 21) |
| `User` | string | Username |
| `EncryptedPassword` | string | Base64-encoded Windows DPAPI ciphertext |
| `Encryption` | int | `0`: Auto, `1`: PlainFtp, `2`: ExplicitFtps, `3`: ImplicitFtps |
| `AllowInvalidCert` | bool | Allow self-signed or unverified TLS certificates (default: `false` = TLS certificate validation ON) |
| `EnableFolderFilter` | bool | Toggle selective folder extraction (default: `false`) |
| `FilterFolder` | string | Folder names separated by `/` or invalid filename chars (default: `""`) |
| `Workers` | int | Concurrent transfer workers (1–16, default: 5) |
| `LocalDir` | string | Initial local directory |
| `InitialRemoteDir` | string | Initial remote directory (default: `"/"`) |
| `EnableUploadBackup` | bool? | Optional per-bookmark pre-upload backup override (`null` inherits global setting) |
| `UploadBackupDir` | string | Optional per-bookmark local backup root folder (default: `""`) |

### 4.2 Application Settings (`%AppData%\FTPDX\settings.json`)

| Field | Type | Default | Description |
|---|---|---|---|
| `SettingsVersion` | int | `3` | Internal schema migration version |
| `ThemeName` | string | `"Light"` | `"Light"` (default) or `"Dark"` |
| `LanguageCode` | string | `"ja"` | Active language code (`"ja"`, `"en"`, or custom JSON `code`) |
| `WindowWidth` / `WindowHeight` | int | `1280` / `800` | Last saved normal window dimensions |
| `LastLocalDir` | string | `""` | Last visited local path |
| `EnableFolderFilter` | bool | `false` | Selective folder extraction enabled flag |
| `LastFilterFolders` | string | `""` | Last folder filter string |
| `DefaultWorkers` | int | `5` | Default parallel worker count |
| `SkipSameSize` | bool | `true` | Skip same-size files on download |
| `AlwaysOverwriteOnUpload` | bool | `false` | Skip per-file overwrite prompts during upload (default: `false` = ask) |
| `EnableUploadBackup` | bool | `false` | Enable automatic pre-upload backup of existing remote files |
| `UploadBackupDir` | string | `""` | Local root directory for pre-upload remote backups |

### 4.3 Custom Language Packs (`lang\*.json` / `%AppData%\FTPDX\lang\*.json`)
```json
{
  "code": "fr",
  "name": "Français",
  "author": "Contributor Name",
  "version": "2.3.23",
  "strings": {
    "menu.conn": "&Connexion"
  }
}
```

---

## 5. Security Model

1. **DPAPI Credential Protection**: Passwords are encrypted with `ProtectedData.Protect(..., DataProtectionScope.CurrentUser)` and never persisted in plaintext.
2. **Backward-Compatible Entropy**: Application-specific entropy (`FTPDX.Bookmark.v0.1.0`) is preserved across releases so existing bookmarks remain decryptable after upgrades.
3. **Cross-Machine Isolation**: Copying `bookmarks.json` to another machine or Windows user fails decryption safely and returns an empty string without crashing.
4. **Path Traversal, Reserved Device & Symlink Defense**: Downloaded paths enforce `Path.GetFullPath` base-directory containment in addition to `.`/`..` stripping and Windows reserved device sanitization. Upload scans skip `FileAttributes.ReparsePoint` to prevent unintended exfiltration or loops through symlinks/junctions.
5. **TLS 1.2/1.3 Enforcement**: Forces `SslProtocols.Tls12 | SslProtocols.Tls13` (blocking SSL3/TLS 1.0/1.1 downgrade) and logs explicit security warnings for plain FTP or unverified certificates.
6. **Injection, DoS & CI/CD Hardening**: Blocks CRLF/control characters in hosts, users, and paths; launches `explorer.exe` and `powershell.exe` via absolute system paths with `ArgumentList` and environment variables (zero shell injection / zero `%TEMP%` `.cmd` TOCTOU); enforces size/entry caps on INI (10MB), language JSON (2MB / 2,000 keys), and setup ZIP (500 entries / 500MB); masks credentials in rotating 1MB `error.log`; and separates GitHub Actions `build` (`contents: read`) from tag-only `release` (`contents: write`).

## v1.3.0 Feature Modules
- `src/FTPDX.Core/DirectoryDiffEngine.cs`: GUI-independent async diff comparison (8 statuses), 6 diff filters, wildcard/Japanese name filtering, hidden-file detection, and accessible Light/Dark styles.
- `src/FTPDX.Core/SynchronizedBrowsingHelper.cs`: Bi-directional synchronized browsing path resolution across distinct local/remote root folders.
- `src/FTPDX.Core/ServerProtectionPolicy.cs`: Environment classification, accent colors, protection levels (Normal / StrictConfirm / ReadOnly), 9-point `UploadTransferPlanGuard`, and symlink-aware workspace boundary validation.

## Auto-Compression & v2.3.23 Performance Architecture

- **Overview (Default ON)**: Transparently compresses transfer traffic only on compatible servers/protocols without altering stored filenames, extensions, sizes, or SHA-256 hashes, requiring zero server software installation or configuration changes.
- **Protocol Matrix**:
  - **SFTP**: Supported (SSH.NET delayed post-auth `zlib@openssh.com` preferred, `zlib` secondary, automatic `none` / fallback with 60-minute TTL cache).
  - **WebDAV Download**: Supported (`HttpClient.AutomaticDecompression` stays `None` globally; only compressible `GET` downloads send `Accept-Encoding: gzip, deflate` and stream-decompress verified `Content-Encoding` responses while counting exact wire vs. plaintext bytes; `.gz`/`.zip` archives and all uploads remain untouched raw bytes).
  - **Adaptive Runtime Performance Guard**: Evaluates measured throughput, CPU usage (>=85%), and measured wire savings (<5%) during steady states (never competing with Auto-Turbo 2.0 ramping), automatically switching future connections to standard transfer after 2 consecutive degraded windows and caching the comparison for 60 minutes.
  - **FTP / FTPS**: Standard transfer maintained because `FluentFTP 52.1.0` does not natively support `MODE Z` compressed data streams.
  - **Amazon S3**: Standard transfer maintained to preserve object `Content-Encoding` and metadata integrity.
- **Auto-Turbo 2.0 Anti-Oscillation & Parallel PreScan**: Adds a 25-second optimized hold window, 3-consecutive-window sustained-drop gating before downward probing, queue-tail concurrency locking, explicit metric basis logging (`files/s` vs `MB/s`), and safe depth-level parallel parent-directory pre-scanning (up to 4 workers).
