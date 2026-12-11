@echo off
chcp 65001 > nul
cd /d "%~dp0"

echo ==============================================================
echo   FTPDX v1.1.30 Standalone Build [Portable + Setup EXE]
echo ==============================================================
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

REM --- 2. 既存の .NET 10 SDK を検出 ---
call :check_dotnet10
if not errorlevel 1 goto :dotnet_ready

if exist "%SYS_DOTNET_DIR%\dotnet.exe" set "DOTNET_ROOT=%SYS_DOTNET_DIR%"
if exist "%SYS_DOTNET_DIR%\dotnet.exe" set "PATH=%SYS_DOTNET_DIR%;%PATH%"
call :check_dotnet10
if not errorlevel 1 goto :dotnet_ready

if exist "%USER_DOTNET_DIR%\dotnet.exe" set "DOTNET_ROOT=%USER_DOTNET_DIR%"
if exist "%USER_DOTNET_DIR%\dotnet.exe" set "PATH=%USER_DOTNET_DIR%;%PATH%"
call :check_dotnet10
if not errorlevel 1 goto :dotnet_ready

REM --- 3. .NET 10 SDK が未導入のため環境にマッチした版を自動インストール ---
echo [自動導入] %RID% 用の .NET 10 SDK が見つかりませんでした。自動インストールを開始します...
echo.

where winget >nul 2>nul
if errorlevel 1 goto :install_via_ps

echo [自動導入 1/2] winget で Microsoft.DotNet.SDK.10 [%DOTNET_ARCH%] をインストール中...
winget install --id Microsoft.DotNet.SDK.10 -e --source winget --architecture %DOTNET_ARCH% --accept-package-agreements --accept-source-agreements
if errorlevel 1 goto :install_via_ps

if exist "%SYS_DOTNET_DIR%\dotnet.exe" set "DOTNET_ROOT=%SYS_DOTNET_DIR%"
if exist "%SYS_DOTNET_DIR%\dotnet.exe" set "PATH=%SYS_DOTNET_DIR%;%PATH%"
call :check_dotnet10
if not errorlevel 1 goto :dotnet_ready

:install_via_ps
echo.
echo [自動導入 2/2] Microsoft公式インストーラーで .NET 10 SDK [%DOTNET_ARCH%] を導入中...
echo               インストール先: %USER_DOTNET_DIR%
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='Stop'; [Net.ServicePointManager]::SecurityProtocol=[Net.SecurityProtocolType]::Tls12; $dir=Join-Path $env:LocalAppData 'Microsoft\dotnet'; $script=Join-Path $env:TEMP 'dotnet-install.ps1'; try { Invoke-WebRequest -UseBasicParsing -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $script; & $script -Channel 10.0 -Architecture '%DOTNET_ARCH%' -InstallDir $dir } finally { Remove-Item -LiteralPath $script -Force -ErrorAction SilentlyContinue }; [Environment]::SetEnvironmentVariable('DOTNET_ROOT',$dir,'User'); $up=[Environment]::GetEnvironmentVariable('Path','User'); if (-not $up) { $up='' }; $parts=$up -split ';'; if ($parts -notcontains $dir) { [Environment]::SetEnvironmentVariable('Path',($dir + ';' + $up).TrimEnd(';'),'User') }"
if errorlevel 1 goto :install_failed

set "DOTNET_ROOT=%USER_DOTNET_DIR%"
set "PATH=%USER_DOTNET_DIR%;%PATH%"
call :check_dotnet10
if errorlevel 1 goto :install_failed

:dotnet_ready
echo [確認完了] .NET 10 SDK を検出しました。
echo.
echo [1/3] ポータブル版単一EXE (インストール不要) をビルド中...
dotnet publish FTPDX.csproj -c Release -r %RID% -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true --self-contained true -o ./dist-standalone
if errorlevel 1 goto :build_failed
if not exist "dist-standalone\FTPDX.exe" goto :build_failed

echo.
echo [2/3] セットアップ内蔵パッケージ (installer\payload.zip) を生成中...
if exist "installer\_stage" rmdir /s /q "installer\_stage"
if exist "installer\payload.zip" del /f /q "installer\payload.zip"
mkdir "installer\_stage"
mkdir "installer\_stage\lang"
copy /y "dist-standalone\FTPDX.exe" "installer\_stage\FTPDX.exe" >nul
if errorlevel 1 goto :payload_failed
copy /y "README.txt" "installer\_stage\README.txt" >nul
if errorlevel 1 goto :payload_failed
copy /y "README.en.txt" "installer\_stage\README.en.txt" >nul
if errorlevel 1 goto :payload_failed
copy /y "LICENSE" "installer\_stage\LICENSE" >nul
if errorlevel 1 goto :payload_failed
copy /y "THIRD_PARTY_NOTICES.md" "installer\_stage\THIRD_PARTY_NOTICES.md" >nul
if errorlevel 1 goto :payload_failed
xcopy /e /i /y /q "lang" "installer\_stage\lang" >nul
if errorlevel 1 goto :payload_failed
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='Stop'; Add-Type -AssemblyName System.IO.Compression.FileSystem; $src=(Get-Item -LiteralPath 'installer\_stage').FullName; $dst=Join-Path (Get-Item -LiteralPath 'installer').FullName 'payload.zip'; if (Test-Path -LiteralPath $dst) { Remove-Item -LiteralPath $dst -Force }; [System.IO.Compression.ZipFile]::CreateFromDirectory($src, $dst, [System.IO.Compression.CompressionLevel]::Optimal, $false)"
if errorlevel 1 goto :payload_failed
if not exist "installer\payload.zip" goto :payload_failed

echo.
echo [3/3] インストールセットアップEXE をビルド中...
if exist "installer\obj" rmdir /s /q "installer\obj"
if exist "installer\bin" rmdir /s /q "installer\bin"
dotnet publish installer\FTPDX.Setup.csproj -c Release -r %RID% -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true --self-contained true -o ./dist-installer-standalone
if errorlevel 1 goto :build_failed

if exist "dist-installer-standalone\FTPDX_Setup_v1.1.30_standalone.exe" del /f /q "dist-installer-standalone\FTPDX_Setup_v1.1.30_standalone.exe"
if not exist "dist-installer-standalone\FTPDX_Setup.exe" goto :build_failed
move /y "dist-installer-standalone\FTPDX_Setup.exe" "dist-installer-standalone\FTPDX_Setup_v1.1.30_standalone.exe" >nul
if errorlevel 1 goto :build_failed
if not exist "dist-installer-standalone\FTPDX_Setup_v1.1.30_standalone.exe" goto :build_failed
if exist "installer\_stage" rmdir /s /q "installer\_stage"
if exist "installer\payload.zip" del /f /q "installer\payload.zip"

echo.
echo ==============================================================
echo   ビルド完了！ [%RID%]
echo   1. ポータブル版 (インストール不要): dist-standalone\FTPDX.exe
echo   2. インストーラー版 (セットアップ): dist-installer-standalone\FTPDX_Setup_v1.1.30_standalone.exe
echo   ※ 両方とも .NET 未導入の Windows PC でそのまま起動できます。
echo ==============================================================
pause
exit /b 0

:check_dotnet10
where dotnet >nul 2>nul
if errorlevel 1 exit /b 1
dotnet --list-sdks 2>nul | findstr /b "10\." >nul
if errorlevel 1 exit /b 1
exit /b 0

:install_failed
echo.
echo [エラー] .NET 10 SDK [%DOTNET_ARCH%] の自動インストールに失敗しました。
echo インターネット接続をご確認のうえ、手動で .NET 10 SDK をインストールしてください:
echo https://dotnet.microsoft.com/download/dotnet/10.0
pause
exit /b 1

:payload_failed
if exist "installer\_stage" rmdir /s /q "installer\_stage"
if exist "installer\payload.zip" del /f /q "installer\payload.zip"
echo.
echo [エラー] セットアップ内蔵パッケージ (payload.zip) の作成に失敗しました。
pause
exit /b 1

:build_failed
if exist "installer\_stage" rmdir /s /q "installer\_stage"
if exist "installer\payload.zip" del /f /q "installer\payload.zip"
echo.
echo [エラー] ビルドに失敗しました。エラー内容を確認してください。
pause
exit /b 1
