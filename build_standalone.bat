@echo off
chcp 65001 > nul
cd /d "%~dp0"

echo ==================================================
echo   FTPDX v0.1.1 Standalone Build [.NET 8 Included]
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
echo [1/2] 完全スタンドアロン単一EXEをビルド中（初回は数分かかります）...
dotnet publish FTPDX.csproj -c Release -r win-x64 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true --self-contained true -o ./dist-standalone
if errorlevel 1 goto :build_failed

echo.
echo [2/2] ビルド完了: dist-standalone\FTPDX.exe
echo ※ このEXEは .NET 未導入のWindows PCでもそのまま起動できます。
pause
exit /b 0

:build_failed
echo.
echo [エラー] ビルドに失敗しました。エラー内容を確認してください。
pause
exit /b 1
