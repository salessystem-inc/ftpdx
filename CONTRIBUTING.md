# Contributing to FTPDX

FTPDX へのコントリビューションを歓迎します！バグ報告、機能提案、プルリクエストのいずれも大歓迎です。  
Contributions to FTPDX are welcome! Bug reports, feature requests, and pull requests are all appreciated.

## 開発環境 / Development Environment
- Windows 10 / 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

## ローカルビルド手順 / Local Build
```bat
git clone https://github.com/salessystem-inc/ftpdx.git
cd ftpdx
build.bat
```

## プルリクエストの流れ / Pull Request Workflow
1. リポジトリをフォークし、`main` から機能・修正用ブランチを作成してください（例: `fix/reconnect-timeout`, `feat/sftp-support`）。
2. 変更後、`build.bat` でエラーなくビルドできることを確認してください。
3. 変更内容と動作確認結果を明記して Pull Request を作成してください。

## セキュリティ・認証情報に関する注意
- `bookmarks.json` やテスト用の実サーバー情報・パスワードを絶対にコミットしないでください。
