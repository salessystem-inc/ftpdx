using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace FTPDX;

/// <summary>
/// v2.3.0 / v2.3.2: Auto-Recovery 2.0 の動作モード。
/// ・Standard (既定): 安全不変条件を満たし、かつ内容・状態が明確に証明できる範囲のみを自動復旧する（サイズ一致だけのTEMP昇格や未証明OLD削除は禁止）。
/// ・Strict: Unknown 16分類・時間差再検証・Circuit Breaker・Token分離は有効にしつつ、サーバー変更（リネーム・削除）を伴う復旧操作では追加承認を必須とする。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AutoRecoveryMode
{
    Standard = 0,
    Strict = 1
}

/// <summary>
/// v2.3.1 / v2.3.2: ManualReviewRequired へ移行した元の停止理由コード。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ManualReviewReasonCode
{
    None = 0,
    UnspecifiedLegacy = 1,
    TransientUnknown = 2,
    DirectoryConflict = 3,
    ManualRestoreStaging = 4,
    StagedCurrentMainPresent = 5,
    UserCanceledIncomplete = 6,
    SizeOrContentMismatch = 7,
    LocalBackupVerificationFailed = 8,
    ThirdPartyConcurrentModification = 9,
    StrictModeApprovalRequired = 10,
    AmbiguousServerState = 11,
    PostPublishVerifyInterrupted = 12
}

/// <summary>
/// v2.3.0: 528ファイル中断・再アップロード事象で判明した Unknown 状態の原因を 16 分類で構造化する。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum UnknownCauseKind
{
    None = 0,
    ConnectionReset = 1,
    ReadWriteTimeout = 2,
    ControlChannelDesync = 3,
    ServerThrottle421 = 4,
    RateLimit429Or503 = 5,
    TransientServerError4xx = 6,
    TlsHandshakeOrRenegotiation = 7,
    SshTransportOrChannelDrop = 8,
    ExistenceProbeInconclusive = 9,
    SizeVerificationUnavailable = 10,
    CommitOutcomeUnconfirmed = 11,
    DirectoryListingTruncatedOrDelayed = 12,
    InternalTimeoutOrConnectionSwitch = 13,
    OwnerLivenessIndeterminate = 14,
    LocalBackupVerificationTransient = 15,
    OtherUnclassified = 16
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RecoveryCircuitBreakerState
{
    Closed = 0,
    Open = 1,
    HalfOpen = 2
}

/// <summary>
/// v2.3.1 / v2.3.2 (P2-07): Strict モード時にサーバー変更を伴う復旧操作の追加承認を求めるリクエスト情報。
/// </summary>
public sealed record StrictRecoveryMutationRequest(
    string EntryId,
    string RemotePath,
    string OperationKind,
    string TargetPath,
    string Summary);

public sealed record AutoRecovery2Options(
    AutoRecoveryMode Mode = AutoRecoveryMode.Standard,
    bool EnableCircuitBreaker = true,
    bool EnablePriorManualReviewReevaluation = true,
    int MaxReverifyAttempts = 3,
    int InitialReverifyDelayMs = 400,
    int MaxReverifyDelayMs = 3500,
    int CircuitBreakerFailureThreshold = 5,
    int CircuitBreakerCooldownMs = 3000,
    int CircuitBreakerMaxCooldownMs = 30000,
    int TotalRecoveryTimeoutMs = 60000,
    int PerOperationTimeoutMs = 15000,
    int MaxReconnectAttempts = 3,
    bool ForceIgnoreReverifySchedule = false,
    Func<StrictRecoveryMutationRequest, CancellationToken, Task<bool>>? ConfirmStrictServerMutationAsync = null);

/// <summary>
/// v2.3.0 / v2.3.2 (P2-04 / P2-06): ユーザーキャンセルと内部操作キャンセル（タイムアウト・接続切替・安全終了）を厳格分離するコンテキスト。
/// ・UserToken: 未着手ジョブ・通常待機を即時中断するためのトークン。
/// ・SafeRecoveryToken: 既存ファイル保護（OLD->MAIN復元・一時ファイル整合確認）等のクリティカル区間を、
///   ユーザーキャンセル直後でも総予算・個別上限の範囲内で安全完了させるための分離トークン。
/// </summary>
public sealed class TransferCancellationContext : IDisposable
{
    private readonly CancellationTokenSource _internalCts;
    private readonly CancellationTokenSource _linkedCts;
    private readonly CancellationTokenSource _safeRecoveryCts;
    private readonly CancellationTokenSource? _safeBudgetLinkedCts;
    private int _disposed;

    public CancellationToken UserToken { get; }
    public CancellationToken InternalToken => _internalCts.Token;
    public CancellationToken EffectiveToken => _linkedCts.Token;
    public CancellationToken SafeRecoveryToken => _safeBudgetLinkedCts?.Token ?? _safeRecoveryCts.Token;

    public TransferCancellationContext(
        CancellationToken userToken,
        TimeSpan? internalTimeout = null,
        TimeSpan? safeRecoveryTimeout = null,
        CancellationToken totalBudgetToken = default)
    {
        UserToken = userToken;
        _internalCts = internalTimeout.HasValue && internalTimeout.Value > TimeSpan.Zero
            ? new CancellationTokenSource(internalTimeout.Value)
            : new CancellationTokenSource();
        _linkedCts = totalBudgetToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(userToken, _internalCts.Token, totalBudgetToken)
            : CancellationTokenSource.CreateLinkedTokenSource(userToken, _internalCts.Token);

        TimeSpan safeSpan = safeRecoveryTimeout.HasValue && safeRecoveryTimeout.Value > TimeSpan.Zero
            ? safeRecoveryTimeout.Value
            : TimeSpan.FromSeconds(15);
        _safeRecoveryCts = new CancellationTokenSource(safeSpan);
        if (totalBudgetToken.CanBeCanceled)
        {
            _safeBudgetLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(_safeRecoveryCts.Token, totalBudgetToken);
        }
    }

    public bool IsUserCanceled => UserToken.IsCancellationRequested;
    public bool IsInternalCanceledOnly => !UserToken.IsCancellationRequested && _internalCts.IsCancellationRequested;

    public void CancelInternal()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _internalCts.Cancel(); } catch { }
    }

    public bool IsUserCancellationException(Exception? ex)
    {
        if (ex is OperationCanceledException)
        {
            return UserToken.IsCancellationRequested;
        }
        return false;
    }

    public bool IsInternalCancellationException(Exception? ex)
    {
        if (ex is OperationCanceledException or TimeoutException)
        {
            return !UserToken.IsCancellationRequested;
        }
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _safeBudgetLinkedCts?.Dispose(); } catch { }
        try { _linkedCts.Dispose(); } catch { }
        try { _internalCts.Dispose(); } catch { }
        try { _safeRecoveryCts.Dispose(); } catch { }
    }
}

/// <summary>
/// v2.3.0 / v2.3.2: Unknown 16分類・時間差再検証ポリシー判定ヘルパー。
/// </summary>
public static class AutoRecovery2Classifier
{
    public static UnknownCauseKind ClassifyUnknownCause(
        Exception? ex,
        bool isUserCanceled = false,
        bool isInternalCanceled = false,
        bool duringExistenceProbe = false,
        bool duringSizeCheck = false,
        bool duringCommitVerify = false,
        bool duringListing = false,
        bool duringLocalBackupCheck = false,
        bool ownerLivenessUnknown = false)
    {
        if (ownerLivenessUnknown) return UnknownCauseKind.OwnerLivenessIndeterminate;
        if (isInternalCanceled && !isUserCanceled) return UnknownCauseKind.InternalTimeoutOrConnectionSwitch;
        if (duringLocalBackupCheck && ex is IOException or UnauthorizedAccessException)
            return UnknownCauseKind.LocalBackupVerificationTransient;

        if (ex != null)
        {
            if (ex is OperationCanceledException && !isUserCanceled)
                return UnknownCauseKind.InternalTimeoutOrConnectionSwitch;

            string msg = CollectExceptionMessages(ex);
            string lower = msg.ToLowerInvariant();

            if (ContainsAny(lower, "421", "too many connections", "too many users", "service not available", "maximum number of connections"))
                return UnknownCauseKind.ServerThrottle421;

            if (ContainsAny(lower, "429", "503", "slowdown", "throttl", "rate limit", "too many requests", "service unavailable"))
                return UnknownCauseKind.RateLimit429Or503;

            if (HasExceptionType<AuthenticationException>(ex) ||
                ContainsAny(lower, "tls", "ssl", "renegotiat", "handshake", "decryption failed", "schannel", "remote certificate"))
                return UnknownCauseKind.TlsHandshakeOrRenegotiation;

            if (ContainsAny(lower, "ssh", "sftp", "channel was closed", "session is not connected", "server response does not contain ssh", "key exchange"))
                return UnknownCauseKind.SshTransportOrChannelDrop;

            if (HasExceptionType<TimeoutException>(ex) ||
                ContainsAny(lower, "timed out", "timeout", "タイムアウト"))
                return UnknownCauseKind.ReadWriteTimeout;

            if (ContainsAny(lower, "control connection", "out of sync", "desync", "unexpected reply", "stale response", "command channel", "pipeline"))
                return UnknownCauseKind.ControlChannelDesync;

            if (ContainsAny(lower, "450", "451", "452", "425", "426", "temporarily unavailable", "try again later", "local error in processing"))
                return UnknownCauseKind.TransientServerError4xx;

            if (HasExceptionType<SocketException>(ex) ||
                HasExceptionType<EndOfStreamException>(ex) ||
                ContainsAny(lower, "connection reset", "forcibly closed", "broken pipe", "eof", "disconnected", "not connected", "aborted", "切断", "接続が閉じ"))
                return UnknownCauseKind.ConnectionReset;
        }

        if (duringCommitVerify) return UnknownCauseKind.CommitOutcomeUnconfirmed;
        if (duringListing) return UnknownCauseKind.DirectoryListingTruncatedOrDelayed;
        if (duringSizeCheck) return UnknownCauseKind.SizeVerificationUnavailable;
        if (duringExistenceProbe) return UnknownCauseKind.ExistenceProbeInconclusive;

        return UnknownCauseKind.OtherUnclassified;
    }

    public static bool IsTransientReverifiable(UnknownCauseKind cause) => cause switch
    {
        UnknownCauseKind.None => false,
        UnknownCauseKind.ConnectionReset => true,
        UnknownCauseKind.ReadWriteTimeout => true,
        UnknownCauseKind.ControlChannelDesync => true,
        UnknownCauseKind.ServerThrottle421 => true,
        UnknownCauseKind.RateLimit429Or503 => true,
        UnknownCauseKind.TransientServerError4xx => true,
        UnknownCauseKind.TlsHandshakeOrRenegotiation => true,
        UnknownCauseKind.SshTransportOrChannelDrop => true,
        UnknownCauseKind.ExistenceProbeInconclusive => true,
        UnknownCauseKind.SizeVerificationUnavailable => true,
        UnknownCauseKind.CommitOutcomeUnconfirmed => true,
        UnknownCauseKind.DirectoryListingTruncatedOrDelayed => true,
        UnknownCauseKind.InternalTimeoutOrConnectionSwitch => true,
        UnknownCauseKind.LocalBackupVerificationTransient => true,
        UnknownCauseKind.OwnerLivenessIndeterminate => false,
        UnknownCauseKind.OtherUnclassified => true,
        _ => false
    };

    public static bool ShouldTripCircuitBreaker(UnknownCauseKind cause) => cause switch
    {
        UnknownCauseKind.ConnectionReset => true,
        UnknownCauseKind.ReadWriteTimeout => true,
        UnknownCauseKind.ControlChannelDesync => true,
        UnknownCauseKind.ServerThrottle421 => true,
        UnknownCauseKind.RateLimit429Or503 => true,
        UnknownCauseKind.TransientServerError4xx => true,
        UnknownCauseKind.TlsHandshakeOrRenegotiation => true,
        UnknownCauseKind.SshTransportOrChannelDrop => true,
        _ => false
    };

    /// <summary>
    /// v2.3.2 (P2-02 / P2-03): 認証エラー・証明書/ホスト鍵拒否・ユーザーキャンセル・ローカルファイル例外を除外し、
    /// 実際の通信障害／サーバー過負荷として Circuit Breaker へ計上すべきか判定する。
    /// </summary>
    public static bool IsCommunicationCircuitBreakerError(Exception? ex, out UnknownCauseKind cause)
    {
        cause = UnknownCauseKind.None;
        if (ex == null) return false;
        if (ex is OperationCanceledException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException or ArgumentException or NonRetryableTransferException)
            return false;
        if (FtpTransferEngine.IsDefinitiveFtpAuthenticationFailure(ex) ||
            TransferConcurrencyPolicy.IsSecurityRejectionConnectError(ex))
            return false;

        cause = ClassifyUnknownCause(ex);
        return ShouldTripCircuitBreaker(cause);
    }

    public static TimeSpan ComputeReverifyDelay(UnknownCauseKind cause, int attemptIndex, AutoRecovery2Options options)
    {
        int baseMs = Math.Max(0, options.InitialReverifyDelayMs);
        int maxMs = Math.Max(baseMs, options.MaxReverifyDelayMs);
        if (baseMs == 0) return TimeSpan.Zero;

        double multiplier = cause switch
        {
            UnknownCauseKind.ServerThrottle421 or UnknownCauseKind.RateLimit429Or503 => 2.0,
            UnknownCauseKind.DirectoryListingTruncatedOrDelayed or UnknownCauseKind.CommitOutcomeUnconfirmed => 1.5,
            _ => 1.0
        };
        double scaled = baseMs * Math.Pow(2.0, Math.Max(0, attemptIndex)) * multiplier;
        int clamped = (int)Math.Clamp(Math.Round(scaled), baseMs, maxMs);
        return TimeSpan.FromMilliseconds(clamped);
    }

    private static string CollectExceptionMessages(Exception ex)
    {
        var parts = new List<string>(4);
        Exception? cur = ex;
        int depth = 0;
        while (cur != null && depth < 6)
        {
            parts.Add(cur.GetType().Name);
            if (!string.IsNullOrWhiteSpace(cur.Message)) parts.Add(cur.Message);
            cur = cur.InnerException;
            depth++;
        }
        return string.Join(" | ", parts);
    }

    private static bool HasExceptionType<T>(Exception ex) where T : Exception
    {
        Exception? cur = ex;
        int depth = 0;
        while (cur != null && depth < 6)
        {
            if (cur is T) return true;
            cur = cur.InnerException;
            depth++;
        }
        return false;
    }

    private static bool ContainsAny(string haystackLower, params string[] needles)
    {
        foreach (string n in needles)
        {
            if (haystackLower.Contains(n, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}

/// <summary>
/// v2.3.2 / v2.3.3 (P2-01 / P2-02): 世代番号 (AcquiredEpoch) 付き Circuit Breaker 通信許可リース。
/// ・障害発生前（旧世代）に開始された並列通信の成功報告によって、新しい Open / Half-Open 状態が誤解除されることを防止する。
/// ・Half-Open 回復確認枠を取得した処理が成功・失敗・キャンセル・例外のいずれで終了しても、
///   Dispose 時に同一世代の未確定 Half-Open 枠のみを確実に解放して永久ブロック・枠リークを根絶する。
/// </summary>
public sealed class CircuitBreakerRequestLease : IDisposable
{
    private readonly RecoveryCircuitBreaker _owner;
    private int _completed;

    public bool IsHalfOpenProbe { get; }
    public long AcquiredEpoch { get; }

    internal CircuitBreakerRequestLease(RecoveryCircuitBreaker owner, bool isHalfOpenProbe, long acquiredEpoch)
    {
        _owner = owner;
        IsHalfOpenProbe = isHalfOpenProbe;
        AcquiredEpoch = acquiredEpoch;
    }

    public bool CompleteSuccess()
    {
        if (Interlocked.Exchange(ref _completed, 1) == 0)
        {
            return _owner.RecordSuccess(AcquiredEpoch);
        }
        return false;
    }

    public bool CompleteFailure(UnknownCauseKind cause)
    {
        if (Interlocked.Exchange(ref _completed, 1) == 0)
        {
            return _owner.RecordFailure(cause, AcquiredEpoch);
        }
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _completed, 1) == 0 && IsHalfOpenProbe)
        {
            _owner.ReleaseAbortedHalfOpenProbe(AcquiredEpoch);
        }
    }
}

/// <summary>
/// v2.3.0 / v2.3.3 (P2-01 / P2-02 / P2-05): 世代番号 (Epoch) 管理付き Circuit Breaker（Closed / Open / Half-Open）。
/// ・Open 遷移・Half-Open 遷移・Closed 復帰のたびに単調増加する Epoch を進め、
///   障害発生前に開始された並列リクエストの遅延成功が新しい Open / Half-Open 状態を早期解除することを構造的に防止する。
/// ・Half-Open 回復確認は現在 Epoch の有効なプローブリース成功時のみ Closed へ復帰する。
/// </summary>
public sealed class RecoveryCircuitBreaker
{
    private readonly object _sync = new();
    private readonly int _failureThreshold;
    private readonly TimeSpan _baseCooldown;
    private readonly TimeSpan _maxCooldown;
    private readonly Func<DateTime> _utcNowProvider;

    private RecoveryCircuitBreakerState _state = RecoveryCircuitBreakerState.Closed;
    private long _epoch;
    private int _consecutiveFailures;
    private int _tripCount;
    private int _consecutiveTrips;
    private int _halfOpenProbeInFlight;
    private DateTime _openUntilUtc = DateTime.MinValue;
    private UnknownCauseKind _lastTripCause = UnknownCauseKind.None;

    public RecoveryCircuitBreaker(
        int failureThreshold = 5,
        TimeSpan? baseCooldown = null,
        TimeSpan? maxCooldown = null,
        Func<DateTime>? utcNowProvider = null)
    {
        _failureThreshold = Math.Max(1, failureThreshold);
        _baseCooldown = baseCooldown ?? TimeSpan.FromSeconds(3);
        _maxCooldown = maxCooldown ?? TimeSpan.FromSeconds(30);
        if (_maxCooldown < _baseCooldown) _maxCooldown = _baseCooldown;
        _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    public RecoveryCircuitBreakerState State
    {
        get
        {
            lock (_sync)
            {
                RefreshStateUnlocked();
                return _state;
            }
        }
    }

    public long Epoch { get { lock (_sync) { RefreshStateUnlocked(); return _epoch; } } }
    public int TripCount { get { lock (_sync) return _tripCount; } }
    public int ConsecutiveFailures { get { lock (_sync) return _consecutiveFailures; } }
    public bool IsHalfOpenProbeInFlight { get { lock (_sync) { RefreshStateUnlocked(); return _halfOpenProbeInFlight != 0; } } }
    public UnknownCauseKind LastTripCause { get { lock (_sync) return _lastTripCause; } }

    public TimeSpan RemainingCooldown
    {
        get
        {
            lock (_sync)
            {
                RefreshStateUnlocked();
                if (_state != RecoveryCircuitBreakerState.Open) return TimeSpan.Zero;
                TimeSpan rem = _openUntilUtc - _utcNowProvider();
                return rem > TimeSpan.Zero ? rem : TimeSpan.Zero;
            }
        }
    }

    public bool TryAllowRequest(out TimeSpan waitHint)
        => TryAllowRequestCore(out waitHint, out _, out _);

    private bool TryAllowRequestCore(out TimeSpan waitHint, out bool acquiredHalfOpenProbe, out long acquiredEpoch)
    {
        lock (_sync)
        {
            RefreshStateUnlocked();
            acquiredEpoch = _epoch;
            if (_state == RecoveryCircuitBreakerState.Closed)
            {
                waitHint = TimeSpan.Zero;
                acquiredHalfOpenProbe = false;
                return true;
            }
            if (_state == RecoveryCircuitBreakerState.HalfOpen)
            {
                if (_halfOpenProbeInFlight == 0)
                {
                    _halfOpenProbeInFlight = 1;
                    waitHint = TimeSpan.Zero;
                    acquiredHalfOpenProbe = true;
                    return true;
                }
                waitHint = TimeSpan.FromMilliseconds(200);
                acquiredHalfOpenProbe = false;
                return false;
            }
            TimeSpan rem = _openUntilUtc - _utcNowProvider();
            waitHint = rem > TimeSpan.Zero ? rem : TimeSpan.FromMilliseconds(50);
            acquiredHalfOpenProbe = false;
            return false;
        }
    }

    public CircuitBreakerRequestLease? TryAcquireRequestLease(out TimeSpan waitHint)
    {
        if (TryAllowRequestCore(out waitHint, out bool isHalfOpen, out long epoch))
        {
            return new CircuitBreakerRequestLease(this, isHalfOpen, epoch);
        }
        return null;
    }

    /// <summary>
    /// v2.3.2 / v2.3.3 (P2-01 / P2-02): Open/HalfOpen 時に最大 maxWait の範囲で世代付き通信許可リースを待機取得する。
    /// 許可された場合はリースを返し、期限内に許可されなければ null を返す（呼び出し側は通信を開始してはならない）。
    /// </summary>
    public async Task<CircuitBreakerRequestLease?> WaitForRequestLeaseAsync(TimeSpan maxWait, CancellationToken ct)
    {
        TimeSpan budget = maxWait > TimeSpan.Zero ? maxWait : TimeSpan.Zero;
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var lease = TryAcquireRequestLease(out var waitHint);
            if (lease != null) return lease;
            TimeSpan remaining = budget - sw.Elapsed;
            if (remaining <= TimeSpan.Zero) return null;
            TimeSpan sleep = waitHint <= remaining ? waitHint : remaining;
            if (sleep > remaining) sleep = remaining;
            if (sleep < TimeSpan.FromMilliseconds(1)) sleep = TimeSpan.FromMilliseconds(1);
            await Task.Delay(sleep, ct).ConfigureAwait(false);
        }
    }

    public async Task<bool> WaitForRequestPermissionAsync(TimeSpan maxWait, CancellationToken ct)
    {
        TimeSpan budget = maxWait > TimeSpan.Zero ? maxWait : TimeSpan.Zero;
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (TryAllowRequest(out var waitHint)) return true;
            TimeSpan remaining = budget - sw.Elapsed;
            if (remaining <= TimeSpan.Zero) return false;
            TimeSpan sleep = waitHint <= remaining ? waitHint : remaining;
            if (sleep > remaining) sleep = remaining;
            if (sleep < TimeSpan.FromMilliseconds(1)) sleep = TimeSpan.FromMilliseconds(1);
            await Task.Delay(sleep, ct).ConfigureAwait(false);
        }
    }

    public void ReleaseAbortedHalfOpenProbe(long? expectedEpoch = null)
    {
        lock (_sync)
        {
            RefreshStateUnlocked();
            if (expectedEpoch.HasValue && expectedEpoch.Value != _epoch) return;
            if (_state == RecoveryCircuitBreakerState.HalfOpen && _halfOpenProbeInFlight != 0)
            {
                _halfOpenProbeInFlight = 0;
            }
        }
    }

    public bool RecordFailure(UnknownCauseKind cause, long? expectedEpoch = null)
    {
        lock (_sync)
        {
            RefreshStateUnlocked();
            if (!AutoRecovery2Classifier.ShouldTripCircuitBreaker(cause))
            {
                // 非サーキット対象エラーでも、現在世代の Half-Open 枠自体は解放してリークを防ぐ
                if (_state == RecoveryCircuitBreakerState.HalfOpen &&
                    (!expectedEpoch.HasValue || expectedEpoch.Value == _epoch) &&
                    _halfOpenProbeInFlight != 0)
                {
                    _halfOpenProbeInFlight = 0;
                }
                return false;
            }

            // v2.3.5: 障害発生前（旧世代 Epoch）に開始された通信の遅延失敗が、
            // 現在の Half-Open 回復確認や回復済み Closed 状態を誤汚染・誤再オープンすることを防止する。
            if (expectedEpoch.HasValue && expectedEpoch.Value != _epoch)
            {
                return false;
            }

            _consecutiveFailures++;
            _lastTripCause = cause;

            bool isCurrentHalfOpenFailure = _state == RecoveryCircuitBreakerState.HalfOpen;
            bool shouldOpen = isCurrentHalfOpenFailure ||
                              _consecutiveFailures >= _failureThreshold ||
                              (cause == UnknownCauseKind.ServerThrottle421 && _consecutiveFailures >= Math.Max(2, _failureThreshold / 2));

            if (!shouldOpen) return false;

            _tripCount++;
            _consecutiveTrips++;
            _epoch++;
            _halfOpenProbeInFlight = 0;
            _state = RecoveryCircuitBreakerState.Open;
            double mult = Math.Pow(2.0, Math.Min(4, _consecutiveTrips - 1));
            TimeSpan cd = TimeSpan.FromMilliseconds(Math.Min(_maxCooldown.TotalMilliseconds, _baseCooldown.TotalMilliseconds * mult));
            _openUntilUtc = _utcNowProvider() + cd;
            return true;
        }
    }

    /// <summary>
    /// v2.3.3 / v2.3.5: expectedEpoch 指定時、現在 Epoch と不一致（旧世代通信の遅延成功）は無視して false を返す。
    /// 正常復帰時は連続トリップ指数 (_consecutiveTrips) もリセットし、長時間稼働後に最大クールダウンへ固着しないようにする。
    /// </summary>
    public bool RecordSuccess(long? expectedEpoch = null)
    {
        lock (_sync)
        {
            RefreshStateUnlocked();
            if (expectedEpoch.HasValue && expectedEpoch.Value != _epoch)
            {
                return false;
            }
            bool stateChanged = _state != RecoveryCircuitBreakerState.Closed;
            _consecutiveFailures = 0;
            _consecutiveTrips = 0;
            _halfOpenProbeInFlight = 0;
            _state = RecoveryCircuitBreakerState.Closed;
            _openUntilUtc = DateTime.MinValue;
            if (stateChanged)
            {
                _epoch++;
            }
            return true;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _state = RecoveryCircuitBreakerState.Closed;
            _epoch++;
            _consecutiveFailures = 0;
            _consecutiveTrips = 0;
            _halfOpenProbeInFlight = 0;
            _openUntilUtc = DateTime.MinValue;
        }
    }

    private void RefreshStateUnlocked()
    {
        if (_state == RecoveryCircuitBreakerState.Open && _utcNowProvider() >= _openUntilUtc)
        {
            _state = RecoveryCircuitBreakerState.HalfOpen;
            _epoch++;
            _halfOpenProbeInFlight = 0;
        }
    }
}

/// <summary>
/// v2.3.0 / v2.3.2 (P2-01): 接続優先復旧ゲート。
/// 復旧処理がサーバー接続枠を必要とする間、通常の並列ワーカー新規投入を一時譲歩させて 421 枯渇を防ぐ。
/// WaitIfRecoveryPriorityActiveAsync は優先復旧完了で true、期限内に未完了なら false を返し、
/// 呼び出し側が無条件に通常転送へ進まないよう制御できる。
/// </summary>
public sealed class RecoveryConnectionPriorityGate
{
    private readonly object _sync = new();
    private int _activePriorityCount;
    private long _priorityAcquisitionCount;
    private long _normalYieldCount;
    private TaskCompletionSource<bool> _idleTcs = CreateCompletedTcs();

    private static TaskCompletionSource<bool> CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.TrySetResult(true);
        return tcs;
    }

    public bool IsRecoveryPriorityActive => Volatile.Read(ref _activePriorityCount) > 0;
    public long PriorityAcquisitionCount => Interlocked.Read(ref _priorityAcquisitionCount);
    public long NormalYieldCount => Interlocked.Read(ref _normalYieldCount);

    public IDisposable EnterRecoveryPriority()
    {
        lock (_sync)
        {
            if (_activePriorityCount == 0)
            {
                _idleTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            _activePriorityCount++;
            Interlocked.Increment(ref _priorityAcquisitionCount);
        }
        return new PriorityLease(this);
    }

    public async Task<bool> WaitIfRecoveryPriorityActiveAsync(CancellationToken ct, TimeSpan? maxWait = null)
    {
        Task waitTask;
        lock (_sync)
        {
            if (_activePriorityCount == 0) return true;
            waitTask = _idleTcs.Task;
        }
        Interlocked.Increment(ref _normalYieldCount);
        if (maxWait.HasValue && maxWait.Value > TimeSpan.Zero)
        {
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task delayTask = Task.Delay(maxWait.Value, delayCts.Token);
            Task finished = await Task.WhenAny(waitTask, delayTask).ConfigureAwait(false);
            if (finished == waitTask)
            {
                delayCts.Cancel();
                ct.ThrowIfCancellationRequested();
                return !IsRecoveryPriorityActive;
            }
            ct.ThrowIfCancellationRequested();
            return !IsRecoveryPriorityActive;
        }
        else
        {
            await waitTask.WaitAsync(ct).ConfigureAwait(false);
            return !IsRecoveryPriorityActive;
        }
    }

    private void ReleaseRecoveryPriority()
    {
        lock (_sync)
        {
            if (_activePriorityCount <= 0) return;
            _activePriorityCount--;
            if (_activePriorityCount == 0)
            {
                _idleTcs.TrySetResult(true);
            }
        }
    }

    private sealed class PriorityLease : IDisposable
    {
        private readonly RecoveryConnectionPriorityGate _owner;
        private int _released;
        public PriorityLease(RecoveryConnectionPriorityGate owner) => _owner = owner;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _owner.ReleaseRecoveryPriority();
            }
        }
    }
}

/// <summary>
/// v2.3.0 / v2.3.2: Auto-Recovery 2.0 の実行結果・診断メトリクス（GUI・パフォーマンスレポート・AI診断ログ出力用）。
/// </summary>
public sealed record AutoRecovery2Diagnostics(
    AutoRecoveryMode Mode,
    int EvaluatedEntries,
    int AutoResolvedEntries,
    int StillPendingEntries,
    int ManualReviewEntries,
    int ManualReviewAvoidedCount,
    int PriorManualReviewReevaluatedCount,
    int PriorManualReviewResolvedCount,
    int SameProcessRecoveredCount,
    int TimedReverifyAttempts,
    int TimedReverifySuccesses,
    int CircuitBreakerTrips,
    long PriorityRecoveryYields,
    IReadOnlyDictionary<UnknownCauseKind, int> UnknownCauseCounts)
{
    public bool HasAnyActivity =>
        EvaluatedEntries > 0 ||
        AutoResolvedEntries > 0 ||
        TimedReverifyAttempts > 0 ||
        CircuitBreakerTrips > 0 ||
        ManualReviewAvoidedCount > 0 ||
        PriorManualReviewReevaluatedCount > 0 ||
        UnknownCauseCounts.Count > 0;
}

/// <summary>
/// v2.3.0: スレッドセーフな Auto-Recovery 2.0 メトリクス集計器。
/// </summary>
public sealed class AutoRecovery2MetricsCollector
{
    private readonly ConcurrentDictionary<UnknownCauseKind, int> _unknownCounts = new();
    private int _evaluatedEntries;
    private int _autoResolvedEntries;
    private int _stillPendingEntries;
    private int _manualReviewEntries;
    private int _manualReviewAvoidedCount;
    private int _priorManualReviewReevaluatedCount;
    private int _priorManualReviewResolvedCount;
    private int _sameProcessRecoveredCount;
    private int _timedReverifyAttempts;
    private int _timedReverifySuccesses;
    private int _circuitBreakerTrips;
    private long _priorityRecoveryYields;

    public AutoRecoveryMode Mode { get; set; } = AutoRecoveryMode.Standard;

    public void RecordEvaluated() => Interlocked.Increment(ref _evaluatedEntries);
    public void RecordAutoResolved(bool sameProcess = false, bool fromPriorManualReview = false)
    {
        Interlocked.Increment(ref _autoResolvedEntries);
        if (sameProcess) Interlocked.Increment(ref _sameProcessRecoveredCount);
        if (fromPriorManualReview) Interlocked.Increment(ref _priorManualReviewResolvedCount);
    }
    public void RecordStillPending() => Interlocked.Increment(ref _stillPendingEntries);
    public void RecordManualReview() => Interlocked.Increment(ref _manualReviewEntries);
    public void RecordManualReviewAvoided() => Interlocked.Increment(ref _manualReviewAvoidedCount);
    public void RecordPriorManualReviewReevaluated() => Interlocked.Increment(ref _priorManualReviewReevaluatedCount);
    public void RecordTimedReverifyAttempt() => Interlocked.Increment(ref _timedReverifyAttempts);
    public void RecordTimedReverifySuccess() => Interlocked.Increment(ref _timedReverifySuccesses);
    public void RecordCircuitBreakerTrip() => Interlocked.Increment(ref _circuitBreakerTrips);
    public void AddPriorityRecoveryYields(long delta) => Interlocked.Add(ref _priorityRecoveryYields, delta);

    public void RecordUnknownCause(UnknownCauseKind cause)
    {
        if (cause == UnknownCauseKind.None) return;
        _unknownCounts.AddOrUpdate(cause, 1, (_, prev) => prev + 1);
    }

    public AutoRecovery2Diagnostics Snapshot() => new(
        Mode: Mode,
        EvaluatedEntries: Volatile.Read(ref _evaluatedEntries),
        AutoResolvedEntries: Volatile.Read(ref _autoResolvedEntries),
        StillPendingEntries: Volatile.Read(ref _stillPendingEntries),
        ManualReviewEntries: Volatile.Read(ref _manualReviewEntries),
        ManualReviewAvoidedCount: Volatile.Read(ref _manualReviewAvoidedCount),
        PriorManualReviewReevaluatedCount: Volatile.Read(ref _priorManualReviewReevaluatedCount),
        PriorManualReviewResolvedCount: Volatile.Read(ref _priorManualReviewResolvedCount),
        SameProcessRecoveredCount: Volatile.Read(ref _sameProcessRecoveredCount),
        TimedReverifyAttempts: Volatile.Read(ref _timedReverifyAttempts),
        TimedReverifySuccesses: Volatile.Read(ref _timedReverifySuccesses),
        CircuitBreakerTrips: Volatile.Read(ref _circuitBreakerTrips),
        PriorityRecoveryYields: Interlocked.Read(ref _priorityRecoveryYields),
        UnknownCauseCounts: new Dictionary<UnknownCauseKind, int>(_unknownCounts));
}

public sealed record OnDemandAutoRecoverySummary(
    int CandidatesFound,
    int AutoResolvedCount,
    int PriorManualReviewResolvedCount,
    int StillPendingCount,
    int ManualReviewCount,
    AutoRecovery2Diagnostics Diagnostics);
