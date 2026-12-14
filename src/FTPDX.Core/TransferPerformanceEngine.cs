using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FluentFTP;
using FluentFTP.Exceptions;

namespace FTPDX;

/// <summary>
/// v1.5.0: プロトコル別の並列数上限・高並列警告閾値・接続制限エラー判定を一元管理するポリシー。
/// ・デフォルト並列数は 5 を維持。
/// ・FTP / FTPS / SFTP の最大並列数は 16（11 以上でサーバー接続制限・IP ブロック注意警告）。
/// ・HTTP 並列に強い Amazon S3 / WebDAV の最大並列数は 32（11 以上でレート制限注意警告）。
/// </summary>
public static class TransferConcurrencyPolicy
{
    public const int DefaultWorkers = 5;
    public const int AutoTurboInitialWorkers = 5;
    public const int HighConcurrencyWarningThreshold = 11;
    public const int MaxWorkersFtpAndSftp = 16;
    public const int MaxWorkersHttpCloud = 32;

    public static bool IsHttpHighConcurrencyProtocol(EncryptionOption encryption)
        => encryption.IsS3() || encryption.IsWebDav();

    public static int GetMaxWorkersForProtocol(EncryptionOption encryption)
        => IsHttpHighConcurrencyProtocol(encryption) ? MaxWorkersHttpCloud : MaxWorkersFtpAndSftp;

    public static int ClampWorkersForProtocol(int requestedWorkers, EncryptionOption encryption)
        => Math.Clamp(requestedWorkers <= 0 ? DefaultWorkers : requestedWorkers, 1, GetMaxWorkersForProtocol(encryption));

    public static bool ShouldWarnHighConcurrency(int workers, EncryptionOption encryption)
        => workers >= HighConcurrencyWarningThreshold;

    public static bool IsThrottleOrConnectionLimitError(Exception? ex)
    {
        Exception? cur = ex;
        while (cur != null)
        {
            if (cur is FtpCommandException ftpEx)
            {
                string code = (ftpEx.CompletionCode ?? "").Trim();
                if (code == "421") return true;
                if (ContainsRateLimitKeyword(ftpEx.Message)) return true;
            }
            if (cur is RemoteProtocolRejectionException rejEx)
            {
                string sc = (rejEx.StatusCode ?? "").Trim();
                if (sc is "421" or "429" or "503") return true;
                if (ContainsRateLimitKeyword(rejEx.Message)) return true;
            }
            if (cur is SocketException sockEx)
            {
                if (sockEx.SocketErrorCode is SocketError.ConnectionRefused or SocketError.ConnectionReset or SocketError.TooManyOpenSockets)
                    return true;
            }
            if (!string.IsNullOrWhiteSpace(cur.Message) && ContainsRateLimitKeyword(cur.Message))
            {
                return true;
            }
            cur = cur.InnerException;
        }
        return false;
    }

    private static bool ContainsRateLimitKeyword(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        string m = message.Trim();
        return m.Contains("421", StringComparison.Ordinal) ||
               m.Contains("too many connections", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("too many users", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("max connections", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maximum number of", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("slow down", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("slowdown", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("too many requests", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maxstartups", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("connection limit", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("service unavailable", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// v1.5.0 / P2-03 (v1.5.1): Auto-Turbo が学習したサーバー (SiteKey) ごとの安全並列上限キャッシュ。
/// 有効期限 (既定 30 分) 付きで保持し、一時的なサーバー負荷低下が永久に残ることを防止しつつ、
/// 有効期間内は確認済みのサーバー制限を超えない安全上限を次回転送へ引き継ぐ。
/// </summary>
public sealed class LearnedSiteConcurrencyCache
{
    public static readonly TimeSpan DefaultEntryTtl = TimeSpan.FromMinutes(30);

    private readonly record struct LearnedCapEntry(int Cap, DateTime LearnedAtUtc);
    private readonly ConcurrentDictionary<string, LearnedCapEntry> _caps = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl;
    private readonly Func<DateTime> _utcNowProvider;

    public LearnedSiteConcurrencyCache(TimeSpan? ttl = null, Func<DateTime>? utcNowProvider = null)
    {
        _ttl = ttl is { } t && t > TimeSpan.Zero ? t : DefaultEntryTtl;
        _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    public bool TryGetLearnedCap(string? siteKey, out int cap)
    {
        cap = 0;
        if (string.IsNullOrWhiteSpace(siteKey)) return false;
        string key = siteKey.Trim();
        if (!_caps.TryGetValue(key, out var entry) || entry.Cap < 1) return false;

        DateTime now = _utcNowProvider();
        if (now - entry.LearnedAtUtc > _ttl)
        {
            _caps.TryRemove(key, out _);
            return false;
        }
        cap = entry.Cap;
        return true;
    }

    public void RecordLearnedCap(string? siteKey, int safeCap)
    {
        if (string.IsNullOrWhiteSpace(siteKey) || safeCap < 1) return;
        string key = siteKey.Trim();
        DateTime now = _utcNowProvider();
        _caps.AddOrUpdate(
            key,
            _ => new LearnedCapEntry(safeCap, now),
            (_, existing) =>
            {
                if (now - existing.LearnedAtUtc > _ttl)
                {
                    return new LearnedCapEntry(safeCap, now);
                }
                return new LearnedCapEntry(Math.Min(existing.Cap, safeCap), now);
            });
    }

    public void Clear(string? siteKey = null)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) _caps.Clear();
        else _caps.TryRemove(siteKey.Trim(), out _);
    }
}

/// <summary>
/// v1.5.0 / P2-01 & P2-03 (v1.5.1) 看板機能「自動最適並列（Auto-Turbo）」コントローラー。
/// ・5 並列（学習済み上限が 5 未満ならその上限）から開始し、エラーなく連続成功すれば学習済み上限
///   （例: 12 並列）またはプロトコル最大（FTP/SFTP: 16、S3/WebDAV: 32）まで段階的に自動加速する。
/// ・421 / 429 / 503 / 接続制限を検知した瞬間に安全上限を自動学習して即時減速する。
/// ・縮退時はワーカー番号ではなく「現在稼働中の正常ワーカー集合 (_activeWorkerIds)」を基準に
///   超過分だけを原子的に退出させ、欠番発生時でも正常ワーカーが 0 になる事故を構造的に防止する。
/// </summary>
public sealed class AutoTurboConcurrencyController
{
    private readonly object _sync = new();
    private readonly Func<DateTime> _utcNowProvider;
    private readonly int _protocolMax;
    private readonly int _rampUpSuccessThreshold;
    private readonly int _rampUpStep;
    private readonly TimeSpan _minRampInterval;

    private readonly HashSet<int> _connectingWorkerIds = new();
    private readonly HashSet<int> _activeWorkerIds = new();

    private int _currentLimit;
    private int _effectiveCeiling;
    private int _consecutiveSuccesses;
    private bool _hasLearnedCap;
    private int _peakLimitReached;
    private int _throttleEvents;
    private DateTime _lastAdjustUtc;

    public AutoTurboConcurrencyController(
        EncryptionOption encryption,
        int totalJobs,
        int? learnedSiteCap = null,
        int? initialWorkersOverride = null,
        int? maxCeilingOverride = null,
        TimeSpan? minRampIntervalOverride = null,
        Func<DateTime>? utcNowProvider = null)
    {
        _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
        bool isHttpCloud = TransferConcurrencyPolicy.IsHttpHighConcurrencyProtocol(encryption);
        _protocolMax = maxCeilingOverride.HasValue
            ? Math.Clamp(maxCeilingOverride.Value, 1, TransferConcurrencyPolicy.GetMaxWorkersForProtocol(encryption))
            : TransferConcurrencyPolicy.GetMaxWorkersForProtocol(encryption);

        int jobBound = Math.Max(1, totalJobs);
        int ceiling = Math.Min(_protocolMax, jobBound);
        if (learnedSiteCap.HasValue && learnedSiteCap.Value >= 1)
        {
            ceiling = Math.Min(ceiling, learnedSiteCap.Value);
            _hasLearnedCap = true;
        }

        _effectiveCeiling = Math.Max(1, ceiling);
        int desiredStart = initialWorkersOverride.HasValue
            ? Math.Clamp(initialWorkersOverride.Value, 1, _effectiveCeiling)
            : Math.Min(TransferConcurrencyPolicy.AutoTurboInitialWorkers, _effectiveCeiling);

        _currentLimit = Math.Max(1, desiredStart);
        _peakLimitReached = _currentLimit;
        _rampUpSuccessThreshold = isHttpCloud ? 4 : 6;
        _rampUpStep = isHttpCloud ? 2 : 1;
        _minRampInterval = minRampIntervalOverride ?? TimeSpan.FromMilliseconds(400);
        _lastAdjustUtc = _utcNowProvider();
    }

    public int CurrentLimit { get { lock (_sync) return _currentLimit; } }
    public int EffectiveCeiling { get { lock (_sync) return _effectiveCeiling; } }
    public bool HasLearnedCap { get { lock (_sync) return _hasLearnedCap; } }
    public int PeakLimitReached { get { lock (_sync) return _peakLimitReached; } }
    public int ThrottleEvents { get { lock (_sync) return _throttleEvents; } }
    public int ActiveWorkerCount { get { lock (_sync) return _activeWorkerIds.Count; } }
    public int ConnectingWorkerCount { get { lock (_sync) return _connectingWorkerIds.Count; } }
    public int InFlightWorkerCount { get { lock (_sync) return _activeWorkerIds.Count + _connectingWorkerIds.Count; } }
    public int ProtocolMax => _protocolMax;

    /// <summary>
    /// P2-01 (v1.5.1): 初期接続スロットを原子確保する。現在の稼働＋接続試行数が上限以上なら false を返す。
    /// </summary>
    public bool TryBeginWorkerConnect(int workerId)
    {
        lock (_sync)
        {
            if (_activeWorkerIds.Count + _connectingWorkerIds.Count >= _currentLimit)
                return false;
            _connectingWorkerIds.Add(workerId);
            return true;
        }
    }

    public void MarkWorkerConnected(int workerId)
    {
        lock (_sync)
        {
            _connectingWorkerIds.Remove(workerId);
            _activeWorkerIds.Add(workerId);
        }
    }

    public void MarkWorkerExited(int workerId)
    {
        lock (_sync)
        {
            _connectingWorkerIds.Remove(workerId);
            _activeWorkerIds.Remove(workerId);
        }
    }

    /// <summary>
    /// P2-01 (v1.5.1): 接続試行中に上限縮小が起きた際、すでに他ワーカーが稼働中または上限超過ならリトライを即時打ち切るか判定する。
    /// </summary>
    public bool ShouldAbortConnectingWorker(int workerId)
    {
        lock (_sync)
        {
            int othersInFlight = _activeWorkerIds.Count + _connectingWorkerIds.Count - (_connectingWorkerIds.Contains(workerId) ? 1 : 0);
            return othersInFlight >= _currentLimit;
        }
    }

    /// <summary>
    /// P2-01 (v1.5.1): ワーカー番号ではなく「現在稼働中の正常ワーカー数」を基準に、超過分だけを原子的に 1 台ずつ退出させる。
    /// 稼働中ワーカー数が上限以下（または残り 1 台）なら絶対に退出させない。
    /// </summary>
    public bool TryRetireIfExcessWorker(int workerId)
    {
        lock (_sync)
        {
            if (!_activeWorkerIds.Contains(workerId)) return false;
            if (_activeWorkerIds.Count <= _currentLimit || _activeWorkerIds.Count <= 1) return false;
            _activeWorkerIds.Remove(workerId);
            return true;
        }
    }

    /// <summary>
    /// P2-01 (v1.5.1): 未処理ジョブが残っている間に不足しているワーカー数を返す（欠番・初期接続失敗からの補充にも対応）。
    /// </summary>
    public int ComputeWorkersToSpawn(int remainingPendingJobs)
    {
        lock (_sync)
        {
            if (remainingPendingJobs <= 0) return 0;
            int target = Math.Min(_currentLimit, remainingPendingJobs);
            int inFlight = _activeWorkerIds.Count + _connectingWorkerIds.Count;
            return Math.Max(0, target - inFlight);
        }
    }

    public (bool Increased, int NewLimit) RecordSuccess()
    {
        lock (_sync)
        {
            _consecutiveSuccesses++;
            // P2-03 (v1.5.1): 学習済み上限 (_effectiveCeiling) までは安全に自動加速を許可し、上限は絶対に超えない
            if (_currentLimit >= _effectiveCeiling) return (false, _currentLimit);
            if (_consecutiveSuccesses < _rampUpSuccessThreshold) return (false, _currentLimit);

            DateTime now = _utcNowProvider();
            if (now - _lastAdjustUtc < _minRampInterval) return (false, _currentLimit);

            int next = Math.Min(_effectiveCeiling, _currentLimit + _rampUpStep);
            if (next <= _currentLimit) return (false, _currentLimit);

            _currentLimit = next;
            if (_currentLimit > _peakLimitReached) _peakLimitReached = _currentLimit;
            _consecutiveSuccesses = 0;
            _lastAdjustUtc = now;
            return (true, _currentLimit);
        }
    }

    public (bool DecreasedOrLearned, int PreviousLimit, int NewSafeLimit) RecordThrottleOrConnectionLimit(int? activeWorkerCountHint = null)
    {
        lock (_sync)
        {
            _throttleEvents++;
            _consecutiveSuccesses = 0;
            int prev = _currentLimit;
            int tracked = _activeWorkerIds.Count > 0 ? _activeWorkerIds.Count : _currentLimit;
            int observed = activeWorkerCountHint.HasValue && activeWorkerCountHint.Value >= 1
                ? Math.Min(_currentLimit, activeWorkerCountHint.Value)
                : Math.Min(_currentLimit, tracked);

            int backoffStep = observed >= 10 ? 2 : 1;
            int newSafe = observed <= 1 ? 1 : Math.Max(1, observed - backoffStep);
            bool changed = !_hasLearnedCap || newSafe < _currentLimit || newSafe < _effectiveCeiling;

            _currentLimit = Math.Min(_currentLimit, newSafe);
            _effectiveCeiling = Math.Min(_effectiveCeiling, _currentLimit);
            _hasLearnedCap = true;
            _lastAdjustUtc = _utcNowProvider();
            return (changed, prev, _currentLimit);
        }
    }

    /// <summary>
    /// テスト可能なワーカープール結合協調コア (P2-01 / P2-02 結合検証用)。
    /// 一部のワーカー初期接続が失敗し、かつ並列上限が縮小されても、稼働中の正常ワーカーだけを上限数維持して
    /// 未処理ジョブを残さず完走することを保証する。
    /// </summary>
    internal static async Task<(int Completed, int MaxConcurrentActive, int SpawnedTotal)> RunElasticWorkerPoolCoreAsync<TJob>(
        IReadOnlyList<TJob> jobs,
        AutoTurboConcurrencyController controller,
        Func<int, CancellationToken, Task<bool>> connectWorkerAsync,
        Func<int, TJob, CancellationToken, Task<bool>> processJobAsync,
        CancellationToken ct,
        int maxReplacementSpawns = 8)
    {
        var queue = new ConcurrentQueue<TJob>(jobs);
        int remaining = jobs.Count;
        int completed = 0;
        int currentActive = 0;
        int maxConcurrentActive = 0;
        int nextWorkerId = 0;
        int replacementSpawns = 0;
        var poolLock = new object();
        var tasks = new List<Task>();

        void EnsureDesiredWorkersLocked(bool isReplacement = false)
        {
            int rem = Volatile.Read(ref remaining);
            int needed = controller.ComputeWorkersToSpawn(rem);
            for (int i = 0; i < needed; i++)
            {
                if (isReplacement)
                {
                    if (replacementSpawns >= maxReplacementSpawns) break;
                    replacementSpawns++;
                }
                int wid = nextWorkerId++;
                if (!controller.TryBeginWorkerConnect(wid)) break;
                tasks.Add(RunWorkerAsync(wid));
            }
        }

        async Task RunWorkerAsync(int wid)
        {
            bool connected = false;
            try
            {
                if (ct.IsCancellationRequested) return;
                connected = await connectWorkerAsync(wid, ct);
                if (!connected)
                {
                    controller.MarkWorkerExited(wid);
                    lock (poolLock) EnsureDesiredWorkersLocked(isReplacement: true);
                    return;
                }

                controller.MarkWorkerConnected(wid);
                int nowAct = Interlocked.Increment(ref currentActive);
                int prevMax;
                do
                {
                    prevMax = Volatile.Read(ref maxConcurrentActive);
                    if (nowAct <= prevMax) break;
                } while (Interlocked.CompareExchange(ref maxConcurrentActive, nowAct, prevMax) != prevMax);

                while (!ct.IsCancellationRequested)
                {
                    if (controller.TryRetireIfExcessWorker(wid))
                    {
                        break;
                    }
                    if (!queue.TryDequeue(out var job))
                    {
                        break;
                    }
                    bool ok = await processJobAsync(wid, job, ct);
                    Interlocked.Decrement(ref remaining);
                    if (ok)
                    {
                        Interlocked.Increment(ref completed);
                        var (increased, _) = controller.RecordSuccess();
                        if (increased)
                        {
                            lock (poolLock) EnsureDesiredWorkersLocked();
                        }
                    }
                }
            }
            finally
            {
                if (connected) Interlocked.Decrement(ref currentActive);
                controller.MarkWorkerExited(wid);
            }
        }

        lock (poolLock) EnsureDesiredWorkersLocked();
        while (true)
        {
            Task[] pending;
            lock (poolLock) pending = tasks.Where(t => !t.IsCompleted).ToArray();
            if (pending.Length == 0) break;
            await Task.WhenAll(pending);
        }

        return (Volatile.Read(ref completed), Volatile.Read(ref maxConcurrentActive), nextWorkerId);
    }
}

/// <summary>
/// v1.5.0: アップロードバッチ内の親ディレクトリ一覧キャッシュ＆新規フォルダ事前一括作成コンテキスト。
/// 既存ファイル・同名ディレクトリ・シンボリックリンク・大小文字衝突・可視性未確認ドットファイルはキャッシュ省略せず必ずライブ検証する。
/// </summary>
internal sealed class UploadBatchOptimizationContext
{
    internal sealed record CachedParentDirSnapshot(
        string DirectoryPath,
        bool DirectoryExists,
        bool HasDotVisibility,
        bool WasCreatedByBatch,
        Dictionary<string, FtpListItem> ExactEntries,
        HashSet<string> CaseInsensitiveNames);

    private readonly ConcurrentDictionary<string, CachedParentDirSnapshot> _dirCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _dirLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _ensuredDirs = new(StringComparer.Ordinal);

    private int _cacheNotFoundHits;
    private int _preCreatedDirCount;
    private int _skippedCreateDirCalls;
    private int _preScannedDirCount;

    public int CacheNotFoundHits => Volatile.Read(ref _cacheNotFoundHits);
    public int PreCreatedDirCount => Volatile.Read(ref _preCreatedDirCount);
    public int SkippedCreateDirCalls => Volatile.Read(ref _skippedCreateDirCalls);
    public int PreScannedDirCount => Volatile.Read(ref _preScannedDirCount);

    public bool IsDirectoryEnsured(string remoteDir)
    {
        string norm = FtpTransferEngine.NormalizeRemotePath(remoteDir);
        if (norm == "/") return true;
        return _ensuredDirs.ContainsKey(norm);
    }

    public void MarkDirectoryEnsured(string remoteDir, bool createdByBatch = false)
    {
        string norm = FtpTransferEngine.NormalizeRemotePath(remoteDir);
        if (norm == "/") return;
        _ensuredDirs[norm] = 1;
        if (createdByBatch)
        {
            Interlocked.Increment(ref _preCreatedDirCount);
            _dirCache[norm] = new CachedParentDirSnapshot(
                norm,
                DirectoryExists: true,
                HasDotVisibility: true,
                WasCreatedByBatch: true,
                ExactEntries: new Dictionary<string, FtpListItem>(StringComparer.Ordinal),
                CaseInsensitiveNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }
    }

    public void RecordSkippedCreateDirCall() => Interlocked.Increment(ref _skippedCreateDirCalls);

    public void InvalidateDirectory(string remoteDir)
    {
        string norm = FtpTransferEngine.NormalizeRemotePath(remoteDir);
        _ensuredDirs.TryRemove(norm, out _);
        _dirCache.TryRemove(norm, out _);
    }

    public void StoreExistingDirectoryListing(string remoteDir, IReadOnlyList<FtpListItem> items, bool hasDotVisibility)
    {
        string norm = FtpTransferEngine.NormalizeRemotePath(remoteDir);
        var exact = new Dictionary<string, FtpListItem>(StringComparer.Ordinal);
        var ci = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in items)
        {
            if (it == null || string.IsNullOrEmpty(it.Name) || it.Name is "." or "..") continue;
            if (!exact.ContainsKey(it.Name)) exact[it.Name] = it;
            ci.Add(it.Name);
        }
        _dirCache[norm] = new CachedParentDirSnapshot(norm, DirectoryExists: true, hasDotVisibility, WasCreatedByBatch: false, exact, ci);
        _ensuredDirs[norm] = 1;
        Interlocked.Increment(ref _preScannedDirCount);
    }

    public void StoreConfirmedAbsentDirectory(string remoteDir)
    {
        string norm = FtpTransferEngine.NormalizeRemotePath(remoteDir);
        if (norm == "/") return;
        _dirCache[norm] = new CachedParentDirSnapshot(
            norm,
            DirectoryExists: false,
            HasDotVisibility: true,
            WasCreatedByBatch: false,
            ExactEntries: new Dictionary<string, FtpListItem>(StringComparer.Ordinal),
            CaseInsensitiveNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Interlocked.Increment(ref _preScannedDirCount);
    }

    public bool TryGetCachedDirectory(string remoteDir, out CachedParentDirSnapshot snapshot)
        => _dirCache.TryGetValue(FtpTransferEngine.NormalizeRemotePath(remoteDir), out snapshot!);

    public bool TryGetGuaranteedNotFoundFromCache(string remotePath, bool isManagedInternalTempFile)
    {
        if (string.IsNullOrWhiteSpace(remotePath)) return false;
        string norm = FtpTransferEngine.NormalizeRemotePath(remotePath);
        if (norm == "/") return false;
        int slash = norm.LastIndexOf('/');
        string parentDir = slash > 0 ? norm[..slash] : "/";
        string leaf = norm[(slash + 1)..];
        if (string.IsNullOrEmpty(leaf)) return false;

        if (!_dirCache.TryGetValue(parentDir, out var snap)) return false;
        if (!snap.DirectoryExists || snap.WasCreatedByBatch)
        {
            Interlocked.Increment(ref _cacheNotFoundHits);
            return true;
        }
        if (snap.ExactEntries.ContainsKey(leaf) || snap.CaseInsensitiveNames.Contains(leaf)) return false;
        if (!isManagedInternalTempFile && leaf.StartsWith('.') && !snap.HasDotVisibility) return false;

        Interlocked.Increment(ref _cacheNotFoundHits);
        return true;
    }

    public static List<string> ExtractOrderedUniqueParentDirectories(IEnumerable<TransferJob> uploadJobs)
    {
        var dirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in uploadJobs)
        {
            if (job == null || !job.IsUpload || string.IsNullOrWhiteSpace(job.RemotePath)) continue;
            string norm = FtpTransferEngine.NormalizeRemotePath(job.RemotePath);
            int slash = norm.LastIndexOf('/');
            string parent = slash > 0 ? norm[..slash] : "/";
            while (parent.Length > 1)
            {
                if (!dirs.Add(parent)) break;
                int prev = parent.LastIndexOf('/');
                parent = prev > 0 ? parent[..prev] : "/";
            }
        }
        return dirs
            .OrderBy(d => d.Count(c => c == '/'))
            .ThenBy(d => d, StringComparer.Ordinal)
            .ToList();
    }

    public static List<string> ExtractDirectParentDirectories(IEnumerable<TransferJob> uploadJobs)
    {
        var dirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in uploadJobs)
        {
            if (job == null || !job.IsUpload || string.IsNullOrWhiteSpace(job.RemotePath)) continue;
            string norm = FtpTransferEngine.NormalizeRemotePath(job.RemotePath);
            int slash = norm.LastIndexOf('/');
            string parent = slash > 0 ? norm[..slash] : "/";
            dirs.Add(parent);
        }
        return dirs
            .OrderBy(d => d.Count(c => c == '/'))
            .ThenBy(d => d, StringComparer.Ordinal)
            .ToList();
    }

    public async Task PreScanParentDirectoriesCoreAsync(
        IReadOnlyList<string> orderedDirs,
        Func<string, CancellationToken, Task<(bool Exists, bool ConfirmedAbsent, FtpListItem[] Items, bool HasDotVisibility)>> probeDirectoryAsync,
        CancellationToken ct)
    {
        foreach (string dir in orderedDirs)
        {
            ct.ThrowIfCancellationRequested();
            string norm = FtpTransferEngine.NormalizeRemotePath(dir);
            if (_dirCache.ContainsKey(norm)) continue;

            if (norm != "/")
            {
                int slash = norm.LastIndexOf('/');
                string grandParent = slash > 0 ? norm[..slash] : "/";
                string dirLeaf = norm[(slash + 1)..];
                if (_dirCache.TryGetValue(grandParent, out var gpSnap))
                {
                    if (!gpSnap.DirectoryExists)
                    {
                        StoreConfirmedAbsentDirectory(norm);
                        continue;
                    }
                    if (!gpSnap.ExactEntries.ContainsKey(dirLeaf) &&
                        !gpSnap.CaseInsensitiveNames.Contains(dirLeaf) &&
                        (!dirLeaf.StartsWith('.') || gpSnap.HasDotVisibility))
                    {
                        StoreConfirmedAbsentDirectory(norm);
                        continue;
                    }
                    if (gpSnap.ExactEntries.TryGetValue(dirLeaf, out var existingEntry) &&
                        existingEntry.Type != FtpObjectType.Directory)
                    {
                        continue;
                    }
                }
            }

            var sem = _dirLocks.GetOrAdd(norm, _ => new SemaphoreSlim(1, 1));
            await sem.WaitAsync(ct);
            try
            {
                if (_dirCache.ContainsKey(norm)) continue;
                var (exists, confirmedAbsent, items, hasDotVisibility) = await probeDirectoryAsync(norm, ct);
                if (exists) StoreExistingDirectoryListing(norm, items, hasDotVisibility);
                else if (confirmedAbsent) StoreConfirmedAbsentDirectory(norm);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            finally { sem.Release(); }
        }
    }

    public async Task<int> PreCreateMissingDirectoriesCoreAsync(
        IReadOnlyList<string> orderedNonRootDirs,
        Func<string, CancellationToken, Task<bool>> createDirectoryAsync,
        CancellationToken ct)
    {
        int created = 0;
        foreach (string dir in orderedNonRootDirs)
        {
            ct.ThrowIfCancellationRequested();
            string norm = FtpTransferEngine.NormalizeRemotePath(dir);
            if (norm == "/" || IsDirectoryEnsured(norm)) continue;

            if (_dirCache.TryGetValue(norm, out var snap) && !snap.DirectoryExists)
            {
                try
                {
                    bool newlyCreated = await createDirectoryAsync(norm, ct);
                    MarkDirectoryEnsured(norm, createdByBatch: newlyCreated);
                    if (newlyCreated) created++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }
        }
        return created;
    }
}
