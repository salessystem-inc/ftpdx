using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentFTP;

namespace FTPDX;

/// <summary>
/// v2.4.0 (Auto-Command 2.0): 単一プロトコル往復 (MLST / SFTP LSTAT / WebDAV PROPFIND / S3 HEAD) で
/// 存在・種別・サイズ・更新日時・任意の SHA-256 を一括取得した統合プローブ結果。
/// </summary>
public sealed record RemoteFileMetadataProbe(
    RemoteFileExistence Existence,
    long Size,
    RemoteMetadataProbeStatus SizeStatus,
    DateTime ModifiedUtc,
    RemoteMetadataProbeStatus ModifiedStatus,
    string? Sha256 = null,
    RemoteMetadataProbeStatus Sha256Status = RemoteMetadataProbeStatus.Unknown,
    bool FromSingleAtomicCommand = false)
{
    public bool HasReliableSize => SizeStatus == RemoteMetadataProbeStatus.Succeeded && Size >= 0;
    public bool HasReliableModifiedUtc => ModifiedStatus == RemoteMetadataProbeStatus.Succeeded && ModifiedUtc > DateTime.MinValue;
}

/// <summary>
/// v2.4.0 (Auto-Command 2.0): サーバー対応機能の種別。
/// </summary>
public enum ProtocolCapabilityKind
{
    Mlsd = 0,
    Mlst = 1,
    Size = 2,
    Mdtm = 3,
    RfcHashSha256 = 4,
    XSha256 = 5,
    Rest = 6,
    ModeZ = 7,
    WebDavPropfind = 8,
    S3HeadObject = 9
}

public enum CapabilitySupportState
{
    Unknown = 0,
    Supported = 1,
    ConfirmedUnsupported = 2
}

/// <summary>
/// v2.4.0 (Auto-Command 2.0): 接続先 (SiteKey) および接続世代 (ConnectionGeneration) 単位のサーバー機能レジストリ。
/// 550 (ファイル不在・権限不足) や一時障害 (4xx) を絶対に「コマンド非対応」と誤認しない。
/// </summary>
public sealed class SiteCapabilityRegistry
{
    private readonly ConcurrentDictionary<(string SiteKey, long Generation, ProtocolCapabilityKind Kind), CapabilitySupportState> _states = new();

    public CapabilitySupportState GetState(string siteKey, long connectionGeneration, ProtocolCapabilityKind kind)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return CapabilitySupportState.Unknown;
        return _states.TryGetValue((siteKey, connectionGeneration, kind), out var st) ? st : CapabilitySupportState.Unknown;
    }

    public bool IsConfirmedUnsupported(string siteKey, long connectionGeneration, ProtocolCapabilityKind kind)
        => GetState(siteKey, connectionGeneration, kind) == CapabilitySupportState.ConfirmedUnsupported;

    public void MarkSupported(string siteKey, long connectionGeneration, ProtocolCapabilityKind kind)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return;
        _states[(siteKey, connectionGeneration, kind)] = CapabilitySupportState.Supported;
    }

    public void MarkConfirmedUnsupported(string siteKey, long connectionGeneration, ProtocolCapabilityKind kind)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return;
        _states[(siteKey, connectionGeneration, kind)] = CapabilitySupportState.ConfirmedUnsupported;
    }

    public void ClearForSite(string siteKey)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return;
        foreach (var k in _states.Keys)
        {
            if (string.Equals(k.SiteKey, siteKey, StringComparison.Ordinal))
            {
                _states.TryRemove(k, out _);
            }
        }
    }

    public void ClearAll() => _states.Clear();

    /// <summary>
    /// FTP 応答コードとメッセージから、コマンド自体が非対応か否かを厳格に判定する。
    /// ・550 (ファイル不在・権限不足・パス固有エラー) や 4xx 一時障害は絶対に ConfirmedUnsupported とみなさない。
    /// ・500 / 502 / 504 かつ非対応・未知コマンドを示す応答のみ ConfirmedUnsupported と判定する。
    /// </summary>
    public static CapabilitySupportState ClassifyFtpCommandReplyForCapability(string? replyCode, string? replyMessage)
    {
        string code = (replyCode ?? "").Trim();
        string msg = (replyMessage ?? "").Trim();
        if (code.Length == 3 && code[0] == '2')
        {
            return CapabilitySupportState.Supported;
        }
        if (code is "500" or "502")
        {
            return CapabilitySupportState.ConfirmedUnsupported;
        }
        if (code == "504")
        {
            if (msg.Contains("not implemented", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("not supported", StringComparison.OrdinalIgnoreCase))
            {
                return CapabilitySupportState.ConfirmedUnsupported;
            }
        }
        if (code == "501" &&
            (msg.Contains("not understood", StringComparison.OrdinalIgnoreCase) ||
             msg.Contains("unknown command", StringComparison.OrdinalIgnoreCase) ||
             msg.Contains("unrecognized command", StringComparison.OrdinalIgnoreCase)))
        {
            return CapabilitySupportState.ConfirmedUnsupported;
        }
        return CapabilitySupportState.Unknown;
    }
}

/// <summary>
/// v2.4.0 (Auto-Command 2.0): 複数ワーカーの同一問い合わせを安全に統合する Single-Flight コアレッサ。
/// ・1 ワーカーのキャンセルが他の待機ワーカーを巻き込まない（全待機者がキャンセルされた場合のみ内部実行をキャンセル）。
/// ・失敗・例外はキャッシュせず即座に実行中マップから除去する。
/// ・進行中に InvalidateKey が呼ばれた場合は世代不一致としてマークし、古い結果のキャッシュ格納を抑止する。
/// </summary>
public sealed class SingleFlightCoalescer<TKey, TValue> where TKey : notnull
{
    private sealed class InFlightEntry
    {
        public readonly TaskCompletionSource<TValue> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource SharedCts = new();
        public readonly long StartMutationVersion;
        public int ActiveWaiters;
        public bool Completed;

        public InFlightEntry(long startMutationVersion)
        {
            StartMutationVersion = startMutationVersion;
            ActiveWaiters = 1;
        }
    }

    private readonly object _sync = new();
    private readonly Dictionary<TKey, InFlightEntry> _inFlight;
    private readonly Dictionary<TKey, long> _mutationVersions;

    public SingleFlightCoalescer(IEqualityComparer<TKey>? comparer = null)
    {
        _inFlight = new Dictionary<TKey, InFlightEntry>(comparer);
        _mutationVersions = new Dictionary<TKey, long>(comparer);
    }

    public long GetMutationVersion(TKey key)
    {
        lock (_sync)
        {
            return _mutationVersions.TryGetValue(key, out long v) ? v : 0;
        }
    }

    public void InvalidateKey(TKey key)
    {
        lock (_sync)
        {
            _mutationVersions[key] = (_mutationVersions.TryGetValue(key, out long cur) ? cur : 0) + 1;
            _inFlight.Remove(key);
        }
    }

    public void ClearAll()
    {
        lock (_sync)
        {
            _inFlight.Clear();
            _mutationVersions.Clear();
        }
    }

    public async Task<(TValue Value, bool WasCoalesced, bool IsStillFresh)> ExecuteAsync(
        TKey key,
        Func<CancellationToken, Task<TValue>> factoryAsync,
        CancellationToken callerCt)
    {
        callerCt.ThrowIfCancellationRequested();
        InFlightEntry entry;
        bool isLeader;
        lock (_sync)
        {
            long curVer = _mutationVersions.TryGetValue(key, out long v) ? v : 0;
            if (_inFlight.TryGetValue(key, out var existing) && !existing.Completed && existing.StartMutationVersion == curVer)
            {
                entry = existing;
                entry.ActiveWaiters++;
                isLeader = false;
            }
            else
            {
                entry = new InFlightEntry(curVer);
                _inFlight[key] = entry;
                isLeader = true;
            }
        }

        if (isLeader)
        {
            _ = RunLeaderAsync(key, entry, factoryAsync);
        }

        using var reg = callerCt.Register(() =>
        {
            bool cancelShared = false;
            lock (_sync)
            {
                if (!entry.Completed)
                {
                    entry.ActiveWaiters--;
                    if (entry.ActiveWaiters <= 0)
                    {
                        cancelShared = true;
                        if (_inFlight.TryGetValue(key, out var cur) && ReferenceEquals(cur, entry))
                        {
                            _inFlight.Remove(key);
                        }
                    }
                }
            }
            if (cancelShared)
            {
                try { entry.SharedCts.Cancel(); } catch { }
            }
        });

        TValue result = await entry.Tcs.Task.WaitAsync(callerCt).ConfigureAwait(false);
        bool fresh;
        lock (_sync)
        {
            long nowVer = _mutationVersions.TryGetValue(key, out long v) ? v : 0;
            fresh = nowVer == entry.StartMutationVersion;
        }
        return (result, !isLeader, fresh);
    }

    private async Task RunLeaderAsync(TKey key, InFlightEntry entry, Func<CancellationToken, Task<TValue>> factoryAsync)
    {
        try
        {
            TValue val = await factoryAsync(entry.SharedCts.Token).ConfigureAwait(false);
            lock (_sync)
            {
                entry.Completed = true;
                if (_inFlight.TryGetValue(key, out var cur) && ReferenceEquals(cur, entry))
                {
                    _inFlight.Remove(key);
                }
            }
            entry.Tcs.TrySetResult(val);
        }
        catch (OperationCanceledException oce)
        {
            lock (_sync)
            {
                entry.Completed = true;
                if (_inFlight.TryGetValue(key, out var cur) && ReferenceEquals(cur, entry))
                {
                    _inFlight.Remove(key);
                }
            }
            entry.Tcs.TrySetCanceled(oce.CancellationToken);
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                entry.Completed = true;
                if (_inFlight.TryGetValue(key, out var cur) && ReferenceEquals(cur, entry))
                {
                    _inFlight.Remove(key);
                }
            }
            entry.Tcs.TrySetException(ex);
        }
        finally
        {
            entry.SharedCts.Dispose();
        }
    }
}

/// <summary>
/// v2.4.0 (Auto-Command 2.0): 厳密スコープ分離・有界容量 LRU 付きの Smart Metadata Cache。
/// ・ホスト・ポート・アカウント・プロトコル・ResourceKey・SiteKey・接続世代・WebDAVベースパス・S3バケット・リモートパスで完全分離。
/// ・最大ディレクトリ数および最大総エントリ数に上限を設け、数十万ファイル処理時でもメモリ無制限増加を防止する。
/// ・アップロード・削除・リネーム・フォルダ作成/削除・バックアップ・復旧・切断・再接続・失敗・不整合・再読込で即座に無効化する。
/// </summary>
public sealed class BoundedSmartMetadataCache
{
    public const int DefaultMaxDirectories = 4096;
    public const int DefaultMaxTotalEntries = 100_000;

    public sealed record ScopeIdentity(
        string Host,
        int Port,
        string Account,
        EncryptionOption Protocol,
        string ResourceKey,
        string SiteKey,
        long ConnectionGeneration,
        string WebDavBasePath,
        string S3Bucket)
    {
        public static ScopeIdentity FromConnection(FtpConnectionInfo info, long connectionGeneration)
            => new(
                Host: (info.Host ?? "").Trim().ToLowerInvariant(),
                Port: info.Port,
                Account: info.User ?? "",
                Protocol: info.Encryption,
                ResourceKey: FtpTransferEngine.BuildResourceKey(info),
                SiteKey: FtpTransferEngine.BuildSiteKey(info),
                ConnectionGeneration: connectionGeneration,
                WebDavBasePath: info.Encryption.IsWebDav() ? WebDavRemoteStorageClient.NormalizeWebDavBasePath(info.WebDavBasePath) : "",
                S3Bucket: info.Encryption.IsS3() ? (info.S3Bucket ?? "").Trim().Trim('/') : "");
    }

    public sealed record CachedFileMetadata(
        string Name,
        FtpObjectType Type,
        long Size,
        DateTime ModifiedUtc,
        bool HasReliableSize,
        bool HasReliableModifiedUtc,
        bool FromStructuredListing);

    public sealed record CachedDirectorySnapshot(
        ScopeIdentity Scope,
        string DirectoryPath,
        bool DirectoryExists,
        bool HasDotVisibility,
        bool WasCreatedByBatch,
        bool FromStructuredListing,
        DateTime CapturedAtUtc,
        IReadOnlyDictionary<string, CachedFileMetadata> ExactEntries,
        IReadOnlySet<string> CaseInsensitiveNames);

    private sealed class LruNodeValue
    {
        public readonly (ScopeIdentity Scope, string DirectoryPath) Key;
        public CachedDirectorySnapshot Snapshot;
        public int EntryWeight;

        public LruNodeValue((ScopeIdentity Scope, string DirectoryPath) key, CachedDirectorySnapshot snapshot, int entryWeight)
        {
            Key = key;
            Snapshot = snapshot;
            EntryWeight = entryWeight;
        }
    }

    private readonly object _sync = new();
    private readonly int _maxDirectories;
    private readonly int _maxTotalEntries;
    private readonly Dictionary<(ScopeIdentity Scope, string DirectoryPath), LinkedListNode<LruNodeValue>> _map = new();
    private readonly LinkedList<LruNodeValue> _lru = new();
    private int _currentTotalEntries;
    private long _hits;
    private long _misses;
    private long _invalidations;
    private long _evictions;

    public BoundedSmartMetadataCache(int maxDirectories = DefaultMaxDirectories, int maxTotalEntries = DefaultMaxTotalEntries)
    {
        _maxDirectories = Math.Max(1, maxDirectories);
        _maxTotalEntries = Math.Max(16, maxTotalEntries);
    }

    public int DirectoryCount { get { lock (_sync) return _map.Count; } }
    public int TotalCachedEntries { get { lock (_sync) return _currentTotalEntries; } }
    public long HitCount => Volatile.Read(ref _hits);
    public long MissCount => Volatile.Read(ref _misses);
    public long InvalidationCount => Volatile.Read(ref _invalidations);
    public long EvictionCount => Volatile.Read(ref _evictions);

    public void StoreDirectoryListing(
        ScopeIdentity scope,
        string directoryPath,
        IReadOnlyList<FtpListItem> items,
        bool hasDotVisibility,
        bool fromStructuredListing,
        bool wasCreatedByBatch = false,
        bool directoryExists = true)
    {
        string normDir = FtpTransferEngine.NormalizeRemotePath(directoryPath);
        var exact = new Dictionary<string, CachedFileMetadata>(StringComparer.Ordinal);
        var ci = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (items != null)
        {
            foreach (var it in items)
            {
                if (it == null || string.IsNullOrEmpty(it.Name) || it.Name is "." or "..") continue;
                bool reliableSize = it.Type == FtpObjectType.File && it.Size >= 0;
                DateTime modUtc = it.Modified > DateTime.MinValue
                    ? (it.Modified.Kind == DateTimeKind.Utc ? it.Modified : it.Modified.ToUniversalTime())
                    : DateTime.MinValue;
                bool reliableMod = modUtc > DateTime.MinValue && fromStructuredListing;
                if (!exact.ContainsKey(it.Name))
                {
                    exact[it.Name] = new CachedFileMetadata(
                        it.Name,
                        it.Type,
                        reliableSize ? it.Size : -1L,
                        modUtc,
                        reliableSize,
                        reliableMod,
                        fromStructuredListing);
                }
                ci.Add(it.Name);
            }
        }

        var snap = new CachedDirectorySnapshot(
            scope, normDir, directoryExists, hasDotVisibility, wasCreatedByBatch,
            fromStructuredListing, DateTime.UtcNow, exact, ci);

        int weight = Math.Max(1, exact.Count);
        var key = (scope, normDir);
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _currentTotalEntries -= existing.Value.EntryWeight;
                existing.Value.Snapshot = snap;
                existing.Value.EntryWeight = weight;
                _currentTotalEntries += weight;
                _lru.Remove(existing);
                _lru.AddFirst(existing);
            }
            else
            {
                var node = new LinkedListNode<LruNodeValue>(new LruNodeValue(key, snap, weight));
                _map[key] = node;
                _lru.AddFirst(node);
                _currentTotalEntries += weight;
            }
            EnforceBoundsLocked();
        }
    }

    public bool TryGetDirectory(ScopeIdentity scope, string directoryPath, out CachedDirectorySnapshot? snapshot)
    {
        string normDir = FtpTransferEngine.NormalizeRemotePath(directoryPath);
        var key = (scope, normDir);
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                snapshot = node.Value.Snapshot;
                Interlocked.Increment(ref _hits);
                return true;
            }
        }
        snapshot = null;
        Interlocked.Increment(ref _misses);
        return false;
    }

    public bool TryLookupFile(
        ScopeIdentity scope,
        string remotePath,
        bool isManagedInternalTempFile,
        out CachedFileMetadata? entry,
        out bool confirmedNotFound,
        out bool confirmedDirectoryConflict)
    {
        entry = null;
        confirmedNotFound = false;
        confirmedDirectoryConflict = false;
        if (string.IsNullOrWhiteSpace(remotePath)) return false;
        string norm = FtpTransferEngine.NormalizeRemotePath(remotePath);
        if (norm == "/") return false;
        int slash = norm.LastIndexOf('/');
        string parentDir = slash > 0 ? norm[..slash] : "/";
        string leaf = norm[(slash + 1)..];
        if (string.IsNullOrEmpty(leaf)) return false;

        if (!TryGetDirectory(scope, parentDir, out var snap) || snap == null)
        {
            return false;
        }

        if (!snap.DirectoryExists || snap.WasCreatedByBatch)
        {
            confirmedNotFound = true;
            return true;
        }

        if (snap.ExactEntries.TryGetValue(leaf, out var found))
        {
            entry = found;
            confirmedDirectoryConflict = found.Type == FtpObjectType.Directory;
            return true;
        }

        if (snap.CaseInsensitiveNames.Contains(leaf))
        {
            return false;
        }

        if (!isManagedInternalTempFile && leaf.StartsWith('.') && !snap.HasDotVisibility)
        {
            return false;
        }

        confirmedNotFound = true;
        return true;
    }

    public void InvalidateDirectory(ScopeIdentity scope, string directoryPath)
    {
        string normDir = FtpTransferEngine.NormalizeRemotePath(directoryPath);
        var key = (scope, normDir);
        lock (_sync)
        {
            if (_map.Remove(key, out var node))
            {
                _currentTotalEntries -= node.Value.EntryWeight;
                _lru.Remove(node);
                Interlocked.Increment(ref _invalidations);
            }
        }
    }

    public void InvalidatePath(ScopeIdentity scope, string remotePath)
    {
        if (string.IsNullOrWhiteSpace(remotePath)) return;
        string norm = FtpTransferEngine.NormalizeRemotePath(remotePath);
        InvalidateDirectory(scope, norm);
        int slash = norm.LastIndexOf('/');
        string parent = slash > 0 ? norm[..slash] : "/";
        InvalidateDirectory(scope, parent);
    }

    public void InvalidateScopeGeneration(string siteKey, long connectionGeneration)
    {
        lock (_sync)
        {
            var toRemove = _map.Keys
                .Where(k => string.Equals(k.Scope.SiteKey, siteKey, StringComparison.Ordinal) &&
                            k.Scope.ConnectionGeneration == connectionGeneration)
                .ToList();
            foreach (var k in toRemove)
            {
                if (_map.Remove(k, out var node))
                {
                    _currentTotalEntries -= node.Value.EntryWeight;
                    _lru.Remove(node);
                    Interlocked.Increment(ref _invalidations);
                }
            }
        }
    }

    public void InvalidateSite(string siteKey)
    {
        lock (_sync)
        {
            var toRemove = _map.Keys
                .Where(k => string.Equals(k.Scope.SiteKey, siteKey, StringComparison.Ordinal))
                .ToList();
            foreach (var k in toRemove)
            {
                if (_map.Remove(k, out var node))
                {
                    _currentTotalEntries -= node.Value.EntryWeight;
                    _lru.Remove(node);
                    Interlocked.Increment(ref _invalidations);
                }
            }
        }
    }

    public void ClearAll()
    {
        lock (_sync)
        {
            int removed = _map.Count;
            _map.Clear();
            _lru.Clear();
            _currentTotalEntries = 0;
            if (removed > 0) Interlocked.Add(ref _invalidations, removed);
        }
    }

    private void EnforceBoundsLocked()
    {
        while ((_map.Count > _maxDirectories || _currentTotalEntries > _maxTotalEntries) && _lru.Count > 1)
        {
            var tail = _lru.Last;
            if (tail == null) break;
            _lru.RemoveLast();
            if (_map.Remove(tail.Value.Key))
            {
                _currentTotalEntries -= tail.Value.EntryWeight;
                Interlocked.Increment(ref _evictions);
            }
        }
    }
}

/// <summary>
/// v2.4.0 (Auto-Command 2.0): 通信環境 (RTT・ファイル密度・対応機能・失敗率) に応じた自動最適化方針。
/// </summary>
public sealed record AdaptiveCommandDecision(
    bool Enabled,
    bool PreferDirectoryListingPreScan,
    bool EnableSingleFlightCoalescing,
    bool EnablePreSwapAtomicProbeDeduplication,
    bool EnableCapabilitySkipping,
    bool EnableDownloadMetadataCaching,
    string StrategySummary)
{
    public static AdaptiveCommandDecision Disabled { get; } = new(
        Enabled: false,
        PreferDirectoryListingPreScan: false,
        EnableSingleFlightCoalescing: false,
        EnablePreSwapAtomicProbeDeduplication: false,
        EnableCapabilitySkipping: false,
        EnableDownloadMetadataCaching: false,
        StrategySummary: "Disabled (v2.3 legacy command path)");
}

public static class AdaptiveCommandPolicy
{
    public static AdaptiveCommandDecision Evaluate(
        bool enabled,
        EncryptionOption protocol,
        int totalJobs,
        int uniqueParentDirectoryCount,
        double? measuredRttMs,
        bool serverSupportsStructuredListing,
        double recentFailureRate = 0.0,
        int estimatedAverageDirectorySize = 0)
    {
        if (!enabled) return AdaptiveCommandDecision.Disabled;

        int safeDirs = Math.Max(1, uniqueParentDirectoryCount);
        double filesPerDir = totalJobs / (double)safeDirs;
        double rtt = measuredRttMs ?? 20.0;
        bool highLatency = rtt >= 25.0;
        bool veryLargeSparseDir = estimatedAverageDirectorySize >= 5000 && filesPerDir < 4.0;

        bool preferPreScan = !protocol.IsS3() &&
                             totalJobs > 1 &&
                             !veryLargeSparseDir &&
                             (filesPerDir >= 1.5 || (highLatency && serverSupportsStructuredListing && filesPerDir >= 1.1));

        bool allowDownloadMetaCache = recentFailureRate < 0.25;

        string summary = preferPreScan
            ? (highLatency ? "HighLatency-BatchListing+SingleFlight+AtomicPreSwap" : "BatchListing+SingleFlight+AtomicPreSwap")
            : "TargetedProbe+SingleFlight+AtomicPreSwap";

        return new AdaptiveCommandDecision(
            Enabled: true,
            PreferDirectoryListingPreScan: preferPreScan,
            EnableSingleFlightCoalescing: true,
            EnablePreSwapAtomicProbeDeduplication: true,
            EnableCapabilitySkipping: true,
            EnableDownloadMetadataCaching: allowDownloadMetaCache,
            StrategySummary: summary);
    }
}

public sealed record AutoCommand2WireCommandStat(
    string Command,
    int Count,
    TimeSpan TotalWaitDuration,
    int SuccessCount,
    int Transient4xxCount,
    int Permanent5xxCount)
{
    public double AverageWaitMs => Count > 0 ? TotalWaitDuration.TotalMilliseconds / Count : 0.0;
}

/// <summary>
/// v2.4.0 (Auto-Command 2.0): 実測値のみを記録する構造化診断スナップショット。
/// </summary>
public sealed record AutoCommand2Diagnostics(
    bool Enabled,
    string AdaptiveStrategy,
    int DeduplicatedCommands,
    int CoalescedQueries,
    int MetadataCacheHits,
    int MetadataCacheMisses,
    int MetadataCacheInvalidations,
    int MetadataCacheEvictions,
    int UnsupportedCommandSkips,
    int ConnectionReuses,
    int FallbackCount,
    int MandatoryFreshSafetyChecks,
    IReadOnlyDictionary<string, int> FallbackReasons,
    IReadOnlyDictionary<string, AutoCommand2WireCommandStat> WireCommandBreakdown,
    IReadOnlyDictionary<string, int> Wire5xxByCommandAndCode)
{
    public double? CacheHitRatePercent
    {
        get
        {
            int total = MetadataCacheHits + MetadataCacheMisses;
            return total > 0 ? (MetadataCacheHits * 100.0) / total : null;
        }
    }

    public int TotalMeasuredWireCommands => WireCommandBreakdown.Values.Sum(x => x.Count);
}

/// <summary>
/// v2.4.0 (Auto-Command 2.0): セッション・転送バッチ横断の統合最適化コンテキスト。
/// 既存 UploadBatchOptimizationContext と重複させず、単一の共通基盤として機能する。
/// </summary>
public sealed class AutoCommand2SessionContext
{
    private readonly ConcurrentDictionary<string, long[]> _wireCmdStats = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _wire5xxBreakdown = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _fallbackReasons = new(StringComparer.Ordinal);

    private int _deduplicatedCommands;
    private int _coalescedQueries;
    private int _unsupportedCommandSkips;
    private int _connectionReuses;
    private int _fallbackCount;
    private int _mandatoryFreshSafetyChecks;

    public bool Enabled { get; }
    public BoundedSmartMetadataCache.ScopeIdentity Scope { get; }
    public BoundedSmartMetadataCache MetadataCache { get; }
    public SiteCapabilityRegistry Capabilities { get; }
    public SingleFlightCoalescer<string, FtpListItem[]> ListingCoalescer { get; } = new(StringComparer.Ordinal);
    public SingleFlightCoalescer<string, bool> DirectoryEnsureCoalescer { get; } = new(StringComparer.Ordinal);
    public SingleFlightCoalescer<string, RemoteFileMetadataProbe> MetadataProbeCoalescer { get; } = new(StringComparer.Ordinal);
    public AdaptiveCommandDecision Decision { get; private set; }

    public AutoCommand2SessionContext(
        bool enabled,
        FtpConnectionInfo connInfo,
        long connectionGeneration,
        SiteCapabilityRegistry? sharedCapabilities = null,
        BoundedSmartMetadataCache? sharedCache = null,
        AdaptiveCommandDecision? initialDecision = null)
    {
        Enabled = enabled;
        Scope = BoundedSmartMetadataCache.ScopeIdentity.FromConnection(connInfo, connectionGeneration);
        Capabilities = sharedCapabilities ?? new SiteCapabilityRegistry();
        MetadataCache = sharedCache ?? new BoundedSmartMetadataCache();
        Decision = initialDecision ?? (enabled
            ? AdaptiveCommandPolicy.Evaluate(true, connInfo.Encryption, 1, 1, null, true)
            : AdaptiveCommandDecision.Disabled);
    }

    public void UpdateAdaptiveDecision(AdaptiveCommandDecision decision)
        => Decision = decision;

    public void RecordDeduplicatedCommand(int count = 1)
    {
        if (count > 0) Interlocked.Add(ref _deduplicatedCommands, count);
    }

    public void RecordCoalescedQuery(int count = 1)
    {
        if (count > 0) Interlocked.Add(ref _coalescedQueries, count);
    }

    public void RecordUnsupportedCommandSkip(int count = 1)
    {
        if (count > 0) Interlocked.Add(ref _unsupportedCommandSkips, count);
    }

    public void RecordConnectionReuse(int count = 1)
    {
        if (count > 0) Interlocked.Add(ref _connectionReuses, count);
    }

    public void RecordFallback(string reason)
    {
        Interlocked.Increment(ref _fallbackCount);
        string key = string.IsNullOrWhiteSpace(reason) ? "unspecified" : reason.Trim();
        _fallbackReasons.AddOrUpdate(key, 1, (_, prev) => prev + 1);
    }

    public void RecordMandatoryFreshSafetyCheck(int count = 1)
    {
        if (count > 0) Interlocked.Add(ref _mandatoryFreshSafetyChecks, count);
    }

    public void RecordWireCommandDetail(string commandVerb, int replyCode, TimeSpan elapsed)
    {
        if (string.IsNullOrWhiteSpace(commandVerb)) return;
        string verb = commandVerb.Trim().ToUpperInvariant();
        long[] bucket = _wireCmdStats.GetOrAdd(verb, _ => new long[5]);
        Interlocked.Increment(ref bucket[0]);
        if (elapsed > TimeSpan.Zero) Interlocked.Add(ref bucket[1], elapsed.Ticks);
        if (replyCode is >= 400 and < 500)
        {
            Interlocked.Increment(ref bucket[3]);
        }
        else if (replyCode is >= 500 and < 600)
        {
            Interlocked.Increment(ref bucket[4]);
            string errKey = $"{verb}:{replyCode}";
            _wire5xxBreakdown.AddOrUpdate(errKey, 1, (_, prev) => prev + 1);
        }
        else if (replyCode > 0)
        {
            Interlocked.Increment(ref bucket[2]);
        }
    }

    public void InvalidateMutatedPath(string remotePath)
    {
        if (string.IsNullOrWhiteSpace(remotePath)) return;
        string norm = FtpTransferEngine.NormalizeRemotePath(remotePath);
        int slash = norm.LastIndexOf('/');
        string parent = slash > 0 ? norm[..slash] : "/";
        MetadataCache.InvalidatePath(Scope, norm);
        ListingCoalescer.InvalidateKey(norm);
        ListingCoalescer.InvalidateKey(parent);
        MetadataProbeCoalescer.InvalidateKey(norm);
    }

    public void InvalidateMutatedDirectory(string remoteDir)
    {
        if (string.IsNullOrWhiteSpace(remoteDir)) return;
        string norm = FtpTransferEngine.NormalizeRemotePath(remoteDir);
        MetadataCache.InvalidateDirectory(Scope, norm);
        ListingCoalescer.InvalidateKey(norm);
        DirectoryEnsureCoalescer.InvalidateKey(norm);
    }

    public AutoCommand2Diagnostics BuildDiagnosticsSnapshot()
    {
        var cmdMap = new Dictionary<string, AutoCommand2WireCommandStat>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _wireCmdStats)
        {
            long cnt = Interlocked.Read(ref kv.Value[0]);
            if (cnt <= 0) continue;
            long ticks = Math.Max(0, Interlocked.Read(ref kv.Value[1]));
            long ok = Interlocked.Read(ref kv.Value[2]);
            long r4 = Interlocked.Read(ref kv.Value[3]);
            long r5 = Interlocked.Read(ref kv.Value[4]);
            cmdMap[kv.Key] = new AutoCommand2WireCommandStat(
                kv.Key,
                (int)Math.Min(int.MaxValue, cnt),
                TimeSpan.FromTicks(ticks),
                (int)Math.Min(int.MaxValue, ok),
                (int)Math.Min(int.MaxValue, r4),
                (int)Math.Min(int.MaxValue, r5));
        }

        return new AutoCommand2Diagnostics(
            Enabled: Enabled,
            AdaptiveStrategy: Decision.StrategySummary,
            DeduplicatedCommands: Volatile.Read(ref _deduplicatedCommands),
            CoalescedQueries: Volatile.Read(ref _coalescedQueries),
            MetadataCacheHits: (int)Math.Min(int.MaxValue, MetadataCache.HitCount),
            MetadataCacheMisses: (int)Math.Min(int.MaxValue, MetadataCache.MissCount),
            MetadataCacheInvalidations: (int)Math.Min(int.MaxValue, MetadataCache.InvalidationCount),
            MetadataCacheEvictions: (int)Math.Min(int.MaxValue, MetadataCache.EvictionCount),
            UnsupportedCommandSkips: Volatile.Read(ref _unsupportedCommandSkips),
            ConnectionReuses: Volatile.Read(ref _connectionReuses),
            FallbackCount: Volatile.Read(ref _fallbackCount),
            MandatoryFreshSafetyChecks: Volatile.Read(ref _mandatoryFreshSafetyChecks),
            FallbackReasons: new Dictionary<string, int>(_fallbackReasons, StringComparer.Ordinal),
            WireCommandBreakdown: cmdMap,
            Wire5xxByCommandAndCode: new Dictionary<string, int>(_wire5xxBreakdown, StringComparer.OrdinalIgnoreCase));
    }
}
