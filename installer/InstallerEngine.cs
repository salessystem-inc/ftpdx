using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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

public record RecoveryJournalCheckResult(
    bool HasUnresolvedOrUnreadableJournal,
    int PendingCount,
    List<string> AffectedHosts,
    string WarningMessage);

public record UninstallOutcome(
    bool NeedsDeferredSelfCleanup,
    string UninstallerExePath,
    string InstallDirectory,
    bool PreservedRecoveryJournal = false,
    string PreservedRecoveryInfo = "",
    string DeferredCleanupWarning = "");

internal sealed class DeferredCleanupArtifactMeta
{
    public int SchemaVersion { get; set; } = 1;
    public string TargetInstallDir { get; set; } = "";
    public string StagedExeName { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string CreatedAtUtc { get; set; } = "";
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InstallTransactionState
{
    Preparing = 0,
    Installing = 1,
    Committed = 2,
    Registering = 3,
    CleanupPending = 4,
    Completed = 5,
    RollbackFailed = 6
}

public sealed class BackedUpFileMeta
{
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
}

public sealed class InstallTransactionRecord
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string TransactionId { get; set; } = "";
    public bool IsLegacyMigrated { get; set; }
    public InstallTransactionState State { get; set; } = InstallTransactionState.Preparing;
    public string TargetInstallDir { get; set; } = "";
    public string StartedAtUtc { get; set; } = "";
    public string Version { get; set; } = "";
    public string StageDir { get; set; } = "";
    public string RollbackDir { get; set; } = "";
    public bool InstallDirExistedBefore { get; set; }
    public bool CreateDesktopShortcut { get; set; } = true;
    public bool CreateStartMenuShortcut { get; set; } = true;
    public bool RunAtWindowsStartup { get; set; }
    public bool IsJapanese { get; set; } = true;
    public long TotalBytes { get; set; }
    public List<string> AllowedInstalledRelativePaths { get; set; } = new();
    public List<string> BackedUpRelativePaths { get; set; } = new();
    public Dictionary<string, BackedUpFileMeta> BackedUpFileMetadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> NewlyCreatedRelativePaths { get; set; } = new();
    public List<string> NewlyCreatedRelativeDirs { get; set; } = new();
}

public interface IWindowsIntegrationService
{
    string DesktopShortcutPath { get; }
    string StartMenuFolderPath { get; }
    string? GetStartupCommand();
    void SetStartupCommand(string? command);
    string? GetUninstallRegistryString(string valueName);
    void RegisterUninstallEntry(
        string installDir,
        string installedExe,
        string uninstallerPath,
        long totalBytes,
        string desktopLnk,
        string startMenuDir);
    void DeleteUninstallEntry();
    void CreateShortcut(
        string shortcutPath,
        string targetPath,
        string arguments,
        string workingDir,
        string description,
        string iconPath);
    bool IsAnyFtpdxProcessRunning();
    bool IsAppRunningInDirectory(string installDir);
}

internal sealed class RealWindowsIntegrationService : IWindowsIntegrationService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\FTPDX";

    public string StartMenuFolderPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
        InstallerEngine.AppName);

    public string DesktopShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        $"{InstallerEngine.AppName}.lnk");

    public string? GetStartupCommand()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(InstallerEngine.AppName) as string;
        }
        catch
        {
            return null;
        }
    }

    public void SetStartupCommand(string? command)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key == null) return;
            if (!string.IsNullOrWhiteSpace(command))
            {
                key.SetValue(InstallerEngine.AppName, command, RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(InstallerEngine.AppName, throwOnMissingValue: false);
            }
        }
        catch { }
    }

    public string? GetUninstallRegistryString(string valueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath, writable: false);
            return key?.GetValue(valueName) as string;
        }
        catch
        {
            return null;
        }
    }

    public void RegisterUninstallEntry(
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
        key.SetValue("DisplayName", InstallerEngine.AppName, RegistryValueKind.String);
        key.SetValue("DisplayVersion", InstallerEngine.AppVersion, RegistryValueKind.String);
        key.SetValue("Publisher", InstallerEngine.Publisher, RegistryValueKind.String);
        key.SetValue("URLInfoAbout", InstallerEngine.WebsiteUrl, RegistryValueKind.String);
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

    public void DeleteUninstallEntry()
    {
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, throwOnMissingSubKey: false);
    }

    public void CreateShortcut(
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

    public bool IsAnyFtpdxProcessRunning()
    {
        try
        {
            var procs = Process.GetProcessesByName("FTPDX");
            try
            {
                return procs.Length > 0;
            }
            finally
            {
                foreach (var p in procs)
                {
                    try { p.Dispose(); } catch { }
                }
            }
        }
        catch
        {
            return false;
        }
    }

    public bool IsAppRunningInDirectory(string installDir)
    {
        string targetExe = Path.GetFullPath(Path.Combine(installDir, "FTPDX.exe"));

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
}

public static class InstallerEngine
{
    private static readonly IWindowsIntegrationService DefaultWindowsIntegration = new RealWindowsIntegrationService();
    internal static IWindowsIntegrationService? WindowsIntegrationOverride { get; set; }
    private static IWindowsIntegrationService WinIntegration => WindowsIntegrationOverride ?? DefaultWindowsIntegration;

    private const string SetupProcessMutexName = @"Local\FTPDX.Setup.Lock";

    private static T ExecuteWithSetupLock<T>(bool isJapanese, Func<T> action)
    {
        using var mutex = new Mutex(false, SetupProcessMutexName);
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(2));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            if (!acquired)
            {
                throw new IOException(isJapanese
                    ? "別の FTPDX セットアップまたはアンインストーラーが現在実行中です。終了してから再度実行してください。"
                    : "Another FTPDX Setup or Uninstaller instance is already running. Please wait for it to finish and try again.");
            }
            return action();
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }
    public const string AppName = "FTPDX";
    public const string AppVersion = "2.6.20";
    private const int MaxPayloadEntries = 500;
    private const long MaxPayloadUncompressedBytes = 500L * 1024 * 1024; // 500MB
    public const string Publisher = "salessystem-inc";
    public const string WebsiteUrl = "https://ftpdx.jp/";
    public const string RepoUrl = "https://github.com/salessystem-inc/ftpdx";
    public const string PayloadResourceName = "FTPDX.Setup.payload.zip";

    public static string DefaultInstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs",
        AppName);

    internal static string? UserDataDirOverride { get; set; }
    internal static string? QuarantineRootOverride { get; set; }

    public static string UserDataDir => string.IsNullOrWhiteSpace(UserDataDirOverride)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppName)
        : UserDataDirOverride!;

    private const string SharedRecoveryJournalMutexName = @"Local\FTPDX.RecoveryJournal.Lock";
    private const string SharedDownloadOwnershipMutexName = @"Local\FTPDX.DownloadOwnership.Lock";

    private static T ExecuteWithRecoveryJournalLock<T>(Func<T> action)
    {
        string mutexName = string.IsNullOrWhiteSpace(UserDataDirOverride)
            ? SharedRecoveryJournalMutexName
            : $"Local\\FTPDX.RecoveryJournal.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(UserDataDirOverride!))).ToLowerInvariant()[..12]}";

        using var mutex = new Mutex(false, mutexName);
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(10));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            if (!acquired)
            {
                throw new TimeoutException("復旧ジャーナルの排他ロックを10秒以内に取得できませんでした。実行中の FTPDX を終了してから再試行してください。");
            }
            return action();
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    private static bool IsRecoveryJournalProtectedFileName(string fileName)
    {
        return fileName.Equals("recovery_journal.json", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("recovery_journal.json.bak", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("recovery_journal.gen", StringComparison.OrdinalIgnoreCase) ||
               fileName.StartsWith("recovery_journal.json.corrupt.", StringComparison.OrdinalIgnoreCase);
    }

    private static T ExecuteWithDownloadOwnershipLock<T>(Func<T> action)
    {
        string mutexName = string.IsNullOrWhiteSpace(UserDataDirOverride)
            ? SharedDownloadOwnershipMutexName
            : $"Local\\FTPDX.DownloadOwnership.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(UserDataDirOverride!))).ToLowerInvariant()[..12]}";

        using var mutex = new Mutex(false, mutexName);
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(10));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            if (!acquired)
            {
                throw new TimeoutException("ダウンロード所有権マップの排他ロックを10秒以内に取得できませんでした。実行中の FTPDX を終了してから再試行してください。");
            }
            return action();
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    private static bool IsDownloadOwnershipProtectedFileName(string fileName)
    {
        return fileName.Equals("download_path_map.json", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("download_path_map.wal", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals("download_path_map.gen", StringComparison.OrdinalIgnoreCase) ||
               fileName.StartsWith("download_path_map.", StringComparison.OrdinalIgnoreCase) ||
               fileName.StartsWith("._ftpdx_map_", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsProtectedSafetyDataFileName(string fileName)
    {
        return IsRecoveryJournalProtectedFileName(fileName) ||
               IsDownloadOwnershipProtectedFileName(fileName);
    }

    private static bool HasAnyProtectedSafetyDataFiles(string dir)
    {
        if (!Directory.Exists(dir)) return false;
        return Directory.EnumerateFiles(dir).Any(f => IsProtectedSafetyDataFileName(Path.GetFileName(f)));
    }

    /// <summary>
    /// P1-02 / P1-03: 復旧ジャーナルの共通排他ロック下で厳格検証を行う。
    /// ・SchemaVersion / Generation / EntriesSha256(非空64桁Hex + 空配列時の実ハッシュ一致) / 世代サイドカー逆行をすべて検証
    /// ・未解決エントリ、破損、ハッシュ不一致、世代不整合のいずれかがあれば必ず保護対象として報告する
    /// </summary>
    public static RecoveryJournalCheckResult CheckPendingRecoveryJournal(bool isJapanese)
    {
        return ExecuteWithRecoveryJournalLock(() => CheckPendingRecoveryJournalUnlocked(isJapanese));
    }

    private static RecoveryJournalCheckResult CheckPendingRecoveryJournalUnlocked(bool isJapanese)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string dir = UserDataDir;
            if (!Directory.Exists(dir))
            {
                return new RecoveryJournalCheckResult(false, 0, new List<string>(), "");
            }

            string jPath = Path.Combine(dir, "recovery_journal.json");
            string bakPath = jPath + ".bak";
            string genPath = Path.Combine(dir, "recovery_journal.gen");
            bool hasCorrupt = Directory.EnumerateFiles(dir, "recovery_journal.json.corrupt.*").Any();

            bool primaryExists = File.Exists(jPath);
            bool hasSidecar = File.Exists(genPath);
            long? sidecarGen = null;

            if (hasSidecar)
            {
                string rawGen = File.ReadAllText(genPath, Encoding.UTF8).Trim();
                if (!long.TryParse(rawGen, out long parsedGen) || parsedGen < 1)
                {
                    string warn = isJapanese
                        ? "復旧ジャーナル世代ファイル(recovery_journal.gen)が破損しているため、すべての復旧ジャーナルファイルを自動保護します。"
                        : "Recovery journal generation sidecar (recovery_journal.gen) is corrupt; all recovery journal files will be preserved.";
                    return new RecoveryJournalCheckResult(true, 1, new List<string>(), warn);
                }
                sidecarGen = parsedGen;
            }

            if (!primaryExists)
            {
                if (File.Exists(bakPath) || hasSidecar || hasCorrupt)
                {
                    string warn = isJapanese
                        ? "復旧ジャーナルの関連ファイル(.bak/.gen/.corrupt)が検出されたため、データ保護のため削除対象から除外します。"
                        : "Recovery journal artifacts (.bak/.gen/.corrupt) were detected and will be preserved for safety.";
                    return new RecoveryJournalCheckResult(true, 1, new List<string>(), warn);
                }
                return new RecoveryJournalCheckResult(false, 0, new List<string>(), "");
            }

            string json = File.ReadAllText(jPath, Encoding.UTF8);
            using var doc = JsonDocument.Parse(json);
            JsonElement entriesElem;

            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                if (sidecarGen.HasValue)
                {
                    string warn = isJapanese
                        ? "最新世代記録が存在する環境で旧形式ジャーナルが検出されたため保護します。"
                        : "Legacy journal array detected alongside a newer generation sidecar; preserving for safety.";
                    return new RecoveryJournalCheckResult(true, 1, new List<string>(), warn);
                }
                entriesElem = doc.RootElement;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (!doc.RootElement.TryGetProperty("SchemaVersion", out var verProp) ||
                    verProp.ValueKind != JsonValueKind.Number ||
                    (verProp.GetInt32() != 2 && verProp.GetInt32() != 3) ||
                    !doc.RootElement.TryGetProperty("Generation", out var genProp) ||
                    genProp.ValueKind != JsonValueKind.Number ||
                    genProp.GetInt64() < 1 ||
                    !doc.RootElement.TryGetProperty("EntriesSha256", out var hashProp) ||
                    hashProp.ValueKind != JsonValueKind.String ||
                    !doc.RootElement.TryGetProperty("Entries", out var ep) ||
                    ep.ValueKind != JsonValueKind.Array)
                {
                    string warn = isJapanese
                        ? "復旧ジャーナル(recovery_journal.json)のスキーマまたは必須項目が不正なため自動保護します。"
                        : "Recovery journal schema/fields are invalid; preserving all recovery journal files for safety.";
                    return new RecoveryJournalCheckResult(true, 1, new List<string>(), warn);
                }

                long docGen = genProp.GetInt64();
                if (sidecarGen.HasValue && docGen < sidecarGen.Value)
                {
                    string warn = isJapanese
                        ? $"復旧ジャーナルの世代番号({docGen})が最新世代({sidecarGen.Value})より古いため、不整合保護のため削除対象から除外します。"
                        : $"Recovery journal generation ({docGen}) is older than sidecar ({sidecarGen.Value}); preserving for safety.";
                    return new RecoveryJournalCheckResult(true, 1, new List<string>(), warn);
                }

                string storedHash = hashProp.GetString() ?? "";
                if (storedHash.Length != 64 || !storedHash.All(c => Uri.IsHexDigit(c)))
                {
                    string warn = isJapanese
                        ? "復旧ジャーナルの完全性ハッシュ(EntriesSha256)が不正なため削除対象から除外して保護します。"
                        : "Recovery journal EntriesSha256 is invalid; preserving for safety.";
                    return new RecoveryJournalCheckResult(true, 1, new List<string>(), warn);
                }

                if (ep.GetArrayLength() == 0)
                {
                    string emptyArrayHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("[]"))).ToLowerInvariant();
                    if (!string.Equals(storedHash, emptyArrayHash, StringComparison.OrdinalIgnoreCase))
                    {
                        string warn = isJapanese
                            ? "空の復旧ジャーナルでハッシュ不一致（破損または改ざん）を検知したため、バックアップ世代を含め自動保護します。"
                            : "Empty recovery journal failed SHA-256 verification; preserving journal and backup generations for safety.";
                        return new RecoveryJournalCheckResult(true, 1, new List<string>(), warn);
                    }
                }

                entriesElem = ep;
            }
            else
            {
                string warn = isJapanese
                    ? "復旧ジャーナル(recovery_journal.json)の形式を確認できないため削除対象から除外して保護します。"
                    : "Recovery journal (recovery_journal.json) could not be validated and will be preserved for safety.";
                return new RecoveryJournalCheckResult(true, 1, new List<string>(), warn);
            }

            int pending = 0;
            foreach (var elem in entriesElem.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object)
                {
                    string warn = isJapanese
                        ? "復旧ジャーナル内に破損エントリを検知したため保護します。"
                        : "Corrupt entry detected inside recovery journal; preserving for safety.";
                    return new RecoveryJournalCheckResult(true, 1, hosts.ToList(), warn);
                }
                if (elem.TryGetProperty("State", out var stProp) &&
                    stProp.ValueKind == JsonValueKind.String &&
                    string.Equals(stProp.GetString(), "PathOperationLock", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                pending++;
                if (elem.TryGetProperty("Host", out var hp) && hp.ValueKind == JsonValueKind.String)
                {
                    string? h = hp.GetString();
                    if (!string.IsNullOrWhiteSpace(h)) hosts.Add(h);
                }
            }

            if (pending > 0 || hasCorrupt)
            {
                string hostSummary = hosts.Count > 0 ? string.Join(", ", hosts.Take(5)) : (isJapanese ? "(不明)" : "(unknown)");
                string warn = isJapanese
                    ? $"未解決のサーバー復旧ジャーナルが {pending} 件あります（対象: {hostSummary}）。データ消失を防ぐため、ユーザーデータ削除を選択しても復旧ジャーナルファイルは自動保護されます。"
                    : $"{pending} unresolved server recovery journal entries exist (hosts: {hostSummary}). Recovery journal files are automatically preserved even if user data deletion is checked.";
                return new RecoveryJournalCheckResult(true, Math.Max(pending, 1), hosts.ToList(), warn);
            }

            return new RecoveryJournalCheckResult(false, 0, new List<string>(), "");
        }
        catch (Exception ex)
        {
            string warn = isJapanese
                ? $"復旧ジャーナルの読み取りに失敗したため安全のため削除せず保護します: {ex.Message}"
                : $"Could not read recovery journal; preserving it for safety: {ex.Message}";
            return new RecoveryJournalCheckResult(true, 1, new List<string>(), warn);
        }
    }

    /// <summary>
    /// P0-01 / P2-09: 初回 ._ftpdx_tx.json 書込中断の孤立一時ファイルかを厳密に検証する。
    /// ・0バイト・空白のみ・単一キーワード含有のみの不完全ファイルは安全側で拒否（無関係ファイルの誤削除を防止）
    /// ・完全な JSON として InstallTransactionRecord にパースでき、SchemaVersion・TransactionId・State・TargetInstallDir が
    ///   対象フォルダと一致する場合のみ FTPDX 自身の孤立一時ファイルとして認定する。
    /// </summary>
    public static bool IsVerifiedOrphanedTxTempFile(string installDir, string filePath, bool isJapanese)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(installDir) || string.IsNullOrWhiteSpace(filePath)) return false;

            string leaf = Path.GetFileName(filePath);
            const string prefix = "._ftpdx_tx.json.";
            const string suffix = ".tmp";
            if (!leaf.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !leaf.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            string mid = leaf[prefix.Length..^suffix.Length];
            if (mid.Length != 32 || !mid.All(c => Uri.IsHexDigit(c))) return false;

            ValidateNoReparsePointInHierarchy(installDir, filePath, isJapanese);
            var fi = new FileInfo(filePath);
            if (!fi.Exists || fi.Length == 0 || fi.Length > 128 * 1024) return false;

            string content = File.ReadAllText(filePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(content)) return false;

            var parsed = JsonSerializer.Deserialize<InstallTransactionRecord>(
                content,
                new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } });
            if (parsed == null) return false;

            if (parsed.SchemaVersion != 1 && parsed.SchemaVersion != InstallTransactionRecord.CurrentSchemaVersion)
                return false;
            if (string.IsNullOrWhiteSpace(parsed.TransactionId) || !parsed.TransactionId.All(char.IsLetterOrDigit))
                return false;
            if (!Enum.IsDefined(typeof(InstallTransactionState), parsed.State))
                return false;

            string fullInstall = Path.GetFullPath(installDir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normTarget = string.IsNullOrWhiteSpace(parsed.TargetInstallDir)
                ? ""
                : Path.GetFullPath(parsed.TargetInstallDir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(normTarget, fullInstall, StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool MatchesDeferredCleanupExeName(string filePath)
    {
        string leaf = Path.GetFileName(filePath);
        const string prefix = "._ftpdx_del_";
        const string suffix = ".exe";
        if (!leaf.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !leaf.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        string mid = leaf[prefix.Length..^suffix.Length];
        return mid.Length == 32 && mid.All(c => Uri.IsHexDigit(c));
    }

    internal static bool MatchesDeferredCleanupMetaName(string filePath)
    {
        string leaf = Path.GetFileName(filePath);
        const string prefix = "._ftpdx_del_";
        const string suffix = ".json";
        if (!leaf.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !leaf.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        string mid = leaf[prefix.Length..^suffix.Length];
        return mid.Length == 32 && mid.All(c => Uri.IsHexDigit(c));
    }

    internal static bool MatchesDeferredCleanupMetaTempName(string filePath)
    {
        // P2-06: メタデータ書込途中で強制終了した際に残る ._ftpdx_del_<32hex>.json.<32hex>.tmp を識別
        string leaf = Path.GetFileName(filePath);
        const string prefix = "._ftpdx_del_";
        const string midSep = ".json.";
        const string suffix = ".tmp";
        if (!leaf.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !leaf.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        string body = leaf[prefix.Length..^suffix.Length];
        int sepIdx = body.IndexOf(midSep, StringComparison.OrdinalIgnoreCase);
        if (sepIdx != 32) return false;
        string id1 = body[..32];
        string id2 = body[(32 + midSep.Length)..];
        return id1.All(c => Uri.IsHexDigit(c)) && id2.Length == 32 && id2.All(c => Uri.IsHexDigit(c));
    }

    /// <summary>
    /// P2-04 / P2-06: 退避済み遅延削除ファイル (._ftpdx_del_&lt;32hex&gt;.exe / .json) および
    /// メタデータ確定後・移動前クラッシュで残留した FTPDX_Uninstaller.exe を、
    /// メタデータ JSON の TargetInstallDir・StagedExeName・SHA-256 で厳格検証する。
    /// </summary>
    internal static bool IsVerifiedDeferredCleanupArtifact(string installDir, string filePath, bool isJapanese)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(installDir) || string.IsNullOrWhiteSpace(filePath)) return false;
            string fullInstall = Path.GetFullPath(installDir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullPath = Path.GetFullPath(filePath);
            string? parent = Path.GetDirectoryName(fullPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(parent, fullInstall, StringComparison.OrdinalIgnoreCase)) return false;

            ValidateNoReparsePointInHierarchy(fullInstall, fullPath, isJapanese);

            string leaf = Path.GetFileName(fullPath);

            // P2-06: メタデータ確定直後・EXE 移動前に強制終了した場合、固定名 FTPDX_Uninstaller.exe が
            // 検証済み ._ftpdx_del_<32hex>.json と一致する SHA-256 で残るため、暗号学的ハッシュ一致で認定する
            if (leaf.Equals("FTPDX_Uninstaller.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (!File.Exists(fullPath)) return false;
                string actualUninstSha = ComputeFileSha256(fullPath);
                foreach (string metaFile in Directory.GetFiles(fullInstall, "._ftpdx_del_*.json"))
                {
                    if (!MatchesDeferredCleanupMetaName(metaFile)) continue;
                    ValidateNoReparsePointInHierarchy(fullInstall, metaFile, isJapanese);
                    var m = JsonSerializer.Deserialize<DeferredCleanupArtifactMeta>(File.ReadAllText(metaFile, Encoding.UTF8));
                    if (m == null || m.SchemaVersion != 1) continue;
                    string normT = string.IsNullOrWhiteSpace(m.TargetInstallDir)
                        ? ""
                        : Path.GetFullPath(m.TargetInstallDir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (string.Equals(normT, fullInstall, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(m.Sha256) &&
                        m.Sha256.Length == 64 &&
                        string.Equals(m.Sha256, actualUninstSha, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                return false;
            }

            bool isExe = MatchesDeferredCleanupExeName(filePath);
            bool isMeta = MatchesDeferredCleanupMetaName(filePath);
            if (!isExe && !isMeta) return false;

            string baseName = Path.GetFileNameWithoutExtension(fullPath);
            string exePath = Path.Combine(fullInstall, baseName + ".exe");
            string metaPath = Path.Combine(fullInstall, baseName + ".json");
            if (!File.Exists(metaPath)) return false;

            ValidateNoReparsePointInHierarchy(fullInstall, metaPath, isJapanese);
            var meta = JsonSerializer.Deserialize<DeferredCleanupArtifactMeta>(File.ReadAllText(metaPath, Encoding.UTF8));
            if (meta == null || meta.SchemaVersion != 1) return false;

            string normTarget = string.IsNullOrWhiteSpace(meta.TargetInstallDir)
                ? ""
                : Path.GetFullPath(meta.TargetInstallDir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(normTarget, fullInstall, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(meta.StagedExeName, baseName + ".exe", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.IsNullOrWhiteSpace(meta.Sha256) || meta.Sha256.Length != 64) return false;

            if (File.Exists(exePath))
            {
                ValidateNoReparsePointInHierarchy(fullInstall, exePath, isJapanese);
                string actualSha = ComputeFileSha256(exePath);
                if (!string.Equals(actualSha, meta.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
            }
            else if (isExe)
            {
                return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// P2-04: 実行中アンインストーラーを一意退避名 (._ftpdx_del_&lt;32hex&gt;.exe) へ改名し、
    /// SHA-256 署名付き所有メタデータ (._ftpdx_del_&lt;32hex&gt;.json) を同時に作成する。
    /// 退避に失敗した場合は絶対に固定名 FTPDX_Uninstaller.exe を返さず false を返す。
    /// </summary>
    /// <summary>
    /// P2-06: 退避メタデータ(._ftpdx_del_&lt;32hex&gt;.json)を先にアトミック永続保存してから EXE を移動する。
    /// ・移動前に強制終了した場合：孤立 .json のみ残るため検証済みとして自動清掃可能
    /// ・移動後に強制終了した場合：.json と .exe の両方が SHA-256 一致で残るため検証済みとして自動清掃可能
    /// ・移動に失敗した場合：先に作成した .json を削除して false を返し、固定パスへの遅延削除は一切行わない
    /// </summary>
    internal static Action<string>? UninstallStepHookForTest { get; set; }
    internal static Action<string>? CleanupStepHookForTest { get; set; }
    internal static string? ProcessPathOverrideForTest { get; set; }

    /// <summary>
    /// P2-07: アンインストール時にインストール記録(install_manifest.txt)やWindows登録を削除する「前」に、
    /// 実行中アンインストーラー(FTPDX_Uninstaller.exe)のSHA-256署名付き退避メタデータ(._ftpdx_del_&lt;32hex&gt;.json)を
    /// アトミックに永続保存する。これにより、マニフェスト削除やWindows登録削除の直後に強制終了しても、
    /// 次回再インストール時に IsVerifiedDeferredCleanupArtifact による暗号学的SHA-256照合で安全復旧・再インストール可能になる。
    /// </summary>
    internal static bool TryPrepareDeferredCleanupMetadata(
        string uninstallerExe,
        string fullInstallDir,
        out string? candidateMetaPath,
        out string? candidateExePath)
    {
        candidateMetaPath = null;
        candidateExePath = null;
        string? tmpMeta = null;
        try
        {
            if (string.IsNullOrWhiteSpace(uninstallerExe) || !File.Exists(uninstallerExe)) return false;
            string fullInstall = Path.GetFullPath(fullInstallDir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string id = Guid.NewGuid().ToString("N");
            string exeTarget = Path.Combine(fullInstall, $"._ftpdx_del_{id}.exe");
            string metaTarget = Path.Combine(fullInstall, $"._ftpdx_del_{id}.json");
            tmpMeta = $"{metaTarget}.{Guid.NewGuid():N}.tmp";

            string sha = ComputeFileSha256(uninstallerExe);
            var meta = new DeferredCleanupArtifactMeta
            {
                SchemaVersion = 1,
                TargetInstallDir = fullInstall,
                StagedExeName = Path.GetFileName(exeTarget),
                Sha256 = sha,
                CreatedAtUtc = DateTime.UtcNow.ToString("O")
            };
            byte[] bytes = new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));
            using (var fs = new FileStream(tmpMeta, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmpMeta, metaTarget, overwrite: false);
            tmpMeta = null;

            candidateMetaPath = metaTarget;
            candidateExePath = exeTarget;
            return true;
        }
        catch
        {
            if (!string.IsNullOrWhiteSpace(tmpMeta)) TryDeleteFile(tmpMeta);
            candidateMetaPath = null;
            candidateExePath = null;
            return false;
        }
    }

    internal static bool TryMoveUninstallerToStagedTarget(
        string uninstallerExe,
        string candidateExePath,
        out string? stagedExePath)
    {
        stagedExePath = null;
        try
        {
            if (string.IsNullOrWhiteSpace(uninstallerExe) || !File.Exists(uninstallerExe)) return false;
            if (string.IsNullOrWhiteSpace(candidateExePath)) return false;
            File.Move(uninstallerExe, candidateExePath, overwrite: false);
            stagedExePath = candidateExePath;
            return true;
        }
        catch
        {
            if (!string.IsNullOrWhiteSpace(candidateExePath) && File.Exists(candidateExePath) && !File.Exists(uninstallerExe))
            {
                try { File.Move(candidateExePath, uninstallerExe, overwrite: false); } catch { }
            }
            stagedExePath = null;
            return false;
        }
    }

    internal static bool TryStageUninstallerForDeferredDelete(string uninstallerExe, string fullInstallDir, out string? stagedExePath)
    {
        stagedExePath = null;
        if (!TryPrepareDeferredCleanupMetadata(uninstallerExe, fullInstallDir, out string? candidateMeta, out string? candidateExe) ||
            string.IsNullOrWhiteSpace(candidateMeta) || string.IsNullOrWhiteSpace(candidateExe))
        {
            return false;
        }

        if (TryMoveUninstallerToStagedTarget(uninstallerExe, candidateExe, out stagedExePath))
        {
            return true;
        }

        TryDeleteFile(candidateMeta);
        stagedExePath = null;
        return false;
    }

    internal static string BuildDeferredCleanupPowerShellScript()
    {
        return
            "$e=$env:FTPDX_CLEANUP_EXE; $m=$env:FTPDX_CLEANUP_META; $d=$env:FTPDX_CLEANUP_DIR; $mName=$env:FTPDX_SETUP_MUTEX; " +
            "for($i=0; $i -lt 24; $i++){ " +
            "  $mtx=$null; $acq=$false; " +
            "  try { " +
            "    if($mName){ $mtx = New-Object System.Threading.Mutex($false, $mName); try { $acq = $mtx.WaitOne(1000) } catch [System.Threading.AbandonedMutexException] { $acq = $true } } else { $acq = $true } " +
            "    if($acq){ " +
            "      if($e -and (Test-Path -LiteralPath $e)){ Remove-Item -LiteralPath $e -Force -ErrorAction SilentlyContinue } " +
            "      $done = (-not $e -or -not (Test-Path -LiteralPath $e)); " +
            "      if($done -and $m -and (Test-Path -LiteralPath $m)){ Remove-Item -LiteralPath $m -Force -ErrorAction SilentlyContinue } " +
            "      if($done -and $d -and (Test-Path -LiteralPath $d)){ " +
            "        $items = Get-ChildItem -LiteralPath $d -Force -ErrorAction SilentlyContinue; " +
            "        if(-not $items){ Remove-Item -LiteralPath $d -Force -ErrorAction SilentlyContinue } " +
            "      } " +
            "      if($done){ break } " +
            "    } " +
            "  } finally { " +
            "    if($acq -and $mtx){ try { $mtx.ReleaseMutex() } catch {} } " +
            "    if($mtx){ try { $mtx.Dispose() } catch {} } " +
            "  } " +
            "  Start-Sleep -Milliseconds 500 " +
            "}";
    }

    private static bool MatchesOrphanedTxTempFileName(string filePath)
    {
        string leaf = Path.GetFileName(filePath);
        const string prefix = "._ftpdx_tx.json.";
        const string suffix = ".tmp";
        if (!leaf.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !leaf.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        string mid = leaf[prefix.Length..^suffix.Length];
        return mid.Length == 32 && mid.All(c => Uri.IsHexDigit(c));
    }

    /// <summary>
    /// P2-05: 初回トランザクション記録の書込途中で強制終了した際に残留し得る
    /// 0バイト・部分書込の未検証一時ファイル(._ftpdx_tx.json.&lt;32桁Hex&gt;.tmp)を検出する。
    /// フォルダ内に他の無関係ファイルが混在しない場合のみ、ユーザー承認付きの安全退避候補として返す。
    /// </summary>
    public static List<string> FindUnverifiedOrphanedTxTempFiles(string installDir, bool isJapanese)
    {
        var result = new List<string>();
        try
        {
            if (string.IsNullOrWhiteSpace(installDir)) return result;
            string full = Path.GetFullPath(installDir.Trim());
            if (!Directory.Exists(full)) return result;
            if (File.Exists(Path.Combine(full, "._ftpdx_tx.json"))) return result;

            ValidateNoReparsePointInHierarchy(full, full, isJapanese);
            var entries = Directory.EnumerateFileSystemEntries(full).ToList();
            if (entries.Count == 0) return result;

            static bool MatchesDeferredArtifactOrTmp(string p)
                => MatchesDeferredCleanupExeName(p) ||
                   MatchesDeferredCleanupMetaName(p) ||
                   MatchesDeferredCleanupMetaTempName(p);

            bool hasDeferredArtifact = entries.Any(e => File.Exists(e) && MatchesDeferredArtifactOrTmp(e));

            bool MatchesQuarantinableCrashArtifact(string p)
                => MatchesOrphanedTxTempFileName(p) ||
                   MatchesDeferredArtifactOrTmp(p) ||
                   (hasDeferredArtifact && Path.GetFileName(p).Equals("FTPDX_Uninstaller.exe", StringComparison.OrdinalIgnoreCase));

            // 他の無関係ファイルやサブフォルダがある場合は対象外（誤って汎用フォルダを許可しない）
            if (!entries.All(e => File.Exists(e) && MatchesQuarantinableCrashArtifact(e)))
            {
                return result;
            }

            foreach (string f in entries)
            {
                bool verified = IsVerifiedOrphanedTxTempFile(full, f, isJapanese) ||
                                IsVerifiedDeferredCleanupArtifact(full, f, isJapanese);
                if (!verified)
                {
                    result.Add(f);
                }
            }
        }
        catch { }
        return result;
    }

    /// <summary>
    /// P2-05: ユーザーの明示的な承認のもと、未検証の孤立一時ファイルを削除せず専用の退避フォルダへ安全移動する。
    /// </summary>
    public static string QuarantineUnverifiedTxTempFiles(string installDir, IReadOnlyList<string> filePaths, bool isJapanese)
    {
        return ExecuteWithSetupLock(isJapanese, () =>
        {
            string fullInstall = ValidateInstallDirectory(installDir, isJapanese);
            ValidateNoReparsePointInHierarchy(fullInstall, fullInstall, isJapanese);
            string fullRootWithSep = fullInstall.EndsWith(Path.DirectorySeparatorChar)
                ? fullInstall
                : fullInstall + Path.DirectorySeparatorChar;

            string quarantineBase = string.IsNullOrWhiteSpace(QuarantineRootOverride)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FTPDX_Setup_Quarantine")
                : QuarantineRootOverride!;
            string quarantineDir = Path.GetFullPath(Path.Combine(quarantineBase, $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..8]}"));
            ValidateNoReparsePointFromRootCheck(quarantineDir, isJapanese);
            Directory.CreateDirectory(quarantineDir);

            foreach (string rawPath in filePaths)
            {
                string fullSrc = Path.GetFullPath(rawPath);
                if (!fullSrc.StartsWith(fullRootWithSep, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Path escapes install directory: {rawPath}");
                }
                bool isDeferredUninstallerPair =
                    Path.GetFileName(fullSrc).Equals("FTPDX_Uninstaller.exe", StringComparison.OrdinalIgnoreCase) &&
                    filePaths.Any(p => MatchesDeferredCleanupExeName(p) || MatchesDeferredCleanupMetaName(p) || MatchesDeferredCleanupMetaTempName(p));

                if (!MatchesOrphanedTxTempFileName(fullSrc) &&
                    !MatchesDeferredCleanupExeName(fullSrc) &&
                    !MatchesDeferredCleanupMetaName(fullSrc) &&
                    !MatchesDeferredCleanupMetaTempName(fullSrc) &&
                    !isDeferredUninstallerPair)
                {
                    throw new InvalidDataException($"Only orphaned setup temporary/deferred-cleanup artifacts can be quarantined: {Path.GetFileName(fullSrc)}");
                }
                ValidateNoReparsePointInHierarchy(fullInstall, fullSrc, isJapanese);
                if (!File.Exists(fullSrc)) continue;

                string dest = Path.Combine(quarantineDir, Path.GetFileName(fullSrc));
                File.Move(fullSrc, dest, overwrite: false);
            }

            return quarantineDir;
        });
    }

    private static void ValidateNoReparsePointFromRootCheck(string targetDir, bool isJapanese)
    {
        string full = Path.GetFullPath(targetDir);
        ValidateNoReparsePointInHierarchy(full, full, isJapanese);
    }

    private enum DeferredMetaMatchState
    {
        Matched,
        Mismatched,
        Unreadable
    }

    private static DeferredMetaMatchState CheckDeferredCleanupMetaMatchFileSha256(string installDir, string metaFile, string targetExePath, bool isJapanese)
    {
        try
        {
            if (!File.Exists(metaFile) || !File.Exists(targetExePath)) return DeferredMetaMatchState.Mismatched;
            string fullInstall = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir.Trim()));
            ValidateNoReparsePointInHierarchy(fullInstall, metaFile, isJapanese);
            ValidateNoReparsePointInHierarchy(fullInstall, targetExePath, isJapanese);
            var m = JsonSerializer.Deserialize<DeferredCleanupArtifactMeta>(File.ReadAllText(metaFile, Encoding.UTF8));
            if (m == null || m.SchemaVersion != 1 || string.IsNullOrWhiteSpace(m.Sha256) || m.Sha256.Length != 64)
            {
                return DeferredMetaMatchState.Mismatched;
            }
            string normT = string.IsNullOrWhiteSpace(m.TargetInstallDir)
                ? ""
                : Path.TrimEndingDirectorySeparator(Path.GetFullPath(m.TargetInstallDir.Trim()));
            if (!string.Equals(normT, fullInstall, StringComparison.OrdinalIgnoreCase)) return DeferredMetaMatchState.Mismatched;

            string actualSha;
            try
            {
                actualSha = ComputeFileSha256(targetExePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // P2-06: 排他ロック等でハッシュ計算できない場合は Mismatched ではなく Unreadable としてメタデータを保護
                return DeferredMetaMatchState.Unreadable;
            }

            return string.Equals(m.Sha256, actualSha, StringComparison.OrdinalIgnoreCase)
                ? DeferredMetaMatchState.Matched
                : DeferredMetaMatchState.Mismatched;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DeferredMetaMatchState.Unreadable;
        }
        catch
        {
            return DeferredMetaMatchState.Mismatched;
        }
    }

    /// <summary>
    /// P2-04 / P2-06: 検証済みの孤立一時ファイル・退避アンインストーラー・メタデータを安全な順序で清掃する。
    /// ・固定名 FTPDX_Uninstaller.exe がロック等でハッシュ確認不能(Unreadable)な場合もメタデータを絶対に削除しない。
    /// </summary>
    internal static void CleanupVerifiedOrphanedTxTempFilesUnlocked(string installDir, bool isJapanese)
    {
        if (!Directory.Exists(installDir)) return;
        foreach (string f in Directory.GetFiles(installDir, "._ftpdx_tx.json.*.tmp"))
        {
            if (IsVerifiedOrphanedTxTempFile(installDir, f, isJapanese))
            {
                TryDeleteFile(f);
            }
        }
        foreach (string f in Directory.GetFiles(installDir, "._ftpdx_del_*.exe"))
        {
            if (IsVerifiedDeferredCleanupArtifact(installDir, f, isJapanese))
            {
                string metaFile = Path.Combine(installDir, Path.GetFileNameWithoutExtension(f) + ".json");
                TryDeleteFile(f);
                if (!File.Exists(f)) TryDeleteFile(metaFile);
            }
        }

        string appExe = Path.Combine(installDir, "FTPDX.exe");
        string leftoverManifest = Path.Combine(installDir, "install_manifest.txt");
        string fixedUninstaller = Path.Combine(installDir, "FTPDX_Uninstaller.exe");
        foreach (string f in Directory.GetFiles(installDir, "._ftpdx_del_*.json"))
        {
            string stagedExeFile = Path.Combine(installDir, Path.GetFileNameWithoutExtension(f) + ".exe");
            if (File.Exists(stagedExeFile)) continue; // 一意名 EXE がまだ残存中ならメタデータを絶対に削除しない

            if (File.Exists(fixedUninstaller))
            {
                var match = CheckDeferredCleanupMetaMatchFileSha256(installDir, f, fixedUninstaller, isJapanese);
                if (match == DeferredMetaMatchState.Unreadable)
                {
                    // P2-06: ロック中の固定名 EXE に対応する復旧メタデータを絶対に削除せず保持する
                    continue;
                }
                if (match == DeferredMetaMatchState.Matched)
                {
                    // P2-03: 全清掃が完了するまで証拠メタデータ(f)を絶対に削除しない。
                    // まず残留マニフェスト（FTPDX.exe不在時）を削除し、次に固定名アンインストーラーを削除し、
                    // 双方の削除完了を確認した最後にのみ証拠メタデータ(f)を削除する。
                    // マニフェストが排他ロック等で読み取り不能(Unreadable)な場合も未清掃とみなし、証拠メタデータを必ず保持する。
                    if (!File.Exists(appExe) && File.Exists(leftoverManifest))
                    {
                        var mfBefore = CheckManifestMentionsFtpdxExecutableState(leftoverManifest);
                        if (mfBefore == DeferredMetaMatchState.Matched)
                        {
                            TryDeleteFile(leftoverManifest);
                            CleanupStepHookForTest?.Invoke("cleanup_after_manifest_delete");
                        }
                    }

                    TryDeleteFile(fixedUninstaller);
                    CleanupStepHookForTest?.Invoke("cleanup_after_uninstaller_delete");

                    bool manifestStillPending = false;
                    if (!File.Exists(appExe) && File.Exists(leftoverManifest))
                    {
                        var mfAfter = CheckManifestMentionsFtpdxExecutableState(leftoverManifest);
                        manifestStillPending = mfAfter is DeferredMetaMatchState.Matched or DeferredMetaMatchState.Unreadable;
                    }
                    if (!File.Exists(fixedUninstaller) && !manifestStillPending)
                    {
                        TryDeleteFile(f);
                    }
                    continue;
                }
            }

            if (IsVerifiedDeferredCleanupArtifact(installDir, f, isJapanese))
            {
                // P2-03: 固定名アンインストーラーが既に削除済みでマニフェストのみ残留している復旧途中状態でも、
                // 保持済みの証拠メタデータ(f)を用いてマニフェストを清掃し、削除成功後にのみ f を削除する。
                if (!File.Exists(appExe) && File.Exists(leftoverManifest))
                {
                    var mfState = CheckManifestMentionsFtpdxExecutableState(leftoverManifest);
                    if (mfState == DeferredMetaMatchState.Unreadable)
                    {
                        // ロック等で読み取り・削除できない場合は証拠メタデータ(f)を保持して次回再実行可能にする
                        continue;
                    }
                    if (mfState == DeferredMetaMatchState.Matched)
                    {
                        TryDeleteFile(leftoverManifest);
                        CleanupStepHookForTest?.Invoke("cleanup_after_manifest_delete");
                        if (File.Exists(leftoverManifest))
                        {
                            continue;
                        }
                    }
                }
                TryDeleteFile(f);
            }
        }
    }

    public static string StartMenuFolderPath => WinIntegration.StartMenuFolderPath;

    public static string DesktopShortcutPath => WinIntegration.DesktopShortcutPath;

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

    public static bool IsOfficialFtpdxInstallDir(string installDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(installDir)) return false;
            string full = Path.GetFullPath(installDir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(full)) return false;

            // 通常の正式インストール（FTPDX.exe + install_manifest.txt）
            if (File.Exists(Path.Combine(full, "install_manifest.txt")) && File.Exists(Path.Combine(full, "FTPDX.exe")))
            {
                return true;
            }

            // P2-03 / P2-05 / P2-07: アンインストール途中（FTPDX.exe 削除済み・退避メタデータ作成済み）および
            // 復旧処理自体の中断（固定名アンインストーラー削除済み・マニフェスト残存＋証拠メタデータ残存）を安全に認定する。
            string manifestPath = Path.Combine(full, "install_manifest.txt");
            string uninstPath = Path.Combine(full, "FTPDX_Uninstaller.exe");
            if (File.Exists(manifestPath) && ManifestMentionsFtpdxExecutable(manifestPath))
            {
                if (File.Exists(uninstPath))
                {
                    if (IsVerifiedDeferredCleanupArtifact(full, uninstPath, isJapanese: false))
                    {
                        return true;
                    }
                }
                else
                {
                    foreach (string metaFile in Directory.GetFiles(full, "._ftpdx_del_*.json"))
                    {
                        if (MatchesDeferredCleanupMetaName(metaFile) &&
                            IsVerifiedDeferredCleanupArtifact(full, metaFile, isJapanese: false))
                        {
                            return true;
                        }
                    }
                }
            }

            // P2-12: 強制終了等で FTPDX.exe がロールバックフォルダへ移動途中の未完了トランザクションも正式インストール先として認識
            if (HasIncompleteTransaction(full, out _))
            {
                return true;
            }

            try
            {
                if (WinIntegration.GetUninstallRegistryString("InstallLocation") is string regLoc && !string.IsNullOrWhiteSpace(regLoc))
                {
                    string normReg = Path.GetFullPath(regLoc.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (string.Equals(full, normReg, StringComparison.OrdinalIgnoreCase) &&
                        (File.Exists(Path.Combine(full, "FTPDX.exe")) || File.Exists(Path.Combine(full, "install_manifest.txt"))))
                    {
                        return true;
                    }
                }
            }
            catch { }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static DeferredMetaMatchState CheckManifestMentionsFtpdxExecutableState(string manifestPath)
    {
        try
        {
            var lines = File.ReadAllLines(manifestPath, Encoding.UTF8)
                .Select(l => l.Trim())
                .Where(l => !string.IsNullOrWhiteSpace(l));
            bool matched = lines.Any(l =>
                l.Equals("FTPDX.exe", StringComparison.OrdinalIgnoreCase) ||
                l.Equals("FTPDX_Uninstaller.exe", StringComparison.OrdinalIgnoreCase));
            return matched ? DeferredMetaMatchState.Matched : DeferredMetaMatchState.Mismatched;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DeferredMetaMatchState.Unreadable;
        }
        catch
        {
            return DeferredMetaMatchState.Mismatched;
        }
    }

    private static bool ManifestMentionsFtpdxExecutable(string manifestPath)
        => CheckManifestMentionsFtpdxExecutableState(manifestPath) == DeferredMetaMatchState.Matched;

    public static bool IsExistingInstallPresent(string installDir) => IsOfficialFtpdxInstallDir(installDir);

    private static readonly HashSet<string> OfficialRootDistributionFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "FTPDX.exe",
        "FTPDX_Uninstaller.exe",
        "install_manifest.txt",
        "README.txt",
        "README.en.txt",
        "LICENSE",
        "THIRD_PARTY_NOTICES.md"
    };

    private static string ComputeFileSha256(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>
    /// P1-04: 相対パスが正当な FTPDX 配布ファイルであるかを独立検証する（不正なマーカーによる無関係ファイル削除を防止）。
    /// </summary>
    public static bool IsAllowedFtpdxDistributionRelativePath(string relPath)
    {
        if (string.IsNullOrWhiteSpace(relPath)) return false;
        if (Path.IsPathRooted(relPath)) return false;
        string norm = relPath.Replace('/', Path.DirectorySeparatorChar).Trim();
        if (norm.Length == 0 || norm.Contains("..") || norm.Any(char.IsControl)) return false;

        if (OfficialRootDistributionFiles.Contains(norm)) return true;

        string[] parts = norm.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && parts[0].Equals("lang", StringComparison.OrdinalIgnoreCase))
        {
            string file = parts[1];
            return file.Equals("README.txt", StringComparison.OrdinalIgnoreCase) ||
                   (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && file.Length > 5);
        }

        return false;
    }

    private static bool IsDirectChildExactName(string installDir, string candidateDir, string expectedLeafName)
    {
        if (string.IsNullOrWhiteSpace(candidateDir) || string.IsNullOrWhiteSpace(expectedLeafName)) return false;
        string fullInstall = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullCand = Path.GetFullPath(candidateDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? parent = Path.GetDirectoryName(fullCand)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string leaf = Path.GetFileName(fullCand);
        return string.Equals(parent, fullInstall, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(leaf, expectedLeafName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDirectChildMatchingPrefix(string installDir, string candidateDir, string expectedPrefix)
    {
        if (string.IsNullOrWhiteSpace(candidateDir)) return false;
        string fullInstall = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullCand = Path.GetFullPath(candidateDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? parent = Path.GetDirectoryName(fullCand)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string leaf = Path.GetFileName(fullCand);
        return string.Equals(parent, fullInstall, StringComparison.OrdinalIgnoreCase) &&
               leaf.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// P1-04 / P2-11:
    /// ・現行 SchemaVersion=2 マーカーの厳格検証（SchemaVersion, 定義済み State, TransactionId と StageDir/RollbackDir 紐付け,
    ///   AllowedInstalledRelativePaths の非空＆配布ファイル限定＆BackedUp/NewlyCreated との包含・排他整合）
    /// ・旧 v0.7.4 / v0.7.5 形式（TransactionId なし）を安全に識別・検証して移行サポート（不正・不整合時は安全拒否）
    /// </summary>
    public static bool TryReadValidatedTransaction(string installDir, out InstallTransactionRecord? tx, out string validationError)
    {
        tx = null;
        validationError = "";
        try
        {
            if (string.IsNullOrWhiteSpace(installDir)) return false;
            string full = Path.GetFullPath(installDir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(full)) return false;

            string txMarker = Path.Combine(full, "._ftpdx_tx.json");
            if (!File.Exists(txMarker)) return false;

            string json = File.ReadAllText(txMarker, Encoding.UTF8);
            using var jdoc = JsonDocument.Parse(json);
            var root = jdoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                validationError = "Transaction marker root is not a JSON object.";
                return false;
            }

            // P2-11: 旧 v0.7.4 / v0.7.5 形式（SchemaVersion なし & TransactionId なし）の識別と安全な移行
            if (!root.TryGetProperty("SchemaVersion", out var verProp) &&
                !root.TryGetProperty("TransactionId", out _))
            {
                return TryMigrateLegacyV074OrV075Transaction(full, root, out tx, out validationError);
            }

            if (verProp.ValueKind != JsonValueKind.Number)
            {
                validationError = "Invalid SchemaVersion type.";
                return false;
            }
            int schemaVer = verProp.GetInt32();
            if (schemaVer != 1 && schemaVer != InstallTransactionRecord.CurrentSchemaVersion)
            {
                validationError = $"Unsupported transaction SchemaVersion: {schemaVer}";
                return false;
            }

            var parsed = JsonSerializer.Deserialize<InstallTransactionRecord>(
                json,
                new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } });
            if (parsed == null)
            {
                validationError = "Failed to deserialize transaction record.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(parsed.TransactionId) || !parsed.TransactionId.All(char.IsLetterOrDigit))
            {
                validationError = "Transaction marker is missing a valid TransactionId.";
                return false;
            }

            if (!Enum.IsDefined(typeof(InstallTransactionState), parsed.State))
            {
                validationError = $"Invalid transaction State: {parsed.State}";
                return false;
            }

            string normTarget = string.IsNullOrWhiteSpace(parsed.TargetInstallDir)
                ? ""
                : Path.GetFullPath(parsed.TargetInstallDir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(normTarget, full, StringComparison.OrdinalIgnoreCase))
            {
                validationError = $"Transaction target mismatch: {parsed.TargetInstallDir}";
                return false;
            }

            // P2-07: 通常 SchemaVersion 2 は TransactionId 完全一致、旧版移行レコード(IsLegacyMigrated)および SchemaVersion 1 は直下プレフィックス検証
            bool requireExactTxFolder = schemaVer >= 2 && !parsed.IsLegacyMigrated;
            if (!string.IsNullOrWhiteSpace(parsed.RollbackDir))
            {
                bool rbValid = requireExactTxFolder
                    ? IsDirectChildExactName(full, parsed.RollbackDir, $"._ftpdx_rollback_{parsed.TransactionId}")
                    : IsDirectChildMatchingPrefix(full, parsed.RollbackDir, "._ftpdx_rollback_");
                if (!rbValid)
                {
                    validationError = $"RollbackDir does not match install root / TransactionId: {parsed.RollbackDir}";
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(parsed.StageDir))
            {
                bool stValid = requireExactTxFolder
                    ? IsDirectChildExactName(full, parsed.StageDir, $"._ftpdx_stage_{parsed.TransactionId}")
                    : IsDirectChildMatchingPrefix(full, parsed.StageDir, "._ftpdx_stage_");
                if (!stValid)
                {
                    validationError = $"StageDir does not match install root / TransactionId: {parsed.StageDir}";
                    return false;
                }
            }

            // P1-04: AllowedInstalledRelativePaths の厳格検証
            parsed.AllowedInstalledRelativePaths ??= new List<string>();
            parsed.BackedUpRelativePaths ??= new List<string>();
            parsed.NewlyCreatedRelativePaths ??= new List<string>();
            parsed.NewlyCreatedRelativeDirs ??= new List<string>();
            parsed.BackedUpFileMetadata ??= new Dictionary<string, BackedUpFileMeta>(StringComparer.OrdinalIgnoreCase);

            if (parsed.State == InstallTransactionState.Preparing)
            {
                if (parsed.BackedUpRelativePaths.Count > 0 || parsed.NewlyCreatedRelativePaths.Count > 0)
                {
                    validationError = "Preparing transaction cannot already contain backed-up or newly created files.";
                    return false;
                }
            }
            else
            {
                if (parsed.AllowedInstalledRelativePaths.Count == 0)
                {
                    validationError = "AllowedInstalledRelativePaths must not be empty.";
                    return false;
                }
            }

            foreach (string allowed in parsed.AllowedInstalledRelativePaths)
            {
                if (!IsAllowedFtpdxDistributionRelativePath(allowed))
                {
                    validationError = $"Disallowed path in AllowedInstalledRelativePaths: {allowed}";
                    return false;
                }
            }

            var allowedSet = new HashSet<string>(parsed.AllowedInstalledRelativePaths, StringComparer.OrdinalIgnoreCase);
            var backSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool requireBackupHashMeta = schemaVer >= 2 && !parsed.IsLegacyMigrated &&
                parsed.State is InstallTransactionState.Installing or InstallTransactionState.RollbackFailed;
            foreach (string b in parsed.BackedUpRelativePaths)
            {
                if (!IsAllowedFtpdxDistributionRelativePath(b) || !allowedSet.Contains(b))
                {
                    validationError = $"BackedUpRelativePaths contains unallowed entry: {b}";
                    return false;
                }
                // P2-08: 現行 SchemaVersion 2 の非移行レコードでは、すべての退避対象にサイズ・SHA-256 メタデータを必須とする
                if (requireBackupHashMeta)
                {
                    if (!parsed.BackedUpFileMetadata.TryGetValue(b, out var meta) ||
                        meta == null || meta.Size < 0 || string.IsNullOrWhiteSpace(meta.Sha256))
                    {
                        validationError = $"BackedUpFileMetadata (Size/Sha256) is missing for: {b}";
                        return false;
                    }
                }
                backSet.Add(b);
            }
            foreach (string n in parsed.NewlyCreatedRelativePaths)
            {
                if (!IsAllowedFtpdxDistributionRelativePath(n) || !allowedSet.Contains(n))
                {
                    validationError = $"NewlyCreatedRelativePaths contains unallowed entry: {n}";
                    return false;
                }
                if (backSet.Contains(n))
                {
                    validationError = $"Path cannot be in both BackedUp and NewlyCreated: {n}";
                    return false;
                }
            }

            tx = parsed;
            return true;
        }
        catch (Exception ex)
        {
            validationError = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// P2-11: v0.7.4 / v0.7.5 旧トランザクション記録を安全に識別・検証して現行レコードへ移行する。
    /// 不正なパスや無関係ファイルが1件でも含まれていれば即拒否してデータを保護する。
    /// </summary>
    private static bool TryMigrateLegacyV074OrV075Transaction(
        string fullInstallDir,
        JsonElement root,
        out InstallTransactionRecord? migrated,
        out string validationError)
    {
        migrated = null;
        validationError = "";

        string rbDir = "";
        if (root.TryGetProperty("RollbackDir", out var rbProp) && rbProp.ValueKind == JsonValueKind.String)
            rbDir = rbProp.GetString() ?? "";
        else if (root.TryGetProperty("rollbackDir", out var rbLower) && rbLower.ValueKind == JsonValueKind.String)
            rbDir = rbLower.GetString() ?? "";

        string stDir = "";
        if (root.TryGetProperty("StageDir", out var stProp) && stProp.ValueKind == JsonValueKind.String)
            stDir = stProp.GetString() ?? "";

        if (!string.IsNullOrWhiteSpace(rbDir) && !IsDirectChildMatchingPrefix(fullInstallDir, rbDir, "._ftpdx_rollback_"))
        {
            validationError = $"Legacy transaction has invalid RollbackDir: {rbDir}";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(stDir) && !IsDirectChildMatchingPrefix(fullInstallDir, stDir, "._ftpdx_stage_"))
        {
            validationError = $"Legacy transaction has invalid StageDir: {stDir}";
            return false;
        }

        var backed = new List<string>();
        var created = new List<string>();
        if (root.TryGetProperty("BackedUpRelativePaths", out var bp) && bp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in bp.EnumerateArray())
            {
                string? s = item.GetString();
                if (string.IsNullOrWhiteSpace(s) || !IsAllowedFtpdxDistributionRelativePath(s))
                {
                    validationError = $"Legacy BackedUpRelativePaths contains unallowed entry: {s}";
                    return false;
                }
                backed.Add(s);
            }
        }
        if (root.TryGetProperty("NewlyCreatedRelativePaths", out var np) && np.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in np.EnumerateArray())
            {
                string? s = item.GetString();
                if (string.IsNullOrWhiteSpace(s) || !IsAllowedFtpdxDistributionRelativePath(s))
                {
                    validationError = $"Legacy NewlyCreatedRelativePaths contains unallowed entry: {s}";
                    return false;
                }
                created.Add(s);
            }
        }

        // v0.7.4 では配列が空で RollbackDir だけ記録されていたため、RollbackDir 内の正当な配布ファイルのみ安全列挙
        if (backed.Count == 0 && created.Count == 0 && !string.IsNullOrWhiteSpace(rbDir) && Directory.Exists(rbDir))
        {
            foreach (string f in Directory.EnumerateFiles(rbDir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(rbDir, f);
                if (!IsAllowedFtpdxDistributionRelativePath(rel))
                {
                    validationError = $"Legacy rollback directory contains non-FTPDX file: {rel}";
                    return false;
                }
                backed.Add(rel);
            }
        }

        var allowed = backed.Concat(created).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (allowed.Count == 0 && string.IsNullOrWhiteSpace(rbDir) && string.IsNullOrWhiteSpace(stDir))
        {
            validationError = "Legacy transaction marker contains no recoverable entries.";
            return false;
        }

        string derivedTxId = "legacy075";
        string rbLeaf = string.IsNullOrWhiteSpace(rbDir) ? "" : Path.GetFileName(rbDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (rbLeaf.StartsWith("._ftpdx_rollback_", StringComparison.OrdinalIgnoreCase))
        {
            string suffix = rbLeaf["._ftpdx_rollback_".Length..];
            if (!string.IsNullOrWhiteSpace(suffix) && suffix.All(char.IsLetterOrDigit))
            {
                derivedTxId = suffix;
            }
        }

        migrated = new InstallTransactionRecord
        {
            SchemaVersion = InstallTransactionRecord.CurrentSchemaVersion,
            TransactionId = derivedTxId,
            IsLegacyMigrated = true,
            State = allowed.Count == 0 ? InstallTransactionState.Preparing : InstallTransactionState.Installing,
            TargetInstallDir = fullInstallDir,
            StageDir = stDir,
            RollbackDir = rbDir,
            AllowedInstalledRelativePaths = allowed,
            BackedUpRelativePaths = backed,
            NewlyCreatedRelativePaths = created,
            NewlyCreatedRelativeDirs = new List<string> { "lang" }
        };
        return true;
    }

    public static bool HasIncompleteTransaction(string installDir, out string details)
    {
        details = "";
        if (TryReadValidatedTransaction(installDir, out var tx, out _) && tx != null)
        {
            details = $"{tx.State} (Tx: {tx.TransactionId})";
            return true;
        }
        return false;
    }

    /// <summary>
    /// P1-03 / P2-10: 通常例外時ロールバックと再起動後ロールバックの共通検証実装。
    /// ・退避ファイルが存在しない場合でも盲目スキップせず、復元先ファイルの存在＋メタデータ(サイズ・SHA-256)を検証。
    /// ・新規作成した空ディレクトリ（lang 等）も逆順で安全に削除し、新規インストール中断後の再インストールを可能にする。
    /// </summary>
    private static void ExecuteVerifiedRollback(
        string installDir,
        InstallTransactionRecord tx,
        bool isJapanese,
        out List<string> rollbackErrors)
    {
        rollbackErrors = new List<string>();
        string fullRootWithSep = installDir.EndsWith(Path.DirectorySeparatorChar) ? installDir : installDir + Path.DirectorySeparatorChar;
        var allowedSet = new HashSet<string>(tx.AllowedInstalledRelativePaths, StringComparer.OrdinalIgnoreCase);

        // 1. 新規作成したファイルを安全削除
        foreach (string relNew in tx.NewlyCreatedRelativePaths)
        {
            try
            {
                if (!IsAllowedFtpdxDistributionRelativePath(relNew) || !allowedSet.Contains(relNew))
                {
                    rollbackErrors.Add($"Blocked unallowed cleanup path: {relNew}");
                    continue;
                }
                string target = Path.GetFullPath(Path.Combine(installDir, relNew));
                if (!target.StartsWith(fullRootWithSep, StringComparison.OrdinalIgnoreCase)) continue;
                ValidateNoReparsePointInHierarchy(installDir, target, isJapanese);
                if (!TryDeleteFileChecked(target, out string? delErr) && !string.IsNullOrEmpty(delErr))
                {
                    rollbackErrors.Add(delErr);
                }
            }
            catch (Exception ex)
            {
                rollbackErrors.Add($"{relNew}: {ex.Message}");
            }
        }

        // 2. 退避した既存ファイルを厳格検証しながら復元（逆順）
        string rbRootWithSep = string.IsNullOrWhiteSpace(tx.RollbackDir)
            ? ""
            : (tx.RollbackDir.EndsWith(Path.DirectorySeparatorChar) ? tx.RollbackDir : tx.RollbackDir + Path.DirectorySeparatorChar);

        for (int i = tx.BackedUpRelativePaths.Count - 1; i >= 0; i--)
        {
            string relBack = tx.BackedUpRelativePaths[i];
            try
            {
                if (!IsAllowedFtpdxDistributionRelativePath(relBack) || !allowedSet.Contains(relBack))
                {
                    rollbackErrors.Add($"Blocked unallowed rollback path: {relBack}");
                    continue;
                }

                string dst = Path.GetFullPath(Path.Combine(installDir, relBack));
                if (!dst.StartsWith(fullRootWithSep, StringComparison.OrdinalIgnoreCase))
                {
                    rollbackErrors.Add($"Rollback destination escaped install root: {relBack}");
                    continue;
                }
                ValidateNoReparsePointInHierarchy(installDir, dst, isJapanese);

                bool hasMeta = tx.BackedUpFileMetadata.TryGetValue(relBack, out var meta) && meta != null;
                string src = string.IsNullOrWhiteSpace(tx.RollbackDir)
                    ? ""
                    : Path.GetFullPath(Path.Combine(tx.RollbackDir, relBack));

                bool srcExists = false;
                if (!string.IsNullOrEmpty(src))
                {
                    if (!src.StartsWith(rbRootWithSep, StringComparison.OrdinalIgnoreCase))
                    {
                        rollbackErrors.Add($"Rollback source escaped rollback root: {relBack}");
                        continue;
                    }
                    ValidateNoReparsePointInHierarchy(installDir, src, isJapanese);
                    srcExists = File.Exists(src);
                }

                bool hasValidSha = hasMeta && meta!.Size >= 0 && !string.IsNullOrWhiteSpace(meta.Sha256);
                if (!tx.IsLegacyMigrated && tx.SchemaVersion >= 2 && !hasValidSha)
                {
                    rollbackErrors.Add($"{relBack}: missing mandatory SHA-256 rollback metadata");
                    continue;
                }

                if (srcExists)
                {
                    if (hasValidSha)
                    {
                        long srcSz = new FileInfo(src).Length;
                        string srcSha = ComputeFileSha256(src);
                        if (srcSz != meta!.Size || !string.Equals(srcSha, meta.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            rollbackErrors.Add($"{relBack}: backup file integrity mismatch");
                            continue;
                        }
                    }

                    string? p = Path.GetDirectoryName(dst);
                    if (!string.IsNullOrEmpty(p)) Directory.CreateDirectory(p);
                    File.Move(src, dst, overwrite: true);

                    if (!File.Exists(dst))
                    {
                        rollbackErrors.Add($"{relBack}: destination missing after restore move");
                        continue;
                    }
                    if (hasValidSha)
                    {
                        string dstSha = ComputeFileSha256(dst);
                        if (!string.Equals(dstSha, meta!.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            rollbackErrors.Add($"{relBack}: restored file hash verification failed");
                        }
                    }
                }
                else
                {
                    if (!File.Exists(dst))
                    {
                        rollbackErrors.Add($"{relBack}: both rollback backup and target file are missing");
                        continue;
                    }
                    // P2-08: メタデータ(SHA-256)がない場合は、復元先のファイルが元の旧ファイルであることを証明できないため安全側で失敗扱いとする
                    if (!hasValidSha)
                    {
                        rollbackErrors.Add($"{relBack}: rollback backup is missing and no SHA-256 metadata exists to verify target file");
                        continue;
                    }
                    long dstSz = new FileInfo(dst).Length;
                    string dstSha = ComputeFileSha256(dst);
                    if (dstSz != meta!.Size || !string.Equals(dstSha, meta.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        rollbackErrors.Add($"{relBack}: rollback backup missing and target file does not match original backup hash");
                    }
                }
            }
            catch (Exception ex)
            {
                rollbackErrors.Add($"{relBack}: {ex.Message}");
            }
        }

        // 3. P2-10: 新規作成したディレクトリ（例: lang）を深い順で空確認しつつ安全削除
        var dirsSorted = tx.NewlyCreatedRelativeDirs
            .Where(d => !string.IsNullOrWhiteSpace(d) && !Path.IsPathRooted(d) && !d.Contains(".."))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(d => d.Length)
            .ToList();
        foreach (string relDir in dirsSorted)
        {
            try
            {
                string fullDir = Path.GetFullPath(Path.Combine(installDir, relDir));
                if (!fullDir.StartsWith(fullRootWithSep, StringComparison.OrdinalIgnoreCase)) continue;
                ValidateNoReparsePointInHierarchy(installDir, fullDir, isJapanese);
                TryDeleteEmptyDirectory(fullDir);
            }
            catch { }
        }
    }

    /// <summary>
    /// P2-12: Windows「アプリと機能」登録・ショートカット・自動起動登録・後処理清掃を共通実行する。
    /// InstallCore の正常経路および Committed/Registering 状態からの復旧経路の両方で共有する。
    /// </summary>
    private static List<string> ExecuteWindowsRegistrationAndCleanup(
        string installDir,
        InstallTransactionRecord tx,
        string txMarkerPath,
        Action<int, string>? reportProgress,
        bool throwIfCleanupIncomplete = false)
    {
        string installedExe = Path.Combine(installDir, "FTPDX.exe");
        string uninstallerPath = Path.Combine(installDir, "FTPDX_Uninstaller.exe");
        var shortcutWarnings = new List<string>();

        if (tx.State is InstallTransactionState.Committed or InstallTransactionState.Registering)
        {
            tx.State = InstallTransactionState.Registering;
            WriteTransactionRecordStrict(txMarkerPath, tx);

            string trackedDesktopLnk = File.Exists(DesktopShortcutPath) ? DesktopShortcutPath : "";
            string trackedStartMenuDir = Directory.Exists(StartMenuFolderPath) ? StartMenuFolderPath : "";

            reportProgress?.Invoke(82, tx.IsJapanese ? "Windows アプリ一覧へ登録中..." : "Registering in Windows Apps & Features...");
            RegisterUninstallEntry(installDir, installedExe, uninstallerPath, Math.Max(1024, tx.TotalBytes), trackedDesktopLnk, trackedStartMenuDir);

            if (tx.CreateDesktopShortcut)
            {
                reportProgress?.Invoke(86, tx.IsJapanese ? "デスクトップショートカットを作成中..." : "Creating Desktop shortcut...");
                try
                {
                    trackedDesktopLnk = DesktopShortcutPath;
                    CreateShortcutSafeSta(
                        shortcutPath: trackedDesktopLnk,
                        targetPath: installedExe,
                        arguments: "",
                        workingDir: installDir,
                        description: tx.IsJapanese ? "FTPDX - 軽量・高耐久 並列FTP/FTPSクライアント" : "FTPDX - Lightweight Resilient Parallel FTP/FTPS Client",
                        iconPath: installedExe);
                }
                catch (Exception scEx)
                {
                    shortcutWarnings.Add($"Desktop shortcut: {scEx.Message}");
                }
            }

            if (tx.CreateStartMenuShortcut)
            {
                reportProgress?.Invoke(90, tx.IsJapanese ? "スタートメニューへ登録中..." : "Creating Start Menu shortcuts...");
                try
                {
                    trackedStartMenuDir = StartMenuFolderPath;
                    Directory.CreateDirectory(trackedStartMenuDir);
                    CreateShortcutSafeSta(
                        shortcutPath: Path.Combine(trackedStartMenuDir, $"{AppName}.lnk"),
                        targetPath: installedExe,
                        arguments: "",
                        workingDir: installDir,
                        description: tx.IsJapanese ? "FTPDX - 軽量・高耐久 並列FTP/FTPSクライアント" : "FTPDX - Lightweight Resilient Parallel FTP/FTPS Client",
                        iconPath: installedExe);

                    if (File.Exists(uninstallerPath))
                    {
                        TryDeleteFile(Path.Combine(trackedStartMenuDir, "FTPDX アンインストール.lnk"));
                        TryDeleteFile(Path.Combine(trackedStartMenuDir, "Uninstall FTPDX.lnk"));

                        string uninstallLnkName = tx.IsJapanese ? "FTPDX アンインストール.lnk" : "Uninstall FTPDX.lnk";
                        CreateShortcutSafeSta(
                            shortcutPath: Path.Combine(trackedStartMenuDir, uninstallLnkName),
                            targetPath: uninstallerPath,
                            arguments: "--uninstall",
                            workingDir: Path.GetTempPath(),
                            description: tx.IsJapanese ? "FTPDX をアンインストールします" : "Uninstall FTPDX",
                            iconPath: uninstallerPath);
                    }
                }
                catch (Exception scEx)
                {
                    shortcutWarnings.Add($"Start Menu shortcut: {scEx.Message}");
                }
            }

            reportProgress?.Invoke(94, tx.IsJapanese ? "Windows 自動起動設定を反映中..." : "Configuring Windows startup...");
            SetWindowsStartup(tx.RunAtWindowsStartup, installedExe);
            RegisterUninstallEntry(installDir, installedExe, uninstallerPath, Math.Max(1024, tx.TotalBytes), trackedDesktopLnk, trackedStartMenuDir);

            tx.State = InstallTransactionState.CleanupPending;
            WriteTransactionRecordStrict(txMarkerPath, tx);
        }

        // CleanupPending / Completed: 一時・退避フォルダを清掃し、両方消去確認後にマーカーを削除
        if (!string.IsNullOrWhiteSpace(tx.StageDir) && Directory.Exists(tx.StageDir))
        {
            ValidateNoReparsePointInHierarchy(installDir, tx.StageDir, tx.IsJapanese);
            TryDeleteDirectoryRecursive(tx.StageDir);
        }
        if (!string.IsNullOrWhiteSpace(tx.RollbackDir) && Directory.Exists(tx.RollbackDir))
        {
            ValidateNoReparsePointInHierarchy(installDir, tx.RollbackDir, tx.IsJapanese);
            TryDeleteDirectoryRecursive(tx.RollbackDir);
        }

        bool stageGone = string.IsNullOrWhiteSpace(tx.StageDir) || !Directory.Exists(tx.StageDir);
        bool rbGone = string.IsNullOrWhiteSpace(tx.RollbackDir) || !Directory.Exists(tx.RollbackDir);
        if (stageGone && rbGone)
        {
            if (!TryDeleteFileChecked(txMarkerPath, out string? mErr) && !string.IsNullOrEmpty(mErr))
            {
                throw new IOException($"Could not remove transaction marker: {mErr}");
            }
        }
        else if (throwIfCleanupIncomplete)
        {
            // P2-08: 再開復旧時に一時・退避フォルダが清掃できない場合は、新トランザクションによるマーカー上書きを防止するため必ず例外送出
            var remaining = new List<string>();
            if (!stageGone) remaining.Add(tx.StageDir);
            if (!rbGone) remaining.Add(tx.RollbackDir);
            throw new IOException(tx.IsJapanese
                ? $"前回のインストール後処理フォルダを清掃できないため次の処理へ進めません（CleanupPending 記録を保持しました）: {string.Join(", ", remaining)}"
                : $"Cannot proceed because previous installation cleanup folders could not be removed (CleanupPending marker preserved): {string.Join(", ", remaining)}");
        }

        return shortcutWarnings;
    }

    /// <summary>
    /// P1-03 / P1-04 / P2-10 / P2-12:
    /// ・Committed / Registering: Windows 登録処理を再開・完了させてから CleanupPending → 清掃（絶対にロールバックしない）
    /// ・CleanupPending / Completed: 残存一時フォルダの清掃のみ再実行
    /// ・Preparing / Installing / RollbackFailed: 共通 ExecuteVerifiedRollback で厳格検証しつつ安全ロールバック
    /// </summary>
    public static void RecoverIncompleteTransactionUnlocked(string installDir, bool isJapanese, Action<int, string>? reportProgress)
    {
        if (!Directory.Exists(installDir)) return;
        string txMarker = Path.Combine(installDir, "._ftpdx_tx.json");
        if (!File.Exists(txMarker)) return;

        if (!TryReadValidatedTransaction(installDir, out var tx, out string err) || tx == null)
        {
            throw new IOException(isJapanese
                ? $"未完了インストール記録(._ftpdx_tx.json)が不正または破損しているため自動処理を中止しました（既存退避ファイルは削除せず保護されています）: {err}"
                : $"Incomplete transaction marker (._ftpdx_tx.json) is invalid or corrupt; aborting safely (existing rollback files preserved): {err}");
        }

        // P2-12: Committed / Registering は Windows 登録を再開してから後処理清掃へ進む
        if (tx.State is InstallTransactionState.Committed or InstallTransactionState.Registering)
        {
            reportProgress?.Invoke(12, isJapanese ? "前回の未完了 Windows 登録処理を再開中..." : "Resuming incomplete Windows registration from previous installation...");
            ExecuteWindowsRegistrationAndCleanup(installDir, tx, txMarker, reportProgress, throwIfCleanupIncomplete: true);
            return;
        }

        // CleanupPending / Completed は清掃のみ
        if (tx.State is InstallTransactionState.CleanupPending or InstallTransactionState.Completed)
        {
            reportProgress?.Invoke(12, isJapanese ? "前回のインストール後処理を完了中..." : "Finishing cleanup from previous completed installation...");
            var cleanupErrors = new List<string>();
            if (!string.IsNullOrWhiteSpace(tx.StageDir) && Directory.Exists(tx.StageDir))
            {
                ValidateNoReparsePointInHierarchy(installDir, tx.StageDir, isJapanese);
                TryDeleteDirectoryRecursive(tx.StageDir);
                if (Directory.Exists(tx.StageDir)) cleanupErrors.Add(tx.StageDir);
            }
            if (!string.IsNullOrWhiteSpace(tx.RollbackDir) && Directory.Exists(tx.RollbackDir))
            {
                ValidateNoReparsePointInHierarchy(installDir, tx.RollbackDir, isJapanese);
                TryDeleteDirectoryRecursive(tx.RollbackDir);
                if (Directory.Exists(tx.RollbackDir)) cleanupErrors.Add(tx.RollbackDir);
            }
            if (cleanupErrors.Count > 0)
            {
                throw new IOException(isJapanese
                    ? $"前回のインストール一時フォルダを清掃できませんでした: {string.Join(", ", cleanupErrors)}"
                    : $"Could not clean up previous installation temporary directories: {string.Join(", ", cleanupErrors)}");
            }
            if (!TryDeleteFileChecked(txMarker, out string? mErr) && !string.IsNullOrEmpty(mErr))
            {
                throw new IOException($"Could not remove transaction marker: {mErr}");
            }
            return;
        }

        // Preparing / Installing / RollbackFailed -> 厳格検証付きロールバック
        reportProgress?.Invoke(12, isJapanese ? "前回中断されたインストールを安全ロールバック中..." : "Safely rolling back interrupted installation...");
        ExecuteVerifiedRollback(installDir, tx, isJapanese, out var recoverErrors);

        if (!string.IsNullOrWhiteSpace(tx.StageDir) && Directory.Exists(tx.StageDir))
        {
            TryDeleteDirectoryRecursive(tx.StageDir);
            if (Directory.Exists(tx.StageDir)) recoverErrors.Add($"Could not delete staging folder: {tx.StageDir}");
        }

        if (recoverErrors.Count > 0)
        {
            tx.State = InstallTransactionState.RollbackFailed;
            try { WriteTransactionRecordStrict(txMarker, tx); } catch { }
            string details = string.Join(Environment.NewLine, recoverErrors.Take(6));
            throw new IOException(isJapanese
                ? $"前回の未完了インストールの修復に失敗しました（退避フォルダと記録は保持されています）:\n{details}"
                : $"Failed to recover previous incomplete installation (rollback folders and marker preserved):\n{details}");
        }

        if (!string.IsNullOrWhiteSpace(tx.RollbackDir) && Directory.Exists(tx.RollbackDir))
        {
            TryDeleteDirectoryRecursive(tx.RollbackDir);
            if (Directory.Exists(tx.RollbackDir))
            {
                throw new IOException($"Could not delete empty rollback folder: {tx.RollbackDir}");
            }
        }
        if (!TryDeleteFileChecked(txMarker, out string? delMarkerErr) && !string.IsNullOrEmpty(delMarkerErr))
        {
            throw new IOException($"Could not remove transaction marker after recovery: {delMarkerErr}");
        }
    }

    private static void WriteTransactionRecordStrict(string txMarkerPath, InstallTransactionRecord tx)
    {
        string tmp = $"{txMarkerPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var opts = new JsonSerializerOptions
            {
                WriteIndented = true,
                Converters = { new JsonStringEnumConverter() }
            };
            File.WriteAllText(tmp, JsonSerializer.Serialize(tx, opts), new UTF8Encoding(false));
            File.Move(tmp, txMarkerPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tmp);
            throw;
        }
    }

    public static void ValidateTargetDirectoryForInstall(string installDir, bool isJapanese, bool allowValidatedIncompleteTx = true)
    {
        string full = ValidateInstallDirectory(installDir, isJapanese);
        ValidateNoReparsePointInHierarchy(full, full, isJapanese);

        if (!Directory.Exists(full)) return;

        if (allowValidatedIncompleteTx && TryReadValidatedTransaction(full, out _, out _))
        {
            return;
        }

        var existingEntries = Directory.EnumerateFileSystemEntries(full).ToList();
        if (existingEntries.Count == 0) return;

        // P2-10 / P2-04: 検証済み孤立 .tmp や所有署名検証済みの削除待ち ._ftpdx_del_<32hex>.exe/.json のみが残存する空フォルダは許可
        if (existingEntries.All(e => File.Exists(e) && (IsVerifiedOrphanedTxTempFile(full, e, isJapanese) || IsVerifiedDeferredCleanupArtifact(full, e, isJapanese))))
        {
            return;
        }

        if (IsOfficialFtpdxInstallDir(full)) return;

        throw new InvalidOperationException(isJapanese
            ? $"指定されたフォルダには FTPDX 以外の既存ファイルが存在します。データ保護のため、空のフォルダまたは専用のサブフォルダ（例: {Path.Combine(full, AppName)}）を指定してください。"
            : $"The selected folder contains existing non-FTPDX files. To prevent overwriting unrelated files, please choose an empty folder or dedicated subfolder (e.g. {Path.Combine(full, AppName)}).");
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
        if (mb < 1024) return $"{mb:0.0} MB";
        double gb = mb / 1024.0;
        return $"{gb:0.00} GB";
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
            var val = WinIntegration.GetStartupCommand();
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
            var loc = WinIntegration.GetUninstallRegistryString("InstallLocation");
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

    public static bool IsAnyFtpdxProcessRunning() => WinIntegration.IsAnyFtpdxProcessRunning();

    public static bool IsAppRunningInDirectory(string installDir) => WinIntegration.IsAppRunningInDirectory(installDir);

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
        return ExecuteWithSetupLock(opt.IsJapanese, () => InstallCore(opt, reportProgress));
    }

    private static string InstallCore(InstallOptions opt, Action<int, string> reportProgress)
    {
        string installDir = ValidateInstallDirectory(opt.InstallDirectory, opt.IsJapanese);
        ValidateTargetDirectoryForInstall(installDir, opt.IsJapanese);

        if (IsAppRunningInDirectory(installDir))
        {
            throw new IOException(opt.IsJapanese
                ? "FTPDX が現在起動中です。FTPDX を終了してから再度インストールを実行してください。"
                : "FTPDX is currently running. Please close FTPDX before installing.");
        }

        reportProgress(10, opt.IsJapanese ? "インストールフォルダを準備中..." : "Preparing installation folder...");
        bool installDirExisted = Directory.Exists(installDir);
        Directory.CreateDirectory(installDir);
        ValidateNoReparsePointInHierarchy(installDir, installDir, opt.IsJapanese);

        // P2-08 / P2-10 / P1-08 / P1-09: 孤立一時ファイルを清掃し、未完了トランザクションが完全に終了したことを確認してから次処理へ進む
        CleanupVerifiedOrphanedTxTempFilesUnlocked(installDir, opt.IsJapanese);
        RecoverIncompleteTransactionUnlocked(installDir, opt.IsJapanese, reportProgress);
        if (File.Exists(Path.Combine(installDir, "._ftpdx_tx.json")))
        {
            throw new IOException(opt.IsJapanese
                ? "前回のインストール後処理が未完了のまま残っているため、新しいインストールを開始できません。"
                : "Cannot start a new installation while the previous transaction marker (._ftpdx_tx.json) is still pending.");
        }
        ValidateTargetDirectoryForInstall(installDir, opt.IsJapanese, allowValidatedIncompleteTx: false);

        using Stream? payloadStream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResourceName);
        if (payloadStream == null)
        {
            throw new InvalidOperationException(opt.IsJapanese
                ? "インストーラー内にアプリ本体データが見つかりません。build.bat / build_installer.bat からビルドしてください。"
                : "Embedded application payload was not found. Please build using build.bat or build_installer.bat.");
        }

        string txId = Guid.NewGuid().ToString("N")[..12];
        string stageDir = Path.Combine(installDir, $"._ftpdx_stage_{txId}");
        string rollbackDir = Path.Combine(installDir, $"._ftpdx_rollback_{txId}");
        string txMarkerPath = Path.Combine(installDir, "._ftpdx_tx.json");

        long totalBytes = 0;
        var installedFiles = new List<string>();
        string installedExe = Path.Combine(installDir, "FTPDX.exe");
        string uninstallerPath = Path.Combine(installDir, "FTPDX_Uninstaller.exe");

        // P2-09: ステージングフォルダを作成する「前」に Preparing 状態のトランザクション記録を永続保存する
        var txRecord = new InstallTransactionRecord
        {
            SchemaVersion = InstallTransactionRecord.CurrentSchemaVersion,
            TransactionId = txId,
            State = InstallTransactionState.Preparing,
            TargetInstallDir = installDir,
            StartedAtUtc = DateTime.UtcNow.ToString("O"),
            Version = AppVersion,
            StageDir = stageDir,
            RollbackDir = rollbackDir,
            InstallDirExistedBefore = installDirExisted,
            CreateDesktopShortcut = opt.CreateDesktopShortcut,
            CreateStartMenuShortcut = opt.CreateStartMenuShortcut,
            RunAtWindowsStartup = opt.RunAtWindowsStartup,
            IsJapanese = opt.IsJapanese
        };
        WriteTransactionRecordStrict(txMarkerPath, txRecord);

        try
        {
            Directory.CreateDirectory(stageDir);
            string stageRootWithSep = stageDir.EndsWith(Path.DirectorySeparatorChar) ? stageDir : stageDir + Path.DirectorySeparatorChar;
            string fullRootWithSep = installDir.EndsWith(Path.DirectorySeparatorChar) ? installDir : installDir + Path.DirectorySeparatorChar;

            reportProgress(20, opt.IsJapanese ? "ステージング領域へ展開・検証中..." : "Extracting and verifying files in staging area...");
            using (var archive = new ZipArchive(payloadStream, ZipArchiveMode.Read))
            {
                var entries = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
                if (entries.Count > MaxPayloadEntries)
                {
                    throw new InvalidDataException($"Payload archive exceeds maximum entry count ({MaxPayloadEntries}).");
                }
                int count = Math.Max(1, entries.Count);

                for (int i = 0; i < entries.Count; i++)
                {
                    var entry = entries[i];
                    string relPath = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                    if (!IsAllowedFtpdxDistributionRelativePath(relPath))
                    {
                        throw new InvalidDataException($"Unexpected non-FTPDX entry in payload archive: {entry.FullName}");
                    }
                    string stagedPath = Path.GetFullPath(Path.Combine(stageDir, relPath));
                    string finalDestPath = Path.GetFullPath(Path.Combine(installDir, relPath));

                    if (!stagedPath.StartsWith(stageRootWithSep, StringComparison.OrdinalIgnoreCase) ||
                        !finalDestPath.StartsWith(fullRootWithSep, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"Unsafe archive entry blocked: {entry.FullName}");
                    }
                    ValidateNoReparsePointInHierarchy(installDir, finalDestPath, opt.IsJapanese);

                    string? stageParent = Path.GetDirectoryName(stagedPath);
                    if (!string.IsNullOrEmpty(stageParent)) Directory.CreateDirectory(stageParent);
                    entry.ExtractToFile(stagedPath, overwrite: true);

                    long actualExtractedSize = new FileInfo(stagedPath).Length;
                    totalBytes += Math.Max(0, actualExtractedSize);
                    if (totalBytes > MaxPayloadUncompressedBytes)
                    {
                        throw new InvalidDataException($"Payload archive exceeds maximum uncompressed size ({MaxPayloadUncompressedBytes / (1024 * 1024)} MB).");
                    }

                    installedFiles.Add(relPath);
                    int pct = 20 + (int)(35.0 * (i + 1) / count);
                    reportProgress(pct, opt.IsJapanese ? $"展開検証中: {entry.FullName}" : $"Staging: {entry.FullName}");
                }
            }

            string stagedExe = Path.Combine(stageDir, "FTPDX.exe");
            if (!File.Exists(stagedExe))
            {
                throw new FileNotFoundException(opt.IsJapanese
                    ? "展開後に FTPDX.exe が見つかりませんでした。"
                    : "FTPDX.exe was not found after extraction.", stagedExe);
            }

            Directory.CreateDirectory(rollbackDir);
            txRecord.AllowedInstalledRelativePaths = new List<string>(installedFiles) { "FTPDX_Uninstaller.exe", "install_manifest.txt" };
            txRecord.State = InstallTransactionState.Installing;
            WriteTransactionRecordStrict(txMarkerPath, txRecord);
            reportProgress(60, opt.IsJapanese ? "プログラムファイルを反映中..." : "Committing application files...");

            void EnsureParentDirTracked(string destPath)
            {
                string? destParent = Path.GetDirectoryName(destPath);
                if (string.IsNullOrEmpty(destParent)) return;
                string fullParent = Path.GetFullPath(destParent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string fullInst = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(fullParent, fullInst, StringComparison.OrdinalIgnoreCase)) return;

                if (!Directory.Exists(fullParent))
                {
                    string relDir = Path.GetRelativePath(fullInst, fullParent);
                    if (!txRecord.NewlyCreatedRelativeDirs.Contains(relDir, StringComparer.OrdinalIgnoreCase))
                    {
                        txRecord.NewlyCreatedRelativeDirs.Add(relDir);
                        WriteTransactionRecordStrict(txMarkerPath, txRecord);
                    }
                    Directory.CreateDirectory(fullParent);
                }
            }

            void BackupOrMarkNew(string relPath, string destPath)
            {
                if (File.Exists(destPath))
                {
                    string backupPath = Path.GetFullPath(Path.Combine(rollbackDir, relPath));
                    string? backupParent = Path.GetDirectoryName(backupPath);
                    if (!string.IsNullOrEmpty(backupParent)) Directory.CreateDirectory(backupParent);

                    // P1-03: 退避前に元ファイルのサイズと SHA-256 を記録し、復元時の完全性照合を可能にする
                    txRecord.BackedUpFileMetadata[relPath] = new BackedUpFileMeta
                    {
                        Size = new FileInfo(destPath).Length,
                        Sha256 = ComputeFileSha256(destPath)
                    };
                    txRecord.BackedUpRelativePaths.Add(relPath);
                    WriteTransactionRecordStrict(txMarkerPath, txRecord);
                    File.Move(destPath, backupPath, overwrite: true);
                }
                else
                {
                    txRecord.NewlyCreatedRelativePaths.Add(relPath);
                    WriteTransactionRecordStrict(txMarkerPath, txRecord);
                }
            }

            for (int i = 0; i < installedFiles.Count; i++)
            {
                string relPath = installedFiles[i];
                string stagedPath = Path.GetFullPath(Path.Combine(stageDir, relPath));
                string destPath = Path.GetFullPath(Path.Combine(installDir, relPath));

                ValidateNoReparsePointInHierarchy(installDir, destPath, opt.IsJapanese);
                EnsureParentDirTracked(destPath);
                BackupOrMarkNew(relPath, destPath);
                File.Move(stagedPath, destPath, overwrite: true);

                int pct = 60 + (int)(14.0 * (i + 1) / Math.Max(1, installedFiles.Count));
                reportProgress(pct, opt.IsJapanese ? $"配置中: {relPath}" : $"Installing: {relPath}");
            }

            reportProgress(75, opt.IsJapanese ? "アンインストーラーを配置中..." : "Installing uninstaller...");
            string? selfPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(selfPath) && File.Exists(selfPath))
            {
                ValidateNoReparsePointInHierarchy(installDir, uninstallerPath, opt.IsJapanese);
                if (!string.Equals(Path.GetFullPath(selfPath), Path.GetFullPath(uninstallerPath), StringComparison.OrdinalIgnoreCase))
                {
                    string stagedUninst = Path.Combine(stageDir, "FTPDX_Uninstaller.exe");
                    File.Copy(selfPath, stagedUninst, overwrite: true);
                    BackupOrMarkNew("FTPDX_Uninstaller.exe", uninstallerPath);
                    File.Move(stagedUninst, uninstallerPath, overwrite: true);
                }
                try { totalBytes += new FileInfo(uninstallerPath).Length; } catch { }
            }

            string manifestPath = Path.Combine(installDir, "install_manifest.txt");
            ValidateNoReparsePointInHierarchy(installDir, manifestPath, opt.IsJapanese);
            string tmpManifest = Path.Combine(stageDir, "install_manifest.txt");
            File.WriteAllLines(tmpManifest, installedFiles, new UTF8Encoding(false));
            BackupOrMarkNew("install_manifest.txt", manifestPath);
            File.Move(tmpManifest, manifestPath, overwrite: true);

            txRecord.TotalBytes = totalBytes;
            txRecord.State = InstallTransactionState.Committed;
            WriteTransactionRecordStrict(txMarkerPath, txRecord);

            // P2-12: Windows 登録と一時領域清掃を共通メソッドで実行
            var shortcutWarnings = ExecuteWindowsRegistrationAndCleanup(installDir, txRecord, txMarkerPath, reportProgress);

            if (shortcutWarnings.Count > 0)
            {
                reportProgress(100, opt.IsJapanese
                    ? $"インストール完了（一部ショートカット作成警告: {string.Join(" / ", shortcutWarnings)}）"
                    : $"Installation completed with shortcut warning: {string.Join(" / ", shortcutWarnings)}");
            }
            else
            {
                reportProgress(100, opt.IsJapanese ? "インストールが完了しました。" : "Installation completed.");
            }
            return installDir;
        }
        catch (Exception installEx)
        {
            if (txRecord.State is InstallTransactionState.Committed or InstallTransactionState.Registering or InstallTransactionState.CleanupPending)
            {
                TryDeleteDirectoryRecursive(stageDir);
                throw;
            }

            // P1-03 / P2-10: 通常例外時も共通の厳格検証付きロールバックを実行
            ExecuteVerifiedRollback(installDir, txRecord, opt.IsJapanese, out var rollbackErrors);
            TryDeleteDirectoryRecursive(stageDir);
            if (Directory.Exists(stageDir)) rollbackErrors.Add($"Could not delete staging dir: {stageDir}");

            if (rollbackErrors.Count > 0)
            {
                txRecord.State = InstallTransactionState.RollbackFailed;
                try { WriteTransactionRecordStrict(txMarkerPath, txRecord); } catch { }
                string rbDetail = string.Join(Environment.NewLine, rollbackErrors.Take(6));
                throw new IOException(opt.IsJapanese
                    ? $"インストールに失敗し、旧バージョンの一部復元にも失敗しました。旧ファイルは削除せず以下に保持されています:\n{rollbackDir}\n\n原因: {installEx.Message}\n復元失敗項目:\n{rbDetail}"
                    : $"Installation failed and partial rollback failed. Original files were preserved at:\n{rollbackDir}\n\nCause: {installEx.Message}\nRollback errors:\n{rbDetail}",
                    installEx);
            }

            TryDeleteDirectoryRecursive(rollbackDir);
            TryDeleteFile(txMarkerPath);
            if (!installDirExisted) TryDeleteEmptyDirectory(installDir);
            throw;
        }
    }

    /// <summary>
    /// FTPDX を安全にアンインストールする（ユーザーが置いた無関係なファイルは絶対に削除しない）。
    /// 自身の遅延削除が必要な場合は呼び出し元へ通知し、完了ダイアログ終了直前に実行する。
    /// </summary>
    public static UninstallOutcome Uninstall(string installDir, bool removeUserData, bool isJapanese, Action<string> statusCallback)
    {
        return ExecuteWithSetupLock(isJapanese, () => UninstallCore(installDir, removeUserData, isJapanese, statusCallback));
    }

    private static UninstallOutcome UninstallCore(string installDir, bool removeUserData, bool isJapanese, Action<string> statusCallback)
    {
        string fullInstallDir = Path.GetFullPath(installDir);

        if (IsAppRunningInDirectory(fullInstallDir))
        {
            throw new IOException(isJapanese
                ? "FTPDX が現在起動中です。FTPDX を終了してからアンインストールを再実行してください。"
                : "FTPDX is currently running. Please close FTPDX before uninstalling.");
        }

        // P1-03: ポータブル版など別パスの FTPDX が起動中は共有ユーザーデータ(%AppData%\FTPDX)の削除を禁止
        if (removeUserData && IsAnyFtpdxProcessRunning())
        {
            throw new IOException(isJapanese
                ? "ポータブル版を含む別の FTPDX が現在起動中です。共有ユーザーデータや復旧ジャーナルを保護するため、すべての FTPDX を終了してからアンインストールを再実行してください。"
                : "Another FTPDX instance (such as a portable edition) is currently running. Please close all FTPDX windows before deleting shared user data.");
        }

        // P2-11: アンインストール前に未完了インストールを検査し、必ず安全に修復・完結させてから削除へ進む
        if (Directory.Exists(fullInstallDir))
        {
            ValidateNoReparsePointInHierarchy(fullInstallDir, fullInstallDir, isJapanese);
            CleanupVerifiedOrphanedTxTempFilesUnlocked(fullInstallDir, isJapanese);
            if (File.Exists(Path.Combine(fullInstallDir, "._ftpdx_tx.json")))
            {
                statusCallback(isJapanese ? "未完了のインストール記録を修復中..." : "Recovering incomplete installation transaction...");
                RecoverIncompleteTransactionUnlocked(fullInstallDir, isJapanese, (_, msg) => statusCallback(msg));
                if (File.Exists(Path.Combine(fullInstallDir, "._ftpdx_tx.json")))
                {
                    throw new IOException(isJapanese
                        ? "未完了インストール記録の完了処理が終わらなかったためアンインストールを中止しました。"
                        : "Aborted uninstall because the incomplete installation transaction marker could not be finalized.");
                }
            }
        }

        string trackedDesktopLnk = DesktopShortcutPath;
        string trackedStartMenuDir = StartMenuFolderPath;
        try
        {
            if (WinIntegration.GetUninstallRegistryString("FTPDX_DesktopShortcut") is string dl && !string.IsNullOrWhiteSpace(dl))
                trackedDesktopLnk = dl;
            if (WinIntegration.GetUninstallRegistryString("FTPDX_StartMenuDir") is string sm && !string.IsNullOrWhiteSpace(sm))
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
            "THIRD_PARTY_NOTICES.md",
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
                    string trimmed = line.Trim();
                    // P2-12: 破損・改変されたマニフェストから無関係なユーザーファイルが削除されないよう配布ファイル許可リストで厳格検証
                    if (!string.IsNullOrWhiteSpace(trimmed) &&
                        !trimmed.Equals("install_manifest.txt", StringComparison.OrdinalIgnoreCase) &&
                        !trimmed.Equals("FTPDX_Uninstaller.exe", StringComparison.OrdinalIgnoreCase) &&
                        IsAllowedFtpdxDistributionRelativePath(trimmed))
                    {
                        filesToDelete.Add(trimmed);
                    }
                }
            }
            catch { }
        }

        if (Directory.Exists(fullInstallDir))
        {
            ValidateNoReparsePointInHierarchy(fullInstallDir, fullInstallDir, isJapanese);
        }

        string fullRootWithSep = fullInstallDir.EndsWith(Path.DirectorySeparatorChar)
            ? fullInstallDir
            : fullInstallDir + Path.DirectorySeparatorChar;

        var failedDeletes = new List<string>();
        foreach (string rel in filesToDelete)
        {
            try
            {
                if (!IsAllowedFtpdxDistributionRelativePath(rel)) continue;
                string fullFile = Path.GetFullPath(Path.Combine(fullInstallDir, rel));
                if (!fullFile.StartsWith(fullRootWithSep, StringComparison.OrdinalIgnoreCase)) continue;
                ValidateNoReparsePointInHierarchy(fullInstallDir, fullFile, isJapanese);
                if (!TryDeleteFileChecked(fullFile, out string? delErr) && !string.IsNullOrEmpty(delErr))
                {
                    failedDeletes.Add(delErr);
                }
            }
            catch (Exception ex)
            {
                failedDeletes.Add($"{rel}: {ex.Message}");
            }
        }

        TryDeleteEmptyDirectory(Path.Combine(fullInstallDir, "lang"));

        bool preservedRecoveryJournal = false;
        string preservedRecoveryInfo = "";

        if (removeUserData && Directory.Exists(UserDataDir))
        {
            statusCallback(isJapanese ? "ユーザー設定・ブックマークを削除中（復旧ジャーナル保護確認）..." : "Removing user settings and bookmarks (checking recovery journal)...");
            try
            {
                // P1-02 / P1-03 / P2-11:
                // ・復旧ジャーナル Mutex と所有権マップ Mutex の両方を固定順序で取得
                // ・ディレクトリ全体の再帰削除(Directory.Delete(..., true))を廃止し、保護対象外ファイルのみを個別削除したうえで
                //   空フォルダになった場合のみ TryDeleteEmptyDirectory(UserDataDir) を実行する（新規生成された WAL 等を絶対破壊しない）
                ExecuteWithRecoveryJournalLock(() => ExecuteWithDownloadOwnershipLock(() =>
                {
                    if (IsAnyFtpdxProcessRunning())
                    {
                        throw new IOException(isJapanese
                            ? "別の FTPDX インスタンスが起動されたため共有ユーザーデータの削除を中止しました。"
                            : "Another FTPDX instance started; aborting shared user data deletion.");
                    }

                    ValidateNoReparsePointInHierarchy(UserDataDir, UserDataDir, isJapanese);
                    var recCheck = CheckPendingRecoveryJournalUnlocked(isJapanese);
                    bool anyProtectedSafetyArtifact = HasAnyProtectedSafetyDataFiles(UserDataDir);

                    if (recCheck.HasUnresolvedOrUnreadableJournal || anyProtectedSafetyArtifact)
                    {
                        preservedRecoveryJournal = true;
                        preservedRecoveryInfo = !string.IsNullOrWhiteSpace(recCheck.WarningMessage)
                            ? recCheck.WarningMessage
                            : (isJapanese
                                ? "安全のため復旧ジャーナルおよびダウンロード所有権保護データは削除せず %AppData%\\FTPDX 配下に保持されました。"
                                : "Recovery journal and download ownership protection files were preserved safely under %AppData%\\FTPDX.");
                    }

                    foreach (string f in Directory.GetFiles(UserDataDir))
                    {
                        string leaf = Path.GetFileName(f);
                        if (IsProtectedSafetyDataFileName(leaf))
                        {
                            preservedRecoveryJournal = true;
                            continue;
                        }
                        ValidateNoReparsePointInHierarchy(UserDataDir, f, isJapanese);
                        if (!TryDeleteFileChecked(f, out string? err) && !string.IsNullOrEmpty(err))
                        {
                            failedDeletes.Add(err);
                        }
                    }
                    foreach (string sub in Directory.GetDirectories(UserDataDir))
                    {
                        ValidateNoReparsePointInHierarchy(UserDataDir, sub, isJapanese);
                        TryDeleteDirectoryRecursive(sub);
                    }

                    // 保護ファイルが 1 件も残っておらず完全に空になった場合のみフォルダ自体を削除
                    TryDeleteEmptyDirectory(UserDataDir);
                    return true;
                }));
            }
            catch (Exception ex)
            {
                failedDeletes.Add($"%AppData%\\FTPDX: {ex.Message}");
            }
        }

        // P2-15: 主要ファイルの削除に失敗した場合は、install_manifest.txt・FTPDX_Uninstaller.exe・Windowsアプリ一覧登録をすべて維持して再実行可能にする
        if (failedDeletes.Count > 0)
        {
            string details = string.Join(Environment.NewLine, failedDeletes.Take(6));
            throw new IOException(isJapanese
                ? $"一部のファイルを削除できなかったためアンインストールを完了できませんでした（アンインストーラーとアプリ一覧の登録は維持されています）:\n{details}"
                : $"Uninstallation incomplete because some files could not be deleted (uninstaller and Windows Apps & Features entry preserved):\n{details}");
        }

        string uninstallerExe = Path.Combine(fullInstallDir, "FTPDX_Uninstaller.exe");
        string? selfPath = !string.IsNullOrWhiteSpace(ProcessPathOverrideForTest)
            ? ProcessPathOverrideForTest
            : Environment.ProcessPath;
        bool runningFromInstalledUninstaller = !string.IsNullOrWhiteSpace(selfPath) &&
            string.Equals(Path.GetFullPath(selfPath), Path.GetFullPath(uninstallerExe), StringComparison.OrdinalIgnoreCase);

        // P2-07: インストール済みアンインストーラー自身から実行されている場合は、
        // install_manifest.txt や Windows アプリ一覧登録を削除する「前」に SHA-256 署名付き退避メタデータを永続保存する。
        // これにより途中強制終了しても、固定名 FTPDX_Uninstaller.exe を暗号学的ハッシュ照合で安全復旧・再インストール可能にする。
        string? preparedDeferredMeta = null;
        string? preparedDeferredExe = null;
        if (runningFromInstalledUninstaller && File.Exists(uninstallerExe))
        {
            if (!TryPrepareDeferredCleanupMetadata(uninstallerExe, fullInstallDir, out preparedDeferredMeta, out preparedDeferredExe) ||
                string.IsNullOrWhiteSpace(preparedDeferredMeta) ||
                string.IsNullOrWhiteSpace(preparedDeferredExe))
            {
                throw new IOException(isJapanese
                    ? "アンインストーラーの安全な復旧メタデータを作成できなかったため、アンインストール完了処理を中止しました（インストール記録とアプリ一覧登録は維持されています）。"
                    : "Could not create signed recovery metadata for the uninstaller; finalizing uninstall was aborted (manifest and Apps & Features entry preserved).");
            }
            UninstallStepHookForTest?.Invoke("after_deferred_meta");
        }

        // 全主要ファイルの削除完了（および必要時の署名付き復旧メタデータ永続化）を確認した後に、マニフェスト・登録を削除
        if (File.Exists(manifestPath) && !TryDeleteFileChecked(manifestPath, out string? mErr) && !string.IsNullOrEmpty(mErr))
        {
            if (!string.IsNullOrWhiteSpace(preparedDeferredMeta)) TryDeleteFile(preparedDeferredMeta);
            throw new IOException(isJapanese
                ? $"インストール記録ファイル(install_manifest.txt)を削除できませんでした: {mErr}"
                : $"Could not remove install_manifest.txt: {mErr}");
        }
        UninstallStepHookForTest?.Invoke("after_manifest_delete");

        if (!runningFromInstalledUninstaller && File.Exists(uninstallerExe))
        {
            if (!TryDeleteFileChecked(uninstallerExe, out string? uErr) && !string.IsNullOrEmpty(uErr))
            {
                throw new IOException(isJapanese
                    ? $"アンインストーラーを削除できませんでした（アプリ一覧の登録は維持されています）: {uErr}"
                    : $"Could not remove FTPDX_Uninstaller.exe (Apps & Features entry preserved): {uErr}");
            }
        }

        WinIntegration.DeleteUninstallEntry();
        UninstallStepHookForTest?.Invoke("after_registry_delete");

        if (!runningFromInstalledUninstaller)
        {
            TryDeleteEmptyDirectory(fullInstallDir);
            return new UninstallOutcome(false, uninstallerExe, fullInstallDir, preservedRecoveryJournal, preservedRecoveryInfo);
        }

        // P2-04 / P2-07: 既に永続化済みの署名付きメタデータに対応する一意退避名へ改名する。
        // 移動に失敗した場合でも、マニフェスト・登録削除済みのため署名付きメタデータは保持し、次回再インストール時のSHA-256検証清掃を可能にする。
        if (!string.IsNullOrWhiteSpace(preparedDeferredExe) &&
            TryMoveUninstallerToStagedTarget(uninstallerExe, preparedDeferredExe, out string? stagedCleanupTarget) &&
            !string.IsNullOrWhiteSpace(stagedCleanupTarget))
        {
            return new UninstallOutcome(true, stagedCleanupTarget, fullInstallDir, preservedRecoveryJournal, preservedRecoveryInfo);
        }

        string manualWarning = isJapanese
            ? $"アンインストーラー本体 ({uninstallerExe}) の自動退避に失敗したため、安全のため遅延削除を中止しました。画面を閉じた後に手動で削除してください。"
            : $"Could not stage the uninstaller ({uninstallerExe}) safely for deferred cleanup. To prevent interfering with reinstalls, please delete it manually after closing this window.";
        return new UninstallOutcome(false, uninstallerExe, fullInstallDir, preservedRecoveryJournal, preservedRecoveryInfo, manualWarning);
    }

    /// <summary>
    /// プロセス終了直前に呼び出し、環境変数経由の固定 PowerShell スクリプトで自身と空フォルダを安全削除する。
    /// ・一時 .cmd ファイルを生成しない（%TEMP% TOCTOU 根絶）
    /// ・パス文字列をコマンドラインへ結合しない（&amp; | ^ ! ) 等のコマンドインジェクション完全防止）
    /// ・空フォルダのみ削除（他ファイルは絶対に削除しない）
    /// </summary>
    /// <summary>
    /// v2.6.20: インストール完了後の FTPDX.exe 起動用 ProcessStartInfo を構築する。
    /// インストーラーが管理者昇格 (UAC) で実行されていた場合、そのまま子プロセスを起動すると
    /// FTPDX.exe も管理者権限を継承し、通常権限の Windows エクスプローラーからのドラッグ＆ドロップが
    /// Windows UIPI により遮断されるため、explorer.exe 経由で通常ユーザー権限として起動する。
    /// </summary>
    public static ProcessStartInfo BuildPostInstallLaunchStartInfo(
        string exePath,
        string installDir,
        bool isElevated,
        string? explorerExeOverride = null)
    {
        string fullExe = Path.GetFullPath(exePath);
        if (isElevated)
        {
            string explorerExe = !string.IsNullOrWhiteSpace(explorerExeOverride)
                ? explorerExeOverride!
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!File.Exists(explorerExe)) explorerExe = "explorer.exe";
            var psi = new ProcessStartInfo(explorerExe)
            {
                UseShellExecute = false,
                WorkingDirectory = installDir
            };
            psi.ArgumentList.Add(fullExe);
            return psi;
        }

        return new ProcessStartInfo(fullExe)
        {
            WorkingDirectory = installDir,
            UseShellExecute = true
        };
    }

    public static void ScheduleSelfCleanupAfterExit(string uninstallerExe, string installDir)
    {
        // P2-04: 一意退避名 (._ftpdx_del_<32hex>.exe) 以外の固定パスに対する遅延削除は安全のため絶対に起動しない
        if (string.IsNullOrWhiteSpace(uninstallerExe) || !MatchesDeferredCleanupExeName(uninstallerExe))
        {
            return;
        }

        try
        {
            string tempDir = Path.GetTempPath();
            string psExe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe");
            if (!File.Exists(psExe)) psExe = "powershell.exe";

            string fixedCleanupScript = BuildDeferredCleanupPowerShellScript();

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
            string fullStagedExe = Path.GetFullPath(uninstallerExe);
            string fullStagedMeta = Path.Combine(Path.GetDirectoryName(fullStagedExe) ?? "", Path.GetFileNameWithoutExtension(fullStagedExe) + ".json");
            psi.Environment["FTPDX_CLEANUP_EXE"] = fullStagedExe;
            psi.Environment["FTPDX_CLEANUP_META"] = fullStagedMeta;
            psi.Environment["FTPDX_CLEANUP_DIR"] = Path.GetFullPath(installDir);
            psi.Environment["FTPDX_SETUP_MUTEX"] = SetupProcessMutexName;

            Process.Start(psi);
        }
        catch { }
    }

    private static void SetWindowsStartup(bool enabled, string exePath)
    {
        WinIntegration.SetStartupCommand(enabled && !string.IsNullOrWhiteSpace(exePath) ? $"\"{exePath}\"" : null);
    }

    private static void RegisterUninstallEntry(
        string installDir,
        string installedExe,
        string uninstallerPath,
        long totalBytes,
        string desktopLnk,
        string startMenuDir)
    {
        WinIntegration.RegisterUninstallEntry(installDir, installedExe, uninstallerPath, totalBytes, desktopLnk, startMenuDir);
    }

    private static void CreateShortcutSafeSta(
        string shortcutPath,
        string targetPath,
        string arguments,
        string workingDir,
        string description,
        string iconPath)
    {
        WinIntegration.CreateShortcut(shortcutPath, targetPath, arguments, workingDir, description, iconPath);
    }

    private static void ValidateNoReparsePointInHierarchy(string rootDir, string targetPath, bool isJapanese)
    {
        string fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullTarget = Path.GetFullPath(targetPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string rootWithSep = fullRoot + Path.DirectorySeparatorChar;

        if (!string.Equals(fullTarget, fullRoot, StringComparison.OrdinalIgnoreCase) &&
            !fullTarget.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Path escapes root directory: {targetPath}");
        }

        // P1-05: 指定ルートより上の親階層も含め、ドライブルート／UNC共有ルートから対象パスまで全階層を検証する
        string? fsRoot = Path.GetPathRoot(fullTarget);
        if (string.IsNullOrWhiteSpace(fsRoot))
        {
            throw new IOException($"Cannot resolve filesystem root for: {fullTarget}");
        }

        string current = fsRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string remainder = fullTarget[fsRoot.Length..];
        foreach (string seg in remainder.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = current.EndsWith(':') ? $"{current}{Path.DirectorySeparatorChar}{seg}" : Path.Combine(current, seg);
            FileAttributes attrs;
            try
            {
                // P2-14: Directory.Exists/File.Exists を使わず直接属性取得を試行し、アクセス拒否等による検証スキップを防止
                attrs = File.GetAttributes(current);
            }
            catch (FileNotFoundException)
            {
                // まだ作成されていない新規パスは安全に以降チェック終了
                break;
            }
            catch (DirectoryNotFoundException)
            {
                break;
            }
            catch (Exception ex)
            {
                throw new IOException(isJapanese
                    ? $"パスの属性を確認できないため操作を中止しました: {current} ({ex.Message})"
                    : $"Cannot verify path attributes; operation blocked: {current} ({ex.Message})", ex);
            }

            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException(isJapanese
                    ? $"シンボリックリンク／ジャンクション経由のファイル操作をブロックしました: {current}"
                    : $"Blocked operation through symbolic link/junction: {current}");
            }
        }
    }

    private static bool TryDeleteFileChecked(string path, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return true;
        try
        {
            File.Delete(path);
            return !File.Exists(path);
        }
        catch (Exception ex)
        {
            error = $"{Path.GetFileName(path)}: {ex.Message}";
            return false;
        }
    }

    private static void TryDeleteDirectoryRecursive(string dirPath)
    {
        try
        {
            if (Directory.Exists(dirPath))
            {
                var attrs = File.GetAttributes(dirPath);
                Directory.Delete(dirPath, recursive: (attrs & FileAttributes.ReparsePoint) == 0);
            }
        }
        catch { }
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
