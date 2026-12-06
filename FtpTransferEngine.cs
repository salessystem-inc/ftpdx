using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Authentication;
using System.Threading;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using System.Threading.Tasks;
using FluentFTP;
using FluentFTP.Exceptions;

namespace FTPDX;

public record FtpConnectionInfo(
    string Host,
    int Port,
    string User,
    string Password,
    EncryptionOption Encryption = EncryptionOption.Auto,
    bool AllowInvalidCert = false);

public record RemoteSelectionTarget(string FullName, string Name, bool IsDirectory, long Size);

public enum TransferJobKind
{
    FileTransfer,
    DirectoryScan
}

public record TransferJob(
    string RemotePath,
    string LocalPath,
    long Size,
    bool IsUpload,
    TransferJobKind Kind = TransferJobKind.FileTransfer,
    string LocalBaseDir = "",
    string FilterFoldersCsv = "");

public record FailedTransferItem(
    TransferJob Job,
    string ErrorMessage,
    DateTime FailedAt,
    string SiteKey = "",
    string Host = "",
    int Port = 0,
    string User = "",
    string SessionId = "",
    bool IsCanceledIncomplete = false);

public enum RemoteFileExistence
{
    Exists,
    NotFound,
    Unknown
}

public record BackupFileSnapshot(
    string RemotePath,
    bool RemoteExisted,
    long RemoteSize,
    DateTime RemoteModifiedUtc,
    string BackupLocalPath,
    string RelativeBackupPath,
    string Sha256,
    bool RenamedForWindows,
    bool WasRebackedUpBeforeUpload = false);

public record UploadBackupConfig(
    string RootDirectory,
    string SiteLabel,
    bool AbortOnBackupFailure = true);

public record UploadBackupSummary(
    bool Enabled,
    string SnapshotDirectory,
    int CheckedCount,
    int BackedUpCount,
    int NewFileCount,
    int FailedCount,
    long TotalBytes,
    bool WasCanceled,
    bool AuthFailed,
    bool AbortedUpload,
    string? AbortReason,
    ConcurrentDictionary<string, BackupFileSnapshot>? Snapshots = null,
    string ManifestPath = "",
    string FilesDirectory = "",
    object? ManifestSyncRoot = null,
    HashSet<string>? UsedBackupLocalPaths = null);

public record TransferResult(
    int Completed,
    int Skipped,
    int Failed,
    bool WasCanceled,
    bool AuthFailed,
    List<FailedTransferItem> Failures,
    UploadBackupSummary? BackupSummary = null,
    int CanceledCount = 0,
    int ScanErrorCount = 0,
    List<FailedTransferItem>? CanceledItems = null);

public record PreviewTopEntry(
    string TopName,
    bool IsDirectory,
    int FileCount,
    int SkipCount,
    long TotalBytes,
    string SourcePath,
    string DestPath,
    List<string> MatchedFilterFolders);

public record TransferPreviewResult(
    bool IsUpload,
    string DestinationRoot,
    string FilterSummary,
    List<PreviewTopEntry> TopEntries,
    List<TransferJob> Jobs,
    int TotalFiles,
    int SkipCount,
    long TotalBytes,
    bool WasCanceled,
    int ScanErrorCount = 0,
    List<FailedTransferItem>? ScanErrors = null);

internal sealed class SyncProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;
    private volatile bool _completed;

    public SyncProgress(Action<T> handler) => _handler = handler;

    public void Complete() => _completed = true;

    public void Report(T value)
    {
        if (!_completed) _handler(value);
    }
}

public enum UploadJournalState
{
    TempPendingCleanup,
    TempUploaded,
    OldStagedPending,
    OldStagedConfirmed,
    Swapped,
    RollbackPending,
    Completed
}

public sealed class UploadJournalEntry
{
    public string Id { get; set; } = "";
    public string SiteKey { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string User { get; set; } = "";
    public string RemotePath { get; set; } = "";
    public string TempRemotePath { get; set; } = "";
    public string OldRemotePath { get; set; } = "";
    public UploadJournalState State { get; set; }
    public string UpdatedAtUtc { get; set; } = "";
}

internal static class UploadRecoveryJournal
{
    private static readonly object FileLock = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string JournalPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FTPDX",
        "recovery_journal.json");

    public static List<UploadJournalEntry> LoadForSite(string siteKey)
    {
        lock (FileLock)
        {
            return LoadAllUnlocked()
                .Where(e => string.Equals(e.SiteKey, siteKey, StringComparison.Ordinal))
                .ToList();
        }
    }

    public static void Upsert(UploadJournalEntry entry)
    {
        lock (FileLock)
        {
            entry.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
            var list = LoadAllUnlocked();
            int idx = list.FindIndex(x => string.Equals(x.Id, entry.Id, StringComparison.Ordinal));
            if (idx >= 0) list[idx] = entry;
            else list.Add(entry);
            SaveAllUnlocked(list);
        }
    }

    public static void Remove(string entryId)
    {
        lock (FileLock)
        {
            var list = LoadAllUnlocked();
            int removed = list.RemoveAll(x => string.Equals(x.Id, entryId, StringComparison.Ordinal));
            if (removed > 0) SaveAllUnlocked(list);
        }
    }

    private static List<UploadJournalEntry> LoadAllUnlocked()
    {
        try
        {
            if (!File.Exists(JournalPath)) return new List<UploadJournalEntry>();
            string json = File.ReadAllText(JournalPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<UploadJournalEntry>>(json) ?? new List<UploadJournalEntry>();
        }
        catch
        {
            return new List<UploadJournalEntry>();
        }
    }

    private static void SaveAllUnlocked(List<UploadJournalEntry> entries)
    {
        try
        {
            string? dir = Path.GetDirectoryName(JournalPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = $"{JournalPath}.{Guid.NewGuid():N}.ftpdxtmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entries, JsonOpts), new UTF8Encoding(false));
            File.Move(tmp, JournalPath, overwrite: true);
        }
        catch { }
    }
}

public enum UploadOverwriteDecision
{
    OverwriteOnce,
    OverwriteAlways,
    SkipOnce,
    SkipAll,
    CancelTransfer
}

public record UploadOverwritePromptInfo(
    string RemotePath,
    string LocalPath,
    long LocalSize,
    DateTime LocalModified,
    long RemoteSize,
    DateTime RemoteModified);

public sealed class UploadOverwritePolicy
{
    private volatile bool _alwaysOverwrite;

    public bool AlwaysOverwrite
    {
        get => _alwaysOverwrite;
        set => _alwaysOverwrite = value;
    }

    public Func<UploadOverwritePromptInfo, Task<UploadOverwriteDecision>>? ConfirmOverwriteAsync { get; init; }
    public Action? OnAlwaysOverwriteEnabled { get; init; }

    public UploadOverwritePolicy(bool alwaysOverwrite)
    {
        _alwaysOverwrite = alwaysOverwrite;
    }
}

public class FtpTransferEngine : IAsyncDisposable
{
    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private const int MaxScanDepth = 64;

    /// <summary>
    /// 特定フォルダ抽出の区切り文字（ファイル名に使用できない / \ | : * ? &lt; &gt; および , ; 、 に対応）
    /// </summary>
    public static readonly char[] FilterFolderDelimiters =
        { '/', '\\', '|', ':', '*', '?', '<', '>', ',', ';', '、' };

    public static HashSet<string> ParseFilterFolderNames(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return rawInput
            .Split(FilterFolderDelimiters, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private FtpConnectionInfo? _connInfo;
    private FtpProfile? _negotiatedProfile;
    private FtpEncryptionMode? _establishedEncryptionMode;
    private string _activeSessionId = "";
    private AsyncFtpClient? _browseClient;
    private readonly SemaphoreSlim _browseLock = new(1, 1);
    private CancellationTokenSource? _keepAliveCts;
    private Task? _keepAliveTask;
    private int _disposed;

    // 421 受信時の動的スロットリング（全ワーカー共有の待機期限 UTC Ticks）
    private long _globalThrottleUntilTicks;

    public bool IsConfigured => _connInfo != null;
    public bool IsConnected => _browseClient?.IsConnected == true;
    public FtpConnectionInfo? ActiveConnectionInfo => _connInfo;
    public string ActiveSessionId => _activeSessionId;
    public string ActiveSiteKey => _connInfo == null ? "" : BuildSiteKey(_connInfo.Host, _connInfo.Port, _connInfo.User, _connInfo.Encryption);
    public string ActiveConnectionDisplay => _connInfo == null
        ? ""
        : (string.IsNullOrWhiteSpace(_connInfo.User)
            ? $"{_connInfo.Host}:{_connInfo.Port} ({_connInfo.Encryption})"
            : $"{_connInfo.User}@{_connInfo.Host}:{_connInfo.Port} ({_connInfo.Encryption})");

    /// <summary>
    /// P1-01: ホスト名のみ大文字小文字を区別せず、ユーザー名(Ordinal)および接続方式を厳密に含めたサイト識別キーを生成する。
    /// </summary>
    public static string BuildSiteKey(string host, int port, string user, EncryptionOption encryption = EncryptionOption.Auto)
        => $"{host.Trim().ToLowerInvariant()}|{port}|{user.Trim()}|{(int)encryption}";

    public event Action<string>? ConnectionStateChanged;

    private static void ValidateConnectionInfo(FtpConnectionInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.Host) || info.Host.Any(c => c is '\r' or '\n' or '\0' || char.IsControl(c)))
            throw new ArgumentException("ホスト名に無効な制御文字が含まれています。", nameof(info));
        if (info.User.Any(c => c is '\r' or '\n' or '\0'))
            throw new ArgumentException("ユーザー名に無効な改行または制御文字が含まれています。", nameof(info));
        if (info.Port < 1 || info.Port > 65535)
            throw new ArgumentOutOfRangeException(nameof(info), "ポート番号は 1〜65535 の範囲で指定してください。");
    }

    private static AsyncFtpClient CreateClient(FtpConnectionInfo info)
    {
        ValidateConnectionInfo(info);
        var client = new AsyncFtpClient(info.Host, info.User, info.Password, info.Port);
        client.Config.ConnectTimeout = 10000;
        client.Config.ReadTimeout = 30000;
        client.Config.DataConnectionConnectTimeout = 10000;
        client.Config.DataConnectionReadTimeout = 30000;
        client.Config.RetryAttempts = 0; // 自前の指数バックオフ＋ジッター制御を使用
        client.Config.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13; // SSL3 / TLS 1.0 / 1.1 ダウングレード防止
        client.Config.ValidateAnyCertificate = info.AllowInvalidCert;
        client.Config.EncryptionMode = info.Encryption switch
        {
            EncryptionOption.PlainFtp => FtpEncryptionMode.None,
            EncryptionOption.ExplicitFtps => FtpEncryptionMode.Explicit,
            EncryptionOption.ImplicitFtps => FtpEncryptionMode.Implicit,
            _ => FtpEncryptionMode.Auto
        };
        return client;
    }

    private static async Task<FtpProfile?> ConnectClientAsync(
        AsyncFtpClient client,
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        CancellationToken ct,
        FtpEncryptionMode? lockedEncryptionMode = null)
    {
        bool requireEncrypted = lockedEncryptionMode is FtpEncryptionMode.Explicit or FtpEncryptionMode.Implicit;

        if (cachedProfile != null)
        {
            try
            {
                client.LoadProfile(cachedProfile);
                client.Config.RetryAttempts = 0;
                client.Config.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                client.Config.ValidateAnyCertificate = info.AllowInvalidCert;
                if (requireEncrypted)
                {
                    client.Config.EncryptionMode = lockedEncryptionMode!.Value;
                }
                await client.Connect(ct);
                if (requireEncrypted && client.Config.EncryptionMode == FtpEncryptionMode.None)
                {
                    throw new IOException("TLS/FTPS セッションからの平文ダウングレードをブロックしました。");
                }
                return cachedProfile;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                if (requireEncrypted || info.Encryption != EncryptionOption.Auto) throw;
            }
        }

        if (requireEncrypted)
        {
            client.Config.EncryptionMode = lockedEncryptionMode!.Value;
            client.Config.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
            client.Config.ValidateAnyCertificate = info.AllowInvalidCert;
            await client.Connect(ct);
            if (client.Config.EncryptionMode == FtpEncryptionMode.None)
            {
                throw new IOException("TLS/FTPS セッションからの平文ダウングレードをブロックしました。");
            }
            return null;
        }

        if (info.Encryption == EncryptionOption.Auto)
        {
            return await client.AutoConnect(ct);
        }

        await client.Connect(ct);
        return null;
    }

    public async Task ConnectAsync(FtpConnectionInfo info, Action<string> log, CancellationToken ct)
    {
        await DisconnectAsync();
        _connInfo = info;
        _negotiatedProfile = null;
        _establishedEncryptionMode = null;
        _activeSessionId = Guid.NewGuid().ToString("N");

        await _browseLock.WaitAsync(ct);
        try
        {
            ConnectionStateChanged?.Invoke("Connecting");
            _browseClient = CreateClient(info);
            _negotiatedProfile = await ConnectClientAsync(_browseClient, info, null, ct, null);
            _establishedEncryptionMode = _browseClient.Config.EncryptionMode;
            ConnectionStateChanged?.Invoke("Connected");
            log($"接続成功: {info.Host}:{info.Port} ({_establishedEncryptionMode})");
            if (_establishedEncryptionMode == FtpEncryptionMode.None)
            {
                log("[セキュリティ注意] 平文 FTP (非暗号化) で接続されています。機密データの転送には FTPS を推奨します。");
            }
            else if (info.AllowInvalidCert)
            {
                log("[セキュリティ注意] 自己署名/未検証TLS証明書の許可が有効です。信頼できるサーバーでのみ使用してください。");
            }
        }
        catch
        {
            _connInfo = null;
            _negotiatedProfile = null;
            _establishedEncryptionMode = null;
            _activeSessionId = "";
            if (_browseClient != null)
            {
                try { await _browseClient.DisposeAsync(); } catch { }
                _browseClient = null;
            }
            ConnectionStateChanged?.Invoke("Disconnected");
            throw;
        }
        finally
        {
            _browseLock.Release();
        }

        // P1-02 / P2-16: 前回の異常切断等で残留した安全アップロード復旧ジャーナルがあれば自動復旧・清掃する
        await RecoverPendingJournalEntriesAsync(info, _negotiatedProfile, _establishedEncryptionMode, log, ct);

        // 30秒ごとに NOOP を送信して無通信切断を防止（異常時は即再接続を試行）
        _keepAliveCts = new CancellationTokenSource();
        _keepAliveTask = RunKeepAliveLoopAsync(log, _keepAliveCts.Token);
    }

    private static async Task RecoverPendingJournalEntriesAsync(
        FtpConnectionInfo info,
        FtpProfile? profile,
        FtpEncryptionMode? lockedEnc,
        Action<string> log,
        CancellationToken ct)
    {
        string siteKey = BuildSiteKey(info.Host, info.Port, info.User, info.Encryption);
        var pending = UploadRecoveryJournal.LoadForSite(siteKey);
        if (pending.Count == 0) return;

        log($"[自動復旧] 前回中断された安全アップロードの復旧ジャーナル {pending.Count} 件を検出しました。復旧・清掃を実行します...");
        AsyncFtpClient? client = null;
        try
        {
            client = CreateClient(info);
            await ConnectClientAsync(client, info, profile, ct, lockedEnc);

            foreach (var entry in pending)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!string.IsNullOrEmpty(entry.OldRemotePath) &&
                        entry.State is UploadJournalState.OldStagedPending or UploadJournalState.OldStagedConfirmed or UploadJournalState.RollbackPending)
                    {
                        var oldEx = await CheckRemoteFileExistsThreeStateAsync(client, entry.OldRemotePath, ct);
                        var mainEx = await CheckRemoteFileExistsThreeStateAsync(client, entry.RemotePath, ct);
                        if (oldEx == RemoteFileExistence.Exists && mainEx == RemoteFileExistence.NotFound)
                        {
                            await client.Rename(entry.OldRemotePath, entry.RemotePath, ct);
                            log($"[自動復旧完了] 中断時に退避されていた既存ファイルを復元しました: {entry.RemotePath}");
                        }
                        else if (oldEx == RemoteFileExistence.Exists && mainEx == RemoteFileExistence.Exists)
                        {
                            log($"[自動復旧注意] 本ファイルと退避ファイルの両方が存在します（自動削除せず保持）: {entry.OldRemotePath}");
                        }
                    }

                    if (!string.IsNullOrEmpty(entry.TempRemotePath))
                    {
                        var tmpEx = await CheckRemoteFileExistsThreeStateAsync(client, entry.TempRemotePath, ct);
                        if (tmpEx == RemoteFileExistence.Exists)
                        {
                            await client.DeleteFile(entry.TempRemotePath, ct);
                            log($"[一時ファイル回収] 残留一時ファイルを削除しました: {entry.TempRemotePath}");
                        }
                    }

                    UploadRecoveryJournal.Remove(entry.Id);
                }
                catch (Exception ex)
                {
                    log($"[自動復旧保留] {entry.RemotePath}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            log($"[自動復旧警告] 復旧接続に失敗しました: {ex.Message}");
        }
        finally
        {
            if (client != null) try { await client.DisposeAsync(); } catch { }
        }
    }

    private async Task RunKeepAliveLoopAsync(Action<string> log, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (Volatile.Read(ref _disposed) != 0) break;
                if (!await _browseLock.WaitAsync(0, ct)) continue;
                try
                {
                    if (_connInfo == null) continue;

                    if (_browseClient != null && _browseClient.IsConnected)
                    {
                        var reply = await _browseClient.Execute("NOOP", ct);
                        if (!reply.Success)
                        {
                            throw new IOException($"NOOP failed: {reply.Code} {reply.Message}");
                        }
                    }
                    else
                    {
                        ConnectionStateChanged?.Invoke("Reconnecting");
                        await ReconnectBrowseClientInternalAsync(ct);
                        ConnectionStateChanged?.Invoke("Connected");
                        log("Keep-Alive: 切断状態を検知し自動再接続しました");
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    // ハーフオープン状態のソケットを確実に破棄して即再接続を試みる
                    ConnectionStateChanged?.Invoke("Reconnecting");
                    try
                    {
                        await ReconnectBrowseClientInternalAsync(ct);
                        ConnectionStateChanged?.Invoke("Connected");
                        log("Keep-Alive: 接続異常を検知し自動復旧しました");
                    }
                    catch
                    {
                        if (_browseClient != null)
                        {
                            try { await _browseClient.DisposeAsync(); } catch { }
                            _browseClient = null;
                        }
                    }
                }
                finally
                {
                    try { _browseLock.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task ReconnectBrowseClientInternalAsync(CancellationToken ct)
    {
        if (_connInfo == null) throw new InvalidOperationException("サーバーに接続されていません。");
        if (_browseClient != null)
        {
            try { await _browseClient.DisposeAsync(); } catch { }
            _browseClient = null;
        }
        _browseClient = CreateClient(_connInfo);
        _negotiatedProfile = await ConnectClientAsync(_browseClient, _connInfo, _negotiatedProfile, ct, _establishedEncryptionMode);
    }

    private async Task<T> ExecuteBrowseWithAutoReconnectAsync<T>(Func<AsyncFtpClient, Task<T>> op, CancellationToken ct)
    {
        await _browseLock.WaitAsync(ct);
        try
        {
            if (_browseClient == null || !_browseClient.IsConnected)
            {
                ConnectionStateChanged?.Invoke("Reconnecting");
                await ReconnectBrowseClientInternalAsync(ct);
                ConnectionStateChanged?.Invoke("Connected");
            }

            try
            {
                return await op(_browseClient!);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // ハーフオープン切断でも確実に復旧させるため強制再接続して1回再試行
                ConnectionStateChanged?.Invoke("Reconnecting");
                await ReconnectBrowseClientInternalAsync(ct);
                ConnectionStateChanged?.Invoke("Connected");
                return await op(_browseClient!);
            }
        }
        finally
        {
            _browseLock.Release();
        }
    }

    public Task<FtpListItem[]> ListDirectoryAsync(string remotePath, CancellationToken ct)
    {
        string exact = ValidateExactRemotePath(remotePath);
        return ExecuteBrowseWithAutoReconnectAsync(
            c => c.GetListing(exact, FtpListOption.Auto, ct), ct);
    }

    public Task<bool> CreateDirectoryAsync(string remotePath, CancellationToken ct)
    {
        string exact = ValidateExactRemotePath(remotePath);
        return ExecuteBrowseWithAutoReconnectAsync(
            c => c.CreateDirectory(exact, ct), ct);
    }

    public Task<bool> RemoteItemExistsAsync(string remotePath, CancellationToken ct)
    {
        string exact = ValidateExactRemotePath(remotePath);
        return ExecuteBrowseWithAutoReconnectAsync(async c =>
        {
            if (await c.FileExists(exact, ct)) return true;
            if (await c.DirectoryExists(exact, ct)) return true;
            return false;
        }, ct);
    }

    public Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct)
    {
        string oldExact = ValidateExactRemotePath(oldRemotePath);
        string newExact = ValidateExactRemotePath(newRemotePath);
        return ExecuteBrowseWithAutoReconnectAsync<bool>(async c =>
        {
            await c.Rename(oldExact, newExact, ct);
            return true;
        }, ct);
    }

    public Task DeleteItemAsync(string remotePath, bool isDirectory, CancellationToken ct)
    {
        string exact = ValidateExactRemotePath(remotePath);
        return ExecuteBrowseWithAutoReconnectAsync<bool>(async c =>
        {
            if (isDirectory) await c.DeleteDirectory(exact, ct);
            else await c.DeleteFile(exact, ct);
            return true;
        }, ct);
    }

    /// <summary>
    /// P2-10 / P2-11: 明示的なスタック走査により、アクセス拒否フォルダ・読取不能ファイル・シンボリックリンクを
    /// 1件もサイレント無視せず正確に列挙・集計する。
    /// </summary>
    private static void EnumerateLocalDirectoryExplicit(
        string rootDir,
        string remoteDirPrefix,
        string siteKey,
        FtpConnectionInfo? connInfo,
        string sessionId,
        HashSet<string> seenRemote,
        List<TransferJob> jobs,
        List<FailedTransferItem> scanErrors,
        Action<string>? log,
        Action<int, string>? onScanProgress,
        CancellationToken ct,
        ref int dirFileCount,
        ref long dirBytes)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string curDir = stack.Pop();

            try
            {
                ValidateNoReparsePointFromRoot(curDir);
            }
            catch (Exception ex)
            {
                string relDir = Path.GetRelativePath(rootDir, curDir).Replace('\\', '/');
                string remDir = relDir == "." ? remoteDirPrefix : $"{remoteDirPrefix}/{relDir}";
                log?.Invoke($"[セキュリティ除外] {ex.Message}");
                scanErrors.Add(new FailedTransferItem(
                    new TransferJob(remDir, curDir, 0, true, TransferJobKind.DirectoryScan, rootDir),
                    ex.Message, DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
                continue;
            }

            string[] subDirs;
            string[] files;
            try
            {
                subDirs = Directory.GetDirectories(curDir);
                files = Directory.GetFiles(curDir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                string relDir = Path.GetRelativePath(rootDir, curDir).Replace('\\', '/');
                string remDir = relDir == "." ? remoteDirPrefix : $"{remoteDirPrefix}/{relDir}";
                string msg = $"フォルダアクセス拒否/走査失敗: {ex.Message}";
                log?.Invoke($"[探索エラー] {curDir} ({ex.Message})");
                scanErrors.Add(new FailedTransferItem(
                    new TransferJob(remDir, curDir, 0, true, TransferJobKind.DirectoryScan, rootDir),
                    msg, DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
                continue;
            }

            foreach (string sub in subDirs)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (IsReparsePointStrict(sub))
                    {
                        string relSub = Path.GetRelativePath(rootDir, sub).Replace('\\', '/');
                        string remSub = $"{remoteDirPrefix}/{relSub}";
                        string msg = "シンボリックリンク／ジャンクションフォルダを除外しました";
                        log?.Invoke($"[セキュリティ除外] {msg}: {sub}");
                        scanErrors.Add(new FailedTransferItem(
                            new TransferJob(remSub, sub, 0, true, TransferJobKind.DirectoryScan, rootDir),
                            msg, DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
                        continue;
                    }
                    stack.Push(sub);
                }
                catch (Exception ex)
                {
                    string relSub = Path.GetRelativePath(rootDir, sub).Replace('\\', '/');
                    string remSub = $"{remoteDirPrefix}/{relSub}";
                    log?.Invoke($"[探索エラー] {sub} ({ex.Message})");
                    scanErrors.Add(new FailedTransferItem(
                        new TransferJob(remSub, sub, 0, true, TransferJobKind.DirectoryScan, rootDir),
                        ex.Message, DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
                }
            }

            foreach (string file in files)
            {
                ct.ThrowIfCancellationRequested();
                string rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
                string remoteDest = $"{remoteDirPrefix}/{rel}";
                try
                {
                    if (IsReparsePointStrict(file))
                    {
                        string msg = "シンボリックリンク／ジャンクションファイルを除外しました";
                        log?.Invoke($"[セキュリティ除外] {msg}: {file}");
                        scanErrors.Add(new FailedTransferItem(
                            new TransferJob(remoteDest, file, 0, true, TransferJobKind.FileTransfer, rootDir),
                            msg, DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
                        continue;
                    }
                    var fi = new FileInfo(file);
                    long len = fi.Length;
                    if (seenRemote.Add(remoteDest))
                    {
                        jobs.Add(new TransferJob(remoteDest, file, len, true, TransferJobKind.FileTransfer, rootDir));
                        dirFileCount++;
                        dirBytes += Math.Max(0, len);
                        if (jobs.Count % 50 == 0)
                        {
                            onScanProgress?.Invoke(jobs.Count, curDir);
                        }
                    }
                    else
                    {
                        log?.Invoke($"[警告] 同一リモートパスへの重複アップロードをスキップしました: {file} -> {remoteDest}");
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    log?.Invoke($"[探索エラー] 読み取り不可のためスキップ: {file} ({ex.Message})");
                    scanErrors.Add(new FailedTransferItem(
                        new TransferJob(remoteDest, file, 0, true, TransferJobKind.FileTransfer, rootDir),
                        $"読み取り不可: {ex.Message}", DateTime.Now, siteKey, connInfo?.Host ?? "", connInfo?.Port ?? 0, connInfo?.User ?? "", sessionId));
                }
            }
        }
    }

    /// <summary>
    /// アップロード対象のプレビューを最上位階層ベースで構築する（実際の転送は行わない）。
    /// </summary>
    public static Task<TransferPreviewResult> BuildUploadPreviewAsync(
        IEnumerable<string> localPaths,
        string remoteBaseDir,
        Action<int, string>? onScanProgress,
        CancellationToken ct,
        FtpConnectionInfo? activeConn = null,
        string activeSessionId = "")
    {
        var pathList = localPaths.ToList();
        return Task.Run(() =>
        {
            var topEntries = new List<PreviewTopEntry>();
            var allJobs = new List<TransferJob>();
            var scanErrors = new List<FailedTransferItem>();
            var seenRemote = new HashSet<string>(StringComparer.Ordinal);
            string siteKey = activeConn == null ? "" : BuildSiteKey(activeConn.Host, activeConn.Port, activeConn.User, activeConn.Encryption);
            string cleanRemoteBase = ValidateExactRemotePath(remoteBaseDir).TrimEnd('/');

            try
            {
                foreach (var path in pathList)
                {
                    ct.ThrowIfCancellationRequested();

                    try
                    {
                        ValidateNoReparsePointFromRoot(path);
                    }
                    catch (Exception ex)
                    {
                        string leafName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        string remPath = string.IsNullOrWhiteSpace(leafName) ? cleanRemoteBase : $"{cleanRemoteBase}/{leafName}";
                        scanErrors.Add(new FailedTransferItem(
                            new TransferJob(remPath, path, 0, true, Directory.Exists(path) ? TransferJobKind.DirectoryScan : TransferJobKind.FileTransfer, path),
                            ex.Message, DateTime.Now, siteKey, activeConn?.Host ?? "", activeConn?.Port ?? 0, activeConn?.User ?? "", activeSessionId));
                        continue;
                    }

                    if (File.Exists(path))
                    {
                        string fileName = Path.GetFileName(path);
                        string remoteDest = $"{cleanRemoteBase}/{fileName}";
                        try
                        {
                            var fi = new FileInfo(path);
                            if (seenRemote.Add(remoteDest))
                            {
                                allJobs.Add(new TransferJob(remoteDest, path, fi.Length, true, TransferJobKind.FileTransfer, Path.GetDirectoryName(path) ?? ""));
                                onScanProgress?.Invoke(allJobs.Count, path);
                                topEntries.Add(new PreviewTopEntry(
                                    TopName: fi.Name,
                                    IsDirectory: false,
                                    FileCount: 1,
                                    SkipCount: 0,
                                    TotalBytes: Math.Max(0, fi.Length),
                                    SourcePath: path,
                                    DestPath: remoteDest,
                                    MatchedFilterFolders: new List<string>()));
                            }
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                        {
                            scanErrors.Add(new FailedTransferItem(
                                new TransferJob(remoteDest, path, 0, true, TransferJobKind.FileTransfer, Path.GetDirectoryName(path) ?? ""),
                                $"読み取り不可: {ex.Message}", DateTime.Now, siteKey, activeConn?.Host ?? "", activeConn?.Port ?? 0, activeConn?.User ?? "", activeSessionId));
                        }
                    }
                    else if (Directory.Exists(path))
                    {
                        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        string dirName = Path.GetFileName(trimmed);
                        string displayName = string.IsNullOrWhiteSpace(dirName) ? trimmed : dirName;
                        string remoteDirPrefix = string.IsNullOrWhiteSpace(dirName)
                            ? cleanRemoteBase
                            : $"{cleanRemoteBase}/{dirName}";

                        int dirFileCount = 0;
                        long dirBytes = 0;

                        onScanProgress?.Invoke(allJobs.Count, path);
                        EnumerateLocalDirectoryExplicit(
                            path, remoteDirPrefix, siteKey, activeConn, activeSessionId,
                            seenRemote, allJobs, scanErrors, null, onScanProgress, ct,
                            ref dirFileCount, ref dirBytes);

                        topEntries.Add(new PreviewTopEntry(
                            TopName: displayName,
                            IsDirectory: true,
                            FileCount: dirFileCount,
                            SkipCount: 0,
                            TotalBytes: dirBytes,
                            SourcePath: path,
                            DestPath: string.IsNullOrEmpty(remoteDirPrefix) ? "/" : remoteDirPrefix,
                            MatchedFilterFolders: new List<string>()));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return new TransferPreviewResult(true, ValidateExactRemotePath(remoteBaseDir), "", topEntries, allJobs, allJobs.Count, 0, allJobs.Sum(j => Math.Max(0, j.Size)), WasCanceled: true, ScanErrorCount: scanErrors.Count, ScanErrors: scanErrors);
            }

            long totalBytes = allJobs.Sum(j => Math.Max(0, j.Size));
            return new TransferPreviewResult(
                IsUpload: true,
                DestinationRoot: ValidateExactRemotePath(remoteBaseDir),
                FilterSummary: "",
                TopEntries: topEntries,
                Jobs: allJobs,
                TotalFiles: allJobs.Count,
                SkipCount: 0,
                TotalBytes: totalBytes,
                WasCanceled: false,
                ScanErrorCount: scanErrors.Count,
                ScanErrors: scanErrors);
        }, ct);
    }

    /// <summary>
    /// ダウンロード対象のプレビューを最上位階層ベースでスキャン・集計する（実際のダウンロードは行わない）。
    /// </summary>
    public async Task<TransferPreviewResult> BuildDownloadPreviewAsync(
        IEnumerable<RemoteSelectionTarget> selectedTargets,
        string targetFolderNamesInput,
        string localBaseDir,
        bool skipSameSize,
        Action<string> log,
        Action<int, string> onScanProgress,
        CancellationToken ct)
    {
        var connSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        var profileSnapshot = _negotiatedProfile;
        var lockedEnc = _establishedEncryptionMode;
        string sessionId = _activeSessionId;

        var filterSet = ParseFilterFolderNames(targetFolderNamesInput);
        bool filterEnabled = filterSet.Count > 0;
        string filterSummary = filterEnabled ? string.Join(" / ", filterSet) : "";

        var topEntries = new List<PreviewTopEntry>();
        var allJobs = new List<TransferJob>();
        var scanErrors = new List<FailedTransferItem>();
        var globalSeenRemote = new HashSet<string>(StringComparer.Ordinal);
        var usedLocalPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int totalSkip = 0;

        log(filterEnabled
            ? $"プレビュー探索開始: 対象フォルダ名 [{filterSummary}] 配下をスキャン中..."
            : "プレビュー探索開始: 選択対象のファイルをスキャン中...");

        AsyncFtpClient? scanClient = null;
        try
        {
            scanClient = CreateClient(connSnapshot);
            profileSnapshot = await ConnectClientAsync(scanClient, connSnapshot, profileSnapshot, ct, lockedEnc);

            foreach (var target in selectedTargets)
            {
                ct.ThrowIfCancellationRequested();

                string targetNorm = ValidateExactRemotePath(target.FullName);
                string targetLocalDest = BuildSafeLocalPath(localBaseDir, targetNorm);

                if (!target.IsDirectory)
                {
                    if (!filterEnabled)
                    {
                        if (globalSeenRemote.Add(targetNorm))
                        {
                            string uniqueLocal = EnsureUniqueLocalPath(targetLocalDest, usedLocalPaths, log, targetNorm);
                            var job = new TransferJob(targetNorm, uniqueLocal, target.Size, false, TransferJobKind.FileTransfer, localBaseDir, targetFolderNamesInput);
                            allJobs.Add(job);
                            bool willSkip = IsSameSizeLocalFile(job, skipSameSize);
                            if (willSkip) totalSkip++;

                            topEntries.Add(new PreviewTopEntry(
                                TopName: target.Name,
                                IsDirectory: false,
                                FileCount: 1,
                                SkipCount: willSkip ? 1 : 0,
                                TotalBytes: Math.Max(0, target.Size),
                                SourcePath: targetNorm,
                                DestPath: targetLocalDest,
                                MatchedFilterFolders: new List<string>()));
                            onScanProgress(allJobs.Count, targetNorm);
                        }
                    }
                    else
                    {
                        topEntries.Add(new PreviewTopEntry(
                            TopName: target.Name,
                            IsDirectory: false,
                            FileCount: 0,
                            SkipCount: 0,
                            TotalBytes: 0,
                            SourcePath: targetNorm,
                            DestPath: targetLocalDest,
                            MatchedFilterFolders: new List<string>()));
                    }
                    continue;
                }

                var targetJobs = new List<TransferJob>();
                var visitedDirs = new HashSet<string>(StringComparer.Ordinal);
                var matchedDirs = new List<string>();
                bool startsInsideTarget = !filterEnabled || filterSet.Contains(target.Name);

                scanClient = await ScanRecursiveAsync(
                    scanClient,
                    connSnapshot,
                    profileSnapshot,
                    lockedEnc,
                    sessionId,
                    targetNorm,
                    filterEnabled,
                    filterSet,
                    targetFolderNamesInput,
                    startsInsideTarget,
                    0,
                    visitedDirs,
                    localBaseDir,
                    targetJobs,
                    scanErrors,
                    matchedDirs,
                    log,
                    (foundInTarget, curDir) => onScanProgress(allJobs.Count + foundInTarget, curDir),
                    ct);

                if (filterEnabled && startsInsideTarget && targetJobs.Count > 0)
                {
                    matchedDirs.Insert(0, target.Name);
                }

                int addedForTarget = 0;
                int skippedForTarget = 0;
                long bytesForTarget = 0;
                foreach (var j in targetJobs)
                {
                    if (!globalSeenRemote.Add(j.RemotePath)) continue;
                    string uniqueLocal = EnsureUniqueLocalPath(j.LocalPath, usedLocalPaths, log, j.RemotePath);
                    var resolvedJob = uniqueLocal == j.LocalPath ? j : j with { LocalPath = uniqueLocal };
                    allJobs.Add(resolvedJob);
                    addedForTarget++;
                    bytesForTarget += Math.Max(0, resolvedJob.Size);
                    if (IsSameSizeLocalFile(resolvedJob, skipSameSize))
                    {
                        skippedForTarget++;
                        totalSkip++;
                    }
                }

                topEntries.Add(new PreviewTopEntry(
                    TopName: target.Name,
                    IsDirectory: true,
                    FileCount: addedForTarget,
                    SkipCount: skippedForTarget,
                    TotalBytes: bytesForTarget,
                    SourcePath: targetNorm,
                    DestPath: targetLocalDest,
                    MatchedFilterFolders: matchedDirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
            }
        }
        catch (OperationCanceledException)
        {
            return new TransferPreviewResult(false, localBaseDir, filterSummary, topEntries, allJobs, allJobs.Count, totalSkip, allJobs.Sum(j => Math.Max(0, j.Size)), WasCanceled: true, ScanErrorCount: scanErrors.Count, ScanErrors: scanErrors);
        }
        finally
        {
            if (scanClient != null)
            {
                try { await scanClient.DisposeAsync(); } catch { }
            }
        }

        long totalBytes = allJobs.Sum(j => Math.Max(0, j.Size));
        log($"プレビュー探索完了: 対象 {allJobs.Count:N0} ファイル (スキップ予定: {totalSkip:N0} / 探索エラー: {scanErrors.Count:N0})");
        return new TransferPreviewResult(
            IsUpload: false,
            DestinationRoot: localBaseDir,
            FilterSummary: filterSummary,
            TopEntries: topEntries,
            Jobs: allJobs,
            TotalFiles: allJobs.Count,
            SkipCount: totalSkip,
            TotalBytes: totalBytes,
            WasCanceled: false,
            ScanErrorCount: scanErrors.Count,
            ScanErrors: scanErrors);
    }

    public static bool IsSameSizeLocalFile(TransferJob job, bool skipSameSize)
    {
        if (!skipSameSize || job.IsUpload || job.Size < 0) return false;
        try
        {
            return File.Exists(job.LocalPath) && new FileInfo(job.LocalPath).Length == job.Size;
        }
        catch
        {
            return false;
        }
    }

    public async Task<TransferResult> DownloadFilteredAsync(
        IEnumerable<RemoteSelectionTarget> selectedTargets,
        string targetFolderNamesCsv,
        string localBaseDir,
        int maxConcurrency,
        bool skipSameSize,
        Action<string> log,
        Action<int, string> onScanProgress,
        Action<int, int, int, int, long> onProgress,
        CancellationToken ct)
    {
        var connSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        var profileSnapshot = _negotiatedProfile;
        var lockedEnc = _establishedEncryptionMode;
        string sessionId = _activeSessionId;

        var filterSet = ParseFilterFolderNames(targetFolderNamesCsv);
        bool filterEnabled = filterSet.Count > 0;
        var jobs = new List<TransferJob>();
        var scanErrors = new List<FailedTransferItem>();
        var visitedDirs = new HashSet<string>(StringComparer.Ordinal);

        log(filterEnabled
            ? $"探索開始: 対象フォルダ名 [{string.Join(" / ", filterSet)}] 配下をスキャン中..."
            : "探索開始: 選択対象の全ファイルをスキャン中...");

        AsyncFtpClient? scanClient = null;
        try
        {
            scanClient = CreateClient(connSnapshot);
            profileSnapshot = await ConnectClientAsync(scanClient, connSnapshot, profileSnapshot, ct, lockedEnc);

            foreach (var target in selectedTargets)
            {
                ct.ThrowIfCancellationRequested();

                if (!target.IsDirectory)
                {
                    if (!filterEnabled)
                    {
                        string remoteExact = ValidateExactRemotePath(target.FullName);
                        string localPath = BuildSafeLocalPath(localBaseDir, remoteExact);
                        jobs.Add(new TransferJob(remoteExact, localPath, target.Size, false, TransferJobKind.FileTransfer, localBaseDir, targetFolderNamesCsv));
                        onScanProgress(jobs.Count, remoteExact);
                    }
                    continue;
                }

                bool startsInsideTarget = !filterEnabled || filterSet.Contains(target.Name);
                scanClient = await ScanRecursiveAsync(
                    scanClient,
                    connSnapshot,
                    profileSnapshot,
                    lockedEnc,
                    sessionId,
                    ValidateExactRemotePath(target.FullName),
                    filterEnabled,
                    filterSet,
                    targetFolderNamesCsv,
                    startsInsideTarget,
                    0,
                    visitedDirs,
                    localBaseDir,
                    jobs,
                    scanErrors,
                    matchedFilterDirs: null,
                    log,
                    onScanProgress,
                    ct);
            }
        }
        catch (OperationCanceledException)
        {
            return new TransferResult(0, 0, scanErrors.Count, WasCanceled: true, AuthFailed: false, scanErrors, ScanErrorCount: scanErrors.Count);
        }
        finally
        {
            if (scanClient != null)
            {
                try { await scanClient.DisposeAsync(); } catch { }
            }
        }

        var uniqueJobs = DeduplicateAndResolveDownloadCollisions(jobs, log);

        log($"探索完了: ダウンロード対象 {uniqueJobs.Count:N0} ファイル (探索エラー: {scanErrors.Count:N0} 件)");
        var dlRes = await ExecuteJobsAsync(uniqueJobs, maxConcurrency, skipSameSize, overwritePolicy: null, log, onProgress, ct, localBaseRootDir: localBaseDir);
        if (scanErrors.Count > 0)
        {
            var mergedFailures = new List<FailedTransferItem>(scanErrors.Count + dlRes.Failures.Count);
            mergedFailures.AddRange(scanErrors);
            mergedFailures.AddRange(dlRes.Failures);
            dlRes = dlRes with
            {
                Failed = dlRes.Failed + scanErrors.Count,
                Failures = mergedFailures,
                ScanErrorCount = scanErrors.Count
            };
        }
        return dlRes;
    }

    private static async Task<AsyncFtpClient> ScanRecursiveAsync(
        AsyncFtpClient client,
        FtpConnectionInfo connInfo,
        FtpProfile? profile,
        FtpEncryptionMode? lockedEncryptionMode,
        string sessionId,
        string currentPath,
        bool filterEnabled,
        HashSet<string> filterSet,
        string filterFoldersCsv,
        bool insideTargetFolder,
        int depth,
        HashSet<string> visitedDirs,
        string localBaseDir,
        List<TransferJob> jobs,
        List<FailedTransferItem> scanErrors,
        List<string>? matchedFilterDirs,
        Action<string> log,
        Action<int, string> onScanProgress,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        string siteKey = BuildSiteKey(connInfo.Host, connInfo.Port, connInfo.User, connInfo.Encryption);
        if (depth > MaxScanDepth)
        {
            string msg = $"最大階層({MaxScanDepth})超過のため探索スキップ";
            log($"[探索エラー] {msg}: {currentPath}");
            scanErrors.Add(new FailedTransferItem(
                new TransferJob(currentPath, localBaseDir, 0, false, TransferJobKind.DirectoryScan, localBaseDir, filterFoldersCsv),
                msg, DateTime.Now, siteKey, connInfo.Host, connInfo.Port, connInfo.User, sessionId));
            return client;
        }

        string visitKey = $"{(insideTargetFolder ? "1" : "0")}:{currentPath}";
        if (!visitedDirs.Add(visitKey)) return client;

        onScanProgress(jobs.Count, currentPath);

        FtpListItem[]? items = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!client.IsConnected)
                {
                    await ConnectClientAsync(client, connInfo, profile, ct, lockedEncryptionMode);
                }
                items = await client.GetListing(currentPath, FtpListOption.Auto, ct);
                break;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var ftpEx = FindFtpCommandException(ex);
                if (ftpEx?.CompletionCode == "550")
                {
                    string msg = $"550: フォルダアクセス不可 ({ftpEx.Message})";
                    log($"[探索エラー 550] {currentPath}: {ftpEx.Message}");
                    scanErrors.Add(new FailedTransferItem(
                        new TransferJob(currentPath, localBaseDir, 0, false, TransferJobKind.DirectoryScan, localBaseDir, filterFoldersCsv),
                        msg, DateTime.Now, siteKey, connInfo.Host, connInfo.Port, connInfo.User, sessionId));
                    return client;
                }

                if (attempt == 2)
                {
                    string msg = $"フォルダ探索失敗: {ex.Message}";
                    log($"[探索エラー] {currentPath}: {ex.Message}");
                    scanErrors.Add(new FailedTransferItem(
                        new TransferJob(currentPath, localBaseDir, 0, false, TransferJobKind.DirectoryScan, localBaseDir, filterFoldersCsv),
                        msg, DateTime.Now, siteKey, connInfo.Host, connInfo.Port, connInfo.User, sessionId));
                    return client;
                }

                await Task.Delay(800 * (attempt + 1), ct);
                try { await client.DisposeAsync(); } catch { }
                client = CreateClient(connInfo);
                try { await ConnectClientAsync(client, connInfo, profile, ct, lockedEncryptionMode); } catch { }
            }
        }

        if (items == null) return client;

        foreach (var item in items)
        {
            if (item.Name is "." or "..") continue;

            if (item.Type == FtpObjectType.Directory)
            {
                string nextPath = ValidateExactRemotePath(item.FullName);
                bool directHit = filterEnabled && !insideTargetFolder && filterSet.Contains(item.Name);
                bool isMatch = insideTargetFolder || !filterEnabled || directHit;
                int beforeCount = jobs.Count;
                client = await ScanRecursiveAsync(
                    client,
                    connInfo,
                    profile,
                    lockedEncryptionMode,
                    sessionId,
                    nextPath,
                    filterEnabled,
                    filterSet,
                    filterFoldersCsv,
                    isMatch,
                    depth + 1,
                    visitedDirs,
                    localBaseDir,
                    jobs,
                    scanErrors,
                    matchedFilterDirs,
                    log,
                    onScanProgress,
                    ct);
                if (directHit && jobs.Count > beforeCount)
                {
                    matchedFilterDirs?.Add(item.Name);
                }
            }
            else if (item.Type == FtpObjectType.File)
            {
                if (!filterEnabled || insideTargetFolder)
                {
                    string remoteExact = ValidateExactRemotePath(item.FullName);
                    string localPath = BuildSafeLocalPath(localBaseDir, remoteExact);
                    jobs.Add(new TransferJob(remoteExact, localPath, item.Size, false, TransferJobKind.FileTransfer, localBaseDir, filterFoldersCsv));
                    if (jobs.Count % 50 == 0) onScanProgress(jobs.Count, currentPath);
                }
            }
        }

        return client;
    }

    public async Task<TransferResult> UploadPathsAsync(
        IEnumerable<string> localPaths,
        string remoteBaseDir,
        int maxConcurrency,
        UploadOverwritePolicy? overwritePolicy,
        Action<string> log,
        Action<int, int, int, int, long> onProgress,
        CancellationToken ct,
        UploadBackupConfig? backupConfig = null,
        Action<int, int, int, string>? onBackupProgress = null,
        Action<int, string>? onScanProgress = null)
    {
        var connInfoSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        string sessionId = _activeSessionId;
        string siteKey = BuildSiteKey(connInfoSnapshot.Host, connInfoSnapshot.Port, connInfoSnapshot.User, connInfoSnapshot.Encryption);
        var pathList = localPaths.ToList();

        var (uniqueJobs, scanErrors, scanCanceled) = await Task.Run(() =>
        {
            var jobs = new List<TransferJob>();
            var errors = new List<FailedTransferItem>();
            var seenRemote = new HashSet<string>(StringComparer.Ordinal);
            string cleanRemoteBase = ValidateExactRemotePath(remoteBaseDir).TrimEnd('/');

            try
            {
                foreach (var path in pathList)
                {
                    ct.ThrowIfCancellationRequested();

                    try
                    {
                        ValidateNoReparsePointFromRoot(path);
                    }
                    catch (Exception ex)
                    {
                        string leafName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        string remPath = string.IsNullOrWhiteSpace(leafName) ? cleanRemoteBase : $"{cleanRemoteBase}/{leafName}";
                        log($"[セキュリティ除外] {ex.Message}");
                        errors.Add(new FailedTransferItem(
                            new TransferJob(remPath, path, 0, true, Directory.Exists(path) ? TransferJobKind.DirectoryScan : TransferJobKind.FileTransfer, path),
                            ex.Message, DateTime.Now, siteKey, connInfoSnapshot.Host, connInfoSnapshot.Port, connInfoSnapshot.User, sessionId));
                        continue;
                    }

                    if (File.Exists(path))
                    {
                        string fileName = Path.GetFileName(path);
                        string remoteDest = $"{cleanRemoteBase}/{fileName}";
                        try
                        {
                            var fi = new FileInfo(path);
                            if (seenRemote.Add(remoteDest))
                            {
                                jobs.Add(new TransferJob(remoteDest, path, fi.Length, true, TransferJobKind.FileTransfer, Path.GetDirectoryName(path) ?? ""));
                                onScanProgress?.Invoke(jobs.Count, path);
                            }
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                        {
                            log($"[探索エラー] 読み取り不可のためスキップ: {path} ({ex.Message})");
                            errors.Add(new FailedTransferItem(
                                new TransferJob(remoteDest, path, 0, true, TransferJobKind.FileTransfer, Path.GetDirectoryName(path) ?? ""),
                                $"読み取り不可: {ex.Message}", DateTime.Now, siteKey, connInfoSnapshot.Host, connInfoSnapshot.Port, connInfoSnapshot.User, sessionId));
                        }
                    }
                    else if (Directory.Exists(path))
                    {
                        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        string dirName = Path.GetFileName(trimmed);
                        string remoteDirPrefix = string.IsNullOrWhiteSpace(dirName)
                            ? cleanRemoteBase
                            : $"{cleanRemoteBase}/{dirName}";

                        int dirFileCount = 0;
                        long dirBytes = 0;
                        onScanProgress?.Invoke(jobs.Count, path);
                        EnumerateLocalDirectoryExplicit(
                            path, remoteDirPrefix, siteKey, connInfoSnapshot, sessionId,
                            seenRemote, jobs, errors, log, onScanProgress, ct,
                            ref dirFileCount, ref dirBytes);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return (new List<TransferJob>(), errors, true);
            }

            return (jobs, errors, false);
        }, CancellationToken.None);

        if (scanCanceled)
        {
            return new TransferResult(0, 0, scanErrors.Count, WasCanceled: true, AuthFailed: false, scanErrors, ScanErrorCount: scanErrors.Count);
        }

        UploadBackupSummary? backupSummary = null;
        if (backupConfig != null && uniqueJobs.Count > 0)
        {
            backupSummary = await BackupExistingRemoteFilesBeforeUploadAsync(
                uniqueJobs, maxConcurrency, backupConfig, remoteBaseDir, log, onBackupProgress, ct);
            if (backupSummary.WasCanceled)
            {
                return new TransferResult(0, 0, scanErrors.Count, WasCanceled: true, AuthFailed: false, scanErrors, backupSummary, ScanErrorCount: scanErrors.Count);
            }
            if (backupSummary.AbortedUpload)
            {
                return new TransferResult(0, 0, scanErrors.Count, WasCanceled: false, AuthFailed: backupSummary.AuthFailed, scanErrors, backupSummary, ScanErrorCount: scanErrors.Count);
            }
        }

        log($"アップロード開始: {uniqueJobs.Count:N0} ファイル -> {remoteBaseDir}");
        var uploadRes = await ExecuteJobsAsync(uniqueJobs, maxConcurrency, skipSameSize: false, overwritePolicy, log, onProgress, ct, backupSummary: backupSummary, remoteBaseForManifest: remoteBaseDir);
        if (scanErrors.Count > 0)
        {
            var mergedFailures = new List<FailedTransferItem>(scanErrors.Count + uploadRes.Failures.Count);
            mergedFailures.AddRange(scanErrors);
            mergedFailures.AddRange(uploadRes.Failures);
            uploadRes = uploadRes with
            {
                Failed = uploadRes.Failed + scanErrors.Count,
                Failures = mergedFailures,
                ScanErrorCount = scanErrors.Count
            };
        }

        WriteTransferResultMetadata(backupSummary, uploadRes, connInfoSnapshot);
        return uploadRes with { BackupSummary = backupSummary };
    }

    public async Task<TransferResult> ExecutePreparedJobsAsync(
        IEnumerable<TransferJob> preparedJobs,
        int maxConcurrency,
        bool skipSameSize,
        UploadOverwritePolicy? overwritePolicy,
        Action<string> log,
        Action<int, int, int, int, long> onProgress,
        CancellationToken ct,
        UploadBackupConfig? backupConfig = null,
        Action<int, int, int, string>? onBackupProgress = null,
        string? localBaseRootDir = null,
        string? remoteBaseForManifest = null,
        IReadOnlyList<FailedTransferItem>? priorScanErrors = null)
    {
        var connInfoSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        var list = preparedJobs.ToList();
        var scanErrList = priorScanErrors != null ? new List<FailedTransferItem>(priorScanErrors) : new List<FailedTransferItem>();

        UploadBackupSummary? backupSummary = null;
        if (backupConfig != null)
        {
            var uploadJobs = list.Where(j => j.IsUpload).ToList();
            if (uploadJobs.Count > 0)
            {
                backupSummary = await BackupExistingRemoteFilesBeforeUploadAsync(
                    uploadJobs, maxConcurrency, backupConfig, remoteBaseForManifest ?? "/", log, onBackupProgress, ct);
                if (backupSummary.WasCanceled)
                {
                    return new TransferResult(0, 0, scanErrList.Count, WasCanceled: true, AuthFailed: false, scanErrList, backupSummary, ScanErrorCount: scanErrList.Count);
                }
                if (backupSummary.AbortedUpload)
                {
                    return new TransferResult(0, 0, scanErrList.Count, WasCanceled: false, AuthFailed: backupSummary.AuthFailed, scanErrList, backupSummary, ScanErrorCount: scanErrList.Count);
                }
            }
        }

        log($"プレビュー済みジョブの転送を開始: {list.Count:N0} ファイル");
        var res = await ExecuteJobsAsync(list, maxConcurrency, skipSameSize, overwritePolicy, log, onProgress, ct, localBaseRootDir, backupSummary, remoteBaseForManifest);
        if (scanErrList.Count > 0)
        {
            var merged = new List<FailedTransferItem>(scanErrList.Count + res.Failures.Count);
            merged.AddRange(scanErrList);
            merged.AddRange(res.Failures);
            res = res with
            {
                Failed = res.Failed + scanErrList.Count,
                Failures = merged,
                ScanErrorCount = scanErrList.Count
            };
        }

        WriteTransferResultMetadata(backupSummary, res, connInfoSnapshot);
        return res with { BackupSummary = backupSummary };
    }

    /// <summary>
    /// P1-01 / P2-09 / P2-14: エンジン内部でもサイト識別キー（大文字小文字区別ユーザー名＋暗号化方式）を厳密検証し、
    /// DirectoryScan 種別の失敗ジョブはフォルダ探索から正しくやり直す。
    /// </summary>
    public async Task<TransferResult> RetryFailedItemsAsync(
        IReadOnlyList<FailedTransferItem> itemsToRetry,
        int maxConcurrency,
        bool skipSameSize,
        UploadOverwritePolicy? overwritePolicy,
        Action<string> log,
        Action<int, int, int, int, long> onProgress,
        CancellationToken ct,
        UploadBackupConfig? backupConfig = null,
        Action<int, int, int, string>? onBackupProgress = null,
        Action<int, string>? onScanProgress = null,
        string? localBaseRootDir = null,
        string? remoteBaseForManifest = null)
    {
        var connInfoSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        string activeSiteKey = ActiveSiteKey;

        // P1-01: 空 SiteKey および接続先不一致ジョブをエンジン層で確実に拒否
        foreach (var item in itemsToRetry)
        {
            if (string.IsNullOrWhiteSpace(item.SiteKey) ||
                !string.Equals(item.SiteKey, activeSiteKey, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"接続先サイトが一致しない失敗ジョブの再試行をブロックしました (元: {item.SiteKey} / 現在: {activeSiteKey})。");
            }
        }

        var expandedJobs = new List<TransferJob>();
        var scanErrors = new List<FailedTransferItem>();

        var fileItems = itemsToRetry.Where(i => i.Job.Kind == TransferJobKind.FileTransfer).ToList();
        var dirScanItems = itemsToRetry.Where(i => i.Job.Kind == TransferJobKind.DirectoryScan).ToList();

        foreach (var fi in fileItems) expandedJobs.Add(fi.Job);

        // P2-09: DirectoryScan 失敗ジョブはフォルダ探索から再実行してファイルジョブへ展開する
        if (dirScanItems.Count > 0)
        {
            var seenUploadRemote = new HashSet<string>(expandedJobs.Where(j => j.IsUpload).Select(j => j.RemotePath), StringComparer.Ordinal);
            var visitedRemoteDirs = new HashSet<string>(StringComparer.Ordinal);
            AsyncFtpClient? scanClient = null;
            try
            {
                foreach (var di in dirScanItems)
                {
                    ct.ThrowIfCancellationRequested();
                    if (di.Job.IsUpload)
                    {
                        if (!Directory.Exists(di.Job.LocalPath))
                        {
                            scanErrors.Add(di with { ErrorMessage = $"再探索対象のローカルフォルダが見つかりません: {di.Job.LocalPath}", FailedAt = DateTime.Now });
                            continue;
                        }
                        int cnt = 0;
                        long bytes = 0;
                        EnumerateLocalDirectoryExplicit(
                            di.Job.LocalPath,
                            ValidateExactRemotePath(di.Job.RemotePath).TrimEnd('/'),
                            activeSiteKey,
                            connInfoSnapshot,
                            _activeSessionId,
                            seenUploadRemote,
                            expandedJobs,
                            scanErrors,
                            log,
                            onScanProgress,
                            ct,
                            ref cnt,
                            ref bytes);
                    }
                    else
                    {
                        scanClient ??= CreateClient(connInfoSnapshot);
                        if (!scanClient.IsConnected)
                        {
                            await ConnectClientAsync(scanClient, connInfoSnapshot, _negotiatedProfile, ct, _establishedEncryptionMode);
                        }
                        string effectiveLocalBase = !string.IsNullOrWhiteSpace(di.Job.LocalBaseDir)
                            ? di.Job.LocalBaseDir
                            : (localBaseRootDir ?? di.Job.LocalPath);
                        var filterSet = ParseFilterFolderNames(di.Job.FilterFoldersCsv);
                        bool filterEnabled = filterSet.Count > 0;
                        scanClient = await ScanRecursiveAsync(
                            scanClient,
                            connInfoSnapshot,
                            _negotiatedProfile,
                            _establishedEncryptionMode,
                            _activeSessionId,
                            ValidateExactRemotePath(di.Job.RemotePath),
                            filterEnabled,
                            filterSet,
                            di.Job.FilterFoldersCsv,
                            insideTargetFolder: !filterEnabled,
                            depth: 0,
                            visitedRemoteDirs,
                            effectiveLocalBase,
                            expandedJobs,
                            scanErrors,
                            matchedFilterDirs: null,
                            log,
                            onScanProgress ?? ((_, _) => { }),
                            ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return new TransferResult(0, 0, scanErrors.Count, WasCanceled: true, AuthFailed: false, scanErrors, ScanErrorCount: scanErrors.Count);
            }
            finally
            {
                if (scanClient != null) try { await scanClient.DisposeAsync(); } catch { }
            }
        }

        // ダウンロードジョブの衝突解決（アップロードジョブはそのまま保持）
        var dlJobs = DeduplicateAndResolveDownloadCollisions(expandedJobs.Where(j => !j.IsUpload).ToList(), log);
        var upJobs = expandedJobs.Where(j => j.IsUpload).ToList();
        var finalJobs = new List<TransferJob>(upJobs.Count + dlJobs.Count);
        finalJobs.AddRange(upJobs);
        finalJobs.AddRange(dlJobs);

        UploadBackupSummary? backupSummary = null;
        if (backupConfig != null && upJobs.Count > 0)
        {
            backupSummary = await BackupExistingRemoteFilesBeforeUploadAsync(
                upJobs, maxConcurrency, backupConfig, remoteBaseForManifest ?? "/", log, onBackupProgress, ct);
            if (backupSummary.WasCanceled)
            {
                return new TransferResult(0, 0, scanErrors.Count, WasCanceled: true, AuthFailed: false, scanErrors, backupSummary, ScanErrorCount: scanErrors.Count);
            }
            if (backupSummary.AbortedUpload)
            {
                return new TransferResult(0, 0, scanErrors.Count, WasCanceled: false, AuthFailed: backupSummary.AuthFailed, scanErrors, backupSummary, ScanErrorCount: scanErrors.Count);
            }
        }

        log($"失敗／未完了ジョブの再試行を開始: {finalJobs.Count:N0} ファイル (再探索エラー: {scanErrors.Count:N0} 件)");
        var res = await ExecuteJobsAsync(finalJobs, maxConcurrency, skipSameSize, overwritePolicy, log, onProgress, ct, localBaseRootDir, backupSummary, remoteBaseForManifest);
        if (scanErrors.Count > 0)
        {
            var merged = new List<FailedTransferItem>(scanErrors.Count + res.Failures.Count);
            merged.AddRange(scanErrors);
            merged.AddRange(res.Failures);
            res = res with
            {
                Failed = res.Failed + scanErrors.Count,
                Failures = merged,
                ScanErrorCount = scanErrors.Count
            };
        }

        WriteTransferResultMetadata(backupSummary, res, connInfoSnapshot);
        return res with { BackupSummary = backupSummary };
    }

    /// <summary>
    /// P1-03: 厳密な3状態リモート存在確認。
    /// ・FileExists == true なら Exists
    /// ・FileExists == false でも 550 や SIZE 非対応で誤判定せず、最も近い既存の親ディレクトリ一覧を取得して
    ///   対象名（または中間フォルダ名）が存在しないことを確定できた場合のみ NotFound を返す。
    /// ・一覧取得不能／権限不足／通信異常など確定できない場合はすべて Unknown（安全側停止）とする。
    /// </summary>
    private static async Task<RemoteFileExistence> CheckRemoteFileExistsThreeStateAsync(
        AsyncFtpClient client,
        string remotePath,
        CancellationToken ct)
    {
        try
        {
            if (await client.FileExists(remotePath, ct))
            {
                return RemoteFileExistence.Exists;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return RemoteFileExistence.Unknown;
        }

        try
        {
            long sz = await client.GetFileSize(remotePath, -1, ct);
            if (sz >= 0) return RemoteFileExistence.Exists;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // SIZE 非対応や 550 でも即座に NotFound にせず、下の親ディレクトリ一覧確認へ進む
        }

        // 親ディレクトリ一覧で不存在を確定検証する（新規ネストフォルダの場合は最も近い既存祖先を辿る）
        string currentTarget = remotePath;
        for (int depth = 0; depth < 32; depth++)
        {
            int lastSlash = currentTarget.LastIndexOf('/');
            string parentDir = lastSlash > 0 ? currentTarget[..lastSlash] : "/";
            string childName = lastSlash >= 0 ? currentTarget[(lastSlash + 1)..] : currentTarget;
            if (string.IsNullOrEmpty(childName)) return RemoteFileExistence.Unknown;

            try
            {
                var listing = await client.GetListing(parentDir, FtpListOption.Auto, ct);
                bool foundInParent = listing.Any(x =>
                    x.Name is not ("." or "..") &&
                    string.Equals(x.Name, childName, StringComparison.Ordinal));
                if (foundInParent)
                {
                    return depth == 0 ? RemoteFileExistence.Exists : RemoteFileExistence.Unknown;
                }
                // 親ディレクトリが正常に一覧取得でき、対象が存在しないことが確定
                return RemoteFileExistence.NotFound;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var ftpEx = FindFtpCommandException(ex);
                // 親自体が存在しない可能性がある場合のみさらに上の祖先へ遡って確認する（ルート "/" まで達したら Unknown）
                if (parentDir == "/" || ftpEx?.CompletionCode != "550")
                {
                    return RemoteFileExistence.Unknown;
                }
                currentTarget = parentDir;
            }
        }

        return RemoteFileExistence.Unknown;
    }

    private static string ComputeFileSha256Strict(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// P1-04 / P2-08: manifest.json を排他ロック下で確実に保存する（失敗時は例外を握りつぶさず伝播）。
    /// </summary>
    private static void WriteBackupManifestStrict(
        string snapshotDir,
        FtpConnectionInfo connInfo,
        string siteLabel,
        string remoteBaseDir,
        ConcurrentDictionary<string, BackupFileSnapshot> snapshots,
        object syncRoot)
    {
        if (string.IsNullOrWhiteSpace(snapshotDir))
        {
            throw new InvalidOperationException("バックアップスナップショットディレクトリが未確定です。");
        }

        lock (syncRoot)
        {
            var backedEntries = snapshots.Values
                .Where(s => s.RemoteExisted && !string.IsNullOrWhiteSpace(s.BackupLocalPath))
                .OrderBy(s => s.RemotePath, StringComparer.Ordinal)
                .ToList();
            if (backedEntries.Count == 0) return;

            Directory.CreateDirectory(snapshotDir);
            ValidateNoReparsePointFromRoot(snapshotDir);

            string manifestPath = Path.Combine(snapshotDir, "manifest.json");
            var payload = new
            {
                schemaVersion = 2,
                createdAtUtc = DateTime.UtcNow.ToString("O"),
                host = connInfo.Host,
                port = connInfo.Port,
                user = connInfo.User,
                encryption = connInfo.Encryption.ToString(),
                siteLabel,
                remoteBaseDir,
                filesSubdirectory = "files",
                entryCount = backedEntries.Count,
                entries = backedEntries.Select(e => new
                {
                    remotePath = e.RemotePath,
                    relativeBackupPath = e.RelativeBackupPath,
                    originalSize = e.RemoteSize,
                    remoteModifiedUtc = e.RemoteModifiedUtc > DateTime.MinValue ? e.RemoteModifiedUtc.ToString("O") : "",
                    sha256 = e.Sha256,
                    renamedForWindows = e.RenamedForWindows,
                    wasRebackedUpBeforeUpload = e.WasRebackedUpBeforeUpload
                }).ToList()
            };

            string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            string tmpPath = $"{manifestPath}.{Guid.NewGuid():N}.ftpdxtmp";
            try
            {
                File.WriteAllText(tmpPath, json, new UTF8Encoding(false));
                File.Move(tmpPath, manifestPath, overwrite: true);
            }
            catch
            {
                TryDeleteFile(tmpPath);
                throw;
            }
        }
    }

    private static void WriteTransferResultMetadata(
        UploadBackupSummary? backupSummary,
        TransferResult result,
        FtpConnectionInfo connInfo)
    {
        try
        {
            if (backupSummary == null || string.IsNullOrWhiteSpace(backupSummary.SnapshotDirectory)) return;
            if (!Directory.Exists(backupSummary.SnapshotDirectory)) return;

            object syncRoot = backupSummary.ManifestSyncRoot ?? new object();
            lock (syncRoot)
            {
                string resultPath = Path.Combine(backupSummary.SnapshotDirectory, "transfer_result.json");
                var payload = new
                {
                    recordedAtUtc = DateTime.UtcNow.ToString("O"),
                    host = connInfo.Host,
                    port = connInfo.Port,
                    user = connInfo.User,
                    encryption = connInfo.Encryption.ToString(),
                    completed = result.Completed,
                    skipped = result.Skipped,
                    failed = result.Failed,
                    canceled = result.CanceledCount,
                    scanErrors = result.ScanErrorCount,
                    wasCanceled = result.WasCanceled,
                    authFailed = result.AuthFailed
                };
                string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
                string tmpPath = $"{resultPath}.{Guid.NewGuid():N}.ftpdxtmp";
                File.WriteAllText(tmpPath, json, new UTF8Encoding(false));
                File.Move(tmpPath, resultPath, overwrite: true);
            }
        }
        catch { }
    }

    /// <summary>
    /// P1-04 / P2-08: 実ファイルは {snapshotDir}\files\ 配下へ分離保存し、manifest.json / transfer_result.json との衝突を根絶。
    /// サイズ整合・SHA-256計算・マニフェスト保存のいずれも必須検証とし、失敗時はアップロードを安全中断する。
    /// </summary>
    private async Task<UploadBackupSummary> BackupExistingRemoteFilesBeforeUploadAsync(
        List<TransferJob> uploadJobs,
        int maxConcurrency,
        UploadBackupConfig config,
        string remoteBaseDir,
        Action<string> log,
        Action<int, int, int, string>? onBackupProgress,
        CancellationToken ct)
    {
        var connInfoSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        var profileSnapshot = _negotiatedProfile;
        var lockedEnc = _establishedEncryptionMode;
        int total = uploadJobs.Count;

        if (string.IsNullOrWhiteSpace(config.RootDirectory))
        {
            const string reason = "バックアップ先フォルダが指定されていません。";
            log($"[バックアップ失敗・安全中断] {reason}");
            return new UploadBackupSummary(true, "", 0, 0, 0, 0, 0, false, false, true, reason);
        }

        string trimmedRoot = config.RootDirectory.Trim();
        if (trimmedRoot.Contains('"') || trimmedRoot.Any(char.IsControl))
        {
            const string reason = "バックアップ先パスに使用できない文字（引用符や制御文字）が含まれています。";
            log($"[バックアップ失敗・安全中断] {reason}");
            return new UploadBackupSummary(true, "", 0, 0, 0, 0, 0, false, false, true, reason);
        }

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(trimmedRoot);
            if (File.Exists(fullRoot))
            {
                throw new IOException($"バックアップ先に同名のファイルが存在します: {fullRoot}");
            }
            ValidateNoReparsePointFromRoot(fullRoot);
            Directory.CreateDirectory(fullRoot);

            string? driveRoot = Path.GetPathRoot(fullRoot);
            if (!string.IsNullOrWhiteSpace(driveRoot) &&
                driveRoot.Length >= 2 &&
                char.IsLetter(driveRoot[0]) &&
                driveRoot[1] == ':')
            {
                var di = new DriveInfo(driveRoot);
                if (di.IsReady && di.AvailableFreeSpace < 20L * 1024 * 1024)
                {
                    throw new IOException($"バックアップ先ドライブの空き容量が不足しています (空き: {di.AvailableFreeSpace / (1024 * 1024)} MB)");
                }
            }
        }
        catch (Exception ex)
        {
            log($"[バックアップ失敗・安全中断] {ex.Message}");
            return new UploadBackupSummary(true, "", 0, 0, 0, 0, 0, false, false, true, ex.Message);
        }

        string rawSite = string.IsNullOrWhiteSpace(config.SiteLabel) ? connInfoSnapshot.Host : config.SiteLabel.Trim();
        string safeSite = SanitizeWindowsSegment(rawSite, Path.GetInvalidFileNameChars());
        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string snapshotDir = Path.GetFullPath(Path.Combine(fullRoot, safeSite, timestamp));
        if (Directory.Exists(snapshotDir))
        {
            string baseStamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            snapshotDir = Path.GetFullPath(Path.Combine(fullRoot, safeSite, baseStamp));
            int seq = 2;
            while (Directory.Exists(snapshotDir))
            {
                snapshotDir = Path.GetFullPath(Path.Combine(fullRoot, safeSite, $"{baseStamp}_{seq++}"));
            }
        }
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        if (!snapshotDir.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            const string reason = "安全でないバックアップ先パスが検出されました。";
            log($"[バックアップ失敗・安全中断] {reason}");
            return new UploadBackupSummary(true, "", 0, 0, 0, 0, 0, false, false, true, reason);
        }

        // P1-04: 実バックアップファイルは専用の files/ サブフォルダへ完全分離（manifest.json / transfer_result.json と衝突不可）
        string filesDir = Path.Combine(snapshotDir, "files");
        var manifestSyncRoot = new object();
        var usedBackupPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var preparedBackupTargets = new List<(string RemotePath, string DestPath, bool RenamedForWindows)>(uploadJobs.Count);
        var seenRemote = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var job in uploadJobs)
            {
                if (!seenRemote.Add(job.RemotePath)) continue;
                string safeDest = BuildSafeLocalPath(filesDir, job.RemotePath);
                string uniqueDest = EnsureUniqueLocalPath(safeDest, usedBackupPaths, log, job.RemotePath);
                bool renamed = !string.Equals(safeDest, uniqueDest, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(Path.GetFileName(uniqueDest), job.RemotePath.Split('/').LastOrDefault() ?? "", StringComparison.Ordinal);
                preparedBackupTargets.Add((job.RemotePath, uniqueDest, renamed));
            }
        }
        catch (Exception ex)
        {
            log($"[バックアップ失敗・安全中断] {ex.Message}");
            return new UploadBackupSummary(true, "", 0, 0, 0, 0, 0, false, false, true, ex.Message);
        }

        total = preparedBackupTargets.Count;
        log($"[バックアップ開始] 上書き対象 {total:N0} 件を確認・退避中 -> {snapshotDir}");
        onBackupProgress?.Invoke(0, 0, total, "");

        var channel = Channel.CreateUnbounded<(string RemotePath, string DestPath, bool RenamedForWindows)>(new UnboundedChannelOptions { SingleWriter = true });
        foreach (var target in preparedBackupTargets) channel.Writer.TryWrite(target);
        channel.Writer.Complete();

        var snapshots = new ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        int checkedCount = 0;
        int backedUpCount = 0;
        int newFileCount = 0;
        int failedCount = 0;
        long totalBytes = 0;
        int activeWorkers = 0;
        int authFailedFlag = 0;
        string? firstFailureReason = null;

        int workerCount = Math.Min(Math.Clamp(maxConcurrency, 1, 16), total);
        using var backupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var workers = Enumerable.Range(0, workerCount).Select(workerIdx => Task.Run(async () =>
        {
            AsyncFtpClient? workerClient = null;
            try
            {
                if (workerIdx > 0) await Task.Delay(workerIdx * 80, backupCts.Token);

                workerClient = await ConnectWorkerWithRetryAsync(connInfoSnapshot, profileSnapshot, lockedEnc, workerIdx, log, backupCts.Token);
                if (workerClient == null)
                {
                    log($"[警告] バックアップ用ワーカー#{workerIdx + 1} の初期接続に失敗しました");
                    return;
                }

                Interlocked.Increment(ref activeWorkers);

                await foreach (var target in channel.Reader.ReadAllAsync(backupCts.Token))
                {
                    await WaitIfGloballyThrottledAsync(backupCts.Token);

                    bool didBackup = false;
                    long backedBytes = 0;
                    BackupFileSnapshot? snap = null;

                    var (success, lastErr, isAuthFatal) = await ExecuteWithRetryAsync(
                        async token =>
                        {
                            didBackup = false;
                            backedBytes = 0;
                            snap = null;
                            if (!workerClient.IsConnected)
                            {
                                await ConnectClientAsync(workerClient, connInfoSnapshot, profileSnapshot, token, lockedEnc);
                            }

                            var existence = await CheckRemoteFileExistsThreeStateAsync(workerClient, target.RemotePath, token);
                            if (existence == RemoteFileExistence.Unknown)
                            {
                                throw new IOException($"サーバー上のファイル存在確認が確定できませんでした（安全のため保護停止）: {target.RemotePath}");
                            }
                            if (existence == RemoteFileExistence.NotFound)
                            {
                                snap = new BackupFileSnapshot(
                                    RemotePath: target.RemotePath,
                                    RemoteExisted: false,
                                    RemoteSize: -1,
                                    RemoteModifiedUtc: DateTime.MinValue,
                                    BackupLocalPath: "",
                                    RelativeBackupPath: "",
                                    Sha256: "",
                                    RenamedForWindows: false);
                                return;
                            }

                            long remoteSize = -1;
                            DateTime remoteModUtc = DateTime.MinValue;
                            try { remoteSize = await workerClient.GetFileSize(target.RemotePath, -1, token); } catch { }
                            try { remoteModUtc = (await workerClient.GetModifiedTime(target.RemotePath, token)).ToUniversalTime(); } catch { }

                            string destPath = target.DestPath;
                            ValidateNoReparsePointInPathHierarchy(fullRoot, destPath);

                            if (Directory.Exists(destPath))
                            {
                                throw new IOException($"バックアップ先に同名のフォルダが存在します: {destPath}");
                            }

                            string? parentDir = Path.GetDirectoryName(destPath);
                            if (!string.IsNullOrEmpty(parentDir))
                            {
                                if (File.Exists(parentDir))
                                {
                                    throw new IOException($"バックアップ先フォルダと同名のファイルが存在します: {parentDir}");
                                }
                                Directory.CreateDirectory(parentDir);
                                ValidateNoReparsePointInPathHierarchy(fullRoot, parentDir);
                            }

                            string tmpPath = $"{destPath}.{Guid.NewGuid():N}.ftpdxtmp";
                            try
                            {
                                var status = await workerClient.DownloadFile(
                                    tmpPath,
                                    target.RemotePath,
                                    FtpLocalExists.Overwrite,
                                    FtpVerify.None,
                                    null,
                                    token);

                                if (status != FtpStatus.Success)
                                {
                                    throw new IOException($"バックアップ退避ダウンロードに失敗しました ({status}): {target.RemotePath}");
                                }

                                // P2-08: バックアップ実ファイルのサイズ整合性と SHA-256 計算を必須検証
                                long downloadedSize = new FileInfo(tmpPath).Length;
                                if (remoteSize >= 0 && downloadedSize != remoteSize)
                                {
                                    throw new IOException($"バックアップサイズ不一致を検知しました (サーバー: {remoteSize} / 取得: {downloadedSize}): {target.RemotePath}");
                                }

                                ValidateNoReparsePointInPathHierarchy(fullRoot, destPath);
                                File.Move(tmpPath, destPath, overwrite: true);
                                backedBytes = new FileInfo(destPath).Length;
                                string sha = ComputeFileSha256Strict(destPath);
                                string relPath = Path.GetRelativePath(snapshotDir, destPath).Replace('\\', '/');
                                snap = new BackupFileSnapshot(
                                    RemotePath: target.RemotePath,
                                    RemoteExisted: true,
                                    RemoteSize: remoteSize >= 0 ? remoteSize : backedBytes,
                                    RemoteModifiedUtc: remoteModUtc,
                                    BackupLocalPath: destPath,
                                    RelativeBackupPath: relPath,
                                    Sha256: sha,
                                    RenamedForWindows: target.RenamedForWindows);
                                didBackup = true;
                            }
                            catch
                            {
                                TryDeleteFile(tmpPath);
                                throw;
                            }
                        },
                        async token =>
                        {
                            try { await workerClient.DisposeAsync(); } catch { }
                            workerClient = CreateClient(connInfoSnapshot);
                            await ConnectClientAsync(workerClient, connInfoSnapshot, profileSnapshot, token, lockedEnc);
                        },
                        $"[Backup] {target.RemotePath}",
                        log,
                        backupCts.Token);

                    if (success)
                    {
                        if (snap != null) snapshots[target.RemotePath] = snap;
                        Interlocked.Increment(ref checkedCount);
                        if (didBackup)
                        {
                            Interlocked.Increment(ref backedUpCount);
                            Interlocked.Add(ref totalBytes, backedBytes);
                        }
                        else
                        {
                            Interlocked.Increment(ref newFileCount);
                        }
                        onBackupProgress?.Invoke(
                            Volatile.Read(ref checkedCount),
                            Volatile.Read(ref backedUpCount),
                            total,
                            target.RemotePath);
                    }
                    else
                    {
                        Interlocked.Increment(ref failedCount);
                        Interlocked.CompareExchange(ref firstFailureReason, $"{target.RemotePath}: {lastErr ?? "不明なエラー"}", null);
                        if (isAuthFatal)
                        {
                            Interlocked.Exchange(ref authFailedFlag, 1);
                        }
                        if (config.AbortOnBackupFailure || isAuthFatal)
                        {
                            backupCts.Cancel();
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (workerClient != null)
                {
                    try { await workerClient.DisposeAsync(); } catch { }
                }
            }
        }, CancellationToken.None)).ToArray();

        await Task.WhenAll(workers);

        bool wasCanceled = ct.IsCancellationRequested;
        bool authFailed = Volatile.Read(ref authFailedFlag) != 0;
        int finalChecked = Volatile.Read(ref checkedCount);
        int finalBacked = Volatile.Read(ref backedUpCount);
        int finalNew = Volatile.Read(ref newFileCount);
        int finalFailed = Volatile.Read(ref failedCount);
        long finalBytes = Interlocked.Read(ref totalBytes);

        // P2-08: マニフェスト保存失敗時は例外を握りつぶさず、安全中断とする
        string manifestPath = "";
        if (finalBacked > 0)
        {
            try
            {
                WriteBackupManifestStrict(snapshotDir, connInfoSnapshot, rawSite, remoteBaseDir, snapshots, manifestSyncRoot);
                manifestPath = Path.Combine(snapshotDir, "manifest.json");
            }
            catch (Exception ex)
            {
                string reason = $"バックアップ復元マニフェスト(manifest.json)の保存に失敗しました: {ex.Message}";
                log($"[バックアップ失敗・安全中断] {reason}");
                return new UploadBackupSummary(
                    true, snapshotDir, finalChecked, finalBacked, finalNew, Math.Max(1, finalFailed), finalBytes,
                    WasCanceled: false, AuthFailed: false, AbortedUpload: true, AbortReason: reason,
                    Snapshots: snapshots, ManifestPath: "", FilesDirectory: filesDir,
                    ManifestSyncRoot: manifestSyncRoot, UsedBackupLocalPaths: usedBackupPaths);
            }
        }

        if (wasCanceled)
        {
            log($"[バックアップ中断] ユーザーによりキャンセルされました (退避済み: {finalBacked:N0} 件)");
            return new UploadBackupSummary(
                true, finalBacked > 0 ? snapshotDir : "", finalChecked, finalBacked, finalNew, finalFailed, finalBytes,
                WasCanceled: true, AuthFailed: false, AbortedUpload: true, AbortReason: "キャンセルされました",
                Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir,
                ManifestSyncRoot: manifestSyncRoot, UsedBackupLocalPaths: usedBackupPaths);
        }

        if (authFailed)
        {
            const string reason = "530: 認証エラーのためバックアップおよびアップロードを中止しました";
            log($"[バックアップ失敗・安全中断] {reason}");
            return new UploadBackupSummary(
                true, finalBacked > 0 ? snapshotDir : "", finalChecked, finalBacked, finalNew, Math.Max(1, finalFailed), finalBytes,
                WasCanceled: false, AuthFailed: true, AbortedUpload: true, AbortReason: reason,
                Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir,
                ManifestSyncRoot: manifestSyncRoot, UsedBackupLocalPaths: usedBackupPaths);
        }

        if (Volatile.Read(ref activeWorkers) == 0)
        {
            const string reason = "バックアップ用のサーバー接続を確立できなかったためアップロードを中止しました";
            log($"[バックアップ失敗・安全中断] {reason}");
            return new UploadBackupSummary(
                true, "", finalChecked, finalBacked, finalNew, total, finalBytes,
                WasCanceled: false, AuthFailed: false, AbortedUpload: true, AbortReason: reason,
                Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir,
                ManifestSyncRoot: manifestSyncRoot, UsedBackupLocalPaths: usedBackupPaths);
        }

        if ((finalFailed > 0 || finalChecked < total) && config.AbortOnBackupFailure)
        {
            string reason = firstFailureReason ?? $"全対象ファイルの事前確認が完了しませんでした ({finalChecked:N0}/{total:N0})";
            log($"[バックアップ失敗・安全中断] 上書き保護のためアップロードを中止しました ({reason})");
            return new UploadBackupSummary(
                true, finalBacked > 0 ? snapshotDir : "", finalChecked, finalBacked, finalNew, Math.Max(finalFailed, total - finalChecked), finalBytes,
                WasCanceled: false, AuthFailed: false, AbortedUpload: true, AbortReason: reason,
                Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir,
                ManifestSyncRoot: manifestSyncRoot, UsedBackupLocalPaths: usedBackupPaths);
        }

        if (finalBacked == 0)
        {
            log($"[バックアップ完了] サーバー上に既存ファイルはありませんでした (新規 {finalNew:N0} 件のため退避フォルダ作成なし)");
            return new UploadBackupSummary(
                true, snapshotDir, finalChecked, 0, finalNew, 0, 0,
                WasCanceled: false, AuthFailed: false, AbortedUpload: false, AbortReason: null,
                Snapshots: snapshots, ManifestPath: "", FilesDirectory: filesDir,
                ManifestSyncRoot: manifestSyncRoot, UsedBackupLocalPaths: usedBackupPaths);
        }

        log($"[バックアップ完了] {finalBacked:N0} ファイル ({finalBytes:N0} bytes) を退避しました -> {filesDir} (manifest.json 保存確認済み)");
        return new UploadBackupSummary(
            true, snapshotDir, finalChecked, finalBacked, finalNew, 0, finalBytes,
            WasCanceled: false, AuthFailed: false, AbortedUpload: false, AbortReason: null,
            Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir,
            ManifestSyncRoot: manifestSyncRoot, UsedBackupLocalPaths: usedBackupPaths);
    }

    private static async Task<long> VerifyUploadedTempFileSizeAsync(
        AsyncFtpClient client,
        string remoteDir,
        string tempRemote,
        CancellationToken ct)
    {
        try
        {
            long sz = await client.GetFileSize(tempRemote, -1, ct);
            if (sz >= 0) return sz;
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        // SIZE 非対応サーバーはディレクトリ一覧から一時ファイルのサイズを取得して整合性を検証する
        try
        {
            string tempName = tempRemote[(tempRemote.LastIndexOf('/') + 1)..];
            var listing = await client.GetListing(remoteDir, FtpListOption.Auto, ct);
            var entry = listing.FirstOrDefault(x => string.Equals(x.Name, tempName, StringComparison.Ordinal));
            if (entry != null) return entry.Size;
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        return -2; // 一時ファイル自体の確認不能
    }

    /// <summary>
    /// P1-02 / P2-07 / P2-08 / P2-16:
    /// 状態管理＋永続復旧ジャーナル＋再接続ロールバック付きアトミック安全アップロード。
    /// ・一時ファイル名を確定時点でクリーンアップ対象に登録（途中切断でも回収）
    /// ・一時ファイル送信＆サイズ確認の直後に beforeCommitSwapAsync（上書き直前の変更検知＆再退避）を実行
    /// ・切替失敗時は通信断でも別接続を再確立してロールバックを実行し、失敗時は復旧ジャーナルへ保持
    /// </summary>
    private static async Task UploadFileAtomicSafeAsync(
        AsyncFtpClient client,
        FtpConnectionInfo connInfo,
        FtpProfile? cachedProfile,
        FtpEncryptionMode? lockedEnc,
        string localPath,
        string remotePath,
        long expectedLocalSize,
        IProgress<FtpProgress>? progress,
        Func<AsyncFtpClient, CancellationToken, Task>? beforeCommitSwapAsync,
        Action<string> log,
        CancellationToken ct)
    {
        int lastSlash = remotePath.LastIndexOf('/');
        string remoteDir = lastSlash > 0 ? remotePath[..lastSlash] : "/";
        string fileName = lastSlash >= 0 ? remotePath[(lastSlash + 1)..] : remotePath;
        string dirPrefix = remoteDir == "/" ? "" : remoteDir;
        string suffix = Guid.NewGuid().ToString("N")[..10];
        string tempRemote = $"{dirPrefix}/.{fileName}.{suffix}.ftpdxtmp";
        string oldRemote = $"{dirPrefix}/.{fileName}.{suffix}.ftpdxold";

        string siteKey = BuildSiteKey(connInfo.Host, connInfo.Port, connInfo.User, connInfo.Encryption);
        var journal = new UploadJournalEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            SiteKey = siteKey,
            Host = connInfo.Host,
            Port = connInfo.Port,
            User = connInfo.User,
            RemotePath = remotePath,
            TempRemotePath = tempRemote,
            OldRemotePath = oldRemote,
            State = UploadJournalState.TempPendingCleanup
        };

        // P2-16: 一時ファイル名を確定した時点でクリーンアップ対象とする（途中失敗でも確実に削除／回収）
        bool needsTempCleanup = true;
        bool journalWritten = false;

        try
        {
            var status = await client.UploadFile(
                localPath,
                tempRemote,
                FtpRemoteExists.Overwrite,
                createRemoteDir: true,
                FtpVerify.None,
                progress,
                ct);

            if (status != FtpStatus.Success)
            {
                throw new IOException($"一時ファイルへのアップロードに失敗しました ({status})");
            }

            // P2-08: SIZE + ディレクトリ一覧フォールバックで一時ファイルの存在・サイズ整合を検証
            if (expectedLocalSize >= 0)
            {
                long uploadedSize = await VerifyUploadedTempFileSizeAsync(client, remoteDir, tempRemote, ct);
                if (uploadedSize == -2)
                {
                    throw new IOException($"アップロード後の一時ファイルをサーバー上で確認できませんでした: {tempRemote}");
                }
                if (uploadedSize >= 0 && uploadedSize != expectedLocalSize)
                {
                    throw new IOException($"アップロード後のサイズ不一致を検知しました (ローカル: {expectedLocalSize} / サーバー: {uploadedSize})");
                }
            }

            // P2-07: 大容量転送が完了した直後（本ファイル切替の直前）にリモート変更有無を再検証
            if (beforeCommitSwapAsync != null)
            {
                await beforeCommitSwapAsync(client, ct);
            }

            // 1) 直接リネーム切替を試行（POSIX 系 FTP サーバーでは原子的置換）
            try
            {
                await client.Rename(tempRemote, remotePath, ct);
                needsTempCleanup = false;
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 2) 直接置換不可サーバー向け: 永続ジャーナルを記録しながら 既存→.ftpdxold 退避 → 新ファイル切替
                journal.State = UploadJournalState.OldStagedPending;
                UploadRecoveryJournal.Upsert(journal);
                journalWritten = true;

                bool stagedOldConfirmed = false;
                try
                {
                    var existsNow = await CheckRemoteFileExistsThreeStateAsync(client, remotePath, ct);
                    if (existsNow == RemoteFileExistence.Unknown)
                    {
                        throw new IOException($"切替直前のリモート存在確認が不確定のため安全中断しました: {remotePath}");
                    }
                    if (existsNow == RemoteFileExistence.Exists)
                    {
                        try
                        {
                            await client.Rename(remotePath, oldRemote, ct);
                            stagedOldConfirmed = true;
                        }
                        catch (Exception renameOldEx)
                        {
                            // 応答消失でサーバー側リネームだけが成功しているケースを別接続で確認
                            if (await ConfirmOldStagedViaFreshConnectionAsync(connInfo, cachedProfile, lockedEnc, remotePath, oldRemote))
                            {
                                stagedOldConfirmed = true;
                            }
                            else
                            {
                                throw new IOException($"既存ファイルの安全退避リネームに失敗しました: {renameOldEx.Message}", renameOldEx);
                            }
                        }
                        journal.State = UploadJournalState.OldStagedConfirmed;
                        UploadRecoveryJournal.Upsert(journal);
                    }

                    await client.Rename(tempRemote, remotePath, ct);
                    needsTempCleanup = false;
                    journal.State = UploadJournalState.Swapped;
                    UploadRecoveryJournal.Upsert(journal);

                    if (stagedOldConfirmed)
                    {
                        try { await client.DeleteFile(oldRemote, ct); } catch { }
                    }
                    UploadRecoveryJournal.Remove(journal.Id);
                    journalWritten = false;
                    return;
                }
                catch (Exception swapEx)
                {
                    if (stagedOldConfirmed)
                    {
                        journal.State = UploadJournalState.RollbackPending;
                        UploadRecoveryJournal.Upsert(journal);

                        bool restored = await TryRollbackStagedOldFileAsync(client, connInfo, cachedProfile, lockedEnc, oldRemote, remotePath, log);
                        if (restored)
                        {
                            log($"[ロールバック成功] 本ファイル切替失敗のため既存ファイルを復元しました: {remotePath}");
                            if (!needsTempCleanup)
                            {
                                UploadRecoveryJournal.Remove(journal.Id);
                                journalWritten = false;
                            }
                        }
                        else
                        {
                            log($"[重大・自動復旧予約] 既存ファイルの即時復元に失敗しました（次回接続時に自動復旧します）: {oldRemote} -> {remotePath}");
                        }
                    }

                    if (swapEx is OperationCanceledException) throw;
                    throw new IOException($"安全アップロードのファイル切替に失敗しました: {swapEx.Message}", swapEx);
                }
            }
        }
        finally
        {
            if (needsTempCleanup)
            {
                bool deletedTemp = await TryDeleteTempRemoteWithReconnectAsync(client, connInfo, cachedProfile, lockedEnc, tempRemote);
                if (!deletedTemp)
                {
                    // 次回接続時に自動回収できるようジャーナルへ残す
                    if (!journalWritten)
                    {
                        journal.OldRemotePath = "";
                        journal.State = UploadJournalState.TempPendingCleanup;
                        UploadRecoveryJournal.Upsert(journal);
                    }
                    log($"[一時ファイル回収予約] 切断のため一時ファイルを即時削除できませんでした（次回接続時に自動削除します）: {tempRemote}");
                }
                else if (journalWritten && journal.State == UploadJournalState.OldStagedPending)
                {
                    UploadRecoveryJournal.Remove(journal.Id);
                }
            }
        }
    }

    private static async Task<bool> ConfirmOldStagedViaFreshConnectionAsync(
        FtpConnectionInfo connInfo,
        FtpProfile? profile,
        FtpEncryptionMode? lockedEnc,
        string remotePath,
        string oldRemote)
    {
        AsyncFtpClient? checkClient = null;
        try
        {
            checkClient = CreateClient(connInfo);
            await ConnectClientAsync(checkClient, connInfo, profile, CancellationToken.None, lockedEnc);
            var oldEx = await CheckRemoteFileExistsThreeStateAsync(checkClient, oldRemote, CancellationToken.None);
            var mainEx = await CheckRemoteFileExistsThreeStateAsync(checkClient, remotePath, CancellationToken.None);
            return oldEx == RemoteFileExistence.Exists && mainEx == RemoteFileExistence.NotFound;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (checkClient != null) try { await checkClient.DisposeAsync(); } catch { }
        }
    }

    private static async Task<bool> TryRollbackStagedOldFileAsync(
        AsyncFtpClient existingClient,
        FtpConnectionInfo connInfo,
        FtpProfile? profile,
        FtpEncryptionMode? lockedEnc,
        string oldRemote,
        string remotePath,
        Action<string> log)
    {
        // 1) まず既存クライアントが生きていれば試行
        if (existingClient.IsConnected)
        {
            try
            {
                await existingClient.Rename(oldRemote, remotePath, CancellationToken.None);
                var verify = await CheckRemoteFileExistsThreeStateAsync(existingClient, remotePath, CancellationToken.None);
                if (verify == RemoteFileExistence.Exists) return true;
            }
            catch { }
        }

        // 2) 通信断時は新しい接続を再確立して確実にロールバックを試行（最大2回）
        for (int attempt = 0; attempt < 2; attempt++)
        {
            AsyncFtpClient? recoveryClient = null;
            try
            {
                if (attempt > 0) await Task.Delay(700);
                recoveryClient = CreateClient(connInfo);
                await ConnectClientAsync(recoveryClient, connInfo, profile, CancellationToken.None, lockedEnc);
                var mainEx = await CheckRemoteFileExistsThreeStateAsync(recoveryClient, remotePath, CancellationToken.None);
                if (mainEx == RemoteFileExistence.Exists) return true;
                var oldEx = await CheckRemoteFileExistsThreeStateAsync(recoveryClient, oldRemote, CancellationToken.None);
                if (oldEx != RemoteFileExistence.Exists) return false;
                await recoveryClient.Rename(oldRemote, remotePath, CancellationToken.None);
                var verified = await CheckRemoteFileExistsThreeStateAsync(recoveryClient, remotePath, CancellationToken.None);
                if (verified == RemoteFileExistence.Exists) return true;
            }
            catch (Exception ex)
            {
                log($"[ロールバック再接続試行 {attempt + 1}/2 失敗] {remotePath}: {ex.Message}");
            }
            finally
            {
                if (recoveryClient != null) try { await recoveryClient.DisposeAsync(); } catch { }
            }
        }
        return false;
    }

    private static async Task<bool> TryDeleteTempRemoteWithReconnectAsync(
        AsyncFtpClient existingClient,
        FtpConnectionInfo connInfo,
        FtpProfile? profile,
        FtpEncryptionMode? lockedEnc,
        string tempRemote)
    {
        if (existingClient.IsConnected)
        {
            try
            {
                await existingClient.DeleteFile(tempRemote, CancellationToken.None);
                return true;
            }
            catch { }
        }

        AsyncFtpClient? cleanClient = null;
        try
        {
            cleanClient = CreateClient(connInfo);
            await ConnectClientAsync(cleanClient, connInfo, profile, CancellationToken.None, lockedEnc);
            var exState = await CheckRemoteFileExistsThreeStateAsync(cleanClient, tempRemote, CancellationToken.None);
            if (exState == RemoteFileExistence.NotFound) return true;
            if (exState == RemoteFileExistence.Exists)
            {
                await cleanClient.DeleteFile(tempRemote, CancellationToken.None);
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (cleanClient != null) try { await cleanClient.DisposeAsync(); } catch { }
        }
    }

    /// <summary>
    /// P1-04 / P2-07 / P2-08: 一時ファイルの転送完了後・本ファイル置換直前にリモート変更有無を再検証し、
    /// 変更・新規作成・メタデータ取得不能時は排他ロック＋衝突回避パスで files/ 配下へ再退避し、manifest.json を確実に更新する。
    /// </summary>
    private static async Task VerifyOrRebackupBeforeOverwriteAsync(
        AsyncFtpClient client,
        string remotePath,
        UploadBackupSummary backupSummary,
        FtpConnectionInfo connInfo,
        string remoteBaseDir,
        Action<string> log,
        CancellationToken ct)
    {
        if (!backupSummary.Enabled || backupSummary.Snapshots == null) return;
        if (!backupSummary.Snapshots.TryGetValue(remotePath, out var snap)) return;

        var currentExistence = await CheckRemoteFileExistsThreeStateAsync(client, remotePath, ct);
        if (currentExistence == RemoteFileExistence.Unknown)
        {
            throw new IOException($"上書き直前のファイル存在再確認が失敗しました（安全のため中断）: {remotePath}");
        }
        if (currentExistence == RemoteFileExistence.NotFound) return;

        long curSize = -1;
        DateTime curModUtc = DateTime.MinValue;
        try { curSize = await client.GetFileSize(remotePath, -1, ct); } catch { }
        try { curModUtc = (await client.GetModifiedTime(remotePath, ct)).ToUniversalTime(); } catch { }

        // P2-07: メタデータ(サイズ・更新日時)の両方が取得不能な場合も「変更なし」と決めつけず再退避する
        bool metadataUnavailable = curSize < 0 && curModUtc <= DateTime.MinValue;
        bool changed = !snap.RemoteExisted ||
            metadataUnavailable ||
            (curSize >= 0 && snap.RemoteSize >= 0 && curSize != snap.RemoteSize) ||
            (curModUtc > DateTime.MinValue && snap.RemoteModifiedUtc > DateTime.MinValue &&
             Math.Abs((curModUtc - snap.RemoteModifiedUtc).TotalSeconds) >= 2.0);

        if (!changed) return;

        if (string.IsNullOrWhiteSpace(backupSummary.SnapshotDirectory))
        {
            throw new IOException($"バックアップ後にリモート側でファイル変更を検知しましたが退避先が未確定です: {remotePath}");
        }

        string filesDir = string.IsNullOrWhiteSpace(backupSummary.FilesDirectory)
            ? Path.Combine(backupSummary.SnapshotDirectory, "files")
            : backupSummary.FilesDirectory;
        object syncRoot = backupSummary.ManifestSyncRoot ?? new object();

        // P1-04: 最初のバックアップと共通の衝突管理セット(UsedBackupLocalPaths)を使い、大文字小文字差異の上書き衝突を完全防止
        string rebackupDest;
        lock (syncRoot)
        {
            var usedSet = backupSummary.UsedBackupLocalPaths ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string baseDest = BuildSafeLocalPath(filesDir, remotePath);
            string dir = Path.GetDirectoryName(baseDest) ?? filesDir;
            string stem = Path.GetFileNameWithoutExtension(baseDest);
            string ext = Path.GetExtension(baseDest);
            string candidate = snap.RemoteExisted
                ? Path.Combine(dir, $"{stem}.before_overwrite_{DateTime.Now:HHmmss_fff}{ext}")
                : baseDest;
            rebackupDest = EnsureUniqueLocalPath(candidate, usedSet, log, remotePath);
        }

        ValidateNoReparsePointInPathHierarchy(backupSummary.SnapshotDirectory, rebackupDest);
        string? rebackupDir = Path.GetDirectoryName(rebackupDest);
        if (!string.IsNullOrEmpty(rebackupDir))
        {
            Directory.CreateDirectory(rebackupDir);
            ValidateNoReparsePointInPathHierarchy(backupSummary.SnapshotDirectory, rebackupDir);
        }

        string tmpPath = $"{rebackupDest}.{Guid.NewGuid():N}.ftpdxtmp";
        try
        {
            var st = await client.DownloadFile(tmpPath, remotePath, FtpLocalExists.Overwrite, FtpVerify.None, null, ct);
            if (st != FtpStatus.Success)
            {
                throw new IOException($"上書き直前の変更検知に伴う再バックアップに失敗しました ({st}): {remotePath}");
            }

            long downloadedBytes = new FileInfo(tmpPath).Length;
            if (curSize >= 0 && downloadedBytes != curSize)
            {
                throw new IOException($"再バックアップサイズ不一致を検知しました (サーバー: {curSize} / 取得: {downloadedBytes}): {remotePath}");
            }

            ValidateNoReparsePointInPathHierarchy(backupSummary.SnapshotDirectory, rebackupDest);
            File.Move(tmpPath, rebackupDest, overwrite: true);
            string sha = ComputeFileSha256Strict(rebackupDest);
            string relPath = Path.GetRelativePath(backupSummary.SnapshotDirectory, rebackupDest).Replace('\\', '/');

            backupSummary.Snapshots[remotePath] = new BackupFileSnapshot(
                RemotePath: remotePath,
                RemoteExisted: true,
                RemoteSize: curSize >= 0 ? curSize : downloadedBytes,
                RemoteModifiedUtc: curModUtc,
                BackupLocalPath: rebackupDest,
                RelativeBackupPath: relPath,
                Sha256: sha,
                RenamedForWindows: true,
                WasRebackedUpBeforeUpload: true);

            // マニフェスト更新失敗時は例外を伝播して上書きを中止する
            WriteBackupManifestStrict(backupSummary.SnapshotDirectory, connInfo, connInfo.Host, remoteBaseDir, backupSummary.Snapshots, syncRoot);
            log($"[変更検知・再退避] 上書き直前にサーバー側変更を検知し再退避しました: {remotePath} -> {relPath}");
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }

    private enum JobLifecycleState
    {
        Pending,
        InProgress,
        Completed,
        Skipped,
        Failed,
        Canceled
    }

    private async Task<TransferResult> ExecuteJobsAsync(
        List<TransferJob> jobs,
        int maxConcurrency,
        bool skipSameSize,
        UploadOverwritePolicy? overwritePolicy,
        Action<string> log,
        Action<int, int, int, int, long> onProgress,
        CancellationToken ct,
        string? localBaseRootDir = null,
        UploadBackupSummary? backupSummary = null,
        string? remoteBaseForManifest = null)
    {
        var connInfoSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        var profileSnapshot = _negotiatedProfile;
        var lockedEnc = _establishedEncryptionMode;
        string sessionId = _activeSessionId;
        string siteKey = BuildSiteKey(connInfoSnapshot.Host, connInfoSnapshot.Port, connInfoSnapshot.User, connInfoSnapshot.Encryption);

        int total = jobs.Count;
        onProgress(0, 0, 0, total, 0);
        if (total == 0)
        {
            return new TransferResult(0, 0, 0, WasCanceled: false, AuthFailed: false, new List<FailedTransferItem>());
        }

        if (ct.IsCancellationRequested)
        {
            var allCanceled = jobs.Select(j => new FailedTransferItem(
                j, "キャンセルにより未実行", DateTime.Now, siteKey, connInfoSnapshot.Host, connInfoSnapshot.Port, connInfoSnapshot.User, sessionId, IsCanceledIncomplete: true)).ToList();
            return new TransferResult(0, 0, 0, WasCanceled: true, AuthFailed: false, new List<FailedTransferItem>(), CanceledCount: total, CanceledItems: allCanceled);
        }

        var jobStates = new ConcurrentDictionary<int, JobLifecycleState>();
        var channel = Channel.CreateUnbounded<(int Index, TransferJob Job)>(new UnboundedChannelOptions { SingleWriter = true });
        for (int i = 0; i < jobs.Count; i++)
        {
            jobStates[i] = JobLifecycleState.Pending;
            channel.Writer.TryWrite((i, jobs[i]));
        }
        channel.Writer.Complete();

        int completed = 0;
        int skipped = 0;
        int failed = 0;
        long totalBytes = 0;
        int activeWorkers = 0;
        int authFailedFlag = 0;
        int skipAllUploadExistingFlag = 0;
        int userPromptCanceledFlag = 0;
        var failures = new ConcurrentBag<FailedTransferItem>();
        int workerCount = Math.Min(Math.Clamp(maxConcurrency, 1, 16), total);

        using var overwritePromptLock = new SemaphoreSlim(1, 1);
        using var authErrorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        void ReportProgressNow()
        {
            onProgress(
                Volatile.Read(ref completed),
                Volatile.Read(ref skipped),
                Volatile.Read(ref failed),
                total,
                Interlocked.Read(ref totalBytes));
        }

        var workers = Enumerable.Range(0, workerCount).Select(workerIdx => Task.Run(async () =>
        {
            AsyncFtpClient? workerClient = null;
            try
            {
                if (workerIdx > 0) await Task.Delay(workerIdx * 80, authErrorCts.Token);

                workerClient = await ConnectWorkerWithRetryAsync(connInfoSnapshot, profileSnapshot, lockedEnc, workerIdx, log, authErrorCts.Token);
                if (workerClient == null)
                {
                    log($"[警告] ワーカー#{workerIdx + 1} の初期接続に失敗したため縮退運転します");
                    return;
                }

                Interlocked.Increment(ref activeWorkers);

                await foreach (var item in channel.Reader.ReadAllAsync(authErrorCts.Token))
                {
                    int jobIndex = item.Index;
                    var job = item.Job;
                    jobStates[jobIndex] = JobLifecycleState.InProgress;

                    await WaitIfGloballyThrottledAsync(authErrorCts.Token);

                    bool wasSkipped = false;
                    bool uploadOverwriteApproved = false;
                    long actualBytes = Math.Max(0, job.Size);
                    long reportedStreamBytes = 0;

                    var (success, lastErr, isAuthFatal) = await ExecuteWithRetryAsync(
                        async token =>
                        {
                            wasSkipped = false;
                            long prevReported = Interlocked.Exchange(ref reportedStreamBytes, 0);
                            if (prevReported > 0) Interlocked.Add(ref totalBytes, -prevReported);

                            if (!workerClient.IsConnected)
                            {
                                await ConnectClientAsync(workerClient, connInfoSnapshot, profileSnapshot, token, lockedEnc);
                            }

                            // P3: 同期進捗コールバックを使用し、転送終了後の遅延コールバックによるバイト二重計上を構造的に排除
                            var streamProgress = new SyncProgress<FtpProgress>(p =>
                            {
                                long transferred = Math.Max(0, p.TransferredBytes);
                                long prev = Interlocked.Read(ref reportedStreamBytes);
                                if (transferred > prev)
                                {
                                    long delta = transferred - prev;
                                    if (Interlocked.CompareExchange(ref reportedStreamBytes, transferred, prev) == prev)
                                    {
                                        Interlocked.Add(ref totalBytes, delta);
                                        ReportProgressNow();
                                    }
                                }
                            });

                            try
                            {
                                if (job.IsUpload)
                                {
                                    if (!File.Exists(job.LocalPath))
                                    {
                                        throw new FileNotFoundException($"送信元ローカルファイルが見つかりません: {job.LocalPath}", job.LocalPath);
                                    }
                                    // P1-05 / P2-11: ルートから対象ファイルまで全親階層のシンボリックリンク／ジャンクションを厳密検証
                                    ValidateNoReparsePointFromRoot(job.LocalPath);

                                    if (!uploadOverwriteApproved &&
                                        overwritePolicy != null &&
                                        !overwritePolicy.AlwaysOverwrite &&
                                        overwritePolicy.ConfirmOverwriteAsync != null)
                                    {
                                        var existence = await CheckRemoteFileExistsThreeStateAsync(workerClient, job.RemotePath, token);
                                        if (existence == RemoteFileExistence.Unknown)
                                        {
                                            throw new IOException($"リモートファイルの存在確認に失敗しました（上書き保護のため安全停止）: {job.RemotePath}");
                                        }
                                        if (existence == RemoteFileExistence.NotFound)
                                        {
                                            uploadOverwriteApproved = true;
                                        }
                                        else
                                        {
                                            if (Volatile.Read(ref skipAllUploadExistingFlag) != 0)
                                            {
                                                wasSkipped = true;
                                                uploadOverwriteApproved = true;
                                                log($"[上書きスキップ] {job.RemotePath}");
                                                return;
                                            }

                                            long remoteSize = -1;
                                            DateTime remoteMod = DateTime.MinValue;
                                            try { remoteSize = await workerClient.GetFileSize(job.RemotePath, -1, token); } catch { }
                                            try { remoteMod = await workerClient.GetModifiedTime(job.RemotePath, token); } catch { }

                                            var localInfo = new FileInfo(job.LocalPath);
                                            var promptInfo = new UploadOverwritePromptInfo(
                                                RemotePath: job.RemotePath,
                                                LocalPath: job.LocalPath,
                                                LocalSize: localInfo.Length,
                                                LocalModified: localInfo.LastWriteTime,
                                                RemoteSize: remoteSize,
                                                RemoteModified: remoteMod);

                                            await overwritePromptLock.WaitAsync(token);
                                            try
                                            {
                                                token.ThrowIfCancellationRequested();

                                                if (overwritePolicy.AlwaysOverwrite)
                                                {
                                                    uploadOverwriteApproved = true;
                                                }
                                                else if (Volatile.Read(ref skipAllUploadExistingFlag) != 0)
                                                {
                                                    wasSkipped = true;
                                                    uploadOverwriteApproved = true;
                                                    log($"[上書きスキップ] {job.RemotePath}");
                                                    return;
                                                }
                                                else
                                                {
                                                    var decision = await overwritePolicy.ConfirmOverwriteAsync(promptInfo);
                                                    switch (decision)
                                                    {
                                                        case UploadOverwriteDecision.OverwriteAlways:
                                                            overwritePolicy.AlwaysOverwrite = true;
                                                            overwritePolicy.OnAlwaysOverwriteEnabled?.Invoke();
                                                            uploadOverwriteApproved = true;
                                                            break;
                                                        case UploadOverwriteDecision.OverwriteOnce:
                                                            uploadOverwriteApproved = true;
                                                            break;
                                                        case UploadOverwriteDecision.SkipAll:
                                                            Volatile.Write(ref skipAllUploadExistingFlag, 1);
                                                            wasSkipped = true;
                                                            uploadOverwriteApproved = true;
                                                            log($"[上書きスキップ(以降すべて)] {job.RemotePath}");
                                                            return;
                                                        case UploadOverwriteDecision.SkipOnce:
                                                            wasSkipped = true;
                                                            uploadOverwriteApproved = true;
                                                            log($"[上書きスキップ] {job.RemotePath}");
                                                            return;
                                                        default:
                                                            Volatile.Write(ref userPromptCanceledFlag, 1);
                                                            authErrorCts.Cancel();
                                                            throw new OperationCanceledException(token);
                                                    }
                                                }
                                            }
                                            finally
                                            {
                                                overwritePromptLock.Release();
                                            }
                                        }
                                    }

                                    long currentLocalSize = new FileInfo(job.LocalPath).Length;
                                    actualBytes = currentLocalSize;

                                    // P1-02 / P2-07: 一時ファイル送信完了後・本ファイル切替直前に変更検知＆再退避を実行
                                    Func<AsyncFtpClient, CancellationToken, Task>? beforeCommit = backupSummary != null
                                        ? (c, t) => VerifyOrRebackupBeforeOverwriteAsync(
                                            c, job.RemotePath, backupSummary, connInfoSnapshot, remoteBaseForManifest ?? "/", log, t)
                                        : null;

                                    await UploadFileAtomicSafeAsync(
                                        workerClient,
                                        connInfoSnapshot,
                                        profileSnapshot,
                                        lockedEnc,
                                        job.LocalPath,
                                        job.RemotePath,
                                        currentLocalSize,
                                        streamProgress,
                                        beforeCommit,
                                        log,
                                        token);
                                }
                                else
                                {
                                    // P2-14: 画面の現在フォルダではなく、ジョブ作成時の LocalBaseDir を優先使用して再試行時の誤ブロックを防止
                                    string rootToCheck = !string.IsNullOrWhiteSpace(job.LocalBaseDir)
                                        ? job.LocalBaseDir
                                        : (!string.IsNullOrWhiteSpace(localBaseRootDir)
                                            ? localBaseRootDir
                                            : (Path.GetDirectoryName(job.LocalPath) ?? job.LocalPath));
                                    ValidateNoReparsePointInPathHierarchy(rootToCheck, job.LocalPath);

                                    if (Directory.Exists(job.LocalPath))
                                    {
                                        throw new IOException($"ローカルに同名のフォルダが存在するため保存できません: {job.LocalPath}");
                                    }

                                    string? parentDir = Path.GetDirectoryName(job.LocalPath);
                                    if (!string.IsNullOrEmpty(parentDir))
                                    {
                                        if (File.Exists(parentDir))
                                        {
                                            throw new IOException($"保存先フォルダと同名のファイルがローカルに存在します: {parentDir}");
                                        }
                                        Directory.CreateDirectory(parentDir);
                                        ValidateNoReparsePointInPathHierarchy(rootToCheck, parentDir);
                                    }

                                    if (skipSameSize && job.Size >= 0 && File.Exists(job.LocalPath) && new FileInfo(job.LocalPath).Length == job.Size)
                                    {
                                        wasSkipped = true;
                                        return;
                                    }

                                    string tmpPath = $"{job.LocalPath}.{Guid.NewGuid():N}.ftpdxtmp";
                                    try
                                    {
                                        var status = await workerClient.DownloadFile(
                                            tmpPath,
                                            job.RemotePath,
                                            FtpLocalExists.Overwrite,
                                            FtpVerify.None,
                                            streamProgress,
                                            token);

                                        if (status == FtpStatus.Skipped)
                                        {
                                            wasSkipped = true;
                                            TryDeleteFile(tmpPath);
                                            return;
                                        }
                                        if (status != FtpStatus.Success)
                                        {
                                            throw new IOException($"ダウンロード結果が異常です ({status})");
                                        }

                                        ValidateNoReparsePointInPathHierarchy(rootToCheck, job.LocalPath);
                                        File.Move(tmpPath, job.LocalPath, overwrite: true);
                                        try { actualBytes = new FileInfo(job.LocalPath).Length; } catch { }
                                    }
                                    catch
                                    {
                                        TryDeleteFile(tmpPath);
                                        throw;
                                    }
                                }
                            }
                            finally
                            {
                                streamProgress.Complete();
                            }
                        },
                        async token =>
                        {
                            try { await workerClient.DisposeAsync(); } catch { }
                            workerClient = CreateClient(connInfoSnapshot);
                            await ConnectClientAsync(workerClient, connInfoSnapshot, profileSnapshot, token, lockedEnc);
                        },
                        job.RemotePath,
                        log,
                        authErrorCts.Token);

                    if (success)
                    {
                        if (wasSkipped)
                        {
                            long prevRep = Interlocked.Exchange(ref reportedStreamBytes, 0);
                            if (prevRep > 0) Interlocked.Add(ref totalBytes, -prevRep);
                            jobStates[jobIndex] = JobLifecycleState.Skipped;
                            Interlocked.Increment(ref skipped);
                        }
                        else
                        {
                            long remainingBytes = actualBytes - Interlocked.Read(ref reportedStreamBytes);
                            if (remainingBytes > 0) Interlocked.Add(ref totalBytes, remainingBytes);
                            jobStates[jobIndex] = JobLifecycleState.Completed;
                            Interlocked.Increment(ref completed);
                        }
                    }
                    else
                    {
                        long prevRep = Interlocked.Exchange(ref reportedStreamBytes, 0);
                        if (prevRep > 0) Interlocked.Add(ref totalBytes, -prevRep);
                        jobStates[jobIndex] = JobLifecycleState.Failed;
                        Interlocked.Increment(ref failed);
                        failures.Add(new FailedTransferItem(
                            job,
                            lastErr ?? "不明なエラー",
                            DateTime.Now,
                            siteKey,
                            connInfoSnapshot.Host,
                            connInfoSnapshot.Port,
                            connInfoSnapshot.User,
                            sessionId));

                        if (isAuthFatal)
                        {
                            if (Interlocked.Exchange(ref authFailedFlag, 1) == 0)
                            {
                                log("[致命的] 認証エラー(530)を検知したため全転送を停止します");
                            }
                            authErrorCts.Cancel();
                            break;
                        }
                    }

                    ReportProgressNow();
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (workerClient != null)
                {
                    try { await workerClient.DisposeAsync(); } catch { }
                }
            }
        }, CancellationToken.None)).ToArray();

        await Task.WhenAll(workers);

        bool authFailed = Volatile.Read(ref authFailedFlag) != 0;
        bool wasCanceled = ct.IsCancellationRequested || Volatile.Read(ref userPromptCanceledFlag) != 0;
        var canceledItems = new List<FailedTransferItem>();

        // P2-11: キャンセル時の未実行・中断ジョブも確実に回収し、再試行で残りだけ再開できるようにする
        for (int i = 0; i < jobs.Count; i++)
        {
            var st = jobStates[i];
            if (st is JobLifecycleState.Pending or JobLifecycleState.InProgress)
            {
                if (wasCanceled)
                {
                    string reason = st == JobLifecycleState.InProgress
                        ? "キャンセルにより転送中断（未完了）"
                        : "キャンセルにより未実行";
                    jobStates[i] = JobLifecycleState.Canceled;
                    canceledItems.Add(new FailedTransferItem(
                        jobs[i],
                        reason,
                        DateTime.Now,
                        siteKey,
                        connInfoSnapshot.Host,
                        connInfoSnapshot.Port,
                        connInfoSnapshot.User,
                        sessionId,
                        IsCanceledIncomplete: true));
                }
                else
                {
                    string reason = authFailed
                        ? "530: 認証エラーのため転送中止"
                        : (Volatile.Read(ref activeWorkers) == 0
                            ? "サーバーへのワーカー接続を確立できませんでした"
                            : "転送中断のため未完了");
                    jobStates[i] = JobLifecycleState.Failed;
                    Interlocked.Increment(ref failed);
                    failures.Add(new FailedTransferItem(
                        jobs[i],
                        reason,
                        DateTime.Now,
                        siteKey,
                        connInfoSnapshot.Host,
                        connInfoSnapshot.Port,
                        connInfoSnapshot.User,
                        sessionId));
                }
            }
        }

        ReportProgressNow();

        return new TransferResult(
            Completed: Volatile.Read(ref completed),
            Skipped: Volatile.Read(ref skipped),
            Failed: Volatile.Read(ref failed),
            WasCanceled: wasCanceled,
            AuthFailed: authFailed,
            Failures: failures.ToList(),
            CanceledCount: canceledItems.Count,
            CanceledItems: canceledItems);
    }

    private static async Task<AsyncFtpClient?> ConnectWorkerWithRetryAsync(
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        FtpEncryptionMode? lockedEncryptionMode,
        int workerIdx,
        Action<string> log,
        CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            AsyncFtpClient? client = null;
            try
            {
                client = CreateClient(info);
                await ConnectClientAsync(client, info, attempt == 0 ? cachedProfile : null, ct, lockedEncryptionMode);
                return client;
            }
            catch (OperationCanceledException)
            {
                if (client != null) try { await client.DisposeAsync(); } catch { }
                throw;
            }
            catch (Exception ex)
            {
                if (client != null) try { await client.DisposeAsync(); } catch { }
                if (attempt == 2)
                {
                    log($"[ワーカー#{workerIdx + 1}] 接続失敗: {ex.Message}");
                    return null;
                }
                await Task.Delay(700 * (attempt + 1), ct);
            }
        }
        return null;
    }

    private async Task WaitIfGloballyThrottledAsync(CancellationToken ct)
    {
        long untilTicks = Interlocked.Read(ref _globalThrottleUntilTicks);
        long nowTicks = DateTime.UtcNow.Ticks;
        if (untilTicks > nowTicks)
        {
            var wait = TimeSpan.FromTicks(untilTicks - nowTicks);
            if (wait > TimeSpan.FromSeconds(15)) wait = TimeSpan.FromSeconds(15);
            await Task.Delay(wait, ct);
        }
    }

    private void TriggerGlobalThrottle(int delayMs)
    {
        long targetTicks = DateTime.UtcNow.AddMilliseconds(delayMs).Ticks;
        long current;
        do
        {
            current = Interlocked.Read(ref _globalThrottleUntilTicks);
            if (current >= targetTicks) return;
        } while (Interlocked.CompareExchange(ref _globalThrottleUntilTicks, targetTicks, current) != current);
    }

    private async Task<(bool Success, string? LastError, bool IsAuthFatal)> ExecuteWithRetryAsync(
        Func<CancellationToken, Task> action,
        Func<CancellationToken, Task> reconnect,
        string targetName,
        Action<string> log,
        CancellationToken ct)
    {
        const int maxRetries = 4;
        string? lastError = null;

        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            try
            {
                await action(ct);
                return (true, null, false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var ftpEx = FindFtpCommandException(ex);
                string? code = ftpEx?.CompletionCode;
                lastError = ftpEx != null ? $"{code}: {ftpEx.Message}" : ex.Message;

                if (code == "530")
                {
                    return (false, lastError, true);
                }

                if (ex is FileNotFoundException)
                {
                    log($"[失敗・送信元不在] {targetName}: {lastError}");
                    return (false, lastError, false);
                }

                if (code == "550")
                {
                    log($"[スキップ 550] {targetName}: {ftpEx!.Message}");
                    return (false, lastError, false);
                }

                if (attempt == maxRetries)
                {
                    log($"[失敗] {targetName}: {lastError}");
                    return (false, lastError, false);
                }

                int baseMs = code == "421" ? 3000 : 1000;
                int delayMs = baseMs * (1 << attempt) + Random.Shared.Next(150, 650);

                if (code == "421")
                {
                    TriggerGlobalThrottle(Math.Min(delayMs, 8000));
                    log($"[421 接続制限・スロットリング] {targetName} ({delayMs}ms待機)");
                }
                else
                {
                    log($"[リトライ {attempt + 1}/{maxRetries}] {targetName} ({delayMs}ms待機) - {lastError}");
                }

                await Task.Delay(delayMs, ct);
                try { await reconnect(ct); } catch { }
            }
        }

        return (false, lastError, false);
    }

    private static FtpCommandException? FindFtpCommandException(Exception ex)
    {
        Exception? cur = ex;
        while (cur != null)
        {
            if (cur is FtpCommandException ftpEx) return ftpEx;
            cur = cur.InnerException;
        }
        return null;
    }

    /// <summary>
    /// ユーザー手入力パス（パスバー・ブックマーク初期パス）の正規化。
    /// 危険な制御文字（CR / LF / NUL）は拒否する。
    /// </summary>
    public static string NormalizeRemotePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        if (path.Any(c => c is '\r' or '\n' or '\0'))
        {
            throw new ArgumentException("リモートパスに使用できない制御文字（改行・NUL）が含まれています。", nameof(path));
        }
        string cleaned = path.Trim();
        if (cleaned.Length == 0) return "/";
        string normalized = cleaned.Replace('\\', '/');
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        while (normalized.Length > 1 && normalized.EndsWith('/'))
            normalized = normalized[..^1];
        return normalized;
    }

    /// <summary>
    /// P2-12: サーバーから取得した正確なファイル／フォルダパスを改変せず検証する。
    /// 末尾空白やバックスラッシュを含む Linux パスを別ファイルへ誤変換しないよう Replace/Trim を行わない。
    /// </summary>
    public static string ValidateExactRemotePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return "/";
        if (path.Any(c => c is '\r' or '\n' or '\0'))
        {
            throw new ArgumentException("リモートパスに使用できない制御文字（改行・NUL）が含まれています。", nameof(path));
        }
        string exact = path.StartsWith('/') ? path : "/" + path;
        while (exact.Length > 1 && exact.EndsWith('/'))
            exact = exact[..^1];
        return exact;
    }

    /// <summary>
    /// P1-05: 属性取得失敗時は安全扱い（false）せず必ず例外送出（フェイルクローズ）する。
    /// </summary>
    private static bool IsReparsePointStrict(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (!File.Exists(path) && !Directory.Exists(path)) return false;
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }

    /// <summary>
    /// P1-05: ドライブルートまたは UNC 共有ルートから対象パスまでの全既存親階層に
    /// シンボリックリンク／ジャンクションが存在しないことを検証する（属性取得不能時も拒否）。
    /// </summary>
    public static void ValidateNoReparsePointFromRoot(string targetPath)
    {
        string fullTarget = Path.GetFullPath(targetPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? fsRoot = Path.GetPathRoot(fullTarget);
        if (string.IsNullOrWhiteSpace(fsRoot))
        {
            throw new InvalidOperationException($"パスのルートを解決できないため安全停止しました: {targetPath}");
        }

        string current = fsRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string remainder = fullTarget[fsRoot.Length..];
        foreach (string seg in remainder.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = current.EndsWith(':') ? $"{current}{Path.DirectorySeparatorChar}{seg}" : Path.Combine(current, seg);
            if (Directory.Exists(current) || File.Exists(current))
            {
                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(current);
                }
                catch (Exception ex)
                {
                    throw new IOException($"パスの属性を確認できないため安全のためブロックしました: {current} ({ex.Message})", ex);
                }

                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException($"ジャンクション／シンボリックリンク経由の操作をブロックしました: {current}");
                }
            }
        }
    }

    public static void ValidateNoReparsePointInPathHierarchy(string baseDir, string targetPath)
    {
        string fullBase = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullTarget = Path.GetFullPath(targetPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string baseWithSep = fullBase + Path.DirectorySeparatorChar;

        if (!string.Equals(fullTarget, fullBase, StringComparison.OrdinalIgnoreCase) &&
            !fullTarget.StartsWith(baseWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"安全でない保存先パスをブロックしました: {targetPath}");
        }

        // 指定ルートより上の親階層も含めてドライブルート／UNC共有ルートから全階層検証
        ValidateNoReparsePointFromRoot(fullTarget);
    }

    private static List<TransferJob> DeduplicateAndResolveDownloadCollisions(List<TransferJob> jobs, Action<string>? log)
    {
        var seenRemote = new HashSet<string>(StringComparer.Ordinal);
        var usedLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolved = new List<TransferJob>(jobs.Count);

        foreach (var j in jobs)
        {
            if (!seenRemote.Add(j.RemotePath)) continue;
            string safeLocal = EnsureUniqueLocalPath(j.LocalPath, usedLocal, log, j.RemotePath);
            resolved.Add(safeLocal == j.LocalPath ? j : j with { LocalPath = safeLocal });
        }

        return resolved;
    }

    private static string EnsureUniqueLocalPath(
        string candidateLocalPath,
        HashSet<string> usedLocalPaths,
        Action<string>? log,
        string remotePath)
    {
        if (usedLocalPaths.Add(candidateLocalPath))
        {
            return candidateLocalPath;
        }

        string dir = Path.GetDirectoryName(candidateLocalPath) ?? "";
        string stem = Path.GetFileNameWithoutExtension(candidateLocalPath);
        string ext = Path.GetExtension(candidateLocalPath);
        int suffix = 2;

        while (true)
        {
            string next = Path.Combine(dir, $"{stem} ({suffix++}){ext}");
            if (usedLocalPaths.Add(next))
            {
                log?.Invoke($"[衝突回避] Windowsファイル名重複のため別名保存します: {remotePath} -> {Path.GetFileName(next)}");
                return next;
            }
        }
    }

    private static string BuildSafeLocalPath(string localBaseDir, string remoteFullPath)
    {
        string fullBase = Path.GetFullPath(localBaseDir);
        string baseWithSep = fullBase.EndsWith(Path.DirectorySeparatorChar)
            ? fullBase
            : fullBase + Path.DirectorySeparatorChar;

        var invalidChars = Path.GetInvalidFileNameChars();
        var segments = remoteFullPath
            .Replace("\r", "")
            .Replace("\n", "")
            .Replace("\0", "")
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s is not ("." or ".."))
            .Select(s => SanitizeWindowsSegment(s, invalidChars))
            .Where(s => s.Length > 0)
            .ToArray();

        string candidate = segments.Length == 0
            ? Path.Combine(fullBase, "unnamed_file")
            : Path.Combine(new[] { fullBase }.Concat(segments).ToArray());

        string fullCandidate = Path.GetFullPath(candidate);
        if (!fullCandidate.StartsWith(baseWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"安全でない保存先パスをブロックしました: {remoteFullPath}");
        }
        return fullCandidate;
    }

    public static string BuildBackupPreviewFolder(string rootDir, string siteLabel)
    {
        if (string.IsNullOrWhiteSpace(rootDir)) return "";
        string safeSite = SanitizeWindowsSegment(
            string.IsNullOrWhiteSpace(siteLabel) ? "site" : siteLabel.Trim(),
            Path.GetInvalidFileNameChars());
        return Path.Combine(rootDir.Trim(), safeSite, "YYYYMMDD_HHMMSS", "files");
    }

    private static string SanitizeWindowsSegment(string segment, char[] invalidChars)
    {
        var chars = segment.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalidChars, chars[i]) >= 0) chars[i] = '_';
        }

        string sanitized = new string(chars).TrimEnd(' ', '.');
        if (string.IsNullOrEmpty(sanitized)) sanitized = "_";

        int firstDot = sanitized.IndexOf('.');
        string baseName = firstDot >= 0 ? sanitized[..firstDot] : sanitized;
        if (WindowsReservedNames.Contains(baseName))
        {
            sanitized = "_" + sanitized;
        }

        return sanitized;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    public async Task DisconnectAsync()
    {
        var cts = _keepAliveCts;
        var task = _keepAliveTask;
        _keepAliveCts = null;
        _keepAliveTask = null;

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            if (task != null)
            {
                try { await Task.WhenAny(task, Task.Delay(500)); } catch { }
            }
            try { cts.Dispose(); } catch { }
        }

        if (Volatile.Read(ref _disposed) != 0) return;

        await _browseLock.WaitAsync();
        try
        {
            if (_browseClient != null)
            {
                try { await _browseClient.DisposeAsync(); } catch { }
                _browseClient = null;
            }
            _connInfo = null;
            _negotiatedProfile = null;
            _establishedEncryptionMode = null;
            _activeSessionId = "";
            ConnectionStateChanged?.Invoke("Disconnected");
        }
        finally
        {
            _browseLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        var cts = _keepAliveCts;
        var task = _keepAliveTask;
        _keepAliveCts = null;
        _keepAliveTask = null;

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            if (task != null)
            {
                try { await Task.WhenAny(task, Task.Delay(500)); } catch { }
            }
            try { cts.Dispose(); } catch { }
        }

        try
        {
            if (await _browseLock.WaitAsync(800))
            {
                try
                {
                    if (_browseClient != null)
                    {
                        try { await _browseClient.DisposeAsync(); } catch { }
                        _browseClient = null;
                    }
                    _connInfo = null;
                    _negotiatedProfile = null;
                }
                finally
                {
                    _browseLock.Release();
                }
            }
        }
        catch { }

        _browseLock.Dispose();
    }
}
