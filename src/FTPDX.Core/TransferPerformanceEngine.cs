using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using FluentFTP;
using FluentFTP.Exceptions;

namespace FTPDX;

/// <summary>
/// P2-04 (v1.5.2) / P2-05 (v1.5.3): 並列制御エラーの 4 分類。
/// ・ConfirmedServerLimit: サーバー固有の明確な同時接続数・レート制限（30 分 TTL の学習キャッシュへ記憶）
/// ・TemporaryCongestion: 一時的なサービス停止・421 汎用/タイムアウト・接続リセット・503 等（現バッチのみ一時減速）
/// ・ClientResourceExhaustion: ローカル PC 側のソケット/ポート枯渇（現バッチのみ一時減速し、サーバー上限キャッシュは汚染しない）
/// </summary>
public enum ConcurrencyErrorSeverity
{
    None = 0,
    TemporaryCongestion = 1,
    ConfirmedServerLimit = 2,
    ClientResourceExhaustion = 3
}

/// <summary>
/// P2-03 (v1.5.2): ワーカー初期接続の構造化結果種別。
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

/// <summary>
/// P2-01 (v1.5.3): 共通ワーカープールが接続クライアントの所有権を一元保持するスロット。
/// 再接続時に新しいクライアントを生成した直後にスロットへ登録するため、処理途中でキャンセルや例外が発生しても
/// finally で最新のクライアントが確実に解放される（解放漏れゼロ）。
/// </summary>
internal sealed class WorkerClientSlot<TClient> where TClient : class
{
    private readonly object _slotSync = new();
    private readonly Func<TClient, CancellationToken, ValueTask> _disposeAsync;
    private TClient? _current;
    private long _leaseVersion;

    public WorkerClientSlot(TClient? initialClient, Func<TClient, CancellationToken, ValueTask> disposeAsync)
    {
        _current = initialClient;
        _disposeAsync = disposeAsync;
    }

    public TClient? Current { get { lock (_slotSync) return _current; } }
    public long LeaseVersion { get { lock (_slotSync) return _leaseVersion; } }

    /// <summary>
    /// v2.7.16 (F1): ジョブ境界・試行境界・ワーカー終了時にスロットの所有世代を進め、
    /// 期限切れの遅延 fresh 接続が旧世代の採用権で後続ジョブの接続を置換できないよう構造的に防止する。
    /// </summary>
    public long AdvanceLeaseVersion()
    {
        lock (_slotSync)
        {
            return ++_leaseVersion;
        }
    }

    public async Task ReplaceAsync(TClient? newClient, CancellationToken ct = default)
    {
        TClient? previous;
        lock (_slotSync)
        {
            previous = _current;
            _current = newClient;
            _leaseVersion++;
        }
        if (previous != null && !ReferenceEquals(previous, newClient))
        {
            try { await _disposeAsync(previous, ct); } catch { }
        }
    }

    /// <summary>
    /// v2.7.16 (F1): 「期待する旧クライアント一致 かつ 所有世代一致 かつ 追加有効性チェック」を
    /// 単一ロック内で原子的に検証・置換する。期限切れ・別ジョブ移行・ワーカー退出後の遅延採用を完全阻止する。
    /// </summary>
    public async Task<bool> TryReplaceIfCurrentAndVersionAsync(
        TClient? expectedCurrent,
        long expectedLeaseVersion,
        TClient? newClient,
        Func<bool>? isStillAuthorized = null,
        CancellationToken ct = default)
    {
        TClient? previous;
        lock (_slotSync)
        {
            if (_leaseVersion != expectedLeaseVersion || !ReferenceEquals(_current, expectedCurrent))
            {
                return false;
            }
            if (isStillAuthorized != null && !isStillAuthorized())
            {
                return false;
            }
            previous = _current;
            _current = newClient;
            _leaseVersion++;
        }
        if (previous != null && !ReferenceEquals(previous, newClient))
        {
            try { await _disposeAsync(previous, ct); } catch { }
        }
        return true;
    }

    public async Task DisposeCurrentAsync(CancellationToken ct = default)
    {
        TClient? previous;
        lock (_slotSync)
        {
            previous = _current;
            _current = null;
            _leaseVersion++;
        }
        if (previous != null)
        {
            try { await _disposeAsync(previous, ct); } catch { }
        }
    }

    /// <summary>
    /// v2.7.5 (P2-02) / v2.7.16 (F1): 隔離マネージャー (QuarantineClientUntilCompleted) へ破棄責任を一元移管する際に
    /// 二重破棄を避けてスロットから切り離しつつ所有世代を進める。
    /// </summary>
    public TClient? DetachWithoutDispose()
    {
        lock (_slotSync)
        {
            var prev = _current;
            _current = null;
            _leaseVersion++;
            return prev;
        }
    }

    /// <summary>
    /// P2-01 (v2.0.1): 正常完了したワーカー終了時のみアイドルプールへ健全接続を返却し、
    /// 返却できなかった場合は確実に完全破棄する。異常再接続や縮小破棄 (DisposeCurrentAsync / ReplaceAsync) とは完全分離される。
    /// </summary>
    public async Task TryReleaseForReuseOrDisposeAsync(
        Func<TClient, CancellationToken, ValueTask<bool>>? tryReturnForReuseAsync,
        CancellationToken ct = default)
    {
        TClient? previous;
        lock (_slotSync)
        {
            previous = _current;
            _current = null;
            _leaseVersion++;
        }
        if (previous == null) return;
        bool returned = false;
        if (tryReturnForReuseAsync != null)
        {
            try { returned = await tryReturnForReuseAsync(previous, ct); }
            catch { returned = false; }
        }
        if (!returned)
        {
            try { await _disposeAsync(previous, ct); } catch { }
        }
    }
}

public sealed record WorkerJobResult<TClient>(
    TClient? UpdatedClient,
    bool CompletedForRampUp,
    bool IsAuthFatal,
    string? AuthFatalMessage = null,
    bool IsSecurityRejected = false,
    string? SecurityRejectedMessage = null,
    bool RequeueJob = false,
    bool DeferForReverify = false,
    DateTime? DeferReverifyUntilUtc = null,
    bool IsJournalFatal = false,
    string? JournalFatalMessage = null,
    JournalLoadFailureKind JournalFailureKind = JournalLoadFailureKind.None) where TClient : class;

public sealed record ManagedWorkerPoolSummary(
    int EverConnectedWorkers,
    int SpawnedTotal,
    int ReplacementSpawns,
    int AbortedBeforeConnectCount,
    int MaxConcurrentActive,
    bool AuthFailed,
    bool SecurityRejected,
    string? FatalErrorMessage = null,
    IReadOnlyList<Exception>? UnexpectedWorkerExceptions = null,
    int RemainingRequeuedJobs = 0,
    bool ReplacementLimitReached = false,
    string? AuthFailureMessage = null,
    string? SecurityRejectedMessage = null,
    string? UnexpectedExceptionMessage = null,
    string? ReplacementLimitMessage = null,
    int DeferredReverifyScheduledCount = 0,
    int DeferredReverifyExpiredCount = 0,
    bool JournalFatal = false,
    JournalLoadFailureKind JournalFailureKind = JournalLoadFailureKind.None,
    string? JournalFatalMessage = null)
{
    public IReadOnlyList<Exception> UnexpectedExceptions => UnexpectedWorkerExceptions ?? Array.Empty<Exception>();

    /// <summary>
    /// P2-03 (v1.5.5): 複数の異常終了理由が競合した場合でも、重要度順
    /// (認証失敗 &gt; セキュリティ検証拒否 &gt; 予期しないワーカー例外 &gt; 補充上限到達) で一貫した主理由を返す。
    /// </summary>
    public static string? ResolvePrioritizedReason(
        bool authFailed,
        string? authFailureMessage,
        bool securityRejected,
        string? securityRejectedMessage,
        int unexpectedExceptionCount,
        string? unexpectedExceptionMessage,
        bool replacementLimitReached,
        string? replacementLimitMessage)
    {
        if (authFailed && !string.IsNullOrWhiteSpace(authFailureMessage)) return authFailureMessage;
        if (securityRejected && !string.IsNullOrWhiteSpace(securityRejectedMessage)) return securityRejectedMessage;
        if (unexpectedExceptionCount > 0 && !string.IsNullOrWhiteSpace(unexpectedExceptionMessage)) return unexpectedExceptionMessage;
        if (replacementLimitReached && !string.IsNullOrWhiteSpace(replacementLimitMessage)) return replacementLimitMessage;
        return authFailureMessage ?? securityRejectedMessage ?? unexpectedExceptionMessage ?? replacementLimitMessage;
    }
}

/// <summary>
/// P2-02 (v1.6.3): 共通ワーカープールにおける 3 段階並列数調整（提案 → 安全判定 → 確定）の橋渡しレコード。
/// 最適化エンジンは安全判定が許可を返した後にのみ内部状態・ログ・画面表示を確定する。
/// </summary>
public sealed record ManagedThroughputProposal(
    bool HasAdjustmentRequest,
    int RequestedTargetWorkers,
    bool RequiresLimitChange,
    Action<bool, int>? OnSafetyOutcome,
    Func<bool>? IsContextStillValid = null,
    Func<bool, int, bool>? OnSafetyOutcomeWithCommitResult = null);

/// <summary>
/// P2-06 (v1.6.2) / P2-03 (v1.6.3): 手動並列・Auto-Turbo 双方でワーカーの厳密な状態別人数を追跡するランタイムカウンター。
/// ・ConnectingWorkers: 初期接続試行中
/// ・ActiveWorkers (ConnectedHealthyWorkers): 接続済み正常稼働中（再接続中・縮退切断中を厳密除外）
/// ・ProcessingWorkers: 実際にジョブ処理を実行中（再接続中・待機中・切断中を厳密除外）
/// ・ReconnectingWorkers: 転送途中の再接続処理中
/// ・DisconnectingWorkers: 終了／縮退決定後のクライアント切断・解放処理中
/// </summary>
public sealed class WorkerPoolRuntimeCounters
{
    private readonly object _sync = new();
    private readonly HashSet<int> _connectingIds = new();
    private readonly HashSet<int> _activeHealthyIds = new();
    private readonly HashSet<int> _inJobIds = new();
    private readonly HashSet<int> _reconnectingIds = new();
    private readonly HashSet<int> _disconnectingIds = new();
    private int _maxConcurrentActive;
    private int _maxConcurrentProcessing;
    private long _processingChangeSequence;
    private readonly Func<TimeSpan>? _elapsedProvider;
    private Action? _throughputEvalTrigger;
    private Action<int>? _onProcessingWorkersChanged;
    private Action<long, double, int>? _onProcessingWorkersChangedSequenced;
    private Action<int>? _onWorkerExited;

    public WorkerPoolRuntimeCounters(
        Action<int>? onProcessingWorkersChanged = null,
        Action<int>? onWorkerExited = null,
        Func<TimeSpan>? elapsedProvider = null,
        Action<long, double, int>? onProcessingWorkersChangedSequenced = null)
    {
        _onProcessingWorkersChanged = onProcessingWorkersChanged;
        _onWorkerExited = onWorkerExited;
        _elapsedProvider = elapsedProvider;
        _onProcessingWorkersChangedSequenced = onProcessingWorkersChangedSequenced;
    }

    internal void SetProcessingWorkersChangedHandler(Action<int>? handler)
        => Interlocked.Exchange(ref _onProcessingWorkersChanged, handler);

    internal void SetProcessingWorkersChangedSequencedHandler(Action<long, double, int>? handler)
        => Interlocked.Exchange(ref _onProcessingWorkersChangedSequenced, handler);

    public int ConnectingWorkers { get { lock (_sync) return _connectingIds.Count; } }
    public int ActiveWorkers { get { lock (_sync) return _activeHealthyIds.Count; } }
    public int ProcessingWorkers
    {
        get
        {
            lock (_sync)
            {
                int count = 0;
                foreach (int wid in _inJobIds)
                {
                    if (_activeHealthyIds.Contains(wid)) count++;
                }
                return count;
            }
        }
    }
    public int ReconnectingWorkers { get { lock (_sync) return _reconnectingIds.Count; } }
    public int DisconnectingWorkers { get { lock (_sync) return _disconnectingIds.Count; } }
    public int SlotHoldingWorkers { get { lock (_sync) return _connectingIds.Count + _activeHealthyIds.Count + _reconnectingIds.Count + _disconnectingIds.Count; } }
    public int MaxConcurrentActive { get { lock (_sync) return _maxConcurrentActive; } }
    public int MaxConcurrentProcessing { get { lock (_sync) return _maxConcurrentProcessing; } }

    /// <summary>
    /// P2-01 (v1.7.8): 現在のシーケンス番号と実処理ワーカー数を単一ロック内で原子スナップショット取得する。
    /// 性能モニターのウィンドウ確定時に未到着通知の有無を厳密検証するために使用する。
    /// </summary>
    public (long Sequence, int ProcessingWorkers) CaptureProcessingSnapshot()
    {
        lock (_sync)
        {
            return (_processingChangeSequence, CountProcessingUnlocked());
        }
    }

    /// <summary>
    /// P2-01 (v1.7.9): シーケンス番号・観測時刻・実処理ワーカー数を単一ロック内で同一時点の組として原子取得する。
    /// </summary>
    public (long Sequence, double ElapsedSec, int ProcessingWorkers) CaptureProcessingSnapshotWithTimestamp()
    {
        lock (_sync)
        {
            int proc = CountProcessingUnlocked();
            double sec = _elapsedProvider != null ? Math.Max(0.0, _elapsedProvider().TotalSeconds) : -1.0;
            return (_processingChangeSequence, sec, proc);
        }
    }

    internal void MarkConnecting(int wid)
    {
        lock (_sync)
        {
            _disconnectingIds.Remove(wid);
            _reconnectingIds.Remove(wid);
            _connectingIds.Add(wid);
        }
    }

    internal void MarkConnectFinished(int wid)
    {
        lock (_sync)
        {
            _connectingIds.Remove(wid);
        }
    }

    private int CountProcessingUnlocked()
    {
        int p = 0;
        foreach (int wid in _inJobIds)
        {
            if (_activeHealthyIds.Contains(wid)) p++;
        }
        if (p > _maxConcurrentProcessing) _maxConcurrentProcessing = p;
        return p;
    }

    private (long Seq, double ElapsedSec, int ProcCount) CaptureProcessingTransitionUnlocked()
    {
        int procCount = CountProcessingUnlocked();
        long seq = ++_processingChangeSequence;
        double elapsedSec = _elapsedProvider != null ? Math.Max(0.0, _elapsedProvider().TotalSeconds) : -1.0;
        return (seq, elapsedSec, procCount);
    }

    private void NotifyProcessingChanged((long Seq, double ElapsedSec, int ProcCount) ev)
    {
        Volatile.Read(ref _onProcessingWorkersChangedSequenced)?.Invoke(ev.Seq, ev.ElapsedSec, ev.ProcCount);
        Volatile.Read(ref _onProcessingWorkersChanged)?.Invoke(ev.ProcCount);
    }

    internal int MarkConnectedHealthy(int wid)
    {
        int activeCount;
        (long Seq, double ElapsedSec, int ProcCount) ev;
        lock (_sync)
        {
            _connectingIds.Remove(wid);
            _reconnectingIds.Remove(wid);
            _disconnectingIds.Remove(wid);
            _activeHealthyIds.Add(wid);
            if (_activeHealthyIds.Count > _maxConcurrentActive)
                _maxConcurrentActive = _activeHealthyIds.Count;
            ev = CaptureProcessingTransitionUnlocked();
            activeCount = _activeHealthyIds.Count;
        }
        NotifyProcessingChanged(ev);
        return activeCount;
    }

    internal void MarkJobStarted(int wid)
    {
        (long Seq, double ElapsedSec, int ProcCount) ev;
        lock (_sync)
        {
            _inJobIds.Add(wid);
            ev = CaptureProcessingTransitionUnlocked();
        }
        NotifyProcessingChanged(ev);
    }

    internal void MarkJobEnded(int wid)
    {
        (long Seq, double ElapsedSec, int ProcCount) ev;
        lock (_sync)
        {
            _inJobIds.Remove(wid);
            ev = CaptureProcessingTransitionUnlocked();
        }
        NotifyProcessingChanged(ev);
    }

    /// <summary>
    /// P2-03 (v1.6.3) / P2-02 (v1.6.4) / P2-02 (v1.7.7): 再接続中は ActiveWorkers / ProcessingWorkers の両方から即時除外し、
    /// ロック内で採番した単調増加シーケンスと変化時刻付きで性能モニターへ通知する。
    /// </summary>
    public void MarkReconnecting(int wid, bool isReconnecting)
    {
        (long Seq, double ElapsedSec, int ProcCount) ev;
        lock (_sync)
        {
            if (_disconnectingIds.Contains(wid)) return;
            if (isReconnecting)
            {
                _activeHealthyIds.Remove(wid);
                _reconnectingIds.Add(wid);
            }
            else
            {
                _reconnectingIds.Remove(wid);
                _activeHealthyIds.Add(wid);
                if (_activeHealthyIds.Count > _maxConcurrentActive)
                    _maxConcurrentActive = _activeHealthyIds.Count;
            }
            ev = CaptureProcessingTransitionUnlocked();
        }
        NotifyProcessingChanged(ev);
    }

    internal void MarkDisconnecting(int wid)
    {
        (long Seq, double ElapsedSec, int ProcCount) ev;
        lock (_sync)
        {
            _connectingIds.Remove(wid);
            _activeHealthyIds.Remove(wid);
            _inJobIds.Remove(wid);
            _reconnectingIds.Remove(wid);
            _disconnectingIds.Add(wid);
            ev = CaptureProcessingTransitionUnlocked();
        }
        NotifyProcessingChanged(ev);
    }

    internal void MarkExited(int wid)
    {
        (long Seq, double ElapsedSec, int ProcCount) ev;
        lock (_sync)
        {
            _connectingIds.Remove(wid);
            _activeHealthyIds.Remove(wid);
            _inJobIds.Remove(wid);
            _reconnectingIds.Remove(wid);
            _disconnectingIds.Remove(wid);
            ev = CaptureProcessingTransitionUnlocked();
        }
        NotifyProcessingChanged(ev);
        Volatile.Read(ref _onWorkerExited)?.Invoke(wid);
    }

    internal void SetThroughputEvalTrigger(Action? trigger)
        => Interlocked.Exchange(ref _throughputEvalTrigger, trigger);

    /// <summary>
    /// 長時間の大容量ファイル転送中にも定期的な Auto-Turbo 2.0 速度評価を実行する。
    /// </summary>
    public void RequestThroughputEvaluation()
        => Volatile.Read(ref _throughputEvalTrigger)?.Invoke();
}

internal sealed record RetryExecutionResult(
    bool Success,
    string? LastError,
    bool IsAuthFatal,
    bool IsSecurityRejected = false,
    bool AbortedByLimitForRequeue = false,
    TransferFailureKind FailureKind = TransferFailureKind.Unclassified,
    SafeUploadOutcome? NonRetryableOutcome = null,
    bool IsTransientDeferredRecoverable = false,
    DateTime? DeferReverifyUntilUtc = null,
    bool RequiresClientReset = false,
    Task? AbandonedPendingOperation = null,
    JournalLoadFailureKind JournalFailureKind = JournalLoadFailureKind.None)
{
    public bool IsJournalFatal => JournalFailureKind != JournalLoadFailureKind.None;
}

/// <summary>
/// v1.5.0 / v1.5.2 / P2-05 (v1.5.3): プロトコル別の並列数上限・高並列警告閾値・接続制限＆セキュリティ拒否分類を一元管理するポリシー。
/// </summary>
public static class TransferConcurrencyPolicy
{
    public const int DefaultWorkers = 5;
    public const int AutoTurboInitialWorkers = 5;
    public const int HighConcurrencyWarningThreshold = 11;
    public const int MaxWorkersFtpAndSftp = 32;
    public const int MaxWorkersHttpCloud = 64;

    private static readonly Regex Code421WordRegex = new(@"(?:^|\s|\()421(?:\s|:|-|$)", RegexOptions.Compiled);
    private static readonly Regex Code503WordRegex = new(@"(?:^|\s|\()503(?:\s|:|-|$)", RegexOptions.Compiled);

    public static bool IsHttpHighConcurrencyProtocol(EncryptionOption encryption)
        => encryption.IsS3() || encryption.IsWebDav();

    /// <summary>
    /// v1.8.0: 転送ジョブを親ディレクトリ単位でグルーピングし（各フォルダ内の相対順序は完全維持）、
    /// 同一ディレクトリ内の連続転送効率・サーバー側ディレクトリキャッシュヒット率を高める。
    /// </summary>
    internal static List<T> OrderByDirectoryLocality<T>(IReadOnlyList<T> items, Func<T, string> pathSelector)
    {
        if (items == null || items.Count <= 2) return items == null ? new List<T>() : new List<T>(items);
        var dirOrder = new List<string>();
        var buckets = new Dictionary<string, List<T>>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            string raw = pathSelector(item) ?? "";
            int slash = raw.LastIndexOf('/');
            string dir = slash > 0 ? raw[..slash] : "/";
            if (!buckets.TryGetValue(dir, out var list))
            {
                list = new List<T>();
                buckets[dir] = list;
                dirOrder.Add(dir);
            }
            list.Add(item);
        }
        var result = new List<T>(items.Count);
        foreach (string dir in dirOrder)
        {
            result.AddRange(buckets[dir]);
        }
        return result;
    }

    public static int GetMaxWorkersForProtocol(EncryptionOption encryption)
        => IsHttpHighConcurrencyProtocol(encryption) ? MaxWorkersHttpCloud : MaxWorkersFtpAndSftp;

    public static int ClampWorkersForProtocol(int requestedWorkers, EncryptionOption encryption)
        => Math.Clamp(requestedWorkers <= 0 ? DefaultWorkers : requestedWorkers, 1, GetMaxWorkersForProtocol(encryption));

    public static bool ShouldWarnHighConcurrency(int workers, EncryptionOption encryption)
        => workers >= HighConcurrencyWarningThreshold;

    /// <summary>
    /// P2-04 (v1.5.2) / P2-05 (v1.5.3):
    /// サーバー固有の明確な同時接続数・レート制限 (ConfirmedServerLimit)、
    /// ローカル PC 側のソケット/ポート不足 (ClientResourceExhaustion)、
    /// 一時的なサービス停止・421 汎用/タイムアウト・接続拒否/リセット・503 (TemporaryCongestion)、
    /// 関係ない通常エラー (None) を厳密に分離分類する。
    /// </summary>
    public static ConcurrencyErrorSeverity ClassifyConcurrencyError(Exception? ex)
    {
        ConcurrencyErrorSeverity best = ConcurrencyErrorSeverity.None;
        static ConcurrencyErrorSeverity Merge(ConcurrencyErrorSeverity a, ConcurrencyErrorSeverity b)
        {
            if (a == ConcurrencyErrorSeverity.ConfirmedServerLimit || b == ConcurrencyErrorSeverity.ConfirmedServerLimit)
                return ConcurrencyErrorSeverity.ConfirmedServerLimit;
            if (a == ConcurrencyErrorSeverity.ClientResourceExhaustion || b == ConcurrencyErrorSeverity.ClientResourceExhaustion)
                return ConcurrencyErrorSeverity.ClientResourceExhaustion;
            if (a == ConcurrencyErrorSeverity.TemporaryCongestion || b == ConcurrencyErrorSeverity.TemporaryCongestion)
                return ConcurrencyErrorSeverity.TemporaryCongestion;
            return ConcurrencyErrorSeverity.None;
        }

        Exception? cur = ex;
        while (cur != null)
        {
            if (cur is SocketException sockEx)
            {
                if (sockEx.SocketErrorCode is SocketError.TooManyOpenSockets or SocketError.NoBufferSpaceAvailable)
                {
                    best = Merge(best, ConcurrencyErrorSeverity.ClientResourceExhaustion);
                }
                else if (sockEx.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused or SocketError.ConnectionAborted or SocketError.TryAgain)
                {
                    best = Merge(best, ConcurrencyErrorSeverity.TemporaryCongestion);
                }
            }

            if (cur is FtpCommandException ftpEx)
            {
                string code = (ftpEx.CompletionCode ?? "").Trim();
                string fm = (ftpEx.Message ?? "").Trim();
                // P2-04 (v1.5.4): 550/552/452 等のファイル操作・ディスク容量エラーは並列制限へ誤分類しない
                bool isNonConcurrencyCode = code is "550" or "552" or "553" or "452";
                if (!isNonConcurrencyCode && !IsNonConcurrencyResourceLimitMessage(fm) && ContainsConfirmedServerLimitKeyword(fm))
                {
                    return ConcurrencyErrorSeverity.ConfirmedServerLimit;
                }
                if (code == "421")
                {
                    best = Merge(best, ConcurrencyErrorSeverity.TemporaryCongestion);
                }
                cur = cur.InnerException;
                continue;
            }

            if (cur is RemoteProtocolRejectionException rejEx)
            {
                string sc = (rejEx.StatusCode ?? "").Trim();
                string rm = (rejEx.Message ?? "").Trim();
                bool isNonConcurrencyStatus = sc is "400" or "401" or "403" or "404" or "409" or "413" or "550" or "552" or "553" or "452";
                if (sc == "429")
                {
                    return ConcurrencyErrorSeverity.ConfirmedServerLimit;
                }
                if (!isNonConcurrencyStatus && !IsNonConcurrencyResourceLimitMessage(rm) && ContainsConfirmedServerLimitKeyword(rm))
                {
                    return ConcurrencyErrorSeverity.ConfirmedServerLimit;
                }
                if (sc is "421" or "503")
                {
                    best = Merge(best, ConcurrencyErrorSeverity.TemporaryCongestion);
                }
                else if (!isNonConcurrencyStatus && !IsNonConcurrencyResourceLimitMessage(rm) && ContainsTemporaryCongestionKeyword(rm))
                {
                    best = Merge(best, ConcurrencyErrorSeverity.TemporaryCongestion);
                }
                cur = cur.InnerException;
                continue;
            }

            if (!string.IsNullOrWhiteSpace(cur.Message))
            {
                string msg = cur.Message.Trim();
                if (ContainsClientResourceExhaustionKeyword(msg))
                {
                    best = Merge(best, ConcurrencyErrorSeverity.ClientResourceExhaustion);
                }
                else if (IsNonConcurrencyResourceLimitMessage(msg))
                {
                    // ファイル数上限・ディスク容量・クォータ超過等は並列制限と無関係のためスキップ
                }
                else if (ContainsConfirmedServerLimitKeyword(msg))
                {
                    return ConcurrencyErrorSeverity.ConfirmedServerLimit;
                }
                else if (ContainsTemporaryCongestionKeyword(msg) || Code421WordRegex.IsMatch(msg) || Code503WordRegex.IsMatch(msg))
                {
                    best = Merge(best, ConcurrencyErrorSeverity.TemporaryCongestion);
                }
            }

            cur = cur.InnerException;
        }
        return best;
    }

    public static bool IsThrottleOrConnectionLimitError(Exception? ex)
        => ClassifyConcurrencyError(ex) != ConcurrencyErrorSeverity.None;

    /// <summary>
    /// P2-03 (v1.5.2): ホスト鍵不一致・TLS 証明書検証失敗・安全停止例外など、
    /// ワーカー再試行や自動補充を行ってはならないセキュリティ拒否エラーを判定する。
    /// </summary>
    public static bool IsSecurityRejectionConnectError(Exception? ex)
        => IsStructuredOrTransportSecurityRejection(ex, includeNonRetryableTransferException: true);

    /// <summary>
    /// v2.6.32 (P2-01): 例外型・構造化エラー理由を最優先で判定し、対象ファイル名やリモートパス
    /// （例: /assets/certificate.png, /js/fingerprint.js, /documents/証明書.pdf）による
    /// セッション全体のセキュリティ拒否への誤分類を構造的に防止する。
    /// </summary>
    internal static bool IsStructuredOrTransportSecurityRejection(Exception? ex, bool includeNonRetryableTransferException)
    {
        Exception? cur = ex;
        while (cur != null)
        {
            if (cur is RemoteSecurityRejectionException || cur is AuthenticationException)
                return true;
            if (includeNonRetryableTransferException && cur is NonRetryableTransferException)
                return true;

            // v2.6.41 (P2-01): ファイル単位・パス操作単位の構造化例外 (RemotePathOperationIOException /
            // RemoteProtocolRejectionException / FtpCommandException / SFTP ファイル系例外) には
            // 対象パスやサーバー自由記述応答文が含まれるため、メッセージ文字列からのセキュリティ拒否推定を行わない。
            // 真の TLS 証明書拒否・SSH ホスト鍵不一致・平文ダウングレード拒否・認証失効は
            // RemoteSecurityRejectionException / AuthenticationException / RemoteAuthenticationException 等の型で判定する
            // (InnerException に内包されている場合も本ループの次反復で確実に捕捉する)。
            bool isStructuredFileOrOperationException =
                cur is RemotePathOperationIOException ||
                cur is RemoteProtocolRejectionException ||
                cur is FtpCommandException ||
                cur is Renci.SshNet.Common.SftpPathNotFoundException ||
                cur is Renci.SshNet.Common.SftpPermissionDeniedException;

            if (!isStructuredFileOrOperationException)
            {
                string sanitized = StripPathAndFileNameTokensForSecurityCheck(cur.Message);
                if (sanitized.Length > 0 && ContainsUnambiguousSecurityRejectionPhrase(sanitized))
                {
                    return true;
                }
            }

            cur = cur.InnerException;
        }
        return false;
    }

    private static readonly System.Text.RegularExpressions.Regex PathSuffixAfterColonRegex = new(
        @"([:：]\s*)(?:/|\\\\|[A-Za-z]:[\\/]|[a-z0-9][a-z0-9.-]{1,62}/)[^\r\n)\]]*",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex ParenthesizedPathRegex = new(
        @"\((?:/|\\\\|[A-Za-z]:[\\/])[^\r\n)]*\)",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex InlinePathWithExtRegex = new(
        @"(^|[\s(\[""'])(?:/|\\\\|[A-Za-z]:[\\/])[^\r\n)\]""']*?\.[A-Za-z][A-Za-z0-9]{0,7}(?=$|[\s)\]""',;:：])",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string StripPathAndFileNameTokensForSecurityCheck(string? rawMessage)
    {
        if (string.IsNullOrWhiteSpace(rawMessage)) return "";
        // v2.6.35 (P2-01): 空白を含むリモートパス・ローカルパス
        // (例: ": /assets/my host key backup.txt", "(/documents/古い 証明書検証 資料.pdf)", "/docs/old certificate validation notes.pdf")
        // を空白分割より前にパス全体として除去し、パス中間の語がセキュリティ拒否フレーズに誤一致する経路を根絶する。
        string preStripped = ParenthesizedPathRegex.Replace(rawMessage, " ");
        preStripped = PathSuffixAfterColonRegex.Replace(preStripped, "$1 ");
        preStripped = InlinePathWithExtRegex.Replace(preStripped, "$1 ");

        // 残余の単一トークン型パス (/assets/certificate.png) やファイル拡張子付きトークン (certificate.png) も除外
        var tokens = preStripped.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(tokens.Length);
        foreach (string rawTok in tokens)
        {
            string tok = rawTok.Trim('(', ')', '[', ']', '{', '}', '"', '\'', ',', ';', ':');
            if (tok.Length == 0) continue;
            if (tok.Contains('/') || tok.Contains('\\'))
            {
                // "TLS/FTPS" のようなプロトコル表記は残し、ファイルパスらしいトークンを除外
                if (!string.Equals(tok, "TLS/FTPS", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(tok, "SSL/TLS", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(tok, "FTP/FTPS", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            if (LooksLikeFileNameWithExtension(tok))
            {
                continue;
            }
            kept.Add(rawTok);
        }
        return string.Join(' ', kept);
    }

    private static bool LooksLikeFileNameWithExtension(string token)
    {
        int dot = token.LastIndexOf('.');
        if (dot <= 0 || dot >= token.Length - 1) return false;
        string ext = token[(dot + 1)..];
        if (ext.Length < 1 || ext.Length > 8) return false;
        for (int i = 0; i < ext.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(ext[i])) return false;
        }
        // "TLS1.2" 等のバージョン表記（数字のみ）はファイル拡張子扱いしない
        bool allDigits = true;
        for (int i = 0; i < ext.Length; i++)
        {
            if (!char.IsAsciiDigit(ext[i])) { allDigits = false; break; }
        }
        return !allDigits;
    }

    private static bool ContainsUnambiguousSecurityRejectionPhrase(string sanitizedMessage)
        => sanitizedMessage.Contains("host key", StringComparison.OrdinalIgnoreCase) ||
           sanitizedMessage.Contains("ホスト鍵", StringComparison.Ordinal) ||
           sanitizedMessage.Contains("fingerprint mismatch", StringComparison.OrdinalIgnoreCase) ||
           sanitizedMessage.Contains("fingerprint rejected", StringComparison.OrdinalIgnoreCase) ||
           sanitizedMessage.Contains("フィンガープリント不一致", StringComparison.Ordinal) ||
           sanitizedMessage.Contains("フィンガープリントが一致", StringComparison.Ordinal) ||
           sanitizedMessage.Contains("certificate validation", StringComparison.OrdinalIgnoreCase) ||
           sanitizedMessage.Contains("certificate verify", StringComparison.OrdinalIgnoreCase) ||
           sanitizedMessage.Contains("certificate is invalid", StringComparison.OrdinalIgnoreCase) ||
           sanitizedMessage.Contains("remote certificate", StringComparison.OrdinalIgnoreCase) ||
           sanitizedMessage.Contains("ssl certificate", StringComparison.OrdinalIgnoreCase) ||
           sanitizedMessage.Contains("tls certificate", StringComparison.OrdinalIgnoreCase) ||
           sanitizedMessage.Contains("untrusted certificate", StringComparison.OrdinalIgnoreCase) ||
           sanitizedMessage.Contains("expired certificate", StringComparison.OrdinalIgnoreCase) ||
           sanitizedMessage.Contains("certificate error", StringComparison.OrdinalIgnoreCase) ||
           sanitizedMessage.Contains("certificate rejected", StringComparison.OrdinalIgnoreCase) ||
           sanitizedMessage.Contains("証明書検証", StringComparison.Ordinal) ||
           sanitizedMessage.Contains("証明書の検証", StringComparison.Ordinal) ||
           sanitizedMessage.Contains("証明書エラー", StringComparison.Ordinal) ||
           sanitizedMessage.Contains("証明書が不正", StringComparison.Ordinal) ||
           sanitizedMessage.Contains("証明書を拒否", StringComparison.Ordinal) ||
           sanitizedMessage.Contains("平文 FTP", StringComparison.OrdinalIgnoreCase) ||
           sanitizedMessage.Contains("平文ダウングレード", StringComparison.Ordinal) ||
           sanitizedMessage.Contains("plaintext downgrade", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsClientResourceExhaustionKeyword(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        string m = message.Trim();
        return m.Contains("too many open files", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("too many open sockets", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("ephemeral port", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("no buffer space available", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNonConcurrencyResourceLimitMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        string m = message.Trim();
        return m.Contains("maximum number of files", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maximum number of directories", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maximum number of folders", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maximum number of objects", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maximum number of entries", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maximum number of items", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maximum number of retries", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maximum number of parts", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("disk quota", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("quota exceeded", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("storage quota", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("no space left", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("file size limit", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("inode limit", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsConfirmedServerLimitKeyword(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        string m = message.Trim();
        if (IsNonConcurrencyResourceLimitMessage(m)) return false;
        return m.Contains("too many connections", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("too many users", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("too many logins", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("too many sessions", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("max connections", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maximum number of connections", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maximum number of clients", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maximum number of users", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maximum number of simultaneous", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maximum number of logins", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("maximum number of sessions", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("max clients", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("simultaneous connections", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("connections from this ip", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("connections from your ip", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("rate-limit", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("ratelimit", StringComparison.OrdinalIgnoreCase) ||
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
               m.Contains("service not available", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("server busy", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("temporarily unavailable", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// v1.5.0 / P2-03 (v1.5.1): Auto-Turbo が学習したサーバー (SiteKey) ごとの安全並列上限キャッシュ（既定 30 分 TTL）。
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
/// v1.5.0〜v1.5.3 看板機能「自動最適並列（Auto-Turbo）」コントローラー＆本番共通ワーカープール制御。
/// ・P2-01 (v1.5.3): WorkerClientSlot により再接続後キャンセルでも最新クライアントを 100% 確実に解放。
/// ・P2-02 (v1.5.3): 再接続時のセキュリティ拒否も認証失敗と同様にプール全体停止へ統一伝播。
/// ・P2-03 (v1.5.3): 切断・解放完了まで接続枠を保持し、再接続前も最新上限＆延長対応グローバル待機を尊重。
/// ・P2-04 (v1.5.3): 既存学習上限がある場合でも、一時減速後に新たに確認された低い確定上限を確実に反映。
/// ・P2-05 (v1.5.3): 確定上限 / 一時混雑 / クライアント側リソース不足を分離し誤学習を防止。
/// ・P2-06 (v1.5.3): 全ワーカータスクの異常終了例外を欠落なく構造化回収し、未完了ジョブ回収を必ず実行。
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
    private readonly HashSet<int> _retiringWorkerIds = new();

    private int _currentLimit;
    private int _effectiveCeiling;
    private int _consecutiveSuccesses;
    private bool _hasLearnedCap;
    private int _peakLimitReached;
    private int _throttleEvents;
    private int _coalescedThrottleEvents;
    private long _safetyEpoch;
    private DateTime _lastAdjustUtc;
    private DateTime? _lastThrottleAppliedUtc;
    private DateTime _temporaryBackoffCooldownUntilUtc = DateTime.MinValue;
    // v2.3.0: Auto-Recovery 2.0 Circuit Breaker 連携状態（連続障害・421/Unknownバースト時の即時並列抑止）
    private RecoveryCircuitBreakerState _circuitBreakerState = RecoveryCircuitBreakerState.Closed;
    private int _circuitBreakerTripCount;
    private long _lastAppliedCircuitBreakerEpoch = -1;
    private long _lastAppliedOpenTripEpoch = -1;
    private bool _recoveryPriorityPaused;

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
    public long SafetyEpoch { get { lock (_sync) return _safetyEpoch; } }
    public bool IsInTemporaryBackoffCooldown { get { lock (_sync) return _utcNowProvider() < _temporaryBackoffCooldownUntilUtc; } }
    public int ActiveWorkerCount { get { lock (_sync) return _activeWorkerIds.Count; } }
    public int ConnectingWorkerCount { get { lock (_sync) return _connectingWorkerIds.Count; } }
    public int ReconnectingWorkerCount { get { lock (_sync) return _reconnectingWorkerIds.Count; } }
    public int RetiringWorkerCount { get { lock (_sync) return _retiringWorkerIds.Count; } }
    public int InFlightWorkerCount { get { lock (_sync) return _activeWorkerIds.Count + _connectingWorkerIds.Count + _reconnectingWorkerIds.Count + _retiringWorkerIds.Count; } }
    public int ProtocolMax => _protocolMax;
    public RecoveryCircuitBreakerState CircuitBreakerState { get { lock (_sync) return _circuitBreakerState; } }
    public int CircuitBreakerTripCount { get { lock (_sync) return _circuitBreakerTripCount; } }
    public bool IsRecoveryPriorityPaused { get { lock (_sync) return _recoveryPriorityPaused; } }

    /// <summary>
    /// v2.3.0: 接続優先復旧中は通常ワーカーの新規スポーンを一時停止する。
    /// </summary>
    public void SetRecoveryPriorityPaused(bool paused)
    {
        lock (_sync)
        {
            _recoveryPriorityPaused = paused;
        }
    }

    /// <summary>
    /// v2.3.0: Circuit Breaker 発火／半開／復帰に連動して Auto-Turbo 並列上限を段階制御する。
    /// </summary>
    /// <summary>
    /// v2.3.0 / v2.3.7 (P2-03): Circuit Breaker 発火／半開／復帰に連動して Auto-Turbo 並列上限を段階制御する。
    /// 一意の circuitBreakerEpoch によりロック内で同一トリップの減速・集計を厳密に 1 回だけ適用し、
    /// 16・32 ワーカーから同時に通知されても重複減速しない。
    /// </summary>
    public (bool Decreased, int PreviousLimit, int AppliedLimit) ApplyCircuitBreakerState(
        RecoveryCircuitBreakerState state,
        bool isFreshTrip = false,
        long circuitBreakerEpoch = -1)
    {
        lock (_sync)
        {
            int prev = _currentLimit;
            // v2.3.8 (P2-03): 全状態 (Closed / HalfOpen / Open) を通じて最後に適用した Epoch を単一管理し、
            // 旧世代 (circuitBreakerEpoch < _lastAppliedCircuitBreakerEpoch) の遅延通知では
            // 減速だけでなく _circuitBreakerState 自体の書き換えも一切行わない完全 no-op とする。
            if (circuitBreakerEpoch >= 0)
            {
                if (circuitBreakerEpoch < _lastAppliedCircuitBreakerEpoch)
                {
                    return (false, prev, _currentLimit);
                }
                if (circuitBreakerEpoch == _lastAppliedCircuitBreakerEpoch)
                {
                    if (state == RecoveryCircuitBreakerState.Open && circuitBreakerEpoch <= _lastAppliedOpenTripEpoch)
                    {
                        return (false, prev, _currentLimit);
                    }
                    if (_circuitBreakerState == state)
                    {
                        return (false, prev, _currentLimit);
                    }
                }
            }

            if (state == RecoveryCircuitBreakerState.Open)
            {
                if (circuitBreakerEpoch >= 0 && circuitBreakerEpoch <= _lastAppliedOpenTripEpoch)
                {
                    return (false, prev, _currentLimit);
                }
                if (circuitBreakerEpoch < 0 && _circuitBreakerState == RecoveryCircuitBreakerState.Open && !isFreshTrip)
                {
                    return (false, prev, _currentLimit);
                }
                if (circuitBreakerEpoch >= 0)
                {
                    _lastAppliedCircuitBreakerEpoch = circuitBreakerEpoch;
                    _lastAppliedOpenTripEpoch = circuitBreakerEpoch;
                }
                _circuitBreakerState = RecoveryCircuitBreakerState.Open;
                if (isFreshTrip || circuitBreakerEpoch >= 0) _circuitBreakerTripCount++;
                _consecutiveSuccesses = 0;
                _safetyEpoch++;
                int reduced = Math.Max(1, prev / 2);
                if ((isFreshTrip || circuitBreakerEpoch >= 0) && reduced >= prev && prev > 1) reduced = prev - 1;
                _currentLimit = reduced;
                _lastAdjustUtc = _utcNowProvider();
                return (_currentLimit < prev, prev, _currentLimit);
            }

            if (circuitBreakerEpoch >= 0)
            {
                _lastAppliedCircuitBreakerEpoch = circuitBreakerEpoch;
            }
            if (_circuitBreakerState == state && !isFreshTrip)
            {
                return (false, prev, _currentLimit);
            }
            _circuitBreakerState = state;
            if (state == RecoveryCircuitBreakerState.HalfOpen)
            {
                _consecutiveSuccesses = 0;
                int probeLimit = Math.Max(1, Math.Min(_currentLimit, 2));
                _currentLimit = probeLimit;
                return (_currentLimit < prev, prev, _currentLimit);
            }
            return (false, prev, _currentLimit);
        }
    }

    public (bool Decreased, int PreviousLimit, int AppliedLimit) ApplyCircuitBreakerSnapshot(
        CircuitBreakerSnapshot snapshot,
        bool isFreshTrip = false)
        => ApplyCircuitBreakerState(snapshot.State, isFreshTrip: isFreshTrip, circuitBreakerEpoch: snapshot.Epoch);

    public bool TryBeginWorkerConnect(int workerId)
    {
        lock (_sync)
        {
            if (_activeWorkerIds.Count + _connectingWorkerIds.Count + _reconnectingWorkerIds.Count + _retiringWorkerIds.Count >= _currentLimit)
                return false;
            _retiringWorkerIds.Remove(workerId);
            _connectingWorkerIds.Add(workerId);
            return true;
        }
    }

    public bool TryCancelConnectingIfExcess(int workerId)
    {
        lock (_sync)
        {
            if (!_connectingWorkerIds.Contains(workerId)) return false;
            int totalInFlight = _activeWorkerIds.Count + _connectingWorkerIds.Count + _reconnectingWorkerIds.Count + _retiringWorkerIds.Count;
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
            _retiringWorkerIds.Remove(workerId);
            _activeWorkerIds.Add(workerId);
        }
    }

    public void MarkWorkerReconnecting(int workerId)
    {
        lock (_sync)
        {
            _activeWorkerIds.Remove(workerId);
            _connectingWorkerIds.Remove(workerId);
            _retiringWorkerIds.Remove(workerId);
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
            _retiringWorkerIds.Remove(workerId);
        }
    }

    public bool ShouldAbortConnectingWorker(int workerId)
    {
        lock (_sync)
        {
            int othersInFlight = _activeWorkerIds.Count + _connectingWorkerIds.Count + _reconnectingWorkerIds.Count + _retiringWorkerIds.Count
                - (_connectingWorkerIds.Contains(workerId) ? 1 : 0);
            return othersInFlight >= _currentLimit;
        }
    }

    /// <summary>
    /// P2-01 (v1.5.4): 縮退決定時に _activeWorkerIds / _reconnectingWorkerIds から _retiringWorkerIds へ移管し、
    /// 実際のクライアント切断・解放が完了して MarkWorkerExited() が呼ばれるまで InFlightWorkerCount (接続枠) を確実に保持する。
    /// </summary>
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
            _retiringWorkerIds.Add(workerId);
            return true;
        }
    }

    public int ComputeWorkersToSpawn(int remainingPendingJobs)
    {
        lock (_sync)
        {
            if (remainingPendingJobs <= 0) return 0;
            if (_recoveryPriorityPaused) return 0;
            if (_circuitBreakerState == RecoveryCircuitBreakerState.Open) return 0;
            int effectiveLimit = _circuitBreakerState == RecoveryCircuitBreakerState.HalfOpen
                ? Math.Min(_currentLimit, 1)
                : _currentLimit;
            int target = Math.Min(effectiveLimit, remainingPendingJobs);
            int inFlight = _activeWorkerIds.Count + _connectingWorkerIds.Count + _reconnectingWorkerIds.Count + _retiringWorkerIds.Count;
            return Math.Max(0, target - inFlight);
        }
    }

    public (bool Increased, int NewLimit) RecordSuccess()
    {
        lock (_sync)
        {
            if (_circuitBreakerState == RecoveryCircuitBreakerState.Open) return (false, _currentLimit);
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
    /// P2-04 & P2-05 (v1.5.3):
    /// ・クールダウン窓内の重複通知は集約しつつ、既存学習上限 (例: 8) より低い現在値 (例: 7) で新たに
    ///   ConfirmedServerLimit が確認された場合は確実に _effectiveCeiling を 7 へ引き下げ、永続学習を指示する。
    /// ・TemporaryCongestion および ClientResourceExhaustion は現バッチの一時減速のみ行い、学習キャッシュは汚染しない。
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
                _safetyEpoch++;
                if (severity == ConcurrencyErrorSeverity.ConfirmedServerLimit && (!_hasLearnedCap || _currentLimit < _effectiveCeiling))
                {
                    int prevCeil = _effectiveCeiling;
                    _effectiveCeiling = Math.Min(_effectiveCeiling, _currentLimit);
                    _hasLearnedCap = true;
                    return new ThrottleAdjustmentResult(true, prevCeil, _currentLimit, ShouldPersistLearnedCap: true, Coalesced: true);
                }
                return new ThrottleAdjustmentResult(false, _currentLimit, _currentLimit, ShouldPersistLearnedCap: false, Coalesced: true);
            }

            _throttleEvents++;
            _consecutiveSuccesses = 0;
            _safetyEpoch++;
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
                if (_throttleCoalesceWindow > TimeSpan.Zero)
                {
                    _temporaryBackoffCooldownUntilUtc = now + _throttleCoalesceWindow;
                }
                return new ThrottleAdjustmentResult(changed, prev, _currentLimit, ShouldPersistLearnedCap: true, Coalesced: false);
            }
            else
            {
                // TemporaryCongestion / ClientResourceExhaustion: 現バッチのみ一時減速＋クールダウン保護
                bool changed = newSafe < _currentLimit;
                _currentLimit = Math.Min(_currentLimit, newSafe);
                if (_throttleCoalesceWindow > TimeSpan.Zero)
                {
                    _temporaryBackoffCooldownUntilUtc = now + TimeSpan.FromTicks(_throttleCoalesceWindow.Ticks * 2);
                }
                return new ThrottleAdjustmentResult(changed, prev, _currentLimit, ShouldPersistLearnedCap: false, Coalesced: false);
            }
        }
    }

    /// <summary>
    /// v1.6.0 Auto-Turbo 2.0: 実効速度最適化エンジンからの並列数変更要求を適用する。
    /// 安全制御（キャンセル・サーバー上限 _effectiveCeiling・プロトコル上限）より下位であり、
    /// 絶対に _effectiveCeiling を超える並列数へは引き上げない。
    /// </summary>
    /// <summary>
    /// v1.6.0 / P2-03 (v1.6.2): 実効速度最適化エンジンからの並列数変更要求を適用する。
    /// ・expectedSafetyEpoch が現在値と不一致なら、評価途中に安全減速が発生しているため古い性能判断を破棄する。
    /// ・グローバル待機中または一時減速クールダウン中の加速要求は安全制御を優先して拒否する。
    /// ・絶対に _effectiveCeiling を超えない。
    /// </summary>
    public (bool Changed, int PreviousLimit, int AppliedLimit) TryApplyThroughputAdjustment(
        int desiredWorkers,
        long? expectedSafetyEpoch = null,
        bool isGlobalThrottleActive = false)
    {
        var r = TryApplyThroughputAdjustmentWithEpoch(desiredWorkers, expectedSafetyEpoch, isGlobalThrottleActive);
        return (r.Changed, r.PreviousLimit, r.AppliedLimit);
    }

    internal readonly record struct ThroughputAdjustmentRollbackToken(
        bool Changed,
        int PreviousLimit,
        int AppliedLimit,
        long AppliedSafetyEpoch,
        int PreviousPeakLimitReached,
        DateTime PreviousLastAdjustUtc);

    internal ThroughputAdjustmentRollbackToken TryApplyThroughputAdjustmentWithRollbackToken(
        int desiredWorkers,
        long? expectedSafetyEpoch = null,
        bool isGlobalThrottleActive = false,
        Func<bool>? verifyContextStillValid = null)
    {
        lock (_sync)
        {
            if (expectedSafetyEpoch.HasValue && expectedSafetyEpoch.Value != _safetyEpoch)
            {
                return new(false, _currentLimit, _currentLimit, _safetyEpoch, _peakLimitReached, _lastAdjustUtc);
            }
            // P2-01 (v1.7.6 / v1.7.7): 並列上限変更の直前（ロック内）で圧縮状態世代等のコンテキスト整合性を照合
            if (verifyContextStillValid != null && !verifyContextStillValid())
            {
                return new(false, _currentLimit, _currentLimit, _safetyEpoch, _peakLimitReached, _lastAdjustUtc);
            }

            int clamped = Math.Clamp(desiredWorkers, 1, _effectiveCeiling);
            if (clamped > _currentLimit)
            {
                if (isGlobalThrottleActive || _utcNowProvider() < _temporaryBackoffCooldownUntilUtc)
                {
                    return new(false, _currentLimit, _currentLimit, _safetyEpoch, _peakLimitReached, _lastAdjustUtc);
                }
            }

            if (clamped == _currentLimit)
                return new(false, _currentLimit, _currentLimit, _safetyEpoch, _peakLimitReached, _lastAdjustUtc);

            int prev = _currentLimit;
            int prevPeak = _peakLimitReached;
            DateTime prevAdjustUtc = _lastAdjustUtc;
            _currentLimit = clamped;
            if (_currentLimit > _peakLimitReached) _peakLimitReached = _currentLimit;
            _consecutiveSuccesses = 0;
            _lastAdjustUtc = _utcNowProvider();
            return new(true, prev, _currentLimit, _safetyEpoch, prevPeak, prevAdjustUtc);
        }
    }

    /// <summary>
    /// P2-03 (v1.6.4): 適用時点の安全世代番号 (AppliedSafetyEpoch) を併せて返し、
    /// 適用後のワーカー起動中に別ワーカーから安全減速が発生した場合でも確実に古い確定処理を棄却できるようにする。
    /// </summary>
    public (bool Changed, int PreviousLimit, int AppliedLimit, long AppliedSafetyEpoch) TryApplyThroughputAdjustmentWithEpoch(
        int desiredWorkers,
        long? expectedSafetyEpoch = null,
        bool isGlobalThrottleActive = false,
        Func<bool>? verifyContextStillValid = null)
    {
        var tok = TryApplyThroughputAdjustmentWithRollbackToken(desiredWorkers, expectedSafetyEpoch, isGlobalThrottleActive, verifyContextStillValid);
        return (tok.Changed, tok.PreviousLimit, tok.AppliedLimit, tok.AppliedSafetyEpoch);
    }

    /// <summary>
    /// P2-01 (v1.7.6 / v1.7.7): 並列上限適用後（ワーカー追加中・最終確定直前含む）に圧縮状態世代が変化していた場合、
    /// SafetyEpoch と CurrentLimit が未変化（緊急安全減速が入っていない）場合に限り、
    /// _currentLimit・_peakLimitReached・_lastAdjustUtc を一貫して元状態へ安全ロールバックする。
    /// </summary>
    public bool TryRollbackStaleThroughputAdjustment(
        long expectedSafetyEpoch,
        int expectedAppliedLimit,
        int rollbackToLimit,
        int? previousPeakLimitReached = null,
        DateTime? previousLastAdjustUtc = null)
    {
        lock (_sync)
        {
            if (_safetyEpoch != expectedSafetyEpoch || _currentLimit != expectedAppliedLimit)
            {
                return false;
            }
            _currentLimit = Math.Clamp(rollbackToLimit, 1, _effectiveCeiling);
            if (previousPeakLimitReached.HasValue && _peakLimitReached == expectedAppliedLimit)
            {
                _peakLimitReached = Math.Max(previousPeakLimitReached.Value, _currentLimit);
            }
            if (previousLastAdjustUtc.HasValue)
            {
                _lastAdjustUtc = previousLastAdjustUtc.Value;
            }
            return true;
        }
    }

    /// <summary>
    /// P2-03 (v1.6.4): 適用後の確定直前に、最新の安全世代と現在並列数が適用結果と依然一致しているかを原子照合する。
    /// </summary>
    public bool IsSafetyStateStillMatching(long expectedSafetyEpoch, int expectedLimit)
    {
        lock (_sync)
        {
            return _safetyEpoch == expectedSafetyEpoch && _currentLimit == expectedLimit;
        }
    }

    public (bool DecreasedOrLearned, int PreviousLimit, int NewSafeLimit) RecordThrottleOrConnectionLimit(int? activeWorkerCountHint = null)
    {
        var r = RecordThrottleSignal(ConcurrencyErrorSeverity.ConfirmedServerLimit, activeWorkerCountHint);
        return (r.Applied, r.PreviousLimit, r.NewLimit);
    }

    /// <summary>
    /// v1.5.3 本番共通ワーカープール協調エンジン（WorkerClientSlot 所有権一元管理版）。
    /// ・P2-01: WorkerClientSlot をプールが所有し、再接続後のキャンセル／例外でも最新クライアントを確実に解放。
    /// ・P2-02: jobRes.IsSecurityRejected も全体停止へ統一伝播。
    /// ・P2-03: finally でクライアント切断完了後にのみ MarkWorkerExited を呼び、再接続縮退時の RequeueJob にも対応。
    /// ・P2-06: 全ワーカータスクの予期しない例外を構造化回収し、タスク未回収や上位への生例外脱出を防止。
    /// </summary>
    internal static async Task<ManagedWorkerPoolSummary> RunManagedWorkerPoolWithSlotAsync<TJob, TClient>(
        ChannelReader<TJob> jobReader,
        int totalJobCount,
        int fixedMaxWorkers,
        AutoTurboConcurrencyController? controller,
        Func<CancellationToken, Task>? waitIfGloballyThrottledAsync,
        Func<int, bool, CancellationToken, Task<WorkerConnectResult<TClient>>> connectWorkerAsync,
        Func<TClient, CancellationToken, ValueTask> disposeClientAsync,
        Func<int, WorkerClientSlot<TClient>, TJob, CancellationToken, Task<WorkerJobResult<TClient>>> processJobAsync,
        Action<string>? onAuthFatal,
        Action<string>? onSecurityRejected,
        Action<int>? onRampUp,
        CancellationToken ct,
        int initialStaggerMs = 80,
        int maxReplacementSpawns = 8,
        Action<int, Exception>? onUnexpectedWorkerException = null,
        Func<int, int, int, int?>? onJobCompletedEvaluateThroughput = null,
        WorkerPoolRuntimeCounters? runtimeCounters = null,
        Func<bool>? isGlobalThrottleActive = null,
        Action<TimeSpan>? onWorkerConnectDuration = null,
        Func<int, int, int, ManagedThroughputProposal?>? onEvaluateThroughputProposal = null,
        Action<int, int>? onEvaluateManualCompression = null,
        Action<int, int, int>? onEvaluateManualCompressionWithRemaining = null,
        Func<int, bool>? shouldSkipInitialStaggerForWorker = null,
        Func<TClient, CancellationToken, ValueTask<bool>>? tryReturnHealthyClientOnCleanExitAsync = null,
        Func<TJob, string>? deferredJobKeySelector = null,
        Action<TJob, int>? onDeferredReverifyExpired = null,
        int maxDeferredReverifyAttemptsPerJob = 4,
        TimeSpan? maxTotalDeferredWait = null,
        TimeSpan? maxPerJobDeferredWait = null,
        Func<DateTime>? utcNowProvider = null,
        Action<int>? onDeferredQueueCountChanged = null,
        Action<JournalLoadFailureKind, string>? onJournalFatal = null,
        CancellationToken externalDispatchStopToken = default,
        Func<(bool Active, JournalLoadFailureKind Kind, string? Message)>? externalJournalFatalStateProvider = null,
        Func<int, CancellationToken, Task>? onBeforePreConnectThrottleForTest = null) where TClient : class
    {
        var requeue = new ConcurrentQueue<TJob>();
        // BUILD-02 (v2.3.8): remainingJobs をローカル関数より前に必ず宣言する
        int remainingJobs = totalJobCount;
        Func<DateTime> nowUtcFn = utcNowProvider ?? (() => DateTime.UtcNow);

        // v2.3.8 (P2-02): 各ジョブの「最初の復旧待ち登録時刻」基準の期限管理（転送開始時刻基準を廃止）。
        // 登録・昇格・ドレインの全経路で同一の期限判定ルールを適用する。
        var deferredLock = new object();
        var deferredItems = new List<(TJob Job, string Key, DateTime DueUtc, DateTime FirstDeferredUtc, int Attempts)>();
        var deferredInQueueKeys = new HashSet<string>(StringComparer.Ordinal);
        var deferredAttemptCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var deferredFirstEnqueuedUtcMap = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        DateTime? firstAnyDeferredUtc = null;
        int deferredScheduledTotal = 0;
        int deferredExpiredTotal = 0;
        int effectiveMaxDeferredAttempts = Math.Max(1, maxDeferredReverifyAttemptsPerJob);
        TimeSpan effectiveMaxPerJobDeferredWait = maxPerJobDeferredWait ?? maxTotalDeferredWait ?? TimeSpan.FromSeconds(45);
        TimeSpan effectiveMaxGlobalDeferredWait = maxTotalDeferredWait.HasValue
            ? (maxTotalDeferredWait.Value > effectiveMaxPerJobDeferredWait ? maxTotalDeferredWait.Value : effectiveMaxPerJobDeferredWait)
            : TimeSpan.FromMinutes(10);

        string GetDeferredKey(TJob j) => deferredJobKeySelector != null ? deferredJobKeySelector(j) : (j?.ToString() ?? Guid.NewGuid().ToString("N"));

        bool IsDeferredItemExpiredLocked(DateTime firstDeferredUtc, DateTime nowUtc)
        {
            if (nowUtc - firstDeferredUtc >= effectiveMaxPerJobDeferredWait) return true;
            if (firstAnyDeferredUtc.HasValue && nowUtc - firstAnyDeferredUtc.Value >= effectiveMaxGlobalDeferredWait) return true;
            return false;
        }

        int PromoteDueDeferredLocked(DateTime nowUtc, out List<(TJob Job, int Attempts)>? expiredOut)
        {
            int promoted = 0;
            expiredOut = null;
            for (int i = deferredItems.Count - 1; i >= 0; i--)
            {
                var item = deferredItems[i];
                if (IsDeferredItemExpiredLocked(item.FirstDeferredUtc, nowUtc))
                {
                    deferredItems.RemoveAt(i);
                    deferredInQueueKeys.Remove(item.Key);
                    expiredOut ??= new List<(TJob, int)>();
                    expiredOut.Add((item.Job, item.Attempts));
                    continue;
                }
                if (item.DueUtc <= nowUtc)
                {
                    deferredItems.RemoveAt(i);
                    deferredInQueueKeys.Remove(item.Key);
                    requeue.Enqueue(item.Job);
                    promoted++;
                }
            }
            return promoted;
        }

        void NotifyExpiredDeferredItems(List<(TJob Job, int Attempts)>? expiredList)
        {
            if (expiredList == null || expiredList.Count == 0) return;
            foreach (var exp in expiredList)
            {
                Interlocked.Decrement(ref remainingJobs);
                Interlocked.Increment(ref deferredExpiredTotal);
                onDeferredReverifyExpired?.Invoke(exp.Job, exp.Attempts);
            }
        }

        int TryPromoteDueDeferred()
        {
            List<(TJob Job, int Attempts)>? expiredOut = null;
            int promoted;
            int liveCountAfter;
            lock (deferredLock)
            {
                if (deferredItems.Count == 0) return 0;
                promoted = PromoteDueDeferredLocked(nowUtcFn(), out expiredOut);
                liveCountAfter = deferredItems.Count;
            }
            onDeferredQueueCountChanged?.Invoke(liveCountAfter);
            NotifyExpiredDeferredItems(expiredOut);
            return promoted;
        }

        bool TryScheduleDeferredReverify(TJob j, DateTime? dueUtcHint)
        {
            string key = GetDeferredKey(j);
            int nextAttempt;
            bool expired = false;
            lock (deferredLock)
            {
                if (deferredInQueueKeys.Contains(key))
                {
                    return true; // 重複登録を防止
                }
                DateTime nowUtc = nowUtcFn();
                if (!firstAnyDeferredUtc.HasValue) firstAnyDeferredUtc = nowUtc;
                if (!deferredFirstEnqueuedUtcMap.TryGetValue(key, out DateTime firstJobUtc))
                {
                    firstJobUtc = nowUtc;
                    deferredFirstEnqueuedUtcMap[key] = firstJobUtc;
                }
                deferredAttemptCounts.TryGetValue(key, out int prevAttempts);
                nextAttempt = prevAttempts + 1;
                if (nextAttempt > effectiveMaxDeferredAttempts || IsDeferredItemExpiredLocked(firstJobUtc, nowUtc))
                {
                    expired = true;
                }
                else
                {
                    deferredAttemptCounts[key] = nextAttempt;
                    DateTime jobDeadlineUtc = firstJobUtc + effectiveMaxPerJobDeferredWait;
                    DateTime due = dueUtcHint.HasValue && dueUtcHint.Value > nowUtc
                        ? dueUtcHint.Value
                        : nowUtc.AddMilliseconds(Math.Min(3000, 300 * nextAttempt));
                    if (due > jobDeadlineUtc) due = jobDeadlineUtc;
                    deferredItems.Add((j, key, due, firstJobUtc, nextAttempt));
                    deferredInQueueKeys.Add(key);
                    deferredScheduledTotal++;
                }
            }
            if (expired)
            {
                int liveAfterExp;
                lock (deferredLock) { liveAfterExp = deferredItems.Count; }
                onDeferredQueueCountChanged?.Invoke(liveAfterExp);
                Interlocked.Increment(ref deferredExpiredTotal);
                onDeferredReverifyExpired?.Invoke(j, nextAttempt - 1);
                return false;
            }
            int liveAfterAdd;
            lock (deferredLock) { liveAfterAdd = deferredItems.Count; }
            onDeferredQueueCountChanged?.Invoke(liveAfterAdd);
            Interlocked.Increment(ref remainingJobs);
            return true;
        }
        int everConnectedWorkers = 0;
        int currentActive = 0;
        int maxConcurrentActive = 0;
        int spawnedTotal = 0;
        int replacementSpawns = 0;
        int abortedBeforeConnect = 0;
        int authFailedFlag = 0;
        int securityRejectedFlag = 0;
        int journalFatalFlag = 0;
        int journalFatalKindInt = 0;
        string? journalFatalMessage = null;
        bool replacementLimitReached = false;
        // v2.7.26 (N4): 認証失敗・セキュリティ拒否・共通ジャーナル障害の発生時に、
        // 空チャネル待機・スロットル待機・遅延待機中の全ワーカーを即座に起床させ新規ジョブ投入を停止する専用トークン。
        // 既にリモート変更へ入った処理 (processJobAsync へ渡す ct) とは分離する。
        using var stopNewDispatchCts = externalDispatchStopToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, externalDispatchStopToken)
            : CancellationTokenSource.CreateLinkedTokenSource(ct);
        var dispatchCt = stopNewDispatchCts.Token;
        void SyncExternalJournalFatalStateIfActive()
        {
            if (externalJournalFatalStateProvider == null) return;
            var ext = externalJournalFatalStateProvider();
            if (ext.Active)
            {
                Interlocked.CompareExchange(ref journalFatalMessage, ext.Message ?? "復旧ジャーナルの共通障害により新規転送を保留しました。", null);
                if (Interlocked.Exchange(ref journalFatalFlag, 1) == 0)
                {
                    Volatile.Write(ref journalFatalKindInt, (int)ext.Kind);
                    try { stopNewDispatchCts.Cancel(); } catch { }
                }
            }
        }
        bool IsFatalStopSignaled()
            => Volatile.Read(ref authFailedFlag) != 0 ||
               Volatile.Read(ref securityRejectedFlag) != 0 ||
               Volatile.Read(ref journalFatalFlag) != 0 ||
               externalDispatchStopToken.IsCancellationRequested;
        void SignalStopNewDispatch()
        {
            try { stopNewDispatchCts.Cancel(); } catch { }
        }
        string? authFailureMessage = null;
        string? securityRejectedMessage = null;
        string? unexpectedExceptionMessage = null;
        string? replacementLimitMessage = null;
        var unexpectedExceptions = new ConcurrentBag<Exception>();
        var poolLock = new object();
        var tasks = new List<Task>();
        int throughputEvalBusy = 0;

        void TryEvaluateAndApplyThroughput(bool allowLegacySuccessRamp)
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref authFailedFlag) != 0 || Volatile.Read(ref securityRejectedFlag) != 0 || Volatile.Read(ref journalFatalFlag) != 0)
                return;
            int remSnapshot = Volatile.Read(ref remainingJobs);
            // P2-04 (v1.7.2) / P2-03 (v1.7.6): Auto-Turbo OFF (controller == null) の手動並列モードでも残件数込みで定常実測性能を評価
            if (controller == null)
            {
                if (onEvaluateManualCompressionWithRemaining != null || onEvaluateManualCompression != null)
                {
                    if (Interlocked.CompareExchange(ref throughputEvalBusy, 1, 0) != 0) return;
                    try
                    {
                        int procNow = runtimeCounters != null ? runtimeCounters.ProcessingWorkers : Math.Max(1, Volatile.Read(ref currentActive));
                        if (onEvaluateManualCompressionWithRemaining != null)
                            onEvaluateManualCompressionWithRemaining(fixedMaxWorkers, procNow, remSnapshot);
                        else
                            onEvaluateManualCompression!(fixedMaxWorkers, procNow);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref throughputEvalBusy, 0);
                    }
                }
                return;
            }
            if (onEvaluateThroughputProposal != null)
            {
                if (Interlocked.CompareExchange(ref throughputEvalBusy, 1, 0) != 0) return;
                try
                {
                    // P2-02 & P2-03 (v1.6.3/v1.6.4) & P2-01 (v1.7.6):
                    // 1) 実処理並列数 (ProcessingWorkers) を優先使用し、待機中ワーカーの混同を排除する。
                    // 2) SafetyEpoch と圧縮状態世代 (IsContextStillValid) の双方を、並列上限変更前・ワーカー追加前・確定前の全段階で照合し、
                    //    古い提案による実並列上限の変更や余剰ワーカー起動を完全に防止する。
                    long epochBefore = controller.SafetyEpoch;
                    int procNow = runtimeCounters != null
                        ? runtimeCounters.ProcessingWorkers
                        : controller.ActiveWorkerCount;
                    var proposal = onEvaluateThroughputProposal(controller.CurrentLimit, procNow, remSnapshot);
                    if (proposal != null)
                    {
                        bool InvokeOutcome(bool approvedArg, int limitArg)
                        {
                            if (proposal.OnSafetyOutcomeWithCommitResult != null)
                            {
                                return proposal.OnSafetyOutcomeWithCommitResult(approvedArg, limitArg);
                            }
                            proposal.OnSafetyOutcome?.Invoke(approvedArg, limitArg);
                            return approvedArg;
                        }

                        bool contextStillValid = proposal.IsContextStillValid?.Invoke() ?? true;
                        if (!proposal.HasAdjustmentRequest)
                        {
                            bool stillSafe = controller.SafetyEpoch == epochBefore && contextStillValid;
                            InvokeOutcome(stillSafe, controller.CurrentLimit);
                        }
                        else if (!proposal.RequiresLimitChange)
                        {
                            bool globalThrottled = isGlobalThrottleActive?.Invoke() == true;
                            bool stillSafe = controller.SafetyEpoch == epochBefore && !globalThrottled && contextStillValid;
                            InvokeOutcome(stillSafe, controller.CurrentLimit);
                        }
                        else if (!contextStillValid)
                        {
                            InvokeOutcome(false, controller.CurrentLimit);
                        }
                        else
                        {
                            bool globalThrottled = isGlobalThrottleActive?.Invoke() == true;
                            var applyTok = controller.TryApplyThroughputAdjustmentWithRollbackToken(
                                proposal.RequestedTargetWorkers,
                                expectedSafetyEpoch: epochBefore,
                                isGlobalThrottleActive: globalThrottled,
                                verifyContextStillValid: proposal.IsContextStillValid);
                            bool changed = applyTok.Changed;
                            int prevLim = applyTok.PreviousLimit;
                            int appliedLim = applyTok.AppliedLimit;
                            long appliedEpoch = applyTok.AppliedSafetyEpoch;
                            bool rolledBack = false;
                            bool spawned = false;

                            void RollbackIfStaleAndNoUrgentBackoff()
                            {
                                if (!changed || rolledBack) return;
                                rolledBack = true;
                                controller.TryRollbackStaleThroughputAdjustment(
                                    appliedEpoch,
                                    appliedLim,
                                    prevLim,
                                    applyTok.PreviousPeakLimitReached,
                                    applyTok.PreviousLastAdjustUtc);
                            }

                            bool contextAfterApply = proposal.IsContextStillValid?.Invoke() ?? true;
                            bool stillConsistent = changed && contextAfterApply && controller.IsSafetyStateStillMatching(appliedEpoch, appliedLim);
                            if (changed && !contextAfterApply)
                            {
                                RollbackIfStaleAndNoUrgentBackoff();
                            }

                            if (stillConsistent && appliedLim > prevLim)
                            {
                                lock (poolLock)
                                {
                                    bool contextInsideLock = proposal.IsContextStillValid?.Invoke() ?? true;
                                    if (contextInsideLock && controller.IsSafetyStateStillMatching(appliedEpoch, appliedLim))
                                    {
                                        int toAdd = controller.ComputeWorkersToSpawn(remSnapshot);
                                        if (toAdd > 0)
                                        {
                                            SpawnAdditionalLocked(toAdd, isReplacement: false, initialBatch: false);
                                            spawned = true;
                                        }
                                        if (!(proposal.IsContextStillValid?.Invoke() ?? true))
                                        {
                                            RollbackIfStaleAndNoUrgentBackoff();
                                            stillConsistent = false;
                                        }
                                    }
                                    else if (!contextInsideLock)
                                    {
                                        RollbackIfStaleAndNoUrgentBackoff();
                                        stillConsistent = false;
                                    }
                                }
                                bool contextAfterSpawn = proposal.IsContextStillValid?.Invoke() ?? true;
                                if (!contextAfterSpawn)
                                {
                                    RollbackIfStaleAndNoUrgentBackoff();
                                }
                                stillConsistent = stillConsistent && contextAfterSpawn && controller.IsSafetyStateStillMatching(appliedEpoch, appliedLim);
                            }

                            bool contextBeforeCommit = proposal.IsContextStillValid?.Invoke() ?? true;
                            if (!contextBeforeCommit)
                            {
                                RollbackIfStaleAndNoUrgentBackoff();
                            }
                            stillConsistent = stillConsistent && contextBeforeCommit && controller.IsSafetyStateStillMatching(appliedEpoch, appliedLim);

                            // P2-02 (v1.7.8): オプティマイザー内部の最終確定結果 (committed) を受け取り、
                            // 最終確定処理で提案が棄却された場合も即座に並列上限・ピーク値を安全ロールバックする
                            bool committed = InvokeOutcome(stillConsistent, stillConsistent ? appliedLim : controller.CurrentLimit);
                            if (changed && (!stillConsistent || !committed))
                            {
                                RollbackIfStaleAndNoUrgentBackoff();
                            }
                            else if (stillConsistent && committed && spawned)
                            {
                                onRampUp?.Invoke(appliedLim);
                            }
                        }
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref throughputEvalBusy, 0);
                }
            }
            else if (onJobCompletedEvaluateThroughput != null)
            {
                if (Interlocked.CompareExchange(ref throughputEvalBusy, 1, 0) != 0) return;
                try
                {
                    long epochBefore = controller.SafetyEpoch;
                    int actNow = runtimeCounters != null ? runtimeCounters.ActiveWorkers : controller.ActiveWorkerCount;
                    int? throughputTarget = onJobCompletedEvaluateThroughput(controller.CurrentLimit, actNow, remSnapshot);
                    if (throughputTarget.HasValue)
                    {
                        bool globalThrottled = isGlobalThrottleActive?.Invoke() == true;
                        var (changed, prevLim, appliedLim) = controller.TryApplyThroughputAdjustment(
                            throughputTarget.Value,
                            expectedSafetyEpoch: epochBefore,
                            isGlobalThrottleActive: globalThrottled);
                        if (changed && appliedLim > prevLim)
                        {
                            lock (poolLock)
                            {
                                int toAdd = controller.ComputeWorkersToSpawn(remSnapshot);
                                if (toAdd > 0) SpawnAdditionalLocked(toAdd, isReplacement: false, initialBatch: false);
                            }
                            onRampUp?.Invoke(appliedLim);
                        }
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref throughputEvalBusy, 0);
                }
            }
            else if (allowLegacySuccessRamp)
            {
                var (increased, newLim) = controller.RecordSuccess();
                if (increased)
                {
                    lock (poolLock)
                    {
                        int toAdd = controller.ComputeWorkersToSpawn(remSnapshot);
                        if (toAdd > 0) SpawnAdditionalLocked(toAdd, isReplacement: false, initialBatch: false);
                    }
                    onRampUp?.Invoke(newLim);
                }
            }
        }

        if (runtimeCounters != null &&
            ((controller != null && (onEvaluateThroughputProposal != null || onJobCompletedEvaluateThroughput != null)) ||
             (controller == null && (onEvaluateManualCompression != null || onEvaluateManualCompressionWithRemaining != null))))
        {
            runtimeCounters.SetThroughputEvalTrigger(() => TryEvaluateAndApplyThroughput(allowLegacySuccessRamp: false));
        }

        int SpawnAdditionalLocked(int count, bool isReplacement, bool initialBatch)
        {
            int spawnedNow = 0;
            for (int i = 0; i < count; i++)
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref authFailedFlag) != 0 || Volatile.Read(ref securityRejectedFlag) != 0 || Volatile.Read(ref journalFatalFlag) != 0)
                    break;
                if (isReplacement)
                {
                    if (replacementSpawns >= maxReplacementSpawns)
                    {
                        replacementLimitReached = true;
                        break;
                    }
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
                spawnedNow++;
            }
            return spawnedNow;
        }

        async Task RunWorkerAsync(int wid, bool initialBatch)
        {
            var clientSlot = new WorkerClientSlot<TClient>(null, disposeClientAsync);
            bool countedActive = false;
            bool cleanQueueDrainExit = false;
            try
            {
                if (initialBatch && wid > 0 && initialStaggerMs > 0 &&
                    (shouldSkipInitialStaggerForWorker == null || !shouldSkipInitialStaggerForWorker(wid)))
                {
                    try { await Task.Delay(wid * initialStaggerMs, dispatchCt); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && IsFatalStopSignaled()) { return; }
                }
                if (IsFatalStopSignaled() || dispatchCt.IsCancellationRequested) return;
                if (onBeforePreConnectThrottleForTest != null)
                {
                    try { await onBeforePreConnectThrottleForTest(wid, dispatchCt); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && IsFatalStopSignaled()) { return; }
                }
                if (IsFatalStopSignaled() || dispatchCt.IsCancellationRequested) return;
                if (waitIfGloballyThrottledAsync != null)
                {
                    try { await waitIfGloballyThrottledAsync(dispatchCt); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && IsFatalStopSignaled()) { return; }
                }

                if (controller != null && controller.TryCancelConnectingIfExcess(wid))
                {
                    Interlocked.Increment(ref abortedBeforeConnect);
                    return;
                }
                if (ct.IsCancellationRequested || IsFatalStopSignaled() || dispatchCt.IsCancellationRequested)
                {
                    return;
                }

                runtimeCounters?.MarkConnecting(wid);
                var connectSw = System.Diagnostics.Stopwatch.StartNew();
                WorkerConnectResult<TClient> connectRes;
                try
                {
                    connectRes = await connectWorkerAsync(wid, initialBatch, dispatchCt);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && IsFatalStopSignaled())
                {
                    controller?.MarkWorkerExited(wid);
                    return;
                }
                finally
                {
                    connectSw.Stop();
                    runtimeCounters?.MarkConnectFinished(wid);
                    if (connectSw.Elapsed > TimeSpan.Zero) onWorkerConnectDuration?.Invoke(connectSw.Elapsed);
                }
                if (!connectRes.IsSucceeded || connectRes.Client == null)
                {
                    // 念のため失敗結果にクライアントが乗っていた場合も安全解放してから枠を返す
                    if (connectRes.Client != null)
                    {
                        await clientSlot.ReplaceAsync(connectRes.Client, CancellationToken.None);
                        await clientSlot.DisposeCurrentAsync(CancellationToken.None);
                    }
                    controller?.MarkWorkerExited(wid);

                    if (connectRes.Outcome == WorkerConnectOutcomeKind.AuthenticationFailed)
                    {
                        Interlocked.CompareExchange(ref authFailureMessage, connectRes.ErrorMessage ?? "認証に失敗しました。", null);
                        if (Interlocked.Exchange(ref authFailedFlag, 1) == 0)
                        {
                            SignalStopNewDispatch();
                            onAuthFatal?.Invoke(connectRes.ErrorMessage ?? "認証に失敗しました。");
                        }
                        return;
                    }
                    if (connectRes.Outcome == WorkerConnectOutcomeKind.SecurityRejected)
                    {
                        Interlocked.CompareExchange(ref securityRejectedMessage, connectRes.ErrorMessage ?? "セキュリティ検証により接続が拒否されました。", null);
                        if (Interlocked.Exchange(ref securityRejectedFlag, 1) == 0)
                        {
                            SignalStopNewDispatch();
                            onSecurityRejected?.Invoke(connectRes.ErrorMessage ?? "セキュリティ検証により接続が拒否されました。");
                        }
                        return;
                    }
                    if (connectRes.Outcome == WorkerConnectOutcomeKind.AbortedByLimit)
                    {
                        Interlocked.Increment(ref abortedBeforeConnect);
                        return;
                    }
                    if (connectRes.Outcome == WorkerConnectOutcomeKind.TransientFailed &&
                        controller != null &&
                        !ct.IsCancellationRequested &&
                        Volatile.Read(ref authFailedFlag) == 0 &&
                        Volatile.Read(ref securityRejectedFlag) == 0 && Volatile.Read(ref journalFatalFlag) == 0)
                    {
                        lock (poolLock)
                        {
                            int need = controller.ComputeWorkersToSpawn(Volatile.Read(ref remainingJobs));
                            if (need > 0) SpawnAdditionalLocked(need, isReplacement: true, initialBatch: false);
                        }
                    }
                    return;
                }

                if (IsFatalStopSignaled() || dispatchCt.IsCancellationRequested)
                {
                    await clientSlot.ReplaceAsync(connectRes.Client, CancellationToken.None);
                    await clientSlot.DisposeCurrentAsync(CancellationToken.None);
                    controller?.MarkWorkerExited(wid);
                    return;
                }
                await clientSlot.ReplaceAsync(connectRes.Client, CancellationToken.None);
                controller?.MarkWorkerConnected(wid);
                Interlocked.Increment(ref everConnectedWorkers);
                countedActive = true;
                runtimeCounters?.MarkConnectedHealthy(wid);
                int nowAct = Interlocked.Increment(ref currentActive);
                int prevMax;
                do
                {
                    prevMax = Volatile.Read(ref maxConcurrentActive);
                    if (nowAct <= prevMax) break;
                } while (Interlocked.CompareExchange(ref maxConcurrentActive, nowAct, prevMax) != prevMax);

                while (!dispatchCt.IsCancellationRequested)
                {
                    if (IsFatalStopSignaled())
                        break;
                    if (controller != null && controller.TryRetireIfExcessWorker(wid))
                        break;

                    TJob job;
                    TryPromoteDueDeferred();
                    if (!requeue.TryDequeue(out job!))
                    {
                        bool canRead;
                        try
                        {
                            canRead = await jobReader.WaitToReadAsync(dispatchCt);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested && IsFatalStopSignaled())
                        {
                            break;
                        }
                        if (IsFatalStopSignaled())
                            break;
                        if (!canRead)
                        {
                            TryPromoteDueDeferred();
                            if (!requeue.TryDequeue(out job!))
                            {
                                cleanQueueDrainExit = true;
                                break;
                            }
                        }
                        else if (!jobReader.TryRead(out job!))
                        {
                            continue;
                        }
                    }

                    if (IsFatalStopSignaled() || dispatchCt.IsCancellationRequested)
                    {
                        requeue.Enqueue(job);
                        break;
                    }

                    Interlocked.Decrement(ref remainingJobs);
                    if (waitIfGloballyThrottledAsync != null)
                    {
                        try
                        {
                            await waitIfGloballyThrottledAsync(dispatchCt);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested && IsFatalStopSignaled())
                        {
                            requeue.Enqueue(job);
                            Interlocked.Increment(ref remainingJobs);
                            break;
                        }
                    }

                    // v2.7.26 (N4): 待機解除直後・processJobAsync 投入直前にも共通停止を再確認し、停止後の新規ジョブ開始を完全遮断する
                    if (IsFatalStopSignaled() || dispatchCt.IsCancellationRequested)
                    {
                        requeue.Enqueue(job);
                        Interlocked.Increment(ref remainingJobs);
                        break;
                    }

                    runtimeCounters?.MarkJobStarted(wid);
                    WorkerJobResult<TClient> jobRes;
                    bool shouldEvalOnCompletion = false;
                    try
                    {
                        jobRes = await processJobAsync(wid, clientSlot, job, ct);
                        shouldEvalOnCompletion = jobRes.CompletedForRampUp && !jobRes.RequeueJob && !jobRes.IsAuthFatal && !jobRes.IsSecurityRejected && !jobRes.IsJournalFatal && !externalDispatchStopToken.IsCancellationRequested;
                        if (shouldEvalOnCompletion && (controller != null || onEvaluateManualCompression != null || onEvaluateManualCompressionWithRemaining != null))
                        {
                            // P2-02 (v1.6.4) / P2-04 (v1.7.2): Auto-Turbo 有効時・手動並列 Auto-Compression 有効時の双方でジョブ完了直後に評価
                            TryEvaluateAndApplyThroughput(allowLegacySuccessRamp: true);
                        }
                    }
                    finally
                    {
                        runtimeCounters?.MarkJobEnded(wid);
                    }
                    if (jobRes.UpdatedClient != null && !ReferenceEquals(jobRes.UpdatedClient, clientSlot.Current))
                    {
                        await clientSlot.ReplaceAsync(jobRes.UpdatedClient, CancellationToken.None);
                    }

                    // v2.7.33 (R1): 共通致命停止 (認証・セキュリティ・共通ジャーナル障害・外部停止通知) は
                    // DeferForReverify / RequeueJob より必ず優先して判定し、全待機ワーカーを即時起床させる。
                    if (jobRes.IsAuthFatal)
                    {
                        Interlocked.CompareExchange(ref authFailureMessage, jobRes.AuthFatalMessage ?? "認証エラー(530)を検知しました。", null);
                        if (Interlocked.Exchange(ref authFailedFlag, 1) == 0)
                        {
                            SignalStopNewDispatch();
                            onAuthFatal?.Invoke(jobRes.AuthFatalMessage ?? "認証エラー(530)を検知しました。");
                        }
                        break;
                    }

                    if (jobRes.IsSecurityRejected)
                    {
                        Interlocked.CompareExchange(ref securityRejectedMessage, jobRes.SecurityRejectedMessage ?? "セキュリティ検証により接続が拒否されました。", null);
                        if (Interlocked.Exchange(ref securityRejectedFlag, 1) == 0)
                        {
                            SignalStopNewDispatch();
                            onSecurityRejected?.Invoke(jobRes.SecurityRejectedMessage ?? "セキュリティ検証により接続が拒否されました。");
                        }
                        break;
                    }

                    if (jobRes.IsJournalFatal)
                    {
                        Interlocked.CompareExchange(ref journalFatalMessage, jobRes.JournalFatalMessage ?? "復旧ジャーナルの共通障害により新規転送を保留しました。", null);
                        if (Interlocked.Exchange(ref journalFatalFlag, 1) == 0)
                        {
                            Volatile.Write(ref journalFatalKindInt, (int)jobRes.JournalFailureKind);
                            SignalStopNewDispatch();
                            onJournalFatal?.Invoke(jobRes.JournalFailureKind, jobRes.JournalFatalMessage ?? "復旧ジャーナルの共通障害により新規転送を保留しました。");
                        }
                        break;
                    }

                    if (externalDispatchStopToken.IsCancellationRequested)
                    {
                        SyncExternalJournalFatalStateIfActive();
                        SignalStopNewDispatch();
                        break;
                    }

                    if (jobRes.DeferForReverify)
                    {
                        // v2.3.7 (P2-07): 遅延再検証キューへ退避し、ワーカーは停止せず他の正常ファイルの転送を即座に継続する
                        TryScheduleDeferredReverify(job, jobRes.DeferReverifyUntilUtc);
                        continue;
                    }

                    if (jobRes.RequeueJob)
                    {
                        requeue.Enqueue(job);
                        Interlocked.Increment(ref remainingJobs);
                        break;
                    }

                    // 完了時の並列最適化評価は MarkJobEnded(wid) の直前で実行済み
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                // P2-06 (v1.5.3) / P2-03 (v1.5.5): 予期しないワーカー例外を専用スロットへ構造化回収
                unexpectedExceptions.Add(ex);
                Interlocked.CompareExchange(ref unexpectedExceptionMessage, ex.Message, null);
                onUnexpectedWorkerException?.Invoke(wid, ex);
            }
            finally
            {
                // P2-03 (v1.6.3): 切断・解放処理へ入った瞬間に実稼働数 (ActiveWorkers/ProcessingWorkers) から即時除外し、
                // 一方でサーバー接続枠 (controller.MarkWorkerExited) はクライアント切断完了まで確実に保持する
                runtimeCounters?.MarkDisconnecting(wid);
                bool canReturnClean = cleanQueueDrainExit &&
                                      tryReturnHealthyClientOnCleanExitAsync != null &&
                                      !ct.IsCancellationRequested &&
                                      Volatile.Read(ref authFailedFlag) == 0 &&
                                      Volatile.Read(ref securityRejectedFlag) == 0 && Volatile.Read(ref journalFatalFlag) == 0;
                if (canReturnClean)
                {
                    await clientSlot.TryReleaseForReuseOrDisposeAsync(tryReturnHealthyClientOnCleanExitAsync, CancellationToken.None);
                }
                else
                {
                    await clientSlot.DisposeCurrentAsync(CancellationToken.None);
                }
                if (countedActive)
                {
                    Interlocked.Decrement(ref currentActive);
                }
                runtimeCounters?.MarkExited(wid);
                controller?.MarkWorkerExited(wid);
            }
        }

        int initialCount = controller != null
            ? Math.Min(controller.CurrentLimit, Math.Max(1, totalJobCount))
            : Math.Min(Math.Max(1, fixedMaxWorkers), Math.Max(1, totalJobCount));

        lock (poolLock)
        {
            SpawnAdditionalLocked(initialCount, isReplacement: false, initialBatch: true);
        }

        // P2-06 (v1.5.3): !t.IsCompleted のみでなく、追加された全ワーカータスクをインデックス順に漏れなく回収する
        int observedIdx = 0;
        while (true)
        {
            List<Task> batchToAwait;
            lock (poolLock)
            {
                if (observedIdx < tasks.Count)
                {
                    batchToAwait = tasks.GetRange(observedIdx, tasks.Count - observedIdx);
                    observedIdx = tasks.Count;
                }
                else if (!requeue.IsEmpty &&
                         !ct.IsCancellationRequested &&
                         Volatile.Read(ref authFailedFlag) == 0 &&
                         Volatile.Read(ref securityRejectedFlag) == 0 && Volatile.Read(ref journalFatalFlag) == 0 &&
                         Volatile.Read(ref everConnectedWorkers) > 0 &&
                         Volatile.Read(ref currentActive) == 0)
                {
                    // P1-01 (v1.5.4): 実際に補充タスクを生成できた場合のみ継続し、補充上限到達等で 0 件なら無限ループせず安全終了する
                    int spawned = SpawnAdditionalLocked(1, isReplacement: true, initialBatch: false);
                    if (spawned > 0)
                    {
                        continue;
                    }
                    Interlocked.CompareExchange(
                        ref replacementLimitMessage,
                        "ワーカーの補充上限に達したため、残りの再配分ジョブを未完了として安全終了しました。",
                        null);
                    break;
                }
                else
                {
                    DateTime? earliestWakeUtc = null;
                    List<(TJob Job, int Attempts)>? expiredBatch = null;
                    bool abortDeferredDrain = false;
                    bool promotedAndSpawned = false;
                    int? deferredCountAfterIdleDrain = null;
                    lock (deferredLock)
                    {
                        if (deferredItems.Count > 0)
                        {
                            int countBefore = deferredItems.Count;
                            DateTime nowUtc = nowUtcFn();
                            if (Volatile.Read(ref journalFatalFlag) != 0 || externalDispatchStopToken.IsCancellationRequested)
                            {
                                // v2.7.26 (N4): 共通ジャーナル障害による停止時は、期限前の遅延再検証項目を
                                // 「期限超過失敗 (DeferredReverifyExpired)」へ誤変換せず、Pending のまま
                                // 呼び出し元の共通保留回収 (Held / 結果要確認) へ引き継ぐ。
                                int heldDeferredCount = deferredItems.Count;
                                deferredItems.Clear();
                                deferredInQueueKeys.Clear();
                                Interlocked.Add(ref remainingJobs, -heldDeferredCount);
                                abortDeferredDrain = true;
                                deferredCountAfterIdleDrain = 0;
                            }
                            else if (ct.IsCancellationRequested ||
                                Volatile.Read(ref authFailedFlag) != 0 ||
                                Volatile.Read(ref securityRejectedFlag) != 0)
                            {
                                expiredBatch = deferredItems.Select(x => (x.Job, x.Attempts)).ToList();
                                deferredItems.Clear();
                                deferredInQueueKeys.Clear();
                                abortDeferredDrain = true;
                                deferredCountAfterIdleDrain = 0;
                            }
                            else
                            {
                                int promotedNow = PromoteDueDeferredLocked(nowUtc, out expiredBatch);
                                if (deferredItems.Count != countBefore)
                                {
                                    deferredCountAfterIdleDrain = deferredItems.Count;
                                }
                                if (promotedNow > 0)
                                {
                                    int spawnedDef = SpawnAdditionalLocked(1, isReplacement: false, initialBatch: false);
                                    if (spawnedDef > 0) promotedAndSpawned = true;
                                }
                                if (!promotedAndSpawned && deferredItems.Count > 0)
                                {
                                    DateTime minDue = deferredItems.Min(x => x.DueUtc);
                                    DateTime minExp = deferredItems.Min(x => x.FirstDeferredUtc + effectiveMaxPerJobDeferredWait);
                                    earliestWakeUtc = minDue <= minExp ? minDue : minExp;
                                }
                            }
                        }
                    }

                    if (deferredCountAfterIdleDrain.HasValue)
                    {
                        onDeferredQueueCountChanged?.Invoke(deferredCountAfterIdleDrain.Value);
                    }
                    NotifyExpiredDeferredItems(expiredBatch);
                    if (abortDeferredDrain) break;
                    if (promotedAndSpawned) continue;

                    if (earliestWakeUtc.HasValue)
                    {
                        TimeSpan waitSpan = earliestWakeUtc.Value - nowUtcFn();
                        if (waitSpan <= TimeSpan.Zero)
                        {
                            continue;
                        }
                        if (waitSpan > TimeSpan.FromSeconds(1)) waitSpan = TimeSpan.FromSeconds(1);
                        if (waitSpan < TimeSpan.FromMilliseconds(10)) waitSpan = TimeSpan.FromMilliseconds(10);
                        batchToAwait = new List<Task> { Task.Delay(waitSpan, dispatchCt) };
                    }
                    else
                    {
                        break;
                    }
                }
            }

            foreach (var t in batchToAwait)
            {
                try { await t; }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    unexpectedExceptions.Add(ex);
                    Interlocked.CompareExchange(ref unexpectedExceptionMessage, ex.Message, null);
                }
            }
        }

        runtimeCounters?.SetThroughputEvalTrigger(null);
        bool finalAuthFailed = Volatile.Read(ref authFailedFlag) != 0;
        bool finalSecRejected = Volatile.Read(ref securityRejectedFlag) != 0;
        var finalUnexpected = unexpectedExceptions.ToList();
        SyncExternalJournalFatalStateIfActive();
        bool finalJournalFatal = Volatile.Read(ref journalFatalFlag) != 0;
        string? primaryReason = ManagedWorkerPoolSummary.ResolvePrioritizedReason(
            finalAuthFailed, authFailureMessage,
            finalSecRejected, securityRejectedMessage,
            finalUnexpected.Count, unexpectedExceptionMessage,
            replacementLimitReached, replacementLimitMessage)
            ?? (finalJournalFatal ? journalFatalMessage : null);

        return new ManagedWorkerPoolSummary(
            EverConnectedWorkers: Volatile.Read(ref everConnectedWorkers),
            SpawnedTotal: spawnedTotal,
            ReplacementSpawns: replacementSpawns,
            AbortedBeforeConnectCount: Volatile.Read(ref abortedBeforeConnect),
            MaxConcurrentActive: Volatile.Read(ref maxConcurrentActive),
            AuthFailed: finalAuthFailed,
            SecurityRejected: finalSecRejected,
            FatalErrorMessage: primaryReason,
            UnexpectedWorkerExceptions: finalUnexpected,
            RemainingRequeuedJobs: requeue.Count,
            ReplacementLimitReached: replacementLimitReached,
            AuthFailureMessage: authFailureMessage,
            SecurityRejectedMessage: securityRejectedMessage,
            UnexpectedExceptionMessage: unexpectedExceptionMessage,
            ReplacementLimitMessage: replacementLimitMessage,
            DeferredReverifyScheduledCount: Volatile.Read(ref deferredScheduledTotal),
            DeferredReverifyExpiredCount: Volatile.Read(ref deferredExpiredTotal),
            JournalFatal: finalJournalFatal,
            JournalFailureKind: (JournalLoadFailureKind)Volatile.Read(ref journalFatalKindInt),
            JournalFatalMessage: journalFatalMessage);
    }

    /// <summary>
    /// 既存テスト互換のオーバーロード（内部で WorkerClientSlot 版の RunManagedWorkerPoolWithSlotAsync へ直接委譲する）。
    /// </summary>
    internal static Task<ManagedWorkerPoolSummary> RunManagedWorkerPoolAsync<TJob, TClient>(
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
        => RunManagedWorkerPoolWithSlotAsync<TJob, TClient>(
            jobReader,
            totalJobCount,
            fixedMaxWorkers,
            controller,
            waitIfGloballyThrottledAsync,
            connectWorkerAsync,
            disposeClientAsync,
            (wid, slot, job, tok) => processJobAsync(wid, slot.Current!, job, tok),
            onAuthFatal,
            onSecurityRejected,
            onRampUp,
            ct,
            initialStaggerMs,
            maxReplacementSpawns);

    /// <summary>
    /// 既存テスト互換の簡易ラッパー（内部で本番同一の RunManagedWorkerPoolWithSlotAsync を直接実行する）。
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
        var summary = await RunManagedWorkerPoolWithSlotAsync<TJob, object>(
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
            processJobAsync: async (wid, slot, job, tok) =>
            {
                bool ok = await processJobAsync(wid, job, tok);
                if (ok) Interlocked.Increment(ref completed);
                return new WorkerJobResult<object>(slot.Current, CompletedForRampUp: ok, IsAuthFatal: false);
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

    private static readonly BoundedSmartMetadataCache.ScopeIdentity StandaloneScope = new(
        Host: "standalone",
        Port: 0,
        Account: "",
        Protocol: EncryptionOption.PlainFtp,
        ResourceKey: "standalone",
        SiteKey: "standalone",
        ConnectionGeneration: 0,
        WebDavBasePath: "",
        S3Bucket: "");

    private readonly BoundedSmartMetadataCache _backingCache;
    private readonly BoundedSmartMetadataCache.ScopeIdentity _baseScope;
    private long _activeGeneration;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _dirLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _ensuredDirGenerations = new(StringComparer.Ordinal);

    private int _cacheNotFoundHits;
    private int _preCreatedDirCount;
    private int _skippedCreateDirCalls;
    private int _preScannedDirCount;

    private BoundedSmartMetadataCache.ScopeIdentity _scope
        => _baseScope with { ConnectionGeneration = Volatile.Read(ref _activeGeneration) };

    /// <summary>
    /// v2.4.8 / v2.4.10 (P2-01 / P2-02): 単一の BoundedSmartMetadataCache を共有バックエンドとして使用し、
    /// 新旧キャッシュ間の二重保持を解消するとともに、構造化された格納結果 (Stored / OversizedFresh / StaleGeneration)
    /// および接続世代同期によって無効化・再接続時の競合復活を防止する。
    /// </summary>
    public UploadBatchOptimizationContext(
        BoundedSmartMetadataCache? sharedSmartCache = null,
        BoundedSmartMetadataCache.ScopeIdentity? sharedScope = null,
        int maxDirectories = BoundedSmartMetadataCache.DefaultMaxDirectories,
        int maxTotalEntries = BoundedSmartMetadataCache.DefaultMaxTotalEntries)
    {
        _backingCache = sharedSmartCache ?? new BoundedSmartMetadataCache(maxDirectories, maxTotalEntries);
        _baseScope = sharedScope ?? StandaloneScope;
        _activeGeneration = _baseScope.ConnectionGeneration;
    }

    public string SiteKey => _baseScope.SiteKey;
    public long ActiveConnectionGeneration => Volatile.Read(ref _activeGeneration);
    public int CacheNotFoundHits => Volatile.Read(ref _cacheNotFoundHits);
    public int PreCreatedDirCount => Volatile.Read(ref _preCreatedDirCount);
    public int SkippedCreateDirCalls => Volatile.Read(ref _skippedCreateDirCalls);
    public int PreScannedDirCount => Volatile.Read(ref _preScannedDirCount);
    public int CachedDirectoryCount => _backingCache.DirectoryCount;
    public int CachedTotalEntries => _backingCache.TotalCachedEntries;
    public long OversizedListingRejectionCount => _backingCache.OversizedListingRejectionCount;

    public bool IsDirectoryEnsured(string remoteDir)
    {
        string norm = FtpTransferEngine.NormalizeRemotePath(remoteDir);
        if (norm == "/") return true;
        return _ensuredDirGenerations.TryGetValue(norm, out long gen) && gen == Volatile.Read(ref _activeGeneration);
    }

    /// <summary>
    /// v2.5.0 (P2-01): 確認開始時の世代トークン (expectedToken) を受け取り、
    /// キャッシュロック内で接続世代・変更世代を検証したうえで原子的に確認済みフラグを更新する。
    /// 再接続や同一世代内の無効化後に古い確認結果が復活する競合を完全に防止する。
    /// </summary>
    public MetadataCacheStoreOutcome MarkDirectoryEnsuredWithOutcome(
        string remoteDir,
        bool createdByBatch = false,
        BoundedSmartMetadataCache.CacheVersionToken? expectedToken = null)
    {
        string norm = FtpTransferEngine.NormalizeRemotePath(remoteDir);
        if (norm == "/") return MetadataCacheStoreOutcome.Stored;

        var scopeForStore = expectedToken.HasValue
            ? _baseScope with { ConnectionGeneration = expectedToken.Value.ScopeGeneration }
            : _scope;

        if (createdByBatch)
        {
            return _backingCache.TryStoreDirectoryListingWithOutcome(
                scopeForStore,
                norm,
                Array.Empty<FtpListItem>(),
                hasDotVisibility: true,
                fromStructuredListing: true,
                wasCreatedByBatch: true,
                directoryExists: true,
                expectedToken: expectedToken,
                onAcceptedLocked: () =>
                {
                    if (scopeForStore.ConnectionGeneration == Volatile.Read(ref _activeGeneration))
                    {
                        _ensuredDirGenerations[norm] = scopeForStore.ConnectionGeneration;
                    }
                    Interlocked.Increment(ref _preCreatedDirCount);
                });
        }

        return _backingCache.TryVerifyVersionAndExecuteLocked(
            scopeForStore,
            norm,
            expectedToken,
            onAcceptedLocked: () =>
            {
                if (scopeForStore.ConnectionGeneration == Volatile.Read(ref _activeGeneration))
                {
                    _ensuredDirGenerations[norm] = scopeForStore.ConnectionGeneration;
                }
            });
    }

    public void MarkDirectoryEnsured(
        string remoteDir,
        bool createdByBatch = false,
        BoundedSmartMetadataCache.CacheVersionToken? expectedToken = null)
        => MarkDirectoryEnsuredWithOutcome(remoteDir, createdByBatch, expectedToken);

    public void RecordSkippedCreateDirCall() => Interlocked.Increment(ref _skippedCreateDirCalls);

    /// <summary>
    /// v2.4.10 (P2-02): ワーカー再接続時に接続世代を同期更新し、旧世代の確認済みディレクトリフラグと
    /// 共有キャッシュ上の旧世代エントリ・進行中プローブを原子的に無効化する（他サイトへは一切波及しない）。
    /// </summary>
    public void NotifyConnectionGenerationChanged(long newGeneration)
    {
        while (true)
        {
            long cur = Volatile.Read(ref _activeGeneration);
            if (newGeneration <= cur) return;
            if (Interlocked.CompareExchange(ref _activeGeneration, newGeneration, cur) == cur)
            {
                _backingCache.InvalidateScopeGeneration(
                    _baseScope.SiteKey,
                    newGeneration - 1,
                    onInvalidatedLocked: () => _ensuredDirGenerations.Clear());
                return;
            }
        }
    }

    public void InvalidateDirectory(string remoteDir)
    {
        string norm = FtpTransferEngine.NormalizeRemotePath(remoteDir);
        _backingCache.InvalidateDirectory(
            _scope,
            norm,
            onInvalidatedLocked: () => _ensuredDirGenerations.TryRemove(norm, out _));
    }

    public void InvalidateSubtree(string remoteDir)
    {
        string norm = FtpTransferEngine.NormalizeRemotePath(remoteDir);
        if (norm == "/")
        {
            InvalidateAll();
            return;
        }
        string prefix = norm + "/";
        _backingCache.InvalidateSubtree(
            _scope,
            norm,
            onInvalidatedLocked: () =>
            {
                foreach (string k in _ensuredDirGenerations.Keys)
                {
                    if (string.Equals(k, norm, StringComparison.Ordinal) || k.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        _ensuredDirGenerations.TryRemove(k, out _);
                    }
                }
            });
    }

    public void InvalidateAll()
    {
        _backingCache.InvalidateSite(
            _baseScope.SiteKey,
            onInvalidatedLocked: () => _ensuredDirGenerations.Clear());
    }

    public BoundedSmartMetadataCache.CacheVersionToken CaptureStoreToken(string remoteDir)
        => _backingCache.CaptureStoreToken(_scope, remoteDir);

    /// <summary>
    /// v2.4.10 (P2-01): 構造化された格納結果 (Stored / OversizedFresh / StaleGeneration) を返し、
    /// Stored / OversizedFresh の場合のみ同一ロック内で _ensuredDirGenerations を更新する。
    /// StaleGeneration 時は一覧も確認済みフラグも一切更新しない。
    /// </summary>
    public MetadataCacheStoreOutcome StoreExistingDirectoryListingWithOutcome(
        string remoteDir,
        IReadOnlyList<FtpListItem> items,
        bool hasDotVisibility,
        BoundedSmartMetadataCache.CacheVersionToken? expectedToken = null)
    {
        string norm = FtpTransferEngine.NormalizeRemotePath(remoteDir);
        var scopeForStore = expectedToken.HasValue
            ? _baseScope with { ConnectionGeneration = expectedToken.Value.ScopeGeneration }
            : _scope;
        return _backingCache.TryStoreDirectoryListingWithOutcome(
            scopeForStore,
            norm,
            items,
            hasDotVisibility,
            fromStructuredListing: hasDotVisibility,
            wasCreatedByBatch: false,
            directoryExists: true,
            expectedToken: expectedToken,
            onAcceptedLocked: () =>
            {
                if (scopeForStore.ConnectionGeneration == Volatile.Read(ref _activeGeneration))
                {
                    _ensuredDirGenerations[norm] = scopeForStore.ConnectionGeneration;
                }
                Interlocked.Increment(ref _preScannedDirCount);
            });
    }

    public bool StoreExistingDirectoryListing(
        string remoteDir,
        IReadOnlyList<FtpListItem> items,
        bool hasDotVisibility,
        BoundedSmartMetadataCache.CacheVersionToken? expectedToken = null)
        => StoreExistingDirectoryListingWithOutcome(remoteDir, items, hasDotVisibility, expectedToken) == MetadataCacheStoreOutcome.Stored;

    public bool StoreConfirmedAbsentDirectory(
        string remoteDir,
        BoundedSmartMetadataCache.CacheVersionToken? expectedToken = null)
    {
        string norm = FtpTransferEngine.NormalizeRemotePath(remoteDir);
        if (norm == "/") return false;
        var scopeForStore = expectedToken.HasValue
            ? _baseScope with { ConnectionGeneration = expectedToken.Value.ScopeGeneration }
            : _scope;
        var outcome = _backingCache.TryStoreDirectoryListingWithOutcome(
            scopeForStore,
            norm,
            Array.Empty<FtpListItem>(),
            hasDotVisibility: true,
            fromStructuredListing: true,
            wasCreatedByBatch: false,
            directoryExists: false,
            expectedToken: expectedToken,
            onAcceptedLocked: () => Interlocked.Increment(ref _preScannedDirCount));
        return outcome == MetadataCacheStoreOutcome.Stored;
    }

    public bool TryGetCachedDirectory(string remoteDir, out CachedParentDirSnapshot snapshot)
    {
        if (_backingCache.TryGetDirectory(_scope, remoteDir, out var raw) && raw != null)
        {
            var exact = new Dictionary<string, FtpListItem>(raw.ExactEntries.Count, StringComparer.Ordinal);
            foreach (var kv in raw.ExactEntries)
            {
                exact[kv.Key] = new FtpListItem
                {
                    Name = kv.Value.Name,
                    Type = kv.Value.Type,
                    Size = kv.Value.Size,
                    Modified = kv.Value.ModifiedUtc
                };
            }
            snapshot = new CachedParentDirSnapshot(
                raw.DirectoryPath,
                raw.DirectoryExists,
                raw.HasDotVisibility,
                raw.WasCreatedByBatch,
                exact,
                new HashSet<string>(raw.CaseInsensitiveNames, StringComparer.OrdinalIgnoreCase));
            return true;
        }
        snapshot = null!;
        return false;
    }

    public bool TryGetGuaranteedNotFoundFromCache(string remotePath, bool isManagedInternalTempFile)
    {
        if (_backingCache.TryLookupFile(_scope, remotePath, isManagedInternalTempFile, out _, out bool confirmedNotFound, out _) && confirmedNotFound)
        {
            Interlocked.Increment(ref _cacheNotFoundHits);
            return true;
        }
        return false;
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
        CancellationToken ct,
        Func<string, object?>? onBeforeDirectoryProbe = null,
        Action<string, object?, bool, bool, FtpListItem[], bool>? onDirectoryProbed = null)
    {
        foreach (string dir in orderedDirs)
        {
            ct.ThrowIfCancellationRequested();
            string norm = FtpTransferEngine.NormalizeRemotePath(dir);
            if (_backingCache.TryGetDirectory(_scope, norm, out _)) continue;

            if (norm != "/")
            {
                int slash = norm.LastIndexOf('/');
                string grandParent = slash > 0 ? norm[..slash] : "/";
                string dirLeaf = norm[(slash + 1)..];
                if (_backingCache.TryGetDirectory(_scope, grandParent, out var gpSnap) && gpSnap != null)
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
                if (_backingCache.TryGetDirectory(_scope, norm, out _)) continue;
                var ownPreTok = CaptureStoreToken(norm);
                object? extPreTok = onBeforeDirectoryProbe?.Invoke(norm);
                var (exists, confirmedAbsent, items, hasDotVisibility) = await probeDirectoryAsync(norm, ct);
                if (exists) StoreExistingDirectoryListing(norm, items, hasDotVisibility, expectedToken: ownPreTok);
                else if (confirmedAbsent) StoreConfirmedAbsentDirectory(norm, expectedToken: ownPreTok);
                onDirectoryProbed?.Invoke(norm, extPreTok, exists, confirmedAbsent, items, hasDotVisibility);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            finally { sem.Release(); }
        }
    }

    public async Task PreScanParentDirectoriesParallelByDepthCoreAsync(
        IReadOnlyList<string> orderedDirs,
        int maxParallelism,
        Func<int, string, CancellationToken, Task<(bool Exists, bool ConfirmedAbsent, FtpListItem[] Items, bool HasDotVisibility)>> probeDirectoryByWorkerAsync,
        CancellationToken ct,
        Func<string, object?>? onBeforeDirectoryProbe = null,
        Action<string, object?, bool, bool, FtpListItem[], bool>? onDirectoryProbed = null)
    {
        if (orderedDirs == null || orderedDirs.Count == 0) return;
        int workers = Math.Clamp(maxParallelism, 1, 8);
        if (workers == 1)
        {
            await PreScanParentDirectoriesCoreAsync(orderedDirs, (dir, tok) => probeDirectoryByWorkerAsync(0, dir, tok), ct, onBeforeDirectoryProbe, onDirectoryProbed);
            return;
        }

        var depthGroups = orderedDirs
            .Select(d => FtpTransferEngine.NormalizeRemotePath(d))
            .Distinct(StringComparer.Ordinal)
            .GroupBy(d => d == "/" ? 0 : d.Count(c => c == '/'))
            .OrderBy(g => g.Key);

        foreach (var group in depthGroups)
        {
            ct.ThrowIfCancellationRequested();
            var toProbe = new List<string>();
            foreach (string norm in group)
            {
                if (_backingCache.TryGetDirectory(_scope, norm, out _)) continue;
                if (norm != "/")
                {
                    int slash = norm.LastIndexOf('/');
                    string grandParent = slash > 0 ? norm[..slash] : "/";
                    string dirLeaf = norm[(slash + 1)..];
                    if (_backingCache.TryGetDirectory(_scope, grandParent, out var gpSnap) && gpSnap != null)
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
                toProbe.Add(norm);
            }

            if (toProbe.Count == 0) continue;
            int levelWorkers = Math.Min(workers, toProbe.Count);
            if (levelWorkers <= 1)
            {
                foreach (string norm in toProbe)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var ownPreTok = CaptureStoreToken(norm);
                        object? extPreTok = onBeforeDirectoryProbe?.Invoke(norm);
                        var (exists, confirmedAbsent, items, hasDotVisibility) = await probeDirectoryByWorkerAsync(0, norm, ct);
                        if (exists) StoreExistingDirectoryListing(norm, items, hasDotVisibility, expectedToken: ownPreTok);
                        else if (confirmedAbsent) StoreConfirmedAbsentDirectory(norm, expectedToken: ownPreTok);
                        onDirectoryProbed?.Invoke(norm, extPreTok, exists, confirmedAbsent, items, hasDotVisibility);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch { }
                }
                continue;
            }

            var queue = new ConcurrentQueue<string>(toProbe);
            var levelTasks = new Task[levelWorkers];
            for (int wi = 0; wi < levelWorkers; wi++)
            {
                int capturedWorkerId = wi;
                levelTasks[wi] = Task.Run(async () =>
                {
                    while (queue.TryDequeue(out string? norm))
                    {
                        ct.ThrowIfCancellationRequested();
                        var sem = _dirLocks.GetOrAdd(norm, _ => new SemaphoreSlim(1, 1));
                        await sem.WaitAsync(ct);
                        try
                        {
                            if (_backingCache.TryGetDirectory(_scope, norm, out _)) continue;
                            var ownPreTok = CaptureStoreToken(norm);
                            object? extPreTok = onBeforeDirectoryProbe?.Invoke(norm);
                            var (exists, confirmedAbsent, items, hasDotVisibility) = await probeDirectoryByWorkerAsync(capturedWorkerId, norm, ct);
                            if (exists) StoreExistingDirectoryListing(norm, items, hasDotVisibility, expectedToken: ownPreTok);
                            else if (confirmedAbsent) StoreConfirmedAbsentDirectory(norm, expectedToken: ownPreTok);
                            onDirectoryProbed?.Invoke(norm, extPreTok, exists, confirmedAbsent, items, hasDotVisibility);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch { }
                        finally { sem.Release(); }
                    }
                }, ct);
            }
            await Task.WhenAll(levelTasks);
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

            if (_backingCache.TryGetDirectory(_scope, norm, out var snap) && snap != null && !snap.DirectoryExists)
            {
                try
                {
                    var mkTok = CaptureStoreToken(norm);
                    bool newlyCreated = await createDirectoryAsync(norm, ct);
                    MarkDirectoryEnsured(norm, createdByBatch: newlyCreated, expectedToken: mkTok);
                    if (newlyCreated) created++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }
        }
        return created;
    }

    public async Task<int> PreCreateMissingDirectoriesParallelByDepthCoreAsync(
        IReadOnlyList<string> orderedNonRootDirs,
        int workerCount,
        Func<int, string, CancellationToken, Task<bool>> createDirectoryAsync,
        CancellationToken ct)
    {
        if (orderedNonRootDirs.Count == 0) return 0;
        int effWorkers = Math.Max(1, workerCount);
        if (effWorkers == 1 || orderedNonRootDirs.Count <= 2)
        {
            return await PreCreateMissingDirectoriesCoreAsync(
                orderedNonRootDirs,
                (dir, tok) => createDirectoryAsync(0, dir, tok),
                ct);
        }

        var byDepth = new SortedDictionary<int, List<string>>();
        foreach (string raw in orderedNonRootDirs)
        {
            string norm = FtpTransferEngine.NormalizeRemotePath(raw);
            if (norm == "/" || IsDirectoryEnsured(norm)) continue;
            if (!(_backingCache.TryGetDirectory(_scope, norm, out var snap) && snap != null && !snap.DirectoryExists)) continue;
            int depth = norm.Count(c => c == '/');
            if (!byDepth.TryGetValue(depth, out var list))
            {
                list = new List<string>();
                byDepth[depth] = list;
            }
            list.Add(norm);
        }

        int totalCreated = 0;
        foreach (var kv in byDepth)
        {
            ct.ThrowIfCancellationRequested();
            var levelDirs = kv.Value;
            if (levelDirs.Count == 0) continue;
            int levelWorkers = Math.Min(effWorkers, levelDirs.Count);
            if (levelWorkers == 1)
            {
                foreach (string dir in levelDirs)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var mkTok = CaptureStoreToken(dir);
                        bool newly = await createDirectoryAsync(0, dir, ct);
                        MarkDirectoryEnsured(dir, createdByBatch: newly, expectedToken: mkTok);
                        if (newly) Interlocked.Increment(ref totalCreated);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch { }
                }
                continue;
            }

            var queue = new ConcurrentQueue<string>(levelDirs);
            var tasks = Enumerable.Range(0, levelWorkers).Select(wi => Task.Run(async () =>
            {
                while (queue.TryDequeue(out var dir))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var mkTok = CaptureStoreToken(dir);
                        bool newly = await createDirectoryAsync(wi, dir, ct);
                        MarkDirectoryEnsured(dir, createdByBatch: newly, expectedToken: mkTok);
                        if (newly) Interlocked.Increment(ref totalCreated);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch { }
                }
            }, ct)).ToArray();
            await Task.WhenAll(tasks);
        }
        return Volatile.Read(ref totalCreated);
    }
}
