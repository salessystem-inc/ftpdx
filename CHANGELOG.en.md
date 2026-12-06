<p align="right">
  <a href="./CHANGELOG.md">日本語</a> | <b>English</b>
</p>

# Changelog

All notable changes to **FTPDX** are documented in this file.

## [v0.4.1] - 2026-12-06

### Fixed
- **Fixed blank initial connection badge at startup (`MainForm.cs`)**: `UpdateConnectionBadge` previously returned early when `!IsHandleCreated` during construction; now allows direct UI-thread updates before handle creation so initial disconnected status always renders.
- **Fixed "Reload Language List" not updating live UI (`MainForm.cs`)**: Re-applies full UI localization immediately after reloading external JSON packs.
- **Hardened `LocalizationManager.cs` concurrency & validation**: Switched to atomic immutable dictionary snapshot swaps for thread safety, ignored empty `strings` JSON files during folder scans, and blocked Windows reserved device names (`CON`, `NUL`, etc.) as language codes.
- **Fixed transfer engine edge cases (`FtpTransferEngine.cs`)**:
  - Sanitized multi-dot Windows reserved filenames (e.g. `CON.tar.gz` -> `_CON.tar.gz`).
  - Measured actual downloaded file size on disk when servers return `-1` in directory listings so throughput and transferred bytes stay accurate.
  - Switched channel seeding to `TryWrite` for clean early cancellation and guarded per-file `UnauthorizedAccessException`/`IOException` during local upload scans.
- **Fixed bookmark persistence safety & local selection preservation (`MainForm.cs`)**: Skips redundant local directory reloads when the target path matches the current folder, and commits bookmark edits/deletes/INI replacements to memory only after atomic disk writes succeed.
- **Avoided access-denied errors in system folders (`MainForm.cs`)**: Applied `EnumerationOptions { IgnoreInaccessible = true }` when listing local directories such as `C:\`.

### Improved
- **High-DPI toolbar icons, instant theme persistence & menu state sync (`ThemeManager.cs` / `MainForm.cs`)**:
  - Scaled Sun/Moon/Globe icons by `DeviceDpi` (with `DpiChanged` redraw).
  - Persisted Light/Dark theme changes immediately to `settings.json`, styled `StatusStrip` and menu checkmarks cleanly in Dark Mode, and synchronized all top menu `Enabled` states with connection and transfer status.

## [v0.4.0] - 2026-12-06

### Added
- **Sun / Moon Theme Toggle Buttons in Top Menu Bar**:
  - Added crisp GDI+ **Sun (Light Mode)** and **Moon (Dark Mode)** icon buttons on the right side of the top menu bar with active state highlighting for intuitive one-click switching.
- **Live Japanese / English Switching & Custom JSON Language Pack System (`LocalizationManager.cs`)**:
  - Added a **Globe** language menu on the top-right menu bar to switch the entire UI (menus, buttons, labels, columns, tabs, context menus, dialogs, tooltips) dynamically without restarting.
  - Added "Add Language File (JSON)...", "Export Language Template (JSON)...", "Open Languages Folder", and "Reload Language List" so users can add any language simply by uploading a JSON file or placing it in `lang/`.
  - Bundled `lang/ja.json`, `lang/en.json`, and `lang/README.txt` in source, local publish output, and GitHub Releases archives.
- **Bilingual Documentation Switcher (Japanese / English)**:
  - Added paired English documentation (`README.en.md`, `README.en.txt`, `CHANGELOG.en.md`, `CONTRIBUTING.en.md`, and `docs/en/*`) with top-of-page language switch links across all manuals and specifications.

### Improved
- **Language-Independent Sorting & Summaries**: Updated `FileListSorter` and pane folder/file counters to use icon/tag metadata instead of localized text comparisons.

## [v0.3.2] - 2026-12-06

### Added
- **Bookmark Prefix Search**:
  - Added `BookmarkManager.FilterByPrefix` (priority: display name prefix → FFFTP group child name prefix → host address prefix).
  - Added dedicated prefix search box (`Ctrl+B`) with match counter, `Enter` quick-apply, `Down Arrow` dropdown open, `Esc` clear, combo autocomplete, and dynamic dropdown width adjustment.

## [v0.3.1] - 2026-12-06

### Fixed
- Fixed 9 unescaped literal newlines in `MainForm.cs` string literals (CS1010 compile error).
- Fixed plaintext password misdetection, UNC path unquoting corruption, and duplicate host name collisions in `FfftpIniMigrator.cs`.
- Added master password retry loop (up to 3 attempts), shared file read (`FileShare.ReadWrite`) for open FFFTP INI files, and UTF-16LE decrypted password validation.

## [v0.3.0] - 2026-12-06

### Added
- **FFFTP-Compatible INI Migration (`FfftpIniMigrator.cs`)**: Import hosts from FFFTP INI files (`ffftp.ini`) with auto-encoding detection, group hierarchy support, `0C`/`0A` password decryption, and DPAPI re-encryption; export bookmarks back to FFFTP-compatible INI format.

## [v0.2.0] - 2026-12-06

### Added
- **Explorer Folder Drag & Drop onto Local Pane (FFFTP-Compatible)**: Drop any folder (or file) from Explorer anywhere on the left pane to set the local download destination / upload source immediately.

## [v0.1.4] - 2026-12-06

### Fixed & Changed
- Eliminated all high-DPI text clipping across buttons, labels, and dropdowns (`AutoScaleMode.Dpi` + `AutoSize`).
- Made Light Mode the default theme and refreshed the UI to an intuitive FFFTP-style 2-pane layout with top menu bar, `..` parent item, and 16×16 file/folder icons.

## [v0.1.3] - 2026-12-06

### Fixed
- Fixed startup `SplitContainer` (`SplitterDistance`) crash via deferred `Shown` clamping (`ConfigureSplitContainerSafe`), `ProgressBar` bounds clamping, and quoted Explorer launch paths.

## [v0.1.2] - 2026-12-06

### Added & Fixed
- Added automatic OS architecture detection and `.NET 8 SDK` auto-installation (`winget` + Microsoft `dotnet-install.ps1` fallback) to `build.bat` and `build_standalone.bat`.
- Upgraded `push_to_github.bat` to auto-sync with existing remote `main` history using safe `goto`-based batch control.

## [v0.1.1] - 2026-12-05

### Fixed & Improved
- Implemented $O(N \log N)$ batch `ListView` rendering, `FtpProfile` reuse, scan retry + cycle guard, separated skip counter, `.ftpdxtmp` atomic temp extension, Windows reserved device name sanitization, and keyboard shortcuts.

## [v0.1.0] - 2026-12-05

### Added
- Initial release of **FTPDX** (C# / .NET 8 WinForms parallel FTP/FTPS client).
