using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentFTP;

namespace FTPDX;

/// <summary>
/// v2.4.0 / v2.4.1 (Auto-Command 2.0): 単一プロトコル往復 (MLST / SFTP LSTAT / WebDAV PROPFIND / S3 HEAD) で
/// 存在・種別・サイズ・更新日時・任意の SHA-256 を一括取得した統合プローブ結果。
/// FromSingleAtomicCommand == true は実際に 1 回の単一プロトコル問い合わせで確定した場合のみ設定する。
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
/// v2.4.1 (P2-05): 実プロトコルコマンド送信・初期応答・完了応答を厳密分離するイベント。
/// STOR/RETR 等で 150 + 226 の複数応答が返る場合でも SentCount は 1 回、ReplyCount は 2 回、FinalReplyCount は 1 回として集計する。
/// </summary>
public readonly record struct WireCommandObservation(
    string CommandVerb,
    bool IsCommandSent,
    int ReplyCode,
    bool IsFinalReply,
    TimeSpan InitialReplyWait,
    TimeSpan TotalCompletionWait);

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
/// v2.4.0 / v2.4.1 (P2-02): 複数ワーカーの同一問い合わせを安全に統合する Single-Flight コアレッサ。
/// ・ClearAll() でも _clearEpoch をインクリメントし、ClearAll 前に開始した問い合わせが IsStillFresh=true になるのを根絶。
/// ・bindLeaderLifetime=true（単一スレッド FTP 接続等）では、先行ワーカーがキャンセルされた際に
///   共有タスクの接続寿命と競合しないよう先行ワーカーのタスクを安全中断し、残余ワーカーは自前接続で自動再選出・再実行する。
/// ・bindLeaderLifetime=false（接続非依存の共有タスク等）では、単一ワーカーのキャンセルは他ワーカーへ波及しない。
/// </summary>
public sealed class SingleFlightCoalescer<TKey, TValue> where TKey : notnull
{
    private sealed class InFlightEntry
    {
        public readonly TaskCompletionSource<TValue> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource SharedCts = new();
        public readonly long StartClearEpoch;
        public readonly long StartMutationVersion;
        public readonly bool BindLeaderLifetime;
        public int ActiveWaiters;
        public bool Completed;
        public bool LeaderCanceled;

        public InFlightEntry(long startClearEpoch, long startMutationVersion, bool bindLeaderLifetime)
        {
            StartClearEpoch = startClearEpoch;
            StartMutationVersion = startMutationVersion;
            BindLeaderLifetime = bindLeaderLifetime;
            ActiveWaiters = 1;
        }
    }

    private readonly object _sync = new();
    private readonly Dictionary<TKey, InFlightEntry> _inFlight;
    private readonly Dictionary<TKey, long> _mutationVersions;
    private long _clearEpoch;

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

    public long CurrentClearEpoch { get { lock (_sync) return _clearEpoch; } }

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
            _clearEpoch++;
            _inFlight.Clear();
            _mutationVersions.Clear();
        }
    }

    public Task<(TValue Value, bool WasCoalesced, bool IsStillFresh)> ExecuteAsync(
        TKey key,
        Func<CancellationToken, Task<TValue>> factoryAsync,
        CancellationToken callerCt,
        bool bindLeaderLifetime = false)
        => ExecuteInternalAsync(key, factoryAsync, callerCt, bindLeaderLifetime);

    private async Task<(TValue Value, bool WasCoalesced, bool IsStillFresh)> ExecuteInternalAsync(
        TKey key,
        Func<CancellationToken, Task<TValue>> factoryAsync,
        CancellationToken callerCt,
        bool bindLeaderLifetime)
    {
        while (true)
        {
            callerCt.ThrowIfCancellationRequested();
            InFlightEntry entry;
            bool isLeader;
            lock (_sync)
            {
                long curEpoch = _clearEpoch;
                long curVer = _mutationVersions.TryGetValue(key, out long v) ? v : 0;
                if (_inFlight.TryGetValue(key, out var existing) &&
                    !existing.Completed &&
                    existing.StartClearEpoch == curEpoch &&
                    existing.StartMutationVersion == curVer)
                {
                    entry = existing;
                    entry.ActiveWaiters++;
                    isLeader = false;
                }
                else
                {
                    entry = new InFlightEntry(curEpoch, curVer, bindLeaderLifetime);
                    _inFlight[key] = entry;
                    isLeader = true;
                }
            }

            Task? leaderTask = null;
            if (isLeader)
            {
                leaderTask = RunLeaderAsync(key, entry, factoryAsync);
            }

            using var reg = callerCt.Register(() =>
            {
                bool cancelShared = false;
                lock (_sync)
                {
                    if (!entry.Completed)
                    {
                        entry.ActiveWaiters--;
                        if ((isLeader && entry.BindLeaderLifetime) || entry.ActiveWaiters <= 0)
                        {
                            cancelShared = true;
                            if (isLeader && entry.BindLeaderLifetime) entry.LeaderCanceled = true;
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

            try
            {
                TValue result = await entry.Tcs.Task.WaitAsync(callerCt).ConfigureAwait(false);
                bool fresh;
                lock (_sync)
                {
                    long nowEpoch = _clearEpoch;
                    long nowVer = _mutationVersions.TryGetValue(key, out long v) ? v : 0;
                    fresh = nowEpoch == entry.StartClearEpoch && nowVer == entry.StartMutationVersion;
                }
                return (result, !isLeader, fresh);
            }
            catch (OperationCanceledException) when (!isLeader && !callerCt.IsCancellationRequested && entry.LeaderCanceled)
            {
                // 先行ワーカーが自身の接続寿命保護のため中断したため、生存中の後続ワーカーが新しいリーダーとして再実行する
                continue;
            }
            catch (OperationCanceledException) when (isLeader && entry.BindLeaderLifetime && leaderTask != null)
            {
                // 先行ワーカーが自身の接続を破棄・再利用する前に、実行中の共有接続操作の完全終了を短時間待機して競合を防ぐ
                try { await Task.WhenAny(leaderTask, Task.Delay(250)).ConfigureAwait(false); } catch { }
                throw;
            }
        }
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
/// v2.4.0 / v2.4.1 (P2-02): 厳密スコープ分離・有界容量 LRU・原子的変更世代検証付きの Smart Metadata Cache。
/// ・ホスト・ポート・アカウント・プロトコル・ResourceKey・SiteKey・接続世代・WebDAVベースパス・S3バケット・リモートパスで完全分離。
/// ・CaptureStoreToken() + TryStoreDirectoryListingIfVersionMatches() により、鮮度確認と格納を同一ロック・同一変更世代下で原子実行し、
///   無効化・ClearAll 後に進行中だった古い結果がキャッシュへ復活する競合を完全に根絶する。
/// </summary>
public sealed class BoundedSmartMetadataCache
{
    public const int DefaultMaxDirectories = 4096;
    public const int DefaultMaxTotalEntries = 100_000;

    public readonly record struct CacheVersionToken(long ClearEpoch, long DirectoryMutationVersion);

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
    private readonly Dictionary<(ScopeIdentity Scope, string DirectoryPath), long> _dirMutationVersions = new();
    private readonly LinkedList<LruNodeValue> _lru = new();
    private long _clearEpoch;
    private int _currentTotalEntries;
    private long _hits;
    private long _misses;
    private long _invalidations;
    private long _evictions;
    private long _staleStoreRejections;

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
    public long StaleStoreRejectionCount => Volatile.Read(ref _staleStoreRejections);

    public CacheVersionToken CaptureStoreToken(ScopeIdentity scope, string directoryPath)
    {
        string normDir = FtpTransferEngine.NormalizeRemotePath(directoryPath);
        var key = (scope, normDir);
        lock (_sync)
        {
            long dirVer = _dirMutationVersions.TryGetValue(key, out long v) ? v : 0;
            return new CacheVersionToken(_clearEpoch, dirVer);
        }
    }

    public void StoreDirectoryListing(
        ScopeIdentity scope,
        string directoryPath,
        IReadOnlyList<FtpListItem> items,
        bool hasDotVisibility,
        bool fromStructuredListing,
        bool wasCreatedByBatch = false,
        bool directoryExists = true)
    {
        TryStoreDirectoryListingCore(scope, directoryPath, items, hasDotVisibility, fromStructuredListing, wasCreatedByBatch, directoryExists, expectedToken: null);
    }

    /// <summary>
    /// v2.4.1 (P2-02): 問い合わせ開始前に取得した CacheVersionToken と現在世代が完全一致する場合のみ
    /// 同一ロック内で原子的にキャッシュへ格納する。無効化や ClearAll の後なら false を返し古い結果の復活を防ぐ。
    /// </summary>
    public bool TryStoreDirectoryListingIfVersionMatches(
        ScopeIdentity scope,
        string directoryPath,
        CacheVersionToken expectedToken,
        IReadOnlyList<FtpListItem> items,
        bool hasDotVisibility,
        bool fromStructuredListing,
        bool wasCreatedByBatch = false,
        bool directoryExists = true)
        => TryStoreDirectoryListingCore(scope, directoryPath, items, hasDotVisibility, fromStructuredListing, wasCreatedByBatch, directoryExists, expectedToken);

    private bool TryStoreDirectoryListingCore(
        ScopeIdentity scope,
        string directoryPath,
        IReadOnlyList<FtpListItem> items,
        bool hasDotVisibility,
        bool fromStructuredListing,
        bool wasCreatedByBatch,
        bool directoryExists,
        CacheVersionToken? expectedToken)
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
            if (expectedToken.HasValue)
            {
                long curDirVer = _dirMutationVersions.TryGetValue(key, out long v) ? v : 0;
                if (_clearEpoch != expectedToken.Value.ClearEpoch || curDirVer != expectedToken.Value.DirectoryMutationVersion)
                {
                    Interlocked.Increment(ref _staleStoreRejections);
                    return false;
                }
            }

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
            return true;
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
            _dirMutationVersions[key] = (_dirMutationVersions.TryGetValue(key, out long cur) ? cur : 0) + 1;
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
                _dirMutationVersions[k] = (_dirMutationVersions.TryGetValue(k, out long cur) ? cur : 0) + 1;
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
            _clearEpoch++;
            var toRemove = _map.Keys
                .Where(k => string.Equals(k.Scope.SiteKey, siteKey, StringComparison.Ordinal))
                .ToList();
            foreach (var k in toRemove)
            {
                _dirMutationVersions[k] = (_dirMutationVersions.TryGetValue(k, out long cur) ? cur : 0) + 1;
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
            _clearEpoch++;
            int removed = _map.Count;
            _map.Clear();
            _dirMutationVersions.Clear();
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
/// v2.4.0 / v2.4.1 (P2-04): 通信環境 (実測RTT・ファイル密度・実サーバー対応機能・ディレクトリ規模・失敗率) に応じた自動最適化方針。
/// </summary>
public sealed record AdaptiveCommandDecision(
    bool Enabled,
    bool PreferDirectoryListingPreScan,
    bool EnableSingleFlightCoalescing,
    bool EnablePreSwapAtomicProbeDeduplication,
    bool EnableCapabilitySkipping,
    bool EnableDownloadMetadataCaching,
    bool ServerSupportsStructuredListing,
    string StrategySummary)
{
    public static AdaptiveCommandDecision Disabled { get; } = new(
        Enabled: false,
        PreferDirectoryListingPreScan: false,
        EnableSingleFlightCoalescing: false,
        EnablePreSwapAtomicProbeDeduplication: false,
        EnableCapabilitySkipping: false,
        EnableDownloadMetadataCaching: false,
        ServerSupportsStructuredListing: false,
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

        bool allowDownloadMetaCache = recentFailureRate < 0.25 && !veryLargeSparseDir;

        string listKind = serverSupportsStructuredListing ? "Structured" : "BasicList";
        string summary = preferPreScan
            ? (highLatency
                ? $"HighLatency-BatchListing({listKind})+SingleFlight+AtomicPreSwap"
                : $"BatchListing({listKind})+SingleFlight+AtomicPreSwap")
            : $"TargetedProbe({listKind})+SingleFlight+AtomicPreSwap";

        return new AdaptiveCommandDecision(
            Enabled: true,
            PreferDirectoryListingPreScan: preferPreScan,
            EnableSingleFlightCoalescing: true,
            EnablePreSwapAtomicProbeDeduplication: true,
            EnableCapabilitySkipping: true,
            EnableDownloadMetadataCaching: allowDownloadMetaCache,
            ServerSupportsStructuredListing: serverSupportsStructuredListing,
            StrategySummary: summary);
    }
}

/// <summary>
/// v2.4.1 (P2-05): コマンド種別別の厳密な実測統計（送信数・全応答数・完了応答数・初期応答待ち・完了待ちを明確分離）。
/// </summary>
public sealed record AutoCommand2WireCommandStat(
    string Command,
    int SentCount,
    int ReplyCount,
    int FinalReplyCount,
    TimeSpan InitialReplyWaitDuration,
    TimeSpan TotalCompletionDuration,
    int SuccessCount,
    int Transient4xxCount,
    int Permanent5xxCount)
{
    // 後方互換プロパティ
    public int Count => SentCount;
    public TimeSpan TotalWaitDuration => TotalCompletionDuration;
    public double AverageInitialReplyWaitMs => FinalReplyCount > 0 ? InitialReplyWaitDuration.TotalMilliseconds / FinalReplyCount : 0.0;
    public double AverageWaitMs => FinalReplyCount > 0 ? TotalCompletionDuration.TotalMilliseconds / FinalReplyCount : 0.0;
}

/// <summary>
/// v2.4.0 / v2.4.1 (P2-05): 転送バッチ単位の実測値のみを記録する構造化診断スナップショット。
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
    IReadOnlyDictionary<string, int> Wire5xxByCommandAndCode,
    string MeasurementProtocolScope = "FTP/FTPS Wire Commands",
    int TotalMeasuredWireReplies = 0,
    int TotalMeasuredFinalReplies = 0,
    int StaleCacheStoreRejections = 0)
{
    public double? CacheHitRatePercent
    {
        get
        {
            int total = MetadataCacheHits + MetadataCacheMisses;
            return total > 0 ? (MetadataCacheHits * 100.0) / total : null;
        }
    }

    /// <summary>実測したプロトコルコマンド送信総数（150/226 等の複数応答を二重計上せず、未応答失敗コマンドも含む）</summary>
    public int TotalMeasuredWireCommands => WireCommandBreakdown.Values.Sum(x => x.SentCount);
    public int EstimatedDeduplicatedCommands => DeduplicatedCommands;
}

/// <summary>
/// v2.4.0 / v2.4.1 (P2-02 / P2-04 / P2-05): 転送バッチ横断の統合最適化コンテキスト。
/// ・キャッシュ統計 (Hit/Miss/Invalidation/Eviction) は常に当バッチ開始時点からの純増（バッチ単位）で集計する。
/// ・Enabled == false のときは DeduplicatedCommands へ従来 Auto-Command 効果を誤計上しない。
/// </summary>
public sealed class AutoCommand2SessionContext
{
    // [0]=sentCount, [1]=replyCount, [2]=finalReplyCount, [3]=initialTicks, [4]=totalTicks, [5]=ok, [6]=4xx, [7]=5xx
    private readonly ConcurrentDictionary<string, long[]> _wireCmdStats = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _wire5xxBreakdown = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _fallbackReasons = new(StringComparer.Ordinal);

    private readonly long _baseCacheHits;
    private readonly long _baseCacheMisses;
    private readonly long _baseCacheInvalidations;
    private readonly long _baseCacheEvictions;
    private readonly long _baseStaleRejections;

    private int _deduplicatedCommands;
    private int _coalescedQueries;
    private int _unsupportedCommandSkips;
    private int _connectionReuses;
    private int _fallbackCount;
    private int _mandatoryFreshSafetyChecks;
    private long _activeGeneration;

    public bool Enabled { get; }
    public FtpConnectionInfo ConnectionInfo { get; }
    public string MeasurementProtocolScope { get; }
    public BoundedSmartMetadataCache.ScopeIdentity Scope
        => BoundedSmartMetadataCache.ScopeIdentity.FromConnection(ConnectionInfo, Volatile.Read(ref _activeGeneration));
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
        BoundedSmartMetadataCache? batchCache = null,
        AdaptiveCommandDecision? initialDecision = null)
    {
        Enabled = enabled;
        ConnectionInfo = connInfo;
        _activeGeneration = connectionGeneration;
        MeasurementProtocolScope = connInfo.Encryption.IsFtpFamily()
            ? "FTP/FTPS Wire Commands (Sent/Replies/FinalReplies)"
            : $"{connInfo.Encryption} Probed Operations";
        Capabilities = sharedCapabilities ?? new SiteCapabilityRegistry();
        MetadataCache = batchCache ?? new BoundedSmartMetadataCache();
        _baseCacheHits = MetadataCache.HitCount;
        _baseCacheMisses = MetadataCache.MissCount;
        _baseCacheInvalidations = MetadataCache.InvalidationCount;
        _baseCacheEvictions = MetadataCache.EvictionCount;
        _baseStaleRejections = MetadataCache.StaleStoreRejectionCount;
        Decision = initialDecision ?? (enabled
            ? AdaptiveCommandPolicy.Evaluate(true, connInfo.Encryption, 1, 1, null, true)
            : AdaptiveCommandDecision.Disabled);
    }

    public void UpdateAdaptiveDecision(AdaptiveCommandDecision decision)
        => Decision = decision;

    public void NotifyConnectionGenerationChanged(long newGeneration)
    {
        long prev = Interlocked.Exchange(ref _activeGeneration, newGeneration);
        if (prev != newGeneration)
        {
            MetadataCache.InvalidateScopeGeneration(
                FtpTransferEngine.BuildSiteKey(ConnectionInfo), prev);
            ListingCoalescer.ClearAll();
            DirectoryEnsureCoalescer.ClearAll();
            MetadataProbeCoalescer.ClearAll();
        }
    }

    public void RecordDeduplicatedCommand(int count = 1)
    {
        if (!Enabled) return;
        if (count > 0) Interlocked.Add(ref _deduplicatedCommands, count);
    }

    public void RecordCoalescedQuery(int count = 1)
    {
        if (!Enabled) return;
        if (count > 0) Interlocked.Add(ref _coalescedQueries, count);
    }

    public void RecordUnsupportedCommandSkip(int count = 1)
    {
        if (!Enabled) return;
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

    /// <summary>
    /// v2.4.1 (P2-05): コマンド送信イベントと応答イベントを厳密分離して記録する。
    /// </summary>
    public void RecordWireObservation(WireCommandObservation obs)
    {
        if (string.IsNullOrWhiteSpace(obs.CommandVerb)) return;
        string verb = obs.CommandVerb.Trim().ToUpperInvariant();
        long[] bucket = _wireCmdStats.GetOrAdd(verb, _ => new long[8]);
        if (obs.IsCommandSent)
        {
            Interlocked.Increment(ref bucket[0]);
            return;
        }
        Interlocked.Increment(ref bucket[1]);
        if (obs.IsFinalReply)
        {
            Interlocked.Increment(ref bucket[2]);
            if (obs.InitialReplyWait > TimeSpan.Zero) Interlocked.Add(ref bucket[3], obs.InitialReplyWait.Ticks);
            if (obs.TotalCompletionWait > TimeSpan.Zero) Interlocked.Add(ref bucket[4], obs.TotalCompletionWait.Ticks);
            if (obs.ReplyCode is >= 400 and < 500)
            {
                Interlocked.Increment(ref bucket[6]);
            }
            else if (obs.ReplyCode is >= 500 and < 600)
            {
                Interlocked.Increment(ref bucket[7]);
                string errKey = $"{verb}:{obs.ReplyCode}";
                _wire5xxBreakdown.AddOrUpdate(errKey, 1, (_, prev) => prev + 1);
            }
            else if (obs.ReplyCode > 0)
            {
                Interlocked.Increment(ref bucket[5]);
            }
        }
    }

    public void RecordWireCommandDetail(string commandVerb, int replyCode, TimeSpan elapsed)
    {
        RecordWireObservation(new WireCommandObservation(commandVerb, IsCommandSent: true, 0, false, TimeSpan.Zero, TimeSpan.Zero));
        RecordWireObservation(new WireCommandObservation(commandVerb, IsCommandSent: false, replyCode, IsFinalReply: true, elapsed, elapsed));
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
        int totalReplies = 0;
        int totalFinalReplies = 0;
        foreach (var kv in _wireCmdStats)
        {
            long sent = Interlocked.Read(ref kv.Value[0]);
            long replies = Interlocked.Read(ref kv.Value[1]);
            long finals = Interlocked.Read(ref kv.Value[2]);
            if (sent <= 0 && replies <= 0) continue;
            long initTicks = Math.Max(0, Interlocked.Read(ref kv.Value[3]));
            long compTicks = Math.Max(0, Interlocked.Read(ref kv.Value[4]));
            long ok = Interlocked.Read(ref kv.Value[5]);
            long r4 = Interlocked.Read(ref kv.Value[6]);
            long r5 = Interlocked.Read(ref kv.Value[7]);
            int repInt = (int)Math.Min(int.MaxValue, replies);
            int finInt = (int)Math.Min(int.MaxValue, finals);
            totalReplies += repInt;
            totalFinalReplies += finInt;
            cmdMap[kv.Key] = new AutoCommand2WireCommandStat(
                kv.Key,
                (int)Math.Min(int.MaxValue, sent),
                repInt,
                finInt,
                TimeSpan.FromTicks(initTicks),
                TimeSpan.FromTicks(compTicks),
                (int)Math.Min(int.MaxValue, ok),
                (int)Math.Min(int.MaxValue, r4),
                (int)Math.Min(int.MaxValue, r5));
        }

        long deltaHits = Math.Max(0, MetadataCache.HitCount - _baseCacheHits);
        long deltaMisses = Math.Max(0, MetadataCache.MissCount - _baseCacheMisses);
        long deltaInv = Math.Max(0, MetadataCache.InvalidationCount - _baseCacheInvalidations);
        long deltaEvict = Math.Max(0, MetadataCache.EvictionCount - _baseCacheEvictions);
        long deltaStale = Math.Max(0, MetadataCache.StaleStoreRejectionCount - _baseStaleRejections);

        return new AutoCommand2Diagnostics(
            Enabled: Enabled,
            AdaptiveStrategy: Decision.StrategySummary,
            DeduplicatedCommands: Volatile.Read(ref _deduplicatedCommands),
            CoalescedQueries: Volatile.Read(ref _coalescedQueries),
            MetadataCacheHits: (int)Math.Min(int.MaxValue, deltaHits),
            MetadataCacheMisses: (int)Math.Min(int.MaxValue, deltaMisses),
            MetadataCacheInvalidations: (int)Math.Min(int.MaxValue, deltaInv),
            MetadataCacheEvictions: (int)Math.Min(int.MaxValue, deltaEvict),
            UnsupportedCommandSkips: Volatile.Read(ref _unsupportedCommandSkips),
            ConnectionReuses: Volatile.Read(ref _connectionReuses),
            FallbackCount: Volatile.Read(ref _fallbackCount),
            MandatoryFreshSafetyChecks: Volatile.Read(ref _mandatoryFreshSafetyChecks),
            FallbackReasons: new Dictionary<string, int>(_fallbackReasons, StringComparer.Ordinal),
            WireCommandBreakdown: cmdMap,
            Wire5xxByCommandAndCode: new Dictionary<string, int>(_wire5xxBreakdown, StringComparer.OrdinalIgnoreCase),
            MeasurementProtocolScope: MeasurementProtocolScope,
            TotalMeasuredWireReplies: totalReplies,
            TotalMeasuredFinalReplies: totalFinalReplies,
            StaleCacheStoreRejections: (int)Math.Min(int.MaxValue, deltaStale));
    }
}
