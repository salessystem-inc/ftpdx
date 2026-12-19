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
        Directory.CreateDirectory(localSrcRoot);
        Directory.CreateDirectory(serverRoot);
        Directory.CreateDirectory(backupRoot);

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
            var serverLeftovers = Directory.GetFiles(serverRoot, "*ftpdx*", SearchOption.AllDirectories);
            Assert.True(serverLeftovers.Length == 0,
                $"Found {serverLeftovers.Length} leftover *ftpdx* files on server: " + string.Join(", ", serverLeftovers));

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
                    LocalBackupRecoveryStatus.Failed,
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

    private static FtpTransferEngine.AutoRecoveryRemoteOps BuildMockOps(ConcurrentDictionary<string, long> fs) => new()
    {
        CheckExistsThreeStateAsync = (path, isInternal, ct) => Task.FromResult(fs.ContainsKey(path) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
        GetVerifiedRemoteSizeAsync = (path, ct) => Task.FromResult(fs.TryGetValue(path, out var sz) ? sz : -1L),
        DeleteFileAsync = (path, ct) => { fs.TryRemove(path, out _); return Task.CompletedTask; },
        RenameAsync = (src, dst, ct) => { if (fs.TryRemove(src, out var sz)) fs[dst] = sz; return Task.CompletedTask; },
        EnsureRemoteFileDeletedStrictAsync = (path, desc, isInternal, ct) => { fs.TryRemove(path, out _); return Task.CompletedTask; }
    };
}
