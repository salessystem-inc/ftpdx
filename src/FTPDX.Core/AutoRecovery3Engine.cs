using System;
using System.Text.Json;
using System.Text;
using System.IO;
using System.Security.Cryptography;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace FTPDX;

/// <summary>
/// v2.7.33 (§10): ブックマーク単位で設定可能なアップロード転送方式。
/// ・StandardSafe (既定): 安全な二段階切替＋Auto-Recovery 3.0 による高速自動復帰。
/// ・StrictSafe: 厳格な変更管理・承認・詳細検証を優先。
/// ・DirectOverwriteFast (任意・既定 OFF): TEMP/OLD 二段階退避を省略して直接上書き転送する速度優先モード。
///   （StrictConfirm・ReadOnly・未解決復旧ジャーナル存在時・必須バックアップ未成立時は強制禁止）
/// </summary>
public enum UploadTransferMode
{
    StandardSafe = 0,
    StrictSafe = 1,
    DirectOverwriteFast = 2
}

/// <summary>
/// v2.7.33 (§6): 接続時および再アップロード時の復旧候補優先度。
/// </summary>
public enum AutoRecoveryPriorityTier
{
    /// <summary>MAIN 不在が疑われる緊急候補 (OldStaged* / RollbackPending / CommitStateUnknown / DirectSwapPending)</summary>
    UrgentMainAbsent = 0,
    /// <summary>一時障害や通常の中断候補 (TempUploadPending / TempUploaded / Swapped / ManualReviewRequired[TransientUnknown])</summary>
    NormalTransient = 1,
    /// <summary>公開済みで旧/一時ファイル清掃のみ残存する低優先候補 (OldCleanupPending / TempPendingCleanup / PathOperationLock)</summary>
    LowCleanupOnly = 2
}

public sealed record AutoRecovery3DirectOverwriteDecision(
    bool Allowed,
    string BlockReason = "");

public sealed record AutoRecovery3BackgroundProgress(
    int ProcessedCount,
    int TotalCount,
    int AutoResolvedCount,
    int RemainingCount,
    string CurrentRemotePath,
    bool IsCompleted,
    int AutoReverifiableCount = 0,
    int ManualReviewCount = 0,
    int InProgressOtherProcessCount = 0,
    int PreservationProtectedCount = 0,
    int UnprocessedCount = 0,
    int EvaluatedCount = 0)
{
    /// <summary>未解決総件数 (自動再検証可能 + 手動確認待ち + 他プロセス処理中 + 保全保護中)</summary>
    public int TotalUnresolvedCount => RemainingCount;
}

/// <summary>
/// v2.7.33 (§11): 実機障害の原因切り分け（サーバー・通信経路・接続管理・内部タイムアウト・復旧競合）に必要な構造化診断スナップショット。
/// </summary>
public sealed record AutoRecovery3DiagnosticsSnapshot(
    string AppVersion,
    string Protocol,
    IReadOnlyDictionary<string, int> ObservedFtpReplyCodes,
    IReadOnlyDictionary<string, int> ExceptionTypes,
    IReadOnlyDictionary<string, int> FailureStages,
    int PeakActiveTransferWorkers,
    int RecoveryExtraConnections,
    int TotalVerificationProbeCommands,
    double TotalVerificationSeconds,
    double TotalRecoveryWaitSeconds,
    int ResumedTransfersAfterRecovery,
    int ActualConflictStops,
    int TransientStops,
    int PriorHoldStops,
    int RemainingPendingCandidates,
    int DirectOverwriteFiles,
    int BackgroundRecoveredCount,
    int DirectOverwriteUnverifiedSizeFiles = 0,
    int PostPublishVerifyDeferredCount = 0,
    int PeakConcurrentConnections = 0,
    IReadOnlyDictionary<string, int>? StageCommandCounts = null,
    IReadOnlyDictionary<string, int>? StageWireCommandCounts = null,
    int WatchdogHeartbeatCount = 0,
    double WatchdogLongestLogSilenceSeconds = 0.0,
    double? UiLogMaxFlushLagSeconds = null)
{
    public bool HasAnyActivity =>
        RecoveryExtraConnections > 0 ||
        TotalVerificationProbeCommands > 0 ||
        ResumedTransfersAfterRecovery > 0 ||
        ActualConflictStops > 0 ||
        TransientStops > 0 ||
        PriorHoldStops > 0 ||
        RemainingPendingCandidates > 0 ||
        DirectOverwriteFiles > 0 ||
        DirectOverwriteUnverifiedSizeFiles > 0 ||
        BackgroundRecoveredCount > 0 ||
        PostPublishVerifyDeferredCount > 0 ||
        ObservedFtpReplyCodes.Count > 0 ||
        ExceptionTypes.Count > 0;

    public string FormatSummaryLine()
    {
        string codes = ObservedFtpReplyCodes.Count > 0
            ? string.Join(",", ObservedFtpReplyCodes.OrderByDescending(kv => kv.Value).Take(5).Select(kv => $"{kv.Key}:{kv.Value}"))
            : "none";
        string exTypes = ExceptionTypes.Count > 0
            ? string.Join(",", ExceptionTypes.OrderByDescending(kv => kv.Value).Take(4).Select(kv => $"{kv.Key}:{kv.Value}"))
            : "none";
        string stages = FailureStages.Count > 0
            ? string.Join(",", FailureStages.OrderByDescending(kv => kv.Value).Take(4).Select(kv => $"{kv.Key}:{kv.Value}"))
            : "none";
        string directNote = (DirectOverwriteFiles > 0 || DirectOverwriteUnverifiedSizeFiles > 0)
            ? $" / DirectOverwrite={DirectOverwriteFiles:N0}(unverifiedSz={DirectOverwriteUnverifiedSizeFiles:N0})"
            : "";
        string bgNote = BackgroundRecoveredCount > 0 ? $" / BgRecovered={BackgroundRecoveredCount:N0}" : "";
        string pvDefNote = PostPublishVerifyDeferredCount > 0 ? $" / 公開後確認待ち={PostPublishVerifyDeferredCount:N0}" : "";
        string peakConnNote = PeakConcurrentConnections > 0 ? $", 最大同時総接続={PeakConcurrentConnections}" : "";
        string stageWireNote = StageWireCommandCounts is { Count: > 0 }
            ? $" / 工程別実コマンド=[{string.Join(",", StageWireCommandCounts.OrderByDescending(kv => kv.Value).Take(6).Select(kv => $"{kv.Key}:{kv.Value}"))}]"
            : "";
        string stageCallNote = StageCommandCounts is { Count: > 0 }
            ? $" / 工程呼出=[{string.Join(",", StageCommandCounts.OrderByDescending(kv => kv.Value).Take(6).Select(kv => $"{kv.Key}:{kv.Value}"))}]"
            : "";
        string uiLagNote = UiLogMaxFlushLagSeconds.HasValue ? $", uiLag={UiLogMaxFlushLagSeconds.Value:0.00}s" : "";
        string wdNote = (WatchdogHeartbeatCount > 0 || WatchdogLongestLogSilenceSeconds > 0.0 || UiLogMaxFlushLagSeconds.HasValue)
            ? $" / Watchdog(hb={WatchdogHeartbeatCount}, maxSilence={WatchdogLongestLogSilenceSeconds:0.0}s{uiLagNote})"
            : "";
        return $"Auto-Recovery 3.0 ({AppVersion}/{Protocol})：再開={ResumedTransfersAfterRecovery:N0} / 実競合停止={ActualConflictStops:N0} / 一時停止={TransientStops:N0} / 過去保留停止={PriorHoldStops:N0} / 未処理候補={RemainingPendingCandidates:N0} / 復旧追加接続={RecoveryExtraConnections:N0} (最大転送並列={PeakActiveTransferWorkers}{peakConnNote}) / 確認コマンド={TotalVerificationProbeCommands:N0} ({TotalVerificationSeconds:0.00}s) / 復旧待機={TotalRecoveryWaitSeconds:0.00}s{directNote}{bgNote}{pvDefNote}{stageWireNote}{stageCallNote}{wdNote} / FTP応答=[{codes}] / 例外=[{exTypes}] / 工程=[{stages}]";
    }

    public object ToJsonObject() => new
    {
        appVersion = AppVersion,
        protocol = Protocol,
        observedFtpReplyCodes = ObservedFtpReplyCodes,
        exceptionTypes = ExceptionTypes,
        failureStages = FailureStages,
        peakActiveTransferWorkers = PeakActiveTransferWorkers,
        recoveryExtraConnections = RecoveryExtraConnections,
        totalVerificationProbeCommands = TotalVerificationProbeCommands,
        totalVerificationSeconds = Math.Round(TotalVerificationSeconds, 3),
        totalRecoveryWaitSeconds = Math.Round(TotalRecoveryWaitSeconds, 3),
        resumedTransfersAfterRecovery = ResumedTransfersAfterRecovery,
        actualConflictStops = ActualConflictStops,
        transientStops = TransientStops,
        priorHoldStops = PriorHoldStops,
        remainingPendingCandidates = RemainingPendingCandidates,
        directOverwriteFiles = DirectOverwriteFiles,
        directOverwriteUnverifiedSizeFiles = DirectOverwriteUnverifiedSizeFiles,
        backgroundRecoveredCount = BackgroundRecoveredCount,
        postPublishVerifyDeferredCount = PostPublishVerifyDeferredCount,
        peakConcurrentConnections = PeakConcurrentConnections,
        stageCommandCounts = StageCommandCounts,
        stageWireCommandCounts = StageWireCommandCounts,
        watchdogHeartbeatCount = WatchdogHeartbeatCount,
        watchdogLongestLogSilenceSeconds = Math.Round(WatchdogLongestLogSilenceSeconds, 3),
        uiLogMaxFlushLagSeconds = UiLogMaxFlushLagSeconds.HasValue ? Math.Round(UiLogMaxFlushLagSeconds.Value, 3) : (double?)null
    };
}

/// <summary>
/// v2.7.33 (§11): スレッドセーフな Auto-Recovery 3.0 セッション診断コレクタ。
/// </summary>
public sealed class AutoRecovery3SessionDiagnostics
{
    public const string CurrentAppVersion = "2.7.33";

    private readonly string _protocol;
    private readonly ConcurrentDictionary<string, int> _ftpReplyCodes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _exceptionTypes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _failureStages = new(StringComparer.Ordinal);
    private int _peakActiveTransferWorkers;
    private int _recoveryExtraConnections;
    private int _totalVerificationProbeCommands;
    private long _totalVerificationTicks;
    private long _totalRecoveryWaitTicks;
    private int _resumedTransfersAfterRecovery;
    private int _actualConflictStops;
    private int _transientStops;
    private int _priorHoldStops;
    private int _remainingPendingCandidates;
    private int _directOverwriteFiles;
    private int _directOverwriteUnverifiedSizeFiles;
    private int _backgroundRecoveredCount;
    private int _postPublishVerifyDeferredCount;
    private int _currentConcurrentConnections;
    private int _peakConcurrentConnections;
    private readonly ConcurrentDictionary<string, int> _stageCommandCounts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _stageWireCommandCounts = new(StringComparer.Ordinal);
    private int _watchdogHeartbeatCount;
    private long _watchdogLongestSilenceTicks;
    private long _uiLogMaxFlushLagTicks;
    private int _uiLogMaxFlushLagMeasured;

    public AutoRecovery3SessionDiagnostics(string protocol = "Unknown")
    {
        _protocol = string.IsNullOrWhiteSpace(protocol) ? "Unknown" : protocol;
    }

    public void RecordActiveWorkers(int activeWorkers)
    {
        int prev;
        while (activeWorkers > (prev = Volatile.Read(ref _peakActiveTransferWorkers)))
        {
            if (Interlocked.CompareExchange(ref _peakActiveTransferWorkers, activeWorkers, prev) == prev) break;
        }
    }

    public void RecordRecoveryExtraConnection() => Interlocked.Increment(ref _recoveryExtraConnections);
    public void RecordVerificationProbe(TimeSpan duration)
    {
        Interlocked.Increment(ref _totalVerificationProbeCommands);
        if (duration > TimeSpan.Zero) Interlocked.Add(ref _totalVerificationTicks, duration.Ticks);
    }
    public void RecordRecoveryWait(TimeSpan duration)
    {
        if (duration > TimeSpan.Zero) Interlocked.Add(ref _totalRecoveryWaitTicks, duration.Ticks);
    }
    public void RecordResumedAfterRecovery() => Interlocked.Increment(ref _resumedTransfersAfterRecovery);
    public void RecordActualConflictStop(string stage)
    {
        Interlocked.Increment(ref _actualConflictStops);
        if (!string.IsNullOrWhiteSpace(stage)) _failureStages.AddOrUpdate(stage, 1, (_, v) => v + 1);
    }
    public void RecordTransientStop(string stage, Exception? ex = null, string? ftpReplyCode = null)
    {
        Interlocked.Increment(ref _transientStops);
        if (!string.IsNullOrWhiteSpace(stage)) _failureStages.AddOrUpdate(stage, 1, (_, v) => v + 1);
        RecordExceptionAndCode(ex, ftpReplyCode);
    }
    public void RecordPriorHoldStop(string stage)
    {
        Interlocked.Increment(ref _priorHoldStops);
        if (!string.IsNullOrWhiteSpace(stage)) _failureStages.AddOrUpdate(stage, 1, (_, v) => v + 1);
    }
    public void SetRemainingPendingCandidates(int count) => Volatile.Write(ref _remainingPendingCandidates, Math.Max(0, count));
    public void RecordDirectOverwriteCompleted() => Interlocked.Increment(ref _directOverwriteFiles);
    public void RecordDirectOverwriteUnverifiedSize() => Interlocked.Increment(ref _directOverwriteUnverifiedSizeFiles);
    public void RecordBackgroundRecovered(int count = 1)
    {
        if (count > 0) Interlocked.Add(ref _backgroundRecoveredCount, count);
    }

    public void RecordExceptionAndCode(Exception? ex, string? ftpReplyCode = null)
    {
        if (!string.IsNullOrWhiteSpace(ftpReplyCode))
        {
            _ftpReplyCodes.AddOrUpdate(ftpReplyCode.Trim(), 1, (_, v) => v + 1);
        }
        if (ex != null)
        {
            string exName = ex.InnerException != null
                ? $"{ex.GetType().Name}->{ex.InnerException.GetType().Name}"
                : ex.GetType().Name;
            _exceptionTypes.AddOrUpdate(exName, 1, (_, v) => v + 1);
        }
    }

    public void RecordPostPublishVerifyDeferred() => Interlocked.Increment(ref _postPublishVerifyDeferredCount);
    public void RecordStageCommand(string stage, int count = 1)
    {
        if (string.IsNullOrWhiteSpace(stage) || count <= 0) return;
        _stageCommandCounts.AddOrUpdate(stage, count, (_, v) => v + count);
    }
    public void RecordConcurrentConnectionEntered()
    {
        int now = Interlocked.Increment(ref _currentConcurrentConnections);
        int prev;
        while (now > (prev = Volatile.Read(ref _peakConcurrentConnections)))
        {
            if (Interlocked.CompareExchange(ref _peakConcurrentConnections, now, prev) == prev) break;
        }
    }
    public void RecordConcurrentConnectionExited()
    {
        int cur;
        while ((cur = Volatile.Read(ref _currentConcurrentConnections)) > 0)
        {
            if (Interlocked.CompareExchange(ref _currentConcurrentConnections, cur - 1, cur) == cur) break;
        }
    }

    public void RecordStageWireCommand(string stage, int count = 1)
    {
        if (string.IsNullOrWhiteSpace(stage) || count <= 0) return;
        _stageWireCommandCounts.AddOrUpdate(stage, count, (_, v) => v + count);
    }
    public void RecordWatchdogSummary(int heartbeatCount, TimeSpan longestLogSilence)
    {
        Interlocked.Exchange(ref _watchdogHeartbeatCount, Math.Max(0, heartbeatCount));
        if (longestLogSilence > TimeSpan.Zero)
        {
            long ticks = longestLogSilence.Ticks;
            long prev;
            while (ticks > (prev = Volatile.Read(ref _watchdogLongestSilenceTicks)))
            {
                if (Interlocked.CompareExchange(ref _watchdogLongestSilenceTicks, ticks, prev) == prev) break;
            }
        }
    }
    public void RecordUiLogMaxFlushLag(TimeSpan lag)
    {
        if (lag < TimeSpan.Zero) lag = TimeSpan.Zero;
        Interlocked.Exchange(ref _uiLogMaxFlushLagMeasured, 1);
        long ticks = lag.Ticks;
        long prev;
        while (ticks > (prev = Volatile.Read(ref _uiLogMaxFlushLagTicks)))
        {
            if (Interlocked.CompareExchange(ref _uiLogMaxFlushLagTicks, ticks, prev) == prev) break;
        }
    }
    public int CurrentConcurrentConnections => Volatile.Read(ref _currentConcurrentConnections);

    public AutoRecovery3DiagnosticsSnapshot BuildSnapshot() => new(
        AppVersion: CurrentAppVersion,
        Protocol: _protocol,
        ObservedFtpReplyCodes: new Dictionary<string, int>(_ftpReplyCodes, StringComparer.Ordinal),
        ExceptionTypes: new Dictionary<string, int>(_exceptionTypes, StringComparer.Ordinal),
        FailureStages: new Dictionary<string, int>(_failureStages, StringComparer.Ordinal),
        PeakActiveTransferWorkers: Volatile.Read(ref _peakActiveTransferWorkers),
        RecoveryExtraConnections: Volatile.Read(ref _recoveryExtraConnections),
        TotalVerificationProbeCommands: Volatile.Read(ref _totalVerificationProbeCommands),
        TotalVerificationSeconds: TimeSpan.FromTicks(Interlocked.Read(ref _totalVerificationTicks)).TotalSeconds,
        TotalRecoveryWaitSeconds: TimeSpan.FromTicks(Interlocked.Read(ref _totalRecoveryWaitTicks)).TotalSeconds,
        ResumedTransfersAfterRecovery: Volatile.Read(ref _resumedTransfersAfterRecovery),
        ActualConflictStops: Volatile.Read(ref _actualConflictStops),
        TransientStops: Volatile.Read(ref _transientStops),
        PriorHoldStops: Volatile.Read(ref _priorHoldStops),
        RemainingPendingCandidates: Volatile.Read(ref _remainingPendingCandidates),
        DirectOverwriteFiles: Volatile.Read(ref _directOverwriteFiles),
        BackgroundRecoveredCount: Volatile.Read(ref _backgroundRecoveredCount),
        DirectOverwriteUnverifiedSizeFiles: Volatile.Read(ref _directOverwriteUnverifiedSizeFiles),
        PostPublishVerifyDeferredCount: Volatile.Read(ref _postPublishVerifyDeferredCount),
        PeakConcurrentConnections: Volatile.Read(ref _peakConcurrentConnections),
        StageCommandCounts: _stageCommandCounts.Count > 0 ? new Dictionary<string, int>(_stageCommandCounts, StringComparer.Ordinal) : null,
        StageWireCommandCounts: _stageWireCommandCounts.Count > 0 ? new Dictionary<string, int>(_stageWireCommandCounts, StringComparer.Ordinal) : null,
        WatchdogHeartbeatCount: Volatile.Read(ref _watchdogHeartbeatCount),
        WatchdogLongestLogSilenceSeconds: TimeSpan.FromTicks(Volatile.Read(ref _watchdogLongestSilenceTicks)).TotalSeconds,
        UiLogMaxFlushLagSeconds: Volatile.Read(ref _uiLogMaxFlushLagMeasured) != 0 ? TimeSpan.FromTicks(Volatile.Read(ref _uiLogMaxFlushLagTicks)).TotalSeconds : null);
}

/// <summary>
/// v2.7.33 (Auto-Recovery 3.0): 復旧優先度分類・Standard モードの一時障害復元許可判定・
/// 任意の直接上書きモード安全ゲートを一元管理する静的ヘルパー。
/// </summary>
public static class AutoRecovery3Classifier
{
    public static AutoRecoveryPriorityTier ClassifyPriority(UploadJournalEntry entry)
    {
        if (entry == null) return AutoRecoveryPriorityTier.LowCleanupOnly;
        return entry.State switch
        {
            UploadJournalState.OldStagedPending
                or UploadJournalState.OldStagedConfirmed
                or UploadJournalState.RollbackPending
                or UploadJournalState.CommitStateUnknown
                or UploadJournalState.DirectSwapPending => AutoRecoveryPriorityTier.UrgentMainAbsent,

            UploadJournalState.ManualReviewRequired
                when entry.PriorStateBeforeManualReview is UploadJournalState.OldStagedPending
                    or UploadJournalState.OldStagedConfirmed
                    or UploadJournalState.RollbackPending
                    or UploadJournalState.CommitStateUnknown => AutoRecoveryPriorityTier.UrgentMainAbsent,

            UploadJournalState.OldCleanupPending
                or UploadJournalState.TempPendingCleanup
                or UploadJournalState.PathOperationLock
                or UploadJournalState.Completed => AutoRecoveryPriorityTier.LowCleanupOnly,

            _ => AutoRecoveryPriorityTier.NormalTransient
        };
    }

    public static List<UploadJournalEntry> SortCandidatesForRecovery(
        IEnumerable<UploadJournalEntry> entries,
        ISet<string>? prioritizedRemotePaths = null)
    {
        return entries
            .OrderBy(e => prioritizedRemotePaths != null && !string.IsNullOrWhiteSpace(e.RemotePath) && prioritizedRemotePaths.Contains(e.RemotePath) ? 0 : 1)
            .ThenBy(e => (int)ClassifyPriority(e))
            .ThenBy(e => e.State == UploadJournalState.ManualReviewRequired && e.ManualReviewReasonCode == ManualReviewReasonCode.TransientUnknown ? 0 : 1)
            .ThenBy(e => e.UpdatedAtUtc, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// v2.7.33 (§5): Standard モードにおいて、過去の一時通信障害 (TransientUnknown) 由来で
    /// MAIN=NotFound かつ管理 OLD (.ftpdxold) のみ残存し、サイズ一致・バックアップ不要・期待ハッシュ未記録のため
    /// 従来の厳格ハッシュ必須条件で永久停止していた復旧候補を安全に OLD->MAIN 復元できるか判定する。
    /// ・SizeOrContentMismatch / ThirdPartyConcurrentModification / UnspecifiedLegacy / Strict モード /
    ///   期待ハッシュ記録済み（照合可能）ケースは絶対にここへ通さず従来の厳格検証を維持する。
    /// </summary>
    public static bool IsSafeStandardTransientOldRestoreEligible(
        AutoRecoveryMode mode,
        UploadJournalEntry entry,
        bool isManagedInternalOldPath,
        string? trustedOrigSha)
    {
        if (mode != AutoRecoveryMode.Standard || entry == null) return false;
        if (!isManagedInternalOldPath) return false;
        if (!string.IsNullOrWhiteSpace(trustedOrigSha)) return false; // 比較可能な期待ハッシュがある場合は必ずハッシュ照合を通す
        if (entry.LocalBackupRequirement != LocalBackupRequirement.NotRequired) return false;
        if (entry.ManualReviewReasonCode != ManualReviewReasonCode.TransientUnknown) return false;
        if (entry.OriginalSize < 0) return false;
        if (!string.IsNullOrEmpty(entry.StagedCurrentMainRemotePath) ||
            (entry.StagedCurrentMainHistory != null && entry.StagedCurrentMainHistory.Count > 0))
            return false;

        return entry.PriorStateBeforeManualReview is UploadJournalState.OldStagedPending
            or UploadJournalState.OldStagedConfirmed
            or UploadJournalState.RollbackPending
            or UploadJournalState.CommitStateUnknown;
    }

    /// <summary>
    /// v2.7.33 (§10): 任意の直接上書きモード (DirectOverwriteFast) をこのファイル転送へ適用してよいか厳格判定する。
    /// 既定 OFF であり、StrictConfirm・ReadOnly・サーバー退避有効・必須バックアップ不備・未解決復旧ジャーナル存在時は強制ブロックする。
    /// </summary>
    public static AutoRecovery3DirectOverwriteDecision EvaluateDirectOverwriteFast(
        UploadTransferMode requestedMode,
        ActiveServerContext? serverContext,
        bool hasRemoteArchive,
        bool backupRequiredAndMissing,
        bool hasBlockingRecoveryJournal,
        bool hasLinkedPreservation)
    {
        if (requestedMode != UploadTransferMode.DirectOverwriteFast)
            return new AutoRecovery3DirectOverwriteDecision(false, "Standard/Strict safe mode active");

        if (serverContext != null)
        {
            if (serverContext.ProtectionLevel == ServerProtectionLevel.ReadOnly)
                return new AutoRecovery3DirectOverwriteDecision(false, "ReadOnly サーバーでは直接上書きを禁止しています");
            if (serverContext.ProtectionLevel == ServerProtectionLevel.StrictConfirm)
                return new AutoRecovery3DirectOverwriteDecision(false, "StrictConfirm 保護サーバーでは直接上書きを禁止しています");
        }

        if (hasRemoteArchive)
            return new AutoRecovery3DirectOverwriteDecision(false, "サーバー側旧ファイル退避が有効なため二段階安全切替を維持します");
        if (backupRequiredAndMissing)
            return new AutoRecovery3DirectOverwriteDecision(false, "必須バックアップ設定が未成立のため直接上書きを禁止しています");
        if (hasBlockingRecoveryJournal)
            return new AutoRecovery3DirectOverwriteDecision(false, "未解決の復旧ジャーナルが存在するため直接上書きを禁止しています");
        if (hasLinkedPreservation)
            return new AutoRecovery3DirectOverwriteDecision(false, "全候補保全トランザクション進行中のため二段階安全切替を維持します");

        return new AutoRecovery3DirectOverwriteDecision(true, "");
    }

    /// <summary>
    /// v2.7.33 (P1-01): グローバル復旧モードとブックマーク単位の転送モードから実効復旧モードを一元決定する。
    /// ・グローバルが Strict、またはブックマークが StrictSafe の場合は常に AutoRecoveryMode.Strict を適用する。
    /// ・StandardSafe / DirectOverwriteFast でグローバルが Standard の場合は AutoRecoveryMode.Standard を維持する。
    /// </summary>
    public static AutoRecoveryMode ResolveEffectiveRecoveryMode(
        AutoRecoveryMode globalMode,
        ActiveServerContext? serverContext)
    {
        if (globalMode == AutoRecoveryMode.Strict) return AutoRecoveryMode.Strict;
        if (serverContext?.UploadTransferMode == UploadTransferMode.StrictSafe) return AutoRecoveryMode.Strict;
        return AutoRecoveryMode.Standard;
    }
}

/// <summary>
/// v2.7.33 (P2-02): 復旧バッチにおける各ジャーナルエントリ単位の処理結果分類。
/// </summary>
public enum AutoRecovery3EntryDisposition
{
    Unprocessed = 0,
    AutoResolved = 1,
    ManualReviewRequired = 2,
    TransientReverifyPending = 3,
    InProgressOtherProcess = 4,
    TimedOutUnprocessed = 5,
    DeferredLowPriority = 6,
    ConnectFailedUnprocessed = 7,
    PreservationProtected = 8
}

/// <summary>
/// v2.7.33 (P2-02): 復旧バッチの正確なエントリ単位集計結果。
/// </summary>
public sealed record AutoRecovery3BatchBreakdown(
    int TotalTargetCandidates,
    int AutoResolvedCount,
    int ManualReviewCount,
    int TransientReverifyPendingCount,
    int InProgressOtherProcessCount,
    int TimedOutUnprocessedCount,
    int DeferredLowPriorityCount,
    int ConnectFailedUnprocessedCount,
    int PreservationProtectedCount = 0,
    int UnprocessedCount = 0,
    int EvaluatedCount = 0)
{
    public int TotalStillPending =>
        UnprocessedCount +
        TransientReverifyPendingCount +
        TimedOutUnprocessedCount +
        DeferredLowPriorityCount +
        ConnectFailedUnprocessedCount;

    /// <summary>
    /// v2.7.33 (P2-03): 接続先スコープ内の全未解決エントリ母集団（内訳合計と常に完全一致する唯一の基準）。
    /// 未評価 (UnprocessedCount) と評価済み一時保留 (TransientReverifyPendingCount) を厳格に分離する。
    /// </summary>
    public int TotalPendingEntries =>
        AutoResolvedCount +
        ManualReviewCount +
        UnprocessedCount +
        TransientReverifyPendingCount +
        InProgressOtherProcessCount +
        TimedOutUnprocessedCount +
        DeferredLowPriorityCount +
        ConnectFailedUnprocessedCount +
        PreservationProtectedCount;

    /// <summary>
    /// v2.7.33 (P2-03): 未解決総件数 (自動再検証可能 + 手動確認待ち + 他プロセス処理中 + 保全保護中)。
    /// TotalPendingEntries - AutoResolvedCount と常に一致する。
    /// </summary>
    public int TotalUnresolvedCount =>
        TotalStillPending +
        ManualReviewCount +
        InProgressOtherProcessCount +
        PreservationProtectedCount;

    public AutoRecovery3BackgroundProgress ToBackgroundProgress(
        int processedCount,
        string currentRemotePath,
        bool isCompleted)
        => new(
            ProcessedCount: processedCount,
            TotalCount: TotalPendingEntries,
            AutoResolvedCount: AutoResolvedCount,
            RemainingCount: TotalUnresolvedCount,
            CurrentRemotePath: currentRemotePath,
            IsCompleted: isCompleted,
            AutoReverifiableCount: TotalStillPending,
            ManualReviewCount: ManualReviewCount,
            InProgressOtherProcessCount: InProgressOtherProcessCount,
            PreservationProtectedCount: PreservationProtectedCount,
            UnprocessedCount: UnprocessedCount,
            EvaluatedCount: EvaluatedCount);
}

/// <summary>
/// v2.7.33 (P2-03): dispositions を唯一の状態管理元として維持しつつ、
/// 状態遷移ごとの O(1) 差分更新により 10,000〜100,000 件規模でも全体計算量 O(n) で
/// 進捗スナップショットを生成する集計トラッカー。
/// ・Unprocessed (未評価) と TransientReverifyPending (評価済み再検証待ち) を厳格に区別する。
/// </summary>
public sealed class AutoRecovery3DispositionTracker
{
    private readonly Dictionary<string, AutoRecovery3EntryDisposition> _dispositions;
    private readonly HashSet<string> _evaluatedIds = new(StringComparer.Ordinal);
    private readonly int _totalEntries;
    private int _unprocessed;
    private int _autoResolved;
    private int _manualReview;
    private int _transientReverifyPending;
    private int _inProgressOtherProcess;
    private int _timedOutUnprocessed;
    private int _deferredLowPriority;
    private int _connectFailedUnprocessed;
    private int _preservationProtected;

    public AutoRecovery3DispositionTracker(int capacity)
    {
        _totalEntries = Math.Max(0, capacity);
        _dispositions = new Dictionary<string, AutoRecovery3EntryDisposition>(Math.Max(16, capacity), StringComparer.Ordinal);
    }

    public int TotalEntries => _dispositions.Count;
    public int EvaluatedCount => _evaluatedIds.Count;
    public int UnprocessedCount => _unprocessed;
    public int DeferredLowPriorityCount => _deferredLowPriority;
    public int TimedOutUnprocessedCount => _timedOutUnprocessed;
    public int ConnectFailedUnprocessedCount => _connectFailedUnprocessed;
    public int PreservationProtectedCount => _preservationProtected;
    public int InProgressOtherProcessCount => _inProgressOtherProcess;
    public int ManualReviewCount => _manualReview;

    public void Set(string entryId, AutoRecovery3EntryDisposition next, bool markEvaluated = false)
    {
        if (string.IsNullOrEmpty(entryId)) return;
        if (_dispositions.TryGetValue(entryId, out var prev))
        {
            if (prev == next)
            {
                if (markEvaluated) _evaluatedIds.Add(entryId);
                return;
            }
            AddDelta(prev, -1);
        }
        _dispositions[entryId] = next;
        AddDelta(next, +1);
        if (markEvaluated) _evaluatedIds.Add(entryId);
    }

    public void MarkAllUnprocessedAs(IEnumerable<string> orderedIds, AutoRecovery3EntryDisposition targetDisposition)
    {
        if (_unprocessed <= 0) return;
        foreach (string id in orderedIds)
        {
            if (_dispositions.TryGetValue(id, out var cur) && cur == AutoRecovery3EntryDisposition.Unprocessed)
            {
                Set(id, targetDisposition, markEvaluated: false);
                if (_unprocessed <= 0) break;
            }
        }
    }

    /// <summary>O(1) で最新スナップショットを返却する（全件走査を行わない）。</summary>
    public AutoRecovery3BatchBreakdown SnapshotBreakdown() => new(
        TotalTargetCandidates: _dispositions.Count > 0 ? _dispositions.Count : _totalEntries,
        AutoResolvedCount: _autoResolved,
        ManualReviewCount: _manualReview,
        TransientReverifyPendingCount: _transientReverifyPending,
        InProgressOtherProcessCount: _inProgressOtherProcess,
        TimedOutUnprocessedCount: _timedOutUnprocessed,
        DeferredLowPriorityCount: _deferredLowPriority,
        ConnectFailedUnprocessedCount: _connectFailedUnprocessed,
        PreservationProtectedCount: _preservationProtected,
        UnprocessedCount: _unprocessed,
        EvaluatedCount: _evaluatedIds.Count);

    /// <summary>バッチ終了時に 1 回だけ全件照合し、差分集計との 100% 整合を保証した最終集計を返す。</summary>
    public AutoRecovery3BatchBreakdown BuildVerifiedFinalBreakdown()
    {
        int cUnp = 0, cAuto = 0, cManual = 0, cTrans = 0, cOther = 0, cTimedOut = 0, cDef = 0, cConnFail = 0, cPres = 0;
        foreach (var d in _dispositions.Values)
        {
            switch (d)
            {
                case AutoRecovery3EntryDisposition.Unprocessed: cUnp++; break;
                case AutoRecovery3EntryDisposition.AutoResolved: cAuto++; break;
                case AutoRecovery3EntryDisposition.ManualReviewRequired: cManual++; break;
                case AutoRecovery3EntryDisposition.TransientReverifyPending: cTrans++; break;
                case AutoRecovery3EntryDisposition.InProgressOtherProcess: cOther++; break;
                case AutoRecovery3EntryDisposition.TimedOutUnprocessed: cTimedOut++; break;
                case AutoRecovery3EntryDisposition.DeferredLowPriority: cDef++; break;
                case AutoRecovery3EntryDisposition.ConnectFailedUnprocessed: cConnFail++; break;
                case AutoRecovery3EntryDisposition.PreservationProtected: cPres++; break;
                default: cTimedOut++; break;
            }
        }
        return new AutoRecovery3BatchBreakdown(
            TotalTargetCandidates: _dispositions.Count,
            AutoResolvedCount: cAuto,
            ManualReviewCount: cManual,
            TransientReverifyPendingCount: cTrans,
            InProgressOtherProcessCount: cOther,
            TimedOutUnprocessedCount: cTimedOut,
            DeferredLowPriorityCount: cDef,
            ConnectFailedUnprocessedCount: cConnFail,
            PreservationProtectedCount: cPres,
            UnprocessedCount: cUnp,
            EvaluatedCount: _evaluatedIds.Count);
    }

    private void AddDelta(AutoRecovery3EntryDisposition disp, int delta)
    {
        switch (disp)
        {
            case AutoRecovery3EntryDisposition.Unprocessed: _unprocessed += delta; break;
            case AutoRecovery3EntryDisposition.AutoResolved: _autoResolved += delta; break;
            case AutoRecovery3EntryDisposition.ManualReviewRequired: _manualReview += delta; break;
            case AutoRecovery3EntryDisposition.TransientReverifyPending: _transientReverifyPending += delta; break;
            case AutoRecovery3EntryDisposition.InProgressOtherProcess: _inProgressOtherProcess += delta; break;
            case AutoRecovery3EntryDisposition.TimedOutUnprocessed: _timedOutUnprocessed += delta; break;
            case AutoRecovery3EntryDisposition.DeferredLowPriority: _deferredLowPriority += delta; break;
            case AutoRecovery3EntryDisposition.ConnectFailedUnprocessed: _connectFailedUnprocessed += delta; break;
            case AutoRecovery3EntryDisposition.PreservationProtected: _preservationProtected += delta; break;
            default: _timedOutUnprocessed += delta; break;
        }
    }
}

/// <summary>
/// v2.7.33 (P1-01): ジョブ単位のアップロード送信元証明状態（試行回数ではなく実際のデータ送信実績に基づく）。
/// </summary>
public enum UploadSourceProofState
{
    NotYetTransmitted = 0,
    PartialTransmittedUnproven = 1,
    FullHashProven = 2,
    SourceMutationDetected = 3
}

/// <summary>
/// v2.7.33 (P1-01): 複数回の内部リトライおよび Auto-Turbo ワーカー再配分 (RequeueJob) をまたいで
/// 送信元の初期同一性情報と実データ送信証明状態を単調保持するジョブ単位ステートマシン。
/// 一度確定した送信元証明情報 (FullHashProven / PartialTransmittedUnproven / SourceMutationDetected) は
/// 後続試行の結果で無条件に上書きしない。
/// </summary>
public sealed class UploadJobSourceIdentityState
{
    private readonly object _sync = new();
    private UploadSourceFileIdentity? _initialObservedIdentity;
    private UploadSourceProofState _proofState = UploadSourceProofState.NotYetTransmitted;
    private string? _provenSha256;
    private int _observedExecutionCount;

    public UploadSourceFileIdentity? InitialObservedIdentity { get { lock (_sync) return _initialObservedIdentity; } }
    public UploadSourceProofState ProofState { get { lock (_sync) return _proofState; } }
    public string? ProvenSha256 { get { lock (_sync) return _provenSha256; } }
    public int ObservedExecutionCount { get { lock (_sync) return _observedExecutionCount; } }

    /// <summary>
    /// 試行開始時に初期観察同一性を記録する。初回のみ記録し、2回目以降（同一ワーカー内リトライまたは
    /// Auto-Turbo ワーカー再配分後）は isSubsequentExecution=true を返す。
    /// </summary>
    public (UploadSourceFileIdentity InitialId, UploadSourceProofState State, string? ProvenSha, bool IsSubsequentExecution)
        BeginExecutionAndSnapshot(long size, long lastWriteUtcTicks, long creationUtcTicks)
    {
        lock (_sync)
        {
            _observedExecutionCount++;
            if (_initialObservedIdentity == null)
            {
                _initialObservedIdentity = new UploadSourceFileIdentity(size, lastWriteUtcTicks, creationUtcTicks);
                return (_initialObservedIdentity, _proofState, _provenSha256, false);
            }
            return (_initialObservedIdentity, _proofState, _provenSha256, true);
        }
    }

    public void RecordAttemptStreamOutcome(UploadedStreamSha256Record? shaRec, string expectedLocalPath)
    {
        if (shaRec == null || !string.Equals(shaRec.LocalPath, expectedLocalPath, StringComparison.Ordinal))
            return;

        lock (_sync)
        {
            // 一度確定した証明・部分転送・改竄検知状態は後続試行で絶対に上書き・弱体化しない
            if (_proofState != UploadSourceProofState.NotYetTransmitted)
                return;

            if (shaRec.IsComplete &&
                !string.IsNullOrWhiteSpace(shaRec.Sha256) &&
                shaRec.Sha256.Trim().Length == 64)
            {
                _provenSha256 = shaRec.Sha256.Trim().ToLowerInvariant();
                _proofState = UploadSourceProofState.FullHashProven;
            }
            else if (!shaRec.IsComplete && shaRec.HasAnyBytesRead)
            {
                _proofState = UploadSourceProofState.PartialTransmittedUnproven;
            }
        }
    }

    public void MarkMutationDetected()
    {
        lock (_sync)
        {
            _proofState = UploadSourceProofState.SourceMutationDetected;
        }
    }

    /// <summary>
    /// v2.7.33 (P1-01): 失敗・安全停止・キャンセル・ワーカー異常終了の各境界で
    /// FailedTransferItem へ安全に引き継ぐ送信元証明スナップショットを生成する。
    /// ・確定済み SHA-256 は安全停止・内容変更検知・キャンセル後も消去せず保持する。
    /// ・部分転送済みかつ完全ハッシュ未取得の場合は Identity=null, ProofState=PartialTransmittedUnproven を返し、
    ///   失敗後ファイルからの後付けハッシュ捏造を防止しつつ手動再送時の確認を強制する。
    /// </summary>
    public (UploadSourceFileIdentity? Identity, UploadSourceProofState ProofState) BuildFailedItemSourceProof(
        UploadSourceFileIdentity? jobExpectedIdentity)
    {
        lock (_sync)
        {
            if (jobExpectedIdentity != null && !string.IsNullOrWhiteSpace(jobExpectedIdentity.Sha256))
            {
                var st = _proofState == UploadSourceProofState.SourceMutationDetected
                    ? UploadSourceProofState.SourceMutationDetected
                    : UploadSourceProofState.FullHashProven;
                return (jobExpectedIdentity, st);
            }

            if (_initialObservedIdentity != null && !string.IsNullOrWhiteSpace(_provenSha256))
            {
                var provenId = _initialObservedIdentity with { Sha256 = _provenSha256 };
                var st = _proofState == UploadSourceProofState.SourceMutationDetected
                    ? UploadSourceProofState.SourceMutationDetected
                    : UploadSourceProofState.FullHashProven;
                return (provenId, st);
            }

            if (_proofState == UploadSourceProofState.PartialTransmittedUnproven)
            {
                return (null, UploadSourceProofState.PartialTransmittedUnproven);
            }

            if (_proofState == UploadSourceProofState.SourceMutationDetected)
            {
                return (null, UploadSourceProofState.SourceMutationDetected);
            }

            return (null, UploadSourceProofState.NotYetTransmitted);
        }
    }
}

/// <summary>
/// v2.7.33 (P2-01): バックグラウンド接続復旧とアクティブ転送（通常アップロード・プレビュー転送・
/// 失敗ファイル再送・ダウンロード）間のパス単位排他制御およびセッション分離を管理するコーディネータ。
/// ・競合しない別パスの通常転送はバックグラウンド復旧の完了を待たずに即座に進行可能。
/// ・バックグラウンド復旧が現在 claim 中の同一パスに対してのみ、2秒で打ち切らず解放完了まで安全待機する。
/// ・別サーバー切替・切断時はセッション世代を無効化し、旧セッションのバックグラウンド処理を確実に分離する。
/// </summary>
public sealed class AutoRecovery3BackgroundCoordinator
{
    private readonly ConcurrentDictionary<string, int> _activeTransferPaths = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _activeBackgroundClaimGates = new(StringComparer.Ordinal);
    private int _activeTransferBatchCount;

    public bool HasActiveTransferBatch => Volatile.Read(ref _activeTransferBatchCount) > 0;
    public event Action? AllActiveTransferBatchesReleased;
    public int ActiveBackgroundClaimCount => _activeBackgroundClaimGates.Count;

    public AutoRecovery3TransferBatchFence RegisterActiveTransferBatch(IEnumerable<string> remotePaths)
    {
        Interlocked.Increment(ref _activeTransferBatchCount);
        var normalized = new List<string>();
        if (remotePaths != null)
        {
            foreach (string raw in remotePaths)
            {
                string norm = NormalizeKey(raw);
                if (string.IsNullOrEmpty(norm)) continue;
                _activeTransferPaths.AddOrUpdate(norm, 1, (_, v) => v + 1);
                normalized.Add(norm);
            }
        }
        return new AutoRecovery3TransferBatchFence(this, normalized);
    }

    public bool IsPathProtectedByActiveTransfer(string? remotePath)
    {
        string norm = NormalizeKey(remotePath);
        if (string.IsNullOrEmpty(norm)) return false;
        return _activeTransferPaths.TryGetValue(norm, out int cnt) && cnt > 0;
    }

    public bool IsPathClaimedByBackground(string? remotePath)
    {
        string norm = NormalizeKey(remotePath);
        if (string.IsNullOrEmpty(norm)) return false;
        return _activeBackgroundClaimGates.ContainsKey(norm);
    }

    public bool TryGetBackgroundClaimReleaseTask(string? remotePath, out Task? releaseTask)
    {
        releaseTask = null;
        string norm = NormalizeKey(remotePath);
        if (string.IsNullOrEmpty(norm)) return false;
        if (_activeBackgroundClaimGates.TryGetValue(norm, out var tcs))
        {
            releaseTask = tcs.Task;
            return true;
        }
        return false;
    }

    public IDisposable BeginBackgroundPathClaim(string? remotePath)
    {
        string norm = NormalizeKey(remotePath);
        if (string.IsNullOrEmpty(norm)) return NoOpDisposable.Instance;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _activeBackgroundClaimGates[norm] = tcs;
        return new BackgroundClaimScope(this, norm, tcs);
    }

    public async Task WaitForConflictingBackgroundClaimsReleasedAsync(
        IEnumerable<string>? targetRemotePaths,
        CancellationToken ct)
    {
        if (targetRemotePaths == null) return;
        List<Task>? pending = null;
        foreach (string raw in targetRemotePaths)
        {
            string norm = NormalizeKey(raw);
            if (string.IsNullOrEmpty(norm)) continue;
            if (_activeBackgroundClaimGates.TryGetValue(norm, out var tcs))
            {
                pending ??= new List<Task>();
                pending.Add(tcs.Task);
            }
        }
        if (pending is { Count: > 0 })
        {
            await Task.WhenAll(pending).WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task WaitForAllBackgroundClaimsReleasedAsync(CancellationToken ct)
    {
        var tasks = _activeBackgroundClaimGates.Values.Select(v => v.Task).ToList();
        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks).WaitAsync(ct).ConfigureAwait(false);
        }
    }

    internal void ReleaseTransferBatch(List<string> paths, bool suppressResumeEvent)
    {
        foreach (string p in paths)
        {
            _activeTransferPaths.AddOrUpdate(p, 0, (_, v) => Math.Max(0, v - 1));
            if (_activeTransferPaths.TryGetValue(p, out int cur) && cur <= 0)
            {
                _activeTransferPaths.TryRemove(new KeyValuePair<string, int>(p, 0));
            }
        }
        if (Interlocked.Decrement(ref _activeTransferBatchCount) == 0 && !suppressResumeEvent)
        {
            try { AllActiveTransferBatchesReleased?.Invoke(); } catch { }
        }
    }

    private void EndBackgroundPathClaim(string norm, TaskCompletionSource<bool> tcs)
    {
        _activeBackgroundClaimGates.TryRemove(new KeyValuePair<string, TaskCompletionSource<bool>>(norm, tcs));
        tcs.TrySetResult(true);
    }

    public static string BuildScopedKey(string sessionId, string resourceKey, string canonicalRemotePath)
    {
        string pathPart = NormalizePathOnly(canonicalRemotePath);
        if (string.IsNullOrEmpty(pathPart)) return "";
        return $"scoped::{sessionId ?? ""}\u001f{resourceKey ?? ""}\u001f{pathPart}";
    }

    private static string NormalizeKey(string? keyOrPath)
    {
        if (string.IsNullOrWhiteSpace(keyOrPath)) return "";
        if (keyOrPath.StartsWith("scoped::", StringComparison.Ordinal))
        {
            int lastSep = keyOrPath.LastIndexOf('\u001f');
            if (lastSep > 0 && lastSep + 1 < keyOrPath.Length)
            {
                return keyOrPath[..(lastSep + 1)] + NormalizePathOnly(keyOrPath[(lastSep + 1)..]);
            }
            return keyOrPath;
        }
        return NormalizePathOnly(keyOrPath);
    }

    private static string NormalizePathOnly(string? remotePath)
    {
        if (string.IsNullOrWhiteSpace(remotePath)) return "";
        string n = remotePath.Trim().Replace('\\', '/');
        if (!n.StartsWith('/')) n = "/" + n;
        while (n.Contains("//", StringComparison.Ordinal)) n = n.Replace("//", "/", StringComparison.Ordinal);
        return n.Length > 1 ? n.TrimEnd('/') : n;
    }

    public sealed class AutoRecovery3TransferBatchFence : IDisposable
    {
        private readonly AutoRecovery3BackgroundCoordinator _owner;
        private readonly List<string> _paths;
        private int _suppressResumeEvent;
        private int _disposed;

        internal AutoRecovery3TransferBatchFence(AutoRecovery3BackgroundCoordinator owner, List<string> paths)
        {
            _owner = owner;
            _paths = paths;
        }

        /// <summary>認証失敗・セキュリティ拒否など安全停止時に解放イベントからの復旧再開を抑止する。</summary>
        public void MarkSuppressResumeEvent() => Volatile.Write(ref _suppressResumeEvent, 1);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.ReleaseTransferBatch(_paths, Volatile.Read(ref _suppressResumeEvent) != 0);
            }
        }
    }

    private sealed class BackgroundClaimScope : IDisposable
    {
        private readonly AutoRecovery3BackgroundCoordinator _owner;
        private readonly string _norm;
        private readonly TaskCompletionSource<bool> _tcs;
        private int _disposed;
        public BackgroundClaimScope(AutoRecovery3BackgroundCoordinator owner, string norm, TaskCompletionSource<bool> tcs) { _owner = owner; _norm = norm; _tcs = tcs; }
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) _owner.EndBackgroundPathClaim(_norm, _tcs); }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }
}


/// <summary>
/// v2.7.33 (P1-01): ファイル単位・ワーカー単位の無進捗監視および工程別タイムアウト管理用ステージ種別。
/// </summary>
public enum TransferStageKind
{
    Idle = 0,
    Connect = 1,
    UploadStor = 2,
    DownloadRetr = 3,
    ExistenceProbe = 4,
    SizeVerify = 5,
    DirectoryListing = 6,
    OverwriteConfirm = 7,
    OldStaging = 8,
    FinalSwap = 9,
    PostPublishVerify = 10,
    Rollback = 11,
    RecoveryJournal = 12,
    TempCleanup = 13,
    AutoRecovery = 14
}

public sealed record WorkerStageEntry(
    int WorkerId,
    TransferStageKind Stage,
    string RemotePath,
    DateTime StageStartedUtc,
    DateTime LastActivityUtc,
    DateTime LastDataProgressUtc);

public sealed record TransferHeartbeatSnapshot(
    DateTime CapturedUtc,
    int CompletedCount,
    int TotalCount,
    int InFlightWorkers,
    int PendingPostVerifyCount,
    int DeferredRecoveryCount,
    int FailedCount,
    double EffectiveMBps,
    TransferStageKind LongestWaitingStage,
    double LongestWaitSeconds,
    string LongestWaitingPath)
{
    public string FormatHeartbeatLine()
    {
        string waitNote = LongestWaitSeconds >= 2.0 && LongestWaitingStage != TransferStageKind.Idle
            ? $" / 最長待機: {TransferStageWatchdog.FormatStageLabel(LongestWaitingStage)} ({LongestWaitSeconds:0.0}s) {LongestWaitingPath}"
            : "";
        return $"[転送状況] 完了 {CompletedCount:N0}/{TotalCount:N0}・稼働ワーカー {InFlightWorkers}・確認待ち {PendingPostVerifyCount}・復旧待ち {DeferredRecoveryCount}・失敗 {FailedCount}・実効 {EffectiveMBps:0.00} MB/s{waitNote}";
    }
}

/// <summary>
/// v2.7.33 (P1-01): 転送中の長時間沈黙（6分無出力等）を根絶するための工程監視・5秒ハートビート・
/// 工程全体タイムアウト予算算出エンジン。正常転送ホットパスではロックフリー辞書更新のみで極低オーバーヘッドを維持する。
/// </summary>
public sealed class TransferStageWatchdog
{
    private sealed class MutableWorkerState
    {
        public TransferStageKind Stage;
        public string RemotePath = "";
        public long StageStartTicks;
        public long LastActivityTicks;
        public long LastDataProgressTicks;
    }

    private readonly ConcurrentDictionary<int, MutableWorkerState> _workers = new();
    private readonly Func<DateTime> _utcNow;
    private long _lastAnyLogEmittedTicks;
    private long _longestObservedSilenceTicks;
    private int _heartbeatCount;

    public TransferStageWatchdog(Func<DateTime>? utcNowProvider = null)
    {
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
        _lastAnyLogEmittedTicks = _utcNow().Ticks;
    }

    public int HeartbeatCount => Volatile.Read(ref _heartbeatCount);
    public TimeSpan LongestObservedLogSilence => TimeSpan.FromTicks(Volatile.Read(ref _longestObservedSilenceTicks));

    public static string FormatStageLabel(TransferStageKind stage) => stage switch
    {
        TransferStageKind.Connect => "接続",
        TransferStageKind.UploadStor => "ファイル送信",
        TransferStageKind.DownloadRetr => "ファイル受信",
        TransferStageKind.ExistenceProbe => "存在確認",
        TransferStageKind.SizeVerify => "サイズ確認",
        TransferStageKind.DirectoryListing => "一覧取得",
        TransferStageKind.OverwriteConfirm => "上書き確認",
        TransferStageKind.OldStaging => "旧版退避",
        TransferStageKind.FinalSwap => "最終切替",
        TransferStageKind.PostPublishVerify => "公開後確認",
        TransferStageKind.Rollback => "ロールバック",
        TransferStageKind.RecoveryJournal => "復旧ジャーナル",
        TransferStageKind.TempCleanup => "一時ファイル清掃",
        TransferStageKind.AutoRecovery => "自動復旧",
        _ => "待機"
    };

    public static TimeSpan? ComputeStageTimeoutBudget(
        TransferStageKind stage,
        double? observedRttMs,
        bool isStrictSafe)
    {
        double rttMs = observedRttMs is > 1.0 and < 5000.0 ? observedRttMs.Value : 120.0;
        double rttFactor = Math.Clamp(rttMs / 100.0, 1.0, 3.0);
        return stage switch
        {
            TransferStageKind.UploadStor or TransferStageKind.DownloadRetr => null,
            TransferStageKind.PostPublishVerify => TimeSpan.FromSeconds(
                isStrictSafe ? Math.Clamp(12.0 * rttFactor, 12.0, 25.0) : Math.Clamp(5.0 * rttFactor, 5.0, 10.0)),
            TransferStageKind.ExistenceProbe or TransferStageKind.SizeVerify => TimeSpan.FromSeconds(
                isStrictSafe ? Math.Clamp(12.0 * rttFactor, 12.0, 24.0) : Math.Clamp(6.0 * rttFactor, 6.0, 12.0)),
            TransferStageKind.TempCleanup => TimeSpan.FromSeconds(Math.Clamp(5.0 * rttFactor, 5.0, 10.0)),
            TransferStageKind.Connect => TimeSpan.FromSeconds(12.0),
            _ => TimeSpan.FromSeconds(isStrictSafe ? 20.0 : 12.0)
        };
    }

    public void EnterStage(int workerId, TransferStageKind stage, string? remotePath = null)
    {
        long now = _utcNow().Ticks;
        var st = _workers.GetOrAdd(workerId, _ => new MutableWorkerState());
        st.Stage = stage;
        st.RemotePath = remotePath ?? st.RemotePath;
        Volatile.Write(ref st.StageStartTicks, now);
        Volatile.Write(ref st.LastActivityTicks, now);
        if (stage is TransferStageKind.UploadStor or TransferStageKind.DownloadRetr)
        {
            Volatile.Write(ref st.LastDataProgressTicks, now);
        }
    }

    public void TouchDataProgress(int workerId)
    {
        if (_workers.TryGetValue(workerId, out var st))
        {
            long now = _utcNow().Ticks;
            Volatile.Write(ref st.LastActivityTicks, now);
            Volatile.Write(ref st.LastDataProgressTicks, now);
        }
    }

    public void MarkWorkerIdle(int workerId)
    {
        if (_workers.TryGetValue(workerId, out var st))
        {
            long now = _utcNow().Ticks;
            st.Stage = TransferStageKind.Idle;
            st.RemotePath = "";
            Volatile.Write(ref st.StageStartTicks, now);
            Volatile.Write(ref st.LastActivityTicks, now);
        }
    }

    public void RemoveWorker(int workerId) => _workers.TryRemove(workerId, out _);

    public TransferStageKind GetWorkerStage(int workerId)
        => _workers.TryGetValue(workerId, out var st) ? st.Stage : TransferStageKind.Idle;

    public void RecordLogEmitted()
    {
        long now = _utcNow().Ticks;
        long prev = Interlocked.Exchange(ref _lastAnyLogEmittedTicks, now);
        long silence = Math.Max(0, now - prev);
        long maxPrev;
        while (silence > (maxPrev = Volatile.Read(ref _longestObservedSilenceTicks)))
        {
            if (Interlocked.CompareExchange(ref _longestObservedSilenceTicks, silence, maxPrev) == maxPrev) break;
        }
    }

    public bool ShouldEmitHeartbeat(TimeSpan interval)
    {
        long now = _utcNow().Ticks;
        long last = Volatile.Read(ref _lastAnyLogEmittedTicks);
        return (now - last) >= interval.Ticks;
    }

    public TransferHeartbeatSnapshot CaptureHeartbeatSnapshot(
        int completedCount,
        int totalCount,
        int pendingPostVerifyCount,
        int deferredRecoveryCount,
        int failedCount,
        double effectiveMBps)
    {
        DateTime nowUtc = _utcNow();
        long nowTicks = nowUtc.Ticks;
        int activeCount = 0;
        TransferStageKind longestStage = TransferStageKind.Idle;
        double longestSec = 0.0;
        string longestPath = "";

        foreach (var kv in _workers)
        {
            var st = kv.Value;
            var stage = st.Stage;
            if (stage == TransferStageKind.Idle) continue;
            activeCount++;
            long started = Volatile.Read(ref st.StageStartTicks);
            double elapsedSec = Math.Max(0.0, TimeSpan.FromTicks(nowTicks - started).TotalSeconds);
            if (elapsedSec > longestSec)
            {
                longestSec = elapsedSec;
                longestStage = stage;
                longestPath = st.RemotePath;
            }
        }

        Interlocked.Increment(ref _heartbeatCount);
        return new TransferHeartbeatSnapshot(
            nowUtc, completedCount, totalCount, activeCount,
            pendingPostVerifyCount, deferredRecoveryCount, failedCount,
            effectiveMBps, longestStage, longestSec, longestPath);
    }

    public IReadOnlyList<WorkerStageEntry> CaptureActiveWorkers()
    {
        var list = new List<WorkerStageEntry>();
        foreach (var kv in _workers)
        {
            var st = kv.Value;
            if (st.Stage == TransferStageKind.Idle) continue;
            list.Add(new WorkerStageEntry(
                kv.Key,
                st.Stage,
                st.RemotePath,
                new DateTime(Volatile.Read(ref st.StageStartTicks), DateTimeKind.Utc),
                new DateTime(Volatile.Read(ref st.LastActivityTicks), DateTimeKind.Utc),
                new DateTime(Volatile.Read(ref st.LastDataProgressTicks), DateTimeKind.Utc)));
        }
        return list;
    }
}


/// <summary>
/// v2.7.33 (P2-04): StandardSafe におけるサーバーの安全な直接置換リネーム能力 (RNFR temp -> RNTO main) の状態。
/// 一時通信障害では能力状態を ConfirmedUnsupported へ誤遷移させない。
/// </summary>
public enum DirectOverwriteRenameCapabilityState
{
    Unknown = 0,
    ConfirmedSupported = 1,
    ConfirmedUnsupported = 2
}

/// <summary>
/// v2.7.33 (P2-04): サーバー／接続セッション単位で直接置換能力を Single-Flight で 1 回だけ判定し共有するキャッシュ。
/// 利用者ファイルではなく管理用一時ファイルペアでのみ能力確認を行い、一時通信障害では未確認 (Unknown) を維持する。
/// </summary>
public sealed class DirectOverwriteCapabilityCache
{
    private readonly record struct CapabilityEntry(
        DirectOverwriteRenameCapabilityState State,
        long ConnectionGeneration,
        DateTime ExpiresAtUtc);

    private readonly ConcurrentDictionary<string, CapabilityEntry> _states = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<DirectOverwriteRenameCapabilityState>> _inFlight = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _unknownCooldown;

    public DirectOverwriteCapabilityCache(
        TimeSpan? unknownCooldown = null,
        Func<DateTime>? utcNowProvider = null)
    {
        _unknownCooldown = unknownCooldown ?? TimeSpan.FromSeconds(30);
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    private static string BuildKey(string siteKey, long connectionGeneration)
        => $"{siteKey}|gen:{connectionGeneration}";

    public DirectOverwriteRenameCapabilityState GetState(string siteKey, long connectionGeneration = 0)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return DirectOverwriteRenameCapabilityState.Unknown;
        if (_states.TryGetValue(BuildKey(siteKey, connectionGeneration), out var entry))
        {
            if (entry.State != DirectOverwriteRenameCapabilityState.Unknown)
                return entry.State;
        }
        return DirectOverwriteRenameCapabilityState.Unknown;
    }

    public bool IsInUnknownCooldown(string siteKey, long connectionGeneration = 0)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return false;
        if (_states.TryGetValue(BuildKey(siteKey, connectionGeneration), out var entry))
        {
            return entry.State == DirectOverwriteRenameCapabilityState.Unknown && _utcNow() < entry.ExpiresAtUtc;
        }
        return false;
    }

    public void SetState(string siteKey, DirectOverwriteRenameCapabilityState state, long connectionGeneration = 0)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return;
        string key = BuildKey(siteKey, connectionGeneration);
        DateTime exp = state == DirectOverwriteRenameCapabilityState.Unknown
            ? _utcNow() + _unknownCooldown
            : DateTime.MaxValue;
        _states[key] = new CapabilityEntry(state, connectionGeneration, exp);
    }

    public void ClearSite(string siteKey)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return;
        string prefix = siteKey + "|gen:";
        foreach (string k in _states.Keys.ToList())
        {
            if (k.StartsWith(prefix, StringComparison.Ordinal))
                _states.TryRemove(k, out _);
        }
    }

    /// <summary>
    /// v2.7.33 (P2-02): Single-Flight で 1 回のプローブ結果を ConfirmedSupported / ConfirmedUnsupported / Unknown
    /// のいずれであっても待機中ワーカー全員で共有し、Unknown 時はクールダウン期間を設けて反復プローブを防止する。
    /// 接続世代 (connectionGeneration) が変わると自動的に再判定される。認証／セキュリティ例外は握りつぶさず伝播する。
    /// </summary>
    public async Task<DirectOverwriteRenameCapabilityState> GetOrProbeOnceAsync(
        string siteKey,
        Func<CancellationToken, Task<DirectOverwriteRenameCapabilityState>> probeManagedTempPairAsync,
        CancellationToken ct,
        long connectionGeneration = 0,
        Func<Exception, bool>? shouldRethrowFatalException = null)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return DirectOverwriteRenameCapabilityState.Unknown;
        string key = BuildKey(siteKey, connectionGeneration);

        if (_states.TryGetValue(key, out var cached))
        {
            if (cached.State != DirectOverwriteRenameCapabilityState.Unknown)
                return cached.State;
            if (_utcNow() < cached.ExpiresAtUtc)
                return DirectOverwriteRenameCapabilityState.Unknown;
        }

        var tcs = new TaskCompletionSource<DirectOverwriteRenameCapabilityState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var existingTask = _inFlight.GetOrAdd(key, tcs.Task);
        if (!ReferenceEquals(existingTask, tcs.Task))
        {
            // 他のワーカーが同一サイト・同一接続世代でプローブ実行中 -> 結果を共有（Unknown含む）
            return await existingTask.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            DirectOverwriteRenameCapabilityState probed;
            try
            {
                probed = await probeManagedTempPairAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                throw;
            }
            catch (Exception ex)
            {
                if (shouldRethrowFatalException?.Invoke(ex) == true)
                {
                    tcs.TrySetException(ex);
                    throw;
                }
                probed = DirectOverwriteRenameCapabilityState.Unknown;
            }

            SetState(siteKey, probed, connectionGeneration);
            tcs.TrySetResult(probed);
            return probed;
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, Task<DirectOverwriteRenameCapabilityState>>(key, tcs.Task));
        }
    }
}

/// <summary>
/// v2.7.33 (P2-02): 非協調的キャンセルにより切り離された旧通信タスクがまだバックグラウンドで完了待ちの間、
/// 同一リモートパスへの重複変更操作を排他遮断しつつ、他の非競合パスの転送を妨げないガード。
/// </summary>
public sealed class InFlightPathOperationGuard
{
    private readonly ConcurrentDictionary<string, Task> _abandonedByScopedPath = new(StringComparer.Ordinal);

    /// <summary>
    /// v2.7.33 (N3): リモート資源識別子 (BuildResourceKey) と正規リモートパス (ToCanonicalRemotePath) を
    /// 結合した一意キーを生成し、別サーバーの同名パスを誤って保留することを防止しつつ、
    /// 同一資源への再接続・別エンジン間では未完了操作の保護を一貫維持する。
    /// </summary>
    public static string BuildScopedKey(string? resourceKey, string? canonicalRemotePath)
    {
        string pathPart = (canonicalRemotePath ?? "").Trim();
        if (string.IsNullOrWhiteSpace(pathPart)) return "";
        string resPart = (resourceKey ?? "").Trim();
        return string.IsNullOrEmpty(resPart) ? pathPart : $"{resPart}\n{pathPart}";
    }

    public bool IsPathQuarantined(string? canonicalRemotePath)
        => IsPathQuarantined(resourceKey: null, canonicalRemotePath);

    public bool IsPathQuarantined(string? resourceKey, string? canonicalRemotePath)
    {
        string key = BuildScopedKey(resourceKey, canonicalRemotePath);
        if (string.IsNullOrEmpty(key)) return false;
        if (_abandonedByScopedPath.TryGetValue(key, out var t))
        {
            if (t.IsCompleted)
            {
                _abandonedByScopedPath.TryRemove(new KeyValuePair<string, Task>(key, t));
                return false;
            }
            return true;
        }
        return false;
    }

    public int ActiveQuarantinedPathCount
    {
        get
        {
            int c = 0;
            foreach (var kv in _abandonedByScopedPath)
            {
                if (!kv.Value.IsCompleted) c++;
            }
            return c;
        }
    }

    public void RegisterAbandonedPathOperation(string canonicalRemotePath, Task pendingOperation)
        => RegisterAbandonedPathOperation(resourceKey: null, canonicalRemotePath, pendingOperation);

    public void RegisterAbandonedPathOperation(string? resourceKey, string canonicalRemotePath, Task pendingOperation)
    {
        string key = BuildScopedKey(resourceKey, canonicalRemotePath);
        if (string.IsNullOrEmpty(key) || pendingOperation == null || pendingOperation.IsCompleted) return;
        _abandonedByScopedPath[key] = pendingOperation;
        _ = CleanupWhenCompletedAsync(key, pendingOperation);
    }

    private async Task CleanupWhenCompletedAsync(string scopedKey, Task pendingOperation)
    {
        try { await pendingOperation.ConfigureAwait(false); } catch { }
        _abandonedByScopedPath.TryRemove(new KeyValuePair<string, Task>(scopedKey, pendingOperation));
    }
}

/// <summary>
/// v2.7.33 (P2-02): 通信ライブラリが CancellationToken に応答しない場合でも、
/// 工程全体タイムアウト予算を超過した時点で確実にワーカーを解放し、実際の未完了タスク (PendingTask) を返す実行ヘルパー。
/// </summary>
public static class BoundedStageTimeoutExecutor
{
    public readonly record struct BoundedExecutionResult<T>(
        bool Completed,
        bool TimedOutNonCooperatively,
        T? Value,
        Exception? Exception,
        Task PendingTask);

    public static async Task<BoundedExecutionResult<T>> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> operationFactory,
        TimeSpan? stageTimeout,
        CancellationToken userCt,
        Action<Task>? onAbandonedPendingTask = null)
    {
        if (!stageTimeout.HasValue || stageTimeout.Value <= TimeSpan.Zero)
        {
            var directTask = operationFactory(userCt);
            T val = await directTask.ConfigureAwait(false);
            return new BoundedExecutionResult<T>(true, false, val, null, directTask);
        }

        using var stageCts = CancellationTokenSource.CreateLinkedTokenSource(userCt);
        stageCts.CancelAfter(stageTimeout.Value);
        Task<T> opTask;
        try
        {
            opTask = operationFactory(stageCts.Token);
        }
        catch (OperationCanceledException) when (userCt.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception syncEx)
        {
            return new BoundedExecutionResult<T>(false, false, default, syncEx, Task.CompletedTask);
        }

        // 協調キャンセルの完了を少し待つ猶予 (+150ms) を含めて強制タイムアウト監視
        TimeSpan hardDeadline = stageTimeout.Value + TimeSpan.FromMilliseconds(150);
        Task delayTask = Task.Delay(hardDeadline, userCt);
        Task winner = await Task.WhenAny(opTask, delayTask).ConfigureAwait(false);

        if (ReferenceEquals(winner, opTask))
        {
            try
            {
                T val = await opTask.ConfigureAwait(false);
                return new BoundedExecutionResult<T>(true, false, val, null, opTask);
            }
            catch (OperationCanceledException) when (userCt.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new BoundedExecutionResult<T>(false, false, default, ex, opTask);
            }
        }

        // v2.7.33 (F2): ユーザー取消時でも未完了（非協調）タスクが残る場合は、
        // 短い協調猶予 (50ms) の後に必ず未観測例外保護 + onAbandonedPendingTask による所有移管を
        // ThrowIfCancellationRequested() より先に完了させ、同じ client への後続清掃 API 呼出を完全遮断する。
        if (userCt.IsCancellationRequested)
        {
            if (!opTask.IsCompleted)
            {
                await Task.WhenAny(opTask, Task.Delay(50)).ConfigureAwait(false);
            }
            if (opTask.IsCompleted)
            {
                try
                {
                    _ = await opTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    userCt.ThrowIfCancellationRequested();
                }
                userCt.ThrowIfCancellationRequested();
            }
            _ = opTask.ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            try { onAbandonedPendingTask?.Invoke(opTask); } catch { }
            userCt.ThrowIfCancellationRequested();
        }

        // 非協調タスクがまだ実行中: 観測されない例外クラッシュを防ぎつつ実タスクを返して隔離へ渡す
        _ = opTask.ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        try { onAbandonedPendingTask?.Invoke(opTask); } catch { }
        return new BoundedExecutionResult<T>(
            Completed: false,
            TimedOutNonCooperatively: true,
            Value: default,
            Exception: new TimeoutException($"工程が上限時間 ({stageTimeout.Value.TotalSeconds:0.0}s) 内に応答しなかったため接続を隔離しました。"),
            PendingTask: opTask);
    }
}

/// <summary>
/// v2.7.33 (R7 / T24): GUI ログキューの各項目に投入時刻を付与し、最古未表示ログの実滞留時間を
/// バッチ単位で正確に計測する本番トラッカー（未計測 null と実測 0 秒を厳密区別）。
/// </summary>
public sealed class UiLogFlushLagTracker
{
    private readonly ConcurrentQueue<(long EnqueuedUtcTicks, string Text)> _queue = new();
    private readonly Func<DateTime> _utcNow;
    private long _lastEnqueueUtcTicks;
    private long _lastFlushUtcTicks;
    private long _maxLagTicks;
    private int _measured;

    public UiLogFlushLagTracker(Func<DateTime>? utcNowProvider = null)
    {
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    public bool IsEmpty => _queue.IsEmpty;
    public int Count => _queue.Count;
    public TimeSpan MaxObservedLag => TimeSpan.FromTicks(Volatile.Read(ref _maxLagTicks));
    public bool IsMeasured => Volatile.Read(ref _measured) != 0;

    public void ResetBatch()
    {
        Interlocked.Exchange(ref _maxLagTicks, 0);
        Interlocked.Exchange(ref _measured, 0);
    }

    public void Enqueue(string formattedLine)
    {
        long nowTicks = _utcNow().Ticks;
        Interlocked.Exchange(ref _lastEnqueueUtcTicks, nowTicks);
        _queue.Enqueue((nowTicks, formattedLine));
    }

    public int Drain(int maxItems, Action<string> appendLine)
    {
        if (_queue.IsEmpty) return 0;
        long nowTicks = _utcNow().Ticks;
        Interlocked.Exchange(ref _lastFlushUtcTicks, nowTicks);
        int drained = 0;
        while ((maxItems <= 0 || drained < maxItems) && _queue.TryDequeue(out var item))
        {
            RecordItemLag(nowTicks - item.EnqueuedUtcTicks);
            appendLine(item.Text);
            drained++;
        }
        return drained;
    }

    public TimeSpan? CaptureMaxFlushLag()
    {
        long nowTicks = _utcNow().Ticks;
        if (_queue.TryPeek(out var oldest))
        {
            RecordItemLag(nowTicks - oldest.EnqueuedUtcTicks);
        }
        return Volatile.Read(ref _measured) != 0
            ? TimeSpan.FromTicks(Volatile.Read(ref _maxLagTicks))
            : null;
    }

    private void RecordItemLag(long lagTicks)
    {
        if (lagTicks < 0) lagTicks = 0;
        Interlocked.Exchange(ref _measured, 1);
        long prevMax;
        while (lagTicks > (prevMax = Volatile.Read(ref _maxLagTicks)))
        {
            if (Interlocked.CompareExchange(ref _maxLagTicks, lagTicks, prevMax) == prevMax) break;
        }
    }
}


/// <summary>
/// v2.7.33 (N4 / N5): 直接置換能力プローブで作成した管理用一時ファイル (._ftpdx_cap_*.ftpdxtmp) の
/// 永続回収チケット。
/// ・PathFormatVersion == 2 (CanonicalPathFormatVersion): RemotePath は ToCanonicalRemotePath() による正規パス。
/// ・PathFormatVersion == 0 (旧 v2.7.16〜v2.7.33 形式): RemotePath は当時の仮想パスとして識別し安全移行する。
/// </summary>
public sealed record CapabilityProbeCleanupTicket(
    string Id,
    string SiteKey,
    string RemotePath,
    string OperationId,
    string CreatedAtUtc,
    int AttemptCount = 0,
    string NextRetryAfterUtc = "",
    bool HeldDirectoryConflict = false,
    int PathFormatVersion = 0)
{
    public const int LegacyVirtualPathFormatVersion = 0;
    public const int CanonicalPathFormatVersion = 2;
}

public static class CapabilityProbeCleanupStore
{
    /// <summary>
    /// v2.7.33 (N5): 永続台帳は未回収チケットを件数超過で絶対に破棄しない。
    /// 1 回の回収パスでの実行件数上限（前景ブロック防止）と、新規任意プローブの開始ゲート上限のみを分離定義する。
    /// </summary>
    public const int MaxTicketsPerDrainPass = 32;
    public const int MaxPendingTicketsPerSiteForNewProbe = 256;
    private const string DefaultCrossProcessMutexName = @"Local\FTPDX.CapabilityProbeCleanupStore.Lock";
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    internal static string? DirectoryOverride { get; set; }

    private static string EffectiveDirectory => string.IsNullOrWhiteSpace(DirectoryOverride)
        ? PlatformServices.AppDataPaths.GetAppDataDirectory()
        : DirectoryOverride!;

    public static string FilePath => Path.Combine(EffectiveDirectory, "capability_probe_cleanup_tickets.json");

    public static bool IsValidCapabilityProbeTempPath(string? remotePath)
    {
        if (string.IsNullOrWhiteSpace(remotePath)) return false;
        int slash = remotePath.LastIndexOf('/');
        string leaf = slash >= 0 ? remotePath[(slash + 1)..] : remotePath;
        return leaf.StartsWith("._ftpdx_cap_", StringComparison.Ordinal) &&
               leaf.EndsWith(".ftpdxtmp", StringComparison.OrdinalIgnoreCase);
    }

    private static T ExecuteWithCrossProcessLock<T>(Func<T> action)
    {
        string dir = EffectiveDirectory;
        string mutexName = string.IsNullOrWhiteSpace(DirectoryOverride)
            ? DefaultCrossProcessMutexName
            : $"Local\\FTPDX.CapCleanup.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dir))).ToLowerInvariant()[..12]}";
        lock (Sync)
        {
            return PlatformServices.CrossProcessLock.ExecuteWithLock(
                mutexName,
                dir,
                TimeSpan.FromSeconds(5),
                "能力プローブ回収台帳のプロセス間ロックを取得できませんでした。",
                action);
        }
    }

    private static bool TryLoadStrictUnlocked(out List<CapabilityProbeCleanupTicket> tickets, out string error)
    {
        tickets = new List<CapabilityProbeCleanupTicket>();
        error = "";
        if (!File.Exists(FilePath))
        {
            return true;
        }
        try
        {
            string json = File.ReadAllText(FilePath, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<CapabilityProbeCleanupTicket>>(json, JsonOpts);
            if (list == null)
            {
                error = "能力プローブ回収台帳の JSON 内容が空または null です。";
                return false;
            }
            tickets = list;
            return true;
        }
        catch (Exception ex)
        {
            // v2.7.33 (N5): 読込／JSON 解析失敗を「空の正常一覧」と誤認せず fail-closed で既存ファイルを保全する！
            error = ex.Message;
            return false;
        }
    }

    private static bool TrySaveStrictUnlocked(List<CapabilityProbeCleanupTicket> tickets, out string error)
    {
        error = "";
        string tmp = "";
        try
        {
            Directory.CreateDirectory(EffectiveDirectory);
            tmp = FilePath + $".{Guid.NewGuid():N}.tmp";
            byte[] payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(tickets, JsonOpts));
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(payload, 0, payload.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, FilePath, overwrite: true);
            tmp = "";
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            if (!string.IsNullOrEmpty(tmp))
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
            return false;
        }
    }

    /// <summary>
    /// v2.7.33 (N5): プロセス間排他・フェイルクローズ・無欠損で回収チケットを永続登録する。
    /// 読込失敗・JSON 破損・書込失敗時は false を返し、既存台帳を上書きせず、未記録プローブ開始を抑止する。
    /// </summary>
    public static bool TryRegisterTicket(
        string siteKey,
        string remotePath,
        string operationId,
        out CapabilityProbeCleanupTicket? registeredTicket,
        out string error,
        int pathFormatVersion = CapabilityProbeCleanupTicket.CanonicalPathFormatVersion,
        bool enforceNewProbeSiteCap = false)
    {
        registeredTicket = null;
        error = "";
        if (string.IsNullOrWhiteSpace(siteKey) || !IsValidCapabilityProbeTempPath(remotePath))
        {
            error = "サイトキーまたは能力プローブ一時ファイルパスが不正です。";
            return false;
        }

        try
        {
            string localErr = "";
            CapabilityProbeCleanupTicket? localTicket = null;
            bool ok = ExecuteWithCrossProcessLock(() =>
            {
                if (!TryLoadStrictUnlocked(out var list, out localErr))
                {
                    return false;
                }
                var existing = list.FirstOrDefault(t =>
                    string.Equals(t.SiteKey, siteKey, StringComparison.Ordinal) &&
                    string.Equals(t.RemotePath, remotePath, StringComparison.Ordinal));
                if (existing != null)
                {
                    localTicket = existing;
                    return true;
                }
                if (enforceNewProbeSiteCap)
                {
                    int sitePending = list.Count(t => string.Equals(t.SiteKey, siteKey, StringComparison.Ordinal));
                    if (sitePending >= MaxPendingTicketsPerSiteForNewProbe)
                    {
                        localErr = $"未回収チケットが上限 ({MaxPendingTicketsPerSiteForNewProbe}) に達しているため新規任意プローブを控えます。";
                        return false;
                    }
                }
                var ticket = new CapabilityProbeCleanupTicket(
                    Id: Guid.NewGuid().ToString("N"),
                    SiteKey: siteKey,
                    RemotePath: remotePath,
                    OperationId: operationId ?? "",
                    CreatedAtUtc: DateTime.UtcNow.ToString("O"),
                    PathFormatVersion: pathFormatVersion);
                list.Add(ticket);
                if (!TrySaveStrictUnlocked(list, out localErr))
                {
                    return false;
                }
                localTicket = ticket;
                return true;
            });
            registeredTicket = localTicket;
            error = localErr;
            return ok;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static CapabilityProbeCleanupTicket RegisterTicket(
        string siteKey,
        string remotePath,
        string operationId,
        int pathFormatVersion = CapabilityProbeCleanupTicket.CanonicalPathFormatVersion)
    {
        if (TryRegisterTicket(siteKey, remotePath, operationId, out var ticket, out _, pathFormatVersion) && ticket != null)
        {
            return ticket;
        }
        return new CapabilityProbeCleanupTicket(
            Id: Guid.NewGuid().ToString("N"),
            SiteKey: siteKey ?? "",
            RemotePath: remotePath ?? "",
            OperationId: operationId ?? "",
            CreatedAtUtc: DateTime.UtcNow.ToString("O"),
            PathFormatVersion: pathFormatVersion);
    }

    public static bool TryMigrateTicketPathToCanonical(string siteKey, string legacyPath, string canonicalPath, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(siteKey) || string.IsNullOrWhiteSpace(legacyPath) || !IsValidCapabilityProbeTempPath(canonicalPath))
            return false;
        try
        {
            string localErr = "";
            bool ok = ExecuteWithCrossProcessLock(() =>
            {
                if (!TryLoadStrictUnlocked(out var list, out localErr)) return false;
                int idx = list.FindIndex(t =>
                    string.Equals(t.SiteKey, siteKey, StringComparison.Ordinal) &&
                    string.Equals(t.RemotePath, legacyPath, StringComparison.Ordinal) &&
                    t.PathFormatVersion < CapabilityProbeCleanupTicket.CanonicalPathFormatVersion);
                if (idx < 0) return true;
                var cur = list[idx];
                bool dupCanonicalExists = false;
                for (int i = 0; i < list.Count; i++)
                {
                    if (i == idx) continue;
                    var t = list[i];
                    if (string.Equals(t.SiteKey, siteKey, StringComparison.Ordinal) &&
                        string.Equals(t.RemotePath, canonicalPath, StringComparison.Ordinal) &&
                        t.PathFormatVersion >= CapabilityProbeCleanupTicket.CanonicalPathFormatVersion)
                    {
                        dupCanonicalExists = true;
                        break;
                    }
                }
                if (dupCanonicalExists)
                {
                    list.RemoveAt(idx);
                }
                else
                {
                    list[idx] = cur with
                    {
                        RemotePath = canonicalPath,
                        PathFormatVersion = CapabilityProbeCleanupTicket.CanonicalPathFormatVersion
                    };
                }
                return TrySaveStrictUnlocked(list, out localErr);
            });
            error = localErr;
            return ok;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool RemoveTicket(string siteKey, string remotePath)
    {
        if (string.IsNullOrWhiteSpace(siteKey) || string.IsNullOrWhiteSpace(remotePath)) return false;
        try
        {
            return ExecuteWithCrossProcessLock(() =>
            {
                if (!TryLoadStrictUnlocked(out var list, out _)) return false;
                int removed = list.RemoveAll(t =>
                    string.Equals(t.SiteKey, siteKey, StringComparison.Ordinal) &&
                    string.Equals(t.RemotePath, remotePath, StringComparison.Ordinal));
                if (removed <= 0) return true;
                return TrySaveStrictUnlocked(list, out _);
            });
        }
        catch
        {
            return false;
        }
    }

    public static bool RecordRetryBackoff(string siteKey, string remotePath, bool heldDirectoryConflict = false, DateTime? nextRetryUtc = null)
    {
        if (string.IsNullOrWhiteSpace(siteKey) || string.IsNullOrWhiteSpace(remotePath)) return false;
        try
        {
            return ExecuteWithCrossProcessLock(() =>
            {
                if (!TryLoadStrictUnlocked(out var list, out _)) return false;
                int idx = list.FindIndex(t =>
                    string.Equals(t.SiteKey, siteKey, StringComparison.Ordinal) &&
                    string.Equals(t.RemotePath, remotePath, StringComparison.Ordinal));
                if (idx < 0) return false;
                var cur = list[idx];
                int nextAttempts = cur.AttemptCount + 1;
                int backoffSec = Math.Min(300, 5 * (1 << Math.Min(5, nextAttempts - 1)));
                DateTime due = nextRetryUtc ?? DateTime.UtcNow.AddSeconds(backoffSec);
                list[idx] = cur with
                {
                    AttemptCount = nextAttempts,
                    NextRetryAfterUtc = due.ToString("O"),
                    HeldDirectoryConflict = cur.HeldDirectoryConflict || heldDirectoryConflict
                };
                return TrySaveStrictUnlocked(list, out _);
            });
        }
        catch
        {
            return false;
        }
    }

    public static bool TryLoadForSite(string siteKey, out IReadOnlyList<CapabilityProbeCleanupTicket> tickets, out string error)
    {
        tickets = Array.Empty<CapabilityProbeCleanupTicket>();
        error = "";
        if (string.IsNullOrWhiteSpace(siteKey)) return true;
        try
        {
            string localErr = "";
            List<CapabilityProbeCleanupTicket> filtered = new();
            bool ok = ExecuteWithCrossProcessLock(() =>
            {
                if (!TryLoadStrictUnlocked(out var list, out localErr)) return false;
                filtered = list.Where(t => string.Equals(t.SiteKey, siteKey, StringComparison.Ordinal)).ToList();
                return true;
            });
            tickets = filtered;
            error = localErr;
            return ok;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static IReadOnlyList<CapabilityProbeCleanupTicket> LoadForSite(string siteKey)
        => TryLoadForSite(siteKey, out var tickets, out _) ? tickets : Array.Empty<CapabilityProbeCleanupTicket>();

    public static void ClearAllForTest()
    {
        try
        {
            ExecuteWithCrossProcessLock(() =>
            {
                try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
                return true;
            });
        }
        catch
        {
            try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
        }
    }
}
