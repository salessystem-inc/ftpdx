<p align="right">
  <a href="../02_FUNCTIONAL_SPECIFICATION.md">日本語</a> | <b>English</b> | <a href="./README.md">Index</a>
</p>

# FTPDX Functional Specification

## 1. Connection, Keep-Alive & Auto-Reconnect

### 1.1 Connection Modes & Profile Caching
- Maintains a dedicated browse session (`_browseClient`) for interactive operations (directory listing, mkdir, rename, delete).
- Encryption modes selectable from the UI:
  - **Auto (Recommended)**: Uses FluentFTP `AutoConnect`. The negotiated `FtpProfile` is cached and reused across parallel transfer workers and reconnects to minimize handshake overhead.
  - **FTP (Plain)**: `FtpEncryptionMode.None`.
  - **FTPS (Explicit)**: `FtpEncryptionMode.Explicit` (`AUTH TLS`).
  - **FTPS (Implicit)**: `FtpEncryptionMode.Implicit` (auto-suggests port `990` when currently `21`).
- **TLS 1.2 / 1.3 Enforcement & Warnings**: Forces `SslProtocols.Tls12 | SslProtocols.Tls13` on initial and cached-profile reconnects (blocking SSL3/TLS 1.0/1.1 downgrade) and logs explicit warnings for plain FTP or unverified certificates.

### 1.2 Keep-Alive Heartbeat
- Runs a background `PeriodicTimer` every **30 seconds** sending `NOOP` while idle (`_browseLock.WaitAsync(0)` avoids interfering with active user commands).
- On `NOOP` failure or socket error (TCP half-open drop), disposes the stale client and immediately attempts forced reconnection.

### 1.3 Transparent Operation Auto-Reconnect
- `ListDirectoryAsync`, `CreateDirectoryAsync`, `RenameAsync`, and `DeleteItemAsync` share `ExecuteBrowseWithAutoReconnectAsync`, automatically forcing a fresh connection and retrying once on transient drops.

---

## 2. Selective Folder Extraction & Recursive Scan

- **Target Roots**: Uses checked items in the remote pane (mutually exclusive with local checks; checking remote items enables Download only while graying out Upload).
- **Folder Filter (Off & Empty by Default)**: Toggled via the "Extract folders only" checkbox (unchecked and empty by default for general-purpose use). Multiple folder names can be separated by `/` or any invalid Windows filename character (`/`, `\`, `|`, `:`, `*`, `?`, `<`, `>`) as well as `,`, `;`, `、` (e.g. `data/images/logs`, case-insensitive).
- **Resilience & Cycle Protection**: Runs on a dedicated scan client with up to 2 forced-reconnect retries on transient drops (`550` skipped immediately). Ignores symlinks, tracks visited paths (`visitedDirs`), caps recursion at depth 64, and deduplicates overlapping parent/child selections.

---

## 3. Parallel Transfer Engine & Fault Tolerance

- **Channel Worker Pool**: Feeds `Channel<TransferJob>` into `Math.Min(workers, jobCount)` concurrent workers (1–16) reusing persistent connections, staggered by `workerIdx * 80ms` to avoid simultaneous login bursts.
- **Status-Code-Aware Retry Policy (up to 4 retries per file)**:
  - `530` (Auth failure): Immediately halts all workers and records remaining jobs in the failed list.
  - `550` (Not found / Permission denied): Skips immediately without retrying and logs to the failed list.
  - `421` (Too many connections): Activates shared cross-worker throttling and waits $3000 \times 2^{\text{attempt}} + \text{Jitter}(150\text{–}650\text{ms})$ before reconnecting.
  - Other transient / socket errors: Reconnects and waits $1000 \times 2^{\text{attempt}} + \text{Jitter}(150\text{–}650\text{ms})$.
- **Atomic Persistence & Accurate Speed**: Verifies `FtpStatus` strictly, uses temporary `.ftpdxtmp` files for both downloads and uploads (uploads verify transferred size, switch via rename, and roll back automatically on swap failure), and deletes temp files on error/cancel. Same-size skipped files are counted separately as `Skipped` so reported throughput reflects actual transferred bytes.
- **Failed Transfers Tab**: Retains failed items across normal completion, cancellation, and auth stops for one-click batch retry.

---

## 4. UI/UX, Themes & Multi-Language System

### 4.1 Top Menu Bar (Sun/Moon Theme Buttons & Globe Language Menu)
- Left side: `Connection`, `Commands`, `View`, `Help` menus.
- Right side (right-aligned):
  - **Globe Language Dropdown**: Live switching between `日本語 (ja)`, `English (en)`, and any custom JSON language packs, plus **Add Language File (JSON)...**, **Export Language Template (JSON)...**, **Open Languages Folder**, and **Reload Language List**.
  - **Sun Icon (Light Mode)** & **Moon Icon (Dark Mode)**: Custom 16×16 GDI+ icon buttons with active highlight and check state for one-click theme switching.

### 4.2 Custom JSON Language Pack System
- Loads built-in `ja` and `en`, then overlays `<exe_dir>\lang\*.json` followed by `%AppData%\FTPDX\lang\*.json`.
- Uploading a JSON file via **Add Language File (JSON)...** validates the structure, saves atomically to `%AppData%\FTPDX\lang\<code>.json`, and switches the entire UI live without restarting.
- Missing translation keys gracefully fall back in order: `Current Language` → `English (en)` → `Japanese (ja)` → `Key`.

### 4.3 2-Pane Operations, Bookmark Prefix Search & Shortcuts
- **Bookmark Prefix Search (`Ctrl+B`)**: Priority filtering (Display name prefix → FFFTP group child name prefix → Host address prefix) with live match counter, `Enter` apply, `Down Arrow` open dropdown, `Esc` clear, combo autocomplete, and dynamic dropdown width.
- **Left Pane (Local)**: Drag & drop folders anywhere on the left pane from Explorer to set local directory (dropping files opens parent folder and selects them), direct path input, `..` parent item, language-independent sorting, and context menu.
- **Right Pane (Remote)**: Direct path input, live filter box, drag & drop instant parallel upload, `..` parent item, and context menu (mkdir, rename, delete, copy path).
- **Exclusive Direction Gating & Upload Confirmation**:
  - Checking items in the left (Local) pane automatically clears Remote checks and enables **Upload only** (Download is grayed out).
  - Checking items in the right (Remote) pane automatically clears Local checks and enables **Download only** (Upload is grayed out).
  - **Upload Confirmation & FFFTP-Style Per-File Overwrite Confirmation**:
    - All upload entry points prompt for start confirmation (default: Cancel). Downloads start immediately without confirmation.
    - When uploading a file that already exists on the remote server, parallel workers serialize on a lock and show an **Upload Overwrite Confirmation** dialog comparing local vs remote file size and modified timestamp (`Overwrite`, `Skip`, `Skip All`, `Cancel Transfer`).
    - Checking **`Overwrite without asking in the future`** persists `AlwaysOverwriteOnUpload = true` to `settings.json` so subsequent uploads overwrite without prompting (re-enable anytime under `Commands → Confirm Before Overwriting on Upload`).
  - **Data-Loss Prevention Guards**:
    - Download path collision resolver automatically disambiguates Windows case-insensitive / sanitized filename collisions (`name (2).ext`) so distinct remote files never overwrite each other.
    - Remote `Rename` checks target existence first to prevent silent overwrites on POSIX FTP servers.
    - All destructive confirmation dialogs default to `No`, and `BookmarkManager` maintains a rolling `.bak` backup plus corrupt-file preservation.
- **Transfer Preview ("Preview" Button Next to Skip Same-Size)**:
  - Inspects upload or download targets before transferring, grouped by top-level checked folders/files (showing name, matched filter folders, type, file count, expected skip count, total size, and destination path).
  - Includes a detailed File List tab (up to 2,000 rows) and allows starting the transfer directly from the preview dialog (downloads reuse already-scanned jobs without rescanning).
- **High-DPI & Performance**: `AutoScaleMode.Dpi`, `AutoSize` buttons preventing text clipping, $O(N \log N)$ batch `ListView` updates, and 100ms throttled log/progress UI updates.

---

## 5. FFFTP-Compatible INI Migration (Import / Export)

- **Formats & Encodings**: Reads FFFTP `ffftp.ini` / exported INI files with automatic encoding detection (UTF-8 with/without BOM, UTF-16, Shift_JIS/CP932) using `FileShare.ReadWrite` even while FFFTP is open.
- **Mapping & Deduplication**: Parses `[FFFTP\Options\HostN]` and variants, maps all standard keys plus `FTPDX_*` extension keys, reconstructs FFFTP group hierarchies from `Level`, and auto-suffixes duplicate host names (`Host (2)`).
- **Password Cryptography**: Strictly identifies and decrypts `0C` (AES-256-CBC, UTF-8/UTF-16LE), `0A`, and plaintext passwords (with up to 3 custom master password retry prompts), re-encrypting imported credentials with Windows DPAPI. Export supports `0C` AES-256-CBC encryption or password-excluded output.

---

## 6. Windows Installer & Portable Dual Distribution

### 6.1 Native Windows Setup (`installer/FTPDX.Setup.csproj`)
- **Zero External Installer Tools**: Built purely with `.NET 10 SDK`, embedding `payload.zip` (`FTPDX.exe`, `lang\`, `README.txt`, `README.en.txt`, `LICENSE`) directly into a single Setup EXE.
- **Interactive Installation Checkboxes**:
  - Custom installation directory (default `%LocalAppData%\Programs\FTPDX`, no admin privileges required; auto-appends `\FTPDX` when choosing a generic parent folder).
  - Create Desktop shortcut.
  - Create Start Menu shortcuts (FTPDX + Uninstaller).
  - Launch FTPDX automatically when Windows starts (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run\FTPDX`).
  - Launch FTPDX after installation completes.
- **Unified Rich High-DPI Setup UI (v0.6.4–v0.6.6)**: Matches the main app `ThemeManager` Light/Dark palette with Sun/Moon theme toggle (including Windows 10/11 dark title bar) and Globe JA/EN switcher, 3-step indicator (`Configure` → `Install` → `Complete`), live path & free-space validation, upgrade detection, custom smooth progress bar with live log, and a dedicated completion screen with **Open Installation Folder**. Explicit `DeviceDpi` scaling and dynamic content fitting prevent clipping at 100%–250%+ display scales.
- **Windows Apps & Features Integration & Safe Uninstaller**:
  - Registers under `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\FTPDX` supporting both GUI (`--uninstall`) and silent (`--uninstall --quiet`) removal.
  - Removes only tracked installed files via `install_manifest.txt` and invokes a fixed PowerShell cleanup script via environment variables (`FTPDX_CLEANUP_EXE`, `FTPDX_CLEANUP_DIR`) right before exit to remove the uninstaller and empty install directory (zero temp `.cmd` files, immune to shell injection). User bookmarks/settings (`%AppData%\FTPDX`) are preserved by default and checked for reparse points before deletion.

### 6.2 Portable Edition Retained & In-App Startup Toggle
- `build.bat` and `build_standalone.bat` continue to produce standalone/portable EXEs (`dist\FTPDX.exe` / `dist-standalone\FTPDX.exe`) alongside the Setup EXEs.
- Users can toggle Windows startup anytime directly inside FTPDX via `View → Launch automatically when Windows starts` (`StartupManager.cs`).

## 7. Automatic Pre-Upload Remote Backup (v0.7.0)

- **Scope**: Before any upload (direct, preview-confirmed, or retry), FTPDX checks the server in parallel (up to 16 workers) and downloads only existing remote files that would be overwritten. Brand-new files are skipped without creating empty snapshot folders.
- **Snapshot Layout**: `{BackupRoot}\{BookmarkOrHost}\{yyyyMMdd_HHmmss}_{uniqueId}\files\{RemoteRelativePath} (with `manifest.json` and `transfer_result.json` isolated at the snapshot root)` (automatically disambiguated with milliseconds/sequence on same-second consecutive uploads), protected by `BuildSafeLocalPath` traversal guards and atomic `.ftpdxtmp` writes for safe rollback.
- **Fail-Safe Guard**: Validates destination path and drive free space (>= 20 MB) beforehand. If any backup download fails or is canceled, the upload is safely aborted before any file on the server is overwritten.
- **Persistence, Bookmarks & INI Migration**: Saved globally in `settings.json` (`EnableUploadBackup`, `UploadBackupDir`) with optional per-bookmark overrides and `FTPDX_EnableUploadBackup` / `FTPDX_UploadBackupDir` INI export/import support, and displayed clearly in both the upload confirmation dialog and transfer preview.

## v1.3.0 Added Functional Specifications
1. **Color-Coded File Diff View**: Classifies Local Only, Remote Only, Size Diff, Time Diff, Type Mismatch, Size & Time Match (content unverified), and Incomparable using accessible colors, badges, tooltips, 6 filters, and hidden-checked counters.
2. **Synchronized Browsing**: Root-relative bi-directional navigation without auto-creating missing folders, automatically pausing diff comparison on misalignment.
3. **Local File List Filtering**: Instant case-insensitive partial, Japanese, and `*`/`?` wildcard filtering with clear button and filtered/total count.
4. **Hidden Files Toggle**: Supports Windows `Hidden` attributes and dot-files (`.htaccess`, `.env`, `.git`), incomplete server listing notice, and preview hidden-file count.
5. **Site Environment & Accent Color**: Production/Staging/Development/Other/Unset tags with customizable colors across connection bar, remote header, window title, preview, and dialogs.
6. **Important Server Protection**: Normal / Strict Confirmation / Read-Only (enforced in Core), dedicated strict upload dialog, mandatory backup option, and 9-point transfer plan guard.
7. **Workspace Folder Association**: Multi-root local workspace and remote root boundary modes (Unrestricted / Warn / Block) with canonical symlink resolution.

## Auto-Command 2.0 (v2.6.27 Command & RTT Optimization)
- Enabled by default (`EnableAutoCommand2` setting and UI checkbox; OFF reverts cleanly to the legacy v2.3 command path).
- Combines Command Deduplication, Single-Flight Coalescing, Bounded LRU Smart Metadata Cache (4,096 dirs / 100,000 entries), Site Capability Registry, 1-RTT PreSwap Atomic Probes across FTP/FTPS/SFTP/WebDAV/S3, Adaptive Command Policy, and per-verb/5xx measured telemetry.
- Mandatory safety checks (final pre-swap absence check, post-publish verification, pre-delete/pre-restore SHA-256 guards, Journal Schema 13, Manifest Schema 3) remain strictly intact. See [06_AUTO_COMMAND_2_DESIGN.md](06_AUTO_COMMAND_2_DESIGN.md).
