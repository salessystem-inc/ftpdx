using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FTPDX.Core.Tests;

[Collection("FtpdxSequentialTests")]
public sealed class AutoRecovery2Tests
{
    private static readonly JsonSerializerOptions JournalTestJsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions WalTestJsonOpts = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private static string CreateIsolatedJournalDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ftpdx_ar2_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static IDisposable UseIsolatedJournal(out string dir)
    {
        dir = CreateIsolatedJournalDir();
        string capturedDir = dir;
        string? prev = UploadRecoveryJournal.JournalDirectoryOverride;
        UploadRecoveryJournal.JournalDirectoryOverride = capturedDir;
        return new ScopeAction(() =>
        {
            UploadRecoveryJournal.JournalDirectoryOverride = prev;
            try { if (Directory.Exists(capturedDir)) Directory.Delete(capturedDir, true); } catch { }
        });
    }

    private sealed class ScopeAction : IDisposable
    {
        private readonly Action _act;
        public ScopeAction(Action act) => _act = act;
        public void Dispose() => _act();
    }

    private static string Sha256Hex(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    [Fact]
    public void UnknownCauseClassifier_CoversAll16DistinctCauses()
    {
        Assert.Equal(UnknownCauseKind.ConnectionReset, AutoRecovery2Classifier.ClassifyUnknownCause(new IOException("Connection reset by peer")));
        Assert.Equal(UnknownCauseKind.ReadWriteTimeout, AutoRecovery2Classifier.ClassifyUnknownCause(new TimeoutException("Read timed out")));
        Assert.Equal(UnknownCauseKind.ControlChannelDesync, AutoRecovery2Classifier.ClassifyUnknownCause(new IOException("Control connection out of sync")));
        Assert.Equal(UnknownCauseKind.ServerThrottle421, AutoRecovery2Classifier.ClassifyUnknownCause(new IOException("421 Too many connections from this IP")));
        Assert.Equal(UnknownCauseKind.RateLimit429Or503, AutoRecovery2Classifier.ClassifyUnknownCause(new IOException("HTTP 429 Too Many Requests")));
        Assert.Equal(UnknownCauseKind.TransientServerError4xx, AutoRecovery2Classifier.ClassifyUnknownCause(new IOException("451 Requested action aborted: local error in processing")));
        Assert.Equal(UnknownCauseKind.TlsHandshakeOrRenegotiation, AutoRecovery2Classifier.ClassifyUnknownCause(new AuthenticationException("TLS handshake failed")));
        Assert.Equal(UnknownCauseKind.SshTransportOrChannelDrop, AutoRecovery2Classifier.ClassifyUnknownCause(new IOException("SSH channel was closed unexpectedly")));
        Assert.Equal(UnknownCauseKind.ExistenceProbeInconclusive, AutoRecovery2Classifier.ClassifyUnknownCause(null, duringExistenceProbe: true));
        Assert.Equal(UnknownCauseKind.SizeVerificationUnavailable, AutoRecovery2Classifier.ClassifyUnknownCause(null, duringSizeCheck: true));
        Assert.Equal(UnknownCauseKind.CommitOutcomeUnconfirmed, AutoRecovery2Classifier.ClassifyUnknownCause(null, duringCommitVerify: true));
        Assert.Equal(UnknownCauseKind.DirectoryListingTruncatedOrDelayed, AutoRecovery2Classifier.ClassifyUnknownCause(null, duringListing: true));
        Assert.Equal(UnknownCauseKind.InternalTimeoutOrConnectionSwitch, AutoRecovery2Classifier.ClassifyUnknownCause(new OperationCanceledException(), isUserCanceled: false, isInternalCanceled: true));
        Assert.Equal(UnknownCauseKind.OwnerLivenessIndeterminate, AutoRecovery2Classifier.ClassifyUnknownCause(null, ownerLivenessUnknown: true));
        Assert.Equal(UnknownCauseKind.LocalBackupVerificationTransient, AutoRecovery2Classifier.ClassifyUnknownCause(new IOException("sharing violation"), duringLocalBackupCheck: true));
        Assert.Equal(UnknownCauseKind.OtherUnclassified, AutoRecovery2Classifier.ClassifyUnknownCause(null));
    }

    [Fact]
    public void TransferCancellationContext_SeparatesUserCancelFromInternalAndSafeRecoveryTokens()
    {
        using var userCts = new CancellationTokenSource();
        using var ctx = new TransferCancellationContext(userCts.Token, safeRecoveryTimeout: TimeSpan.FromSeconds(5));

        ctx.CancelInternal();
        Assert.False(ctx.IsUserCanceled);
        Assert.True(ctx.IsInternalCanceledOnly);
        Assert.True(ctx.EffectiveToken.IsCancellationRequested);
        Assert.False(ctx.SafeRecoveryToken.IsCancellationRequested);

        userCts.Cancel();
        Assert.True(ctx.IsUserCanceled);
        // SafeRecoveryToken remains active for bounded critical cleanup even after UserToken cancels
        Assert.False(ctx.SafeRecoveryToken.IsCancellationRequested);
    }

    [Fact]
    public async Task P1_01_SizeMatchOnlyTempPromotionIsForbidden_AndUserCanceledNewFileNeverPublishes()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "example.com|21|user";

        // 1) Even in Standard mode, size-matching TEMP without MAIN MUST NOT be promoted to MAIN
        var entry = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = resKey,
            Host = "example.com",
            Port = 21,
            User = "user",
            RemotePath = "/new_unverified.dat",
            TempRemotePath = "/.new_unverified.dat.ftpdxtmp.1",
            OriginalSize = -1,
            ExpectedNewSize = 4096,
            State = UploadJournalState.DirectSwapPending,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/.new_unverified.dat.ftpdxtmp.1"] = 4096
        };
        bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entry, BuildMockOps(fs), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
        Assert.False(resolved);
        Assert.Equal(UploadJournalState.ManualReviewRequired, entry.State);
        Assert.False(fs.ContainsKey("/new_unverified.dat"));
        Assert.True(fs.ContainsKey("/.new_unverified.dat.ftpdxtmp.1"));

        // 2) User-canceled unpublished new file TEMP is cleaned up safely, NEVER published as MAIN
        var canceledEntry = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = resKey,
            Host = "example.com",
            Port = 21,
            User = "user",
            RemotePath = "/canceled_new.dat",
            TempRemotePath = "/.canceled_new.dat.ftpdxtmp.2",
            OriginalSize = -1,
            ExpectedNewSize = 4096,
            State = UploadJournalState.TempUploaded,
            UserCanceled = true,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(canceledEntry);
        UploadRecoveryJournal.UnmarkActiveInProcess(canceledEntry.Id);
        var fs2 = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/.canceled_new.dat.ftpdxtmp.2"] = 4096
        };
        bool canceledCleaned = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            canceledEntry, BuildMockOps(fs2), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
        Assert.True(canceledCleaned);
        Assert.False(fs2.ContainsKey("/canceled_new.dat"));
        Assert.False(fs2.ContainsKey("/.canceled_new.dat.ftpdxtmp.2"));
    }

    [Fact]
    public async Task P1_02_PriorManualReviewRequiredWithUnspecifiedReasonNeverDeletesOldBySizeMatchAlone()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "example.com|21|user";

        var entry = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = resKey,
            Host = "example.com",
            Port = 21,
            User = "user",
            RemotePath = "/site/prod.js",
            OldRemotePath = "/site/.prod.js.0001.ftpdxold",
            OriginalSize = 10000,
            ExpectedNewSize = 10000,
            State = UploadJournalState.ManualReviewRequired,
            ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/site/prod.js"] = 10000,
            ["/site/.prod.js.0001.ftpdxold"] = 10000
        };
        bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entry, BuildMockOps(fs), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
            isPriorManualReviewReevaluation: true);
        Assert.False(resolved);
        Assert.True(fs.ContainsKey("/site/.prod.js.0001.ftpdxold"));
        Assert.Equal(UploadJournalState.ManualReviewRequired, entry.State);
    }

    [Fact]
    public async Task P1_04_PreRestoreThirdPartyMainAppearancePreventsOverwrite()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "example.com|21|user";

        var entry = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = resKey,
            Host = "example.com",
            Port = 21,
            User = "user",
            RemotePath = "/site/config.php",
            OldRemotePath = "/site/.config.php.0001.ftpdxold",
            OriginalSize = 512,
            ExpectedNewSize = 600,
            State = UploadJournalState.OldStagedConfirmed,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

        int mainChecks = 0;
        bool renameCalled = false;
        var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (path, isInternal, ct) =>
            {
                if (path == "/site/config.php")
                {
                    int c = Interlocked.Increment(ref mainChecks);
                    // 1st probe: NotFound; 2nd pre-rename recheck: third-party created MAIN!
                    return Task.FromResult(c == 1 ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists);
                }
                return Task.FromResult(RemoteFileExistence.Exists);
            },
            GetVerifiedRemoteSizeAsync = (path, ct) => Task.FromResult(512L),
            DeleteFileAsync = (path, ct) => Task.CompletedTask,
            RenameAsync = (src, dst, ct) => { renameCalled = true; return Task.CompletedTask; },
            EnsureRemoteFileDeletedStrictAsync = (path, desc, isInternal, ct) => Task.CompletedTask
        };

        bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entry, ops, msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
        Assert.False(resolved);
        Assert.False(renameCalled);
        Assert.Equal(UploadJournalState.ManualReviewRequired, entry.State);
        Assert.Equal(ManualReviewReasonCode.ThirdPartyConcurrentModification, entry.ManualReviewReasonCode);
    }

    [Fact]
    public void P1_03_SchemaV6WithPendingHashChainedWal_ReplaysAndMigratesLosslesslyToSchemaV7()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "host.test|21|alice";
        const long baseGen = 42L;

        // 1) Base SchemaVersion=6 journal contains e1 (will be deleted by WAL) and e2 (will be updated by WAL)
        var baseEntries = new List<UploadJournalEntryV6>
        {
            new()
            {
                Id = "v6-del-001",
                ResourceKey = resKey,
                SiteKey = "host.test|21|alice|0",
                Host = "host.test",
                Port = 21,
                User = "alice",
                RemotePath = "/old_completed.txt",
                State = UploadJournalState.TempUploaded,
                OwnerInstanceId = "old-v220",
                OwnerProcessId = 999999,
                OwnerProcessStartUtcTicks = 1,
                UpdatedAtUtc = "2026-12-17T00:00:00Z",
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            },
            new()
            {
                Id = "v6-upd-002",
                ResourceKey = resKey,
                SiteKey = "host.test|21|alice|0",
                Host = "host.test",
                Port = 21,
                User = "alice",
                RemotePath = "/app.js",
                TempRemotePath = "/.app.js.ftpdxtmp.1",
                OriginalSize = 1000,
                ExpectedNewSize = 1200,
                State = UploadJournalState.TempUploadPending,
                OwnerInstanceId = "old-v220",
                OwnerProcessId = 999999,
                OwnerProcessStartUtcTicks = 1,
                UpdatedAtUtc = "2026-12-17T00:00:00Z",
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            }
        };
        string baseJson = JsonSerializer.Serialize(new
        {
            SchemaVersion = 6,
            Generation = baseGen,
            UpdatedAtUtc = "2026-12-17T00:00:00Z",
            EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(baseEntries),
            Entries = baseEntries
        }, JournalTestJsonOpts);
        File.WriteAllText(UploadRecoveryJournal.JournalPath, baseJson, new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, baseGen.ToString(), new UTF8Encoding(false));

        // 2) Build valid SchemaVersion=6 hash-chained WAL with 3 uncompacted records:
        //    Seq 1: D v6-del-001
        //    Seq 2: U v6-upd-002 -> Swapped
        //    Seq 3: U v6-new-003 -> DirectSwapPending (only exists in WAL!)
        string prevH = Sha256Hex($"URJ-WAL-V1|{baseGen}");
        var walLines = new List<string>();

        string BuildWalLine(long seq, string op, string id, UploadJournalEntryV6? e)
        {
            string entryJson = e != null ? JsonSerializer.Serialize(e, WalTestJsonOpts) : "";
            string h = Sha256Hex($"{prevH}|{baseGen}|{seq}|{op}|{id}|{entryJson}");
            var rec = new UploadJournalWalRecordV6
            {
                G = baseGen,
                Seq = seq,
                Op = op,
                Id = id,
                Entry = e,
                PrevH = prevH,
                H = h
            };
            prevH = h;
            return JsonSerializer.Serialize(rec, WalTestJsonOpts);
        }

        walLines.Add(BuildWalLine(1, "D", "v6-del-001", null));
        var updatedE2 = new UploadJournalEntryV6
        {
            Id = "v6-upd-002",
            ResourceKey = resKey,
            SiteKey = "host.test|21|alice|0",
            Host = "host.test",
            Port = 21,
            User = "alice",
            RemotePath = "/app.js",
            OldRemotePath = "/.app.js.0002.ftpdxold",
            OriginalSize = 1000,
            ExpectedNewSize = 1200,
            State = UploadJournalState.Swapped,
            OwnerInstanceId = "old-v220",
            OwnerProcessId = 999999,
            OwnerProcessStartUtcTicks = 1,
            UpdatedAtUtc = "2026-12-17T00:01:00Z",
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        walLines.Add(BuildWalLine(2, "U", "v6-upd-002", updatedE2));
        var newE3 = new UploadJournalEntryV6
        {
            Id = "v6-new-003",
            ResourceKey = resKey,
            SiteKey = "host.test|21|alice|0",
            Host = "host.test",
            Port = 21,
            User = "alice",
            RemotePath = "/wal_only.css",
            TempRemotePath = "/.wal_only.css.ftpdxtmp.3",
            OriginalSize = 500,
            ExpectedNewSize = 700,
            State = UploadJournalState.DirectSwapPending,
            OwnerInstanceId = "old-v220",
            OwnerProcessId = 999999,
            OwnerProcessStartUtcTicks = 1,
            UpdatedAtUtc = "2026-12-17T00:02:00Z",
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        walLines.Add(BuildWalLine(3, "U", "v6-new-003", newE3));
        File.WriteAllLines(UploadRecoveryJournal.WalPath, walLines, new UTF8Encoding(false));

        // 3) Loading triggers V6 + WAL replay -> V7 lossless migration!
        var loaded = UploadRecoveryJournal.LoadForResourceStrict(resKey);
        Assert.Equal(2, loaded.Count);
        Assert.DoesNotContain(loaded, x => x.Id == "v6-del-001");
        Assert.Equal(UploadJournalState.Swapped, loaded.Single(x => x.Id == "v6-upd-002").State);
        Assert.Equal(UploadJournalState.DirectSwapPending, loaded.Single(x => x.Id == "v6-new-003").State);
        Assert.False(File.Exists(UploadRecoveryJournal.WalPath));

        using var parsed = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
        Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, parsed.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal(baseGen + 1, parsed.RootElement.GetProperty("Generation").GetInt64());
    }

    [Fact]
    public async Task P2_05_CircuitBreakerOpen_ActuallyBlocksNetworkProbe()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "example.com|21|user";
        var entry = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = resKey,
            Host = "example.com",
            Port = 21,
            User = "user",
            RemotePath = "/site/a.txt",
            TempRemotePath = "/site/.a.txt.ftpdxtmp.1",
            OriginalSize = 100,
            ExpectedNewSize = 200,
            State = UploadJournalState.TempUploadPending,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

        DateTime fixedNow = new(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);
        var cb = new RecoveryCircuitBreaker(failureThreshold: 1, baseCooldown: TimeSpan.FromSeconds(30), utcNowProvider: () => fixedNow);
        cb.RecordFailure(UnknownCauseKind.ServerThrottle421);
        Assert.Equal(RecoveryCircuitBreakerState.Open, cb.State);

        int probeCalls = 0;
        var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, isInternal, ct) => { Interlocked.Increment(ref probeCalls); return Task.FromResult(RemoteFileExistence.Exists); },
            GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(100L),
            DeleteFileAsync = (p, ct) => Task.CompletedTask,
            RenameAsync = (s, d, ct) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (p, d, isInternal, ct) => Task.CompletedTask
        };

        var opt = new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, EnableCircuitBreaker: true, MaxReverifyDelayMs: 20, ForceIgnoreReverifySchedule: true);
        bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entry, ops, msg => { }, CancellationToken.None, opt, circuitBreaker: cb);
        Assert.False(resolved);
        Assert.Equal(0, probeCalls); // Network probe MUST be suppressed while Circuit Breaker is Open!
    }

    [Fact]
    public async Task P2_06_And_P2_07_ReverifyScheduleAndStrictModeApprovalGate()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "example.com|21|user";

        // P2-06: Entry with future NextReverifyAfterUtc is skipped when ForceIgnoreReverifySchedule=false
        var scheduled = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = resKey,
            Host = "example.com",
            Port = 21,
            User = "user",
            RemotePath = "/site/sched.txt",
            TempRemotePath = "/site/.sched.txt.ftpdxtmp.1",
            OriginalSize = 100,
            ExpectedNewSize = 200,
            State = UploadJournalState.TempUploadPending,
            NextReverifyAfterUtc = DateTime.UtcNow.AddMinutes(5).ToString("O"),
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(scheduled);
        UploadRecoveryJournal.UnmarkActiveInProcess(scheduled.Id);
        int schedProbes = 0;
        var schedOps = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, i, ct) => { Interlocked.Increment(ref schedProbes); return Task.FromResult(RemoteFileExistence.Exists); },
            GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(100L),
            DeleteFileAsync = (p, ct) => Task.CompletedTask,
            RenameAsync = (s, d, ct) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => Task.CompletedTask
        };
        bool schedRes = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            scheduled, schedOps, msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, ForceIgnoreReverifySchedule: false));
        Assert.False(schedRes);
        Assert.Equal(0, schedProbes);

        // P2-07: Strict mode blocks server mutation without approval callback, and proceeds when explicitly approved
        var strictEntry = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = resKey,
            Host = "example.com",
            Port = 21,
            User = "user",
            RemotePath = "/site/strict_del.txt",
            TempRemotePath = "/site/.strict_del.txt.ftpdxtmp.1",
            OriginalSize = 100,
            ExpectedNewSize = 200,
            State = UploadJournalState.TempUploadPending,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(strictEntry);
        UploadRecoveryJournal.UnmarkActiveInProcess(strictEntry.Id);
        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/site/strict_del.txt"] = 100,
            ["/site/.strict_del.txt.ftpdxtmp.1"] = 50
        };
        bool withoutApproval = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            strictEntry, BuildMockOps(fs), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Strict, ConfirmStrictServerMutationAsync: null));
        Assert.False(withoutApproval);
        Assert.True(fs.ContainsKey("/site/.strict_del.txt.ftpdxtmp.1"));
        Assert.Equal(ManualReviewReasonCode.StrictModeApprovalRequired, strictEntry.ManualReviewReasonCode);

        bool approvalInvoked = false;
        bool withApproval = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            strictEntry, BuildMockOps(fs), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(
                Mode: AutoRecoveryMode.Strict,
                ConfirmStrictServerMutationAsync: (req, ct) => { approvalInvoked = true; return Task.FromResult(true); }));
        Assert.True(approvalInvoked);
        Assert.True(withApproval);
        Assert.False(fs.ContainsKey("/site/.strict_del.txt.ftpdxtmp.1"));
    }

    [Fact]
    public async Task RealLoopbackFtp_528FileOverwrite_MidTransferCancel_SameProcessReupload_IdenticalSha256()
    {
        // v2.3.1 End-to-End Integration Test on Real Loopback TCP FTP Server:
        // 1) Pre-populate 528 existing files on server with v1 payloads
        // 2) Start 528-file overwrite upload with Auto-Turbo + Auto-Pipeline ON
        // 3) Cancel mid-transfer (after >= 40 files complete)
        // 4) Immediately re-upload the same 528 files in the SAME process (verifying P2-02 on-demand recovery & zero false ManualReview)
        // 5) Verify ALL 528 files exist on server with exact v2 SHA-256 content match and zero leftover .ftpdxtmp/.ftpdxold!
        using var scope = UseIsolatedJournal(out string tempBase);
        const int totalFiles = 528;

        string localSrcRoot = Path.Combine(tempBase, "local_src");
        string serverRoot = Path.Combine(tempBase, "ftp_srv");
        Directory.CreateDirectory(localSrcRoot);
        Directory.CreateDirectory(serverRoot);

        var expectedSha = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < totalFiles; i++)
        {
            string sub = $"dir_{i % 8:D2}";
            string name = $"item_{i:D4}.bin";
            string rel = $"{sub}/{name}";
            string locDir = Path.Combine(localSrcRoot, sub);
            string srvDir = Path.Combine(serverRoot, sub);
            Directory.CreateDirectory(locDir);
            Directory.CreateDirectory(srvDir);

            // Existing v1 file on server (different size & content)
            byte[] oldBytes = Encoding.UTF8.GetBytes($"OLD_V1_CONTENT_{i:D4}_" + new string('X', 64 + (i % 32)));
            File.WriteAllBytes(Path.Combine(srvDir, name), oldBytes);

            // New v2 file on local PC
            byte[] newBytes = Encoding.UTF8.GetBytes($"NEW_V2_CONTENT_{i:D4}_" + new string((char)('A' + (i % 26)), 128 + (i % 64)));
            File.WriteAllBytes(Path.Combine(locDir, name), newBytes);
            expectedSha[rel] = Convert.ToHexString(SHA256.HashData(newBytes)).ToLowerInvariant();
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var srvCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        string ResolveLocal(string rem)
        {
            string norm = (rem ?? "/").Replace('\\', '/').TrimStart('/');
            return Path.Combine(serverRoot, norm.Replace('/', Path.DirectorySeparatorChar));
        }

        Task acceptLoop = Task.Run(async () =>
        {
            try
            {
                while (!srvCts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(srvCts.Token);
                    _ = Task.Run(async () =>
                    {
                        TcpListener? dataL = null;
                        string? rnfrPath = null;
                        string cwd = "/";
                        string ResolveRel(string rawArg)
                        {
                            string t = (rawArg ?? "").Trim();
                            if (string.IsNullOrEmpty(t)) return cwd;
                            if (t.StartsWith('/')) return t;
                            return cwd == "/" ? "/" + t : cwd.TrimEnd('/') + "/" + t;
                        }
                        try
                        {
                            using var clientTcp = tcp;
                            using var ns = tcp.GetStream();
                            using var reader = new StreamReader(ns, Encoding.UTF8, leaveOpen: true);
                            using var writer = new StreamWriter(ns, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
                            await writer.WriteLineAsync("220 RealLoopback528 FTP Ready");
                            while (!srvCts.IsCancellationRequested)
                            {
                                string? line = await reader.ReadLineAsync(srvCts.Token);
                                if (line == null) break;
                                int sp = line.IndexOf(' ');
                                string cmd = (sp > 0 ? line[..sp] : line).ToUpperInvariant();
                                string arg = sp > 0 ? line[(sp + 1)..] : "";
                                switch (cmd)
                                {
                                    case "USER": await writer.WriteLineAsync("331 OK"); break;
                                    case "PASS": await writer.WriteLineAsync("230 Logged in"); break;
                                    case "FEAT":
                                        await writer.WriteLineAsync("211-Features:");
                                        await writer.WriteLineAsync(" SIZE");
                                        await writer.WriteLineAsync(" MLST type*;size*;");
                                        await writer.WriteLineAsync(" UTF8");
                                        await writer.WriteLineAsync("211 End");
                                        break;
                                    case "SYST": await writer.WriteLineAsync("215 UNIX Type: L8"); break;
                                    case "PWD": await writer.WriteLineAsync($"257 \"{cwd}\""); break;
                                    case "TYPE": await writer.WriteLineAsync("200 OK"); break;
                                    case "CWD":
                                    {
                                        string td = ResolveRel(arg);
                                        if (Directory.Exists(ResolveLocal(td))) { cwd = td; await writer.WriteLineAsync("250 OK"); }
                                        else await writer.WriteLineAsync("550 No such directory");
                                        break;
                                    }
                                    case "MKD":
                                    {
                                        string td = ResolveRel(arg);
                                        Directory.CreateDirectory(ResolveLocal(td));
                                        await writer.WriteLineAsync($"257 \"{td}\" created");
                                        break;
                                    }
                                    case "EPSV":
                                        dataL?.Stop();
                                        dataL = new TcpListener(IPAddress.Loopback, 0);
                                        dataL.Start();
                                        await writer.WriteLineAsync($"229 Entering Extended Passive Mode (|||{((IPEndPoint)dataL.LocalEndpoint).Port}|)");
                                        break;
                                    case "PASV":
                                        dataL?.Stop();
                                        dataL = new TcpListener(IPAddress.Loopback, 0);
                                        dataL.Start();
                                        int dp = ((IPEndPoint)dataL.LocalEndpoint).Port;
                                        await writer.WriteLineAsync($"227 Entering Passive Mode (127,0,0,1,{dp / 256},{dp % 256})");
                                        break;
                                    case "MLSD":
                                    {
                                        string dPath = ResolveLocal(ResolveRel(arg));
                                        if (!Directory.Exists(dPath)) { await writer.WriteLineAsync("550 No such directory"); break; }
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var dw = new StreamWriter(dt.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
                                            foreach (var f in Directory.GetFiles(dPath))
                                            {
                                                long fLen;
                                                string fName;
                                                try
                                                {
                                                    var fi = new FileInfo(f);
                                                    fLen = fi.Length;
                                                    fName = fi.Name;
                                                }
                                                catch (IOException) { continue; }
                                                catch (UnauthorizedAccessException) { continue; }
                                                await dw.WriteLineAsync($"type=file;size={fLen}; {fName}");
                                            }
                                            foreach (var d in Directory.GetDirectories(dPath))
                                            {
                                                await dw.WriteLineAsync($"type=dir; {Path.GetFileName(d)}");
                                            }
                                        }
                                        await writer.WriteLineAsync("226 Done");
                                        break;
                                    }
                                    case "LIST":
                                    {
                                        string listArg = arg.Trim();
                                        while (listArg.StartsWith("-", StringComparison.Ordinal))
                                        {
                                            int nsp = listArg.IndexOf(' ');
                                            listArg = nsp > 0 ? listArg[(nsp + 1)..].TrimStart() : "";
                                        }
                                        string dPath = ResolveLocal(ResolveRel(listArg));
                                        if (!Directory.Exists(dPath)) { await writer.WriteLineAsync("550 No such directory"); break; }
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var dw = new StreamWriter(dt.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
                                            foreach (var f in Directory.GetFiles(dPath))
                                            {
                                                long fLen;
                                                string fName;
                                                try
                                                {
                                                    var fi = new FileInfo(f);
                                                    fLen = fi.Length;
                                                    fName = fi.Name;
                                                }
                                                catch (IOException) { continue; }
                                                catch (UnauthorizedAccessException) { continue; }
                                                await dw.WriteLineAsync($"-rw-r--r-- 1 u g {fLen} Jan 01 00:00 {fName}");
                                            }
                                        }
                                        await writer.WriteLineAsync("226 Done");
                                        break;
                                    }
                                    case "MLST":
                                    {
                                        string target = ResolveRel(arg);
                                        string lp = ResolveLocal(target);
                                        long? mlstLen = null;
                                        try { if (File.Exists(lp)) mlstLen = new FileInfo(lp).Length; } catch (IOException) { }
                                        if (mlstLen.HasValue)
                                        {
                                            await writer.WriteLineAsync($"250-Listing {target}");
                                            await writer.WriteLineAsync($" type=file;size={mlstLen.Value}; {target}");
                                            await writer.WriteLineAsync("250 End");
                                        }
                                        else if (Directory.Exists(lp))
                                        {
                                            await writer.WriteLineAsync($"250-Listing {target}");
                                            await writer.WriteLineAsync($" type=dir; {target}");
                                            await writer.WriteLineAsync("250 End");
                                        }
                                        else await writer.WriteLineAsync("550 No such file or directory");
                                        break;
                                    }
                                    case "SIZE":
                                    {
                                        string lp = ResolveLocal(ResolveRel(arg));
                                        long? szVal = null;
                                        try { if (File.Exists(lp)) szVal = new FileInfo(lp).Length; } catch (IOException) { }
                                        if (szVal.HasValue) await writer.WriteLineAsync($"213 {szVal.Value}");
                                        else await writer.WriteLineAsync("550 No such file");
                                        break;
                                    }
                                    case "STOR":
                                    {
                                        string lp = ResolveLocal(ResolveRel(arg));
                                        Directory.CreateDirectory(Path.GetDirectoryName(lp)!);
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var fs = File.Create(lp);
                                            await dt.GetStream().CopyToAsync(fs, srvCts.Token);
                                        }
                                        await writer.WriteLineAsync("226 Complete");
                                        break;
                                    }
                                    case "RNFR":
                                        rnfrPath = ResolveRel(arg);
                                        await writer.WriteLineAsync("350 Ready");
                                        break;
                                    case "RNTO":
                                        if (rnfrPath != null && File.Exists(ResolveLocal(rnfrPath)))
                                        {
                                            string dstP = ResolveLocal(ResolveRel(arg));
                                            Directory.CreateDirectory(Path.GetDirectoryName(dstP)!);
                                            File.Move(ResolveLocal(rnfrPath), dstP, overwrite: true);
                                            await writer.WriteLineAsync("250 Renamed");
                                        }
                                        else await writer.WriteLineAsync("550 Rename failed");
                                        rnfrPath = null;
                                        break;
                                    case "DELE":
                                        if (File.Exists(ResolveLocal(ResolveRel(arg)))) File.Delete(ResolveLocal(ResolveRel(arg)));
                                        await writer.WriteLineAsync("250 Deleted");
                                        break;
                                    case "QUIT":
                                        await writer.WriteLineAsync("221 Bye");
                                        return;
                                    default:
                                        await writer.WriteLineAsync("200 OK");
                                        break;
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

        try
        {
            await using var engine = new FtpTransferEngine
            {
                EnableAutoPipeline = true,
                AutoRecoveryMode = AutoRecoveryMode.Standard,
                EnableAutoRecoveryCircuitBreaker = true,
                EnableAutoReevaluateManualReview = true
            };
            var info = new FtpConnectionInfo("127.0.0.1", port, "deploy", "pass", EncryptionOption.PlainFtp);
            await engine.ConnectAsync(info, msg => { }, srvCts.Token);

            var targets = Enumerable.Range(0, 8)
                .Select(d => new LocalSelectionTarget(Path.Combine(localSrcRoot, $"dir_{d:D2}"), true))
                .ToArray();
            var overwriteAll = new UploadOverwritePolicy(alwaysOverwrite: true);

            // Pass 1: Cancel mid-transfer after >= 40 files complete
            using var firstRunCts = CancellationTokenSource.CreateLinkedTokenSource(srvCts.Token);
            int cancelTriggered = 0;
            var res1 = await engine.UploadPathsAsync(
                targets, "/", maxConcurrency: 4, overwritePolicy: overwriteAll,
                log: msg => { },
                onProgress: (comp, skip, fail, tot, bytes) =>
                {
                    if (comp >= 40 && Interlocked.Exchange(ref cancelTriggered, 1) == 0)
                    {
                        firstRunCts.Cancel();
                    }
                },
                ct: firstRunCts.Token,
                enableAutoTurbo: true);
            Assert.True(res1.WasCanceled || res1.Completed < totalFiles);

            // Pass 2: Immediate same-process re-upload of all 528 files (no restart!)
            var res2 = await engine.UploadPathsAsync(
                targets, "/", maxConcurrency: 4, overwritePolicy: overwriteAll,
                log: msg => { },
                onProgress: (comp, skip, fail, tot, bytes) => { },
                ct: srvCts.Token,
                enableAutoTurbo: true);

            Assert.Equal(totalFiles, res2.Completed);
            Assert.Equal(0, res2.Failed);
            var remainingPending = engine.GetPendingRecoveryEntries();
            if (remainingPending.Count > 0)
            {
                await engine.RunOnDemandAutoRecoveryAsync(reevaluateManualReview: true, log: msg => { }, ct: srvCts.Token);
                remainingPending = engine.GetPendingRecoveryEntries();
            }
            Assert.True(remainingPending.Count == 0,
                $"Expected 0 pending recovery entries, found {remainingPending.Count}: " +
                string.Join("; ", remainingPending.Select(e => $"{e.RemotePath} state={e.State} reason={e.ManualReviewReasonCode} userCanceled={e.UserCanceled}")));

            // Verify EVERY SINGLE ONE of the 528 files has exact v2 SHA-256 and zero leftover temp/old files!
            foreach (var kv in expectedSha)
            {
                string srvFile = Path.Combine(serverRoot, kv.Key.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(srvFile), $"Missing server file: {kv.Key}");
                string actualSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(srvFile))).ToLowerInvariant();
                Assert.Equal(kv.Value, actualSha);
            }
            var leftovers = Directory.GetFiles(serverRoot, "*ftpdx*", SearchOption.AllDirectories);
            Assert.Empty(leftovers);

            await engine.DisconnectAsync();
        }
        finally
        {
            srvCts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(acceptLoop, Task.Delay(500)); } catch { }
        }
    }

    private static FtpTransferEngine.AutoRecoveryRemoteOps BuildMockOps(ConcurrentDictionary<string, long> fs) => new()
    {
        CheckExistsThreeStateAsync = (path, isInternal, ct) => Task.FromResult(fs.ContainsKey(path) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
        GetVerifiedRemoteSizeAsync = (path, ct) => Task.FromResult(fs.TryGetValue(path, out var sz) ? sz : -1L),
        DeleteFileAsync = (path, ct) => { fs.TryRemove(path, out _); return Task.CompletedTask; },
        RenameAsync = (src, dst, ct) => { if (fs.TryRemove(src, out var sz)) fs[dst] = sz; return Task.CompletedTask; },
        EnsureRemoteFileDeletedStrictAsync = (path, desc, isInternal, ct) => { fs.TryRemove(path, out _); return Task.CompletedTask; }
    };
}
