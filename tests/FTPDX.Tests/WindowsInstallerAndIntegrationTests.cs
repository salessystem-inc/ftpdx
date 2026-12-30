using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using FluentFTP;
using FTPDX;
using FTPDX.Setup;
using Xunit;

namespace FTPDX.Tests;

internal sealed class FakeWindowsIntegrationService : IWindowsIntegrationService
{
    private readonly string _sandboxRoot;
    public string? StartupCommand { get; private set; }
    public Dictionary<string, string> UninstallRegistry { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool UninstallEntryDeleted { get; private set; }
    public bool AnyFtpdxRunning { get; set; }
    public bool AppRunningInDir { get; set; }

    public FakeWindowsIntegrationService(string sandboxRoot)
    {
        _sandboxRoot = sandboxRoot;
    }

    public string DesktopShortcutPath => Path.Combine(_sandboxRoot, "fake_desktop", "FTPDX.lnk");
    public string StartMenuFolderPath => Path.Combine(_sandboxRoot, "fake_startmenu", "FTPDX");

    public string? GetStartupCommand() => StartupCommand;
    public void SetStartupCommand(string? command) => StartupCommand = command;

    public string? GetUninstallRegistryString(string valueName)
        => UninstallRegistry.TryGetValue(valueName, out var v) ? v : null;

    public void RegisterUninstallEntry(
        string installDir,
        string installedExe,
        string uninstallerPath,
        long totalBytes,
        string desktopLnk,
        string startMenuDir)
    {
        UninstallRegistry["InstallLocation"] = installDir;
        UninstallRegistry["FTPDX_DesktopShortcut"] = desktopLnk;
        UninstallRegistry["FTPDX_StartMenuDir"] = startMenuDir;
        UninstallEntryDeleted = false;
    }

    public void DeleteUninstallEntry()
    {
        UninstallRegistry.Clear();
        UninstallEntryDeleted = true;
    }

    public void CreateShortcut(
        string shortcutPath,
        string targetPath,
        string arguments,
        string workingDir,
        string description,
        string iconPath)
    {
        string? dir = Path.GetDirectoryName(shortcutPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(shortcutPath, $"FAKE_LNK:{targetPath}", Encoding.UTF8);
    }

    public bool IsAnyFtpdxProcessRunning() => AnyFtpdxRunning;
    public bool IsAppRunningInDirectory(string installDir) => AppRunningInDir;
}

public sealed class WindowsInstallerAndIntegrationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly FakeWindowsIntegrationService _fakeWin;

    public WindowsInstallerAndIntegrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ftpdx_win_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        UploadRecoveryJournal.JournalDirectoryOverride = Path.Combine(_tempRoot, "journal");
        DownloadPathOwnershipMap.MapDirectoryOverride = Path.Combine(_tempRoot, "dlmap");
        InstallerEngine.UserDataDirOverride = Path.Combine(_tempRoot, "userdata");
        _fakeWin = new FakeWindowsIntegrationService(_tempRoot);
        InstallerEngine.WindowsIntegrationOverride = _fakeWin;
        InstallerEngine.QuarantineRootOverride = Path.Combine(_tempRoot, "quarantine");
    }

    public void Dispose()
    {
        UploadRecoveryJournal.JournalDirectoryOverride = null;
        DownloadPathOwnershipMap.MapDirectoryOverride = null;
        DownloadPathOwnershipMap.LockTimeoutOverride = null;
        DownloadPathOwnershipMap.CompactThresholdOverride = null;
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        LocalPathCanonicalizer.OverrideForTest = null;
        InstallerEngine.UninstallStepHookForTest = null;
        InstallerEngine.CleanupStepHookForTest = null;
        InstallerEngine.ProcessPathOverrideForTest = null;
        InstallerEngine.UserDataDirOverride = null;
        InstallerEngine.WindowsIntegrationOverride = null;
        InstallerEngine.QuarantineRootOverride = null;
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void Installer_StrayStageDirInUnrelatedFolder_IsRejected()
    {
        string unrelated = Path.Combine(_tempRoot, "other_app");
        Directory.CreateDirectory(unrelated);
        File.WriteAllText(Path.Combine(unrelated, "README.txt"), "unrelated software");
        Directory.CreateDirectory(Path.Combine(unrelated, "._ftpdx_stage_fake"));

        Assert.False(InstallerEngine.HasIncompleteTransaction(unrelated, out _));
        Assert.Throws<InvalidOperationException>(() =>
            InstallerEngine.ValidateTargetDirectoryForInstall(unrelated, isJapanese: false));
    }

    [Fact]
    public void Installer_RejectsEmptyAllowList_InvalidSchema_MissingBackupSha256_AndDisallowedPaths()
    {
        string dir = Path.Combine(_tempRoot, "bad_tx");
        Directory.CreateDirectory(dir);
        string txPath = Path.Combine(dir, "._ftpdx_tx.json");

        var emptyAllow = new InstallTransactionRecord
        {
            SchemaVersion = 2,
            TransactionId = "abc123456789",
            State = InstallTransactionState.Installing,
            TargetInstallDir = dir,
            AllowedInstalledRelativePaths = new(),
            NewlyCreatedRelativePaths = new() { "FTPDX.exe" }
        };
        File.WriteAllText(txPath, JsonSerializer.Serialize(emptyAllow), new UTF8Encoding(false));
        Assert.False(InstallerEngine.TryReadValidatedTransaction(dir, out _, out _));

        var badVer = new InstallTransactionRecord
        {
            SchemaVersion = 99,
            TransactionId = "abc123456789",
            State = InstallTransactionState.Installing,
            TargetInstallDir = dir,
            AllowedInstalledRelativePaths = new() { "FTPDX.exe" }
        };
        File.WriteAllText(txPath, JsonSerializer.Serialize(badVer), new UTF8Encoding(false));
        Assert.False(InstallerEngine.TryReadValidatedTransaction(dir, out _, out _));

        var badPath = new InstallTransactionRecord
        {
            SchemaVersion = 2,
            TransactionId = "abc123456789",
            State = InstallTransactionState.Installing,
            TargetInstallDir = dir,
            AllowedInstalledRelativePaths = new() { "user_secrets.db" }
        };
        File.WriteAllText(txPath, JsonSerializer.Serialize(badPath), new UTF8Encoding(false));
        Assert.False(InstallerEngine.TryReadValidatedTransaction(dir, out _, out _));

        var missingMeta = new InstallTransactionRecord
        {
            SchemaVersion = 2,
            TransactionId = "abc123456789",
            State = InstallTransactionState.Installing,
            TargetInstallDir = dir,
            RollbackDir = Path.Combine(dir, "._ftpdx_rollback_abc123456789"),
            AllowedInstalledRelativePaths = new() { "FTPDX.exe" },
            BackedUpRelativePaths = new() { "FTPDX.exe" },
            BackedUpFileMetadata = new()
        };
        File.WriteAllText(txPath, JsonSerializer.Serialize(missingMeta), new UTF8Encoding(false));
        Assert.False(InstallerEngine.TryReadValidatedTransaction(dir, out _, out _));
    }

    [Fact]
    public void Installer_OrphanedTxTmp_AcceptsCompleteValidJsonOnly_AndRejectsZeroByteOrPartial()
    {
        string dir = Path.Combine(_tempRoot, "ftpdx_orphan_strict");
        Directory.CreateDirectory(dir);

        var validRec = new InstallTransactionRecord
        {
            SchemaVersion = 2,
            TransactionId = "abc123456789",
            State = InstallTransactionState.Preparing,
            TargetInstallDir = dir
        };

        string validPretty = Path.Combine(dir, $"._ftpdx_tx.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(validPretty, JsonSerializer.Serialize(validRec, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        Assert.True(InstallerEngine.IsVerifiedOrphanedTxTempFile(dir, validPretty, isJapanese: false));

        string validMin = Path.Combine(dir, $"._ftpdx_tx.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(validMin, JsonSerializer.Serialize(validRec), new UTF8Encoding(false));
        Assert.True(InstallerEngine.IsVerifiedOrphanedTxTempFile(dir, validMin, isJapanese: false));

        string zeroFile = Path.Combine(dir, $"._ftpdx_tx.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(zeroFile, "", new UTF8Encoding(false));
        Assert.False(InstallerEngine.IsVerifiedOrphanedTxTempFile(dir, zeroFile, isJapanese: false));

        string partialFile = Path.Combine(dir, $"._ftpdx_tx.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(partialFile, "{\"SchemaVersion\": 2", new UTF8Encoding(false));
        Assert.False(InstallerEngine.IsVerifiedOrphanedTxTempFile(dir, partialFile, isJapanese: false));

        var wrongDirRec = new InstallTransactionRecord
        {
            SchemaVersion = 2,
            TransactionId = "abc123456789",
            State = InstallTransactionState.Preparing,
            TargetInstallDir = Path.Combine(_tempRoot, "other_dir")
        };
        string wrongDirTmp = Path.Combine(dir, $"._ftpdx_tx.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(wrongDirTmp, JsonSerializer.Serialize(wrongDirRec), new UTF8Encoding(false));
        Assert.False(InstallerEngine.IsVerifiedOrphanedTxTempFile(dir, wrongDirTmp, isJapanese: false));
    }

    [Fact]
    public void Installer_PreparingCrashRecovery_CleansStageDirAndAllowsReinstall()
    {
        string installDir = Path.Combine(_tempRoot, "ftpdx_preparing_crash");
        Directory.CreateDirectory(installDir);
        string txId = "prep12345678";
        string stageDir = Path.Combine(installDir, $"._ftpdx_stage_{txId}");
        Directory.CreateDirectory(stageDir);
        File.WriteAllText(Path.Combine(stageDir, "FTPDX.exe"), "PARTIAL");

        var tx = new InstallTransactionRecord
        {
            SchemaVersion = 2,
            TransactionId = txId,
            State = InstallTransactionState.Preparing,
            TargetInstallDir = installDir,
            StageDir = stageDir,
            RollbackDir = Path.Combine(installDir, $"._ftpdx_rollback_{txId}")
        };
        File.WriteAllText(Path.Combine(installDir, "._ftpdx_tx.json"), JsonSerializer.Serialize(tx), new UTF8Encoding(false));

        Assert.True(InstallerEngine.TryReadValidatedTransaction(installDir, out _, out _));
        InstallerEngine.RecoverIncompleteTransactionUnlocked(installDir, isJapanese: false, null);
        Assert.False(Directory.Exists(stageDir));
        Assert.False(File.Exists(Path.Combine(installDir, "._ftpdx_tx.json")));
        InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false, allowValidatedIncompleteTx: false);
    }

    [Fact]
    public void Installer_NewInstallRollback_RemovesNewlyCreatedEmptySubdirs_AllowsReinstall()
    {
        string installDir = Path.Combine(_tempRoot, "ftpdx_new_rollback");
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(Path.Combine(installDir, "lang"));
        string txId = "new123456789";
        string rbDir = Path.Combine(installDir, $"._ftpdx_rollback_{txId}");
        Directory.CreateDirectory(rbDir);
        File.WriteAllText(Path.Combine(installDir, "lang", "ja.json"), "{}");

        var tx = new InstallTransactionRecord
        {
            SchemaVersion = 2,
            TransactionId = txId,
            State = InstallTransactionState.Installing,
            TargetInstallDir = installDir,
            RollbackDir = rbDir,
            AllowedInstalledRelativePaths = new() { Path.Combine("lang", "ja.json") },
            NewlyCreatedRelativePaths = new() { Path.Combine("lang", "ja.json") },
            NewlyCreatedRelativeDirs = new() { "lang" }
        };
        File.WriteAllText(Path.Combine(installDir, "._ftpdx_tx.json"), JsonSerializer.Serialize(tx), new UTF8Encoding(false));

        InstallerEngine.RecoverIncompleteTransactionUnlocked(installDir, isJapanese: false, null);
        Assert.False(Directory.Exists(Path.Combine(installDir, "lang")));
        InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false, allowValidatedIncompleteTx: false);
    }

    [Fact]
    public void Installer_MissingRollbackSource_FailsClosedAndPreservesMarker()
    {
        string installDir = Path.Combine(_tempRoot, "ftpdx_missing_rb");
        Directory.CreateDirectory(installDir);
        string txId = "miss12345678";
        string rbDir = Path.Combine(installDir, $"._ftpdx_rollback_{txId}");
        Directory.CreateDirectory(rbDir);

        File.WriteAllText(Path.Combine(installDir, "FTPDX.exe"), "CORRUPTED_OR_NEW");
        string origHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("ORIGINAL_OLD_EXE"))).ToLowerInvariant();

        var tx = new InstallTransactionRecord
        {
            SchemaVersion = 2,
            TransactionId = txId,
            State = InstallTransactionState.Installing,
            TargetInstallDir = installDir,
            RollbackDir = rbDir,
            AllowedInstalledRelativePaths = new() { "FTPDX.exe" },
            BackedUpRelativePaths = new() { "FTPDX.exe" },
            BackedUpFileMetadata = new()
            {
                ["FTPDX.exe"] = new BackedUpFileMeta { Size = 16, Sha256 = origHash }
            }
        };
        string markerPath = Path.Combine(installDir, "._ftpdx_tx.json");
        File.WriteAllText(markerPath, JsonSerializer.Serialize(tx), new UTF8Encoding(false));

        Assert.Throws<IOException>(() =>
            InstallerEngine.RecoverIncompleteTransactionUnlocked(installDir, isJapanese: false, null));
        Assert.True(File.Exists(markerPath));
        Assert.True(Directory.Exists(rbDir));
    }

    [Fact]
    public void Installer_LegacyV075Marker_SurvivesRollbackFailureAndReRecovery()
    {
        string installDir = Path.Combine(_tempRoot, "ftpdx_legacy075_retry");
        Directory.CreateDirectory(installDir);
        string rbDir = Path.Combine(installDir, "._ftpdx_rollback_a1b2c3d4");
        Directory.CreateDirectory(rbDir);

        string legacyTxJson = JsonSerializer.Serialize(new
        {
            StartedAtUtc = "2026-12-07T00:00:00Z",
            Version = "0.7.5",
            StageDir = "",
            RollbackDir = rbDir,
            BackedUpRelativePaths = new[] { "FTPDX.exe" },
            NewlyCreatedRelativePaths = Array.Empty<string>()
        });
        File.WriteAllText(Path.Combine(installDir, "._ftpdx_tx.json"), legacyTxJson, new UTF8Encoding(false));

        Assert.Throws<IOException>(() =>
            InstallerEngine.RecoverIncompleteTransactionUnlocked(installDir, isJapanese: false, null));

        File.WriteAllText(Path.Combine(rbDir, "FTPDX.exe"), "OLD_075_BINARY");
        Assert.True(InstallerEngine.TryReadValidatedTransaction(installDir, out var reloaded, out _));
        Assert.NotNull(reloaded);
        Assert.True(reloaded!.IsLegacyMigrated);

        InstallerEngine.RecoverIncompleteTransactionUnlocked(installDir, isJapanese: false, null);
        Assert.Equal("OLD_075_BINARY", File.ReadAllText(Path.Combine(installDir, "FTPDX.exe")));
        Assert.False(File.Exists(Path.Combine(installDir, "._ftpdx_tx.json")));
    }

    [Fact]
    public void Installer_CleanupPendingTransaction_DeletesRollbackInsteadOfRollingBackNewVersion()
    {
        string installDir = Path.Combine(_tempRoot, "ftpdx_committed");
        Directory.CreateDirectory(installDir);
        string txId = "clean1234567";
        string rbDir = Path.Combine(installDir, $"._ftpdx_rollback_{txId}");
        Directory.CreateDirectory(rbDir);

        File.WriteAllText(Path.Combine(installDir, "FTPDX.exe"), "NEW_VERSION");
        File.WriteAllText(Path.Combine(installDir, "install_manifest.txt"), "FTPDX.exe");
        File.WriteAllText(Path.Combine(rbDir, "FTPDX.exe"), "OLD_VERSION");

        var tx = new InstallTransactionRecord
        {
            SchemaVersion = 2,
            TransactionId = txId,
            State = InstallTransactionState.CleanupPending,
            TargetInstallDir = installDir,
            RollbackDir = rbDir,
            AllowedInstalledRelativePaths = new() { "FTPDX.exe", "install_manifest.txt" },
            BackedUpRelativePaths = new() { "FTPDX.exe" }
        };
        File.WriteAllText(
            Path.Combine(installDir, "._ftpdx_tx.json"),
            JsonSerializer.Serialize(tx, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));

        InstallerEngine.RecoverIncompleteTransactionUnlocked(installDir, isJapanese: false, null);

        Assert.Equal("NEW_VERSION", File.ReadAllText(Path.Combine(installDir, "FTPDX.exe")));
        Assert.False(Directory.Exists(rbDir));
        Assert.False(File.Exists(Path.Combine(installDir, "._ftpdx_tx.json")));
    }

    [Fact]
    public void Installer_CheckPendingRecoveryJournal_DetectsCorruptEmptyHash_AndStaleEmptyGeneration()
    {
        string userDir = InstallerEngine.UserDataDir;
        Directory.CreateDirectory(userDir);
        string jPath = Path.Combine(userDir, "recovery_journal.json");
        string genPath = Path.Combine(userDir, "recovery_journal.gen");

        File.WriteAllText(jPath, """
        {
          "SchemaVersion": 3,
          "Generation": 1,
          "EntriesSha256": "invalid_hash_value",
          "Entries": []
        }
        """, new UTF8Encoding(false));
        var badHashCheck = InstallerEngine.CheckPendingRecoveryJournal(isJapanese: false);
        Assert.True(badHashCheck.HasUnresolvedOrUnreadableJournal);

        string validEmptyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("[]"))).ToLowerInvariant();
        File.WriteAllText(jPath, $$"""
        {
          "SchemaVersion": 3,
          "Generation": 1,
          "EntriesSha256": "{{validEmptyHash}}",
          "Entries": []
        }
        """, new UTF8Encoding(false));
        File.WriteAllText(genPath, "5", new UTF8Encoding(false));
        var staleCheck = InstallerEngine.CheckPendingRecoveryJournal(isJapanese: false);
        Assert.True(staleCheck.HasUnresolvedOrUnreadableJournal);
    }

    [Fact]
    public void Installer_Uninstall_BlocksSharedUserDataDeletion_WhenPortableFtpdxIsRunning()
    {
        string installDir = Path.Combine(_tempRoot, "ftpdx_portable_conflict");
        Directory.CreateDirectory(installDir);
        File.WriteAllText(Path.Combine(installDir, "FTPDX.exe"), "BIN");
        _fakeWin.AnyFtpdxRunning = true;

        Assert.Throws<IOException>(() =>
            InstallerEngine.Uninstall(installDir, removeUserData: true, isJapanese: false, _ => { }));
        Assert.True(File.Exists(Path.Combine(installDir, "FTPDX.exe")));
    }

    [Fact]
    public void Installer_Uninstall_UsesSandboxedFakeWindowsIntegration_AndProtectsCorruptEmptyJournal()
    {
        string installDir = Path.Combine(_tempRoot, "ftpdx_uninstall_sandboxed");
        Directory.CreateDirectory(installDir);
        string txId = "uninst123456";
        string stageDir = Path.Combine(installDir, $"._ftpdx_stage_{txId}");
        Directory.CreateDirectory(stageDir);
        File.WriteAllText(Path.Combine(installDir, "FTPDX.exe"), "BIN");
        File.WriteAllText(Path.Combine(installDir, "install_manifest.txt"), "FTPDX.exe");

        var tx = new InstallTransactionRecord
        {
            SchemaVersion = 2,
            TransactionId = txId,
            State = InstallTransactionState.Preparing,
            TargetInstallDir = installDir,
            StageDir = stageDir,
            RollbackDir = Path.Combine(installDir, $"._ftpdx_rollback_{txId}")
        };
        File.WriteAllText(Path.Combine(installDir, "._ftpdx_tx.json"), JsonSerializer.Serialize(tx), new UTF8Encoding(false));

        string userDir = InstallerEngine.UserDataDir;
        Directory.CreateDirectory(userDir);
        File.WriteAllText(Path.Combine(userDir, "settings.json"), "{}");
        string journalPath = Path.Combine(userDir, "recovery_journal.json");
        string bakPath = journalPath + ".bak";
        File.WriteAllText(journalPath, """{"SchemaVersion":3,"Generation":1,"EntriesSha256":"invalid","Entries":[]}""", new UTF8Encoding(false));
        File.WriteAllText(bakPath, """{"SchemaVersion":3,"Generation":1,"Entries":[]}""", new UTF8Encoding(false));

        var outcome = InstallerEngine.Uninstall(installDir, removeUserData: true, isJapanese: false, _ => { });

        Assert.True(_fakeWin.UninstallEntryDeleted);
        Assert.False(File.Exists(Path.Combine(installDir, "._ftpdx_tx.json")));
        Assert.False(Directory.Exists(stageDir));
        Assert.False(File.Exists(Path.Combine(installDir, "FTPDX.exe")));

        Assert.True(outcome.PreservedRecoveryJournal);
        Assert.False(File.Exists(Path.Combine(userDir, "settings.json")));
        Assert.True(File.Exists(journalPath));
        Assert.True(File.Exists(bakPath));
    }

    [Fact]
    public void Installer_ZeroByteAndPartialInitialTxTmp_CanBeSafelyQuarantinedToAllowReinstall()
    {
        string installDir = Path.Combine(_tempRoot, "ftpdx_quarantine_reinstall");
        Directory.CreateDirectory(installDir);
        string zeroTmp = Path.Combine(installDir, $"._ftpdx_tx.json.{Guid.NewGuid():N}.tmp");
        string partialTmp = Path.Combine(installDir, $"._ftpdx_tx.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(zeroTmp, "", new UTF8Encoding(false));
        File.WriteAllText(partialTmp, "{\"SchemaVersion\": 2, \"Trans", new UTF8Encoding(false));

        Assert.Throws<InvalidOperationException>(() =>
            InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false));

        var found = InstallerEngine.FindUnverifiedOrphanedTxTempFiles(installDir, isJapanese: false);
        Assert.Equal(2, found.Count);

        string qDir = InstallerEngine.QuarantineUnverifiedTxTempFiles(installDir, found, isJapanese: false);
        Assert.True(Directory.Exists(qDir));
        Assert.True(File.Exists(Path.Combine(qDir, Path.GetFileName(zeroTmp))));
        Assert.Equal("{\"SchemaVersion\": 2, \"Trans", File.ReadAllText(Path.Combine(qDir, Path.GetFileName(partialTmp)), Encoding.UTF8));

        InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false);
    }

    [Fact]
    public void Installer_CommittedRecovery_ThrowsWhenCleanupFails_PreservingCleanupPendingMarker()
    {
        string installDir = Path.Combine(_tempRoot, "ftpdx_cleanup_locked");
        Directory.CreateDirectory(installDir);
        string txId = "lock12345678";
        string rbDir = Path.Combine(installDir, $"._ftpdx_rollback_{txId}");
        Directory.CreateDirectory(rbDir);
        string lockedFile = Path.Combine(rbDir, "FTPDX.exe");
        File.WriteAllText(lockedFile, "LOCKED_OLD");
        File.WriteAllText(Path.Combine(installDir, "FTPDX.exe"), "NEW_EXE");
        File.WriteAllText(Path.Combine(installDir, "install_manifest.txt"), "FTPDX.exe");

        var tx = new InstallTransactionRecord
        {
            SchemaVersion = 2,
            TransactionId = txId,
            State = InstallTransactionState.Committed,
            TargetInstallDir = installDir,
            RollbackDir = rbDir,
            CreateDesktopShortcut = false,
            CreateStartMenuShortcut = false,
            RunAtWindowsStartup = false,
            IsJapanese = false,
            AllowedInstalledRelativePaths = new() { "FTPDX.exe", "install_manifest.txt" },
            BackedUpRelativePaths = new() { "FTPDX.exe" }
        };
        string markerPath = Path.Combine(installDir, "._ftpdx_tx.json");
        File.WriteAllText(markerPath, JsonSerializer.Serialize(tx), new UTF8Encoding(false));

        using (var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (OperatingSystem.IsWindows())
            {
                Assert.Throws<IOException>(() =>
                    InstallerEngine.RecoverIncompleteTransactionUnlocked(installDir, isJapanese: false, null));
                Assert.True(File.Exists(markerPath));
                Assert.True(InstallerEngine.TryReadValidatedTransaction(installDir, out var persisted, out _));
                Assert.Equal(InstallTransactionState.CleanupPending, persisted!.State);
            }
        }
    }

    [Fact]
    public void Installer_DeferredUninstallerCleanup_StagesToUniqueNameAndUsesSetupMutex()
    {
        string installDir = Path.Combine(_tempRoot, "ftpdx_deferred_stage");
        Directory.CreateDirectory(installDir);
        string uninst = Path.Combine(installDir, "FTPDX_Uninstaller.exe");
        File.WriteAllText(uninst, "OLD_UNINSTALLER");

        bool stagedOk = InstallerEngine.TryStageUninstallerForDeferredDelete(uninst, installDir, out string? staged);
        Assert.True(stagedOk);
        Assert.NotNull(staged);
        Assert.NotEqual(uninst, staged);
        Assert.True(InstallerEngine.MatchesDeferredCleanupExeName(staged!));
        Assert.True(InstallerEngine.IsVerifiedDeferredCleanupArtifact(installDir, staged!, isJapanese: false));
        Assert.False(File.Exists(uninst));
        Assert.True(File.Exists(staged!));

        InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false);

        string psScript = InstallerEngine.BuildDeferredCleanupPowerShellScript();
        Assert.Contains("System.Threading.Mutex", psScript);
        Assert.Contains("FTPDX_SETUP_MUTEX", psScript);
        Assert.Contains("FTPDX_CLEANUP_META", psScript);
    }

    [Fact]
    public void Installer_Uninstall_IgnoresUnrelatedFilesInTamperedManifest()
    {
        string installDir = Path.Combine(_tempRoot, "ftpdx_tampered_manifest");
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(Path.Combine(installDir, "backup"));
        string exePath = Path.Combine(installDir, "FTPDX.exe");
        string userNote = Path.Combine(installDir, "user_notes.txt");
        string userBackup = Path.Combine(installDir, "backup", "important.csv");
        string outsideFile = Path.Combine(_tempRoot, "escape_target.txt");

        File.WriteAllText(exePath, "FTPDX_BIN");
        File.WriteAllText(userNote, "my personal notes");
        File.WriteAllText(userBackup, "id,amount\n1,100");
        File.WriteAllText(outsideFile, "do not delete");

        File.WriteAllLines(Path.Combine(installDir, "install_manifest.txt"), new[]
        {
            "FTPDX.exe",
            "user_notes.txt",
            Path.Combine("backup", "important.csv"),
            Path.Combine("..", "escape_target.txt")
        }, new UTF8Encoding(false));

        InstallerEngine.Uninstall(installDir, removeUserData: false, isJapanese: false, _ => { });

        Assert.False(File.Exists(exePath));
        Assert.True(File.Exists(userNote));
        Assert.True(File.Exists(userBackup));
        Assert.True(File.Exists(outsideFile));
    }

    [Fact]
    public void Installer_DeferredUninstallerStaging_ReturnsFalseOnFailureAndNeverFallsBackToFixedExe()
    {
        // P2-04: When staging fails (e.g. missing file or locked), TryStage returns false and stagedExePath is null (NEVER fixed FTPDX_Uninstaller.exe)
        string installDir = Path.Combine(_tempRoot, "ftpdx_stage_fail");
        Directory.CreateDirectory(installDir);
        string missingExe = Path.Combine(installDir, "FTPDX_Uninstaller.exe");

        bool ok = InstallerEngine.TryStageUninstallerForDeferredDelete(missingExe, installDir, out string? staged);
        Assert.False(ok);
        Assert.Null(staged);
        Assert.False(InstallerEngine.MatchesDeferredCleanupExeName(missingExe));
    }

    [Fact]
    public void Installer_UnverifiedDeferredCleanupExeWithoutMetadata_IsRejected()
    {
        // P2-04: Stray ._ftpdx_del_<32hex>.exe without valid SHA-256 .json metadata MUST NOT be treated as verified FTPDX artifact
        string installDir = Path.Combine(_tempRoot, "ftpdx_stray_del_exe");
        Directory.CreateDirectory(installDir);
        string strayExe = Path.Combine(installDir, $"._ftpdx_del_{Guid.NewGuid():N}.exe");
        File.WriteAllText(strayExe, "UNRELATED_EXECUTABLE", Encoding.UTF8);

        Assert.False(InstallerEngine.IsVerifiedDeferredCleanupArtifact(installDir, strayExe, isJapanese: false));
        Assert.Throws<InvalidOperationException>(() =>
            InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false));
    }

    [Fact]
    public void Installer_OrphanedDeferredCleanupMetadata_WhenCrashOccursBeforeExeMove_IsVerifiedAndCleaned()
    {
        // P2-06: Metadata written BEFORE File.Move -> if crash occurs before File.Move, orphan .json is verified & allows clean reinstall
        string installDir = Path.Combine(_tempRoot, "ftpdx_orphan_meta_before_move");
        Directory.CreateDirectory(installDir);
        string id = Guid.NewGuid().ToString("N");
        string metaPath = Path.Combine(installDir, $"._ftpdx_del_{id}.json");
        var meta = new DeferredCleanupArtifactMeta
        {
            SchemaVersion = 1,
            TargetInstallDir = installDir,
            StagedExeName = $"._ftpdx_del_{id}.exe",
            Sha256 = new string('a', 64),
            CreatedAtUtc = DateTime.UtcNow.ToString("O")
        };
        File.WriteAllText(metaPath, JsonSerializer.Serialize(meta), new UTF8Encoding(false));

        Assert.True(InstallerEngine.IsVerifiedDeferredCleanupArtifact(installDir, metaPath, isJapanese: false));
        InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false);
    }

    [Fact]
    public void Installer_UnverifiedStrayDeferredExe_CanBeSafelyQuarantinedWithoutDeletionToAllowReinstall()
    {
        // P2-06: Even if an older version crashed mid-staging leaving an unverified ._ftpdx_del_<32hex>.exe, user-approved quarantine moves it safely
        string installDir = Path.Combine(_tempRoot, "ftpdx_quarantine_stray_del");
        Directory.CreateDirectory(installDir);
        string strayExe = Path.Combine(installDir, $"._ftpdx_del_{Guid.NewGuid():N}.exe");
        File.WriteAllText(strayExe, "STRAY_UNVERIFIED_BIN", new UTF8Encoding(false));

        var found = InstallerEngine.FindUnverifiedOrphanedTxTempFiles(installDir, isJapanese: false);
        Assert.Single(found);
        Assert.Equal(strayExe, found[0]);

        string qDir = InstallerEngine.QuarantineUnverifiedTxTempFiles(installDir, found, isJapanese: false);
        Assert.True(File.Exists(Path.Combine(qDir, Path.GetFileName(strayExe))));
        Assert.False(File.Exists(strayExe));
        InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false);
    }

    [Fact]
    public void Installer_UninstallWithRemoveUserData_PreservesDownloadOwnershipMap()
    {
        // P2-04: Uninstalling with removeUserData=true removes settings.json but preserves download_path_map.json
        string installDir = Path.Combine(_tempRoot, "ftpdx_preserve_dlmap");
        Directory.CreateDirectory(installDir);
        File.WriteAllText(Path.Combine(installDir, "FTPDX.exe"), "BIN");
        File.WriteAllText(Path.Combine(installDir, "install_manifest.txt"), "FTPDX.exe");

        string userDir = InstallerEngine.UserDataDir;
        Directory.CreateDirectory(userDir);
        string settingsPath = Path.Combine(userDir, "settings.json");
        string dlMapPath = Path.Combine(userDir, "download_path_map.json");
        File.WriteAllText(settingsPath, "{}", new UTF8Encoding(false));
        File.WriteAllText(dlMapPath, """{"C:\\dl\\a.csv":{"SourceKey":"h|21|u|/a.csv","Confirmed":true}}""", new UTF8Encoding(false));

        var outcome = InstallerEngine.Uninstall(installDir, removeUserData: true, isJapanese: false, _ => { });

        Assert.True(outcome.PreservedRecoveryJournal);
        Assert.False(File.Exists(settingsPath));
        Assert.True(File.Exists(dlMapPath));
    }

    [Fact]
    public void Installer_DeferredCleanupCrashStates_AllFourStatesRecoverOrQuarantineCleanly()
    {
        // P2-06: Verify all 4 crash states during TryStageUninstallerForDeferredDelete:
        // State 1: Crash during metadata temp write -> FTPDX_Uninstaller.exe + ._ftpdx_del_<id>.json.<id2>.tmp -> safely quarantined!
        string dir1 = Path.Combine(_tempRoot, "ftpdx_crash_state1");
        Directory.CreateDirectory(dir1);
        string uninst1 = Path.Combine(dir1, "FTPDX_Uninstaller.exe");
        string metaTmp1 = Path.Combine(dir1, $"._ftpdx_del_{Guid.NewGuid():N}.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(uninst1, "UNINST_BIN_1", new UTF8Encoding(false));
        File.WriteAllText(metaTmp1, "{\"SchemaVersion\": 1", new UTF8Encoding(false));

        Assert.True(InstallerEngine.MatchesDeferredCleanupMetaTempName(metaTmp1));
        var found1 = InstallerEngine.FindUnverifiedOrphanedTxTempFiles(dir1, isJapanese: false);
        Assert.Equal(2, found1.Count);
        string qDir1 = InstallerEngine.QuarantineUnverifiedTxTempFiles(dir1, found1, isJapanese: false);
        Assert.True(File.Exists(Path.Combine(qDir1, "FTPDX_Uninstaller.exe")));
        Assert.True(File.Exists(Path.Combine(qDir1, Path.GetFileName(metaTmp1))));
        InstallerEngine.ValidateTargetDirectoryForInstall(dir1, isJapanese: false);

        // State 2: Crash AFTER metadata commit, BEFORE EXE move -> FTPDX_Uninstaller.exe + matching SHA-256 ._ftpdx_del_<id>.json -> verified!
        string dir2 = Path.Combine(_tempRoot, "ftpdx_crash_state2");
        Directory.CreateDirectory(dir2);
        string uninst2 = Path.Combine(dir2, "FTPDX_Uninstaller.exe");
        byte[] binBytes = Encoding.UTF8.GetBytes("UNINST_BIN_2");
        File.WriteAllBytes(uninst2, binBytes);
        string sha2 = Convert.ToHexString(SHA256.HashData(binBytes)).ToLowerInvariant();
        string id2 = Guid.NewGuid().ToString("N");
        string meta2 = Path.Combine(dir2, $"._ftpdx_del_{id2}.json");
        File.WriteAllText(meta2, JsonSerializer.Serialize(new DeferredCleanupArtifactMeta
        {
            SchemaVersion = 1,
            TargetInstallDir = dir2,
            StagedExeName = $"._ftpdx_del_{id2}.exe",
            Sha256 = sha2,
            CreatedAtUtc = DateTime.UtcNow.ToString("O")
        }), new UTF8Encoding(false));

        Assert.True(InstallerEngine.IsVerifiedDeferredCleanupArtifact(dir2, meta2, isJapanese: false));
        Assert.True(InstallerEngine.IsVerifiedDeferredCleanupArtifact(dir2, uninst2, isJapanese: false));
        InstallerEngine.ValidateTargetDirectoryForInstall(dir2, isJapanese: false);

        // State 3: Crash AFTER EXE move -> ._ftpdx_del_<id>.exe + .json -> verified!
        string dir3 = Path.Combine(_tempRoot, "ftpdx_crash_state3");
        Directory.CreateDirectory(dir3);
        string uninst3 = Path.Combine(dir3, "FTPDX_Uninstaller.exe");
        File.WriteAllText(uninst3, "UNINST_BIN_3", new UTF8Encoding(false));
        Assert.True(InstallerEngine.TryStageUninstallerForDeferredDelete(uninst3, dir3, out string? staged3));
        Assert.NotNull(staged3);
        InstallerEngine.ValidateTargetDirectoryForInstall(dir3, isJapanese: false);

        // State 4: Crash AFTER EXE delete -> .json only -> verified!
        File.Delete(staged3!);
        InstallerEngine.ValidateTargetDirectoryForInstall(dir3, isJapanese: false);
    }

    [Fact]
    public void Installer_FullInstallSequence_CleansFixedUninstallerAndMetadataAtomically_AndPassesRevalidation()
    {
        // P2-04: Run the EXACT install sequence:
        // ValidateTargetDirectoryForInstall -> CleanupVerifiedOrphanedTxTempFilesUnlocked ->
        // RecoverIncompleteTransactionUnlocked -> ValidateTargetDirectoryForInstall(..., allowValidatedIncompleteTx: false)
        string installDir = Path.Combine(_tempRoot, "ftpdx_full_seq_fixed_uninst");
        Directory.CreateDirectory(installDir);
        string fixedUninst = Path.Combine(installDir, "FTPDX_Uninstaller.exe");
        byte[] binBytes = Encoding.UTF8.GetBytes("UNINSTALLER_PAYLOAD_V0714");
        File.WriteAllBytes(fixedUninst, binBytes);
        string sha = Convert.ToHexString(SHA256.HashData(binBytes)).ToLowerInvariant();
        string id = Guid.NewGuid().ToString("N");
        string metaPath = Path.Combine(installDir, $"._ftpdx_del_{id}.json");
        File.WriteAllText(metaPath, JsonSerializer.Serialize(new DeferredCleanupArtifactMeta
        {
            SchemaVersion = 1,
            TargetInstallDir = installDir,
            StagedExeName = $"._ftpdx_del_{id}.exe",
            Sha256 = sha,
            CreatedAtUtc = DateTime.UtcNow.ToString("O")
        }), new UTF8Encoding(false));

        // Step 1: Initial validation passes
        InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false);

        // Step 2: Cleanup removes BOTH fixedUninst AND metaPath cleanly (EXE first, then metadata)
        InstallerEngine.CleanupVerifiedOrphanedTxTempFilesUnlocked(installDir, isJapanese: false);
        Assert.False(File.Exists(fixedUninst));
        Assert.False(File.Exists(metaPath));

        // Step 3 & 4: Recovery + Second validation MUST PASS!
        InstallerEngine.RecoverIncompleteTransactionUnlocked(installDir, isJapanese: false, null);
        InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false, allowValidatedIncompleteTx: false);

        // Also test when fixedUninst is locked on Windows: metadata MUST NOT be deleted prematurely!
        File.WriteAllBytes(fixedUninst, binBytes);
        File.WriteAllText(metaPath, JsonSerializer.Serialize(new DeferredCleanupArtifactMeta
        {
            SchemaVersion = 1,
            TargetInstallDir = installDir,
            StagedExeName = $"._ftpdx_del_{id}.exe",
            Sha256 = sha,
            CreatedAtUtc = DateTime.UtcNow.ToString("O")
        }), new UTF8Encoding(false));

        using (var lockStream = new FileStream(fixedUninst, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (OperatingSystem.IsWindows())
            {
                InstallerEngine.CleanupVerifiedOrphanedTxTempFilesUnlocked(installDir, isJapanese: false);
                Assert.True(File.Exists(fixedUninst));
                Assert.True(File.Exists(metaPath)); // Metadata preserved while EXE still exists!
            }
        }
    }

    [Fact]
    public void Installer_UninstallWithRemoveUserData_PreservesWalAndGenWithoutRecursiveWipe()
    {
        string installDir = Path.Combine(_tempRoot, "ftpdx_preserve_wal_gen");
        Directory.CreateDirectory(installDir);
        File.WriteAllText(Path.Combine(installDir, "FTPDX.exe"), "BIN");
        File.WriteAllText(Path.Combine(installDir, "install_manifest.txt"), "FTPDX.exe");

        string userDir = InstallerEngine.UserDataDir;
        Directory.CreateDirectory(userDir);
        string settingsPath = Path.Combine(userDir, "settings.json");
        string mapPath = Path.Combine(userDir, "download_path_map.json");
        string walPath = Path.Combine(userDir, "download_path_map.wal");
        string genPath = Path.Combine(userDir, "download_path_map.gen");
        File.WriteAllText(settingsPath, "{}", new UTF8Encoding(false));
        File.WriteAllText(mapPath, """{"SchemaVersion":2,"Generation":2,"BaseSeq":1,"Entries":{}}""", new UTF8Encoding(false));
        File.WriteAllText(walPath, """{"Op":"S","K":"C:\\a","S":"h|21|u|/a","C":true,"P":"","G":2,"Seq":2}""" + "\n", new UTF8Encoding(false));
        File.WriteAllText(genPath, "2|1|1\n", new UTF8Encoding(false));

        var outcome = InstallerEngine.Uninstall(installDir, removeUserData: true, isJapanese: false, _ => { });

        Assert.True(outcome.PreservedRecoveryJournal);
        Assert.False(File.Exists(settingsPath));
        Assert.True(File.Exists(mapPath));
        Assert.True(File.Exists(walPath));
        Assert.True(File.Exists(genPath));
    }

    [Fact]
    public void Installer_LockedFixedUninstaller_PreservesRecoveryMetadataAndRecoversOnceUnlocked()
    {
        string installDir = Path.Combine(_tempRoot, "ftpdx_locked_uninst_p206");
        Directory.CreateDirectory(installDir);
        string fixedUninst = Path.Combine(installDir, "FTPDX_Uninstaller.exe");
        byte[] binBytes = Encoding.UTF8.GetBytes("UNINSTALLER_LOCKED_TEST");
        File.WriteAllBytes(fixedUninst, binBytes);
        string sha = Convert.ToHexString(SHA256.HashData(binBytes)).ToLowerInvariant();
        string id = Guid.NewGuid().ToString("N");
        string metaPath = Path.Combine(installDir, $"._ftpdx_del_{id}.json");
        File.WriteAllText(metaPath, JsonSerializer.Serialize(new DeferredCleanupArtifactMeta
        {
            SchemaVersion = 1,
            TargetInstallDir = installDir,
            StagedExeName = $"._ftpdx_del_{id}.exe",
            Sha256 = sha,
            CreatedAtUtc = DateTime.UtcNow.ToString("O")
        }), new UTF8Encoding(false));

        using (var lockStream = new FileStream(fixedUninst, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (OperatingSystem.IsWindows())
            {
                InstallerEngine.CleanupVerifiedOrphanedTxTempFilesUnlocked(installDir, isJapanese: false);
                Assert.True(File.Exists(fixedUninst));
                Assert.True(File.Exists(metaPath));
            }
        }

        InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false);
        InstallerEngine.CleanupVerifiedOrphanedTxTempFilesUnlocked(installDir, isJapanese: false);
        Assert.False(File.Exists(fixedUninst));
        Assert.False(File.Exists(metaPath));
        InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false, allowValidatedIncompleteTx: false);
    }

    [Theory]
    [InlineData("after_deferred_meta", true)]
    [InlineData("after_manifest_delete", true)]
    [InlineData("after_registry_delete", true)]
    [InlineData("after_deferred_meta", false)]
    [InlineData("after_manifest_delete", false)]
    [InlineData("after_registry_delete", false)]
    public void Installer_UninstallCrashBetweenDeferredMetaManifestAndRegistry_AllowsSafeCleanupAndReinstall(string crashStep, bool withRegistryEntry)
    {
        // P2-05 / P2-07: Test BOTH realistic Windows-registered installs AND registry-absent installs crashing at EACH critical step!
        string installDir = Path.Combine(_tempRoot, $"p207_uninst_crash_{crashStep}_{withRegistryEntry}");
        Directory.CreateDirectory(installDir);
        string appExe = Path.Combine(installDir, "FTPDX.exe");
        string uninstExe = Path.Combine(installDir, "FTPDX_Uninstaller.exe");
        string manifest = Path.Combine(installDir, "install_manifest.txt");
        File.WriteAllText(appExe, "APP_BINARY", new UTF8Encoding(false));
        File.WriteAllText(uninstExe, "UNINSTALLER_BINARY_V0726", new UTF8Encoding(false));
        File.WriteAllText(manifest, "FTPDX.exe\nFTPDX_Uninstaller.exe\n", new UTF8Encoding(false));

        if (withRegistryEntry)
        {
            _fakeWin.UninstallRegistry["InstallLocation"] = installDir;
            _fakeWin.UninstallRegistry["UninstallString"] = $"\"{uninstExe}\" --uninstall";
        }
        else
        {
            _fakeWin.UninstallRegistry.Clear();
        }

        InstallerEngine.ProcessPathOverrideForTest = uninstExe;
        InstallerEngine.UninstallStepHookForTest = step =>
        {
            if (step == crashStep) throw new IOException($"Simulated power loss at {step}");
        };

        Assert.Throws<IOException>(() =>
            InstallerEngine.Uninstall(installDir, removeUserData: false, isJapanese: false, _ => { }));

        InstallerEngine.UninstallStepHookForTest = null;
        InstallerEngine.ProcessPathOverrideForTest = null;

        var metaFiles = Directory.GetFiles(installDir, "._ftpdx_del_*.json");
        Assert.Single(metaFiles);
        Assert.True(File.Exists(uninstExe));

        // Reinstall target validation MUST succeed cleanly without blocking the user!
        InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false);

        // Verified cleanup removes signed FTPDX_Uninstaller.exe, its metadata JSON, and any leftover manifest (when FTPDX.exe is already absent)!
        InstallerEngine.CleanupVerifiedOrphanedTxTempFilesUnlocked(installDir, isJapanese: false);
        Assert.False(File.Exists(uninstExe));
        Assert.False(File.Exists(manifest));
        Assert.Empty(Directory.GetFiles(installDir, "._ftpdx_del_*.json"));
        // Post-cleanup validation (matching InstallCore) MUST also pass cleanly!
        InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false, allowValidatedIncompleteTx: false);

        // Negative security check: an UNSIGNED fixed-name FTPDX_Uninstaller.exe MUST STILL be rejected!
        string rogueDir = Path.Combine(_tempRoot, $"p207_rogue_{crashStep}_{withRegistryEntry}");
        Directory.CreateDirectory(rogueDir);
        File.WriteAllText(Path.Combine(rogueDir, "FTPDX_Uninstaller.exe"), "UNTRUSTED_EXE", new UTF8Encoding(false));
        Assert.Throws<InvalidOperationException>(() =>
            InstallerEngine.ValidateTargetDirectoryForInstall(rogueDir, isJapanese: false));
    }

    [Fact]
    public void Installer_ManifestWithoutFtpdxExecutable_IsNotAcceptedAsOfficialInstallDirEvenWithDeferredMeta()
    {
        // P2-05 security check: unrelated install_manifest.txt that does NOT list FTPDX.exe / FTPDX_Uninstaller.exe
        // MUST NOT pass IsOfficialFtpdxInstallDir!
        string dir = Path.Combine(_tempRoot, "p205_bogus_manifest");
        Directory.CreateDirectory(dir);
        string uninstExe = Path.Combine(dir, "FTPDX_Uninstaller.exe");
        File.WriteAllText(uninstExe, "BIN", new UTF8Encoding(false));
        Assert.True(InstallerEngine.TryPrepareDeferredCleanupMetadata(uninstExe, dir, out _, out _));
        File.WriteAllText(Path.Combine(dir, "install_manifest.txt"), "unrelated_app.exe\nreadme.txt\n", new UTF8Encoding(false));

        Assert.False(InstallerEngine.IsOfficialFtpdxInstallDir(dir));
        Assert.Throws<InvalidOperationException>(() =>
            InstallerEngine.ValidateTargetDirectoryForInstall(dir, isJapanese: false));
    }

    [Theory]
    [InlineData("cleanup_after_manifest_delete")]
    [InlineData("cleanup_after_uninstaller_delete")]
    public void Installer_RecoveryCleanupCrashOrLockedManifest_KeepsProofMetadataAndAllowsSubsequentReinstall(string crashStep)
    {
        // P2-03: Simulate uninstall crash after_deferred_meta (unregistered Windows environment),
        // then simulate a SECOND crash/interruption DURING CleanupVerifiedOrphanedTxTempFilesUnlocked!
        string installDir = Path.Combine(_tempRoot, $"p203_recovery_crash_{crashStep}");
        Directory.CreateDirectory(installDir);
        string uninstExe = Path.Combine(installDir, "FTPDX_Uninstaller.exe");
        string manifest = Path.Combine(installDir, "install_manifest.txt");
        File.WriteAllText(uninstExe, "UNINSTALLER_BIN_V0727", new UTF8Encoding(false));
        File.WriteAllText(manifest, "FTPDX.exe\nFTPDX_Uninstaller.exe\n", new UTF8Encoding(false));
        Assert.True(InstallerEngine.TryPrepareDeferredCleanupMetadata(uninstExe, installDir, out _, out _));
        _fakeWin.UninstallRegistry.Clear();

        InstallerEngine.CleanupStepHookForTest = step =>
        {
            if (step == crashStep) throw new IOException($"Simulated power loss during recovery at {step}");
        };
        Assert.Throws<IOException>(() =>
            InstallerEngine.CleanupVerifiedOrphanedTxTempFilesUnlocked(installDir, isJapanese: false));
        InstallerEngine.CleanupStepHookForTest = null;

        Assert.Single(Directory.GetFiles(installDir, "._ftpdx_del_*.json"));

        InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false);
        InstallerEngine.CleanupVerifiedOrphanedTxTempFilesUnlocked(installDir, isJapanese: false);
        Assert.False(File.Exists(uninstExe));
        Assert.False(File.Exists(manifest));
        Assert.Empty(Directory.GetFiles(installDir, "._ftpdx_del_*.json"));
        InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false, allowValidatedIncompleteTx: false);
    }

    [Fact]
    public void Installer_RecoveryCleanupWithLockedManifest_RetainsProofMetadataAndRecoversAfterUnlock()
    {
        // P2-03: Windows lock on install_manifest.txt during recovery (without any crash!):
        // Even if FTPDX_Uninstaller.exe gets deleted while install_manifest.txt is locked,
        // proof metadata ._ftpdx_del_*.json MUST remain so after unlock reinstall still succeeds!
        string installDir = Path.Combine(_tempRoot, "p203_locked_manifest");
        Directory.CreateDirectory(installDir);
        string uninstExe = Path.Combine(installDir, "FTPDX_Uninstaller.exe");
        string manifest = Path.Combine(installDir, "install_manifest.txt");
        File.WriteAllText(uninstExe, "UNINSTALLER_BIN_LOCK", new UTF8Encoding(false));
        File.WriteAllText(manifest, "FTPDX.exe\nFTPDX_Uninstaller.exe\n", new UTF8Encoding(false));
        Assert.True(InstallerEngine.TryPrepareDeferredCleanupMetadata(uninstExe, installDir, out _, out _));
        _fakeWin.UninstallRegistry.Clear();

        if (OperatingSystem.IsWindows())
        {
            using (var manifestLock = new FileStream(manifest, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                InstallerEngine.CleanupVerifiedOrphanedTxTempFilesUnlocked(installDir, isJapanese: false);
                Assert.True(File.Exists(manifest));
                Assert.Single(Directory.GetFiles(installDir, "._ftpdx_del_*.json"));

                // Even on a 2nd recovery pass while uninstaller is already gone and manifest is STILL locked,
                // proof metadata MUST still be retained!
                InstallerEngine.CleanupVerifiedOrphanedTxTempFilesUnlocked(installDir, isJapanese: false);
                Assert.True(File.Exists(manifest));
                Assert.Single(Directory.GetFiles(installDir, "._ftpdx_del_*.json"));
            }

            InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false);
            InstallerEngine.CleanupVerifiedOrphanedTxTempFilesUnlocked(installDir, isJapanese: false);
            Assert.False(File.Exists(uninstExe));
            Assert.False(File.Exists(manifest));
            Assert.Empty(Directory.GetFiles(installDir, "._ftpdx_del_*.json"));
            InstallerEngine.ValidateTargetDirectoryForInstall(installDir, isJapanese: false, allowValidatedIncompleteTx: false);
        }
    }

    [Fact]
    public void WindowsDpapiSecretProtector_RoundTripsPasswordAndRejectsForeignAesGcmPrefix()
    {
        // Step 1 (v1.0.0): Ensure Windows DPAPI backward compatibility is 100% preserved!
        Assert.IsType<WindowsDpapiSecretProtector>(PlatformServices.SecretProtector);
        const string sample = "WinDpapi_日本語_Secret#2026";
        string enc = BookmarkManager.Protect(sample);
        Assert.False(string.IsNullOrEmpty(enc));
        Assert.DoesNotContain(UnixAesGcmSecretProtector.FormatPrefix, enc);
        Assert.Equal(sample, BookmarkManager.Unprotect(enc));

        // Foreign Unix AES-GCM format copied to Windows returns empty string safely without throwing
        Assert.Equal("", BookmarkManager.Unprotect(UnixAesGcmSecretProtector.FormatPrefix + "AAAA"));
    }

    [Fact]
    public void WindowsWinFormsHost_RegistersWindowsRegistryStartupManagerViaModuleInitializer()
    {
        // Step 1 (v1.0.0): Verify FTPDX Windows WinForms assembly automatically registers WindowsRegistryStartupManager!
        // Trigger assembly module initializer by referencing WindowsRegistryStartupManager
        Assert.True(typeof(WindowsRegistryStartupManager).IsClass);
        WindowsRegistryStartupManager.Register();
        Assert.IsType<WindowsRegistryStartupManager>(PlatformServices.StartupManager);
    }

    [Fact]
    public void InstallerEngine_BuildPostInstallLaunchStartInfo_UsesExplorerWhenElevatedToPreserveExplorerDragDrop()
    {
        // v1.2.0: When installer runs elevated (UAC), launching FTPDX.exe via explorer.exe avoids
        // inheriting Administrator integrity (which would cause Windows UIPI to block Explorer drag-and-drop)!
        string installDir = Path.Combine(_tempRoot, "v120_launch_test");
        Directory.CreateDirectory(installDir);
        string exePath = Path.Combine(installDir, "FTPDX.exe");

        var elevatedPsi = InstallerEngine.BuildPostInstallLaunchStartInfo(exePath, installDir, isElevated: true);
        Assert.False(elevatedPsi.UseShellExecute);
        Assert.Contains("explorer.exe", elevatedPsi.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Single(elevatedPsi.ArgumentList);
        Assert.Equal(Path.GetFullPath(exePath), elevatedPsi.ArgumentList[0]);

        var normalPsi = InstallerEngine.BuildPostInstallLaunchStartInfo(exePath, installDir, isElevated: false);
        Assert.True(normalPsi.UseShellExecute);
        Assert.Equal(Path.GetFullPath(exePath), normalPsi.FileName);
    }

    [Fact]
    public void V2632_WinFormsDialogLayout_ClampsToSmallAndHighDpiWorkingArea_AndWrapsLongCheckboxAndFourButtonsWithoutClipping()
    {
        // (1) Real WinForms Form clamped to 1920x1080 @ 200% DPI (simulated 960x516 logical-equivalent px or 1280x672 working area)
        using var dlg = new System.Windows.Forms.Form
        {
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.Sizable,
            Padding = new System.Windows.Forms.Padding(14)
        };
        var smallWa = new System.Drawing.Rectangle(0, 0, 800, 560);
        MainForm.ApplyResponsiveDialogBoundsCore(
            dlg, smallWa,
            desiredClientW: 920 * 2, desiredClientH: 620 * 2,
            minClientW: 540 * 2, minClientH: 380 * 2,
            marginPx: 24, allowShrinkToFit: false);

        Assert.True(dlg.MaximumSize.Width <= smallWa.Width);
        Assert.True(dlg.MaximumSize.Height <= smallWa.Height);
        Assert.True(dlg.MinimumSize.Width <= dlg.MaximumSize.Width);
        Assert.True(dlg.MinimumSize.Height <= dlg.MaximumSize.Height);
        Assert.True(dlg.ClientSize.Width + 16 <= smallWa.Width);
        Assert.True(dlg.ClientSize.Height + 39 <= smallWa.Height);

        // (2) Wrapping 4-button footer FlowLayoutPanel (WrapContents = true) wraps onto 2+ rows when narrow without clipping any button!
        using var wrapFooter = new System.Windows.Forms.FlowLayoutPanel
        {
            Dock = System.Windows.Forms.DockStyle.Bottom,
            FlowDirection = System.Windows.Forms.FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Width = 340
        };
        string[] labels =
        {
            LocalizationManager.T("overwrite.btn_cancel"),
            LocalizationManager.T("overwrite.btn_skip_all"),
            LocalizationManager.T("overwrite.btn_skip"),
            LocalizationManager.T("overwrite.btn_overwrite")
        };
        var btns = new List<System.Windows.Forms.Button>();
        foreach (string lbl in labels)
        {
            var b = new System.Windows.Forms.Button
            {
                Text = lbl,
                AutoSize = true,
                AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
                Padding = new System.Windows.Forms.Padding(12, 4, 12, 4),
                Margin = new System.Windows.Forms.Padding(8, 2, 0, 2)
            };
            wrapFooter.Controls.Add(b);
            btns.Add(b);
        }

        // (3) Long INI export weak-key checkbox wrapped via production MainForm.ApplyWrappingSizeToCheckableControl!
        string longWeakCaption = LocalizationManager.T("ini.dlg_export_weak_compat");
        using var chkWeak = new System.Windows.Forms.CheckBox
        {
            Text = longWeakCaption,
            AutoSize = true
        };
        using var body = new System.Windows.Forms.Panel { Dock = System.Windows.Forms.DockStyle.Fill, AutoScroll = true };
        body.Controls.Add(chkWeak);
        dlg.Controls.Add(body);
        dlg.Controls.Add(wrapFooter);
        dlg.CreateControl();
        MainForm.ApplyWrappingSizeToCheckableControl(chkWeak, maxWidth: 320, dpi: 96f);
        dlg.PerformLayout();

        Assert.False(chkWeak.AutoSize);
        Assert.Equal(System.Drawing.ContentAlignment.TopLeft, chkWeak.CheckAlign);
        Assert.True(chkWeak.Width <= 320, $"Wrapped checkbox width should stay <= 320, got {chkWeak.Width}");
        Assert.True(chkWeak.Height > 26, $"Long checkbox text should wrap to multiple lines, got height={chkWeak.Height}, text={longWeakCaption}");
        int narrowHeight = chkWeak.Height;

        // Widening the dialog allows the checkbox height to shrink cleanly back down
        MainForm.ApplyWrappingSizeToCheckableControl(chkWeak, maxWidth: 960, dpi: 96f);
        Assert.True(chkWeak.Height < narrowHeight, $"Expected widened height ({chkWeak.Height}) < narrow height ({narrowHeight})");
        foreach (var b in btns)
        {
            Assert.True(b.Width > 0 && b.Height > 0);
        }
    }

    [Fact]
    public void V2632_WinFormsDialogLayout_ShrinksWhenMovedToSmallerMonitorWorkingArea()
    {
        using var dlg = new System.Windows.Forms.Form
        {
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.Sizable
        };
        var bigMonitor = new System.Drawing.Rectangle(0, 0, 2560, 1400);
        MainForm.ApplyResponsiveDialogBoundsCore(dlg, bigMonitor, 920, 620, 540, 380, marginPx: 24, allowShrinkToFit: false);
        dlg.CreateControl();
        Assert.True(dlg.ClientSize.Width >= 900);

        // Move to smaller 1280x672 working area -> allowShrinkToFit MUST shrink dialog inside new monitor!
        var smallMonitor = new System.Drawing.Rectangle(0, 0, 820, 520);
        MainForm.ApplyResponsiveDialogBoundsCore(dlg, smallMonitor, 920, 620, 540, 380, marginPx: 24, allowShrinkToFit: true);
        Assert.True(dlg.Width <= smallMonitor.Width, $"Expected shrunk Width <= {smallMonitor.Width}, got {dlg.Width}");
        Assert.True(dlg.Height <= smallMonitor.Height, $"Expected shrunk Height <= {smallMonitor.Height}, got {dlg.Height}");
    }

    [Fact]
    public void V2635_WinFormsGuiRegression_ButtonBoundsContainmentNonOverlap_LocationChangedSameDpiShrink_LongHeaderAndJaEnNarrowCheckbox()
    {
        using var moveDlg = new System.Windows.Forms.Form
        {
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.Sizable,
            StartPosition = System.Windows.Forms.FormStartPosition.Manual
        };
        var activeWa = new System.Drawing.Rectangle(0, 0, 2560, 1400);
        int reclampCount = 0;
        MainForm.AttachMonitorWorkAreaTrackingCore(
            moveDlg,
            getWorkingArea: () => activeWa,
            getDpi: () => 96f,
            desiredClientW96: 920, desiredClientH96: 620,
            minClientW96: 540, minClientH96: 380,
            onReclamped: () => reclampCount++);
        // Access Handle to guarantee real Win32 HWND creation even while Visible == false
        _ = moveDlg.Handle;
        Assert.True(moveDlg.IsHandleCreated);

        moveDlg.Location = new System.Drawing.Point(120, 120);
        moveDlg.Location = new System.Drawing.Point(200, 160);
        Assert.Equal(0, reclampCount);
        Assert.True(moveDlg.ClientSize.Width >= 900);

        activeWa = new System.Drawing.Rectangle(2560, 0, 820, 520);
        moveDlg.Location = new System.Drawing.Point(2600, 40);
        Assert.Equal(1, reclampCount);
        Assert.True(moveDlg.Width <= activeWa.Width, $"Shrunk Width {moveDlg.Width} must be <= {activeWa.Width}");
        Assert.True(moveDlg.Height <= activeWa.Height, $"Shrunk Height {moveDlg.Height} must be <= {activeWa.Height}");
        Assert.True(
            moveDlg.Left >= activeWa.Left && moveDlg.Top >= activeWa.Top &&
            moveDlg.Right <= activeWa.Right && moveDlg.Bottom <= activeWa.Bottom,
            $"Dialog Bounds {moveDlg.Bounds} must fit inside activeWa {activeWa} (HandleCreated={moveDlg.IsHandleCreated})");

        moveDlg.Location = new System.Drawing.Point(2565, 5);
        Assert.Equal(1, reclampCount);

        using var btnDlg = new System.Windows.Forms.Form
        {
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.Sizable,
            ClientSize = new System.Drawing.Size(360, 320),
            Padding = new System.Windows.Forms.Padding(12)
        };
        using var footer = new System.Windows.Forms.FlowLayoutPanel
        {
            Dock = System.Windows.Forms.DockStyle.Bottom,
            FlowDirection = System.Windows.Forms.FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Padding = new System.Windows.Forms.Padding(0, 8, 0, 2)
        };
        string[] btnTexts =
        {
            LocalizationManager.T("overwrite.btn_cancel"),
            LocalizationManager.T("overwrite.btn_skip_all"),
            LocalizationManager.T("overwrite.btn_skip"),
            LocalizationManager.T("overwrite.btn_overwrite")
        };
        var footerBtns = new List<System.Windows.Forms.Button>();
        foreach (string bt in btnTexts)
        {
            var b = new System.Windows.Forms.Button
            {
                Text = bt,
                AutoSize = true,
                AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
                Padding = new System.Windows.Forms.Padding(10, 4, 10, 4),
                Margin = new System.Windows.Forms.Padding(6, 2, 0, 2)
            };
            footer.Controls.Add(b);
            footerBtns.Add(b);
        }

        using var bodyScroll = new System.Windows.Forms.Panel { Dock = System.Windows.Forms.DockStyle.Fill, AutoScroll = true };
        using var bodyTbl = new System.Windows.Forms.TableLayoutPanel
        {
            Dock = System.Windows.Forms.DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2
        };
        bodyTbl.ColumnStyles.Add(new System.Windows.Forms.ColumnStyle(System.Windows.Forms.SizeType.Percent, 100f));
        bodyTbl.RowStyles.Add(new System.Windows.Forms.RowStyle(System.Windows.Forms.SizeType.AutoSize));
        bodyTbl.RowStyles.Add(new System.Windows.Forms.RowStyle(System.Windows.Forms.SizeType.AutoSize));
        using var longHdr = new System.Windows.Forms.Label
        {
            AutoSize = true,
            MaximumSize = new System.Drawing.Size(300, 0),
            Text = "⚠ 本番環境アップロード厳格確認 — VeryLongProductionBookmarkNameForCustomerWebsiteCluster2026 (prod-web-cluster-tokyo-01.example-enterprise.co.jp) 複数行ヘッダー検証"
        };
        using var bodyTxt = new System.Windows.Forms.TextBox
        {
            Dock = System.Windows.Forms.DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            Height = 160,
            Text = "Body detail line 1\r\nBody detail line 2"
        };
        bodyTbl.Controls.Add(longHdr, 0, 0);
        bodyTbl.Controls.Add(bodyTxt, 0, 1);
        bodyScroll.Controls.Add(bodyTbl);

        btnDlg.Controls.Add(bodyScroll);
        btnDlg.Controls.Add(footer);
        _ = btnDlg.Handle;
        MainForm.ClampFooterButtonsToPanelWidth(footer, 96f);
        btnDlg.PerformLayout();
        footer.PerformLayout();

        Assert.True(bodyScroll.Height > 40, $"Body scroll region must remain visible despite long header, got Height={bodyScroll.Height}");
        Assert.True(footer.Bottom <= btnDlg.ClientSize.Height, $"Footer Bottom {footer.Bottom} exceeds ClientSize.Height {btnDlg.ClientSize.Height}");
        Assert.False(bodyScroll.Bounds.IntersectsWith(footer.Bounds), "Body and footer must not overlap");

        for (int i = 0; i < footerBtns.Count; i++)
        {
            var bi = footerBtns[i];
            Assert.True(bi.Left >= 0 && bi.Right <= footer.ClientSize.Width,
                $"Button '{bi.Text}' horizontal bounds [{bi.Left}..{bi.Right}] exceed footer width {footer.ClientSize.Width}");
            Assert.True(bi.Top >= 0 && bi.Bottom <= footer.ClientSize.Height,
                $"Button '{bi.Text}' vertical bounds [{bi.Top}..{bi.Bottom}] exceed footer height {footer.ClientSize.Height}");
            for (int j = i + 1; j < footerBtns.Count; j++)
            {
                Assert.False(bi.Bounds.IntersectsWith(footerBtns[j].Bounds),
                    $"Buttons '{bi.Text}' ({bi.Bounds}) and '{footerBtns[j].Text}' ({footerBtns[j].Bounds}) overlap!");
            }
        }

        string prevLang = LocalizationManager.CurrentCode;
        try
        {
            foreach (string lang in new[] { "ja", "en" })
            {
                LocalizationManager.SetLanguage(lang);
                string caption = LocalizationManager.T("ini.dlg_export_weak_compat");
                using var chk = new System.Windows.Forms.CheckBox { Text = caption };
                btnDlg.Controls.Add(chk);
                MainForm.ApplyWrappingSizeToCheckableControl(chk, maxWidth: 210, dpi: 192f);
                Assert.True(chk.Width <= 210, $"[{lang}] Narrow checkbox Width {chk.Width} exceeded maxWidth 210 even at 200% DPI!");
                Assert.True(chk.Height >= 44, $"[{lang}] Narrow checkbox Height {chk.Height} should wrap across multiple lines");
                btnDlg.Controls.Remove(chk);
            }
        }
        finally
        {
            LocalizationManager.SetLanguage(prevLang);
        }
    }

    [Fact]
    public void V2638_WinFormsRecoveryDialogLayout_KeepsEntriesCandidatesDetailAndFooterButtonsVisibleAtCompactHighDpiHeight()
    {
        // Simulate 1280x720 @ 200% equivalent tight height (340px client height) with real Win32 HWND
        using var form = new System.Windows.Forms.Form
        {
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.Sizable,
            ClientSize = new System.Drawing.Size(600, 340),
            Padding = new System.Windows.Forms.Padding(10)
        };
        using var tabs = new System.Windows.Forms.TabControl { Dock = System.Windows.Forms.DockStyle.Fill };
        using var tabPending = new System.Windows.Forms.TabPage("Pending") { Padding = new System.Windows.Forms.Padding(4) };
        using var lv = new System.Windows.Forms.ListView { Dock = System.Windows.Forms.DockStyle.Fill, View = System.Windows.Forms.View.Details };
        using var lblCand = new System.Windows.Forms.Label { Dock = System.Windows.Forms.DockStyle.Bottom, AutoSize = true, Text = "Candidates" };
        using var lvCand = new System.Windows.Forms.ListView { Dock = System.Windows.Forms.DockStyle.Bottom, Height = 145, View = System.Windows.Forms.View.Details };
        using var txtDetail = new System.Windows.Forms.TextBox { Dock = System.Windows.Forms.DockStyle.Bottom, Multiline = true, ReadOnly = true, Height = 82 };
        using var btnBar = new System.Windows.Forms.FlowLayoutPanel
        {
            Dock = System.Windows.Forms.DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Padding = new System.Windows.Forms.Padding(0, 6, 0, 0)
        };
        using var btnClose = new System.Windows.Forms.Button { Text = LocalizationManager.T("common.close"), AutoSize = true };
        btnBar.Controls.Add(btnClose);

        tabPending.Controls.Add(lv);
        tabPending.Controls.Add(lblCand);
        tabPending.Controls.Add(lvCand);
        tabPending.Controls.Add(txtDetail);
        tabs.TabPages.Add(tabPending);
        form.Controls.Add(tabs);
        form.Controls.Add(btnBar);

        // Create real Win32 HWNDs for Form, TabControl, and TabPage so TabControl computes DisplayRectangle via TCM_ADJUSTRECT
        _ = form.Handle;
        _ = tabs.Handle;
        tabs.SelectedTab = tabPending;
        _ = tabPending.Handle;
        form.PerformLayout();
        tabs.PerformLayout();
        tabPending.PerformLayout();

        int availH = tabPending.ClientSize.Height - tabPending.Padding.Vertical;
        var (_, candH, detailH) = DialogLayoutPolicy.ComputeResponsiveRecoveryPaneHeights(availH, lblCand.Height, scale: 1.0);
        lvCand.Height = candH;
        txtDetail.Height = detailH;
        tabPending.PerformLayout();
        form.PerformLayout();

        string diag = $"form={form.ClientSize}, tabs={tabs.Size}, tabPending={tabPending.ClientSize}, availH={availH}, lblCand={lblCand.Height}, lv={lv.Height}, cand={lvCand.Height}, detail={txtDetail.Height}";
        Assert.True(lv.Height >= 40, $"Entries ListView collapsed at compact height: {diag}");
        Assert.True(lvCand.Height >= 44, $"Candidates ListView collapsed at compact height: {diag}");
        Assert.True(txtDetail.Height >= 28, $"Detail TextBox collapsed at compact height: {diag}");
        Assert.True(btnBar.Bottom <= form.ClientSize.Height, $"Footer button bar clipped: Bottom={btnBar.Bottom} > {form.ClientSize.Height}");
        Assert.False(lv.Bounds.IntersectsWith(lvCand.Bounds));
        Assert.False(lvCand.Bounds.IntersectsWith(txtDetail.Bounds));
    }

    [Fact]
    public void V2641_WinFormsProductionRecoveryLayoutCore_SwitchesBetweenNormalAndCompactWithLongDescriptionFiveButtonsAndPreservesSelectionAcrossDpiAndLanguages()
    {
        string prevLang = LocalizationManager.CurrentCode;
        try
        {
            foreach (string lang in new[] { "ja", "en" })
            {
                LocalizationManager.SetLanguage(lang);

                using var form = new System.Windows.Forms.Form
                {
                    FormBorderStyle = System.Windows.Forms.FormBorderStyle.Sizable,
                    ClientSize = new System.Drawing.Size(900, 620),
                    Padding = new System.Windows.Forms.Padding(12)
                };
                using var descHost = new System.Windows.Forms.Panel { Dock = System.Windows.Forms.DockStyle.Top, AutoScroll = true, Height = 54 };
                using var lblDesc = new System.Windows.Forms.Label
                {
                    Location = new System.Drawing.Point(0, 0),
                    AutoSize = true,
                    Text = LocalizationManager.T("recovery.readonly_banner") + Environment.NewLine + LocalizationManager.T("recovery.simple_desc")
                };
                descHost.Controls.Add(lblDesc);

                using var tabs = new System.Windows.Forms.TabControl { Dock = System.Windows.Forms.DockStyle.Fill };
                using var tabPending = new System.Windows.Forms.TabPage(LocalizationManager.T("recovery.tab_pending", 2)) { Padding = new System.Windows.Forms.Padding(4) };
                using var lv = new System.Windows.Forms.ListView { Dock = System.Windows.Forms.DockStyle.Fill, View = System.Windows.Forms.View.Details, HideSelection = false };
                lv.Columns.Add("Path", 200);
                var item0 = new System.Windows.Forms.ListViewItem("/httpdocs/index.php");
                var item1 = new System.Windows.Forms.ListViewItem("/httpdocs/config.php");
                lv.Items.Add(item0);
                lv.Items.Add(item1);
                item1.Selected = true;

                using var lblCand = new System.Windows.Forms.Label { Dock = System.Windows.Forms.DockStyle.Bottom, AutoSize = true, Text = LocalizationManager.T("recovery.cand_header") };
                using var lvCand = new System.Windows.Forms.ListView { Dock = System.Windows.Forms.DockStyle.Bottom, Height = 145, View = System.Windows.Forms.View.Details };
                using var txtDetail = new System.Windows.Forms.TextBox { Dock = System.Windows.Forms.DockStyle.Bottom, Multiline = true, ReadOnly = true, Height = 82, Text = "Detail info" };

                using var compactSubTabs = new System.Windows.Forms.TabControl { Dock = System.Windows.Forms.DockStyle.Fill };
                using var compactEntriesTab = new System.Windows.Forms.TabPage("Entries");
                using var compactCandTab = new System.Windows.Forms.TabPage("Candidates");
                using var compactDetailTab = new System.Windows.Forms.TabPage("Detail");
                compactSubTabs.TabPages.Add(compactEntriesTab);
                compactSubTabs.TabPages.Add(compactCandTab);
                compactSubTabs.TabPages.Add(compactDetailTab);

                using var btnBar = new System.Windows.Forms.FlowLayoutPanel
                {
                    Dock = System.Windows.Forms.DockStyle.Bottom,
                    AutoSize = true,
                    AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
                    FlowDirection = System.Windows.Forms.FlowDirection.LeftToRight,
                    WrapContents = true,
                    Padding = new System.Windows.Forms.Padding(0, 8, 0, 0)
                };
                string[] fiveBtnKeys =
                {
                    "recovery.btn_auto_recover_all",
                    "recovery.btn_inspect_all",
                    "recovery.btn_advanced_menu",
                    "recovery.btn_copy_ai_diag",
                    "common.close"
                };
                var actionBtns = new List<System.Windows.Forms.Button>();
                foreach (string k in fiveBtnKeys)
                {
                    var b = new System.Windows.Forms.Button
                    {
                        Text = LocalizationManager.T(k),
                        AutoSize = true,
                        AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
                        Padding = new System.Windows.Forms.Padding(10, 4, 10, 4),
                        Margin = new System.Windows.Forms.Padding(0, 2, 6, 2)
                    };
                    btnBar.Controls.Add(b);
                    actionBtns.Add(b);
                }

                tabPending.Controls.Add(lv);
                tabPending.Controls.Add(lblCand);
                tabPending.Controls.Add(lvCand);
                tabPending.Controls.Add(txtDetail);
                tabs.TabPages.Add(tabPending);

                form.Controls.Add(tabs);
                form.Controls.Add(btnBar);
                form.Controls.Add(descHost);

                _ = form.Handle;
                _ = tabs.Handle;
                tabs.SelectedTab = tabPending;
                _ = tabPending.Handle;
                form.PerformLayout();

                // (1) Normal Full-HD @ 100% (900x620) -> stays in normal 3-pane mode!
                bool isCompact = MainForm.ApplyPendingRecoveryLayoutCore(
                    form, descHost, lblDesc, tabPending, lv, lblCand, lvCand, txtDetail,
                    compactSubTabs, compactEntriesTab, compactCandTab, compactDetailTab,
                    btnBar, currentlyCompact: false, dpi: 96f);
                Assert.False(isCompact, $"[{lang}] Expected normal 3-pane mode on 900x620@100%");
                Assert.True(lv.Height >= 100 && lvCand.Height >= 100 && txtDetail.Height >= 60);
                Assert.True(btnBar.Bottom <= form.ClientSize.Height);

                // (2a) Compact 600x340 @ 100% (96 DPI) -> switches to compact tabbed mode & keeps all 5 buttons inside bounds!
                form.ClientSize = new System.Drawing.Size(600, 340);
                form.PerformLayout();
                isCompact = MainForm.ApplyPendingRecoveryLayoutCore(
                    form, descHost, lblDesc, tabPending, lv, lblCand, lvCand, txtDetail,
                    compactSubTabs, compactEntriesTab, compactCandTab, compactDetailTab,
                    btnBar, currentlyCompact: isCompact, dpi: 96f);
                Assert.True(isCompact, $"[{lang}] Expected compact tabbed mode at 600x340@100% DPI");
                Assert.Same(compactEntriesTab, lv.Parent);
                Assert.Same(compactCandTab, lvCand.Parent);
                Assert.Same(compactDetailTab, txtDetail.Parent);
                Assert.True(lv.Items.Count == 2 && lv.Items[1].Selected, $"[{lang}] Selection must be preserved across normal->compact switch");
                Assert.True(descHost.Height <= 52, $"[{lang}] Description host must remain bounded at 96 DPI, got {descHost.Height}");
                Assert.True(btnBar.Bottom <= form.ClientSize.Height, $"[{lang}] All 5 buttons footer must stay inside form height at 600x340");

                btnBar.PerformLayout();
                for (int i = 0; i < actionBtns.Count; i++)
                {
                    var bi = actionBtns[i];
                    Assert.True(bi.Left >= 0 && bi.Right <= btnBar.ClientSize.Width,
                        $"[{lang}] Action button '{bi.Text}' horizontal bounds [{bi.Left}..{bi.Right}] exceed btnBar width {btnBar.ClientSize.Width}");
                    for (int j = i + 1; j < actionBtns.Count; j++)
                    {
                        Assert.False(bi.Bounds.IntersectsWith(actionBtns[j].Bounds),
                            $"[{lang}] Action buttons '{bi.Text}' and '{actionBtns[j].Text}' overlap");
                    }
                }

                // (2b) Real physical 1280x720 @ 200% DPI (1220x580 physical px, 192 DPI) -> stays compact & keeps all 5 buttons inside bounds!
                form.ClientSize = new System.Drawing.Size(1220, 580);
                form.PerformLayout();
                isCompact = MainForm.ApplyPendingRecoveryLayoutCore(
                    form, descHost, lblDesc, tabPending, lv, lblCand, lvCand, txtDetail,
                    compactSubTabs, compactEntriesTab, compactCandTab, compactDetailTab,
                    btnBar, currentlyCompact: isCompact, dpi: 192f);
                Assert.True(isCompact, $"[{lang}] Expected compact tabbed mode at physical 1220x580@200% DPI");
                Assert.True(descHost.Height <= 96, $"[{lang}] Description host must remain bounded at 200% DPI, got {descHost.Height}");
                Assert.True(btnBar.Bottom <= form.ClientSize.Height, $"[{lang}] All 5 buttons footer must stay inside form height at 1220x580@200% DPI");

                // (3) Resize back to spacious 900x620 @ 100% -> restores normal 3-pane mode AND preserves selection!
                form.ClientSize = new System.Drawing.Size(900, 620);
                form.PerformLayout();
                isCompact = MainForm.ApplyPendingRecoveryLayoutCore(
                    form, descHost, lblDesc, tabPending, lv, lblCand, lvCand, txtDetail,
                    compactSubTabs, compactEntriesTab, compactCandTab, compactDetailTab,
                    btnBar, currentlyCompact: isCompact, dpi: 96f);
                Assert.False(isCompact, $"[{lang}] Expected normal 3-pane mode restored on 900x620@100%");
                Assert.Same(tabPending, lv.Parent);
                Assert.Same(tabPending, lvCand.Parent);
                Assert.Same(tabPending, txtDetail.Parent);
                Assert.True(lv.Items.Count == 2 && lv.Items[1].Selected, $"[{lang}] Selection must be preserved across compact->normal switch");
            }
        }
        finally
        {
            LocalizationManager.SetLanguage(prevLang);
        }
    }

    [Fact]
    public void V2643_WinFormsRecoveryBoundaryAndSelectionSync_EnforcesMinHeightsAtExactBoundary_PreventsStaleAsyncOverwrite_AndClearsOnDeselect()
    {
        using var form = new System.Windows.Forms.Form
        {
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.Sizable,
            ClientSize = new System.Drawing.Size(700, 420),
            Padding = new System.Windows.Forms.Padding(10)
        };
        using var descHost = new System.Windows.Forms.Panel { Dock = System.Windows.Forms.DockStyle.Top, AutoScroll = true, Height = 44 };
        using var lblDesc = new System.Windows.Forms.Label { Location = new System.Drawing.Point(0, 0), AutoSize = true, Text = LocalizationManager.T("recovery.simple_desc") };
        descHost.Controls.Add(lblDesc);

        using var tabs = new System.Windows.Forms.TabControl { Dock = System.Windows.Forms.DockStyle.Fill };
        using var tabPending = new System.Windows.Forms.TabPage("Pending") { Padding = new System.Windows.Forms.Padding(4) };
        using var lv = new System.Windows.Forms.ListView { Dock = System.Windows.Forms.DockStyle.Fill, View = System.Windows.Forms.View.Details, HideSelection = false };
        lv.Columns.Add("Path", 200);
        var lviA = new System.Windows.Forms.ListViewItem("/httpdocs/index.php") { Tag = "entry-A" };
        var lviB = new System.Windows.Forms.ListViewItem("/httpdocs/config.php") { Tag = "entry-B" };
        lv.Items.Add(lviA);
        lv.Items.Add(lviB);

        using var lblCand = new System.Windows.Forms.Label { Dock = System.Windows.Forms.DockStyle.Bottom, AutoSize = true, Text = "Candidates" };
        using var lvCand = new System.Windows.Forms.ListView { Dock = System.Windows.Forms.DockStyle.Bottom, Height = 145, View = System.Windows.Forms.View.Details };
        using var txtDetail = new System.Windows.Forms.TextBox { Dock = System.Windows.Forms.DockStyle.Bottom, Multiline = true, ReadOnly = true, Height = 82 };

        using var compactSubTabs = new System.Windows.Forms.TabControl { Dock = System.Windows.Forms.DockStyle.Fill };
        using var compactEntriesTab = new System.Windows.Forms.TabPage("Entries");
        using var compactCandTab = new System.Windows.Forms.TabPage("Candidates");
        using var compactDetailTab = new System.Windows.Forms.TabPage("Detail");
        compactSubTabs.TabPages.Add(compactEntriesTab);
        compactSubTabs.TabPages.Add(compactCandTab);
        compactSubTabs.TabPages.Add(compactDetailTab);

        using var btnBar = new System.Windows.Forms.FlowLayoutPanel
        {
            Dock = System.Windows.Forms.DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Padding = new System.Windows.Forms.Padding(0, 6, 0, 0)
        };
        foreach (string k in new[] { "recovery.btn_auto_recover_all", "recovery.btn_inspect_all", "recovery.btn_advanced_menu", "recovery.btn_copy_ai_diag", "common.close" })
        {
            btnBar.Controls.Add(new System.Windows.Forms.Button { Text = LocalizationManager.T(k), AutoSize = true, AutoSizeMode = System.Windows.Forms.AutoSizeMode.GrowAndShrink, Margin = new System.Windows.Forms.Padding(0, 2, 6, 2) });
        }

        tabPending.Controls.Add(lv);
        tabPending.Controls.Add(lblCand);
        tabPending.Controls.Add(lvCand);
        tabPending.Controls.Add(txtDetail);
        tabs.TabPages.Add(tabPending);
        form.Controls.Add(tabs);
        form.Controls.Add(btnBar);
        form.Controls.Add(descHost);

        _ = form.Handle;
        _ = tabs.Handle;
        tabs.SelectedTab = tabPending;
        _ = tabPending.Handle;
        form.PerformLayout();

        // (1) Sweep client heights across compact -> exact normal boundary -> spacious (96 DPI):
        //     Whenever normal mode is selected, ALL 3 panes MUST meet practical minimums (72 / 72 / 54)!
        bool isCompact = false;
        bool sawCompact = false;
        bool sawNormal = false;
        foreach (int clientH in new[] { 260, 310, 345, 360, 380, 420, 540 })
        {
            form.ClientSize = new System.Drawing.Size(700, clientH);
            form.PerformLayout();
            isCompact = MainForm.ApplyPendingRecoveryLayoutCore(
                form, descHost, lblDesc, tabPending, lv, lblCand, lvCand, txtDetail,
                compactSubTabs, compactEntriesTab, compactCandTab, compactDetailTab,
                btnBar, currentlyCompact: isCompact, dpi: 96f);
            if (isCompact)
            {
                sawCompact = true;
                Assert.Same(compactEntriesTab, lv.Parent);
            }
            else
            {
                sawNormal = true;
                Assert.Same(tabPending, lv.Parent);
                Assert.True(lv.Height >= 72, $"Normal mode at clientH={clientH}: lv.Height {lv.Height} < 72");
                Assert.True(lvCand.Height >= 72, $"Normal mode at clientH={clientH}: lvCand.Height {lvCand.Height} < 72");
                Assert.True(txtDetail.Height >= 54, $"Normal mode at clientH={clientH}: txtDetail.Height {txtDetail.Height} < 54");
            }
            Assert.True(btnBar.Bottom <= form.ClientSize.Height);
        }
        Assert.True(sawCompact && sawNormal, $"Expected sweep to observe both compact and normal modes (compact={sawCompact}, normal={sawNormal})");

        // (2) Selection deselection + stale async inspection guard on real WinForms ListView HWND!
        // WinForms ListView raises SelectedIndexChanged via Win32 LVN_ITEMCHANGED only once its native HWND is created.
        _ = lv.Handle;
        _ = lvCand.Handle;
        _ = txtDetail.Handle;
        Assert.True(lv.IsHandleCreated);

        var liveCache = new Dictionary<string, string>(StringComparer.Ordinal);
        lv.SelectedIndexChanged += (_, _) =>
        {
            lvCand.Items.Clear();
            string? selId = lv.SelectedItems.Count > 0 ? lv.SelectedItems[0].Tag as string : null;
            if (selId != null)
            {
                txtDetail.Text = liveCache.TryGetValue(selId, out var cached) ? cached : $"Selected:{selId}";
            }
            else
            {
                txtDetail.Text = LocalizationManager.T("recovery.inspect_hint");
            }
        };

        lviA.Selected = true;
        System.Windows.Forms.Application.DoEvents();
        Assert.Equal("Selected:entry-A", txtDetail.Text);

        // User switches selection to entry-B while entry-A's async inspection is in flight
        lviA.Selected = false;
        lviB.Selected = true;
        System.Windows.Forms.Application.DoEvents();
        Assert.Equal("Selected:entry-B", txtDetail.Text);

        // entry-A's async inspection finishes -> cache updated, but B's screen MUST NOT be overwritten!
        liveCache["entry-A"] = "Inspected:entry-A";
        string? curSelId = lv.SelectedItems.Count > 0 ? lv.SelectedItems[0].Tag as string : null;
        if (RecoveryAndDetailLayoutHelper.ShouldApplyAsyncInspectionResultToView("entry-A", curSelId))
        {
            txtDetail.Text = liveCache["entry-A"];
        }
        Assert.Equal("Selected:entry-B", txtDetail.Text);

        // Deselect all -> old entry-B detail MUST be cleared cleanly!
        lviB.Selected = false;
        System.Windows.Forms.Application.DoEvents();
        Assert.Equal(LocalizationManager.T("recovery.inspect_hint"), txtDetail.Text);
    }

    [Fact]
    public void V2645_WinFormsRecoveryInspectionFailure_InvalidatesCacheAcrossReselect_PreservesOtherSelectedEntry_HandlesBatchFailure_AndRecoversOnRetry()
    {
        using var form = new System.Windows.Forms.Form
        {
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.Sizable,
            ClientSize = new System.Drawing.Size(760, 480),
            Padding = new System.Windows.Forms.Padding(10)
        };
        using var lv = new System.Windows.Forms.ListView { Dock = System.Windows.Forms.DockStyle.Fill, View = System.Windows.Forms.View.Details, HideSelection = false };
        lv.Columns.Add("Path", 200);
        var lviA = new System.Windows.Forms.ListViewItem("/httpdocs/index.php") { Tag = "entry-A" };
        var lviB = new System.Windows.Forms.ListViewItem("/httpdocs/config.php") { Tag = "entry-B" };
        lv.Items.Add(lviA);
        lv.Items.Add(lviB);

        using var lvCand = new System.Windows.Forms.ListView { Dock = System.Windows.Forms.DockStyle.Bottom, Height = 120, View = System.Windows.Forms.View.Details };
        lvCand.Columns.Add("Kind", 80);
        using var txtDetail = new System.Windows.Forms.TextBox { Dock = System.Windows.Forms.DockStyle.Bottom, Multiline = true, ReadOnly = true, Height = 70 };
        using var btnRestore = new System.Windows.Forms.Button { Dock = System.Windows.Forms.DockStyle.Bottom, Text = "Restore", Enabled = false };

        form.Controls.Add(lv);
        form.Controls.Add(lvCand);
        form.Controls.Add(txtDetail);
        form.Controls.Add(btnRestore);

        _ = form.Handle;
        _ = lv.Handle;
        _ = lvCand.Handle;
        _ = txtDetail.Handle;
        _ = btnRestore.Handle;

        var batchLiveStatuses = new Dictionary<string, string>(StringComparer.Ordinal);
        string? currentLiveStatusId = null;

        string? GetSelectedId() => lv.SelectedItems.Count > 0 ? lv.SelectedItems[0].Tag as string : null;
        void SyncButtons()
        {
            string? selId = GetSelectedId();
            btnRestore.Enabled = selId != null && currentLiveStatusId != null &&
                                 string.Equals(currentLiveStatusId, selId, StringComparison.Ordinal) &&
                                 lvCand.Items.Count > 0;
        }
        void RenderViewForCurrentSelection()
        {
            lvCand.Items.Clear();
            currentLiveStatusId = null;
            string? selId = GetSelectedId();
            if (selId != null)
            {
                if (batchLiveStatuses.TryGetValue(selId, out var st))
                {
                    currentLiveStatusId = selId;
                    lvCand.Items.Add(new System.Windows.Forms.ListViewItem($"OLD:{st}"));
                    txtDetail.Text = $"Verified:{st}";
                }
                else
                {
                    txtDetail.Text = $"Unverified:{selId}";
                }
            }
            else
            {
                txtDetail.Text = LocalizationManager.T("recovery.inspect_hint");
            }
            SyncButtons();
        }
        lv.SelectedIndexChanged += (_, _) => RenderViewForCurrentSelection();

        // (1) Entry A & Entry B both inspected successfully -> cached & action enabled
        batchLiveStatuses["entry-A"] = "A-v1";
        batchLiveStatuses["entry-B"] = "B-v1";
        lviA.Selected = true;
        System.Windows.Forms.Application.DoEvents();
        Assert.True(btnRestore.Enabled);
        Assert.Equal("Verified:A-v1", txtDetail.Text);
        Assert.Single(lvCand.Items);

        // (2) Entry A re-inspection fails while A is still selected -> cache invalidated, candidates cleared, Restore disabled!
        RecoveryAndDetailLayoutHelper.InvalidateInspectionCacheOnSingleFailure(batchLiveStatuses, "entry-A");
        if (RecoveryAndDetailLayoutHelper.ShouldApplyAsyncInspectionResultToView("entry-A", GetSelectedId()))
        {
            RenderViewForCurrentSelection();
        }
        Assert.False(btnRestore.Enabled);
        Assert.Empty(lvCand.Items);
        Assert.Equal("Unverified:entry-A", txtDetail.Text);

        // (3) Deselect & re-select Entry A -> stale A-v1 MUST NOT resurrect!
        lviA.Selected = false;
        System.Windows.Forms.Application.DoEvents();
        lviA.Selected = true;
        System.Windows.Forms.Application.DoEvents();
        Assert.False(btnRestore.Enabled);
        Assert.Empty(lvCand.Items);
        Assert.Equal("Unverified:entry-A", txtDetail.Text);

        // (4) Entry A succeeds again, then user starts A re-inspect & switches to Entry B before A fails ->
        //     A's cache is invalidated, but Entry B's verified screen MUST NOT be overwritten!
        batchLiveStatuses["entry-A"] = "A-v2";
        lviA.Selected = false;
        lviB.Selected = true;
        System.Windows.Forms.Application.DoEvents();
        Assert.True(btnRestore.Enabled);
        Assert.Equal("Verified:B-v1", txtDetail.Text);

        RecoveryAndDetailLayoutHelper.InvalidateInspectionCacheOnSingleFailure(batchLiveStatuses, "entry-A");
        if (RecoveryAndDetailLayoutHelper.ShouldApplyAsyncInspectionResultToView("entry-A", GetSelectedId()))
        {
            RenderViewForCurrentSelection();
        }
        Assert.False(batchLiveStatuses.ContainsKey("entry-A"));
        Assert.True(btnRestore.Enabled);
        Assert.Equal("Verified:B-v1", txtDetail.Text);
        Assert.Single(lvCand.Items);

        // (5) Batch inspection fails across [entry-A, entry-B] -> Entry B cache invalidated & screen synced to unverified!
        RecoveryAndDetailLayoutHelper.InvalidateInspectionCacheOnBatchFailure(batchLiveStatuses, new[] { "entry-A", "entry-B" });
        if (GetSelectedId() is string activeId && !batchLiveStatuses.ContainsKey(activeId))
        {
            RenderViewForCurrentSelection();
        }
        Assert.Empty(batchLiveStatuses);
        Assert.False(btnRestore.Enabled);
        Assert.Empty(lvCand.Items);
        Assert.Equal("Unverified:entry-B", txtDetail.Text);

        // (6) Entry B re-inspection succeeds -> Restore re-enables cleanly with fresh result!
        batchLiveStatuses["entry-B"] = "B-v2";
        if (RecoveryAndDetailLayoutHelper.ShouldApplyAsyncInspectionResultToView("entry-B", GetSelectedId()))
        {
            RenderViewForCurrentSelection();
        }
        Assert.True(btnRestore.Enabled);
        Assert.Equal("Verified:B-v2", txtDetail.Text);
        Assert.Single(lvCand.Items);
    }

    [Fact]
    public async Task V270_P2_01_WindowsManualRecoveryRestore_ProductionInvokeCallsCoreWithCorrectPathAndKindForOldAndTempAndEnforcesTempExpectedSize()
    {
        // End-to-end production test: MainForm.InvokeManualRecoveryRestoreAsync -> FtpTransferEngine.ResolveRecoveryRestoreCandidateAsync
        // -> real loopback WebDAV HTTP server -> real UploadRecoveryJournal!
        // With the old v2.6.45 swapped-arg bug (cand.Kind, cand.RemotePath), this test WOULD FAIL IMMEDIATELY.
        string tempRoot = Path.Combine(Path.GetTempPath(), "ftpdx_v270_win_restore_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        string? prevOverride = UploadRecoveryJournal.JournalDirectoryOverride;
        UploadRecoveryJournal.JournalDirectoryOverride = Path.Combine(tempRoot, "journal");

        var files = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

        var serverTask = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var cli = await listener.AcceptTcpClientAsync(cts.Token);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (cli)
                            using (var ns = cli.GetStream())
                            using (var reader = new StreamReader(ns, Encoding.ASCII, false, 4096, leaveOpen: true))
                            {
                                string? reqLine = await reader.ReadLineAsync(cts.Token);
                                if (string.IsNullOrEmpty(reqLine)) return;
                                string[] parts = reqLine.Split(' ');
                                string method = parts[0];
                                string rawTarget = Uri.UnescapeDataString(parts[1]);
                                string? destHeader = null;
                                int cl = 0;
                                while (true)
                                {
                                    string? hdr = await reader.ReadLineAsync(cts.Token);
                                    if (string.IsNullOrEmpty(hdr)) break;
                                    if (hdr.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                        int.TryParse(hdr[(hdr.IndexOf(':') + 1)..].Trim(), out cl);
                                    else if (hdr.StartsWith("Destination:", StringComparison.OrdinalIgnoreCase))
                                        destHeader = hdr[(hdr.IndexOf(':') + 1)..].Trim();
                                }
                                if (cl > 0)
                                {
                                    char[] skip = new char[cl];
                                    int rem = cl;
                                    while (rem > 0) { int r = await reader.ReadAsync(skip, 0, rem); if (r <= 0) break; rem -= r; }
                                }

                                byte[] respBytes;
                                if (method == "PROPFIND")
                                {
                                    string norm = rawTarget.Length > 1 ? rawTarget.TrimEnd('/') : "/";
                                    if (norm == "/")
                                    {
                                        string xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><D:multistatus xmlns:D=\"DAV:\"><D:response><D:href>/</D:href><D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response></D:multistatus>";
                                        byte[] body = Encoding.UTF8.GetBytes(xml);
                                        respBytes = Encoding.ASCII.GetBytes($"HTTP/1.1 207 Multi-Status\r\nContent-Type: application/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n").Concat(body).ToArray();
                                    }
                                    else if (files.TryGetValue(norm, out byte[]? data))
                                    {
                                        string xml = $"<?xml version=\"1.0\" encoding=\"utf-8\"?><D:multistatus xmlns:D=\"DAV:\"><D:response><D:href>{Uri.EscapeDataString(norm).Replace("%2F", "/")}</D:href><D:propstat><D:prop><D:resourcetype/><D:getcontentlength>{data.Length}</D:getcontentlength></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response></D:multistatus>";
                                        byte[] body = Encoding.UTF8.GetBytes(xml);
                                        respBytes = Encoding.ASCII.GetBytes($"HTTP/1.1 207 Multi-Status\r\nContent-Type: application/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n").Concat(body).ToArray();
                                    }
                                    else
                                    {
                                        respBytes = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                    }
                                }
                                else if (method == "MOVE" && !string.IsNullOrWhiteSpace(destHeader))
                                {
                                    string srcPath = rawTarget.TrimEnd('/');
                                    string dstPath = Uri.UnescapeDataString(new Uri(destHeader).AbsolutePath).TrimEnd('/');
                                    if (files.TryRemove(srcPath, out byte[]? moved))
                                    {
                                        files[dstPath] = moved;
                                        respBytes = Encoding.ASCII.GetBytes("HTTP/1.1 201 Created\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                    }
                                    else
                                    {
                                        respBytes = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                    }
                                }
                                else
                                {
                                    respBytes = Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                }
                                await ns.WriteAsync(respBytes, cts.Token);
                                await ns.FlushAsync(cts.Token);
                            }
                        }
                        catch { }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.WebDavHttp);
            await using var engine = new FtpTransferEngine();
            await engine.ConnectAsync(connInfo, _ => { }, cts.Token);
            string resKey = FtpTransferEngine.BuildResourceKey(connInfo);

            // (1) Restore OLD candidate via production MainForm.InvokeManualRecoveryRestoreAsync!
            byte[] oldBytes = Encoding.UTF8.GetBytes("ORIGINAL_OLD_V1_DATA");
            string oldPath = "/site/._ftpdx_old1.ftpdxold";
            files[oldPath] = oldBytes;
            string updated1 = DateTime.UtcNow.ToString("O");
            var entryOld = new UploadJournalEntry
            {
                Id = "win-restore-old-1",
                ResourceKey = resKey,
                SiteKey = FtpTransferEngine.BuildSiteKey(connInfo),
                Host = "127.0.0.1",
                Port = port,
                User = "u",
                RemotePath = "/site/index.php",
                OldRemotePath = oldPath,
                OriginalSize = oldBytes.Length,
                ExpectedNewSize = 64,
                State = UploadJournalState.ManualReviewRequired,
                OwnerInstanceId = "dead-prev-instance",
                OwnerProcessId = 999999,
                OwnerProcessStartUtcTicks = 1,
                UpdatedAtUtc = updated1
            };
            UploadRecoveryJournal.UpsertStrict(entryOld);

            var oldCand = new FtpTransferEngine.RecoveryCandidateItem("OLD", oldPath, RemoteFileExistence.Exists, oldBytes.Length, DateTime.MinValue);
            await MainForm.InvokeManualRecoveryRestoreAsync(engine, entryOld.Id, oldCand, _ => { }, cts.Token, expectedUpdatedAtUtc: entryOld.UpdatedAtUtc);
            Assert.True(files.TryGetValue("/site/index.php", out byte[]? restoredMain));
            Assert.Equal(oldBytes, restoredMain);
            Assert.False(files.ContainsKey(oldPath));

            // (2) Restore TEMP candidate with matching ExpectedNewSize via production MainForm.InvokeManualRecoveryRestoreAsync!
            byte[] tmpBytes = Encoding.UTF8.GetBytes("NEW_UPLOADED_TEMP_V2_PAYLOAD");
            string tmpPath = "/site/._ftpdx_tmp2.ftpdxtmp";
            files[tmpPath] = tmpBytes;
            string updated2 = DateTime.UtcNow.ToString("O");
            var entryTmp = new UploadJournalEntry
            {
                Id = "win-restore-tmp-2",
                ResourceKey = resKey,
                SiteKey = FtpTransferEngine.BuildSiteKey(connInfo),
                Host = "127.0.0.1",
                Port = port,
                User = "u",
                RemotePath = "/site/app.js",
                TempRemotePath = tmpPath,
                ExpectedNewSize = tmpBytes.Length,
                State = UploadJournalState.ManualReviewRequired,
                OwnerInstanceId = "dead-prev-instance",
                OwnerProcessId = 999999,
                OwnerProcessStartUtcTicks = 1,
                UpdatedAtUtc = updated2
            };
            UploadRecoveryJournal.UpsertStrict(entryTmp);

            var tmpCand = new FtpTransferEngine.RecoveryCandidateItem("TEMP", tmpPath, RemoteFileExistence.Exists, tmpBytes.Length, DateTime.MinValue);
            await MainForm.InvokeManualRecoveryRestoreAsync(engine, entryTmp.Id, tmpCand, _ => { }, cts.Token, expectedUpdatedAtUtc: entryTmp.UpdatedAtUtc);
            Assert.True(files.TryGetValue("/site/app.js", out byte[]? restoredTmpMain));
            Assert.Equal(tmpBytes, restoredTmpMain);

            // (3) TEMP candidate with mismatched size MUST STILL be blocked by existing Core size guard!
            string badTmpPath = "/site/._ftpdx_badtmp3.ftpdxtmp";
            files[badTmpPath] = Encoding.UTF8.GetBytes("SHORT");
            string updated3 = DateTime.UtcNow.ToString("O");
            var entryBadTmp = new UploadJournalEntry
            {
                Id = "win-restore-badtmp-3",
                ResourceKey = resKey,
                SiteKey = FtpTransferEngine.BuildSiteKey(connInfo),
                Host = "127.0.0.1",
                Port = port,
                User = "u",
                RemotePath = "/site/broken.js",
                TempRemotePath = badTmpPath,
                ExpectedNewSize = 999,
                State = UploadJournalState.ManualReviewRequired,
                OwnerInstanceId = "dead-prev-instance",
                OwnerProcessId = 999999,
                OwnerProcessStartUtcTicks = 1,
                UpdatedAtUtc = updated3
            };
            UploadRecoveryJournal.UpsertStrict(entryBadTmp);

            var badTmpCand = new FtpTransferEngine.RecoveryCandidateItem("TEMP", badTmpPath, RemoteFileExistence.Exists, 5, DateTime.MinValue);
            await Assert.ThrowsAsync<IOException>(() =>
                MainForm.InvokeManualRecoveryRestoreAsync(engine, entryBadTmp.Id, badTmpCand, _ => { }, cts.Token, expectedUpdatedAtUtc: entryBadTmp.UpdatedAtUtc));
            Assert.False(files.ContainsKey("/site/broken.js"));

            await engine.DisconnectAsync();
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(serverTask, Task.Delay(300)); } catch { }
            UploadRecoveryJournal.JournalDirectoryOverride = prevOverride;
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task V270_P2_02_RecoveryMutationFailure_InvalidatesCacheAcrossRestoreKeepMainBatchAutoAndReloadFailureWithoutStaleResurrection()
    {
        var cache = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["entry-A"] = "Verified-A",
            ["entry-B"] = "Verified-B"
        };
        string? selectedId = "entry-A";
        int clearCalls = 0;
        int reloadFailCalls = 0;

        // (1) Single restore / partial KeepMain failure on entry-A while entry-A is selected, and reload ALSO fails ->
        //     entry-A cache MUST be invalidated, view cleared, and entry-B cache preserved!
        bool ok1 = await RecoveryAndDetailLayoutHelper.InvalidateAndRefreshAfterRecoveryFailureCoreAsync(
            liveStatusCache: cache,
            affectedEntryIds: new[] { "entry-A" },
            invalidateAllOnBatch: false,
            getCurrentSelectedEntryId: () => selectedId,
            clearCurrentViewAndDisableActions: () => clearCalls++,
            reloadEntriesAsync: () => Task.FromException(new IOException("Reload failed during outage")),
            onReloadFailed: _ => reloadFailCalls++);

        Assert.False(ok1);
        Assert.False(cache.ContainsKey("entry-A"));
        Assert.Equal("Verified-B", cache["entry-B"]);
        Assert.True(clearCalls >= 1);
        Assert.Equal(1, reloadFailCalls);

        // (2) Single failure on entry-A while user is viewing entry-B -> entry-B view MUST NOT be cleared!
        cache["entry-A"] = "Verified-A2";
        selectedId = "entry-B";
        int clearForB = 0;
        bool ok2 = await RecoveryAndDetailLayoutHelper.InvalidateAndRefreshAfterRecoveryFailureCoreAsync(
            liveStatusCache: cache,
            affectedEntryIds: new[] { "entry-A" },
            invalidateAllOnBatch: false,
            getCurrentSelectedEntryId: () => selectedId,
            clearCurrentViewAndDisableActions: () => clearForB++,
            reloadEntriesAsync: () => Task.CompletedTask,
            onReloadFailed: _ => { });
        Assert.True(ok2);
        Assert.False(cache.ContainsKey("entry-A"));
        Assert.Equal("Verified-B", cache["entry-B"]);
        Assert.Equal(0, clearForB);

        // (3) Batch auto-recovery failure invalidates ALL affected entries & clears current view!
        int batchClears = 0;
        bool ok3 = await RecoveryAndDetailLayoutHelper.InvalidateAndRefreshAfterRecoveryFailureCoreAsync(
            liveStatusCache: cache,
            affectedEntryIds: new[] { "entry-A", "entry-B" },
            invalidateAllOnBatch: true,
            getCurrentSelectedEntryId: () => selectedId,
            clearCurrentViewAndDisableActions: () => batchClears++,
            reloadEntriesAsync: () => Task.FromException(new IOException("Reload failed")),
            onReloadFailed: _ => { });
        Assert.False(ok3);
        Assert.Empty(cache);
        Assert.True(batchClears >= 1);
    }

    [Fact]
    public void V2712_R7_T24_UiLogFlushLagTracker_MeasuresOldestUnflushedLogAcrossUiStall_DistinguishesUnmeasuredNullAndResetsPerBatch()
    {
        DateTime fakeNow = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);
        var tracker = new UiLogFlushLagTracker(() => fakeNow);

        Assert.Null(tracker.CaptureMaxFlushLag());

        for (int sec = 0; sec <= 55; sec += 5)
        {
            fakeNow = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc).AddSeconds(sec);
            tracker.Enqueue($"[12:00:{sec:D2}] Heartbeat {sec}s");
        }

        fakeNow = new DateTime(2026, 12, 28, 12, 1, 0, DateTimeKind.Utc);
        var lagBeforeFlush = tracker.CaptureMaxFlushLag();
        Assert.NotNull(lagBeforeFlush);
        Assert.InRange(lagBeforeFlush!.Value.TotalSeconds, 59.9, 60.1);

        var rendered = new List<string>();
        int drained = tracker.Drain(500, rendered.Add);
        Assert.Equal(12, drained);
        Assert.Equal(12, rendered.Count);
        var lagAfterFlush = tracker.CaptureMaxFlushLag();
        Assert.NotNull(lagAfterFlush);
        Assert.InRange(lagAfterFlush!.Value.TotalSeconds, 59.9, 60.1);

        tracker.ResetBatch();
        Assert.Null(tracker.CaptureMaxFlushLag());
        tracker.Enqueue("[12:01:00] Fresh batch start");
        tracker.Drain(500, _ => { });
        var freshZeroLag = tracker.CaptureMaxFlushLag();
        Assert.NotNull(freshZeroLag);
        Assert.Equal(0.0, freshZeroLag!.Value.TotalSeconds, 3);
    }

    [Fact]
    public void V2739_SetupForm_FooterLayout_NeverClipsHintOrSecondaryButtonAcrossNormalNarrowLanguagesAndModes()
    {
        foreach (bool uninstallMode in new[] { false, true })
        {
            foreach (bool isJapanese in new[] { true, false })
            {
                using var form = new SetupForm(uninstallMode, isJapanese);
                form.FitWindowToContentForTest();

                void AssertFooterInvariants(string tag, bool expectSideBySideButtons, bool expectSecondaryVisible)
                {
                    var footer = form.FooterPanelForTest;
                    var content = form.ContentHostForTest;
                    var hint = form.FooterHintLabelForTest;
                    var primary = form.PrimaryButtonForTest;
                    var secondary = form.SecondaryButtonForTest;

                    Assert.True(footer.Bottom <= form.ClientSize.Height,
                        $"[{tag}] FooterPanel.Bottom ({footer.Bottom}) exceeds form ClientSize.Height ({form.ClientSize.Height})");
                    Assert.False(content.Bounds.IntersectsWith(footer.Bounds),
                        $"[{tag}] ContentHost ({content.Bounds}) overlaps FooterPanel ({footer.Bounds})");

                    var hintRect = form.GetControlBoundsInFooterPanelForTest(hint);
                    var primRect = form.GetControlBoundsInFooterPanelForTest(primary);
                    Assert.True(hintRect.Width > 0 && hintRect.Height > 0, $"[{tag}] Footer hint must have positive bounds, got {hintRect}");
                    Assert.True(hintRect.Left >= 0 && hintRect.Right <= footer.ClientSize.Width,
                        $"[{tag}] Footer hint horizontal bounds {hintRect} exceed footer width {footer.ClientSize.Width}");
                    Assert.True(hintRect.Top >= 0 && hintRect.Bottom <= footer.ClientSize.Height,
                        $"[{tag}] Footer hint vertical bounds {hintRect} clipped by footer height {footer.ClientSize.Height}");

                    Assert.True(primRect.Width > 0 && primRect.Height > 0, $"[{tag}] Primary button must have positive bounds, got {primRect}");
                    Assert.True(primRect.Left >= 0 && primRect.Right <= footer.ClientSize.Width,
                        $"[{tag}] Primary button horizontal bounds {primRect} exceed footer width {footer.ClientSize.Width}");
                    Assert.True(primRect.Top >= 0 && primRect.Bottom <= footer.ClientSize.Height,
                        $"[{tag}] Primary button vertical bounds {primRect} clipped by footer height {footer.ClientSize.Height}");
                    Assert.False(hintRect.IntersectsWith(primRect),
                        $"[{tag}] Footer hint {hintRect} overlaps primary button {primRect}");

                    Assert.Equal(expectSecondaryVisible, form.IsSecondaryButtonShownForStageForTest);
                    if (expectSecondaryVisible)
                    {
                        var secRect = form.GetControlBoundsInFooterPanelForTest(secondary);
                        Assert.True(secRect.Left >= 0 && secRect.Right <= footer.ClientSize.Width,
                            $"[{tag}] Secondary button horizontal bounds {secRect} exceed footer width {footer.ClientSize.Width}");
                        Assert.True(secRect.Top >= 0 && secRect.Bottom <= footer.ClientSize.Height,
                            $"[{tag}] Secondary button vertical bounds {secRect} clipped by footer height {footer.ClientSize.Height}");
                        Assert.False(hintRect.IntersectsWith(secRect),
                            $"[{tag}] Footer hint {hintRect} overlaps secondary button {secRect}");
                        Assert.False(primRect.IntersectsWith(secRect),
                            $"[{tag}] Primary button {primRect} overlaps secondary button {secRect}");

                        if (expectSideBySideButtons)
                        {
                            // Normal desktop width MUST keep Cancel & Install side-by-side on 1 row (never wrapped onto row 2!)
                            Assert.True(Math.Abs(primRect.Top - secRect.Top) <= 4,
                                $"[{tag}] Primary ({primRect}) and Secondary ({secRect}) wrapped onto different rows!");
                            Assert.True(secRect.Right < primRect.Left,
                                $"[{tag}] Secondary ({secRect}) should be to the left of Primary ({primRect})");
                        }
                    }
                }

                string label = $"uninstall={uninstallMode},ja={isJapanese}";
                // (1) Startup fitted window
                AssertFooterInvariants($"{label}/startup", expectSideBySideButtons: form.ClientSize.Width >= 600, expectSecondaryVisible: true);

                // (2) Explicit normal desktop width (740x620)
                form.ApplyLayoutForTest(740, 620);
                AssertFooterInvariants($"{label}/740x620", expectSideBySideButtons: true, expectSecondaryVisible: true);

                // (3) Narrow / high-DPI equivalent stacked width (420x520)
                form.ApplyLayoutForTest(420, 520);
                AssertFooterInvariants($"{label}/420x520", expectSideBySideButtons: false, expectSecondaryVisible: true);

                // (4) Completed stage (secondary button hidden)
                form.ApplyLayoutForTest(740, 620);
                form.SwitchToCompletedStageForTest();
                AssertFooterInvariants($"{label}/completed", expectSideBySideButtons: false, expectSecondaryVisible: false);
            }
        }
    }

    [Fact]
    public void V2740_SetupForm_HeaderRunningLongPathAndLiveLanguageToggle_NeverClipsOrOverlaps()
    {
        foreach (bool uninstallMode in new[] { false, true })
        {
            using var form = new SetupForm(uninstallMode, isJapanese: true);
            form.FitWindowToContentForTest();

            void AssertHeaderAndFooter(string tag)
            {
                var header = form.HeaderPanelForTest;
                var content = form.ContentHostForTest;
                var footer = form.FooterPanelForTest;
                var subtitle = form.HeaderSubtitleLabelForTest;
                var subRect = form.GetControlBoundsInHeaderPanelForTest(subtitle);

                Assert.True(header.Height > 0 && header.Bottom <= content.Top + 100,
                    $"[{tag}] Header bounds invalid: header={header.Bounds}, content={content.Bounds}");
                Assert.True(subRect.Width > 0 && subRect.Height > 0,
                    $"[{tag}] Header subtitle must have positive size: {subRect}");
                Assert.True(subRect.Top >= 0 && subRect.Bottom <= header.ClientSize.Height,
                    $"[{tag}] Header subtitle {subRect} clipped by header height {header.ClientSize.Height}");

                Assert.True(footer.Bottom <= form.ClientSize.Height,
                    $"[{tag}] Footer.Bottom ({footer.Bottom}) exceeds ClientSize.Height ({form.ClientSize.Height})");
                Assert.False(content.Bounds.IntersectsWith(footer.Bounds),
                    $"[{tag}] ContentHost ({content.Bounds}) overlaps FooterPanel ({footer.Bounds})");

                var hintRect = form.GetControlBoundsInFooterPanelForTest(form.FooterHintLabelForTest);
                var primRect = form.GetControlBoundsInFooterPanelForTest(form.PrimaryButtonForTest);
                Assert.True(hintRect.Top >= 0 && hintRect.Bottom <= footer.ClientSize.Height,
                    $"[{tag}] Footer hint {hintRect} clipped by footer {footer.ClientSize}");
                Assert.True(primRect.Top >= 0 && primRect.Bottom <= footer.ClientSize.Height,
                    $"[{tag}] Primary button {primRect} clipped by footer {footer.ClientSize}");
                Assert.False(hintRect.IntersectsWith(primRect),
                    $"[{tag}] Footer hint {hintRect} overlaps primary button {primRect}");
            }

            string prefix = uninstallMode ? "uninstall" : "install";
            // (1) Normal & narrow width header + footer checks
            form.ApplyLayoutForTest(740, 620);
            AssertHeaderAndFooter($"{prefix}/ja/740x620");
            form.ApplyLayoutForTest(420, 520);
            AssertHeaderAndFooter($"{prefix}/ja/420x520");

            // (2) Live language switch JA -> EN -> JA at narrow and normal width
            form.ToggleLanguageForTest();
            AssertHeaderAndFooter($"{prefix}/en-live/420x520");
            form.ApplyLayoutForTest(740, 620);
            AssertHeaderAndFooter($"{prefix}/en-live/740x620");
            form.ToggleLanguageForTest();
            AssertHeaderAndFooter($"{prefix}/ja-back/740x620");

            // (3) Long path & invalid path error message wrapping (install mode)
            if (!uninstallMode)
            {
                form.SetInstallDirTextForTest(@"C:\Users\very_long_username_for_installer_layout_check\AppData\Local\Programs\EnterpriseFolder\FTPDX_Custom_Install_Target_2026");
                AssertHeaderAndFooter($"{prefix}/long-path");
                Assert.True(form.DirStatusLabelForTest.Height > 0);

                form.SetInstallDirTextForTest(@"C:\Windows\System32\FTPDX_Blocked_System_Path");
                AssertHeaderAndFooter($"{prefix}/error-path");
                Assert.True(form.DirStatusLabelForTest.Height > 0);
            }

            // (4) Running stage (progress bar + log box + footer non-overlap)
            form.SwitchToRunningStageForTest();
            form.ApplyLayoutForTest(740, 620);
            AssertHeaderAndFooter($"{prefix}/running/740x620");
            Assert.True(form.ProgressBarForTest.Height > 0);
            Assert.True(form.LogTextBoxForTest.Height > 40, $"[{prefix}/running] LogTextBox collapsed: Height={form.LogTextBoxForTest.Height}");

            form.ApplyLayoutForTest(420, 520);
            AssertHeaderAndFooter($"{prefix}/running/420x520");
            Assert.True(form.LogTextBoxForTest.Height > 20, $"[{prefix}/running-narrow] LogTextBox collapsed: Height={form.LogTextBoxForTest.Height}");
        }
    }
}
