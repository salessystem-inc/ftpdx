<p align="right">
  <a href="../04_BUILD_AND_RELEASE_GUIDE.md">日本語</a> | <b>English</b> | <a href="./README.md">Index</a>
</p>

# FTPDX Build, Release & Operations Guide

## 1. Development & Build Prerequisites

- **Windows 10 / 11 (x64 / ARM64 / x86 auto-detected)**
- **.NET 10 SDK** (Visual Studio is NOT required)
  - Running `build.bat` or `build_standalone.bat` automatically detects your Windows architecture and installs the matching `.NET 10 SDK` if missing (`winget` first, with automatic fallback to Microsoft's official `dotnet-install.ps1`).
  - Manual download: https://dotnet.microsoft.com/download/dotnet/10.0

---

## 2. Building Locally

### 2.1 Standard Build (Portable EXE + Setup Installer EXE)
Double-click `build.bat` (or `build_installer.bat`):
- Portable Edition (No Install): `dist\FTPDX.exe` (plus `dist\lang\*.json`)
- Installer Edition (Setup)    : `dist-installer\FTPDX_Setup_v1.1.14.exe`
- Requires **`.NET 10 Desktop Runtime 10.0.15` or later** on the target PC (https://dotnet.microsoft.com/download/dotnet/10.0).

### 2.2 Standalone Self-Contained Build (Zero .NET Prerequisites)
Double-click `build_standalone.bat`:
- Standalone Portable EXE : `dist-standalone\FTPDX.exe`
- Standalone Setup EXE    : `dist-installer-standalone\FTPDX_Setup_v1.1.14_standalone.exe`
- Runs and installs cleanly on Windows 10/11 PCs with no .NET runtime installed.

---

## 3. Publishing & Updating on GitHub

Target Repository: `https://github.com/salessystem-inc/ftpdx`

1. **Check for Secrets**:
   - `bookmarks.json` and `settings.json` live under `%AppData%\FTPDX\`, never inside the repo.
   - Verify `.gitignore` excludes `bin/`, `obj/`, `dist/`, `dist-standalone/`, `dist-installer/`, `dist-installer-standalone/`, `installer/payload.zip`, and `push_to_github.bat`.
2. **One-Click Publish / Update (`push_to_github.bat`) or Manual Git Commands**:
   - Double-clicking `push_to_github.bat` automatically syncs onto existing remote `main` history, commits changes, pushes `main`, and pushes tag `v1.1.14`.
   - Manual update:
   ```bat
   cd ftpdx
   git add -A
   git commit -m "Release FTPDX v1.1.14"
   git push origin main
   git tag -a v1.1.14 -m "FTPDX v1.1.14"
   git push origin v1.1.14
   ```
3. **GitHub Actions Automated Releases (Windows / macOS / Linux)**:
   - Pushing tag `v1.1.14` triggers `.github/workflows/build-and-release.yml`, automatically publishing all 8 release assets (4 Windows, 2 macOS `.dmg`, 2 Linux `.deb`/`.tar.gz`) plus `SHA256SUMS.txt` to `https://github.com/salessystem-inc/ftpdx/releases`.
4. **Enabling Production Code Signing (Windows: Azure Artifact Signing OIDC / macOS: Developer ID + Notarization)**:
   - **Windows (Azure Artifact Signing via OIDC — Recommended)**:
     - Create an Azure Artifact Signing account (e.g., `Japan East`) with an organization-validated `Public Trust` certificate profile, configure a GitHub OIDC federated credential on your Microsoft Entra app registration, and assign the `Artifact Signing Certificate Profile Signer` role.
     - Register **GitHub Secrets** (`AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`) and **Repository Variables** (`AZURE_SIGNING_ENDPOINT` e.g. `https://jpe.codesigning.azure.net`, `AZURE_SIGNING_ACCOUNT`, `AZURE_SIGNING_PROFILE`). CI automatically authenticates via `azure/login@v3`, signs with `azure/artifact-signing-action@v2` + RFC 3161 timestamp (`http://timestamp.acs.microsoft.com`), and verifies both valid signatures and timestamps across all 4 final Windows release assets.
     - Legacy PFX signing (`WIN_SIGN_CERT_BASE64`, `WIN_SIGN_CERT_PASSWORD`, optional `WIN_SIGN_TIMESTAMP_URL`) remains supported as a fallback.
   - **macOS (Developer ID Application + Notarization)**:
     - Configure **GitHub Secrets** (`APPLE_CERT_BASE64`, `APPLE_CERT_PASSWORD`, `APPLE_SIGNING_IDENTITY`, `APPLE_NOTARY_APPLE_ID`, `APPLE_NOTARY_TEAM_ID`, `APPLE_NOTARY_PASSWORD`) for inside-out Hardened Runtime signing with `packaging/macos/entitlements.plist`, `notarytool` notarization, stapling, and mounted DMG `spctl` verification.
   - **Protected `release` Environment Isolation & Enforcing Signed Releases**:
     - Signing jobs (`build-windows-release`, `build-macos-release`) run only on `v*` tag pushes or manual `workflow_dispatch` runs with `enable_signing=true`, bound to the protected GitHub Environment **`release`** (regular `main` CI and fork PRs run unsigned without touching signing secrets or OIDC).
     - **Before** storing production signing credentials, enable both protection rules under **Settings → Environments → `release`**:
       1. **Required reviewers**: Add release maintainers as required approvers.
       2. **Deployment branches and tags**: Choose `Selected branches and tags` and restrict deployments strictly to `v*` tags.
     - Then configure the signing Secrets, Variables, and `REQUIRE_PRODUCTION_SIGNING=true` inside the `release` environment. Partial Azure or Apple configurations fail fast before building/packaging any release binary or DMG.

---

## 4. Troubleshooting

| Symptom | Cause | Resolution |
|---|---|---|
| NuGet restore fails during build | Offline environment or proxy restriction | Check internet/proxy access and run `dotnet restore` directly to inspect logs |
| Connection times out | Firewall or mismatched port/TLS mode | Verify host, port, and Encryption mode (`Auto` / `Plain` / `Explicit` / `Implicit`) |
| Frequent `421` errors | Server concurrent connection cap exceeded | Lower `Workers` to `2–4` |
| Custom language JSON does not load | Invalid JSON syntax or empty `"strings"` | Export a fresh template from the Globe menu and validate UTF-8 JSON syntax |
| Windows SmartScreen warning | Unsigned open-source executable | Safe when built locally via `build.bat`; click "More info" → "Run anyway" |
