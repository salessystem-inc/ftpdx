using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace FTPDX;

/// <summary>
/// v2.6.7 (§10): ブックマーク単位で設定可能なアップロード転送方式。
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
/// v2.6.7 (§6): 接続時および再アップロード時の復旧候補優先度。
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
    bool IsCompleted);

/// <summary>
/// v2.6.7 (§11): 実機障害の原因切り分け（サーバー・通信経路・接続管理・内部タイムアウト・復旧競合）に必要な構造化診断スナップショット。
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
    int BackgroundRecoveredCount)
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
        BackgroundRecoveredCount > 0 ||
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
        string directNote = DirectOverwriteFiles > 0 ? $" / DirectOverwrite={DirectOverwriteFiles:N0}" : "";
        string bgNote = BackgroundRecoveredCount > 0 ? $" / BgRecovered={BackgroundRecoveredCount:N0}" : "";
        return $"Auto-Recovery 3.0 ({AppVersion}/{Protocol})：再開={ResumedTransfersAfterRecovery:N0} / 実競合停止={ActualConflictStops:N0} / 一時停止={TransientStops:N0} / 過去保留停止={PriorHoldStops:N0} / 未処理候補={RemainingPendingCandidates:N0} / 復旧追加接続={RecoveryExtraConnections:N0} (最大転送並列={PeakActiveTransferWorkers}) / 確認コマンド={TotalVerificationProbeCommands:N0} ({TotalVerificationSeconds:0.00}s) / 復旧待機={TotalRecoveryWaitSeconds:0.00}s{directNote}{bgNote} / FTP応答=[{codes}] / 例外=[{exTypes}] / 工程=[{stages}]";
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
        backgroundRecoveredCount = BackgroundRecoveredCount
    };
}

/// <summary>
/// v2.6.7 (§11): スレッドセーフな Auto-Recovery 3.0 セッション診断コレクタ。
/// </summary>
public sealed class AutoRecovery3SessionDiagnostics
{
    public const string CurrentAppVersion = "2.6.7";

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
    private int _backgroundRecoveredCount;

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
        BackgroundRecoveredCount: Volatile.Read(ref _backgroundRecoveredCount));
}

/// <summary>
/// v2.6.7 (Auto-Recovery 3.0): 復旧優先度分類・Standard モードの一時障害復元許可判定・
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
    /// v2.6.7 (§5): Standard モードにおいて、過去の一時通信障害 (TransientUnknown) 由来で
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
    /// v2.6.7 (§10): 任意の直接上書きモード (DirectOverwriteFast) をこのファイル転送へ適用してよいか厳格判定する。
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
}
