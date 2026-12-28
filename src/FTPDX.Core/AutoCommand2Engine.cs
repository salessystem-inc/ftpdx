using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FluentFTP;

namespace FTPDX;

/// <summary>
/// v2.4.0 / v2.4.4 (Auto-Command 2.0): 単一プロトコル往復 (MLST / SFTP LSTAT / WebDAV PROPFIND / S3 HEAD) で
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
/// v2.4.1 / v2.4.4 (P2-04): 実プロトコルコマンド送信・初期応答・完了応答を厳密分離するイベント。
/// STOR/RETR 等で 150 + 226 の複数応答が返る場合でも SentCount は 1 回、ReplyCount は 2 回、FinalReplyCount は 1 回として集計する。
/// IsSyntheticStatusCode == true は SFTP/S3/WebDAV フォールバック等の内部分類コードであり、サーバー生応答コードと区別する。
/// </summary>
public readonly record struct WireCommandObservation(
    string CommandVerb,
    bool IsCommandSent,
    int ReplyCode,
    bool IsFinalReply,
    TimeSpan InitialReplyWait,
    TimeSpan TotalCompletionWait,
    bool IsSyntheticStatusCode = false,
    string Phase = "Transfer");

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
/// 550 (ファイル不在・権限不足) や一時障害 (4xx) を「コマンド非対応」と誤認しない。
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
    /// ・550 (ファイル不在・権限不足・パス固有エラー) や 4xx 一時障害は ConfirmedUnsupported とみなさない。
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
/// v2.4.0 / v2.4.4 (P2-01): 複数ワーカーの同一問い合わせを安全に統合する Single-Flight コアレッサ。
/// ・ClearAll() でも _clearEpoch をインクリメントし、ClearAll 前に開始した問い合わせが IsStillFresh=true になるのを防ぐ。
/// ・bindLeaderLifetime=true（単一スレッド FTP 接続等）で先行ワーカーがキャンセルされた際、有限待機時間 (leaderCancelGracePeriod) 内に
///   リーダー処理の完了を確認できない場合は、onLeaderAbandonedWhileRunning(leaderTask) を呼び出し、
///   呼び出し側が該当接続を隔離して接続プール返却・並列再利用から除外できるようにする。
/// ・後続ワーカーは先行ワーカーの中断時に新リーダーとして安全に再選出・再実行し、結果の IsStillFresh で鮮度喪失を検知する。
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
        bool bindLeaderLifetime = false,
        Action<Task>? onLeaderAbandonedWhileRunning = null,
        TimeSpan? leaderCancelGracePeriod = null)
        => ExecuteInternalAsync(key, factoryAsync, callerCt, bindLeaderLifetime, onLeaderAbandonedWhileRunning, leaderCancelGracePeriod ?? TimeSpan.FromMilliseconds(250));

    private async Task<(TValue Value, bool WasCoalesced, bool IsStillFresh)> ExecuteInternalAsync(
        TKey key,
        Func<CancellationToken, Task<TValue>> factoryAsync,
        CancellationToken callerCt,
        bool bindLeaderLifetime,
        Action<Task>? onLeaderAbandonedWhileRunning,
        TimeSpan leaderCancelGracePeriod)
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
                // v2.4.4 (P2-01): 有限待機時間内に終了確認できない場合は「終了した」と仮定せず、
                // onLeaderAbandonedWhileRunning を呼び出して該当接続を隔離し、完了確認後の破棄・再利用禁止を担保する。
                if (!leaderTask.IsCompleted && leaderCancelGracePeriod > TimeSpan.Zero)
                {
                    try { await Task.WhenAny(leaderTask, Task.Delay(leaderCancelGracePeriod)).ConfigureAwait(false); } catch { }
                }
                if (!leaderTask.IsCompleted)
                {
                    onLeaderAbandonedWhileRunning?.Invoke(leaderTask);
                }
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
/// v2.4.0 / v2.4.4 (P2-02): 厳密スコープ分離・有界容量 LRU・変更世代辞書上限・単一巨大フォルダ拒否付きの Smart Metadata Cache。
/// ・単一フォルダのエントリ数が _maxTotalEntries を超える場合はキャッシュへ格納せず（完全な一覧のみ扱う）、メモリ上限を守る。
/// ・変更世代辞書 (_dirMutationVersions) にも上限 (_maxMutationVersionEntries) を設け、退避時は _versionEvictionEpoch を進めて
///   退避前に取得された古い CacheVersionToken の格納を安全に拒否する。
/// </summary>
/// <summary>
/// v2.4.10 (P2-01): メタデータキャッシュへの格納結果。
/// 容量超過 (OversizedFresh) と世代不一致 (StaleGeneration) を構造化して厳密に区別する。
/// </summary>
public enum MetadataCacheStoreOutcome
{
    Stored = 0,
    OversizedFresh = 1,
    StaleGeneration = 2
}

public sealed class BoundedSmartMetadataCache
{
    public const int DefaultMaxDirectories = 4096;
    public const int DefaultMaxTotalEntries = 100_000;
    public const int DefaultMaxMutationVersionEntries = 16_384;

    public readonly record struct CacheVersionToken(
        long ClearEpoch,
        long VersionEvictionEpoch,
        long DirectoryMutationVersion,
        long ScopeGeneration = 0);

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
    private readonly int _maxMutationVersionEntries;
    private readonly Dictionary<(ScopeIdentity Scope, string DirectoryPath), LinkedListNode<LruNodeValue>> _map = new();
    private readonly LinkedList<LruNodeValue> _lru = new();
    private readonly Dictionary<(ScopeIdentity Scope, string DirectoryPath), LinkedListNode<((ScopeIdentity Scope, string DirectoryPath) Key, long Version)>> _dirMutationVersions = new();
    private readonly LinkedList<((ScopeIdentity Scope, string DirectoryPath) Key, long Version)> _dirMutationOrder = new();
    private readonly Dictionary<string, long> _minValidGenerationBySite = new(StringComparer.Ordinal);
    private long _clearEpoch;
    private long _versionEvictionEpoch;
    private int _currentTotalEntries;
    private long _hits;
    private long _misses;
    private long _invalidations;
    private long _evictions;
    private long _staleStoreRejections;
    private long _oversizedListingRejections;
    private long _mutationVersionEvictions;

    public BoundedSmartMetadataCache(
        int maxDirectories = DefaultMaxDirectories,
        int maxTotalEntries = DefaultMaxTotalEntries,
        int maxMutationVersionEntries = DefaultMaxMutationVersionEntries)
    {
        _maxDirectories = Math.Max(1, maxDirectories);
        _maxTotalEntries = Math.Max(16, maxTotalEntries);
        _maxMutationVersionEntries = Math.Max(16, maxMutationVersionEntries);
    }

    public int MaxDirectories => _maxDirectories;
    public int MaxTotalEntries => _maxTotalEntries;
    public int DirectoryCount { get { lock (_sync) return _map.Count; } }
    public int TotalCachedEntries { get { lock (_sync) return _currentTotalEntries; } }
    public int MutationVersionEntryCount { get { lock (_sync) return _dirMutationVersions.Count; } }
    public long HitCount => Volatile.Read(ref _hits);
    public long MissCount => Volatile.Read(ref _misses);
    public long InvalidationCount => Volatile.Read(ref _invalidations);
    public long EvictionCount => Volatile.Read(ref _evictions);
    public long StaleStoreRejectionCount => Volatile.Read(ref _staleStoreRejections);
    public long OversizedListingRejectionCount => Volatile.Read(ref _oversizedListingRejections);
    public long MutationVersionEvictionCount => Volatile.Read(ref _mutationVersionEvictions);

    public CacheVersionToken CaptureStoreToken(ScopeIdentity scope, string directoryPath)
    {
        string normDir = FtpTransferEngine.NormalizeRemotePath(directoryPath);
        var key = (scope, normDir);
        lock (_sync)
        {
            long dirVer = _dirMutationVersions.TryGetValue(key, out var node) ? node.Value.Version : 0;
            return new CacheVersionToken(_clearEpoch, _versionEvictionEpoch, dirVer, scope.ConnectionGeneration);
        }
    }

    private void BumpMutationVersionLocked((ScopeIdentity Scope, string DirectoryPath) key)
    {
        if (_dirMutationVersions.TryGetValue(key, out var existing))
        {
            existing.Value = (key, existing.Value.Version + 1);
            _dirMutationOrder.Remove(existing);
            _dirMutationOrder.AddFirst(existing);
        }
        else
        {
            var node = new LinkedListNode<((ScopeIdentity Scope, string DirectoryPath) Key, long Version)>((key, 1));
            _dirMutationVersions[key] = node;
            _dirMutationOrder.AddFirst(node);
            while (_dirMutationVersions.Count > _maxMutationVersionEntries && _dirMutationOrder.Last != null)
            {
                var tail = _dirMutationOrder.Last;
                _dirMutationOrder.RemoveLast();
                if (_dirMutationVersions.Remove(tail.Value.Key))
                {
                    _versionEvictionEpoch++;
                    Interlocked.Increment(ref _mutationVersionEvictions);
                }
            }
        }
    }

    public bool StoreDirectoryListing(
        ScopeIdentity scope,
        string directoryPath,
        IReadOnlyList<FtpListItem> items,
        bool hasDotVisibility,
        bool fromStructuredListing,
        bool wasCreatedByBatch = false,
        bool directoryExists = true)
        => TryStoreDirectoryListingWithOutcome(
            scope, directoryPath, items, hasDotVisibility, fromStructuredListing,
            wasCreatedByBatch, directoryExists, expectedToken: null) == MetadataCacheStoreOutcome.Stored;

    public bool TryStoreDirectoryListingIfVersionMatches(
        ScopeIdentity scope,
        string directoryPath,
        CacheVersionToken expectedToken,
        IReadOnlyList<FtpListItem> items,
        bool hasDotVisibility,
        bool fromStructuredListing,
        bool wasCreatedByBatch = false,
        bool directoryExists = true)
        => TryStoreDirectoryListingWithOutcome(
            scope, directoryPath, items, hasDotVisibility, fromStructuredListing,
            wasCreatedByBatch, directoryExists, expectedToken) == MetadataCacheStoreOutcome.Stored;

    /// <summary>
    /// v2.4.10 / v2.5.0 (P2-01): 既存のキャッシュロック内で世代トークン・サイト接続世代を検証し、
    /// 最新世代に一致した場合のみ onAcceptedLocked を原子実行する。
    /// </summary>
    public MetadataCacheStoreOutcome TryVerifyVersionAndExecuteLocked(
        ScopeIdentity scope,
        string directoryPath,
        CacheVersionToken? expectedToken,
        Action onAcceptedLocked)
    {
        string normDir = FtpTransferEngine.NormalizeRemotePath(directoryPath);
        var key = (scope, normDir);
        lock (_sync)
        {
            if (IsStoreRequestStaleLocked(key, expectedToken))
            {
                Interlocked.Increment(ref _staleStoreRejections);
                return MetadataCacheStoreOutcome.StaleGeneration;
            }
            onAcceptedLocked();
            return MetadataCacheStoreOutcome.Stored;
        }
    }

    private bool IsStoreRequestStaleLocked((ScopeIdentity Scope, string DirectoryPath) key, CacheVersionToken? expectedToken)
    {
        if (!string.IsNullOrWhiteSpace(key.Scope.SiteKey) &&
            _minValidGenerationBySite.TryGetValue(key.Scope.SiteKey, out long minGen) &&
            key.Scope.ConnectionGeneration < minGen)
        {
            return true;
        }
        if (expectedToken.HasValue)
        {
            if (expectedToken.Value.ScopeGeneration != key.Scope.ConnectionGeneration)
            {
                return true;
            }
            long curDirVer = _dirMutationVersions.TryGetValue(key, out var vNode) ? vNode.Value.Version : 0;
            if (_clearEpoch != expectedToken.Value.ClearEpoch ||
                _versionEvictionEpoch != expectedToken.Value.VersionEvictionEpoch ||
                curDirVer != expectedToken.Value.DirectoryMutationVersion)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// v2.4.10 (P2-01 / P2-02): 巨大一覧であっても必ず世代トークン・接続世代を先に検証し、
    /// Stored / OversizedFresh / StaleGeneration の構造化された個別結果を返す。
    /// onAcceptedLocked は Stored または OversizedFresh の場合にのみ同一ロック内で原子実行される。
    /// </summary>
    public MetadataCacheStoreOutcome TryStoreDirectoryListingWithOutcome(
        ScopeIdentity scope,
        string directoryPath,
        IReadOnlyList<FtpListItem> items,
        bool hasDotVisibility,
        bool fromStructuredListing,
        bool wasCreatedByBatch = false,
        bool directoryExists = true,
        CacheVersionToken? expectedToken = null,
        Action? onAcceptedLocked = null)
    {
        string normDir = FtpTransferEngine.NormalizeRemotePath(directoryPath);
        var key = (scope, normDir);

        // v2.4.10 (P2-01): 単一巨大ディレクトリが上限 _maxTotalEntries を超過する場合でも、
        // 必ずロック内で世代トークン・接続世代を先に検証し、無効化済み・旧世代の取得結果は StaleGeneration として拒否する。
        if (items != null && items.Count > _maxTotalEntries)
        {
            lock (_sync)
            {
                if (IsStoreRequestStaleLocked(key, expectedToken))
                {
                    Interlocked.Increment(ref _staleStoreRejections);
                    return MetadataCacheStoreOutcome.StaleGeneration;
                }
                if (_map.Remove(key, out var oldOversized))
                {
                    _currentTotalEntries -= oldOversized.Value.EntryWeight;
                    _lru.Remove(oldOversized);
                    Interlocked.Increment(ref _evictions);
                }
                Interlocked.Increment(ref _oversizedListingRejections);
                onAcceptedLocked?.Invoke();
                return MetadataCacheStoreOutcome.OversizedFresh;
            }
        }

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
                    if (exact.Count >= _maxTotalEntries)
                    {
                        lock (_sync)
                        {
                            if (IsStoreRequestStaleLocked(key, expectedToken))
                            {
                                Interlocked.Increment(ref _staleStoreRejections);
                                return MetadataCacheStoreOutcome.StaleGeneration;
                            }
                            if (_map.Remove(key, out var oldOversized))
                            {
                                _currentTotalEntries -= oldOversized.Value.EntryWeight;
                                _lru.Remove(oldOversized);
                                Interlocked.Increment(ref _evictions);
                            }
                            Interlocked.Increment(ref _oversizedListingRejections);
                            onAcceptedLocked?.Invoke();
                            return MetadataCacheStoreOutcome.OversizedFresh;
                        }
                    }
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
        lock (_sync)
        {
            if (IsStoreRequestStaleLocked(key, expectedToken))
            {
                Interlocked.Increment(ref _staleStoreRejections);
                return MetadataCacheStoreOutcome.StaleGeneration;
            }

            if (weight > _maxTotalEntries)
            {
                if (_map.Remove(key, out var oldOversized))
                {
                    _currentTotalEntries -= oldOversized.Value.EntryWeight;
                    _lru.Remove(oldOversized);
                    Interlocked.Increment(ref _evictions);
                }
                Interlocked.Increment(ref _oversizedListingRejections);
                onAcceptedLocked?.Invoke();
                return MetadataCacheStoreOutcome.OversizedFresh;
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
            onAcceptedLocked?.Invoke();
            return MetadataCacheStoreOutcome.Stored;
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

    public void InvalidateDirectory(ScopeIdentity scope, string directoryPath, Action? onInvalidatedLocked = null)
    {
        string normDir = FtpTransferEngine.NormalizeRemotePath(directoryPath);
        var key = (scope, normDir);
        lock (_sync)
        {
            BumpMutationVersionLocked(key);
            if (_map.Remove(key, out var node))
            {
                _currentTotalEntries -= node.Value.EntryWeight;
                _lru.Remove(node);
                Interlocked.Increment(ref _invalidations);
            }
            onInvalidatedLocked?.Invoke();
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

    private static bool IsSameOrChildDirectory(string candidateDir, string targetDir)
    {
        if (targetDir == "/") return true;
        if (string.Equals(candidateDir, targetDir, StringComparison.Ordinal)) return true;
        return candidateDir.StartsWith(targetDir + "/", StringComparison.Ordinal);
    }

    public void InvalidateSubtree(ScopeIdentity scope, string directoryPath, Action? onInvalidatedLocked = null)
    {
        string normDir = FtpTransferEngine.NormalizeRemotePath(directoryPath);
        if (normDir == "/")
        {
            InvalidateSite(scope.SiteKey, onInvalidatedLocked);
            return;
        }
        lock (_sync)
        {
            var key = (scope, normDir);
            BumpMutationVersionLocked(key);
            var matched = _map.Keys
                .Where(k => Equals(k.Scope, scope) && IsSameOrChildDirectory(k.DirectoryPath, normDir))
                .ToList();
            // 取得中の子階層に対する進行中プローブも確実に失効させるため _clearEpoch を進める
            _clearEpoch++;
            foreach (var k in matched)
            {
                BumpMutationVersionLocked(k);
                if (_map.Remove(k, out var node))
                {
                    _currentTotalEntries -= node.Value.EntryWeight;
                    _lru.Remove(node);
                    Interlocked.Increment(ref _invalidations);
                }
            }
            onInvalidatedLocked?.Invoke();
        }
    }

    public void InvalidateDirectoryAnyGeneration(string siteKey, string directoryPath, bool includeSubtree = false)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return;
        string normDir = FtpTransferEngine.NormalizeRemotePath(directoryPath);
        if (includeSubtree && normDir == "/")
        {
            InvalidateSite(siteKey);
            return;
        }
        lock (_sync)
        {
            var matched = _map.Keys
                .Where(k => string.Equals(k.Scope.SiteKey, siteKey, StringComparison.Ordinal) &&
                            (includeSubtree
                                ? IsSameOrChildDirectory(k.DirectoryPath, normDir)
                                : string.Equals(k.DirectoryPath, normDir, StringComparison.Ordinal)))
                .ToList();
            // 進行中の取得・未格納キーにも確実に無効化を効かせるため、サブツリー無効化または未格納時は _clearEpoch を進める
            if (includeSubtree || matched.Count == 0)
            {
                _clearEpoch++;
            }
            foreach (var k in matched)
            {
                BumpMutationVersionLocked(k);
                if (_map.Remove(k, out var node))
                {
                    _currentTotalEntries -= node.Value.EntryWeight;
                    _lru.Remove(node);
                    Interlocked.Increment(ref _invalidations);
                }
            }
        }
    }

    /// <summary>
    /// v2.4.10 (P2-02): 指定サイト・旧接続世代以下のキャッシュを削除すると同時に、
    /// 当該サイトの最小有効接続世代 (_minValidGenerationBySite) を connectionGeneration + 1 以上へ進めることで、
    /// 未格納の取得途中だった旧世代プローブも他サイトへ影響させずに確実に失効させる。
    /// </summary>
    public void InvalidateScopeGeneration(string siteKey, long connectionGeneration, Action? onInvalidatedLocked = null)
    {
        lock (_sync)
        {
            if (!string.IsNullOrWhiteSpace(siteKey))
            {
                long nextMinGen = connectionGeneration + 1;
                if (_minValidGenerationBySite.TryGetValue(siteKey, out long curMin))
                {
                    if (nextMinGen > curMin) _minValidGenerationBySite[siteKey] = nextMinGen;
                }
                else
                {
                    if (_minValidGenerationBySite.Count >= _maxMutationVersionEntries)
                    {
                        _minValidGenerationBySite.Clear();
                        _clearEpoch++;
                    }
                    _minValidGenerationBySite[siteKey] = nextMinGen;
                }
            }

            var toRemove = _map.Keys
                .Where(k => string.Equals(k.Scope.SiteKey, siteKey, StringComparison.Ordinal) &&
                            k.Scope.ConnectionGeneration <= connectionGeneration)
                .ToList();
            foreach (var k in toRemove)
            {
                BumpMutationVersionLocked(k);
                if (_map.Remove(k, out var node))
                {
                    _currentTotalEntries -= node.Value.EntryWeight;
                    _lru.Remove(node);
                    Interlocked.Increment(ref _invalidations);
                }
            }
            onInvalidatedLocked?.Invoke();
        }
    }

    public void InvalidateSite(string siteKey, Action? onInvalidatedLocked = null)
    {
        lock (_sync)
        {
            _clearEpoch++;
            var toRemove = _map.Keys
                .Where(k => string.Equals(k.Scope.SiteKey, siteKey, StringComparison.Ordinal))
                .ToList();
            foreach (var k in toRemove)
            {
                BumpMutationVersionLocked(k);
                if (_map.Remove(k, out var node))
                {
                    _currentTotalEntries -= node.Value.EntryWeight;
                    _lru.Remove(node);
                    Interlocked.Increment(ref _invalidations);
                }
            }
            onInvalidatedLocked?.Invoke();
        }
    }

    public void ClearAll(Action? onInvalidatedLocked = null)
    {
        lock (_sync)
        {
            _clearEpoch++;
            int removed = _map.Count;
            _map.Clear();
            _lru.Clear();
            _dirMutationVersions.Clear();
            _dirMutationOrder.Clear();
            _minValidGenerationBySite.Clear();
            _currentTotalEntries = 0;
            if (removed > 0) Interlocked.Add(ref _invalidations, removed);
            onInvalidatedLocked?.Invoke();
        }
    }

    private void EnforceBoundsLocked()
    {
        while ((_map.Count > _maxDirectories || _currentTotalEntries > _maxTotalEntries) && _lru.Count > 0)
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
/// v2.4.0 / v2.4.4 (P2-03): 通信環境 (実測RTT・ファイル密度・実サーバー対応機能・ディレクトリ規模・失敗率) に応じた自動最適化方針。
/// </summary>
public sealed record AdaptiveCommandDecision(
    bool Enabled,
    bool PreferDirectoryListingPreScan,
    bool EnableSingleFlightCoalescing,
    bool EnablePreSwapAtomicProbeDeduplication,
    bool EnableCapabilitySkipping,
    bool ServerSupportsStructuredListing,
    string StrategySummary)
{
    public static AdaptiveCommandDecision Disabled { get; } = new(
        Enabled: false,
        PreferDirectoryListingPreScan: false,
        EnableSingleFlightCoalescing: false,
        EnablePreSwapAtomicProbeDeduplication: false,
        EnableCapabilitySkipping: false,
        ServerSupportsStructuredListing: false,
        StrategySummary: "Disabled (v2.3 legacy command path)");
}

/// <summary>
/// v2.4.8 (P2-03): 接続先・ディレクトリ単位の軽量な観測規模統計キャッシュ（上限 1,024 件・TTL 15 分）。
/// キャッシュ上限超過により格納拒否された巨大フォルダの観測件数も保持し、次回 PreScan 実行前の判断へ活用する。
/// </summary>
public sealed class SiteDirectoryScaleCache
{
    public const int DefaultMaxEntries = 1024;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(15);

    public readonly record struct DirectoryScaleObservation(
        int EntryCount,
        double ListingDurationMs,
        bool WasOversized,
        DateTime ObservedAtUtc);

    private readonly object _sync = new();
    private readonly int _maxEntries;
    private readonly TimeSpan _ttl;
    private readonly Func<DateTime> _utcNow;
    private readonly Dictionary<(string SiteKey, string DirectoryPath), LinkedListNode<((string SiteKey, string DirectoryPath) Key, DirectoryScaleObservation Obs)>> _map = new();
    private readonly LinkedList<((string SiteKey, string DirectoryPath) Key, DirectoryScaleObservation Obs)> _lru = new();

    public SiteDirectoryScaleCache(int maxEntries = DefaultMaxEntries, TimeSpan? ttl = null, Func<DateTime>? utcNow = null)
    {
        _maxEntries = Math.Max(16, maxEntries);
        _ttl = ttl ?? DefaultTtl;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public int EntryCount { get { lock (_sync) return _map.Count; } }

    public void RecordDirectoryObservation(string siteKey, string directoryPath, int entryCount, double listingDurationMs, bool wasOversized = false)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return;
        string normDir = FtpTransferEngine.NormalizeRemotePath(directoryPath);
        var key = (siteKey, normDir);
        var obs = new DirectoryScaleObservation(Math.Max(0, entryCount), Math.Max(0.0, listingDurationMs), wasOversized, _utcNow());
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                existing.Value = (key, obs);
                _lru.Remove(existing);
                _lru.AddFirst(existing);
            }
            else
            {
                var node = new LinkedListNode<((string SiteKey, string DirectoryPath) Key, DirectoryScaleObservation Obs)>((key, obs));
                _map[key] = node;
                _lru.AddFirst(node);
                while (_map.Count > _maxEntries && _lru.Last != null)
                {
                    var tail = _lru.Last;
                    _lru.RemoveLast();
                    _map.Remove(tail.Value.Key);
                }
            }
        }
    }

    public bool TryEstimateKnownDirectoryScale(
        string siteKey,
        IEnumerable<string> targetDirectories,
        out int avgObservedEntries,
        out int maxObservedEntries,
        out double? avgListingDurationMs,
        out bool anyPreviouslyOversized)
    {
        avgObservedEntries = 0;
        maxObservedEntries = 0;
        avgListingDurationMs = null;
        anyPreviouslyOversized = false;
        if (string.IsNullOrWhiteSpace(siteKey) || targetDirectories == null) return false;

        DateTime now = _utcNow();
        long totalEntries = 0;
        double totalMs = 0.0;
        int matched = 0;
        lock (_sync)
        {
            foreach (string rawDir in targetDirectories)
            {
                string normDir = FtpTransferEngine.NormalizeRemotePath(rawDir);
                var key = (siteKey, normDir);
                if (!_map.TryGetValue(key, out var node)) continue;
                if (now - node.Value.Obs.ObservedAtUtc > _ttl)
                {
                    _lru.Remove(node);
                    _map.Remove(key);
                    continue;
                }
                _lru.Remove(node);
                _lru.AddFirst(node);
                var obs = node.Value.Obs;
                totalEntries += obs.EntryCount;
                if (obs.EntryCount > maxObservedEntries) maxObservedEntries = obs.EntryCount;
                totalMs += obs.ListingDurationMs;
                if (obs.WasOversized) anyPreviouslyOversized = true;
                matched++;
            }
        }

        if (matched == 0) return false;
        avgObservedEntries = (int)Math.Min(int.MaxValue, totalEntries / matched);
        avgListingDurationMs = totalMs / matched;
        return true;
    }

    public void InvalidateSite(string siteKey)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return;
        lock (_sync)
        {
            var keys = _map.Keys.Where(k => string.Equals(k.SiteKey, siteKey, StringComparison.Ordinal)).ToList();
            foreach (var k in keys)
            {
                if (_map.Remove(k, out var node)) _lru.Remove(node);
            }
        }
    }

    public void ClearAll()
    {
        lock (_sync)
        {
            _map.Clear();
            _lru.Clear();
        }
    }
}

/// <summary>
/// v2.4.8 (P2-04): PreScan / Backup / Transfer の全フェーズを通じて、イベントを配列へ蓄積せず
/// O(コマンド種別数) の定数メモリでストリーミング集計する軽量ワイヤテレメトリ集計器。
/// </summary>
public sealed class StreamingWireTelemetryAggregator
{
    // [0]=sentCount, [1]=replyCount, [2]=finalReplyCount, [3]=initialTicks, [4]=totalTicks, [5]=ok, [6]=4xx, [7]=5xx, [8]=hasSynthetic
    private readonly ConcurrentDictionary<string, long[]> _wireCmdStats = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _phaseWireSentCounts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _wire5xxBreakdown = new(StringComparer.OrdinalIgnoreCase);

    public void Record(WireCommandObservation obs)
    {
        if (string.IsNullOrWhiteSpace(obs.CommandVerb)) return;
        string verb = obs.CommandVerb.Trim().ToUpperInvariant();
        long[] bucket = _wireCmdStats.GetOrAdd(verb, _ => new long[9]);
        if (obs.IsSyntheticStatusCode) Interlocked.Exchange(ref bucket[8], 1);
        if (obs.IsCommandSent)
        {
            Interlocked.Increment(ref bucket[0]);
            string phase = string.IsNullOrWhiteSpace(obs.Phase) ? "Transfer" : obs.Phase;
            _phaseWireSentCounts.AddOrUpdate(phase, 1, (_, prev) => prev + 1);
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
                string tag = obs.IsSyntheticStatusCode ? $"{verb}:syn_{obs.ReplyCode}" : $"{verb}:{obs.ReplyCode}";
                _wire5xxBreakdown.AddOrUpdate(tag, 1, (_, prev) => prev + 1);
            }
            else if (obs.ReplyCode > 0)
            {
                Interlocked.Increment(ref bucket[5]);
            }
        }
    }

    public (Dictionary<string, AutoCommand2WireCommandStat> Breakdown,
            Dictionary<string, int> Err5xx,
            Dictionary<string, int> PhaseSentCounts,
            int TotalReplies,
            int TotalFinalReplies) BuildSnapshot()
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
            bool hasSyn = Interlocked.Read(ref kv.Value[8]) != 0;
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
                (int)Math.Min(int.MaxValue, r5),
                ContainsSyntheticStatusCodes: hasSyn);
        }
        return (
            cmdMap,
            new Dictionary<string, int>(_wire5xxBreakdown, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, int>(_phaseWireSentCounts, StringComparer.Ordinal),
            totalReplies,
            totalFinalReplies);
    }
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
        int estimatedAverageDirectorySize = 0,
        bool directoryScaleKnown = false,
        double? observedListingCostMs = null,
        bool anyPreviouslyOversizedDirectory = false)
    {
        if (!enabled) return AdaptiveCommandDecision.Disabled;

        int safeDirs = Math.Max(1, uniqueParentDirectoryCount);
        double filesPerDir = totalJobs / (double)safeDirs;
        bool hasMeasuredRtt = measuredRttMs.HasValue && measuredRttMs.Value >= 0.0;
        double rtt = hasMeasuredRtt ? measuredRttMs!.Value : 20.0;
        bool highLatency = rtt >= 25.0;
        bool effectiveScaleKnown = directoryScaleKnown || estimatedAverageDirectorySize > 0 || anyPreviouslyOversizedDirectory;
        bool veryLargeSparseDir = (anyPreviouslyOversizedDirectory && filesPerDir < 16.0) ||
                                  (estimatedAverageDirectorySize >= 5000 && filesPerDir < 4.0) ||
                                  (observedListingCostMs.HasValue && observedListingCostMs.Value >= 1500.0 && filesPerDir < 4.0);
        bool unstableServer = recentFailureRate >= 0.25;

        bool preferPreScan = !protocol.IsS3() &&
                             totalJobs > 1 &&
                             !veryLargeSparseDir &&
                             !unstableServer &&
                             (filesPerDir >= 1.5 || (highLatency && serverSupportsStructuredListing && filesPerDir >= 1.1));

        string listKind = serverSupportsStructuredListing ? "Structured" : "BasicList";
        string rttTag = hasMeasuredRtt ? $"rtt:{rtt:0.0}ms" : "rtt:unmeasured";
        string scaleTag = effectiveScaleKnown
            ? (anyPreviouslyOversizedDirectory ? "scale:oversized" : $"scale:avg{estimatedAverageDirectorySize}")
            : "scale:unknown";
        string summary = preferPreScan
            ? (highLatency
                ? $"HighLatency-BatchListing({listKind},{rttTag},{scaleTag})+SingleFlight+AtomicPreSwap"
                : $"BatchListing({listKind},{rttTag},{scaleTag})+SingleFlight+AtomicPreSwap")
            : $"TargetedProbe({listKind},{rttTag},{scaleTag})+SingleFlight+AtomicPreSwap";

        return new AdaptiveCommandDecision(
            Enabled: true,
            PreferDirectoryListingPreScan: preferPreScan,
            EnableSingleFlightCoalescing: true,
            EnablePreSwapAtomicProbeDeduplication: true,
            EnableCapabilitySkipping: true,
            ServerSupportsStructuredListing: serverSupportsStructuredListing,
            StrategySummary: summary);
    }
}

/// <summary>
/// v2.4.1 / v2.4.4 (P2-04): コマンド種別別の厳密な実測統計（送信数・全応答数・完了応答数・初期応答待ち・完了待ち・内部分類コード有無を明確分離）。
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
    int Permanent5xxCount,
    bool ContainsSyntheticStatusCodes = false)
{
    public int Count => SentCount;
    public TimeSpan TotalWaitDuration => TotalCompletionDuration;
    public double AverageInitialReplyWaitMs => FinalReplyCount > 0 ? InitialReplyWaitDuration.TotalMilliseconds / FinalReplyCount : 0.0;
    public double AverageWaitMs => FinalReplyCount > 0 ? TotalCompletionDuration.TotalMilliseconds / FinalReplyCount : 0.0;
}

/// <summary>
/// v2.4.0 / v2.4.4 (P2-04): 転送バッチ単位の実測値のみを記録する構造化診断スナップショット。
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
    int StaleCacheStoreRejections = 0,
    string ActualStrategyExecuted = "",
    bool ActualPreScanExecuted = false,
    int AtomicSingleRttProbeCount = 0,
    int FallbackMultiRttProbeCount = 0,
    int OversizedDirectoryRejections = 0,
    int MutationVersionEvictions = 0,
    int QuarantinedClientCount = 0,
    IReadOnlyDictionary<string, int>? PhaseWireCommandSentCounts = null)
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

    /// <summary>
    /// v2.5.8 (P2-03): 初回転送と 1 回自動リトライの AutoCommand2Diagnostics を同一計測スコープで正確に統合する。
    /// </summary>
    public AutoCommand2Diagnostics MergeWith(AutoCommand2Diagnostics other)
    {
        if (other == null) return this;

        var mergedReasons = new Dictionary<string, int>(FallbackReasons, StringComparer.Ordinal);
        foreach (var kv in other.FallbackReasons)
        {
            mergedReasons[kv.Key] = mergedReasons.TryGetValue(kv.Key, out int v) ? v + kv.Value : kv.Value;
        }

        var merged5xx = new Dictionary<string, int>(Wire5xxByCommandAndCode, StringComparer.Ordinal);
        foreach (var kv in other.Wire5xxByCommandAndCode)
        {
            merged5xx[kv.Key] = merged5xx.TryGetValue(kv.Key, out int v) ? v + kv.Value : kv.Value;
        }

        var mergedWire = new Dictionary<string, AutoCommand2WireCommandStat>(WireCommandBreakdown, StringComparer.Ordinal);
        foreach (var kv in other.WireCommandBreakdown)
        {
            if (mergedWire.TryGetValue(kv.Key, out var prev))
            {
                mergedWire[kv.Key] = new AutoCommand2WireCommandStat(
                    Command: prev.Command,
                    SentCount: prev.SentCount + kv.Value.SentCount,
                    ReplyCount: prev.ReplyCount + kv.Value.ReplyCount,
                    FinalReplyCount: prev.FinalReplyCount + kv.Value.FinalReplyCount,
                    InitialReplyWaitDuration: prev.InitialReplyWaitDuration + kv.Value.InitialReplyWaitDuration,
                    TotalCompletionDuration: prev.TotalCompletionDuration + kv.Value.TotalCompletionDuration,
                    SuccessCount: prev.SuccessCount + kv.Value.SuccessCount,
                    Transient4xxCount: prev.Transient4xxCount + kv.Value.Transient4xxCount,
                    Permanent5xxCount: prev.Permanent5xxCount + kv.Value.Permanent5xxCount,
                    ContainsSyntheticStatusCodes: prev.ContainsSyntheticStatusCodes || kv.Value.ContainsSyntheticStatusCodes);
            }
            else
            {
                mergedWire[kv.Key] = kv.Value;
            }
        }

        Dictionary<string, int>? mergedPhases = null;
        if (PhaseWireCommandSentCounts != null || other.PhaseWireCommandSentCounts != null)
        {
            mergedPhases = new Dictionary<string, int>(StringComparer.Ordinal);
            if (PhaseWireCommandSentCounts != null)
            {
                foreach (var kv in PhaseWireCommandSentCounts)
                    mergedPhases[kv.Key] = mergedPhases.TryGetValue(kv.Key, out int v) ? v + kv.Value : kv.Value;
            }
            if (other.PhaseWireCommandSentCounts != null)
            {
                foreach (var kv in other.PhaseWireCommandSentCounts)
                    mergedPhases[kv.Key] = mergedPhases.TryGetValue(kv.Key, out int v) ? v + kv.Value : kv.Value;
            }
        }

        return new AutoCommand2Diagnostics(
            Enabled: Enabled || other.Enabled,
            AdaptiveStrategy: AdaptiveStrategy,
            DeduplicatedCommands: DeduplicatedCommands + other.DeduplicatedCommands,
            CoalescedQueries: CoalescedQueries + other.CoalescedQueries,
            MetadataCacheHits: MetadataCacheHits + other.MetadataCacheHits,
            MetadataCacheMisses: MetadataCacheMisses + other.MetadataCacheMisses,
            MetadataCacheInvalidations: MetadataCacheInvalidations + other.MetadataCacheInvalidations,
            MetadataCacheEvictions: MetadataCacheEvictions + other.MetadataCacheEvictions,
            UnsupportedCommandSkips: UnsupportedCommandSkips + other.UnsupportedCommandSkips,
            ConnectionReuses: ConnectionReuses + other.ConnectionReuses,
            FallbackCount: FallbackCount + other.FallbackCount,
            MandatoryFreshSafetyChecks: MandatoryFreshSafetyChecks + other.MandatoryFreshSafetyChecks,
            FallbackReasons: mergedReasons,
            WireCommandBreakdown: mergedWire,
            Wire5xxByCommandAndCode: merged5xx,
            MeasurementProtocolScope: MeasurementProtocolScope,
            TotalMeasuredWireReplies: TotalMeasuredWireReplies + other.TotalMeasuredWireReplies,
            TotalMeasuredFinalReplies: TotalMeasuredFinalReplies + other.TotalMeasuredFinalReplies,
            StaleCacheStoreRejections: StaleCacheStoreRejections + other.StaleCacheStoreRejections,
            ActualStrategyExecuted: !string.IsNullOrWhiteSpace(ActualStrategyExecuted) ? ActualStrategyExecuted : other.ActualStrategyExecuted,
            ActualPreScanExecuted: ActualPreScanExecuted || other.ActualPreScanExecuted,
            AtomicSingleRttProbeCount: AtomicSingleRttProbeCount + other.AtomicSingleRttProbeCount,
            FallbackMultiRttProbeCount: FallbackMultiRttProbeCount + other.FallbackMultiRttProbeCount,
            OversizedDirectoryRejections: OversizedDirectoryRejections + other.OversizedDirectoryRejections,
            MutationVersionEvictions: MutationVersionEvictions + other.MutationVersionEvictions,
            QuarantinedClientCount: QuarantinedClientCount + other.QuarantinedClientCount,
            PhaseWireCommandSentCounts: mergedPhases);
    }
}

/// <summary>
/// v2.4.0 / v2.4.4 (P2-01 / P2-02 / P2-03 / P2-04): 転送バッチ横断の統合最適化コンテキスト。
/// ・隔離中クライアント管理 (QuarantineClientUntilCompleted) により、キャンセル後 250ms 超過した接続のプール返却・再利用を遮断し、
///   操作完了を非同期に待機してから安全に Dispose する。
/// ・フェーズ別 (PreScan / Backup / Transfer) の実送信コマンド数を重複なしで集計する。
/// </summary>
public sealed class AutoCommand2SessionContext
{
    private readonly StreamingWireTelemetryAggregator _wireAggregator;
    private readonly ConcurrentDictionary<string, int> _fallbackReasons = new(StringComparer.Ordinal);
    private readonly object _quarantineSync = new();
    private readonly HashSet<IRemoteStorageClient> _quarantinedClients = new(ReferenceEqualityComparer.Instance);

    private readonly long _baseCacheHits;
    private readonly long _baseCacheMisses;
    private readonly long _baseCacheInvalidations;
    private readonly long _baseCacheEvictions;
    private readonly long _baseStaleRejections;
    private readonly long _baseOversizedRejections;
    private readonly long _baseMutationVerEvictions;

    private int _deduplicatedCommands;
    private int _coalescedQueries;
    private int _unsupportedCommandSkips;
    private int _connectionReuses;
    private int _fallbackCount;
    private int _mandatoryFreshSafetyChecks;
    private int _atomicSingleRttProbes;
    private int _fallbackMultiRttProbes;
    private int _quarantinedClientCount;
    private long _activeGeneration;
    private bool _actualPreScanExecuted;
    private string _actualStrategyExecuted = "";

    public bool Enabled { get; }
    public FtpConnectionInfo ConnectionInfo { get; }
    public string MeasurementProtocolScope { get; }
    public BoundedSmartMetadataCache.ScopeIdentity Scope
        => BoundedSmartMetadataCache.ScopeIdentity.FromConnection(ConnectionInfo, Volatile.Read(ref _activeGeneration));
    public BoundedSmartMetadataCache MetadataCache { get; }
    public SiteCapabilityRegistry Capabilities { get; }
    public SingleFlightCoalescer<string, FtpListItem[]> ListingCoalescer { get; } = new(StringComparer.Ordinal);
    internal SingleFlightCoalescer<string, (FtpListItem[] Items, bool HasDotVisibility)> ExistenceListingCoalescer { get; } = new(StringComparer.Ordinal);
    public SingleFlightCoalescer<string, bool> DirectoryEnsureCoalescer { get; } = new(StringComparer.Ordinal);
    public SingleFlightCoalescer<string, RemoteFileMetadataProbe> MetadataProbeCoalescer { get; } = new(StringComparer.Ordinal);
    public AdaptiveCommandDecision Decision { get; private set; }

    public AutoCommand2SessionContext(
        bool enabled,
        FtpConnectionInfo connInfo,
        long connectionGeneration,
        SiteCapabilityRegistry? sharedCapabilities = null,
        BoundedSmartMetadataCache? batchCache = null,
        AdaptiveCommandDecision? initialDecision = null,
        string? measurementScopeOverride = null,
        StreamingWireTelemetryAggregator? sharedWireAggregator = null)
    {
        Enabled = enabled;
        ConnectionInfo = connInfo;
        _activeGeneration = connectionGeneration;
        _wireAggregator = sharedWireAggregator ?? new StreamingWireTelemetryAggregator();
        MeasurementProtocolScope = measurementScopeOverride ?? (connInfo.Encryption.IsFtpFamily()
            ? "FTP/FTPS Wire Commands [Transfer]"
            : $"{connInfo.Encryption} Probed Operations [Synthetic Status Codes]");
        Capabilities = sharedCapabilities ?? new SiteCapabilityRegistry();
        MetadataCache = batchCache ?? new BoundedSmartMetadataCache();
        _baseCacheHits = MetadataCache.HitCount;
        _baseCacheMisses = MetadataCache.MissCount;
        _baseCacheInvalidations = MetadataCache.InvalidationCount;
        _baseCacheEvictions = MetadataCache.EvictionCount;
        _baseStaleRejections = MetadataCache.StaleStoreRejectionCount;
        _baseOversizedRejections = MetadataCache.OversizedListingRejectionCount;
        _baseMutationVerEvictions = MetadataCache.MutationVersionEvictionCount;
        Decision = initialDecision ?? (enabled
            ? AdaptiveCommandPolicy.Evaluate(true, connInfo.Encryption, 1, 1, null, true)
            : AdaptiveCommandDecision.Disabled);
        _actualStrategyExecuted = Decision.StrategySummary;
    }

    public void UpdateAdaptiveDecision(AdaptiveCommandDecision decision, bool actualPreScanExecuted, string? preScanInitialStrategy = null)
    {
        Decision = decision;
        _actualPreScanExecuted = actualPreScanExecuted;
        string actualPreTag = actualPreScanExecuted ? "PreScanExecuted" : "PreScanSkipped";
        string executedBase = !string.IsNullOrWhiteSpace(preScanInitialStrategy) ? preScanInitialStrategy! : decision.StrategySummary;
        _actualStrategyExecuted = decision.Enabled
            ? $"{executedBase} [{actualPreTag}]"
            : decision.StrategySummary;
    }

    internal void QuarantineClientUntilCompleted(
        IRemoteStorageClient client,
        Task pendingOperation,
        Action<IRemoteStorageClient>? onDisposed = null,
        TimeSpan? maxWaitBeforeForceDispose = null)
    {
        if (client == null) return;
        bool added;
        lock (_quarantineSync)
        {
            added = _quarantinedClients.Add(client);
            if (added)
            {
                Interlocked.Increment(ref _quarantinedClientCount);
            }
        }
        if (!added) return;
        _ = DisposeQuarantinedAfterCompletionAsync(
            client,
            pendingOperation ?? Task.CompletedTask,
            onDisposed,
            maxWaitBeforeForceDispose ?? TimeSpan.FromSeconds(30));
    }

    private async Task DisposeQuarantinedAfterCompletionAsync(
        IRemoteStorageClient client,
        Task pendingOperation,
        Action<IRemoteStorageClient>? onDisposed,
        TimeSpan maxWaitBeforeForceDispose)
    {
        try
        {
            if (!pendingOperation.IsCompleted && maxWaitBeforeForceDispose > TimeSpan.Zero)
            {
                await Task.WhenAny(pendingOperation, Task.Delay(maxWaitBeforeForceDispose)).ConfigureAwait(false);
            }
            else
            {
                await pendingOperation.ConfigureAwait(false);
            }
        }
        catch { }
        try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
        lock (_quarantineSync)
        {
            _quarantinedClients.Remove(client);
        }
        try { onDisposed?.Invoke(client); } catch { }
    }

    internal bool IsClientQuarantined(IRemoteStorageClient? client)
    {
        if (client == null) return false;
        lock (_quarantineSync)
        {
            return _quarantinedClients.Contains(client);
        }
    }

    public void RecordProbeOutcome(bool fromSingleAtomicCommand)
    {
        if (fromSingleAtomicCommand) Interlocked.Increment(ref _atomicSingleRttProbes);
        else Interlocked.Increment(ref _fallbackMultiRttProbes);
    }

    public void NotifyConnectionGenerationChanged(long newGeneration)
    {
        while (true)
        {
            long cur = Volatile.Read(ref _activeGeneration);
            if (newGeneration <= cur) return;
            if (Interlocked.CompareExchange(ref _activeGeneration, newGeneration, cur) == cur)
            {
                MetadataCache.InvalidateScopeGeneration(
                    FtpTransferEngine.BuildSiteKey(ConnectionInfo), newGeneration - 1);
                ListingCoalescer.ClearAll();
        ExistenceListingCoalescer.ClearAll();
            ExistenceListingCoalescer.ClearAll();
                ExistenceListingCoalescer.ClearAll();
                DirectoryEnsureCoalescer.ClearAll();
                MetadataProbeCoalescer.ClearAll();
                return;
            }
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

    public void RecordWireObservation(WireCommandObservation obs)
        => _wireAggregator.Record(obs);

    public void RecordWireCommandDetail(string commandVerb, int replyCode, TimeSpan elapsed)
    {
        RecordWireObservation(new WireCommandObservation(commandVerb, IsCommandSent: true, 0, false, TimeSpan.Zero, TimeSpan.Zero));
        RecordWireObservation(new WireCommandObservation(commandVerb, IsCommandSent: false, replyCode, IsFinalReply: true, elapsed, elapsed));
    }

    public void InvalidateMutatedPath(string remotePath, bool includeSubtree = false)
    {
        if (string.IsNullOrWhiteSpace(remotePath)) return;
        string norm = FtpTransferEngine.NormalizeRemotePath(remotePath);
        int slash = norm.LastIndexOf('/');
        string parent = slash > 0 ? norm[..slash] : "/";
        if (includeSubtree)
        {
            MetadataCache.InvalidateSubtree(Scope, norm);
            MetadataCache.InvalidateDirectory(Scope, parent);
            ListingCoalescer.ClearAll();
        ExistenceListingCoalescer.ClearAll();
            ExistenceListingCoalescer.ClearAll();
            DirectoryEnsureCoalescer.ClearAll();
            MetadataProbeCoalescer.ClearAll();
            return;
        }
        MetadataCache.InvalidatePath(Scope, norm);
        ListingCoalescer.InvalidateKey(norm);
        ListingCoalescer.InvalidateKey(parent);
        ExistenceListingCoalescer.InvalidateKey(norm);
        ExistenceListingCoalescer.InvalidateKey(parent);
        DirectoryEnsureCoalescer.InvalidateKey(norm);
        DirectoryEnsureCoalescer.InvalidateKey(parent);
        MetadataProbeCoalescer.InvalidateKey(norm);
    }

    public void InvalidateMutatedDirectory(string remoteDir, bool includeSubtree = false)
    {
        if (string.IsNullOrWhiteSpace(remoteDir)) return;
        string norm = FtpTransferEngine.NormalizeRemotePath(remoteDir);
        if (includeSubtree)
        {
            MetadataCache.InvalidateSubtree(Scope, norm);
            ListingCoalescer.ClearAll();
        ExistenceListingCoalescer.ClearAll();
            ExistenceListingCoalescer.ClearAll();
            DirectoryEnsureCoalescer.ClearAll();
            MetadataProbeCoalescer.ClearAll();
            return;
        }
        MetadataCache.InvalidateDirectory(Scope, norm);
        ListingCoalescer.InvalidateKey(norm);
        ExistenceListingCoalescer.InvalidateKey(norm);
        DirectoryEnsureCoalescer.InvalidateKey(norm);
    }

    public void InvalidateAllForSiteMutation()
    {
        MetadataCache.InvalidateSite(FtpTransferEngine.BuildSiteKey(ConnectionInfo));
        ListingCoalescer.ClearAll();
        ExistenceListingCoalescer.ClearAll();
        DirectoryEnsureCoalescer.ClearAll();
        MetadataProbeCoalescer.ClearAll();
    }

    public AutoCommand2Diagnostics BuildDiagnosticsSnapshot()
    {
        var (cmdMap, err5xx, phaseSentCounts, totalReplies, totalFinalReplies) = _wireAggregator.BuildSnapshot();

        long deltaHits = Math.Max(0, MetadataCache.HitCount - _baseCacheHits);
        long deltaMisses = Math.Max(0, MetadataCache.MissCount - _baseCacheMisses);
        long deltaInv = Math.Max(0, MetadataCache.InvalidationCount - _baseCacheInvalidations);
        long deltaEvict = Math.Max(0, MetadataCache.EvictionCount - _baseCacheEvictions);
        long deltaStale = Math.Max(0, MetadataCache.StaleStoreRejectionCount - _baseStaleRejections);
        long deltaOversized = Math.Max(0, MetadataCache.OversizedListingRejectionCount - _baseOversizedRejections);
        long deltaMutEvict = Math.Max(0, MetadataCache.MutationVersionEvictionCount - _baseMutationVerEvictions);

        string scopeLabel = phaseSentCounts.Count > 1
            ? $"{MeasurementProtocolScope.Split('[')[0].Trim()} [{string.Join("+", phaseSentCounts.Keys.OrderBy(k => k, StringComparer.Ordinal))}]"
            : MeasurementProtocolScope;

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
            Wire5xxByCommandAndCode: err5xx,
            MeasurementProtocolScope: scopeLabel,
            TotalMeasuredWireReplies: totalReplies,
            TotalMeasuredFinalReplies: totalFinalReplies,
            StaleCacheStoreRejections: (int)Math.Min(int.MaxValue, deltaStale),
            ActualStrategyExecuted: _actualStrategyExecuted,
            ActualPreScanExecuted: _actualPreScanExecuted,
            AtomicSingleRttProbeCount: Volatile.Read(ref _atomicSingleRttProbes),
            FallbackMultiRttProbeCount: Volatile.Read(ref _fallbackMultiRttProbes),
            OversizedDirectoryRejections: (int)Math.Min(int.MaxValue, deltaOversized),
            MutationVersionEvictions: (int)Math.Min(int.MaxValue, deltaMutEvict),
            QuarantinedClientCount: Volatile.Read(ref _quarantinedClientCount),
            PhaseWireCommandSentCounts: phaseSentCounts);
    }
}
