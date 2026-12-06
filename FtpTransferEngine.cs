using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Authentication;
using System.Threading;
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
    bool AllowInvalidCert = true);

public record RemoteSelectionTarget(string FullName, string Name, bool IsDirectory, long Size);

public record TransferJob(string RemotePath, string LocalPath, long Size, bool IsUpload);

public record FailedTransferItem(TransferJob Job, string ErrorMessage, DateTime FailedAt);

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
    string? AbortReason);

public record TransferResult(
    int Completed,
    int Skipped,
    int Failed,
    bool WasCanceled,
    bool AuthFailed,
    List<FailedTransferItem> Failures,
    UploadBackupSummary? BackupSummary = null);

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
    bool WasCanceled);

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
    private AsyncFtpClient? _browseClient;
    private readonly SemaphoreSlim _browseLock = new(1, 1);
    private CancellationTokenSource? _keepAliveCts;
    private Task? _keepAliveTask;
    private int _disposed;

    // 421 受信時の動的スロットリング（全ワーカー共有の待機期限 UTC Ticks）
    private long _globalThrottleUntilTicks;

    public bool IsConfigured => _connInfo != null;
    public bool IsConnected => _browseClient?.IsConnected == true;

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
        CancellationToken ct)
    {
        if (cachedProfile != null)
        {
            try
            {
                client.LoadProfile(cachedProfile);
                client.Config.RetryAttempts = 0;
                client.Config.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                client.Config.ValidateAnyCertificate = info.AllowInvalidCert;
                await client.Connect(ct);
                return cachedProfile;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // キャッシュ済みプロファイルでの接続に失敗した場合は通常接続へフォールバック
                if (info.Encryption != EncryptionOption.Auto) throw;
            }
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

        await _browseLock.WaitAsync(ct);
        try
        {
            ConnectionStateChanged?.Invoke("Connecting");
            _browseClient = CreateClient(info);
            _negotiatedProfile = await ConnectClientAsync(_browseClient, info, null, ct);
            ConnectionStateChanged?.Invoke("Connected");
            log($"接続成功: {info.Host}:{info.Port} ({_browseClient.Config.EncryptionMode})");
            if (_browseClient.Config.EncryptionMode == FtpEncryptionMode.None)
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

        // 30秒ごとに NOOP を送信して無通信切断を防止（異常時は即再接続を試行）
        _keepAliveCts = new CancellationTokenSource();
        _keepAliveTask = RunKeepAliveLoopAsync(log, _keepAliveCts.Token);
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
        _negotiatedProfile = await ConnectClientAsync(_browseClient, _connInfo, _negotiatedProfile, ct);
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
        string normalized = NormalizeRemotePath(remotePath);
        return ExecuteBrowseWithAutoReconnectAsync(
            c => c.GetListing(normalized, FtpListOption.Auto, ct), ct);
    }

    public Task<bool> CreateDirectoryAsync(string remotePath, CancellationToken ct)
    {
        string normalized = NormalizeRemotePath(remotePath);
        return ExecuteBrowseWithAutoReconnectAsync(
            c => c.CreateDirectory(normalized, ct), ct);
    }

    public Task<bool> RemoteItemExistsAsync(string remotePath, CancellationToken ct)
    {
        string norm = NormalizeRemotePath(remotePath);
        return ExecuteBrowseWithAutoReconnectAsync(async c =>
        {
            if (await c.FileExists(norm, ct)) return true;
            if (await c.DirectoryExists(norm, ct)) return true;
            return false;
        }, ct);
    }

    public Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct)
    {
        string oldNorm = NormalizeRemotePath(oldRemotePath);
        string newNorm = NormalizeRemotePath(newRemotePath);
        return ExecuteBrowseWithAutoReconnectAsync<bool>(async c =>
        {
            await c.Rename(oldNorm, newNorm, ct);
            return true;
        }, ct);
    }

    public Task DeleteItemAsync(string remotePath, bool isDirectory, CancellationToken ct)
    {
        string normalized = NormalizeRemotePath(remotePath);
        return ExecuteBrowseWithAutoReconnectAsync<bool>(async c =>
        {
            if (isDirectory) await c.DeleteDirectory(normalized, ct);
            else await c.DeleteFile(normalized, ct);
            return true;
        }, ct);
    }

    /// <summary>
    /// アップロード対象のプレビューを最上位階層ベースで構築する（実際の転送は行わない）。
    /// </summary>
    public static Task<TransferPreviewResult> BuildUploadPreviewAsync(
        IEnumerable<string> localPaths,
        string remoteBaseDir,
        Action<int, string>? onScanProgress,
        CancellationToken ct)
    {
        var pathList = localPaths.ToList();
        return Task.Run(() =>
        {
            var topEntries = new List<PreviewTopEntry>();
            var allJobs = new List<TransferJob>();
            var seenRemote = new HashSet<string>(StringComparer.Ordinal);
            string cleanRemoteBase = NormalizeRemotePath(remoteBaseDir).TrimEnd('/');
            var enumOpts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint // シンボリックリンク/ジャンクション経由の意図外送信・循環を防止
            };

            try
            {
                foreach (var path in pathList)
                {
                    ct.ThrowIfCancellationRequested();

                    if (File.Exists(path))
                    {
                        try
                        {
                            var fi = new FileInfo(path);
                            string remoteDest = $"{cleanRemoteBase}/{fi.Name}";
                            if (seenRemote.Add(remoteDest))
                            {
                                allJobs.Add(new TransferJob(remoteDest, path, fi.Length, true));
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
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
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
                        try
                        {
                            foreach (var file in Directory.EnumerateFiles(path, "*", enumOpts))
                            {
                                ct.ThrowIfCancellationRequested();
                                try
                                {
                                    var fi = new FileInfo(file);
                                    string rel = Path.GetRelativePath(path, file).Replace('\\', '/');
                                    string remoteDest = $"{remoteDirPrefix}/{rel}";
                                    if (seenRemote.Add(remoteDest))
                                    {
                                        allJobs.Add(new TransferJob(remoteDest, file, fi.Length, true));
                                        dirFileCount++;
                                        dirBytes += Math.Max(0, fi.Length);
                                        if (allJobs.Count % 50 == 0)
                                        {
                                            onScanProgress?.Invoke(allJobs.Count, Path.GetDirectoryName(file) ?? path);
                                        }
                                    }
                                }
                                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
                            }
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }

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
                return new TransferPreviewResult(true, NormalizeRemotePath(remoteBaseDir), "", topEntries, allJobs, allJobs.Count, 0, allJobs.Sum(j => Math.Max(0, j.Size)), WasCanceled: true);
            }

            long totalBytes = allJobs.Sum(j => Math.Max(0, j.Size));
            return new TransferPreviewResult(
                IsUpload: true,
                DestinationRoot: NormalizeRemotePath(remoteBaseDir),
                FilterSummary: "",
                TopEntries: topEntries,
                Jobs: allJobs,
                TotalFiles: allJobs.Count,
                SkipCount: 0,
                TotalBytes: totalBytes,
                WasCanceled: false);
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

        var filterSet = ParseFilterFolderNames(targetFolderNamesInput);
        bool filterEnabled = filterSet.Count > 0;
        string filterSummary = filterEnabled ? string.Join(" / ", filterSet) : "";

        var topEntries = new List<PreviewTopEntry>();
        var allJobs = new List<TransferJob>();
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
            profileSnapshot = await ConnectClientAsync(scanClient, connSnapshot, profileSnapshot, ct);

            foreach (var target in selectedTargets)
            {
                ct.ThrowIfCancellationRequested();

                string targetNorm = NormalizeRemotePath(target.FullName);
                string targetLocalDest = BuildSafeLocalPath(localBaseDir, targetNorm);

                if (!target.IsDirectory)
                {
                    if (!filterEnabled)
                    {
                        if (globalSeenRemote.Add(targetNorm))
                        {
                            string uniqueLocal = EnsureUniqueLocalPath(targetLocalDest, usedLocalPaths, log, targetNorm);
                            var job = new TransferJob(targetNorm, uniqueLocal, target.Size, false);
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
                    targetNorm,
                    filterEnabled,
                    filterSet,
                    startsInsideTarget,
                    0,
                    visitedDirs,
                    localBaseDir,
                    targetJobs,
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
                    TopName: string.IsNullOrWhiteSpace(target.Name) ? targetNorm : target.Name,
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
            return new TransferPreviewResult(false, localBaseDir, filterSummary, topEntries, allJobs, allJobs.Count, totalSkip, allJobs.Sum(j => Math.Max(0, j.Size)), WasCanceled: true);
        }
        finally
        {
            if (scanClient != null)
            {
                try { await scanClient.DisposeAsync(); } catch { }
            }
        }

        long totalBytes = allJobs.Sum(j => Math.Max(0, j.Size));
        log($"プレビュー探索完了: 対象 {allJobs.Count:N0} ファイル (スキップ予定: {totalSkip:N0})");
        return new TransferPreviewResult(
            IsUpload: false,
            DestinationRoot: localBaseDir,
            FilterSummary: filterSummary,
            TopEntries: topEntries,
            Jobs: allJobs,
            TotalFiles: allJobs.Count,
            SkipCount: totalSkip,
            TotalBytes: totalBytes,
            WasCanceled: false);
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

    /// <summary>
    /// 複数選択されたリモート対象（フォルダ・ファイル混在可）から、
    /// 指定フォルダ名（/ 等で複数指定可・空欄で全対象）配下を一括並列ダウンロードする。
    /// </summary>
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

        var filterSet = ParseFilterFolderNames(targetFolderNamesCsv);
        bool filterEnabled = filterSet.Count > 0;
        var jobs = new List<TransferJob>();
        var visitedDirs = new HashSet<string>(StringComparer.Ordinal);

        log(filterEnabled
            ? $"探索開始: 対象フォルダ名 [{string.Join(" / ", filterSet)}] 配下をスキャン中..."
            : "探索開始: 選択対象の全ファイルをスキャン中...");

        AsyncFtpClient? scanClient = null;
        try
        {
            scanClient = CreateClient(connSnapshot);
            profileSnapshot = await ConnectClientAsync(scanClient, connSnapshot, profileSnapshot, ct);

            foreach (var target in selectedTargets)
            {
                ct.ThrowIfCancellationRequested();

                if (!target.IsDirectory)
                {
                    if (!filterEnabled)
                    {
                        string remoteNorm = NormalizeRemotePath(target.FullName);
                        string localPath = BuildSafeLocalPath(localBaseDir, remoteNorm);
                        jobs.Add(new TransferJob(remoteNorm, localPath, target.Size, false));
                        onScanProgress(jobs.Count, remoteNorm);
                    }
                    continue;
                }

                // 選択ディレクトリ自体がフィルタ名と一致する場合も対象内として開始
                bool startsInsideTarget = !filterEnabled || filterSet.Contains(target.Name);
                scanClient = await ScanRecursiveAsync(
                    scanClient,
                    connSnapshot,
                    profileSnapshot,
                    NormalizeRemotePath(target.FullName),
                    filterEnabled,
                    filterSet,
                    startsInsideTarget,
                    0,
                    visitedDirs,
                    localBaseDir,
                    jobs,
                    matchedFilterDirs: null,
                    log,
                    onScanProgress,
                    ct);
            }
        }
        catch (OperationCanceledException)
        {
            return new TransferResult(0, 0, 0, WasCanceled: true, AuthFailed: false, new List<FailedTransferItem>());
        }
        finally
        {
            if (scanClient != null)
            {
                try { await scanClient.DisposeAsync(); } catch { }
            }
        }

        // 重複リモートパス除外 + Windows大文字小文字/禁止文字サニタイズ衝突による無断上書き消失を防止
        var uniqueJobs = DeduplicateAndResolveDownloadCollisions(jobs, log);

        log($"探索完了: ダウンロード対象 {uniqueJobs.Count:N0} ファイル");
        return await ExecuteJobsAsync(uniqueJobs, maxConcurrency, skipSameSize, overwritePolicy: null, log, onProgress, ct);
    }

    private static async Task<AsyncFtpClient> ScanRecursiveAsync(
        AsyncFtpClient client,
        FtpConnectionInfo connInfo,
        FtpProfile? profile,
        string currentPath,
        bool filterEnabled,
        HashSet<string> filterSet,
        bool insideTargetFolder,
        int depth,
        HashSet<string> visitedDirs,
        string localBaseDir,
        List<TransferJob> jobs,
        List<string>? matchedFilterDirs,
        Action<string> log,
        Action<int, string> onScanProgress,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (depth > MaxScanDepth)
        {
            log($"[警告] 最大階層({MaxScanDepth})超過のためスキップ: {currentPath}");
            return client;
        }

        // 循環ディレクトリ参照を防止（同一パスかつ同状態での再訪を抑止）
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
                    await ConnectClientAsync(client, connInfo, profile, ct);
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
                    log($"[警告 550] フォルダアクセス不可のためスキップ: {currentPath}");
                    return client;
                }

                if (attempt == 2)
                {
                    log($"[警告] フォルダ取得スキップ: {currentPath} ({ex.Message})");
                    return client;
                }

                // 一時的な切断・タイムアウト時は強制再接続してリトライ
                await Task.Delay(800 * (attempt + 1), ct);
                try { await client.DisposeAsync(); } catch { }
                client = CreateClient(connInfo);
                try { await ConnectClientAsync(client, connInfo, profile, ct); } catch { }
            }
        }

        if (items == null) return client;

        foreach (var item in items)
        {
            if (item.Name is "." or "..") continue;

            if (item.Type == FtpObjectType.Directory)
            {
                string nextPath = NormalizeRemotePath(item.FullName);
                bool directHit = filterEnabled && !insideTargetFolder && filterSet.Contains(item.Name);
                bool isMatch = insideTargetFolder || !filterEnabled || directHit;
                int beforeCount = jobs.Count;
                client = await ScanRecursiveAsync(
                    client,
                    connInfo,
                    profile,
                    nextPath,
                    filterEnabled,
                    filterSet,
                    isMatch,
                    depth + 1,
                    visitedDirs,
                    localBaseDir,
                    jobs,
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
                    string remoteNorm = NormalizeRemotePath(item.FullName);
                    string localPath = BuildSafeLocalPath(localBaseDir, remoteNorm);
                    jobs.Add(new TransferJob(remoteNorm, localPath, item.Size, false));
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
        Action<int, int, int, string>? onBackupProgress = null)
    {
        if (_connInfo == null) throw new InvalidOperationException("サーバーに接続してください。");

        var jobs = new List<TransferJob>();
        string cleanRemoteBase = NormalizeRemotePath(remoteBaseDir).TrimEnd('/');
        var enumOpts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint // シンボリックリンク/ジャンクション経由の意図外送信・循環を防止
        };

        try
        {
            foreach (var path in localPaths)
            {
                ct.ThrowIfCancellationRequested();
                if (File.Exists(path))
                {
                    try
                    {
                        var fi = new FileInfo(path);
                        jobs.Add(new TransferJob($"{cleanRemoteBase}/{fi.Name}", path, fi.Length, true));
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                    {
                        log($"[警告] 読み取り不可のためスキップ: {path} ({ex.Message})");
                    }
                }
                else if (Directory.Exists(path))
                {
                    string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string dirName = Path.GetFileName(trimmed);
                    string remoteDirPrefix = string.IsNullOrWhiteSpace(dirName)
                        ? cleanRemoteBase
                        : $"{cleanRemoteBase}/{dirName}";

                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(path, "*", enumOpts))
                        {
                            ct.ThrowIfCancellationRequested();
                            try
                            {
                                var fi = new FileInfo(file);
                                string rel = Path.GetRelativePath(path, file).Replace('\\', '/');
                                jobs.Add(new TransferJob($"{remoteDirPrefix}/{rel}", file, fi.Length, true));
                            }
                            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                            {
                                log($"[警告] 読み取り不可のためスキップ: {file} ({ex.Message})");
                            }
                        }
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                    {
                        log($"[警告] フォルダ走査スキップ: {path} ({ex.Message})");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return new TransferResult(0, 0, 0, WasCanceled: true, AuthFailed: false, new List<FailedTransferItem>());
        }

        var uniqueJobs = new List<TransferJob>(jobs.Count);
        var seenRemote = new HashSet<string>(StringComparer.Ordinal);
        foreach (var j in jobs)
        {
            if (seenRemote.Add(j.RemotePath))
            {
                uniqueJobs.Add(j);
            }
            else
            {
                log($"[警告] 同一リモートパスへの重複アップロードをスキップしました: {j.LocalPath} -> {j.RemotePath}");
            }
        }

        UploadBackupSummary? backupSummary = null;
        if (backupConfig != null && uniqueJobs.Count > 0)
        {
            backupSummary = await BackupExistingRemoteFilesBeforeUploadAsync(
                uniqueJobs, maxConcurrency, backupConfig, log, onBackupProgress, ct);
            if (backupSummary.WasCanceled)
            {
                return new TransferResult(0, 0, 0, WasCanceled: true, AuthFailed: false, new List<FailedTransferItem>(), backupSummary);
            }
            if (backupSummary.AbortedUpload)
            {
                return new TransferResult(0, 0, 0, WasCanceled: false, AuthFailed: backupSummary.AuthFailed, new List<FailedTransferItem>(), backupSummary);
            }
        }

        log($"アップロード開始: {uniqueJobs.Count:N0} ファイル -> {remoteBaseDir}");
        var uploadRes = await ExecuteJobsAsync(uniqueJobs, maxConcurrency, skipSameSize: false, overwritePolicy, log, onProgress, ct);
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
        Action<int, int, int, string>? onBackupProgress = null)
    {
        var list = preparedJobs.ToList();
        UploadBackupSummary? backupSummary = null;
        if (backupConfig != null)
        {
            var uploadJobs = list.Where(j => j.IsUpload).ToList();
            if (uploadJobs.Count > 0)
            {
                backupSummary = await BackupExistingRemoteFilesBeforeUploadAsync(
                    uploadJobs, maxConcurrency, backupConfig, log, onBackupProgress, ct);
                if (backupSummary.WasCanceled)
                {
                    return new TransferResult(0, 0, 0, WasCanceled: true, AuthFailed: false, new List<FailedTransferItem>(), backupSummary);
                }
                if (backupSummary.AbortedUpload)
                {
                    return new TransferResult(0, 0, 0, WasCanceled: false, AuthFailed: backupSummary.AuthFailed, new List<FailedTransferItem>(), backupSummary);
                }
            }
        }

        log($"プレビュー済みジョブの転送を開始: {list.Count:N0} ファイル");
        var res = await ExecuteJobsAsync(list, maxConcurrency, skipSameSize, overwritePolicy, log, onProgress, ct);
        return res with { BackupSummary = backupSummary };
    }

    public async Task<TransferResult> RetryJobsAsync(
        IEnumerable<TransferJob> jobsToRetry,
        int maxConcurrency,
        bool skipSameSize,
        UploadOverwritePolicy? overwritePolicy,
        Action<string> log,
        Action<int, int, int, int, long> onProgress,
        CancellationToken ct,
        UploadBackupConfig? backupConfig = null,
        Action<int, int, int, string>? onBackupProgress = null)
    {
        var list = jobsToRetry.ToList();
        UploadBackupSummary? backupSummary = null;
        if (backupConfig != null)
        {
            var uploadJobs = list.Where(j => j.IsUpload).ToList();
            if (uploadJobs.Count > 0)
            {
                backupSummary = await BackupExistingRemoteFilesBeforeUploadAsync(
                    uploadJobs, maxConcurrency, backupConfig, log, onBackupProgress, ct);
                if (backupSummary.WasCanceled)
                {
                    return new TransferResult(0, 0, 0, WasCanceled: true, AuthFailed: false, new List<FailedTransferItem>(), backupSummary);
                }
                if (backupSummary.AbortedUpload)
                {
                    return new TransferResult(0, 0, 0, WasCanceled: false, AuthFailed: backupSummary.AuthFailed, new List<FailedTransferItem>(), backupSummary);
                }
            }
        }

        log($"失敗ファイルの再試行を開始: {list.Count:N0} ファイル");
        var res = await ExecuteJobsAsync(list, maxConcurrency, skipSameSize, overwritePolicy, log, onProgress, ct);
        return res with { BackupSummary = backupSummary };
    }

    /// <summary>
    /// アップロード直前にサーバー上の既存ファイルだけを並列ダウンロードで安全退避する。
    /// ・新規ファイル（サーバー未存在）は退避スキップ（高速＆空フォルダ抑止）
    /// ・保存先: {RootDirectory}\{SiteLabel}\{yyyyMMdd_HHmmss}\{RemoteRelativePath}
    /// ・退避失敗や容量不足時は上書きアップロードへ進まず安全中断する
    /// </summary>
    private async Task<UploadBackupSummary> BackupExistingRemoteFilesBeforeUploadAsync(
        List<TransferJob> uploadJobs,
        int maxConcurrency,
        UploadBackupConfig config,
        Action<string> log,
        Action<int, int, int, string>? onBackupProgress,
        CancellationToken ct)
    {
        var connInfoSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        var profileSnapshot = _negotiatedProfile;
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
            Directory.CreateDirectory(fullRoot);

            // ローカル／マップドドライブの空き容量チェック（最低 20MB 確保・UNC共有パス \\server\share はスキップ）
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
            // 同一秒内の連続アップロードでも既存スナップショットへ混在しないようミリ秒／連番で分離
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

        // 並列ワーカー間の重複・Windows大文字小文字衝突による File.Move 競合を防ぐため、事前に一意な退避先パスを確定
        var preparedBackupTargets = new List<(string RemotePath, string DestPath)>(uploadJobs.Count);
        var seenRemote = new HashSet<string>(StringComparer.Ordinal);
        var usedBackupPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var job in uploadJobs)
            {
                if (!seenRemote.Add(job.RemotePath)) continue;
                string safeDest = BuildSafeLocalPath(snapshotDir, job.RemotePath);
                string uniqueDest = EnsureUniqueLocalPath(safeDest, usedBackupPaths, log, job.RemotePath);
                preparedBackupTargets.Add((job.RemotePath, uniqueDest));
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

        var channel = Channel.CreateUnbounded<(string RemotePath, string DestPath)>(new UnboundedChannelOptions { SingleWriter = true });
        foreach (var target in preparedBackupTargets) channel.Writer.TryWrite(target);
        channel.Writer.Complete();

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

                workerClient = await ConnectWorkerWithRetryAsync(connInfoSnapshot, profileSnapshot, workerIdx, log, backupCts.Token);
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

                    var (success, lastErr, isAuthFatal) = await ExecuteWithRetryAsync(
                        async token =>
                        {
                            didBackup = false;
                            backedBytes = 0;
                            if (!workerClient.IsConnected)
                            {
                                await ConnectClientAsync(workerClient, connInfoSnapshot, profileSnapshot, token);
                            }

                            bool remoteExists = await workerClient.FileExists(target.RemotePath, token);
                            if (!remoteExists)
                            {
                                return;
                            }

                            string destPath = target.DestPath;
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

                                File.Move(tmpPath, destPath, overwrite: true);
                                try { backedBytes = new FileInfo(destPath).Length; } catch { }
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
                            await ConnectClientAsync(workerClient, connInfoSnapshot, profileSnapshot, token);
                        },
                        $"[Backup] {target.RemotePath}",
                        log,
                        backupCts.Token);

                    if (success)
                    {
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

        if (wasCanceled)
        {
            log($"[バックアップ中断] ユーザーによりキャンセルされました (退避済み: {finalBacked:N0} 件)");
            return new UploadBackupSummary(
                true, finalBacked > 0 ? snapshotDir : "", finalChecked, finalBacked, finalNew, finalFailed, finalBytes,
                WasCanceled: true, AuthFailed: false, AbortedUpload: true, AbortReason: "キャンセルされました");
        }

        if (authFailed)
        {
            const string reason = "530: 認証エラーのためバックアップおよびアップロードを中止しました";
            log($"[バックアップ失敗・安全中断] {reason}");
            return new UploadBackupSummary(
                true, finalBacked > 0 ? snapshotDir : "", finalChecked, finalBacked, finalNew, Math.Max(1, finalFailed), finalBytes,
                WasCanceled: false, AuthFailed: true, AbortedUpload: true, AbortReason: reason);
        }

        if (Volatile.Read(ref activeWorkers) == 0)
        {
            const string reason = "バックアップ用のサーバー接続を確立できなかったためアップロードを中止しました";
            log($"[バックアップ失敗・安全中断] {reason}");
            return new UploadBackupSummary(
                true, "", finalChecked, finalBacked, finalNew, total, finalBytes,
                WasCanceled: false, AuthFailed: false, AbortedUpload: true, AbortReason: reason);
        }

        if ((finalFailed > 0 || finalChecked < total) && config.AbortOnBackupFailure)
        {
            string reason = firstFailureReason ?? $"全対象ファイルの事前確認が完了しませんでした ({finalChecked:N0}/{total:N0})";
            log($"[バックアップ失敗・安全中断] 上書き保護のためアップロードを中止しました ({reason})");
            return new UploadBackupSummary(
                true, finalBacked > 0 ? snapshotDir : "", finalChecked, finalBacked, finalNew, Math.Max(finalFailed, total - finalChecked), finalBytes,
                WasCanceled: false, AuthFailed: false, AbortedUpload: true, AbortReason: reason);
        }

        if (finalBacked == 0)
        {
            log($"[バックアップ完了] サーバー上に既存ファイルはありませんでした (新規 {finalNew:N0} 件のため退避フォルダ作成なし)");
            return new UploadBackupSummary(
                true, "", finalChecked, 0, finalNew, 0, 0,
                WasCanceled: false, AuthFailed: false, AbortedUpload: false, AbortReason: null);
        }

        log($"[バックアップ完了] {finalBacked:N0} ファイル ({finalBytes:N0} bytes) を退避しました -> {snapshotDir}");
        return new UploadBackupSummary(
            true, snapshotDir, finalChecked, finalBacked, finalNew, 0, finalBytes,
            WasCanceled: false, AuthFailed: false, AbortedUpload: false, AbortReason: null);
    }

    private async Task<TransferResult> ExecuteJobsAsync(
        List<TransferJob> jobs,
        int maxConcurrency,
        bool skipSameSize,
        UploadOverwritePolicy? overwritePolicy,
        Action<string> log,
        Action<int, int, int, int, long> onProgress,
        CancellationToken ct)
    {
        var connInfoSnapshot = _connInfo ?? throw new InvalidOperationException("サーバーに接続してください。");
        var profileSnapshot = _negotiatedProfile;

        int total = jobs.Count;
        onProgress(0, 0, 0, total, 0);
        if (total == 0)
        {
            return new TransferResult(0, 0, 0, WasCanceled: false, AuthFailed: false, new List<FailedTransferItem>());
        }

        if (ct.IsCancellationRequested)
        {
            return new TransferResult(0, 0, 0, WasCanceled: true, AuthFailed: false, new List<FailedTransferItem>());
        }

        var channel = Channel.CreateUnbounded<TransferJob>(new UnboundedChannelOptions { SingleWriter = true });
        foreach (var job in jobs) channel.Writer.TryWrite(job);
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

        var workers = Enumerable.Range(0, workerCount).Select(workerIdx => Task.Run(async () =>
        {
            AsyncFtpClient? workerClient = null;
            try
            {
                // 同時ログイン集中を避けるためワーカー起動をわずかにずらす
                if (workerIdx > 0) await Task.Delay(workerIdx * 80, authErrorCts.Token);

                workerClient = await ConnectWorkerWithRetryAsync(connInfoSnapshot, profileSnapshot, workerIdx, log, authErrorCts.Token);
                if (workerClient == null)
                {
                    log($"[警告] ワーカー#{workerIdx + 1} の初期接続に失敗したため縮退運転します");
                    return;
                }

                Interlocked.Increment(ref activeWorkers);

                await foreach (var job in channel.Reader.ReadAllAsync(authErrorCts.Token))
                {
                    await WaitIfGloballyThrottledAsync(authErrorCts.Token);

                    bool wasSkipped = false;
                    bool uploadOverwriteApproved = false;
                    long actualBytes = Math.Max(0, job.Size);
                    var (success, lastErr, isAuthFatal) = await ExecuteWithRetryAsync(
                        async token =>
                        {
                            wasSkipped = false;
                            if (!workerClient.IsConnected)
                            {
                                await ConnectClientAsync(workerClient, connInfoSnapshot, profileSnapshot, token);
                            }

                            if (job.IsUpload)
                            {
                                // 送信元ファイルが消失していた場合、リモート側へ0バイト上書きを起こさないよう即座に中止
                                if (!File.Exists(job.LocalPath))
                                {
                                    throw new FileNotFoundException($"送信元ローカルファイルが見つかりません: {job.LocalPath}", job.LocalPath);
                                }

                                // FFFTP互換: 上書き確認が有効な場合、既存ファイルがあれば確認ダイアログで判定（並列ワーカー間で直列化）
                                if (!uploadOverwriteApproved &&
                                    overwritePolicy != null &&
                                    !overwritePolicy.AlwaysOverwrite &&
                                    overwritePolicy.ConfirmOverwriteAsync != null)
                                {
                                    bool remoteExists = await workerClient.FileExists(job.RemotePath, token);
                                    if (!remoteExists)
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

                                var status = await workerClient.UploadFile(
                                    job.LocalPath,
                                    job.RemotePath,
                                    FtpRemoteExists.Overwrite,
                                    createRemoteDir: true,
                                    FtpVerify.None,
                                    null,
                                    token);

                                if (status == FtpStatus.Skipped)
                                {
                                    wasSkipped = true;
                                }
                                else if (status != FtpStatus.Success)
                                {
                                    throw new IOException($"アップロード結果が異常です ({status})");
                                }
                            }
                            else
                            {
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
                                }

                                if (skipSameSize && job.Size >= 0 && File.Exists(job.LocalPath) && new FileInfo(job.LocalPath).Length == job.Size)
                                {
                                    wasSkipped = true;
                                    return;
                                }

                                // 実在する .tmp ファイルとの衝突を避ける専用一時拡張子を使用
                                string tmpPath = $"{job.LocalPath}.{Guid.NewGuid():N}.ftpdxtmp";
                                try
                                {
                                    var status = await workerClient.DownloadFile(
                                        tmpPath,
                                        job.RemotePath,
                                        FtpLocalExists.Overwrite,
                                        FtpVerify.None,
                                        null,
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

                                    File.Move(tmpPath, job.LocalPath, overwrite: true);
                                    if (job.Size < 0)
                                    {
                                        try { actualBytes = new FileInfo(job.LocalPath).Length; } catch { }
                                    }
                                }
                                catch
                                {
                                    TryDeleteFile(tmpPath);
                                    throw;
                                }
                            }
                        },
                        async token =>
                        {
                            try { await workerClient.DisposeAsync(); } catch { }
                            workerClient = CreateClient(connInfoSnapshot);
                            await ConnectClientAsync(workerClient, connInfoSnapshot, profileSnapshot, token);
                        },
                        job.RemotePath,
                        log,
                        authErrorCts.Token);

                    if (success)
                    {
                        if (wasSkipped)
                        {
                            Interlocked.Increment(ref skipped);
                        }
                        else
                        {
                            Interlocked.Increment(ref completed);
                            Interlocked.Add(ref totalBytes, actualBytes);
                        }
                    }
                    else
                    {
                        Interlocked.Increment(ref failed);
                        failures.Add(new FailedTransferItem(job, lastErr ?? "不明なエラー", DateTime.Now));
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

                    onProgress(
                        Volatile.Read(ref completed),
                        Volatile.Read(ref skipped),
                        Volatile.Read(ref failed),
                        total,
                        Interlocked.Read(ref totalBytes));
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

        // 全ワーカーが初期接続に失敗した場合、または 530 認証停止時は未処理分をエラー記録
        if (!wasCanceled && (Volatile.Read(ref activeWorkers) == 0 || authFailed))
        {
            string reason = authFailed
                ? "530: 認証エラーのため転送中止"
                : "サーバーへのワーカー接続を確立できませんでした";

            while (channel.Reader.TryRead(out var remaining))
            {
                Interlocked.Increment(ref failed);
                failures.Add(new FailedTransferItem(remaining, reason, DateTime.Now));
            }
            onProgress(completed, skipped, failed, total, totalBytes);
        }

        return new TransferResult(
            Completed: Volatile.Read(ref completed),
            Skipped: Volatile.Read(ref skipped),
            Failed: Volatile.Read(ref failed),
            WasCanceled: wasCanceled,
            AuthFailed: authFailed,
            Failures: failures.ToList());
    }

    private static async Task<AsyncFtpClient?> ConnectWorkerWithRetryAsync(
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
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
                // 2回目以降の再試行時はキャッシュプロファイルを外して自動再判別を許可
                await ConnectClientAsync(client, info, attempt == 0 ? cachedProfile : null, ct);
                return client;
            }
            catch (OperationCanceledException)
            {
                if (client != null) { try { await client.DisposeAsync(); } catch { } }
                throw;
            }
            catch (Exception ex)
            {
                if (client != null) { try { await client.DisposeAsync(); } catch { } }
                if (attempt == 2)
                {
                    log($"[ワーカー#{workerIdx + 1}] 接続不可: {ex.Message}");
                    return null;
                }
                await Task.Delay(1200 * (attempt + 1) + Random.Shared.Next(100, 400), ct);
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
            var delay = TimeSpan.FromTicks(untilTicks - nowTicks);
            if (delay > TimeSpan.Zero && delay <= TimeSpan.FromSeconds(15))
            {
                await Task.Delay(delay, ct);
            }
        }
    }

    private void TriggerGlobalThrottle(int milliseconds)
    {
        long targetTicks = DateTime.UtcNow.AddMilliseconds(milliseconds).Ticks;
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

    public static string NormalizeRemotePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        // FTP CRLF コマンドインジェクション防止のため CR / LF / NUL を除去
        string cleaned = path.Replace("\r", "").Replace("\n", "").Replace("\0", "").Trim();
        if (cleaned.Length == 0) return "/";
        string normalized = cleaned.Replace('\\', '/');
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        while (normalized.Length > 1 && normalized.EndsWith('/'))
            normalized = normalized[..^1];
        return normalized;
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

    /// <summary>
    /// Linux等の大文字小文字区別サーバーで異なるリモートファイルが同一のWindowsローカルパスへ
    /// マッピングされた場合、無断上書きによるデータ消失を防ぐため連番を付与する。
    /// </summary>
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
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s is not ("." or ".."))
            .Select(s => SanitizeWindowsSegment(s, invalidChars))
            .Where(s => s.Length > 0)
            .ToArray();

        string candidate = segments.Length == 0
            ? Path.Combine(fullBase, "unnamed_file")
            : Path.Combine(new[] { fullBase }.Concat(segments).ToArray());

        string fullCandidate = Path.GetFullPath(candidate);
        // パストラバーサル最終防衛線: 必ず保存先ベースディレクトリ配下に収まることを検証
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
        return Path.Combine(rootDir.Trim(), safeSite, "YYYYMMDD_HHMMSS");
    }

    private static string SanitizeWindowsSegment(string segment, char[] invalidChars)
    {
        var chars = segment.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalidChars, chars[i]) >= 0) chars[i] = '_';
        }

        // Windows で問題になる末尾のドット・空白を除去
        string sanitized = new string(chars).TrimEnd(' ', '.');
        if (string.IsNullOrEmpty(sanitized)) sanitized = "_";

        // Windows 予約デバイス名 (CON, PRN, AUX, NUL, COM1..9, LPT1..9) を安全化（CON.tar.gz 等の複数ドットにも対応）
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
