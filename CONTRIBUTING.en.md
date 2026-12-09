<p align="right">
  <a href="./CONTRIBUTING.md">日本語</a> | <b>English</b>
</p>

# Contributing to FTPDX

Contributions to FTPDX are warmly welcome! Bug reports, feature requests, language translations (JSON language packs), and pull requests are all appreciated.

## Development Environment
- Windows 10 / 11 (x64 / ARM64 / x86), macOS 14+ (Apple Silicon / Intel), Linux (x64)
- [.NET 10 SDK (LTS)](https://dotnet.microsoft.com/download/dotnet/10.0) (on Windows, `build.bat` can also auto-install it)

## Local Build
```bat
git clone https://github.com/salessystem-inc/ftpdx.git
cd ftpdx
build.bat
```

## Contributing a New Language Pack
1. Copy `lang/en.json` to `lang/<code_name>.json` (for example `lang/ko.json`, `lang/zh-CN.json`, `lang/de.json`).
2. Update `"code"`, `"name"`, `"author"`, and translate the values inside `"strings"`.
3. Test it inside FTPDX via the Globe menu → **Add Language File (JSON)...**, then submit a Pull Request.

## Pull Request Workflow
1. Fork the repository and create a branch from `main` (e.g. `feat/lang-ko`, `fix/reconnect-timeout`).
2. Verify that `build.bat` builds cleanly with zero errors.
3. Open a Pull Request describing your changes and test results.

## Security & Credentials Policy
- Never commit `bookmarks.json`, `settings.json`, real FTP server credentials, or passwords.
