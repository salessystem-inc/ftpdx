using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace FTPDX;

/// <summary>
/// v2.6.17 (§10): ブックマーク単位で設定可能なアップロード転送方式。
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
/// v2.6.17 (§6): 接続時および再アップロード時の復旧候補優先度。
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
    int PreservationProtectedCount = 0)
{
    /// <summary>未解決総件数 (自動再検証可能 + 手動確認待ち + 他プロセス処理中 + 保全保護中)</summary>
    public int TotalUnresolvedCount => RemainingCount;
}

/// <summary>
/// v2.6.17 (§11): 実機障害の原因切り分け（サーバー・通信経路・接続管理・内部タイムアウト・復旧競合）に必要な構造化診断スナップショット。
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
    int DirectOverwriteUnverifiedSizeFiles = 0)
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
        directOverwriteUnverifiedSizeFiles = DirectOverwriteUnverifiedSizeFiles,
        backgroundRecoveredCount = BackgroundRecoveredCount
    };
}

/// <summary>
/// v2.6.17 (§11): スレッドセーフな Auto-Recovery 3.0 セッション診断コレクタ。
/// </summary>
public sealed class AutoRecovery3SessionDiagnostics
{
    public const string CurrentAppVersion = "2.6.17";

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
        DirectOverwriteUnverifiedSizeFiles: Volatile.Read(ref _directOverwriteUnverifiedSizeFiles));
}

/// <summary>
/// v2.6.17 (Auto-Recovery 3.0): 復旧優先度分類・Standard モードの一時障害復元許可判定・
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
    /// v2.6.17 (§5): Standard モードにおいて、過去の一時通信障害 (TransientUnknown) 由来で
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
    /// v2.6.17 (§10): 任意の直接上書きモード (DirectOverwriteFast) をこのファイル転送へ適用してよいか厳格判定する。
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
    /// v2.6.17 (P1-01): グローバル復旧モードとブックマーク単位の転送モードから実効復旧モードを一元決定する。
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
/// v2.6.17 (P2-02): 復旧バッチにおける各ジャーナルエントリ単位の処理結果分類。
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
/// v2.6.17 (P2-02): 復旧バッチの正確なエントリ単位集計結果。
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
    int PreservationProtectedCount = 0)
{
    public int TotalStillPending =>
        TransientReverifyPendingCount +
        TimedOutUnprocessedCount +
        DeferredLowPriorityCount +
        ConnectFailedUnprocessedCount;

    /// <summary>
    /// v2.6.17 (P2-04): 接続先スコープ内の全未解決エントリ母集団（内訳合計と常に完全一致する唯一の基準）。
    /// </summary>
    public int TotalPendingEntries =>
        AutoResolvedCount +
        ManualReviewCount +
        TransientReverifyPendingCount +
        InProgressOtherProcessCount +
        TimedOutUnprocessedCount +
        DeferredLowPriorityCount +
        ConnectFailedUnprocessedCount +
        PreservationProtectedCount;

    /// <summary>
    /// v2.6.17 (P2-03): 未解決総件数 (自動再検証可能 + 手動確認待ち + 他プロセス処理中 + 保全保護中)。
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
            PreservationProtectedCount: PreservationProtectedCount);
}

/// <summary>
/// v2.6.17 (P2-01): バックグラウンド接続復旧とアクティブ転送（通常アップロード・プレビュー転送・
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

    public IDisposable RegisterActiveTransferBatch(IEnumerable<string> remotePaths)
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
        return new TransferBatchScope(this, normalized);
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

    private void ReleaseTransferBatch(List<string> paths)
    {
        foreach (string p in paths)
        {
            _activeTransferPaths.AddOrUpdate(p, 0, (_, v) => Math.Max(0, v - 1));
            if (_activeTransferPaths.TryGetValue(p, out int cur) && cur <= 0)
            {
                _activeTransferPaths.TryRemove(new KeyValuePair<string, int>(p, 0));
            }
        }
        if (Interlocked.Decrement(ref _activeTransferBatchCount) == 0)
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

    private sealed class TransferBatchScope : IDisposable
    {
        private readonly AutoRecovery3BackgroundCoordinator _owner;
        private readonly List<string> _paths;
        private int _disposed;
        public TransferBatchScope(AutoRecovery3BackgroundCoordinator owner, List<string> paths) { _owner = owner; _paths = paths; }
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) _owner.ReleaseTransferBatch(_paths); }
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
