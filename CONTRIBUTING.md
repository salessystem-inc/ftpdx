<p align="right">
  <b>日本語</b> | <a href="./CONTRIBUTING.en.md">English</a>
</p>

# FTPDX へのコントリビューションガイド

FTPDX へのコントリビューションを歓迎します！バグ報告、機能提案、翻訳（言語ファイル JSON の追加）、プルリクエストのいずれも大歓迎です。

## 開発環境
- Windows 10 / 11 (x64 / ARM64 / x86)、macOS 14+ (Apple Silicon / Intel)、Linux (x64)
- [.NET 10 SDK (LTS)](https://dotnet.microsoft.com/download/dotnet/10.0)（Windows は `build.bat` 実行時に自動導入も可能）

## ローカルビルド手順
```bat
git clone https://github.com/salessystem-inc/ftpdx.git
cd ftpdx
build.bat
```

## 新しい言語ファイルの提供方法
1. `lang/en.json` または `lang/ja.json` をコピーし、`lang/<言語コード>.json`（例: `lang/ko.json`, `lang/zh-CN.json`）を作成します。
2. `code`・`name`・`author` と `strings` 配下の各文言を翻訳します。
3. FTPDX アプリ内の地球アイコンメニュー「言語ファイルを追加 (JSON)...」で表示確認のうえ、Pull Request を作成してください。

## プルリクエストの流れ
1. リポジトリをフォークし、`main` からブランチを作成してください（例: `feat/lang-ko`, `fix/reconnect-timeout`）。
2. 変更後、`build.bat` でエラーなくビルドできることを確認してください。
3. 変更内容と動作確認結果を明記して Pull Request を作成してください。

## セキュリティ・認証情報に関する注意
- `bookmarks.json`・`settings.json`・テスト用実サーバーの接続情報やパスワードを絶対にコミットしないでください。
