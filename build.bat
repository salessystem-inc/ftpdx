@echo off
chcp 65001 > nul
cd /d "%~dp0"

echo ==================================================
echo   FTPDX v0.1.1 Build Script [.NET 8 WinForms]
echo ==================================================
echo.

where dotnet >nul 2>nul
if not errorlevel 1 goto :dotnet_ready

if exist "C:\Program Files\dotnet\dotnet.exe" set "PATH=%PATH%;C:\Program Files\dotnet"
where dotnet >nul 2>nul
if not errorlevel 1 goto :dotnet_ready

echo [エラー] dotnet コマンドが見つかりません。
echo .NET 8 SDK をインストールしてから再実行してください:
echo https://dotnet.microsoft.com/download/dotnet/8.0
pause
exit /b 1

:dotnet_ready
echo [1/2] パッケージ復元と単一EXEビルドを実行中...
dotnet publish FTPDX.csproj -c Release -r win-x64 -p:PublishSingleFile=true --self-contained false -o ./dist
if errorlevel 1 goto :build_failed

echo.
echo [2/2] ビルド完了: dist\FTPDX.exe
echo ※ .NETランタイム未導入PCでも動く完全単体版を作る場合は build_standalone.bat を実行してください。
pause
exit /b 0

:build_failed
echo.
echo [エラー] ビルドに失敗しました。エラー内容を確認してください。
pause
exit /b 1
