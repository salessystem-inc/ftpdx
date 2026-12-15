<p align="right">
  <b>日本語</b> | <a href="./en/01_SYSTEM_SPECIFICATION.md">English</a> | <a href="./README.md">目次</a>
</p>

# FTPDX システム全体仕様書

- **プロダクト名**: FTPDX
- **バージョン**: v1.7.11
- **作成者**: salessystem-inc
- **公式サイト**: https://ftpdx.jp/
- **リポジトリ**: https://github.com/salessystem-inc/ftpdx
- **対象OS**: Windows 10 / Windows 11 (x64 / ARM64 / x86)
- **ライセンス**: MIT License

---

## 1. 開発背景と目的

従来の代表的な Windows 向け FTP クライアント（FFFTP 等）では、数万件規模のファイル転送時や長時間接続時に以下の課題が発生しやすい。

1. 1ファイルごとの同期処理・逐次UI描画による深刻な動作低下・フリーズ。
2. サーバー側のアイドルタイムアウトによる頻繁な切断と手動再接続の手間。
3. 複数ディレクトリ配下に散在する特定フォルダ（例: 各プロジェクト配下の `data` フォルダのみ）を一括抽出ダウンロードする機能の欠如。

**FTPDX** はこれらを根本解決し、「シンプル・軽量・落ちない・切れない・速い・多言語対応」を両立するオープンソース Windows アプリケーションとして設計されている。

---

## 2. システム要件・技術スタック

| 項目 | 仕様 |
|---|---|
| 開発言語 | C# 14 (.NET 10 LTS) |
| フレームワーク | .NET 10 LTS (`net10.0-windows` WinForms / `net10.0` Avalonia UI 11.3.23 for macOS 14+ & Linux) |
| FTP/FTPS 通信ライブラリ | FluentFTP 52.1.0 |
| パスワード暗号化 | `System.Security.Cryptography.ProtectedData` 8.0.0 (Windows DPAPI) / FFFTP互換 AES-256-CBC (0C) |
| 文字コードサポート | UTF-8 + `System.Text.Encoding.CodePages` 8.0.0 (Shift_JIS 等レガシー対応) |
| 多言語アーキテクチャ | 組込 `ja` / `en` + 外部 JSON 言語パック (`lang\*.json` / `%AppData%\FTPDX\lang\*.json`) |
| ビルド方式 | `.bat` 1回実行による OS自動判別・.NET 10 SDK自動導入・単一 `.exe` 生成 |
| CI/CD 自動配布 | GitHub Actions (`windows-latest`) による自動ビルド・タグリリース |
| 配布形態 | ポータブル版（`dist\FTPDX.exe` / `dist-standalone\FTPDX.exe`）および Windows インストーラー版（`dist-installer\FTPDX_Setup_v1.7.11.exe` / `dist-installer-standalone\FTPDX_Setup_v1.7.11_standalone.exe`） |

---

## 3. ディレクトリ・ファイル構成

```text
ftpdx/
├── .github/
│   ├── ISSUE_TEMPLATE/
│   │   ├── bug_report.md                 # バグ報告テンプレート
│   │   └── feature_request.md            # 機能提案テンプレート
│   └── workflows/
│       └── build-and-release.yml         # GitHub Actions 自動ビルド＆リリース定義
├── docs/
│   ├── README.md                         # ドキュメント目次（日本語）
│   ├── 01_SYSTEM_SPECIFICATION.md        # システム全体仕様書（日本語）
│   ├── 02_FUNCTIONAL_SPECIFICATION.md    # 機能詳細仕様書（日本語）
│   ├── 03_DESIGN_AND_ARCHITECTURE.md     # 内部設計・アーキテクチャ仕様書（日本語）
│   ├── 04_BUILD_AND_RELEASE_GUIDE.md     # ビルド・配布・運用ガイド（日本語）
│   └── en/
│       ├── README.md                     # Documentation Index (English)
│       ├── 01_SYSTEM_SPECIFICATION.md    # System Specification (English)
│       ├── 02_FUNCTIONAL_SPECIFICATION.md# Functional Specification (English)
│       ├── 03_DESIGN_AND_ARCHITECTURE.md # Architecture & Design (English)
│       └── 04_BUILD_AND_RELEASE_GUIDE.md # Build & Release Guide (English)
├── lang/
│   ├── ja.json                           # 日本語言語パック
│   ├── en.json                           # 英語言語パック
│   └── README.txt                        # 言語パック追加ガイド
├── installer/
│   ├── FTPDX.Setup.csproj                # Windows セットアップ＆アンインストーラープロジェクト
│   ├── Program.cs                        # セットアップエントリポイント（--uninstall / --quiet 対応）
│   ├── InstallerEngine.cs                # 展開・ショートカット・自動起動・アプリ登録・安全削除エンジン
│   └── SetupForm.cs                      # 本体デザイン統一（Light/Dark・日英切替・3ステップ・カード型）セットアップ／アンインストールGUI
├── FTPDX.csproj                          # 本体プロジェクト定義・NuGet依存関係・lang同梱設定
├── StartupManager.cs                     # Windows起動時自動起動（HKCU Run）管理
├── build.bat                             # 標準ビルド（ポータブルEXE＋セットアップEXE同時生成）
├── build_installer.bat                   # インストーラー＆ポータブル生成スクリプト
├── build_standalone.bat                  # 完全単体ビルド（.NET同梱ポータブル＋セットアップEXE生成）
├── Program.cs                            # エントリポイント・グローバル例外ハンドラ・文字コード初期化
├── AppSettings.cs                        # UI設定（テーマ・言語等）の永続化管理
├── BookmarkManager.cs                    # DPAPI暗号化ブックマーク管理＆前方一致検索
├── FfftpIniMigrator.cs                   # FFFTP互換INIインポート・エクスポート（設定移行）
├── LocalizationManager.cs                # 多言語管理・外部JSON言語ファイル動的読込／インポート
├── ThemeManager.cs                       # ライト／ダーク配色・太陽/月/地球アイコン・ソーター
├── UploadRecoveryJournal.cs              # 永続復旧ジャーナル（世代・SHA-256・Mutex・リソース排他）
├── FtpTransferEngine.cs                  # 通信・Keep-Alive・探索・並列転送・リトライの中核エンジン
├── tests/FTPDX.Tests/                    # xUnit 自動回帰テストプロジェクト
├── MainForm.cs                           # FFFTPライク2ペインGUIおよびイベント制御
├── README.txt / README.en.txt            # エンドユーザー向け使い方マニュアル（日/英）
├── README.md / README.en.md              # GitHub公開用リポジトリ概要（日/英）
├── CHANGELOG.md / CHANGELOG.en.md        # バージョン別変更履歴（日/英）
├── CONTRIBUTING.md / CONTRIBUTING.en.md  # コントリビューションガイド（日/英）
├── LICENSE                               # MIT License
├── THIRD_PARTY_NOTICES.md                # サードパーティ OSS ライセンス一覧
├── .gitignore                            # Git除外定義
└── .gitattributes                        # 改行コード制御定義
```

---

## 4. 外部設定ファイル仕様

設定・認証情報・ユーザー追加言語パックは、リポジトリ誤コミット防止とUAC権限エラー回避のため、`%AppData%\FTPDX\` 配下にアトミック書き込みで保存される。

### 4.1 ブックマークファイル (`%AppData%\FTPDX\bookmarks.json`)

| フィールド名 | 型 | 説明 |
|---|---|---|
| `Name` | string | ブックマーク表示名（大文字小文字を区別せず一意キー扱い） |
| `Host` | string | FTPサーバーホスト名またはIPアドレス |
| `Port` | int | ポート番号（1〜65535、既定: 21） |
| `User` | string | ログインユーザー名 |
| `EncryptedPassword` | string | Windows DPAPIで暗号化されたパスワードのBase64文字列 |
| `Encryption` | int | `0`: Auto, `1`: PlainFtp, `2`: ExplicitFtps, `3`: ImplicitFtps |
| `AllowInvalidCert` | bool | 自己署名証明書等の証明書検証エラーを許容するか（既定: `false`＝TLS証明書検証ON） |
| `EnableFolderFilter` | bool | 特定フォルダ抽出モードのON/OFF（既定: `false`） |
| `FilterFolder` | string | 抽出対象フォルダ名（`/` 等ファイル名禁止文字で複数指定可、既定: `""`） |
| `Workers` | int | 並列ワーカー数（1〜16、既定: 5） |
| `LocalDir` | string | ローカル初期パス |
| `InitialRemoteDir` | string | リモート初期パス（既定: `"/"`） |
| `EnableUploadBackup` | bool? | ブックマーク個別のアップロード前自動バックアップON/OFF（未設定時は `null` で全体設定を継承） |
| `UploadBackupDir` | string | ブックマーク個別のアップロード前バックアップ保存先ルートフォルダ（既定: `""`） |

### 4.2 アプリケーション設定ファイル (`%AppData%\FTPDX\settings.json`)

| フィールド名 | 型 | 既定値 | 説明 |
|---|---|---|---|
| `SettingsVersion` | int | `3` | 設定マイグレーション用バージョン |
| `ThemeName` | string | `"Light"` | `"Light"`（既定）または `"Dark"` |
| `LanguageCode` | string | `"ja"` | 選択中の言語コード（`"ja"`, `"en"`, または外部JSONの `code`） |
| `WindowWidth` | int | `1280` | 終了時の通常ウィンドウ幅 |
| `WindowHeight` | int | `800` | 終了時の通常ウィンドウ高さ |
| `LastLocalDir` | string | `""` | 最終表示ローカルパス |
| `EnableFolderFilter` | bool | `false` | 特定フォルダ抽出モードのON/OFF |
| `LastFilterFolders` | string | `""` | 最終入力の抽出フォルダ名 |
| `DefaultWorkers` | int | `5` | 最終設定の並列数 |
| `SkipSameSize` | bool | `true` | 同サイズスキップ設定 |
| `AlwaysOverwriteOnUpload` | bool | `false` | アップロード時の上書き確認を省略するか（既定: `false`＝毎回確認） |
| `EnableUploadBackup` | bool | `false` | アップロード前のサーバー既存ファイル自動バックアップON/OFF |
| `UploadBackupDir` | string | `""` | アップロード前自動バックアップのローカル保存先ルートフォルダ |

### 4.3 外部言語パック (`lang\*.json` / `%AppData%\FTPDX\lang\*.json`)
```json
{
  "code": "ko",
  "name": "한국어",
  "author": "Contributor Name",
  "version": "1.7.11",
  "strings": {
    "menu.conn": "연결(&C)"
  }
}
```

---

## 5. セキュリティ仕様

1. **認証情報の保護**: パスワードは平文保存せず、`ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser)` を用いて暗号化する。
2. **追加エントロピーと互換性**: アプリ固有エントロピー `FTPDX.Bookmark.v0.1.0` を維持し、バージョンアップ後も既存ブックマークをそのまま復号可能。
3. **別環境コピー時の挙動**: `bookmarks.json` を別PCや別Windowsユーザーへコピーしても復号できず、例外で落とさずに安全に空文字を返す。
4. **パストラバーサル・Windows予約名・リパースポイント防御**: ダウンロード時のローカルパス構築で `.` / `..` 除去、禁止文字置換、Windows 予約デバイス名安全化に加え、`Path.GetFullPath` によるベースフォルダ内厳密包含検証を実施。アップロード走査時は `FileAttributes.ReparsePoint` をスキップしてシンボリックリンク／ジャンクション経由の意図外送信を防止。
5. **暗号化通信 (FTPS / TLS 1.2+ 強制)**: `SslProtocols.Tls12 | SslProtocols.Tls13` を強制して SSL3/TLS 1.0/1.1 ダウングレードを遮断し、平文FTP・自己証明書許可時にはログへ警告を出力。
6. **コマンド・CRLF インジェクション＆DoS 防御**: ホスト名・ユーザー名・リモートパスの制御文字（CR/LF/NUL）拒否・除去、`explorer.exe` / `powershell.exe` の絶対パス＋`ArgumentList`／環境変数経由実行、外部 INI (10MB) / 言語 JSON (2MB・2,000キー) / インストーラー ZIP (500件・500MB) の上限検査、および `error.log` 認証情報マスキング＆1MBローテーションを実装。

## v1.3.0 新機能モジュール構成
- `src/FTPDX.Core/DirectoryDiffEngine.cs`: GUI 非依存のファイル差分比較（8 状態）・絞り込み（6 モード）・ワイルドカード／日本語検索・隠しファイル判定・色覚配慮配色エンジン。
- `src/FTPDX.Core/SynchronizedBrowsingHelper.cs`: 異なる絶対パス起点間の双方向フォルダ連動解決・範囲外検知ヘルパー。
- `src/FTPDX.Core/ServerProtectionPolicy.cs`: 環境区分・識別カラー・保護レベル（通常／確認強化／読み取り専用）・9 項目転送計画ガード・シンボリックリンク実体解決対応の作業フォルダ境界検証。

## Auto-Compression（通信時自動圧縮）＆ v1.7.11 高速化仕様

- **概要（既定 ON）**: 対応するサーバー・プロトコルとの通信経路上のみでデータを透過的に自動圧縮し、サーバーやローカル PC に保存されるファイルの内容・拡張子・サイズ・SHA-256 ハッシュを一切変更せずに通信量を削減します（サーバー側への追加ソフト設置・設定変更不要）。
- **プロトコル別対応状況**:
  - **SFTP**: 対応（`SSH.NET` 標準の認証後遅延圧縮 `zlib@openssh.com` 優先、`zlib` 次点、非対応サーバーは自動 `none`、接続異常時は自動フォールバック＋60 分 TTL キャッシュ）。
  - **WebDAV ダウンロード**: 対応（`HttpClient` 全体の自動展開は常に OFF とし、圧縮適性ファイルの `GET` のみ明示的に `Accept-Encoding: gzip, deflate` を付与して実 `Content-Encoding` 応答をストリーミング展開＋実測通信量を記録。`.gz`/`.zip` 等およびアップロードは非圧縮・生バイト列そのまま保持）。
  - **実測性能による動的最適化**: Auto-Turbo 2.0 と競合しない定常状態で、非圧縮実績比の速度低下・高 CPU 負荷（85% 以上）・実測削減率 5% 未満が 2 連続観測された場合に以降の接続を自動で通常転送へ切り替え、サイト別比較キャッシュ（TTL 60 分）へ学習。
  - **FTP / FTPS**: `FluentFTP 52.1.0` が `MODE Z` データストリーム透過圧縮に未対応のため安全に通常転送を維持。
  - **Amazon S3**: オブジェクト表現（`Content-Encoding`）改変防止のため対象外・通常転送を維持。
- **Auto-Turbo 2.0 安定化 ＆ PreScan 並列化**: 最適化確定後の 25 秒最低維持時間・3 連続持続低下でのみ下方向再探索・キュー終盤ロック・評価指標明示 (`files/s` / `MB/s`)・親フォルダ事前スキャンの深さ階層別最大 4 並列化を統合しています。
