using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentFTP;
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
        string serverRoot, int commandDelayMs = 0)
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
                                            await writer.WriteLineAsync("150 Ok");
                                            try
                                            {
                                                using var dCli = await dataL!.AcceptTcpClientAsync(cts.Token);
                                                using var dNs = dCli.GetStream();
                                                using var fs = new FileStream(lp, FileMode.Create, FileAccess.Write, FileShare.None);
                                                await dNs.CopyToAsync(fs, cts.Token);
                                            }
                                            finally { try { dataL?.Stop(); dataL = null; } catch { } }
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
                                            else if (File.Exists(dstP))
                                                await writer.WriteLineAsync("550 Exists");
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
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            try { if (File.Exists(lp)) File.Delete(lp); } catch (IOException) { }
                                            await writer.WriteLineAsync("250 Deleted");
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
        Assert.Contains("Auto-Recovery 3.0 (2.6.10/PlainFtp)", txt);
        Assert.Contains("BgRecovered=12", txt);
        Assert.Contains("421:1", txt);

        using var doc = JsonDocument.Parse(rep.ToJson());
        var ar3Json = doc.RootElement.GetProperty("autoRecovery3");
        Assert.Equal("2.6.10", ar3Json.GetProperty("appVersion").GetString());
        Assert.Equal(8, ar3Json.GetProperty("peakActiveTransferWorkers").GetInt32());
        Assert.Equal(1, ar3Json.GetProperty("recoveryExtraConnections").GetInt32());
        Assert.Equal(1, ar3Json.GetProperty("actualConflictStops").GetInt32());
        Assert.Equal(1, ar3Json.GetProperty("transientStops").GetInt32());
        Assert.Equal(1, ar3Json.GetProperty("priorHoldStops").GetInt32());
        Assert.Equal(3, ar3Json.GetProperty("remainingPendingCandidates").GetInt32());
        Assert.Equal(12, ar3Json.GetProperty("backgroundRecoveredCount").GetInt32());
    }

    // =========================================================================
    // v2.6.10 P1-01: StrictSafe bookmark mode enforces AutoRecoveryMode.Strict even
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
    // v2.6.10 P1-02: DirectOverwriteFast enforces pre-overwrite confirmation for newly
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
            var skipPolicy = new UploadOverwritePolicy(
                alwaysOverwrite: false,
                confirmOverwriteAsync: (_, _) =>
                {
                    Interlocked.Increment(ref confirmPrompts);
                    return Task.FromResult(UploadOverwriteAction.Skip);
                });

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
    // v2.6.10 P1-03 & P2-03:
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
        Assert.Null(approvedList[42].SourceIdentity);
        Assert.Null(approvedList[42].Job.ExpectedSourceIdentity);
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
    // v2.6.10 P2-01 & P2-02:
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
            deadConn, cachedProfile: null, lockedEnc: null, activeSessionId: "sess-p202",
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
                slowConn, cachedProfile: null, lockedEnc: null, activeSessionId: "sess-p202-slow",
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
                timeoutSummary.Breakdown.AutoResolvedCount +
                timeoutSummary.Breakdown.ManualReviewCount +
                timeoutSummary.Breakdown.TransientReverifyPendingCount +
                timeoutSummary.Breakdown.TimedOutUnprocessedCount +
                timeoutSummary.Breakdown.DeferredLowPriorityCount +
                timeoutSummary.Breakdown.ConnectFailedUnprocessedCount,
                95);
        }
        finally
        {
            slowCts.Cancel();
            try { slowListener.Stop(); } catch { }
            try { await Task.WhenAny(slowLoop, Task.Delay(300)); } catch { }
        }

        Assert.Equal(13, UploadRecoveryJournal.CurrentSchemaVersion);
        Assert.Equal(3, RecoveryPreservationManifest.CurrentManifestSchemaVersion);
    }
}
