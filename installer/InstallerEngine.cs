using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32;

namespace FTPDX.Setup;

public record InstallOptions(
    string InstallDirectory,
    bool CreateDesktopShortcut,
    bool CreateStartMenuShortcut,
    bool RunAtWindowsStartup,
    bool LaunchAfterInstall,
    bool IsJapanese);

public record UninstallOutcome(
    bool NeedsDeferredSelfCleanup,
    string UninstallerExePath,
    string InstallDirectory);

public static class InstallerEngine
{
    public const string AppName = "FTPDX";
    public const string AppVersion = "0.7.2";
    private const int MaxPayloadEntries = 500;
    private const long MaxPayloadUncompressedBytes = 500L * 1024 * 1024; // 500MB
    public const string Publisher = "salessystem-inc";
    public const string RepoUrl = "https://github.com/salessystem-inc/ftpdx";
    public const string PayloadResourceName = "FTPDX.Setup.payload.zip";

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\FTPDX";

    public static string DefaultInstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs",
        AppName);

    public static string UserDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        AppName);

    public static string StartMenuFolderPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
        AppName);

    public static string DesktopShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        $"{AppName}.lnk");

    public static bool HasEmbeddedPayload()
    {
        return Assembly.GetExecutingAssembly().GetManifestResourceInfo(PayloadResourceName) != null;
    }

    public static long GetEstimatedRequiredBytes()
    {
        long total = 0;
        try
        {
            using Stream? payloadStream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResourceName);
            if (payloadStream != null)
            {
                using var archive = new ZipArchive(payloadStream, ZipArchiveMode.Read);
                foreach (var entry in archive.Entries)
                {
                    if (!string.IsNullOrEmpty(entry.Name))
                    {
                        total += Math.Max(0, entry.Length);
                    }
                }
            }
        }
        catch { }

        try
        {
            string? selfPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(selfPath) && File.Exists(selfPath))
            {
                total += new FileInfo(selfPath).Length;
            }
        }
        catch { }

        return total;
    }

    public static bool IsExistingInstallPresent(string installDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(installDir)) return false;
            string full = Path.GetFullPath(installDir.Trim());
            return File.Exists(Path.Combine(full, "FTPDX.exe"));
        }
        catch
        {
            return false;
        }
    }

    public static long? TryGetDriveFreeBytes(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            string? root = Path.GetPathRoot(Path.GetFullPath(path.Trim()));
            if (string.IsNullOrWhiteSpace(root)) return null;
            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch
        {
            return null;
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.0} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.1} MB";
        double gb = mb / 1024.0;
        return $"{gb:0.2} GB";
    }

    public static bool ReadPreferredDarkTheme()
    {
        try
        {
            string settingsPath = Path.Combine(UserDataDir, "settings.json");
            if (!File.Exists(settingsPath)) return false;
            using var fs = new FileStream(settingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = JsonDocument.Parse(fs);
            if (doc.RootElement.TryGetProperty("ThemeName", out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                return string.Equals(prop.GetString(), "Dark", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { }
        return false;
    }


    public static bool IsStartupRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var val = key?.GetValue(AppName) as string;
            if (string.IsNullOrWhiteSpace(val)) return false;
            string unquoted = val.Trim().Trim('"');
            return File.Exists(unquoted);
        }
        catch
        {
            return false;
        }
    }

    public static string ResolveExistingInstallDir()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath, writable: false);
            var loc = key?.GetValue("InstallLocation") as string;
            if (!string.IsNullOrWhiteSpace(loc)) return loc.Trim();
        }
        catch { }

        string? selfPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(selfPath))
        {
            string? selfDir = Path.GetDirectoryName(selfPath);
            if (!string.IsNullOrWhiteSpace(selfDir) && File.Exists(Path.Combine(selfDir, "FTPDX.exe")))
            {
                return selfDir;
            }
        }

        return DefaultInstallDir;
    }

    /// <summary>
    /// インストール先パスの妥当性と安全性（ドライブ直下・Windowsシステムフォルダ誤指定の防止）を検証する。
    /// </summary>
    public static string ValidateInstallDirectory(string rawDir, bool isJapanese)
    {
        if (string.IsNullOrWhiteSpace(rawDir))
        {
            throw new InvalidOperationException(isJapanese
                ? "インストール先フォルダを指定してください。"
                : "Please specify an installation folder.");
        }

        string trimmedRaw = rawDir.Trim();
        if (trimmedRaw.Contains('"') || trimmedRaw.Any(char.IsControl))
        {
            throw new InvalidOperationException(isJapanese
                ? "インストール先パスに使用できない文字（引用符や制御文字）が含まれています。"
                : "Installation path contains disallowed characters (quotes or control characters).");
        }

        string full;
        try
        {
            full = Path.GetFullPath(trimmedRaw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(isJapanese
                ? $"インストール先パスが無効です: {ex.Message}"
                : $"Invalid installation path: {ex.Message}");
        }

        string? root = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(full) ||
            string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(isJapanese
                ? "ドライブのルート直下（例: C:\\）にはインストールできません。サブフォルダ（例: C:\\Apps\\FTPDX）を指定してください。"
                : "Cannot install directly to a drive root (e.g. C:\\). Please choose a dedicated subfolder such as C:\\Apps\\FTPDX.");
        }

        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.IsNullOrWhiteSpace(winDir) &&
            (string.Equals(full, winDir, StringComparison.OrdinalIgnoreCase) ||
             full.StartsWith(winDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(isJapanese
                ? "Windows システムフォルダ配下にはインストールできません。別のフォルダを指定してください。"
                : "Cannot install inside the Windows system directory. Please choose another folder.");
        }

        // 共有・システム直下フォルダへの誤展開を防止（専用サブフォルダを強制）
        string[] blockedExactDirs =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.GetTempPath()
        };

        foreach (string blocked in blockedExactDirs)
        {
            if (string.IsNullOrWhiteSpace(blocked)) continue;
            string normBlocked = Path.GetFullPath(blocked).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(full, normBlocked, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(isJapanese
                    ? $"このフォルダ直下にはインストールできません。専用サブフォルダ（例: {Path.Combine(normBlocked, AppName)}）を指定してください。"
                    : $"Cannot install directly into this shared folder. Please use a dedicated subfolder (e.g. {Path.Combine(normBlocked, AppName)}).");
            }
        }

        return full;
    }

    public static bool IsAppRunningInDirectory(string installDir)
    {
        string targetExe = Path.GetFullPath(Path.Combine(installDir, "FTPDX.exe"));

        // 1. プロセス一覧から同一パス実行中を検査
        try
        {
            foreach (var proc in Process.GetProcessesByName("FTPDX"))
            {
                try
                {
                    string? path = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(path) &&
                        string.Equals(Path.GetFullPath(path), targetExe, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch { }

        // 2. 管理者昇格等で MainModule を読めない場合も、既存 FTPDX.exe の排他ロック検査で確実に検出
        if (File.Exists(targetExe))
        {
            try
            {
                using var fs = new FileStream(targetExe, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
        }

        return false;
    }

    public static string NormalizeChosenInstallDir(string rawDir)
    {
        string trimmed = rawDir.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(trimmed)) return DefaultInstallDir;

        string full = Path.GetFullPath(trimmed);
        string leaf = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        // ユーザーが汎用フォルダ（例: D:\Apps や Desktop）を選んだ場合、安全のため \FTPDX を自動付与
        if (!leaf.Equals(AppName, StringComparison.OrdinalIgnoreCase))
        {
            full = Path.Combine(full, AppName);
        }
        return full;
    }

    /// <summary>
    /// FTPDX 本体をインストールし、ショートカット・自動起動・Windows アンインストール登録を行う。
    /// 戻り値として正規化済みのインストール先フォルダパスを返す。
    /// </summary>
    public static string Install(InstallOptions opt, Action<int, string> reportProgress)
    {
        string installDir = ValidateInstallDirectory(opt.InstallDirectory, opt.IsJapanese);

        if (IsAppRunningInDirectory(installDir))
        {
            throw new IOException(opt.IsJapanese
                ? "FTPDX が現在起動中です。FTPDX を終了してから再度インストールを実行してください。"
                : "FTPDX is currently running. Please close FTPDX before installing.");
        }

        reportProgress(10, opt.IsJapanese ? "インストールフォルダを準備中..." : "Preparing installation folder...");
        Directory.CreateDirectory(installDir);

        using Stream? payloadStream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResourceName);
        if (payloadStream == null)
        {
            throw new InvalidOperationException(opt.IsJapanese
                ? "インストーラー内にアプリ本体データが見つかりません。build.bat / build_installer.bat からビルドしてください。"
                : "Embedded application payload was not found. Please build using build.bat or build_installer.bat.");
        }

        long totalBytes = 0;
        var installedFiles = new List<string>();

        reportProgress(25, opt.IsJapanese ? "プログラムファイルを展開中..." : "Extracting application files...");
        using (var archive = new ZipArchive(payloadStream, ZipArchiveMode.Read))
        {
            var entries = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
            if (entries.Count > MaxPayloadEntries)
            {
                throw new InvalidDataException($"Payload archive exceeds maximum entry count ({MaxPayloadEntries}).");
            }
            int count = Math.Max(1, entries.Count);
            string fullRootWithSep = installDir.EndsWith(Path.DirectorySeparatorChar)
                ? installDir
                : installDir + Path.DirectorySeparatorChar;

            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                string relPath = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                string destPath = Path.GetFullPath(Path.Combine(installDir, relPath));

                // Zip Slip 防御
                if (!destPath.StartsWith(fullRootWithSep, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Unsafe archive entry blocked: {entry.FullName}");
                }

                string? destParent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destParent)) Directory.CreateDirectory(destParent);

                string tmpPath = $"{destPath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    entry.ExtractToFile(tmpPath, overwrite: true);
                    File.Move(tmpPath, destPath, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    throw;
                }

                totalBytes += Math.Max(0, entry.Length);
                if (totalBytes > MaxPayloadUncompressedBytes)
                {
                    throw new InvalidDataException($"Payload archive exceeds maximum uncompressed size ({MaxPayloadUncompressedBytes / (1024 * 1024)} MB).");
                }
                installedFiles.Add(relPath);
                int pct = 25 + (int)(45.0 * (i + 1) / count);
                reportProgress(pct, opt.IsJapanese ? $"展開中: {entry.FullName}" : $"Extracting: {entry.FullName}");
            }
        }

        string installedExe = Path.Combine(installDir, "FTPDX.exe");
        if (!File.Exists(installedExe))
        {
            throw new FileNotFoundException(opt.IsJapanese
                ? "展開後に FTPDX.exe が見つかりませんでした。"
                : "FTPDX.exe was not found after extraction.", installedExe);
        }

        // アンインストーラーとして自身を配置（Windowsの「アプリと機能」からいつでも削除可能）
        reportProgress(75, opt.IsJapanese ? "アンインストーラーを配置中..." : "Installing uninstaller...");
        string uninstallerPath = Path.Combine(installDir, "FTPDX_Uninstaller.exe");
        string? selfPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(selfPath) && File.Exists(selfPath))
        {
            if (!string.Equals(Path.GetFullPath(selfPath), Path.GetFullPath(uninstallerPath), StringComparison.OrdinalIgnoreCase))
            {
                string tmpUninst = $"{uninstallerPath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.Copy(selfPath, tmpUninst, overwrite: true);
                    File.Move(tmpUninst, uninstallerPath, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tmpUninst)) File.Delete(tmpUninst); } catch { }
                    throw;
                }
            }
            try { totalBytes += new FileInfo(uninstallerPath).Length; } catch { }
        }

        // インストール済みファイル一覧を記録（安全なアンインストール用）
        try
        {
            string manifestPath = Path.Combine(installDir, "install_manifest.txt");
            File.WriteAllLines(manifestPath, installedFiles, new UTF8Encoding(false));
        }
        catch { }

        // 既存ショートカット登録情報を引き継ぎ（アップグレード時にショートカット作成をOFFにしてもアンインストールで綺麗に掃除できるように）
        string trackedDesktopLnk = File.Exists(DesktopShortcutPath) ? DesktopShortcutPath : "";
        string trackedStartMenuDir = Directory.Exists(StartMenuFolderPath) ? StartMenuFolderPath : "";

        // デスクトップショートカット
        if (opt.CreateDesktopShortcut)
        {
            reportProgress(82, opt.IsJapanese ? "デスクトップショートカットを作成中..." : "Creating Desktop shortcut...");
            trackedDesktopLnk = DesktopShortcutPath;
            CreateShortcutSafeSta(
                shortcutPath: trackedDesktopLnk,
                targetPath: installedExe,
                arguments: "",
                workingDir: installDir,
                description: opt.IsJapanese ? "FTPDX - 軽量・高耐久 並列FTP/FTPSクライアント" : "FTPDX - Lightweight Resilient Parallel FTP/FTPS Client",
                iconPath: installedExe);
        }

        // スタートメニューショートカット
        if (opt.CreateStartMenuShortcut)
        {
            reportProgress(88, opt.IsJapanese ? "スタートメニューへ登録中..." : "Creating Start Menu shortcuts...");
            trackedStartMenuDir = StartMenuFolderPath;
            Directory.CreateDirectory(trackedStartMenuDir);

            CreateShortcutSafeSta(
                shortcutPath: Path.Combine(trackedStartMenuDir, $"{AppName}.lnk"),
                targetPath: installedExe,
                arguments: "",
                workingDir: installDir,
                description: opt.IsJapanese ? "FTPDX - 軽量・高耐久 並列FTP/FTPSクライアント" : "FTPDX - Lightweight Resilient Parallel FTP/FTPS Client",
                iconPath: installedExe);

            if (File.Exists(uninstallerPath))
            {
                // 言語切替再インストール時に日英2つのアンインストールショートカットが重複しないよう整理
                TryDeleteFile(Path.Combine(trackedStartMenuDir, "FTPDX アンインストール.lnk"));
                TryDeleteFile(Path.Combine(trackedStartMenuDir, "Uninstall FTPDX.lnk"));

                string uninstallLnkName = opt.IsJapanese ? "FTPDX アンインストール.lnk" : "Uninstall FTPDX.lnk";
                CreateShortcutSafeSta(
                    shortcutPath: Path.Combine(trackedStartMenuDir, uninstallLnkName),
                    targetPath: uninstallerPath,
                    arguments: "--uninstall",
                    workingDir: Path.GetTempPath(),
                    description: opt.IsJapanese ? "FTPDX をアンインストールします" : "Uninstall FTPDX",
                    iconPath: uninstallerPath);
            }
        }

        // Windows 起動時の自動起動設定
        reportProgress(93, opt.IsJapanese ? "Windows 自動起動設定を反映中..." : "Configuring Windows startup...");
        SetWindowsStartup(opt.RunAtWindowsStartup, installedExe);

        // Windows「設定 → アプリ → インストールされているアプリ」へ登録
        reportProgress(97, opt.IsJapanese ? "Windows アプリ一覧へ登録中..." : "Registering in Windows Apps & Features...");
        RegisterUninstallEntry(installDir, installedExe, uninstallerPath, totalBytes, trackedDesktopLnk, trackedStartMenuDir);

        reportProgress(100, opt.IsJapanese ? "インストールが完了しました。" : "Installation completed.");
        return installDir;
    }

    /// <summary>
    /// FTPDX を安全にアンインストールする（ユーザーが置いた無関係なファイルは絶対に削除しない）。
    /// 自身の遅延削除が必要な場合は呼び出し元へ通知し、完了ダイアログ終了直前に実行する。
    /// </summary>
    public static UninstallOutcome Uninstall(string installDir, bool removeUserData, bool isJapanese, Action<string> statusCallback)
    {
        string fullInstallDir = Path.GetFullPath(installDir);

        if (IsAppRunningInDirectory(fullInstallDir))
        {
            throw new IOException(isJapanese
                ? "FTPDX が現在起動中です。FTPDX を終了してからアンインストールを再実行してください。"
                : "FTPDX is currently running. Please close FTPDX before uninstalling.");
        }

        string trackedDesktopLnk = DesktopShortcutPath;
        string trackedStartMenuDir = StartMenuFolderPath;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath, writable: false);
            if (key?.GetValue("FTPDX_DesktopShortcut") is string dl && !string.IsNullOrWhiteSpace(dl))
                trackedDesktopLnk = dl;
            if (key?.GetValue("FTPDX_StartMenuDir") is string sm && !string.IsNullOrWhiteSpace(sm))
                trackedStartMenuDir = sm;
        }
        catch { }

        statusCallback(isJapanese ? "自動起動とショートカットを削除中..." : "Removing startup entry and shortcuts...");
        SetWindowsStartup(false, "");

        TryDeleteFile(trackedDesktopLnk);
        TryDeleteFile(DesktopShortcutPath);

        if (Directory.Exists(trackedStartMenuDir))
        {
            TryDeleteFile(Path.Combine(trackedStartMenuDir, $"{AppName}.lnk"));
            TryDeleteFile(Path.Combine(trackedStartMenuDir, "FTPDX アンインストール.lnk"));
            TryDeleteFile(Path.Combine(trackedStartMenuDir, "Uninstall FTPDX.lnk"));
            TryDeleteEmptyDirectory(trackedStartMenuDir);
        }

        statusCallback(isJapanese ? "プログラムファイルを削除中..." : "Removing application files...");
        var filesToDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FTPDX.exe",
            "README.txt",
            "README.en.txt",
            "LICENSE",
            "install_manifest.txt",
            Path.Combine("lang", "ja.json"),
            Path.Combine("lang", "en.json"),
            Path.Combine("lang", "README.txt")
        };

        string manifestPath = Path.Combine(fullInstallDir, "install_manifest.txt");
        if (File.Exists(manifestPath))
        {
            try
            {
                foreach (string line in File.ReadAllLines(manifestPath, Encoding.UTF8))
                {
                    if (!string.IsNullOrWhiteSpace(line))
                        filesToDelete.Add(line.Trim());
                }
            }
            catch { }
        }

        string fullRootWithSep = fullInstallDir.EndsWith(Path.DirectorySeparatorChar)
            ? fullInstallDir
            : fullInstallDir + Path.DirectorySeparatorChar;

        foreach (string rel in filesToDelete)
        {
            try
            {
                string fullFile = Path.GetFullPath(Path.Combine(fullInstallDir, rel));
                if (fullFile.StartsWith(fullRootWithSep, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(fullFile);
                }
            }
            catch { }
        }

        TryDeleteEmptyDirectory(Path.Combine(fullInstallDir, "lang"));

        // ユーザーが明示的にチェックした場合のみ %AppData%\FTPDX を削除（リパースポイントすり替え時はリンク先を保護）
        if (removeUserData && Directory.Exists(UserDataDir))
        {
            statusCallback(isJapanese ? "ユーザー設定・ブックマークを削除中..." : "Removing user settings and bookmarks...");
            try
            {
                var attrs = File.GetAttributes(UserDataDir);
                bool isReparse = (attrs & FileAttributes.ReparsePoint) != 0;
                Directory.Delete(UserDataDir, recursive: !isReparse);
            }
            catch { }
        }

        // Windows アプリ一覧の登録を削除
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, throwOnMissingSubKey: false);
        }
        catch { }

        string uninstallerExe = Path.Combine(fullInstallDir, "FTPDX_Uninstaller.exe");
        string? selfPath = Environment.ProcessPath;
        bool runningFromInstalledUninstaller = !string.IsNullOrWhiteSpace(selfPath) &&
            string.Equals(Path.GetFullPath(selfPath), Path.GetFullPath(uninstallerExe), StringComparison.OrdinalIgnoreCase);

        if (!runningFromInstalledUninstaller)
        {
            TryDeleteFile(uninstallerExe);
            TryDeleteEmptyDirectory(fullInstallDir);
            return new UninstallOutcome(false, uninstallerExe, fullInstallDir);
        }

        return new UninstallOutcome(true, uninstallerExe, fullInstallDir);
    }

    /// <summary>
    /// プロセス終了直前に呼び出し、環境変数経由の固定 PowerShell スクリプトで自身と空フォルダを安全削除する。
    /// ・一時 .cmd ファイルを生成しない（%TEMP% TOCTOU 根絶）
    /// ・パス文字列をコマンドラインへ結合しない（&amp; | ^ ! ) 等のコマンドインジェクション完全防止）
    /// ・空フォルダのみ削除（他ファイルは絶対に削除しない）
    /// </summary>
    public static void ScheduleSelfCleanupAfterExit(string uninstallerExe, string installDir)
    {
        try
        {
            string tempDir = Path.GetTempPath();
            string psExe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe");
            if (!File.Exists(psExe)) psExe = "powershell.exe";

            const string fixedCleanupScript =
                "$e=$env:FTPDX_CLEANUP_EXE; $d=$env:FTPDX_CLEANUP_DIR; " +
                "for($i=0; $i -lt 20; $i++){ " +
                "  if($e -and (Test-Path -LiteralPath $e)){ Remove-Item -LiteralPath $e -Force -ErrorAction SilentlyContinue } " +
                "  if(-not $e -or -not (Test-Path -LiteralPath $e)){ break } " +
                "  Start-Sleep -Milliseconds 500 " +
                "} " +
                "if($d -and (Test-Path -LiteralPath $d)){ " +
                "  $items = Get-ChildItem -LiteralPath $d -Force -ErrorAction SilentlyContinue; " +
                "  if(-not $items){ Remove-Item -LiteralPath $d -Force -ErrorAction SilentlyContinue } " +
                "}";

            var psi = new ProcessStartInfo
            {
                FileName = psExe,
                WorkingDirectory = tempDir,
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-WindowStyle");
            psi.ArgumentList.Add("Hidden");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(fixedCleanupScript);
            psi.Environment["FTPDX_CLEANUP_EXE"] = Path.GetFullPath(uninstallerExe);
            psi.Environment["FTPDX_CLEANUP_DIR"] = Path.GetFullPath(installDir);

            Process.Start(psi);
        }
        catch { }
    }

    private static void SetWindowsStartup(bool enabled, string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key == null) return;
            if (enabled && !string.IsNullOrWhiteSpace(exePath))
            {
                key.SetValue(AppName, $"\"{exePath}\"", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(AppName, throwOnMissingValue: false);
            }
        }
        catch { }
    }

    private static void RegisterUninstallEntry(
        string installDir,
        string installedExe,
        string uninstallerPath,
        long totalBytes,
        string desktopLnk,
        string startMenuDir)
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKeyPath, writable: true);
        if (key == null) return;

        int estimatedKb = (int)Math.Max(1, totalBytes / 1024);
        key.SetValue("DisplayName", AppName, RegistryValueKind.String);
        key.SetValue("DisplayVersion", AppVersion, RegistryValueKind.String);
        key.SetValue("Publisher", Publisher, RegistryValueKind.String);
        key.SetValue("URLInfoAbout", RepoUrl, RegistryValueKind.String);
        key.SetValue("InstallLocation", installDir, RegistryValueKind.String);
        key.SetValue("DisplayIcon", $"{installedExe},0", RegistryValueKind.String);
        key.SetValue("UninstallString", $"\"{uninstallerPath}\" --uninstall", RegistryValueKind.String);
        key.SetValue("QuietUninstallString", $"\"{uninstallerPath}\" --uninstall --quiet", RegistryValueKind.String);
        key.SetValue("EstimatedSize", estimatedKb, RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("FTPDX_DesktopShortcut", desktopLnk, RegistryValueKind.String);
        key.SetValue("FTPDX_StartMenuDir", startMenuDir, RegistryValueKind.String);
    }

    /// <summary>
    /// WScript.Shell COM オブジェクトを確実に STA スレッド上で実行し、追加依存なしで .lnk を作成する。
    /// </summary>
    private static void CreateShortcutSafeSta(
        string shortcutPath,
        string targetPath,
        string arguments,
        string workingDir,
        string description,
        string iconPath)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            CreateShortcutCore(shortcutPath, targetPath, arguments, workingDir, description, iconPath);
            return;
        }

        Exception? captured = null;
        var staThread = new Thread(() =>
        {
            try
            {
                CreateShortcutCore(shortcutPath, targetPath, arguments, workingDir, description, iconPath);
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        })
        {
            IsBackground = true
        };
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        if (captured != null)
        {
            throw new IOException($"Failed to create shortcut '{shortcutPath}': {captured.Message}", captured);
        }
    }

    private static void CreateShortcutCore(
        string shortcutPath,
        string targetPath,
        string arguments,
        string workingDir,
        string description,
        string iconPath)
    {
        string? dir = Path.GetDirectoryName(shortcutPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null)
        {
            throw new InvalidOperationException("WScript.Shell is unavailable on this Windows system.");
        }

        object? shell = Activator.CreateInstance(shellType);
        if (shell == null) return;

        try
        {
            object? shortcut = shellType.InvokeMember(
                "CreateShortcut",
                BindingFlags.InvokeMethod,
                null,
                shell,
                new object[] { shortcutPath });

            if (shortcut == null) return;
            try
            {
                Type scType = shortcut.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath });
                scType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { arguments });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDir });
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
                scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { $"{iconPath},0" });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            }
            finally
            {
                Marshal.FinalReleaseComObject(shortcut);
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static void TryDeleteEmptyDirectory(string dirPath)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(dirPath) &&
                Directory.Exists(dirPath) &&
                !Directory.EnumerateFileSystemEntries(dirPath).Any())
            {
                Directory.Delete(dirPath, recursive: false);
            }
        }
        catch { }
    }
}
