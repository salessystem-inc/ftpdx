using System;
using System.Collections.Generic;
using System.Globalization;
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
using Xunit;

namespace FTPDX.Core.Tests;

[Collection("FtpdxSequentialTests")]
public sealed class Schema13UpgradeCompatibilityTests
{
    private const string Resource = "journal.test|21|user";
    private const long Generation = 41;

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions Compact = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static string Sha(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private sealed class JournalScope : IDisposable
    {
        private readonly string? _previous = UploadRecoveryJournal.JournalDirectoryOverride;
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), $"ftpdx_schema13_upgrade_{Guid.NewGuid():N}");

        public JournalScope()
        {
            Directory.CreateDirectory(DirectoryPath);
            UploadRecoveryJournal.JournalDirectoryOverride = DirectoryPath;
        }

        public void Dispose()
        {
            UploadRecoveryJournal.JournalDirectoryOverride = _previous;
            try { Directory.Delete(DirectoryPath, recursive: true); } catch { }
        }
    }

    private static LegacySchema13Entry277 LegacyEntry(
        string id = "legacy-277-1",
        string remotePath = "/site/index.php",
        string host = "journal.test",
        int port = 21,
        string user = "user") => new()
    {
        Id = id,
        ResourceKey = $"{host}|{port}|{user}",
        SiteKey = $"{host}|{port}|{user}|0",
        Host = host,
        Port = port,
        User = user,
        RemotePath = remotePath,
        TempRemotePath = $"{remotePath}.legacy.ftpdxtmp",
        ExpectedNewSize = 123,
        State = UploadJournalState.TempUploaded,
        OwnerInstanceId = "old-process",
        OwnerProcessId = 999999,
        OwnerProcessStartUtcTicks = 1,
        UpdatedAtUtc = "2026-12-27T00:00:00Z",
        RetainedServerAuxiliaryPaths = new() { $"{remotePath}.legacy.ftpdxold" }
    };

    private static void WriteSchema13<T>(List<T> entries, string? checksumOverride = null, int schemaVersion = 13, long generation = Generation)
    {
        string checksum = checksumOverride ?? Sha(JsonSerializer.Serialize(entries, Pretty));
        string json = JsonSerializer.Serialize(new
        {
            SchemaVersion = schemaVersion,
            Generation = generation,
            UpdatedAtUtc = "2026-12-27T00:00:00Z",
            EntriesSha256 = checksum,
            Entries = entries
        }, Pretty);
        File.WriteAllText(UploadRecoveryJournal.JournalPath, json, new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, generation.ToString(CultureInfo.InvariantCulture), new UTF8Encoding(false));
    }

    private static void WriteLegacyWal<T>(string op, string id, T? entry, long generation = Generation)
    {
        string prevH = Sha($"URJ-WAL-V1|{generation}");
        string entryJson = entry is null ? "" : JsonSerializer.Serialize(entry, Compact);
        string h = Sha($"{prevH}|{generation}|1|{op}|{id}|{entryJson}");
        var record = new { G = generation, Seq = 1, Op = op, Id = id, Entry = entry, PrevH = prevH, H = h };
        File.WriteAllText(UploadRecoveryJournal.WalPath,
            JsonSerializer.Serialize(record, Compact) + "\n", new UTF8Encoding(false));
    }

    // T01: Pre-v2.7.8 (47-property) Schema 13 non-empty primary -> auto-migrates to Schema 14 without inventing OriginJobId
    [Fact]
    public void LegacySchema13NonemptyPrimary_IsMigratedWithoutInventingOriginJobId()
    {
        using var scope = new JournalScope();
        WriteSchema13(new List<LegacySchema13Entry277> { LegacyEntry() });

        var loaded = UploadRecoveryJournal.LoadForResourceStrict(Resource);
        var entry = Assert.Single(loaded);
        Assert.Equal("legacy-277-1", entry.Id);
        Assert.Equal("/site/index.php", entry.RemotePath);
        Assert.Equal("/site/index.php.legacy.ftpdxtmp", entry.TempRemotePath);
        Assert.Equal(123, entry.ExpectedNewSize);
        Assert.Equal(UploadJournalState.TempUploaded, entry.State);
        Assert.Equal("/site/index.php.legacy.ftpdxold", Assert.Single(entry.RetainedServerAuxiliaryPaths));
        Assert.Equal("", entry.OriginJobId);

        using var persistedDoc = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
        Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, persistedDoc.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal(Generation + 1, persistedDoc.RootElement.GetProperty("Generation").GetInt64());
        Assert.Equal(AutoRecovery3SessionDiagnostics.CurrentAppVersion, persistedDoc.RootElement.GetProperty("WrittenByAppVersion").GetString());
        // Reload after migration stays healthy!
        var reloaded = UploadRecoveryJournal.LoadForResourceStrict(Resource);
        Assert.Single(reloaded);
    }

    // T02: Empty Schema 13 primary + Pre-v2.7.8 pending U WAL -> replays and migrates without losing entry or inventing OriginJobId
    [Fact]
    public void LegacySchema13EmptyPrimary_WithPendingUpdateWal_ReplaysWithoutInventingOriginJobId()
    {
        using var scope = new JournalScope();
        WriteSchema13(new List<LegacySchema13Entry277>());
        WriteLegacyWal("U", "legacy-277-1", LegacyEntry());

        var entry = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(Resource));
        Assert.Equal("legacy-277-1", entry.Id);
        Assert.Equal(UploadJournalState.TempUploaded, entry.State);
        Assert.Equal("", entry.OriginJobId);
        Assert.False(File.Exists(UploadRecoveryJournal.WalPath));

        using var persistedDoc = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
        Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, persistedDoc.RootElement.GetProperty("SchemaVersion").GetInt32());
    }

    // T04a: Empty Schema 13 primary without WAL
    [Fact]
    public void LegacySchema13EmptyPrimary_WithoutWal_Loads()
    {
        using var scope = new JournalScope();
        WriteSchema13(new List<LegacySchema13Entry277>());
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(Resource));
    }

    // T03: Post-v2.7.8 Schema 13 (48-property with OriginJobId) -> migrates to Schema 14 preserving OriginJobId
    [Fact]
    public void Schema13AfterV278_WithOriginJobId_StillLoads()
    {
        using var scope = new JournalScope();
        WriteSchema13(new List<Schema13Entry278To2719>
        {
            new()
            {
                Id = "new-shape-1", ResourceKey = Resource, Host = "journal.test",
                Port = 21, User = "user", RemotePath = "/current.php", OriginJobId = "original-job-1"
            }
        });
        var entry = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(Resource));
        Assert.Equal("original-job-1", entry.OriginJobId);
        using var persistedDoc = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
        Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, persistedDoc.RootElement.GetProperty("SchemaVersion").GetInt32());
    }

    // T04b: Entryless delete WAL ("D") compatible for Schema 13
    [Fact]
    public void EntrylessDeleteWal_IsCompatibleForBothSchema13Layouts()
    {
        using var scope = new JournalScope();
        WriteSchema13(new List<Schema13Entry278To2719>
        {
            new()
            {
                Id = "to-delete", ResourceKey = Resource, Host = "journal.test",
                Port = 21, User = "user", RemotePath = "/done.php", OriginJobId = "job-1"
            }
        });
        WriteLegacyWal<Schema13Entry278To2719>("D", "to-delete", null);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(Resource));
    }

    // T07a: Invalid legacy checksum rejected with IntegrityHashMismatch and original preserved untouched
    [Fact]
    public void InvalidLegacyChecksum_IsRejectedAndOriginalFilesArePreserved()
    {
        using var scope = new JournalScope();
        WriteSchema13(new List<LegacySchema13Entry277> { LegacyEntry() }, checksumOverride: new string('0', 64));
        byte[] before = File.ReadAllBytes(UploadRecoveryJournal.JournalPath);

        var ex = Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.LoadForResourceStrict(Resource));
        Assert.Equal(JournalLoadFailureKind.IntegrityHashMismatch, ex.JournalFailureKind);
        Assert.Equal(before, File.ReadAllBytes(UploadRecoveryJournal.JournalPath));
    }

    // T07b: Unsupported future schema (SchemaVersion=99) classified distinctly without creating .corrupt copies
    [Fact]
    public void UnsupportedFutureSchema_IsClassifiedDistinctly_PreservesOriginalWithoutCorruptCopy()
    {
        using var scope = new JournalScope();
        WriteSchema13(new List<Schema13Entry278To2719>(), schemaVersion: 99);
        byte[] before = File.ReadAllBytes(UploadRecoveryJournal.JournalPath);

        var preflight = UploadRecoveryJournal.PreflightCheckAndMigrateStrict();
        Assert.False(preflight.IsHealthy);
        Assert.Equal(JournalLoadFailureKind.UnsupportedFutureSchema, preflight.FailureKind);
        Assert.False(preflight.BackupCopySucceeded);
        Assert.Null(preflight.BackupCopyPath);
        Assert.Empty(Directory.GetFiles(scope.DirectoryPath, "*.corrupt.*"));
        Assert.Equal(before, File.ReadAllBytes(UploadRecoveryJournal.JournalPath));
    }

    // T08: I/O / sharing violation classified as IoOrPermissionError (NOT corrupt!)
    [Fact]
    public void SharedLockIoError_IsClassifiedAsIoOrPermissionError_NotCorrupt()
    {
        using var scope = new JournalScope();
        WriteSchema13(new List<LegacySchema13Entry277> { LegacyEntry() });

        if (OperatingSystem.IsWindows())
        {
            using var exclusiveLock = new FileStream(UploadRecoveryJournal.JournalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var preflight = UploadRecoveryJournal.PreflightCheckAndMigrateStrict();
            Assert.False(preflight.IsHealthy);
            Assert.Equal(JournalLoadFailureKind.IoOrPermissionError, preflight.FailureKind);
            Assert.Empty(Directory.GetFiles(scope.DirectoryPath, "*.corrupt.*"));
        }
        else
        {
            // On Unix (macOS/Linux), FileShare.None does not enforce mandatory read-locking across fds in-process;
            // replacing JournalPath with a directory triggers a deterministic IOException/UnauthorizedAccessException on open.
            File.Delete(UploadRecoveryJournal.JournalPath);
            Directory.CreateDirectory(UploadRecoveryJournal.JournalPath);
            var preflight = UploadRecoveryJournal.PreflightCheckAndMigrateStrict();
            Assert.False(preflight.IsHealthy);
            Assert.Equal(JournalLoadFailureKind.IoOrPermissionError, preflight.FailureKind);
            Assert.Empty(Directory.GetFiles(scope.DirectoryPath, "*.corrupt.*"));
        }
    }

    // T10: Crash after primary Gen=42 & GenSidecar=42 written BEFORE old Gen=41 WAL deleted ->
    //      Next startup safely discards stale Gen=41 WAL without double-applying or failing!
    [Fact]
    public void CrashAfterMigrationBeforeOldWalDelete_RecoversCleanlyWithoutDoubleApply()
    {
        using var scope = new JournalScope();
        // Simulate state right after Schema 14 primary (Gen=42) & sidecar (42) were persisted,
        // while old Gen=41 WAL was still on disk before File.Delete(WalPath)!
        var entry = new UploadJournalEntry
        {
            Id = "migrated-ok", ResourceKey = Resource, Host = "journal.test", Port = 21, User = "user",
            RemotePath = "/site/a.php", State = UploadJournalState.TempUploaded, ExpectedNewSize = 100
        };
        WriteSchema13(new List<UploadJournalEntry> { entry }, schemaVersion: UploadJournalDocument.CurrentSchemaVersion, generation: 42);
        WriteLegacyWal("U", "stale-gen41", LegacyEntry("stale-gen41", "/site/stale.php"), generation: 41);

        var loaded = UploadRecoveryJournal.LoadForResourceStrict(Resource);
        var single = Assert.Single(loaded);
        Assert.Equal("migrated-ok", single.Id);
        Assert.False(File.Exists(UploadRecoveryJournal.WalPath));
    }

    // T13 & T14: Truly corrupt journal + batch upload -> single BlockedByJournal stop with HeldCount == N,
    //            ZERO individual failures, ZERO MLST/STOR commands sent; then repair -> resume succeeds!
    [Fact]
    public async Task CorruptJournal_BlocksUploadBatchOnceWithZeroMlstAndZeroIndividualFailures_AndResumesAfterRepair()
    {
        using var scope = new JournalScope();
        string srcDir = Path.Combine(scope.DirectoryPath, "src_batch");
        string srvDir = Path.Combine(scope.DirectoryPath, "srv_batch");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));
        var targets = new List<LocalSelectionTarget>();
        for (int i = 0; i < 20; i++)
        {
            string p = Path.Combine(srcDir, $"f{i:D3}.txt");
            File.WriteAllText(p, $"PAYLOAD_{i:D3}", new UTF8Encoding(false));
            targets.Add(new LocalSelectionTarget(p, IsDirectory: false));
        }

        // Write genuinely corrupt JSON journal
        File.WriteAllText(UploadRecoveryJournal.JournalPath, "{ broken json !!!", new UTF8Encoding(false));

        int mlstOrStorCount = 0;
        var (listener, port, loop, cts) = StartMinimalLoopbackFtpServer(srvDir, (cmd, _) =>
        {
            if (cmd is "MLST" or "STOR") Interlocked.Increment(ref mlstOrStorCount);
        });

        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine();
            var logs = new List<string>();
            await engine.ConnectAsync(connInfo, logs.Add, cts.Token);
            Interlocked.Exchange(ref mlstOrStorCount, 0);

            // (1) Upload batch while journal is corrupt -> BlockedByJournal=true, HeldCount=20, Failed=0, MLST/STOR=0!
            var blocked = await engine.UploadPathsAsync(
                targets, "/site", maxConcurrency: 4,
                new UploadOverwritePolicy(alwaysOverwrite: true),
                logs.Add, (_, _, _, _, _) => { }, cts.Token);

            Assert.True(blocked.BlockedByJournal);
            Assert.Equal(JournalLoadFailureKind.JsonSyntaxError, blocked.JournalFailureKind);
            Assert.Equal(20, blocked.HeldCount);
            Assert.Equal(20, blocked.CanceledCount);
            Assert.Equal(0, blocked.Failed);
            Assert.Empty(blocked.Failures);
            Assert.Equal(0, Volatile.Read(ref mlstOrStorCount));
            // Must NOT spam 20 .corrupt copies!
            Assert.Single(Directory.GetFiles(scope.DirectoryPath, "*.corrupt.*"));

            // (2) Repair journal with a valid legacy v2.7.7 Schema 13 journal (containing an UNRELATED entry) ->
            //     Next UploadPathsAsync auto-migrates to Schema 14 and uploads ALL 20 files with exact server content!
            string otherRes = "other-host.example|21|other";
            WriteSchema13(new List<LegacySchema13Entry277> { LegacyEntry("unrelated-legacy", "/other/keep.php", host: "other-host.example", port: 21, user: "other") });

            var resumed = await engine.UploadPathsAsync(
                targets, "/site", maxConcurrency: 4,
                new UploadOverwritePolicy(alwaysOverwrite: true),
                logs.Add, (_, _, _, _, _) => { }, cts.Token);

            Assert.False(resumed.BlockedByJournal);
            Assert.Equal(20, resumed.Completed);
            Assert.Equal(0, resumed.Failed);
            Assert.True(Volatile.Read(ref mlstOrStorCount) >= 20);
            for (int i = 0; i < 20; i++)
            {
                string srvFile = Path.Combine(srvDir, "site", $"f{i:D3}.txt");
                Assert.True(File.Exists(srvFile));
                Assert.Equal($"PAYLOAD_{i:D3}", File.ReadAllText(srvFile, Encoding.UTF8));
            }
            // Unrelated legacy entry MUST survive auto-migration with OriginJobId == ""!
            var kept = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(otherRes));
            Assert.Equal("unrelated-legacy", kept.Id);
            Assert.Equal("", kept.OriginJobId);

            await engine.DisconnectAsync();
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }


    // =========================================================================
    // v2.7.23 R1 (Q03-Q04): When an old WAL file cannot be deleted (e.g. held
    // open on Windows with FileShare.ReadWrite without Delete), subsequent batch
    // updates MUST NOT append new-generation records into the stale WAL file,
    // and cold reload after the handle closes MUST succeed cleanly!
    // =========================================================================
    [Fact]
    public void V2723_R1_UndeletedStaleWalAfterMigration_NeverMixesGenerationsAndReloadsCleanly()
    {
        using var scope = new JournalScope();
        WriteSchema13(new List<LegacySchema13Entry277>());
        WriteLegacyWal("U", "legacy-277-r1", LegacyEntry("legacy-277-r1", "/site/r1.php"));

        if (OperatingSystem.IsWindows())
        {
            // Hold WAL open with ReadWrite (NO Delete) -> readable & appendable, but File.Delete fails!
            using (var walReadLock = new FileStream(UploadRecoveryJournal.WalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var pre = UploadRecoveryJournal.PreflightCheckAndMigrateStrict();
                Assert.True(pre.IsHealthy);
                Assert.True(pre.WasMigrated);
                Assert.True(File.Exists(UploadRecoveryJournal.WalPath));

                using (UploadRecoveryJournal.BeginBatchScope())
                {
                    var newEntry = new UploadJournalEntry
                    {
                        Id = "new-gen-entry", ResourceKey = Resource, SiteKey = $"{Resource}|0",
                        Host = "journal.test", Port = 21, User = "user", RemotePath = "/site/new.php",
                        State = UploadJournalState.TempUploadPending, ExpectedNewSize = 55
                    };
                    UploadRecoveryJournal.RegisterNewStrict(newEntry);
                    newEntry.State = UploadJournalState.TempUploaded;
                    UploadRecoveryJournal.UpsertStrict(newEntry);
                }
            }
            // After reader handle closes, cold reload MUST succeed with BOTH entries and clean up stale WAL!
            var loaded = UploadRecoveryJournal.LoadForResourceStrict(Resource);
            Assert.Equal(2, loaded.Count);
            Assert.Contains(loaded, e => e.Id == "legacy-277-r1");
            Assert.Contains(loaded, e => e.Id == "new-gen-entry");
            Assert.False(File.Exists(UploadRecoveryJournal.WalPath));
        }
        else
        {
            // On Unix, verify migration succeeds cleanly and stale-gen WAL left on disk does not mix generations on cold replay
            var pre = UploadRecoveryJournal.PreflightCheckAndMigrateStrict();
            Assert.True(pre.IsHealthy);
            Assert.True(pre.WasMigrated);
            // Re-plant an older-gen WAL and confirm cold load discards it cleanly without mixing
            WriteLegacyWal("U", "stale-only", LegacyEntry("stale-only", "/site/stale.php"), generation: Generation);
            var loaded = UploadRecoveryJournal.LoadForResourceStrict(Resource);
            Assert.Single(loaded);
            Assert.Equal("legacy-277-r1", loaded[0].Id);
            Assert.False(File.Exists(UploadRecoveryJournal.WalPath));
        }
    }

    // =========================================================================
    // v2.7.23 R6 (Q06): If pre-migration backup directory creation fails
    // (e.g. migration_backups is occupied by a regular file), migration MUST
    // fail closed with IoOrPermissionError and leave json/wal/gen bit-for-bit untouched!
    // =========================================================================
    [Fact]
    public void V2723_R6_PreMigrationBundleBackupFailure_BlocksMigrationAndPreservesOriginalFilesBitForBit()
    {
        using var scope = new JournalScope();
        WriteSchema13(new List<LegacySchema13Entry277>());
        WriteLegacyWal("U", "legacy-r6", LegacyEntry("legacy-r6", "/site/r6.php"));

        byte[] origJson = File.ReadAllBytes(UploadRecoveryJournal.JournalPath);
        byte[] origWal = File.ReadAllBytes(UploadRecoveryJournal.WalPath);
        byte[] origGen = File.ReadAllBytes(UploadRecoveryJournal.GenerationSidecarPath);

        string migBackupsBlocker = Path.Combine(scope.DirectoryPath, "migration_backups");
        File.WriteAllText(migBackupsBlocker, "regular_file_blocking_directory", new UTF8Encoding(false));

        var pre = UploadRecoveryJournal.PreflightCheckAndMigrateStrict();
        Assert.False(pre.IsHealthy);
        Assert.False(pre.WasMigrated);
        Assert.Equal(JournalLoadFailureKind.IoOrPermissionError, pre.FailureKind);

        // Original files MUST remain 100% bit-for-bit unchanged!
        Assert.Equal(origJson, File.ReadAllBytes(UploadRecoveryJournal.JournalPath));
        Assert.Equal(origWal, File.ReadAllBytes(UploadRecoveryJournal.WalPath));
        Assert.Equal(origGen, File.ReadAllBytes(UploadRecoveryJournal.GenerationSidecarPath));

        // Once the blocker is removed, migration succeeds cleanly with backup bundle created!
        File.Delete(migBackupsBlocker);
        var preOk = UploadRecoveryJournal.PreflightCheckAndMigrateStrict();
        Assert.True(preOk.IsHealthy);
        Assert.True(preOk.WasMigrated);
        Assert.Equal(1, preOk.EntryCount);
        Assert.True(Directory.Exists(migBackupsBlocker));
    }

    // =========================================================================
    // v2.7.23 R2 (Q07-Q09): Mid-transfer shared journal corruption after Job #1
    // completes MUST stop dispatching new jobs, hold remaining unsent jobs
    // without cascading them into individual failures, AND survive batch scope
    // dispose errors without throwing out of UploadPathsAsync!
    // =========================================================================
    [Fact]
    public async Task V2723_R2_MidTransferJournalCorruption_HoldsRemainingJobsWithoutCascadingFailures_AndReturnsFinalResult()
    {
        using var scope = new JournalScope();
        string srcDir = Path.Combine(scope.DirectoryPath, "src_r2");
        string srvDir = Path.Combine(scope.DirectoryPath, "srv_r2");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));
        var targets = new List<LocalSelectionTarget>();
        for (int i = 0; i < 6; i++)
        {
            string p = Path.Combine(srcDir, $"r2_{i:D2}.txt");
            File.WriteAllText(p, $"R2_PAYLOAD_{i:D2}", new UTF8Encoding(false));
            targets.Add(new LocalSelectionTarget(p, IsDirectory: false));
        }

        var (listener, port, loop, cts) = StartMinimalLoopbackFtpServer(srvDir);
        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine();
            var logs = new List<string>();
            await engine.ConnectAsync(connInfo, logs.Add, cts.Token);

            int corruptedOnce = 0;
            var res = await engine.UploadPathsAsync(
                targets, "/site", maxConcurrency: 1,
                new UploadOverwritePolicy(alwaysOverwrite: true),
                logs.Add,
                (comp, _, _, _, _) =>
                {
                    if (comp == 1 && Interlocked.Exchange(ref corruptedOnce, 1) == 0)
                    {
                        // Corrupt journal primary JSON right after file #1 finishes (with different length & timestamp)
                        File.WriteAllText(UploadRecoveryJournal.JournalPath, "{ MID_TRANSFER_CORRUPT_JSON_PAYLOAD_12345", new UTF8Encoding(false));
                    }
                },
                cts.Token);

            Assert.True(res.BlockedByJournal);
            Assert.Equal(1, res.Completed);
            Assert.Equal(0, res.Failed);
            Assert.Equal(5, res.HeldCount);
            Assert.Equal(5, res.CanceledCount);
            Assert.NotNull(res.CanceledItems);
            Assert.Equal(5, res.CanceledItems!.Count);
            Assert.NotEqual(JournalLoadFailureKind.None, res.JournalFailureKind);
            await engine.DisconnectAsync();
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.7.23 R4 (Q12-Q13): Both RetryFailedItemsAsync (receiving real Held
    // CanceledItems!) and ExecutePreparedJobsAsync (with AutoCommand2 OFF and
    // backup ON) MUST block BEFORE any remote MLST/LIST/RETR/STOR commands!
    // =========================================================================
    [Fact]
    public async Task V2723_R4_RetryFailedItemsAndPreparedJobs_BlockBeforeRemotePreScanAndBackup()
    {
        using var scope = new JournalScope();
        string srcDir = Path.Combine(scope.DirectoryPath, "src_r4");
        string srvDir = Path.Combine(scope.DirectoryPath, "srv_r4");
        string bkDir = Path.Combine(scope.DirectoryPath, "bk_r4");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));
        Directory.CreateDirectory(bkDir);

        var targets = new List<LocalSelectionTarget>();
        var preparedJobs = new List<TransferJob>();
        for (int i = 0; i < 4; i++)
        {
            string lp = Path.Combine(srcDir, $"r4_{i}.txt");
            File.WriteAllText(lp, $"LOCAL_{i}", new UTF8Encoding(false));
            // Pre-create remote file so backup would RETR if preflight were too late!
            File.WriteAllText(Path.Combine(srvDir, "site", $"r4_{i}.txt"), $"REMOTE_OLD_{i}", new UTF8Encoding(false));
            targets.Add(new LocalSelectionTarget(lp, IsDirectory: false));
            preparedJobs.Add(new TransferJob($"/site/r4_{i}.txt", lp, 7, IsUpload: true));
        }

        File.WriteAllText(UploadRecoveryJournal.JournalPath, "{ corrupt_r4_json", new UTF8Encoding(false));

        int remoteDataOrListCmds = 0;
        var (listener, port, loop, cts) = StartMinimalLoopbackFtpServer(srvDir, (cmd, _) =>
        {
            if (cmd is "MLST" or "MLSD" or "LIST" or "RETR" or "STOR")
                Interlocked.Increment(ref remoteDataOrListCmds);
        });

        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine { EnableAutoCommand2 = false };
            var logs = new List<string>();
            await engine.ConnectAsync(connInfo, logs.Add, cts.Token);
            var bkCfg = new UploadBackupConfig(bkDir, "r4_site", AbortOnBackupFailure: true);

            // (1) Initial UploadPathsAsync produces real Held CanceledItems
            Interlocked.Exchange(ref remoteDataOrListCmds, 0);
            var firstBlocked = await engine.UploadPathsAsync(
                targets, "/site", maxConcurrency: 2,
                new UploadOverwritePolicy(alwaysOverwrite: true),
                logs.Add, (_, _, _, _, _) => { }, cts.Token,
                backupConfig: bkCfg);
            Assert.True(firstBlocked.BlockedByJournal);
            Assert.Equal(4, firstBlocked.HeldCount);
            Assert.Equal(0, Volatile.Read(ref remoteDataOrListCmds));

            // (2) Pass actual Held CanceledItems into RetryFailedItemsAsync while journal is STILL corrupt -> ZERO remote cmds!
            Interlocked.Exchange(ref remoteDataOrListCmds, 0);
            var retryBlocked = await engine.RetryFailedItemsAsync(
                firstBlocked.CanceledItems!, maxConcurrency: 2, skipSameSize: false,
                new UploadOverwritePolicy(alwaysOverwrite: true),
                logs.Add, (_, _, _, _, _) => { }, cts.Token,
                backupConfig: bkCfg, remoteBaseForManifest: "/site",
                retryOrigin: TransferRetryOrigin.ManualUserRetry);
            Assert.True(retryBlocked.BlockedByJournal);
            Assert.Equal(4, retryBlocked.HeldCount);
            Assert.Equal(0, retryBlocked.Failed);
            Assert.Equal(0, Volatile.Read(ref remoteDataOrListCmds));

            // (3) ExecutePreparedJobsAsync with AutoCommand2=false & backup ON while journal is corrupt -> ZERO remote cmds!
            Interlocked.Exchange(ref remoteDataOrListCmds, 0);
            var prepBlocked = await engine.ExecutePreparedJobsAsync(
                preparedJobs, maxConcurrency: 2, skipSameSize: false,
                new UploadOverwritePolicy(alwaysOverwrite: true),
                logs.Add, (_, _, _, _, _) => { }, cts.Token,
                backupConfig: bkCfg, remoteBaseForManifest: "/site");
            Assert.True(prepBlocked.BlockedByJournal);
            Assert.Equal(4, prepBlocked.HeldCount);
            Assert.Equal(0, prepBlocked.Failed);
            Assert.Equal(0, Volatile.Read(ref remoteDataOrListCmds));

            // (4) Repair journal -> RetryFailedItemsAsync from real Held CanceledItems succeeds completely!
            File.Delete(UploadRecoveryJournal.JournalPath);
            var retrySuccess = await engine.RetryFailedItemsAsync(
                retryBlocked.CanceledItems!, maxConcurrency: 2, skipSameSize: false,
                new UploadOverwritePolicy(alwaysOverwrite: true),
                logs.Add, (_, _, _, _, _) => { }, cts.Token,
                remoteBaseForManifest: "/site",
                retryOrigin: TransferRetryOrigin.ManualUserRetry);
            Assert.False(retrySuccess.BlockedByJournal);
            Assert.Equal(4, retrySuccess.Completed);
            Assert.Equal(0, retrySuccess.Failed);
            for (int i = 0; i < 4; i++)
            {
                Assert.Equal($"LOCAL_{i}", File.ReadAllText(Path.Combine(srvDir, "site", $"r4_{i}.txt"), Encoding.UTF8));
            }
            await engine.DisconnectAsync();
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.7.23 R5 (Q14): PreflightCheckAndMigrateAsync runs off caller thread
    // and respects pre-canceled CancellationToken.
    // =========================================================================
    [Fact]
    public async Task V2723_R5_PreflightCheckAndMigrateAsync_RespectsCancellationAndMigratesOffCallerThread()
    {
        using var scope = new JournalScope();
        WriteSchema13(new List<LegacySchema13Entry277> { LegacyEntry() });

        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UploadRecoveryJournal.PreflightCheckAndMigrateAsync(canceledCts.Token));

        var res = await UploadRecoveryJournal.PreflightCheckAndMigrateAsync(CancellationToken.None);
        Assert.True(res.IsHealthy);
        Assert.True(res.WasMigrated);
        Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, res.SchemaVersion);
    }

    // =========================================================================
    // v2.7.23 Performance:
    //  (1) RecordRecoveryPreservationOverhead() marks the current Auto-Turbo
    //      evaluation window as contaminated (HasRetryOrRollbackInWindow == true) so
    //      past-recovery RETR bursts cannot cause false downscale & low-worker lock.
    //  (2) Unrelated persisted ManualReviewRequired entries no longer disable
    //      WAL 3.0 fast-append for normal file uploads in a batch scope!
    // =========================================================================
    [Fact]
    public void V2723_Perf_RecoveryPreservationExcludesWindow_AndUnrelatedRiskyEntryStillUsesWalFastAppend()
    {
        // (1) Auto-Turbo window exclusion
        double fakeSec = 0.0;
        var mon = new TransferPerformanceMonitor("Ftp", "Upload", true, false, 100, 8, () => TimeSpan.FromSeconds(fakeSec));
        // Initialize atomic performance window baseline at t=0.0s (first call initializes and returns false)
        Assert.False(mon.TryConsumeAtomicPerformanceWindow(TimeSpan.FromSeconds(2), 8, forceResetOnly: true, out _));
        mon.RecordJobStarted(1024);
        mon.RecordRecoveryPreservationOverhead();
        mon.RecordFileCompleted(1024);
        mon.RecordJobEnded(1024);
        fakeSec = 4.0;
        bool consumed = mon.TryConsumeAtomicPerformanceWindow(TimeSpan.FromSeconds(2), 8, false, out var win);
        Assert.True(consumed);
        Assert.True(win.HasRetryOrRollbackInWindow);

        // (2) Unrelated risky entry already persisted in journal MUST NOT block WAL 3.0 fast-append for normal entries!
        using var scope = new JournalScope();
        var unrelatedRisky = new UploadJournalEntry
        {
            Id = "unrelated-risky-1", ResourceKey = "other.host|21|u", SiteKey = "other.host|21|u|0",
            Host = "other.host", Port = 21, User = "u", RemotePath = "/other/stuck.php",
            State = UploadJournalState.ManualReviewRequired, ExpectedNewSize = 50
        };
        UploadRecoveryJournal.RegisterNewStrict(unrelatedRisky);

        using (UploadRecoveryJournal.BeginBatchScope())
        {
            var normal = new UploadJournalEntry
            {
                Id = "normal-fast-1", ResourceKey = Resource, SiteKey = $"{Resource}|0",
                Host = "journal.test", Port = 21, User = "user", RemotePath = "/site/fast.html",
                State = UploadJournalState.TempUploadPending, ExpectedNewSize = 100
            };
            UploadRecoveryJournal.RegisterNewStrict(normal);
            normal.State = UploadJournalState.TempUploaded;
            UploadRecoveryJournal.UpsertStrict(normal);
            // WAL MUST be used for normal file updates despite unrelated ManualReviewRequired entry!
            Assert.True(File.Exists(UploadRecoveryJournal.WalPath));
            UploadRecoveryJournal.RemoveStrict(normal.Id);
        }
        // Unrelated risky entry MUST remain intact after batch scope compacts cleanly!
        Assert.False(File.Exists(UploadRecoveryJournal.WalPath));
        var kept = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict("other.host|21|u"));
        Assert.Equal("unrelated-risky-1", kept.Id);
        Assert.Equal(UploadJournalState.ManualReviewRequired, kept.State);
    }


    // =========================================================================
    // v2.7.26 N1 (V01-V02): Two-process WAL handoff — Process A fails to delete
    // stale WAL (stale flag set), reader handle closes, Process B cleans stale
    // WAL and appends new-generation WAL entry while B's batch is STILL open,
    // then Process A ends its batch. Process A MUST NOT delete Process B's
    // current-generation WAL; Process B's entry MUST survive cold load!
    // =========================================================================
    [Fact]
    public void V2726_N1_EndBatchScopeAfterStaleWalDeleteFailure_NeverDeletesOtherProcessCurrentGenWal()
    {
        using var scope = new JournalScope();
        WriteSchema13(new List<LegacySchema13Entry277>());
        WriteLegacyWal("U", "legacy-a1", LegacyEntry("legacy-a1", "/site/a1.php"));

        if (OperatingSystem.IsWindows())
        {
            using (var scopeA = UploadRecoveryJournal.BeginBatchScope())
            {
                // Hold stale WAL open without Delete so Process A marks _walAppendBlockedByStaleWalFile = true
                using (var walLock = new FileStream(UploadRecoveryJournal.WalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var preA = UploadRecoveryJournal.PreflightCheckAndMigrateStrict();
                    Assert.True(preA.IsHealthy);
                    Assert.True(File.Exists(UploadRecoveryJournal.WalPath));
                }

                // Now simulate Process B (independent state after handle closes):
                // Read current generation from disk, delete stale Gen=41 WAL, and write a fresh Gen=42 WAL entry!
                long currentGen = long.Parse(File.ReadAllText(UploadRecoveryJournal.GenerationSidecarPath, Encoding.UTF8).Trim(), CultureInfo.InvariantCulture);
                File.Delete(UploadRecoveryJournal.WalPath);
                var processBEntry = new UploadJournalEntry
                {
                    Id = "process-b-entry",
                    ResourceKey = Resource,
                    SiteKey = $"{Resource}|0",
                    Host = "journal.test",
                    Port = 21,
                    User = "user",
                    RemotePath = "/site/from_process_b.php",
                    State = UploadJournalState.TempUploadPending,
                    ExpectedNewSize = 77
                };
                string prevH = Sha($"URJ-WAL-V1|{currentGen}");
                string entryJson = JsonSerializer.Serialize(processBEntry, Compact);
                string h = Sha($"{prevH}|{currentGen}|1|U|{processBEntry.Id}|{entryJson}");
                var bWalRec = new { G = currentGen, Seq = 1, Op = "U", Id = processBEntry.Id, Entry = processBEntry, PrevH = prevH, H = h };
                File.WriteAllText(UploadRecoveryJournal.WalPath, JsonSerializer.Serialize(bWalRec, Compact) + "\n", new UTF8Encoding(false));

                // Process A ends its batch scope while Process B's current-gen WAL is still uncompacted!
                scopeA.Dispose();
            }

            // Cold load MUST retain BOTH Process A's migrated entry AND Process B's entry!
            var loaded = UploadRecoveryJournal.LoadForResourceStrict(Resource);
            Assert.Equal(2, loaded.Count);
            Assert.Contains(loaded, e => e.Id == "legacy-a1");
            Assert.Contains(loaded, e => e.Id == "process-b-entry" && e.RemotePath == "/site/from_process_b.php");
        }
        else
        {
            // On Unix, verify EndBatchScopeStrict compacts externally-appended current-gen WAL rather than deleting it
            using (var scopeA = UploadRecoveryJournal.BeginBatchScope())
            {
                var preA = UploadRecoveryJournal.PreflightCheckAndMigrateStrict();
                Assert.True(preA.IsHealthy);
                long currentGen = long.Parse(File.ReadAllText(UploadRecoveryJournal.GenerationSidecarPath, Encoding.UTF8).Trim(), CultureInfo.InvariantCulture);
                var processBEntry = new UploadJournalEntry
                {
                    Id = "process-b-entry", ResourceKey = Resource, SiteKey = $"{Resource}|0",
                    Host = "journal.test", Port = 21, User = "user", RemotePath = "/site/from_process_b.php",
                    State = UploadJournalState.TempUploadPending, ExpectedNewSize = 77
                };
                string prevH = Sha($"URJ-WAL-V1|{currentGen}");
                string entryJson = JsonSerializer.Serialize(processBEntry, Compact);
                string h = Sha($"{prevH}|{currentGen}|1|U|{processBEntry.Id}|{entryJson}");
                var bWalRec = new { G = currentGen, Seq = 1, Op = "U", Id = processBEntry.Id, Entry = processBEntry, PrevH = prevH, H = h };
                File.WriteAllText(UploadRecoveryJournal.WalPath, JsonSerializer.Serialize(bWalRec, Compact) + "\n", new UTF8Encoding(false));
            }
            var loaded = UploadRecoveryJournal.LoadForResourceStrict(Resource);
            Assert.Equal(2, loaded.Count);
            Assert.Contains(loaded, e => e.Id == "process-b-entry");
        }
    }

    // =========================================================================
    // v2.7.26 N2 (V03): TryCommitReservedOldRemotePathStrict inside a batch
    // scope MUST perform durableFlush=true (Flush(true)) BEFORE remote Rename!
    // =========================================================================
    [Fact]
    public void V2726_N2_TryCommitReservedOldRemotePathStrict_InBatch_ForcesDurableFlush()
    {
        using var scope = new JournalScope();
        var observedSaves = new List<(long Gen, bool DurableFlush, bool RequireDurable)>();
        var prevHook = UploadRecoveryJournal.OnPrimarySavedForTest;
        UploadRecoveryJournal.OnPrimarySavedForTest = (g, d, r) => observedSaves.Add((g, d, r));
        try
        {
            using (UploadRecoveryJournal.BeginBatchScope())
            {
                var entry = new UploadJournalEntry
                {
                    Id = "n2-archive-entry", ResourceKey = Resource, SiteKey = $"{Resource}|0",
                    Host = "journal.test", Port = 21, User = "user", RemotePath = "/site/app.php",
                    TempRemotePath = "/site/._ftpdx_tmp.ftpdxtmp", OldRemotePath = "/site/._ftpdx_old.ftpdxold",
                    State = UploadJournalState.TempUploaded, OriginalSize = 100, ExpectedNewSize = 120
                };
                UploadRecoveryJournal.RegisterNewStrict(entry);
                Assert.True(UploadRecoveryJournal.TryReserveArchiveCandidatePathStrict(entry, "/site/app.php.20261228.bak"));
                observedSaves.Clear();

                bool committed = UploadRecoveryJournal.TryCommitReservedOldRemotePathStrict(entry, "/site/app.php.20261228.bak");
                Assert.True(committed);
                Assert.Single(observedSaves);
                Assert.True(observedSaves[0].DurableFlush);
                Assert.True(observedSaves[0].RequireDurable);
                Assert.False(File.Exists(UploadRecoveryJournal.WalPath));
            }
        }
        finally
        {
            UploadRecoveryJournal.OnPrimarySavedForTest = prevHook;
        }
    }

    // =========================================================================
    // v2.7.26 N3 (V05): When primary journal is healthy (preflight passes!) but
    // recovery_journal.json.bak is blocked from overwrite, SaveDocumentStrictUnlocked
    // MUST throw a structured NonRetryableTransferException with IoOrPermissionError!
    // =========================================================================
    [Fact]
    public void V2726_N3_BlockedBackupJournalCopy_ClassifiesAsStructuredIoOrPermissionError()
    {
        using var scope = new JournalScope();
        var seed = new UploadJournalEntry
        {
            Id = "n3-seed", ResourceKey = Resource, SiteKey = $"{Resource}|0",
            Host = "journal.test", Port = 21, User = "user", RemotePath = "/site/seed.php",
            State = UploadJournalState.TempUploaded, ExpectedNewSize = 10
        };
        UploadRecoveryJournal.RegisterNewStrict(seed);
        Assert.True(UploadRecoveryJournal.PreflightCheckAndMigrateStrict().IsHealthy);

        // Block recovery_journal.json.bak overwrite deterministically on all 3 OSes (directory at .bak path)
        if (File.Exists(UploadRecoveryJournal.BackupJournalPath)) File.Delete(UploadRecoveryJournal.BackupJournalPath);
        Directory.CreateDirectory(UploadRecoveryJournal.BackupJournalPath);

        seed.State = UploadJournalState.ManualReviewRequired;
        var ex = Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.UpsertStrict(seed));
        Assert.Equal(JournalLoadFailureKind.IoOrPermissionError, ex.JournalFailureKind);
    }

    // =========================================================================
    // v2.7.26 N4 (V07-V09):
    //  (1) 2 workers: worker 1 hits IsJournalFatal while worker 2 is blocked on
    //      an open empty channel WaitToReadAsync -> worker 2 MUST wake up promptly
    //      and NEVER start a late-arriving job after journal stop!
    //  (2) Pre-deadline deferred items MUST NOT be falsely converted to
    //      DeferredReverifyExpired when journal fatal stops the pool!
    // =========================================================================
    [Fact]
    public async Task V2726_N4_JournalFatal_WakesIdleChannelWorker_BlocksLateJob_AndDoesNotFalseExpireDeferredItems()
    {
        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        await ch.Writer.WriteAsync(0); // job 0: defers for 30 seconds (not expired!)
        await ch.Writer.WriteAsync(1); // job 1: triggers JournalFatal after job 0 defers and worker 2 blocks on empty channel

        var job0Deferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int lateJobStarted = 0;
        int falseExpiredCalls = 0;

        var poolTask = AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: 3,
            fixedMaxWorkers: 2,
            controller: null,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (_, _, _) => Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object())),
            disposeClientAsync: (_, _) => ValueTask.CompletedTask,
            processJobAsync: async (_, slot, jobId, _) =>
            {
                if (jobId == 0)
                {
                    job0Deferred.TrySetResult();
                    return new WorkerJobResult<object>(slot.Current, false, false, DeferForReverify: true, DeferReverifyUntilUtc: DateTime.UtcNow.AddSeconds(30));
                }
                if (jobId == 1)
                {
                    await job0Deferred.Task;
                    await Task.Delay(40); // Let the other worker block on WaitToReadAsync on the open empty channel
                    return new WorkerJobResult<object>(slot.Current, false, false,
                        IsJournalFatal: true,
                        JournalFatalMessage: "Simulated journal fatal",
                        JournalFailureKind: JournalLoadFailureKind.IoOrPermissionError);
                }
                Interlocked.Increment(ref lateJobStarted);
                return new WorkerJobResult<object>(slot.Current, true, false);
            },
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: CancellationToken.None,
            maxDeferredReverifyAttemptsPerJob: 3,
            maxPerJobDeferredWait: TimeSpan.FromSeconds(60),
            onDeferredReverifyExpired: (_, _) => Interlocked.Increment(ref falseExpiredCalls));

        // Channel is STILL OPEN (never completed) — pool MUST still terminate promptly via stopNewDispatchCts!
        var completedTask = await Task.WhenAny(poolTask, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(poolTask, completedTask);
        var summary = await poolTask;

        // Even if a late job arrives now, it was never executed
        await ch.Writer.WriteAsync(2);
        Assert.True(summary.JournalFatal);
        Assert.Equal(JournalLoadFailureKind.IoOrPermissionError, summary.JournalFailureKind);
        Assert.Equal(0, Volatile.Read(ref lateJobStarted));
        Assert.Equal(0, Volatile.Read(ref falseExpiredCalls));
    }

    // =========================================================================
    // v2.7.26 N5 (V11): When preflight succeeds, but BeginBatchScope throws
    // (e.g. lock acquisition timeout after OnTransferBatchResetUiLogLag),
    // UploadPathsAsync MUST NOT throw raw exception — it MUST clean up producers
    // and return BlockedByJournal=true with ALL unsent jobs held!
    // =========================================================================
    [Fact]
    public async Task V2726_N5_BeginBatchScopeFailureAfterPreflight_CleansUpAndReturnsBlockedByJournalTransferResult()
    {
        using var scope = new JournalScope();
        string srcDir = Path.Combine(scope.DirectoryPath, "src_n5");
        string srvDir = Path.Combine(scope.DirectoryPath, "srv_n5");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));
        var targets = new List<LocalSelectionTarget>();
        for (int i = 0; i < 5; i++)
        {
            string p = Path.Combine(srcDir, $"n5_{i}.txt");
            File.WriteAllText(p, $"N5_DATA_{i}", new UTF8Encoding(false));
            targets.Add(new LocalSelectionTarget(p, IsDirectory: false));
        }

        var (listener, port, loop, cts) = StartMinimalLoopbackFtpServer(srvDir);
        var prevLock = PlatformServices.CrossProcessLock;
        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine();
            var logs = new List<string>();
            await engine.ConnectAsync(connInfo, logs.Add, cts.Token);

            // Inject lock timeout ONLY after preflight has passed (when ExecuteJobsAsync calls OnTransferBatchResetUiLogLag right before BeginBatchScope!)
            engine.OnTransferBatchResetUiLogLag = () =>
            {
                PlatformServices.CrossProcessLock = new AlwaysTimeoutLockService();
            };

            var res = await engine.UploadPathsAsync(
                targets, "/site", maxConcurrency: 2,
                new UploadOverwritePolicy(alwaysOverwrite: true),
                logs.Add, (_, _, _, _, _) => { }, cts.Token);

            Assert.True(res.BlockedByJournal);
            Assert.Equal(JournalLoadFailureKind.IoOrPermissionError, res.JournalFailureKind);
            Assert.Equal(5, res.HeldCount);
            Assert.Equal(5, res.CanceledCount);
            Assert.Equal(0, res.Failed);
            Assert.Equal(0, res.Completed);

            // Restore lock & verify resume from returned Held items succeeds cleanly!
            PlatformServices.CrossProcessLock = prevLock;
            engine.OnTransferBatchResetUiLogLag = null;
            var resumed = await engine.RetryFailedItemsAsync(
                res.CanceledItems!, maxConcurrency: 2, skipSameSize: false,
                new UploadOverwritePolicy(alwaysOverwrite: true),
                logs.Add, (_, _, _, _, _) => { }, cts.Token,
                remoteBaseForManifest: "/site",
                retryOrigin: TransferRetryOrigin.ManualUserRetry);
            Assert.False(resumed.BlockedByJournal);
            Assert.Equal(5, resumed.Completed);
            Assert.Equal(0, resumed.Failed);

            await engine.DisconnectAsync();
        }
        finally
        {
            PlatformServices.CrossProcessLock = prevLock;
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    private sealed class AlwaysTimeoutLockService : ICrossProcessLock
    {
        public T ExecuteWithLock<T>(string lockName, string? lockDirectory, TimeSpan timeout, string timeoutMessage, Func<T> action)
            => throw new TimeoutException("Simulated BeginBatchScope cross-process mutex timeout");
        public IDisposable? TryAcquireHandle(string lockName, string? lockDirectory, TimeSpan timeout)
            => null;
    }

    private sealed class CountDownTimeoutLockService : ICrossProcessLock
    {
        private readonly ICrossProcessLock _inner;
        private int _remainingAllowed;
        public CountDownTimeoutLockService(ICrossProcessLock inner, int allowBeforeTimeout)
        {
            _inner = inner;
            _remainingAllowed = allowBeforeTimeout;
        }
        public T ExecuteWithLock<T>(string lockName, string? lockDirectory, TimeSpan timeout, string timeoutMessage, Func<T> action)
        {
            if (Interlocked.Decrement(ref _remainingAllowed) >= 0)
                return _inner.ExecuteWithLock(lockName, lockDirectory, timeout, timeoutMessage, action);
            throw new TimeoutException("Simulated ReleaseClaimStrict cross-process mutex timeout");
        }
        public IDisposable? TryAcquireHandle(string lockName, string? lockDirectory, TimeSpan timeout)
            => Interlocked.Decrement(ref _remainingAllowed) >= 0 ? _inner.TryAcquireHandle(lockName, lockDirectory, timeout) : null;
    }

    // =========================================================================
    // v2.7.26 N6 (V12-V13): Long recovery preservation spanning 3 evaluation
    // windows + forced stabilization reset + overlapping scopes MUST exclude
    // EVERY overlapping window and cleanly resume normal evaluation in the
    // first completely clean window after all preservation scopes dispose!
    // =========================================================================
    [Fact]
    public void V2726_N6_LongRecoveryPreservationScope_ExcludesAllOverlappingWindowsAndResumesAfterDispose()
    {
        double fakeSec = 0.0;
        var mon = new TransferPerformanceMonitor("Ftp", "Upload", true, false, 100, 8, () => TimeSpan.FromSeconds(fakeSec));
        Assert.False(mon.TryConsumeAtomicPerformanceWindow(TimeSpan.FromSeconds(2), 8, forceResetOnly: true, out _));

        // Start 2 overlapping recovery preservation scopes
        var scope1 = mon.BeginRecoveryPreservationScope();
        var scope2 = mon.BeginRecoveryPreservationScope();
        Assert.Equal(2, mon.ActiveRecoveryPreservationCount);

        // Window 1 (t=0..3s) while both active -> excluded
        mon.RecordFileCompleted(1024);
        fakeSec = 3.0;
        Assert.True(mon.TryConsumeAtomicPerformanceWindow(TimeSpan.FromSeconds(2), 8, false, out var win1));
        Assert.True(win1.HasRetryOrRollbackInWindow);

        // Forced stabilization reset while scopes still active -> MUST keep active exclusion!
        fakeSec = 4.0;
        Assert.False(mon.TryConsumeAtomicPerformanceWindow(TimeSpan.FromSeconds(2), 8, forceResetOnly: true, out _));

        // Scope 1 disposes (duplicate Dispose must be idempotent!), scope 2 STILL active -> Window 2 (t=4..7s) MUST still be excluded!
        scope1.Dispose();
        scope1.Dispose();
        Assert.Equal(1, mon.ActiveRecoveryPreservationCount);
        mon.RecordFileCompleted(1024);
        fakeSec = 7.0;
        Assert.True(mon.TryConsumeAtomicPerformanceWindow(TimeSpan.FromSeconds(2), 8, false, out var win2));
        Assert.True(win2.HasRetryOrRollbackInWindow);

        // Scope 2 disposes mid-Window 3 (t=8s) -> Window 3 (t=7..10s) overlapped preservation so it MUST still be excluded!
        fakeSec = 8.0;
        scope2.Dispose();
        Assert.Equal(0, mon.ActiveRecoveryPreservationCount);
        mon.RecordFileCompleted(1024);
        fakeSec = 10.0;
        Assert.True(mon.TryConsumeAtomicPerformanceWindow(TimeSpan.FromSeconds(2), 8, false, out var win3));
        Assert.True(win3.HasRetryOrRollbackInWindow);

        // Window 4 (t=10..13s) has ZERO preservation overlap -> MUST resume clean evaluation (HasRetryOrRollbackInWindow == false)!
        mon.RecordFileCompleted(1024);
        fakeSec = 13.0;
        Assert.True(mon.TryConsumeAtomicPerformanceWindow(TimeSpan.FromSeconds(2), 8, false, out var win4));
        Assert.False(win4.HasRetryOrRollbackInWindow);
    }


    // =========================================================================
    // v2.7.28 F1 (T01): Worker 2 blocked in pre-connect global throttle wait
    // MUST wake up immediately when Worker 1 triggers IsJournalFatal (WITHOUT
    // canceling user ct!) and MUST issue ZERO new connectWorkerAsync calls!
    // =========================================================================
    [Fact]
    public async Task V2728_F1_PreConnectThrottleWait_WakesImmediatelyOnJournalFatal_ZeroSecondConnect()
    {
        // Keep channel empty until both workers have entered their pre-connect phase so calls #1 and #2
        // to waitIfGloballyThrottledAsync are 100% guaranteed to be the two workers' pre-connect waits!
        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();

        var workerAConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerBBlockedInPreConnectThrottle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int throttleCallCount = 0;
        int connectCalls = 0;

        var poolTask = AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: 2,
            fixedMaxWorkers: 2,
            controller: null,
            waitIfGloballyThrottledAsync: async tok =>
            {
                int idx = Interlocked.Increment(ref throttleCallCount);
                if (idx == 2)
                {
                    // Worker B blocks indefinitely in pre-connect throttle wait until dispatchCt cancels it!
                    workerBBlockedInPreConnectThrottle.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, tok);
                }
            },
            connectWorkerAsync: (_, _, _) =>
            {
                Interlocked.Increment(ref connectCalls);
                workerAConnected.TrySetResult();
                return Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object()));
            },
            disposeClientAsync: (_, _) => ValueTask.CompletedTask,
            processJobAsync: (_, slot, _, _) =>
            {
                return Task.FromResult(new WorkerJobResult<object>(slot.Current, false, false,
                    IsJournalFatal: true,
                    JournalFatalMessage: "Simulated F1 journal fatal",
                    JournalFailureKind: JournalLoadFailureKind.IoOrPermissionError));
            },
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: CancellationToken.None,
            initialStaggerMs: 0);

        // Wait deterministically until Worker A is connected AND Worker B is blocked in pre-connect throttle
        var ready = await Task.WhenAny(
            Task.WhenAll(workerAConnected.Task, workerBBlockedInPreConnectThrottle.Task),
            Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.NotNull(ready);
        Assert.True(workerAConnected.Task.IsCompleted && workerBBlockedInPreConnectThrottle.Task.IsCompleted);

        // Now dispatch job 0 -> Worker A hits IsJournalFatal -> Worker B MUST wake from pre-connect throttle without connecting!
        await ch.Writer.WriteAsync(0);
        ch.Writer.Complete();

        var finished = await Task.WhenAny(poolTask, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(poolTask, finished);
        var summary = await poolTask;
        Assert.True(summary.JournalFatal);
        Assert.Equal(JournalLoadFailureKind.IoOrPermissionError, summary.JournalFailureKind);
        // Only Worker A connected; Worker B woke from pre-connect throttle without ever calling connectWorkerAsync!
        Assert.Equal(1, Volatile.Read(ref connectCalls));
    }

    // =========================================================================
    // v2.7.28 F2 (T04-T05): CollectUnfinishedJobsWithSafetyFlagsDetailed MUST
    // separate unsent held (including pre-hashed ExpectedSourceIdentity!),
    // post-transmission uncertain (including 0-byte STOR started & partial proof),
    // and published-pending-verify (RNTO succeeded, post-verify deferred)!
    // =========================================================================
    [Fact]
    public void V2728_F2_CollectUnfinishedJobsDetailed_SeparatesUnsentHeld_PostSendUncertain_AndPublishedPendingVerify()
    {
        var connInfo = new FtpConnectionInfo("127.0.0.1", 21, "u", "p", EncryptionOption.PlainFtp);
        string siteKey = FtpTransferEngine.BuildSiteKey(connInfo);
        string dummySha = new string('a', 64);

        var jobs = new List<TransferJob>
        {
            // 0: Normal unsent
            new("/site/unsent.txt", "C:\\tmp\\unsent.txt", 100, IsUpload: true),
            // 1: Unsent with pre-existing ExpectedSourceIdentity (MUST still be unsent held, NOT post-send!)
            new("/site/unsent_prehash.txt", "C:\\tmp\\unsent_prehash.txt", 100, IsUpload: true,
                ExpectedSourceIdentity: new UploadSourceFileIdentity(100, 1, 1, dummySha)),
            // 2: 0-byte file whose STOR started (TransmissionStarted -> post-send uncertain, NOT unsent!)
            new("/site/zero_started.txt", "C:\\tmp\\zero_started.txt", 0, IsUpload: true),
            // 3: Partial upload with proof state (PartialTransmittedUnproven -> post-send uncertain!)
            new("/site/partial.txt", "C:\\tmp\\partial.txt", 500, IsUpload: true),
            // 4: Published via RNTO, waiting for PostPublishVerify (PublishedPendingVerify -> NOT unsent!)
            new("/site/published_defer.txt", "C:\\tmp\\published_defer.txt", 300, IsUpload: true),
        };
        var states = new Dictionary<int, FtpTransferEngine.JobLifecycleState>
        {
            [0] = FtpTransferEngine.JobLifecycleState.Pending,
            [1] = FtpTransferEngine.JobLifecycleState.Pending,
            [2] = FtpTransferEngine.JobLifecycleState.Pending,
            [3] = FtpTransferEngine.JobLifecycleState.Pending,
            [4] = FtpTransferEngine.JobLifecycleState.Pending,
        };
        var remoteStages = new[]
        {
            (int)UploadJobRemoteStage.NotStarted,
            (int)UploadJobRemoteStage.NotStarted,
            (int)UploadJobRemoteStage.TransmissionStarted,
            (int)UploadJobRemoteStage.NotStarted, // proof state alone must also promote to post-send uncertain
            (int)UploadJobRemoteStage.PublishedPendingVerify,
        };
        var partialState = new UploadJobSourceIdentityState();
        partialState.RecordAttemptStreamOutcome(
            new UploadedStreamSha256Record(Sha256: "", LocalPath: "C:\\tmp\\partial.txt", RemotePath: "/site/partial.txt", SequenceId: 1L, IsComplete: false, HashedBytes: 120L, ExpectedLength: 500L, BytesRead: 120L),
            "C:\\tmp\\partial.txt");
        var sourceStates = new Dictionary<int, UploadJobSourceIdentityState>
        {
            [3] = partialState
        };

        var canceledItems = new List<FailedTransferItem>();
        var failures = new System.Collections.Concurrent.ConcurrentBag<FailedTransferItem>();
        int extraFailed = FtpTransferEngine.CollectUnfinishedJobsWithSafetyFlagsDetailed(
            jobs, states, new bool[jobs.Count],
            wasCanceled: false, authFailed: false, activeWorkersCount: 1,
            siteKey, connInfo, "sess-f2", canceledItems, failures,
            out int unsentHeld, out int postSendUncertain, out int pubPendingVerify,
            uploadJobSourceStates: sourceStates,
            blockedByJournal: true,
            journalFailureKind: JournalLoadFailureKind.IoOrPermissionError,
            jobRemoteStages: remoteStages);

        Assert.Equal(0, extraFailed);
        Assert.Empty(failures);
        Assert.Equal(5, canceledItems.Count);
        Assert.Equal(2, unsentHeld);
        Assert.Equal(2, postSendUncertain);
        Assert.Equal(1, pubPendingVerify);

        Assert.Contains("未送信保留", canceledItems[0].ErrorMessage);
        Assert.Contains("未送信保留", canceledItems[1].ErrorMessage);
        Assert.Contains("送信開始後の結果要確認", canceledItems[2].ErrorMessage);
        Assert.Contains("送信開始後の結果要確認", canceledItems[3].ErrorMessage);
        Assert.Contains("公開切替済み・公開後確認待ち", canceledItems[4].ErrorMessage);
        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, canceledItems[4].NonRetryableOutcome);
    }

    // =========================================================================
    // v2.7.28 F3 (T06 / T08): When ReleaseClaimStrict fails due to lock timeout
    // AFTER a file was published & verified, OnPostCommitJournalFault MUST fire
    // with IoOrPermissionError while keeping Completed, AND once lock recovers,
    // RepairPendingClaimReleasesStrict() / PreflightCheckAndMigrateStrict()
    // MUST clear OwnerInstanceId/OwnerProcessId on disk!
    // =========================================================================
    [Fact]
    public async Task V2728_F3_ReleaseClaimOnlyFailure_PreservesCompleted_SignalsFault_AndRepairsClaimOnRecovery()
    {
        using var scope = new JournalScope();
        string localFile = Path.Combine(scope.DirectoryPath, "f3_payload.txt");
        File.WriteAllText(localFile, "F3_PAYLOAD_DATA", new UTF8Encoding(false));
        long expectedLen = new FileInfo(localFile).Length;

        var connInfo = new FtpConnectionInfo("127.0.0.1", 21, "u", "p", EncryptionOption.PlainFtp);
        var prevLock = PlatformServices.CrossProcessLock;
        JournalLoadFailureKind? observedFaultKind = null;
        string? observedFaultMsg = null;

        try
        {
            bool stagedOld = false;
            var ops = new FtpTransferEngine.SafeUploadRemoteOps
            {
                GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(10L),
                UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
                VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(expectedLen),
                VerifyTempKindAndSizeAtomicAsync = (_, _, _) => Task.FromResult((RemoteFileExistence.Exists, expectedLen)),
                RenameAsync = (src, _, _) =>
                {
                    if (src == "/site/f3.txt") stagedOld = true;
                    return Task.CompletedTask;
                },
                VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
                EnsureConnectedAsync = _ => Task.CompletedTask,
                CheckMainExistsAsync = (_, _) => Task.FromResult(stagedOld ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
                GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(10L),
                ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
                DeleteOldAndVerifyGoneAsync = (_, _) =>
                {
                    // Return false -> 1st lock call (UpsertStrict saving OldCleanupPending) succeeds,
                    // then 2nd lock call (ReleaseClaimStrict in finally) throws TimeoutException!
                    PlatformServices.CrossProcessLock = new CountDownTimeoutLockService(prevLock, allowBeforeTimeout: 1);
                    return Task.FromResult(false);
                },
                TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
                IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
                TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
                VerifyPublishedMainSizeAsync = (_, _) => Task.FromResult(expectedLen),
                PreferTwoStageOverwriteStaging = true,
                OnPostCommitJournalFault = (k, m) => { observedFaultKind = k; observedFaultMsg = m; }
            };

            var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                connInfo, "sess-f3", localFile, "/site/f3.txt", expectedLen,
                ops, beforeCommitSwapAsync: null, _ => { }, CancellationToken.None);

            // File was published & verified -> Completed MUST be preserved!
            Assert.Equal(SafeUploadOutcome.Completed, outcome);
            // ReleaseClaimStrict fault MUST be surfaced via OnPostCommitJournalFault (NOT swallowed silently)!
            Assert.Equal(JournalLoadFailureKind.IoOrPermissionError, observedFaultKind);
            Assert.NotNull(observedFaultMsg);
            Assert.True(UploadRecoveryJournal.PendingClaimReleaseRepairCount >= 1);

            // Restore lock -> PreflightCheckAndMigrateStrict MUST automatically clear the finished claim owner on disk!
            PlatformServices.CrossProcessLock = prevLock;
            var preAfterRecover = UploadRecoveryJournal.PreflightCheckAndMigrateStrict();
            Assert.True(preAfterRecover.IsHealthy);
            Assert.Equal(0, UploadRecoveryJournal.PendingClaimReleaseRepairCount);

            var remaining = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(FtpTransferEngine.BuildResourceKey(connInfo)));
            Assert.Equal("", remaining.OwnerInstanceId);
            Assert.Equal(0, remaining.OwnerProcessId);
        }
        finally
        {
            PlatformServices.CrossProcessLock = prevLock;
        }
    }

    // =========================================================================
    // v2.7.28 F4-Upload (T09-T10): When EndBatchScopeStrict fails on lock timeout,
    // local scope depth MUST still return to 0 (NOT leak as 1!), pending
    // finalization flag stays true, and subsequent normal small batches in the
    // SAME process MUST compact WAL normally without restart!
    // =========================================================================
    [Fact]
    public void V2728_F4_UploadEndBatchScopeLockFailure_DoesNotLeakDepth_NextSmallBatchesCompactCleanly()
    {
        using var scope = new JournalScope();
        var prevLock = PlatformServices.CrossProcessLock;
        try
        {
            // (1) First batch writes WAL entry, then EndBatchScope fails with lock timeout!
            var h1 = UploadRecoveryJournal.BeginBatchScope();
            var e1 = new UploadJournalEntry
            {
                Id = "f4-u1", ResourceKey = Resource, SiteKey = $"{Resource}|0",
                Host = "journal.test", Port = 21, User = "user", RemotePath = "/site/f4_1.txt",
                State = UploadJournalState.TempUploadPending, ExpectedNewSize = 10
            };
            UploadRecoveryJournal.RegisterNewStrict(e1);
            e1.State = UploadJournalState.TempUploaded;
            UploadRecoveryJournal.UpsertStrict(e1);
            Assert.True(File.Exists(UploadRecoveryJournal.WalPath));

            PlatformServices.CrossProcessLock = new AlwaysTimeoutLockService();
            var endEx = Assert.Throws<NonRetryableTransferException>(() => h1.Dispose());
            Assert.Equal(JournalLoadFailureKind.IoOrPermissionError, endEx.JournalFailureKind);
            // Duplicate Dispose MUST be safe no-op and local depth MUST be 0 (NOT leaked at 1)!
            h1.Dispose();
            Assert.Equal(0, UploadRecoveryJournal.ActiveBatchScopeDepthForTest);
            Assert.True(UploadRecoveryJournal.HasPendingBatchFinalizationForTest);

            // (2) Restore lock -> run 2 normal small batches in SAME process -> BOTH MUST compact WAL & leave .wal deleted!
            PlatformServices.CrossProcessLock = prevLock;
            for (int b = 2; b <= 3; b++)
            {
                using (UploadRecoveryJournal.BeginBatchScope())
                {
                    var eb = new UploadJournalEntry
                    {
                        Id = $"f4-u{b}", ResourceKey = Resource, SiteKey = $"{Resource}|0",
                        Host = "journal.test", Port = 21, User = "user", RemotePath = $"/site/f4_{b}.txt",
                        State = UploadJournalState.TempUploadPending, ExpectedNewSize = 20
                    };
                    UploadRecoveryJournal.RegisterNewStrict(eb);
                    eb.State = UploadJournalState.TempUploaded;
                    UploadRecoveryJournal.UpsertStrict(eb);
                }
                Assert.Equal(0, UploadRecoveryJournal.ActiveBatchScopeDepthForTest);
                Assert.False(UploadRecoveryJournal.HasPendingBatchFinalizationForTest);
                Assert.False(File.Exists(UploadRecoveryJournal.WalPath));
            }

            var loaded = UploadRecoveryJournal.LoadForResourceStrict(Resource);
            Assert.Equal(3, loaded.Count);
        }
        finally
        {
            PlatformServices.CrossProcessLock = prevLock;
        }
    }

    // =========================================================================
    // v2.7.28 F4-Download (T11): Same depth-leak prevention for DownloadPathOwnershipMap!
    // =========================================================================
    [Fact]
    public void V2728_F4_DownloadEndBatchCommitScopeLockFailure_DoesNotLeakDepth_NextSmallBatchFlushesCleanly()
    {
        using var scope = new JournalScope();
        string dlMapDir = Path.Combine(scope.DirectoryPath, "dl_map_f4");
        string dlRoot = Path.Combine(scope.DirectoryPath, "dl_root_f4");
        Directory.CreateDirectory(dlMapDir);
        Directory.CreateDirectory(dlRoot);

        string? prevMap = DownloadPathOwnershipMap.MapDirectoryOverride;
        var prevLock = PlatformServices.CrossProcessLock;
        string prevLang = LocalizationManager.CurrentCode;
        try
        {
            DownloadPathOwnershipMap.MapDirectoryOverride = dlMapDir;
            string resKey = "ftp://127.0.0.1:21|f4dl";

            var h1 = DownloadPathOwnershipMap.BeginBatchCommitScope();
            string tmp1 = Path.Combine(dlRoot, "f1.part");
            string dst1 = Path.Combine(dlRoot, "f1.txt");
            File.WriteAllText(tmp1, "DL_F4_1", new UTF8Encoding(false));
            DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                dlRoot, dst1, "/f1.txt", resKey, false,
                (d, ow) => File.Move(tmp1, d, overwrite: ow),
                candidateExistedBeforeDownload: false);
            Assert.True(DownloadPathOwnershipMap.HasPendingUnflushedBatchWal);

            PlatformServices.CrossProcessLock = new AlwaysTimeoutLockService();
            Assert.Throws<TimeoutException>(() => h1.Dispose());
            h1.Dispose(); // idempotent!
            Assert.Equal(0, DownloadPathOwnershipMap.ActiveBatchCommitScopeDepthForTest);
            Assert.True(DownloadPathOwnershipMap.HasPendingUnflushedBatchWal);

            // Restore lock -> next normal small batch in SAME process MUST flush & clear pending!
            PlatformServices.CrossProcessLock = prevLock;
            using (DownloadPathOwnershipMap.BeginBatchCommitScope())
            {
                string tmp2 = Path.Combine(dlRoot, "f2.part");
                string dst2 = Path.Combine(dlRoot, "f2.txt");
                File.WriteAllText(tmp2, "DL_F4_2", new UTF8Encoding(false));
                DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                    dlRoot, dst2, "/f2.txt", resKey, false,
                    (d, ow) => File.Move(tmp2, d, overwrite: ow),
                    candidateExistedBeforeDownload: false);
            }
            Assert.Equal(0, DownloadPathOwnershipMap.ActiveBatchCommitScopeDepthForTest);
            Assert.False(DownloadPathOwnershipMap.HasPendingUnflushedBatchWal);
        }
        finally
        {
            LocalizationManager.SetLanguage(prevLang);
            PlatformServices.CrossProcessLock = prevLock;
            DownloadPathOwnershipMap.MapDirectoryOverride = prevMap;
        }
    }

    // =========================================================================
    // v2.7.28 F5 (T12-T13): Real loopback FTP DownloadFilteredAsync with
    // BatchFlushFailureHookForTest("wal_flush") and ("sidecar_write") MUST
    // preserve saved files & Completed count, surface DownloadOwnershipFinalizationFailed
    // + error message, keep HasPendingUnflushedBatchWal == true, and recover via
    // FlushPendingBatchCommitStrict() with ZERO extra RETR commands!
    // =========================================================================
    [Fact]
    public async Task V2728_F5_DownloadFilteredAsync_FlushAndSidecarFailures_PreserveFilesAndSurfaceFinalizationFailure()
    {
        using var scope = new JournalScope();
        string dlMapDir = Path.Combine(scope.DirectoryPath, "dl_map_f5");
        string srvDir = Path.Combine(scope.DirectoryPath, "srv_f5");
        string localDir1 = Path.Combine(scope.DirectoryPath, "local_f5_1");
        string localDir2 = Path.Combine(scope.DirectoryPath, "local_f5_2");
        Directory.CreateDirectory(dlMapDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));
        Directory.CreateDirectory(localDir1);
        Directory.CreateDirectory(localDir2);

        File.WriteAllText(Path.Combine(srvDir, "site", "a.txt"), "DOWNLOAD_A_CONTENT", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(srvDir, "site", "b.txt"), "DOWNLOAD_B_CONTENT", new UTF8Encoding(false));

        int retrCount = 0;
        var (listener, port, loop, cts) = StartMinimalLoopbackFtpServer(srvDir, (cmd, _) =>
        {
            if (cmd == "RETR") Interlocked.Increment(ref retrCount);
        });

        string? prevMap = DownloadPathOwnershipMap.MapDirectoryOverride;
        try
        {
            DownloadPathOwnershipMap.MapDirectoryOverride = dlMapDir;
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine();
            var logs = new List<string>();
            await engine.ConnectAsync(connInfo, logs.Add, cts.Token);

            var targets = new[]
            {
                new RemoteSelectionTarget("/site/a.txt", "a.txt", IsDirectory: false, Size: 18),
                new RemoteSelectionTarget("/site/b.txt", "b.txt", IsDirectory: false, Size: 18),
            };

            // (1) Fail at "wal_flush"
            DownloadPathOwnershipMap.BatchFlushFailureHookForTest = stage =>
            {
                if (stage == "wal_flush") throw new IOException("Simulated wal_flush failure");
            };
            var resWal = await engine.DownloadFilteredAsync(
                targets, "", localDir1, maxConcurrency: 2, skipSameSize: false,
                logs.Add, (_, _) => { }, (_, _, _, _, _) => { }, cts.Token);
            DownloadPathOwnershipMap.BatchFlushFailureHookForTest = null;

            Assert.Equal(2, resWal.Completed);
            Assert.Equal(0, resWal.Failed);
            Assert.True(resWal.DownloadOwnershipFinalizationFailed);
            Assert.Contains("wal_flush", resWal.DownloadOwnershipFinalizationError ?? "");
            Assert.Equal("DOWNLOAD_A_CONTENT", File.ReadAllText(Path.Combine(localDir1, "site", "a.txt"), Encoding.UTF8));
            Assert.Equal("DOWNLOAD_B_CONTENT", File.ReadAllText(Path.Combine(localDir1, "site", "b.txt"), Encoding.UTF8));
            Assert.True(DownloadPathOwnershipMap.HasPendingUnflushedBatchWal);

            int retrBeforeResync = Volatile.Read(ref retrCount);
            DownloadPathOwnershipMap.FlushPendingBatchCommitStrict();
            Assert.False(DownloadPathOwnershipMap.HasPendingUnflushedBatchWal);
            Assert.Equal(retrBeforeResync, Volatile.Read(ref retrCount));

            // (2) Fail at "sidecar_write"
            DownloadPathOwnershipMap.BatchFlushFailureHookForTest = stage =>
            {
                if (stage == "sidecar_write") throw new IOException("Simulated sidecar_write failure");
            };
            var resSidecar = await engine.DownloadFilteredAsync(
                targets, "", localDir2, maxConcurrency: 2, skipSameSize: false,
                logs.Add, (_, _) => { }, (_, _, _, _, _) => { }, cts.Token);
            DownloadPathOwnershipMap.BatchFlushFailureHookForTest = null;

            Assert.Equal(2, resSidecar.Completed);
            Assert.Equal(0, resSidecar.Failed);
            Assert.True(resSidecar.DownloadOwnershipFinalizationFailed);
            Assert.Contains("sidecar_write", resSidecar.DownloadOwnershipFinalizationError ?? "");
            Assert.Equal("DOWNLOAD_A_CONTENT", File.ReadAllText(Path.Combine(localDir2, "site", "a.txt"), Encoding.UTF8));
            Assert.True(DownloadPathOwnershipMap.HasPendingUnflushedBatchWal);

            DownloadPathOwnershipMap.FlushPendingBatchCommitStrict();
            Assert.False(DownloadPathOwnershipMap.HasPendingUnflushedBatchWal);

            await engine.DisconnectAsync();
        }
        finally
        {
            DownloadPathOwnershipMap.BatchFlushFailureHookForTest = null;
            DownloadPathOwnershipMap.MapDirectoryOverride = prevMap;
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }


    // =========================================================================
    // v2.7.33 R2 (T01 / T02): Failed ReleaseClaimStrict(A) -> SAME-SESSION
    // reclaim (both recovery & manual) -> Preflight / RepairPending / other
    // Release / BatchEnd / stale Release(A, oldTok) MUST NEVER clear A's
    // active disk owner or allow a 2nd concurrent claim!
    // =========================================================================
    [Fact]
    public void V2733_R2_T01_T02_SameSessionReclaim_NeverClearedByPreflight_OtherRelease_ExplicitRepair_OrBatchEnd()
    {
        using var scope = new JournalScope();
        var prevLock = PlatformServices.CrossProcessLock;
        const string sameSession = "sess-r2-same";
        try
        {
            // Seed entries A and B owned by nobody
            var entryA = new UploadJournalEntry
            {
                Id = "r2-entry-a", ResourceKey = Resource, SiteKey = $"{Resource}|0",
                Host = "journal.test", Port = 21, User = "user", RemotePath = "/site/r2_a.txt",
                State = UploadJournalState.Swapped, ExpectedNewSize = 10
            };
            var entryB = new UploadJournalEntry
            {
                Id = "r2-entry-b", ResourceKey = Resource, SiteKey = $"{Resource}|0",
                Host = "journal.test", Port = 21, User = "user", RemotePath = "/site/r2_b.txt",
                State = UploadJournalState.Swapped, ExpectedNewSize = 10
            };
            UploadRecoveryJournal.RegisterNewStrict(entryA, out long initTokA);
            UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, initTokA);
            UploadRecoveryJournal.RegisterNewStrict(entryB, out long initTokB);
            UploadRecoveryJournal.ReleaseClaimStrict(entryB.Id, initTokB);

            // (1) Recovery claim A (gen 1), then ReleaseClaimStrict(A, tok1) fails with lock timeout!
            Assert.True(UploadRecoveryJournal.TryClaimForRecoveryStrict(entryA.Id, sameSession, false, out var c1, out long tok1));
            Assert.NotNull(c1);
            PlatformServices.CrossProcessLock = new AlwaysTimeoutLockService();
            Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, tok1));
            Assert.Equal(1, UploadRecoveryJournal.PendingClaimReleaseRepairCount);
            Assert.False(UploadRecoveryJournal.IsEntryActiveInProcessForTest(entryA.Id));

            // (2) Lock recovers -> Background recovery re-claims A in the EXACT SAME session (gen 2)!
            PlatformServices.CrossProcessLock = prevLock;
            Assert.True(UploadRecoveryJournal.TryClaimForRecoveryStrict(entryA.Id, sameSession, false, out var c2, out long tok2));
            Assert.NotNull(c2);
            Assert.True(tok2 > tok1);
            Assert.True(UploadRecoveryJournal.IsEntryActiveInProcessForTest(entryA.Id));
            Assert.Equal(0, UploadRecoveryJournal.PendingClaimReleaseRepairCount);

            // (3) Run ALL repair entry points + stale Release(A, tok1) while A (tok2) is active:
            //     Preflight, explicit RepairPendingClaimReleasesStrict, other entry Release(B), BatchScope end, and stale Release(A, tok1)!
            var pf = UploadRecoveryJournal.PreflightCheckAndMigrateStrict();
            Assert.True(pf.IsHealthy);
            Assert.Equal(0, UploadRecoveryJournal.RepairPendingClaimReleasesStrict());

            Assert.True(UploadRecoveryJournal.TryClaimForRecoveryStrict(entryB.Id, sameSession, false, out _, out long tokB));
            UploadRecoveryJournal.ReleaseClaimStrict(entryB.Id, tokB);

            using (UploadRecoveryJournal.BeginBatchScope()) { }

            // Stale delayed Release(A, tok1) MUST NOT clear disk owner or active status of tok2!
            UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, tok1);

            var diskA = UploadRecoveryJournal.LoadForResourceStrict(Resource).Single(e => e.Id == entryA.Id);
            Assert.Equal(UploadRecoveryJournal.CurrentInstanceId, diskA.OwnerInstanceId);
            Assert.True(diskA.OwnerProcessId > 0);
            Assert.Equal(OwnerLivenessState.Live, UploadRecoveryJournal.GetOwnerLiveness(diskA));
            Assert.True(UploadRecoveryJournal.IsEntryActiveInProcessForTest(entryA.Id));
            // Second concurrent claim MUST be rejected!
            Assert.False(UploadRecoveryJournal.TryClaimForRecoveryStrict(entryA.Id, sameSession, false, out _, out _));

            // (4) Now release tok2 legitimately -> manual reclaim (gen 3) -> verify Preflight protects manual claim too!
            UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, tok2);
            Assert.True(UploadRecoveryJournal.TryClaimForManualResolutionWithTokenStrict(
                entryA.Id, sameSession, out var mClaim, out string mReject, out long tok3));
            Assert.NotNull(mClaim);
            Assert.Equal("", mReject);
            Assert.True(tok3 > tok2);
            Assert.True(UploadRecoveryJournal.PreflightCheckAndMigrateStrict().IsHealthy);
            var diskManualA = UploadRecoveryJournal.LoadForResourceStrict(Resource).Single(e => e.Id == entryA.Id);
            Assert.Equal(OwnerLivenessState.Live, UploadRecoveryJournal.GetOwnerLiveness(diskManualA));
            Assert.False(UploadRecoveryJournal.TryClaimForRecoveryStrict(entryA.Id, sameSession, false, out _, out _));

            UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, tok3);
        }
        finally
        {
            PlatformServices.CrossProcessLock = prevLock;
        }
    }

    // =========================================================================
    // v2.7.33 R2 (T03): Re-claim interleaving AFTER inner ReleaseClaimStrict
    // unlock and BEFORE outer finally runs MUST NOT be unmarked by the old
    // release's outer finally!
    // =========================================================================
    [Fact]
    public void V2733_R2_T03_DelayedOldReleaseOuterFinally_NeverUnmarksNewlyReclaimedEntry()
    {
        using var scope = new JournalScope();
        long interleavedTok = 0;
        try
        {
            var entryA = new UploadJournalEntry
            {
                Id = "r2-t03-a", ResourceKey = Resource, SiteKey = $"{Resource}|0",
                Host = "journal.test", Port = 21, User = "user", RemotePath = "/site/r2_t03.txt",
                State = UploadJournalState.Swapped, ExpectedNewSize = 10
            };
            UploadRecoveryJournal.RegisterNewStrict(entryA, out long tok1);

            UploadRecoveryJournal.OnAfterReleaseUnlockBeforeOuterFinallyForTest = () =>
            {
                // Right after ReleaseClaimStrict(tok1) releases the cross-process lock, BEFORE its outer finally runs:
                // another thread/task legitimately re-claims A with tok2!
                UploadRecoveryJournal.OnAfterReleaseUnlockBeforeOuterFinallyForTest = null;
                bool reclaimed = UploadRecoveryJournal.TryClaimForRecoveryStrict(entryA.Id, "sess-t03", false, out _, out interleavedTok);
                Assert.True(reclaimed);
                Assert.True(interleavedTok > tok1);
            };

            UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, tok1);

            // Outer finally of tok1 MUST NOT have unmarked tok2!
            Assert.True(interleavedTok > tok1);
            Assert.True(UploadRecoveryJournal.IsEntryActiveInProcessForTest(entryA.Id));
            var diskA = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(Resource));
            Assert.Equal(OwnerLivenessState.Live, UploadRecoveryJournal.GetOwnerLiveness(diskA));
            Assert.False(UploadRecoveryJournal.TryClaimForRecoveryStrict(entryA.Id, "sess-t03", false, out _, out _));

            UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, interleavedTok);
            Assert.False(UploadRecoveryJournal.IsEntryActiveInProcessForTest(entryA.Id));
        }
        finally
        {
            UploadRecoveryJournal.OnAfterReleaseUnlockBeforeOuterFinallyForTest = null;
        }
    }

    // =========================================================================
    // v2.7.33 R2 (T04): Contrast checks — unclaimed failed release IS repaired
    // on recovery; foreign instance owner is NOT cleared; deleted entry pending
    // is cleanly discarded!
    // =========================================================================
    [Fact]
    public void V2733_R2_T04_Contrast_UnclaimedRepairClearsOwner_DeletedAndForeignCleanedSafely()
    {
        using var scope = new JournalScope();
        var prevLock = PlatformServices.CrossProcessLock;
        int baselineTracked = UploadRecoveryJournal.TrackedClaimLifecycleCount;
        try
        {
            var eUnclaimed = new UploadJournalEntry
            {
                Id = "r2-t04-unclaimed", ResourceKey = Resource, SiteKey = $"{Resource}|0",
                Host = "journal.test", Port = 21, User = "user", RemotePath = "/site/t04_u.txt",
                State = UploadJournalState.OldCleanupPending, ExpectedNewSize = 10
            };
            UploadRecoveryJournal.RegisterNewStrict(eUnclaimed, out long tokU);

            var eDeleted = new UploadJournalEntry
            {
                Id = "r2-t04-deleted", ResourceKey = Resource, SiteKey = $"{Resource}|0",
                Host = "journal.test", Port = 21, User = "user", RemotePath = "/site/t04_d.txt",
                State = UploadJournalState.OldCleanupPending, ExpectedNewSize = 10
            };
            UploadRecoveryJournal.RegisterNewStrict(eDeleted, out long tokD);

            var eForeign = new UploadJournalEntry
            {
                Id = "r2-t04-foreign", ResourceKey = Resource, SiteKey = $"{Resource}|0",
                Host = "journal.test", Port = 21, User = "user", RemotePath = "/site/t04_f.txt",
                State = UploadJournalState.OldCleanupPending, ExpectedNewSize = 10
            };
            UploadRecoveryJournal.RegisterNewStrict(eForeign, out long tokF);

            // Fail release for all three
            PlatformServices.CrossProcessLock = new AlwaysTimeoutLockService();
            Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.ReleaseClaimStrict(eUnclaimed.Id, tokU));
            Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.ReleaseClaimStrict(eDeleted.Id, tokD));
            Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.ReleaseClaimStrict(eForeign.Id, tokF));
            Assert.Equal(3, UploadRecoveryJournal.PendingClaimReleaseRepairCount);

            // Restore lock -> remove eDeleted, and simulate foreign process taking over eForeign on disk
            PlatformServices.CrossProcessLock = prevLock;
            UploadRecoveryJournal.RemoveStrict(eDeleted.Id);
            var foreignCopy = UploadRecoveryJournal.LoadForResourceStrict(Resource).Single(x => x.Id == eForeign.Id);
            foreignCopy.OwnerInstanceId = "foreign-instance-other-host";
            foreignCopy.OwnerProcessId = 999999;
            UploadRecoveryJournal.UpsertStrict(foreignCopy);

            var pf = UploadRecoveryJournal.PreflightCheckAndMigrateStrict();
            Assert.True(pf.IsHealthy);
            Assert.Equal(0, UploadRecoveryJournal.PendingClaimReleaseRepairCount);
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(eUnclaimed.Id));
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(eDeleted.Id));
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(eForeign.Id));

            var allKept = UploadRecoveryJournal.LoadForResourceStrict(Resource);
            Assert.Equal(2, allKept.Count);
            var keptUnclaimed = allKept.Single(x => x.Id == eUnclaimed.Id);
            Assert.Equal("", keptUnclaimed.OwnerInstanceId);
            Assert.Equal(0, keptUnclaimed.OwnerProcessId);
            var keptForeign = allKept.Single(x => x.Id == eForeign.Id);
            Assert.Equal("foreign-instance-other-host", keptForeign.OwnerInstanceId);
            Assert.Equal(999999, keptForeign.OwnerProcessId);
        }
        finally
        {
            PlatformServices.CrossProcessLock = prevLock;
        }
    }

    // =========================================================================
    // v2.7.33 R1 (T07): Pool MUST process IsJournalFatal BEFORE DeferForReverify
    // and RequeueJob, waking waiting workers immediately with ZERO false expiry,
    // ZERO duplicate/requeue loop, and ZERO second connect!
    // =========================================================================
    [Fact]
    public async Task V2733_R1_T07_PoolFatalPrecedesDeferAndRequeue_AndExternalStopTokenWakesWaiter()
    {
        // (1) DeferForReverify=true + IsJournalFatal=true MUST prioritize fatal and wake Worker B immediately!
        {
            var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
            var workerAConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var workerBBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int throttleCalls = 0, connectCalls = 0, expiredCalls = 0;

            var poolTask = AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
                jobReader: ch.Reader,
                totalJobCount: 2,
                fixedMaxWorkers: 2,
                controller: null,
                waitIfGloballyThrottledAsync: async tok =>
                {
                    if (Interlocked.Increment(ref throttleCalls) == 2)
                    {
                        workerBBlocked.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, tok);
                    }
                },
                connectWorkerAsync: (_, _, _) =>
                {
                    Interlocked.Increment(ref connectCalls);
                    workerAConnected.TrySetResult();
                    return Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object()));
                },
                disposeClientAsync: (_, _) => ValueTask.CompletedTask,
                processJobAsync: (_, slot, _, _) => Task.FromResult(new WorkerJobResult<object>(
                    slot.Current, CompletedForRampUp: false, IsAuthFatal: false,
                    DeferForReverify: true,
                    DeferReverifyUntilUtc: DateTime.UtcNow.AddSeconds(2),
                    IsJournalFatal: true,
                    JournalFatalMessage: "Simulated R1 defer+journal fatal",
                    JournalFailureKind: JournalLoadFailureKind.IoOrPermissionError)),
                onAuthFatal: null,
                onSecurityRejected: null,
                onRampUp: null,
                ct: CancellationToken.None,
                initialStaggerMs: 0,
                onDeferredReverifyExpired: (_, _) => Interlocked.Increment(ref expiredCalls));

            await Task.WhenAny(Task.WhenAll(workerAConnected.Task, workerBBlocked.Task), Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.True(workerAConnected.Task.IsCompleted && workerBBlocked.Task.IsCompleted);
            await ch.Writer.WriteAsync(0);
            ch.Writer.Complete();

            var finished = await Task.WhenAny(poolTask, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(poolTask, finished);
            var summary = await poolTask;
            Assert.True(summary.JournalFatal);
            Assert.Equal(JournalLoadFailureKind.IoOrPermissionError, summary.JournalFailureKind);
            Assert.Equal(1, Volatile.Read(ref connectCalls));
            Assert.Equal(0, Volatile.Read(ref expiredCalls));
        }

        // (2) RequeueJob=true + IsJournalFatal=true MUST prioritize fatal without requeue loop!
        {
            var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
            await ch.Writer.WriteAsync(0);
            ch.Writer.Complete();
            int jobRuns = 0;

            var summary = await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
                jobReader: ch.Reader,
                totalJobCount: 1,
                fixedMaxWorkers: 1,
                controller: null,
                waitIfGloballyThrottledAsync: null,
                connectWorkerAsync: (_, _, _) => Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object())),
                disposeClientAsync: (_, _) => ValueTask.CompletedTask,
                processJobAsync: (_, slot, _, _) =>
                {
                    Interlocked.Increment(ref jobRuns);
                    return Task.FromResult(new WorkerJobResult<object>(
                        slot.Current, CompletedForRampUp: false, IsAuthFatal: false,
                        RequeueJob: true,
                        IsJournalFatal: true,
                        JournalFatalMessage: "Simulated R1 requeue+journal fatal",
                        JournalFailureKind: JournalLoadFailureKind.IoOrPermissionError));
                },
                onAuthFatal: null,
                onSecurityRejected: null,
                onRampUp: null,
                ct: CancellationToken.None,
                initialStaggerMs: 0);

            Assert.True(summary.JournalFatal);
            Assert.Equal(1, Volatile.Read(ref jobRuns));
        }
    }

    // =========================================================================
    // v2.7.33 R1 (T06): Real SafeUploadCore (post-publish verify transient defer
    // + ReleaseClaimStrict lock timeout -> OnPostCommitJournalFault -> shared
    // dispatchStopCts) wired to real RunManagedWorkerPoolWithSlotAsync MUST wake
    // Worker B waiting in pre-connect throttle WITHOUT canceling user ct!
    // =========================================================================
    [Fact]
    public async Task V2733_R1_T06_RealSafeUploadPostPublishDeferAndReleaseFault_WakesWaitingPoolWorkerWithoutUserCancel()
    {
        using var scope = new JournalScope();
        string localFile = Path.Combine(scope.DirectoryPath, "r1_t06.txt");
        File.WriteAllText(localFile, "R1_T06_PUBLISHED", new UTF8Encoding(false));
        long expectedLen = new FileInfo(localFile).Length;

        var connInfo = new FtpConnectionInfo("127.0.0.1", 21, "u", "p", EncryptionOption.PlainFtp);
        var prevLock = PlatformServices.CrossProcessLock;

        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        var workerAConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerBBlockedInThrottle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int throttleCalls = 0;
        int connectCalls = 0;

        using var sharedStopCts = new CancellationTokenSource();
        int extJournalFatal = 0;
        int extJournalKind = 0;
        string? extJournalMsg = null;

        try
        {
            var poolTask = AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
                jobReader: ch.Reader,
                totalJobCount: 2,
                fixedMaxWorkers: 2,
                controller: null,
                waitIfGloballyThrottledAsync: async tok =>
                {
                    if (Interlocked.Increment(ref throttleCalls) == 2)
                    {
                        workerBBlockedInThrottle.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, tok);
                    }
                },
                connectWorkerAsync: (_, _, _) =>
                {
                    Interlocked.Increment(ref connectCalls);
                    workerAConnected.TrySetResult();
                    return Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object()));
                },
                disposeClientAsync: (_, _) => ValueTask.CompletedTask,
                processJobAsync: async (_, slot, _, _) =>
                {
                    JournalLoadFailureKind postFaultKind = JournalLoadFailureKind.None;
                    string? postFaultMsg = null;

                    var ops = new FtpTransferEngine.SafeUploadRemoteOps
                    {
                        GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
                        UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
                        VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(expectedLen),
                        VerifyTempKindAndSizeAtomicAsync = (_, _, _) => Task.FromResult((RemoteFileExistence.Exists, expectedLen)),
                        RenameAsync = (_, _, _) => Task.CompletedTask,
                        VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
                        EnsureConnectedAsync = _ => Task.CompletedTask,
                        CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.NotFound),
                        GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-1L),
                        ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
                        DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
                        TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
                        IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
                        TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
                        // Direct new-file publish succeeded; post-publish verify throws IOException ->
                        // Standard mode persists defer state (1st lock call) then throws IsTransientDeferredRecoverable,
                        // and finally ReleaseClaimStrict hits 2nd lock call timeout -> OnPostCommitJournalFault!
                        VerifyPublishedMainSizeAsync = (_, _) =>
                        {
                            PlatformServices.CrossProcessLock = new CountDownTimeoutLockService(prevLock, allowBeforeTimeout: 1);
                            throw new IOException("Simulated post-publish verify transient failure");
                        },
                        PreferTwoStageOverwriteStaging = false,
                        PostPublishVerifyStageTimeout = TimeSpan.FromSeconds(5),
                        OnPostCommitJournalFault = (jk, jm) =>
                        {
                            postFaultKind = jk;
                            postFaultMsg = jm;
                            Volatile.Write(ref extJournalKind, (int)jk);
                            extJournalMsg = jm;
                            Interlocked.Exchange(ref extJournalFatal, 1);
                            sharedStopCts.Cancel();
                        }
                    };

                    bool deferred = false;
                    try
                    {
                        await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                            connInfo, "sess-r1-t06", localFile, "/site/r1_t06.txt", expectedLen,
                            ops, beforeCommitSwapAsync: null, _ => { }, CancellationToken.None,
                            effectiveRecoveryMode: AutoRecoveryMode.Standard);
                    }
                    catch (NonRetryableTransferException nrex) when (nrex.IsTransientDeferredRecoverable)
                    {
                        deferred = true;
                    }

                    Assert.True(deferred);
                    Assert.Equal(JournalLoadFailureKind.IoOrPermissionError, postFaultKind);
                    bool hasFault = postFaultKind != JournalLoadFailureKind.None;
                    return new WorkerJobResult<object>(
                        slot.Current, CompletedForRampUp: false, IsAuthFatal: false,
                        DeferForReverify: !hasFault,
                        IsJournalFatal: hasFault,
                        JournalFatalMessage: postFaultMsg,
                        JournalFailureKind: postFaultKind);
                },
                onAuthFatal: null,
                onSecurityRejected: null,
                onRampUp: null,
                ct: CancellationToken.None,
                initialStaggerMs: 0,
                externalDispatchStopToken: sharedStopCts.Token,
                externalJournalFatalStateProvider: () => (
                    Volatile.Read(ref extJournalFatal) != 0,
                    (JournalLoadFailureKind)Volatile.Read(ref extJournalKind),
                    extJournalMsg));

            // Wait deterministically until Worker A is connected AND Worker B is blocked in pre-connect throttle!
            await Task.WhenAny(Task.WhenAll(workerAConnected.Task, workerBBlockedInThrottle.Task), Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.True(workerAConnected.Task.IsCompleted && workerBBlockedInThrottle.Task.IsCompleted);

            await ch.Writer.WriteAsync(0);
            ch.Writer.Complete();

            var finished = await Task.WhenAny(poolTask, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(poolTask, finished);
            var summary = await poolTask;
            Assert.True(summary.JournalFatal);
            Assert.Equal(JournalLoadFailureKind.IoOrPermissionError, summary.JournalFailureKind);
            Assert.Equal(1, Volatile.Read(ref connectCalls));
        }
        finally
        {
            PlatformServices.CrossProcessLock = prevLock;
        }
    }

    // =========================================================================
    // v2.7.33 O1 (T11): ReuploadPreRecoveryResult.PublishedToMain MUST be false
    // for pre-publish TransientDeferred and true only for post-publish resume
    // TransientDeferred!
    // =========================================================================
    [Fact]
    public void V2733_O1_T11_ReuploadPreRecoveryResult_PublishedToMain_DistinguishesPreAndPostPublishDefer()
    {
        var prePublishDefer = new ReuploadPreRecoveryResult(ReuploadPreRecoveryOutcome.TransientDeferred, DateTime.UtcNow.AddSeconds(2), "pre-publish");
        var postPublishDefer = new ReuploadPreRecoveryResult(ReuploadPreRecoveryOutcome.TransientDeferred, DateTime.UtcNow.AddSeconds(2), "post-publish", PublishedToMain: true);
        Assert.False(prePublishDefer.PublishedToMain);
        Assert.True(postPublishDefer.PublishedToMain);
    }

    // =========================================================================
    // v2.7.33 O2 (T13) & F4 (T12): DownloadFilteredAsync BeginBatchCommitScope
    // lock failure MUST set DownloadOwnershipStartFailed=true,
    // DownloadOwnershipFinalizationFailed=false, Completed=0, RETR=0; AND
    // overlapping nested Upload/Download batch scopes MUST return to depth 0!
    // =========================================================================
    [Fact]
    public async Task V2733_O2_T13_And_F4_T12_DownloadBeginLockFailure_ZeroRetr_StartFailedFlag_AndNestedScopesZeroDepth()
    {
        using var scope = new JournalScope();
        string dlMapDir = Path.Combine(scope.DirectoryPath, "dl_map_o2");
        string srvDir = Path.Combine(scope.DirectoryPath, "srv_o2");
        string localDir = Path.Combine(scope.DirectoryPath, "local_o2");
        Directory.CreateDirectory(dlMapDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));
        Directory.CreateDirectory(localDir);
        File.WriteAllText(Path.Combine(srvDir, "site", "a.txt"), "O2_A", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(srvDir, "site", "b.txt"), "O2_B", new UTF8Encoding(false));

        int retrCount = 0;
        var (listener, port, loop, cts) = StartMinimalLoopbackFtpServer(srvDir, (cmd, _) =>
        {
            if (cmd == "RETR") Interlocked.Increment(ref retrCount);
        });

        string? prevMap = DownloadPathOwnershipMap.MapDirectoryOverride;
        var prevLock = PlatformServices.CrossProcessLock;
        try
        {
            DownloadPathOwnershipMap.MapDirectoryOverride = dlMapDir;
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine();
            var logs = new List<string>();
            await engine.ConnectAsync(connInfo, logs.Add, cts.Token);

            var targets = new[]
            {
                new RemoteSelectionTarget("/site/a.txt", "a.txt", IsDirectory: false, Size: 4),
                new RemoteSelectionTarget("/site/b.txt", "b.txt", IsDirectory: false, Size: 4),
            };

            // (1) O2: Fail BeginBatchCommitScope via cross-process lock timeout
            //     (allow 1st lock call if plan reads ownership map, then fail BeginBatchCommitScope!)
            // First warm-read ownership map, then inject AlwaysTimeoutLockService right before BeginBatchCommitScope via ExecuteJobsAsync?
            // DownloadFilteredAsync (#1: L19125) and ExecuteJobsAsync (#2: L31056) each read LoadSnapshotIndexStrict(),
            // so allow 2 calls and fail strictly on call #3 (DownloadPathOwnershipMap.BeginBatchCommitScope at L31574)!
            PlatformServices.CrossProcessLock = new CountDownTimeoutLockService(prevLock, allowBeforeTimeout: 2);
            var startRes = await engine.DownloadFilteredAsync(
                targets, "", localDir, maxConcurrency: 2, skipSameSize: false,
                logs.Add, (_, _) => { }, (_, _, _, _, _) => { }, cts.Token);
            PlatformServices.CrossProcessLock = prevLock;

            Assert.Equal(0, startRes.Completed);
            Assert.Equal(2, startRes.Failed);
            Assert.True(startRes.DownloadOwnershipStartFailed);
            Assert.False(startRes.DownloadOwnershipFinalizationFailed);
            Assert.Equal(0, Volatile.Read(ref retrCount));

            // Verify localized JA/EN start-blocked strings exist and do NOT claim files were saved
            LocalizationManager.SetLanguage("ja");
            string jaStart = LocalizationManager.T("msg.transfer_download_ownership_start_blocked", "ダウンロード", 2, "0.1s", "lock timeout");
            Assert.DoesNotContain("保存済み", jaStart);
            LocalizationManager.SetLanguage("en");
            string enStart = LocalizationManager.T("msg.transfer_download_ownership_start_blocked", "Download", 2, "0.1s", "lock timeout");
            Assert.DoesNotContain("files saved", enStart);

            // (2) F4 (T12): Overlapping nested Upload & Download batch scopes (depth 0 -> 1 -> 2 -> 1 -> 0)
            var u1 = UploadRecoveryJournal.BeginBatchScope();
            var u2 = UploadRecoveryJournal.BeginBatchScope();
            Assert.Equal(2, UploadRecoveryJournal.ActiveBatchScopeDepthForTest);
            u2.Dispose();
            Assert.Equal(1, UploadRecoveryJournal.ActiveBatchScopeDepthForTest);
            PlatformServices.CrossProcessLock = new AlwaysTimeoutLockService();
            Assert.Throws<NonRetryableTransferException>(() => u1.Dispose());
            u1.Dispose(); // duplicate dispose no-op
            Assert.Equal(0, UploadRecoveryJournal.ActiveBatchScopeDepthForTest);
            PlatformServices.CrossProcessLock = prevLock;
            using (UploadRecoveryJournal.BeginBatchScope()) { }
            Assert.Equal(0, UploadRecoveryJournal.ActiveBatchScopeDepthForTest);
            Assert.False(UploadRecoveryJournal.HasPendingBatchFinalizationForTest);

            var d1 = DownloadPathOwnershipMap.BeginBatchCommitScope();
            var d2 = DownloadPathOwnershipMap.BeginBatchCommitScope();
            Assert.Equal(2, DownloadPathOwnershipMap.ActiveBatchCommitScopeDepthForTest);
            d2.Dispose();
            Assert.Equal(1, DownloadPathOwnershipMap.ActiveBatchCommitScopeDepthForTest);
            PlatformServices.CrossProcessLock = new AlwaysTimeoutLockService();
            Assert.Throws<TimeoutException>(() => d1.Dispose());
            d1.Dispose();
            Assert.Equal(0, DownloadPathOwnershipMap.ActiveBatchCommitScopeDepthForTest);
            PlatformServices.CrossProcessLock = prevLock;
            using (DownloadPathOwnershipMap.BeginBatchCommitScope()) { }
            Assert.Equal(0, DownloadPathOwnershipMap.ActiveBatchCommitScopeDepthForTest);

            await engine.DisconnectAsync();
        }
        finally
        {
            PlatformServices.CrossProcessLock = prevLock;
            DownloadPathOwnershipMap.MapDirectoryOverride = prevMap;
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }


    // =========================================================================
    // v2.7.37 J1 (C1): Repeated normal RegisterNewStrict -> RemoveStrict ->
    // UnmarkActiveInProcess across 1,000 entries x 3 batches MUST retire every
    // completed entry cleanly with ZERO cumulative growth in LocalClaimStates!
    // =========================================================================
    [Fact]
    public void V2737_J1_C1_RepeatedNormalUploadLifecycle_ZeroRetentionGrowthAcrossMultipleBatches()
    {
        using var scope = new JournalScope();
        int baselineTracked = UploadRecoveryJournal.TrackedClaimLifecycleCount;
        int baselineActive = UploadRecoveryJournal.ActiveInProcessClaimCount;

        for (int batch = 0; batch < 3; batch++)
        {
            var batchIds = new List<string>(1000);
            using (UploadRecoveryJournal.BeginBatchScope())
            {
                for (int i = 0; i < 1000; i++)
                {
                    var entry = new UploadJournalEntry
                    {
                        Id = $"j1-c1-b{batch}-{i}-{Guid.NewGuid():N}",
                        ResourceKey = Resource,
                        SiteKey = $"{Resource}|0",
                        Host = "journal.test",
                        Port = 21,
                        User = "user",
                        RemotePath = $"/site/b{batch}/f{i}.txt",
                        State = UploadJournalState.TempUploadPending,
                        ExpectedNewSize = 16
                    };
                    batchIds.Add(entry.Id);
                    UploadRecoveryJournal.RegisterNewStrict(entry, out long tok);
                    UploadRecoveryJournal.RemoveStrict(entry.Id);
                    UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id, tok);
                }
            }

            Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(Resource));
            Assert.Equal(baselineActive, UploadRecoveryJournal.ActiveInProcessClaimCount);
            Assert.Equal(0, UploadRecoveryJournal.PendingClaimReleaseRepairCount);
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);
            foreach (string bid in batchIds)
            {
                Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(bid));
            }
        }
    }

    // =========================================================================
    // v2.7.37 J1 (C2 / C4): Barrier-synchronized delayed old Release catch &
    // outer finally interleaving with same-session reclaim and retirement MUST
    // NEVER clear new claim, NEVER revive stale pending repair, and MUST retire
    // to TrackedClaimLifecycleCount == 0 after all operations complete!
    // =========================================================================
    [Fact]
    public async Task V2737_J1_C2_C4_DelayedOldReleaseAndCatch_NeverClearNewClaimOrRevivePending_AndRetireCleanly()
    {
        using var scope = new JournalScope();
        var prevLock = PlatformServices.CrossProcessLock;
        const string sameSession = "sess-j1-c2-c4";
        int baselineTracked = UploadRecoveryJournal.TrackedClaimLifecycleCount;
        int baselineActive = UploadRecoveryJournal.ActiveInProcessClaimCount;

        try
        {
            var entryA = new UploadJournalEntry
            {
                Id = "j1-c2-c4-entry",
                ResourceKey = Resource,
                SiteKey = $"{Resource}|0",
                Host = "journal.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/j1_c4.txt",
                State = UploadJournalState.Swapped,
                ExpectedNewSize = 10
            };
            UploadRecoveryJournal.RegisterNewStrict(entryA, out long initTok);
            UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, initTok);
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryA.Id));

            // Claim gen 1
            Assert.True(UploadRecoveryJournal.TryClaimForRecoveryStrict(entryA.Id, sameSession, false, out _, out long tok1));
            Assert.Equal(baselineTracked + 1, UploadRecoveryJournal.TrackedClaimLifecycleCount);
            Assert.True(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryA.Id));

            // Start old Release(tok1) on a background task; fail lock, pause right inside catch BEFORE pending is recorded!
            var oldReleaseEnteredCatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowOldCatchContinue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            UploadRecoveryJournal.OnBeforeReleaseCatchRecordPendingForTest = () =>
            {
                UploadRecoveryJournal.OnBeforeReleaseCatchRecordPendingForTest = null;
                oldReleaseEnteredCatch.TrySetResult();
                allowOldCatchContinue.Task.GetAwaiter().GetResult();
            };

            PlatformServices.CrossProcessLock = new AlwaysTimeoutLockService();
            var oldReleaseTask = Task.Run(() =>
            {
                Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, tok1));
            });

            await Task.WhenAny(oldReleaseEnteredCatch.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.True(oldReleaseEnteredCatch.Task.IsCompleted);

            // While old Release(tok1) is paused inside catch, lock recovers, old active is cleared via timeout/unmark,
            // and gen 2 re-claims entryA in the EXACT same session, runs to completion, and releases!
            PlatformServices.CrossProcessLock = prevLock;
            UploadRecoveryJournal.UnmarkActiveInProcess(entryA.Id, tok1);
            Assert.True(UploadRecoveryJournal.TryClaimForRecoveryStrict(entryA.Id, sameSession, false, out _, out long tok2));
            Assert.True(tok2 > tok1);
            Assert.True(UploadRecoveryJournal.IsEntryActiveInProcessForTest(entryA.Id));

            // Now let delayed old Release(tok1)'s catch & finally resume WHILE tok2 is active!
            allowOldCatchContinue.TrySetResult();
            await oldReleaseTask;

            // Old catch MUST NOT revive pending repair, and old finally MUST NOT unmark tok2!
            Assert.Equal(0, UploadRecoveryJournal.PendingClaimReleaseRepairCount);
            Assert.True(UploadRecoveryJournal.IsEntryActiveInProcessForTest(entryA.Id));
            var diskDuringTok2 = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(Resource));
            Assert.Equal(OwnerLivenessState.Live, UploadRecoveryJournal.GetOwnerLiveness(diskDuringTok2));
            Assert.False(UploadRecoveryJournal.TryClaimForRecoveryStrict(entryA.Id, sameSession, false, out _, out _));

            // Legitimately release tok2 -> entryA MUST now retire completely from LocalClaimStates!
            UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, tok2);
            Assert.Equal(baselineActive, UploadRecoveryJournal.ActiveInProcessClaimCount);
            Assert.Equal(0, UploadRecoveryJournal.PendingClaimReleaseRepairCount);
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryA.Id));
        }
        finally
        {
            UploadRecoveryJournal.OnBeforeReleaseCatchRecordPendingForTest = null;
            PlatformServices.CrossProcessLock = prevLock;
        }
    }

    // =========================================================================
    // v2.7.37 J1 (C3): Repair save failure MUST keep pending repair intact until
    // save succeeds; AND new claim save failure MUST NOT mark entry active or
    // leak tracked lifecycle state!
    // =========================================================================
    [Fact]
    public void V2737_J1_C3_RepairSaveFailurePreservesPending_AndNewClaimSaveFailureDoesNotLeakActive()
    {
        using var scope = new JournalScope();
        var prevLock = PlatformServices.CrossProcessLock;
        int baselineTracked = UploadRecoveryJournal.TrackedClaimLifecycleCount;
        try
        {
            var entryA = new UploadJournalEntry
            {
                Id = "j1-c3-a",
                ResourceKey = Resource,
                SiteKey = $"{Resource}|0",
                Host = "journal.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/j1_c3_a.txt",
                State = UploadJournalState.OldCleanupPending,
                ExpectedNewSize = 10
            };
            UploadRecoveryJournal.RegisterNewStrict(entryA, out long tok1);

            // Fail release -> pending repair = 1
            PlatformServices.CrossProcessLock = new AlwaysTimeoutLockService();
            Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, tok1));
            Assert.Equal(1, UploadRecoveryJournal.PendingClaimReleaseRepairCount);
            PlatformServices.CrossProcessLock = prevLock;

            // (1) Repair save failure -> MUST throw IOException AND preserve pending repair = 1!
            UploadRecoveryJournal.OnBeforeSaveDocumentForTest = () => throw new IOException("Simulated repair save failure");
            Assert.Throws<IOException>(() => UploadRecoveryJournal.RepairPendingClaimReleasesStrict());
            Assert.Equal(1, UploadRecoveryJournal.PendingClaimReleaseRepairCount);
            Assert.Equal(baselineTracked + 1, UploadRecoveryJournal.TrackedClaimLifecycleCount);
            Assert.True(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryA.Id));

            // (2) Remove save failure hook -> repair succeeds -> pending = 0, tracked returns to baseline, disk owner cleared!
            UploadRecoveryJournal.OnBeforeSaveDocumentForTest = null;
            Assert.Equal(1, UploadRecoveryJournal.RepairPendingClaimReleasesStrict());
            Assert.Equal(0, UploadRecoveryJournal.PendingClaimReleaseRepairCount);
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryA.Id));
            var diskRepaired = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(Resource));
            Assert.Equal("", diskRepaired.OwnerInstanceId);

            // (3) New claim save failure -> MUST throw IOException, NOT mark active, and NOT leak TrackedClaimLifecycleCount!
            UploadRecoveryJournal.OnBeforeSaveDocumentForTest = () => throw new IOException("Simulated new claim save failure");
            Assert.Throws<IOException>(() =>
                UploadRecoveryJournal.TryClaimForRecoveryStrict(entryA.Id, "sess-c3", false, out _, out _));
            UploadRecoveryJournal.OnBeforeSaveDocumentForTest = null;
            Assert.False(UploadRecoveryJournal.IsEntryActiveInProcessForTest(entryA.Id));
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryA.Id));
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);
        }
        finally
        {
            UploadRecoveryJournal.OnBeforeSaveDocumentForTest = null;
            PlatformServices.CrossProcessLock = prevLock;
        }
    }

    // =========================================================================
    // v2.7.37 J1 (C5): Atomic handover (RegisterNewReplacingPreservedReuploadStrict)
    // and PathOperationLock RemoveStrict failure -> UnmarkActiveInProcess(id, tok)
    // MUST retire cleanly without leaving stale lifecycle entries!
    // =========================================================================
    [Fact]
    public void V2737_J1_C5_AtomicHandover_And_PathOperationLockRemoveFailure_CleanRetirement()
    {
        using var scope = new JournalScope();
        var prevLock = PlatformServices.CrossProcessLock;
        int baselineTracked = UploadRecoveryJournal.TrackedClaimLifecycleCount;
        int baselineActive = UploadRecoveryJournal.ActiveInProcessClaimCount;
        try
        {
            string manifestPath = Path.Combine(scope.DirectoryPath, "pres_manifest.json");
            File.WriteAllText(manifestPath, "{\"test\":true}", new UTF8Encoding(false));
            string manifestSha = Sha("{\"test\":true}");

            // (1) Atomic handover: prior preserved entry -> replaced by newEntry -> prior retired immediately, new retired on RemoveStrict!
            var prior = new UploadJournalEntry
            {
                Id = "j1-c5-prior",
                ResourceKey = Resource,
                SiteKey = $"{Resource}|0",
                Host = "journal.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/handover.txt",
                State = UploadJournalState.ManualReviewRequired,
                PreservationPhase = PreservationTransactionPhase.ReuploadPending,
                PreservationManifestPath = manifestPath,
                PreservationManifestSha256 = manifestSha,
                ExpectedNewSize = 10
            };
            UploadRecoveryJournal.RegisterNewStrict(prior, out long priorTok);
            Assert.Equal(baselineTracked + 1, UploadRecoveryJournal.TrackedClaimLifecycleCount);
            Assert.True(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(prior.Id));

            var nextEntry = new UploadJournalEntry
            {
                Id = "j1-c5-next",
                ResourceKey = Resource,
                SiteKey = $"{Resource}|0",
                Host = "journal.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/handover.txt",
                State = UploadJournalState.TempUploadPending,
                ExpectedNewSize = 20
            };
            UploadRecoveryJournal.RegisterNewReplacingPreservedReuploadStrict(
                nextEntry, prior.Id, manifestPath, manifestSha, out long nextTok);

            // Prior ID retired; only nextEntry is tracked!
            Assert.False(UploadRecoveryJournal.IsEntryActiveInProcessForTest(prior.Id));
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(prior.Id));
            Assert.True(UploadRecoveryJournal.IsEntryActiveInProcessForTest(nextEntry.Id));
            Assert.Equal(baselineTracked + 1, UploadRecoveryJournal.TrackedClaimLifecycleCount);

            // Stale outer handover cleanup for priorTok MUST NOT affect nextEntry and MUST retire cleanly!
            UploadRecoveryJournal.ReleaseClaimStrict(prior.Id, priorTok);
            Assert.True(UploadRecoveryJournal.IsEntryActiveInProcessForTest(nextEntry.Id));
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(prior.Id));
            Assert.Equal(baselineTracked + 1, UploadRecoveryJournal.TrackedClaimLifecycleCount);

            UploadRecoveryJournal.RemoveStrict(nextEntry.Id);
            UploadRecoveryJournal.UnmarkActiveInProcess(nextEntry.Id, nextTok);
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(nextEntry.Id));
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);

            // (2) PathOperationLock: RegisterNewStrict -> RemoveStrict fails -> UnmarkActiveInProcess(id, tok) retires cleanly!
            var opLock = new UploadJournalEntry
            {
                Id = "j1-c5-oplock",
                ResourceKey = Resource,
                SiteKey = $"{Resource}|0",
                Host = "journal.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/rename_target.txt",
                State = UploadJournalState.PathOperationLock
            };
            UploadRecoveryJournal.RegisterNewStrict(opLock, out long opTok);
            Assert.Equal(baselineTracked + 1, UploadRecoveryJournal.TrackedClaimLifecycleCount);
            Assert.True(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(opLock.Id));

            PlatformServices.CrossProcessLock = new AlwaysTimeoutLockService();
            try
            {
                UploadRecoveryJournal.RemoveStrict(opLock.Id);
                Assert.Fail("Expected RemoveStrict to throw on lock timeout");
            }
            catch (NonRetryableTransferException)
            {
                UploadRecoveryJournal.UnmarkActiveInProcess(opLock.Id, opTok);
            }
            finally
            {
                PlatformServices.CrossProcessLock = prevLock;
            }

            Assert.Equal(baselineActive, UploadRecoveryJournal.ActiveInProcessClaimCount);
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(opLock.Id));
        }
        finally
        {
            PlatformServices.CrossProcessLock = prevLock;
        }
    }

    // =========================================================================
    // v2.7.37 J1 (C6): Real UploadPathsAsync + loopback FTP across 3 batches
    // (new upload -> overwrite -> disconnect/reconnect -> overwrite) MUST match
    // server content and return TrackedClaimLifecycleCount == 0 after each batch!
    // =========================================================================
    [Fact]
    public async Task V2737_J1_C6_RealLoopbackFtpUpload_MultipleBatchesNewAndOverwriteWithReconnect_ZeroLifecycleAccumulation()
    {
        using var scope = new JournalScope();
        string srcDir = Path.Combine(scope.DirectoryPath, "src_c6");
        string srvDir = Path.Combine(scope.DirectoryPath, "srv_c6");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));

        var targets = new List<LocalSelectionTarget>();
        for (int i = 0; i < 10; i++)
        {
            string p = Path.Combine(srcDir, $"c6_{i:D2}.txt");
            File.WriteAllText(p, $"BATCH0_DATA_{i:D2}", new UTF8Encoding(false));
            targets.Add(new LocalSelectionTarget(p, IsDirectory: false));
        }

        var (listener, port, loop, cts) = StartMinimalLoopbackFtpServer(srvDir);
        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine();
            var logs = new List<string>();
            await engine.ConnectAsync(connInfo, logs.Add, cts.Token);
            int baselineTracked = UploadRecoveryJournal.TrackedClaimLifecycleCount;
            int baselineActive = UploadRecoveryJournal.ActiveInProcessClaimCount;

            // Batch 1: New upload
            var r1 = await engine.UploadPathsAsync(targets, "/site", maxConcurrency: 4,
                new UploadOverwritePolicy(alwaysOverwrite: true), logs.Add, (_, _, _, _, _) => { }, cts.Token);
            Assert.Equal(10, r1.Completed);
            Assert.Equal(0, r1.Failed);
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);
            Assert.Equal(baselineActive, UploadRecoveryJournal.ActiveInProcessClaimCount);
            Assert.Equal(0, UploadRecoveryJournal.PendingClaimReleaseRepairCount);

            // Batch 2: Overwrite with updated content
            for (int i = 0; i < 10; i++)
                File.WriteAllText(Path.Combine(srcDir, $"c6_{i:D2}.txt"), $"BATCH1_UPDATED_{i:D2}", new UTF8Encoding(false));
            var r2 = await engine.UploadPathsAsync(targets, "/site", maxConcurrency: 4,
                new UploadOverwritePolicy(alwaysOverwrite: true), logs.Add, (_, _, _, _, _) => { }, cts.Token);
            Assert.Equal(10, r2.Completed);
            Assert.Equal(0, r2.Failed);
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);

            // Disconnect & Reconnect -> Batch 3: Overwrite again
            await engine.DisconnectAsync();
            await engine.ConnectAsync(connInfo, logs.Add, cts.Token);
            for (int i = 0; i < 10; i++)
                File.WriteAllText(Path.Combine(srcDir, $"c6_{i:D2}.txt"), $"BATCH2_FINAL_{i:D2}", new UTF8Encoding(false));
            var r3 = await engine.UploadPathsAsync(targets, "/site", maxConcurrency: 4,
                new UploadOverwritePolicy(alwaysOverwrite: true), logs.Add, (_, _, _, _, _) => { }, cts.Token);
            Assert.Equal(10, r3.Completed);
            Assert.Equal(0, r3.Failed);
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);
            Assert.Equal(baselineActive, UploadRecoveryJournal.ActiveInProcessClaimCount);
            Assert.Equal(0, UploadRecoveryJournal.PendingClaimReleaseRepairCount);

            for (int i = 0; i < 10; i++)
            {
                string srvFile = Path.Combine(srvDir, "site", $"c6_{i:D2}.txt");
                Assert.Equal($"BATCH2_FINAL_{i:D2}", File.ReadAllText(srvFile, Encoding.UTF8));
            }
            await engine.DisconnectAsync();
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.7.37 R1 (Production End-to-End): Real UploadPathsAsync -> real
    // ExecuteJobsAsync -> real RunManagedWorkerPoolWithSlotAsync -> real
    // ExecuteSafeUploadCoreAsync -> loopback FTP!
    // Worker A publishes file A -> enters post-publish verify unknown (Standard
    // defer) + ReleaseClaimStrict lock timeout -> MUST wake Worker B blocked in
    // pre-connect priority wait within 5s WITHOUT canceling userCt or releasing
    // priority gate, with ZERO STOR/RNTO/DELE for file B!
    // =========================================================================
    [Fact]
    public async Task V2737_R1_ProductionExecuteJobsAsync_PostPublishDeferAndReleaseFault_WakesPreConnectWaiterWithoutUserCancel()
    {
        using var scope = new JournalScope();
        string srcDir = Path.Combine(scope.DirectoryPath, "src_r1_e2e");
        string srvDir = Path.Combine(scope.DirectoryPath, "srv_r1_e2e");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));

        string fileA = Path.Combine(srcDir, "a.txt");
        string fileB = Path.Combine(srcDir, "b.txt");
        File.WriteAllText(fileA, "R1_E2E_FILE_A", new UTF8Encoding(false));
        File.WriteAllText(fileB, "R1_E2E_FILE_B", new UTF8Encoding(false));
        var targets = new[]
        {
            new LocalSelectionTarget(fileA, IsDirectory: false),
            new LocalSelectionTarget(fileB, IsDirectory: false)
        };

        var prevLock = PlatformServices.CrossProcessLock;
        var workerAEnteredStor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerBInPriorityWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? priorityLease = null;
        string? publishedPath = null;
        int faultArmed = 0;
        int storCount = 0;
        int rntoCount = 0;
        int deleCount = 0;
        int acceptCount = 0;
        int acceptCountWhenBBlocked = -1;

        await using var engine = new FtpTransferEngine();

        var (listener, port, loop, srvCts) = StartMinimalLoopbackFtpServer(
            srvDir,
            onCmd: (cmd, arg) =>
            {
                if (cmd == "STOR")
                {
                    Interlocked.Increment(ref storCount);
                    if (priorityLease == null)
                    {
                        // Activate recovery priority gate AFTER Worker A entered STOR, then release Worker B into priority wait!
                        priorityLease = engine.EnterRecoveryPriorityForTest();
                        workerAEnteredStor.TrySetResult();
                    }
                }
                else if (cmd == "RNTO")
                {
                    Interlocked.Increment(ref rntoCount);
                    // Wait deterministically until Worker B is confirmed waiting in pre-connect priority wait!
                    workerBInPriorityWait.Task.Wait(TimeSpan.FromSeconds(5));
                    publishedPath = arg.Trim().StartsWith("/") ? arg.Trim() : "/site/" + arg.Trim();
                }
                else if (cmd == "DELE")
                {
                    Interlocked.Increment(ref deleCount);
                }
            },
            customReply: (cmd, relPath) =>
            {
                if (publishedPath != null &&
                    (string.Equals(relPath, publishedPath, StringComparison.Ordinal) ||
                     (cmd is "MLSD" or "LIST")))
                {
                    if (cmd == "MLST" && string.Equals(relPath, publishedPath, StringComparison.Ordinal))
                    {
                        if (Interlocked.Exchange(ref faultArmed, 1) == 0)
                        {
                            // Allow 1 lock call (UpsertStrict saving defer state), fail 2nd lock call (finally ReleaseClaimStrict)!
                            PlatformServices.CrossProcessLock = new CountDownTimeoutLockService(prevLock, allowBeforeTimeout: 1);
                        }
                        // Return type=file WITHOUT size= so VerifyRemoteFileKindAndSizeFtpCoreAsync falls back to SIZE/MLSD -> -1!
                        return $"250-Listing {relPath}\r\n type=file; {relPath}\r\n250 End";
                    }
                    if (cmd is "SIZE" or "MLSD" or "LIST")
                    {
                        return "451 Temporary verification unavailable";
                    }
                }
                return null;
            },
            onAccepted: () => Interlocked.Increment(ref acceptCount));

        using var userCts = new CancellationTokenSource();
        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            var logs = new List<string>();
            await engine.ConnectAsync(connInfo, logs.Add, userCts.Token);
            int baselineTracked = UploadRecoveryJournal.TrackedClaimLifecycleCount;

            // Deterministic barrier: hold Worker 1 before pre-connect priority wait until Worker 0 enters STOR & activates priority gate
            engine.OnBeforePreConnectThrottleForTest = async (wid, tok) =>
            {
                if (wid == 1)
                {
                    await workerAEnteredStor.Task.WaitAsync(tok);
                }
            };
            engine.OnEnteredPriorityWaitForTest = () =>
            {
                Interlocked.CompareExchange(ref acceptCountWhenBBlocked, Volatile.Read(ref acceptCount), -1);
                workerBInPriorityWait.TrySetResult();
            };

            var uploadTask = engine.UploadPathsAsync(
                targets, "/site", maxConcurrency: 2,
                new UploadOverwritePolicy(alwaysOverwrite: true),
                logs.Add, (_, _, _, _, _) => { }, userCts.Token);

            // Must complete promptly WITHOUT canceling userCts and WITHOUT disposing priorityLease!
            var finished = await Task.WhenAny(uploadTask, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(uploadTask, finished);
            Assert.False(userCts.IsCancellationRequested);
            Assert.True(workerBInPriorityWait.Task.IsCompleted);

            var res = await uploadTask;
            Assert.True(res.BlockedByJournal);
            Assert.Equal(JournalLoadFailureKind.IoOrPermissionError, res.JournalFailureKind);
            Assert.Equal(0, res.Completed);
            Assert.Equal(0, res.Failed);
            Assert.Equal(1, res.PublishedPendingVerifyCount);
            Assert.Equal(1, res.HeldCount);
            Assert.Equal(1, Volatile.Read(ref storCount));
            Assert.Equal(1, Volatile.Read(ref rntoCount));
            Assert.Equal(0, Volatile.Read(ref deleCount));
            Assert.Equal(Volatile.Read(ref acceptCountWhenBBlocked), Volatile.Read(ref acceptCount));
            Assert.NotNull(publishedPath);
            string srvPublished = Path.Combine(srvDir, publishedPath!.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(srvPublished));

            // Restore lock & verify pending repair clears cleanly
            PlatformServices.CrossProcessLock = prevLock;
            priorityLease?.Dispose();
            priorityLease = null;
            Assert.True(UploadRecoveryJournal.PreflightCheckAndMigrateStrict().IsHealthy);
            Assert.Equal(0, UploadRecoveryJournal.PendingClaimReleaseRepairCount);
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);

            await engine.DisconnectAsync();
        }
        finally
        {
            engine.OnBeforePreConnectThrottleForTest = null;
            engine.OnEnteredPriorityWaitForTest = null;
            priorityLease?.Dispose();
            PlatformServices.CrossProcessLock = prevLock;
            srvCts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.7.37 O1 (Real Path): Real TryRecoverBlockingEntryForReuploadAsync +
    // loopback FTP verifying:
    //   (a) Pre-publish defer -> PublishedToMain=false, onPublishedToMain NOT called
    //   (b) OldStagedConfirmed -> real RNTO -> post-publish unknown defer ->
    //       PublishedToMain=true AND onPublishedToMain called once
    //   (c) OldStagedConfirmed -> real RNTO -> post-publish defer + finally
    //       ReleaseClaimStrict timeout -> throws, YET onPublishedToMain ALREADY
    //       fired so published stage is monotonically preserved!
    // =========================================================================
    [Fact]
    public async Task V2737_O1_RealTryRecoverBlockingEntryForReuploadAsync_PrePublishDefer_PostPublishDefer_AndFinallyReleaseFault()
    {
        using var scope = new JournalScope();
        string localDir = Path.Combine(scope.DirectoryPath, "loc_o1");
        string srvDir = Path.Combine(scope.DirectoryPath, "srv_o1");
        Directory.CreateDirectory(localDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));

        string localFile = Path.Combine(localDir, "o1.txt");
        const string payload = "O1_RESUME_PAYLOAD";
        File.WriteAllText(localFile, payload, new UTF8Encoding(false));
        long expectedSize = new FileInfo(localFile).Length;
        string expectedSha = Sha(payload);

        var prevLock = PlatformServices.CrossProcessLock;
        string mode = "pre_publish_unknown";
        bool rntoDone = false;
        int faultArmed = 0;

        var (listener, port, loop, cts) = StartMinimalLoopbackFtpServer(
            srvDir,
            onCmd: (cmd, _) =>
            {
                if (cmd == "RNTO") rntoDone = true;
            },
            customReply: (cmd, relPath) =>
            {
                if (mode == "pre_publish_unknown" && string.Equals(relPath, "/site/o1_a.txt", StringComparison.Ordinal))
                {
                    if (cmd is "MLST" or "SIZE" or "MLSD" or "LIST") return "451 Temp unavailable before RNTO";
                }
                if (mode == "pre_publish_unknown" && cmd is "MLSD" or "LIST")
                {
                    return "451 Temp unavailable before RNTO";
                }
                if ((mode is "post_publish_defer" or "post_publish_finally_fault") && rntoDone)
                {
                    if (cmd == "MLST" && (relPath.EndsWith("/o1_b.txt", StringComparison.Ordinal) || relPath.EndsWith("/o1_c.txt", StringComparison.Ordinal)))
                    {
                        if (mode == "post_publish_finally_fault" && Interlocked.Exchange(ref faultArmed, 1) == 0)
                        {
                            // Allow 1 lock call (UpsertStrict saving defer state), fail 2nd (finally ReleaseClaimStrict)!
                            PlatformServices.CrossProcessLock = new CountDownTimeoutLockService(prevLock, allowBeforeTimeout: 1);
                        }
                        return $"250-Listing {relPath}\r\n type=file; {relPath}\r\n250 End";
                    }
                    if (cmd is "SIZE" or "MLSD" or "LIST")
                    {
                        return "451 Temp unavailable after RNTO";
                    }
                }
                return null;
            });

        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            string resKey = $"127.0.0.1|{port}|u";
            await using var engine = new FtpTransferEngine();
            var logs = new List<string>();
            await engine.ConnectAsync(connInfo, logs.Add, cts.Token);
            var client = engine.ActiveBrowseClientForTest!;
            Assert.NotNull(client);
            int baselineTracked = UploadRecoveryJournal.TrackedClaimLifecycleCount;

            // (a) Pre-publish defer (MAIN existence check Unknown BEFORE RNTO)
            File.WriteAllText(Path.Combine(srvDir, "site", "o1_a.txt.ftpdxtmp.1"), payload, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(srvDir, "site", "o1_a.txt.ftpdxold.1"), "OLD_DATA_A", new UTF8Encoding(false));
            var entryA = new UploadJournalEntry
            {
                Id = "o1-entry-a", ResourceKey = resKey, SiteKey = $"{resKey}|0",
                Host = "127.0.0.1", Port = port, User = "u",
                RemotePath = "/site/o1_a.txt",
                TempRemotePath = "/site/o1_a.txt.ftpdxtmp.1",
                OldRemotePath = "/site/o1_a.txt.ftpdxold.1",
                State = UploadJournalState.OldStagedConfirmed,
                ExpectedNewSize = expectedSize, ExpectedNewSha256 = expectedSha,
                OriginalSize = 10, OriginJobId = "job-o1-a",
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            UploadRecoveryJournal.RegisterNewStrict(entryA, out long tokA);
            UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, tokA);

            int pubCbA = 0;
            var (resA, _) = await engine.TryRecoverBlockingEntryForReuploadAsync(
                client, connInfo, "sess-o1", "/site/o1_a.txt", logs.Add, cts.Token,
                localSourcePath: localFile,
                expectedCurrentSourceSha256: expectedSha,
                expectedCurrentSourceSize: expectedSize,
                currentJobExecutionId: "job-o1-a",
                onPublishedToMain: () => Interlocked.Increment(ref pubCbA));
            Assert.Equal(ReuploadPreRecoveryOutcome.TransientDeferred, resA.Outcome);
            Assert.False(resA.PublishedToMain);
            Assert.Equal(0, pubCbA);
            Assert.False(File.Exists(Path.Combine(srvDir, "site", "o1_a.txt")));

            // (b) Post-publish defer (RNTO succeeds -> post-publish size unknown -> PublishedToMain=true & callback fired!)
            mode = "post_publish_defer";
            rntoDone = false;
            File.WriteAllText(Path.Combine(srvDir, "site", "o1_b.txt.ftpdxtmp.1"), payload, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(srvDir, "site", "o1_b.txt.ftpdxold.1"), "OLD_DATA_B", new UTF8Encoding(false));
            var entryB = new UploadJournalEntry
            {
                Id = "o1-entry-b", ResourceKey = resKey, SiteKey = $"{resKey}|0",
                Host = "127.0.0.1", Port = port, User = "u",
                RemotePath = "/site/o1_b.txt",
                TempRemotePath = "/site/o1_b.txt.ftpdxtmp.1",
                OldRemotePath = "/site/o1_b.txt.ftpdxold.1",
                State = UploadJournalState.OldStagedConfirmed,
                ExpectedNewSize = expectedSize, ExpectedNewSha256 = expectedSha,
                OriginalSize = 10, OriginJobId = "job-o1-b",
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            UploadRecoveryJournal.RegisterNewStrict(entryB, out long tokB);
            UploadRecoveryJournal.ReleaseClaimStrict(entryB.Id, tokB);

            int pubCbB = 0;
            var (resB, _) = await engine.TryRecoverBlockingEntryForReuploadAsync(
                client, connInfo, "sess-o1", "/site/o1_b.txt", logs.Add, cts.Token,
                localSourcePath: localFile,
                expectedCurrentSourceSha256: expectedSha,
                expectedCurrentSourceSize: expectedSize,
                currentJobExecutionId: "job-o1-b",
                onPublishedToMain: () => Interlocked.Increment(ref pubCbB));
            Assert.Equal(ReuploadPreRecoveryOutcome.TransientDeferred, resB.Outcome);
            Assert.True(resB.PublishedToMain);
            Assert.Equal(1, pubCbB);
            Assert.Equal(payload, File.ReadAllText(Path.Combine(srvDir, "site", "o1_b.txt"), Encoding.UTF8));

            // (c) Post-publish defer + finally ReleaseClaimStrict fault -> exception thrown, YET onPublishedToMain ALREADY fired!
            mode = "post_publish_finally_fault";
            rntoDone = false;
            faultArmed = 0;
            File.WriteAllText(Path.Combine(srvDir, "site", "o1_c.txt.ftpdxtmp.1"), payload, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(srvDir, "site", "o1_c.txt.ftpdxold.1"), "OLD_DATA_C", new UTF8Encoding(false));
            var entryC = new UploadJournalEntry
            {
                Id = "o1-entry-c", ResourceKey = resKey, SiteKey = $"{resKey}|0",
                Host = "127.0.0.1", Port = port, User = "u",
                RemotePath = "/site/o1_c.txt",
                TempRemotePath = "/site/o1_c.txt.ftpdxtmp.1",
                OldRemotePath = "/site/o1_c.txt.ftpdxold.1",
                State = UploadJournalState.OldStagedConfirmed,
                ExpectedNewSize = expectedSize, ExpectedNewSha256 = expectedSha,
                OriginalSize = 10, OriginJobId = "job-o1-c",
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            UploadRecoveryJournal.RegisterNewStrict(entryC, out long tokC);
            UploadRecoveryJournal.ReleaseClaimStrict(entryC.Id, tokC);

            int pubCbC = 0;
            await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
                engine.TryRecoverBlockingEntryForReuploadAsync(
                    client, connInfo, "sess-o1", "/site/o1_c.txt", logs.Add, cts.Token,
                    localSourcePath: localFile,
                    expectedCurrentSourceSha256: expectedSha,
                    expectedCurrentSourceSize: expectedSize,
                    currentJobExecutionId: "job-o1-c",
                    onPublishedToMain: () => Interlocked.Increment(ref pubCbC)));
            Assert.Equal(1, pubCbC);
            Assert.Equal(payload, File.ReadAllText(Path.Combine(srvDir, "site", "o1_c.txt"), Encoding.UTF8));

            PlatformServices.CrossProcessLock = prevLock;
            Assert.Equal(1, UploadRecoveryJournal.RepairPendingClaimReleasesStrict());
            Assert.Equal(0, UploadRecoveryJournal.PendingClaimReleaseRepairCount);
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryA.Id));
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryB.Id));
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryC.Id));

            await engine.DisconnectAsync();
        }
        finally
        {
            PlatformServices.CrossProcessLock = prevLock;
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }


    // =========================================================================
    // v2.7.40 O1 (Production End-to-End): Real UploadPathsAsync -> real
    // ExecuteJobsAsync -> OldStagedConfirmed defer -> real resume RNTO ->
    // post-publish verify unknown + finally ReleaseClaimStrict timeout!
    // MUST classify ONCE as PublishedPendingVerifyCount == 1 (Failed == 0,
    // BlockedByJournal == true, CommitStateUnknown, SourceIdentity preserved,
    // STOR == 1, RNTO == 2, server file content == new payload)!
    // =========================================================================
    [Fact]
    public async Task V2740_O1_ProductionUploadPathsAsync_TempResumeRntoAndFinallyReleaseFault_ClassifiesAsPublishedPendingVerifyOnce()
    {
        using var scope = new JournalScope();
        string srcDir = Path.Combine(scope.DirectoryPath, "src_o1_e2e");
        string srvDir = Path.Combine(scope.DirectoryPath, "srv_o1_e2e");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));

        const string oldPayload = "OLD_SERVER_V1_DATA";
        const string newPayload = "NEW_O1_E2E_PUBLISHED_CONTENT_V2";
        string localFile = Path.Combine(srcDir, "o1_e2e.txt");
        File.WriteAllText(localFile, newPayload, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(srvDir, "site", "o1_e2e.txt"), oldPayload, new UTF8Encoding(false));
        string expectedSha = Sha(newPayload);

        var prevLock = PlatformServices.CrossProcessLock;
        // Phase state machine (thread-safe via Volatile/Interlocked):
        //   0 = initial upload & two-stage staging (MAIN -> .ftpdxold)
        //   1 = staged old; fail EnsureMainStillAbsentBeforeFinalSwapAsync probes with 451 so Attempt 1 defers as OldStagedConfirmed
        //   2 = Attempt 1 deferred ([遅延再検証キュー移行 logged); allow Attempt 2 ConfirmOverwriteIfExistsAsync (NotFound) + TryRecoverBlockingEntryForReuploadAsync RNTO (TEMP -> MAIN)
        //   3 = Resume RNTO -> o1_e2e.txt issued; fail post-publish size verify (Unknown) and arm lock timeout on finally ReleaseClaimStrict!
        int phase = 0;
        int seenPreSwapMainProbe = 0;
        int faultArmed = 0;
        int storCount = 0;
        int rntoCount = 0;
        int deleCount = 0;

        var (listener, port, loop, srvCts) = StartMinimalLoopbackFtpServer(
            srvDir,
            onCmd: (cmd, arg) =>
            {
                if (arg.Contains("_ftpdx_cap_", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                if (cmd == "STOR")
                {
                    Interlocked.Increment(ref storCount);
                }
                else if (cmd == "RNTO")
                {
                    Interlocked.Increment(ref rntoCount);
                    if (arg.Contains(".ftpdxold", StringComparison.OrdinalIgnoreCase))
                    {
                        Volatile.Write(ref phase, 1);
                    }
                    else if (Volatile.Read(ref phase) == 2 &&
                             arg.Trim().EndsWith("o1_e2e.txt", StringComparison.Ordinal))
                    {
                        Volatile.Write(ref phase, 3);
                    }
                }
                else if (cmd == "DELE")
                {
                    Interlocked.Increment(ref deleCount);
                }
            },
            customReply: (cmd, relPath) =>
            {
                // Emulate a no-overwrite-RNTO FTP server so ProbeDirectOverwriteRenameCapabilityOnceAsync
                // confirms ConfirmedUnsupported and production UploadPathsAsync executes two-stage staging (MAIN -> .ftpdxold)!
                if (cmd == "RNTO")
                {
                    string localDst = Path.Combine(srvDir, relPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(localDst))
                    {
                        return "550 File already exists";
                    }
                }
                int curPhase = Volatile.Read(ref phase);
                if (curPhase == 1)
                {
                    if (cmd is "MLST" or "SIZE" && string.Equals(relPath, "/site/o1_e2e.txt", StringComparison.Ordinal))
                    {
                        Volatile.Write(ref seenPreSwapMainProbe, 1);
                        return "451 Temp unavailable pre-swap";
                    }
                    if (Volatile.Read(ref seenPreSwapMainProbe) != 0 && cmd is "MLSD" or "LIST")
                    {
                        return "451 Temp unavailable pre-swap";
                    }
                }
                else if (curPhase == 3)
                {
                    if (cmd == "MLST" && string.Equals(relPath, "/site/o1_e2e.txt", StringComparison.Ordinal))
                    {
                        if (Interlocked.Exchange(ref faultArmed, 1) == 0)
                        {
                            // Allow 1 lock call (UpsertStrict saving defer state), fail 2nd lock call (finally ReleaseClaimStrict)!
                            PlatformServices.CrossProcessLock = new CountDownTimeoutLockService(prevLock, allowBeforeTimeout: 1);
                        }
                        return $"250-Listing {relPath}\r\n type=file; {relPath}\r\n250 End";
                    }
                    if (cmd is "SIZE" or "MLSD" or "LIST")
                    {
                        return "451 Temp unavailable post-resume-rnto";
                    }
                }
                return null;
            });

        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine();
            var logs = new List<string>();
            Action<string> onLog = msg =>
            {
                lock (logs) logs.Add(msg);
                if (Volatile.Read(ref phase) == 1 &&
                    msg.Contains("[遅延再検証キュー移行", StringComparison.Ordinal))
                {
                    Volatile.Write(ref phase, 2);
                }
            };
            await engine.ConnectAsync(connInfo, onLog, srvCts.Token);
            int baselineTracked = UploadRecoveryJournal.TrackedClaimLifecycleCount;

            var uploadTask = engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(localFile, IsDirectory: false) },
                "/site",
                maxConcurrency: 1,
                new UploadOverwritePolicy(alwaysOverwrite: true),
                onLog,
                (_, _, _, _, _) => { },
                srvCts.Token);

            var finished = await Task.WhenAny(uploadTask, Task.Delay(TimeSpan.FromSeconds(25)));
            Assert.Same(uploadTask, finished);

            var res = await uploadTask;
            Assert.True(res.BlockedByJournal,
                $"Expected BlockedByJournal=true (phase={Volatile.Read(ref phase)}, stor={Volatile.Read(ref storCount)}, rnto={Volatile.Read(ref rntoCount)}, completed={res.Completed}, failed={res.Failed}, pubPending={res.PublishedPendingVerifyCount}, fatal={res.FatalAbortReason})");
            Assert.Equal(JournalLoadFailureKind.IoOrPermissionError, res.JournalFailureKind);
            Assert.Equal(0, res.Completed);
            Assert.Equal(0, res.Failed);
            Assert.Empty(res.Failures);
            Assert.Equal(1, res.PublishedPendingVerifyCount);
            Assert.Equal(0, res.PostTransmissionUncertainCount);
            Assert.Equal(0, res.HeldCount);
            Assert.Equal(1, res.CanceledCount);
            Assert.NotNull(res.CanceledItems);
            var item = Assert.Single(res.CanceledItems!);
            Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, item.FailureKind);
            Assert.Equal(SafeUploadOutcome.CommitStateUnknown, item.NonRetryableOutcome);
            Assert.NotNull(item.SourceIdentity);
            Assert.Equal(expectedSha, item.SourceIdentity!.Sha256);
            Assert.Equal(UploadSourceProofState.FullHashProven, item.SourceProofState);

            // Real FTP wire checks: 1 STOR (zero redundant re-upload!), 2 RNTO (MAIN->OLD, TEMP->MAIN), 0 DELE, exact published content!
            Assert.Equal(1, Volatile.Read(ref storCount));
            Assert.Equal(2, Volatile.Read(ref rntoCount));
            Assert.Equal(0, Volatile.Read(ref deleCount));
            Assert.Equal(newPayload, File.ReadAllText(Path.Combine(srvDir, "site", "o1_e2e.txt"), Encoding.UTF8));

            // Restore lock -> pending claim repair & deferred batch finalization resolve cleanly with zero lifecycle leak
            PlatformServices.CrossProcessLock = prevLock;
            using (UploadRecoveryJournal.BeginBatchScope()) { }
            Assert.True(UploadRecoveryJournal.PreflightCheckAndMigrateStrict().IsHealthy);
            Assert.Equal(0, UploadRecoveryJournal.PendingClaimReleaseRepairCount);
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);

            await engine.DisconnectAsync();
        }
        finally
        {
            PlatformServices.CrossProcessLock = prevLock;
            srvCts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.7.40 J1 (Fix Instructions §4 #1): Delayed old Release catch resumes
    // AFTER a newer same-session claim was BOTH acquired AND fully completed/
    // released! InFlightReleaseCount MUST keep LatestIssuedToken alive until
    // old catch finishes, preventing pending revival and retiring cleanly at end.
    // =========================================================================
    [Fact]
    public async Task V2740_J1_DelayedOldCatchAfterNewClaimCompleted_NeverRevivesPending_AndRetiresCleanly()
    {
        using var scope = new JournalScope();
        var prevLock = PlatformServices.CrossProcessLock;
        const string sameSession = "sess-j1-completed-before-old-catch";
        int baselineTracked = UploadRecoveryJournal.TrackedClaimLifecycleCount;
        int baselineActive = UploadRecoveryJournal.ActiveInProcessClaimCount;

        try
        {
            var entryA = new UploadJournalEntry
            {
                Id = "j1-v2740-catch-after-complete",
                ResourceKey = Resource,
                SiteKey = $"{Resource}|0",
                Host = "journal.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/j1_v2740_c1.txt",
                State = UploadJournalState.Swapped,
                ExpectedNewSize = 10
            };
            UploadRecoveryJournal.RegisterNewStrict(entryA, out long initTok);
            UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, initTok);
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryA.Id));

            // Gen 1 claim
            Assert.True(UploadRecoveryJournal.TryClaimForRecoveryStrict(entryA.Id, sameSession, false, out _, out long tok1));

            var oldEnteredCatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowOldCatchResume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            UploadRecoveryJournal.OnBeforeReleaseCatchRecordPendingForTest = () =>
            {
                UploadRecoveryJournal.OnBeforeReleaseCatchRecordPendingForTest = null;
                oldEnteredCatch.TrySetResult();
                allowOldCatchResume.Task.GetAwaiter().GetResult();
            };

            PlatformServices.CrossProcessLock = new AlwaysTimeoutLockService();
            var oldReleaseTask = Task.Run(() =>
            {
                Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, tok1));
            });

            await Task.WhenAny(oldEnteredCatch.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.True(oldEnteredCatch.Task.IsCompleted);

            // Lock recovers -> Gen 2 re-claims AND COMPLETES/RELEASES BEFORE old catch resumes!
            PlatformServices.CrossProcessLock = prevLock;
            UploadRecoveryJournal.UnmarkActiveInProcess(entryA.Id, tok1);
            Assert.True(UploadRecoveryJournal.TryClaimForRecoveryStrict(entryA.Id, sameSession, false, out _, out long tok2));
            Assert.True(tok2 > tok1);
            UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, tok2);

            // While old Release(tok1) is still paused in catch, InFlightReleaseCount > 0 keeps state alive (preserving LatestIssuedToken == tok2)!
            Assert.False(UploadRecoveryJournal.IsEntryActiveInProcessForTest(entryA.Id));
            Assert.True(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryA.Id));
            Assert.Equal(0, UploadRecoveryJournal.PendingClaimReleaseRepairCount);

            // Resume old catch & finally -> MUST see LatestIssuedToken (tok2) > tok1, NOT revive pending, and IMMEDIATELY retire!
            allowOldCatchResume.TrySetResult();
            await oldReleaseTask;

            Assert.Equal(0, UploadRecoveryJournal.PendingClaimReleaseRepairCount);
            Assert.Equal(baselineActive, UploadRecoveryJournal.ActiveInProcessClaimCount);
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryA.Id));
        }
        finally
        {
            UploadRecoveryJournal.OnBeforeReleaseCatchRecordPendingForTest = null;
            PlatformServices.CrossProcessLock = prevLock;
        }
    }

    // =========================================================================
    // v2.7.40 J1 (Fix Instructions §4 #2): Repair snapshot taken for token T1
    // interleaved with a newer pending repair token T2 recorded before commit
    // MUST NEVER delete the newer pending token T2!
    // =========================================================================
    [Fact]
    public void V2740_J1_RepairSnapshotInterleavedWithNewerPendingToken_NeverRemovesNewerPending()
    {
        using var scope = new JournalScope();
        var prevLock = PlatformServices.CrossProcessLock;
        int baselineTracked = UploadRecoveryJournal.TrackedClaimLifecycleCount;
        try
        {
            var entryA = new UploadJournalEntry
            {
                Id = "j1-v2740-snap-race",
                ResourceKey = Resource,
                SiteKey = $"{Resource}|0",
                Host = "journal.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/j1_v2740_snap.txt",
                State = UploadJournalState.OldCleanupPending,
                ExpectedNewSize = 10
            };
            UploadRecoveryJournal.RegisterNewStrict(entryA, out long tok1);

            // Fail release for tok1 -> pending token = tok1
            PlatformServices.CrossProcessLock = new AlwaysTimeoutLockService();
            Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id, tok1));
            Assert.Equal(1, UploadRecoveryJournal.PendingClaimReleaseRepairCount);
            PlatformServices.CrossProcessLock = prevLock;

            // Interleave right AFTER RepairPendingClaimReleasesUnlocked took snapshot (entryA, tok1) and
            // right BEFORE SaveDocumentStrictUnlocked completes & CommitPendingRepairRemovals runs:
            // issue a newer generation token tok2 and record a pending repair for tok2!
            bool interleavedOnce = false;
            UploadRecoveryJournal.OnBeforeSaveDocumentForTest = () =>
            {
                if (interleavedOnce) return;
                interleavedOnce = true;
                UploadRecoveryJournal.MarkActiveInProcess(entryA.Id); // issues tok2 > tok1
                var savedLock = PlatformServices.CrossProcessLock;
                try
                {
                    PlatformServices.CrossProcessLock = new AlwaysTimeoutLockService();
                    Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.ReleaseClaimStrict(entryA.Id));
                }
                finally
                {
                    PlatformServices.CrossProcessLock = savedLock;
                }
            };

            int repaired = UploadRecoveryJournal.RepairPendingClaimReleasesStrict();
            UploadRecoveryJournal.OnBeforeSaveDocumentForTest = null;

            Assert.Equal(1, repaired);
            Assert.True(interleavedOnce);
            // Stale snapshot (tok1) MUST NOT have deleted the newer pending repair token (tok2)!
            Assert.Equal(1, UploadRecoveryJournal.PendingClaimReleaseRepairCount);
            Assert.True(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryA.Id));

            // Subsequent repair cleanly resolves tok2 and retires entryA!
            UploadRecoveryJournal.RepairPendingClaimReleasesStrict();
            Assert.Equal(0, UploadRecoveryJournal.PendingClaimReleaseRepairCount);
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryA.Id));
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);
        }
        finally
        {
            UploadRecoveryJournal.OnBeforeSaveDocumentForTest = null;
            PlatformServices.CrossProcessLock = prevLock;
        }
    }

    private sealed class TwoProcessClaimChildSpec
    {
        public string SharedJournalDir { get; set; } = "";
        public string EntryId { get; set; } = "";
        public string SessionId { get; set; } = "";
        public string ClaimedFile { get; set; } = "";
        public string ReleaseGateFile { get; set; } = "";
        public string ReleasedFile { get; set; } = "";
    }

    private static string ResolveDotnetExecutableForClaimChildTest()
    {
        string? hostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(hostPath) && File.Exists(hostPath)) return hostPath;

        string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            string cand = Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(cand)) return cand;
        }

        string? curProc = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(curProc) &&
            Path.GetFileNameWithoutExtension(curProc).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(curProc))
        {
            return curProc;
        }

        return OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
    }

    // =========================================================================
    // v2.7.40 R2 (Fix Instructions §4 #3): Independent OS child worker for true
    // 2-process claim exclusion verification.
    // =========================================================================
    [Fact]
    public async Task V2740_R2_ClaimExclusion_ChildProcessWorker_ExecutesWhenConfigured()
    {
        string? specPath = Environment.GetEnvironmentVariable("FTPDX_V2740_CLAIM_CHILD_SPEC");
        if (string.IsNullOrWhiteSpace(specPath))
        {
            // Direct invocation sanity check (not spawned as child)
            Assert.True(Environment.ProcessId > 0);
            return;
        }

        var spec = JsonSerializer.Deserialize<TwoProcessClaimChildSpec>(File.ReadAllText(specPath, Encoding.UTF8))!;
        string? prevDir = UploadRecoveryJournal.JournalDirectoryOverride;
        try
        {
            UploadRecoveryJournal.JournalDirectoryOverride = spec.SharedJournalDir;
            bool ok = UploadRecoveryJournal.TryClaimForRecoveryStrict(spec.EntryId, spec.SessionId, false, out var claimed, out long tok);
            Assert.True(ok, "Child process failed to claim dead journal entry.");
            Assert.NotNull(claimed);

            File.WriteAllText(spec.ClaimedFile, Environment.ProcessId.ToString(CultureInfo.InvariantCulture), new UTF8Encoding(false));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!File.Exists(spec.ReleaseGateFile) && sw.Elapsed < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(25);
            }
            Assert.True(File.Exists(spec.ReleaseGateFile), "Child timed out waiting for parent release gate.");

            UploadRecoveryJournal.ReleaseClaimStrict(spec.EntryId, tok);
            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(spec.EntryId));
            File.WriteAllText(spec.ReleasedFile, Environment.ProcessId.ToString(CultureInfo.InvariantCulture), new UTF8Encoding(false));
        }
        finally
        {
            UploadRecoveryJournal.JournalDirectoryOverride = prevDir;
        }
    }

    // =========================================================================
    // v2.7.40 R2 (Fix Instructions §4 #3): True 2-OS-process claim exclusion!
    // Spawns a genuinely independent OS process (verified distinct PID) that
    // claims an entry; parent verifies Live liveness & claim rejection while
    // child holds ownership, then verifies parent claims cleanly after release.
    // =========================================================================
    [Fact]
    public async Task V2740_R2_TwoIndependentOsProcesses_ClaimExclusion_BlocksSecondPidUntilLegitimateRelease()
    {
        using var scope = new JournalScope();
        int baselineTracked = UploadRecoveryJournal.TrackedClaimLifecycleCount;
        const string entryId = "v2740-xproc-claim-entry";

        var seed = new UploadJournalEntry
        {
            Id = entryId,
            ResourceKey = Resource,
            SiteKey = $"{Resource}|0",
            Host = "journal.test",
            Port = 21,
            User = "user",
            RemotePath = "/site/xproc_claim.txt",
            State = UploadJournalState.Swapped,
            ExpectedNewSize = 32
        };
        UploadRecoveryJournal.RegisterNewStrict(seed, out long initTok);
        UploadRecoveryJournal.ReleaseClaimStrict(seed.Id, initTok);
        Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryId));

        string specPath = Path.Combine(scope.DirectoryPath, "claim_child_spec.json");
        string claimedFile = Path.Combine(scope.DirectoryPath, "child.claimed");
        string releaseGateFile = Path.Combine(scope.DirectoryPath, "parent.release_gate");
        string releasedFile = Path.Combine(scope.DirectoryPath, "child.released");
        string childResDir = Path.Combine(scope.DirectoryPath, "vstest_claim_child");
        Directory.CreateDirectory(childResDir);

        File.WriteAllText(specPath, JsonSerializer.Serialize(new TwoProcessClaimChildSpec
        {
            SharedJournalDir = scope.DirectoryPath,
            EntryId = entryId,
            SessionId = "child-sess-v2740",
            ClaimedFile = claimedFile,
            ReleaseGateFile = releaseGateFile,
            ReleasedFile = releasedFile
        }), new UTF8Encoding(false));

        string dotnetExe = ResolveDotnetExecutableForClaimChildTest();
        string testDll = typeof(Schema13UpgradeCompatibilityTests).Assembly.Location;
        Assert.True(File.Exists(testDll), $"Test assembly not found: {testDll}");

        var psi = new System.Diagnostics.ProcessStartInfo(dotnetExe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("vstest");
        psi.ArgumentList.Add(testDll);
        psi.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName~V2740_R2_ClaimExclusion_ChildProcessWorker_ExecutesWhenConfigured");
        psi.ArgumentList.Add("--logger:console;verbosity=minimal");
        psi.ArgumentList.Add($"--ResultsDirectory:{childResDir}");
        psi.Environment["FTPDX_V2740_CLAIM_CHILD_SPEC"] = specPath;

        using var child = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("Failed to start child vstest process.");
        var outTask = child.StandardOutput.ReadToEndAsync();
        var errTask = child.StandardError.ReadToEndAsync();
        try
        {
            var waitClaim = System.Diagnostics.Stopwatch.StartNew();
            while (!File.Exists(claimedFile) && waitClaim.Elapsed < TimeSpan.FromSeconds(45))
            {
                if (child.HasExited) break;
                await Task.Delay(30);
            }
            Assert.True(File.Exists(claimedFile), $"Child did not claim entry in time. HasExited={child.HasExited}");

            int childPid = int.Parse(File.ReadAllText(claimedFile, Encoding.UTF8).Trim(), CultureInfo.InvariantCulture);
            Assert.NotEqual(Environment.ProcessId, childPid);

            // While independent child OS process holds the claim, parent MUST see Live owner & be REJECTED!
            var diskEntry = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(Resource));
            Assert.Equal(childPid, diskEntry.OwnerProcessId);
            Assert.Equal(OwnerLivenessState.Live, UploadRecoveryJournal.GetOwnerLiveness(diskEntry));
            Assert.False(UploadRecoveryJournal.TryClaimForRecoveryStrict(entryId, "parent-sess-v2740", false, out _, out _));

            // Allow child to legitimately release and exit
            File.WriteAllText(releaseGateFile, "RELEASE", new UTF8Encoding(false));
            bool exited = child.WaitForExit(60_000);
            string stdout = await outTask;
            string stderr = await errTask;
            Assert.True(exited, $"Child process timed out on exit. stdout={stdout}\nstderr={stderr}");
            Assert.True(child.ExitCode == 0, $"Child process failed (exit={child.ExitCode}). stdout={stdout}\nstderr={stderr}");
            Assert.True(File.Exists(releasedFile));

            // After child legitimately released, parent MUST claim & release cleanly with zero lifecycle leak!
            Assert.True(UploadRecoveryJournal.TryClaimForRecoveryStrict(entryId, "parent-sess-v2740", false, out var parentClaimed, out long parentTok));
            Assert.NotNull(parentClaimed);
            Assert.Equal(Environment.ProcessId, parentClaimed!.OwnerProcessId);
            UploadRecoveryJournal.ReleaseClaimStrict(entryId, parentTok);

            Assert.False(UploadRecoveryJournal.IsEntryTrackedInClaimLifecycleForTest(entryId));
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);
        }
        finally
        {
            if (!File.Exists(releaseGateFile))
            {
                try { File.WriteAllText(releaseGateFile, "ABORT", new UTF8Encoding(false)); } catch { }
            }
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); } catch { }
            }
        }
    }

    // =========================================================================
    // v2.7.40 F4 (Fix Instructions §4 #4): Concurrent multi-thread Begin/End
    // batch scopes with REAL journal/ownership data & WAL + End lock timeout
    // failure + recovery on subsequent Begin/End!
    // =========================================================================
    [Fact]
    public async Task V2740_F4_ConcurrentMultiThreadBatchScopes_WithRealDataWalAndEndFailure_RecoversCleanly()
    {
        using var scope = new JournalScope();
        string dlMapDir = Path.Combine(scope.DirectoryPath, "dl_map_conc_f4");
        string dlRoot = Path.Combine(scope.DirectoryPath, "dl_root_conc_f4");
        Directory.CreateDirectory(dlMapDir);
        Directory.CreateDirectory(dlRoot);

        string? prevMap = DownloadPathOwnershipMap.MapDirectoryOverride;
        var prevLock = PlatformServices.CrossProcessLock;
        int baselineTracked = UploadRecoveryJournal.TrackedClaimLifecycleCount;
        try
        {
            DownloadPathOwnershipMap.MapDirectoryOverride = dlMapDir;

            // (1) UploadRecoveryJournal: 4 concurrent threads overlapping BeginBatchScope / writes / EndBatchScope
            using (var ulStartGate = new ManualResetEventSlim(false))
            {
                var ulTasks = new List<Task>();
                for (int t = 0; t < 4; t++)
                {
                    int tid = t;
                    ulTasks.Add(Task.Run(() =>
                    {
                        ulStartGate.Wait();
                        using (UploadRecoveryJournal.BeginBatchScope())
                        {
                            for (int i = 0; i < 8; i++)
                            {
                                var e = new UploadJournalEntry
                                {
                                    Id = $"f4-conc-ul-t{tid}-i{i}",
                                    ResourceKey = Resource,
                                    SiteKey = $"{Resource}|0",
                                    Host = "journal.test",
                                    Port = 21,
                                    User = "user",
                                    RemotePath = $"/site/f4_t{tid}_i{i}.txt",
                                    State = UploadJournalState.TempUploadPending,
                                    ExpectedNewSize = 10
                                };
                                UploadRecoveryJournal.RegisterNewStrict(e, out long tok);
                                UploadRecoveryJournal.RemoveStrict(e.Id);
                                UploadRecoveryJournal.UnmarkActiveInProcess(e.Id, tok);
                            }
                        }
                    }));
                }
                ulStartGate.Set();
                await Task.WhenAll(ulTasks);
            }
            Assert.Equal(0, UploadRecoveryJournal.ActiveBatchScopeDepthForTest);
            Assert.False(UploadRecoveryJournal.HasPendingBatchFinalizationForTest);
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);

            // Inject End lock failure with real uncompacted entry -> recover on next Begin/End
            var ulHandle = UploadRecoveryJournal.BeginBatchScope();
            var keptEntry = new UploadJournalEntry
            {
                Id = "f4-conc-ul-kept",
                ResourceKey = Resource,
                SiteKey = $"{Resource}|0",
                Host = "journal.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/f4_kept.txt",
                State = UploadJournalState.TempUploadPending,
                ExpectedNewSize = 12
            };
            UploadRecoveryJournal.RegisterNewStrict(keptEntry, out long keptTok);
            UploadRecoveryJournal.UnmarkActiveInProcess(keptEntry.Id, keptTok);

            PlatformServices.CrossProcessLock = new AlwaysTimeoutLockService();
            Assert.Throws<NonRetryableTransferException>(() => ulHandle.Dispose());
            Assert.Equal(0, UploadRecoveryJournal.ActiveBatchScopeDepthForTest);
            Assert.True(UploadRecoveryJournal.HasPendingBatchFinalizationForTest);

            PlatformServices.CrossProcessLock = prevLock;
            using (UploadRecoveryJournal.BeginBatchScope()) { }
            Assert.Equal(0, UploadRecoveryJournal.ActiveBatchScopeDepthForTest);
            Assert.False(UploadRecoveryJournal.HasPendingBatchFinalizationForTest);
            Assert.Contains(UploadRecoveryJournal.LoadForResourceStrict(Resource), x => x.Id == keptEntry.Id);
            UploadRecoveryJournal.RemoveStrict(keptEntry.Id);
            Assert.Equal(baselineTracked, UploadRecoveryJournal.TrackedClaimLifecycleCount);

            // (2) DownloadPathOwnershipMap: 4 concurrent threads overlapping BeginBatchCommitScope / real file commits / Dispose
            string resKey = "ftp://127.0.0.1:21|f4conc";
            using (var dlStartGate = new ManualResetEventSlim(false))
            {
                var dlTasks = new List<Task>();
                for (int t = 0; t < 4; t++)
                {
                    int tid = t;
                    dlTasks.Add(Task.Run(() =>
                    {
                        dlStartGate.Wait();
                        using (DownloadPathOwnershipMap.BeginBatchCommitScope())
                        {
                            for (int i = 0; i < 4; i++)
                            {
                                string tmp = Path.Combine(dlRoot, $"t{tid}_i{i}.part");
                                string dst = Path.Combine(dlRoot, $"t{tid}_i{i}.txt");
                                File.WriteAllText(tmp, $"DL_CONC_{tid}_{i}", new UTF8Encoding(false));
                                DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                                    dlRoot, dst, $"/t{tid}_i{i}.txt", resKey, false,
                                    (d, ow) => File.Move(tmp, d, overwrite: ow),
                                    candidateExistedBeforeDownload: false);
                            }
                        }
                    }));
                }
                dlStartGate.Set();
                await Task.WhenAll(dlTasks);
            }
            Assert.Equal(0, DownloadPathOwnershipMap.ActiveBatchCommitScopeDepthForTest);
            Assert.False(DownloadPathOwnershipMap.HasPendingUnflushedBatchWal);
            var dlSnap = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
            Assert.Equal(16, dlSnap.Entries.Count);

            // Inject End lock timeout on DL scope with a real file commit -> recover on next Begin/End!
            var dlHandle = DownloadPathOwnershipMap.BeginBatchCommitScope();
            string tmpLast = Path.Combine(dlRoot, "last_f4.part");
            string dstLast = Path.Combine(dlRoot, "last_f4.txt");
            File.WriteAllText(tmpLast, "DL_CONC_LAST", new UTF8Encoding(false));
            DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                dlRoot, dstLast, "/last_f4.txt", resKey, false,
                (d, ow) => File.Move(tmpLast, d, overwrite: ow),
                candidateExistedBeforeDownload: false);

            PlatformServices.CrossProcessLock = new AlwaysTimeoutLockService();
            Assert.Throws<TimeoutException>(() => dlHandle.Dispose());
            Assert.Equal(0, DownloadPathOwnershipMap.ActiveBatchCommitScopeDepthForTest);
            Assert.True(DownloadPathOwnershipMap.HasPendingUnflushedBatchWal);

            PlatformServices.CrossProcessLock = prevLock;
            using (DownloadPathOwnershipMap.BeginBatchCommitScope()) { }
            Assert.Equal(0, DownloadPathOwnershipMap.ActiveBatchCommitScopeDepthForTest);
            Assert.False(DownloadPathOwnershipMap.HasPendingUnflushedBatchWal);
            var dlSnapFinal = DownloadPathOwnershipMap.LoadSnapshotIndexStrict();
            Assert.Equal(17, dlSnapFinal.Entries.Count);
        }
        finally
        {
            PlatformServices.CrossProcessLock = prevLock;
            DownloadPathOwnershipMap.MapDirectoryOverride = prevMap;
        }
    }

    private static (TcpListener Listener, int Port, Task Loop, CancellationTokenSource Cts) StartMinimalLoopbackFtpServer(
        string serverRoot,
        Action<string, string>? onCmd = null,
        Func<string, string, string?>? customReply = null,
        Action? onAccepted = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        string ResolveLocal(string rem)
        {
            string rel = (rem ?? "/").Replace('\\', '/').TrimStart('/');
            return string.IsNullOrEmpty(rel) ? serverRoot : Path.Combine(serverRoot, rel.Replace('/', Path.DirectorySeparatorChar));
        }

        var loop = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(cts.Token);
                    onAccepted?.Invoke();
                    _ = Task.Run(async () =>
                    {
                        TcpListener? dataL = null;
                        string? rnfr = null;
                        string cwd = "/";
                        string ResolveRel(string a)
                        {
                            string t = (a ?? "").Trim();
                            if (string.IsNullOrWhiteSpace(t)) return cwd;
                            return t.StartsWith("/") ? t : (cwd == "/" ? "/" + t : cwd.TrimEnd('/') + "/" + t);
                        }
                        try
                        {
                            using (tcp)
                            using (var ns = tcp.GetStream())
                            using (var reader = new StreamReader(ns, Encoding.UTF8, false, 4096, leaveOpen: true))
                            using (var writer = new StreamWriter(ns, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\r\n" })
                            {
                                await writer.WriteLineAsync("220 FTPDX Schema13 Test Server");
                                while (!cts.IsCancellationRequested)
                                {
                                    string? line = await reader.ReadLineAsync(cts.Token);
                                    if (line == null) break;
                                    int sp = line.IndexOf(' ');
                                    string cmd = (sp < 0 ? line : line[..sp]).Trim().ToUpperInvariant();
                                    string arg = sp < 0 ? "" : line[(sp + 1)..];
                                    onCmd?.Invoke(cmd, arg);
                                    if (customReply != null)
                                    {
                                        string? customLine = customReply(cmd, ResolveRel(arg));
                                        if (customLine != null)
                                        {
                                            await writer.WriteLineAsync(customLine);
                                            continue;
                                        }
                                    }
                                    switch (cmd)
                                    {
                                        case "USER": await writer.WriteLineAsync("331 Ok"); break;
                                        case "PASS": await writer.WriteLineAsync("230 Logged in"); break;
                                        case "SYST": await writer.WriteLineAsync("215 UNIX Type: L8"); break;
                                        case "FEAT":
                                            await writer.WriteLineAsync("211-Features:");
                                            await writer.WriteLineAsync(" UTF8");
                                            await writer.WriteLineAsync(" SIZE");
                                            await writer.WriteLineAsync(" MDTM");
                                            await writer.WriteLineAsync(" MLST type*;size*;modify*;");
                                            await writer.WriteLineAsync(" MLSD");
                                            await writer.WriteLineAsync("211 End");
                                            break;
                                        case "OPTS": await writer.WriteLineAsync("200 Ok"); break;
                                        case "TYPE": await writer.WriteLineAsync("200 Ok"); break;
                                        case "NOOP": await writer.WriteLineAsync("200 Ok"); break;
                                        case "PWD": await writer.WriteLineAsync($"257 \"{cwd}\""); break;
                                        case "CWD":
                                        {
                                            string target = ResolveRel(arg);
                                            if (Directory.Exists(ResolveLocal(target))) { cwd = target; await writer.WriteLineAsync("250 Ok"); }
                                            else await writer.WriteLineAsync("550 No such directory");
                                            break;
                                        }
                                        case "MKD":
                                            Directory.CreateDirectory(ResolveLocal(ResolveRel(arg)));
                                            await writer.WriteLineAsync("257 Created");
                                            break;
                                        case "EPSV":
                                            try { dataL?.Stop(); } catch { }
                                            dataL = new TcpListener(IPAddress.Loopback, 0);
                                            dataL.Start();
                                            await writer.WriteLineAsync($"229 Entering Extended Passive Mode (|||{((IPEndPoint)dataL.LocalEndpoint).Port}|)");
                                            break;
                                        case "PASV":
                                            try { dataL?.Stop(); } catch { }
                                            dataL = new TcpListener(IPAddress.Loopback, 0);
                                            dataL.Start();
                                            int dp = ((IPEndPoint)dataL.LocalEndpoint).Port;
                                            await writer.WriteLineAsync($"227 Entering Passive Mode (127,0,0,1,{dp / 256},{dp % 256})");
                                            break;
                                        case "SIZE":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            long? sz = null;
                                            try { if (File.Exists(lp)) sz = new FileInfo(lp).Length; }
                                            catch (IOException) { }
                                            catch (UnauthorizedAccessException) { }
                                            if (sz.HasValue) await writer.WriteLineAsync($"213 {sz.Value}");
                                            else await writer.WriteLineAsync("550 No such file");
                                            break;
                                        }
                                        case "MDTM":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            DateTime? mt = null;
                                            try { if (File.Exists(lp)) mt = File.GetLastWriteTimeUtc(lp); }
                                            catch (IOException) { }
                                            catch (UnauthorizedAccessException) { }
                                            if (mt.HasValue) await writer.WriteLineAsync($"213 {mt.Value:yyyyMMddHHmmss}");
                                            else await writer.WriteLineAsync("550 No such file");
                                            break;
                                        }
                                        case "MLST":
                                        {
                                            string p = ResolveRel(arg);
                                            string lp = ResolveLocal(p);
                                            long? fSz = null;
                                            DateTime fMod = DateTime.UtcNow;
                                            try
                                            {
                                                if (File.Exists(lp))
                                                {
                                                    var fi = new FileInfo(lp);
                                                    fSz = fi.Length;
                                                    fMod = fi.LastWriteTimeUtc;
                                                }
                                            }
                                            catch (IOException) { fSz = null; }
                                            catch (UnauthorizedAccessException) { fSz = null; }

                                            if (fSz.HasValue)
                                            {
                                                await writer.WriteLineAsync($"250-Listing {p}");
                                                await writer.WriteLineAsync($" type=file;size={fSz.Value};modify={fMod:yyyyMMddHHmmss}; {p}");
                                                await writer.WriteLineAsync("250 End");
                                            }
                                            else if (Directory.Exists(lp))
                                            {
                                                DateTime dMod = DateTime.UtcNow;
                                                try { dMod = Directory.GetLastWriteTimeUtc(lp); } catch { }
                                                await writer.WriteLineAsync($"250-Listing {p}");
                                                await writer.WriteLineAsync($" type=dir;modify={dMod:yyyyMMddHHmmss}; {p}");
                                                await writer.WriteLineAsync("250 End");
                                            }
                                            else
                                            {
                                                await writer.WriteLineAsync("550 No such file or directory");
                                            }
                                            break;
                                        }
                                        case "MLSD":
                                        case "LIST":
                                        {
                                            string rawTarget = arg.Trim();
                                            while (rawTarget.StartsWith("-", StringComparison.Ordinal))
                                            {
                                                int nsp = rawTarget.IndexOf(' ');
                                                rawTarget = nsp > 0 ? rawTarget[(nsp + 1)..].TrimStart() : "";
                                            }
                                            string lp = ResolveLocal(ResolveRel(rawTarget));
                                            if (!Directory.Exists(lp) && !File.Exists(lp))
                                            {
                                                await writer.WriteLineAsync("550 Not found");
                                                break;
                                            }
                                            await writer.WriteLineAsync("150 Ok");
                                            try
                                            {
                                                using (var dCli = await dataL!.AcceptTcpClientAsync(cts.Token))
                                                using (var dNs = dCli.GetStream())
                                                using (var dw = new StreamWriter(dNs, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\r\n" })
                                                {
                                                    if (Directory.Exists(lp))
                                                    {
                                                        foreach (string d in Directory.GetDirectories(lp))
                                                        {
                                                            try
                                                            {
                                                                var di = new DirectoryInfo(d);
                                                                if (cmd == "MLSD") await dw.WriteLineAsync($"type=dir;modify={di.LastWriteTimeUtc:yyyyMMddHHmmss}; {di.Name}");
                                                                else await dw.WriteLineAsync($"drwxr-xr-x 1 user group 0 Dec 28 00:00 {di.Name}");
                                                            }
                                                            catch (IOException) { }
                                                            catch (UnauthorizedAccessException) { }
                                                        }
                                                        foreach (string f in Directory.GetFiles(lp))
                                                        {
                                                            try
                                                            {
                                                                var fi = new FileInfo(f);
                                                                long len = fi.Length;
                                                                DateTime mod = fi.LastWriteTimeUtc;
                                                                if (cmd == "MLSD") await dw.WriteLineAsync($"type=file;size={len};modify={mod:yyyyMMddHHmmss}; {fi.Name}");
                                                                else await dw.WriteLineAsync($"-rw-r--r-- 1 user group {len} Dec 28 00:00 {fi.Name}");
                                                            }
                                                            catch (IOException) { }
                                                            catch (UnauthorizedAccessException) { }
                                                        }
                                                    }
                                                }
                                            }
                                            finally { try { dataL?.Stop(); dataL = null; } catch { } }
                                            await writer.WriteLineAsync("226 Ok");
                                            break;
                                        }
                                        case "RETR":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            if (!File.Exists(lp)) { await writer.WriteLineAsync("550 Not found"); break; }
                                            await writer.WriteLineAsync("150 Ok");
                                            bool retrOk = true;
                                            try
                                            {
                                                using (var dCli = await dataL!.AcceptTcpClientAsync(cts.Token))
                                                using (var dNs = dCli.GetStream())
                                                using (var fs = new FileStream(lp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                                                {
                                                    await fs.CopyToAsync(dNs, cts.Token);
                                                }
                                            }
                                            catch (IOException) { retrOk = false; }
                                            finally { try { dataL?.Stop(); dataL = null; } catch { } }
                                            await writer.WriteLineAsync(retrOk ? "226 Complete" : "451 Read failed");
                                            break;
                                        }
                                        case "STOR":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            Directory.CreateDirectory(Path.GetDirectoryName(lp)!);
                                            await writer.WriteLineAsync("150 Ok");
                                            try
                                            {
                                                using (var dCli = await dataL!.AcceptTcpClientAsync(cts.Token))
                                                using (var dNs = dCli.GetStream())
                                                using (var fs = new FileStream(lp, FileMode.Create, FileAccess.Write, FileShare.None))
                                                {
                                                    await dNs.CopyToAsync(fs, cts.Token);
                                                }
                                            }
                                            finally { try { dataL?.Stop(); dataL = null; } catch { } }
                                            await writer.WriteLineAsync("226 Complete");
                                            break;
                                        }
                                        case "RNFR": rnfr = ResolveRel(arg); await writer.WriteLineAsync("350 Ready"); break;
                                        case "RNTO":
                                        {
                                            string dst = ResolveLocal(ResolveRel(arg));
                                            if (rnfr != null && File.Exists(ResolveLocal(rnfr)))
                                            {
                                                try
                                                {
                                                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                                                    File.Move(ResolveLocal(rnfr), dst, overwrite: true);
                                                    await writer.WriteLineAsync("250 Renamed");
                                                }
                                                catch (IOException ex)
                                                {
                                                    await writer.WriteLineAsync($"550 Rename failed: {ex.Message}");
                                                }
                                            }
                                            else await writer.WriteLineAsync("550 Failed");
                                            rnfr = null;
                                            break;
                                        }
                                        case "DELE":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            try
                                            {
                                                if (File.Exists(lp)) { File.Delete(lp); await writer.WriteLineAsync("250 Deleted"); }
                                                else await writer.WriteLineAsync("550 Not found");
                                            }
                                            catch (IOException ex)
                                            {
                                                await writer.WriteLineAsync($"550 Delete failed: {ex.Message}");
                                            }
                                            break;
                                        }
                                        case "QUIT": await writer.WriteLineAsync("221 Bye"); return;
                                        default: await writer.WriteLineAsync("502 Not implemented"); break;
                                    }
                                }
                            }
                        }
                        catch { }
                        finally { try { dataL?.Stop(); } catch { } }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);
        return (listener, port, loop, cts);
    }

    private sealed class LegacySchema13Entry277
    {
        public string Id { get; set; } = "";
        public string ResourceKey { get; set; } = "";
        public string SiteKey { get; set; } = "";
        public string Host { get; set; } = "";
        public int Port { get; set; }
        public string User { get; set; } = "";
        public string RemotePath { get; set; } = "";
        public string SecondaryRemotePath { get; set; } = "";
        public bool RemotePathIsDirectory { get; set; }
        public string TempRemotePath { get; set; } = "";
        public string OldRemotePath { get; set; } = "";
        public string StagedCurrentMainRemotePath { get; set; } = "";
        public List<string> StagedCurrentMainHistory { get; set; } = new();
        public long OriginalSize { get; set; } = -1;
        public long ExpectedNewSize { get; set; } = -1;
        public UploadJournalState State { get; set; }
        public string OwnerInstanceId { get; set; } = "";
        public int OwnerProcessId { get; set; }
        public long OwnerProcessStartUtcTicks { get; set; }
        public string OwnerSessionId { get; set; } = "";
        public string UpdatedAtUtc { get; set; } = "";
        public string Note { get; set; } = "";
        public LocalBackupRequirement LocalBackupRequirement { get; set; } = LocalBackupRequirement.NotRequired;
        public string LocalBackupPath { get; set; } = "";
        public string LocalBackupSha256 { get; set; } = "";
        public long LocalBackupSize { get; set; } = -1;
        public string LocalBackupSnapshotDir { get; set; } = "";
        public string LocalBackupManifestPath { get; set; } = "";
        public UnknownCauseKind LastUnknownCause { get; set; } = UnknownCauseKind.None;
        public int ReverifyAttemptCount { get; set; }
        public string NextReverifyAfterUtc { get; set; } = "";
        public AutoRecoveryMode LastRecoveryMode { get; set; } = AutoRecoveryMode.Standard;
        public bool UserCanceled { get; set; }
        public ManualReviewReasonCode ManualReviewReasonCode { get; set; } = ManualReviewReasonCode.None;
        public bool PendingStrictApproval { get; set; }
        public string PendingStrictApprovalOperation { get; set; } = "";
        public UploadJournalState? PriorStateBeforeManualReview { get; set; }
        public string LastVerifiedServerSummary { get; set; } = "";
        public string ManualReviewBlockingReason { get; set; } = "";
        public PreservationTransactionPhase PreservationPhase { get; set; } = PreservationTransactionPhase.None;
        public string PreservationDirectory { get; set; } = "";
        public string PreservationManifestPath { get; set; } = "";
        public string PreservationManifestSha256 { get; set; } = "";
        public string LinkedPriorPreservationManifestPath { get; set; } = "";
        public string ExpectedNewSha256 { get; set; } = "";
        public string PriorPreservedEntryId { get; set; } = "";
        public List<string> RetainedServerAuxiliaryPaths { get; set; } = new();

        [JsonIgnore]
        public bool LocalBackupRequired
        {
            get => LocalBackupRequirement == LocalBackupRequirement.Required;
            set => LocalBackupRequirement = value ? LocalBackupRequirement.Required : LocalBackupRequirement.NotRequired;
        }
    }

    private sealed class Schema13Entry278To2719
    {
        public string Id { get; set; } = "";
        public string ResourceKey { get; set; } = "";
        public string SiteKey { get; set; } = "";
        public string Host { get; set; } = "";
        public int Port { get; set; }
        public string User { get; set; } = "";
        public string RemotePath { get; set; } = "";
        public string SecondaryRemotePath { get; set; } = "";
        public bool RemotePathIsDirectory { get; set; }
        public string TempRemotePath { get; set; } = "";
        public string OldRemotePath { get; set; } = "";
        public string StagedCurrentMainRemotePath { get; set; } = "";
        public List<string> StagedCurrentMainHistory { get; set; } = new();
        public long OriginalSize { get; set; } = -1;
        public long ExpectedNewSize { get; set; } = -1;
        public UploadJournalState State { get; set; }
        public string OwnerInstanceId { get; set; } = "";
        public int OwnerProcessId { get; set; }
        public long OwnerProcessStartUtcTicks { get; set; }
        public string OwnerSessionId { get; set; } = "";
        public string OriginJobId { get; set; } = "";
        public string UpdatedAtUtc { get; set; } = "";
        public string Note { get; set; } = "";
        public LocalBackupRequirement LocalBackupRequirement { get; set; } = LocalBackupRequirement.NotRequired;
        public string LocalBackupPath { get; set; } = "";
        public string LocalBackupSha256 { get; set; } = "";
        public long LocalBackupSize { get; set; } = -1;
        public string LocalBackupSnapshotDir { get; set; } = "";
        public string LocalBackupManifestPath { get; set; } = "";
        public UnknownCauseKind LastUnknownCause { get; set; } = UnknownCauseKind.None;
        public int ReverifyAttemptCount { get; set; }
        public string NextReverifyAfterUtc { get; set; } = "";
        public AutoRecoveryMode LastRecoveryMode { get; set; } = AutoRecoveryMode.Standard;
        public bool UserCanceled { get; set; }
        public ManualReviewReasonCode ManualReviewReasonCode { get; set; } = ManualReviewReasonCode.None;
        public bool PendingStrictApproval { get; set; }
        public string PendingStrictApprovalOperation { get; set; } = "";
        public UploadJournalState? PriorStateBeforeManualReview { get; set; }
        public string LastVerifiedServerSummary { get; set; } = "";
        public string ManualReviewBlockingReason { get; set; } = "";
        public PreservationTransactionPhase PreservationPhase { get; set; } = PreservationTransactionPhase.None;
        public string PreservationDirectory { get; set; } = "";
        public string PreservationManifestPath { get; set; } = "";
        public string PreservationManifestSha256 { get; set; } = "";
        public string LinkedPriorPreservationManifestPath { get; set; } = "";
        public string ExpectedNewSha256 { get; set; } = "";
        public string PriorPreservedEntryId { get; set; } = "";
        public List<string> RetainedServerAuxiliaryPaths { get; set; } = new();

        [JsonIgnore]
        public bool LocalBackupRequired
        {
            get => LocalBackupRequirement == LocalBackupRequirement.Required;
            set => LocalBackupRequirement = value ? LocalBackupRequirement.Required : LocalBackupRequirement.NotRequired;
        }
    }
}
