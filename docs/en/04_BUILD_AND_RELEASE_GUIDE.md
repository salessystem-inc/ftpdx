<p align="right">
  <a href="../04_BUILD_AND_RELEASE_GUIDE.md">日本語</a> | <b>English</b> | <a href="./README.md">Index</a>
</p>

# FTPDX Build, Release & Operations Guide

## 1. Development & Build Prerequisites

- **Windows 10 / 11 (x64 / ARM64 / x86 auto-detected)**
- **.NET 8 SDK** (Visual Studio is NOT required)
  - Running `build.bat` or `build_standalone.bat` automatically detects your Windows architecture and installs the matching `.NET 8 SDK` if missing (`winget` first, with automatic fallback to Microsoft's official `dotnet-install.ps1`).
  - Manual download: https://dotnet.microsoft.com/download/dotnet/8.0

---

## 2. Building Locally

### 2.1 Standard Build (Portable EXE + Setup Installer EXE)
Double-click `build.bat` (or `build_installer.bat`):
- Portable Edition (No Install): `dist\FTPDX.exe` (plus `dist\lang\*.json`)
- Installer Edition (Setup)    : `dist-installer\FTPDX_Setup_v0.7.26.exe`
- Requires `.NET 8 Desktop Runtime` on the target PC.

### 2.2 Standalone Self-Contained Build (Zero .NET Prerequisites)
Double-click `build_standalone.bat`:
- Standalone Portable EXE : `dist-standalone\FTPDX.exe`
- Standalone Setup EXE    : `dist-installer-standalone\FTPDX_Setup_v0.7.26_standalone.exe`
- Runs and installs cleanly on Windows 10/11 PCs with no .NET runtime installed.

---

## 3. Publishing & Updating on GitHub

Target Repository: `https://github.com/salessystem-inc/ftpdx`

1. **Check for Secrets**:
   - `bookmarks.json` and `settings.json` live under `%AppData%\FTPDX\`, never inside the repo.
   - Verify `.gitignore` excludes `bin/`, `obj/`, `dist/`, `dist-standalone/`, `dist-installer/`, `dist-installer-standalone/`, `installer/payload.zip`, and `push_to_github.bat`.
2. **One-Click Publish / Update (`push_to_github.bat`) or Manual Git Commands**:
   - Double-clicking `push_to_github.bat` automatically syncs onto existing remote `main` history, commits changes, pushes `main`, and pushes tag `v0.7.26`.
   - Manual update:
   ```bat
   cd ftpdx
   git add -A
   git commit -m "Release FTPDX v0.7.26"
   git push origin main
   git tag -a v0.7.26 -m "FTPDX v0.7.26"
   git push origin v0.7.26
   ```
3. **GitHub Actions Automated Releases**:
   - Pushing tag `v0.7.26` triggers `.github/workflows/build-and-release.yml` (least-privilege design: `build` uses `contents: read`, tag-only `release` uses `contents: write`), automatically publishing all 4 assets to `https://github.com/salessystem-inc/ftpdx/releases`: Portable ZIPs (`FTPDX-win-x64-light.zip`, `FTPDX-win-x64-standalone.zip`) and Installer Setup EXEs (`FTPDX-Setup-win-x64-light.exe`, `FTPDX-Setup-win-x64-standalone.exe`).

---

## 4. Troubleshooting

| Symptom | Cause | Resolution |
|---|---|---|
| NuGet restore fails during build | Offline environment or proxy restriction | Check internet/proxy access and run `dotnet restore` directly to inspect logs |
| Connection times out | Firewall or mismatched port/TLS mode | Verify host, port, and Encryption mode (`Auto` / `Plain` / `Explicit` / `Implicit`) |
| Frequent `421` errors | Server concurrent connection cap exceeded | Lower `Workers` to `2–4` |
| Custom language JSON does not load | Invalid JSON syntax or empty `"strings"` | Export a fresh template from the Globe menu and validate UTF-8 JSON syntax |
| Windows SmartScreen warning | Unsigned open-source executable | Safe when built locally via `build.bat`; click "More info" → "Run anyway" |
