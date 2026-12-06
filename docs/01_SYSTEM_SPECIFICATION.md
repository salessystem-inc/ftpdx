# FTPDX システム全体仕様書

- **プロダクト名**: FTPDX
- **バージョン**: v0.3.1
- **作成者**: salessystem-inc
- **リポジトリ**: https://github.com/salessystem-inc/ftpdx
- **対象OS**: Windows 10 / Windows 11 (x64)
- **ライセンス**: MIT License

---

## 1. 開発背景と目的

従来の代表的な Windows 向け FTP クライアント（FFFTP 等）では、数万件規模のファイル転送時や長時間接続時に以下の課題が発生しやすい。

1. 1ファイルごとの同期処理・逐次UI描画による深刻な動作低下・フリーズ。
2. サーバー側のアイドルタイムアウトによる頻繁な切断と手動再接続の手間。
3. 複数ディレクトリ配下に散在する特定フォルダ（例: 各プロジェクト配下の `data` フォルダのみ）を一括抽出ダウンロードする機能の欠如。

**FTPDX** はこれらを根本解決し、「シンプル・軽量・落ちない・切れない・速い」を両立するオープンソース Windows アプリケーションとして設計されている。

---

## 2. システム要件・技術スタック

| 項目 | 仕様 |
|---|---|
| 開発言語 | C# 12 (.NET 8) |
| フレームワーク | .NET 8 Windows Desktop (`net8.0-windows`, WinForms) |
| FTP/FTPS 通信ライブラリ | FluentFTP 52.0.0 |
| パスワード暗号化 | `System.Security.Cryptography.ProtectedData` 8.0.0 (Windows DPAPI) |
| 文字コードサポート | UTF-8 + `System.Text.Encoding.CodePages` 8.0.0 (Shift_JIS 等レガシー対応) |
| ビルド方式 | `.bat` ファイル1回実行による単一 `.exe` 生成 (`dotnet publish`) |
| CI/CD 自動配布 | GitHub Actions (`windows-latest`) による自動ビルド・タグリリース |
| 配布形態 | フレームワーク依存単一EXE (`dist\FTPDX.exe`) / 完全単体EXE (`dist-standalone\FTPDX.exe`) |

---

## 3. ディレクトリ・ファイル構成

```text
ftpdx/
├── .github/
│   ├── ISSUE_TEMPLATE/
│   │   ├── bug_report.md               # バグ報告テンプレート
│   │   └── feature_request.md          # 機能提案テンプレート
│   └── workflows/
│       └── build-and-release.yml       # GitHub Actions 自動ビルド＆リリース定義
├── docs/
│   ├── 01_SYSTEM_SPECIFICATION.md      # 本書（システム全体仕様書）
│   ├── 02_FUNCTIONAL_SPECIFICATION.md  # 機能詳細仕様書
│   ├── 03_DESIGN_AND_ARCHITECTURE.md   # 内部設計・アーキテクチャ仕様書
│   └── 04_BUILD_AND_RELEASE_GUIDE.md   # ビルド・配布・運用ガイド
├── FTPDX.csproj                        # プロジェクト定義・NuGetパッケージ依存関係
├── build.bat                           # 標準ビルドスクリプト（軽量単一EXE生成）
├── build_standalone.bat                # スタンドアロンビルドスクリプト（.NET同梱EXE生成）
├── Program.cs                          # エントリポイント・グローバル例外ハンドラ・文字コード初期化
├── AppSettings.cs                      # UI設定の永続化管理（アトミック保存）
├── BookmarkManager.cs                  # DPAPI暗号化ブックマーク管理（アトミック保存）
├── FfftpIniMigrator.cs                 # FFFTP互換INIインポート・エクスポート（設定移行）
├── ThemeManager.cs                     # テーマ定義・ダブルバッファリングListView・ソーター
├── FtpTransferEngine.cs                # 通信・Keep-Alive・探索・並列転送・リトライの中核エンジン
├── MainForm.cs                         # モダン2ペインGUIおよびイベント制御
├── README.txt                          # エンドユーザー向け使い方マニュアル
├── README.md                           # GitHub公開用リポジトリ概要
├── CHANGELOG.md                        # バージョン別変更履歴
├── CONTRIBUTING.md                     # コントリビューションガイド
├── LICENSE                             # MIT License
├── .gitignore                          # Git除外定義
└── .gitattributes                      # 改行コード制御定義
```

---

## 4. 外部設定ファイル仕様

設定および認証情報は、リポジトリ誤コミット防止とUAC権限エラー回避のため、すべてユーザーの `AppData\Roaming` 配下に一時ファイル経由のアトミック書き込みで保存される。

### 4.1 ブックマークファイル
- **パス**: `%AppData%\FTPDX\bookmarks.json`
- **文字コード**: UTF-8
- **スキーマ**（JSON配列）:

| フィールド名 | 型 | 説明 |
|---|---|---|
| `Name` | string | ブックマーク表示名（大文字小文字を区別せず一意キー扱い） |
| `Host` | string | FTPサーバーホスト名またはIPアドレス |
| `Port` | int | ポート番号（1〜65535、既定: 21） |
| `User` | string | ログインユーザー名 |
| `EncryptedPassword` | string | Windows DPAPIで暗号化されたパスワードのBase64文字列 |
| `Encryption` | int | `0`: Auto, `1`: PlainFtp, `2`: ExplicitFtps, `3`: ImplicitFtps |
| `AllowInvalidCert` | bool | 自己署名証明書等の証明書検証エラーを許容するか（既定: `true`） |
| `FilterFolder` | string | 抽出対象フォルダ名（カンマ区切り複数指定可、既定: `"data"`） |
| `Workers` | int | 並列ワーカー数（1〜16、既定: 5） |
| `LocalDir` | string | ローカル初期パス |
| `InitialRemoteDir` | string | リモート初期パス（既定: `"/"`） |

### 4.2 アプリケーション設定ファイル
- **パス**: `%AppData%\FTPDX\settings.json`
- **保存タイミング**: ウィンドウ終了時（`FormClosing`）

| フィールド名 | 型 | 既定値 | 説明 |
|---|---|---|---|
| `ThemeName` | string | `"Light"` | `"Light"`（既定）または `"Dark"` |
| `WindowWidth` | int | `1280` | 終了時の通常ウィンドウ幅 |
| `WindowHeight` | int | `800` | 終了時の通常ウィンドウ高さ |
| `LastLocalDir` | string | `""` | 最終表示ローカルパス（空・不在時はデスクトップ配下 `FTPDX_Downloads`） |
| `EnableFolderFilter` | bool | `true` | 特定フォルダ抽出モードのON/OFF |
| `LastFilterFolders` | string | `"data"` | 最終入力の抽出フォルダ名 |
| `DefaultWorkers` | int | `5` | 最終設定の並列数 |
| `SkipSameSize` | bool | `true` | 同サイズスキップ設定 |

---

## 5. セキュリティ仕様

1. **認証情報の保護**: パスワードは平文保存せず、`ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser)` を用いて暗号化する。
2. **追加エントロピーと互換性**: アプリ固有エントロピー `FTPDX.Bookmark.v0.1.0` を付与し、他アプリからの不用意な復号を抑止するとともに、バージョンアップ後も既存ブックマークをそのまま復号可能としている。
3. **別環境コピー時の挙動**: `bookmarks.json` を別PCや別Windowsユーザーへコピーしても復号できず、例外で落とさずに安全に空文字を返す。
4. **パストラバーサル・Windows予約名防御**: ダウンロード時のローカルパス構築（`BuildSafeLocalPath` / `SanitizeWindowsSegment`）にて `.` / `..` セグメント除去、禁止文字の `_` 置換、末尾ドット・空白除去、Windows 予約デバイス名（`CON`, `PRN`, `AUX`, `NUL`, `COM1..9`, `LPT1..9`）の `_` プレフィックス付与を実施する。
5. **暗号化通信 (FTPS)**: 自動判別（`Auto`）、Explicit FTPS、Implicit FTPS、および平文FTPに対応。
