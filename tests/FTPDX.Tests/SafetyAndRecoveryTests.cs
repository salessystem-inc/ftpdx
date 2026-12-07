using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
        InstallerEngine.UserDataDirOverride = Path.Combine(_tempRoot, "userdata");
    }

    public void Dispose()
    {
        UploadRecoveryJournal.JournalDirectoryOverride = null;
        InstallerEngine.UserDataDirOverride = null;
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
        // P1-01: Authentic v0.7.6 SchemaVersion=2 JSON (without StagedCurrentMainRemotePath) & its real v0.7.6 hash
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

        // Must load cleanly and migrate to SchemaVersion=3 (Generation 6) without treating as corrupt!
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
        // P1-01: Authentic v0.7.7 SchemaVersion=2 JSON (with StagedCurrentMainRemotePath) & its real v0.7.7 hash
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
        // P2-09: When generation sidecar exists (e.g. gen=10), dropping an old array JSON must NOT bypass generation check!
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

        // 1. Missing EntriesSha256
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

        // 2. Undefined numeric State (999) inside SchemaVersion 3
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

        // 3. Unknown string State inside SchemaVersion 3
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

        // 4. Corrupt generation sidecar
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

        // P2-08: SchemaVersion 2 non-legacy Installing marker missing BackedUpFileMetadata SHA-256 must be rejected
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
    public void Installer_OrphanedInitialTxTmpFile_IsRecognizedAsRecoverable_WhileUnrelatedFileBlocked()
    {
        // P2-10: Interrupted write of ._ftpdx_tx.json.<32hex>.tmp in fresh folder must allow reinstall
        string dir = Path.Combine(_tempRoot, "ftpdx_orphan_tmp");
        Directory.CreateDirectory(dir);
        string orphanTmp = Path.Combine(dir, $"._ftpdx_tx.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(orphanTmp, "{\n  \"SchemaVersion\": 2,\n  \"TransactionId\": \"abc", new UTF8Encoding(false));

        Assert.True(InstallerEngine.IsVerifiedOrphanedTxTempFile(dir, orphanTmp, isJapanese: false));
        InstallerEngine.ValidateTargetDirectoryForInstall(dir, isJapanese: false);

        // Adding a fake unrelated .tmp without FTPDX signature must still be rejected
        string unrelatedTmp = Path.Combine(dir, $"._ftpdx_tx.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(unrelatedTmp, "unrelated user text", new UTF8Encoding(false));
        Assert.False(InstallerEngine.IsVerifiedOrphanedTxTempFile(dir, unrelatedTmp, isJapanese: false));
        Assert.Throws<InvalidOperationException>(() =>
            InstallerEngine.ValidateTargetDirectoryForInstall(dir, isJapanese: false));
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
        // P2-07: Legacy v0.7.5 marker -> saved as RollbackFailed -> must remain readable & recoverable on retry!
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

        // First recovery fails because FTPDX.exe is temporarily missing in rbDir -> writes RollbackFailed in SchemaVersion 2
        Assert.Throws<IOException>(() =>
            InstallerEngine.RecoverIncompleteTransactionUnlocked(installDir, isJapanese: false, null));

        // Now restore backup file and retry recovery: must still pass TryReadValidatedTransaction and restore cleanly!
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
    public void Installer_CheckPendingRecoveryJournal_DetectsUnresolvedAndCorruptJournals()
    {
        // P1-04: Must detect unresolved entries AND unreadable journals so uninstall protects them
        string userDir = InstallerEngine.UserDataDir;
        Directory.CreateDirectory(userDir);
        string jPath = Path.Combine(userDir, "recovery_journal.json");

        // Unresolved journal entry
        File.WriteAllText(jPath, """
        {
          "SchemaVersion": 3,
          "Generation": 2,
          "EntriesSha256": "abc",
          "Entries": [
            { "Id": "r1", "Host": "prod.example.com", "State": "ManualReviewRequired" }
          ]
        }
        """, new UTF8Encoding(false));

        var check1 = InstallerEngine.CheckPendingRecoveryJournal(isJapanese: false);
        Assert.True(check1.HasUnresolvedOrUnreadableJournal);
        Assert.Equal(1, check1.PendingCount);
        Assert.Contains("prod.example.com", check1.AffectedHosts);

        // Corrupt journal must ALSO be protected
        File.WriteAllText(jPath, "{ broken json", new UTF8Encoding(false));
        var check2 = InstallerEngine.CheckPendingRecoveryJournal(isJapanese: false);
        Assert.True(check2.HasUnresolvedOrUnreadableJournal);
    }

    [Fact]
    public void Installer_Uninstall_RecoversIncompleteTransactionAndProtectsRecoveryJournal()
    {
        // P1-04 & P2-11: Uninstall recovers incomplete tx before removing files AND preserves unresolved recovery journal!
        string installDir = Path.Combine(_tempRoot, "ftpdx_uninstall_test");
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
        File.WriteAllText(journalPath, """{"SchemaVersion":3,"Generation":1,"Entries":[{"Id":"keep1","Host":"srv.example.com","State":"RollbackPending"}]}""", new UTF8Encoding(false));

        var outcome = InstallerEngine.Uninstall(installDir, removeUserData: true, isJapanese: false, _ => { });

        // Incomplete transaction cleaned up AND app uninstalled
        Assert.False(File.Exists(Path.Combine(installDir, "._ftpdx_tx.json")));
        Assert.False(Directory.Exists(stageDir));
        Assert.False(File.Exists(Path.Combine(installDir, "FTPDX.exe")));

        // Normal settings deleted, BUT unresolved recovery journal preserved!
        Assert.True(outcome.PreservedRecoveryJournal);
        Assert.False(File.Exists(Path.Combine(userDir, "settings.json")));
        Assert.True(File.Exists(journalPath));
    }
}
