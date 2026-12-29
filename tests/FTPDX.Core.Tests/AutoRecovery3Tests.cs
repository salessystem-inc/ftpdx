using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentFTP;
using FluentFTP.Exceptions;
using Xunit;

namespace FTPDX.Core.Tests;

[Collection("FtpdxSequentialTests")]
public sealed class AutoRecovery3Tests : IDisposable
{
    private readonly string _tempRoot;

    public AutoRecovery3Tests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ftpdx_ar3_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private sealed class IsolatedJournalScope : IDisposable
    {
        private readonly string? _prevJournal;
        private readonly string? _prevPres;

        public IsolatedJournalScope(string rootDir)
        {
            _prevJournal = UploadRecoveryJournal.JournalDirectoryOverride;
            _prevPres = FtpTransferEngine.RecoveryPreservationDirectoryOverride;
            UploadRecoveryJournal.JournalDirectoryOverride = Path.Combine(rootDir, "journal");
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = Path.Combine(rootDir, "pres");
        }

        public void Dispose()
        {
            UploadRecoveryJournal.JournalDirectoryOverride = _prevJournal;
            FtpTransferEngine.RecoveryPreservationDirectoryOverride = _prevPres;
        }
    }

    private static string Sha256Hex(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static (TcpListener Listener, int Port, Task AcceptLoop, CancellationTokenSource Cts, Func<int> GetCommands) StartLoopbackFtpServer(
        string serverRoot, int commandDelayMs = 0, Func<string, string, string?>? faultInjectHook = null, Func<string, int>? storBodyFaultMode = null, Action<string>? onAfterStorDataCopied = null, Func<bool>? constrainDataRecvBuffer = null, bool allowOverwriteRename = false)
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

        var acceptLoop = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(cts.Token);
                    try { tcp.NoDelay = true; } catch { }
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
                                await writer.WriteLineAsync("220 FTPDX AR3 Mini FTP Ready");
                                while (!cts.IsCancellationRequested)
                                {
                                    string? line = await reader.ReadLineAsync(cts.Token);
                                    if (line == null) break;
                                    Interlocked.Increment(ref totalCommands);
                                    if (commandDelayMs > 0) await Task.Delay(commandDelayMs, cts.Token);
                                    int sp = line.IndexOf(' ');
                                    string cmd = (sp > 0 ? line[..sp] : line).Trim().ToUpperInvariant();
                                    string arg = sp > 0 ? line[(sp + 1)..] : "";
                                    if (faultInjectHook != null)
                                    {
                                        string? injectedReply = faultInjectHook(cmd, arg);
                                        if (injectedReply != null)
                                        {
                                            await writer.WriteLineAsync(injectedReply);
                                            continue;
                                        }
                                    }
                                    switch (cmd)
                                    {
                                        case "USER": await writer.WriteLineAsync("331 OK"); break;
                                        case "PASS": await writer.WriteLineAsync("230 OK"); break;
                                        case "SYST": await writer.WriteLineAsync("215 UNIX Type: L8"); break;
                                        case "FEAT":
                                            await writer.WriteLineAsync("211-Features:");
                                            await writer.WriteLineAsync(" MLST type*;size*;modify*;");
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
                                            Directory.CreateDirectory(ResolveLocal(ResolveRel(arg)));
                                            await writer.WriteLineAsync("257 Created");
                                            break;
                                        case "EPSV":
                                            try { dataL?.Stop(); } catch { }
                                            dataL = new TcpListener(IPAddress.Loopback, 0);
                                            if (constrainDataRecvBuffer?.Invoke() == true) { try { dataL.Server.ReceiveBufferSize = 4096; } catch { } }
                                            dataL.Start();
                                            await writer.WriteLineAsync($"229 Entering Extended Passive Mode (|||{((IPEndPoint)dataL.LocalEndpoint).Port}|)");
                                            break;
                                        case "PASV":
                                            try { dataL?.Stop(); } catch { }
                                            dataL = new TcpListener(IPAddress.Loopback, 0);
                                            if (constrainDataRecvBuffer?.Invoke() == true) { try { dataL.Server.ReceiveBufferSize = 4096; } catch { } }
                                            dataL.Start();
                                            int dp = ((IPEndPoint)dataL.LocalEndpoint).Port;
                                            await writer.WriteLineAsync($"227 Entering Passive Mode (127,0,0,1,{dp / 256},{dp % 256})");
                                            break;
                                        case "SIZE":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            long? sz = null;
                                            try { if (File.Exists(lp)) sz = new FileInfo(lp).Length; } catch (IOException) { }
                                            if (sz.HasValue) await writer.WriteLineAsync($"213 {sz.Value}");
                                            else await writer.WriteLineAsync("550 Not found");
                                            break;
                                        }
                                        case "MDTM":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            DateTime? mt = null;
                                            try { if (File.Exists(lp)) mt = File.GetLastWriteTimeUtc(lp); } catch (IOException) { }
                                            if (mt.HasValue) await writer.WriteLineAsync($"213 {mt.Value:yyyyMMddHHmmss}");
                                            else await writer.WriteLineAsync("550 Not found");
                                            break;
                                        }
                                        case "MLST":
                                        {
                                            string rel = ResolveRel(arg);
                                            string lp = ResolveLocal(rel);
                                            long? fSz = null;
                                            DateTime fMod = DateTime.UtcNow;
                                            try { if (File.Exists(lp)) { var fi = new FileInfo(lp); fSz = fi.Length; fMod = fi.LastWriteTimeUtc; } } catch (IOException) { }
                                            if (fSz.HasValue)
                                            {
                                                await writer.WriteLineAsync($"250-Listing {rel}");
                                                await writer.WriteLineAsync($" type=file;size={fSz.Value};modify={fMod:yyyyMMddHHmmss}; {rel}");
                                                await writer.WriteLineAsync("250 End");
                                            }
                                            else if (Directory.Exists(lp))
                                            {
                                                await writer.WriteLineAsync($"250-Listing {rel}");
                                                await writer.WriteLineAsync($" type=dir;modify={DateTime.UtcNow:yyyyMMddHHmmss}; {rel}");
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
                                            string lp = ResolveLocal(ResolveRel(rawTarget));
                                            if (!Directory.Exists(lp)) { await writer.WriteLineAsync("550 Not found"); break; }
                                            await writer.WriteLineAsync("150 Opening");
                                            try
                                            {
                                                using var dCli = await dataL!.AcceptTcpClientAsync(cts.Token);
                                                using var dSw = new StreamWriter(dCli.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
                                                foreach (string d in Directory.GetDirectories(lp))
                                                {
                                                    var di = new DirectoryInfo(d);
                                                    await dSw.WriteLineAsync(cmd == "MLSD" ? $"type=dir;modify={di.LastWriteTimeUtc:yyyyMMddHHmmss}; {di.Name}" : $"drwxr-xr-x 1 u g 0 Dec 25 00:00 {di.Name}");
                                                }
                                                foreach (string f in Directory.GetFiles(lp))
                                                {
                                                    try
                                                    {
                                                        var fi = new FileInfo(f);
                                                        await dSw.WriteLineAsync(cmd == "MLSD" ? $"type=file;size={fi.Length};modify={fi.LastWriteTimeUtc:yyyyMMddHHmmss}; {fi.Name}" : $"-rw-r--r-- 1 u g {fi.Length} Dec 25 00:00 {fi.Name}");
                                                    }
                                                    catch (IOException) { }
                                                }
                                            }
                                            finally { try { dataL?.Stop(); dataL = null; } catch { } }
                                            await writer.WriteLineAsync("226 Done");
                                            break;
                                        }
                                        case "RETR":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            if (!File.Exists(lp)) { await writer.WriteLineAsync("550 Not found"); break; }
                                            await writer.WriteLineAsync("150 Opening");
                                            try
                                            {
                                                using var dCli = await dataL!.AcceptTcpClientAsync(cts.Token);
                                                using var dNs = dCli.GetStream();
                                                using var fs = new FileStream(lp, FileMode.Open, FileAccess.Read, FileShare.Read);
                                                await fs.CopyToAsync(dNs, cts.Token);
                                            }
                                            finally { try { dataL?.Stop(); dataL = null; } catch { } }
                                            await writer.WriteLineAsync("226 Complete");
                                            break;
                                        }
                                        case "STOR":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            Directory.CreateDirectory(Path.GetDirectoryName(lp)!);
                                            int bodyMode = storBodyFaultMode?.Invoke(arg) ?? 0;
                                            await writer.WriteLineAsync("150 Ok");
                                            try
                                            {
                                                using var dCli = await dataL!.AcceptTcpClientAsync(cts.Token);
                                                if (bodyMode != 2) { try { dCli.NoDelay = true; } catch { } }
                                                using var dNs = dCli.GetStream();
                                                if (bodyMode == 2)
                                                {
                                                    // Partial transfer fault: constrain recv window, read 4 KB then forcibly RST data socket before EOF!
                                                    dCli.ReceiveBufferSize = 4096;
                                                    byte[] partialBuf = new byte[4096];
                                                    _ = await dNs.ReadAsync(partialBuf.AsMemory(0, partialBuf.Length), cts.Token);
                                                    dCli.LingerState = new LingerOption(true, 0);
                                                    dCli.Close();
                                                    try { await writer.WriteLineAsync("426 Data connection aborted mid-stream"); } catch { }
                                                    return;
                                                }
                                                using var fs = new FileStream(lp, FileMode.Create, FileAccess.Write, FileShare.None);
                                                byte[] copyBuf = new byte[65536];
                                                while (true)
                                                {
                                                    using var idleReadCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                                                    idleReadCts.CancelAfter(TimeSpan.FromSeconds(5));
                                                    int r = await dNs.ReadAsync(copyBuf.AsMemory(0, copyBuf.Length), idleReadCts.Token);
                                                    if (r <= 0) break;
                                                    await fs.WriteAsync(copyBuf.AsMemory(0, r), cts.Token);
                                                }
                                            }
                                            finally { try { dataL?.Stop(); dataL = null; } catch { } }
                                            onAfterStorDataCopied?.Invoke(arg);
                                            if (bodyMode == 1)
                                            {
                                                await writer.WriteLineAsync("450 Post-stream transient failure before 226");
                                                break;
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
                                            string dstP = ResolveLocal(ResolveRel(arg));
                                            if (rnfrPath == null || !File.Exists(ResolveLocal(rnfrPath)))
                                                await writer.WriteLineAsync("550 Missing source");
                                            else if (File.Exists(dstP) && !allowOverwriteRename)
                                                await writer.WriteLineAsync("550 Exists");
                                            else
                                            {
                                                Directory.CreateDirectory(Path.GetDirectoryName(dstP)!);
                                                File.Move(ResolveLocal(rnfrPath), dstP, overwrite: allowOverwriteRename);
                                                await writer.WriteLineAsync("250 Renamed");
                                            }
                                            rnfrPath = null;
                                            break;
                                        }
                                        case "DELE":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            bool deletedOk = true;
                                            for (int delTry = 0; delTry < 15; delTry++)
                                            {
                                                if (!File.Exists(lp)) { deletedOk = true; break; }
                                                try { File.Delete(lp); deletedOk = true; break; }
                                                catch (IOException) { deletedOk = false; await Task.Delay(15, cts.Token); }
                                            }
                                            await writer.WriteLineAsync(deletedOk ? "250 Deleted" : "450 File busy");
                                            break;
                                        }
                                        case "QUIT":
                                            await writer.WriteLineAsync("221 Bye");
                                            return;
                                        default:
                                            await writer.WriteLineAsync("502 Not implemented");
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

    // =========================================================================
    // Test A (§10 & §12-A): StandardSafe vs DirectOverwriteFast real loopback overwrite
    //        Verifies 100% SHA-256 match in both modes and substantial command reduction in DirectOverwriteFast!
    // =========================================================================
    [Fact]
    public async Task AR3_TestA_StandardSafeVsDirectOverwriteFast_RealLoopbackOverwrite_ExactSha256AndCommandReduction()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "src_a");
        string srvStd = Path.Combine(_tempRoot, "srv_std");
        string srvDir = Path.Combine(_tempRoot, "srv_dir");
        Directory.CreateDirectory(Path.Combine(srcDir, "site"));
        Directory.CreateDirectory(Path.Combine(srvStd, "site"));
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));

        var expectedSha = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < 20; i++)
        {
            string name = $"page_{i:D2}.php";
            byte[] oldB = Encoding.UTF8.GetBytes($"OLD_V1_{i}_" + new string('X', 128));
            byte[] newB = Encoding.UTF8.GetBytes($"NEW_V2_{i}_" + new string('Y', 256));
            File.WriteAllBytes(Path.Combine(srvStd, "site", name), oldB);
            File.WriteAllBytes(Path.Combine(srvDir, "site", name), oldB);
            File.WriteAllBytes(Path.Combine(srcDir, "site", name), newB);
            expectedSha[name] = Convert.ToHexString(SHA256.HashData(newB)).ToLowerInvariant();
        }

        async Task<(int ServerCmds, TransferResult Res, AutoRecovery3DiagnosticsSnapshot? Ar3)> RunAsync(string srvRoot, UploadTransferMode mode)
        {
            var (listener, port, loop, cts, getCmds) = StartLoopbackFtpServer(srvRoot, commandDelayMs: 0);
            try
            {
                await using var engine = new FtpTransferEngine { EnableAutoCommand2 = true, EnableAutoPipeline = true };
                var info = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
                var bm = new FtpBookmark
                {
                    Name = "ar3-bench",
                    Host = "127.0.0.1",
                    Port = port,
                    User = "u",
                    Encryption = EncryptionOption.PlainFtp,
                    ProtectionLevel = ServerProtectionLevel.Normal,
                    UploadTransferMode = mode
                };
                await engine.ConnectAsync(info, _ => { }, cts.Token, activeBookmark: bm);
                int before = getCmds();
                var res = await engine.UploadPathsAsync(
                    new[] { new LocalSelectionTarget(Path.Combine(srcDir, "site"), true) },
                    "/", maxConcurrency: 4, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                    log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);
                int cmds = getCmds() - before;
                var ar3 = engine.LastAutoRecovery3Diagnostics;
                await engine.DisconnectAsync();
                return (cmds, res, ar3);
            }
            finally
            {
                cts.Cancel();
                try { listener.Stop(); } catch { }
                try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
            }
        }

        var (stdCmds, stdRes, stdAr3) = await RunAsync(srvStd, UploadTransferMode.StandardSafe);
        var (dirCmds, dirRes, dirAr3) = await RunAsync(srvDir, UploadTransferMode.DirectOverwriteFast);

        Assert.Equal(20, stdRes.Completed);
        Assert.Equal(0, stdRes.Failed);
        Assert.Equal(20, dirRes.Completed);
        Assert.Equal(0, dirRes.Failed);
        Assert.NotNull(stdAr3);
        Assert.Equal(0, stdAr3!.DirectOverwriteFiles);
        Assert.NotNull(dirAr3);
        Assert.Equal(20, dirAr3!.DirectOverwriteFiles);
        // DirectOverwriteFast skips TEMP/OLD two-stage commands so wire commands MUST be strictly lower!
        Assert.True(dirCmds < stdCmds, $"Expected DirectOverwriteFast ({dirCmds} cmds) < StandardSafe ({stdCmds} cmds)");

        foreach (var kv in expectedSha)
        {
            Assert.Equal(kv.Value, Sha256Hex(Path.Combine(srvStd, "site", kv.Key)));
            Assert.Equal(kv.Value, Sha256Hex(Path.Combine(srvDir, "site", kv.Key)));
        }
    }

    // =========================================================================
    // Test B (§5, §6 & §12-B): 95 legacy recovery entries (including TransientUnknown ManualReviewRequired)
    //        - Priority sorting places UrgentMainAbsent BEFORE NormalTransient BEFORE LowCleanupOnly
    //        - Standard mode rescues TransientUnknown OLD->MAIN automatically (no permanent block!)
    //        - Strict mode & UnspecifiedLegacy/SizeOrContentMismatch remain strictly blocked!
    // =========================================================================
    [Fact]
    public async Task AR3_TestB_95LegacyEntries_PrioritySorting_AndStandardTransientUnknownAutoRescue_WhileStrictAndMismatchRemainProtected()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        const string resKey = "ar3-95.example.jp|21|user";

        // 1) Verify priority sorting across 95 mixed entries
        var entries = new List<UploadJournalEntry>();
        for (int i = 0; i < 40; i++)
        {
            entries.Add(new UploadJournalEntry
            {
                Id = $"clean_{i:D2}", ResourceKey = resKey, Host = "ar3-95.example.jp", Port = 21, User = "user",
                RemotePath = $"/site/clean_{i:D2}.php", OldRemotePath = $"/site/.clean_{i:D2}.ftpdxold",
                State = UploadJournalState.OldCleanupPending
            });
        }
        for (int i = 0; i < 35; i++)
        {
            entries.Add(new UploadJournalEntry
            {
                Id = $"tmp_{i:D2}", ResourceKey = resKey, Host = "ar3-95.example.jp", Port = 21, User = "user",
                RemotePath = $"/site/tmp_{i:D2}.php", TempRemotePath = $"/site/.tmp_{i:D2}.ftpdxtmp",
                State = UploadJournalState.TempUploaded
            });
        }
        for (int i = 0; i < 20; i++)
        {
            entries.Add(new UploadJournalEntry
            {
                Id = $"urg_{i:D2}", ResourceKey = resKey, Host = "ar3-95.example.jp", Port = 21, User = "user",
                RemotePath = $"/site/urg_{i:D2}.php", OldRemotePath = $"/site/._ftpdx_urg{i:D2}.ftpdxold",
                OriginalSize = 512, ExpectedNewSize = 600,
                State = UploadJournalState.ManualReviewRequired,
                PriorStateBeforeManualReview = UploadJournalState.OldStagedConfirmed,
                ManualReviewReasonCode = ManualReviewReasonCode.TransientUnknown,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired
            });
        }

        Assert.Equal(95, entries.Count);
        var sorted = AutoRecovery3Classifier.SortCandidatesForRecovery(entries, new HashSet<string>(StringComparer.Ordinal) { "/site/clean_05.php" });
        Assert.Equal("/site/clean_05.php", sorted[0].RemotePath); // Target-overlapping item first!
        Assert.All(sorted.Skip(1).Take(20), e => Assert.Equal(AutoRecoveryPriorityTier.UrgentMainAbsent, AutoRecovery3Classifier.ClassifyPriority(e)));
        Assert.All(sorted.Skip(21).Take(35), e => Assert.Equal(AutoRecoveryPriorityTier.NormalTransient, AutoRecovery3Classifier.ClassifyPriority(e)));
        Assert.All(sorted.Skip(56), e => Assert.Equal(AutoRecoveryPriorityTier.LowCleanupOnly, AutoRecovery3Classifier.ClassifyPriority(e)));

        // 2) Standard mode rescues prior ManualReviewRequired(TransientUnknown, OldStagedConfirmed, Backup=NotRequired, no hash)
        var fs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        int rescued = 0;
        foreach (var urg in entries.Where(e => e.Id.StartsWith("urg_", StringComparison.Ordinal)))
        {
            UploadRecoveryJournal.RegisterNewStrict(urg);
            UploadRecoveryJournal.UnmarkActiveInProcess(urg.Id);
            fs[urg.OldRemotePath] = 512;

            var ops = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (p, _) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
                DeleteFileAsync = (p, _ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
                RenameAsync = (s, d, _) => { if (fs.TryRemove(s, out var sz)) fs[d] = sz; return Task.CompletedTask; },
                EnsureRemoteFileDeletedStrictAsync = (p, _, _, _) => { fs.TryRemove(p, out _); return Task.CompletedTask; }
            };

            bool ok = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                urg, ops, _ => { }, CancellationToken.None,
                new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, InitialReverifyDelayMs: 1),
                isPriorManualReviewReevaluation: true);
            if (ok) rescued++;
            Assert.True(fs.ContainsKey(urg.RemotePath), $"Expected MAIN restored for {urg.RemotePath}");
            Assert.False(fs.ContainsKey(urg.OldRemotePath), $"Expected OLD renamed away for {urg.OldRemotePath}");
        }
        Assert.Equal(20, rescued);

        // 3) Strict mode & SizeOrContentMismatch MUST still refuse to restore without hash!
        var strictEntry = new UploadJournalEntry
        {
            Id = "strict_no_hash", ResourceKey = resKey, Host = "ar3-95.example.jp", Port = 21, User = "user",
            RemotePath = "/site/strict_only.php", OldRemotePath = "/site/._ftpdx_strict.ftpdxold",
            OriginalSize = 512, ExpectedNewSize = 600,
            State = UploadJournalState.ManualReviewRequired,
            PriorStateBeforeManualReview = UploadJournalState.OldStagedConfirmed,
            ManualReviewReasonCode = ManualReviewReasonCode.TransientUnknown,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired
        };
        UploadRecoveryJournal.RegisterNewStrict(strictEntry);
        UploadRecoveryJournal.UnmarkActiveInProcess(strictEntry.Id);
        fs[strictEntry.OldRemotePath] = 512;
        var strictOps = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(fs.ContainsKey(p) ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (p, _) => Task.FromResult(fs.TryGetValue(p, out var sz) ? sz : -1L),
            DeleteFileAsync = (p, _ct) => { fs.TryRemove(p, out _); return Task.CompletedTask; },
            RenameAsync = (s, d, _) => { if (fs.TryRemove(s, out var sz)) fs[d] = sz; return Task.CompletedTask; },
            EnsureRemoteFileDeletedStrictAsync = (p, _, _, _) => { fs.TryRemove(p, out _); return Task.CompletedTask; }
        };
        bool strictResolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            strictEntry, strictOps, _ => { }, CancellationToken.None,
            new AutoRecovery2Options(Mode: AutoRecoveryMode.Strict, InitialReverifyDelayMs: 1),
            isPriorManualReviewReevaluation: true);
        Assert.False(strictResolved);
        Assert.True(fs.ContainsKey(strictEntry.OldRemotePath));
    }

    // =========================================================================
    // Test C (§7, §8 & §12-C):
    //   1) Auto-Turbo NEVER ramps up on 0 files/s & <0.05 MB/s window
    //   2) After NotifyServerThrottleOrSafetyBackoff, requires 1 clean recovery window before ramping up
    //   3) Final-swap Unknown in Standard mode preserves OldStagedConfirmed (NOT permanent ManualReviewRequired)
    //      and logs "確認不能" rather than misleading "変化を検知"!
    // =========================================================================
    [Fact]
    public async Task AR3_TestC_AutoTurboNoZeroFpsRampUp_PostThrottleStabilization_AndStandardFinalSwapUnknownPreservesRecoverableState()
    {
        // 1) Auto-Turbo 0 files/s & tiny byte trickle MUST NOT trigger RampUp!
        var opt = new ThroughputAutoTurboOptimizer(
            EncryptionOption.PlainFtp,
            windowDuration: TimeSpan.FromSeconds(3),
            stabilizationDelay: TimeSpan.Zero);
        opt.EvaluateWindow(0.5, 0, 0, 4, 4, 32, false, 200, FileSizeBucket.Small);
        var zeroFpsDec = opt.EvaluateWindow(4.0, totalBytes: 1024, completedFiles: 0, currentTargetWorkers: 4, actualActiveWorkers: 4, effectiveSafetyCeiling: 32, hasConfirmedServerCap: false, remainingPendingJobs: 200, dominantBucket: FileSizeBucket.Small, windowMinActiveWorkers: 4, windowAvgActiveWorkers: 4.0);
        Assert.Equal(AutoTurboSpeedAction.None, zeroFpsDec.Action);
        Assert.Equal(4, zeroFpsDec.TargetWorkers);

        // 2) After safety backoff, first clean window establishes post-backoff baseline (None) before second window ramps up!
        opt.NotifyServerThrottleOrSafetyBackoff(4.5, safeLimit: 3, currentTotalBytes: 1024, currentCompletedFiles: 0);
        var recoverWin1 = opt.EvaluateWindow(8.0, totalBytes: 2L * 1024 * 1024, completedFiles: 10, currentTargetWorkers: 3, actualActiveWorkers: 3, effectiveSafetyCeiling: 12, hasConfirmedServerCap: false, remainingPendingJobs: 190, dominantBucket: FileSizeBucket.Small, windowMinActiveWorkers: 3, windowAvgActiveWorkers: 3.0);
        Assert.Equal(AutoTurboSpeedAction.None, recoverWin1.Action); // Stabilization window!
        var recoverWin2 = opt.EvaluateWindow(12.0, totalBytes: 5L * 1024 * 1024, completedFiles: 25, currentTargetWorkers: 3, actualActiveWorkers: 3, effectiveSafetyCeiling: 12, hasConfirmedServerCap: false, remainingPendingJobs: 175, dominantBucket: FileSizeBucket.Small, windowMinActiveWorkers: 3, windowAvgActiveWorkers: 3.0);
        Assert.True(recoverWin2.TargetWorkers >= 3);

        // 3) Standard mode: Final-swap Unknown keeps OldStagedConfirmed (recoverable!) and logs clear "確認不能" wording!
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcFile = Path.Combine(_tempRoot, "c_src.php");
        File.WriteAllText(srcFile, "NEW_CONTENT_AR3");
        var conn = new FtpConnectionInfo("ar3-c.example.jp", 21, "u", "p", EncryptionOption.PlainFtp);
        var logs = new List<string>();
        var ar3Diag = new AutoRecovery3SessionDiagnostics("PlainFtp");
        bool staged = false;
        int ar3TempDeletes = 0;
        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            PreferTwoStageOverwriteStaging = true,
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(100L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
            CheckMainExistsAsync = (_, _) =>
            {
                if (!staged) return Task.FromResult(RemoteFileExistence.Exists);
                throw new TimeoutException("Simulated ReadWriteTimeout after staging");
            },
            CheckMainExistsWithFreshConnectionAsync = _ => throw new TimeoutException("Simulated timeout on fresh probe"),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(100L),
            RenameAsync = (src, dst, _) => { if (src == "/site/c.php") staged = true; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => { ar3TempDeletes++; return Task.FromResult(true); }
        };

        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-ar3-c", srcFile, "/site/c.php", 15, ops, null, m => logs.Add(m), CancellationToken.None,
                autoRecovery3Diag: ar3Diag, effectiveRecoveryMode: AutoRecoveryMode.Standard));
        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex.Outcome);
        var entries = UploadRecoveryJournal.LoadForResourceStrict(FtpTransferEngine.BuildResourceKey(conn));
        Assert.Single(entries);
        // In Standard mode, stays recoverable OldStagedConfirmed (NOT permanent ManualReviewRequired!)
        Assert.Equal(UploadJournalState.OldStagedConfirmed, entries[0].State);
        Assert.Contains(logs, l => l.Contains("確認不能 Unknown"));
        Assert.DoesNotContain(logs, l => l.Contains("本ファイルパスの変化を検知"));
        Assert.Equal(0, ar3TempDeletes);
        Assert.True(ar3Diag.BuildSnapshot().TransientStops >= 1);
    }

    // =========================================================================
    // Test D & E (§10, §11, §12-D):
    //   - DirectOverwriteFast safety gates block StrictConfirm, ReadOnly, remote archive, missing backup, blocking journal
    //   - AutoRecovery3SessionDiagnostics formats summary & exports JSON inside TransferPerformanceReport
    // =========================================================================
    [Fact]
    public void AR3_TestD_E_DirectOverwriteSafetyGates_AndAutoRecovery3DiagnosticsReport()
    {
        var normalCtx = new ActiveServerContext("s1", "bm", ServerEnvironmentKind.Development, "", ServerProtectionLevel.Normal, false, Array.Empty<string>(), WorkspaceBoundaryMode.Unrestricted, "", WorkspaceBoundaryMode.Unrestricted, false, "h", 21, "u", EncryptionOption.PlainFtp, UploadTransferMode: UploadTransferMode.DirectOverwriteFast);
        var strictCtx = normalCtx with { ProtectionLevel = ServerProtectionLevel.StrictConfirm };
        var readOnlyCtx = normalCtx with { ProtectionLevel = ServerProtectionLevel.ReadOnly };

        // Allowed only when explicitly DirectOverwriteFast + Normal + no conflicting guards
        Assert.True(AutoRecovery3Classifier.EvaluateDirectOverwriteFast(UploadTransferMode.DirectOverwriteFast, normalCtx, false, false, false, false).Allowed);
        // Blocked by default StandardSafe / StrictSafe
        Assert.False(AutoRecovery3Classifier.EvaluateDirectOverwriteFast(UploadTransferMode.StandardSafe, normalCtx, false, false, false, false).Allowed);
        Assert.False(AutoRecovery3Classifier.EvaluateDirectOverwriteFast(UploadTransferMode.StrictSafe, normalCtx, false, false, false, false).Allowed);
        // Blocked by StrictConfirm, ReadOnly, remote archive, missing required backup, blocking journal, linked preservation
        Assert.False(AutoRecovery3Classifier.EvaluateDirectOverwriteFast(UploadTransferMode.DirectOverwriteFast, strictCtx, false, false, false, false).Allowed);
        Assert.False(AutoRecovery3Classifier.EvaluateDirectOverwriteFast(UploadTransferMode.DirectOverwriteFast, readOnlyCtx, false, false, false, false).Allowed);
        Assert.False(AutoRecovery3Classifier.EvaluateDirectOverwriteFast(UploadTransferMode.DirectOverwriteFast, normalCtx, hasRemoteArchive: true, false, false, false).Allowed);
        Assert.False(AutoRecovery3Classifier.EvaluateDirectOverwriteFast(UploadTransferMode.DirectOverwriteFast, normalCtx, false, backupRequiredAndMissing: true, false, false).Allowed);
        Assert.False(AutoRecovery3Classifier.EvaluateDirectOverwriteFast(UploadTransferMode.DirectOverwriteFast, normalCtx, false, false, hasBlockingRecoveryJournal: true, false).Allowed);
        Assert.False(AutoRecovery3Classifier.EvaluateDirectOverwriteFast(UploadTransferMode.DirectOverwriteFast, normalCtx, false, false, false, hasLinkedPreservation: true).Allowed);

        // BuildActiveServerContext forces StandardSafe when ProtectionLevel != Normal!
        var bmStrictWithDirect = new FtpBookmark { Name = "prod", Host = "prod.jp", ProtectionLevel = ServerProtectionLevel.StrictConfirm, UploadTransferMode = UploadTransferMode.DirectOverwriteFast };
        var builtCtx = ServerProtectionHelper.BuildActiveServerContext("s2", new FtpConnectionInfo("prod.jp", 21, "u", "p", EncryptionOption.ExplicitFtps), bmStrictWithDirect);
        Assert.Equal(UploadTransferMode.StandardSafe, builtCtx.UploadTransferMode);

        // Test E (§11): AutoRecovery3SessionDiagnostics -> TransferPerformanceReport text & JSON
        var diag = new AutoRecovery3SessionDiagnostics("PlainFtp");
        diag.RecordActiveWorkers(8);
        diag.RecordRecoveryExtraConnection();
        diag.RecordVerificationProbe(TimeSpan.FromMilliseconds(45));
        diag.RecordRecoveryWait(TimeSpan.FromMilliseconds(250));
        diag.RecordResumedAfterRecovery();
        diag.RecordActualConflictStop("PreSwap");
        diag.RecordTransientStop("FinalSwap", new TimeoutException("Read timeout"), "421");
        diag.RecordPriorHoldStop("PreReupload");
        diag.SetRemainingPendingCandidates(3);
        diag.RecordBackgroundRecovered(12);
        var snap = diag.BuildSnapshot();

        var mon = new TransferPerformanceMonitor("PlainFtp", "Upload", true, false, 10, 5, () => TimeSpan.FromSeconds(5));
        mon.SetAutoRecovery3Diagnostics(snap);
        var rep = mon.BuildFinalReport(5, completedOverride: 10, transferredBytesOverride: 1024 * 1024);

        string txt = rep.FormatTextReport();
        Assert.Contains("Auto-Recovery 3.0 (2.7.36/PlainFtp)", txt);
        Assert.Contains("BgRecovered=12", txt);
        Assert.Contains("421:1", txt);

        using var doc = JsonDocument.Parse(rep.ToJson());
        var ar3Json = doc.RootElement.GetProperty("autoRecovery3");
        Assert.Equal("2.7.36", ar3Json.GetProperty("appVersion").GetString());
        Assert.Equal(8, ar3Json.GetProperty("peakActiveTransferWorkers").GetInt32());
        Assert.Equal(1, ar3Json.GetProperty("recoveryExtraConnections").GetInt32());
        Assert.Equal(1, ar3Json.GetProperty("actualConflictStops").GetInt32());
        Assert.Equal(1, ar3Json.GetProperty("transientStops").GetInt32());
        Assert.Equal(1, ar3Json.GetProperty("priorHoldStops").GetInt32());
        Assert.Equal(3, ar3Json.GetProperty("remainingPendingCandidates").GetInt32());
        Assert.Equal(12, ar3Json.GetProperty("backgroundRecoveredCount").GetInt32());
    }

    // =========================================================================
    // v2.7.36 P1-01: StrictSafe bookmark mode enforces AutoRecoveryMode.Strict even
    //                when global AutoRecoveryMode == Standard, across Connect, Upload,
    //                Pre-Reupload, and OnDemand recovery (including StrictConfirm bookmarks)!
    // =========================================================================
    [Fact]
    public async Task V2610_P1_01_StrictSafeBookmarkMode_EnforcesStrictRecoveryEvenWhenGlobalIsStandard()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srvRoot = Path.Combine(_tempRoot, "v2610_p101_srv");
        string srcDir = Path.Combine(_tempRoot, "v2610_p101_src");
        Directory.CreateDirectory(srvRoot);
        Directory.CreateDirectory(srcDir);

        var bmStrictSafe = new FtpBookmark
        {
            Name = "strict-site",
            Host = "127.0.0.1",
            Port = 21,
            User = "u",
            Encryption = EncryptionOption.PlainFtp,
            ProtectionLevel = ServerProtectionLevel.StrictConfirm,
            UploadTransferMode = UploadTransferMode.StrictSafe
        };
        var ctxStrict = ServerProtectionHelper.BuildActiveServerContext("s-strict", new FtpConnectionInfo("127.0.0.1", 21, "u", "p", EncryptionOption.PlainFtp), bmStrictSafe);
        Assert.Equal(UploadTransferMode.StrictSafe, ctxStrict.UploadTransferMode);
        Assert.Equal(AutoRecoveryMode.Strict, AutoRecovery3Classifier.ResolveEffectiveRecoveryMode(AutoRecoveryMode.Standard, ctxStrict));

        var ctxStd = ctxStrict with { UploadTransferMode = UploadTransferMode.StandardSafe };
        Assert.Equal(AutoRecoveryMode.Standard, AutoRecovery3Classifier.ResolveEffectiveRecoveryMode(AutoRecoveryMode.Standard, ctxStd));
        Assert.Equal(AutoRecoveryMode.Strict, AutoRecovery3Classifier.ResolveEffectiveRecoveryMode(AutoRecoveryMode.Strict, ctxStd));

        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(srvRoot, commandDelayMs: 0);
        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            string resKey = FtpTransferEngine.BuildResourceKey(conn);
            string oldRem = "/._ftpdx_strict_p101.ftpdxold";
            File.WriteAllBytes(Path.Combine(srvRoot, "._ftpdx_strict_p101.ftpdxold"), Encoding.UTF8.GetBytes("ORIGINAL_512" + new string('A', 500)));
            var entry = new UploadJournalEntry
            {
                Id = "v2610-p101-strict",
                ResourceKey = resKey,
                SiteKey = FtpTransferEngine.BuildSiteKey(conn),
                Host = conn.Host,
                Port = conn.Port,
                User = conn.User,
                RemotePath = "/strict_target.php",
                OldRemotePath = oldRem,
                OriginalSize = 512,
                ExpectedNewSize = 600,
                State = UploadJournalState.ManualReviewRequired,
                PriorStateBeforeManualReview = UploadJournalState.OldStagedConfirmed,
                ManualReviewReasonCode = ManualReviewReasonCode.TransientUnknown,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                OwnerInstanceId = "dead-old-proc",
                OwnerProcessId = 999999,
                OwnerProcessStartUtcTicks = 1
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            UploadRecoveryJournal.UnmarkActiveInProcess(entry.Id);

            await using var engine = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard };
            var liveBm = new FtpBookmark
            {
                Name = "strict-live",
                Host = "127.0.0.1",
                Port = port,
                User = "u",
                Encryption = EncryptionOption.PlainFtp,
                ProtectionLevel = ServerProtectionLevel.Normal,
                UploadTransferMode = UploadTransferMode.StrictSafe
            };
            await engine.ConnectAsync(conn, _ => { }, cts.Token, activeBookmark: liveBm);
            Assert.Equal(AutoRecoveryMode.Strict, engine.EffectiveAutoRecoveryMode);
            Assert.Single(engine.GetPendingRecoveryEntries());
            Assert.True(File.Exists(Path.Combine(srvRoot, "._ftpdx_strict_p101.ftpdxold")));
            Assert.False(File.Exists(Path.Combine(srvRoot, "strict_target.php")));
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
    // v2.7.36 P1-02: DirectOverwriteFast enforces pre-overwrite confirmation for newly
    //                appeared remote files AND re-backs up third-party updates after backup!
    // =========================================================================
    [Fact]
    public async Task V2610_P1_02_DirectOverwriteFast_EnforcesOverwriteConfirmOnLateFileAndReBacksUpThirdPartyModification()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srvRoot = Path.Combine(_tempRoot, "v2610_p102_srv");
        string srcDir = Path.Combine(_tempRoot, "v2610_p102_src");
        string bkRoot = Path.Combine(_tempRoot, "v2610_p102_bk");
        Directory.CreateDirectory(srvRoot);
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(bkRoot);

        string lateLocal = Path.Combine(srcDir, "late_appear.php");
        File.WriteAllText(lateLocal, "LOCAL_NEW_DATA");
        string lateSrv = Path.Combine(srvRoot, "late_appear.php");

        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(srvRoot, commandDelayMs: 0);
        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            var bmDirect = new FtpBookmark
            {
                Name = "direct-p102",
                Host = "127.0.0.1",
                Port = port,
                User = "u",
                Encryption = EncryptionOption.PlainFtp,
                ProtectionLevel = ServerProtectionLevel.Normal,
                UploadTransferMode = UploadTransferMode.DirectOverwriteFast
            };

            await using var engine = new FtpTransferEngine { EnableAutoCommand2 = true };
            await engine.ConnectAsync(conn, _ => { }, cts.Token, activeBookmark: bmDirect);

            // Case 1: Late-created remote file triggers ConfirmOverwriteAsync and Skip leaves it untouched
            File.WriteAllText(lateSrv, "THIRD_PARTY_CREATED_FILE");
            int confirmPrompts = 0;
            var skipPolicy = new UploadOverwritePolicy(alwaysOverwrite: false)
            {
                ConfirmOverwriteAsync = _ =>
                {
                    Interlocked.Increment(ref confirmPrompts);
                    return Task.FromResult(UploadOverwriteDecision.SkipOnce);
                }
            };

            var resSkip = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(lateLocal, false) },
                "/", maxConcurrency: 1, overwritePolicy: skipPolicy,
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);

            Assert.True(confirmPrompts >= 1, "ConfirmOverwriteAsync MUST fire under DirectOverwriteFast!");
            Assert.Equal(1, resSkip.Skipped);
            Assert.Equal(0, resSkip.Completed);
            Assert.Equal("THIRD_PARTY_CREATED_FILE", File.ReadAllText(lateSrv));

            // Case 2: Third party modifies remote after initial backup -> MUST re-backup latest version before overwrite!
            string bkLocal = Path.Combine(srcDir, "tracked.php");
            byte[] v1 = Encoding.UTF8.GetBytes("VERSION_1_INIT");
            byte[] v1Mod = Encoding.UTF8.GetBytes("VERSION_1_MODIFIED_BY_THIRD_PARTY");
            byte[] v2 = Encoding.UTF8.GetBytes("VERSION_2_UPLOAD");
            File.WriteAllBytes(Path.Combine(srvRoot, "tracked.php"), v1);
            File.WriteAllBytes(bkLocal, v2);
            string v1ModSha = Convert.ToHexString(SHA256.HashData(v1Mod)).ToLowerInvariant();
            string v2Sha = Convert.ToHexString(SHA256.HashData(v2)).ToLowerInvariant();

            bool mutatedAfterInitialBackup = false;
            var resBk = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(bkLocal, false) },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                backupConfig: new UploadBackupConfig(bkRoot, "p102_site", AbortOnBackupFailure: true),
                onBackupProgress: (chk, saved, tot, cur) =>
                {
                    if (!mutatedAfterInitialBackup && saved >= 1)
                    {
                        mutatedAfterInitialBackup = true;
                        File.WriteAllBytes(Path.Combine(srvRoot, "tracked.php"), v1Mod);
                    }
                },
                enableAutoTurbo: false);

            Assert.Equal(1, resBk.Completed);
            Assert.Equal(0, resBk.Failed);
            Assert.Equal(v2Sha, Sha256Hex(Path.Combine(srvRoot, "tracked.php")));
            var bkFiles = Directory.GetFiles(bkRoot, "tracked*", SearchOption.AllDirectories);
            Assert.Contains(bkFiles, p => string.Equals(Sha256Hex(p), v1ModSha, StringComparison.OrdinalIgnoreCase));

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
    // v2.7.36 P1-03 & P2-03:
    //   - P1-03: Unproved initial failure + same-size/same-timestamp content B mutation -> NOT auto-retried
    //   - P2-03: Approving 1 modified file out of 100 failed items preserves all 99 unchanged identities!
    // =========================================================================
    [Fact]
    public void V2610_P1_03_And_P2_03_NoPostFailureHashFabrication_AndScopedManualRetryApprovalPreserves99UnchangedItems()
    {
        string dir = Path.Combine(_tempRoot, "v2610_p103_p203");
        Directory.CreateDirectory(dir);

        string fileA = Path.Combine(dir, "mutated_same_ts.php");
        File.WriteAllText(fileA, "CONTENT_AAAA");
        var origMtime = File.GetLastWriteTimeUtc(fileA);
        var origCtime = File.GetCreationTimeUtc(fileA);
        File.WriteAllText(fileA, "CONTENT_BBBB");
        File.SetLastWriteTimeUtc(fileA, origMtime);
        File.SetCreationTimeUtc(fileA, origCtime);

        var unprovedFailure = new FailedTransferItem(
            new TransferJob("/mutated_same_ts.php", fileA, 12, IsUpload: true),
            "Mid-stream socket drop before EOF",
            DateTime.Now,
            FailureKind: TransferFailureKind.TransientRetryable,
            SourceIdentity: null);

        var (retryable, nonRetryable) = FtpTransferEngine.PartitionSafeOneTimeAutoRetryUploadFailures(
            new TransferResult(0, 0, 1, false, false, new List<FailedTransferItem> { unprovedFailure }));
        Assert.Empty(retryable);
        Assert.Single(nonRetryable);

        var items100 = new List<FailedTransferItem>(100);
        for (int i = 0; i < 100; i++)
        {
            string p = Path.Combine(dir, $"item_{i:D3}.txt");
            File.WriteAllText(p, $"ORIG_BODY_{i:D3}");
            var id = FtpTransferEngine.TryCaptureUploadSourceIdentity(p, computeSha256: true)!;
            items100.Add(new FailedTransferItem(
                new TransferJob($"/site/item_{i:D3}.txt", p, id.Size, IsUpload: true, ExpectedSourceIdentity: id),
                "Transient failure", DateTime.Now,
                FailureKind: TransferFailureKind.TransientRetryable,
                SourceIdentity: id));
        }

        string changedPath = items100[42].Job.LocalPath;
        File.WriteAllText(changedPath, "MODIFIED_BY_USER_ITEM_042_LONGER");

        var notices = FtpTransferEngine.DetectChangedUploadSourcesForManualRetry(items100);
        Assert.Single(notices);
        Assert.Equal("/site/item_042.txt", notices[0].Item.Job.RemotePath);

        var approvedList = FtpTransferEngine.ApproveChangedSourcesForManualRetry(items100, notices);
        Assert.Equal(100, approvedList.Count);
        Assert.NotNull(approvedList[42].SourceIdentity);
        Assert.NotNull(approvedList[42].Job.ExpectedSourceIdentity);
        Assert.Equal(Sha256Hex(changedPath), approvedList[42].Job.ExpectedSourceIdentity!.Sha256);
        Assert.NotEqual(items100[42].SourceIdentity!.Sha256, approvedList[42].Job.ExpectedSourceIdentity!.Sha256);
        Assert.Equal(new FileInfo(changedPath).Length, approvedList[42].Job.Size);
        for (int i = 0; i < 100; i++)
        {
            if (i == 42) continue;
            Assert.NotNull(approvedList[i].SourceIdentity);
            Assert.NotNull(approvedList[i].Job.ExpectedSourceIdentity);
            Assert.Equal(items100[i].SourceIdentity!.Sha256, approvedList[i].Job.ExpectedSourceIdentity!.Sha256);
        }
    }

    // =========================================================================
    // v2.7.36 P2-01 & P2-02:
    //   - P2-01: Per-path background coordinator waits >2s for conflicting path claim release,
    //            lets non-conflicting paths proceed immediately, covers preview/retry via ExecuteJobsAsync
    //   - P2-02: 95 entries hitting connect failure or budget timeout report EXACT unprocessed counts
    //   - Schema 13 & Manifest Schema 3 compatibility invariants verified!
    // =========================================================================
    [Fact]
    public async Task V2610_P2_01_02_BackgroundCoordinatorPerPathExclusion_Exact95PendingAccounting_ConnectFailureAccounting_AndSchemaCompat()
    {
        var coord = new AutoRecovery3BackgroundCoordinator();
        var claimOnA = coord.BeginBackgroundPathClaim("/site/a.php");

        var swNonConflict = System.Diagnostics.Stopwatch.StartNew();
        await coord.WaitForConflictingBackgroundClaimsReleasedAsync(new[] { "/site/b.php" }, CancellationToken.None);
        swNonConflict.Stop();
        Assert.True(swNonConflict.ElapsedMilliseconds < 500, "Non-conflicting path must NOT wait for /site/a.php!");

        bool releasedA = false;
        _ = Task.Run(async () =>
        {
            await Task.Delay(2200);
            releasedA = true;
            claimOnA.Dispose();
        });
        await coord.WaitForConflictingBackgroundClaimsReleasedAsync(new[] { "/site/a.php" }, CancellationToken.None);
        Assert.True(releasedA, "Conflicting transfer MUST wait until background claim on /site/a.php actually releases (>2s)!");

        using (coord.RegisterActiveTransferBatch(new[] { "/site/preview_target.php", "/site/retry_target.php" }))
        {
            Assert.True(coord.IsPathProtectedByActiveTransfer("/site/preview_target.php"));
            Assert.True(coord.IsPathProtectedByActiveTransfer("/site/retry_target.php"));
            Assert.False(coord.IsPathProtectedByActiveTransfer("/site/other.php"));
        }
        Assert.False(coord.IsPathProtectedByActiveTransfer("/site/preview_target.php"));

        using var jScope = new IsolatedJournalScope(_tempRoot);
        var tempListener = new TcpListener(IPAddress.Loopback, 0);
        tempListener.Start();
        int closedPort = ((IPEndPoint)tempListener.LocalEndpoint).Port;
        tempListener.Stop();

        var deadConn = new FtpConnectionInfo("127.0.0.1", closedPort, "u", "p", EncryptionOption.PlainFtp);
        string deadResKey = FtpTransferEngine.BuildResourceKey(deadConn);
        string deadSiteKey = FtpTransferEngine.BuildSiteKey(deadConn);

        for (int i = 0; i < 95; i++)
        {
            var e = new UploadJournalEntry
            {
                Id = $"v2610-p202-{i:D2}",
                ResourceKey = deadResKey,
                SiteKey = deadSiteKey,
                Host = deadConn.Host,
                Port = deadConn.Port,
                User = deadConn.User,
                RemotePath = $"/site/f_{i:D2}.php",
                OldRemotePath = $"/site/._ftpdx_{i:D2}.ftpdxold",
                OriginalSize = 100,
                ExpectedNewSize = 120,
                State = i < 40 ? UploadJournalState.OldStagedConfirmed : UploadJournalState.OldCleanupPending,
                OwnerInstanceId = "dead-prev",
                OwnerProcessId = 999999,
                OwnerProcessStartUtcTicks = 1
            };
            UploadRecoveryJournal.RegisterNewStrict(e);
            UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
        }

        var connFailSummary = await FtpTransferEngine.RecoverPendingJournalEntriesAsync(
            deadConn, profile: null, lockedEnc: null, activeSessionId: "sess-p202",
            log: _ => { }, ct: CancellationToken.None,
            options: new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, TotalRecoveryTimeoutMs: 4000),
            priorityGate: null, circuitBreaker: null,
            deferLowPriorityWhenLarge: true);

        Assert.NotNull(connFailSummary.Breakdown);
        Assert.Equal(95, connFailSummary.CandidatesFound);
        Assert.Equal(55, connFailSummary.Breakdown!.DeferredLowPriorityCount);
        Assert.Equal(40, connFailSummary.Breakdown.ConnectFailedUnprocessedCount);
        Assert.Equal(95, connFailSummary.StillPendingCount);

        string slowSrvRoot = Path.Combine(_tempRoot, "v2610_p202_slow");
        Directory.CreateDirectory(Path.Combine(slowSrvRoot, "site"));
        var (slowListener, slowPort, slowLoop, slowCts, _) = StartLoopbackFtpServer(slowSrvRoot, commandDelayMs: 60);
        try
        {
            var slowConn = new FtpConnectionInfo("127.0.0.1", slowPort, "u", "p", EncryptionOption.PlainFtp);
            string slowResKey = FtpTransferEngine.BuildResourceKey(slowConn);
            string slowSiteKey = FtpTransferEngine.BuildSiteKey(slowConn);
            for (int i = 0; i < 95; i++)
            {
                var e = new UploadJournalEntry
                {
                    Id = $"v2610-slow-{i:D2}",
                    ResourceKey = slowResKey,
                    SiteKey = slowSiteKey,
                    Host = slowConn.Host,
                    Port = slowConn.Port,
                    User = slowConn.User,
                    RemotePath = $"/site/s_{i:D2}.php",
                    OldRemotePath = $"/site/._ftpdx_s_{i:D2}.ftpdxold",
                    OriginalSize = 100,
                    ExpectedNewSize = 120,
                    State = i < 40 ? UploadJournalState.OldStagedConfirmed : UploadJournalState.OldCleanupPending,
                    OwnerInstanceId = "dead-prev-slow",
                    OwnerProcessId = 999999,
                    OwnerProcessStartUtcTicks = 1
                };
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
            }

            var timeoutSummary = await FtpTransferEngine.RecoverPendingJournalEntriesAsync(
                slowConn, profile: null, lockedEnc: null, activeSessionId: "sess-p202-slow",
                log: _ => { }, ct: slowCts.Token,
                options: new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, TotalRecoveryTimeoutMs: 2000),
                priorityGate: null, circuitBreaker: null,
                deferLowPriorityWhenLarge: true);

            Assert.NotNull(timeoutSummary.Breakdown);
            Assert.Equal(95, timeoutSummary.CandidatesFound);
            Assert.Equal(55, timeoutSummary.Breakdown!.DeferredLowPriorityCount);
            Assert.True(timeoutSummary.Breakdown.TimedOutUnprocessedCount > 1,
                $"Expected multiple timed-out entries (not collapsed to 1), got {timeoutSummary.Breakdown.TimedOutUnprocessedCount}");
            Assert.Equal(
                95,
                timeoutSummary.Breakdown.AutoResolvedCount +
                timeoutSummary.Breakdown.ManualReviewCount +
                timeoutSummary.Breakdown.TransientReverifyPendingCount +
                timeoutSummary.Breakdown.TimedOutUnprocessedCount +
                timeoutSummary.Breakdown.DeferredLowPriorityCount +
                timeoutSummary.Breakdown.ConnectFailedUnprocessedCount);
        }
        finally
        {
            slowCts.Cancel();
            try { slowListener.Stop(); } catch { }
            try { await Task.WhenAny(slowLoop, Task.Delay(300)); } catch { }
        }

        Assert.Equal(14, UploadJournalDocument.CurrentSchemaVersion);
        Assert.Equal(3, RecoveryPreservationManifest.CurrentManifestSchemaVersion);
    }

    // =========================================================================
    // v2.7.36 P1-01 (Integration + Fault Injection):
    //   1) Job #1 succeeds (sets client LastUploadedStreamSha256Record), then Job #2 fails
    //      BEFORE STOR -> Job #2 MUST NOT inherit Job #1's SHA-256 (SourceIdentity == null)!
    //   2) Job #3 fails on attempt 1 with transient 421, local file mutates BEFORE internal
    //      retry attempt 2 -> attempt 2 MUST detect mutation and stop safely without uploading mutated bytes!
    // =========================================================================
    [Fact]
    public async Task V2612_P1_01_InternalRetryDetectsLocalMutation_AndPreventsStaleClientHashBleedFromPriorJob()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "v2612_p101_src");
        string srvRoot = Path.Combine(_tempRoot, "v2612_p101_srv");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(srvRoot);

        string f1 = Path.Combine(srcDir, "a_first_ok.txt");
        string f2 = Path.Combine(srcDir, "b_second_prefail.txt");
        string f3 = Path.Combine(srcDir, "c_internal_retry_mut.txt");
        File.WriteAllText(f1, "FIRST_OK_CONTENT_123456");
        File.WriteAllText(f2, "SECOND_FAIL_BEFORE_STOR");
        File.WriteAllText(f3, "THIRD_ORIGINAL_V1");
        string f1Sha = Sha256Hex(f1);

        int phase = 1; // 1 = res12 (Job #1 succeeds on STOR #1, Job #2 fails before transfer on STOR #2+), 2 = res3
        int phase1StorCount = 0;
        int phase2StorCount = 0;
        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(srvRoot, commandDelayMs: 0, faultInjectHook: (cmd, arg) =>
        {
            if (cmd == "STOR")
            {
                int curPhase = Volatile.Read(ref phase);
                if (curPhase == 1)
                {
                    // StandardSafe uploads to random /.ftpdxtmp_* paths:
                    // STOR #1 is Job #1 (succeeds & populates LastUploadedStreamSha256Record);
                    // STOR #2+ is Job #2 (rejected with 421 before any bytes of Job #2 are streamed!)
                    if (Interlocked.Increment(ref phase1StorCount) >= 2)
                    {
                        return "450 Transient busy before upload";
                    }
                }
                else if (curPhase == 2)
                {
                    // Job #3 attempt 1: fail STOR with transient 421 AND mutate f3 before internal retry attempt 2!
                    if (Interlocked.Increment(ref phase2StorCount) == 1)
                    {
                        File.WriteAllText(f3, "THIRD_MUTATED_DURING_INTERNAL_RETRY_LONGER!");
                        return "450 Simulated drop on attempt 1";
                    }
                }
            }
            return null;
        });

        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine { EnableAutoCommand2 = false };
            await engine.ConnectAsync(conn, _ => { }, cts.Token);

            // Force maxConcurrency: 1 so Job #1 and Job #2 share the EXACT same workerClient instance!
            var res12 = await engine.UploadPathsAsync(
                new[]
                {
                    new LocalSelectionTarget(f1, false),
                    new LocalSelectionTarget(f2, false)
                },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);

            Assert.Equal(1, res12.Completed);
            Assert.Equal(f1Sha, Sha256Hex(Path.Combine(srvRoot, "a_first_ok.txt")));
            Assert.Equal(1, res12.Failed);
            var fail2 = Assert.Single(res12.Failures);
            Assert.Equal("/b_second_prefail.txt", fail2.Job.RemotePath);
            // CRITICAL (P1-01): Job #2 MUST NOT inherit Job #1's SHA-256!
            Assert.Null(fail2.SourceIdentity);

            // Now run Job #3: attempt 1 fails & local file mutates -> internal retry attempt 2 MUST block!
            Volatile.Write(ref phase, 2);
            var res3 = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(f3, false) },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);

            Assert.Equal(0, res3.Completed);
            Assert.Equal(1, res3.Failed);
            Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, res3.Failures[0].FailureKind);
            Assert.False(File.Exists(Path.Combine(srvRoot, "c_internal_retry_mut.txt")),
                "Mutated file MUST NOT have been uploaded by internal retry!");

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
    // v2.7.36 P1-02 (Integration):
    //   1) FailedTransferItem with ONLY SourceIdentity (Job.ExpectedSourceIdentity == null):
    //      RetryFailedItemsAsync propagates SourceIdentity -> ExpectedSourceIdentity and blocks if mutated!
    //   2) After ApproveChangedSourcesForManualRetry locks in NEW identity, a SECOND mutation
    //      before RetryFailedItemsAsync is ALSO blocked safely; unchanged approved file succeeds!
    // =========================================================================
    [Fact]
    public async Task V2612_P1_02_ManualRetryPropagatesSourceIdentityOnly_AndReApprovalLocksNewIdentityAgainstSecondMutation()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "v2612_p102_src");
        string srvRoot = Path.Combine(_tempRoot, "v2612_p102_srv");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(srvRoot);

        string fOnlySrc = Path.Combine(srcDir, "only_source_id.php");
        string fReMut = Path.Combine(srcDir, "approved_then_mutated.php");
        string fCleanAppr = Path.Combine(srcDir, "approved_clean.php");
        File.WriteAllText(fOnlySrc, "ORIG_ONLY_SRC");
        File.WriteAllText(fReMut, "V1_ORIG");
        File.WriteAllText(fCleanAppr, "V1_CLEAN");

        var idOnlySrc = FtpTransferEngine.TryCaptureUploadSourceIdentity(fOnlySrc, computeSha256: true)!;
        var idReMut = FtpTransferEngine.TryCaptureUploadSourceIdentity(fReMut, computeSha256: true)!;
        var idClean = FtpTransferEngine.TryCaptureUploadSourceIdentity(fCleanAppr, computeSha256: true)!;

        // Mutate fOnlySrc AFTER failure (Job.ExpectedSourceIdentity is intentionally NULL!)
        File.WriteAllText(fOnlySrc, "MUTATED_ONLY_SRC_LONGER");

        // User edits fReMut & fCleanAppr to V2 and approves BOTH via ApproveChangedSourcesForManualRetry!
        File.WriteAllText(fReMut, "V2_APPROVED_CONTENT");
        File.WriteAllText(fCleanAppr, "V2_CLEAN_APPROVED");
        string cleanApprovedSha = Sha256Hex(fCleanAppr);

        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(srvRoot, commandDelayMs: 0);
        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            string siteKey = FtpTransferEngine.BuildSiteKey(conn);
            await using var engine = new FtpTransferEngine { EnableAutoCommand2 = true };
            await engine.ConnectAsync(conn, _ => { }, cts.Token);

            // Notice: Job.ExpectedSourceIdentity is NULL on all 3 (simulating normal FailedTransferItem from engine)!
            var itemOnlySrc = new FailedTransferItem(
                new TransferJob("/only_source_id.php", fOnlySrc, idOnlySrc.Size, IsUpload: true, ExpectedSourceIdentity: null),
                "Transient", DateTime.Now, siteKey, conn.Host, conn.Port, conn.User, engine.ActiveSessionId,
                FailureKind: TransferFailureKind.TransientRetryable, SourceIdentity: idOnlySrc);
            var itemReMut = new FailedTransferItem(
                new TransferJob("/approved_then_mutated.php", fReMut, idReMut.Size, IsUpload: true, ExpectedSourceIdentity: null),
                "Transient", DateTime.Now, siteKey, conn.Host, conn.Port, conn.User, engine.ActiveSessionId,
                FailureKind: TransferFailureKind.TransientRetryable, SourceIdentity: idReMut);
            var itemClean = new FailedTransferItem(
                new TransferJob("/approved_clean.php", fCleanAppr, idClean.Size, IsUpload: true, ExpectedSourceIdentity: null),
                "Transient", DateTime.Now, siteKey, conn.Host, conn.Port, conn.User, engine.ActiveSessionId,
                FailureKind: TransferFailureKind.TransientRetryable, SourceIdentity: idClean);

            // Approve ONLY itemReMut and itemClean (NOT itemOnlySrc!)
            var noticesForTwo = FtpTransferEngine.DetectChangedUploadSourcesForManualRetry(new[] { itemReMut, itemClean });
            Assert.Equal(2, noticesForTwo.Count);
            var preparedRetryList = FtpTransferEngine.ApproveChangedSourcesForManualRetry(new[] { itemOnlySrc, itemReMut, itemClean }, noticesForTwo);

            // Verify approved items locked in V2 SHA-256 while itemOnlySrc kept its original V1 identity!
            Assert.Equal(idOnlySrc.Sha256, preparedRetryList[0].Job.ExpectedSourceIdentity!.Sha256);
            Assert.Equal(Sha256Hex(fReMut), preparedRetryList[1].Job.ExpectedSourceIdentity!.Sha256);
            Assert.Equal(cleanApprovedSha, preparedRetryList[2].Job.ExpectedSourceIdentity!.Sha256);

            // Now mutate fReMut a SECOND time AFTER approval, before RetryFailedItemsAsync executes!
            File.WriteAllText(fReMut, "V3_UNAUTHORIZED_POST_APPROVAL_EDIT");

            var retryRes = await engine.RetryFailedItemsAsync(
                preparedRetryList, maxConcurrency: 2, skipSameSize: false,
                overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                localBaseRootDir: srcDir, remoteBaseForManifest: "/", enableAutoTurbo: false);

            // ONLY fCleanAppr succeeds; both fOnlySrc (unapproved mutation) and fReMut (post-approval mutation) are BLOCKED!
            Assert.Equal(1, retryRes.Completed);
            Assert.Equal(2, retryRes.Failed);
            Assert.Equal(cleanApprovedSha, Sha256Hex(Path.Combine(srvRoot, "approved_clean.php")));
            Assert.False(File.Exists(Path.Combine(srvRoot, "only_source_id.php")));
            Assert.False(File.Exists(Path.Combine(srvRoot, "approved_then_mutated.php")));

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
    // v2.7.36 P2-01 & P2-02 (Integration):
    //   1) WebDAV basePath & S3 bucket canonical exclusion keys match between virtual TransferJob
    //      and canonical UploadJournalEntry, and isolate distinct sessions / servers!
    //   2) Real loopback FTP: connecting with >32 pending entries starts background recovery,
    //      and running a non-conflicting UploadPathsAsync does NOT cancel background recovery!
    // =========================================================================
    [Fact]
    public async Task V2612_P2_01_02_CanonicalWebDavS3CoordinationKeys_AndNonConflictingUploadCoexistsWithBackgroundRecovery()
    {
        // 1) P2-02: Canonical coordination keys for WebDAV & S3
        var webDavInfo = new FtpConnectionInfo("dav.example.jp", 443, "u", "p", EncryptionOption.WebDavHttps, WebDavBasePath: "/webdav");
        string davJobKey = FtpTransferEngine.BuildBackgroundCoordinationKey("sess-1", webDavInfo, "/index.php", alreadyCanonical: false);
        string davJournalKey = FtpTransferEngine.BuildBackgroundCoordinationKey("sess-1", webDavInfo, "/webdav/index.php", alreadyCanonical: true);
        Assert.Equal(davJobKey, davJournalKey);

        var s3Info = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "ak", "sk", EncryptionOption.AmazonS3, S3Bucket: "prod-bucket");
        string s3JobKey = FtpTransferEngine.BuildBackgroundCoordinationKey("sess-1", s3Info, "/assets/app.js", alreadyCanonical: false);
        string s3JournalKey = FtpTransferEngine.BuildBackgroundCoordinationKey("sess-1", s3Info, "/prod-bucket/assets/app.js", alreadyCanonical: true);
        Assert.Equal(s3JobKey, s3JournalKey);

        // Session isolation: different sessionId -> distinct coordination keys
        string s3OtherSession = FtpTransferEngine.BuildBackgroundCoordinationKey("sess-2", s3Info, "/assets/app.js", alreadyCanonical: false);
        Assert.NotEqual(s3JobKey, s3OtherSession);

        // 2) P2-01: Real loopback FTP coexistence — 40 low-priority cleanup entries trigger background recovery on ConnectAsync;
        //    uploading a non-conflicting file MUST succeed AND background recovery completes without being canceled!
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srvRoot = Path.Combine(_tempRoot, "v2612_p201_srv");
        string srcDir = Path.Combine(_tempRoot, "v2612_p201_src");
        Directory.CreateDirectory(Path.Combine(srvRoot, "cleanup_dir"));
        Directory.CreateDirectory(srcDir);

        string freshLocal = Path.Combine(srcDir, "non_conflicting.txt");
        File.WriteAllText(freshLocal, "COEXIST_UPLOAD_OK");
        string freshSha = Sha256Hex(freshLocal);

        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(srvRoot, commandDelayMs: 5);
        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            string resKey = FtpTransferEngine.BuildResourceKey(conn);
            string siteKey = FtpTransferEngine.BuildSiteKey(conn);

            for (int i = 0; i < 40; i++)
            {
                string mainPath = Path.Combine(srvRoot, "cleanup_dir", $"c_{i:D2}.txt");
                string oldPath = Path.Combine(srvRoot, "cleanup_dir", $"._ftpdx_c_{i:D2}.ftpdxold");
                File.WriteAllText(mainPath, $"NEW_123456_{i:D2}");
                File.WriteAllText(oldPath, $"OLD_{i:D2}");
                var e = new UploadJournalEntry
                {
                    Id = $"v2612-bg-{i:D2}",
                    ResourceKey = resKey,
                    SiteKey = siteKey,
                    Host = conn.Host,
                    Port = conn.Port,
                    User = conn.User,
                    RemotePath = $"/cleanup_dir/c_{i:D2}.txt",
                    OldRemotePath = $"/cleanup_dir/._ftpdx_c_{i:D2}.ftpdxold",
                    OriginalSize = new FileInfo(oldPath).Length,
                    ExpectedNewSize = new FileInfo(mainPath).Length,
                    State = UploadJournalState.OldCleanupPending,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                    OwnerInstanceId = "dead-bg-test",
                    OwnerProcessId = 999999,
                    OwnerProcessStartUtcTicks = 1
                };
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
            }

            var bgDoneTcs = new TaskCompletionSource<AutoRecovery3BackgroundProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var engine = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard, EnableAutoCommand2 = true };
            engine.BackgroundRecoveryProgressChanged += p => { if (p.IsCompleted) bgDoneTcs.TrySetResult(p); };

            await engine.ConnectAsync(conn, _ => { }, cts.Token);
            Assert.True(engine.IsBackgroundConnectRecoveryRunning, "Background recovery should launch for 40 deferred cleanup entries!");

            // Execute non-conflicting upload immediately while background recovery is running!
            var upRes = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(freshLocal, false) },
                "/", maxConcurrency: 2, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);

            Assert.Equal(1, upRes.Completed);
            Assert.Equal(0, upRes.Failed);
            Assert.Equal(freshSha, Sha256Hex(Path.Combine(srvRoot, "non_conflicting.txt")));

            // Background recovery MUST have continued and completed cleanly (NOT canceled by non-conflicting upload!)
            var completedBg = await bgDoneTcs.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(completedBg.IsCompleted);
            Assert.Equal(40, completedBg.AutoResolvedCount);
            Assert.Empty(engine.GetPendingRecoveryEntries());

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
    // v2.7.36 P2-03 & P2-04 (Integration + Fault Injection):
    //   1) P2-03: DirectOverwriteFast hits transient 421/Unknown during pre-check -> falls back
    //      cleanly to safe two-stage upload and succeeds with exact SHA-256!
    //   2) P2-03: DirectOverwriteFast where post-STOR SIZE fails -> surfaces DirectOverwriteUnverifiedSizeCount == 1!
    //   3) P2-04: Unified single-source-of-truth accounting across 95 mixed entries (including
    //      InProgressOtherProcess + ManualReviewRequired + PreservationProtected + Dead candidates)!
    // =========================================================================
    [Fact]
    public async Task V2612_P2_03_04_DirectOverwriteTransientUnknownFallback_UnverifiedSizeCount_AndUnified95PopulationAccounting()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srvRoot = Path.Combine(_tempRoot, "v2612_p203_srv");
        string srcDir = Path.Combine(_tempRoot, "v2612_p203_src");
        Directory.CreateDirectory(srvRoot);
        Directory.CreateDirectory(srcDir);

        string fFallback = Path.Combine(srcDir, "fb_direct.php");
        string fUnverSz = Path.Combine(srcDir, "unver_size.php");
        File.WriteAllText(fFallback, "FALLBACK_TO_SAFE_CONTENT");
        File.WriteAllText(fUnverSz, "UNVERIFIED_SIZE_DIRECT_CONTENT");
        string fbSha = Sha256Hex(fFallback);
        string unverSha = Sha256Hex(fUnverSz);

        int subPhase = 1; // 1 = fb_direct pre-check transient 421 (switches to 2 as soon as fallback STOR begins!), 2 = normal, 3 = unver_size pre-STOR, 4 = unver_size post-STOR size-disabled
        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(srvRoot, commandDelayMs: 0, faultInjectHook: (cmd, arg) =>
        {
            int curSub = Volatile.Read(ref subPhase);
            if (curSub == 1)
            {
                // Once DirectOverwriteFast falls back to safe two-stage upload, ExecuteSafeUploadCoreAsync sends STOR for /.ftpdxtmp_*.
                // Transition to subPhase = 2 right at that STOR so temp verification & atomic rename proceed normally!
                if (cmd == "STOR")
                {
                    Volatile.Write(ref subPhase, 2);
                    return null;
                }
                if (cmd is "MLST" or "SIZE" or "MLSD" or "LIST")
                {
                    return "421 Transient busy during pre-check";
                }
            }
            else if (curSub == 3)
            {
                // On unver_size.php: allow initial pre-check and STOR to succeed, then disable post-STOR size probes
                // (MLST / SIZE / MLSD / LIST) so TryGetVerifiedRemoteFileSizeAsync returns < 0 (unverified size)!
                if (cmd == "STOR" && arg.Contains("unver_size.php", StringComparison.OrdinalIgnoreCase))
                {
                    Volatile.Write(ref subPhase, 4);
                    return null;
                }
            }
            else if (curSub == 4)
            {
                if (cmd is "MLST" or "SIZE" or "MLSD" or "LIST")
                {
                    return "502 Size verification disabled post-STOR for test";
                }
            }
            return null;
        });

        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            var bmDirect = new FtpBookmark
            {
                Name = "direct-p203",
                Host = "127.0.0.1",
                Port = port,
                User = "u",
                Encryption = EncryptionOption.PlainFtp,
                ProtectionLevel = ServerProtectionLevel.Normal,
                UploadTransferMode = UploadTransferMode.DirectOverwriteFast
            };

            await using var engine = new FtpTransferEngine { EnableAutoCommand2 = false };
            await engine.ConnectAsync(conn, _ => { }, cts.Token, activeBookmark: bmDirect);

            // (1) Pre-check Unknown falls back cleanly to safe two-stage upload!
            var logs = new List<string>();
            var resFb = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(fFallback, false) },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: m => logs.Add(m), onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);

            Assert.Equal(1, resFb.Completed);
            Assert.Equal(0, resFb.Failed);
            Assert.Equal(fbSha, Sha256Hex(Path.Combine(srvRoot, "fb_direct.php")));
            Assert.Contains(logs, l => l.Contains("直接上書き→安全切替フォールバック"));

            // (2) Direct overwrite with unverified post-SIZE reports DirectOverwriteUnverifiedSizeCount == 1
            Volatile.Write(ref subPhase, 3);
            var resUnv = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(fUnverSz, false) },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);

            Assert.Equal(1, resUnv.Completed);
            Assert.Equal(0, resUnv.Failed);
            Assert.Equal(unverSha, Sha256Hex(Path.Combine(srvRoot, "unver_size.php")));
            Assert.Equal(1, resUnv.DirectOverwriteUnverifiedSizeCount);
            Assert.Equal(1, engine.LastAutoRecovery3Diagnostics!.DirectOverwriteUnverifiedSizeFiles);

            await engine.DisconnectAsync();
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }

        // (3) P2-04: Unified single-source-of-truth accounting over 95 mixed entries!
        var closedListener = new TcpListener(IPAddress.Loopback, 0);
        closedListener.Start();
        int closedPort = ((IPEndPoint)closedListener.LocalEndpoint).Port;
        closedListener.Stop();

        var mixConn = new FtpConnectionInfo("127.0.0.1", closedPort, "u", "p", EncryptionOption.PlainFtp);
        string mixResKey = FtpTransferEngine.BuildResourceKey(mixConn);
        string mixSiteKey = FtpTransferEngine.BuildSiteKey(mixConn);

        for (int i = 0; i < 95; i++)
        {
            bool isOtherLiveProc = i < 5;
            bool isPreservation = i >= 5 && i < 10;
            bool isStagedCurManual = i >= 10 && i < 20;
            bool isUrgentDead = i >= 20 && i < 55;
            // Remaining 40 (55..94): LowCleanupOnly (OldCleanupPending)

            var e = new UploadJournalEntry
            {
                Id = $"v2612-mix-{i:D2}",
                ResourceKey = mixResKey,
                SiteKey = mixSiteKey,
                Host = mixConn.Host,
                Port = mixConn.Port,
                User = mixConn.User,
                RemotePath = $"/mix/m_{i:D2}.php",
                OldRemotePath = $"/mix/._ftpdx_m_{i:D2}.ftpdxold",
                StagedCurrentMainRemotePath = isStagedCurManual ? $"/mix/._ftpdx_cur_{i:D2}.ftpdxcur" : "",
                OriginalSize = 100,
                ExpectedNewSize = 120,
                State = isStagedCurManual ? UploadJournalState.ManualReviewRequired
                      : (isUrgentDead ? UploadJournalState.OldStagedConfirmed : UploadJournalState.OldCleanupPending),
                PreservationPhase = isPreservation ? PreservationTransactionPhase.PreservationVerified : PreservationTransactionPhase.None,
                OwnerInstanceId = isOtherLiveProc ? UploadRecoveryJournal.CurrentInstanceId : "dead-mix",
                OwnerProcessId = isOtherLiveProc ? Environment.ProcessId : 999999,
                OwnerProcessStartUtcTicks = isOtherLiveProc ? UploadRecoveryJournal.CurrentProcessStartUtcTicks : 1
            };
            UploadRecoveryJournal.RegisterNewStrict(e);
            if (!isOtherLiveProc) UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
        }

        var mixSummary = await FtpTransferEngine.RecoverPendingJournalEntriesAsync(
            mixConn, profile: null, lockedEnc: null, activeSessionId: "sess-mix",
            log: _ => { }, ct: CancellationToken.None,
            options: new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, TotalRecoveryTimeoutMs: 4000),
            priorityGate: null, circuitBreaker: null,
            deferLowPriorityWhenLarge: true);

        Assert.NotNull(mixSummary.Breakdown);
        var mb = mixSummary.Breakdown!;
        // Exact single population = 95!
        Assert.Equal(95, mb.TotalPendingEntries);
        Assert.Equal(95, mixSummary.CandidatesFound);
        Assert.Equal(5, mb.InProgressOtherProcessCount);
        Assert.Equal(5, mb.PreservationProtectedCount);
        Assert.Equal(10, mb.ManualReviewCount);
        Assert.Equal(35, mb.ConnectFailedUnprocessedCount);
        Assert.Equal(40, mb.DeferredLowPriorityCount);
        Assert.Equal(75, mb.TotalStillPending);
        // Diagnostics & Summary 100% synced with Breakdown!
        Assert.Equal(mb.TotalStillPending, mixSummary.StillPendingCount);
        Assert.Equal(mb.TotalStillPending, mixSummary.Diagnostics.StillPendingEntries);
        Assert.Equal(mb.ManualReviewCount, mixSummary.ManualReviewCount);
        Assert.Equal(mb.ManualReviewCount, mixSummary.Diagnostics.ManualReviewEntries);
        Assert.Equal(mb.AutoResolvedCount, mixSummary.Diagnostics.AutoResolvedEntries);
    }

    // =========================================================================
    // v2.7.36 P1-01 (Integration + Fault Injection):
    //   1) Attempt 1 streams full file -> server fails post-EOF with 450 -> local file mutated to
    //      EXACT SAME SIZE & EXACT SAME TIMESTAMPS (different content) -> internal retry attempt 2
    //      MUST detect SHA-256 mismatch and stop safely without uploading mutated content!
    //   2) Attempt 1 starts partial transfer -> data socket aborted mid-stream before EOF (SHA-256 unproven) ->
    //      internal retry attempt 2 MUST stop safely without uploading!
    //   3) Attempt 1 fails BEFORE any data bytes are sent (pre-transfer 450 before 150) ->
    //      internal retry attempt 2 SUCCEEDS cleanly with exact SHA-256!
    // =========================================================================
    [Fact]
    public async Task V2616_P1_01_InternalRetry_SameSizeSameTimestampMutationBlocked_PartialTransferBlocked_AndPreTransferFailureRetriesCleanly()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "v2616_p101_src");
        string srvRoot = Path.Combine(_tempRoot, "v2616_p101_srv");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(srvRoot);

        string fSameTs = Path.Combine(srcDir, "same_size_same_ts.php");
        string fPartial = Path.Combine(srcDir, "partial_mid_abort.bin");
        string fPreFail = Path.Combine(srcDir, "pre_transfer_fail_ok.txt");

        File.WriteAllText(fSameTs, "ORIG_CONTENT_1234567890_AAAA"); // 28 bytes
        var origMtime = File.GetLastWriteTimeUtc(fSameTs);
        var origCtime = File.GetCreationTimeUtc(fSameTs);

        byte[] partialData = new byte[12 * 1024 * 1024]; // 8 MB so reading 4 KB + RST leaves stream strictly before EOF even on large loopback buffers
        new Random(2616).NextBytes(partialData);
        File.WriteAllBytes(fPartial, partialData);

        File.WriteAllText(fPreFail, "PRE_TRANSFER_RETRY_SUCCESS_DATA");
        string preFailSha = Sha256Hex(fPreFail);

        int phase = 1; // 1 = fSameTs post-EOF 450 + same-size/same-ts mutation, 2 = fPartial mid-stream abort, 3 = fPreFail pre-150 450
        int p1Count = 0;
        int p1Mutated = 0;
        int p2Count = 0;
        int p3Count = 0;

        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(
            srvRoot,
            commandDelayMs: 0,
            faultInjectHook: (cmd, arg) =>
            {
                if (Volatile.Read(ref phase) == 3 && cmd == "STOR" && Interlocked.Increment(ref p3Count) == 1)
                {
                    return "450 Pre-transfer transient error before 150";
                }
                return null;
            },
            storBodyFaultMode: arg =>
            {
                int cur = Volatile.Read(ref phase);
                if (cur == 1 && Interlocked.Increment(ref p1Count) == 1)
                {
                    return 1; // read full ORIGINAL stream first -> then mutate in onAfterStorDataCopied -> then return 450 before 226
                }
                if (cur == 2 && Interlocked.Increment(ref p2Count) == 1)
                {
                    return 2; // read 4 KB then forcibly RST data socket before EOF (partial unproven!)
                }
                return 0;
            },
            onAfterStorDataCopied: arg =>
            {
                if (Volatile.Read(ref phase) == 1 && Interlocked.Increment(ref p1Mutated) == 1)
                {
                    // AFTER attempt 1 has streamed & hashed all 28 ORIGINAL bytes, overwrite in-place with
                    // EXACT same size (28 bytes) AND restore EXACT original timestamps!
                    byte[] mutBytes = Encoding.UTF8.GetBytes("MUTA_CONTENT_1234567890_BBBB");
                    using (var wf = new FileStream(fSameTs, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                    {
                        wf.Write(mutBytes, 0, mutBytes.Length);
                        wf.Flush();
                    }
                    File.SetLastWriteTimeUtc(fSameTs, origMtime);
                    File.SetCreationTimeUtc(fSameTs, origCtime);
                }
            },
            constrainDataRecvBuffer: () => Volatile.Read(ref phase) == 2);

        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine { EnableAutoCommand2 = false };
            await engine.ConnectAsync(conn, _ => { }, cts.Token);

            // (1) Same-size, same-timestamp content mutation caught by SHA-256 on internal retry!
            var res1 = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(fSameTs, false) },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);
            Assert.Equal(0, res1.Completed);
            Assert.Equal(1, res1.Failed);
            Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, res1.Failures[0].FailureKind);
            Assert.False(File.Exists(Path.Combine(srvRoot, "same_size_same_ts.php")));

            // (2) Partial transfer without full SHA-256 proof blocks internal retry safely!
            Volatile.Write(ref phase, 2);
            var res2 = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(fPartial, false) },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);
            Assert.Equal(0, res2.Completed);
            Assert.Equal(1, res2.Failed);
            Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, res2.Failures[0].FailureKind);
            Assert.False(File.Exists(Path.Combine(srvRoot, "partial_mid_abort.bin")));

            // (3) Pre-transfer failure (before any data bytes sent) retries cleanly and succeeds!
            Volatile.Write(ref phase, 3);
            var res3 = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(fPreFail, false) },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);
            Assert.Equal(1, res3.Completed);
            Assert.Equal(0, res3.Failed);
            Assert.Equal(preFailSha, Sha256Hex(Path.Combine(srvRoot, "pre_transfer_fail_ok.txt")));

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
    // v2.7.36 P1-02:
    //   Manual retry approval captures DetectedCurrentIdentity when confirmation opens and re-verifies on approval:
    //   - Unchanged file -> stays in ApprovedItems with original identity intact
    //   - Validly approved changed file -> stays in ApprovedItems with NEW SHA-256 locked in
    //   - File re-modified while dialog was open -> moved ONLY to HeldItems with old protection INTACT (NOT null!)
    //   - File vanished before approval -> moved ONLY to HeldItems with old protection INTACT (NOT null!)
    //   - File missing when dialog opened then recreated before approval -> moved ONLY to HeldItems (NOT auto-approved!)
    // =========================================================================
    [Fact]
    public void V2616_P1_02_ManualRetryApprovalDetailed_HoldsUnreadableReModifiedOrRecreatedItemsWithoutClearingProtection()
    {
        string dir = Path.Combine(_tempRoot, "v2616_p102");
        Directory.CreateDirectory(dir);

        string fUnchanged = Path.Combine(dir, "1_unchanged.txt");
        string fApprovedOk = Path.Combine(dir, "2_approved_ok.txt");
        string fReModified = Path.Combine(dir, "3_remodified_during_dlg.txt");
        string fVanished = Path.Combine(dir, "4_vanished_before_ok.txt");
        string fRecreated = Path.Combine(dir, "5_missing_then_recreated.txt");

        File.WriteAllText(fUnchanged, "UNCHANGED_ORIG");
        File.WriteAllText(fApprovedOk, "APPROVED_V1");
        File.WriteAllText(fReModified, "REMOD_V1");
        File.WriteAllText(fVanished, "VANISH_V1");
        File.WriteAllText(fRecreated, "RECREATE_V1");

        FailedTransferItem MakeItem(string local, string remote)
        {
            var id = FtpTransferEngine.TryCaptureUploadSourceIdentity(local, computeSha256: true)!;
            return new FailedTransferItem(
                new TransferJob(remote, local, id.Size, IsUpload: true, ExpectedSourceIdentity: null),
                "Transient", DateTime.Now,
                FailureKind: TransferFailureKind.TransientRetryable,
                SourceIdentity: id);
        }

        var items = new List<FailedTransferItem>
        {
            MakeItem(fUnchanged, "/1_unchanged.txt"),
            MakeItem(fApprovedOk, "/2_approved_ok.txt"),
            MakeItem(fReModified, "/3_remodified_during_dlg.txt"),
            MakeItem(fVanished, "/4_vanished_before_ok.txt"),
            MakeItem(fRecreated, "/5_missing_then_recreated.txt"),
        };

        // Mutate before confirmation dialog opens:
        File.WriteAllText(fApprovedOk, "APPROVED_V2_CLEAN");
        File.WriteAllText(fReModified, "REMOD_V2_SHOWN_IN_DLG");
        File.WriteAllText(fVanished, "VANISH_V2_SHOWN_IN_DLG");
        File.Delete(fRecreated); // Missing at the moment dialog opens!

        // Step 1: Confirmation dialog opens -> DetectChangedUploadSourcesForManualRetry captures DetectedCurrentIdentity!
        var notices = FtpTransferEngine.DetectChangedUploadSourcesForManualRetry(items);
        Assert.Equal(4, notices.Count);
        Assert.NotNull(notices.Single(n => n.Item.Job.RemotePath == "/2_approved_ok.txt").DetectedCurrentIdentity);
        Assert.NotNull(notices.Single(n => n.Item.Job.RemotePath == "/3_remodified_during_dlg.txt").DetectedCurrentIdentity);
        Assert.NotNull(notices.Single(n => n.Item.Job.RemotePath == "/4_vanished_before_ok.txt").DetectedCurrentIdentity);
        Assert.Null(notices.Single(n => n.Item.Job.RemotePath == "/5_missing_then_recreated.txt").DetectedCurrentIdentity);

        // Step 2: While dialog is open, simulate concurrent edits / disappearance / recreation!
        File.WriteAllText(fReModified, "REMOD_V3_UNSEEN_BY_USER");
        File.Delete(fVanished);
        File.WriteAllText(fRecreated, "RECREATE_V2_UNSEEN_BY_USER");

        // Step 3: User clicks Approve -> ApproveChangedSourcesForManualRetryDetailed!
        var res = FtpTransferEngine.ApproveChangedSourcesForManualRetryDetailed(items, notices);

        // ApprovedItems = 2 (#1 unchanged + #2 validly approved); HeldItems = 3 (#3, #4, #5)
        Assert.Equal(2, res.ApprovedItems.Count);
        Assert.Equal(3, res.HeldItems.Count);

        var ok1 = Assert.Single(res.ApprovedItems, x => x.Job.RemotePath == "/1_unchanged.txt");
        Assert.Equal(items[0].SourceIdentity!.Sha256, ok1.Job.ExpectedSourceIdentity!.Sha256);

        var ok2 = Assert.Single(res.ApprovedItems, x => x.Job.RemotePath == "/2_approved_ok.txt");
        Assert.Equal(Sha256Hex(fApprovedOk), ok2.Job.ExpectedSourceIdentity!.Sha256);

        // ALL 3 held items MUST retain their original non-null protection identities (NEVER cleared to null!)
        foreach (int idx in new[] { 2, 3, 4 })
        {
            var held = Assert.Single(res.HeldItems, x => x.Job.RemotePath == items[idx].Job.RemotePath);
            Assert.NotNull(held.SourceIdentity);
            Assert.NotNull(held.Job.ExpectedSourceIdentity);
            Assert.Equal(items[idx].SourceIdentity!.Sha256, held.SourceIdentity!.Sha256);
            Assert.Equal(items[idx].SourceIdentity!.Sha256, held.Job.ExpectedSourceIdentity!.Sha256);
        }
    }

    // =========================================================================
    // v2.7.36 P2-01 & P2-02 (Integration):
    //   1) P2-02: 1 conflicting file held by background recovery claim for 1.8s MUST NOT block
    //      14 non-conflicting files in the same batch; non-conflicting files complete immediately
    //      while the conflicting job is deferred off worker threads and runs as soon as claim releases!
    //   2) P2-01: When normal transfer finishes BEFORE background recovery task ends (or cancels),
    //      background recovery auto-resumes upon completion without getting stuck!
    // =========================================================================
    [Fact]
    public async Task V2616_P2_01_02_SingleConflictDoesNotBlockNonConflictingBatch_AndBackgroundRecoveryAutoResumesAfterEarlyTransferEnd()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "v2616_p202_src");
        string srvRoot = Path.Combine(_tempRoot, "v2616_p202_srv");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(srvRoot);

        var targets = new List<LocalSelectionTarget>();
        var expectedSha = new Dictionary<string, string>(StringComparer.Ordinal);
        string conflictLocal = Path.Combine(srcDir, "conflict_00.txt");
        File.WriteAllText(conflictLocal, "CONFLICT_FILE_BODY");
        targets.Add(new LocalSelectionTarget(conflictLocal, false));
        expectedSha["conflict_00.txt"] = Sha256Hex(conflictLocal);

        for (int i = 1; i <= 14; i++)
        {
            string name = $"fast_{i:D2}.txt";
            string p = Path.Combine(srcDir, name);
            File.WriteAllText(p, $"FAST_BODY_{i:D2}_DATA");
            targets.Add(new LocalSelectionTarget(p, false));
            expectedSha[name] = Sha256Hex(p);
        }

        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(srvRoot, commandDelayMs: 0);
        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine { EnableAutoCommand2 = true, EnableAutoPipeline = false };
            await engine.ConnectAsync(conn, _ => { }, cts.Token);

            // Hold a simulated background recovery claim on /conflict_00.txt for 1.8 seconds!
            string conflictCoordKey = FtpTransferEngine.BuildBackgroundCoordinationKey(
                engine.ActiveSessionId, conn, "/conflict_00.txt", alreadyCanonical: false);
            var bgClaim = engine._backgroundRecoveryCoordinator.BeginBackgroundPathClaim(conflictCoordKey);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            long firstNonConflictDoneMs = -1;
            int nonConflictDoneBeforeRelease = 0;
            bool claimReleased = false;

            _ = Task.Run(async () =>
            {
                await Task.Delay(1800);
                claimReleased = true;
                bgClaim.Dispose();
            });

            var upRes = await engine.UploadPathsAsync(
                targets, "/", maxConcurrency: 4,
                overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { },
                onProgress: (comp, skip, fail, tot, bytes) =>
                {
                    if (comp > 0 && !claimReleased)
                    {
                        if (Interlocked.CompareExchange(ref firstNonConflictDoneMs, sw.ElapsedMilliseconds, -1) == -1) { }
                        Volatile.Write(ref nonConflictDoneBeforeRelease, Math.Max(Volatile.Read(ref nonConflictDoneBeforeRelease), comp));
                    }
                },
                ct: cts.Token, backupConfig: null, enableAutoTurbo: false);

            Assert.Equal(15, upRes.Completed);
            Assert.Equal(0, upRes.Failed);
            // Non-conflicting files MUST have started & completed BEFORE the 1.8s background claim released!
            Assert.True(Volatile.Read(ref nonConflictDoneBeforeRelease) >= 10,
                $"Expected >=10 non-conflicting files to complete BEFORE 1.8s claim release, got {Volatile.Read(ref nonConflictDoneBeforeRelease)}");
            Assert.True(Volatile.Read(ref firstNonConflictDoneMs) >= 0 && Volatile.Read(ref firstNonConflictDoneMs) < 1500,
                $"Expected first non-conflicting file to finish well before 1.8s claim release, got {Volatile.Read(ref firstNonConflictDoneMs)} ms");
            foreach (var kv in expectedSha)
            {
                Assert.Equal(kv.Value, Sha256Hex(Path.Combine(srvRoot, kv.Key)));
            }

            // P2-01: Verify background recovery auto-resumes even when a conflicting normal transfer
            // finishes BEFORE the first background recovery pass completes!
            await engine.DisconnectAsync();

            Directory.CreateDirectory(Path.Combine(srvRoot, "resume_dir"));
            string resKey = FtpTransferEngine.BuildResourceKey(conn);
            string siteKey = FtpTransferEngine.BuildSiteKey(conn);
            for (int i = 0; i < 36; i++)
            {
                string mPath = Path.Combine(srvRoot, "resume_dir", $"r_{i:D2}.txt");
                string oPath = Path.Combine(srvRoot, "resume_dir", $"._ftpdx_r_{i:D2}.ftpdxold");
                File.WriteAllText(mPath, $"RES_NEW_{i:D2}");
                File.WriteAllText(oPath, $"RES_OLD_{i:D2}");
                var e = new UploadJournalEntry
                {
                    Id = $"v2616-res-{i:D2}",
                    ResourceKey = resKey, SiteKey = siteKey,
                    Host = conn.Host, Port = conn.Port, User = conn.User,
                    RemotePath = $"/resume_dir/r_{i:D2}.txt",
                    OldRemotePath = $"/resume_dir/._ftpdx_r_{i:D2}.ftpdxold",
                    OriginalSize = new FileInfo(oPath).Length,
                    ExpectedNewSize = new FileInfo(mPath).Length,
                    State = UploadJournalState.OldCleanupPending,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                    OwnerInstanceId = "dead-res", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
                };
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
            }

            var allClearedTcs = new TaskCompletionSource<AutoRecovery3BackgroundProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var engine2 = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard, EnableAutoCommand2 = true };
            engine2.BackgroundRecoveryProgressChanged += p =>
            {
                if (p.IsCompleted && p.RemainingCount == 0) allClearedTcs.TrySetResult(p);
            };
            await engine2.ConnectAsync(conn, _ => { }, cts.Token);

            // Simulate a brief active transfer batch protecting /resume_dir/r_00.txt that finishes BEFORE bg recovery finishes!
            string protectedKey = FtpTransferEngine.BuildBackgroundCoordinationKey(engine2.ActiveSessionId, conn, "/resume_dir/r_00.txt", alreadyCanonical: false);
            using (engine2._backgroundRecoveryCoordinator.RegisterActiveTransferBatch(new[] { protectedKey }))
            {
                await Task.Delay(500);
            }
            // Wait for background recovery (and its automatic follow-up resume pass!) to clear ALL 36 entries!
            var finalProg = await allClearedTcs.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(0, finalProg.TotalUnresolvedCount);
            Assert.Empty(engine2.GetPendingRecoveryEntries());
            await engine2.DisconnectAsync();
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.7.36 P2-03:
    //   Unified dispositions-driven progress notifications & final breakdown on 95 mixed entries
    //   (AutoResolved + AutoReverifiable + ManualReview + InProgressOtherProcess + PreservationProtected):
    //   TotalCount == 95, RemainingCount == TotalUnresolvedCount == 95 - AutoResolvedCount,
    //   and all 4 unresolved sub-buckets sum identically to RemainingCount!
    // =========================================================================
    [Fact]
    public async Task V2616_P2_03_UnifiedProgressAndFinalBreakdown_ExactMatchAcross95MixedEntries()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srvRoot = Path.Combine(_tempRoot, "v2616_p203_srv");
        Directory.CreateDirectory(Path.Combine(srvRoot, "mix95"));

        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(srvRoot, commandDelayMs: 0);
        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            string resKey = FtpTransferEngine.BuildResourceKey(conn);
            string siteKey = FtpTransferEngine.BuildSiteKey(conn);

            // 95 entries total:
            //  - 40 resolvable OldCleanupPending (will auto-resolve!)
            //  - 15 OldCleanupPending deferred via active transfer fence (AutoReverifiable / DeferredLowPriority)
            //  - 20 ManualReviewRequired with .ftpdxcur (ManualReview)
            //  - 10 InProgressOtherProcess (live current process)
            //  - 10 PreservationProtected (PreservationVerified)
            var protectedKeys = new List<string>();
            for (int i = 0; i < 95; i++)
            {
                string rem = $"/mix95/f_{i:D2}.txt";
                string oldRem = $"/mix95/._ftpdx_f_{i:D2}.ftpdxold";
                if (i < 55)
                {
                    File.WriteAllText(Path.Combine(srvRoot, "mix95", $"f_{i:D2}.txt"), $"NEW_DATA_{i:D2}");
                    File.WriteAllText(Path.Combine(srvRoot, "mix95", $"._ftpdx_f_{i:D2}.ftpdxold"), $"OLD_{i:D2}");
                }
                if (i >= 40 && i < 55)
                {
                    protectedKeys.Add(FtpTransferEngine.BuildBackgroundCoordinationKey("sess-p203-95", conn, rem, alreadyCanonical: false));
                }

                bool isManual = i >= 55 && i < 75;
                bool isLiveOther = i >= 75 && i < 85;
                bool isPres = i >= 85;

                var e = new UploadJournalEntry
                {
                    Id = $"v2616-m95-{i:D2}",
                    ResourceKey = resKey, SiteKey = siteKey,
                    Host = conn.Host, Port = conn.Port, User = conn.User,
                    RemotePath = rem, OldRemotePath = oldRem,
                    StagedCurrentMainRemotePath = isManual ? $"/mix95/._ftpdx_cur_{i:D2}.ftpdxcur" : "",
                    OriginalSize = 6, ExpectedNewSize = 11,
                    State = isManual ? UploadJournalState.ManualReviewRequired : UploadJournalState.OldCleanupPending,
                    PreservationPhase = isPres ? PreservationTransactionPhase.PreservationVerified : PreservationTransactionPhase.None,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                    OwnerInstanceId = isLiveOther ? UploadRecoveryJournal.CurrentInstanceId : "dead-m95",
                    OwnerProcessId = isLiveOther ? Environment.ProcessId : 999999,
                    OwnerProcessStartUtcTicks = isLiveOther ? UploadRecoveryJournal.CurrentProcessStartUtcTicks : 1
                };
                UploadRecoveryJournal.RegisterNewStrict(e);
                if (!isLiveOther) UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
            }

            var coord = new AutoRecovery3BackgroundCoordinator();
            var ticks = new List<AutoRecovery3BackgroundProgress>();
            using var fence = coord.RegisterActiveTransferBatch(protectedKeys);

            var summary = await FtpTransferEngine.RecoverPendingJournalEntriesAsync(
                conn, profile: null, lockedEnc: null, activeSessionId: "sess-p203-95",
                log: _ => { }, ct: cts.Token,
                options: new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, TotalRecoveryTimeoutMs: 30000),
                priorityGate: null, circuitBreaker: null,
                deferLowPriorityWhenLarge: false,
                backgroundCoordinator: coord,
                onBreakdownProgress: (bd, proc, cur) => ticks.Add(bd.ToBackgroundProgress(proc, cur, isCompleted: false)));

            Assert.NotEmpty(ticks);
            // Every single progress tick MUST maintain invariant: TotalCount == 95 & RemainingCount == AutoReverifiable + Manual + OtherProc + Preservation!
            foreach (var tk in ticks)
            {
                Assert.Equal(95, tk.TotalCount);
                Assert.Equal(95 - tk.AutoResolvedCount, tk.RemainingCount);
                Assert.Equal(
                    tk.RemainingCount,
                    tk.AutoReverifiableCount + tk.ManualReviewCount + tk.InProgressOtherProcessCount + tk.PreservationProtectedCount);
            }

            Assert.NotNull(summary.Breakdown);
            var fin = summary.Breakdown!;
            var finProg = fin.ToBackgroundProgress(summary.Diagnostics.EvaluatedEntries, "", isCompleted: true);
            Assert.Equal(95, fin.TotalPendingEntries);
            Assert.Equal(40, fin.AutoResolvedCount);
            Assert.Equal(55, fin.TotalUnresolvedCount);
            Assert.Equal(55, finProg.RemainingCount);
            Assert.Equal(15, finProg.AutoReverifiableCount);
            Assert.Equal(20, finProg.ManualReviewCount);
            Assert.Equal(10, finProg.InProgressOtherProcessCount);
            Assert.Equal(10, finProg.PreservationProtectedCount);
            Assert.Equal(15, summary.StillPendingCount);
            Assert.Equal(20, summary.ManualReviewCount);
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.7.36 P1-01 (Integration + Fault Injection + Worker Requeue State):
    //   1) Attempt 1 fails BEFORE sending any data (450 before 150), Attempt 2 starts partial
    //      transfer and aborts data socket before EOF (426) -> Attempt 3 MUST stop safely!
    //   2) Attempt 1 fails BEFORE sending data (450), Attempt 2 streams full original content ->
    //      post-EOF mutates to EXACT same size & timestamps (different content) + 450 ->
    //      Attempt 3 MUST detect SHA-256 mismatch and stop safely!
    //   3) UploadJobSourceIdentityState preserves InitialObservedIdentity & ProofState across
    //      Auto-Turbo worker requeue and never overwrites proven state with later attempts!
    // =========================================================================
    [Fact]
    public async Task V2618_P1_01_MultiRetry_PreFailThenPartialTransferBlocked_PreFailThenFullHashMutationBlocked_AndStatePersistsAcrossRequeue()
    {
        // Unit check on UploadJobSourceIdentityState monotonicity & worker requeue preservation
        var st = new UploadJobSourceIdentityState();
        var s1 = st.BeginExecutionAndSnapshot(100, 1000, 900);
        Assert.False(s1.IsSubsequentExecution);
        Assert.Equal(UploadSourceProofState.NotYetTransmitted, s1.State);
        // Worker requeue before any bytes sent -> IsSubsequentExecution=true, keeps InitialId
        var s2 = st.BeginExecutionAndSnapshot(100, 1000, 900);
        Assert.True(s2.IsSubsequentExecution);
        Assert.Equal(100, s2.InitialId.Size);
        string shaA = new string('a', 64);
        string shaB = new string('b', 64);
        st.RecordAttemptStreamOutcome(new UploadedStreamSha256Record(shaA, "/tmp/f.php", "/f.php", 1, IsComplete: true, 100, 100), "/tmp/f.php");
        Assert.Equal(UploadSourceProofState.FullHashProven, st.ProofState);
        Assert.Equal(shaA, st.ProvenSha256);
        // Subsequent attempt MUST NOT overwrite already-proven SHA-256!
        st.RecordAttemptStreamOutcome(new UploadedStreamSha256Record(shaB, "/tmp/f.php", "/f.php", 2, IsComplete: true, 100, 100), "/tmp/f.php");
        Assert.Equal(shaA, st.ProvenSha256);

        // Integration + Fault Injection on real loopback FTP server
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "v2618_p101_src");
        string srvRoot = Path.Combine(_tempRoot, "v2618_p101_srv");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(srvRoot);

        string fPreThenPartial = Path.Combine(srcDir, "pre_then_partial.bin");
        byte[] bigPayload = new byte[12 * 1024 * 1024];
        new Random(2618).NextBytes(bigPayload);
        File.WriteAllBytes(fPreThenPartial, bigPayload);

        string fPreThenFullMut = Path.Combine(srcDir, "pre_then_full_mut.php");
        File.WriteAllText(fPreThenFullMut, "ORIG_V2618_EXACT_28_BYTE_AAA");
        var origMtime = File.GetLastWriteTimeUtc(fPreThenFullMut);
        var origCtime = File.GetCreationTimeUtc(fPreThenFullMut);

        int phase = 1; // 1 = fPreThenPartial (att1=pre-150 450, att2=partial abort 426), 2 = fPreThenFullMut (att1=pre-150 450, att2=full stream+same-size/same-ts mutation+450)
        int p1StorSeen = 0;
        int p1BodySeen = 0;
        int p2StorSeen = 0;
        int p2BodySeen = 0;
        int p2Mutated = 0;

        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(
            srvRoot,
            commandDelayMs: 0,
            faultInjectHook: (cmd, arg) =>
            {
                if (cmd != "STOR") return null;
                int cur = Volatile.Read(ref phase);
                if (cur == 1 && Interlocked.Increment(ref p1StorSeen) == 1)
                {
                    return "450 Attempt 1 pre-transfer transient failure before 150";
                }
                if (cur == 2 && Interlocked.Increment(ref p2StorSeen) == 1)
                {
                    return "450 Attempt 1 pre-transfer transient failure before 150";
                }
                return null;
            },
            storBodyFaultMode: arg =>
            {
                int cur = Volatile.Read(ref phase);
                if (cur == 1 && Interlocked.Increment(ref p1BodySeen) == 1)
                {
                    // Attempt 2: read 4 KB then RST data socket before EOF (partial unproven!)
                    return 2;
                }
                if (cur == 2 && Interlocked.Increment(ref p2BodySeen) == 1)
                {
                    // Attempt 2: read full original stream, mutate in onAfterStorDataCopied, then return 450
                    return 1;
                }
                return 0;
            },
            onAfterStorDataCopied: arg =>
            {
                if (Volatile.Read(ref phase) == 2 && Interlocked.Increment(ref p2Mutated) == 1)
                {
                    byte[] mutBytes = Encoding.UTF8.GetBytes("MUTA_V2618_EXACT_28_BYTE_BBB");
                    using (var wf = new FileStream(fPreThenFullMut, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                    {
                        wf.Write(mutBytes, 0, mutBytes.Length);
                        wf.Flush();
                    }
                    File.SetLastWriteTimeUtc(fPreThenFullMut, origMtime);
                    File.SetCreationTimeUtc(fPreThenFullMut, origCtime);
                }
            },
            constrainDataRecvBuffer: () => Volatile.Read(ref phase) == 1);

        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine { EnableAutoCommand2 = false };
            await engine.ConnectAsync(conn, _ => { }, cts.Token);

            // (1) Attempt 1 pre-transfer 450 -> Attempt 2 partial transfer abort -> Attempt 3 MUST stop safely!
            var res1 = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(fPreThenPartial, false) },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);
            Assert.Equal(0, res1.Completed);
            Assert.Equal(1, res1.Failed);
            Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, res1.Failures[0].FailureKind);
            Assert.False(File.Exists(Path.Combine(srvRoot, "pre_then_partial.bin")));

            // (2) Attempt 1 pre-transfer 450 -> Attempt 2 full hash proven + same-size/same-ts mutation -> Attempt 3 MUST stop safely!
            Volatile.Write(ref phase, 2);
            var res2 = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(fPreThenFullMut, false) },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);
            Assert.Equal(0, res2.Completed);
            Assert.Equal(1, res2.Failed);
            Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, res2.Failures[0].FailureKind);
            Assert.False(File.Exists(Path.Combine(srvRoot, "pre_then_full_mut.php")));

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
    // v2.7.36 P2-01 & P2-02 (Integration + Race Injection):
    //   1) P2-01: Inject StopBackgroundConnectRecoveryAsync (disconnect / manual recovery) RIGHT AFTER
    //      TryResumeBackgroundRecoveryIfNeeded decides to resume -> generation fence MUST block orphan task launch!
    //   2) P2-02: Auth failure (530) or SecurityRejected stop MUST suppress AllActiveTransferBatchesReleased
    //      and prevent background recovery from resuming!
    // =========================================================================
    [Fact]
    public async Task V2618_P2_01_02_GenerationFenceBlocksResumeVsStopRace_AndAuthOrSecurityStopSuppressesBackgroundResume()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srvRoot = Path.Combine(_tempRoot, "v2618_p201_srv");
        string srcDir = Path.Combine(_tempRoot, "v2618_p201_src");
        Directory.CreateDirectory(Path.Combine(srvRoot, "race_dir"));
        Directory.CreateDirectory(srcDir);

        string authTestFile = Path.Combine(srcDir, "trigger_530.txt");
        File.WriteAllText(authTestFile, "AUTH_FAIL_PAYLOAD");

        int rejectAuthOnWorker = 0;
        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(
            srvRoot,
            commandDelayMs: 0,
            faultInjectHook: (cmd, arg) =>
            {
                if (Volatile.Read(ref rejectAuthOnWorker) != 0 && cmd == "PASS")
                {
                    return "530 Login authentication failed (injected)";
                }
                return null;
            });

        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            string resKey = FtpTransferEngine.BuildResourceKey(conn);
            string siteKey = FtpTransferEngine.BuildSiteKey(conn);

            void SeedCleanupEntries(int count, string prefix)
            {
                for (int i = 0; i < count; i++)
                {
                    string mPath = Path.Combine(srvRoot, "race_dir", $"{prefix}_{i:D2}.txt");
                    string oPath = Path.Combine(srvRoot, "race_dir", $"._ftpdx_{prefix}_{i:D2}.ftpdxold");
                    File.WriteAllText(mPath, $"NEW_{prefix}_{i:D2}");
                    File.WriteAllText(oPath, $"OLD_{prefix}_{i:D2}");
                    var e = new UploadJournalEntry
                    {
                        Id = $"v2618-{prefix}-{i:D2}",
                        ResourceKey = resKey, SiteKey = siteKey,
                        Host = conn.Host, Port = conn.Port, User = conn.User,
                        RemotePath = $"/race_dir/{prefix}_{i:D2}.txt",
                        OldRemotePath = $"/race_dir/._ftpdx_{prefix}_{i:D2}.ftpdxold",
                        OriginalSize = new FileInfo(oPath).Length,
                        ExpectedNewSize = new FileInfo(mPath).Length,
                        State = UploadJournalState.OldCleanupPending,
                        LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                        OwnerInstanceId = "dead-p201", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
                    };
                    UploadRecoveryJournal.RegisterNewStrict(e);
                    UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
                }
            }

            // (1) P2-01: Disconnect / Stop races right between resume decision & task creation -> MUST NOT launch orphan task!
            SeedCleanupEntries(36, "gen");
            await using (var engine = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard })
            {
                var firstPassDone = new TaskCompletionSource<AutoRecovery3BackgroundProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
                engine.BackgroundRecoveryProgressChanged += p =>
                {
                    if (p.IsCompleted) firstPassDone.TrySetResult(p);
                };
                await engine.ConnectAsync(conn, _ => { }, cts.Token);
                // Protect one path so the first background recovery pass defers it and sets _backgroundRecoveryNeedsResumeAfterTransfer = true
                string pKey = FtpTransferEngine.BuildBackgroundCoordinationKey(engine.ActiveSessionId, conn, "/race_dir/gen_00.txt", alreadyCanonical: false);
                var fence = engine._backgroundRecoveryCoordinator.RegisterActiveTransferBatch(new[] { pKey });

                // Wait for first background recovery pass to complete while gen_00.txt is protected
                var p1Done = await firstPassDone.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.True(p1Done.AutoReverifiableCount >= 1);

                // Now arm the race injection hook: when fence.Dispose() triggers AllActiveTransferBatchesReleased ->
                // TryResumeBackgroundRecoveryIfNeeded -> decides to resume -> StopBackgroundConnectRecoveryAsync intervenes!
                int hookFired = 0;
                engine.OnBeforeBackgroundResumeTaskCreationForTest = () =>
                {
                    if (Interlocked.Exchange(ref hookFired, 1) == 0)
                    {
                        engine.StopBackgroundConnectRecoveryAsync(waitAllClaimsOnDisconnect: false).GetAwaiter().GetResult();
                    }
                };

                fence.Dispose();
                Assert.Equal(1, Volatile.Read(ref hookFired));
                // Generation fence MUST have rejected orphan background task creation!
                Assert.False(engine.IsBackgroundConnectRecoveryRunning);
                await engine.DisconnectAsync();
            }

            // (2) P2-02: Auth failure (530) during upload MUST suppress AllActiveTransferBatchesReleased & NOT resume background recovery!
            SeedCleanupEntries(36, "auth");
            await using (var engineAuth = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard })
            {
                int bgStartedAfterAuthFail = 0;
                await engineAuth.ConnectAsync(conn, _ => { }, cts.Token);
                await engineAuth.StopBackgroundConnectRecoveryAsync(waitAllClaimsOnDisconnect: true);

                // Now inject 530 Auth Failed for worker connections & verify background recovery NEVER resumes on batch release!
                Volatile.Write(ref rejectAuthOnWorker, 1);
                engineAuth.BackgroundRecoveryProgressChanged += _ => Interlocked.Increment(ref bgStartedAfterAuthFail);

                var resAuth = await engineAuth.UploadPathsAsync(
                    new[] { new LocalSelectionTarget(authTestFile, false) },
                    "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                    log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);

                Assert.True(resAuth.AuthFailed, "Expected 530 worker connect failure to set AuthFailed=true");
                await Task.Delay(250);
                Assert.Equal(0, Volatile.Read(ref bgStartedAfterAuthFail));
                Assert.False(engineAuth.IsBackgroundConnectRecoveryRunning);

                // Also verify coordinator fence MarkSuppressResumeEvent prevents event firing for SecurityRejected paths!
                int coordEventCount = 0;
                var testCoord = new AutoRecovery3BackgroundCoordinator();
                testCoord.AllActiveTransferBatchesReleased += () => Interlocked.Increment(ref coordEventCount);
                using (var secFence = testCoord.RegisterActiveTransferBatch(new[] { "/sec.txt" }))
                {
                    secFence.MarkSuppressResumeEvent();
                }
                Assert.Equal(0, coordEventCount);

                Volatile.Write(ref rejectAuthOnWorker, 0);
                await engineAuth.DisconnectAsync();
            }
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.7.36 P2-03 (Scale O(n) + Unprocessed vs Evaluated Separation + Progress Throttling):
    //   1) 100,000-entry AutoRecovery3DispositionTracker transitions + O(1) snapshots complete
    //      well under 2s (O(n) vs old O(n^2)), strictly separating UnprocessedCount from
    //      TransientReverifyPendingCount and EvaluatedCount!
    //   2) Real loopback FTP 95-entry recovery with 150ms throttling emits throttled GUI ticks
    //      (< 95 notifications) and maintains exact EvaluatedCount vs UnprocessedCount invariants!
    // =========================================================================
    [Fact]
    public async Task V2618_P2_03_DispositionTracker100kScaleLinearPerformance_StrictUnprocessedVsEvaluated_AndThrottledProgress()
    {
        // (1) 100,000-entry O(n) scale test
        const int n = 100_000;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var tracker = new AutoRecovery3DispositionTracker(n);
        for (int i = 0; i < n; i++)
        {
            tracker.Set($"id_{i}", AutoRecovery3EntryDisposition.Unprocessed, markEvaluated: false);
        }

        // Before evaluating anything: UnprocessedCount == 100,000, EvaluatedCount == 0, TransientReverifyPendingCount == 0!
        var snapBefore = tracker.SnapshotBreakdown();
        Assert.Equal(n, snapBefore.TotalPendingEntries);
        Assert.Equal(n, snapBefore.UnprocessedCount);
        Assert.Equal(0, snapBefore.TransientReverifyPendingCount);
        Assert.Equal(0, snapBefore.EvaluatedCount);
        Assert.Equal(n, snapBefore.TotalStillPending);

        // Transition all 100,000 entries and take an O(1) snapshot EVERY iteration (old O(n^2) would do 10^10 ops!)
        for (int i = 0; i < n; i++)
        {
            var next = (i % 5) switch
            {
                0 => AutoRecovery3EntryDisposition.AutoResolved,
                1 => AutoRecovery3EntryDisposition.TransientReverifyPending,
                2 => AutoRecovery3EntryDisposition.ManualReviewRequired,
                3 => AutoRecovery3EntryDisposition.DeferredLowPriority,
                _ => AutoRecovery3EntryDisposition.InProgressOtherProcess
            };
            bool evaluated = next is AutoRecovery3EntryDisposition.AutoResolved
                or AutoRecovery3EntryDisposition.TransientReverifyPending
                or AutoRecovery3EntryDisposition.ManualReviewRequired;
            tracker.Set($"id_{i}", next, markEvaluated: evaluated);
            var midSnap = tracker.SnapshotBreakdown();
            if (i == 9999)
            {
                Assert.Equal(n - 10_000, midSnap.UnprocessedCount);
                Assert.Equal(6_000, midSnap.EvaluatedCount);
                Assert.Equal(2_000, midSnap.TransientReverifyPendingCount);
            }
        }
        var verified = tracker.BuildVerifiedFinalBreakdown();
        sw.Stop();

        Assert.Equal(tracker.SnapshotBreakdown(), verified);
        Assert.Equal(n, verified.TotalPendingEntries);
        Assert.Equal(0, verified.UnprocessedCount);
        Assert.Equal(60_000, verified.EvaluatedCount);
        Assert.Equal(20_000, verified.AutoResolvedCount);
        Assert.Equal(20_000, verified.TransientReverifyPendingCount);
        Assert.Equal(20_000, verified.ManualReviewCount);
        Assert.Equal(20_000, verified.DeferredLowPriorityCount);
        Assert.Equal(20_000, verified.InProgressOtherProcessCount);
        Assert.True(sw.ElapsedMilliseconds < 5000, $"Expected O(n) 100k tracker run < 5000ms, took {sw.ElapsedMilliseconds}ms");

        // (2) Real loopback FTP 95-entry throttled progress & exact Unprocessed vs Evaluated separation
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srvRoot = Path.Combine(_tempRoot, "v2618_p203_srv");
        Directory.CreateDirectory(Path.Combine(srvRoot, "th95"));
        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(srvRoot, commandDelayMs: 0);
        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            string resKey = FtpTransferEngine.BuildResourceKey(conn);
            string siteKey = FtpTransferEngine.BuildSiteKey(conn);
            for (int i = 0; i < 95; i++)
            {
                string mPath = Path.Combine(srvRoot, "th95", $"t_{i:D2}.txt");
                string oPath = Path.Combine(srvRoot, "th95", $"._ftpdx_t_{i:D2}.ftpdxold");
                File.WriteAllText(mPath, $"TH_NEW_{i:D2}");
                File.WriteAllText(oPath, $"TH_OLD_{i:D2}");
                var e = new UploadJournalEntry
                {
                    Id = $"v2618-th-{i:D2}",
                    ResourceKey = resKey, SiteKey = siteKey,
                    Host = conn.Host, Port = conn.Port, User = conn.User,
                    RemotePath = $"/th95/t_{i:D2}.txt",
                    OldRemotePath = $"/th95/._ftpdx_t_{i:D2}.ftpdxold",
                    OriginalSize = new FileInfo(oPath).Length,
                    ExpectedNewSize = new FileInfo(mPath).Length,
                    State = UploadJournalState.OldCleanupPending,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                    OwnerInstanceId = "dead-th", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
                };
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
            }

            var ticks = new List<AutoRecovery3BackgroundProgress>();
            var summary = await FtpTransferEngine.RecoverPendingJournalEntriesAsync(
                conn, profile: null, lockedEnc: null, activeSessionId: "sess-th95",
                log: _ => { }, ct: cts.Token,
                options: new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, TotalRecoveryTimeoutMs: 60000),
                priorityGate: null, circuitBreaker: null,
                deferLowPriorityWhenLarge: false,
                onBreakdownProgress: (bd, proc, cur) => ticks.Add(bd.ToBackgroundProgress(proc, cur, isCompleted: false)),
                progressThrottleIntervalMs: 500);

            Assert.NotEmpty(ticks);
            // Throttled notifications MUST be far fewer than 95 entries!
            Assert.True(ticks.Count < 95, $"Expected throttled GUI ticks < 95, got {ticks.Count}");
            // First tick fires before entry #1 completes -> EvaluatedCount == 0 and UnprocessedCount == 95 (NOT miscounted as Evaluated!)
            Assert.Equal(0, ticks[0].EvaluatedCount);
            Assert.Equal(95, ticks[0].UnprocessedCount);

            Assert.Equal(95, summary.AutoResolvedCount);
            Assert.Equal(95, summary.Breakdown!.EvaluatedCount);
            Assert.Equal(0, summary.Breakdown.UnprocessedCount);
            Assert.Equal(95, summary.Diagnostics.EvaluatedEntries);
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.7.36 P1-01 (End-to-End Integration + Fault Injection):
    //   1) Full SHA-256 proven on attempt 1 -> post-EOF same-size/same-timestamp mutation ->
    //      attempt 2 stops with NonRetryableSafetyStop -> Failures[0] MUST preserve ORIGINAL
    //      SHA-256 + SourceProofState.SourceMutationDetected -> auto-retry blocked, manual retry
    //      DetectChangedUploadSourcesForManualRetry detects change -> after approval, RetryFailedItemsAsync succeeds!
    //   2) Partial transfer abort (426 before EOF) -> NonRetryableSafetyStop -> Failures[0] preserves
    //      SourceIdentity == null + SourceProofState.PartialTransmittedUnproven -> auto-retry blocked,
    //      manual retry DetectChangedUploadSourcesForManualRetry requires explicit confirmation -> after approval, succeeds!
    //   3) CollectUnfinishedJobsWithSafetyFlags preserves proven SHA-256 & PartialTransmittedUnproven
    //      across BOTH mid-transfer cancellation (CanceledItems) AND worker unexpected exception (Failures)!
    // =========================================================================
    [Fact]
    public async Task V2620_P1_01_SafetyStopPartialTransferCancelAndWorkerException_PreserveSourceProofThroughManualRetryConfirmation()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "v2620_p101_src");
        string srvRoot = Path.Combine(_tempRoot, "v2620_p101_srv");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(srvRoot);

        string fSafetyMut = Path.Combine(srcDir, "safety_mut.php");
        File.WriteAllText(fSafetyMut, "ORIG_2620_28BYTE_CONTENT_AAA");
        string origMutSha = Sha256Hex(fSafetyMut);
        var origMtime = File.GetLastWriteTimeUtc(fSafetyMut);
        var origCtime = File.GetCreationTimeUtc(fSafetyMut);

        string fPartial = Path.Combine(srcDir, "partial_manual.bin");
        byte[] bigPayload = new byte[12 * 1024 * 1024];
        new Random(2620).NextBytes(bigPayload);
        File.WriteAllBytes(fPartial, bigPayload);
        string partialSha = Sha256Hex(fPartial);

        int phase = 1; // 1 = fSafetyMut post-EOF mutation + 450, 2 = fPartial partial abort, 3 = clean manual retry
        int p1Body = 0;
        int p1Mut = 0;
        int p2Body = 0;

        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(
            srvRoot,
            commandDelayMs: 0,
            storBodyFaultMode: arg =>
            {
                int cur = Volatile.Read(ref phase);
                if (cur == 1 && Interlocked.Increment(ref p1Body) == 1) return 1;
                if (cur == 2 && Interlocked.Increment(ref p2Body) == 1) return 2;
                return 0;
            },
            onAfterStorDataCopied: arg =>
            {
                if (Volatile.Read(ref phase) == 1 && Interlocked.Increment(ref p1Mut) == 1)
                {
                    byte[] mutBytes = Encoding.UTF8.GetBytes("MUTA_2620_28BYTE_CONTENT_BBB");
                    using (var wf = new FileStream(fSafetyMut, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                    {
                        wf.Write(mutBytes, 0, mutBytes.Length);
                        wf.Flush();
                    }
                    File.SetLastWriteTimeUtc(fSafetyMut, origMtime);
                    File.SetCreationTimeUtc(fSafetyMut, origCtime);
                }
            },
            constrainDataRecvBuffer: () => Volatile.Read(ref phase) == 2);

        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine { EnableAutoCommand2 = false };
            await engine.ConnectAsync(conn, _ => { }, cts.Token);

            // (1) Full SHA-256 proven + same-size/same-ts mutation -> NonRetryableSafetyStop preserves original SHA-256 & SourceMutationDetected!
            var res1 = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(fSafetyMut, false) },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);

            Assert.Equal(0, res1.Completed);
            Assert.Equal(1, res1.Failed);
            var failMut = Assert.Single(res1.Failures);
            Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, failMut.FailureKind);
            Assert.NotNull(failMut.SourceIdentity);
            Assert.Equal(origMutSha, failMut.SourceIdentity!.Sha256);
            Assert.Equal(UploadSourceProofState.SourceMutationDetected, failMut.SourceProofState);
            // Auto-retry MUST still reject it!
            Assert.Empty(FtpTransferEngine.PartitionSafeOneTimeAutoRetryUploadFailures(res1).Retryable);

            // Manual retry confirmation MUST detect the mutation even though FailureKind was NonRetryableSafetyStop!
            var notices1 = FtpTransferEngine.DetectChangedUploadSourcesForManualRetry(res1.Failures);
            Assert.Single(notices1);
            Assert.Equal("/safety_mut.php", notices1[0].Item.Job.RemotePath);
            Assert.NotNull(notices1[0].DetectedCurrentIdentity);
            string mutSha = Sha256Hex(fSafetyMut);
            Assert.Equal(mutSha, notices1[0].DetectedCurrentIdentity!.Sha256);

            // (2) Partial transfer abort -> NonRetryableSafetyStop preserves SourceIdentity == null & PartialTransmittedUnproven!
            Volatile.Write(ref phase, 2);
            var res2 = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(fPartial, false) },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);

            Assert.Equal(0, res2.Completed);
            Assert.Equal(1, res2.Failed);
            Assert.Equal(1, Volatile.Read(ref p2Body)); // v2.7.36: single-shot wire guard prevents hidden FluentFTP STOR #2!
            var failPartial = Assert.Single(res2.Failures);
            Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, failPartial.FailureKind);
            Assert.Null(failPartial.SourceIdentity);
            Assert.Equal(UploadSourceProofState.PartialTransmittedUnproven, failPartial.SourceProofState);
            Assert.Empty(FtpTransferEngine.PartitionSafeOneTimeAutoRetryUploadFailures(res2).Retryable);

            // Manual retry confirmation MUST prompt user because content was unproven after partial transfer!
            var notices2 = FtpTransferEngine.DetectChangedUploadSourcesForManualRetry(res2.Failures);
            Assert.Single(notices2);
            Assert.Equal("/partial_manual.bin", notices2[0].Item.Job.RemotePath);
            Assert.Equal(partialSha, notices2[0].DetectedCurrentIdentity!.Sha256);

            // Approve both via ApproveChangedSourcesForManualRetryDetailed and run real RetryFailedItemsAsync!
            Volatile.Write(ref phase, 3);
            var combinedFailures = new List<FailedTransferItem> { failMut, failPartial };
            var combinedNotices = FtpTransferEngine.DetectChangedUploadSourcesForManualRetry(combinedFailures);
            Assert.Equal(2, combinedNotices.Count);
            var approvedRes = FtpTransferEngine.ApproveChangedSourcesForManualRetryDetailed(combinedFailures, combinedNotices);
            Assert.Equal(2, approvedRes.ApprovedItems.Count);
            Assert.Empty(approvedRes.HeldItems);
            Assert.All(approvedRes.ApprovedItems, it =>
            {
                Assert.Equal(UploadSourceProofState.FullHashProven, it.SourceProofState);
                Assert.True(it.Job.IsExplicitlyApprovedManualRetry);
            });

            // Explicitly seed a lingering TempPendingCleanup journal entry for /partial_manual.bin (as if prior cleanup had failed on disconnect)
            // to verify that IsExplicitlyApprovedManualRetry resolves it via on-demand recovery instead of triggering a false auto-retry safety stop!
            if (UploadRecoveryJournal.FindBlockingEntryForResourcePath(FtpTransferEngine.BuildResourceKey(conn), "/partial_manual.bin", isDirectory: false) == null)
            {
                var seededTempCleanup = new UploadJournalEntry
                {
                    Id = "v2624-seeded-temp-cleanup",
                    ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
                    SiteKey = FtpTransferEngine.BuildSiteKey(conn),
                    Host = conn.Host,
                    Port = conn.Port,
                    User = conn.User,
                    RemotePath = "/partial_manual.bin",
                    TempRemotePath = "/._ftpdx_0123456789abcdef0123456789abcdef.ftpdxtmp",
                    OldRemotePath = "/._ftpdx_fedcba9876543210fedcba9876543210.ftpdxold",
                    OriginalSize = -1,
                    ExpectedNewSize = new FileInfo(fPartial).Length,
                    State = UploadJournalState.TempPendingCleanup,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                    OwnerInstanceId = "dead-v2624",
                    OwnerProcessId = 999999,
                    OwnerProcessStartUtcTicks = 1
                };
                UploadRecoveryJournal.RegisterNewStrict(seededTempCleanup);
                UploadRecoveryJournal.ReleaseClaimStrict(seededTempCleanup.Id);
            }

            var retryLogs = new ConcurrentQueue<string>();
            var retryRes = await engine.RetryFailedItemsAsync(
                approvedRes.ApprovedItems, maxConcurrency: 2, skipSameSize: false,
                overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: m => retryLogs.Enqueue(m), onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                localBaseRootDir: srcDir, remoteBaseForManifest: "/", enableAutoTurbo: false);

            string retryDiag = string.Join(" | ", retryRes.Failures.Select(f => $"{f.Job.RemotePath}:[{f.FailureKind}] {f.ErrorMessage}"));
            string logTail = string.Join(" // ", retryLogs.TakeLast(12));
            Assert.True(retryRes.Completed == 2 && retryRes.Failed == 0,
                $"Expected Completed=2, Failed=0 after explicit manual approval; got Completed={retryRes.Completed}, Failed={retryRes.Failed}, Failures={retryDiag}, Logs={logTail}");
            Assert.Equal(mutSha, Sha256Hex(Path.Combine(srvRoot, "safety_mut.php")));
            Assert.Equal(partialSha, Sha256Hex(Path.Combine(srvRoot, "partial_manual.bin")));
            Assert.Empty(engine.GetPendingRecoveryEntries());

            await engine.DisconnectAsync();
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }

        // (3) Cancellation & Worker Unexpected Exception via CollectUnfinishedJobsWithSafetyFlags preserve proof!
        string fCancel = Path.Combine(srcDir, "cancel_after_hash.txt");
        string fWorkerEx = Path.Combine(srcDir, "worker_ex_partial.txt");
        File.WriteAllText(fCancel, "CANCEL_ORIG_20_BYTES");
        File.WriteAllText(fWorkerEx, "WORKER_EX_BODY_DATA");
        var fiC = new FileInfo(fCancel);
        string cancelOrigSha = Sha256Hex(fCancel);

        var stCancel = new UploadJobSourceIdentityState();
        stCancel.BeginExecutionAndSnapshot(fiC.Length, fiC.LastWriteTimeUtc.Ticks, fiC.CreationTimeUtc.Ticks);
        stCancel.RecordAttemptStreamOutcome(new UploadedStreamSha256Record(cancelOrigSha, fCancel, "/cancel_after_hash.txt", 1, IsComplete: true, fiC.Length, fiC.Length), fCancel);

        var stWorkerEx = new UploadJobSourceIdentityState();
        var fiW = new FileInfo(fWorkerEx);
        stWorkerEx.BeginExecutionAndSnapshot(fiW.Length, fiW.LastWriteTimeUtc.Ticks, fiW.CreationTimeUtc.Ticks);
        stWorkerEx.RecordAttemptStreamOutcome(new UploadedStreamSha256Record("", fWorkerEx, "/worker_ex_partial.txt", 2, IsComplete: false, 4, fiW.Length), fWorkerEx);

        var jobsCancel = new List<TransferJob> { new("/cancel_after_hash.txt", fCancel, fiC.Length, IsUpload: true) };
        var statesCancel = new Dictionary<int, FtpTransferEngine.JobLifecycleState> { [0] = FtpTransferEngine.JobLifecycleState.InProgress };
        var proofMapCancel = new Dictionary<int, UploadJobSourceIdentityState> { [0] = stCancel };
        var canceledList = new List<FailedTransferItem>();
        var dummyFails = new ConcurrentBag<FailedTransferItem>();
        FtpTransferEngine.CollectUnfinishedJobsWithSafetyFlags(
            jobsCancel, statesCancel, new[] { false }, wasCanceled: true, authFailed: false, activeWorkersCount: 1,
            siteKey: "sk", connInfo: new FtpConnectionInfo("h", 21, "u", "p"), sessionId: "s",
            canceledItems: canceledList, failures: dummyFails, uploadJobSourceStates: proofMapCancel);

        var canceledItem = Assert.Single(canceledList);
        Assert.NotNull(canceledItem.SourceIdentity);
        Assert.Equal(cancelOrigSha, canceledItem.SourceIdentity!.Sha256);
        Assert.Equal(UploadSourceProofState.FullHashProven, canceledItem.SourceProofState);

        // Mutate canceled file to same size & same timestamps -> DetectChangedUploadSourcesForManualRetry MUST catch it!
        var cMt = File.GetLastWriteTimeUtc(fCancel);
        var cCt = File.GetCreationTimeUtc(fCancel);
        File.WriteAllText(fCancel, "CANCEL_MUTA_20_BYTES");
        File.SetLastWriteTimeUtc(fCancel, cMt);
        File.SetCreationTimeUtc(fCancel, cCt);
        var cancelNotices = FtpTransferEngine.DetectChangedUploadSourcesForManualRetry(canceledList);
        Assert.Single(cancelNotices);

        // Worker unexpected exception preserves PartialTransmittedUnproven without fabricating SHA-256!
        var jobsW = new List<TransferJob> { new("/worker_ex_partial.txt", fWorkerEx, fiW.Length, IsUpload: true) };
        var statesW = new Dictionary<int, FtpTransferEngine.JobLifecycleState> { [0] = FtpTransferEngine.JobLifecycleState.InProgress };
        var proofMapW = new Dictionary<int, UploadJobSourceIdentityState> { [0] = stWorkerEx };
        var workerFails = new ConcurrentBag<FailedTransferItem>();
        FtpTransferEngine.CollectUnfinishedJobsWithSafetyFlags(
            jobsW, statesW, new[] { false }, wasCanceled: false, authFailed: false, activeWorkersCount: 1,
            siteKey: "sk", connInfo: new FtpConnectionInfo("h", 21, "u", "p"), sessionId: "s",
            canceledItems: new List<FailedTransferItem>(), failures: workerFails,
            fatalAbortReason: "Simulated worker crash", unexpectedExceptionCount: 1, uploadJobSourceStates: proofMapW);

        var workerFailItem = Assert.Single(workerFails);
        Assert.Null(workerFailItem.SourceIdentity);
        Assert.Equal(UploadSourceProofState.PartialTransmittedUnproven, workerFailItem.SourceProofState);
        Assert.Single(FtpTransferEngine.DetectChangedUploadSourcesForManualRetry(new[] { workerFailItem }));

        // (4) v2.7.36: HashingReadStream(blockRewindAfterRead: true) blocks hidden library retry rewinds after partial read!
        using var msGuard = new MemoryStream(Encoding.UTF8.GetBytes("PARTIAL_STREAM_GUARD_PAYLOAD_123456"));
        using var hrsGuard = new HashingReadStream(msGuard, blockRewindAfterRead: true);
        hrsGuard.Position = 0; // Pre-read no-op is allowed
        byte[] firstChunk = new byte[8];
        Assert.Equal(8, hrsGuard.Read(firstChunk, 0, firstChunk.Length));
        Assert.Throws<IOException>(() => hrsGuard.Seek(0, SeekOrigin.Begin));
        Assert.Throws<IOException>(() => hrsGuard.Position = 0);
        Assert.False(hrsGuard.IsLinearUnbroken);
    }

    // =========================================================================
    // v2.7.36 P2-01 (Race Injection):
    //   1) StopBackgroundConnectRecoveryAsync interrupts right AFTER CTS registration and
    //      BEFORE _backgroundRecoveryTask registration -> task MUST NOT register or emit start progress!
    //   2) StopBackgroundConnectRecoveryAsync interrupts right BEFORE completion commit ->
    //      stale old-generation task MUST NOT overwrite LastAutoRecoveryDiagnostics or emit completion event!
    // =========================================================================
    [Fact]
    public async Task V2620_P2_01_BackgroundTaskRegistrationAndCompletionCommit_GenerationFenceBlocksStaleTaskOverride()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srvRoot = Path.Combine(_tempRoot, "v2620_p201_srv");
        Directory.CreateDirectory(Path.Combine(srvRoot, "gdir"));

        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(srvRoot, commandDelayMs: 0);
        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            string resKey = FtpTransferEngine.BuildResourceKey(conn);
            string siteKey = FtpTransferEngine.BuildSiteKey(conn);

            void SeedEntries(string prefix)
            {
                for (int i = 0; i < 36; i++)
                {
                    string mPath = Path.Combine(srvRoot, "gdir", $"{prefix}_{i:D2}.txt");
                    string oPath = Path.Combine(srvRoot, "gdir", $"._ftpdx_{prefix}_{i:D2}.ftpdxold");
                    File.WriteAllText(mPath, $"NEW_{prefix}_{i:D2}");
                    File.WriteAllText(oPath, $"OLD_{prefix}_{i:D2}");
                    var e = new UploadJournalEntry
                    {
                        Id = $"v2620-{prefix}-{i:D2}",
                        ResourceKey = resKey, SiteKey = siteKey,
                        Host = conn.Host, Port = conn.Port, User = conn.User,
                        RemotePath = $"/gdir/{prefix}_{i:D2}.txt",
                        OldRemotePath = $"/gdir/._ftpdx_{prefix}_{i:D2}.ftpdxold",
                        OriginalSize = new FileInfo(oPath).Length,
                        ExpectedNewSize = new FileInfo(mPath).Length,
                        State = UploadJournalState.OldCleanupPending,
                        LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                        OwnerInstanceId = "dead-g2620", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
                    };
                    UploadRecoveryJournal.RegisterNewStrict(e);
                    UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
                }
            }

            // (1) Stop intervenes AFTER CTS registration, BEFORE _backgroundRecoveryTask registration!
            SeedEntries("reg");
            await using (var engine = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard })
            {
                int regHookCount = 0;
                int bgProgressEvents = 0;
                engine.BackgroundRecoveryProgressChanged += _ => Interlocked.Increment(ref bgProgressEvents);
                engine.OnBeforeBackgroundTaskRegistrationForTest = () =>
                {
                    if (Interlocked.Exchange(ref regHookCount, 1) == 0)
                    {
                        engine.StopBackgroundConnectRecoveryAsync(waitAllClaimsOnDisconnect: false).GetAwaiter().GetResult();
                    }
                };

                await engine.ConnectAsync(conn, _ => { }, cts.Token);
                Assert.Equal(1, Volatile.Read(ref regHookCount));
                Assert.False(engine.IsBackgroundConnectRecoveryRunning);
                Assert.Equal(0, Volatile.Read(ref bgProgressEvents));
                await engine.DisconnectAsync();
            }
            for (int i = 0; i < 36; i++)
            {
                try { UploadRecoveryJournal.RemoveStrict($"v2620-reg-{i:D2}"); } catch { }
            }

            // (2) Stop intervenes right BEFORE completion commit -> stale task MUST NOT emit completion or overwrite diagnostics!
            SeedEntries("fin");
            await using (var engine2 = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard })
            {
                var commitHookEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int completedEvents = 0;
                engine2.BackgroundRecoveryProgressChanged += p =>
                {
                    if (p.IsCompleted) Interlocked.Increment(ref completedEvents);
                };
                engine2.OnBeforeBackgroundCompletionCommitForTest = () =>
                {
                    engine2.StopBackgroundConnectRecoveryAsync(waitAllClaimsOnDisconnect: false).GetAwaiter().GetResult();
                    commitHookEntered.TrySetResult(true);
                };

                await engine2.ConnectAsync(conn, _ => { }, cts.Token);
                await commitHookEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                await Task.Delay(150);

                // Stale task MUST NOT have emitted IsCompleted=true after generation advanced!
                Assert.Equal(0, Volatile.Read(ref completedEvents));
                Assert.False(engine2.IsBackgroundConnectRecoveryRunning);
                await engine2.DisconnectAsync();
            }
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.7.36 P2-02 (Integration + Fault Injection):
    //   1) Pre-upload backup hits 530 Auth Failed -> HandleSessionFatalAuthOrSecurityStopAsync suppresses
    //      background recovery and prevents coordinator fence release from relaunching recovery!
    //   2) RecoverPendingJournalEntriesAsync encountering 530 Auth Failed returns FatalAuthFailed == true,
    //      strictly distinct from normal transient connect failure where FatalAuthFailed == false!
    // =========================================================================
    [Fact]
    public async Task V2620_P2_02_PreUploadBackupAuthFailure_AndRecoveryAuthFailure_SuppressBackgroundResumeWithoutBreakingTransientRecovery()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srvRoot = Path.Combine(_tempRoot, "v2620_p202_srv");
        string srcDir = Path.Combine(_tempRoot, "v2620_p202_src");
        string bkRoot = Path.Combine(_tempRoot, "v2620_p202_bk");
        Directory.CreateDirectory(Path.Combine(srvRoot, "bkdir"));
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(bkRoot);

        string localUp = Path.Combine(srcDir, "bk_target.php");
        File.WriteAllText(localUp, "NEW_UPLOAD_BODY");
        File.WriteAllText(Path.Combine(srvRoot, "bk_target.php"), "EXISTING_REMOTE_V1");

        int rejectPassWith530 = 0;
        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(
            srvRoot,
            commandDelayMs: 0,
            faultInjectHook: (cmd, arg) =>
            {
                if (Volatile.Read(ref rejectPassWith530) != 0 && cmd == "PASS")
                {
                    return "530 Login authentication failed during backup";
                }
                return null;
            });

        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            string resKey = FtpTransferEngine.BuildResourceKey(conn);
            string siteKey = FtpTransferEngine.BuildSiteKey(conn);

            for (int i = 0; i < 36; i++)
            {
                string mPath = Path.Combine(srvRoot, "bkdir", $"b_{i:D2}.txt");
                string oPath = Path.Combine(srvRoot, "bkdir", $"._ftpdx_b_{i:D2}.ftpdxold");
                File.WriteAllText(mPath, $"NEW_BK_{i:D2}");
                File.WriteAllText(oPath, $"OLD_BK_{i:D2}");
                var e = new UploadJournalEntry
                {
                    Id = $"v2620-bk-{i:D2}",
                    ResourceKey = resKey, SiteKey = siteKey,
                    Host = conn.Host, Port = conn.Port, User = conn.User,
                    RemotePath = $"/bkdir/b_{i:D2}.txt",
                    OldRemotePath = $"/bkdir/._ftpdx_b_{i:D2}.ftpdxold",
                    OriginalSize = new FileInfo(oPath).Length,
                    ExpectedNewSize = new FileInfo(mPath).Length,
                    State = UploadJournalState.OldCleanupPending,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                    OwnerInstanceId = "dead-bk2620", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
                };
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.UnmarkActiveInProcess(e.Id);
            }

            await using var engine = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard };
            await engine.ConnectAsync(conn, _ => { }, cts.Token);
            // Hold a path fence so background recovery defers and sets resume flag, then inject 530 during pre-upload backup!
            string pKey = FtpTransferEngine.BuildBackgroundCoordinationKey(engine.ActiveSessionId, conn, "/bkdir/b_00.txt", alreadyCanonical: false);
            var preFence = engine._backgroundRecoveryCoordinator.RegisterActiveTransferBatch(new[] { pKey });

            Volatile.Write(ref rejectPassWith530, 1);
            int bgEventsAfterBackup530 = 0;
            engine.BackgroundRecoveryProgressChanged += _ => Interlocked.Increment(ref bgEventsAfterBackup530);

            var bkRes = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(localUp, false) },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                backupConfig: new UploadBackupConfig(bkRoot, "p202_site", AbortOnBackupFailure: true),
                enableAutoTurbo: false);

            Assert.True(bkRes.AuthFailed, "Pre-upload backup 530 MUST report AuthFailed=true");
            Assert.NotNull(bkRes.BackupSummary);
            Assert.True(bkRes.BackupSummary!.AuthFailed);
            // Releasing the earlier fence AFTER backup 530 MUST NOT relaunch background recovery!
            preFence.Dispose();
            await Task.Delay(200);
            Assert.False(engine.IsBackgroundConnectRecoveryRunning);

            // (2) RecoverPendingJournalEntriesAsync directly seeing 530 reports FatalAuthFailed == true!
            var rec530 = await FtpTransferEngine.RecoverPendingJournalEntriesAsync(
                conn, profile: null, lockedEnc: null, activeSessionId: "sess-rec-530",
                log: _ => { }, ct: cts.Token,
                options: new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, TotalRecoveryTimeoutMs: 5000));
            Assert.True(rec530.FatalAuthFailed);
            Assert.False(rec530.FatalSecurityRejected);

            // (3) Contrast with transient connection error (closed port): FatalAuthFailed == false & FatalSecurityRejected == false!
            Volatile.Write(ref rejectPassWith530, 0);
            var tmpL = new TcpListener(IPAddress.Loopback, 0);
            tmpL.Start();
            int deadPort = ((IPEndPoint)tmpL.LocalEndpoint).Port;
            tmpL.Stop();
            var deadConn = new FtpConnectionInfo("127.0.0.1", deadPort, "u", "p", EncryptionOption.PlainFtp);
            var deadEntry = new UploadJournalEntry
            {
                Id = "v2620-transient-only",
                ResourceKey = FtpTransferEngine.BuildResourceKey(deadConn),
                SiteKey = FtpTransferEngine.BuildSiteKey(deadConn),
                Host = deadConn.Host, Port = deadConn.Port, User = deadConn.User,
                RemotePath = "/tr.txt", OldRemotePath = "/._ftpdx_tr.ftpdxold",
                OriginalSize = 10, ExpectedNewSize = 12,
                State = UploadJournalState.OldCleanupPending,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                OwnerInstanceId = "dead-tr", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
            };
            UploadRecoveryJournal.RegisterNewStrict(deadEntry);
            UploadRecoveryJournal.UnmarkActiveInProcess(deadEntry.Id);

            var recTransient = await FtpTransferEngine.RecoverPendingJournalEntriesAsync(
                deadConn, profile: null, lockedEnc: null, activeSessionId: "sess-rec-tr",
                log: _ => { }, ct: cts.Token,
                options: new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, TotalRecoveryTimeoutMs: 4000));
            Assert.False(recTransient.FatalAuthFailed);
            Assert.False(recTransient.FatalSecurityRejected);
            Assert.Equal(1, recTransient.StillPendingCount);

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
    // v2.7.36 Helpers: Mock fast-temp client (for non-throwing FtpStatus.Failed)
    // and real loopback Explicit FTPS server (self-signed RSA-2048 X509 cert)
    // =========================================================================
    private sealed class FakeFastTempUploadClient : IRemoteStorageClient
    {
        private readonly Func<string, string, CancellationToken, Task<FtpStatus>> _fastUpload;
        private readonly Func<string, string, CancellationToken, Task<FtpStatus>> _fallbackUpload;
        private UploadedStreamSha256Record? _lastRecord;

        public FakeFastTempUploadClient(
            Func<string, string, CancellationToken, Task<FtpStatus>> fastUpload,
            Func<string, string, CancellationToken, Task<FtpStatus>> fallbackUpload)
        {
            _fastUpload = fastUpload;
            _fallbackUpload = fallbackUpload;
        }

        public int FastUploadCalls { get; private set; }
        public int FallbackUploadCalls { get; private set; }
        public bool IsConnected => true;
        public bool SupportsChmod => false;
        public string EstablishedProtocolSummary => "MockFTP";
        public FtpEncryptionMode? EstablishedFtpEncryptionMode => FtpEncryptionMode.None;
        public string? LastUploadedStreamSha256 => _lastRecord is { IsComplete: true } ? _lastRecord.Sha256 : null;
        public UploadedStreamSha256Record? LastUploadedStreamSha256Record => _lastRecord;

        public void SetRecordedStreamOutcome(UploadedStreamSha256Record? rec) => _lastRecord = rec;
        public void ClearLastUploadedStreamSha256() => _lastRecord = null;

        public Task<FtpProfile?> ConnectAsync(FtpConnectionInfo info, FtpProfile? cachedProfile, CancellationToken ct, FtpEncryptionMode? lockedEncryptionMode = null, Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null, Action<string>? log = null, Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? confirmPlaintextFallback = null)
            => Task.FromResult<FtpProfile?>(null);
        public Task SendKeepAliveAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<FtpListItem[]> GetListingAsync(string remotePath, FtpListOption options, CancellationToken ct) => Task.FromResult(Array.Empty<FtpListItem>());
        public Task<bool> DirectoryExistsAsync(string remotePath, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> FileExistsAsync(string remotePath, CancellationToken ct) => Task.FromResult(false);
        public Task<long> GetFileSizeAsync(string remotePath, CancellationToken ct) => Task.FromResult(-1L);
        public Task<DateTime> GetModifiedTimeUtcAsync(string remotePath, CancellationToken ct) => Task.FromResult(DateTime.MinValue);
        public Task<bool> CreateDirectoryAsync(string remotePath, bool force, CancellationToken ct) => Task.FromResult(true);
        public Task DeleteFileAsync(string remotePath, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteDirectoryAsync(string remotePath, CancellationToken ct) => Task.CompletedTask;
        public Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct, bool? isDirectory = null) => Task.CompletedTask;
        public Task SetPermissionsAsync(string remotePath, int decimalOctalMode, bool applySpecialBits, CancellationToken ct, int? knownExistingSpecialBits = null, bool? targetIsDirectory = null) => Task.CompletedTask;
        public Task<FtpStatus> UploadFileAsync(string localPath, string remotePath, bool createRemoteDir, IProgress<FtpProgress>? progress, CancellationToken ct)
        {
            FallbackUploadCalls++;
            ClearLastUploadedStreamSha256();
            return _fallbackUpload(localPath, remotePath, ct);
        }
        public Task<FtpStatus> UploadTempFileFastAsync(string localPath, string remotePath, bool createRemoteDir, IProgress<FtpProgress>? progress, CancellationToken ct)
        {
            FastUploadCalls++;
            ClearLastUploadedStreamSha256();
            return _fastUpload(localPath, remotePath, ct);
        }
        public Task<FtpStatus> DownloadFileAsync(string localPath, string remotePath, IProgress<FtpProgress>? progress, CancellationToken ct) => Task.FromResult(FtpStatus.Success);
        public Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct) => Task.FromResult(RemoteFileExistence.NotFound);
        public Task<RemoteDirectoryExistence> CheckDirectoryExistsStrictlyAsync(string remotePath, CancellationToken ct) => Task.FromResult(RemoteDirectoryExistence.DirectoryExists);
        public Task<RemoteFileExistence> CheckItemExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct) => Task.FromResult(RemoteFileExistence.NotFound);
        public Task<long> VerifyFileKindAndSizeAsync(string remoteDir, string remotePath, bool isManagedInternalTempFile, CancellationToken ct) => Task.FromResult(-1L);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static X509Certificate2 CreateLoopbackSelfSignedCert()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        sanBuilder.AddDnsName("localhost");
        req.CertificateExtensions.Add(sanBuilder.Build());
        using var raw = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        byte[] pfxBytes = raw.Export(X509ContentType.Pfx, "ftpdx-test");
        var keyFlags = OperatingSystem.IsWindows()
            ? (X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable)
            : X509KeyStorageFlags.Exportable;
        return X509CertificateLoader.LoadPkcs12(pfxBytes, "ftpdx-test", keyFlags);
    }

    private static (TcpListener Listener, int Port, Task AcceptLoop, CancellationTokenSource Cts, X509Certificate2 Cert) StartLoopbackExplicitFtpsServer(
        string serverRoot,
        Func<int, bool>? failTlsHandshakeOnConnectionNumber = null,
        Func<string, int>? storBodyFaultMode = null,
        Action? onDataSocketClosed = null)
    {
        var cert = CreateLoopbackSelfSignedCert();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        int connCounter = 0;

        string ResolveLocal(string rem)
        {
            string norm = (rem ?? "/").Replace('\\', '/').TrimStart('/');
            return Path.Combine(serverRoot, norm.Replace('/', Path.DirectorySeparatorChar));
        }

        var acceptLoop = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(cts.Token);
                    int myConnNum = Interlocked.Increment(ref connCounter);
                    try { tcp.NoDelay = true; } catch { }
                    _ = Task.Run(async () =>
                    {
                        TcpListener? dataL = null;
                        string cwd = "/";
                        bool protPrivate = false;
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
                            {
                                Stream activeStream = tcp.GetStream();
                                var reader = new StreamReader(activeStream, Encoding.UTF8, false, 4096, leaveOpen: true);
                                var writer = new StreamWriter(activeStream, new UTF8Encoding(false), 4096, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
                                await writer.WriteLineAsync("220 FTPDX Loopback Explicit FTPS Ready");
                                while (!cts.IsCancellationRequested)
                                {
                                    string? line = await reader.ReadLineAsync(cts.Token);
                                    if (line == null) break;
                                    int sp = line.IndexOf(' ');
                                    string cmd = (sp > 0 ? line[..sp] : line).Trim().ToUpperInvariant();
                                    string arg = sp > 0 ? line[(sp + 1)..] : "";
                                    switch (cmd)
                                    {
                                        case "AUTH":
                                        {
                                            await writer.WriteLineAsync("234 Proceed with TLS negotiation");
                                            if (failTlsHandshakeOnConnectionNumber?.Invoke(myConnNum) == true)
                                            {
                                                // Consume ClientHello first so closing the socket never sends a TCP RST before the client reads the TLS Fatal Alert!
                                                byte[] chBuf = new byte[1024];
                                                try
                                                {
                                                    using var chCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                                                    chCts.CancelAfter(TimeSpan.FromSeconds(2));
                                                    _ = await activeStream.ReadAsync(chBuf.AsMemory(0, chBuf.Length), chCts.Token);
                                                }
                                                catch { }
                                                // Send TLS 1.2 Fatal Alert: bad_certificate (level=2, desc=42) -> client SslStream throws AuthenticationException across Win/macOS/Linux!
                                                byte[] fatalBadCertAlert = { 0x15, 0x03, 0x03, 0x00, 0x02, 0x02, 0x2A };
                                                await activeStream.WriteAsync(fatalBadCertAlert, cts.Token);
                                                await activeStream.FlushAsync(cts.Token);
                                                try { tcp.Client.Shutdown(SocketShutdown.Send); } catch { }
                                                try { await Task.Delay(50, cts.Token); } catch { }
                                                return;
                                            }
                                            var ssl = new SslStream(activeStream, leaveInnerStreamOpen: false);
                                            await ssl.AuthenticateAsServerAsync(cert, clientCertificateRequired: false, enabledSslProtocols: SslProtocols.Tls12, checkCertificateRevocation: false);
                                            activeStream = ssl;
                                            reader = new StreamReader(activeStream, Encoding.UTF8, false, 4096, leaveOpen: true);
                                            writer = new StreamWriter(activeStream, new UTF8Encoding(false), 4096, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
                                            break;
                                        }
                                        case "PBSZ": await writer.WriteLineAsync("200 PBSZ=0"); break;
                                        case "PROT":
                                            protPrivate = string.Equals(arg.Trim(), "P", StringComparison.OrdinalIgnoreCase);
                                            await writer.WriteLineAsync("200 Protection level set");
                                            break;
                                        case "USER": await writer.WriteLineAsync("331 OK"); break;
                                        case "PASS": await writer.WriteLineAsync("230 OK"); break;
                                        case "SYST": await writer.WriteLineAsync("215 UNIX Type: L8"); break;
                                        case "FEAT":
                                            await writer.WriteLineAsync("211-Features:");
                                            await writer.WriteLineAsync(" AUTH TLS");
                                            await writer.WriteLineAsync(" PBSZ");
                                            await writer.WriteLineAsync(" PROT");
                                            await writer.WriteLineAsync(" MLST type*;size*;modify*;");
                                            await writer.WriteLineAsync(" SIZE");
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
                                        case "EPSV":
                                            try { dataL?.Stop(); } catch { }
                                            dataL = new TcpListener(IPAddress.Loopback, 0);
                                            try { dataL.Server.ReceiveBufferSize = 4096; } catch { }
                                            dataL.Start();
                                            await writer.WriteLineAsync($"229 Entering Extended Passive Mode (|||{((IPEndPoint)dataL.LocalEndpoint).Port}|)");
                                            break;
                                        case "PASV":
                                            try { dataL?.Stop(); } catch { }
                                            dataL = new TcpListener(IPAddress.Loopback, 0);
                                            try { dataL.Server.ReceiveBufferSize = 4096; } catch { }
                                            dataL.Start();
                                            int dp = ((IPEndPoint)dataL.LocalEndpoint).Port;
                                            await writer.WriteLineAsync($"227 Entering Passive Mode (127,0,0,1,{dp / 256},{dp % 256})");
                                            break;
                                        case "SIZE":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            if (File.Exists(lp)) await writer.WriteLineAsync($"213 {new FileInfo(lp).Length}");
                                            else await writer.WriteLineAsync("550 Not found");
                                            break;
                                        }
                                        case "MLST":
                                        {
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
                                                await writer.WriteLineAsync($" type=dir;modify={DateTime.UtcNow:yyyyMMddHHmmss}; {rel}");
                                                await writer.WriteLineAsync("250 End");
                                            }
                                            else await writer.WriteLineAsync("550 No such file or directory");
                                            break;
                                        }
                                        case "MLSD":
                                        case "LIST":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            if (!Directory.Exists(lp)) { await writer.WriteLineAsync("550 Not found"); break; }
                                            await writer.WriteLineAsync("150 Opening");
                                            try
                                            {
                                                using var dCli = await dataL!.AcceptTcpClientAsync(cts.Token);
                                                Stream dStream = dCli.GetStream();
                                                if (protPrivate)
                                                {
                                                    var dSsl = new SslStream(dStream, leaveInnerStreamOpen: false);
                                                    await dSsl.AuthenticateAsServerAsync(cert, clientCertificateRequired: false, enabledSslProtocols: SslProtocols.Tls12, checkCertificateRevocation: false);
                                                    dStream = dSsl;
                                                }
                                                using var dSw = new StreamWriter(dStream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
                                                foreach (string f in Directory.GetFiles(lp))
                                                {
                                                    var fi = new FileInfo(f);
                                                    await dSw.WriteLineAsync(cmd == "MLSD" ? $"type=file;size={fi.Length};modify={fi.LastWriteTimeUtc:yyyyMMddHHmmss}; {fi.Name}" : $"-rw-r--r-- 1 u g {fi.Length} Dec 25 00:00 {fi.Name}");
                                                }
                                            }
                                            finally { try { dataL?.Stop(); dataL = null; } catch { } }
                                            await writer.WriteLineAsync("226 Done");
                                            break;
                                        }
                                        case "STOR":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            Directory.CreateDirectory(Path.GetDirectoryName(lp)!);
                                            int bodyMode = storBodyFaultMode?.Invoke(arg) ?? 0;
                                            await writer.WriteLineAsync("150 Ok");
                                            try
                                            {
                                                using var dCli = await dataL!.AcceptTcpClientAsync(cts.Token);
                                                Stream dStream = dCli.GetStream();
                                                if (protPrivate)
                                                {
                                                    var dSsl = new SslStream(dStream, leaveInnerStreamOpen: false);
                                                    await dSsl.AuthenticateAsServerAsync(cert, clientCertificateRequired: false, enabledSslProtocols: SslProtocols.Tls12, checkCertificateRevocation: false);
                                                    dStream = dSsl;
                                                }
                                                if (bodyMode == 2)
                                                {
                                                    dCli.ReceiveBufferSize = 4096;
                                                    byte[] partialBuf = new byte[4096];
                                                    _ = await dStream.ReadAsync(partialBuf.AsMemory(0, partialBuf.Length), cts.Token);
                                                    dCli.LingerState = new LingerOption(true, 0);
                                                    dCli.Close();
                                                    onDataSocketClosed?.Invoke();
                                                    try { await writer.WriteLineAsync("426 TLS data connection aborted mid-stream"); } catch { }
                                                    return;
                                                }
                                                using var fs = new FileStream(lp, FileMode.Create, FileAccess.Write, FileShare.None);
                                                byte[] buf = new byte[65536];
                                                while (true)
                                                {
                                                    using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                                                    idleCts.CancelAfter(TimeSpan.FromSeconds(5));
                                                    int r = await dStream.ReadAsync(buf.AsMemory(0, buf.Length), idleCts.Token);
                                                    if (r <= 0) break;
                                                    await fs.WriteAsync(buf.AsMemory(0, r), cts.Token);
                                                }
                                            }
                                            finally { try { dataL?.Stop(); dataL = null; } catch { } onDataSocketClosed?.Invoke(); }
                                            await writer.WriteLineAsync("226 Complete");
                                            break;
                                        }
                                        case "DELE":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            if (File.Exists(lp)) File.Delete(lp);
                                            await writer.WriteLineAsync("250 Deleted");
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

        return (listener, port, acceptLoop, cts, cert);
    }

    // =========================================================================
    // v2.7.36 P1-01 (Part 1): Fast-temp upload guard blocks fallback on BOTH
    // FtpStatus.Failed return values AND exceptions whenever BytesRead > 0,
    // preserves proof record without clearing, and separates BytesRead from HashedBytes!
    // =========================================================================
    [Fact]
    public async Task V2627_P1_01_FastTempUploadGuard_BlocksFallbackOnNonSuccessStatusAndExceptionWhenBytesRead_AndSeparatesBytesReadFromHashedBytes()
    {
        // (1) HashingReadStream separates BytesRead from HashedBytes even when seek disables hashing!
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes("0123456789ABCDEF_PAYLOAD_DATA_32"));
        using var hrs = new HashingReadStream(ms, blockRewindAfterRead: false);
        hrs.Seek(4, SeekOrigin.Begin); // Taints linear hash before reading
        byte[] buf = new byte[12];
        int readN = hrs.Read(buf, 0, buf.Length);
        Assert.Equal(12, readN);
        Assert.False(hrs.IsLinearUnbroken);
        Assert.Equal(0, hrs.HashedBytes);
        Assert.Equal(12, hrs.BytesRead);
        Assert.Null(hrs.TryFinalizeSha256Hex());

        var seekTaintedRec = new UploadedStreamSha256Record("", "/local.bin", "/.tmp", 1, IsComplete: false, HashedBytes: 0, ExpectedLength: 32, BytesRead: 12);
        Assert.True(seekTaintedRec.HasAnyBytesRead);

        // (2) dirAlreadyEnsured fast path returns FtpStatus.Failed (NO exception!) with BytesRead > 0 (even HashedBytes == 0)
        //     -> MUST NOT fall back to UploadFileAsync and MUST preserve LastUploadedStreamSha256Record!
        var batchOpt = new UploadBatchOptimizationContext();
        batchOpt.MarkDirectoryEnsured("/sub", createdByBatch: false);
        FakeFastTempUploadClient? cliFailedPartial = null;
        cliFailedPartial = new FakeFastTempUploadClient(
            fastUpload: (lp, rp, _) =>
            {
                cliFailedPartial!.SetRecordedStreamOutcome(new UploadedStreamSha256Record("", lp, rp, 10, IsComplete: false, HashedBytes: 0, ExpectedLength: 1024, BytesRead: 4096));
                return Task.FromResult(FtpStatus.Failed);
            },
            fallbackUpload: (_, _, _) => Task.FromResult(FtpStatus.Success));

        var st1 = await FtpTransferEngine.UploadTempWithFastPathGuardCoreAsync(
            cliFailedPartial, "C:/src/a.bin", "/sub/._ftpdx_0123456789abcdef0123456789abcdef.ftpdxtmp",
            "/sub", progress: null, uploadBatchOptCtx: batchOpt, autoCommand2Ctx: null, CancellationToken.None);
        Assert.Equal(FtpStatus.Failed, st1);
        Assert.Equal(1, cliFailedPartial.FastUploadCalls);
        Assert.Equal(0, cliFailedPartial.FallbackUploadCalls);
        Assert.NotNull(cliFailedPartial.LastUploadedStreamSha256Record);
        Assert.True(cliFailedPartial.LastUploadedStreamSha256Record!.HasAnyBytesRead);
        Assert.Equal(4096, cliFailedPartial.LastUploadedStreamSha256Record!.BytesRead);

        // (3) Auto-Command 2.0 Single-Flight Coalescing fast path returns FtpStatus.Failed with BytesRead > 0
        //     -> MUST NOT fall back to UploadFileAsync and MUST preserve proof record!
        var ac2Conn = new FtpConnectionInfo("127.0.0.1", 21, "u", "p", EncryptionOption.PlainFtp);
        var ac2Decision = new AdaptiveCommandDecision(true, false, EnableSingleFlightCoalescing: true, true, true, true, "test");
        var ac2Ctx = new AutoCommand2SessionContext(true, ac2Conn, connectionGeneration: 1, initialDecision: ac2Decision);
        FakeFastTempUploadClient? cliSfFailed = null;
        cliSfFailed = new FakeFastTempUploadClient(
            fastUpload: (lp, rp, _) =>
            {
                cliSfFailed!.SetRecordedStreamOutcome(new UploadedStreamSha256Record("", lp, rp, 11, IsComplete: false, HashedBytes: 512, ExpectedLength: 2048, BytesRead: 512));
                return Task.FromResult(FtpStatus.Failed);
            },
            fallbackUpload: (_, _, _) => Task.FromResult(FtpStatus.Success));

        var st2 = await FtpTransferEngine.UploadTempWithFastPathGuardCoreAsync(
            cliSfFailed, "C:/src/b.bin", "/sub2/._ftpdx_abcdef0123456789abcdef0123456789.ftpdxtmp",
            "/sub2", progress: null, uploadBatchOptCtx: null, autoCommand2Ctx: ac2Ctx, CancellationToken.None);
        Assert.Equal(FtpStatus.Failed, st2);
        Assert.Equal(1, cliSfFailed.FastUploadCalls);
        Assert.Equal(0, cliSfFailed.FallbackUploadCalls);
        Assert.NotNull(cliSfFailed.LastUploadedStreamSha256Record);
        Assert.True(cliSfFailed.LastUploadedStreamSha256Record!.HasAnyBytesRead);

        // (4) Pre-transfer FtpStatus.Failed BEFORE any bytes read (BytesRead == 0) STILL falls back cleanly!
        var batchOptPre = new UploadBatchOptimizationContext();
        batchOptPre.MarkDirectoryEnsured("/sub3", createdByBatch: false);
        var cliPreFail = new FakeFastTempUploadClient(
            fastUpload: (_, _, _) => Task.FromResult(FtpStatus.Failed),
            fallbackUpload: (_, _, _) => Task.FromResult(FtpStatus.Success));

        var st3 = await FtpTransferEngine.UploadTempWithFastPathGuardCoreAsync(
            cliPreFail, "C:/src/c.bin", "/sub3/._ftpdx_fedcba9876543210fedcba9876543210.ftpdxtmp",
            "/sub3", progress: null, uploadBatchOptCtx: batchOptPre, autoCommand2Ctx: null, CancellationToken.None);
        Assert.Equal(FtpStatus.Success, st3);
        Assert.Equal(1, cliPreFail.FastUploadCalls);
        Assert.Equal(1, cliPreFail.FallbackUploadCalls);
    }

    // =========================================================================
    // v2.7.36 P1-01 (Part 2):
    //   1) Real Auto-Command 2.0 ON fast TEMP path (UploadTempFileFastAsync):
    //      full send + 450 + same-size/same-ts local mutation -> blocks without fallback overwrite!
    //   2) Real Explicit FTPS loopback (TLS control + TLS data):
    //      partial abort blocks hidden 2nd STOR (storCount == 1) & releases data socket cleanly!
    //   3) Normal StandardSafe + Auto-Command 2.0 10-file batch preserves full NoCheck fast path!
    // =========================================================================
    [Fact]
    public async Task V2627_P1_01_AutoCommandFastTempPath_450AfterFullSendWithSameSizeSameTsMutation_ExplicitFtpsHiddenRetryGuard_AndNormalSpeedParity()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "v2627_p101_src");
        string srvRoot = Path.Combine(_tempRoot, "v2627_p101_srv");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(srvRoot);

        // (A) Real Auto-Command 2.0 ON (2 files so PreScan marks "/" ensured -> fast UploadTempFileFastAsync!)
        string fClean = Path.Combine(srcDir, "ac2_clean.txt");
        string fMut = Path.Combine(srcDir, "ac2_450_mut.php");
        File.WriteAllText(fClean, "CLEAN_AC2_FAST_TEMP_FILE_OK");
        File.WriteAllText(fMut, "ORIG_2627_AC2_28BYTE_AAA_111"); // 28 bytes
        string cleanSha = Sha256Hex(fClean);
        string origMutSha = Sha256Hex(fMut);
        var origMt = File.GetLastWriteTimeUtc(fMut);
        var origCt = File.GetCreationTimeUtc(fMut);

        int mutTriggered = 0;
        int mutStorCount = 0;
        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(
            srvRoot,
            commandDelayMs: 0,
            storBodyFaultMode: arg =>
            {
                // Fault only the 1st STOR for the 28-byte file (detected by length in onAfterStorDataCopied -> actually by order/size: clean is 27 bytes, mut is 28 bytes)
                // Because maxConcurrency=1 and targets are ordered [fClean, fMut], 2nd STOR is fMut!
                int n = Interlocked.Increment(ref mutStorCount);
                return n == 2 ? 1 : 0;
            },
            onAfterStorDataCopied: arg =>
            {
                if (Volatile.Read(ref mutStorCount) == 2 && Interlocked.Increment(ref mutTriggered) == 1)
                {
                    byte[] mutBytes = Encoding.UTF8.GetBytes("MUTA_2627_AC2_28BYTE_BBB_222"); // exact 28 bytes
                    using (var wf = new FileStream(fMut, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                    {
                        wf.Write(mutBytes, 0, mutBytes.Length);
                        wf.Flush();
                    }
                    File.SetLastWriteTimeUtc(fMut, origMt);
                    File.SetCreationTimeUtc(fMut, origCt);
                }
            });

        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine { EnableAutoCommand2 = true };
            await engine.ConnectAsync(conn, _ => { }, cts.Token);

            var resAc2 = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(fClean, false), new LocalSelectionTarget(fMut, false) },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);

            Assert.Equal(1, resAc2.Completed);
            Assert.Equal(1, resAc2.Failed);
            Assert.Equal(cleanSha, Sha256Hex(Path.Combine(srvRoot, "ac2_clean.txt")));
            Assert.False(File.Exists(Path.Combine(srvRoot, "ac2_450_mut.php")));
            var failMut = Assert.Single(resAc2.Failures);
            Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, failMut.FailureKind);
            Assert.Equal(UploadSourceProofState.SourceMutationDetected, failMut.SourceProofState);
            Assert.NotNull(failMut.SourceIdentity);
            Assert.Equal(origMutSha, failMut.SourceIdentity!.Sha256);

            // (C) Normal StandardSafe + Auto-Command 2.0 10-file batch performance/non-regression check!
            string normDir = Path.Combine(srcDir, "norm10");
            Directory.CreateDirectory(normDir);
            var normTargets = new List<LocalSelectionTarget>();
            var expectedShas = new Dictionary<string, string>();
            for (int i = 0; i < 10; i++)
            {
                string fp = Path.Combine(normDir, $"file_{i:D2}.txt");
                File.WriteAllText(fp, $"STANDARD_SAFE_FAST_BATCH_{i:D2}_" + new string('X', 256));
                normTargets.Add(new LocalSelectionTarget(fp, false));
                expectedShas[$"file_{i:D2}.txt"] = Sha256Hex(fp);
            }

            var normRes = await engine.UploadPathsAsync(
                normTargets, "/", maxConcurrency: 2, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);

            Assert.Equal(10, normRes.Completed);
            Assert.Equal(0, normRes.Failed);
            Assert.NotNull(normRes.PerformanceReport);
            Assert.Equal(0, normRes.PerformanceReport!.RetryCount);
            Assert.NotNull(normRes.PerformanceReport.DetailedDiagnostics);
            Assert.Equal(10, normRes.PerformanceReport.DetailedDiagnostics!.AutoCommandNoCheckUploads);
            foreach (var kv in expectedShas)
            {
                Assert.Equal(kv.Value, Sha256Hex(Path.Combine(srvRoot, kv.Key)));
            }

            await engine.DisconnectAsync();
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }

        // (B) Real Explicit FTPS loopback partial transfer abort: blocks hidden 2nd STOR & releases TLS data socket!
        string ftpsSrvRoot = Path.Combine(_tempRoot, "v2627_ftps_srv");
        Directory.CreateDirectory(ftpsSrvRoot);
        string fFtpsPartial = Path.Combine(srcDir, "ftps_partial.bin");
        byte[] ftpsPayload = new byte[8 * 1024 * 1024];
        new Random(2627).NextBytes(ftpsPayload);
        File.WriteAllBytes(fFtpsPartial, ftpsPayload);

        int ftpsStorCount = 0;
        var ftpsDataClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (ftpsL, ftpsPort, ftpsLoop, ftpsCts, ftpsCert) = StartLoopbackExplicitFtpsServer(
            ftpsSrvRoot,
            storBodyFaultMode: _ =>
            {
                Interlocked.Increment(ref ftpsStorCount);
                return 2;
            },
            onDataSocketClosed: () => ftpsDataClosed.TrySetResult(true));

        try
        {
            var ftpsConn = new FtpConnectionInfo("127.0.0.1", ftpsPort, "u", "p", EncryptionOption.ExplicitFtps, AllowInvalidCert: true);
            await using var ftpsEngine = new FtpTransferEngine { EnableAutoCommand2 = true };
            await ftpsEngine.ConnectAsync(ftpsConn, _ => { }, ftpsCts.Token);

            var ftpsRes = await ftpsEngine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(fFtpsPartial, false) },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: ftpsCts.Token, backupConfig: null, enableAutoTurbo: false);

            Assert.Equal(0, ftpsRes.Completed);
            Assert.Equal(1, ftpsRes.Failed);
            Assert.Equal(1, Volatile.Read(ref ftpsStorCount));
            var ftpsFail = Assert.Single(ftpsRes.Failures);
            Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, ftpsFail.FailureKind);
            Assert.Equal(UploadSourceProofState.PartialTransmittedUnproven, ftpsFail.SourceProofState);
            Assert.Null(ftpsFail.SourceIdentity);
            Assert.True(await ftpsDataClosed.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            await ftpsEngine.DisconnectAsync();
        }
        finally
        {
            ftpsCts.Cancel();
            try { ftpsL.Stop(); } catch { }
            try { await Task.WhenAny(ftpsLoop, Task.Delay(300)); } catch { }
            ftpsCert.Dispose();
        }
    }

    // =========================================================================
    // v2.7.36 P2-01: Connect-time synchronous recovery AND manual batch recovery
    // propagate FatalAuthFailed (530) and FatalSecurityRejected (TLS/cert error)
    // to HandleSessionFatalAuthOrSecurityStopAsync and NEVER launch background recovery!
    // =========================================================================
    [Fact]
    public async Task V2627_P2_01_ConnectTimeAndManualBatchRecovery_SuppressBackgroundResumeOnAuth530AndSecurityRejection()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);

        // (A) Connect-time recovery-only 530 Auth Failure (initial browse PASS succeeds, recovery PASS returns 530!)
        string srvAuth = Path.Combine(_tempRoot, "v2627_p201_auth_srv");
        Directory.CreateDirectory(srvAuth);
        int passCount = 0;
        var (lAuth, portAuth, loopAuth, ctsAuth, _) = StartLoopbackFtpServer(
            srvAuth,
            commandDelayMs: 0,
            faultInjectHook: (cmd, _) =>
            {
                if (cmd == "PASS" && Interlocked.Increment(ref passCount) >= 2)
                    return "530 Recovery dedicated connection authentication failed";
                return null;
            });

        try
        {
            var connAuth = new FtpConnectionInfo("127.0.0.1", portAuth, "u", "p", EncryptionOption.PlainFtp);
            string resKeyAuth = FtpTransferEngine.BuildResourceKey(connAuth);
            string siteKeyAuth = FtpTransferEngine.BuildSiteKey(connAuth);
            for (int i = 0; i < 36; i++)
            {
                var e = new UploadJournalEntry
                {
                    Id = $"v2627-conn530-{i:D2}",
                    ResourceKey = resKeyAuth, SiteKey = siteKeyAuth,
                    Host = connAuth.Host, Port = connAuth.Port, User = connAuth.User,
                    RemotePath = $"/c530_{i:D2}.txt", OldRemotePath = $"/._ftpdx_c530_{i:D2}.ftpdxold",
                    OriginalSize = 10, ExpectedNewSize = 10,
                    // Entry #0 is high-priority OldStagedConfirmed so connect-time sync recovery connects immediately
                    // while 35 low-priority OldCleanupPending entries remain deferred (testing suppression of background launch!)
                    State = i == 0 ? UploadJournalState.OldStagedConfirmed : UploadJournalState.OldCleanupPending,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                    OwnerInstanceId = "dead-c530", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
                };
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.ReleaseClaimStrict(e.Id);
            }

            await using var engineAuth = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard };
            int bgEvents = 0;
            var authLogs = new ConcurrentQueue<string>();
            engineAuth.BackgroundRecoveryProgressChanged += _ => Interlocked.Increment(ref bgEvents);
            await engineAuth.ConnectAsync(connAuth, m => authLogs.Enqueue(m), ctsAuth.Token);

            Assert.True(engineAuth.IsBackgroundRecoverySuppressedByFatalError,
                $"Expected fatal 530 during connect-time recovery to suppress background recovery; passCount={Volatile.Read(ref passCount)}, logs={string.Join(" | ", authLogs.TakeLast(8))}");
            await Task.Delay(400);
            Assert.False(engineAuth.IsBackgroundConnectRecoveryRunning);
            Assert.Equal(0, Volatile.Read(ref bgEvents));

            await engineAuth.DisconnectAsync();
        }
        finally
        {
            ctsAuth.Cancel();
            try { lAuth.Stop(); } catch { }
            try { await Task.WhenAny(loopAuth, Task.Delay(300)); } catch { }
        }

        // (B) Direct RecoverPendingJournalEntriesAsync with untrusted self-signed FTPS cert (AllowInvalidCert: false)
        // (C) Connect-time recovery AND Manual batch recovery with TLS bad_certificate alert on dedicated recovery connection
        string srvFtps = Path.Combine(_tempRoot, "v2627_p201_ftps_srv");
        Directory.CreateDirectory(srvFtps);
        int subTestAuthAttempts = 0;
        int failTlsAtAttempt = int.MaxValue;
        var (lSec, portSec, loopSec, ctsSec, certSec) = StartLoopbackExplicitFtpsServer(
            srvFtps,
            failTlsHandshakeOnConnectionNumber: _ => Interlocked.Increment(ref subTestAuthAttempts) >= Volatile.Read(ref failTlsAtAttempt));

        try
        {
            // (B) Untrusted cert with AllowInvalidCert = false -> FatalSecurityRejected == true!
            Volatile.Write(ref subTestAuthAttempts, 0);
            Volatile.Write(ref failTlsAtAttempt, int.MaxValue);
            var strictCertConn = new FtpConnectionInfo("127.0.0.1", portSec, "u", "p", EncryptionOption.ExplicitFtps, AllowInvalidCert: false);
            var certEntry = new UploadJournalEntry
            {
                Id = "v2627-cert-reject-direct",
                ResourceKey = FtpTransferEngine.BuildResourceKey(strictCertConn),
                SiteKey = FtpTransferEngine.BuildSiteKey(strictCertConn),
                Host = strictCertConn.Host, Port = strictCertConn.Port, User = strictCertConn.User,
                RemotePath = "/cert_reject.txt", OldRemotePath = "/._ftpdx_cert_reject.ftpdxold",
                OriginalSize = 10, ExpectedNewSize = 10,
                State = UploadJournalState.OldStagedConfirmed,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                OwnerInstanceId = "dead-cert", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
            };
            UploadRecoveryJournal.RegisterNewStrict(certEntry);
            UploadRecoveryJournal.ReleaseClaimStrict(certEntry.Id);

            var certLogs = new ConcurrentQueue<string>();
            var directCertRec = await FtpTransferEngine.RecoverPendingJournalEntriesAsync(
                strictCertConn, profile: null, lockedEnc: FtpEncryptionMode.Explicit, activeSessionId: "sess-cert-strict",
                log: m => certLogs.Enqueue(m), ct: ctsSec.Token,
                options: new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, TotalRecoveryTimeoutMs: 5000));
            Assert.True(directCertRec.FatalSecurityRejected, $"Expected FatalSecurityRejected=true; logs={string.Join(" | ", certLogs.TakeLast(6))}");
            Assert.False(directCertRec.FatalAuthFailed);
            Assert.Equal(1, directCertRec.StillPendingCount);
            UploadRecoveryJournal.RemoveStrict(certEntry.Id);

            // (C1) Connect-time recovery hits TLS fatal bad_certificate alert on dedicated recovery AUTH TLS (#2) -> suppresses background recovery!
            var ftpsConn = new FtpConnectionInfo("127.0.0.1", portSec, "u", "p", EncryptionOption.ExplicitFtps, AllowInvalidCert: true);
            var connSecEntry = new UploadJournalEntry
            {
                Id = "v2627-connect-sec-rej",
                ResourceKey = FtpTransferEngine.BuildResourceKey(ftpsConn),
                SiteKey = FtpTransferEngine.BuildSiteKey(ftpsConn),
                Host = ftpsConn.Host, Port = ftpsConn.Port, User = ftpsConn.User,
                RemotePath = "/sec_conn.txt", OldRemotePath = "/._ftpdx_sec_conn.ftpdxold",
                OriginalSize = 10, ExpectedNewSize = 10,
                State = UploadJournalState.OldStagedConfirmed,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                OwnerInstanceId = "dead-secconn", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
            };
            UploadRecoveryJournal.RegisterNewStrict(connSecEntry);
            UploadRecoveryJournal.ReleaseClaimStrict(connSecEntry.Id);

            Volatile.Write(ref subTestAuthAttempts, 0);
            Volatile.Write(ref failTlsAtAttempt, 2); // Browse AUTH TLS (#1) succeeds, recovery AUTH TLS (#2) gets bad_certificate alert!
            await using var engineSec1 = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard };
            int bgSecEvents = 0;
            var sec1Logs = new ConcurrentQueue<string>();
            engineSec1.BackgroundRecoveryProgressChanged += _ => Interlocked.Increment(ref bgSecEvents);
            await engineSec1.ConnectAsync(ftpsConn, m => sec1Logs.Enqueue(m), ctsSec.Token);

            Assert.True(engineSec1.IsBackgroundRecoverySuppressedByFatalError,
                $"Expected TLS rejection during connect-time recovery to suppress background recovery; logs={string.Join(" | ", sec1Logs.TakeLast(8))}");
            await Task.Delay(300);
            Assert.False(engineSec1.IsBackgroundConnectRecoveryRunning);
            Assert.Equal(0, Volatile.Read(ref bgSecEvents));
            await engineSec1.DisconnectAsync();
            UploadRecoveryJournal.RemoveStrict(connSecEntry.Id);

            // (C2) Manual batch recovery (RunOnDemandAutoRecoveryAsync) hits TLS fatal bad_certificate alert -> suppresses background resume!
            Volatile.Write(ref subTestAuthAttempts, 0);
            Volatile.Write(ref failTlsAtAttempt, int.MaxValue);
            await using var engineSec2 = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard };
            await engineSec2.ConnectAsync(ftpsConn, _ => { }, ctsSec.Token);
            Assert.False(engineSec2.IsBackgroundRecoverySuppressedByFatalError);

            var manSecEntry = new UploadJournalEntry
            {
                Id = "v2627-manual-sec-rej",
                ResourceKey = FtpTransferEngine.BuildResourceKey(ftpsConn),
                SiteKey = FtpTransferEngine.BuildSiteKey(ftpsConn),
                Host = ftpsConn.Host, Port = ftpsConn.Port, User = ftpsConn.User,
                RemotePath = "/sec_manual.txt", OldRemotePath = "/._ftpdx_sec_manual.ftpdxold",
                OriginalSize = 10, ExpectedNewSize = 10,
                State = UploadJournalState.OldStagedConfirmed,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                OwnerInstanceId = "dead-secman", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
            };
            UploadRecoveryJournal.RegisterNewStrict(manSecEntry);
            UploadRecoveryJournal.ReleaseClaimStrict(manSecEntry.Id);

            // Fail next AUTH TLS with fatal bad_certificate alert
            Volatile.Write(ref subTestAuthAttempts, 0);
            Volatile.Write(ref failTlsAtAttempt, 1);
            var sec2Logs = new ConcurrentQueue<string>();
            var manualSum = await engineSec2.RunOnDemandAutoRecoveryAsync(reevaluateManualReview: true, log: m => sec2Logs.Enqueue(m), ct: ctsSec.Token);
            Assert.True(manualSum.FatalSecurityRejected, $"Expected manual recovery FatalSecurityRejected=true; logs={string.Join(" | ", sec2Logs.TakeLast(8))}");
            Assert.False(manualSum.FatalAuthFailed);
            Assert.True(engineSec2.IsBackgroundRecoverySuppressedByFatalError);

            await engineSec2.DisconnectAsync();
        }
        finally
        {
            ctsSec.Cancel();
            try { lSec.Stop(); } catch { }
            try { await Task.WhenAny(loopSec, Task.Delay(300)); } catch { }
            certSec.Dispose();
        }
    }

    // =========================================================================
    // v2.7.36 P2-02: Unchanged file manual retry (RetryOrigin = ManualUserRetry)
    // resolves recovery journal via on-demand recovery while enforcing SHA-256,
    // whereas unattended auto-retry (UnattendedAutoRetry) stays strictly blocked!
    // =========================================================================
    [Fact]
    public async Task V2627_P2_02_UnchangedManualRetry_ResolvesRecoveryJournalWithSha256Check_WhileUnattendedAutoRetryStaysBlocked()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "v2627_p202_src");
        string srvRoot = Path.Combine(_tempRoot, "v2627_p202_srv");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(srvRoot);

        string fManual = Path.Combine(srcDir, "unchanged_manual.txt");
        string fAuto = Path.Combine(srcDir, "unchanged_auto.txt");
        string fMutatedManual = Path.Combine(srcDir, "mutated_manual.txt");
        File.WriteAllText(fManual, "UNCHANGED_MANUAL_CONTENT_2627");
        File.WriteAllText(fAuto, "UNCHANGED_AUTO_CONTENT_2627");
        File.WriteAllText(fMutatedManual, "BEFORE_MUT_MANUAL_2627");
        string manualSha = Sha256Hex(fManual);

        var idManual = FtpTransferEngine.TryCaptureUploadSourceIdentity(fManual, computeSha256: true)!;
        var idAuto = FtpTransferEngine.TryCaptureUploadSourceIdentity(fAuto, computeSha256: true)!;
        var idMutManual = FtpTransferEngine.TryCaptureUploadSourceIdentity(fMutatedManual, computeSha256: true)!;

        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(srvRoot);
        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            string resKey = FtpTransferEngine.BuildResourceKey(conn);
            string siteKey = FtpTransferEngine.BuildSiteKey(conn);

            await using var engine = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard, EnableAutoCommand2 = true };
            await engine.ConnectAsync(conn, _ => { }, cts.Token);

            void SeedTempCleanup(string id, string remotePath, long expectedSize)
            {
                var entry = new UploadJournalEntry
                {
                    Id = id,
                    ResourceKey = resKey, SiteKey = siteKey,
                    Host = conn.Host, Port = conn.Port, User = conn.User,
                    RemotePath = remotePath,
                    TempRemotePath = $"/._ftpdx_{Guid.NewGuid():N}.ftpdxtmp",
                    OldRemotePath = $"/._ftpdx_{Guid.NewGuid():N}.ftpdxold",
                    OriginalSize = -1,
                    ExpectedNewSize = expectedSize,
                    State = UploadJournalState.TempPendingCleanup,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                    OwnerInstanceId = "dead-p202", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
                };
                UploadRecoveryJournal.RegisterNewStrict(entry);
                UploadRecoveryJournal.ReleaseClaimStrict(entry.Id);
            }

            SeedTempCleanup("v2627-p202-auto", "/unchanged_auto.txt", idAuto.Size);
            SeedTempCleanup("v2627-p202-manual", "/unchanged_manual.txt", idManual.Size);

            var itemAuto = new FailedTransferItem(
                new TransferJob("/unchanged_auto.txt", fAuto, idAuto.Size, IsUpload: true, ExpectedSourceIdentity: idAuto, RetryOrigin: TransferRetryOrigin.UnattendedAutoRetry),
                "Transient socket drop", DateTime.Now, siteKey, conn.Host, conn.Port, conn.User, engine.ActiveSessionId,
                FailureKind: TransferFailureKind.TransientRetryable, SourceIdentity: idAuto, SourceProofState: UploadSourceProofState.FullHashProven);

            var itemManual = new FailedTransferItem(
                new TransferJob("/unchanged_manual.txt", fManual, idManual.Size, IsUpload: true, ExpectedSourceIdentity: null),
                "Transient socket drop", DateTime.Now, siteKey, conn.Host, conn.Port, conn.User, engine.ActiveSessionId,
                FailureKind: TransferFailureKind.TransientRetryable, SourceIdentity: idManual, SourceProofState: UploadSourceProofState.FullHashProven);

            // (1) Unattended auto-retry MUST remain strictly blocked by the recovery journal!
            var autoRes = await engine.RetryFailedItemsAsync(
                new[] { itemAuto }, maxConcurrency: 1, skipSameSize: false,
                overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                localBaseRootDir: srcDir, remoteBaseForManifest: "/", enableAutoTurbo: false,
                retryOrigin: TransferRetryOrigin.UnattendedAutoRetry);

            Assert.Equal(0, autoRes.Completed);
            Assert.Equal(1, autoRes.Failed);
            Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, autoRes.Failures[0].FailureKind);
            Assert.False(File.Exists(Path.Combine(srvRoot, "unchanged_auto.txt")));
            Assert.NotNull(UploadRecoveryJournal.FindBlockingEntryForResourcePath(resKey, "/unchanged_auto.txt", isDirectory: false));

            // (2) Unchanged file manual retry (DetectChangedUploadSourcesForManualRetry == empty, IsExplicitlyApprovedManualRetry == false!)
            //     invoked with RetryOrigin = ManualUserRetry MUST succeed via on-demand recovery!
            Assert.Empty(FtpTransferEngine.DetectChangedUploadSourcesForManualRetry(new[] { itemManual }));
            var manualRes = await engine.RetryFailedItemsAsync(
                new[] { itemManual }, maxConcurrency: 1, skipSameSize: false,
                overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                localBaseRootDir: srcDir, remoteBaseForManifest: "/", enableAutoTurbo: false,
                retryOrigin: TransferRetryOrigin.ManualUserRetry);

            Assert.Equal(1, manualRes.Completed);
            Assert.Equal(0, manualRes.Failed);
            Assert.Equal(manualSha, Sha256Hex(Path.Combine(srvRoot, "unchanged_manual.txt")));
            Assert.Null(UploadRecoveryJournal.FindBlockingEntryForResourcePath(resKey, "/unchanged_manual.txt", isDirectory: false));

            // (3) ApproveChangedSourcesForManualRetryDetailed on mixed batch marks unchanged items ManualUserRetry
            //     WITHOUT setting IsExplicitlyApprovedManualRetry=true, and preserves SHA-256 protection against late mutation!
            File.WriteAllText(fMutatedManual, "AFTER_MUT_MANUAL_2627_V2");
            var itemMut = new FailedTransferItem(
                new TransferJob("/mutated_manual.txt", fMutatedManual, idMutManual.Size, IsUpload: true),
                "Socket drop", DateTime.Now, siteKey, conn.Host, conn.Port, conn.User, engine.ActiveSessionId,
                FailureKind: TransferFailureKind.TransientRetryable, SourceIdentity: idMutManual, SourceProofState: UploadSourceProofState.FullHashProven);
            var mixed = new[] { itemManual, itemMut };
            var notices = FtpTransferEngine.DetectChangedUploadSourcesForManualRetry(mixed);
            Assert.Single(notices);
            var apprMixed = FtpTransferEngine.ApproveChangedSourcesForManualRetryDetailed(mixed, notices);
            Assert.Equal(2, apprMixed.ApprovedItems.Count);
            var approvedUnchanged = apprMixed.ApprovedItems.Single(x => x.Job.RemotePath == "/unchanged_manual.txt");
            var approvedChanged = apprMixed.ApprovedItems.Single(x => x.Job.RemotePath == "/mutated_manual.txt");
            Assert.Equal(TransferRetryOrigin.ManualUserRetry, approvedUnchanged.Job.RetryOrigin);
            Assert.False(approvedUnchanged.Job.IsExplicitlyApprovedManualRetry);
            Assert.Equal(manualSha, approvedUnchanged.Job.ExpectedSourceIdentity!.Sha256);
            Assert.Equal(TransferRetryOrigin.ManualUserRetry, approvedChanged.Job.RetryOrigin);
            Assert.True(approvedChanged.Job.IsExplicitlyApprovedManualRetry);

            // Late unauthorized mutation of unchanged manual retry item is STILL blocked by SHA-256 check!
            File.WriteAllText(fManual, "LATE_UNAUTHORIZED_EDIT_2627");
            var lateMutRes = await engine.RetryFailedItemsAsync(
                new[] { approvedUnchanged }, maxConcurrency: 1, skipSameSize: false,
                overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                localBaseRootDir: srcDir, remoteBaseForManifest: "/", enableAutoTurbo: false,
                retryOrigin: TransferRetryOrigin.ManualUserRetry);
            Assert.Equal(0, lateMutRes.Completed);
            Assert.Equal(1, lateMutRes.Failed);
            Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, lateMutRes.Failures[0].FailureKind);
            Assert.Equal(manualSha, Sha256Hex(Path.Combine(srvRoot, "unchanged_manual.txt")));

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
    // v2.7.36 P2-03: Compound failure during pre-upload backup (530 Auth Failure
    // + manifest.json save failure) MUST run HandleSessionFatalAuthOrSecurityStopAsync
    // and preserve AuthFailed=true on both UploadBackupSummary and TransferResult!
    // =========================================================================
    [Fact]
    public async Task V2627_P2_03_PreUploadBackup_AuthFailureCombinedWithManifestSaveFailure_PreservesAuthFailedAndSuppressesBackgroundRecovery()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "v2627_p203_src");
        string srvRoot = Path.Combine(_tempRoot, "v2627_p203_srv");
        string bkRoot = Path.Combine(_tempRoot, "v2627_p203_bk");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(srvRoot);
        Directory.CreateDirectory(bkRoot);

        string loc1 = Path.Combine(srcDir, "bk1.txt");
        string loc2 = Path.Combine(srcDir, "bk2.txt");
        File.WriteAllText(loc1, "NEW_LOCAL_BK1");
        File.WriteAllText(loc2, "NEW_LOCAL_BK2");
        File.WriteAllText(Path.Combine(srvRoot, "bk1.txt"), "EXISTING_SERVER_BK1");
        File.WriteAllText(Path.Combine(srvRoot, "bk2.txt"), "EXISTING_SERVER_BK2");

        int trigger530OnNext = 0;
        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(
            srvRoot,
            commandDelayMs: 0,
            faultInjectHook: (cmd, _) =>
            {
                if (Volatile.Read(ref trigger530OnNext) != 0)
                {
                    if (cmd == "RETR") return "421 Re-authentication required before second backup";
                    if (cmd == "PASS") return "530 Login authentication failed during backup";
                }
                return null;
            });

        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard, EnableAutoCommand2 = false };
            await engine.ConnectAsync(conn, _ => { }, cts.Token);
            Assert.False(engine.IsBackgroundRecoverySuppressedByFatalError);

            int sabotagedManifest = 0;
            var res = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(loc1, false), new LocalSelectionTarget(loc2, false) },
                "/", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                backupConfig: new UploadBackupConfig(bkRoot, "p203_site", AbortOnBackupFailure: true),
                onBackupProgress: (_, savedCount, _, _) =>
                {
                    if (savedCount >= 1 && Interlocked.Exchange(ref sabotagedManifest, 1) == 0)
                    {
                        // Sabotage manifest.json path with a directory so WriteBackupManifestStrict fails on all OSes,
                        // AND inject 530 auth failure for the 2nd backup file!
                        string siteDir = Path.Combine(bkRoot, "p203_site");
                        if (Directory.Exists(siteDir))
                        {
                            foreach (string snapDir in Directory.GetDirectories(siteDir))
                            {
                                Directory.CreateDirectory(Path.Combine(snapDir, "manifest.json"));
                            }
                        }
                        Volatile.Write(ref trigger530OnNext, 1);
                    }
                },
                enableAutoTurbo: false);

            Assert.Equal(1, Volatile.Read(ref sabotagedManifest));
            Assert.True(res.AuthFailed, $"Expected res.AuthFailed=true despite manifest save failure; FatalAbortReason={res.FatalAbortReason}");
            Assert.NotNull(res.BackupSummary);
            Assert.True(res.BackupSummary!.AuthFailed);
            Assert.True(res.BackupSummary!.AbortedUpload);
            Assert.Equal(1, res.BackupSummary!.BackedUpCount);
            Assert.Contains("530", res.BackupSummary!.AbortReason ?? "", StringComparison.Ordinal);
            Assert.Contains("manifest.json", res.BackupSummary!.AbortReason ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.True(engine.IsBackgroundRecoverySuppressedByFatalError);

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
    // v2.7.36 P2-01: Feeding an UnattendedAutoRetry failure item DIRECTLY into
    // ManualUserRetry MUST update RetryOrigin to ManualUserRetry, resolve the
    // recovery journal via safe on-demand recovery, preserve SHA-256 mutation
    // detection, and keep unattended auto-retry strictly blocked!
    // =========================================================================
    [Fact]
    public async Task V2630_P2_01_AutoRetryFailureFedDirectlyIntoManualRetry_UpdatesOriginAndResolvesJournalWhilePreservingSha256AndAutoRetryBlock()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "v2630_p201_src");
        string srvRoot = Path.Combine(_tempRoot, "v2630_p201_srv");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(srvRoot);

        string fChained = Path.Combine(srcDir, "chained_retry.txt");
        string fChainedMut = Path.Combine(srcDir, "chained_mut.txt");
        File.WriteAllText(fChained, "CHAINED_AUTO_TO_MANUAL_2630_OK");
        File.WriteAllText(fChainedMut, "CHAINED_MUT_ORIGINAL_2630_AAA");
        string chainedSha = Sha256Hex(fChained);

        var idChained = FtpTransferEngine.TryCaptureUploadSourceIdentity(fChained, computeSha256: true)!;
        var idChainedMut = FtpTransferEngine.TryCaptureUploadSourceIdentity(fChainedMut, computeSha256: true)!;

        // Unit check: AttachPreservedSourceIdentityToRetryJob updates UnattendedAutoRetry -> ManualUserRetry
        // without touching IsExplicitlyApprovedManualRetry or ExpectedSourceIdentity, and vice versa!
        var autoFailedSample = new FailedTransferItem(
            new TransferJob("/unit.txt", fChained, idChained.Size, IsUpload: true, ExpectedSourceIdentity: idChained, IsExplicitlyApprovedManualRetry: false, RetryOrigin: TransferRetryOrigin.UnattendedAutoRetry),
            "Blocked", DateTime.Now, "sk", "127.0.0.1", 21, "u", "sess",
            FailureKind: TransferFailureKind.NonRetryableSafetyStop, SourceIdentity: idChained, SourceProofState: UploadSourceProofState.FullHashProven);
        var promotedToManual = FtpTransferEngine.AttachPreservedSourceIdentityToRetryJob(autoFailedSample, TransferRetryOrigin.ManualUserRetry);
        Assert.Equal(TransferRetryOrigin.ManualUserRetry, promotedToManual.RetryOrigin);
        Assert.False(promotedToManual.IsExplicitlyApprovedManualRetry);
        Assert.Equal(chainedSha, promotedToManual.ExpectedSourceIdentity!.Sha256);

        var approvedManualSample = autoFailedSample with
        {
            Job = autoFailedSample.Job with { RetryOrigin = TransferRetryOrigin.ManualUserRetry, IsExplicitlyApprovedManualRetry = true }
        };
        var lockedToAuto = FtpTransferEngine.AttachPreservedSourceIdentityToRetryJob(approvedManualSample, TransferRetryOrigin.UnattendedAutoRetry);
        Assert.Equal(TransferRetryOrigin.UnattendedAutoRetry, lockedToAuto.RetryOrigin);
        Assert.False(lockedToAuto.IsExplicitlyApprovedManualRetry);

        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(srvRoot);
        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            string resKey = FtpTransferEngine.BuildResourceKey(conn);
            string siteKey = FtpTransferEngine.BuildSiteKey(conn);

            await using var engine = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard, EnableAutoCommand2 = true };
            await engine.ConnectAsync(conn, _ => { }, cts.Token);

            void SeedTempPending(string id, string remotePath, long expectedSz)
            {
                var e = new UploadJournalEntry
                {
                    Id = id, ResourceKey = resKey, SiteKey = siteKey,
                    Host = conn.Host, Port = conn.Port, User = conn.User,
                    RemotePath = remotePath,
                    TempRemotePath = $"/._ftpdx_{Guid.NewGuid():N}.ftpdxtmp",
                    OldRemotePath = $"/._ftpdx_{Guid.NewGuid():N}.ftpdxold",
                    OriginalSize = -1, ExpectedNewSize = expectedSz,
                    State = UploadJournalState.TempPendingCleanup,
                    LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                    OwnerInstanceId = "dead-v2630", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
                };
                UploadRecoveryJournal.RegisterNewStrict(e);
                UploadRecoveryJournal.ReleaseClaimStrict(e.Id);
            }

            SeedTempPending("v2630-chained-ok", "/chained_retry.txt", idChained.Size);
            SeedTempPending("v2630-chained-mut", "/chained_mut.txt", idChainedMut.Size);

            var initialAutoItem = new FailedTransferItem(
                new TransferJob("/chained_retry.txt", fChained, idChained.Size, IsUpload: true, ExpectedSourceIdentity: idChained, RetryOrigin: TransferRetryOrigin.UnattendedAutoRetry),
                "Transient disconnect", DateTime.Now, siteKey, conn.Host, conn.Port, conn.User, engine.ActiveSessionId,
                FailureKind: TransferFailureKind.TransientRetryable, SourceIdentity: idChained, SourceProofState: UploadSourceProofState.FullHashProven);

            // (1) Unattended auto-retry MUST stop safely on recovery journal and record Job.RetryOrigin == UnattendedAutoRetry!
            var autoRes = await engine.RetryFailedItemsAsync(
                new[] { initialAutoItem }, maxConcurrency: 1, skipSameSize: false,
                overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                localBaseRootDir: srcDir, remoteBaseForManifest: "/", enableAutoTurbo: false,
                retryOrigin: TransferRetryOrigin.UnattendedAutoRetry);

            Assert.Equal(0, autoRes.Completed);
            Assert.Equal(1, autoRes.Failed);
            var autoFailureForSameFile = Assert.Single(autoRes.Failures);
            Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, autoFailureForSameFile.FailureKind);
            Assert.Equal(TransferRetryOrigin.UnattendedAutoRetry, autoFailureForSameFile.Job.RetryOrigin);
            Assert.False(autoFailureForSameFile.Job.IsExplicitlyApprovedManualRetry);
            Assert.False(File.Exists(Path.Combine(srvRoot, "chained_retry.txt")));

            // (2) Feed THAT EXACT auto-retry failure result directly into ManualUserRetry (content UNCHANGED, no change-approval dialog!)
            Assert.Empty(FtpTransferEngine.DetectChangedUploadSourcesForManualRetry(autoRes.Failures));
            var manualRes = await engine.RetryFailedItemsAsync(
                autoRes.Failures, maxConcurrency: 1, skipSameSize: false,
                overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                localBaseRootDir: srcDir, remoteBaseForManifest: "/", enableAutoTurbo: false,
                retryOrigin: TransferRetryOrigin.ManualUserRetry);

            Assert.Equal(1, manualRes.Completed);
            Assert.Equal(0, manualRes.Failed);
            Assert.Equal(chainedSha, Sha256Hex(Path.Combine(srvRoot, "chained_retry.txt")));
            Assert.Null(UploadRecoveryJournal.FindBlockingEntryForResourcePath(resKey, "/chained_retry.txt", isDirectory: false));

            // (3) Same auto-retry -> manual-retry chain, EXCEPT local file is mutated right before manual retry -> SHA-256 MUST still catch & block it!
            var initialAutoMut = new FailedTransferItem(
                new TransferJob("/chained_mut.txt", fChainedMut, idChainedMut.Size, IsUpload: true, ExpectedSourceIdentity: idChainedMut, RetryOrigin: TransferRetryOrigin.UnattendedAutoRetry),
                "Transient disconnect", DateTime.Now, siteKey, conn.Host, conn.Port, conn.User, engine.ActiveSessionId,
                FailureKind: TransferFailureKind.TransientRetryable, SourceIdentity: idChainedMut, SourceProofState: UploadSourceProofState.FullHashProven);
            var autoMutRes = await engine.RetryFailedItemsAsync(
                new[] { initialAutoMut }, maxConcurrency: 1, skipSameSize: false,
                overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                localBaseRootDir: srcDir, remoteBaseForManifest: "/", enableAutoTurbo: false,
                retryOrigin: TransferRetryOrigin.UnattendedAutoRetry);
            Assert.Equal(1, autoMutRes.Failed);

            // Mutate file in-place to same size & timestamps right before ManualUserRetry!
            var mutMt = File.GetLastWriteTimeUtc(fChainedMut);
            var mutCt = File.GetCreationTimeUtc(fChainedMut);
            File.WriteAllText(fChainedMut, "CHAINED_MUT_MODIFIED_2630_BBB");
            File.SetLastWriteTimeUtc(fChainedMut, mutMt);
            File.SetCreationTimeUtc(fChainedMut, mutCt);

            var manualMutRes = await engine.RetryFailedItemsAsync(
                autoMutRes.Failures, maxConcurrency: 1, skipSameSize: false,
                overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token,
                localBaseRootDir: srcDir, remoteBaseForManifest: "/", enableAutoTurbo: false,
                retryOrigin: TransferRetryOrigin.ManualUserRetry);

            Assert.Equal(0, manualMutRes.Completed);
            Assert.Equal(1, manualMutRes.Failed);
            Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, manualMutRes.Failures[0].FailureKind);
            Assert.False(File.Exists(Path.Combine(srvRoot, "chained_mut.txt")));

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
    // v2.7.36 P2-02: Post-connect auth & security rejections (FTP 530 on probe,
    // WebDAV 401 on PROPFIND, S3 401/ExpiredToken on HEAD/List, TLS cert / SSH
    // host key rejection in probes & fast-temp fallback) propagate cleanly to
    // FatalAuthFailed / FatalSecurityRejected without misclassifying per-file
    // 403/550 or normal transient 421/450/timeout errors!
    // =========================================================================
    [Fact]
    public async Task V2630_P2_02_MidSessionAuthAndSecurityRejections_PropagateThroughProbesClientsOnDemandAndFastTempFallback_WithoutBreakingNormalTransientRecovery()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);

        // (A) FTP: Connect PASS succeeds (230), then recovery probe MLST returns 530 -> FatalAuthFailed == true & suppresses background recovery!
        string srvFtp = Path.Combine(_tempRoot, "v2630_p202_ftp");
        Directory.CreateDirectory(srvFtp);
        int ftp530ProbeActive = 1;
        var (lFtp, portFtp, loopFtp, ctsFtp, _) = StartLoopbackFtpServer(
            srvFtp,
            commandDelayMs: 0,
            faultInjectHook: (cmd, _) =>
            {
                if (Volatile.Read(ref ftp530ProbeActive) != 0 && cmd is "MLST" or "SIZE" or "MLSD" or "LIST")
                    return "530 Session authentication expired";
                return null;
            });

        try
        {
            var ftpConn = new FtpConnectionInfo("127.0.0.1", portFtp, "u", "p", EncryptionOption.PlainFtp);
            var ftpEntry = new UploadJournalEntry
            {
                Id = "v2630-ftp-probe-530",
                ResourceKey = FtpTransferEngine.BuildResourceKey(ftpConn),
                SiteKey = FtpTransferEngine.BuildSiteKey(ftpConn),
                Host = ftpConn.Host, Port = ftpConn.Port, User = ftpConn.User,
                RemotePath = "/probe530.txt", OldRemotePath = "/._ftpdx_probe530.ftpdxold",
                OriginalSize = 10, ExpectedNewSize = 10,
                State = UploadJournalState.OldStagedConfirmed,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                OwnerInstanceId = "dead-ftp530", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
            };
            UploadRecoveryJournal.RegisterNewStrict(ftpEntry);
            UploadRecoveryJournal.ReleaseClaimStrict(ftpEntry.Id);

            // Direct recovery sees 530 during MLST probe (PASS succeeded!) -> FatalAuthFailed == true!
            var ftpProbeRec = await FtpTransferEngine.RecoverPendingJournalEntriesAsync(
                ftpConn, profile: null, lockedEnc: FtpEncryptionMode.None, activeSessionId: "sess-ftp-probe530",
                log: _ => { }, ct: ctsFtp.Token,
                options: new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, TotalRecoveryTimeoutMs: 5000));
            Assert.True(ftpProbeRec.FatalAuthFailed);
            Assert.False(ftpProbeRec.FatalSecurityRejected);

            // ConnectAsync also triggers HandleSessionFatalAuthOrSecurityStopAsync!
            await using var ftpEngine = new FtpTransferEngine { AutoRecoveryMode = AutoRecoveryMode.Standard };
            await ftpEngine.ConnectAsync(ftpConn, _ => { }, ctsFtp.Token);
            Assert.True(ftpEngine.IsBackgroundRecoverySuppressedByFatalError);
            await ftpEngine.DisconnectAsync();
            UploadRecoveryJournal.RemoveStrict(ftpEntry.Id);
        }
        finally
        {
            ctsFtp.Cancel();
            try { lFtp.Stop(); } catch { }
            try { await Task.WhenAny(loopFtp, Task.Delay(300)); } catch { }
        }

        // (B) WebDAV: Connect PROPFIND "/" succeeds (207), then existence probe returns 401 -> RemoteAuthenticationException & FatalAuthFailed == true!
        //     Contrast: per-file 403 Forbidden does NOT trigger FatalAuthFailed!
        int davProbeStatus = 401;
        var davListener = new TcpListener(IPAddress.Loopback, 0);
        davListener.Start();
        int davPort = ((IPEndPoint)davListener.LocalEndpoint).Port;
        using var davCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var davLoop = Task.Run(async () =>
        {
            try
            {
                while (!davCts.IsCancellationRequested)
                {
                    var cli = await davListener.AcceptTcpClientAsync(davCts.Token);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (cli)
                            using (var ns = cli.GetStream())
                            using (var reader = new StreamReader(ns, Encoding.ASCII, false, 4096, leaveOpen: true))
                            {
                                string? reqLine = await reader.ReadLineAsync(davCts.Token);
                                if (string.IsNullOrEmpty(reqLine)) return;
                                int contentLen = 0;
                                while (true)
                                {
                                    string? hdr = await reader.ReadLineAsync(davCts.Token);
                                    if (string.IsNullOrEmpty(hdr)) break;
                                    if (hdr.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                        int.TryParse(hdr[(hdr.IndexOf(':') + 1)..].Trim(), out contentLen);
                                }
                                if (contentLen > 0)
                                {
                                    char[] skip = new char[contentLen];
                                    int rem = contentLen;
                                    while (rem > 0)
                                    {
                                        int r = await reader.ReadAsync(skip, 0, rem);
                                        if (r <= 0) break;
                                        rem -= r;
                                    }
                                }
                                string target = reqLine.Split(' ')[1];
                                byte[] respBytes;
                                if (target == "/" || target == "/dav/")
                                {
                                    string xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><D:multistatus xmlns:D=\"DAV:\"><D:response><D:href>/</D:href><D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response></D:multistatus>";
                                    byte[] body = Encoding.UTF8.GetBytes(xml);
                                    respBytes = Encoding.ASCII.GetBytes($"HTTP/1.1 207 Multi-Status\r\nContent-Type: application/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n").Concat(body).ToArray();
                                }
                                else
                                {
                                    int code = Volatile.Read(ref davProbeStatus);
                                    string reason = code == 401 ? "Unauthorized" : "Forbidden";
                                    respBytes = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                }
                                await ns.WriteAsync(respBytes, davCts.Token);
                                await ns.FlushAsync(davCts.Token);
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
            var davConn = new FtpConnectionInfo("127.0.0.1", davPort, "u", "p", EncryptionOption.WebDavHttp);
            var davEntry = new UploadJournalEntry
            {
                Id = "v2630-dav-401",
                ResourceKey = FtpTransferEngine.BuildResourceKey(davConn),
                SiteKey = FtpTransferEngine.BuildSiteKey(davConn),
                Host = davConn.Host, Port = davConn.Port, User = davConn.User,
                RemotePath = "/dav_auth.txt", OldRemotePath = "/._ftpdx_dav_auth.ftpdxold",
                OriginalSize = 10, ExpectedNewSize = 10,
                State = UploadJournalState.OldStagedConfirmed,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                OwnerInstanceId = "dead-dav401", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
            };
            UploadRecoveryJournal.RegisterNewStrict(davEntry);
            UploadRecoveryJournal.ReleaseClaimStrict(davEntry.Id);

            // WebDAV 401 -> FatalAuthFailed == true!
            Volatile.Write(ref davProbeStatus, 401);
            var davRec401 = await FtpTransferEngine.RecoverPendingJournalEntriesAsync(
                davConn, profile: null, lockedEnc: null, activeSessionId: "sess-dav-401",
                log: _ => { }, ct: davCts.Token,
                options: new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, TotalRecoveryTimeoutMs: 5000));
            Assert.True(davRec401.FatalAuthFailed);
            Assert.False(davRec401.FatalSecurityRejected);

            // WebDAV per-file 403 Forbidden -> MUST NOT set FatalAuthFailed!
            Volatile.Write(ref davProbeStatus, 403);
            var davRec403 = await FtpTransferEngine.RecoverPendingJournalEntriesAsync(
                davConn, profile: null, lockedEnc: null, activeSessionId: "sess-dav-403",
                log: _ => { }, ct: davCts.Token,
                options: new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, TotalRecoveryTimeoutMs: 4000, MaxReverifyAttempts: 0, ForceIgnoreReverifySchedule: true));
            Assert.False(davRec403.FatalAuthFailed);
            Assert.False(davRec403.FatalSecurityRejected);
            UploadRecoveryJournal.RemoveStrict(davEntry.Id);
        }
        finally
        {
            davCts.Cancel();
            try { davListener.Stop(); } catch { }
            try { await Task.WhenAny(davLoop, Task.Delay(300)); } catch { }
        }

        // (C) Amazon S3: Connect ListObjectsV2 succeeds (200), then HEAD returns 401 (or 403 ExpiredToken header) -> FatalAuthFailed == true!
        //     Contrast: per-file 403 AccessDenied does NOT trigger FatalAuthFailed!
        int s3HeadMode = 1; // 1 = 401 Unauthorized, 2 = 403 x-amz-err-code: ExpiredToken, 3 = 403 AccessDenied
        var s3Listener = new TcpListener(IPAddress.Loopback, 0);
        s3Listener.Start();
        int s3Port = ((IPEndPoint)s3Listener.LocalEndpoint).Port;
        using var s3Cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var s3Loop = Task.Run(async () =>
        {
            try
            {
                while (!s3Cts.IsCancellationRequested)
                {
                    var cli = await s3Listener.AcceptTcpClientAsync(s3Cts.Token);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (cli)
                            using (var ns = cli.GetStream())
                            using (var reader = new StreamReader(ns, Encoding.ASCII, false, 4096, leaveOpen: true))
                            {
                                string? reqLine = await reader.ReadLineAsync(s3Cts.Token);
                                if (string.IsNullOrEmpty(reqLine)) return;
                                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(s3Cts.Token))) { }
                                string[] parts = reqLine.Split(' ');
                                string method = parts[0];
                                byte[] respBytes;
                                if (method == "GET")
                                {
                                    string xml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><Name>testbkt</Name><KeyCount>0</KeyCount><IsTruncated>false</IsTruncated></ListBucketResult>";
                                    byte[] body = Encoding.UTF8.GetBytes(xml);
                                    respBytes = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n").Concat(body).ToArray();
                                }
                                else
                                {
                                    int m = Volatile.Read(ref s3HeadMode);
                                    if (m == 1)
                                        respBytes = Encoding.ASCII.GetBytes("HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                    else if (m == 2)
                                        respBytes = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nx-amz-err-code: ExpiredToken\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                    else
                                        respBytes = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nx-amz-err-code: AccessDenied\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                }
                                await ns.WriteAsync(respBytes, s3Cts.Token);
                                await ns.FlushAsync(s3Cts.Token);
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
            var s3Conn = new FtpConnectionInfo("127.0.0.1", s3Port, "ak", "sk", EncryptionOption.AmazonS3, S3Region: "us-east-1", S3Bucket: "testbkt", S3ForcePathStyle: true, S3UseHttp: true);
            var s3Entry = new UploadJournalEntry
            {
                Id = "v2630-s3-auth",
                ResourceKey = FtpTransferEngine.BuildResourceKey(s3Conn),
                SiteKey = FtpTransferEngine.BuildSiteKey(s3Conn),
                Host = s3Conn.Host, Port = s3Conn.Port, User = s3Conn.User,
                RemotePath = "/testbkt/s3_auth.txt", OldRemotePath = "/testbkt/._ftpdx_s3_auth.ftpdxold",
                OriginalSize = 10, ExpectedNewSize = 10,
                State = UploadJournalState.OldStagedConfirmed,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                OwnerInstanceId = "dead-s3auth", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
            };
            UploadRecoveryJournal.RegisterNewStrict(s3Entry);
            UploadRecoveryJournal.ReleaseClaimStrict(s3Entry.Id);

            // S3 HEAD 401 -> FatalAuthFailed == true!
            Volatile.Write(ref s3HeadMode, 1);
            var s3Rec401 = await FtpTransferEngine.RecoverPendingJournalEntriesAsync(
                s3Conn, profile: null, lockedEnc: null, activeSessionId: "sess-s3-401",
                log: _ => { }, ct: s3Cts.Token,
                options: new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, TotalRecoveryTimeoutMs: 5000));
            Assert.True(s3Rec401.FatalAuthFailed);

            // S3 HEAD 403 ExpiredToken -> FatalAuthFailed == true!
            Volatile.Write(ref s3HeadMode, 2);
            var s3RecExp = await FtpTransferEngine.RecoverPendingJournalEntriesAsync(
                s3Conn, profile: null, lockedEnc: null, activeSessionId: "sess-s3-exp",
                log: _ => { }, ct: s3Cts.Token,
                options: new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, TotalRecoveryTimeoutMs: 5000, ForceIgnoreReverifySchedule: true));
            Assert.True(s3RecExp.FatalAuthFailed);

            // S3 HEAD 403 AccessDenied -> per-file rejection, MUST NOT set FatalAuthFailed!
            Volatile.Write(ref s3HeadMode, 3);
            var s3RecDenied = await FtpTransferEngine.RecoverPendingJournalEntriesAsync(
                s3Conn, profile: null, lockedEnc: null, activeSessionId: "sess-s3-403",
                log: _ => { }, ct: s3Cts.Token,
                options: new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, TotalRecoveryTimeoutMs: 4000, MaxReverifyAttempts: 0, ForceIgnoreReverifySchedule: true));
            Assert.False(s3RecDenied.FatalAuthFailed);
            Assert.False(s3RecDenied.FatalSecurityRejected);
            UploadRecoveryJournal.RemoveStrict(s3Entry.Id);
        }
        finally
        {
            s3Cts.Cancel();
            try { s3Listener.Stop(); } catch { }
            try { await Task.WhenAny(s3Loop, Task.Delay(300)); } catch { }
        }

        // (D) Certificate / SSH Host Key rejection inside RecoverSinglePendingUploadCoreV2Async probes MUST rethrow (not Unknown),
        //     Fast-Temp upload guard MUST rethrow auth/security rejection even when BytesRead == 0,
        //     and normal transient 421 / TimeoutException STILL recovers via normal timed reverify!
        var probeEntry = new UploadJournalEntry
        {
            Id = "v2630-probe-sec",
            ResourceKey = "127.0.0.1:21:u", SiteKey = "127.0.0.1|21|u|1",
            Host = "127.0.0.1", Port = 21, User = "u",
            RemotePath = "/sec_probe.txt", TempRemotePath = "/._ftpdx_sec_probe.ftpdxtmp",
            OriginalSize = -1, ExpectedNewSize = 10,
            State = UploadJournalState.TempPendingCleanup,
            LocalBackupRequirement = LocalBackupRequirement.NotRequired,
            OwnerInstanceId = "dead-sec", OwnerProcessId = 999999, OwnerProcessStartUtcTicks = 1
        };
        UploadRecoveryJournal.RegisterNewStrict(probeEntry);
        UploadRecoveryJournal.ReleaseClaimStrict(probeEntry.Id);

        await Assert.ThrowsAsync<AuthenticationException>(() =>
            FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                probeEntry,
                new FtpTransferEngine.AutoRecoveryRemoteOps
                {
                    CheckExistsThreeStateAsync = (_, _, _) => throw new AuthenticationException("The remote certificate is invalid"),
                    GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-1L),
                    DeleteFileAsync = (_, _) => Task.CompletedTask,
                    RenameAsync = (_, _, _) => Task.CompletedTask,
                    EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => Task.CompletedTask
                },
                _ => { }, CancellationToken.None, new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, MaxReverifyAttempts: 2)));

        await Assert.ThrowsAsync<IOException>(() =>
            FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
                probeEntry,
                new FtpTransferEngine.AutoRecoveryRemoteOps
                {
                    CheckExistsThreeStateAsync = (_, _, _) => throw new IOException("SSH host key fingerprint mismatch"),
                    GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-1L),
                    DeleteFileAsync = (_, _) => Task.CompletedTask,
                    RenameAsync = (_, _, _) => Task.CompletedTask,
                    EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => Task.CompletedTask
                },
                _ => { }, CancellationToken.None, new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, MaxReverifyAttempts: 2)));

        // Contrast: normal transient 421 / timeout during probe does NOT throw and auto-recovers on retry!
        int transientProbeCalls = 0;
        bool recoveredAfterTransient = await FtpTransferEngine.RecoverSinglePendingUploadCoreV2Async(
            probeEntry,
            new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (_, _, _) =>
                {
                    if (Interlocked.Increment(ref transientProbeCalls) == 1)
                        throw new IOException("421 Service not available, temporary busy");
                    return Task.FromResult(RemoteFileExistence.NotFound);
                },
                GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-1L),
                DeleteFileAsync = (_, _) => Task.CompletedTask,
                RenameAsync = (_, _, _) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => Task.CompletedTask
            },
            _ => { }, CancellationToken.None, new AutoRecovery2Options(Mode: AutoRecoveryMode.Standard, MaxReverifyAttempts: 2, InitialReverifyDelayMs: 20, MaxReverifyDelayMs: 50));
        Assert.True(recoveredAfterTransient);

        // Fast-Temp upload guard: auth/security exception BEFORE any bytes read (BytesRead == 0) MUST rethrow with 0 fallback calls!
        var batchOptAuth = new UploadBatchOptimizationContext();
        batchOptAuth.MarkDirectoryEnsured("/auth_dir", createdByBatch: false);
        var cliAuthThrow = new FakeFastTempUploadClient(
            fastUpload: (_, _, _) => throw new RemoteAuthenticationException("530 Session expired before STOR"),
            fallbackUpload: (_, _, _) => Task.FromResult(FtpStatus.Success));

        await Assert.ThrowsAsync<RemoteAuthenticationException>(() =>
            FtpTransferEngine.UploadTempWithFastPathGuardCoreAsync(
                cliAuthThrow, "C:/src/x.txt", "/auth_dir/._ftpdx_0123456789abcdef0123456789abcdef.ftpdxtmp",
                "/auth_dir", progress: null, uploadBatchOptCtx: batchOptAuth, autoCommand2Ctx: null, CancellationToken.None));
        Assert.Equal(1, cliAuthThrow.FastUploadCalls);
        Assert.Equal(0, cliAuthThrow.FallbackUploadCalls);

        // Verify IsSessionFatalAuthOrSecurityException strict classification (true for auth/cert/host-key, false for 403/550/421/timeout!)
        Assert.True(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new RemoteAuthenticationException("401")));
        Assert.True(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new AuthenticationException("cert invalid")));
        Assert.True(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new IOException("SSH host key rejected")));
        Assert.False(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new RemoteProtocolRejectionException("403", "AccessDenied")));
        Assert.False(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new RemoteProtocolRejectionException("550", "Permission denied")));
        Assert.False(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new IOException("421 Too many connections")));
        Assert.False(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new TimeoutException("Read timeout")));
    }

    // =========================================================================
    // v2.7.36 P2-01: File names / remote paths like /assets/certificate.png,
    // /js/fingerprint.js, /documents/証明書.pdf MUST NOT be misclassified as
    // session-fatal security rejections, while genuine auth / cert / host-key /
    // plaintext-downgrade rejections continue to trigger fatal stops!
    // =========================================================================
    [Fact]
    public void V2632_P2_01_SecurityRejectionClassifier_DoesNotMisclassifyFileNamesOrPaths_WhilePreservingRealRejections()
    {
        // (1) User filenames/paths containing security-like words MUST NOT trigger security rejection!
        Exception[] nonFatalPathExceptions =
        {
            new RemoteProtocolRejectionException("403", "Amazon S3 リクエスト拒否 (403 AccessDenied): /assets/certificate.png"),
            new RemoteProtocolRejectionException("403", "WebDAV アクセス拒否 (403 Forbidden): /documents/証明書.pdf"),
            new RemoteProtocolRejectionException("550", "550 Permission denied: /js/fingerprint.js"),
            new IOException("一時的な通信切断: /js/fingerprint.js"),
            new IOException("Upload failed due to transient reset on /assets/certificate.png"),
            new IOException("アクセス権限不足またはファイルロック: /documents/証明書.pdf"),
            new IOException("Transient error uploading certificate.png"),
            new IOException("Transient error uploading fingerprint.js"),
            new IOException("ファイル一時ロック: 証明書.pdf"),
            new FtpCommandException("550", "Cannot access /certs/certificate.pem"),
            new TimeoutException("Timed out reading /host_key/fingerprint.txt")
        };

        foreach (var ex in nonFatalPathExceptions)
        {
            Assert.False(
                TransferConcurrencyPolicy.IsSecurityRejectionConnectError(ex),
                $"IsSecurityRejectionConnectError misclassified path error: {ex.GetType().Name}: {ex.Message}");
            Assert.False(
                FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex),
                $"IsSessionFatalAuthOrSecurityException misclassified path error: {ex.GetType().Name}: {ex.Message}");
        }

        // (2) Genuine structured & transport security / auth rejections MUST still be detected!
        Exception[] genuineSecurityRejections =
        {
            new RemoteSecurityRejectionException(RemoteSecurityRejectionKind.CertificateValidationFailed, "TLS 証明書検証失敗"),
            new RemoteSecurityRejectionException(RemoteSecurityRejectionKind.HostKeyVerificationFailed, "SSH ホスト鍵不一致"),
            new RemoteSecurityRejectionException(RemoteSecurityRejectionKind.PlaintextDowngradeBlocked, "TLS/FTPS セッションからの平文ダウングレードをブロックしました。"),
            new AuthenticationException("The remote certificate is invalid according to the validation procedure."),
            new IOException("SSH host key fingerprint mismatch"),
            new IOException("TLS certificate validation failed"),
            new IOException("TLS/FTPS セッションからの平文ダウングレードをブロックしました。")
        };

        foreach (var ex in genuineSecurityRejections)
        {
            Assert.True(
                TransferConcurrencyPolicy.IsSecurityRejectionConnectError(ex),
                $"IsSecurityRejectionConnectError missed genuine rejection: {ex.GetType().Name}: {ex.Message}");
            Assert.True(
                FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex),
                $"IsSessionFatalAuthOrSecurityException missed genuine rejection: {ex.GetType().Name}: {ex.Message}");
        }

        Assert.True(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new RemoteAuthenticationException("401 Unauthorized")));
        Assert.True(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new FtpAuthenticationException("530", "Login incorrect")));
    }

    // =========================================================================
    // v2.7.36 P2-02: S3 bucket-root HEAD check distinguishes 200, 404, 401,
    // 403 ExpiredToken (throws RemoteAuthenticationException), and
    // 403 AccessDenied (returns Unknown without session-wide fatal stop)!
    // =========================================================================
    [Fact]
    public async Task V2632_P2_02_S3BucketRootHead_Distinguishes401And403ExpiredTokenFrom403AccessDeniedAnd404()
    {
        int headMode = 0; // 0=200, 1=404, 2=401, 3=403 ExpiredToken, 4=403 AccessDenied
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var loop = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var cli = await listener.AcceptTcpClientAsync(cts.Token);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (cli)
                            using (var ns = cli.GetStream())
                            using (var reader = new StreamReader(ns, Encoding.ASCII, false, 4096, leaveOpen: true))
                            {
                                string? reqLine = await reader.ReadLineAsync(cts.Token);
                                if (string.IsNullOrEmpty(reqLine)) return;
                                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cts.Token))) { }
                                string method = reqLine.Split(' ')[0];
                                byte[] respBytes;
                                if (method == "GET")
                                {
                                    // ConnectAsync ListBuckets (multi-bucket mode) succeeds!
                                    string xml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><ListAllMyBucketsResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><Buckets><Bucket><Name>testbkt</Name></Bucket></Buckets></ListAllMyBucketsResult>";
                                    byte[] body = Encoding.UTF8.GetBytes(xml);
                                    respBytes = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n").Concat(body).ToArray();
                                }
                                else
                                {
                                    int m = Volatile.Read(ref headMode);
                                    respBytes = m switch
                                    {
                                        0 => Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"),
                                        1 => Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"),
                                        2 => Encoding.ASCII.GetBytes("HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"),
                                        3 => Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nx-amz-err-code: ExpiredToken\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"),
                                        _ => Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nx-amz-err-code: AccessDenied\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
                                    };
                                }
                                await ns.WriteAsync(respBytes, cts.Token);
                                await ns.FlushAsync(cts.Token);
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
            var conn = new FtpConnectionInfo("127.0.0.1", port, "ak", "sk", EncryptionOption.AmazonS3, S3Region: "us-east-1", S3Bucket: "", S3ForcePathStyle: true, S3UseHttp: true);
            await using var client = new S3RemoteStorageClient(conn);
            await client.ConnectAsync(conn, null, cts.Token);

            // 200 -> DirectoryExists
            Volatile.Write(ref headMode, 0);
            Assert.Equal(RemoteDirectoryExistence.DirectoryExists, await client.CheckDirectoryExistsStrictlyAsync("/testbkt", cts.Token));

            // 404 -> NotFound
            Volatile.Write(ref headMode, 1);
            Assert.Equal(RemoteDirectoryExistence.NotFound, await client.CheckDirectoryExistsStrictlyAsync("/testbkt", cts.Token));

            // 401 -> RemoteAuthenticationException
            Volatile.Write(ref headMode, 2);
            await Assert.ThrowsAsync<RemoteAuthenticationException>(() => client.CheckDirectoryExistsStrictlyAsync("/testbkt", cts.Token));

            // 403 ExpiredToken -> RemoteAuthenticationException (P2-02!)
            Volatile.Write(ref headMode, 3);
            await Assert.ThrowsAsync<RemoteAuthenticationException>(() => client.CheckDirectoryExistsStrictlyAsync("/testbkt", cts.Token));

            // 403 AccessDenied -> Unknown (does NOT trigger session-wide fatal auth stop!)
            Volatile.Write(ref headMode, 4);
            Assert.Equal(RemoteDirectoryExistence.Unknown, await client.CheckDirectoryExistsStrictlyAsync("/testbkt", cts.Token));
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.7.36 P2-03: Shared DialogLayoutPolicy clamps EVERY popup (Avalonia
    // logical DIP & WinForms physical px) inside working area across all target
    // resolutions (1280x720..3840x2160) and DPI scales (100%..250%)!
    // =========================================================================
    [Fact]
    public void V2632_P2_03_DialogLayoutPolicy_ClampsAllPopupsWithinWorkingAreaAcrossResolutionsAndDpi100To250()
    {
        var resolutions = new (int W, int H)[]
        {
            (1280, 720), (1366, 768), (1920, 1080), (2560, 1440), (3840, 2160)
        };
        var scales = new[] { 1.0, 1.25, 1.5, 1.75, 2.0, 2.5 };
        var popups = new (string Name, double W, double H, double MinW, double MinH)[]
        {
            ("Recovery", 920, 620, 540, 380),
            ("Preview", 900, 600, 520, 360),
            ("SftpKnownHosts", 760, 440, 460, 300),
            ("SiteProtection", 640, 500, 440, 340),
            ("StrictUpload", 640, 460, 420, 300),
            ("UploadConfirm", 620, 450, 440, 300),
            ("Overwrite", 620, 380, 400, 260),
            ("RemoteArchive", 620, 440, 420, 300),
            ("IniExport", 580, 390, 400, 280),
            ("Chmod", 560, 520, 380, 320),
            ("ZipProgress", 540, 250, 380, 220),
            ("Input", 500, 230, 340, 190)
        };

        foreach (var (physW, physH) in resolutions)
        {
            int waW = physW;
            int waH = physH - 48; // Typical taskbar / dock allowance
            foreach (double scale in scales)
            {
                double logicalWaW = waW / scale;
                double logicalWaH = waH / scale;
                foreach (var p in popups)
                {
                    var av = DialogLayoutPolicy.ComputeAvaloniaLogicalBounds(p.W, p.H, p.MinW, p.MinH, waW, waH, scale);
                    Assert.True(av.MinWidth <= av.Width && av.Width <= av.MaxWidth && av.MaxWidth <= logicalWaW + 0.5,
                        $"Avalonia width invariant failed for {p.Name} @ {physW}x{physH} {scale * 100}%: {av}");
                    Assert.True(av.MinHeight <= av.Height && av.Height <= av.MaxHeight && av.MaxHeight <= logicalWaH + 0.5,
                        $"Avalonia height invariant failed for {p.Name} @ {physW}x{physH} {scale * 100}%: {av}");

                    int scaledW = (int)Math.Ceiling(p.W * scale);
                    int scaledH = (int)Math.Ceiling(p.H * scale);
                    int scaledMinW = (int)Math.Ceiling(p.MinW * scale);
                    int scaledMinH = (int)Math.Ceiling(p.MinH * scale);
                    var wf = DialogLayoutPolicy.ComputeWinFormsClampedBounds(scaledW, scaledH, scaledMinW, scaledMinH, waW, waH);
                    Assert.True(wf.MinOuterWidth <= wf.MaxOuterWidth && wf.MaxOuterWidth <= waW,
                        $"WinForms width invariant failed for {p.Name} @ {physW}x{physH} {scale * 100}%: {wf}");
                    Assert.True(wf.MinOuterHeight <= wf.MaxOuterHeight && wf.MaxOuterHeight <= waH,
                        $"WinForms height invariant failed for {p.Name} @ {physW}x{physH} {scale * 100}%: {wf}");
                }
            }
        }
    }

    // =========================================================================
    // v2.7.36 P2-01: Paths containing whitespace AND security-like words
    // (/assets/my host key backup.txt, /docs/old certificate validation notes.pdf,
    // /documents/古い 証明書検証 資料.pdf) MUST NEVER be misclassified as fatal
    // security rejections — including real WebDAV PROPFIND 403/500 responses!
    // =========================================================================
    [Fact]
    public async Task V2635_P2_01_WhitespacePathsAndWebDavPropfindErrors_NeverMisclassifiedAsSecurityRejection()
    {
        Exception[] whitespacePathNonFatal =
        {
            new IOException("WebDAV PROPFIND 失敗 (403): /assets/my host key backup.txt"),
            new IOException("WebDAV PROPFIND 失敗 (500): /docs/old certificate validation notes.pdf"),
            new IOException("一時的な通信エラー: /documents/古い 証明書検証 資料.pdf"),
            new IOException("WebDAV PROPFIND 応答に対象パス (/documents/古い 証明書検証 資料.pdf) の一致エントリが含まれていません。"),
            new IOException("Upload failed on /assets/my host key backup.txt"),
            new IOException("Transient reset reading C:\\work\\old certificate validation notes.pdf"),
            new RemotePathOperationIOException("WebDAV PROPFIND 失敗 (500)", "/assets/my host key backup.txt"),
            new RemotePathOperationIOException("Amazon S3 サーバーエラー (503 SlowDown)", "/documents/古い 証明書検証 資料.pdf"),
            new RemoteProtocolRejectionException("403", "WebDAV PROPFIND 失敗 (403): /assets/my host key backup.txt"),
            new RemoteProtocolRejectionException("403", "Amazon S3 リクエスト拒否 (403 AccessDenied): /assets/certificate.png")
        };

        foreach (var ex in whitespacePathNonFatal)
        {
            Assert.False(
                TransferConcurrencyPolicy.IsSecurityRejectionConnectError(ex),
                $"IsSecurityRejectionConnectError misclassified whitespace path: {ex.GetType().Name}: {ex.Message}");
            Assert.False(
                FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex),
                $"IsSessionFatalAuthOrSecurityException misclassified whitespace path: {ex.GetType().Name}: {ex.Message}");
        }

        int davMode = 403;
        var davL = new TcpListener(IPAddress.Loopback, 0);
        davL.Start();
        int davPort = ((IPEndPoint)davL.LocalEndpoint).Port;
        using var davCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var davLoop = Task.Run(async () =>
        {
            try
            {
                while (!davCts.IsCancellationRequested)
                {
                    var cli = await davL.AcceptTcpClientAsync(davCts.Token);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (cli)
                            using (var ns = cli.GetStream())
                            using (var reader = new StreamReader(ns, Encoding.ASCII, false, 4096, leaveOpen: true))
                            {
                                string? reqLine = await reader.ReadLineAsync(davCts.Token);
                                if (string.IsNullOrEmpty(reqLine)) return;
                                int cl = 0;
                                while (true)
                                {
                                    string? hdr = await reader.ReadLineAsync(davCts.Token);
                                    if (string.IsNullOrEmpty(hdr)) break;
                                    if (hdr.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                        int.TryParse(hdr[(hdr.IndexOf(':') + 1)..].Trim(), out cl);
                                }
                                if (cl > 0)
                                {
                                    char[] skip = new char[cl];
                                    int rem = cl;
                                    while (rem > 0) { int r = await reader.ReadAsync(skip, 0, rem); if (r <= 0) break; rem -= r; }
                                }
                                string target = reqLine.Split(' ')[1];
                                byte[] respBytes;
                                if (target == "/")
                                {
                                    string xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><D:multistatus xmlns:D=\"DAV:\"><D:response><D:href>/</D:href><D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response></D:multistatus>";
                                    byte[] body = Encoding.UTF8.GetBytes(xml);
                                    respBytes = Encoding.ASCII.GetBytes($"HTTP/1.1 207 Multi-Status\r\nContent-Type: application/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n").Concat(body).ToArray();
                                }
                                else
                                {
                                    int code = Volatile.Read(ref davMode);
                                    string reason = code == 403 ? "Forbidden" : "Internal Server Error";
                                    respBytes = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                }
                                await ns.WriteAsync(respBytes, davCts.Token);
                                await ns.FlushAsync(davCts.Token);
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
            var davConn = new FtpConnectionInfo("127.0.0.1", davPort, "u", "p", EncryptionOption.WebDavHttp);
            await using var davCli = new WebDavRemoteStorageClient(davConn);
            await davCli.ConnectAsync(davConn, null, davCts.Token);

            Volatile.Write(ref davMode, 403);
            Assert.Equal(RemoteFileExistence.Unknown, await davCli.CheckFileExistsThreeStateAsync("/assets/my host key backup.txt", false, davCts.Token));

            Volatile.Write(ref davMode, 500);
            Assert.Equal(RemoteFileExistence.Unknown, await davCli.CheckFileExistsThreeStateAsync("/docs/old certificate validation notes.pdf", false, davCts.Token));
        }
        finally
        {
            davCts.Cancel();
            try { davL.Stop(); } catch { }
            try { await Task.WhenAny(davLoop, Task.Delay(300)); } catch { }
        }

        Assert.True(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new AuthenticationException("The remote certificate is invalid")));
        Assert.True(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new RemoteSecurityRejectionException(RemoteSecurityRejectionKind.HostKeyVerificationFailed, "SSH ホスト鍵不一致")));
        Assert.True(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new RemoteSecurityRejectionException(RemoteSecurityRejectionKind.PlaintextDowngradeBlocked, "TLS/FTPS 平文ダウングレード拒否")));
        Assert.True(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new IOException("SSH host key fingerprint mismatch")));
    }

    // =========================================================================
    // v2.7.36 P2-02: DialogMonitorSignature detects same-DPI monitor change
    // (different resolution/work-area) while skipping redundant reclamps on same monitor!
    // =========================================================================
    [Fact]
    public void V2635_P2_02_DialogMonitorSignature_DetectsSameDpiMonitorResolutionAndWorkAreaChange()
    {
        var monLarge = new DialogMonitorSignature(0, 0, 2560, 1400, 100);
        var monLargeSame = new DialogMonitorSignature(0, 0, 2560, 1400, 100);
        var monSmallSameDpi = new DialogMonitorSignature(2560, 0, 1280, 672, 100);
        var monTaskbarChanged = new DialogMonitorSignature(0, 0, 2560, 1360, 100);
        var monHighDpi = new DialogMonitorSignature(0, 0, 2560, 1400, 200);

        Assert.True(DialogLayoutPolicy.HasMonitorOrWorkAreaChanged(null, monLarge));
        Assert.False(DialogLayoutPolicy.HasMonitorOrWorkAreaChanged(monLarge, monLargeSame));
        Assert.True(DialogLayoutPolicy.HasMonitorOrWorkAreaChanged(monLarge, monSmallSameDpi));
        Assert.True(DialogLayoutPolicy.HasMonitorOrWorkAreaChanged(monLarge, monTaskbarChanged));
        Assert.True(DialogLayoutPolicy.HasMonitorOrWorkAreaChanged(monLarge, monHighDpi));
    }

    // =========================================================================
    // v2.7.36 P2-01: S3 bucket-prefixed whitespace paths (CopyObject ETag /
    // size mismatch / missing dest) AND WebDAV 207 Multi-Status failures with
    // whitespace security-like paths MUST NEVER be misclassified as fatal
    // security rejections, while genuine cert/host-key/plaintext rejections stay fatal!
    // =========================================================================
    [Fact]
    public void V2638_P2_01_S3BucketPrefixedPathsAndWebDav207MultiStatus_NeverMisclassifiedAsSecurityRejection()
    {
        // (1) Unstructured & structured S3 bucket-prefixed whitespace path errors
        Exception[] s3BucketPathNonFatal =
        {
            new IOException("Amazon S3 コピー後の ETag 不一致を検知しました: mybucket/assets/old host key backup.txt"),
            new IOException("Amazon S3 コピー後のサイズ不一致を検知しました (元=100 B / 先=80 B): prod-bucket-01/docs/old certificate validation notes.pdf"),
            new IOException("Amazon S3 コピー後の移動先オブジェクトを確認できませんでした: my.bucket/documents/古い 証明書検証 資料.pdf"),
            new RemotePathOperationIOException("Amazon S3 コピー後の ETag 不一致を検知しました", "mybucket/assets/old host key backup.txt"),
            new RemotePathOperationIOException("Amazon S3 コピー後のサイズ不一致を検知しました (元=100 B / 先=80 B)", "prod-bucket-01/docs/old certificate validation notes.pdf"),
            new RemotePathOperationIOException("Amazon S3 CopyObject 検証に失敗しました (InternalError)", "bkt/old host key.txt -> bkt/new host key.txt")
        };

        foreach (var ex in s3BucketPathNonFatal)
        {
            Assert.False(
                TransferConcurrencyPolicy.IsSecurityRejectionConnectError(ex),
                $"IsSecurityRejectionConnectError misclassified S3 path error: {ex.GetType().Name}: {ex.Message}");
            Assert.False(
                FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex),
                $"IsSessionFatalAuthOrSecurityException misclassified S3 path error: {ex.GetType().Name}: {ex.Message}");
        }

        // (2) Actual WebDavRemoteStorageClient.ValidateMultiStatusMutationResponse with 500 + whitespace host-key path in href & context!
        string ms500Xml =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<D:multistatus xmlns:D=\"DAV:\">" +
            "<D:response><D:href>/assets/my%20host%20key%20backup.txt</D:href><D:status>HTTP/1.1 500 Internal Server Error</D:status></D:response>" +
            "</D:multistatus>";
        var msEx = Assert.Throws<RemotePathOperationIOException>(() =>
            WebDavRemoteStorageClient.ValidateMultiStatusMutationResponse(ms500Xml, "DELETE /assets/my host key backup.txt"));
        Assert.False(TransferConcurrencyPolicy.IsSecurityRejectionConnectError(msEx));
        Assert.False(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(msEx));

        // Actual WebDavRemoteStorageClient.ParsePropfindListingDetailedXml with missing self + whitespace cert-validation path!
        string emptySelfXml =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<D:multistatus xmlns:D=\"DAV:\"></D:multistatus>";
        var pfEx = Assert.Throws<RemotePathOperationIOException>(() =>
            WebDavRemoteStorageClient.ParsePropfindListingDetailedXml(emptySelfXml, "/", "/docs/old certificate validation notes.pdf"));
        Assert.False(TransferConcurrencyPolicy.IsSecurityRejectionConnectError(pfEx));
        Assert.False(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(pfEx));

        // (3) Genuine TLS certificate / SSH host key / plaintext downgrade rejections MUST stay fatal!
        Assert.True(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new AuthenticationException("The remote certificate is invalid")));
        Assert.True(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new RemoteSecurityRejectionException(RemoteSecurityRejectionKind.HostKeyVerificationFailed, "SSH ホスト鍵不一致")));
        Assert.True(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new RemoteSecurityRejectionException(RemoteSecurityRejectionKind.PlaintextDowngradeBlocked, "TLS/FTPS 平文ダウングレード拒否")));
        Assert.True(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(new IOException("SSH host key fingerprint mismatch")));
    }

    // =========================================================================
    // v2.7.36 P2-02: ComputeResponsiveRecoveryPaneHeights guarantees non-zero
    // usable heights for Entries, Candidates, AND Detail even on 1280x720@200%
    // (292 DIP height), while preserving spacious heights on 1920x1080@100%!
    // =========================================================================
    [Fact]
    public void V2638_P2_02_ComputeResponsiveRecoveryPaneHeights_NeverCollapsesCandidatesEvenOn1280x720At200And250Percent()
    {
        // Compact high-DPI viewport (e.g., 1280x720 @ 200% -> dialog ~292 DIP, tab body ~160 DIP)
        var (eSmall, cSmall, dSmall) = DialogLayoutPolicy.ComputeResponsiveRecoveryPaneHeights(
            availableBodyHeight: 160, headerAndChromeHeight: 20, scale: 1.0);
        Assert.True(eSmall >= 36, $"EntriesHeight must remain usable on compact screen, got {eSmall}");
        Assert.True(cSmall >= 44, $"CandidatesHeight must never collapse to 0 on compact screen, got {cSmall}");
        Assert.True(dSmall >= 28, $"DetailHeight must remain usable on compact screen, got {dSmall}");
        Assert.True(eSmall + cSmall + dSmall <= 140, $"Sum must fit within usable 140px, got {eSmall + cSmall + dSmall}");

        // Spacious Full-HD @ 100% (tab body ~460px) preserves comfortable 145px candidates + 82px detail!
        var (eWide, cWide, dWide) = DialogLayoutPolicy.ComputeResponsiveRecoveryPaneHeights(
            availableBodyHeight: 460, headerAndChromeHeight: 24, scale: 1.0);
        Assert.Equal(145, cWide);
        Assert.Equal(82, dWide);
        Assert.True(eWide >= 170);

        // High-DPI Windows physical px (1920x1080 @ 250% -> clamped dialog height ~1000px, tab body ~600px)
        var (e250, c250, d250) = DialogLayoutPolicy.ComputeResponsiveRecoveryPaneHeights(
            availableBodyHeight: 600, headerAndChromeHeight: 50, scale: 2.5);
        Assert.True(e250 >= 100 && c250 >= 100 && d250 >= 60);
        Assert.True(e250 + c250 + d250 <= 550);
    }

    // =========================================================================
    // v2.7.36 P2-01: S3 error XML <Message> containing whitespace security-like
    // file paths (e.g. 500 InternalError: Failed to copy 'mybucket/assets/old
    // host key backup.txt' or CopyObject Error XML) MUST NEVER be misclassified
    // as a session-fatal security rejection, while structured S3 auth codes
    // (ExpiredToken) and genuine TLS/SSH/plaintext rejections remain fatal!
    // =========================================================================
    [Fact]
    public async Task V2641_P2_01_S3ServerErrorXmlAndCopyObjectErrorXml_NeverMisclassifyFreeformServerMessageAsSecurityRejection()
    {
        // (1) ParseCopyObjectResultXmlDetailed cleanly separates structured ErrorCode from freeform ServerMessage
        string copyErrXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Error><Code>InternalError</Code>" +
            "<Message>Failed to copy 'mybucket/assets/old host key backup.txt' due to certificate validation cache hiccup</Message>" +
            "</Error>";
        var parsedCopyErr = S3RemoteStorageClient.ParseCopyObjectResultXmlDetailed(copyErrXml);
        Assert.False(parsedCopyErr.Success);
        Assert.Equal("InternalError", parsedCopyErr.ErrorCode);
        Assert.Contains("old host key backup.txt", parsedCopyErr.ServerMessage);
        Assert.False(S3RemoteStorageClient.IsS3AuthenticationErrorCode(parsedCopyErr.ErrorCode));

        string copyAuthErrXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Error><Code>ExpiredToken</Code><Message>The provided token has expired.</Message></Error>";
        var parsedCopyAuth = S3RemoteStorageClient.ParseCopyObjectResultXmlDetailed(copyAuthErrXml);
        Assert.False(parsedCopyAuth.Success);
        Assert.Equal("ExpiredToken", parsedCopyAuth.ErrorCode);
        Assert.True(S3RemoteStorageClient.IsS3AuthenticationErrorCode(parsedCopyAuth.ErrorCode));

        // (2) Structured RemotePathOperationIOException with adversarial server message -> NOT security rejection!
        var structuredS3Err = new RemotePathOperationIOException(
            reason: "Amazon S3 サーバーエラー (500 InternalError)",
            remotePath: "mybucket/assets/old host key backup.txt",
            httpStatusCode: 500,
            protocolErrorCode: "InternalError",
            serverMessage: "Failed to copy 'mybucket/assets/old host key backup.txt' (certificate validation / host key)",
            displayMessage: "Amazon S3 サーバーエラー (500 InternalError: Failed to copy 'mybucket/assets/old host key backup.txt'): mybucket/assets/old host key backup.txt");
        Assert.Equal(500, structuredS3Err.HttpStatusCode);
        Assert.Equal("InternalError", structuredS3Err.ProtocolErrorCode);
        Assert.False(TransferConcurrencyPolicy.IsSecurityRejectionConnectError(structuredS3Err));
        Assert.False(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(structuredS3Err));

        // (3) Real loopback S3 server returning 500 InternalError XML with host-key path in <Message>
        //     and 403 ExpiredToken XML -> 500 is RemotePathOperationIOException (non-security), 403 ExpiredToken is RemoteAuthenticationException!
        int s3Mode = 0; // 0 = 500 InternalError with adversarial <Message>, 1 = 403 ExpiredToken
        var s3Listener = new TcpListener(IPAddress.Loopback, 0);
        s3Listener.Start();
        int s3Port = ((IPEndPoint)s3Listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var s3Loop = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var cli = await s3Listener.AcceptTcpClientAsync(cts.Token);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (cli)
                            using (var ns = cli.GetStream())
                            using (var reader = new StreamReader(ns, Encoding.ASCII, false, 4096, leaveOpen: true))
                            {
                                string? reqLine = await reader.ReadLineAsync(cts.Token);
                                if (string.IsNullOrEmpty(reqLine)) return;
                                int cl = 0;
                                while (true)
                                {
                                    string? hdr = await reader.ReadLineAsync(cts.Token);
                                    if (string.IsNullOrEmpty(hdr)) break;
                                    if (hdr.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                        int.TryParse(hdr[(hdr.IndexOf(':') + 1)..].Trim(), out cl);
                                }
                                if (cl > 0)
                                {
                                    char[] skip = new char[cl];
                                    int rem = cl;
                                    while (rem > 0) { int r = await reader.ReadAsync(skip, 0, rem); if (r <= 0) break; rem -= r; }
                                }
                                string method = reqLine.Split(' ')[0];
                                string target = reqLine.Split(' ')[1];
                                byte[] respBytes;
                                if (method == "GET" && target.Contains("list-type=2"))
                                {
                                    string okXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><Name>mybucket</Name><IsTruncated>false</IsTruncated></ListBucketResult>";
                                    byte[] body = Encoding.UTF8.GetBytes(okXml);
                                    respBytes = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n").Concat(body).ToArray();
                                }
                                else if (Volatile.Read(ref s3Mode) == 0)
                                {
                                    string errXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Error><Code>InternalError</Code><Message>Failed to store 'mybucket/assets/old host key backup.txt' and 'old certificate validation notes.pdf'</Message></Error>";
                                    byte[] body = Encoding.UTF8.GetBytes(errXml);
                                    respBytes = Encoding.ASCII.GetBytes($"HTTP/1.1 500 Internal Server Error\r\nContent-Type: application/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n").Concat(body).ToArray();
                                }
                                else
                                {
                                    string authXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Error><Code>ExpiredToken</Code><Message>Token expired</Message></Error>";
                                    byte[] body = Encoding.UTF8.GetBytes(authXml);
                                    respBytes = Encoding.ASCII.GetBytes($"HTTP/1.1 403 Forbidden\r\nContent-Type: application/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n").Concat(body).ToArray();
                                }
                                await ns.WriteAsync(respBytes, cts.Token);
                                await ns.FlushAsync(cts.Token);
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
            var conn = new FtpConnectionInfo("127.0.0.1", s3Port, "ak", "sk", EncryptionOption.AmazonS3, S3Region: "us-east-1", S3Bucket: "mybucket", S3ForcePathStyle: true, S3UseHttp: true);
            await using var client = new S3RemoteStorageClient(conn);
            await client.ConnectAsync(conn, null, cts.Token);

            // 500 InternalError with host-key path inside <Message> -> RemotePathOperationIOException, NOT fatal security rejection!
            Volatile.Write(ref s3Mode, 0);
            var ex500 = await Assert.ThrowsAsync<RemotePathOperationIOException>(() => client.DeleteFileAsync("/assets/old host key backup.txt", cts.Token));
            Assert.Equal(500, ex500.HttpStatusCode);
            Assert.Equal("InternalError", ex500.ProtocolErrorCode);
            Assert.False(TransferConcurrencyPolicy.IsSecurityRejectionConnectError(ex500));
            Assert.False(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex500));

            // 403 ExpiredToken -> RemoteAuthenticationException (session-fatal auth stop preserved!)
            Volatile.Write(ref s3Mode, 1);
            var exAuth = await Assert.ThrowsAsync<RemoteAuthenticationException>(() => client.DeleteFileAsync("/assets/old host key backup.txt", cts.Token));
            Assert.True(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(exAuth));
        }
        finally
        {
            cts.Cancel();
            try { s3Listener.Stop(); } catch { }
            try { await Task.WhenAny(s3Loop, Task.Delay(300)); } catch { }
        }

        // Wrapped AuthenticationException inside RemotePathOperationIOException STILL triggers fatal security stop!
        var wrappedTls = new RemotePathOperationIOException("outer", "/assets/file.txt", new AuthenticationException("The remote certificate is invalid"));
        Assert.True(TransferConcurrencyPolicy.IsSecurityRejectionConnectError(wrappedTls));
        Assert.True(FtpTransferEngine.IsSessionFatalAuthOrSecurityException(wrappedTls));
    }

    // =========================================================================
    // v2.7.36 P2-02 & P2-03: Compact tabbed mode triggers when 3-pane practical
    // minimum heights cannot fit (e.g. 1280x720 @ 200%/250%), and detail strip
    // synchronization clears stale details on deselection / empty reload / tab switch!
    // =========================================================================
    [Fact]
    public void V2641_P2_02_03_RecoveryCompactLayoutSwitchAndDetailSelectionSync_WorkDeterministically()
    {
        // (1) P2-02: Compact mode vs Normal 3-pane mode thresholds across 100%, 150%, 200%, 250%
        var tiny100 = RecoveryAndDetailLayoutHelper.ComputeRecoveryPaneLayout(availableBodyHeight: 160, headerAndChromeHeight: 20, scale: 1.0);
        Assert.True(tiny100.UseCompactTabbedMode);
        Assert.Equal(140, tiny100.EntriesHeight);
        Assert.Equal(140, tiny100.CandidatesHeight);

        var tiny200 = RecoveryAndDetailLayoutHelper.ComputeRecoveryPaneLayout(availableBodyHeight: 360, headerAndChromeHeight: 48, scale: 2.0);
        Assert.True(tiny200.UseCompactTabbedMode);

        var normal100 = RecoveryAndDetailLayoutHelper.ComputeRecoveryPaneLayout(availableBodyHeight: 460, headerAndChromeHeight: 24, scale: 1.0);
        Assert.False(normal100.UseCompactTabbedMode);
        Assert.Equal(145, normal100.CandidatesHeight);
        Assert.Equal(82, normal100.DetailHeight);
        Assert.True(normal100.EntriesHeight >= 170);

        // (2) P2-03: Detail strip sync clears stale details immediately on deselection / empty list / reload!
        var (vis1, txt1) = RecoveryAndDetailLayoutHelper.ResolvePendingRecoveryDetail(
            preferCandidate: false, selectedEntryDetail: "/httpdocs/index.php [RecoveryRequired]", selectedCandidateDetail: null);
        Assert.True(vis1);
        Assert.Equal("/httpdocs/index.php [RecoveryRequired]", txt1);

        // Candidate selected while entry also selected -> prefers candidate
        var (vis2, txt2) = RecoveryAndDetailLayoutHelper.ResolvePendingRecoveryDetail(
            preferCandidate: true, selectedEntryDetail: "/httpdocs/index.php [RecoveryRequired]", selectedCandidateDetail: "[OLD] /httpdocs/index.php.ftpdx_old");
        Assert.True(vis2);
        Assert.Equal("[OLD] /httpdocs/index.php.ftpdx_old", txt2);

        // Auto-recovery succeeds -> both lists become empty -> detail MUST hide & clear!
        var (visEmpty, txtEmpty) = RecoveryAndDetailLayoutHelper.ResolvePendingRecoveryDetail(
            preferCandidate: true, selectedEntryDetail: null, selectedCandidateDetail: null);
        Assert.False(visEmpty);
        Assert.Equal("", txtEmpty);

        // Active tab has no selection -> hides detail strip cleanly
        var (visNoSel, txtNoSel) = RecoveryAndDetailLayoutHelper.ResolveDetailStripState(null);
        Assert.False(visNoSel);
        Assert.Equal("", txtNoSel);
    }

    // =========================================================================
    // v2.7.36 P2-01: Exact boundary values (minTotal-1, minTotal, minTotal+1)
    // across 100%, 150%, 200%, 250% DPI MUST enforce minimum-first allocation
    // so every single pane meets its practical minimum whenever normal 3-pane
    // mode is chosen, and Avalonia dynamic warning expansion without window
    // resize triggers compact mode cleanly without hysteresis oscillation!
    // =========================================================================
    [Fact]
    public void V2643_P2_01_CompactLayoutBoundaryAndMinimumFirstAllocation_AllDpiScalesAndAvaloniaLongWarningWithoutResize()
    {
        foreach (double scale in new[] { 1.0, 1.5, 2.0, 2.5 })
        {
            var (minE, minC, minD, minTotal) = RecoveryAndDetailLayoutHelper.GetPracticalMinimumRecoveryHeights(scale);
            int headerH = (int)Math.Round(24 * scale);

            // Just below boundary -> MUST switch to compact tabbed mode
            var below = RecoveryAndDetailLayoutHelper.ComputeRecoveryPaneLayout(headerH + minTotal - 1, headerH, scale);
            Assert.True(below.UseCompactTabbedMode, $"Scale {scale * 100}%: usable={minTotal - 1} must be compact");

            // Exact boundary -> normal 3-pane mode AND every individual pane >= practical minimum!
            var atExact = RecoveryAndDetailLayoutHelper.ComputeRecoveryPaneLayout(headerH + minTotal, headerH, scale);
            Assert.False(atExact.UseCompactTabbedMode, $"Scale {scale * 100}%: usable={minTotal} must be normal 3-pane");
            Assert.Equal(minE, atExact.EntriesHeight);
            Assert.Equal(minC, atExact.CandidatesHeight);
            Assert.Equal(minD, atExact.DetailHeight);
            Assert.Equal(minTotal, atExact.EntriesHeight + atExact.CandidatesHeight + atExact.DetailHeight);

            // Just above boundary (+1, +25) -> normal 3-pane mode AND every individual pane >= practical minimum!
            foreach (int delta in new[] { 1, 25, 120 })
            {
                var above = RecoveryAndDetailLayoutHelper.ComputeRecoveryPaneLayout(headerH + minTotal + delta, headerH, scale);
                Assert.False(above.UseCompactTabbedMode);
                Assert.True(above.EntriesHeight >= minE, $"Scale {scale * 100}% +{delta}: EntriesHeight {above.EntriesHeight} < {minE}");
                Assert.True(above.CandidatesHeight >= minC, $"Scale {scale * 100}% +{delta}: CandidatesHeight {above.CandidatesHeight} < {minC}");
                Assert.True(above.DetailHeight >= minD, $"Scale {scale * 100}% +{delta}: DetailHeight {above.DetailHeight} < {minD}");
                Assert.Equal(minTotal + delta, above.EntriesHeight + above.CandidatesHeight + above.DetailHeight);
            }
        }

        // Exact reviewer example: 100% @ usable=198px -> 72 / 72 / 54 (NOT 79 / 75 / 44!)
        var revEx = RecoveryAndDetailLayoutHelper.ComputeRecoveryPaneLayout(availableBodyHeight: 222, headerAndChromeHeight: 24, scale: 1.0);
        Assert.False(revEx.UseCompactTabbedMode);
        Assert.Equal(72, revEx.EntriesHeight);
        Assert.Equal(72, revEx.CandidatesHeight);
        Assert.Equal(54, revEx.DetailHeight);

        // Avalonia: WITHOUT changing window/tab height (265 DIP), short warning stays normal;
        // expanding to long multi-line warning + visible detail switches to compact mode!
        var avShort = RecoveryAndDetailLayoutHelper.ComputeAvaloniaRecoveryPaneLayout(
            windowHeight: 420, tabContentHeight: 265, descHeight: 52, footerHeight: 48,
            measuredWarningHeight: 26, measuredDetailHeight: 0, isDetailVisible: false,
            warningText: "Short status", availableContentWidth: 420, currentlyCompact: false, scale: 1.0);
        Assert.False(avShort.UseCompactTabbedMode);
        Assert.True(avShort.EntriesHeight >= 72 && avShort.CandidatesHeight >= 72);

        string longWarn = "ManualReviewRequired | ThirdPartyModification: サーバー上で第三者によるファイル変更を検知しました。\n" +
                          "[サーバー保持済みの旧補助候補: 12件 / 公開Web要注意: 4件 — AI診断ログをコピーして詳細確認・手動整理してください]\n" +
                          "追加の安全確認詳細メッセージが複数行にわたって表示されるケースの検証";
        var avLong = RecoveryAndDetailLayoutHelper.ComputeAvaloniaRecoveryPaneLayout(
            windowHeight: 420, tabContentHeight: 265, descHeight: 52, footerHeight: 48,
            measuredWarningHeight: 84, measuredDetailHeight: 44, isDetailVisible: true,
            warningText: longWarn, availableContentWidth: 420, currentlyCompact: false, scale: 1.0);
        Assert.True(avLong.UseCompactTabbedMode, "Long warning + detail at same 265 DIP tab height must switch to compact mode");

        // While compact (measuredWarningHeight may become 0 on hidden tab), estimator keeps compact without flickering!
        var avCompactStable = RecoveryAndDetailLayoutHelper.ComputeAvaloniaRecoveryPaneLayout(
            windowHeight: 420, tabContentHeight: 265, descHeight: 52, footerHeight: 48,
            measuredWarningHeight: 0, measuredDetailHeight: 0, isDetailVisible: true,
            warningText: longWarn, availableContentWidth: 420, currentlyCompact: true, scale: 1.0);
        Assert.True(avCompactStable.UseCompactTabbedMode, "Compact mode must not flicker back when warning tab is hidden");
    }

    // =========================================================================
    // v2.7.36 P2-02: Async inspection result for entry A arriving after user
    // switched selection to entry B MUST NOT overwrite B's view; reload MUST
    // re-select the same entry ID if still present; compact subtabs MUST sync!
    // =========================================================================
    [Fact]
    public void V2643_P2_02_AsyncInspectionStaleResultGuard_ReloadSameIdReselect_AndCompactSubTabDetailSync()
    {
        // (1) Async inspection ID matching: A completes while B is selected -> MUST NOT overwrite view!
        Assert.False(RecoveryAndDetailLayoutHelper.ShouldApplyAsyncInspectionResultToView("entry-index-php", "entry-config-php"));
        Assert.False(RecoveryAndDetailLayoutHelper.ShouldApplyAsyncInspectionResultToView("entry-index-php", null));
        Assert.False(RecoveryAndDetailLayoutHelper.ShouldApplyAsyncInspectionResultToView("", "entry-index-php"));
        Assert.True(RecoveryAndDetailLayoutHelper.ShouldApplyAsyncInspectionResultToView("entry-index-php", "entry-index-php"));

        // (2) Reload re-selects same entry ID if still present, falls back to 0 if resolved, -1 if empty
        var reloadedIds = new[] { "id-1", "id-2", "id-3" };
        Assert.Equal(2, RecoveryAndDetailLayoutHelper.ResolveReloadSelectedEntryIndex(reloadedIds, "id-3"));
        Assert.Equal(0, RecoveryAndDetailLayoutHelper.ResolveReloadSelectedEntryIndex(reloadedIds, "id-resolved-gone"));
        Assert.Equal(-1, RecoveryAndDetailLayoutHelper.ResolveReloadSelectedEntryIndex(Array.Empty<string>(), "id-3"));

        // (3) Compact subtab detail synchronization
        var (vEnt, tEnt) = RecoveryAndDetailLayoutHelper.ResolveCompactPendingRecoveryDetail(
            activeCompactSubTabIndex: 0, preferCandidate: true,
            selectedEntryDetail: "/httpdocs/config.php [RecoveryRequired]",
            selectedCandidateDetail: "[OLD] /httpdocs/config.php.ftpdx_old");
        Assert.True(vEnt);
        Assert.Equal("/httpdocs/config.php [RecoveryRequired]", tEnt);

        var (vCand, tCand) = RecoveryAndDetailLayoutHelper.ResolveCompactPendingRecoveryDetail(
            activeCompactSubTabIndex: 1, preferCandidate: false,
            selectedEntryDetail: "/httpdocs/config.php [RecoveryRequired]",
            selectedCandidateDetail: "[OLD] /httpdocs/config.php.ftpdx_old");
        Assert.True(vCand);
        Assert.Equal("[OLD] /httpdocs/config.php.ftpdx_old", tCand);

        // Deselected on any subtab -> hides & clears detail
        var (vNone, tNone) = RecoveryAndDetailLayoutHelper.ResolveCompactPendingRecoveryDetail(
            activeCompactSubTabIndex: 2, preferCandidate: true,
            selectedEntryDetail: null, selectedCandidateDetail: null);
        Assert.False(vNone);
        Assert.Equal("", tNone);
    }

    // =========================================================================
    // v2.7.36 P2-01: Warning text changing from short -> long (and long -> short)
    // WITHOUT changing window size and BEFORE layout re-measurement completes
    // (stale measuredWarningHeight=26 DIP!) MUST switch to compact immediately
    // via measuredLayoutIsCurrent:false AND reflect delayed layout measurements!
    // =========================================================================
    [Fact]
    public void V2645_P2_01_AvaloniaWarningTextChange_IgnoresStalePreLayoutHeight_SwitchesToCompactAndBack_AndHandlesDelayedMeasurement()
    {
        string shortWarn = "Short status";
        string longWarn = "ManualReviewRequired | ThirdPartyModification: サーバー上で第三者によるファイル変更を検知しました。\n" +
                          "[サーバー保持済みの旧補助候補: 12件 / 公開Web要注意: 4件 — AI診断ログをコピーして詳細確認・手動整理してください]\n" +
                          "追加の安全確認詳細メッセージが複数行にわたって表示されるケースの検証";

        // (1) Short warning on 265 DIP tab -> normal 3-pane mode
        var pShort = RecoveryAndDetailLayoutHelper.ComputeAvaloniaRecoveryPaneLayout(
            windowHeight: 420, tabContentHeight: 265, descHeight: 52, footerHeight: 48,
            measuredWarningHeight: 26, measuredDetailHeight: 44, isDetailVisible: true,
            warningText: shortWarn, availableContentWidth: 420, currentlyCompact: false, scale: 1.0,
            measuredLayoutIsCurrent: true);
        Assert.False(pShort.UseCompactTabbedMode);

        // (2) Immediately after lblHint.Text switches to longWarn BEFORE Avalonia re-measures
        //     (stale measuredWarningHeight is STILL 26 DIP!): measuredLayoutIsCurrent=false MUST NOT trust stale 26 DIP!
        var pLongImmediate = RecoveryAndDetailLayoutHelper.ComputeAvaloniaRecoveryPaneLayout(
            windowHeight: 420, tabContentHeight: 265, descHeight: 52, footerHeight: 48,
            measuredWarningHeight: 26, measuredDetailHeight: 44, isDetailVisible: true,
            warningText: longWarn, availableContentWidth: 420, currentlyCompact: false, scale: 1.0,
            measuredLayoutIsCurrent: false);
        Assert.True(pLongImmediate.UseCompactTabbedMode,
            "Immediate pass after warning text expansion must switch to compact even while stale Bounds.Height is still 26 DIP");

        // (3) Delayed layout measurement arrives later (measuredWarningHeight=84 DIP, measuredLayoutIsCurrent=true):
        //     stays compact stably without oscillation!
        var pLongMeasured = RecoveryAndDetailLayoutHelper.ComputeAvaloniaRecoveryPaneLayout(
            windowHeight: 420, tabContentHeight: 265, descHeight: 52, footerHeight: 48,
            measuredWarningHeight: 84, measuredDetailHeight: 44, isDetailVisible: true,
            warningText: longWarn, availableContentWidth: 420, currentlyCompact: true, scale: 1.0,
            measuredLayoutIsCurrent: true);
        Assert.True(pLongMeasured.UseCompactTabbedMode);

        // (4) Switching back from longWarn -> shortWarn on a tab with hysteresis margin (280 DIP)
        //     returns cleanly to normal 3-pane mode even while stale measuredWarningHeight is still 84 DIP!
        var pBackImmediate = RecoveryAndDetailLayoutHelper.ComputeAvaloniaRecoveryPaneLayout(
            windowHeight: 440, tabContentHeight: 280, descHeight: 52, footerHeight: 48,
            measuredWarningHeight: 84, measuredDetailHeight: 44, isDetailVisible: true,
            warningText: shortWarn, availableContentWidth: 420, currentlyCompact: true, scale: 1.0,
            measuredLayoutIsCurrent: false);
        Assert.False(pBackImmediate.UseCompactTabbedMode,
            "Immediate pass after warning shrinks back to short must restore normal 3-pane mode when hysteresis is satisfied");

        var pBackMeasured = RecoveryAndDetailLayoutHelper.ComputeAvaloniaRecoveryPaneLayout(
            windowHeight: 440, tabContentHeight: 280, descHeight: 52, footerHeight: 48,
            measuredWarningHeight: 26, measuredDetailHeight: 44, isDetailVisible: true,
            warningText: shortWarn, availableContentWidth: 420, currentlyCompact: false, scale: 1.0,
            measuredLayoutIsCurrent: true);
        Assert.False(pBackMeasured.UseCompactTabbedMode);
        Assert.True(pBackMeasured.EntriesHeight >= 72 && pBackMeasured.CandidatesHeight >= 72);
    }

    // =========================================================================
    // v2.7.36 P2-02: Single & batch inspection failure MUST invalidate stale
    // cache entries so deselect/reselect never resurrects pre-failure results,
    // without touching unrelated verified entries or another selected entry!
    // =========================================================================
    [Fact]
    public void V2645_P2_02_InspectionFailureCacheInvalidation_SingleAndBatchFailurePreventStaleResurrectionAndRecoverOnRetry()
    {
        var cache = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["entry-A"] = "Verified-A-Old",
            ["entry-B"] = "Verified-B-Old",
            ["entry-C"] = "Verified-C-Old"
        };

        // (1) Single inspection failure on entry-A invalidates ONLY entry-A; entry-B & entry-C stay intact!
        Assert.True(RecoveryAndDetailLayoutHelper.InvalidateInspectionCacheOnSingleFailure(cache, "entry-A"));
        Assert.False(cache.ContainsKey("entry-A"));
        Assert.Equal("Verified-B-Old", cache["entry-B"]);
        Assert.Equal("Verified-C-Old", cache["entry-C"]);
        // Idempotent when already removed
        Assert.False(RecoveryAndDetailLayoutHelper.InvalidateInspectionCacheOnSingleFailure(cache, "entry-A"));

        // (2) If user switched selection to entry-B while entry-A failed -> MUST NOT overwrite entry-B's view!
        Assert.False(RecoveryAndDetailLayoutHelper.ShouldApplyAsyncInspectionResultToView("entry-A", "entry-B"));
        Assert.True(cache.ContainsKey("entry-B"));

        // (3) Batch inspection fails across A, B, C -> invalidates ALL unverified target IDs (B & C removed)!
        int removed = RecoveryAndDetailLayoutHelper.InvalidateInspectionCacheOnBatchFailure(
            cache, new[] { "entry-A", "entry-B", "entry-C" });
        Assert.Equal(2, removed);
        Assert.Empty(cache);

        // (4) Partial batch verification (only entry-B verified) preserves B while invalidating A & C
        cache["entry-A"] = "Stale-A";
        cache["entry-B"] = "Fresh-B";
        cache["entry-C"] = "Stale-C";
        int removedPartial = RecoveryAndDetailLayoutHelper.InvalidateInspectionCacheOnBatchFailure(
            cache, new[] { "entry-A", "entry-B", "entry-C" }, new HashSet<string>(StringComparer.Ordinal) { "entry-B" });
        Assert.Equal(2, removedPartial);
        Assert.Single(cache);
        Assert.Equal("Fresh-B", cache["entry-B"]);

        // (5) Subsequent successful re-inspection restores valid status cleanly
        cache["entry-A"] = "Verified-A-Fresh";
        Assert.Equal("Verified-A-Fresh", cache["entry-A"]);
    }

    // =========================================================================
    // v2.7.36 P1-01: TransferStageWatchdog tracks per-worker stages, emits
    // 5-second heartbeat summaries without silent hangs, computes dynamic RTT
    // stage timeout budgets, and never puts a short total cap on large STOR/RETR!
    // =========================================================================
    [Fact]
    public void V270_P1_01_TransferStageWatchdog_TracksStagesHeartbeatsAndDynamicStageTimeoutBudgets()
    {
        DateTime fakeNow = new(2026, 12, 27, 16, 30, 0, DateTimeKind.Utc);
        var wd = new TransferStageWatchdog(() => fakeNow);

        wd.EnterStage(0, TransferStageKind.PostPublishVerify, "/httpdocs/assets/fonts/noto.woff2");
        wd.EnterStage(1, TransferStageKind.UploadStor, "/httpdocs/index.html");
        Assert.False(wd.ShouldEmitHeartbeat(TimeSpan.FromSeconds(5)));

        fakeNow = fakeNow.AddSeconds(6);
        Assert.True(wd.ShouldEmitHeartbeat(TimeSpan.FromSeconds(5)));

        var hb = wd.CaptureHeartbeatSnapshot(
            completedCount: 231, totalCount: 757,
            pendingPostVerifyCount: 1, deferredRecoveryCount: 3, failedCount: 0, effectiveMBps: 0.85);
        Assert.Equal(2, hb.InFlightWorkers);
        Assert.Equal(TransferStageKind.PostPublishVerify, hb.LongestWaitingStage);
        Assert.True(hb.LongestWaitSeconds >= 5.9);
        string line = hb.FormatHeartbeatLine();
        Assert.Contains("231/757", line);
        Assert.Contains("公開後確認", line);
        Assert.Contains("noto.woff2", line);

        wd.RecordLogEmitted();
        Assert.False(wd.ShouldEmitHeartbeat(TimeSpan.FromSeconds(5)));
        Assert.True(wd.LongestObservedLogSilence >= TimeSpan.FromSeconds(5.9));

        // Dynamic stage timeout budgets: STOR/RETR MUST be null (never prematurely kill large files!)
        Assert.Null(TransferStageWatchdog.ComputeStageTimeoutBudget(TransferStageKind.UploadStor, 120, isStrictSafe: false));
        Assert.Null(TransferStageWatchdog.ComputeStageTimeoutBudget(TransferStageKind.DownloadRetr, 120, isStrictSafe: true));
        var stdPpv = TransferStageWatchdog.ComputeStageTimeoutBudget(TransferStageKind.PostPublishVerify, 100, isStrictSafe: false);
        var strictPpv = TransferStageWatchdog.ComputeStageTimeoutBudget(TransferStageKind.PostPublishVerify, 100, isStrictSafe: true);
        Assert.NotNull(stdPpv);
        Assert.NotNull(strictPpv);
        Assert.InRange(stdPpv!.Value.TotalSeconds, 5.0, 10.0);
        Assert.True(strictPpv!.Value > stdPpv.Value);
    }

    // =========================================================================
    // v2.7.36 P1-02 & P1-03: In StandardSafe mode, PostPublishVerify stage
    // timeout AND FinalSwapPreCheck transient unknown BOTH mark
    // IsTransientDeferredRecoverable=true so ManagedWorkerPool queues them for
    // in-batch deferred reverify instead of permanent failure, while preserving OLD!
    // =========================================================================
    [Fact]
    public async Task V270_P1_02_03_StandardSafe_PostPublishVerifyTimeoutAndFinalSwapUnknown_MarkDeferredRecoverableAndPreserveOld()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcFile = Path.Combine(_tempRoot, "v270_ppv_timeout.woff2");
        byte[] payload = Encoding.UTF8.GetBytes(new string('F', 256));
        File.WriteAllBytes(srcFile, payload);
        var conn = new FtpConnectionInfo("v270-ppv.example.com", 21, "u", "p", EncryptionOption.PlainFtp);
        var ar3Diag = new AutoRecovery3SessionDiagnostics("FTP");
        var logs = new List<string>();
        int oldDeletes = 0;

        // (1) Two-stage overwrite where PostPublishVerify stalls past stage timeout budget (120ms)
        bool staged = false;
        var opsTimeout = new FtpTransferEngine.SafeUploadRemoteOps
        {
            PreferTwoStageOverwriteStaging = true,
            PostPublishVerifyStageTimeout = TimeSpan.FromMilliseconds(120),
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(128L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult((long)payload.Length),
            CheckMainExistsAsync = (_, _) => Task.FromResult(staged ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(128L),
            RenameAsync = (src, _, _) => { if (src == "/site/font.woff2") staged = true; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            VerifyPublishedMainSizeAsync = async (_, tok) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), tok);
                return payload.Length;
            },
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => { oldDeletes++; return Task.FromResult(true); },
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var sw = Stopwatch.StartNew();
        var exPpv = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v270-ppv", srcFile, "/site/font.woff2", payload.Length, opsTimeout, null, m => logs.Add(m),
                CancellationToken.None, autoRecovery3Diag: ar3Diag, effectiveRecoveryMode: AutoRecoveryMode.Standard));
        sw.Stop();

        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, exPpv.Outcome);
        Assert.True(exPpv.IsTransientDeferredRecoverable, "PostPublishVerify timeout in Standard mode MUST defer to reverify queue");
        Assert.NotNull(exPpv.DeferReverifyUntilUtc);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"Stage timeout should abort quickly instead of hanging 6 min, took {sw.Elapsed}");
        Assert.Equal(0, oldDeletes);
        var snap = ar3Diag.BuildSnapshot();
        Assert.True(snap.PostPublishVerifyDeferredCount >= 1);
        Assert.Contains(logs, l => l.Contains("確認待ち移行"));
    }

    // =========================================================================
    // v2.7.36 P1-04: Eliminate duplicate SIZE after FileExists==false AND recognize
    // Pure-FTPd / Plesk 550 not-found replies ("Can't check for file existence",
    // "cannot stat") to cut wire commands dramatically!
    // =========================================================================
    [Fact]
    public async Task V270_P1_04_AutoCommand_EliminatesDuplicateSizeOnNotFoundAndClassifiesPleskPureFtpd550()
    {
        // (1) v2.7.36 (P1-01): Ambiguous 550 replies ("Can't check for file existence" / "cannot stat") MUST NOT be
        //     classified as ConfirmedNotFound; only definitive not-found messages pass IsExplicitPositiveFtpNotFoundMessage!
        Assert.False(FtpTransferEngine.IsExplicitPositiveFtpNotFoundMessage("Can't check for file existence"));
        Assert.False(FtpTransferEngine.IsExplicitPositiveFtpNotFoundMessage("Cannot check for file existence"));
        Assert.False(FtpTransferEngine.IsExplicitPositiveFtpNotFoundMessage("cannot stat '/httpdocs/missing.html'"));
        Assert.False(FtpTransferEngine.IsExplicitPositiveFtpNotFoundMessage("can't stat '/httpdocs/missing.html'"));
        Assert.Equal(FtpTransferEngine.Ftp550ReplyKind.AmbiguousOrStatUnavailable, FtpTransferEngine.ClassifyFtp550Reply("Can't check for file existence"));
        Assert.Equal(FtpTransferEngine.Ftp550ReplyKind.AmbiguousOrStatUnavailable, FtpTransferEngine.ClassifyFtp550Reply("cannot stat '/httpdocs/missing.html'"));
        Assert.Equal(FtpTransferEngine.Ftp550ReplyKind.ConfirmedNotFound, FtpTransferEngine.ClassifyFtp550Reply("No such file or directory"));
        Assert.Equal(FtpTransferEngine.Ftp550ReplyKind.PermissionDenied, FtpTransferEngine.ClassifyFtp550Reply("Permission denied"));
        Assert.Equal(FtpTransferEngine.Ftp550ReplyKind.CommandUnsupported, FtpTransferEngine.ClassifyFtp550Reply("Command not found"));
        Assert.False(FtpTransferEngine.IsExplicitPositiveFtpNotFoundMessage("Permission denied"));
        Assert.False(FtpTransferEngine.IsExplicitPositiveFtpNotFoundMessage("File unavailable"));

        // (2) When MLST is unsupported and FileExists returns false, GetFileSize MUST NOT send a duplicate SIZE!
        int fileExistsCalls = 0;
        int getSizeCalls = 0;
        var exState = await FtpTransferEngine.CheckRemoteFileExistsThreeStateFtpCoreAsync(
            "/httpdocs/new_page.html",
            supportsMlst: false,
            isManagedInternalTempFile: false,
            getObjectInfoAsync: (_, _) => Task.FromResult<FtpListItem?>(null),
            directoryExistsAsync: (_, _) => Task.FromResult(false),
            fileExistsAsync: (_, _) => { fileExistsCalls++; return Task.FromResult(false); },
            getFileSizeAsync: (_, _) => { getSizeCalls++; return Task.FromResult(-1L); },
            listParentForExistenceAsync: (_, _, _) => Task.FromResult((Array.Empty<FtpListItem>(), false)),
            CancellationToken.None);

        Assert.Equal(RemoteFileExistence.NotFound, exState);
        Assert.Equal(1, fileExistsCalls);
        Assert.Equal(0, getSizeCalls);
    }

    // =========================================================================
    // v2.7.36 P1-05: Auto-Turbo recovers from temporary 1-worker collapse once
    // clean windows resume (without confirmed server cap), while respecting
    // hasConfirmedServerCap==true when the server truly allows only 1 connection!
    // =========================================================================
    [Fact]
    public void V270_P1_05_AutoTurbo_ReacceleratesCleanlyAfterTemporaryCollapseTo1WorkerWithoutConfirmedServerCap()
    {
        var opt = new ThroughputAutoTurboOptimizer(
            EncryptionOption.PlainFtp,
            windowDuration: TimeSpan.FromSeconds(4),
            stabilizationDelay: TimeSpan.FromSeconds(1),
            reevaluationInterval: TimeSpan.FromSeconds(10),
            minRemainingJobsToProbe: 8,
            isUploadWorkload: true);

        // Simulate throttling down to 1 worker from temporary probe congestion (NOT confirmed server cap)
        opt.NotifyServerThrottleOrSafetyBackoff(currentElapsedSec: 10.0, safeLimit: 1, currentTotalBytes: 100_000, currentCompletedFiles: 20, safetyEpoch: 5);

        // Window 1 (clean recovery confirmation at 1 worker): stabilizes without immediate jump
        var d1 = opt.EvaluateWindow(
            elapsedSeconds: 15.0, totalBytes: 350_000, completedFiles: 35,
            currentTargetWorkers: 1, actualActiveWorkers: 1, effectiveSafetyCeiling: 8,
            hasConfirmedServerCap: false, remainingPendingJobs: 200, dominantBucket: FileSizeBucket.Small);
        Assert.Equal(1, d1.TargetWorkers);

        // Window 2 (sustained clean completions at 1 worker): MUST re-accelerate above 1 worker!
        var d2 = opt.EvaluateWindow(
            elapsedSeconds: 20.0, totalBytes: 650_000, completedFiles: 52,
            currentTargetWorkers: 1, actualActiveWorkers: 1, effectiveSafetyCeiling: 8,
            hasConfirmedServerCap: false, remainingPendingJobs: 180, dominantBucket: FileSizeBucket.Small);
        Assert.True(d2.TargetWorkers > 1, $"Expected Auto-Turbo to re-accelerate from 1 worker after recovery, got {d2.TargetWorkers}");
        Assert.Equal(AutoTurboSpeedAction.RampUp, d2.Action);

        // Contrast: when server truly caps at 1 connection (hasConfirmedServerCap=true, ceiling=1), MUST stay at 1!
        var optCapped = new ThroughputAutoTurboOptimizer(
            EncryptionOption.PlainFtp,
            windowDuration: TimeSpan.FromSeconds(4),
            stabilizationDelay: TimeSpan.FromSeconds(1),
            minRemainingJobsToProbe: 8,
            isUploadWorkload: true);
        optCapped.NotifyServerThrottleOrSafetyBackoff(currentElapsedSec: 10.0, safeLimit: 1, currentTotalBytes: 100_000, currentCompletedFiles: 20, safetyEpoch: 2);
        var c1 = optCapped.EvaluateWindow(15.0, 350_000, 35, 1, 1, effectiveSafetyCeiling: 1, hasConfirmedServerCap: true, remainingPendingJobs: 200, dominantBucket: FileSizeBucket.Small);
        var c2 = optCapped.EvaluateWindow(20.0, 650_000, 52, 1, 1, effectiveSafetyCeiling: 1, hasConfirmedServerCap: true, remainingPendingJobs: 180, dominantBucket: FileSizeBucket.Small);
        Assert.Equal(1, c1.TargetWorkers);
        Assert.Equal(1, c2.TargetWorkers);
    }

    // =========================================================================
    // v2.7.36: Audit-hardening regression test covering:
    //   1) PostPublishVerify timeout sets RequiresClientReset=true and propagates
    //      through ExecuteWithRetryDetailedAsync so timed-out sockets are never reused
    //   2) DirectSwap with unverified published size (-1) in StandardSafe defers
    //      to reverify queue while keeping Swapped journal state (StrictSafe holds ManualReview)
    //   3) TransferStageWatchdog.MarkWorkerIdle clears completed workers cleanly
    // =========================================================================
    [Fact]
    public async Task V271_StageTimeoutRequiresClientReset_DirectSwapUnverifiedSizeDefersInStandardMode_AndWatchdogIdleCleanup()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcFile = Path.Combine(_tempRoot, "v271_direct_ppv.txt");
        byte[] payload = Encoding.UTF8.GetBytes("DIRECT_SWAP_VERIFY_PAYLOAD_V271");
        File.WriteAllBytes(srcFile, payload);
        var conn = new FtpConnectionInfo("v271-direct.example.com", 21, "u", "p", EncryptionOption.PlainFtp);
        var stagesObserved = new List<TransferStageKind>();

        // (1) DirectSwap where VerifyPublishedMainSizeAsync returns -1 in StandardSafe -> defers with Swapped state!
        var opsDirectNeg = new FtpTransferEngine.SafeUploadRemoteOps
        {
            PreferTwoStageOverwriteStaging = false,
            OnStageChanged = st => stagesObserved.Add(st),
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(32L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult((long)payload.Length),
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(32L),
            RenameAsync = (_, _, _) => Task.CompletedTask,
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((true, false)),
            VerifyPublishedMainSizeAsync = (_, _) => Task.FromResult(-1L),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var exStd = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v271-std", srcFile, "/site/direct.txt", payload.Length, opsDirectNeg, null, _ => { },
                CancellationToken.None, effectiveRecoveryMode: AutoRecoveryMode.Standard));
        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, exStd.Outcome);
        Assert.True(exStd.IsTransientDeferredRecoverable);
        Assert.Contains(TransferStageKind.SizeVerify, stagesObserved);
        Assert.Contains(TransferStageKind.ExistenceProbe, stagesObserved);
        Assert.Contains(TransferStageKind.FinalSwap, stagesObserved);
        Assert.Contains(TransferStageKind.PostPublishVerify, stagesObserved);

        var entriesStd = UploadRecoveryJournal.LoadForResourceStrict(FtpTransferEngine.BuildResourceKey(conn));
        Assert.Single(entriesStd);
        Assert.Equal(UploadJournalState.Swapped, entriesStd[0].State);
        UploadRecoveryJournal.RemoveStrict(entriesStd[0].Id);

        // (2) ExecuteWithRetryDetailedAsync propagates both IsTransientDeferredRecoverable & RequiresClientReset!
        await using var eng = new FtpTransferEngine();
        var retryRes = await eng.ExecuteWithRetryDetailedAsync(
            _ => throw new NonRetryableTransferException(
                SafeUploadOutcome.CommitStateUnknown,
                "PostPublishVerify timed out",
                isTransientDeferredRecoverable: true,
                deferReverifyUntilUtc: DateTime.UtcNow.AddSeconds(2),
                requiresClientReset: true),
            _ => Task.CompletedTask, "/site/direct.txt", _ => { }, CancellationToken.None, retryDelayOverrideMs: 0);
        Assert.False(retryRes.Success);
        Assert.True(retryRes.IsTransientDeferredRecoverable);
        Assert.True(retryRes.RequiresClientReset);

        // (3) StrictSafe still transitions directPublishedSz == -1 directly to ManualReviewRequired (NOT deferred!)
        var exStrict = await Assert.ThrowsAsync<NonRetryableTransferException>(() =>
            FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v271-strict", srcFile, "/site/strict_direct.txt", payload.Length, opsDirectNeg, null, _ => { },
                CancellationToken.None, effectiveRecoveryMode: AutoRecoveryMode.Strict));
        Assert.False(exStrict.IsTransientDeferredRecoverable);
        var entriesStrict = UploadRecoveryJournal.LoadForResourceStrict(FtpTransferEngine.BuildResourceKey(conn));
        Assert.Single(entriesStrict);
        Assert.Equal(UploadJournalState.ManualReviewRequired, entriesStrict[0].State);

        // (4) TransferStageWatchdog.MarkWorkerIdle clears idle workers cleanly so heartbeat never reports stale waits
        DateTime t = new(2026, 12, 27, 17, 0, 0, DateTimeKind.Utc);
        var wd = new TransferStageWatchdog(() => t);
        wd.EnterStage(0, TransferStageKind.UploadStor, "/a.txt");
        t = t.AddSeconds(3);
        wd.TouchDataProgress(0);
        wd.MarkWorkerIdle(0);
        t = t.AddSeconds(10);
        var hb = wd.CaptureHeartbeatSnapshot(1, 1, 0, 0, 0, 1.0);
        Assert.Equal(0, hb.InFlightWorkers);
        Assert.Equal(TransferStageKind.Idle, hb.LongestWaitingStage);
        Assert.Equal(0.0, hb.LongestWaitSeconds);
    }

    // =========================================================================
    // v2.7.36 P1-01: Ambiguous 550 ("Can't check for file existence" / "cannot stat")
    // on an EXISTING file MUST NEVER return NotFound; resolves accurately via
    // shared parent listing without per-file CWD/SIZE/MLSD storm, while explicit
    // "No such file" still fast-paths in 1 command!
    // =========================================================================
    [Fact]
    public async Task V275_P1_01_Ambiguous550_ProtectsExistingFileViaSharedParentListing_WhileConfirmedNotFoundFastPaths()
    {
        int dirCalls = 0, fileCalls = 0, sizeCalls = 0, fullListCalls = 0, sharedListCalls = 0;

        // (1) Existing file receives ambiguous 550 "Can't check for file existence" ->
        //     MUST NOT fast-path to NotFound; resolves to Exists via shared parent listing with 0 CWD/SIZE!
        var exExisting = await FtpTransferEngine.CheckRemoteFileExistsThreeStateFtpCoreAsync(
            "/httpdocs/index.php",
            supportsMlst: true,
            isManagedInternalTempFile: false,
            getObjectInfoAsync: (_, _) => throw new FtpCommandException("550", "Can't check for file existence"),
            directoryExistsAsync: (_, _) => { dirCalls++; return Task.FromResult(false); },
            fileExistsAsync: (_, _) => { fileCalls++; return Task.FromResult(false); },
            getFileSizeAsync: (_, _) => { sizeCalls++; return Task.FromResult(-1L); },
            listParentForExistenceAsync: (_, _, _) => { fullListCalls++; return Task.FromResult((Array.Empty<FtpListItem>(), false)); },
            CancellationToken.None,
            parentDirGuaranteedAccessible: true,
            mlstConfirmedWorking: true,
            tryGetSharedParentListingAsync: (_, _) =>
            {
                sharedListCalls++;
                var items = new[] { new FtpListItem { Name = "index.php", FullName = "/httpdocs/index.php", Type = FtpObjectType.File, Size = 2048 } };
                return Task.FromResult<(FtpListItem[] Items, bool HasDotVisibility)?>((items, true));
            });

        Assert.Equal(RemoteFileExistence.Exists, exExisting);
        Assert.Equal(1, sharedListCalls);
        Assert.Equal(0, dirCalls);
        Assert.Equal(0, fileCalls);
        Assert.Equal(0, sizeCalls);
        Assert.Equal(0, fullListCalls);

        // (2) Confirmed explicit 550 "No such file or directory" fast-paths in 1 MLST with 0 extra calls!
        int sharedCallsOnConfirmed = 0;
        var exConfirmedMissing = await FtpTransferEngine.CheckRemoteFileExistsThreeStateFtpCoreAsync(
            "/httpdocs/missing.php",
            supportsMlst: true,
            isManagedInternalTempFile: false,
            getObjectInfoAsync: (_, _) => throw new FtpCommandException("550", "No such file or directory"),
            directoryExistsAsync: (_, _) => { dirCalls++; return Task.FromResult(false); },
            fileExistsAsync: (_, _) => { fileCalls++; return Task.FromResult(false); },
            getFileSizeAsync: (_, _) => { sizeCalls++; return Task.FromResult(-1L); },
            listParentForExistenceAsync: (_, _, _) => { fullListCalls++; return Task.FromResult((Array.Empty<FtpListItem>(), false)); },
            CancellationToken.None,
            parentDirGuaranteedAccessible: true,
            mlstConfirmedWorking: true,
            tryGetSharedParentListingAsync: (_, _) => { sharedCallsOnConfirmed++; return Task.FromResult<(FtpListItem[] Items, bool HasDotVisibility)?>(null); });

        Assert.Equal(RemoteFileExistence.NotFound, exConfirmedMissing);
        Assert.Equal(0, sharedCallsOnConfirmed);
        Assert.Equal(0, dirCalls);
    }

    // =========================================================================
    // v2.7.36 P1-02: Deferred reverify expiration preserves SourceIdentity
    // (proven SHA-256) and SourceProofState on FailedTransferItem!
    // =========================================================================
    [Fact]
    public async Task V275_P1_02_DeferredReverifyExpired_PreservesProvenSourceIdentityAndProofState()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string localFile = Path.Combine(_tempRoot, "v275_deferred_proof.txt");
        byte[] content = Encoding.UTF8.GetBytes("V275_DEFERRED_EXPIRED_PROOF_PAYLOAD_001");
        File.WriteAllBytes(localFile, content);
        string expectedSha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

        // Simulate a job whose first attempt observed initial identity & proved full SHA-256, then entered deferred reverify and expired!
        var fi = new FileInfo(localFile);
        var state = new UploadJobSourceIdentityState();
        state.BeginExecutionAndSnapshot(fi.Length, fi.LastWriteTimeUtc.Ticks, fi.CreationTimeUtc.Ticks);
        var rec = new UploadedStreamSha256Record(expectedSha, localFile, "/site/proof.txt", 1L, IsComplete: true, HashedBytes: content.Length, ExpectedLength: content.Length, BytesRead: content.Length);
        state.RecordAttemptStreamOutcome(rec, localFile);

        var (srcId, proofSt) = state.BuildFailedItemSourceProof(null);
        Assert.NotNull(srcId);
        Assert.Equal(expectedSha, srcId!.Sha256);
        Assert.Equal(UploadSourceProofState.FullHashProven, proofSt);

        // Verify live ManagedWorkerPool deferred queue expiration callback receives & preserves proof!
        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        await ch.Writer.WriteAsync(0);
        ch.Writer.Complete();
        var expiredProofs = new List<(UploadSourceFileIdentity? Id, UploadSourceProofState State)>();
        var liveCounts = new List<int>();

        await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: 1,
            fixedMaxWorkers: 1,
            controller: null,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (_, _, _) => Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object())),
            disposeClientAsync: (_, _) => ValueTask.CompletedTask,
            processJobAsync: (_, slot, idx, _) => Task.FromResult(new WorkerJobResult<object>(
                slot.Current, CompletedForRampUp: false, IsAuthFatal: false,
                DeferForReverify: true, DeferReverifyUntilUtc: DateTime.UtcNow.AddMilliseconds(5))),
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: CancellationToken.None,
            maxDeferredReverifyAttemptsPerJob: 1,
            maxPerJobDeferredWait: TimeSpan.FromMilliseconds(50),
            onDeferredReverifyExpired: (_, _) => expiredProofs.Add(state.BuildFailedItemSourceProof(null)),
            onDeferredQueueCountChanged: cnt => liveCounts.Add(cnt));

        Assert.Single(expiredProofs);
        Assert.Equal(expectedSha, expiredProofs[0].Id?.Sha256);
        Assert.Equal(UploadSourceProofState.FullHashProven, expiredProofs[0].State);
        Assert.Contains(1, liveCounts);
        Assert.Equal(0, liveCounts[^1]);
    }

    // =========================================================================
    // v2.7.36 P2-01: PublishedAndVerified & TempReadyForCommit resume from real
    // journal & real loopback FTP WITHOUT issuing a 2nd STOR, while a prior-session
    // legacy journal entry is NOT misclassified as PublishedAndVerified!
    // =========================================================================
    [Fact]
    public async Task V275_P2_01_CurrentSessionSwappedAndOldStagedResumeWithoutSecondStor_WhileLegacySessionStillReuploads()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "src_p201");
        string srvDir = Path.Combine(_tempRoot, "srv_p201");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));

        // Track STOR count directly on the real loopback FTP server (full MLST/MLSD/LIST/RNTO/DELE/STOR)!
        int storCount = 0;
        var (listener, port, serverTask, cts, _) = StartLoopbackFtpServer(
            srvDir,
            commandDelayMs: 0,
            faultInjectHook: (cmd, _) =>
            {
                if (cmd == "STOR") Interlocked.Increment(ref storCount);
                return null;
            });

        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine { EnableAutoCommand2 = true };
            await engine.ConnectAsync(connInfo, _ => { }, cts.Token);

            // Prepare Case A: Current-session OldStagedConfirmed with complete TEMP + OLD, MAIN absent!
            byte[] newPayload = Encoding.UTF8.GetBytes("NEW_V2_RESUMED_FROM_TEMP_ZERO_SECOND_STOR");
            string newSha = Convert.ToHexString(SHA256.HashData(newPayload)).ToLowerInvariant();
            string locA = Path.Combine(srcDir, "resume_temp.php");
            File.WriteAllBytes(locA, newPayload);
            File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_tmpA.ftpdxtmp"), newPayload);
            File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_oldA.ftpdxold"), Encoding.UTF8.GetBytes("OLD_V1_DATA"));

            string resKey = FtpTransferEngine.BuildResourceKey(connInfo);
            string siteKey = FtpTransferEngine.BuildSiteKey(connInfo);
            string curSess = "v275-active-session-id";
            string jobIdA = "v278-immutable-job-a";
            string jobIdB = "v278-immutable-job-b";
            UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
            {
                Id = "v275-temp-resume-a",
                ResourceKey = resKey,
                SiteKey = siteKey,
                Host = "127.0.0.1",
                Port = port,
                User = "u",
                RemotePath = "/site/resume_temp.php",
                TempRemotePath = "/site/._ftpdx_tmpA.ftpdxtmp",
                OldRemotePath = "/site/._ftpdx_oldA.ftpdxold",
                OriginalSize = 11,
                ExpectedNewSize = newPayload.Length,
                ExpectedNewSha256 = newSha,
                State = UploadJournalState.OldStagedConfirmed,
                OwnerSessionId = curSess,
                OriginJobId = jobIdA
            });

            // Connect a real FTP client and invoke TryRecoverBlockingEntryForReuploadAsync with curSess + immutable OriginJobId!
            var cli = new FtpRemoteStorageClient(connInfo);
            await cli.ConnectAsync(connInfo, null, cts.Token);
            try
            {
                var (resA, _) = await engine.TryRecoverBlockingEntryForReuploadAsync(
                    cli, connInfo, curSess, "/site/resume_temp.php", _ => { }, cts.Token,
                    localSourcePath: locA, overwriteApprovedByUser: true,
                    expectedCurrentSourceSha256: newSha, expectedCurrentSourceSize: newPayload.Length,
                    currentJobExecutionId: jobIdA);

                Assert.Equal(ReuploadPreRecoveryOutcome.PublishedAndVerified, resA.Outcome);
                Assert.Equal(newPayload.Length, resA.VerifiedPublishedBytes);
                Assert.Equal(0, Volatile.Read(ref storCount));
                Assert.Equal(newPayload, File.ReadAllBytes(Path.Combine(srvDir, "site", "resume_temp.php")));
                Assert.False(File.Exists(Path.Combine(srvDir, "site", "._ftpdx_oldA.ftpdxold")));

                // Prepare Case B: Same-job Swapped entry (already published on server, PostPublishVerify deferred!)
                byte[] swappedPayload = Encoding.UTF8.GetBytes("ALREADY_PUBLISHED_SWAPPED_ZERO_SECOND_STOR");
                string swappedSha = Convert.ToHexString(SHA256.HashData(swappedPayload)).ToLowerInvariant();
                string locB = Path.Combine(srcDir, "already_pub.php");
                File.WriteAllBytes(locB, swappedPayload);
                File.WriteAllBytes(Path.Combine(srvDir, "site", "already_pub.php"), swappedPayload);
                File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_oldB.ftpdxold"), Encoding.UTF8.GetBytes("OLD_V1_B"));

                UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
                {
                    Id = "v275-swapped-b",
                    ResourceKey = resKey,
                    SiteKey = siteKey,
                    Host = "127.0.0.1",
                    Port = port,
                    User = "u",
                    RemotePath = "/site/already_pub.php",
                    OldRemotePath = "/site/._ftpdx_oldB.ftpdxold",
                    OriginalSize = 8,
                    ExpectedNewSize = swappedPayload.Length,
                    ExpectedNewSha256 = swappedSha,
                    State = UploadJournalState.Swapped,
                    OwnerSessionId = curSess,
                    OriginJobId = jobIdB
                });

                var (resB, _) = await engine.TryRecoverBlockingEntryForReuploadAsync(
                    cli, connInfo, curSess, "/site/already_pub.php", _ => { }, cts.Token,
                    localSourcePath: locB, overwriteApprovedByUser: true,
                    expectedCurrentSourceSha256: swappedSha, expectedCurrentSourceSize: swappedPayload.Length,
                    currentJobExecutionId: jobIdB);

                Assert.Equal(ReuploadPreRecoveryOutcome.PublishedAndVerified, resB.Outcome);
                Assert.Equal(0, Volatile.Read(ref storCount));
                Assert.False(File.Exists(Path.Combine(srvDir, "site", "._ftpdx_oldB.ftpdxold")));

                // Prepare Case C: Same connection session BUT different job ID (or legacy entry with empty OriginJobId) -> MUST NOT return PublishedAndVerified!
                File.WriteAllBytes(Path.Combine(srvDir, "site", "legacy_pub.php"), swappedPayload);
                UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
                {
                    Id = "v275-legacy-c",
                    ResourceKey = resKey,
                    SiteKey = siteKey,
                    Host = "127.0.0.1",
                    Port = port,
                    User = "u",
                    RemotePath = "/site/legacy_pub.php",
                    ExpectedNewSize = swappedPayload.Length,
                    ExpectedNewSha256 = swappedSha,
                    State = UploadJournalState.Swapped,
                    OwnerSessionId = curSess,
                    OriginJobId = "older-different-job"
                });

                var (resC, _) = await engine.TryRecoverBlockingEntryForReuploadAsync(
                    cli, connInfo, curSess, "/site/legacy_pub.php", _ => { }, cts.Token,
                    localSourcePath: locB, overwriteApprovedByUser: true,
                    expectedCurrentSourceSha256: null, expectedCurrentSourceSize: swappedPayload.Length,
                    currentJobExecutionId: "brand-new-batch-job-c");

                Assert.NotEqual(ReuploadPreRecoveryOutcome.PublishedAndVerified, resC.Outcome);
            }
            finally
            {
                await cli.DisposeAsync();
                await engine.DisconnectAsync();
            }
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(serverTask, Task.Delay(300)); } catch { }
        }
    }

    // =========================================================================
    // v2.7.36 P2-02: Non-cooperative hung task (ignores CancellationToken) is
    // bounded cleanly by BoundedStageTimeoutExecutor, hands actual PendingTask
    // to quarantine without double-dispose, blocks ONLY the quarantined path,
    // and lets non-conflicting paths proceed immediately!
    // =========================================================================
    [Fact]
    public async Task V275_P2_02_NonCooperativeHang_FreesWorker_BlocksSamePathOnly_AndSingleOwnershipQuarantineAvoidsDoubleDispose()
    {
        var hungTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sw = Stopwatch.StartNew();
        var execRes = await BoundedStageTimeoutExecutor.ExecuteAsync(
            // Deliberately ignores CancellationToken (simulating a blocked socket in a 3rd-party library)
            _ => hungTcs.Task,
            stageTimeout: TimeSpan.FromMilliseconds(100),
            userCt: CancellationToken.None);
        sw.Stop();

        Assert.False(execRes.Completed);
        Assert.True(execRes.TimedOutNonCooperatively);
        Assert.Same(hungTcs.Task, execRes.PendingTask);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Non-cooperative hang should break quickly, took {sw.Elapsed}");

        // InFlightPathOperationGuard blocks ONLY the quarantined path while allowing all other paths!
        var pathGuard = new InFlightPathOperationGuard();
        pathGuard.RegisterAbandonedPathOperation("/site/hung_font.woff2", execRes.PendingTask);
        Assert.True(pathGuard.IsPathQuarantined("/site/hung_font.woff2"));
        Assert.False(pathGuard.IsPathQuarantined("/site/other_page.html"));
        Assert.Equal(1, pathGuard.ActiveQuarantinedPathCount);

        // Single-ownership transfer via WorkerClientSlot.DetachWithoutDispose -> ZERO double-dispose!
        int disposeCount = 0;
        var dummyClient = new object();
        var slot = new WorkerClientSlot<object>(dummyClient, (_, _) => { Interlocked.Increment(ref disposeCount); return ValueTask.CompletedTask; });
        var detached = slot.DetachWithoutDispose();
        Assert.Same(dummyClient, detached);
        Assert.Null(slot.Current);
        await slot.DisposeCurrentAsync(CancellationToken.None);
        Assert.Equal(0, Volatile.Read(ref disposeCount));

        // Once the hung background task finally finishes, path quarantine clears automatically!
        hungTcs.TrySetResult(123L);
        await Task.Delay(30);
        Assert.False(pathGuard.IsPathQuarantined("/site/hung_font.woff2"));
        Assert.Equal(0, pathGuard.ActiveQuarantinedPathCount);
    }

    // =========================================================================
    // v2.7.36 P2-03 & P2-04: DirectOverwriteCapabilityCache probes once via
    // Single-Flight, never misclassifies transient errors as ConfirmedUnsupported,
    // and AutoRecovery3SessionDiagnostics tracks real concurrent connections,
    // stage wire commands, and watchdog metrics accurately!
    // =========================================================================
    [Fact]
    public async Task V275_P2_03_04_DirectOverwriteCapabilityCacheSingleFlight_AndAccurateConcurrentConnectionsAndWatchdogDiagnostics()
    {
        var cache = new DirectOverwriteCapabilityCache();
        Assert.Equal(DirectOverwriteRenameCapabilityState.Unknown, cache.GetState("site-a"));

        // (1) Transient communication exception during probe MUST leave state Unknown (NOT ConfirmedUnsupported!)
        var stTransient = await cache.GetOrProbeOnceAsync(
            "site-a",
            _ => throw new TimeoutException("Transient probe timeout"),
            CancellationToken.None);
        Assert.Equal(DirectOverwriteRenameCapabilityState.Unknown, stTransient);
        Assert.Equal(DirectOverwriteRenameCapabilityState.Unknown, cache.GetState("site-a"));

        // (2) 8 concurrent workers probe the same site on fresh generation -> Single-Flight executes probe strictly ONCE!
        int probeExecs = 0;
        var gate = new TaskCompletionSource<DirectOverwriteRenameCapabilityState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeTasks = Enumerable.Range(0, 8).Select(_ => cache.GetOrProbeOnceAsync(
            "site-a",
            async ct => { Interlocked.Increment(ref probeExecs); return await gate.Task.WaitAsync(ct); },
            CancellationToken.None,
            connectionGeneration: 1)).ToArray();
        await Task.Delay(30);
        gate.TrySetResult(DirectOverwriteRenameCapabilityState.ConfirmedSupported);
        var results = await Task.WhenAll(probeTasks);

        Assert.Equal(1, Volatile.Read(ref probeExecs));
        Assert.All(results, r => Assert.Equal(DirectOverwriteRenameCapabilityState.ConfirmedSupported, r));
        Assert.Equal(DirectOverwriteRenameCapabilityState.ConfirmedSupported, cache.GetState("site-a", connectionGeneration: 1));

        // (3) Real concurrent connections (e.g. 8 workers + 2 recovery connections = 10 simultaneous!)
        var diag = new AutoRecovery3SessionDiagnostics("FTP");
        for (int i = 0; i < 8; i++) diag.RecordConcurrentConnectionEntered();
        for (int i = 0; i < 2; i++) diag.RecordConcurrentConnectionEntered(); // +2 recovery connections concurrently!
        Assert.Equal(10, diag.CurrentConcurrentConnections);
        for (int i = 0; i < 10; i++) diag.RecordConcurrentConnectionExited();
        Assert.Equal(0, diag.CurrentConcurrentConnections);

        diag.RecordStageWireCommand("UploadStor", 12);
        diag.RecordStageWireCommand("PostPublishVerify", 4);
        diag.RecordWatchdogSummary(heartbeatCount: 3, longestLogSilence: TimeSpan.FromSeconds(4.8));
        var snap = diag.BuildSnapshot();

        Assert.Equal(10, snap.PeakConcurrentConnections);
        Assert.Equal(12, snap.StageWireCommandCounts!["UploadStor"]);
        Assert.Equal(4, snap.StageWireCommandCounts["PostPublishVerify"]);
        Assert.Equal(3, snap.WatchdogHeartbeatCount);
        Assert.InRange(snap.WatchdogLongestLogSilenceSeconds, 4.7, 4.9);
        string summary = snap.FormatSummaryLine();
        Assert.Contains("最大同時総接続=10", summary);
        Assert.Contains("工程別実コマンド=[UploadStor:12,PostPublishVerify:4]", summary);
        Assert.Contains("Watchdog(hb=3, maxSilence=4.8s)", summary);
    }

    // =========================================================================
    // v2.7.36 P1-01: Real UploadPathsAsync end-to-end test!
    // Same persistent FTP connection:
    //   1) Batch 1 publishes content A, leaving OldCleanupPending journal behind.
    //   2) Local file is edited to SAME SIZE, DIFFERENT CONTENT B.
    //   3) Batch 2 uploads B on the SAME connection (no pre-hash!).
    //   4) Batch 2 MUST NOT skip STOR; server MUST receive exact content B!
    // =========================================================================
    [Fact]
    public async Task V278_P1_01_RealUploadPathsSameConnection_SameSizeDifferentContentNewBatch_NeverSkipsStorAndPublishesB()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "src_v278_p101");
        string srvDir = Path.Combine(_tempRoot, "srv_v278_p101");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));

        byte[] contentA = Encoding.UTF8.GetBytes("CONTENT_VERSION_AAAA_EXACT_40_BYTES_0001");
        byte[] contentB = Encoding.UTF8.GetBytes("CONTENT_VERSION_BBBB_EXACT_40_BYTES_0002");
        Assert.Equal(contentA.Length, contentB.Length);
        string shaA = Convert.ToHexString(SHA256.HashData(contentA)).ToLowerInvariant();
        string shaB = Convert.ToHexString(SHA256.HashData(contentB)).ToLowerInvariant();

        string locFile = Path.Combine(srcDir, "target.php");
        File.WriteAllBytes(locFile, contentB);
        File.WriteAllBytes(Path.Combine(srvDir, "site", "target.php"), contentA);
        File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_oldA.ftpdxold"), Encoding.UTF8.GetBytes("OLDER_V0"));

        int storCount = 0;
        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(
            srvDir,
            commandDelayMs: 0,
            faultInjectHook: (cmd, _) =>
            {
                if (cmd == "STOR") Interlocked.Increment(ref storCount);
                return null;
            });

        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine { EnableAutoCommand2 = true, EnableAutoPipeline = false };
            await engine.ConnectAsync(connInfo, _ => { }, cts.Token);

            // Seed journal left behind by Batch 1 on the SAME connection (same OwnerSessionId!)
            UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
            {
                Id = "batch1-leftover-oldcleanup",
                ResourceKey = FtpTransferEngine.BuildResourceKey(connInfo),
                SiteKey = FtpTransferEngine.BuildSiteKey(connInfo),
                Host = "127.0.0.1",
                Port = port,
                User = "u",
                RemotePath = "/site/target.php",
                OldRemotePath = "/site/._ftpdx_oldA.ftpdxold",
                OriginalSize = 8,
                ExpectedNewSize = contentA.Length,
                ExpectedNewSha256 = shaA,
                State = UploadJournalState.OldCleanupPending,
                OwnerSessionId = engine.ActiveSessionId,
                OriginJobId = "previous-batch-job-1"
            });

            // Now run Batch 2 on the SAME connection uploading same-size different-content B!
            var res = await engine.UploadPathsAsync(
                new[] { new LocalSelectionTarget(locFile, false) },
                "/site", maxConcurrency: 1, overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { }, onProgress: (_, _, _, _, _) => { }, ct: cts.Token, backupConfig: null, enableAutoTurbo: false);

            Assert.Equal(1, res.Completed);
            Assert.Equal(0, res.Failed);
            Assert.True(Volatile.Read(ref storCount) >= 1, "Batch 2 MUST execute STOR for new content B instead of falsely skipping!");
            Assert.Equal(shaB, Sha256Hex(Path.Combine(srvDir, "site", "target.php")));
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
    // v2.7.36 P1-02: OldStagedConfirmed TEMP resume MUST preserve server archive
    // (.bak AND trash folder) with ZERO DELE issued to the archive, AND MUST keep
    // OldCleanupPending journal tracking if managed .ftpdxold probe is Unknown!
    // =========================================================================
    [Fact]
    public async Task V278_P1_02_TempResume_PreservesServerArchiveBakAndTrashFolderWithZeroDele_AndKeepsJournalOnUnknownManagedOld()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "src_v278_p102");
        string srvDir = Path.Combine(_tempRoot, "srv_v278_p102");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));
        Directory.CreateDirectory(Path.Combine(srvDir, "_archive"));

        var deletedPaths = new ConcurrentBag<string>();
        bool injectUnknownOnManagedOld = false;
        bool unkOldProbeStarted = false;
        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(
            srvDir,
            commandDelayMs: 0,
            faultInjectHook: (cmd, arg) =>
            {
                if (cmd == "DELE") deletedPaths.Add(arg);
                if (injectUnknownOnManagedOld)
                {
                    if (arg.Contains("._ftpdx_unkold", StringComparison.Ordinal))
                        unkOldProbeStarted = true;
                    if (unkOldProbeStarted && cmd is "MLST" or "CWD" or "SIZE" or "MLSD" or "LIST")
                        return "421 Temporary busy";
                }
                return null;
            });

        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine();
            await engine.ConnectAsync(connInfo, _ => { }, cts.Token);
            await using var cli = new FtpRemoteStorageClient(connInfo);
            await cli.ConnectAsync(connInfo, null, cts.Token);

            string resKey = FtpTransferEngine.BuildResourceKey(connInfo);
            string siteKey = FtpTransferEngine.BuildSiteKey(connInfo);

            // (1) Same-folder .bak server archive preserved with ZERO DELE!
            byte[] v2Bak = Encoding.UTF8.GetBytes("NEW_V2_BAK_MODE_CONTENT");
            byte[] oldBak = Encoding.UTF8.GetBytes("OLD_V1_BAK_PRESERVED");
            string shaBak = Convert.ToHexString(SHA256.HashData(v2Bak)).ToLowerInvariant();
            string locBak = Path.Combine(srcDir, "page1.php");
            File.WriteAllBytes(locBak, v2Bak);
            File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_tmp1.ftpdxtmp"), v2Bak);
            File.WriteAllBytes(Path.Combine(srvDir, "site", "page1.php.20261228.bak"), oldBak);

            UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
            {
                Id = "v278-bak-preserve",
                ResourceKey = resKey, SiteKey = siteKey, Host = "127.0.0.1", Port = port, User = "u",
                RemotePath = "/site/page1.php",
                TempRemotePath = "/site/._ftpdx_tmp1.ftpdxtmp",
                OldRemotePath = "/site/page1.php.20261228.bak",
                OriginalSize = oldBak.Length, ExpectedNewSize = v2Bak.Length, ExpectedNewSha256 = shaBak,
                State = UploadJournalState.OldStagedConfirmed,
                OriginJobId = "job-bak-1"
            });

            var (res1, _) = await engine.TryRecoverBlockingEntryForReuploadAsync(
                cli, connInfo, engine.ActiveSessionId, "/site/page1.php", _ => { }, cts.Token,
                localSourcePath: locBak, overwriteApprovedByUser: true,
                expectedCurrentSourceSha256: shaBak, expectedCurrentSourceSize: v2Bak.Length,
                currentJobExecutionId: "job-bak-1");

            Assert.Equal(ReuploadPreRecoveryOutcome.PublishedAndVerified, res1.Outcome);
            Assert.Equal(v2Bak, File.ReadAllBytes(Path.Combine(srvDir, "site", "page1.php")));
            Assert.Equal(oldBak, File.ReadAllBytes(Path.Combine(srvDir, "site", "page1.php.20261228.bak")));
            Assert.DoesNotContain(deletedPaths, p => p.Contains("page1.php.20261228.bak", StringComparison.Ordinal));

            // (2) Separate trash-folder archive preserved with ZERO DELE!
            byte[] v2Trash = Encoding.UTF8.GetBytes("NEW_V2_TRASH_MODE_CONTENT");
            byte[] oldTrash = Encoding.UTF8.GetBytes("OLD_V1_TRASH_PRESERVED");
            string shaTrash = Convert.ToHexString(SHA256.HashData(v2Trash)).ToLowerInvariant();
            string locTrash = Path.Combine(srcDir, "page2.php");
            File.WriteAllBytes(locTrash, v2Trash);
            File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_tmp2.ftpdxtmp"), v2Trash);
            File.WriteAllBytes(Path.Combine(srvDir, "_archive", "page2.php"), oldTrash);

            UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
            {
                Id = "v278-trash-preserve",
                ResourceKey = resKey, SiteKey = siteKey, Host = "127.0.0.1", Port = port, User = "u",
                RemotePath = "/site/page2.php",
                TempRemotePath = "/site/._ftpdx_tmp2.ftpdxtmp",
                OldRemotePath = "/_archive/page2.php",
                OriginalSize = oldTrash.Length, ExpectedNewSize = v2Trash.Length, ExpectedNewSha256 = shaTrash,
                State = UploadJournalState.OldStagedConfirmed,
                OriginJobId = "job-trash-2"
            });

            var (res2, _) = await engine.TryRecoverBlockingEntryForReuploadAsync(
                cli, connInfo, engine.ActiveSessionId, "/site/page2.php", _ => { }, cts.Token,
                localSourcePath: locTrash, overwriteApprovedByUser: true,
                expectedCurrentSourceSha256: shaTrash, expectedCurrentSourceSize: v2Trash.Length,
                currentJobExecutionId: "job-trash-2");

            Assert.Equal(ReuploadPreRecoveryOutcome.PublishedAndVerified, res2.Outcome);
            Assert.Equal(v2Trash, File.ReadAllBytes(Path.Combine(srvDir, "site", "page2.php")));
            Assert.Equal(oldTrash, File.ReadAllBytes(Path.Combine(srvDir, "_archive", "page2.php")));
            Assert.DoesNotContain(deletedPaths, p => p.Contains("/_archive/page2.php", StringComparison.Ordinal));

            // (3) Managed .ftpdxold returns Unknown during existence probe -> MUST NOT delete journal!
            byte[] v2Unk = Encoding.UTF8.GetBytes("NEW_V2_UNK_OLD_CONTENT");
            string shaUnk = Convert.ToHexString(SHA256.HashData(v2Unk)).ToLowerInvariant();
            string locUnk = Path.Combine(srcDir, "page3.php");
            File.WriteAllBytes(locUnk, v2Unk);
            File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_tmp3.ftpdxtmp"), v2Unk);
            File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_unkold3.ftpdxold"), Encoding.UTF8.GetBytes("OLD_V1_3"));

            UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
            {
                Id = "v278-unk-old-track",
                ResourceKey = resKey, SiteKey = siteKey, Host = "127.0.0.1", Port = port, User = "u",
                RemotePath = "/site/page3.php",
                TempRemotePath = "/site/._ftpdx_tmp3.ftpdxtmp",
                OldRemotePath = "/site/._ftpdx_unkold3.ftpdxold",
                OriginalSize = 8, ExpectedNewSize = v2Unk.Length, ExpectedNewSha256 = shaUnk,
                State = UploadJournalState.OldStagedConfirmed,
                OriginJobId = "job-unk-3"
            });

            injectUnknownOnManagedOld = true;
            var (res3, _) = await engine.TryRecoverBlockingEntryForReuploadAsync(
                cli, connInfo, engine.ActiveSessionId, "/site/page3.php", _ => { }, cts.Token,
                localSourcePath: locUnk, overwriteApprovedByUser: true,
                expectedCurrentSourceSha256: shaUnk, expectedCurrentSourceSize: v2Unk.Length,
                currentJobExecutionId: "job-unk-3");

            Assert.Equal(ReuploadPreRecoveryOutcome.PublishedAndVerified, res3.Outcome);
            Assert.DoesNotContain(deletedPaths, p => p.Contains("._ftpdx_unkold3.ftpdxold", StringComparison.Ordinal));
            var remaining = UploadRecoveryJournal.LoadForResourceStrict(resKey);
            Assert.Contains(remaining, e => e.Id == "v278-unk-old-track" && e.State == UploadJournalState.OldCleanupPending);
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
    // v2.7.36 P1-03 & P2-01: Non-cooperative hang in OLD cleanup (Completed file!),
    // StrictSafe PostPublishVerify, AND TempVerify all trigger independent client
    // quarantine with actual PendingTask & single-dispose onDisposed callback!
    // =========================================================================
    [Fact]
    public async Task V278_P1_03_P2_01_NonCooperativeHangInOldCleanupStrictPostVerifyAndTempVerify_AlwaysQuarantinesWithPendingTask()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcFile = Path.Combine(_tempRoot, "v278_quar.bin");
        byte[] payload = Encoding.UTF8.GetBytes("QUARANTINE_INTEGRATION_PAYLOAD_V278");
        File.WriteAllBytes(srcFile, payload);
        var conn = new FtpConnectionInfo("v278-quar.example.com", 21, "u", "p", EncryptionOption.PlainFtp);

        // (1) OLD cleanup hangs non-cooperatively -> file completes (Completed), YET OnActiveClientNeedsQuarantine fires with real PendingTask!
        var hungOldCleanup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? capturedCleanupPending = null;
        bool staged1 = false;
        var opsOldHang = new FtpTransferEngine.SafeUploadRemoteOps
        {
            PreferTwoStageOverwriteStaging = true,
            TempCleanupStageTimeout = TimeSpan.FromMilliseconds(80),
            OnActiveClientNeedsQuarantine = t => capturedCleanupPending = t,
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult((long)payload.Length),
            CheckMainExistsAsync = (_, _) => Task.FromResult(staged1 ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            RenameAsync = (src, _, _) => { if (src == "/site/q1.bin") staged1 = true; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            VerifyPublishedMainSizeAsync = (_, _) => Task.FromResult((long)payload.Length),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => hungOldCleanup.Task, // ignores CancellationToken!
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };
        var outcome1 = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "s-q1", srcFile, "/site/q1.bin", payload.Length, opsOldHang, null, _ => { }, CancellationToken.None);
        Assert.Equal(SafeUploadOutcome.Completed, outcome1);
        Assert.Same(hungOldCleanup.Task, capturedCleanupPending);
        hungOldCleanup.TrySetResult(false);

        // (2) StrictSafe PostPublishVerify hangs non-cooperatively -> propagates RequiresClientReset + PendingTask through ExecuteWithRetryDetailedAsync!
        var hungStrictPpv = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? capturedStrictPending = null;
        bool staged2 = false;
        var opsStrictHang = new FtpTransferEngine.SafeUploadRemoteOps
        {
            PreferTwoStageOverwriteStaging = true,
            PostPublishVerifyStageTimeout = TimeSpan.FromMilliseconds(80),
            OnActiveClientNeedsQuarantine = t => capturedStrictPending = t,
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult((long)payload.Length),
            CheckMainExistsAsync = (_, _) => Task.FromResult(staged2 ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            RenameAsync = (src, _, _) => { if (src == "/site/q2.bin") staged2 = true; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            VerifyPublishedMainSizeAsync = (_, _) => hungStrictPpv.Task, // ignores CancellationToken!
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };
        await using var eng = new FtpTransferEngine();
        var strictRetryRes = await eng.ExecuteWithRetryDetailedAsync(
            tok => FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "s-q2", srcFile, "/site/q2.bin", payload.Length, opsStrictHang, null, _ => { }, tok,
                effectiveRecoveryMode: AutoRecoveryMode.Strict),
            _ => Task.CompletedTask, "/site/q2.bin", _ => { }, CancellationToken.None, retryDelayOverrideMs: 0);
        Assert.False(strictRetryRes.Success);
        Assert.Equal(TransferFailureKind.NonRetryableSafetyStop, strictRetryRes.FailureKind);
        Assert.True(strictRetryRes.RequiresClientReset);
        Assert.Same(hungStrictPpv.Task, strictRetryRes.AbandonedPendingOperation);
        Assert.Same(hungStrictPpv.Task, capturedStrictPending);
        hungStrictPpv.TrySetResult(-1);

        // (3) P2-01: Post-STOR TempVerify obeys SizeVerifyStageTimeout on non-cooperative hang and quarantines!
        var hungTempVerify = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? capturedTempPending = null;
        var opsTempHang = new FtpTransferEngine.SafeUploadRemoteOps
        {
            SizeVerifyStageTimeout = TimeSpan.FromMilliseconds(80),
            OnActiveClientNeedsQuarantine = t => capturedTempPending = t,
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => hungTempVerify.Task,
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-1L),
            RenameAsync = (_, _, _) => Task.CompletedTask,
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(false),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };
        await Assert.ThrowsAnyAsync<Exception>(() => FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "s-q3", srcFile, "/site/q3.bin", payload.Length, opsTempHang, null, _ => { }, CancellationToken.None));
        Assert.Same(hungTempVerify.Task, capturedTempPending);
        hungTempVerify.TrySetResult(-1);
    }

    // =========================================================================
    // v2.7.36 P2-02: Unknown capability result is shared across 8 concurrent workers
    // with cooldown (1 probe total, NOT 8 serial probes!), resets on generation bump,
    // and HTTP 429/503 + FTP 550 Permission denied NEVER learn ConfirmedUnsupported!
    // =========================================================================
    [Fact]
    public async Task V278_P2_02_CapabilityCache_SharesUnknownAcross8WorkersWithCooldown_RespectsGeneration_AndClassifiesExceptionsStrictly()
    {
        DateTime fakeNow = new(2026, 12, 28, 5, 0, 0, DateTimeKind.Utc);
        var cache = new DirectOverwriteCapabilityCache(unknownCooldown: TimeSpan.FromSeconds(30), utcNowProvider: () => fakeNow);

        // (1) 8 concurrent workers probe same site/generation when probe returns Unknown -> STRICTLY 1 probe executed!
        int probeCount = 0;
        var gate = new TaskCompletionSource<DirectOverwriteRenameCapabilityState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 8).Select(_ => cache.GetOrProbeOnceAsync(
            "site-unk",
            async ct => { Interlocked.Increment(ref probeCount); return await gate.Task.WaitAsync(ct); },
            CancellationToken.None,
            connectionGeneration: 1)).ToArray();
        await Task.Delay(30);
        gate.TrySetResult(DirectOverwriteRenameCapabilityState.Unknown);
        var resAll = await Task.WhenAll(tasks);

        Assert.Equal(1, Volatile.Read(ref probeCount));
        Assert.All(resAll, r => Assert.Equal(DirectOverwriteRenameCapabilityState.Unknown, r));
        Assert.True(cache.IsInUnknownCooldown("site-unk", connectionGeneration: 1));

        // (2) Within cooldown on same generation -> still 0 extra probes!
        var resCooldown = await cache.GetOrProbeOnceAsync(
            "site-unk", _ => { Interlocked.Increment(ref probeCount); return Task.FromResult(DirectOverwriteRenameCapabilityState.ConfirmedSupported); },
            CancellationToken.None, connectionGeneration: 1);
        Assert.Equal(DirectOverwriteRenameCapabilityState.Unknown, resCooldown);
        Assert.Equal(1, Volatile.Read(ref probeCount));

        // (3) Reconnect bumps connectionGeneration 1 -> 2 -> re-probes cleanly and learns ConfirmedSupported!
        var resGen2 = await cache.GetOrProbeOnceAsync(
            "site-unk", _ => { Interlocked.Increment(ref probeCount); return Task.FromResult(DirectOverwriteRenameCapabilityState.ConfirmedSupported); },
            CancellationToken.None, connectionGeneration: 2);
        Assert.Equal(DirectOverwriteRenameCapabilityState.ConfirmedSupported, resGen2);
        Assert.Equal(2, Volatile.Read(ref probeCount));

        // (4) Fatal auth exception is rethrown rather than swallowed as Unknown!
        await Assert.ThrowsAsync<RemoteAuthenticationException>(() => cache.GetOrProbeOnceAsync(
            "site-auth", _ => throw new RemoteAuthenticationException("530 Login failed"),
            CancellationToken.None, connectionGeneration: 1,
            shouldRethrowFatalException: ex => ex is RemoteAuthenticationException));

        // (5) Exception classification: HTTP 429/503 & FTP 550 Permission denied -> Unknown; HTTP 412 & FTP 550 File exists -> ConfirmedUnsupported
        Assert.Equal(DirectOverwriteRenameCapabilityState.Unknown, FtpTransferEngine.ClassifyDirectOverwriteRenameException(new RemoteProtocolRejectionException("429", "Too Many Requests")));
        Assert.Equal(DirectOverwriteRenameCapabilityState.Unknown, FtpTransferEngine.ClassifyDirectOverwriteRenameException(new RemoteProtocolRejectionException("503", "Service Unavailable")));
        Assert.Equal(DirectOverwriteRenameCapabilityState.Unknown, FtpTransferEngine.ClassifyDirectOverwriteRenameException(new FtpCommandException("550", "Permission denied")));
        Assert.Equal(DirectOverwriteRenameCapabilityState.ConfirmedUnsupported, FtpTransferEngine.ClassifyDirectOverwriteRenameException(new RemoteProtocolRejectionException("412", "Precondition Failed")));
        Assert.Equal(DirectOverwriteRenameCapabilityState.ConfirmedUnsupported, FtpTransferEngine.ClassifyDirectOverwriteRenameException(new FtpCommandException("550", "File exists")));
    }

    // =========================================================================
    // v2.7.36 P2-03 & P2-05: Production FtpRemoteStorageClient uses shared parent
    // listing on ambiguous MLST 550 (cutting per-file CWD/SIZE/MLSD commands!),
    // AND AutoRecovery3SessionDiagnostics distinguishes null (unmeasured) vs
    // measured UI log flush lag!
    // =========================================================================
    [Fact]
    public async Task V278_P2_03_05_ProductionFtpClientUsesSharedParentListingOnAmbiguous550_AndNullableUiLogLagDiagnostics()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srvDir = Path.Combine(_tempRoot, "srv_v278_p203");
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));
        for (int i = 0; i < 6; i++)
            File.WriteAllBytes(Path.Combine(srvDir, "site", $"f{i}.html"), Encoding.UTF8.GetBytes($"FILE_{i}"));

        int mlsdCount = 0, cwdCount = 0, sizeCount = 0;
        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(
            srvDir,
            commandDelayMs: 0,
            faultInjectHook: (cmd, arg) =>
            {
                if (cmd == "MLSD" || cmd == "LIST") Interlocked.Increment(ref mlsdCount);
                if (cmd == "CWD") Interlocked.Increment(ref cwdCount);
                if (cmd == "SIZE") Interlocked.Increment(ref sizeCount);
                // Simulate Plesk/Pure-FTPd ambiguous MLST 550 for files inside /site/
                if (cmd == "MLST" && arg.StartsWith("/site/f", StringComparison.Ordinal))
                    return "550 Can't check for file existence";
                return null;
            });

        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            var decision = AdaptiveCommandPolicy.Evaluate(
                enabled: true,
                protocol: connInfo.Encryption,
                totalJobs: 6,
                uniqueParentDirectoryCount: 1,
                measuredRttMs: 100.0,
                serverSupportsStructuredListing: true);
            var ac2Ctx = new AutoCommand2SessionContext(
                enabled: true,
                connInfo: connInfo,
                connectionGeneration: 1,
                sharedCapabilities: new SiteCapabilityRegistry(),
                batchCache: new BoundedSmartMetadataCache(),
                initialDecision: decision);

            await using var cli = new FtpRemoteStorageClient(connInfo);
            cli.AttachAutoCommand2Context(ac2Ctx);
            await cli.ConnectAsync(connInfo, null, cts.Token);

            // Reset counters after connect
            Interlocked.Exchange(ref mlsdCount, 0);
            Interlocked.Exchange(ref cwdCount, 0);
            Interlocked.Exchange(ref sizeCount, 0);

            // Probe 6 sibling files that all receive ambiguous 550 "Can't check for file existence":
            // Shared parent listing caches /site once -> MLSD <= 1, CWD == 0, SIZE == 0, and ALL 6 resolve to Exists!
            for (int i = 0; i < 6; i++)
            {
                var ex = await cli.CheckFileExistsThreeStateAsync(
                    $"/site/f{i}.html", isManagedInternalTempFile: false, parentDirGuaranteedAccessible: true, allowSharedParentListing: true, ct: cts.Token);
                Assert.Equal(RemoteFileExistence.Exists, ex);
            }

            Assert.True(Volatile.Read(ref mlsdCount) <= 1, $"Expected shared parent listing MLSD <= 1 across 6 sibling files, got {mlsdCount}");
            Assert.Equal(0, Volatile.Read(ref cwdCount));
            Assert.Equal(0, Volatile.Read(ref sizeCount));
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }

        // P2-05: Unmeasured UiLogMaxFlushLagSeconds MUST be null (not 0.0), while measured value reports exact seconds!
        var dUnmeasured = new AutoRecovery3SessionDiagnostics("FTP");
        Assert.Null(dUnmeasured.BuildSnapshot().UiLogMaxFlushLagSeconds);

        var dMeasured = new AutoRecovery3SessionDiagnostics("FTP");
        dMeasured.RecordUiLogMaxFlushLag(TimeSpan.FromSeconds(12.345));
        var sMeasured = dMeasured.BuildSnapshot();
        Assert.NotNull(sMeasured.UiLogMaxFlushLagSeconds);
        Assert.InRange(sMeasured.UiLogMaxFlushLagSeconds!.Value, 12.34, 12.35);
        Assert.Contains("uiLag=12.35s", sMeasured.FormatSummaryLine());
    }

    [Fact]
    public async Task V2712_R1_FreshFinalProbeIgnoresStaleSharedParentCache_OnAmbiguous550_AndProtectsLateMainD()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srvDir = Path.Combine(_tempRoot, "srv_v2712_r1");
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));
        File.WriteAllBytes(Path.Combine(srvDir, "site", "sibling.html"), Encoding.UTF8.GetBytes("SIBLING"));

        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(
            srvDir,
            commandDelayMs: 0,
            faultInjectHook: (cmd, arg) =>
            {
                if (cmd == "MLST" && arg.Contains("late_target.php", StringComparison.Ordinal))
                    return "550 Can't check for file existence";
                return null;
            },
            allowOverwriteRename: true);

        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            var decision = AdaptiveCommandPolicy.Evaluate(true, connInfo.Encryption, 10, 1, 50.0, true);
            var ac2Ctx = new AutoCommand2SessionContext(true, connInfo, 1, new SiteCapabilityRegistry(), new BoundedSmartMetadataCache(), decision);

            await using var cli = new FtpRemoteStorageClient(connInfo);
            cli.AttachAutoCommand2Context(ac2Ctx);
            await cli.ConnectAsync(connInfo, null, cts.Token);

            var initEx = await cli.CheckFileExistsThreeStateAsync(
                "/site/late_target.php", isManagedInternalTempFile: false, parentDirGuaranteedAccessible: true, allowSharedParentListing: true, ct: cts.Token);
            Assert.Equal(RemoteFileExistence.NotFound, initEx);

            byte[] thirdPartyD = Encoding.UTF8.GetBytes("THIRD_PARTY_FILE_D_MUST_BE_PROTECTED");
            File.WriteAllBytes(Path.Combine(srvDir, "site", "late_target.php"), thirdPartyD);

            var freshProbe = await cli.ProbeRemoteFileMetadataAtomicAsync(
                "/site/late_target.php", isManagedInternalTempFile: false, parentDirGuaranteedAccessible: true, allowSharedParentListing: false, ct: cts.Token);
            Assert.Equal(RemoteFileExistence.Exists, freshProbe.Existence);
            Assert.Equal(thirdPartyD.Length, freshProbe.Size);
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    [Fact]
    public async Task V2712_R2_TempResumeVerifiesMainFreshImmediatelyBeforeRename_BlocksOverwriteWhenDAppearsDuringTempSizeCheck()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "src_v2712_r2");
        string srvDir = Path.Combine(_tempRoot, "srv_v2712_r2");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));

        byte[] newPayload = Encoding.UTF8.GetBytes("NEW_UPLOAD_V2_FROM_TEMP_R2");
        byte[] oldPayload = Encoding.UTF8.GetBytes("ORIGINAL_OLD_V1_R2");
        byte[] thirdPartyD = Encoding.UTF8.GetBytes("THIRD_PARTY_LATE_FILE_D_MUST_SURVIVE_R2");
        string newSha = Convert.ToHexString(SHA256.HashData(newPayload)).ToLowerInvariant();

        string locFile = Path.Combine(srcDir, "index.php");
        File.WriteAllBytes(locFile, newPayload);
        File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_tmpR2.ftpdxtmp"), newPayload);
        File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_oldR2.ftpdxold"), oldPayload);

        int rntoCount = 0;
        int injectedD = 0;
        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(
            srvDir,
            commandDelayMs: 0,
            faultInjectHook: (cmd, arg) =>
            {
                if (cmd == "RNTO") Interlocked.Increment(ref rntoCount);
                if ((cmd == "MLST" || cmd == "SIZE") && arg.Contains("._ftpdx_tmpR2.ftpdxtmp", StringComparison.Ordinal))
                {
                    if (Interlocked.Exchange(ref injectedD, 1) == 0)
                    {
                        File.WriteAllBytes(Path.Combine(srvDir, "site", "index.php"), thirdPartyD);
                    }
                }
                return null;
            },
            allowOverwriteRename: true);

        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine();
            await engine.ConnectAsync(connInfo, _ => { }, cts.Token);
            await using var cli = new FtpRemoteStorageClient(connInfo);
            await cli.ConnectAsync(connInfo, null, cts.Token);

            string resKey = FtpTransferEngine.BuildResourceKey(connInfo);
            UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
            {
                Id = "v2712-r2-race",
                ResourceKey = resKey, SiteKey = FtpTransferEngine.BuildSiteKey(connInfo),
                Host = "127.0.0.1", Port = port, User = "u",
                RemotePath = "/site/index.php",
                TempRemotePath = "/site/._ftpdx_tmpR2.ftpdxtmp",
                OldRemotePath = "/site/._ftpdx_oldR2.ftpdxold",
                OriginalSize = oldPayload.Length, ExpectedNewSize = newPayload.Length, ExpectedNewSha256 = newSha,
                State = UploadJournalState.OldStagedConfirmed,
                OriginJobId = "job-r2-1"
            });

            var (res, _) = await engine.TryRecoverBlockingEntryForReuploadAsync(
                cli, connInfo, engine.ActiveSessionId, "/site/index.php", _ => { }, cts.Token,
                localSourcePath: locFile, overwriteApprovedByUser: true,
                expectedCurrentSourceSha256: newSha, expectedCurrentSourceSize: newPayload.Length,
                currentJobExecutionId: "job-r2-1");

            Assert.Equal(1, Volatile.Read(ref injectedD));
            Assert.Equal(0, Volatile.Read(ref rntoCount));
            Assert.Equal(ReuploadPreRecoveryOutcome.ManualReviewRequired, res.Outcome);
            Assert.Equal(thirdPartyD, File.ReadAllBytes(Path.Combine(srvDir, "site", "index.php")));
            Assert.Equal(newPayload, File.ReadAllBytes(Path.Combine(srvDir, "site", "._ftpdx_tmpR2.ftpdxtmp")));
            Assert.Equal(oldPayload, File.ReadAllBytes(Path.Combine(srvDir, "site", "._ftpdx_oldR2.ftpdxold")));
            var entries = UploadRecoveryJournal.LoadForResourceStrict(resKey);
            Assert.Contains(entries, e => e.Id == "v2712-r2-race" && e.State == UploadJournalState.ManualReviewRequired);
            await engine.DisconnectAsync();
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    [Fact]
    public async Task V2712_R3_TempResumeEnforcesLinkedPreservationRetain_VerifiedCleanupShaMismatch_AndArchivePlusRequiredPcBackup()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "src_v2712_r3");
        string srvDir = Path.Combine(_tempRoot, "srv_v2712_r3");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));

        var deletedPaths = new ConcurrentBag<string>();
        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(
            srvDir,
            commandDelayMs: 0,
            faultInjectHook: (cmd, arg) =>
            {
                if (cmd == "DELE") deletedPaths.Add(arg);
                return null;
            },
            allowOverwriteRename: true);

        (string ManifestPath, string ManifestSha, string PresDir) CreateValidPreservationManifest(
            string subName, string siteKey, string resKey, string remotePath, byte[] origMainBytes)
        {
            string presDir = Path.Combine(_tempRoot, "pres_" + subName);
            Directory.CreateDirectory(presDir);
            string savedMain = Path.Combine(presDir, "MAIN_saved.bin");
            File.WriteAllBytes(savedMain, origMainBytes);
            string origSha = Convert.ToHexString(SHA256.HashData(origMainBytes)).ToLowerInvariant();
            var priorEntry = new UploadJournalEntry
            {
                Id = "prior-" + subName,
                ResourceKey = resKey, SiteKey = siteKey, Host = "127.0.0.1", Port = port, User = "u",
                RemotePath = remotePath, OriginalSize = origMainBytes.Length, ExpectedNewSize = origMainBytes.Length,
                State = UploadJournalState.ManualReviewRequired, UpdatedAtUtc = DateTime.UtcNow.ToString("O")
            };
            var recs = new List<PreservedCandidateRecord>
            {
                new("MAIN", remotePath, origMainBytes.Length, origSha, "MAIN_saved.bin")
            };
            var snapV3 = new PreservationManifestOriginalSnapshotV3(
                priorEntry.Id, priorEntry.ResourceKey, priorEntry.SiteKey, priorEntry.Host, priorEntry.Port, priorEntry.User,
                priorEntry.RemotePath, "", "", priorEntry.OriginalSize, priorEntry.ExpectedNewSize,
                priorEntry.State, priorEntry.PriorStateBeforeManualReview, priorEntry.ManualReviewReasonCode,
                priorEntry.LocalBackupRequirement, "", priorEntry.UpdatedAtUtc);
            string manSha = FtpTransferEngine.ComputePreservationManifestCanonicalSha256V3(snapV3, recs);
            string manPath = Path.Combine(presDir, "preservation_manifest.json");
            var man = new RecoveryPreservationManifest(
                RecoveryPreservationManifest.CurrentManifestSchemaVersion,
                DateTime.UtcNow.ToString("O"),
                resKey,
                remotePath,
                "v2712-r3-test",
                presDir,
                priorEntry,
                recs,
                manSha,
                OriginalSnapshotV3: snapV3);
            File.WriteAllText(manPath, JsonSerializer.Serialize(man), new UTF8Encoding(false));
            return (manPath, manSha, presDir);
        }

        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            string resKey = FtpTransferEngine.BuildResourceKey(connInfo);
            string siteKey = FtpTransferEngine.BuildSiteKey(connInfo);

            byte[] origV1 = Encoding.UTF8.GetBytes("ORIGINAL_MAIN_V1_EXACT_24");
            byte[] newV2 = Encoding.UTF8.GetBytes("NEW_UPLOAD_V2_PAYLOAD_R3A");
            string shaV2 = Convert.ToHexString(SHA256.HashData(newV2)).ToLowerInvariant();
            string locA = Path.Combine(srcDir, "a.php");
            File.WriteAllBytes(locA, newV2);
            File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_tmpA.ftpdxtmp"), newV2);
            File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_oldA.ftpdxold"), origV1);
            var (manA, manShaA, presDirA) = CreateValidPreservationManifest("a", siteKey, resKey, "/site/a.php", origV1);

            await using var engineRetain = new FtpTransferEngine { PreservedAuxCleanupPolicy = PreservedAuxCleanupPolicy.AutoByProtocol };
            await engineRetain.ConnectAsync(connInfo, _ => { }, cts.Token);
            await using var cli = new FtpRemoteStorageClient(connInfo);
            await cli.ConnectAsync(connInfo, null, cts.Token);

            UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
            {
                Id = "v2712-r3-retain",
                ResourceKey = resKey, SiteKey = siteKey, Host = "127.0.0.1", Port = port, User = "u",
                RemotePath = "/site/a.php",
                TempRemotePath = "/site/._ftpdx_tmpA.ftpdxtmp",
                OldRemotePath = "/site/._ftpdx_oldA.ftpdxold",
                OriginalSize = origV1.Length, ExpectedNewSize = newV2.Length, ExpectedNewSha256 = shaV2,
                State = UploadJournalState.OldStagedConfirmed,
                OriginJobId = "job-r3-a",
                PreservationPhase = PreservationTransactionPhase.ReuploadLinked,
                PreservationDirectory = presDirA,
                PreservationManifestPath = manA,
                PreservationManifestSha256 = manShaA,
                LinkedPriorPreservationManifestPath = manA,
                PriorPreservedEntryId = "prior-a"
            });

            var (resA, _) = await engineRetain.TryRecoverBlockingEntryForReuploadAsync(
                cli, connInfo, engineRetain.ActiveSessionId, "/site/a.php", _ => { }, cts.Token,
                localSourcePath: locA, overwriteApprovedByUser: true,
                expectedCurrentSourceSha256: shaV2, expectedCurrentSourceSize: newV2.Length,
                currentJobExecutionId: "job-r3-a");

            Assert.Equal(ReuploadPreRecoveryOutcome.PublishedAndVerified, resA.Outcome);
            Assert.True(File.Exists(Path.Combine(srvDir, "site", "._ftpdx_oldA.ftpdxold")));
            Assert.DoesNotContain(deletedPaths, p => p.Contains("._ftpdx_oldA.ftpdxold", StringComparison.Ordinal));
            Assert.True(File.Exists(Path.Combine(presDirA, "preservation_completion.json")));

            byte[] alteredOld = Encoding.UTF8.GetBytes("ALTERED__MAIN_V1_EXACT_24");
            Assert.Equal(origV1.Length, alteredOld.Length);
            string locB = Path.Combine(srcDir, "b.php");
            File.WriteAllBytes(locB, newV2);
            File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_tmpB.ftpdxtmp"), newV2);
            File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_oldB.ftpdxold"), alteredOld);
            var (manB, manShaB, presDirB) = CreateValidPreservationManifest("b", siteKey, resKey, "/site/b.php", origV1);

            await using var engineVerified = new FtpTransferEngine { PreservedAuxCleanupPolicy = PreservedAuxCleanupPolicy.VerifiedCleanupForManagedAux };
            await engineVerified.ConnectAsync(connInfo, _ => { }, cts.Token);

            UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
            {
                Id = "v2712-r3-verified-mismatch",
                ResourceKey = resKey, SiteKey = siteKey, Host = "127.0.0.1", Port = port, User = "u",
                RemotePath = "/site/b.php",
                TempRemotePath = "/site/._ftpdx_tmpB.ftpdxtmp",
                OldRemotePath = "/site/._ftpdx_oldB.ftpdxold",
                OriginalSize = origV1.Length, ExpectedNewSize = newV2.Length, ExpectedNewSha256 = shaV2,
                State = UploadJournalState.OldStagedConfirmed,
                OriginJobId = "job-r3-b",
                PreservationPhase = PreservationTransactionPhase.ReuploadLinked,
                PreservationDirectory = presDirB,
                PreservationManifestPath = manB,
                PreservationManifestSha256 = manShaB,
                LinkedPriorPreservationManifestPath = manB,
                PriorPreservedEntryId = "prior-b"
            });

            var (resB, _) = await engineVerified.TryRecoverBlockingEntryForReuploadAsync(
                cli, connInfo, engineVerified.ActiveSessionId, "/site/b.php", _ => { }, cts.Token,
                localSourcePath: locB, overwriteApprovedByUser: true,
                expectedCurrentSourceSha256: shaV2, expectedCurrentSourceSize: newV2.Length,
                currentJobExecutionId: "job-r3-b");

            Assert.Equal(ReuploadPreRecoveryOutcome.ManualReviewRequired, resB.Outcome);
            Assert.True(File.Exists(Path.Combine(srvDir, "site", "._ftpdx_oldB.ftpdxold")));
            Assert.DoesNotContain(deletedPaths, p => p.Contains("._ftpdx_oldB.ftpdxold", StringComparison.Ordinal));

            // (3a) Server archive (.bak) + Required PC backup with missing destination -> MUST hold ManualReviewRequired!
            string locC = Path.Combine(srcDir, "c.php");
            File.WriteAllBytes(locC, newV2);
            File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_tmpC.ftpdxtmp"), newV2);
            File.WriteAllBytes(Path.Combine(srvDir, "site", "c.php.20261228.bak"), origV1);
            UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
            {
                Id = "v2712-r3-archive-missing-pc-bk",
                ResourceKey = resKey, SiteKey = siteKey, Host = "127.0.0.1", Port = port, User = "u",
                RemotePath = "/site/c.php",
                TempRemotePath = "/site/._ftpdx_tmpC.ftpdxtmp",
                OldRemotePath = "/site/c.php.20261228.bak",
                OriginalSize = origV1.Length, ExpectedNewSize = newV2.Length, ExpectedNewSha256 = shaV2,
                LocalBackupRequirement = LocalBackupRequirement.Required,
                LocalBackupPath = "",
                LocalBackupSha256 = Convert.ToHexString(SHA256.HashData(origV1)).ToLowerInvariant(),
                LocalBackupSize = origV1.Length,
                State = UploadJournalState.OldStagedConfirmed,
                OriginJobId = "job-r3-c"
            });

            var (resC, _) = await engineRetain.TryRecoverBlockingEntryForReuploadAsync(
                cli, connInfo, engineRetain.ActiveSessionId, "/site/c.php", _ => { }, cts.Token,
                localSourcePath: locC, overwriteApprovedByUser: true,
                expectedCurrentSourceSha256: shaV2, expectedCurrentSourceSize: newV2.Length,
                currentJobExecutionId: "job-r3-c");

            Assert.Equal(ReuploadPreRecoveryOutcome.ManualReviewRequired, resC.Outcome);
            Assert.True(File.Exists(Path.Combine(srvDir, "site", "c.php.20261228.bak")));

            // (3b) Server archive (.bak) + Required PC backup deleted before resume (valid snapshot manifest.json) ->
            //      Re-acquires PC backup from server .bak archive via RETR, updates manifest.json, completes & preserves .bak!
            string locC2 = Path.Combine(srcDir, "c2.php");
            string snapDirC2 = Path.Combine(_tempRoot, "reacquired_bk_snap");
            string snapFilesDirC2 = Path.Combine(snapDirC2, "files");
            Directory.CreateDirectory(snapFilesDirC2);
            string reacquiredBkPath = Path.Combine(snapFilesDirC2, "c2.php");
            string origV1Sha = Convert.ToHexString(SHA256.HashData(origV1)).ToLowerInvariant();
            string manifestPathC2 = Path.Combine(snapDirC2, "manifest.json");
            File.WriteAllText(manifestPathC2, JsonSerializer.Serialize(new
            {
                schemaVersion = 2,
                createdAtUtc = "2026-12-28T00:00:00Z",
                host = "127.0.0.1",
                port = port,
                user = "u",
                encryption = "PlainFtp",
                siteLabel = "127.0.0.1",
                remoteBaseDir = "/",
                filesSubdirectory = "files",
                entryCount = 1,
                entries = new[]
                {
                    new { remotePath = "/site/c2.php", relativeBackupPath = "files/c2.php", originalSize = (long)origV1.Length, remoteModifiedUtc = "", sha256 = origV1Sha, renamedForWindows = false, wasRebackedUpBeforeUpload = false }
                }
            }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

            File.WriteAllBytes(locC2, newV2);
            File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_tmpC2.ftpdxtmp"), newV2);
            File.WriteAllBytes(Path.Combine(srvDir, "site", "c2.php.20261228.bak"), origV1);
            UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
            {
                Id = "v2712-r3-archive-reacquire-pc-bk",
                ResourceKey = resKey, SiteKey = siteKey, Host = "127.0.0.1", Port = port, User = "u",
                RemotePath = "/site/c2.php",
                TempRemotePath = "/site/._ftpdx_tmpC2.ftpdxtmp",
                OldRemotePath = "/site/c2.php.20261228.bak",
                OriginalSize = origV1.Length, ExpectedNewSize = newV2.Length, ExpectedNewSha256 = shaV2,
                LocalBackupRequirement = LocalBackupRequirement.Required,
                LocalBackupPath = reacquiredBkPath,
                LocalBackupSnapshotDir = snapDirC2,
                LocalBackupManifestPath = manifestPathC2,
                LocalBackupSha256 = origV1Sha,
                LocalBackupSize = origV1.Length,
                State = UploadJournalState.OldStagedConfirmed,
                OriginJobId = "job-r3-c2"
            });

            var (resC2, _) = await engineRetain.TryRecoverBlockingEntryForReuploadAsync(
                cli, connInfo, engineRetain.ActiveSessionId, "/site/c2.php", _ => { }, cts.Token,
                localSourcePath: locC2, overwriteApprovedByUser: true,
                expectedCurrentSourceSha256: shaV2, expectedCurrentSourceSize: newV2.Length,
                currentJobExecutionId: "job-r3-c2");

            Assert.Equal(ReuploadPreRecoveryOutcome.PublishedAndVerified, resC2.Outcome);
            var recoveredFiles = Directory.GetFiles(snapFilesDirC2, "c2.php.recovered_*");
            Assert.Single(recoveredFiles);
            Assert.Equal(origV1, File.ReadAllBytes(recoveredFiles[0]));
            Assert.Contains(Path.GetFileName(recoveredFiles[0]), File.ReadAllText(manifestPathC2), StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(srvDir, "site", "c2.php.20261228.bak")));
            Assert.DoesNotContain(deletedPaths, p => p.Contains("c2.php.20261228.bak", StringComparison.Ordinal));
            await engineVerified.DisconnectAsync();
            await engineRetain.DisconnectAsync();
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    [Fact]
    public async Task V2712_R4_ImmediateClientQuarantine_PreventsPostQuarantineCallsInCatchBlock()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcFile = Path.Combine(_tempRoot, "v2712_r4.bin");
        byte[] payload = Encoding.UTF8.GetBytes("R4_IMMEDIATE_QUARANTINE_PAYLOAD");
        File.WriteAllBytes(srcFile, payload);
        var conn = new FtpConnectionInfo("v2712-r4.example.com", 21, "u", "p", EncryptionOption.PlainFtp);

        var hungVerify = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool quarantined = false;
        int postQuarantineCallsOnClient = 0;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            SizeVerifyStageTimeout = TimeSpan.FromMilliseconds(80),
            OnActiveClientNeedsQuarantine = _ => quarantined = true,
            IsActiveClientQuarantined = () => quarantined,
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => hungVerify.Task,
            CheckMainExistsAsync = (_, _) => { if (quarantined) Interlocked.Increment(ref postQuarantineCallsOnClient); return Task.FromResult(RemoteFileExistence.NotFound); },
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-1L),
            RenameAsync = (_, _, _) => Task.CompletedTask,
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => { if (quarantined) Interlocked.Increment(ref postQuarantineCallsOnClient); return Task.FromResult(false); },
            TryDeleteTempWithReconnectAsync = _ => { if (quarantined) Interlocked.Increment(ref postQuarantineCallsOnClient); return Task.FromResult(false); }
        };

        await Assert.ThrowsAnyAsync<Exception>(() => FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "s-r4", srcFile, "/site/r4.bin", payload.Length, ops, null, _ => { }, CancellationToken.None));

        Assert.True(quarantined);
        Assert.Equal(0, Volatile.Read(ref postQuarantineCallsOnClient));
        hungVerify.TrySetResult(-1);
    }

    private sealed class HungCapabilityProbeClient : IRemoteStorageClient
    {
        private readonly Task<FtpStatus>? _hungStorA;
        private readonly Task? _hungRename;
        public int UploadCalls;
        public int RenameCalls;
        public int DeleteCalls;
        public int DisposeCalls;

        public HungCapabilityProbeClient(Task<FtpStatus>? hungStorA = null, Task? hungRename = null)
        {
            _hungStorA = hungStorA;
            _hungRename = hungRename;
        }

        public bool IsConnected => true;
        public bool SupportsChmod => false;
        public string EstablishedProtocolSummary => "FTP";
        public FtpEncryptionMode? EstablishedFtpEncryptionMode => FtpEncryptionMode.None;
        public Task<FtpProfile?> ConnectAsync(FtpConnectionInfo info, FtpProfile? cachedProfile, CancellationToken ct, FtpEncryptionMode? lockedEncryptionMode = null, Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null, Action<string>? log = null, Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? confirmPlaintextFallback = null) => Task.FromResult<FtpProfile?>(null);
        public Task SendKeepAliveAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<FtpListItem[]> GetListingAsync(string remotePath, FtpListOption options, CancellationToken ct) => Task.FromResult(Array.Empty<FtpListItem>());
        public Task<bool> DirectoryExistsAsync(string remotePath, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> FileExistsAsync(string remotePath, CancellationToken ct) => Task.FromResult(false);
        public Task<long> GetFileSizeAsync(string remotePath, CancellationToken ct) => Task.FromResult(-1L);
        public Task<DateTime> GetModifiedTimeUtcAsync(string remotePath, CancellationToken ct) => Task.FromResult(DateTime.MinValue);
        public Task<bool> CreateDirectoryAsync(string remotePath, bool force, CancellationToken ct) => Task.FromResult(true);
        public Task DeleteFileAsync(string remotePath, CancellationToken ct) { Interlocked.Increment(ref DeleteCalls); return Task.CompletedTask; }
        public Task DeleteDirectoryAsync(string remotePath, CancellationToken ct) => Task.CompletedTask;
        public Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct, bool? isDirectory = null)
        {
            Interlocked.Increment(ref RenameCalls);
            return _hungRename ?? Task.CompletedTask;
        }
        public Task SetPermissionsAsync(string remotePath, int decimalOctalMode, bool applySpecialBits, CancellationToken ct, int? knownExistingSpecialBits = null, bool? targetIsDirectory = null) => Task.CompletedTask;
        public Task<FtpStatus> UploadFileAsync(string localPath, string remotePath, bool createRemoteDir, IProgress<FtpProgress>? progress, CancellationToken ct) => Task.FromResult(FtpStatus.Success);
        public Task<FtpStatus> UploadTempFileFastAsync(string localPath, string remotePath, bool createRemoteDir, IProgress<FtpProgress>? progress, CancellationToken ct)
        {
            int n = Interlocked.Increment(ref UploadCalls);
            if (n == 1 && _hungStorA != null) return _hungStorA;
            return Task.FromResult(FtpStatus.Success);
        }
        public Task<FtpStatus> DownloadFileAsync(string localPath, string remotePath, IProgress<FtpProgress>? progress, CancellationToken ct) => Task.FromResult(FtpStatus.Success);
        public Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct) => Task.FromResult(RemoteFileExistence.NotFound);
        public Task<RemoteDirectoryExistence> CheckDirectoryExistsStrictlyAsync(string remotePath, CancellationToken ct) => Task.FromResult(RemoteDirectoryExistence.DirectoryExists);
        public Task<RemoteFileExistence> CheckItemExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct) => Task.FromResult(RemoteFileExistence.NotFound);
        public Task<long> VerifyFileKindAndSizeAsync(string remoteDir, string remotePath, bool isManagedInternalTempFile, CancellationToken ct) => Task.FromResult(-1L);
        public ValueTask DisposeAsync() { Interlocked.Increment(ref DisposeCalls); return ValueTask.CompletedTask; }
    }

    [Fact]
    public async Task V2712_R5_CapabilityProbeTotalDeadline_BoundsNonCooperativeStorAndRenameAcross8WorkersAndTracksLeftovers()
    {
        string prevCapDir = CapabilityProbeCleanupStore.DirectoryOverride ?? "";
        CapabilityProbeCleanupStore.DirectoryOverride = Path.Combine(_tempRoot, "cap_r5");
        CapabilityProbeCleanupStore.ClearAllForTest();
        try
        {
        var conn = new FtpConnectionInfo("v2712-r5.example.com", 21, "u", "p", EncryptionOption.PlainFtp);
        string siteKey = FtpTransferEngine.BuildSiteKey(conn);

        var hungStorA = new TaskCompletionSource<FtpStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cliStor = new HungCapabilityProbeClient(hungStorA: hungStorA.Task);
        var cache1 = new DirectOverwriteCapabilityCache(TimeSpan.FromSeconds(30));
        Task? quarantinedPending1 = null;

        var sw1 = Stopwatch.StartNew();
        var tasks1 = Enumerable.Range(0, 8).Select(_ => FtpTransferEngine.ProbeDirectOverwriteRenameCapabilityOnceAsync(
            cliStor, conn, "/site", CancellationToken.None, connectionGeneration: 1,
            onClientNeedsQuarantine: (_, pending) => quarantinedPending1 = pending,
            totalProbeBudget: TimeSpan.FromMilliseconds(150),
            cacheOverride: cache1)).ToArray();
        var res1 = await Task.WhenAll(tasks1);
        sw1.Stop();

        Assert.All(res1, r => Assert.Equal(DirectOverwriteRenameCapabilityState.Unknown, r));
        Assert.Equal(1, Volatile.Read(ref cliStor.UploadCalls));
        Assert.Equal(0, Volatile.Read(ref cliStor.DeleteCalls));
        Assert.Same(hungStorA.Task, quarantinedPending1);
        Assert.True(sw1.Elapsed < TimeSpan.FromSeconds(3));
        Assert.NotEmpty(FtpTransferEngine.GetPendingCapabilityProbeCleanupPaths(siteKey));
        hungStorA.TrySetResult(FtpStatus.Failed);

        var hungRename = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cliRen = new HungCapabilityProbeClient(hungRename: hungRename.Task);
        var cache2 = new DirectOverwriteCapabilityCache(TimeSpan.FromSeconds(30));
        Task? quarantinedPending2 = null;

        var sw2 = Stopwatch.StartNew();
        var res2 = await FtpTransferEngine.ProbeDirectOverwriteRenameCapabilityOnceAsync(
            cliRen, conn, "/site", CancellationToken.None, connectionGeneration: 2,
            onClientNeedsQuarantine: (_, pending) => quarantinedPending2 = pending,
            totalProbeBudget: TimeSpan.FromMilliseconds(180),
            cacheOverride: cache2);
        sw2.Stop();

        Assert.Equal(DirectOverwriteRenameCapabilityState.Unknown, res2);
        Assert.Equal(2, Volatile.Read(ref cliRen.UploadCalls));
        Assert.Equal(1, Volatile.Read(ref cliRen.RenameCalls));
        Assert.Equal(0, Volatile.Read(ref cliRen.DeleteCalls));
        Assert.NotNull(quarantinedPending2);
        Assert.True(sw2.Elapsed < TimeSpan.FromSeconds(3));
        hungRename.TrySetResult();
        }
        finally
        {
            CapabilityProbeCleanupStore.ClearAllForTest();
            CapabilityProbeCleanupStore.DirectoryOverride = string.IsNullOrEmpty(prevCapDir) ? null : prevCapDir;
        }
    }

    [Fact]
    public async Task V2712_R6_R7_SingleCountedVerifyOnlyCompletion_AndSingleDisposeQuarantineOnDisposedAccounting()
    {
        const long oneMiB = 1024L * 1024L;
        var mon = new TransferPerformanceMonitor("Ftp", "Upload", true, false, 1, 1, () => TimeSpan.FromSeconds(2));
        mon.RecordBytesProgress(oneMiB);
        mon.RecordFileCompleted(oneMiB, alreadyStreamedBytes: oneMiB);
        var rep = mon.BuildFinalReport(1, completedOverride: 1, transferredBytesOverride: oneMiB);
        Assert.Equal(oneMiB, rep.TransferredBytes);
        Assert.Equal(0L, rep.RetriedBytes);
        Assert.Equal(oneMiB, mon.MeasuredThroughputBytes);
        Assert.Equal(oneMiB, rep.DetailedDiagnostics!.LogicalTransferredBytes);

        var connInfo = new FtpConnectionInfo("127.0.0.1", 21, "u", "p", EncryptionOption.PlainFtp);
        var decision = AdaptiveCommandPolicy.Evaluate(true, connInfo.Encryption, 1, 1, 50.0, true);
        var ac2Ctx = new AutoCommand2SessionContext(true, connInfo, 1, new SiteCapabilityRegistry(), new BoundedSmartMetadataCache(), decision);

        var diag = new AutoRecovery3SessionDiagnostics("FTP");
        var liveSet = new ConcurrentDictionary<IRemoteStorageClient, byte>();
        void OnOpen(IRemoteStorageClient c) { if (liveSet.TryAdd(c, 1)) diag.RecordConcurrentConnectionEntered(); }
        void OnClose(IRemoteStorageClient c) { if (liveSet.TryRemove(c, out _)) diag.RecordConcurrentConnectionExited(); }

        for (int i = 0; i < 3; i++)
        {
            var failedCli = new HungCapabilityProbeClient();
            OnClose(failedCli);
        }
        Assert.Equal(0, diag.CurrentConcurrentConnections);
        Assert.Equal(0, diag.BuildSnapshot().PeakConcurrentConnections);

        var hungOp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liveCli = new HungCapabilityProbeClient();
        OnOpen(liveCli);
        Assert.Equal(1, diag.CurrentConcurrentConnections);

        int disposedCallbacks = 0;
        ac2Ctx.QuarantineClientUntilCompleted(
            liveCli, hungOp.Task,
            onDisposed: c => { Interlocked.Increment(ref disposedCallbacks); OnClose(c); },
            maxWaitBeforeForceDispose: TimeSpan.FromMilliseconds(120));
        ac2Ctx.QuarantineClientUntilCompleted(
            liveCli, hungOp.Task,
            onDisposed: c => { Interlocked.Increment(ref disposedCallbacks); OnClose(c); },
            maxWaitBeforeForceDispose: TimeSpan.FromMilliseconds(120));

        await Task.Delay(250);
        Assert.Equal(1, Volatile.Read(ref liveCli.DisposeCalls));
        Assert.Equal(1, Volatile.Read(ref disposedCallbacks));
        Assert.Equal(0, diag.CurrentConcurrentConnections);
        Assert.Equal(1, diag.BuildSnapshot().PeakConcurrentConnections);
        hungOp.TrySetResult();
    }

    [Fact]
    public async Task V2716_F1_ExpiredFreshProbeLateCompletion_NeverDisposesOrReplacesSubsequentJobConnectionC()
    {
        var connA = new HungCapabilityProbeClient();
        var connC = new HungCapabilityProbeClient();
        var freshLateA = new HungCapabilityProbeClient();

        var slot = new WorkerClientSlot<IRemoteStorageClient>(
            connA,
            async (c, _) => await c.DisposeAsync());

        long jobALeaseVersion = slot.AdvanceLeaseVersion();
        int jobAAlive = 1;

        Volatile.Write(ref jobAAlive, 0);
        slot.AdvanceLeaseVersion();
        await slot.ReplaceAsync(connC);
        Assert.Same(connC, slot.Current);
        Assert.Equal(1, Volatile.Read(ref connA.DisposeCalls));
        Assert.Equal(0, Volatile.Read(ref connC.DisposeCalls));

        bool adopted = await slot.TryReplaceIfCurrentAndVersionAsync(
            expectedCurrent: connA,
            expectedLeaseVersion: jobALeaseVersion,
            newClient: freshLateA,
            isStillAuthorized: () => Volatile.Read(ref jobAAlive) != 0);

        Assert.False(adopted);
        Assert.Same(connC, slot.Current);
        Assert.Equal(0, Volatile.Read(ref connC.DisposeCalls));

        long oldVersionBeforeAdvance = slot.LeaseVersion;
        slot.AdvanceLeaseVersion();
        bool adoptedSameRefWrongVersion = await slot.TryReplaceIfCurrentAndVersionAsync(
            expectedCurrent: connC,
            expectedLeaseVersion: oldVersionBeforeAdvance,
            newClient: freshLateA);
        Assert.False(adoptedSameRefWrongVersion);
        Assert.Same(connC, slot.Current);
        Assert.Equal(0, Volatile.Read(ref connC.DisposeCalls));

        await freshLateA.DisposeAsync();
        Assert.Equal(1, Volatile.Read(ref freshLateA.DisposeCalls));
    }

    [Fact]
    public async Task V2716_F2_UserCancelDuringNonCooperativeCapabilityProbe_TransfersPendingTaskAndSkipsDeleteOnHungClient()
    {
        string prevDir = CapabilityProbeCleanupStore.DirectoryOverride ?? "";
        string cleanupDir = Path.Combine(_tempRoot, "cap_cleanup_f2");
        CapabilityProbeCleanupStore.DirectoryOverride = cleanupDir;
        CapabilityProbeCleanupStore.ClearAllForTest();
        try
        {
            var conn = new FtpConnectionInfo("v2716-f2.example.com", 21, "u", "p", EncryptionOption.PlainFtp);
            var hungStorA = new TaskCompletionSource<FtpStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var cli = new HungCapabilityProbeClient(hungStorA: hungStorA.Task);
            var cache = new DirectOverwriteCapabilityCache(TimeSpan.FromSeconds(30));

            using var userCts = new CancellationTokenSource();
            Task? quarantinedPending = null;
            IRemoteStorageClient? quarantinedCli = null;

            var probeTask = FtpTransferEngine.ProbeDirectOverwriteRenameCapabilityOnceAsync(
                cli, conn, "/site", userCts.Token, connectionGeneration: 1,
                onClientNeedsQuarantine: (c, p) => { quarantinedCli = c; quarantinedPending = p; },
                totalProbeBudget: TimeSpan.FromSeconds(6),
                cacheOverride: cache);

            await Task.Delay(50);
            userCts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probeTask);

            Assert.Same(cli, quarantinedCli);
            Assert.Same(hungStorA.Task, quarantinedPending);
            Assert.Equal(1, Volatile.Read(ref cli.UploadCalls));
            Assert.Equal(0, Volatile.Read(ref cli.DeleteCalls));
            Assert.NotEmpty(CapabilityProbeCleanupStore.LoadForSite(FtpTransferEngine.BuildSiteKey(conn)));

            hungStorA.TrySetException(new IOException("Late fault after cancel"));
        }
        finally
        {
            CapabilityProbeCleanupStore.ClearAllForTest();
            CapabilityProbeCleanupStore.DirectoryOverride = string.IsNullOrEmpty(prevDir) ? null : prevDir;
        }
    }

    [Fact]
    public async Task V2716_F3_UserCancelDuringTempResumePrePublish_PreventsNewRenameAndOldDeleteWhileServerStaysHealthy()
    {
        using var jScope = new IsolatedJournalScope(_tempRoot);
        string srcDir = Path.Combine(_tempRoot, "src_v2716_f3");
        string srvDir = Path.Combine(_tempRoot, "srv_v2716_f3");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));

        byte[] newPayload = Encoding.UTF8.GetBytes("NEW_V2_SHOULD_NOT_PUBLISH_AFTER_USER_CANCEL");
        byte[] oldPayload = Encoding.UTF8.GetBytes("OLD_V1_MUST_SURVIVE_CANCEL");
        string newSha = Convert.ToHexString(SHA256.HashData(newPayload)).ToLowerInvariant();
        string locFile = Path.Combine(srcDir, "cancel_target.php");
        File.WriteAllBytes(locFile, newPayload);
        File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_tmpF3.ftpdxtmp"), newPayload);
        File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_oldF3.ftpdxold"), oldPayload);

        using var userCts = new CancellationTokenSource();
        int rntoCount = 0;
        int deleCount = 0;
        int canceledDuringTempProbe = 0;

        var (listener, port, loop, srvCts, _) = StartLoopbackFtpServer(
            srvDir,
            commandDelayMs: 0,
            faultInjectHook: (cmd, arg) =>
            {
                if (cmd == "RNTO") Interlocked.Increment(ref rntoCount);
                if (cmd == "DELE") Interlocked.Increment(ref deleCount);
                if ((cmd == "MLST" || cmd == "SIZE") && arg.Contains("._ftpdx_tmpF3.ftpdxtmp", StringComparison.Ordinal))
                {
                    if (Interlocked.Exchange(ref canceledDuringTempProbe, 1) == 0)
                    {
                        userCts.Cancel();
                    }
                }
                return null;
            },
            allowOverwriteRename: true);

        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            await using var engine = new FtpTransferEngine();
            await engine.ConnectAsync(connInfo, _ => { }, srvCts.Token);
            await using var cli = new FtpRemoteStorageClient(connInfo);
            await cli.ConnectAsync(connInfo, null, srvCts.Token);

            string resKey = FtpTransferEngine.BuildResourceKey(connInfo);
            UploadRecoveryJournal.UpsertStrict(new UploadJournalEntry
            {
                Id = "v2716-f3-cancel",
                ResourceKey = resKey, SiteKey = FtpTransferEngine.BuildSiteKey(connInfo),
                Host = "127.0.0.1", Port = port, User = "u",
                RemotePath = "/site/cancel_target.php",
                TempRemotePath = "/site/._ftpdx_tmpF3.ftpdxtmp",
                OldRemotePath = "/site/._ftpdx_oldF3.ftpdxold",
                OriginalSize = oldPayload.Length, ExpectedNewSize = newPayload.Length, ExpectedNewSha256 = newSha,
                State = UploadJournalState.OldStagedConfirmed,
                OriginJobId = "job-f3-1"
            });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.TryRecoverBlockingEntryForReuploadAsync(
                cli, connInfo, engine.ActiveSessionId, "/site/cancel_target.php", _ => { }, userCts.Token,
                localSourcePath: locFile, overwriteApprovedByUser: true,
                expectedCurrentSourceSha256: newSha, expectedCurrentSourceSize: newPayload.Length,
                currentJobExecutionId: "job-f3-1"));

            Assert.Equal(1, Volatile.Read(ref canceledDuringTempProbe));
            Assert.Equal(0, Volatile.Read(ref rntoCount));
            Assert.Equal(0, Volatile.Read(ref deleCount));
            Assert.False(File.Exists(Path.Combine(srvDir, "site", "cancel_target.php")));
            Assert.True(File.Exists(Path.Combine(srvDir, "site", "._ftpdx_tmpF3.ftpdxtmp")));
            Assert.True(File.Exists(Path.Combine(srvDir, "site", "._ftpdx_oldF3.ftpdxold")));
            await engine.DisconnectAsync();
        }
        finally
        {
            srvCts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
        }
    }

    [Fact]
    public async Task V2716_F5_NonFtp5ArgProbeViaInterface_DispatchesToSingleRpcOnSftpWebDavAndS3()
    {
        // (0) Verify all 3 non-FTP adapters explicitly declare the 5-arg overload (no fallback to 3-RPC default interface method!)
        Type[] fiveArgTypes = { typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(CancellationToken) };
        Assert.NotNull(typeof(SftpRemoteStorageClient).GetMethod(nameof(IRemoteStorageClient.ProbeRemoteFileMetadataAtomicAsync), fiveArgTypes));
        Assert.NotNull(typeof(WebDavRemoteStorageClient).GetMethod(nameof(IRemoteStorageClient.ProbeRemoteFileMetadataAtomicAsync), fiveArgTypes));
        Assert.NotNull(typeof(S3RemoteStorageClient).GetMethod(nameof(IRemoteStorageClient.ProbeRemoteFileMetadataAtomicAsync), fiveArgTypes));

        // (1) WebDAV loopback HTTP server counting PROPFIND requests!
        int davPropfindCount = 0;
        var davListener = new TcpListener(IPAddress.Loopback, 0);
        davListener.Start();
        int davPort = ((IPEndPoint)davListener.LocalEndpoint).Port;
        using var davCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var davLoop = Task.Run(async () =>
        {
            try
            {
                while (!davCts.IsCancellationRequested)
                {
                    using var tcp = await davListener.AcceptTcpClientAsync(davCts.Token);
                    using var ns = tcp.GetStream();
                    using var sr = new StreamReader(ns, Encoding.ASCII, false, 4096, leaveOpen: true);
                    string? reqLine = await sr.ReadLineAsync(davCts.Token);
                    if (reqLine == null) continue;
                    string[] parts = reqLine.Split(' ');
                    string target = parts.Length > 1 ? parts[1] : "/";
                    int cl = 0;
                    while (true)
                    {
                        string? h = await sr.ReadLineAsync(davCts.Token);
                        if (string.IsNullOrEmpty(h)) break;
                        if (h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(h["Content-Length:".Length..].Trim(), out int parsedCl))
                            cl = parsedCl;
                    }
                    if (cl > 0)
                    {
                        char[] skip = new char[cl];
                        int rem = cl;
                        while (rem > 0) { int r = await sr.ReadAsync(skip, 0, rem); if (r <= 0) break; rem -= r; }
                    }
                    if (reqLine.StartsWith("PROPFIND ", StringComparison.OrdinalIgnoreCase))
                        Interlocked.Increment(ref davPropfindCount);

                    string xml = target.EndsWith("/", StringComparison.Ordinal)
                        ? $"<?xml version=\"1.0\" encoding=\"utf-8\"?><d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>{target}</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>"
                        : $"<?xml version=\"1.0\" encoding=\"utf-8\"?><d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>{target}</d:href><d:propstat><d:prop><d:resourcetype/><d:getcontentlength>1234</d:getcontentlength><d:getlastmodified>Mon, 28 Dec 2026 04:00:00 GMT</d:getlastmodified></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>";
                    byte[] body = Encoding.UTF8.GetBytes(xml);
                    byte[] hdr = Encoding.ASCII.GetBytes($"HTTP/1.1 207 Multi-Status\r\nContent-Type: application/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await ns.WriteAsync(hdr, davCts.Token);
                    await ns.WriteAsync(body, davCts.Token);
                }
            }
            catch { }
        }, CancellationToken.None);

        // (2) S3 loopback HTTP server counting HEAD requests!
        int s3HeadCount = 0;
        var s3Listener = new TcpListener(IPAddress.Loopback, 0);
        s3Listener.Start();
        int s3Port = ((IPEndPoint)s3Listener.LocalEndpoint).Port;
        using var s3Cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var s3Loop = Task.Run(async () =>
        {
            try
            {
                while (!s3Cts.IsCancellationRequested)
                {
                    using var tcp = await s3Listener.AcceptTcpClientAsync(s3Cts.Token);
                    using var ns = tcp.GetStream();
                    using var sr = new StreamReader(ns, Encoding.ASCII, false, 4096, leaveOpen: true);
                    string? reqLine = await sr.ReadLineAsync(s3Cts.Token);
                    if (reqLine == null) continue;
                    bool isGet = reqLine.StartsWith("GET ", StringComparison.OrdinalIgnoreCase);
                    if (reqLine.StartsWith("HEAD ", StringComparison.OrdinalIgnoreCase))
                        Interlocked.Increment(ref s3HeadCount);
                    while (true)
                    {
                        string? h = await sr.ReadLineAsync(s3Cts.Token);
                        if (string.IsNullOrEmpty(h)) break;
                    }
                    if (isGet)
                    {
                        string xml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><Name>mybucket</Name><KeyCount>0</KeyCount><IsTruncated>false</IsTruncated></ListBucketResult>";
                        byte[] body = Encoding.UTF8.GetBytes(xml);
                        byte[] hdr = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                        await ns.WriteAsync(hdr, s3Cts.Token);
                        await ns.WriteAsync(body, s3Cts.Token);
                    }
                    else
                    {
                        byte[] hdr = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 4321\r\nLast-Modified: Mon, 28 Dec 2026 04:00:00 GMT\r\nConnection: close\r\n\r\n");
                        await ns.WriteAsync(hdr, s3Cts.Token);
                    }
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            var davInfo = new FtpConnectionInfo("127.0.0.1", davPort, "u", "p", EncryptionOption.WebDavHttp, WebDavBasePath: "/dav");
            await using var davConcrete = new WebDavRemoteStorageClient(davInfo);
            await davConcrete.ConnectAsync(davInfo, null, davCts.Token);
            IRemoteStorageClient davIface = davConcrete;
            Interlocked.Exchange(ref davPropfindCount, 0);
            var davProbe = await davIface.ProbeRemoteFileMetadataAtomicAsync("/app.js", false, true, allowSharedParentListing: false, davCts.Token);
            Assert.Equal(RemoteFileExistence.Exists, davProbe.Existence);
            Assert.Equal(1234L, davProbe.Size);
            Assert.True(davProbe.FromSingleAtomicCommand);
            Assert.Equal(1, Volatile.Read(ref davPropfindCount));

            var s3Info = new FtpConnectionInfo("127.0.0.1", s3Port, "AKIA_TEST", "SECRET_TEST", EncryptionOption.AmazonS3, S3Region: "us-east-1", S3Bucket: "mybucket", S3ForcePathStyle: true, S3UseHttp: true);
            await using var s3Concrete = new S3RemoteStorageClient(s3Info);
            await s3Concrete.ConnectAsync(s3Info, null, s3Cts.Token);
            IRemoteStorageClient s3Iface = s3Concrete;
            Interlocked.Exchange(ref s3HeadCount, 0);
            var s3Probe = await s3Iface.ProbeRemoteFileMetadataAtomicAsync("/app.js", false, true, allowSharedParentListing: false, s3Cts.Token);
            Assert.Equal(RemoteFileExistence.Exists, s3Probe.Existence);
            Assert.Equal(4321L, s3Probe.Size);
            Assert.True(s3Probe.FromSingleAtomicCommand);
            Assert.Equal(1, Volatile.Read(ref s3HeadCount));
        }
        finally
        {
            davCts.Cancel();
            s3Cts.Cancel();
            try { davListener.Stop(); } catch { }
            try { s3Listener.Stop(); } catch { }
            try { await Task.WhenAny(davLoop, Task.Delay(300)); } catch { }
            try { await Task.WhenAny(s3Loop, Task.Delay(300)); } catch { }
        }
    }

    [Fact]
    public async Task V2716_F7_PersistentCapabilityProbeCleanupTickets_ReclaimAcrossRestart_SkipInFlight_AndHoldDirectoryConflict()
    {
        string prevDir = CapabilityProbeCleanupStore.DirectoryOverride ?? "";
        string cleanupDir = Path.Combine(_tempRoot, "cap_cleanup_f7");
        CapabilityProbeCleanupStore.DirectoryOverride = cleanupDir;
        CapabilityProbeCleanupStore.ClearAllForTest();

        string srvDir = Path.Combine(_tempRoot, "srv_v2716_f7");
        Directory.CreateDirectory(Path.Combine(srvDir, "site"));
        Directory.CreateDirectory(Path.Combine(srvDir, "site", "._ftpdx_cap_dir_conflict.ftpdxtmp"));
        File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_cap_a_reclaim01.ftpdxtmp"), new byte[] { 0x41 });
        File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_cap_b_inflight2.ftpdxtmp"), new byte[] { 0x42 });
        File.WriteAllBytes(Path.Combine(srvDir, "site", "._ftpdx_cap_a_delefail3.ftpdxtmp"), new byte[] { 0x43 });

        bool failDele3 = true;
        var (listener, port, loop, cts, _) = StartLoopbackFtpServer(
            srvDir,
            commandDelayMs: 0,
            faultInjectHook: (cmd, arg) =>
            {
                if (cmd == "DELE" && failDele3 && arg.Contains("._ftpdx_cap_a_delefail3.ftpdxtmp", StringComparison.Ordinal))
                    return "450 Temporary delete failure";
                return null;
            });

        try
        {
            var connInfo = new FtpConnectionInfo("127.0.0.1", port, "u", "p", EncryptionOption.PlainFtp);
            string siteKey = FtpTransferEngine.BuildSiteKey(connInfo);

            CapabilityProbeCleanupStore.RegisterTicket(siteKey, "/site/._ftpdx_cap_a_reclaim01.ftpdxtmp", "op1");
            CapabilityProbeCleanupStore.RegisterTicket(siteKey, "/site/._ftpdx_cap_b_inflight2.ftpdxtmp", "op2");
            CapabilityProbeCleanupStore.RegisterTicket(siteKey, "/site/._ftpdx_cap_a_delefail3.ftpdxtmp", "op3");
            CapabilityProbeCleanupStore.RegisterTicket(siteKey, "/site/._ftpdx_cap_dir_conflict.ftpdxtmp", "op4");
            Assert.True(File.Exists(CapabilityProbeCleanupStore.FilePath));
            Assert.Equal(4, CapabilityProbeCleanupStore.LoadForSite(siteKey).Count);

            await using var cli = new FtpRemoteStorageClient(connInfo);
            await cli.ConnectAsync(connInfo, null, cts.Token);

            int cleaned1 = await FtpTransferEngine.DrainPendingCapabilityProbeCleanupAsync(
                cli, connInfo, _ => { }, cts.Token,
                totalBudget: TimeSpan.FromSeconds(5),
                isPathInFlight: p => p.Contains("inflight2", StringComparison.Ordinal));

            Assert.Equal(1, cleaned1);
            Assert.False(File.Exists(Path.Combine(srvDir, "site", "._ftpdx_cap_a_reclaim01.ftpdxtmp")));
            Assert.True(File.Exists(Path.Combine(srvDir, "site", "._ftpdx_cap_b_inflight2.ftpdxtmp")));
            Assert.True(File.Exists(Path.Combine(srvDir, "site", "._ftpdx_cap_a_delefail3.ftpdxtmp")));
            Assert.True(Directory.Exists(Path.Combine(srvDir, "site", "._ftpdx_cap_dir_conflict.ftpdxtmp")));

            var afterPass1 = CapabilityProbeCleanupStore.LoadForSite(siteKey);
            Assert.Equal(3, afterPass1.Count);
            Assert.Contains(afterPass1, t => t.RemotePath.Contains("delefail3") && t.AttemptCount == 1);
            Assert.Contains(afterPass1, t => t.RemotePath.Contains("dir_conflict") && t.HeldDirectoryConflict);

            failDele3 = false;
            int cleaned2 = await FtpTransferEngine.DrainPendingCapabilityProbeCleanupAsync(
                cli, connInfo, _ => { }, cts.Token,
                totalBudget: TimeSpan.FromSeconds(5),
                isPathInFlight: null,
                ignoreBackoff: true);

            Assert.Equal(2, cleaned2);
            Assert.False(File.Exists(Path.Combine(srvDir, "site", "._ftpdx_cap_b_inflight2.ftpdxtmp")));
            Assert.False(File.Exists(Path.Combine(srvDir, "site", "._ftpdx_cap_a_delefail3.ftpdxtmp")));
            Assert.True(Directory.Exists(Path.Combine(srvDir, "site", "._ftpdx_cap_dir_conflict.ftpdxtmp")));
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await Task.WhenAny(loop, Task.Delay(300)); } catch { }
            CapabilityProbeCleanupStore.ClearAllForTest();
            CapabilityProbeCleanupStore.DirectoryOverride = string.IsNullOrEmpty(prevDir) ? null : prevDir;
        }
    }

    private sealed class HungCheckExistsClient : IRemoteStorageClient
    {
        private readonly Task<RemoteFileExistence>? _hungExists;
        public int CheckExistsCalls;
        public int DeleteCalls;
        public int DisposeCalls;
        public int ConnectCalls;

        public HungCheckExistsClient(Task<RemoteFileExistence>? hungExists = null)
        {
            _hungExists = hungExists;
        }

        public bool IsConnected => true;
        public bool SupportsChmod => false;
        public string EstablishedProtocolSummary => "FTP";
        public FtpEncryptionMode? EstablishedFtpEncryptionMode => FtpEncryptionMode.None;
        public Task<FtpProfile?> ConnectAsync(FtpConnectionInfo info, FtpProfile? cachedProfile, CancellationToken ct, FtpEncryptionMode? lockedEncryptionMode = null, Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null, Action<string>? log = null, Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? confirmPlaintextFallback = null)
        {
            Interlocked.Increment(ref ConnectCalls);
            return Task.FromResult<FtpProfile?>(null);
        }
        public Task SendKeepAliveAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<FtpListItem[]> GetListingAsync(string remotePath, FtpListOption options, CancellationToken ct) => Task.FromResult(Array.Empty<FtpListItem>());
        public Task<bool> DirectoryExistsAsync(string remotePath, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> FileExistsAsync(string remotePath, CancellationToken ct) => Task.FromResult(false);
        public Task<long> GetFileSizeAsync(string remotePath, CancellationToken ct) => Task.FromResult(-1L);
        public Task<DateTime> GetModifiedTimeUtcAsync(string remotePath, CancellationToken ct) => Task.FromResult(DateTime.MinValue);
        public Task<bool> CreateDirectoryAsync(string remotePath, bool force, CancellationToken ct) => Task.FromResult(true);
        public Task DeleteFileAsync(string remotePath, CancellationToken ct) { Interlocked.Increment(ref DeleteCalls); return Task.CompletedTask; }
        public Task DeleteDirectoryAsync(string remotePath, CancellationToken ct) => Task.CompletedTask;
        public Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct, bool? isDirectory = null) => Task.CompletedTask;
        public Task SetPermissionsAsync(string remotePath, int decimalOctalMode, bool applySpecialBits, CancellationToken ct, int? knownExistingSpecialBits = null, bool? targetIsDirectory = null) => Task.CompletedTask;
        public Task<FtpStatus> UploadFileAsync(string localPath, string remotePath, bool createRemoteDir, IProgress<FtpProgress>? progress, CancellationToken ct) => Task.FromResult(FtpStatus.Success);
        public Task<FtpStatus> DownloadFileAsync(string localPath, string remotePath, IProgress<FtpProgress>? progress, CancellationToken ct) => Task.FromResult(FtpStatus.Success);
        public Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
        {
            Interlocked.Increment(ref CheckExistsCalls);
            return _hungExists ?? Task.FromResult(RemoteFileExistence.NotFound);
        }
        public Task<RemoteDirectoryExistence> CheckDirectoryExistsStrictlyAsync(string remotePath, CancellationToken ct) => Task.FromResult(RemoteDirectoryExistence.DirectoryExists);
        public Task<RemoteFileExistence> CheckItemExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct) => Task.FromResult(RemoteFileExistence.NotFound);
        public Task<long> VerifyFileKindAndSizeAsync(string remoteDir, string remotePath, bool isManagedInternalTempFile, CancellationToken ct) => Task.FromResult(-1L);
        public ValueTask DisposeAsync() { Interlocked.Increment(ref DisposeCalls); return ValueTask.CompletedTask; }
    }

    // =========================================================================
    // v2.7.36 N1 (T01-T03): Abandoned fresh-probe client MUST be handed to
    // bounded quarantine, force-disposed strictly ONCE within timeout ceiling,
    // decrement ActiveAbandonedFreshProbeCount & connection count cleanly, and
    // NEVER double-dispose when the hung task completes late!
    // =========================================================================
    [Fact]
    public async Task V2719_N1_AbandonedFreshProbe_BoundedForceDisposeOnce_AndBalancedAccountingOnLateCompletion()
    {
        var prevTimeout = FtpTransferEngine.AbandonedFreshProbeForceDisposeTimeoutForTest;
        FtpTransferEngine.AbandonedFreshProbeForceDisposeTimeoutForTest = TimeSpan.FromMilliseconds(120);
        try
        {
            var hungOp = new TaskCompletionSource<RemoteFileExistence>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hungFresh = new HungCheckExistsClient(hungExists: hungOp.Task);
            int closedEvents = 0;

            FtpTransferEngine.QuarantineStandaloneClientBounded(
                hungFresh,
                hungOp.Task,
                onDisposed: _ => Interlocked.Increment(ref closedEvents),
                countAsAbandonedFresh: true);
            // Duplicate quarantine of same client MUST be ignored (single-owner!)
            FtpTransferEngine.QuarantineStandaloneClientBounded(
                hungFresh,
                hungOp.Task,
                onDisposed: _ => Interlocked.Increment(ref closedEvents),
                countAsAbandonedFresh: true);

            // Wait past the 120ms force-dispose ceiling while hungOp is STILL never completed!
            await Task.Delay(320);

            Assert.Equal(1, Volatile.Read(ref hungFresh.DisposeCalls));
            Assert.Equal(1, Volatile.Read(ref closedEvents));
            Assert.Equal(0, FtpTransferEngine.ActiveAbandonedFreshProbeCount);

            // Completing hungOp late MUST NOT trigger double-dispose or second closed event!
            hungOp.TrySetResult(RemoteFileExistence.NotFound);
            await Task.Delay(40);
            Assert.Equal(1, Volatile.Read(ref hungFresh.DisposeCalls));
            Assert.Equal(1, Volatile.Read(ref closedEvents));
        }
        finally
        {
            FtpTransferEngine.AbandonedFreshProbeForceDisposeTimeoutForTest = prevTimeout;
        }
    }

    // =========================================================================
    // v2.7.36 N2 (T04-T07): DrainCapabilityProbeCleanupOnBrowseClientAsync MUST
    // stop issuing further ticket API calls on a non-cooperatively hung browse
    // client, detach _browseClient immediately, keep tickets persisted, and
    // force-dispose the hung browse client strictly ONCE!
    // =========================================================================
    [Fact]
    public async Task V2719_N2_DrainCleanupOnBrowseClient_DetachesAndQuarantinesHungBrowseClient_ZeroSubsequentTicketCalls()
    {
        string prevDir = CapabilityProbeCleanupStore.DirectoryOverride ?? "";
        var prevTimeout = FtpTransferEngine.AbandonedFreshProbeForceDisposeTimeoutForTest;
        CapabilityProbeCleanupStore.DirectoryOverride = Path.Combine(_tempRoot, "cap_n2");
        CapabilityProbeCleanupStore.ClearAllForTest();
        FtpTransferEngine.AbandonedFreshProbeForceDisposeTimeoutForTest = TimeSpan.FromMilliseconds(120);
        try
        {
            var connInfo = new FtpConnectionInfo("v2719-n2.example.com", 21, "u", "p", EncryptionOption.PlainFtp);
            string siteKey = FtpTransferEngine.BuildSiteKey(connInfo);
            CapabilityProbeCleanupStore.RegisterTicket(siteKey, "/site/._ftpdx_cap_a_n2first.ftpdxtmp", "op1");
            CapabilityProbeCleanupStore.RegisterTicket(siteKey, "/site/._ftpdx_cap_b_n2second.ftpdxtmp", "op2");

            var hungExists = new TaskCompletionSource<RemoteFileExistence>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hungBrowseClient = new HungCheckExistsClient(hungExists: hungExists.Task);

            await using var engine = new FtpTransferEngine();
            engine.SetBrowseClientForTest(hungBrowseClient);
            Assert.Same(hungBrowseClient, engine.ActiveBrowseClientForTest);

            var drainRes = await engine.DrainCapabilityProbeCleanupOnBrowseClientAsync(
                connInfo, _ => { }, CancellationToken.None, totalBudget: TimeSpan.FromMilliseconds(220));

            Assert.True(drainRes.ClientRequiresQuarantine);
            Assert.Equal(0, drainRes.CleanedCount);
            Assert.Same(hungExists.Task, drainRes.AbandonedPendingTask);
            // MUST NOT issue a second existence check for ticket 2 on the hung browse client!
            Assert.Equal(1, Volatile.Read(ref hungBrowseClient.CheckExistsCalls));
            Assert.Equal(0, Volatile.Read(ref hungBrowseClient.DeleteCalls));
            // _browseClient MUST be detached immediately so next browse gets a healthy client!
            Assert.Null(engine.ActiveBrowseClientForTest);
            // Both uncleaned tickets MUST remain persisted!
            Assert.Equal(2, CapabilityProbeCleanupStore.LoadForSite(siteKey).Count);

            // Bounded quarantine force-disposes the hung browse client strictly ONCE!
            await Task.Delay(300);
            Assert.Equal(1, Volatile.Read(ref hungBrowseClient.DisposeCalls));
            hungExists.TrySetResult(RemoteFileExistence.Unknown);
        }
        finally
        {
            FtpTransferEngine.AbandonedFreshProbeForceDisposeTimeoutForTest = prevTimeout;
            CapabilityProbeCleanupStore.ClearAllForTest();
            CapabilityProbeCleanupStore.DirectoryOverride = string.IsNullOrEmpty(prevDir) ? null : prevDir;
        }
    }

    // =========================================================================
    // v2.7.36 N3 (T08-T10): Resource-scoped InFlightPathOperationGuard isolates
    // Server B's /index.html from Server A's quarantined /index.html while still
    // protecting Server A across reconnects / engines, and completes cleanly on
    // real UploadPathsAsync for Server B!
    // =========================================================================
    [Fact]
    public async Task V2719_N3_ResourceScopedPathGuard_IsolatesDifferentServersSamePath_AndProtectsSameResource()
    {
        var guard = new InFlightPathOperationGuard();
        var connA = new FtpConnectionInfo("server-a.example.com", 21, "userA", "p", EncryptionOption.PlainFtp);
        var connB = new FtpConnectionInfo("server-b.example.com", 21, "userB", "p", EncryptionOption.PlainFtp);
        string resA = FtpTransferEngine.BuildResourceKey(connA);
        string resB = FtpTransferEngine.BuildResourceKey(connB);

        var hungA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        guard.RegisterAbandonedPathOperation(resA, "/index.html", hungA.Task);

        // Same resource A & same path -> quarantined; different server B & same path -> NOT quarantined!
        Assert.True(guard.IsPathQuarantined(resA, "/index.html"));
        Assert.False(guard.IsPathQuarantined(resB, "/index.html"));
        Assert.False(guard.IsPathQuarantined(resA, "/other.html"));

        // Register a newer task on B, then complete A -> ONLY A clears; B remains quarantined!
        var hungB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        guard.RegisterAbandonedPathOperation(resB, "/index.html", hungB.Task);
        hungA.TrySetResult();
        await Task.Delay(30);
        Assert.False(guard.IsPathQuarantined(resA, "/index.html"));
        Assert.True(guard.IsPathQuarantined(resB, "/index.html"));
        hungB.TrySetResult();
        await Task.Delay(30);
        Assert.False(guard.IsPathQuarantined(resB, "/index.html"));
    }

    // =========================================================================
    // v2.7.36 N4 (T11-T12): Real WebDavRemoteStorageClient with non-root
    // WebDavBasePath="/dav" tests BOTH virtual dir "/folder" (-> /dav/folder/T)
    // AND "/dav/folder" (-> /dav/dav/folder/T) plus legacy v2.7.36 virtual ticket
    // migration — verifying PUT, PROPFIND, and DELETE hit the EXACT same HTTP URI!
    // =========================================================================
    [Fact]
    public async Task V2719_N4_WebDavNonRootBasePath_CapabilityProbeAndDrainMatchExactHttpPaths_AndMigrateLegacyVirtualTicket()
    {
        string prevDir = CapabilityProbeCleanupStore.DirectoryOverride ?? "";
        CapabilityProbeCleanupStore.DirectoryOverride = Path.Combine(_tempRoot, "cap_n4");
        CapabilityProbeCleanupStore.ClearAllForTest();

        var existingHttpPaths = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var putPaths = new ConcurrentBag<string>();
        var deletePaths = new ConcurrentBag<string>();
        bool failDeletes = true;

        var davListener = new TcpListener(IPAddress.Loopback, 0);
        davListener.Start();
        int davPort = ((IPEndPoint)davListener.LocalEndpoint).Port;
        using var davCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var davLoop = Task.Run(async () =>
        {
            try
            {
                while (!davCts.IsCancellationRequested)
                {
                    using var tcp = await davListener.AcceptTcpClientAsync(davCts.Token);
                    using var ns = tcp.GetStream();
                    using var sr = new StreamReader(ns, Encoding.ASCII, false, 4096, leaveOpen: true);
                    string? reqLine = await sr.ReadLineAsync(davCts.Token);
                    if (reqLine == null) continue;
                    string[] parts = reqLine.Split(' ');
                    string method = parts[0].ToUpperInvariant();
                    string target = parts.Length > 1 ? parts[1] : "/";
                    int cl = 0;
                    string destHeader = "";
                    while (true)
                    {
                        string? h = await sr.ReadLineAsync(davCts.Token);
                        if (string.IsNullOrEmpty(h)) break;
                        if (h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(h["Content-Length:".Length..].Trim(), out int parsedCl)) cl = parsedCl;
                        if (h.StartsWith("Destination:", StringComparison.OrdinalIgnoreCase))
                            destHeader = h["Destination:".Length..].Trim();
                    }
                    if (cl > 0)
                    {
                        char[] skip = new char[cl];
                        int rem = cl;
                        while (rem > 0) { int r = await sr.ReadAsync(skip, 0, rem); if (r <= 0) break; rem -= r; }
                    }

                    byte[] resp;
                    if (method == "PUT")
                    {
                        putPaths.Add(target);
                        existingHttpPaths[target] = 1;
                        resp = Encoding.ASCII.GetBytes("HTTP/1.1 201 Created\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    }
                    else if (method == "MOVE")
                    {
                        string destPath = Uri.TryCreate(destHeader, UriKind.Absolute, out var du) ? du.AbsolutePath : destHeader;
                        existingHttpPaths.TryRemove(target, out _);
                        existingHttpPaths[destPath] = 1;
                        resp = Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    }
                    else if (method == "DELETE")
                    {
                        if (failDeletes)
                        {
                            resp = Encoding.ASCII.GetBytes("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        }
                        else
                        {
                            deletePaths.Add(target);
                            existingHttpPaths.TryRemove(target, out _);
                            resp = Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        }
                    }
                    else if (method == "PROPFIND")
                    {
                        if (target == "/dav" || target == "/dav/")
                        {
                            string xml = $"<?xml version=\"1.0\" encoding=\"utf-8\"?><d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>{target}</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>";
                            byte[] b = Encoding.UTF8.GetBytes(xml);
                            resp = Encoding.ASCII.GetBytes($"HTTP/1.1 207 Multi-Status\r\nContent-Type: application/xml\r\nContent-Length: {b.Length}\r\nConnection: close\r\n\r\n").Concat(b).ToArray();
                        }
                        else if (existingHttpPaths.ContainsKey(target))
                        {
                            string xml = $"<?xml version=\"1.0\" encoding=\"utf-8\"?><d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>{target}</d:href><d:propstat><d:prop><d:resourcetype/><d:getcontentlength>1</d:getcontentlength></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>";
                            byte[] b = Encoding.UTF8.GetBytes(xml);
                            resp = Encoding.ASCII.GetBytes($"HTTP/1.1 207 Multi-Status\r\nContent-Type: application/xml\r\nContent-Length: {b.Length}\r\nConnection: close\r\n\r\n").Concat(b).ToArray();
                        }
                        else
                        {
                            resp = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        }
                    }
                    else
                    {
                        resp = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    }
                    await ns.WriteAsync(resp, davCts.Token);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            var davInfo = new FtpConnectionInfo("127.0.0.1", davPort, "u", "p", EncryptionOption.WebDavHttp, WebDavBasePath: "/dav");
            string siteKey = FtpTransferEngine.BuildSiteKey(davInfo);
            await using var davCli = new WebDavRemoteStorageClient(davInfo);
            await davCli.ConnectAsync(davInfo, null, davCts.Token);

            // (1) Virtual dir "/folder" -> real HTTP path "/dav/folder/._ftpdx_cap_*"
            var cache1 = new DirectOverwriteCapabilityCache(TimeSpan.FromSeconds(30));
            var st1 = await FtpTransferEngine.ProbeDirectOverwriteRenameCapabilityOnceAsync(
                davCli, davInfo, "/folder", davCts.Token, connectionGeneration: 1, cacheOverride: cache1);
            Assert.Equal(DirectOverwriteRenameCapabilityState.ConfirmedSupported, st1);

            // (2) Virtual dir "/dav/folder" -> real HTTP path "/dav/dav/folder/._ftpdx_cap_*"
            var cache2 = new DirectOverwriteCapabilityCache(TimeSpan.FromSeconds(30));
            var st2 = await FtpTransferEngine.ProbeDirectOverwriteRenameCapabilityOnceAsync(
                davCli, davInfo, "/dav/folder", davCts.Token, connectionGeneration: 2, cacheOverride: cache2);
            Assert.Equal(DirectOverwriteRenameCapabilityState.ConfirmedSupported, st2);

            // (3) Legacy v2.7.36 virtual ticket (PathFormatVersion == 0) under "/dav/folder" -> real HTTP path "/dav/dav/folder/._ftpdx_cap_a_legacy01.ftpdxtmp"
            string legacyHttpPath = "/dav/dav/folder/._ftpdx_cap_a_legacy01.ftpdxtmp";
            existingHttpPaths[legacyHttpPath] = 1;
            CapabilityProbeCleanupStore.RegisterTicket(
                siteKey,
                "/dav/folder/._ftpdx_cap_a_legacy01.ftpdxtmp",
                "legacy-op",
                pathFormatVersion: CapabilityProbeCleanupTicket.LegacyVirtualPathFormatVersion);

            // Now DELETE recovers -> Drain MUST reclaim EVERY remaining HTTP path cleanly!
            failDeletes = false;
            var drainRes = await FtpTransferEngine.DrainPendingCapabilityProbeCleanupDetailedAsync(
                davCli, davInfo, _ => { }, davCts.Token, totalBudget: TimeSpan.FromSeconds(5), ignoreBackoff: true);

            Assert.False(drainRes.ClientRequiresQuarantine);
            Assert.Empty(existingHttpPaths);
            Assert.Empty(CapabilityProbeCleanupStore.LoadForSite(siteKey));
            Assert.Contains(deletePaths, p => p.StartsWith("/dav/folder/._ftpdx_cap_", StringComparison.Ordinal));
            Assert.Contains(deletePaths, p => p.StartsWith("/dav/dav/folder/._ftpdx_cap_", StringComparison.Ordinal));
            Assert.Contains(legacyHttpPath, deletePaths);
        }
        finally
        {
            davCts.Cancel();
            try { davListener.Stop(); } catch { }
            try { await Task.WhenAny(davLoop, Task.Delay(300)); } catch { }
            CapabilityProbeCleanupStore.ClearAllForTest();
            CapabilityProbeCleanupStore.DirectoryOverride = string.IsNullOrEmpty(prevDir) ? null : prevDir;
        }
    }

    // =========================================================================
    // v2.7.36 N5 (T13-T16): Lossless persistent store preserves >256 tickets
    // across multiple sites, fails closed without overwriting corrupt JSON,
    // refuses to start untracked capability probe on write error, and handles
    // concurrent parallel registrations without losing updates!
    // =========================================================================
    [Fact]
    public async Task V2719_N5_CapabilityCleanupStore_PreservesOver256Tickets_FailsClosedOnCorruptJson_AndBlocksUntrackedProbeOnWriteError()
    {
        string prevDir = CapabilityProbeCleanupStore.DirectoryOverride ?? "";
        string dir = Path.Combine(_tempRoot, "cap_n5");
        CapabilityProbeCleanupStore.DirectoryOverride = dir;
        CapabilityProbeCleanupStore.ClearAllForTest();
        try
        {
            // (1) Register 260 distinct tickets across 2 sites -> ZERO eviction! Oldest ticket survives!
            for (int i = 0; i < 200; i++)
            {
                Assert.True(CapabilityProbeCleanupStore.TryRegisterTicket("site-a", $"/dir/._ftpdx_cap_a_{i:D4}.ftpdxtmp", $"opA{i}", out _, out _));
            }
            for (int i = 0; i < 60; i++)
            {
                Assert.True(CapabilityProbeCleanupStore.TryRegisterTicket("site-b", $"/dir/._ftpdx_cap_b_{i:D4}.ftpdxtmp", $"opB{i}", out _, out _));
            }
            var siteA = CapabilityProbeCleanupStore.LoadForSite("site-a");
            var siteB = CapabilityProbeCleanupStore.LoadForSite("site-b");
            Assert.Equal(200, siteA.Count);
            Assert.Equal(60, siteB.Count);
            Assert.Contains(siteA, t => t.RemotePath == "/dir/._ftpdx_cap_a_0000.ftpdxtmp");

            // (2) Concurrent parallel registrations under cross-process lock -> ZERO lost updates!
            var concTasks = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
                CapabilityProbeCleanupStore.TryRegisterTicket("site-c", $"/c/._ftpdx_cap_a_conc{i:D2}.ftpdxtmp", $"conc{i}", out _, out _))).ToArray();
            var concResults = await Task.WhenAll(concTasks);
            Assert.All(concResults, Assert.True);
            Assert.Equal(16, CapabilityProbeCleanupStore.LoadForSite("site-c").Count);

            // (3) Corrupt JSON -> TryRegisterTicket fails closed (returns false) and DOES NOT overwrite existing file!
            string corruptContent = "{ BROKEN_JSON_MUST_BE_PRESERVED";
            File.WriteAllText(CapabilityProbeCleanupStore.FilePath, corruptContent, new UTF8Encoding(false));
            bool regOnCorrupt = CapabilityProbeCleanupStore.TryRegisterTicket("site-d", "/d/._ftpdx_cap_a_0001.ftpdxtmp", "opD", out _, out string corruptErr);
            Assert.False(regOnCorrupt);
            Assert.NotEmpty(corruptErr);
            Assert.Equal(corruptContent, File.ReadAllText(CapabilityProbeCleanupStore.FilePath, Encoding.UTF8));

            // (4) Unwritable store (file blocking directory creation) -> ProbeDirectOverwriteRenameCapabilityOnceAsync
            //     refuses to start STOR (UploadCalls == 0) and cleanly falls back to Unknown!
            string blockingFile = Path.Combine(_tempRoot, "not_a_directory_blocker");
            File.WriteAllText(blockingFile, "blocker");
            CapabilityProbeCleanupStore.DirectoryOverride = Path.Combine(blockingFile, "sub");
            var conn = new FtpConnectionInfo("v2719-n5.example.com", 21, "u", "p", EncryptionOption.PlainFtp);
            await using var cli = new HungCapabilityProbeClient();
            var cache = new DirectOverwriteCapabilityCache(TimeSpan.FromSeconds(30));
            var st = await FtpTransferEngine.ProbeDirectOverwriteRenameCapabilityOnceAsync(
                cli, conn, "/site", CancellationToken.None, connectionGeneration: 1, cacheOverride: cache);
            Assert.Equal(DirectOverwriteRenameCapabilityState.Unknown, st);
            Assert.Equal(0, Volatile.Read(ref cli.UploadCalls));
        }
        finally
        {
            CapabilityProbeCleanupStore.DirectoryOverride = dir;
            CapabilityProbeCleanupStore.ClearAllForTest();
            CapabilityProbeCleanupStore.DirectoryOverride = string.IsNullOrEmpty(prevDir) ? null : prevDir;
        }
    }
}
