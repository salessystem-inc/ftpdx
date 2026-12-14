using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using FluentFTP;
using FluentFTP.Exceptions;

namespace FTPDX;

/// <summary>
/// P2-04 (v1.5.2): 接続数・レート制限エラーと一時的な通信混雑を分離するための分類。
/// ・ConfirmedServerLimit: サーバー固有の同時接続上限・レート制限（30 分 TTL の学習キャッシュへ永続記憶）
/// ・TemporaryCongestion: 一時的なソケット切断・503 等（現バッチのみ一時減速し、学習キャッシュは汚染しない）
/// </summary>
public enum ConcurrencyErrorSeverity
{
    None = 0,
    TemporaryCongestion = 1,
    ConfirmedServerLimit = 2
}

/// <summary>
/// P2-03 (v1.5.2): ワーカー初期接続の構造化結果種別。
/// 認証失敗・セキュリティ拒否・上限縮小中止ではワーカー再試行および自動補充を即時停止する。
/// </summary>
public enum WorkerConnectOutcomeKind
{
    Succeeded = 0,
    AuthenticationFailed = 1,
    SecurityRejected = 2,
    ConcurrencyLimited = 3,
    AbortedByLimit = 4,
    TransientFailed = 5,
    Canceled = 6
}

public sealed record WorkerConnectResult<TClient>(
    WorkerConnectOutcomeKind Outcome,
    TClient? Client = default,
    string? ErrorMessage = null) where TClient : class
{
    public bool IsSucceeded => Outcome == WorkerConnectOutcomeKind.Succeeded && Client != null;
}

public sealed record ThrottleAdjustmentResult(
    bool Applied,
    int PreviousLimit,
    int NewLimit,
    bool ShouldPersistLearnedCap,
    bool Coalesced);

public sealed record WorkerJobResult<TClient>(
    TClient UpdatedClient,
    bool CompletedForRampUp,
    bool IsAuthFatal,
    string? AuthFatalMessage = null) where TClient : class;

public sealed record ManagedWorkerPoolSummary(
    int EverConnectedWorkers,
    int SpawnedTotal,
    int ReplacementSpawns,
    int AbortedBeforeConnectCount,
    int MaxConcurrentActive,
    bool AuthFailed,
    bool SecurityRejected,
    string? FatalErrorMessage = null);

/// <summary>
/// v1.5.0 / v1.5.2: プロトコル別の並列数上限・高並列警告閾値・接続制限＆セキュリティ拒否分類を一元管理するポリシー。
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

    /// <summary>
    /// P2-04 (v1.5.2): サーバー固有の明確な接続数・レート制限 (ConfirmedServerLimit) と
    /// 一時的な通信混雑 (TemporaryCongestion) を厳密に区別して分類する。
    /// </summary>
    public static ConcurrencyErrorSeverity ClassifyConcurrencyError(Exception? ex)
    {
        ConcurrencyErrorSeverity highest = ConcurrencyErrorSeverity.None;
        Exception? cur = ex;
        while (cur != null)
        {
            if (cur is FtpCommandException ftpEx)
            {
                string code = (ftpEx.CompletionCode ?? "").Trim();
                if (code == "421") return ConcurrencyErrorSeverity.ConfirmedServerLimit;
                if (ContainsConfirmedServerLimitKeyword(ftpEx.Message)) return ConcurrencyErrorSeverity.ConfirmedServerLimit;
                if (ContainsTemporaryCongestionKeyword(ftpEx.Message)) highest = ConcurrencyErrorSeverity.TemporaryCongestion;
            }
            if (cur is RemoteProtocolRejectionException rejEx)
            {
                string sc = (rejEx.StatusCode ?? "").Trim();
                if (sc is "421" or "429") return ConcurrencyErrorSeverity.ConfirmedServerLimit;
                if (sc == "503")
                {
                    if (ContainsConfirmedServerLimitKeyword(rejEx.Message)) return ConcurrencyErrorSeverity.ConfirmedServerLimit;
                    highest = ConcurrencyErrorSeverity.TemporaryCongestion;
                }
                else if (ContainsConfirmedServerLimitKeyword(rejEx.Message))
                {
                    return ConcurrencyErrorSeverity.ConfirmedServerLimit;
                }
                else if (ContainsTemporaryCongestionKeyword(rejEx.Message))
                {
                    highest = ConcurrencyErrorSeverity.TemporaryCongestion;
                }
            }
            if (cur is SocketException sockEx)
            {
                if (sockEx.SocketErrorCode is SocketError.ConnectionRefused or SocketError.TooManyOpenSockets)
                    return ConcurrencyErrorSeverity.ConfirmedServerLimit;
                if (sockEx.SocketErrorCode == SocketError.ConnectionReset)
                    highest = ConcurrencyErrorSeverity.TemporaryCongestion;
            }
            if (!string.IsNullOrWhiteSpace(cur.Message))
            {
                if (ContainsConfirmedServerLimitKeyword(cur.Message))
                    return ConcurrencyErrorSeverity.ConfirmedServerLimit;
                if (ContainsTemporaryCongestionKeyword(cur.Message))
                    highest = ConcurrencyErrorSeverity.TemporaryCongestion;
            }
            cur = cur.InnerException;
        }
        return highest;
    }

    public static bool IsThrottleOrConnectionLimitError(Exception? ex)
        => ClassifyConcurrencyError(ex) != ConcurrencyErrorSeverity.None;

    /// <summary>
    /// P2-03 (v1.5.2): ホスト鍵不一致・TLS 証明書検証失敗・安全停止例外など、
    /// ワーカー再試行や自動補充を行ってはならないセキュリティ拒否エラーを判定する。
    /// </summary>
    public static bool IsSecurityRejectionConnectError(Exception? ex)
    {
        Exception? cur = ex;
        while (cur != null)
        {
            if (cur is AuthenticationException || cur is NonRetryableTransferException)
                return true;

            string m = (cur.Message ?? "").Trim();
            if (m.Length > 0 &&
                (m.Contains("host key", StringComparison.OrdinalIgnoreCase) ||
                 m.Contains("ホスト鍵", StringComparison.Ordinal) ||
                 m.Contains("fingerprint", StringComparison.OrdinalIgnoreCase) ||
                 m.Contains("certificate", StringComparison.OrdinalIgnoreCase) ||
                 m.Contains("証明書", StringComparison.Ordinal) ||
                 m.Contains("平文 FTP", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            cur = cur.InnerException;
        }
        return false;
    }

    private static bool ContainsConfirmedServerLimitKeyword(string? message)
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
               m.Contains("connection limit", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsTemporaryCongestionKeyword(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        string m = message.Trim();
        return m.Contains("service unavailable", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("503", StringComparison.Ordinal);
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
/// v1.5.0 / v1.5.1 / v1.5.2 看板機能「自動最適並列（Auto-Turbo）」コントローラー＆本番共通ワーカープール制御。
/// ・P2-01 (v1.5.2): 接続予約・接続開始前再確認 (TryCancelConnectingIfExcess)・再接続中管理 (_reconnectingWorkerIds)・
///   稼働中縮退・切断完了までを一貫管理し、上限縮小後に余剰予約ワーカーが不要な接続を開始しない。
/// ・P2-04 (v1.5.2): ConfirmedServerLimit と TemporaryCongestion を分離し、同一障害の重複通知を
///   クールダウン窓 (_throttleCoalesceWindow) で 1 回へ集約して過剰な縮退（8→7→6→5→4）を防止する。
/// </summary>
public sealed class AutoTurboConcurrencyController
{
    public static readonly TimeSpan DefaultThrottleCoalesceWindow = TimeSpan.FromSeconds(2);

    private readonly object _sync = new();
    private readonly Func<DateTime> _utcNowProvider;
    private readonly int _protocolMax;
    private readonly int _rampUpSuccessThreshold;
    private readonly int _rampUpStep;
    private readonly TimeSpan _minRampInterval;
    private readonly TimeSpan _throttleCoalesceWindow;

    private readonly HashSet<int> _connectingWorkerIds = new();
    private readonly HashSet<int> _activeWorkerIds = new();
    private readonly HashSet<int> _reconnectingWorkerIds = new();

    private int _currentLimit;
    private int _effectiveCeiling;
    private int _consecutiveSuccesses;
    private bool _hasLearnedCap;
    private int _peakLimitReached;
    private int _throttleEvents;
    private int _coalescedThrottleEvents;
    private DateTime _lastAdjustUtc;
    private DateTime? _lastThrottleAppliedUtc;

    public AutoTurboConcurrencyController(
        EncryptionOption encryption,
        int totalJobs,
        int? learnedSiteCap = null,
        int? initialWorkersOverride = null,
        int? maxCeilingOverride = null,
        TimeSpan? minRampIntervalOverride = null,
        Func<DateTime>? utcNowProvider = null,
        TimeSpan? throttleCoalesceWindowOverride = null)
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
        _throttleCoalesceWindow = throttleCoalesceWindowOverride ?? DefaultThrottleCoalesceWindow;
        _lastAdjustUtc = _utcNowProvider();
    }

    public int CurrentLimit { get { lock (_sync) return _currentLimit; } }
    public int EffectiveCeiling { get { lock (_sync) return _effectiveCeiling; } }
    public bool HasLearnedCap { get { lock (_sync) return _hasLearnedCap; } }
    public int PeakLimitReached { get { lock (_sync) return _peakLimitReached; } }
    public int ThrottleEvents { get { lock (_sync) return _throttleEvents; } }
    public int CoalescedThrottleEvents { get { lock (_sync) return _coalescedThrottleEvents; } }
    public int ActiveWorkerCount { get { lock (_sync) return _activeWorkerIds.Count; } }
    public int ConnectingWorkerCount { get { lock (_sync) return _connectingWorkerIds.Count; } }
    public int ReconnectingWorkerCount { get { lock (_sync) return _reconnectingWorkerIds.Count; } }
    public int InFlightWorkerCount { get { lock (_sync) return _activeWorkerIds.Count + _connectingWorkerIds.Count + _reconnectingWorkerIds.Count; } }
    public int ProtocolMax => _protocolMax;

    /// <summary>
    /// P2-01 (v1.5.1/v1.5.2): 初期接続スロットを原子確保する。現在の稼働＋接続試行＋再接続数が上限以上なら false を返す。
    /// </summary>
    public bool TryBeginWorkerConnect(int workerId)
    {
        lock (_sync)
        {
            if (_activeWorkerIds.Count + _connectingWorkerIds.Count + _reconnectingWorkerIds.Count >= _currentLimit)
                return false;
            _connectingWorkerIds.Add(workerId);
            return true;
        }
    }

    /// <summary>
    /// P2-01 (v1.5.2): 予約済みの接続待ちワーカーが実際の接続開始前（遅延待機・スロットル待機後）に最新上限を再確認する。
    /// 上限縮小により余剰となっていれば原子的に予約を解除し true（接続中止）を返す。
    /// </summary>
    public bool TryCancelConnectingIfExcess(int workerId)
    {
        lock (_sync)
        {
            if (!_connectingWorkerIds.Contains(workerId)) return false;
            int totalInFlight = _activeWorkerIds.Count + _connectingWorkerIds.Count + _reconnectingWorkerIds.Count;
            if (totalInFlight <= _currentLimit) return false;
            _connectingWorkerIds.Remove(workerId);
            return true;
        }
    }

    public void MarkWorkerConnected(int workerId)
    {
        lock (_sync)
        {
            _connectingWorkerIds.Remove(workerId);
            _reconnectingWorkerIds.Remove(workerId);
            _activeWorkerIds.Add(workerId);
        }
    }

    /// <summary>
    /// P2-02 (v1.5.2): 転送失敗後の再接続中は稼働ワーカー集合から分離し、再接続中集合で追跡する。
    /// </summary>
    public void MarkWorkerReconnecting(int workerId)
    {
        lock (_sync)
        {
            _activeWorkerIds.Remove(workerId);
            _connectingWorkerIds.Remove(workerId);
            _reconnectingWorkerIds.Add(workerId);
        }
    }

    public void MarkWorkerExited(int workerId)
    {
        lock (_sync)
        {
            _connectingWorkerIds.Remove(workerId);
            _activeWorkerIds.Remove(workerId);
            _reconnectingWorkerIds.Remove(workerId);
        }
    }

    public bool ShouldAbortConnectingWorker(int workerId)
    {
        lock (_sync)
        {
            int othersInFlight = _activeWorkerIds.Count + _connectingWorkerIds.Count + _reconnectingWorkerIds.Count
                - (_connectingWorkerIds.Contains(workerId) ? 1 : 0);
            return othersInFlight >= _currentLimit;
        }
    }

    public bool TryRetireIfExcessWorker(int workerId)
    {
        lock (_sync)
        {
            bool tracked = _activeWorkerIds.Contains(workerId) || _reconnectingWorkerIds.Contains(workerId);
            if (!tracked) return false;
            int liveOrReconn = _activeWorkerIds.Count + _reconnectingWorkerIds.Count;
            if (liveOrReconn <= _currentLimit || liveOrReconn <= 1) return false;
            _activeWorkerIds.Remove(workerId);
            _reconnectingWorkerIds.Remove(workerId);
            return true;
        }
    }

    public int ComputeWorkersToSpawn(int remainingPendingJobs)
    {
        lock (_sync)
        {
            if (remainingPendingJobs <= 0) return 0;
            int target = Math.Min(_currentLimit, remainingPendingJobs);
            int inFlight = _activeWorkerIds.Count + _connectingWorkerIds.Count + _reconnectingWorkerIds.Count;
            return Math.Max(0, target - inFlight);
        }
    }

    public (bool Increased, int NewLimit) RecordSuccess()
    {
        lock (_sync)
        {
            _consecutiveSuccesses++;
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

    /// <summary>
    /// P2-04 (v1.5.2): 重複バースト集約付き・重大度分離型の並列減速＆上限学習コア。
    /// ・同一クールダウン窓内の複数ワーカーからの重複通知は 1 回へ集約し、過剰な連続縮小 (8→7→6→5→4) を防ぐ。
    /// ・ConfirmedServerLimit は _effectiveCeiling も引き下げ、ShouldPersistLearnedCap=true で学習キャッシュ保存を指示する。
    /// ・TemporaryCongestion は現バッチの _currentLimit のみ 1 段階一時減速し、ShouldPersistLearnedCap=false として
    ///   30 分キャッシュへの誤学習を防ぎ、回復後の再加速を許可する。
    /// </summary>
    public ThrottleAdjustmentResult RecordThrottleSignal(
        ConcurrencyErrorSeverity severity,
        int? activeWorkerCountHint = null)
    {
        lock (_sync)
        {
            if (severity == ConcurrencyErrorSeverity.None)
            {
                return new ThrottleAdjustmentResult(false, _currentLimit, _currentLimit, false, false);
            }

            DateTime now = _utcNowProvider();
            bool inCoalesceWindow = _lastThrottleAppliedUtc.HasValue &&
                                    _throttleCoalesceWindow > TimeSpan.Zero &&
                                    (now - _lastThrottleAppliedUtc.Value) < _throttleCoalesceWindow;

            if (inCoalesceWindow)
            {
                _coalescedThrottleEvents++;
                _consecutiveSuccesses = 0;
                // 一時混雑の直後に明確なサーバー制限が来た場合のみ、追加減速せずに現在値を学習上限として確定昇格する
                if (severity == ConcurrencyErrorSeverity.ConfirmedServerLimit && !_hasLearnedCap)
                {
                    _effectiveCeiling = Math.Min(_effectiveCeiling, _currentLimit);
                    _hasLearnedCap = true;
                    return new ThrottleAdjustmentResult(true, _currentLimit, _currentLimit, ShouldPersistLearnedCap: true, Coalesced: true);
                }
                return new ThrottleAdjustmentResult(false, _currentLimit, _currentLimit, ShouldPersistLearnedCap: false, Coalesced: true);
            }

            _throttleEvents++;
            _consecutiveSuccesses = 0;
            int prev = _currentLimit;
            int tracked = _activeWorkerIds.Count > 0 ? _activeWorkerIds.Count : _currentLimit;
            int observed = activeWorkerCountHint.HasValue && activeWorkerCountHint.Value >= 1
                ? Math.Min(_currentLimit, activeWorkerCountHint.Value)
                : Math.Min(_currentLimit, tracked);

            int backoffStep = severity == ConcurrencyErrorSeverity.ConfirmedServerLimit && observed >= 10 ? 2 : 1;
            int newSafe = observed <= 1 ? 1 : Math.Max(1, observed - backoffStep);

            _lastThrottleAppliedUtc = now;
            _lastAdjustUtc = now;

            if (severity == ConcurrencyErrorSeverity.ConfirmedServerLimit)
            {
                bool changed = !_hasLearnedCap || newSafe < _currentLimit || newSafe < _effectiveCeiling;
                _currentLimit = Math.Min(_currentLimit, newSafe);
                _effectiveCeiling = Math.Min(_effectiveCeiling, _currentLimit);
                _hasLearnedCap = true;
                return new ThrottleAdjustmentResult(changed, prev, _currentLimit, ShouldPersistLearnedCap: true, Coalesced: false);
            }
            else
            {
                // TemporaryCongestion: 現バッチのみ一時減速し、_effectiveCeiling と学習キャッシュは汚さない
                bool changed = newSafe < _currentLimit;
                _currentLimit = Math.Min(_currentLimit, newSafe);
                return new ThrottleAdjustmentResult(changed, prev, _currentLimit, ShouldPersistLearnedCap: false, Coalesced: false);
            }
        }
    }

    public (bool DecreasedOrLearned, int PreviousLimit, int NewSafeLimit) RecordThrottleOrConnectionLimit(int? activeWorkerCountHint = null)
    {
        var r = RecordThrottleSignal(ConcurrencyErrorSeverity.ConfirmedServerLimit, activeWorkerCountHint);
        return (r.Applied, r.PreviousLimit, r.NewLimit);
    }

    /// <summary>
    /// v1.5.2 本番共通ワーカープール協調エンジン（ExecuteJobsAsync / BackupExistingRemoteFilesBeforeUploadAsync / 回帰テストで完全共用）。
    /// ・P2-01: 遅延・スロットル待機後に TryCancelConnectingIfExcess を再検証して余剰接続を未然防止。
    /// ・P2-02: 再接続状態と稼働状態を分離管理。
    /// ・P2-03: AuthenticationFailed / SecurityRejected では自動補充・再試行を即時停止。
    /// </summary>
    internal static async Task<ManagedWorkerPoolSummary> RunManagedWorkerPoolAsync<TJob, TClient>(
        ChannelReader<TJob> jobReader,
        int totalJobCount,
        int fixedMaxWorkers,
        AutoTurboConcurrencyController? controller,
        Func<CancellationToken, Task>? waitIfGloballyThrottledAsync,
        Func<int, bool, CancellationToken, Task<WorkerConnectResult<TClient>>> connectWorkerAsync,
        Func<TClient, CancellationToken, ValueTask> disposeClientAsync,
        Func<int, TClient, TJob, CancellationToken, Task<WorkerJobResult<TClient>>> processJobAsync,
        Action<string>? onAuthFatal,
        Action<string>? onSecurityRejected,
        Action<int>? onRampUp,
        CancellationToken ct,
        int initialStaggerMs = 80,
        int maxReplacementSpawns = 8) where TClient : class
    {
        int remainingJobs = totalJobCount;
        int everConnectedWorkers = 0;
        int currentActive = 0;
        int maxConcurrentActive = 0;
        int spawnedTotal = 0;
        int replacementSpawns = 0;
        int abortedBeforeConnect = 0;
        int authFailedFlag = 0;
        int securityRejectedFlag = 0;
        string? fatalError = null;
        var poolLock = new object();
        var tasks = new List<Task>();

        void SpawnAdditionalLocked(int count, bool isReplacement, bool initialBatch)
        {
            for (int i = 0; i < count; i++)
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref authFailedFlag) != 0 || Volatile.Read(ref securityRejectedFlag) != 0)
                    break;
                if (isReplacement)
                {
                    if (replacementSpawns >= maxReplacementSpawns) break;
                    replacementSpawns++;
                }
                int wid = spawnedTotal++;
                if (controller != null && !controller.TryBeginWorkerConnect(wid))
                {
                    spawnedTotal--;
                    if (isReplacement) replacementSpawns--;
                    break;
                }
                tasks.Add(RunWorkerAsync(wid, initialBatch));
            }
        }

        async Task RunWorkerAsync(int wid, bool initialBatch)
        {
            TClient? client = null;
            bool countedActive = false;
            try
            {
                if (initialBatch && wid > 0 && initialStaggerMs > 0)
                {
                    await Task.Delay(wid * initialStaggerMs, ct);
                }
                if (waitIfGloballyThrottledAsync != null)
                {
                    await waitIfGloballyThrottledAsync(ct);
                }

                // P2-01 (v1.5.2): 接続開始直前に最新並列上限を再確認し、縮退で余剰になった予約接続を中止する
                if (controller != null && controller.TryCancelConnectingIfExcess(wid))
                {
                    Interlocked.Increment(ref abortedBeforeConnect);
                    return;
                }
                if (ct.IsCancellationRequested || Volatile.Read(ref authFailedFlag) != 0 || Volatile.Read(ref securityRejectedFlag) != 0)
                {
                    return;
                }

                var connectRes = await connectWorkerAsync(wid, initialBatch, ct);
                if (!connectRes.IsSucceeded || connectRes.Client == null)
                {
                    controller?.MarkWorkerExited(wid);
                    if (connectRes.Outcome == WorkerConnectOutcomeKind.AuthenticationFailed)
                    {
                        Interlocked.CompareExchange(ref fatalError, connectRes.ErrorMessage, null);
                        if (Interlocked.Exchange(ref authFailedFlag, 1) == 0)
                        {
                            onAuthFatal?.Invoke(connectRes.ErrorMessage ?? "認証に失敗しました。");
                        }
                        return;
                    }
                    if (connectRes.Outcome == WorkerConnectOutcomeKind.SecurityRejected)
                    {
                        Interlocked.CompareExchange(ref fatalError, connectRes.ErrorMessage, null);
                        if (Interlocked.Exchange(ref securityRejectedFlag, 1) == 0)
                        {
                            onSecurityRejected?.Invoke(connectRes.ErrorMessage ?? "セキュリティ検証により接続が拒否されました。");
                        }
                        return;
                    }
                    if (connectRes.Outcome == WorkerConnectOutcomeKind.AbortedByLimit)
                    {
                        Interlocked.Increment(ref abortedBeforeConnect);
                        return;
                    }
                    // TransientFailed のみ上限内で有界補充を行う（ConcurrencyLimited / Canceled では補充しない）
                    if (connectRes.Outcome == WorkerConnectOutcomeKind.TransientFailed &&
                        controller != null &&
                        !ct.IsCancellationRequested &&
                        Volatile.Read(ref authFailedFlag) == 0 &&
                        Volatile.Read(ref securityRejectedFlag) == 0)
                    {
                        lock (poolLock)
                        {
                            int need = controller.ComputeWorkersToSpawn(Volatile.Read(ref remainingJobs));
                            if (need > 0) SpawnAdditionalLocked(need, isReplacement: true, initialBatch: false);
                        }
                    }
                    return;
                }

                client = connectRes.Client;
                controller?.MarkWorkerConnected(wid);
                Interlocked.Increment(ref everConnectedWorkers);
                countedActive = true;
                int nowAct = Interlocked.Increment(ref currentActive);
                int prevMax;
                do
                {
                    prevMax = Volatile.Read(ref maxConcurrentActive);
                    if (nowAct <= prevMax) break;
                } while (Interlocked.CompareExchange(ref maxConcurrentActive, nowAct, prevMax) != prevMax);

                while (await jobReader.WaitToReadAsync(ct))
                {
                    if (Volatile.Read(ref authFailedFlag) != 0 || Volatile.Read(ref securityRejectedFlag) != 0)
                        break;
                    if (controller != null && controller.TryRetireIfExcessWorker(wid))
                        break;
                    if (!jobReader.TryRead(out var job))
                        continue;

                    Interlocked.Decrement(ref remainingJobs);
                    if (waitIfGloballyThrottledAsync != null)
                    {
                        await waitIfGloballyThrottledAsync(ct);
                    }

                    var jobRes = await processJobAsync(wid, client, job, ct);
                    client = jobRes.UpdatedClient;

                    if (jobRes.IsAuthFatal)
                    {
                        Interlocked.CompareExchange(ref fatalError, jobRes.AuthFatalMessage, null);
                        if (Interlocked.Exchange(ref authFailedFlag, 1) == 0)
                        {
                            onAuthFatal?.Invoke(jobRes.AuthFatalMessage ?? "認証エラー(530)を検知しました。");
                        }
                        break;
                    }

                    if (jobRes.CompletedForRampUp && controller != null)
                    {
                        var (increased, newLim) = controller.RecordSuccess();
                        if (increased)
                        {
                            lock (poolLock)
                            {
                                int toAdd = controller.ComputeWorkersToSpawn(Volatile.Read(ref remainingJobs));
                                if (toAdd > 0) SpawnAdditionalLocked(toAdd, isReplacement: false, initialBatch: false);
                            }
                            onRampUp?.Invoke(newLim);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (countedActive) Interlocked.Decrement(ref currentActive);
                controller?.MarkWorkerExited(wid);
                if (client != null)
                {
                    try { await disposeClientAsync(client, CancellationToken.None); } catch { }
                }
            }
        }

        int initialCount = controller != null
            ? Math.Min(controller.CurrentLimit, Math.Max(1, totalJobCount))
            : Math.Min(Math.Max(1, fixedMaxWorkers), Math.Max(1, totalJobCount));

        lock (poolLock)
        {
            SpawnAdditionalLocked(initialCount, isReplacement: false, initialBatch: true);
        }

        while (true)
        {
            Task[] snapshot;
            lock (poolLock) snapshot = tasks.Where(t => !t.IsCompleted).ToArray();
            if (snapshot.Length == 0) break;
            await Task.WhenAll(snapshot);
        }

        return new ManagedWorkerPoolSummary(
            EverConnectedWorkers: Volatile.Read(ref everConnectedWorkers),
            SpawnedTotal: spawnedTotal,
            ReplacementSpawns: replacementSpawns,
            AbortedBeforeConnectCount: Volatile.Read(ref abortedBeforeConnect),
            MaxConcurrentActive: Volatile.Read(ref maxConcurrentActive),
            AuthFailed: Volatile.Read(ref authFailedFlag) != 0,
            SecurityRejected: Volatile.Read(ref securityRejectedFlag) != 0,
            FatalErrorMessage: fatalError);
    }

    /// <summary>
    /// 既存テスト互換の簡易ラッパー（内部で本番同一の RunManagedWorkerPoolAsync を直接実行する）。
    /// </summary>
    internal static async Task<(int Completed, int MaxConcurrentActive, int SpawnedTotal)> RunElasticWorkerPoolCoreAsync<TJob>(
        IReadOnlyList<TJob> jobs,
        AutoTurboConcurrencyController controller,
        Func<int, CancellationToken, Task<bool>> connectWorkerAsync,
        Func<int, TJob, CancellationToken, Task<bool>> processJobAsync,
        CancellationToken ct,
        int maxReplacementSpawns = 8)
    {
        var ch = Channel.CreateUnbounded<TJob>(new UnboundedChannelOptions { SingleWriter = true });
        foreach (var j in jobs) ch.Writer.TryWrite(j);
        ch.Writer.Complete();

        int completed = 0;
        var summary = await RunManagedWorkerPoolAsync<TJob, object>(
            jobReader: ch.Reader,
            totalJobCount: jobs.Count,
            fixedMaxWorkers: controller.CurrentLimit,
            controller: controller,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: async (wid, _, tok) =>
            {
                bool ok = await connectWorkerAsync(wid, tok);
                return ok
                    ? new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object())
                    : new WorkerConnectResult<object>(WorkerConnectOutcomeKind.TransientFailed, null, "Simulated connect failure");
            },
            disposeClientAsync: (_, _) => ValueTask.CompletedTask,
            processJobAsync: async (wid, client, job, tok) =>
            {
                bool ok = await processJobAsync(wid, job, tok);
                if (ok) Interlocked.Increment(ref completed);
                return new WorkerJobResult<object>(client, CompletedForRampUp: ok, IsAuthFatal: false);
            },
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: ct,
            initialStaggerMs: 0,
            maxReplacementSpawns: maxReplacementSpawns);

        return (Volatile.Read(ref completed), summary.MaxConcurrentActive, summary.SpawnedTotal);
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
