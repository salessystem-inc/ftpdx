using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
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

internal sealed class FakeAsyncDisposableClient : IAsyncDisposable
{
    public bool Disposed { get; private set; }
    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

public sealed class SafetyAndRecoveryTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly FakeWindowsIntegrationService _fakeWin;

    public SafetyAndRecoveryTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ftpdx_test_{Guid.NewGuid():N}");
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
        DownloadPathOwnershipMap.LegacyBackupCopyOverrideForTest = null;
        DownloadPathOwnershipMap.MigrationStepHookForTest = null;
        InstallerEngine.UninstallStepHookForTest = null;
        InstallerEngine.CleanupStepHookForTest = null;
        InstallerEngine.ProcessPathOverrideForTest = null;
        SftpKnownHostsStore.DirectoryOverride = null;
        HttpStreamTransferHelper.IdleReadTimeoutOverride = null;
        HttpStreamTransferHelper.IdleWriteTimeoutOverride = null;
        HttpStreamTransferHelper.UploadResponseTimeoutOverride = null;
        HttpStreamTransferHelper.RequestTimeoutOverride = null;
        InstallerEngine.UserDataDirOverride = null;
        InstallerEngine.WindowsIntegrationOverride = null;
        InstallerEngine.QuarantineRootOverride = null;
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void SiteKey_DistinguishesCaseSensitiveUsernames_AndEncryption()
    {
        string a = FtpTransferEngine.BuildSiteKey("FTP.Example.Com", 21, "UserA", EncryptionOption.ExplicitFtps);
        string b = FtpTransferEngine.BuildSiteKey("ftp.example.com", 21, "usera", EncryptionOption.ExplicitFtps);
        string c = FtpTransferEngine.BuildSiteKey("ftp.example.com", 21, "UserA", EncryptionOption.Auto);
        string d = FtpTransferEngine.BuildSiteKey("ftp.example.com", 21, "UserA", EncryptionOption.ExplicitFtps);

        Assert.NotEqual(a, b);
        Assert.NotEqual(a, c);
        Assert.Equal(a, d);
    }

    [Fact]
    public void ResourceKey_MatchesAcrossDifferentEncryptionModes_ForSameAccount()
    {
        string autoKey = FtpTransferEngine.BuildResourceKey("FTP.Example.Com", 21, "UserA");
        string explicitKey = FtpTransferEngine.BuildResourceKey("ftp.example.com", 21, "UserA");
        string otherUser = FtpTransferEngine.BuildResourceKey("ftp.example.com", 21, "usera");

        Assert.Equal(autoKey, explicitKey);
        Assert.NotEqual(autoKey, otherUser);
    }

    [Fact]
    public void IsPathUnderDirectory_DoesNotMatchSiblingPrefix()
    {
        string dir = Path.Combine(_tempRoot, "data");
        string inside = Path.Combine(dir, "config.php");
        string sibling = Path.Combine(_tempRoot, "database", "config.php");

        Assert.True(FtpTransferEngine.IsPathUnderDirectory(inside, dir));
        Assert.False(FtpTransferEngine.IsPathUnderDirectory(sibling, dir));
    }

    [Fact]
    public void ValidateExactRemotePath_PreservesTrailingSpacesAndBackslash_RejectsControlChars()
    {
        Assert.Equal("/folder /file\\name ", FtpTransferEngine.ValidateExactRemotePath("/folder /file\\name "));
        Assert.Throws<ArgumentException>(() => FtpTransferEngine.ValidateExactRemotePath("/bad\r\npath"));
        Assert.Throws<ArgumentException>(() => FtpTransferEngine.ValidateExactRemotePath("/bad\0path"));
    }

    [Fact]
    public void RemotePathsConflict_BlocksParentDirAliasesAndStagedCurrentHistory()
    {
        var entry = new UploadJournalEntry
        {
            Id = "j1",
            ResourceKey = "example.com|21|user",
            RemotePath = "/public_html/app/config.php",
            TempRemotePath = "/public_html/app/.config.php.abc.ftpdxtmp",
            OldRemotePath = "/public_html/app/.config.php.abc.ftpdxold",
            StagedCurrentMainRemotePath = "/public_html/app/.config.php.def.ftpdxcur",
            StagedCurrentMainHistory = new() { "/public_html/app/.config.php.prev.ftpdxcur" },
            State = UploadJournalState.RollbackPending
        };

        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html/app", opIsDir: true));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html", opIsDir: true));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, entry.OldRemotePath, opIsDir: false));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, entry.TempRemotePath, opIsDir: false));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, entry.StagedCurrentMainRemotePath, opIsDir: false));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html/app/.config.php.prev.ftpdxcur", opIsDir: false));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html/app/./config.php", opIsDir: false));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html/other/../app/config.php", opIsDir: false));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html//app///config.php", opIsDir: false));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/PUBLIC_HTML/APP/CONFIG.PHP", opIsDir: false));
        Assert.False(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html/app2", opIsDir: true));
    }

    [Fact]
    public void Journal_MigratesAuthenticV076Schema2WithExactSha256_ToSchema3()
    {
        string jDir = UploadRecoveryJournal.JournalDirectoryOverride!;
        Directory.CreateDirectory(jDir);

        var v076Entries = new List<UploadJournalEntryV2_076>
        {
            new()
            {
                Id = "v076-entry-1",
                ResourceKey = "example.com|21|user",
                SiteKey = "example.com|21|user|2",
                Host = "example.com",
                Port = 21,
                User = "user",
                RemotePath = "/index.php",
                OldRemotePath = "/.index.php.aaa.ftpdxold",
                TempRemotePath = "/.index.php.aaa.ftpdxtmp",
                OriginalSize = 512,
                ExpectedNewSize = 1024,
                State = UploadJournalState.ManualReviewRequired,
                UpdatedAtUtc = "2026-12-07T01:00:00Z",
                Note = "saved by v0.7.6"
            }
        };
        string authenticV076Hash = UploadRecoveryJournal.ComputeEntriesSha256(v076Entries);
        var opts = new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
        string v076DocJson = JsonSerializer.Serialize(new
        {
            SchemaVersion = 2,
            Generation = 5L,
            UpdatedAtUtc = "2026-12-07T01:00:00Z",
            EntriesSha256 = authenticV076Hash,
            Entries = v076Entries
        }, opts);

        File.WriteAllText(UploadRecoveryJournal.JournalPath, v076DocJson, new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "5", new UTF8Encoding(false));

        var loaded = UploadRecoveryJournal.LoadForResourceStrict("example.com|21|user");
        Assert.Single(loaded);
        Assert.Equal("v076-entry-1", loaded[0].Id);
        Assert.Equal(UploadJournalState.ManualReviewRequired, loaded[0].State);
        Assert.Equal(1024, loaded[0].ExpectedNewSize);

        using var migratedDoc = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
        Assert.Equal(3, migratedDoc.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal(6L, migratedDoc.RootElement.GetProperty("Generation").GetInt64());
    }

    [Fact]
    public void Journal_MigratesAuthenticV077Schema2WithExactSha256_ToSchema3()
    {
        string jDir = UploadRecoveryJournal.JournalDirectoryOverride!;
        Directory.CreateDirectory(jDir);

        var v077Entries = new List<UploadJournalEntryV2_077>
        {
            new()
            {
                Id = "v077-entry-1",
                ResourceKey = "example.com|21|user",
                SiteKey = "example.com|21|user|2",
                Host = "example.com",
                Port = 21,
                User = "user",
                RemotePath = "/app.php",
                OldRemotePath = "/.app.php.old.ftpdxold",
                StagedCurrentMainRemotePath = "/.app.php.cur.ftpdxcur",
                ExpectedNewSize = 2048,
                State = UploadJournalState.ManualRestoreStaging
            }
        };
        string authenticV077Hash = UploadRecoveryJournal.ComputeEntriesSha256(v077Entries);
        var opts = new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
        string v077DocJson = JsonSerializer.Serialize(new
        {
            SchemaVersion = 2,
            Generation = 3L,
            UpdatedAtUtc = "2026-12-07T02:00:00Z",
            EntriesSha256 = authenticV077Hash,
            Entries = v077Entries
        }, opts);

        File.WriteAllText(UploadRecoveryJournal.JournalPath, v077DocJson, new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "3", new UTF8Encoding(false));

        var loaded = UploadRecoveryJournal.LoadForResourceStrict("example.com|21|user");
        Assert.Single(loaded);
        Assert.Equal("/.app.php.cur.ftpdxcur", loaded[0].StagedCurrentMainRemotePath);
        Assert.Equal(UploadJournalState.ManualRestoreStaging, loaded[0].State);
    }

    [Fact]
    public void Journal_MigratesV074NumericRollbackPending_AndProtectsAmbiguousV075Numeric()
    {
        string jDir = UploadRecoveryJournal.JournalDirectoryOverride!;
        Directory.CreateDirectory(jDir);

        string legacyJson = """
        [
          {
            "Id": "legacy-074",
            "SiteKey": "example.com|21|user|2",
            "Host": "example.com",
            "Port": 21,
            "User": "user",
            "RemotePath": "/a.php",
            "OldRemotePath": "/.a.php.old",
            "State": 5
          },
          {
            "Id": "legacy-075",
            "SiteKey": "example.com|21|user|2",
            "Host": "example.com",
            "Port": 21,
            "User": "user",
            "RemotePath": "/b.php",
            "OldRemotePath": "/.b.php.old",
            "OwnerProcessId": 999999,
            "OwnerInstanceId": "old-inst",
            "State": 5
          }
        ]
        """;
        File.WriteAllText(UploadRecoveryJournal.JournalPath, legacyJson, new UTF8Encoding(false));

        var loaded = UploadRecoveryJournal.LoadForResourceStrict("example.com|21|user");
        Assert.Equal(2, loaded.Count);
        Assert.Equal(UploadJournalState.RollbackPending, loaded.Find(x => x.Id == "legacy-074")!.State);
        Assert.Equal(UploadJournalState.ManualReviewRequired, loaded.Find(x => x.Id == "legacy-075")!.State);
    }

    [Fact]
    public void Journal_BlocksLegacyUnversionedArray_WhenGenerationSidecarAlreadyExists()
    {
        string jDir = UploadRecoveryJournal.JournalDirectoryOverride!;
        Directory.CreateDirectory(jDir);
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "10", new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.JournalPath, "[]", new UTF8Encoding(false));

        Assert.Throws<NonRetryableTransferException>(() =>
            UploadRecoveryJournal.LoadForResourceStrict("example.com|21|user"));
    }

    [Fact]
    public void Journal_RejectsMissingSha256_InvalidNumericAndStringState_AndCorruptGenerationSidecar()
    {
        string jDir = UploadRecoveryJournal.JournalDirectoryOverride!;
        Directory.CreateDirectory(jDir);

        string missingHashJson = """
        {
          "SchemaVersion": 3,
          "Generation": 1,
          "UpdatedAtUtc": "2026-12-07T00:00:00Z",
          "EntriesSha256": "",
          "Entries": []
        }
        """;
        File.WriteAllText(UploadRecoveryJournal.JournalPath, missingHashJson, new UTF8Encoding(false));
        Assert.Throws<NonRetryableTransferException>(() =>
            UploadRecoveryJournal.LoadForResourceStrict("example.com|21|user"));

        string invalidNumStateJson = """
        {
          "SchemaVersion": 3,
          "Generation": 1,
          "UpdatedAtUtc": "2026-12-07T00:00:00Z",
          "EntriesSha256": "deadbeef",
          "Entries": [{ "Id": "bad", "RemotePath": "/x", "State": 999 }]
        }
        """;
        File.WriteAllText(UploadRecoveryJournal.JournalPath, invalidNumStateJson, new UTF8Encoding(false));
        Assert.Throws<NonRetryableTransferException>(() =>
            UploadRecoveryJournal.LoadForResourceStrict("example.com|21|user"));

        string invalidStrStateJson = """
        {
          "SchemaVersion": 3,
          "Generation": 1,
          "UpdatedAtUtc": "2026-12-07T00:00:00Z",
          "EntriesSha256": "deadbeef",
          "Entries": [{ "Id": "bad2", "RemotePath": "/x", "State": "BogusUnknownState" }]
        }
        """;
        File.WriteAllText(UploadRecoveryJournal.JournalPath, invalidStrStateJson, new UTF8Encoding(false));
        Assert.Throws<NonRetryableTransferException>(() =>
            UploadRecoveryJournal.LoadForResourceStrict("example.com|21|user"));

        Directory.Delete(jDir, recursive: true);
        Directory.CreateDirectory(jDir);
        var e1 = new UploadJournalEntry
        {
            Id = "entry-ok",
            ResourceKey = "example.com|21|user",
            SiteKey = "example.com|21|user|2",
            Host = "example.com",
            Port = 21,
            User = "user",
            RemotePath = "/ok.php",
            State = UploadJournalState.TempUploadPending
        };
        UploadRecoveryJournal.RegisterNewStrict(e1);
        UploadRecoveryJournal.UnmarkActiveInProcess(e1.Id);

        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "NOT_A_NUMBER", new UTF8Encoding(false));
        Assert.Throws<NonRetryableTransferException>(() =>
            UploadRecoveryJournal.LoadForResourceStrict("example.com|21|user"));
    }

    [Fact]
    public void Journal_CorruptPrimary_NeverSilentlyFallsBackToStaleBak()
    {
        var e1 = new UploadJournalEntry
        {
            Id = "entry-1",
            ResourceKey = "example.com|21|user",
            SiteKey = "example.com|21|user|2",
            Host = "example.com",
            Port = 21,
            User = "user",
            RemotePath = "/index.php",
            State = UploadJournalState.TempUploadPending
        };
        UploadRecoveryJournal.RegisterNewStrict(e1);
        UploadRecoveryJournal.UnmarkActiveInProcess(e1.Id);

        File.WriteAllText(UploadRecoveryJournal.JournalPath, "{ corrupt json !!!", Encoding.UTF8);

        Assert.Throws<NonRetryableTransferException>(() =>
            UploadRecoveryJournal.LoadForResourceStrict("example.com|21|user"));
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
    public void Journal_PreserveCurrentStagedBeforeOverwrite_NeverDropsRestoreSourceWhenRestoringStagedCurrent()
    {
        var entry = new UploadJournalEntry
        {
            Id = "p101-test",
            ResourceKey = "example.com|21|user",
            RemotePath = "/index.php",
            StagedCurrentMainRemotePath = "/.index.php.A.ftpdxcur",
            State = UploadJournalState.ManualReviewRequired
        };

        UploadRecoveryJournal.PreserveCurrentStagedBeforeOverwrite(entry, "/.index.php.B.ftpdxcur");

        Assert.Equal("/.index.php.B.ftpdxcur", entry.StagedCurrentMainRemotePath);
        Assert.Contains("/.index.php.A.ftpdxcur", entry.StagedCurrentMainHistory);
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/.index.php.A.ftpdxcur", opIsDir: false));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/.index.php.B.ftpdxcur", opIsDir: false));
    }

    [Fact]
    public void Journal_ManualResolutionClaim_RejectsStaleUpdatedAt_WrongResource_AndNonMemberCandidate()
    {
        var e = new UploadJournalEntry
        {
            Id = "p204-entry",
            ResourceKey = "srv1.example.com|21|alice",
            SiteKey = "srv1.example.com|21|alice|2",
            Host = "srv1.example.com",
            Port = 21,
            User = "alice",
            RemotePath = "/app.php",
            OldRemotePath = "/.app.php.old.ftpdxold",
            State = UploadJournalState.ManualReviewRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(e);
        UploadRecoveryJournal.ReleaseClaimStrict(e.Id);

        var latest = UploadRecoveryJournal.LoadForResourceStrict("srv1.example.com|21|alice")[0];

        bool okWrongRes = UploadRecoveryJournal.TryClaimForManualResolutionStrict(
            e.Id, "sess2", out _, out _,
            expectedResourceKey: "other.example.com|21|alice",
            expectedUpdatedAtUtc: latest.UpdatedAtUtc,
            requiredAuxiliaryCandidates: new[] { "/.app.php.old.ftpdxold" });
        Assert.False(okWrongRes);

        bool okStale = UploadRecoveryJournal.TryClaimForManualResolutionStrict(
            e.Id, "sess2", out _, out _,
            expectedResourceKey: "srv1.example.com|21|alice",
            expectedUpdatedAtUtc: "2020-01-01T00:00:00.0000000Z",
            requiredAuxiliaryCandidates: new[] { "/.app.php.old.ftpdxold" });
        Assert.False(okStale);

        bool okNonMember = UploadRecoveryJournal.TryClaimForManualResolutionStrict(
            e.Id, "sess2", out _, out _,
            expectedResourceKey: "srv1.example.com|21|alice",
            expectedUpdatedAtUtc: latest.UpdatedAtUtc,
            requiredAuxiliaryCandidates: new[] { "/unrelated.php" });
        Assert.False(okNonMember);

        bool okValid = UploadRecoveryJournal.TryClaimForManualResolutionStrict(
            e.Id, "sess2", out var claimed, out _,
            expectedResourceKey: "srv1.example.com|21|alice",
            expectedUpdatedAtUtc: latest.UpdatedAtUtc,
            requiredAuxiliaryCandidates: new[] { "/.app.php.old.ftpdxold" });
        Assert.True(okValid);
        Assert.NotNull(claimed);
        UploadRecoveryJournal.ReleaseClaimStrict(e.Id);
    }

    [Fact]
    public void ExportManifest_RecordsActualFileSizeSha256_AndPartialFailureStatus()
    {
        string outDir = Path.Combine(_tempRoot, "export_manifest_test");
        Directory.CreateDirectory(outDir);
        string savedFile = Path.Combine(outDir, "MAIN_index.php");
        byte[] payload = Encoding.UTF8.GetBytes("<?php echo 'actual content'; ?>");
        File.WriteAllBytes(savedFile, payload);
        string expectedSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        var records = new List<FtpTransferEngine.RecoveryExportFileRecord>
        {
            new("MAIN", "/index.php", "MAIN_index.php", "Saved", payload.Length, expectedSha, 10, "", ""),
            new("OLD", "/.index.php.old", "", "Failed", -1, "", 20, "", "Connection dropped")
        };

        FtpTransferEngine.WriteRecoveryExportManifestAtomic(
            outDir, "e1", "example.com", 21, "user", "/index.php", completedAll: false, records);

        string manifestPath = Path.Combine(outDir, "recovery_export_manifest.json");
        Assert.True(File.Exists(manifestPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        Assert.False(doc.RootElement.GetProperty("completedAll").GetBoolean());
        Assert.Equal(1, doc.RootElement.GetProperty("savedCount").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("failedCount").GetInt32());
        var first = doc.RootElement.GetProperty("files")[0];
        Assert.Equal(payload.Length, first.GetProperty("actualSize").GetInt64());
        Assert.Equal(expectedSha, first.GetProperty("sha256").GetString());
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
    public async Task SafeMutation_DeleteDropsAfterServerExecution_NeverReissuesDeleteCommand()
    {
        int deleteCalls = 0;
        int reconnectCalls = 0;

        await Assert.ThrowsAsync<IOException>(() =>
            FtpSafeMutationExecutor.ExecuteDeleteOnceWithVerificationAsync(
                "/prod/config.php",
                deleteOnceAsync: _ =>
                {
                    deleteCalls++;
                    throw new IOException("Connection reset by peer after server deleted file");
                },
                reconnectForVerifyAsync: _ =>
                {
                    reconnectCalls++;
                    return Task.CompletedTask;
                },
                checkExistsThreeStateAsync: (_, _) => Task.FromResult(RemoteFileExistence.Exists),
                isProtocolRejection: _ => false,
                CancellationToken.None));

        Assert.Equal(1, deleteCalls);
        Assert.Equal(1, reconnectCalls);
    }

    [Fact]
    public async Task SafeMutation_RenameChecksDestBeforeRun_AndVerifiesResponseLossWithoutReissuing()
    {
        int renameCalls = 0;
        await Assert.ThrowsAsync<IOException>(() =>
            FtpSafeMutationExecutor.ExecuteRenameWithVerificationAsync(
                "/old.txt", "/dest.txt",
                checkExistsThreeStateAsync: (_, _) => Task.FromResult(RemoteFileExistence.Exists),
                renameOnceAsync: _ => { renameCalls++; return Task.CompletedTask; },
                reconnectForVerifyAsync: _ => Task.CompletedTask,
                isProtocolRejection: _ => false,
                CancellationToken.None));
        Assert.Equal(0, renameCalls);

        await Assert.ThrowsAsync<IOException>(() =>
            FtpSafeMutationExecutor.ExecuteRenameWithVerificationAsync(
                "/old.txt", "/dest.txt",
                checkExistsThreeStateAsync: (_, _) => Task.FromResult(RemoteFileExistence.Unknown),
                renameOnceAsync: _ => { renameCalls++; return Task.CompletedTask; },
                reconnectForVerifyAsync: _ => Task.CompletedTask,
                isProtocolRejection: _ => false,
                CancellationToken.None));
        Assert.Equal(0, renameCalls);

        int phase = 0;
        await FtpSafeMutationExecutor.ExecuteRenameWithVerificationAsync(
            "/old.txt", "/dest.txt",
            checkExistsThreeStateAsync: (p, _) =>
            {
                if (phase == 0) return Task.FromResult(RemoteFileExistence.NotFound);
                return Task.FromResult(p == "/old.txt" ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists);
            },
            renameOnceAsync: _ =>
            {
                renameCalls++;
                phase = 1;
                throw new IOException("Socket closed before 250 reply");
            },
            reconnectForVerifyAsync: _ => Task.CompletedTask,
            isProtocolRejection: _ => false,
            CancellationToken.None);
        Assert.Equal(1, renameCalls);
    }

    [Fact]
    public void BuildSafeLocalPath_DeterministicHashPreventsCrossBatchCollision_WhileKeepingNormalNamesClean()
    {
        string dlRoot = Path.Combine(_tempRoot, "dl_collisions");
        Directory.CreateDirectory(dlRoot);

        string p1 = FtpTransferEngine.BuildSafeLocalPath(dlRoot, "/data:a.csv");
        string p2 = FtpTransferEngine.BuildSafeLocalPath(dlRoot, "/data?a.csv");
        string p1Again = FtpTransferEngine.BuildSafeLocalPath(dlRoot, "/data:a.csv");
        string normal = FtpTransferEngine.BuildSafeLocalPath(dlRoot, "/sub/index.php");

        Assert.NotEqual(p1, p2, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(p1, p1Again);
        Assert.EndsWith(".csv", p1, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".csv", p2, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine(dlRoot, "sub", "index.php"), normal);

        string existingLower = Path.Combine(dlRoot, "config.php");
        File.WriteAllText(existingLower, "lower", Encoding.UTF8);
        string sameCase = FtpTransferEngine.ResolveDownloadLocalPathForDisk(dlRoot, existingLower, "/config.php", "example.com|21|u", wasTransformed: false);
        Assert.Equal(existingLower, sameCase);
    }

    [Fact]
    public void CandidateMetadataValidation_DetectsSizeTimestampDisappearanceAndUnknown()
    {
        var t1 = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
        var t2 = t1.AddSeconds(5);
        var exp = new FtpTransferEngine.ExpectedCandidateMetadata("/app.php", 1024, t1);

        Assert.Null(FtpTransferEngine.ValidateCandidateMetadataMatch(exp, RemoteFileExistence.Exists, 1024, t1));
        Assert.NotNull(FtpTransferEngine.ValidateCandidateMetadataMatch(exp, RemoteFileExistence.Exists, 2048, t1));
        Assert.NotNull(FtpTransferEngine.ValidateCandidateMetadataMatch(exp, RemoteFileExistence.Exists, 1024, t2));
        Assert.NotNull(FtpTransferEngine.ValidateCandidateMetadataMatch(exp, RemoteFileExistence.NotFound, -1, DateTime.MinValue));
        Assert.NotNull(FtpTransferEngine.ValidateCandidateMetadataMatch(exp, RemoteFileExistence.Unknown, -1, DateTime.MinValue));
    }

    [Fact]
    public async Task DisposableConnectionHolder_DisposesReplacedAndLatestConnectionsOnCancel()
    {
        var c1 = new FakeAsyncDisposableClient();
        var c2 = new FakeAsyncDisposableClient();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await using var holder = new DisposableConnectionHolder<FakeAsyncDisposableClient> { Current = c1 };
            await holder.ReplaceAsync(c2);
            Assert.True(c1.Disposed);
            Assert.False(c2.Disposed);
            throw new OperationCanceledException();
        });

        Assert.True(c1.Disposed);
        Assert.True(c2.Disposed);
    }

    [Fact]
    public void BuildAbortedBackupRetryItems_PreservesAllUploadAndMixedDownloadJobsWithScanErrors()
    {
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "user", "pw", EncryptionOption.ExplicitFtps);
        var jobs = new List<TransferJob>
        {
            new("/a.php", @"C:\a.php", 100, IsUpload: true),
            new("/b.php", @"C:\b.php", 200, IsUpload: false)
        };
        var scanErrs = new List<FailedTransferItem>
        {
            new(new TransferJob("/err", @"C:\err", 0, true, TransferJobKind.DirectoryScan), "Access denied", DateTime.Now, "k", "ftp.example.com", 21, "user", "s1")
        };

        var merged = FtpTransferEngine.BuildAbortedBackupRetryItems(jobs, scanErrs, "Disk full", conn, "s1");

        Assert.Equal(3, merged.Count);
        Assert.Contains(merged, x => x.Job.RemotePath == "/a.php" && x.ErrorMessage.Contains("Disk full"));
        Assert.Contains(merged, x => x.Job.RemotePath == "/b.php" && !x.Job.IsUpload);
        Assert.Contains(merged, x => x.Job.RemotePath == "/err");
    }

    [Fact]
    public void ExportManifest_RecordsIntegrityVerificationAndMatchedInspectedSize()
    {
        string outDir = Path.Combine(_tempRoot, "export_integrity_test");
        Directory.CreateDirectory(outDir);
        var records = new List<FtpTransferEngine.RecoveryExportFileRecord>
        {
            new("MAIN", "/a.php", "MAIN_a.php", "Saved", 512, "abcd", 512, "", "", "RemoteSizeVerified", true),
            new("OLD", "/.a.php.old", "OLD_a.php", "Saved", 400, "ef01", -1, "", "", "ServerSizeUnavailable_LocalSha256Only", false)
        };

        FtpTransferEngine.WriteRecoveryExportManifestAtomic(outDir, "e2", "example.com", 21, "u", "/a.php", completedAll: true, records);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "recovery_export_manifest.json"), Encoding.UTF8));
        var files = doc.RootElement.GetProperty("files");
        Assert.Equal("RemoteSizeVerified", files[0].GetProperty("integrityVerification").GetString());
        Assert.True(files[0].GetProperty("matchedInspectedSize").GetBoolean());
        Assert.Equal("ServerSizeUnavailable_LocalSha256Only", files[1].GetProperty("integrityVerification").GetString());
        Assert.False(files[1].GetProperty("matchedInspectedSize").GetBoolean());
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
    public void DownloadOwnership_SeparatesHashedSanitizedFileFromLiteralSameNameFile_AndParentDirCaseMismatch()
    {
        // P1-01: Batch 1 downloads /data:a.csv -> data_a_<hash>.csv; Batch 2 downloads literal /data_a_<hash>.csv -> MUST NOT overwrite!
        string dlRoot = Path.Combine(_tempRoot, "dl_ownership_cross_batch");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|alice";

        string sanitizedPath = FtpTransferEngine.BuildSafeLocalPath(dlRoot, "/data:a.csv", out bool transformed1);
        Assert.True(transformed1);
        string resolved1 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, sanitizedPath, "/data:a.csv", resKey, transformed1,
            finalPath => File.WriteAllText(finalPath, "FROM_COLON_FILE", new UTF8Encoding(false)));

        string literalRemoteName = "/" + Path.GetFileName(resolved1);
        string literalCandidate = FtpTransferEngine.BuildSafeLocalPath(dlRoot, literalRemoteName, out bool transformed2);
        Assert.False(transformed2);
        Assert.Equal(resolved1, literalCandidate, StringComparer.OrdinalIgnoreCase);

        // Ownership map detects conflict and steers literal file to a distinct non-overwriting path
        string resolved2 = FtpTransferEngine.ResolveDownloadLocalPathForDisk(dlRoot, literalCandidate, literalRemoteName, resKey, transformed2);
        Assert.NotEqual(resolved1, resolved2, StringComparer.OrdinalIgnoreCase);

        // Same remote file (/data:a.csv) re-downloaded maps back to resolved1 cleanly
        string resolved1Again = FtpTransferEngine.ResolveDownloadLocalPathForDisk(dlRoot, sanitizedPath, "/data:a.csv", resKey, transformed1);
        Assert.Equal(resolved1, resolved1Again, StringComparer.OrdinalIgnoreCase);

        // Parent directory case mismatch (/app/config.php vs /App/config.php on case-insensitive FS)
        string lowerDir = Path.Combine(dlRoot, "app");
        Directory.CreateDirectory(lowerDir);
        string lowerFile = Path.Combine(lowerDir, "config.php");
        File.WriteAllText(lowerFile, "LOWER_APP", Encoding.UTF8);
        DownloadPathOwnershipMap.RecordOwner(lowerFile, DownloadPathOwnershipMap.BuildSourceKey(resKey, "/app/config.php"));

        string upperCand = FtpTransferEngine.BuildSafeLocalPath(dlRoot, "/App/config.php", out bool tUpper);
        string resolvedUpper = FtpTransferEngine.ResolveDownloadLocalPathForDisk(dlRoot, upperCand, "/App/config.php", resKey, tUpper);
        if (OperatingSystem.IsWindows())
        {
            Assert.NotEqual(lowerFile, resolvedUpper, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void IsSameSizeLocalFile_DoesNotSkipWhenOwnedByDifferentRemoteFile()
    {
        // P1-01: skipSameSize must NOT skip when an existing same-size local file belongs to a different remote file
        string dlRoot = Path.Combine(_tempRoot, "dl_skip_owner");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|alice";

        string localFile = Path.Combine(dlRoot, "report.csv");
        // BOM なし UTF-8 で厳密に 10 バイトを書き込む（Encoding.UTF8 は 3 バイト BOM が付与され 13 バイトになるため使用しない）
        File.WriteAllText(localFile, "1234567890", new UTF8Encoding(false));
        long actualLen = new FileInfo(localFile).Length;
        Assert.Equal(10L, actualLen);
        DownloadPathOwnershipMap.RecordOwner(localFile, DownloadPathOwnershipMap.BuildSourceKey(resKey, "/old/report.csv"));

        var sameRemoteJob = new TransferJob("/old/report.csv", localFile, actualLen, IsUpload: false);
        var diffRemoteJob = new TransferJob("/new/report.csv", localFile, actualLen, IsUpload: false);

        Assert.True(FtpTransferEngine.IsSameSizeLocalFile(sameRemoteJob, skipSameSize: true, resKey));
        Assert.False(FtpTransferEngine.IsSameSizeLocalFile(diffRemoteJob, skipSameSize: true, resKey));
    }

    [Fact]
    public void CandidateMetadataValidation_DetectsNotFoundToExistsTransition()
    {
        // P2-05: Main file that was NotFound during inspection appearing before restore MUST be rejected
        var expNotFound = new FtpTransferEngine.ExpectedCandidateMetadata("/index.php", -1, DateTime.MinValue, RemoteFileExistence.NotFound);

        Assert.Null(FtpTransferEngine.ValidateCandidateMetadataMatch(expNotFound, RemoteFileExistence.NotFound, -1, DateTime.MinValue));
        Assert.NotNull(FtpTransferEngine.ValidateCandidateMetadataMatch(expNotFound, RemoteFileExistence.Exists, 128, DateTime.UtcNow));
        Assert.NotNull(FtpTransferEngine.ValidateCandidateMetadataMatch(expNotFound, RemoteFileExistence.Unknown, -1, DateTime.MinValue));
    }

    [Fact]
    public async Task BuildUploadPreviewAsync_RecordsScanErrorForMissingLocalFile()
    {
        // P2-06: Local file disappearing before scan must be recorded in ScanErrors instead of silently dropped
        string existingFile = Path.Combine(_tempRoot, "present.txt");
        string missingFile = Path.Combine(_tempRoot, "vanished_before_scan.txt");
        File.WriteAllText(existingFile, "hello", Encoding.UTF8);

        var preview = await FtpTransferEngine.BuildUploadPreviewAsync(
            new[] { existingFile, missingFile },
            "/public_html",
            onScanProgress: null,
            CancellationToken.None);

        Assert.Equal(1, preview.TotalFiles);
        Assert.Equal(1, preview.ScanErrorCount);
        Assert.NotNull(preview.ScanErrors);
        Assert.Single(preview.ScanErrors!);
        Assert.Equal(missingFile, preview.ScanErrors![0].Job.LocalPath);
    }

    [Fact]
    public async Task SafeMutation_CreateDirectoryRejectsFileConflict_AndDistinguishesDirectoryFromFile()
    {
        // P2-08: Network drop during CreateDirectory when a regular file exists at the same path -> FileConflict throws IOException!
        await Assert.ThrowsAsync<IOException>(() =>
            FtpSafeMutationExecutor.ExecuteCreateDirectoryWithVerificationAsync(
                "/public_html/assets",
                createOnceAsync: _ => throw new IOException("Connection dropped"),
                reconnectForVerifyAsync: _ => Task.CompletedTask,
                checkDirExistsStrictlyAsync: (_, _) => Task.FromResult(RemoteDirectoryExistence.FileConflict),
                isProtocolRejection: _ => false,
                CancellationToken.None));

        // When post-drop verification confirms DirectoryExists -> succeeds
        bool ok = await FtpSafeMutationExecutor.ExecuteCreateDirectoryWithVerificationAsync(
            "/public_html/assets",
            createOnceAsync: _ => throw new IOException("Connection dropped"),
            reconnectForVerifyAsync: _ => Task.CompletedTask,
            checkDirExistsStrictlyAsync: (_, _) => Task.FromResult(RemoteDirectoryExistence.DirectoryExists),
            isProtocolRejection: _ => false,
            CancellationToken.None);
        Assert.True(ok);

        // When CreateDirectory returns false due to FileConflict -> throws IOException
        await Assert.ThrowsAsync<IOException>(() =>
            FtpSafeMutationExecutor.ExecuteCreateDirectoryWithVerificationAsync(
                "/public_html/assets",
                createOnceAsync: _ => Task.FromResult(false),
                reconnectForVerifyAsync: _ => Task.CompletedTask,
                checkDirExistsStrictlyAsync: (_, _) => Task.FromResult(RemoteDirectoryExistence.FileConflict),
                isProtocolRejection: _ => false,
                CancellationToken.None));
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
    public void DownloadOwnership_CorruptMap_AndMutexTimeout_FailClosedWithoutOverwrite()
    {
        // P1-01: Corrupt download_path_map.json MUST throw NonRetryableTransferException (never silently return empty map)
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, "{ broken ownership json !!!", new UTF8Encoding(false));

        string dlRoot = Path.Combine(_tempRoot, "dl_fail_closed");
        Directory.CreateDirectory(dlRoot);
        string cand = Path.Combine(dlRoot, "index.php");

        Assert.Throws<NonRetryableTransferException>(() =>
            DownloadPathOwnershipMap.LoadSnapshotStrict());
        Assert.Throws<NonRetryableTransferException>(() =>
            DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                dlRoot, cand, "/index.php", "ftp.example.com|21|u", false,
                p => File.WriteAllText(p, "SHOULD_NOT_WRITE", new UTF8Encoding(false))));
        Assert.False(File.Exists(cand));

        // P1-01: Mutex timeout MUST throw TimeoutException (never fall back to overwriting candidate path)
        File.Delete(DownloadPathOwnershipMap.MapFilePath);
        DownloadPathOwnershipMap.LockTimeoutOverride = TimeSpan.FromMilliseconds(150);

        using var lockHeldEvent = new ManualResetEventSlim(false);
        using var releaseEvent = new ManualResetEventSlim(false);
        var holderThread = new Thread(() =>
        {
            using var mtx = new Mutex(false, DownloadPathOwnershipMap.GetMutexName());
            bool acq = false;
            try
            {
                acq = mtx.WaitOne(TimeSpan.FromSeconds(5));
                lockHeldEvent.Set();
                releaseEvent.Wait(TimeSpan.FromSeconds(5));
            }
            finally
            {
                if (acq) { try { mtx.ReleaseMutex(); } catch { } }
            }
        }) { IsBackground = true };
        holderThread.Start();
        Assert.True(lockHeldEvent.Wait(TimeSpan.FromSeconds(3)));

        try
        {
            Assert.Throws<TimeoutException>(() =>
                DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                    dlRoot, cand, "/index.php", "ftp.example.com|21|u", false,
                    p => File.WriteAllText(p, "SHOULD_NOT_WRITE_ON_TIMEOUT", new UTF8Encoding(false))));
            Assert.False(File.Exists(cand));
        }
        finally
        {
            releaseEvent.Set();
            holderThread.Join(3000);
        }
    }

    [Fact]
    public void DownloadOwnership_FailedFileMove_RollsBackReservationAndPreventsFalseSkip()
    {
        // P1-02: If File.Move fails after reservation, ownership MUST NOT remain committed for the new remote file
        string dlRoot = Path.Combine(_tempRoot, "dl_move_fail");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|alice";
        string localFile = Path.Combine(dlRoot, "config.php");
        File.WriteAllText(localFile, "1234567890", new UTF8Encoding(false));
        DownloadPathOwnershipMap.RecordOwner(localFile, DownloadPathOwnershipMap.BuildSourceKey(resKey, "/siteA/config.php"));

        // Attempt to commit /siteB/config.php -> resolved to alt path, simulate File.Move throwing IOException
        string altCand = FtpTransferEngine.ResolveDownloadLocalPathForDisk(dlRoot, localFile, "/siteB/config.php", resKey, false);
        Assert.NotEqual(localFile, altCand, StringComparer.OrdinalIgnoreCase);

        Assert.Throws<IOException>(() =>
            DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                dlRoot, altCand, "/siteB/config.php", resKey, true,
                _ => throw new IOException("Simulated disk lock during File.Move")));

        // Ownership for altCand must have been rolled back (not left as confirmed!)
        Assert.Null(DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(altCand));

        // Same-size skip must NOT skip an unconfirmed reservation entry either
        string pendingFile = Path.Combine(dlRoot, "pending.dat");
        File.WriteAllText(pendingFile, "1234567890", new UTF8Encoding(false));
        var unconfirmedMap = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(pendingFile)] = new DownloadOwnershipEntry
            {
                SourceKey = DownloadPathOwnershipMap.BuildSourceKey(resKey, "/pending.dat"),
                Confirmed = false
            }
        };
        var pendingJob = new TransferJob("/pending.dat", pendingFile, 10, IsUpload: false);
        Assert.False(FtpTransferEngine.IsSameSizeLocalFile(pendingJob, skipSameSize: true, resKey, unconfirmedMap));
    }

    [Fact]
    public void DownloadOwnership_ReDownloadingConflictingFile_ReusesExistingHashedAltWithoutProliferation()
    {
        // P2-03: File A -> report.csv, File B -> report_<hash>.csv; 2nd & 3rd download of File B MUST reuse report_<hash>.csv!
        string dlRoot = Path.Combine(_tempRoot, "dl_no_proliferate");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|alice";

        string baseCand = Path.Combine(dlRoot, "report.csv");
        string savedA = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, baseCand, "/dirA/report.csv", resKey, false,
            p => File.WriteAllText(p, "FILE_A", new UTF8Encoding(false)));
        Assert.Equal(baseCand, savedA, StringComparer.OrdinalIgnoreCase);

        // File B first download -> gets hashed alternative name
        string candB1 = FtpTransferEngine.ResolveDownloadLocalPathForDisk(dlRoot, baseCand, "/dirB/report.csv", resKey, false);
        string savedB1 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, candB1, "/dirB/report.csv", resKey, false,
            p => File.WriteAllText(p, "FILE_B_V1", new UTF8Encoding(false)));
        Assert.NotEqual(savedA, savedB1, StringComparer.OrdinalIgnoreCase);

        // File B second & third downloads -> MUST resolve to the EXACT same savedB1 (no _2, _3 proliferation!)
        string candB2 = FtpTransferEngine.ResolveDownloadLocalPathForDisk(dlRoot, baseCand, "/dirB/report.csv", resKey, false);
        Assert.Equal(savedB1, candB2, StringComparer.OrdinalIgnoreCase);

        string savedB2 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, candB2, "/dirB/report.csv", resKey, false,
            p => File.WriteAllText(p, "FILE_B_V2", new UTF8Encoding(false)));
        Assert.Equal(savedB1, savedB2, StringComparer.OrdinalIgnoreCase);

        string candB3 = FtpTransferEngine.ResolveDownloadLocalPathForDisk(dlRoot, baseCand, "/dirB/report.csv", resKey, false);
        Assert.Equal(savedB1, candB3, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void DownloadOwnership_Exceeding20000Entries_NeverEvictsExistingFiles_PrunesOnlyDeletedFiles()
    {
        // P1-01: Existing files must NEVER lose ownership protection even above 20,000 entries; only deleted files are pruned
        string dlRoot = Path.Combine(_tempRoot, "dl_prune_test");
        Directory.CreateDirectory(dlRoot);
        string realExistingFile = Path.Combine(dlRoot, "keep_me.csv");
        File.WriteAllText(realExistingFile, "IMPORTANT", new UTF8Encoding(false));

        var bigMap = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(realExistingFile)] = new DownloadOwnershipEntry
            {
                SourceKey = "ftp.example.com|21|u|/keep_me.csv",
                Confirmed = true
            }
        };
        for (int i = 0; i < 20050; i++)
        {
            string ghostPath = Path.Combine(dlRoot, $"deleted_ghost_{i}.tmp");
            bigMap[DownloadPathOwnershipMap.NormalizeLocalKey(ghostPath)] = new DownloadOwnershipEntry
            {
                SourceKey = $"ftp.example.com|21|u|/ghost_{i}.tmp",
                Confirmed = true
            };
        }

        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(bigMap), new UTF8Encoding(false));

        // Trigger a save which runs stale-entry pruning
        string anotherReal = Path.Combine(dlRoot, "second_real.csv");
        File.WriteAllText(anotherReal, "REAL2", new UTF8Encoding(false));
        DownloadPathOwnershipMap.RecordOwner(anotherReal, "ftp.example.com|21|u|/second_real.csv");

        // P1-02: NAS切断・アクセス不可による誤削除を防ぐため自動削除は完全廃止 -> 全 20,052 件が保護維持される
        var after = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Equal(20052, after.Count);
        Assert.Equal("ftp.example.com|21|u|/keep_me.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(realExistingFile));
        Assert.Equal("ftp.example.com|21|u|/second_real.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(anotherReal));
    }

    [Fact]
    public void PartitionRetryItems_PromotesRestoredLocalDirectoryFromFileTransferToDirectoryScan()
    {
        // P1-02: A local directory that vanished before scan (recorded as MissingLocalPath) is promoted to DirectoryScan once restored
        string restoredDir = Path.Combine(_tempRoot, "restored_nas_folder");
        Directory.CreateDirectory(restoredDir);
        File.WriteAllText(Path.Combine(restoredDir, "child.txt"), "hello", new UTF8Encoding(false));

        var vanishedJobAsFile = new FailedTransferItem(
            new TransferJob("/public_html/restored_nas_folder", restoredDir, 0, IsUpload: true, TransferJobKind.MissingLocalPath, _tempRoot),
            "Missing before scan", DateTime.Now, "k", "ftp.example.com", 21, "u", "s1");

        var (fileItems, dirScanItems) = FtpTransferEngine.PartitionRetryItems(new[] { vanishedJobAsFile });

        Assert.Empty(fileItems);
        Assert.Single(dirScanItems);
        Assert.Equal(TransferJobKind.DirectoryScan, dirScanItems[0].Job.Kind);
        Assert.Equal(restoredDir, dirScanItems[0].Job.LocalPath);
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
    public void DownloadOwnership_DotDotPrefixedFilenamesAndFolders_AreVerifiedNotBypassed_AndActualTraversalRejected()
    {
        // P1-01: "..report.csv" and "..config/app.php" are valid filenames/folders and MUST go through ownership verification!
        string dlRoot = Path.Combine(_tempRoot, "dl_dotdot_names");
        Directory.CreateDirectory(dlRoot);
        const string resA = "serverA.example.com|21|u";
        const string resB = "serverB.example.com|21|u";

        // 1) Server A saves /..report.csv
        string candA = FtpTransferEngine.BuildSafeLocalPath(dlRoot, "/..report.csv", out bool tA);
        string savedA = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, candA, "/..report.csv", resA, tA,
            (p, allowOverwrite) => File.WriteAllText(p, "SERVER_A_CONTENT", new UTF8Encoding(false)),
            candidateExistedBeforeDownload: false);
        Assert.Equal(Path.Combine(dlRoot, "..report.csv"), savedA, StringComparer.OrdinalIgnoreCase);

        // 2) Server B downloads /..report.csv -> MUST NOT bypass verification or overwrite Server A's file!
        string candB = FtpTransferEngine.BuildSafeLocalPath(dlRoot, "/..report.csv", out bool tB);
        string savedB = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, candB, "/..report.csv", resB, tB,
            (p, allowOverwrite) =>
            {
                Assert.False(allowOverwrite);
                File.WriteAllText(p, "SERVER_B_CONTENT", new UTF8Encoding(false));
            },
            candidateExistedBeforeDownload: true);
        Assert.NotEqual(savedA, savedB, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("SERVER_A_CONTENT", File.ReadAllText(savedA, Encoding.UTF8));
        Assert.Equal("SERVER_B_CONTENT", File.ReadAllText(savedB, Encoding.UTF8));

        // 3) "..config/app.php" folder also goes through ownership verification
        string cfgCand = FtpTransferEngine.BuildSafeLocalPath(dlRoot, "/..config/app.php", out bool tCfg);
        Directory.CreateDirectory(Path.GetDirectoryName(cfgCand)!);
        string savedCfgA = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, cfgCand, "/..config/app.php", resA, tCfg,
            (p, _) => File.WriteAllText(p, "CFG_A", new UTF8Encoding(false)),
            candidateExistedBeforeDownload: false);
        string resolvedCfgB = FtpTransferEngine.ResolveDownloadLocalPathForDisk(dlRoot, cfgCand, "/..config/app.php", resB, tCfg);
        Assert.NotEqual(savedCfgA, resolvedCfgB, StringComparer.OrdinalIgnoreCase);

        // 4) Actual parent traversal escaping baseDir MUST throw IOException (fail closed!)
        string escapingPath = Path.GetFullPath(Path.Combine(dlRoot, "..", "escaped.txt"));
        Assert.Throws<IOException>(() =>
            FtpTransferEngine.ResolveDownloadLocalPathWithOwnershipMap(
                dlRoot, escapingPath, "/escaped.txt", DownloadPathOwnershipMap.BuildSourceKey(resA, "/escaped.txt"), false, DownloadOwnershipIndex.Empty));
    }

    [Fact]
    public void DownloadOwnership_NasDisconnectedEntriesAbove20000_AreNeverAutoDeleted()
    {
        // P1-02: Even when NAS/offline paths return File.Exists()==false and count > 20,000, ownership entries remain 100% intact
        string dlRoot = Path.Combine(_tempRoot, "dl_nas_offline");
        Directory.CreateDirectory(dlRoot);
        string nasSimulatedPath = Path.Combine(_tempRoot, "offline_nas_share", "important.csv");

        var map = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(nasSimulatedPath)] = new DownloadOwnershipEntry
            {
                SourceKey = "nas.example.com|21|u|/important.csv",
                Confirmed = true
            }
        };
        for (int i = 0; i < 20010; i++)
        {
            string p = Path.Combine(_tempRoot, "offline_nas_share", $"file_{i}.dat");
            map[DownloadPathOwnershipMap.NormalizeLocalKey(p)] = new DownloadOwnershipEntry
            {
                SourceKey = $"nas.example.com|21|u|/file_{i}.dat",
                Confirmed = true
            };
        }

        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(map), new UTF8Encoding(false));

        string localFile = Path.Combine(dlRoot, "local.txt");
        File.WriteAllText(localFile, "LOCAL", new UTF8Encoding(false));
        DownloadPathOwnershipMap.RecordOwner(localFile, "local.example.com|21|u|/local.txt");

        Assert.Equal("nas.example.com|21|u|/important.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(nasSimulatedPath));
    }

    [Fact]
    public void DownloadOwnership_LegacyV0712StringFormat_MigratesAsUnconfirmed_AndMissingConfirmedIsRejected()
    {
        // P2-03: Legacy v0.7.12 string values MUST load as Confirmed=false (prevents false skip while still blocking overwrite by other remote files)
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "dl_legacy_0712");
        Directory.CreateDirectory(dlRoot);
        string localFile = Path.Combine(dlRoot, "data.csv");
        File.WriteAllText(localFile, "1234567890", new UTF8Encoding(false));

        const string resKey = "ftp.example.com|21|alice";
        string legacyJson = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(localFile)] = DownloadPathOwnershipMap.BuildSourceKey(resKey, "/siteA/data.csv")
        });
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, legacyJson, new UTF8Encoding(false));

        // 1) Loaded entry is NOT Confirmed (prevents false skipSameSize!)
        var entry = DownloadPathOwnershipMap.TryGetEntryStrict(localFile);
        Assert.NotNull(entry);
        Assert.False(entry!.Confirmed);
        var sameJob = new TransferJob("/siteA/data.csv", localFile, 10, IsUpload: false);
        Assert.False(FtpTransferEngine.IsSameSizeLocalFile(sameJob, skipSameSize: true, resKey));

        // 2) Still protects against overwrite by a DIFFERENT remote file!
        string resolvedOther = FtpTransferEngine.ResolveDownloadLocalPathForDisk(dlRoot, localFile, "/siteB/data.csv", resKey, false);
        Assert.NotEqual(localFile, resolvedOther, StringComparer.OrdinalIgnoreCase);

        // 3) New object format missing required "Confirmed" boolean MUST fail closed as corrupt!
        string missingConfirmedJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(localFile)] = new { SourceKey = DownloadPathOwnershipMap.BuildSourceKey(resKey, "/siteA/data.csv") }
        });
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, missingConfirmedJson, new UTF8Encoding(false));
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());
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
    public void DownloadOwnership_BatchCollisionResolution_LoadsJsonOnlyOnceAndUsesO1ReverseLookup()
    {
        // P2-05: Resolving 500 download jobs with a shared DownloadOwnershipIndex performs ONLY 1 disk load!
        string dlRoot = Path.Combine(_tempRoot, "dl_perf_batch");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|perf";

        // Seed an existing conflict so reverse lookup is exercised
        string existingConflict = Path.Combine(dlRoot, "item_0.csv");
        File.WriteAllText(existingConflict, "OTHER", new UTF8Encoding(false));
        DownloadPathOwnershipMap.RecordOwner(existingConflict, "other.example.com|21|u|/item_0.csv");

        string reusedAlt = FtpTransferEngine.ResolveDownloadLocalPathForDisk(dlRoot, existingConflict, "/item_0.csv", resKey, false);
        File.WriteAllText(reusedAlt, "MINE", new UTF8Encoding(false));
        DownloadPathOwnershipMap.RecordOwner(reusedAlt, DownloadPathOwnershipMap.BuildSourceKey(resKey, "/item_0.csv"));

        var jobs = new List<TransferJob>(500);
        for (int i = 0; i < 500; i++)
        {
            string rem = $"/item_{i}.csv";
            string loc = Path.Combine(dlRoot, $"item_{i}.csv");
            jobs.Add(new TransferJob(rem, loc, 100, IsUpload: false, TransferJobKind.FileTransfer, dlRoot));
        }

        DownloadPathOwnershipMap.ResetDiskLoadCount();
        var sharedIndex = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        var resolved = FtpTransferEngine.DeduplicateAndResolveDownloadCollisions(jobs, null, resKey, sharedIndex);

        Assert.Equal(1, DownloadPathOwnershipMap.DiskLoadCount);
        Assert.Equal(500, resolved.Count);
        Assert.Equal(reusedAlt, resolved[0].LocalPath, StringComparer.OrdinalIgnoreCase);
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
    public void DownloadOwnership_UntrackedFileCreatedDuringDownload_IsNotOverwritten()
    {
        // P2-07: Destination did NOT exist when download started (candidateExistedBeforeDownload=false),
        // then another app created an untracked file at that path before commit -> MUST redirect & pass allowOverwrite=false!
        string dlRoot = Path.Combine(_tempRoot, "dl_external_race");
        Directory.CreateDirectory(dlRoot);
        string dest = Path.Combine(dlRoot, "live.csv");

        // External app creates dest while download is in flight
        File.WriteAllText(dest, "CREATED_BY_EXTERNAL_APP", new UTF8Encoding(false));

        bool observedAllowOverwrite = true;
        string finalSaved = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot,
            dest,
            "/live.csv",
            "ftp.example.com|21|u",
            wasTransformed: false,
            (resolvedPath, allowOverwrite) =>
            {
                observedAllowOverwrite = allowOverwrite;
                File.WriteAllText(resolvedPath, "DOWNLOADED_FROM_FTP", new UTF8Encoding(false));
            },
            candidateExistedBeforeDownload: false);

        Assert.False(observedAllowOverwrite);
        Assert.NotEqual(dest, finalSaved, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("CREATED_BY_EXTERNAL_APP", File.ReadAllText(dest, Encoding.UTF8));
        Assert.Equal("DOWNLOADED_FROM_FTP", File.ReadAllText(finalSaved, Encoding.UTF8));
    }

    [Fact]
    public async Task DownloadRetry_ExternalFileCreatedBeforeRetry_NeverRelaxesOverwriteProtection()
    {
        // P1-01: End-to-end ExecuteWithRetryAsync test:
        // Attempt 1 starts when dest does NOT exist -> external app creates dest -> network IOException triggers retry ->
        // Attempt 2 MUST keep existedAtFirstAttempt=false, redirect to safe alternative path with allowOverwrite=false!
        string dlRoot = Path.Combine(_tempRoot, "dl_retry_external_race");
        Directory.CreateDirectory(dlRoot);
        string dest = Path.Combine(dlRoot, "report.csv");

        bool existedAtFirstAttempt = File.Exists(dest);
        Assert.False(existedAtFirstAttempt);

        await using var engine = new FtpTransferEngine();
        int attemptCount = 0;
        bool observedAllowOverwrite = true;
        string finalSavedPath = "";

        var (ok, lastErr, isAuthFatal) = await engine.ExecuteWithRetryAsync(
            async _ =>
            {
                await Task.Yield();
                attemptCount++;
                if (attemptCount == 1)
                {
                    // External app creates dest mid-transfer, then transient FTP error occurs
                    File.WriteAllText(dest, "EXTERNAL_APP_DATA", new UTF8Encoding(false));
                    throw new IOException("Simulated transient FTP socket reset");
                }

                finalSavedPath = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                    dlRoot,
                    dest,
                    "/report.csv",
                    "ftp.example.com|21|u",
                    wasTransformed: false,
                    (resolvedPath, allowOverwrite) =>
                    {
                        observedAllowOverwrite = allowOverwrite;
                        string tmp = resolvedPath + ".tmp";
                        File.WriteAllText(tmp, "FTP_DOWNLOADED_DATA", new UTF8Encoding(false));
                        File.Move(tmp, resolvedPath, overwrite: allowOverwrite);
                    },
                    candidateExistedBeforeDownload: existedAtFirstAttempt);
            },
            reconnect: _ => Task.CompletedTask,
            targetName: "/report.csv",
            log: _ => { },
            CancellationToken.None);

        Assert.True(ok, lastErr ?? "");
        Assert.False(isAuthFatal);
        Assert.Equal(2, attemptCount);
        Assert.False(observedAllowOverwrite);
        Assert.NotEqual(dest, finalSavedPath, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("EXTERNAL_APP_DATA", File.ReadAllText(dest, Encoding.UTF8));
        Assert.Equal("FTP_DOWNLOADED_DATA", File.ReadAllText(finalSavedPath, Encoding.UTF8));

        // Also verify: if an external process races right before File.Move(overwrite: false),
        // CommitDownloadedFileAtomically throws NonRetryableTransferException so ExecuteWithRetryAsync stops at 1 attempt!
        string raceDest = Path.Combine(dlRoot, "race2.csv");
        int conflictAttempts = 0;
        var (ok2, _, _) = await engine.ExecuteWithRetryAsync(
            async _ =>
            {
                await Task.Yield();
                conflictAttempts++;
                DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                    dlRoot,
                    raceDest,
                    "/race2.csv",
                    "ftp.example.com|21|u",
                    wasTransformed: false,
                    (resolvedPath, allowOverwrite) =>
                    {
                        Assert.False(allowOverwrite);
                        // Simulate external race creating resolvedPath between Resolve and File.Move
                        File.WriteAllText(resolvedPath, "EXTERNAL_RACE_WIN", new UTF8Encoding(false));
                        string tmp = resolvedPath + ".tmp";
                        File.WriteAllText(tmp, "FTP_DATA", new UTF8Encoding(false));
                        try
                        {
                            File.Move(tmp, resolvedPath, overwrite: allowOverwrite);
                        }
                        finally
                        {
                            if (File.Exists(tmp)) File.Delete(tmp);
                        }
                    },
                    candidateExistedBeforeDownload: false);
            },
            reconnect: _ => Task.CompletedTask,
            targetName: "/race2.csv",
            log: _ => { },
            CancellationToken.None);

        Assert.False(ok2);
        Assert.Equal(1, conflictAttempts);
        Assert.Equal("EXTERNAL_RACE_WIN", File.ReadAllText(raceDest, Encoding.UTF8));
        Assert.Null(DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(raceDest));
    }

    [Fact]
    public void BatchCollisionAlias_NeverOverwritesOrFalseSkipsExistingUntrackedFile()
    {
        // P1-02: Exact review scenario:
        // /data:a.csv -> data_a_<hash>.csv AND /data_a_<hash>.csv in the SAME batch,
        // while an unrelated untracked file already exists at the first batch-collision alias name!
        string dlRoot = Path.Combine(_tempRoot, "dl_batch_alias_collision");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|u";

        string sanitized = FtpTransferEngine.BuildSafeLocalPath(dlRoot, "/data:a.csv", out bool t1);
        Assert.True(t1);
        string literalName = Path.GetFileName(sanitized);
        string literalRemote = "/" + literalName;

        // Pre-compute what the first batch-collision alias name would be and place an unrelated untracked file there!
        string expectedKey2 = DownloadPathOwnershipMap.BuildSourceKey(resKey, literalRemote);
        string hash2 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(expectedKey2))).ToLowerInvariant()[..8];
        string firstAliasPath = Path.Combine(
            dlRoot,
            $"{Path.GetFileNameWithoutExtension(literalName)}_{hash2}{Path.GetExtension(literalName)}");
        File.WriteAllText(firstAliasPath, "1234567890", new UTF8Encoding(false)); // 10 bytes, untracked!

        var rawJobs = new List<TransferJob>
        {
            new("/data:a.csv", sanitized, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot),
            new(literalRemote, Path.Combine(dlRoot, literalName), 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot)
        };

        var idx = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        var resolved = FtpTransferEngine.DeduplicateAndResolveDownloadCollisions(rawJobs, null, resKey, idx);
        Assert.Equal(2, resolved.Count);

        var secondJob = resolved[1];
        Assert.True(secondJob.IsCollisionAlias);
        // Must have skipped firstAliasPath because an untracked file exists there!
        Assert.NotEqual(firstAliasPath, secondJob.LocalPath, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(resolved[0].LocalPath, secondJob.LocalPath, StringComparer.OrdinalIgnoreCase);

        // Even if an aliased/sanitized job points at an existing untracked same-size file, skipSameSize MUST NOT skip it!
        var aliasedUntrackedJob = new TransferJob(literalRemote, firstAliasPath, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot, IsCollisionAlias: true);
        Assert.False(FtpTransferEngine.IsSameSizeLocalFile(aliasedUntrackedJob, skipSameSize: true, resKey));

        // And CommitDownloadedFileAtomically with wasTransformed=true MUST NOT overwrite firstAliasPath!
        string committed = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot,
            firstAliasPath,
            literalRemote,
            resKey,
            wasTransformed: true,
            (resolvedPath, allowOverwrite) =>
            {
                Assert.False(allowOverwrite);
                File.WriteAllText(resolvedPath, "NEW_LITERAL_DATA", new UTF8Encoding(false));
            },
            candidateExistedBeforeDownload: true);
        Assert.NotEqual(firstAliasPath, committed, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("1234567890", File.ReadAllText(firstAliasPath, Encoding.UTF8));
    }

    [Fact]
    public void LiveSkipVerification_DetectsMidBatchOwnershipChangeByAnotherProcess()
    {
        // P2-03: Batch snapshot was taken BEFORE Process B saved /other/report.csv -> report.csv (10 bytes).
        // Stage 1 snapshot says skip candidate, Stage 2 live verification MUST detect Process B's update and return false!
        string dlRoot = Path.Combine(_tempRoot, "dl_live_skip_check");
        Directory.CreateDirectory(dlRoot);
        const string resKeyA = "serverA.example.com|21|u";
        const string resKeyB = "serverB.example.com|21|u";

        string localFile = Path.Combine(dlRoot, "report.csv");
        // Snapshot taken at batch start (empty ownership map)
        var staleSnapshot = DownloadPathOwnershipMap.LoadSnapshotStrict();

        // Meanwhile Process B downloads serverB:/report.csv to localFile and records ownership
        File.WriteAllText(localFile, "1234567890", new UTF8Encoding(false));
        DownloadPathOwnershipMap.RecordOwner(localFile, DownloadPathOwnershipMap.BuildSourceKey(resKeyB, "/report.csv"));

        var jobA = new TransferJob("/report.csv", localFile, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot);

        // Stale snapshot alone would falsely return true:
        Assert.True(FtpTransferEngine.IsSameSizeLocalFile(jobA, skipSameSize: true, resKeyA, staleSnapshot));
        // Two-stage live verified check MUST return false!
        Assert.False(FtpTransferEngine.ShouldSkipSameSizeDownloadLiveVerified(jobA, skipSameSize: true, resKeyA, staleSnapshot));

        // Whereas for serverB itself (actual owner), live verified check returns true!
        var jobB = new TransferJob("/report.csv", localFile, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot);
        Assert.True(FtpTransferEngine.ShouldSkipSameSizeDownloadLiveVerified(jobB, skipSameSize: true, resKeyB, staleSnapshot));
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
    public void RootPathNormalization_PreservesDriveRootAndUncRootSemantics()
    {
        // P2-05: C:\, D:\, and UNC share roots must NEVER be stripped to relative "C:" or fail containment checks
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(@"C:\", FtpTransferEngine.NormalizeDirectoryPathPreservingRoot(@"C:\"));
            Assert.Equal(@"D:\", FtpTransferEngine.NormalizeDirectoryPathPreservingRoot(@"D:\"));
            Assert.Equal(@"C:\Download", FtpTransferEngine.NormalizeDirectoryPathPreservingRoot(@"C:\Download\"));
            Assert.Equal(@"C:\", FtpTransferEngine.EnsureTrailingDirectorySeparator(@"C:\"));
            Assert.Equal(@"C:\Download\", FtpTransferEngine.EnsureTrailingDirectorySeparator(@"C:\Download"));

            Assert.True(FtpTransferEngine.IsPathUnderDirectory(@"C:\report.csv", @"C:\"));
            Assert.True(FtpTransferEngine.IsPathUnderDirectory(@"D:\sub\file.txt", @"D:\"));
            Assert.False(FtpTransferEngine.IsPathUnderDirectory(@"D:\report.csv", @"C:\"));

            string builtRoot = FtpTransferEngine.BuildSafeLocalPath(@"C:\", "/report.csv");
            Assert.Equal(@"C:\report.csv", builtRoot, StringComparer.OrdinalIgnoreCase);

            string resolvedRoot = FtpTransferEngine.ResolveDownloadLocalPathWithOwnershipMap(
                @"C:\", @"C:\report.csv", "/report.csv", "h|21|u|/report.csv", false, DownloadOwnershipIndex.Empty);
            Assert.Equal(@"C:\report.csv", resolvedRoot, StringComparer.OrdinalIgnoreCase);

            // UNC root test
            string uncBase = FtpTransferEngine.NormalizeDirectoryPathPreservingRoot(@"\\fileserver\share\");
            Assert.True(FtpTransferEngine.IsPathUnderDirectory(@"\\fileserver\share\data.csv", uncBase));
            Assert.False(FtpTransferEngine.IsPathUnderDirectory(@"\\fileserver\other\data.csv", uncBase));
            string resolvedUnc = FtpTransferEngine.ResolveDownloadLocalPathWithOwnershipMap(
                @"\\fileserver\share\", @"\\fileserver\share\data.csv", "/data.csv", "h|21|u|/data.csv", false, DownloadOwnershipIndex.Empty);
            Assert.Equal(@"\\fileserver\share\data.csv", resolvedUnc, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void DownloadOwnershipWal_CommitsHundredsOfFilesWithZeroFullBaseRewrites_AndCompactsCleanly()
    {
        // P2-06: Seed 20,000 base entries, then commit 200 files via CommitDownloadedFileAtomically ->
        // Must perform <= 1 full base load and 0 full base saves (using O(1) WAL appends instead!),
        // then compact cleanly when CompactThresholdOverride is reached.
        string dlRoot = Path.Combine(_tempRoot, "dl_wal_perf");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|wal";

        var seedMap = new Dictionary<string, DownloadOwnershipEntry>(20000, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 20000; i++)
        {
            string p = Path.Combine(dlRoot, $"seed_{i}.dat");
            seedMap[DownloadPathOwnershipMap.NormalizeLocalKey(p)] = new DownloadOwnershipEntry
            {
                SourceKey = $"{resKey}|/seed_{i}.dat",
                Confirmed = true
            };
        }
        Directory.CreateDirectory(DownloadPathOwnershipMap.MapDirectoryOverride!);
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(seedMap), new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        DownloadPathOwnershipMap.ResetMetrics();
        DownloadPathOwnershipMap.CompactThresholdOverride = 2000;

        for (int i = 0; i < 200; i++)
        {
            string dest = Path.Combine(dlRoot, $"new_{i}.csv");
            string saved = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                dlRoot, dest, $"/new_{i}.csv", resKey, false,
                (p, _) => File.WriteAllText(p, "OK", new UTF8Encoding(false)),
                candidateExistedBeforeDownload: false);
            Assert.Equal(dest, saved, StringComparer.OrdinalIgnoreCase);
        }

        // O(1) WAL performance guarantee: only 1 full base load, 0 full base rewrites, 400 tiny WAL appends (200 reserve + 200 confirm)!
        Assert.Equal(1, DownloadPathOwnershipMap.DiskLoadCount);
        Assert.Equal(0, DownloadPathOwnershipMap.FullBaseSaveCount);
        Assert.Equal(400, DownloadPathOwnershipMap.WalAppendCount);
        Assert.True(File.Exists(DownloadPathOwnershipMap.WalFilePath));

        // Full reload verifies all 20,200 entries are present and confirmed
        var fullReload = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Equal(20200, fullReload.Count);
        Assert.Equal($"{resKey}|/new_199.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(Path.Combine(dlRoot, "new_199.csv")));

        // Trigger compaction by lowering threshold
        DownloadPathOwnershipMap.CompactThresholdOverride = 10;
        string trig = Path.Combine(dlRoot, "trigger_compact.csv");
        DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, trig, "/trigger_compact.csv", resKey, false,
            (p, _) => File.WriteAllText(p, "COMPACT", new UTF8Encoding(false)),
            candidateExistedBeforeDownload: false);

        Assert.Equal(1, DownloadPathOwnershipMap.FullBaseSaveCount);
        Assert.False(File.Exists(DownloadPathOwnershipMap.WalFilePath));
        Assert.Equal(20201, DownloadPathOwnershipMap.LoadSnapshotStrict().Count);
    }

    [Fact]
    public void DownloadOwnershipWal_ExternalProcessDeltaSync_AndCorruptWalFailClosed()
    {
        // P2-06: External process appending a WAL record is synced incrementally with 0 extra full base loads;
        // corrupt WAL fails closed with NonRetryableTransferException and preserves .corrupt backup!
        string dlRoot = Path.Combine(_tempRoot, "dl_wal_external");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|u";

        string f1 = Path.Combine(dlRoot, "f1.csv");
        File.WriteAllText(f1, "1", new UTF8Encoding(false));
        DownloadPathOwnershipMap.RecordOwner(f1, $"{resKey}|/f1.csv");
        DownloadPathOwnershipMap.ResetMetrics();

        // Simulate another v0.7.22 process appending a properly hash-chained WAL record directly to download_path_map.wal
        string firstLine = File.ReadAllLines(DownloadPathOwnershipMap.WalFilePath, Encoding.UTF8).Last(l => !string.IsNullOrWhiteSpace(l));
        var prevRec = JsonSerializer.Deserialize<DownloadOwnershipWalRecord>(firstLine)!;
        string f2 = Path.Combine(dlRoot, "f2.csv");
        var extRec = new DownloadOwnershipWalRecord
        {
            Op = "S",
            K = DownloadPathOwnershipMap.NormalizeLocalKey(f2),
            S = $"{resKey}|/f2.csv",
            C = true,
            P = "",
            G = 1,
            Seq = 2,
            PrevH = prevRec.H
        };
        extRec.H = DownloadPathOwnershipMap.ComputeWalRecordChainHash(extRec.PrevH, extRec);
        string extLine = JsonSerializer.Serialize(extRec) + "\n";
        File.AppendAllText(DownloadPathOwnershipMap.WalFilePath, extLine, new UTF8Encoding(false));

        // Incremental delta sync picks up f2 WITHOUT triggering a full base reload!
        Assert.Equal($"{resKey}|/f2.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(f2));
        Assert.Equal(0, DownloadPathOwnershipMap.DiskLoadCount);

        // Corrupt WAL line -> MUST fail closed!
        File.AppendAllText(DownloadPathOwnershipMap.WalFilePath, "{ broken wal line !!!\n", new UTF8Encoding(false));
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(f2));
    }

    [Fact]
    public void DownloadOwnershipWal_GenerationSidecar_DetectsMissingWal_LegacyDowngrade_WrongGen_SeqGap_MissingNewline_AndInterruptedCompaction()
    {
        string dlRoot = Path.Combine(_tempRoot, "dl_wal_gen_strict");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|u";

        string f1 = Path.Combine(dlRoot, "f1.csv");
        File.WriteAllText(f1, "1", new UTF8Encoding(false));
        DownloadPathOwnershipMap.RecordOwner(f1, $"{resKey}|/f1.csv");
        Assert.True(File.Exists(DownloadPathOwnershipMap.GenFilePath));
        Assert.True(File.Exists(DownloadPathOwnershipMap.WalFilePath));

        // 1) Missing WAL while sidecar expects WAL -> MUST fail closed
        string savedWal = File.ReadAllText(DownloadPathOwnershipMap.WalFilePath, Encoding.UTF8);
        File.Delete(DownloadPathOwnershipMap.WalFilePath);
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());

        // 2) Truncated WAL missing trailing newline -> MUST fail closed
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, savedWal.TrimEnd('\r', '\n'), new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());

        // 3) Wrong generation in WAL -> MUST fail closed
        string wrongGenLine = JsonSerializer.Serialize(new DownloadOwnershipWalRecord
        {
            Op = "S", K = DownloadPathOwnershipMap.NormalizeLocalKey(f1), S = $"{resKey}|/f1.csv", C = true, G = 99, Seq = 1
        }) + "\n";
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, wrongGenLine, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());

        // 4) Sequence gap in WAL -> MUST fail closed
        string gapSeqLine = JsonSerializer.Serialize(new DownloadOwnershipWalRecord
        {
            Op = "S", K = DownloadPathOwnershipMap.NormalizeLocalKey(f1), S = $"{resKey}|/f1.csv", C = true, G = 1, Seq = 5
        }) + "\n";
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, gapSeqLine, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());

        // Restore valid WAL and compact to Generation 2 (SchemaVersion = 2)
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, savedWal, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        DownloadPathOwnershipMap.CompactNowStrict();
        Assert.False(File.Exists(DownloadPathOwnershipMap.WalFilePath));
        using (var baseDoc = JsonDocument.Parse(File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8)))
        {
            Assert.Equal(DownloadOwnershipBaseDocument.CurrentSchemaVersion, baseDoc.RootElement.GetProperty("SchemaVersion").GetInt32());
            Assert.Equal(2L, baseDoc.RootElement.GetProperty("Generation").GetInt64());
        }

        // 5) Interrupted compaction: base JSON at Gen 2, old Gen 1 WAL still on disk -> recovers cleanly!
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, savedWal, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        var recovered = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Single(recovered);
        Assert.False(File.Exists(DownloadPathOwnershipMap.WalFilePath));

        // 6) Old version overwrote base JSON with legacy flat format while .gen sidecar is at Generation 2 -> MUST fail closed!
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, """{"C:\\a.csv":{"SourceKey":"h|21|u|/a.csv","Confirmed":true}}""", new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());
    }

    [Fact]
    public void DownloadOwnership_PastOwnershipWithDeletedLocalFile_NeverOverwritesNewlyCreatedExternalFile()
    {
        string dlRoot = Path.Combine(_tempRoot, "dl_past_owner_deleted");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|u";
        string dest = Path.Combine(dlRoot, "report.csv");

        string tmp1 = FtpTransferEngine.BuildIndependentLocalTempPath(dest);
        File.WriteAllText(tmp1, "OLD_FTP_DATA", new UTF8Encoding(false));
        string saved1 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, dest, "/report.csv", resKey, false,
            (resolved, allowOverwrite) => File.Move(tmp1, resolved, overwrite: allowOverwrite),
            candidateExistedBeforeDownload: false);
        Assert.Equal(dest, saved1, StringComparer.OrdinalIgnoreCase);

        File.Delete(dest);
        Assert.False(File.Exists(dest));
        bool existedAtStart = File.Exists(dest);
        Assert.False(existedAtStart);

        File.WriteAllText(dest, "NEW_EXTERNAL_APP_DATA", new UTF8Encoding(false));

        string tmp2 = FtpTransferEngine.BuildIndependentLocalTempPath(dest);
        File.WriteAllText(tmp2, "SECOND_FTP_DATA", new UTF8Encoding(false));
        bool observedAllowOverwrite = true;
        string saved2 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, dest, "/report.csv", resKey, false,
            (resolved, allowOverwrite) =>
            {
                observedAllowOverwrite = allowOverwrite;
                File.Move(tmp2, resolved, overwrite: allowOverwrite);
            },
            candidateExistedBeforeDownload: existedAtStart);

        Assert.False(observedAllowOverwrite);
        Assert.NotEqual(dest, saved2, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("NEW_EXTERNAL_APP_DATA", File.ReadAllText(dest, Encoding.UTF8));
        Assert.Equal("SECOND_FTP_DATA", File.ReadAllText(saved2, Encoding.UTF8));

        // P1-02 (v0.7.29): Delete the aliased file AND simulate an app restart (cold reload from disk)!
        // Old confirmed ownership on dest MUST have been invalidated and persisted as ExternalFileOwnerSentinel!
        File.Delete(saved2);
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var destEntryAfterRestart = DownloadPathOwnershipMap.TryGetEntryStrict(dest);
        Assert.NotNull(destEntryAfterRestart);
        Assert.False(destEntryAfterRestart!.Confirmed);
        Assert.Equal(DownloadPathOwnershipMap.ExternalFileOwnerSentinel, destEntryAfterRestart.SourceKey);
        Assert.Null(DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(dest));

        // Same-size skip MUST NOT skip the external file even when remote size matches exact byte length!
        long extSize = new FileInfo(dest).Length;
        var sameSizeJob = new TransferJob("/report.csv", dest, extSize, IsUpload: false, TransferJobKind.FileTransfer, dlRoot);
        Assert.False(FtpTransferEngine.IsSameSizeLocalFile(sameSizeJob, skipSameSize: true, resKey));

        // 3rd download (dest now ALREADY existed at start!): MUST STILL NOT overwrite external file B!
        string tmp3 = FtpTransferEngine.BuildIndependentLocalTempPath(dest);
        File.WriteAllText(tmp3, "THIRD_FTP_DATA", new UTF8Encoding(false));
        bool observedOverwrite3 = true;
        string saved3 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, dest, "/report.csv", resKey, false,
            (resolved, allowOverwrite) =>
            {
                observedOverwrite3 = allowOverwrite;
                File.Move(tmp3, resolved, overwrite: allowOverwrite);
            },
            candidateExistedBeforeDownload: true);

        Assert.False(observedOverwrite3);
        Assert.NotEqual(dest, saved3, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("NEW_EXTERNAL_APP_DATA", File.ReadAllText(dest, Encoding.UTF8));
        Assert.Equal("THIRD_FTP_DATA", File.ReadAllText(saved3, Encoding.UTF8));

        // Once the user removes both dest and saved3, a fresh download cleanly reclaims dest and confirms ownership!
        File.Delete(dest);
        File.Delete(saved3);
        string tmp4 = FtpTransferEngine.BuildIndependentLocalTempPath(dest);
        File.WriteAllText(tmp4, "FOURTH_CLEAN_DATA", new UTF8Encoding(false));
        string saved4 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, dest, "/report.csv", resKey, false,
            (resolved, allowOverwrite) => File.Move(tmp4, resolved, overwrite: allowOverwrite),
            candidateExistedBeforeDownload: false);
        Assert.Equal(dest, saved4, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(DownloadPathOwnershipMap.BuildSourceKey(resKey, "/report.csv"), DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(dest));
    }

    [Fact]
    public void DownloadRetry_SameSizeSkip_NeverSkipsFileAppearingAfterFirstAttempt()
    {
        string dlRoot = Path.Combine(_tempRoot, "dl_retry_skip_guard");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|u";
        string dest = Path.Combine(dlRoot, "same.csv");

        bool existedAtFirstAttempt = File.Exists(dest);
        Assert.False(existedAtFirstAttempt);

        File.WriteAllText(dest, "1234567890", new UTF8Encoding(false));
        var job = new TransferJob("/same.csv", dest, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot);

        Assert.False(FtpTransferEngine.ShouldSkipSameSizeDownloadLiveVerified(
            job, skipSameSize: true, resKey, batchSnapshot: null, candidateExistedBeforeDownload: existedAtFirstAttempt));

        Assert.True(FtpTransferEngine.ShouldSkipSameSizeDownloadLiveVerified(
            job, skipSameSize: true, resKey, batchSnapshot: null, candidateExistedBeforeDownload: true));
    }

    [Fact]
    public async Task SafeUpload_DirectRenameFallbackToStagedSwap_RerunsBeforeCommitAndUpdatesOriginalSize()
    {
        var journal = new UploadJournalEntry { OriginalSize = 100 };
        int beforeCommitCalls = 0;
        int stageCalls = 0;

        await FtpTransferEngine.ExecuteDirectToStagedFallbackGuardAsync(
            journal,
            tryDirectRenameAsync: _ => Task.FromResult(false),
            beforeCommitSwapAsync: _ =>
            {
                beforeCommitCalls++;
                return Task.CompletedTask;
            },
            getLiveRemoteSizeAsync: _ => Task.FromResult(250L),
            stageOldAndSwapAsync: _ =>
            {
                stageCalls++;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(2, beforeCommitCalls);
        Assert.Equal(1, stageCalls);
        Assert.Equal(250L, journal.OriginalSize);

        var journal2 = new UploadJournalEntry { OriginalSize = -1 };
        int calls2 = 0;
        int stageCalls2 = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            FtpTransferEngine.ExecuteDirectToStagedFallbackGuardAsync(
                journal2,
                tryDirectRenameAsync: _ => Task.FromResult(false),
                beforeCommitSwapAsync: _ =>
                {
                    calls2++;
                    if (calls2 == 2) throw new InvalidOperationException("User skipped newly created file");
                    return Task.CompletedTask;
                },
                getLiveRemoteSizeAsync: _ => Task.FromResult(500L),
                stageOldAndSwapAsync: _ => { stageCalls2++; return Task.CompletedTask; },
                CancellationToken.None));
        Assert.Equal(2, calls2);
        Assert.Equal(0, stageCalls2);
    }

    [Fact]
    public void Download_BlocksOverwritingFtpdxOwnSafetyManagementFiles()
    {
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string jDir = UploadRecoveryJournal.JournalDirectoryOverride!;
        Directory.CreateDirectory(jDir);

        string walTarget = Path.Combine(mapDir, "download_path_map.wal");
        string mapTarget = Path.Combine(mapDir, "download_path_map.json");
        string genTarget = Path.Combine(mapDir, "download_path_map.gen");
        string recTarget = Path.Combine(jDir, "recovery_journal.json");

        Assert.True(DownloadPathOwnershipMap.IsProtectedFtpdxSafetyFilePath(walTarget));
        Assert.True(DownloadPathOwnershipMap.IsProtectedFtpdxSafetyFilePath(mapTarget));
        Assert.True(DownloadPathOwnershipMap.IsProtectedFtpdxSafetyFilePath(genTarget));
        Assert.True(DownloadPathOwnershipMap.IsProtectedFtpdxSafetyFilePath(recTarget));

        string normalDir = Path.Combine(_tempRoot, "normal_downloads");
        Directory.CreateDirectory(normalDir);
        Assert.False(DownloadPathOwnershipMap.IsProtectedFtpdxSafetyFilePath(Path.Combine(normalDir, "download_path_map.wal")));

        Assert.Throws<NonRetryableTransferException>(() =>
            DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                mapDir, walTarget, "/download_path_map.wal", "ftp.example.com|21|u", false,
                (p, ow) => { }, candidateExistedBeforeDownload: true));

        Assert.Throws<NonRetryableTransferException>(() =>
            DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                jDir, recTarget, "/recovery_journal.json", "ftp.example.com|21|u", false,
                (p, ow) => { }, candidateExistedBeforeDownload: true));
    }

    [Fact]
    public void DownloadOwnership_MappedDriveAndUncPath_ShareSameCanonicalOwnershipKey()
    {
        string simUncRoot = Path.Combine(_tempRoot, "sim_nas_share");
        string simDriveAliasRoot = Path.Combine(_tempRoot, "sim_z_drive");
        Directory.CreateDirectory(simUncRoot);
        Directory.CreateDirectory(simDriveAliasRoot);

        LocalPathCanonicalizer.OverrideForTest = p =>
            p.StartsWith(simDriveAliasRoot, StringComparison.OrdinalIgnoreCase)
                ? simUncRoot + p[simDriveAliasRoot.Length..]
                : p;

        string fileViaZ = Path.Combine(simDriveAliasRoot, "report.csv");
        string fileViaUnc = Path.Combine(simUncRoot, "report.csv");

        Assert.Equal(
            DownloadPathOwnershipMap.NormalizeLocalKey(fileViaZ),
            DownloadPathOwnershipMap.NormalizeLocalKey(fileViaUnc),
            StringComparer.OrdinalIgnoreCase);

        string tmpA = FtpTransferEngine.BuildIndependentLocalTempPath(fileViaUnc);
        File.WriteAllText(tmpA, "SERVER_A_NAS", new UTF8Encoding(false));
        DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            simDriveAliasRoot, fileViaZ, "/report.csv", "serverA|21|u", false,
            (resolved, allowOverwrite) =>
            {
                string physical = resolved.Replace(simDriveAliasRoot, simUncRoot, StringComparison.OrdinalIgnoreCase);
                File.Move(tmpA, physical, overwrite: allowOverwrite);
            },
            candidateExistedBeforeDownload: false);

        string tmpB = FtpTransferEngine.BuildIndependentLocalTempPath(fileViaUnc);
        File.WriteAllText(tmpB, "SERVER_B_NAS", new UTF8Encoding(false));
        bool allowOverwriteB = true;
        string savedB = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            simUncRoot, fileViaUnc, "/report.csv", "serverB|21|u", false,
            (resolved, allowOverwrite) =>
            {
                allowOverwriteB = allowOverwrite;
                File.Move(tmpB, resolved, overwrite: allowOverwrite);
            },
            candidateExistedBeforeDownload: true);

        Assert.False(allowOverwriteB);
        Assert.NotEqual(fileViaUnc, savedB, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("SERVER_A_NAS", File.ReadAllText(fileViaUnc, Encoding.UTF8));
        Assert.Equal("SERVER_B_NAS", File.ReadAllText(savedB, Encoding.UTF8));
    }

    [Fact]
    public void LongFilenames_230Chars_IndependentTempAndBoundedSuffixesStayWithin255Limit()
    {
        string longStem = new string('a', 226);
        string longFileName = longStem + ".csv";
        Assert.Equal(230, longFileName.Length);

        string dlRoot = Path.Combine(_tempRoot, "dl_long_names");
        Directory.CreateDirectory(dlRoot);
        string targetPath = Path.Combine(dlRoot, longFileName);

        string localTmp = FtpTransferEngine.BuildIndependentLocalTempPath(targetPath);
        Assert.True(Path.GetFileName(localTmp).Length <= 64);

        string remoteTmp = FtpTransferEngine.BuildIndependentRemoteTempPath("/public_html", ".ftpdxtmp");
        string remoteOld = FtpTransferEngine.BuildIndependentRemoteTempPath("/public_html", ".ftpdxold");
        string remoteCur = FtpTransferEngine.BuildIndependentRemoteTempPath("/public_html", ".ftpdxcur");
        Assert.True(Path.GetFileName(remoteTmp).Length <= 64);
        Assert.True(Path.GetFileName(remoteOld).Length <= 64);
        Assert.True(Path.GetFileName(remoteCur).Length <= 64);

        string hashedAlt = FtpTransferEngine.BuildBoundedFileNameWithSuffix(longFileName, "_12345678_99");
        Assert.True(hashedAlt.Length <= 240);
        Assert.EndsWith("_12345678_99.csv", hashedAlt, StringComparison.Ordinal);

        string rebackupName = FtpTransferEngine.BuildBoundedFileNameWithSuffix(longFileName, ".before_overwrite_123456_789");
        Assert.True(rebackupName.Length <= 240);
        Assert.EndsWith(".before_overwrite_123456_789.csv", rebackupName, StringComparison.Ordinal);

        string recoveryExportName = FtpTransferEngine.BuildBoundedFileNameWithPrefix(longFileName, "HIST_1_");
        Assert.True(recoveryExportName.Length <= 240);
        Assert.StartsWith("HIST_1_", recoveryExportName, StringComparison.Ordinal);
        Assert.EndsWith(".csv", recoveryExportName, StringComparison.Ordinal);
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

    [Fact]
    public void ManualRetry_RequireNonOverwriteOnRetry_PreservesNonOverwriteProtectionEvenIfFileExists()
    {
        string dlRoot = Path.Combine(_tempRoot, "dl_manual_retry_flag");
        Directory.CreateDirectory(dlRoot);
        string dest = Path.Combine(dlRoot, "conflict.csv");
        File.WriteAllText(dest, "EXTERNAL_CREATED", new UTF8Encoding(false));

        var job = new TransferJob("/conflict.csv", dest, 16, IsUpload: false, TransferJobKind.FileTransfer, dlRoot, RequireNonOverwriteOnRetry: true);
        bool existedAtFirstAttempt = !job.IsUpload && !job.RequireNonOverwriteOnRetry && File.Exists(job.LocalPath);
        Assert.False(existedAtFirstAttempt);

        Assert.False(FtpTransferEngine.ShouldSkipSameSizeDownloadLiveVerified(job, skipSameSize: true, "h|21|u", null, existedAtFirstAttempt));

        string tmp = FtpTransferEngine.BuildIndependentLocalTempPath(dest);
        File.WriteAllText(tmp, "RETRY_FTP_RESULT", new UTF8Encoding(false));
        string finalPath = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, dest, "/conflict.csv", "h|21|u", false,
            (resolved, allowOverwrite) =>
            {
                Assert.False(allowOverwrite);
                File.Move(tmp, resolved, overwrite: allowOverwrite);
            },
            candidateExistedBeforeDownload: existedAtFirstAttempt);

        Assert.NotEqual(dest, finalPath, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("EXTERNAL_CREATED", File.ReadAllText(dest, Encoding.UTF8));
        Assert.Equal("RETRY_FTP_RESULT", File.ReadAllText(finalPath, Encoding.UTF8));
    }

    [Fact]
    public void DownloadOwnership_MigratesAuthenticV0715BaseAndWalFixture_ToSchema2WithSha256()
    {
        // P1-01: Authentic v0.7.15 fixture: flat base JSON + WAL with Op/K/S/C/P ONLY (no G/Seq) including reserve, confirm, and delete records!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "dl_v0715_migration");
        Directory.CreateDirectory(dlRoot);

        string fBase = Path.Combine(dlRoot, "from_base.csv");
        string fWalConfirmed = Path.Combine(dlRoot, "from_wal_confirmed.csv");
        string fWalPending = Path.Combine(dlRoot, "from_wal_pending.csv");
        string fWalDeleted = Path.Combine(dlRoot, "from_wal_deleted.csv");

        // Authentic v0.7.15 flat base JSON (no SchemaVersion, no .gen)
        string baseFixtureJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [fBase] = new { SourceKey = "srv|21|u|/from_base.csv", Confirmed = true, PreviousSourceKey = "" },
            [fWalDeleted] = new { SourceKey = "srv|21|u|/deleted.csv", Confirmed = false, PreviousSourceKey = "" }
        });
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, baseFixtureJson, new UTF8Encoding(false));

        // Authentic v0.7.15 WAL lines (NO "G" and NO "Seq" fields at all!)
        string walFixture =
            JsonSerializer.Serialize(new { Op = "S", K = fWalConfirmed, S = "srv|21|u|/confirmed.csv", C = false, P = "" }) + "\n" +
            JsonSerializer.Serialize(new { Op = "S", K = fWalConfirmed, S = "srv|21|u|/confirmed.csv", C = true, P = "" }) + "\n" +
            JsonSerializer.Serialize(new { Op = "S", K = fWalPending, S = "srv|21|u|/pending.csv", C = false, P = "" }) + "\n" +
            JsonSerializer.Serialize(new { Op = "D", K = fWalDeleted, S = "", C = false, P = "" }) + "\n";
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, walFixture, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var migrated = DownloadPathOwnershipMap.LoadSnapshotStrict();

        // All 3 live records restored accurately; deleted reservation removed; old WAL cleaned; SchemaVersion=2 + EntriesSha256 + .gen written!
        Assert.Equal(3, migrated.Count);
        Assert.Equal("srv|21|u|/from_base.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(fBase));
        Assert.Equal("srv|21|u|/confirmed.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(fWalConfirmed));
        var pendingEntry = DownloadPathOwnershipMap.TryGetEntryStrict(fWalPending);
        Assert.NotNull(pendingEntry);
        Assert.False(pendingEntry!.Confirmed);
        Assert.Null(DownloadPathOwnershipMap.TryGetEntryStrict(fWalDeleted));

        Assert.True(File.Exists(DownloadPathOwnershipMap.GenFilePath));
        Assert.False(File.Exists(DownloadPathOwnershipMap.WalFilePath));
        using var doc = JsonDocument.Parse(File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8));
        Assert.Equal(DownloadOwnershipBaseDocument.CurrentSchemaVersion, doc.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal(64, doc.RootElement.GetProperty("EntriesSha256").GetString()!.Length);
        Assert.Equal(64, doc.RootElement.GetProperty("PolicySha256").GetString()!.Length);
    }

    [Fact]
    public void DownloadOwnership_MigratesLegacyV0715WalOnly_WithoutBaseJson()
    {
        // P1-01: Authentic v0.7.15 environment where ONLY download_path_map.wal exists (no base JSON yet, no .gen)
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "dl_v0715_wal_only");
        Directory.CreateDirectory(dlRoot);
        string f1 = Path.Combine(dlRoot, "only_in_wal.csv");

        string walOnly = JsonSerializer.Serialize(new { Op = "S", K = f1, S = "srv|21|u|/only_in_wal.csv", C = true, P = "" }) + "\n";
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, walOnly, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var migrated = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Single(migrated);
        Assert.Equal("srv|21|u|/only_in_wal.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(f1));
        Assert.True(File.Exists(DownloadPathOwnershipMap.MapFilePath));
        Assert.True(File.Exists(DownloadPathOwnershipMap.GenFilePath));
        Assert.False(File.Exists(DownloadPathOwnershipMap.WalFilePath));
    }

    [Fact]
    public void DownloadOwnership_FirstWriteInitializesSchema2BaseAndGenBeforeWalAppend()
    {
        // P1-02: Even on the very first write (before any compaction), SchemaVersion=2 base JSON + 4-field .gen MUST exist on disk
        string dlRoot = Path.Combine(_tempRoot, "dl_first_write_schema2");
        Directory.CreateDirectory(dlRoot);
        string f1 = Path.Combine(dlRoot, "first.csv");
        File.WriteAllText(f1, "FIRST", new UTF8Encoding(false));

        DownloadPathOwnershipMap.RecordOwner(f1, "srv|21|u|/first.csv");

        Assert.True(File.Exists(DownloadPathOwnershipMap.MapFilePath));
        Assert.True(File.Exists(DownloadPathOwnershipMap.GenFilePath));
        Assert.True(File.Exists(DownloadPathOwnershipMap.WalFilePath));

        using var baseDoc = JsonDocument.Parse(File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8));
        Assert.Equal(DownloadOwnershipBaseDocument.CurrentSchemaVersion, baseDoc.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal(1L, baseDoc.RootElement.GetProperty("Generation").GetInt64());
        Assert.Equal(64, baseDoc.RootElement.GetProperty("EntriesSha256").GetString()!.Length);
        Assert.Equal(64, baseDoc.RootElement.GetProperty("PolicySha256").GetString()!.Length);

        string genText = File.ReadAllText(DownloadPathOwnershipMap.GenFilePath, Encoding.UTF8).Trim();
        Assert.Equal("1|0|1|1", genText);
    }

    [Fact]
    public void DownloadOwnership_LegacyNasKeysAreCanonicalized_AndConflictingOwnersAreProtectedWithoutSilentOverwrite()
    {
        // P1-03: Legacy base JSON has Z:\report.csv (ServerA) AND \\NAS\share\report.csv (ServerB) ->
        // Canonicalization maps Z:\ -> \\NAS\share\, detects owner conflict, marks Confirmed=false conflict sentinel
        // so NEITHER ServerA nor ServerB can silently overwrite or skip the file!
        string simUnc = Path.Combine(_tempRoot, "nas_unc_mig");
        string simZ = Path.Combine(_tempRoot, "nas_z_mig");
        Directory.CreateDirectory(simUnc);
        Directory.CreateDirectory(simZ);

        LocalPathCanonicalizer.OverrideForTest = p =>
            p.StartsWith(simZ, StringComparison.OrdinalIgnoreCase)
                ? simUnc + p[simZ.Length..]
                : p;

        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);

        string legacySingleViaZ = Path.Combine(simZ, "single.csv");
        string uncSingle = Path.Combine(simUnc, "single.csv");
        string conflictZ = Path.Combine(simZ, "conflict.csv");
        string conflictUnc = Path.Combine(simUnc, "conflict.csv");

        string legacyBase = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [legacySingleViaZ] = new { SourceKey = "srvA|21|u|/single.csv", Confirmed = true, PreviousSourceKey = "" },
            [conflictZ] = new { SourceKey = "srvA|21|u|/conflict.csv", Confirmed = true, PreviousSourceKey = "" },
            [conflictUnc] = new { SourceKey = "srvB|21|u|/conflict.csv", Confirmed = true, PreviousSourceKey = "" }
        });
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, legacyBase, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var migrated = DownloadPathOwnershipMap.LoadSnapshotStrict();

        // 1) Single Z:\ entry was canonicalized to UNC path and recognized from UNC lookups!
        Assert.Equal("srvA|21|u|/single.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(uncSingle));

        // 2) Conflicting Z:\ vs UNC entry was NOT silently overwritten last-write-wins:
        //    Confirmed=false (never skips) AND redirects BOTH ServerA and ServerB away from existing file!
        var conflictEntry = DownloadPathOwnershipMap.TryGetEntryStrict(conflictUnc);
        Assert.NotNull(conflictEntry);
        Assert.False(conflictEntry!.Confirmed);

        File.WriteAllText(conflictUnc, "1234567890", new UTF8Encoding(false));
        Assert.False(FtpTransferEngine.IsSameSizeLocalFile(new TransferJob("/conflict.csv", conflictUnc, 10, false), true, "srvA|21|u"));
        Assert.False(FtpTransferEngine.IsSameSizeLocalFile(new TransferJob("/conflict.csv", conflictUnc, 10, false), true, "srvB|21|u"));
        Assert.NotEqual(conflictUnc, FtpTransferEngine.ResolveDownloadLocalPathForDisk(simUnc, conflictUnc, "/conflict.csv", "srvA|21|u", false), StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(conflictUnc, FtpTransferEngine.ResolveDownloadLocalPathForDisk(simUnc, conflictUnc, "/conflict.csv", "srvB|21|u", false), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void DownloadOwnership_Gen1BaseMissing_EntryTampering_BaseSeqMismatch_AndWalTailTruncation_AllFailClosed()
    {
        // P1-05 & P2-06:
        string dlRoot = Path.Combine(_tempRoot, "dl_integrity_strict");
        Directory.CreateDirectory(dlRoot);
        string f1 = Path.Combine(dlRoot, "a.csv");
        string f2 = Path.Combine(dlRoot, "b.csv");
        File.WriteAllText(f1, "A", new UTF8Encoding(false));
        File.WriteAllText(f2, "B", new UTF8Encoding(false));

        DownloadPathOwnershipMap.RecordOwner(f1, "srv|21|u|/a.csv"); // Seq 1
        DownloadPathOwnershipMap.RecordOwner(f2, "srv|21|u|/b.csv"); // Seq 2

        string savedBase = File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8);
        string savedWal = File.ReadAllText(DownloadPathOwnershipMap.WalFilePath, Encoding.UTF8);
        string savedGen = File.ReadAllText(DownloadPathOwnershipMap.GenFilePath, Encoding.UTF8);
        Assert.Equal("1|0|2|1", savedGen.Trim());

        // 1) P1-05: Delete base JSON while still in Generation 1 (BaseSeq=0) -> MUST FAIL CLOSED!
        File.Delete(DownloadPathOwnershipMap.MapFilePath);
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());

        // 2) P2-06: Truncate last complete record (Seq 2) from WAL while .gen says LatestSeq=2 -> MUST FAIL CLOSED!
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, savedBase, new UTF8Encoding(false));
        string firstLineOnly = savedWal.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0] + "\n";
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, firstLineOnly, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());

        // 3) P1-05: Compact to Gen 2, then alter Entries without updating EntriesSha256 -> MUST FAIL CLOSED!
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, savedWal, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        DownloadPathOwnershipMap.CompactNowStrict();
        string compactedBase = File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8);
        string compactedGen = File.ReadAllText(DownloadPathOwnershipMap.GenFilePath, Encoding.UTF8);
        string tamperedEntries = compactedBase.Replace("/a.csv", "/tampered.csv");
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, tamperedEntries, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());

        // 4) P1-05: Restore base, mismatch BaseSeq in .gen sidecar (same Gen 2, wrong BaseSeq 0 vs 2) -> MUST FAIL CLOSED!
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, compactedBase, new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "2|0|2|0\n", new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());

        // Restore valid state
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, compactedGen, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Equal(2, DownloadPathOwnershipMap.LoadSnapshotStrict().Count);
    }

    [Fact]
    public void DownloadOwnership_CompactionOldWalDeleteLocked_BlocksNewGenAppendUntilUnlocked()
    {
        // P2-07: When old WAL is exclusively locked during compaction, new-generation appends MUST be blocked (zero generation mixing);
        // once unlocked, next write cleans old WAL and succeeds cleanly!
        string dlRoot = Path.Combine(_tempRoot, "dl_wal_locked_compact");
        Directory.CreateDirectory(dlRoot);
        string f1 = Path.Combine(dlRoot, "f1.csv");
        string f2 = Path.Combine(dlRoot, "f2.csv");
        File.WriteAllText(f1, "1", new UTF8Encoding(false));
        File.WriteAllText(f2, "2", new UTF8Encoding(false));

        DownloadPathOwnershipMap.RecordOwner(f1, "srv|21|u|/f1.csv");
        Assert.True(File.Exists(DownloadPathOwnershipMap.WalFilePath));

        if (OperatingSystem.IsWindows())
        {
            using (var walLock = new FileStream(DownloadPathOwnershipMap.WalFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                // Compaction persists Gen 2 base + .gen, fails to delete locked Gen 1 WAL -> throws IOException
                Assert.Throws<IOException>(() => DownloadPathOwnershipMap.CompactNowStrict());
                Assert.True(File.Exists(DownloadPathOwnershipMap.WalFilePath));

                // Attempting to append Gen 2 record while Gen 1 WAL is still locked MUST fail closed (no mixed-gen WAL!)
                Assert.Throws<NonRetryableTransferException>(() =>
                    DownloadPathOwnershipMap.RecordOwner(f2, "srv|21|u|/f2.csv"));
            }

            // Once unlocked, next write automatically cleans up old Gen 1 WAL and appends Gen 2 cleanly!
            DownloadPathOwnershipMap.RecordOwner(f2, "srv|21|u|/f2.csv");
            DownloadPathOwnershipMap.InvalidateInMemoryCache();
            var reloaded = DownloadPathOwnershipMap.LoadSnapshotStrict();
            Assert.Equal(2, reloaded.Count);
            Assert.Equal("srv|21|u|/f2.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(f2));
        }
    }

    [Fact]
    public void UnfinishedJobRecovery_CancelAndAuthFatal_PreserveRequireNonOverwriteOnRetry()
    {
        // P1-04: Production CaptureInitialNonOverwriteFlags + CollectUnfinishedJobsWithSafetyFlags
        // preserves RequireNonOverwriteOnRetry=true for BOTH user cancellation AND auth-fatal interruption!
        string dlRoot = Path.Combine(_tempRoot, "dl_unfinished_flags");
        Directory.CreateDirectory(dlRoot);
        string missingAtStart1 = Path.Combine(dlRoot, "missing1.csv");
        string missingAtStart2 = Path.Combine(dlRoot, "missing2.csv");
        string existedAtStart = Path.Combine(dlRoot, "existing.csv");
        File.WriteAllText(existedAtStart, "ALREADY_THERE", new UTF8Encoding(false));

        var jobs = new List<TransferJob>
        {
            new("/missing1.csv", missingAtStart1, 100, IsUpload: false, TransferJobKind.FileTransfer, dlRoot),
            new("/missing2.csv", missingAtStart2, 100, IsUpload: false, TransferJobKind.FileTransfer, dlRoot),
            new("/existing.csv", existedAtStart, 100, IsUpload: false, TransferJobKind.FileTransfer, dlRoot)
        };

        bool[] initialFlags = FtpTransferEngine.CaptureInitialNonOverwriteFlags(jobs);
        Assert.True(initialFlags[0]);
        Assert.True(initialFlags[1]);
        Assert.False(initialFlags[2]);

        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");

        // Case 1: User cancellation while job[0] is InProgress and job[1..2] are Pending
        var statesCancel = new ConcurrentDictionary<int, FtpTransferEngine.JobLifecycleState>
        {
            [0] = FtpTransferEngine.JobLifecycleState.InProgress,
            [1] = FtpTransferEngine.JobLifecycleState.Pending,
            [2] = FtpTransferEngine.JobLifecycleState.Pending
        };
        var canceledItems = new List<FailedTransferItem>();
        var failuresCancel = new ConcurrentBag<FailedTransferItem>();
        FtpTransferEngine.CollectUnfinishedJobsWithSafetyFlags(
            jobs, statesCancel, initialFlags, wasCanceled: true, authFailed: false, activeWorkersCount: 1,
            "k", conn, "s1", canceledItems, failuresCancel);

        Assert.Equal(3, canceledItems.Count);
        Assert.True(canceledItems[0].Job.RequireNonOverwriteOnRetry);
        Assert.True(canceledItems[1].Job.RequireNonOverwriteOnRetry);
        Assert.False(canceledItems[2].Job.RequireNonOverwriteOnRetry);

        // Case 2: Auth-fatal interruption on another worker
        var statesAuth = new ConcurrentDictionary<int, FtpTransferEngine.JobLifecycleState>
        {
            [0] = FtpTransferEngine.JobLifecycleState.Pending,
            [1] = FtpTransferEngine.JobLifecycleState.InProgress,
            [2] = FtpTransferEngine.JobLifecycleState.Completed
        };
        var canceledAuth = new List<FailedTransferItem>();
        var failuresAuth = new ConcurrentBag<FailedTransferItem>();
        int addedFail = FtpTransferEngine.CollectUnfinishedJobsWithSafetyFlags(
            jobs, statesAuth, initialFlags, wasCanceled: false, authFailed: true, activeWorkersCount: 1,
            "k", conn, "s1", canceledAuth, failuresAuth);

        Assert.Equal(2, addedFail);
        Assert.All(failuresAuth, f => Assert.True(f.Job.RequireNonOverwriteOnRetry));
    }

    [Fact]
    public async Task SafeUploadCore_DirectRenameRejectedThenUserSkipsOrCancels_CleansTempAndRemovesJournalLock()
    {
        // P2-08: Runs the REAL production ExecuteSafeUploadCoreAsync state machine!
        string upRoot = Path.Combine(_tempRoot, "up_p208");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "app.php");
        File.WriteAllText(localSrc, "NEW_CONTENT", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        // 1) Direct rename rejected -> confirmedStillTemp=true -> 2nd beforeCommitSwap throws UploadSkippedByUserException ->
        //    temp deleted AND recovery journal entry completely removed (zero lingering lock!)
        int beforeCommitCalls = 0;
        int tempDeletedCalls = 0;
        var opsSkip = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            RenameAsync = (_, _, _) => throw new IOException("550 File exists"),
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((ConfirmedSuccess: false, ConfirmedTempStillExists: true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(50L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => { tempDeletedCalls++; return Task.FromResult(true); }
        };

        await Assert.ThrowsAsync<UploadSkippedByUserException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess1", localSrc, "/app.php", 11, opsSkip,
                beforeCommitSwapAsync: _ =>
                {
                    beforeCommitCalls++;
                    if (beforeCommitCalls == 2) throw new UploadSkippedByUserException(false);
                    return Task.CompletedTask;
                },
                _ => { }, CancellationToken.None));

        Assert.Equal(2, beforeCommitCalls);
        Assert.Equal(1, tempDeletedCalls);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));

        // 2) Direct rename fails with UNKNOWN outcome (confirmedStillTemp=false) -> MUST remain CommitStateUnknown & NOT delete temp!
        int tempDeletedUnknown = 0;
        var opsUnknown = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(50L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            RenameAsync = (_, _, _) => throw new IOException("Socket reset during rename"),
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((ConfirmedSuccess: false, ConfirmedTempStillExists: false)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Unknown),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-1L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.Unknown),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(false),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Failed),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(false),
            TryDeleteTempWithReconnectAsync = _ => { tempDeletedUnknown++; return Task.FromResult(true); }
        };

        await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess2", localSrc, "/app.php", 11, opsUnknown,
                beforeCommitSwapAsync: _ => Task.CompletedTask,
                _ => { }, CancellationToken.None));

        Assert.Equal(0, tempDeletedUnknown);
        var entriesAfterUnknown = UploadRecoveryJournal.LoadForResourceStrict(resKey);
        Assert.Single(entriesAfterUnknown);
        Assert.Equal(UploadJournalState.CommitStateUnknown, entriesAfterUnknown[0].State);
    }

    [Fact]
    public async Task SameSizeSkip_ChecksLiveRemoteSizeBeforeSkipping_AndDoesNotSkipOnSizeGrowthOrUnknown()
    {
        // P2-09: Stale job.Size=10 matches local file (10 bytes) AND ownership matches,
        // but remote file grew to 20 bytes since preview/yesterday -> MUST NOT skip!
        string dlRoot = Path.Combine(_tempRoot, "dl_live_remote_size");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|u";
        string localFile = Path.Combine(dlRoot, "report.csv");
        File.WriteAllText(localFile, "1234567890", new UTF8Encoding(false));
        DownloadPathOwnershipMap.RecordOwner(localFile, DownloadPathOwnershipMap.BuildSourceKey(resKey, "/report.csv"));

        var staleJob = new TransferJob("/report.csv", localFile, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot);

        // 1) Remote grew to 20 bytes -> live check returns false (must download!)
        int remoteProbes = 0;
        bool skipWhenGrown = await FtpTransferEngine.ShouldSkipSameSizeDownloadWithLiveRemoteSizeAsync(
            staleJob, skipSameSize: true, resKey, null, candidateExistedBeforeDownload: true,
            getLiveRemoteSizeAsync: _ => { remoteProbes++; return Task.FromResult(20L); },
            CancellationToken.None);
        Assert.False(skipWhenGrown);
        Assert.Equal(1, remoteProbes);

        // 2) Remote size unavailable (-1) -> must NOT skip!
        bool skipWhenUnknown = await FtpTransferEngine.ShouldSkipSameSizeDownloadWithLiveRemoteSizeAsync(
            staleJob, skipSameSize: true, resKey, null, candidateExistedBeforeDownload: true,
            getLiveRemoteSizeAsync: _ => Task.FromResult(-1L),
            CancellationToken.None);
        Assert.False(skipWhenUnknown);

        // 3) Remote size confirmed still 10 bytes -> skips cleanly!
        bool skipWhenSame = await FtpTransferEngine.ShouldSkipSameSizeDownloadWithLiveRemoteSizeAsync(
            staleJob, skipSameSize: true, resKey, null, candidateExistedBeforeDownload: true,
            getLiveRemoteSizeAsync: _ => Task.FromResult(10L),
            CancellationToken.None);
        Assert.True(skipWhenSame);

        // 4) Non-skip candidate (local missing) -> makes ZERO remote size calls!
        int nonSkipProbes = 0;
        var missingLocalJob = new TransferJob("/other.csv", Path.Combine(dlRoot, "absent.csv"), 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot);
        bool skipMissing = await FtpTransferEngine.ShouldSkipSameSizeDownloadWithLiveRemoteSizeAsync(
            missingLocalJob, skipSameSize: true, resKey, null, candidateExistedBeforeDownload: false,
            getLiveRemoteSizeAsync: _ => { nonSkipProbes++; return Task.FromResult(10L); },
            CancellationToken.None);
        Assert.False(skipMissing);
        Assert.Equal(0, nonSkipProbes);
    }

    [Fact]
    public async Task SafeUploadCore_DirectRenameRejectedThenStagedSwapSucceeds_UpdatesOriginalSizeAndCleansJournal()
    {
        // P1-03 + P2-08: End-to-end production ExecuteSafeUploadCoreAsync fallback to staged swap:
        // verifies 2nd beforeCommitSwap runs, OriginalSize updates from 100 -> 250, old file renamed & deleted, journal cleaned!
        string upRoot = Path.Combine(_tempRoot, "up_p103_real");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "site.php");
        File.WriteAllText(localSrc, "NEW_PAYLOAD", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        int beforeCommitCalls = 0;
        int renameCalls = 0;
        bool oldDeleted = false;
        long observedRollbackOrLiveSize = -1;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(100L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            RenameAsync = (src, dst, _) =>
            {
                renameCalls++;
                if (renameCalls == 1) throw new IOException("550 Cannot overwrite via RNTO");
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((ConfirmedSuccess: false, ConfirmedTempStillExists: true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            CheckMainExistsAsync = (_, _) => Task.FromResult(renameCalls >= 2 ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => { observedRollbackOrLiveSize = 250L; return Task.FromResult(250L); },
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => { oldDeleted = true; return Task.FromResult(true); },
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess3", localSrc, "/site.php", 11, ops,
            beforeCommitSwapAsync: _ => { beforeCommitCalls++; return Task.CompletedTask; },
            _ => { }, CancellationToken.None);

        Assert.Equal(SafeUploadOutcome.Completed, outcome);
        Assert.Equal(2, beforeCommitCalls);
        Assert.Equal(3, renameCalls); // 1: direct fail, 2: main->old, 3: temp->main
        Assert.Equal(250L, observedRollbackOrLiveSize);
        Assert.True(oldDeleted);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public void DownloadOwnership_MigratesAuthenticV0716PreCompaction_NoBaseJsonAnd3FieldGen()
    {
        // P1-02: Authentic v0.7.16 fresh install before compaction: NO base JSON, 3-field .gen "1|0|1", G=1 Seq=1..2 WAL!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "dl_v0716_pre_nobase");
        Directory.CreateDirectory(dlRoot);
        string f1 = Path.Combine(dlRoot, "a.csv");

        string walFixture =
            JsonSerializer.Serialize(new DownloadOwnershipWalRecord { Op = "S", K = f1, S = "srv|21|u|/a.csv", C = false, P = "", G = 1, Seq = 1 }) + "\n" +
            JsonSerializer.Serialize(new DownloadOwnershipWalRecord { Op = "S", K = f1, S = "srv|21|u|/a.csv", C = true, P = "", G = 1, Seq = 2 }) + "\n";
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, walFixture, new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "1|0|1\n", new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var migrated = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Single(migrated);
        Assert.Equal("srv|21|u|/a.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(f1));
        Assert.True(File.Exists(DownloadPathOwnershipMap.MapFilePath));
        Assert.False(File.Exists(DownloadPathOwnershipMap.WalFilePath));
        Assert.Equal("2|2|2|0", File.ReadAllText(DownloadPathOwnershipMap.GenFilePath, Encoding.UTF8).Trim());
    }

    [Fact]
    public void DownloadOwnership_MigratesAuthenticV0716PreCompaction_LegacyFlatBaseAnd3FieldGen()
    {
        // P1-02: Authentic v0.7.16 upgraded from v0.7.14 before compaction: flat base JSON + G=1 WAL + 3-field .gen "1|0|1"
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "dl_v0716_pre_flatbase");
        Directory.CreateDirectory(dlRoot);
        string fBase = Path.Combine(dlRoot, "old.csv");
        string fWal = Path.Combine(dlRoot, "added.csv");

        string flatBase = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [fBase] = new { SourceKey = "srv|21|u|/old.csv", Confirmed = true, PreviousSourceKey = "" }
        });
        string walFixture =
            JsonSerializer.Serialize(new DownloadOwnershipWalRecord { Op = "S", K = fWal, S = "srv|21|u|/added.csv", C = true, P = "", G = 1, Seq = 1 }) + "\n";
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, flatBase, new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, walFixture, new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "1|0|1\n", new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var migrated = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Equal(2, migrated.Count);
        Assert.Equal("srv|21|u|/old.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(fBase));
        Assert.Equal("srv|21|u|/added.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(fWal));
        Assert.True(File.Exists(DownloadPathOwnershipMap.MapFilePath + ".legacy.bak"));
        Assert.True(File.Exists(DownloadPathOwnershipMap.WalFilePath + ".legacy.bak"));
    }

    [Fact]
    public void DownloadOwnership_LegacyWalDeleteOnUncKey_DoesNotDeleteConfirmedZDriveOwnershipBeforeCanonicalization()
    {
        // P1-03: Exact review scenario:
        // Base has Z:\report.csv (Confirmed=true). Legacy WAL reserves \\NAS\share\report.csv and then DELETES it (Op="D").
        // Because legacy WAL is applied with RAW keys BEFORE canonicalization, Z:\report.csv MUST survive and canonicalize to \\NAS\share\report.csv!
        string simUnc = Path.Combine(_tempRoot, "p103_unc");
        string simZ = Path.Combine(_tempRoot, "p103_z");
        Directory.CreateDirectory(simUnc);
        Directory.CreateDirectory(simZ);

        LocalPathCanonicalizer.OverrideForTest = p =>
            p.StartsWith(simZ, StringComparison.OrdinalIgnoreCase)
                ? simUnc + p[simZ.Length..]
                : p;

        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);

        string pathZ = Path.Combine(simZ, "report.csv");
        string pathUnc = Path.Combine(simUnc, "report.csv");

        string baseJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [pathZ] = new { SourceKey = "srv|21|u|/report.csv", Confirmed = true, PreviousSourceKey = "" }
        });
        string walJson =
            JsonSerializer.Serialize(new { Op = "S", K = pathUnc, S = "srv|21|u|/report.csv", C = false, P = "" }) + "\n" +
            JsonSerializer.Serialize(new { Op = "D", K = pathUnc, S = "", C = false, P = "" }) + "\n";

        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, baseJson, new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, walJson, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var migrated = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Single(migrated);
        Assert.Equal("srv|21|u|/report.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(pathUnc));
        Assert.Equal("srv|21|u|/report.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(pathZ));
    }

    [Fact]
    public void DownloadOwnership_Schema2LegacyNasKeys_AreCanonicalizedAfterHashVerify_AndWhenNasComesBackOnline()
    {
        // P1-04: SchemaVersion=2 base JSON (from v0.7.16 compacted OR migrated while NAS was offline) containing Z:\report.csv ->
        // Once NAS is online, LoadSnapshotStrict verifies SHA-256 first, then canonicalizes Z:\ -> \\NAS\share\, bumps generation & saves new SHA-256!
        string simUnc = Path.Combine(_tempRoot, "p104_unc");
        string simZ = Path.Combine(_tempRoot, "p104_z");
        Directory.CreateDirectory(simUnc);
        Directory.CreateDirectory(simZ);

        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);

        string pathZ = Path.Combine(simZ, "report.csv");
        string pathUnc = Path.Combine(simUnc, "report.csv");

        // Phase 1: Simulate NAS offline (identity canonicalizer) -> saved in SchemaVersion=2 with raw Z:\ key
        LocalPathCanonicalizer.OverrideForTest = p => p;
        DownloadPathOwnershipMap.RecordOwner(pathZ, "srv|21|u|/report.csv");
        DownloadPathOwnershipMap.CompactNowStrict();
        Assert.True(DownloadPathOwnershipMap.LoadSnapshotStrict().ContainsKey(pathZ));

        // Phase 2: NAS comes back online (Z:\ now maps to \\NAS\share\)
        LocalPathCanonicalizer.OverrideForTest = p =>
            p.StartsWith(simZ, StringComparison.OrdinalIgnoreCase)
                ? simUnc + p[simZ.Length..]
                : p;
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var reloaded = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Single(reloaded);
        Assert.True(reloaded.ContainsKey(pathUnc));
        Assert.Equal("srv|21|u|/report.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(pathUnc));
        Assert.Equal("srv|21|u|/report.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(pathZ));
    }

    [Fact]
    public void DownloadOwnership_LegacyMigrationBackupFailure_AbortsWithoutModifyingOriginalFiles()
    {
        // P2-05: If .legacy.bak backup creation fails, migration MUST abort and leave original files intact!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "p205_bak_fail");
        Directory.CreateDirectory(dlRoot);
        string f1 = Path.Combine(dlRoot, "a.csv");

        string origBase = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [f1] = new { SourceKey = "srv|21|u|/a.csv", Confirmed = true, PreviousSourceKey = "" }
        });
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, origBase, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        DownloadPathOwnershipMap.LegacyBackupCopyOverrideForTest = (_, _) => throw new IOException("Simulated disk full during backup");

        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());
        // Original base JSON untouched, no .gen created
        Assert.Equal(origBase, File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8));
        Assert.False(File.Exists(DownloadPathOwnershipMap.GenFilePath));
    }

    [Fact]
    public void DownloadOwnership_LegacyMigrationCrashBeforeGenOrBeforeWalDelete_ResumesCleanly()
    {
        // P2-05: Simulate crash AFTER writing SchemaVersion=2 base JSON (with MigratedLegacyWalSha256)
        // and BEFORE writing .gen sidecar / deleting old v0.7.15 WAL -> next startup MUST recover cleanly!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "p205_crash_resume");
        Directory.CreateDirectory(dlRoot);
        string f1 = Path.Combine(dlRoot, "a.csv");

        string oldWal = JsonSerializer.Serialize(new { Op = "S", K = f1, S = "srv|21|u|/a.csv", C = true, P = "" }) + "\n";
        byte[] oldWalBytes = new UTF8Encoding(false).GetBytes(oldWal);
        string walSha = Convert.ToHexString(SHA256.HashData(oldWalBytes)).ToLowerInvariant();

        var entries = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(f1)] = new DownloadOwnershipEntry { SourceKey = "srv|21|u|/a.csv", Confirmed = true }
        };
        var doc = new DownloadOwnershipBaseDocument
        {
            SchemaVersion = 2,
            Generation = 1,
            BaseSeq = 0,
            EntriesSha256 = DownloadPathOwnershipMap.ComputeEntriesSha256(entries),
            MigratedLegacyWalSha256 = walSha,
            Entries = entries
        };

        // Case A: Crash after base JSON write, BEFORE .gen write and BEFORE old WAL delete
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(doc), new UTF8Encoding(false));
        File.WriteAllBytes(DownloadPathOwnershipMap.WalFilePath, oldWalBytes);
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var resumedA = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Single(resumedA);
        Assert.True(File.Exists(DownloadPathOwnershipMap.GenFilePath));
        Assert.False(File.Exists(DownloadPathOwnershipMap.WalFilePath));

        // Case B: Crash after .gen write, BEFORE old WAL delete & migration finalization
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(doc), new UTF8Encoding(false));
        File.WriteAllBytes(DownloadPathOwnershipMap.WalFilePath, oldWalBytes);
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        var resumedB = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Single(resumedB);
        Assert.False(File.Exists(DownloadPathOwnershipMap.WalFilePath));
    }

    [Fact]
    public void DownloadOwnership_MissingGenSidecarWithPopulatedSchema2Base_FailsClosedAgainstRollback()
    {
        // P2-06: Base-only restore (SchemaVersion=2 base JSON with entries, NO .gen sidecar, NO matching migration WAL) -> MUST FAIL CLOSED!
        string dlRoot = Path.Combine(_tempRoot, "p206_missing_gen");
        Directory.CreateDirectory(dlRoot);
        string f1 = Path.Combine(dlRoot, "a.csv");
        File.WriteAllText(f1, "A", new UTF8Encoding(false));

        DownloadPathOwnershipMap.RecordOwner(f1, "srv|21|u|/a.csv");
        DownloadPathOwnershipMap.CompactNowStrict();
        Assert.True(File.Exists(DownloadPathOwnershipMap.GenFilePath));

        // Delete .gen sidecar (simulating restoring only download_path_map.json from an older backup)
        File.Delete(DownloadPathOwnershipMap.GenFilePath);
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());
    }

    [Fact]
    public async Task ManualRecovery_CloseWhenAllGone_UnlocksOnlyWhenEveryCandidateIsNotFound()
    {
        // P2-07: Production ResolveRecoveryCloseWhenAllGoneCoreAsync:
        // 1) Refuses if any candidate is Exists
        // 2) Refuses if any candidate is Unknown
        // 3) Removes journal lock when main AND all auxiliary candidates are confirmed NotFound
        const string resKey = "ftp.example.com|21|u";
        var entry = new UploadJournalEntry
        {
            Id = "p207-empty-recovery",
            ResourceKey = resKey,
            SiteKey = "ftp.example.com|21|u|2",
            Host = "ftp.example.com",
            Port = 21,
            User = "u",
            RemotePath = "/newfile.php",
            TempRemotePath = "/._ftpdx_temp.ftpdxtmp",
            OldRemotePath = "/._ftpdx_old.ftpdxold",
            State = UploadJournalState.ManualReviewRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.ReleaseClaimStrict(entry.Id);

        // 1) Temp still Exists -> throws IOException, lock preserved
        await Assert.ThrowsAsync<IOException>(() =>
            FtpTransferEngine.ResolveRecoveryCloseWhenAllGoneCoreAsync(
                entry.Id, "sess1", resKey,
                (p, _, _) => Task.FromResult(p == entry.TempRemotePath ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                _ => { }, CancellationToken.None));
        Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey));

        // 2) Main is Unknown -> throws IOException, lock preserved
        await Assert.ThrowsAsync<IOException>(() =>
            FtpTransferEngine.ResolveRecoveryCloseWhenAllGoneCoreAsync(
                entry.Id, "sess1", resKey,
                (p, _, _) => Task.FromResult(p == entry.RemotePath ? RemoteFileExistence.Unknown : RemoteFileExistence.NotFound),
                _ => { }, CancellationToken.None));
        Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey));

        // 3) Main and ALL auxiliaries confirmed NotFound -> unlocks cleanly!
        await FtpTransferEngine.ResolveRecoveryCloseWhenAllGoneCoreAsync(
            entry.Id, "sess1", resKey,
            (_, _, _) => Task.FromResult(RemoteFileExistence.NotFound),
            _ => { }, CancellationToken.None);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public async Task SafeUploadCore_RollbackOutcomeUnknown_TransitionsToManualReviewRequiredAndThrowsCommitStateUnknown()
    {
        // Regression test for RollbackOutcome.Unknown (CS0117 fix) on real ExecuteSafeUploadCoreAsync!
        string upRoot = Path.Combine(_tempRoot, "up_rb_unknown");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "cfg.php");
        File.WriteAllText(localSrc, "NEW_CFG", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        int renameCount = 0;
        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(50L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(7L),
            RenameAsync = (_, _, _) =>
            {
                renameCount++;
                if (renameCount == 1) throw new IOException("550 Direct rename rejected");
                if (renameCount == 2) return Task.CompletedTask; // main -> old succeeds
                throw new IOException("Connection dropped during temp -> main");
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) =>
                Task.FromResult(renameCount == 1 ? (false, true) : (false, false)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            CheckMainExistsAsync = (_, _) => Task.FromResult(renameCount >= 2 ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(50L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(false),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Unknown),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(false),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(false)
        };

        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_rb", localSrc, "/cfg.php", 7, ops,
                beforeCommitSwapAsync: null, _ => { }, CancellationToken.None));

        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex.Outcome);
        var saved = UploadRecoveryJournal.LoadForResourceStrict(resKey);
        Assert.Single(saved);
        Assert.Equal(UploadJournalState.ManualReviewRequired, saved[0].State);
    }

    [Fact]
    public void DownloadOwnership_V0716BaseMissingConditionalMigration_ProtectsUntrackedExistingFilesFromOverwriteAndSkip()
    {
        // P1-01: Authentic v0.7.16 base-missing + WAL-only ("1|0|1") could be a fresh install OR a lost base JSON.
        // Conditional migration MUST succeed AND set StrictUntrackedExistingProtection=true so:
        //  1) Files recorded in WAL still work normally (skip & same-owner overwrite allowed).
        //  2) Untracked existing files are NEVER overwritten (redirected with allowOverwrite=false) and NEVER skipped on same-size!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "p101_v0716_strict_untracked");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "srv|21|u";

        string trackedFile = Path.Combine(dlRoot, "tracked.csv");
        string untrackedExisting = Path.Combine(dlRoot, "from_lost_base.csv");
        File.WriteAllText(trackedFile, "1234567890", new UTF8Encoding(false));
        File.WriteAllText(untrackedExisting, "1234567890", new UTF8Encoding(false));

        string walFixture =
            JsonSerializer.Serialize(new DownloadOwnershipWalRecord { Op = "S", K = trackedFile, S = $"{resKey}|/tracked.csv", C = true, P = "", G = 1, Seq = 1 }) + "\n";
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, walFixture, new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "1|0|1\n", new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var migratedIdx = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        Assert.True(migratedIdx.StrictUntrackedExistingProtection);
        Assert.True(DownloadPathOwnershipMap.IsStrictUntrackedExistingProtectionActive());

        // 1) Tracked file from WAL still skips cleanly when size & owner match
        var trackedJob = new TransferJob("/tracked.csv", trackedFile, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot);
        Assert.True(FtpTransferEngine.IsSameSizeLocalFile(trackedJob, skipSameSize: true, resKey, migratedIdx));
        Assert.True(FtpTransferEngine.ShouldSkipSameSizeDownloadLiveVerified(trackedJob, skipSameSize: true, resKey, migratedIdx.Entries, true, migratedIdx.StrictUntrackedExistingProtection));

        // 2) Untracked existing file MUST NOT be skipped on same-size!
        var untrackedJob = new TransferJob("/from_lost_base.csv", untrackedExisting, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot);
        Assert.False(FtpTransferEngine.IsSameSizeLocalFile(untrackedJob, skipSameSize: true, resKey, migratedIdx));
        Assert.False(FtpTransferEngine.IsSameSizeLocalFile(untrackedJob, skipSameSize: true, resKey));
        Assert.False(FtpTransferEngine.ShouldSkipSameSizeDownloadLiveVerified(untrackedJob, skipSameSize: true, resKey, migratedIdx.Entries, true, migratedIdx.StrictUntrackedExistingProtection));

        // 3) Untracked existing file MUST NOT be overwritten via real File.Move (redirected to safe alternative path with allowOverwrite=false)!
        string tmpDl = FtpTransferEngine.BuildIndependentLocalTempPath(untrackedExisting);
        File.WriteAllText(tmpDl, "NEW_REMOTE_CONTENT", new UTF8Encoding(false));
        bool observedAllowOverwrite = true;
        string savedPath = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, untrackedExisting, "/from_lost_base.csv", resKey, wasTransformed: false,
            (resolved, allowOverwrite) =>
            {
                observedAllowOverwrite = allowOverwrite;
                File.Move(tmpDl, resolved, overwrite: allowOverwrite);
            },
            candidateExistedBeforeDownload: true);

        Assert.False(observedAllowOverwrite);
        Assert.NotEqual(untrackedExisting, savedPath, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("1234567890", File.ReadAllText(untrackedExisting, Encoding.UTF8));
        Assert.Equal("NEW_REMOTE_CONTENT", File.ReadAllText(savedPath, Encoding.UTF8));
    }

    [Fact]
    public void DownloadOwnership_StrictUntrackedProtection_PersistsAcrossCompactionAndReload_AndNormalMigrationStaysFalse()
    {
        // P1-01 persistence check across compaction + reload
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "p101_persist_compact");
        Directory.CreateDirectory(dlRoot);
        string f1 = Path.Combine(dlRoot, "a.csv");
        string f2 = Path.Combine(dlRoot, "b.csv");

        string walFixture =
            JsonSerializer.Serialize(new DownloadOwnershipWalRecord { Op = "S", K = f1, S = "srv|21|u|/a.csv", C = true, P = "", G = 1, Seq = 1 }) + "\n";
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, walFixture, new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "1|0|1\n", new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        Assert.True(DownloadPathOwnershipMap.IsStrictUntrackedExistingProtectionActive());
        DownloadPathOwnershipMap.RecordOwner(f2, "srv|21|u|/b.csv");
        DownloadPathOwnershipMap.CompactNowStrict();
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.True(DownloadPathOwnershipMap.IsStrictUntrackedExistingProtectionActive());

        // Whereas a normal v0.7.16 migration where BOTH base JSON and WAL exist does NOT enable strictUntracked
        string normalMapDir = Path.Combine(_tempRoot, "p101_normal_map");
        Directory.CreateDirectory(normalMapDir);
        DownloadPathOwnershipMap.MapDirectoryOverride = normalMapDir;
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [f1] = new { SourceKey = "srv|21|u|/a.csv", Confirmed = true, PreviousSourceKey = "" }
        }), new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath,
            JsonSerializer.Serialize(new DownloadOwnershipWalRecord { Op = "S", K = f2, S = "srv|21|u|/b.csv", C = true, P = "", G = 1, Seq = 1 }) + "\n",
            new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "1|0|1\n", new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        Assert.False(DownloadPathOwnershipMap.IsStrictUntrackedExistingProtectionActive());
    }

    [Fact]
    public void DownloadOwnership_NasReconnectWhileCacheRemainsWarm_RecanonicalizesAndBlocksOverwrite()
    {
        // P1-02: NO InvalidateInMemoryCache()!
        // Phase 1: NAS offline -> Z:\report.csv recorded & cached in warm in-memory index.
        // Phase 2: NAS comes back online while cache is STILL WARM -> Z:\ now resolves to \\NAS\share\.
        // Phase 3: Server B tries to download /report.csv to \\NAS\share\report.csv -> MUST recognize Server A's ownership and redirect without overwrite!
        string simUnc = Path.Combine(_tempRoot, "p102_warm_unc");
        string simZ = Path.Combine(_tempRoot, "p102_warm_z");
        Directory.CreateDirectory(simUnc);
        Directory.CreateDirectory(simZ);

        string pathZ = Path.Combine(simZ, "report.csv");
        string pathUnc = Path.Combine(simUnc, "report.csv");

        // Phase 1: NAS offline (canonicalizer returns path as-is, leaving simZ key in warm cache)
        LocalPathCanonicalizer.OverrideForTest = p => p;
        DownloadPathOwnershipMap.RecordOwner(pathZ, "serverA|21|u|/report.csv");
        Assert.Equal("serverA|21|u|/report.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(pathZ));

        // Phase 2: NAS reconnects MID-BATCH without invalidating cache!
        File.WriteAllText(pathUnc, "SERVER_A_NAS_CONTENT", new UTF8Encoding(false));
        LocalPathCanonicalizer.OverrideForTest = p =>
            p.StartsWith(simZ, StringComparison.OrdinalIgnoreCase)
                ? simUnc + p[simZ.Length..]
                : p;

        // Warm-cache lookup via UNC MUST immediately find Server A (triggers in-place recanonicalization!)
        Assert.Equal("serverA|21|u|/report.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(pathUnc));

        // Phase 3: Server B tries to commit to pathUnc via real File.Move -> MUST NOT overwrite Server A's file!
        string tmpB = FtpTransferEngine.BuildIndependentLocalTempPath(pathUnc);
        File.WriteAllText(tmpB, "SERVER_B_NAS_CONTENT", new UTF8Encoding(false));
        bool allowOverwriteB = true;
        string savedB = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            simUnc, pathUnc, "/report.csv", "serverB|21|u", wasTransformed: false,
            (resolved, allowOverwrite) =>
            {
                allowOverwriteB = allowOverwrite;
                File.Move(tmpB, resolved, overwrite: allowOverwrite);
            },
            candidateExistedBeforeDownload: true);

        Assert.False(allowOverwriteB);
        Assert.NotEqual(pathUnc, savedB, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("SERVER_A_NAS_CONTENT", File.ReadAllText(pathUnc, Encoding.UTF8));
        Assert.Equal("SERVER_B_NAS_CONTENT", File.ReadAllText(savedB, Encoding.UTF8));
    }

    [Fact]
    public void DownloadOwnership_BaseOnlyLegacyMigrationCrashBeforeGen_ResumesCleanlyViaLegacyBakVerification()
    {
        // P2-03: Legacy base JSON ONLY (no legacy WAL). Crash occurs AFTER writing .legacy.bak and AFTER writing SchemaVersion=2 base JSON,
        // BEFORE writing .gen sidecar! Next startup MUST verify .legacy.bak SHA-256 + canonicalized EntriesSha256 and resume cleanly!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "p203_baseonly_crash");
        Directory.CreateDirectory(dlRoot);
        string f1 = Path.Combine(dlRoot, "legacy_only.csv");

        string legacyBaseJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [f1] = new { SourceKey = "srv|21|u|/legacy_only.csv", Confirmed = true, PreviousSourceKey = "" }
        });
        byte[] legacyBytes = new UTF8Encoding(false).GetBytes(legacyBaseJson);
        string legacyBaseSha = Convert.ToHexString(SHA256.HashData(legacyBytes)).ToLowerInvariant();

        var migratedEntries = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(f1)] = new DownloadOwnershipEntry
            {
                SourceKey = "srv|21|u|/legacy_only.csv",
                Confirmed = true
            }
        };
        var schema2Doc = new DownloadOwnershipBaseDocument
        {
            SchemaVersion = 2,
            Generation = 1,
            BaseSeq = 0,
            EntriesSha256 = DownloadPathOwnershipMap.ComputeEntriesSha256(migratedEntries),
            MigratedLegacyBaseSha256 = legacyBaseSha,
            MigratedLegacyWalSha256 = "",
            Entries = migratedEntries
        };

        // Simulate crash right before WriteGenSidecarStrictUnlocked:
        File.WriteAllBytes(DownloadPathOwnershipMap.MapFilePath + ".legacy.bak", legacyBytes);
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(schema2Doc), new UTF8Encoding(false));
        Assert.False(File.Exists(DownloadPathOwnershipMap.GenFilePath));
        Assert.False(File.Exists(DownloadPathOwnershipMap.WalFilePath));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var resumed = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Single(resumed);
        Assert.Equal("srv|21|u|/legacy_only.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(f1));
        Assert.True(File.Exists(DownloadPathOwnershipMap.GenFilePath));
        Assert.Equal("1|0|0|0", File.ReadAllText(DownloadPathOwnershipMap.GenFilePath, Encoding.UTF8).Trim());

        // Negative test: if .legacy.bak is tampered (SHA-256 mismatch) and .gen is missing -> MUST fail closed!
        File.Delete(DownloadPathOwnershipMap.GenFilePath);
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath + ".legacy.bak", "{}", new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());
    }

    [Fact]
    public void DownloadOwnership_PartialOrStaleLegacyBackup_IsReplacedAtomically_AndCorruptBackupWriteAbortsMigration()
    {
        // P2-04 Case A: Pre-existing truncated .legacy.bak MUST NOT be trusted blindly; migration must replace it atomically with exact match!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "p204_partial_bak");
        Directory.CreateDirectory(dlRoot);
        string f1 = Path.Combine(dlRoot, "file1.csv");

        string origBase = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [f1] = new { SourceKey = "srv|21|u|/file1.csv", Confirmed = true, PreviousSourceKey = "" }
        });
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, origBase, new UTF8Encoding(false));
        // Plant a truncated leftover .legacy.bak from a previous interrupted run
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath + ".legacy.bak", "{\"partial", new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var migrated = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Single(migrated);
        // .legacy.bak MUST now match the exact original base JSON!
        Assert.Equal(origBase, File.ReadAllText(DownloadPathOwnershipMap.MapFilePath + ".legacy.bak", Encoding.UTF8));

        // P2-04 Case B: Simulated partial write during backup creation -> integrity check fails, migration aborts, original untouched!
        string mapDir2 = Path.Combine(_tempRoot, "p204_corrupt_write");
        Directory.CreateDirectory(mapDir2);
        DownloadPathOwnershipMap.MapDirectoryOverride = mapDir2;
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, origBase, new UTF8Encoding(false));
        DownloadPathOwnershipMap.LegacyBackupCopyOverrideForTest = (src, tmpDst) =>
        {
            // Write only first 10 bytes (truncated!)
            File.WriteAllText(tmpDst, origBase[..10], new UTF8Encoding(false));
        };
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());
        Assert.Equal(origBase, File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8));
        Assert.False(File.Exists(DownloadPathOwnershipMap.MapFilePath + ".legacy.bak"));
        Assert.False(File.Exists(DownloadPathOwnershipMap.GenFilePath));
    }

    [Fact]
    public void DownloadOwnership_MissingGenSidecarDuringWarmCacheDeltaSync_FailsClosedInsteadOfAcceptingTruncatedWal()
    {
        // P2-05: Warm cache at Seq 1..2; external process adds Seq 3..4 to WAL AND deletes .gen sidecar (simulating Seq 5..6 lost + .gen missing).
        // Calling TryGetEntryStrict WITHOUT InvalidateInMemoryCache() MUST fail closed (never allow delta sync without .gen)!
        string dlRoot = Path.Combine(_tempRoot, "p205_warm_missing_gen");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "srv|21|u";

        string f1 = Path.Combine(dlRoot, "f1.csv");
        string f2 = Path.Combine(dlRoot, "f2.csv");
        string f3 = Path.Combine(dlRoot, "f3.csv");
        DownloadPathOwnershipMap.RecordOwner(f1, $"{resKey}|/f1.csv"); // Seq 1
        DownloadPathOwnershipMap.RecordOwner(f2, $"{resKey}|/f2.csv"); // Seq 2

        // Append valid Seq 3 to WAL so walStat.Length > _cachedWalLength, AND delete .gen sidecar!
        string seq3Line = JsonSerializer.Serialize(new DownloadOwnershipWalRecord
        {
            Op = "S",
            K = DownloadPathOwnershipMap.NormalizeLocalKey(f3),
            S = $"{resKey}|/f3.csv",
            C = true,
            P = "",
            G = 1,
            Seq = 3
        }) + "\n";
        File.AppendAllText(DownloadPathOwnershipMap.WalFilePath, seq3Line, new UTF8Encoding(false));
        File.Delete(DownloadPathOwnershipMap.GenFilePath);

        // Warm cache MUST NOT bypass .gen check via delta sync -> MUST throw NonRetryableTransferException!
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.TryGetEntryStrict(f3));
    }

    [Fact]
    public void DownloadOwnership_WarmCacheDeltaSync_RejectsWalLaggingBehindSidecarLatestSeq()
    {
        // P2-05: Warm cache at Seq 1; external process advances .gen to LatestSeq=4 while WAL only has Seq 1..2 -> MUST fail closed!
        string dlRoot = Path.Combine(_tempRoot, "p205_warm_wal_lag");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "srv|21|u";

        string f1 = Path.Combine(dlRoot, "f1.csv");
        string f2 = Path.Combine(dlRoot, "f2.csv");
        DownloadPathOwnershipMap.RecordOwner(f1, $"{resKey}|/f1.csv"); // Seq 1

        string seq2Line = JsonSerializer.Serialize(new DownloadOwnershipWalRecord
        {
            Op = "S",
            K = DownloadPathOwnershipMap.NormalizeLocalKey(f2),
            S = $"{resKey}|/f2.csv",
            C = true,
            P = "",
            G = 1,
            Seq = 2
        }) + "\n";
        File.AppendAllText(DownloadPathOwnershipMap.WalFilePath, seq2Line, new UTF8Encoding(false));
        // Sidecar says LatestSeq=4 while WAL ends at Seq=2 (Seq 3..4 missing!)
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "1|0|4|1\n", new UTF8Encoding(false));

        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.TryGetEntryStrict(f2));
    }

    [Fact]
    public void DownloadOwnership_SchemaVersion3_ProtectsStrictUntrackedPolicyAgainstTamperingOmissionAndLegacyDowngrade()
    {
        // P1-01: Verify SchemaVersion=3 requires StrictUntrackedExistingProtection, InitializationPending, PolicySha256,
        // rejects tampering or omission, and upgrades v0.7.19 SchemaVersion=2 preserving StrictUntrackedExistingProtection=true!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "p101_schema3_policy");
        Directory.CreateDirectory(dlRoot);
        string f1 = Path.Combine(dlRoot, "a.csv");
        File.WriteAllText(f1, "A", new UTF8Encoding(false));

        // 1) Upgrade from v0.7.19 SchemaVersion=2 with StrictUntrackedExistingProtection=true -> SchemaVersion=3
        var v0719Entries = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(f1)] = new DownloadOwnershipEntry
            {
                SourceKey = "srv|21|u|/a.csv",
                Confirmed = true
            }
        };
        string v0719BaseJson = JsonSerializer.Serialize(new
        {
            SchemaVersion = 2,
            Generation = 2L,
            BaseSeq = 1L,
            EntriesSha256 = DownloadPathOwnershipMap.ComputeEntriesSha256(v0719Entries),
            StrictUntrackedExistingProtection = true,
            Entries = v0719Entries
        });
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, v0719BaseJson, new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "2|1|1|0\n", new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var upgradedIdx = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        Assert.True(upgradedIdx.StrictUntrackedExistingProtection);
        string upgradedRaw = File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8);
        using (var doc = JsonDocument.Parse(upgradedRaw))
        {
            Assert.Equal(3, doc.RootElement.GetProperty("SchemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("StrictUntrackedExistingProtection").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("InitializationPending").GetBoolean());
            Assert.Equal(64, doc.RootElement.GetProperty("PolicySha256").GetString()!.Length);
        }

        // 2) Flipping StrictUntrackedExistingProtection true -> false WITHOUT updating PolicySha256 MUST fail closed!
        string tamperedFlip = upgradedRaw.Replace("\"StrictUntrackedExistingProtection\":true", "\"StrictUntrackedExistingProtection\":false");
        Assert.NotEqual(upgradedRaw, tamperedFlip);
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, tamperedFlip, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());

        // 3) Omitting StrictUntrackedExistingProtection in SchemaVersion=3 MUST fail closed!
        string omittedStrict = JsonSerializer.Serialize(new
        {
            SchemaVersion = 3,
            Generation = 2L,
            BaseSeq = 1L,
            EntriesSha256 = DownloadPathOwnershipMap.ComputeEntriesSha256(v0719Entries),
            PolicySha256 = DownloadPathOwnershipMap.ComputePolicySha256(3, 2, 1, false, false, DownloadPathOwnershipMap.ComputeEntriesSha256(v0719Entries)),
            InitializationPending = false,
            Entries = v0719Entries
        });
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, omittedStrict, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());

        // 4) Omitting PolicySha256 in SchemaVersion=3 MUST fail closed!
        string omittedPolicy = JsonSerializer.Serialize(new
        {
            SchemaVersion = 3,
            Generation = 2L,
            BaseSeq = 1L,
            EntriesSha256 = DownloadPathOwnershipMap.ComputeEntriesSha256(v0719Entries),
            StrictUntrackedExistingProtection = true,
            InitializationPending = false,
            Entries = v0719Entries
        });
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, omittedPolicy, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());
    }

    [Fact]
    public async Task ManualRestore_WhenMainIsNotFound_PersistsManualRestoreStagingBeforeRename_ProtectingOtherCandidatesOnCrash()
    {
        // P1-02: Entry is in auto-recovery state OldStagedPending; main=NotFound, old=Exists, temp=Exists.
        // User restores OLD candidate via real production ResolveRecoveryRestoreCandidateCoreAsync.
        // Assert:
        //  1) UploadJournalState.ManualRestoreStaging is ALREADY persisted on disk BEFORE RenameAsync(old -> main) runs!
        //  2) If process crashes immediately after RenameAsync(old -> main) before final state save,
        //     disk state is ManualRestoreStaging (NOT OldStagedPending!) so next startup will NEVER auto-delete temp!
        const string resKey = "ftp.example.com|21|u";
        var entry = new UploadJournalEntry
        {
            Id = "p102-restore-missing-main-old",
            ResourceKey = resKey,
            SiteKey = "ftp.example.com|21|u|2",
            Host = "ftp.example.com",
            Port = 21,
            User = "u",
            RemotePath = "/index.php",
            OldRemotePath = "/._ftpdx_old.ftpdxold",
            TempRemotePath = "/._ftpdx_tmp.ftpdxtmp",
            ExpectedNewSize = 200,
            State = UploadJournalState.OldStagedPending
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.ReleaseClaimStrict(entry.Id);

        UploadJournalState? statePersistedBeforeRename = null;
        bool oldMovedToMain = false;

        var opsCrashAfterRename = new FtpTransferEngine.ManualRestoreRemoteOps
        {
            CheckExistsThreeStateAsync = (path, _, _) =>
            {
                if (path == entry.RemotePath) return Task.FromResult(oldMovedToMain ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound);
                if (path == entry.OldRemotePath) return Task.FromResult(oldMovedToMain ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists);
                if (path == entry.TempRemotePath) return Task.FromResult(RemoteFileExistence.Exists);
                return Task.FromResult(RemoteFileExistence.NotFound);
            },
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(200L),
            RenameAsync = (src, dst, _) =>
            {
                Assert.Equal(entry.OldRemotePath, src);
                Assert.Equal(entry.RemotePath, dst);
                var diskEntries = UploadRecoveryJournal.LoadForResourceStrict(resKey);
                statePersistedBeforeRename = diskEntries.Single(e => e.Id == entry.Id).State;
                oldMovedToMain = true;
                // Simulate sudden process crash/disconnect immediately after rename completes!
                throw new IOException("Simulated crash right after rename");
            },
            TryRollbackStagedMainAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            AnyAuxiliaryCandidatesRemainAsync = (_, _) => Task.FromResult(true)
        };

        await Assert.ThrowsAsync<IOException>(() =>
            FtpTransferEngine.ResolveRecoveryRestoreCandidateCoreAsync(
                entry.Id, "sess1", resKey, entry.OldRemotePath, "OLD", opsCrashAfterRename, _ => { }, CancellationToken.None));

        // P2-05: 本ファイル不存在時は過去退避CURの誤自動復元も防ぐため ManualReviewRequired をリネーム前に永続保存する
        Assert.Equal(UploadJournalState.ManualReviewRequired, statePersistedBeforeRename);
        var afterCrash = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(e => e.Id == entry.Id);
        Assert.Equal(UploadJournalState.ManualReviewRequired, afterCrash.State);
        Assert.Equal(entry.TempRemotePath, afterCrash.TempRemotePath);
    }

    [Fact]
    public async Task ManualRestore_WhenMainIsNotFound_RestoringTempCandidatePersistsManualRestoreStagingBeforeRenameAndPreservesOld()
    {
        // P1-02: Restoring TEMP candidate when main=NotFound and old=Exists also persists ManualRestoreStaging BEFORE rename,
        // and keeps OLD candidate intact in ManualReviewRequired after completion!
        const string resKey = "ftp.example.com|21|u";
        var entry = new UploadJournalEntry
        {
            Id = "p102-restore-missing-main-temp",
            ResourceKey = resKey,
            SiteKey = "ftp.example.com|21|u|2",
            Host = "ftp.example.com",
            Port = 21,
            User = "u",
            RemotePath = "/app.php",
            OldRemotePath = "/._ftpdx_old2.ftpdxold",
            TempRemotePath = "/._ftpdx_tmp2.ftpdxtmp",
            ExpectedNewSize = 128,
            State = UploadJournalState.OldStagedConfirmed
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.ReleaseClaimStrict(entry.Id);

        UploadJournalState? stateBeforeRename = null;
        bool tempMovedToMain = false;

        var ops = new FtpTransferEngine.ManualRestoreRemoteOps
        {
            CheckExistsThreeStateAsync = (path, _, _) =>
            {
                if (path == entry.RemotePath) return Task.FromResult(tempMovedToMain ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound);
                if (path == entry.TempRemotePath) return Task.FromResult(tempMovedToMain ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists);
                if (path == entry.OldRemotePath) return Task.FromResult(RemoteFileExistence.Exists);
                return Task.FromResult(RemoteFileExistence.NotFound);
            },
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(128L),
            RenameAsync = (src, dst, _) =>
            {
                Assert.Equal(entry.TempRemotePath, src);
                Assert.Equal(entry.RemotePath, dst);
                stateBeforeRename = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(e => e.Id == entry.Id).State;
                tempMovedToMain = true;
                return Task.CompletedTask;
            },
            TryRollbackStagedMainAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            AnyAuxiliaryCandidatesRemainAsync = (ent, _) => Task.FromResult(!string.IsNullOrEmpty(ent.OldRemotePath))
        };

        await FtpTransferEngine.ResolveRecoveryRestoreCandidateCoreAsync(
            entry.Id, "sess2", resKey, entry.TempRemotePath, "TEMP", ops, _ => { }, CancellationToken.None);

        Assert.Equal(UploadJournalState.ManualReviewRequired, stateBeforeRename);
        var afterSuccess = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(e => e.Id == entry.Id);
        Assert.Equal(UploadJournalState.ManualReviewRequired, afterSuccess.State);
        Assert.Equal("", afterSuccess.TempRemotePath);
        Assert.Equal(entry.OldRemotePath, afterSuccess.OldRemotePath);
    }

    [Fact]
    public void DownloadOwnership_AfterMigrationFinalized_LossOfWalAndSidecarFailsClosedInsteadOfRollingBack()
    {
        // P2-03: After legacy base-only migration completes, InitializationPending=false & MigratedLegacyBaseSha256="".
        // Subsequent loss of BOTH WAL and .gen sidecar MUST fail closed (NOT regenerate .gen using .legacy.bak)!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "p203_post_migration_rollback");
        Directory.CreateDirectory(dlRoot);
        string f1 = Path.Combine(dlRoot, "old.csv");
        string f2 = Path.Combine(dlRoot, "new_after_migration.csv");

        string legacyFlatBase = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [f1] = new { SourceKey = "srv|21|u|/old.csv", Confirmed = true, PreviousSourceKey = "" }
        });
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, legacyFlatBase, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        // Complete migration
        var migrated = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Single(migrated);
        Assert.True(File.Exists(DownloadPathOwnershipMap.MapFilePath + ".legacy.bak"));
        using (var doc = JsonDocument.Parse(File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8)))
        {
            Assert.False(doc.RootElement.GetProperty("InitializationPending").GetBoolean());
            Assert.Equal("", doc.RootElement.GetProperty("MigratedLegacyBaseSha256").GetString());
        }

        // Perform normal operation (adds WAL record)
        DownloadPathOwnershipMap.RecordOwner(f2, "srv|21|u|/new_after_migration.csv");
        Assert.True(File.Exists(DownloadPathOwnershipMap.WalFilePath));

        // Now BOTH WAL and .gen vanish while finalized base JSON + .legacy.bak remain
        File.Delete(DownloadPathOwnershipMap.WalFilePath);
        File.Delete(DownloadPathOwnershipMap.GenFilePath);
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        // MUST FAIL CLOSED (zero silent rollback to pre-WAL 1-entry base!)
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());
    }

    [Fact]
    public void DownloadOwnership_EmptyBaseFinalizedFailsClosedOnMissingWalAndSidecar_WhilePendingInitialCrashResumes()
    {
        // P2-03:
        // Case A: Normal first write finalizes empty Gen 1 base (InitializationPending=false), writes WAL.
        //         Deleting BOTH WAL and .gen MUST fail closed!
        string dlRoot = Path.Combine(_tempRoot, "p203_empty_finalized");
        Directory.CreateDirectory(dlRoot);
        string f1 = Path.Combine(dlRoot, "first.csv");
        DownloadPathOwnershipMap.RecordOwner(f1, "srv|21|u|/first.csv");

        File.Delete(DownloadPathOwnershipMap.WalFilePath);
        File.Delete(DownloadPathOwnershipMap.GenFilePath);
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());

        // Case B: Genuine interrupted initial creation (InitializationPending=true, valid PolicySha256, empty Gen 1, no .gen, no .wal)
        //         resumes cleanly and flips InitializationPending to false!
        string emptyEntriesSha = DownloadPathOwnershipMap.ComputeEntriesSha256(new Dictionary<string, DownloadOwnershipEntry>());
        var pendingDoc = new DownloadOwnershipBaseDocument
        {
            SchemaVersion = DownloadOwnershipBaseDocument.CurrentSchemaVersion,
            Generation = 1,
            BaseSeq = 0,
            EntriesSha256 = emptyEntriesSha,
            PolicySha256 = DownloadPathOwnershipMap.ComputePolicySha256(DownloadOwnershipBaseDocument.CurrentSchemaVersion, 1, 0, false, true, emptyEntriesSha),
            StrictUntrackedExistingProtection = false,
            InitializationPending = true,
            Entries = new Dictionary<string, DownloadOwnershipEntry>()
        };
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(pendingDoc), new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var resumed = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Empty(resumed);
        Assert.True(File.Exists(DownloadPathOwnershipMap.GenFilePath));
        using var finalizedDoc = JsonDocument.Parse(File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8));
        Assert.False(finalizedDoc.RootElement.GetProperty("InitializationPending").GetBoolean());
    }

    [Fact]
    public void DownloadOwnership_StaleWalLockedDuringNasReconnect_BlocksGenerationAdvanceAndResumesCleanlyAfterUnlock()
    {
        // P2-04: Exact review scenario:
        // 1) NAS offline -> record Z:\report.csv in Gen 1 WAL.
        // 2) Lock Gen 1 WAL exclusively -> CompactNowStrict writes Gen 2 base + .gen, fails to delete Gen 1 WAL.
        // 3) NAS reconnects while Gen 1 WAL is STILL locked ->
        //    - Reads still protect via UNC in memory WITHOUT advancing disk to Gen 3!
        //    - Writes/commits/compactions MUST throw NonRetryableTransferException and keep disk at Gen 2!
        // 4) Unlock Gen 1 WAL -> cleans Gen 1 WAL, recanonicalizes to Gen 3 cleanly with zero generation mismatch!
        string simUnc = Path.Combine(_tempRoot, "p204_stale_unc");
        string simZ = Path.Combine(_tempRoot, "p204_stale_z");
        Directory.CreateDirectory(simUnc);
        Directory.CreateDirectory(simZ);

        string pathZ = Path.Combine(simZ, "report.csv");
        string pathUnc = Path.Combine(simUnc, "report.csv");
        string otherUnc = Path.Combine(simUnc, "other.csv");

        LocalPathCanonicalizer.OverrideForTest = p => p;
        DownloadPathOwnershipMap.RecordOwner(pathZ, "serverA|21|u|/report.csv");
        Assert.True(File.Exists(DownloadPathOwnershipMap.WalFilePath));

        if (OperatingSystem.IsWindows())
        {
            using (var walLock = new FileStream(DownloadPathOwnershipMap.WalFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                // Compaction advances disk to Gen 2, Gen 1 WAL remains locked
                Assert.Throws<IOException>(() => DownloadPathOwnershipMap.CompactNowStrict());
                using (var gen2Doc = JsonDocument.Parse(File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8)))
                {
                    Assert.Equal(2L, gen2Doc.RootElement.GetProperty("Generation").GetInt64());
                }

                // NAS reconnects while Gen 1 WAL is STILL locked!
                LocalPathCanonicalizer.OverrideForTest = p =>
                    p.StartsWith(simZ, StringComparison.OrdinalIgnoreCase)
                        ? simUnc + p[simZ.Length..]
                        : p;

                // Read lookup protects UNC path safely in memory, and disk MUST remain at Gen 2 (never Gen 3!)
                Assert.Equal("serverA|21|u|/report.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(pathUnc));
                using (var stillGen2 = JsonDocument.Parse(File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8)))
                {
                    Assert.Equal(2L, stillGen2.RootElement.GetProperty("Generation").GetInt64());
                }

                // Mutations MUST fail closed while Gen 1 WAL is locked, keeping disk at Gen 2
                Assert.Throws<NonRetryableTransferException>(() =>
                    DownloadPathOwnershipMap.RecordOwner(otherUnc, "serverA|21|u|/other.csv"));
                Assert.Throws<NonRetryableTransferException>(() =>
                    DownloadPathOwnershipMap.CompactNowStrict());
                using (var stillGen2AfterWrite = JsonDocument.Parse(File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8)))
                {
                    Assert.Equal(2L, stillGen2AfterWrite.RootElement.GetProperty("Generation").GetInt64());
                }
            }

            // Lock released -> next load/write cleans Gen 1 WAL, recanonicalizes to Gen 3, and resumes cleanly!
            DownloadPathOwnershipMap.RecordOwner(otherUnc, "serverA|21|u|/other.csv");
            DownloadPathOwnershipMap.InvalidateInMemoryCache();
            var reloaded = DownloadPathOwnershipMap.LoadSnapshotStrict();
            Assert.Equal(2, reloaded.Count);
            Assert.Equal("serverA|21|u|/report.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(pathUnc));
            Assert.Equal("serverA|21|u|/other.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(otherUnc));
        }
    }

    [Fact]
    public void DownloadOwnership_StaleOldGenWalRestoredWhileCurrentGenWalRequired_FailsClosedAndNeverRollsBackSidecar()
    {
        // P1-01: Base JSON is Gen 2 (BaseSeq=1), Sidecar is Gen 2 (LatestSeq=3, HasWal=1).
        // Someone restores an OLD Gen 1 WAL from backup, replacing the Gen 2 WAL!
        // Startup MUST fail closed, MUST NOT delete the WAL, and MUST NOT roll back .gen LatestSeq (3 -> 1),
        // so a SECOND restart ALSO fails closed!
        string dlRoot = Path.Combine(_tempRoot, "p101_wal_rollback_guard");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "srv|21|u";

        string f1 = Path.Combine(dlRoot, "f1.csv");
        string f2 = Path.Combine(dlRoot, "f2.csv");
        string f3 = Path.Combine(dlRoot, "f3.csv");

        DownloadPathOwnershipMap.RecordOwner(f1, $"{resKey}|/f1.csv"); // Gen 1, Seq 1
        string savedGen1Wal = File.ReadAllText(DownloadPathOwnershipMap.WalFilePath, Encoding.UTF8);

        DownloadPathOwnershipMap.CompactNowStrict(); // Gen 2, BaseSeq=1
        DownloadPathOwnershipMap.RecordOwner(f2, $"{resKey}|/f2.csv"); // Gen 2, Seq 2
        DownloadPathOwnershipMap.RecordOwner(f3, $"{resKey}|/f3.csv"); // Gen 2, Seq 3

        string genBefore = File.ReadAllText(DownloadPathOwnershipMap.GenFilePath, Encoding.UTF8).Trim();
        Assert.Equal("2|1|3|1", genBefore);

        // Replace current Gen 2 WAL with the OLD Gen 1 WAL from backup!
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, savedGen1Wal, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        // 1st startup MUST fail closed
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());

        // Sidecar MUST NOT have been rolled back to 2|1|1|0, and WAL MUST remain untouched for forensics!
        Assert.Equal("2|1|3|1", File.ReadAllText(DownloadPathOwnershipMap.GenFilePath, Encoding.UTF8).Trim());
        Assert.True(File.Exists(DownloadPathOwnershipMap.WalFilePath));

        // 2nd startup MUST ALSO fail closed!
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());
    }

    [Fact]
    public async Task SafeUpload_RemoteDirectoryConflict_NeverRenamesOrStagesDirectory_AndCleansTemp()
    {
        // P1-02: Verify MLST/LIST classification AND ExecuteSafeUploadCoreAsync refusing to rename/stage a directory!
        Assert.Equal(RemoteFileExistence.Exists, FtpTransferEngine.ClassifyFtpObjectTypeForFile(FtpObjectType.File));
        Assert.Equal(RemoteFileExistence.DirectoryConflict, FtpTransferEngine.ClassifyFtpObjectTypeForFile(FtpObjectType.Directory));
        Assert.Equal(RemoteFileExistence.Unknown, FtpTransferEngine.ClassifyFtpObjectTypeForFile(FtpObjectType.Link));

        var listItems = new List<FtpListItem>
        {
            new() { Name = "data", Type = FtpObjectType.Directory },
            new() { Name = "index.php", Type = FtpObjectType.File },
            new() { Name = "current", Type = FtpObjectType.Link }
        };
        Assert.Equal(RemoteFileExistence.DirectoryConflict,
            FtpTransferEngine.ClassifyRemoteListingEntriesForFile(listItems, "data", depth: 0, isManagedInternalTempFile: false, supportsMlst: false));
        Assert.Equal(RemoteFileExistence.Exists,
            FtpTransferEngine.ClassifyRemoteListingEntriesForFile(listItems, "index.php", depth: 0, isManagedInternalTempFile: false, supportsMlst: false));
        Assert.Equal(RemoteFileExistence.Unknown,
            FtpTransferEngine.ClassifyRemoteListingEntriesForFile(listItems, "current", depth: 0, isManagedInternalTempFile: false, supportsMlst: false));
        Assert.Equal(RemoteFileExistence.NotFound,
            FtpTransferEngine.ClassifyRemoteListingEntriesForFile(listItems, "missing.txt", depth: 0, isManagedInternalTempFile: false, supportsMlst: false));

        // End-to-end production ExecuteSafeUploadCoreAsync:
        // Case 1: Directory exists before direct rename -> ZERO renames executed, temp cleaned, journal removed!
        string upRoot = Path.Combine(_tempRoot, "p102_dir_conflict");
        Directory.CreateDirectory(upRoot);
        string localFile = Path.Combine(upRoot, "data");
        File.WriteAllText(localFile, "FILE_CONTENT", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        int renameCalls1 = 0;
        int tempDeletes1 = 0;
        var opsDirBeforeDirect = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(12L),
            RenameAsync = (_, _, _) => { renameCalls1++; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.DirectoryConflict),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-1L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(false),
            TryDeleteTempWithReconnectAsync = _ => { tempDeletes1++; return Task.FromResult(true); }
        };

        await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_dir1", localFile, "/public_html/data", 12, opsDirBeforeDirect,
                beforeCommitSwapAsync: null, _ => { }, CancellationToken.None));

        Assert.Equal(0, renameCalls1);
        Assert.Equal(1, tempDeletes1);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));

        // Case 2: Direct rename rejected, then Directory appears before staged-old fallback ->
        // MUST NEVER rename directory to .ftpdxold!
        int checkCount = 0;
        int renameCalls2 = 0;
        int tempDeletes2 = 0;
        var opsDirBeforeFallback = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(12L),
            RenameAsync = (_, _, _) =>
            {
                renameCalls2++;
                if (renameCalls2 == 1) throw new IOException("550 Cannot overwrite");
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            CheckMainExistsAsync = (_, _) =>
            {
                checkCount++;
                return Task.FromResult(checkCount == 1 ? RemoteFileExistence.NotFound : RemoteFileExistence.DirectoryConflict);
            },
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-1L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(false),
            TryDeleteTempWithReconnectAsync = _ => { tempDeletes2++; return Task.FromResult(true); }
        };

        await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_dir2", localFile, "/public_html/data", 12, opsDirBeforeFallback,
                beforeCommitSwapAsync: null, _ => { }, CancellationToken.None));

        Assert.Equal(1, renameCalls2); // Only the rejected direct rename; NEVER renamed directory to .ftpdxold!
        Assert.Equal(1, tempDeletes2);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public void DownloadOwnership_Schema2CompletedLegacyMigrationWithLostWalAndSidecar_RecoversConditionallyWithStrictProtection()
    {
        // P1-03: v0.7.19 SchemaVersion=2 base JSON still contains MigratedLegacyBaseSha256 even after migration completed.
        // If WAL and .gen are lost before upgrading to v0.7.21, conditional recovery MUST activate StrictUntrackedExistingProtection=true!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "p103_schema2_ambiguous");
        Directory.CreateDirectory(dlRoot);
        string fOld = Path.Combine(dlRoot, "old.csv");
        string fUntrackedLostFromWal = Path.Combine(dlRoot, "lost_from_wal.csv");
        File.WriteAllText(fOld, "1234567890", new UTF8Encoding(false));
        File.WriteAllText(fUntrackedLostFromWal, "1234567890", new UTF8Encoding(false));

        string legacyFlat = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [fOld] = new { SourceKey = "srv|21|u|/old.csv", Confirmed = true, PreviousSourceKey = "" }
        });
        byte[] legacyBytes = new UTF8Encoding(false).GetBytes(legacyFlat);
        string legacySha = Convert.ToHexString(SHA256.HashData(legacyBytes)).ToLowerInvariant();
        File.WriteAllBytes(DownloadPathOwnershipMap.MapFilePath + ".legacy.bak", legacyBytes);

        var entries = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(fOld)] = new DownloadOwnershipEntry { SourceKey = "srv|21|u|/old.csv", Confirmed = true }
        };
        var v0719Doc = new
        {
            SchemaVersion = 2,
            Generation = 1L,
            BaseSeq = 0L,
            EntriesSha256 = DownloadPathOwnershipMap.ComputeEntriesSha256(entries),
            MigratedLegacyBaseSha256 = legacySha,
            MigratedLegacyWalSha256 = "",
            StrictUntrackedExistingProtection = false,
            Entries = entries
        };
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(v0719Doc), new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var idx = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        Assert.True(idx.StrictUntrackedExistingProtection);
        Assert.True(DownloadPathOwnershipMap.IsStrictUntrackedExistingProtectionActive());

        // Untracked file whose WAL record was lost is now STRICTLY protected against skip and overwrite!
        var lostJob = new TransferJob("/lost_from_wal.csv", fUntrackedLostFromWal, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot);
        Assert.False(FtpTransferEngine.IsSameSizeLocalFile(lostJob, skipSameSize: true, "srv|21|u", idx));
    }

    [Fact]
    public async Task ManualRestore_WhenMainNotFoundAndPastStagedCurExists_DoesNotSetManualRestoreStagingSoPastCurIsNeverAutoRestored()
    {
        // P2-05: Entry has a historical StagedCurrentMainRemotePath ("old_cur.ftpdxcur") from a previous restore.
        // External actor deleted main (main=NotFound); user selects candidate C (OLD) and process crashes mid-restore.
        // Persisted state MUST be ManualReviewRequired (NOT ManualRestoreStaging!), so auto-recovery will NEVER auto-restore old_cur.ftpdxcur!
        const string resKey = "ftp.example.com|21|u";
        var entry = new UploadJournalEntry
        {
            Id = "p205-past-cur-protection",
            ResourceKey = resKey,
            SiteKey = "ftp.example.com|21|u|2",
            Host = "ftp.example.com",
            Port = 21,
            User = "u",
            RemotePath = "/index.php",
            OldRemotePath = "/._ftpdx_candC.ftpdxold",
            TempRemotePath = "/._ftpdx_tmpD.ftpdxtmp",
            StagedCurrentMainRemotePath = "/._ftpdx_pastA.ftpdxcur",
            ExpectedNewSize = 100,
            State = UploadJournalState.OldStagedPending
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.ReleaseClaimStrict(entry.Id);

        UploadJournalState? stateBeforeRename = null;
        var ops = new FtpTransferEngine.ManualRestoreRemoteOps
        {
            CheckExistsThreeStateAsync = (path, _, _) =>
            {
                if (path == entry.RemotePath) return Task.FromResult(RemoteFileExistence.NotFound);
                if (path == entry.OldRemotePath || path == entry.TempRemotePath || path == entry.StagedCurrentMainRemotePath)
                    return Task.FromResult(RemoteFileExistence.Exists);
                return Task.FromResult(RemoteFileExistence.NotFound);
            },
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(100L),
            RenameAsync = (_, _, _) =>
            {
                stateBeforeRename = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(e => e.Id == entry.Id).State;
                throw new IOException("Simulated crash during rename");
            },
            TryRollbackStagedMainAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            AnyAuxiliaryCandidatesRemainAsync = (_, _) => Task.FromResult(true)
        };

        await Assert.ThrowsAsync<IOException>(() =>
            FtpTransferEngine.ResolveRecoveryRestoreCandidateCoreAsync(
                entry.Id, "sess_p205", resKey, entry.OldRemotePath, "OLD", ops, _ => { }, CancellationToken.None));

        Assert.Equal(UploadJournalState.ManualReviewRequired, stateBeforeRename);
        var saved = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(e => e.Id == entry.Id);
        Assert.Equal(UploadJournalState.ManualReviewRequired, saved.State);
        Assert.Equal("/._ftpdx_pastA.ftpdxcur", saved.StagedCurrentMainRemotePath);
        Assert.Equal("/._ftpdx_tmpD.ftpdxtmp", saved.TempRemotePath);
    }

    [Fact]
    public void DownloadOwnershipWal_WarmCacheDeltaSync_DetectsModifiedAlreadyReadPrefixWithSameByteLength()
    {
        // P2-06: Process A caches Seq 1..2. Another process replaces Seq 1..2 with same-byte-length DIFFERENT content
        // AND appends Seq 3 so file length increases!
        // Process A's delta sync MUST detect the prefix SHA-256 mismatch and fail closed!
        string dlRoot = Path.Combine(_tempRoot, "p206_wal_prefix_tamper");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "srv|21|u";

        string f1 = Path.Combine(dlRoot, "file_aaa.csv");
        string f2 = Path.Combine(dlRoot, "file_bbb.csv");
        string f3 = Path.Combine(dlRoot, "file_ccc.csv");

        DownloadPathOwnershipMap.RecordOwner(f1, $"{resKey}|/file_aaa.csv"); // Seq 1
        DownloadPathOwnershipMap.RecordOwner(f2, $"{resKey}|/file_bbb.csv"); // Seq 2

        string originalWal = File.ReadAllText(DownloadPathOwnershipMap.WalFilePath, Encoding.UTF8);
        // Replace "/file_aaa.csv" with same-length "/file_zzz.csv" inside already-read prefix AND append a valid Seq 3!
        string alteredPrefix = originalWal.Replace("/file_aaa.csv", "/file_zzz.csv");
        Assert.Equal(originalWal.Length, alteredPrefix.Length);

        var rec3 = new DownloadOwnershipWalRecord
        {
            Op = "S",
            K = DownloadPathOwnershipMap.NormalizeLocalKey(f3),
            S = $"{resKey}|/file_ccc.csv",
            C = true,
            P = "",
            G = 1,
            Seq = 3
        };
        string appendedWal = alteredPrefix + JsonSerializer.Serialize(rec3) + "\n";
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, appendedWal, new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "1|0|3|1\n", new UTF8Encoding(false));

        // Warm-cache delta sync MUST detect altered prefix and fail closed!
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(f3));

        // Cold full reload MUST ALSO fail closed because Seq 1's chained hash H no longer matches!
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());
    }

    [Fact]
    public void DownloadOwnershipWal_ChainedHashDetectsTamperedRecordOnColdReload()
    {
        // P2-06: Even on cold load, tampering with an earlier WAL record breaks both its own H and next record's PrevH!
        string dlRoot = Path.Combine(_tempRoot, "p206_wal_chain_cold");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "srv|21|u";

        string f1 = Path.Combine(dlRoot, "one.csv");
        string f2 = Path.Combine(dlRoot, "two.csv");
        DownloadPathOwnershipMap.RecordOwner(f1, $"{resKey}|/one.csv");
        DownloadPathOwnershipMap.RecordOwner(f2, $"{resKey}|/two.csv");

        string walText = File.ReadAllText(DownloadPathOwnershipMap.WalFilePath, Encoding.UTF8);
        var lines = walText.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);

        // Verify PrevH/H were written and chained properly
        var r1 = JsonSerializer.Deserialize<DownloadOwnershipWalRecord>(lines[0])!;
        var r2 = JsonSerializer.Deserialize<DownloadOwnershipWalRecord>(lines[1])!;
        Assert.Equal(64, r1.H.Length);
        Assert.Equal(r1.H, r2.PrevH);

        // Recompute r1 with altered S AND valid r1.H, but keep original r2 (r2.PrevH != new r1.H) -> cold load MUST fail!
        r1.S = $"{resKey}|/hijacked.csv";
        r1.H = DownloadPathOwnershipMap.ComputeWalRecordChainHash(r1.PrevH, r1);
        File.WriteAllText(
            DownloadPathOwnershipMap.WalFilePath,
            JsonSerializer.Serialize(r1) + "\n" + lines[1] + "\n",
            new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());
    }

    [Fact]
    public void DownloadOwnership_Schema2MigratedLegacyWalRestoredWhileSidecarRequiresCurrentGenWal_FailsClosed()
    {
        // Guardrail: SchemaVersion=2 post-gen cleanup MUST ONLY apply when sidecar has HasWal=false && LatestSeq==BaseSeq.
        // If sidecar requires current-gen WAL (1|0|2|1), restoring the old v0.7.15 WAL MUST fail closed without rolling back .gen!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "s2_legacy_wal_rollback_guard");
        Directory.CreateDirectory(dlRoot);
        string f1 = Path.Combine(dlRoot, "a.csv");

        string oldWal = JsonSerializer.Serialize(new { Op = "S", K = f1, S = "srv|21|u|/a.csv", C = true, P = "" }) + "\n";
        byte[] oldWalBytes = new UTF8Encoding(false).GetBytes(oldWal);
        string walSha = Convert.ToHexString(SHA256.HashData(oldWalBytes)).ToLowerInvariant();

        var entries = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(f1)] = new DownloadOwnershipEntry { SourceKey = "srv|21|u|/a.csv", Confirmed = true }
        };
        var doc = new DownloadOwnershipBaseDocument
        {
            SchemaVersion = 2,
            Generation = 1,
            BaseSeq = 0,
            EntriesSha256 = DownloadPathOwnershipMap.ComputeEntriesSha256(entries),
            MigratedLegacyWalSha256 = walSha,
            Entries = entries
        };

        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(doc), new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "1|0|2|1\n", new UTF8Encoding(false));
        File.WriteAllBytes(DownloadPathOwnershipMap.WalFilePath, oldWalBytes);
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());
        Assert.Equal("1|0|2|1", File.ReadAllText(DownloadPathOwnershipMap.GenFilePath, Encoding.UTF8).Trim());
        Assert.True(File.Exists(DownloadPathOwnershipMap.WalFilePath));
    }

    [Fact]
    public async Task AutoRecoveryAndRollback_DirectoryConflict_NeverRenamesOrDeletesAndMovesToManualReview()
    {
        // P1-01:
        // 1) TryRollbackStagedOldFileCoreAsync MUST NOT rename when mainEx=DirectoryConflict OR oldEx=DirectoryConflict!
        int rbRenames = 0;
        var rbRes1 = await FtpTransferEngine.TryRollbackStagedOldFileCoreAsync(
            (p, _) => Task.FromResult(p == "/site/data" ? RemoteFileExistence.DirectoryConflict : RemoteFileExistence.Exists),
            (_, _) => { rbRenames++; return Task.CompletedTask; },
            _ => Task.FromResult(100L),
            "/site/._ftpdx_old.ftpdxold", "/site/data", 100);
        Assert.Equal(RollbackOutcome.Unknown, rbRes1);
        Assert.Equal(0, rbRenames);

        var rbRes2 = await FtpTransferEngine.TryRollbackStagedOldFileCoreAsync(
            (p, _) => Task.FromResult(p == "/site/data" ? RemoteFileExistence.NotFound : RemoteFileExistence.DirectoryConflict),
            (_, _) => { rbRenames++; return Task.CompletedTask; },
            _ => Task.FromResult(100L),
            "/site/._ftpdx_old.ftpdxold", "/site/data", 100);
        Assert.Equal(RollbackOutcome.Unknown, rbRes2);
        Assert.Equal(0, rbRenames);

        // 2) RecoverSinglePendingUploadCoreAsync in Swapped state when main=DirectoryConflict, old=Exists ->
        //    ZERO renames, ZERO deletes, transitions entry to ManualReviewRequired!
        const string resKey = "ftp.example.com|21|u";
        var entry = new UploadJournalEntry
        {
            Id = "p101-auto-rec-dirconflict",
            ResourceKey = resKey,
            SiteKey = "ftp.example.com|21|u|2",
            Host = "ftp.example.com",
            Port = 21,
            User = "u",
            RemotePath = "/public_html/data",
            OldRemotePath = "/public_html/._ftpdx_old.ftpdxold",
            TempRemotePath = "/public_html/._ftpdx_tmp.ftpdxtmp",
            ExpectedNewSize = 128,
            State = UploadJournalState.Swapped
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);

        int recRenames = 0;
        int recDeletes = 0;
        var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) =>
            {
                if (p == entry.RemotePath) return Task.FromResult(RemoteFileExistence.DirectoryConflict);
                if (p == entry.OldRemotePath) return Task.FromResult(RemoteFileExistence.Exists);
                return Task.FromResult(RemoteFileExistence.NotFound);
            },
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-1L),
            DeleteFileAsync = (_, _) => { recDeletes++; return Task.CompletedTask; },
            RenameAsync = (_, _, _) => { recRenames++; return Task.CompletedTask; },
            EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => { recDeletes++; return Task.CompletedTask; }
        };

        bool removed = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(entry, ops, _ => { }, CancellationToken.None);
        Assert.False(removed);
        Assert.Equal(0, recRenames);
        Assert.Equal(0, recDeletes);
        var after = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(e => e.Id == entry.Id);
        Assert.Equal(UploadJournalState.ManualReviewRequired, after.State);
    }

    [Fact]
    public void DownloadOwnership_Schema2RecoveryWithExistingOldWalAndMissingSidecar_EnforcesStrictUntrackedProtection()
    {
        // P1-02: SchemaVersion=2 with missing .gen AND matching old MigratedLegacyWalSha256 WAL ->
        // Conditional recovery MUST enforce StrictUntrackedExistingProtection=true so untracked existing files cannot be overwritten/skipped!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "p102_s2_wal_strict");
        Directory.CreateDirectory(dlRoot);
        string fTracked = Path.Combine(dlRoot, "tracked.csv");
        string fUntracked = Path.Combine(dlRoot, "untracked_from_lost_wal.csv");
        File.WriteAllText(fTracked, "1234567890", new UTF8Encoding(false));
        File.WriteAllText(fUntracked, "1234567890", new UTF8Encoding(false));

        string oldWal = JsonSerializer.Serialize(new { Op = "S", K = fTracked, S = "srv|21|u|/tracked.csv", C = true, P = "" }) + "\n";
        byte[] oldWalBytes = new UTF8Encoding(false).GetBytes(oldWal);
        string walSha = Convert.ToHexString(SHA256.HashData(oldWalBytes)).ToLowerInvariant();

        var entries = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(fTracked)] = new DownloadOwnershipEntry { SourceKey = "srv|21|u|/tracked.csv", Confirmed = true }
        };
        var s2Doc = new
        {
            SchemaVersion = 2,
            Generation = 1L,
            BaseSeq = 0L,
            EntriesSha256 = DownloadPathOwnershipMap.ComputeEntriesSha256(entries),
            MigratedLegacyWalSha256 = walSha,
            StrictUntrackedExistingProtection = false,
            Entries = entries
        };

        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(s2Doc), new UTF8Encoding(false));
        File.WriteAllBytes(DownloadPathOwnershipMap.WalFilePath, oldWalBytes);
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var idx = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        Assert.True(idx.StrictUntrackedExistingProtection);
        Assert.True(DownloadPathOwnershipMap.IsStrictUntrackedExistingProtectionActive());
        Assert.False(File.Exists(DownloadPathOwnershipMap.WalFilePath));

        // Untracked existing file MUST NOT be skipped or overwritten!
        var untrackedJob = new TransferJob("/untracked_from_lost_wal.csv", fUntracked, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot);
        Assert.False(FtpTransferEngine.IsSameSizeLocalFile(untrackedJob, skipSameSize: true, "srv|21|u", idx));

        string tmpDl = FtpTransferEngine.BuildIndependentLocalTempPath(fUntracked);
        File.WriteAllText(tmpDl, "NEW_FTP_DATA", new UTF8Encoding(false));
        bool observedOverwrite = true;
        string saved = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, fUntracked, "/untracked_from_lost_wal.csv", "srv|21|u", false,
            (resolved, allowOverwrite) =>
            {
                observedOverwrite = allowOverwrite;
                File.Move(tmpDl, resolved, overwrite: allowOverwrite);
            },
            candidateExistedBeforeDownload: true);
        Assert.False(observedOverwrite);
        Assert.NotEqual(fUntracked, saved, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("1234567890", File.ReadAllText(fUntracked, Encoding.UTF8));
    }

    [Fact]
    public async Task ManualRestore_WhenMainIsDirectoryConflict_RejectsRestoreAndKeepsCandidatesIntact()
    {
        // P2-03: Production ResolveRecoveryRestoreCandidateCoreAsync MUST reject DirectoryConflict at entry.RemotePath with ZERO renames!
        const string resKey = "ftp.example.com|21|u";
        var entry = new UploadJournalEntry
        {
            Id = "p203-manual-restore-dirconflict",
            ResourceKey = resKey,
            SiteKey = "ftp.example.com|21|u|2",
            Host = "ftp.example.com",
            Port = 21,
            User = "u",
            RemotePath = "/public_html/data",
            OldRemotePath = "/public_html/._ftpdx_old.ftpdxold",
            State = UploadJournalState.ManualReviewRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.ReleaseClaimStrict(entry.Id);

        int renames = 0;
        var ops = new FtpTransferEngine.ManualRestoreRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) =>
                Task.FromResult(p == entry.RemotePath ? RemoteFileExistence.DirectoryConflict : RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(100L),
            RenameAsync = (_, _, _) => { renames++; return Task.CompletedTask; },
            TryRollbackStagedMainAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            AnyAuxiliaryCandidatesRemainAsync = (_, _) => Task.FromResult(true)
        };

        await Assert.ThrowsAsync<IOException>(() =>
            FtpTransferEngine.ResolveRecoveryRestoreCandidateCoreAsync(
                entry.Id, "sess_p203", resKey, entry.OldRemotePath, "OLD", ops, _ => { }, CancellationToken.None));

        Assert.Equal(0, renames);
        var saved = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(e => e.Id == entry.Id);
        Assert.Equal(entry.OldRemotePath, saved.OldRemotePath);
    }

    [Fact]
    public async Task SafeUpload_DirectRenamePreCheckUnknown_BlocksRenameWithoutDeletingTemp()
    {
        // P2-04: Even with beforeCommitSwapAsync == null (overwrite confirmation omitted / AlwaysOverwrite),
        // if pre-direct-rename CheckMainExistsAsync returns Unknown (e.g. symlink or indeterminate type),
        // RenameAsync MUST NOT execute, journal transitions to CommitStateUnknown, and temp is preserved!
        string upRoot = Path.Combine(_tempRoot, "p204_unknown_before_direct");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "linktarget.php");
        File.WriteAllText(localSrc, "HELLO_WORLD", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        int renameCalls = 0;
        int tempDeletes = 0;
        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            RenameAsync = (_, _, _) => { renameCalls++; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Unknown),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-1L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.Unknown),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(false),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Unknown),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(false),
            TryDeleteTempWithReconnectAsync = _ => { tempDeletes++; return Task.FromResult(true); }
        };

        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_p204", localSrc, "/public_html/current", 11, ops,
                beforeCommitSwapAsync: null, _ => { }, CancellationToken.None));

        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex.Outcome);
        Assert.Equal(0, renameCalls);
        Assert.Equal(0, tempDeletes);
        var saved = UploadRecoveryJournal.LoadForResourceStrict(resKey);
        Assert.Single(saved);
        Assert.Equal(UploadJournalState.CommitStateUnknown, saved[0].State);
    }

    [Fact]
    public void DownloadOwnershipWal_UnchainedRecordAfterChainedRecord_IsRejectedOnColdAndDeltaSync()
    {
        // P2-05: After chained records (Seq 1..2 with PrevH/H), stripping PrevH/H on Seq 3
        // MUST be rejected on BOTH warm-cache delta sync AND cold full reload!
        string dlRoot = Path.Combine(_tempRoot, "p205_unchained_after_chained");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "srv|21|u";

        string f1 = Path.Combine(dlRoot, "f1.csv");
        string f2 = Path.Combine(dlRoot, "f2.csv");
        string f3 = Path.Combine(dlRoot, "f3.csv");
        DownloadPathOwnershipMap.RecordOwner(f1, $"{resKey}|/f1.csv"); // Seq 1 (chained)
        DownloadPathOwnershipMap.RecordOwner(f2, $"{resKey}|/f2.csv"); // Seq 2 (chained)

        // Append an UNCHAINED record (PrevH="" & H="") at Seq 3 and advance .gen to Seq 3
        var forgedUnchainedSeq3 = new DownloadOwnershipWalRecord
        {
            Op = "S",
            K = DownloadPathOwnershipMap.NormalizeLocalKey(f3),
            S = $"{resKey}|/forged.csv",
            C = true,
            P = "",
            G = 1,
            Seq = 3,
            PrevH = "",
            H = ""
        };
        File.AppendAllText(DownloadPathOwnershipMap.WalFilePath, JsonSerializer.Serialize(forgedUnchainedSeq3) + "\n", new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "1|0|3|1\n", new UTF8Encoding(false));

        // 1) Warm-cache delta sync MUST reject unchained Seq 3 after chained Seq 1..2!
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(f3));

        // 2) Cold full reload MUST ALSO reject unchained Seq 3!
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());
    }

    public static IEnumerable<object[]> All16RollbackStateCombinations()
    {
        var states = new[]
        {
            RemoteFileExistence.Exists,
            RemoteFileExistence.NotFound,
            RemoteFileExistence.Unknown,
            RemoteFileExistence.DirectoryConflict
        };
        foreach (var mainEx in states)
        {
            foreach (var oldEx in states)
            {
                yield return new object[] { mainEx, oldEx };
            }
        }
    }

    [Theory]
    [MemberData(nameof(All16RollbackStateCombinations))]
    public async Task Rollback_All16StateCombinations_OnlyRenamesWhenMainNotFoundAndOldExists(
        RemoteFileExistence mainEx,
        RemoteFileExistence oldEx)
    {
        // P1-01 / Combinatorial Matrix: Exhaustive 4x4=16 state verification on production TryRollbackStagedOldFileCoreAsync
        int renameCalls = 0;
        bool renamed = false;

        var outcome = await FtpTransferEngine.TryRollbackStagedOldFileCoreAsync(
            (path, _) =>
            {
                if (renamed)
                {
                    return Task.FromResult(path == "/site/app.php" ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound);
                }
                return Task.FromResult(path == "/site/app.php" ? mainEx : oldEx);
            },
            (_, _) =>
            {
                renameCalls++;
                renamed = true;
                return Task.CompletedTask;
            },
            _ => Task.FromResult(128L),
            "/site/._ftpdx_old.ftpdxold",
            "/site/app.php",
            128);

        if (mainEx == RemoteFileExistence.NotFound && oldEx == RemoteFileExistence.Exists)
        {
            Assert.Equal(1, renameCalls);
            Assert.Equal(RollbackOutcome.Restored, outcome);
        }
        else
        {
            Assert.Equal(0, renameCalls);
            Assert.Equal(RollbackOutcome.Unknown, outcome);
        }
    }

    public static IEnumerable<object[]> All64AutoRecoveryCombinations()
    {
        var states = new[]
        {
            RemoteFileExistence.Exists,
            RemoteFileExistence.NotFound,
            RemoteFileExistence.Unknown,
            RemoteFileExistence.DirectoryConflict
        };
        foreach (var mainEx in states)
        {
            foreach (var oldEx in states)
            {
                foreach (var tmpEx in states)
                {
                    yield return new object[] { mainEx, oldEx, tmpEx };
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(All64AutoRecoveryCombinations))]
    public async Task AutoRecovery_Swapped_All64CombinationsOfMainOldTemp_NeverMutatesWhenAnyCandidateIsConflictOrUnknown(
        RemoteFileExistence mainEx,
        RemoteFileExistence oldEx,
        RemoteFileExistence tmpEx)
    {
        // P2-03 / Combinatorial Matrix: Exhaustive 4x4x4=64 state verification on production RecoverSinglePendingUploadCoreAsync!
        // Specifically guarantees that when TEMP is DirectoryConflict or Unknown, OLD is NEVER deleted prematurely!
        const string resKey = "ftp.example.com|21|u";
        string id = $"p203-matrix-{mainEx}-{oldEx}-{tmpEx}-{Guid.NewGuid():N}";
        var entry = new UploadJournalEntry
        {
            Id = id,
            ResourceKey = resKey,
            SiteKey = "ftp.example.com|21|u|2",
            Host = "ftp.example.com",
            Port = 21,
            User = "u",
            RemotePath = "/site/app.php",
            OldRemotePath = "/site/._ftpdx_old.ftpdxold",
            TempRemotePath = "/site/._ftpdx_tmp.ftpdxtmp",
            ExpectedNewSize = 100,
            State = UploadJournalState.Swapped
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);

        int renames = 0;
        int deletes = 0;
        var curMain = mainEx;
        var curOld = oldEx;
        var curTmp = tmpEx;

        var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) =>
            {
                if (p == entry.RemotePath) return Task.FromResult(curMain);
                if (p == entry.OldRemotePath) return Task.FromResult(curOld);
                if (p == entry.TempRemotePath) return Task.FromResult(curTmp);
                return Task.FromResult(RemoteFileExistence.NotFound);
            },
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(100L),
            DeleteFileAsync = (p, _) =>
            {
                deletes++;
                if (p == entry.OldRemotePath) curOld = RemoteFileExistence.NotFound;
                if (p == entry.TempRemotePath) curTmp = RemoteFileExistence.NotFound;
                return Task.CompletedTask;
            },
            RenameAsync = (src, dst, _) =>
            {
                renames++;
                if (src == entry.OldRemotePath && dst == entry.RemotePath)
                {
                    curOld = RemoteFileExistence.NotFound;
                    curMain = RemoteFileExistence.Exists;
                }
                return Task.CompletedTask;
            },
            EnsureRemoteFileDeletedStrictAsync = (p, _, _, _) =>
            {
                deletes++;
                if (p == entry.OldRemotePath) curOld = RemoteFileExistence.NotFound;
                if (p == entry.TempRemotePath) curTmp = RemoteFileExistence.NotFound;
                return Task.CompletedTask;
            }
        };

        bool removed = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(entry, ops, _ => { }, CancellationToken.None);

        bool anyConflict = mainEx == RemoteFileExistence.DirectoryConflict || oldEx == RemoteFileExistence.DirectoryConflict || tmpEx == RemoteFileExistence.DirectoryConflict;
        bool anyUnknown = mainEx == RemoteFileExistence.Unknown || oldEx == RemoteFileExistence.Unknown || tmpEx == RemoteFileExistence.Unknown;

        if (anyConflict)
        {
            Assert.False(removed);
            Assert.Equal(0, renames);
            Assert.Equal(0, deletes);
            var saved = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(e => e.Id == id);
            Assert.Equal(UploadJournalState.ManualReviewRequired, saved.State);
        }
        else if (anyUnknown)
        {
            Assert.False(removed);
            Assert.Equal(0, renames);
            Assert.Equal(0, deletes);
            var saved = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(e => e.Id == id);
            Assert.Equal(UploadJournalState.Swapped, saved.State);
        }
        else
        {
            // All 8 normal combinations (Exists/NotFound across MAIN, OLD, TEMP): verify exact final files, counts, and journal state!
            if (mainEx == RemoteFileExistence.Exists)
            {
                int expectedDeletes = (oldEx == RemoteFileExistence.Exists ? 1 : 0) + (tmpEx == RemoteFileExistence.Exists ? 1 : 0);
                Assert.True(removed);
                Assert.Equal(0, renames);
                Assert.Equal(expectedDeletes, deletes);
                Assert.Equal(RemoteFileExistence.Exists, curMain);
                Assert.Equal(RemoteFileExistence.NotFound, curOld);
                Assert.Equal(RemoteFileExistence.NotFound, curTmp);
                Assert.DoesNotContain(UploadRecoveryJournal.LoadForResourceStrict(resKey), e => e.Id == id);
            }
            else if (oldEx == RemoteFileExistence.Exists)
            {
                // MAIN=NotFound, OLD=Exists -> restore OLD->MAIN, then clean TEMP if present
                int expectedDeletes = tmpEx == RemoteFileExistence.Exists ? 1 : 0;
                Assert.True(removed);
                Assert.Equal(1, renames);
                Assert.Equal(expectedDeletes, deletes);
                Assert.Equal(RemoteFileExistence.Exists, curMain);
                Assert.Equal(RemoteFileExistence.NotFound, curOld);
                Assert.Equal(RemoteFileExistence.NotFound, curTmp);
                Assert.DoesNotContain(UploadRecoveryJournal.LoadForResourceStrict(resKey), e => e.Id == id);
            }
            else if (tmpEx == RemoteFileExistence.Exists)
            {
                // MAIN=NotFound, OLD=NotFound, TEMP=Exists -> protect sole remaining copy in ManualReviewRequired
                Assert.False(removed);
                Assert.Equal(0, renames);
                Assert.Equal(0, deletes);
                Assert.Equal(RemoteFileExistence.NotFound, curMain);
                Assert.Equal(RemoteFileExistence.NotFound, curOld);
                Assert.Equal(RemoteFileExistence.Exists, curTmp);
                var saved = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(e => e.Id == id);
                Assert.Equal(UploadJournalState.ManualReviewRequired, saved.State);
            }
            else
            {
                // P2-05: MAIN=NotFound, OLD=NotFound, TEMP=NotFound in Swapped -> production transitions to ManualReviewRequired for user review
                Assert.False(removed);
                Assert.Equal(0, renames);
                Assert.Equal(0, deletes);
                var saved = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(e => e.Id == id);
                Assert.Equal(UploadJournalState.ManualReviewRequired, saved.State);
            }
        }

        // Cleanup journal entry for isolation
        try { UploadRecoveryJournal.RemoveStrict(id); } catch { }
    }

    [Fact]
    public async Task AutoRecovery_ManualRestoreStaging_DoesNotAutoRestoreWhenOldOrTempIsDirectoryConflictOrUnknown()
    {
        // P2-03: Even when main=NotFound & cur=Exists, if OLD or TEMP is DirectoryConflict/Unknown,
        // ManualRestoreStaging MUST NOT execute RenameAsync!
        const string resKey = "ftp.example.com|21|u";
        var entry = new UploadJournalEntry
        {
            Id = "p203-mrs-old-dirconflict",
            ResourceKey = resKey,
            SiteKey = "ftp.example.com|21|u|2",
            Host = "ftp.example.com",
            Port = 21,
            User = "u",
            RemotePath = "/site/app.php",
            OldRemotePath = "/site/._ftpdx_old.ftpdxold",
            TempRemotePath = "/site/._ftpdx_tmp.ftpdxtmp",
            StagedCurrentMainRemotePath = "/site/._ftpdx_cur.ftpdxcur",
            State = UploadJournalState.ManualRestoreStaging
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);

        int renames = 0;
        var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) =>
            {
                if (p == entry.RemotePath) return Task.FromResult(RemoteFileExistence.NotFound);
                if (p == entry.StagedCurrentMainRemotePath) return Task.FromResult(RemoteFileExistence.Exists);
                if (p == entry.OldRemotePath) return Task.FromResult(RemoteFileExistence.DirectoryConflict);
                return Task.FromResult(RemoteFileExistence.NotFound);
            },
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-1L),
            DeleteFileAsync = (_, _) => Task.CompletedTask,
            RenameAsync = (_, _, _) => { renames++; return Task.CompletedTask; },
            EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => Task.CompletedTask
        };

        bool removed = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(entry, ops, _ => { }, CancellationToken.None);
        Assert.False(removed);
        Assert.Equal(0, renames);
        var saved = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(e => e.Id == entry.Id);
        Assert.Equal(UploadJournalState.ManualReviewRequired, saved.State);
    }

    [Theory]
    [InlineData("recovery_wal_after_strict_base")]
    [InlineData("recovery_wal_after_gen")]
    [InlineData("recovery_wal_after_wal_delete")]
    public void DownloadOwnership_Schema2WithOldWal_CrashAtEveryPersistenceStep_PreservesStrictUntrackedProtection(string crashStep)
    {
        // P1-01: Simulate sudden crash immediately after EACH persistence step during Schema 2 (with old WAL) recovery!
        // On restart, StrictUntrackedExistingProtection MUST ALWAYS remain true (never lost to false)!
        string mapDir = Path.Combine(_tempRoot, $"p101_wal_{crashStep}");
        Directory.CreateDirectory(mapDir);
        DownloadPathOwnershipMap.MapDirectoryOverride = mapDir;

        string dlRoot = Path.Combine(_tempRoot, $"p101_wal_dl_{crashStep}");
        Directory.CreateDirectory(dlRoot);
        string fTracked = Path.Combine(dlRoot, "tracked.csv");
        File.WriteAllText(fTracked, "1234567890", new UTF8Encoding(false));

        string oldWal = JsonSerializer.Serialize(new { Op = "S", K = fTracked, S = "srv|21|u|/tracked.csv", C = true, P = "" }) + "\n";
        byte[] oldWalBytes = new UTF8Encoding(false).GetBytes(oldWal);
        string walSha = Convert.ToHexString(SHA256.HashData(oldWalBytes)).ToLowerInvariant();

        var entries = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(fTracked)] = new DownloadOwnershipEntry { SourceKey = "srv|21|u|/tracked.csv", Confirmed = true }
        };
        var s2Doc = new
        {
            SchemaVersion = 2,
            Generation = 1L,
            BaseSeq = 0L,
            EntriesSha256 = DownloadPathOwnershipMap.ComputeEntriesSha256(entries),
            MigratedLegacyWalSha256 = walSha,
            StrictUntrackedExistingProtection = false,
            Entries = entries
        };
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(s2Doc), new UTF8Encoding(false));
        File.WriteAllBytes(DownloadPathOwnershipMap.WalFilePath, oldWalBytes);
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        DownloadPathOwnershipMap.MigrationStepHookForTest = step =>
        {
            if (step == crashStep) throw new IOException($"Simulated power loss at {step}");
        };

        Assert.Throws<IOException>(() => DownloadPathOwnershipMap.LoadSnapshotIndexStrict());

        // Restart cleanly after power loss
        DownloadPathOwnershipMap.MigrationStepHookForTest = null;
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var resumed = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        Assert.True(resumed.StrictUntrackedExistingProtection);
        Assert.True(DownloadPathOwnershipMap.IsStrictUntrackedExistingProtectionActive());
        Assert.False(File.Exists(DownloadPathOwnershipMap.WalFilePath));
        Assert.True(File.Exists(DownloadPathOwnershipMap.GenFilePath));
        using var finalDoc = JsonDocument.Parse(File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8));
        Assert.Equal(3, finalDoc.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.True(finalDoc.RootElement.GetProperty("StrictUntrackedExistingProtection").GetBoolean());
        Assert.False(finalDoc.RootElement.GetProperty("InitializationPending").GetBoolean());
    }

    [Theory]
    [InlineData("recovery_baseonly_after_strict_base")]
    [InlineData("recovery_baseonly_after_gen")]
    public void DownloadOwnership_Schema2BaseOnly_CrashAtEveryPersistenceStep_PreservesStrictUntrackedProtection(string crashStep)
    {
        // P1-01: Same crash-at-every-step proof for WAL-absent Schema 2 recovery!
        string mapDir = Path.Combine(_tempRoot, $"p101_baseonly_{crashStep}");
        Directory.CreateDirectory(mapDir);
        DownloadPathOwnershipMap.MapDirectoryOverride = mapDir;

        string dlRoot = Path.Combine(_tempRoot, $"p101_baseonly_dl_{crashStep}");
        Directory.CreateDirectory(dlRoot);
        string fOld = Path.Combine(dlRoot, "old.csv");

        string legacyFlat = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [fOld] = new { SourceKey = "srv|21|u|/old.csv", Confirmed = true, PreviousSourceKey = "" }
        });
        byte[] legacyBytes = new UTF8Encoding(false).GetBytes(legacyFlat);
        string legacySha = Convert.ToHexString(SHA256.HashData(legacyBytes)).ToLowerInvariant();
        File.WriteAllBytes(DownloadPathOwnershipMap.MapFilePath + ".legacy.bak", legacyBytes);

        var entries = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(fOld)] = new DownloadOwnershipEntry { SourceKey = "srv|21|u|/old.csv", Confirmed = true }
        };
        var s2Doc = new
        {
            SchemaVersion = 2,
            Generation = 1L,
            BaseSeq = 0L,
            EntriesSha256 = DownloadPathOwnershipMap.ComputeEntriesSha256(entries),
            MigratedLegacyBaseSha256 = legacySha,
            MigratedLegacyWalSha256 = "",
            StrictUntrackedExistingProtection = false,
            Entries = entries
        };
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(s2Doc), new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        DownloadPathOwnershipMap.MigrationStepHookForTest = step =>
        {
            if (step == crashStep) throw new IOException($"Simulated power loss at {step}");
        };

        Assert.Throws<IOException>(() => DownloadPathOwnershipMap.LoadSnapshotIndexStrict());

        DownloadPathOwnershipMap.MigrationStepHookForTest = null;
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var resumed = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        Assert.True(resumed.StrictUntrackedExistingProtection);
        Assert.True(DownloadPathOwnershipMap.IsStrictUntrackedExistingProtectionActive());
        Assert.True(File.Exists(DownloadPathOwnershipMap.GenFilePath));
        using var finalDoc = JsonDocument.Parse(File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8));
        Assert.Equal(3, finalDoc.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.True(finalDoc.RootElement.GetProperty("StrictUntrackedExistingProtection").GetBoolean());
        Assert.False(finalDoc.RootElement.GetProperty("InitializationPending").GetBoolean());
    }

    [Fact]
    public void PartitionRetryItems_NeverPromotesFileTransferToDirectoryScan_AndValidateUploadSourceBlocksDirectory()
    {
        // P1-02: Originally selected single file C:\Work\config fails; before retry, config is replaced by a folder containing secrets!
        // PartitionRetryItems MUST NOT promote TransferJobKind.FileTransfer to DirectoryScan,
        // and ValidateUploadSourceFilePath MUST throw NonRetryableTransferException!
        string replacedDir = Path.Combine(_tempRoot, "config");
        Directory.CreateDirectory(replacedDir);
        File.WriteAllText(Path.Combine(replacedDir, "credentials.txt"), "SECRET", new UTF8Encoding(false));

        var failedSingleFile = new FailedTransferItem(
            new TransferJob("/public_html/config", replacedDir, 42, IsUpload: true, TransferJobKind.FileTransfer, _tempRoot),
            "Connection dropped", DateTime.Now, "k", "ftp.example.com", 21, "u", "s1");

        var (fileItems, dirScanItems) = FtpTransferEngine.PartitionRetryItems(new[] { failedSingleFile });

        Assert.Empty(dirScanItems);
        Assert.Single(fileItems);
        Assert.Equal(TransferJobKind.FileTransfer, fileItems[0].Job.Kind);

        Assert.Throws<NonRetryableTransferException>(() =>
            FtpTransferEngine.ValidateUploadSourceFilePath(fileItems[0].Job.LocalPath));

        // Meanwhile, a MissingLocalPath that was restored as a regular file converts cleanly to FileTransfer
        string restoredSingleFile = Path.Combine(_tempRoot, "restored_single.txt");
        File.WriteAllText(restoredSingleFile, "OK", new UTF8Encoding(false));
        var missingRestoredAsFile = new FailedTransferItem(
            new TransferJob("/public_html/restored_single.txt", restoredSingleFile, 0, IsUpload: true, TransferJobKind.MissingLocalPath, _tempRoot),
            "Missing before scan", DateTime.Now, "k", "ftp.example.com", 21, "u", "s1");

        var (fileItems2, dirScanItems2) = FtpTransferEngine.PartitionRetryItems(new[] { missingRestoredAsFile });
        Assert.Empty(dirScanItems2);
        Assert.Single(fileItems2);
        Assert.Equal(TransferJobKind.FileTransfer, fileItems2[0].Job.Kind);
    }

    [Fact]
    public void NonMlstFileExistence_SizeSuccessAloneNeverConfirmsRegularFile_AndTempListingRequiresFileType()
    {
        // P2-04: Even when SIZE returns >= 0 (e.g. symlink following target), non-MLST classification MUST NOT return Exists unless LIST confirms File!
        Assert.Equal(RemoteFileExistence.Unknown,
            FtpTransferEngine.ResolveNonMlstFileExistence(RemoteFileExistence.Unknown, directoryExists: false, sizeResult: 512, fileExistsResult: true, isManagedInternalTempFile: false));
        Assert.Equal(RemoteFileExistence.DirectoryConflict,
            FtpTransferEngine.ResolveNonMlstFileExistence(RemoteFileExistence.DirectoryConflict, directoryExists: false, sizeResult: 512, fileExistsResult: true, isManagedInternalTempFile: false));
        Assert.Equal(RemoteFileExistence.DirectoryConflict,
            FtpTransferEngine.ResolveNonMlstFileExistence(RemoteFileExistence.NotFound, directoryExists: true, sizeResult: 512, fileExistsResult: true, isManagedInternalTempFile: false));
        // Unlisted user file with SIZE >= 0 -> Unknown (type unconfirmed!)
        Assert.Equal(RemoteFileExistence.Unknown,
            FtpTransferEngine.ResolveNonMlstFileExistence(RemoteFileExistence.NotFound, directoryExists: false, sizeResult: 512, fileExistsResult: true, isManagedInternalTempFile: false));
        // Confirmed regular File in LIST -> Exists
        Assert.Equal(RemoteFileExistence.Exists,
            FtpTransferEngine.ResolveNonMlstFileExistence(RemoteFileExistence.Exists, directoryExists: false, sizeResult: 512, fileExistsResult: true, isManagedInternalTempFile: false));
        // Absent everywhere -> NotFound
        Assert.Equal(RemoteFileExistence.NotFound,
            FtpTransferEngine.ResolveNonMlstFileExistence(RemoteFileExistence.NotFound, directoryExists: false, sizeResult: -1, fileExistsResult: false, isManagedInternalTempFile: false));

        // VerifyUploadedTempFileSizeAsync helper MUST reject Directory or Link entries in LIST
        var listing = new List<FtpListItem>
        {
            new() { Name = "._ftpdx_ok.ftpdxtmp", Type = FtpObjectType.File, Size = 256 },
            new() { Name = "._ftpdx_dir.ftpdxtmp", Type = FtpObjectType.Directory, Size = 4096 },
            new() { Name = "._ftpdx_lnk.ftpdxtmp", Type = FtpObjectType.Link, Size = 256 }
        };
        Assert.Equal(256L, FtpTransferEngine.TryExtractTempFileSizeFromListing(listing, "._ftpdx_ok.ftpdxtmp"));
        Assert.Equal(-2L, FtpTransferEngine.TryExtractTempFileSizeFromListing(listing, "._ftpdx_dir.ftpdxtmp"));
        Assert.Equal(-2L, FtpTransferEngine.TryExtractTempFileSizeFromListing(listing, "._ftpdx_lnk.ftpdxtmp"));
    }

    [Theory]
    [InlineData(RemoteFileExistence.Exists, 1, true)]
    [InlineData(RemoteFileExistence.NotFound, 0, true)]
    [InlineData(RemoteFileExistence.Unknown, 0, false)]
    [InlineData(RemoteFileExistence.DirectoryConflict, 0, false)]
    public async Task TryDeleteManagedFileStrictCore_All4States_OnlyDeletesConfirmedRegularFile(
        RemoteFileExistence initialState,
        int expectedDeleteCalls,
        bool expectedResult)
    {
        // P2-05: Shared strict cleanup core MUST check type BEFORE DeleteFile across all 4 states!
        int deleteCalls = 0;
        var currentState = initialState;

        bool result = await FtpTransferEngine.TryDeleteManagedFileStrictCoreAsync(
            (_, _, _) => Task.FromResult(currentState),
            (_, _) =>
            {
                deleteCalls++;
                currentState = RemoteFileExistence.NotFound;
                return Task.CompletedTask;
            },
            "/site/._ftpdx_tmp.ftpdxtmp",
            CancellationToken.None);

        Assert.Equal(expectedDeleteCalls, deleteCalls);
        Assert.Equal(expectedResult, result);
    }

    [Fact]
    public void DownloadOwnershipWal_AllUnchainedRecordsRejectedWhenRequireWalHashChainPersisted_AndPolicyTamperingFailsClosed()
    {
        // P2-06:
        // 1) Normal v0.7.23 map persists RequireWalHashChain=true covered by PolicySha256.
        // 2) Replacing ALL WAL records (Seq 1..2) with unchained records (PrevH="", H="") MUST fail closed at Seq 1!
        // 3) Flipping RequireWalHashChain true -> false OR removing it from base JSON MUST fail PolicySha256!
        string dlRoot = Path.Combine(_tempRoot, "p206_require_wal_chain");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "srv|21|u";

        string f1 = Path.Combine(dlRoot, "a.csv");
        string f2 = Path.Combine(dlRoot, "b.csv");
        DownloadPathOwnershipMap.RecordOwner(f1, $"{resKey}|/a.csv"); // Seq 1
        DownloadPathOwnershipMap.RecordOwner(f2, $"{resKey}|/b.csv"); // Seq 2

        string baseRaw = File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8);
        using (var doc = JsonDocument.Parse(baseRaw))
        {
            Assert.True(doc.RootElement.GetProperty("RequireWalHashChain").GetBoolean());
        }

        // Replace ENTIRE WAL with unchained Seq 1..2 records (NO PrevH, NO H on ANY line!)
        string allUnchainedWal =
            JsonSerializer.Serialize(new DownloadOwnershipWalRecord { Op = "S", K = DownloadPathOwnershipMap.NormalizeLocalKey(f1), S = $"{resKey}|/forged1.csv", C = true, P = "", G = 1, Seq = 1 }) + "\n" +
            JsonSerializer.Serialize(new DownloadOwnershipWalRecord { Op = "S", K = DownloadPathOwnershipMap.NormalizeLocalKey(f2), S = $"{resKey}|/forged2.csv", C = true, P = "", G = 1, Seq = 2 }) + "\n";
        string savedValidWal = File.ReadAllText(DownloadPathOwnershipMap.WalFilePath, Encoding.UTF8);
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, allUnchainedWal, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());

        // Restore valid WAL, then tamper RequireWalHashChain true -> false in base JSON -> PolicySha256 MUST fail closed!
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, savedValidWal, new UTF8Encoding(false));
        string tamperedPolicy = baseRaw.Replace("\"RequireWalHashChain\":true", "\"RequireWalHashChain\":false");
        Assert.NotEqual(baseRaw, tamperedPolicy);
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, tamperedPolicy, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());
    }

    [Fact]
    public void DownloadOwnership_MixedOldUnchainedAndNewChainedWal_CompactsSafelyAndSurvivesMultipleRestarts()
    {
        // P1-01: Base JSON has RequireWalHashChain=false (e.g. v0.7.20/v0.7.22), WAL has Seq 1..2 UNCHAINED + Seq 3..4 CHAINED!
        // Restart 1 MUST compact mixed WAL to Gen 2 with RequireWalHashChain=true (NOT leave unchained Seq 1 on disk!).
        // Restarts 2 & 3 MUST load cleanly, append chained Seq 5, and reject unchained records thereafter!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "p101_mixed_wal_upgrade");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "srv|21|u";

        string f1 = Path.Combine(dlRoot, "f1.csv");
        string f2 = Path.Combine(dlRoot, "f2.csv");
        string f3 = Path.Combine(dlRoot, "f3.csv");
        string f4 = Path.Combine(dlRoot, "f4.csv");
        string f5 = Path.Combine(dlRoot, "f5.csv");

        var emptyEntries = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase);
        string emptySha = DownloadPathOwnershipMap.ComputeEntriesSha256(emptyEntries);
        string legacySchema3Base = JsonSerializer.Serialize(new
        {
            SchemaVersion = 3,
            Generation = 1L,
            BaseSeq = 0L,
            EntriesSha256 = emptySha,
            PolicySha256 = DownloadPathOwnershipMap.ComputePolicySha256(3, 1, 0, false, false, emptySha, requireWalHashChain: false),
            StrictUntrackedExistingProtection = false,
            InitializationPending = false,
            Entries = emptyEntries
        });

        // Build mixed WAL: Seq 1..2 unchained, Seq 3..4 properly chained from computed hash of Seq 1..2!
        var r1 = new DownloadOwnershipWalRecord { Op = "S", K = DownloadPathOwnershipMap.NormalizeLocalKey(f1), S = $"{resKey}|/f1.csv", C = true, P = "", G = 1, Seq = 1 };
        var r2 = new DownloadOwnershipWalRecord { Op = "S", K = DownloadPathOwnershipMap.NormalizeLocalKey(f2), S = $"{resKey}|/f2.csv", C = true, P = "", G = 1, Seq = 2 };
        string h0 = DownloadPathOwnershipMap.ComputeWalGenesisHash(1, 0);
        string h1 = DownloadPathOwnershipMap.ComputeWalRecordChainHash(h0, r1);
        string h2 = DownloadPathOwnershipMap.ComputeWalRecordChainHash(h1, r2);
        var r3 = new DownloadOwnershipWalRecord { Op = "S", K = DownloadPathOwnershipMap.NormalizeLocalKey(f3), S = $"{resKey}|/f3.csv", C = true, P = "", G = 1, Seq = 3, PrevH = h2 };
        r3.H = DownloadPathOwnershipMap.ComputeWalRecordChainHash(r3.PrevH, r3);
        var r4 = new DownloadOwnershipWalRecord { Op = "S", K = DownloadPathOwnershipMap.NormalizeLocalKey(f4), S = $"{resKey}|/f4.csv", C = true, P = "", G = 1, Seq = 4, PrevH = r3.H };
        r4.H = DownloadPathOwnershipMap.ComputeWalRecordChainHash(r4.PrevH, r4);

        string mixedWal =
            JsonSerializer.Serialize(r1) + "\n" +
            JsonSerializer.Serialize(r2) + "\n" +
            JsonSerializer.Serialize(r3) + "\n" +
            JsonSerializer.Serialize(r4) + "\n";

        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, legacySchema3Base, new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, mixedWal, new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "1|0|4|1\n", new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        // Restart 1: Loads all 4 entries, compacts mixed WAL to Gen 2 with RequireWalHashChain=true, deletes old WAL!
        var loaded1 = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Equal(4, loaded1.Count);
        Assert.False(File.Exists(DownloadPathOwnershipMap.WalFilePath));
        using (var d1 = JsonDocument.Parse(File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8)))
        {
            Assert.Equal(2L, d1.RootElement.GetProperty("Generation").GetInt64());
            Assert.Equal(4L, d1.RootElement.GetProperty("BaseSeq").GetInt64());
            Assert.True(d1.RootElement.GetProperty("RequireWalHashChain").GetBoolean());
        }

        // Restart 2: Clean reload with 0 errors!
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        var loaded2 = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Equal(4, loaded2.Count);
        Assert.Equal($"{resKey}|/f1.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(f1));
        Assert.Equal($"{resKey}|/f4.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(f4));

        // Append new chained record (Seq 5 in Gen 2) and perform Restart 3!
        DownloadPathOwnershipMap.RecordOwner(f5, $"{resKey}|/f5.csv");
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        var loaded3 = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Equal(5, loaded3.Count);
        Assert.Equal($"{resKey}|/f5.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(f5));

        // Replacing Gen 2 WAL with unchained Seq 5 MUST now fail closed!
        var forgedUnchained = new DownloadOwnershipWalRecord
        {
            Op = "S", K = DownloadPathOwnershipMap.NormalizeLocalKey(f5), S = $"{resKey}|/hijack.csv", C = true, P = "", G = 2, Seq = 5
        };
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, JsonSerializer.Serialize(forgedUnchained) + "\n", new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.Throws<NonRetryableTransferException>(() => DownloadPathOwnershipMap.LoadSnapshotStrict());
    }

    [Fact]
    public void DownloadOwnership_AllUnchainedLegacySchema3Wal_CompactsSafelyAndEnablesHashChain()
    {
        // P1-01: All-unchained WAL (from v0.7.20 before hash chains) under SchemaVersion=3 (RequireWalHashChain=false)
        // MUST compact cleanly to Gen 2 with RequireWalHashChain=true and survive subsequent restarts!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "p101_all_unchained_s3");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "srv|21|u";

        string f1 = Path.Combine(dlRoot, "old1.csv");
        string f2 = Path.Combine(dlRoot, "old2.csv");
        var emptyEntries = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase);
        string emptySha = DownloadPathOwnershipMap.ComputeEntriesSha256(emptyEntries);
        string baseJson = JsonSerializer.Serialize(new
        {
            SchemaVersion = 3,
            Generation = 1L,
            BaseSeq = 0L,
            EntriesSha256 = emptySha,
            PolicySha256 = DownloadPathOwnershipMap.ComputePolicySha256(3, 1, 0, false, false, emptySha, requireWalHashChain: false),
            StrictUntrackedExistingProtection = false,
            InitializationPending = false,
            Entries = emptyEntries
        });
        string oldWal =
            JsonSerializer.Serialize(new DownloadOwnershipWalRecord { Op = "S", K = DownloadPathOwnershipMap.NormalizeLocalKey(f1), S = $"{resKey}|/old1.csv", C = true, P = "", G = 1, Seq = 1 }) + "\n" +
            JsonSerializer.Serialize(new DownloadOwnershipWalRecord { Op = "S", K = DownloadPathOwnershipMap.NormalizeLocalKey(f2), S = $"{resKey}|/old2.csv", C = true, P = "", G = 1, Seq = 2 }) + "\n";

        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, baseJson, new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, oldWal, new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "1|0|2|1\n", new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var loaded1 = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Equal(2, loaded1.Count);
        Assert.False(File.Exists(DownloadPathOwnershipMap.WalFilePath));

        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        var loaded2 = DownloadPathOwnershipMap.LoadSnapshotStrict();
        Assert.Equal(2, loaded2.Count);
        Assert.Equal($"{resKey}|/old2.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(f2));
    }

    [Fact]
    public void DownloadOwnership_Schema2WithExistingSidecarAndOldWal_EnforcesStrictUntrackedProtectionAndBlocksOverwrite()
    {
        // P1-02: Schema 2 (StrictUntrackedExistingProtection=false) + EXISTING .gen (1|0|0|0) + remaining old v0.7.15 WAL
        // (left over from an interrupted v0.7.22 migration).
        // v0.7.24 MUST upgrade to Schema 3 with StrictUntrackedExistingProtection=true and protect untracked existing files!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "p102_s2_with_gen_and_oldwal");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "srv|21|u";

        string fTracked = Path.Combine(dlRoot, "tracked.csv");
        string fUntracked = Path.Combine(dlRoot, "untracked_existing.csv");
        File.WriteAllText(fTracked, "1234567890", new UTF8Encoding(false));
        File.WriteAllText(fUntracked, "ORIGINAL_UNTRACKED", new UTF8Encoding(false));

        string oldWal = JsonSerializer.Serialize(new { Op = "S", K = fTracked, S = $"{resKey}|/tracked.csv", C = true, P = "" }) + "\n";
        byte[] oldWalBytes = new UTF8Encoding(false).GetBytes(oldWal);
        string walSha = Convert.ToHexString(SHA256.HashData(oldWalBytes)).ToLowerInvariant();

        var entries = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(fTracked)] = new DownloadOwnershipEntry { SourceKey = $"{resKey}|/tracked.csv", Confirmed = true }
        };
        var s2Doc = new
        {
            SchemaVersion = 2,
            Generation = 1L,
            BaseSeq = 0L,
            EntriesSha256 = DownloadPathOwnershipMap.ComputeEntriesSha256(entries),
            MigratedLegacyWalSha256 = walSha,
            StrictUntrackedExistingProtection = false,
            Entries = entries
        };

        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(s2Doc), new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "1|0|0|0\n", new UTF8Encoding(false));
        File.WriteAllBytes(DownloadPathOwnershipMap.WalFilePath, oldWalBytes);
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var idx = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        Assert.True(idx.StrictUntrackedExistingProtection);
        Assert.True(DownloadPathOwnershipMap.IsStrictUntrackedExistingProtectionActive());
        Assert.False(File.Exists(DownloadPathOwnershipMap.WalFilePath));

        using (var upgradedDoc = JsonDocument.Parse(File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8)))
        {
            Assert.Equal(3, upgradedDoc.RootElement.GetProperty("SchemaVersion").GetInt32());
            Assert.True(upgradedDoc.RootElement.GetProperty("StrictUntrackedExistingProtection").GetBoolean());
            Assert.False(upgradedDoc.RootElement.GetProperty("InitializationPending").GetBoolean());
        }

        // Verify untracked existing file is NOT overwritten via real File.Move!
        string tmp = FtpTransferEngine.BuildIndependentLocalTempPath(fUntracked);
        File.WriteAllText(tmp, "REMOTE_OVERWRITE_ATTEMPT", new UTF8Encoding(false));
        bool allowOverwrite = true;
        string saved = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, fUntracked, "/untracked_existing.csv", resKey, wasTransformed: false,
            (resolved, ow) => { allowOverwrite = ow; File.Move(tmp, resolved, overwrite: ow); },
            candidateExistedBeforeDownload: true);

        Assert.False(allowOverwrite);
        Assert.NotEqual(fUntracked, saved, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("ORIGINAL_UNTRACKED", File.ReadAllText(fUntracked, Encoding.UTF8));
    }

    [Fact]
    public async Task UploadPreview_PreservesSelectedLocalTargetType_BlocksFileToDirExpansionAndDirToFileSwap()
    {
        // P1-03:
        // Case 1: User selected a FILE ("config"), before scan it is replaced by a DIRECTORY containing secrets ->
        //         MUST return 0 jobs and 1 ScanError with Kind=FileTransfer (NEVER enumerate secrets!).
        string caseDir = Path.Combine(_tempRoot, "p103_selection_type");
        Directory.CreateDirectory(caseDir);
        string pathChangedToDir = Path.Combine(caseDir, "config");
        Directory.CreateDirectory(pathChangedToDir);
        File.WriteAllText(Path.Combine(pathChangedToDir, "credentials.txt"), "TOP_SECRET", new UTF8Encoding(false));

        var preview1 = await FtpTransferEngine.BuildUploadPreviewAsync(
            new[] { new LocalSelectionTarget(pathChangedToDir, IsDirectory: false) },
            "/public_html",
            onScanProgress: null,
            CancellationToken.None);

        Assert.Empty(preview1.Jobs);
        Assert.NotNull(preview1.ScanErrors);
        Assert.Single(preview1.ScanErrors!);
        Assert.Equal(TransferJobKind.FileTransfer, preview1.ScanErrors![0].Job.Kind);

        // Case 2: User selected a FILE ("vanished_file"), it disappears before scan -> recorded as FileTransfer (NOT MissingLocalPath!).
        //         Then it reappears as a DIRECTORY before retry -> PartitionRetryItems MUST NOT promote to DirectoryScan!
        string vanishedFilePath = Path.Combine(caseDir, "vanished_file");
        var preview2 = await FtpTransferEngine.BuildUploadPreviewAsync(
            new[] { new LocalSelectionTarget(vanishedFilePath, IsDirectory: false) },
            "/public_html",
            onScanProgress: null,
            CancellationToken.None);

        Assert.Empty(preview2.Jobs);
        Assert.NotNull(preview2.ScanErrors);
        Assert.Single(preview2.ScanErrors!);
        Assert.Equal(TransferJobKind.FileTransfer, preview2.ScanErrors![0].Job.Kind);

        Directory.CreateDirectory(vanishedFilePath);
        File.WriteAllText(Path.Combine(vanishedFilePath, "secret.csv"), "DATA", new UTF8Encoding(false));
        var (retryFiles, retryDirs) = FtpTransferEngine.PartitionRetryItems(preview2.ScanErrors!);
        Assert.Empty(retryDirs);
        Assert.Single(retryFiles);
        Assert.Equal(TransferJobKind.FileTransfer, retryFiles[0].Job.Kind);

        // Case 3: User selected a FOLDER ("folder_to_file"), before scan it is replaced by a FILE -> MUST stop as DirectoryScan error!
        string folderToFilePath = Path.Combine(caseDir, "folder_to_file");
        File.WriteAllText(folderToFilePath, "NOW_A_FILE", new UTF8Encoding(false));
        var preview3 = await FtpTransferEngine.BuildUploadPreviewAsync(
            new[] { new LocalSelectionTarget(folderToFilePath, IsDirectory: true) },
            "/public_html",
            onScanProgress: null,
            CancellationToken.None);

        Assert.Empty(preview3.Jobs);
        Assert.NotNull(preview3.ScanErrors);
        Assert.Single(preview3.ScanErrors!);
        Assert.Equal(TransferJobKind.DirectoryScan, preview3.ScanErrors![0].Job.Kind);

        // Case 4: User selected a FOLDER ("vanished_dir"), disappears before scan -> recorded as DirectoryScan;
        //         once restored as folder, PartitionRetryItems keeps it in DirScanItems!
        string vanishedDirPath = Path.Combine(caseDir, "vanished_dir");
        var preview4 = await FtpTransferEngine.BuildUploadPreviewAsync(
            new[] { new LocalSelectionTarget(vanishedDirPath, IsDirectory: true) },
            "/public_html",
            onScanProgress: null,
            CancellationToken.None);

        Assert.Empty(preview4.Jobs);
        Assert.NotNull(preview4.ScanErrors);
        Assert.Single(preview4.ScanErrors!);
        Assert.Equal(TransferJobKind.DirectoryScan, preview4.ScanErrors![0].Job.Kind);

        Directory.CreateDirectory(vanishedDirPath);
        var (retryFiles4, retryDirs4) = FtpTransferEngine.PartitionRetryItems(preview4.ScanErrors!);
        Assert.Empty(retryFiles4);
        Assert.Single(retryDirs4);
        Assert.Equal(TransferJobKind.DirectoryScan, retryDirs4[0].Job.Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DownloadOwnership_UnconfirmedReservationAfterCrash_NeverOverwritesExternalFileEvenWithStrictOffOrOn(bool strictUntracked)
    {
        // P1-04: Crash right after ownership reservation (Confirmed=false) before File.Move -> external app creates file at dest ->
        // Re-downloading the same remote file MUST NOT overwrite external app's file (with BOTH StrictUntracked=false and true) using real File.Move!
        string mapDir = Path.Combine(_tempRoot, $"p104_unconf_map_{strictUntracked}");
        Directory.CreateDirectory(mapDir);
        DownloadPathOwnershipMap.MapDirectoryOverride = mapDir;

        string dlRoot = Path.Combine(_tempRoot, $"p104_unconf_dl_{strictUntracked}");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|u";
        string dest = Path.Combine(dlRoot, "report.csv");
        string sourceKey = DownloadPathOwnershipMap.BuildSourceKey(resKey, "/report.csv");

        // Plant a Schema 3 base with an UNCONFIRMED reservation (Confirmed=false) simulating crash right before File.Move
        var entries = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(dest)] = new DownloadOwnershipEntry
            {
                SourceKey = sourceKey,
                Confirmed = false,
                PreviousSourceKey = ""
            }
        };
        string entriesSha = DownloadPathOwnershipMap.ComputeEntriesSha256(entries);
        var doc = new DownloadOwnershipBaseDocument
        {
            SchemaVersion = 3,
            Generation = 1,
            BaseSeq = 0,
            EntriesSha256 = entriesSha,
            PolicySha256 = DownloadPathOwnershipMap.ComputePolicySha256(3, 1, 0, strictUntracked, false, entriesSha, requireWalHashChain: true),
            StrictUntrackedExistingProtection = strictUntracked,
            InitializationPending = false,
            RequireWalHashChain = true,
            Entries = entries
        };
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(doc), new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "1|0|0|0\n", new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        // External app creates a file at dest after the crash
        File.WriteAllText(dest, "EXTERNAL_APP_IMPORTANT_FILE", new UTF8Encoding(false));

        string tmpDl = FtpTransferEngine.BuildIndependentLocalTempPath(dest);
        File.WriteAllText(tmpDl, "FTP_REDOWNLOAD_CONTENT", new UTF8Encoding(false));
        bool observedOverwrite = true;
        string savedPath = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, dest, "/report.csv", resKey, wasTransformed: false,
            (resolved, allowOverwrite) =>
            {
                observedOverwrite = allowOverwrite;
                File.Move(tmpDl, resolved, overwrite: allowOverwrite);
            },
            candidateExistedBeforeDownload: true);

        Assert.False(observedOverwrite);
        Assert.NotEqual(dest, savedPath, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("EXTERNAL_APP_IMPORTANT_FILE", File.ReadAllText(dest, Encoding.UTF8));
        Assert.Equal("FTP_REDOWNLOAD_CONTENT", File.ReadAllText(savedPath, Encoding.UTF8));

        // Positive case: persist an actual unconfirmed reservation (Confirmed=false) to disk storage where NO file exists on disk ->
        // re-download MUST reuse destEmpty cleanly and upgrade it to Confirmed=true!
        string emptyMapDir = Path.Combine(_tempRoot, $"p104_unconf_empty_{strictUntracked}");
        Directory.CreateDirectory(emptyMapDir);
        DownloadPathOwnershipMap.MapDirectoryOverride = emptyMapDir;
        string destEmpty = Path.Combine(dlRoot, "clean_retry.csv");
        var emptyCaseEntries = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(destEmpty)] = new DownloadOwnershipEntry
            {
                SourceKey = DownloadPathOwnershipMap.BuildSourceKey(resKey, "/clean_retry.csv"),
                Confirmed = false
            }
        };
        string emptyCaseSha = DownloadPathOwnershipMap.ComputeEntriesSha256(emptyCaseEntries);
        var emptyCaseDoc = new DownloadOwnershipBaseDocument
        {
            SchemaVersion = 3,
            Generation = 1,
            BaseSeq = 0,
            EntriesSha256 = emptyCaseSha,
            PolicySha256 = DownloadPathOwnershipMap.ComputePolicySha256(3, 1, 0, strictUntracked, false, emptyCaseSha, requireWalHashChain: true),
            StrictUntrackedExistingProtection = strictUntracked,
            InitializationPending = false,
            RequireWalHashChain = true,
            Entries = emptyCaseEntries
        };
        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(emptyCaseDoc), new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "1|0|0|0\n", new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        Assert.False(DownloadPathOwnershipMap.TryGetEntryStrict(destEmpty)!.Confirmed);

        string tmpClean = FtpTransferEngine.BuildIndependentLocalTempPath(destEmpty);
        File.WriteAllText(tmpClean, "CLEAN_DATA", new UTF8Encoding(false));
        string savedClean = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, destEmpty, "/clean_retry.csv", resKey, wasTransformed: false,
            (resolved, allowOverwrite) =>
            {
                Assert.False(allowOverwrite);
                File.Move(tmpClean, resolved, overwrite: allowOverwrite);
            },
            candidateExistedBeforeDownload: false);
        Assert.Equal(destEmpty, savedClean, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(DownloadPathOwnershipMap.BuildSourceKey(resKey, "/clean_retry.csv"), DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(destEmpty));
    }

    [Fact]
    public void NonMlstFileExistence_ManagedInternalTempFile_NeverConfirmedBySizeAlone()
    {
        // P2-05: Even for isManagedInternalTempFile=true, LIST=NotFound + SIZE>=0 MUST return Unknown (never Exists!),
        // and directoryExists=true MUST return DirectoryConflict!
        Assert.Equal(RemoteFileExistence.Unknown,
            FtpTransferEngine.ResolveNonMlstFileExistence(RemoteFileExistence.NotFound, directoryExists: false, sizeResult: 256, fileExistsResult: true, isManagedInternalTempFile: true));
        Assert.Equal(RemoteFileExistence.DirectoryConflict,
            FtpTransferEngine.ResolveNonMlstFileExistence(RemoteFileExistence.NotFound, directoryExists: true, sizeResult: 256, fileExistsResult: true, isManagedInternalTempFile: true));
        Assert.Equal(RemoteFileExistence.Unknown,
            FtpTransferEngine.ResolveNonMlstFileExistence(RemoteFileExistence.Unknown, directoryExists: false, sizeResult: 256, fileExistsResult: true, isManagedInternalTempFile: true));
        Assert.Equal(RemoteFileExistence.Exists,
            FtpTransferEngine.ResolveNonMlstFileExistence(RemoteFileExistence.Exists, directoryExists: false, sizeResult: 256, fileExistsResult: true, isManagedInternalTempFile: true));
        Assert.Equal(RemoteFileExistence.NotFound,
            FtpTransferEngine.ResolveNonMlstFileExistence(RemoteFileExistence.NotFound, directoryExists: false, sizeResult: -1, fileExistsResult: false, isManagedInternalTempFile: true));
    }

    [Fact]
    public async Task SafeUploadCore_TempTypeOrSizeMutatedBeforeSwap_BlocksDirectRenameAndStagedFallback()
    {
        // P2-06:
        // Case 1: Temp file becomes Unknown (e.g. symlink) before direct rename -> 0 renames, CommitStateUnknown!
        string upRoot = Path.Combine(_tempRoot, "p206_temp_mutated");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "app.php");
        File.WriteAllText(localSrc, "HELLO_WORLD", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        int renames1 = 0;
        var ops1 = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(50L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            RenameAsync = (_, _, _) => { renames1++; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Unknown), // Temp replaced by symlink!
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(50L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var ex1 = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_p206_1", localSrc, "/app.php", 11, ops1, null, _ => { }, CancellationToken.None));
        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex1.Outcome);
        Assert.Equal(0, renames1);
        foreach (var e in UploadRecoveryJournal.LoadForResourceStrict(resKey)) UploadRecoveryJournal.RemoveStrict(e.Id);

        // Case 2: Direct rename succeeds check but is rejected by server -> before staged-old fallback, temp becomes DirectoryConflict ->
        //         MUST abort BEFORE staging main -> old (rename count stays 1, never touches main)!
        int tempChecks2 = 0;
        int renames2 = 0;
        var ops2 = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(50L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            RenameAsync = (_, _, _) =>
            {
                renames2++;
                if (renames2 == 1) throw new IOException("550 Cannot overwrite");
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) =>
            {
                tempChecks2++;
                return Task.FromResult(tempChecks2 == 1 ? RemoteFileExistence.Exists : RemoteFileExistence.DirectoryConflict);
            },
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(50L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var ex2 = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_p206_2", localSrc, "/app.php", 11, ops2, null, _ => { }, CancellationToken.None));
        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex2.Outcome);
        Assert.Equal(1, renames2); // Only the rejected direct rename; main -> old was NEVER executed!
    }

    [Fact]
    public void DownloadOwnership_DelayedStaleWalCleanupOnWarmCache_FinalizesInitializationPendingBeforeNewWalAppend()
    {
        // P2-07: Legacy v0.7.15 migration where old WAL is locked during migration -> InitializationPending=true stays on disk & in warm cache.
        // Once unlocked, calling RecordOwner WITHOUT invalidating cache MUST delete old WAL AND persist InitializationPending=false
        // (and clear MigratedLegacyWalSha256) BEFORE appending the new WAL record!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "p207_delayed_cleanup_finalize");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "srv|21|u";

        string f1 = Path.Combine(dlRoot, "f1.csv");
        string f2 = Path.Combine(dlRoot, "f2.csv");
        string oldWal = JsonSerializer.Serialize(new { Op = "S", K = f1, S = $"{resKey}|/f1.csv", C = true, P = "" }) + "\n";
        File.WriteAllText(DownloadPathOwnershipMap.WalFilePath, oldWal, new UTF8Encoding(false));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        if (OperatingSystem.IsWindows())
        {
            using (var lockStream = new FileStream(DownloadPathOwnershipMap.WalFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                // Migration loads old WAL, writes Schema 3 base (InitializationPending=true) + .gen, fails to delete locked old WAL
                var migrated = DownloadPathOwnershipMap.LoadSnapshotStrict();
                Assert.Single(migrated);
                Assert.True(File.Exists(DownloadPathOwnershipMap.WalFilePath));
                using var pendingDoc = JsonDocument.Parse(File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8));
                Assert.True(pendingDoc.RootElement.GetProperty("InitializationPending").GetBoolean());
                Assert.False(string.IsNullOrEmpty(pendingDoc.RootElement.GetProperty("MigratedLegacyWalSha256").GetString()));
            }

            // Lock released -> warm-cache RecordOwner triggers delayed cleanup + MUST finalize InitializationPending=false BEFORE appending!
            DownloadPathOwnershipMap.RecordOwner(f2, $"{resKey}|/f2.csv");

            using (var finalizedDoc = JsonDocument.Parse(File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8)))
            {
                Assert.False(finalizedDoc.RootElement.GetProperty("InitializationPending").GetBoolean());
                Assert.Equal("", finalizedDoc.RootElement.GetProperty("MigratedLegacyWalSha256").GetString());
                Assert.True(finalizedDoc.RootElement.GetProperty("RequireWalHashChain").GetBoolean());
            }

            // Cold reload succeeds with both f1 and f2!
            DownloadPathOwnershipMap.InvalidateInMemoryCache();
            var reloaded = DownloadPathOwnershipMap.LoadSnapshotStrict();
            Assert.Equal(2, reloaded.Count);
            Assert.Equal($"{resKey}|/f2.csv", DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(f2));
        }
    }

    [Fact]
    public async Task SafeUploadCore_MainAppearsBetweenApprovalAndFinalCheck_ReRunsApprovalAndBlocksUnapprovedOverwrite()
    {
        // P1-01:
        // Case 1: Pass 1 approval sees NotFound, then final CheckMainExistsAsync detects Exists!
        //         ExecuteSafeUploadCoreAsync MUST re-run ConfirmBeforeSwapWithExistenceAsync (pass 2) so overwrite prompt & backup run!
        string upRoot = Path.Combine(_tempRoot, "p101_late_main_appear");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "index.php");
        File.WriteAllText(localSrc, "HELLO_WORLD", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        int approvalCalls1 = 0;
        int renameCalls1 = 0;
        var opsReapprove = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            ConfirmBeforeSwapWithExistenceAsync = _ =>
            {
                approvalCalls1++;
                return Task.FromResult(approvalCalls1 == 1 ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists);
            },
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            RenameAsync = (_, _, _) => { renameCalls1++; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(50L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var out1 = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess_p101_1", localSrc, "/index.php", 11, opsReapprove, null, _ => { }, CancellationToken.None);
        Assert.Equal(SafeUploadOutcome.Completed, out1);
        Assert.Equal(2, approvalCalls1);
        Assert.Equal(1, renameCalls1);

        // Case 2: Pass 2 user skips on re-prompt -> 0 renames, temp cleaned, journal removed!
        int approvalCalls2 = 0;
        int renameCalls2 = 0;
        int tempDeletes2 = 0;
        var opsStillUnapproved = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            ConfirmBeforeSwapWithExistenceAsync = _ =>
            {
                approvalCalls2++;
                if (approvalCalls2 == 2) throw new UploadSkippedByUserException(false);
                return Task.FromResult(RemoteFileExistence.NotFound);
            },
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            RenameAsync = (_, _, _) => { renameCalls2++; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(50L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => { tempDeletes2++; return Task.FromResult(true); }
        };

        await Assert.ThrowsAsync<UploadSkippedByUserException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_p101_2", localSrc, "/index.php", 11, opsStillUnapproved, null, _ => { }, CancellationToken.None));
        Assert.Equal(2, approvalCalls2);
        Assert.Equal(0, renameCalls2);
        Assert.Equal(1, tempDeletes2);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public async Task SafeUploadCore_StagedFallback_SizeKindCheckMinusTwo_NeverRenamesDirectoryOrUnknown()
    {
        // P1-02: Direct rename fails (550), enters staged-old fallback.
        // Right before staging MAIN -> OLD, GetVerifiedRemoteSizeAsync returns -2 (regular file check failed)
        // and CheckMainExistsAsync recheck detects DirectoryConflict!
        // MAIN -> OLD rename MUST NOT be executed!
        string upRoot = Path.Combine(_tempRoot, "p102_size_minus2");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "data");
        File.WriteAllText(localSrc, "FILE_PAYLOAD", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        int mainCheckCalls = 0;
        int renameCalls = 0;
        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(50L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(12L),
            RenameAsync = (_, _, _) =>
            {
                renameCalls++;
                if (renameCalls == 1) throw new IOException("550 Direct overwrite not supported");
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            CheckMainExistsAsync = (_, _) =>
            {
                mainCheckCalls++;
                return Task.FromResult(mainCheckCalls < 3 ? RemoteFileExistence.Exists : RemoteFileExistence.DirectoryConflict);
            },
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-2L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(false),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_p102", localSrc, "/public_html/data", 12, ops, null, _ => { }, CancellationToken.None));

        Assert.Equal(SafeUploadOutcome.RecoveryRequired, ex.Outcome);
        Assert.Equal(1, renameCalls);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public void DownloadOwnership_Schema2WithExistingSidecarAndDeletedOldWal_EnforcesStrictUntrackedProtection()
    {
        // P1-03: v0.7.22 crash state where Schema 2 base (StrictUntrackedExistingProtection=false, MigratedLegacyWalSha256 set)
        // + .gen sidecar (1|0|0|0) exist, and old WAL was ALREADY deleted before crash!
        // v0.7.25 MUST upgrade to Schema 3 with StrictUntrackedExistingProtection=true and protect untracked existing files!
        string mapDir = DownloadPathOwnershipMap.MapDirectoryOverride!;
        Directory.CreateDirectory(mapDir);
        string dlRoot = Path.Combine(_tempRoot, "p103_s2_gen_wal_deleted");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "srv|21|u";

        string fTracked = Path.Combine(dlRoot, "tracked.csv");
        string fUntracked = Path.Combine(dlRoot, "untracked_existing.csv");
        File.WriteAllText(fTracked, "1234567890", new UTF8Encoding(false));
        File.WriteAllText(fUntracked, "UNTRACKED_KEEP_ME", new UTF8Encoding(false));

        var entries = new Dictionary<string, DownloadOwnershipEntry>(StringComparer.OrdinalIgnoreCase)
        {
            [DownloadPathOwnershipMap.NormalizeLocalKey(fTracked)] = new DownloadOwnershipEntry { SourceKey = $"{resKey}|/tracked.csv", Confirmed = true }
        };
        var s2Doc = new
        {
            SchemaVersion = 2,
            Generation = 1L,
            BaseSeq = 0L,
            EntriesSha256 = DownloadPathOwnershipMap.ComputeEntriesSha256(entries),
            MigratedLegacyWalSha256 = new string('a', 64),
            StrictUntrackedExistingProtection = false,
            Entries = entries
        };

        File.WriteAllText(DownloadPathOwnershipMap.MapFilePath, JsonSerializer.Serialize(s2Doc), new UTF8Encoding(false));
        File.WriteAllText(DownloadPathOwnershipMap.GenFilePath, "1|0|0|0\n", new UTF8Encoding(false));
        Assert.False(File.Exists(DownloadPathOwnershipMap.WalFilePath));
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var idx = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        Assert.True(idx.StrictUntrackedExistingProtection);
        Assert.True(DownloadPathOwnershipMap.IsStrictUntrackedExistingProtectionActive());

        using (var upgraded = JsonDocument.Parse(File.ReadAllText(DownloadPathOwnershipMap.MapFilePath, Encoding.UTF8)))
        {
            Assert.Equal(3, upgraded.RootElement.GetProperty("SchemaVersion").GetInt32());
            Assert.True(upgraded.RootElement.GetProperty("StrictUntrackedExistingProtection").GetBoolean());
            Assert.False(upgraded.RootElement.GetProperty("InitializationPending").GetBoolean());
        }

        string tmp = FtpTransferEngine.BuildIndependentLocalTempPath(fUntracked);
        File.WriteAllText(tmp, "REMOTE_OVERWRITE", new UTF8Encoding(false));
        bool allowOverwrite = true;
        string saved = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, fUntracked, "/untracked_existing.csv", resKey, wasTransformed: false,
            (resolved, ow) => { allowOverwrite = ow; File.Move(tmp, resolved, overwrite: ow); },
            candidateExistedBeforeDownload: true);

        Assert.False(allowOverwrite);
        Assert.NotEqual(fUntracked, saved, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("UNTRACKED_KEEP_ME", File.ReadAllText(fUntracked, Encoding.UTF8));
    }

    [Theory]
    [InlineData("dir_conflict")]
    [InlineData("unknown_type")]
    [InlineData("size_mismatch")]
    public async Task SafeUploadCore_TempMutatesAfterMainStagedToOld_RollsBackExistingMainCleanly(string mutationMode)
    {
        // P2-04: Direct rename rejected -> MAIN staged to OLD succeeds ->
        // BEFORE final TEMP -> MAIN rename, TEMP mutates to DirectoryConflict / Unknown / wrong size!
        // Final TEMP -> MAIN rename MUST NOT execute; TryRollbackOldAsync MUST restore MAIN and throw CommitStateUnknown!
        string upRoot = Path.Combine(_tempRoot, $"p204_after_stage_{mutationMode}");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "site.php");
        File.WriteAllText(localSrc, "HELLO_WORLD", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        int renameCalls = 0;
        int tempTypeCheckCalls = 0;
        int tempSizeCheckCalls = 0;
        int rollbackCalls = 0;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(50L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) =>
            {
                tempSizeCheckCalls++;
                if (mutationMode == "size_mismatch" && tempSizeCheckCalls >= 4) return Task.FromResult(999L);
                return Task.FromResult(11L);
            },
            CheckMainExistsAsync = (_, _) => Task.FromResult(renameCalls >= 2 ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) =>
            {
                tempTypeCheckCalls++;
                if (tempTypeCheckCalls >= 3)
                {
                    if (mutationMode == "dir_conflict") return Task.FromResult(RemoteFileExistence.DirectoryConflict);
                    if (mutationMode == "unknown_type") return Task.FromResult(RemoteFileExistence.Unknown);
                }
                return Task.FromResult(RemoteFileExistence.Exists);
            },
            RenameAsync = (src, dst, _) =>
            {
                renameCalls++;
                if (renameCalls == 1) throw new IOException("550 Direct overwrite rejected");
                if (renameCalls == 2) return Task.CompletedTask;
                throw new InvalidOperationException("Final TEMP -> MAIN rename MUST NOT be called after temp mutation!");
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(50L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => { rollbackCalls++; return Task.FromResult(RollbackOutcome.Restored); },
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, $"sess_p204_{mutationMode}", localSrc, "/site.php", 11, ops, null, _ => { }, CancellationToken.None));

        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex.Outcome);
        Assert.Equal(2, renameCalls);
        Assert.Equal(1, rollbackCalls);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public async Task UnknownLocalTargets_DndAndMissingLocalPathRetry_RequiresExplicitApprovalBeforeFolderExpansion()
    {
        // P2-06: Unknown local path resolves to a directory containing 2 nested files.
        string unknownDir = Path.Combine(_tempRoot, "p206_unknown_became_dir");
        Directory.CreateDirectory(Path.Combine(unknownDir, "sub"));
        File.WriteAllText(Path.Combine(unknownDir, "a.txt"), "12345", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(unknownDir, "sub", "b.txt"), "1234567890", new UTF8Encoding(false));

        var inputs = new List<(string LocalPath, string RemotePath)> { (unknownDir, "/public_html/p206_unknown_became_dir") };

        // 1) No approval callback -> deferred!
        var (appNull, errNull, defNull) = await FtpTransferEngine.ResolveAndConfirmUnknownLocalTargetsCoreAsync(
            inputs, confirmUnknownTargetsAsync: null, "k", null, "s1", CancellationToken.None);
        Assert.Empty(appNull);
        Assert.Empty(errNull);
        Assert.Single(defNull);
        Assert.Equal(TransferJobKind.MissingLocalPath, defNull[0].Job.Kind);

        // 2) User rejects -> deferred, and prompt received exact file count (2) & bytes (15)!
        ResolvedUnknownLocalTargetInfo? observedPrompt = null;
        var (appDeny, errDeny, defDeny) = await FtpTransferEngine.ResolveAndConfirmUnknownLocalTargetsCoreAsync(
            inputs,
            items => { observedPrompt = items.Single(); return Task.FromResult(false); },
            "k", null, "s1", CancellationToken.None);
        Assert.NotNull(observedPrompt);
        Assert.True(observedPrompt!.IsDirectory);
        Assert.Equal(2, observedPrompt.FileCount);
        Assert.Equal(15L, observedPrompt.TotalBytes);
        Assert.Empty(appDeny);
        Assert.Empty(errDeny);
        Assert.Single(defDeny);

        // 3) User explicitly approves -> returns EXACT 2 pre-scanned TransferJobs; adding a 3rd file during prompt MUST NOT sneak in!
        var (appOk, errOk, defOk) = await FtpTransferEngine.ResolveAndConfirmUnknownLocalTargetsCoreAsync(
            inputs,
            _ =>
            {
                // Simulate external app creating a secret file while approval dialog is open!
                File.WriteAllText(Path.Combine(unknownDir, "sneaky_added_during_prompt.txt"), "UNAPPROVED", new UTF8Encoding(false));
                return Task.FromResult(true);
            },
            "k", null, "s1", CancellationToken.None);
        Assert.Empty(defOk);
        Assert.Empty(errOk);
        Assert.Equal(2, appOk.Count);
        Assert.DoesNotContain(appOk, j => j.LocalPath.EndsWith("sneaky_added_during_prompt.txt", StringComparison.OrdinalIgnoreCase));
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
    public async Task BeforeCommitSwapCore_BackupSeesNotFoundAfterApproval_InvalidatesApprovalAndTriggersReApprovalOnNewFile()
    {
        // P1-01:
        // 1) User approves file A (approved=true, observed=Exists), then file A is deleted before backup check (backupObserved=NotFound)!
        //    EvaluateBeforeCommitSwapCoreAsync MUST invalidate individual approval AND return NotFound (NOT stale Exists!).
        // 2) Then file B appears before final CheckMainExistsAsync -> RunPreSwapApprovalAndVerifyMainAsync sees NotFound->Exists,
        //    re-runs BeforeCommitSwap, prompts the user AGAIN (since approval was invalidated!), and backs up file B!
        string upRoot = Path.Combine(_tempRoot, "p101_backup_notfound_reappear");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "report.php");
        File.WriteAllText(localSrc, "NEW_FILE_C", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");

        bool individualApproved = true; // User previously approved File A
        int promptCount = 0;
        int backupCalls = 0;
        int passIndex = 0;

        Task<RemoteFileExistence> RunIntegratedBeforeCommit(CancellationToken ct) =>
            FtpTransferEngine.EvaluateBeforeCommitSwapCoreAsync(
                _ =>
                {
                    if (passIndex == 0)
                    {
                        // Pass 1: File A was still visible during ConfirmOverwrite (using previous approval)
                        return Task.FromResult((true, RemoteFileExistence.Exists));
                    }
                    // Pass 2: File B appeared; because individualApproved was invalidated to false, user MUST be prompted!
                    Assert.False(individualApproved);
                    promptCount++;
                    individualApproved = true;
                    return Task.FromResult((true, RemoteFileExistence.Exists));
                },
                _ =>
                {
                    backupCalls++;
                    if (passIndex == 0)
                    {
                        // File A vanished before backup check!
                        passIndex = 1;
                        return Task.FromResult<RemoteFileExistence?>(RemoteFileExistence.NotFound);
                    }
                    // Pass 2: File B is backed up!
                    return Task.FromResult<RemoteFileExistence?>(RemoteFileExistence.Exists);
                },
                () => individualApproved = false,
                () => false,
                ct);

        int renameCalls = 0;
        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(50L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(10L),
            ConfirmBeforeSwapWithExistenceAsync = RunIntegratedBeforeCommit,
            // After pass 1 returns NotFound, File B has already appeared when CheckMainExistsAsync runs!
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            RenameAsync = (_, _, _) => { renameCalls++; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(50L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess_p101_backup_nf", localSrc, "/report.php", 10, ops, null, _ => { }, CancellationToken.None);

        Assert.Equal(SafeUploadOutcome.Completed, outcome);
        Assert.Equal(1, promptCount); // User WAS re-prompted for File B!
        Assert.Equal(2, backupCalls); // File B WAS backed up on pass 2!
        Assert.Equal(1, renameCalls);
    }

    [Theory]
    [InlineData(RemoteFileExistence.Exists)]
    [InlineData(RemoteFileExistence.DirectoryConflict)]
    [InlineData(RemoteFileExistence.Unknown)]
    public async Task SafeUploadCore_MainBecomesNonNotFoundAfterStagingToOld_ProtectsAllCandidatesWithoutOverwriteOrRollback(
        RemoteFileExistence unexpectedMainState)
    {
        // P1-02: Direct rename fails -> MAIN -> OLD succeeds ->
        // BEFORE final TEMP -> MAIN rename, MAIN becomes Exists (new File B) / DirectoryConflict / Unknown!
        // MUST NOT execute final TEMP -> MAIN rename, MUST NOT rollback OLD over MAIN, MUST protect all candidates in ManualReviewRequired!
        string upRoot = Path.Combine(_tempRoot, $"p102_post_stage_main_{unexpectedMainState}");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "index.php");
        File.WriteAllText(localSrc, "NEW_CONTENT", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        int renameCalls = 0;
        int rollbackCalls = 0;
        int tempDeletes = 0;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(50L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) =>
                Task.FromResult(renameCalls >= 2 ? unexpectedMainState : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            RenameAsync = (_, _, _) =>
            {
                renameCalls++;
                if (renameCalls == 1) throw new IOException("550 Direct overwrite rejected");
                if (renameCalls == 2) return Task.CompletedTask; // MAIN -> OLD succeeds
                throw new InvalidOperationException("Final TEMP -> MAIN rename MUST NOT execute when MAIN is not NotFound!");
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(50L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => { rollbackCalls++; return Task.FromResult(RollbackOutcome.Restored); },
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => { tempDeletes++; return Task.FromResult(true); }
        };

        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, $"sess_p102_{unexpectedMainState}", localSrc, "/index.php", 11, ops, null, _ => { }, CancellationToken.None));

        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex.Outcome);
        Assert.Equal(2, renameCalls); // 1: direct fail, 2: MAIN->OLD; final TEMP->MAIN NEVER ran!
        Assert.Equal(0, rollbackCalls); // NEVER force-rolled back OLD over new MAIN!
        Assert.Equal(0, tempDeletes); // TEMP preserved!
        var saved = UploadRecoveryJournal.LoadForResourceStrict(resKey);
        Assert.Single(saved);
        Assert.Equal(UploadJournalState.ManualReviewRequired, saved[0].State);
    }

    [Fact]
    public async Task UnknownLocalTargets_CancellationDuringScanThrowsWithoutPrompt_And12TargetsAllReportedToApproval()
    {
        // P2-03 & P2-04:
        // 1) Pre-canceled CancellationToken MUST throw OperationCanceledException without ever calling confirmUnknownTargetsAsync!
        string rootDir = Path.Combine(_tempRoot, "p203_p204_many_unknowns");
        Directory.CreateDirectory(rootDir);
        var inputs = new List<(string LocalPath, string RemotePath)>();
        for (int i = 1; i <= 12; i++)
        {
            string f = Path.Combine(rootDir, $"item_{i:00}.txt");
            File.WriteAllText(f, $"DATA_{i:00}", new UTF8Encoding(false));
            inputs.Add((f, $"/public_html/item_{i:00}.txt"));
        }

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool promptCalledOnCancel = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FtpTransferEngine.ResolveAndConfirmUnknownLocalTargetsCoreAsync(
                inputs,
                _ => { promptCalledOnCancel = true; return Task.FromResult(true); },
                "k", null, "s1", cts.Token));
        Assert.False(promptCalledOnCancel);

        // 2) All 12 targets (including #11 and #12!) are passed to confirmUnknownTargetsAsync without truncation!
        IReadOnlyList<ResolvedUnknownLocalTargetInfo>? receivedList = null;
        var (approvedJobs, approvedErrors, deferred) = await FtpTransferEngine.ResolveAndConfirmUnknownLocalTargetsCoreAsync(
            inputs,
            list => { receivedList = list; return Task.FromResult(true); },
            "k", null, "s1", CancellationToken.None);

        Assert.NotNull(receivedList);
        Assert.Equal(12, receivedList!.Count);
        Assert.Equal(12, approvedJobs.Count);
        Assert.Empty(approvedErrors);
        Assert.Empty(deferred);
    }

    [Fact]
    public void RecoveryExportValidation_RejectsMinusTwoRegularFileCheckFailureBeforeAndAfterDownload()
    {
        // P2-06: -2 (regular-file verification failed) MUST throw IOException both before and after download;
        // -1 (verified regular file, size unavailable) is distinguished and yields ServerSizeUnavailable_LocalSha256Only!
        Assert.Throws<IOException>(() =>
            FtpTransferEngine.ValidateExportCandidateKindBeforeDownload(-2, "/site/link.php"));
        FtpTransferEngine.ValidateExportCandidateKindBeforeDownload(-1, "/site/nosize.php");
        FtpTransferEngine.ValidateExportCandidateKindBeforeDownload(128, "/site/ok.php");

        Assert.Throws<IOException>(() =>
            FtpTransferEngine.ValidateExportCandidateAfterDownload(-2, 128, 128, DateTime.MinValue, DateTime.MinValue, "/site/link.php"));
        Assert.Throws<IOException>(() =>
            FtpTransferEngine.ValidateExportCandidateAfterDownload(128, -2, 128, DateTime.MinValue, DateTime.MinValue, "/site/link.php"));

        Assert.Equal(
            "ServerSizeUnavailable_LocalSha256Only",
            FtpTransferEngine.ValidateExportCandidateAfterDownload(-1, -1, 128, DateTime.MinValue, DateTime.MinValue, "/site/nosize.php"));
        Assert.Equal(
            "RemoteSizeVerified",
            FtpTransferEngine.ValidateExportCandidateAfterDownload(128, 128, 128, DateTime.MinValue, DateTime.MinValue, "/site/ok.php"));
    }

    [Fact]
    public void LocalBackupIntegrityCheck_DetectsDeletedMovedTruncatedOrInaccessibleBackupFile()
    {
        // P2-07: IsExistingLocalBackupFileIntact detects missing, truncated/corrupted, or empty backup paths!
        string bkDir = Path.Combine(_tempRoot, "p207_backup_intact");
        Directory.CreateDirectory(bkDir);
        string bkFile = Path.Combine(bkDir, "index.php");
        File.WriteAllText(bkFile, "1234567890", new UTF8Encoding(false));

        var validSnap = new BackupFileSnapshot(
            "/index.php", RemoteExisted: true, RemoteSize: 10, RemoteModifiedUtc: DateTime.UtcNow,
            BackupLocalPath: bkFile, RelativeBackupPath: "index.php", Sha256: new string('a', 64), RenamedForWindows: false);
        Assert.True(FtpTransferEngine.IsExistingLocalBackupFileIntact(validSnap));

        // 1) Size changed / truncated locally -> false (triggers re-backup!)
        File.WriteAllText(bkFile, "SHORT", new UTF8Encoding(false));
        Assert.False(FtpTransferEngine.IsExistingLocalBackupFileIntact(validSnap));

        // 2) Backup file deleted / moved externally -> false!
        File.Delete(bkFile);
        Assert.False(FtpTransferEngine.IsExistingLocalBackupFileIntact(validSnap));

        // 3) Empty BackupLocalPath when RemoteExisted=true -> false!
        Assert.False(FtpTransferEngine.IsExistingLocalBackupFileIntact(validSnap with { BackupLocalPath = "" }));

        // 4) RemoteExisted=false -> true (no prior backup file expected)
        Assert.True(FtpTransferEngine.IsExistingLocalBackupFileIntact(validSnap with { RemoteExisted = false, BackupLocalPath = "" }));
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

    [Fact]
    public async Task SafeUploadCore_FinalExistenceCheckNotFound_InvalidatesIndividualApprovalBeforeStagedFallback()
    {
        // P1-01: Exact review scenario:
        // 1) File A approved (individualApproved=true), backup check returns Exists.
        // 2) File A is deleted before final CheckMainExistsAsync -> CheckMainExistsAsync returns NotFound!
        //    OnMainConfirmedNotFound MUST invalidate individualApproved to false!
        // 3) Direct rename fails transiently (TEMP still exists).
        // 4) File B appears before staged-old fallback -> ConfirmBeforeSwapWithExistenceAsync runs again;
        //    because individualApproved was invalidated to false, user MUST be re-prompted for File B!
        string upRoot = Path.Combine(_tempRoot, "p101_final_notfound_invalidation");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "page.php");
        File.WriteAllText(localSrc, "NEW_FILE_C", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");

        bool individualApproved = true;
        int promptCount = 0;
        int passCount = 0;
        int renameCalls = 0;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(50L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(10L),
            OnMainConfirmedNotFound = () => individualApproved = false,
            ConfirmBeforeSwapWithExistenceAsync = _ =>
            {
                passCount++;
                if (passCount == 1)
                {
                    Assert.True(individualApproved);
                    return Task.FromResult(RemoteFileExistence.Exists);
                }
                Assert.False(individualApproved);
                promptCount++;
                individualApproved = true;
                return Task.FromResult(RemoteFileExistence.Exists);
            },
            CheckMainExistsAsync = (_, _) =>
            {
                if (passCount == 1) return Task.FromResult(RemoteFileExistence.NotFound);
                return Task.FromResult(renameCalls >= 2 ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists);
            },
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            RenameAsync = (_, _, _) =>
            {
                renameCalls++;
                if (renameCalls == 1) throw new IOException("Transient network error on direct rename");
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(80L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess_p101_v0727", localSrc, "/page.php", 10, ops, null, _ => { }, CancellationToken.None);

        Assert.Equal(SafeUploadOutcome.Completed, outcome);
        Assert.Equal(1, promptCount);
        Assert.Equal(3, renameCalls);
    }

    [Fact]
    public async Task SafeUploadCore_SizeChangesRightBeforeStaging_ReconcilesBackupAndBlocksStagingIfRebackupFails()
    {
        // P1-02:
        // Case A: File A was backed up at 100B; right before staging MAIN -> OLD, GetVerifiedRemoteSizeAsync sees 200B!
        //         EnsureBackupMatchesSizeBeforeStagingAsync MUST be invoked with 200 before MAIN -> OLD rename.
        //         If re-backup fails (throws IOException), MAIN -> OLD MUST NOT execute!
        string upRoot = Path.Combine(_tempRoot, "p102_prestage_backup_sync");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "data.bin");
        File.WriteAllText(localSrc, "NEW_PAYLOAD", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        string bkFile = Path.Combine(upRoot, "backup_100.bin");
        File.WriteAllText(bkFile, new string('A', 100), new UTF8Encoding(false));
        var snap100 = new BackupFileSnapshot("/data.bin", RemoteExisted: true, RemoteSize: 100, RemoteModifiedUtc: DateTime.UtcNow, bkFile, "data.bin", new string('a', 64), false);
        Assert.True(FtpTransferEngine.DoesBackupSnapshotMatchLiveSize(snap100, 100));
        Assert.False(FtpTransferEngine.DoesBackupSnapshotMatchLiveSize(snap100, 200));
        Assert.False(FtpTransferEngine.DoesBackupSnapshotMatchLiveSize(snap100, -1));

        long observedSizeInBackupHook = -1;
        int renameCalls1 = 0;
        var opsFailRebackup = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(100L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(200L),
            EnsureBackupMatchesSizeBeforeStagingAsync = (liveSz, _) =>
            {
                observedSizeInBackupHook = liveSz;
                throw new IOException("Simulated re-backup failure before staging");
            },
            RenameAsync = (_, _, _) =>
            {
                renameCalls1++;
                if (renameCalls1 == 1) throw new IOException("550 Direct rename rejected");
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_p102_fail", localSrc, "/data.bin", 11, opsFailRebackup, null, _ => { }, CancellationToken.None));

        Assert.Equal(200L, observedSizeInBackupHook);
        Assert.Equal(1, renameCalls1);
        foreach (var e in UploadRecoveryJournal.LoadForResourceStrict(resKey)) UploadRecoveryJournal.RemoveStrict(e.Id);

        // Case B: Re-backup succeeds and returns Exists -> staging and swap complete cleanly!
        int rebackupSucceededCalls = 0;
        int renameCalls2 = 0;
        var opsOkRebackup = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(100L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(renameCalls2 >= 2 ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(200L),
            EnsureBackupMatchesSizeBeforeStagingAsync = (liveSz, _) =>
            {
                Assert.Equal(200L, liveSz);
                rebackupSucceededCalls++;
                return Task.FromResult((RemoteFileExistence.Exists, 200L));
            },
            RenameAsync = (_, _, _) =>
            {
                renameCalls2++;
                if (renameCalls2 == 1) throw new IOException("550 Direct rename rejected");
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var outOk = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess_p102_ok", localSrc, "/data.bin", 11, opsOkRebackup, null, _ => { }, CancellationToken.None);

        Assert.Equal(SafeUploadOutcome.Completed, outOk);
        Assert.Equal(1, rebackupSucceededCalls);
        Assert.Equal(3, renameCalls2);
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
    public void OwnershipKeys_PipeCharacterInUserOrRemotePath_NeverCollides_AndAmbiguousLegacyKeyStaysProtected()
    {
        // P2-04: Exact review collision pair:
        // Account A: host=ftp.example.com, port=21, user="alice|/foo", remote="/bar.csv"
        // Account B: host=ftp.example.com, port=21, user="alice",      remote="/foo|/bar.csv"
        string resA = FtpTransferEngine.BuildResourceKey("ftp.example.com", 21, "alice|/foo");
        string resB = FtpTransferEngine.BuildResourceKey("ftp.example.com", 21, "alice");
        string srcA = DownloadPathOwnershipMap.BuildSourceKey(resA, "/bar.csv");
        string srcB = DownloadPathOwnershipMap.BuildSourceKey(resB, "/foo|/bar.csv");

        Assert.NotEqual(resA, resB);
        Assert.NotEqual(srcA, srcB);
        Assert.StartsWith("v2:", srcA);
        Assert.StartsWith("v2:", srcB);

        string siteA = FtpTransferEngine.BuildSiteKey("ftp.example.com", 21, "alice|1", EncryptionOption.Auto);
        string siteB = FtpTransferEngine.BuildSiteKey("ftp.example.com", 21, "alice", EncryptionOption.ExplicitFtps);
        Assert.NotEqual(siteA, siteB);

        string cleanRes = FtpTransferEngine.BuildResourceKey("ftp.example.com", 21, "alice");
        Assert.Equal("ftp.example.com|21|alice", cleanRes);
        Assert.Equal("ftp.example.com|21|alice|/report.csv", DownloadPathOwnershipMap.BuildSourceKey(cleanRes, "/report.csv"));

        string dlRoot = Path.Combine(_tempRoot, "p204_pipe_collision");
        Directory.CreateDirectory(dlRoot);
        string localFile = Path.Combine(dlRoot, "bar.csv");

        string tmpA = FtpTransferEngine.BuildIndependentLocalTempPath(localFile);
        File.WriteAllText(tmpA, "ACCOUNT_A!", new UTF8Encoding(false));
        string savedA = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, localFile, "/bar.csv", resA, wasTransformed: false,
            (resolved, allowOverwrite) => File.Move(tmpA, resolved, overwrite: allowOverwrite),
            candidateExistedBeforeDownload: false);
        Assert.Equal(localFile, savedA, StringComparer.OrdinalIgnoreCase);

        var jobB = new TransferJob("/foo|/bar.csv", localFile, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot);
        Assert.False(FtpTransferEngine.IsSameSizeLocalFile(jobB, skipSameSize: true, resB));

        string tmpB = FtpTransferEngine.BuildIndependentLocalTempPath(localFile);
        File.WriteAllText(tmpB, "ACCOUNT_B!", new UTF8Encoding(false));
        bool allowOverwriteB = true;
        string savedB = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, localFile, "/foo|/bar.csv", resB, wasTransformed: false,
            (resolved, ow) => { allowOverwriteB = ow; File.Move(tmpB, resolved, overwrite: ow); },
            candidateExistedBeforeDownload: true);
        Assert.False(allowOverwriteB);
        Assert.NotEqual(localFile, savedB, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("ACCOUNT_A!", File.ReadAllText(localFile, Encoding.UTF8));

        // Legacy ambiguous key already persisted on disk ("ftp.example.com|21|alice|/foo|/bar.csv" with 4 pipes):
        string legacyFile = Path.Combine(dlRoot, "legacy_ambig.csv");
        File.WriteAllText(legacyFile, "LEGACY_10B", new UTF8Encoding(false));
        const string ambiguousLegacyKey = "ftp.example.com|21|alice|/foo|/bar.csv";
        Assert.True(DownloadPathOwnershipMap.IsAmbiguousLegacySourceKey(ambiguousLegacyKey));
        Assert.False(DownloadPathOwnershipMap.IsExactTrustedOwnerMatch(ambiguousLegacyKey, ambiguousLegacyKey));
        DownloadPathOwnershipMap.RecordOwner(legacyFile, ambiguousLegacyKey);

        Assert.False(FtpTransferEngine.IsSameSizeLocalFile(
            new TransferJob("/bar.csv", legacyFile, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot), true, resA));
        Assert.False(FtpTransferEngine.IsSameSizeLocalFile(
            new TransferJob("/foo|/bar.csv", legacyFile, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot), true, resB));
    }

    [Fact]
    public void RecoveryJournal_LegacyResourceKeyWithPipeUser_MatchesNewV2KeyAndBlocksNewUploadAndPreservesLiveLegacyEntry()
    {
        // P1-01: Simulate a v0.7.26 SchemaVersion=3 recovery journal written for a pipe-containing username
        // ("alice|/foo") using the old flat ResourceKey ("ftp.example.com|21|alice|/foo") with valid EntriesSha256.
        const string host = "ftp.example.com";
        const int port = 21;
        const string pipeUser = "alice|/foo";
        string legacyResKey = FtpTransferEngine.BuildLegacyResourceKey(host, port, pipeUser);
        string v2ResKey = FtpTransferEngine.BuildResourceKey(host, port, pipeUser);
        string otherUserKey = FtpTransferEngine.BuildResourceKey(host, port, "alice");
        Assert.NotEqual(legacyResKey, v2ResKey);
        Assert.StartsWith("v2:", v2ResKey);

        var deadLegacyEntry = new UploadJournalEntry
        {
            Id = "p101-legacy-dead",
            ResourceKey = legacyResKey,
            SiteKey = $"{legacyResKey}|2",
            Host = host,
            Port = port,
            User = pipeUser,
            RemotePath = "/public_html/app.php",
            OldRemotePath = "/public_html/._ftpdx_old.ftpdxold",
            State = UploadJournalState.ManualReviewRequired,
            OwnerInstanceId = "dead-v0726-instance",
            OwnerProcessId = 999999,
            OwnerProcessStartUtcTicks = 123456,
            UpdatedAtUtc = "2026-12-08T00:00:00.0000000Z"
        };

        var liveLegacyEntry = new UploadJournalEntry
        {
            Id = "p101-legacy-live",
            ResourceKey = legacyResKey,
            SiteKey = $"{legacyResKey}|2",
            Host = host,
            Port = port,
            User = pipeUser,
            RemotePath = "/public_html/live_other.php",
            State = UploadJournalState.TempUploadPending,
            OwnerInstanceId = "other-live-v0726-instance",
            OwnerProcessId = Environment.ProcessId,
            OwnerProcessStartUtcTicks = UploadRecoveryJournal.CurrentProcessStartUtcTicks,
            UpdatedAtUtc = "2026-12-08T00:00:00.0000000Z"
        };

        // Also test an ultra-legacy entry with NO Host/Port, only old flat ResourceKey
        var hostlessLegacyEntry = new UploadJournalEntry
        {
            Id = "p101-legacy-hostless",
            ResourceKey = legacyResKey,
            RemotePath = "/public_html/hostless.php",
            State = UploadJournalState.ManualReviewRequired,
            UpdatedAtUtc = "2026-12-08T00:00:00.0000000Z"
        };

        var seedEntries = new List<UploadJournalEntry> { deadLegacyEntry, liveLegacyEntry, hostlessLegacyEntry };
        string jsonOptsText = JsonSerializer.Serialize(new UploadJournalDocument
        {
            SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
            Generation = 1,
            UpdatedAtUtc = "2026-12-08T00:00:00.0000000Z",
            EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(seedEntries),
            Entries = seedEntries
        });

        string journalDir = UploadRecoveryJournal.JournalDirectoryOverride!;
        Directory.CreateDirectory(journalDir);
        File.WriteAllText(UploadRecoveryJournal.JournalPath, jsonOptsText, new UTF8Encoding(false));

        // 1) New v0.7.29 connecting with v2ResKey MUST see all 3 legacy entries!
        var loaded = UploadRecoveryJournal.LoadForResourceStrict(v2ResKey);
        Assert.Equal(3, loaded.Count);

        // 2) Unrelated account ("alice") MUST NOT falsely match any of them!
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(otherUserKey));

        // 3) Blocking lookup & RegisterNewStrict MUST block new uploads to /public_html/app.php and /public_html/hostless.php!
        Assert.NotNull(UploadRecoveryJournal.FindBlockingEntryForResourcePath(v2ResKey, "/public_html/app.php"));
        Assert.NotNull(UploadRecoveryJournal.FindBlockingEntryForResourcePath(v2ResKey, "/public_html/hostless.php"));

        var blockedNewUpload = new UploadJournalEntry
        {
            Id = "p101-new-blocked",
            ResourceKey = v2ResKey,
            Host = host,
            Port = port,
            User = pipeUser,
            RemotePath = "/public_html/app.php",
            State = UploadJournalState.TempUploadPending
        };
        Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.RegisterNewStrict(blockedNewUpload));

        // 4) Registering a non-conflicting new upload MUST preserve the live legacy entry's original ResourceKey on disk!
        var allowedNewUpload = new UploadJournalEntry
        {
            Id = "p101-new-ok",
            ResourceKey = v2ResKey,
            Host = host,
            Port = port,
            User = pipeUser,
            RemotePath = "/public_html/unrelated.php",
            State = UploadJournalState.TempUploadPending
        };
        UploadRecoveryJournal.RegisterNewStrict(allowedNewUpload);

        // Legacy process querying with legacyResKey MUST STILL see both its own live entry AND the new v2 entry (mutual exclusion)!
        var seenByLegacy = UploadRecoveryJournal.LoadForResourceStrict(legacyResKey);
        Assert.Equal(4, seenByLegacy.Count);
        Assert.Equal(legacyResKey, seenByLegacy.Single(e => e.Id == "p101-legacy-live").ResourceKey);

        // 5) Manual resolution claim with v2ResKey MUST succeed on deadLegacyEntry!
        bool claimed = UploadRecoveryJournal.TryClaimForManualResolutionStrict(
            "p101-legacy-dead",
            "sess-manual",
            out var claimedEntry,
            out string reason,
            expectedResourceKey: v2ResKey,
            expectedUpdatedAtUtc: deadLegacyEntry.UpdatedAtUtc);
        Assert.True(claimed, reason);
        Assert.NotNull(claimedEntry);
        // P1-01 (v0.7.30): Persisted ResourceKey stays v0.7.26-compatible while internal ResolveEntryResourceKey returns canonical v2ResKey!
        Assert.Equal(legacyResKey, claimedEntry!.ResourceKey);
        Assert.Equal(v2ResKey, UploadRecoveryJournal.ResolveEntryResourceKey(claimedEntry));
        UploadRecoveryJournal.ReleaseClaimStrict("p101-legacy-dead");
        UploadRecoveryJournal.ReleaseClaimStrict("p101-new-ok");
    }

    [Fact]
    public async Task SafeUploadCore_RebackupBeforeStagingUpdatesOriginalSizeForRollback()
    {
        // P2-03: Right before staging, GetVerifiedRemoteSizeAsync observes 200B, then external update changes it to 300B,
        // and EnsureBackupMatchesSizeBeforeStagingAsync re-backs up and returns (Exists, 300L).
        // When final TEMP -> MAIN rename fails, TryRollbackOldAsync MUST receive expectedOriginalSize == 300 (NOT stale 200)!
        string upRoot = Path.Combine(_tempRoot, "p203_rebackup_size_rollback");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "site.bin");
        File.WriteAllText(localSrc, "NEW_PAYLOAD", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        int renameCalls = 0;
        long observedRollbackExpectedSize = -1;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(100L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(renameCalls >= 2 ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(200L),
            EnsureBackupMatchesSizeBeforeStagingAsync = (liveSz, _) =>
            {
                Assert.Equal(200L, liveSz);
                // Re-backup observes and backs up the newer 300B version!
                return Task.FromResult((RemoteFileExistence.Exists, 300L));
            },
            RenameAsync = (_, _, _) =>
            {
                renameCalls++;
                if (renameCalls == 1) throw new IOException("550 Direct overwrite rejected");
                if (renameCalls == 2) return Task.CompletedTask; // MAIN (300B) -> OLD succeeds
                throw new IOException("Connection dropped during final TEMP -> MAIN");
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) =>
                Task.FromResult(renameCalls == 1 ? (false, true) : (false, false)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, expectedOrigSz) =>
            {
                observedRollbackExpectedSize = expectedOrigSz;
                return Task.FromResult(expectedOrigSz == 300L ? RollbackOutcome.Restored : RollbackOutcome.Unknown);
            },
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        await Assert.ThrowsAsync<IOException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_p203_rb", localSrc, "/site.bin", 11, ops, null, _ => { }, CancellationToken.None));

        Assert.Equal(300L, observedRollbackExpectedSize);
        Assert.Equal(3, renameCalls);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Theory]
    [InlineData(RemoteFileExistence.Exists)]
    [InlineData(RemoteFileExistence.DirectoryConflict)]
    [InlineData(RemoteFileExistence.Unknown)]
    public async Task SafeUploadCore_NoOldStaging_MainReappearsBeforeFinalRename_BlocksOverwriteWithoutRollback(
        RemoteFileExistence lateMainState)
    {
        // P2-04: Direct rename fails -> fallback sees MAIN == NotFound (so stagedOldConfirmed == false) ->
        // BEFORE final TEMP -> MAIN rename, MAIN unexpectedly becomes Exists / DirectoryConflict / Unknown!
        // Final TEMP -> MAIN rename MUST NOT execute (renameCalls stays 1) and rollback MUST NOT run!
        string upRoot = Path.Combine(_tempRoot, $"p204_nostage_main_{lateMainState}");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "fresh.php");
        File.WriteAllText(localSrc, "HELLO_WORLD", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        int mainCheckCalls = 0;
        int renameCalls = 0;
        int rollbackCalls = 0;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) =>
            {
                mainCheckCalls++;
                // 1st (pre-direct): NotFound, 2nd (pre-fallback): NotFound (stagedOldConfirmed stays false),
                // 3rd (pre-final-swap): lateMainState!
                return Task.FromResult(mainCheckCalls < 3 ? RemoteFileExistence.NotFound : lateMainState);
            },
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            RenameAsync = (_, _, _) =>
            {
                renameCalls++;
                if (renameCalls == 1) throw new IOException("Transient error on direct rename");
                throw new InvalidOperationException("Final TEMP -> MAIN rename MUST NOT run when MAIN is not NotFound!");
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-1L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => { rollbackCalls++; return Task.FromResult(RollbackOutcome.Restored); },
            IsMainConfirmedPresentAsync = _ => Task.FromResult(false),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, $"sess_p204_m_{lateMainState}", localSrc, "/fresh.php", 11, ops, null, _ => { }, CancellationToken.None));

        Assert.Equal(1, renameCalls);
        Assert.Equal(0, rollbackCalls);
        if (lateMainState == RemoteFileExistence.DirectoryConflict)
        {
            Assert.Equal(SafeUploadOutcome.RecoveryRequired, ex.Outcome);
            Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
        }
        else
        {
            var saved = UploadRecoveryJournal.LoadForResourceStrict(resKey);
            Assert.Single(saved);
            Assert.Equal(UploadJournalState.ManualReviewRequired, saved[0].State);
        }
    }

    [Theory]
    [InlineData("dir_conflict")]
    [InlineData("unknown_type")]
    [InlineData("size_mismatch")]
    public async Task SafeUploadCore_NoOldStaging_TempMutatesBeforeFinalRename_BlocksFinalRenameWithoutRollback(string mutationMode)
    {
        // P2-04: Direct rename fails -> fallback sees MAIN == NotFound (stagedOldConfirmed == false) ->
        // BEFORE final TEMP -> MAIN rename, TEMP mutates to DirectoryConflict / Unknown / wrong size!
        // Final TEMP -> MAIN rename MUST NOT execute (renameCalls stays 1) and rollback MUST NOT run!
        string upRoot = Path.Combine(_tempRoot, $"p204_nostage_temp_{mutationMode}");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "fresh2.php");
        File.WriteAllText(localSrc, "HELLO_WORLD", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        int tempTypeCalls = 0;
        int tempSizeCalls = 0;
        int renameCalls = 0;
        int rollbackCalls = 0;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) =>
            {
                tempSizeCalls++;
                if (mutationMode == "size_mismatch" && tempSizeCalls >= 4) return Task.FromResult(777L);
                return Task.FromResult(11L);
            },
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.NotFound),
            CheckTempExistsAsync = (_, _) =>
            {
                tempTypeCalls++;
                if (tempTypeCalls >= 3)
                {
                    if (mutationMode == "dir_conflict") return Task.FromResult(RemoteFileExistence.DirectoryConflict);
                    if (mutationMode == "unknown_type") return Task.FromResult(RemoteFileExistence.Unknown);
                }
                return Task.FromResult(RemoteFileExistence.Exists);
            },
            RenameAsync = (_, _, _) =>
            {
                renameCalls++;
                if (renameCalls == 1) throw new IOException("Transient error on direct rename");
                throw new InvalidOperationException("Final TEMP -> MAIN rename MUST NOT run after temp mutation!");
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-1L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => { rollbackCalls++; return Task.FromResult(RollbackOutcome.Restored); },
            IsMainConfirmedPresentAsync = _ => Task.FromResult(false),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, $"sess_p204_t_{mutationMode}", localSrc, "/fresh2.php", 11, ops, null, _ => { }, CancellationToken.None));

        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex.Outcome);
        Assert.Equal(1, renameCalls);
        Assert.Equal(0, rollbackCalls);
        var saved = UploadRecoveryJournal.LoadForResourceStrict(resKey);
        Assert.Single(saved);
        Assert.Equal(UploadJournalState.CommitStateUnknown, saved[0].State);
    }

    [Fact]
    public void RecoveryJournal_BidirectionalCompatibilityWithActualV0726Logic_MutualExclusionAndRecovery()
    {
        // P1-01 (v0.7.30): Verify TRUE bidirectional compatibility using the EXACT v0.7.26 matching & hash logic
        // directly against the recovery_journal.json persisted on disk!
        static string V0726_BuildResourceKey(string host, int port, string user)
            => $"{host.Trim().ToLowerInvariant()}|{port}|{user.Trim()}";

        static string V0726_ResolveEntryResourceKey(UploadJournalEntry e)
        {
            if (!string.IsNullOrWhiteSpace(e.ResourceKey)) return e.ResourceKey;
            if (!string.IsNullOrWhiteSpace(e.Host)) return V0726_BuildResourceKey(e.Host, e.Port, e.User);
            if (!string.IsNullOrWhiteSpace(e.SiteKey))
            {
                string[] parts = e.SiteKey.Split('|');
                if (parts.Length >= 3) return $"{parts[0]}|{parts[1]}|{parts[2]}";
            }
            return e.SiteKey;
        }

        static List<UploadJournalEntry> V0726_LoadAndVerifyJournalFromDisk(string journalPath, string host, int port, string user)
        {
            string raw = File.ReadAllText(journalPath, Encoding.UTF8);
            var jsonOpts = new JsonSerializerOptions
            {
                WriteIndented = true,
                Converters = { new JsonStringEnumConverter() }
            };
            using var jdoc = JsonDocument.Parse(raw);
            var root = jdoc.RootElement;
            Assert.Equal(3, root.GetProperty("SchemaVersion").GetInt32());
            string storedSha = root.GetProperty("EntriesSha256").GetString()!;
            var entries = JsonSerializer.Deserialize<List<UploadJournalEntry>>(root.GetProperty("Entries").GetRawText(), jsonOpts)!;
            string expectedSha = UploadRecoveryJournal.ComputeEntriesSha256(entries);
            Assert.Equal(storedSha, expectedSha, StringComparer.OrdinalIgnoreCase);

            string v26Key = V0726_BuildResourceKey(host, port, user);
            return entries.Where(e => string.Equals(V0726_ResolveEntryResourceKey(e), v26Key, StringComparison.Ordinal)).ToList();
        }

        const string host = "ftp.example.com";
        const int port = 21;
        const string pipeUser = "alice|/foo";
        string v2ResKey = FtpTransferEngine.BuildResourceKey(host, port, pipeUser);
        string v26ResKey = V0726_BuildResourceKey(host, port, pipeUser);
        Assert.StartsWith("v2:", v2ResKey);
        Assert.NotEqual(v2ResKey, v26ResKey);

        // === Direction A: v0.7.30 registers an upload -> ACTUAL v0.7.26 logic reads & enforces mutual exclusion! ===
        var newVerEntry = new UploadJournalEntry
        {
            Id = "p101-v0730-active",
            ResourceKey = v2ResKey,
            SiteKey = FtpTransferEngine.BuildSiteKey(host, port, pipeUser, EncryptionOption.ExplicitFtps),
            Host = host,
            Port = port,
            User = pipeUser,
            RemotePath = "/public_html/app/index.php",
            TempRemotePath = "/public_html/app/._ftpdx_t.ftpdxtmp",
            State = UploadJournalState.TempUploadPending
        };
        UploadRecoveryJournal.RegisterNewStrict(newVerEntry);

        // Actual v0.7.26 process parses recovery_journal.json from disk and runs its exact matching logic:
        var visibleToV0726 = V0726_LoadAndVerifyJournalFromDisk(UploadRecoveryJournal.JournalPath, host, port, pipeUser);
        Assert.Single(visibleToV0726);
        Assert.Equal("p101-v0730-active", visibleToV0726[0].Id);
        Assert.Equal(v26ResKey, visibleToV0726[0].ResourceKey);

        // v0.7.26 conflict check blocks same file AND parent directory delete/rename!
        Assert.Contains(visibleToV0726, e => UploadRecoveryJournal.EntryBlocksOperation(e, "/public_html/app/index.php", false));
        Assert.Contains(visibleToV0726, e => UploadRecoveryJournal.EntryBlocksOperation(e, "/public_html/app", true));

        // Unrelated user ("alice") in v0.7.26 MUST NOT see this entry!
        var visibleToOtherUserInV0726 = V0726_LoadAndVerifyJournalFromDisk(UploadRecoveryJournal.JournalPath, host, port, "alice");
        Assert.Empty(visibleToOtherUserInV0726);

        // After UpsertStrict by v0.7.30, persisted ResourceKey MUST remain v0.7.26-compatible!
        newVerEntry.State = UploadJournalState.ManualReviewRequired;
        UploadRecoveryJournal.UpsertStrict(newVerEntry);
        var visibleAfterUpsert = V0726_LoadAndVerifyJournalFromDisk(UploadRecoveryJournal.JournalPath, host, port, pipeUser);
        Assert.Single(visibleAfterUpsert);
        Assert.Equal(UploadJournalState.ManualReviewRequired, visibleAfterUpsert[0].State);
        UploadRecoveryJournal.ReleaseClaimStrict(newVerEntry.Id);

        // === Direction B: Host-less entry passed with v2ResKey populates Host/Port/User and still persists v0.7.26-compatible key ===
        var hostlessV2Entry = new UploadJournalEntry
        {
            Id = "p101-v0730-from-v2-only",
            ResourceKey = v2ResKey,
            RemotePath = "/public_html/other.php",
            State = UploadJournalState.ManualReviewRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(hostlessV2Entry);
        var visibleBothToV0726 = V0726_LoadAndVerifyJournalFromDisk(UploadRecoveryJournal.JournalPath, host, port, pipeUser);
        Assert.Equal(2, visibleBothToV0726.Count);
        var decoded = visibleBothToV0726.Single(e => e.Id == "p101-v0730-from-v2-only");
        Assert.Equal(host, decoded.Host);
        Assert.Equal(port, decoded.Port);
        Assert.Equal(pipeUser, decoded.User);
        Assert.Equal(v26ResKey, decoded.ResourceKey);
        Assert.Equal(v2ResKey, UploadRecoveryJournal.ResolveEntryResourceKey(decoded));
        UploadRecoveryJournal.ReleaseClaimStrict(hostlessV2Entry.Id);

        // === Direction C: Two distinct structured accounts with colliding legacy keys DO NOT collide in v0.7.30! ===
        string keyHostPipe = FtpTransferEngine.BuildResourceKey("a|21|b", 21, "c");
        string keyUserPipe = FtpTransferEngine.BuildResourceKey("a", 21, "b|21|c");
        Assert.NotEqual(keyHostPipe, keyUserPipe);
        Assert.Equal(FtpTransferEngine.BuildLegacyResourceKey("a|21|b", 21, "c"), FtpTransferEngine.BuildLegacyResourceKey("a", 21, "b|21|c"));

        var entryHostPipe = new UploadJournalEntry
        {
            Id = "p101-host-pipe",
            ResourceKey = keyHostPipe,
            Host = "a|21|b",
            Port = 21,
            User = "c",
            RemotePath = "/shared.php",
            State = UploadJournalState.ManualReviewRequired
        };
        var entryUserPipe = new UploadJournalEntry
        {
            Id = "p101-user-pipe",
            ResourceKey = keyUserPipe,
            Host = "a",
            Port = 21,
            User = "b|21|c",
            RemotePath = "/shared.php",
            State = UploadJournalState.ManualReviewRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entryHostPipe);
        UploadRecoveryJournal.RegisterNewStrict(entryUserPipe); // MUST NOT falsely conflict in v0.7.30!

        Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(keyHostPipe));
        Assert.Equal("p101-host-pipe", UploadRecoveryJournal.LoadForResourceStrict(keyHostPipe)[0].Id);
        Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(keyUserPipe));
        Assert.Equal("p101-user-pipe", UploadRecoveryJournal.LoadForResourceStrict(keyUserPipe)[0].Id);

        UploadRecoveryJournal.ReleaseClaimStrict(entryHostPipe.Id);
        UploadRecoveryJournal.ReleaseClaimStrict(entryUserPipe.Id);
    }

    [Fact]
    public void DownloadOwnership_MultipleAlternativePathsExternalFiles_InvalidatesAllStaleConfirmedOwnershipAndProtectsAcrossRestarts()
    {
        // P1-02 (v0.7.30):
        // 1) Remote file /report.csv previously had 3 confirmed local destinations:
        //    report.csv, report_<hash>.csv, and report_<hash>_2.csv.
        // 2) All 3 files are deleted before transfer (candidateExistedBeforeDownload = false).
        // 3) During transfer, an external app creates NEW external files at ALL 3 paths!
        // 4) CommitDownloadedFileAtomically redirects to report_<hash>_3.csv AND MUST persist
        //    ExternalFileOwnerSentinel (Confirmed=false) on ALL 3 conflicted paths (not just report.csv!).
        // 5) After deleting report_<hash>_3.csv and restarting (cold reload), ALL 3 external files MUST remain
        //    protected from both overwrite AND same-size skip across multiple subsequent downloads!
        string dlRoot = Path.Combine(_tempRoot, "p102_multi_alt_ext");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|u";
        string sourceKey = DownloadPathOwnershipMap.BuildSourceKey(resKey, "/report.csv");

        string path0 = Path.Combine(dlRoot, "report.csv");
        // Seed confirmed ownership at path0, then determine exact deterministic alt paths path1 and path2 via real production CommitDownloadedFileAtomically!
        string tmpSeed0 = FtpTransferEngine.BuildIndependentLocalTempPath(path0);
        File.WriteAllText(tmpSeed0, "FTP_V0", new UTF8Encoding(false));
        string saved0 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, path0, "/report.csv", resKey, false,
            (r, ow) => File.Move(tmpSeed0, r, overwrite: ow),
            candidateExistedBeforeDownload: false);
        Assert.Equal(path0, saved0, StringComparer.OrdinalIgnoreCase);

        // Force alt1 (report_<hash>.csv) to be created & confirmed
        string tmpSeed1 = FtpTransferEngine.BuildIndependentLocalTempPath(path0);
        File.WriteAllText(tmpSeed1, "FTP_V1", new UTF8Encoding(false));
        string path1 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, path0, "/report.csv", resKey, false,
            (r, ow) => File.Move(tmpSeed1, r, overwrite: ow),
            candidateExistedBeforeDownload: false);
        Assert.NotEqual(path0, path1, StringComparer.OrdinalIgnoreCase);

        // Force alt2 (report_<hash>_2.csv) to be created & confirmed
        string tmpSeed2 = FtpTransferEngine.BuildIndependentLocalTempPath(path0);
        File.WriteAllText(tmpSeed2, "FTP_V2", new UTF8Encoding(false));
        string path2 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, path0, "/report.csv", resKey, false,
            (r, ow) => File.Move(tmpSeed2, r, overwrite: ow),
            candidateExistedBeforeDownload: false);
        Assert.NotEqual(path0, path2, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(path1, path2, StringComparer.OrdinalIgnoreCase);

        // Re-seed all 3 as Confirmed=true for /report.csv (simulating 3 past confirmed destinations in ownership map)
        DownloadPathOwnershipMap.RecordOwner(path0, sourceKey);
        DownloadPathOwnershipMap.RecordOwner(path1, sourceKey);
        DownloadPathOwnershipMap.RecordOwner(path2, sourceKey);

        // Delete all 3 before transfer starts -> candidateExistedBeforeDownload = false
        File.Delete(path0);
        File.Delete(path1);
        File.Delete(path2);
        Assert.False(File.Exists(path0));
        Assert.False(File.Exists(path1));
        Assert.False(File.Exists(path2));

        // During transfer, external app creates important files at ALL 3 paths!
        File.WriteAllText(path0, "EXT_DATA_0", new UTF8Encoding(false)); // 10 bytes
        File.WriteAllText(path1, "EXT_DATA_1", new UTF8Encoding(false)); // 10 bytes
        File.WriteAllText(path2, "EXT_DATA_2", new UTF8Encoding(false)); // 10 bytes

        string tmpRun = FtpTransferEngine.BuildIndependentLocalTempPath(path0);
        File.WriteAllText(tmpRun, "FTP_FRESH!", new UTF8Encoding(false)); // 10 bytes
        bool owRun = true;
        string path3 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, path0, "/report.csv", resKey, false,
            (r, ow) => { owRun = ow; File.Move(tmpRun, r, overwrite: ow); },
            candidateExistedBeforeDownload: false);

        Assert.False(owRun);
        Assert.NotEqual(path0, path3, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(path1, path3, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(path2, path3, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("EXT_DATA_0", File.ReadAllText(path0, Encoding.UTF8));
        Assert.Equal("EXT_DATA_1", File.ReadAllText(path1, Encoding.UTF8));
        Assert.Equal("EXT_DATA_2", File.ReadAllText(path2, Encoding.UTF8));
        Assert.Equal("FTP_FRESH!", File.ReadAllText(path3, Encoding.UTF8));

        // Delete path3 AND simulate cold restart (InvalidateInMemoryCache)
        File.Delete(path3);
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        // ALL 3 external paths MUST be persisted as ExternalFileOwnerSentinel (Confirmed=false)!
        foreach (string extPath in new[] { path0, path1, path2 })
        {
            var e = DownloadPathOwnershipMap.TryGetEntryStrict(extPath);
            Assert.NotNull(e);
            Assert.False(e!.Confirmed);
            Assert.Equal(DownloadPathOwnershipMap.ExternalFileOwnerSentinel, e.SourceKey);
            Assert.Null(DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(extPath));

            // Same-size skip MUST return false for every single protected external file!
            var sameSzJob = new TransferJob("/report.csv", extPath, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot);
            Assert.False(FtpTransferEngine.IsSameSizeLocalFile(sameSzJob, skipSameSize: true, resKey));
        }

        // Next download (transfer #2 after restart, even with candidateExistedBeforeDownload: true):
        // MUST NOT overwrite ANY of path0, path1, path2 -> cleanly saves to path3!
        string tmpNext1 = FtpTransferEngine.BuildIndependentLocalTempPath(path0);
        File.WriteAllText(tmpNext1, "FTP_NEXT_1", new UTF8Encoding(false));
        bool owNext1 = true;
        string savedNext1 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, path0, "/report.csv", resKey, false,
            (r, ow) => { owNext1 = ow; File.Move(tmpNext1, r, overwrite: ow); },
            candidateExistedBeforeDownload: true);

        Assert.False(owNext1);
        Assert.Equal(path3, savedNext1, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("EXT_DATA_0", File.ReadAllText(path0, Encoding.UTF8));
        Assert.Equal("EXT_DATA_1", File.ReadAllText(path1, Encoding.UTF8));
        Assert.Equal("EXT_DATA_2", File.ReadAllText(path2, Encoding.UTF8));

        // Transfer #3 after deleting path3 again + second restart: ALL 3 external files STILL protected!
        File.Delete(path3);
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        string tmpNext2 = FtpTransferEngine.BuildIndependentLocalTempPath(path0);
        File.WriteAllText(tmpNext2, "FTP_NEXT_2", new UTF8Encoding(false));
        string savedNext2 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, path0, "/report.csv", resKey, false,
            (r, ow) => { Assert.False(ow); File.Move(tmpNext2, r, overwrite: ow); },
            candidateExistedBeforeDownload: true);

        Assert.Equal(path3, savedNext2, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("EXT_DATA_0", File.ReadAllText(path0, Encoding.UTF8));
        Assert.Equal("EXT_DATA_1", File.ReadAllText(path1, Encoding.UTF8));
        Assert.Equal("EXT_DATA_2", File.ReadAllText(path2, Encoding.UTF8));
    }

    [Fact]
    public void DownloadOwnership_ExternalConflictProtection_NeverInvalidatesOtherRemoteOwnersOrOtherDirectoryConfirmedFiles()
    {
        // P1-02 (v0.7.30) preservation check:
        // 1) /siteA/report.csv legitimately owns dlRoot\report.csv (Confirmed=true).
        // 2) /siteB/report.csv downloads to candidate dlRoot\report.csv with candidateExistedBeforeDownload=false
        //    (e.g., concurrent download where SiteA finished first!) -> SiteB redirects to an alt name,
        //    and SiteA's confirmed ownership on dlRoot\report.csv MUST remain intact (NOT overwritten with sentinel!).
        // 3) Meanwhile, /siteB/report.csv ALSO has a confirmed file in a DIFFERENT subdir (otherDir\report.csv) ->
        //    an external file conflict in dlRoot MUST NOT invalidate otherDir\report.csv!
        // 4) And if /siteB/report.csv had TWO stale confirmed alt paths in dlRoot (alt1 and alt2) that were deleted before
        //    transfer and external files appeared at BOTH while scan picked alt1 as candidateLocalPath (candidateExistedBeforeDownload=false),
        //    BOTH alt1 and alt2 are protected without touching SiteA or otherDir!
        string dlRoot = Path.Combine(_tempRoot, "p102_preserve_legit");
        string otherDir = Path.Combine(_tempRoot, "p102_other_subdir");
        Directory.CreateDirectory(dlRoot);
        Directory.CreateDirectory(otherDir);
        const string resKey = "ftp.example.com|21|u";

        string sharedBase = Path.Combine(dlRoot, "report.csv");
        string otherSubFile = Path.Combine(otherDir, "report.csv");

        // SiteA commits sharedBase legitimately
        string tmpA = FtpTransferEngine.BuildIndependentLocalTempPath(sharedBase);
        File.WriteAllText(tmpA, "SITE_A_DATA", new UTF8Encoding(false));
        DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, sharedBase, "/siteA/report.csv", resKey, false,
            (r, ow) => File.Move(tmpA, r, overwrite: ow),
            candidateExistedBeforeDownload: false);
        string srcA = DownloadPathOwnershipMap.BuildSourceKey(resKey, "/siteA/report.csv");
        Assert.Equal(srcA, DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(sharedBase));

        // SiteB commits a confirmed copy in otherDir\report.csv
        string tmpOther = FtpTransferEngine.BuildIndependentLocalTempPath(otherSubFile);
        File.WriteAllText(tmpOther, "SITE_B_OTHERDIR", new UTF8Encoding(false));
        DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            otherDir, otherSubFile, "/siteB/report.csv", resKey, false,
            (r, ow) => File.Move(tmpOther, r, overwrite: ow),
            candidateExistedBeforeDownload: false);
        string srcB = DownloadPathOwnershipMap.BuildSourceKey(resKey, "/siteB/report.csv");
        Assert.Equal(srcB, DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(otherSubFile));

        // SiteB downloads to dlRoot\report.csv with candidateExistedBeforeDownload=false (simulating SiteA finishing concurrently)
        string tmpB1 = FtpTransferEngine.BuildIndependentLocalTempPath(sharedBase);
        File.WriteAllText(tmpB1, "SITE_B_ALT1", new UTF8Encoding(false));
        string altB1 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, sharedBase, "/siteB/report.csv", resKey, false,
            (r, ow) => { Assert.False(ow); File.Move(tmpB1, r, overwrite: ow); },
            candidateExistedBeforeDownload: false);
        Assert.NotEqual(sharedBase, altB1, StringComparer.OrdinalIgnoreCase);

        // CRITICAL: SiteA's confirmed ownership on sharedBase MUST STILL BE INTACT!
        Assert.Equal(srcA, DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(sharedBase));
        Assert.Equal("SITE_A_DATA", File.ReadAllText(sharedBase, Encoding.UTF8));

        // Now give SiteB a second confirmed alt path (altB2) in dlRoot as well
        string altB2 = Path.Combine(dlRoot, Path.GetFileNameWithoutExtension(altB1) + "_2.csv");
        DownloadPathOwnershipMap.RecordOwner(altB2, srcB);

        // Delete both altB1 and altB2 before next transfer; during transfer, external files appear at BOTH altB1 and altB2!
        File.Delete(altB1);
        File.WriteAllText(altB1, "EXT_AT_ALTB1", new UTF8Encoding(false));
        File.WriteAllText(altB2, "EXT_AT_ALTB2", new UTF8Encoding(false));

        // Scan picked altB1 as candidateLocalPath (absent at start -> candidateExistedBeforeDownload=false)
        string tmpB2 = FtpTransferEngine.BuildIndependentLocalTempPath(altB1);
        File.WriteAllText(tmpB2, "SITE_B_NEW", new UTF8Encoding(false));
        string altB3 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, altB1, "/siteB/report.csv", resKey, wasTransformed: true,
            (r, ow) => { Assert.False(ow); File.Move(tmpB2, r, overwrite: ow); },
            candidateExistedBeforeDownload: false);

        Assert.NotEqual(altB1, altB3, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(altB2, altB3, StringComparer.OrdinalIgnoreCase);

        // Cold reload from disk
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        // BOTH altB1 and altB2 MUST be protected with ExternalFileOwnerSentinel!
        Assert.Equal(DownloadPathOwnershipMap.ExternalFileOwnerSentinel, DownloadPathOwnershipMap.TryGetEntryStrict(altB1)!.SourceKey);
        Assert.False(DownloadPathOwnershipMap.TryGetEntryStrict(altB1)!.Confirmed);
        Assert.Equal(DownloadPathOwnershipMap.ExternalFileOwnerSentinel, DownloadPathOwnershipMap.TryGetEntryStrict(altB2)!.SourceKey);
        Assert.False(DownloadPathOwnershipMap.TryGetEntryStrict(altB2)!.Confirmed);

        // SiteA's ownership on sharedBase AND SiteB's ownership in otherDir MUST BOTH remain Confirmed=true!
        Assert.Equal(srcA, DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(sharedBase));
        Assert.Equal(srcB, DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(otherSubFile));
    }

    [Fact]
    public void DownloadOwnership_PreexistingConfirmedAlternativePath_PreservesOwnershipAndReusesWithoutInvalidation()
    {
        // P2-01 (v0.7.31):
        // Remote /report.csv has 3 past confirmed destinations: path0 (report.csv), path1 (report_<hash>.csv), path2 (report_<hash>_2.csv).
        // Before transfer starts:
        // - path0 was deleted (absent at start)
        // - path1 STILL EXISTS on disk (legitimate confirmed FTPDX file!)
        // - path2 was deleted (absent at start)
        // During transfer, an external app creates new external files at path0 AND path2!
        // With per-path start existence (CaptureInitialPreexistingLocalPathsPerJob):
        // - path0 & path2 MUST be protected with ExternalFileOwnerSentinel (Confirmed=false)
        // - path1 MUST be cleanly reused (allowOverwrite=true), keep Confirmed=true ownership after restart, and allow same-size skip!
        string dlRoot = Path.Combine(_tempRoot, "p201_preexisting_alt_preserve");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|u";
        string sourceKey = DownloadPathOwnershipMap.BuildSourceKey(resKey, "/report.csv");

        string path0 = Path.Combine(dlRoot, "report.csv");
        string tmp0 = FtpTransferEngine.BuildIndependentLocalTempPath(path0);
        File.WriteAllText(tmp0, "FTP_V0", new UTF8Encoding(false));
        DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, path0, "/report.csv", resKey, false,
            (r, ow) => File.Move(tmp0, r, overwrite: ow),
            candidateExistedBeforeDownload: false);

        string tmp1 = FtpTransferEngine.BuildIndependentLocalTempPath(path0);
        File.WriteAllText(tmp1, "FTP_V1", new UTF8Encoding(false));
        string path1 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, path0, "/report.csv", resKey, false,
            (r, ow) => File.Move(tmp1, r, overwrite: ow),
            candidateExistedBeforeDownload: false);

        string tmp2 = FtpTransferEngine.BuildIndependentLocalTempPath(path0);
        File.WriteAllText(tmp2, "FTP_V2", new UTF8Encoding(false));
        string path2 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, path0, "/report.csv", resKey, false,
            (r, ow) => File.Move(tmp2, r, overwrite: ow),
            candidateExistedBeforeDownload: false);

        // Seed all 3 as Confirmed=true for /report.csv
        DownloadPathOwnershipMap.RecordOwner(path0, sourceKey);
        DownloadPathOwnershipMap.RecordOwner(path1, sourceKey);
        DownloadPathOwnershipMap.RecordOwner(path2, sourceKey);

        // Before transfer starts: delete path0 and path2, keep legitimate confirmed path1 on disk!
        File.Delete(path0);
        File.Delete(path2);
        Assert.False(File.Exists(path0));
        Assert.True(File.Exists(path1));
        Assert.False(File.Exists(path2));

        var batchJobs = new List<TransferJob>
        {
            new("/report.csv", path0, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot)
        };
        var idxAtStart = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        var preexistingPerJob = FtpTransferEngine.CaptureInitialPreexistingLocalPathsPerJob(batchJobs, resKey, idxAtStart);
        var preexistingSet = preexistingPerJob[0]!;

        Assert.Contains(DownloadPathOwnershipMap.NormalizeLocalKey(path1), preexistingSet);
        Assert.DoesNotContain(DownloadPathOwnershipMap.NormalizeLocalKey(path0), preexistingSet);
        Assert.DoesNotContain(DownloadPathOwnershipMap.NormalizeLocalKey(path2), preexistingSet);

        // During transfer, external app creates NEW external files at path0 and path2!
        File.WriteAllText(path0, "EXT_PATH_0", new UTF8Encoding(false)); // 10 bytes
        File.WriteAllText(path2, "EXT_PATH_2", new UTF8Encoding(false)); // 10 bytes

        string tmpDl = FtpTransferEngine.BuildIndependentLocalTempPath(path0);
        File.WriteAllText(tmpDl, "FTP_FRESH!", new UTF8Encoding(false)); // 10 bytes
        bool observedOverwrite = false;
        string savedPath = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot,
            path0,
            "/report.csv",
            resKey,
            wasTransformed: false,
            (r, ow) =>
            {
                observedOverwrite = ow;
                File.Move(tmpDl, r, overwrite: ow);
            },
            candidateExistedBeforeDownload: false,
            preexistingLocalPathsAtStart: preexistingSet);

        // path1 (preexisting confirmed file) MUST be cleanly reused with allowOverwrite=true!
        Assert.Equal(path1, savedPath, StringComparer.OrdinalIgnoreCase);
        Assert.True(observedOverwrite);
        Assert.Equal("FTP_FRESH!", File.ReadAllText(path1, Encoding.UTF8));
        Assert.Equal("EXT_PATH_0", File.ReadAllText(path0, Encoding.UTF8));
        Assert.Equal("EXT_PATH_2", File.ReadAllText(path2, Encoding.UTF8));

        // Simulate app restart (cold reload from disk)
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        // path1 MUST STILL be Confirmed=true owned by /report.csv -> same-size skip WORKS!
        Assert.Equal(sourceKey, DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(path1));
        Assert.True(FtpTransferEngine.IsSameSizeLocalFile(
            new TransferJob("/report.csv", path1, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot),
            skipSameSize: true,
            resKey));

        // path0 and path2 MUST be protected as ExternalFileOwnerSentinel (Confirmed=false) -> NO same-size skip!
        foreach (string extP in new[] { path0, path2 })
        {
            var entry = DownloadPathOwnershipMap.TryGetEntryStrict(extP);
            Assert.NotNull(entry);
            Assert.False(entry!.Confirmed);
            Assert.Equal(DownloadPathOwnershipMap.ExternalFileOwnerSentinel, entry.SourceKey);
            Assert.False(FtpTransferEngine.IsSameSizeLocalFile(
                new TransferJob("/report.csv", extP, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot),
                skipSameSize: true,
                resKey));
        }
    }

    [Fact]
    public void BackupDestination_DistinctRemoteFoldersWithCaseOrSanitizeCollision_NeverMergeIntoSameLocalFolder()
    {
        // P2-02 (v0.7.31):
        // 1) Case-only folder collision: /App/config.php vs /app/index.php & /app/sub/db.php
        // 2) Sanitize-hash folder collision: /data:a/config.php (data_a_4abbbad1) vs /data_a_4abbbad1/index.php & nested subdirs
        string filesDir = Path.Combine(_tempRoot, "p202_backup_files");
        Directory.CreateDirectory(filesDir);
        var dirMapper = new RemoteDirectoryLocalPathMapper(filesDir);
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Case 1: /App vs /app
        string bkApp = FtpTransferEngine.BuildUniqueBackupDestinationPath(
            filesDir, "/App/config.php", dirMapper, usedPaths, null, out bool renApp);
        string bkLower = FtpTransferEngine.BuildUniqueBackupDestinationPath(
            filesDir, "/app/index.php", dirMapper, usedPaths, null, out bool renLower);
        string bkLowerSub = FtpTransferEngine.BuildUniqueBackupDestinationPath(
            filesDir, "/app/sub/db.php", dirMapper, usedPaths, null, out _);
        string bkLowerRebackup = FtpTransferEngine.BuildUniqueBackupDestinationPath(
            filesDir, "/app/index.php", dirMapper, usedPaths, null, out _, fileSuffixTag: ".before_overwrite_120000_001");

        string dirApp = Path.GetDirectoryName(bkApp)!;
        string dirLower = Path.GetDirectoryName(bkLower)!;
        string dirLowerSubParent = Path.GetDirectoryName(Path.GetDirectoryName(bkLowerSub)!)!;
        string dirLowerRebackup = Path.GetDirectoryName(bkLowerRebackup)!;

        Assert.False(renApp);
        Assert.True(renLower);
        Assert.NotEqual(dirApp, dirLower, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(dirLower, dirLowerSubParent, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(dirLower, dirLowerRebackup, StringComparer.OrdinalIgnoreCase);

        // Case 2: /data:a (sanitizes to data_a_4abbbad1) vs literal /data_a_4abbbad1
        string bkColon = FtpTransferEngine.BuildUniqueBackupDestinationPath(
            filesDir, "/data:a/config.php", dirMapper, usedPaths, null, out bool renColon);
        string bkLiteral = FtpTransferEngine.BuildUniqueBackupDestinationPath(
            filesDir, "/data_a_4abbbad1/index.php", dirMapper, usedPaths, null, out bool renLiteral);
        string bkColonNested = FtpTransferEngine.BuildUniqueBackupDestinationPath(
            filesDir, "/data:a/nested/a.txt", dirMapper, usedPaths, null, out _);
        string bkLiteralNested = FtpTransferEngine.BuildUniqueBackupDestinationPath(
            filesDir, "/data_a_4abbbad1/nested/b.txt", dirMapper, usedPaths, null, out _);

        string dirColon = Path.GetDirectoryName(bkColon)!;
        string dirLiteral = Path.GetDirectoryName(bkLiteral)!;
        Assert.True(renColon);
        Assert.True(renLiteral);
        Assert.NotEqual(dirColon, dirLiteral, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(dirColon, Path.GetDirectoryName(Path.GetDirectoryName(bkColonNested)!)!, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(dirLiteral, Path.GetDirectoryName(Path.GetDirectoryName(bkLiteralNested)!)!, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(Path.GetDirectoryName(bkColonNested)!, Path.GetDirectoryName(bkLiteralNested)!, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void DownloadCollision_DistinctRemoteFoldersWithCaseOrSanitizeCollision_StaySeparatedInSameBatchAndAcrossRestarts()
    {
        // P2-02 (v0.7.31):
        // Part 1: Same-batch download collision resolution (both /App vs /app AND /data:a vs /data_a_4abbbad1)
        string batchRoot = Path.Combine(_tempRoot, "p202_dl_batch");
        Directory.CreateDirectory(batchRoot);
        const string resKey = "ftp.example.com|21|u";

        var rawBatchJobs = new List<TransferJob>
        {
            new("/App/config.php", FtpTransferEngine.BuildSafeLocalPath(batchRoot, "/App/config.php"), 10, false, TransferJobKind.FileTransfer, batchRoot),
            new("/app/index.php", FtpTransferEngine.BuildSafeLocalPath(batchRoot, "/app/index.php"), 10, false, TransferJobKind.FileTransfer, batchRoot),
            new("/app/sub/child.php", FtpTransferEngine.BuildSafeLocalPath(batchRoot, "/app/sub/child.php"), 10, false, TransferJobKind.FileTransfer, batchRoot),
            new("/data:a/config.php", FtpTransferEngine.BuildSafeLocalPath(batchRoot, "/data:a/config.php"), 10, false, TransferJobKind.FileTransfer, batchRoot),
            new("/data_a_4abbbad1/index.php", FtpTransferEngine.BuildSafeLocalPath(batchRoot, "/data_a_4abbbad1/index.php"), 10, false, TransferJobKind.FileTransfer, batchRoot),
            new("/data_a_4abbbad1/nested/more.php", FtpTransferEngine.BuildSafeLocalPath(batchRoot, "/data_a_4abbbad1/nested/more.php"), 10, false, TransferJobKind.FileTransfer, batchRoot)
        };

        var resolvedBatch = FtpTransferEngine.DeduplicateAndResolveDownloadCollisions(
            rawBatchJobs, null, resKey, DownloadPathOwnershipMap.LoadSnapshotIndexStrict());
        Assert.Equal(6, resolvedBatch.Count);

        string batchDirApp = Path.GetDirectoryName(resolvedBatch[0].LocalPath)!;
        string batchDirLower = Path.GetDirectoryName(resolvedBatch[1].LocalPath)!;
        string batchDirLowerChildParent = Path.GetDirectoryName(Path.GetDirectoryName(resolvedBatch[2].LocalPath)!)!;
        Assert.NotEqual(batchDirApp, batchDirLower, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(batchDirLower, batchDirLowerChildParent, StringComparer.OrdinalIgnoreCase);

        string batchDirColon = Path.GetDirectoryName(resolvedBatch[3].LocalPath)!;
        string batchDirLiteral = Path.GetDirectoryName(resolvedBatch[4].LocalPath)!;
        string batchDirLiteralNestedParent = Path.GetDirectoryName(Path.GetDirectoryName(resolvedBatch[5].LocalPath)!)!;
        Assert.NotEqual(batchDirColon, batchDirLiteral, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(batchDirLiteral, batchDirLiteralNestedParent, StringComparer.OrdinalIgnoreCase);

        // Part 2: Cross-session & post-restart separation (/data:a vs /data_a_4abbbad1, and /App vs /app)
        string sessionRoot = Path.Combine(_tempRoot, "p202_dl_cross_session");
        Directory.CreateDirectory(sessionRoot);

        // Session 1: Download /data:a/config.php and /App/config.php
        string candColon = FtpTransferEngine.BuildSafeLocalPath(sessionRoot, "/data:a/config.php", out bool tColon);
        Directory.CreateDirectory(Path.GetDirectoryName(candColon)!);
        string tmpColon = FtpTransferEngine.BuildIndependentLocalTempPath(candColon);
        File.WriteAllText(tmpColon, "COLON_CFG", new UTF8Encoding(false));
        string savedColon = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            sessionRoot, candColon, "/data:a/config.php", resKey, tColon,
            (r, ow) => { Directory.CreateDirectory(Path.GetDirectoryName(r)!); File.Move(tmpColon, r, overwrite: ow); },
            candidateExistedBeforeDownload: false);

        string candApp = FtpTransferEngine.BuildSafeLocalPath(sessionRoot, "/App/config.php", out bool tApp);
        Directory.CreateDirectory(Path.GetDirectoryName(candApp)!);
        string tmpApp = FtpTransferEngine.BuildIndependentLocalTempPath(candApp);
        File.WriteAllText(tmpApp, "UPPER_APP", new UTF8Encoding(false));
        string savedApp = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            sessionRoot, candApp, "/App/config.php", resKey, tApp,
            (r, ow) => { Directory.CreateDirectory(Path.GetDirectoryName(r)!); File.Move(tmpApp, r, overwrite: ow); },
            candidateExistedBeforeDownload: false);

        // Simulate app restart (cold reload from disk)
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        // Session 2: Download /data_a_4abbbad1/index.php and /app/index.php
        string candLiteral = FtpTransferEngine.BuildSafeLocalPath(sessionRoot, "/data_a_4abbbad1/index.php", out bool tLiteral);
        string tmpLiteral = FtpTransferEngine.BuildIndependentLocalTempPath(candLiteral);
        File.WriteAllText(tmpLiteral, "LITERAL_IDX", new UTF8Encoding(false));
        string savedLiteral = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            sessionRoot, candLiteral, "/data_a_4abbbad1/index.php", resKey, tLiteral,
            (r, ow) => { Directory.CreateDirectory(Path.GetDirectoryName(r)!); File.Move(tmpLiteral, r, overwrite: ow); },
            candidateExistedBeforeDownload: false);

        string candLower = FtpTransferEngine.BuildSafeLocalPath(sessionRoot, "/app/index.php", out bool tLower);
        string tmpLower = FtpTransferEngine.BuildIndependentLocalTempPath(candLower);
        File.WriteAllText(tmpLower, "LOWER_IDX", new UTF8Encoding(false));
        string savedLower = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            sessionRoot, candLower, "/app/index.php", resKey, tLower,
            (r, ow) => { Directory.CreateDirectory(Path.GetDirectoryName(r)!); File.Move(tmpLower, r, overwrite: ow); },
            candidateExistedBeforeDownload: false);

        string sessDirColon = Path.GetDirectoryName(savedColon)!;
        string sessDirLiteral = Path.GetDirectoryName(savedLiteral)!;
        string sessDirApp = Path.GetDirectoryName(savedApp)!;
        string sessDirLower = Path.GetDirectoryName(savedLower)!;

        Assert.NotEqual(sessDirColon, sessDirLiteral, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(sessDirApp, sessDirLower, StringComparer.OrdinalIgnoreCase);

        // Simulate 2nd restart -> Session 3: downloading another file in /data_a_4abbbad1/ MUST reuse sessDirLiteral (no _2 folder proliferation)!
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        string candLiteral2 = FtpTransferEngine.BuildSafeLocalPath(sessionRoot, "/data_a_4abbbad1/style.css", out bool tLiteral2);
        string tmpLiteral2 = FtpTransferEngine.BuildIndependentLocalTempPath(candLiteral2);
        File.WriteAllText(tmpLiteral2, "STYLE_CSS", new UTF8Encoding(false));
        string savedLiteral2 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            sessionRoot, candLiteral2, "/data_a_4abbbad1/style.css", resKey, tLiteral2,
            (r, ow) => { Directory.CreateDirectory(Path.GetDirectoryName(r)!); File.Move(tmpLiteral2, r, overwrite: ow); },
            candidateExistedBeforeDownload: false);

        Assert.Equal(sessDirLiteral, Path.GetDirectoryName(savedLiteral2)!, StringComparer.OrdinalIgnoreCase);

        // And downloading another file in /data:a/ MUST reuse sessDirColon!
        string candColon2 = FtpTransferEngine.BuildSafeLocalPath(sessionRoot, "/data:a/other.php", out bool tColon2);
        string tmpColon2 = FtpTransferEngine.BuildIndependentLocalTempPath(candColon2);
        File.WriteAllText(tmpColon2, "OTHER_PHP", new UTF8Encoding(false));
        string savedColon2 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            sessionRoot, candColon2, "/data:a/other.php", resKey, tColon2,
            (r, ow) => { Directory.CreateDirectory(Path.GetDirectoryName(r)!); File.Move(tmpColon2, r, overwrite: ow); },
            candidateExistedBeforeDownload: false);

        Assert.Equal(sessDirColon, Path.GetDirectoryName(savedColon2)!, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void DownloadOwnership_ExternalFileCreatedBetweenDualStartChecksOrContradictorySnapshot_StillPersistsProtectionAcrossRestarts()
    {
        // P1-01 (v0.7.32):
        // Part A: Unified CaptureInitialDownloadStartState checks File.Exists(job.LocalPath) once and keeps
        //         requireNonOverwriteAtStart and preexistingLocalPathsPerJob strictly consistent.
        // Part B: Even when check 1 sees report.csv absent -> external app creates report.csv -> check 2 runs
        //         (CaptureInitialPreexistingLocalPathsPerJob with requireNonOverwriteAtStart), report.csv MUST NOT
        //         enter preexistingLocalPathsPerJob!
        // Part C: Even if contradictory state (candidateExistedBeforeDownload=false AND preexistingLocalPathsAtStart
        //         containing normCandidate) is passed directly to CommitDownloadedFileAtomically, safety wins:
        //         ExternalFileOwnerSentinel (Confirmed=false) is persisted, surviving alias deletion + app restart!
        string dlRoot = Path.Combine(_tempRoot, "p101_dual_check_race");
        Directory.CreateDirectory(dlRoot);
        const string resKey = "ftp.example.com|21|u";
        string dest = Path.Combine(dlRoot, "report.csv");

        // 1) Initial legitimate download confirms ownership on report.csv
        string tmp1 = FtpTransferEngine.BuildIndependentLocalTempPath(dest);
        File.WriteAllText(tmp1, "OLD_FTP_10", new UTF8Encoding(false));
        DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, dest, "/report.csv", resKey, false,
            (r, ow) => File.Move(tmp1, r, overwrite: ow),
            candidateExistedBeforeDownload: false);
        Assert.Equal(DownloadPathOwnershipMap.BuildSourceKey(resKey, "/report.csv"), DownloadPathOwnershipMap.TryGetConfirmedOwnerStrict(dest));

        // 2) Delete report.csv before transfer starts
        File.Delete(dest);
        var jobs = new List<TransferJob>
        {
            new("/report.csv", dest, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot)
        };

        // Check 1: report.csv is absent -> requireNonOverwrite[0] == true
        bool[] flagsFromCheck1 = FtpTransferEngine.CaptureInitialNonOverwriteFlags(jobs);
        Assert.True(flagsFromCheck1[0]);

        // Load ownership index, and simulate external app creating report.csv right BEFORE Check 2!
        var idx = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        File.WriteAllText(dest, "EXT_APP_10", new UTF8Encoding(false)); // 10 bytes

        // Check 2 with flagsFromCheck1 MUST NOT register dest as preexisting!
        var preexistingWithFlags = FtpTransferEngine.CaptureInitialPreexistingLocalPathsPerJob(jobs, resKey, idx, flagsFromCheck1);
        Assert.DoesNotContain(DownloadPathOwnershipMap.NormalizeLocalKey(dest), preexistingWithFlags[0]!);

        // Now test Part C: pass a deliberately CONTRADICTORY preexisting set containing dest alongside candidateExistedBeforeDownload: false!
        var contradictorySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            DownloadPathOwnershipMap.NormalizeLocalKey(dest)
        };
        string tmp2 = FtpTransferEngine.BuildIndependentLocalTempPath(dest);
        File.WriteAllText(tmp2, "NEW_FTP_10", new UTF8Encoding(false));
        bool ow2 = true;
        string savedAlt = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, dest, "/report.csv", resKey, false,
            (r, ow) => { ow2 = ow; File.Move(tmp2, r, overwrite: ow); },
            candidateExistedBeforeDownload: false,
            preexistingLocalPathsAtStart: contradictorySet);

        Assert.False(ow2);
        Assert.NotEqual(dest, savedAlt, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("EXT_APP_10", File.ReadAllText(dest, Encoding.UTF8));

        // Delete alias AND simulate restart -> ExternalFileOwnerSentinel MUST be persisted on dest!
        File.Delete(savedAlt);
        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        var persistedEntry = DownloadPathOwnershipMap.TryGetEntryStrict(dest);
        Assert.NotNull(persistedEntry);
        Assert.False(persistedEntry!.Confirmed);
        Assert.Equal(DownloadPathOwnershipMap.ExternalFileOwnerSentinel, persistedEntry.SourceKey);

        // Same-size skip MUST return false, and 3rd download MUST STILL NOT overwrite EXT_APP_10!
        Assert.False(FtpTransferEngine.IsSameSizeLocalFile(jobs[0], skipSameSize: true, resKey));

        var (flags3, preexisting3) = FtpTransferEngine.CaptureInitialDownloadStartState(jobs, resKey, DownloadPathOwnershipMap.LoadSnapshotIndexStrict());
        Assert.False(flags3[0]); // File exists at start of 3rd download
        string tmp3 = FtpTransferEngine.BuildIndependentLocalTempPath(dest);
        File.WriteAllText(tmp3, "THIRD_FTP!", new UTF8Encoding(false));
        bool ow3 = true;
        string saved3 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, dest, "/report.csv", resKey, false,
            (r, ow) => { ow3 = ow; File.Move(tmp3, r, overwrite: ow); },
            candidateExistedBeforeDownload: !flags3[0],
            preexistingLocalPathsAtStart: preexisting3[0]);

        Assert.False(ow3);
        Assert.NotEqual(dest, saved3, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("EXT_APP_10", File.ReadAllText(dest, Encoding.UTF8));
        Assert.Equal("THIRD_FTP!", File.ReadAllText(saved3, Encoding.UTF8));
    }

    [Fact]
    public void BackupDestination_FileAndFolderNameCollisions_CaseAndSanitizeHash_BothOrdersNeverCollide()
    {
        // P2-02 (v0.7.32): Backup file-vs-folder collisions in BOTH orders, for BOTH case collisions & sanitize-hash collisions!
        // Order A: File first, then Folder
        string filesDirA = Path.Combine(_tempRoot, "p202_bk_file_then_dir");
        Directory.CreateDirectory(filesDirA);
        var mapperA = new RemoteDirectoryLocalPathMapper(filesDirA);
        var usedA = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1) Case collision: file /App then /app/index.php
        string bkFileAppA = FtpTransferEngine.BuildUniqueBackupDestinationPath(filesDirA, "/App", mapperA, usedA, null, out _);
        string bkDirAppIdxA = FtpTransferEngine.BuildUniqueBackupDestinationPath(filesDirA, "/app/index.php", mapperA, usedA, null, out bool dirRenA);
        Assert.True(dirRenA);
        Assert.NotEqual(bkFileAppA, Path.GetDirectoryName(bkDirAppIdxA)!, StringComparer.OrdinalIgnoreCase);

        // 2) Sanitize-hash collision: file /data:a (data_a_4abbbad1) then /data_a_4abbbad1/index.php
        string bkFileColonA = FtpTransferEngine.BuildUniqueBackupDestinationPath(filesDirA, "/data:a", mapperA, usedA, null, out _);
        string bkDirLitIdxA = FtpTransferEngine.BuildUniqueBackupDestinationPath(filesDirA, "/data_a_4abbbad1/index.php", mapperA, usedA, null, out bool dirLitRenA);
        Assert.True(dirLitRenA);
        Assert.NotEqual(bkFileColonA, Path.GetDirectoryName(bkDirLitIdxA)!, StringComparer.OrdinalIgnoreCase);

        // Verify all 4 files can actually be created simultaneously on Windows filesystem without IOException!
        foreach (string p in new[] { bkFileAppA, bkDirAppIdxA, bkFileColonA, bkDirLitIdxA })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, "OK", new UTF8Encoding(false));
            Assert.True(File.Exists(p));
        }

        // Order B: Folder first, then File
        string filesDirB = Path.Combine(_tempRoot, "p202_bk_dir_then_file");
        Directory.CreateDirectory(filesDirB);
        var mapperB = new RemoteDirectoryLocalPathMapper(filesDirB);
        var usedB = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1) Case collision: /app/index.php then file /App
        string bkDirAppIdxB = FtpTransferEngine.BuildUniqueBackupDestinationPath(filesDirB, "/app/index.php", mapperB, usedB, null, out _);
        string bkFileAppB = FtpTransferEngine.BuildUniqueBackupDestinationPath(filesDirB, "/App", mapperB, usedB, null, out bool fileRenB);
        Assert.True(fileRenB);
        Assert.NotEqual(bkFileAppB, Path.GetDirectoryName(bkDirAppIdxB)!, StringComparer.OrdinalIgnoreCase);

        // 2) Sanitize-hash collision: /data:a/config.php (folder data_a_4abbbad1) then file /data_a_4abbbad1
        string bkDirColonCfgB = FtpTransferEngine.BuildUniqueBackupDestinationPath(filesDirB, "/data:a/config.php", mapperB, usedB, null, out _);
        string bkFileLitB = FtpTransferEngine.BuildUniqueBackupDestinationPath(filesDirB, "/data_a_4abbbad1", mapperB, usedB, null, out bool fileLitRenB);
        Assert.True(fileLitRenB);
        Assert.NotEqual(bkFileLitB, Path.GetDirectoryName(bkDirColonCfgB)!, StringComparer.OrdinalIgnoreCase);

        // Verify all 4 files can actually be created simultaneously on disk without IOException!
        foreach (string p in new[] { bkDirAppIdxB, bkFileAppB, bkDirColonCfgB, bkFileLitB })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, "OK", new UTF8Encoding(false));
            Assert.True(File.Exists(p));
        }
    }

    [Fact]
    public void DownloadCollision_FileAndFolderNameCollisions_CaseAndSanitizeHash_BothOrdersAndCrossSessionNeverFail()
    {
        // P2-02 (v0.7.32): Normal download file-vs-folder collisions in same batch (both orders) AND cross-session on disk!
        const string resKey = "ftp.example.com|21|u";

        // Part 1: Same batch, File first -> Folder second (case + sanitize-hash + nested)
        string rootA = Path.Combine(_tempRoot, "p202_dl_file_then_dir");
        Directory.CreateDirectory(rootA);
        var jobsA = new List<TransferJob>
        {
            new("/App", FtpTransferEngine.BuildSafeLocalPath(rootA, "/App"), 10, false, TransferJobKind.FileTransfer, rootA),
            new("/app/index.php", FtpTransferEngine.BuildSafeLocalPath(rootA, "/app/index.php"), 10, false, TransferJobKind.FileTransfer, rootA),
            new("/data:a", FtpTransferEngine.BuildSafeLocalPath(rootA, "/data:a"), 10, false, TransferJobKind.FileTransfer, rootA),
            new("/data_a_4abbbad1/index.php", FtpTransferEngine.BuildSafeLocalPath(rootA, "/data_a_4abbbad1/index.php"), 10, false, TransferJobKind.FileTransfer, rootA),
            new("/sub/Item", FtpTransferEngine.BuildSafeLocalPath(rootA, "/sub/Item"), 10, false, TransferJobKind.FileTransfer, rootA),
            new("/sub/item/leaf.txt", FtpTransferEngine.BuildSafeLocalPath(rootA, "/sub/item/leaf.txt"), 10, false, TransferJobKind.FileTransfer, rootA)
        };
        var resolvedA = FtpTransferEngine.DeduplicateAndResolveDownloadCollisions(jobsA, null, resKey, DownloadPathOwnershipMap.LoadSnapshotIndexStrict());
        Assert.Equal(6, resolvedA.Count);
        Assert.NotEqual(resolvedA[0].LocalPath, Path.GetDirectoryName(resolvedA[1].LocalPath)!, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(resolvedA[2].LocalPath, Path.GetDirectoryName(resolvedA[3].LocalPath)!, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(resolvedA[4].LocalPath, Path.GetDirectoryName(resolvedA[5].LocalPath)!, StringComparer.OrdinalIgnoreCase);

        // Materialize all 6 files on disk to prove zero OS file/directory collision!
        foreach (var j in resolvedA)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(j.LocalPath)!);
            File.WriteAllText(j.LocalPath, "DL_A", new UTF8Encoding(false));
            Assert.True(File.Exists(j.LocalPath));
        }

        // Part 2: Same batch, Folder first -> File second (case + sanitize-hash + nested)
        string rootB = Path.Combine(_tempRoot, "p202_dl_dir_then_file");
        Directory.CreateDirectory(rootB);
        var jobsB = new List<TransferJob>
        {
            new("/app/index.php", FtpTransferEngine.BuildSafeLocalPath(rootB, "/app/index.php"), 10, false, TransferJobKind.FileTransfer, rootB),
            new("/App", FtpTransferEngine.BuildSafeLocalPath(rootB, "/App"), 10, false, TransferJobKind.FileTransfer, rootB),
            new("/data:a/config.php", FtpTransferEngine.BuildSafeLocalPath(rootB, "/data:a/config.php"), 10, false, TransferJobKind.FileTransfer, rootB),
            new("/data_a_4abbbad1", FtpTransferEngine.BuildSafeLocalPath(rootB, "/data_a_4abbbad1"), 10, false, TransferJobKind.FileTransfer, rootB),
            new("/sub/item/leaf.txt", FtpTransferEngine.BuildSafeLocalPath(rootB, "/sub/item/leaf.txt"), 10, false, TransferJobKind.FileTransfer, rootB),
            new("/sub/Item", FtpTransferEngine.BuildSafeLocalPath(rootB, "/sub/Item"), 10, false, TransferJobKind.FileTransfer, rootB)
        };
        var resolvedB = FtpTransferEngine.DeduplicateAndResolveDownloadCollisions(jobsB, null, resKey, DownloadPathOwnershipMap.LoadSnapshotIndexStrict());
        Assert.Equal(6, resolvedB.Count);
        Assert.NotEqual(resolvedB[1].LocalPath, Path.GetDirectoryName(resolvedB[0].LocalPath)!, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(resolvedB[3].LocalPath, Path.GetDirectoryName(resolvedB[2].LocalPath)!, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(resolvedB[5].LocalPath, Path.GetDirectoryName(resolvedB[4].LocalPath)!, StringComparer.OrdinalIgnoreCase);

        foreach (var j in resolvedB)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(j.LocalPath)!);
            File.WriteAllText(j.LocalPath, "DL_B", new UTF8Encoding(false));
            Assert.True(File.Exists(j.LocalPath));
        }

        // Part 3: Cross-session disk collision (Session 1 creates file /App and folder /dirx/a.txt; Session 2 downloads /app/index.php and file /dirx)
        string rootC = Path.Combine(_tempRoot, "p202_dl_cross_session_file_dir");
        Directory.CreateDirectory(rootC);

        // Session 1: commit file /App and /dirx/a.txt
        string candFileApp = FtpTransferEngine.BuildSafeLocalPath(rootC, "/App", out bool t1);
        string tmpC1 = FtpTransferEngine.BuildIndependentLocalTempPath(candFileApp);
        File.WriteAllText(tmpC1, "FILE_APP", new UTF8Encoding(false));
        string savedFileApp = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            rootC, candFileApp, "/App", resKey, t1,
            (r, ow) => File.Move(tmpC1, r, overwrite: ow),
            candidateExistedBeforeDownload: false);

        string candDirFile = FtpTransferEngine.BuildSafeLocalPath(rootC, "/dirx/a.txt", out bool t2);
        Directory.CreateDirectory(Path.GetDirectoryName(candDirFile)!);
        string tmpC2 = FtpTransferEngine.BuildIndependentLocalTempPath(candDirFile);
        File.WriteAllText(tmpC2, "DIRX_A", new UTF8Encoding(false));
        string savedDirFile = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            rootC, candDirFile, "/dirx/a.txt", resKey, t2,
            (r, ow) => { Directory.CreateDirectory(Path.GetDirectoryName(r)!); File.Move(tmpC2, r, overwrite: ow); },
            candidateExistedBeforeDownload: false);

        DownloadPathOwnershipMap.InvalidateInMemoryCache();

        // Session 2: download /app/index.php (collides with existing file App!) and file /dirx (collides with existing folder dirx!)
        string candAppIdx = FtpTransferEngine.BuildSafeLocalPath(rootC, "/app/index.php", out bool t3);
        string tmpC3 = FtpTransferEngine.BuildIndependentLocalTempPath(Path.Combine(rootC, "tmp_idx"));
        File.WriteAllText(tmpC3, "APP_IDX", new UTF8Encoding(false));
        string savedAppIdx = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            rootC, candAppIdx, "/app/index.php", resKey, t3,
            (r, ow) => { Directory.CreateDirectory(Path.GetDirectoryName(r)!); File.Move(tmpC3, r, overwrite: ow); },
            candidateExistedBeforeDownload: false);

        string candFileDirx = FtpTransferEngine.BuildSafeLocalPath(rootC, "/dirx", out bool t4);
        string tmpC4 = FtpTransferEngine.BuildIndependentLocalTempPath(Path.Combine(rootC, "tmp_dirx"));
        File.WriteAllText(tmpC4, "FILE_DIRX", new UTF8Encoding(false));
        string savedFileDirx = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            rootC, candFileDirx, "/dirx", resKey, t4,
            (r, ow) => File.Move(tmpC4, r, overwrite: ow),
            candidateExistedBeforeDownload: false);

        Assert.NotEqual(savedFileApp, Path.GetDirectoryName(savedAppIdx)!, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(Path.GetDirectoryName(savedDirFile)!, savedFileDirx, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("FILE_APP", File.ReadAllText(savedFileApp, Encoding.UTF8));
        Assert.Equal("APP_IDX", File.ReadAllText(savedAppIdx, Encoding.UTF8));
        Assert.Equal("DIRX_A", File.ReadAllText(savedDirFile, Encoding.UTF8));
        Assert.Equal("FILE_DIRX", File.ReadAllText(savedFileDirx, Encoding.UTF8));
    }

    [Fact]
    public void RemoteArchive_PathValidationAndCandidateGeneration_RejectsInvalidAndCyclicPaths()
    {
        // v0.8.0: Validate trash directory normalization & security rejections
        Assert.Equal("/.ftpdx_trash", FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir("/.ftpdx_trash/"));
        Assert.Equal("/backup/trash", FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir("backup//trash/"));
        Assert.Throws<ArgumentException>(() => FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir(""));
        Assert.Throws<ArgumentException>(() => FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir("/"));
        Assert.Throws<ArgumentException>(() => FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir("/.ftpdx_trash/../etc"));
        Assert.Throws<ArgumentException>(() => FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir("/.ftpdx_trash\\sub"));
        Assert.Throws<ArgumentException>(() => FtpTransferEngine.ValidateAndNormalizeRemoteArchiveTrashDir("/bad\npath"));

        // RenameInPlace candidate generation (keeps trailing .bak, handles attempt numbering & 240-char cap)
        var renameCfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.RenameInPlace);
        Assert.Equal(
            "/public_html/index.php.20261208_195730.bak",
            FtpTransferEngine.BuildRemoteArchiveCandidatePath("/public_html/index.php", renameCfg, "20261208_195730", 1));
        Assert.Equal(
            "/public_html/index.php.20261208_195730_2.bak",
            FtpTransferEngine.BuildRemoteArchiveCandidatePath("/public_html/index.php", renameCfg, "20261208_195730", 2));

        string longLeaf = new string('a', 235) + ".php";
        string longRenamed = FtpTransferEngine.BuildRemoteArchiveCandidatePath("/dir/" + longLeaf, renameCfg, "20261208_195730", 1);
        string longRenamedLeaf = longRenamed[(longRenamed.LastIndexOf('/') + 1)..];
        Assert.True(longRenamedLeaf.Length <= 240);
        Assert.EndsWith(".20261208_195730.bak", longRenamedLeaf, StringComparison.Ordinal);

        // MoveToTrashDir candidate generation (preserves directory hierarchy, handles attempt numbering, blocks cyclic path)
        var trashCfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash");
        Assert.Equal(
            "/.ftpdx_trash/20261208_195730/public_html/sub/app.php",
            FtpTransferEngine.BuildRemoteArchiveCandidatePath("/public_html/sub/app.php", trashCfg, "20261208_195730", 1));
        Assert.Equal(
            "/.ftpdx_trash/20261208_195730/public_html/sub/app_2.php",
            FtpTransferEngine.BuildRemoteArchiveCandidatePath("/public_html/sub/app.php", trashCfg, "20261208_195730", 2));
        Assert.Equal(
            "/.ftpdx_trash/20261208_195730/root.txt",
            FtpTransferEngine.BuildRemoteArchiveCandidatePath("/root.txt", trashCfg, "20261208_195730", 1));

        // Cyclic upload inside trash directory MUST throw NonRetryableTransferException(RecoveryRequired)!
        var cyclicEx = Assert.Throws<NonRetryableTransferException>(() =>
            FtpTransferEngine.BuildRemoteArchiveCandidatePath("/.ftpdx_trash/20261208_195730/app.php", trashCfg, "20261208_195730", 1));
        Assert.Equal(SafeUploadOutcome.RecoveryRequired, cyclicEx.Outcome);
    }

    [Fact]
    public async Task SafeUploadCore_RemoteArchiveRenameInPlace_SkipsDirectRenameAvoidsCollisionAndPreservesOldFile()
    {
        // v0.8.0: When RenameInPlace is enabled and MAIN exists:
        // - Direct rename (TEMP -> MAIN) MUST NOT overwrite MAIN directly
        // - First archive candidate (.bak) already exists on server -> automatically picks _2.bak
        // - Renames MAIN -> index.php.20261208_195730_2.bak, then TEMP -> MAIN
        // - DeleteOldAndVerifyGoneAsync MUST NOT be called!
        string upRoot = Path.Combine(_tempRoot, "v080_rename_inplace");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "index.php");
        File.WriteAllText(localSrc, "NEW_VERSION", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        var renames = new List<(string Src, string Dst)>();
        int deleteOldCalls = 0;
        bool mainMovedOut = false;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(50L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(mainMovedOut ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckArchiveTargetExistsAsync = (archPath, isTrash, _) =>
            {
                // First candidate already exists -> must pick _2.bak!
                if (archPath == "/public_html/index.php.20261208_195730.bak")
                    return Task.FromResult(RemoteFileExistence.Exists);
                return Task.FromResult(RemoteFileExistence.NotFound);
            },
            RenameAsync = (src, dst, _) =>
            {
                renames.Add((src, dst));
                if (src == "/public_html/index.php") mainMovedOut = true;
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(50L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => { deleteOldCalls++; return Task.FromResult(true); },
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var cfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.RenameInPlace, BatchTimestampTag: "20261208_195730");
        var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess_v080_rename", localSrc, "/public_html/index.php", 11, ops, null, _ => { }, CancellationToken.None, cfg);

        Assert.Equal(SafeUploadOutcome.Completed, outcome);
        Assert.Equal(2, renames.Count);
        Assert.Equal("/public_html/index.php", renames[0].Src);
        Assert.Equal("/public_html/index.php.20261208_195730_2.bak", renames[0].Dst);
        Assert.Equal("/public_html/index.php", renames[1].Dst);
        Assert.Equal(0, deleteOldCalls);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));

        // Positive case for NEW file (MAIN == NotFound): uses direct rename cleanly with 1 rename and 0 archive files!
        var newRenames = new List<(string Src, string Dst)>();
        var opsNew = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.NotFound),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            RenameAsync = (src, dst, _) => { newRenames.Add((src, dst)); return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-1L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };
        var outNew = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess_v080_new", localSrc, "/public_html/brand_new.php", 11, opsNew, null, _ => { }, CancellationToken.None, cfg);
        Assert.Equal(SafeUploadOutcome.Completed, outNew);
        Assert.Single(newRenames);
        Assert.Equal("/public_html/brand_new.php", newRenames[0].Dst);
    }

    [Fact]
    public async Task SafeUploadCore_RemoteArchiveMoveToTrashDir_CreatesTrashDirMovesOldPreservesItAndBlocksCyclicUpload()
    {
        // v0.8.0: MoveToTrashDir creates /.ftpdx_trash/20261208_195730/public_html/sub, moves MAIN there, swaps TEMP -> MAIN, and preserves archived file!
        string upRoot = Path.Combine(_tempRoot, "v080_trash_dir");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "app.php");
        File.WriteAllText(localSrc, "NEW_APP_123", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        var createdDirs = new List<string>();
        var renames = new List<(string Src, string Dst)>();
        int deleteOldCalls = 0;
        bool mainMovedOut = false;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(120L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(mainMovedOut ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckArchiveTargetExistsAsync = (_, isTrash, _) => { Assert.True(isTrash); return Task.FromResult(RemoteFileExistence.NotFound); },
            EnsureRemoteDirectoryAsync = (dir, _) => { createdDirs.Add(dir); return Task.FromResult(true); },
            RenameAsync = (src, dst, _) =>
            {
                renames.Add((src, dst));
                if (src == "/public_html/sub/app.php") mainMovedOut = true;
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(120L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => { deleteOldCalls++; return Task.FromResult(true); },
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var cfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash", "20261208_195730");
        var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess_v080_trash", localSrc, "/public_html/sub/app.php", 11, ops, null, _ => { }, CancellationToken.None, cfg);

        Assert.Equal(SafeUploadOutcome.Completed, outcome);
        Assert.Single(createdDirs);
        Assert.Equal("/.ftpdx_trash/20261208_195730/public_html/sub", createdDirs[0]);
        Assert.Equal(2, renames.Count);
        Assert.Equal("/public_html/sub/app.php", renames[0].Src);
        Assert.Equal("/.ftpdx_trash/20261208_195730/public_html/sub/app.php", renames[0].Dst);
        Assert.Equal("/public_html/sub/app.php", renames[1].Dst);
        Assert.Equal(0, deleteOldCalls);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));

        // Uploading directly inside /.ftpdx_trash MUST fail BEFORE any upload/rename!
        int uploadCallsCyclic = 0;
        var opsCyclic = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => { uploadCallsCyclic++; return Task.FromResult(FtpStatus.Success); },
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            RenameAsync = (_, _, _) => Task.CompletedTask,
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(11L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };
        var exCyclic = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_v080_cyclic", localSrc, "/.ftpdx_trash/old.php", 11, opsCyclic, null, _ => { }, CancellationToken.None, cfg));
        Assert.Equal(SafeUploadOutcome.RecoveryRequired, exCyclic.Outcome);
        Assert.Equal(0, uploadCallsCyclic);
    }

    [Fact]
    public async Task SafeUploadCore_RemoteArchive_FinalSwapFailureRollsBackFromArchivedTrashPath()
    {
        // v0.8.0: If final TEMP -> MAIN fails after moving MAIN into /.ftpdx_trash/...,
        // TryRollbackOldAsync MUST be called with the exact archived path to restore MAIN cleanly!
        string upRoot = Path.Combine(_tempRoot, "v080_archive_rollback");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "config.php");
        File.WriteAllText(localSrc, "NEW_CONFIG!", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        bool mainMovedOut = false;
        string? observedRollbackSrc = null;
        string? observedRollbackDst = null;
        int renameCalls = 0;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(80L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(mainMovedOut ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckArchiveTargetExistsAsync = (_, _, _) => Task.FromResult(RemoteFileExistence.NotFound),
            EnsureRemoteDirectoryAsync = (_, _) => Task.FromResult(true),
            RenameAsync = (src, dst, _) =>
            {
                renameCalls++;
                if (renameCalls == 1)
                {
                    mainMovedOut = true;
                    return Task.CompletedTask; // MAIN -> trash succeeds
                }
                throw new IOException("Simulated disconnect during final TEMP -> MAIN");
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, false)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(80L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (oldRem, rem, _) =>
            {
                observedRollbackSrc = oldRem;
                observedRollbackDst = rem;
                return Task.FromResult(RollbackOutcome.Restored);
            },
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var cfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash", "20261208_195730");
        await Assert.ThrowsAsync<IOException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_v080_rb", localSrc, "/site/config.php", 11, ops, null, _ => { }, CancellationToken.None, cfg));

        Assert.Equal("/.ftpdx_trash/20261208_195730/site/config.php", observedRollbackSrc);
        Assert.Equal("/site/config.php", observedRollbackDst);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public async Task AutoRecovery_Swapped_PreservesRemoteArchiveFileWhileStillCleaningInternalFtpdxOld()
    {
        // v0.8.0: After crash in Swapped state:
        // - If OldRemotePath is a user-facing archive (.bak or /.ftpdx_trash/...), auto-recovery MUST NOT delete it!
        // - If OldRemotePath is an internal .ftpdxold temp file in the same folder, auto-recovery still deletes it as before.
        const string resKey = "ftp.example.com|21|u";

        foreach (string archivePath in new[]
        {
            "/site/app.php.20261208_195730.bak",
            "/.ftpdx_trash/20261208_195730/site/app.php"
        })
        {
            Assert.False(FtpTransferEngine.IsManagedInternalOldTempPath("/site/app.php", archivePath));

            var entry = new UploadJournalEntry
            {
                Id = $"v080-swapped-archive-{Guid.NewGuid():N}",
                ResourceKey = resKey,
                Host = "ftp.example.com",
                Port = 21,
                User = "u",
                RemotePath = "/site/app.php",
                OldRemotePath = archivePath,
                TempRemotePath = "/site/._ftpdx_tmp.ftpdxtmp",
                ExpectedNewSize = 100,
                State = UploadJournalState.Swapped
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);

            int deletes = 0;
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, _, _) =>
                {
                    if (p == entry.RemotePath) return Task.FromResult(RemoteFileExistence.Exists);
                    if (p == entry.OldRemotePath) return Task.FromResult(RemoteFileExistence.Exists);
                    return Task.FromResult(RemoteFileExistence.NotFound);
                },
                GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(100L),
                DeleteFileAsync = (_, _) => { deletes++; return Task.CompletedTask; },
                RenameAsync = (_, _, _) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => { deletes++; return Task.CompletedTask; }
            };

            bool removed = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(entry, ops, _ => { }, CancellationToken.None);
            Assert.True(removed);
            Assert.Equal(0, deletes); // Archived old file MUST be preserved!
            Assert.DoesNotContain(UploadRecoveryJournal.LoadForResourceStrict(resKey), e => e.Id == entry.Id);
        }

        // Verify internal .ftpdxold IS still recognized as internal temp
        Assert.True(FtpTransferEngine.IsManagedInternalOldTempPath("/site/app.php", "/site/._ftpdx_123456.ftpdxold"));
    }

    [Fact]
    public void RemoteArchive_SettingsAndBookmarkSerialization_PersistsAndNormalizesCleanly()
    {
        // v0.8.0: Verify backward-compatible deserialization of legacy v0.7.32 JSON + round-trip persistence
        string legacySettingsJson = """{"SettingsVersion":3,"ThemeName":"Light","EnableUploadBackup":true,"UploadBackupDir":"C:\\bk"}""";
        var parsedLegacy = JsonSerializer.Deserialize<AppSettings>(legacySettingsJson)!;
        Assert.Equal(RemoteOldFileArchiveMode.Off, parsedLegacy.RemoteOldFileArchiveMode);
        Assert.Equal(FtpTransferEngine.DefaultRemoteArchiveTrashDir, parsedLegacy.RemoteArchiveTrashDir);

        var updated = new AppSettings
        {
            RemoteOldFileArchiveMode = RemoteOldFileArchiveMode.MoveToTrashDir,
            RemoteArchiveTrashDir = "/.my_trash"
        };
        var roundTripped = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(updated))!;
        Assert.Equal(RemoteOldFileArchiveMode.MoveToTrashDir, roundTripped.RemoteOldFileArchiveMode);
        Assert.Equal("/.my_trash", roundTripped.RemoteArchiveTrashDir);

        var bm = new FtpBookmark
        {
            Name = "Prod",
            Host = "ftp.example.com",
            RemoteOldFileArchiveMode = RemoteOldFileArchiveMode.RenameInPlace,
            RemoteArchiveTrashDir = "/.site_trash"
        };
        var bmRt = JsonSerializer.Deserialize<FtpBookmark>(JsonSerializer.Serialize(bm))!;
        Assert.Equal(RemoteOldFileArchiveMode.RenameInPlace, bmRt.RemoteOldFileArchiveMode);
        Assert.Equal("/.site_trash", bmRt.RemoteArchiveTrashDir);
    }

    [Fact]
    public async Task RemoteArchive_MoveToTrashDir_CreatesParentDirBeforeExistenceCheck_AndAllowsDotfileArchiveOnNonMlstServer()
    {
        // v0.8.0 audit fix #1:
        // 1) EnsureRemoteDirectoryAsync MUST run BEFORE CheckArchiveTargetExistsAsync so non-MLST servers never climb to '/' and fail on hidden .ftpdx_trash!
        // 2) CheckArchiveTargetExistsAsync MUST receive isManagedTrashPath == true so archiving dotfiles (.htaccess) into a newly created empty trash dir succeeds!
        string upRoot = Path.Combine(_tempRoot, "v080_audit_order_dotfile");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, ".htaccess");
        File.WriteAllText(localSrc, "RewriteEngine On", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");

        var callOrder = new List<string>();
        bool observedManagedTrashFlag = false;
        bool mainMovedOut = false;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(16L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(mainMovedOut ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            EnsureRemoteDirectoryAsync = (dir, _) =>
            {
                callOrder.Add($"mkdir:{dir}");
                return Task.FromResult(true);
            },
            CheckArchiveTargetExistsAsync = (archRem, isManagedTrash, _) =>
            {
                observedManagedTrashFlag = isManagedTrash;
                callOrder.Add($"check:{archRem}");
                // Verify ClassifyRemoteListingEntriesForFile on an EMPTY listing for a dotfile returns NotFound when isManagedTrash=true!
                var emptyListVerdict = FtpTransferEngine.ClassifyRemoteListingEntriesForFile(
                    Array.Empty<FtpListItem>(), ".htaccess", depth: 0, isManagedInternalTempFile: isManagedTrash, supportsMlst: false);
                return Task.FromResult(emptyListVerdict);
            },
            RenameAsync = (src, dst, _) =>
            {
                if (src == "/public_html/.htaccess") mainMovedOut = true;
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var cfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash", "20261208_201500");
        var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess_v080_order", localSrc, "/public_html/.htaccess", 16, ops, null, _ => { }, CancellationToken.None, cfg);

        Assert.Equal(SafeUploadOutcome.Completed, outcome);
        Assert.True(observedManagedTrashFlag);
        Assert.True(callOrder.Count >= 2);
        Assert.StartsWith("mkdir:", callOrder[0]);
        Assert.StartsWith("check:", callOrder[1]);
    }

    [Fact]
    public async Task SafeUploadCore_RemoteArchivePrepOrCrossDirRenameFailure_CleansTempAndLeavesZeroStuckJournalLock()
    {
        // v0.8.0 audit fix #2:
        // Case A: EnsureRemoteDirectoryAsync fails (e.g. permission denied on /.ftpdx_trash) ->
        //         throws NonRetryableTransferException(RecoveryRequired), deletes TEMP, and removes journal entry (NO stuck OldStagedPending lock!)
        string upRoot = Path.Combine(_tempRoot, "v080_audit_no_stuck_lock");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "app.php");
        File.WriteAllText(localSrc, "NEW_CONTENT", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);
        var cfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash", "20261208_201500");

        int tempDeletes1 = 0;
        var opsMkdirFail = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(50L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            EnsureRemoteDirectoryAsync = (_, _) => throw new IOException("550 Permission denied: /.ftpdx_trash"),
            RenameAsync = (_, _, _) => throw new InvalidOperationException("Rename MUST NOT run after mkdir failure"),
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(50L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => { tempDeletes1++; return Task.FromResult(true); }
        };

        var ex1 = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_v080_mkdir_fail", localSrc, "/public_html/app.php", 11, opsMkdirFail, null, _ => { }, CancellationToken.None, cfg));
        Assert.Equal(SafeUploadOutcome.RecoveryRequired, ex1.Outcome);
        Assert.Equal(1, tempDeletes1);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));

        // Case B: Server rejects cross-directory RNFR/RNTO to /.ftpdx_trash and ConfirmOldStagedAsync confirms ConfirmedNotStaged ->
        //         throws NonRetryableTransferException(RecoveryRequired), deletes TEMP, releases reservedArchiveRemotePaths, and leaves 0 stuck journal lock!
        var reserved = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        int tempDeletes2 = 0;
        var opsCrossDirReject = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(50L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            EnsureRemoteDirectoryAsync = (_, _) => Task.FromResult(true),
            CheckArchiveTargetExistsAsync = (_, _, _) => Task.FromResult(RemoteFileExistence.NotFound),
            RenameAsync = (_, _, _) => throw new IOException("550 Cross-directory rename not allowed"),
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(50L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => { tempDeletes2++; return Task.FromResult(true); }
        };

        var ex2 = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_v080_xdir_reject", localSrc, "/public_html/app.php", 11, opsCrossDirReject, null, _ => { }, CancellationToken.None, cfg, reserved));
        Assert.Equal(SafeUploadOutcome.RecoveryRequired, ex2.Outcome);
        Assert.Equal(1, tempDeletes2);
        Assert.Empty(reserved);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public void RemoteArchive_AncestorPathCollisionWithTrashDirectory_IsBlocked()
    {
        // v0.8.0 audit fix #3: Uploading a file at "/public_html" when trashDir is "/public_html/.ftpdx_trash" MUST be rejected!
        var cfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.MoveToTrashDir, "/public_html/.ftpdx_trash", "20261208_201500");
        var ex = Assert.Throws<NonRetryableTransferException>(() =>
            FtpTransferEngine.BuildRemoteArchiveCandidatePath("/public_html", cfg, "20261208_201500", 1));
        Assert.Equal(SafeUploadOutcome.RecoveryRequired, ex.Outcome);
    }

    [Fact]
    public async Task SafeUploadCore_RemoteArchiveRollback_ReleasesReservedArchivePathForCleanRetry()
    {
        // v0.8.0 audit fix #2b: When final TEMP -> MAIN fails and rolls back from archive path,
        // reservedArchiveRemotePaths MUST release the archive path so a retry can reuse attempt #1 without unnecessary _2 proliferation!
        string upRoot = Path.Combine(_tempRoot, "v080_audit_rb_release");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "site.php");
        File.WriteAllText(localSrc, "HELLO_WORLD", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        var cfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash", "20261208_201500");
        var reserved = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        int renameCalls = 0;
        bool mainMoved = false;
        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(50L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(mainMoved ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            EnsureRemoteDirectoryAsync = (_, _) => Task.FromResult(true),
            CheckArchiveTargetExistsAsync = (_, _, _) => Task.FromResult(RemoteFileExistence.NotFound),
            RenameAsync = (src, dst, _) =>
            {
                renameCalls++;
                if (renameCalls == 1) { mainMoved = true; return Task.CompletedTask; }
                throw new IOException("Simulated swap failure");
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, false)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(50L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        await Assert.ThrowsAsync<IOException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_v080_rb_rel", localSrc, "/site.php", 11, ops, null, _ => { }, CancellationToken.None, cfg, reserved));

        Assert.Empty(reserved);
    }

    [Fact]
    public void RemoteArchive_SecurityConfirmationGuard_RequiresAcknowledgmentForRenameAndEachTrashDir()
    {
        // P1-01 / P2-02 (v0.8.2): Per-connection & case-sensitive confirmation guard
        string rkA = FtpTransferEngine.BuildResourceKey("ftp-a.example.com", 21, "alice");
        var scopes = new List<string>();

        // - Off mode never requires confirmation
        Assert.False(FtpTransferEngine.RequiresRemoteArchiveSecurityConfirmation(
            rkA, RemoteOldFileArchiveMode.Off, "/.ftpdx_trash", scopes));

        // - Unbound / empty resourceKey ALWAYS requires confirmation when enabled
        Assert.True(FtpTransferEngine.RequiresRemoteArchiveSecurityConfirmation(
            "", RemoteOldFileArchiveMode.RenameInPlace, "/.ftpdx_trash", scopes));

        // - RenameInPlace requires explicit confirmation until acknowledged for rkA
        Assert.True(FtpTransferEngine.RequiresRemoteArchiveSecurityConfirmation(
            rkA, RemoteOldFileArchiveMode.RenameInPlace, "/.ftpdx_trash", scopes));
        scopes.Add(FtpTransferEngine.BuildRemoteArchiveAckScopeKey(rkA, RemoteOldFileArchiveMode.RenameInPlace));
        Assert.False(FtpTransferEngine.RequiresRemoteArchiveSecurityConfirmation(
            rkA, RemoteOldFileArchiveMode.RenameInPlace, "/.ftpdx_trash", scopes));

        // - MoveToTrashDir requires confirmation when unacknowledged OR when trash directory changes!
        Assert.True(FtpTransferEngine.RequiresRemoteArchiveSecurityConfirmation(
            rkA, RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash", scopes));
        scopes.Add(FtpTransferEngine.BuildRemoteArchiveAckScopeKey(rkA, RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash"));
        Assert.False(FtpTransferEngine.RequiresRemoteArchiveSecurityConfirmation(
            rkA, RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash/", scopes));
        Assert.True(FtpTransferEngine.RequiresRemoteArchiveSecurityConfirmation(
            rkA, RemoteOldFileArchiveMode.MoveToTrashDir, "/private_archive", scopes));

        // Verify AppSettings persistence of acknowledgment scopes (backward-compatible default = empty list)
        string legacyJson = """{"SettingsVersion":3,"RemoteOldFileArchiveMode":1}""";
        var legacy = JsonSerializer.Deserialize<AppSettings>(legacyJson)!;
        Assert.NotNull(legacy.AcknowledgedRemoteArchiveScopes);
        Assert.Empty(legacy.AcknowledgedRemoteArchiveScopes);
    }

    [Fact]
    public async Task RecoveryJournal_TryReserveOldRemotePathStrict_EnforcesCrossProcessMutualExclusionAndAdvancesCandidate()
    {
        // P1-02 (v0.8.1):
        // Simulate two independent v0.8.1 processes (Process A and Process B) archiving concurrently
        // without sharing an in-process ConcurrentDictionary (reservedArchiveRemotePaths: null!).
        // Both attempt to reserve the SAME candidate path under the cross-process Mutex:
        // - Only Process A succeeds on attempt 1; Process B gets false from TryReserveOldRemotePathStrict
        //   and automatically reserves attempt 2 (_2.bak) without colliding!
        const string host = "ftp.example.com";
        const int port = 21;
        const string user = "u";
        string resKey = FtpTransferEngine.BuildResourceKey(host, port, user);

        var entryA = new UploadJournalEntry
        {
            Id = "p102-proc-a",
            ResourceKey = resKey,
            Host = host,
            Port = port,
            User = user,
            RemotePath = "/public_html/page_a.php",
            OldRemotePath = "/public_html/._ftpdx_a.ftpdxold",
            State = UploadJournalState.OldStagedPending
        };
        var entryB = new UploadJournalEntry
        {
            Id = "p102-proc-b",
            ResourceKey = resKey,
            Host = host,
            Port = port,
            User = user,
            RemotePath = "/public_html/page_b.php",
            OldRemotePath = "/public_html/._ftpdx_b.ftpdxold",
            State = UploadJournalState.OldStagedPending
        };
        UploadRecoveryJournal.RegisterNewStrict(entryA);
        UploadRecoveryJournal.RegisterNewStrict(entryB);

        const string sharedCandidate = "/public_html/shared_target.php.20261208_210600.bak";
        // Phase 1: Process A reserves sharedCandidate ONLY in SecondaryRemotePath (OldRemotePath stays untouched!)
        Assert.True(UploadRecoveryJournal.TryReserveArchiveCandidatePathStrict(entryA, sharedCandidate));
        Assert.Equal("/public_html/._ftpdx_a.ftpdxold", entryA.OldRemotePath);
        Assert.Equal(sharedCandidate, entryA.SecondaryRemotePath);

        // Process B MUST be blocked atomically by the cross-process journal Mutex while Process A holds SecondaryRemotePath!
        Assert.False(UploadRecoveryJournal.TryReserveArchiveCandidatePathStrict(entryB, sharedCandidate));

        // End-to-end ResolveUniqueRemoteArchiveDestinationAsync for Process B with null in-process dictionary
        // MUST skip attempt 1 (held by Process A in recovery_journal.json), reserve attempt 2 in SecondaryRemotePath,
        // verify NotFound, and atomically commit attempt 2 into OldRemotePath + OldStagedPending!
        var dummyOps = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(200L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(10L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.NotFound),
            CheckArchiveTargetExistsAsync = (cand, _, _) =>
            {
                // During server check, candidate MUST be reserved in SecondaryRemotePath and NOT yet written to OldRemotePath!
                var midDiskB = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(e => e.Id == "p102-proc-b");
                Assert.Equal(cand, midDiskB.SecondaryRemotePath);
                Assert.Equal("/public_html/._ftpdx_b.ftpdxold", midDiskB.OldRemotePath);
                return Task.FromResult(RemoteFileExistence.NotFound);
            },
            RenameAsync = (_, _, _) => Task.CompletedTask,
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(200L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var cfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.RenameInPlace, BatchTimestampTag: "20261208_210600");
        string reservedByB = await FtpTransferEngine.ResolveUniqueRemoteArchiveDestinationAsync(
            entryB,
            "/public_html/shared_target.php",
            cfg,
            "20261208_210600",
            200L,
            dummyOps,
            reservedArchiveRemotePaths: null,
            CancellationToken.None);

        Assert.Equal("/public_html/shared_target.php.20261208_210600_2.bak", reservedByB);
        var diskEntries = UploadRecoveryJournal.LoadForResourceStrict(resKey);
        var diskA = diskEntries.Single(e => e.Id == "p102-proc-a");
        var diskB = diskEntries.Single(e => e.Id == "p102-proc-b");
        Assert.Equal(sharedCandidate, diskA.SecondaryRemotePath);
        Assert.Equal("/public_html/._ftpdx_a.ftpdxold", diskA.OldRemotePath);
        Assert.Equal(reservedByB, diskB.OldRemotePath);
        Assert.Equal("", diskB.SecondaryRemotePath);
        Assert.Equal(UploadJournalState.OldStagedPending, diskB.State);

        UploadRecoveryJournal.RemoveStrict("p102-proc-a");
        UploadRecoveryJournal.RemoveStrict("p102-proc-b");
    }

    [Fact]
    public async Task SafeUploadCore_RemoteArchivePreExistingTrashDir_NeverAssumesHiddenFileNotFoundOnEmptyListing()
    {
        // P2-03 (v0.8.1):
        // When the target trash directory ALREADY existed before this call (EnsureRemoteDirectoryAsync returns false),
        // archiving a hidden file (.htaccess) on a non-MLST server that returns an empty LIST MUST pass
        // isManagedTrash=false -> ClassifyRemoteListingEntriesForFile returns Unknown ->
        // ExecuteSafeUploadCoreAsync stops safely with CommitStateUnknown, 0 renames, and cleans TEMP!
        string upRoot = Path.Combine(_tempRoot, "v081_preexisting_trash_hidden");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, ".htaccess");
        File.WriteAllText(localSrc, "Deny from all", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        bool? observedTrustEmptyFlag = null;
        int renameCalls = 0;
        int tempDeletes = 0;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(13L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(13L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            // Pre-existing trash directory -> returns FALSE (NOT newly created!)
            EnsureRemoteDirectoryAsync = (_, _) => Task.FromResult(false),
            CheckArchiveTargetExistsAsync = (_, trustEmptyNewDir, _) =>
            {
                observedTrustEmptyFlag = trustEmptyNewDir;
                var verdict = FtpTransferEngine.ClassifyRemoteListingEntriesForFile(
                    Array.Empty<FtpListItem>(), ".htaccess", depth: 0, isManagedInternalTempFile: trustEmptyNewDir, supportsMlst: false);
                return Task.FromResult(verdict);
            },
            RenameAsync = (_, _, _) => { renameCalls++; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(13L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => { tempDeletes++; return Task.FromResult(true); }
        };

        var cfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash", "20261208_210600");
        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_v081_preexist", localSrc, "/public_html/.htaccess", 13, ops, null, _ => { }, CancellationToken.None, cfg));

        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex.Outcome);
        Assert.False(observedTrustEmptyFlag);
        Assert.Equal(0, renameCalls);
        Assert.Equal(1, tempDeletes);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public void RemoteArchive_MultibyteJapaneseLongFilenames_StayWithinUtf8ByteLimitAndAvoidTruncationCollision()
    {
        // P2-04 (v0.8.1):
        // Exact review example: 82 Japanese chars = 246 UTF-8 bytes (each char = 3 bytes).
        // Adding ".20261208_210600.bak" (20 bytes) would be 266 bytes > 255 bytes on Linux without UTF-8 byte truncation!
        string jp82A = new string('あ', 81) + "い"; // 82 chars, 246 UTF-8 bytes
        string jp82B = new string('あ', 81) + "う"; // 82 chars, 246 UTF-8 bytes (same 81-char prefix!)
        Assert.Equal(246, Encoding.UTF8.GetByteCount(jp82A));

        var renameCfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.RenameInPlace);
        string candA = FtpTransferEngine.BuildRemoteArchiveCandidatePath($"/public_html/{jp82A}", renameCfg, "20261208_210600_a1b2c3", 1);
        string candB = FtpTransferEngine.BuildRemoteArchiveCandidatePath($"/public_html/{jp82B}", renameCfg, "20261208_210600_a1b2c3", 1);
        string leafA = candA[(candA.LastIndexOf('/') + 1)..];
        string leafB = candB[(candB.LastIndexOf('/') + 1)..];

        Assert.True(Encoding.UTF8.GetByteCount(leafA) <= 240, $"UTF-8 bytes exceeded 240: {Encoding.UTF8.GetByteCount(leafA)}");
        Assert.True(Encoding.UTF8.GetByteCount(leafB) <= 240, $"UTF-8 bytes exceeded 240: {Encoding.UTF8.GetByteCount(leafB)}");
        Assert.EndsWith(".20261208_210600_a1b2c3.bak", leafA, StringComparison.Ordinal);
        // Truncation hash MUST prevent identical-prefix long Japanese filenames from colliding!
        Assert.NotEqual(leafA, leafB);

        // MoveToTrashDir attempt 1 & attempt 2 on 85-char Japanese filename + extension (259 bytes)
        string jpTrashA = new string('漢', 84) + "字.txt";
        string jpTrashB = new string('漢', 84) + "語.txt";
        var trashCfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash");
        string trashPathA1 = FtpTransferEngine.BuildRemoteArchiveCandidatePath($"/docs/{jpTrashA}", trashCfg, "20261208_210600_a1b2c3", 1);
        string trashPathA2 = FtpTransferEngine.BuildRemoteArchiveCandidatePath($"/docs/{jpTrashA}", trashCfg, "20261208_210600_a1b2c3", 2);
        string trashPathB1 = FtpTransferEngine.BuildRemoteArchiveCandidatePath($"/docs/{jpTrashB}", trashCfg, "20261208_210600_a1b2c3", 1);
        string tLeafA1 = trashPathA1[(trashPathA1.LastIndexOf('/') + 1)..];
        string tLeafA2 = trashPathA2[(trashPathA2.LastIndexOf('/') + 1)..];
        string tLeafB1 = trashPathB1[(trashPathB1.LastIndexOf('/') + 1)..];

        Assert.True(Encoding.UTF8.GetByteCount(tLeafA1) <= 240);
        Assert.True(Encoding.UTF8.GetByteCount(tLeafA2) <= 240);
        Assert.True(Encoding.UTF8.GetByteCount(tLeafB1) <= 240);
        Assert.EndsWith(".txt", tLeafA1, StringComparison.Ordinal);
        Assert.EndsWith("_2.txt", tLeafA2, StringComparison.Ordinal);
        Assert.NotEqual(tLeafA1, tLeafB1);

        // Surrogate-pair (4-byte UTF-8 emoji) truncation must never produce broken UTF-16 surrogates!
        string emojiLong = string.Concat(Enumerable.Repeat("🚀", 70)) + ".php"; // 284 UTF-8 bytes
        string emojiCand = FtpTransferEngine.BuildRemoteArchiveCandidatePath($"/web/{emojiLong}", renameCfg, "20261208_210600", 1);
        string emojiLeaf = emojiCand[(emojiCand.LastIndexOf('/') + 1)..];
        Assert.True(Encoding.UTF8.GetByteCount(emojiLeaf) <= 240);
        // Round-trip UTF-8 decode must match identically (no U+FFFD replacement chars!)
        string roundTripped = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(emojiLeaf));
        Assert.Equal(emojiLeaf, roundTripped);
    }

    [Fact]
    public void RemoteArchive_DefaultBatchTag_IncludesTimestampAndUniqueSuffix()
    {
        // P2-03 (v0.8.1): Default batch tag has yyyyMMdd_HHmmss_<6hex> format and is unique across calls
        string t1 = FtpTransferEngine.BuildRemoteArchiveBatchTag();
        string t2 = FtpTransferEngine.BuildRemoteArchiveBatchTag();
        Assert.Matches(@"^\d{8}_\d{6}_[0-9a-f]{6}$", t1);
        Assert.Matches(@"^\d{8}_\d{6}_[0-9a-f]{6}$", t2);
        Assert.NotEqual(t1, t2);
    }

    [Fact]
    public async Task RemoteArchive_CrashAfterReservationBeforeExistenceCheck_AutoRecoveryNeverRestoresExistingArchiveToMain()
    {
        // P1-01 (v0.8.2):
        // Simulate a hard crash right after TryReserveArchiveCandidatePathStrict (BEFORE CheckArchiveTargetExistsAsync
        // and BEFORE RenameAsync), where an unrelated older archive ALREADY exists at the reserved candidate path!
        // Case 1: MAIN still exists -> auto-recovery cleans TEMP and removes journal, NEVER touching the existing archive!
        // Case 2: MAIN vanished externally after crash -> auto-recovery MUST NOT rename the unrelated existing archive to MAIN
        //         and MUST NOT delete TEMP; it MUST protect TEMP under ManualReviewRequired!
        const string host = "ftp.example.com";
        const int port = 21;
        const string user = "u";
        string resKey = FtpTransferEngine.BuildResourceKey(host, port, user);
        const string unrelatedArchivePath = "/public_html/index.php.20261208_230000.bak";

        foreach (bool mainVanishedAfterCrash in new[] { false, true })
        {
            var crashedEntry = new UploadJournalEntry
            {
                Id = $"p101-crash-precheck-{mainVanishedAfterCrash}",
                ResourceKey = resKey,
                Host = host,
                Port = port,
                User = user,
                RemotePath = "/public_html/index.php",
                TempRemotePath = "/public_html/._ftpdx_t1.ftpdxtmp",
                OldRemotePath = "/public_html/._ftpdx_o1.ftpdxold",
                ExpectedNewSize = 100,
                State = UploadJournalState.TempUploaded
            };
            UploadRecoveryJournal.RegisterNewStrict(crashedEntry);

            // Phase 1 reservation succeeds in SecondaryRemotePath; process crashes BEFORE server existence check!
            Assert.True(UploadRecoveryJournal.TryReserveArchiveCandidatePathStrict(crashedEntry, unrelatedArchivePath));
            UploadRecoveryJournal.ReleaseClaimStrict(crashedEntry.Id);

            var persisted = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(e => e.Id == crashedEntry.Id);
            Assert.Equal(UploadJournalState.TempUploaded, persisted.State);
            Assert.Equal("/public_html/._ftpdx_o1.ftpdxold", persisted.OldRemotePath);
            Assert.Equal(unrelatedArchivePath, persisted.SecondaryRemotePath);

            int renameCalls = 0;
            var deletedPaths = new List<string>();
            var autoOps = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, _, _) =>
                {
                    if (p == crashedEntry.RemotePath)
                        return Task.FromResult(mainVanishedAfterCrash ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists);
                    if (p == crashedEntry.TempRemotePath)
                        return Task.FromResult(RemoteFileExistence.Exists);
                    if (p == unrelatedArchivePath)
                        return Task.FromResult(RemoteFileExistence.Exists); // Existing unrelated archive on server!
                    return Task.FromResult(RemoteFileExistence.NotFound); // ._ftpdx_o1.ftpdxold does NOT exist
                },
                GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(100L),
                DeleteFileAsync = (p, _) => { deletedPaths.Add(p); return Task.CompletedTask; },
                RenameAsync = (_, _, _) => { renameCalls++; return Task.CompletedTask; },
                EnsureRemoteFileDeletedStrictAsync = (p, _, _, _) => { deletedPaths.Add(p); return Task.CompletedTask; }
            };

            bool removed = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(persisted, autoOps, _ => { }, CancellationToken.None);

            // CRITICAL: NEVER rename unrelatedArchivePath to MAIN and NEVER delete unrelatedArchivePath!
            Assert.Equal(0, renameCalls);
            Assert.DoesNotContain(unrelatedArchivePath, deletedPaths);

            if (!mainVanishedAfterCrash)
            {
                Assert.True(removed);
                Assert.Contains(crashedEntry.TempRemotePath, deletedPaths);
                Assert.DoesNotContain(UploadRecoveryJournal.LoadForResourceStrict(resKey), e => e.Id == crashedEntry.Id);
            }
            else
            {
                Assert.False(removed);
                Assert.Empty(deletedPaths); // TEMP is preserved when MAIN is missing!
                var after = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(e => e.Id == crashedEntry.Id);
                Assert.Equal(UploadJournalState.ManualReviewRequired, after.State);
                UploadRecoveryJournal.RemoveStrict(crashedEntry.Id);
            }
        }
    }

    [Fact]
    public void RemoteArchive_SecurityConfirmation_IsolatedByServerPortUserAndCaseSensitiveTrashDir()
    {
        // P2-02 (v0.8.2):
        // Confirming /.ftpdx_trash or RenameInPlace on Server A MUST NOT carry over to:
        // - Server B (different host)
        // - Different port on Server A
        // - Different FTP account on Server A
        // - Case-different trash folder (/Private vs /private) on Server A!
        string rkServerA = FtpTransferEngine.BuildResourceKey("ftp-a.example.com", 21, "alice");
        string rkServerB = FtpTransferEngine.BuildResourceKey("ftp-b.example.com", 21, "alice");
        string rkDiffPort = FtpTransferEngine.BuildResourceKey("ftp-a.example.com", 2121, "alice");
        string rkDiffUser = FtpTransferEngine.BuildResourceKey("ftp-a.example.com", 21, "bob");

        var settings = new AppSettings();
        settings.AcknowledgedRemoteArchiveScopes.Add(
            FtpTransferEngine.BuildRemoteArchiveAckScopeKey(rkServerA, RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash"));
        settings.AcknowledgedRemoteArchiveScopes.Add(
            FtpTransferEngine.BuildRemoteArchiveAckScopeKey(rkServerA, RemoteOldFileArchiveMode.MoveToTrashDir, "/Private"));
        settings.AcknowledgedRemoteArchiveScopes.Add(
            FtpTransferEngine.BuildRemoteArchiveAckScopeKey(rkServerA, RemoteOldFileArchiveMode.RenameInPlace));

        // Round-trip through JSON serialization
        var rt = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;

        // Server A confirmed combinations -> no re-prompt
        Assert.False(FtpTransferEngine.RequiresRemoteArchiveSecurityConfirmation(
            rkServerA, RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash", rt.AcknowledgedRemoteArchiveScopes));
        Assert.False(FtpTransferEngine.RequiresRemoteArchiveSecurityConfirmation(
            rkServerA, RemoteOldFileArchiveMode.MoveToTrashDir, "/Private", rt.AcknowledgedRemoteArchiveScopes));
        Assert.False(FtpTransferEngine.RequiresRemoteArchiveSecurityConfirmation(
            rkServerA, RemoteOldFileArchiveMode.RenameInPlace, null, rt.AcknowledgedRemoteArchiveScopes));

        // Case-sensitive Linux path: /private MUST still require confirmation even though /Private was confirmed!
        Assert.True(FtpTransferEngine.RequiresRemoteArchiveSecurityConfirmation(
            rkServerA, RemoteOldFileArchiveMode.MoveToTrashDir, "/private", rt.AcknowledgedRemoteArchiveScopes));

        // Server B, different port, and different user MUST ALL require confirmation for BOTH modes!
        foreach (string otherRk in new[] { rkServerB, rkDiffPort, rkDiffUser })
        {
            Assert.True(FtpTransferEngine.RequiresRemoteArchiveSecurityConfirmation(
                otherRk, RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash", rt.AcknowledgedRemoteArchiveScopes));
            Assert.True(FtpTransferEngine.RequiresRemoteArchiveSecurityConfirmation(
                otherRk, RemoteOldFileArchiveMode.RenameInPlace, null, rt.AcknowledgedRemoteArchiveScopes));
        }
    }

    [Fact]
    public async Task RemoteArchive_SameBatchNewlyCreatedTrashDir_AllowsSecondHiddenFileWhilePreExistingTrashDirRemainsStrict()
    {
        // P2-03 (v0.8.2):
        // Part A: Same batch uploads /public_html/index.php (creates /.ftpdx_trash/<tag>/public_html) followed by
        //         /public_html/.htaccess on a non-MLST server whose LIST returns [index.php] (no dotfiles yet).
        //         With shared RemoteArchiveBatchContext, EnsureRemoteDirectoryAsync runs ONCE and BOTH files know
        //         the directory was newly created by this batch -> .htaccess succeeds cleanly!
        string upRoot = Path.Combine(_tempRoot, "v082_batch_trash_hidden");
        Directory.CreateDirectory(upRoot);
        string localIdx = Path.Combine(upRoot, "index.php");
        string localHt = Path.Combine(upRoot, ".htaccess");
        File.WriteAllText(localIdx, "NEW_IDX_10", new UTF8Encoding(false));
        File.WriteAllText(localHt, "NEW_HT_10!", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn.Host, conn.Port, conn.User);

        var batchCtxNew = new FtpTransferEngine.RemoteArchiveBatchContext();
        var cfgNew = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash", "20261208_231000_abc123");
        int mkdirCallsBatchA = 0;
        var movedToTrashBatchA = new List<string>();
        bool idxMoved = false;
        bool htMoved = false;

        FtpTransferEngine.SafeUploadRemoteOps MakeBatchOps(string targetRemote, Func<bool> isMoved, Action markMoved, bool preExistingDir, Action incMkdir, List<string> archivedFiles)
        {
            return new FtpTransferEngine.SafeUploadRemoteOps
            {
                GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(10L),
                UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
                VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(10L),
                CheckMainExistsAsync = (_, _) => Task.FromResult(isMoved() ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
                CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
                EnsureRemoteDirectoryAsync = (_, _) =>
                {
                    incMkdir();
                    // Simulate real server: if preExistingDir==true returns false; else returns true ONLY on 1st call!
                    return Task.FromResult(!preExistingDir && mkdirCallsBatchA == 1);
                },
                CheckArchiveTargetExistsAsync = (archRem, trustEmptyNewDir, _) =>
                {
                    string child = archRem[(archRem.LastIndexOf('/') + 1)..];
                    // Simulate non-MLST LIST containing files already archived in this folder (no dotfiles yet)
                    var listing = archivedFiles
                        .Select(f => new FtpListItem { Name = f[(f.LastIndexOf('/') + 1)..], Type = FtpObjectType.File, Size = 10 })
                        .ToArray();
                    var verdict = FtpTransferEngine.ClassifyRemoteListingEntriesForFile(
                        listing, child, depth: 0, isManagedInternalTempFile: trustEmptyNewDir, supportsMlst: false);
                    return Task.FromResult(verdict);
                },
                RenameAsync = (src, dst, _) =>
                {
                    if (src == targetRemote)
                    {
                        markMoved();
                        archivedFiles.Add(dst);
                    }
                    return Task.CompletedTask;
                },
                VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
                EnsureConnectedAsync = _ => Task.CompletedTask,
                GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(10L),
                ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
                DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
                TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
                IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
                TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
            };
        }

        // File 1: index.php creates trash dir
        var out1 = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess_v082_a1", localIdx, "/public_html/index.php", 10,
            MakeBatchOps("/public_html/index.php", () => idxMoved, () => idxMoved = true, preExistingDir: false, () => mkdirCallsBatchA++, movedToTrashBatchA),
            null, _ => { }, CancellationToken.None, cfgNew, batchCtxNew.ReservedArchiveRemotePaths, batchCtxNew);
        Assert.Equal(SafeUploadOutcome.Completed, out1);

        // File 2: .htaccess in the SAME batch reuses batchCtxNew -> succeeds even though LIST has [index.php] and no dotfiles!
        var out2 = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess_v082_a2", localHt, "/public_html/.htaccess", 10,
            MakeBatchOps("/public_html/.htaccess", () => htMoved, () => htMoved = true, preExistingDir: false, () => mkdirCallsBatchA++, movedToTrashBatchA),
            null, _ => { }, CancellationToken.None, cfgNew, batchCtxNew.ReservedArchiveRemotePaths, batchCtxNew);
        Assert.Equal(SafeUploadOutcome.Completed, out2);
        Assert.Equal(1, mkdirCallsBatchA); // Directory creation was checked/performed ONCE for the batch!
        Assert.Contains("/.ftpdx_trash/20261208_231000_abc123/public_html/index.php", movedToTrashBatchA);
        Assert.Contains("/.ftpdx_trash/20261208_231000_abc123/public_html/.htaccess", movedToTrashBatchA);

        // Part B: Pre-existing trash directory BEFORE batch starts -> File 1 succeeds, File 2 (.htaccess) MUST STILL fail closed with CommitStateUnknown!
        var batchCtxPre = new FtpTransferEngine.RemoteArchiveBatchContext();
        var cfgPre = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash", "20261208_231000_preexist");
        int mkdirCallsBatchB = 0;
        var movedToTrashBatchB = new List<string>();
        bool idxMovedB = false;
        bool htMovedB = false;

        var outB1 = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess_v082_b1", localIdx, "/public_html/index.php", 10,
            MakeBatchOps("/public_html/index.php", () => idxMovedB, () => idxMovedB = true, preExistingDir: true, () => mkdirCallsBatchB++, movedToTrashBatchB),
            null, _ => { }, CancellationToken.None, cfgPre, batchCtxPre.ReservedArchiveRemotePaths, batchCtxPre);
        Assert.Equal(SafeUploadOutcome.Completed, outB1);

        var exB2 = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_v082_b2", localHt, "/public_html/.htaccess", 10,
                MakeBatchOps("/public_html/.htaccess", () => htMovedB, () => htMovedB = true, preExistingDir: true, () => mkdirCallsBatchB++, movedToTrashBatchB),
                null, _ => { }, CancellationToken.None, cfgPre, batchCtxPre.ReservedArchiveRemotePaths, batchCtxPre));
        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, exB2.Outcome);
        Assert.False(htMovedB);
        Assert.Equal(1, mkdirCallsBatchB);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public void SftpKnownHostsStore_TofuAndMitmChangeDetection_WorksReliably()
    {
        // v0.9.0: SFTP host key TOFU verification + MITM change blocking + remove & re-trust
        SftpKnownHostsStore.DirectoryOverride = Path.Combine(_tempRoot, "sftp_known_hosts_test");
        const string fp1 = "SHA256:aaaa1111bbbb2222cccc3333dddd4444";
        const string fp2 = "SHA256:9999eeee8888ffff7777aaaa6666bbbb";

        // 1) Unknown host rejected when user declines prompt
        bool promptCalled = false;
        bool okDecline = SftpKnownHostsStore.VerifyOrTrust(
            "sftp.example.com", 22, "ssh-ed25519", fp1, allowUntrusted: false,
            info => { promptCalled = true; Assert.Equal(fp1, info.FingerprintSha256); return false; },
            out string rejectDecline);
        Assert.True(promptCalled);
        Assert.False(okDecline);
        Assert.NotEmpty(rejectDecline);
        Assert.Empty(SftpKnownHostsStore.GetAll());

        // 2) Unknown host accepted -> persisted and trusted on subsequent connections without prompting
        bool okAccept = SftpKnownHostsStore.VerifyOrTrust(
            "SFTP.Example.Com", 22, "ssh-ed25519", fp1, allowUntrusted: false,
            _ => true,
            out _);
        Assert.True(okAccept);
        Assert.Single(SftpKnownHostsStore.GetAll());

        int secondPromptCount = 0;
        bool okRepeat = SftpKnownHostsStore.VerifyOrTrust(
            "sftp.example.com", 22, "ssh-ed25519", fp1, allowUntrusted: false,
            _ => { secondPromptCount++; return false; },
            out _);
        Assert.True(okRepeat);
        Assert.Equal(0, secondPromptCount);

        // 3) Changed host key (MITM) MUST be rejected without trusting!
        bool okMitm = SftpKnownHostsStore.VerifyOrTrust(
            "sftp.example.com", 22, "ssh-ed25519", fp2, allowUntrusted: false,
            _ => true,
            out string rejectMitm);
        Assert.False(okMitm);
        Assert.Contains(fp1, rejectMitm);
        Assert.Contains(fp2, rejectMitm);

        // 4) After user removes old key, new key can be trusted cleanly
        Assert.True(SftpKnownHostsStore.Remove("sftp.example.com", 22));
        Assert.Empty(SftpKnownHostsStore.GetAll());
        bool okRetrust = SftpKnownHostsStore.VerifyOrTrust(
            "sftp.example.com", 22, "ssh-ed25519", fp2, allowUntrusted: false,
            _ => true,
            out _);
        Assert.True(okRetrust);
        Assert.Equal(fp2, SftpKnownHostsStore.GetAll()[0].FingerprintSha256);
    }

    [Fact]
    public void WebDavClient_UriConstructionAndPropfindXmlParsing_HandlesBasePathAndJapaneseNames()
    {
        // v0.9.0: WebDAV URI construction (HTTPS/HTTP, default/custom ports, basePath, URL encoding)
        Assert.Equal(
            "https://dav.example.com/remote.php/dav/files/alice/docs/%E8%A8%AD%E8%A8%88%E6%9B%B8.pdf",
            WebDavRemoteStorageClient.BuildWebDavUri("dav.example.com", 443, true, "/remote.php/dav/files/alice/", "/docs/設計書.pdf").AbsoluteUri);
        Assert.Equal(
            "http://192.168.1.10:8080/dav/sub/",
            WebDavRemoteStorageClient.BuildWebDavUri("http://192.168.1.10", 8080, false, "/dav", "/sub", trailingSlash: true).AbsoluteUri);

        // PROPFIND XML parsing (Nextcloud / Apache multi-status with mixed namespace prefixes)
        string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/remote.php/dav/files/alice/docs/</d:href>
                <d:propstat>
                  <d:prop>
                    <d:resourcetype><d:collection/></d:resourcetype>
                  </d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
              <d:response>
                <d:href>/remote.php/dav/files/alice/docs/sub/</d:href>
                <d:propstat>
                  <d:prop>
                    <d:resourcetype><d:collection/></d:resourcetype>
                    <d:getlastmodified>Tue, 08 Dec 2026 12:00:00 GMT</d:getlastmodified>
                  </d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
              <d:response>
                <d:href>/remote.php/dav/files/alice/docs/%E8%A8%AD%E8%A8%88%E6%9B%B8.pdf</d:href>
                <d:propstat>
                  <d:prop>
                    <d:resourcetype/>
                    <d:getcontentlength>4096</d:getcontentlength>
                    <d:getlastmodified>Tue, 08 Dec 2026 12:30:00 GMT</d:getlastmodified>
                  </d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
            </d:multistatus>
            """;

        var children = WebDavRemoteStorageClient.ParsePropfindXml(xml, "/remote.php/dav/files/alice", "/docs", includeSelf: false);
        Assert.Equal(2, children.Count);
        var dirItem = children.Single(x => x.Name == "sub");
        Assert.Equal(FtpObjectType.Directory, dirItem.Type);
        Assert.Equal("/docs/sub", dirItem.FullName);

        var fileItem = children.Single(x => x.Name == "設計書.pdf");
        Assert.Equal(FtpObjectType.File, fileItem.Type);
        Assert.Equal("/docs/設計書.pdf", fileItem.FullName);
        Assert.Equal(4096L, fileItem.Size);
        Assert.Equal(2026, fileItem.Modified.Year);
    }

    [Fact]
    public void S3SigV4AndXmlParsing_ProducesValidSignatureAndParsesBucketsAndObjectsV2()
    {
        // v0.9.0: AWS SigV4 official test vector (GET /test.txt from examplebucket.s3.amazonaws.com, us-east-1, 20130524T000000Z)
        var reqUri = new Uri("https://examplebucket.s3.amazonaws.com/test.txt");
        using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, reqUri);
        string auth = S3SigV4Signer.SignRequest(
            req,
            reqUri,
            accessKey: "AKIAIOSFODNN7EXAMPLE",
            secretKey: "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
            region: "us-east-1",
            payloadSha256Hex: S3SigV4Signer.EmptyPayloadSha256,
            utcNow: new DateTime(2013, 5, 24, 0, 0, 0, DateTimeKind.Utc),
            extraSignedHeaders: new Dictionary<string, string> { ["range"] = "bytes=0-9" });

        Assert.Equal(
            "AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request, SignedHeaders=host;range;x-amz-content-sha256;x-amz-date, Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41",
            auth);

        // Path-style vs virtual-hosted-style URI generation
        Assert.Equal(
            "https://my-bucket.s3.ap-northeast-1.amazonaws.com/dir/file.txt",
            S3RemoteStorageClient.BuildS3RequestUri("s3.ap-northeast-1.amazonaws.com", 443, true, "my-bucket", "dir/file.txt", forcePathStyle: false).AbsoluteUri);
        Assert.Equal(
            "http://127.0.0.1:9000/my-bucket/dir/file.txt",
            S3RemoteStorageClient.BuildS3RequestUri("127.0.0.1", 9000, false, "my-bucket", "dir/file.txt", forcePathStyle: false).AbsoluteUri);
        Assert.Equal(
            "https://s3.ap-northeast-1.amazonaws.com/my.dotted.bucket/a.txt",
            S3RemoteStorageClient.BuildS3RequestUri("s3.ap-northeast-1.amazonaws.com", 443, true, "my.dotted.bucket", "a.txt", forcePathStyle: false).AbsoluteUri);

        // Virtual path splitting (bucket configured vs root multi-bucket mode)
        Assert.Equal(("prod-bucket", "app/index.php"), S3RemoteStorageClient.SplitVirtualPath("/app/index.php", "prod-bucket"));
        Assert.Equal(("prod-bucket", "app/index.php"), S3RemoteStorageClient.SplitVirtualPath("/prod-bucket/app/index.php", ""));
        Assert.Equal(("prod-bucket", ""), S3RemoteStorageClient.SplitVirtualPath("/prod-bucket", ""));

        // ListBuckets XML parsing
        string bucketsXml = """
            <ListAllMyBucketsResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Buckets>
                <Bucket><Name>alpha-bucket</Name><CreationDate>2026-01-01T00:00:00.000Z</CreationDate></Bucket>
                <Bucket><Name>beta-bucket</Name><CreationDate>2026-06-15T10:20:30.000Z</CreationDate></Bucket>
              </Buckets>
            </ListAllMyBucketsResult>
            """;
        var buckets = S3RemoteStorageClient.ParseListBucketsXml(bucketsXml);
        Assert.Equal(2, buckets.Count);
        Assert.Equal("/alpha-bucket", buckets[0].FullName);
        Assert.Equal(FtpObjectType.Directory, buckets[0].Type);

        // ListObjectsV2 XML parsing (CommonPrefixes + Contents + skips folder marker + pagination token)
        string listV2Xml = """
            <ListBucketResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Name>alpha-bucket</Name>
              <IsTruncated>true</IsTruncated>
              <NextContinuationToken>tok_page2</NextContinuationToken>
              <CommonPrefixes><Prefix>app/assets/</Prefix></CommonPrefixes>
              <Contents><Key>app/</Key><Size>0</Size><LastModified>2026-12-08T00:00:00.000Z</LastModified></Contents>
              <Contents><Key>app/index.php</Key><Size>1234</Size><LastModified>2026-12-08T01:02:03.000Z</LastModified></Contents>
            </ListBucketResult>
            """;
        var (objs, isTrunc, nextTok) = S3RemoteStorageClient.ParseListObjectsV2Xml(listV2Xml, "alpha-bucket", "app/", includeBucketInFullName: false);
        Assert.True(isTrunc);
        Assert.Equal("tok_page2", nextTok);
        Assert.Equal(2, objs.Count);
        Assert.Equal("/app/assets", objs.Single(x => x.Name == "assets").FullName);
        Assert.Equal(FtpObjectType.Directory, objs.Single(x => x.Name == "assets").Type);
        Assert.Equal("/app/index.php", objs.Single(x => x.Name == "index.php").FullName);
        Assert.Equal(1234L, objs.Single(x => x.Name == "index.php").Size);
    }

    [Fact]
    public void MultiProtocol_ResourceKeysAndRecoveryJournal_IsolateFtpSftpWebDavAndS3Cleanly()
    {
        // v0.9.0: Same host/user across FTP, SFTP, WebDAV (different base paths), and S3 (different buckets) MUST have distinct ResourceKeys!
        var ftpInfo = new FtpConnectionInfo("storage.example.com", 21, "alice", "pw", EncryptionOption.ExplicitFtps);
        var sftpInfo = new FtpConnectionInfo("storage.example.com", 22, "alice", "pw", EncryptionOption.Sftp);
        var davInfoA = new FtpConnectionInfo("storage.example.com", 443, "alice", "pw", EncryptionOption.WebDavHttps, WebDavBasePath: "/davA");
        var davInfoB = new FtpConnectionInfo("storage.example.com", 443, "alice", "pw", EncryptionOption.WebDavHttps, WebDavBasePath: "/davB");
        var s3InfoA = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA1", "sec", EncryptionOption.AmazonS3, S3Bucket: "bucket-a", S3Region: "ap-northeast-1");
        var s3InfoB = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA1", "sec", EncryptionOption.AmazonS3, S3Bucket: "bucket-b", S3Region: "ap-northeast-1");

        var siteKeys = new[]
        {
            FtpTransferEngine.BuildSiteKey(ftpInfo),
            FtpTransferEngine.BuildSiteKey(sftpInfo),
            FtpTransferEngine.BuildSiteKey(davInfoA),
            FtpTransferEngine.BuildSiteKey(davInfoB),
            FtpTransferEngine.BuildSiteKey(s3InfoA),
            FtpTransferEngine.BuildSiteKey(s3InfoB)
        };
        Assert.Equal(6, siteKeys.Distinct(StringComparer.Ordinal).Count());

        var keys = new[]
        {
            FtpTransferEngine.BuildResourceKey(ftpInfo),
            FtpTransferEngine.BuildResourceKey(sftpInfo),
            FtpTransferEngine.BuildResourceKey(davInfoA),
            FtpTransferEngine.BuildResourceKey(davInfoB),
            FtpTransferEngine.BuildResourceKey(s3InfoA),
            FtpTransferEngine.BuildResourceKey(s3InfoB)
        };
        // P1-02 (v0.9.1): FTP / SFTP / WebDAV / S3 are distinct, while same WebDAV/S3 server shares ResourceKey
        // and distinguishes different basePaths/buckets via ToCanonicalRemotePath!
        Assert.Equal(4, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(keys[2], keys[3]);
        Assert.Equal(keys[4], keys[5]);
        Assert.NotEqual(
            FtpTransferEngine.ToCanonicalRemotePath(davInfoA, "/app/config.php"),
            FtpTransferEngine.ToCanonicalRemotePath(davInfoB, "/app/config.php"));
        Assert.NotEqual(
            FtpTransferEngine.ToCanonicalRemotePath(s3InfoA, "/app/config.json"),
            FtpTransferEngine.ToCanonicalRemotePath(s3InfoB, "/app/config.json"));
        Assert.Equal("storage.example.com|21|alice", keys[0]); // FTP key stays 100% backwards-compatible!
        Assert.Equal("storage.example.com|21|alice|2", FtpTransferEngine.BuildSiteKey(ftpInfo));
        Assert.StartsWith("sftp:", keys[1]);
        Assert.StartsWith("webdav:", keys[2]);
        Assert.StartsWith("s3:", keys[4]);

        // Recovery journal preserves protocol-prefixed ResourceKey and isolates locks between SFTP and S3!
        var sftpEntry = new UploadJournalEntry
        {
            Id = "v090-sftp-entry",
            ResourceKey = keys[1],
            Host = sftpInfo.Host,
            Port = sftpInfo.Port,
            User = sftpInfo.User,
            RemotePath = "/app/config.php",
            State = UploadJournalState.ManualReviewRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(sftpEntry);
        Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(keys[1]));
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(keys[0]));
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(keys[4]));
        UploadRecoveryJournal.RemoveStrict(sftpEntry.Id);
    }

    [Fact]
    public void MultiProtocol_BookmarkPersistenceAndDefaultPorts_RoundTripsEncryptedCredentialsAndBackwardCompat()
    {
        // v0.9.0: Default port helpers
        Assert.Equal(21, EncryptionOption.Auto.GetDefaultPort());
        Assert.Equal(990, EncryptionOption.ImplicitFtps.GetDefaultPort());
        Assert.Equal(22, EncryptionOption.Sftp.GetDefaultPort());
        Assert.Equal(443, EncryptionOption.WebDavHttps.GetDefaultPort());
        Assert.Equal(80, EncryptionOption.WebDavHttp.GetDefaultPort());
        Assert.Equal(443, EncryptionOption.AmazonS3.GetDefaultPort(s3UseHttp: false));
        Assert.Equal(80, EncryptionOption.AmazonS3.GetDefaultPort(s3UseHttp: true));

        // Legacy v0.8.2 bookmark JSON deserializes cleanly with safe defaults
        string legacyBmJson = """{"Name":"LegacyFTP","Host":"ftp.example.com","Port":21,"User":"u","Encryption":2}""";
        var legacyBm = JsonSerializer.Deserialize<FtpBookmark>(legacyBmJson)!;
        Assert.Equal(EncryptionOption.ExplicitFtps, legacyBm.Encryption);
        Assert.Equal("/", legacyBm.WebDavBasePath);
        Assert.Equal("ap-northeast-1", legacyBm.S3Region);
        Assert.Equal("", legacyBm.SftpPrivateKeyPath);

        // S3 bookmark encrypts Secret Key and Session Token via DPAPI on Windows
        var s3Bm = new FtpBookmark
        {
            Name = "ProdS3",
            Host = "s3.ap-northeast-1.amazonaws.com",
            Port = 443,
            User = "AKIA_TEST",
            Encryption = EncryptionOption.AmazonS3,
            S3Bucket = "my-prod-bucket",
            S3Region = "ap-northeast-1",
            S3ForcePathStyle = true,
            S3UseHttp = false
        };
        s3Bm.Password = "SUPER_SECRET_KEY";
        s3Bm.S3SessionToken = "TEMP_STS_TOKEN_123";

        string savedJson = JsonSerializer.Serialize(s3Bm);
        Assert.DoesNotContain("SUPER_SECRET_KEY", savedJson);
        Assert.DoesNotContain("TEMP_STS_TOKEN_123", savedJson);

        var loadedS3 = JsonSerializer.Deserialize<FtpBookmark>(savedJson)!;
        Assert.Equal(EncryptionOption.AmazonS3, loadedS3.Encryption);
        Assert.Equal("my-prod-bucket", loadedS3.S3Bucket);
        Assert.True(loadedS3.S3ForcePathStyle);
        Assert.Equal("SUPER_SECRET_KEY", loadedS3.Password);
        Assert.Equal("TEMP_STS_TOKEN_123", loadedS3.S3SessionToken);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_StopsImmediatelyOnRemoteAuthenticationAndProtocolRejectionExceptions()
    {
        // v0.9.0: RemoteAuthenticationException -> IsAuthFatal=true on attempt 1; RemoteProtocolRejectionException -> no retry!
        await using var engine = new FtpTransferEngine();

        int authAttempts = 0;
        var (okAuth, errAuth, isAuthFatal) = await engine.ExecuteWithRetryAsync(
            _ => { authAttempts++; throw new RemoteAuthenticationException("401 InvalidAccessKeyId"); },
            _ => Task.CompletedTask,
            "/secret.bin",
            _ => { },
            CancellationToken.None);
        Assert.False(okAuth);
        Assert.True(isAuthFatal);
        Assert.Equal(1, authAttempts);
        Assert.Contains("401", errAuth);

        int rejAttempts = 0;
        var (okRej, _, isRejAuthFatal) = await engine.ExecuteWithRetryAsync(
            _ => { rejAttempts++; throw new RemoteProtocolRejectionException("403", "AccessDenied"); },
            _ => Task.CompletedTask,
            "/forbidden.bin",
            _ => { },
            CancellationToken.None);
        Assert.False(okRej);
        Assert.False(isRejAuthFatal);
        Assert.Equal(1, rejAttempts);
    }

    [Fact]
    public void S3SigV4_SpecialCharsAndJapaneseKeys_UsesExactCanonicalPathMatchingWireEncoding()
    {
        // v0.9.0 audit fix: Keys containing parens, exclamation, apostrophe, asterisk, spaces, and Japanese
        // MUST use exact AwsUrlEncode canonical path rather than .NET Uri.AbsolutePath normalization!
        var (uri, canonicalPath) = S3RemoteStorageClient.BuildS3RequestTarget(
            "s3.ap-northeast-1.amazonaws.com", 443, true, "my-bucket", "docs/photo (1)!*' 設計書.jpg", forcePathStyle: false);

        Assert.Equal("/docs/photo%20%281%29%21%2A%27%20%E8%A8%AD%E8%A8%88%E6%9B%B8.jpg", canonicalPath);
        Assert.Equal("my-bucket.s3.ap-northeast-1.amazonaws.com", uri.Host);

        using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, uri);
        string auth1 = S3SigV4Signer.SignRequest(
            req, uri, "AKIA_TEST", "SECRET_TEST", "ap-northeast-1", S3SigV4Signer.EmptyPayloadSha256,
            new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc), canonicalUriOverride: canonicalPath);
        Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIA_TEST/20261209/ap-northeast-1/s3/aws4_request", auth1);
    }

    [Fact]
    public void MultiProtocol_HostNormalization_StripsEmbeddedSchemePortAndPathCleanly()
    {
        // v0.9.0 audit fix: Pasting full URLs with embedded port/path must never produce broken double-port URIs!
        Assert.Equal("127.0.0.1", S3RemoteStorageClient.NormalizeEndpointHost("http://127.0.0.1:9000/my-bucket"));
        Assert.Equal("dav.example.com", WebDavRemoteStorageClient.NormalizeHostOnly("https://dav.example.com:8443/remote.php/dav"));
        Assert.Equal("minio.local", S3RemoteStorageClient.NormalizeEndpointHost("minio.local:9000"));

        var s3Uri = S3RemoteStorageClient.BuildS3RequestUri("http://127.0.0.1:9000/", 9000, false, "bucket", "a.txt", forcePathStyle: true);
        Assert.Equal("http://127.0.0.1:9000/bucket/a.txt", s3Uri.AbsoluteUri);

        var davUri = WebDavRemoteStorageClient.BuildWebDavUri("https://dav.example.com:8443/old", 8443, true, "/dav", "/file.txt");
        Assert.Equal("https://dav.example.com:8443/dav/file.txt", davUri.AbsoluteUri);
    }

    [Fact]
    public void WebDavPropfindXml_IgnoresOutOfScopeParentOrSiblingHrefs()
    {
        // v0.9.0 audit fix: Malformed WebDAV responses containing parent or sibling hrefs MUST NOT leak into child listings!
        string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response><d:href>/dav/docs/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
              <d:response><d:href>/dav/other/secret.txt</d:href><d:propstat><d:prop><d:resourcetype/><d:getcontentlength>99</d:getcontentlength></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
              <d:response><d:href>/dav/docs/valid.txt</d:href><d:propstat><d:prop><d:resourcetype/><d:getcontentlength>42</d:getcontentlength></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
            </d:multistatus>
            """;
        var children = WebDavRemoteStorageClient.ParsePropfindXml(xml, "/dav", "/docs", includeSelf: false);
        Assert.Single(children);
        Assert.Equal("valid.txt", children[0].Name);
        Assert.Equal("/docs/valid.txt", children[0].FullName);
    }

    [Fact]
    public void SftpKnownHostsStore_FormatOpenSshSha256Fingerprint_MatchesStandardBase64NoPaddingFormat()
    {
        // v0.9.0 audit fix: Version-independent OpenSSH SHA-256 fingerprint format (SHA256:<base64 without '='>)
        byte[] sampleKey = Encoding.UTF8.GetBytes("ssh-ed25519-sample-host-key-bytes");
        string fp = SftpKnownHostsStore.FormatOpenSshSha256Fingerprint(sampleKey);
        Assert.StartsWith("SHA256:", fp);
        Assert.DoesNotContain("=", fp);
        Assert.Equal(7 + 43, fp.Length); // "SHA256:" + 43 unpadded base64 chars for 32-byte SHA-256
    }

    [Fact]
    public void S3Rename_DistinguishesFileAndVirtualFolderStrictly_AndRejectsAmbiguousCoexistence()
    {
        // P1-01 (v0.9.1): S3 object "report" and virtual folder "report/" can coexist!
        // - Explicitly renaming folder (requestedIsDirectory: true) MUST target folder even when object "report" exists!
        Assert.True(S3RemoteStorageClient.ResolveS3RenameTargetIsDirectory(
            requestedIsDirectory: true, hasSingleObject: true, hasVirtualFolderPrefix: true, "/report"));

        // - Explicitly renaming file (requestedIsDirectory: false) MUST target file only!
        Assert.False(S3RemoteStorageClient.ResolveS3RenameTargetIsDirectory(
            requestedIsDirectory: false, hasSingleObject: true, hasVirtualFolderPrefix: true, "/report"));

        // - Explicitly renaming file when only folder exists MUST fail 404 (never fall back to moving folder!)
        var exNotFound = Assert.Throws<RemoteProtocolRejectionException>(() =>
            S3RemoteStorageClient.ResolveS3RenameTargetIsDirectory(
                requestedIsDirectory: false, hasSingleObject: false, hasVirtualFolderPrefix: true, "/report"));
        Assert.Equal("404", exNotFound.StatusCode);

        // - Unspecified kind (null) when BOTH object and virtual folder exist MUST fail closed with 409!
        var exAmbig = Assert.Throws<RemoteProtocolRejectionException>(() =>
            S3RemoteStorageClient.ResolveS3RenameTargetIsDirectory(
                requestedIsDirectory: null, hasSingleObject: true, hasVirtualFolderPrefix: true, "/report"));
        Assert.Equal("409", exAmbig.StatusCode);
    }

    [Fact]
    public void MultiProtocol_SamePhysicalFileAcrossDifferentS3BucketOrWebDavBasePath_SharesRecoveryAndExclusion()
    {
        // P1-02 (v0.9.1):
        // 1) S3: Bucket-pinned ("prod" + "/app/config.json") vs Root multi-bucket ("" + "/prod/app/config.json")
        var s3Pinned = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA1", "sec", EncryptionOption.AmazonS3, S3Bucket: "prod", S3Region: "ap-northeast-1");
        var s3Root = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA1", "sec", EncryptionOption.AmazonS3, S3Bucket: "", S3Region: "ap-northeast-1");

        Assert.Equal(FtpTransferEngine.BuildResourceKey(s3Pinned), FtpTransferEngine.BuildResourceKey(s3Root));
        Assert.NotEqual(FtpTransferEngine.BuildSiteKey(s3Pinned), FtpTransferEngine.BuildSiteKey(s3Root));

        string s3CanonA = FtpTransferEngine.ToCanonicalRemotePath(s3Pinned, "/app/config.json");
        string s3CanonB = FtpTransferEngine.ToCanonicalRemotePath(s3Root, "/prod/app/config.json");
        Assert.Equal("/prod/app/config.json", s3CanonA);
        Assert.Equal(s3CanonA, s3CanonB);

        Assert.True(FtpTransferEngine.TryToVirtualRemotePath(s3Pinned, s3CanonB, out string virtPinned));
        Assert.Equal("/app/config.json", virtPinned);
        Assert.True(FtpTransferEngine.TryToVirtualRemotePath(s3Root, s3CanonA, out string virtRoot));
        Assert.Equal("/prod/app/config.json", virtRoot);

        // Unrelated bucket ("staging") is cleanly out of scope for s3Pinned!
        Assert.False(FtpTransferEngine.TryToVirtualRemotePath(s3Pinned, "/staging/app/config.json", out _));

        // Register recovery entry via s3Pinned -> MUST block s3Root on /prod/app/config.json!
        string s3ResKey = FtpTransferEngine.BuildResourceKey(s3Pinned);
        var entryS3 = new UploadJournalEntry
        {
            Id = "p102-s3-cross-mode",
            ResourceKey = s3ResKey,
            SiteKey = FtpTransferEngine.BuildSiteKey(s3Pinned),
            Host = s3Pinned.Host,
            Port = s3Pinned.Port,
            User = s3Pinned.User,
            RemotePath = s3CanonA,
            State = UploadJournalState.ManualReviewRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entryS3);
        Assert.NotNull(UploadRecoveryJournal.FindBlockingEntryForResourcePath(FtpTransferEngine.BuildResourceKey(s3Root), s3CanonB));
        UploadRecoveryJournal.RemoveStrict(entryS3.Id);

        // 2) WebDAV: basePath="/dav" + "/app/config.php" vs basePath="/dav/app" + "/config.php"
        var davA = new FtpConnectionInfo("dav.example.com", 443, "alice", "pw", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav");
        var davB = new FtpConnectionInfo("dav.example.com", 443, "alice", "pw", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav/app");

        Assert.Equal(FtpTransferEngine.BuildResourceKey(davA), FtpTransferEngine.BuildResourceKey(davB));
        Assert.NotEqual(FtpTransferEngine.BuildSiteKey(davA), FtpTransferEngine.BuildSiteKey(davB));

        string davCanonA = FtpTransferEngine.ToCanonicalRemotePath(davA, "/app/config.php");
        string davCanonB = FtpTransferEngine.ToCanonicalRemotePath(davB, "/config.php");
        Assert.Equal("/dav/app/config.php", davCanonA);
        Assert.Equal(davCanonA, davCanonB);

        Assert.True(FtpTransferEngine.TryToVirtualRemotePath(davB, davCanonA, out string virtDavB));
        Assert.Equal("/config.php", virtDavB);
        Assert.False(FtpTransferEngine.TryToVirtualRemotePath(davB, "/dav/other/file.php", out _));
    }

    [Fact]
    public async Task S3CopySucceededDeleteFailed_NeverMisclassifiedAsUnswappedAndParsesCopyObjectXmlStrictly()
    {
        // P2-03 (v0.9.1):
        // Part A: Structured CopyObject XML validation
        var (okGood, etagGood, _) = S3RemoteStorageClient.ParseCopyObjectResultXml(
            """<CopyObjectResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><ETag>"9b2cf535f27731c974343645a3985328"</ETag></CopyObjectResult>""");
        Assert.True(okGood);
        Assert.Equal("9b2cf535f27731c974343645a3985328", etagGood);

        var (okErr, _, errMsg) = S3RemoteStorageClient.ParseCopyObjectResultXml(
            """<Error><Code>InternalError</Code><Message>Copy failed midway</Message></Error>""");
        Assert.False(okErr);
        Assert.Contains("InternalError", errMsg);

        // Part B: Direct swap on S3 throws RemoteRenameCopySucceededDeleteFailedException (MAIN already copied, TEMP delete failed) ->
        // MUST NOT fall back to old-file staging, MUST attempt temp cleanup, and if cleanup still fails, record TempPendingCleanup!
        string upRoot = Path.Combine(_tempRoot, "p203_s3_copy_del");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "app.json");
        File.WriteAllText(localSrc, "NEW_S3_DATA", new UTF8Encoding(false));
        var s3Conn = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA1", "sec", EncryptionOption.AmazonS3, S3Bucket: "prod", S3Region: "ap-northeast-1");
        string s3ResKey = FtpTransferEngine.BuildResourceKey(s3Conn);

        int renameCalls = 0;
        int tempDeleteAttempts = 0;
        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(50L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            RenameAsync = (src, dst, _) =>
            {
                renameCalls++;
                throw new RemoteRenameCopySucceededDeleteFailedException(src, dst, 11L, "Simulated S3 delete failure after verified copy");
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => throw new InvalidOperationException("Should not treat verified copy as ambiguous!"),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(50L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => { tempDeleteAttempts++; return Task.FromResult(false); }
        };

        var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            s3Conn, "sess_p203_s3", localSrc, "/app.json", 11, ops, null, _ => { }, CancellationToken.None);

        Assert.Equal(SafeUploadOutcome.Completed, outcome);
        Assert.Equal(1, renameCalls); // NEVER fell back to old-file staging!
        Assert.Equal(1, tempDeleteAttempts);
        var journalEntries = UploadRecoveryJournal.LoadForResourceStrict(s3ResKey);
        Assert.Single(journalEntries);
        Assert.Equal(UploadJournalState.TempPendingCleanup, journalEntries[0].State);
        Assert.Equal("/prod/app.json", journalEntries[0].RemotePath);
        UploadRecoveryJournal.RemoveStrict(journalEntries[0].Id);
    }

    [Fact]
    public void WebDav_MultiStatus207PartialFailureAndMissingPropstat_AreRejectedOrMarkedUnknownStrictly()
    {
        // P2-04 (v0.9.1):
        // 1) 207 Multi-Status containing 403 Forbidden or 423 Locked MUST throw RemoteProtocolRejectionException!
        string partialFailXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/dir/file1.txt</d:href>
                <d:status>HTTP/1.1 200 OK</d:status>
              </d:response>
              <d:response>
                <d:href>/dav/dir/file2.txt</d:href>
                <d:status>HTTP/1.1 423 Locked</d:status>
              </d:response>
            </d:multistatus>
            """;
        var rejEx = Assert.Throws<RemoteProtocolRejectionException>(() =>
            WebDavRemoteStorageClient.ValidateMultiStatusMutationResponse(partialFailXml, "DELETE /dir"));
        Assert.Equal("423", rejEx.StatusCode);

        // 2) PROPFIND with only 404 propstat MUST NOT fall back to non-200 prop and fabricate a file!
        string only404PropstatXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/missing.txt</d:href>
                <d:propstat>
                  <d:prop><d:resourcetype/><d:getcontentlength/></d:prop>
                  <d:status>HTTP/1.1 404 Not Found</d:status>
                </d:propstat>
              </d:response>
            </d:multistatus>
            """;
        var detailed404 = WebDavRemoteStorageClient.ParsePropfindDetailedXml(only404PropstatXml, "/dav", "/missing.txt", includeSelf: true);
        Assert.Single(detailed404);
        Assert.Equal(404, detailed404[0].ResponseStatusCode);
        Assert.False(detailed404[0].HasKnownResourceType);
        Assert.False(detailed404[0].IsResourceNotFound);
        Assert.Equal(RemoteFileExistence.Unknown, WebDavRemoteStorageClient.ClassifySinglePropfindFileExistence(detailed404[0]));
        Assert.Equal(RemoteDirectoryExistence.Unknown, WebDavRemoteStorageClient.ClassifySinglePropfindDirectoryExistence(detailed404[0]));

        // 3) PROPFIND 200 OK missing resourcetype & getcontentlength MUST mark HasKnownResourceType=false & HasKnownContentLength=false (NOT 0-byte regular file!)
        string missingAttrsXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/opaque</d:href>
                <d:propstat>
                  <d:prop><d:getlastmodified>Tue, 08 Dec 2026 12:00:00 GMT</d:getlastmodified></d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
            </d:multistatus>
            """;
        var detailedOpaque = WebDavRemoteStorageClient.ParsePropfindDetailedXml(missingAttrsXml, "/dav", "/opaque", includeSelf: true);
        Assert.Single(detailedOpaque);
        Assert.True(detailedOpaque[0].IsExactRequestedSelf);
        Assert.False(detailedOpaque[0].HasKnownResourceType);
        Assert.False(detailedOpaque[0].HasKnownContentLength);
        Assert.Equal(-1L, detailedOpaque[0].ListItem.Size);
    }

    [Fact]
    public void SftpKnownHostsStore_CorruptStoreFailsClosedAndConcurrentRegistrationNeverOverwritesExistingKey()
    {
        // P2-05 (v0.9.1):
        string dir = Path.Combine(_tempRoot, "p205_sftp_store");
        Directory.CreateDirectory(dir);
        SftpKnownHostsStore.DirectoryOverride = dir;

        // 1) Corrupt JSON store MUST NOT silently behave like an empty store!
        File.WriteAllText(SftpKnownHostsStore.FilePath, "{ CORRUPT_JSON !!!", new UTF8Encoding(false));
        bool promptCalledOnCorrupt = false;
        bool okCorrupt = SftpKnownHostsStore.VerifyOrTrust(
            "sftp.example.com", 22, "ssh-ed25519", "SHA256:aaa", allowUntrusted: false,
            _ => { promptCalledOnCorrupt = true; return true; },
            out string corruptReason);
        Assert.False(okCorrupt);
        Assert.False(promptCalledOnCorrupt); // Never treat corrupt store as first-time TOFU!
        Assert.NotEmpty(corruptReason);

        // 2) Concurrent first-time registration race: Process A registers key1 while Process B is confirming key2 ->
        //    TryTrustIfUnchanged MUST reject key2 and preserve key1!
        File.Delete(SftpKnownHostsStore.FilePath);
        const string key1 = "SHA256:FIRST_PROC_KEY_111";
        const string key2 = "SHA256:SECOND_PROC_MITM_222";

        bool okRace = SftpKnownHostsStore.VerifyOrTrust(
            "race.example.com", 22, "ssh-ed25519", key2, allowUntrusted: false,
            _ =>
            {
                // Simulate Process A winning the race and trusting key1 while Process B's dialog is open!
                SftpKnownHostsStore.Trust("race.example.com", 22, "ssh-ed25519", key1);
                return true;
            },
            out string raceReason);

        Assert.False(okRace);
        Assert.Contains(key1, raceReason);
        Assert.Contains(key2, raceReason);
        Assert.Equal(key1, SftpKnownHostsStore.GetAll().Single().FingerprintSha256);
    }

    [Fact]
    public void WebDavAuth_NeverEnablesPreemptiveBasicAfterDigestOrSuccessResponse()
    {
        // P2-06 (v0.9.1):
        // - 200 OK / 207 Multi-Status (even with NO WWW-Authenticate header, e.g. after Digest auth succeeded) -> MUST NOT enable Basic!
        Assert.False(WebDavRemoteStorageClient.ShouldEnablePreemptiveBasicAuth(
            System.Net.HttpStatusCode.OK, Array.Empty<string>(), hasCredentials: true));
        Assert.False(WebDavRemoteStorageClient.ShouldEnablePreemptiveBasicAuth(
            (System.Net.HttpStatusCode)207, Array.Empty<string>(), hasCredentials: true));

        // - 401 offering Digest (or Basic+Digest) -> MUST NOT enable preemptive Basic!
        Assert.False(WebDavRemoteStorageClient.ShouldEnablePreemptiveBasicAuth(
            System.Net.HttpStatusCode.Unauthorized, new[] { "Digest" }, hasCredentials: true));
        Assert.False(WebDavRemoteStorageClient.ShouldEnablePreemptiveBasicAuth(
            System.Net.HttpStatusCode.Unauthorized, new[] { "Basic", "Digest" }, hasCredentials: true));

        // - 401 offering ONLY Basic with credentials -> enables preemptive Basic
        Assert.True(WebDavRemoteStorageClient.ShouldEnablePreemptiveBasicAuth(
            System.Net.HttpStatusCode.Unauthorized, new[] { "Basic" }, hasCredentials: true));
    }

    [Fact]
    public void FfftpIniMigrator_ExportToIni_ExcludesNonFtpProtocolsAndReportsSkippedBookmarks()
    {
        // P2-07 (v0.9.1):
        string iniPath = Path.Combine(_tempRoot, "p207_mixed_export.ini");
        var mixed = new List<FtpBookmark>
        {
            new() { Name = "MyFTP", Host = "ftp.example.com", Port = 21, User = "u", Encryption = EncryptionOption.ExplicitFtps },
            new() { Name = "MySFTP", Host = "sftp.example.com", Port = 22, User = "u", Encryption = EncryptionOption.Sftp, SftpPrivateKeyPath = @"C:\keys\id_ed25519" },
            new() { Name = "MyWebDAV", Host = "dav.example.com", Port = 443, User = "u", Encryption = EncryptionOption.WebDavHttps, WebDavBasePath = "/dav" },
            new() { Name = "MyS3", Host = "s3.ap-northeast-1.amazonaws.com", Port = 443, User = "AKIA", Encryption = EncryptionOption.AmazonS3, S3Bucket = "prod" }
        };

        var res = FfftpIniMigrator.ExportToIni(iniPath, mixed, includePasswords: false);
        Assert.Equal(1, res.ExportedCount);
        Assert.Equal(3, res.SkippedNonFtpCount);
        Assert.Equal(3, res.SkippedBookmarkNames.Count);

        var reimported = FfftpIniMigrator.ImportFromIni(iniPath);
        Assert.Single(reimported.Bookmarks);
        Assert.Equal("MyFTP", reimported.Bookmarks[0].Name);
        Assert.Equal(EncryptionOption.ExplicitFtps, reimported.Bookmarks[0].Encryption);

        // Exporting ONLY non-FTP bookmarks MUST throw InvalidOperationException rather than silently converting to FTP Auto!
        string onlyNonFtpPath = Path.Combine(_tempRoot, "p207_non_ftp_only.ini");
        Assert.Throws<InvalidOperationException>(() =>
            FfftpIniMigrator.ExportToIni(onlyNonFtpPath, mixed.Skip(1).ToList(), includePasswords: false));
        Assert.False(File.Exists(onlyNonFtpPath));
    }

    [Fact]
    public void S3Keys_ConsecutiveSlashesAndDotSegments_AreNeverSilentlyMergedOrConverted()
    {
        // P2-08 (v0.9.1):
        // 1) SplitVirtualPath explicitly rejects keys with "//" or ".." segments instead of silently collapsing them
        Assert.Throws<RemoteProtocolRejectionException>(() =>
            S3RemoteStorageClient.SplitVirtualPath("/data//file.csv", "prod"));
        Assert.Throws<RemoteProtocolRejectionException>(() =>
            S3RemoteStorageClient.SplitVirtualPath("/data/../secret.csv", "prod"));

        // 2) ParseListObjectsV2Xml MUST NOT turn "data//" into "data" via TrimEnd('/')!
        string xml = """
            <ListBucketResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Name>prod</Name>
              <IsTruncated>false</IsTruncated>
              <CommonPrefixes><Prefix>data/</Prefix></CommonPrefixes>
              <CommonPrefixes><Prefix>data//</Prefix></CommonPrefixes>
              <Contents><Key>data//hidden.csv</Key><Size>12</Size><LastModified>2026-12-09T00:00:00.000Z</LastModified></Contents>
              <Contents><Key>normal.csv</Key><Size>34</Size><LastModified>2026-12-09T00:00:00.000Z</LastModified></Contents>
            </ListBucketResult>
            """;
        var (items, _, _) = S3RemoteStorageClient.ParseListObjectsV2Xml(xml, "prod", "", includeBucketInFullName: false);
        Assert.Equal(2, items.Count);
        Assert.Single(items, x => x.Name == "data" && x.Type == FtpObjectType.Directory);
        Assert.Single(items, x => x.Name == "normal.csv" && x.Type == FtpObjectType.File);
    }

    [Fact]
    public async Task SafeUploadCore_RemoteArchive_RechecksMainSizeAfterArchiveReservationAndUpdatesRollbackSize()
    {
        // P2-09 (v0.9.1):
        // Before archive reservation, MAIN is 100B. During archive reservation (mkdir/check), an external process updates MAIN to 250B!
        // Post-reservation recheck MUST detect 250B, invoke EnsureBackupMatchesSizeBeforeStagingAsync with 250B,
        // update journal.OriginalSize to 250B, and pass 250B to TryRollbackOldAsync if final swap fails!
        string upRoot = Path.Combine(_tempRoot, "p209_post_reserve_recheck");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "site.php");
        File.WriteAllText(localSrc, "NEW_CONTENT", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn);

        bool archivePrepared = false;
        bool mainMovedOut = false;
        int renameCalls = 0;
        var backupCheckedSizes = new List<long>();
        long observedRollbackOrigSize = -1;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(100L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(mainMovedOut ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            EnsureRemoteDirectoryAsync = (_, _) =>
            {
                archivePrepared = true; // External update to 250B happens while preparing archive dir!
                return Task.FromResult(true);
            },
            CheckArchiveTargetExistsAsync = (_, _, _) => Task.FromResult(RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(archivePrepared ? 250L : 100L),
            EnsureBackupMatchesSizeBeforeStagingAsync = (liveSz, _) =>
            {
                backupCheckedSizes.Add(liveSz);
                return Task.FromResult((RemoteFileExistence.Exists, liveSz));
            },
            RenameAsync = (src, dst, _) =>
            {
                renameCalls++;
                if (renameCalls == 1)
                {
                    mainMovedOut = true;
                    return Task.CompletedTask; // MAIN (250B) -> trash succeeds
                }
                throw new IOException("Simulated swap disconnect");
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, false)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, expectedOrigSz) =>
            {
                observedRollbackOrigSize = expectedOrigSz;
                return Task.FromResult(expectedOrigSz == 250L ? RollbackOutcome.Restored : RollbackOutcome.Unknown);
            },
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var cfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.MoveToTrashDir, "/.ftpdx_trash", "20261209_011500_p209");
        await Assert.ThrowsAsync<IOException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_p209_recheck", localSrc, "/site.php", 11, ops, null, _ => { }, CancellationToken.None, cfg));

        Assert.Equal(new[] { 100L, 250L }, backupCheckedSizes);
        Assert.Equal(250L, observedRollbackOrigSize);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public async Task MultiProtocol_S3AndWebDavDownloadOwnership_ReusesFolderAndSameSizeSkipWithoutAliasing()
    {
        // P1-01 (v0.9.2):
        // S3 with pinned bucket ("prod") downloading "/app/config.json" into C:\dl\app\config.json:
        // CommitDownloadedFileAtomically records canonical path "/prod/app/config.json".
        // On subsequent download, DeduplicateAndResolveDownloadCollisions, ResolveDownloadLocalPathWithOwnershipMap,
        // CaptureInitialDownloadStartState, and IsSameSizeLocalFile MUST all resolve to the SAME local path & skip cleanly!
        string dlRoot = Path.Combine(_tempRoot, "v092_s3_dl_ownership");
        Directory.CreateDirectory(dlRoot);
        var s3Conn = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA_DL", "sec", EncryptionOption.AmazonS3, S3Bucket: "prod", S3Region: "ap-northeast-1");
        string resKey = FtpTransferEngine.BuildResourceKey(s3Conn);
        string virtualRemote = "/app/config.json";
        string canonicalRemote = FtpTransferEngine.ToCanonicalRemotePath(s3Conn, virtualRemote);
        Assert.Equal("/prod/app/config.json", canonicalRemote);

        string expectedLocal = Path.Combine(dlRoot, "app", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(expectedLocal)!);
        string tmpFile = Path.Combine(dlRoot, "tmp_config.bin");
        File.WriteAllText(tmpFile, "HELLO_S3_123", new UTF8Encoding(false));

        string committed = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot,
            expectedLocal,
            canonicalRemote,
            resKey,
            wasTransformed: false,
            (dest, allowOverwrite) => File.Move(tmpFile, dest, overwrite: allowOverwrite),
            candidateExistedBeforeDownload: false);
        Assert.Equal(expectedLocal, committed);

        // Reload ownership snapshot as next download session would
        var idx = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();

        // 1) DeduplicateAndResolveDownloadCollisions MUST reuse C:\dl\app\config.json (NO app_<hash> or config_<hash>.json!)
        var reJob = new TransferJob(virtualRemote, expectedLocal, 12, IsUpload: false, LocalBaseDir: dlRoot);
        var resolvedJobs = FtpTransferEngine.DeduplicateAndResolveDownloadCollisions(new List<TransferJob> { reJob }, null, resKey, idx, s3Conn);
        Assert.Single(resolvedJobs);
        Assert.Equal(expectedLocal, resolvedJobs[0].LocalPath);
        Assert.False(resolvedJobs[0].IsCollisionAlias);

        // 2) CaptureInitialDownloadStartState MUST recognize confirmed ownership
        var (reqNonOv, preexisting) = FtpTransferEngine.CaptureInitialDownloadStartState(resolvedJobs, resKey, idx, s3Conn);
        Assert.False(reqNonOv[0]);
        Assert.NotNull(preexisting[0]);

        // 3) IsSameSizeLocalFile AND ShouldSkipSameSizeDownloadWithLiveRemoteSizeAsync with canonicalRemote MUST return true!
        Assert.True(FtpTransferEngine.IsSameSizeLocalFile(resolvedJobs[0], skipSameSize: true, resKey, idx, canonicalRemote));
        Assert.True(await FtpTransferEngine.ShouldSkipSameSizeDownloadWithLiveRemoteSizeAsync(
            resolvedJobs[0], skipSameSize: true, resKey, idx.Entries, candidateExistedBeforeDownload: true,
            _ => Task.FromResult(12L), CancellationToken.None, idx.StrictUntrackedExistingProtection, canonicalRemote));

        // 4) Unrelated bucket ("staging") downloading "/app/config.json" into SAME dlRoot MUST be separated (different canonical owner!)
        var s3Other = s3Conn with { S3Bucket = "staging" };
        var otherJob = new TransferJob(virtualRemote, expectedLocal, 12, IsUpload: false, LocalBaseDir: dlRoot);
        var otherResolved = FtpTransferEngine.DeduplicateAndResolveDownloadCollisions(new List<TransferJob> { otherJob }, null, FtpTransferEngine.BuildResourceKey(s3Other), idx, s3Other);
        Assert.NotEqual(expectedLocal, otherResolved[0].LocalPath);
    }

    [Fact]
    public async Task S3FinalSwapCopySucceededDeleteFailed_WithServerArchive_KeepsSwappedStateAndAutoRecoversCleanly()
    {
        // P1-02 (v0.9.2):
        // S3 upload with server-side archive (RenameInPlace) where final swap TEMP->MAIN copy succeeds
        // but TEMP delete fails MUST persist journal.State == Swapped (NOT TempPendingCleanup),
        // so next auto-recovery preserves the .bak archive AND deletes residual TEMP cleanly without ManualReviewRequired!
        string upRoot = Path.Combine(_tempRoot, "v092_s3_final_swap_archive");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "index.php");
        File.WriteAllText(localSrc, "NEW_S3_V092", new UTF8Encoding(false));
        var s3Conn = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA_SW", "sec", EncryptionOption.AmazonS3, S3Bucket: "prod", S3Region: "ap-northeast-1");
        string resKey = FtpTransferEngine.BuildResourceKey(s3Conn);

        bool mainMoved = false;
        int renameStep = 0;
        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(50L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(mainMoved ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckArchiveTargetExistsAsync = (_, _, _) => Task.FromResult(RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(50L),
            RenameAsync = (src, dst, _) =>
            {
                renameStep++;
                if (renameStep == 1)
                {
                    mainMoved = true;
                    return Task.CompletedTask; // MAIN -> .bak succeeds
                }
                throw new RemoteRenameCopySucceededDeleteFailedException(src, dst, 11L, "TEMP delete failed after verified copy");
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, false)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(false) // simulate immediate cleanup still fails
        };

        var cfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.RenameInPlace, BatchTimestampTag: "20261209_013500");
        var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            s3Conn, "sess_v092_sw", localSrc, "/index.php", 11, ops, null, _ => { }, CancellationToken.None, cfg);
        Assert.Equal(SafeUploadOutcome.Completed, outcome);

        var entries = UploadRecoveryJournal.LoadForResourceStrict(resKey);
        Assert.Single(entries);
        Assert.Equal(UploadJournalState.Swapped, entries[0].State);

        // Next session auto-recovery MUST preserve the .bak archive, delete TEMP, and remove journal cleanly!
        var deletedPaths = new List<string>();
        var recOps = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (path, _, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(11L),
            DeleteFileAsync = (p, _) => { deletedPaths.Add(p); return Task.CompletedTask; },
            RenameAsync = (_, _, _) => throw new InvalidOperationException("Must not rename during Swapped cleanup!"),
            EnsureRemoteFileDeletedStrictAsync = (p, _, _, _) => { deletedPaths.Add(p); return Task.CompletedTask; }
        };

        bool recovered = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(entries[0], recOps, _ => { }, CancellationToken.None);
        Assert.True(recovered);
        Assert.Single(deletedPaths);
        Assert.Equal(entries[0].TempRemotePath, deletedPaths[0]); // Only TEMP deleted; .bak archive preserved!
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public async Task AutoRecovery_S3DirectSwapPendingWithMainAndTempBothPresent_ProtectsAsManualReview()
    {
        // P1-02 (v0.9.2): S3 DirectSwapPending crash where both MAIN and TEMP exist MUST NOT auto-delete TEMP!
        var s3Conn = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA_DS", "sec", EncryptionOption.AmazonS3, S3Bucket: "prod", S3Region: "ap-northeast-1");
        string resKey = FtpTransferEngine.BuildResourceKey(s3Conn);
        var entry = new UploadJournalEntry
        {
            Id = "v092-s3-direct-swap-crash",
            ResourceKey = resKey,
            Host = s3Conn.Host,
            Port = s3Conn.Port,
            User = s3Conn.User,
            RemotePath = "/prod/app.bin",
            TempRemotePath = "/prod/app.bin.ftpdxtmp_1234",
            ExpectedNewSize = 99,
            State = UploadJournalState.DirectSwapPending
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);

        int deleteCalls = 0;
        var recOps = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(
                string.IsNullOrEmpty(p) ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(99L),
            DeleteFileAsync = (_, _) => { deleteCalls++; return Task.CompletedTask; },
            RenameAsync = (_, _, _) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => { deleteCalls++; return Task.CompletedTask; }
        };

        bool autoDone = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(entry, recOps, _ => { }, CancellationToken.None);
        Assert.False(autoDone);
        Assert.Equal(0, deleteCalls);
        var saved = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single();
        Assert.Equal(UploadJournalState.ManualReviewRequired, saved.State);
        UploadRecoveryJournal.RemoveStrict(entry.Id);
    }

    [Fact]
    public async Task SafeUploadCore_RemoteArchive_PostReserveSizeUnknownChecksMainDirectoryConflict()
    {
        // P2-03 (v0.9.2): After archive reservation, if GetVerifiedRemoteSizeAsync returns -1 (size unknown)
        // and CheckMainExistsAsync detects DirectoryConflict, upload MUST abort BEFORE staging rename!
        string upRoot = Path.Combine(_tempRoot, "v092_post_reserve_minus1");
        Directory.CreateDirectory(upRoot);
        string localSrc = Path.Combine(upRoot, "page.html");
        File.WriteAllText(localSrc, "HELLO_HTML", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.com", 21, "u", "p");
        string resKey = FtpTransferEngine.BuildResourceKey(conn);

        bool archiveReserved = false;
        int renameCalls = 0;
        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(80L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(10L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(archiveReserved ? RemoteFileExistence.DirectoryConflict : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckArchiveTargetExistsAsync = (_, _, _) =>
            {
                archiveReserved = true;
                return Task.FromResult(RemoteFileExistence.NotFound);
            },
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(archiveReserved ? -1L : 80L),
            RenameAsync = (_, _, _) => { renameCalls++; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, false)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var cfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.RenameInPlace, BatchTimestampTag: "20261209_013501");
        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_v092_m1", localSrc, "/page.html", 10, ops, null, _ => { }, CancellationToken.None, cfg));
        Assert.Equal(SafeUploadOutcome.RecoveryRequired, ex.Outcome);
        Assert.Equal(0, renameCalls);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public void WebDavPropfindDetailedXml_DistinguishesCaseSensitiveSiblingFromSelf()
    {
        // P2-04 (v0.9.2): On case-sensitive Linux WebDAV servers, requesting "/App" MUST NOT treat "/app" as IsExactRequestedSelf!
        string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/app</d:href>
                <d:propstat>
                  <d:prop><d:resourcetype/><d:getcontentlength>10</d:getcontentlength></d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
              <d:response>
                <d:href>/dav/App</d:href>
                <d:propstat>
                  <d:prop><d:resourcetype/><d:getcontentlength>99</d:getcontentlength></d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
            </d:multistatus>
            """;
        var items = WebDavRemoteStorageClient.ParsePropfindDetailedXml(xml, "/dav", "/App", includeSelf: true);
        var exactSelf = items.Single(x => x.IsExactRequestedSelf);
        Assert.Equal("/App", exactSelf.ListItem.FullName);
        Assert.Equal(99L, exactSelf.ListItem.Size);
    }

    [Fact]
    public void RecoveryJournal_MigratesLegacyV090S3AndWebDavEntriesWithHashVerificationAndPreservesLockProtection()
    {
        // P1-01 (v0.9.3): Write an authentic v0.9.0 SchemaVersion=3 recovery_journal.json on disk
        // with bucket-embedded S3 ResourceKey (5 fields) and basePath-embedded WebDAV ResourceKey (4 fields),
        // valid EntriesSha256, and generation sidecar, then load via v0.9.3!
        var s3Pinned = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA_V090", "sec", EncryptionOption.AmazonS3, S3Bucket: "prod", S3Region: "ap-northeast-1");
        var s3Root = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA_V090", "sec", EncryptionOption.AmazonS3, S3Bucket: "", S3Region: "ap-northeast-1");
        var davA = new FtpConnectionInfo("dav.example.com", 443, "alice", "pw", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav");
        var davB = new FtpConnectionInfo("dav.example.com", 443, "alice", "pw", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav/app");

        string v090S3ResKey = "s3:https:31:s3.ap-northeast-1.amazonaws.com|443|14:ap-northeast-1|4:prod|9:AKIA_V090";
        string v090DavResKey = "webdav:https:15:dav.example.com|443|4:/dav|5:alice";

        var legacyEntries = new List<UploadJournalEntry>
        {
            new()
            {
                Id = "v090-s3-pending",
                ResourceKey = v090S3ResKey,
                SiteKey = $"{v090S3ResKey}|7",
                Host = s3Pinned.Host,
                Port = 443,
                User = s3Pinned.User,
                RemotePath = "/app/config.json",
                TempRemotePath = "/app/config.json.ftpdxtmp_1111",
                OldRemotePath = "/.ftpdx_trash/20261209/app/config.json",
                StagedCurrentMainRemotePath = "/app/config.json.ftpdxcur_1111",
                StagedCurrentMainHistory = new List<string> { "/app/config.json.ftpdxcur_0000" },
                State = UploadJournalState.ManualReviewRequired,
                OwnerProcessId = 0,
                UpdatedAtUtc = "2026-12-09T00:00:00.0000000Z"
            },
            new()
            {
                Id = "v090-dav-pending",
                ResourceKey = v090DavResKey,
                SiteKey = $"{v090DavResKey}|5",
                Host = davA.Host,
                Port = 443,
                User = davA.User,
                RemotePath = "/app/index.php",
                TempRemotePath = "/app/index.php.ftpdxtmp_2222",
                OldRemotePath = "/app/index.php.20261209.bak",
                State = UploadJournalState.ManualReviewRequired,
                OwnerProcessId = 0,
                UpdatedAtUtc = "2026-12-09T00:00:00.0000000Z"
            }
        };

        var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
        string entriesJson = JsonSerializer.Serialize(legacyEntries, jsonOpts);
        string sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entriesJson))).ToLowerInvariant();
        var legacyDoc = new UploadJournalDocument
        {
            SchemaVersion = UploadJournalDocument.CurrentSchemaVersion,
            Generation = 5,
            UpdatedAtUtc = "2026-12-09T00:00:00.0000000Z",
            EntriesSha256 = sha,
            Entries = legacyEntries
        };
        Directory.CreateDirectory(Path.GetDirectoryName(UploadRecoveryJournal.JournalPath)!);
        File.WriteAllText(UploadRecoveryJournal.JournalPath, JsonSerializer.Serialize(legacyDoc, jsonOpts), new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "5", new UTF8Encoding(false));

        // 1) Loading via new S3 ResourceKey (both pinned & root mode) MUST find and migrate the v0.9.0 entry!
        string newS3ResKey = FtpTransferEngine.BuildResourceKey(s3Pinned);
        Assert.Equal(newS3ResKey, FtpTransferEngine.BuildResourceKey(s3Root));
        var s3Loaded = UploadRecoveryJournal.LoadForResourceStrict(newS3ResKey);
        Assert.Single(s3Loaded);
        Assert.Equal("v090-s3-pending", s3Loaded[0].Id);
        Assert.Equal(newS3ResKey, s3Loaded[0].ResourceKey);
        Assert.Equal("/prod/app/config.json", s3Loaded[0].RemotePath);
        Assert.Equal("/prod/app/config.json.ftpdxtmp_1111", s3Loaded[0].TempRemotePath);
        Assert.Equal("/prod/.ftpdx_trash/20261209/app/config.json", s3Loaded[0].OldRemotePath);
        Assert.Equal("/prod/app/config.json.ftpdxcur_1111", s3Loaded[0].StagedCurrentMainRemotePath);
        Assert.Equal("/prod/app/config.json.ftpdxcur_0000", s3Loaded[0].StagedCurrentMainHistory[0]);

        // 2) Loading via new WebDAV ResourceKey MUST find the migrated entry with /dav/app/index.php
        string newDavResKey = FtpTransferEngine.BuildResourceKey(davB);
        var davLoaded = UploadRecoveryJournal.LoadForResourceStrict(newDavResKey);
        Assert.Single(davLoaded);
        Assert.Equal("v090-dav-pending", davLoaded[0].Id);
        Assert.Equal("/dav/app/index.php", davLoaded[0].RemotePath);
        Assert.Equal("/dav/app/index.php.ftpdxtmp_2222", davLoaded[0].TempRemotePath);
        Assert.Equal("/dav/app/index.php.20261209.bak", davLoaded[0].OldRemotePath);

        // 3) Exclusion lock MUST block new uploads to the same file from BOTH S3 root mode & WebDAV /dav/app!
        Assert.NotNull(UploadRecoveryJournal.FindBlockingEntryForResourcePath(
            FtpTransferEngine.BuildResourceKey(s3Root),
            FtpTransferEngine.ToCanonicalRemotePath(s3Root, "/prod/app/config.json")));
        Assert.NotNull(UploadRecoveryJournal.FindBlockingEntryForResourcePath(
            FtpTransferEngine.BuildResourceKey(davB),
            FtpTransferEngine.ToCanonicalRemotePath(davB, "/index.php")));

        // 4) Migration MUST be idempotent (re-loading never double-prepends /prod or /dav!)
        var s3Reloaded = UploadRecoveryJournal.LoadForResourceStrict(newS3ResKey);
        Assert.Equal("/prod/app/config.json", s3Reloaded[0].RemotePath);
        var davReloaded = UploadRecoveryJournal.LoadForResourceStrict(newDavResKey);
        Assert.Equal("/dav/app/index.php", davReloaded[0].RemotePath);

        UploadRecoveryJournal.RemoveStrict("v090-s3-pending");
        UploadRecoveryJournal.RemoveStrict("v090-dav-pending");
    }

    [Fact]
    public void WebDavPropfind_DistinguishesPropertyLevel404UnknownFromResourceLevel404NotFound()
    {
        // P2-02 (v0.9.3):
        // Case A: Property-level 404 inside <d:propstat> -> resource may exist, MUST return Unknown (NEVER NotFound!)
        string prop404Xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/existing.dat</d:href>
                <d:propstat>
                  <d:prop><d:resourcetype/><d:getcontentlength/></d:prop>
                  <d:status>HTTP/1.1 404 Not Found</d:status>
                </d:propstat>
              </d:response>
            </d:multistatus>
            """;
        var propItems = WebDavRemoteStorageClient.ParsePropfindDetailedXml(prop404Xml, "/dav", "/existing.dat", includeSelf: true);
        Assert.Single(propItems);
        Assert.False(propItems[0].IsResourceNotFound);
        Assert.Equal(RemoteFileExistence.Unknown, WebDavRemoteStorageClient.ClassifySinglePropfindFileExistence(propItems[0]));
        Assert.Equal(RemoteDirectoryExistence.Unknown, WebDavRemoteStorageClient.ClassifySinglePropfindDirectoryExistence(propItems[0]));

        // Case B: Resource-level 404 directly on <d:response><d:status> -> resource genuinely absent -> NotFound!
        string resource404Xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/absent.dat</d:href>
                <d:status>HTTP/1.1 404 Not Found</d:status>
              </d:response>
            </d:multistatus>
            """;
        var resItems = WebDavRemoteStorageClient.ParsePropfindDetailedXml(resource404Xml, "/dav", "/absent.dat", includeSelf: true);
        Assert.Single(resItems);
        Assert.True(resItems[0].IsResourceNotFound);
        Assert.Equal(RemoteFileExistence.NotFound, WebDavRemoteStorageClient.ClassifySinglePropfindFileExistence(resItems[0]));
        Assert.Equal(RemoteDirectoryExistence.NotFound, WebDavRemoteStorageClient.ClassifySinglePropfindDirectoryExistence(resItems[0]));
    }

    [Fact]
    public void S3UnsupportedKeys_ReportedExplicitlyInListingAndAggregatedAsScanErrorsInBatchDownload()
    {
        // P2-03 (v0.9.3):
        string xml = """
            <ListBucketResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Name>prod</Name>
              <IsTruncated>false</IsTruncated>
              <CommonPrefixes><Prefix>data/</Prefix></CommonPrefixes>
              <CommonPrefixes><Prefix>data//</Prefix></CommonPrefixes>
              <Contents><Key>data//hidden.csv</Key><Size>12</Size><LastModified>2026-12-09T00:00:00.000Z</LastModified></Contents>
              <Contents><Key>normal.csv</Key><Size>34</Size><LastModified>2026-12-09T00:00:00.000Z</LastModified></Contents>
            </ListBucketResult>
            """;
        var (items, unsupported, _, _) = S3RemoteStorageClient.ParseListObjectsV2XmlDetailed(xml, "prod", "", includeBucketInFullName: false);
        Assert.Equal(2, items.Count);
        Assert.Equal(2, unsupported.Count);
        Assert.Contains(unsupported, u => u.RawKey == "data//" && u.IsDirectoryPrefix);
        Assert.Contains(unsupported, u => u.RawKey == "data//hidden.csv" && !u.IsDirectoryPrefix);

        // Batch download scan error aggregation MUST record every unsupported key as FailedTransferItem + log warning!
        var conn = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA1", "sec", EncryptionOption.AmazonS3, S3Bucket: "prod");
        var scanErrors = new List<FailedTransferItem>();
        var logs = new List<string>();
        FtpTransferEngine.RecordUnsupportedListingEntriesAsScanErrors(
            unsupported, "/", _tempRoot, "", insideTargetFolder: true,
            FtpTransferEngine.BuildSiteKey(conn), conn, "sess_p203_warn", scanErrors, logs.Add);

        Assert.Equal(2, scanErrors.Count);
        Assert.Equal(2, logs.Count);
        Assert.Contains(scanErrors, e => e.Job.RemotePath == "/data//hidden.csv" && e.Job.Kind == TransferJobKind.UnsupportedRemoteEntry);
        Assert.Contains(scanErrors, e => e.Job.RemotePath == "/data//" && e.Job.Kind == TransferJobKind.UnsupportedRemoteEntry);
    }

    [Fact]
    public void S3BatchDelete_PreValidatesAllKeysBeforeDeletingAnyObject()
    {
        // P2-03 (v0.9.3): DeleteDirectoryAsync MUST reject the entire batch upfront if any child key is unsupported!
        var validKeys = S3RemoteStorageClient.ValidateS3KeysForBatchDelete("prod", new[] { "dir/a.txt", "dir/b.txt", "dir/a.txt" });
        Assert.Equal(2, validKeys.Count);

        var ex = Assert.Throws<RemoteProtocolRejectionException>(() =>
            S3RemoteStorageClient.ValidateS3KeysForBatchDelete("prod", new[] { "dir/ok.txt", "dir//bad.txt" }));
        Assert.Equal("400", ex.StatusCode);
    }

    [Fact]
    public void DownloadOwnershipMap_MigratesLegacyV090S3AndWebDavSourceKeysToCanonicalFormatIdempotently()
    {
        // v0.9.3 audit fix (P1): Upgrading from v0.9.0 must also migrate download_path_map.json SourceKeys
        // so re-downloading S3 (bucket-pinned) or WebDAV (basePath) files reuses folders and skips same-size cleanly!
        string dlRoot = Path.Combine(_tempRoot, "v093_legacy_dl_map_mig");
        Directory.CreateDirectory(dlRoot);

        var s3Pinned = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA_V090", "sec", EncryptionOption.AmazonS3, S3Bucket: "prod", S3Region: "ap-northeast-1");
        string v090S3Rk = "s3:https:31:s3.ap-northeast-1.amazonaws.com|443|14:ap-northeast-1|4:prod|9:AKIA_V090";
        string legacyS3SrcKey = DownloadPathOwnershipMap.BuildSourceKey(v090S3Rk, "/app/config.json");

        var davConn = new FtpConnectionInfo("dav.example.com", 443, "alice", "pw", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav");
        string v090DavRk = "webdav:https:15:dav.example.com|443|4:/dav|5:alice";
        string legacyDavSrcKey = DownloadPathOwnershipMap.BuildSourceKey(v090DavRk, "/web/index.php");

        string localFile = Path.Combine(dlRoot, "app", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(localFile)!);
        string davLocalFile = Path.Combine(dlRoot, "web", "index.php");
        Directory.CreateDirectory(Path.GetDirectoryName(davLocalFile)!);

        // Simulate v0.9.0 committing fresh downloads (destination does NOT pre-exist before commit!)
        string tmpSeedS3 = Path.Combine(dlRoot, "seed_s3.tmp");
        File.WriteAllText(tmpSeedS3, "S3_V090_DATA", new UTF8Encoding(false));
        string committedS3 = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, localFile, "/app/config.json", v090S3Rk, wasTransformed: false,
            (dest, allowOv) => File.Move(tmpSeedS3, dest, overwrite: allowOv),
            candidateExistedBeforeDownload: false);
        Assert.Equal(localFile, committedS3);

        string tmpSeedDav = Path.Combine(dlRoot, "seed_dav.tmp");
        File.WriteAllText(tmpSeedDav, "DAV_V090_TXT", new UTF8Encoding(false));
        string committedDav = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
            dlRoot, davLocalFile, "/web/index.php", v090DavRk, wasTransformed: false,
            (dest, allowOv) => File.Move(tmpSeedDav, dest, overwrite: allowOv),
            candidateExistedBeforeDownload: false);
        Assert.Equal(davLocalFile, committedDav);

        // Force full reload (simulating restart after upgrading to v0.9.3)
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        var idx = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();

        // 1) Verify S3 migration
        string newS3Rk = FtpTransferEngine.BuildResourceKey(s3Pinned);
        string canonicalS3Remote = FtpTransferEngine.ToCanonicalRemotePath(s3Pinned, "/app/config.json");
        string expectedNewS3SrcKey = DownloadPathOwnershipMap.BuildSourceKey(newS3Rk, canonicalS3Remote);
        Assert.NotEqual(legacyS3SrcKey, expectedNewS3SrcKey);

        string normLocal = DownloadPathOwnershipMap.NormalizeLocalKey(localFile);
        Assert.True(idx.Entries.TryGetValue(normLocal, out var migratedS3Entry));
        Assert.Equal(expectedNewS3SrcKey, migratedS3Entry!.SourceKey);
        Assert.True(migratedS3Entry.Confirmed);

        var reJobS3 = new TransferJob("/app/config.json", localFile, 12, IsUpload: false, LocalBaseDir: dlRoot);
        var resolvedS3 = FtpTransferEngine.DeduplicateAndResolveDownloadCollisions(new List<TransferJob> { reJobS3 }, null, newS3Rk, idx, s3Pinned);
        Assert.Equal(localFile, resolvedS3[0].LocalPath);
        Assert.True(FtpTransferEngine.IsSameSizeLocalFile(resolvedS3[0], skipSameSize: true, newS3Rk, idx, canonicalS3Remote));

        // 2) Verify WebDAV migration
        string newDavRk = FtpTransferEngine.BuildResourceKey(davConn);
        string canonicalDavRemote = FtpTransferEngine.ToCanonicalRemotePath(davConn, "/web/index.php");
        string expectedNewDavSrcKey = DownloadPathOwnershipMap.BuildSourceKey(newDavRk, canonicalDavRemote);
        Assert.NotEqual(legacyDavSrcKey, expectedNewDavSrcKey);

        string normDavLocal = DownloadPathOwnershipMap.NormalizeLocalKey(davLocalFile);
        Assert.True(idx.Entries.TryGetValue(normDavLocal, out var migratedDavEntry));
        Assert.Equal(expectedNewDavSrcKey, migratedDavEntry!.SourceKey);
        Assert.True(migratedDavEntry.Confirmed);

        var reJobDav = new TransferJob("/web/index.php", davLocalFile, 12, IsUpload: false, LocalBaseDir: dlRoot);
        var resolvedDav = FtpTransferEngine.DeduplicateAndResolveDownloadCollisions(new List<TransferJob> { reJobDav }, null, newDavRk, idx, davConn);
        Assert.Equal(davLocalFile, resolvedDav[0].LocalPath);
        Assert.True(FtpTransferEngine.IsSameSizeLocalFile(resolvedDav[0], skipSameSize: true, newDavRk, idx, canonicalDavRemote));

        // 3) Second reload is idempotent (no double /prod/prod or /dav/dav)
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        var idx2 = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
        Assert.Equal(expectedNewS3SrcKey, idx2.Entries[normLocal].SourceKey);
        Assert.Equal(expectedNewDavSrcKey, idx2.Entries[normDavLocal].SourceKey);
    }

    [Fact]
    public void S3BatchDelete_RejectsTrailingDoubleSlashFolderMarkerAndLeadingSlashKeys()
    {
        // v0.9.3 audit fix (P2): Folder marker "data//" (whose k[..^1] is "data/") and "/leading.txt" MUST be rejected!
        var exDoubleMarker = Assert.Throws<RemoteProtocolRejectionException>(() =>
            S3RemoteStorageClient.ValidateS3KeysForBatchDelete("prod", new[] { "data/ok.txt", "data//" }));
        Assert.Equal("400", exDoubleMarker.StatusCode);

        var exLeading = Assert.Throws<RemoteProtocolRejectionException>(() =>
            S3RemoteStorageClient.ValidateS3KeysForBatchDelete("prod", new[] { "/leading.txt" }));
        Assert.Equal("400", exLeading.StatusCode);
    }

    [Fact]
    public void S3UnsupportedKeys_FilterModeSkipsOutOfScopeFileWarningsWhileKeepingDirectoryPrefixWarnings()
    {
        // v0.9.3 audit fix (P2): When folder filter is active and we are outside target folders,
        // unsupported files outside target folders are skipped, while unsupported prefixes (which could contain target folders) ARE reported!
        var conn = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA1", "sec", EncryptionOption.AmazonS3, S3Bucket: "prod");
        var unsupported = new List<UnsupportedRemoteEntry>
        {
            new("data//", IsDirectoryPrefix: true, "double slash prefix"),
            new("root//ignored.csv", IsDirectoryPrefix: false, "double slash file")
        };
        var scanErrors = new List<FailedTransferItem>();
        FtpTransferEngine.RecordUnsupportedListingEntriesAsScanErrors(
            unsupported, "/", _tempRoot, "images", insideTargetFolder: false,
            FtpTransferEngine.BuildSiteKey(conn), conn, "sess_filter_unsup", scanErrors, _ => { }, filterEnabled: true);

        Assert.Single(scanErrors);
        Assert.Equal("/data//", scanErrors[0].Job.RemotePath);
        Assert.Equal(TransferJobKind.UnsupportedRemoteEntry, scanErrors[0].Job.Kind);
    }

    [Fact]
    public void S3UnsupportedPrefix_RetryPartitionNeverExpandsIntoNormalFolderOrFileTransfer()
    {
        // P2-01 (v0.9.4): An unsupported S3 prefix (/data//) registered as a failed item MUST use
        // TransferJobKind.UnsupportedRemoteEntry and MUST NEVER enter DirScanItems or FileItems on retry
        // (preventing ValidateExactRemotePath("/data//") -> "/data" from scanning the normal /data folder!).
        var conn = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA1", "sec", EncryptionOption.AmazonS3, S3Bucket: "prod");
        string siteKey = FtpTransferEngine.BuildSiteKey(conn);
        var unsupported = new List<UnsupportedRemoteEntry>
        {
            new("data//", IsDirectoryPrefix: true, "double slash prefix"),
            new("data//hidden.csv", IsDirectoryPrefix: false, "double slash key")
        };
        var scanErrors = new List<FailedTransferItem>();
        FtpTransferEngine.RecordUnsupportedListingEntriesAsScanErrors(
            unsupported, "/", _tempRoot, "", insideTargetFolder: true, siteKey, conn, "sess_p201", scanErrors, _ => { });

        var normalRetryFile = new FailedTransferItem(
            new TransferJob("/data/normal.csv", Path.Combine(_tempRoot, "normal.csv"), 10, IsUpload: false, TransferJobKind.FileTransfer, _tempRoot),
            "Transient timeout", DateTime.Now, siteKey, conn.Host, conn.Port, conn.User, "sess_p201");

        var mixedRetry = new List<FailedTransferItem>(scanErrors) { normalRetryFile };

        var (fileItems, dirScanItems, unsupportedItems) = FtpTransferEngine.PartitionRetryItemsWithUnsupported(mixedRetry);
        Assert.Single(fileItems);
        Assert.Equal("/data/normal.csv", fileItems[0].Job.RemotePath);
        Assert.Empty(dirScanItems); // "/data//" MUST NEVER become a DirectoryScan!
        Assert.Equal(2, unsupportedItems.Count);
        Assert.All(unsupportedItems, u => Assert.Equal(TransferJobKind.UnsupportedRemoteEntry, u.Job.Kind));

        // Legacy 2-tuple PartitionRetryItems MUST also exclude UnsupportedRemoteEntry!
        var (legacyFiles, legacyDirs) = FtpTransferEngine.PartitionRetryItems(mixedRetry);
        Assert.Single(legacyFiles);
        Assert.Empty(legacyDirs);
    }

    [Fact]
    public void S3UnsupportedKeys_MultiBucketModePreservesBucketPrefixInRawKeyAndFailedJob()
    {
        // P2-01 (v0.9.4): In S3 root multi-bucket mode (includeBucketInFullName: true),
        // unsupported keys MUST retain the bucket prefix ("prod/data//", "prod/data//hidden.csv")
        // so failed items and logs never lose bucket context!
        string xml = """
            <ListBucketResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Name>prod</Name>
              <IsTruncated>false</IsTruncated>
              <CommonPrefixes><Prefix>data//</Prefix></CommonPrefixes>
              <Contents><Key>data//hidden.csv</Key><Size>12</Size><LastModified>2026-12-09T00:00:00.000Z</LastModified></Contents>
              <Contents><Key>normal.csv</Key><Size>34</Size><LastModified>2026-12-09T00:00:00.000Z</LastModified></Contents>
            </ListBucketResult>
            """;
        var (items, unsupported, _, _) = S3RemoteStorageClient.ParseListObjectsV2XmlDetailed(xml, "prod", "", includeBucketInFullName: true);
        Assert.Single(items);
        Assert.Equal("/prod/normal.csv", items[0].FullName);
        Assert.Equal(2, unsupported.Count);
        Assert.Contains(unsupported, u => u.RawKey == "prod/data//" && u.IsDirectoryPrefix);
        Assert.Contains(unsupported, u => u.RawKey == "prod/data//hidden.csv" && !u.IsDirectoryPrefix);

        var conn = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA1", "sec", EncryptionOption.AmazonS3, S3Bucket: "");
        var scanErrors = new List<FailedTransferItem>();
        FtpTransferEngine.RecordUnsupportedListingEntriesAsScanErrors(
            unsupported, "/prod", _tempRoot, "", insideTargetFolder: true,
            FtpTransferEngine.BuildSiteKey(conn), conn, "sess_p201_mb", scanErrors, _ => { });

        Assert.Contains(scanErrors, e => e.Job.RemotePath == "/prod/data//" && e.Job.Kind == TransferJobKind.UnsupportedRemoteEntry);
        Assert.Contains(scanErrors, e => e.Job.RemotePath == "/prod/data//hidden.csv" && e.Job.Kind == TransferJobKind.UnsupportedRemoteEntry);
    }

    [Fact]
    public void WebDavListing_Reports403AndPropstatFailedChildResourcesAsUnsupportedInsteadOfSilentDrop()
    {
        // P2-02 (v0.9.4): In Depth: 1 PROPFIND, child resources with 403 Forbidden or propstat 404 (no 200 props)
        // MUST be returned in UnsupportedEntries (and aggregated as scanErrors), while genuinely 404 resources are skipped
        // and valid 200 OK files continue to download normally!
        string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/site/</d:href>
                <d:propstat>
                  <d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
              <d:response>
                <d:href>/dav/site/index.php</d:href>
                <d:propstat>
                  <d:prop><d:resourcetype/><d:getcontentlength>123</d:getcontentlength></d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
              <d:response>
                <d:href>/dav/site/config.php</d:href>
                <d:propstat>
                  <d:prop><d:resourcetype/><d:getcontentlength/></d:prop>
                  <d:status>HTTP/1.1 403 Forbidden</d:status>
                </d:propstat>
              </d:response>
              <d:response>
                <d:href>/dav/site/gone.txt</d:href>
                <d:status>HTTP/1.1 404 Not Found</d:status>
              </d:response>
            </d:multistatus>
            """;

        var (items, unsupported) = WebDavRemoteStorageClient.ParsePropfindListingDetailedXml(xml, "/dav", "/site");
        Assert.Single(items);
        Assert.Equal("/site/index.php", items[0].FullName);

        Assert.Single(unsupported);
        Assert.Equal("/site/config.php", unsupported[0].RawKey);
        Assert.Contains("403", unsupported[0].Reason);

        var davConn = new FtpConnectionInfo("dav.example.com", 443, "alice", "pw", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav");
        var scanErrors = new List<FailedTransferItem>();
        FtpTransferEngine.RecordUnsupportedListingEntriesAsScanErrors(
            unsupported, "/site", _tempRoot, "", insideTargetFolder: true,
            FtpTransferEngine.BuildSiteKey(davConn), davConn, "sess_p202_403", scanErrors, _ => { });
        Assert.Single(scanErrors);
        Assert.Equal("/site/config.php", scanErrors[0].Job.RemotePath);
        Assert.Equal(TransferJobKind.UnsupportedRemoteEntry, scanErrors[0].Job.Kind);
    }

    [Fact]
    public void WebDavListing_ReportsUnknownResourceTypeChildAsUnsupportedInsteadOfSilentDrop()
    {
        // P2-02 (v0.9.4): A WebDAV child with 200 OK propstat but missing <d:resourcetype> MUST NOT be
        // silently dropped as FtpObjectType.Link; it MUST appear in UnsupportedEntries!
        string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/site/</d:href>
                <d:propstat>
                  <d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
              <d:response>
                <d:href>/dav/site/data.csv</d:href>
                <d:propstat>
                  <d:prop><d:getcontentlength>512</d:getcontentlength></d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
              <d:response>
                <d:href>/dav/site/ok.txt</d:href>
                <d:propstat>
                  <d:prop><d:resourcetype/><d:getcontentlength>10</d:getcontentlength></d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
            </d:multistatus>
            """;

        var (items, unsupported) = WebDavRemoteStorageClient.ParsePropfindListingDetailedXml(xml, "/dav", "/site");
        Assert.Single(items);
        Assert.Equal("/site/ok.txt", items[0].FullName);

        Assert.Single(unsupported);
        Assert.Equal("/site/data.csv", unsupported[0].RawKey);
        Assert.Contains("resourcetype", unsupported[0].Reason);
    }

    [Fact]
    public void S3ListObjectsV2_NonEmptyTrailingSlashObjectReportedAsUnsupportedWhileZeroByteFolderMarkerIgnored()
    {
        // P2-03 (v0.9.4):
        // - "data/" with Size=0 -> normal folder marker (ignored cleanly, NOT in unsupported)
        // - "data/archive/" with Size=51200 -> carries real payload data -> MUST be reported in UnsupportedEntries!
        // - "data/report.csv" with Size=10240 -> normal downloadable file
        string xml = """
            <ListBucketResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Name>prod</Name>
              <IsTruncated>false</IsTruncated>
              <Contents><Key>data/</Key><Size>0</Size><LastModified>2026-12-09T00:00:00.000Z</LastModified></Contents>
              <Contents><Key>data/archive/</Key><Size>51200</Size><LastModified>2026-12-09T00:00:00.000Z</LastModified></Contents>
              <Contents><Key>data/report.csv</Key><Size>10240</Size><LastModified>2026-12-09T00:00:00.000Z</LastModified></Contents>
            </ListBucketResult>
            """;

        var (items, unsupported, _, _) = S3RemoteStorageClient.ParseListObjectsV2XmlDetailed(xml, "prod", "data/", includeBucketInFullName: false);
        Assert.Single(items);
        Assert.Equal("/data/report.csv", items[0].FullName);
        Assert.Equal(10240L, items[0].Size);

        Assert.Single(unsupported);
        Assert.Equal("data/archive/", unsupported[0].RawKey);
        Assert.False(unsupported[0].IsDirectoryPrefix);
        Assert.Contains("51,200", unsupported[0].Reason);

        // Multi-bucket mode preserves bucket prefix for data-bearing trailing-slash objects too!
        var (_, unsupportedMb, _, _) = S3RemoteStorageClient.ParseListObjectsV2XmlDetailed(xml, "prod", "data/", includeBucketInFullName: true);
        Assert.Single(unsupportedMb);
        Assert.Equal("prod/data/archive/", unsupportedMb[0].RawKey);
    }

    [Fact]
    public void WebDavListing_207SelfFolder403Or423OrMissingSelf_ThrowsErrorInsteadOfEmptyFolder()
    {
        // P2-01 (v0.9.5):
        // Case A: 207 Multi-Status where the requested folder itself (/private/) has 403 Forbidden -> MUST throw RemoteProtocolRejectionException("403")!
        string self403Xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/private/</d:href>
                <d:status>HTTP/1.1 403 Forbidden</d:status>
              </d:response>
            </d:multistatus>
            """;
        var ex403 = Assert.Throws<RemoteProtocolRejectionException>(() =>
            WebDavRemoteStorageClient.ParsePropfindListingDetailedXml(self403Xml, "/dav", "/private"));
        Assert.Equal("403", ex403.StatusCode);

        // Case B: 207 Multi-Status where self folder has propstat 423 Locked -> MUST throw RemoteProtocolRejectionException("423")!
        string self423Xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/private/</d:href>
                <d:propstat>
                  <d:prop><d:resourcetype/></d:prop>
                  <d:status>HTTP/1.1 423 Locked</d:status>
                </d:propstat>
              </d:response>
            </d:multistatus>
            """;
        var ex423 = Assert.Throws<RemoteProtocolRejectionException>(() =>
            WebDavRemoteStorageClient.ParsePropfindListingDetailedXml(self423Xml, "/dav", "/private"));
        Assert.Equal("423", ex423.StatusCode);

        // Case C: 207 Multi-Status where self folder has 401 Unauthorized -> MUST throw RemoteAuthenticationException!
        string self401Xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/private/</d:href>
                <d:status>HTTP/1.1 401 Unauthorized</d:status>
              </d:response>
            </d:multistatus>
            """;
        Assert.Throws<RemoteAuthenticationException>(() =>
            WebDavRemoteStorageClient.ParsePropfindListingDetailedXml(self401Xml, "/dav", "/private"));

        // Case D: 207 Multi-Status missing self folder response entirely -> MUST throw IOException (NOT empty folder)!
        string missingSelfXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:"></d:multistatus>
            """;
        Assert.Throws<IOException>(() =>
            WebDavRemoteStorageClient.ParsePropfindListingDetailedXml(missingSelfXml, "/dav", "/private"));

        // Case E: Normal empty folder with 200 OK collection self response -> succeeds with 0 items & 0 unsupported!
        string normalEmptyXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/empty/</d:href>
                <d:propstat>
                  <d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
            </d:multistatus>
            """;
        var (emptyItems, emptyUnsupported) = WebDavRemoteStorageClient.ParsePropfindListingDetailedXml(normalEmptyXml, "/dav", "/empty");
        Assert.Empty(emptyItems);
        Assert.Empty(emptyUnsupported);
    }

    [Fact]
    public void WebDavListing_207SelfFolderMissingResourceTypeOrFileType_ThrowsIOExceptionInsteadOfEmptyFolder()
    {
        // P2-01 (v0.9.5): Self response returning 200 OK without <d:resourcetype> (no trailing slash) or as regular file
        // cannot confirm a valid directory listing -> MUST throw IOException!
        string selfOpaqueXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/mystery</d:href>
                <d:propstat>
                  <d:prop><d:getlastmodified>Tue, 08 Dec 2026 12:00:00 GMT</d:getlastmodified></d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
            </d:multistatus>
            """;
        Assert.Throws<IOException>(() =>
            WebDavRemoteStorageClient.ParsePropfindListingDetailedXml(selfOpaqueXml, "/dav", "/mystery"));
    }

    [Fact]
    public void WebDavListing_UnknownTypeAndNoSlash403Child_MarkedIsTypeUnknownAndKeptUnderFolderFilter()
    {
        // P2-02 (v0.9.5):
        // Under folder filter ("backup") while scanning outside target folders (insideTargetFolder: false):
        // - "/site/private" (403, no trailing slash -> could be folder containing backup/) -> IsTypeUnknown=true -> MUST be recorded in scanErrors!
        // - "/site/opaque_dir" (200 OK, missing resourcetype, no trailing slash) -> IsTypeUnknown=true -> MUST be recorded in scanErrors!
        // - "/site/locked_dir/" (423, trailing slash -> confirmed directory) -> IsDirectoryPrefix=true -> MUST be recorded in scanErrors!
        string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/site/</d:href>
                <d:propstat>
                  <d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
              <d:response>
                <d:href>/dav/site/private</d:href>
                <d:propstat>
                  <d:prop><d:resourcetype/></d:prop>
                  <d:status>HTTP/1.1 403 Forbidden</d:status>
                </d:propstat>
              </d:response>
              <d:response>
                <d:href>/dav/site/opaque_dir</d:href>
                <d:propstat>
                  <d:prop><d:getlastmodified>Tue, 08 Dec 2026 12:00:00 GMT</d:getlastmodified></d:prop>
                  <d:status>HTTP/1.1 200 OK</d:status>
                </d:propstat>
              </d:response>
              <d:response>
                <d:href>/dav/site/locked_dir/</d:href>
                <d:status>HTTP/1.1 423 Locked</d:status>
              </d:response>
            </d:multistatus>
            """;

        var (items, unsupported) = WebDavRemoteStorageClient.ParsePropfindListingDetailedXml(xml, "/dav", "/site");
        Assert.Empty(items);
        Assert.Equal(3, unsupported.Count);

        var uPrivate = unsupported.Single(u => u.RawKey == "/site/private");
        Assert.False(uPrivate.IsDirectoryPrefix);
        Assert.True(uPrivate.IsTypeUnknown);

        var uOpaque = unsupported.Single(u => u.RawKey == "/site/opaque_dir");
        Assert.False(uOpaque.IsDirectoryPrefix);
        Assert.True(uOpaque.IsTypeUnknown);

        var uLockedDir = unsupported.Single(u => u.RawKey == "/site/locked_dir");
        Assert.True(uLockedDir.IsDirectoryPrefix);
        Assert.False(uLockedDir.IsTypeUnknown);

        // Under folder filter outside target folders, ALL 3 MUST be recorded in scanErrors!
        var davConn = new FtpConnectionInfo("dav.example.com", 443, "alice", "pw", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav");
        var scanErrors = new List<FailedTransferItem>();
        FtpTransferEngine.RecordUnsupportedListingEntriesAsScanErrors(
            unsupported, "/site", _tempRoot, "backup", insideTargetFolder: false,
            FtpTransferEngine.BuildSiteKey(davConn), davConn, "sess_p202_filter", scanErrors, _ => { }, filterEnabled: true);

        Assert.Equal(3, scanErrors.Count);
        Assert.Contains(scanErrors, e => e.Job.RemotePath == "/site/private" && e.Job.Kind == TransferJobKind.UnsupportedRemoteEntry);
        Assert.Contains(scanErrors, e => e.Job.RemotePath == "/site/opaque_dir" && e.Job.Kind == TransferJobKind.UnsupportedRemoteEntry);
        Assert.Contains(scanErrors, e => e.Job.RemotePath == "/site/locked_dir" && e.Job.Kind == TransferJobKind.UnsupportedRemoteEntry);
    }

    [Fact]
    public void RecordUnsupportedListingEntriesAsScanErrors_FilterModeDistinguishesConfirmedFileFromUnknownAndDirectory()
    {
        // P2-02 (v0.9.5): Verify exact 3-way filter behavior when filterEnabled=true && insideTargetFolder=false:
        // - Confirmed regular file (IsDirectoryPrefix=false, IsTypeUnknown=false) -> excluded
        // - Confirmed directory (IsDirectoryPrefix=true, IsTypeUnknown=false) -> included
        // - Unknown type (IsDirectoryPrefix=false, IsTypeUnknown=true) -> included
        var conn = new FtpConnectionInfo("dav.example.com", 443, "alice", "pw", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav");
        var entries = new List<UnsupportedRemoteEntry>
        {
            new("/site/confirmed_file.bin", IsDirectoryPrefix: false, "confirmed file", IsTypeUnknown: false),
            new("/site/confirmed_dir", IsDirectoryPrefix: true, "confirmed dir", IsTypeUnknown: false),
            new("/site/unknown_item", IsDirectoryPrefix: false, "unknown type", IsTypeUnknown: true)
        };
        var scanErrors = new List<FailedTransferItem>();
        FtpTransferEngine.RecordUnsupportedListingEntriesAsScanErrors(
            entries, "/site", _tempRoot, "backup", insideTargetFolder: false,
            FtpTransferEngine.BuildSiteKey(conn), conn, "sess_p202_3way", scanErrors, _ => { }, filterEnabled: true);

        Assert.Equal(2, scanErrors.Count);
        Assert.DoesNotContain(scanErrors, e => e.Job.RemotePath == "/site/confirmed_file.bin");
        Assert.Contains(scanErrors, e => e.Job.RemotePath == "/site/confirmed_dir");
        Assert.Contains(scanErrors, e => e.Job.RemotePath == "/site/unknown_item");
    }

    private static async Task ReadHttpRequestHeadersAsync(System.Net.Sockets.NetworkStream ns, CancellationToken ct)
    {
        var sb = new StringBuilder();
        byte[] b = new byte[1024];
        while (!sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            int n = await ns.ReadAsync(b.AsMemory(0, b.Length), ct);
            if (n <= 0) break;
            sb.Append(Encoding.ASCII.GetString(b, 0, n));
            if (sb.Length > 32768) break;
        }
    }

    [Fact]
    public async Task WebDavDownload_StalledBodyAfterHeaders_TimesOutAsRetryableIOExceptionAndRetriesToSuccess()
    {
        // P2-01 (v0.9.6): Real local HTTP server sends 200 OK headers + partial body then stalls on 1st GET,
        // and delivers the complete 20-byte body on 2nd GET.
        // Verifies: (1) idle read timeout fires as IOException(TimeoutException), NOT OperationCanceledException,
        //           (2) ExecuteWithRetryAsync automatically retries and completes cleanly!
        HttpStreamTransferHelper.IdleReadTimeoutOverride = TimeSpan.FromMilliseconds(250);
        using var serverStopCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        int getAttempt = 0;

        var serverTask = Task.Run(async () =>
        {
            try
            {
                while (!serverStopCts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(serverStopCts.Token);
                    _ = Task.Run(async () =>
                    {
                        using (tcp)
                        using (var ns = tcp.GetStream())
                        {
                            try
                            {
                                var reqBuf = new byte[4096];
                                int r = await ns.ReadAsync(reqBuf.AsMemory(0, reqBuf.Length), serverStopCts.Token);
                                string reqText = Encoding.ASCII.GetString(reqBuf, 0, Math.Max(0, r));
                                if (reqText.StartsWith("PROPFIND ", StringComparison.OrdinalIgnoreCase))
                                {
                                    string davResp = "HTTP/1.1 207 Multi-Status\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(davResp), serverStopCts.Token);
                                    await ns.FlushAsync(serverStopCts.Token);
                                    return;
                                }

                                int curGet = Interlocked.Increment(ref getAttempt);
                                if (curGet == 1)
                                {
                                    // Send headers + first 10 bytes of 20-byte body, then stall without closing socket!
                                    string partial = "HTTP/1.1 200 OK\r\nContent-Length: 20\r\nConnection: close\r\n\r\nPARTIAL_10";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(partial), serverStopCts.Token);
                                    await ns.FlushAsync(serverStopCts.Token);
                                    await Task.Delay(TimeSpan.FromSeconds(10), serverStopCts.Token);
                                }
                                else
                                {
                                    string full = "HTTP/1.1 200 OK\r\nContent-Length: 20\r\nConnection: close\r\n\r\nPARTIAL_10_COMPLETE!";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(full), serverStopCts.Token);
                                    await ns.FlushAsync(serverStopCts.Token);
                                }
                            }
                            catch { }
                        }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            var info = new FtpConnectionInfo("127.0.0.1", port, "", "", EncryptionOption.WebDavHttp, WebDavBasePath: "/");
            await using var client = new WebDavRemoteStorageClient(info);
            await client.ConnectAsync(info, null, CancellationToken.None);

            string destPath = Path.Combine(_tempRoot, "p201_webdav_stalled.bin");

            // 1st attempt stalls and MUST throw IOException wrapping TimeoutException (NOT OperationCanceledException!)
            int reconnects = 0;
            await using var engine = new FtpTransferEngine();
            var (ok, lastErr, isAuthFatal) = await engine.ExecuteWithRetryAsync(
                async tok =>
                {
                    if (Volatile.Read(ref getAttempt) == 0)
                    {
                        var ex = await Assert.ThrowsAsync<IOException>(() =>
                            client.DownloadFileAsync(destPath, "/test.bin", null, tok));
                        Assert.IsNotType<OperationCanceledException>(ex);
                        Assert.IsType<TimeoutException>(ex.InnerException);
                        throw ex;
                    }
                    var st = await client.DownloadFileAsync(destPath, "/test.bin", null, tok);
                    Assert.Equal(FtpStatus.Success, st);
                },
                async tok =>
                {
                    reconnects++;
                    await client.ConnectAsync(info, null, tok);
                },
                "/test.bin",
                _ => { },
                CancellationToken.None);

            Assert.True(ok, $"Expected retry to succeed, lastErr={lastErr}");
            Assert.False(isAuthFatal);
            Assert.Equal(1, reconnects);
            Assert.Equal(2, Volatile.Read(ref getAttempt));
            Assert.Equal("PARTIAL_10_COMPLETE!", File.ReadAllText(destPath, Encoding.UTF8));
        }
        finally
        {
            serverStopCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task S3Download_StalledBodyAfterHeaders_TimesOutAsRetryableIOExceptionAndRetriesToSuccess()
    {
        // P2-01 (v0.9.6): Real local S3-compatible HTTP server stalls mid-body on 1st GetObject,
        // then succeeds on retry!
        HttpStreamTransferHelper.IdleReadTimeoutOverride = TimeSpan.FromMilliseconds(250);
        using var serverStopCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        int getObjectAttempt = 0;

        var serverTask = Task.Run(async () =>
        {
            try
            {
                while (!serverStopCts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(serverStopCts.Token);
                    _ = Task.Run(async () =>
                    {
                        using (tcp)
                        using (var ns = tcp.GetStream())
                        {
                            try
                            {
                                var reqBuf = new byte[4096];
                                int r = await ns.ReadAsync(reqBuf.AsMemory(0, reqBuf.Length), serverStopCts.Token);
                                string reqText = Encoding.ASCII.GetString(reqBuf, 0, Math.Max(0, r));
                                if (reqText.Contains("list-type=2", StringComparison.OrdinalIgnoreCase))
                                {
                                    string listXml = "<ListBucketResult><Name>prod</Name><IsTruncated>false</IsTruncated></ListBucketResult>";
                                    string listResp = $"HTTP/1.1 200 OK\r\nContent-Type: application/xml\r\nContent-Length: {Encoding.UTF8.GetByteCount(listXml)}\r\nConnection: close\r\n\r\n{listXml}";
                                    await ns.WriteAsync(Encoding.UTF8.GetBytes(listResp), serverStopCts.Token);
                                    await ns.FlushAsync(serverStopCts.Token);
                                    return;
                                }

                                int curGet = Interlocked.Increment(ref getObjectAttempt);
                                if (curGet == 1)
                                {
                                    string partial = "HTTP/1.1 200 OK\r\nContent-Length: 20\r\nConnection: close\r\n\r\nS3_HALF_10";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(partial), serverStopCts.Token);
                                    await ns.FlushAsync(serverStopCts.Token);
                                    await Task.Delay(TimeSpan.FromSeconds(10), serverStopCts.Token);
                                }
                                else
                                {
                                    string full = "HTTP/1.1 200 OK\r\nContent-Length: 20\r\nConnection: close\r\n\r\nS3_HALF_10_FULL_OK!!";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(full), serverStopCts.Token);
                                    await ns.FlushAsync(serverStopCts.Token);
                                }
                            }
                            catch { }
                        }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            var info = new FtpConnectionInfo(
                "127.0.0.1", port, "AKIA_TEST", "SECRET_TEST",
                EncryptionOption.AmazonS3, S3Bucket: "prod", S3Region: "ap-northeast-1", S3ForcePathStyle: true, S3UseHttp: true);
            await using var client = new S3RemoteStorageClient(info);
            await client.ConnectAsync(info, null, CancellationToken.None);

            string destPath = Path.Combine(_tempRoot, "p201_s3_stalled.bin");

            int reconnects = 0;
            await using var engine = new FtpTransferEngine();
            var (ok, lastErr, isAuthFatal) = await engine.ExecuteWithRetryAsync(
                async tok =>
                {
                    if (Volatile.Read(ref getObjectAttempt) == 0)
                    {
                        var ex = await Assert.ThrowsAsync<IOException>(() =>
                            client.DownloadFileAsync(destPath, "/app.bin", null, tok));
                        Assert.IsNotType<OperationCanceledException>(ex);
                        Assert.IsType<TimeoutException>(ex.InnerException);
                        throw ex;
                    }
                    var st = await client.DownloadFileAsync(destPath, "/app.bin", null, tok);
                    Assert.Equal(FtpStatus.Success, st);
                },
                async tok =>
                {
                    reconnects++;
                    await client.ConnectAsync(info, null, tok);
                },
                "/app.bin",
                _ => { },
                CancellationToken.None);

            Assert.True(ok, $"Expected S3 retry to succeed, lastErr={lastErr}");
            Assert.False(isAuthFatal);
            Assert.Equal(1, reconnects);
            Assert.Equal(2, Volatile.Read(ref getObjectAttempt));
            Assert.Equal("S3_HALF_10_FULL_OK!!", File.ReadAllText(destPath, Encoding.UTF8));
        }
        finally
        {
            serverStopCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task HttpIdleReadTimeout_ContinuesLongChunkedTransferAndDistinguishesUserCancellation()
    {
        // P2-01 (v0.9.6):
        // Part A: Active transfer whose TOTAL duration (9 * 100ms = 900ms) EXCEEDS the per-read idle timeout (600ms)
        //         MUST complete successfully as long as each chunk arrives within the idle timeout!
        using var serverStopCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            try
            {
                while (!serverStopCts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(serverStopCts.Token);
                    _ = Task.Run(async () =>
                    {
                        using (tcp)
                        using (var ns = tcp.GetStream())
                        {
                            try
                            {
                                var reqBuf = new byte[4096];
                                int r = await ns.ReadAsync(reqBuf.AsMemory(0, reqBuf.Length), serverStopCts.Token);
                                string reqText = Encoding.ASCII.GetString(reqBuf, 0, Math.Max(0, r));
                                if (reqText.StartsWith("PROPFIND ", StringComparison.OrdinalIgnoreCase))
                                {
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 207 Multi-Status\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), serverStopCts.Token);
                                    return;
                                }
                                if (reqText.Contains("/slow_ok.bin", StringComparison.Ordinal))
                                {
                                    // 9 chunks x 4 bytes = 36 bytes, spaced by 100ms (total ~900ms > 600ms idle timeout!)
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 36\r\nConnection: close\r\n\r\n"), serverStopCts.Token);
                                    for (int i = 0; i < 9; i++)
                                    {
                                        await Task.Delay(100, serverStopCts.Token);
                                        await ns.WriteAsync(Encoding.ASCII.GetBytes($"CH{i:00}"), serverStopCts.Token);
                                        await ns.FlushAsync(serverStopCts.Token);
                                    }
                                }
                                else if (reqText.Contains("/hang_cancel.bin", StringComparison.Ordinal))
                                {
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 100\r\nConnection: close\r\n\r\nWAIT"), serverStopCts.Token);
                                    await ns.FlushAsync(serverStopCts.Token);
                                    await Task.Delay(TimeSpan.FromSeconds(10), serverStopCts.Token);
                                }
                            }
                            catch { }
                        }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            var info = new FtpConnectionInfo("127.0.0.1", port, "", "", EncryptionOption.WebDavHttp, WebDavBasePath: "/");
            await using var client = new WebDavRemoteStorageClient(info);
            await client.ConnectAsync(info, null, CancellationToken.None);

            // Part A: Continuous slow transfer exceeds idle timeout in total duration, yet succeeds!
            HttpStreamTransferHelper.IdleReadTimeoutOverride = TimeSpan.FromMilliseconds(600);
            string slowDest = Path.Combine(_tempRoot, "p201_slow_ok.bin");
            var st = await client.DownloadFileAsync(slowDest, "/slow_ok.bin", null, CancellationToken.None);
            Assert.Equal(FtpStatus.Success, st);
            Assert.Equal("CH00CH01CH02CH03CH04CH05CH06CH07CH08", File.ReadAllText(slowDest, Encoding.UTF8));

            // Part B: User cancellation MUST propagate OperationCanceledException (NEVER retried as timeout!)
            HttpStreamTransferHelper.IdleReadTimeoutOverride = TimeSpan.FromSeconds(10);
            string cancelDest = Path.Combine(_tempRoot, "p201_user_cancel.bin");
            using var userCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            int retryAttempts = 0;
            await using var engine = new FtpTransferEngine();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                engine.ExecuteWithRetryAsync(
                    async tok =>
                    {
                        retryAttempts++;
                        await client.DownloadFileAsync(cancelDest, "/hang_cancel.bin", null, tok);
                    },
                    _ => Task.CompletedTask,
                    "/hang_cancel.bin",
                    _ => { },
                    userCts.Token));
            Assert.Equal(1, retryAttempts); // User cancel MUST NOT retry!
        }
        finally
        {
            serverStopCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task S3ErrorResponse_Stalled503ErrorXml_TimesOutAndRetriesToSuccess_WhileStalled403StopsSafely()
    {
        // P2-01 (v0.9.7):
        // Part A: S3 server returns HTTP 503 with an incomplete error XML then stalls on 1st GetObject ->
        //         ThrowIfS3ErrorAsync MUST time out (NOT hang), classify as retryable IOException (503),
        //         and ExecuteWithRetryAsync MUST reconnect and succeed on 2nd GetObject!
        // Part B: S3 server returns HTTP 403 with a stalled incomplete error XML ->
        //         ThrowIfS3ErrorAsync MUST time out and stop safely on attempt 1 with RemoteProtocolRejectionException("403")!
        HttpStreamTransferHelper.IdleReadTimeoutOverride = TimeSpan.FromMilliseconds(250);
        using var serverStopCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        int retryableGetAttempt = 0;
        int forbiddenGetAttempt = 0;

        var serverTask = Task.Run(async () =>
        {
            try
            {
                while (!serverStopCts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(serverStopCts.Token);
                    _ = Task.Run(async () =>
                    {
                        using (tcp)
                        using (var ns = tcp.GetStream())
                        {
                            try
                            {
                                var reqBuf = new byte[4096];
                                int r = await ns.ReadAsync(reqBuf.AsMemory(0, reqBuf.Length), serverStopCts.Token);
                                string reqText = Encoding.ASCII.GetString(reqBuf, 0, Math.Max(0, r));
                                if (reqText.Contains("list-type=2", StringComparison.OrdinalIgnoreCase))
                                {
                                    string listXml = "<ListBucketResult><Name>prod</Name><IsTruncated>false</IsTruncated></ListBucketResult>";
                                    string listResp = $"HTTP/1.1 200 OK\r\nContent-Type: application/xml\r\nContent-Length: {Encoding.UTF8.GetByteCount(listXml)}\r\nConnection: close\r\n\r\n{listXml}";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(listResp), serverStopCts.Token);
                                    await ns.FlushAsync(serverStopCts.Token);
                                    return;
                                }

                                if (reqText.Contains("/forbidden.bin", StringComparison.Ordinal))
                                {
                                    Interlocked.Increment(ref forbiddenGetAttempt);
                                    string stalled403 = "HTTP/1.1 403 Forbidden\r\nContent-Type: application/xml\r\nContent-Length: 120\r\nConnection: close\r\n\r\n<Error><Code>Access";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(stalled403), serverStopCts.Token);
                                    await ns.FlushAsync(serverStopCts.Token);
                                    await Task.Delay(TimeSpan.FromSeconds(10), serverStopCts.Token);
                                    return;
                                }

                                int cur = Interlocked.Increment(ref retryableGetAttempt);
                                if (cur == 1)
                                {
                                    // 503 + incomplete XML, then stall without closing socket!
                                    string stalled503 = "HTTP/1.1 503 Service Unavailable\r\nContent-Type: application/xml\r\nContent-Length: 120\r\nConnection: close\r\n\r\n<Error><Code>SlowDown";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(stalled503), serverStopCts.Token);
                                    await ns.FlushAsync(serverStopCts.Token);
                                    await Task.Delay(TimeSpan.FromSeconds(10), serverStopCts.Token);
                                }
                                else
                                {
                                    string okResp = "HTTP/1.1 200 OK\r\nContent-Length: 16\r\nConnection: close\r\n\r\nS3_RECOVERED_503";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(okResp), serverStopCts.Token);
                                    await ns.FlushAsync(serverStopCts.Token);
                                }
                            }
                            catch { }
                        }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            var info = new FtpConnectionInfo(
                "127.0.0.1", port, "AKIA_TEST", "SECRET_TEST",
                EncryptionOption.AmazonS3, S3Bucket: "prod", S3Region: "ap-northeast-1", S3ForcePathStyle: true, S3UseHttp: true);
            await using var client = new S3RemoteStorageClient(info);
            await client.ConnectAsync(info, null, CancellationToken.None);

            // Part A: 503 stalled error XML -> times out -> retries -> succeeds!
            string dest503 = Path.Combine(_tempRoot, "p201_s3_503_recovered.bin");
            int reconnects = 0;
            await using var engine = new FtpTransferEngine();
            var (ok503, err503, authFatal503) = await engine.ExecuteWithRetryAsync(
                async tok =>
                {
                    var st = await client.DownloadFileAsync(dest503, "/retry503.bin", null, tok);
                    Assert.Equal(FtpStatus.Success, st);
                },
                async tok =>
                {
                    reconnects++;
                    await client.ConnectAsync(info, null, tok);
                },
                "/retry503.bin",
                _ => { },
                CancellationToken.None);

            Assert.True(ok503, $"Expected 503 stalled error XML to retry and succeed, err={err503}");
            Assert.False(authFatal503);
            Assert.Equal(1, reconnects);
            Assert.Equal(2, Volatile.Read(ref retryableGetAttempt));
            Assert.Equal("S3_RECOVERED_503", File.ReadAllText(dest503, Encoding.UTF8));

            // Part B: 403 stalled error XML -> times out -> stops safely on attempt 1 (NO retry!)
            string dest403 = Path.Combine(_tempRoot, "p201_s3_403_stalled.bin");
            var (ok403, err403, authFatal403) = await engine.ExecuteWithRetryAsync(
                async tok =>
                {
                    await client.DownloadFileAsync(dest403, "/forbidden.bin", null, tok);
                },
                _ => Task.CompletedTask,
                "/forbidden.bin",
                _ => { },
                CancellationToken.None);

            Assert.False(ok403);
            Assert.False(authFatal403);
            Assert.Equal(1, Volatile.Read(ref forbiddenGetAttempt));
            Assert.Contains("403", err403);
        }
        finally
        {
            serverStopCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task S3ErrorResponse_UserCancelDuringStalledErrorXml_PropagatesOperationCanceledWithoutRetry()
    {
        // P2-01 (v0.9.7): User cancellation while reading a stalled S3 503 error XML MUST propagate
        // OperationCanceledException directly (NEVER swallowed by catch{} and converted into a retryable 503 IOException!).
        HttpStreamTransferHelper.IdleReadTimeoutOverride = TimeSpan.FromSeconds(10);
        using var serverStopCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            try
            {
                while (!serverStopCts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(serverStopCts.Token);
                    _ = Task.Run(async () =>
                    {
                        using (tcp)
                        using (var ns = tcp.GetStream())
                        {
                            try
                            {
                                var reqBuf = new byte[4096];
                                int r = await ns.ReadAsync(reqBuf.AsMemory(0, reqBuf.Length), serverStopCts.Token);
                                string reqText = Encoding.ASCII.GetString(reqBuf, 0, Math.Max(0, r));
                                if (reqText.Contains("list-type=2", StringComparison.OrdinalIgnoreCase))
                                {
                                    string listXml = "<ListBucketResult><Name>prod</Name><IsTruncated>false</IsTruncated></ListBucketResult>";
                                    string listResp = $"HTTP/1.1 200 OK\r\nContent-Type: application/xml\r\nContent-Length: {Encoding.UTF8.GetByteCount(listXml)}\r\nConnection: close\r\n\r\n{listXml}";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(listResp), serverStopCts.Token);
                                    await ns.FlushAsync(serverStopCts.Token);
                                    return;
                                }

                                string stalled503 = "HTTP/1.1 503 Service Unavailable\r\nContent-Type: application/xml\r\nContent-Length: 200\r\nConnection: close\r\n\r\n<Error><Code>Wait";
                                await ns.WriteAsync(Encoding.ASCII.GetBytes(stalled503), serverStopCts.Token);
                                await ns.FlushAsync(serverStopCts.Token);
                                await Task.Delay(TimeSpan.FromSeconds(10), serverStopCts.Token);
                            }
                            catch { }
                        }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            var info = new FtpConnectionInfo(
                "127.0.0.1", port, "AKIA_TEST", "SECRET_TEST",
                EncryptionOption.AmazonS3, S3Bucket: "prod", S3Region: "ap-northeast-1", S3ForcePathStyle: true, S3UseHttp: true);
            await using var client = new S3RemoteStorageClient(info);
            await client.ConnectAsync(info, null, CancellationToken.None);

            string destPath = Path.Combine(_tempRoot, "p201_s3_err_cancel.bin");
            using var userCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            int attempts = 0;
            await using var engine = new FtpTransferEngine();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                engine.ExecuteWithRetryAsync(
                    async tok =>
                    {
                        attempts++;
                        await client.DownloadFileAsync(destPath, "/cancel503.bin", null, tok);
                    },
                    _ => Task.CompletedTask,
                    "/cancel503.bin",
                    _ => { },
                    userCts.Token));

            Assert.Equal(1, attempts); // User cancel MUST NOT retry!
        }
        finally
        {
            serverStopCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task HttpStreamTransferHelper_ReadBoundedStringWithIdleReadTimeout_CapsOversizedErrorBody()
    {
        // P2-01 (v0.9.7): Oversized error response body (128 KB) MUST be capped cleanly at maxBytes (4096 B).
        using var resp = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
        {
            Content = new System.Net.Http.ByteArrayContent(Encoding.UTF8.GetBytes(new string('X', 128 * 1024)))
        };

        string capped = await HttpStreamTransferHelper.ReadBoundedStringWithIdleReadTimeoutAsync(
            resp, "/huge-error", "Amazon S3", CancellationToken.None, maxBytes: 4096, idleReadTimeoutOverride: TimeSpan.FromSeconds(5));

        Assert.Equal(4096, Encoding.UTF8.GetByteCount(capped));
    }

    [Fact]
    public async Task WebDavUpload_StalledPostUploadResponse_TimesOutAsRetryableIOExceptionAndRetriesToSuccess()
    {
        // P2-01 (v0.9.8): Real local HTTP server accepts PUT body on 1st attempt then stalls without sending HTTP response,
        // and returns 201 Created on 2nd attempt.
        // Verifies: (1) response wait times out as IOException(TimeoutException), NOT OperationCanceledException,
        //           (2) ExecuteWithRetryAsync retries automatically and succeeds on attempt 2!
        HttpStreamTransferHelper.IdleWriteTimeoutOverride = TimeSpan.FromMilliseconds(300);
        HttpStreamTransferHelper.UploadResponseTimeoutOverride = TimeSpan.FromMilliseconds(250);
        HttpStreamTransferHelper.RequestTimeoutOverride = TimeSpan.FromSeconds(5);

        using var serverStopCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        int putAttempt = 0;

        var serverTask = Task.Run(async () =>
        {
            try
            {
                while (!serverStopCts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(serverStopCts.Token);
                    _ = Task.Run(async () =>
                    {
                        using (tcp)
                        using (var ns = tcp.GetStream())
                        {
                            try
                            {
                                var reqBuf = new byte[8192];
                                int r = await ns.ReadAsync(reqBuf.AsMemory(0, reqBuf.Length), serverStopCts.Token);
                                string reqText = Encoding.ASCII.GetString(reqBuf, 0, Math.Max(0, r));
                                if (reqText.StartsWith("PROPFIND ", StringComparison.OrdinalIgnoreCase))
                                {
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 207 Multi-Status\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), serverStopCts.Token);
                                    return;
                                }

                                int cur = Interlocked.Increment(ref putAttempt);
                                if (cur == 1)
                                {
                                    // Stall after receiving PUT without returning response headers!
                                    await Task.Delay(TimeSpan.FromSeconds(10), serverStopCts.Token);
                                }
                                else
                                {
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 201 Created\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), serverStopCts.Token);
                                    await ns.FlushAsync(serverStopCts.Token);
                                }
                            }
                            catch { }
                        }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            string localSrc = Path.Combine(_tempRoot, "p201_dav_upload.bin");
            File.WriteAllText(localSrc, "WEBDAV_UPLOAD_PAYLOAD_OK", new UTF8Encoding(false));

            var info = new FtpConnectionInfo("127.0.0.1", port, "", "", EncryptionOption.WebDavHttp, WebDavBasePath: "/");
            await using var client = new WebDavRemoteStorageClient(info);
            await client.ConnectAsync(info, null, CancellationToken.None);

            int reconnects = 0;
            await using var engine = new FtpTransferEngine();
            var (ok, lastErr, isAuthFatal) = await engine.ExecuteWithRetryAsync(
                async tok =>
                {
                    if (Volatile.Read(ref putAttempt) == 0)
                    {
                        var ex = await Assert.ThrowsAsync<IOException>(() =>
                            client.UploadFileAsync(localSrc, "/upload.bin", createRemoteDir: false, null, tok));
                        Assert.IsNotType<OperationCanceledException>(ex);
                        Assert.IsType<TimeoutException>(ex.InnerException);
                        throw ex;
                    }
                    var st = await client.UploadFileAsync(localSrc, "/upload.bin", createRemoteDir: false, null, tok);
                    Assert.Equal(FtpStatus.Success, st);
                },
                async tok =>
                {
                    reconnects++;
                    await client.ConnectAsync(info, null, tok);
                },
                "/upload.bin",
                _ => { },
                CancellationToken.None);

            Assert.True(ok, $"Expected WebDAV upload retry to succeed, lastErr={lastErr}");
            Assert.False(isAuthFatal);
            Assert.Equal(1, reconnects);
            Assert.Equal(2, Volatile.Read(ref putAttempt));
        }
        finally
        {
            serverStopCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task S3Upload_StalledPostUploadResponse_TimesOutAsRetryableIOExceptionAndRetriesToSuccess()
    {
        // P2-01 (v0.9.8): Real local S3-compatible HTTP server stalls on 1st PutObject, then returns 200 OK on retry!
        HttpStreamTransferHelper.IdleWriteTimeoutOverride = TimeSpan.FromMilliseconds(300);
        HttpStreamTransferHelper.UploadResponseTimeoutOverride = TimeSpan.FromMilliseconds(250);
        HttpStreamTransferHelper.RequestTimeoutOverride = TimeSpan.FromSeconds(5);

        using var serverStopCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        int putAttempt = 0;

        var serverTask = Task.Run(async () =>
        {
            try
            {
                while (!serverStopCts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(serverStopCts.Token);
                    _ = Task.Run(async () =>
                    {
                        using (tcp)
                        using (var ns = tcp.GetStream())
                        {
                            try
                            {
                                var reqBuf = new byte[8192];
                                int r = await ns.ReadAsync(reqBuf.AsMemory(0, reqBuf.Length), serverStopCts.Token);
                                string reqText = Encoding.ASCII.GetString(reqBuf, 0, Math.Max(0, r));
                                if (reqText.Contains("list-type=2", StringComparison.OrdinalIgnoreCase))
                                {
                                    string listXml = "<ListBucketResult><Name>prod</Name><IsTruncated>false</IsTruncated></ListBucketResult>";
                                    string listResp = $"HTTP/1.1 200 OK\r\nContent-Type: application/xml\r\nContent-Length: {Encoding.UTF8.GetByteCount(listXml)}\r\nConnection: close\r\n\r\n{listXml}";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(listResp), serverStopCts.Token);
                                    return;
                                }

                                int cur = Interlocked.Increment(ref putAttempt);
                                if (cur == 1)
                                {
                                    await Task.Delay(TimeSpan.FromSeconds(10), serverStopCts.Token);
                                }
                                else
                                {
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nETag: \"abc123\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), serverStopCts.Token);
                                    await ns.FlushAsync(serverStopCts.Token);
                                }
                            }
                            catch { }
                        }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            string localSrc = Path.Combine(_tempRoot, "p201_s3_upload.bin");
            File.WriteAllText(localSrc, "S3_UPLOAD_PAYLOAD_OK", new UTF8Encoding(false));

            var info = new FtpConnectionInfo(
                "127.0.0.1", port, "AKIA_TEST", "SECRET_TEST",
                EncryptionOption.AmazonS3, S3Bucket: "prod", S3Region: "ap-northeast-1", S3ForcePathStyle: true, S3UseHttp: true);
            await using var client = new S3RemoteStorageClient(info);
            await client.ConnectAsync(info, null, CancellationToken.None);

            int reconnects = 0;
            await using var engine = new FtpTransferEngine();
            var (ok, lastErr, isAuthFatal) = await engine.ExecuteWithRetryAsync(
                async tok =>
                {
                    if (Volatile.Read(ref putAttempt) == 0)
                    {
                        var ex = await Assert.ThrowsAsync<IOException>(() =>
                            client.UploadFileAsync(localSrc, "/upload.bin", createRemoteDir: false, null, tok));
                        Assert.IsNotType<OperationCanceledException>(ex);
                        Assert.IsType<TimeoutException>(ex.InnerException);
                        throw ex;
                    }
                    var st = await client.UploadFileAsync(localSrc, "/upload.bin", createRemoteDir: false, null, tok);
                    Assert.Equal(FtpStatus.Success, st);
                },
                async tok =>
                {
                    reconnects++;
                    await client.ConnectAsync(info, null, tok);
                },
                "/upload.bin",
                _ => { },
                CancellationToken.None);

            Assert.True(ok, $"Expected S3 upload retry to succeed, lastErr={lastErr}");
            Assert.False(isAuthFatal);
            Assert.Equal(1, reconnects);
            Assert.Equal(2, Volatile.Read(ref putAttempt));
        }
        finally
        {
            serverStopCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    private sealed class ThrottledReadStream : Stream
    {
        private readonly int _totalChunks;
        private readonly int _chunkSize;
        private readonly int _delayMs;
        private int _chunksRead;

        public ThrottledReadStream(int totalChunks, int chunkSize, int delayMs)
        {
            _totalChunks = totalChunks;
            _chunkSize = chunkSize;
            _delayMs = delayMs;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => (long)_totalChunks * _chunkSize;
        public override long Position
        {
            get => (long)_chunksRead * _chunkSize;
            set { if (value == 0) _chunksRead = 0; }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_chunksRead >= _totalChunks) return 0;
            await Task.Delay(_delayMs, cancellationToken);
            int toFill = Math.Min(buffer.Length, _chunkSize);
            buffer.Span[..toFill].Fill((byte)'A');
            _chunksRead++;
            return toFill;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { if (offset == 0 && origin == SeekOrigin.Begin) { _chunksRead = 0; return 0; } throw new NotSupportedException(); }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task HttpUploadIdleTimeout_ContinuesActiveLongUploadPastIdleWindowAndDistinguishesUserCancel()
    {
        // P2-01 (v0.9.8):
        // Part A: Active upload taking 8 * 80ms = 640ms total EXCEEDS the 350ms idleWriteTimeout,
        //         yet succeeds completely because each chunk writes within the idle window (proving no fixed whole-upload wall-clock cutoff!).
        // Part B: User cancellation during upload propagates OperationCanceledException without retry!
        using var serverStopCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            try
            {
                while (!serverStopCts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(serverStopCts.Token);
                    _ = Task.Run(async () =>
                    {
                        using (tcp)
                        using (var ns = tcp.GetStream())
                        {
                            try
                            {
                                var headerSb = new StringBuilder();
                                byte[] b = new byte[1024];
                                int headerEnd = -1;
                                int leftoverBody = 0;
                                while (headerEnd < 0)
                                {
                                    int n = await ns.ReadAsync(b.AsMemory(0, b.Length), serverStopCts.Token);
                                    if (n <= 0) return;
                                    headerSb.Append(Encoding.ASCII.GetString(b, 0, n));
                                    headerEnd = headerSb.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal);
                                    if (headerEnd >= 0)
                                    {
                                        leftoverBody = headerSb.Length - (headerEnd + 4);
                                    }
                                }
                                string headers = headerSb.ToString(0, headerEnd);
                                if (headers.Contains("/cancel_up", StringComparison.Ordinal))
                                {
                                    await Task.Delay(TimeSpan.FromSeconds(10), serverStopCts.Token);
                                    return;
                                }
                                int contentLen = 0;
                                foreach (string line in headers.Split("\r\n"))
                                {
                                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                    {
                                        int.TryParse(line["Content-Length:".Length..].Trim(), out contentLen);
                                    }
                                }
                                int remaining = Math.Max(0, contentLen - leftoverBody);
                                while (remaining > 0)
                                {
                                    int n = await ns.ReadAsync(b.AsMemory(0, Math.Min(b.Length, remaining)), serverStopCts.Token);
                                    if (n <= 0) break;
                                    remaining -= n;
                                }
                                await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), serverStopCts.Token);
                                await ns.FlushAsync(serverStopCts.Token);
                            }
                            catch { }
                        }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = Timeout.InfiniteTimeSpan };

            // Part A: 8 chunks x 1024 B @ 80ms = ~640ms total > 350ms idleWriteTimeout -> MUST SUCCEED!
            using var slowSource = new ThrottledReadStream(totalChunks: 8, chunkSize: 1024, delayMs: 80);
            using var okResp = await HttpStreamTransferHelper.SendUploadWithIdleTimeoutAsync(
                slowSource,
                slowSource.Length,
                null,
                async (content, tok) =>
                {
                    using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Put, $"http://127.0.0.1:{port}/slow_up");
                    req.Content = content;
                    try { return await http.SendAsync(req, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, tok); }
                    finally { req.Content = null; }
                },
                "/slow_up",
                "WebDAV",
                CancellationToken.None,
                idleWriteTimeoutOverride: TimeSpan.FromMilliseconds(350),
                responseTimeoutOverride: TimeSpan.FromSeconds(5));
            Assert.Equal(System.Net.HttpStatusCode.OK, okResp.StatusCode);

            // Part B: User cancellation during stalled upload MUST throw OperationCanceledException!
            using var userCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            using var cancelSource = new MemoryStream(Encoding.UTF8.GetBytes("CANCEL_ME"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                HttpStreamTransferHelper.SendUploadWithIdleTimeoutAsync(
                    cancelSource,
                    cancelSource.Length,
                    null,
                    async (content, tok) =>
                    {
                        using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Put, $"http://127.0.0.1:{port}/cancel_up");
                        req.Content = content;
                        try { return await http.SendAsync(req, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, tok); }
                        finally { req.Content = null; }
                    },
                    "/cancel_up",
                    "WebDAV",
                    userCts.Token,
                    idleWriteTimeoutOverride: TimeSpan.FromSeconds(10),
                    responseTimeoutOverride: TimeSpan.FromSeconds(10)));
        }
        finally
        {
            serverStopCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task WebDavListing_StalledPropfindResponse_TimesOutAsIOExceptionAndRetriesInsteadOfAbortingAsCancel()
    {
        // P2-01 (v0.9.8): Listing (PROPFIND) timeout MUST throw IOException(TimeoutException), NOT TaskCanceledException,
        // so callers and ExecuteWithRetryAsync retry it cleanly rather than treating it as user cancellation!
        HttpStreamTransferHelper.RequestTimeoutOverride = TimeSpan.FromMilliseconds(250);
        HttpStreamTransferHelper.IdleReadTimeoutOverride = TimeSpan.FromMilliseconds(250);

        using var serverStopCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        int depth1Attempt = 0;

        var serverTask = Task.Run(async () =>
        {
            try
            {
                while (!serverStopCts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(serverStopCts.Token);
                    _ = Task.Run(async () =>
                    {
                        using (tcp)
                        using (var ns = tcp.GetStream())
                        {
                            try
                            {
                                var reqBuf = new byte[4096];
                                int r = await ns.ReadAsync(reqBuf.AsMemory(0, reqBuf.Length), serverStopCts.Token);
                                string reqText = Encoding.ASCII.GetString(reqBuf, 0, Math.Max(0, r));
                                if (reqText.Contains("Depth: 0", StringComparison.OrdinalIgnoreCase))
                                {
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 207 Multi-Status\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), serverStopCts.Token);
                                    return;
                                }

                                int cur = Interlocked.Increment(ref depth1Attempt);
                                if (cur == 1)
                                {
                                    // Stall without sending PROPFIND response!
                                    await Task.Delay(TimeSpan.FromSeconds(10), serverStopCts.Token);
                                }
                                else
                                {
                                    string xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response><d:response><d:href>/ok.txt</d:href><d:propstat><d:prop><d:resourcetype/><d:getcontentlength>5</d:getcontentlength></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>";
                                    string resp = $"HTTP/1.1 207 Multi-Status\r\nContent-Type: application/xml\r\nContent-Length: {Encoding.UTF8.GetByteCount(xml)}\r\nConnection: close\r\n\r\n{xml}";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(resp), serverStopCts.Token);
                                    await ns.FlushAsync(serverStopCts.Token);
                                }
                            }
                            catch { }
                        }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            var info = new FtpConnectionInfo("127.0.0.1", port, "", "", EncryptionOption.WebDavHttp, WebDavBasePath: "/");
            await using var client = new WebDavRemoteStorageClient(info);
            await client.ConnectAsync(info, null, CancellationToken.None);

            FtpListItem[]? listed = null;
            await using var engine = new FtpTransferEngine();
            var (ok, lastErr, _) = await engine.ExecuteWithRetryAsync(
                async tok =>
                {
                    if (Volatile.Read(ref depth1Attempt) == 0)
                    {
                        var ex = await Assert.ThrowsAsync<IOException>(() =>
                            client.GetListingAsync("/", FtpListOption.Auto, tok));
                        Assert.IsNotType<OperationCanceledException>(ex);
                        Assert.IsType<TimeoutException>(ex.InnerException);
                        throw ex;
                    }
                    listed = await client.GetListingAsync("/", FtpListOption.Auto, tok);
                },
                async tok => await client.ConnectAsync(info, null, tok),
                "/",
                _ => { },
                CancellationToken.None);

            Assert.True(ok, $"Expected WebDAV PROPFIND retry to succeed, lastErr={lastErr}");
            Assert.NotNull(listed);
            Assert.Single(listed!);
            Assert.Equal("ok.txt", listed![0].Name);
        }
        finally
        {
            serverStopCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task HttpStreamTransferHelper_ReadStringWithIdleReadTimeout_DecodesUtf8BomUtf16LeUtf16BeAndCharsetHeaders()
    {
        // P2-01 (v0.9.9): Verify UTF-8, UTF-8 with BOM, UTF-16 LE (with/without BOM), UTF-16 BE (with/without BOM),
        // and ISO-8859-1 / Shift_JIS responses all decode cleanly and parse with XDocument.Parse!
        const string sampleXml = "<?xml version=\"1.0\"?><root><name>設計書_café</name></root>";

        // 1) UTF-8 (no BOM)
        using (var resp = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.ByteArrayContent(new UTF8Encoding(false).GetBytes(sampleXml))
        })
        {
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/xml") { CharSet = "utf-8" };
            string decoded = await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, "/utf8", "WebDAV", CancellationToken.None);
            Assert.Equal(sampleXml, decoded);
            Assert.Equal("設計書_café", System.Xml.Linq.XDocument.Parse(decoded).Root!.Element("name")!.Value);
        }

        // 2) UTF-8 with BOM (both with charset=utf-8 and without charset) -> BOM MUST be stripped so XDocument.Parse succeeds!
        byte[] utf8WithBom = Encoding.UTF8.GetPreamble().Concat(new UTF8Encoding(false).GetBytes(sampleXml)).ToArray();
        foreach (string? cs in new string?[] { "utf-8", null })
        {
            using var resp = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.ByteArrayContent(utf8WithBom)
            };
            resp.Content.Headers.ContentType = cs == null
                ? new System.Net.Http.Headers.MediaTypeHeaderValue("application/xml")
                : new System.Net.Http.Headers.MediaTypeHeaderValue("application/xml") { CharSet = cs };
            string decoded = await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, "/utf8-bom", "WebDAV", CancellationToken.None);
            Assert.NotEqual('\uFEFF', decoded[0]);
            Assert.Equal(sampleXml, decoded);
            Assert.Equal("設計書_café", System.Xml.Linq.XDocument.Parse(decoded).Root!.Element("name")!.Value);
        }

        // 3) UTF-16 LE with BOM (charset=utf-16 AND no charset) + UTF-16 LE without BOM (charset=utf-16le)
        byte[] utf16LeBom = Encoding.Unicode.GetPreamble().Concat(new UnicodeEncoding(bigEndian: false, byteOrderMark: false).GetBytes(sampleXml)).ToArray();
        foreach (string? cs in new string?[] { "utf-16", null })
        {
            using var resp = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.ByteArrayContent(utf16LeBom)
            };
            resp.Content.Headers.ContentType = cs == null
                ? new System.Net.Http.Headers.MediaTypeHeaderValue("application/xml")
                : new System.Net.Http.Headers.MediaTypeHeaderValue("application/xml") { CharSet = cs };
            string decoded = await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, "/utf16le-bom", "WebDAV", CancellationToken.None);
            Assert.NotEqual('\uFEFF', decoded[0]);
            Assert.Equal(sampleXml, decoded);
            Assert.Equal("設計書_café", System.Xml.Linq.XDocument.Parse(decoded).Root!.Element("name")!.Value);
        }

        byte[] utf16LeNoBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: false).GetBytes(sampleXml);
        using (var resp = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.ByteArrayContent(utf16LeNoBom)
        })
        {
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/xml") { CharSet = "utf-16le" };
            string decoded = await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, "/utf16le-nobom", "WebDAV", CancellationToken.None);
            Assert.Equal(sampleXml, decoded);
            Assert.Equal("設計書_café", System.Xml.Linq.XDocument.Parse(decoded).Root!.Element("name")!.Value);
        }

        // 4) UTF-16 BE with BOM (charset=utf-16 AND no charset) + UTF-16 BE without BOM (charset=utf-16be)
        byte[] utf16BeBom = Encoding.BigEndianUnicode.GetPreamble().Concat(new UnicodeEncoding(bigEndian: true, byteOrderMark: false).GetBytes(sampleXml)).ToArray();
        foreach (string? cs in new string?[] { "utf-16", "utf-16be", null })
        {
            using var resp = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.ByteArrayContent(utf16BeBom)
            };
            resp.Content.Headers.ContentType = cs == null
                ? new System.Net.Http.Headers.MediaTypeHeaderValue("application/xml")
                : new System.Net.Http.Headers.MediaTypeHeaderValue("application/xml") { CharSet = cs };
            string decoded = await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, "/utf16be-bom", "WebDAV", CancellationToken.None);
            Assert.NotEqual('\uFEFF', decoded[0]);
            Assert.Equal(sampleXml, decoded);
            Assert.Equal("設計書_café", System.Xml.Linq.XDocument.Parse(decoded).Root!.Element("name")!.Value);
        }

        byte[] utf16BeNoBom = new UnicodeEncoding(bigEndian: true, byteOrderMark: false).GetBytes(sampleXml);
        using (var resp = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.ByteArrayContent(utf16BeNoBom)
        })
        {
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/xml") { CharSet = "utf-16be" };
            string decoded = await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, "/utf16be-nobom", "WebDAV", CancellationToken.None);
            Assert.Equal(sampleXml, decoded);
            Assert.Equal("設計書_café", System.Xml.Linq.XDocument.Parse(decoded).Root!.Element("name")!.Value);
        }

        // 5) Legacy non-UTF-8 charset (ISO-8859-1)
        const string latinXml = "<?xml version=\"1.0\" encoding=\"iso-8859-1\"?><root><name>café</name></root>";
        using (var resp = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.ByteArrayContent(Encoding.Latin1.GetBytes(latinXml))
        })
        {
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/xml") { CharSet = "iso-8859-1" };
            string decoded = await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, "/latin1", "WebDAV", CancellationToken.None);
            Assert.Equal("café", System.Xml.Linq.XDocument.Parse(decoded).Root!.Element("name")!.Value);
        }
    }

    [Fact]
    public async Task WebDavListing_Utf16LeAndUtf16BeMultiStatusResponses_ParseEndToEndOverHttp()
    {
        // P2-01 (v0.9.9): Real local HTTP WebDAV server returning RFC 4918 UTF-16 LE (/le) and UTF-16 BE (/be)
        // 207 Multi-Status XML responses MUST be listed and parsed cleanly without XmlException!
        using var serverStopCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            try
            {
                while (!serverStopCts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(serverStopCts.Token);
                    _ = Task.Run(async () =>
                    {
                        using (tcp)
                        using (var ns = tcp.GetStream())
                        {
                            try
                            {
                                var reqBuf = new byte[4096];
                                int r = await ns.ReadAsync(reqBuf.AsMemory(0, reqBuf.Length), serverStopCts.Token);
                                string reqText = Encoding.ASCII.GetString(reqBuf, 0, Math.Max(0, r));
                                if (reqText.Contains("Depth: 0", StringComparison.OrdinalIgnoreCase))
                                {
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 207 Multi-Status\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), serverStopCts.Token);
                                    return;
                                }

                                bool isBe = reqText.Contains("/be/", StringComparison.OrdinalIgnoreCase);
                                string dirPath = isBe ? "/be" : "/le";
                                string xml =
                                    $"<?xml version=\"1.0\" encoding=\"utf-16\"?>" +
                                    $"<d:multistatus xmlns:d=\"DAV:\">" +
                                    $"<d:response><d:href>{dirPath}/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>" +
                                    $"<d:response><d:href>{dirPath}/%E8%A8%AD%E8%A8%88%E6%9B%B8.txt</d:href><d:propstat><d:prop><d:resourcetype/><d:getcontentlength>42</d:getcontentlength></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>" +
                                    $"</d:multistatus>";
                                Encoding enc = isBe ? Encoding.BigEndianUnicode : Encoding.Unicode;
                                byte[] body = enc.GetPreamble().Concat(enc.GetBytes(xml)).ToArray();
                                string header = $"HTTP/1.1 207 Multi-Status\r\nContent-Type: application/xml; charset=utf-16\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                                await ns.WriteAsync(Encoding.ASCII.GetBytes(header), serverStopCts.Token);
                                await ns.WriteAsync(body, serverStopCts.Token);
                                await ns.FlushAsync(serverStopCts.Token);
                            }
                            catch { }
                        }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            var info = new FtpConnectionInfo("127.0.0.1", port, "", "", EncryptionOption.WebDavHttp, WebDavBasePath: "/");
            await using var client = new WebDavRemoteStorageClient(info);
            await client.ConnectAsync(info, null, CancellationToken.None);

            var leItems = await client.GetListingAsync("/le", FtpListOption.Auto, CancellationToken.None);
            Assert.Single(leItems);
            Assert.Equal("設計書.txt", leItems[0].Name);
            Assert.Equal(42L, leItems[0].Size);

            var beItems = await client.GetListingAsync("/be", FtpListOption.Auto, CancellationToken.None);
            Assert.Single(beItems);
            Assert.Equal("設計書.txt", beItems[0].Name);
            Assert.Equal(42L, beItems[0].Size);
        }
        finally
        {
            serverStopCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }
}

