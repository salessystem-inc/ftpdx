================================================================================
  FTPDX v1.1.5 - User Manual (English)
  Japanese Manual: README.txt
  Lightweight, Resilient Parallel FTP/FTPS Client for Windows
================================================================================

1. About FTPDX
--------------------------------------------------------------------------------
FTPDX is a lightweight, high-speed, Windows-native FTP/FTPS client designed to
handle tens of thousands of files smoothly without freezing or dropping idle
connections.

Key Highlights:
  - Parallel worker pool (1-16 connections) reusing connections for fast transfers
  - 30-second Keep-Alive (NOOP) + automatic reconnect on dropped/half-open sockets
  - Automatic Pre-Upload Remote Backup (downloads existing server files in
    parallel before overwriting; aborts upload safely if backup fails)
  - Exclusive check gating (Local = Upload only / Remote = Download only) +
    top-level Transfer Preview + mandatory Upload confirmation dialog
  - Selective folder extraction download (off/empty by default; separate
    multiple folder names with '/' e.g. data/images)
  - Atomic downloads via .ftpdxtmp + same-size resume skip
  - Error-code aware exponential backoff, HTTP/FTP 421 dynamic throttling, and
    one-click retry of failed files
  - Windows DPAPI encrypted bookmarks + instant prefix search (Ctrl+B)
  - FFFTP-compatible INI import / export for effortless host migration
  - Sun / Moon icon buttons in the top menu bar for Light / Dark theme switching
  - Globe language menu for instant Japanese / English switching + custom JSON
    language pack upload
  - Dual distribution: native Windows Setup Installer EXE (Desktop/Start Menu
    shortcuts, Launch at Windows Startup, Apps & Features uninstaller) AND
    no-install Portable EXE

2. Requirements & Building from Source
--------------------------------------------------------------------------------
  - Windows 10 / 11 (x64 / ARM64 / x86 auto-detected)
  - .NET 10 SDK (automatically installed by build.bat if not already present)

Build Steps (Builds BOTH Portable EXE and Setup Installer EXE):
  1. Extract this archive to any folder.
  2. Double-click "build.bat" (or "build_installer.bat").
     * If .NET 10 SDK is missing, the script auto-detects your OS architecture
       and installs the matching SDK before building.
  3. Both editions are generated:
     - Portable Edition (No Install): dist\FTPDX.exe
     - Installer Edition (Setup)    : dist-installer\FTPDX_Setup_v1.1.5.exe

  * Lightweight Windows editions require .NET 10 Desktop Runtime 10.0.15 or later.
  * For self-contained builds that run on PCs without .NET installed, run
    "build_standalone.bat" to produce:
     - Standalone Portable : dist-standalone\FTPDX.exe
     - Standalone Installer: dist-installer-standalone\FTPDX_Setup_v1.1.5_standalone.exe

Installer Options & Safe Uninstall:
  - Running the Setup EXE lets you choose install folder (default:
    %LocalAppData%\Programs\FTPDX, no admin rights required), Desktop
    shortcut, Start Menu shortcuts, Launch at Windows Startup (also toggleable
    inside FTPDX under View), and Launch after installation.
  - Uninstall cleanly via Windows Settings -> Installed apps or the Start Menu
    (saved bookmarks and settings are preserved by default).

3. Basic Usage
--------------------------------------------------------------------------------
[Step 1: Connect]
  1. Enter Host, Port (21 by default, 990 auto-suggested for Implicit FTPS),
     User, Pass, and Encryption mode ("Auto (Recommended)" works for most hosts).
  2. Click "Connect" (or press Enter).

[Step 2: Bookmarks, Prefix Search & FFFTP INI Migration]
  1. Enter a name in the Bookmark box and click "Save" (passwords are encrypted
     using Windows DPAPI under %AppData%\FTPDX\bookmarks.json).
  2. Use the prefix search box (Ctrl+B) next to the dropdown to filter large
     bookmark lists instantly (Enter: apply, Down Arrow: open list, Esc: clear).
  3. Click "Import INI" to migrate hosts from FFFTP's ffftp.ini, or "Export INI"
     to save your bookmarks in FFFTP-compatible INI format.

[Step 3: Download / Selective Folder Extraction Download]
  1. Set your local destination folder in the left pane (you can drag & drop
     any folder directly from Windows Explorer onto the left pane).
  2. Check one or more remote items in the right pane.
     * Checking Remote items enables ONLY Download (Upload is grayed out).
  3. To extract specific subfolders only, check "Extract folders only" and
     enter folder names separated by '/' or other invalid filename characters
     (e.g. "data/images/logs"). Off and empty by default for full downloads.
  4. Click "Preview" next to "Skip same-size files" to inspect top-level
     folders, file counts, skip counts, sizes, and destinations beforehand.
  5. Click "Download (Host->Local)" to start immediately without confirmation.

[Step 4: Upload]
  - Method A: Check items in the left pane (Upload becomes enabled while
    Download is grayed out), optionally click "Preview", then click
    "Upload (Local->Host)" and confirm OK on the confirmation prompt.
    * If a file with the same name already exists on the remote server, an
      FFFTP-style overwrite dialog appears comparing local vs remote size and
      modified time (Overwrite / Skip / Skip All / Cancel Transfer).
    * Check "Overwrite without asking in the future" to skip future prompts;
      re-enable anytime under Commands -> Confirm Before Overwriting on Upload.
  - Method B: Drag & drop files or folders from Explorer onto the right pane
    and confirm OK on the upload confirmation dialog.

  [Pre-Upload Auto-Backup]
  - Check "Pre-Upload Backup" in the toolbar (or under Commands) and pick a
    local backup root folder (persisted globally and optionally per bookmark).
  - Before every upload, existing files on the server are downloaded in parallel
    to <BackupRoot>\<SiteOrHost>\<yyyyMMdd_HHmmss>\<remote-path>. Brand-new
    files are skipped without creating empty snapshot folders.
  - If backup fails or disk free space is below 20 MB, the upload is aborted
    safely before any remote file is overwritten.

4. Theme & Multi-Language Switching
--------------------------------------------------------------------------------
  - Light / Dark Theme:
    Click the Sun icon (Light Mode) or Moon icon (Dark Mode) on the top-right
    of the menu bar.
  - Language Switching & Adding New Languages:
    1. Click the Globe icon menu on the top-right of the menu bar.
    2. Select "日本語 (ja)" or "English (en)" to switch immediately without
       restarting.
    3. To add a new language:
       - Click "Export Language Template (JSON)...", edit "code", "name", and
         "strings", then upload it via "Add Language File (JSON)...".
       - Or place your <code>.json file into <FTPDX.exe folder>\lang\ or
         %AppData%\FTPDX\lang\ and click "Reload Language List".

5. Keyboard Shortcuts
--------------------------------------------------------------------------------
  - Ctrl+B    : Focus bookmark prefix search
  - F5        : Refresh file lists
  - BackSpace : Navigate to parent folder (when a file list is focused)
  - Delete    : Prompt to delete selected remote item
  - Esc       : Clear search/filter input
  - Enter     : Connect (in host/user/pass) or navigate (in path bar)

6. Author, Repository & License
--------------------------------------------------------------------------------
  Author     : salessystem-inc
  Website    : https://ftpdx.jp/
Repository : https://github.com/salessystem-inc/ftpdx
  Docs       : docs/en/README.md (English) / docs/README.md (Japanese)
  License    : MIT License (see LICENSE)
  Copyright (c) 2026 salessystem-inc
================================================================================
