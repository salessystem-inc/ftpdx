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

    private static (TcpListener Listener, int Port, Task Loop, CancellationTokenSource Cts) StartMinimalLoopbackFtpServer(
        string serverRoot, Action<string, string>? onCmd = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        string ResolveLocal(string rem)
        {
            string rel = rem.Replace('\\', '/').TrimStart('/');
            return string.IsNullOrEmpty(rel) ? serverRoot : Path.Combine(serverRoot, rel.Replace('/', Path.DirectorySeparatorChar));
        }

        var loop = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(cts.Token);
                    _ = Task.Run(async () =>
                    {
                        using (tcp)
                        using (var ns = tcp.GetStream())
                        using (var reader = new StreamReader(ns, Encoding.UTF8))
                        using (var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\r\n" })
                        {
                            await writer.WriteLineAsync("220 FTPDX Schema13 Test Server");
                            string cwd = "/";
                            TcpListener? dataL = null;
                            string? rnfr = null;
                            string ResolveRel(string a)
                            {
                                if (string.IsNullOrWhiteSpace(a)) return cwd;
                                string t = a.Trim();
                                return t.StartsWith("/") ? t : (cwd.TrimEnd('/') + "/" + t);
                            }
                            try
                            {
                                while (!cts.IsCancellationRequested)
                                {
                                    string? line = await reader.ReadLineAsync(cts.Token);
                                    if (line == null) break;
                                    int sp = line.IndexOf(' ');
                                    string cmd = (sp < 0 ? line : line[..sp]).ToUpperInvariant();
                                    string arg = sp < 0 ? "" : line[(sp + 1)..];
                                    onCmd?.Invoke(cmd, arg);
                                    switch (cmd)
                                    {
                                        case "USER": await writer.WriteLineAsync("331 Ok"); break;
                                        case "PASS": await writer.WriteLineAsync("230 Logged in"); break;
                                        case "SYST": await writer.WriteLineAsync("215 UNIX Type: L8"); break;
                                        case "FEAT": await writer.WriteLineAsync("211-Features:\r\n UTF8\r\n SIZE\r\n MDTM\r\n MLST type*;size*;modify*;\r\n MLSD\r\n211 End"); break;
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
                                            if (File.Exists(lp)) await writer.WriteLineAsync($"213 {new FileInfo(lp).Length}");
                                            else await writer.WriteLineAsync("550 No such file");
                                            break;
                                        }
                                        case "MLST":
                                        {
                                            string p = ResolveRel(arg);
                                            string lp = ResolveLocal(p);
                                            if (File.Exists(lp))
                                            {
                                                var fi = new FileInfo(lp);
                                                await writer.WriteLineAsync($"250-Listing\r\n type=file;size={fi.Length};modify={fi.LastWriteTimeUtc:yyyyMMddHHmmss}; {p}\r\n250 End");
                                            }
                                            else if (Directory.Exists(lp))
                                                await writer.WriteLineAsync($"250-Listing\r\n type=dir; {p}\r\n250 End");
                                            else
                                                await writer.WriteLineAsync("550 No such file or directory");
                                            break;
                                        }
                                        case "MLSD":
                                        case "LIST":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            await writer.WriteLineAsync("150 Ok");
                                            try
                                            {
                                                using var dCli = await dataL!.AcceptTcpClientAsync(cts.Token);
                                                using var dw = new StreamWriter(dCli.GetStream(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\r\n" };
                                                if (Directory.Exists(lp))
                                                {
                                                    foreach (var f in Directory.GetFiles(lp))
                                                    {
                                                        var fi = new FileInfo(f);
                                                        await dw.WriteLineAsync($"type=file;size={fi.Length};modify={fi.LastWriteTimeUtc:yyyyMMddHHmmss}; {fi.Name}");
                                                    }
                                                }
                                            }
                                            finally { try { dataL?.Stop(); dataL = null; } catch { } }
                                            await writer.WriteLineAsync("226 Ok");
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
                                                using var fs = new FileStream(lp, FileMode.Create, FileAccess.Write, FileShare.None);
                                                await dCli.GetStream().CopyToAsync(fs, cts.Token);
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
                                                File.Move(ResolveLocal(rnfr), dst, overwrite: true);
                                                await writer.WriteLineAsync("250 Renamed");
                                            }
                                            else await writer.WriteLineAsync("550 Failed");
                                            rnfr = null;
                                            break;
                                        }
                                        case "DELE":
                                        {
                                            string lp = ResolveLocal(ResolveRel(arg));
                                            if (File.Exists(lp)) { File.Delete(lp); await writer.WriteLineAsync("250 Deleted"); }
                                            else await writer.WriteLineAsync("550 Not found");
                                            break;
                                        }
                                        case "QUIT": await writer.WriteLineAsync("221 Bye"); return;
                                        default: await writer.WriteLineAsync("502 Not implemented"); break;
                                    }
                                }
                            }
                            catch { }
                            finally { try { dataL?.Stop(); } catch { } }
                        }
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
