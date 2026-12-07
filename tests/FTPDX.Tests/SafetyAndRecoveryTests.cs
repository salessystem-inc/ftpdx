using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FTPDX;
using FTPDX.Setup;
using Xunit;

namespace FTPDX.Tests;

public sealed class SafetyAndRecoveryTests : IDisposable
{
    private readonly string _tempRoot;

    public SafetyAndRecoveryTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ftpdx_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        UploadRecoveryJournal.JournalDirectoryOverride = Path.Combine(_tempRoot, "journal");
    }

    public void Dispose()
    {
        UploadRecoveryJournal.JournalDirectoryOverride = null;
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
    public void RemotePathsConflict_BlocksParentDirAndAllPathAliases()
    {
        var entry = new UploadJournalEntry
        {
            Id = "j1",
            ResourceKey = "example.com|21|user",
            RemotePath = "/public_html/app/config.php",
            TempRemotePath = "/public_html/app/.config.php.abc.ftpdxtmp",
            OldRemotePath = "/public_html/app/.config.php.abc.ftpdxold",
            StagedCurrentMainRemotePath = "/public_html/app/.config.php.def.ftpdxcur",
            State = UploadJournalState.RollbackPending
        };

        // Parent & ancestor directories
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html/app", opIsDir: true));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html", opIsDir: true));
        // Direct access to old / temp / staged-current
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, entry.OldRemotePath, opIsDir: false));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, entry.TempRemotePath, opIsDir: false));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, entry.StagedCurrentMainRemotePath, opIsDir: false));
        // P1-05: Remote path alias bypass attempts
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html/app/./config.php", opIsDir: false));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html/other/../app/config.php", opIsDir: false));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html//app///config.php", opIsDir: false));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/PUBLIC_HTML/APP/CONFIG.PHP", opIsDir: false));
        // Unrelated sibling directory is not blocked
        Assert.False(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html/app2", opIsDir: true));
    }

    [Fact]
    public void Journal_MigratesV074NumericRollbackPending_AndProtectsAmbiguousV075Numeric()
    {
        string jDir = UploadRecoveryJournal.JournalDirectoryOverride!;
        Directory.CreateDirectory(jDir);
        string jPath = UploadRecoveryJournal.JournalPath;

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
        File.WriteAllText(jPath, legacyJson, new UTF8Encoding(false));

        var loaded = UploadRecoveryJournal.LoadForResourceStrict("example.com|21|user");
        Assert.Equal(2, loaded.Count);
        Assert.Equal(UploadJournalState.RollbackPending, loaded.Find(x => x.Id == "legacy-074")!.State);
        Assert.Equal(UploadJournalState.ManualReviewRequired, loaded.Find(x => x.Id == "legacy-075")!.State);
    }

    [Fact]
    public void Journal_RejectsMissingSha256_InvalidState_AndCorruptGenerationSidecar()
    {
        string jDir = UploadRecoveryJournal.JournalDirectoryOverride!;
        Directory.CreateDirectory(jDir);

        // P2-08: Missing EntriesSha256 must be rejected
        string missingHashJson = """
        {
          "SchemaVersion": 2,
          "Generation": 1,
          "UpdatedAtUtc": "2026-12-07T00:00:00Z",
          "EntriesSha256": "",
          "Entries": []
        }
        """;
        File.WriteAllText(UploadRecoveryJournal.JournalPath, missingHashJson, new UTF8Encoding(false));
        Assert.Throws<NonRetryableTransferException>(() =>
            UploadRecoveryJournal.LoadForResourceStrict("example.com|21|user"));

        // P2-08: Corrupt generation sidecar must throw instead of silently returning null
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
    public void Installer_RejectsEmptyAllowList_InvalidSchema_AndDisallowedPathsInMarker()
    {
        string dir = Path.Combine(_tempRoot, "bad_tx");
        Directory.CreateDirectory(dir);
        string txPath = Path.Combine(dir, "._ftpdx_tx.json");

        // P1-04: Empty AllowedInstalledRelativePaths on Installing state must be rejected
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

        // P1-04: Unknown SchemaVersion=99 must be rejected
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

        // P1-04: Non-FTPDX arbitrary file in AllowedInstalledRelativePaths must be rejected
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

        // P2-09: Preparing marker validates, cleans stageDir, and leaves empty directory ready for reinstall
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

        // P2-10: Rollback removes ja.json AND empty lang\ directory so ValidateTargetDirectoryForInstall passes!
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

        // Target file has DIFFERENT content than original backed-up hash, and rollback source is missing!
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

        // P1-03: Must NOT silently skip missing backup or delete marker/rollbackDir
        Assert.Throws<IOException>(() =>
            InstallerEngine.RecoverIncompleteTransactionUnlocked(installDir, isJapanese: false, null));
        Assert.True(File.Exists(markerPath));
        Assert.True(Directory.Exists(rbDir));
    }

    [Fact]
    public void Installer_LegacyV075TransactionMarker_MigratesAndRecoversSafely()
    {
        string installDir = Path.Combine(_tempRoot, "ftpdx_legacy075");
        Directory.CreateDirectory(installDir);
        string rbDir = Path.Combine(installDir, "._ftpdx_rollback_old075");
        Directory.CreateDirectory(rbDir);
        File.WriteAllText(Path.Combine(rbDir, "FTPDX.exe"), "OLD_075_BINARY");

        // v0.7.5 format (no SchemaVersion, no TransactionId, no AllowedInstalledRelativePaths)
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

        // P2-11: Legacy marker is safely recognized and restores OLD_075_BINARY
        Assert.True(InstallerEngine.TryReadValidatedTransaction(installDir, out var migrated, out _));
        Assert.NotNull(migrated);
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
}
