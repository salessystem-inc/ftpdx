<p align="right">
  <a href="../03_DESIGN_AND_ARCHITECTURE.md">日本語</a> | <b>English</b> | <a href="./README.md">Index</a>
</p>

# FTPDX Internal Design & Architecture

## 1. Architecture Overview

FTPDX separates concerns into three clean layers: UI (Presentation), Transfer Engine (Core Logic), and Persistence / Migration / Localization.

```text
+-----------------------------------------------------------------------+
|  UI Layer (WinForms STA Thread)                                       |
|  - MainForm.cs            : FFFTP-like 2-pane UI, 100ms batch refresh |
|  - ThemeManager.cs        : Light/Dark themes, Sun/Moon/Globe icons   |
+-----------------------------------+-----------------------------------+
                                    | async/await, Callbacks, Events
                                    v
+-----------------------------------------------------------------------+
|  Core Engine Layer (ThreadPool / Async Tasks)                         |
|  - FtpTransferEngine.cs   :                                           |
|      [1] Browse Client     (_browseLock + 30s Keep-Alive + Profile)   |
|      [2] Scan Client       (Dedicated recursive scan + reconnect)     |
|      [3] Worker Pool       (Channel<TransferJob> + N AsyncFtpClients) |
+-----------------------------------+-----------------------------------+
                                    |
                                    v
+-----------------------------------------------------------------------+
|  Persistence, Migration & Localization Layer                          |
|  - BookmarkManager.cs     : DPAPI encryption + prefix search          |
|  - FfftpIniMigrator.cs    : FFFTP INI import/export + AES-256-CBC(0C) |
|  - LocalizationManager.cs : Built-in ja/en + external JSON lang packs |
|  - AppSettings.cs         : Atomic settings.json persistence          |
+-----------------------------------------------------------------------+
```

---

## 2. Class Responsibilities

| Class / Record | File | Responsibilities |
|---|---|---|
| `Program` | `Program.cs` | Legacy codepage registration, global unhandled exception hooks, 1MB rotating `error.log` with credential masking |
| `MainForm` | `MainForm.cs` | Layout, live theme/language switching, shortcuts, re-entrancy guards, 100ms UI updates |
| `FtpTransferEngine` | `FtpTransferEngine.cs` | FTP/FTPS sessions, profile caching, Keep-Alive, multi-delimiter recursive extraction, top-level transfer preview, fail-safe parallel pre-upload backup, parallel pool, retries |
| `BookmarkManager` / `FtpBookmark` | `BookmarkManager.cs` | Atomic JSON persistence, DPAPI encryption/decryption, tiered prefix filtering |
| `FfftpIniMigrator` | `FfftpIniMigrator.cs` | FFFTP/FTPDX INI parsing/writing, encoding auto-detection, 0C/0A password crypto |
| `LocalizationManager` | `LocalizationManager.cs` | Built-in `ja`/`en` dictionaries, external `lang/*.json` loading, validation, import & template export |
| `AppSettingsManager` / `AppSettings` | `AppSettings.cs` | Atomic persistence for theme, language, window size, filter, and pre-upload backup defaults |
| `StartupManager` | `StartupManager.cs` | Manages Windows login startup registration (`HKCU\...\Run`) |
| `InstallerEngine` / `SetupForm` | `installer/*.cs` | Embedded payload extraction (Zip Slip / Zip Bomb guards), STA-COM `.lnk` creation, startup/uninstall registry setup, injection-free PowerShell self-cleanup |
| `ThemeManager` / `UiTheme` / `ThemedColorTable` | `ThemeManager.cs` | Light/Dark palettes, GDI+ Sun/Moon/Globe & file icons, menu styling |
| `BufferedListView` / `FileListSorter` | `ThemeManager.cs` | Double-buffered `ListView` and language-independent column sorting |

---

## 3. Threading, Synchronization & Resource Safety

- **Strict Thread Separation**: UI thread (STA) handles rendering and user events only; all network I/O and directory scans execute asynchronously on the ThreadPool.
- **Pull-Based 100ms UI Updates**: Progress counters (`Volatile` / `Interlocked`) and log entries (`ConcurrentQueue<string>`) are drained in batches every 100ms, preventing UI thread starvation.
- **Concurrency Guards**: `_browseLock` (`SemaphoreSlim(1,1)`) prevents control-socket interleaving between Keep-Alive and user commands; `_isTransferring` blocks concurrent transfer starts; `_remoteLoadSeq` discards stale directory responses; `_globalThrottleUntilTicks` coordinates `421` backoff lock-free across workers.
- **GDI Handle Hygiene**: `ReplaceToolStripImage` disposes previous Sun/Moon/Globe bitmaps on every theme change, and `FormClosing` disposes all menu images and `ImageList` resources cleanly.

---

## 4. Roadmap

- **SFTP (SSH File Transfer Protocol)**: v2.6.35 targets FTP / FTPS; SFTP can be added via `SSH.NET` behind a unified transfer interface.
- **Persistent Transfer Queue**: Save pending jobs to JSON for cross-restart resumption.
- **Community Language Packs**: Expand built-in/community JSON packs under `lang/`.

## v1.3.0 Architecture Extensions
- Centralized diff comparison, synchronized browsing, and server protection policies inside `FTPDX.Core` for identical behavior across Windows (WinForms) and macOS/Linux (Avalonia UI) and reuse in future mirroring, CLI, and local MCP integrations.
