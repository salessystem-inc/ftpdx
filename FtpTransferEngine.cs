using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

public record TransferResult(
    int Completed,
    int Skipped,
    int Failed,
    bool WasCanceled,
    bool AuthFailed,
    List<FailedTransferItem> Failures);

public class FtpTransferEngine : IAsyncDisposable
{
    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private const int MaxScanDepth = 64;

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

    private static AsyncFtpClient CreateClient(FtpConnectionInfo info)
    {
        var client = new AsyncFtpClient(info.Host, info.User, info.Password, info.Port);
        client.Config.ConnectTimeout = 10000;
        client.Config.ReadTimeout = 30000;
        client.Config.DataConnectionConnectTimeout = 10000;
        client.Config.DataConnectionReadTimeout = 30000;
        client.Config.RetryAttempts = 0; // 自前の指数バックオフ＋ジッター制御を使用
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
    /// 複数選択されたリモート対象（フォルダ・ファイル混在可）から、
    /// 指定フォルダ名（カンマ区切り複数指定可・空欄で全対象）配下を一括並列ダウンロードする。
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

        var filterSet = targetFolderNamesCsv
            .Split(new[] { ',', ';', '、' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool filterEnabled = filterSet.Count > 0;
        var jobs = new List<TransferJob>();
        var visitedDirs = new HashSet<string>(StringComparer.Ordinal);

        log(filterEnabled
            ? $"探索開始: 対象フォルダ名 [{string.Join(", ", filterSet)}] 配下をスキャン中..."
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

        // 重複パスを除外（親子フォルダが両方選択された場合の保護）
        var uniqueJobs = jobs
            .GroupBy(j => j.RemotePath, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();

        log($"探索完了: ダウンロード対象 {uniqueJobs.Count:N0} ファイル");
        return await ExecuteJobsAsync(uniqueJobs, maxConcurrency, skipSameSize, log, onProgress, ct);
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
                bool isMatch = insideTargetFolder || !filterEnabled || filterSet.Contains(item.Name);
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
                    log,
                    onScanProgress,
                    ct);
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
        Action<string> log,
        Action<int, int, int, int, long> onProgress,
        CancellationToken ct)
    {
        if (_connInfo == null) throw new InvalidOperationException("サーバーに接続してください。");

        var jobs = new List<TransferJob>();
        string cleanRemoteBase = NormalizeRemotePath(remoteBaseDir).TrimEnd('/');
        var enumOpts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true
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

        var uniqueJobs = jobs
            .GroupBy(j => j.RemotePath, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();

        log($"アップロード開始: {uniqueJobs.Count:N0} ファイル -> {remoteBaseDir}");
        return await ExecuteJobsAsync(uniqueJobs, maxConcurrency, skipSameSize: false, log, onProgress, ct);
    }

    public async Task<TransferResult> RetryJobsAsync(
        IEnumerable<TransferJob> jobsToRetry,
        int maxConcurrency,
        bool skipSameSize,
        Action<string> log,
        Action<int, int, int, int, long> onProgress,
        CancellationToken ct)
    {
        var list = jobsToRetry.ToList();
        log($"失敗ファイルの再試行を開始: {list.Count:N0} ファイル");
        return await ExecuteJobsAsync(list, maxConcurrency, skipSameSize, log, onProgress, ct);
    }

    private async Task<TransferResult> ExecuteJobsAsync(
        List<TransferJob> jobs,
        int maxConcurrency,
        bool skipSameSize,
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
        var failures = new ConcurrentBag<FailedTransferItem>();
        int workerCount = Math.Min(Math.Clamp(maxConcurrency, 1, 16), total);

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
                                string? parentDir = Path.GetDirectoryName(job.LocalPath);
                                if (!string.IsNullOrEmpty(parentDir)) Directory.CreateDirectory(parentDir);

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

        // 全ワーカーが初期接続に失敗した場合、または 530 認証停止時は未処理分をエラー記録
        if (!ct.IsCancellationRequested && (Volatile.Read(ref activeWorkers) == 0 || authFailed))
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
            WasCanceled: ct.IsCancellationRequested,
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
        string normalized = path.Trim().Replace('\\', '/');
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        while (normalized.Length > 1 && normalized.EndsWith('/'))
            normalized = normalized[..^1];
        return normalized;
    }

    private static string BuildSafeLocalPath(string localBaseDir, string remoteFullPath)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        var segments = remoteFullPath
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s is not ("." or ".."))
            .Select(s => SanitizeWindowsSegment(s, invalidChars))
            .Where(s => s.Length > 0)
            .ToArray();

        if (segments.Length == 0) return Path.Combine(localBaseDir, "unnamed_file");
        return Path.Combine(new[] { localBaseDir }.Concat(segments).ToArray());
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
