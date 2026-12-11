<p align="right">
  <b>日本語</b> | <a href="./en/04_BUILD_AND_RELEASE_GUIDE.md">English</a> | <a href="./README.md">目次</a>
</p>

# FTPDX ビルド・配布・運用ガイド

## 1. 開発・ビルド環境構築

### 必要ソフトウェア
- **Windows 10 / 11 (x64 / ARM64 / x86 自動判別対応)**
- **.NET 10 SDK**（Visual Studio 本体は不要）
  - `build.bat` / `build_standalone.bat` を実行すると、実行中 OS のアーキテクチャを自動判別し、.NET 10 SDK が未導入の場合は自動でインストール（`winget` 優先、利用不可時は Microsoft 公式 `dotnet-install.ps1` へ自動フォールバック）してからビルドします。
  - 手動インストールする場合: https://dotnet.microsoft.com/download/dotnet/10.0

---

## 2. ビルド手順

### 2.1 標準ビルド（ポータブルEXE＋インストーラーセットアップEXE 同時生成）
`build.bat`（または `build_installer.bat`）をダブルクリックします。
- ポータブル版（インストール不要）: `dist\FTPDX.exe`（および `dist\lang\*.json`）
- インストーラー版（セットアップ）: `dist-installer\FTPDX_Setup_v1.1.28.exe`
- 実行要件: 実行PCに **`.NET 10 Desktop Runtime 10.0.15` 以降** が必要（https://dotnet.microsoft.com/download/dotnet/10.0）

### 2.2 完全スタンドアロンビルド（.NET未導入PC配布用・両方同時生成）
`build_standalone.bat` をダブルクリックします。
- 完全単体ポータブル版（インストール不要）: `dist-standalone\FTPDX.exe`
- 完全単体インストーラー版（セットアップ）: `dist-installer-standalone\FTPDX_Setup_v1.1.28_standalone.exe`
- 実行要件: 追加ランタイム不要（Windows 10/11 であればそのまま起動・インストール可能）

---

## 3. GitHub 公開・バージョン更新手順

対象リポジトリ: `https://github.com/salessystem-inc/ftpdx`

1. **機密情報の混入チェック**:
   - ブックマーク（`bookmarks.json`）および設定（`settings.json`）は `%AppData%\FTPDX\` に保存されるため、リポジトリ内には生成されません。
   - `.gitignore` に `bin/`, `obj/`, `dist/`, `dist-standalone/`, `dist-installer/`, `dist-installer-standalone/`, `installer/payload.zip`, `push_to_github.bat` が含まれていることを確認してください。
2. **ワンクリック公開・更新（`push_to_github.bat`）または手動コマンド**:
   - 新規公開・既存リポジトリの更新（例: `v1.1.27` → `v1.1.28`）のどちらでも、展開フォルダ内の `push_to_github.bat` をダブルクリックするだけで自動反映されます。
   - 手動で更新する場合:
   ```bat
   cd ftpdx
   git add -A
   git commit -m "Release FTPDX v1.1.28"
   git push origin main
   git tag -a v1.1.28 -m "FTPDX v1.1.28"
   git push origin v1.1.28
   ```
3. **GitHub Actions 自動リリース（Windows / macOS / Linux 3 OS 対応）**:
   - タグ `v1.1.28` をプッシュすると `.github/workflows/build-and-release.yml` が自動実行され、Windows 4点・macOS 2点（`arm64` / `x64` `.dmg`）・Linux 2点（`.deb` / `.tar.gz`）の全 8 アセットと `SHA256SUMS.txt` が `https://github.com/salessystem-inc/ftpdx/releases` に自動公開されます。
4. **本番コード署名（Windows: Azure Artifact Signing OIDC / macOS: Developer ID ＋ 公証）の有効化**:
   - **Windows（Azure Artifact Signing・OIDC 推奨）**:
     - Azure ポータルで `Japan East` に Artifact Signing アカウントと法人 ID 検証済み `Public Trust` 証明書プロファイルを作成し、Entra アプリ登録へ GitHub Actions 向けフェデレーション資格情報（OIDC）と `Artifact Signing Certificate Profile Signer` ロールを付与します。
     - リポジトリの **GitHub Secrets** に `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`、**Repository Variables** に `AZURE_SIGNING_ENDPOINT`（例: `https://jpe.codesigning.azure.net`）, `AZURE_SIGNING_ACCOUNT`, `AZURE_SIGNING_PROFILE` を登録します（`azure/login@v3` ＋ `azure/artifact-signing-action@v2` ＋ RFC 3161 タイムスタンプ `http://timestamp.acs.microsoft.com` で自動署名され、全 4 配布物の署名とタイムスタンプを `Get-AuthenticodeSignature` で自動検証します）。
     - 既存の PFX 証明書を使う場合のみ、後方互換として `WIN_SIGN_CERT_BASE64`, `WIN_SIGN_CERT_PASSWORD`, 任意で `WIN_SIGN_TIMESTAMP_URL` も利用可能です。
   - **macOS（Developer ID Application ＋ 公証 Notarization）**:
     - リポジトリの **GitHub Secrets** に `APPLE_CERT_BASE64`, `APPLE_CERT_PASSWORD`, `APPLE_SIGNING_IDENTITY`, `APPLE_NOTARY_APPLE_ID`, `APPLE_NOTARY_TEAM_ID`, `APPLE_NOTARY_PASSWORD` を登録します（.NET JIT 用 `packaging/macos/entitlements.plist` による内側からの署名・公証・ステープル・DMG マウント内 `spctl` 検証まで自動実行されます）。
   - **保護付き GitHub Environment (`release`) への分離と本番署名の必須化**:
     - 署名ジョブ（`build-windows-release` / `build-macos-release`）は **`v*` タグプッシュ** または手動 `workflow_dispatch`（`enable_signing=true` 指定時）にのみ実行され、保護付き GitHub Environment **`release`** に紐付いています（通常の `main` プッシュやフォーク PR の CI には署名設定や Azure OIDC が一切適用されません）。
     - 本番の署名資格情報を登録する **前に**、GitHub リポジトリの **Settings → Environments → `release`** で以下 2 つの保護ルールを必ず有効化してください:
       1. **Required reviewers（承認者）**: リリース担当者を必須承認者として登録（意図しない署名実行を防止）。
       2. **Deployment branches and tags**: `Selected branches and tags` を選び、タグパターン `v*` のみをデプロイ許可対象に限定（任意ブランチからの署名実行を防止）。
     - 保護ルール設定後に `release` 環境へ上記 Secrets / Variables と `REQUIRE_PRODUCTION_SIGNING=true` を登録してください。Apple 側も 6 項目すべてが揃っていない部分設定状態では DMG 生成前に即停止します。

---

## 4. トラブルシューティング

| 現象 | 原因 | 対処法 |
|---|---|---|
| ビルド時に NuGet 復元エラー | オフライン環境またはプロキシ制限 | インターネット接続を確認し `dotnet restore` を単独実行して詳細確認 |
| 接続時にタイムアウトする | ファイアウォールやポート番号の相違 | ホスト・ポート番号、暗号化モード（Auto / FTP平文 / FTPS）を確認 |
| `421` エラーが頻発する | サーバーの同時接続数制限超過 | 並列数を `2〜4` に下げる |
| 追加した言語ファイルが反映されない | JSON の構文エラーまたは `strings` 空 | 地球アイコンメニューから「言語テンプレートを出力 (JSON)...」で雛形を確認し、有効な UTF-8 JSON に修正 |
| Windows SmartScreen の警告が出る | OSS単体EXEにコード署名がないため | 自身で `build.bat` からビルドしたEXEであれば安全。「詳細情報」→「実行」で起動可能 |
