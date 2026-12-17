using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FTPDX.Core.Tests;

[CollectionDefinition("AutoRecovery2Serial", DisableParallelization = true)]
public sealed class AutoRecovery2SerialCollection { }

[Collection("AutoRecovery2Serial")]
public sealed class AutoRecovery2Tests
{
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
    public void TransferCancellationContext_SeparatesUserCancelFromInternalTimeout()
    {
        using var userCts = new CancellationTokenSource();
        using var ctx = new TransferCancellationContext(userCts.Token);

        ctx.CancelInternal();
        Assert.False(ctx.IsUserCanceled);
        Assert.True(ctx.IsInternalCanceledOnly);
        Assert.True(ctx.EffectiveToken.IsCancellationRequested);
        Assert.False(ctx.IsUserCancellationException(new OperationCanceledException(ctx.EffectiveToken)));
        Assert.True(ctx.IsInternalCancellationException(new OperationCanceledException(ctx.EffectiveToken)));

        userCts.Cancel();
        Assert.True(ctx.IsUserCanceled);
        Assert.False(ctx.IsInternalCanceledOnly);
        Assert.True(ctx.IsUserCancellationException(new OperationCanceledException(userCts.Token)));
    }

    [Fact]
    public void CircuitBreaker_And_AutoTurboController_ThrottleAndRecover()
    {
        DateTime now = new(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);
        var cb = new RecoveryCircuitBreaker(
            failureThreshold: 3,
            baseCooldown: TimeSpan.FromSeconds(5),
            maxCooldown: TimeSpan.FromSeconds(30),
            utcNowProvider: () => now);
        var turbo = new AutoTurboConcurrencyController(
            EncryptionOption.ExplicitTls,
            totalJobs: 528,
            initialWorkersOverride: 8,
            utcNowProvider: () => now);

        Assert.Equal(RecoveryCircuitBreakerState.Closed, cb.State);
        Assert.True(cb.TryAllowRequest(out _));

        Assert.False(cb.RecordFailure(UnknownCauseKind.ConnectionReset));
        Assert.False(cb.RecordFailure(UnknownCauseKind.ReadWriteTimeout));
        Assert.True(cb.RecordFailure(UnknownCauseKind.ServerThrottle421));
        Assert.Equal(RecoveryCircuitBreakerState.Open, cb.State);
        Assert.Equal(1, cb.TripCount);

        var adj = turbo.ApplyCircuitBreakerState(cb.State, isFreshTrip: true);
        Assert.True(adj.Decreased);
        Assert.Equal(4, adj.AppliedLimit);
        Assert.Equal(0, turbo.ComputeWorkersToSpawn(500));

        now = now.AddSeconds(6);
        Assert.Equal(RecoveryCircuitBreakerState.HalfOpen, cb.State);
        Assert.True(cb.TryAllowRequest(out _));
        Assert.False(cb.TryAllowRequest(out _));

        cb.RecordSuccess();
        Assert.Equal(RecoveryCircuitBreakerState.Closed, cb.State);
        turbo.ApplyCircuitBreakerState(cb.State);
        Assert.True(turbo.ComputeWorkersToSpawn(500) > 0);
    }

    [Fact]
    public async Task RecoveryConnectionPriorityGate_PausesNormalWorkersUntilRecoveryCompletes()
    {
        var gate = new RecoveryConnectionPriorityGate();
        var turbo = new AutoTurboConcurrencyController(EncryptionOption.PlainFtp, totalJobs: 100);

        using (gate.EnterRecoveryPriority())
        {
            Assert.True(gate.IsRecoveryPriorityActive);
            turbo.SetRecoveryPriorityPaused(true);
            Assert.Equal(0, turbo.ComputeWorkersToSpawn(100));

            var waiter = gate.WaitIfRecoveryPriorityActiveAsync(CancellationToken.None);
            await Task.Delay(30);
            Assert.False(waiter.IsCompleted);
            Assert.Equal(1, gate.NormalYieldCount);

            turbo.SetRecoveryPriorityPaused(false);
        }

        Assert.False(gate.IsRecoveryPriorityActive);
        await gate.WaitIfRecoveryPriorityActiveAsync(CancellationToken.None);
        Assert.True(turbo.ComputeWorkersToSpawn(100) > 0);
    }

    [Fact]
    public async Task TimedReverification_ResolvesTransientUnknownWithoutManualReview()
    {
        using var _ = UseIsolatedJournal(out _);
        var entry = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = "ftp:example.com:21:user",
            RemotePath = "/site/index.html",
            TempRemotePath = "/site/.index.html.ftpdxtmp.abc",
            OriginalSize = 1024,
            ExpectedNewSize = 2048,
            State = UploadJournalState.DirectSwapPending,
            OwnerInstanceId = "dead-instance",
            OwnerProcessId = -1,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);

        int mainProbeCalls = 0;
        var files = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/site/index.html"] = 2048
        };

        var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (path, _, _) =>
            {
                if (path == "/site/index.html")
                {
                    int call = Interlocked.Increment(ref mainProbeCalls);
                    if (call <= 2) return Task.FromResult(RemoteFileExistence.Unknown);
                }
                return Task.FromResult(files.ContainsKey(path) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound);
            },
            GetVerifiedRemoteSizeAsync = (path, _) => Task.FromResult(files.TryGetValue(path, out var sz) ? sz : -1L),
            DeleteFileAsync = (path, _) => { files.TryRemove(path, out _); return Task.CompletedTask; },
            RenameAsync = (s, d, _) => { if (files.TryRemove(s, out var sz)) files[d] = sz; return Task.CompletedTask; },
            EnsureRemoteFileDeletedStrictAsync = (path, _, _, _) => { files.TryRemove(path, out _); return Task.CompletedTask; }
        };

        var metrics = new AutoRecovery2MetricsCollector();
        var opt = new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, MaxReverifyAttempts: 3, InitialReverifyDelayMs: 5, MaxReverifyDelayMs: 20);
        bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entry, ops, _ => { }, CancellationToken.None, opt, metrics);

        Assert.True(resolved);
        var snap = metrics.Snapshot();
        Assert.Equal(1, snap.AutoResolvedEntries);
        Assert.Equal(2, snap.TimedReverifyAttempts);
        Assert.Equal(1, snap.TimedReverifySuccesses);
        Assert.True(snap.ManualReviewAvoidedCount >= 1);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict("ftp:example.com:21:user"));
    }

    [Fact]
    public async Task StandardVsStrictMode_MainAndTempRulesAndSafetyInvariants()
    {
        using var _ = UseIsolatedJournal(out _);

        var entryStd = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = "ftp:example.com:21:user",
            RemotePath = "/new_std.dat",
            TempRemotePath = "/.new_std.dat.ftpdxtmp.1",
            OriginalSize = -1,
            ExpectedNewSize = 4096,
            State = UploadJournalState.DirectSwapPending,
            OwnerInstanceId = "dead-1",
            OwnerProcessId = -1,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entryStd);

        var fsStd = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/.new_std.dat.ftpdxtmp.1"] = 4096
        };
        bool resolvedStd = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entryStd, BuildMockOps(fsStd), _ => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
        Assert.True(resolvedStd);
        Assert.True(fsStd.ContainsKey("/new_std.dat"));
        Assert.Equal(4096, fsStd["/new_std.dat"]);
        Assert.False(fsStd.ContainsKey("/.new_std.dat.ftpdxtmp.1"));

        var entryStrict = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = "ftp:example.com:21:user",
            RemotePath = "/new_strict.dat",
            TempRemotePath = "/.new_strict.dat.ftpdxtmp.2",
            OriginalSize = -1,
            ExpectedNewSize = 4096,
            State = UploadJournalState.DirectSwapPending,
            OwnerInstanceId = "dead-2",
            OwnerProcessId = -1,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entryStrict);
        var fsStrict = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/.new_strict.dat.ftpdxtmp.2"] = 4096
        };
        bool resolvedStrict = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entryStrict, BuildMockOps(fsStrict), _ => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Strict, InitialReverifyDelayMs: 1));
        Assert.False(resolvedStrict);
        Assert.Equal(UploadJournalState.ManualReviewRequired, entryStrict.State);

        var entryDir = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = "ftp:example.com:21:user",
            RemotePath = "/dir_conflict",
            TempRemotePath = "/.dir_conflict.ftpdxtmp.3",
            OriginalSize = -1,
            ExpectedNewSize = 512,
            State = UploadJournalState.DirectSwapPending,
            OwnerInstanceId = "dead-3",
            OwnerProcessId = -1,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entryDir);
        var opsDir = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(
                p == "/dir_conflict" ? RemoteFileExistence.DirectoryConflict : RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(512L),
            DeleteFileAsync = (_, _) => Task.CompletedTask,
            RenameAsync = (_, _, _) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => Task.CompletedTask
        };
        bool resolvedDir = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entryDir, opsDir, _ => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
        Assert.False(resolvedDir);
        Assert.Equal(UploadJournalState.ManualReviewRequired, entryDir.State);
    }

    [Fact]
    public void JournalSchemaV6_MigratesLosslesslyToSchemaV7WithSha256Verification()
    {
        using var _ = UseIsolatedJournal(out _);
        var v6Entries = new List<UploadJournalEntryV6>
        {
            new()
            {
                Id = "v6-entry-001",
                ResourceKey = "ftp:host.test:21:alice",
                SiteKey = "ftp:host.test:21:alice",
                Host = "host.test",
                Port = 21,
                User = "alice",
                RemotePath = "/public_html/app.js",
                TempRemotePath = "/public_html/.app.js.ftpdxtmp.123",
                OriginalSize = 1000,
                ExpectedNewSize = 1200,
                State = UploadJournalState.TempUploaded,
                OwnerInstanceId = "old-v220-instance",
                OwnerProcessId = -1,
                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            }
        };
        var jsonOpts = new JsonSerializerOptions { WriteIndented = false };
        string entriesJson = JsonSerializer.Serialize(v6Entries, jsonOpts);
        string sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entriesJson))).ToLowerInvariant();
        var docObj = new
        {
            SchemaVersion = 6,
            Generation = 42L,
            UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
            EntriesSha256 = sha,
            Entries = v6Entries
        };
        File.WriteAllText(UploadRecoveryJournal.JournalPath, JsonSerializer.Serialize(docObj, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);

        var loaded = UploadRecoveryJournal.LoadForResourceStrict("ftp:host.test:21:alice");
        Assert.Single(loaded);
        Assert.Equal("v6-entry-001", loaded[0].Id);
        Assert.Equal(UnknownCauseKind.None, loaded[0].LastUnknownCause);
        Assert.Equal(AutoRecoveryMode.Standard, loaded[0].LastRecoveryMode);

        using var parsed = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
        Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, parsed.RootElement.GetProperty("SchemaVersion").GetInt32());
    }

    [Fact]
    public void AppSettings_MigratesFromV7ToV8PreservingExistingValues()
    {
        string v7Json = """
        {
          "SettingsVersion": 7,
          "EnableAutoTurboConcurrency": true,
          "EnableAutoPipeline": false,
          "UserExplicitlyConfiguredAutoPipeline": true,
          "DefaultWorkers": 6
        }
        """;
        var migrated = AppSettingsManager.DeserializeWithMigration(v7Json);
        Assert.Equal(AppSettings.CurrentSettingsVersion, migrated.SettingsVersion);
        Assert.False(migrated.EnableAutoPipeline);
        Assert.Equal(6, migrated.DefaultWorkers);
        Assert.Equal(AutoRecoveryMode.Standard, migrated.AutoRecoveryMode);
        Assert.True(migrated.EnableAutoRecoveryCircuitBreaker);
        Assert.True(migrated.EnableAutoReevaluateManualReview);
    }

    [Fact]
    public async Task Reproduction528Files_InterruptionAndSameProcessAutoRecovery2_ZeroFalseManualReviews()
    {
        using var _ = UseIsolatedJournal(out _);
        const int totalFiles = 528;
        const string resKey = "ftp:bench.example.jp:21:deploy";

        var remoteFs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        var transientUnknownRemaining = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var entries = new List<UploadJournalEntry>(totalFiles);

        for (int i = 0; i < totalFiles; i++)
        {
            string main = $"/web/assets/file_{i:D4}.bin";
            string tmp = $"/web/assets/.file_{i:D4}.bin.ftpdxtmp.{i:D4}";
            string old = $"/web/assets/.file_{i:D4}.bin.ftpdxold.{i:D4}";
            long origSz = 1000 + i;
            long newSz = 2000 + i;

            UploadJournalEntry entry;
            if (i < 176)
            {
                remoteFs[main] = origSz;
                remoteFs[tmp] = 500;
                entry = new UploadJournalEntry
                {
                    Id = $"e528-{i:D4}",
                    ResourceKey = resKey,
                    RemotePath = main,
                    TempRemotePath = tmp,
                    OriginalSize = origSz,
                    ExpectedNewSize = newSz,
                    State = UploadJournalState.TempUploadPending,
                    OwnerInstanceId = UploadRecoveryJournal.CurrentInstanceId,
                    OwnerProcessId = UploadRecoveryJournal.CurrentProcessId,
                    OwnerProcessStartUtcTicks = UploadRecoveryJournal.CurrentProcessStartUtcTicks,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired
                };
            }
            else if (i < 352)
            {
                remoteFs[tmp] = newSz;
                if (i < 206) transientUnknownRemaining[main] = 1;
                entry = new UploadJournalEntry
                {
                    Id = $"e528-{i:D4}",
                    ResourceKey = resKey,
                    RemotePath = main,
                    TempRemotePath = tmp,
                    OriginalSize = -1,
                    ExpectedNewSize = newSz,
                    State = UploadJournalState.DirectSwapPending,
                    OwnerInstanceId = UploadRecoveryJournal.CurrentInstanceId,
                    OwnerProcessId = UploadRecoveryJournal.CurrentProcessId,
                    OwnerProcessStartUtcTicks = UploadRecoveryJournal.CurrentProcessStartUtcTicks,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired
                };
            }
            else if (i < 440)
            {
                remoteFs[main] = newSz;
                remoteFs[old] = origSz;
                entry = new UploadJournalEntry
                {
                    Id = $"e528-{i:D4}",
                    ResourceKey = resKey,
                    RemotePath = main,
                    OldRemotePath = old,
                    OriginalSize = origSz,
                    ExpectedNewSize = newSz,
                    State = UploadJournalState.Swapped,
                    OwnerInstanceId = UploadRecoveryJournal.CurrentInstanceId,
                    OwnerProcessId = UploadRecoveryJournal.CurrentProcessId,
                    OwnerProcessStartUtcTicks = UploadRecoveryJournal.CurrentProcessStartUtcTicks,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired
                };
            }
            else if (i < 500)
            {
                remoteFs[old] = origSz;
                entry = new UploadJournalEntry
                {
                    Id = $"e528-{i:D4}",
                    ResourceKey = resKey,
                    RemotePath = main,
                    OldRemotePath = old,
                    OriginalSize = origSz,
                    ExpectedNewSize = newSz,
                    State = UploadJournalState.OldStagedConfirmed,
                    OwnerInstanceId = UploadRecoveryJournal.CurrentInstanceId,
                    OwnerProcessId = UploadRecoveryJournal.CurrentProcessId,
                    OwnerProcessStartUtcTicks = UploadRecoveryJournal.CurrentProcessStartUtcTicks,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired
                };
            }
            else
            {
                remoteFs[main] = newSz;
                remoteFs[tmp] = newSz;
                entry = new UploadJournalEntry
                {
                    Id = $"e528-{i:D4}",
                    ResourceKey = resKey,
                    RemotePath = main,
                    TempRemotePath = tmp,
                    OriginalSize = origSz,
                    ExpectedNewSize = newSz,
                    State = UploadJournalState.ManualReviewRequired,
                    OwnerInstanceId = "previous-v220-session",
                    OwnerProcessId = -1,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired
                };
            }
            entries.Add(entry);
        }

        using (UploadRecoveryJournal.BeginBatchScope())
        {
            foreach (var e in entries)
            {
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
            }
        }

        var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (path, _, _) =>
            {
                if (transientUnknownRemaining.TryGetValue(path, out int rem) && rem > 0)
                {
                    transientUnknownRemaining[path] = rem - 1;
                    return Task.FromResult(RemoteFileExistence.Unknown);
                }
                return Task.FromResult(remoteFs.ContainsKey(path) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound);
            },
            GetVerifiedRemoteSizeAsync = (path, _) => Task.FromResult(remoteFs.TryGetValue(path, out var sz) ? sz : -1L),
            DeleteFileAsync = (path, _) => { remoteFs.TryRemove(path, out _); return Task.CompletedTask; },
            RenameAsync = (src, dst, _) =>
            {
                if (remoteFs.TryRemove(src, out var sz)) remoteFs[dst] = sz;
                return Task.CompletedTask;
            },
            EnsureRemoteFileDeletedStrictAsync = (path, _, _, _) => { remoteFs.TryRemove(path, out _); return Task.CompletedTask; }
        };

        var metrics = new AutoRecovery2MetricsCollector();
        var options = new AutoRecovery2Options(
            Mode: AutoRecoveryMode.Standard,
            EnableCircuitBreaker: true,
            EnablePriorManualReviewReevaluation: true,
            MaxReverifyAttempts: 2,
            InitialReverifyDelayMs: 0,
            MaxReverifyDelayMs: 0);
        var cb = new RecoveryCircuitBreaker(failureThreshold: 50);

        int resolvedCount = 0;
        foreach (var cand in UploadRecoveryJournal.LoadForResourceStrict(resKey))
        {
            bool isPriorManual = cand.State == UploadJournalState.ManualReviewRequired;
            bool isSameProc = string.Equals(cand.OwnerInstanceId, UploadRecoveryJournal.CurrentInstanceId, StringComparison.Ordinal);
            bool claimed = UploadRecoveryJournal.TryClaimForRecoveryStrict(cand.Id, "session-reupload", allowManualReviewReevaluation: true, out var claimedEntry);
            Assert.True(claimed);
            Assert.NotNull(claimedEntry);

            bool ok = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                claimedEntry!,
                ops,
                _ => { },
                CancellationToken.None,
                options,
                metrics,
                cb,
                isPriorManualReviewReevaluation: isPriorManual,
                isSameProcessEntry: isSameProc);
            if (ok) resolvedCount++;
            else UploadRecoveryJournal.ReleaseClaimStrict(claimedEntry!.Id);
        }

        Assert.Equal(totalFiles, resolvedCount);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));

        var diag = metrics.Snapshot();
        Assert.Equal(totalFiles, diag.EvaluatedEntries);
        Assert.Equal(totalFiles, diag.AutoResolvedEntries);
        Assert.Equal(0, diag.ManualReviewEntries);
        Assert.Equal(500, diag.SameProcessRecoveredCount);
        Assert.Equal(28, diag.PriorManualReviewReevaluatedCount);
        Assert.Equal(28, diag.PriorManualReviewResolvedCount);
        Assert.Equal(30, diag.TimedReverifyAttempts);
        Assert.Equal(30, diag.TimedReverifySuccesses);

        for (int i = 0; i < totalFiles; i++)
        {
            string main = $"/web/assets/file_{i:D4}.bin";
            string tmp = $"/web/assets/.file_{i:D4}.bin.ftpdxtmp.{i:D4}";
            string old = $"/web/assets/.file_{i:D4}.bin.ftpdxold.{i:D4}";
            Assert.True(remoteFs.ContainsKey(main), $"Missing main file {main}");
            Assert.False(remoteFs.ContainsKey(tmp), $"Leftover temp file {tmp}");
            Assert.False(remoteFs.ContainsKey(old), $"Leftover old file {old}");
        }
    }

    private static FtpTransferEngine.AutoRecoveryRemoteOps BuildMockOps(ConcurrentDictionary<string, long> fs) => new()
    {
        CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
        GetVerifiedRemoteSizeAsync = (p, _) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
        DeleteFileAsync = (p, _) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
        RenameAsync = (s, d, _) => { if (fs.TryRemove(s, out var sz)) fs[d] = sz; return Task.CompletedTask; },
        EnsureRemoteFileDeletedStrictAsync = (p, _, _, _) => { fs.TryRemove(p, out _); return Task.CompletedTask; }
    };
}
