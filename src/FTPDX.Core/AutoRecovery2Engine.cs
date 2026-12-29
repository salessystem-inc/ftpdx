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
/// v2.3.6 (Auto-Recovery 2.1): 再アップロード前オンデマンド復旧の結果 3 状態。
/// ・Cleared: 復旧完了（そのまま通常アップロードへ移行可能）
/// ・TransientDeferred: 一時通信障害・Circuit Breaker により今回のみ未確定（再試行／再キュー可能）
/// ・StillBlocked: 真の手動確認待ちまたは他プロセス所有中（安全停止を維持）
/// </summary>
public enum ReuploadPreRecoveryOutcome
{
    Cleared = 0,
    TransientDeferred = 1,
    StillBlocked = 2,
    /// <summary>v2.7.5 (P2-01): 今回セッションで公開済みの新版が整合確認され、再アップロード (STOR) 不要で完全成功確定。</summary>
    PublishedAndVerified = 3,
    /// <summary>v2.7.5 (P2-01): 今回セッションで送信済みの完全な TEMP を再利用して公開切替から再開可能。</summary>
    TempReadyForCommit = 4,
    /// <summary>v2.7.5 (P2-01): 旧版へのロールバックが完了し、再アップロードが必要。</summary>
    RolledBackNeedsUpload = 5,
    /// <summary>v2.7.5 (P2-01): 本ファイル公開済みで補助ファイル清掃のみ残存。</summary>
    CleanupOnly = 6,
    /// <summary>v2.7.5 (P2-01): 実競合・不整合のため手動確認が必要。</summary>
    ManualReviewRequired = 7
}

/// <summary>
/// v2.3.7 / v2.7.5 (P2-01): 再アップロード前オンデマンド復旧の結果＋再開工程メタデータ。
/// </summary>
public sealed record ReuploadPreRecoveryResult(
    ReuploadPreRecoveryOutcome Outcome,
    DateTime? NextReverifyAfterUtc = null,
    string? Detail = null,
    long VerifiedPublishedBytes = -1L,
    string? ReadyTempRemotePath = null,
    string? ResumedJournalEntryId = null,
    bool PublishedToMain = false);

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

    /// <summary>
    /// v2.3.6: 停止理由コードをユーザー・AI診断ログ向けにわかりやすい説明文へ変換する。
    /// </summary>
    public static string DescribeManualReviewReason(ManualReviewReasonCode code, bool japanese = true) => (code, japanese) switch
    {
        (ManualReviewReasonCode.None, true) => "理由未記録（再検証対象）",
        (ManualReviewReasonCode.None, false) => "Unspecified (eligible for re-verification)",
        (ManualReviewReasonCode.UnspecifiedLegacy, true) => "旧バージョン(v2.2系以前)由来の保留（現在状態を再検証可能）",
        (ManualReviewReasonCode.UnspecifiedLegacy, false) => "Legacy pre-v2.3 pending entry (eligible for live re-verification)",
        (ManualReviewReasonCode.TransientUnknown, true) => "一時的な通信状態不明（回復後に自動解決可能）",
        (ManualReviewReasonCode.TransientUnknown, false) => "Transient unknown state (auto-recoverable once network stabilizes)",
        (ManualReviewReasonCode.DirectoryConflict, true) => "同名ディレクトリ衝突（自動上書き不可・要確認）",
        (ManualReviewReasonCode.DirectoryConflict, false) => "Directory name conflict (cannot overwrite automatically)",
        (ManualReviewReasonCode.ManualRestoreStaging, true) => "手動復元の中断状態（.ftpdxcur 退避あり・要確認）",
        (ManualReviewReasonCode.ManualRestoreStaging, false) => "Interrupted manual restore (.ftpdxcur present)",
        (ManualReviewReasonCode.StagedCurrentMainPresent, true) => "手動退避ファイル(.ftpdxcur)が存在（要確認）",
        (ManualReviewReasonCode.StagedCurrentMainPresent, false) => "Manual staged backup (.ftpdxcur) present",
        (ManualReviewReasonCode.UserCanceledIncomplete, true) => "ユーザー操作による中断（未公開一時ファイル清掃で解決可能）",
        (ManualReviewReasonCode.UserCanceledIncomplete, false) => "Canceled by user (unpublished temp can be safely cleaned)",
        (ManualReviewReasonCode.SizeOrContentMismatch, true) => "サイズまたは内容(SHA-256)不一致（データ保護のため停止）",
        (ManualReviewReasonCode.SizeOrContentMismatch, false) => "Size or SHA-256 content mismatch (protected)",
        (ManualReviewReasonCode.LocalBackupVerificationFailed, true) => "PC側バックアップ不整合（退避ファイルから再取得を試行可能）",
        (ManualReviewReasonCode.LocalBackupVerificationFailed, false) => "Local backup integrity check failed (re-acquisition may be possible)",
        (ManualReviewReasonCode.ThirdPartyConcurrentModification, true) => "他担当者・外部による同時更新の疑い（無確認上書き防止）",
        (ManualReviewReasonCode.ThirdPartyConcurrentModification, false) => "Possible concurrent third-party modification (protected)",
        (ManualReviewReasonCode.StrictModeApprovalRequired, true) => "Strictモードの追加承認待ち（承認後に解決可能）",
        (ManualReviewReasonCode.StrictModeApprovalRequired, false) => "Awaiting Strict mode approval",
        (ManualReviewReasonCode.AmbiguousServerState, true) => "サーバー上の複数候補が未確定（現在状態を再検証可能）",
        (ManualReviewReasonCode.AmbiguousServerState, false) => "Ambiguous server file state (re-verify live status)",
        (ManualReviewReasonCode.PostPublishVerifyInterrupted, true) => "公開切替後のサイズ確認中断（サイズ再確認で自動解決可能）",
        (ManualReviewReasonCode.PostPublishVerifyInterrupted, false) => "Post-publish verification interrupted (auto-resolvable)",
        _ => code.ToString()
    };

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
/// <summary>
/// v2.3.8 (P2-03): RecoveryCircuitBreaker の State / Epoch / TripCount 原子スナップショット。
/// </summary>
public readonly record struct CircuitBreakerSnapshot(
    RecoveryCircuitBreakerState State,
    long Epoch,
    int TripCount);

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

    /// <summary>
    /// v2.3.8 (P2-03): State と Epoch を同一ロック内で原子的に取得するためのスナップショット。
    /// </summary>
    public CircuitBreakerSnapshot CaptureSnapshot()
    {
        lock (_sync)
        {
            RefreshStateUnlocked();
            return new CircuitBreakerSnapshot(_state, _epoch, _tripCount);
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
    IReadOnlyDictionary<UnknownCauseKind, int> UnknownCauseCounts,
    IReadOnlyDictionary<ManualReviewReasonCode, int>? ManualReviewReasonCounts = null,
    int DeferredReverifyQueuedCount = 0)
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
    private readonly ConcurrentDictionary<ManualReviewReasonCode, int> _manualReasonCounts = new();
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
    private int _deferredReverifyQueuedCount;
    private int _confirmedSwappedResolvedCount;
    private long _lastConfirmedSwappedBytes = -1L;

    public AutoRecoveryMode Mode { get; set; } = AutoRecoveryMode.Standard;

    public void RecordEvaluated() => Interlocked.Increment(ref _evaluatedEntries);
    public void RecordAutoResolved(bool sameProcess = false, bool fromPriorManualReview = false)
    {
        Interlocked.Increment(ref _autoResolvedEntries);
        if (sameProcess) Interlocked.Increment(ref _sameProcessRecoveredCount);
        if (fromPriorManualReview) Interlocked.Increment(ref _priorManualReviewResolvedCount);
    }
    public void RecordStillPending() => Interlocked.Increment(ref _stillPendingEntries);
    public void RecordManualReview(ManualReviewReasonCode reason = ManualReviewReasonCode.None)
    {
        Interlocked.Increment(ref _manualReviewEntries);
        if (reason != ManualReviewReasonCode.None)
        {
            _manualReasonCounts.AddOrUpdate(reason, 1, (_, prev) => prev + 1);
        }
    }
    public void RecordManualReviewAvoided() => Interlocked.Increment(ref _manualReviewAvoidedCount);
    public void RecordPriorManualReviewReevaluated() => Interlocked.Increment(ref _priorManualReviewReevaluatedCount);
    public void RecordTimedReverifyAttempt() => Interlocked.Increment(ref _timedReverifyAttempts);
    public void RecordTimedReverifySuccess() => Interlocked.Increment(ref _timedReverifySuccesses);
    public void RecordCircuitBreakerTrip() => Interlocked.Increment(ref _circuitBreakerTrips);
    public void AddPriorityRecoveryYields(long delta) => Interlocked.Add(ref _priorityRecoveryYields, delta);
    public void RecordDeferredReverifyQueued() => Interlocked.Increment(ref _deferredReverifyQueuedCount);
    public void RecordConfirmedSwappedResolved(long verifiedBytes)
    {
        Interlocked.Increment(ref _confirmedSwappedResolvedCount);
        if (verifiedBytes >= 0) Interlocked.Exchange(ref _lastConfirmedSwappedBytes, verifiedBytes);
    }
    public int ConfirmedSwappedResolvedCount => Volatile.Read(ref _confirmedSwappedResolvedCount);
    public long LastConfirmedSwappedBytes => Interlocked.Read(ref _lastConfirmedSwappedBytes);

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
        UnknownCauseCounts: new Dictionary<UnknownCauseKind, int>(_unknownCounts),
        ManualReviewReasonCounts: new Dictionary<ManualReviewReasonCode, int>(_manualReasonCounts),
        DeferredReverifyQueuedCount: Volatile.Read(ref _deferredReverifyQueuedCount));
}

public sealed record OnDemandAutoRecoverySummary(
    int CandidatesFound,
    int AutoResolvedCount,
    int PriorManualReviewResolvedCount,
    int StillPendingCount,
    int ManualReviewCount,
    AutoRecovery2Diagnostics Diagnostics,
    AutoRecovery3BatchBreakdown? Breakdown = null,
    bool FatalAuthFailed = false,
    bool FatalSecurityRejected = false);

/// <summary>
/// v2.3.8 (P2-01): 全候補保全型の再アップロード実行結果種別。
/// 内容一致を捏造せず、全候補ファイルを PC 側の専用復旧保全領域へ SHA-256 検証付きで永続保全できた場合のみ
/// PreservedAndCleared を返す。
/// </summary>
/// <summary>
/// v2.3.9 (P1-03): 過去 ManualReviewRequired 再評価時の構造化内容照合結果。
/// 復旧工程（Swapped / OldCleanupPending は新ファイル一致必須、OldStagedConfirmed / RollbackPending は元ファイル一致必須）
/// ごとに厳密に必要な証明を要求する。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RecoveryContentMatch
{
    Unverifiable = 0,
    MatchesOriginal = 1,
    MatchesExpectedNew = 2,
    MatchesBoth = 3,
    Mismatch = 4,
    TransientError = 5
}

/// <summary>
/// v2.3.9 (P1-04): 全候補保全型の再アップロードの再開可能な永続状態遷移。
/// PreservationPending -> PreservationVerified -> CleanupPending -> ReuploadPending -> Completed
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PreservationTransactionPhase
{
    None = 0,
    PreservationPending = 1,
    PreservationVerified = 2,
    CleanupPending = 3,
    ReuploadPending = 4,
    Completed = 5,
    ReuploadLinked = 6
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FullCandidatePreservationOutcome
{
    NotEligible = 0,
    PreservedAndCleared = 1,
    TransientDeferred = 2,
    FailedProtected = 3
}

public sealed record PreservedCandidateRecord(
    string Kind,
    string RemotePath,
    long Size,
    string Sha256,
    string RelativeLocalPath);

public sealed record RecoveryPreservationManifest(
    int SchemaVersion,
    string PreservedAtUtc,
    string ResourceKey,
    string RemotePath,
    string Reason,
    string PreservationDirectory,
    UploadJournalEntry OriginalJournalEntry,
    List<PreservedCandidateRecord> PreservedCandidates,
    string ManifestContentSha256,
    PreservationManifestOriginalSnapshotV3? OriginalSnapshotV3 = null)
{
    public const int CurrentManifestSchemaVersion = 3;
}

public sealed record FullCandidatePreservationResult(
    FullCandidatePreservationOutcome Outcome,
    string PreservationDirectory = "",
    string ManifestPath = "",
    int PreservedFileCount = 0,
    string Detail = "",
    DateTime? NextReverifyAfterUtc = null,
    string PreservedEntryId = "",
    string ManifestSha256 = "");

/// <summary>
/// v2.3.11 (P2-02 / P2-03): 全候補保全トランザクションの最終終了種別。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PreservationFinalOutcome
{
    Completed = 0,
    RolledBack = 1,
    Aborted = 2,
    ManualResolved = 3
}

/// <summary>
/// v2.3.11 (P1-02): 非原子的削除プロトコル (標準 FTP/SFTP 等) における保全済み補助候補の扱いポリシー。
/// ・VerifiedCleanupForManagedAux: PC保全整合→サーバーサイズ＆SHA-256検証→直前サイズ再確認の後に管理一時ファイルのみ清掃
///   （公開 Web フォルダに .php.ftpdxold 等の平文ソースが残る情報公開リスクを抑止。標準 FTP での原子的条件付き削除は保証されない前提）。
/// ・RetainOnServerWhenNonAtomic: 原子的条件付き削除を保証できないプロトコルでは補助候補を削除せずサーバー上へ残し、
///   保全履歴へ記録したうえで再アップロードを進行させる（機密拡張子残存時は警告ログを出力）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PreservedAuxCleanupPolicy
{
    /// <summary>
    /// v2.3.12 (P1-02) 本番既定: プロトコル能力に応じて自動選択する。
    /// 標準 FTP / FTPS / SFTP のように原子的条件付き削除を保証できないプロトコルでは
    /// 自動的に RetainOnServerWhenNonAtomic（サーバー側補助候補を無理に削除せず保全履歴へ永続記録）を選択する。
    /// </summary>
    AutoByProtocol = 0,
    VerifiedCleanupForManagedAux = 1,
    RetainOnServerWhenNonAtomic = 2
}

/// <summary>
/// v2.3.12 (P2-01): 保全マニフェスト SchemaVersion=3 専用の固定不変 DTO。
/// 将来 UploadJournalEntry に新プロパティが追加されても、既存マニフェストの正規化 SHA-256 が
/// 変化しないようジャーナル本体スキーマから完全に分離して固定化する。
/// </summary>
public sealed record PreservationManifestOriginalSnapshotV3(
    string Id,
    string ResourceKey,
    string SiteKey,
    string Host,
    int Port,
    string User,
    string RemotePath,
    string OldRemotePath,
    string TempRemotePath,
    long OriginalSize,
    long ExpectedNewSize,
    UploadJournalState State,
    UploadJournalState? PriorStateBeforeManualReview,
    ManualReviewReasonCode ManualReviewReasonCode,
    LocalBackupRequirement LocalBackupRequirement,
    string Note,
    string UpdatedAtUtc);

/// <summary>
/// v2.3.10 / v2.3.11 (P1-03 / P2-02 / P2-03): 保全済み再アップロードの終了記録（preservation_completion.json へ物理永続化）。
/// </summary>
public sealed record PreservationCompletionRecord(
    int SchemaVersion,
    string CompletedAtUtc,
    string PriorPreservedEntryId,
    string LinkedUploadJournalId,
    string RemotePath,
    string ManifestPath,
    string ManifestContentSha256,
    PreservationTransactionPhase FinalPhase,
    PreservationFinalOutcome Outcome = PreservationFinalOutcome.Completed,
    string Detail = "",
    List<string>? RetainedServerAuxiliaryPaths = null,
    string? ResourceKey = null,
    string? SiteKey = null);

/// <summary>
/// v2.3.26 / v2.3.27 (P2-01 / P2-02): PC 側保全データの検証状態。
/// 今回の完全 SHA-256 検証結果、過去のキャッシュ結果、再検証要、アクセス拒否・一時 I/O 障害を明確に区別する。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PreservationVerificationStatus
{
    MetadataVerified = 0,
    FullSha256Verified = 1,
    MissingPreservedFiles = 2,
    SizeMismatchSuspected = 3,
    ContentHashMismatch = 4,
    ManifestMissing = 5,
    ManifestCorrupt = 6,
    CachedPastFullSha256Verified = 7,
    CachedPastContentHashMismatch = 8,
    ReverificationRequired = 9,
    AccessDenied = 10,
    TransientIoError = 11,
    FileChangedDuringVerification = 12
}

public sealed record PreservationVerificationResult(
    PreservationVerificationStatus Status,
    string Detail,
    DateTime VerifiedAtUtc,
    bool FullSha256Checked,
    string FilesFingerprint = "",
    string VerifyRunToken = "");

public sealed record PreservationVerificationSummary(
    int VerifiedCount,
    int PastCachedCount,
    int UnverifiedCount,
    int IssueCount);

/// <summary>
/// v2.3.29 (P2-02): 保全履歴取得時の接続先照合・マニフェスト検証結果の構造化分類。
/// 本当の接続先不一致と一時 I/O 障害・アクセス拒否・マニフェスト不整合を明確に分離する。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CompletionScopeEvaluationKind
{
    MatchedVerified = 0,
    MatchedUnverifiedManifestMissing = 1,
    ExcludedDifferentConnection = 2,
    UnverifiableAccessDenied = 3,
    UnverifiableTransientIoError = 4,
    UnverifiableManifestCorruptOrConflict = 5,
    UnverifiableMissingScope = 6
}

public sealed record UnverifiablePreservationHistoryItem(
    string CompletionFilePath,
    string RemotePath,
    string ManifestPath,
    CompletionScopeEvaluationKind Kind,
    PreservationVerificationStatus VerificationStatus,
    string Reason,
    bool IsScopeConfirmedForConnection = false);

public sealed record RetainedPreservationLoadResult(
    List<PreservationCompletionRecord> Records,
    List<UnverifiablePreservationHistoryItem> UnverifiableItems)
{
    public int UnverifiableCount => UnverifiableItems.Count;
    public int ScopedUnverifiableCount => UnverifiableItems.Count(x => x.IsScopeConfirmedForConnection);
    public int UnscopedUnverifiableCount => UnverifiableItems.Count(x => !x.IsScopeConfirmedForConnection);
    public List<UnverifiablePreservationHistoryItem> ScopedUnverifiableItems => UnverifiableItems.Where(x => x.IsScopeConfirmedForConnection).ToList();
    public List<UnverifiablePreservationHistoryItem> UnscopedUnverifiableItems => UnverifiableItems.Where(x => !x.IsScopeConfirmedForConnection).ToList();
    public int AccessDeniedCount => UnverifiableItems.Count(x => x.Kind == CompletionScopeEvaluationKind.UnverifiableAccessDenied);
    public int TransientIoErrorCount => UnverifiableItems.Count(x => x.Kind == CompletionScopeEvaluationKind.UnverifiableTransientIoError);
    public int ManifestCorruptOrConflictCount => UnverifiableItems.Count(x => x.Kind == CompletionScopeEvaluationKind.UnverifiableManifestCorruptOrConflict);
    public int MissingScopeCount => UnverifiableItems.Count(x => x.Kind == CompletionScopeEvaluationKind.UnverifiableMissingScope);
}
