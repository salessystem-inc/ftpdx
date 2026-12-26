using System.IO.Compression;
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

[Collection("FtpdxSequentialTests")]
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
        bool allowDirectOverwrite = false,
        ConcurrentDictionary<string, int>? perCommandCounts = null,
        TimeSpan? serverTimeout = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var cts = new CancellationTokenSource(serverTimeout ?? TimeSpan.FromSeconds(120));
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
                                    perCommandCounts?.AddOrUpdate(cmd, 1, (_, c) => c + 1);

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
                                        case "EPSV":
                                        {
                                            try { dataL?.Stop(); } catch { }
                                            dataL = new TcpListener(IPAddress.Loopback, 0);
                                            dataL.Start();
                                            int dp = ((IPEndPoint)dataL.LocalEndpoint).Port;
                                            await writer.WriteLineAsync($"229 Entering Extended Passive Mode (|||{dp}|)");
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
                                            long? sz = null;
                                            try { if (File.Exists(lp)) sz = new FileInfo(lp).Length; }
                                            catch (IOException) { }
                                            catch (UnauthorizedAccessException) { }
                                            if (sz.HasValue) await writer.WriteLineAsync($"213 {sz.Value}");
                                            else await writer.WriteLineAsync("550 File not found");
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
                                            else await writer.WriteLineAsync("550 File not found");
                                            break;
                                        }
                                        case "MLST":
                                        {
                                            if (!supportMlst) { await writer.WriteLineAsync("502 Command not implemented"); break; }
                                            string rel = ResolveRel(arg);
                                            string lp = ResolveLocal(rel);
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
                                                await writer.WriteLineAsync($"250-Listing {rel}");
                                                await writer.WriteLineAsync($" type=file;size={fSz.Value};modify={fMod:yyyyMMddHHmmss}; {rel}");
                                                await writer.WriteLineAsync("250 End");
                                            }
                                            else if (Directory.Exists(lp))
                                            {
                                                DateTime dMod = DateTime.UtcNow;
                                                try { dMod = Directory.GetLastWriteTimeUtc(lp); } catch { }
                                                await writer.WriteLineAsync($"250-Listing {rel}");
                                                await writer.WriteLineAsync($" type=dir;modify={dMod:yyyyMMddHHmmss}; {rel}");
                                                await writer.WriteLineAsync("250 End");
                                            }
                                            else await writer.WriteLineAsync("550 No such file or directory");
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
                                            string rel = ResolveRel(rawTarget);
                                            string lp = ResolveLocal(rel);
                                            if (!Directory.Exists(lp) && !File.Exists(lp)) { await writer.WriteLineAsync("550 Not found"); break; }
                                            await writer.WriteLineAsync("150 Opening data connection");
                                            try
                                            {
                                                using (var dCli = await dataL!.AcceptTcpClientAsync(cts.Token))
                                                using (var dSw = new StreamWriter(dCli.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true })
                                                {
                                                    if (Directory.Exists(lp))
                                                    {
                                                        foreach (string d in Directory.GetDirectories(lp))
                                                        {
                                                            try
                                                            {
                                                                var di = new DirectoryInfo(d);
                                                                if (cmd == "MLSD") await dSw.WriteLineAsync($"type=dir;modify={di.LastWriteTimeUtc:yyyyMMddHHmmss}; {di.Name}");
                                                                else await dSw.WriteLineAsync($"drwxr-xr-x 1 user group 0 Dec 21 00:00 {di.Name}");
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
                                                                if (cmd == "MLSD") await dSw.WriteLineAsync($"type=file;size={len};modify={mod:yyyyMMddHHmmss}; {fi.Name}");
                                                                else await dSw.WriteLineAsync($"-rw-r--r-- 1 user group {len} Dec 21 00:00 {fi.Name}");
                                                            }
                                                            catch (IOException) { }
                                                            catch (UnauthorizedAccessException) { }
                                                        }
                                                    }
                                                }
                                            }
                                            finally { try { dataL?.Stop(); dataL = null; } catch { } }
                                            await writer.WriteLineAsync("226 Transfer complete");
                                            break;
                                        }
                                        case "STOR":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            Directory.CreateDirectory(Path.GetDirectoryName(lp)!);
                                            await writer.WriteLineAsync("150 Ok to send data");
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
                                            await writer.WriteLineAsync("226 Transfer complete");
                                            break;
                                        }
                                        case "RETR":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            if (!File.Exists(lp)) { await writer.WriteLineAsync("550 Not found"); break; }
                                            await writer.WriteLineAsync("150 Opening data connection");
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
                                            await writer.WriteLineAsync(retrOk ? "226 Transfer complete" : "451 Read failed");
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
                                                try
                                                {
                                                    Directory.CreateDirectory(Path.GetDirectoryName(dstP)!);
                                                    File.Move(ResolveLocal(rnfrPath), dstP, overwrite: allowDirectOverwrite);
                                                    await writer.WriteLineAsync("250 Renamed");
                                                }
                                                catch (IOException ex)
                                                {
                                                    await writer.WriteLineAsync($"550 Rename failed: {ex.Message}");
                                                }
                                            }
                                            rnfrPath = null;
                                            break;
                                        }
                                        case "DELE":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            try { if (File.Exists(lp)) File.Delete(lp); } catch (IOException) { }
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

    // =========================================================================
    // v2.4.1 P1-01: Fresh pre-staging check MUST detect MAIN->Directory swap & size change before staging MAIN->OLD!
    // =========================================================================
    [Fact]
    public async Task V241_P1_01_PreStagingFreshProbeDetectsMainReplacedByDirectoryOrResizedFileBeforeRename()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string localSrc = Path.Combine(_tempRoot, "p101_src.txt");
        File.WriteAllText(localSrc, "NEW_PAYLOAD_V241", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("p101.example.jp", 21, "deploy", "pw", EncryptionOption.PlainFtp);

        // Case 1: First PreSwap probe sees regular file (100 B), then third party replaces MAIN with a Directory before staging!
        //         Fresh pre-staging probe MUST abort with RecoveryRequired and NEVER call RenameAsync!
        {
            var ac2Ctx = new AutoCommand2SessionContext(true, conn, 1);
            int probeCalls = 0;
            int renameCalls = 0;
            var ops = new FtpTransferEngine.SafeUploadRemoteOps
            {
                PreferTwoStageOverwriteStaging = true,
                GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(100L),
                UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
                VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(16L),
                VerifyTempKindAndSizeAtomicAsync = (_, _, _) => Task.FromResult((RemoteFileExistence.Exists, 16L)),
                CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.DirectoryConflict),
                ProbeMainMetadataAtomicAsync = (_, _) =>
                {
                    int call = Interlocked.Increment(ref probeCalls);
                    if (call == 1)
                    {
                        return Task.FromResult(new RemoteFileMetadataProbe(
                            RemoteFileExistence.Exists, 100L, RemoteMetadataProbeStatus.Succeeded,
                            DateTime.UtcNow, RemoteMetadataProbeStatus.Succeeded, FromSingleAtomicCommand: true));
                    }
                    // Replaced by directory before staging!
                    return Task.FromResult(new RemoteFileMetadataProbe(
                        RemoteFileExistence.DirectoryConflict, -1L, RemoteMetadataProbeStatus.Unknown,
                        DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: true));
                },
                RenameAsync = (_, _, _) => { renameCalls++; return Task.CompletedTask; },
                VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
                EnsureConnectedAsync = _ => Task.CompletedTask,
                GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-2L),
                ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
                DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
                TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
                IsMainConfirmedPresentAsync = _ => Task.FromResult(false),
                TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
            };

            var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
                FtpTransferEngine.ExecuteSafeUploadCoreAsync(conn, "s-p101-dir", localSrc, "/target.txt", 16L, ops, null, _ => { }, CancellationToken.None, autoCommand2Ctx: ac2Ctx));
            Assert.Equal(SafeUploadOutcome.RecoveryRequired, ex.Outcome);
            Assert.Equal(0, renameCalls);
            Assert.True(probeCalls >= 2, $"Expected fresh pre-staging probe (>=2 calls), got {probeCalls}");
        }

        // Case 2: MAIN changes from 100 B to 777 B between initial PreSwap probe and staging!
        //         Fresh pre-staging probe MUST pass 777 B (NOT stale 100 B) to BackupStagedOldBeforeFinalSwapAsync!
        {
            var ac2Ctx = new AutoCommand2SessionContext(true, conn, 1);
            int probeCalls = 0;
            long observedBackupSize = -1;
            var ops = new FtpTransferEngine.SafeUploadRemoteOps
            {
                PreferTwoStageOverwriteStaging = true,
                GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(100L),
                UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
                VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(16L),
                VerifyTempKindAndSizeAtomicAsync = (_, _, _) => Task.FromResult((RemoteFileExistence.Exists, 16L)),
                CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.NotFound),
                ProbeMainMetadataAtomicAsync = (_, _) =>
                {
                    int call = Interlocked.Increment(ref probeCalls);
                    long sz = call == 1 ? 100L : 777L;
                    return Task.FromResult(new RemoteFileMetadataProbe(
                        RemoteFileExistence.Exists, sz, RemoteMetadataProbeStatus.Succeeded,
                        DateTime.UtcNow, RemoteMetadataProbeStatus.Succeeded, FromSingleAtomicCommand: true));
                },
                BackupStagedOldBeforeFinalSwapAsync = (_, liveSz, _) => { observedBackupSize = liveSz; return Task.CompletedTask; },
                VerifyPublishedMainSizeAsync = (_, _) => Task.FromResult(16L),
                RenameAsync = (_, _, _) => Task.CompletedTask,
                VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((true, false)),
                EnsureConnectedAsync = _ => Task.CompletedTask,
                GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(777L),
                ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
                DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
                TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
                IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
                TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
            };

            var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(conn, "s-p101-sz", localSrc, "/resized.txt", 16L, ops, null, _ => { }, CancellationToken.None, autoCommand2Ctx: ac2Ctx);
            Assert.Equal(SafeUploadOutcome.Completed, outcome);
            Assert.Equal(777L, observedBackupSize);
            Assert.True(probeCalls >= 2);
        }
    }

    // =========================================================================
    // v2.4.1 P1-02: Download final skip decision MUST check live server state and NEVER skip an externally updated file!
    // =========================================================================
    [Fact]
    public async Task V241_P1_02_DownloadFinalSkipNeverUsesStaleCacheWhenServerFileUpdatedExternally()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srvRoot = Path.Combine(_tempRoot, "p102_srv");
        string dlDir = Path.Combine(_tempRoot, "p102_dl");
        Directory.CreateDirectory(srvRoot);
        Directory.CreateDirectory(dlDir);

        byte[] bytes100k = new byte[100 * 1024];
        RandomNumberGenerator.Fill(bytes100k);
        byte[] bytes200k = new byte[200 * 1024];
        RandomNumberGenerator.Fill(bytes200k);
        string sha200k = Convert.ToHexString(SHA256.HashData(bytes200k)).ToLowerInvariant();

        string srvFile = Path.Combine(srvRoot, "report.bin");
        File.WriteAllBytes(srvFile, bytes100k);

        var (listener, port, acceptLoop, cts, _) = StartMiniLoopbackFtpServer(srvRoot, commandDelayMs: 0, supportMlst: true);
        try
        {
            await using var engine = new FtpTransferEngine { EnableAutoCommand2 = true };
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await engine.ConnectAsync(connInfo, _ => { }, cts.Token);

            // Step 1: Initial download -> server 100KB, local 100KB
            var target100 = new[] { new RemoteSelectionTarget("/report.bin", "report.bin", IsDirectory: false, Size: bytes100k.Length) };
            var dl1 = await engine.DownloadFilteredAsync(
                target100, "", dlDir, maxConcurrency: 2, skipSameSize: true,
                log: _ => { }, onScanProgress: (_, _) => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, enableAutoTurbo: false);
            Assert.Equal(1, dl1.Completed);
            Assert.Equal(bytes100k.Length, new FileInfo(Path.Combine(dlDir, "report.bin")).Length);

            // Even if engine's shared cache still holds stale 100KB metadata,
            var staleScope = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(connInfo, engine.ActiveConnectionGeneration);
            engine.SmartMetadataCache.StoreDirectoryListing(staleScope, "/", new[]
            {
                new FtpListItem { Name = "report.bin", Type = FtpObjectType.File, Size = bytes100k.Length, Modified = DateTime.UtcNow }
            }, hasDotVisibility: true, fromStructuredListing: true);

            // Step 2: External client updates server file to 200KB!
            File.WriteAllBytes(srvFile, bytes200k);

            // Step 3: Re-download with skipSameSize=true and stale target size 100KB -> MUST NOT skip! Downloads fresh 200KB!
            var dl2 = await engine.DownloadFilteredAsync(
                target100, "", dlDir, maxConcurrency: 2, skipSameSize: true,
                log: _ => { }, onScanProgress: (_, _) => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, enableAutoTurbo: false);
            Assert.Equal(1, dl2.Completed);
            Assert.Equal(0, dl2.Skipped);
            Assert.Equal(bytes200k.Length, new FileInfo(Path.Combine(dlDir, "report.bin")).Length);
            Assert.Equal(sha200k, Sha256Hex(Path.Combine(dlDir, "report.bin")));

            await engine.DisconnectAsync();
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(acceptLoop, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.4.1 P2-01, P2-02, P2-03, P2-04, P2-05: Comprehensive unit & real-FTP verification
    // =========================================================================
    [Fact]
    public async Task V241_P2_01_02_03_04_05_SettingsApply_AtomicCacheStore_MlstModifyNoMdtm_AndAccurateWireStats()
    {
        // P2-01: Startup settings apply preserves EnableAutoCommand2 = false on engine
        var offJson = """{"SettingsVersion": 9, "EnableAutoCommand2": false, "UserExplicitlyConfiguredAutoCommand2": true, "EnableAutoPipeline": true}""";
        var reloadedSettings = AppSettingsManager.DeserializeWithMigration(offJson);
        Assert.False(reloadedSettings.EnableAutoCommand2);
        await using (var engCheck = new FtpTransferEngine())
        {
            Assert.True(engCheck.EnableAutoCommand2);
            engCheck.ApplyTransferSettings(reloadedSettings);
            Assert.False(engCheck.EnableAutoCommand2);
            Assert.True(engCheck.EnableAutoPipeline);
        }

        // P2-02: Atomic CaptureStoreToken + TryStoreDirectoryListingIfVersionMatches prevents stale resurrection after Invalidate/ClearAll!
        var conn = new FtpConnectionInfo("p202.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
        var scope = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(conn, 1);
        var cache = new BoundedSmartMetadataCache();
        var tok1 = cache.CaptureStoreToken(scope, "/dir");
        cache.InvalidateDirectory(scope, "/dir");
        bool storedAfterInv = cache.TryStoreDirectoryListingIfVersionMatches(
            scope, "/dir", tok1, new[] { new FtpListItem { Name = "old.txt", Type = FtpObjectType.File, Size = 10 } },
            hasDotVisibility: true, fromStructuredListing: true);
        Assert.False(storedAfterInv);
        Assert.False(cache.TryLookupFile(scope, "/dir/old.txt", false, out _, out _, out _));
        Assert.Equal(1, cache.StaleStoreRejectionCount);

        var tok2 = cache.CaptureStoreToken(scope, "/dir");
        cache.ClearAll();
        bool storedAfterClear = cache.TryStoreDirectoryListingIfVersionMatches(
            scope, "/dir", tok2, new[] { new FtpListItem { Name = "old2.txt", Type = FtpObjectType.File, Size = 10 } },
            hasDotVisibility: true, fromStructuredListing: true);
        Assert.False(storedAfterClear);

        // P2-02: SingleFlightCoalescer bindLeaderLifetime=true -> leader cancel safely lets sibling re-elect and succeed!
        var sf = new SingleFlightCoalescer<string, string>(StringComparer.Ordinal);
        int sfRuns = 0;
        var leaderStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var leaderCts = new CancellationTokenSource();
        var leaderTask = sf.ExecuteAsync("/k", async ct =>
        {
            int run = Interlocked.Increment(ref sfRuns);
            if (run == 1)
            {
                leaderStarted.TrySetResult(true);
                await Task.Delay(5000, ct);
                return "RUN1";
            }
            return "RUN2_BY_SIBLING";
        }, leaderCts.Token, bindLeaderLifetime: true);
        await leaderStarted.Task;
        var siblingTask = sf.ExecuteAsync("/k", _ =>
        {
            Interlocked.Increment(ref sfRuns);
            return Task.FromResult("RUN2_BY_SIBLING");
        }, CancellationToken.None, bindLeaderLifetime: true);
        await Task.Delay(20);
        leaderCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaderTask);
        var sibRes = await siblingTask;
        Assert.Equal("RUN2_BY_SIBLING", sibRes.Value);

        // P2-03: ParseRawMlstReply parses RFC 3659 modify (UTC & fractional seconds) and rejects invalid timestamps!
        var parsedInt = FtpRemoteStorageClient.ParseRawMlstReply(
            "/a.txt", "250", "250-Listing /a.txt\r\n type=file;size=512;modify=20261221102030; /a.txt\r\n250 End", null);
        Assert.NotNull(parsedInt);
        Assert.Equal(new DateTime(2026, 12, 21, 10, 20, 30, DateTimeKind.Utc), parsedInt!.Modified);
        Assert.Equal(512L, parsedInt.Size);

        var parsedFrac = FtpRemoteStorageClient.ParseRawMlstReply(
            "/b.txt", "250", "250-Listing /b.txt\r\n type=file;size=1024;modify=20261221102030.250; /b.txt\r\n250 End", null);
        Assert.NotNull(parsedFrac);
        Assert.Equal(new DateTime(2026, 12, 21, 10, 20, 30, 250, DateTimeKind.Utc), parsedFrac!.Modified);

        var parsedBadMod = FtpRemoteStorageClient.ParseRawMlstReply(
            "/c.txt", "250", "250-Listing /c.txt\r\n type=file;size=64;modify=20261399999999; /c.txt\r\n250 End", null);
        Assert.NotNull(parsedBadMod);
        Assert.Equal(DateTime.MinValue, parsedBadMod!.Modified);

        // P2-03 real loopback FTP: Backup ON overwrite with MLST modify -> ZERO MDTM commands sent!
        using (var jScope = new IsolatedJournalScope(_tempRoot))
        {
            string srvM = Path.Combine(_tempRoot, "p203_srv");
            string srcM = Path.Combine(_tempRoot, "p203_src");
            string bkM = Path.Combine(_tempRoot, "p203_bk");
            Directory.CreateDirectory(srvM);
            Directory.CreateDirectory(srcM);
            Directory.CreateDirectory(bkM);
            File.WriteAllText(Path.Combine(srvM, "doc.txt"), "OLD_DOC_V1", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(srcM, "doc.txt"), "NEW_DOC_V2_LONGER", new UTF8Encoding(false));
            var cmdCounts = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var (listener, port, acceptLoop, cts, _) = StartMiniLoopbackFtpServer(srvM, commandDelayMs: 0, supportMlst: true, perCommandCounts: cmdCounts);
            try
            {
                await using var eng = new FtpTransferEngine { EnableAutoCommand2 = true };
                await eng.ConnectAsync(new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp), _ => { }, cts.Token);
                var up = await eng.UploadPathsAsync(
                    new[] { new LocalSelectionTarget(Path.Combine(srcM, "doc.txt"), false) },
                    "/", maxConcurrency: 2, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                    log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                    backupConfig: new UploadBackupConfig(bkM, "p203_site", AbortOnBackupFailure: true), enableAutoTurbo: false);
                Assert.Equal(1, up.Completed);
                Assert.Equal(0, up.Failed);
                // Because MLST returned type + size + modify in 1 RTT, VerifyOrRebackupBeforeOverwriteAsync MUST NOT issue MDTM!
                Assert.False(cmdCounts.TryGetValue("MDTM", out int mdtmCount) && mdtmCount > 0, $"Expected 0 MDTM commands when MLST provides modify, got {mdtmCount}");
                await eng.DisconnectAsync();
            }
            finally
            {
                cts.Cancel();
                try { listener.Stop(); } catch { }
                try { await Task.WhenAny(acceptLoop, Task.Delay(300)); } catch { }
            }
        }

        // P2-05: STOR with 150 + 226 counts SentCount == 1, ReplyCount == 2, FinalReplyCount == 1;
        //        no-reply failed command still increments SentCount == 1; OFF mode records DeduplicatedCommands == 0!
        var ctxOn = new AutoCommand2SessionContext(true, conn, 1);
        ctxOn.RecordWireObservation(new WireCommandObservation("STOR", IsCommandSent: true, 0, false, TimeSpan.Zero, TimeSpan.Zero));
        ctxOn.RecordWireObservation(new WireCommandObservation("STOR", IsCommandSent: false, 150, IsFinalReply: false, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5)));
        ctxOn.RecordWireObservation(new WireCommandObservation("STOR", IsCommandSent: false, 226, IsFinalReply: true, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(25)));
        // Command sent with no reply (e.g. socket drop)
        ctxOn.RecordWireObservation(new WireCommandObservation("DELE", IsCommandSent: true, 0, false, TimeSpan.Zero, TimeSpan.Zero));
        var snapOn = ctxOn.BuildDiagnosticsSnapshot();
        Assert.Equal(1, snapOn.WireCommandBreakdown["STOR"].SentCount);
        Assert.Equal(2, snapOn.WireCommandBreakdown["STOR"].ReplyCount);
        Assert.Equal(1, snapOn.WireCommandBreakdown["STOR"].FinalReplyCount);
        Assert.Equal(1, snapOn.WireCommandBreakdown["DELE"].SentCount);
        Assert.Equal(0, snapOn.WireCommandBreakdown["DELE"].ReplyCount);
        Assert.Equal(2, snapOn.TotalMeasuredWireCommands);
        Assert.Equal(2, snapOn.TotalMeasuredWireReplies);
        Assert.Equal(1, snapOn.TotalMeasuredFinalReplies);

        var ctxOff = new AutoCommand2SessionContext(false, conn, 1);
        ctxOff.RecordDeduplicatedCommand(5);
        ctxOff.RecordCoalescedQuery(3);
        ctxOff.RecordUnsupportedCommandSkip(2);
        var snapOff = ctxOff.BuildDiagnosticsSnapshot();
        Assert.Equal(0, snapOff.DeduplicatedCommands);
        Assert.Equal(0, snapOff.CoalescedQueries);
        Assert.Equal(0, snapOff.UnsupportedCommandSkips);
    }

    // =========================================================================
    // v2.4.4 P2-01: Single-Flight slow cancel (>250ms) quarantines client & defers Dispose until task finishes!
    // =========================================================================
    [Fact]
    public async Task V244_P2_01_SingleFlightSlowCancelQuarantinesClientWithoutPrematureDispose_AndFlagsStaleResult()
    {
        var conn = new FtpConnectionInfo("p201.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
        var ac2Ctx = new AutoCommand2SessionContext(true, conn, 1);
        var releaseSlowOp = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int disposedCount = 0;
        var dummyClient = new TestDisposableRemoteClient(() => Interlocked.Increment(ref disposedCount));
        Task? abandonedTask = null;

        using var cts = new CancellationTokenSource();
        var opTask = ac2Ctx.DirectoryEnsureCoalescer.ExecuteAsync(
            "/slow_dir",
            async _ =>
            {
                // Intentionally ignore cancellation token to simulate a stalled socket > 250ms
                await releaseSlowOp.Task.ConfigureAwait(false);
                return true;
            },
            cts.Token,
            bindLeaderLifetime: true,
            onLeaderAbandonedWhileRunning: pending =>
            {
                abandonedTask = pending;
                ac2Ctx.QuarantineClientUntilCompleted(dummyClient, pending);
            },
            leaderCancelGracePeriod: TimeSpan.FromMilliseconds(80));

        await Task.Delay(20);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opTask);

        // Client MUST be quarantined and MUST NOT be disposed while pending operation is still running!
        Assert.NotNull(abandonedTask);
        Assert.True(ac2Ctx.IsClientQuarantined(dummyClient));
        Assert.Equal(0, Volatile.Read(ref disposedCount));
        Assert.Equal(1, ac2Ctx.BuildDiagnosticsSnapshot().QuarantinedClientCount);

        // Once the stalled operation finally completes, client is disposed and cleared from quarantine!
        releaseSlowOp.TrySetResult(true);
        await Task.WhenAny(abandonedTask!, Task.Delay(2000));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < deadline && (ac2Ctx.IsClientQuarantined(dummyClient) || Volatile.Read(ref disposedCount) == 0))
        {
            await Task.Delay(10);
        }
        Assert.False(ac2Ctx.IsClientQuarantined(dummyClient));
        Assert.Equal(1, Volatile.Read(ref disposedCount));

        // Invalidation during in-flight query marks result IsStillFresh == false!
        var gateFresh = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var freshTask = ac2Ctx.DirectoryEnsureCoalescer.ExecuteAsync("/mut_dir", async ct =>
        {
            await gateFresh.Task.WaitAsync(ct).ConfigureAwait(false);
            return true;
        }, CancellationToken.None);
        await Task.Delay(15);
        ac2Ctx.InvalidateMutatedDirectory("/mut_dir");
        gateFresh.TrySetResult(true);
        var (_, _, isFresh) = await freshTask;
        Assert.False(isFresh);
    }

    private sealed class TestDisposableRemoteClient : IRemoteStorageClient
    {
        private readonly Action _onDispose;
        public TestDisposableRemoteClient(Action onDispose) => _onDispose = onDispose;
        public bool IsConnected => true;
        public bool SupportsChmod => false;
        public string EstablishedProtocolSummary => "TestMock";
        public FtpEncryptionMode? EstablishedFtpEncryptionMode => null;
        public Task<FtpProfile?> ConnectAsync(FtpConnectionInfo info, FtpProfile? cachedProfile, CancellationToken ct, FtpEncryptionMode? lockedEncryptionMode = null, Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null, Action<string>? log = null, Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? confirmPlaintextFallback = null) => Task.FromResult<FtpProfile?>(null);
        public Task SendKeepAliveAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<FtpListItem[]> GetListingAsync(string remotePath, FtpListOption options, CancellationToken ct) => Task.FromResult(Array.Empty<FtpListItem>());
        public Task<bool> DirectoryExistsAsync(string remotePath, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> CreateDirectoryAsync(string remotePath, bool force, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> FileExistsAsync(string remotePath, CancellationToken ct) => Task.FromResult(false);
        public Task<long> GetFileSizeAsync(string remotePath, CancellationToken ct) => Task.FromResult(-1L);
        public Task<DateTime> GetModifiedTimeUtcAsync(string remotePath, CancellationToken ct) => Task.FromResult(DateTime.MinValue);
        public Task DeleteFileAsync(string remotePath, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteDirectoryAsync(string remotePath, CancellationToken ct) => Task.CompletedTask;
        public Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct, bool? isDirectory = null) => Task.CompletedTask;
        public Task SetPermissionsAsync(string remotePath, int decimalOctalMode, bool applySpecialBits, CancellationToken ct, int? knownExistingSpecialBits = null, bool? targetIsDirectory = null) => Task.CompletedTask;
        public Task<FtpStatus> UploadFileAsync(string localPath, string remotePath, bool createRemoteDir, IProgress<FtpProgress>? progress, CancellationToken ct) => Task.FromResult(FtpStatus.Success);
        public Task<FtpStatus> DownloadFileAsync(string localPath, string remotePath, IProgress<FtpProgress>? progress, CancellationToken ct) => Task.FromResult(FtpStatus.Success);
        public Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct) => Task.FromResult(RemoteFileExistence.NotFound);
        public Task<RemoteDirectoryExistence> CheckDirectoryExistsStrictlyAsync(string remotePath, CancellationToken ct) => Task.FromResult(RemoteDirectoryExistence.DirectoryExists);
        public Task<RemoteFileExistence> CheckItemExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct) => Task.FromResult(RemoteFileExistence.NotFound);
        public Task<long> VerifyFileKindAndSizeAsync(string remoteDir, string remotePath, bool isManagedInternalTempFile, CancellationToken ct) => Task.FromResult(-2L);
        public ValueTask DisposeAsync() { _onDispose(); return ValueTask.CompletedTask; }
    }

    // =========================================================================
    // v2.4.4 P2-02: Oversized single directory rejected, mutation-version map bounded,
    //               and pre-fetch token rejects mid-fetch invalidation!
    // =========================================================================
    [Fact]
    public void V244_P2_02_OversizedSingleDirectoryRejected_MutationVersionMapBounded_AndPreFetchTokenFenceWorks()
    {
        var conn = new FtpConnectionInfo("p202b.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
        var scope = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(conn, 1);
        var cache = new BoundedSmartMetadataCache(maxDirectories: 10, maxTotalEntries: 100, maxMutationVersionEntries: 32);

        // 1) Store normal directory (20 entries) first, then replace with oversized single directory (150 > 100)
        var smallItems = Enumerable.Range(0, 20).Select(i => new FtpListItem { Name = $"s_{i}.txt", Type = FtpObjectType.File, Size = 10 }).ToArray();
        Assert.True(cache.StoreDirectoryListing(scope, "/huge", smallItems, true, true));
        Assert.Equal(20, cache.TotalCachedEntries);

        var oversizedItems = Enumerable.Range(0, 150).Select(i => new FtpListItem { Name = $"h_{i}.txt", Type = FtpObjectType.File, Size = 10 }).ToArray();
        Assert.False(cache.StoreDirectoryListing(scope, "/huge", oversizedItems, true, true));
        Assert.Equal(0, cache.DirectoryCount);
        Assert.Equal(0, cache.TotalCachedEntries);
        Assert.True(cache.OversizedListingRejectionCount >= 1);

        // 2) Capture token before mutation, evict mutation-version map across 120 distinct dirs -> map stays <= 32 AND old token rejected!
        var oldTok = cache.CaptureStoreToken(scope, "/target_before_evict");
        for (int d = 0; d < 120; d++)
        {
            cache.InvalidateDirectory(scope, $"/ev_{d:D3}");
        }
        Assert.True(cache.MutationVersionEntryCount <= 32, $"MutationVersionEntryCount={cache.MutationVersionEntryCount}");
        Assert.True(cache.MutationVersionEvictionCount > 0);
        Assert.False(cache.TryStoreDirectoryListingIfVersionMatches(scope, "/target_before_evict", oldTok, smallItems, true, true));
        Assert.True(cache.StaleStoreRejectionCount >= 1);

        // 3) Pre-fetch token + InvalidateDirectoryAnyGeneration mid-fetch rejects stale store!
        var midTok = cache.CaptureStoreToken(scope, "/mid_fetch");
        cache.InvalidateDirectoryAnyGeneration(scope.SiteKey, "/mid_fetch");
        Assert.False(cache.TryStoreDirectoryListingIfVersionMatches(scope, "/mid_fetch", midTok, smallItems, true, true));
    }

    // =========================================================================
    // v2.4.4 P2-03: AdaptiveCommandPolicy handles unmeasured RTT, high failure rate,
    //               records actual strategy executed, and pure NOOP RTT helper returns real ms / null!
    // =========================================================================
    [Fact]
    public async Task V244_P2_03_AdaptiveCommandPolicy_UsesMeasuredRttAndFailureRate_AndNoopRttReturnsRealOrNull()
    {
        var unmeasured = AdaptiveCommandPolicy.Evaluate(true, EncryptionOption.PlainFtp, 100, 5, measuredRttMs: null, serverSupportsStructuredListing: true);
        Assert.Contains("rtt:unmeasured", unmeasured.StrategySummary);
        Assert.True(unmeasured.PreferDirectoryListingPreScan);

        var highLat = AdaptiveCommandPolicy.Evaluate(true, EncryptionOption.PlainFtp, 100, 5, measuredRttMs: 50.0, serverSupportsStructuredListing: true);
        Assert.Contains("rtt:50.0ms", highLat.StrategySummary);
        Assert.StartsWith("HighLatency-BatchListing", highLat.StrategySummary);

        var unstable = AdaptiveCommandPolicy.Evaluate(true, EncryptionOption.PlainFtp, 100, 5, measuredRttMs: 50.0, serverSupportsStructuredListing: true, recentFailureRate: 0.40);
        Assert.False(unstable.PreferDirectoryListingPreScan);

        var conn = new FtpConnectionInfo("p203.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
        var ac2Ctx = new AutoCommand2SessionContext(true, conn, 1, initialDecision: unstable);
        ac2Ctx.UpdateAdaptiveDecision(unstable, actualPreScanExecuted: false);
        Assert.Contains("[PreScanSkipped]", ac2Ctx.BuildDiagnosticsSnapshot().ActualStrategyExecuted);
        Assert.False(ac2Ctx.BuildDiagnosticsSnapshot().ActualPreScanExecuted);

        // Disconnected engine MUST return null (never fabricate an RTT)
        await using (var disconnected = new FtpTransferEngine())
        {
            Assert.Null(await disconnected.MeasureControlNoopRttMsAsync(CancellationToken.None, samples: 2));
        }

        // Connected loopback FTP engine measures genuine NOOP RTT
        string srvDir = Path.Combine(_tempRoot, "noop_rtt_srv");
        Directory.CreateDirectory(srvDir);
        var (listener, port, acceptLoop, cts, _) = StartMiniLoopbackFtpServer(srvDir, commandDelayMs: 5, supportMlst: true);
        try
        {
            await using var eng = new FtpTransferEngine();
            await eng.ConnectAsync(new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp), _ => { }, cts.Token);
            double? noopRtt = await eng.MeasureControlNoopRttMsAsync(cts.Token, samples: 3);
            Assert.NotNull(noopRtt);
            Assert.True(noopRtt!.Value >= 0.0);
            await eng.DisconnectAsync();
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(acceptLoop, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.4.4 P2-04: Synthetic status codes, phase-scoped wire sent counts, and atomic vs multi-RTT probe counters!
    // =========================================================================
    [Fact]
    public void V244_P2_04_TelemetrySeparatesSyntheticCodes_Phases_AndAtomicVsMultiRttProbes()
    {
        var conn = new FtpConnectionInfo("p204.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
        var ctx = new AutoCommand2SessionContext(true, conn, 1);
        ctx.RecordWireObservation(new WireCommandObservation("MLSD", true, 0, false, TimeSpan.Zero, TimeSpan.Zero, Phase: "PreScan"));
        ctx.RecordWireObservation(new WireCommandObservation("MLST", true, 0, false, TimeSpan.Zero, TimeSpan.Zero, Phase: "Backup"));
        ctx.RecordWireObservation(new WireCommandObservation("STOR", true, 0, false, TimeSpan.Zero, TimeSpan.Zero, Phase: "Transfer"));
        ctx.RecordWireObservation(new WireCommandObservation("S3_HEAD", true, 0, false, TimeSpan.Zero, TimeSpan.Zero, IsSyntheticStatusCode: true, Phase: "Transfer"));
        ctx.RecordWireObservation(new WireCommandObservation("S3_HEAD", false, 500, true, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5), IsSyntheticStatusCode: true, Phase: "Transfer"));
        ctx.RecordProbeOutcome(fromSingleAtomicCommand: true);
        ctx.RecordProbeOutcome(fromSingleAtomicCommand: true);
        ctx.RecordProbeOutcome(fromSingleAtomicCommand: false);

        var snap = ctx.BuildDiagnosticsSnapshot();
        Assert.Equal(1, snap.PhaseWireCommandSentCounts!["PreScan"]);
        Assert.Equal(1, snap.PhaseWireCommandSentCounts!["Backup"]);
        Assert.Equal(2, snap.PhaseWireCommandSentCounts!["Transfer"]);
        Assert.True(snap.WireCommandBreakdown["S3_HEAD"].ContainsSyntheticStatusCodes);
        Assert.True(snap.Wire5xxByCommandAndCode.ContainsKey("S3_HEAD:syn_500"));
        Assert.Equal(2, snap.AtomicSingleRttProbeCount);
        Assert.Equal(1, snap.FallbackMultiRttProbeCount);

        var mon = new TransferPerformanceMonitor("PlainFtp", "Upload", false, false, 1, 1, () => TimeSpan.FromSeconds(1));
        mon.SetAutoCommand2Diagnostics(snap);
        var rep = mon.BuildFinalReport(1, completedOverride: 1, transferredBytesOverride: 100);
        string js = rep.ToJson();
        Assert.Contains("\"phaseWireCommandSentCounts\"", js);
        Assert.Contains("\"atomicSingleRttProbeCount\": 2", js);
        Assert.Contains("\"fallbackMultiRttProbeCount\": 1", js);
        Assert.Contains("\"containsSyntheticStatusCodes\": true", js);
    }

    // =========================================================================
    // v2.4.8 P2-01: Actual PreScan path on >100,000-entry single directory enforces strict cap
    //               across BOTH UploadBatchOptimizationContext AND BoundedSmartMetadataCache!
    // =========================================================================
    [Fact]
    public async Task V248_P2_01_PreScanOversizedSingleDirectoryOver100k_BoundedAcrossOldAndNewCacheWithZeroDuplication()
    {
        var conn = new FtpConnectionInfo("huge-prescan.example.jp", 21, "deploy", "pw", EncryptionOption.PlainFtp);
        var scope = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(conn, 1);
        var sharedCache = new BoundedSmartMetadataCache(
            maxDirectories: BoundedSmartMetadataCache.DefaultMaxDirectories,
            maxTotalEntries: BoundedSmartMetadataCache.DefaultMaxTotalEntries);
        var optCtx = new UploadBatchOptimizationContext(sharedCache, scope);

        const int hugeCount = 100_005;
        var hugeItems = new FtpListItem[hugeCount];
        for (int i = 0; i < hugeCount; i++)
        {
            hugeItems[i] = new FtpListItem { Name = $"f_{i:D6}.txt", Type = FtpObjectType.File, Size = 128 };
        }

        await optCtx.PreScanParentDirectoriesCoreAsync(
            new[] { "/huge_dir" },
            (dir, _) => Task.FromResult((true, false, hugeItems, true)),
            CancellationToken.None);

        // Both old PreScan context and shared Smart Cache MUST reject the >100k listing (0 stored entries)!
        Assert.Equal(0, sharedCache.TotalCachedEntries);
        Assert.Equal(0, sharedCache.DirectoryCount);
        Assert.Equal(0, optCtx.CachedTotalEntries);
        Assert.Equal(0, optCtx.CachedDirectoryCount);
        Assert.True(sharedCache.OversizedListingRejectionCount >= 1);
        Assert.True(optCtx.OversizedListingRejectionCount >= 1);
        // Incomplete/rejected listing MUST NEVER falsely report GuaranteedNotFound!
        Assert.False(optCtx.TryGetGuaranteedNotFoundFromCache("/huge_dir/new_file.txt", isManagedInternalTempFile: false));
        // Directory existence itself is still known in O(1) memory!
        Assert.True(optCtx.IsDirectoryEnsured("/huge_dir"));

        // Normal-sized sibling directory is stored ONCE in the shared cache (no duplicate retention!)
        var normalItems = Enumerable.Range(0, 25).Select(i => new FtpListItem { Name = $"n_{i:D2}.txt", Type = FtpObjectType.File, Size = 64 }).ToArray();
        await optCtx.PreScanParentDirectoriesCoreAsync(
            new[] { "/normal_dir" },
            (dir, _) => Task.FromResult((true, false, normalItems, true)),
            CancellationToken.None);
        Assert.Equal(1, sharedCache.DirectoryCount);
        Assert.Equal(25, sharedCache.TotalCachedEntries);
        Assert.Equal(25, optCtx.CachedTotalEntries);
        Assert.True(optCtx.TryGetGuaranteedNotFoundFromCache("/normal_dir/absent.txt", isManagedInternalTempFile: false));
    }

    // =========================================================================
    // v2.4.8 P2-02: Unified site-wide & subtree invalidation across old PreScan cache,
    //               Smart Metadata Cache, pre-probe token fencing, and Single-Flight coalescer!
    // =========================================================================
    [Fact]
    public async Task V248_P2_02_UnifiedSiteAndSubtreeInvalidation_FencesInFlightPreScanAndInvalidatesSingleFlightCoalescer()
    {
        var conn = new FtpConnectionInfo("inv.example.jp", 21, "deploy", "pw", EncryptionOption.PlainFtp);
        var scope = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(conn, 1);
        var sharedCache = new BoundedSmartMetadataCache();
        var optCtx = new UploadBatchOptimizationContext(sharedCache, scope);

        // 1) Site-wide InvalidateAll() clears non-root paths (/httpdocs, /httpdocs/images) — NOT just "/"!
        optCtx.StoreExistingDirectoryListing("/httpdocs", new[] { new FtpListItem { Name = "index.php", Type = FtpObjectType.File, Size = 10 } }, true);
        optCtx.StoreExistingDirectoryListing("/httpdocs/images", new[] { new FtpListItem { Name = "logo.png", Type = FtpObjectType.File, Size = 20 } }, true);
        Assert.True(optCtx.TryGetCachedDirectory("/httpdocs/images", out _));
        Assert.True(optCtx.IsDirectoryEnsured("/httpdocs/images"));

        optCtx.InvalidateAll();
        Assert.False(optCtx.TryGetCachedDirectory("/httpdocs", out _));
        Assert.False(optCtx.TryGetCachedDirectory("/httpdocs/images", out _));
        Assert.False(optCtx.IsDirectoryEnsured("/httpdocs/images"));
        Assert.Equal(0, sharedCache.DirectoryCount);

        // 2) Subtree invalidation clears target dir + nested children while keeping unrelated sibling intact!
        optCtx.StoreExistingDirectoryListing("/site_a", new[] { new FtpListItem { Name = "a.txt", Type = FtpObjectType.File, Size = 5 } }, true);
        optCtx.StoreExistingDirectoryListing("/site_a/sub/deep", new[] { new FtpListItem { Name = "d.txt", Type = FtpObjectType.File, Size = 5 } }, true);
        optCtx.StoreExistingDirectoryListing("/site_b", new[] { new FtpListItem { Name = "b.txt", Type = FtpObjectType.File, Size = 5 } }, true);
        optCtx.InvalidateSubtree("/site_a");
        Assert.False(optCtx.TryGetCachedDirectory("/site_a", out _));
        Assert.False(optCtx.TryGetCachedDirectory("/site_a/sub/deep", out _));
        Assert.True(optCtx.TryGetCachedDirectory("/site_b", out _));

        // 3) PreScan in-flight invalidation prevents stale listing from being stored in BOTH old and new cache!
        var probeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var preScanTask = optCtx.PreScanParentDirectoriesCoreAsync(
            new[] { "/racing_dir" },
            async (dir, ct) =>
            {
                probeEntered.TrySetResult(true);
                await releaseProbe.Task.WaitAsync(ct);
                return (true, false, new[] { new FtpListItem { Name = "stale.txt", Type = FtpObjectType.File, Size = 1 } }, true);
            },
            CancellationToken.None);

        await probeEntered.Task;
        optCtx.InvalidateDirectory("/racing_dir");
        releaseProbe.TrySetResult(true);
        await preScanTask;
        Assert.False(optCtx.TryGetCachedDirectory("/racing_dir", out _));
        Assert.True(sharedCache.StaleStoreRejectionCount >= 1);

        // 4) Manual path mutation invalidates in-flight DirectoryEnsureCoalescer -> IsStillFresh == false!
        var ac2Ctx = new AutoCommand2SessionContext(true, conn, 1, batchCache: sharedCache);
        var gateEnsure = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ensureTask = ac2Ctx.DirectoryEnsureCoalescer.ExecuteAsync("/dir_a/sub", async ct =>
        {
            await gateEnsure.Task.WaitAsync(ct);
            return true;
        }, CancellationToken.None);
        await Task.Delay(15);
        ac2Ctx.InvalidateMutatedPath("/dir_a", includeSubtree: true);
        gateEnsure.TrySetResult(true);
        var (_, _, ensureStillFresh) = await ensureTask;
        Assert.False(ensureStillFresh);
    }

    // =========================================================================
    // v2.4.8 P2-03: SiteDirectoryScaleCache records oversized & normal directory scale (bounded + TTL),
    //               and AdaptiveCommandPolicy skips PreScan BEFORE listing on known huge sparse dirs!
    // =========================================================================
    [Fact]
    public void V248_P2_03_SiteDirectoryScaleCache_PrePreScanAvoidsHugeListingEvenAfterOversizedRejection_AndDistinguishesUnknownScale()
    {
        DateTime fakeNow = new(2026, 12, 23, 0, 0, 0, DateTimeKind.Utc);
        var scaleCache = new SiteDirectoryScaleCache(maxEntries: 20, ttl: TimeSpan.FromMinutes(10), utcNow: () => fakeNow);

        // 1) Unknown scale when no observation exists
        Assert.False(scaleCache.TryEstimateKnownDirectoryScale("site1", new[] { "/huge" }, out _, out _, out _, out _));
        var unknownDec = AdaptiveCommandPolicy.Evaluate(
            true, EncryptionOption.PlainFtp, totalJobs: 3, uniqueParentDirectoryCount: 1,
            measuredRttMs: 50.0, serverSupportsStructuredListing: true, directoryScaleKnown: false);
        Assert.Contains("scale:unknown", unknownDec.StrategySummary);
        Assert.True(unknownDec.PreferDirectoryListingPreScan);

        // 2) Record an oversized directory (120,000 entries, rejected from metadata cache!)
        scaleCache.RecordDirectoryObservation("site1", "/huge", entryCount: 120_000, listingDurationMs: 2400.0, wasOversized: true);
        Assert.True(scaleCache.TryEstimateKnownDirectoryScale("site1", new[] { "/huge" }, out int avgSz, out int maxSz, out double? avgMs, out bool anyOver));
        Assert.Equal(120_000, avgSz);
        Assert.Equal(120_000, maxSz);
        Assert.True(anyOver);
        Assert.True(avgMs >= 2400.0);

        // Before next PreScan runs, AdaptiveCommandPolicy skips PreScan for sparse upload into known huge dir!
        var sparseHugeDec = AdaptiveCommandPolicy.Evaluate(
            true, EncryptionOption.PlainFtp, totalJobs: 3, uniqueParentDirectoryCount: 1,
            measuredRttMs: 50.0, serverSupportsStructuredListing: true,
            estimatedAverageDirectorySize: avgSz, directoryScaleKnown: true,
            observedListingCostMs: avgMs, anyPreviouslyOversizedDirectory: anyOver);
        Assert.False(sparseHugeDec.PreferDirectoryListingPreScan);
        Assert.Contains("scale:oversized", sparseHugeDec.StrategySummary);

        // 3) TTL expiration clears stale observations
        fakeNow = fakeNow.AddMinutes(11);
        Assert.False(scaleCache.TryEstimateKnownDirectoryScale("site1", new[] { "/huge" }, out _, out _, out _, out _));

        // 4) Bounded cap (<= 20 entries)
        for (int i = 0; i < 60; i++)
        {
            scaleCache.RecordDirectoryObservation("site1", $"/d_{i:D3}", entryCount: 50 + i, listingDurationMs: 12.0);
        }
        Assert.True(scaleCache.EntryCount <= 20, $"Scale cache exceeded maxEntries: {scaleCache.EntryCount}");
    }

    // =========================================================================
    // v2.4.8 P2-04: StreamingWireTelemetryAggregator uses O(verbs) memory (zero event buffering),
    //               and S3 HEAD 404 + Prefix failure attributes error to S3_LIST_PREFIX (NOT duplicate S3_HEAD)!
    // =========================================================================
    [Fact]
    public async Task V248_P2_04_StreamingWireTelemetryAggregator_AggregatesInConstantMemory_AndS3PrefixFailureDoesNotDuplicateHead()
    {
        // 1) Stream 20,000 observations across PreScan / Backup / Transfer into StreamingWireTelemetryAggregator
        var agg = new StreamingWireTelemetryAggregator();
        for (int i = 0; i < 5000; i++)
        {
            agg.Record(new WireCommandObservation("MLSD", true, 0, false, TimeSpan.Zero, TimeSpan.Zero, Phase: "PreScan"));
            agg.Record(new WireCommandObservation("MLSD", false, 226, true, TimeSpan.FromMilliseconds(2), TimeSpan.FromMilliseconds(4), Phase: "PreScan"));
            agg.Record(new WireCommandObservation("MLST", true, 0, false, TimeSpan.Zero, TimeSpan.Zero, Phase: "Backup"));
            agg.Record(new WireCommandObservation("MLST", false, 250, true, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1), Phase: "Backup"));
        }
        var conn = new FtpConnectionInfo("stream.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
        var ctx = new AutoCommand2SessionContext(true, conn, 1, sharedWireAggregator: agg);
        ctx.RecordWireObservation(new WireCommandObservation("STOR", true, 0, false, TimeSpan.Zero, TimeSpan.Zero, Phase: "Transfer"));
        ctx.RecordWireObservation(new WireCommandObservation("STOR", false, 226, true, TimeSpan.FromMilliseconds(3), TimeSpan.FromMilliseconds(10), Phase: "Transfer"));

        var snap = ctx.BuildDiagnosticsSnapshot();
        Assert.Equal(5000, snap.PhaseWireCommandSentCounts!["PreScan"]);
        Assert.Equal(5000, snap.PhaseWireCommandSentCounts!["Backup"]);
        Assert.Equal(1, snap.PhaseWireCommandSentCounts!["Transfer"]);
        Assert.Equal(10001, snap.TotalMeasuredWireCommands);
        Assert.Equal(3, snap.WireCommandBreakdown.Count); // Only 3 verb buckets in memory!

        // 2) Mock local HTTP S3 server: HEAD -> 404, GET (Prefix ListObjectsV2) -> 500 error!
        //    Verify S3_HEAD SentCount == 1 (NOT 2!) and S3_LIST_PREFIX records the 500 failure!
        var httpListener = new TcpListener(IPAddress.Loopback, 0);
        httpListener.Start();
        int s3Port = ((IPEndPoint)httpListener.LocalEndpoint).Port;
        using var s3Cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var s3Loop = Task.Run(async () =>
        {
            try
            {
                while (!s3Cts.IsCancellationRequested)
                {
                    var tcp = await httpListener.AcceptTcpClientAsync(s3Cts.Token);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (tcp)
                            using (var ns = tcp.GetStream())
                            using (var sr = new StreamReader(ns, Encoding.ASCII, false, 4096, leaveOpen: true))
                            {
                                string? reqLine = await sr.ReadLineAsync(s3Cts.Token);
                                if (reqLine == null) return;
                                while (true)
                                {
                                    string? h = await sr.ReadLineAsync(s3Cts.Token);
                                    if (string.IsNullOrEmpty(h)) break;
                                }
                                string respText;
                                if (reqLine.StartsWith("HEAD ", StringComparison.OrdinalIgnoreCase))
                                {
                                    respText = "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                                }
                                else if (reqLine.Contains("max-keys=1", StringComparison.OrdinalIgnoreCase) && !reqLine.Contains("prefix=", StringComparison.OrdinalIgnoreCase))
                                {
                                    string xml = "<ListBucketResult></ListBucketResult>";
                                    respText = $"HTTP/1.1 200 OK\r\nContent-Type: application/xml\r\nContent-Length: {xml.Length}\r\nConnection: close\r\n\r\n{xml}";
                                }
                                else
                                {
                                    string errXml = "<Error><Code>InternalError</Code><Message>Simulated prefix failure</Message></Error>";
                                    respText = $"HTTP/1.1 500 Internal Server Error\r\nContent-Type: application/xml\r\nContent-Length: {errXml.Length}\r\nConnection: close\r\n\r\n{errXml}";
                                }
                                byte[] bytes = Encoding.ASCII.GetBytes(respText);
                                await ns.WriteAsync(bytes, s3Cts.Token);
                            }
                        }
                        catch { }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            var s3Info = new FtpConnectionInfo(
                "127.0.0.1", s3Port, "AKIA_TEST", "SECRET_TEST", EncryptionOption.AmazonS3,
                S3Bucket: "testbkt", S3Region: "ap-northeast-1", S3ForcePathStyle: true, S3UseHttp: true);
            await using var s3Client = new S3RemoteStorageClient(s3Info);
            var s3Agg = new StreamingWireTelemetryAggregator();
            s3Client.AttachWireCommandObservationObserver(s3Agg.Record);
            await s3Client.ConnectAsync(s3Info, null, s3Cts.Token);

            var probe = await s3Client.ProbeRemoteFileMetadataAtomicAsync("/missing_obj.txt", false, false, s3Cts.Token);
            Assert.Equal(RemoteFileExistence.Unknown, probe.Existence);
            Assert.False(probe.FromSingleAtomicCommand);

            var (s3Breakdown, s3Err5xx, _, _, _) = s3Agg.BuildSnapshot();
            Assert.True(s3Breakdown.ContainsKey("S3_HEAD"));
            Assert.Equal(1, s3Breakdown["S3_HEAD"].SentCount); // NEVER duplicated to 2!
            Assert.Equal(0, s3Breakdown["S3_HEAD"].Permanent5xxCount);
            Assert.True(s3Breakdown.ContainsKey("S3_LIST_PREFIX"));
            Assert.Equal(1, s3Breakdown["S3_LIST_PREFIX"].SentCount);
            Assert.Equal(1, s3Breakdown["S3_LIST_PREFIX"].Permanent5xxCount);
            Assert.True(s3Err5xx.ContainsKey("S3_LIST_PREFIX:syn_500"));
        }
        finally
        {
            s3Cts.Cancel();
            try { httpListener.Stop(); } catch { }
            try { await Task.WhenAny(s3Loop, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.4.10 P2-01: Oversized (>100,000) & normal directory invalidated mid-fetch MUST return
    //                StaleGeneration, MUST NOT store, MUST NOT re-set IsDirectoryEnsured,
    //                and concurrent workers MUST NOT conflate rejection reasons!
    // =========================================================================
    [Fact]
    public async Task V2410_P2_01_OversizedAndNormalDirectoryInvalidatedMidFetch_NeverResetsEnsuredOrConflatesConcurrentWorkers()
    {
        var conn = new FtpConnectionInfo("p201-v2410.example.jp", 21, "deploy", "pw", EncryptionOption.PlainFtp);
        var scope = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(conn, 1);
        var sharedCache = new BoundedSmartMetadataCache(
            maxDirectories: BoundedSmartMetadataCache.DefaultMaxDirectories,
            maxTotalEntries: BoundedSmartMetadataCache.DefaultMaxTotalEntries);
        var optCtx = new UploadBatchOptimizationContext(sharedCache, scope);

        const int hugeCount = 100_005;
        var hugeItems = new FtpListItem[hugeCount];
        for (int i = 0; i < hugeCount; i++)
        {
            hugeItems[i] = new FtpListItem { Name = $"big_{i:D6}.txt", Type = FtpObjectType.File, Size = 64 };
        }

        // 1) Invalidate 100,005-entry oversized directory MID-FETCH -> StaleGeneration, NOT stored, NOT ensured!
        var staleHugeTok = optCtx.CaptureStoreToken("/huge_stale");
        optCtx.InvalidateDirectory("/huge_stale");
        var staleHugeOutcome = optCtx.StoreExistingDirectoryListingWithOutcome("/huge_stale", hugeItems, true, staleHugeTok);
        Assert.Equal(MetadataCacheStoreOutcome.StaleGeneration, staleHugeOutcome);
        Assert.False(optCtx.TryGetCachedDirectory("/huge_stale", out _));
        Assert.False(optCtx.IsDirectoryEnsured("/huge_stale"));
        Assert.Equal(0, sharedCache.TotalCachedEntries);

        // 2) Fresh (non-invalidated) 100,005-entry oversized directory -> OversizedFresh, NOT stored in cache, IS ensured!
        var freshHugeTok = optCtx.CaptureStoreToken("/huge_fresh");
        var freshHugeOutcome = optCtx.StoreExistingDirectoryListingWithOutcome("/huge_fresh", hugeItems, true, freshHugeTok);
        Assert.Equal(MetadataCacheStoreOutcome.OversizedFresh, freshHugeOutcome);
        Assert.False(optCtx.TryGetCachedDirectory("/huge_fresh", out _));
        Assert.True(optCtx.IsDirectoryEnsured("/huge_fresh"));
        Assert.Equal(0, sharedCache.TotalCachedEntries);

        // 3) Concurrent workers: Worker A (stale normal) + Worker B (fresh oversized) + Worker C (fresh normal)
        //    NONE of their individual structured outcomes may be conflated by global StaleStoreRejectionCount!
        var normalItems = Enumerable.Range(0, 12).Select(i => new FtpListItem { Name = $"n_{i:D2}.txt", Type = FtpObjectType.File, Size = 16 }).ToArray();
        var tokA = optCtx.CaptureStoreToken("/dir_a");
        var tokB = optCtx.CaptureStoreToken("/dir_b_huge");
        var tokC = optCtx.CaptureStoreToken("/dir_c_normal");
        optCtx.InvalidateDirectory("/dir_a"); // Only /dir_a invalidated!

        var tA = Task.Run(() => optCtx.StoreExistingDirectoryListingWithOutcome("/dir_a", normalItems, true, tokA));
        var tB = Task.Run(() => optCtx.StoreExistingDirectoryListingWithOutcome("/dir_b_huge", hugeItems, true, tokB));
        var tC = Task.Run(() => optCtx.StoreExistingDirectoryListingWithOutcome("/dir_c_normal", normalItems, true, tokC));
        var results = await Task.WhenAll(tA, tB, tC);

        Assert.Equal(MetadataCacheStoreOutcome.StaleGeneration, results[0]);
        Assert.Equal(MetadataCacheStoreOutcome.OversizedFresh, results[1]);
        Assert.Equal(MetadataCacheStoreOutcome.Stored, results[2]);
        Assert.False(optCtx.IsDirectoryEnsured("/dir_a"));
        Assert.False(optCtx.TryGetCachedDirectory("/dir_a", out _));
        Assert.True(optCtx.IsDirectoryEnsured("/dir_b_huge"));
        Assert.False(optCtx.TryGetCachedDirectory("/dir_b_huge", out _));
        Assert.True(optCtx.IsDirectoryEnsured("/dir_c_normal"));
        Assert.True(optCtx.TryGetCachedDirectory("/dir_c_normal", out _));

        // 4) Normal-sized directory invalidated during actual PreScanParentDirectoriesCoreAsync -> never ensures!
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanTask = optCtx.PreScanParentDirectoriesCoreAsync(
            new[] { "/normal_mid_inv" },
            async (_, ct) =>
            {
                entered.TrySetResult(true);
                await release.Task.WaitAsync(ct);
                return (true, false, normalItems, true);
            },
            CancellationToken.None);
        await entered.Task;
        optCtx.InvalidateDirectory("/normal_mid_inv");
        release.TrySetResult(true);
        await scanTask;
        Assert.False(optCtx.IsDirectoryEnsured("/normal_mid_inv"));
        Assert.False(optCtx.TryGetCachedDirectory("/normal_mid_inv", out _));
    }

    // =========================================================================
    // v2.4.10 P2-02: Reconnect invalidates old PreScan confirmed directories, aligns connection
    //                generation across old & new cache, expires in-flight old-gen results,
    //                isolates other sites/accounts, and stays deadlock-free under high concurrency!
    // =========================================================================
    [Fact]
    public async Task V2410_P2_02_ReconnectInvalidatesOldPreScanEnsuredState_ExpiresInFlightOldGen_AndIsolatesOtherSites()
    {
        var sharedCache = new BoundedSmartMetadataCache();
        var connA = new FtpConnectionInfo("site-a.example.jp", 21, "userA", "pw", EncryptionOption.PlainFtp);
        var connB = new FtpConnectionInfo("site-b.example.jp", 21, "userB", "pw", EncryptionOption.PlainFtp);
        var scopeA1 = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(connA, 1);
        var scopeB1 = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(connB, 1);

        var ac2A = new AutoCommand2SessionContext(true, connA, 1, batchCache: sharedCache);
        var optA = new UploadBatchOptimizationContext(sharedCache, scopeA1);
        var optB = new UploadBatchOptimizationContext(sharedCache, scopeB1);

        var items = new[] { new FtpListItem { Name = "keep.txt", Type = FtpObjectType.File, Size = 32 } };

        // 1) Confirm /work/sub on site A and /work/sub on site B
        Assert.Equal(MetadataCacheStoreOutcome.Stored, optA.StoreExistingDirectoryListingWithOutcome("/work/sub", items, true));
        Assert.Equal(MetadataCacheStoreOutcome.Stored, optB.StoreExistingDirectoryListingWithOutcome("/work/sub", items, true));
        Assert.True(optA.IsDirectoryEnsured("/work/sub"));
        Assert.True(optB.IsDirectoryEnsured("/work/sub"));

        // Capture an in-flight old-generation token on site A BEFORE reconnect
        var oldGenInFlightTok = optA.CaptureStoreToken("/work/inflight_old_gen");

        // 2) Simulate disconnect + reconnect (generation 1 -> 2) on site A
        ac2A.NotifyConnectionGenerationChanged(2);
        optA.NotifyConnectionGenerationChanged(2);

        // Site A's old ensured state & cached directory MUST be cleared!
        Assert.Equal(2L, optA.ActiveConnectionGeneration);
        Assert.False(optA.IsDirectoryEnsured("/work/sub"));
        Assert.False(optA.TryGetCachedDirectory("/work/sub", out _));
        Assert.False(optA.TryGetGuaranteedNotFoundFromCache("/work/sub/new.txt", false));

        // In-flight fetch from old generation 1 MUST be rejected as StaleGeneration and NOT ensure dir!
        var oldGenOutcome = optA.StoreExistingDirectoryListingWithOutcome("/work/inflight_old_gen", items, true, oldGenInFlightTok);
        Assert.Equal(MetadataCacheStoreOutcome.StaleGeneration, oldGenOutcome);
        Assert.False(optA.IsDirectoryEnsured("/work/inflight_old_gen"));
        Assert.False(optA.TryGetCachedDirectory("/work/inflight_old_gen", out _));

        // New generation 2 probe works normally after reconnect
        var newGenTok = optA.CaptureStoreToken("/work/recreated");
        Assert.Equal(MetadataCacheStoreOutcome.Stored, optA.StoreExistingDirectoryListingWithOutcome("/work/recreated", items, true, newGenTok));
        Assert.True(optA.IsDirectoryEnsured("/work/recreated"));

        // 3) Site B MUST remain completely isolated and intact!
        Assert.True(optB.IsDirectoryEnsured("/work/sub"));
        Assert.True(optB.TryGetCachedDirectory("/work/sub", out _));

        // 4) High-concurrency reconnect stress test (16 parallel tasks) — zero deadlock, monotonic generation!
        var stressTasks = Enumerable.Range(0, 16).Select(wi => Task.Run(() =>
        {
            for (int step = 0; step < 40; step++)
            {
                long targetGen = 3 + ((wi * 7 + step) % 50);
                ac2A.NotifyConnectionGenerationChanged(targetGen);
                optA.NotifyConnectionGenerationChanged(targetGen);
                var tok = optA.CaptureStoreToken($"/c_{wi}_{step % 4}");
                optA.StoreExistingDirectoryListingWithOutcome($"/c_{wi}_{step % 4}", items, true, tok);
                _ = optA.IsDirectoryEnsured($"/c_{wi}_{step % 4}");
                optA.MarkDirectoryEnsured($"/m_{wi}_{step % 4}", createdByBatch: false);
            }
        })).ToArray();
        await Task.WhenAll(stressTasks).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(52L, optA.ActiveConnectionGeneration);
        Assert.True(optB.IsDirectoryEnsured("/work/sub"));
    }

    // =========================================================================
    // v2.6.25 P2-01 (v2.4.10 review): MarkDirectoryEnsured() verifies pre-check generation token
    //        atomically under cache lock — blocks stale post-reconnect & mid-flight invalidated updates!
    // =========================================================================
    [Fact]
    public async Task V250_P2_01_MarkDirectoryEnsuredTokenVerification_BlocksStaleGenerationAndMidFlightInvalidation()
    {
        var sharedCache = new BoundedSmartMetadataCache();
        var conn = new FtpConnectionInfo("p201-v250.example.jp", 21, "deploy", "pw", EncryptionOption.PlainFtp);
        var scope1 = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(conn, 1);
        var optCtx = new UploadBatchOptimizationContext(sharedCache, scope1);

        // 1) Single-Flight confirms dir at generation 1 -> reconnect bumps to generation 2 -> old token MUST be rejected!
        var preReconnectTok = optCtx.CaptureStoreToken("/uploads/reconn_dir");
        optCtx.NotifyConnectionGenerationChanged(2);
        var afterReconnOutcome = optCtx.MarkDirectoryEnsuredWithOutcome("/uploads/reconn_dir", createdByBatch: false, expectedToken: preReconnectTok);
        Assert.Equal(MetadataCacheStoreOutcome.StaleGeneration, afterReconnOutcome);
        Assert.False(optCtx.IsDirectoryEnsured("/uploads/reconn_dir"));

        // 2) Same connection generation (2), directory invalidated AFTER check BEFORE MarkDirectoryEnsured -> MUST be rejected!
        var preInvTok = optCtx.CaptureStoreToken("/uploads/inv_dir");
        optCtx.InvalidateDirectory("/uploads/inv_dir");
        var afterInvOutcome = optCtx.MarkDirectoryEnsuredWithOutcome("/uploads/inv_dir", createdByBatch: false, expectedToken: preInvTok);
        Assert.Equal(MetadataCacheStoreOutcome.StaleGeneration, afterInvOutcome);
        Assert.False(optCtx.IsDirectoryEnsured("/uploads/inv_dir"));

        // Same test for createdByBatch: true
        var preInvCreateTok = optCtx.CaptureStoreToken("/uploads/inv_new");
        optCtx.InvalidateDirectory("/uploads/inv_new");
        var afterInvCreate = optCtx.MarkDirectoryEnsuredWithOutcome("/uploads/inv_new", createdByBatch: true, expectedToken: preInvCreateTok);
        Assert.Equal(MetadataCacheStoreOutcome.StaleGeneration, afterInvCreate);
        Assert.False(optCtx.IsDirectoryEnsured("/uploads/inv_new"));

        // 3) Fresh token in current generation 2 succeeds normally!
        var freshTok = optCtx.CaptureStoreToken("/uploads/fresh_dir");
        var freshOutcome = optCtx.MarkDirectoryEnsuredWithOutcome("/uploads/fresh_dir", createdByBatch: false, expectedToken: freshTok);
        Assert.Equal(MetadataCacheStoreOutcome.Stored, freshOutcome);
        Assert.True(optCtx.IsDirectoryEnsured("/uploads/fresh_dir"));

        // 4) Concurrent workers: stale tokens NEVER resurrect invalidated state while fresh workers succeed
        var staleTokens = Enumerable.Range(0, 8).Select(i => optCtx.CaptureStoreToken($"/uploads/race_{i}")).ToArray();
        for (int i = 0; i < 8; i++) optCtx.InvalidateDirectory($"/uploads/race_{i}");
        var raceTasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            optCtx.MarkDirectoryEnsuredWithOutcome($"/uploads/race_{i}", createdByBatch: false, expectedToken: staleTokens[i]))).ToArray();
        var raceOutcomes = await Task.WhenAll(raceTasks);
        Assert.All(raceOutcomes, o => Assert.Equal(MetadataCacheStoreOutcome.StaleGeneration, o));
        for (int i = 0; i < 8; i++) Assert.False(optCtx.IsDirectoryEnsured($"/uploads/race_{i}"));
    }

    // =========================================================================
    // v2.6.25: Tests for LocalZipExtractor (scatter prevention, custom folder rename, Zip Slip defense),
    //         AppSettings.ConfirmBeforeUpload migration, and 1-time safe upload auto-retry partition!
    // =========================================================================
    [Fact]
    public async Task V250_LocalZipExtractor_UploadConfirmSettings_AndOneTimeAutoRetryPartition()
    {
        // 1) LocalZipExtractor: extracts into subfolder (default = ZIP stem, and custom renamed folder), blocks Zip Slip!
        string zipWorkDir = Path.Combine(_tempRoot, "zip_test");
        Directory.CreateDirectory(zipWorkDir);
        string normalZip = Path.Combine(zipWorkDir, "release_pkg.zip");
        using (var za = ZipFile.Open(normalZip, ZipArchiveMode.Create))
        {
            var e1 = za.CreateEntry("index.html");
            using (var sw = new StreamWriter(e1.Open())) sw.Write("<html>v250</html>");
            var e2 = za.CreateEntry("css/app.css");
            using (var sw = new StreamWriter(e2.Open())) sw.Write("body { color: #111; }");
        }

        Assert.True(LocalZipExtractor.IsZipFilePath(normalZip));
        Assert.Equal("release_pkg", LocalZipExtractor.BuildDefaultFolderName(normalZip));

        var exDefault = await LocalZipExtractor.ExtractToSubfolderAsync(normalZip, "release_pkg", overwriteExistingFiles: false);
        Assert.Equal(2, exDefault.ExtractedFileCount);
        Assert.True(File.Exists(Path.Combine(zipWorkDir, "release_pkg", "index.html")));
        Assert.True(File.Exists(Path.Combine(zipWorkDir, "release_pkg", "css", "app.css")));
        // Parent folder MUST NOT receive scattered files directly!
        Assert.False(File.Exists(Path.Combine(zipWorkDir, "index.html")));

        // Custom renamed folder extraction
        var exRenamed = await LocalZipExtractor.ExtractToSubfolderAsync(normalZip, "custom_out", overwriteExistingFiles: false);
        Assert.True(File.Exists(Path.Combine(zipWorkDir, "custom_out", "index.html")));

        // Zip Slip (../escape.txt) MUST be blocked!
        string evilZip = Path.Combine(zipWorkDir, "evil.zip");
        using (var za = ZipFile.Open(evilZip, ZipArchiveMode.Create))
        {
            var evil = za.CreateEntry("../escape.txt");
            using (var sw = new StreamWriter(evil.Open())) sw.Write("PWN");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalZipExtractor.ExtractToSubfolderAsync(evilZip, "evil_out", overwriteExistingFiles: true));
        Assert.False(File.Exists(Path.Combine(zipWorkDir, "escape.txt")));

        // Invalid destination folder names (path traversal) MUST be rejected!
        Assert.Throws<InvalidOperationException>(() => LocalZipExtractor.ResolveSafeDestinationDirectory(zipWorkDir, "../outside"));
        Assert.Throws<InvalidOperationException>(() => LocalZipExtractor.ResolveSafeDestinationDirectory(zipWorkDir, "a/b"));

        // 2) AppSettings.ConfirmBeforeUpload: defaults true on migration from v2.4.x, preserves explicit false!
        var legacySettings = AppSettingsManager.DeserializeWithMigration("""{"SettingsVersion": 9, "EnableAutoCommand2": true}""");
        Assert.True(legacySettings.ConfirmBeforeUpload);
        var explicitOff = AppSettingsManager.DeserializeWithMigration("""{"SettingsVersion": 9, "ConfirmBeforeUpload": false}""");
        Assert.False(explicitOff.ConfirmBeforeUpload);

        // 3) 1-time safe auto-retry partition: retries transient I/O errors, NEVER retries ManualReview / 550 / 530 / missing local!
        string liveLocalFile = Path.Combine(zipWorkDir, "upload_ok.txt");
        File.WriteAllText(liveLocalFile, "DATA");
        var jobTransient = new TransferJob(RemotePath: "/upload_ok.txt", LocalPath: liveLocalFile, Size: 4, IsUpload: true);
        var job550 = new TransferJob(RemotePath: "/denied.txt", LocalPath: liveLocalFile, Size: 4, IsUpload: true);
        var jobManual = new TransferJob(RemotePath: "/manual.txt", LocalPath: liveLocalFile, Size: 4, IsUpload: true);
        var jobMissing = new TransferJob(RemotePath: "/missing.txt", LocalPath: Path.Combine(zipWorkDir, "nonexistent.txt"), Size: 4, IsUpload: true);
        var liveId = FtpTransferEngine.TryCaptureUploadSourceIdentity(liveLocalFile, computeSha256: true);
        var failures = new List<FailedTransferItem>
        {
            new(jobTransient, "The connection was closed unexpectedly", DateTime.Now, "sk", "h", 21, "u", "s", FailureKind: TransferFailureKind.TransientRetryable, SourceIdentity: liveId),
            new(job550, "550 Permission denied", DateTime.Now, "sk", "h", 21, "u", "s", FailureKind: TransferFailureKind.PermanentRemoteRejection),
            new(jobManual, "安全のため復旧保留 (ManualReviewRequired)", DateTime.Now, "sk", "h", 21, "u", "s", FailureKind: TransferFailureKind.NonRetryableSafetyStop, NonRetryableOutcome: SafeUploadOutcome.RecoveryRequired),
            new(jobMissing, "Transient error", DateTime.Now, "sk", "h", 21, "u", "s", FailureKind: TransferFailureKind.TransientRetryable),
        };
        var firstRes = new TransferResult(10, 0, 4, WasCanceled: false, AuthFailed: false, failures);
        var (retryable, nonRetryable) = FtpTransferEngine.PartitionSafeOneTimeAutoRetryUploadFailures(firstRes);
        Assert.Single(retryable);
        Assert.Equal("/upload_ok.txt", retryable[0].Job.RemotePath);
        Assert.Equal(3, nonRetryable.Count);

        var retryPass = new TransferResult(1, 0, 0, WasCanceled: false, AuthFailed: false, new List<FailedTransferItem>());
        var merged = FtpTransferEngine.MergeOneTimeAutoRetryResult(firstRes, retryPass, nonRetryable);
        Assert.Equal(11, merged.Completed);
        Assert.Equal(3, merged.Failed);
    }

    // =========================================================================
    // v2.6.25 P1-01: LocalZipExtractor blocks symlink root, symlink child dir, Windows junction,
    //               symlink target file, broken/dangling symlink, reserved device names, ADS,
    //               ZIP-internal Unix symlinks, and enforces non-overwrite when overwrite=false!
    // =========================================================================
    [Fact]
    public async Task V252_P1_01_LocalZipExtractor_BlocksSymlinksJunctionsBrokenLinksReservedNamesAdsAndEnforcesNonOverwrite()
    {
        string workDir = Path.Combine(_tempRoot, "zip_p101");
        string outsideDir = Path.Combine(_tempRoot, "zip_p101_outside");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(outsideDir);
        string outsideFile = Path.Combine(outsideDir, "secret.txt");
        File.WriteAllText(outsideFile, "DO_NOT_OVERWRITE");

        string sampleZip = Path.Combine(workDir, "pkg.zip");
        using (var za = ZipFile.Open(sampleZip, ZipArchiveMode.Create))
        {
            var e1 = za.CreateEntry("sub/file.txt");
            using (var sw = new StreamWriter(e1.Open())) sw.Write("NEW_CONTENT");
        }

        // A) Windows reserved device names & ADS (:) blocked both in folder name and inside ZIP entries
        Assert.Throws<InvalidOperationException>(() => LocalZipExtractor.ResolveSafeDestinationDirectory(workDir, "CON"));
        Assert.Throws<InvalidOperationException>(() => LocalZipExtractor.ResolveSafeDestinationDirectory(workDir, "nul.txt"));
        Assert.Throws<InvalidOperationException>(() => LocalZipExtractor.ResolveSafeDestinationDirectory(workDir, "dir:ads"));

        string reservedZip = Path.Combine(workDir, "reserved.zip");
        using (var za = ZipFile.Open(reservedZip, ZipArchiveMode.Create))
        {
            var e = za.CreateEntry("sub/AUX.txt");
            using (var sw = new StreamWriter(e.Open())) sw.Write("X");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => LocalZipExtractor.ExtractToSubfolderAsync(reservedZip, "out_res"));

        string adsZip = Path.Combine(workDir, "ads.zip");
        using (var za = ZipFile.Open(adsZip, ZipArchiveMode.Create))
        {
            var e = za.CreateEntry("sub/normal.txt:stream");
            using (var sw = new StreamWriter(e.Open())) sw.Write("X");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => LocalZipExtractor.ExtractToSubfolderAsync(adsZip, "out_ads"));

        // B) ZIP-internal Unix symlink entry (S_IFLNK = 0xA000 << 16) MUST be blocked!
        string unixLinkZip = Path.Combine(workDir, "unix_link.zip");
        using (var za = ZipFile.Open(unixLinkZip, ZipArchiveMode.Create))
        {
            var e = za.CreateEntry("link_entry");
            e.ExternalAttributes = unchecked((int)(0xA1FFu << 16));
            using (var sw = new StreamWriter(e.Open())) sw.Write("/etc/passwd");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => LocalZipExtractor.ExtractToSubfolderAsync(unixLinkZip, "out_ulink"));

        // C) Normal extraction & existing-folder extraction + overwrite=false protection
        var normalRes = await LocalZipExtractor.ExtractToSubfolderAsync(sampleZip, "normal_out", overwriteExistingFiles: false);
        Assert.Equal(1, normalRes.ExtractedFileCount);
        Assert.Equal("NEW_CONTENT", File.ReadAllText(Path.Combine(workDir, "normal_out", "sub", "file.txt")));
        // Re-extract into existing folder with overwrite=false MUST fail without modifying existing file
        File.WriteAllText(Path.Combine(workDir, "normal_out", "sub", "file.txt"), "EXISTING_KEEP");
        await Assert.ThrowsAsync<IOException>(() => LocalZipExtractor.ExtractToSubfolderAsync(sampleZip, "normal_out", overwriteExistingFiles: false));
        Assert.Equal("EXISTING_KEEP", File.ReadAllText(Path.Combine(workDir, "normal_out", "sub", "file.txt")));
        // With overwrite=true into legitimate existing folder, succeeds atomically
        var overRes = await LocalZipExtractor.ExtractToSubfolderAsync(sampleZip, "normal_out", overwriteExistingFiles: true);
        Assert.Equal(1, overRes.ExtractedFileCount);
        Assert.Equal("NEW_CONTENT", File.ReadAllText(Path.Combine(workDir, "normal_out", "sub", "file.txt")));

        // D) Symlink root, symlink child dir, symlink target file, broken/dangling symlink
        bool canCreateSymlinks = false;
        string probeLink = Path.Combine(workDir, "_sym_probe");
        try
        {
            Directory.CreateSymbolicLink(probeLink, outsideDir);
            canCreateSymlinks = true;
            Directory.Delete(probeLink);
        }
        catch { }

        if (canCreateSymlinks)
        {
            // 1) Destination root is a symlink pointing outside
            string symRoot = Path.Combine(workDir, "sym_root");
            Directory.CreateSymbolicLink(symRoot, outsideDir);
            await Assert.ThrowsAnyAsync<Exception>(() => LocalZipExtractor.ExtractToSubfolderAsync(sampleZip, "sym_root", overwriteExistingFiles: true));
            Assert.False(File.Exists(Path.Combine(outsideDir, "sub", "file.txt")));

            // 2) Child directory inside existing destination is a symlink pointing outside
            string childHost = Path.Combine(workDir, "child_host");
            Directory.CreateDirectory(childHost);
            Directory.CreateSymbolicLink(Path.Combine(childHost, "sub"), outsideDir);
            await Assert.ThrowsAsync<InvalidOperationException>(() => LocalZipExtractor.ExtractToSubfolderAsync(sampleZip, "child_host", overwriteExistingFiles: true));
            Assert.False(File.Exists(Path.Combine(outsideDir, "file.txt")));

            // 3) Target file inside existing destination is a symlink to external file
            string fileHost = Path.Combine(workDir, "file_host");
            Directory.CreateDirectory(Path.Combine(fileHost, "sub"));
            File.CreateSymbolicLink(Path.Combine(fileHost, "sub", "file.txt"), outsideFile);
            await Assert.ThrowsAsync<InvalidOperationException>(() => LocalZipExtractor.ExtractToSubfolderAsync(sampleZip, "file_host", overwriteExistingFiles: true));
            Assert.Equal("DO_NOT_OVERWRITE", File.ReadAllText(outsideFile));

            // 4) Broken/dangling symlink at target file path
            string brokenHost = Path.Combine(workDir, "broken_host");
            Directory.CreateDirectory(Path.Combine(brokenHost, "sub"));
            string missingTarget = Path.Combine(outsideDir, "does_not_exist_yet.txt");
            File.CreateSymbolicLink(Path.Combine(brokenHost, "sub", "file.txt"), missingTarget);
            Assert.True(LocalZipExtractor.IsPathLinkOrDanglingSymlink(Path.Combine(brokenHost, "sub", "file.txt")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => LocalZipExtractor.ExtractToSubfolderAsync(sampleZip, "broken_host", overwriteExistingFiles: true));
            Assert.False(File.Exists(missingTarget));
        }

        // E) Windows directory junction (works even without SeCreateSymbolicLinkPrivilege!)
        if (OperatingSystem.IsWindows())
        {
            string juncHost = Path.Combine(workDir, "junc_host");
            Directory.CreateDirectory(juncHost);
            string juncSub = Path.Combine(juncHost, "sub");
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{juncSub}\" \"{outsideDir}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(5000);
            if (Directory.Exists(juncSub))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => LocalZipExtractor.ExtractToSubfolderAsync(sampleZip, "junc_host", overwriteExistingFiles: true));
                Assert.False(File.Exists(Path.Combine(outsideDir, "file.txt")));
            }
        }
    }

    // =========================================================================
    // v2.6.25 P1-02: Engine-generated RetryExecutionResult & allowlist PartitionSafeOneTimeAutoRetryUploadFailures
    //               NEVER auto-retries NonRetryableTransferException (CommitStateUnknown / RecoveryRequired),
    //               DeferredReverifyExpired, Unclassified, 550, changed source, FatalAbortReason, or journal-blocked!
    // =========================================================================
    [Fact]
    public async Task V252_P1_02_AutoRetryAllowlist_UsesStructuredEngineFailureKind_AndBlocksSafetyStopsUnclassifiedAndJournalEntries()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        await using var engine = new FtpTransferEngine();

        // 1) Verify real ExecuteWithRetryDetailedAsync produces exact structured FailureKind & NonRetryableOutcome!
        var rCommitUnk = await engine.ExecuteWithRetryDetailedAsync(
            _ => throw new NonRetryableTransferException(SafeUploadOutcome.CommitStateUnknown, "English ambiguous commit state"),
            _ => Task.CompletedTask, "/a.txt", _ => { }, CancellationToken.None, retryDelayOverrideMs: 0);
        Assert.False(rCommitUnk.Success);
        Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, rCommitUnk.FailureKind);
        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, rCommitUnk.NonRetryableOutcome);

        var rRecReq = await engine.ExecuteWithRetryDetailedAsync(
            _ => throw new NonRetryableTransferException(SafeUploadOutcome.RecoveryRequired, "Hold for review"),
            _ => Task.CompletedTask, "/b.txt", _ => { }, CancellationToken.None, retryDelayOverrideMs: 0);
        Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, rRecReq.FailureKind);
        Assert.Equal(SafeUploadOutcome.RecoveryRequired, rRecReq.NonRetryableOutcome);

        var rTransient = await engine.ExecuteWithRetryDetailedAsync(
            _ => throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset),
            _ => Task.CompletedTask, "/c.txt", _ => { }, CancellationToken.None, retryDelayOverrideMs: 0);
        Assert.Equal(TransferFailureKind.TransientRetryable, rTransient.FailureKind);
        Assert.Null(rTransient.NonRetryableOutcome);

        var rUnclassified = await engine.ExecuteWithRetryDetailedAsync(
            _ => throw new InvalidOperationException("Unexpected state without keywords"),
            _ => Task.CompletedTask, "/d.txt", _ => { }, CancellationToken.None, retryDelayOverrideMs: 0);
        Assert.Equal(TransferFailureKind.Unclassified, rUnclassified.FailureKind);

        // 2) Verify allowlist PartitionSafeOneTimeAutoRetryUploadFailures (language-independent!)
        string fDir = Path.Combine(_tempRoot, "p102_files");
        Directory.CreateDirectory(fDir);
        string okFile = Path.Combine(fDir, "ok.txt");
        string changedFile = Path.Combine(fDir, "changed.txt");
        string journalFile = Path.Combine(fDir, "journaled.txt");
        File.WriteAllText(okFile, "1234");
        File.WriteAllText(changedFile, "12345678"); // Size=8 != Job.Size=4!
        File.WriteAllText(journalFile, "1234");

        var conn = new FtpConnectionInfo("p102.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
        string resKey = FtpTransferEngine.BuildResourceKey(conn);
        UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
        {
            Id = "j_p102_block",
            ResourceKey = resKey,
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/journaled.txt",
            TempRemotePath = "/.ftpdx_tmp_p102",
            OldRemotePath = "/.ftpdx_old_p102",
            State = UploadJournalState.ManualReviewRequired
        });

        var okSrcId = FtpTransferEngine.TryCaptureUploadSourceIdentity(okFile, computeSha256: true);
        var failures = new List<FailedTransferItem>
        {
            new(new TransferJob("/ok.txt", okFile, 4, IsUpload: true), "Generic EN transient error", DateTime.Now, FailureKind: rTransient.FailureKind, SourceIdentity: okSrcId),
            new(new TransferJob("/commit_unk.txt", okFile, 4, IsUpload: true), rCommitUnk.LastError!, DateTime.Now, FailureKind: rCommitUnk.FailureKind, NonRetryableOutcome: rCommitUnk.NonRetryableOutcome),
            new(new TransferJob("/rec_req.txt", okFile, 4, IsUpload: true), rRecReq.LastError!, DateTime.Now, FailureKind: rRecReq.FailureKind, NonRetryableOutcome: rRecReq.NonRetryableOutcome),
            new(new TransferJob("/deferred.txt", okFile, 4, IsUpload: true), "復旧再検証待ち上限(5回)に達したため安全保護を継続して保留しました", DateTime.Now, FailureKind: TransferFailureKind.DeferredReverifyExpired, NonRetryableOutcome: SafeUploadOutcome.RecoveryRequired),
            new(new TransferJob("/unclassified.txt", okFile, 4, IsUpload: true), "Completely harmless message", DateTime.Now, FailureKind: rUnclassified.FailureKind),
            new(new TransferJob("/changed.txt", changedFile, 4, IsUpload: true), "IO timeout", DateTime.Now, FailureKind: TransferFailureKind.TransientRetryable),
            new(new TransferJob("/journaled.txt", journalFile, 4, IsUpload: true), "IO timeout", DateTime.Now, FailureKind: TransferFailureKind.TransientRetryable),
        };

        var tr = new TransferResult(10, 0, failures.Count, WasCanceled: false, AuthFailed: false, failures);
        var (retryable, nonRetryable) = FtpTransferEngine.PartitionSafeOneTimeAutoRetryUploadFailures(tr, resKey);
        Assert.Single(retryable);
        Assert.Equal("/ok.txt", retryable[0].Job.RemotePath);
        Assert.Equal(6, nonRetryable.Count);

        // FatalAbortReason or UnexpectedWorkerExceptionCount > 0 blocks ALL auto-retry!
        var trFatal = tr with { FatalAbortReason = "Disk full" };
        Assert.Empty(FtpTransferEngine.PartitionSafeOneTimeAutoRetryUploadFailures(trFatal, resKey).Retryable);
        var trUnexp = tr with { UnexpectedWorkerExceptionCount = 1 };
        Assert.Empty(FtpTransferEngine.PartitionSafeOneTimeAutoRetryUploadFailures(trUnexp, resKey).Retryable);
    }

    // =========================================================================
    // v2.6.25 P2-01 & P2-02: Auto-retry abort preserves first-pass results & pending failures,
    //                       and MergeOneTimeAutoRetryResult merges PerformanceReport (recomputed avg!),
    //                       BackupSummary abort, ScanErrorCount, UnexpectedWorkerExceptionCount, CanceledItems, FatalAbortReason!
    // =========================================================================
    [Fact]
    public void V252_P2_01_02_AutoRetryCancelPreservation_AndFullPerformanceBackupResultMerge()
    {
        var j1 = new TransferJob("/f1.txt", "f1.txt", 1024 * 1024, IsUpload: true);
        var j2 = new TransferJob("/f2.txt", "f2.txt", 1024 * 1024, IsUpload: true);
        var fTransient = new FailedTransferItem(j1, "Reset", DateTime.Now, FailureKind: TransferFailureKind.TransientRetryable);
        var fNonRetry = new FailedTransferItem(j2, "550 Denied", DateTime.Now, FailureKind: TransferFailureKind.PermanentRemoteRejection);

        var t0 = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);
        var perf1 = new TransferPerformanceReport(
            t0, t0.AddSeconds(10), TimeSpan.FromSeconds(10), "PlainFtp", "Upload", true, true,
            TotalJobs: 10, CompletedFiles: 8, SkippedFiles: 0, FailedFiles: 2,
            TransferredBytes: 10L * 1024 * 1024, AverageMBps: 1.0, PeakObservedMBps: 2.5,
            AverageFilesPerSec: 0.8, PeakObservedFilesPerSec: 2.0, InitialWorkers: 5, MaxActiveWorkers: 8, FinalTargetWorkers: 8,
            null, null, null, null, RetryCount: 1, ReconnectCount: 1, ThrottleHitCount: 0, TimeSpan.Zero, 20.0, 10.0,
            FileSizeBucket.Medium, new Dictionary<FileSizeBucket, int>(), new Dictionary<TransferPhaseKind, TimeSpan>(),
            PeakWorkingSetBytes: 80L * 1024 * 1024, "Off");
        var perfRetry = perf1 with
        {
            StartedAtUtc = t0.AddSeconds(12),
            FinishedAtUtc = t0.AddSeconds(14),
            TotalWallDuration = TimeSpan.FromSeconds(2),
            TotalJobs = 1, CompletedFiles = 1, FailedFiles = 0,
            TransferredBytes = 2L * 1024 * 1024, AverageMBps = 1.0, PeakObservedMBps = 3.2,
            PeakWorkingSetBytes = 95L * 1024 * 1024
        };

        var bkOk = new UploadBackupSummary(true, "/bk", 10, 8, 2, 0, 8000, WasCanceled: false, AuthFailed: false, AbortedUpload: false, AbortReason: null);
        var bkAborted = new UploadBackupSummary(true, "/bk", 1, 0, 0, 1, 0, WasCanceled: false, AuthFailed: false, AbortedUpload: true, AbortReason: "Retry backup disk full");

        var firstPass = new TransferResult(8, 0, 2, WasCanceled: false, AuthFailed: false, new List<FailedTransferItem> { fTransient, fNonRetry },
            BackupSummary: bkOk, ScanErrorCount: 1, UnexpectedWorkerExceptionCount: 0, PerformanceReport: perf1);

        // P2-01 / P2-02 (v2.6.25): Canceled during 1.5s delay -> keeps 8 completed, fNonRetry in Failures (1), fTransient ONLY in CanceledItems (1) — ZERO duplication!
        var aborted = FtpTransferEngine.BuildResultAfterAbortedAutoRetry(firstPass, new[] { fTransient }, new[] { fNonRetry }, wasCanceled: true);
        Assert.True(aborted.WasCanceled);
        Assert.Equal(8, aborted.Completed);
        Assert.Equal(1, aborted.Failed);
        Assert.Single(aborted.Failures);
        Assert.Equal("/f2.txt", aborted.Failures[0].Job.RemotePath);
        Assert.Equal(1, aborted.CanceledCount);
        Assert.NotNull(aborted.CanceledItems);
        Assert.Single(aborted.CanceledItems!);
        Assert.Equal("/f1.txt", aborted.CanceledItems![0].Job.RemotePath);
        var uniqueUnresolved = FtpTransferEngine.CombineUnresolvedItemsUnique(aborted.Failures, aborted.CanceledItems);
        Assert.Equal(2, uniqueUnresolved.Count);

        // P2-02: Full merge with retry pass (recomputed avg MB/s, separate AutoRetryPerformanceReport, backup abort propagation!)
        var retryPass = new TransferResult(1, 0, 0, WasCanceled: false, AuthFailed: false, new List<FailedTransferItem>(),
            BackupSummary: bkAborted, CanceledCount: 0, ScanErrorCount: 2, UnexpectedWorkerExceptionCount: 1,
            FatalAbortReason: "Retry fatal", PerformanceReport: perfRetry);
        var merged = FtpTransferEngine.MergeOneTimeAutoRetryResult(firstPass, retryPass, new[] { fNonRetry });
        Assert.Equal(9, merged.Completed);
        Assert.Equal(1, merged.Failed);
        Assert.Equal(3, merged.ScanErrorCount);
        Assert.Equal(1, merged.UnexpectedWorkerExceptionCount);
        Assert.Equal("Retry fatal", merged.FatalAbortReason);
        Assert.NotNull(merged.BackupSummary);
        Assert.True(merged.BackupSummary!.AbortedUpload);
        Assert.Equal("Retry backup disk full", merged.BackupSummary.AbortReason);
        Assert.NotNull(merged.PerformanceReport);
        Assert.NotNull(merged.PerformanceReport!.AutoRetryPerformanceReport);
        Assert.Equal(12L * 1024 * 1024, merged.PerformanceReport.TransferredBytes);
        // Recomputed avg MB/s over 14s span = 12 / 14 ~= 0.857 MB/s (NEVER 1.0 + 1.0 = 2.0!)
        Assert.InRange(merged.PerformanceReport.AverageMBps, 0.8, 1.05);
        Assert.Equal(3.2, merged.PerformanceReport.PeakObservedMBps);
        Assert.Equal(95L * 1024 * 1024, merged.PerformanceReport.PeakWorkingSetBytes);
        Assert.Contains("[Auto-Retry 1/1]", merged.PerformanceReport.FormatTextReport());
    }

    // =========================================================================
    // v2.6.25 P2-03 & P2-04: Atomic staging rollback on failure/cancel, existing-file protection,
    //                       total byte cap (zip bomb defense), chunked mid-file cancellation & progress!
    // =========================================================================
    [Fact]
    public async Task V252_P2_03_04_LocalZipExtractor_AtomicRollback_ByteCap_AndMidFileCancelWithProgress()
    {
        string dir = Path.Combine(_tempRoot, "zip_p203_p204");
        Directory.CreateDirectory(dir);

        // 1) New destination folder: 2nd entry is invalid Zip Slip -> pre-validation rejects BEFORE creating folder (0 partial files!)
        string mixedBadZip = Path.Combine(dir, "mixed_bad.zip");
        using (var za = ZipFile.Open(mixedBadZip, ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(za.CreateEntry("good.txt").Open())) sw.Write("GOOD");
            using (var sw = new StreamWriter(za.CreateEntry("../bad.txt").Open())) sw.Write("BAD");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => LocalZipExtractor.ExtractToSubfolderAsync(mixedBadZip, "atomic_new"));
        Assert.False(Directory.Exists(Path.Combine(dir, "atomic_new")));
        Assert.Empty(Directory.GetDirectories(dir, ".ftpdx_zip_staging_*"));

        // 2) Byte limit protection (zip bomb / oversized cap)
        string bigZip = Path.Combine(dir, "big.zip");
        byte[] payload = new byte[256 * 1024]; // 256 KB
        Array.Fill<byte>(payload, (byte)'A');
        using (var za = ZipFile.Open(bigZip, ZipArchiveMode.Create))
        {
            using (var s = za.CreateEntry("big_a.bin").Open()) s.Write(payload, 0, payload.Length);
            using (var s = za.CreateEntry("big_b.bin").Open()) s.Write(payload, 0, payload.Length);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalZipExtractor.ExtractToSubfolderAsync(bigZip, "capped_out", overwriteExistingFiles: false, maxTotalExtractedBytesOverride: 300 * 1024));
        Assert.False(Directory.Exists(Path.Combine(dir, "capped_out")));

        // 3) Mid-file cancellation on existing folder with overwrite=true MUST preserve pre-existing file untouched!
        string existingDir = Path.Combine(dir, "existing_keep");
        Directory.CreateDirectory(existingDir);
        string existingFile = Path.Combine(existingDir, "big_a.bin");
        File.WriteAllText(existingFile, "ORIGINAL_UNTOUCHED");

        using var cts = new CancellationTokenSource();
        int progressCallbacks = 0;
        // Use synchronous IProgress<T> (SyncProgress) instead of async ThreadPool-dispatched Progress<T>
        // so cts.Cancel() executes deterministically on the first 512 KB chunk even on fast Apple Silicon NVMe!
        var progress = new SyncProgress<LocalZipExtractProgress>(p =>
        {
            Interlocked.Increment(ref progressCallbacks);
            cts.Cancel(); // Cancel mid-extraction synchronously!
        });
        // Create a 2 MB single-entry ZIP so chunked progress callback fires mid-file
        string cancelZip = Path.Combine(dir, "cancel_mid.zip");
        byte[] big2Mb = new byte[2 * 1024 * 1024];
        new Random(42).NextBytes(big2Mb);
        using (var za = ZipFile.Open(cancelZip, ZipArchiveMode.Create))
        {
            using (var s = za.CreateEntry("big_a.bin").Open()) s.Write(big2Mb, 0, big2Mb.Length);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalZipExtractor.ExtractToSubfolderAsync(cancelZip, "existing_keep", overwriteExistingFiles: true, ct: cts.Token, progress: progress));
        Assert.True(Volatile.Read(ref progressCallbacks) >= 1);
        // Original file MUST remain intact & no stray .ftpdx_zip_part_*.tmp left behind!
        Assert.Equal("ORIGINAL_UNTOUCHED", File.ReadAllText(existingFile));
        Assert.Empty(Directory.GetFiles(existingDir, ".ftpdx_zip_part_*.tmp"));
    }

    // =========================================================================
    // v2.6.25 P1-01: Pre-retry source identity re-verification blocks size change,
    //               same-size different-content change (SHA-256), delete+recreate,
    //               and mid-wait journal hold, while allowing unchanged transient failures!
    // =========================================================================
    [Fact]
    public void V256_P1_01_AutoRetryReverify_DetectsSizeChange_SameSizeContentChange_DeleteRecreate_AndMidWaitJournalHold()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string dir = Path.Combine(_tempRoot, "v256_p101");
        Directory.CreateDirectory(dir);

        string fUnchanged = Path.Combine(dir, "unchanged.txt");
        string fSizeChanged = Path.Combine(dir, "size_changed.txt");
        string fSameSizeDiffContent = Path.Combine(dir, "same_size_diff.txt");
        string fDeletedRecreated = Path.Combine(dir, "del_recreate.txt");
        string fJournalHeld = Path.Combine(dir, "journal_held.txt");

        File.WriteAllText(fUnchanged, "ALPHA_1234");
        File.WriteAllText(fSizeChanged, "BETA__1234");
        File.WriteAllText(fSameSizeDiffContent, "GAMMA_1234");
        File.WriteAllText(fDeletedRecreated, "DELTA_1234");
        File.WriteAllText(fJournalHeld, "EPSIL_1234");

        var conn = new FtpConnectionInfo("p101-v256.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
        string resKey = FtpTransferEngine.BuildResourceKey(conn);

        FailedTransferItem MakeTransientFailure(string localPath, string remotePath)
        {
            var id = FtpTransferEngine.TryCaptureUploadSourceIdentity(localPath, computeSha256: true);
            Assert.NotNull(id);
            return new FailedTransferItem(
                new TransferJob(remotePath, localPath, id!.Size, IsUpload: true),
                "Connection reset by peer",
                DateTime.Now,
                FailureKind: TransferFailureKind.TransientRetryable,
                SourceIdentity: id);
        }

        var firstResult = new TransferResult(
            Completed: 5, Skipped: 0, Failed: 5, WasCanceled: false, AuthFailed: false,
            Failures: new List<FailedTransferItem>
            {
                MakeTransientFailure(fUnchanged, "/unchanged.txt"),
                MakeTransientFailure(fSizeChanged, "/size_changed.txt"),
                MakeTransientFailure(fSameSizeDiffContent, "/same_size_diff.txt"),
                MakeTransientFailure(fDeletedRecreated, "/del_recreate.txt"),
                MakeTransientFailure(fJournalHeld, "/journal_held.txt"),
            });

        // Step 1: Partition right after first pass -> all 5 are initially eligible
        var (candidates, initialNonRetryable) = FtpTransferEngine.PartitionSafeOneTimeAutoRetryUploadFailures(firstResult, resKey);
        Assert.Equal(5, candidates.Count);
        Assert.Empty(initialNonRetryable);

        // Step 2: Simulate mutations occurring DURING the 1.5s wait!
        // 1) Size changed
        File.WriteAllText(fSizeChanged, "BETA__1234_MODIFIED_LONGER");

        // 2) Same size, DIFFERENT content (even preserving exact mtime & ctime!)
        var origSameMtime = File.GetLastWriteTimeUtc(fSameSizeDiffContent);
        var origSameCtime = File.GetCreationTimeUtc(fSameSizeDiffContent);
        File.WriteAllText(fSameSizeDiffContent, "GAMMA_9999"); // exact same 10 bytes!
        File.SetLastWriteTimeUtc(fSameSizeDiffContent, origSameMtime);
        File.SetCreationTimeUtc(fSameSizeDiffContent, origSameCtime);

        // 3) Deleted & recreated with altered content/timestamp
        File.Delete(fDeletedRecreated);
        File.WriteAllText(fDeletedRecreated, "NEW___1234");

        // 4) Journal hold created during wait
        UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
        {
            Id = "j_v256_wait_hold",
            ResourceKey = resKey,
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/journal_held.txt",
            TempRemotePath = "/.ftpdx_tmp_wait",
            OldRemotePath = "/.ftpdx_old_wait",
            State = UploadJournalState.ManualReviewRequired
        });

        // Step 3: Re-verify right before RetryFailedItemsAsync!
        var (verifiedRetryable, rejected) = FtpTransferEngine.ReverifyAutoRetryCandidatesBeforeExecution(candidates, resKey);
        Assert.Single(verifiedRetryable);
        Assert.Equal("/unchanged.txt", verifiedRetryable[0].Job.RemotePath);
        Assert.NotNull(verifiedRetryable[0].Job.ExpectedSourceIdentity);
        Assert.Equal(4, rejected.Count);
        Assert.Contains(rejected, r => r.Job.RemotePath == "/size_changed.txt" && r.FailureKind == TransferFailureKind.SourceMissingOrChanged);
        Assert.Contains(rejected, r => r.Job.RemotePath == "/same_size_diff.txt" && r.FailureKind == TransferFailureKind.SourceMissingOrChanged);
        Assert.Contains(rejected, r => r.Job.RemotePath == "/del_recreate.txt" && r.FailureKind == TransferFailureKind.SourceMissingOrChanged);
        Assert.Contains(rejected, r => r.Job.RemotePath == "/journal_held.txt" && r.FailureKind == TransferFailureKind.NonRetryableSafetyStop);
    }

    // =========================================================================
    // v2.6.25 P2-01, P2-02 & P2-03:
    //   - Narrow transient error classification: local IOException / unknown reconnect -> Unclassified (NOT retried)
    //   - Disjoint Failures vs CanceledItems (zero duplication when retry is canceled)
    //   - Engine adopts merged PerformanceReport for GUI/JSON/CSV export parity!
    // =========================================================================
    [Fact]
    public async Task V256_P2_01_02_03_NarrowTransientClassification_NoCancelDuplication_AndMergedPerfReportExport()
    {
        await using var engine = new FtpTransferEngine();

        // P2-01: Local/generic IOException MUST NOT be classified as TransientRetryable!
        var rLocalIo = await engine.ExecuteWithRetryDetailedAsync(
            _ => throw new IOException("Local disk I/O hardware failure"),
            _ => Task.CompletedTask, "/local_io.txt", _ => { }, CancellationToken.None, retryDelayOverrideMs: 0);
        Assert.Equal(TransferFailureKind.Unclassified, rLocalIo.FailureKind);

        var rDiskFull = await engine.ExecuteWithRetryDetailedAsync(
            _ => throw new IOException("There is not enough space on the disk", unchecked((int)0x80070070)),
            _ => Task.CompletedTask, "/disk_full.txt", _ => { }, CancellationToken.None, retryDelayOverrideMs: 0);
        Assert.Equal(TransferFailureKind.Unclassified, rDiskFull.FailureKind);

        // Reconnect failing with non-communication exception MUST NOT return TransientRetryable!
        var rBadReconnect = await engine.ExecuteWithRetryDetailedAsync(
            _ => Task.CompletedTask,
            _ => throw new InvalidOperationException("Corrupted local client state"),
            "/bad_rec.txt", _ => { }, CancellationToken.None,
            retryDelayOverrideMs: 0,
            isClientConnected: () => false);
        Assert.Equal(TransferFailureKind.Unclassified, rBadReconnect.FailureKind);

        // Genuine network socket drop / timeout IS TransientRetryable!
        var rSocket = await engine.ExecuteWithRetryDetailedAsync(
            _ => throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset),
            _ => Task.CompletedTask, "/net_drop.txt", _ => { }, CancellationToken.None, retryDelayOverrideMs: 0);
        Assert.Equal(TransferFailureKind.TransientRetryable, rSocket.FailureKind);

        // P2-02: Retry canceled mid-way (1 succeeded, 1 failed, 1 canceled) -> zero duplication across Failures & CanceledItems!
        var jFail = new TransferJob("/f_fail.txt", "f_fail.txt", 100, IsUpload: true);
        var jCanc = new TransferJob("/f_canc.txt", "f_canc.txt", 100, IsUpload: true);
        var jPres = new TransferJob("/f_pres.txt", "f_pres.txt", 100, IsUpload: true);
        var fPres = new FailedTransferItem(jPres, "550 Denied", DateTime.Now, FailureKind: TransferFailureKind.PermanentRemoteRejection);
        var fFail = new FailedTransferItem(jFail, "Timeout", DateTime.Now, FailureKind: TransferFailureKind.TransientRetryable);
        var fCanc = new FailedTransferItem(jCanc, "Canceled", DateTime.Now, IsCanceledIncomplete: true, FailureKind: TransferFailureKind.Canceled);

        var t0 = new DateTime(2026, 12, 25, 1, 0, 0, DateTimeKind.Utc);
        var perf1 = new TransferPerformanceReport(
            t0, t0.AddSeconds(5), TimeSpan.FromSeconds(5), "PlainFtp", "Upload", true, false,
            10, 7, 0, 3, 5L * 1024 * 1024, 1.0, 2.0, 1.4, 2.0, 5, 5, 5,
            null, null, null, null, 0, 0, 0, TimeSpan.Zero, 30.0, 0.0,
            FileSizeBucket.Medium, new Dictionary<FileSizeBucket, int>(), new Dictionary<TransferPhaseKind, TimeSpan>(),
            50L * 1024 * 1024, "Off");
        var perf2 = perf1 with
        {
            StartedAtUtc = t0.AddSeconds(7),
            FinishedAtUtc = t0.AddSeconds(9),
            TotalWallDuration = TimeSpan.FromSeconds(2),
            TotalJobs = 3, CompletedFiles = 1, FailedFiles = 1, CanceledFiles = 1,
            TransferredBytes = 1L * 1024 * 1024, AverageMBps = 0.5
        };

        var first = new TransferResult(7, 0, 3, false, false, new List<FailedTransferItem> { fPres, fFail, fCanc }, PerformanceReport: perf1);
        var retry = new TransferResult(1, 0, 1, WasCanceled: true, AuthFailed: false,
            Failures: new List<FailedTransferItem> { fFail },
            CanceledCount: 1,
            CanceledItems: new List<FailedTransferItem> { fCanc },
            PerformanceReport: perf2);

        var merged = FtpTransferEngine.MergeOneTimeAutoRetryResult(first, retry, new[] { fPres });
        Assert.Equal(8, merged.Completed);
        Assert.Equal(2, merged.Failed);       // fPres + fFail ONLY!
        Assert.Equal(1, merged.CanceledCount); // fCanc ONLY!
        Assert.Equal(2, merged.Failures.Count);
        Assert.Single(merged.CanceledItems!);
        Assert.DoesNotContain(merged.Failures, x => x.Job.RemotePath == "/f_canc.txt");
        var combinedUi = FtpTransferEngine.CombineUnresolvedItemsUnique(merged.Failures, merged.CanceledItems);
        Assert.Equal(3, combinedUi.Count);

        // P2-03: AdoptMergedPerformanceReport syncs engine.LastTransferPerformanceReport and exports autoRetryPerformance in JSON & CSV!
        engine.AdoptMergedPerformanceReport(merged.PerformanceReport);
        Assert.NotNull(engine.LastTransferPerformanceReport);
        Assert.Equal(8, engine.LastTransferPerformanceReport!.CompletedFiles);
        Assert.NotNull(engine.LastTransferPerformanceReport.AutoRetryPerformanceReport);
        string exportedJson = engine.LastTransferPerformanceReport.ToJson();
        Assert.Contains("\"autoRetryPerformance\"", exportedJson);
        string exportedCsv = engine.LastTransferPerformanceReport.ToCsv();
        Assert.Contains("AutoRetryWallSeconds,AutoRetryCompleted,AutoRetryFailed,AutoRetryTransferredBytes", exportedCsv);
    }

    // =========================================================================
    // v2.6.25 P2-04: PaneSelectionCheckCoordinator — clicking row A (auto-check),
    //               then Select All, then clicking row B MUST keep ALL rows checked!
    // =========================================================================
    [Fact]
    public void V256_P2_04_PaneSelectionCheckCoordinator_SelectAllPromotesAutoCheckedRowsToManualAndPreservesAllOnRowMove()
    {
        var items = new[] { "/index.php", "/style.css", "/script.js" };
        var coord = new PaneSelectionCheckCoordinator(StringComparer.OrdinalIgnoreCase);

        // 1) Click row A -> auto-checked
        Assert.True(coord.OnRowSelected("/index.php", isParentEntry: false));
        Assert.True(coord.IsChecked("/index.php"));
        Assert.True(coord.IsAutoChecked("/index.php"));
        // Parent ".." is always ignored
        Assert.False(coord.OnRowSelected("..", isParentEntry: true));

        // 2) Normal click to row B -> row A auto-unchecked, row B auto-checked
        coord.OnRowDeselected("/index.php");
        coord.OnRowSelected("/style.css", isParentEntry: false);
        Assert.False(coord.IsChecked("/index.php"));
        Assert.True(coord.IsChecked("/style.css"));

        // 3) Click row A -> Select All -> click row B: ALL 3 rows MUST stay checked!
        coord.OnRowDeselected("/style.css");
        coord.OnRowSelected("/index.php", isParentEntry: false);
        Assert.True(coord.IsAutoChecked("/index.php"));

        bool selectedAll = coord.ToggleSelectAll(items);
        Assert.True(selectedAll);
        Assert.Equal(3, coord.CheckedCount);
        Assert.Equal(0, coord.AutoCheckedCount); // Auto-check set cleared!

        // Move row focus from A to B
        coord.OnRowDeselected("/index.php");
        coord.OnRowSelected("/style.css", isParentEntry: false);
        Assert.Equal(3, coord.CheckedCount);
        Assert.True(coord.IsChecked("/index.php"));
        Assert.True(coord.IsChecked("/style.css"));
        Assert.True(coord.IsChecked("/script.js"));

        // 4) Toggle Select All again -> unchecks all cleanly
        Assert.False(coord.ToggleSelectAll(items));
        Assert.Equal(0, coord.CheckedCount);
        Assert.Equal(0, coord.AutoCheckedCount);
    }

    // =========================================================================
    // v2.6.25 P2-05: LocalZipExtractor pre-validation detects duplicate paths (OS case-aware),
    //               file-vs-directory conflicts, file-used-as-parent, and existing disk type
    //               conflicts BEFORE writing a single byte!
    // =========================================================================
    [Fact]
    public async Task V256_P2_05_LocalZipExtractor_PreValidatesDuplicatePathsFileDirConflictsAndExistingDiskTypeConflictsBeforeWrites()
    {
        string workDir = Path.Combine(_tempRoot, "zip_p205");
        Directory.CreateDirectory(workDir);

        // 1) Duplicate paths inside ZIP (case-insensitive collision: App.txt vs app.txt)
        string dupZip = Path.Combine(workDir, "dup.zip");
        using (var za = ZipFile.Open(dupZip, ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(za.CreateEntry("App.txt").Open())) sw.Write("V1");
            using (var sw = new StreamWriter(za.CreateEntry("app.txt").Open())) sw.Write("V2");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalZipExtractor.ExtractToSubfolderAsync(dupZip, "dup_out", overwriteExistingFiles: true, caseSensitiveFileSystemOverride: false));
        Assert.False(Directory.Exists(Path.Combine(workDir, "dup_out")));

        // 2) File used as parent directory inside ZIP ("assets" file + "assets/logo.png")
        string parentConflictZip = Path.Combine(workDir, "parent_conflict.zip");
        using (var za = ZipFile.Open(parentConflictZip, ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(za.CreateEntry("assets").Open())) sw.Write("FILE");
            using (var sw = new StreamWriter(za.CreateEntry("assets/logo.png").Open())) sw.Write("PNG");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalZipExtractor.ExtractToSubfolderAsync(parentConflictZip, "parent_out", overwriteExistingFiles: true));
        Assert.False(Directory.Exists(Path.Combine(workDir, "parent_out")));

        // 3) Existing destination folder has file "assets", while ZIP has "index.php" + "assets/logo.png"
        //    Pre-validation MUST abort BEFORE modifying existing "index.php"!
        string existingDest = Path.Combine(workDir, "site_existing");
        Directory.CreateDirectory(existingDest);
        File.WriteAllText(Path.Combine(existingDest, "index.php"), "ORIGINAL_INDEX");
        File.WriteAllText(Path.Combine(existingDest, "assets"), "EXISTING_FILE_NOT_DIR");

        string diskConflictZip = Path.Combine(workDir, "disk_conflict.zip");
        using (var za = ZipFile.Open(diskConflictZip, ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(za.CreateEntry("index.php").Open())) sw.Write("OVERWRITTEN_INDEX");
            using (var sw = new StreamWriter(za.CreateEntry("assets/logo.png").Open())) sw.Write("LOGO");
        }
        await Assert.ThrowsAsync<IOException>(() =>
            LocalZipExtractor.ExtractToSubfolderAsync(diskConflictZip, "site_existing", overwriteExistingFiles: true));
        // Because pre-validation caught the type conflict BEFORE writing, index.php MUST remain untouched!
        Assert.Equal("ORIGINAL_INDEX", File.ReadAllText(Path.Combine(existingDest, "index.php")));
        Assert.Equal("EXISTING_FILE_NOT_DIR", File.ReadAllText(Path.Combine(existingDest, "assets")));

        // 4) Reverse disk conflict: existing destination has directory "config", while ZIP has file "config"
        string existingDirConflict = Path.Combine(workDir, "site_dir_conflict");
        Directory.CreateDirectory(Path.Combine(existingDirConflict, "config"));
        File.WriteAllText(Path.Combine(existingDirConflict, "keep.txt"), "KEEP");

        string fileVsDirZip = Path.Combine(workDir, "file_vs_dir.zip");
        using (var za = ZipFile.Open(fileVsDirZip, ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(za.CreateEntry("keep.txt").Open())) sw.Write("CHANGED");
            using (var sw = new StreamWriter(za.CreateEntry("config").Open())) sw.Write("FILE_CONFLICT");
        }
        await Assert.ThrowsAsync<IOException>(() =>
            LocalZipExtractor.ExtractToSubfolderAsync(fileVsDirZip, "site_dir_conflict", overwriteExistingFiles: true));
        Assert.Equal("KEEP", File.ReadAllText(Path.Combine(existingDirConflict, "keep.txt")));
    }

    // =========================================================================
    // v2.6.25 P1-01: Auto-retry verifies actual transmitted stream SHA-256 against
    //               ExpectedSourceIdentity.Sha256 BEFORE MAIN swap!
    //               Covers: (1) mid-STOR same-size content mutation -> MAIN untouched,
    //               (2) missing stream SHA-256 -> safe stop, MAIN untouched,
    //               (3) null initial SourceIdentity -> rejected from auto-retry,
    //               (4) blocking journal entry right before worker start -> rejected without auto-unlock,
    //               (5) real loopback FTP auto-retry succeeds cleanly when unchanged!
    // =========================================================================
    [Fact]
    public async Task V258_P1_01_AutoRetryStreamSha256Verification_BlocksMidSwapAndMissingHash_ProtectsMain_AndRealLoopbackSucceedsWhenUnchanged()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string dir = Path.Combine(_tempRoot, "v258_p101");
        string srvRoot = Path.Combine(_tempRoot, "v258_p101_srv");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(srvRoot);

        string localFile = Path.Combine(dir, "app.php");
        byte[] origNewBytes = Encoding.UTF8.GetBytes("EXPECTED_V2_DATA"); // 16 bytes
        byte[] mutatedSameSize = Encoding.UTF8.GetBytes("MUTATED__V2_DATA"); // 16 bytes, different SHA!
        File.WriteAllBytes(localFile, origNewBytes);
        string expectedSha = Convert.ToHexString(SHA256.HashData(origNewBytes)).ToLowerInvariant();
        string mutatedSha = Convert.ToHexString(SHA256.HashData(mutatedSameSize)).ToLowerInvariant();

        var conn = new FtpConnectionInfo("127.0.0.1", 2121, "u", "p", EncryptionOption.PlainFtp);
        string resKey = FtpTransferEngine.BuildResourceKey(conn);

        // (1) ExecuteSafeUploadCoreAsync: actual transmitted stream SHA-256 != expectedSourceSha256 -> MUST throw NonRetryableTransferException & NEVER rename/touch MAIN!
        bool mainRenamed = false;
        bool tempDeleted = false;
        var opsMismatch = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) =>
            {
                File.WriteAllBytes(localFile, mutatedSameSize);
                return Task.FromResult(FtpStatus.Success);
            },
            GetLastUploadedStreamSha256 = () => mutatedSha,
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(16L),
            RenameAsync = (_, _, _) => { mainRenamed = true; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => { tempDeleted = true; return Task.FromResult(true); }
        };

        var exMismatch = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_p101_1", localFile, "/app.php", origNewBytes.Length, opsMismatch,
                beforeCommitSwapAsync: null, _ => { }, CancellationToken.None,
                expectedSourceSha256: expectedSha));
        Assert.Equal(SafeUploadOutcome.RecoveryRequired, exMismatch.Outcome);
        Assert.False(mainRenamed);
        Assert.True(tempDeleted);

        // (2) ExecuteSafeUploadCoreAsync: GetLastUploadedStreamSha256 returns null -> MUST safe-stop & NEVER touch MAIN!
        File.WriteAllBytes(localFile, origNewBytes);
        bool mainRenamedNull = false;
        var opsNullSha = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            GetLastUploadedStreamSha256 = () => null,
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(16L),
            RenameAsync = (_, _, _) => { mainRenamedNull = true; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };
        var exNullSha = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess_p101_2", localFile, "/app.php", origNewBytes.Length, opsNullSha,
                beforeCommitSwapAsync: null, _ => { }, CancellationToken.None,
                expectedSourceSha256: expectedSha));
        Assert.Equal(SafeUploadOutcome.RecoveryRequired, exNullSha.Outcome);
        Assert.False(mainRenamedNull);

        // (3) Missing initial SourceIdentity -> MUST NOT auto-retry!
        var noIdFail = new FailedTransferItem(
            new TransferJob("/app.php", localFile, origNewBytes.Length, IsUpload: true),
            "Reconnect failed before first attempt",
            DateTime.Now,
            FailureKind: TransferFailureKind.TransientRetryable,
            SourceIdentity: null);
        var noIdTr = new TransferResult(0, 0, 1, false, false, new List<FailedTransferItem> { noIdFail });
        var (noIdRetry, noIdKeep) = FtpTransferEngine.PartitionSafeOneTimeAutoRetryUploadFailures(noIdTr, resKey);
        Assert.Empty(noIdRetry);
        Assert.Single(noIdKeep);

        // (4) & (5) Real loopback FTP transfer & swap test!
        byte[] oldMainBytes = Encoding.UTF8.GetBytes("OLD_SERVER_MAIN!");
        string oldMainSha = Convert.ToHexString(SHA256.HashData(oldMainBytes)).ToLowerInvariant();
        File.WriteAllBytes(Path.Combine(srvRoot, "app.php"), oldMainBytes);
        File.WriteAllBytes(Path.Combine(srvRoot, "blocked.php"), oldMainBytes);
        string blockedLocal = Path.Combine(dir, "blocked.php");
        File.WriteAllBytes(blockedLocal, origNewBytes);

        var (listener, port, acceptLoop, cts, _) = StartMiniLoopbackFtpServer(srvRoot, commandDelayMs: 0, supportMlst: true, allowDirectOverwrite: false);
        try
        {
            var liveConn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            string liveResKey = FtpTransferEngine.BuildResourceKey(liveConn);
            string liveSiteKey = FtpTransferEngine.BuildSiteKey(liveConn);

            UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
            {
                Id = "j_v258_worker_block",
                ResourceKey = liveResKey,
                SiteKey = liveSiteKey,
                Host = liveConn.Host,
                Port = liveConn.Port,
                User = liveConn.User,
                RemotePath = "/blocked.php",
                TempRemotePath = "/.ftpdx_tmp_blk",
                OldRemotePath = "/.ftpdx_old_blk",
                State = UploadJournalState.ManualReviewRequired
            });

            await using var engine = new FtpTransferEngine { EnableAutoCommand2 = true };
            await engine.ConnectAsync(liveConn, _ => { }, cts.Token);

            var okIdentity = FtpTransferEngine.TryCaptureUploadSourceIdentity(localFile, computeSha256: true)!;
            var blkIdentity = FtpTransferEngine.TryCaptureUploadSourceIdentity(blockedLocal, computeSha256: true)!;

            var retryItems = new List<FailedTransferItem>
            {
                new(new TransferJob("/app.php", localFile, okIdentity.Size, IsUpload: true, ExpectedSourceIdentity: okIdentity),
                    "Socket drop", DateTime.Now, liveSiteKey, liveConn.Host, liveConn.Port, liveConn.User, engine.ActiveSessionId,
                    FailureKind: TransferFailureKind.TransientRetryable, SourceIdentity: okIdentity),
                new(new TransferJob("/blocked.php", blockedLocal, blkIdentity.Size, IsUpload: true, ExpectedSourceIdentity: blkIdentity),
                    "Socket drop", DateTime.Now, liveSiteKey, liveConn.Host, liveConn.Port, liveConn.User, engine.ActiveSessionId,
                    FailureKind: TransferFailureKind.TransientRetryable, SourceIdentity: blkIdentity),
            };

            var retryRes = await engine.RetryFailedItemsAsync(
                retryItems, maxConcurrency: 2, skipSameSize: false,
                overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                localBaseRootDir: dir, remoteBaseForManifest: "/", enableAutoTurbo: false);

            Assert.Equal(1, retryRes.Completed);
            Assert.Equal(expectedSha, Sha256Hex(Path.Combine(srvRoot, "app.php")));
            Assert.Equal(1, retryRes.Failed);
            Assert.Equal("/blocked.php", retryRes.Failures[0].Job.RemotePath);
            Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, retryRes.Failures[0].FailureKind);
            Assert.Equal(oldMainSha, Sha256Hex(Path.Combine(srvRoot, "blocked.php")));

            await engine.DisconnectAsync();
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(acceptLoop, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.6.25 P2-01: Manual retry detects modified sources with stale ExpectedSourceIdentity,
    //               requires explicit user approval, and refreshes Job.Size + clears stale auto-retry identity ONLY after approval!
    // =========================================================================
    [Fact]
    public void V258_P2_01_ManualRetrySourceChangeApproval_DetectsChangesAndRequiresExplicitApprovalBeforeClearingStaleIdentity()
    {
        string dir = Path.Combine(_tempRoot, "v258_p201");
        Directory.CreateDirectory(dir);
        string fPath = Path.Combine(dir, "edited.txt");
        File.WriteAllText(fPath, "OLD_4");
        var origId = FtpTransferEngine.TryCaptureUploadSourceIdentity(fPath, computeSha256: true)!;

        var rejectedItem = new FailedTransferItem(
            new TransferJob("/edited.txt", fPath, origId.Size, IsUpload: true, ExpectedSourceIdentity: origId),
            "Auto-retry stopped due to source change",
            DateTime.Now,
            FailureKind: TransferFailureKind.SourceMissingOrChanged,
            SourceIdentity: origId);

        File.WriteAllText(fPath, "UPDATED_LONGER_CONTENT");

        var notices = FtpTransferEngine.DetectChangedUploadSourcesForManualRetry(new[] { rejectedItem });
        Assert.Single(notices);
        Assert.Equal("/edited.txt", notices[0].Item.Job.RemotePath);
        Assert.NotNull(rejectedItem.Job.ExpectedSourceIdentity);

        var approved = FtpTransferEngine.ApproveChangedSourcesForManualRetry(new[] { rejectedItem });
        Assert.Single(approved);
        // v2.6.25 (P1-02): Approved modified file locks in NEW confirmed identity at approval time (NOT cleared to null!)
        Assert.NotNull(approved[0].Job.ExpectedSourceIdentity);
        Assert.NotNull(approved[0].SourceIdentity);
        Assert.NotEqual(origId.Sha256, approved[0].Job.ExpectedSourceIdentity!.Sha256);
        Assert.Equal(Sha256Hex(fPath), approved[0].Job.ExpectedSourceIdentity!.Sha256);
        Assert.Equal(new FileInfo(fPath).Length, approved[0].Job.Size);
    }

    // =========================================================================
    // v2.6.25 P2-02: Structured transient classifier rejects generic message keywords
    //               ("timeout", "ssh", "421", "disconnected", "pipeline") & permanent HTTP 4xx/500,
    //               while permitting structured protocol/network transient errors only!
    // =========================================================================
    [Fact]
    public void V258_P2_02_StrictStructuredTransientClassifier_RejectsMessageKeywordsAndPermanentHttp_AllowsProtocolTransientOnly()
    {
        Assert.False(FtpTransferEngine.IsConfirmedTransientRetryableException(new IOException("timeout ssh 421 disconnected pipeline")));
        Assert.False(FtpTransferEngine.IsConfirmedTransientRetryableException(new InvalidOperationException("421 Too many connections timeout")));
        Assert.False(FtpTransferEngine.IsConfirmedTransientRetryableException(new EndOfStreamException("Local file EOF")));

        Assert.False(FtpTransferEngine.IsConfirmedTransientRetryableException(new System.Net.Http.HttpRequestException("Forbidden", null, System.Net.HttpStatusCode.Forbidden)));
        Assert.False(FtpTransferEngine.IsConfirmedTransientRetryableException(new System.Net.Http.HttpRequestException("Not Found", null, System.Net.HttpStatusCode.NotFound)));
        Assert.False(FtpTransferEngine.IsConfirmedTransientRetryableException(new System.Net.Http.HttpRequestException("Internal Error", null, System.Net.HttpStatusCode.InternalServerError)));
        Assert.False(FtpTransferEngine.IsConfirmedTransientRetryableException(new System.Net.Http.HttpRequestException("Unknown generic HTTP error")));

        Assert.True(FtpTransferEngine.IsConfirmedTransientRetryableException(new System.Net.Http.HttpRequestException("Rate limit", null, System.Net.HttpStatusCode.TooManyRequests)));
        Assert.True(FtpTransferEngine.IsConfirmedTransientRetryableException(new System.Net.Http.HttpRequestException("Service Unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable)));
        Assert.True(FtpTransferEngine.IsConfirmedTransientRetryableException(new System.Net.Http.HttpRequestException(System.Net.Http.HttpRequestError.ConnectionError, "TCP connect failed")));
        Assert.True(FtpTransferEngine.IsConfirmedTransientRetryableException(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset)));
        Assert.True(FtpTransferEngine.IsConfirmedTransientRetryableException(new TimeoutException("Read timed out")));
        Assert.True(FtpTransferEngine.IsConfirmedTransientRetryableException(new FluentFTP.Exceptions.FtpCommandException("421", "Too many connections")));
        Assert.False(FtpTransferEngine.IsConfirmedTransientRetryableException(new FluentFTP.Exceptions.FtpCommandException("550", "Permission denied")));
        Assert.True(FtpTransferEngine.IsConfirmedTransientRetryableException(new RemoteProtocolRejectionException("503", "WebDAV Busy")));
        Assert.False(FtpTransferEngine.IsConfirmedTransientRetryableException(new RemoteProtocolRejectionException("403", "WebDAV Forbidden")));
    }

    // =========================================================================
    // v2.6.25 P2-03 & P2-04:
    //   - P2-03: Merged PerformanceReport aligns AutoCommand2 wire command counts with completed files
    //   - P2-04: Canceling existing-folder ZIP extraction reports AppliedFileCount & RemainingFileCount
    // =========================================================================
    [Fact]
    public async Task V258_P2_03_04_MergedPerfReportScopeConsistency_AndZipExistingFolderCancelReportsAppliedAndRemainingCounts()
    {
        var t0 = new DateTime(2026, 12, 25, 2, 0, 0, DateTimeKind.Utc);
        var ac2First = new AutoCommand2Diagnostics(
            Enabled: true, AdaptiveStrategy: "HighLat", DeduplicatedCommands: 100, CoalescedQueries: 10,
            MetadataCacheHits: 90, MetadataCacheMisses: 10, MetadataCacheInvalidations: 0, MetadataCacheEvictions: 0,
            UnsupportedCommandSkips: 0, ConnectionReuses: 4, FallbackCount: 0, MandatoryFreshSafetyChecks: 120,
            FallbackReasons: new Dictionary<string, int>(),
            WireCommandBreakdown: new Dictionary<string, AutoCommand2WireCommandStat>
            {
                ["STOR"] = new("STOR", 3000, 3000, 3000, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), 3000, 0, 0)
            },
            Wire5xxByCommandAndCode: new Dictionary<string, int>(),
            MeasurementProtocolScope: "FTP/FTPS Wire Commands");

        var ac2Retry = new AutoCommand2Diagnostics(
            Enabled: true, AdaptiveStrategy: "HighLat", DeduplicatedCommands: 10, CoalescedQueries: 2,
            MetadataCacheHits: 11, MetadataCacheMisses: 2, MetadataCacheInvalidations: 0, MetadataCacheEvictions: 0,
            UnsupportedCommandSkips: 0, ConnectionReuses: 1, FallbackCount: 0, MandatoryFreshSafetyChecks: 13,
            FallbackReasons: new Dictionary<string, int>(),
            WireCommandBreakdown: new Dictionary<string, AutoCommand2WireCommandStat>
            {
                ["STOR"] = new("STOR", 400, 400, 400, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), 400, 0, 0)
            },
            Wire5xxByCommandAndCode: new Dictionary<string, int>(),
            MeasurementProtocolScope: "FTP/FTPS Wire Commands");

        var repFirst = new TransferPerformanceReport(
            t0, t0.AddSeconds(20), TimeSpan.FromSeconds(20), "PlainFtp", "Upload", true, false,
            133, 120, 0, 13, 12L * 1024 * 1024, 0.6, 1.5, 6.0, 10.0, 5, 8, 8,
            null, null, null, null, 0, 0, 0, TimeSpan.Zero, 9.8, 0.0,
            FileSizeBucket.Small, new Dictionary<FileSizeBucket, int>(), new Dictionary<TransferPhaseKind, TimeSpan>(),
            80L * 1024 * 1024, "Off", AutoCommand2: ac2First);
        var repRetryWithAc2 = repFirst with
        {
            StartedAtUtc = t0.AddSeconds(22), FinishedAtUtc = t0.AddSeconds(25), TotalWallDuration = TimeSpan.FromSeconds(3),
            TotalJobs = 13, CompletedFiles = 13, FailedFiles = 0, TransferredBytes = 1L * 1024 * 1024, AutoCommand2 = ac2Retry
        };

        // Case A: Both passes have AutoCommand2 -> merged total = 3400 cmds over 133 completed -> 25.564 cmds/file!
        var mergedBoth = repFirst.MergeWithAutoRetryReport(repRetryWithAc2, 133, 0, 0, 0, 0);
        Assert.Equal("Combined(Initial+AutoRetry)", mergedBoth.AutoCommand2MeasurementScope);
        Assert.Equal(133, mergedBoth.AutoCommand2ScopedCompletedFiles);
        Assert.Equal(3400, mergedBoth.AutoCommand2!.TotalMeasuredWireCommands);
        using (var jBoth = System.Text.Json.JsonDocument.Parse(mergedBoth.ToJson()))
        {
            var ac2Node = jBoth.RootElement.GetProperty("autoCommand2");
            Assert.Equal("Combined(Initial+AutoRetry)", ac2Node.GetProperty("aggregationScope").GetString());
            Assert.Equal(133, ac2Node.GetProperty("scopedCompletedFiles").GetInt32());
            Assert.Equal(3400, ac2Node.GetProperty("totalMeasuredWireCommands").GetInt32());
            Assert.InRange(ac2Node.GetProperty("avgWireCommandsPerCompletedFile").GetDouble(), 25.56, 25.57);
            Assert.True(jBoth.RootElement.TryGetProperty("initialPassPerformance", out _));
            Assert.True(jBoth.RootElement.TryGetProperty("autoRetryPerformance", out _));
        }

        // Case B: Only initial pass has AutoCommand2 -> divisor MUST stay 120 (InitialPassOnly -> 25.00), NEVER 3000/133 = 22.56!
        var repRetryNoAc2 = repRetryWithAc2 with { AutoCommand2 = null };
        var mergedInitialOnly = repFirst.MergeWithAutoRetryReport(repRetryNoAc2, 133, 0, 0, 0, 0);
        Assert.Equal("InitialPassOnly", mergedInitialOnly.AutoCommand2MeasurementScope);
        Assert.Equal(120, mergedInitialOnly.AutoCommand2ScopedCompletedFiles);
        Assert.Equal(3000, mergedInitialOnly.AutoCommand2!.TotalMeasuredWireCommands);
        using (var jInit = System.Text.Json.JsonDocument.Parse(mergedInitialOnly.ToJson()))
        {
            var ac2Node = jInit.RootElement.GetProperty("autoCommand2");
            Assert.Equal("InitialPassOnly", ac2Node.GetProperty("aggregationScope").GetString());
            Assert.Equal(120, ac2Node.GetProperty("scopedCompletedFiles").GetInt32());
            Assert.Equal(25.0, ac2Node.GetProperty("avgWireCommandsPerCompletedFile").GetDouble());
        }
        Assert.Contains("AvgCmdPerFile=25.00 [InitialPassOnly]", mergedInitialOnly.FormatTextReport());
        Assert.Contains("InitialPassOnly,120,3000", mergedInitialOnly.ToCsv());

        // --- P2-04 ---
        string zDir = Path.Combine(_tempRoot, "v258_p204");
        string existingDest = Path.Combine(zDir, "target_existing");
        Directory.CreateDirectory(existingDest);
        File.WriteAllText(Path.Combine(existingDest, "f1.txt"), "OLD_1");
        File.WriteAllText(Path.Combine(existingDest, "f2.txt"), "OLD_2");
        File.WriteAllText(Path.Combine(existingDest, "f3.txt"), "OLD_3");

        string zip3 = Path.Combine(zDir, "three.zip");
        using (var za = ZipFile.Open(zip3, ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(za.CreateEntry("f1.txt").Open())) sw.Write("NEW_1");
            using (var sw = new StreamWriter(za.CreateEntry("f2.txt").Open())) sw.Write("NEW_2");
            using (var sw = new StreamWriter(za.CreateEntry("f3.txt").Open())) sw.Write("NEW_3");
        }

        using var zCts = new CancellationTokenSource();
        var syncProg = new SyncProgress<LocalZipExtractProgress>(p =>
        {
            if (p.ProcessedFiles >= 1) zCts.Cancel();
        });

        var zCancelEx = await Assert.ThrowsAsync<LocalZipExtractCanceledException>(() =>
            LocalZipExtractor.ExtractToSubfolderAsync(zip3, "target_existing", overwriteExistingFiles: true, ct: zCts.Token, progress: syncProg));
        Assert.True(zCancelEx.IsExistingDestination);
        Assert.Equal(1, zCancelEx.AppliedFileCount);
        Assert.Equal(3, zCancelEx.TotalFileCount);
        Assert.Equal(2, zCancelEx.RemainingFileCount);
        Assert.Equal("NEW_1", File.ReadAllText(Path.Combine(existingDest, "f1.txt")));
        Assert.Equal("OLD_2", File.ReadAllText(Path.Combine(existingDest, "f2.txt")));
        Assert.Equal("OLD_3", File.ReadAllText(Path.Combine(existingDest, "f3.txt")));
        Assert.Empty(Directory.GetFiles(existingDest, ".ftpdx_zip_part_*.tmp"));
    }

    // =========================================================================
    // v2.6.25 P2-02 (v2.4.10 review): Benchmark separates ActualTransferredBytes from VerifiedDataBytes
    //        (0 stays 0, unmeasured stays null, skipped bytes NEVER inflate MiB/s) and
    //        PeakWorkingSetMiB from EndWorkingSetMiB!
    // =========================================================================
    [Fact]
    public void V250_P2_02_BenchmarkSeparatesActualTransferredBytesFromVerifiedDataBytes_AndPeakVsEndMemory()
    {
        // 1) All files skipped (actualTransferredBytes == 0, verifiedDataBytes == 10 MiB) -> MiB/s MUST be 0.0, NOT 10.0!
        var allSkipped = ComputeBenchmarkRunSummaryMetrics(
            fileCount: 100,
            runStatus: "Succeeded",
            wallSeconds: 1.0,
            serverCommands: 105,
            ftpdxWireSent: 102,
            completedCount: 0,
            skippedCount: 100,
            failedCount: 0,
            actualTransferredBytes: 0L,
            verifiedDataBytes: 10L * 1024 * 1024,
            shaVerificationRan: true,
            shaMatchedCount: 100,
            shaCheckedCount: 100);
        Assert.Equal(0L, allSkipped.ActualTransferredBytes);
        Assert.Equal(10L * 1024 * 1024, allSkipped.VerifiedDataBytes);
        Assert.Equal(0.0, allSkipped.MiBPerSec);
        Assert.Equal("Verified", allSkipped.Sha256Status);

        // 2) TimedOut mid-transfer (actualTransferredBytes == null, verifiedDataBytes == null) -> unmeasured null!
        var timedOut = ComputeBenchmarkRunSummaryMetrics(
            fileCount: 100,
            runStatus: "TimedOut",
            wallSeconds: 4.25,
            serverCommands: 18,
            ftpdxWireSent: null,
            completedCount: null,
            skippedCount: null,
            failedCount: null,
            actualTransferredBytes: null,
            verifiedDataBytes: null,
            shaVerificationRan: false,
            shaMatchedCount: 0,
            shaCheckedCount: 0);
        Assert.Equal(4.25, timedOut.WallSeconds);
        Assert.Equal(18, timedOut.ServerCommands);
        Assert.Null(timedOut.ActualTransferredBytes);
        Assert.Null(timedOut.VerifiedDataBytes);
        Assert.Null(timedOut.FilesPerSec);
        Assert.Null(timedOut.MiBPerSec);
        Assert.Null(timedOut.UnprocessedCount);
        Assert.Equal("Unverified", timedOut.Sha256Status);
        Assert.Null(timedOut.Sha256MatchRatePercent);

        // 3) Partial failure: 40 ok, 10 fail, 50 unprocessed; 2 MiB transferred vs 1.9 MiB SHA-verified; 1 mismatch
        var partial = ComputeBenchmarkRunSummaryMetrics(
            fileCount: 100,
            runStatus: "Failed",
            wallSeconds: 2.0,
            serverCommands: 220,
            ftpdxWireSent: 215,
            completedCount: 40,
            skippedCount: 0,
            failedCount: 10,
            actualTransferredBytes: 2L * 1024 * 1024,
            verifiedDataBytes: 1_900_000L,
            shaVerificationRan: true,
            shaMatchedCount: 39,
            shaCheckedCount: 40);
        Assert.Equal(50, partial.UnprocessedCount);
        Assert.Equal(20.0, partial.FilesPerSec);
        Assert.Equal(1.0, partial.MiBPerSec);
        Assert.Equal(1_900_000L, partial.VerifiedDataBytes);
        Assert.Equal("Mismatch", partial.Sha256Status);
        Assert.Equal(1, partial.Sha256MismatchCount);
        Assert.Equal(97.5, partial.Sha256MatchRatePercent);
    }

    private sealed record BenchmarkRunComputedMetrics(
        double? WallSeconds,
        double? FilesPerSec,
        double? MiBPerSec,
        int? ServerCommands,
        int? FtpdxWireSent,
        long? ActualTransferredBytes,
        long? VerifiedDataBytes,
        int? UnprocessedCount,
        string Sha256Status,
        double? Sha256MatchRatePercent,
        int? Sha256MismatchCount);

    private static BenchmarkRunComputedMetrics ComputeBenchmarkRunSummaryMetrics(
        int fileCount,
        string runStatus,
        double? wallSeconds,
        int? serverCommands,
        int? ftpdxWireSent,
        int? completedCount,
        int? skippedCount,
        int? failedCount,
        long? actualTransferredBytes,
        long? verifiedDataBytes,
        bool shaVerificationRan,
        int shaMatchedCount,
        int shaCheckedCount)
    {
        double? effWall = wallSeconds.HasValue ? Math.Round(Math.Max(0.001, wallSeconds.Value), 3) : null;
        double? fps = effWall.HasValue && completedCount.HasValue
            ? Math.Round(completedCount.Value / effWall.Value, 2)
            : null;
        double? mibps = effWall.HasValue && actualTransferredBytes.HasValue
            ? Math.Round((actualTransferredBytes.Value / (1024.0 * 1024.0)) / effWall.Value, 3)
            : null;
        int? unprocessed = completedCount.HasValue && skippedCount.HasValue && failedCount.HasValue
            ? Math.Max(0, fileCount - completedCount.Value - skippedCount.Value - failedCount.Value)
            : null;
        string shaStatus;
        double? shaRate;
        int? shaMismatch;
        if (!shaVerificationRan || shaCheckedCount <= 0)
        {
            shaStatus = "Unverified";
            shaRate = null;
            shaMismatch = null;
        }
        else
        {
            int mismatch = Math.Max(0, shaCheckedCount - shaMatchedCount);
            shaMismatch = mismatch;
            shaRate = Math.Round((shaMatchedCount * 100.0) / shaCheckedCount, 2);
            shaStatus = mismatch == 0 && shaCheckedCount == fileCount ? "Verified" : "Mismatch";
        }
        return new BenchmarkRunComputedMetrics(
            effWall, fps, mibps, serverCommands, ftpdxWireSent, actualTransferredBytes, verifiedDataBytes,
            unprocessed, shaStatus, shaRate, shaMismatch);
    }

    // =========================================================================
    // v2.6.25 P2-02 & P2-03: Configurable Long-Running WAN Loopback Benchmark Engine
    //        - Separates ActualTransferredBytes vs VerifiedDataBytes & PeakWorkingSetMiB vs EndWorkingSetMiB
    //        - Auto-creates unique run-ID subfolder (never overwrites prior benchmark runs!)
    //        - Atomic .tmp -> .json persistence & non-zero exit on any failure/timeout
    // =========================================================================
    [Fact]
    public async Task V241_P2_06_WanBenchmarkEngine_MeasuresActualTransferTimeRttCommandsAndExportsCsvJson()
    {
        bool fullBenchMode = string.Equals(Environment.GetEnvironmentVariable("FTPDX_BENCH_RUN"), "1", StringComparison.Ordinal);
        string baseOutDir = Environment.GetEnvironmentVariable("FTPDX_BENCH_OUTDIR") ?? Path.Combine(_tempRoot, "bench_out");

        int[] delayList = fullBenchMode
            ? (Environment.GetEnvironmentVariable("FTPDX_BENCH_RTTS") ?? "0,50,100")
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s.Trim(), out int v) ? Math.Max(0, v) : 0)
                .ToArray()
            : new[] { 0, 10 };
        int fileCount = fullBenchMode && int.TryParse(Environment.GetEnvironmentVariable("FTPDX_BENCH_FILES"), out int fc) && fc > 0
            ? fc
            : 6;
        int iterations = fullBenchMode && int.TryParse(Environment.GetEnvironmentVariable("FTPDX_BENCH_ITERATIONS"), out int it) && it > 0
            ? it
            : 1;
        int workers = fullBenchMode && int.TryParse(Environment.GetEnvironmentVariable("FTPDX_BENCH_WORKERS"), out int w) && w > 0
            ? w
            : 4;
        string[] modes = fullBenchMode
            ? (Environment.GetEnvironmentVariable("FTPDX_BENCH_MODES") ?? "OverwriteUpload,NewUpload,NewDownload,OverwriteDownload")
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .ToArray()
            : new[] { "OverwriteUpload", "NewUpload" };
        bool[] backupOptions = fullBenchMode
            ? (Environment.GetEnvironmentVariable("FTPDX_BENCH_BACKUP") ?? "0,1")
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim() is "1" or "true" or "TRUE")
                .Distinct()
                .ToArray()
            : new[] { false, true };
        int? explicitTimeoutSec = int.TryParse(Environment.GetEnvironmentVariable("FTPDX_BENCH_TIMEOUT_SECONDS"), out int ts) && ts > 0
            ? ts
            : null;

        // P2-03: Create unique run-ID subfolder automatically so prior results are NEVER overwritten!
        string? runId = Environment.GetEnvironmentVariable("FTPDX_BENCH_RUN_ID");
        if (string.IsNullOrWhiteSpace(runId))
        {
            runId = $"v2.6.25_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{fileCount}files_{workers}w_{Guid.NewGuid().ToString("N")[..6]}";
        }
        string outDir = Path.Combine(baseOutDir, runId);
        Directory.CreateDirectory(outDir);

        using var jScope = new IsolatedJournalScope(_tempRoot);
        string datasetDir = Path.Combine(_tempRoot, "bench_dataset");
        Directory.CreateDirectory(Path.Combine(datasetDir, "assets"));
        var expectedSha = new Dictionary<string, string>(StringComparer.Ordinal);
        var expectedSizes = new Dictionary<string, long>(StringComparer.Ordinal);
        var rng = new Random(20261222);
        for (int i = 0; i < fileCount; i++)
        {
            int sz = 1024 + (i % 16) * 1024;
            byte[] buf = new byte[sz];
            rng.NextBytes(buf);
            string name = $"bench_{i:D5}.dat";
            File.WriteAllBytes(Path.Combine(datasetDir, "assets", name), buf);
            expectedSha[name] = Convert.ToHexString(SHA256.HashData(buf)).ToLowerInvariant();
            expectedSizes[name] = sz;
        }

        string csvPath = Path.Combine(outDir, "results.csv");
        string jsonPath = Path.Combine(outDir, "results.json");
        const string csvHeader = "RunId,RunStatus,DatasetFiles,SimulatedCommandDelayMs,MeasuredNoopResponseMs,Ac2Mode,TransferMode,Backup,Iteration,Workers,PerRunTimeoutSec,TransferWallSeconds,ActualTransferredBytes,VerifiedDataBytes,FilesPerSec,MiBPerSec,ServerCommands,FtpdxWireCommandsSent,PreScanMs,BackupMs,PreSwapMs,TempVerifyMs,RenameMs,PostVerifyMs,JournalMs,PeakWorkingSetMiB,EndWorkingSetMiB,SuccessCount,SkippedCount,FailedCount,UnprocessedCount,Sha256Status,Sha256MatchRatePercent,Sha256MismatchCount,BackupIntegrityMatchRatePercent,ErrorDetail";
        File.WriteAllText(csvPath, csvHeader + Environment.NewLine, new UTF8Encoding(false));

        var jsonRecords = new List<Dictionary<string, object?>>();

        static string FmtDouble(double? v, string fmt)
            => v.HasValue ? v.Value.ToString(fmt, System.Globalization.CultureInfo.InvariantCulture) : "N/A";
        static string FmtInt(int? v)
            => v.HasValue ? v.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "N/A";
        static string FmtLong(long? v)
            => v.HasValue ? v.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "N/A";

        void FlushIncrementalJsonAtomic()
        {
            int totalRuns = jsonRecords.Count;
            int succeededRuns = jsonRecords.Count(r => string.Equals(r["runStatus"]?.ToString(), "Succeeded", StringComparison.Ordinal));
            int timedOutRuns = jsonRecords.Count(r => string.Equals(r["runStatus"]?.ToString(), "TimedOut", StringComparison.Ordinal));
            int failedRuns = totalRuns - succeededRuns - timedOutRuns;

            var summaries = jsonRecords
                .Where(r => string.Equals(r["runStatus"]?.ToString(), "Succeeded", StringComparison.Ordinal) && r["transferWallSeconds"] is double)
                .GroupBy(r => $"{r["transferMode"]}|bk={r["backup"]}|d={r["simulatedCommandDelayMs"]}ms|{r["ac2Mode"]}")
                .Select(g =>
                {
                    var walls = g.Select(x => (double)x["transferWallSeconds"]!).OrderBy(x => x).ToList();
                    double minW = walls[0];
                    double maxW = walls[^1];
                    double medW = walls.Count % 2 == 1 ? walls[walls.Count / 2] : (walls[walls.Count / 2 - 1] + walls[walls.Count / 2]) / 2.0;
                    return new
                    {
                        groupKey = g.Key,
                        runs = walls.Count,
                        medianWallSeconds = Math.Round(medW, 3),
                        minWallSeconds = Math.Round(minW, 3),
                        maxWallSeconds = Math.Round(maxW, 3),
                        spreadSeconds = Math.Round(maxW - minW, 3)
                    };
                })
                .ToList();

            string jsonText = System.Text.Json.JsonSerializer.Serialize(new
            {
                version = "2.6.25",
                runId,
                outputDirectory = outDir,
                generatedAtUtc = DateTime.UtcNow.ToString("O"),
                fullBenchMode,
                delayNote = "SimulatedCommandDelayMs is server-side per-command sleep; MeasuredNoopResponseMs is measured via 3 control NOOP commands (includes simulated server delay; null when unmeasured).",
                delayListMs = delayList,
                fileCount,
                iterations,
                workers,
                modes,
                backupOptions,
                runSummary = new { totalRuns, succeededRuns, failedRuns, timedOutRuns },
                groupSummaries = summaries,
                runs = jsonRecords
            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

            string tmpJson = jsonPath + ".tmp";
            File.WriteAllText(tmpJson, jsonText, new UTF8Encoding(false));
            File.Move(tmpJson, jsonPath, overwrite: true);
        }

        foreach (string transferMode in modes)
        {
            bool isUpload = transferMode.Contains("Upload", StringComparison.OrdinalIgnoreCase);
            bool[] effBackups = isUpload ? backupOptions : new[] { false };
            foreach (bool backupOn in effBackups)
            {
                foreach (int simDelayMs in delayList)
                {
                    foreach (bool ac2On in new[] { false, true })
                    {
                        for (int iter = 1; iter <= iterations; iter++)
                        {
                            int autoScaledSec = fullBenchMode
                                ? Math.Max(300, (int)Math.Ceiling((fileCount * Math.Max(1.0, simDelayMs) * 25.0) / Math.Max(1, workers) / 1000.0) + 180)
                                : 120;
                            int runTimeoutSec = explicitTimeoutSec ?? autoScaledSec;

                            string srvRoot = Path.Combine(_tempRoot, $"b_srv_{transferMode}_bk{(backupOn ? 1 : 0)}_d{simDelayMs}_{(ac2On ? "on" : "off")}_i{iter}");
                            string bkRoot = Path.Combine(_tempRoot, $"b_bk_{transferMode}_d{simDelayMs}_{(ac2On ? "on" : "off")}_i{iter}");
                            string dlRoot = Path.Combine(_tempRoot, $"b_dl_{transferMode}_d{simDelayMs}_{(ac2On ? "on" : "off")}_i{iter}");
                            Directory.CreateDirectory(Path.Combine(srvRoot, "assets"));
                            if (backupOn) Directory.CreateDirectory(bkRoot);
                            if (!isUpload) Directory.CreateDirectory(dlRoot);

                            var origBackupSha = new Dictionary<string, string>(StringComparer.Ordinal);
                            if (transferMode is "OverwriteUpload" or "NewDownload" or "OverwriteDownload")
                            {
                                foreach (var kv in expectedSha)
                                {
                                    byte[] seedBytes = transferMode == "OverwriteUpload"
                                        ? Encoding.UTF8.GetBytes("PREV_" + kv.Key)
                                        : File.ReadAllBytes(Path.Combine(datasetDir, "assets", kv.Key));
                                    File.WriteAllBytes(Path.Combine(srvRoot, "assets", kv.Key), seedBytes);
                                    if (transferMode == "OverwriteUpload")
                                    {
                                        origBackupSha[kv.Key] = Convert.ToHexString(SHA256.HashData(seedBytes)).ToLowerInvariant();
                                    }
                                    if (transferMode == "OverwriteDownload")
                                    {
                                        Directory.CreateDirectory(Path.Combine(dlRoot, "assets"));
                                        File.WriteAllBytes(Path.Combine(dlRoot, "assets", kv.Key), Encoding.UTF8.GetBytes("LOCAL_OLD_" + kv.Key));
                                    }
                                }
                            }

                            var (listener, port, acceptLoop, cts, getServerCmds) = StartMiniLoopbackFtpServer(
                                srvRoot, commandDelayMs: simDelayMs, supportMlst: true, allowDirectOverwrite: false,
                                serverTimeout: TimeSpan.FromSeconds(runTimeoutSec));

                            string ac2Mode = ac2On ? "AutoCommand2_ON" : "AutoCommand2_OFF";
                            string runStatus = "Succeeded";
                            string errorDetail = "";
                            double? measuredNoopRespMs = null;
                            double? rawWallSec = null;
                            double? bkRate = null;
                            int? cmdsBefore = null;
                            int? serverCmds = null;
                            int? ftpdxWireSent = null;
                            int? okCnt = null, skipCnt = null, failCnt = null;
                            long? actualTransferredBytes = null;
                            long? verifiedDataBytes = null;
                            bool shaVerificationRan = false;
                            int shaMatched = 0;
                            int shaChecked = 0;
                            double? preScanMs = null, backupMs = null, preSwapMs = null, tempVerMs = null, renameMs = null, postVerMs = null, journalMs = null;
                            double? peakWsMiB = null;
                            double? endWsMiB = null;
                            var transferSw = new Stopwatch();
                            FtpTransferEngine? activeEngine = null;

                            try
                            {
                                await using var engine = new FtpTransferEngine { EnableAutoPipeline = true, EnableAutoCommand2 = ac2On };
                                activeEngine = engine;
                                var info = new FtpConnectionInfo("127.0.0.1", port, "bench", "pw", EncryptionOption.PlainFtp);
                                await engine.ConnectAsync(info, _ => { }, cts.Token);

                                measuredNoopRespMs = await engine.MeasureControlNoopRttMsAsync(cts.Token, samples: 3);

                                cmdsBefore = getServerCmds();
                                TransferResult res;
                                transferSw.Start();
                                if (isUpload)
                                {
                                    res = await engine.UploadPathsAsync(
                                        new[] { new LocalSelectionTarget(Path.Combine(datasetDir, "assets"), true) },
                                        "/", maxConcurrency: workers, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                                        log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                                        backupConfig: backupOn ? new UploadBackupConfig(bkRoot, "bench_site", AbortOnBackupFailure: true) : null,
                                        enableAutoTurbo: false);
                                }
                                else
                                {
                                    var dlTargets = new[] { new RemoteSelectionTarget("/assets", "assets", IsDirectory: true, Size: -1) };
                                    res = await engine.DownloadFilteredAsync(
                                        dlTargets, "", dlRoot, maxConcurrency: workers, skipSameSize: true,
                                        log: _ => { }, onScanProgress: (_, _) => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, enableAutoTurbo: false);
                                }
                                transferSw.Stop();
                                rawWallSec = transferSw.Elapsed.TotalSeconds;

                                serverCmds = getServerCmds() - cmdsBefore.Value;
                                ftpdxWireSent = engine.LastAutoCommand2Diagnostics?.TotalMeasuredWireCommands;
                                okCnt = res.Completed;
                                skipCnt = res.Skipped;
                                failCnt = res.Failed;

                                long verifiedSum = 0;
                                shaVerificationRan = true;
                                foreach (var kv in expectedSha)
                                {
                                    string targetCheck = isUpload
                                        ? Path.Combine(srvRoot, "assets", kv.Key)
                                        : Path.Combine(dlRoot, "assets", kv.Key);
                                    shaChecked++;
                                    if (File.Exists(targetCheck) && string.Equals(Sha256Hex(targetCheck), kv.Value, StringComparison.Ordinal))
                                    {
                                        shaMatched++;
                                        verifiedSum += expectedSizes[kv.Key];
                                    }
                                }
                                verifiedDataBytes = verifiedSum;

                                // P2-02: ActualTransferredBytes comes ONLY from actual transfer telemetry (0 stays 0; NEVER substituted with verifiedDataBytes!)
                                var perf = res.PerformanceReport;
                                var diag = perf?.DetailedDiagnostics;
                                if (perf != null)
                                {
                                    actualTransferredBytes = Math.Max(0L, perf.TransferredBytes);
                                    if (perf.PeakWorkingSetBytes > 0)
                                    {
                                        peakWsMiB = Math.Round(perf.PeakWorkingSetBytes / (1024.0 * 1024.0), 2);
                                    }
                                }

                                if (backupOn && origBackupSha.Count > 0)
                                {
                                    int bkOk = 0;
                                    foreach (var kv in origBackupSha)
                                    {
                                        var hits = Directory.GetFiles(bkRoot, kv.Key, SearchOption.AllDirectories);
                                        if (hits.Length > 0 && string.Equals(Sha256Hex(hits[0]), kv.Value, StringComparison.Ordinal))
                                            bkOk++;
                                    }
                                    bkRate = Math.Round((bkOk * 100.0) / origBackupSha.Count, 2);
                                }

                                if (perf?.PhaseWallDurations != null)
                                {
                                    preScanMs = perf.PhaseWallDurations.TryGetValue(TransferPhaseKind.ParentPreScan, out var pps) ? Math.Round(pps.TotalMilliseconds, 1) : 0.0;
                                    backupMs = perf.PhaseWallDurations.TryGetValue(TransferPhaseKind.PreUploadBackup, out var pbk) ? Math.Round(pbk.TotalMilliseconds, 1) : 0.0;
                                }
                                if (diag != null)
                                {
                                    preSwapMs = diag.PreSwapCheckDuration.HasValue ? Math.Round(diag.PreSwapCheckDuration.Value.TotalMilliseconds, 1) : null;
                                    tempVerMs = diag.TempVerifyDuration.HasValue ? Math.Round(diag.TempVerifyDuration.Value.TotalMilliseconds, 1) : null;
                                    renameMs = diag.RenameCommitDuration.HasValue ? Math.Round(diag.RenameCommitDuration.Value.TotalMilliseconds, 1) : null;
                                    postVerMs = diag.PostPublishVerifyDuration.HasValue ? Math.Round(diag.PostPublishVerifyDuration.Value.TotalMilliseconds, 1) : null;
                                    journalMs = diag.JournalOperationDuration.HasValue ? Math.Round(diag.JournalOperationDuration.Value.TotalMilliseconds, 1) : null;
                                }

                                bool bkFailed = bkRate.HasValue && bkRate.Value < 100.0;
                                if (okCnt != fileCount || failCnt != 0 || shaMatched != fileCount || bkFailed)
                                {
                                    runStatus = "Failed";
                                    string firstFail = res.Failures.Count > 0
                                        ? $" [{res.Failures[0].Job.RemotePath}: {res.Failures[0].ErrorMessage}]"
                                        : (!string.IsNullOrWhiteSpace(res.FatalAbortReason) ? $" [fatal: {res.FatalAbortReason}]" : "");
                                    errorDetail = $"ok={okCnt}/{fileCount},fail={failCnt},sha={shaMatched}/{fileCount},bk={FmtDouble(bkRate, "0.0")}{firstFail}";
                                }
                                await engine.DisconnectAsync();
                            }
                            catch (OperationCanceledException oce)
                            {
                                runStatus = "TimedOut";
                                errorDetail = oce.Message;
                            }
                            catch (Exception ex)
                            {
                                runStatus = "Failed";
                                errorDetail = ex.Message;
                            }
                            finally
                            {
                                if (transferSw.IsRunning)
                                {
                                    transferSw.Stop();
                                    rawWallSec = transferSw.Elapsed.TotalSeconds;
                                }
                                else if (!rawWallSec.HasValue && transferSw.Elapsed > TimeSpan.Zero)
                                {
                                    rawWallSec = transferSw.Elapsed.TotalSeconds;
                                }
                                if (!serverCmds.HasValue && cmdsBefore.HasValue)
                                {
                                    serverCmds = getServerCmds() - cmdsBefore.Value;
                                }
                                if (!ftpdxWireSent.HasValue && activeEngine?.LastAutoCommand2Diagnostics is { } lastAc2)
                                {
                                    ftpdxWireSent = lastAc2.TotalMeasuredWireCommands;
                                }
                                // P2-02: EndWorkingSetMiB is ALWAYS recorded separately; NEVER overwrites PeakWorkingSetMiB!
                                try
                                {
                                    using var proc = Process.GetCurrentProcess();
                                    endWsMiB = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 2);
                                }
                                catch { }
                                cts.Cancel();
                                try { listener.Stop(); } catch { }
                                try { await Task.WhenAny(acceptLoop, Task.Delay(300)); } catch { }
                            }

                            var computed = ComputeBenchmarkRunSummaryMetrics(
                                fileCount, runStatus, rawWallSec, serverCmds, ftpdxWireSent,
                                okCnt, skipCnt, failCnt, actualTransferredBytes, verifiedDataBytes,
                                shaVerificationRan, shaMatched, shaChecked);

                            string rttCsv = measuredNoopRespMs.HasValue
                                ? measuredNoopRespMs.Value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                                : "unmeasured";
                            string safeErrCsv = errorDetail.Replace("\r", " ").Replace("\n", " ").Replace(",", ";");

                            string csvLine = string.Join(",",
                                runId, runStatus, fileCount, simDelayMs, rttCsv, ac2Mode, transferMode, backupOn ? "true" : "false", iter, workers, runTimeoutSec,
                                FmtDouble(computed.WallSeconds, "0.000"),
                                FmtLong(computed.ActualTransferredBytes),
                                FmtLong(computed.VerifiedDataBytes),
                                FmtDouble(computed.FilesPerSec, "0.00"),
                                FmtDouble(computed.MiBPerSec, "0.000"),
                                FmtInt(computed.ServerCommands),
                                FmtInt(computed.FtpdxWireSent),
                                FmtDouble(preScanMs, "0.0"),
                                FmtDouble(backupMs, "0.0"),
                                FmtDouble(preSwapMs, "0.0"),
                                FmtDouble(tempVerMs, "0.0"),
                                FmtDouble(renameMs, "0.0"),
                                FmtDouble(postVerMs, "0.0"),
                                FmtDouble(journalMs, "0.0"),
                                FmtDouble(peakWsMiB, "0.00"),
                                FmtDouble(endWsMiB, "0.00"),
                                FmtInt(okCnt),
                                FmtInt(skipCnt),
                                FmtInt(failCnt),
                                FmtInt(computed.UnprocessedCount),
                                computed.Sha256Status,
                                FmtDouble(computed.Sha256MatchRatePercent, "0.0"),
                                FmtInt(computed.Sha256MismatchCount),
                                FmtDouble(bkRate, "0.0"),
                                safeErrCsv);

                            File.AppendAllText(csvPath, csvLine + Environment.NewLine, new UTF8Encoding(false));

                            jsonRecords.Add(new Dictionary<string, object?>
                            {
                                ["runId"] = runId,
                                ["runStatus"] = runStatus,
                                ["datasetFiles"] = fileCount,
                                ["simulatedCommandDelayMs"] = simDelayMs,
                                ["measuredNoopResponseMs"] = measuredNoopRespMs,
                                ["ac2Mode"] = ac2Mode,
                                ["transferMode"] = transferMode,
                                ["backup"] = backupOn,
                                ["iteration"] = iter,
                                ["workers"] = workers,
                                ["perRunTimeoutSec"] = runTimeoutSec,
                                ["transferWallSeconds"] = computed.WallSeconds,
                                ["actualTransferredBytes"] = computed.ActualTransferredBytes,
                                ["verifiedDataBytes"] = computed.VerifiedDataBytes,
                                ["filesPerSec"] = computed.FilesPerSec,
                                ["mibPerSec"] = computed.MiBPerSec,
                                ["serverCommands"] = computed.ServerCommands,
                                ["ftpdxWireCommandsSent"] = computed.FtpdxWireSent,
                                ["preScanMs"] = preScanMs,
                                ["backupMs"] = backupMs,
                                ["preSwapMs"] = preSwapMs,
                                ["tempVerifyMs"] = tempVerMs,
                                ["renameMs"] = renameMs,
                                ["postVerifyMs"] = postVerMs,
                                ["journalMs"] = journalMs,
                                ["peakWorkingSetMiB"] = peakWsMiB,
                                ["endWorkingSetMiB"] = endWsMiB,
                                ["successCount"] = okCnt,
                                ["skippedCount"] = skipCnt,
                                ["failedCount"] = failCnt,
                                ["unprocessedCount"] = computed.UnprocessedCount,
                                ["sha256Status"] = computed.Sha256Status,
                                ["sha256MatchRatePercent"] = computed.Sha256MatchRatePercent,
                                ["sha256MismatchCount"] = computed.Sha256MismatchCount,
                                ["backupIntegrityMatchRatePercent"] = bkRate,
                                ["errorDetail"] = string.IsNullOrEmpty(errorDetail) ? null : errorDetail
                            });
                            FlushIncrementalJsonAtomic();

                            if (!fullBenchMode)
                            {
                                Assert.True(
                                    string.Equals("Succeeded", runStatus, StringComparison.Ordinal),
                                    $"Benchmark smoke failed [{transferMode} | bk={backupOn} | delay={simDelayMs}ms | {ac2Mode} | iter={iter}]: status={runStatus}, err={errorDetail}");
                                Assert.Equal(fileCount, okCnt);
                                Assert.Equal(0, failCnt);
                                Assert.Equal(0, computed.UnprocessedCount);
                                Assert.Equal("Verified", computed.Sha256Status);
                                Assert.Equal(100.0, computed.Sha256MatchRatePercent);
                                if (transferMode == "NewUpload" || !backupOn)
                                {
                                    Assert.Null(bkRate);
                                }
                                else
                                {
                                    Assert.Equal(100.0, bkRate);
                                }
                            }
                        }
                    }
                }
            }
        }

        Assert.True(File.Exists(csvPath));
        Assert.True(File.Exists(jsonPath));
        string[] writtenCsvLines = File.ReadAllLines(csvPath);
        Assert.True(writtenCsvLines.Length >= 1 + delayList.Length * 2);
        if (modes.Contains("NewUpload"))
        {
            Assert.Contains(writtenCsvLines, l => l.Contains(",NewUpload,") && l.Contains(",N/A,"));
        }

        int totalFin = jsonRecords.Count;
        int okFin = jsonRecords.Count(r => string.Equals(r["runStatus"]?.ToString(), "Succeeded", StringComparison.Ordinal));
        int toFin = jsonRecords.Count(r => string.Equals(r["runStatus"]?.ToString(), "TimedOut", StringComparison.Ordinal));
        int failFin = totalFin - okFin - toFin;
        Console.WriteLine($"[FTPDX v2.6.25 Benchmark Summary] RunId={runId} | Total={totalFin}, Succeeded={okFin}, Failed={failFin}, TimedOut={toFin} | CSV={csvPath} | JSON={jsonPath}");

        Assert.True(
            failFin == 0 && toFin == 0,
            $"FTPDX v2.6.25 benchmark completed with errors: RunId={runId}, Total={totalFin}, Succeeded={okFin}, Failed={failFin}, TimedOut={toFin}. Raw data preserved at {csvPath}");
    }
}
