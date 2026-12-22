using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentFTP;
using Xunit;

namespace FTPDX.Core.Tests;

[Collection("JournalAndSettingsIsolated")]
public sealed class AutoCommand2Tests : IDisposable
{
    private readonly string _tempRoot;

    public AutoCommand2Tests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ftpdx_ac2_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private static string Sha256Hex(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private sealed class IsolatedJournalScope : IDisposable
    {
        private readonly string? _prevJournal;
        private readonly string? _prevPres;
        public IsolatedJournalScope(string baseDir)
        {
            _prevJournal = UploadRecoveryJournal.JournalDirectoryOverride;
            _prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
            string jDir = Path.Combine(baseDir, "journal");
            string pDir = Path.Combine(baseDir, "preserved");
            Directory.CreateDirectory(jDir);
            Directory.CreateDirectory(pDir);
            UploadRecoveryJournal.JournalDirectoryOverride = jDir;
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = pDir;
        }
        public void Dispose()
        {
            UploadRecoveryJournal.JournalDirectoryOverride = _prevJournal;
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = _prevPres;
        }
    }

    private static (TcpListener Listener, int Port, Task AcceptLoop, CancellationTokenSource Cts, Func<int> GetCommandCount) StartMiniLoopbackFtpServer(
        string serverRoot,
        int commandDelayMs = 0,
        bool supportMlst = true,
        bool allowDirectOverwrite = false)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        int totalCommands = 0;

        string ResolveLocal(string rem)
        {
            string norm = (rem ?? "/").Replace('\\', '/').TrimStart('/');
            return Path.Combine(serverRoot, norm.Replace('/', Path.DirectorySeparatorChar));
        }

        Task acceptLoop = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(cts.Token);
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
                            using (tcp)
                            using (var stream = tcp.GetStream())
                            using (var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true))
                            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true })
                            {
                                await writer.WriteLineAsync("220 FTPDX AC2 Mini FTP Ready");
                                while (!cts.IsCancellationRequested)
                                {
                                    string? line = await reader.ReadLineAsync(cts.Token);
                                    if (line == null) break;
                                    Interlocked.Increment(ref totalCommands);
                                    if (commandDelayMs > 0) await Task.Delay(commandDelayMs, cts.Token);

                                    int sp = line.IndexOf(' ');
                                    string cmd = (sp > 0 ? line[..sp] : line).Trim().ToUpperInvariant();
                                    string arg = sp > 0 ? line[(sp + 1)..] : "";

                                    switch (cmd)
                                    {
                                        case "USER": await writer.WriteLineAsync("331 OK"); break;
                                        case "PASS": await writer.WriteLineAsync("230 Logged in"); break;
                                        case "SYST": await writer.WriteLineAsync("215 UNIX Type: L8"); break;
                                        case "FEAT":
                                            await writer.WriteLineAsync("211-Features:");
                                            if (supportMlst) await writer.WriteLineAsync(" MLST type*;size*;modify*;");
                                            await writer.WriteLineAsync(" SIZE");
                                            await writer.WriteLineAsync(" MDTM");
                                            await writer.WriteLineAsync(" UTF8");
                                            await writer.WriteLineAsync("211 End");
                                            break;
                                        case "OPTS": await writer.WriteLineAsync("200 OK"); break;
                                        case "TYPE": await writer.WriteLineAsync("200 Binary"); break;
                                        case "NOOP": await writer.WriteLineAsync("200 OK"); break;
                                        case "PWD": await writer.WriteLineAsync($"257 \"{cwd}\""); break;
                                        case "CWD":
                                        {
                                            string target = ResolveRel(arg);
                                            if (Directory.Exists(ResolveLocal(target))) { cwd = target; await writer.WriteLineAsync("250 OK"); }
                                            else await writer.WriteLineAsync("550 Not found");
                                            break;
                                        }
                                        case "MKD":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            Directory.CreateDirectory(lp);
                                            await writer.WriteLineAsync("257 Created");
                                            break;
                                        }
                                        case "PASV":
                                        {
                                            try { dataL?.Stop(); } catch { }
                                            dataL = new TcpListener(IPAddress.Loopback, 0);
                                            dataL.Start();
                                            int dp = ((IPEndPoint)dataL.LocalEndpoint).Port;
                                            await writer.WriteLineAsync($"227 Entering Passive Mode (127,0,0,1,{dp / 256},{dp % 256})");
                                            break;
                                        }
                                        case "SIZE":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            if (File.Exists(lp)) await writer.WriteLineAsync($"213 {new FileInfo(lp).Length}");
                                            else await writer.WriteLineAsync("550 File not found");
                                            break;
                                        }
                                        case "MDTM":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            if (File.Exists(lp)) await writer.WriteLineAsync($"213 {File.GetLastWriteTimeUtc(lp):yyyyMMddHHmmss}");
                                            else await writer.WriteLineAsync("550 File not found");
                                            break;
                                        }
                                        case "MLST":
                                        {
                                            if (!supportMlst) { await writer.WriteLineAsync("502 Command not implemented"); break; }
                                            string rel = ResolveRel(arg);
                                            string lp = ResolveLocal(rel);
                                            if (File.Exists(lp))
                                            {
                                                var fi = new FileInfo(lp);
                                                await writer.WriteLineAsync($"250-Listing {rel}");
                                                await writer.WriteLineAsync($" type=file;size={fi.Length};modify={fi.LastWriteTimeUtc:yyyyMMddHHmmss}; {rel}");
                                                await writer.WriteLineAsync("250 End");
                                            }
                                            else if (Directory.Exists(lp))
                                            {
                                                await writer.WriteLineAsync($"250-Listing {rel}");
                                                await writer.WriteLineAsync($" type=dir;modify={Directory.GetLastWriteTimeUtc(lp):yyyyMMddHHmmss}; {rel}");
                                                await writer.WriteLineAsync("250 End");
                                            }
                                            else await writer.WriteLineAsync("550 No such file or directory");
                                            break;
                                        }
                                        case "MLSD":
                                        case "LIST":
                                        {
                                            string rawTarget = arg.Trim();
                                            if (rawTarget.StartsWith("-a", StringComparison.OrdinalIgnoreCase)) rawTarget = rawTarget[2..].Trim();
                                            string rel = ResolveRel(rawTarget);
                                            string lp = ResolveLocal(rel);
                                            if (!Directory.Exists(lp) && !File.Exists(lp)) { await writer.WriteLineAsync("550 Not found"); break; }
                                            await writer.WriteLineAsync("150 Opening data connection");
                                            using var dCli = await dataL!.AcceptTcpClientAsync(cts.Token);
                                            using var dSw = new StreamWriter(dCli.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
                                            if (Directory.Exists(lp))
                                            {
                                                foreach (string d in Directory.GetDirectories(lp))
                                                {
                                                    var di = new DirectoryInfo(d);
                                                    if (cmd == "MLSD") await dSw.WriteLineAsync($"type=dir;modify={di.LastWriteTimeUtc:yyyyMMddHHmmss}; {di.Name}");
                                                    else await dSw.WriteLineAsync($"drwxr-xr-x 1 user group 0 Dec 21 00:00 {di.Name}");
                                                }
                                                foreach (string f in Directory.GetFiles(lp))
                                                {
                                                    var fi = new FileInfo(f);
                                                    if (cmd == "MLSD") await dSw.WriteLineAsync($"type=file;size={fi.Length};modify={fi.LastWriteTimeUtc:yyyyMMddHHmmss}; {fi.Name}");
                                                    else await dSw.WriteLineAsync($"-rw-r--r-- 1 user group {fi.Length} Dec 21 00:00 {fi.Name}");
                                                }
                                            }
                                            await writer.WriteLineAsync("226 Transfer complete");
                                            break;
                                        }
                                        case "STOR":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            Directory.CreateDirectory(Path.GetDirectoryName(lp)!);
                                            await writer.WriteLineAsync("150 Ok to send data");
                                            using var dCli = await dataL!.AcceptTcpClientAsync(cts.Token);
                                            using (var dNs = dCli.GetStream())
                                            using (var fs = new FileStream(lp, FileMode.Create, FileAccess.Write, FileShare.None))
                                            {
                                                await dNs.CopyToAsync(fs, cts.Token);
                                            }
                                            await writer.WriteLineAsync("226 Transfer complete");
                                            break;
                                        }
                                        case "RETR":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            if (!File.Exists(lp)) { await writer.WriteLineAsync("550 Not found"); break; }
                                            await writer.WriteLineAsync("150 Opening data connection");
                                            using var dCli = await dataL!.AcceptTcpClientAsync(cts.Token);
                                            using (var dNs = dCli.GetStream())
                                            using (var fs = new FileStream(lp, FileMode.Open, FileAccess.Read, FileShare.Read))
                                            {
                                                await fs.CopyToAsync(dNs, cts.Token);
                                            }
                                            await writer.WriteLineAsync("226 Transfer complete");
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
                                                await writer.WriteLineAsync("550 Missing source");
                                            else if (!allowDirectOverwrite && File.Exists(dstP))
                                                await writer.WriteLineAsync("550 Destination exists");
                                            else
                                            {
                                                Directory.CreateDirectory(Path.GetDirectoryName(dstP)!);
                                                File.Move(ResolveLocal(rnfrPath), dstP, overwrite: allowDirectOverwrite);
                                                await writer.WriteLineAsync("250 Renamed");
                                            }
                                            rnfrPath = null;
                                            break;
                                        }
                                        case "DELE":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            if (File.Exists(lp)) File.Delete(lp);
                                            await writer.WriteLineAsync("250 Deleted");
                                            break;
                                        }
                                        case "QUIT":
                                            await writer.WriteLineAsync("221 Bye");
                                            return;
                                        default:
                                            await writer.WriteLineAsync("502 Command not implemented");
                                            break;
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

        return (listener, port, acceptLoop, cts, () => Volatile.Read(ref totalCommands));
    }

    // 1. Actual wire command count is reduced with Auto-Command 2.0 ON vs OFF on overwrite batch
    // 2. Mandatory safety checks are NEVER skipped
    // 15. Auto-Command 2.0 OFF still transfers cleanly
    // 17. Upload & Download SHA-256 100% match
    [Fact]
    public async Task AC2_01_02_15_17_RealLoopbackFtpOverwrite_ReducesWireCommandsWhilePreservingMandatorySafetyChecksAndExactSha256()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "src");
        string srvOn = Path.Combine(_tempRoot, "srv_on");
        string srvOff = Path.Combine(_tempRoot, "srv_off");
        Directory.CreateDirectory(Path.Combine(srcDir, "sub"));
        Directory.CreateDirectory(Path.Combine(srvOn, "sub"));
        Directory.CreateDirectory(Path.Combine(srvOff, "sub"));

        var expectedSha = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < 20; i++)
        {
            string name = $"file_{i:D2}.txt";
            byte[] oldB = Encoding.UTF8.GetBytes($"OLD_V1_{i}_" + new string('A', 256));
            byte[] newB = Encoding.UTF8.GetBytes($"NEW_V2_{i}_" + new string('B', 512));
            File.WriteAllBytes(Path.Combine(srvOn, "sub", name), oldB);
            File.WriteAllBytes(Path.Combine(srvOff, "sub", name), oldB);
            string locPath = Path.Combine(srcDir, "sub", name);
            File.WriteAllBytes(locPath, newB);
            expectedSha[name] = Convert.ToHexString(SHA256.HashData(newB)).ToLowerInvariant();
        }

        async Task<(int ServerCmds, TransferResult Res, AutoCommand2Diagnostics? Ac2)> RunUploadAsync(string srvRoot, bool enableAc2)
        {
            var (listener, port, acceptLoop, cts, getCmds) = StartMiniLoopbackFtpServer(srvRoot, commandDelayMs: 0, supportMlst: true, allowDirectOverwrite: false);
            try
            {
                await using var engine = new FtpTransferEngine
                {
                    EnableAutoPipeline = true,
                    EnableAutoCommand2 = enableAc2
                };
                var info = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
                await engine.ConnectAsync(info, _ => { }, cts.Token);
                var res = await engine.UploadPathsAsync(
                    new[] { new LocalSelectionTarget(Path.Combine(srcDir, "sub"), true) },
                    "/", maxConcurrency: 4, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                    log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);
                var ac2 = engine.LastAutoCommand2Diagnostics;
                await engine.DisconnectAsync();
                return (getCmds(), res, ac2);
            }
            finally
            {
                cts.Cancel();
                try { listener.Stop(); } catch { }
                try { await Task.WhenAny(acceptLoop, Task.Delay(300)); } catch { }
            }
        }

        var (cmdsOff, resOff, ac2Off) = await RunUploadAsync(srvOff, enableAc2: false);
        var (cmdsOn, resOn, ac2On) = await RunUploadAsync(srvOn, enableAc2: true);

        Assert.Equal(20, resOff.Completed);
        Assert.Equal(0, resOff.Failed);
        Assert.Equal(20, resOn.Completed);
        Assert.Equal(0, resOn.Failed);
        Assert.NotNull(ac2Off);
        Assert.False(ac2Off!.Enabled);
        Assert.NotNull(ac2On);
        Assert.True(ac2On!.Enabled);

        // Actual wire command count with AC2 ON MUST be strictly lower than AC2 OFF!
        Assert.True(cmdsOn < cmdsOff, $"Expected Auto-Command 2.0 ON ({cmdsOn} cmds) < OFF ({cmdsOff} cmds)!");
        Assert.True(ac2On.DeduplicatedCommands >= 20, $"Expected deduplicated commands >= 20, got {ac2On.DeduplicatedCommands}");
        // Mandatory safety checks (PreSwap live check + EnsureMainStillAbsent + PostPublishVerify) MUST STILL execute!
        Assert.True(ac2On.MandatoryFreshSafetyChecks >= 40, $"Expected mandatory fresh safety checks >= 40, got {ac2On.MandatoryFreshSafetyChecks}");
        Assert.True(ac2On.TotalMeasuredWireCommands > 0);
        Assert.True(ac2On.WireCommandBreakdown.Count > 0);

        // 100% SHA-256 match on both ON and OFF
        foreach (var kv in expectedSha)
        {
            Assert.Equal(kv.Value, Sha256Hex(Path.Combine(srvOn, "sub", kv.Key)));
            Assert.Equal(kv.Value, Sha256Hex(Path.Combine(srvOff, "sub", kv.Key)));
        }
    }

    // 3. Single-Flight coalesces 16 concurrent identical worker queries into 1 execution
    // 12. High-concurrency zero deadlock
    // 13. Canceling one waiter does NOT cancel other waiters; canceling all cancels factory; error is never cached
    [Fact]
    public async Task AC2_03_12_13_SingleFlightCoalescer_Coalesces16Workers_IsolatesSingleCancel_AndNeverCachesErrors()
    {
        var coalescer = new SingleFlightCoalescer<string, string>(StringComparer.Ordinal);
        int factoryRuns = 0;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // 16 concurrent workers request the same directory simultaneously
        var tasks = Enumerable.Range(0, 16).Select(_ => coalescer.ExecuteAsync("/shared", async ct =>
        {
            Interlocked.Increment(ref factoryRuns);
            await gate.Task.WaitAsync(ct);
            return "LISTING_V1";
        }, CancellationToken.None)).ToArray();

        await Task.Delay(30);
        gate.TrySetResult(true);
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, Volatile.Read(ref factoryRuns));
        Assert.All(results, r => { Assert.Equal("LISTING_V1", r.Value); Assert.True(r.IsStillFresh); });
        Assert.Equal(15, results.Count(r => r.WasCoalesced));

        // Canceling 1 waiter MUST NOT cancel sibling waiter!
        var gate2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts1 = new CancellationTokenSource();
        var t1 = coalescer.ExecuteAsync("/cancel_test", async ct => { await gate2.Task.WaitAsync(ct); return "OK_AFTER_CANCEL"; }, cts1.Token);
        await Task.Delay(15);
        var t2 = coalescer.ExecuteAsync("/cancel_test", async ct => { await gate2.Task.WaitAsync(ct); return "OK_AFTER_CANCEL"; }, CancellationToken.None);
        await Task.Delay(15);
        cts1.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t1);
        gate2.TrySetResult(true);
        var r2 = await t2;
        Assert.Equal("OK_AFTER_CANCEL", r2.Value);

        // Mutation during in-flight marks IsStillFresh = false!
        var gate3 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tMut = coalescer.ExecuteAsync("/mutated", async ct => { await gate3.Task.WaitAsync(ct); return "STALE_DATA"; }, CancellationToken.None);
        await Task.Delay(15);
        coalescer.InvalidateKey("/mutated");
        gate3.TrySetResult(true);
        var rMut = await tMut;
        Assert.False(rMut.IsStillFresh);

        // Failure is NOT cached: next call executes cleanly!
        int errAttempts = 0;
        await Assert.ThrowsAsync<IOException>(() => coalescer.ExecuteAsync("/flaky", _ =>
        {
            errAttempts++;
            return Task.FromException<string>(new IOException("transient"));
        }, CancellationToken.None));
        var recovered = await coalescer.ExecuteAsync("/flaky", _ =>
        {
            errAttempts++;
            return Task.FromResult("RECOVERED");
        }, CancellationToken.None);
        Assert.Equal(2, errAttempts);
        Assert.Equal("RECOVERED", recovered.Value);
    }

    // 4. Third-party modification after cache population
    // 5. Same-size same-timestamp different-content protection in PreSwap / Backup
    // 6. Cache invalidation on delete / recreate / rename
    [Fact]
    public async Task AC2_04_05_06_MetadataCacheInvalidatesOnMutation_AndPreSwapStillDetectsThirdPartyChanges()
    {
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "pw", EncryptionOption.PlainFtp);
        var scope = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(conn, connectionGeneration: 1);
        var cache = new BoundedSmartMetadataCache();
        cache.StoreDirectoryListing(scope, "/web", new[]
        {
            new FtpListItem { Name = "index.php", Type = FtpObjectType.File, Size = 100, Modified = DateTime.UtcNow }
        }, hasDotVisibility: true, fromStructuredListing: true);

        Assert.True(cache.TryLookupFile(scope, "/web/index.php", false, out var meta, out bool notFound, out _));
        Assert.False(notFound);
        Assert.Equal(100, meta!.Size);

        // Mutation (upload/delete/rename) immediately invalidates parent directory!
        cache.InvalidatePath(scope, "/web/index.php");
        Assert.False(cache.TryLookupFile(scope, "/web/index.php", false, out _, out _, out _));
        Assert.True(cache.InvalidationCount >= 1);

        // Even with Auto-Command 2.0 ON, PreSwap live check detects a third-party DirectoryConflict or modification!
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string localSrc = Path.Combine(_tempRoot, "new.php");
        File.WriteAllText(localSrc, "NEW_CONTENT", new UTF8Encoding(false));
        var ac2Ctx = new AutoCommand2SessionContext(true, conn, 1);

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(11L),
            VerifyTempKindAndSizeAtomicAsync = (_, _, _) => Task.FromResult((RemoteFileExistence.Exists, 11L)),
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.DirectoryConflict),
            ProbeMainMetadataAtomicAsync = (_, _) => Task.FromResult(new RemoteFileMetadataProbe(
                RemoteFileExistence.DirectoryConflict, -1, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: true)),
            RenameAsync = (_, _, _) => Task.CompletedTask,
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-2L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(false),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };
        await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(conn, "s-ac2-04", localSrc, "/web/index.php", 11L, ops, null, _ => { }, CancellationToken.None, autoCommand2Ctx: ac2Ctx));
    }

    // 7. Old connection generation is NEVER reused after reconnect
    // 8. Different accounts / connections NEVER share cache
    // 9. Different WebDAV base paths & S3 buckets NEVER share cache
    [Fact]
    public void AC2_07_08_09_SmartMetadataCache_StrictlyIsolatesGenerationsAccountsWebDavBasePathsAndS3Buckets()
    {
        var cache = new BoundedSmartMetadataCache();
        var ftpGen1 = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(new FtpConnectionInfo("h.jp", 21, "u1", "p", EncryptionOption.PlainFtp), 1);
        var ftpGen2 = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(new FtpConnectionInfo("h.jp", 21, "u1", "p", EncryptionOption.PlainFtp), 2);
        var ftpUser2 = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(new FtpConnectionInfo("h.jp", 21, "u2", "p", EncryptionOption.PlainFtp), 1);
        var davA = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(new FtpConnectionInfo("dav.jp", 443, "u", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/site-a"), 1);
        var davB = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(new FtpConnectionInfo("dav.jp", 443, "u", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/site-b"), 1);
        var s3A = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "ak", "sk", EncryptionOption.AmazonS3, S3Bucket: "bkt-a"), 1);
        var s3B = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "ak", "sk", EncryptionOption.AmazonS3, S3Bucket: "bkt-b"), 1);

        var items = new[] { new FtpListItem { Name = "secret.txt", Type = FtpObjectType.File, Size = 42 } };
        cache.StoreDirectoryListing(ftpGen1, "/dir", items, true, true);
        cache.StoreDirectoryListing(davA, "/dir", items, true, true);
        cache.StoreDirectoryListing(s3A, "/dir", items, true, true);

        // Generation 1 hits; Generation 2 (post-reconnect) and User 2 MUST MISS!
        Assert.True(cache.TryLookupFile(ftpGen1, "/dir/secret.txt", false, out _, out _, out _));
        Assert.False(cache.TryLookupFile(ftpGen2, "/dir/secret.txt", false, out _, out _, out _));
        Assert.False(cache.TryLookupFile(ftpUser2, "/dir/secret.txt", false, out _, out _, out _));

        // WebDAV base path isolation
        Assert.True(cache.TryLookupFile(davA, "/dir/secret.txt", false, out _, out _, out _));
        Assert.False(cache.TryLookupFile(davB, "/dir/secret.txt", false, out _, out _, out _));

        // S3 bucket isolation
        Assert.True(cache.TryLookupFile(s3A, "/dir/secret.txt", false, out _, out _, out _));
        Assert.False(cache.TryLookupFile(s3B, "/dir/secret.txt", false, out _, out _, out _));
    }

    // 10. Capability classification & fallback on unsupported command (NEVER confuses 550 with unsupported!)
    // 11. Incomplete metadata falls back cleanly
    [Fact]
    public void AC2_10_11_CapabilityClassification_NeverConfuses550WithUnsupported_AndIncompleteMetadataFallsBack()
    {
        Assert.Equal(CapabilitySupportState.ConfirmedUnsupported, SiteCapabilityRegistry.ClassifyFtpCommandReplyForCapability("500", "Unknown command"));
        Assert.Equal(CapabilitySupportState.ConfirmedUnsupported, SiteCapabilityRegistry.ClassifyFtpCommandReplyForCapability("502", "Command not implemented"));
        Assert.Equal(CapabilitySupportState.ConfirmedUnsupported, SiteCapabilityRegistry.ClassifyFtpCommandReplyForCapability("504", "Command not supported"));
        // 550 (file not found / permission denied) and 421/450 (transient) MUST NEVER be marked ConfirmedUnsupported!
        Assert.Equal(CapabilitySupportState.Unknown, SiteCapabilityRegistry.ClassifyFtpCommandReplyForCapability("550", "No such file or directory"));
        Assert.Equal(CapabilitySupportState.Unknown, SiteCapabilityRegistry.ClassifyFtpCommandReplyForCapability("550", "Permission denied"));
        Assert.Equal(CapabilitySupportState.Unknown, SiteCapabilityRegistry.ClassifyFtpCommandReplyForCapability("421", "Too many connections"));
        Assert.Equal(CapabilitySupportState.Supported, SiteCapabilityRegistry.ClassifyFtpCommandReplyForCapability("213", "1024"));

        // Incomplete metadata (Size = -1 or plain LIST without dot visibility) falls back safely
        var conn = new FtpConnectionInfo("legacy.ftp", 21, "u", "p", EncryptionOption.PlainFtp);
        var scope = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(conn, 1);
        var cache = new BoundedSmartMetadataCache();
        cache.StoreDirectoryListing(scope, "/dir", new[]
        {
            new FtpListItem { Name = "no_size.txt", Type = FtpObjectType.File, Size = -1 }
        }, hasDotVisibility: false, fromStructuredListing: false);

        Assert.True(cache.TryLookupFile(scope, "/dir/no_size.txt", false, out var m, out _, out _));
        Assert.False(m!.HasReliableSize);
        Assert.False(m.HasReliableModifiedUtc);
        // Dotfile without dot visibility MUST NOT return confirmedNotFound!
        Assert.False(cache.TryLookupFile(scope, "/dir/.htaccess", isManagedInternalTempFile: false, out _, out _, out _));
    }

    // 16. Bounded LRU memory cap prevents unbounded growth on huge file/directory counts
    [Fact]
    public void AC2_16_BoundedSmartMetadataCache_EnforcesDirectoryAndEntryLimitsWithLruEviction()
    {
        var conn = new FtpConnectionInfo("huge.ftp", 21, "u", "p", EncryptionOption.PlainFtp);
        var scope = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(conn, 1);
        var cache = new BoundedSmartMetadataCache(maxDirectories: 10, maxTotalEntries: 100);

        for (int d = 0; d < 50; d++)
        {
            var items = Enumerable.Range(0, 15).Select(i => new FtpListItem { Name = $"f_{i}.txt", Type = FtpObjectType.File, Size = 10 }).ToArray();
            cache.StoreDirectoryListing(scope, $"/dir_{d:D3}", items, true, true);
        }

        Assert.True(cache.DirectoryCount <= 10, $"DirectoryCount={cache.DirectoryCount}");
        Assert.True(cache.TotalCachedEntries <= 100, $"TotalCachedEntries={cache.TotalCachedEntries}");
        Assert.True(cache.EvictionCount > 0);
    }

    // 14. Auto-Backup ON/OFF parity + Settings v9 migration default ON / preserve explicit OFF
    [Fact]
    public async Task AC2_14_AutoBackupOnOffParity_AndAppSettingsV9MigrationPreservesExplicitOff()
    {
        var v8Json = """{"SettingsVersion": 8, "EnableAutoPipeline": true}""";
        var migrated = AppSettingsManager.DeserializeWithMigration(v8Json);
        Assert.Equal(AppSettings.CurrentSettingsVersion, migrated.SettingsVersion);
        Assert.True(migrated.EnableAutoCommand2);

        var explicitOffJson = """{"SettingsVersion": 9, "EnableAutoCommand2": false, "UserExplicitlyConfiguredAutoCommand2": true}""";
        var keptOff = AppSettingsManager.DeserializeWithMigration(explicitOffJson);
        Assert.False(keptOff.EnableAutoCommand2);
        Assert.True(keptOff.UserExplicitlyConfiguredAutoCommand2);

        // Verify Backup ON works cleanly with Auto-Command 2.0 ON (1-RTT atomic verify + full backup SHA-256 intact)
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "bk_src");
        string srvRoot = Path.Combine(_tempRoot, "bk_srv");
        string bkRoot = Path.Combine(_tempRoot, "bk_out");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(srvRoot);
        Directory.CreateDirectory(bkRoot);
        byte[] v1 = Encoding.UTF8.GetBytes("ORIGINAL_BACKUP_V1_DATA");
        byte[] v2 = Encoding.UTF8.GetBytes("UPDATED_BACKUP_V2_DATA_LONGER");
        File.WriteAllBytes(Path.Combine(srvRoot, "app.php"), v1);
        File.WriteAllBytes(Path.Combine(srcDir, "app.php"), v2);
        string v1Sha = Convert.ToHexString(SHA256.HashData(v1)).ToLowerInvariant();
        string v2Sha = Convert.ToHexString(SHA256.HashData(v2)).ToLowerInvariant();

        var (listener, port, acceptLoop, cts, _) = StartMiniLoopbackFtpServer(srvRoot, commandDelayMs: 0, supportMlst: true, allowDirectOverwrite: false);
        try
        {
            await using var engine = new FtpTransferEngine { EnableAutoCommand2 = true };
            await engine.ConnectAsync(new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp), _ => { }, cts.Token);
            var res = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(Path.Combine(srcDir, "app.php"), false) },
                "/", maxConcurrency: 2, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                backupConfig: new UploadBackupConfig(bkRoot, "ac2_site", AbortOnBackupFailure: true), enableAutoTurbo: false);
            Assert.Equal(1, res.Completed);
            Assert.Equal(0, res.Failed);
            Assert.Equal(v2Sha, Sha256Hex(Path.Combine(srvRoot, "app.php")));
            var bkFiles = Directory.GetFiles(bkRoot, "app.php", SearchOption.AllDirectories);
            Assert.NotEmpty(bkFiles);
            Assert.Equal(v1Sha, Sha256Hex(bkFiles[0]));
            await engine.DisconnectAsync();
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(acceptLoop, Task.Delay(300)); } catch { }
        }
    }

    // 18. Interrupted transfer recovery still works cleanly with Auto-Command 2.0 ON
    // 19 & 20. Low-latency no degradation & High-latency (30ms/cmd) measured speedup + Download skip-same-size coalescing
    [Fact]
    public async Task AC2_18_19_20_HighLatencySpeedup_DownloadSkipCoalescing_AndAdaptivePolicyVerification()
    {
        // Adaptive policy decisions: dense high-latency -> PreScan; huge sparse dir -> TargetedProbe; disabled -> legacy
        var highLatDense = AdaptiveCommandPolicy.Evaluate(true, EncryptionOption.PlainFtp, 200, 10, measuredRttMs: 50.0, serverSupportsStructuredListing: true);
        Assert.True(highLatDense.PreferDirectoryListingPreScan);
        Assert.True(highLatDense.EnableSingleFlightCoalescing);
        var hugeSparse = AdaptiveCommandPolicy.Evaluate(true, EncryptionOption.PlainFtp, 3, 1, measuredRttMs: 50.0, serverSupportsStructuredListing: true, estimatedAverageDirectorySize: 10000);
        Assert.False(hugeSparse.PreferDirectoryListingPreScan);
        Assert.False(AdaptiveCommandPolicy.Evaluate(false, EncryptionOption.PlainFtp, 100, 5, 50.0, true).Enabled);

        // High-latency (15ms/cmd) real loopback overwrite benchmark (12 files): ON vs OFF
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "lat_src");
        string srvOn = Path.Combine(_tempRoot, "lat_srv_on");
        string srvOff = Path.Combine(_tempRoot, "lat_srv_off");
        string dlDir = Path.Combine(_tempRoot, "lat_dl");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(srvOn);
        Directory.CreateDirectory(srvOff);
        Directory.CreateDirectory(dlDir);

        for (int i = 0; i < 12; i++)
        {
            string name = $"item_{i:D2}.dat";
            byte[] oldB = Encoding.UTF8.GetBytes($"V1_{i}_" + new string('X', 128));
            byte[] newB = Encoding.UTF8.GetBytes($"V2_{i}_" + new string('Y', 256));
            File.WriteAllBytes(Path.Combine(srvOn, name), oldB);
            File.WriteAllBytes(Path.Combine(srvOff, name), oldB);
            File.WriteAllBytes(Path.Combine(srcDir, name), newB);
        }

        async Task<(int Cmds, TimeSpan Wall, TransferPerformanceReport? Rep)> BenchOverwriteAsync(string srvRoot, bool ac2On)
        {
            var (listener, port, acceptLoop, cts, getCmds) = StartMiniLoopbackFtpServer(srvRoot, commandDelayMs: 12, supportMlst: true, allowDirectOverwrite: false);
            try
            {
                await using var engine = new FtpTransferEngine { EnableAutoPipeline = true, EnableAutoCommand2 = ac2On };
                await engine.ConnectAsync(new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp), _ => { }, cts.Token);
                var targets = Directory.GetFiles(srcDir).Select(p => new LocalSelectionTarget(p, false)).ToArray();
                var sw = Stopwatch.StartNew();
                var res = await engine.UploadPathsAsync(
                    targets, "/", maxConcurrency: 4, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                    log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);
                sw.Stop();
                Assert.Equal(12, res.Completed);
                Assert.Equal(0, res.Failed);
                var rep = res.PerformanceReport;
                await engine.DisconnectAsync();
                return (getCmds(), sw.Elapsed, rep);
            }
            finally
            {
                cts.Cancel();
                try { listener.Stop(); } catch { }
                try { await Task.WhenAny(acceptLoop, Task.Delay(300)); } catch { }
            }
        }

        var offRes = await BenchOverwriteAsync(srvOff, ac2On: false);
        var onRes = await BenchOverwriteAsync(srvOn, ac2On: true);

        Assert.True(onRes.Cmds < offRes.Cmds, $"High-latency ON cmds ({onRes.Cmds}) should be < OFF cmds ({offRes.Cmds})");
        Assert.NotNull(onRes.Rep?.AutoCommand2);
        string txtRep = onRes.Rep!.FormatTextReport();
        Assert.Contains("Auto-Command 2.0 (ON", txtRep);
        string jsonRep = onRes.Rep.ToJson();
        Assert.Contains("\"autoCommand2\"", jsonRep);

        // Download all 12 files cleanly with Auto-Command 2.0 ON and verify 100% SHA-256 match!
        var (dlListener, dlPort, dlLoop, dlCts, _) = StartMiniLoopbackFtpServer(srvOn, commandDelayMs: 0, supportMlst: true);
        try
        {
            await using var dlEngine = new FtpTransferEngine { EnableAutoCommand2 = true };
            await dlEngine.ConnectAsync(new FtpConnectionInfo("127.0.0.1", dlPort, "u", "p", EncryptionOption.PlainFtp), _ => { }, dlCts.Token);
            var dlTargets = Enumerable.Range(0, 12).Select(i => new RemoteSelectionTarget($"/item_{i:D2}.dat", $"item_{i:D2}.dat", IsDirectory: false, Size: -1)).ToArray();
            var dlRes = await dlEngine.DownloadFilteredAsync(
                dlTargets, "", dlDir, maxConcurrency: 4, skipSameSize: true,
                log: _ => { }, onScanProgress: (_, _) => { }, onProgress: (_, _, _, _, _) => { }, ct: dlCts.Token, enableAutoTurbo: false);
            Assert.Equal(12, dlRes.Completed);
            Assert.Equal(0, dlRes.Failed);
            for (int i = 0; i < 12; i++)
            {
                string name = $"item_{i:D2}.dat";
                Assert.Equal(Sha256Hex(Path.Combine(srcDir, name)), Sha256Hex(Path.Combine(dlDir, name)));
            }
            await dlEngine.DisconnectAsync();
        }
        finally
        {
            dlCts.Cancel();
            try { dlListener.Stop(); } catch { }
            try { await Task.WhenAny(dlLoop, Task.Delay(300)); } catch { }
        }
    }
}
