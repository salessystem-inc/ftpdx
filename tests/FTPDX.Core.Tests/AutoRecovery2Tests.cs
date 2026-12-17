using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Authentication;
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
            EncryptionOption.ExplicitFtps,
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
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "example.com|21|user";
        var entry = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = resKey,
            Host = "example.com",
            Port = 21,
            User = "user",
            RemotePath = "/site/index.html",
            TempRemotePath = "/site/.index.html.ftpdxtmp.abc",
            OriginalSize = 1024,
            ExpectedNewSize = 2048,
            State = UploadJournalState.DirectSwapPending,
            OwnerInstanceId = "dead-instance",
            OwnerProcessId = 999999,
                OwnerProcessStartUtcTicks = 1,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);
        UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

        int mainProbeCalls = 0;
        var files = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/site/index.html"] = 2048
        };

        var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (path, isInternal, ct) =>
            {
                if (path == "/site/index.html")
                {
                    int call = Interlocked.Increment(ref mainProbeCalls);
                    if (call <= 2) return Task.FromResult(RemoteFileExistence.Unknown);
                }
                return Task.FromResult(files.ContainsKey(path) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound);
            },
            GetVerifiedRemoteSizeAsync = (path, ct) => Task.FromResult(files.TryGetValue(path, out var sz) ? sz : -1L),
            DeleteFileAsync = (path, ct) => { files.TryRemove(path, out _); return Task.CompletedTask; },
            RenameAsync = (src, dst, ct) => { if (files.TryRemove(src, out var sz)) files[dst] = sz; return Task.CompletedTask; },
            EnsureRemoteFileDeletedStrictAsync = (path, desc, isInternal, ct) => { files.TryRemove(path, out _); return Task.CompletedTask; }
        };

        var metrics = new AutoRecovery2MetricsCollector();
        var opt = new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, MaxReverifyAttempts: 3, InitialReverifyDelayMs: 5, MaxReverifyDelayMs: 20);
        bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entry, ops, msg => { }, CancellationToken.None, opt, metrics);

        Assert.True(resolved);
        var snap = metrics.Snapshot();
        Assert.Equal(1, snap.AutoResolvedEntries);
        Assert.Equal(2, snap.TimedReverifyAttempts);
        Assert.Equal(1, snap.TimedReverifySuccesses);
        Assert.True(snap.ManualReviewAvoidedCount >= 1);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(resKey));
    }

    [Fact]
    public async Task StandardVsStrictMode_MainAndTempRulesAndSafetyInvariants()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "example.com|21|user";

        var entryStd = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = resKey,
            Host = "example.com",
            Port = 21,
            User = "user",
            RemotePath = "/new_std.dat",
            TempRemotePath = "/.new_std.dat.ftpdxtmp.1",
            OriginalSize = -1,
            ExpectedNewSize = 4096,
            State = UploadJournalState.DirectSwapPending,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entryStd);
        UploadRecoveryJournal.UnmarkActiveInProcess(entryStd.Id);

        var fsStd = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/.new_std.dat.ftpdxtmp.1"] = 4096
        };
        bool resolvedStd = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entryStd, BuildMockOps(fsStd), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
        Assert.True(resolvedStd);
        Assert.True(fsStd.ContainsKey("/new_std.dat"));
        Assert.Equal(4096, fsStd["/new_std.dat"]);
        Assert.False(fsStd.ContainsKey("/.new_std.dat.ftpdxtmp.1"));

        var entryStrict = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = resKey,
            Host = "example.com",
            Port = 21,
            User = "user",
            RemotePath = "/new_strict.dat",
            TempRemotePath = "/.new_strict.dat.ftpdxtmp.2",
            OriginalSize = -1,
            ExpectedNewSize = 4096,
            State = UploadJournalState.DirectSwapPending,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entryStrict);
        UploadRecoveryJournal.UnmarkActiveInProcess(entryStrict.Id);

        var fsStrict = new ConcurrentDictionary<string, long>(StringComparer.Ordinal)
        {
            ["/.new_strict.dat.ftpdxtmp.2"] = 4096
        };
        bool resolvedStrict = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entryStrict, BuildMockOps(fsStrict), msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Strict, InitialReverifyDelayMs: 1));
        Assert.False(resolvedStrict);
        Assert.Equal(UploadJournalState.ManualReviewRequired, entryStrict.State);

        var entryDir = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            ResourceKey = resKey,
            Host = "example.com",
            Port = 21,
            User = "user",
            RemotePath = "/dir_conflict",
            TempRemotePath = "/.dir_conflict.ftpdxtmp.3",
            OriginalSize = -1,
            ExpectedNewSize = 512,
            State = UploadJournalState.DirectSwapPending,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(entryDir);
        UploadRecoveryJournal.UnmarkActiveInProcess(entryDir.Id);

        var opsDir = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (path, isInternal, ct) => Task.FromResult(
                path == "/dir_conflict" ? RemoteFileExistence.DirectoryConflict : RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (path, ct) => Task.FromResult(512L),
            DeleteFileAsync = (path, ct) => Task.CompletedTask,
            RenameAsync = (src, dst, ct) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (path, desc, isInternal, ct) => Task.CompletedTask
        };
        bool resolvedDir = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            entryDir, opsDir, msg => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1));
        Assert.False(resolvedDir);
        Assert.Equal(UploadJournalState.ManualReviewRequired, entryDir.State);
    }

    [Fact]
    public void JournalSchemaV6_MigratesLosslesslyToSchemaV7WithSha256Verification()
    {
        using var scope = UseIsolatedJournal(out _);
        const string resKey = "host.test|21|alice";
        var v6Entries = new List<UploadJournalEntryV6>
        {
            new()
            {
                Id = "v6-entry-001",
                ResourceKey = resKey,
                SiteKey = "host.test|21|alice|0",
                Host = "host.test",
                Port = 21,
                User = "alice",
                RemotePath = "/public_html/app.js",
                TempRemotePath = "/public_html/.app.js.ftpdxtmp.123",
                OriginalSize = 1000,
                ExpectedNewSize = 1200,
                State = UploadJournalState.TempUploaded,
                OwnerInstanceId = "old-v220-instance",
                OwnerProcessId = 999999,
                OwnerProcessStartUtcTicks = 1,
                UpdatedAtUtc = "2026-12-17T00:00:00Z",
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            }
        };
        string sha = UploadRecoveryJournal.ComputeEntriesSha256(v6Entries);
        string v6Json = JsonSerializer.Serialize(new
        {
            SchemaVersion = 6,
            Generation = 42L,
            UpdatedAtUtc = "2026-12-17T00:00:00Z",
            EntriesSha256 = sha,
            Entries = v6Entries
        }, JournalTestJsonOpts);
        File.WriteAllText(UploadRecoveryJournal.JournalPath, v6Json, new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "42", new UTF8Encoding(false));

        var loaded = UploadRecoveryJournal.LoadForResourceStrict(resKey);
        Assert.Single(loaded);
        Assert.Equal("v6-entry-001", loaded[0].Id);
        Assert.Equal(UnknownCauseKind.None, loaded[0].LastUnknownCause);
        Assert.Equal(AutoRecoveryMode.Standard, loaded[0].LastRecoveryMode);

        using var parsed = JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
        Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, parsed.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal(43L, parsed.RootElement.GetProperty("Generation").GetInt64());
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
        using var scope = UseIsolatedJournal(out _);
        const int totalFiles = 528;
        const string resKey = "bench.example.jp|21|deploy";

        var remoteFs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        var transientUnknownRemaining = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        // 1) Seed 28 prior-session v2.2.0 SchemaVersion=6 ManualReviewRequired entries on disk (indices 500..527)
        var priorV6Entries = new List<UploadJournalEntryV6>();
        for (int i = 500; i < totalFiles; i++)
        {
            string main = $"/web/assets/file_{i:D4}.bin";
            string tmp = $"/web/assets/.file_{i:D4}.bin.ftpdxtmp.{i:D4}";
            long origSz = 1000 + i;
            long newSz = 2000 + i;
            remoteFs[main] = newSz;
            remoteFs[tmp] = newSz;
            priorV6Entries.Add(new UploadJournalEntryV6
            {
                Id = $"e528-{i:D4}",
                ResourceKey = resKey,
                SiteKey = "bench.example.jp|21|deploy|0",
                Host = "bench.example.jp",
                Port = 21,
                User = "deploy",
                RemotePath = main,
                TempRemotePath = tmp,
                OriginalSize = origSz,
                ExpectedNewSize = newSz,
                State = UploadJournalState.ManualReviewRequired,
                OwnerInstanceId = "previous-v220-session",
                OwnerProcessId = 999999,
                OwnerProcessStartUtcTicks = 1,
                UpdatedAtUtc = "2026-12-17T00:00:00Z",
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            });
        }
        string priorJson = JsonSerializer.Serialize(new
        {
            SchemaVersion = 6,
            Generation = 10L,
            UpdatedAtUtc = "2026-12-17T00:00:00Z",
            EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(priorV6Entries),
            Entries = priorV6Entries
        }, JournalTestJsonOpts);
        File.WriteAllText(UploadRecoveryJournal.JournalPath, priorJson, new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "10", new UTF8Encoding(false));

        // 2) Register 500 same-process interrupted entries across mixed states via WAL 3.0 batch scope (indices 0..499)
        var sameProcEntries = new List<UploadJournalEntry>(500);
        for (int i = 0; i < 500; i++)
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
                    Host = "bench.example.jp",
                    Port = 21,
                    User = "deploy",
                    RemotePath = main,
                    TempRemotePath = tmp,
                    OriginalSize = origSz,
                    ExpectedNewSize = newSz,
                    State = UploadJournalState.TempUploadPending,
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
                    Host = "bench.example.jp",
                    Port = 21,
                    User = "deploy",
                    RemotePath = main,
                    TempRemotePath = tmp,
                    OriginalSize = -1,
                    ExpectedNewSize = newSz,
                    State = UploadJournalState.DirectSwapPending,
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
                    Host = "bench.example.jp",
                    Port = 21,
                    User = "deploy",
                    RemotePath = main,
                    OldRemotePath = old,
                    OriginalSize = origSz,
                    ExpectedNewSize = newSz,
                    State = UploadJournalState.Swapped,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired
                };
            }
            else
            {
                remoteFs[old] = origSz;
                entry = new UploadJournalEntry
                {
                    Id = $"e528-{i:D4}",
                    ResourceKey = resKey,
                    Host = "bench.example.jp",
                    Port = 21,
                    User = "deploy",
                    RemotePath = main,
                    OldRemotePath = old,
                    OriginalSize = origSz,
                    ExpectedNewSize = newSz,
                    State = UploadJournalState.OldStagedConfirmed,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired
                };
            }
            sameProcEntries.Add(entry);
        }

        using (UploadRecoveryJournal.BeginBatchScope())
        {
            foreach (var e in sameProcEntries)
            {
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
            }
        }

        var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (path, isInternal, ct) =>
            {
                if (transientUnknownRemaining.TryGetValue(path, out int rem) && rem > 0)
                {
                    transientUnknownRemaining[path] = rem - 1;
                    return Task.FromResult(RemoteFileExistence.Unknown);
                }
                return Task.FromResult(remoteFs.ContainsKey(path) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound);
            },
            GetVerifiedRemoteSizeAsync = (path, ct) => Task.FromResult(remoteFs.TryGetValue(path, out var sz) ? sz : -1L),
            DeleteFileAsync = (path, ct) => { remoteFs.TryRemove(path, out _); return Task.CompletedTask; },
            RenameAsync = (src, dst, ct) =>
            {
                if (remoteFs.TryRemove(src, out var sz)) remoteFs[dst] = sz;
                return Task.CompletedTask;
            },
            EnsureRemoteFileDeletedStrictAsync = (path, desc, isInternal, ct) => { remoteFs.TryRemove(path, out _); return Task.CompletedTask; }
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
        var allCandidates = UploadRecoveryJournal.LoadForResourceStrict(resKey);
        Assert.Equal(totalFiles, allCandidates.Count);

        foreach (var cand in allCandidates)
        {
            bool isPriorManual = cand.State == UploadJournalState.ManualReviewRequired;
            bool isSameProc = string.Equals(cand.OwnerInstanceId, UploadRecoveryJournal.CurrentInstanceId, StringComparison.Ordinal);
            bool claimed = UploadRecoveryJournal.TryClaimForRecoveryStrict(cand.Id, "session-reupload", allowManualReviewReevaluation: true, out var claimedEntry);
            Assert.True(claimed);
            Assert.NotNull(claimedEntry);

            bool ok = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                claimedEntry!,
                ops,
                msg => { },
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
        CheckExistsThreeStateAsync = (path, isInternal, ct) => Task.FromResult(fs.ContainsKey(path) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
        GetVerifiedRemoteSizeAsync = (path, ct) => Task.FromResult(fs.TryGetValue(path, out var sz) ? sz : -1L),
        DeleteFileAsync = (path, ct) => { fs.TryRemove(path, out _); return Task.CompletedTask; },
        RenameAsync = (src, dst, ct) => { if (fs.TryRemove(src, out var sz)) fs[dst] = sz; return Task.CompletedTask; },
        EnsureRemoteFileDeletedStrictAsync = (path, desc, isInternal, ct) => { fs.TryRemove(path, out _); return Task.CompletedTask; }
    };
}
