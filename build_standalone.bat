@echo off
chcp 65001 > nul
cd /d "%~dp0"

echo ==================================================
echo   FTPDX v0.1.3 Standalone Build [.NET 8 Auto-Setup]
echo ==================================================
echo.

REM --- 1. 実行OSのアーキテクチャを自動判別 (WOW64対応) ---
set "RAW_ARCH=%PROCESSOR_ARCHITEW6432%"
if "%RAW_ARCH%"=="" set "RAW_ARCH=%PROCESSOR_ARCHITECTURE%"

set "DOTNET_ARCH=x64"
if /i "%RAW_ARCH%"=="ARM64" set "DOTNET_ARCH=arm64"
if /i "%RAW_ARCH%"=="AMD64" set "DOTNET_ARCH=x64"
if /i "%RAW_ARCH%"=="x86" set "DOTNET_ARCH=x86"
set "RID=win-%DOTNET_ARCH%"

set "SYS_DOTNET_DIR=C:\Program Files\dotnet"
if /i "%DOTNET_ARCH%"=="x86" set "SYS_DOTNET_DIR=C:\Program Files (x86)\dotnet"
set "USER_DOTNET_DIR=%LocalAppData%\Microsoft\dotnet"

echo [環境判定] OSアーキテクチャ: %RAW_ARCH% -^> ターゲット: %RID%
echo.

REM --- 2. 既存の .NET 8 SDK を検出 ---
call :check_dotnet8
if not errorlevel 1 goto :dotnet_ready

if exist "%SYS_DOTNET_DIR%\dotnet.exe" set "DOTNET_ROOT=%SYS_DOTNET_DIR%"
if exist "%SYS_DOTNET_DIR%\dotnet.exe" set "PATH=%SYS_DOTNET_DIR%;%PATH%"
call :check_dotnet8
if not errorlevel 1 goto :dotnet_ready

if exist "%USER_DOTNET_DIR%\dotnet.exe" set "DOTNET_ROOT=%USER_DOTNET_DIR%"
if exist "%USER_DOTNET_DIR%\dotnet.exe" set "PATH=%USER_DOTNET_DIR%;%PATH%"
call :check_dotnet8
if not errorlevel 1 goto :dotnet_ready

REM --- 3. .NET 8 SDK が未導入のため環境にマッチした版を自動インストール ---
echo [自動導入] %RID% 用の .NET 8 SDK が見つかりませんでした。自動インストールを開始します...
echo.

where winget >nul 2>nul
if errorlevel 1 goto :install_via_ps

echo [自動導入 1/2] winget で Microsoft.DotNet.SDK.8 [%DOTNET_ARCH%] をインストール中...
winget install --id Microsoft.DotNet.SDK.8 -e --source winget --architecture %DOTNET_ARCH% --accept-package-agreements --accept-source-agreements
if errorlevel 1 goto :install_via_ps

if exist "%SYS_DOTNET_DIR%\dotnet.exe" set "DOTNET_ROOT=%SYS_DOTNET_DIR%"
if exist "%SYS_DOTNET_DIR%\dotnet.exe" set "PATH=%SYS_DOTNET_DIR%;%PATH%"
call :check_dotnet8
if not errorlevel 1 goto :dotnet_ready

:install_via_ps
echo.
echo [自動導入 2/2] Microsoft公式インストーラーで .NET 8 SDK [%DOTNET_ARCH%] を導入中...
echo               インストール先: %USER_DOTNET_DIR%
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='Stop'; [Net.ServicePointManager]::SecurityProtocol=[Net.SecurityProtocolType]::Tls12; $dir=Join-Path $env:LocalAppData 'Microsoft\dotnet'; $script=Join-Path $env:TEMP 'dotnet-install.ps1'; Invoke-WebRequest -UseBasicParsing -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $script; & $script -Channel 8.0 -Architecture '%DOTNET_ARCH%' -InstallDir $dir; [Environment]::SetEnvironmentVariable('DOTNET_ROOT',$dir,'User'); $up=[Environment]::GetEnvironmentVariable('Path','User'); if (-not $up) { $up='' }; $parts=$up -split ';'; if ($parts -notcontains $dir) { [Environment]::SetEnvironmentVariable('Path',($dir + ';' + $up).TrimEnd(';'),'User') }"
if errorlevel 1 goto :install_failed

set "DOTNET_ROOT=%USER_DOTNET_DIR%"
set "PATH=%USER_DOTNET_DIR%;%PATH%"
call :check_dotnet8
if errorlevel 1 goto :install_failed

:dotnet_ready
echo [確認完了] .NET 8 SDK を検出しました。
echo [1/2] 完全スタンドアロン単一EXEをビルド中（初回は数分かかります）...
dotnet publish FTPDX.csproj -c Release -r %RID% -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true --self-contained true -o ./dist-standalone
if errorlevel 1 goto :build_failed

echo.
echo [2/2] ビルド完了: dist-standalone\FTPDX.exe [%RID%]
echo ※ このEXEは .NET 未導入の別PC（同一アーキテクチャ）でもそのまま起動できます。
pause
exit /b 0

:check_dotnet8
where dotnet >nul 2>nul
if errorlevel 1 exit /b 1
dotnet --list-sdks 2>nul | findstr /b "8\." >nul
if errorlevel 1 exit /b 1
exit /b 0

:install_failed
echo.
echo [エラー] .NET 8 SDK [%DOTNET_ARCH%] の自動インストールに失敗しました。
echo インターネット接続をご確認のうえ、手動で .NET 8 SDK をインストールしてください:
echo https://dotnet.microsoft.com/download/dotnet/8.0
pause
exit /b 1

:build_failed
echo.
echo [エラー] ビルドに失敗しました。エラー内容を確認してください。
pause
exit /b 1
