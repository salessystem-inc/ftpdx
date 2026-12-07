using System;
using System.IO;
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

        Assert.NotEqual(a, b); // P1-01: case-sensitive FTP username
        Assert.NotEqual(a, c); // P1-01: encryption mode differs
        Assert.Equal(a, d);    // host is case-insensitive
    }

    [Fact]
    public void ResourceKey_MatchesAcrossDifferentEncryptionModes_ForSameAccount()
    {
        string autoKey = FtpTransferEngine.BuildResourceKey("FTP.Example.Com", 21, "UserA");
        string explicitKey = FtpTransferEngine.BuildResourceKey("ftp.example.com", 21, "UserA");
        string otherUser = FtpTransferEngine.BuildResourceKey("ftp.example.com", 21, "usera");

        Assert.Equal(autoKey, explicitKey); // P2-14: shared resource lock across Auto & Explicit FTPS
        Assert.NotEqual(autoKey, otherUser);
    }

    [Fact]
    public void IsPathUnderDirectory_DoesNotMatchSiblingPrefix()
    {
        string dir = Path.Combine(_tempRoot, "data");
        string inside = Path.Combine(dir, "config.php");
        string sibling = Path.Combine(_tempRoot, "database", "config.php");

        Assert.True(FtpTransferEngine.IsPathUnderDirectory(inside, dir));
        Assert.False(FtpTransferEngine.IsPathUnderDirectory(sibling, dir)); // P2-13
    }

    [Fact]
    public void ValidateExactRemotePath_PreservesTrailingSpacesAndBackslash_RejectsControlChars()
    {
        Assert.Equal("/folder /file\\name ", FtpTransferEngine.ValidateExactRemotePath("/folder /file\\name "));
        Assert.Throws<ArgumentException>(() => FtpTransferEngine.ValidateExactRemotePath("/bad\r\npath"));
        Assert.Throws<ArgumentException>(() => FtpTransferEngine.ValidateExactRemotePath("/bad\0path"));
    }

    [Fact]
    public void RemotePathsConflict_BlocksParentFolderDeleteAndRenameAndTempOldDirectAccess()
    {
        var entry = new UploadJournalEntry
        {
            Id = "j1",
            ResourceKey = "example.com|21|user",
            RemotePath = "/public_html/app/config.php",
            TempRemotePath = "/public_html/app/.config.php.abc.ftpdxtmp",
            OldRemotePath = "/public_html/app/.config.php.abc.ftpdxold",
            State = UploadJournalState.RollbackPending
        };

        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html/app", opIsDir: true)); // parent dir!
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html", opIsDir: true));     // ancestor dir!
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, entry.OldRemotePath, opIsDir: false));
        Assert.True(UploadRecoveryJournal.EntryBlocksOperation(entry, entry.TempRemotePath, opIsDir: false));
        Assert.False(UploadRecoveryJournal.EntryBlocksOperation(entry, "/public_html/app2", opIsDir: true));
    }

    [Fact]
    public void Journal_MigratesV074NumericRollbackPending_AndProtectsAmbiguousV075Numeric()
    {
        string jDir = UploadRecoveryJournal.JournalDirectoryOverride!;
        Directory.CreateDirectory(jDir);
        string jPath = UploadRecoveryJournal.JournalPath;

        // v0.7.4 entry: no OwnerProcessId, State=5 means RollbackPending
        // v0.7.5 entry: OwnerProcessId=999999, State=5 was shifted -> must become ManualReviewRequired!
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

        // Corrupt primary journal after saving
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
    public void Installer_CleanupPendingTransaction_DeletesRollbackInsteadOfRollingBackNewVersion()
    {
        string installDir = Path.Combine(_tempRoot, "ftpdx_committed");
        Directory.CreateDirectory(installDir);
        string rbDir = Path.Combine(installDir, "._ftpdx_rollback_test");
        Directory.CreateDirectory(rbDir);

        File.WriteAllText(Path.Combine(installDir, "FTPDX.exe"), "NEW_VERSION");
        File.WriteAllText(Path.Combine(installDir, "install_manifest.txt"), "FTPDX.exe");
        File.WriteAllText(Path.Combine(rbDir, "FTPDX.exe"), "OLD_VERSION");

        var tx = new InstallTransactionRecord
        {
            TransactionId = "tx123",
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

        // P1-08: Must preserve NEW_VERSION and clean up rollback dir + marker
        Assert.Equal("NEW_VERSION", File.ReadAllText(Path.Combine(installDir, "FTPDX.exe")));
        Assert.False(Directory.Exists(rbDir));
        Assert.False(File.Exists(Path.Combine(installDir, "._ftpdx_tx.json")));
    }
}
