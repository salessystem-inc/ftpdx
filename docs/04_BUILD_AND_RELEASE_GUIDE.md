<p align="right">
  <b>日本語</b> | <a href="./en/04_BUILD_AND_RELEASE_GUIDE.md">English</a> | <a href="./README.md">目次</a>
</p>

# FTPDX ビルド・配布・運用ガイド

## 1. 開発・ビルド環境構築

### 必要ソフトウェア
- **Windows 10 / 11 (x64 / ARM64 / x86 自動判別対応)**
- **.NET 8 SDK**（Visual Studio 本体は不要）
  - `build.bat` / `build_standalone.bat` を実行すると、実行中 OS のアーキテクチャを自動判別し、.NET 8 SDK が未導入の場合は自動でインストール（`winget` 優先、利用不可時は Microsoft 公式 `dotnet-install.ps1` へ自動フォールバック）してからビルドします。
  - 手動インストールする場合: https://dotnet.microsoft.com/download/dotnet/8.0

---

## 2. ビルド手順

### 2.1 通常ビルド（推奨・軽量EXE）
`build.bat` をダブルクリックします。
- 出力先: `dist\FTPDX.exe`（および `dist\lang\*.json`）
- 実行要件: 実行PCに `.NET 8 Desktop Runtime` が必要

### 2.2 完全スタンドアロンビルド（配布用）
`build_standalone.bat` をダブルクリックします。
- 出力先: `dist-standalone\FTPDX.exe`（および `dist-standalone\lang\*.json`）
- 実行要件: 追加ランタイム不要（Windows 10/11 であればそのまま起動可能）

---

## 3. GitHub 公開・バージョン更新手順

対象リポジトリ: `https://github.com/salessystem-inc/ftpdx`

1. **機密情報の混入チェック**:
   - ブックマーク（`bookmarks.json`）および設定（`settings.json`）は `%AppData%\FTPDX\` に保存されるため、リポジトリ内には生成されません。
   - `.gitignore` に `bin/`, `obj/`, `dist/`, `dist-standalone/`, `push_to_github.bat` が含まれていることを確認してください。
2. **ワンクリック公開・更新（`push_to_github.bat`）または手動コマンド**:
   - 新規公開・既存リポジトリの更新（例: `v0.4.0` → `v0.4.1`）のどちらでも、展開フォルダ内の `push_to_github.bat` をダブルクリックするだけで自動反映されます。
   - 手動で更新する場合:
   ```bat
   cd ftpdx
   git add -A
   git commit -m "Release FTPDX v0.4.1"
   git push origin main
   git tag -a v0.4.1 -m "FTPDX v0.4.1"
   git push origin v0.4.1
   ```
3. **GitHub Actions 自動リリース**:
   - タグ `v0.4.1` をプッシュすると `.github/workflows/build-and-release.yml` が自動実行され、`FTPDX-win-x64-light.zip` と `FTPDX-win-x64-standalone.zip`（`README.txt`・`README.en.txt`・`lang/` 同梱）が `https://github.com/salessystem-inc/ftpdx/releases` に自動公開されます。

---

## 4. トラブルシューティング

| 現象 | 原因 | 対処法 |
|---|---|---|
| ビルド時に NuGet 復元エラー | オフライン環境またはプロキシ制限 | インターネット接続を確認し `dotnet restore` を単独実行して詳細確認 |
| 接続時にタイムアウトする | ファイアウォールやポート番号の相違 | ホスト・ポート番号、暗号化モード（Auto / FTP平文 / FTPS）を確認 |
| `421` エラーが頻発する | サーバーの同時接続数制限超過 | 並列数を `2〜4` に下げる |
| 追加した言語ファイルが反映されない | JSON の構文エラーまたは `strings` 空 | 地球アイコンメニューから「言語テンプレートを出力 (JSON)...」で雛形を確認し、有効な UTF-8 JSON に修正 |
| Windows SmartScreen の警告が出る | OSS単体EXEにコード署名がないため | 自身で `build.bat` からビルドしたEXEであれば安全。「詳細情報」→「実行」で起動可能 |
