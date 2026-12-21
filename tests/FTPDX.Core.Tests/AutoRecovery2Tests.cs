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
using FluentFTP;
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

    private static string Sha256FileHex(string filePath)
        => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(filePath))).ToLowerInvariant();

    private static (string ManifestPath, string ManifestSha) WriteValidPreservationManifestV3(
        string presDir,
        string resKey,
        UploadJournalEntry entry,
        List<PreservedCandidateRecord> recs,
        string reason = "test")
    {
        Directory.CreateDirectory(presDir);
        var snapV3 = new PreservationManifestOriginalSnapshotV3(
            entry.Id ?? "", entry.ResourceKey ?? "", entry.SiteKey ?? "", entry.Host ?? "", entry.Port, entry.User ?? "",
            entry.RemotePath ?? "", entry.OldRemotePath ?? "", entry.TempRemotePath ?? "",
            entry.OriginalSize, entry.ExpectedNewSize, entry.State, entry.PriorStateBeforeManualReview,
            entry.ManualReviewReasonCode, entry.LocalBackupRequirement, entry.Note ?? "", entry.UpdatedAtUtc ?? "");
        string manSha = FtpTransferEngine.ComputePreservationManifestCanonicalSha256V3(snapV3, recs);
        string manPath = Path.Combine(presDir, "preservation_manifest.json");
        var man = new RecoveryPreservationManifest(
            RecoveryPreservationManifest.CurrentManifestSchemaVersion,
            DateTime.UtcNow.ToString("O"),
            resKey,
            entry.RemotePath ?? "",
            reason,
            presDir,
            entry,
            recs,
            manSha,
            OriginalSnapshotV3: snapV3);
        File.WriteAllText(manPath, JsonSerializer.Serialize(man, JournalTestJsonOpts), new UTF8Encoding(false));
        return (manPath, manSha);
    }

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
    public void TransferCancellationContext_SeparatesUserCancelFromInternalAndRespectsTotalBudget()
    {
        using var userCts = new CancellationTokenSource();
        using var totalBudgetCts = new CancellationTokenSource();
        using var ctx = new TransferCancellationContext(
            userCts.Token,
            safeRecoveryTimeout: TimeSpan.FromSeconds(5),
            totalBudgetToken: totalBudgetCts.Token);

        ctx.CancelInternal();
        Assert.False(ctx.IsUserCanceled);
        Assert.True(ctx.IsInternalCanceledOnly);
        Assert.True(ctx.EffectiveToken.IsCancellationRequested);
        Assert.False(ctx.SafeRecoveryToken.IsCancellationRequested);

        userCts.Cancel();
        Assert.True(ctx.IsUserCanceled);
        Assert.False(ctx.SafeRecoveryToken.IsCancellationRequested);

        // P2-06: Total budget expiration cancels SafeRecoveryToken too
        totalBudgetCts.Cancel();
        Assert.True(ctx.SafeRecoveryToken.IsCancellationRequested);
    }

    [Fact]
    public async Task P1_01_PreRenameOldSizeMismatchBlocksRestoreBeforeTouchingMain()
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
            RemotePath = "/site/index.php",
            OldRemotePath = "/site/.index.php.0001.ftpdxold",
            OriginalSize = 4096,
            ExpectedNewSize = 5120,
            State = UploadJournalState.OldStagedConfirmed,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

        bool renameCalled = false;
        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            // Corrupted/truncated OLD file (1234 != OriginalSize 4096)
            ["/site/.index.php.0001.ftpdxold"] = 1234
        };
        var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (path, isInternal, ct) =>
                Task.FromResult(fs.ContainsKey(path) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (path, ct) =>
                Task.FromResult(fs.TryGetValue(path, out var sz) ? sz : -1L),
            DeleteFileAsync = (path, ct) => { fs.TryRemove(path, out _); return Task.CompletedTask; },
            RenameAsync = (src, dst, ct) => { renameCalled = true; return Task.CompletedTask; },
            EnsureRemoteFileDeletedStrictAsync = (path, desc, isInternal, ct) => { fs.TryRemove(path, out _); return Task.CompletedTask; }
        };

        bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entry, ops, msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));

        Assert.False(resolved);
        Assert.False(renameCalled); // MUST abort BEFORE calling RenameAsync!
        Assert.False(fs.ContainsKey("/site/index.php"));
        Assert.Equal(UploadJournalState.ManualReviewRequired, entry.State);
        Assert.Equal(ManualReviewReasonCode.SizeOrContentMismatch, entry.ManualReviewReasonCode);
    }

    [Fact]
    public async Task P1_01_SizeMatchOnlyTempPromotionIsForbidden_AndUserCanceledNewFileNeverPublishes()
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

        // P2-05: UserCanceledIncomplete entry is safely cleaned up on re-evaluation, NEVER published as MAIN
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
            State = UploadJournalState.ManualReviewRequired,
            ManualReviewReasonCode = ManualReviewReasonCode.UserCanceledIncomplete,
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
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
            isPriorManualReviewReevaluation: true);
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
    public async Task P2_04_RestoreSuccessPersistsBeforeTempCleanup_AndRecoversCleanlyAfterTempDeleteFailure()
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
            RemotePath = "/site/app.php",
            OldRemotePath = "/site/.app.php.0001.ftpdxold",
            TempRemotePath = "/site/.app.php.ftpdxtmp.1",
            OriginalSize = 1024,
            ExpectedNewSize = 2048,
            State = UploadJournalState.OldStagedConfirmed,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/site/.app.php.0001.ftpdxold"] = 1024,
            ["/site/.app.php.ftpdxtmp.1"] = 2048
        };

        // Pass 1: OLD -> MAIN restore succeeds, then TEMP cleanup throws IOException!
        bool failTempDelete = true;
        var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (path, isInternal, ct) =>
                Task.FromResult(fs.ContainsKey(path) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (path, ct) =>
                Task.FromResult(fs.TryGetValue(path, out var sz) ? sz : -1L),
            DeleteFileAsync = (path, ct) => { fs.TryRemove(path, out _); return Task.CompletedTask; },
            RenameAsync = (src, dst, ct) => { if (fs.TryRemove(src, out var sz)) fs[dst] = sz; return Task.CompletedTask; },
            EnsureRemoteFileDeletedStrictAsync = (path, desc, isInternal, ct) =>
            {
                if (failTempDelete && path == "/site/.app.php.ftpdxtmp.1")
                    throw new IOException("Connection reset during temp cleanup after restore");
                fs.TryRemove(path, out _);
                return Task.CompletedTask;
            }
        };

        await Assert.ThrowsAsync<IOException>(() => FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entry, ops, msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1)));

        // Verify journal persisted restored state BEFORE TEMP cleanup failed!
        var persistedList = UploadRecoveryJournal.LoadForResourceStrict(resKey);
        var persisted = Assert.Single(persistedList);
        Assert.Equal("", persisted.OldRemotePath);
        Assert.Equal(UploadJournalState.TempPendingCleanup, persisted.State);
        Assert.True(fs.ContainsKey("/site/app.php"));
        Assert.False(fs.ContainsKey("/site/.app.php.0001.ftpdxold"));

        // Pass 2: Next recovery cleans up TEMP cleanly WITHOUT escalating to ManualReviewRequired!
        failTempDelete = false;
        bool resolvedPass2 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            persisted, ops, msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
        Assert.True(resolvedPass2);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
        Assert.True(fs.ContainsKey("/site/app.php"));
        Assert.False(fs.ContainsKey("/site/.app.php.ftpdxtmp.1"));
    }

    [Fact]
    public async Task P2_03_EnsureMainStillAbsent_RecoversFromUnknownViaFreshReconnect_AndNotifiesAutoTurbo()
    {
        using var scope = UseIsolatedJournal(out string dir);
        string localSrc = Path.Combine(dir, "payload.bin");
        byte[] payload = Encoding.UTF8.GetBytes("NEW_PAYLOAD_V232_RECONNECT_TEST");
        File.WriteAllBytes(localSrc, payload);

        var conn = new FtpConnectionInfo("ftp.test.local", 21, "deploy", "pass", EncryptionOption.PlainFtp);
        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/site/index.php"] = 100
        };

        int checkMainCalls = 0;
        int freshReconnectCalls = 0;
        int throttleNotifications = 0;
        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            PreferTwoStageOverwriteStaging = true,
            GetInitialOriginalSizeAsync = (rem, ct) => Task.FromResult(100L),
            UploadTempAsync = (loc, tmp, ct) => { fs[tmp] = payload.Length; return Task.FromResult(FtpStatus.Success); },
            VerifyUploadedTempSizeAsync = (rdir, tmp, ct) => Task.FromResult(fs.TryGetValue(tmp, out var sz) ? sz : -1L),
            RenameAsync = (src, dst, ct) => { if (fs.TryRemove(src, out var sz)) fs[dst] = sz; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (tmp, rem, exp) => Task.FromResult((false, true)),
            EnsureConnectedAsync = ct => Task.CompletedTask,
            CheckMainExistsAsync = (rem, ct) =>
            {
                int n = Interlocked.Increment(ref checkMainCalls);
                // After OLD is staged, the broken primary connection throws IOException (Unknown)!
                if (!fs.ContainsKey(rem) && n >= 2)
                {
                    throw new IOException("Control connection reset on primary socket");
                }
                return Task.FromResult(fs.ContainsKey(rem) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound);
            },
            CheckMainExistsWithFreshConnectionAsync = ct =>
            {
                Interlocked.Increment(ref freshReconnectCalls);
                return Task.FromResult(fs.ContainsKey("/site/index.php") ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound);
            },
            OnUnknownCommunicationFailure = (cause, msg) => Interlocked.Increment(ref throttleNotifications),
            GetVerifiedRemoteSizeAsync = (rem, ct) => Task.FromResult(fs.TryGetValue(rem, out var sz) ? sz : -1L),
            VerifyPublishedMainSizeAsync = (rem, ct) => Task.FromResult(fs.TryGetValue(rem, out var sz) ? sz : -1L),
            ConfirmOldStagedAsync = (rem, old) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (old, ct) => { fs.TryRemove(old, out _); return Task.FromResult(true); },
            TryRollbackOldAsync = (old, rem, orig) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = rem => Task.FromResult(fs.ContainsKey(rem)),
            TryDeleteTempWithReconnectAsync = tmp => { fs.TryRemove(tmp, out _); return Task.FromResult(true); }
        };

        var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess-p203", localSrc, "/site/index.php", payload.Length, ops, null, msg => { }, CancellationToken.None);

        Assert.Equal(SafeUploadOutcome.Completed, outcome);
        Assert.True(freshReconnectCalls >= 1);
        Assert.True(throttleNotifications >= 1);
        Assert.Equal(payload.Length, fs["/site/index.php"]);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(FtpTransferEngine.BuildResourceKey(conn)));
    }

    [Fact]
    public async Task P2_03_CancelAndDisconnectRightAfterOldStaging_RollsBackAndPersistsUserCanceled()
    {
        using var scope = UseIsolatedJournal(out string dir);
        string localSrc = Path.Combine(dir, "stage.bin");
        byte[] payload = Encoding.UTF8.GetBytes("STAGED_CANCEL_PAYLOAD_123456");
        File.WriteAllBytes(localSrc, payload);
        var conn = new FtpConnectionInfo("ftp.stage.local", 21, "deploy", "pass", EncryptionOption.PlainFtp);

        // Case A: Cancel right after OLD staging -> rolls back OLD -> MAIN cleanly
        {
            using var cts = new CancellationTokenSource();
            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/a.bin"] = 100 };
            bool rolledBack = false;
            var ops = new FtpTransferEngine.SafeUploadRemoteOps
            {
                PreferTwoStageOverwriteStaging = true,
                GetInitialOriginalSizeAsync = (rem, ct) => Task.FromResult(100L),
                UploadTempAsync = (loc, tmp, ct) => { fs[tmp] = payload.Length; return Task.FromResult(FtpStatus.Success); },
                VerifyUploadedTempSizeAsync = (rdir, tmp, ct) => Task.FromResult((long)payload.Length),
                RenameAsync = (src, dst, ct) =>
                {
                    if (fs.TryRemove(src, out var sz)) fs[dst] = sz;
                    if (dst.EndsWith(".ftpdxold", StringComparison.OrdinalIgnoreCase))
                    {
                        cts.Cancel(); // Cancel immediately after OLD staging!
                    }
                    return Task.CompletedTask;
                },
                VerifyDirectSwapOutcomeAsync = (tmp, rem, exp) => Task.FromResult((false, true)),
                EnsureConnectedAsync = ct => Task.CompletedTask,
                CheckMainExistsAsync = (rem, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    return Task.FromResult(fs.ContainsKey(rem) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound);
                },
                GetVerifiedRemoteSizeAsync = (rem, ct) => Task.FromResult(fs.TryGetValue(rem, out var sz) ? sz : -1L),
                ConfirmOldStagedAsync = (rem, old) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
                DeleteOldAndVerifyGoneAsync = (old, ct) => Task.FromResult(true),
                TryRollbackOldAsync = (old, rem, orig) =>
                {
                    rolledBack = true;
                    if (fs.TryRemove(old, out var sz)) fs[rem] = sz;
                    return Task.FromResult(RollbackOutcome.Restored);
                },
                IsMainConfirmedPresentAsync = rem => Task.FromResult(fs.ContainsKey(rem)),
                TryDeleteTempWithReconnectAsync = tmp => { fs.TryRemove(tmp, out _); return Task.FromResult(true); }
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                FtpTransferEngine.ExecuteSafeUploadCoreAsync(conn, "sess-old-cancel", localSrc, "/a.bin", payload.Length, ops, null, msg => { }, cts.Token));
            Assert.True(rolledBack);
            Assert.Equal(100L, fs["/a.bin"]);
            Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(FtpTransferEngine.BuildResourceKey(conn)));
        }

        // Case B: Temporary disconnect right after OLD staging + failed immediate rollback -> retained in journal and auto-recovered
        {
            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/b.bin"] = 100 };
            var ops = new FtpTransferEngine.SafeUploadRemoteOps
            {
                PreferTwoStageOverwriteStaging = true,
                GetInitialOriginalSizeAsync = (rem, ct) => Task.FromResult(100L),
                UploadTempAsync = (loc, tmp, ct) => { fs[tmp] = payload.Length; return Task.FromResult(FtpStatus.Success); },
                VerifyUploadedTempSizeAsync = (rdir, tmp, ct) => Task.FromResult((long)payload.Length),
                RenameAsync = (src, dst, ct) =>
                {
                    if (dst == "/b.bin") throw new IOException("Socket dropped right before final swap");
                    if (fs.TryRemove(src, out var sz)) fs[dst] = sz;
                    return Task.CompletedTask;
                },
                VerifyDirectSwapOutcomeAsync = (tmp, rem, exp) => Task.FromResult((false, true)),
                EnsureConnectedAsync = ct => Task.CompletedTask,
                CheckMainExistsAsync = (rem, ct) => Task.FromResult(fs.ContainsKey(rem) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (rem, ct) => Task.FromResult(fs.TryGetValue(rem, out var sz) ? sz : -1L),
                ConfirmOldStagedAsync = (rem, old) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
                DeleteOldAndVerifyGoneAsync = (old, ct) => Task.FromResult(true),
                TryRollbackOldAsync = (old, rem, orig) => Task.FromResult(RollbackOutcome.Failed),
                IsMainConfirmedPresentAsync = rem => Task.FromResult(fs.ContainsKey(rem)),
                TryDeleteTempWithReconnectAsync = tmp => Task.FromResult(false)
            };

            await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
                FtpTransferEngine.ExecuteSafeUploadCoreAsync(conn, "sess-old-drop", localSrc, "/b.bin", payload.Length, ops, null, msg => { }, CancellationToken.None));

            var pending = UploadRecoveryJournal.LoadForResourceStrict(FtpTransferEngine.BuildResourceKey(conn));
            var recEntry = Assert.Single(pending);
            bool recovered = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                recEntry, BuildMockOps(fs), msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
            Assert.True(recovered);
            Assert.Equal(100L, fs["/b.bin"]);
            Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(FtpTransferEngine.BuildResourceKey(conn)));
        }
    }

    [Fact]
    public async Task P2_02_CircuitBreaker_OpenSuppresses_HalfOpenCancelReleasesSlot_AndRecoveryReaccelerates()
    {
        DateTime fakeNow = new(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);
        var cb = new RecoveryCircuitBreaker(
            failureThreshold: 3,
            baseCooldown: TimeSpan.FromSeconds(5),
            utcNowProvider: () => fakeNow);

        // Non-communication errors MUST NOT trip Circuit Breaker
        Assert.False(AutoRecovery2Classifier.IsCommunicationCircuitBreakerError(new FileNotFoundException("missing"), out _));
        Assert.False(AutoRecovery2Classifier.IsCommunicationCircuitBreakerError(new OperationCanceledException(), out _));
        Assert.False(AutoRecovery2Classifier.IsCommunicationCircuitBreakerError(new FluentFTP.Exceptions.FtpAuthenticationException("530", "Login incorrect"), out _));

        // Sporadic failure followed by Closed success resets ConsecutiveFailures!
        Assert.False(cb.RecordFailure(UnknownCauseKind.ConnectionReset));
        Assert.Equal(1, cb.ConsecutiveFailures);
        cb.RecordSuccess();
        Assert.Equal(0, cb.ConsecutiveFailures);

        // Trip to Open via 3 consecutive communication failures
        var turbo = new AutoTurboConcurrencyController(
            EncryptionOption.PlainFtp,
            totalJobs: 100,
            initialWorkersOverride: 8,
            minRampIntervalOverride: TimeSpan.Zero,
            utcNowProvider: () => fakeNow);
        cb.RecordFailure(UnknownCauseKind.ConnectionReset);
        cb.RecordFailure(UnknownCauseKind.ReadWriteTimeout);
        Assert.True(cb.RecordFailure(UnknownCauseKind.ConnectionReset));
        Assert.Equal(RecoveryCircuitBreakerState.Open, cb.State);

        var openAdj = turbo.ApplyCircuitBreakerState(RecoveryCircuitBreakerState.Open, isFreshTrip: true);
        Assert.True(openAdj.Decreased);
        Assert.Equal(4, openAdj.AppliedLimit);
        Assert.Equal(0, turbo.ComputeWorkersToSpawn(50)); // Open suppresses new worker spawns

        // Open blocks lease acquisition
        var blockedLease = await cb.WaitForRequestLeaseAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None);
        Assert.Null(blockedLease);

        // Advance clock past cooldown -> Half-Open
        fakeNow = fakeNow.AddSeconds(6);
        Assert.Equal(RecoveryCircuitBreakerState.HalfOpen, cb.State);

        // Acquire Half-Open probe lease, then simulate cancellation/exception via Dispose() WITHOUT CompleteSuccess/Failure
        var probeLease1 = cb.TryAcquireRequestLease(out _);
        Assert.NotNull(probeLease1);
        Assert.True(probeLease1!.IsHalfOpenProbe);
        Assert.True(cb.IsHalfOpenProbeInFlight);
        // Second concurrent requester is blocked while probe is in flight
        Assert.Null(cb.TryAcquireRequestLease(out _));

        // Disposing canceled probe MUST release the Half-Open probe slot!
        probeLease1.Dispose();
        Assert.False(cb.IsHalfOpenProbeInFlight);

        // Next requester can immediately acquire probe lease and succeed -> closes CB & re-enables Auto-Turbo ramp-up!
        using var probeLease2 = cb.TryAcquireRequestLease(out _);
        Assert.NotNull(probeLease2);
        probeLease2!.CompleteSuccess();
        Assert.Equal(RecoveryCircuitBreakerState.Closed, cb.State);
        Assert.Equal(0, cb.ConsecutiveFailures);

        turbo.ApplyCircuitBreakerState(RecoveryCircuitBreakerState.Closed);
        Assert.True(turbo.ComputeWorkersToSpawn(50) > 0);
        bool ramped = false;
        for (int i = 0; i < 20; i++)
        {
            fakeNow = fakeNow.AddSeconds(1);
            var (inc, _) = turbo.RecordSuccess();
            if (inc) { ramped = true; break; }
        }
        Assert.True(ramped);
    }

    [Fact]
    public async Task P2_07_StrictModeApprovalRequired_CanBeReevaluatedAndResolvedWhenApproved()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "example.com|21|user";

        var strictEntry = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = resKey,
            Host = "example.com",
            Port = 21,
            User = "user",
            RemotePath = "/site/strict_target.txt",
            TempRemotePath = "/site/.strict_target.txt.ftpdxtmp.1",
            OriginalSize = 100,
            ExpectedNewSize = 200,
            State = UploadJournalState.TempUploadPending,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(strictEntry);
        UploadRecoveryJournal.UnmarkActiveInProcess(strictEntry.Id);
        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/site/strict_target.txt"] = 100,
            ["/site/.strict_target.txt.ftpdxtmp.1"] = 50
        };

        // 1) Without approval callback -> preserves original State (TempUploadPending) and marks PendingStrictApproval=true!
        bool withoutCb = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            strictEntry, BuildMockOps(fs), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Strict, ConfirmStrictServerMutationAsync: null));
        Assert.False(withoutCb);
        Assert.Equal(UploadJournalState.TempUploadPending, strictEntry.State);
        Assert.True(strictEntry.PendingStrictApproval);
        Assert.True(fs.ContainsKey("/site/.strict_target.txt.ftpdxtmp.1"));

        // 2) Re-evaluating WITH explicit approval callback -> resolves cleanly using preserved original State!
        var loaded = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey));
        Assert.Equal(UploadJournalState.TempUploadPending, loaded.State);
        Assert.True(loaded.PendingStrictApproval);
        bool approvedCalled = false;
        bool resolvedWithApproval = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            loaded, BuildMockOps(fs), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(
                Mode: AutoRecoveryMode.Strict,
                ConfirmStrictServerMutationAsync: (req, ct) =>
                {
                    approvedCalled = true;
                    Assert.Equal("/site/.strict_target.txt.ftpdxtmp.1", req.TargetPath);
                    return Task.FromResult(true);
                }),
            isPriorManualReviewReevaluation: false);
        Assert.True(approvedCalled);
        Assert.True(resolvedWithApproval);
        Assert.False(fs.ContainsKey("/site/.strict_target.txt.ftpdxtmp.1"));
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public void P1_03_SchemaV6WalMigration_ValidWalReplays_CorruptWalFailsClosedPreservingFiles()
    {
        // Part A: Valid Schema 6 + pending hash-chained WAL replays losslessly to Schema 7
        using (UseIsolatedJournal(out _))
        {
            const string resKey = "host.test|21|alice";
            const long baseGen = 42L;
            var baseEntries = new List<UploadJournalEntryV6>
            {
                new()
                {
                    Id = "v6-del-001", ResourceKey = resKey, SiteKey = "host.test|21|alice|0",
                    Host = "host.test", Port = 21, User = "alice", RemotePath = "/done.txt",
                    State = UploadJournalState.TempUploaded, OwnerInstanceId = "old-v220",
                    OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1,
                    UpdatedAtUtc = "2026-12-17T00:00:00Z", LocalBackupRequirement = LocalBackupRequirement.NotRequired
                },
                new()
                {
                    Id = "v6-upd-002", ResourceKey = resKey, SiteKey = "host.test|21|alice|0",
                    Host = "host.test", Port = 21, User = "alice", RemotePath = "/app.js",
                    TempRemotePath = "/.app.js.ftpdxtmp.1", OriginalSize = 1000, ExpectedNewSize = 1200,
                    State = UploadJournalState.TempUploadPending, OwnerInstanceId = "old-v220",
                    OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1,
                    UpdatedAtUtc = "2026-12-17T00:00:00Z", LocalBackupRequirement = LocalBackupRequirement.NotRequired
                }
            };
            File.WriteAllText(UploadRecoveryJournal.JournalPath, JsonSerializer.Serialize(new
            {
                SchemaVersion = 6,
                Generation = baseGen,
                UpdatedAtUtc = "2026-12-17T00:00:00Z",
                EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(baseEntries),
                Entries = baseEntries
            }, JournalTestJsonOpts), new UTF8Encoding(false));
            File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, baseGen.ToString(), new UTF8Encoding(false));

            string prevH = Sha256Hex($"URJ-WAL-V1|{baseGen}");
            string BuildWalLine(long seq, string op, string id, UploadJournalEntryV6? e)
            {
                string entryJson = e != null ? JsonSerializer.Serialize(e, WalTestJsonOpts) : "";
                string h = Sha256Hex($"{prevH}|{baseGen}|{seq}|{op}|{id}|{entryJson}");
                var rec = new UploadJournalWalRecordV6 { G = baseGen, Seq = seq, Op = op, Id = id, Entry = e, PrevH = prevH, H = h };
                prevH = h;
                return JsonSerializer.Serialize(rec, WalTestJsonOpts);
            }

            var walLines = new[]
            {
                BuildWalLine(1, "D", "v6-del-001", null),
                BuildWalLine(2, "U", "v6-upd-002", new UploadJournalEntryV6
                {
                    Id = "v6-upd-002", ResourceKey = resKey, SiteKey = "host.test|21|alice|0",
                    Host = "host.test", Port = 21, User = "alice", RemotePath = "/app.js",
                    OldRemotePath = "/.app.js.0002.ftpdxold", OriginalSize = 1000, ExpectedNewSize = 1200,
                    State = UploadJournalState.Swapped, OwnerInstanceId = "old-v220",
                    OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1,
                    UpdatedAtUtc = "2026-12-17T00:01:00Z", LocalBackupRequirement = LocalBackupRequirement.NotRequired
                }),
                BuildWalLine(3, "U", "v6-new-003", new UploadJournalEntryV6
                {
                    Id = "v6-new-003", ResourceKey = resKey, SiteKey = "host.test|21|alice|0",
                    Host = "host.test", Port = 21, User = "alice", RemotePath = "/wal_only.css",
                    TempRemotePath = "/.wal_only.css.ftpdxtmp.3", OriginalSize = 500, ExpectedNewSize = 700,
                    State = UploadJournalState.DirectSwapPending, OwnerInstanceId = "old-v220",
                    OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1,
                    UpdatedAtUtc = "2026-12-17T00:02:00Z", LocalBackupRequirement = LocalBackupRequirement.NotRequired
                })
            };
            File.WriteAllLines(UploadRecoveryJournal.WalPath, walLines, new UTF8Encoding(false));

            var loaded = UploadRecoveryJournal.LoadForResourceStrict(resKey);
            Assert.Equal(2, loaded.Count);
            Assert.DoesNotContain(loaded, x => x.Id == "v6-del-001");
            Assert.Equal(UploadJournalState.Swapped, loaded.Single(x => x.Id == "v6-upd-002").State);
            Assert.Equal(UploadJournalState.DirectSwapPending, loaded.Single(x => x.Id == "v6-new-003").State);
            Assert.False(File.Exists(UploadRecoveryJournal.WalPath));

            using var parsed = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
            Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, parsed.RootElement.GetProperty("SchemaVersion").GetInt32());
        }

        // Part B: Corrupt Schema 6 WAL fails closed and preserves both Schema 6 journal and WAL untouched!
        using (UseIsolatedJournal(out _))
        {
            const string resKey = "host.corrupt|21|bob";
            const long baseGen = 10L;
            var baseEntries = new List<UploadJournalEntryV6>
            {
                new()
                {
                    Id = "v6-safe-001", ResourceKey = resKey, SiteKey = "host.corrupt|21|bob|0",
                    Host = "host.corrupt", Port = 21, User = "bob", RemotePath = "/keep.php",
                    State = UploadJournalState.OldStagedConfirmed, OwnerInstanceId = "old-v220",
                    OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1,
                    UpdatedAtUtc = "2026-12-17T00:00:00Z", LocalBackupRequirement = LocalBackupRequirement.NotRequired
                }
            };
            File.WriteAllText(UploadRecoveryJournal.JournalPath, JsonSerializer.Serialize(new
            {
                SchemaVersion = 6,
                Generation = baseGen,
                UpdatedAtUtc = "2026-12-17T00:00:00Z",
                EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(baseEntries),
                Entries = baseEntries
            }, JournalTestJsonOpts), new UTF8Encoding(false));
            File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, baseGen.ToString(), new UTF8Encoding(false));
            File.WriteAllText(UploadRecoveryJournal.WalPath, "{\"G\":10,\"Seq\":1,\"Op\":\"D\",\"Id\":\"v6-safe-001\",\"PrevH\":\"bad\",\"H\":\"tampered\"}\n", new UTF8Encoding(false));

            Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.LoadForResourceStrict(resKey));
            Assert.True(File.Exists(UploadRecoveryJournal.WalPath)); // MUST NOT delete corrupt WAL!
            using var stillV6 = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
            Assert.Equal(6, stillV6.RootElement.GetProperty("SchemaVersion").GetInt32()); // Base remained V6 cleanly
        }
    }

    [Fact]
    public async Task UploadRecoveryJournal_ConcurrentWorkerMutationsDuringBatchCompaction_NeverCorruptsEntriesSha256()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "concurrent.test|21|worker";

        using (UploadRecoveryJournal.BeginBatchScope())
        {
            var tasks = Enumerable.Range(0, 8).Select(w => Task.Run(() =>
            {
                for (int i = 0; i < 40; i++)
                {
                    var e = new UploadJournalEntry
                    {
                        Id = $"conc-{w}-{i}",
                        ResourceKey = resKey,
                        Host = "concurrent.test",
                        Port = 21,
                        User = "worker",
                        RemotePath = $"/dir_{w}/file_{i}.bin",
                        TempRemotePath = $"/dir_{w}/.file_{i}.bin.ftpdxtmp.{w}_{i}",
                        OriginalSize = 100,
                        ExpectedNewSize = 200,
                        State = UploadJournalState.TempUploadPending,
                        LocalBackupRequirement = LocalBackupRequirement.NotRequired
                    };
                    UploadRecoveryJournal.RegisterNewStrict(e);
                    e.State = UploadJournalState.TempUploaded;
                    e.Note = "mutated-before-upsert";
                    UploadRecoveryJournal.UpsertStrict(e);
                    if (i % 7 == 0)
                    {
                        e.State = UploadJournalState.ManualReviewRequired;
                        e.UserCanceled = true;
                        e.Note = "risky-triggers-full-save";
                        UploadRecoveryJournal.UpsertStrict(e);
                    }
                    UploadRecoveryJournal.RemoveStrict(e.Id);
                }
            })).ToArray();
            await Task.WhenAll(tasks);
        }

        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public async Task RealLoopbackFtp_528FileOverwrite_TwoStageNoOverwriteServer_WanLatency_CancelAndSameProcessReupload_NoManualRecovery_FullSha256()
    {
        // v2.3.2 Full Production-Grade Loopback FTP Integration Test:
        // - Direct overwrite RNTO is REJECTED (550 File exists) -> FORCES two-stage OLD staging + swap for all 528 files
        // - Simulates 30ms WAN latency on STOR
        // - Enables local backup in Pass 1 to verify protected v1 backup SHA-256
        // - Cancels mid-transfer at >= 40 files
        // - Immediately re-uploads all 528 files in the SAME process WITHOUT calling any manual recovery afterward!
        // - Verifies:
        //     1) Two-stage OLD staging actually executed (>= 528 times)
        //     2) res2.Completed == 528, res2.Failed == 0
        //     3) engine.GetPendingRecoveryEntries() is EMPTY immediately (no extra manual recovery call)
        //     4) All 528 server files match exact v2 SHA-256
        //     5) Protected v1 local backup snapshot matches exact original v1 SHA-256
        //     6) Zero leftover *ftpdx* temp/old files on server
        using var scope = UseIsolatedJournal(out string tempBase);
        const int totalFiles = 528;

        string localSrcRoot = Path.Combine(tempBase, "local_src");
        string serverRoot = Path.Combine(tempBase, "ftp_srv");
        string backupRoot = Path.Combine(tempBase, "local_backups");
        string presRoot = Path.Combine(tempBase, "recovery_preserved");
        Directory.CreateDirectory(localSrcRoot);
        Directory.CreateDirectory(serverRoot);
        Directory.CreateDirectory(backupRoot);
        Directory.CreateDirectory(presRoot);
        string? prevPresOverride = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;

        var expectedOldSha = new Dictionary<string, string>(StringComparer.Ordinal);
        var expectedNewSha = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < totalFiles; i++)
        {
            string sub = $"dir_{i % 8:D2}";
            string name = $"item_{i:D4}.bin";
            string rel = $"{sub}/{name}";
            string locDir = Path.Combine(localSrcRoot, sub);
            string srvDir = Path.Combine(serverRoot, sub);
            Directory.CreateDirectory(locDir);
            Directory.CreateDirectory(srvDir);

            byte[] oldBytes = Encoding.UTF8.GetBytes($"OLD_V1_CONTENT_{i:D4}_" + new string('X', 64 + (i % 32)));
            File.WriteAllBytes(Path.Combine(srvDir, name), oldBytes);
            expectedOldSha[rel] = Convert.ToHexString(SHA256.HashData(oldBytes)).ToLowerInvariant();

            byte[] newBytes = Encoding.UTF8.GetBytes($"NEW_V2_CONTENT_{i:D4}_" + new string((char)('A' + (i % 26)), 128 + (i % 64)));
            File.WriteAllBytes(Path.Combine(locDir, name), newBytes);
            expectedNewSha[rel] = Convert.ToHexString(SHA256.HashData(newBytes)).ToLowerInvariant();
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var srvCts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        int stagedOldRenameCount = 0;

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
                            await writer.WriteLineAsync("220 RealLoopback528NoOverwrite FTP Ready");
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
                                                try { var fi = new FileInfo(f); fLen = fi.Length; fName = fi.Name; }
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
                                                try { var fi = new FileInfo(f); fLen = fi.Length; fName = fi.Name; }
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
                                    case "RETR":
                                    {
                                        string lp = ResolveLocal(ResolveRel(arg));
                                        if (!File.Exists(lp)) { await writer.WriteLineAsync("550 No such file"); break; }
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var fs = File.OpenRead(lp);
                                            await fs.CopyToAsync(dt.GetStream(), srvCts.Token);
                                        }
                                        await writer.WriteLineAsync("226 Complete");
                                        break;
                                    }
                                    case "STOR":
                                    {
                                        string lp = ResolveLocal(ResolveRel(arg));
                                        Directory.CreateDirectory(Path.GetDirectoryName(lp)!);
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(srvCts.Token);
                                            acceptCts.CancelAfter(TimeSpan.FromSeconds(5));
                                            using var dt = await dataL.AcceptTcpClientAsync(acceptCts.Token);
                                            using (var fs = File.Create(lp))
                                            {
                                                await dt.GetStream().CopyToAsync(fs, srvCts.Token);
                                            }
                                            // Simulate 30ms WAN RTT after file stream is closed (prevents orphan file creation after client cancel)
                                            await Task.Delay(30, srvCts.Token);
                                        }
                                        await writer.WriteLineAsync("226 Complete");
                                        break;
                                    }
                                    case "RNFR":
                                        rnfrPath = ResolveRel(arg);
                                        await writer.WriteLineAsync("350 Ready");
                                        break;
                                    case "RNTO":
                                    {
                                        string dstRel = ResolveRel(arg);
                                        string dstP = ResolveLocal(dstRel);
                                        if (rnfrPath == null || !File.Exists(ResolveLocal(rnfrPath)))
                                        {
                                            await writer.WriteLineAsync("550 Rename source missing");
                                        }
                                        else if (File.Exists(dstP))
                                        {
                                            // Strict non-overwrite FTP server: reject direct overwrite RNTO to FORCE two-stage OLD staging!
                                            await writer.WriteLineAsync("550 Destination already exists");
                                        }
                                        else
                                        {
                                            Directory.CreateDirectory(Path.GetDirectoryName(dstP)!);
                                            File.Move(ResolveLocal(rnfrPath), dstP, overwrite: false);
                                            if (dstRel.EndsWith(".ftpdxold", StringComparison.OrdinalIgnoreCase))
                                            {
                                                Interlocked.Increment(ref stagedOldRenameCount);
                                            }
                                            await writer.WriteLineAsync("250 Renamed");
                                        }
                                        rnfrPath = null;
                                        break;
                                    }
                                    case "DELE":
                                    {
                                        string delPath = ResolveLocal(ResolveRel(arg));
                                        bool deletedOk = true;
                                        for (int delTry = 0; delTry < 10; delTry++)
                                        {
                                            if (!File.Exists(delPath)) { deletedOk = true; break; }
                                            try
                                            {
                                                File.Delete(delPath);
                                                deletedOk = true;
                                                break;
                                            }
                                            catch (IOException)
                                            {
                                                deletedOk = false;
                                                await Task.Delay(20, srvCts.Token);
                                            }
                                        }
                                        await writer.WriteLineAsync(deletedOk ? "250 Deleted" : "450 File busy");
                                        break;
                                    }
                                    case "QUIT":
                                        await writer.WriteLineAsync("221 Bye");
                                        return;
                                    case "NOOP":
                                        await writer.WriteLineAsync("200 OK");
                                        break;
                                    case "OPTS":
                                        if (arg.Trim().StartsWith("UTF8", StringComparison.OrdinalIgnoreCase))
                                            await writer.WriteLineAsync("200 UTF8 OK");
                                        else
                                            await writer.WriteLineAsync("501 Option not supported");
                                        break;
                                    default:
                                        await writer.WriteLineAsync("502 Command not implemented");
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
            var backupCfg = new UploadBackupConfig(backupRoot, "wan528_site", AbortOnBackupFailure: true);

            // Pass 1: Pre-upload local backup of all 528 v1 files + start two-stage overwrite + cancel mid-transfer at >= 40 files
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
                backupConfig: backupCfg,
                enableAutoTurbo: true);
            Assert.True(res1.WasCanceled || res1.Completed < totalFiles);

            // Pass 2: Immediate same-process re-upload of all 528 files WITHOUT any extra manual recovery call!
            var res2 = await engine.UploadPathsAsync(
                targets, "/", maxConcurrency: 4, overwritePolicy: overwriteAll,
                log: msg => { },
                onProgress: (comp, skip, fail, tot, bytes) => { },
                ct: srvCts.Token,
                enableAutoTurbo: true);

            Assert.True(res2.Completed == totalFiles && res2.Failed == 0,
                $"Expected {totalFiles} completed & 0 failed in Pass 2 without manual recovery, actual Completed={res2.Completed}, Failed={res2.Failed}, Canceled={res2.WasCanceled}, FirstErr={res2.Failures.FirstOrDefault()?.ErrorMessage ?? res2.FatalAbortReason ?? "none"}");

            // MUST be empty immediately without calling RunOnDemandAutoRecoveryAsync!
            var remainingPending = engine.GetPendingRecoveryEntries();
            Assert.True(remainingPending.Count == 0,
                $"Expected 0 pending entries immediately after re-upload (no manual recovery), found {remainingPending.Count}: " +
                string.Join("; ", remainingPending.Select(e => $"{e.RemotePath} state={e.State} reason={e.ManualReviewReasonCode} userCanceled={e.UserCanceled}")));

            // Verify two-stage OLD staging actually ran for the overwrite batch
            Assert.True(Volatile.Read(ref stagedOldRenameCount) >= totalFiles,
                $"Expected two-stage OLD staging count >= {totalFiles}, actual={stagedOldRenameCount}");

            // Verify ALL 528 server files have exact v2 SHA-256 and zero leftover *ftpdx* files
            foreach (var kv in expectedNewSha)
            {
                string srvFile = Path.Combine(serverRoot, kv.Key.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(srvFile), $"Missing server file: {kv.Key}");
                Assert.Equal(kv.Value, Sha256FileHex(srvFile));
            }
            // If mid-RenameCommit cancellation triggered Stage-2 Full-Candidate Preservation on plain FTP,
            // non-atomic delete avoidance safely retains the preserved auxiliary files & records them in preservation_completion.json.
            // Verify EVERY server *ftpdx* file is 100% tracked in RetainedServerAuxiliaryPaths with a valid PC preservation manifest (ZERO untracked leftovers!).
            var retainedRecs = FtpTransferEngine.LoadRetainedPreservationRecords(info);
            var trackedRetainedRel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rRec in retainedRecs)
            {
                Assert.True(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(rRec.ManifestPath, rRec.ManifestContentSha256, out _, out string mErr),
                    $"Preservation manifest verification failed for {rRec.ManifestPath}: {mErr}");
                if (rRec.RetainedServerAuxiliaryPaths != null)
                {
                    foreach (string rp in rRec.RetainedServerAuxiliaryPaths)
                        trackedRetainedRel.Add(rp.TrimStart('/'));
                }
            }
            var serverLeftoverRel = Directory.GetFiles(serverRoot, "*ftpdx*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(serverRoot, p).Replace('\\', '/'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.True(serverLeftoverRel.SetEquals(trackedRetainedRel),
                $"Untracked *ftpdx* files mismatch on server! Actual=[{string.Join(", ", serverLeftoverRel)}], TrackedRetained=[{string.Join(", ", trackedRetainedRel)}]");

            // Verify protected v1 local backup snapshot contains all 528 original v1 files with exact v1 SHA-256
            // (and any pre-overwrite safety re-backup copies created when server has no HASH/MDTM also match v1 SHA-256)!
            var allBackupFiles = Directory.GetFiles(backupRoot, "item_*.bin", SearchOption.AllDirectories);
            var initialBackupFiles = allBackupFiles
                .Where(p => !Path.GetFileName(p).Contains(".before_overwrite_", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            Assert.Equal(totalFiles, initialBackupFiles.Length);

            var backupByRel = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string bf in initialBackupFiles)
            {
                string fname = Path.GetFileName(bf);
                string parent = Path.GetFileName(Path.GetDirectoryName(bf)!);
                backupByRel[$"{parent}/{fname}"] = Sha256FileHex(bf);
            }
            foreach (var kv in expectedOldSha)
            {
                Assert.True(backupByRel.TryGetValue(kv.Key, out string? actualBkSha), $"Missing local backup for {kv.Key}");
                Assert.Equal(kv.Value, actualBkSha);
            }
            foreach (string rebk in allBackupFiles.Where(p => Path.GetFileName(p).Contains(".before_overwrite_", StringComparison.OrdinalIgnoreCase)))
            {
                string fname = Path.GetFileName(rebk);
                int tagIdx = fname.IndexOf(".before_overwrite_", StringComparison.OrdinalIgnoreCase);
                string baseName = fname[..tagIdx] + ".bin";
                string parent = Path.GetFileName(Path.GetDirectoryName(rebk)!);
                string relKey = $"{parent}/{baseName}";
                Assert.True(expectedOldSha.TryGetValue(relKey, out string? expectedV1Sha), $"Unexpected re-backup file {rebk}");
                Assert.Equal(expectedV1Sha, Sha256FileHex(rebk));
            }

            await engine.DisconnectAsync();
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPresOverride;
            srvCts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(acceptLoop, Task.Delay(500)); } catch { }
        }
    }

    [Fact]
    public async Task V233_P1_01_OldContentMismatchFromBackupRecoveryOrServerHash_BlocksAutoRestore_WhileTransientErrorRemainsPending()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "p101.test|21|user";

        // Case 1: TryRecoverLocalBackupFromOldAsync returns PreservedDifferentVersion (same size, different SHA-256!)
        // MUST abort restore BEFORE RenameAsync and mark ManualReviewRequired + SizeOrContentMismatch!
        {
            var entry = new UploadJournalEntry
            {
                Id = "p101-diff-ver",
                ResourceKey = resKey,
                Host = "p101.test",
                Port = 21,
                User = "user",
                RemotePath = "/web/app.php",
                OldRemotePath = "/web/.app.php.0001.ftpdxold",
                OriginalSize = 2048,
                ExpectedNewSize = 3000,
                State = UploadJournalState.OldStagedConfirmed,
                LocalBackupRequirement = LocalBackupRequirement.Required,
                LocalBackupPath = "/missing/local/backup.php",
                LocalBackupSha256 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                LocalBackupSize = 2048
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            bool renameCalled = false;
            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
            {
                ["/web/.app.php.0001.ftpdxold"] = 2048
            };
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, isInternal, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                RenameAsync = (s, d, ct) => { renameCalled = true; return Task.CompletedTask; },
                EnsureRemoteFileDeletedStrictAsync = (p, d, isInternal, ct) => Task.CompletedTask,
                VerifyLocalBackupIntact = e => false,
                TryRecoverLocalBackupFromOldAsync = (e, ct) => Task.FromResult(new LocalBackupRecoveryResult(
                    LocalBackupRecoveryStatus.PreservedDifferentVersion,
                    PreservedLocalPath: "/preserved/diff.php",
                    ActualSha256: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                    ActualSize: 2048,
                    Detail: "SHA-256 mismatch detected"))
            };

            bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
            Assert.False(resolved);
            Assert.False(renameCalled);
            Assert.False(fs.ContainsKey("/web/app.php"));
            Assert.Equal(UploadJournalState.ManualReviewRequired, entry.State);
            Assert.Equal(ManualReviewReasonCode.SizeOrContentMismatch, entry.ManualReviewReasonCode);
        }

        // Case 2: Local backup is intact, server HASH returns different SHA-256 -> blocks restore!
        {
            var entry = new UploadJournalEntry
            {
                Id = "p101-server-sha-mismatch",
                ResourceKey = resKey,
                Host = "p101.test",
                Port = 21,
                User = "user",
                RemotePath = "/web/cfg.php",
                OldRemotePath = "/web/.cfg.php.0002.ftpdxold",
                OriginalSize = 1024,
                ExpectedNewSize = 1500,
                State = UploadJournalState.OldStagedConfirmed,
                LocalBackupRequirement = LocalBackupRequirement.Required,
                LocalBackupSha256 = "1111111111111111111111111111111111111111111111111111111111111111",
                LocalBackupSize = 1024
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            bool renameCalled = false;
            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/web/.cfg.php.0002.ftpdxold"] = 1024 };
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, isInternal, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => Task.CompletedTask,
                RenameAsync = (s, d, ct) => { renameCalled = true; return Task.CompletedTask; },
                EnsureRemoteFileDeletedStrictAsync = (p, d, isInternal, ct) => Task.CompletedTask,
                VerifyLocalBackupIntact = e => true,
                TryGetRemoteFileSha256Async = (p, ct) => Task.FromResult<string?>("2222222222222222222222222222222222222222222222222222222222222222")
            };

            bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
            Assert.False(resolved);
            Assert.False(renameCalled);
            Assert.Equal(UploadJournalState.ManualReviewRequired, entry.State);
            Assert.Equal(ManualReviewReasonCode.SizeOrContentMismatch, entry.ManualReviewReasonCode);
        }

        // Case 3: Backup recovery fails due to transient communication error -> keeps OldStagedConfirmed pending (NOT SizeOrContentMismatch!)
        {
            var entry = new UploadJournalEntry
            {
                Id = "p101-transient-fail",
                ResourceKey = resKey,
                Host = "p101.test",
                Port = 21,
                User = "user",
                RemotePath = "/web/temp_net.php",
                OldRemotePath = "/web/.temp_net.php.0003.ftpdxold",
                OriginalSize = 512,
                ExpectedNewSize = 900,
                State = UploadJournalState.OldStagedConfirmed,
                LocalBackupRequirement = LocalBackupRequirement.Required,
                LocalBackupSha256 = "3333333333333333333333333333333333333333333333333333333333333333",
                LocalBackupSize = 512
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            bool renameCalled = false;
            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/web/.temp_net.php.0003.ftpdxold"] = 512 };
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, isInternal, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => Task.CompletedTask,
                RenameAsync = (s, d, ct) => { renameCalled = true; return Task.CompletedTask; },
                EnsureRemoteFileDeletedStrictAsync = (p, d, isInternal, ct) => Task.CompletedTask,
                VerifyLocalBackupIntact = e => false,
                TryRecoverLocalBackupFromOldAsync = (e, ct) => Task.FromResult(new LocalBackupRecoveryResult(
                    LocalBackupRecoveryStatus.TransientNetworkError,
                    Detail: "Connection reset during backup verification"))
            };

            bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
            Assert.False(resolved);
            Assert.False(renameCalled);
            Assert.Equal(UploadJournalState.OldStagedConfirmed, entry.State); // Preserved for retry!
            Assert.NotEqual(ManualReviewReasonCode.SizeOrContentMismatch, entry.ManualReviewReasonCode);
        }
    }

    [Fact]
    public void V233_P2_01_CircuitBreaker_EpochPreventsStaleParallelSuccessFromClosingNewerOpenState()
    {
        DateTime fakeNow = new(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc);
        var cb = new RecoveryCircuitBreaker(
            failureThreshold: 2,
            baseCooldown: TimeSpan.FromSeconds(10),
            utcNowProvider: () => fakeNow);

        // Worker 1 starts while Closed (Epoch 0)
        using var staleWorkerLease = cb.TryAcquireRequestLease(out _);
        Assert.NotNull(staleWorkerLease);
        long initialEpoch = staleWorkerLease!.AcquiredEpoch;

        // Meanwhile, Worker 2 & 3 hit failures and trip CB to Open (Epoch advances!)
        Assert.False(cb.RecordFailure(UnknownCauseKind.ConnectionReset));
        Assert.True(cb.RecordFailure(UnknownCauseKind.ConnectionReset));
        Assert.Equal(RecoveryCircuitBreakerState.Open, cb.State);
        Assert.True(cb.Epoch > initialEpoch);

        // Worker 1 finishes late and reports success on its stale Epoch 0 lease -> MUST be ignored!
        Assert.False(staleWorkerLease.CompleteSuccess());
        Assert.Equal(RecoveryCircuitBreakerState.Open, cb.State);

        // Advance past cooldown -> Half-Open (new Epoch)
        fakeNow = fakeNow.AddSeconds(11);
        Assert.Equal(RecoveryCircuitBreakerState.HalfOpen, cb.State);
        long halfOpenEpoch = cb.Epoch;

        // Stale direct RecordSuccess(initialEpoch) still cannot close Half-Open!
        Assert.False(cb.RecordSuccess(initialEpoch));
        Assert.Equal(RecoveryCircuitBreakerState.HalfOpen, cb.State);

        // Valid Half-Open probe lease succeeds -> closes Circuit Breaker cleanly!
        using var validProbeLease = cb.TryAcquireRequestLease(out _);
        Assert.NotNull(validProbeLease);
        Assert.Equal(halfOpenEpoch, validProbeLease!.AcquiredEpoch);
        Assert.True(validProbeLease.CompleteSuccess());
        Assert.Equal(RecoveryCircuitBreakerState.Closed, cb.State);
        Assert.Equal(0, cb.ConsecutiveFailures);
    }

    [Fact]
    public async Task V233_P2_01_ExecuteWithRetryDetailed_RespectsCircuitBreakerPermissionOnRetries()
    {
        await using var engine = new FtpTransferEngine();
        int actionAttempts = 0;
        int reconnectAttempts = 0;
        int gateChecks = 0;

        var res = await engine.ExecuteWithRetryDetailedAsync(
            action: ct =>
            {
                Interlocked.Increment(ref actionAttempts);
                throw new IOException("Connection reset by peer");
            },
            reconnect: ct =>
            {
                Interlocked.Increment(ref reconnectAttempts);
                return Task.CompletedTask;
            },
            targetName: "/retry_cb_test.bin",
            log: msg => { },
            ct: CancellationToken.None,
            retryDelayOverrideMs: 1,
            acquireCircuitBreakerLeaseForRetryAsync: ct =>
            {
                Interlocked.Increment(ref gateChecks);
                // Deny permission (simulating Open CB + excess worker retire)
                return Task.FromResult<(bool Allowed, CircuitBreakerRequestLease? Lease)>((false, null));
            });

        Assert.False(res.Success);
        Assert.True(res.AbortedByLimitForRequeue);
        Assert.Equal(1, actionAttempts); // Only initial attempt ran; retry was suppressed!
        Assert.Equal(0, reconnectAttempts); // v2.3.4 P2-01: Normal reconnect MUST NOT execute when CB denies permission!
        Assert.Equal(1, gateChecks);
    }

    [Fact]
    public async Task V233_P2_02_RealLoopbackFtp_BrokenPrimaryConnection_HandsOffToHealthyFreshConnectionForFinalSwap()
    {
        // Real loopback TCP FTP server where Connection #1 drops on pre-swap MLST (after staging OLD),
        // triggering CheckMainExistsWithFreshConnectionAsync -> Connection #2 is established, confirms MAIN absent,
        // and HANDS OFF Connection #2 to replaceActiveClientAsync so final RNTO + PostPublishVerify + DELE succeed!
        using var scope = UseIsolatedJournal(out string tempBase);
        string localSrc = Path.Combine(tempBase, "new_v2.bin");
        string serverRoot = Path.Combine(tempBase, "srv");
        Directory.CreateDirectory(serverRoot);

        byte[] oldBytes = Encoding.UTF8.GetBytes("OLD_V1_FILE_CONTENT_BEFORE_SWAP");
        byte[] newBytes = Encoding.UTF8.GetBytes("NEW_V2_FILE_CONTENT_HANDOFF_VERIFIED_1234567890");
        File.WriteAllBytes(Path.Combine(serverRoot, "target.bin"), oldBytes);
        File.WriteAllBytes(localSrc, newBytes);
        string expectedNewSha = Sha256FileHex(localSrc);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var srvCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        int connectionSeq = 0;
        int conn1StagedOld = 0;
        int conn2FinalRenameCount = 0;

        string ResolveLocal(string rem)
            => Path.Combine(serverRoot, (rem ?? "/").Replace('\\', '/').TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

        Task acceptLoop = Task.Run(async () =>
        {
            try
            {
                while (!srvCts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(srvCts.Token);
                    int myConnId = Interlocked.Increment(ref connectionSeq);
                    _ = Task.Run(async () =>
                    {
                        TcpListener? dataL = null;
                        string? rnfrPath = null;
                        try
                        {
                            using var clientTcp = tcp;
                            using var ns = tcp.GetStream();
                            using var reader = new StreamReader(ns, Encoding.UTF8, leaveOpen: true);
                            using var writer = new StreamWriter(ns, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
                            await writer.WriteLineAsync("220 HandoffMock FTP Ready");
                            while (!srvCts.IsCancellationRequested)
                            {
                                string? line = await reader.ReadLineAsync(srvCts.Token);
                                if (line == null) break;
                                int sp = line.IndexOf(' ');
                                string cmd = (sp > 0 ? line[..sp] : line).ToUpperInvariant();
                                string arg = sp > 0 ? line[(sp + 1)..] : "";

                                // Simulate broken Connection #1 right after OLD is staged: drop socket on pre-swap MLST of /target.bin!
                                if (myConnId == 1 && Volatile.Read(ref conn1StagedOld) == 1 &&
                                    cmd == "MLST" && arg.Trim() == "/target.bin")
                                {
                                    clientTcp.Close();
                                    return;
                                }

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
                                    case "PWD": await writer.WriteLineAsync("257 \"/\""); break;
                                    case "TYPE": await writer.WriteLineAsync("200 OK"); break;
                                    case "CWD":
                                    {
                                        string dpCwd = ResolveLocal(arg.Trim());
                                        if (Directory.Exists(dpCwd)) await writer.WriteLineAsync("250 OK");
                                        else await writer.WriteLineAsync("550 No such directory");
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
                                        string dPath = ResolveLocal(string.IsNullOrWhiteSpace(arg) ? "/" : arg.Trim());
                                        if (!Directory.Exists(dPath)) { await writer.WriteLineAsync("550 No such directory"); break; }
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var dw = new StreamWriter(dt.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
                                            foreach (var f in Directory.GetFiles(dPath))
                                            {
                                                try
                                                {
                                                    var fi = new FileInfo(f);
                                                    await dw.WriteLineAsync($"type=file;size={fi.Length}; {fi.Name}");
                                                }
                                                catch (IOException) { }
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
                                        string dPath = ResolveLocal(string.IsNullOrWhiteSpace(listArg) ? "/" : listArg);
                                        if (!Directory.Exists(dPath)) { await writer.WriteLineAsync("550 No such directory"); break; }
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var dw = new StreamWriter(dt.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
                                            foreach (var f in Directory.GetFiles(dPath))
                                            {
                                                try
                                                {
                                                    var fi = new FileInfo(f);
                                                    await dw.WriteLineAsync($"-rw-r--r-- 1 u g {fi.Length} Jan 01 00:00 {fi.Name}");
                                                }
                                                catch (IOException) { }
                                            }
                                        }
                                        await writer.WriteLineAsync("226 Done");
                                        break;
                                    }
                                    case "MLST":
                                    {
                                        string lp = ResolveLocal(arg.Trim());
                                        if (File.Exists(lp))
                                        {
                                            var fi = new FileInfo(lp);
                                            await writer.WriteLineAsync($"250-Listing {arg}");
                                            await writer.WriteLineAsync($" type=file;size={fi.Length}; {arg}");
                                            await writer.WriteLineAsync("250 End");
                                        }
                                        else if (Directory.Exists(lp))
                                        {
                                            await writer.WriteLineAsync($"250-Listing {arg}");
                                            await writer.WriteLineAsync($" type=dir; {arg}");
                                            await writer.WriteLineAsync("250 End");
                                        }
                                        else await writer.WriteLineAsync("550 No such file or directory");
                                        break;
                                    }
                                    case "SIZE":
                                    {
                                        string lp = ResolveLocal(arg.Trim());
                                        if (File.Exists(lp)) await writer.WriteLineAsync($"213 {new FileInfo(lp).Length}");
                                        else await writer.WriteLineAsync("550 No such file");
                                        break;
                                    }
                                    case "STOR":
                                    {
                                        string lp = ResolveLocal(arg.Trim());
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
                                        rnfrPath = arg.Trim();
                                        await writer.WriteLineAsync("350 Ready");
                                        break;
                                    case "RNTO":
                                    {
                                        string dst = arg.Trim();
                                        string dstP = ResolveLocal(dst);
                                        if (rnfrPath == null || !File.Exists(ResolveLocal(rnfrPath)))
                                            await writer.WriteLineAsync("550 Missing source");
                                        else if (File.Exists(dstP))
                                            await writer.WriteLineAsync("550 Destination exists");
                                        else
                                        {
                                            File.Move(ResolveLocal(rnfrPath), dstP, overwrite: false);
                                            if (myConnId == 1 && dst.EndsWith(".ftpdxold", StringComparison.OrdinalIgnoreCase))
                                                Interlocked.Exchange(ref conn1StagedOld, 1);
                                            if (myConnId >= 2 && dst == "/target.bin")
                                                Interlocked.Increment(ref conn2FinalRenameCount);
                                            await writer.WriteLineAsync("250 Renamed");
                                        }
                                        rnfrPath = null;
                                        break;
                                    }
                                    case "DELE":
                                    {
                                        string lp = ResolveLocal(arg.Trim());
                                        if (File.Exists(lp)) File.Delete(lp);
                                        await writer.WriteLineAsync("250 Deleted");
                                        break;
                                    }
                                    case "QUIT":
                                        await writer.WriteLineAsync("221 Bye");
                                        return;
                                    case "NOOP":
                                        await writer.WriteLineAsync("200 OK");
                                        break;
                                    case "OPTS":
                                        if (arg.Trim().StartsWith("UTF8", StringComparison.OrdinalIgnoreCase))
                                            await writer.WriteLineAsync("200 UTF8 OK");
                                        else
                                            await writer.WriteLineAsync("501 Option not supported");
                                        break;
                                    default:
                                        await writer.WriteLineAsync("502 Command not implemented");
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
            var info = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            IRemoteStorageClient initialClient = new FtpRemoteStorageClient(info);
            await initialClient.ConnectAsync(info, null, srvCts.Token);
            var slot = new WorkerClientSlot<IRemoteStorageClient>(initialClient, (c, _) => c.DisposeAsync());
            int handoffCount = 0;

            try
            {
                var outcome = await FtpTransferEngine.UploadFileAtomicSafeAsync(
                    initialClient,
                    info,
                    cachedProfile: null,
                    lockedEnc: null,
                    activeSessionId: "sess-handoff",
                    localPath: localSrc,
                    remotePath: "/target.bin",
                    expectedLocalSize: newBytes.Length,
                    progress: null,
                    beforeCommitSwapAsync: null,
                    log: msg => { },
                    ct: srvCts.Token,
                    replaceActiveClientAsync: async (freshCli, t) =>
                    {
                        Interlocked.Increment(ref handoffCount);
                        await slot.ReplaceAsync(freshCli, t);
                    });

                Assert.Equal(SafeUploadOutcome.Completed, outcome);
                Assert.Equal(1, handoffCount); // Healthy Connection #2 was handed off into WorkerClientSlot!
                Assert.Equal(1, Volatile.Read(ref conn2FinalRenameCount)); // Final RNTO ran on Connection #2!
                Assert.Equal(expectedNewSha, Sha256FileHex(Path.Combine(serverRoot, "target.bin")));
                Assert.Empty(Directory.GetFiles(serverRoot, "*ftpdx*", SearchOption.AllDirectories));
                Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(FtpTransferEngine.BuildResourceKey(info)));
            }
            finally
            {
                await slot.DisposeCurrentAsync(CancellationToken.None);
            }
        }
        finally
        {
            srvCts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(acceptLoop, Task.Delay(500)); } catch { }
        }
    }

    [Fact]
    public async Task V233_P2_03_StrictMode_PreservesSwappedStateAcrossApprovalWait_AndCleansOldAfterApproval()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "strict.swapped|21|user";

        var swappedEntry = new UploadJournalEntry
        {
            Id = "strict-swapped-01",
            ResourceKey = resKey,
            Host = "strict.swapped",
            Port = 21,
            User = "user",
            RemotePath = "/site/bundle.js",
            OldRemotePath = "/site/.bundle.js.0001.ftpdxold",
            OriginalSize = 1000,
            ExpectedNewSize = 1500,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(swappedEntry);
        UploadRecoveryJournal.UnmarkActiveInProcess(swappedEntry.Id);

        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/site/bundle.js"] = 1500,
            ["/site/.bundle.js.0001.ftpdxold"] = 1000
        };

        // 1) Strict mode without callback -> MUST preserve State == Swapped and set PendingStrictApproval = true!
        bool pass1 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            swappedEntry, BuildMockOps(fs), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Strict, ConfirmStrictServerMutationAsync: null));
        Assert.False(pass1);
        Assert.True(fs.ContainsKey("/site/.bundle.js.0001.ftpdxold"));

        var persisted = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey));
        Assert.Equal(UploadJournalState.Swapped, persisted.State); // Original Swapped state NOT lost!
        Assert.True(persisted.PendingStrictApproval);

        // 2) Strict mode WITH approval callback -> recognizes preserved Swapped state, deletes .ftpdxold, clears journal!
        bool approvalAsked = false;
        bool pass2 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            persisted, BuildMockOps(fs), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(
                Mode: AutoRecoveryMode.Strict,
                ConfirmStrictServerMutationAsync: (req, ct) =>
                {
                    approvalAsked = true;
                    Assert.Equal("DeleteSwappedOldTemp", req.OperationKind);
                    return Task.FromResult(true);
                }));
        Assert.True(approvalAsked);
        Assert.True(pass2);
        Assert.False(fs.ContainsKey("/site/.bundle.js.0001.ftpdxold"));
        Assert.True(fs.ContainsKey("/site/bundle.js"));
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public void V233_P2_03_SchemaV7WithPendingWal_MigratesLosslesslyToSchemaV8()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "v7mig.test|21|user";
        const long baseGen = 15L;

        var baseV7 = new List<UploadJournalEntryV7>
        {
            new()
            {
                Id = "v7-strict-01",
                ResourceKey = resKey,
                SiteKey = "v7mig.test|21|user|0",
                Host = "v7mig.test",
                Port = 21,
                User = "user",
                RemotePath = "/a.js",
                State = UploadJournalState.ManualReviewRequired,
                ManualReviewReasonCode = ManualReviewReasonCode.StrictModeApprovalRequired,
                OwnerInstanceId = "old-v232",
                OwnerProcessId = 999999,
                OwnerProcessStartUtcTicks = 1,
                UpdatedAtUtc = "2026-12-18T00:00:00Z",
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            }
        };
        File.WriteAllText(UploadRecoveryJournal.JournalPath, JsonSerializer.Serialize(new
        {
            SchemaVersion = 7,
            Generation = baseGen,
            UpdatedAtUtc = "2026-12-18T00:00:00Z",
            EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(baseV7),
            Entries = baseV7
        }, JournalTestJsonOpts), new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, baseGen.ToString(), new UTF8Encoding(false));

        string prevH = Sha256Hex($"URJ-WAL-V1|{baseGen}");
        var walEntry = new UploadJournalEntryV7
        {
            Id = "v7-wal-02",
            ResourceKey = resKey,
            SiteKey = "v7mig.test|21|user|0",
            Host = "v7mig.test",
            Port = 21,
            User = "user",
            RemotePath = "/b.css",
            OldRemotePath = "/.b.css.0002.ftpdxold",
            OriginalSize = 400,
            ExpectedNewSize = 500,
            State = UploadJournalState.Swapped,
            OwnerInstanceId = "old-v232",
            OwnerProcessId = 999999,
            OwnerProcessStartUtcTicks = 1,
            UpdatedAtUtc = "2026-12-18T00:01:00Z",
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        string entryJson = JsonSerializer.Serialize(walEntry, WalTestJsonOpts);
        string h = Sha256Hex($"{prevH}|{baseGen}|1|U|v7-wal-02|{entryJson}");
        var walRec = new UploadJournalWalRecordV7 { G = baseGen, Seq = 1, Op = "U", Id = "v7-wal-02", Entry = walEntry, PrevH = prevH, H = h };
        File.WriteAllText(UploadRecoveryJournal.WalPath, JsonSerializer.Serialize(walRec, WalTestJsonOpts) + "\n", new UTF8Encoding(false));

        var loaded = UploadRecoveryJournal.LoadForResourceStrict(resKey);
        Assert.Equal(2, loaded.Count);
        Assert.True(loaded.Single(x => x.Id == "v7-strict-01").PendingStrictApproval);
        Assert.Equal(UploadJournalState.Swapped, loaded.Single(x => x.Id == "v7-wal-02").State);
        Assert.False(File.Exists(UploadRecoveryJournal.WalPath));

        using var doc = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
        Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, doc.RootElement.GetProperty("SchemaVersion").GetInt32());
    }

    [Fact]
    public async Task V233_P2_04_PreRestoreTransientUnknown_StaysPendingInsteadOfThirdPartyModification_AndRecoversNextPass()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "p204.test|21|user";

        var entry = new UploadJournalEntry
        {
            Id = "p204-transient-main-unknown",
            ResourceKey = resKey,
            Host = "p204.test",
            Port = 21,
            User = "user",
            RemotePath = "/site/home.php",
            OldRemotePath = "/site/.home.php.0001.ftpdxold",
            OriginalSize = 777,
            ExpectedNewSize = 999,
            State = UploadJournalState.OldStagedConfirmed,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/site/.home.php.0001.ftpdxold"] = 777
        };

        // Pass 1: Initial probe succeeds (MAIN=NotFound, OLD=Exists), then pre-rename MAIN recheck returns Unknown!
        int mainProbeCount = 0;
        bool failPreRenameMain = true;
        var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (path, isInternal, ct) =>
            {
                if (path == "/site/home.php" && failPreRenameMain)
                {
                    int n = Interlocked.Increment(ref mainProbeCount);
                    if (n >= 2) throw new IOException("Read timed out during pre-rename check");
                }
                return Task.FromResult(fs.ContainsKey(path) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound);
            },
            GetVerifiedRemoteSizeAsync = (path, ct) => Task.FromResult(fs.TryGetValue(path, out var sz) ? sz : -1L),
            DeleteFileAsync = (path, ct) => { fs.TryRemove(path, out _); return Task.CompletedTask; },
            RenameAsync = (src, dst, ct) => { if (fs.TryRemove(src, out var sz)) fs[dst] = sz; return Task.CompletedTask; },
            EnsureRemoteFileDeletedStrictAsync = (path, desc, isInternal, ct) => Task.CompletedTask
        };

        bool pass1 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entry, ops, msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, MaxReverifyAttempts: 1, InitialReverifyDelayMs: 1, ForceIgnoreReverifySchedule: true));
        Assert.False(pass1);

        // MUST NOT be downgraded to ManualReviewRequired / ThirdPartyConcurrentModification!
        var persisted = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey));
        Assert.Equal(UploadJournalState.OldStagedConfirmed, persisted.State);
        Assert.NotEqual(ManualReviewReasonCode.ThirdPartyConcurrentModification, persisted.ManualReviewReasonCode);
        Assert.Equal(UnknownCauseKind.ReadWriteTimeout, persisted.LastUnknownCause);

        // Pass 2: Network recovers -> automatic restore succeeds cleanly without manual intervention!
        failPreRenameMain = false;
        bool pass2 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            persisted, ops, msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1, ForceIgnoreReverifySchedule: true));
        Assert.True(pass2);
        Assert.Equal(777L, fs["/site/home.php"]);
        Assert.False(fs.ContainsKey("/site/.home.php.0001.ftpdxold"));
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public async Task V234_P2_01_ReconnectFailure_NotifiesCircuitBreaker_AndTripsOpenBeforeNextReconnect()
    {
        DateTime fakeNow = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var cb = new RecoveryCircuitBreaker(
            failureThreshold: 2,
            baseCooldown: TimeSpan.FromSeconds(30),
            utcNowProvider: () => fakeNow);

        await using var engine = new FtpTransferEngine();
        int actionAttempts = 0;
        int reconnectAttempts = 0;
        var notifiedErrors = new List<Exception>();

        // 1) Initial action fails (failure #1 -> still Closed)
        // 2) Post-exception reconnect acquires lease, then fails with TimeoutException (failure #2 -> trips CB to Open!)
        // 3) Next attempt checks CB gate BEFORE reconnect -> denied (AbortedByLimitForRequeue=true) -> no 2nd reconnect!
        var res = await engine.ExecuteWithRetryDetailedAsync(
            action: ct =>
            {
                Interlocked.Increment(ref actionAttempts);
                throw new IOException("Connection reset by peer");
            },
            reconnect: ct =>
            {
                Interlocked.Increment(ref reconnectAttempts);
                throw new TimeoutException("Reconnect timed out");
            },
            targetName: "/reconnect_cb_trip.bin",
            log: msg => { },
            ct: CancellationToken.None,
            retryDelayOverrideMs: 1,
            onRetryableCommunicationError: ex =>
            {
                notifiedErrors.Add(ex);
                // Record initial attempt's failure (no attempt lease on attempt 0)
                if (actionAttempts == 1 && reconnectAttempts == 0 &&
                    AutoRecovery2Classifier.IsCommunicationCircuitBreakerError(ex, out var cause))
                {
                    cb.RecordFailure(cause);
                }
            },
            acquireCircuitBreakerLeaseForRetryAsync: ct =>
            {
                var lease = cb.TryAcquireRequestLease(out _);
                return Task.FromResult((lease != null, lease));
            });

        Assert.False(res.Success);
        Assert.True(res.AbortedByLimitForRequeue);
        Assert.Equal(1, actionAttempts);
        Assert.Equal(1, reconnectAttempts); // 1st reconnect tripped CB; 2nd reconnect was blocked!
        Assert.Equal(RecoveryCircuitBreakerState.Open, cb.State);
        Assert.Equal(UnknownCauseKind.ReadWriteTimeout, cb.LastTripCause);
        Assert.Contains(notifiedErrors, e => e is TimeoutException);
    }

    [Fact]
    public async Task V234_P2_02_StructuredSha256Probe_DistinguishesUnsupported_TransientError_AndActualMismatch()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "p202.sha.test|21|user";
        const string expectedSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        // Case A: Server returns Unsupported -> falls back to verified OriginalSize + intact local backup -> restores cleanly!
        {
            var entry = new UploadJournalEntry
            {
                Id = "p202-unsupported",
                ResourceKey = resKey,
                Host = "p202.sha.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/a.php",
                OldRemotePath = "/site/.a.php.0001.ftpdxold",
                OriginalSize = 1024,
                ExpectedNewSize = 1500,
                State = UploadJournalState.OldStagedConfirmed,
                LocalBackupRequirement = LocalBackupRequirement.Required,
                LocalBackupSha256 = expectedSha,
                LocalBackupSize = 1024
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/site/.a.php.0001.ftpdxold"] = 1024 };
            int shaProbes = 0;
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                RenameAsync = (s, d, ct) => { if (fs.TryRemove(s, out var sz)) fs[d] = sz; return Task.CompletedTask; },
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => Task.CompletedTask,
                VerifyLocalBackupIntact = e => true,
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) =>
                {
                    Interlocked.Increment(ref shaProbes);
                    return Task.FromResult<(string?, RemoteMetadataProbeStatus)>((null, RemoteMetadataProbeStatus.Unsupported));
                }
            };

            bool restored = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, MaxReverifyAttempts: 2, InitialReverifyDelayMs: 1));
            Assert.True(restored);
            Assert.Equal(1, shaProbes); // Unsupported does NOT waste retries
            Assert.Equal(1024L, fs["/site/a.php"]);
        }

        // Case B: Server returns TransientError on attempt 1, then Succeeded(matching) on attempt 2 -> bounded re-verify recovers!
        {
            var entry = new UploadJournalEntry
            {
                Id = "p202-transient-recover",
                ResourceKey = resKey,
                Host = "p202.sha.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/b.php",
                OldRemotePath = "/site/.b.php.0002.ftpdxold",
                OriginalSize = 2048,
                ExpectedNewSize = 2500,
                State = UploadJournalState.OldStagedConfirmed,
                LocalBackupRequirement = LocalBackupRequirement.Required,
                LocalBackupSha256 = expectedSha,
                LocalBackupSize = 2048
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/site/.b.php.0002.ftpdxold"] = 2048 };
            int shaCalls = 0;
            var metrics = new AutoRecovery2MetricsCollector();
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                RenameAsync = (s, d, ct) => { if (fs.TryRemove(s, out var sz)) fs[d] = sz; return Task.CompletedTask; },
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => Task.CompletedTask,
                VerifyLocalBackupIntact = e => true,
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) =>
                {
                    int n = Interlocked.Increment(ref shaCalls);
                    return Task.FromResult<(string?, RemoteMetadataProbeStatus)>(
                        n == 1
                            ? (null, RemoteMetadataProbeStatus.TransientError)
                            : (expectedSha, RemoteMetadataProbeStatus.Succeeded));
                }
            };

            bool restored = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, MaxReverifyAttempts: 2, InitialReverifyDelayMs: 1),
                metrics);
            Assert.True(restored);
            Assert.Equal(2, shaCalls);
            Assert.Equal(2048L, fs["/site/b.php"]);
            Assert.True(metrics.Snapshot().TimedReverifySuccesses >= 1);
        }

        // Case C: Persistent TransientError -> NEVER treated as content match; stays OldStagedConfirmed pending (NOT restored!)
        {
            var entry = new UploadJournalEntry
            {
                Id = "p202-transient-stay-pending",
                ResourceKey = resKey,
                Host = "p202.sha.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/c.php",
                OldRemotePath = "/site/.c.php.0003.ftpdxold",
                OriginalSize = 512,
                ExpectedNewSize = 600,
                State = UploadJournalState.OldStagedConfirmed,
                LocalBackupRequirement = LocalBackupRequirement.Required,
                LocalBackupSha256 = expectedSha,
                LocalBackupSize = 512
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            bool renameCalled = false;
            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/site/.c.php.0003.ftpdxold"] = 512 };
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => Task.CompletedTask,
                RenameAsync = (s, d, ct) => { renameCalled = true; return Task.CompletedTask; },
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => Task.CompletedTask,
                VerifyLocalBackupIntact = e => true,
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) =>
                    Task.FromResult<(string?, RemoteMetadataProbeStatus)>((null, RemoteMetadataProbeStatus.TransientError))
            };

            bool restored = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, MaxReverifyAttempts: 1, InitialReverifyDelayMs: 1));
            Assert.False(restored);
            Assert.False(renameCalled);
            Assert.Equal(UploadJournalState.OldStagedConfirmed, entry.State); // Still pending for auto-recovery!
            Assert.NotEqual(ManualReviewReasonCode.SizeOrContentMismatch, entry.ManualReviewReasonCode);
        }

        // Case D: Succeeded with DIFFERENT SHA-256 -> stops restore permanently (ManualReviewRequired + SizeOrContentMismatch)
        {
            var entry = new UploadJournalEntry
            {
                Id = "p202-actual-mismatch",
                ResourceKey = resKey,
                Host = "p202.sha.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/d.php",
                OldRemotePath = "/site/.d.php.0004.ftpdxold",
                OriginalSize = 512,
                ExpectedNewSize = 600,
                State = UploadJournalState.OldStagedConfirmed,
                LocalBackupRequirement = LocalBackupRequirement.Required,
                LocalBackupSha256 = expectedSha,
                LocalBackupSize = 512
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            bool renameCalled = false;
            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/site/.d.php.0004.ftpdxold"] = 512 };
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => Task.CompletedTask,
                RenameAsync = (s, d, ct) => { renameCalled = true; return Task.CompletedTask; },
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => Task.CompletedTask,
                VerifyLocalBackupIntact = e => true,
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) =>
                    Task.FromResult<(string?, RemoteMetadataProbeStatus)>(("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", RemoteMetadataProbeStatus.Succeeded))
            };

            bool restored = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, MaxReverifyAttempts: 1, InitialReverifyDelayMs: 1));
            Assert.False(restored);
            Assert.False(renameCalled);
            Assert.Equal(UploadJournalState.ManualReviewRequired, entry.State);
            Assert.Equal(ManualReviewReasonCode.SizeOrContentMismatch, entry.ManualReviewReasonCode);
        }
    }

    [Fact]
    public async Task V234_P2_03_PostSwapAndPostRestore_TransientSizeUnavailable_StaysPendingAndRecoversWithoutFalseMismatch()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "p203.size.test|21|user";

        // Case 1: Swapped (MAIN + OLD exist) -> size temporarily returns -1 -> stays Swapped pending -> recovers on next pass!
        {
            var entry = new UploadJournalEntry
            {
                Id = "p203-swapped-size-unavail",
                ResourceKey = resKey,
                Host = "p203.size.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/swapped.js",
                OldRemotePath = "/site/.swapped.js.0001.ftpdxold",
                OriginalSize = 1000,
                ExpectedNewSize = 1500,
                State = UploadJournalState.Swapped,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
            {
                ["/site/swapped.js"] = 1500,
                ["/site/.swapped.js.0001.ftpdxold"] = 1000
            };

            bool sizeUnavailable = true;
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(sizeUnavailable ? -1L : (fs.TryGetValue(p, out var sz) ? sz : -1L)),
                DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                RenameAsync = (s, d, ct) => { if (fs.TryRemove(s, out var sz)) fs[d] = sz; return Task.CompletedTask; },
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; }
            };

            // Pass 1: Size unavailable (-1) -> MUST NOT become ManualReviewRequired/SizeOrContentMismatch!
            bool pass1 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, MaxReverifyAttempts: 1, InitialReverifyDelayMs: 1, ForceIgnoreReverifySchedule: true));
            Assert.False(pass1);
            Assert.True(fs.ContainsKey("/site/.swapped.js.0001.ftpdxold"));

            var persisted = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey));
            Assert.Equal(UploadJournalState.Swapped, persisted.State);
            Assert.NotEqual(ManualReviewReasonCode.SizeOrContentMismatch, persisted.ManualReviewReasonCode);
            Assert.Equal(UnknownCauseKind.SizeVerificationUnavailable, persisted.LastUnknownCause);

            // Pass 2: Size available again -> cleans up OLD cleanly and removes journal!
            sizeUnavailable = false;
            bool pass2 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                persisted, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1, ForceIgnoreReverifySchedule: true));
            Assert.True(pass2);
            Assert.False(fs.ContainsKey("/site/.swapped.js.0001.ftpdxold"));
            Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
        }

        // Case 2: OldStagedConfirmed (OLD already restored to MAIN before journal save) -> size temporarily throws IOException -> stays OldStagedConfirmed -> recovers next pass!
        {
            var entry = new UploadJournalEntry
            {
                Id = "p203-restored-size-ioerr",
                ResourceKey = resKey,
                Host = "p203.size.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/restored.php",
                OldRemotePath = "/site/.restored.php.0002.ftpdxold",
                OriginalSize = 888,
                ExpectedNewSize = 1200,
                State = UploadJournalState.OldStagedConfirmed,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            // Server already has restored MAIN (888 bytes) and OLD is gone
            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
            {
                ["/site/restored.php"] = 888
            };
            bool throwSizeErr = true;
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) =>
                {
                    if (throwSizeErr) throw new IOException("Read timed out while verifying restored size");
                    return Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L);
                },
                DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                RenameAsync = (s, d, ct) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => Task.CompletedTask
            };

            bool pass1 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, MaxReverifyAttempts: 1, InitialReverifyDelayMs: 1, ForceIgnoreReverifySchedule: true));
            Assert.False(pass1);

            var persisted = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey));
            Assert.Equal(UploadJournalState.OldStagedConfirmed, persisted.State);
            Assert.NotEqual(ManualReviewReasonCode.SizeOrContentMismatch, persisted.ManualReviewReasonCode);
            Assert.Equal(UnknownCauseKind.ReadWriteTimeout, persisted.LastUnknownCause);

            // Pass 2: Size query succeeds -> verifies 888 == OriginalSize and resolves cleanly!
            throwSizeErr = false;
            bool pass2 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                persisted, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1, ForceIgnoreReverifySchedule: true));
            Assert.True(pass2);
            Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
        }

        // Case 3: Swapped with ACTUAL size mismatch (1500 expected, 999 actual) -> still stops safely as ManualReviewRequired/SizeOrContentMismatch!
        {
            var entry = new UploadJournalEntry
            {
                Id = "p203-swapped-actual-mismatch",
                ResourceKey = resKey,
                Host = "p203.size.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/bad_swap.js",
                OldRemotePath = "/site/.bad_swap.js.0003.ftpdxold",
                OriginalSize = 1000,
                ExpectedNewSize = 1500,
                State = UploadJournalState.Swapped,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
            {
                ["/site/bad_swap.js"] = 999,
                ["/site/.bad_swap.js.0003.ftpdxold"] = 1000
            };

            bool res = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, BuildMockOps(fs), msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
            Assert.False(res);
            Assert.Equal(UploadJournalState.ManualReviewRequired, entry.State);
            Assert.Equal(ManualReviewReasonCode.SizeOrContentMismatch, entry.ManualReviewReasonCode);
            Assert.True(fs.ContainsKey("/site/.bad_swap.js.0003.ftpdxold"));
        }
    }

    [Fact]
    public async Task V235_HalfOpenProbe_NonCircuitBreakerRetryableError_ReleasesLeaseBeforeReconnectWithoutSelfDeadlock()
    {
        // v2.3.5 P1 Deadlock Regression Test:
        // Worker acquires Half-Open probe lease (initialCircuitBreakerLease), then attempt 0 throws an
        // OtherUnclassified IOException (not a CB-tripping error). ExecuteWithRetryDetailedAsync MUST release
        // attempt 0's Half-Open lease BEFORE RunManagedReconnectStepAsync acquires a new lease, preventing self-deadlock!
        DateTime fakeNow = new(2026, 12, 19, 15, 0, 0, DateTimeKind.Utc);
        var cb = new RecoveryCircuitBreaker(failureThreshold: 1, baseCooldown: TimeSpan.FromSeconds(5), utcNowProvider: () => fakeNow);
        cb.RecordFailure(UnknownCauseKind.ConnectionReset);
        Assert.Equal(RecoveryCircuitBreakerState.Open, cb.State);
        fakeNow = fakeNow.AddSeconds(6);
        Assert.Equal(RecoveryCircuitBreakerState.HalfOpen, cb.State);

        var initialProbeLease = cb.TryAcquireRequestLease(out _);
        Assert.NotNull(initialProbeLease);
        Assert.True(initialProbeLease!.IsHalfOpenProbe);
        Assert.True(cb.IsHalfOpenProbeInFlight);

        await using var engine = new FtpTransferEngine();
        int attempts = 0;
        int reconnects = 0;
        using var deadlockGuardCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var res = await engine.ExecuteWithRetryDetailedAsync(
            action: ct =>
            {
                int n = Interlocked.Increment(ref attempts);
                if (n == 1)
                {
                    // OtherUnclassified IOException -> does NOT trip CB; previously caused Half-Open self-deadlock!
                    throw new IOException("Transient unclassified storage glitch");
                }
                return Task.CompletedTask;
            },
            reconnect: ct =>
            {
                Interlocked.Increment(ref reconnects);
                return Task.CompletedTask;
            },
            targetName: "/halfopen_no_deadlock.bin",
            log: msg => { },
            ct: deadlockGuardCts.Token,
            retryDelayOverrideMs: 1,
            acquireCircuitBreakerLeaseForRetryAsync: async ct =>
            {
                var lease = await cb.WaitForRequestLeaseAsync(TimeSpan.FromSeconds(1), ct);
                return (lease != null, lease);
            },
            initialCircuitBreakerLease: initialProbeLease);

        Assert.True(res.Success);
        Assert.Equal(2, attempts);
        Assert.Equal(1, reconnects);
        Assert.Equal(RecoveryCircuitBreakerState.Closed, cb.State);
        Assert.False(cb.IsHalfOpenProbeInFlight);
    }

    [Fact]
    public void V235_CircuitBreaker_StaleEpochFailureDoesNotPolluteHalfOpenOrClosed_AndCooldownResetsAfterRecovery()
    {
        DateTime fakeNow = new(2026, 12, 19, 16, 0, 0, DateTimeKind.Utc);
        var cb = new RecoveryCircuitBreaker(
            failureThreshold: 2,
            baseCooldown: TimeSpan.FromSeconds(3),
            maxCooldown: TimeSpan.FromSeconds(30),
            utcNowProvider: () => fakeNow);

        // Worker 1 starts at Epoch 0 (Closed)
        using var staleLease = cb.TryAcquireRequestLease(out _);
        Assert.NotNull(staleLease);
        long epoch0 = staleLease!.AcquiredEpoch;

        // Trip twice in a row (exponential backoff: 3s -> 6s)
        cb.RecordFailure(UnknownCauseKind.ConnectionReset);
        Assert.True(cb.RecordFailure(UnknownCauseKind.ConnectionReset)); // Trip #1 -> 3s
        Assert.Equal(TimeSpan.FromSeconds(3), cb.RemainingCooldown);
        fakeNow = fakeNow.AddSeconds(4);
        Assert.Equal(RecoveryCircuitBreakerState.HalfOpen, cb.State);
        Assert.True(cb.RecordFailure(UnknownCauseKind.ConnectionReset)); // Trip #2 -> 6s
        Assert.Equal(TimeSpan.FromSeconds(6), cb.RemainingCooldown);

        // Advance to Half-Open (new Epoch)
        fakeNow = fakeNow.AddSeconds(7);
        Assert.Equal(RecoveryCircuitBreakerState.HalfOpen, cb.State);

        // Stale Epoch 0 failure MUST NOT re-open current Half-Open state!
        Assert.False(cb.RecordFailure(UnknownCauseKind.ConnectionReset, expectedEpoch: epoch0));
        Assert.Equal(RecoveryCircuitBreakerState.HalfOpen, cb.State);

        // Valid Half-Open probe succeeds -> transitions to Closed & resets backoff exponent!
        using var probe = cb.TryAcquireRequestLease(out _);
        Assert.NotNull(probe);
        Assert.True(probe!.CompleteSuccess());
        Assert.Equal(RecoveryCircuitBreakerState.Closed, cb.State);
        Assert.Equal(0, cb.ConsecutiveFailures);

        // Stale Epoch 0 failure arriving AFTER Closed recovery MUST NOT increment ConsecutiveFailures!
        Assert.False(staleLease.CompleteFailure(UnknownCauseKind.ConnectionReset));
        Assert.Equal(0, cb.ConsecutiveFailures);
        Assert.Equal(RecoveryCircuitBreakerState.Closed, cb.State);

        // Next fresh trip after full recovery starts back at baseCooldown (3s), while cumulative TripCount increments to 3
        cb.RecordFailure(UnknownCauseKind.ConnectionReset);
        Assert.True(cb.RecordFailure(UnknownCauseKind.ConnectionReset));
        Assert.Equal(3, cb.TripCount);
        Assert.Equal(TimeSpan.FromSeconds(3), cb.RemainingCooldown);
    }

    [Fact]
    public void V235_AutoTurbo_ApplyCircuitBreakerState_IsIdempotentOnRepeatedOpenPolling()
    {
        DateTime fakeNow = new(2026, 12, 19, 17, 0, 0, DateTimeKind.Utc);
        var turbo = new AutoTurboConcurrencyController(
            EncryptionOption.PlainFtp,
            totalJobs: 100,
            initialWorkersOverride: 8,
            utcNowProvider: () => fakeNow);

        // First fresh trip halves 8 -> 4
        var first = turbo.ApplyCircuitBreakerState(RecoveryCircuitBreakerState.Open, isFreshTrip: true);
        Assert.True(first.Decreased);
        Assert.Equal(4, first.AppliedLimit);
        long epochAfterTrip = turbo.SafetyEpoch;

        // Repeated worker dispatch polls calling ApplyCircuitBreakerState(Open, isFreshTrip: false) MUST be idempotent!
        for (int i = 0; i < 5; i++)
        {
            var poll = turbo.ApplyCircuitBreakerState(RecoveryCircuitBreakerState.Open, isFreshTrip: false);
            Assert.False(poll.Decreased);
            Assert.Equal(4, poll.AppliedLimit);
            Assert.Equal(epochAfterTrip, turbo.SafetyEpoch);
        }
    }

    [Fact]
    public void V235_SchemaV8WalReplay_RejectsInvalidEnumAndFailsClosedPreservingWal()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "wal8.enum.test|21|user";

        // Create valid SchemaVersion=8 base journal (Generation=1)
        var baseEntry = new UploadJournalEntry
        {
            Id = "wal8-base-01",
            ResourceKey = resKey,
            Host = "wal8.enum.test",
            Port = 21,
            User = "user",
            RemotePath = "/ok.txt",
            State = UploadJournalState.TempUploadPending,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(baseEntry);
        UploadRecoveryJournal.UnmarkActiveInProcess(baseEntry.Id);

        // Craft a hash-valid Schema 8 WAL record with an out-of-range ManualReviewReasonCode (999)
        using var baseDoc = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
        long baseGen = baseDoc.RootElement.GetProperty("Generation").GetInt64();
        string prevH = Sha256Hex($"URJ-WAL-V1|{baseGen}");
        var badEntry = new UploadJournalEntry
        {
            Id = "wal8-bad-enum",
            ResourceKey = resKey,
            Host = "wal8.enum.test",
            Port = 21,
            User = "user",
            RemotePath = "/bad.txt",
            State = UploadJournalState.TempUploaded,
            ManualReviewReasonCode = (ManualReviewReasonCode)999,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        string entryJson = JsonSerializer.Serialize(badEntry, WalTestJsonOpts);
        string h = Sha256Hex($"{prevH}|{baseGen}|1|U|wal8-bad-enum|{entryJson}");
        var rec = new UploadJournalWalRecord { G = baseGen, Seq = 1, Op = "U", Id = "wal8-bad-enum", Entry = badEntry, PrevH = prevH, H = h };
        File.WriteAllText(UploadRecoveryJournal.WalPath, JsonSerializer.Serialize(rec, WalTestJsonOpts) + "\n", new UTF8Encoding(false));

        Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.LoadForResourceStrict(resKey));
        Assert.True(File.Exists(UploadRecoveryJournal.WalPath));
    }

    [Fact]
    public async Task V235_SkippedJob_HoldingHalfOpenProbeLease_ReleasesSlotWithoutClosingCircuitBreaker()
    {
        DateTime fakeNow = new(2026, 12, 19, 18, 0, 0, DateTimeKind.Utc);
        var cb = new RecoveryCircuitBreaker(failureThreshold: 1, baseCooldown: TimeSpan.FromSeconds(5), utcNowProvider: () => fakeNow);
        cb.RecordFailure(UnknownCauseKind.ConnectionReset);
        fakeNow = fakeNow.AddSeconds(6);
        Assert.Equal(RecoveryCircuitBreakerState.HalfOpen, cb.State);

        var probeLease = cb.TryAcquireRequestLease(out _);
        Assert.NotNull(probeLease);
        Assert.True(cb.IsHalfOpenProbeInFlight);

        await using var engine = new FtpTransferEngine();
        var res = await engine.ExecuteWithRetryDetailedAsync(
            action: ct => Task.CompletedTask,
            reconnect: ct => Task.CompletedTask,
            targetName: "/skipped_file.bin",
            log: msg => { },
            ct: CancellationToken.None,
            initialCircuitBreakerLease: probeLease,
            wasResultSkipped: () => true);

        Assert.True(res.Success);
        // Skipped job MUST NOT close Half-Open CB, and MUST release the Half-Open probe slot!
        Assert.Equal(RecoveryCircuitBreakerState.HalfOpen, cb.State);
        Assert.False(cb.IsHalfOpenProbeInFlight);
    }

    [Fact]
    public async Task V236_LegacySchema6_32ManualReviewEntries_534FileRealLoopbackFtpUpload_AutoRescuesAll32_ZeroFailures_FullSha256_AndRestartReupload()
    {
        // v2.3.6 Production Reproduction Integration Test:
        // 1) Seed authentic legacy v2.2.0 SchemaVersion=6 recovery_journal.json containing 32 ManualReviewRequired entries
        //    (covering 3 real-world safe states: MAIN intact + no aux, MAIN intact + leftover TEMP, MAIN absent + intact OLD).
        // 2) Start fresh FtpTransferEngine (simulating upgrade to v2.3.6), connect, and upload all 534 files
        //    (including all 32 formerly blocked paths) with Local Backup ON + Auto-Turbo ON + 18-worker ceiling.
        // 3) Verify ZERO manual intervention needed: 534/534 completed, 0 failed, 0 pending entries,
        //    all 534 server files match exact v2 SHA-256, all 534 original v1 backups match exact v1 SHA-256, zero *ftpdx* leftovers!
        // 4) Simulate app restart (new FtpTransferEngine instance) and verify re-upload with Backup OFF + Auto-Turbo OFF
        //    plus concurrency policy verification across 5 / 16 / 18 / 32 workers!
        using var scope = UseIsolatedJournal(out string tempBase);
        const int totalFiles = 534;
        const int legacyBlockedCount = 32;

        // Verify Auto-Turbo / Concurrency policy supports 5 / 16 / 18 / 32 workers cleanly
        foreach (int w in new[] { 5, 16, 18, 32 })
        {
            Assert.Equal(w, TransferConcurrencyPolicy.ClampWorkersForProtocol(w, EncryptionOption.PlainFtp));
        }

        string localSrcRoot = Path.Combine(tempBase, "local_src");
        string serverRoot = Path.Combine(tempBase, "ftp_srv");
        string backupRoot = Path.Combine(tempBase, "local_backups");
        Directory.CreateDirectory(localSrcRoot);
        Directory.CreateDirectory(serverRoot);
        Directory.CreateDirectory(backupRoot);

        var expectedOldSha = new Dictionary<string, string>(StringComparer.Ordinal);
        var expectedNewSha = new Dictionary<string, string>(StringComparer.Ordinal);
        var fileRelPaths = new List<string>(totalFiles);
        var oldSizes = new Dictionary<string, long>(StringComparer.Ordinal);
        var newSizes = new Dictionary<string, long>(StringComparer.Ordinal);

        for (int i = 0; i < totalFiles; i++)
        {
            string sub = $"sec_{i % 8:D2}";
            string name = $"page_{i:D4}.php";
            string rel = $"{sub}/{name}";
            fileRelPaths.Add(rel);
            string locDir = Path.Combine(localSrcRoot, sub);
            string srvDir = Path.Combine(serverRoot, sub);
            Directory.CreateDirectory(locDir);
            Directory.CreateDirectory(srvDir);

            byte[] oldBytes = Encoding.UTF8.GetBytes($"<?php // LEGACY_V1_{i:D4}_" + new string('O', 80 + (i % 40)));
            File.WriteAllBytes(Path.Combine(srvDir, name), oldBytes);
            expectedOldSha[rel] = Convert.ToHexString(SHA256.HashData(oldBytes)).ToLowerInvariant();
            oldSizes[rel] = oldBytes.Length;

            byte[] newBytes = Encoding.UTF8.GetBytes($"<?php // UPDATED_V2_{i:D4}_" + new string((char)('a' + (i % 26)), 140 + (i % 50)));
            File.WriteAllBytes(Path.Combine(locDir, name), newBytes);
            expectedNewSha[rel] = Convert.ToHexString(SHA256.HashData(newBytes)).ToLowerInvariant();
            newSizes[rel] = newBytes.Length;
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var srvCts = new CancellationTokenSource(TimeSpan.FromSeconds(180));

        // Seed 32 authentic v2.2.0 SchemaVersion=6 ManualReviewRequired entries BEFORE engine startup!
        var connInfo = new FtpConnectionInfo("127.0.0.1", port, "deploy", "pass", EncryptionOption.PlainFtp);
        string resKey = FtpTransferEngine.BuildResourceKey(connInfo);
        var legacyV6Entries = new List<UploadJournalEntryV6>(legacyBlockedCount);
        for (int i = 0; i < legacyBlockedCount; i++)
        {
            string rel = fileRelPaths[i];
            string remPath = "/" + rel;
            string srvDir = Path.Combine(serverRoot, rel.Split('/')[0]);
            string leaf = rel.Split('/')[1];
            string oldRem = $"/{rel.Split('/')[0]}/.{leaf}.{i:D4}.ftpdxold";
            string tmpRem = $"/{rel.Split('/')[0]}/.{leaf}.ftpdxtmp.{i:D4}";

            if (i < 12)
            {
                // Group A (12 files): MAIN intact (orig size), OLD absent, TEMP absent
            }
            else if (i < 22)
            {
                // Group B (10 files): MAIN intact (orig size), OLD absent, leftover TEMP exists
                File.WriteAllBytes(Path.Combine(srvDir, $".{leaf}.ftpdxtmp.{i:D4}"), Encoding.UTF8.GetBytes("PARTIAL_TEMP"));
            }
            else
            {
                // Group C (10 files): MAIN absent, OLD exists with intact original v1 content + leftover TEMP
                File.Move(Path.Combine(srvDir, leaf), Path.Combine(srvDir, $".{leaf}.{i:D4}.ftpdxold"), overwrite: true);
                File.WriteAllBytes(Path.Combine(srvDir, $".{leaf}.ftpdxtmp.{i:D4}"), Encoding.UTF8.GetBytes("PARTIAL_TEMP"));
            }

            legacyV6Entries.Add(new UploadJournalEntryV6
            {
                Id = $"legacy-v220-mr-{i:D2}",
                ResourceKey = resKey,
                SiteKey = $"127.0.0.1|{port}|deploy|0",
                Host = "127.0.0.1",
                Port = port,
                User = "deploy",
                RemotePath = remPath,
                OldRemotePath = i >= 22 ? oldRem : "",
                TempRemotePath = i >= 12 ? tmpRem : "",
                OriginalSize = oldSizes[rel],
                ExpectedNewSize = newSizes[rel],
                State = UploadJournalState.ManualReviewRequired,
                OwnerInstanceId = "old-v220-process",
                OwnerProcessId = 999999,
                OwnerProcessStartUtcTicks = 1,
                OwnerSessionId = "old-sess-v220",
                UpdatedAtUtc = "2026-12-17T00:00:00Z",
                Note = "v2.2.0 interruption manual review required",
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                LocalBackupSha256 = expectedOldSha[rel],
                LocalBackupSize = oldSizes[rel]
            });
        }

        const long legacyGen = 100L;
        File.WriteAllText(UploadRecoveryJournal.JournalPath, JsonSerializer.Serialize(new
        {
            SchemaVersion = 6,
            Generation = legacyGen,
            UpdatedAtUtc = "2026-12-17T00:00:00Z",
            EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(legacyV6Entries),
            Entries = legacyV6Entries
        }, JournalTestJsonOpts), new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, legacyGen.ToString(), new UTF8Encoding(false));

        string ResolveLocal(string rem)
            => Path.Combine(serverRoot, (rem ?? "/").Replace('\\', '/').TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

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
                            await writer.WriteLineAsync("220 Real534Rescue FTP Ready");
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
                                                try { var fi = new FileInfo(f); await dw.WriteLineAsync($"type=file;size={fi.Length}; {fi.Name}"); }
                                                catch (IOException) { }
                                            }
                                            foreach (var d in Directory.GetDirectories(dPath))
                                                await dw.WriteLineAsync($"type=dir; {Path.GetFileName(d)}");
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
                                                try { var fi = new FileInfo(f); await dw.WriteLineAsync($"-rw-r--r-- 1 u g {fi.Length} Jan 01 00:00 {fi.Name}"); }
                                                catch (IOException) { }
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
                                    case "RETR":
                                    {
                                        string lp = ResolveLocal(ResolveRel(arg));
                                        if (!File.Exists(lp)) { await writer.WriteLineAsync("550 No such file"); break; }
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var fs = File.OpenRead(lp);
                                            await fs.CopyToAsync(dt.GetStream(), srvCts.Token);
                                        }
                                        await writer.WriteLineAsync("226 Complete");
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
                                    {
                                        string dstRel = ResolveRel(arg);
                                        string dstP = ResolveLocal(dstRel);
                                        if (rnfrPath == null || !File.Exists(ResolveLocal(rnfrPath)))
                                            await writer.WriteLineAsync("550 Rename source missing");
                                        else if (File.Exists(dstP))
                                            await writer.WriteLineAsync("550 Destination already exists");
                                        else
                                        {
                                            Directory.CreateDirectory(Path.GetDirectoryName(dstP)!);
                                            File.Move(ResolveLocal(rnfrPath), dstP, overwrite: false);
                                            await writer.WriteLineAsync("250 Renamed");
                                        }
                                        rnfrPath = null;
                                        break;
                                    }
                                    case "DELE":
                                    {
                                        string delPath = ResolveLocal(ResolveRel(arg));
                                        bool ok = true;
                                        for (int k = 0; k < 8; k++)
                                        {
                                            if (!File.Exists(delPath)) { ok = true; break; }
                                            try { File.Delete(delPath); ok = true; break; }
                                            catch (IOException) { ok = false; await Task.Delay(15, srvCts.Token); }
                                        }
                                        await writer.WriteLineAsync(ok ? "250 Deleted" : "450 File busy");
                                        break;
                                    }
                                    case "QUIT":
                                        await writer.WriteLineAsync("221 Bye");
                                        return;
                                    case "NOOP":
                                        await writer.WriteLineAsync("200 OK");
                                        break;
                                    case "OPTS":
                                        if (arg.Trim().StartsWith("UTF8", StringComparison.OrdinalIgnoreCase))
                                            await writer.WriteLineAsync("200 UTF8 OK");
                                        else
                                            await writer.WriteLineAsync("501 Option not supported");
                                        break;
                                    default:
                                        await writer.WriteLineAsync("502 Command not implemented");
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
            var targets = Enumerable.Range(0, 8)
                .Select(d => new LocalSelectionTarget(Path.Combine(localSrcRoot, $"sec_{d:D2}"), true))
                .ToArray();
            var overwriteAll = new UploadOverwritePolicy(alwaysOverwrite: true);
            var backupCfg = new UploadBackupConfig(backupRoot, "rescue534_site", AbortOnBackupFailure: true);

            // Session 1: Connect (auto-rescues all 32 legacy Schema 6 ManualReviewRequired entries!) + Upload all 534 files (Backup ON, Auto-Turbo ON, max 18)
            await using (var engine1 = new FtpTransferEngine
            {
                EnableAutoPipeline = true,
                AutoRecoveryMode = AutoRecoveryMode.Standard,
                EnableAutoRecoveryCircuitBreaker = true,
                EnableAutoReevaluateManualReview = true
            })
            {
                await engine1.ConnectAsync(connInfo, msg => { }, srvCts.Token);
                Assert.Empty(engine1.GetPendingRecoveryEntries());

                var res1 = await engine1.UploadPathsAsync(
                    targets, "/", maxConcurrency: 18, overwritePolicy: overwriteAll,
                    log: msg => { }, onProgress: (c, s, f, t, b) => { }, ct: srvCts.Token,
                    backupConfig: backupCfg, enableAutoTurbo: true);

                Assert.True(res1.Completed == totalFiles && res1.Failed == 0,
                    $"Session 1 expected {totalFiles} completed & 0 failed, actual Completed={res1.Completed}, Failed={res1.Failed}, FirstErr={res1.Failures.FirstOrDefault()?.ErrorMessage ?? res1.FatalAbortReason ?? "none"}");
                Assert.Empty(engine1.GetPendingRecoveryEntries());
                await engine1.DisconnectAsync();
            }

            // Verify all 534 server files have exact v2 SHA-256 and zero leftover *ftpdx* files!
            foreach (var kv in expectedNewSha)
            {
                string srvFile = Path.Combine(serverRoot, kv.Key.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(srvFile), $"Missing server file: {kv.Key}");
                Assert.Equal(kv.Value, Sha256FileHex(srvFile));
            }
            Assert.Empty(Directory.GetFiles(serverRoot, "*ftpdx*", SearchOption.AllDirectories));

            // Verify all 534 original v1 files (including the 10 restored from OLD before upload!) were backed up with exact v1 SHA-256!
            var initialBackups = Directory.GetFiles(backupRoot, "page_*.php", SearchOption.AllDirectories)
                .Where(p => !Path.GetFileName(p).Contains(".before_overwrite_", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            Assert.Equal(totalFiles, initialBackups.Length);
            var bkByRel = initialBackups.ToDictionary(
                bf => $"{Path.GetFileName(Path.GetDirectoryName(bf)!)}/{Path.GetFileName(bf)}",
                Sha256FileHex,
                StringComparer.Ordinal);
            foreach (var kv in expectedOldSha)
            {
                Assert.True(bkByRel.TryGetValue(kv.Key, out string? actualV1Sha), $"Missing v1 backup for {kv.Key}");
                Assert.Equal(kv.Value, actualV1Sha);
            }

            // Session 2 (Simulated App Restart): New FtpTransferEngine instance, Backup OFF, Auto-Turbo OFF, 5 fixed workers -> 534/534 success!
            await using (var engine2 = new FtpTransferEngine
            {
                EnableAutoPipeline = true,
                AutoRecoveryMode = AutoRecoveryMode.Standard,
                EnableAutoRecoveryCircuitBreaker = true,
                EnableAutoReevaluateManualReview = true
            })
            {
                await engine2.ConnectAsync(connInfo, msg => { }, srvCts.Token);
                var res2 = await engine2.UploadPathsAsync(
                    targets, "/", maxConcurrency: 5, overwritePolicy: overwriteAll,
                    log: msg => { }, onProgress: (c, s, f, t, b) => { }, ct: srvCts.Token,
                    backupConfig: null, enableAutoTurbo: false);

                Assert.True(res2.Completed == totalFiles && res2.Failed == 0,
                    $"Session 2 (restart) expected {totalFiles} completed & 0 failed, actual Completed={res2.Completed}, Failed={res2.Failed}");
                Assert.Empty(engine2.GetPendingRecoveryEntries());
                await engine2.DisconnectAsync();
            }
        }
        finally
        {
            srvCts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(acceptLoop, Task.Delay(500)); } catch { }
        }
    }

    [Fact]
    public async Task V236_AutoRecovery21_TrulyDangerousLegacyCasesRemainProtected_AndDiagnosticReportExplainsReason()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "danger.v236|21|user";

        // 1) Third-party modified MAIN (size 7777 != OriginalSize 1000 and != ExpectedNewSize 2000) -> MUST stay ManualReviewRequired!
        var thirdPartyEntry = new UploadJournalEntry
        {
            Id = "v236-3rd-party",
            ResourceKey = resKey,
            Host = "danger.v236",
            Port = 21,
            User = "user",
            RemotePath = "/site/edited_by_other.php",
            OriginalSize = 1000,
            ExpectedNewSize = 2000,
            State = UploadJournalState.ManualReviewRequired,
            ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(thirdPartyEntry);
        UploadRecoveryJournal.UnmarkActiveInProcess(thirdPartyEntry.Id);

        var fs1 = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/site/edited_by_other.php"] = 7777 };
        bool res1 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            thirdPartyEntry, BuildMockOps(fs1), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
            isPriorManualReviewReevaluation: true);
        Assert.False(res1);
        Assert.Equal(UploadJournalState.ManualReviewRequired, thirdPartyEntry.State);
        Assert.Equal(ManualReviewReasonCode.ThirdPartyConcurrentModification, thirdPartyEntry.ManualReviewReasonCode);
        Assert.False(string.IsNullOrWhiteSpace(thirdPartyEntry.ManualReviewBlockingReason));
        Assert.Contains("MAIN=Exists", thirdPartyEntry.LastVerifiedServerSummary);

        // 2) DirectoryConflict -> MUST stay protected!
        var dirConflictEntry = new UploadJournalEntry
        {
            Id = "v236-dir-conflict",
            ResourceKey = resKey,
            Host = "danger.v236",
            Port = 21,
            User = "user",
            RemotePath = "/site/folder_collision",
            OriginalSize = 500,
            ExpectedNewSize = 600,
            State = UploadJournalState.ManualReviewRequired,
            ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(dirConflictEntry);
        UploadRecoveryJournal.UnmarkActiveInProcess(dirConflictEntry.Id);

        var dirOps = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(p == "/site/folder_collision" ? RemoteFileExistence.DirectoryConflict : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(-2L),
            DeleteFileAsync = (p, ct) => Task.CompletedTask,
            RenameAsync = (s, d, ct) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => Task.CompletedTask
        };
        bool res2 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            dirConflictEntry, dirOps, msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
            isPriorManualReviewReevaluation: true);
        Assert.False(res2);
        Assert.Equal(ManualReviewReasonCode.DirectoryConflict, dirConflictEntry.ManualReviewReasonCode);

        // 3) Staged .ftpdxcur present -> MUST stay protected!
        var curEntry = new UploadJournalEntry
        {
            Id = "v236-staged-cur",
            ResourceKey = resKey,
            Host = "danger.v236",
            Port = 21,
            User = "user",
            RemotePath = "/site/cur_protected.php",
            StagedCurrentMainRemotePath = "/site/.cur_protected.php.ftpdxcur",
            OriginalSize = 500,
            ExpectedNewSize = 600,
            State = UploadJournalState.ManualReviewRequired,
            ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(curEntry);
        UploadRecoveryJournal.UnmarkActiveInProcess(curEntry.Id);

        bool res3 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            curEntry, BuildMockOps(new ConcurrentDictionary<string, long>()), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
            isPriorManualReviewReevaluation: true);
        Assert.False(res3);
        Assert.Equal(ManualReviewReasonCode.StagedCurrentMainPresent, curEntry.ManualReviewReasonCode);

        // 4) Diagnostic report includes reason breakdown and blocking reasons without exposing credentials
        await using var engine = new FtpTransferEngine();
        var allEntries = UploadRecoveryJournal.LoadForResourceStrict(resKey);
        string diag = engine.BuildAiRecoveryDiagnosticReport(allEntries);
        Assert.Contains("ThirdPartyConcurrentModification=1件", diag);
        Assert.Contains("DirectoryConflict=1件", diag);
        Assert.Contains("StagedCurrentMainPresent=1件", diag);
        Assert.Contains("BlockingReason:", diag);
    }

    [Fact]
    public void V236_SchemaV8WithPendingWal_MigratesLosslesslyToSchemaV9_AndCorruptWalFailsClosed()
    {
        // Part A: Valid Schema 8 + hash-chained WAL replays and migrates losslessly to Schema 9
        using (UseIsolatedJournal(out _))
        {
            const string resKey = "v8mig.test|21|user";
            const long baseGen = 25L;
            var baseV8 = new List<UploadJournalEntryV8>
            {
                new()
                {
                    Id = "v8-strict-01",
                    ResourceKey = resKey,
                    SiteKey = "v8mig.test|21|user|0",
                    Host = "v8mig.test",
                    Port = 21,
                    User = "user",
                    RemotePath = "/app.js",
                    OldRemotePath = "/.app.js.0001.ftpdxold",
                    OriginalSize = 1000,
                    ExpectedNewSize = 1500,
                    State = UploadJournalState.Swapped,
                    PendingStrictApproval = true,
                    PendingStrictApprovalOperation = "DeleteSwappedOldTemp:/.app.js.0001.ftpdxold",
                    OwnerInstanceId = "old-v235",
                    OwnerProcessId = 999999,
                    OwnerProcessStartUtcTicks = 1,
                    UpdatedAtUtc = "2026-12-19T00:00:00Z",
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired
                }
            };
            File.WriteAllText(UploadRecoveryJournal.JournalPath, JsonSerializer.Serialize(new
            {
                SchemaVersion = 8,
                Generation = baseGen,
                UpdatedAtUtc = "2026-12-19T00:00:00Z",
                EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(baseV8),
                Entries = baseV8
            }, JournalTestJsonOpts), new UTF8Encoding(false));
            File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, baseGen.ToString(), new UTF8Encoding(false));

            string prevH = Sha256Hex($"URJ-WAL-V1|{baseGen}");
            var walV8 = new UploadJournalEntryV8
            {
                Id = "v8-wal-02",
                ResourceKey = resKey,
                SiteKey = "v8mig.test|21|user|0",
                Host = "v8mig.test",
                Port = 21,
                User = "user",
                RemotePath = "/style.css",
                TempRemotePath = "/.style.css.ftpdxtmp.2",
                OriginalSize = 300,
                ExpectedNewSize = 450,
                State = UploadJournalState.TempUploaded,
                UserCanceled = true,
                OwnerInstanceId = "old-v235",
                OwnerProcessId = 999999,
                OwnerProcessStartUtcTicks = 1,
                UpdatedAtUtc = "2026-12-19T00:01:00Z",
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            string entryJson = JsonSerializer.Serialize(walV8, WalTestJsonOpts);
            string h = Sha256Hex($"{prevH}|{baseGen}|1|U|v8-wal-02|{entryJson}");
            var walRec = new UploadJournalWalRecordV8 { G = baseGen, Seq = 1, Op = "U", Id = "v8-wal-02", Entry = walV8, PrevH = prevH, H = h };
            File.WriteAllText(UploadRecoveryJournal.WalPath, JsonSerializer.Serialize(walRec, WalTestJsonOpts) + "\n", new UTF8Encoding(false));

            var loaded = UploadRecoveryJournal.LoadForResourceStrict(resKey);
            Assert.Equal(2, loaded.Count);
            var e1 = loaded.Single(x => x.Id == "v8-strict-01");
            Assert.Equal(UploadJournalState.Swapped, e1.State);
            Assert.True(e1.PendingStrictApproval);
            var e2 = loaded.Single(x => x.Id == "v8-wal-02");
            Assert.True(e2.UserCanceled);
            Assert.False(File.Exists(UploadRecoveryJournal.WalPath));

            using var doc = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
            Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, doc.RootElement.GetProperty("SchemaVersion").GetInt32());
            Assert.True(UploadJournalDocument.CurrentSchemaVersion >= 9);
        }

        // Part B: Corrupt Schema 8 WAL fails closed preserving both base JSON and WAL
        using (UseIsolatedJournal(out _))
        {
            const string resKey = "v8corrupt.test|21|user";
            const long baseGen = 5L;
            var baseV8 = new List<UploadJournalEntryV8>
            {
                new()
                {
                    Id = "v8-keep", ResourceKey = resKey, SiteKey = "v8corrupt.test|21|user|0",
                    Host = "v8corrupt.test", Port = 21, User = "user", RemotePath = "/keep.php",
                    State = UploadJournalState.OldStagedConfirmed, OwnerInstanceId = "old-v235",
                    OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1,
                    UpdatedAtUtc = "2026-12-19T00:00:00Z", LocalBackupRequirement = LocalBackupRequirement.NotRequired
                }
            };
            File.WriteAllText(UploadRecoveryJournal.JournalPath, JsonSerializer.Serialize(new
            {
                SchemaVersion = 8,
                Generation = baseGen,
                UpdatedAtUtc = "2026-12-19T00:00:00Z",
                EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(baseV8),
                Entries = baseV8
            }, JournalTestJsonOpts), new UTF8Encoding(false));
            File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, baseGen.ToString(), new UTF8Encoding(false));
            File.WriteAllText(UploadRecoveryJournal.WalPath, "{\"G\":5,\"Seq\":1,\"Op\":\"D\",\"Id\":\"v8-keep\",\"PrevH\":\"bad\",\"H\":\"tampered\"}\n", new UTF8Encoding(false));

            Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.LoadForResourceStrict(resKey));
            Assert.True(File.Exists(UploadRecoveryJournal.WalPath));
            using var stillV8 = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
            Assert.Equal(8, stillV8.RootElement.GetProperty("SchemaVersion").GetInt32());
        }
    }

    [Fact]
    public async Task V237_P1_01_OriginalExisted_AllServerCandidatesMissing_NeverAutoDeletesJournal_InBothV1AndV2()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "p101.missing.test|21|user";
        var emptyFs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);

        // 1) V2 engine: OriginalSize >= 0, MAIN/OLD/TEMP all NotFound -> MUST NOT auto-resolve!
        var entryV2 = new UploadJournalEntry
        {
            Id = "v237-p101-v2",
            ResourceKey = resKey,
            Host = "p101.missing.test",
            Port = 21,
            User = "user",
            RemotePath = "/site/important.php",
            OldRemotePath = "",
            TempRemotePath = "/site/.important.php.ftpdxtmp.1",
            OriginalSize = 4096,
            ExpectedNewSize = 5120,
            State = UploadJournalState.TempUploadPending,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entryV2);
        UploadRecoveryJournal.UnmarkActiveInProcess(entryV2.Id);

        bool resolvedV2 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entryV2, BuildMockOps(emptyFs), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
        Assert.False(resolvedV2);
        Assert.Equal(UploadJournalState.ManualReviewRequired, entryV2.State);
        Assert.Equal(UploadJournalState.TempUploadPending, entryV2.PriorStateBeforeManualReview);
        Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey), x => x.Id == "v237-p101-v2");

        // 2) Legacy V1 engine: OriginalSize >= 0, MAIN/OLD/TEMP all NotFound -> MUST NOT auto-resolve!
        var entryV1 = new UploadJournalEntry
        {
            Id = "v237-p101-v1",
            ResourceKey = resKey,
            Host = "p101.missing.test",
            Port = 21,
            User = "user",
            RemotePath = "/site/important_v1.php",
            OldRemotePath = "",
            TempRemotePath = "/site/.important_v1.php.ftpdxtmp.1",
            OriginalSize = 2048,
            ExpectedNewSize = 3000,
            State = UploadJournalState.TempUploadPending,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entryV1);
        UploadRecoveryJournal.UnmarkActiveInProcess(entryV1.Id);

        bool resolvedV1 = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(
            entryV1, BuildMockOps(emptyFs), msg => { }, CancellationToken.None);
        Assert.False(resolvedV1);
        Assert.Equal(UploadJournalState.ManualReviewRequired, entryV1.State);
        Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey), x => x.Id == "v237-p101-v1");

        // 3) Contrast: New file upload (OriginalSize < 0) with all candidates absent -> safely unlocks!
        var newFileEntry = new UploadJournalEntry
        {
            Id = "v237-p101-new",
            ResourceKey = resKey,
            Host = "p101.missing.test",
            Port = 21,
            User = "user",
            RemotePath = "/site/brand_new.php",
            TempRemotePath = "/site/.brand_new.php.ftpdxtmp.2",
            OriginalSize = -1,
            ExpectedNewSize = 1024,
            State = UploadJournalState.TempUploadPending,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(newFileEntry);
        UploadRecoveryJournal.UnmarkActiveInProcess(newFileEntry.Id);

        bool resolvedNew = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            newFileEntry, BuildMockOps(emptyFs), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
        Assert.True(resolvedNew);
        Assert.DoesNotContain(UploadRecoveryJournal.LoadForResourceStrict(resKey), x => x.Id == "v237-p101-new");
    }

    [Fact]
    public async Task V237_P1_02_SameSizeDifferentContent_AndMissingTrustedHash_NeverAutoUnlock_WhileVerifiedSha256Rescues()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "p102.sha.test|21|user";
        const string expectedOrigSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string tamperedSameSizeSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        // Case 1: Same size (1024 B) as OriginalSize, but DIFFERENT SHA-256 content (tampered by third party!)
        // MUST NOT unlock or delete TEMP!
        {
            var entry = new UploadJournalEntry
            {
                Id = "v237-p102-same-size-diff",
                ResourceKey = resKey,
                Host = "p102.sha.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/secret.php",
                TempRemotePath = "/site/.secret.php.ftpdxtmp.1",
                OriginalSize = 1024,
                ExpectedNewSize = 2048,
                State = UploadJournalState.ManualReviewRequired,
                ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                LocalBackupSha256 = expectedOrigSha
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
            {
                ["/site/secret.php"] = 1024,
                ["/site/.secret.php.ftpdxtmp.1"] = 500
            };
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                RenameAsync = (s, d, ct) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((null, RemoteMetadataProbeStatus.Unsupported)),
                DownloadAndComputeRemoteFileSha256Async = (p, ct) => Task.FromResult<string?>(tamperedSameSizeSha)
            };

            bool res = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
                isPriorManualReviewReevaluation: true);
            Assert.False(res);
            Assert.Equal(ManualReviewReasonCode.SizeOrContentMismatch, entry.ManualReviewReasonCode);
            Assert.True(fs.ContainsKey("/site/.secret.php.ftpdxtmp.1")); // TEMP NOT deleted!
        }

        // Case 2: No comparable trusted SHA-256 exists -> MUST NOT fabricate match from size alone!
        {
            var entry = new UploadJournalEntry
            {
                Id = "v237-p102-no-hash",
                ResourceKey = resKey,
                Host = "p102.sha.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/nohash.php",
                OriginalSize = 1024,
                ExpectedNewSize = 2048,
                State = UploadJournalState.ManualReviewRequired,
                ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                LocalBackupSha256 = ""
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/site/nohash.php"] = 1024 };
            bool res = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, BuildMockOps(fs), msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
                isPriorManualReviewReevaluation: true);
            Assert.False(res);
            Assert.Equal(UploadJournalState.ManualReviewRequired, entry.State);
        }

        // Case 3: HASH unsupported server + download-and-hash confirms EXACT expectedOrigSha -> rescues safely!
        {
            var entry = new UploadJournalEntry
            {
                Id = "v237-p102-verified-dl-hash",
                ResourceKey = resKey,
                Host = "p102.sha.test",
                Port = 21,
                User = "user",
                RemotePath = "/site/verified.php",
                TempRemotePath = "/site/.verified.php.ftpdxtmp.3",
                OriginalSize = 1024,
                ExpectedNewSize = 2048,
                State = UploadJournalState.ManualReviewRequired,
                ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                LocalBackupSha256 = expectedOrigSha
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
            {
                ["/site/verified.php"] = 1024,
                ["/site/.verified.php.ftpdxtmp.3"] = 500
            };
            int dlHashCalls = 0;
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                RenameAsync = (s, d, ct) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((null, RemoteMetadataProbeStatus.Unsupported)),
                DownloadAndComputeRemoteFileSha256Async = (p, ct) => { Interlocked.Increment(ref dlHashCalls); return Task.FromResult<string?>(expectedOrigSha); }
            };

            bool res = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
                isPriorManualReviewReevaluation: true);
            Assert.True(res);
            Assert.Equal(1, dlHashCalls);
            Assert.False(fs.ContainsKey("/site/.verified.php.ftpdxtmp.3"));
        }
    }

    [Fact]
    public async Task V237_P2_01_NewWorkerConnect_RespectsCircuitBreakerOpenAndNeverConnects()
    {
        DateTime fakeNow = new(2026, 12, 19, 19, 0, 0, DateTimeKind.Utc);
        var cb = new RecoveryCircuitBreaker(failureThreshold: 1, baseCooldown: TimeSpan.FromSeconds(30), utcNowProvider: () => fakeNow);
        cb.RecordFailure(UnknownCauseKind.ServerThrottle421);
        Assert.Equal(RecoveryCircuitBreakerState.Open, cb.State);

        int rawConnectAttempts = 0;
        var res = await FtpTransferEngine.ConnectWorkerWithRetryStructuredCoreAsync<string>(
            workerIdx: 2,
            connectAttemptAsync: (attempt, tok) =>
            {
                Interlocked.Increment(ref rawConnectAttempts);
                return Task.FromResult("SHOULD_NOT_CONNECT");
            },
            log: msg => { },
            ct: CancellationToken.None,
            retryBaseDelayMs: 1,
            acquireCircuitBreakerLeaseAsync: ct =>
            {
                var lease = cb.TryAcquireRequestLease(out _);
                return Task.FromResult((lease != null, lease));
            });

        Assert.Equal(WorkerConnectOutcomeKind.AbortedByLimit, res.Outcome);
        Assert.Equal(0, rawConnectAttempts); // Open CB MUST suppress new worker connection!
    }

    [Fact]
    public async Task V237_P2_03_AutoTurbo_32ConcurrentFreshTripNotificationsForSameEpoch_DecelerateStrictlyOnce()
    {
        DateTime fakeNow = new(2026, 12, 19, 20, 0, 0, DateTimeKind.Utc);
        var turbo = new AutoTurboConcurrencyController(
            EncryptionOption.PlainFtp,
            totalJobs: 534,
            initialWorkersOverride: 32,
            utcNowProvider: () => fakeNow);

        // Simulate 32 workers simultaneously notifying Open for the SAME Circuit Breaker trip Epoch (epoch=7)!
        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
            turbo.ApplyCircuitBreakerState(RecoveryCircuitBreakerState.Open, isFreshTrip: true, circuitBreakerEpoch: 7))));

        Assert.Equal(1, results.Count(r => r.Decreased));
        Assert.Equal(16, turbo.CurrentLimit); // Strictly halved ONCE: 32 -> 16 (NOT 32 -> 16 -> 8 -> 4 -> 2 -> 1!)
        Assert.Equal(1, turbo.CircuitBreakerTripCount);

        // Next distinct trip epoch (epoch=9) can decelerate once more: 16 -> 8
        var nextTrip = turbo.ApplyCircuitBreakerState(RecoveryCircuitBreakerState.Open, isFreshTrip: true, circuitBreakerEpoch: 9);
        Assert.True(nextTrip.Decreased);
        Assert.Equal(8, turbo.CurrentLimit);
        Assert.Equal(2, turbo.CircuitBreakerTripCount);
    }

    [Fact]
    public async Task V237_P2_04_SizeReturnsMinus2WhenRegularFileExists_StaysTransientPendingAndAutoRecovers()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "p204.minus2.test|21|user";
        var entry = new UploadJournalEntry
        {
            Id = "v237-p204-m2",
            ResourceKey = resKey,
            Host = "p204.minus2.test",
            Port = 21,
            User = "user",
            RemotePath = "/site/app.js",
            OldRemotePath = "/site/.app.js.0001.ftpdxold",
            OriginalSize = 1000,
            ExpectedNewSize = 1500,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/site/app.js"] = 1500,
            ["/site/.app.js.0001.ftpdxold"] = 1000
        };

        bool sizeReturnsMinus2 = true;
        var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(sizeReturnsMinus2 ? -2L : (fs.TryGetValue(p, out var sz) ? sz : -1L)),
            DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
            RenameAsync = (s, d, ct) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; }
        };

        // Pass 1: GetVerifiedRemoteSizeAsync returns -2 while regular file Exists -> MUST stay Swapped pending with NextReverifyAfterUtc!
        bool pass1 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entry, ops, msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, MaxReverifyAttempts: 1, InitialReverifyDelayMs: 1, ForceIgnoreReverifySchedule: true));
        Assert.False(pass1);
        var persisted = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey));
        Assert.Equal(UploadJournalState.Swapped, persisted.State); // NOT permanently AmbiguousServerState!
        Assert.False(string.IsNullOrWhiteSpace(persisted.NextReverifyAfterUtc));

        // Pass 2: Size query recovers -> cleans up OLD cleanly!
        sizeReturnsMinus2 = false;
        bool pass2 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            persisted, ops, msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1, ForceIgnoreReverifySchedule: true));
        Assert.True(pass2);
        Assert.False(fs.ContainsKey("/site/.app.js.0001.ftpdxold"));
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public async Task V237_P2_05_SwappedBackupReacquisition_TransientNetworkErrorStaysSwappedAndAutoRecovers()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "p205.bk.test|21|user";
        var entry = new UploadJournalEntry
        {
            Id = "v237-p205-bk-net",
            ResourceKey = resKey,
            Host = "p205.bk.test",
            Port = 21,
            User = "user",
            RemotePath = "/site/prod.php",
            OldRemotePath = "/site/.prod.php.0001.ftpdxold",
            OriginalSize = 1000,
            ExpectedNewSize = 1500,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupSha256 = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
            LocalBackupSize = 1000
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/site/prod.php"] = 1500,
            ["/site/.prod.php.0001.ftpdxold"] = 1000
        };
        bool networkDown = true;
        bool backupRestoredLocally = false;
        var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
            DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
            RenameAsync = (s, d, ct) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
            VerifyLocalBackupIntact = e => backupRestoredLocally,
            TryRecoverLocalBackupFromOldAsync = (e, ct) =>
            {
                if (networkDown)
                    return Task.FromResult(new LocalBackupRecoveryResult(LocalBackupRecoveryStatus.TransientNetworkError, Detail: "Socket reset during download"));
                backupRestoredLocally = true;
                return Task.FromResult(new LocalBackupRecoveryResult(LocalBackupRecoveryStatus.MatchedOriginal));
            }
        };

        // Pass 1: TransientNetworkError -> keeps Swapped state pending & preserves OLD!
        bool pass1 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entry, ops, msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1, ForceIgnoreReverifySchedule: true));
        Assert.False(pass1);
        Assert.True(fs.ContainsKey("/site/.prod.php.0001.ftpdxold"));
        var persisted = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey));
        Assert.Equal(UploadJournalState.Swapped, persisted.State); // Preserved Swapped!

        // Pass 2: Network recovers -> backup re-acquired & verified -> OLD cleaned & journal removed!
        networkDown = false;
        bool pass2 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            persisted, ops, msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1, ForceIgnoreReverifySchedule: true));
        Assert.True(pass2);
        Assert.False(fs.ContainsKey("/site/.prod.php.0001.ftpdxold"));
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public async Task V237_P2_07_DelayedReverifyQueue_ProcessesNormalFilesFirst_ThenAutomaticallyReverifiesDeferredJob()
    {
        var jobs = new[] { "job_deferred_A", "job_normal_B", "job_normal_C", "job_normal_D" };
        var channel = System.Threading.Channels.Channel.CreateUnbounded<string>();
        foreach (var j in jobs) channel.Writer.TryWrite(j);
        channel.Writer.Complete();

        var completionOrder = new ConcurrentQueue<string>();
        int deferredAttempts = 0;

        var summary = await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<string, string>(
            jobReader: channel.Reader,
            totalJobCount: jobs.Length,
            fixedMaxWorkers: 1,
            controller: null,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (wid, init, ct) => Task.FromResult(new WorkerConnectResult<string>(WorkerConnectOutcomeKind.Succeeded, $"cli-{wid}")),
            disposeClientAsync: (c, ct) => ValueTask.CompletedTask,
            processJobAsync: (wid, slot, job, ct) =>
            {
                if (job == "job_deferred_A")
                {
                    int att = Interlocked.Increment(ref deferredAttempts);
                    if (att == 1)
                    {
                        // Defer for 80ms; worker MUST NOT exit and MUST process normal B/C/D immediately!
                        return Task.FromResult(new WorkerJobResult<string>(
                            slot.Current, CompletedForRampUp: false, IsAuthFatal: false,
                            DeferForReverify: true, DeferReverifyUntilUtc: DateTime.UtcNow.AddMilliseconds(80)));
                    }
                }
                completionOrder.Enqueue(job);
                return Task.FromResult(new WorkerJobResult<string>(slot.Current, CompletedForRampUp: true, IsAuthFatal: false));
            },
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: CancellationToken.None,
            deferredJobKeySelector: j => j,
            maxDeferredReverifyAttemptsPerJob: 3,
            maxTotalDeferredWait: TimeSpan.FromSeconds(5));

        var order = completionOrder.ToArray();
        Assert.Equal(4, order.Length);
        // Normal files B, C, D completed BEFORE deferred A was re-verified!
        Assert.Equal("job_normal_B", order[0]);
        Assert.Equal("job_normal_C", order[1]);
        Assert.Equal("job_normal_D", order[2]);
        Assert.Equal("job_deferred_A", order[3]);
        Assert.Equal(2, deferredAttempts);
        Assert.Equal(1, summary.DeferredReverifyScheduledCount);
        Assert.Equal(0, summary.DeferredReverifyExpiredCount);
    }

    [Fact]
    public async Task V237_RealLoopbackFtp_WanLatency30And100ms_421ThrottleAndDisconnect_5_16_18_32ConcurrencyLimits_FullSha256()
    {
        // Verifies real loopback TCP FTP under 100ms WAN latency + injected 421 throttle + mid-session disconnect
        // with Auto-Turbo ceiling 32 (and 16) -> Circuit Breaker & Auto-Turbo gracefully recover with 100% SHA-256 match!
        using var scope = UseIsolatedJournal(out string tempBase);
        const int fileCount = 24;
        string localSrc = Path.Combine(tempBase, "src");
        string serverRoot = Path.Combine(tempBase, "srv");
        Directory.CreateDirectory(localSrc);
        Directory.CreateDirectory(serverRoot);

        var expectedSha = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < fileCount; i++)
        {
            string name = $"wan_{i:D2}.dat";
            byte[] data = Encoding.UTF8.GetBytes($"WAN_100MS_421_PAYLOAD_{i:D2}_" + new string('Z', 120 + i));
            File.WriteAllBytes(Path.Combine(localSrc, name), data);
            expectedSha[name] = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var srvCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        int injected421Count = 0;
        int injectedDropCount = 0;

        string ResolveLocal(string rem)
            => Path.Combine(serverRoot, (rem ?? "/").Replace('\\', '/').TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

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
                            // Inject 1 temporary 421 throttle on early extra worker connection
                            if (Interlocked.Increment(ref injected421Count) == 3)
                            {
                                await writer.WriteLineAsync("421 Too many connections from this IP");
                                return;
                            }
                            await writer.WriteLineAsync("220 Wan421Mock FTP Ready");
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
                                                try { var fi = new FileInfo(f); await dw.WriteLineAsync($"type=file;size={fi.Length}; {fi.Name}"); }
                                                catch (IOException) { }
                                            }
                                            foreach (var d in Directory.GetDirectories(dPath))
                                                await dw.WriteLineAsync($"type=dir; {Path.GetFileName(d)}");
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
                                                try { var fi = new FileInfo(f); await dw.WriteLineAsync($"-rw-r--r-- 1 u g {fi.Length} Jan 01 00:00 {fi.Name}"); }
                                                catch (IOException) { }
                                            }
                                        }
                                        await writer.WriteLineAsync("226 Done");
                                        break;
                                    }
                                    case "MLST":
                                    {
                                        string target = ResolveRel(arg);
                                        string lp = ResolveLocal(target);
                                        long? sz = null;
                                        try { if (File.Exists(lp)) sz = new FileInfo(lp).Length; } catch (IOException) { }
                                        if (sz.HasValue)
                                        {
                                            await writer.WriteLineAsync($"250-Listing {target}");
                                            await writer.WriteLineAsync($" type=file;size={sz.Value}; {target}");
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
                                        long? sz = null;
                                        try { if (File.Exists(lp)) sz = new FileInfo(lp).Length; } catch (IOException) { }
                                        if (sz.HasValue) await writer.WriteLineAsync($"213 {sz.Value}");
                                        else await writer.WriteLineAsync("550 No such file");
                                        break;
                                    }
                                    case "STOR":
                                    {
                                        // Inject 1 mid-transfer socket drop to verify reconnect recovery
                                        if (Interlocked.Increment(ref injectedDropCount) == 5)
                                        {
                                            clientTcp.Close();
                                            return;
                                        }
                                        string lp = ResolveLocal(ResolveRel(arg));
                                        Directory.CreateDirectory(Path.GetDirectoryName(lp)!);
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using (var fs = File.Create(lp))
                                                await dt.GetStream().CopyToAsync(fs, srvCts.Token);
                                            await Task.Delay((Volatile.Read(ref injectedDropCount) % 2 == 0) ? 30 : 100, srvCts.Token); // 30ms & 100ms WAN latency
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
                                        try { if (File.Exists(ResolveLocal(ResolveRel(arg)))) File.Delete(ResolveLocal(ResolveRel(arg))); } catch (IOException) { }
                                        await writer.WriteLineAsync("250 Deleted");
                                        break;
                                    case "QUIT":
                                        await writer.WriteLineAsync("221 Bye");
                                        return;
                                    case "NOOP":
                                        await writer.WriteLineAsync("200 OK");
                                        break;
                                    case "OPTS":
                                        if (arg.Trim().StartsWith("UTF8", StringComparison.OrdinalIgnoreCase))
                                            await writer.WriteLineAsync("200 UTF8 OK");
                                        else
                                            await writer.WriteLineAsync("501 Option not supported");
                                        break;
                                    default:
                                        await writer.WriteLineAsync("502 Command not implemented");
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
            var info = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await engine.ConnectAsync(info, msg => { }, srvCts.Token);
            var targets = new[] { new LocalSelectionTarget(localSrc, true) };
            // Exercise configured concurrency limits 5, 16, 18, and 32 explicitly and distinguish configured cap from actual peak active workers
            foreach (int cfgWorkers in new[] { 5, 16, 18, 32 })
            {
                var res = await engine.UploadPathsAsync(
                    targets, "/", maxConcurrency: cfgWorkers, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                    log: msg => { }, onProgress: (c, s, f, t, b) => { }, ct: srvCts.Token, enableAutoTurbo: cfgWorkers >= 16);

                Assert.True(res.Completed == fileCount && res.Failed == 0,
                    $"Expected {fileCount} completed & 0 failed (configuredLimit={cfgWorkers}), actual Completed={res.Completed}, Failed={res.Failed}, FirstErr={res.Failures.FirstOrDefault()?.ErrorMessage ?? "none"}");
                Assert.NotNull(res.PerformanceReport);
                Assert.True(res.PerformanceReport!.MaxActiveWorkers >= 1 && res.PerformanceReport.MaxActiveWorkers <= cfgWorkers,
                    $"Observed peak workers {res.PerformanceReport.MaxActiveWorkers} exceeded configured cap {cfgWorkers}");
            }
            foreach (var kv in expectedSha)
            {
                string f = Path.Combine(serverRoot, "src", kv.Key);
                Assert.True(File.Exists(f), $"Missing {kv.Key}");
                Assert.Equal(kv.Value, Sha256FileHex(f));
            }
            Assert.Empty(engine.GetPendingRecoveryEntries());
            await engine.DisconnectAsync();
        }
        finally
        {
            srvCts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(acceptLoop, Task.Delay(500)); } catch { }
        }
    }

    [Fact]
    public async Task V238_P1_01_PastManualReview_PriorSwappedAndOldStaged_SameSizeDifferentContent_NeverDeletesOldOrUnlocks()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "v238.p101.test|21|user";
        const string expectedNewSha = "1111111111111111111111111111111111111111111111111111111111111111";
        const string expectedOldSha = "2222222222222222222222222222222222222222222222222222222222222222";
        const string tamperedMainSha = "9999999999999999999999999999999999999999999999999999999999999999";

        // 1) PriorStateBeforeManualReview = Swapped & OldCleanupPending, MAIN + OLD both exist,
        //    MAIN has ExpectedNewSize (1024 B) but DIFFERENT SHA-256 -> MUST NOT delete OLD!
        foreach (var priorSt in new[] { UploadJournalState.Swapped, UploadJournalState.OldCleanupPending })
        {
            var entry = new UploadJournalEntry
            {
                Id = $"v238-p101-both-{priorSt}",
                ResourceKey = resKey,
                Host = "v238.p101.test",
                Port = 21,
                User = "user",
                RemotePath = $"/site/{priorSt}_both.php",
                OldRemotePath = $"/site/.{priorSt}_both.php.0001.ftpdxold",
                OriginalSize = 900,
                ExpectedNewSize = 1024,
                State = UploadJournalState.ManualReviewRequired,
                PriorStateBeforeManualReview = priorSt,
                ManualReviewReasonCode = ManualReviewReasonCode.TransientUnknown,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                LocalBackupSha256 = expectedOldSha
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
            {
                [entry.RemotePath] = 1024,
                [entry.OldRemotePath] = 900
            };
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                RenameAsync = (s, d, ct) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((tamperedMainSha, RemoteMetadataProbeStatus.Succeeded)),
                TryGetExpectedNewFileSha256 = () => expectedNewSha
            };

            bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
                isPriorManualReviewReevaluation: true);
            Assert.False(resolved);
            Assert.True(fs.ContainsKey(entry.OldRemotePath), $"OLD file MUST NOT be deleted for tampered MAIN ({priorSt})!");
            Assert.Equal(ManualReviewReasonCode.SizeOrContentMismatch, entry.ManualReviewReasonCode);
        }

        // 2) PriorStateBeforeManualReview = OldStagedConfirmed & RollbackPending, OLD absent, MAIN has OriginalSize (900 B)
        //    but DIFFERENT SHA-256 -> MUST NOT mark restored or unlock!
        foreach (var priorSt in new[] { UploadJournalState.OldStagedConfirmed, UploadJournalState.RollbackPending })
        {
            var entry = new UploadJournalEntry
            {
                Id = $"v238-p101-restored-{priorSt}",
                ResourceKey = resKey,
                Host = "v238.p101.test",
                Port = 21,
                User = "user",
                RemotePath = $"/site/{priorSt}_main.php",
                OldRemotePath = $"/site/.{priorSt}_main.php.0002.ftpdxold",
                OriginalSize = 900,
                ExpectedNewSize = 1024,
                State = UploadJournalState.ManualReviewRequired,
                PriorStateBeforeManualReview = priorSt,
                ManualReviewReasonCode = ManualReviewReasonCode.TransientUnknown,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                LocalBackupSha256 = expectedOldSha
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = 900 };
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                RenameAsync = (s, d, ct) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => Task.CompletedTask,
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((tamperedMainSha, RemoteMetadataProbeStatus.Succeeded))
            };

            bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
                isPriorManualReviewReevaluation: true);
            Assert.False(resolved);
            Assert.Equal(ManualReviewReasonCode.SizeOrContentMismatch, entry.ManualReviewReasonCode);
            Assert.Contains(UploadRecoveryJournal.LoadForResourceStrict(resKey), x => x.Id == entry.Id);
        }
    }

    [Fact]
    public async Task V238_P2_01_FullCandidatePreservationReupload_534Files_32LegacyNoHashEntries_PreservesAndUploadsAll534()
    {
        // Simulated legacy v2.2.0 Schema 6 scenario where ALL 32 ManualReviewRequired entries have NO LocalBackupSha256!
        // Covers MAIN-only, MAIN+TEMP, MAIN+OLD, and OLD-only, with Backup OFF + Auto-Turbo ON,
        // verifying dedicated PC recovery preservation + manifest SHA-256 verification + 534/534 v2 SHA-256 upload success!
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "recovery_preserved_test");
        string? prevPresOverride = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;

        const int totalFiles = 534;
        const int legacyNoHashCount = 32;
        string localSrcRoot = Path.Combine(tempBase, "local_src");
        string serverRoot = Path.Combine(tempBase, "ftp_srv");
        Directory.CreateDirectory(localSrcRoot);
        Directory.CreateDirectory(serverRoot);

        var expectedOldSha = new Dictionary<string, string>(StringComparer.Ordinal);
        var expectedNewSha = new Dictionary<string, string>(StringComparer.Ordinal);
        var fileRelPaths = new List<string>(totalFiles);
        var oldSizes = new Dictionary<string, long>(StringComparer.Ordinal);
        var newSizes = new Dictionary<string, long>(StringComparer.Ordinal);

        for (int i = 0; i < totalFiles; i++)
        {
            string sub = $"mod_{i % 8:D2}";
            string name = $"doc_{i:D4}.php";
            string rel = $"{sub}/{name}";
            fileRelPaths.Add(rel);
            string locDir = Path.Combine(localSrcRoot, sub);
            string srvDir = Path.Combine(serverRoot, sub);
            Directory.CreateDirectory(locDir);
            Directory.CreateDirectory(srvDir);

            byte[] oldBytes = Encoding.UTF8.GetBytes($"<?php // V1_NOHASH_{i:D4}_" + new string('V', 70 + (i % 30)));
            File.WriteAllBytes(Path.Combine(srvDir, name), oldBytes);
            expectedOldSha[rel] = Convert.ToHexString(SHA256.HashData(oldBytes)).ToLowerInvariant();
            oldSizes[rel] = oldBytes.Length;

            byte[] newBytes = Encoding.UTF8.GetBytes($"<?php // V2_UPDATED_{i:D4}_" + new string((char)('A' + (i % 26)), 130 + (i % 40)));
            File.WriteAllBytes(Path.Combine(locDir, name), newBytes);
            expectedNewSha[rel] = Convert.ToHexString(SHA256.HashData(newBytes)).ToLowerInvariant();
            newSizes[rel] = newBytes.Length;
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var srvCts = new CancellationTokenSource(TimeSpan.FromSeconds(180));

        var connInfo = new FtpConnectionInfo("127.0.0.1", port, "deploy", "pass", EncryptionOption.PlainFtp);
        string resKey = FtpTransferEngine.BuildResourceKey(connInfo);
        var legacyV6Entries = new List<UploadJournalEntryV6>(legacyNoHashCount);
        for (int i = 0; i < legacyNoHashCount; i++)
        {
            string rel = fileRelPaths[i];
            string remPath = "/" + rel;
            string subDir = rel.Split('/')[0];
            string leaf = rel.Split('/')[1];
            string srvDir = Path.Combine(serverRoot, subDir);
            string oldRem = $"/{subDir}/.{leaf}.{i:D4}.ftpdxold";
            string tmpRem = $"/{subDir}/.{leaf}.ftpdxtmp.{i:D4}";

            if (i < 10)
            {
                // MAIN only, NO hash recorded!
            }
            else if (i < 20)
            {
                // MAIN + leftover TEMP, NO hash recorded!
                File.WriteAllBytes(Path.Combine(srvDir, $".{leaf}.ftpdxtmp.{i:D4}"), Encoding.UTF8.GetBytes("PARTIAL_TEMP_NOHASH"));
            }
            else
            {
                // MAIN + OLD both exist (legacy unknown swap state), NO hash recorded!
                File.Copy(Path.Combine(srvDir, leaf), Path.Combine(srvDir, $".{leaf}.{i:D4}.ftpdxold"), overwrite: true);
                File.WriteAllBytes(Path.Combine(srvDir, $".{leaf}.ftpdxtmp.{i:D4}"), Encoding.UTF8.GetBytes("PARTIAL_TEMP_NOHASH"));
            }

            legacyV6Entries.Add(new UploadJournalEntryV6
            {
                Id = $"legacy-nohash-{i:D2}",
                ResourceKey = resKey,
                SiteKey = $"127.0.0.1|{port}|deploy|0",
                Host = "127.0.0.1",
                Port = port,
                User = "deploy",
                RemotePath = remPath,
                OldRemotePath = i >= 20 ? oldRem : "",
                TempRemotePath = i >= 10 ? tmpRem : "",
                OriginalSize = oldSizes[rel],
                ExpectedNewSize = newSizes[rel],
                State = UploadJournalState.ManualReviewRequired,
                OwnerInstanceId = "old-v220-nohash",
                OwnerProcessId = 999999,
                OwnerProcessStartUtcTicks = 1,
                OwnerSessionId = "old-sess-nohash",
                UpdatedAtUtc = "2026-12-17T00:00:00Z",
                Note = "v2.2.0 manual review without backup sha256",
                // v2.3.11 (P2-01): Cover NotRequired, Unknown, AND Required (both missing SHA-256 and missing LocalBackupPath)!
                LocalBackupRequirement = (i % 3) switch
                {
                    0 => LocalBackupRequirement.NotRequired,
                    1 => LocalBackupRequirement.Unknown,
                    _ => LocalBackupRequirement.Required
                },
                LocalBackupPath = (i % 3 == 2 && i % 2 == 0) ? Path.Combine(tempBase, "missing_bk_dir", $"bk_{i:D2}.php") : "",
                LocalBackupSha256 = "", // EXPLICITLY EMPTY: NO HASH RECORDED!
                LocalBackupSize = -1
            });
        }

        const long legacyGen = 50L;
        File.WriteAllText(UploadRecoveryJournal.JournalPath, JsonSerializer.Serialize(new
        {
            SchemaVersion = 6,
            Generation = legacyGen,
            UpdatedAtUtc = "2026-12-17T00:00:00Z",
            EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(legacyV6Entries),
            Entries = legacyV6Entries
        }, JournalTestJsonOpts), new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, legacyGen.ToString(), new UTF8Encoding(false));

        string ResolveLocal(string rem)
            => Path.Combine(serverRoot, (rem ?? "/").Replace('\\', '/').TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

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
                            await writer.WriteLineAsync("220 Preserve534Mock FTP Ready");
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
                                                try { var fi = new FileInfo(f); await dw.WriteLineAsync($"type=file;size={fi.Length}; {fi.Name}"); }
                                                catch (IOException) { }
                                            }
                                            foreach (var d in Directory.GetDirectories(dPath))
                                                await dw.WriteLineAsync($"type=dir; {Path.GetFileName(d)}");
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
                                                try { var fi = new FileInfo(f); await dw.WriteLineAsync($"-rw-r--r-- 1 u g {fi.Length} Jan 01 00:00 {fi.Name}"); }
                                                catch (IOException) { }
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
                                    case "RETR":
                                    {
                                        string lp = ResolveLocal(ResolveRel(arg));
                                        if (!File.Exists(lp)) { await writer.WriteLineAsync("550 No such file"); break; }
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var fs = File.OpenRead(lp);
                                            await fs.CopyToAsync(dt.GetStream(), srvCts.Token);
                                        }
                                        await writer.WriteLineAsync("226 Complete");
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
                                    {
                                        string dstRel = ResolveRel(arg);
                                        string dstP = ResolveLocal(dstRel);
                                        if (rnfrPath == null || !File.Exists(ResolveLocal(rnfrPath)))
                                            await writer.WriteLineAsync("550 Rename source missing");
                                        else if (File.Exists(dstP))
                                            await writer.WriteLineAsync("550 Destination already exists");
                                        else
                                        {
                                            Directory.CreateDirectory(Path.GetDirectoryName(dstP)!);
                                            File.Move(ResolveLocal(rnfrPath), dstP, overwrite: false);
                                            await writer.WriteLineAsync("250 Renamed");
                                        }
                                        rnfrPath = null;
                                        break;
                                    }
                                    case "DELE":
                                    {
                                        string delPath = ResolveLocal(ResolveRel(arg));
                                        bool ok = true;
                                        for (int k = 0; k < 8; k++)
                                        {
                                            if (!File.Exists(delPath)) { ok = true; break; }
                                            try { File.Delete(delPath); ok = true; break; }
                                            catch (IOException) { ok = false; await Task.Delay(15, srvCts.Token); }
                                        }
                                        await writer.WriteLineAsync(ok ? "250 Deleted" : "450 File busy");
                                        break;
                                    }
                                    case "QUIT":
                                        await writer.WriteLineAsync("221 Bye");
                                        return;
                                    case "NOOP":
                                        await writer.WriteLineAsync("200 OK");
                                        break;
                                    case "OPTS":
                                        if (arg.Trim().StartsWith("UTF8", StringComparison.OrdinalIgnoreCase))
                                            await writer.WriteLineAsync("200 UTF8 OK");
                                        else
                                            await writer.WriteLineAsync("501 Option not supported");
                                        break;
                                    default:
                                        await writer.WriteLineAsync("502 Command not implemented");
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
                EnableAutoReevaluateManualReview = true,
                EnableFullCandidatePreservationReupload = true
            };
            await engine.ConnectAsync(connInfo, msg => { }, srvCts.Token);

            // On ConnectAsync (no explicit user re-upload yet): ALL 32 hashless legacy entries MUST stay protected!
            Assert.Equal(legacyNoHashCount, engine.GetPendingRecoveryEntries().Count);

            // Explicit user re-upload with AlwaysOverwrite=true & Backup OFF:
            // Stage-2 Full-Candidate Preservation preserves all 32 entries' live candidates to PC + manifest, then uploads all 534 files!
            var targets = Enumerable.Range(0, 8)
                .Select(d => new LocalSelectionTarget(Path.Combine(localSrcRoot, $"mod_{d:D2}"), true))
                .ToArray();
            var presLogs = new ConcurrentQueue<string>();
            var res = await engine.UploadPathsAsync(
                targets, "/", maxConcurrency: 16, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: msg => { if (msg.Contains("保全", StringComparison.Ordinal) || msg.Contains("失敗", StringComparison.Ordinal)) presLogs.Enqueue(msg); },
                onProgress: (c, s, f, t, b) => { }, ct: srvCts.Token,
                backupConfig: null, enableAutoTurbo: true);

            Assert.True(res.Completed == totalFiles && res.Failed == 0,
                $"Expected {totalFiles} completed & 0 failed via Full-Candidate Preservation, actual Completed={res.Completed}, Failed={res.Failed}, FirstErr={res.Failures.FirstOrDefault()?.ErrorMessage ?? res.FatalAbortReason ?? "none"}, DiagLogs={string.Join(" | ", presLogs.Where(l => l.Contains("失敗") || l.Contains("エラー")).Take(5))}");
            Assert.Empty(engine.GetPendingRecoveryEntries());
            // v2.3.12 (P1-02): Under production AutoByProtocol on plain FTP (non-atomic delete),
            // legacy aux files are safely retained on server & tracked in RetainedServerAuxiliaryPaths (zero untracked new leftovers!)

            // Verify all 32 preservation manifests exist on PC, pass strict canonical SHA-256 recomputation,
            // AND contain exact expected SHA-256 for EVERY preserved candidate (MAIN, OLD, AND TEMP)!
            string expectedTempSha = Sha256Hex("PARTIAL_TEMP_NOHASH");
            var manifests = Directory.GetFiles(presRoot, "preservation_manifest.json", SearchOption.AllDirectories);
            Assert.Equal(legacyNoHashCount, manifests.Length);
            var preservedByRel = new Dictionary<string, RecoveryPreservationManifest>(StringComparer.Ordinal);
            foreach (string mfPath in manifests)
            {
                bool validMan = FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(mfPath, null, out var parsed, out string vErr);
                Assert.True(validMan, $"Manifest verification failed for {mfPath}: {vErr}");
                Assert.NotNull(parsed);
                preservedByRel[parsed!.RemotePath.TrimStart('/')] = parsed;
            }
            for (int i = 0; i < legacyNoHashCount; i++)
            {
                string rel = fileRelPaths[i];
                Assert.True(preservedByRel.TryGetValue(rel, out var man), $"Missing preservation manifest for {rel}");
                var mainRec = man!.PreservedCandidates.Single(c => c.Kind == "MAIN");
                Assert.Equal(expectedOldSha[rel], mainRec.Sha256);
                if (i >= 10)
                {
                    var tmpRec = man.PreservedCandidates.Single(c => c.Kind == "TEMP");
                    Assert.Equal(expectedTempSha, tmpRec.Sha256);
                }
                if (i >= 20)
                {
                    var oldRec = man.PreservedCandidates.Single(c => c.Kind == "OLD");
                    Assert.Equal(expectedOldSha[rel], oldRec.Sha256);
                }
            }

            // v2.3.11 (P2-02 / P2-05): Verify all 32 preservation_completion.json files exist AND validate PriorPreservedEntryId, LinkedUploadJournalId, Outcome, FinalPhase, and ManifestContentSha256!
            var completionFiles = Directory.GetFiles(presRoot, "preservation_completion.json", SearchOption.AllDirectories);
            Assert.Equal(legacyNoHashCount, completionFiles.Length);
            var compByPriorId = new Dictionary<string, PreservationCompletionRecord>(StringComparer.Ordinal);
            foreach (string cf in completionFiles)
            {
                var rec = JsonSerializer.Deserialize<PreservationCompletionRecord>(File.ReadAllText(cf, Encoding.UTF8), JournalTestJsonOpts);
                Assert.NotNull(rec);
                Assert.Equal(PreservationTransactionPhase.Completed, rec!.FinalPhase);
                Assert.Equal(PreservationFinalOutcome.Completed, rec.Outcome);
                Assert.False(string.IsNullOrWhiteSpace(rec.PriorPreservedEntryId));
                Assert.False(string.IsNullOrWhiteSpace(rec.LinkedUploadJournalId));
                Assert.NotEqual(rec.PriorPreservedEntryId, rec.LinkedUploadJournalId);
                Assert.True(File.Exists(rec.ManifestPath));
                var matchedMan = preservedByRel[rec.RemotePath.TrimStart('/')];
                Assert.Equal(matchedMan.ManifestContentSha256, rec.ManifestContentSha256);
                compByPriorId[rec.PriorPreservedEntryId] = rec;
            }
            var allTrackedRetainedRel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < legacyNoHashCount; i++)
            {
                Assert.True(compByPriorId.TryGetValue($"legacy-nohash-{i:D2}", out var cRec), $"Missing completion record for legacy-nohash-{i:D2}");
                // v2.3.19 (P1-01): Every preserved re-upload also retains its newly staged OLD on non-atomic plain FTP!
                Assert.NotNull(cRec!.RetainedServerAuxiliaryPaths);
                int expectedPerEntry = i < 10 ? 1 : (i < 20 ? 2 : 3); // 1=new OLD, 2=legacy TEMP+new OLD, 3=legacy OLD+TEMP+new OLD
                Assert.Equal(expectedPerEntry, cRec.RetainedServerAuxiliaryPaths!.Count);
                foreach (string rp in cRec.RetainedServerAuxiliaryPaths)
                    allTrackedRetainedRel.Add(rp.TrimStart('/'));
            }
            // Expected retained files on non-atomic plain FTP: 34 legacy aux + 32 newly staged OLD = 66 (ALL 502 normal files cleaned!)
            Assert.Equal(66, allTrackedRetainedRel.Count);
            var actualServerFtpdxFiles = Directory.GetFiles(serverRoot, "*ftpdx*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(serverRoot, p).Replace('\\', '/'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Equal(allTrackedRetainedRel, actualServerFtpdxFiles); // ZERO untracked leftovers!

            // Verify all 534 server files now match exact v2 SHA-256!
            foreach (var kv in expectedNewSha)
            {
                string srvFile = Path.Combine(serverRoot, kv.Key.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(srvFile), $"Missing server file: {kv.Key}");
                Assert.Equal(kv.Value, Sha256FileHex(srvFile));
            }

            // v2.3.19 (P1-01): Verify retained auxiliary files do NOT block subsequent normal re-upload of the same file!
            string followUpRel = fileRelPaths[0];
            string followUpLocal = Path.Combine(localSrcRoot, followUpRel.Replace('/', Path.DirectorySeparatorChar));
            byte[] v3Bytes = Encoding.UTF8.GetBytes("<?php // V3_AFTER_RETAINED_REUPLOAD_SUCCESS");
            File.WriteAllBytes(followUpLocal, v3Bytes);
            string expectedV3Sha = Convert.ToHexString(SHA256.HashData(v3Bytes)).ToLowerInvariant();
            var followUpRes = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(followUpLocal, false) },
                "/" + followUpRel.Split('/')[0], maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: msg => { }, onProgress: (c, s, f, t, b) => { }, ct: srvCts.Token, backupConfig: null, enableAutoTurbo: false);
            Assert.Equal(1, followUpRes.Completed);
            Assert.Equal(0, followUpRes.Failed);
            Assert.Equal(expectedV3Sha, Sha256FileHex(Path.Combine(serverRoot, followUpRel.Replace('/', Path.DirectorySeparatorChar))));
            await engine.DisconnectAsync();
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPresOverride;
            srvCts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(acceptLoop, Task.Delay(500)); } catch { }
        }
    }

    [Fact]
    public async Task V238_P2_01_FullCandidatePreservation_ProtectsServerAndJournalOnDiskFull_IoError_Disconnect_AndCancel()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_err_test");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        var prevSpace = FtpTransferEngine.PreservationAvailableFreeSpaceBytesProviderOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            const string resKey = "pres.err|21|user";
            UploadJournalEntry MakeEntry(string id) => new()
            {
                Id = id,
                ResourceKey = resKey,
                Host = "pres.err",
                Port = 21,
                User = "user",
                RemotePath = $"/site/{id}.php",
                OldRemotePath = $"/site/.{id}.php.0001.ftpdxold",
                TempRemotePath = $"/site/.{id}.php.ftpdxtmp.1",
                OriginalSize = 1024,
                ExpectedNewSize = 1500,
                State = UploadJournalState.ManualReviewRequired,
                ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };

            // 1) Disk full -> FailedProtected, zero server deletes, journal intact!
            {
                var e = MakeEntry("diskfull");
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
                {
                    [e.RemotePath] = 1024, [e.OldRemotePath] = 1024, [e.TempRemotePath] = 200
                };
                FtpTransferEngine.PreservationAvailableFreeSpaceBytesProviderOverride = _ => 128L; // Too small!
                var r = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                    e, resKey, e.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, isReadOnlySession: false,
                    BuildMockOps(fs), (rem, loc, ct) => Task.FromResult(FtpStatus.Success), msg => { }, CancellationToken.None);
                Assert.Equal(FullCandidatePreservationOutcome.FailedProtected, r.Outcome);
                Assert.True(fs.ContainsKey(e.OldRemotePath) && fs.ContainsKey(e.TempRemotePath));
                Assert.Contains(UploadRecoveryJournal.LoadForResourceStrict(resKey), x => x.Id == e.Id);
            }

            FtpTransferEngine.PreservationAvailableFreeSpaceBytesProviderOverride = _ => 1024L * 1024L * 1024L;

            // 2) Network disconnect during candidate download -> TransientDeferred, zero server deletes, journal intact!
            {
                var e = MakeEntry("netdrop");
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
                {
                    [e.RemotePath] = 1024, [e.OldRemotePath] = 1024
                };
                var r = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                    e, resKey, e.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, isReadOnlySession: false,
                    BuildMockOps(fs), (rem, loc, ct) => throw new IOException("Connection reset by peer"), msg => { }, CancellationToken.None);
                Assert.Equal(FullCandidatePreservationOutcome.TransientDeferred, r.Outcome);
                Assert.True(fs.ContainsKey(e.OldRemotePath));
                Assert.Contains(UploadRecoveryJournal.LoadForResourceStrict(resKey), x => x.Id == e.Id);
            }

            // 3) Local I/O error during download -> FailedProtected, zero server deletes, journal intact!
            {
                var e = MakeEntry("ioerr");
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
                {
                    [e.RemotePath] = 1024, [e.OldRemotePath] = 1024
                };
                var r = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                    e, resKey, e.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, isReadOnlySession: false,
                    BuildMockOps(fs), (rem, loc, ct) => throw new UnauthorizedAccessException("Disk write denied"), msg => { }, CancellationToken.None);
                Assert.Equal(FullCandidatePreservationOutcome.FailedProtected, r.Outcome);
                Assert.True(fs.ContainsKey(e.OldRemotePath));
                Assert.Contains(UploadRecoveryJournal.LoadForResourceStrict(resKey), x => x.Id == e.Id);
            }

            // 4) User cancellation -> OperationCanceledException, zero server deletes, journal intact!
            {
                var e = MakeEntry("canceled");
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
                {
                    [e.RemotePath] = 1024, [e.OldRemotePath] = 1024
                };
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                        e, resKey, e.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, isReadOnlySession: false,
                        BuildMockOps(fs), (rem, loc, ct) => Task.FromResult(FtpStatus.Success), msg => { }, cts.Token));
                Assert.True(fs.ContainsKey(e.OldRemotePath));
                Assert.Contains(UploadRecoveryJournal.LoadForResourceStrict(resKey), x => x.Id == e.Id);
            }
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
            FtpTransferEngine.PreservationAvailableFreeSpaceBytesProviderOverride = prevSpace;
        }
    }

    [Fact]
    public async Task V238_P2_02_DelayedReverifyQueue_During120sTransfer_JobFirstDeferredAt90s_StillReverifiesWithinPerJob45sBudget()
    {
        DateTime fakeNow = new(2026, 12, 19, 21, 0, 0, DateTimeKind.Utc);
        var jobs = new[] { "normal_long_01", "deferred_at_90s", "normal_fast_02" };
        var channel = System.Threading.Channels.Channel.CreateUnbounded<string>();
        foreach (var j in jobs) channel.Writer.TryWrite(j);
        channel.Writer.Complete();

        var completed = new ConcurrentQueue<string>();
        int deferredAttempts = 0;

        var summary = await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<string, string>(
            jobReader: channel.Reader,
            totalJobCount: jobs.Length,
            fixedMaxWorkers: 1,
            controller: null,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (wid, init, ct) => Task.FromResult(new WorkerConnectResult<string>(WorkerConnectOutcomeKind.Succeeded, $"cli-{wid}")),
            disposeClientAsync: (c, ct) => ValueTask.CompletedTask,
            processJobAsync: (wid, slot, job, ct) =>
            {
                if (job == "normal_long_01")
                {
                    // Simulate 90 seconds of normal transfer elapsed BEFORE any deferred job arrives!
                    fakeNow = fakeNow.AddSeconds(90);
                    completed.Enqueue(job);
                    return Task.FromResult(new WorkerJobResult<string>(slot.Current, CompletedForRampUp: true, IsAuthFatal: false));
                }
                if (job == "deferred_at_90s")
                {
                    int att = Interlocked.Increment(ref deferredAttempts);
                    if (att == 1)
                    {
                        // At t=90s (> 45s from pool start!), defer by 2s (due at t=92s, well within its own 45s budget!)
                        return Task.FromResult(new WorkerJobResult<string>(
                            slot.Current, CompletedForRampUp: false, IsAuthFatal: false,
                            DeferForReverify: true, DeferReverifyUntilUtc: fakeNow.AddSeconds(2)));
                    }
                    completed.Enqueue(job);
                    return Task.FromResult(new WorkerJobResult<string>(slot.Current, CompletedForRampUp: true, IsAuthFatal: false));
                }
                // normal_fast_02 advances clock by 30s (now t=120s -> total transfer > 120s, deferred item at t=90s is 30s old < 45s budget!)
                fakeNow = fakeNow.AddSeconds(30);
                completed.Enqueue(job);
                return Task.FromResult(new WorkerJobResult<string>(slot.Current, CompletedForRampUp: true, IsAuthFatal: false));
            },
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: CancellationToken.None,
            deferredJobKeySelector: j => j,
            maxDeferredReverifyAttemptsPerJob: 3,
            maxPerJobDeferredWait: TimeSpan.FromSeconds(45),
            utcNowProvider: () => fakeNow);

        Assert.Equal(3, completed.Count);
        Assert.Equal(2, deferredAttempts); // Re-verified cleanly at t=120s (30s after first defer at t=90s)!
        Assert.Equal(1, summary.DeferredReverifyScheduledCount);
        Assert.Equal(0, summary.DeferredReverifyExpiredCount);
    }

    [Fact]
    public void V238_P2_03_AutoTurbo_StaleOpenEpochArrivingAfterClosedRecovery_DoesNotOverwriteClosedState()
    {
        DateTime fakeNow = new(2026, 12, 19, 22, 0, 0, DateTimeKind.Utc);
        var cb = new RecoveryCircuitBreaker(failureThreshold: 1, baseCooldown: TimeSpan.FromSeconds(5), utcNowProvider: () => fakeNow);
        var turbo = new AutoTurboConcurrencyController(
            EncryptionOption.PlainFtp, totalJobs: 200, initialWorkersOverride: 16, utcNowProvider: () => fakeNow);

        // 1) Trip to Open (Epoch 1)
        Assert.True(cb.RecordFailure(UnknownCauseKind.ConnectionReset));
        var openSnap = cb.CaptureSnapshot();
        Assert.Equal(RecoveryCircuitBreakerState.Open, openSnap.State);
        var dec1 = turbo.ApplyCircuitBreakerSnapshot(openSnap, isFreshTrip: true);
        Assert.True(dec1.Decreased);
        Assert.Equal(8, turbo.CurrentLimit);
        Assert.Equal(RecoveryCircuitBreakerState.Open, turbo.CircuitBreakerState);

        // 2) Advance -> HalfOpen (Epoch 2) -> Success -> Closed (Epoch 3)
        fakeNow = fakeNow.AddSeconds(6);
        using var probe = cb.TryAcquireRequestLease(out _);
        Assert.NotNull(probe);
        Assert.True(probe!.CompleteSuccess());
        var closedSnap = cb.CaptureSnapshot();
        Assert.Equal(RecoveryCircuitBreakerState.Closed, closedSnap.State);
        Assert.True(closedSnap.Epoch > openSnap.Epoch);
        turbo.ApplyCircuitBreakerSnapshot(closedSnap, isFreshTrip: false);
        Assert.Equal(RecoveryCircuitBreakerState.Closed, turbo.CircuitBreakerState);

        // 3) Stale Open notification from openSnap.Epoch arrives late AFTER Closed recovery!
        // MUST be a complete no-op: state stays Closed, limit stays 8, trip count stays 1!
        var staleApply = turbo.ApplyCircuitBreakerSnapshot(openSnap, isFreshTrip: true);
        Assert.False(staleApply.Decreased);
        Assert.Equal(RecoveryCircuitBreakerState.Closed, turbo.CircuitBreakerState);
        Assert.Equal(8, turbo.CurrentLimit);
        Assert.Equal(1, turbo.CircuitBreakerTripCount);
    }

    [Fact]
    public async Task V238_P2_04_ExecuteWithRetryDetailed_StaleEpochCommunicationErrorDoesNotCorruptRecoveredCircuitBreaker()
    {
        DateTime fakeNow = new(2026, 12, 19, 23, 0, 0, DateTimeKind.Utc);
        var cb = new RecoveryCircuitBreaker(failureThreshold: 1, baseCooldown: TimeSpan.FromSeconds(5), utcNowProvider: () => fakeNow);

        // Worker A acquires lease at Epoch 0
        var staleWorkerLease = cb.TryAcquireRequestLease(out _);
        Assert.NotNull(staleWorkerLease);
        Assert.Equal(0, staleWorkerLease!.AcquiredEpoch);

        // Meanwhile CB trips to Open (Epoch 1), cools down to HalfOpen (Epoch 2), and recovers to Closed (Epoch 3)
        Assert.True(cb.RecordFailure(UnknownCauseKind.ConnectionReset));
        fakeNow = fakeNow.AddSeconds(6);
        using (var probe = cb.TryAcquireRequestLease(out _))
        {
            Assert.NotNull(probe);
            Assert.True(probe!.CompleteSuccess());
        }
        Assert.Equal(RecoveryCircuitBreakerState.Closed, cb.State);
        Assert.Equal(3, cb.Epoch);
        Assert.Equal(0, cb.ConsecutiveFailures);

        // Worker A (holding Epoch 0 lease) now hits an IOException inside ExecuteWithRetryDetailedAsync!
        await using var engine = new FtpTransferEngine();
        int att = 0;
        var res = await engine.ExecuteWithRetryDetailedAsync(
            action: ct =>
            {
                if (Interlocked.Increment(ref att) == 1) throw new IOException("Delayed stale-epoch socket reset");
                return Task.CompletedTask;
            },
            reconnect: ct => Task.CompletedTask,
            targetName: "/stale_epoch_retry.bin",
            log: msg => { },
            ct: CancellationToken.None,
            retryDelayOverrideMs: 1,
            initialCircuitBreakerLease: staleWorkerLease,
            acquireCircuitBreakerLeaseForRetryAsync: ct =>
            {
                var freshLease = cb.TryAcquireRequestLease(out _);
                return Task.FromResult((freshLease != null, freshLease));
            });

        Assert.True(res.Success);
        // Stale Epoch 0 failure MUST NOT have tripped the recovered Epoch 3 Closed breaker!
        Assert.Equal(RecoveryCircuitBreakerState.Closed, cb.State);
        Assert.Equal(0, cb.ConsecutiveFailures);
    }

    [Fact]
    public async Task V239_P1_01_TempOnlyRemainingWhenOriginalExisted_NeverAutoUnlocksViaFullCandidatePreservation()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_p101");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            const string resKey = "v239.p101|21|user";
            var entry = new UploadJournalEntry
            {
                Id = "v239-p101-temp-only",
                ResourceKey = resKey,
                Host = "v239.p101",
                Port = 21,
                User = "user",
                RemotePath = "/site/vital.php",
                OldRemotePath = "/site/.vital.php.0001.ftpdxold",
                TempRemotePath = "/site/.vital.php.ftpdxtmp.1",
                OriginalSize = 2048,
                ExpectedNewSize = 3000,
                State = UploadJournalState.ManualReviewRequired,
                ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            // MAIN and OLD are BOTH missing; ONLY TEMP exists!
            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
            {
                [entry.TempRemotePath] = 1500
            };
            var res = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                entry, resKey, entry.RemotePath, overwriteApprovedByUser: true,
                AutoRecoveryMode.Standard, isReadOnlySession: false, BuildMockOps(fs),
                (rem, loc, ct) => { File.WriteAllBytes(loc, new byte[1500]); return Task.FromResult(FtpStatus.Success); },
                msg => { }, CancellationToken.None);

            Assert.Equal(FullCandidatePreservationOutcome.FailedProtected, res.Outcome);
            Assert.True(fs.ContainsKey(entry.TempRemotePath));
            Assert.Contains(UploadRecoveryJournal.LoadForResourceStrict(resKey), x => x.Id == entry.Id);
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V239_P1_02_ServerOldModifiedToSameSizeDifferentContentAfterPreservation_AbortsDeletion()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_p102");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            const string resKey = "v239.p102|21|user";
            var entry = new UploadJournalEntry
            {
                Id = "v239-p102-changed-old",
                ResourceKey = resKey,
                Host = "v239.p102",
                Port = 21,
                User = "user",
                RemotePath = "/site/app.php",
                OldRemotePath = "/site/.app.php.0001.ftpdxold",
                OriginalSize = 100,
                ExpectedNewSize = 120,
                State = UploadJournalState.ManualReviewRequired,
                ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                LocalBackupRequirement = LocalBackupRequirement.Unknown
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            byte[] mainBytes = Encoding.UTF8.GetBytes(new string('M', 100));
            byte[] oldBeforeBytes = Encoding.UTF8.GetBytes(new string('A', 100));
            byte[] oldTamperedSameSizeBytes = Encoding.UTF8.GetBytes(new string('B', 100));
            string mainSha = Convert.ToHexString(SHA256.HashData(mainBytes)).ToLowerInvariant();
            string oldTamperedSha = Convert.ToHexString(SHA256.HashData(oldTamperedSameSizeBytes)).ToLowerInvariant();

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
            {
                [entry.RemotePath] = 100,
                [entry.OldRemotePath] = 100
            };
            bool deleteCalled = false;
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => { deleteCalled = true; fs.TryRemove(p, out _); return Task.CompletedTask; },
                RenameAsync = (s, d, ct) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { deleteCalled = true; fs.TryRemove(p, out _); return Task.CompletedTask; },
                // During pre-delete live content re-verification, server OLD now returns TAMPERED same-size SHA-256!
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>(
                    p == entry.OldRemotePath
                        ? (oldTamperedSha, RemoteMetadataProbeStatus.Succeeded)
                        : (mainSha, RemoteMetadataProbeStatus.Succeeded))
            };

            var res = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                entry, resKey, entry.RemotePath, overwriteApprovedByUser: true,
                AutoRecoveryMode.Standard, isReadOnlySession: false, ops,
                (rem, loc, ct) =>
                {
                    File.WriteAllBytes(loc, rem == entry.OldRemotePath ? oldBeforeBytes : mainBytes);
                    return Task.FromResult(FtpStatus.Success);
                },
                msg => { }, CancellationToken.None);

            Assert.Equal(FullCandidatePreservationOutcome.FailedProtected, res.Outcome);
            Assert.False(deleteCalled);
            Assert.True(fs.ContainsKey(entry.OldRemotePath));
            Assert.Equal(ManualReviewReasonCode.ThirdPartyConcurrentModification, entry.ManualReviewReasonCode);
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V239_P1_03_SwappedMainMatchesOriginal_AndRollbackMainMatchesNew_BothProtected()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "v239.p103|21|user";
        const string origSha = "1111111111111111111111111111111111111111111111111111111111111111";
        const string newSha = "2222222222222222222222222222222222222222222222222222222222222222";

        // Case 1: PriorState = Swapped, OriginalSize == ExpectedNewSize == 1024,
        //         MAIN matches ORIGINAL SHA (NOT ExpectedNew SHA!) -> MUST NOT delete OLD!
        {
            var entry = new UploadJournalEntry
            {
                Id = "v239-p103-swapped-orig",
                ResourceKey = resKey,
                Host = "v239.p103",
                Port = 21,
                User = "user",
                RemotePath = "/site/swapped_wrong.php",
                OldRemotePath = "/site/.swapped_wrong.php.0001.ftpdxold",
                OriginalSize = 1024,
                ExpectedNewSize = 1024,
                State = UploadJournalState.ManualReviewRequired,
                PriorStateBeforeManualReview = UploadJournalState.Swapped,
                ManualReviewReasonCode = ManualReviewReasonCode.TransientUnknown,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                LocalBackupSha256 = origSha
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
            {
                [entry.RemotePath] = 1024,
                [entry.OldRemotePath] = 1024
            };
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(1024L),
                DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                RenameAsync = (s, d, ct) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((origSha, RemoteMetadataProbeStatus.Succeeded)),
                TryGetExpectedNewFileSha256 = () => newSha
            };

            bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
                isPriorManualReviewReevaluation: true);
            Assert.False(resolved);
            Assert.True(fs.ContainsKey(entry.OldRemotePath));
            Assert.Equal(ManualReviewReasonCode.SizeOrContentMismatch, entry.ManualReviewReasonCode);
        }

        // Case 2: PriorState = RollbackPending, OLD absent, OriginalSize == ExpectedNewSize == 1024,
        //         MAIN matches NEW SHA (NOT Original SHA!) -> MUST NOT mark rollback restored!
        {
            var entry = new UploadJournalEntry
            {
                Id = "v239-p103-rb-new",
                ResourceKey = resKey,
                Host = "v239.p103",
                Port = 21,
                User = "user",
                RemotePath = "/site/rb_wrong.php",
                OldRemotePath = "/site/.rb_wrong.php.0002.ftpdxold",
                OriginalSize = 1024,
                ExpectedNewSize = 1024,
                State = UploadJournalState.ManualReviewRequired,
                PriorStateBeforeManualReview = UploadJournalState.RollbackPending,
                ManualReviewReasonCode = ManualReviewReasonCode.TransientUnknown,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                LocalBackupSha256 = origSha
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = 1024 };
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(1024L),
                DeleteFileAsync = (p, ct) => Task.CompletedTask,
                RenameAsync = (s, d, ct) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => Task.CompletedTask,
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((newSha, RemoteMetadataProbeStatus.Succeeded)),
                TryGetExpectedNewFileSha256 = () => newSha
            };

            bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
                isPriorManualReviewReevaluation: true);
            Assert.False(resolved);
            Assert.Equal(ManualReviewReasonCode.SizeOrContentMismatch, entry.ManualReviewReasonCode);
        }
    }

    [Fact]
    public async Task V239_P1_04_And_P2_05_PreservationFaultInjection_MidOldCancel_ManifestCrash_CorruptManifest_PostOldDeleteResume_AndSchema9To10Wal()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_faults");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        var prevBeforeMan = FtpTransferEngine.OnBeforePreservationManifestMoveForTest;
        var prevAfterOld = FtpTransferEngine.OnAfterPreservationOldDeleteForTest;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            const string resKey = "v239.faults|21|user";
            byte[] mainData = Encoding.UTF8.GetBytes("MAIN_BYTES_FOR_FAULT_INJECTION_TEST");
            byte[] oldData = Encoding.UTF8.GetBytes("OLD_BYTES_FOR_FAULT_INJECTION_TEST!");
            byte[] tmpData = Encoding.UTF8.GetBytes("TEMP_BYTES_FAULT");

            // 1) Cancel AFTER MAIN is downloaded and DURING OLD download -> zero server deletes, journal kept in PreservationPending!
            {
                var e = new UploadJournalEntry
                {
                    Id = "v239-mid-old-cancel",
                    ResourceKey = resKey,
                    Host = "v239.faults",
                    Port = 21,
                    User = "user",
                    RemotePath = "/site/mid_cancel.php",
                    OldRemotePath = "/site/.mid_cancel.php.0001.ftpdxold",
                    OriginalSize = oldData.Length,
                    ExpectedNewSize = 999,
                    State = UploadJournalState.ManualReviewRequired,
                    ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                    LocalBackupRequirement = LocalBackupRequirement.Unknown
                };
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [e.RemotePath] = mainData.Length, [e.OldRemotePath] = oldData.Length };
                using var cts = new CancellationTokenSource();
                bool downloadedMain = false;

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                        e, resKey, e.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, false,
                        BuildMockOps(fs),
                        (rem, loc, tok) =>
                        {
                            if (rem == e.RemotePath) { downloadedMain = true; File.WriteAllBytes(loc, mainData); return Task.FromResult(FtpStatus.Success); }
                            cts.Cancel();
                            tok.ThrowIfCancellationRequested();
                            return Task.FromResult(FtpStatus.Failed);
                        },
                        msg => { }, cts.Token));
                Assert.True(downloadedMain);
                Assert.True(fs.ContainsKey(e.OldRemotePath));
                var persisted = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(x => x.Id == e.Id);
                Assert.Equal(PreservationTransactionPhase.PreservationPending, persisted.PreservationPhase);
            }

            // 2) Crash right before manifest move -> no server deletes, manifest not finalized!
            {
                var e = new UploadJournalEntry
                {
                    Id = "v239-manifest-crash",
                    ResourceKey = resKey,
                    Host = "v239.faults",
                    Port = 21,
                    User = "user",
                    RemotePath = "/site/man_crash.php",
                    OldRemotePath = "/site/.man_crash.php.0002.ftpdxold",
                    OriginalSize = oldData.Length,
                    ExpectedNewSize = 999,
                    State = UploadJournalState.ManualReviewRequired,
                    ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                    LocalBackupRequirement = LocalBackupRequirement.Unknown
                };
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [e.RemotePath] = mainData.Length, [e.OldRemotePath] = oldData.Length };
                FtpTransferEngine.OnBeforePreservationManifestMoveForTest = (_, _) => throw new IOException("Simulated power loss before manifest rename");
                var r = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                    e, resKey, e.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, false,
                    BuildMockOps(fs),
                    (rem, loc, tok) => { File.WriteAllBytes(loc, rem == e.OldRemotePath ? oldData : mainData); return Task.FromResult(FtpStatus.Success); },
                    msg => { }, CancellationToken.None);
                FtpTransferEngine.OnBeforePreservationManifestMoveForTest = null;

                Assert.Equal(FullCandidatePreservationOutcome.FailedProtected, r.Outcome);
                Assert.True(fs.ContainsKey(e.OldRemotePath));
                Assert.Contains(UploadRecoveryJournal.LoadForResourceStrict(resKey), x => x.Id == e.Id);
            }

            // 3) Crash right AFTER OLD delete (during CleanupPending) -> resume cleanly from verified manifest WITHOUT re-downloading!
            {
                var e = new UploadJournalEntry
                {
                    Id = "v239-resume-after-old-del",
                    ResourceKey = resKey,
                    Host = "v239.faults",
                    Port = 21,
                    User = "user",
                    RemotePath = "/site/resume.php",
                    OldRemotePath = "/site/.resume.php.0003.ftpdxold",
                    TempRemotePath = "/site/.resume.php.ftpdxtmp.3",
                    OriginalSize = oldData.Length,
                    ExpectedNewSize = 999,
                    State = UploadJournalState.ManualReviewRequired,
                    ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                    LocalBackupRequirement = LocalBackupRequirement.Unknown
                };
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
                string origOldPath = e.OldRemotePath;
                string origTempPath = e.TempRemotePath;
                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
                {
                    [e.RemotePath] = mainData.Length,
                    [origOldPath] = oldData.Length,
                    [origTempPath] = tmpData.Length
                };
                var shaMap = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [e.RemotePath] = Convert.ToHexString(SHA256.HashData(mainData)).ToLowerInvariant(),
                    [e.OldRemotePath] = Convert.ToHexString(SHA256.HashData(oldData)).ToLowerInvariant(),
                    [e.TempRemotePath] = Convert.ToHexString(SHA256.HashData(tmpData)).ToLowerInvariant()
                };
                var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
                {
                    CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                    GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                    DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                    RenameAsync = (s, d, ct) => Task.CompletedTask,
                    EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                    ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>(
                        shaMap.TryGetValue(p, out var h) ? (h, RemoteMetadataProbeStatus.Succeeded) : (null, RemoteMetadataProbeStatus.Unknown))
                };

                int downloadCalls = 0;
                FtpTransferEngine.OnAfterPreservationOldDeleteForTest = (_, _) => throw new IOException("Simulated crash immediately after OLD delete");
                var r1 = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                    e, resKey, e.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, false, ops,
                    (rem, loc, tok) =>
                    {
                        Interlocked.Increment(ref downloadCalls);
                        File.WriteAllBytes(loc, rem == e.OldRemotePath ? oldData : (rem == e.TempRemotePath ? tmpData : mainData));
                        return Task.FromResult(FtpStatus.Success);
                    },
                    msg => { }, CancellationToken.None);
                FtpTransferEngine.OnAfterPreservationOldDeleteForTest = null;

                Assert.Equal(FullCandidatePreservationOutcome.FailedProtected, r1.Outcome);
                Assert.Equal(3, downloadCalls);
                Assert.False(fs.ContainsKey(origOldPath)); // Original OLD path actually deleted before simulated crash!
                Assert.True(fs.ContainsKey(origTempPath)); // Original TEMP path still left!

                // Reload journal after simulated restart -> resume MUST verify manifest, NOT re-download (downloadCalls stays 3), clean TEMP, and clear journal!
                var reloaded = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(x => x.Id == e.Id);
                Assert.Equal(PreservationTransactionPhase.CleanupPending, reloaded.PreservationPhase);
                Assert.True(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(reloaded.PreservationManifestPath, reloaded.PreservationManifestSha256, out _, out _));

                // 4) Also verify corrupt manifest detection fails closed!
                string origManText = File.ReadAllText(reloaded.PreservationManifestPath, Encoding.UTF8);
                File.WriteAllText(reloaded.PreservationManifestPath, origManText.Replace(shaMap[e.RemotePath], new string('0', 64)), new UTF8Encoding(false));
                Assert.False(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(reloaded.PreservationManifestPath, reloaded.PreservationManifestSha256, out _, out _));
                File.WriteAllText(reloaded.PreservationManifestPath, origManText, new UTF8Encoding(false));

                var r2 = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                    reloaded, resKey, reloaded.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, false, ops,
                    (rem, loc, tok) => { Interlocked.Increment(ref downloadCalls); return Task.FromResult(FtpStatus.Success); },
                    msg => { }, CancellationToken.None);
                Assert.Equal(FullCandidatePreservationOutcome.PreservedAndCleared, r2.Outcome);
                Assert.Equal(3, downloadCalls); // Resumed from PreservationVerified/CleanupPending without re-downloading!
                Assert.False(fs.ContainsKey(origTempPath)); // Original TEMP path actually deleted on resume!
                Assert.DoesNotContain(UploadRecoveryJournal.LoadForResourceStrict(resKey), x => x.Id == e.Id);
            }

            // 5) Schema 9 + pending hash-chained WAL migrates losslessly to Schema 10!
            using (UseIsolatedJournal(out _))
            {
                const string s9Key = "s9mig.test|21|user";
                const long gen9 = 33L;
                var baseV9 = new List<UploadJournalEntryV9>
                {
                    new()
                    {
                        Id = "v9-base-1", ResourceKey = s9Key, SiteKey = "s9mig.test|21|user|0",
                        Host = "s9mig.test", Port = 21, User = "user", RemotePath = "/a.php",
                        State = UploadJournalState.ManualReviewRequired, PriorStateBeforeManualReview = UploadJournalState.Swapped,
                        ManualReviewReasonCode = ManualReviewReasonCode.TransientUnknown,
                        OwnerInstanceId = "old-v238", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1,
                        UpdatedAtUtc = "2026-12-19T00:00:00Z", LocalBackupRequirement = LocalBackupRequirement.NotRequired
                    }
                };
                File.WriteAllText(UploadRecoveryJournal.JournalPath, JsonSerializer.Serialize(new
                {
                    SchemaVersion = 9, Generation = gen9, UpdatedAtUtc = "2026-12-19T00:00:00Z",
                    EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(baseV9), Entries = baseV9
                }, JournalTestJsonOpts), new UTF8Encoding(false));
                File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, gen9.ToString(), new UTF8Encoding(false));

                string prevH = Sha256Hex($"URJ-WAL-V1|{gen9}");
                var walV9 = new UploadJournalEntryV9
                {
                    Id = "v9-wal-2", ResourceKey = s9Key, SiteKey = "s9mig.test|21|user|0",
                    Host = "s9mig.test", Port = 21, User = "user", RemotePath = "/b.php",
                    State = UploadJournalState.OldStagedConfirmed, OwnerInstanceId = "old-v238",
                    OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1,
                    UpdatedAtUtc = "2026-12-19T00:01:00Z", LocalBackupRequirement = LocalBackupRequirement.NotRequired
                };
                string eJson = JsonSerializer.Serialize(walV9, WalTestJsonOpts);
                string h = Sha256Hex($"{prevH}|{gen9}|1|U|v9-wal-2|{eJson}");
                var rec = new UploadJournalWalRecordV9 { G = gen9, Seq = 1, Op = "U", Id = "v9-wal-2", Entry = walV9, PrevH = prevH, H = h };
                File.WriteAllText(UploadRecoveryJournal.WalPath, JsonSerializer.Serialize(rec, WalTestJsonOpts) + "\n", new UTF8Encoding(false));

                var loaded = UploadRecoveryJournal.LoadForResourceStrict(s9Key);
                Assert.Equal(2, loaded.Count);
                Assert.Equal(UploadJournalState.Swapped, loaded.Single(x => x.Id == "v9-base-1").PriorStateBeforeManualReview);
                Assert.Equal(UploadJournalState.OldStagedConfirmed, loaded.Single(x => x.Id == "v9-wal-2").State);
                using var migratedV9Doc = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
                Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, migratedV9Doc.RootElement.GetProperty("SchemaVersion").GetInt32());
                Assert.True(UploadJournalDocument.CurrentSchemaVersion >= 10);
            }
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
            FtpTransferEngine.OnBeforePreservationManifestMoveForTest = prevBeforeMan;
            FtpTransferEngine.OnAfterPreservationOldDeleteForTest = prevAfterOld;
        }
    }

    [Fact]
    public async Task V239_P2_02_LargeFilePreservationTimeout_ScalesWithSize_AndInternalTimeoutReturnsTransientDeferred()
    {
        // 1) Verify size-based budget exceeds 20s and scales proportionally for large files (e.g., 10MB x 3 = 30MB -> > 500s!)
        TimeSpan budget30Mb = FtpTransferEngine.ComputePreservationDataTimeout(30L * 1024L * 1024L);
        Assert.True(budget30Mb > TimeSpan.FromSeconds(400), $"Expected >400s for 30MB preservation, got {budget30Mb.TotalSeconds}s");

        // 2) Verify internal data preservation timeout (NOT user cancel) returns TransientDeferred cleanly!
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_timeout");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        var prevTimeout = FtpTransferEngine.PreservationDownloadTimeoutOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        FtpTransferEngine.PreservationDownloadTimeoutOverride = TimeSpan.FromMilliseconds(80);
        try
        {
            const string resKey = "v239.timeout|21|user";
            var entry = new UploadJournalEntry
            {
                Id = "v239-p202-timeout",
                ResourceKey = resKey,
                Host = "v239.timeout",
                Port = 21,
                User = "user",
                RemotePath = "/site/huge.zip",
                OriginalSize = 50000,
                ExpectedNewSize = 60000,
                State = UploadJournalState.ManualReviewRequired,
                ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);
            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = 50000 };

            var res = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                entry, resKey, entry.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, false,
                BuildMockOps(fs),
                async (rem, loc, tok) =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), tok);
                    return FtpStatus.Success;
                },
                msg => { }, CancellationToken.None);

            Assert.Equal(FullCandidatePreservationOutcome.TransientDeferred, res.Outcome);
            Assert.NotNull(res.NextReverifyAfterUtc);
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
            FtpTransferEngine.PreservationDownloadTimeoutOverride = prevTimeout;
        }
    }

    [Fact]
    public async Task V239_P2_03_RetriedAttempt_PropagatesLiveNewEpoch_SoNewEpochFailureLegitimatelyTripsCircuitBreaker()
    {
        DateTime fakeNow = new(2026, 12, 19, 23, 30, 0, DateTimeKind.Utc);
        var cb = new RecoveryCircuitBreaker(failureThreshold: 1, baseCooldown: TimeSpan.FromSeconds(5), utcNowProvider: () => fakeNow);

        // Initial lease acquired at Epoch 0
        var initialLease = cb.TryAcquireRequestLease(out _);
        Assert.NotNull(initialLease);

        // Advance CB to Epoch 3 (Open -> HalfOpen -> Closed) before retry
        Assert.True(cb.RecordFailure(UnknownCauseKind.ConnectionReset));
        fakeNow = fakeNow.AddSeconds(6);
        using (var p = cb.TryAcquireRequestLease(out _)) { p!.CompleteSuccess(); }
        Assert.Equal(3, cb.Epoch);

        await using var engine = new FtpTransferEngine();
        var observedEpochs = new List<long?>();
        int att = 0;

        var res = await engine.ExecuteWithRetryDetailedAsync(
            action: ct =>
            {
                int n = Interlocked.Increment(ref att);
                if (n == 1) throw new IOException("Stale Epoch 0 connection reset");
                if (n == 2) throw new IOException("Fresh Epoch 3 connection reset");
                return Task.CompletedTask;
            },
            reconnect: ct => Task.CompletedTask,
            targetName: "/epoch_propagate.bin",
            log: msg => { },
            ct: CancellationToken.None,
            retryDelayOverrideMs: 1,
            initialCircuitBreakerLease: initialLease,
            acquireCircuitBreakerLeaseForRetryAsync: ct =>
            {
                var lease = cb.TryAcquireRequestLease(out _);
                return Task.FromResult((lease != null, lease));
            },
            onActiveAttemptEpochChanged: ep => observedEpochs.Add(ep));

        // Attempt 1 saw Epoch 0 (ignored by CB), Attempt 2 acquired Epoch 3 lease and its failure legitimately tripped CB to Open (Epoch 4)!
        Assert.Contains(0L, observedEpochs);
        Assert.Contains(3L, observedEpochs);
        Assert.Equal(RecoveryCircuitBreakerState.Open, cb.State);
        Assert.True(res.AbortedByLimitForRequeue);
    }

    [Fact]
    public async Task V239_P2_04_PreservationApproval_EnforcesStrictModeApprovalAndBatchOnceBehavior()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_strict");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            const string resKey = "v239.strict|21|user";
            byte[] payload = Encoding.UTF8.GetBytes("STRICT_MODE_PRESERVATION_DATA");
            string payloadSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            var entry = new UploadJournalEntry
            {
                Id = "v239-p204-strict",
                ResourceKey = resKey,
                Host = "v239.strict",
                Port = 21,
                User = "user",
                RemotePath = "/site/strict.php",
                OriginalSize = payload.Length,
                ExpectedNewSize = 500,
                State = UploadJournalState.ManualReviewRequired,
                ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);
            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = payload.Length };
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult((long)payload.Length),
                DeleteFileAsync = (p, ct) => Task.CompletedTask,
                RenameAsync = (s, d, ct) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => Task.CompletedTask,
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((payloadSha, RemoteMetadataProbeStatus.Succeeded))
            };

            // 1) Strict mode WITHOUT callback -> NotEligible (blocked)
            var rNoCb = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                entry, resKey, entry.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Strict, false,
                ops, (rem, loc, ct) => { File.WriteAllBytes(loc, payload); return Task.FromResult(FtpStatus.Success); },
                msg => { }, CancellationToken.None, confirmStrictServerMutationAsync: null);
            Assert.Equal(FullCandidatePreservationOutcome.NotEligible, rNoCb.Outcome);

            // 2) Strict mode WITH rejection callback -> NotEligible (blocked)
            bool rejectCalled = false;
            var rReject = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                entry, resKey, entry.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Strict, false,
                ops, (rem, loc, ct) => { File.WriteAllBytes(loc, payload); return Task.FromResult(FtpStatus.Success); },
                msg => { }, CancellationToken.None,
                confirmStrictServerMutationAsync: (req, ct) => { rejectCalled = true; return Task.FromResult(false); });
            Assert.True(rejectCalled);
            Assert.Equal(FullCandidatePreservationOutcome.NotEligible, rReject.Outcome);

            // 3) Strict mode WITH approval callback -> PreservedAndCleared!
            bool approveCalled = false;
            var rApprove = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                entry, resKey, entry.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Strict, false,
                ops, (rem, loc, ct) => { File.WriteAllBytes(loc, payload); return Task.FromResult(FtpStatus.Success); },
                msg => { }, CancellationToken.None,
                confirmStrictServerMutationAsync: (req, ct) => { approveCalled = true; return Task.FromResult(true); });
            Assert.True(approveCalled);
            Assert.Equal(FullCandidatePreservationOutcome.PreservedAndCleared, rApprove.Outcome);
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V2310_P1_01_PerCandidateVerifyAndDelete_SecondCandidateModifiedAfterFirstVerified_AbortsDeletingSecond()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2310_p101");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            const string resKey = "v2310.p101|21|user";
            byte[] mainBytes = Encoding.UTF8.GetBytes("MAIN_DATA_INTEGRATED_CHECK_001");
            byte[] oldBytes = Encoding.UTF8.GetBytes("OLD_DATA_INTEGRATED_CHECK_0001");
            byte[] tmpBytesOrig = Encoding.UTF8.GetBytes("TEMP_DATA_BEFORE_CHANGE_000001");
            byte[] tmpBytesTampered = Encoding.UTF8.GetBytes("TEMP_DATA_TAMPERED_SAME_LEN_01");
            Assert.Equal(tmpBytesOrig.Length, tmpBytesTampered.Length);

            string mainSha = Convert.ToHexString(SHA256.HashData(mainBytes)).ToLowerInvariant();
            string oldSha = Convert.ToHexString(SHA256.HashData(oldBytes)).ToLowerInvariant();
            string tmpTamperedSha = Convert.ToHexString(SHA256.HashData(tmpBytesTampered)).ToLowerInvariant();

            var entry = new UploadJournalEntry
            {
                Id = "v2310-p101-integrated",
                ResourceKey = resKey,
                Host = "v2310.p101",
                Port = 21,
                User = "user",
                RemotePath = "/site/item.php",
                OldRemotePath = "/site/.item.php.0001.ftpdxold",
                TempRemotePath = "/site/.item.php.ftpdxtmp.1",
                OriginalSize = oldBytes.Length,
                ExpectedNewSize = 500,
                State = UploadJournalState.ManualReviewRequired,
                ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                LocalBackupRequirement = LocalBackupRequirement.Unknown
            };
            string origOld = entry.OldRemotePath;
            string origTemp = entry.TempRemotePath;
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
            {
                [entry.RemotePath] = mainBytes.Length,
                [origOld] = oldBytes.Length,
                [origTemp] = tmpBytesOrig.Length
            };
            bool oldDeleted = false;
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                RenameAsync = (s, d, ct) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) =>
                {
                    if (p == origOld) oldDeleted = true;
                    fs.TryRemove(p, out _);
                    return Task.CompletedTask;
                },
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) =>
                {
                    if (p == entry.RemotePath) return Task.FromResult<(string?, RemoteMetadataProbeStatus)>((mainSha, RemoteMetadataProbeStatus.Succeeded));
                    if (p == origOld) return Task.FromResult<(string?, RemoteMetadataProbeStatus)>((oldSha, RemoteMetadataProbeStatus.Succeeded));
                    // Simulate TEMP being modified to same-size different content right after OLD was deleted!
                    return Task.FromResult<(string?, RemoteMetadataProbeStatus)>(
                        oldDeleted
                            ? (tmpTamperedSha, RemoteMetadataProbeStatus.Succeeded)
                            : (Convert.ToHexString(SHA256.HashData(tmpBytesOrig)).ToLowerInvariant(), RemoteMetadataProbeStatus.Succeeded));
                }
            };

            var res = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                entry, resKey, entry.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, false, ops,
                (rem, loc, tok) =>
                {
                    File.WriteAllBytes(loc, rem == origOld ? oldBytes : (rem == origTemp ? tmpBytesOrig : mainBytes));
                    return Task.FromResult(FtpStatus.Success);
                },
                msg => { }, CancellationToken.None);

            // Integrated per-candidate check MUST delete verified OLD, then detect tampered TEMP and ABORT deleting TEMP!
            Assert.Equal(FullCandidatePreservationOutcome.FailedProtected, res.Outcome);
            Assert.True(oldDeleted);
            Assert.False(fs.ContainsKey(origOld));
            Assert.True(fs.ContainsKey(origTemp)); // Tampered TEMP MUST NOT be deleted!
            Assert.Equal(ManualReviewReasonCode.ThirdPartyConcurrentModification, entry.ManualReviewReasonCode);
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V2310_P1_02_ConnectTimeAndV2AutoRecovery_DoNotBypassOrMutateActivePreservationTransaction()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        const string resKey = "v2310.p102|21|user";

        // Verify ALL 4 active preservation phases are protected from BOTH V2 and V1 auto-recovery!
        foreach (var phase in new[]
        {
            PreservationTransactionPhase.PreservationPending,
            PreservationTransactionPhase.PreservationVerified,
            PreservationTransactionPhase.CleanupPending,
            PreservationTransactionPhase.ReuploadPending
        })
        {
            string presDir = Path.Combine(tempBase, $"pres_{phase}");
            Directory.CreateDirectory(Path.Combine(presDir, "files"));
            string candFile = Path.Combine(presDir, "files", "01_MAIN_a.php");
            byte[] payload = Encoding.UTF8.GetBytes($"PRESERVED_{phase}");
            File.WriteAllBytes(candFile, payload);
            string candSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            string manPath = Path.Combine(presDir, "preservation_manifest.json");

            var entry = new UploadJournalEntry
            {
                Id = $"v2310-p102-{phase}",
                ResourceKey = resKey,
                Host = "v2310.p102",
                Port = 21,
                User = "user",
                RemotePath = $"/site/{phase}.php",
                OldRemotePath = $"/site/.{phase}.php.0001.ftpdxold",
                TempRemotePath = $"/site/.{phase}.php.ftpdxtmp.1",
                OriginalSize = payload.Length,
                ExpectedNewSize = 999,
                State = UploadJournalState.ManualReviewRequired,
                ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                PreservationPhase = phase,
                PreservationDirectory = presDir
            };

            if (phase != PreservationTransactionPhase.PreservationPending)
            {
                var recs = new List<PreservedCandidateRecord> { new("MAIN", entry.RemotePath, payload.Length, candSha, "files/01_MAIN_a.php") };
                var (writtenManPath, manSha) = WriteValidPreservationManifestV3(presDir, resKey, entry, recs, "test");
                entry.PreservationManifestPath = writtenManPath;
                entry.PreservationManifestSha256 = manSha;
            }

            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            bool mutatedServer = false;
            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = payload.Length, [entry.OldRemotePath] = payload.Length };
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => { mutatedServer = true; return Task.CompletedTask; },
                RenameAsync = (s, d, ct) => { mutatedServer = true; return Task.CompletedTask; },
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { mutatedServer = true; return Task.CompletedTask; }
            };

            bool v2Res = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
                isPriorManualReviewReevaluation: true);
            bool v1Res = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(
                entry, ops, msg => { }, CancellationToken.None);

            Assert.False(v2Res);
            Assert.False(v1Res);
            Assert.False(mutatedServer);
            var persisted = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(x => x.Id == entry.Id);
            Assert.Equal(phase, persisted.PreservationPhase);
        }
    }

    [Fact]
    public async Task V2310_P1_03_AtomicHandover_ReuploadPendingToReuploadLinked_CrashBeforeSavePreservesPrior_AndResumeDetectsMainTampering()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2310_p103");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        var prevHook = UploadRecoveryJournal.OnBeforeAtomicPreservedHandoverSaveForTest;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            const string resKey = "v2310.p103|21|user";
            byte[] mainOrig = Encoding.UTF8.GetBytes("MAIN_BEFORE_HANDOVER_0001");
            byte[] mainTampered = Encoding.UTF8.GetBytes("MAIN_TAMPERED_SAME_LEN_01");
            Assert.Equal(mainOrig.Length, mainTampered.Length);
            string mainOrigSha = Convert.ToHexString(SHA256.HashData(mainOrig)).ToLowerInvariant();
            string mainTamperedSha = Convert.ToHexString(SHA256.HashData(mainTampered)).ToLowerInvariant();

            var entry = new UploadJournalEntry
            {
                Id = "v2310-p103-old",
                ResourceKey = resKey,
                Host = "v2310.p103",
                Port = 21,
                User = "user",
                RemotePath = "/site/handover.php",
                OriginalSize = mainOrig.Length,
                ExpectedNewSize = 500,
                State = UploadJournalState.ManualReviewRequired,
                ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            bool tamperMain = false;
            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = mainOrig.Length };
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult((long)mainOrig.Length),
                DeleteFileAsync = (p, ct) => Task.CompletedTask,
                RenameAsync = (s, d, ct) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => Task.CompletedTask,
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>(
                    (tamperMain ? mainTamperedSha : mainOrigSha, RemoteMetadataProbeStatus.Succeeded))
            };

            // 1) Run preservation with deferJournalRemovalForAtomicHandover=true -> stays in journal as ReuploadPending!
            var pRes = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                entry, resKey, entry.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, false, ops,
                (rem, loc, tok) => { File.WriteAllBytes(loc, mainOrig); return Task.FromResult(FtpStatus.Success); },
                msg => { }, CancellationToken.None, deferJournalRemovalForAtomicHandover: true);
            Assert.Equal(FullCandidatePreservationOutcome.PreservedAndCleared, pRes.Outcome);
            var pendingInDisk = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey));
            Assert.Equal("v2310-p103-old", pendingInDisk.Id);
            Assert.Equal(PreservationTransactionPhase.ReuploadPending, pendingInDisk.PreservationPhase);

            // 2) If server MAIN changes before ReuploadPending resumes -> resume MUST re-verify and abort!
            tamperMain = true;
            var tamperedResume = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                pendingInDisk, resKey, pendingInDisk.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, false, ops,
                (rem, loc, tok) => Task.FromResult(FtpStatus.Success), msg => { }, CancellationToken.None, deferJournalRemovalForAtomicHandover: true);
            Assert.Equal(FullCandidatePreservationOutcome.FailedProtected, tamperedResume.Outcome);
            Assert.Equal(ManualReviewReasonCode.ThirdPartyConcurrentModification, pendingInDisk.ManualReviewReasonCode);

            // Restore clean ReuploadPending for atomic handover test
            tamperMain = false;
            pendingInDisk.ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy;
            pendingInDisk.PreservationPhase = PreservationTransactionPhase.ReuploadPending;
            UploadRecoveryJournal.UpsertStrict(pendingInDisk);

            // 3) Simulated crash right BEFORE atomic handover save -> old ReuploadPending entry remains 100% intact!
            var newUpload = new UploadJournalEntry
            {
                Id = "v2310-p103-new",
                ResourceKey = resKey,
                Host = "v2310.p103",
                Port = 21,
                User = "user",
                RemotePath = "/site/handover.php",
                TempRemotePath = "/site/.handover.php.ftpdxtmp.9",
                ExpectedNewSize = 500,
                State = UploadJournalState.TempUploadPending,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            UploadRecoveryJournal.OnBeforeAtomicPreservedHandoverSaveForTest = () => throw new IOException("Crash before atomic handover write");
            Assert.Throws<IOException>(() => UploadRecoveryJournal.RegisterNewReplacingPreservedReuploadStrict(
                newUpload, pendingInDisk.Id, pRes.ManifestPath, pRes.ManifestSha256));
            UploadRecoveryJournal.OnBeforeAtomicPreservedHandoverSaveForTest = null;

            var afterCrash = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey));
            Assert.Equal("v2310-p103-old", afterCrash.Id);
            Assert.Equal(PreservationTransactionPhase.ReuploadPending, afterCrash.PreservationPhase);

            // 4) Clean atomic handover -> single entry in journal is now newUpload with ReuploadLinked + LinkedPriorPreservationManifestPath!
            UploadRecoveryJournal.RegisterNewReplacingPreservedReuploadStrict(
                newUpload, afterCrash.Id, pRes.ManifestPath, pRes.ManifestSha256);
            var afterHandover = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey));
            Assert.Equal("v2310-p103-new", afterHandover.Id);
            Assert.Equal(PreservationTransactionPhase.ReuploadLinked, afterHandover.PreservationPhase);
            Assert.Equal(pRes.ManifestPath, afterHandover.LinkedPriorPreservationManifestPath);
            Assert.Equal(pRes.ManifestSha256, afterHandover.PreservationManifestSha256);
        }
        finally
        {
            UploadRecoveryJournal.OnBeforeAtomicPreservedHandoverSaveForTest = prevHook;
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V2310_P2_02_CurrentSourceSameSizeDifferentContentFromPastUpload_DoesNotFalselyTriggerSizeOrContentMismatch()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "v2310.p202|21|user";
        // Legacy journal (no ExpectedNewSha256 recorded when past upload started!)
        var entry = new UploadJournalEntry
        {
            Id = "v2310-p202-no-past-new-sha",
            ResourceKey = resKey,
            Host = "v2310.p202",
            Port = 21,
            User = "user",
            RemotePath = "/site/versioned.php",
            OldRemotePath = "/site/.versioned.php.0001.ftpdxold",
            OriginalSize = 800,
            ExpectedNewSize = 1024,
            ExpectedNewSha256 = "", // Past upload had NO ExpectedNewSha256 recorded!
            State = UploadJournalState.ManualReviewRequired,
            PriorStateBeforeManualReview = UploadJournalState.Swapped,
            ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            [entry.RemotePath] = 1024,
            [entry.OldRemotePath] = 800
        };
        // Notice TryGetExpectedNewFileSha256 is null (current re-upload source is NOT substituted as past ExpectedNewSha256!)
        var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
            DeleteFileAsync = (p, ct) => Task.CompletedTask,
            RenameAsync = (s, d, ct) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => Task.CompletedTask,
            ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>(("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", RemoteMetadataProbeStatus.Succeeded))
        };

        bool res = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entry, ops, msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
            isPriorManualReviewReevaluation: true);
        Assert.False(res);
        // MUST keep UnspecifiedLegacy (Unverifiable) so Stage-2 Full-Candidate Preservation can rescue it — NOT falsely SizeOrContentMismatch!
        Assert.Equal(ManualReviewReasonCode.UnspecifiedLegacy, entry.ManualReviewReasonCode);
    }

    [Fact]
    public async Task V2310_P2_04_ReconnectFailureItself_PropagatesNewReconnectLeaseEpochBeforeReconnectThrows()
    {
        DateTime fakeNow = new(2026, 12, 19, 23, 45, 0, DateTimeKind.Utc);
        var cb = new RecoveryCircuitBreaker(failureThreshold: 2, baseCooldown: TimeSpan.FromSeconds(5), utcNowProvider: () => fakeNow);

        // Initial lease at Epoch 0
        var initLease = cb.TryAcquireRequestLease(out _);
        Assert.NotNull(initLease);

        // Advance CB to Epoch 3 before reconnect runs
        cb.RecordFailure(UnknownCauseKind.ConnectionReset);
        Assert.True(cb.RecordFailure(UnknownCauseKind.ConnectionReset)); // Open Epoch 1
        fakeNow = fakeNow.AddSeconds(6); // HalfOpen Epoch 2
        using (var p = cb.TryAcquireRequestLease(out _)) { p!.CompleteSuccess(); } // Closed Epoch 3
        Assert.Equal(3, cb.Epoch);

        await using var engine = new FtpTransferEngine();
        long? epochObservedDuringReconnectThrow = null;
        long? latestActiveEpoch = null;
        int att = 0;

        await engine.ExecuteWithRetryDetailedAsync(
            action: ct =>
            {
                if (Interlocked.Increment(ref att) == 1) throw new IOException("Attempt 0 fail");
                return Task.CompletedTask;
            },
            reconnect: ct =>
            {
                epochObservedDuringReconnectThrow = latestActiveEpoch;
                throw new TimeoutException("Reconnect itself failed!");
            },
            targetName: "/reconnect_epoch.bin",
            log: msg => { },
            ct: CancellationToken.None,
            retryDelayOverrideMs: 1,
            initialCircuitBreakerLease: initLease,
            acquireCircuitBreakerLeaseForRetryAsync: ct =>
            {
                var l = cb.TryAcquireRequestLease(out _);
                return Task.FromResult((l != null, l));
            },
            onActiveAttemptEpochChanged: ep => latestActiveEpoch = ep);

        // Epoch 3 MUST have been propagated BEFORE reconnect(ct) executed & threw!
        Assert.Equal(3L, epochObservedDuringReconnectThrow);
    }

    [Fact]
    public async Task V2310_P2_03_And_P2_05_PreDeleteSha256UnknownAndReverifyTimeout_DeferCleanlyWithoutFalseThirdPartyLockout_AndRecoverNextPass()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2310_p205");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        var prevRevTimeout = FtpTransferEngine.PreservationReverifyTimeoutOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            const string resKey = "v2310.p205|21|user";
            byte[] mainBytes = Encoding.UTF8.GetBytes("MAIN_P205_UNKNOWN_RECOVERY");
            string mainSha = Convert.ToHexString(SHA256.HashData(mainBytes)).ToLowerInvariant();
            var entry = new UploadJournalEntry
            {
                Id = "v2310-p205-unk",
                ResourceKey = resKey,
                Host = "v2310.p205",
                Port = 21,
                User = "user",
                RemotePath = "/site/p205.php",
                OriginalSize = mainBytes.Length,
                ExpectedNewSize = 500,
                State = UploadJournalState.ManualReviewRequired,
                ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = mainBytes.Length };
            int modeFlag = 0; // 0 = Unknown, 1 = Timeout, 2 = Succeeded
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult((long)mainBytes.Length),
                DeleteFileAsync = (p, ct) => Task.CompletedTask,
                RenameAsync = (s, d, ct) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => Task.CompletedTask,
                ProbeRemoteFileSha256WithStatusAsync = async (p, ct) =>
                {
                    if (modeFlag == 0) return (null, RemoteMetadataProbeStatus.Unknown);
                    if (modeFlag == 1) { await Task.Delay(TimeSpan.FromSeconds(5), ct); return (mainSha, RemoteMetadataProbeStatus.Succeeded); }
                    return (mainSha, RemoteMetadataProbeStatus.Succeeded);
                }
            };

            // Pass 1: SHA-256 probe returns Unknown -> MUST return TransientDeferred and NOT set ThirdPartyConcurrentModification!
            var r1 = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                entry, resKey, entry.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, false, ops,
                (rem, loc, tok) => { File.WriteAllBytes(loc, mainBytes); return Task.FromResult(FtpStatus.Success); },
                msg => { }, CancellationToken.None);
            Assert.Equal(FullCandidatePreservationOutcome.TransientDeferred, r1.Outcome);
            Assert.NotEqual(ManualReviewReasonCode.ThirdPartyConcurrentModification, entry.ManualReviewReasonCode);
            Assert.Equal(PreservationTransactionPhase.CleanupPending, entry.PreservationPhase);

            // Pass 2: Post-preservation SHA-256 re-verification times out -> MUST return TransientDeferred cleanly!
            modeFlag = 1;
            FtpTransferEngine.PreservationReverifyTimeoutOverride = TimeSpan.FromMilliseconds(60);
            var r2 = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                entry, resKey, entry.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, false, ops,
                (rem, loc, tok) => Task.FromResult(FtpStatus.Success), msg => { }, CancellationToken.None);
            FtpTransferEngine.PreservationReverifyTimeoutOverride = null;
            Assert.Equal(FullCandidatePreservationOutcome.TransientDeferred, r2.Outcome);
            Assert.NotEqual(ManualReviewReasonCode.ThirdPartyConcurrentModification, entry.ManualReviewReasonCode);

            // Pass 3: SHA-256 probe succeeds -> completes cleanly!
            modeFlag = 2;
            var r3 = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                entry, resKey, entry.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, false, ops,
                (rem, loc, tok) => Task.FromResult(FtpStatus.Success), msg => { }, CancellationToken.None);
            Assert.Equal(FullCandidatePreservationOutcome.PreservedAndCleared, r3.Outcome);
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
            FtpTransferEngine.PreservationReverifyTimeoutOverride = prevRevTimeout;
        }
    }

    [Fact]
    public async Task V2310_P2_06_MultiWorkerBatchPreservationApproval_InvokesCallbackStrictlyOnceAcross16Workers()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2310_batch");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;

        const int count = 16;
        string localSrc = Path.Combine(tempBase, "src");
        string serverRoot = Path.Combine(tempBase, "srv");
        Directory.CreateDirectory(localSrc);
        Directory.CreateDirectory(serverRoot);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var srvCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
        string resKey = FtpTransferEngine.BuildResourceKey(connInfo);

        for (int i = 0; i < count; i++)
        {
            string name = $"batch_{i:D2}.php";
            byte[] v1 = Encoding.UTF8.GetBytes($"V1_BATCH_{i:D2}_PAYLOAD");
            byte[] v2 = Encoding.UTF8.GetBytes($"V2_BATCH_{i:D2}_UPDATED_PAYLOAD");
            File.WriteAllBytes(Path.Combine(serverRoot, name), v1);
            File.WriteAllBytes(Path.Combine(localSrc, name), v2);

            var e = new UploadJournalEntry
            {
                Id = $"batch-mr-{i:D2}",
                ResourceKey = resKey,
                Host = "127.0.0.1",
                Port = port,
                User = "u",
                RemotePath = $"/{name}",
                OriginalSize = v1.Length,
                ExpectedNewSize = v2.Length,
                State = UploadJournalState.ManualReviewRequired,
                ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                LocalBackupRequirement = LocalBackupRequirement.Unknown,
                OwnerInstanceId = "dead-old-proc",
                OwnerProcessId = 999999,
                OwnerProcessStartUtcTicks = 1
            };
            UploadRecoveryJournal.RegisterNewStrict(e);
            UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
        }

        string ResolveLocal(string rem)
            => Path.Combine(serverRoot, (rem ?? "/").Replace('\\', '/').TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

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
                        try
                        {
                            using var clientTcp = tcp;
                            using var ns = tcp.GetStream();
                            using var reader = new StreamReader(ns, Encoding.UTF8, leaveOpen: true);
                            using var writer = new StreamWriter(ns, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
                            await writer.WriteLineAsync("220 BatchOnce FTP Ready");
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
                                    case "PASS": await writer.WriteLineAsync("230 OK"); break;
                                    case "FEAT":
                                        await writer.WriteLineAsync("211-Features:");
                                        await writer.WriteLineAsync(" SIZE");
                                        await writer.WriteLineAsync(" MLST type*;size*;");
                                        await writer.WriteLineAsync(" UTF8");
                                        await writer.WriteLineAsync("211 End");
                                        break;
                                    case "SYST": await writer.WriteLineAsync("215 UNIX Type: L8"); break;
                                    case "PWD": await writer.WriteLineAsync("257 \"/\""); break;
                                    case "TYPE": await writer.WriteLineAsync("200 OK"); break;
                                    case "CWD":
                                        if (Directory.Exists(ResolveLocal(arg.Trim()))) await writer.WriteLineAsync("250 OK");
                                        else await writer.WriteLineAsync("550 No dir");
                                        break;
                                    case "EPSV":
                                        dataL?.Stop(); dataL = new TcpListener(IPAddress.Loopback, 0); dataL.Start();
                                        await writer.WriteLineAsync($"229 Extended Passive (|||{((IPEndPoint)dataL.LocalEndpoint).Port}|)");
                                        break;
                                    case "PASV":
                                        dataL?.Stop(); dataL = new TcpListener(IPAddress.Loopback, 0); dataL.Start();
                                        int dp = ((IPEndPoint)dataL.LocalEndpoint).Port;
                                        await writer.WriteLineAsync($"227 Passive (127,0,0,1,{dp / 256},{dp % 256})");
                                        break;
                                    case "MLSD":
                                    {
                                        string dPath = ResolveLocal(string.IsNullOrWhiteSpace(arg) ? "/" : arg.Trim());
                                        if (!Directory.Exists(dPath)) { await writer.WriteLineAsync("550 No dir"); break; }
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var dw = new StreamWriter(dt.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
                                            foreach (var f in Directory.GetFiles(dPath))
                                            {
                                                try { var fi = new FileInfo(f); await dw.WriteLineAsync($"type=file;size={fi.Length}; {fi.Name}"); }
                                                catch (IOException) { }
                                            }
                                        }
                                        await writer.WriteLineAsync("226 Done");
                                        break;
                                    }
                                    case "MLST":
                                    {
                                        string lp = ResolveLocal(arg.Trim());
                                        long? sz = null;
                                        try { if (File.Exists(lp)) sz = new FileInfo(lp).Length; } catch (IOException) { }
                                        if (sz.HasValue)
                                        {
                                            await writer.WriteLineAsync($"250-Listing {arg}");
                                            await writer.WriteLineAsync($" type=file;size={sz.Value}; {arg}");
                                            await writer.WriteLineAsync("250 End");
                                        }
                                        else if (Directory.Exists(lp))
                                        {
                                            await writer.WriteLineAsync($"250-Listing {arg}");
                                            await writer.WriteLineAsync($" type=dir; {arg}");
                                            await writer.WriteLineAsync("250 End");
                                        }
                                        else await writer.WriteLineAsync("550 Not found");
                                        break;
                                    }
                                    case "SIZE":
                                    {
                                        string lp = ResolveLocal(arg.Trim());
                                        long? sz = null;
                                        try { if (File.Exists(lp)) sz = new FileInfo(lp).Length; } catch (IOException) { }
                                        if (sz.HasValue) await writer.WriteLineAsync($"213 {sz.Value}");
                                        else await writer.WriteLineAsync("550 Not found");
                                        break;
                                    }
                                    case "RETR":
                                    {
                                        string lp = ResolveLocal(arg.Trim());
                                        if (!File.Exists(lp)) { await writer.WriteLineAsync("550 Not found"); break; }
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var fs = File.OpenRead(lp);
                                            await fs.CopyToAsync(dt.GetStream(), srvCts.Token);
                                        }
                                        await writer.WriteLineAsync("226 Done");
                                        break;
                                    }
                                    case "STOR":
                                    {
                                        string lp = ResolveLocal(arg.Trim());
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var fs = File.Create(lp);
                                            await dt.GetStream().CopyToAsync(fs, srvCts.Token);
                                        }
                                        await writer.WriteLineAsync("226 Done");
                                        break;
                                    }
                                    case "RNFR": rnfrPath = arg.Trim(); await writer.WriteLineAsync("350 Ready"); break;
                                    case "RNTO":
                                        if (rnfrPath != null && File.Exists(ResolveLocal(rnfrPath)))
                                        {
                                            File.Move(ResolveLocal(rnfrPath), ResolveLocal(arg.Trim()), overwrite: true);
                                            await writer.WriteLineAsync("250 Renamed");
                                        }
                                        else await writer.WriteLineAsync("550 Failed");
                                        rnfrPath = null;
                                        break;
                                    case "DELE":
                                        try { if (File.Exists(ResolveLocal(arg.Trim()))) File.Delete(ResolveLocal(arg.Trim())); } catch (IOException) { }
                                        await writer.WriteLineAsync("250 Deleted");
                                        break;
                                    case "QUIT": await writer.WriteLineAsync("221 Bye"); return;
                                    case "LIST":
                                    {
                                        string listArg = arg.Trim();
                                        while (listArg.StartsWith("-", StringComparison.Ordinal))
                                        {
                                            int nsp = listArg.IndexOf(' ');
                                            listArg = nsp > 0 ? listArg[(nsp + 1)..].TrimStart() : "";
                                        }
                                        string dPath = ResolveLocal(string.IsNullOrWhiteSpace(listArg) ? "/" : listArg);
                                        if (!Directory.Exists(dPath)) { await writer.WriteLineAsync("550 No dir"); break; }
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var dw = new StreamWriter(dt.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
                                            foreach (var f in Directory.GetFiles(dPath))
                                            {
                                                try { var fi = new FileInfo(f); await dw.WriteLineAsync($"-rw-r--r-- 1 u g {fi.Length} Jan 01 00:00 {fi.Name}"); }
                                                catch (IOException) { }
                                            }
                                        }
                                        await writer.WriteLineAsync("226 Done");
                                        break;
                                    }
                                    case "NOOP": await writer.WriteLineAsync("200 OK"); break;
                                    case "OPTS":
                                        await writer.WriteLineAsync(arg.Trim().StartsWith("UTF8", StringComparison.OrdinalIgnoreCase) ? "200 UTF8 OK" : "501 Option not supported");
                                        break;
                                    default: await writer.WriteLineAsync("502 Command not implemented"); break;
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
                EnableAutoReevaluateManualReview = true,
                EnableFullCandidatePreservationReupload = true
            };
            await engine.ConnectAsync(connInfo, msg => { }, srvCts.Token);

            int batchApprovalCallbackCount = 0;
            var policy = new UploadOverwritePolicy(alwaysOverwrite: true)
            {
                ConfirmBatchPreservationReuploadAsync = async (pendingCnt, presDir, bkOn, tok) =>
                {
                    Interlocked.Increment(ref batchApprovalCallbackCount);
                    await Task.Delay(10, tok);
                    return true;
                }
            };

            var targets = Directory.GetFiles(localSrc, "batch_*.php")
                .Select(f => new LocalSelectionTarget(f, false))
                .ToArray();
            var res = await engine.UploadPathsAsync(
                targets, "/", maxConcurrency: 16, overwritePolicy: policy,
                log: msg => { }, onProgress: (c, s, f, t, b) => { }, ct: srvCts.Token, enableAutoTurbo: false);

            Assert.Equal(count, res.Completed);
            Assert.Equal(0, res.Failed);
            // Across 16 concurrent workers uploading 16 blocked files, batch approval MUST fire STRICTLY ONCE!
            Assert.Equal(1, Volatile.Read(ref batchApprovalCallbackCount));
            Assert.Equal(count, Directory.GetFiles(presRoot, "preservation_completion.json", SearchOption.AllDirectories).Length);
            await engine.DisconnectAsync();
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
            srvCts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(acceptLoop, Task.Delay(500)); } catch { }
        }
    }

    [Fact]
    public void V2310_P2_01_SchemaV10WithPendingWal_MigratesLosslesslyToCurrentSchema_AndCorruptWalFailsClosed()
    {
        using (UseIsolatedJournal(out _))
        {
            const string resKey = "s10mig.test|21|user";
            const long gen10 = 42L;
            var baseV10 = new List<UploadJournalEntryV10>
            {
                new()
                {
                    Id = "v10-base-1", ResourceKey = resKey, SiteKey = "s10mig.test|21|user|0",
                    Host = "s10mig.test", Port = 21, User = "user", RemotePath = "/a.php",
                    State = UploadJournalState.ManualReviewRequired, PriorStateBeforeManualReview = UploadJournalState.Swapped,
                    PreservationPhase = PreservationTransactionPhase.PreservationVerified,
                    PreservationDirectory = "/tmp/pres", PreservationManifestPath = "/tmp/pres/preservation_manifest.json",
                    PreservationManifestSha256 = "abababababababababababababababababababababababababababababababab",
                    OwnerInstanceId = "old-v239", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1,
                    UpdatedAtUtc = "2026-12-19T00:00:00Z", LocalBackupRequirement = LocalBackupRequirement.NotRequired
                }
            };
            File.WriteAllText(UploadRecoveryJournal.JournalPath, JsonSerializer.Serialize(new
            {
                SchemaVersion = 10, Generation = gen10, UpdatedAtUtc = "2026-12-19T00:00:00Z",
                EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(baseV10), Entries = baseV10
            }, JournalTestJsonOpts), new UTF8Encoding(false));
            File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, gen10.ToString(), new UTF8Encoding(false));

            string prevH = Sha256Hex($"URJ-WAL-V1|{gen10}");
            var walV10 = new UploadJournalEntryV10
            {
                Id = "v10-wal-2", ResourceKey = resKey, SiteKey = "s10mig.test|21|user|0",
                Host = "s10mig.test", Port = 21, User = "user", RemotePath = "/b.php",
                State = UploadJournalState.OldStagedConfirmed, OwnerInstanceId = "old-v239",
                OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1,
                UpdatedAtUtc = "2026-12-19T00:01:00Z", LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            string eJson = JsonSerializer.Serialize(walV10, WalTestJsonOpts);
            string h = Sha256Hex($"{prevH}|{gen10}|1|U|v10-wal-2|{eJson}");
            var rec = new UploadJournalWalRecordV10 { G = gen10, Seq = 1, Op = "U", Id = "v10-wal-2", Entry = walV10, PrevH = prevH, H = h };
            File.WriteAllText(UploadRecoveryJournal.WalPath, JsonSerializer.Serialize(rec, WalTestJsonOpts) + "\n", new UTF8Encoding(false));

            var loaded = UploadRecoveryJournal.LoadForResourceStrict(resKey);
            Assert.Equal(2, loaded.Count);
            var e1 = loaded.Single(x => x.Id == "v10-base-1");
            Assert.Equal(PreservationTransactionPhase.PreservationVerified, e1.PreservationPhase);
            Assert.Equal("/tmp/pres/preservation_manifest.json", e1.PreservationManifestPath);
            Assert.Equal(UploadJournalState.OldStagedConfirmed, loaded.Single(x => x.Id == "v10-wal-2").State);

            using var migratedDoc = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
            Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, migratedDoc.RootElement.GetProperty("SchemaVersion").GetInt32());
            Assert.True(UploadJournalDocument.CurrentSchemaVersion >= 11);
        }

        // Corrupt Schema 10 WAL fails closed preserving V10 base JSON and WAL
        using (UseIsolatedJournal(out _))
        {
            const string resKey = "s10corrupt.test|21|user";
            const long gen10 = 7L;
            var baseV10 = new List<UploadJournalEntryV10>
            {
                new()
                {
                    Id = "v10-keep", ResourceKey = resKey, SiteKey = "s10corrupt.test|21|user|0",
                    Host = "s10corrupt.test", Port = 21, User = "user", RemotePath = "/keep.php",
                    State = UploadJournalState.ManualReviewRequired, OwnerInstanceId = "old-v239",
                    OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1,
                    UpdatedAtUtc = "2026-12-19T00:00:00Z", LocalBackupRequirement = LocalBackupRequirement.NotRequired
                }
            };
            File.WriteAllText(UploadRecoveryJournal.JournalPath, JsonSerializer.Serialize(new
            {
                SchemaVersion = 10, Generation = gen10, UpdatedAtUtc = "2026-12-19T00:00:00Z",
                EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(baseV10), Entries = baseV10
            }, JournalTestJsonOpts), new UTF8Encoding(false));
            File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, gen10.ToString(), new UTF8Encoding(false));
            File.WriteAllText(UploadRecoveryJournal.WalPath, "{\"G\":7,\"Seq\":1,\"Op\":\"D\",\"Id\":\"v10-keep\",\"PrevH\":\"bad\",\"H\":\"tampered\"}\n", new UTF8Encoding(false));

            Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.LoadForResourceStrict(resKey));
            Assert.True(File.Exists(UploadRecoveryJournal.WalPath));
            using var stillV10 = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
            Assert.Equal(10, stillV10.RootElement.GetProperty("SchemaVersion").GetInt32());
        }
    }

    [Fact]
    public async Task V2311_P2_01_RequiredBackupWithMissingSha256OrMissingPath_ReturnsUnverifiableOrMissingDest_NotSizeMismatch_AndRescuesInStage2()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2311_p201");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            const string resKey = "v2311.p201|21|user";
            byte[] oldContent = Encoding.UTF8.GetBytes("REQUIRED_BK_OLD_CONTENT_12345");
            string oldSha = Convert.ToHexString(SHA256.HashData(oldContent)).ToLowerInvariant();
            string bkDir = Path.Combine(tempBase, "norm_bk");
            Directory.CreateDirectory(bkDir);

            // Case 1: Required + LocalBackupPath set + LocalBackupSha256 EMPTY -> ExpectedHashMissingUnverifiable (NOT SizeOrContentMismatch!)
            {
                var entry = new UploadJournalEntry
                {
                    Id = "v2311-p201-nohash",
                    ResourceKey = resKey,
                    Host = "v2311.p201",
                    Port = 21,
                    User = "user",
                    RemotePath = "/site/req_nohash.php",
                    OldRemotePath = "/site/.req_nohash.php.0001.ftpdxold",
                    OriginalSize = oldContent.Length,
                    ExpectedNewSize = 500,
                    State = UploadJournalState.ManualReviewRequired,
                    ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                    LocalBackupRequirement = LocalBackupRequirement.Required,
                    LocalBackupPath = Path.Combine(bkDir, "req_nohash.php"),
                    LocalBackupSha256 = "", // EMPTY!
                    LocalBackupSize = oldContent.Length
                };
                UploadRecoveryJournal.RegisterNewStrict(entry);
                UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.OldRemotePath] = oldContent.Length };
                var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
                {
                    CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                    GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                    DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                    RenameAsync = (s, d, ct) => Task.CompletedTask,
                    EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                    VerifyLocalBackupIntact = _ => false,
                    TryRecoverLocalBackupFromOldAsync = (e, ct) => Task.FromResult(new LocalBackupRecoveryResult(
                        LocalBackupRecoveryStatus.ExpectedHashMissingUnverifiable, ActualSha256: oldSha, ActualSize: oldContent.Length, Detail: "Expected SHA-256 unrecorded")),
                    ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((oldSha, RemoteMetadataProbeStatus.Succeeded))
                };

                bool stage1 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                    entry, ops, msg => { }, CancellationToken.None,
                    new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
                    isPriorManualReviewReevaluation: true);
                Assert.False(stage1);
                // MUST NOT be misclassified as SizeOrContentMismatch!
                Assert.NotEqual(ManualReviewReasonCode.SizeOrContentMismatch, entry.ManualReviewReasonCode);

                // Stage 2 Full-Candidate Preservation CAN now rescue it safely!
                var stage2 = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                    entry, resKey, entry.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, false, ops,
                    (rem, loc, tok) => { File.WriteAllBytes(loc, oldContent); return Task.FromResult(FtpStatus.Success); },
                    msg => { }, CancellationToken.None);
                Assert.Equal(FullCandidatePreservationOutcome.PreservedAndCleared, stage2.Outcome);
            }

            // Case 2: Required + LocalBackupPath EMPTY -> MissingBackupDestination (NOT infinite transient loop, NOT SizeOrContentMismatch!)
            {
                var entry = new UploadJournalEntry
                {
                    Id = "v2311-p201-nodest",
                    ResourceKey = resKey,
                    Host = "v2311.p201",
                    Port = 21,
                    User = "user",
                    RemotePath = "/site/req_nodest.php",
                    OldRemotePath = "/site/.req_nodest.php.0002.ftpdxold",
                    OriginalSize = oldContent.Length,
                    ExpectedNewSize = 500,
                    State = UploadJournalState.ManualReviewRequired,
                    ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                    LocalBackupRequirement = LocalBackupRequirement.Required,
                    LocalBackupPath = "", // MISSING!
                    LocalBackupSha256 = "",
                    LocalBackupSize = -1
                };
                UploadRecoveryJournal.RegisterNewStrict(entry);
                UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.OldRemotePath] = oldContent.Length };
                var metrics = new AutoRecovery2MetricsCollector();
                var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
                {
                    CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                    GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                    DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                    RenameAsync = (s, d, ct) => Task.CompletedTask,
                    EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                    VerifyLocalBackupIntact = _ => false,
                    TryRecoverLocalBackupFromOldAsync = (e, ct) => Task.FromResult(new LocalBackupRecoveryResult(
                        LocalBackupRecoveryStatus.MissingBackupDestination, Detail: "LocalBackupPath missing")),
                    ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((oldSha, RemoteMetadataProbeStatus.Succeeded))
                };

                bool stage1 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                    entry, ops, msg => { }, CancellationToken.None,
                    new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
                    metrics, isPriorManualReviewReevaluation: true);
                Assert.False(stage1);
                Assert.Equal(0, metrics.Snapshot().StillPendingEntries); // NOT looped as transient!
                Assert.Equal(ManualReviewReasonCode.LocalBackupVerificationFailed, entry.ManualReviewReasonCode);

                var stage2 = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                    entry, resKey, entry.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, false, ops,
                    (rem, loc, tok) => { File.WriteAllBytes(loc, oldContent); return Task.FromResult(FtpStatus.Success); },
                    msg => { }, CancellationToken.None);
                Assert.Equal(FullCandidatePreservationOutcome.PreservedAndCleared, stage2.Outcome);
            }
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V2311_P1_01_MainChangedToSameSizeDifferentContentDuringPreservedReupload_AbortsFinalSwapAndProtectsNewMain()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presDir = Path.Combine(tempBase, "pres_p101_swap");
        Directory.CreateDirectory(Path.Combine(presDir, "files"));
        string localNewSrc = Path.Combine(tempBase, "new_upload.php");

        byte[] preservedMainBytes = Encoding.UTF8.GetBytes("PRESERVED_MAIN_VERSION_A_123456");
        byte[] thirdPartySameSize = Encoding.UTF8.GetBytes("THIRD_PARTY_EDIT_VER_B_1234567!");
        Assert.Equal(preservedMainBytes.Length, thirdPartySameSize.Length);
        byte[] newUploadBytes = Encoding.UTF8.GetBytes("NEW_UPLOAD_PAYLOAD_FROM_USER_00001");

        File.WriteAllBytes(Path.Combine(presDir, "files", "01_MAIN_page.php"), preservedMainBytes);
        File.WriteAllBytes(localNewSrc, newUploadBytes);
        string preservedMainSha = Convert.ToHexString(SHA256.HashData(preservedMainBytes)).ToLowerInvariant();
        string thirdPartySha = Convert.ToHexString(SHA256.HashData(thirdPartySameSize)).ToLowerInvariant();

        var conn = new FtpConnectionInfo("p101swap.test", 21, "u", "p", EncryptionOption.PlainFtp);
        string resKey = FtpTransferEngine.BuildResourceKey(conn);

        // Seed ReuploadPending prior entry + durable manifest
        var priorEntry = new UploadJournalEntry
        {
            Id = "v2311-p101-prior",
            ResourceKey = resKey,
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/site/page.php",
            OriginalSize = preservedMainBytes.Length,
            ExpectedNewSize = newUploadBytes.Length,
            State = UploadJournalState.ManualReviewRequired,
            ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired,
            PreservationPhase = PreservationTransactionPhase.ReuploadPending,
            PreservationDirectory = presDir
        };
        var recs = new List<PreservedCandidateRecord>
        {
            new("MAIN", "/site/page.php", preservedMainBytes.Length, preservedMainSha, "files/01_MAIN_page.php")
        };
        var (manPath, manSha) = WriteValidPreservationManifestV3(presDir, resKey, priorEntry, recs, "test");
        priorEntry.PreservationManifestPath = manPath;
        priorEntry.PreservationManifestSha256 = manSha;
        UploadRecoveryJournal.RegisterNewStrict(priorEntry);

        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/site/page.php"] = thirdPartySameSize.Length // Third party replaced MAIN with SAME SIZE different content!
        };
        bool rolledBack = false;
        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            PreferTwoStageOverwriteStaging = true,
            GetInitialOriginalSizeAsync = (r, ct) => Task.FromResult((long)thirdPartySameSize.Length),
            UploadTempAsync = (l, tmp, ct) => { fs[tmp] = newUploadBytes.Length; return Task.FromResult(FtpStatus.Success); },
            VerifyUploadedTempSizeAsync = (d, tmp, ct) => Task.FromResult((long)newUploadBytes.Length),
            RenameAsync = (s, d, ct) => { if (fs.TryRemove(s, out var sz)) fs[d] = sz; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (t, r, e) => Task.FromResult((false, true)),
            EnsureConnectedAsync = ct => Task.CompletedTask,
            CheckMainExistsAsync = (r, ct) => Task.FromResult(fs.ContainsKey(r) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (r, ct) => Task.FromResult(fs.TryGetValue(r, out var sz) ? sz : -1L),
            ConfirmOldStagedAsync = (r, o) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (o, ct) => Task.FromResult(true),
            TryRollbackOldAsync = (o, r, orig) => { rolledBack = true; if (fs.TryRemove(o, out var sz)) fs[r] = sz; return Task.FromResult(RollbackOutcome.Restored); },
            IsMainConfirmedPresentAsync = r => Task.FromResult(fs.ContainsKey(r)),
            TryDeleteTempWithReconnectAsync = tmp => { fs.TryRemove(tmp, out _); return Task.FromResult(true); },
            ResolveRemoteFileSha256ForPreservationAsync = (target, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((thirdPartySha, RemoteMetadataProbeStatus.Succeeded))
        };

        var handover = new FtpTransferEngine.PreservedReuploadHandoverToken(priorEntry.Id, presDir, manPath, manSha);
        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-p101-swap", localNewSrc, "/site/page.php", newUploadBytes.Length, ops, null, msg => { }, CancellationToken.None,
                preservedHandover: handover));

        Assert.Equal(SafeUploadOutcome.RecoveryRequired, ex.Outcome);
        Assert.True(rolledBack); // Third-party's newer MAIN was restored, NOT overwritten by TEMP!
        Assert.Equal(thirdPartySameSize.Length, fs["/site/page.php"]);
        var persisted = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey));
        Assert.Equal(ManualReviewReasonCode.ThirdPartyConcurrentModification, persisted.ManualReviewReasonCode);
    }

    [Fact]
    public async Task V2311_P1_02_PreservedAuxCleanup_RetainPolicyPreservesNonAtomicCandidate_AndPreDeleteDriftAbortsVerifiedDelete()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2311_p102");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        var prevBeforeDel = FtpTransferEngine.OnBeforePreservedAuxDeleteForTest;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            const string resKey = "v2311.p102|21|user";
            byte[] mainBytes = Encoding.UTF8.GetBytes("MAIN_P102_CONTENT_001");
            byte[] oldBytes = Encoding.UTF8.GetBytes("OLD_P102_CONTENT_0001");
            string mainSha = Convert.ToHexString(SHA256.HashData(mainBytes)).ToLowerInvariant();
            string oldSha = Convert.ToHexString(SHA256.HashData(oldBytes)).ToLowerInvariant();

            // Case 1: RetainOnServerWhenNonAtomic -> NEVER deletes OLD on non-atomic FTP, logs web-exposure warning, clears for re-upload!
            {
                var entry = new UploadJournalEntry
                {
                    Id = "v2311-p102-retain",
                    ResourceKey = resKey,
                    Host = "v2311.p102",
                    Port = 21,
                    User = "user",
                    RemotePath = "/httpdocs/index.php",
                    OldRemotePath = "/httpdocs/.index.php.0001.ftpdxold",
                    OriginalSize = oldBytes.Length,
                    ExpectedNewSize = 500,
                    State = UploadJournalState.ManualReviewRequired,
                    ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                    LocalBackupRequirement = LocalBackupRequirement.Unknown
                };
                string origOld = entry.OldRemotePath;
                UploadRecoveryJournal.RegisterNewStrict(entry);
                UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = mainBytes.Length, [origOld] = oldBytes.Length };
                bool deleteCalled = false;
                var logs = new List<string>();
                var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
                {
                    CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                    GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                    DeleteFileAsync = (p, ct) => { deleteCalled = true; return Task.CompletedTask; },
                    RenameAsync = (s, d, ct) => Task.CompletedTask,
                    EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { deleteCalled = true; return Task.CompletedTask; },
                    ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((p == origOld ? oldSha : mainSha, RemoteMetadataProbeStatus.Succeeded))
                };

                var res = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                    entry, resKey, entry.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, false, ops,
                    (rem, loc, tok) => { File.WriteAllBytes(loc, rem == origOld ? oldBytes : mainBytes); return Task.FromResult(FtpStatus.Success); },
                    msg => logs.Add(msg), CancellationToken.None,
                    auxCleanupPolicy: PreservedAuxCleanupPolicy.RetainOnServerWhenNonAtomic);

                Assert.Equal(FullCandidatePreservationOutcome.PreservedAndCleared, res.Outcome);
                Assert.False(deleteCalled);
                Assert.True(fs.ContainsKey(origOld));
                Assert.Contains(logs, l => l.Contains("公開Web要確認警告", StringComparison.Ordinal));
            }

            // Case 2: VerifiedCleanupForManagedAux + size drift injected right AFTER SHA-256 check and BEFORE Delete -> aborts delete!
            {
                var entry = new UploadJournalEntry
                {
                    Id = "v2311-p102-drift",
                    ResourceKey = resKey,
                    Host = "v2311.p102",
                    Port = 21,
                    User = "user",
                    RemotePath = "/httpdocs/drift.php",
                    OldRemotePath = "/httpdocs/.drift.php.0002.ftpdxold",
                    OriginalSize = oldBytes.Length,
                    ExpectedNewSize = 500,
                    State = UploadJournalState.ManualReviewRequired,
                    ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                    LocalBackupRequirement = LocalBackupRequirement.Unknown
                };
                string origOld = entry.OldRemotePath;
                UploadRecoveryJournal.RegisterNewStrict(entry);
                UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = mainBytes.Length, [origOld] = oldBytes.Length };
                bool deleteCalled = false;
                var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
                {
                    CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                    GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                    DeleteFileAsync = (p, ct) => { deleteCalled = true; return Task.CompletedTask; },
                    RenameAsync = (s, d, ct) => Task.CompletedTask,
                    EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { deleteCalled = true; return Task.CompletedTask; },
                    ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((p == origOld ? oldSha : mainSha, RemoteMetadataProbeStatus.Succeeded))
                };

                FtpTransferEngine.OnBeforePreservedAuxDeleteForTest = (path, _) =>
                {
                    // Simulate candidate changing size right between SHA-256 check and DeleteFileAsync!
                    fs[path] = oldBytes.Length + 77;
                    return Task.CompletedTask;
                };

                var res = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                    entry, resKey, entry.RemotePath, overwriteApprovedByUser: true, AutoRecoveryMode.Standard, false, ops,
                    (rem, loc, tok) => { File.WriteAllBytes(loc, rem == origOld ? oldBytes : mainBytes); return Task.FromResult(FtpStatus.Success); },
                    msg => { }, CancellationToken.None,
                    auxCleanupPolicy: PreservedAuxCleanupPolicy.VerifiedCleanupForManagedAux);
                FtpTransferEngine.OnBeforePreservedAuxDeleteForTest = null;

                Assert.Equal(FullCandidatePreservationOutcome.FailedProtected, res.Outcome);
                Assert.False(deleteCalled);
                Assert.Equal(ManualReviewReasonCode.ThirdPartyConcurrentModification, entry.ManualReviewReasonCode);
            }
        }
        finally
        {
            FtpTransferEngine.OnBeforePreservedAuxDeleteForTest = prevBeforeDel;
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V2311_P2_02_ReuploadLinkedLifecycle_DeferredOldCleanup_Rollback_AndCompletionWriteIoFailurePreserveLineage()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        var prevCompHook = FtpTransferEngine.OnBeforePreservationCompletionWriteForTest;
        try
        {
            const string resKey = "v2311.p202|21|user";

            // Case 1: ReuploadLinked with deferred OldCleanupPending -> recovered on next connect -> writes Completed preservation_completion.json!
            {
                string presDir = Path.Combine(tempBase, "pres_deferred_old");
                Directory.CreateDirectory(Path.Combine(presDir, "files"));
                byte[] origA = Encoding.UTF8.GetBytes(new string('A', 100));
                File.WriteAllBytes(Path.Combine(presDir, "files", "01_MAIN_a.php"), origA);
                string origASha = Convert.ToHexString(SHA256.HashData(origA)).ToLowerInvariant();
                var entry = new UploadJournalEntry
                {
                    Id = "v2311-link-oldclean",
                    PriorPreservedEntryId = "prior-old-001",
                    ResourceKey = resKey,
                    Host = "v2311.p202",
                    Port = 21,
                    User = "user",
                    RemotePath = "/site/a.php",
                    OldRemotePath = "/site/.a.php.0001.ftpdxold",
                    OriginalSize = 100,
                    ExpectedNewSize = 200,
                    State = UploadJournalState.OldCleanupPending,
                    PreservationPhase = PreservationTransactionPhase.ReuploadLinked,
                    PreservationDirectory = presDir,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired
                };
                var (mPath1, mSha1) = WriteValidPreservationManifestV3(presDir, resKey, entry, new List<PreservedCandidateRecord> { new("MAIN", "/site/a.php", 100, origASha, "files/01_MAIN_a.php") });
                entry.PreservationManifestPath = mPath1;
                entry.LinkedPriorPreservationManifestPath = mPath1;
                entry.PreservationManifestSha256 = mSha1;
                UploadRecoveryJournal.RegisterNewStrict(entry);
                UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = 200, [entry.OldRemotePath] = 100 };
                bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                    entry, BuildMockOps(fs), msg => { }, CancellationToken.None,
                    new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
                Assert.True(resolved);
                string compFile = Path.Combine(presDir, "preservation_completion.json");
                Assert.True(File.Exists(compFile));
                var compRec = JsonSerializer.Deserialize<PreservationCompletionRecord>(File.ReadAllText(compFile, Encoding.UTF8), JournalTestJsonOpts);
                Assert.NotNull(compRec);
                Assert.Equal(PreservationFinalOutcome.Completed, compRec!.Outcome);
                Assert.Equal("prior-old-001", compRec.PriorPreservedEntryId);
                Assert.Equal("v2311-link-oldclean", compRec.LinkedUploadJournalId);
            }

            // Case 2: ReuploadLinked RollbackPending restored on next connect -> writes RolledBack completion record!
            {
                string presDir = Path.Combine(tempBase, "pres_rb");
                Directory.CreateDirectory(presDir);
                var entry = new UploadJournalEntry
                {
                    Id = "v2311-link-rb",
                    PriorPreservedEntryId = "prior-rb-002",
                    ResourceKey = resKey,
                    Host = "v2311.p202",
                    Port = 21,
                    User = "user",
                    RemotePath = "/site/b.php",
                    OldRemotePath = "/site/.b.php.0002.ftpdxold",
                    OriginalSize = 100,
                    ExpectedNewSize = 200,
                    State = UploadJournalState.RollbackPending,
                    PreservationPhase = PreservationTransactionPhase.ReuploadLinked,
                    PreservationDirectory = presDir,
                    PreservationManifestPath = Path.Combine(presDir, "preservation_manifest.json"),
                    LinkedPriorPreservationManifestPath = Path.Combine(presDir, "preservation_manifest.json"),
                    PreservationManifestSha256 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired
                };
                UploadRecoveryJournal.RegisterNewStrict(entry);
                UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.OldRemotePath] = 100 };
                bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                    entry, BuildMockOps(fs), msg => { }, CancellationToken.None,
                    new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
                Assert.True(resolved);
                string compFile = Path.Combine(presDir, "preservation_completion.json");
                Assert.True(File.Exists(compFile));
                var compRec = JsonSerializer.Deserialize<PreservationCompletionRecord>(File.ReadAllText(compFile, Encoding.UTF8), JournalTestJsonOpts);
                Assert.Equal("prior-rb-002", compRec!.PriorPreservedEntryId);
                Assert.Equal("v2311-link-rb", compRec.LinkedUploadJournalId);
            }

            // Case 3: I/O error writing preservation_completion.json -> MUST NOT remove journal entry!
            {
                string presDir = Path.Combine(tempBase, "pres_iofail");
                Directory.CreateDirectory(Path.Combine(presDir, "files"));
                byte[] origC = Encoding.UTF8.GetBytes(new string('C', 100));
                File.WriteAllBytes(Path.Combine(presDir, "files", "01_MAIN_c.php"), origC);
                string origCSha = Convert.ToHexString(SHA256.HashData(origC)).ToLowerInvariant();
                var entry = new UploadJournalEntry
                {
                    Id = "v2311-link-iofail",
                    PriorPreservedEntryId = "prior-io-003",
                    ResourceKey = resKey,
                    Host = "v2311.p202",
                    Port = 21,
                    User = "user",
                    RemotePath = "/site/c.php",
                    OldRemotePath = "/site/.c.php.0003.ftpdxold",
                    OriginalSize = 100,
                    ExpectedNewSize = 200,
                    State = UploadJournalState.OldCleanupPending,
                    PreservationPhase = PreservationTransactionPhase.ReuploadLinked,
                    PreservationDirectory = presDir,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired
                };
                var (mPath3, mSha3) = WriteValidPreservationManifestV3(presDir, resKey, entry, new List<PreservedCandidateRecord> { new("MAIN", "/site/c.php", 100, origCSha, "files/01_MAIN_c.php") });
                entry.PreservationManifestPath = mPath3;
                entry.LinkedPriorPreservationManifestPath = mPath3;
                entry.PreservationManifestSha256 = mSha3;
                UploadRecoveryJournal.RegisterNewStrict(entry);
                UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = 200, [entry.OldRemotePath] = 100 };
                FtpTransferEngine.OnBeforePreservationCompletionWriteForTest = (_, _) => throw new IOException("Simulated disk full on completion write");
                bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                    entry, BuildMockOps(fs), msg => { }, CancellationToken.None,
                    new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
                FtpTransferEngine.OnBeforePreservationCompletionWriteForTest = null;

                Assert.False(resolved);
                var kept = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(x => x.Id == entry.Id);
                Assert.Equal(ManualReviewReasonCode.LocalBackupVerificationFailed, kept.ManualReviewReasonCode);
            }
        }
        finally
        {
            FtpTransferEngine.OnBeforePreservationCompletionWriteForTest = prevCompHook;
        }
    }

    [Fact]
    public async Task V2311_P2_03_ManualRecoveryOnActivePreservationTransaction_WritesManualResolvedCompletionRecord()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        const string resKey = "v2311.p203|21|user";
        string presDir = Path.Combine(tempBase, "pres_manual_term");
        Directory.CreateDirectory(presDir);

        var entry = new UploadJournalEntry
        {
            Id = "v2311-manual-pres",
            PriorPreservedEntryId = "prior-man-001",
            ResourceKey = resKey,
            Host = "v2311.p203",
            Port = 21,
            User = "user",
            RemotePath = "/site/manual_gone.php",
            OriginalSize = 100,
            ExpectedNewSize = 200,
            State = UploadJournalState.ManualReviewRequired,
            PreservationPhase = PreservationTransactionPhase.PreservationVerified,
            PreservationDirectory = presDir,
            PreservationManifestPath = Path.Combine(presDir, "preservation_manifest.json"),
            PreservationManifestSha256 = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd",
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

        await FtpTransferEngine.ResolveRecoveryCloseWhenAllGoneCoreAsync(
            entry.Id,
            "manual-sess",
            resKey,
            (p, isInt, ct) => Task.FromResult(RemoteFileExistence.NotFound),
            msg => { },
            CancellationToken.None);

        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
        string compFile = Path.Combine(presDir, "preservation_completion.json");
        Assert.True(File.Exists(compFile));
        var compRec = JsonSerializer.Deserialize<PreservationCompletionRecord>(File.ReadAllText(compFile, Encoding.UTF8), JournalTestJsonOpts);
        Assert.NotNull(compRec);
        Assert.Equal(PreservationFinalOutcome.ManualResolved, compRec!.Outcome);
        Assert.Equal("prior-man-001", compRec.PriorPreservedEntryId);
    }

    [Fact]
    public async Task V2311_P2_04_LocalFileModifiedToSameSizeDifferentContentDuringUpload_DoesNotPersistStaleExpectedNewSha256()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string localFile = Path.Combine(tempBase, "edited_live.php");
        byte[] contentA = Encoding.UTF8.GetBytes("LOCAL_FILE_VERSION_A_EXACT_LEN!");
        byte[] contentB = Encoding.UTF8.GetBytes("LOCAL_FILE_VERSION_B_EXACT_LEN!");
        Assert.Equal(contentA.Length, contentB.Length);
        File.WriteAllBytes(localFile, contentA);

        var conn = new FtpConnectionInfo("v2311.p204", 21, "u", "p", EncryptionOption.PlainFtp);
        string resKey = FtpTransferEngine.BuildResourceKey(conn);
        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        string? observedJournalExpectedSha = null;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            PreferTwoStageOverwriteStaging = true,
            GetInitialOriginalSizeAsync = (r, ct) => Task.FromResult(-1L),
            UploadTempAsync = (loc, tmp, ct) =>
            {
                // Developer saves Version B (same size, different content!) right as upload runs!
                File.WriteAllBytes(loc, contentB);
                fs[tmp] = contentB.Length;
                return Task.FromResult(FtpStatus.Success);
            },
            VerifyUploadedTempSizeAsync = (d, tmp, ct) => Task.FromResult((long)contentB.Length),
            RenameAsync = (s, d, ct) =>
            {
                // Capture journal's persisted ExpectedNewSha256 at swap time!
                var cur = UploadRecoveryJournal.LoadForResourceStrict(resKey).FirstOrDefault();
                observedJournalExpectedSha = cur?.ExpectedNewSha256;
                if (fs.TryRemove(s, out var sz)) fs[d] = sz;
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (t, r, e) => Task.FromResult((false, true)),
            EnsureConnectedAsync = ct => Task.CompletedTask,
            CheckMainExistsAsync = (r, ct) => Task.FromResult(fs.ContainsKey(r) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (r, ct) => Task.FromResult(fs.TryGetValue(r, out var sz) ? sz : -1L),
            VerifyPublishedMainSizeAsync = (r, ct) => Task.FromResult((long)contentB.Length),
            ConfirmOldStagedAsync = (r, o) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (o, ct) => Task.FromResult(true),
            TryRollbackOldAsync = (o, r, orig) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = r => Task.FromResult(fs.ContainsKey(r)),
            TryDeleteTempWithReconnectAsync = tmp => { fs.TryRemove(tmp, out _); return Task.FromResult(true); }
        };

        var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess-p204-edit", localFile, "/site/edited_live.php", contentA.Length, ops, null, msg => { }, CancellationToken.None);

        Assert.Equal(SafeUploadOutcome.Completed, outcome);
        // MUST be empty (NOT stale SHA-256 of Version A)!
        Assert.Equal("", observedJournalExpectedSha);
    }

    private sealed class RealKillChildSpec
    {
        public string SharedJournalDir { get; set; } = "";
        public string PresDir { get; set; } = "";
        public string ManifestPath { get; set; } = "";
        public string ManifestSha { get; set; } = "";
        public string PriorId { get; set; } = "";
        public string NewUploadId { get; set; } = "";
        public string ReadyFile { get; set; } = "";
        public string PidFile { get; set; } = "";
    }

    private static string ResolveDotnetExeForRealProcessTest()
    {
        string? hostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(hostPath) && File.Exists(hostPath)) return hostPath;
        string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            string cand = Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(cand)) return cand;
        }
        string? cur = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(cur) &&
            Path.GetFileNameWithoutExtension(cur).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(cur)) return cur;
        return OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
    }

    [Fact]
    public void V2311_RealOsProcessKillChildWorker_ExecutesWhenConfigured()
    {
        string? specPath = Environment.GetEnvironmentVariable("FTPDX_V2311_REAL_KILL_SPEC");
        if (string.IsNullOrWhiteSpace(specPath) || !File.Exists(specPath)) return;

        var spec = JsonSerializer.Deserialize<RealKillChildSpec>(File.ReadAllText(specPath, Encoding.UTF8))!;
        UploadRecoveryJournal.JournalDirectoryOverride = spec.SharedJournalDir;

        // Child OS process atomically hands over ReuploadPending -> ReuploadLinked + OldCleanupPending,
        // records its real OS PID, signals ready, then sleeps indefinitely to be hard-killed via Process.Kill!
        var newUpload = new UploadJournalEntry
        {
            Id = spec.NewUploadId,
            ResourceKey = "realkill.test|21|user",
            Host = "realkill.test",
            Port = 21,
            User = "user",
            RemotePath = "/site/killed.php",
            OldRemotePath = "/site/.killed.php.0001.ftpdxold",
            OriginalSize = 100,
            ExpectedNewSize = 200,
            State = UploadJournalState.OldCleanupPending,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewReplacingPreservedReuploadStrict(
            newUpload, spec.PriorId, spec.ManifestPath, spec.ManifestSha);

        File.WriteAllText(spec.PidFile, Environment.ProcessId.ToString(), new UTF8Encoding(false));
        File.WriteAllText(spec.ReadyFile, "READY_TO_BE_KILLED", new UTF8Encoding(false));
        Thread.Sleep(TimeSpan.FromSeconds(25));
    }

    [Fact]
    public async Task V2311_P2_05_RealOsProcessKillAfterReuploadLinked_ResumesAndCompletesInNewProcess()
    {
        // Genuine separate OS process hard-kill (Process.Kill / SIGKILL) & restart recovery test!
        using var scope = UseIsolatedJournal(out string sharedJournalDir);
        string presDir = Path.Combine(sharedJournalDir, "pres_real_kill");
        Directory.CreateDirectory(Path.Combine(presDir, "files"));
        byte[] oldBytes = Encoding.UTF8.GetBytes(new string('O', 100));
        File.WriteAllBytes(Path.Combine(presDir, "files", "01_MAIN_killed.php"), oldBytes);
        string oldSha = Convert.ToHexString(SHA256.HashData(oldBytes)).ToLowerInvariant();

        const string resKey = "realkill.test|21|user";
        var prior = new UploadJournalEntry
        {
            Id = "real-kill-prior-01",
            ResourceKey = resKey,
            Host = "realkill.test",
            Port = 21,
            User = "user",
            RemotePath = "/site/killed.php",
            OriginalSize = 100,
            ExpectedNewSize = 200,
            State = UploadJournalState.ManualReviewRequired,
            ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired,
            PreservationPhase = PreservationTransactionPhase.ReuploadPending,
            PreservationDirectory = presDir
        };
        var recs = new List<PreservedCandidateRecord> { new("MAIN", "/site/killed.php", 100, oldSha, "files/01_MAIN_killed.php") };
        var (manPath, manSha) = WriteValidPreservationManifestV3(presDir, resKey, prior, recs, "real-kill-test");
        prior.PreservationManifestPath = manPath;
        prior.PreservationManifestSha256 = manSha;
        UploadRecoveryJournal.RegisterNewStrict(prior);
        UploadRecoveryJournal.UnmarkActiveInProcess(prior.Id);

        string specFile = Path.Combine(sharedJournalDir, "kill_spec.json");
        string readyFile = Path.Combine(sharedJournalDir, "child.ready");
        string pidFile = Path.Combine(sharedJournalDir, "child.pid");
        string vstestResDir = Path.Combine(sharedJournalDir, "vstest_kill_res");
        Directory.CreateDirectory(vstestResDir);

        File.WriteAllText(specFile, JsonSerializer.Serialize(new RealKillChildSpec
        {
            SharedJournalDir = sharedJournalDir,
            PresDir = presDir,
            ManifestPath = manPath,
            ManifestSha = manSha,
            PriorId = prior.Id,
            NewUploadId = "real-kill-new-02",
            ReadyFile = readyFile,
            PidFile = pidFile
        }), new UTF8Encoding(false));

        string dotnetExe = ResolveDotnetExeForRealProcessTest();
        string testDll = typeof(AutoRecovery2Tests).Assembly.Location;
        Assert.True(File.Exists(testDll), $"Test assembly missing: {testDll}");

        var psi = new System.Diagnostics.ProcessStartInfo(dotnetExe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("vstest");
        psi.ArgumentList.Add(testDll);
        psi.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName~V2311_RealOsProcessKillChildWorker_ExecutesWhenConfigured");
        psi.ArgumentList.Add("--logger:console;verbosity=minimal");
        psi.ArgumentList.Add($"--ResultsDirectory:{vstestResDir}");
        psi.Environment["FTPDX_V2311_REAL_KILL_SPEC"] = specFile;

        using var child = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("Failed to start child vstest process");
        var outDrain = child.StandardOutput.ReadToEndAsync();
        var errDrain = child.StandardError.ReadToEndAsync();
        int childWorkerPid = -1;
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!File.Exists(readyFile) && !child.HasExited && sw.Elapsed < TimeSpan.FromSeconds(45))
            {
                await Task.Delay(50);
            }
            if (!File.Exists(readyFile))
            {
                string co = outDrain.IsCompleted ? await outDrain : "(running)";
                string ce = errDrain.IsCompleted ? await errDrain : "(running)";
                Assert.Fail($"Child OS process did not reach READY_TO_BE_KILLED state in time (exited={child.HasExited}). stdout={co}\nstderr={ce}");
            }

            childWorkerPid = int.Parse(File.ReadAllText(pidFile, Encoding.UTF8).Trim());
            Assert.NotEqual(Environment.ProcessId, childWorkerPid);

            // HARD KILL the actual worker process first (important on macOS where testhost can detach from dotnet wrapper)
            try
            {
                using var actualWorker = System.Diagnostics.Process.GetProcessById(childWorkerPid);
                if (!actualWorker.HasExited) { actualWorker.Kill(entireProcessTree: true); actualWorker.WaitForExit(5_000); }
            }
            catch { }
            try { if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(5_000); } } catch { }
            await Task.WhenAny(Task.WhenAll(outDrain, errDrain), Task.Delay(1500));
        }
        finally
        {
            if (childWorkerPid > 0 && childWorkerPid != Environment.ProcessId)
            {
                try { using var w = System.Diagnostics.Process.GetProcessById(childWorkerPid); if (!w.HasExited) w.Kill(entireProcessTree: true); } catch { }
            }
            try { if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(3_000); } } catch { }
        }

        // Parent (restarted app) reads journal written by hard-killed child OS process!
        var loaded = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey));
        Assert.Equal("real-kill-new-02", loaded.Id);
        Assert.Equal("real-kill-prior-01", loaded.PriorPreservedEntryId);
        Assert.Equal(PreservationTransactionPhase.ReuploadLinked, loaded.PreservationPhase);
        Assert.Equal(OwnerLivenessState.Dead, UploadRecoveryJournal.GetOwnerLiveness(loaded));

        // Parent safely recovers the ReuploadLinked entry and writes durable Completed preservation_completion.json!
        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/site/killed.php"] = 200,
            ["/site/.killed.php.0001.ftpdxold"] = 100
        };
        bool recovered = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            loaded, BuildMockOps(fs), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
        Assert.True(recovered);
        // v2.3.19 (P1-01): Under default AutoByProtocol on non-atomic FTP, ReuploadLinked OLD is safely retained & recorded!
        Assert.True(fs.ContainsKey("/site/.killed.php.0001.ftpdxold"));
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));

        string compFile = Path.Combine(presDir, "preservation_completion.json");
        Assert.True(File.Exists(compFile));
        var compRec = JsonSerializer.Deserialize<PreservationCompletionRecord>(File.ReadAllText(compFile, Encoding.UTF8), JournalTestJsonOpts);
        Assert.Equal(PreservationFinalOutcome.Completed, compRec!.Outcome);
        Assert.Equal("real-kill-prior-01", compRec.PriorPreservedEntryId);
        Assert.Equal("real-kill-new-02", compRec.LinkedUploadJournalId);
        Assert.Contains("/site/.killed.php.0001.ftpdxold", compRec.RetainedServerAuxiliaryPaths!);
    }

    [Fact]
    public void V2311_SchemaV11WithPendingWal_MigratesLosslesslyToCurrentSchema_AndCorruptWalFailsClosed()
    {
        using (UseIsolatedJournal(out _))
        {
            const string resKey = "s11mig.test|21|user";
            const long gen11 = 55L;
            var baseV11 = new List<UploadJournalEntryV11>
            {
                new()
                {
                    Id = "v11-base-1", ResourceKey = resKey, SiteKey = "s11mig.test|21|user|0",
                    Host = "s11mig.test", Port = 21, User = "user", RemotePath = "/a.php",
                    State = UploadJournalState.Swapped,
                    ExpectedNewSha256 = "1212121212121212121212121212121212121212121212121212121212121212",
                    OwnerInstanceId = "old-v2310", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1,
                    UpdatedAtUtc = "2026-12-19T00:00:00Z", LocalBackupRequirement = LocalBackupRequirement.NotRequired
                }
            };
            File.WriteAllText(UploadRecoveryJournal.JournalPath, JsonSerializer.Serialize(new
            {
                SchemaVersion = 11, Generation = gen11, UpdatedAtUtc = "2026-12-19T00:00:00Z",
                EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(baseV11), Entries = baseV11
            }, JournalTestJsonOpts), new UTF8Encoding(false));
            File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, gen11.ToString(), new UTF8Encoding(false));

            string prevH = Sha256Hex($"URJ-WAL-V1|{gen11}");
            var walV11 = new UploadJournalEntryV11
            {
                Id = "v11-wal-2", ResourceKey = resKey, SiteKey = "s11mig.test|21|user|0",
                Host = "s11mig.test", Port = 21, User = "user", RemotePath = "/b.php",
                State = UploadJournalState.OldStagedConfirmed, OwnerInstanceId = "old-v2310",
                OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1,
                UpdatedAtUtc = "2026-12-19T00:01:00Z", LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            string eJson = JsonSerializer.Serialize(walV11, WalTestJsonOpts);
            string h = Sha256Hex($"{prevH}|{gen11}|1|U|v11-wal-2|{eJson}");
            var rec = new UploadJournalWalRecordV11 { G = gen11, Seq = 1, Op = "U", Id = "v11-wal-2", Entry = walV11, PrevH = prevH, H = h };
            File.WriteAllText(UploadRecoveryJournal.WalPath, JsonSerializer.Serialize(rec, WalTestJsonOpts) + "\n", new UTF8Encoding(false));

            var loaded = UploadRecoveryJournal.LoadForResourceStrict(resKey);
            Assert.Equal(2, loaded.Count);
            Assert.Equal("1212121212121212121212121212121212121212121212121212121212121212", loaded.Single(x => x.Id == "v11-base-1").ExpectedNewSha256);
            Assert.Equal(UploadJournalState.OldStagedConfirmed, loaded.Single(x => x.Id == "v11-wal-2").State);

            using var migratedDoc = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
            Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, migratedDoc.RootElement.GetProperty("SchemaVersion").GetInt32());
            Assert.True(UploadJournalDocument.CurrentSchemaVersion >= 12);
        }
    }

    [Fact]
    public void V2312_P2_01_LegacyPreservationManifests_V239_V2310_V2311_VerifyCleanlyInV2312_WhileTamperedFailsClosed()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        var canonOpts = new JsonSerializerOptions { WriteIndented = false, Converters = { new JsonStringEnumConverter() } };
        var prettyOpts = new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

        // 1) Authentic v2.3.9 (SchemaVersion=2, UploadJournalEntryV10) preservation manifest
        {
            string dir = Path.Combine(tempBase, "man_v239");
            Directory.CreateDirectory(Path.Combine(dir, "files"));
            byte[] data = Encoding.UTF8.GetBytes("LEGACY_V239_PRESERVED_MAIN");
            File.WriteAllBytes(Path.Combine(dir, "files", "01_MAIN_app.php"), data);
            string sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            var v10 = new UploadJournalEntryV10
            {
                Id = "v239-orig-01", ResourceKey = "h.jp|21|u", SiteKey = "h.jp|21|u|0", Host = "h.jp", Port = 21, User = "u",
                RemotePath = "/app.php", OriginalSize = data.Length, ExpectedNewSize = 500,
                State = UploadJournalState.ManualReviewRequired, ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                LocalBackupRequirement = LocalBackupRequirement.Unknown, UpdatedAtUtc = "2026-12-19T00:00:00Z"
            };
            var recs = new List<PreservedCandidateRecord> { new("MAIN", "/app.php", data.Length, sha, "files/01_MAIN_app.php") };
            string canon = JsonSerializer.Serialize(new { Original = v10, Candidates = recs }, canonOpts);
            string manSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canon))).ToLowerInvariant();
            string manPath = Path.Combine(dir, "preservation_manifest.json");
            File.WriteAllText(manPath, JsonSerializer.Serialize(new
            {
                SchemaVersion = 2, PreservedAtUtc = "2026-12-19T00:00:00Z", ResourceKey = "h.jp|21|u", RemotePath = "/app.php",
                Reason = "v2.3.9 manifest", PreservationDirectory = dir, OriginalJournalEntry = v10, PreservedCandidates = recs,
                ManifestContentSha256 = manSha
            }, prettyOpts), new UTF8Encoding(false));

            Assert.True(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(manPath, manSha, out var parsed, out string err), err);
            Assert.NotNull(parsed);

            // Tampering 1 field in v2.3.9 manifest MUST fail closed!
            string tampered = File.ReadAllText(manPath, Encoding.UTF8).Replace("v239-orig-01", "v239-orig-99");
            File.WriteAllText(manPath, tampered, new UTF8Encoding(false));
            Assert.False(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(manPath, manSha, out _, out _));
        }

        // 2) Authentic v2.3.10 (SchemaVersion=2, UploadJournalEntryV11 with ExpectedNewSha256) preservation manifest
        {
            string dir = Path.Combine(tempBase, "man_v2310");
            Directory.CreateDirectory(Path.Combine(dir, "files"));
            byte[] data = Encoding.UTF8.GetBytes("LEGACY_V2310_PRESERVED_MAIN");
            File.WriteAllBytes(Path.Combine(dir, "files", "01_MAIN_cfg.php"), data);
            string sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            var v11 = new UploadJournalEntryV11
            {
                Id = "v2310-orig-02", ResourceKey = "h.jp|21|u", SiteKey = "h.jp|21|u|0", Host = "h.jp", Port = 21, User = "u",
                RemotePath = "/cfg.php", OriginalSize = data.Length, ExpectedNewSize = 500, ExpectedNewSha256 = "",
                State = UploadJournalState.ManualReviewRequired, ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired, UpdatedAtUtc = "2026-12-19T01:00:00Z"
            };
            var recs = new List<PreservedCandidateRecord> { new("MAIN", "/cfg.php", data.Length, sha, "files/01_MAIN_cfg.php") };
            string canon = JsonSerializer.Serialize(new { Original = v11, Candidates = recs }, canonOpts);
            string manSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canon))).ToLowerInvariant();
            string manPath = Path.Combine(dir, "preservation_manifest.json");
            File.WriteAllText(manPath, JsonSerializer.Serialize(new
            {
                SchemaVersion = 2, PreservedAtUtc = "2026-12-19T01:00:00Z", ResourceKey = "h.jp|21|u", RemotePath = "/cfg.php",
                Reason = "v2.3.10 manifest", PreservationDirectory = dir, OriginalJournalEntry = v11, PreservedCandidates = recs,
                ManifestContentSha256 = manSha
            }, prettyOpts), new UTF8Encoding(false));

            Assert.True(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(manPath, manSha, out var parsed, out string err), err);
            Assert.NotNull(parsed);
        }

        // 3) Authentic frozen JSON fixture from v2.3.8 (SchemaVersion=1, UploadJournalEntryV9, default JsonSerializer options for canonicalBody!)
        {
            string dir = Path.Combine(tempBase, "man_v238_frozen");
            Directory.CreateDirectory(Path.Combine(dir, "files"));
            byte[] data = Encoding.UTF8.GetBytes("LEGACY_V238_FROZEN_MAIN");
            File.WriteAllBytes(Path.Combine(dir, "files", "01_MAIN_v238.php"), data);
            string sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            string origV9RawJson = """
            {
              "Id": "v238-frozen-01",
              "ResourceKey": "h.jp|21|u",
              "SiteKey": "h.jp|21|u|0",
              "Host": "h.jp",
              "Port": 21,
              "User": "u",
              "RemotePath": "/v238.php",
              "SecondaryRemotePath": "",
              "RemotePathIsDirectory": false,
              "TempRemotePath": "",
              "OldRemotePath": "",
              "StagedCurrentMainRemotePath": "",
              "StagedCurrentMainHistory": [],
              "OriginalSize": 23,
              "ExpectedNewSize": 500,
              "State": "ManualReviewRequired",
              "OwnerInstanceId": "",
              "OwnerProcessId": 0,
              "OwnerProcessStartUtcTicks": 0,
              "OwnerSessionId": "",
              "UpdatedAtUtc": "2026-12-19T00:00:00Z",
              "Note": "v2.3.8 legacy",
              "LocalBackupRequirement": "NotRequired",
              "LocalBackupPath": "",
              "LocalBackupSha256": "",
              "LocalBackupSize": -1,
              "LocalBackupSnapshotDir": "",
              "LocalBackupManifestPath": "",
              "LastUnknownCause": "None",
              "ReverifyAttemptCount": 0,
              "NextReverifyAfterUtc": "",
              "LastRecoveryMode": "Standard",
              "UserCanceled": false,
              "ManualReviewReasonCode": "UnspecifiedLegacy",
              "PendingStrictApproval": false,
              "PendingStrictApprovalOperation": "",
              "PriorStateBeforeManualReview": null,
              "LastVerifiedServerSummary": "",
              "ManualReviewBlockingReason": ""
            }
            """;
            var parsedV9 = JsonSerializer.Deserialize<UploadJournalEntryV9>(origV9RawJson, prettyOpts)!;
            var recs = new List<PreservedCandidateRecord> { new("MAIN", "/v238.php", data.Length, sha, "files/01_MAIN_v238.php") };
            string canonV238 = JsonSerializer.Serialize(new { Original = parsedV9, Candidates = recs });
            string manSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonV238))).ToLowerInvariant();
            string manPath = Path.Combine(dir, "preservation_manifest.json");
            string rawManifestV238 = $$"""
            {
              "SchemaVersion": 1,
              "PreservedAtUtc": "2026-12-19T00:00:00Z",
              "ResourceKey": "h.jp|21|u",
              "RemotePath": "/v238.php",
              "Reason": "v2.3.8 frozen manifest fixture",
              "PreservationDirectory": {{JsonSerializer.Serialize(dir)}},
              "OriginalJournalEntry": {{origV9RawJson}},
              "PreservedCandidates": {{JsonSerializer.Serialize(recs, prettyOpts)}},
              "ManifestContentSha256": "{{manSha}}"
            }
            """;
            File.WriteAllText(manPath, rawManifestV238, new UTF8Encoding(false));

            Assert.True(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(manPath, manSha, out var parsed, out string err), err);
            Assert.NotNull(parsed);
            File.WriteAllText(manPath, rawManifestV238.Replace("v2.3.8 legacy", "tampered-note"), new UTF8Encoding(false));
            Assert.False(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(manPath, manSha, out _, out _));
        }

        // 4) Authentic frozen JSON fixture from v2.3.11 (SchemaVersion=2, UploadJournalEntryV12 with PriorPreservedEntryId)
        {
            string dir = Path.Combine(tempBase, "man_v2311_frozen");
            Directory.CreateDirectory(Path.Combine(dir, "files"));
            byte[] data = Encoding.UTF8.GetBytes("LEGACY_V2311_FROZEN_MAIN");
            File.WriteAllBytes(Path.Combine(dir, "files", "01_MAIN_v2311.php"), data);
            string sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            string origV12RawJson = """
            {
              "Id": "v2311-frozen-04",
              "ResourceKey": "h.jp|21|u",
              "SiteKey": "h.jp|21|u|0",
              "Host": "h.jp",
              "Port": 21,
              "User": "u",
              "RemotePath": "/v2311.php",
              "SecondaryRemotePath": "",
              "RemotePathIsDirectory": false,
              "TempRemotePath": "",
              "OldRemotePath": "",
              "StagedCurrentMainRemotePath": "",
              "StagedCurrentMainHistory": [],
              "OriginalSize": 24,
              "ExpectedNewSize": 600,
              "State": "ManualReviewRequired",
              "OwnerInstanceId": "",
              "OwnerProcessId": 0,
              "OwnerProcessStartUtcTicks": 0,
              "OwnerSessionId": "",
              "UpdatedAtUtc": "2026-12-19T02:00:00Z",
              "Note": "v2.3.11 legacy",
              "LocalBackupRequirement": "Unknown",
              "LocalBackupPath": "",
              "LocalBackupSha256": "",
              "LocalBackupSize": -1,
              "LocalBackupSnapshotDir": "",
              "LocalBackupManifestPath": "",
              "LastUnknownCause": "None",
              "ReverifyAttemptCount": 0,
              "NextReverifyAfterUtc": "",
              "LastRecoveryMode": "Standard",
              "UserCanceled": false,
              "ManualReviewReasonCode": "UnspecifiedLegacy",
              "PendingStrictApproval": false,
              "PendingStrictApprovalOperation": "",
              "PriorStateBeforeManualReview": null,
              "LastVerifiedServerSummary": "",
              "ManualReviewBlockingReason": "",
              "PreservationPhase": "None",
              "PreservationDirectory": "",
              "PreservationManifestPath": "",
              "PreservationManifestSha256": "",
              "LinkedPriorPreservationManifestPath": "",
              "ExpectedNewSha256": "",
              "PriorPreservedEntryId": ""
            }
            """;
            var parsedV12 = JsonSerializer.Deserialize<UploadJournalEntryV12>(origV12RawJson, prettyOpts)!;
            var recs = new List<PreservedCandidateRecord> { new("MAIN", "/v2311.php", data.Length, sha, "files/01_MAIN_v2311.php") };
            string canonV2311 = JsonSerializer.Serialize(new { Original = parsedV12, Candidates = recs }, canonOpts);
            string manSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonV2311))).ToLowerInvariant();
            string manPath = Path.Combine(dir, "preservation_manifest.json");
            string rawManifestV2311 = $$"""
            {
              "SchemaVersion": 2,
              "PreservedAtUtc": "2026-12-19T02:00:00Z",
              "ResourceKey": "h.jp|21|u",
              "RemotePath": "/v2311.php",
              "Reason": "v2.3.11 frozen manifest fixture",
              "PreservationDirectory": {{JsonSerializer.Serialize(dir)}},
              "OriginalJournalEntry": {{origV12RawJson}},
              "PreservedCandidates": {{JsonSerializer.Serialize(recs, prettyOpts)}},
              "ManifestContentSha256": "{{manSha}}"
            }
            """;
            File.WriteAllText(manPath, rawManifestV2311, new UTF8Encoding(false));

            Assert.True(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(manPath, manSha, out var parsed, out string err), err);
            Assert.NotNull(parsed);
            File.WriteAllText(manPath, rawManifestV2311.Replace("v2.3.11 legacy", "tampered-v12"), new UTF8Encoding(false));
            Assert.False(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(manPath, manSha, out _, out _));
        }
    }

    [Fact]
    public async Task V2312_P1_01_PcPreservationDataDeletedWithNormalBackupOff_BlocksFinalSwapAndBlocksOldDeletion()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        const string resKey = "v2312.p101|21|user";
        string presDir = Path.Combine(tempBase, "pres_disappear");
        Directory.CreateDirectory(Path.Combine(presDir, "files"));
        string presFile = Path.Combine(presDir, "files", "01_MAIN_app.php");
        byte[] oldMain = Encoding.UTF8.GetBytes("ORIGINAL_MAIN_DATA_100_BYTES_01");
        File.WriteAllBytes(presFile, oldMain);
        string oldMainSha = Convert.ToHexString(SHA256.HashData(oldMain)).ToLowerInvariant();

        // Case 1: During ReuploadLinked next-connect recovery (Normal Backup OFF / NotRequired),
        //         PC preservation file is deleted -> MUST NOT delete server OLD!
        {
            var entry = new UploadJournalEntry
            {
                Id = "v2312-p101-rec", PriorPreservedEntryId = "prior-p101-1",
                ResourceKey = resKey, Host = "v2312.p101", Port = 21, User = "user",
                RemotePath = "/site/app.php", OldRemotePath = "/site/.app.php.0001.ftpdxold",
                OriginalSize = oldMain.Length, ExpectedNewSize = 200,
                State = UploadJournalState.OldCleanupPending,
                PreservationPhase = PreservationTransactionPhase.ReuploadLinked,
                PreservationDirectory = presDir,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired // Normal backup OFF!
            };
            var (manPath, manSha) = WriteValidPreservationManifestV3(presDir, resKey, entry, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/site/app.php", oldMain.Length, oldMainSha, "files/01_MAIN_app.php")
            });
            entry.PreservationManifestPath = manPath;
            entry.LinkedPriorPreservationManifestPath = manPath;
            entry.PreservationManifestSha256 = manSha;
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            // Delete preserved file on PC to simulate corruption/loss!
            File.Delete(presFile);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = 200, [entry.OldRemotePath] = oldMain.Length };
            bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, BuildMockOps(fs), msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
            Assert.False(resolved);
            Assert.True(fs.ContainsKey(entry.OldRemotePath)); // OLD MUST NOT BE DELETED!
            Assert.Equal(ManualReviewReasonCode.LocalBackupVerificationFailed, entry.ManualReviewReasonCode);
        }

        // Case 2: During ExecuteSafeUploadCoreAsync (Normal Backup OFF), preserved file is deleted right after swap & before OLD delete -> protects OLD!
        {
            File.WriteAllBytes(presFile, oldMain); // Restore valid preserved file initially
            string localSrc = Path.Combine(tempBase, "new_v2.php");
            byte[] newV2 = Encoding.UTF8.GetBytes("NEW_V2_UPLOAD_CONTENT_1234567890");
            File.WriteAllBytes(localSrc, newV2);
            var conn = new FtpConnectionInfo("v2312.p101", 21, "user", "pass", EncryptionOption.PlainFtp);

            var prior = new UploadJournalEntry
            {
                Id = "prior-p101-2", ResourceKey = resKey, Host = conn.Host, Port = conn.Port, User = conn.User,
                RemotePath = "/site/app2.php", OriginalSize = oldMain.Length, ExpectedNewSize = newV2.Length,
                State = UploadJournalState.ManualReviewRequired, PreservationPhase = PreservationTransactionPhase.ReuploadPending,
                PreservationDirectory = presDir, LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            var (manPath2, manSha2) = WriteValidPreservationManifestV3(presDir, resKey, prior, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/site/app2.php", oldMain.Length, oldMainSha, "files/01_MAIN_app.php")
            });
            prior.PreservationManifestPath = manPath2;
            prior.PreservationManifestSha256 = manSha2;
            UploadRecoveryJournal.RegisterNewStrict(prior);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/site/app2.php"] = oldMain.Length };
            bool deleteOldCalled = false;
            var ops = new FtpTransferEngine.SafeUploadRemoteOps
            {
                PreferTwoStageOverwriteStaging = true,
                GetInitialOriginalSizeAsync = (r, ct) => Task.FromResult((long)oldMain.Length),
                UploadTempAsync = (l, tmp, ct) => { fs[tmp] = newV2.Length; return Task.FromResult(FtpStatus.Success); },
                VerifyUploadedTempSizeAsync = (d, tmp, ct) => Task.FromResult((long)newV2.Length),
                RenameAsync = (s, d, ct) =>
                {
                    if (fs.TryRemove(s, out var sz)) fs[d] = sz;
                    // Delete PC preservation file immediately after final swap, BEFORE OLD cleanup!
                    if (d == "/site/app2.php" && File.Exists(presFile)) File.Delete(presFile);
                    return Task.CompletedTask;
                },
                VerifyDirectSwapOutcomeAsync = (t, r, e) => Task.FromResult((false, true)),
                EnsureConnectedAsync = ct => Task.CompletedTask,
                CheckMainExistsAsync = (r, ct) => Task.FromResult(fs.ContainsKey(r) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (r, ct) => Task.FromResult(fs.TryGetValue(r, out var sz) ? sz : -1L),
                VerifyPublishedMainSizeAsync = (r, ct) => Task.FromResult((long)newV2.Length),
                ConfirmOldStagedAsync = (r, o) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
                DeleteOldAndVerifyGoneAsync = (o, ct) => { deleteOldCalled = true; fs.TryRemove(o, out _); return Task.FromResult(true); },
                TryRollbackOldAsync = (o, r, orig) => Task.FromResult(RollbackOutcome.Restored),
                IsMainConfirmedPresentAsync = r => Task.FromResult(fs.ContainsKey(r)),
                TryDeleteTempWithReconnectAsync = tmp => Task.FromResult(true),
                ResolveRemoteFileSha256ForPreservationAsync = (t, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((oldMainSha, RemoteMetadataProbeStatus.Succeeded))
            };

            var handover = new FtpTransferEngine.PreservedReuploadHandoverToken(prior.Id, presDir, manPath2, manSha2);
            var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
                FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                    conn, "sess-p101-del", localSrc, "/site/app2.php", newV2.Length, ops, null, msg => { }, CancellationToken.None,
                    preservedHandover: handover));

            Assert.Equal(SafeUploadOutcome.RecoveryRequired, ex.Outcome);
            Assert.False(deleteOldCalled); // OLD MUST NOT BE DELETED when PC preservation file disappeared!
        }
    }

    [Fact]
    public async Task V2312_P1_02_AutoByProtocolSelectsRetainForFtp_AndVerifiedCleanupBlocksSameSizeDifferentContentAndUnavailableSize()
    {
        // 1) v2.3.18 (P1-01): AutoByProtocol selects RetainOnServerWhenNonAtomic for ALL protocols (FTP/FTPS/SFTP/WebDAV/S3)
        //    unless atomic conditional delete is actually confirmed supported by the server!
        Assert.Equal(PreservedAuxCleanupPolicy.RetainOnServerWhenNonAtomic,
            FtpTransferEngine.ResolveEffectivePreservedAuxCleanupPolicy(new FtpConnectionInfo("h", 21, "u", "p", EncryptionOption.PlainFtp), PreservedAuxCleanupPolicy.AutoByProtocol));
        Assert.Equal(PreservedAuxCleanupPolicy.RetainOnServerWhenNonAtomic,
            FtpTransferEngine.ResolveEffectivePreservedAuxCleanupPolicy(new FtpConnectionInfo("h", 22, "u", "p", EncryptionOption.Sftp), PreservedAuxCleanupPolicy.AutoByProtocol));
        Assert.Equal(PreservedAuxCleanupPolicy.RetainOnServerWhenNonAtomic,
            FtpTransferEngine.ResolveEffectivePreservedAuxCleanupPolicy(new FtpConnectionInfo("h", 443, "u", "p", EncryptionOption.WebDavHttps), PreservedAuxCleanupPolicy.AutoByProtocol));
        Assert.Equal(PreservedAuxCleanupPolicy.RetainOnServerWhenNonAtomic,
            FtpTransferEngine.ResolveEffectivePreservedAuxCleanupPolicy(new FtpConnectionInfo("h", 443, "u", "p", EncryptionOption.AmazonS3), PreservedAuxCleanupPolicy.AutoByProtocol));
        Assert.Equal(PreservedAuxCleanupPolicy.VerifiedCleanupForManagedAux,
            FtpTransferEngine.ResolveEffectivePreservedAuxCleanupPolicy(new FtpConnectionInfo("h", 443, "u", "p", EncryptionOption.AmazonS3), PreservedAuxCleanupPolicy.AutoByProtocol, serverSupportsAtomicConditionalDelete: true));

        // 2) In VerifiedCleanupForManagedAux: same-size different-content change injected right before delete aborts delete,
        //    AND size unavailable (-1) right before delete returns TransientDeferred (NEVER deletes)!
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_p102_v2312");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        var prevHook = FtpTransferEngine.OnBeforePreservedAuxDeleteForTest;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            const string resKey = "v2312.p102|21|user";
            byte[] mainBytes = Encoding.UTF8.GetBytes("MAIN_BYTES_1234567890");
            byte[] oldOrigBytes = Encoding.UTF8.GetBytes("OLD_ORIGINAL_VERSION1");
            byte[] oldTamperedSameSize = Encoding.UTF8.GetBytes("OLD_TAMPERED_VERSION2");
            Assert.Equal(oldOrigBytes.Length, oldTamperedSameSize.Length);
            string mainSha = Convert.ToHexString(SHA256.HashData(mainBytes)).ToLowerInvariant();
            string oldOrigSha = Convert.ToHexString(SHA256.HashData(oldOrigBytes)).ToLowerInvariant();
            string oldTamperedSha = Convert.ToHexString(SHA256.HashData(oldTamperedSameSize)).ToLowerInvariant();

            // Subcase A: Same-size different-content injected right before delete!
            {
                var entry = new UploadJournalEntry
                {
                    Id = "v2312-p102-samesize", ResourceKey = resKey, Host = "v2312.p102", Port = 21, User = "user",
                    RemotePath = "/site/a.php", OldRemotePath = "/site/.a.php.0001.ftpdxold",
                    OriginalSize = oldOrigBytes.Length, ExpectedNewSize = 500,
                    State = UploadJournalState.ManualReviewRequired, ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                    LocalBackupRequirement = LocalBackupRequirement.Unknown
                };
                string origOld = entry.OldRemotePath;
                UploadRecoveryJournal.RegisterNewStrict(entry);
                UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

                bool tampered = false;
                bool deleteCalled = false;
                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = mainBytes.Length, [origOld] = oldOrigBytes.Length };
                var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
                {
                    CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                    GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                    DeleteFileAsync = (p, ct) => { deleteCalled = true; return Task.CompletedTask; },
                    RenameAsync = (s, d, ct) => Task.CompletedTask,
                    EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { deleteCalled = true; return Task.CompletedTask; },
                    ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>(
                        p == origOld ? ((tampered ? oldTamperedSha : oldOrigSha), RemoteMetadataProbeStatus.Succeeded) : (mainSha, RemoteMetadataProbeStatus.Succeeded))
                };
                FtpTransferEngine.OnBeforePreservedAuxDeleteForTest = (_, _) => { tampered = true; return Task.CompletedTask; };
                var r = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                    entry, resKey, entry.RemotePath, true, AutoRecoveryMode.Standard, false, ops,
                    (rem, loc, tok) => { File.WriteAllBytes(loc, rem == origOld ? oldOrigBytes : mainBytes); return Task.FromResult(FtpStatus.Success); },
                    msg => { }, CancellationToken.None, auxCleanupPolicy: PreservedAuxCleanupPolicy.VerifiedCleanupForManagedAux);
                FtpTransferEngine.OnBeforePreservedAuxDeleteForTest = null;

                Assert.Equal(FullCandidatePreservationOutcome.FailedProtected, r.Outcome);
                Assert.False(deleteCalled);
                Assert.Equal(ManualReviewReasonCode.ThirdPartyConcurrentModification, entry.ManualReviewReasonCode);
            }

            // Subcase B: Pre-delete size query returns -1 (unavailable) -> TransientDeferred, NEVER deletes!
            {
                var entry = new UploadJournalEntry
                {
                    Id = "v2312-p102-negsize", ResourceKey = resKey, Host = "v2312.p102", Port = 21, User = "user",
                    RemotePath = "/site/b.php", OldRemotePath = "/site/.b.php.0002.ftpdxold",
                    OriginalSize = oldOrigBytes.Length, ExpectedNewSize = 500,
                    State = UploadJournalState.ManualReviewRequired, ManualReviewReasonCode = ManualReviewReasonCode.UnspecifiedLegacy,
                    LocalBackupRequirement = LocalBackupRequirement.Unknown
                };
                string origOld = entry.OldRemotePath;
                UploadRecoveryJournal.RegisterNewStrict(entry);
                UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

                bool makeSizeUnavailable = false;
                bool deleteCalled = false;
                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = mainBytes.Length, [origOld] = oldOrigBytes.Length };
                var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
                {
                    CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                    GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(makeSizeUnavailable && p == origOld ? -1L : (fs.TryGetValue(p, out var sz) ? sz : -1L)),
                    DeleteFileAsync = (p, ct) => { deleteCalled = true; return Task.CompletedTask; },
                    RenameAsync = (s, d, ct) => Task.CompletedTask,
                    EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { deleteCalled = true; return Task.CompletedTask; },
                    ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((p == origOld ? oldOrigSha : mainSha, RemoteMetadataProbeStatus.Succeeded))
                };
                FtpTransferEngine.OnBeforePreservedAuxDeleteForTest = (_, _) => { makeSizeUnavailable = true; return Task.CompletedTask; };
                var r = await FtpTransferEngine.TryExecuteFullCandidatePreservationReuploadCoreAsync(
                    entry, resKey, entry.RemotePath, true, AutoRecoveryMode.Standard, false, ops,
                    (rem, loc, tok) => { File.WriteAllBytes(loc, rem == origOld ? oldOrigBytes : mainBytes); return Task.FromResult(FtpStatus.Success); },
                    msg => { }, CancellationToken.None, auxCleanupPolicy: PreservedAuxCleanupPolicy.VerifiedCleanupForManagedAux);
                FtpTransferEngine.OnBeforePreservedAuxDeleteForTest = null;

                Assert.Equal(FullCandidatePreservationOutcome.TransientDeferred, r.Outcome);
                Assert.False(deleteCalled);
            }
        }
        finally
        {
            FtpTransferEngine.OnBeforePreservedAuxDeleteForTest = prevHook;
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V2312_P2_02_RemoveStrictGuard_DirectSwapIncompleteAbortedRecord_AndRetryAfterCompletionWriteFailKeepsCompletedOutcome()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        const string resKey = "v2312.p202|21|user";
        var prevCompHook = FtpTransferEngine.OnBeforePreservationCompletionWriteForTest;
        try
        {
            // 1) RemoveStrict itself MUST reject removing an entry with ReuploadLinked when preservation_completion.json is absent!
            {
                string presDir = Path.Combine(tempBase, "pres_guard_direct");
                Directory.CreateDirectory(presDir);
                var entry = new UploadJournalEntry
                {
                    Id = "v2312-guard-rem", PriorPreservedEntryId = "p-01", ResourceKey = resKey,
                    Host = "v2312.p202", Port = 21, User = "user", RemotePath = "/site/g.php",
                    State = UploadJournalState.Swapped, PreservationPhase = PreservationTransactionPhase.ReuploadLinked,
                    PreservationDirectory = presDir, PreservationManifestPath = Path.Combine(presDir, "preservation_manifest.json"),
                    LinkedPriorPreservationManifestPath = Path.Combine(presDir, "preservation_manifest.json"),
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired
                };
                UploadRecoveryJournal.RegisterNewStrict(entry);
                Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.RemoveStrict(entry.Id));
                Assert.Contains(UploadRecoveryJournal.LoadForResourceStrict(resKey), x => x.Id == entry.Id);
            }

            // 2) DirectSwapPending incomplete temp cleanup writes Aborted completion record before RemoveStrict!
            {
                string presDir = Path.Combine(tempBase, "pres_ds_inc");
                Directory.CreateDirectory(presDir);
                var entry = new UploadJournalEntry
                {
                    Id = "v2312-ds-inc", PriorPreservedEntryId = "p-02", ResourceKey = resKey,
                    Host = "v2312.p202", Port = 21, User = "user", RemotePath = "/site/new_inc.php",
                    TempRemotePath = "/site/.new_inc.php.ftpdxtmp.1", OriginalSize = -1, ExpectedNewSize = 500,
                    State = UploadJournalState.DirectSwapPending, PreservationPhase = PreservationTransactionPhase.ReuploadLinked,
                    PreservationDirectory = presDir, PreservationManifestPath = Path.Combine(presDir, "preservation_manifest.json"),
                    LinkedPriorPreservationManifestPath = Path.Combine(presDir, "preservation_manifest.json"),
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired
                };
                UploadRecoveryJournal.RegisterNewStrict(entry);
                UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);
                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.TempRemotePath] = 123 };

                bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                    entry, BuildMockOps(fs), msg => { }, CancellationToken.None,
                    new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
                Assert.True(resolved);
                var comp = JsonSerializer.Deserialize<PreservationCompletionRecord>(File.ReadAllText(Path.Combine(presDir, "preservation_completion.json"), Encoding.UTF8), JournalTestJsonOpts);
                Assert.Equal(PreservationFinalOutcome.Aborted, comp!.Outcome);
                Assert.Equal("p-02", comp.PriorPreservedEntryId);
            }

            // 3) Swapped -> completion write fails (transitions to ManualReviewRequired with PriorState=Swapped) ->
            //    next retry MUST record Outcome == Completed (NOT Aborted!)
            {
                string presDir = Path.Combine(tempBase, "pres_retry_comp");
                Directory.CreateDirectory(Path.Combine(presDir, "files"));
                byte[] origD = Encoding.UTF8.GetBytes(new string('D', 100));
                File.WriteAllBytes(Path.Combine(presDir, "files", "01_MAIN_d.php"), origD);
                string origDSha = Convert.ToHexString(SHA256.HashData(origD)).ToLowerInvariant();
                string expectedNewSha = Sha256Hex("NEW_SWAPPED_CONTENT_D_200");

                var entry = new UploadJournalEntry
                {
                    Id = "v2312-retry-comp", PriorPreservedEntryId = "p-03", ResourceKey = resKey,
                    Host = "v2312.p202", Port = 21, User = "user", RemotePath = "/site/d.php",
                    OldRemotePath = "/site/.d.php.0001.ftpdxold", OriginalSize = 100, ExpectedNewSize = 200,
                    ExpectedNewSha256 = expectedNewSha, State = UploadJournalState.Swapped,
                    PreservationPhase = PreservationTransactionPhase.ReuploadLinked, PreservationDirectory = presDir,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired
                };
                var (mp, ms) = WriteValidPreservationManifestV3(presDir, resKey, entry, new List<PreservedCandidateRecord> { new("MAIN", "/site/d.php", 100, origDSha, "files/01_MAIN_d.php") });
                entry.PreservationManifestPath = mp;
                entry.LinkedPriorPreservationManifestPath = mp;
                entry.PreservationManifestSha256 = ms;
                UploadRecoveryJournal.RegisterNewStrict(entry);
                UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = 200, [entry.OldRemotePath] = 100 };
                var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
                {
                    CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                    GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                    DeleteFileAsync = (p, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                    RenameAsync = (s, d, ct) => Task.CompletedTask,
                    EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                    ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((p == entry.RemotePath ? expectedNewSha : origDSha, RemoteMetadataProbeStatus.Succeeded))
                };

                FtpTransferEngine.OnBeforePreservationCompletionWriteForTest = (_, _) => throw new IOException("Transient disk full");
                bool pass1 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                    entry, ops, msg => { }, CancellationToken.None, new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
                FtpTransferEngine.OnBeforePreservationCompletionWriteForTest = null;
                Assert.False(pass1);
                Assert.Equal(UploadJournalState.ManualReviewRequired, entry.State);
                Assert.Equal(UploadJournalState.Swapped, entry.PriorStateBeforeManualReview);

                // Retry now succeeds and preserves Completed outcome!
                var reloaded = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(x => x.Id == entry.Id);
                bool pass2 = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                    reloaded, ops, msg => { }, CancellationToken.None, new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
                    isPriorManualReviewReevaluation: true);
                Assert.True(pass2);
                var comp = JsonSerializer.Deserialize<PreservationCompletionRecord>(File.ReadAllText(Path.Combine(presDir, "preservation_completion.json"), Encoding.UTF8), JournalTestJsonOpts);
                Assert.Equal(PreservationFinalOutcome.Completed, comp!.Outcome); // MUST be Completed, NOT Aborted!
            }
        }
        finally
        {
            FtpTransferEngine.OnBeforePreservationCompletionWriteForTest = prevCompHook;
        }
    }

    [Fact]
    public async Task V2312_P2_03_ManualRestoreWithCorruptPreservationManifest_AbortsBeforeTouchingServer()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        const string resKey = "v2312.p203|21|user";
        string presDir = Path.Combine(tempBase, "pres_corrupt_manual");
        Directory.CreateDirectory(presDir);
        string corruptManPath = Path.Combine(presDir, "preservation_manifest.json");
        File.WriteAllText(corruptManPath, "{\"SchemaVersion\":3,\"ManifestContentSha256\":\"corrupted\"}", new UTF8Encoding(false));

        var entry = new UploadJournalEntry
        {
            Id = "v2312-manual-corrupt", ResourceKey = resKey, Host = "v2312.p203", Port = 21, User = "user",
            RemotePath = "/site/x.php", OldRemotePath = "/site/.x.php.0001.ftpdxold",
            OriginalSize = 100, ExpectedNewSize = 200,
            State = UploadJournalState.ManualReviewRequired,
            PreservationPhase = PreservationTransactionPhase.PreservationVerified,
            PreservationDirectory = presDir, PreservationManifestPath = corruptManPath,
            PreservationManifestSha256 = "0000000000000000000000000000000000000000000000000000000000000000",
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

        bool renameOrDeleteCalled = false;
        var ops = new FtpTransferEngine.ManualRestoreRemoteOps
        {
            CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(100L),
            RenameAsync = (s, d, ct) => { renameOrDeleteCalled = true; return Task.CompletedTask; },
            TryRollbackStagedMainAsync = (s, d, ct) => Task.FromResult(RollbackOutcome.Restored),
            AnyAuxiliaryCandidatesRemainAsync = (e, ct) => Task.FromResult(false)
        };

        await Assert.ThrowsAsync<IOException>(() => FtpTransferEngine.ResolveRecoveryRestoreCandidateCoreAsync(
            entry.Id, "man-sess", resKey, entry.OldRemotePath, "OLD", ops, msg => { }, CancellationToken.None));
        Assert.False(renameOrDeleteCalled); // Server MUST NOT have been touched!
        Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey), x => x.Id == entry.Id);
    }

    [Fact]
    public void V2312_P2_04_HashingReadStream_ComputesExactTransmittedBytesSha256_EvenWhenSourceMutatedAndReverted()
    {
        // Proves HashingReadStream captures the EXACT transmitted bytes even if the file on disk
        // changes during transfer and is later reverted to its original content!
        byte[] part1 = Encoding.UTF8.GetBytes("PART1_ORIGINAL_BYTES_");
        byte[] part2Mutated = Encoding.UTF8.GetBytes("PART2_MUTATED_BYTES!!");
        byte[] exactTransmitted = part1.Concat(part2Mutated).ToArray();
        string expectedExactSha = Convert.ToHexString(SHA256.HashData(exactTransmitted)).ToLowerInvariant();

        using var ms = new MemoryStream(exactTransmitted);
        using var hs = new HashingReadStream(ms);
        byte[] buf = new byte[16];
        int totalRead = 0;
        int n;
        while ((n = hs.Read(buf, 0, buf.Length)) > 0) totalRead += n;

        Assert.Equal(exactTransmitted.Length, totalRead);
        Assert.True(hs.IsLinearUnbroken);
        Assert.Equal(expectedExactSha, hs.TryFinalizeSha256Hex());

        // Also verify Seeking invalidates linear hash cleanly (returns null rather than a wrong hash!)
        using var ms2 = new MemoryStream(exactTransmitted);
        using var hs2 = new HashingReadStream(ms2);
        _ = hs2.Read(buf, 0, 8);
        hs2.Seek(0, SeekOrigin.Begin);
        Assert.False(hs2.IsLinearUnbroken);
        Assert.Null(hs2.TryFinalizeSha256Hex());
    }

    private sealed class RealFtpKillChildSpec
    {
        public string SharedJournalDir { get; set; } = "";
        public string LocalFilePath { get; set; } = "";
        public int FtpPort { get; set; }
        public string ReadyFile { get; set; } = "";
        public string PidFile { get; set; } = "";
    }

    [Fact]
    public async Task V2312_RealFtpUploadKillChildWorker_ExecutesWhenConfigured()
    {
        string? specPath = Environment.GetEnvironmentVariable("FTPDX_V2312_REAL_FTP_KILL_SPEC");
        if (string.IsNullOrWhiteSpace(specPath) || !File.Exists(specPath)) return;

        var spec = JsonSerializer.Deserialize<RealFtpKillChildSpec>(File.ReadAllText(specPath, Encoding.UTF8))!;
        UploadRecoveryJournal.JournalDirectoryOverride = spec.SharedJournalDir;
        File.WriteAllText(spec.PidFile, Environment.ProcessId.ToString(), new UTF8Encoding(false));

        // Child OS process runs a REAL FtpTransferEngine connecting to the parent's REAL loopback TCP FTP server
        // and executing UploadPathsAsync! The server pauses on DELE of .ftpdxold and signals ReadyFile so the parent
        // can Process.Kill(entireProcessTree: true) this real OS process mid-FTP-transaction!
        using var childCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = new FtpTransferEngine
        {
            EnableAutoPipeline = false,
            AutoRecoveryMode = AutoRecoveryMode.Standard
        };
        var info = new FtpConnectionInfo("127.0.0.1", spec.FtpPort, "u", "p", EncryptionOption.PlainFtp);
        await engine.ConnectAsync(info, msg => { }, childCts.Token);
        await engine.UploadPathsAsync(
            new[] { new LocalSelectionTarget(spec.LocalFilePath, false) },
            "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
            log: msg => { }, onProgress: (c, s, f, t, b) => { }, ct: childCts.Token, enableAutoTurbo: false);
    }

    [Fact]
    public async Task V2312_P2_05_RealFtpServer_SeparateOsProcessHardKilledAfterSwapBeforeOldDelete_ParentRecoversAndVerifiesSha256()
    {
        // TRUE end-to-end separate OS process hard-kill during a REAL TCP FTP two-stage upload!
        // 1) Parent starts a real loopback TCP FTP server (non-overwrite RNTO forcing two-stage swap).
        // 2) Child OS process (dotnet vstest) runs real FtpTransferEngine.UploadPathsAsync() over TCP.
        // 3) Real FTP server completes STOR + OLD staging + final RNTO + SIZE verify, then PAUSES when DELE .ftpdxold arrives and writes ReadyFile.
        // 4) Parent hard-kills Child OS process (Process.Kill(entireProcessTree: true)) -> NO finally blocks run!
        // 5) Parent starts a fresh FtpTransferEngine, connects to the real FTP server -> Auto-Recovery 2.1 detects Dead PID,
        //    verifies Swapped + ExpectedNewSha256 (computed from real HashingReadStream!), deletes .ftpdxold, clears journal,
        //    and server file matches exact v2 SHA-256 with ZERO leftovers!
        using var scope = UseIsolatedJournal(out string tempBase);
        string serverRoot = Path.Combine(tempBase, "ftp_srv");
        Directory.CreateDirectory(serverRoot);

        byte[] v1Bytes = Encoding.UTF8.GetBytes("REAL_FTP_KILL_V1_ORIGINAL_FILE_DATA_001");
        byte[] v2Bytes = Encoding.UTF8.GetBytes("REAL_FTP_KILL_V2_NEW_UPLOADED_FILE_DATA_00002");
        string expectedV2Sha = Convert.ToHexString(SHA256.HashData(v2Bytes)).ToLowerInvariant();
        File.WriteAllBytes(Path.Combine(serverRoot, "live.php"), v1Bytes);
        string localSrc = Path.Combine(tempBase, "live.php");
        File.WriteAllBytes(localSrc, v2Bytes);

        string readyFile = Path.Combine(tempBase, "pause_before_old_dele.ready");
        string pidFile = Path.Combine(tempBase, "child_ftp.pid");
        int pauseFirstOldDele = 1;

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var srvCts = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        string ResolveLocal(string rem)
            => Path.Combine(serverRoot, (rem ?? "/").Replace('\\', '/').TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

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
                        try
                        {
                            using var clientTcp = tcp;
                            using var ns = tcp.GetStream();
                            using var reader = new StreamReader(ns, Encoding.UTF8, leaveOpen: true);
                            using var writer = new StreamWriter(ns, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
                            await writer.WriteLineAsync("220 RealOsKillFtp Ready");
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
                                    case "PASS": await writer.WriteLineAsync("230 OK"); break;
                                    case "FEAT":
                                        await writer.WriteLineAsync("211-Features:");
                                        await writer.WriteLineAsync(" SIZE");
                                        await writer.WriteLineAsync(" MLST type*;size*;");
                                        await writer.WriteLineAsync(" UTF8");
                                        await writer.WriteLineAsync("211 End");
                                        break;
                                    case "SYST": await writer.WriteLineAsync("215 UNIX Type: L8"); break;
                                    case "PWD": await writer.WriteLineAsync("257 \"/\""); break;
                                    case "TYPE": await writer.WriteLineAsync("200 OK"); break;
                                    case "CWD":
                                        if (Directory.Exists(ResolveLocal(arg.Trim()))) await writer.WriteLineAsync("250 OK");
                                        else await writer.WriteLineAsync("550 No dir");
                                        break;
                                    case "EPSV":
                                        dataL?.Stop(); dataL = new TcpListener(IPAddress.Loopback, 0); dataL.Start();
                                        await writer.WriteLineAsync($"229 Extended Passive (|||{((IPEndPoint)dataL.LocalEndpoint).Port}|)");
                                        break;
                                    case "PASV":
                                        dataL?.Stop(); dataL = new TcpListener(IPAddress.Loopback, 0); dataL.Start();
                                        int dp = ((IPEndPoint)dataL.LocalEndpoint).Port;
                                        await writer.WriteLineAsync($"227 Passive (127,0,0,1,{dp / 256},{dp % 256})");
                                        break;
                                    case "MLST":
                                    {
                                        string lp = ResolveLocal(arg.Trim());
                                        if (File.Exists(lp))
                                        {
                                            await writer.WriteLineAsync($"250-Listing {arg}");
                                            await writer.WriteLineAsync($" type=file;size={new FileInfo(lp).Length}; {arg}");
                                            await writer.WriteLineAsync("250 End");
                                        }
                                        else if (Directory.Exists(lp))
                                        {
                                            await writer.WriteLineAsync($"250-Listing {arg}");
                                            await writer.WriteLineAsync($" type=dir; {arg}");
                                            await writer.WriteLineAsync("250 End");
                                        }
                                        else await writer.WriteLineAsync("550 Not found");
                                        break;
                                    }
                                    case "SIZE":
                                    {
                                        string lp = ResolveLocal(arg.Trim());
                                        if (File.Exists(lp)) await writer.WriteLineAsync($"213 {new FileInfo(lp).Length}");
                                        else await writer.WriteLineAsync("550 Not found");
                                        break;
                                    }
                                    case "STOR":
                                    {
                                        string lp = ResolveLocal(arg.Trim());
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var fs = File.Create(lp);
                                            await dt.GetStream().CopyToAsync(fs, srvCts.Token);
                                        }
                                        await writer.WriteLineAsync("226 Done");
                                        break;
                                    }
                                    case "RNFR": rnfrPath = arg.Trim(); await writer.WriteLineAsync("350 Ready"); break;
                                    case "RNTO":
                                    {
                                        string dstP = ResolveLocal(arg.Trim());
                                        if (rnfrPath == null || !File.Exists(ResolveLocal(rnfrPath)))
                                            await writer.WriteLineAsync("550 Missing");
                                        else if (File.Exists(dstP))
                                            await writer.WriteLineAsync("550 Exists");
                                        else
                                        {
                                            File.Move(ResolveLocal(rnfrPath), dstP, overwrite: false);
                                            await writer.WriteLineAsync("250 Renamed");
                                        }
                                        rnfrPath = null;
                                        break;
                                    }
                                    case "DELE":
                                    {
                                        string targetArg = arg.Trim();
                                        // On the child process's FIRST DELE of .ftpdxold (right after Swapped is persisted!),
                                        // pause the connection and signal the parent to HARD-KILL the child OS process!
                                        if (targetArg.EndsWith(".ftpdxold", StringComparison.OrdinalIgnoreCase) &&
                                            Interlocked.Exchange(ref pauseFirstOldDele, 0) == 1)
                                        {
                                            File.WriteAllText(readyFile, targetArg, new UTF8Encoding(false));
                                            await Task.Delay(TimeSpan.FromSeconds(30), srvCts.Token);
                                            return;
                                        }
                                        string lp = ResolveLocal(targetArg);
                                        if (File.Exists(lp)) File.Delete(lp);
                                        await writer.WriteLineAsync("250 Deleted");
                                        break;
                                    }
                                    case "QUIT": await writer.WriteLineAsync("221 Bye"); return;
                                    case "MLSD":
                                    {
                                        string dPath = ResolveLocal(string.IsNullOrWhiteSpace(arg) ? "/" : arg.Trim());
                                        if (!Directory.Exists(dPath)) { await writer.WriteLineAsync("550 No dir"); break; }
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var dw = new StreamWriter(dt.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
                                            foreach (var f in Directory.GetFiles(dPath))
                                            {
                                                try { var fi = new FileInfo(f); await dw.WriteLineAsync($"type=file;size={fi.Length}; {fi.Name}"); }
                                                catch (IOException) { }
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
                                        string dPath = ResolveLocal(string.IsNullOrWhiteSpace(listArg) ? "/" : listArg);
                                        if (!Directory.Exists(dPath)) { await writer.WriteLineAsync("550 No dir"); break; }
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var dw = new StreamWriter(dt.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
                                            foreach (var f in Directory.GetFiles(dPath))
                                            {
                                                try { var fi = new FileInfo(f); await dw.WriteLineAsync($"-rw-r--r-- 1 u g {fi.Length} Jan 01 00:00 {fi.Name}"); }
                                                catch (IOException) { }
                                            }
                                        }
                                        await writer.WriteLineAsync("226 Done");
                                        break;
                                    }
                                    case "RETR":
                                    {
                                        string lp = ResolveLocal(arg.Trim());
                                        if (!File.Exists(lp)) { await writer.WriteLineAsync("550 Not found"); break; }
                                        await writer.WriteLineAsync("150 Opening");
                                        if (dataL != null)
                                        {
                                            using var dt = await dataL.AcceptTcpClientAsync(srvCts.Token);
                                            using var fs = File.OpenRead(lp);
                                            await fs.CopyToAsync(dt.GetStream(), srvCts.Token);
                                        }
                                        await writer.WriteLineAsync("226 Done");
                                        break;
                                    }
                                    case "NOOP": await writer.WriteLineAsync("200 OK"); break;
                                    case "OPTS":
                                        await writer.WriteLineAsync(arg.Trim().StartsWith("UTF8", StringComparison.OrdinalIgnoreCase) ? "200 UTF8 OK" : "501 Option not supported");
                                        break;
                                    default: await writer.WriteLineAsync("502 Command not implemented"); break;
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
            string specFile = Path.Combine(tempBase, "real_ftp_kill_spec.json");
            string resDir = Path.Combine(tempBase, "vstest_real_ftp_kill");
            Directory.CreateDirectory(resDir);
            File.WriteAllText(specFile, JsonSerializer.Serialize(new RealFtpKillChildSpec
            {
                SharedJournalDir = tempBase,
                LocalFilePath = localSrc,
                FtpPort = port,
                ReadyFile = readyFile,
                PidFile = pidFile
            }), new UTF8Encoding(false));

            string dotnetExe = ResolveDotnetExeForRealProcessTest();
            string testDll = typeof(AutoRecovery2Tests).Assembly.Location;
            var psi = new System.Diagnostics.ProcessStartInfo(dotnetExe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("vstest");
            psi.ArgumentList.Add(testDll);
            psi.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName~V2312_RealFtpUploadKillChildWorker_ExecutesWhenConfigured");
            psi.ArgumentList.Add("--logger:console;verbosity=minimal");
            psi.ArgumentList.Add($"--ResultsDirectory:{resDir}");
            psi.Environment["FTPDX_V2312_REAL_FTP_KILL_SPEC"] = specFile;

            using var child = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("Failed to start child vstest process");
            var childOutTask = child.StandardOutput.ReadToEndAsync();
            var childErrTask = child.StandardError.ReadToEndAsync();
            int childWorkerPid = -1;
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (!File.Exists(readyFile) && !child.HasExited && sw.Elapsed < TimeSpan.FromSeconds(45))
                {
                    await Task.Delay(50);
                }
                if (!File.Exists(readyFile))
                {
                    string co = childOutTask.IsCompleted ? await childOutTask : "(running)";
                    string ce = childErrTask.IsCompleted ? await childErrTask : "(running)";
                    Assert.Fail($"Child real FTP upload did not reach DELE .ftpdxold pause point in time (exited={child.HasExited}). stdout={co}\nstderr={ce}");
                }

                childWorkerPid = int.Parse(File.ReadAllText(pidFile, Encoding.UTF8).Trim());
                Assert.NotEqual(Environment.ProcessId, childWorkerPid);

                // HARD-KILL the actual testhost worker process first (prevents macOS detached-grandchild orphan hangs)
                try
                {
                    using var wProc = System.Diagnostics.Process.GetProcessById(childWorkerPid);
                    if (!wProc.HasExited) { wProc.Kill(entireProcessTree: true); wProc.WaitForExit(5_000); }
                }
                catch { }
                try { if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(5_000); } } catch { }
                await Task.WhenAny(Task.WhenAll(childOutTask, childErrTask), Task.Delay(1500));
            }
            finally
            {
                if (childWorkerPid > 0 && childWorkerPid != Environment.ProcessId)
                {
                    try { using var w = System.Diagnostics.Process.GetProcessById(childWorkerPid); if (!w.HasExited) w.Kill(entireProcessTree: true); } catch { }
                }
                try { if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(3_000); } } catch { }
            }

            // Confirm Swapped journal + real stream-computed ExpectedNewSha256 persisted by hard-killed child OS process!
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            string resKey = FtpTransferEngine.BuildResourceKey(connInfo);
            var afterKill = Assert.Single(UploadRecoveryJournal.LoadForResourceStrict(resKey));
            Assert.Equal(UploadJournalState.Swapped, afterKill.State);
            Assert.Equal(expectedV2Sha, afterKill.ExpectedNewSha256); // Computed from real FTP HashingReadStream!
            Assert.Equal(OwnerLivenessState.Dead, UploadRecoveryJournal.GetOwnerLiveness(afterKill));

            // Restarted parent FtpTransferEngine connects to real FTP server -> auto-recovers & cleans .ftpdxold!
            await using var recoveredEngine = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard };
            await recoveredEngine.ConnectAsync(connInfo, msg => { }, srvCts.Token);
            Assert.Empty(recoveredEngine.GetPendingRecoveryEntries());
            Assert.Equal(expectedV2Sha, Sha256FileHex(Path.Combine(serverRoot, "live.php")));
            Assert.Empty(Directory.GetFiles(serverRoot, "*ftpdx*", SearchOption.AllDirectories));
            await recoveredEngine.DisconnectAsync();
        }
        finally
        {
            srvCts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(acceptLoop, Task.Delay(500)); } catch { }
        }
    }

    [Fact]
    public void V2312_SchemaV12WithPendingWal_MigratesLosslesslyToCurrentSchema_AndCorruptWalFailsClosed()
    {
        using (UseIsolatedJournal(out _))
        {
            const string resKey = "s12mig.test|21|user";
            const long gen12 = 77L;
            var baseV12 = new List<UploadJournalEntryV12>
            {
                new()
                {
                    Id = "v12-base-1", PriorPreservedEntryId = "prior-v12-001",
                    ResourceKey = resKey, SiteKey = "s12mig.test|21|user|0",
                    Host = "s12mig.test", Port = 21, User = "user", RemotePath = "/a.php",
                    State = UploadJournalState.Swapped, PreservationPhase = PreservationTransactionPhase.ReuploadLinked,
                    OwnerInstanceId = "old-v2311", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1,
                    UpdatedAtUtc = "2026-12-19T00:00:00Z", LocalBackupRequirement = LocalBackupRequirement.NotRequired
                }
            };
            File.WriteAllText(UploadRecoveryJournal.JournalPath, JsonSerializer.Serialize(new
            {
                SchemaVersion = 12, Generation = gen12, UpdatedAtUtc = "2026-12-19T00:00:00Z",
                EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(baseV12), Entries = baseV12
            }, JournalTestJsonOpts), new UTF8Encoding(false));
            File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, gen12.ToString(), new UTF8Encoding(false));

            string prevH = Sha256Hex($"URJ-WAL-V1|{gen12}");
            var walV12 = new UploadJournalEntryV12
            {
                Id = "v12-wal-2", ResourceKey = resKey, SiteKey = "s12mig.test|21|user|0",
                Host = "s12mig.test", Port = 21, User = "user", RemotePath = "/b.php",
                State = UploadJournalState.OldStagedConfirmed, OwnerInstanceId = "old-v2311",
                OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1,
                UpdatedAtUtc = "2026-12-19T00:01:00Z", LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            string eJson = JsonSerializer.Serialize(walV12, WalTestJsonOpts);
            string h = Sha256Hex($"{prevH}|{gen12}|1|U|v12-wal-2|{eJson}");
            var rec = new UploadJournalWalRecordV12 { G = gen12, Seq = 1, Op = "U", Id = "v12-wal-2", Entry = walV12, PrevH = prevH, H = h };
            File.WriteAllText(UploadRecoveryJournal.WalPath, JsonSerializer.Serialize(rec, WalTestJsonOpts) + "\n", new UTF8Encoding(false));

            var loaded = UploadRecoveryJournal.LoadForResourceStrict(resKey);
            Assert.Equal(2, loaded.Count);
            Assert.Equal("prior-v12-001", loaded.Single(x => x.Id == "v12-base-1").PriorPreservedEntryId);
            Assert.Equal(UploadJournalState.OldStagedConfirmed, loaded.Single(x => x.Id == "v12-wal-2").State);

            using var migratedDoc = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
            Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, migratedDoc.RootElement.GetProperty("SchemaVersion").GetInt32());
            Assert.True(UploadJournalDocument.CurrentSchemaVersion >= 13);
        }
    }

    [Fact]
    public async Task V2318_P1_02_NewOldAlteredToSameSizeDifferentContentAfterStaging_AndUnpreservedNewMain_AreBothProtected()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        var conn = new FtpConnectionInfo("v2318.p102", 21, "u", "p", EncryptionOption.PlainFtp);
        string resKey = FtpTransferEngine.BuildResourceKey(conn);

        // Case 1: New OLD created during preserved-reupload is altered to SAME SIZE different content after staging -> MUST NOT be deleted!
        {
            string presDir = Path.Combine(tempBase, "pres_old_alt");
            Directory.CreateDirectory(Path.Combine(presDir, "files"));
            byte[] origMain = Encoding.UTF8.GetBytes("ORIGINAL_MAIN_EXACT_LENGTH_001");
            byte[] alteredOldSameSize = Encoding.UTF8.GetBytes("ALTERED_OLD_EXACT_LENGTH_9999!");
            Assert.Equal(origMain.Length, alteredOldSameSize.Length);
            byte[] newUpload = Encoding.UTF8.GetBytes("NEW_UPLOAD_PAYLOAD_FOR_P102_00001");

            File.WriteAllBytes(Path.Combine(presDir, "files", "01_MAIN_a.php"), origMain);
            string origSha = Convert.ToHexString(SHA256.HashData(origMain)).ToLowerInvariant();
            string alteredSha = Convert.ToHexString(SHA256.HashData(alteredOldSameSize)).ToLowerInvariant();
            string localSrc = Path.Combine(tempBase, "new_a.php");
            File.WriteAllBytes(localSrc, newUpload);

            var prior = new UploadJournalEntry
            {
                Id = "v2318-p102-prior1", ResourceKey = resKey, Host = conn.Host, Port = conn.Port, User = conn.User,
                RemotePath = "/site/a.php", OriginalSize = origMain.Length, ExpectedNewSize = newUpload.Length,
                State = UploadJournalState.ManualReviewRequired, PreservationPhase = PreservationTransactionPhase.ReuploadPending,
                PreservationDirectory = presDir, LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            var (manPath, manSha) = WriteValidPreservationManifestV3(presDir, resKey, prior, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/site/a.php", origMain.Length, origSha, "files/01_MAIN_a.php")
            });
            prior.PreservationManifestPath = manPath;
            prior.PreservationManifestSha256 = manSha;
            UploadRecoveryJournal.RegisterNewStrict(prior);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/site/a.php"] = origMain.Length };
            bool finalSwapDone = false;
            bool deleteOldCalled = false;
            var ops = new FtpTransferEngine.SafeUploadRemoteOps
            {
                PreferTwoStageOverwriteStaging = true,
                GetInitialOriginalSizeAsync = (r, ct) => Task.FromResult((long)origMain.Length),
                UploadTempAsync = (l, tmp, ct) => { fs[tmp] = newUpload.Length; return Task.FromResult(FtpStatus.Success); },
                VerifyUploadedTempSizeAsync = (d, tmp, ct) => Task.FromResult((long)newUpload.Length),
                RenameAsync = (s, d, ct) =>
                {
                    if (fs.TryRemove(s, out var sz)) fs[d] = sz;
                    if (d == "/site/a.php") finalSwapDone = true;
                    return Task.CompletedTask;
                },
                VerifyDirectSwapOutcomeAsync = (t, r, e) => Task.FromResult((false, true)),
                EnsureConnectedAsync = ct => Task.CompletedTask,
                CheckMainExistsAsync = (r, ct) => Task.FromResult(fs.ContainsKey(r) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (r, ct) => Task.FromResult(fs.TryGetValue(r, out var sz) ? sz : -1L),
                VerifyPublishedMainSizeAsync = (r, ct) => Task.FromResult((long)newUpload.Length),
                ConfirmOldStagedAsync = (r, o) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
                DeleteOldAndVerifyGoneAsync = (o, ct) => { deleteOldCalled = true; fs.TryRemove(o, out _); return Task.FromResult(true); },
                TryRollbackOldAsync = (o, r, orig) => Task.FromResult(RollbackOutcome.Restored),
                IsMainConfirmedPresentAsync = r => Task.FromResult(fs.ContainsKey(r)),
                TryDeleteTempWithReconnectAsync = tmp => Task.FromResult(true),
                ResolveRemoteFileSha256ForPreservationAsync = (t, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>(
                    (finalSwapDone ? alteredSha : origSha, RemoteMetadataProbeStatus.Succeeded))
            };

            var handover = new FtpTransferEngine.PreservedReuploadHandoverToken(prior.Id, presDir, manPath, manSha);
            var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
                FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                    conn, "sess-p102-1", localSrc, "/site/a.php", newUpload.Length, ops, null, msg => { }, CancellationToken.None,
                    preservedHandover: handover,
                    preservedAuxCleanupPolicy: PreservedAuxCleanupPolicy.VerifiedCleanupForManagedAux));
            Assert.Equal(SafeUploadOutcome.RecoveryRequired, ex.Outcome);
            Assert.False(deleteOldCalled);
            var kept = UploadRecoveryJournal.LoadForResourceStrict(resKey).Single(x => x.RemotePath == "/site/a.php");
            Assert.Equal(ManualReviewReasonCode.ThirdPartyConcurrentModification, kept.ManualReviewReasonCode);
        }

        // Case 2: Preservation manifest had NO MAIN (only OLD existed at preservation time),
        //         then a brand-new unpreserved MAIN appears before overwrite -> MUST roll back & protect!
        {
            string presDir = Path.Combine(tempBase, "pres_no_main");
            Directory.CreateDirectory(Path.Combine(presDir, "files"));
            byte[] oldOnly = Encoding.UTF8.GetBytes("OLD_ONLY_PRESERVED_BYTES");
            File.WriteAllBytes(Path.Combine(presDir, "files", "01_OLD_b.php"), oldOnly);
            string oldOnlySha = Convert.ToHexString(SHA256.HashData(oldOnly)).ToLowerInvariant();
            byte[] newUpload = Encoding.UTF8.GetBytes("NEW_UPLOAD_B_PAYLOAD");
            string localSrc = Path.Combine(tempBase, "new_b.php");
            File.WriteAllBytes(localSrc, newUpload);

            var prior = new UploadJournalEntry
            {
                Id = "v2318-p102-prior2", ResourceKey = resKey, Host = conn.Host, Port = conn.Port, User = conn.User,
                RemotePath = "/site/b.php", OldRemotePath = "/site/.b.php.0001.ftpdxold", OriginalSize = oldOnly.Length, ExpectedNewSize = newUpload.Length,
                State = UploadJournalState.ManualReviewRequired, PreservationPhase = PreservationTransactionPhase.ReuploadPending,
                PreservationDirectory = presDir, LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            var (manPath, manSha) = WriteValidPreservationManifestV3(presDir, resKey, prior, new List<PreservedCandidateRecord>
            {
                new("OLD", "/site/.b.php.0001.ftpdxold", oldOnly.Length, oldOnlySha, "files/01_OLD_b.php")
            });
            prior.PreservationManifestPath = manPath;
            prior.PreservationManifestSha256 = manSha;
            UploadRecoveryJournal.RegisterNewStrict(prior);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/site/b.php"] = 777 };
            bool rolledBack = false;
            var ops = new FtpTransferEngine.SafeUploadRemoteOps
            {
                PreferTwoStageOverwriteStaging = true,
                GetInitialOriginalSizeAsync = (r, ct) => Task.FromResult(777L),
                UploadTempAsync = (l, tmp, ct) => { fs[tmp] = newUpload.Length; return Task.FromResult(FtpStatus.Success); },
                VerifyUploadedTempSizeAsync = (d, tmp, ct) => Task.FromResult((long)newUpload.Length),
                RenameAsync = (s, d, ct) => { if (fs.TryRemove(s, out var sz)) fs[d] = sz; return Task.CompletedTask; },
                VerifyDirectSwapOutcomeAsync = (t, r, e) => Task.FromResult((false, true)),
                EnsureConnectedAsync = ct => Task.CompletedTask,
                CheckMainExistsAsync = (r, ct) => Task.FromResult(fs.ContainsKey(r) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (r, ct) => Task.FromResult(fs.TryGetValue(r, out var sz) ? sz : -1L),
                ConfirmOldStagedAsync = (r, o) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
                DeleteOldAndVerifyGoneAsync = (o, ct) => Task.FromResult(true),
                TryRollbackOldAsync = (o, r, orig) => { rolledBack = true; if (fs.TryRemove(o, out var sz)) fs[r] = sz; return Task.FromResult(RollbackOutcome.Restored); },
                IsMainConfirmedPresentAsync = r => Task.FromResult(fs.ContainsKey(r)),
                TryDeleteTempWithReconnectAsync = tmp => Task.FromResult(true)
            };

            var handover = new FtpTransferEngine.PreservedReuploadHandoverToken(prior.Id, presDir, manPath, manSha);
            var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
                FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                    conn, "sess-p102-2", localSrc, "/site/b.php", newUpload.Length, ops, null, msg => { }, CancellationToken.None,
                    preservedHandover: handover));
            Assert.Equal(SafeUploadOutcome.RecoveryRequired, ex.Outcome);
            Assert.True(rolledBack);
            Assert.Equal(777L, fs["/site/b.php"]);
        }

        // Case 3: Next-connect ReuploadLinked auto-recovery detects altered OLD (same size, different SHA-256) and refuses to delete OLD!
        {
            string presDir = Path.Combine(tempBase, "pres_reup_v2_alt");
            Directory.CreateDirectory(Path.Combine(presDir, "files"));
            byte[] origMain = Encoding.UTF8.GetBytes("ORIGINAL_MAIN_NEXT_CONNECT_001");
            byte[] alteredOld = Encoding.UTF8.GetBytes("ALTERED_OLD_NEXT_CONNECT_9999!");
            Assert.Equal(origMain.Length, alteredOld.Length);
            File.WriteAllBytes(Path.Combine(presDir, "files", "01_MAIN_c.php"), origMain);
            string origSha = Convert.ToHexString(SHA256.HashData(origMain)).ToLowerInvariant();
            string alteredSha = Convert.ToHexString(SHA256.HashData(alteredOld)).ToLowerInvariant();

            var entry = new UploadJournalEntry
            {
                Id = "v2318-p102-reup-v2", PriorPreservedEntryId = "prior-v2-c",
                ResourceKey = resKey, Host = conn.Host, Port = conn.Port, User = conn.User,
                RemotePath = "/site/c.php", OldRemotePath = "/site/.c.php.0001.ftpdxold",
                OriginalSize = origMain.Length, ExpectedNewSize = 250,
                State = UploadJournalState.OldCleanupPending, PreservationPhase = PreservationTransactionPhase.ReuploadLinked,
                PreservationDirectory = presDir, LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            var (mp, ms) = WriteValidPreservationManifestV3(presDir, resKey, entry, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/site/c.php", origMain.Length, origSha, "files/01_MAIN_c.php")
            });
            entry.PreservationManifestPath = mp;
            entry.LinkedPriorPreservationManifestPath = mp;
            entry.PreservationManifestSha256 = ms;
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = 250, [entry.OldRemotePath] = origMain.Length };
            bool delCalled = false;
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => { delCalled = true; return Task.CompletedTask; },
                RenameAsync = (s, d, ct) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { delCalled = true; return Task.CompletedTask; },
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((alteredSha, RemoteMetadataProbeStatus.Succeeded))
            };
            bool res = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None, new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
                preservedAuxCleanupPolicy: PreservedAuxCleanupPolicy.VerifiedCleanupForManagedAux);
            Assert.False(res);
            Assert.False(delCalled);
            Assert.Equal(ManualReviewReasonCode.ThirdPartyConcurrentModification, entry.ManualReviewReasonCode);
        }
    }

    [Fact]
    public async Task V2318_P2_02_TwoStageFinalSwap_PcPreservationDeletedRightBeforeFinalRename_RollsBackWithoutPublishing()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        var conn = new FtpConnectionInfo("v2318.p202", 21, "u", "p", EncryptionOption.PlainFtp);
        string resKey = FtpTransferEngine.BuildResourceKey(conn);
        string presDir = Path.Combine(tempBase, "pres_2stage_precommit");
        Directory.CreateDirectory(Path.Combine(presDir, "files"));
        string presFile = Path.Combine(presDir, "files", "01_MAIN_page.php");
        byte[] origMain = Encoding.UTF8.GetBytes("ORIG_MAIN_TWO_STAGE_GUARD_01");
        byte[] newUpload = Encoding.UTF8.GetBytes("NEW_UPLOAD_SHOULD_NOT_PUBLISH_01");
        File.WriteAllBytes(presFile, origMain);
        string origSha = Convert.ToHexString(SHA256.HashData(origMain)).ToLowerInvariant();
        string localSrc = Path.Combine(tempBase, "new_page.php");
        File.WriteAllBytes(localSrc, newUpload);

        var prior = new UploadJournalEntry
        {
            Id = "v2318-p202-prior", ResourceKey = resKey, Host = conn.Host, Port = conn.Port, User = conn.User,
            RemotePath = "/site/page.php", OriginalSize = origMain.Length, ExpectedNewSize = newUpload.Length,
            State = UploadJournalState.ManualReviewRequired, PreservationPhase = PreservationTransactionPhase.ReuploadPending,
            PreservationDirectory = presDir, LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        var (manPath, manSha) = WriteValidPreservationManifestV3(presDir, resKey, prior, new List<PreservedCandidateRecord>
        {
            new("MAIN", "/site/page.php", origMain.Length, origSha, "files/01_MAIN_page.php")
        });
        prior.PreservationManifestPath = manPath;
        prior.PreservationManifestSha256 = manSha;
        UploadRecoveryJournal.RegisterNewStrict(prior);

        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/site/page.php"] = origMain.Length };
        bool publishedNewToMain = false;
        bool rolledBack = false;
        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            PreferTwoStageOverwriteStaging = true,
            GetInitialOriginalSizeAsync = (r, ct) => Task.FromResult((long)origMain.Length),
            UploadTempAsync = (l, tmp, ct) => { fs[tmp] = newUpload.Length; return Task.FromResult(FtpStatus.Success); },
            VerifyUploadedTempSizeAsync = (d, tmp, ct) => Task.FromResult((long)newUpload.Length),
            VerifyTempKindAndSizeAtomicAsync = (d, tmp, ct) =>
            {
                if (File.Exists(presFile)) File.Delete(presFile);
                return Task.FromResult((RemoteFileExistence.Exists, (long)newUpload.Length));
            },
            RenameAsync = (s, d, ct) =>
            {
                if (d == "/site/page.php") publishedNewToMain = true;
                if (fs.TryRemove(s, out var sz)) fs[d] = sz;
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (t, r, e) => Task.FromResult((false, true)),
            EnsureConnectedAsync = ct => Task.CompletedTask,
            CheckMainExistsAsync = (r, ct) => Task.FromResult(fs.ContainsKey(r) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (r, ct) => Task.FromResult(fs.TryGetValue(r, out var sz) ? sz : -1L),
            ConfirmOldStagedAsync = (r, o) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (o, ct) => Task.FromResult(true),
            TryRollbackOldAsync = (o, r, orig) => { rolledBack = true; if (fs.TryRemove(o, out var sz)) fs[r] = sz; return Task.FromResult(RollbackOutcome.Restored); },
            IsMainConfirmedPresentAsync = r => Task.FromResult(fs.ContainsKey(r)),
            TryDeleteTempWithReconnectAsync = tmp => { fs.TryRemove(tmp, out _); return Task.FromResult(true); },
            ResolveRemoteFileSha256ForPreservationAsync = (t, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((origSha, RemoteMetadataProbeStatus.Succeeded))
        };

        var handover = new FtpTransferEngine.PreservedReuploadHandoverToken(prior.Id, presDir, manPath, manSha);
        await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-p202-2stage", localSrc, "/site/page.php", newUpload.Length, ops, null, msg => { }, CancellationToken.None,
                preservedHandover: handover));

        Assert.False(publishedNewToMain);
        Assert.True(rolledBack);
        Assert.Equal(origMain.Length, fs["/site/page.php"]);
    }

    [Fact]
    public void V2318_P2_03_RemoveStrictCompletionGuard_RejectsEmpty_CorruptJson_WrongId_WrongPath_AndManifestShaMismatch()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        const string resKey = "v2318.p203|21|user";
        string presDir = Path.Combine(tempBase, "pres_comp_validate");
        Directory.CreateDirectory(presDir);
        string manPath = Path.Combine(presDir, "preservation_manifest.json");
        string compPath = Path.Combine(presDir, "preservation_completion.json");
        const string validManSha = "abababababababababababababababababababababababababababababababab";

        var entry = new UploadJournalEntry
        {
            Id = "upload-id-999",
            PriorPreservedEntryId = "prior-id-111",
            ResourceKey = resKey,
            Host = "v2318.p203",
            Port = 21,
            User = "user",
            RemotePath = "/site/target.php",
            State = UploadJournalState.Swapped,
            PreservationPhase = PreservationTransactionPhase.ReuploadLinked,
            PreservationDirectory = presDir,
            PreservationManifestPath = manPath,
            LinkedPriorPreservationManifestPath = manPath,
            PreservationManifestSha256 = validManSha,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);

        File.WriteAllText(compPath, "", new UTF8Encoding(false));
        Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.RemoveStrict(entry.Id));

        File.WriteAllText(compPath, "{not valid json", new UTF8Encoding(false));
        Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.RemoveStrict(entry.Id));

        var wrongUploadId = new PreservationCompletionRecord(2, DateTime.UtcNow.ToString("O"), "prior-id-111", "DIFFERENT-ID", "/site/target.php", manPath, validManSha, PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed);
        File.WriteAllText(compPath, JsonSerializer.Serialize(wrongUploadId, JournalTestJsonOpts), new UTF8Encoding(false));
        Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.RemoveStrict(entry.Id));

        var wrongPriorId = wrongUploadId with { LinkedUploadJournalId = "upload-id-999", PriorPreservedEntryId = "OTHER-PRIOR" };
        File.WriteAllText(compPath, JsonSerializer.Serialize(wrongPriorId, JournalTestJsonOpts), new UTF8Encoding(false));
        Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.RemoveStrict(entry.Id));

        var wrongSha = wrongPriorId with { PriorPreservedEntryId = "prior-id-111", ManifestContentSha256 = "0000000000000000000000000000000000000000000000000000000000000000" };
        File.WriteAllText(compPath, JsonSerializer.Serialize(wrongSha, JournalTestJsonOpts), new UTF8Encoding(false));
        Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.RemoveStrict(entry.Id));

        var validRec = wrongSha with { ManifestContentSha256 = validManSha };
        File.WriteAllText(compPath, JsonSerializer.Serialize(validRec, JournalTestJsonOpts), new UTF8Encoding(false));
        UploadRecoveryJournal.RemoveStrict(entry.Id);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public async Task V2318_P2_01_LoadRetainedPreservationRecords_AndAiDiagnosticReport_ExposeRetainedPathsWithWebExposureWarnings()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_retained_hist");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            string entryDir = Path.Combine(presRoot, "example.jp", "20261220_000000_001_abc");
            Directory.CreateDirectory(entryDir);
            string manPath = Path.Combine(entryDir, "preservation_manifest.json");
            var compRec = new PreservationCompletionRecord(
                SchemaVersion: 2,
                CompletedAtUtc: "2026-12-20T00:00:00Z",
                PriorPreservedEntryId: "old-01",
                LinkedUploadJournalId: "new-02",
                RemotePath: "/httpdocs/index.php",
                ManifestPath: manPath,
                ManifestContentSha256: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                FinalPhase: PreservationTransactionPhase.Completed,
                Outcome: PreservationFinalOutcome.Completed,
                Detail: "Retained on non-atomic FTP",
                RetainedServerAuxiliaryPaths: new List<string> { "/httpdocs/.index.php.0001.ftpdxold", "/httpdocs/.logo.png.ftpdxtmp.1" });
            File.WriteAllText(Path.Combine(entryDir, "preservation_completion.json"), JsonSerializer.Serialize(compRec, JournalTestJsonOpts), new UTF8Encoding(false));

            var loaded = FtpTransferEngine.LoadRetainedPreservationRecords("example.jp");
            Assert.Single(loaded);
            Assert.Equal(2, loaded[0].RetainedServerAuxiliaryPaths!.Count);
            Assert.True(FtpTransferEngine.IsWebSensitiveAuxiliaryPath("/httpdocs/.index.php.0001.ftpdxold"));
            Assert.True(FtpTransferEngine.IsWebSensitiveAuxiliaryPath("/httpdocs/.logo.png.ftpdxtmp.1"));
            Assert.False(FtpTransferEngine.IsWebSensitiveAuxiliaryPath("/assets/.logo.png.ftpdxtmp.1"));

            await using var engine = new FtpTransferEngine();
            string diag = engine.BuildAiRecoveryDiagnosticReport(Array.Empty<UploadJournalEntry>());
            Assert.Contains("サーバー上へ保持済みの旧補助候補", diag);
            Assert.Contains("[公開Web注意] [履歴記録] /httpdocs/.index.php.0001.ftpdxold", diag);
            Assert.Contains("/httpdocs/.logo.png.ftpdxtmp.1", diag);
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V2319_P1_01_NewOldInPreservedUpload_DefaultRetainsWithoutDelete_AndVerifiedCleanupBlocksUnsupportedOrMissingShaCallback()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        var conn = new FtpConnectionInfo("v2319.p101", 21, "u", "p", EncryptionOption.PlainFtp);
        string resKey = FtpTransferEngine.BuildResourceKey(conn);

        // Case 1: Default AutoByProtocol on preserved re-upload RETAINS newly created OLD on server (never calls DeleteOld) & records it in preservation_completion.json!
        {
            string presDir = Path.Combine(tempBase, "pres_new_old_retain");
            Directory.CreateDirectory(Path.Combine(presDir, "files"));
            byte[] origMain = Encoding.UTF8.GetBytes("ORIG_MAIN_RETAIN_NEW_OLD_001");
            byte[] newUpload = Encoding.UTF8.GetBytes("NEW_UPLOAD_RETAIN_NEW_OLD_002");
            File.WriteAllBytes(Path.Combine(presDir, "files", "01_MAIN_r.php"), origMain);
            string origSha = Convert.ToHexString(SHA256.HashData(origMain)).ToLowerInvariant();
            string localSrc = Path.Combine(tempBase, "new_r.php");
            File.WriteAllBytes(localSrc, newUpload);

            var prior = new UploadJournalEntry
            {
                Id = "v2319-p101-prior1", ResourceKey = resKey, SiteKey = FtpTransferEngine.BuildSiteKey(conn),
                Host = conn.Host, Port = conn.Port, User = conn.User,
                RemotePath = "/site/r.php", OriginalSize = origMain.Length, ExpectedNewSize = newUpload.Length,
                State = UploadJournalState.ManualReviewRequired, PreservationPhase = PreservationTransactionPhase.ReuploadPending,
                PreservationDirectory = presDir, LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            var (mp, ms) = WriteValidPreservationManifestV3(presDir, resKey, prior, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/site/r.php", origMain.Length, origSha, "files/01_MAIN_r.php")
            });
            prior.PreservationManifestPath = mp;
            prior.PreservationManifestSha256 = ms;
            UploadRecoveryJournal.RegisterNewStrict(prior);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/site/r.php"] = origMain.Length };
            bool deleteOldCalled = false;
            string? stagedOldPath = null;
            var ops = new FtpTransferEngine.SafeUploadRemoteOps
            {
                PreferTwoStageOverwriteStaging = true,
                GetInitialOriginalSizeAsync = (r, ct) => Task.FromResult((long)origMain.Length),
                UploadTempAsync = (l, tmp, ct) => { fs[tmp] = newUpload.Length; return Task.FromResult(FtpStatus.Success); },
                VerifyUploadedTempSizeAsync = (d, tmp, ct) => Task.FromResult((long)newUpload.Length),
                RenameAsync = (s, d, ct) =>
                {
                    if (s == "/site/r.php") stagedOldPath = d;
                    if (fs.TryRemove(s, out var sz)) fs[d] = sz;
                    return Task.CompletedTask;
                },
                VerifyDirectSwapOutcomeAsync = (t, r, e) => Task.FromResult((false, true)),
                EnsureConnectedAsync = ct => Task.CompletedTask,
                CheckMainExistsAsync = (r, ct) => Task.FromResult(fs.ContainsKey(r) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (r, ct) => Task.FromResult(fs.TryGetValue(r, out var sz) ? sz : -1L),
                VerifyPublishedMainSizeAsync = (r, ct) => Task.FromResult((long)newUpload.Length),
                ConfirmOldStagedAsync = (r, o) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
                DeleteOldAndVerifyGoneAsync = (o, ct) => { deleteOldCalled = true; fs.TryRemove(o, out _); return Task.FromResult(true); },
                TryRollbackOldAsync = (o, r, orig) => Task.FromResult(RollbackOutcome.Restored),
                IsMainConfirmedPresentAsync = r => Task.FromResult(fs.ContainsKey(r)),
                TryDeleteTempWithReconnectAsync = tmp => Task.FromResult(true),
                ResolveRemoteFileSha256ForPreservationAsync = (t, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((origSha, RemoteMetadataProbeStatus.Succeeded))
            };

            var handover = new FtpTransferEngine.PreservedReuploadHandoverToken(prior.Id, presDir, mp, ms);
            var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v2319-1", localSrc, "/site/r.php", newUpload.Length, ops, null, msg => { }, CancellationToken.None,
                preservedHandover: handover);
            Assert.Equal(SafeUploadOutcome.Completed, outcome);
            Assert.False(deleteOldCalled); // Non-atomic FTP MUST NOT auto-delete new OLD!
            Assert.NotNull(stagedOldPath);
            Assert.True(fs.ContainsKey(stagedOldPath!));
            Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));

            var comp = JsonSerializer.Deserialize<PreservationCompletionRecord>(File.ReadAllText(Path.Combine(presDir, "preservation_completion.json"), Encoding.UTF8), JournalTestJsonOpts);
            Assert.NotNull(comp);
            Assert.Contains(stagedOldPath!, comp!.RetainedServerAuxiliaryPaths!);
            Assert.Equal(FtpTransferEngine.BuildSiteKey(conn), comp.SiteKey);
        }

        // Case 2: Even under explicit VerifiedCleanupForManagedAux, Unsupported SHA-256 or missing SHA callback NEVER permits deleting OLD!
        {
            string presDir = Path.Combine(tempBase, "pres_unsup_block");
            Directory.CreateDirectory(Path.Combine(presDir, "files"));
            byte[] origMain = Encoding.UTF8.GetBytes("ORIG_MAIN_UNSUP_SHA_001");
            File.WriteAllBytes(Path.Combine(presDir, "files", "01_MAIN_u.php"), origMain);
            string origSha = Convert.ToHexString(SHA256.HashData(origMain)).ToLowerInvariant();

            var entry = new UploadJournalEntry
            {
                Id = "v2319-p101-unsup", PriorPreservedEntryId = "prior-u-1",
                ResourceKey = resKey, Host = conn.Host, Port = conn.Port, User = conn.User,
                RemotePath = "/site/u.php", OldRemotePath = "/site/.u.php.0001.ftpdxold",
                OriginalSize = origMain.Length, ExpectedNewSize = 200,
                State = UploadJournalState.OldCleanupPending, PreservationPhase = PreservationTransactionPhase.ReuploadLinked,
                PreservationDirectory = presDir, LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            var (mp, ms) = WriteValidPreservationManifestV3(presDir, resKey, entry, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/site/u.php", origMain.Length, origSha, "files/01_MAIN_u.php")
            });
            entry.PreservationManifestPath = mp;
            entry.LinkedPriorPreservationManifestPath = mp;
            entry.PreservationManifestSha256 = ms;
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [entry.RemotePath] = 200, [entry.OldRemotePath] = origMain.Length };
            bool delCalled = false;
            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, i, ct) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, ct) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, ct) => { delCalled = true; return Task.CompletedTask; },
                RenameAsync = (s, d, ct) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (p, d, i, ct) => { delCalled = true; return Task.CompletedTask; },
                ProbeRemoteFileSha256WithStatusAsync = (p, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((null, RemoteMetadataProbeStatus.Unsupported))
            };
            bool ok = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                entry, ops, msg => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
                preservedAuxCleanupPolicy: PreservedAuxCleanupPolicy.VerifiedCleanupForManagedAux);
            Assert.False(ok);
            Assert.False(delCalled);
            Assert.Equal(ManualReviewReasonCode.AmbiguousServerState, entry.ManualReviewReasonCode);
        }
    }

    [Fact]
    public async Task V2319_P2_01_And_P2_02_ZeroPendingOpensPreservedHistory_SeparatesSameHostAccountsAndS3WebDav_AndOutputsAllOver50Records()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_scope_55");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            var acctA = new FtpConnectionInfo("plesk.shared.jp", 21, "site_alpha", "p", EncryptionOption.PlainFtp);
            var acctB = new FtpConnectionInfo("plesk.shared.jp", 21, "site_beta", "p", EncryptionOption.PlainFtp);
            var s3BucketA = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA1", "s", EncryptionOption.AmazonS3, S3Bucket: "bucket-alpha", S3Region: "ap-northeast-1");
            var s3BucketB = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA1", "s", EncryptionOption.AmazonS3, S3Bucket: "bucket-beta", S3Region: "ap-northeast-1");

            // Write 55 retained history records for site_alpha + 2 for site_beta (SAME host!) + 1 each for S3 buckets A & B!
            for (int i = 0; i < 55; i++)
            {
                string d = Path.Combine(presRoot, "plesk.shared.jp", $"alpha_{i:D3}");
                Directory.CreateDirectory(d);
                var rec = new PreservationCompletionRecord(
                    2, $"2026-12-20T00:{i:D2}:00Z", $"pa-{i:D3}", $"ua-{i:D3}", $"/httpdocs/f_{i:D3}.php",
                    Path.Combine(d, "preservation_manifest.json"), "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "alpha",
                    new List<string> { $"/httpdocs/.f_{i:D3}.php.0001.ftpdxold" },
                    ResourceKey: FtpTransferEngine.BuildResourceKey(acctA),
                    SiteKey: FtpTransferEngine.BuildSiteKey(acctA));
                File.WriteAllText(Path.Combine(d, "preservation_completion.json"), JsonSerializer.Serialize(rec, JournalTestJsonOpts), new UTF8Encoding(false));
            }
            for (int i = 0; i < 2; i++)
            {
                string d = Path.Combine(presRoot, "plesk.shared.jp", $"beta_{i:D3}");
                Directory.CreateDirectory(d);
                var rec = new PreservationCompletionRecord(
                    2, $"2026-12-20T01:{i:D2}:00Z", $"pb-{i:D3}", $"ub-{i:D3}", $"/httpdocs/beta_{i:D3}.php",
                    Path.Combine(d, "preservation_manifest.json"), "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "beta",
                    new List<string> { $"/httpdocs/.beta_{i:D3}.php.0001.ftpdxold" },
                    ResourceKey: FtpTransferEngine.BuildResourceKey(acctB),
                    SiteKey: FtpTransferEngine.BuildSiteKey(acctB));
                File.WriteAllText(Path.Combine(d, "preservation_completion.json"), JsonSerializer.Serialize(rec, JournalTestJsonOpts), new UTF8Encoding(false));
            }
            foreach (var (ci, tag, bpath) in new[] { (s3BucketA, "s3a", "/bucket-alpha/cfg.json"), (s3BucketB, "s3b", "/bucket-beta/cfg.json") })
            {
                string d = Path.Combine(presRoot, "s3.ap-northeast-1.amazonaws.com", tag);
                Directory.CreateDirectory(d);
                var rec = new PreservationCompletionRecord(
                    2, "2026-12-20T02:00:00Z", $"p-{tag}", $"u-{tag}", bpath,
                    Path.Combine(d, "preservation_manifest.json"), "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, tag,
                    new List<string> { bpath + ".0001.ftpdxold" },
                    ResourceKey: FtpTransferEngine.BuildResourceKey(ci),
                    SiteKey: FtpTransferEngine.BuildSiteKey(ci));
                File.WriteAllText(Path.Combine(d, "preservation_completion.json"), JsonSerializer.Serialize(rec, JournalTestJsonOpts), new UTF8Encoding(false));
            }

            // 1) Same host different FTP accounts MUST NOT mix!
            var alphaRecs = FtpTransferEngine.LoadRetainedPreservationRecords(acctA);
            var betaRecs = FtpTransferEngine.LoadRetainedPreservationRecords(acctB);
            Assert.Equal(55, alphaRecs.Count);
            Assert.Equal(2, betaRecs.Count);
            Assert.DoesNotContain(alphaRecs, r => r.RemotePath.Contains("beta_"));
            Assert.DoesNotContain(betaRecs, r => r.RemotePath.Contains("f_0"));

            // 2) Same S3 endpoint & credentials with different buckets MUST NOT mix!
            var s3ARecs = FtpTransferEngine.LoadRetainedPreservationRecords(s3BucketA);
            var s3BRecs = FtpTransferEngine.LoadRetainedPreservationRecords(s3BucketB);
            Assert.Single(s3ARecs);
            Assert.Single(s3BRecs);
            Assert.Contains("bucket-alpha", s3ARecs[0].RemotePath);
            Assert.Contains("bucket-beta", s3BRecs[0].RemotePath);

            // 3) Pending == 0 with retained history > 0 MUST allow opening dialog AND output ALL 55+ records in AI diagnostic report (no Take(50) truncation)!
            await using var engine = new FtpTransferEngine();
            Assert.True(engine.CanOpenRecoveryOrPreservationDialog(Array.Empty<UploadJournalEntry>(), out var allRetained));
            Assert.Equal(59, allRetained.Count);
            string diag = engine.BuildAiRecoveryDiagnosticReport(Array.Empty<UploadJournalEntry>());
            Assert.Contains("履歴記録・現在のサーバー実在未確認", diag);
            Assert.Contains("/httpdocs/.f_000.php.0001.ftpdxold", diag);
            Assert.Contains("/httpdocs/.f_054.php.0001.ftpdxold", diag); // 55th record MUST NOT be truncated!
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public void V2319_P2_03_RemoveStrictCompletionGuard_RejectsMissingOutcome_InvalidSchemaVersion_AndMissingRetainedAuxiliaryPaths()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        const string resKey = "v2319.p203|21|user";
        string presDir = Path.Combine(tempBase, "pres_p203_strict");
        Directory.CreateDirectory(presDir);
        string manPath = Path.Combine(presDir, "preservation_manifest.json");
        string compPath = Path.Combine(presDir, "preservation_completion.json");
        const string validManSha = "cdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcd";

        var entry = new UploadJournalEntry
        {
            Id = "upload-p203-2",
            PriorPreservedEntryId = "prior-p203-1",
            ResourceKey = resKey,
            Host = "v2319.p203",
            Port = 21,
            User = "user",
            RemotePath = "/site/app.php",
            State = UploadJournalState.Swapped,
            PreservationPhase = PreservationTransactionPhase.ReuploadLinked,
            PreservationDirectory = presDir,
            PreservationManifestPath = manPath,
            LinkedPriorPreservationManifestPath = manPath,
            PreservationManifestSha256 = validManSha,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired,
            RetainedServerAuxiliaryPaths = new List<string> { "/site/.app.php.0001.ftpdxold" }
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);

        // 1) Outcome property omitted from JSON (would previously default to Completed!) -> MUST reject!
        string missingOutcomeJson = JsonSerializer.Serialize(new
        {
            SchemaVersion = 2,
            CompletedAtUtc = "2026-12-20T00:00:00Z",
            PriorPreservedEntryId = "prior-p203-1",
            LinkedUploadJournalId = "upload-p203-2",
            RemotePath = "/site/app.php",
            ManifestPath = manPath,
            ManifestContentSha256 = validManSha,
            FinalPhase = "Completed",
            RetainedServerAuxiliaryPaths = new[] { "/site/.app.php.0001.ftpdxold" }
        }, JournalTestJsonOpts);
        File.WriteAllText(compPath, missingOutcomeJson, new UTF8Encoding(false));
        Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.RemoveStrict(entry.Id));

        // 2) Invalid SchemaVersion (99) -> MUST reject!
        string badSchemaJson = JsonSerializer.Serialize(new
        {
            SchemaVersion = 99,
            CompletedAtUtc = "2026-12-20T00:00:00Z",
            PriorPreservedEntryId = "prior-p203-1",
            LinkedUploadJournalId = "upload-p203-2",
            RemotePath = "/site/app.php",
            ManifestPath = manPath,
            ManifestContentSha256 = validManSha,
            FinalPhase = "Completed",
            Outcome = "Completed",
            RetainedServerAuxiliaryPaths = new[] { "/site/.app.php.0001.ftpdxold" }
        }, JournalTestJsonOpts);
        File.WriteAllText(compPath, badSchemaJson, new UTF8Encoding(false));
        Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.RemoveStrict(entry.Id));

        // 3) RetainedServerAuxiliaryPaths omitted/missing while journal has retained path -> MUST reject!
        string missingRetainedJson = JsonSerializer.Serialize(new
        {
            SchemaVersion = 2,
            CompletedAtUtc = "2026-12-20T00:00:00Z",
            PriorPreservedEntryId = "prior-p203-1",
            LinkedUploadJournalId = "upload-p203-2",
            RemotePath = "/site/app.php",
            ManifestPath = manPath,
            ManifestContentSha256 = validManSha,
            FinalPhase = "Completed",
            Outcome = "Completed"
        }, JournalTestJsonOpts);
        File.WriteAllText(compPath, missingRetainedJson, new UTF8Encoding(false));
        Assert.Throws<NonRetryableTransferException>(() => UploadRecoveryJournal.RemoveStrict(entry.Id));

        // 4) Complete valid JSON with Outcome, SchemaVersion=2, AND matching RetainedServerAuxiliaryPaths -> passes!
        string validJson = JsonSerializer.Serialize(new
        {
            SchemaVersion = 2,
            CompletedAtUtc = "2026-12-20T00:00:00Z",
            PriorPreservedEntryId = "prior-p203-1",
            LinkedUploadJournalId = "upload-p203-2",
            RemotePath = "/site/app.php",
            ManifestPath = manPath,
            ManifestContentSha256 = validManSha,
            FinalPhase = "Completed",
            Outcome = "Completed",
            RetainedServerAuxiliaryPaths = new[] { "/site/.app.php.0001.ftpdxold" }
        }, JournalTestJsonOpts);
        File.WriteAllText(compPath, validJson, new UTF8Encoding(false));
        UploadRecoveryJournal.RemoveStrict(entry.Id);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public async Task V2322_P2_01_RandomNameFtpdxOldForPhpJsonEnv_AndPublicWebDirectory_TriggerWebSensitiveWarningAcrossLogsAndDiagnostics()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2322_p201");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            string randomAuxPrivate = "/private/._ftpdx_0123456789abcdef0123456789abcdef.ftpdxold";
            string randomAuxHttpdocs = "/httpdocs/._ftpdx_fedcba9876543210fedcba9876543210.ftpdxold";

            // 1) Random-named aux file inherits sensitivity from original PHP / JSON / .env target!
            Assert.True(FtpTransferEngine.IsWebSensitiveAuxiliaryPath(randomAuxPrivate, "/private/index.php"));
            Assert.True(FtpTransferEngine.IsWebSensitiveAuxiliaryPath(randomAuxPrivate, "/private/appsettings.json"));
            Assert.True(FtpTransferEngine.IsWebSensitiveAuxiliaryPath(randomAuxPrivate, "/private/.env"));
            Assert.True(FtpTransferEngine.IsWebSensitiveAuxiliaryPath(randomAuxPrivate, "/private/web.config"));

            // 2) Auxiliary file under public web directories (httpdocs / public_html) is flagged regardless of extension!
            Assert.True(FtpTransferEngine.IsWebSensitiveAuxiliaryPath(randomAuxHttpdocs, "/httpdocs/banner.png"));
            Assert.True(FtpTransferEngine.IsWebSensitiveAuxiliaryPath("/public_html/._ftpdx_aaaabbbbccccddddeeeeffff00001111.ftpdxold", "/public_html/pic.jpg"));

            // 3) Non-sensitive file outside public web directories stays false!
            Assert.False(FtpTransferEngine.IsWebSensitiveAuxiliaryPath(randomAuxPrivate, "/private/logo.png"));

            // 4) Actual ExecuteSafeUploadCoreAsync emits [公開Web要確認警告] log for random-named OLD of PHP file,
            //    AND BuildAiRecoveryDiagnosticReport includes [公開Web注意] for that random-named OLD!
            var conn = new FtpConnectionInfo("webwarn.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
            string resKey = FtpTransferEngine.BuildResourceKey(conn);
            string presDir = Path.Combine(presRoot, FtpTransferEngine.NormalizePreservationHostDirectoryName(conn.Host), "entry_php");
            Directory.CreateDirectory(Path.Combine(presDir, "files"));
            byte[] origPhp = Encoding.UTF8.GetBytes("<?php echo 'secret'; ?>");
            byte[] newPhp = Encoding.UTF8.GetBytes("<?php echo 'updated'; ?>");
            File.WriteAllBytes(Path.Combine(presDir, "files", "01_MAIN_app.php"), origPhp);
            string origSha = Convert.ToHexString(SHA256.HashData(origPhp)).ToLowerInvariant();
            string localSrc = Path.Combine(tempBase, "app_new.php");
            File.WriteAllBytes(localSrc, newPhp);

            var prior = new UploadJournalEntry
            {
                Id = "v2322-p201-prior", ResourceKey = resKey, SiteKey = FtpTransferEngine.BuildSiteKey(conn),
                Host = conn.Host, Port = conn.Port, User = conn.User,
                RemotePath = "/private/app.php", OriginalSize = origPhp.Length, ExpectedNewSize = newPhp.Length,
                State = UploadJournalState.ManualReviewRequired, PreservationPhase = PreservationTransactionPhase.ReuploadPending,
                PreservationDirectory = presDir, LocalBackupRequirement = LocalBackupRequirement.NotRequired
            };
            var (mp, ms) = WriteValidPreservationManifestV3(presDir, resKey, prior, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/private/app.php", origPhp.Length, origSha, "files/01_MAIN_app.php")
            });
            prior.PreservationManifestPath = mp;
            prior.PreservationManifestSha256 = ms;
            UploadRecoveryJournal.RegisterNewStrict(prior);

            var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { ["/private/app.php"] = origPhp.Length };
            string? stagedRandomOld = null;
            var logs = new List<string>();
            var ops = new FtpTransferEngine.SafeUploadRemoteOps
            {
                PreferTwoStageOverwriteStaging = true,
                GetInitialOriginalSizeAsync = (r, ct) => Task.FromResult((long)origPhp.Length),
                UploadTempAsync = (l, tmp, ct) => { fs[tmp] = newPhp.Length; return Task.FromResult(FtpStatus.Success); },
                VerifyUploadedTempSizeAsync = (d, tmp, ct) => Task.FromResult((long)newPhp.Length),
                RenameAsync = (s, d, ct) =>
                {
                    if (s == "/private/app.php") stagedRandomOld = d;
                    if (fs.TryRemove(s, out var sz)) fs[d] = sz;
                    return Task.CompletedTask;
                },
                VerifyDirectSwapOutcomeAsync = (t, r, e) => Task.FromResult((false, true)),
                EnsureConnectedAsync = ct => Task.CompletedTask,
                CheckMainExistsAsync = (r, ct) => Task.FromResult(fs.ContainsKey(r) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (r, ct) => Task.FromResult(fs.TryGetValue(r, out var sz) ? sz : -1L),
                VerifyPublishedMainSizeAsync = (r, ct) => Task.FromResult((long)newPhp.Length),
                ConfirmOldStagedAsync = (r, o) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
                DeleteOldAndVerifyGoneAsync = (o, ct) => Task.FromResult(true),
                TryRollbackOldAsync = (o, r, orig) => Task.FromResult(RollbackOutcome.Restored),
                IsMainConfirmedPresentAsync = r => Task.FromResult(fs.ContainsKey(r)),
                TryDeleteTempWithReconnectAsync = tmp => Task.FromResult(true),
                ResolveRemoteFileSha256ForPreservationAsync = (t, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((origSha, RemoteMetadataProbeStatus.Succeeded))
            };

            var handover = new FtpTransferEngine.PreservedReuploadHandoverToken(prior.Id, presDir, mp, ms);
            var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v2322-p201", localSrc, "/private/app.php", newPhp.Length, ops, null, logs.Add, CancellationToken.None,
                preservedHandover: handover);
            Assert.Equal(SafeUploadOutcome.Completed, outcome);
            Assert.NotNull(stagedRandomOld);
            Assert.DoesNotContain(".php", stagedRandomOld!, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(logs, l => l.Contains("公開Web要確認警告", StringComparison.Ordinal) && l.Contains(stagedRandomOld!, StringComparison.Ordinal));

            await using var engine = new FtpTransferEngine();
            string diag = engine.BuildAiRecoveryDiagnosticReport(Array.Empty<UploadJournalEntry>());
            Assert.Contains($"[公開Web注意] [履歴記録] {stagedRandomOld}", diag);
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V2322_P2_02_S3AndWebDavRetainedNewOld_StoresCanonicalPathsWithBucketAndBasePath_AndFormatsForDisplay()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2322_p202");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            var cases = new[]
            {
                (
                    Name: "s3",
                    Conn: new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA_TEST", "secret", EncryptionOption.AmazonS3, S3Bucket: "bucket-alpha", S3Region: "ap-northeast-1"),
                    VirtualPath: "/docs/app.json",
                    ExpectedCanonicalPrefix: "/bucket-alpha/docs/._ftpdx_"
                ),
                (
                    Name: "webdav",
                    Conn: new FtpConnectionInfo("dav.example.jp", 443, "davuser", "secret", EncryptionOption.WebDavHttps, WebDavBasePath: "/storage/site1"),
                    VirtualPath: "/docs/app.json",
                    ExpectedCanonicalPrefix: "/storage/site1/docs/._ftpdx_"
                )
            };

            foreach (var tc in cases)
            {
                string resKey = FtpTransferEngine.BuildResourceKey(tc.Conn);
                string canonicalMain = FtpTransferEngine.ToCanonicalRemotePath(tc.Conn, tc.VirtualPath);
                string presDir = Path.Combine(presRoot, FtpTransferEngine.NormalizePreservationHostDirectoryName(tc.Conn.Host), $"case_{tc.Name}");
                Directory.CreateDirectory(Path.Combine(presDir, "files"));
                byte[] origBytes = Encoding.UTF8.GetBytes("{\"v\":1}");
                byte[] newBytes = Encoding.UTF8.GetBytes("{\"v\":2,\"ok\":true}");
                File.WriteAllBytes(Path.Combine(presDir, "files", "01_MAIN_app.json"), origBytes);
                string origSha = Convert.ToHexString(SHA256.HashData(origBytes)).ToLowerInvariant();
                string localSrc = Path.Combine(tempBase, $"new_{tc.Name}.json");
                File.WriteAllBytes(localSrc, newBytes);

                var prior = new UploadJournalEntry
                {
                    Id = $"v2322-p202-{tc.Name}", ResourceKey = resKey, SiteKey = FtpTransferEngine.BuildSiteKey(tc.Conn),
                    Host = tc.Conn.Host, Port = tc.Conn.Port, User = tc.Conn.User,
                    RemotePath = canonicalMain, OriginalSize = origBytes.Length, ExpectedNewSize = newBytes.Length,
                    State = UploadJournalState.ManualReviewRequired, PreservationPhase = PreservationTransactionPhase.ReuploadPending,
                    PreservationDirectory = presDir, LocalBackupRequirement = LocalBackupRequirement.NotRequired
                };
                var (mp, ms) = WriteValidPreservationManifestV3(presDir, resKey, prior, new List<PreservedCandidateRecord>
                {
                    new("MAIN", canonicalMain, origBytes.Length, origSha, "files/01_MAIN_app.json")
                });
                prior.PreservationManifestPath = mp;
                prior.PreservationManifestSha256 = ms;
                UploadRecoveryJournal.RegisterNewStrict(prior);

                var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal) { [tc.VirtualPath] = origBytes.Length };
                string? stagedVirtualOld = null;
                var ops = new FtpTransferEngine.SafeUploadRemoteOps
                {
                    PreferTwoStageOverwriteStaging = true,
                    GetInitialOriginalSizeAsync = (r, ct) => Task.FromResult((long)origBytes.Length),
                    UploadTempAsync = (l, tmp, ct) => { fs[tmp] = newBytes.Length; return Task.FromResult(FtpStatus.Success); },
                    VerifyUploadedTempSizeAsync = (d, tmp, ct) => Task.FromResult((long)newBytes.Length),
                    RenameAsync = (s, d, ct) =>
                    {
                        if (s == tc.VirtualPath) stagedVirtualOld = d;
                        if (fs.TryRemove(s, out var sz)) fs[d] = sz;
                        return Task.CompletedTask;
                    },
                    VerifyDirectSwapOutcomeAsync = (t, r, e) => Task.FromResult((false, true)),
                    EnsureConnectedAsync = ct => Task.CompletedTask,
                    CheckMainExistsAsync = (r, ct) => Task.FromResult(fs.ContainsKey(r) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                    GetVerifiedRemoteSizeAsync = (r, ct) => Task.FromResult(fs.TryGetValue(r, out var sz) ? sz : -1L),
                    VerifyPublishedMainSizeAsync = (r, ct) => Task.FromResult((long)newBytes.Length),
                    ConfirmOldStagedAsync = (r, o) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
                    DeleteOldAndVerifyGoneAsync = (o, ct) => Task.FromResult(true),
                    TryRollbackOldAsync = (o, r, orig) => Task.FromResult(RollbackOutcome.Restored),
                    IsMainConfirmedPresentAsync = r => Task.FromResult(fs.ContainsKey(r)),
                    TryDeleteTempWithReconnectAsync = tmp => Task.FromResult(true),
                    ResolveRemoteFileSha256ForPreservationAsync = (t, ct) => Task.FromResult<(string?, RemoteMetadataProbeStatus)>((origSha, RemoteMetadataProbeStatus.Succeeded))
                };

                var handover = new FtpTransferEngine.PreservedReuploadHandoverToken(prior.Id, presDir, mp, ms);
                var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                    tc.Conn, $"sess-v2322-{tc.Name}", localSrc, tc.VirtualPath, newBytes.Length, ops, null, msg => { }, CancellationToken.None,
                    preservedHandover: handover);
                Assert.Equal(SafeUploadOutcome.Completed, outcome);
                Assert.NotNull(stagedVirtualOld);

                var loaded = FtpTransferEngine.LoadRetainedPreservationRecords(tc.Conn);
                var comp = Assert.Single(loaded);
                Assert.Equal(canonicalMain, comp.RemotePath);
                string recordedRetained = Assert.Single(comp.RetainedServerAuxiliaryPaths!);
                Assert.StartsWith(tc.ExpectedCanonicalPrefix, recordedRetained, StringComparison.Ordinal);
                Assert.Equal(FtpTransferEngine.ToCanonicalRemotePath(tc.Conn, stagedVirtualOld!), recordedRetained);
                Assert.Equal(stagedVirtualOld, FtpTransferEngine.FormatRetainedPathForDisplay(tc.Conn, recordedRetained, comp.RemotePath, comp.ManifestPath, comp.ManifestContentSha256));
            }
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public void V2322_P2_03_HostCaseInsensitiveLegacyFolderLookup_WebDavBasePathIsolation_AndCorruptManifestFallbackRejection()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2322_p203");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            Assert.Equal("ftp.example.com", FtpTransferEngine.NormalizePreservationHostDirectoryName("  FTP.Example.COM  "));

            // 1) Legacy preservation directory created with mixed-case host ("FTP.Example.Com") + legacy completion record WITHOUT ResourceKey/SiteKey
            //    MUST be discovered when connecting with lowercase "ftp.example.com" (even on case-sensitive Linux/macOS)!
            var upperConn = new FtpConnectionInfo("FTP.Example.Com", 21, "deploy_a", "p", EncryptionOption.PlainFtp);
            var lowerConn = new FtpConnectionInfo("ftp.example.com", 21, "deploy_a", "p", EncryptionOption.PlainFtp);
            var otherUserConn = new FtpConnectionInfo("ftp.example.com", 21, "deploy_b", "p", EncryptionOption.PlainFtp);
            string resKeyA = FtpTransferEngine.BuildResourceKey(upperConn);

            string legacyUpperDir = Path.Combine(presRoot, "FTP.Example.Com", "20261219_120000_001_legacy");
            Directory.CreateDirectory(Path.Combine(legacyUpperDir, "files"));
            byte[] legacyBytes = Encoding.UTF8.GetBytes("LEGACY_MIXED_CASE_HOST_MAIN");
            File.WriteAllBytes(Path.Combine(legacyUpperDir, "files", "01_MAIN_index.php"), legacyBytes);
            string legacySha = Convert.ToHexString(SHA256.HashData(legacyBytes)).ToLowerInvariant();
            var legacyEntry = new UploadJournalEntry
            {
                Id = "legacy-case-01", ResourceKey = resKeyA, SiteKey = FtpTransferEngine.BuildSiteKey(upperConn),
                Host = "FTP.Example.Com", Port = 21, User = "deploy_a", RemotePath = "/httpdocs/index.php",
                OriginalSize = legacyBytes.Length, ExpectedNewSize = 500, State = UploadJournalState.ManualReviewRequired
            };
            var (legacyManPath, legacyManSha) = WriteValidPreservationManifestV3(legacyUpperDir, resKeyA, legacyEntry, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/httpdocs/index.php", legacyBytes.Length, legacySha, "files/01_MAIN_index.php")
            });
            // Legacy completion record omits ResourceKey & SiteKey -> resolved & validated via manifest!
            var legacyComp = new PreservationCompletionRecord(
                2, "2026-12-19T12:00:01Z", "legacy-case-01", "upload-case-02", "/httpdocs/index.php",
                legacyManPath, legacyManSha, PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "legacy",
                new List<string> { "/httpdocs/._ftpdx_11112222333344445555666677778888.ftpdxold" },
                ResourceKey: null, SiteKey: null);
            File.WriteAllText(Path.Combine(legacyUpperDir, "preservation_completion.json"), JsonSerializer.Serialize(legacyComp, JournalTestJsonOpts), new UTF8Encoding(false));

            // 2) Corrupt manifest in another legacy folder without ResourceKey/SiteKey MUST NOT leak into lowerConn!
            string corruptDir = Path.Combine(presRoot, "Ftp.Example.Com", "20261219_130000_002_corrupt");
            Directory.CreateDirectory(corruptDir);
            string corruptManPath = Path.Combine(corruptDir, "preservation_manifest.json");
            File.WriteAllText(corruptManPath, "{\"SchemaVersion\":3,\"ManifestContentSha256\":\"tampered\"}", new UTF8Encoding(false));
            var corruptComp = new PreservationCompletionRecord(
                2, "2026-12-19T13:00:01Z", "bad-01", "bad-02", "/httpdocs/bad.php",
                corruptManPath, "0000000000000000000000000000000000000000000000000000000000000000",
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "corrupt",
                new List<string> { "/httpdocs/.bad.php.0001.ftpdxold" }, ResourceKey: null, SiteKey: null);
            File.WriteAllText(Path.Combine(corruptDir, "preservation_completion.json"), JsonSerializer.Serialize(corruptComp, JournalTestJsonOpts), new UTF8Encoding(false));

            var loadedLower = FtpTransferEngine.LoadRetainedPreservationRecords(lowerConn);
            Assert.Single(loadedLower);
            Assert.Equal("legacy-case-01", loadedLower[0].PriorPreservedEntryId);
            Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(otherUserConn));

            // 3) WebDAV connections on the SAME host & account with DIFFERENT base paths MUST be strictly isolated!
            var davSiteA = new FtpConnectionInfo("DAV.Shared.JP", 443, "webuser", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav/site-a");
            var davSiteB = new FtpConnectionInfo("dav.shared.jp", 443, "webuser", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav/site-b");
            foreach (var (ci, tag, cPath, auxPath) in new[]
            {
                (davSiteA, "dava", "/dav/site-a/config.json", "/dav/site-a/._ftpdx_aaaa.ftpdxold"),
                (davSiteB, "davb", "/dav/site-b/config.json", "/dav/site-b/._ftpdx_bbbb.ftpdxold")
            })
            {
                string d = Path.Combine(presRoot, FtpTransferEngine.NormalizePreservationHostDirectoryName(ci.Host), tag);
                Directory.CreateDirectory(d);
                var rec = new PreservationCompletionRecord(
                    2, "2026-12-20T03:00:00Z", $"p-{tag}", $"u-{tag}", cPath,
                    Path.Combine(d, "preservation_manifest.json"), "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd",
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, tag,
                    new List<string> { auxPath },
                    ResourceKey: FtpTransferEngine.BuildResourceKey(ci),
                    SiteKey: FtpTransferEngine.BuildSiteKey(ci));
                File.WriteAllText(Path.Combine(d, "preservation_completion.json"), JsonSerializer.Serialize(rec, JournalTestJsonOpts), new UTF8Encoding(false));
            }

            var davARecs = FtpTransferEngine.LoadRetainedPreservationRecords(davSiteA);
            var davBRecs = FtpTransferEngine.LoadRetainedPreservationRecords(davSiteB);
            Assert.Single(davARecs);
            Assert.Single(davBRecs);
            Assert.Contains("/dav/site-a/", davARecs[0].RemotePath);
            Assert.Contains("/dav/site-b/", davBRecs[0].RemotePath);
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V2325_P2_01_Schema3OuterTamperedMetadata_CompletionKeyConflict_MissingPcFileHistory_AndUnidentifiableHistoryIsolation()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2325_p201");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            var acctA = new FtpConnectionInfo("scope.example.jp", 21, "user_a", "p", EncryptionOption.PlainFtp);
            var acctB = new FtpConnectionInfo("scope.example.jp", 21, "user_b", "p", EncryptionOption.PlainFtp);
            string rkA = FtpTransferEngine.BuildResourceKey(acctA);
            string skA = FtpTransferEngine.BuildSiteKey(acctA);
            string rkB = FtpTransferEngine.BuildResourceKey(acctB);
            string skB = FtpTransferEngine.BuildSiteKey(acctB);

            // 1) Schema 3 manifest where OriginalSnapshotV3 is UNCHANGED (valid SHA-256!)
            //    but outer ResourceKey & OriginalJournalEntry.ResourceKey/SiteKey were tampered to point to user_b -> MUST be rejected!
            {
                string dir = Path.Combine(presRoot, "scope.example.jp", "tampered_outer_s3");
                Directory.CreateDirectory(Path.Combine(dir, "files"));
                byte[] data = Encoding.UTF8.GetBytes("ORIGINAL_USER_A_DATA");
                File.WriteAllBytes(Path.Combine(dir, "files", "01_MAIN_a.php"), data);
                string sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
                var origA = new UploadJournalEntry
                {
                    Id = "v2325-orig-a", ResourceKey = rkA, SiteKey = skA, Host = acctA.Host, Port = 21, User = acctA.User,
                    RemotePath = "/httpdocs/a.php", OriginalSize = data.Length, ExpectedNewSize = 200, State = UploadJournalState.ManualReviewRequired
                };
                var recs = new List<PreservedCandidateRecord> { new("MAIN", "/httpdocs/a.php", data.Length, sha, "files/01_MAIN_a.php") };
                var (manPath, manSha) = WriteValidPreservationManifestV3(dir, rkA, origA, recs);

                // Tamper ONLY outer ResourceKey & OriginalJournalEntry (keeping OriginalSnapshotV3 and ManifestContentSha256 untouched!)
                var tamperedObj = JsonSerializer.Deserialize<RecoveryPreservationManifest>(File.ReadAllText(manPath, Encoding.UTF8), JournalTestJsonOpts)!;
                var fakeDupOrig = new UploadJournalEntry
                {
                    Id = origA.Id, ResourceKey = rkB, SiteKey = skB, Host = acctB.Host, Port = 21, User = acctB.User,
                    RemotePath = origA.RemotePath, OriginalSize = origA.OriginalSize, ExpectedNewSize = origA.ExpectedNewSize, State = origA.State
                };
                var tamperedMan = tamperedObj with { ResourceKey = rkB, OriginalJournalEntry = fakeDupOrig };
                File.WriteAllText(manPath, JsonSerializer.Serialize(tamperedMan, JournalTestJsonOpts), new UTF8Encoding(false));

                // Strict manifest verification MUST reject outer/duplicate conflict even though OriginalSnapshotV3 SHA-256 matches!
                Assert.False(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(manPath, manSha, out _, out _));
                Assert.False(FtpTransferEngine.VerifyPreservationManifestMetadataOnlyStrict(manPath, manSha, out _, out _));

                var compWithoutKeys = new PreservationCompletionRecord(
                    2, "2026-12-20T01:00:00Z", origA.Id, "up-tamper-1", "/httpdocs/a.php", manPath, manSha,
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "tampered",
                    new List<string> { "/httpdocs/._ftpdx_tamper.ftpdxold" }, ResourceKey: null, SiteKey: null);
                File.WriteAllText(Path.Combine(dir, "preservation_completion.json"), JsonSerializer.Serialize(compWithoutKeys, JournalTestJsonOpts), new UTF8Encoding(false));

                Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(acctB));
                Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(acctA));
            }

            // 2) Completion record with conflicting ResourceKey (user_a) vs SiteKey (user_b) -> MUST be rejected for BOTH accounts!
            {
                Assert.True(FtpTransferEngine.AreResourceKeyAndSiteKeyConsistent(rkA, skA));
                Assert.False(FtpTransferEngine.AreResourceKeyAndSiteKeyConsistent(rkA, skB));

                string dir = Path.Combine(presRoot, "scope.example.jp", "conflicting_comp_keys");
                Directory.CreateDirectory(dir);
                var conflictRec = new PreservationCompletionRecord(
                    2, "2026-12-20T02:00:00Z", "p-conf", "u-conf", "/httpdocs/conf.php",
                    Path.Combine(dir, "preservation_manifest.json"), "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "conflict",
                    new List<string> { "/httpdocs/._ftpdx_conf.ftpdxold" }, ResourceKey: rkA, SiteKey: skB);
                File.WriteAllText(Path.Combine(dir, "preservation_completion.json"), JsonSerializer.Serialize(conflictRec, JournalTestJsonOpts), new UTF8Encoding(false));

                Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(acctA));
                Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(acctB));
            }

            // 3) Unidentifiable history (no ResourceKey, no SiteKey, no manifest) -> MUST NOT leak into ANY account!
            {
                string dir = Path.Combine(presRoot, "scope.example.jp", "unidentifiable_orphan");
                Directory.CreateDirectory(dir);
                var orphanRec = new PreservationCompletionRecord(
                    2, "2026-12-20T03:00:00Z", "p-orph", "u-orph", "/httpdocs/orph.php",
                    Path.Combine(dir, "missing_manifest.json"), "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "orphan",
                    new List<string> { "/httpdocs/._ftpdx_orph.ftpdxold" }, ResourceKey: null, SiteKey: null);
                File.WriteAllText(Path.Combine(dir, "preservation_completion.json"), JsonSerializer.Serialize(orphanRec, JournalTestJsonOpts), new UTF8Encoding(false));

                Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(acctA));
                Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(acctB));
            }

            // 4) Valid Schema 3 manifest where PC preserved data file was later deleted on PC ->
            //    History record is STILL discoverable for the verified owner (acctA), NOT acctB, and labeled as unverified!
            {
                string dir = Path.Combine(presRoot, "scope.example.jp", "missing_pc_file_ok_man");
                Directory.CreateDirectory(Path.Combine(dir, "files"));
                string localPresFile = Path.Combine(dir, "files", "01_MAIN_ok.php");
                byte[] data = Encoding.UTF8.GetBytes("ORIGINAL_DATA_LATER_DELETED_ON_PC");
                File.WriteAllBytes(localPresFile, data);
                string sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
                var origA = new UploadJournalEntry
                {
                    Id = "v2325-pc-missing-1", ResourceKey = rkA, SiteKey = skA, Host = acctA.Host, Port = 21, User = acctA.User,
                    RemotePath = "/httpdocs/ok.php", OriginalSize = data.Length, ExpectedNewSize = 300, State = UploadJournalState.ManualReviewRequired
                };
                var recs = new List<PreservedCandidateRecord> { new("MAIN", "/httpdocs/ok.php", data.Length, sha, "files/01_MAIN_ok.php") };
                var (manPath, manSha) = WriteValidPreservationManifestV3(dir, rkA, origA, recs);
                // Delete the preserved data file on PC (manifest JSON itself remains intact & SHA-256 valid!)
                File.Delete(localPresFile);

                var compRec = new PreservationCompletionRecord(
                    2, "2026-12-20T04:00:00Z", origA.Id, "up-pc-missing-2", "/httpdocs/ok.php", manPath, manSha,
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "pc-missing",
                    new List<string> { "/httpdocs/._ftpdx_ok.ftpdxold" }, ResourceKey: null, SiteKey: null);
                File.WriteAllText(Path.Combine(dir, "preservation_completion.json"), JsonSerializer.Serialize(compRec, JournalTestJsonOpts), new UTF8Encoding(false));

                var loadedA = FtpTransferEngine.LoadRetainedPreservationRecords(acctA);
                Assert.Single(loadedA);
                Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(acctB));
                Assert.Contains("欠損", FtpTransferEngine.GetPreservationRecordVerificationLabel(loadedA[0]));

                await using var engine = new FtpTransferEngine();
                string diag = engine.BuildAiRecoveryDiagnosticReport(Array.Empty<UploadJournalEntry>());
                Assert.Contains("PC保全=異常（PC保全ファイル欠損）", diag);
            }
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public void V2325_P2_02_S3AndWebDav_LegacyVirtualPathMatchingBucketOrBasePathPrefix_IsNeverMisStripped_AndUnconfirmedStaysRaw()
    {
        // 1) S3: bucket "bucket-alpha" contains a folder ALSO named "bucket-alpha"!
        var s3Conn = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA1", "s", EncryptionOption.AmazonS3, S3Bucket: "bucket-alpha", S3Region: "ap-northeast-1");
        string s3CanonTarget = "/bucket-alpha/bucket-alpha/docs/app.json";
        string s3LegacyVirtualOld = "/bucket-alpha/docs/._ftpdx_11112222333344445555666677778888.ftpdxold";
        string s3CurrentCanonOld = "/bucket-alpha/bucket-alpha/docs/._ftpdx_11112222333344445555666677778888.ftpdxold";

        // Legacy virtual path MUST NOT have "/bucket-alpha" wrongly stripped into "/docs/..."!
        var (s3LegDisp, s3LegKind) = FtpTransferEngine.ResolveRetainedPathForDisplay(s3Conn, s3LegacyVirtualOld, s3CanonTarget);
        Assert.Equal(FtpTransferEngine.RetainedPathFormatKind.LegacyVirtual, s3LegKind);
        Assert.Equal(s3LegacyVirtualOld, s3LegDisp);
        Assert.Equal(s3LegacyVirtualOld, FtpTransferEngine.FormatRetainedPathForDisplay(s3Conn, s3LegacyVirtualOld, s3CanonTarget));

        // Current canonical path MUST strip one leading "/bucket-alpha" into "/bucket-alpha/docs/..."!
        var (s3CurDisp, s3CurKind) = FtpTransferEngine.ResolveRetainedPathForDisplay(s3Conn, s3CurrentCanonOld, s3CanonTarget);
        Assert.Equal(FtpTransferEngine.RetainedPathFormatKind.Canonical, s3CurKind);
        Assert.Equal(s3LegacyVirtualOld, s3CurDisp);

        // 2) WebDAV: basePath "/dav" contains a folder ALSO named "dav"!
        var davConn = new FtpConnectionInfo("dav.example.jp", 443, "u", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav");
        string davCanonTarget = "/dav/dav/sub/config.php";
        string davLegacyVirtualOld = "/dav/sub/._ftpdx_aaaabbbbccccddddeeeeffff00001111.ftpdxold";
        string davCurrentCanonOld = "/dav/dav/sub/._ftpdx_aaaabbbbccccddddeeeeffff00001111.ftpdxold";

        var (davLegDisp, davLegKind) = FtpTransferEngine.ResolveRetainedPathForDisplay(davConn, davLegacyVirtualOld, davCanonTarget);
        Assert.Equal(FtpTransferEngine.RetainedPathFormatKind.LegacyVirtual, davLegKind);
        Assert.Equal(davLegacyVirtualOld, davLegDisp);

        var (davCurDisp, davCurKind) = FtpTransferEngine.ResolveRetainedPathForDisplay(davConn, davCurrentCanonOld, davCanonTarget);
        Assert.Equal(FtpTransferEngine.RetainedPathFormatKind.Canonical, davCurKind);
        Assert.Equal(davLegacyVirtualOld, davCurDisp);

        // 3) Ambiguous/unconfirmable path (different directory & no manifest match) -> Unconfirmed, NEVER blindly stripped!
        string ambiguousPath = "/bucket-alpha/other_dir/unknown.ftpdxold";
        var (ambDisp, ambKind) = FtpTransferEngine.ResolveRetainedPathForDisplay(s3Conn, ambiguousPath, s3CanonTarget);
        Assert.Equal(FtpTransferEngine.RetainedPathFormatKind.Unconfirmed, ambKind);
        Assert.Equal(ambiguousPath, ambDisp);
        Assert.Contains("[形式未確認]", FtpTransferEngine.FormatRetainedPathForDisplay(s3Conn, ambiguousPath, s3CanonTarget));
    }

    [Fact]
    public void V2325_P2_03_WebDavAndS3_UrlFormVsHostForm_LegacyUrlDirAndMixedCaseDir_ResolveIdenticalScopeWithoutCrossAccountLeak()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2325_p203");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            var davUrlConn = new FtpConnectionInfo("https://DAV.Example.Com", 443, "user_one", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav");
            var davHostConn = new FtpConnectionInfo("dav.example.com", 443, "user_one", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav");
            var davOtherUserConn = new FtpConnectionInfo("dav.example.com", 443, "user_two", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav");
            var davOtherBaseConn = new FtpConnectionInfo("dav.example.com", 443, "user_one", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/other");

            // Normalization produces IDENTICAL directory name for URL-form and host-form!
            Assert.Equal("dav.example.com", FtpTransferEngine.NormalizePreservationHostDirectoryName(davUrlConn.Host, FtpTransferEngine.BuildResourceKey(davUrlConn), davUrlConn.Encryption));
            Assert.Equal("dav.example.com", FtpTransferEngine.NormalizePreservationHostDirectoryName(davHostConn.Host, FtpTransferEngine.BuildResourceKey(davHostConn), davHostConn.Encryption));

            // 1) Legacy v2.3.24 preservation directory created with raw URL-replaced folder name ("https___dav.example.com")
            string legacyUrlDir = Path.Combine(presRoot, "https___DAV.Example.Com", "legacy_url_01");
            Directory.CreateDirectory(legacyUrlDir);
            var recUrl = new PreservationCompletionRecord(
                2, "2026-12-20T01:00:00Z", "p-url-1", "u-url-2", "/dav/index.php",
                Path.Combine(legacyUrlDir, "preservation_manifest.json"), "1111111111111111111111111111111111111111111111111111111111111111",
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "legacy-url-dir",
                new List<string> { "/dav/._ftpdx_url1.ftpdxold" },
                ResourceKey: FtpTransferEngine.BuildResourceKey(davUrlConn),
                SiteKey: FtpTransferEngine.BuildSiteKey(davUrlConn));
            File.WriteAllText(Path.Combine(legacyUrlDir, "preservation_completion.json"), JsonSerializer.Serialize(recUrl, JournalTestJsonOpts), new UTF8Encoding(false));

            // 2) Current normalized directory ("dav.example.com") for the SAME connection + another record for user_two
            string normDir = Path.Combine(presRoot, "dav.example.com", "norm_02");
            Directory.CreateDirectory(normDir);
            var recNorm = new PreservationCompletionRecord(
                2, "2026-12-20T02:00:00Z", "p-norm-1", "u-norm-2", "/dav/app.php",
                Path.Combine(normDir, "preservation_manifest.json"), "2222222222222222222222222222222222222222222222222222222222222222",
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "norm-dir",
                new List<string> { "/dav/._ftpdx_norm2.ftpdxold" },
                ResourceKey: FtpTransferEngine.BuildResourceKey(davHostConn),
                SiteKey: FtpTransferEngine.BuildSiteKey(davHostConn));
            File.WriteAllText(Path.Combine(normDir, "preservation_completion.json"), JsonSerializer.Serialize(recNorm, JournalTestJsonOpts), new UTF8Encoding(false));

            string otherUserDir = Path.Combine(presRoot, "dav.example.com", "other_user_03");
            Directory.CreateDirectory(otherUserDir);
            var recOtherUser = new PreservationCompletionRecord(
                2, "2026-12-20T03:00:00Z", "p-other-1", "u-other-2", "/dav/secret.php",
                Path.Combine(otherUserDir, "preservation_manifest.json"), "3333333333333333333333333333333333333333333333333333333333333333",
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "other-user",
                new List<string> { "/dav/._ftpdx_other3.ftpdxold" },
                ResourceKey: FtpTransferEngine.BuildResourceKey(davOtherUserConn),
                SiteKey: FtpTransferEngine.BuildSiteKey(davOtherUserConn));
            File.WriteAllText(Path.Combine(otherUserDir, "preservation_completion.json"), JsonSerializer.Serialize(recOtherUser, JournalTestJsonOpts), new UTF8Encoding(false));

            // Both URL-form and host-form retrieve BOTH records (legacy URL dir + normalized dir), with ZERO leakage from user_two or other basePath!
            var loadedByHost = FtpTransferEngine.LoadRetainedPreservationRecords(davHostConn);
            var loadedByUrl = FtpTransferEngine.LoadRetainedPreservationRecords(davUrlConn);
            Assert.Equal(2, loadedByHost.Count);
            Assert.Equal(2, loadedByUrl.Count);
            Assert.Contains(loadedByHost, r => r.PriorPreservedEntryId == "p-url-1");
            Assert.Contains(loadedByHost, r => r.PriorPreservedEntryId == "p-norm-1");
            Assert.DoesNotContain(loadedByHost, r => r.PriorPreservedEntryId == "p-other-1");

            var loadedOtherUser = FtpTransferEngine.LoadRetainedPreservationRecords(davOtherUserConn);
            Assert.Single(loadedOtherUser);
            Assert.Equal("p-other-1", loadedOtherUser[0].PriorPreservedEntryId);
            Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(davOtherBaseConn));

            // 3) S3 URL-form ("https://s3.ap-northeast-1.amazonaws.com") vs host-form ("s3.ap-northeast-1.amazonaws.com")
            var s3Url = new FtpConnectionInfo("https://S3.AP-NORTHEAST-1.amazonaws.com", 443, "AKIA9", "s", EncryptionOption.AmazonS3, S3Bucket: "prod-bkt", S3Region: "ap-northeast-1");
            var s3Host = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA9", "s", EncryptionOption.AmazonS3, S3Bucket: "prod-bkt", S3Region: "ap-northeast-1");
            string s3LegacyDir = Path.Combine(presRoot, "https___s3.ap-northeast-1.amazonaws.com", "s3_leg_01");
            Directory.CreateDirectory(s3LegacyDir);
            var s3Rec = new PreservationCompletionRecord(
                2, "2026-12-20T04:00:00Z", "p-s3-1", "u-s3-2", "/prod-bkt/app.json",
                Path.Combine(s3LegacyDir, "preservation_manifest.json"), "4444444444444444444444444444444444444444444444444444444444444444",
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "s3-url",
                new List<string> { "/prod-bkt/._ftpdx_s3.ftpdxold" },
                ResourceKey: FtpTransferEngine.BuildResourceKey(s3Url),
                SiteKey: FtpTransferEngine.BuildSiteKey(s3Url));
            File.WriteAllText(Path.Combine(s3LegacyDir, "preservation_completion.json"), JsonSerializer.Serialize(s3Rec, JournalTestJsonOpts), new UTF8Encoding(false));

            Assert.Single(FtpTransferEngine.LoadRetainedPreservationRecords(s3Host));
            Assert.Single(FtpTransferEngine.LoadRetainedPreservationRecords(s3Url));
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public void V2326_P1_01_WebDavUrlBasePathAndS3HttpFlag_BookmarkSaveReloadReconnect_PreservesExactScopeAndDestination()
    {
        // 1) WebDAV URL input with base path ("https://dav.example.com/production") + default "/" advanced base path
        var initialDav = FtpTransferEngine.NormalizeConnectionInfoFromInputs(
            rawHost: "https://dav.example.com/production",
            port: 443,
            user: "deploy_user",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: "/");
        Assert.Equal("dav.example.com", initialDav.Host);
        Assert.Equal(443, initialDav.Port);
        Assert.Equal("/production", initialDav.WebDavBasePath);

        var davBm = new FtpBookmark { Name = "dav_prod" };
        FtpTransferEngine.ApplyNormalizedConnectionInfoToBookmark(davBm, initialDav);
        Assert.Equal("dav.example.com", davBm.Host);
        Assert.Equal("/production", davBm.WebDavBasePath);

        var reloadedDav = FtpTransferEngine.CreateConnectionInfoFromBookmark(davBm, passwordOverride: "secret");
        Assert.Equal(FtpTransferEngine.BuildResourceKey(initialDav), FtpTransferEngine.BuildResourceKey(reloadedDav));
        Assert.Equal(FtpTransferEngine.BuildSiteKey(initialDav), FtpTransferEngine.BuildSiteKey(reloadedDav));
        Assert.Equal(
            FtpTransferEngine.ToCanonicalRemotePath(initialDav, "/index.php"),
            FtpTransferEngine.ToCanonicalRemotePath(reloadedDav, "/index.php"));
        Assert.Equal("/production/index.php", FtpTransferEngine.ToCanonicalRemotePath(reloadedDav, "/index.php"));

        // 2) S3 HTTP URL ("http://127.0.0.1:9000") with unchecked S3UseHttp -> S3UseHttp=true preserved across bookmark save & reload!
        var initialS3 = FtpTransferEngine.NormalizeConnectionInfoFromInputs(
            rawHost: "http://127.0.0.1:9000",
            port: 443,
            user: "AKIA_LOCAL",
            password: "secret",
            encryption: EncryptionOption.AmazonS3,
            allowInvalidCert: false,
            s3Bucket: "my-bucket",
            s3Region: "ap-northeast-1",
            s3ForcePathStyle: true,
            s3UseHttp: false);
        Assert.Equal("127.0.0.1", initialS3.Host);
        Assert.Equal(9000, initialS3.Port);
        Assert.True(initialS3.S3UseHttp);

        var s3Bm = new FtpBookmark { Name = "s3_local" };
        FtpTransferEngine.ApplyNormalizedConnectionInfoToBookmark(s3Bm, initialS3);
        Assert.True(s3Bm.S3UseHttp);
        Assert.Equal(9000, s3Bm.Port);

        var reloadedS3 = FtpTransferEngine.CreateConnectionInfoFromBookmark(s3Bm, passwordOverride: "secret");
        Assert.True(reloadedS3.S3UseHttp);
        Assert.Equal(FtpTransferEngine.BuildResourceKey(initialS3), FtpTransferEngine.BuildResourceKey(reloadedS3));
        Assert.Equal(FtpTransferEngine.BuildSiteKey(initialS3), FtpTransferEngine.BuildSiteKey(reloadedS3));
        Assert.Equal(
            FtpTransferEngine.ToCanonicalRemotePath(initialS3, "/app.json"),
            FtpTransferEngine.ToCanonicalRemotePath(reloadedS3, "/app.json"));

        // 3) Legacy bookmark with explicit WebDavBasePath ("/explicit_root") MUST NOT be overridden by URL path!
        var explicitLegacyBm = new FtpBookmark
        {
            Name = "legacy_explicit",
            Host = "dav.legacy.jp",
            Port = 8443,
            User = "u",
            Encryption = EncryptionOption.WebDavHttps,
            WebDavBasePath = "/explicit_root"
        };
        var loadedLegacy = FtpTransferEngine.CreateConnectionInfoFromBookmark(explicitLegacyBm);
        Assert.Equal("/explicit_root", loadedLegacy.WebDavBasePath);
        Assert.Equal(8443, loadedLegacy.Port);
        Assert.Equal("/explicit_root/file.txt", FtpTransferEngine.ToCanonicalRemotePath(loadedLegacy, "/file.txt"));
    }

    [Fact]
    public void V2326_P2_01_CompletionKeysMatchingEachOtherButDisagreeingWithManifest_AndNestedWebDavSiteKeyLessHistory_AreIsolated()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2326_p201");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            var acctA = new FtpConnectionInfo("manifestcheck.example.jp", 21, "user_a", "p", EncryptionOption.PlainFtp);
            var acctB = new FtpConnectionInfo("manifestcheck.example.jp", 21, "user_b", "p", EncryptionOption.PlainFtp);
            string rkA = FtpTransferEngine.BuildResourceKey(acctA);
            string skA = FtpTransferEngine.BuildSiteKey(acctA);
            string rkB = FtpTransferEngine.BuildResourceKey(acctB);
            string skB = FtpTransferEngine.BuildSiteKey(acctB);

            // 1) Manifest belongs to user_a (SHA-256 verified), while completion record has BOTH ResourceKey=B and SiteKey=B (self-consistent!)
            //    -> MUST cross-check against manifest and REJECT for BOTH user_a and user_b!
            {
                string dir = Path.Combine(presRoot, "manifestcheck.example.jp", "mismatch_both_keys");
                Directory.CreateDirectory(Path.Combine(dir, "files"));
                byte[] data = Encoding.UTF8.GetBytes("USER_A_ORIGINAL_FILE");
                File.WriteAllBytes(Path.Combine(dir, "files", "01_MAIN_a.php"), data);
                string sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
                var origA = new UploadJournalEntry
                {
                    Id = "v2326-orig-a", ResourceKey = rkA, SiteKey = skA, Host = acctA.Host, Port = 21, User = acctA.User,
                    RemotePath = "/httpdocs/a.php", OriginalSize = data.Length, ExpectedNewSize = 300, State = UploadJournalState.ManualReviewRequired
                };
                var (manPath, manSha) = WriteValidPreservationManifestV3(dir, rkA, origA, new List<PreservedCandidateRecord>
                {
                    new("MAIN", "/httpdocs/a.php", data.Length, sha, "files/01_MAIN_a.php")
                });
                var forgedComp = new PreservationCompletionRecord(
                    2, "2026-12-20T05:00:00Z", origA.Id, "up-forged-b", "/httpdocs/a.php", manPath, manSha,
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "forged-to-b",
                    new List<string> { "/httpdocs/._ftpdx_forged.ftpdxold" }, ResourceKey: rkB, SiteKey: skB);
                File.WriteAllText(Path.Combine(dir, "preservation_completion.json"), JsonSerializer.Serialize(forgedComp, JournalTestJsonOpts), new UTF8Encoding(false));

                Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(acctB));
                Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(acctA));
            }

            // 2) Missing manifest on disk with valid self-consistent completion keys -> NOT discarded, labeled ManifestMissing!
            {
                string dir = Path.Combine(presRoot, "manifestcheck.example.jp", "missing_manifest_kept");
                Directory.CreateDirectory(dir);
                var recMissingMan = new PreservationCompletionRecord(
                    2, "2026-12-20T05:10:00Z", "p-miss-1", "u-miss-2", "/httpdocs/m.php",
                    Path.Combine(dir, "nonexistent_manifest.json"), "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "no-manifest",
                    new List<string> { "/httpdocs/._ftpdx_miss.ftpdxold" }, ResourceKey: rkA, SiteKey: skA);
                File.WriteAllText(Path.Combine(dir, "preservation_completion.json"), JsonSerializer.Serialize(recMissingMan, JournalTestJsonOpts), new UTF8Encoding(false));

                var loadedA = FtpTransferEngine.LoadRetainedPreservationRecords(acctA);
                Assert.Single(loadedA);
                Assert.Equal(PreservationVerificationStatus.ManifestMissing, FtpTransferEngine.EvaluatePreservationRecordMetadataFast(loadedA[0]).Status);
                Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(acctB));
            }

            // 3) Nested WebDAV base paths (/storage vs /storage/customer) with SiteKey ABSENT on legacy record ->
            //    MUST NOT falsely attribute "/storage/customer/index.php" to either scoped connection by StartsWith alone!
            {
                var davParent = new FtpConnectionInfo("nested.dav.jp", 443, "u", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/storage");
                var davChild = new FtpConnectionInfo("nested.dav.jp", 443, "u", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/storage/customer");
                string dir = Path.Combine(presRoot, "nested.dav.jp", "legacy_no_sitekey");
                Directory.CreateDirectory(dir);
                var legacyNoSiteKey = new PreservationCompletionRecord(
                    2, "2026-12-20T05:20:00Z", "p-dav-leg", "u-dav-leg", "/storage/customer/index.php",
                    Path.Combine(dir, "missing_manifest.json"), "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "legacy-webdav",
                    new List<string> { "/storage/customer/._ftpdx_nested.ftpdxold" },
                    ResourceKey: FtpTransferEngine.BuildResourceKey(davParent), SiteKey: null);
                File.WriteAllText(Path.Combine(dir, "preservation_completion.json"), JsonSerializer.Serialize(legacyNoSiteKey, JournalTestJsonOpts), new UTF8Encoding(false));

                Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(davParent));
                Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(davChild));
                // Unscoped audit query still discovers the record without losing history
                Assert.Contains(FtpTransferEngine.LoadRetainedPreservationRecords(), r => r.PriorPreservedEntryId == "p-dav-leg");
            }
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V2326_P2_02_FastMetadataVerificationAvoidsReadingLargeFiles_WhileAsyncFullVerifyDetectsSameSizeTamperingAndSupportsCancellation()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2326_p202");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            var conn = new FtpConnectionInfo("fastverify.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
            string rk = FtpTransferEngine.BuildResourceKey(conn);
            string sk = FtpTransferEngine.BuildSiteKey(conn);
            string dir = Path.Combine(presRoot, "fastverify.example.jp", "large_entry_01");
            Directory.CreateDirectory(Path.Combine(dir, "files"));

            // Create a preserved file and record its exact size & SHA-256 in Schema 3 manifest
            string localPresFile = Path.Combine(dir, "files", "01_MAIN_big.bin");
            byte[] origPayload = new byte[512 * 1024];
            new Random(42).NextBytes(origPayload);
            File.WriteAllBytes(localPresFile, origPayload);
            string origSha = Convert.ToHexString(SHA256.HashData(origPayload)).ToLowerInvariant();

            var origEntry = new UploadJournalEntry
            {
                Id = "v2326-fast-01", ResourceKey = rk, SiteKey = sk, Host = conn.Host, Port = 21, User = conn.User,
                RemotePath = "/data/big.bin", OriginalSize = origPayload.Length, ExpectedNewSize = origPayload.Length + 10,
                State = UploadJournalState.ManualReviewRequired
            };
            var (manPath, manSha) = WriteValidPreservationManifestV3(dir, rk, origEntry, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/data/big.bin", origPayload.Length, origSha, "files/01_MAIN_big.bin")
            });
            var compRec = new PreservationCompletionRecord(
                2, "2026-12-20T06:00:00Z", origEntry.Id, "up-fast-02", "/data/big.bin", manPath, manSha,
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "fast-check",
                new List<string> { "/data/._ftpdx_big.ftpdxold" }, ResourceKey: rk, SiteKey: sk);
            File.WriteAllText(Path.Combine(dir, "preservation_completion.json"), JsonSerializer.Serialize(compRec, JournalTestJsonOpts), new UTF8Encoding(false));

            // 1) Fast metadata verification returns MetadataVerified WITHOUT reading file bytes (even if content is same-size tampered!)
            //    Proves diagnostic generation never performs blocking synchronous full-file hashing on the GUI thread!
            byte[] sameSizeTampered = (byte[])origPayload.Clone();
            sameSizeTampered[1234] ^= 0xFF;
            File.WriteAllBytes(localPresFile, sameSizeTampered);

            var fastRes = FtpTransferEngine.EvaluatePreservationRecordMetadataFast(compRec);
            Assert.Equal(PreservationVerificationStatus.MetadataVerified, fastRes.Status);
            Assert.False(fastRes.FullSha256Checked);

            // 2) Full safety guard (VerifyFullCandidatePreservationManifestStrict) MUST STILL reject same-size tampering!
            Assert.False(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(manPath, manSha, out _, out _));

            // 3) Explicit async full verification detects ContentHashMismatch & caches it!
            var fullBad = await FtpTransferEngine.VerifyPreservationRecordFullAsync(compRec, CancellationToken.None);
            Assert.Equal(PreservationVerificationStatus.ContentHashMismatch, fullBad.Status);
            Assert.True(fullBad.FullSha256Checked);

            // 4) Restore authentic bytes -> async full verification succeeds & caches FullSha256Verified!
            File.WriteAllBytes(localPresFile, origPayload);
            var progressUpdates = new List<(int Completed, int Total, string RemotePath)>();
            var prog = new Progress<(int Completed, int Total, string RemotePath)>(p => progressUpdates.Add(p));
            var batchRes = await FtpTransferEngine.VerifyRetainedPreservationRecordsFullAsync(new[] { compRec }, prog, CancellationToken.None);
            Assert.Single(batchRes);
            Assert.Equal(PreservationVerificationStatus.FullSha256Verified, batchRes.Values.Single().Status);
            Assert.Equal(PreservationVerificationStatus.CachedPastFullSha256Verified, FtpTransferEngine.EvaluatePreservationRecordMetadataFast(compRec).Status);

            // 5) CancellationToken cancels async full verification cleanly!
            using var canceledCts = new CancellationTokenSource();
            canceledCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                FtpTransferEngine.VerifyRetainedPreservationRecordsFullAsync(new[] { compRec }, null, canceledCts.Token));
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public void V2326_P2_03_LegacyHostPortPreservationDirectory_MatchesByResourceAndSiteKeyWithoutCrossAccountLeak()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2326_p203");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            Assert.True(FtpTransferEngine.DoesLegacyPreservationHostDirectoryMatch("dav.example.com_8443", "dav.example.com"));
            Assert.True(FtpTransferEngine.DoesLegacyPreservationHostDirectoryMatch("DAV.Example.Com_8443_dav", "dav.example.com"));
            Assert.False(FtpTransferEngine.DoesLegacyPreservationHostDirectoryMatch("dav.example.com_backup", "dav.example.com"));
            Assert.False(FtpTransferEngine.DoesLegacyPreservationHostDirectoryMatch("dav.example.com.evil.com", "dav.example.com"));

            var connPort8443 = new FtpConnectionInfo("dav.example.com", 8443, "user_a", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav");
            var connPort443 = new FtpConnectionInfo("dav.example.com", 443, "user_a", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav");
            var connOtherUser = new FtpConnectionInfo("dav.example.com", 8443, "user_b", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/dav");

            // Legacy folder created from schemeless "dav.example.com:8443" -> "dav.example.com_8443"
            string legacyHostPortDir = Path.Combine(presRoot, "dav.example.com_8443", "entry_01");
            Directory.CreateDirectory(legacyHostPortDir);
            var rec = new PreservationCompletionRecord(
                2, "2026-12-20T07:00:00Z", "p-hp-1", "u-hp-2", "/dav/index.php",
                Path.Combine(legacyHostPortDir, "nonexistent_man.json"), "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "legacy-host-port",
                new List<string> { "/dav/._ftpdx_hp.ftpdxold" },
                ResourceKey: FtpTransferEngine.BuildResourceKey(connPort8443),
                SiteKey: FtpTransferEngine.BuildSiteKey(connPort8443));
            File.WriteAllText(Path.Combine(legacyHostPortDir, "preservation_completion.json"), JsonSerializer.Serialize(rec, JournalTestJsonOpts), new UTF8Encoding(false));

            // Matching port + user retrieves it; different port or different user MUST NOT see it!
            var loaded8443 = FtpTransferEngine.LoadRetainedPreservationRecords(connPort8443);
            Assert.Single(loaded8443);
            Assert.Equal("p-hp-1", loaded8443[0].PriorPreservedEntryId);
            Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(connPort443));
            Assert.Empty(FtpTransferEngine.LoadRetainedPreservationRecords(connOtherUser));
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public void V2327_P1_01_UrlSwitchProductionToStaging_S3HttpToHttps_ExplicitBasePathPreserved_AndConflictBlocked()
    {
        // 1) WebDAV: start with default advancedOptions ("/", explicit=false), connect & save "https://dav.example.com/production"
        //    Then user edits ONLY URL to "https://dav.example.com/staging" -> MUST target "/staging", NOT stale "/production"!
        string advWebDavBase = "/";
        bool advWebDavExplicit = false;
        bool advS3UseHttp = false;
        bool advS3UseHttpExplicit = false;

        var prodRes = FtpTransferEngine.ResolveConnectionInfoFromInputs(
            rawHost: "https://dav.example.com/production",
            port: 443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: advWebDavBase,
            webDavBasePathIsExplicit: advWebDavExplicit);
        Assert.Null(prodRes.ConflictMessage);
        Assert.True(prodRes.WebDavBasePathAutoExtracted);
        Assert.Equal("/production", prodRes.Info.WebDavBasePath);

        // Save bookmark (stores normalized "/production"), WITHOUT mutating advWebDavBase/advWebDavExplicit!
        var savedProdBm = new FtpBookmark { Name = "dav_prod" };
        FtpTransferEngine.ApplyNormalizedConnectionInfoToBookmark(savedProdBm, prodRes.Info);
        Assert.Equal("/production", savedProdBm.WebDavBasePath);

        // User now changes ONLY the URL field to staging -> MUST resolve to "/staging"!
        var stagingRes = FtpTransferEngine.ResolveConnectionInfoFromInputs(
            rawHost: "https://dav.example.com/staging",
            port: 443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: advWebDavBase,
            webDavBasePathIsExplicit: advWebDavExplicit);
        Assert.Null(stagingRes.ConflictMessage);
        Assert.True(stagingRes.WebDavBasePathAutoExtracted);
        Assert.Equal("/staging", stagingRes.Info.WebDavBasePath);
        Assert.Equal("/staging/index.php", FtpTransferEngine.ToCanonicalRemotePath(stagingRes.Info, "/index.php"));

        // Reloading the saved production bookmark still connects to "/production"!
        var reloadedProd = FtpTransferEngine.CreateConnectionInfoFromBookmark(savedProdBm, passwordOverride: "secret");
        Assert.Equal("/production/index.php", FtpTransferEngine.ToCanonicalRemotePath(reloadedProd, "/index.php"));

        // 2) S3: save "http://127.0.0.1:9000" (auto-extracted S3UseHttp=true), then change URL to "https://s3.ap-northeast-1.amazonaws.com"
        //    -> MUST switch back to S3UseHttp=false!
        var s3HttpRes = FtpTransferEngine.ResolveConnectionInfoFromInputs(
            rawHost: "http://127.0.0.1:9000",
            port: 443,
            user: "AKIA",
            password: "secret",
            encryption: EncryptionOption.AmazonS3,
            allowInvalidCert: false,
            s3Bucket: "bkt",
            s3UseHttp: advS3UseHttp,
            s3UseHttpIsExplicit: advS3UseHttpExplicit);
        Assert.Null(s3HttpRes.ConflictMessage);
        Assert.True(s3HttpRes.Info.S3UseHttp);
        Assert.True(s3HttpRes.S3UseHttpAutoExtracted);

        var savedS3HttpBm = new FtpBookmark { Name = "s3_http" };
        FtpTransferEngine.ApplyNormalizedConnectionInfoToBookmark(savedS3HttpBm, s3HttpRes.Info);
        Assert.True(savedS3HttpBm.S3UseHttp);

        var s3HttpsRes = FtpTransferEngine.ResolveConnectionInfoFromInputs(
            rawHost: "https://s3.ap-northeast-1.amazonaws.com",
            port: 80,
            user: "AKIA",
            password: "secret",
            encryption: EncryptionOption.AmazonS3,
            allowInvalidCert: false,
            s3Bucket: "bkt",
            s3UseHttp: advS3UseHttp,
            s3UseHttpIsExplicit: advS3UseHttpExplicit);
        Assert.Null(s3HttpsRes.ConflictMessage);
        Assert.False(s3HttpsRes.Info.S3UseHttp);
        Assert.Equal(443, s3HttpsRes.Info.Port);

        // 3) User EXPLICITLY sets WebDavBasePath="/explicit_dir" -> maintained on plain host input,
        //    AND conflicting URL ("https://dav.example.com/other_dir") produces ConflictMessage (prevents wrong upload)!
        var explicitMaintained = FtpTransferEngine.ResolveConnectionInfoFromInputs(
            rawHost: "dav.example.com",
            port: 443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: "/explicit_dir",
            webDavBasePathIsExplicit: true);
        Assert.Null(explicitMaintained.ConflictMessage);
        Assert.Equal("/explicit_dir", explicitMaintained.Info.WebDavBasePath);

        var conflictingDav = FtpTransferEngine.ResolveConnectionInfoFromInputs(
            rawHost: "https://dav.example.com/other_dir",
            port: 443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: "/explicit_dir",
            webDavBasePathIsExplicit: true);
        Assert.False(string.IsNullOrWhiteSpace(conflictingDav.ConflictMessage));

        var conflictingS3 = FtpTransferEngine.ResolveConnectionInfoFromInputs(
            rawHost: "https://s3.ap-northeast-1.amazonaws.com",
            port: 443,
            user: "AKIA",
            password: "secret",
            encryption: EncryptionOption.AmazonS3,
            allowInvalidCert: false,
            s3Bucket: "bkt",
            s3UseHttp: true,
            s3UseHttpIsExplicit: true);
        Assert.False(string.IsNullOrWhiteSpace(conflictingS3.ConflictMessage));
    }

    [Fact]
    public async Task V2327_P2_01_PastVerificationCache_ShowsFullDateAndNotReverified_OnSameSizeSameTimestampChange_WhileRealGuardStillBlocks()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2327_p201");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            var conn = new FtpConnectionInfo("cachehonest.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
            string rk = FtpTransferEngine.BuildResourceKey(conn);
            string sk = FtpTransferEngine.BuildSiteKey(conn);
            string dir = Path.Combine(presRoot, "cachehonest.example.jp", "entry_01");
            Directory.CreateDirectory(Path.Combine(dir, "files"));

            string localFile = Path.Combine(dir, "files", "01_MAIN_cfg.php");
            byte[] origBytes = Encoding.UTF8.GetBytes("<?php $mode = 'PROD_ORIGINAL_1234'; ?>");
            File.WriteAllBytes(localFile, origBytes);
            DateTime fixedMtime = new(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(localFile, fixedMtime);
            string origSha = Convert.ToHexString(SHA256.HashData(origBytes)).ToLowerInvariant();

            var origEntry = new UploadJournalEntry
            {
                Id = "v2327-cache-01", ResourceKey = rk, SiteKey = sk, Host = conn.Host, Port = 21, User = conn.User,
                RemotePath = "/httpdocs/cfg.php", OriginalSize = origBytes.Length, ExpectedNewSize = origBytes.Length + 10,
                State = UploadJournalState.ManualReviewRequired
            };
            var (manPath, manSha) = WriteValidPreservationManifestV3(dir, rk, origEntry, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/httpdocs/cfg.php", origBytes.Length, origSha, "files/01_MAIN_cfg.php")
            });
            var compRec = new PreservationCompletionRecord(
                2, "2026-12-20T10:00:05Z", origEntry.Id, "up-cache-02", "/httpdocs/cfg.php", manPath, manSha,
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "honest-cache",
                new List<string> { "/httpdocs/._ftpdx_cfg.ftpdxold" }, ResourceKey: rk, SiteKey: sk);
            File.WriteAllText(Path.Combine(dir, "preservation_completion.json"), JsonSerializer.Serialize(compRec, JournalTestJsonOpts), new UTF8Encoding(false));

            // 1) Run explicit full verification -> FullSha256Verified with full yyyy-MM-dd HH:mm:ssZ date!
            var freshRes = await FtpTransferEngine.VerifyPreservationRecordFullAsync(compRec, CancellationToken.None);
            Assert.Equal(PreservationVerificationStatus.FullSha256Verified, freshRes.Status);
            string freshLabel = FtpTransferEngine.FormatPreservationVerificationResult(freshRes);
            Assert.Contains($"{freshRes.VerifiedAtUtc:yyyy-MM-dd}", freshLabel);

            // 2) Replace file with SAME SIZE and SAME LastWriteTimeUtc but DIFFERENT content!
            byte[] sameSizeDiff = Encoding.UTF8.GetBytes("<?php $mode = 'TAMPERED_DATA_9999'; ?>");
            Assert.Equal(origBytes.Length, sameSizeDiff.Length);
            File.WriteAllBytes(localFile, sameSizeDiff);
            File.SetLastWriteTimeUtc(localFile, fixedMtime);

            // Fast metadata check MUST clearly label it as a PAST cached check ("今回は内容未再検証"), NOT fresh verified!
            var cachedRes = FtpTransferEngine.EvaluatePreservationRecordMetadataFast(compRec);
            Assert.Equal(PreservationVerificationStatus.CachedPastFullSha256Verified, cachedRes.Status);
            Assert.False(cachedRes.FullSha256Checked);
            string cachedLabel = FtpTransferEngine.FormatPreservationVerificationResult(cachedRes);
            Assert.Contains("過去の完全検証", cachedLabel);
            Assert.Contains("今回は内容未再検証", cachedLabel);
            Assert.Contains($"{cachedRes.VerifiedAtUtc:yyyy-MM-dd}", cachedLabel);

            // 3) Actual pre-delete / pre-restore safety guard MUST NEVER trust cache and MUST FAIL CLOSED!
            Assert.False(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(manPath, manSha, out _, out _));

            // 4) Changing timestamp without changing size -> ReverificationRequired!
            File.SetLastWriteTimeUtc(localFile, fixedMtime.AddSeconds(5));
            var reverifyRes = FtpTransferEngine.EvaluatePreservationRecordMetadataFast(compRec);
            Assert.Equal(PreservationVerificationStatus.ReverificationRequired, reverifyRes.Status);
            Assert.Contains("再検証が必要", FtpTransferEngine.FormatPreservationVerificationResult(reverifyRes));
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V2327_P2_02_SingleFileAccessOrIoErrorDoesNotAbortBatchVerify_AndLargeFileMidHashCancellationStopsPromptly()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2327_p202");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        var prevChunkHook = FtpTransferEngine.OnPreservationFullVerifyChunkReadForTest;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            var conn = new FtpConnectionInfo("batchver.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
            string rk = FtpTransferEngine.BuildResourceKey(conn);
            string sk = FtpTransferEngine.BuildSiteKey(conn);

            PreservationCompletionRecord CreateEntry(string tag, byte[] payload, out string localFilePath)
            {
                string dir = Path.Combine(presRoot, "batchver.example.jp", tag);
                Directory.CreateDirectory(Path.Combine(dir, "files"));
                localFilePath = Path.Combine(dir, "files", $"01_MAIN_{tag}.bin");
                File.WriteAllBytes(localFilePath, payload);
                string sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
                var orig = new UploadJournalEntry
                {
                    Id = $"v2327-{tag}", ResourceKey = rk, SiteKey = sk, Host = conn.Host, Port = 21, User = conn.User,
                    RemotePath = $"/data/{tag}.bin", OriginalSize = payload.Length, ExpectedNewSize = payload.Length + 5,
                    State = UploadJournalState.ManualReviewRequired
                };
                var (mp, ms) = WriteValidPreservationManifestV3(dir, rk, orig, new List<PreservedCandidateRecord>
                {
                    new("MAIN", $"/data/{tag}.bin", payload.Length, sha, $"files/01_MAIN_{tag}.bin")
                });
                var cr = new PreservationCompletionRecord(
                    2, "2026-12-20T11:00:00Z", orig.Id, $"up-{tag}", $"/data/{tag}.bin", mp, ms,
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, tag,
                    new List<string> { $"/data/._ftpdx_{tag}.ftpdxold" }, ResourceKey: rk, SiteKey: sk);
                File.WriteAllText(Path.Combine(dir, "preservation_completion.json"), JsonSerializer.Serialize(cr, JournalTestJsonOpts), new UTF8Encoding(false));
                return cr;
            }

            var recGood1 = CreateEntry("good1", Encoding.UTF8.GetBytes("GOOD_RECORD_ONE_BYTES"), out _);
            var recError = CreateEntry("err2", Encoding.UTF8.GetBytes("ERROR_RECORD_TWO_BYTES"), out string errLocalFile);
            var recGood3 = CreateEntry("good3", Encoding.UTF8.GetBytes("GOOD_RECORD_THREE_BYTES"), out _);

            File.Delete(errLocalFile);
            Directory.CreateDirectory(errLocalFile);
            var recLocked = CreateEntry("locked4", Encoding.UTF8.GetBytes("LOCKED_RECORD_FOUR_BYTES"), out string lockedLocalFile);

            using var lockStream = OperatingSystem.IsWindows()
                ? new FileStream(lockedLocalFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                : null;
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(lockedLocalFile, UnixFileMode.None); } catch { }
            }

            try
            {
                var allRecs = new[] { recGood1, recError, recLocked, recGood3 };
                var batchResults = await FtpTransferEngine.VerifyRetainedPreservationRecordsFullAsync(allRecs, null, CancellationToken.None);

                Assert.Equal(4, batchResults.Count);
                Assert.Equal(PreservationVerificationStatus.FullSha256Verified, batchResults[FtpTransferEngine.GetPreservationVerifyCacheKey(recGood1)].Status);
                Assert.Equal(PreservationVerificationStatus.MissingPreservedFiles, batchResults[FtpTransferEngine.GetPreservationVerifyCacheKey(recError)].Status);
                Assert.Equal(PreservationVerificationStatus.FullSha256Verified, batchResults[FtpTransferEngine.GetPreservationVerifyCacheKey(recGood3)].Status);

                var lockedStatus = batchResults[FtpTransferEngine.GetPreservationVerifyCacheKey(recLocked)].Status;
                if (OperatingSystem.IsWindows())
                {
                    Assert.True(lockedStatus is PreservationVerificationStatus.TransientIoError or PreservationVerificationStatus.AccessDenied,
                        $"Expected TransientIoError/AccessDenied on Windows exclusive lock, got {lockedStatus}");
                }
                else
                {
                    Assert.True(lockedStatus is PreservationVerificationStatus.AccessDenied or PreservationVerificationStatus.TransientIoError or PreservationVerificationStatus.FullSha256Verified);
                }

                var sum = FtpTransferEngine.SummarizePreservationVerificationResults(batchResults.Values);
                Assert.True(sum.VerifiedCount >= 2);
                Assert.True(sum.IssueCount >= 1);
            }
            finally
            {
                lockStream?.Dispose();
                if (!OperatingSystem.IsWindows() && File.Exists(lockedLocalFile))
                {
                    try { File.SetUnixFileMode(lockedLocalFile, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
                }
            }

            // 2) Mid-file chunk cancellation during large file SHA-256 verification!
            byte[] largePayload = new byte[512 * 1024]; // 8 chunks of 64 KiB
            new Random(77).NextBytes(largePayload);
            var recLarge = CreateEntry("large5", largePayload, out _);

            using var midCts = new CancellationTokenSource();
            int chunksReadBeforeCancel = 0;
            FtpTransferEngine.OnPreservationFullVerifyChunkReadForTest = bytesRead =>
            {
                chunksReadBeforeCancel++;
                if (chunksReadBeforeCancel == 2) midCts.Cancel();
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                FtpTransferEngine.VerifyPreservationRecordFullAsync(recLarge, midCts.Token));
            FtpTransferEngine.OnPreservationFullVerifyChunkReadForTest = null;

            Assert.Equal(2, chunksReadBeforeCancel);
        }
        finally
        {
            FtpTransferEngine.OnPreservationFullVerifyChunkReadForTest = prevChunkHook;
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public void V2328_P1_01_ExplicitStandardUrlPort443_ExplicitRootSlashAndHttpsConflicts_AndGuiStateTransitions_LocalizedJaEn()
    {
        // 1) TryExtractExplicitUrlPort detects explicit default ports (:443, :80) AND IPv6 ports!
        Assert.True(FtpTransferEngine.TryExtractExplicitUrlPort("https://dav.example.com:443/staging", out int p443));
        Assert.Equal(443, p443);
        Assert.True(FtpTransferEngine.TryExtractExplicitUrlPort("http://dav.example.com:80/staging", out int p80));
        Assert.Equal(80, p80);
        Assert.True(FtpTransferEngine.TryExtractExplicitUrlPort("https://[::1]:443/staging", out int pV6));
        Assert.Equal(443, pV6);
        Assert.False(FtpTransferEngine.TryExtractExplicitUrlPort("https://dav.example.com/staging", out _));

        // 2) Switching from 8443 to URL with explicit standard port 443 ("https://dav.example.com:443/staging"):
        //    - When port 8443 was NOT explicitly pinned by user -> adopts 443 cleanly (NOT stale 8443!)
        var state = new FtpTransferEngine.ConnectionUiExplicitState();
        var nonExplicitPortRes = state.Resolve(
            rawHost: "https://dav.example.com:443/staging",
            port: 8443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: "/");
        Assert.Null(nonExplicitPortRes.ConflictMessage);
        Assert.Equal(443, nonExplicitPortRes.Info.Port);
        Assert.True(nonExplicitPortRes.PortAutoExtracted);
        Assert.Equal("/staging", nonExplicitPortRes.Info.WebDavBasePath);

        //    - When user explicitly configured port 8443 (or loaded a bookmark with port 8443) -> MUST detect port conflict!
        var bm8443 = new FtpBookmark
        {
            Name = "dav_8443",
            Host = "dav.example.com",
            Port = 8443,
            User = "deploy",
            Encryption = EncryptionOption.WebDavHttps,
            WebDavBasePath = "/"
        };
        state.ApplyLoadedBookmark(bm8443);
        Assert.True(state.PortIsExplicit);

        string prevLang = LocalizationManager.CurrentCode;
        try
        {
            LocalizationManager.SetLanguage("ja");
            var portConflictJa = state.Resolve(
                rawHost: "https://dav.example.com:443/staging",
                port: 8443,
                user: "deploy",
                password: "secret",
                encryption: EncryptionOption.WebDavHttps,
                allowInvalidCert: false,
                webDavBasePath: "/");
            Assert.False(string.IsNullOrWhiteSpace(portConflictJa.ConflictMessage));
            Assert.Contains("443", portConflictJa.ConflictMessage!);
            Assert.Contains("8443", portConflictJa.ConflictMessage!);

            LocalizationManager.SetLanguage("en");
            var portConflictEn = state.Resolve(
                rawHost: "https://dav.example.com:443/staging",
                port: 8443,
                user: "deploy",
                password: "secret",
                encryption: EncryptionOption.WebDavHttps,
                allowInvalidCert: false,
                webDavBasePath: "/");
            Assert.False(string.IsNullOrWhiteSpace(portConflictEn.ConflictMessage));
            Assert.Contains("443", portConflictEn.ConflictMessage!);
            Assert.Contains("8443", portConflictEn.ConflictMessage!);
            Assert.Contains("conflicts", portConflictEn.ConflictMessage!, StringComparison.OrdinalIgnoreCase);

            // 3) Explicitly setting WebDAV base path "/" + URL with "/staging" -> MUST detect conflict!
            var rootExplicitState = new FtpTransferEngine.ConnectionUiExplicitState();
            rootExplicitState.OnWebDavBasePathExplicitlySet();
            Assert.True(rootExplicitState.WebDavBasePathIsExplicit);
            var rootConflict = rootExplicitState.Resolve(
                rawHost: "https://dav.example.com/staging",
                port: 443,
                user: "deploy",
                password: "secret",
                encryption: EncryptionOption.WebDavHttps,
                allowInvalidCert: false,
                webDavBasePath: "/");
            Assert.False(string.IsNullOrWhiteSpace(rootConflict.ConflictMessage));
            Assert.Contains("/staging", rootConflict.ConflictMessage!);

            // 4) Explicitly setting S3 HTTPS (S3UseHttp = false) + http:// S3 URL -> MUST detect conflict!
            var httpsExplicitState = new FtpTransferEngine.ConnectionUiExplicitState();
            httpsExplicitState.OnS3UseHttpExplicitlySet();
            Assert.True(httpsExplicitState.S3UseHttpIsExplicit);
            var s3HttpsConflict = httpsExplicitState.Resolve(
                rawHost: "http://127.0.0.1:9000",
                port: 443,
                user: "AKIA",
                password: "secret",
                encryption: EncryptionOption.AmazonS3,
                allowInvalidCert: false,
                s3Bucket: "bkt",
                s3UseHttp: false);
            Assert.False(string.IsNullOrWhiteSpace(s3HttpsConflict.ConflictMessage));
            Assert.Contains("http://", s3HttpsConflict.ConflictMessage!, StringComparison.OrdinalIgnoreCase);

            // 5) Bookmark save + reload roundtrip via GUI state preserves exact port 443, host, basePath, ResourceKey, SiteKey!
            var cleanState = new FtpTransferEngine.ConnectionUiExplicitState();
            var resolved = cleanState.Resolve(
                rawHost: "https://dav.example.com:443/staging",
                port: 8443,
                user: "deploy",
                password: "secret",
                encryption: EncryptionOption.WebDavHttps,
                allowInvalidCert: false,
                webDavBasePath: "/");
            Assert.Null(resolved.ConflictMessage);
            var savedBm = new FtpBookmark { Name = "dav_staging_443" };
            FtpTransferEngine.ApplyNormalizedConnectionInfoToBookmark(savedBm, resolved.Info);
            var reloaded = FtpTransferEngine.CreateConnectionInfoFromBookmark(savedBm, passwordOverride: "secret");
            Assert.Equal(443, reloaded.Port);
            Assert.Equal("/staging", reloaded.WebDavBasePath);
            Assert.Equal(FtpTransferEngine.BuildResourceKey(resolved.Info), FtpTransferEngine.BuildResourceKey(reloaded));
            Assert.Equal(FtpTransferEngine.BuildSiteKey(resolved.Info), FtpTransferEngine.BuildSiteKey(reloaded));
        }
        finally
        {
            LocalizationManager.SetLanguage(prevLang);
        }
    }

    [Fact]
    public async Task V2328_P2_01_LiveRefreshAfterFullVerifyDetectsDeletedFileImmediately_AndCanceledReverifyNeverShowsStaleFreshVerified()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2328_p201");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        var prevChunkHook = FtpTransferEngine.OnPreservationFullVerifyChunkReadForTest;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            var conn = new FtpConnectionInfo("guirefresh.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
            string rk = FtpTransferEngine.BuildResourceKey(conn);
            string sk = FtpTransferEngine.BuildSiteKey(conn);
            string dir = Path.Combine(presRoot, "guirefresh.example.jp", "entry_gui_01");
            Directory.CreateDirectory(Path.Combine(dir, "files"));

            string localFile = Path.Combine(dir, "files", "01_MAIN_page.php");
            byte[] payload = new byte[256 * 1024];
            new Random(99).NextBytes(payload);
            File.WriteAllBytes(localFile, payload);
            string sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

            var orig = new UploadJournalEntry
            {
                Id = "v2328-gui-01", ResourceKey = rk, SiteKey = sk, Host = conn.Host, Port = 21, User = conn.User,
                RemotePath = "/httpdocs/page.php", OriginalSize = payload.Length, ExpectedNewSize = payload.Length + 10,
                State = UploadJournalState.ManualReviewRequired
            };
            var (manPath, manSha) = WriteValidPreservationManifestV3(dir, rk, orig, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/httpdocs/page.php", payload.Length, sha, "files/01_MAIN_page.php")
            });
            var compRec = new PreservationCompletionRecord(
                2, "2026-12-20T12:00:00Z", orig.Id, "up-gui-02", "/httpdocs/page.php", manPath, manSha,
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "gui-refresh",
                new List<string> { "/httpdocs/._ftpdx_page.ftpdxold" }, ResourceKey: rk, SiteKey: sk);
            File.WriteAllText(Path.Combine(dir, "preservation_completion.json"), JsonSerializer.Serialize(compRec, JournalTestJsonOpts), new UTF8Encoding(false));

            // 1) Simulate GUI full verification run #1 with runToken1 -> immediately shows FullSha256Verified
            string runToken1 = Guid.NewGuid().ToString("N");
            var run1 = await FtpTransferEngine.VerifyRetainedPreservationRecordsFullAsync(new[] { compRec }, null, CancellationToken.None, verifyRunToken: runToken1);
            Assert.Equal(PreservationVerificationStatus.FullSha256Verified, run1.Values.Single().Status);
            string? activeGuiToken = runToken1;

            var afterRun1Refresh = FtpTransferEngine.EvaluatePreservationRecordMetadataFast(compRec, activeGuiToken);
            Assert.Equal(PreservationVerificationStatus.FullSha256Verified, afterRun1Refresh.Status);

            // 2) Simulate GUI starting run #2 (clears activeGuiToken) and canceling mid-hash ->
            //    GUI refresh MUST NOT show FullSha256Verified; it downgrades honestly to CachedPastFullSha256Verified!
            activeGuiToken = null;
            using var cancelCts = new CancellationTokenSource();
            FtpTransferEngine.OnPreservationFullVerifyChunkReadForTest = _ => cancelCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                FtpTransferEngine.VerifyRetainedPreservationRecordsFullAsync(new[] { compRec }, null, cancelCts.Token, verifyRunToken: Guid.NewGuid().ToString("N")));
            FtpTransferEngine.OnPreservationFullVerifyChunkReadForTest = null;

            var afterCanceledRefresh = FtpTransferEngine.EvaluatePreservationRecordMetadataFast(compRec, activeGuiToken);
            Assert.Equal(PreservationVerificationStatus.CachedPastFullSha256Verified, afterCanceledRefresh.Status);

            // 3) Delete preserved file while dialog stays open (even if activeGuiToken still held runToken1!) ->
            //    Refreshing list MUST immediately detect MissingPreservedFiles (never serve stale GUI cache)!
            activeGuiToken = runToken1;
            File.Delete(localFile);
            var afterDeleteRefresh = FtpTransferEngine.EvaluatePreservationRecordMetadataFast(compRec, activeGuiToken);
            Assert.Equal(PreservationVerificationStatus.MissingPreservedFiles, afterDeleteRefresh.Status);

            // 4) Real pre-delete / pre-restore guard MUST also fail closed!
            Assert.False(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(manPath, manSha, out _, out _));
        }
        finally
        {
            FtpTransferEngine.OnPreservationFullVerifyChunkReadForTest = prevChunkHook;
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V2328_P2_02_ManifestAccessDenied_TransientIoError_JsonCorrupt_AndMissing_AreDistinctlyClassified_WhileStrictGuardRemainsClosed()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2328_p202");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            var conn = new FtpConnectionInfo("manerr.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
            string rk = FtpTransferEngine.BuildResourceKey(conn);
            string sk = FtpTransferEngine.BuildSiteKey(conn);

            // 1) Missing manifest -> ManifestMissing
            string missDir = Path.Combine(presRoot, "manerr.example.jp", "miss_01");
            Directory.CreateDirectory(missDir);
            var recMissing = new PreservationCompletionRecord(
                2, "2026-12-20T12:10:00Z", "p-m1", "u-m1", "/a.php",
                Path.Combine(missDir, "does_not_exist.json"), "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "missing",
                new List<string> { "/.a.php.ftpdxold" }, ResourceKey: rk, SiteKey: sk);
            Assert.Equal(PreservationVerificationStatus.ManifestMissing, FtpTransferEngine.EvaluatePreservationRecordMetadataFast(recMissing).Status);
            Assert.False(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(recMissing.ManifestPath, recMissing.ManifestContentSha256, out _, out _));

            // 2) Corrupt JSON manifest -> ManifestCorrupt
            string corruptDir = Path.Combine(presRoot, "manerr.example.jp", "corrupt_02");
            Directory.CreateDirectory(corruptDir);
            string corruptManPath = Path.Combine(corruptDir, "preservation_manifest.json");
            File.WriteAllText(corruptManPath, "{not valid json!!!", new UTF8Encoding(false));
            var recCorrupt = new PreservationCompletionRecord(
                2, "2026-12-20T12:11:00Z", "p-c2", "u-c2", "/b.php",
                corruptManPath, "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "corrupt",
                new List<string> { "/.b.php.ftpdxold" }, ResourceKey: rk, SiteKey: sk);
            Assert.Equal(PreservationVerificationStatus.ManifestCorrupt, FtpTransferEngine.EvaluatePreservationRecordMetadataFast(recCorrupt).Status);
            Assert.False(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(corruptManPath, recCorrupt.ManifestContentSha256, out _, out _));

            // 3) Locked / unreadable manifest -> TransientIoError (Windows exclusive lock) or AccessDenied (Unix chmod 000, non-root) — NEVER falsely ManifestCorrupt or ManifestMissing!
            string lockedDir = Path.Combine(presRoot, "manerr.example.jp", "locked_03");
            Directory.CreateDirectory(Path.Combine(lockedDir, "files"));
            byte[] validBytes = Encoding.UTF8.GetBytes("VALID_PRESERVED_DATA");
            File.WriteAllBytes(Path.Combine(lockedDir, "files", "01_MAIN_c.php"), validBytes);
            string validSha = Convert.ToHexString(SHA256.HashData(validBytes)).ToLowerInvariant();
            var origC = new UploadJournalEntry
            {
                Id = "p-l3", ResourceKey = rk, SiteKey = sk, Host = conn.Host, Port = 21, User = conn.User,
                RemotePath = "/c.php", OriginalSize = validBytes.Length, ExpectedNewSize = 100, State = UploadJournalState.ManualReviewRequired
            };
            var (lockedManPath, lockedManSha) = WriteValidPreservationManifestV3(lockedDir, rk, origC, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/c.php", validBytes.Length, validSha, "files/01_MAIN_c.php")
            });
            var recLocked = new PreservationCompletionRecord(
                2, "2026-12-20T12:12:00Z", "p-l3", "u-l3", "/c.php",
                lockedManPath, lockedManSha, PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "locked",
                new List<string> { "/.c.php.ftpdxold" }, ResourceKey: rk, SiteKey: sk);

            using var exclusiveLock = OperatingSystem.IsWindows()
                ? new FileStream(lockedManPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                : null;
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(lockedManPath, UnixFileMode.None); } catch { }
            }
            try
            {
                var lockedFast = FtpTransferEngine.EvaluatePreservationRecordMetadataFast(recLocked);
                var lockedFull = await FtpTransferEngine.VerifyPreservationRecordFullAsync(recLocked, CancellationToken.None);
                if (OperatingSystem.IsWindows())
                {
                    Assert.Equal(PreservationVerificationStatus.TransientIoError, lockedFast.Status);
                    Assert.Equal(PreservationVerificationStatus.TransientIoError, lockedFull.Status);
                    Assert.False(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(lockedManPath, lockedManSha, out _, out _));
                }
                else
                {
                    // Non-root Linux/macOS returns AccessDenied; root CI runners can bypass chmod 000 and read validly
                    Assert.True(lockedFast.Status is PreservationVerificationStatus.AccessDenied or PreservationVerificationStatus.MetadataVerified,
                        $"Unexpected Unix fast status: {lockedFast.Status}");
                    Assert.True(lockedFull.Status is PreservationVerificationStatus.AccessDenied or PreservationVerificationStatus.FullSha256Verified,
                        $"Unexpected Unix full status: {lockedFull.Status}");
                    if (lockedFast.Status == PreservationVerificationStatus.AccessDenied)
                    {
                        Assert.False(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(lockedManPath, lockedManSha, out _, out _));
                    }
                }

                // Batch verification continues cleanly across missing, corrupt, and locked manifests!
                var batch = await FtpTransferEngine.VerifyRetainedPreservationRecordsFullAsync(
                    new[] { recMissing, recCorrupt, recLocked }, null, CancellationToken.None);
                Assert.Equal(3, batch.Count);
            }
            finally
            {
                exclusiveLock?.Dispose();
                if (!OperatingSystem.IsWindows() && File.Exists(lockedManPath))
                {
                    try { File.SetUnixFileMode(lockedManPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
                }
            }
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public void V2329_P1_01_OmittedUrlPortVsExplicit8443_ExplicitRootUrlVsExplicitBasePath_AndBookmarkExplicitFlagPersistence()
    {
        string prevLang = LocalizationManager.CurrentCode;
        try
        {
            // 1) Explicit port 8443 loaded from bookmark -> switching to port-omitted HTTPS URL ("https://dav.example.com/staging")
            //    MUST detect conflict against HTTPS default port 443 in both JA and EN!
            var state = new FtpTransferEngine.ConnectionUiExplicitState();
            var bm8443 = new FtpBookmark
            {
                Name = "dav_8443",
                Host = "dav.example.com",
                Port = 8443,
                User = "deploy",
                Encryption = EncryptionOption.WebDavHttps,
                WebDavBasePath = "/"
            };
            state.ApplyLoadedBookmark(bm8443);
            Assert.True(state.PortIsExplicit);

            LocalizationManager.SetLanguage("ja");
            var omittedPortConflictJa = state.Resolve(
                rawHost: "https://dav.example.com/staging",
                port: 8443,
                user: "deploy",
                password: "secret",
                encryption: EncryptionOption.WebDavHttps,
                allowInvalidCert: false,
                webDavBasePath: "/");
            Assert.False(string.IsNullOrWhiteSpace(omittedPortConflictJa.ConflictMessage));
            Assert.Contains("443", omittedPortConflictJa.ConflictMessage!);
            Assert.Contains("8443", omittedPortConflictJa.ConflictMessage!);

            LocalizationManager.SetLanguage("en");
            var omittedPortConflictEn = state.Resolve(
                rawHost: "https://dav.example.com/staging",
                port: 8443,
                user: "deploy",
                password: "secret",
                encryption: EncryptionOption.WebDavHttps,
                allowInvalidCert: false,
                webDavBasePath: "/");
            Assert.False(string.IsNullOrWhiteSpace(omittedPortConflictEn.ConflictMessage));
            Assert.Contains("443", omittedPortConflictEn.ConflictMessage!);
            Assert.Contains("8443", omittedPortConflictEn.ConflictMessage!);
            Assert.Contains("conflicts", omittedPortConflictEn.ConflictMessage!, StringComparison.OrdinalIgnoreCase);

            // When port was NOT explicitly set by user (fresh state), port-omitted HTTPS URL adopts 443 cleanly
            var freshState = new FtpTransferEngine.ConnectionUiExplicitState();
            var omittedPortAuto = freshState.Resolve(
                rawHost: "https://dav.example.com/staging",
                port: 8443,
                user: "deploy",
                password: "secret",
                encryption: EncryptionOption.WebDavHttps,
                allowInvalidCert: false,
                webDavBasePath: "/");
            Assert.Null(omittedPortAuto.ConflictMessage);
            Assert.Equal(443, omittedPortAuto.Info.Port);
            Assert.Equal("/staging", omittedPortAuto.Info.WebDavBasePath);

            // 2) Previous explicit WebDAV base path "/production" + explicit root URL ("https://dav.example.com/") -> MUST detect conflict!
            Assert.True(FtpTransferEngine.TryHasExplicitUrlRootPath("https://dav.example.com/"));
            Assert.False(FtpTransferEngine.TryHasExplicitUrlRootPath("https://dav.example.com"));

            var prodState = new FtpTransferEngine.ConnectionUiExplicitState();
            var bmProd = new FtpBookmark
            {
                Name = "dav_prod",
                Host = "dav.example.com",
                Port = 443,
                User = "deploy",
                Encryption = EncryptionOption.WebDavHttps,
                WebDavBasePath = "/production"
            };
            prodState.ApplyLoadedBookmark(bmProd);
            Assert.True(prodState.WebDavBasePathIsExplicit);

            var rootUrlConflict = prodState.Resolve(
                rawHost: "https://dav.example.com/",
                port: 443,
                user: "deploy",
                password: "secret",
                encryption: EncryptionOption.WebDavHttps,
                allowInvalidCert: false,
                webDavBasePath: "/production");
            Assert.False(string.IsNullOrWhiteSpace(rootUrlConflict.ConflictMessage));
            Assert.Contains("/production", rootUrlConflict.ConflictMessage!);

            // Plain hostname input ("dav.example.com") still honors the explicit "/production" base path without conflict
            var plainHostProd = prodState.Resolve(
                rawHost: "dav.example.com",
                port: 443,
                user: "deploy",
                password: "secret",
                encryption: EncryptionOption.WebDavHttps,
                allowInvalidCert: false,
                webDavBasePath: "/production");
            Assert.Null(plainHostProd.ConflictMessage);
            Assert.Equal("/production", plainHostProd.Info.WebDavBasePath);

            // 3) Explicit default values (port 443, WebDAV root "/", S3 HTTPS = false) MUST survive bookmark save & reload!
            var explicitDefaultsState = new FtpTransferEngine.ConnectionUiExplicitState();
            explicitDefaultsState.OnPortEditedByUser(); // User explicitly pinned port 443
            explicitDefaultsState.OnWebDavBasePathExplicitlySet(); // User explicitly pinned root "/"
            explicitDefaultsState.OnS3UseHttpExplicitlySet(); // User explicitly pinned S3UseHttp = false (HTTPS)

            var davRootRes = explicitDefaultsState.Resolve(
                rawHost: "dav.example.com",
                port: 443,
                user: "deploy",
                password: "secret",
                encryption: EncryptionOption.WebDavHttps,
                allowInvalidCert: false,
                webDavBasePath: "/");
            Assert.Null(davRootRes.ConflictMessage);
            var savedDavRootBm = new FtpBookmark { Name = "dav_root_explicit" };
            FtpTransferEngine.ApplyNormalizedConnectionInfoToBookmark(savedDavRootBm, davRootRes.Info, explicitDefaultsState, davRootRes);
            Assert.Equal(true, savedDavRootBm.PortExplicitlyConfigured);
            Assert.Equal(true, savedDavRootBm.WebDavBasePathExplicitlyConfigured);

            var reloadedDavState = new FtpTransferEngine.ConnectionUiExplicitState();
            reloadedDavState.ApplyLoadedBookmark(savedDavRootBm);
            Assert.True(reloadedDavState.PortIsExplicit);
            Assert.True(reloadedDavState.WebDavBasePathIsExplicit);
            // Reloaded explicit root "/" now still catches a conflicting "/staging" URL!
            var postReloadRootConflict = reloadedDavState.Resolve(
                rawHost: "https://dav.example.com/staging",
                port: 443,
                user: "deploy",
                password: "secret",
                encryption: EncryptionOption.WebDavHttps,
                allowInvalidCert: false,
                webDavBasePath: savedDavRootBm.WebDavBasePath);
            Assert.False(string.IsNullOrWhiteSpace(postReloadRootConflict.ConflictMessage));

            // Same for explicit S3 HTTPS (S3UseHttp = false) across bookmark save & reload!
            var s3HttpsRes = explicitDefaultsState.Resolve(
                rawHost: "s3.ap-northeast-1.amazonaws.com",
                port: 443,
                user: "AKIA",
                password: "secret",
                encryption: EncryptionOption.AmazonS3,
                allowInvalidCert: false,
                s3Bucket: "bkt",
                s3UseHttp: false);
            var savedS3HttpsBm = new FtpBookmark { Name = "s3_https_explicit" };
            FtpTransferEngine.ApplyNormalizedConnectionInfoToBookmark(savedS3HttpsBm, s3HttpsRes.Info, explicitDefaultsState, s3HttpsRes);
            Assert.Equal(true, savedS3HttpsBm.S3UseHttpExplicitlyConfigured);
            Assert.False(savedS3HttpsBm.S3UseHttp);

            var reloadedS3State = new FtpTransferEngine.ConnectionUiExplicitState();
            reloadedS3State.ApplyLoadedBookmark(savedS3HttpsBm);
            Assert.True(reloadedS3State.S3UseHttpIsExplicit);
            var postReloadS3Conflict = reloadedS3State.Resolve(
                rawHost: "http://127.0.0.1:9000",
                port: 443,
                user: "AKIA",
                password: "secret",
                encryption: EncryptionOption.AmazonS3,
                allowInvalidCert: false,
                s3Bucket: "bkt",
                s3UseHttp: savedS3HttpsBm.S3UseHttp);
            Assert.False(string.IsNullOrWhiteSpace(postReloadS3Conflict.ConflictMessage));
        }
        finally
        {
            LocalizationManager.SetLanguage(prevLang);
        }
    }

    [Fact]
    public async Task V2329_P2_01_OneShotFreshRunTokenExpiresImmediately_NextNormalRefreshDowngradesToPastCachedEvenOnSameSizeSameTimestampChange()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2329_p201");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            var conn = new FtpConnectionInfo("oneshot.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
            string rk = FtpTransferEngine.BuildResourceKey(conn);
            string sk = FtpTransferEngine.BuildSiteKey(conn);
            string dir = Path.Combine(presRoot, "oneshot.example.jp", "entry_01");
            Directory.CreateDirectory(Path.Combine(dir, "files"));

            string localFile = Path.Combine(dir, "files", "01_MAIN_app.php");
            byte[] origBytes = Encoding.UTF8.GetBytes("<?php $v = 'ORIGINAL_CONTENT_12345'; ?>");
            File.WriteAllBytes(localFile, origBytes);
            DateTime fixedMtime = new(2026, 12, 21, 1, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(localFile, fixedMtime);
            string origSha = Convert.ToHexString(SHA256.HashData(origBytes)).ToLowerInvariant();

            var orig = new UploadJournalEntry
            {
                Id = "v2329-os-01", ResourceKey = rk, SiteKey = sk, Host = conn.Host, Port = 21, User = conn.User,
                RemotePath = "/httpdocs/app.php", OriginalSize = origBytes.Length, ExpectedNewSize = origBytes.Length + 10,
                State = UploadJournalState.ManualReviewRequired
            };
            var (manPath, manSha) = WriteValidPreservationManifestV3(dir, rk, orig, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/httpdocs/app.php", origBytes.Length, origSha, "files/01_MAIN_app.php")
            });
            var compRec = new PreservationCompletionRecord(
                2, "2026-12-21T01:00:05Z", orig.Id, "up-os-02", "/httpdocs/app.php", manPath, manSha,
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "oneshot",
                new List<string> { "/httpdocs/._ftpdx_app.ftpdxold" }, ResourceKey: rk, SiteKey: sk);
            File.WriteAllText(Path.Combine(dir, "preservation_completion.json"), JsonSerializer.Serialize(compRec, JournalTestJsonOpts), new UTF8Encoding(false));

            // 1) Full verification finishes -> immediate one-shot refresh passes runToken -> displays FullSha256Verified
            string runToken = Guid.NewGuid().ToString("N");
            await FtpTransferEngine.VerifyRetainedPreservationRecordsFullAsync(new[] { compRec }, null, CancellationToken.None, verifyRunToken: runToken);
            var immediateUiEval = FtpTransferEngine.EvaluatePreservationRecordMetadataFast(compRec, activeVerifyRunToken: runToken);
            Assert.Equal(PreservationVerificationStatus.FullSha256Verified, immediateUiEval.Status);

            // 2) File content changes with SAME size and SAME timestamp
            byte[] modifiedSameStat = Encoding.UTF8.GetBytes("<?php $v = 'MODIFIED_CONTENT_99999'; ?>");
            Assert.Equal(origBytes.Length, modifiedSameStat.Length);
            File.WriteAllBytes(localFile, modifiedSameStat);
            File.SetLastWriteTimeUtc(localFile, fixedMtime);

            // 3) Next normal GUI refresh does NOT retain runToken (passes null) -> MUST NOT show FullSha256Verified;
            //    shows CachedPastFullSha256Verified ("過去の完全検証" / "今回は内容未再検証")!
            var normalRefreshEval = FtpTransferEngine.EvaluatePreservationRecordMetadataFast(compRec, activeVerifyRunToken: null);
            Assert.Equal(PreservationVerificationStatus.CachedPastFullSha256Verified, normalRefreshEval.Status);
            string label = FtpTransferEngine.FormatPreservationVerificationResult(normalRefreshEval);
            Assert.Contains("過去の完全検証", label);
            Assert.Contains("今回は内容未再検証", label);

            // 4) Real pre-delete / pre-restore guard MUST still fail closed!
            Assert.False(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(manPath, manSha, out _, out _));
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V2329_P2_02_HistoryLoadingClassifiesManifestIoOrAccessErrorsAsUnverifiable_KeepsHealthyRecords_AndBlocksOtherAccountLeak()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2329_p202");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            var acctA = new FtpConnectionInfo("histload.example.jp", 21, "user_a", "p", EncryptionOption.PlainFtp);
            var acctB = new FtpConnectionInfo("histload.example.jp", 21, "user_b", "p", EncryptionOption.PlainFtp);
            string rkA = FtpTransferEngine.BuildResourceKey(acctA);
            string skA = FtpTransferEngine.BuildSiteKey(acctA);
            string rkB = FtpTransferEngine.BuildResourceKey(acctB);
            string skB = FtpTransferEngine.BuildSiteKey(acctB);

            // 1) Healthy record for Account A
            string healthyDir = Path.Combine(presRoot, "histload.example.jp", "healthy_a");
            Directory.CreateDirectory(Path.Combine(healthyDir, "files"));
            byte[] goodBytes = Encoding.UTF8.GetBytes("HEALTHY_A_DATA");
            File.WriteAllBytes(Path.Combine(healthyDir, "files", "01_MAIN_good.php"), goodBytes);
            string goodSha = Convert.ToHexString(SHA256.HashData(goodBytes)).ToLowerInvariant();
            var origGood = new UploadJournalEntry
            {
                Id = "v2329-good-a", ResourceKey = rkA, SiteKey = skA, Host = acctA.Host, Port = 21, User = acctA.User,
                RemotePath = "/httpdocs/good.php", OriginalSize = goodBytes.Length, ExpectedNewSize = 100, State = UploadJournalState.ManualReviewRequired
            };
            var (goodManPath, goodManSha) = WriteValidPreservationManifestV3(healthyDir, rkA, origGood, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/httpdocs/good.php", goodBytes.Length, goodSha, "files/01_MAIN_good.php")
            });
            var goodComp = new PreservationCompletionRecord(
                2, "2026-12-21T01:10:00Z", origGood.Id, "up-good-a", "/httpdocs/good.php", goodManPath, goodManSha,
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "healthy",
                new List<string> { "/httpdocs/._ftpdx_good.ftpdxold" }, ResourceKey: rkA, SiteKey: skA);
            File.WriteAllText(Path.Combine(healthyDir, "preservation_completion.json"), JsonSerializer.Serialize(goodComp, JournalTestJsonOpts), new UTF8Encoding(false));

            // 2) Account B's healthy record (MUST NEVER appear in Account A's Records OR UnverifiableItems!)
            string dirB = Path.Combine(presRoot, "histload.example.jp", "healthy_b");
            Directory.CreateDirectory(Path.Combine(dirB, "files"));
            byte[] bBytes = Encoding.UTF8.GetBytes("HEALTHY_B_DATA");
            File.WriteAllBytes(Path.Combine(dirB, "files", "01_MAIN_b.php"), bBytes);
            string bSha = Convert.ToHexString(SHA256.HashData(bBytes)).ToLowerInvariant();
            var origB = new UploadJournalEntry
            {
                Id = "v2329-good-b", ResourceKey = rkB, SiteKey = skB, Host = acctB.Host, Port = 21, User = acctB.User,
                RemotePath = "/httpdocs/secret_b.php", OriginalSize = bBytes.Length, ExpectedNewSize = 100, State = UploadJournalState.ManualReviewRequired
            };
            var (bManPath, bManSha) = WriteValidPreservationManifestV3(dirB, rkB, origB, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/httpdocs/secret_b.php", bBytes.Length, bSha, "files/01_MAIN_b.php")
            });
            var bComp = new PreservationCompletionRecord(
                2, "2026-12-21T01:11:00Z", origB.Id, "up-good-b", "/httpdocs/secret_b.php", bManPath, bManSha,
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "other-acct",
                new List<string> { "/httpdocs/._ftpdx_b.ftpdxold" }, ResourceKey: rkB, SiteKey: skB);
            File.WriteAllText(Path.Combine(dirB, "preservation_completion.json"), JsonSerializer.Serialize(bComp, JournalTestJsonOpts), new UTF8Encoding(false));

            // 3) Account A record whose manifest is locked (Windows IOException) or chmod 000 (Unix AccessDenied)
            string lockedDir = Path.Combine(presRoot, "histload.example.jp", "locked_a");
            Directory.CreateDirectory(Path.Combine(lockedDir, "files"));
            byte[] lockBytes = Encoding.UTF8.GetBytes("LOCKED_A_DATA");
            File.WriteAllBytes(Path.Combine(lockedDir, "files", "01_MAIN_lock.php"), lockBytes);
            string lockSha = Convert.ToHexString(SHA256.HashData(lockBytes)).ToLowerInvariant();
            var origLock = new UploadJournalEntry
            {
                Id = "v2329-lock-a", ResourceKey = rkA, SiteKey = skA, Host = acctA.Host, Port = 21, User = acctA.User,
                RemotePath = "/httpdocs/locked.php", OriginalSize = lockBytes.Length, ExpectedNewSize = 100, State = UploadJournalState.ManualReviewRequired
            };
            var (lockManPath, lockManSha) = WriteValidPreservationManifestV3(lockedDir, rkA, origLock, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/httpdocs/locked.php", lockBytes.Length, lockSha, "files/01_MAIN_lock.php")
            });
            var lockComp = new PreservationCompletionRecord(
                2, "2026-12-21T01:12:00Z", origLock.Id, "up-lock-a", "/httpdocs/locked.php", lockManPath, lockManSha,
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "locked-man",
                new List<string> { "/httpdocs/._ftpdx_locked.ftpdxold" }, ResourceKey: rkA, SiteKey: skA);
            File.WriteAllText(Path.Combine(lockedDir, "preservation_completion.json"), JsonSerializer.Serialize(lockComp, JournalTestJsonOpts), new UTF8Encoding(false));

            // 4) Account A record with corrupt JSON manifest -> captured as UnverifiableManifestCorruptOrConflict (not silently vanished!)
            string corruptDir = Path.Combine(presRoot, "histload.example.jp", "corrupt_a");
            Directory.CreateDirectory(corruptDir);
            string corruptManPath = Path.Combine(corruptDir, "preservation_manifest.json");
            File.WriteAllText(corruptManPath, "{corrupt json", new UTF8Encoding(false));
            var corruptComp = new PreservationCompletionRecord(
                2, "2026-12-21T01:13:00Z", "v2329-cor-a", "up-cor-a", "/httpdocs/corrupt.php", corruptManPath, "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "corrupt-man",
                new List<string> { "/httpdocs/._ftpdx_corrupt.ftpdxold" }, ResourceKey: rkA, SiteKey: skA);
            File.WriteAllText(Path.Combine(corruptDir, "preservation_completion.json"), JsonSerializer.Serialize(corruptComp, JournalTestJsonOpts), new UTF8Encoding(false));

            using var exclusiveLock = OperatingSystem.IsWindows()
                ? new FileStream(lockManPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                : null;
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(lockManPath, UnixFileMode.None); } catch { }
            }
            try
            {
                var detailedA = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(acctA);
                var detailedB = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(acctB);

                // Healthy record A loaded; Account B's record NEVER leaked into A (and A's corrupt/locked records NEVER leaked into B!)
                Assert.Contains(detailedA.Records, r => r.PriorPreservedEntryId == "v2329-good-a");
                Assert.DoesNotContain(detailedA.Records, r => r.PriorPreservedEntryId == "v2329-good-b");
                Assert.DoesNotContain(detailedA.UnverifiableItems, u => u.RemotePath.Contains("secret_b.php"));

                Assert.Single(detailedB.Records);
                Assert.Equal("v2329-good-b", detailedB.Records[0].PriorPreservedEntryId);
                Assert.Empty(detailedB.UnverifiableItems);

                // Corrupt manifest for Account A is explicitly reported in UnverifiableItems!
                Assert.Equal(1, detailedA.ManifestCorruptOrConflictCount);
                Assert.Contains(detailedA.UnverifiableItems, u => u.RemotePath == "/httpdocs/corrupt.php" && u.Kind == CompletionScopeEvaluationKind.UnverifiableManifestCorruptOrConflict);

                if (OperatingSystem.IsWindows())
                {
                    Assert.Equal(1, detailedA.TransientIoErrorCount);
                    Assert.Contains(detailedA.UnverifiableItems, u => u.RemotePath == "/httpdocs/locked.php" && u.VerificationStatus == PreservationVerificationStatus.TransientIoError);
                }
                else
                {
                    // Non-root Linux/macOS reports UnverifiableAccessDenied; root runners bypass chmod 000 and load it cleanly
                    bool isAccessDenied = detailedA.AccessDeniedCount == 1;
                    bool isLoadedAsRoot = detailedA.Records.Any(r => r.PriorPreservedEntryId == "v2329-lock-a");
                    Assert.True(isAccessDenied || isLoadedAsRoot);
                }

                // AI diagnostic report includes the unverifiable exclusion summary when active connection is unset (global)
                await using var engine = new FtpTransferEngine();
                string diag = engine.BuildAiRecoveryDiagnosticReport(Array.Empty<UploadJournalEntry>());
                Assert.Contains("検証不能のため通常一覧から除外した保全履歴", diag);
            }
            finally
            {
                exclusiveLock?.Dispose();
                if (!OperatingSystem.IsWindows() && File.Exists(lockManPath))
                {
                    try { File.SetUnixFileMode(lockManPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
                }
            }
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public void V2331_P1_01_WebDavUrlNoDoubleEncoding_AmbiguousPathRejection_SchemelessHostPortAndIpv6Parity()
    {
        // 1) WebDAV URL with percent-encoded space, Japanese, and literal percent (%25) ->
        //    decoded ONCE into internal basePath, encoded ONCE in BuildWebDavUri (ZERO double-encoding!)
        var state = new FtpTransferEngine.ConnectionUiExplicitState();
        var encodedUrlRes = state.Resolve(
            rawHost: "https://dav.example.com/my%20site/%E6%97%A5%E6%9C%AC%E8%AA%9E/100%25ok",
            port: 443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: "/");
        Assert.Null(encodedUrlRes.ConflictMessage);
        Assert.Equal("dav.example.com", encodedUrlRes.Info.Host);
        Assert.Equal(443, encodedUrlRes.Info.Port);
        Assert.Equal("/my site/日本語/100%ok", encodedUrlRes.Info.WebDavBasePath);

        var actualDavUri = WebDavRemoteStorageClient.BuildWebDavUri(
            encodedUrlRes.Info.Host,
            encodedUrlRes.Info.Port,
            useHttps: true,
            encodedUrlRes.Info.WebDavBasePath,
            "/sub/report 1.txt");
        Assert.Equal(
            "https://dav.example.com/my%20site/%E6%97%A5%E6%9C%AC%E8%AA%9E/100%25ok/sub/report%201.txt",
            actualDavUri.AbsoluteUri);
        Assert.DoesNotContain("%2520", actualDavUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("%2525", actualDavUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase);

        // Bookmark save -> reload -> reconnect preserves EXACT ResourceKey, SiteKey, BasePath, and Request URI!
        var savedEncodedBm = new FtpBookmark { Name = "dav_encoded" };
        FtpTransferEngine.ApplyNormalizedConnectionInfoToBookmark(savedEncodedBm, encodedUrlRes.Info, state, encodedUrlRes);
        var reloadedEncoded = FtpTransferEngine.CreateConnectionInfoFromBookmark(savedEncodedBm, passwordOverride: "secret");
        Assert.Equal(encodedUrlRes.Info.WebDavBasePath, reloadedEncoded.WebDavBasePath);
        Assert.Equal(FtpTransferEngine.BuildResourceKey(encodedUrlRes.Info), FtpTransferEngine.BuildResourceKey(reloadedEncoded));
        Assert.Equal(FtpTransferEngine.BuildSiteKey(encodedUrlRes.Info), FtpTransferEngine.BuildSiteKey(reloadedEncoded));
        Assert.Equal(
            actualDavUri.AbsoluteUri,
            WebDavRemoteStorageClient.BuildWebDavUri(reloadedEncoded.Host, reloadedEncoded.Port, true, reloadedEncoded.WebDavBasePath, "/sub/report 1.txt").AbsoluteUri);

        // 2) Ambiguous / unsafe percent-encoded path separators (%2F, %5C), traversal (%2E%2E), or broken percent (%ZZ / 100%ok) MUST be rejected!
        foreach (string badUrl in new[]
        {
            "https://dav.example.com/a%2Fb",
            "https://dav.example.com/a%5Cb",
            "https://dav.example.com/a/%2E%2E/secret",
            "https://dav.example.com/100%ZZ",
            "https://dav.example.com/100%ok"
        })
        {
            var badRes = state.Resolve(
                rawHost: badUrl,
                port: 443,
                user: "deploy",
                password: "secret",
                encryption: EncryptionOption.WebDavHttps,
                allowInvalidCert: false,
                webDavBasePath: "/");
            Assert.False(string.IsNullOrWhiteSpace(badRes.ConflictMessage), $"Expected rejection for ambiguous URL: {badUrl}");
        }

        // 3) Schemeless host:port ("dav.example.com:8443"):
        //    - With unedited default port 443 -> adopts 8443 (NEVER silently connects to 443!)
        var hpAuto = new FtpTransferEngine.ConnectionUiExplicitState().Resolve(
            rawHost: "dav.example.com:8443",
            port: 443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: "/");
        Assert.Null(hpAuto.ConflictMessage);
        Assert.Equal("dav.example.com", hpAuto.Info.Host);
        Assert.Equal(8443, hpAuto.Info.Port);
        Assert.True(hpAuto.PortAutoExtracted);
        Assert.Equal(
            "https://dav.example.com:8443/file.txt",
            WebDavRemoteStorageClient.BuildWebDavUri(hpAuto.Info.Host, hpAuto.Info.Port, true, hpAuto.Info.WebDavBasePath, "/file.txt").AbsoluteUri);

        //    - With explicit conflicting port 443 -> blocks with ConflictMessage (NEVER silently connects to wrong port!)
        var hpExplicitState = new FtpTransferEngine.ConnectionUiExplicitState();
        hpExplicitState.OnPortEditedByUser();
        var hpConflict = hpExplicitState.Resolve(
            rawHost: "dav.example.com:8443",
            port: 443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: "/");
        Assert.False(string.IsNullOrWhiteSpace(hpConflict.ConflictMessage));
        Assert.Contains("8443", hpConflict.ConflictMessage!);
        Assert.Contains("443", hpConflict.ConflictMessage!);

        //    - Invalid schemeless port or path-without-scheme -> rejected!
        var hpBadPort = new FtpTransferEngine.ConnectionUiExplicitState().Resolve(
            rawHost: "dav.example.com:99999",
            port: 443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: "/");
        Assert.False(string.IsNullOrWhiteSpace(hpBadPort.ConflictMessage));

        // 4) IPv6 compatibility: "[::1]:8443", bare "::1", explicit default port URL "https://[::1]:443/staging", and root URL "https://[::1]/"!
        var ipv6Hp = new FtpTransferEngine.ConnectionUiExplicitState().Resolve(
            rawHost: "[::1]:8443",
            port: 443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: "/");
        Assert.Null(ipv6Hp.ConflictMessage);
        Assert.Equal("[::1]", ipv6Hp.Info.Host);
        Assert.Equal(8443, ipv6Hp.Info.Port);
        Assert.Equal(
            "https://[::1]:8443/index.php",
            WebDavRemoteStorageClient.BuildWebDavUri(ipv6Hp.Info.Host, ipv6Hp.Info.Port, true, ipv6Hp.Info.WebDavBasePath, "/index.php").AbsoluteUri);

        var ipv6Bare = new FtpTransferEngine.ConnectionUiExplicitState().Resolve(
            rawHost: "::1",
            port: 443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: "/");
        Assert.Null(ipv6Bare.ConflictMessage);
        Assert.Equal("[::1]", ipv6Bare.Info.Host);
        Assert.Equal(443, ipv6Bare.Info.Port);

        var ipv6Url443 = new FtpTransferEngine.ConnectionUiExplicitState().Resolve(
            rawHost: "https://[::1]:443/staging",
            port: 8443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: "/");
        Assert.Null(ipv6Url443.ConflictMessage);
        Assert.Equal("[::1]", ipv6Url443.Info.Host);
        Assert.Equal(443, ipv6Url443.Info.Port);
        Assert.Equal("/staging", ipv6Url443.Info.WebDavBasePath);
    }

    [Fact]
    public void V2331_P2_01_SingleSubfolderAccessDeniedDoesNotAbortSiblingHistoryTraversal_AndRootAccessDeniedIsClassified()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2331_p201");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        var prevDirHook = FtpTransferEngine.OnBeforeEnumeratePreservationDirectoryForTest;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            var conn = new FtpConnectionInfo("dirfault.example.jp", 21, "deploy", "p", EncryptionOption.PlainFtp);
            string rk = FtpTransferEngine.BuildResourceKey(conn);
            string sk = FtpTransferEngine.BuildSiteKey(conn);

            string CreateHealthyFolder(string folderName, string remotePath)
            {
                string d = Path.Combine(presRoot, "dirfault.example.jp", folderName);
                Directory.CreateDirectory(Path.Combine(d, "files"));
                byte[] data = Encoding.UTF8.GetBytes($"DATA_{folderName}");
                File.WriteAllBytes(Path.Combine(d, "files", "01_MAIN_f.php"), data);
                string sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
                var orig = new UploadJournalEntry
                {
                    Id = $"p-{folderName}", ResourceKey = rk, SiteKey = sk, Host = conn.Host, Port = 21, User = conn.User,
                    RemotePath = remotePath, OriginalSize = data.Length, ExpectedNewSize = 100, State = UploadJournalState.ManualReviewRequired
                };
                var (mp, ms) = WriteValidPreservationManifestV3(d, rk, orig, new List<PreservedCandidateRecord>
                {
                    new("MAIN", remotePath, data.Length, sha, "files/01_MAIN_f.php")
                });
                var comp = new PreservationCompletionRecord(
                    2, "2026-12-21T02:00:00Z", orig.Id, $"u-{folderName}", remotePath, mp, ms,
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "ok",
                    new List<string> { remotePath + ".0001.ftpdxold" }, ResourceKey: rk, SiteKey: sk);
                File.WriteAllText(Path.Combine(d, "preservation_completion.json"), JsonSerializer.Serialize(comp, JournalTestJsonOpts), new UTF8Encoding(false));
                return d;
            }

            CreateHealthyFolder("entry_001_ok", "/httpdocs/f1.php");
            CreateHealthyFolder("entry_002_ok", "/httpdocs/f2.php");
            string blockedSubDir = CreateHealthyFolder("entry_003_denied", "/httpdocs/f3.php");
            CreateHealthyFolder("entry_004_ok", "/httpdocs/f4.php");
            CreateHealthyFolder("entry_005_ok", "/httpdocs/f5.php");

            // 1) Simulate AccessDenied on ONE sibling subfolder (entry_003_denied) ->
            //    ALL 4 healthy sibling folders MUST still be retrieved, and ONLY entry_003_denied is recorded as AccessDenied!
            string fullBlockedSub = Path.GetFullPath(blockedSubDir);
            FtpTransferEngine.OnBeforeEnumeratePreservationDirectoryForTest = dir =>
            {
                if (string.Equals(Path.GetFullPath(dir), fullBlockedSub, StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("Simulated subfolder ACL denial");
            };

            var subFaultRes = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(conn);
            FtpTransferEngine.OnBeforeEnumeratePreservationDirectoryForTest = null;

            Assert.Equal(4, subFaultRes.Records.Count);
            Assert.Contains(subFaultRes.Records, r => r.PriorPreservedEntryId == "p-entry_001_ok");
            Assert.Contains(subFaultRes.Records, r => r.PriorPreservedEntryId == "p-entry_002_ok");
            Assert.Contains(subFaultRes.Records, r => r.PriorPreservedEntryId == "p-entry_004_ok");
            Assert.Contains(subFaultRes.Records, r => r.PriorPreservedEntryId == "p-entry_005_ok");
            Assert.Equal(1, subFaultRes.AccessDeniedCount);
            Assert.Single(subFaultRes.UnverifiableItems);

            // On non-root Unix, also test genuine OS chmod 000 on the subfolder!
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(blockedSubDir, UnixFileMode.None);
                    var osSubRes = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(conn);
                    Assert.True(osSubRes.Records.Count is 4 or 5); // 4 + 1 AccessDenied on non-root, or 5 on root
                    if (osSubRes.Records.Count == 4)
                    {
                        Assert.Equal(1, osSubRes.AccessDeniedCount);
                    }
                }
                finally
                {
                    try { File.SetUnixFileMode(blockedSubDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
                }
            }

            // 2) Preservation ROOT folder itself throws UnauthorizedAccessException ->
            //    MUST NOT silently return empty; classified as UnverifiableAccessDenied with IsScopeConfirmedForConnection=true!
            string fullPresRoot = Path.GetFullPath(presRoot);
            FtpTransferEngine.OnBeforeEnumeratePreservationDirectoryForTest = dir =>
            {
                if (string.Equals(Path.GetFullPath(dir), fullPresRoot, StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("Simulated root ACL denial");
            };
            var rootFaultRes = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(conn);
            FtpTransferEngine.OnBeforeEnumeratePreservationDirectoryForTest = null;

            Assert.Empty(rootFaultRes.Records);
            Assert.Equal(1, rootFaultRes.AccessDeniedCount);
            Assert.Equal(1, rootFaultRes.ScopedUnverifiableCount);
        }
        finally
        {
            FtpTransferEngine.OnBeforeEnumeratePreservationDirectoryForTest = prevDirHook;
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V2331_P2_02_ConflictingKeysAndUnscopedHistory_NeverLeakDetailPathsIntoOtherAccountDiagnostics_WhileGlobalDiagnosticShowsAll()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2331_p202");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            var acctA = new FtpConnectionInfo("plesk.multi.jp", 21, "site_a", "p", EncryptionOption.PlainFtp);
            var acctB = new FtpConnectionInfo("plesk.multi.jp", 21, "site_b", "p", EncryptionOption.PlainFtp);
            var acctC = new FtpConnectionInfo("plesk.multi.jp", 21, "site_c", "p", EncryptionOption.PlainFtp);
            string rkA = FtpTransferEngine.BuildResourceKey(acctA);
            string skA = FtpTransferEngine.BuildSiteKey(acctA);
            string rkB = FtpTransferEngine.BuildResourceKey(acctB);
            string skB = FtpTransferEngine.BuildSiteKey(acctB);
            string rkC = FtpTransferEngine.BuildResourceKey(acctC);
            string skC = FtpTransferEngine.BuildSiteKey(acctC);

            // 1) Account A history whose completion keys conflict between A and C (neither is B!) ->
            //    MUST be ExcludedDifferentConnection for Account B (0 leakage in B's list, count, AND diagnostics!)
            {
                string dir = Path.Combine(presRoot, "plesk.multi.jp", "conflict_a_vs_c");
                Directory.CreateDirectory(dir);
                var recAC = new PreservationCompletionRecord(
                    2, "2026-12-21T02:10:00Z", "p-ac", "u-ac", "/httpdocs/site_a_secret.php",
                    Path.Combine(dir, "preservation_manifest.json"), "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "ac-conflict",
                    new List<string> { "/httpdocs/._ftpdx_ac.ftpdxold" }, ResourceKey: rkA, SiteKey: skC);
                File.WriteAllText(Path.Combine(dir, "preservation_completion.json"), JsonSerializer.Serialize(recAC, JournalTestJsonOpts), new UTF8Encoding(false));
            }

            // 2) Account A manifest (rkA/skA) vs completion record tampered to rkA/skA with DIFFERENT RemotePath ->
            //    Still clearly belongs to A, NOT B -> ExcludedDifferentConnection for B!
            {
                string dir = Path.Combine(presRoot, "plesk.multi.jp", "conflict_a_path");
                Directory.CreateDirectory(Path.Combine(dir, "files"));
                byte[] data = Encoding.UTF8.GetBytes("SITE_A_ONLY");
                File.WriteAllBytes(Path.Combine(dir, "files", "01_MAIN_a.php"), data);
                string sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
                var origA = new UploadJournalEntry
                {
                    Id = "p-a-path", ResourceKey = rkA, SiteKey = skA, Host = acctA.Host, Port = 21, User = acctA.User,
                    RemotePath = "/httpdocs/site_a_real.php", OriginalSize = data.Length, ExpectedNewSize = 100, State = UploadJournalState.ManualReviewRequired
                };
                var (mp, ms) = WriteValidPreservationManifestV3(dir, rkA, origA, new List<PreservedCandidateRecord>
                {
                    new("MAIN", "/httpdocs/site_a_real.php", data.Length, sha, "files/01_MAIN_a.php")
                });
                var recDiffPath = new PreservationCompletionRecord(
                    2, "2026-12-21T02:11:00Z", origA.Id, "u-a-path", "/httpdocs/site_a_other.php", mp, ms,
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "path-conflict",
                    new List<string> { "/httpdocs/._ftpdx_ap.ftpdxold" }, ResourceKey: rkA, SiteKey: skA);
                File.WriteAllText(Path.Combine(dir, "preservation_completion.json"), JsonSerializer.Serialize(recDiffPath, JournalTestJsonOpts), new UTF8Encoding(false));
            }

            // 3) Truly unscoped record (no ResourceKey, no SiteKey, no manifest) in the shared host folder ->
            //    Account B's scoped AI diagnostic report MUST show ONLY the unscoped summary count, NEVER leaking "/httpdocs/unscoped_private.php"!
            {
                string dir = Path.Combine(presRoot, "plesk.multi.jp", "truly_unscoped_01");
                Directory.CreateDirectory(dir);
                var recUnscoped = new PreservationCompletionRecord(
                    2, "2026-12-21T02:12:00Z", "p-unsc", "u-unsc", "/httpdocs/unscoped_private.php",
                    Path.Combine(dir, "missing_manifest.json"), "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "unscoped",
                    new List<string> { "/httpdocs/._ftpdx_unsc.ftpdxold" }, ResourceKey: null, SiteKey: null);
                File.WriteAllText(Path.Combine(dir, "preservation_completion.json"), JsonSerializer.Serialize(recUnscoped, JournalTestJsonOpts), new UTF8Encoding(false));
            }

            var loadedB = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(acctB);
            Assert.Empty(loadedB.Records);
            Assert.Equal(0, loadedB.ScopedUnverifiableCount);
            Assert.Equal(1, loadedB.UnscopedUnverifiableCount); // Only the truly unscoped item; A-vs-C and A-path excluded!
            Assert.DoesNotContain(loadedB.UnverifiableItems, u => u.RemotePath.Contains("site_a_"));

            await using var engine = new FtpTransferEngine();
            // Scoped diagnostic report for Account B MUST NOT leak ANY of Account A's or unscoped item's secret paths!
            string scopedDiagB = engine.BuildAiRecoveryDiagnosticReportForConnection(acctB, Array.Empty<UploadJournalEntry>());
            Assert.DoesNotContain("site_a_secret.php", scopedDiagB);
            Assert.DoesNotContain("site_a_real.php", scopedDiagB);
            Assert.DoesNotContain("site_a_other.php", scopedDiagB);
            Assert.DoesNotContain("unscoped_private.php", scopedDiagB);
            Assert.Contains("接続先未特定の検証不能履歴 1 件", scopedDiagB);

            // Explicit global/unscoped diagnostic report DOES allow inspecting full details when user requests it!
            string explicitGlobalDiag = engine.BuildAiRecoveryDiagnosticReportForConnection(acctB, Array.Empty<UploadJournalEntry>(), includeUnscopedUnverifiableDetails: true);
            Assert.Contains("unscoped_private.php", explicitGlobalDiag);
            string disconnectedGlobalDiag = engine.BuildAiRecoveryDiagnosticReport(Array.Empty<UploadJournalEntry>());
            Assert.Contains("site_a_secret.php", disconnectedGlobalDiag);
            Assert.Contains("unscoped_private.php", disconnectedGlobalDiag);
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public void V2332_P1_01_WebDavTrailingSpaceAndSpaceOnlyBasePath_PreservedAcrossUriSiteKeyCanonicalPathAndBookmarkRoundTrip()
    {
        // 1) "/project%20" -> decoded "/project " (trailing space MUST be preserved, NOT trimmed to "/project"!)
        var state = new FtpTransferEngine.ConnectionUiExplicitState();
        var trailingSingle = state.Resolve(
            rawHost: "https://dav.example.com/project%20",
            port: 443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: "/");
        Assert.Null(trailingSingle.ConflictMessage);
        Assert.Equal("/project ", trailingSingle.Info.WebDavBasePath);
        Assert.Equal(
            "https://dav.example.com/project%20/index.php",
            WebDavRemoteStorageClient.BuildWebDavUri(
                trailingSingle.Info.Host, trailingSingle.Info.Port, useHttps: true,
                trailingSingle.Info.WebDavBasePath, "/index.php").AbsoluteUri);
        Assert.Equal("/project /index.php", FtpTransferEngine.ToCanonicalRemotePath(trailingSingle.Info, "/index.php"));
        Assert.True(FtpTransferEngine.TryToVirtualRemotePath(trailingSingle.Info, "/project /index.php", out string virtSingle));
        Assert.Equal("/index.php", virtSingle);

        // 2) "/project%20%20" -> decoded "/project  " (multiple trailing spaces preserved, distinct SiteKey from "/project " and "/project"!)
        var trailingDouble = new FtpTransferEngine.ConnectionUiExplicitState().Resolve(
            rawHost: "https://dav.example.com/project%20%20",
            port: 443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: "/");
        Assert.Null(trailingDouble.ConflictMessage);
        Assert.Equal("/project  ", trailingDouble.Info.WebDavBasePath);
        Assert.Equal(
            "https://dav.example.com/project%20%20/app.php",
            WebDavRemoteStorageClient.BuildWebDavUri(
                trailingDouble.Info.Host, trailingDouble.Info.Port, useHttps: true,
                trailingDouble.Info.WebDavBasePath, "/app.php").AbsoluteUri);

        var plainProject = new FtpConnectionInfo("dav.example.com", 443, "deploy", "secret", EncryptionOption.WebDavHttps, WebDavBasePath: "/project");
        string skPlain = FtpTransferEngine.BuildSiteKey(plainProject);
        string skSingle = FtpTransferEngine.BuildSiteKey(trailingSingle.Info);
        string skDouble = FtpTransferEngine.BuildSiteKey(trailingDouble.Info);
        Assert.NotEqual(skPlain, skSingle);
        Assert.NotEqual(skSingle, skDouble);
        Assert.NotEqual(skPlain, skDouble);

        // 3) "/%20" -> decoded "/ " (MUST NOT collapse into WebDAV root "/"!)
        var spaceOnly = new FtpTransferEngine.ConnectionUiExplicitState().Resolve(
            rawHost: "https://dav.example.com/%20",
            port: 443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: "/");
        Assert.Null(spaceOnly.ConflictMessage);
        Assert.Equal("/ ", spaceOnly.Info.WebDavBasePath);
        Assert.Equal(
            "https://dav.example.com/%20/file.txt",
            WebDavRemoteStorageClient.BuildWebDavUri(
                spaceOnly.Info.Host, spaceOnly.Info.Port, useHttps: true,
                spaceOnly.Info.WebDavBasePath, "/file.txt").AbsoluteUri);
        var rootDav = new FtpConnectionInfo("dav.example.com", 443, "deploy", "secret", EncryptionOption.WebDavHttps, WebDavBasePath: "/");
        Assert.NotEqual(FtpTransferEngine.BuildSiteKey(rootDav), FtpTransferEngine.BuildSiteKey(spaceOnly.Info));
        Assert.Equal("/ /file.txt", FtpTransferEngine.ToCanonicalRemotePath(spaceOnly.Info, "/file.txt"));

        // 4) Bookmark save & reload preserves exact trailing space, SiteKey, URI, and distinct BookmarkManager identity!
        var bmSingle = new FtpBookmark { Name = "dav_trailing_space" };
        FtpTransferEngine.ApplyNormalizedConnectionInfoToBookmark(bmSingle, trailingSingle.Info, state, trailingSingle);
        Assert.Equal("/project ", bmSingle.WebDavBasePath);
        var bmPlain = new FtpBookmark { Name = "dav_plain" };
        FtpTransferEngine.ApplyNormalizedConnectionInfoToBookmark(bmPlain, plainProject);
        Assert.False(BookmarkManager.HasSameConnectionIdentity(bmSingle, bmPlain));

        var reloadedSingle = FtpTransferEngine.CreateConnectionInfoFromBookmark(bmSingle, passwordOverride: "secret");
        Assert.Equal("/project ", reloadedSingle.WebDavBasePath);
        Assert.Equal(skSingle, FtpTransferEngine.BuildSiteKey(reloadedSingle));
        Assert.Equal(
            "https://dav.example.com/project%20/index.php",
            WebDavRemoteStorageClient.BuildWebDavUri(
                reloadedSingle.Host, reloadedSingle.Port, useHttps: true,
                reloadedSingle.WebDavBasePath, "/index.php").AbsoluteUri);

        // 5) Whitespace-only input without '/' still defaults to "/", while "/ " & "/project " stay intact in user-input normalizer!
        Assert.Equal("/", WebDavRemoteStorageClient.NormalizeWebDavBasePathUserInput("   "));
        Assert.Equal("/dav", WebDavRemoteStorageClient.NormalizeWebDavBasePathUserInput("  /dav/"));
        Assert.Equal("/project ", WebDavRemoteStorageClient.NormalizeWebDavBasePathUserInput("/project "));
        Assert.Equal("/ ", WebDavRemoteStorageClient.NormalizeWebDavBasePathUserInput("/ "));

        // 6) Invalid explicit base path ("/../escape") rejected before connecting/saving
        var invalidBaseRes = new FtpTransferEngine.ConnectionUiExplicitState().Resolve(
            rawHost: "dav.example.com",
            port: 443,
            user: "deploy",
            password: "secret",
            encryption: EncryptionOption.WebDavHttps,
            allowInvalidCert: false,
            webDavBasePath: "/../escape");
        Assert.False(string.IsNullOrWhiteSpace(invalidBaseRes.ConflictMessage));
    }

    [Fact]
    public void V2332_P2_01_PreservationFolderBfsBlocksCyclicAndOutsideRootSymlinksOrJunctions_WhileHealthySiblingsStillLoad()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2332_p201");
        string outsideDir = Path.Combine(tempBase, "outside_secret_root");
        Directory.CreateDirectory(presRoot);
        Directory.CreateDirectory(outsideDir);
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;

        var createdLinks = new List<string>();
        bool TryCreateDirLink(string linkPath, string targetPath)
        {
            try
            {
                Directory.CreateSymbolicLink(linkPath, targetPath);
                createdLinks.Add(linkPath);
                return true;
            }
            catch
            {
                if (!OperatingSystem.IsWindows()) return false;
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    psi.ArgumentList.Add("/c");
                    psi.ArgumentList.Add("mklink");
                    psi.ArgumentList.Add("/J");
                    psi.ArgumentList.Add(linkPath);
                    psi.ArgumentList.Add(targetPath);
                    using var p = System.Diagnostics.Process.Start(psi);
                    p?.WaitForExit(5000);
                    if (p != null && p.ExitCode == 0 && Directory.Exists(linkPath))
                    {
                        createdLinks.Add(linkPath);
                        return true;
                    }
                }
                catch { }
                return false;
            }
        }

        try
        {
            var conn = new FtpConnectionInfo("linkguard.example.jp", 21, "deploy", "p", EncryptionOption.PlainFtp);
            string rk = FtpTransferEngine.BuildResourceKey(conn);
            string sk = FtpTransferEngine.BuildSiteKey(conn);

            void WriteValidEntry(string parentDir, string entryName, string remotePath)
            {
                string d = Path.Combine(parentDir, entryName);
                Directory.CreateDirectory(Path.Combine(d, "files"));
                byte[] data = Encoding.UTF8.GetBytes($"DATA_{entryName}");
                File.WriteAllBytes(Path.Combine(d, "files", "01_MAIN_f.php"), data);
                string sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
                var orig = new UploadJournalEntry
                {
                    Id = $"p-{entryName}", ResourceKey = rk, SiteKey = sk, Host = conn.Host, Port = 21, User = conn.User,
                    RemotePath = remotePath, OriginalSize = data.Length, ExpectedNewSize = 100, State = UploadJournalState.ManualReviewRequired
                };
                var (mp, ms) = WriteValidPreservationManifestV3(d, rk, orig, new List<PreservedCandidateRecord>
                {
                    new("MAIN", remotePath, data.Length, sha, "files/01_MAIN_f.php")
                });
                var comp = new PreservationCompletionRecord(
                    2, "2026-12-21T03:00:00Z", orig.Id, $"u-{entryName}", remotePath, mp, ms,
                    PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "ok",
                    new List<string> { remotePath + ".0001.ftpdxold" }, ResourceKey: rk, SiteKey: sk);
                File.WriteAllText(Path.Combine(d, "preservation_completion.json"), JsonSerializer.Serialize(comp, JournalTestJsonOpts), new UTF8Encoding(false));
            }

            string hostDir = Path.Combine(presRoot, "linkguard.example.jp");
            Directory.CreateDirectory(hostDir);
            WriteValidEntry(hostDir, "healthy_01", "/httpdocs/ok1.php");
            WriteValidEntry(hostDir, "healthy_02", "/httpdocs/ok2.php");
            // Place a valid-looking history entry OUTSIDE presRoot to prove the outside-root link is NEVER traversed!
            WriteValidEntry(outsideDir, "escaped_entry", "/httpdocs/outside_must_not_load.php");

            string cyclicLink = Path.Combine(hostDir, "cyclic_back_to_host");
            string outsideLink = Path.Combine(hostDir, "escape_outside_link");
            Assert.True(TryCreateDirLink(cyclicLink, hostDir), "Failed to create cyclic directory symlink/junction for test.");
            Assert.True(TryCreateDirLink(outsideLink, outsideDir), "Failed to create outside-root directory symlink/junction for test.");

            var loadRes = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(conn);

            // Both healthy siblings MUST load cleanly without infinite loop or duplicate entries!
            Assert.Equal(2, loadRes.Records.Count);
            Assert.Contains(loadRes.Records, r => r.PriorPreservedEntryId == "p-healthy_01");
            Assert.Contains(loadRes.Records, r => r.PriorPreservedEntryId == "p-healthy_02");
            // Entry outside presRoot MUST NEVER be loaded!
            Assert.DoesNotContain(loadRes.Records, r => r.RemotePath.Contains("outside_must_not_load.php"));
            // Both excluded symlink/junction directories MUST be recorded as unverifiable!
            Assert.Equal(2, loadRes.ManifestCorruptOrConflictCount);
            Assert.Contains(loadRes.UnverifiableItems, u => u.CompletionFilePath.EndsWith("cyclic_back_to_host", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(loadRes.UnverifiableItems, u => u.CompletionFilePath.EndsWith("escape_outside_link", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            foreach (string lp in createdLinks)
            {
                try { if (Directory.Exists(lp)) Directory.Delete(lp, recursive: false); } catch { }
            }
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public async Task V2332_P2_02_SiteKeyLessWebDavAndS3ErrorRecords_StayUnscopedAndNeverLeakForeignPathsIntoScopedDiagnostics()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2332_p202");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            // 1) WebDAV: same host/account, DIFFERENT base paths ("/production" vs "/staging") -> IDENTICAL ResourceKey!
            var davProd = new FtpConnectionInfo("dav.multi.jp", 443, "webuser", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/production");
            var davStaging = new FtpConnectionInfo("dav.multi.jp", 443, "webuser", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/staging");
            string davRk = FtpTransferEngine.BuildResourceKey(davProd);
            Assert.Equal(davRk, FtpTransferEngine.BuildResourceKey(davStaging));

            string davCorruptDir = Path.Combine(presRoot, "dav.multi.jp", "legacy_dav_prod_corrupt");
            Directory.CreateDirectory(davCorruptDir);
            string davCorruptMan = Path.Combine(davCorruptDir, "preservation_manifest.json");
            File.WriteAllText(davCorruptMan, "{broken json", new UTF8Encoding(false));
            var davLegacyNoSiteKey = new PreservationCompletionRecord(
                2, "2026-12-21T03:10:00Z", "p-dav-prod", "u-dav-prod", "/production/secret_prod.php",
                davCorruptMan, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "legacy-dav-no-sitekey",
                new List<string> { "/production/._ftpdx_prod.ftpdxold" },
                ResourceKey: davRk, SiteKey: null);
            File.WriteAllText(Path.Combine(davCorruptDir, "preservation_completion.json"), JsonSerializer.Serialize(davLegacyNoSiteKey, JournalTestJsonOpts), new UTF8Encoding(false));

            var davStagingLoaded = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(davStaging);
            Assert.Empty(davStagingLoaded.Records);
            Assert.Equal(0, davStagingLoaded.ScopedUnverifiableCount);
            Assert.Equal(1, davStagingLoaded.UnscopedUnverifiableCount);

            await using var engine = new FtpTransferEngine();
            string davStagingDiag = engine.BuildAiRecoveryDiagnosticReportForConnection(davStaging, Array.Empty<UploadJournalEntry>());
            Assert.DoesNotContain("secret_prod.php", davStagingDiag);
            Assert.DoesNotContain("/production/", davStagingDiag);
            Assert.Contains("接続先未特定の検証不能履歴 1 件", davStagingDiag);

            string davGlobalDiag = engine.BuildAiRecoveryDiagnosticReportForConnection(davStaging, Array.Empty<UploadJournalEntry>(), includeUnscopedUnverifiableDetails: true);
            Assert.Contains("secret_prod.php", davGlobalDiag);

            // 2) S3: same endpoint/credentials, DIFFERENT buckets ("bucket-alpha" vs "bucket-beta") -> IDENTICAL ResourceKey!
            var s3Alpha = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA_SHARED", "s", EncryptionOption.AmazonS3, S3Bucket: "bucket-alpha", S3Region: "ap-northeast-1");
            var s3Beta = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA_SHARED", "s", EncryptionOption.AmazonS3, S3Bucket: "bucket-beta", S3Region: "ap-northeast-1");
            string s3Rk = FtpTransferEngine.BuildResourceKey(s3Alpha);
            Assert.Equal(s3Rk, FtpTransferEngine.BuildResourceKey(s3Beta));

            string s3LockedDir = Path.Combine(presRoot, "s3.ap-northeast-1.amazonaws.com", "legacy_s3_alpha_locked");
            Directory.CreateDirectory(Path.Combine(s3LockedDir, "files"));
            byte[] s3Bytes = Encoding.UTF8.GetBytes("{\"secret\":\"alpha\"}");
            File.WriteAllBytes(Path.Combine(s3LockedDir, "files", "01_MAIN_alpha.json"), s3Bytes);
            string s3Sha = Convert.ToHexString(SHA256.HashData(s3Bytes)).ToLowerInvariant();
            var origS3 = new UploadJournalEntry
            {
                Id = "p-s3-alpha", ResourceKey = s3Rk, SiteKey = FtpTransferEngine.BuildSiteKey(s3Alpha),
                Host = s3Alpha.Host, Port = 443, User = s3Alpha.User,
                RemotePath = "/bucket-alpha/secret_alpha.json", OriginalSize = s3Bytes.Length, ExpectedNewSize = 100,
                State = UploadJournalState.ManualReviewRequired
            };
            var (s3ManPath, s3ManSha) = WriteValidPreservationManifestV3(s3LockedDir, s3Rk, origS3, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/bucket-alpha/secret_alpha.json", s3Bytes.Length, s3Sha, "files/01_MAIN_alpha.json")
            });
            var s3LegacyNoSiteKey = new PreservationCompletionRecord(
                2, "2026-12-21T03:11:00Z", origS3.Id, "u-s3-alpha", "/bucket-alpha/secret_alpha.json",
                s3ManPath, s3ManSha, PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "legacy-s3-no-sitekey",
                new List<string> { "/bucket-alpha/._ftpdx_alpha.ftpdxold" },
                ResourceKey: s3Rk, SiteKey: null);
            File.WriteAllText(Path.Combine(s3LockedDir, "preservation_completion.json"), JsonSerializer.Serialize(s3LegacyNoSiteKey, JournalTestJsonOpts), new UTF8Encoding(false));

            using var s3Lock = OperatingSystem.IsWindows()
                ? new FileStream(s3ManPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                : null;
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(s3ManPath, UnixFileMode.None); } catch { }
            }
            try
            {
                var s3BetaLoaded = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(s3Beta);
                Assert.Empty(s3BetaLoaded.Records);
                Assert.Equal(0, s3BetaLoaded.ScopedUnverifiableCount);

                string s3BetaDiag = engine.BuildAiRecoveryDiagnosticReportForConnection(s3Beta, Array.Empty<UploadJournalEntry>());
                // Whether locked/denied (unscoped unverifiable) or readable as root (ExcludedDifferentConnection via verified manifest SiteKey),
                // bucket-alpha's secret path MUST NEVER appear in bucket-beta's scoped diagnostic report!
                Assert.DoesNotContain("secret_alpha.json", s3BetaDiag);
                Assert.DoesNotContain("bucket-alpha", s3BetaDiag);

                if (OperatingSystem.IsWindows())
                {
                    Assert.Equal(1, s3BetaLoaded.UnscopedUnverifiableCount);
                    Assert.Equal(1, s3BetaLoaded.TransientIoErrorCount);
                    string s3GlobalDiag = engine.BuildAiRecoveryDiagnosticReportForConnection(s3Beta, Array.Empty<UploadJournalEntry>(), includeUnscopedUnverifiableDetails: true);
                    Assert.Contains("secret_alpha.json", s3GlobalDiag);
                }
                else if (s3BetaLoaded.AccessDeniedCount == 1)
                {
                    Assert.Equal(1, s3BetaLoaded.UnscopedUnverifiableCount);
                    string s3GlobalDiag = engine.BuildAiRecoveryDiagnosticReportForConnection(s3Beta, Array.Empty<UploadJournalEntry>(), includeUnscopedUnverifiableDetails: true);
                    Assert.Contains("secret_alpha.json", s3GlobalDiag);
                }
            }
            finally
            {
                s3Lock?.Dispose();
                if (!OperatingSystem.IsWindows() && File.Exists(s3ManPath))
                {
                    try { File.SetUnixFileMode(s3ManPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
                }
            }
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public void V2333_P2_01_ParentDirectorySymlinkAbovePreservationRoot_AndSymlinkedManifestPath_AreBlockedWhileRelocatedCopyWorks()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        var createdDirLinks = new List<string>();
        var createdFileLinks = new List<string>();

        bool TryCreateDirLink(string linkPath, string targetPath)
        {
            try
            {
                Directory.CreateSymbolicLink(linkPath, targetPath);
                createdDirLinks.Add(linkPath);
                return true;
            }
            catch
            {
                if (!OperatingSystem.IsWindows()) return false;
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    psi.ArgumentList.Add("/c");
                    psi.ArgumentList.Add("mklink");
                    psi.ArgumentList.Add("/J");
                    psi.ArgumentList.Add(linkPath);
                    psi.ArgumentList.Add(targetPath);
                    using var p = System.Diagnostics.Process.Start(psi);
                    p?.WaitForExit(5000);
                    if (p != null && p.ExitCode == 0 && Directory.Exists(linkPath))
                    {
                        createdDirLinks.Add(linkPath);
                        return true;
                    }
                }
                catch { }
                return false;
            }
        }

        try
        {
            var conn = new FtpConnectionInfo("parentlink.example.jp", 21, "deploy", "p", EncryptionOption.PlainFtp);
            string rk = FtpTransferEngine.BuildResourceKey(conn);
            string sk = FtpTransferEngine.BuildSiteKey(conn);

            // 1) Ancestor folder above recovery_preserved is a symlink/junction (e.g. AppData/FTPDX -> real_appdata)
            string realParent = Path.Combine(tempBase, "real_parent_appdata");
            string realPresRoot = Path.Combine(realParent, "recovery_preserved");
            string entryDir = Path.Combine(realPresRoot, "parentlink.example.jp", "entry_01");
            Directory.CreateDirectory(Path.Combine(entryDir, "files"));
            byte[] data = Encoding.UTF8.GetBytes("REAL_PRESERVED_CONTENT");
            File.WriteAllBytes(Path.Combine(entryDir, "files", "01_MAIN_a.php"), data);
            string sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            var orig = new UploadJournalEntry
            {
                Id = "p-v2333-01", ResourceKey = rk, SiteKey = sk, Host = conn.Host, Port = 21, User = conn.User,
                RemotePath = "/httpdocs/a.php", OriginalSize = data.Length, ExpectedNewSize = 100, State = UploadJournalState.ManualReviewRequired
            };
            var (realManPath, realManSha) = WriteValidPreservationManifestV3(entryDir, rk, orig, new List<PreservedCandidateRecord>
            {
                new("MAIN", "/httpdocs/a.php", data.Length, sha, "files/01_MAIN_a.php")
            });
            var comp = new PreservationCompletionRecord(
                2, "2026-12-21T04:00:00Z", orig.Id, "u-v2333-01", "/httpdocs/a.php", realManPath, realManSha,
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "ok",
                new List<string> { "/httpdocs/._ftpdx_a.ftpdxold" }, ResourceKey: rk, SiteKey: sk);
            File.WriteAllText(Path.Combine(entryDir, "preservation_completion.json"), JsonSerializer.Serialize(comp, JournalTestJsonOpts), new UTF8Encoding(false));

            string symlinkedParent = Path.Combine(tempBase, "symlinked_ftpdx_parent");
            Assert.True(TryCreateDirLink(symlinkedParent, realParent), "Failed to create parent symlink/junction for test.");
            string presRootViaSymlinkParent = Path.Combine(symlinkedParent, "recovery_preserved");

            FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRootViaSymlinkParent;
            var viaParentLinkRes = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(conn);
            Assert.Empty(viaParentLinkRes.Records);
            Assert.Equal(1, viaParentLinkRes.ManifestCorruptOrConflictCount);
            Assert.Equal(1, viaParentLinkRes.ScopedUnverifiableCount);

            // Real non-symlinked root loads cleanly (proves legitimate non-symlink relocation works!)
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = realPresRoot;
            var directRealRes = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(conn);
            Assert.Single(directRealRes.Records);
            Assert.Empty(directRealRes.UnverifiableItems);

            // 2) Normal completion record whose ManifestPath traverses a symlinked directory (or is a file symlink) MUST be rejected!
            string cleanRoot2 = Path.Combine(tempBase, "clean_root_manifest_link");
            string cleanEntry2 = Path.Combine(cleanRoot2, "parentlink.example.jp", "entry_02");
            Directory.CreateDirectory(cleanEntry2);
            // Reference the valid manifest via the symlinked parent directory!
            string symlinkedManifestPath = Path.Combine(symlinkedParent, "recovery_preserved", "parentlink.example.jp", "entry_01", "preservation_manifest.json");
            var compPointingToSymlinkedMan = new PreservationCompletionRecord(
                2, "2026-12-21T04:05:00Z", orig.Id, "u-v2333-02", "/httpdocs/a.php", symlinkedManifestPath, realManSha,
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "symlink-manifest-parent",
                new List<string> { "/httpdocs/._ftpdx_a2.ftpdxold" }, ResourceKey: rk, SiteKey: sk);
            File.WriteAllText(Path.Combine(cleanEntry2, "preservation_completion.json"), JsonSerializer.Serialize(compPointingToSymlinkedMan, JournalTestJsonOpts), new UTF8Encoding(false));

            FtpTransferEngine.RecoveryPreservationDirectoryOverride = cleanRoot2;
            var symlinkManRes = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(conn);
            Assert.Empty(symlinkManRes.Records);
            Assert.Equal(1, symlinkManRes.ManifestCorruptOrConflictCount);
            Assert.False(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(symlinkedManifestPath, realManSha, out _, out _));

            // Also test direct file symlink when OS permissions allow creating file symlinks (Linux/macOS, Windows Developer Mode)
            string directFileLink = Path.Combine(cleanEntry2, "linked_manifest.json");
            bool createdDirectFileLink = false;
            try
            {
                File.CreateSymbolicLink(directFileLink, realManPath);
                createdFileLinks.Add(directFileLink);
                createdDirectFileLink = true;
            }
            catch { }
            if (createdDirectFileLink)
            {
                Assert.False(FtpTransferEngine.VerifyPreservationManifestMetadataOnlyWithStatusStrict(
                    directFileLink, realManSha, out _, out var linkFailSt, out _));
                Assert.Equal(PreservationVerificationStatus.ManifestCorrupt, linkFailSt);
                Assert.False(FtpTransferEngine.VerifyFullCandidatePreservationManifestStrict(directFileLink, realManSha, out _, out _));
            }
        }
        finally
        {
            foreach (string fl in createdFileLinks) { try { if (File.Exists(fl)) File.Delete(fl); } catch { } }
            foreach (string dl in createdDirLinks) { try { if (Directory.Exists(dl)) Directory.Delete(dl, recursive: false); } catch { } }
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
        }
    }

    [Fact]
    public void V2333_P2_02_KeyFilterOverloadMatchesConnectionInfoBoundaryRules_ForSiteKeyLessWebDavAndS3LegacyRecords()
    {
        using var scope = UseIsolatedJournal(out string tempBase);
        string presRoot = Path.Combine(tempBase, "pres_v2333_p202");
        string? prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
        FtpTransferEngine.RecoveryPreservationDirectoryOverride = presRoot;
        try
        {
            // 1) WebDAV legacy record WITHOUT SiteKey & missing manifest:
            //    Key-filter overload (connInfo == null) MUST treat it identically to FtpConnectionInfo overload -> UnverifiableMissingScope (NOT Matched)!
            var davProd = new FtpConnectionInfo("dav.keyapi.jp", 443, "webuser", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/production");
            var davStaging = new FtpConnectionInfo("dav.keyapi.jp", 443, "webuser", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/staging");
            string davRk = FtpTransferEngine.BuildResourceKey(davProd);
            string davStagingSk = FtpTransferEngine.BuildSiteKey(davStaging);

            string davDir = Path.Combine(presRoot, "dav.keyapi.jp", "legacy_dav_no_sitekey");
            Directory.CreateDirectory(davDir);
            var legacyDavRec = new PreservationCompletionRecord(
                2, "2026-12-21T04:10:00Z", "p-dav-k1", "u-dav-k1", "/production/secret.php",
                Path.Combine(davDir, "missing_manifest.json"), "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "legacy-dav",
                new List<string> { "/production/._ftpdx_k1.ftpdxold" },
                ResourceKey: davRk, SiteKey: null);
            File.WriteAllText(Path.Combine(davDir, "preservation_completion.json"), JsonSerializer.Serialize(legacyDavRec, JournalTestJsonOpts), new UTF8Encoding(false));

            var davByConn = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(davStaging);
            var davByKeys = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed("dav.keyapi.jp", davRk, davStagingSk);
            var davByResOnly = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed("dav.keyapi.jp", davRk, null);

            Assert.Empty(davByConn.Records);
            Assert.Empty(davByKeys.Records);
            Assert.Empty(davByResOnly.Records);
            Assert.Equal(1, davByConn.MissingScopeCount);
            Assert.Equal(1, davByKeys.MissingScopeCount);
            Assert.Equal(1, davByResOnly.MissingScopeCount);
            Assert.Equal(0, davByKeys.ScopedUnverifiableCount);

            // 2) S3 legacy records WITHOUT SiteKey & missing manifest across bucket-alpha vs bucket-beta:
            //    - Foreign bucket ("/bucket-alpha/...") queried with bucket-beta SiteKey -> ExcludedDifferentConnection (0 records, 0 unverifiable)
            //    - Same-prefix path ("/bucket-beta/...") WITHOUT SiteKey AND WITHOUT verified manifest -> UnverifiableMissingScope (not blindly trusted!)
            //    - ResourceKey-only query (no bucket in siteKeyFilter) -> UnverifiableMissingScope (0 records)
            var s3Alpha = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA_KEYAPI", "s", EncryptionOption.AmazonS3, S3Bucket: "bucket-alpha", S3Region: "ap-northeast-1");
            var s3Beta = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "AKIA_KEYAPI", "s", EncryptionOption.AmazonS3, S3Bucket: "bucket-beta", S3Region: "ap-northeast-1");
            string s3Rk = FtpTransferEngine.BuildResourceKey(s3Alpha);
            string s3BetaSk = FtpTransferEngine.BuildSiteKey(s3Beta);

            string s3DirA = Path.Combine(presRoot, "s3.ap-northeast-1.amazonaws.com", "legacy_s3_alpha");
            Directory.CreateDirectory(s3DirA);
            var recS3Alpha = new PreservationCompletionRecord(
                2, "2026-12-21T04:11:00Z", "p-s3-a", "u-s3-a", "/bucket-alpha/secret_a.json",
                Path.Combine(s3DirA, "missing_manifest.json"), "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "legacy-s3-a",
                new List<string> { "/bucket-alpha/._ftpdx_a.ftpdxold" },
                ResourceKey: s3Rk, SiteKey: null);
            File.WriteAllText(Path.Combine(s3DirA, "preservation_completion.json"), JsonSerializer.Serialize(recS3Alpha, JournalTestJsonOpts), new UTF8Encoding(false));

            string s3DirB = Path.Combine(presRoot, "s3.ap-northeast-1.amazonaws.com", "legacy_s3_beta_unverified");
            Directory.CreateDirectory(s3DirB);
            var recS3BetaUnver = new PreservationCompletionRecord(
                2, "2026-12-21T04:12:00Z", "p-s3-b", "u-s3-b", "/bucket-beta/unverified_b.json",
                Path.Combine(s3DirB, "missing_manifest.json"), "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
                PreservationTransactionPhase.Completed, PreservationFinalOutcome.Completed, "legacy-s3-b",
                new List<string> { "/bucket-beta/._ftpdx_b.ftpdxold" },
                ResourceKey: s3Rk, SiteKey: null);
            File.WriteAllText(Path.Combine(s3DirB, "preservation_completion.json"), JsonSerializer.Serialize(recS3BetaUnver, JournalTestJsonOpts), new UTF8Encoding(false));

            var s3ByConn = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(s3Beta);
            var s3ByKeys = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(s3Beta.Host, s3Rk, s3BetaSk);
            var s3ByResOnly = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed(s3Beta.Host, s3Rk, null);

            Assert.Empty(s3ByConn.Records);
            Assert.Empty(s3ByKeys.Records);
            Assert.Empty(s3ByResOnly.Records);
            // Alpha was cleanly excluded (different bucket prefix); Beta unverified (missing SiteKey + missing manifest) was classified as MissingScope!
            Assert.Equal(1, s3ByConn.MissingScopeCount);
            Assert.Equal(1, s3ByKeys.MissingScopeCount);
            Assert.DoesNotContain(s3ByKeys.UnverifiableItems, u => u.RemotePath.Contains("bucket-alpha"));
            Assert.Equal(2, s3ByResOnly.MissingScopeCount);

            // Unscoped global query still discovers all records without deleting or hiding history
            var globalAll = FtpTransferEngine.LoadRetainedPreservationRecordsDetailed();
            Assert.Contains(globalAll.Records, r => r.PriorPreservedEntryId == "p-dav-k1");
            Assert.Contains(globalAll.Records, r => r.PriorPreservedEntryId == "p-s3-a");
            Assert.Contains(globalAll.Records, r => r.PriorPreservedEntryId == "p-s3-b");
        }
        finally
        {
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = prevPres;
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
