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
/// v1.5.0: Auto-Turbo が学習したサーバー (SiteKey) ごとの安全並列上限キャッシュ。
/// </summary>
public sealed class LearnedSiteConcurrencyCache
{
    private readonly ConcurrentDictionary<string, int> _caps = new(StringComparer.Ordinal);

    public bool TryGetLearnedCap(string? siteKey, out int cap)
    {
        cap = 0;
        if (string.IsNullOrWhiteSpace(siteKey)) return false;
        return _caps.TryGetValue(siteKey.Trim(), out cap) && cap >= 1;
    }

    public void RecordLearnedCap(string? siteKey, int safeCap)
    {
        if (string.IsNullOrWhiteSpace(siteKey) || safeCap < 1) return;
        string key = siteKey.Trim();
        _caps.AddOrUpdate(key, safeCap, (_, existing) => Math.Min(existing, safeCap));
    }

    public void Clear(string? siteKey = null)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) _caps.Clear();
        else _caps.TryRemove(siteKey.Trim(), out _);
    }
}

/// <summary>
/// v1.5.0 看板機能「自動最適並列（Auto-Turbo）」コントローラー。
/// ・5 並列（学習済み上限があればその範囲内）から開始し、エラーなく連続成功すれば段階的に高速化。
/// ・421 / 429 / 接続拒否を 1 回でも検知した瞬間にそのサーバーの安全上限を自動学習・固定化して減速。
/// </summary>
public sealed class AutoTurboConcurrencyController
{
    private readonly object _sync = new();
    private readonly Func<DateTime> _utcNowProvider;
    private readonly int _protocolMax;
    private readonly int _rampUpSuccessThreshold;
    private readonly int _rampUpStep;
    private readonly TimeSpan _minRampInterval;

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
    public int ProtocolMax => _protocolMax;

    public (bool Increased, int NewLimit) RecordSuccess()
    {
        lock (_sync)
        {
            _consecutiveSuccesses++;
            if (_hasLearnedCap || _currentLimit >= _effectiveCeiling) return (false, _currentLimit);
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
            int observed = activeWorkerCountHint.HasValue && activeWorkerCountHint.Value >= 1
                ? Math.Min(_currentLimit, activeWorkerCountHint.Value)
                : _currentLimit;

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

    public bool ShouldWorkerRetire(int workerIndex)
    {
        lock (_sync) return workerIndex >= _currentLimit;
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
