using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace FTPDX;

public enum TransferPhaseKind
{
    LocalScan = 0,
    RemoteScan = 1,
    ParentPreScan = 2,
    JobBuild = 3,
    PreUploadBackup = 4,
    UpfrontMkdir = 5,
    ServerConnect = 6,
    FileTransfer = 7,
    CommitAndSwap = 8,
    BackupReconciliation = 9,
    ResultSave = 10
}

public enum FileSizeBucket
{
    Small = 0,   // < 64 KB
    Medium = 1,  // 64 KB .. < 1 MB
    Large = 2,   // 1 MB .. < 64 MB
    Huge = 3     // >= 64 MB
}

public enum AutoTurboPhaseState
{
    Manual = 0,
    Measuring = 1,
    RampingUp = 2,
    Optimized = 3,
    BackingOff = 4,
    Throttled = 5
}

public enum AutoTurboSpeedAction
{
    None = 0,
    RampUp = 1,
    StepDownToBest = 2,
    LockOptimal = 3,
    ProbeDown = 4
}

/// <summary>
/// P2-07 (v1.6.4): ベンチマークにおける「ジョブ完走」と「コンテンツ整合性検証」を明確に区別する状態。
/// </summary>
public enum BenchmarkIntegrityStatus
{
    NotVerified = 0,
    Verified = 1,
    Failed = 2
}

/// <summary>
/// P2-05 (v1.6.4): 転送セッション全体で共有する単一の開始時刻 (UTC) および単調増加クロック。
/// 探索・事前確認・バックアップ・転送・検証のすべてを通じて開始・終了日時と総所要時間のズレを根絶する。
/// </summary>
public sealed class TransferSessionClock
{
    private readonly Func<TimeSpan> _elapsedProvider;

    public DateTime StartedAtUtc { get; }
    public TimeSpan Elapsed => _elapsedProvider();
    public DateTime CurrentUtc => StartedAtUtc + Elapsed;

    public TransferSessionClock(DateTime? startedAtUtc = null, Func<TimeSpan>? elapsedProvider = null)
    {
        StartedAtUtc = startedAtUtc ?? DateTime.UtcNow;
        if (elapsedProvider != null)
        {
            _elapsedProvider = elapsedProvider;
        }
        else
        {
            var sw = Stopwatch.StartNew();
            _elapsedProvider = () => sw.Elapsed;
        }
    }
}

/// <summary>
/// P2-01 &amp; P2-02 (v1.6.4): 単一ロック内で原子的スナップショット＆次区間切替を行った不変の性能計測区間データ。
/// 時間・バイト数・完了件数・ファイルサイズ構成・時間加重平均の実処理ワーカー数が完全に同一境界で一致する。
/// </summary>
public sealed record AtomicPerformanceWindowSnapshot(
    double StartElapsedSec,
    double EndElapsedSec,
    double DurationSec,
    long StartBytes,
    long EndBytes,
    long DeltaBytes,
    int StartCompletedFiles,
    int EndCompletedFiles,
    int DeltaFiles,
    FileSizeBucket DominantBucket,
    int CurrentProcessingWorkers,
    int MinProcessingWorkers,
    int MaxProcessingWorkers,
    double TimeWeightedAverageProcessingWorkers,
    int CompletedFilesInWindow,
    int InFlightJobCount,
    long StartCompressionEpoch = 0,
    long EndCompressionEpoch = 0,
    bool HasConsistentWorkerHistory = true,
    bool HasRetryOrRollbackInWindow = false)
{
    public bool HasConsistentCompressionEpoch => StartCompressionEpoch == EndCompressionEpoch;
}

public sealed record AutoTurboSpeedDecision(
    AutoTurboSpeedAction Action,
    int TargetWorkers,
    AutoTurboPhaseState PhaseState,
    double WindowMBps,
    double WindowFilesPerSec,
    double? DeltaPercent,
    string? LogMessage,
    bool IsDetailedLogOnly = false,
    bool WindowConsumed = false);

public sealed record ThroughputAdjustmentProposal(
    AutoTurboSpeedAction Action,
    int ProposedTargetWorkers,
    AutoTurboPhaseState ProposedPhaseState,
    double WindowMBps,
    double WindowFilesPerSec,
    double? DeltaPercent,
    string? LogMessage,
    bool IsDetailedLogOnly,
    bool WindowConsumed,
    double EvaluationElapsedSec,
    bool RequiresLimitChange,
    bool CommitStateChangeOnApproval,
    bool UpdateBaselineOnCommit,
    double CandidateBaselineMBps,
    double CandidateBaselineFilesPerSec,
    FileSizeBucket CandidateBaselineBucket,
    bool UpdateBestOnCommit,
    int? CandidateBestWorkers,
    double CandidateBestScore,
    double CandidateBestMBps,
    double CandidateBestFilesPerSec,
    FileSizeBucket CandidateBestBucket,
    bool NextIsProbingDown,
    int NextPreDownProbeWorkers,
    double NextPreDownProbeScore,
    double NextPreDownProbeMBps,
    double NextPreDownProbeFilesPerSec,
    int NextConsecutiveDegradations,
    bool UpdateLastChangeElapsedOnCommit,
    int? ReplaceConfirmedSampleWorkers = null,
    double ReplaceConfirmedSampleMBps = 0,
    double ReplaceConfirmedSampleFilesPerSec = 0,
    FileSizeBucket ReplaceConfirmedSampleBucket = FileSizeBucket.Small,
    bool WindowWasSustained = true,
    long CompressionEpochAtProposal = 0,
    long SafetyEpochAtProposal = -1,
    int? CandidateSampleWorkers = null,
    double CandidateSampleMBps = 0,
    double CandidateSampleFilesPerSec = 0,
    FileSizeBucket CandidateSampleBucket = FileSizeBucket.Small,
    int CandidateSampleWindowCount = 0);

public sealed record PerformanceWindowObservation(
    FileSizeBucket DominantBucket,
    int MinActiveWorkers,
    double AverageActiveWorkers,
    int ActiveSampleCount,
    int CompletedFilesInWindow,
    int MaxActiveWorkers = 0);

public sealed record TransferLiveMetricsSnapshot(
    TimeSpan Elapsed,
    double InstantMBps,
    double MovingAverageMBps,
    double AverageMBps,
    double PeakMBps,
    double InstantFilesPerSec,
    double AverageFilesPerSec,
    int TargetWorkers,
    int ActiveWorkers,
    int ConnectingWorkers,
    int ReconnectingWorkers,
    int RetiringWorkers,
    int CompletedFiles,
    int SkippedFiles,
    int FailedFiles,
    long TransferredBytes,
    int RetryCount,
    int ThrottleHitCount,
    AutoTurboPhaseState TurboState,
    string CompressionStatus,
    int ProcessingWorkers = 0);

/// <summary>
/// v1.8.0: プロトコルコマンド別（STOR / RETR / MLST / SIZE / CWD / MKD / RNTO 等）の発行回数と累積待機時間。
/// </summary>
public sealed record ProtocolCommandStat(
    string Command,
    int Count,
    TimeSpan TotalWaitDuration);

/// <summary>
/// v2.0.2 (P2-03): アップロード詳細サブフェーズの実行結果種別（正常・失敗・キャンセルを分離集計）。
/// </summary>
public enum UploadSubPhaseOutcome
{
    Succeeded,
    Failed,
    Canceled
}

/// <summary>
/// v2.2.0 (P2-02): Auto-Command 最適化の試行・成功・不在・フォールバック・失敗の厳密区分。
/// </summary>
public enum AutoCommandEventKind
{
    NoCheckAttempt,
    NoCheckSucceeded,
    NoCheckFallback,
    RawMlstAttempt,
    RawMlstSucceeded,
    RawMlstNotFound,
    RawMlstFallback,
    RawMlstFailed
}

/// <summary>
/// v2.0.2 (P2-03): アップロード詳細サブフェーズ別の累積時間および成功／失敗／キャンセル回数。
/// </summary>
public sealed record UploadSubPhaseStat(
    TimeSpan TotalDuration,
    int SuccessCount,
    int FailureCount,
    int CanceledCount)
{
    public int TotalCount => SuccessCount + FailureCount + CanceledCount;
}

/// <summary>
/// v1.8.0: 開発・ボトルネック分析用の詳細性能診断スナップショット（外部送信なし・低負荷）。
/// ワーカー累積時間・コマンド待機・ディスク I/O・ロック待機・論理/実通信量を壁時計時間と明確に分離する。
/// </summary>
public sealed record TransferDetailedDiagnostics(
    int ConnectionsEstablished,
    int ConnectionsReused,
    TimeSpan TotalDiskIoDuration,
    TimeSpan TotalLockWaitDuration,
    long LogicalTransferredBytes,
    long WireTransferredBytes,
    double? MeasuredConnectRttMs,
    IReadOnlyDictionary<string, ProtocolCommandStat> ProtocolCommands,
    double? MeasuredConnectSetupMs = null,
    double? MeasuredProtocolRoundTripMs = null,
    bool WireTransferredBytesMeasured = false,
    bool LockWaitDurationMeasured = false,
    string CommandMeasurementKind = "LibraryApiOperations",
    string MeasurementScope = "TransferWorkers",
    TimeSpan? FinalizationDuration = null,
    TimeSpan? JournalOperationDuration = null,
    TimeSpan? TempUploadIoDuration = null,
    TimeSpan? TempVerifyDuration = null,
    TimeSpan? PreSwapCheckDuration = null,
    TimeSpan? RenameCommitDuration = null,
    TimeSpan? PostPublishVerifyDuration = null,
    TimeSpan? TwoStageStagingDuration = null,
    TimeSpan? RollbackAndRecoveryDuration = null,
    IReadOnlyDictionary<string, UploadSubPhaseStat>? UploadSubPhaseStats = null,
    TimeSpan? CommitOutcomeVerificationDuration = null,
    TimeSpan? TempCleanupDuration = null,
    int WireFtpReplyCount = 0,
    int AutoCommandNoCheckUploads = 0,
    int AutoCommandRawMlstHits = 0,
    int WireFtpCommandCount = 0,
    int WireFtpSuccessReplyCount = 0,
    int WireFtpTransientErrorReplyCount = 0,
    int WireFtpPermanentErrorReplyCount = 0,
    int NoCheckAttempts = 0,
    int NoCheckSucceeded = 0,
    int NoCheckFallbacks = 0,
    int RawMlstAttempts = 0,
    int RawMlstSucceeded = 0,
    int RawMlstNotFound = 0,
    int RawMlstFallbacks = 0,
    int RawMlstFailed = 0)
{
    public double? ConnectionReuseRatePercent
    {
        get
        {
            int totalConn = ConnectionsEstablished + ConnectionsReused;
            return totalConn > 0 ? (ConnectionsReused * 100.0) / totalConn : null;
        }
    }

    public bool HasAnyUploadSubPhaseMetrics =>
        JournalOperationDuration.HasValue ||
        TempUploadIoDuration.HasValue ||
        TempVerifyDuration.HasValue ||
        PreSwapCheckDuration.HasValue ||
        RenameCommitDuration.HasValue ||
        PostPublishVerifyDuration.HasValue ||
        TwoStageStagingDuration.HasValue ||
        CommitOutcomeVerificationDuration.HasValue ||
        TempCleanupDuration.HasValue ||
        RollbackAndRecoveryDuration.HasValue;

    public bool HasAnyMetrics =>
        ConnectionsEstablished > 0 ||
        ConnectionsReused > 0 ||
        TotalDiskIoDuration > TimeSpan.Zero ||
        TotalLockWaitDuration > TimeSpan.Zero ||
        LockWaitDurationMeasured ||
        WireTransferredBytesMeasured ||
        WireTransferredBytes > 0 ||
        MeasuredConnectSetupMs.HasValue ||
        MeasuredProtocolRoundTripMs.HasValue ||
        MeasuredConnectRttMs.HasValue ||
        FinalizationDuration.HasValue ||
        HasAnyUploadSubPhaseMetrics ||
        WireFtpCommandCount > 0 ||
        WireFtpReplyCount > 0 ||
        AutoCommandNoCheckUploads > 0 ||
        AutoCommandRawMlstHits > 0 ||
        NoCheckAttempts > 0 ||
        NoCheckFallbacks > 0 ||
        RawMlstAttempts > 0 ||
        ProtocolCommands.Count > 0;
}

public sealed record TransferPerformanceReport(
    DateTime StartedAtUtc,
    DateTime FinishedAtUtc,
    TimeSpan TotalWallDuration,
    string ProtocolName,
    string Direction,
    bool AutoTurboEnabled,
    bool BackupEnabled,
    int TotalJobs,
    int CompletedFiles,
    int SkippedFiles,
    int FailedFiles,
    long TransferredBytes,
    double AverageMBps,
    double PeakObservedMBps,
    double AverageFilesPerSec,
    double PeakObservedFilesPerSec,
    int InitialWorkers,
    int MaxActiveWorkers,
    int FinalTargetWorkers,
    int? OptimalWorkersCandidate,
    double? BaselineInitialMBps,
    double? OptimalMBps,
    double? SpeedImprovementPercent,
    int RetryCount,
    int ReconnectCount,
    int ThrottleHitCount,
    TimeSpan TotalGlobalThrottleWait,
    double FailureRatePercent,
    double RetryRatePercent,
    FileSizeBucket DominantSizeBucket,
    IReadOnlyDictionary<FileSizeBucket, int> FileCountsBySizeBucket,
    IReadOnlyDictionary<TransferPhaseKind, TimeSpan> PhaseWallDurations,
    long PeakWorkingSetBytes,
    string CompressionSummary,
    long RetriedBytes = 0,
    int CanceledFiles = 0,
    long DiscardedBytes = 0,
    string? SpeedImprovementBasis = null,
    IReadOnlyDictionary<TransferPhaseKind, TimeSpan>? WorkerSubPhaseDurations = null,
    int ScanErrorCount = 0,
    TransferPerformanceReport? BackupPerformanceReport = null,
    int OptimizationChangeCount = 0,
    TransferCompressionTelemetry? CompressionTelemetry = null,
    TransferDetailedDiagnostics? DetailedDiagnostics = null,
    AutoPipelineDiagnostics? AutoPipeline = null,
    AutoRecovery2Diagnostics? AutoRecovery2 = null,
    AutoCommand2Diagnostics? AutoCommand2 = null,
    TransferPerformanceReport? AutoRetryPerformanceReport = null,
    TransferPerformanceReport? InitialPassPerformanceReport = null,
    string? AutoCommand2MeasurementScope = null,
    int? AutoCommand2ScopedCompletedFiles = null,
    AutoRecovery3DiagnosticsSnapshot? AutoRecovery3 = null)
{
    public IReadOnlyDictionary<TransferPhaseKind, TimeSpan> SubPhaseAccumulatedDurations
        => WorkerSubPhaseDurations ?? new Dictionary<TransferPhaseKind, TimeSpan>();

    public TransferPerformanceReport WithPostPhaseDuration(TransferPhaseKind phase, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return this;
        var nextPhases = new Dictionary<TransferPhaseKind, TimeSpan>(PhaseWallDurations);
        nextPhases[phase] = nextPhases.TryGetValue(phase, out var prev) ? prev + duration : duration;
        TimeSpan nextWall = TotalWallDuration + duration;
        double secs = Math.Max(0.001, nextWall.TotalSeconds);
        double nextAvgMBps = TransferredBytes / (1024.0 * 1024.0) / secs;
        double nextAvgFps = CompletedFiles / secs;
        return this with
        {
            FinishedAtUtc = StartedAtUtc + nextWall,
            TotalWallDuration = nextWall,
            AverageMBps = nextAvgMBps,
            AverageFilesPerSec = nextAvgFps,
            PhaseWallDurations = nextPhases
        };
    }

    /// <summary>
    /// v2.5.2 (P2-02): 初回転送と 1 回自動リトライの性能レポートを安全に統合する。
    /// 平均速度の単純加算は行わず、合算所要時間・合算転送バイト数・統合件数から平均値を再算出し、
    /// リトライ単体の性能レポートも AutoRetryPerformanceReport として分離保持する。
    /// </summary>
    public TransferPerformanceReport MergeWithAutoRetryReport(
        TransferPerformanceReport? retryReport,
        int mergedCompleted,
        int mergedSkipped,
        int mergedFailed,
        int mergedCanceled,
        int mergedScanErrors)
    {
        if (retryReport == null) return this;
        DateTime nextStart = StartedAtUtc <= retryReport.StartedAtUtc ? StartedAtUtc : retryReport.StartedAtUtc;
        DateTime nextFinish = FinishedAtUtc >= retryReport.FinishedAtUtc ? FinishedAtUtc : retryReport.FinishedAtUtc;
        TimeSpan sumWall = TotalWallDuration + retryReport.TotalWallDuration;
        TimeSpan spanWall = nextFinish > nextStart ? (nextFinish - nextStart) : sumWall;
        TimeSpan effWall = spanWall >= sumWall ? spanWall : sumWall;
        double secs = Math.Max(0.001, effWall.TotalSeconds);
        long mergedBytes = Math.Max(0L, TransferredBytes) + Math.Max(0L, retryReport.TransferredBytes);
        double nextAvgMBps = mergedBytes / (1024.0 * 1024.0) / secs;
        double nextAvgFps = mergedCompleted / secs;
        int nextTotalJobs = Math.Max(TotalJobs, mergedCompleted + mergedSkipped + mergedFailed + mergedCanceled);
        int denom = Math.Max(1, mergedCompleted + mergedFailed);
        int mergedRetries = RetryCount + retryReport.RetryCount + retryReport.TotalJobs;
        int mergedReconnects = ReconnectCount + retryReport.ReconnectCount;
        int mergedThrottle = ThrottleHitCount + retryReport.ThrottleHitCount;

        var mergedPhases = new Dictionary<TransferPhaseKind, TimeSpan>(PhaseWallDurations);
        if (retryReport.PhaseWallDurations != null)
        {
            foreach (var kv in retryReport.PhaseWallDurations)
            {
                mergedPhases[kv.Key] = mergedPhases.TryGetValue(kv.Key, out var prev) ? prev + kv.Value : kv.Value;
            }
        }

        AutoCommand2Diagnostics? mergedAc2 = null;
        string? ac2ScopeName = null;
        int? ac2ScopedCompleted = null;
        if (AutoCommand2 != null && retryReport.AutoCommand2 != null &&
            string.Equals(AutoCommand2.MeasurementProtocolScope, retryReport.AutoCommand2.MeasurementProtocolScope, StringComparison.Ordinal))
        {
            mergedAc2 = AutoCommand2.MergeWith(retryReport.AutoCommand2);
            ac2ScopeName = "Combined(Initial+AutoRetry)";
            ac2ScopedCompleted = mergedCompleted;
        }
        else if (AutoCommand2 != null)
        {
            mergedAc2 = AutoCommand2;
            ac2ScopeName = "InitialPassOnly";
            ac2ScopedCompleted = AutoCommand2ScopedCompletedFiles ?? CompletedFiles;
        }
        else if (retryReport.AutoCommand2 != null)
        {
            mergedAc2 = retryReport.AutoCommand2;
            ac2ScopeName = "AutoRetryOnly";
            ac2ScopedCompleted = retryReport.CompletedFiles;
        }

        var mergedDiag = DetailedDiagnostics != null
            ? DetailedDiagnostics with
            {
                MeasurementScope = DetailedDiagnostics.MeasurementScope.Contains("InitialPass", StringComparison.Ordinal)
                    ? DetailedDiagnostics.MeasurementScope
                    : $"{DetailedDiagnostics.MeasurementScope} [InitialPassOnly]"
            }
            : null;

        return this with
        {
            StartedAtUtc = nextStart,
            FinishedAtUtc = nextFinish,
            TotalWallDuration = effWall,
            TotalJobs = nextTotalJobs,
            CompletedFiles = mergedCompleted,
            SkippedFiles = mergedSkipped,
            FailedFiles = mergedFailed,
            CanceledFiles = mergedCanceled,
            ScanErrorCount = mergedScanErrors,
            TransferredBytes = mergedBytes,
            RetriedBytes = RetriedBytes + retryReport.RetriedBytes + retryReport.TransferredBytes,
            DiscardedBytes = DiscardedBytes + retryReport.DiscardedBytes,
            AverageMBps = nextAvgMBps,
            PeakObservedMBps = Math.Max(PeakObservedMBps, retryReport.PeakObservedMBps),
            AverageFilesPerSec = nextAvgFps,
            PeakObservedFilesPerSec = Math.Max(PeakObservedFilesPerSec, retryReport.PeakObservedFilesPerSec),
            MaxActiveWorkers = Math.Max(MaxActiveWorkers, retryReport.MaxActiveWorkers),
            RetryCount = mergedRetries,
            ReconnectCount = mergedReconnects,
            ThrottleHitCount = mergedThrottle,
            TotalGlobalThrottleWait = TotalGlobalThrottleWait + retryReport.TotalGlobalThrottleWait,
            FailureRatePercent = (mergedFailed * 100.0) / denom,
            RetryRatePercent = (mergedRetries * 100.0) / Math.Max(1, nextTotalJobs),
            PhaseWallDurations = mergedPhases,
            PeakWorkingSetBytes = Math.Max(PeakWorkingSetBytes, retryReport.PeakWorkingSetBytes),
            BackupPerformanceReport = retryReport.BackupPerformanceReport ?? BackupPerformanceReport,
            AutoCommand2 = mergedAc2,
            AutoCommand2MeasurementScope = ac2ScopeName,
            AutoCommand2ScopedCompletedFiles = ac2ScopedCompleted,
            DetailedDiagnostics = mergedDiag,
            InitialPassPerformanceReport = InitialPassPerformanceReport ?? this,
            AutoRetryPerformanceReport = retryReport
        };
    }

    public TransferPerformanceReport WithScanErrors(int scanErrorCount)
    {
        if (scanErrorCount <= 0) return this;
        int added = Math.Max(0, scanErrorCount - ScanErrorCount);
        if (added == 0) return this;
        int nextFailed = FailedFiles + added;
        int nextTotal = Math.Max(TotalJobs, CompletedFiles + SkippedFiles + nextFailed + CanceledFiles);
        double nextFailRate = (nextFailed * 100.0) / Math.Max(1, CompletedFiles + nextFailed);
        return this with
        {
            TotalJobs = nextTotal,
            FailedFiles = nextFailed,
            ScanErrorCount = scanErrorCount,
            FailureRatePercent = nextFailRate
        };
    }

    public string FormatTextReport(Func<string, string>? t = null)
    {
        static string FmtDur(TimeSpan ts)
        {
            if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
            if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
            return $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100:D1}";
        }

        string L(string key, string fallback)
        {
            if (t == null) return fallback;
            string v = t(key);
            return string.IsNullOrWhiteSpace(v) || v == key ? fallback : v;
        }

        var sb = new StringBuilder();
        sb.AppendLine(L("perf.report_header", "===== 転送性能レポート ====="));
        sb.AppendLine($"{L("perf.total_time", "総所要時間")}：{FmtDur(TotalWallDuration)} ({TotalWallDuration.TotalSeconds:0.00}s)");
        string scanErrSuffix = ScanErrorCount > 0 ? $" ({L("perf.scan_errors", "内 探索エラー")}：{ScanErrorCount:N0})" : "";
        string cancelSuffix = CanceledFiles > 0 ? $" / {L("perf.canceled_files", "キャンセル")}：{CanceledFiles:N0}" : "";
        sb.AppendLine($"{L("perf.completed_files", "転送成功")}：{CompletedFiles:N0} / {L("perf.skipped_files", "スキップ")}：{SkippedFiles:N0} / {L("perf.failed_files", "転送失敗")}：{FailedFiles:N0}{scanErrSuffix}{cancelSuffix}");
        sb.AppendLine($"{L("perf.total_bytes", "転送データ量")}：{ThemePalette.FormatBytes(TransferredBytes)}");
        sb.AppendLine($"{L("perf.avg_speed", "平均転送速度")}：{AverageMBps:0.00} MB/s ({L("perf.peak_speed", "最大観測")}：{PeakObservedMBps:0.00} MB/s)");
        sb.AppendLine($"{L("perf.avg_fps", "平均処理速度")}：{AverageFilesPerSec:0.00} files/s ({L("perf.peak_fps", "最大観測")}：{PeakObservedFilesPerSec:0.00} files/s)");
        string optChgNote = OptimizationChangeCount > 0 ? $" / {L("perf.opt_changes", "並列変更回数")} {OptimizationChangeCount:N0}" : "";
        sb.AppendLine($"{L("perf.workers_summary", "並列数")}：{L("perf.start_workers", "開始")} {InitialWorkers} / {L("perf.max_active_workers", "最大実稼働")} {MaxActiveWorkers} / {L("perf.end_workers", "終了目標")} {FinalTargetWorkers}{optChgNote}");
        string optText = OptimalWorkersCandidate.HasValue
            ? $"{OptimalWorkersCandidate.Value} ({OptimalMBps ?? AverageMBps:0.00} MB/s)"
            : L("perf.optimal_undetermined", "最適値未確定（計測時間または比較データ不足）");
        sb.AppendLine($"{L("perf.optimal_candidate", "性能上の最適候補")}：{optText}");
        if (SpeedImprovementPercent.HasValue)
        {
            string sign = SpeedImprovementPercent.Value >= 0 ? "+" : "";
            string basis = string.IsNullOrWhiteSpace(SpeedImprovementBasis) ? "" : $" [{SpeedImprovementBasis}]";
            sb.AppendLine($"{L("perf.improvement", "初期計測比改善率")}：{sign}{SpeedImprovementPercent.Value:0.0}%{basis}");
        }
        string retryBytesNote = RetriedBytes > 0 ? $" / RetryBytes={ThemePalette.FormatBytes(RetriedBytes)}" : "";
        string discardedBytesNote = DiscardedBytes > 0 ? $" / DiscardedBytes={ThemePalette.FormatBytes(DiscardedBytes)}" : "";
        sb.AppendLine($"{L("perf.stability", "再試行・安定性")}：Retry={RetryCount:N0} ({RetryRatePercent:0.0}%){retryBytesNote}{discardedBytesNote} / Reconnect={ReconnectCount:N0} / Throttle={ThrottleHitCount:N0} / FailRate={FailureRatePercent:0.0}%");
        if (!string.IsNullOrWhiteSpace(CompressionSummary))
        {
            sb.AppendLine($"{L("perf.compression", "転送時圧縮")}：{CompressionSummary}");
        }

        // P2-04 (v1.6.4): バックアップ専用の詳細性能計測値を独立行として表示
        if (AutoPipeline != null)
        {
            sb.AppendLine(AutoPipeline.FormatSummaryLine());
        }

        if (BackupPerformanceReport != null)
        {
            var bk = BackupPerformanceReport;
            string bkOpt = bk.OptimalWorkersCandidate.HasValue ? $"{bk.OptimalWorkersCandidate.Value}" : "-";
            string bkDisc = bk.DiscardedBytes > 0 ? $" / Discarded={ThemePalette.FormatBytes(bk.DiscardedBytes)}" : "";
            string bkComp = !string.IsNullOrWhiteSpace(bk.CompressionSummary) ? $" / Comp={bk.CompressionSummary}" : "";
            sb.AppendLine($"{L("perf.backup_perf", "事前バックアップ性能")}：{bk.AverageMBps:0.00} MB/s (Peak={bk.PeakObservedMBps:0.00} MB/s) / {bk.AverageFilesPerSec:0.0} files/s / Opt={bkOpt} / MaxActive={bk.MaxActiveWorkers} / Retry={bk.RetryCount:N0} / Reconnect={bk.ReconnectCount:N0} / ThrottleWait={bk.TotalGlobalThrottleWait.TotalSeconds:0.0}s{bkDisc}{bkComp} / Time={bk.TotalWallDuration.TotalSeconds:0.0}s");
        }

        if (PhaseWallDurations.Count > 0)
        {
            TimeSpan scanDur = (PhaseWallDurations.TryGetValue(TransferPhaseKind.LocalScan, out var ls) ? ls : TimeSpan.Zero)
                             + (PhaseWallDurations.TryGetValue(TransferPhaseKind.RemoteScan, out var rs) ? rs : TimeSpan.Zero);
            TimeSpan jobBuildDur = PhaseWallDurations.TryGetValue(TransferPhaseKind.JobBuild, out var jb) ? jb : TimeSpan.Zero;
            TimeSpan preScanDur = PhaseWallDurations.TryGetValue(TransferPhaseKind.ParentPreScan, out var ps) ? ps : TimeSpan.Zero;
            TimeSpan bkDur = PhaseWallDurations.TryGetValue(TransferPhaseKind.PreUploadBackup, out var b) ? b : TimeSpan.Zero;
            TimeSpan mkdirDur = PhaseWallDurations.TryGetValue(TransferPhaseKind.UpfrontMkdir, out var mk) ? mk : TimeSpan.Zero;
            TimeSpan txDur = PhaseWallDurations.TryGetValue(TransferPhaseKind.FileTransfer, out var tx) ? tx : TimeSpan.Zero;
            TimeSpan reconDur = PhaseWallDurations.TryGetValue(TransferPhaseKind.BackupReconciliation, out var rc) ? rc : TimeSpan.Zero;
            TimeSpan measuredSum = scanDur + jobBuildDur + preScanDur + bkDur + mkdirDur + txDur + reconDur;
            TimeSpan otherDur = TotalWallDuration > measuredSum ? TotalWallDuration - measuredSum : TimeSpan.Zero;
            sb.AppendLine($"{L("perf.phases", "工程別内訳")}：Scan={scanDur.TotalSeconds:0.0}s / JobBuild={jobBuildDur.TotalSeconds:0.0}s / PreScan={preScanDur.TotalSeconds:0.0}s / Backup={bkDur.TotalSeconds:0.0}s / Mkdir={mkdirDur.TotalSeconds:0.0}s / Transfer={txDur.TotalSeconds:0.0}s / Verify={reconDur.TotalSeconds:0.0}s / Other={otherDur.TotalSeconds:0.0}s");
        }

        if (WorkerSubPhaseDurations is { Count: > 0 })
        {
            TimeSpan connAcc = WorkerSubPhaseDurations.TryGetValue(TransferPhaseKind.ServerConnect, out var sc) ? sc : TimeSpan.Zero;
            TimeSpan commitAcc = WorkerSubPhaseDurations.TryGetValue(TransferPhaseKind.CommitAndSwap, out var cs) ? cs : TimeSpan.Zero;
            if (connAcc > TimeSpan.Zero || commitAcc > TimeSpan.Zero)
            {
                sb.AppendLine($"{L("perf.worker_subphases", "ワーカー累積内訳")}：ServerConnect={connAcc.TotalSeconds:0.00}s / CommitAndSwap={commitAcc.TotalSeconds:0.00}s");
            }
        }

        if (DetailedDiagnostics is { HasAnyMetrics: true } diag)
        {
            string setupText = diag.MeasuredConnectSetupMs.HasValue ? $" / ConnectSetup={diag.MeasuredConnectSetupMs.Value:0.0}ms" : "";
            string rttText = diag.MeasuredProtocolRoundTripMs.HasValue ? $" / CmdRTT={diag.MeasuredProtocolRoundTripMs.Value:0.0}ms" : "";
            string lockText = diag.LockWaitDurationMeasured ? $"{diag.TotalLockWaitDuration.TotalSeconds:0.000}s" : "未計測";
            string wireText = diag.WireTransferredBytesMeasured ? ThemePalette.FormatBytes(diag.WireTransferredBytes) : "未計測";
            string finText = diag.FinalizationDuration.HasValue ? $" / Finalize={diag.FinalizationDuration.Value.TotalMilliseconds:0}ms" : "";
            string reusePctText = diag.ConnectionReuseRatePercent.HasValue ? $" [{diag.ConnectionReuseRatePercent.Value:0.0}%]" : "";
            sb.AppendLine($"詳細診断(累積/{diag.MeasurementScope})：Conn={diag.ConnectionsEstablished:N0} (Reuse={diag.ConnectionsReused:N0}{reusePctText}){setupText}{rttText} / DiskIO={diag.TotalDiskIoDuration.TotalSeconds:0.000}s / LockWait={lockText} / Wire={wireText}{finText}");
            if (diag.HasAnyUploadSubPhaseMetrics)
            {
                static string FmtOpt(TimeSpan? ts) => ts.HasValue ? $"{ts.Value.TotalSeconds:0.000}s" : "未計測";
                string extraTwoStage = diag.TwoStageStagingDuration.HasValue ? $" / TwoStage={diag.TwoStageStagingDuration.Value.TotalSeconds:0.000}s" : "";
                string extraCommitVerify = diag.CommitOutcomeVerificationDuration.HasValue ? $" / CommitVerify={diag.CommitOutcomeVerificationDuration.Value.TotalSeconds:0.000}s" : "";
                string extraTempClean = diag.TempCleanupDuration.HasValue ? $" / TempClean={diag.TempCleanupDuration.Value.TotalSeconds:0.000}s" : "";
                string extraRollback = diag.RollbackAndRecoveryDuration.HasValue ? $" / Rollback={diag.RollbackAndRecoveryDuration.Value.TotalSeconds:0.000}s" : "";
                sb.AppendLine($"アップロード詳細内訳(累積)：Journal={FmtOpt(diag.JournalOperationDuration)} / TempSTOR={FmtOpt(diag.TempUploadIoDuration)} / TempVerify={FmtOpt(diag.TempVerifyDuration)} / PreSwap={FmtOpt(diag.PreSwapCheckDuration)} / Rename={FmtOpt(diag.RenameCommitDuration)} / PostVerify={FmtOpt(diag.PostPublishVerifyDuration)}{extraTwoStage}{extraCommitVerify}{extraTempClean}{extraRollback}");
            }
            if (diag.WireFtpCommandCount > 0 || diag.WireFtpReplyCount > 0 || diag.AutoCommandNoCheckUploads > 0 || diag.AutoCommandRawMlstHits > 0 || diag.NoCheckAttempts > 0 || diag.RawMlstAttempts > 0)
            {
                string wireDetail = diag.WireFtpCommandCount > 0
                    ? $"WireCmd={diag.WireFtpCommandCount:N0} / WireReplies={diag.WireFtpReplyCount:N0} (OK={diag.WireFtpSuccessReplyCount:N0}, 4xx={diag.WireFtpTransientErrorReplyCount:N0}, 5xx={diag.WireFtpPermanentErrorReplyCount:N0})"
                    : $"WireReplies={diag.WireFtpReplyCount:N0}";
                string autoDetail = (diag.NoCheckAttempts > 0 || diag.RawMlstAttempts > 0)
                    ? $" / NoCheck={diag.NoCheckSucceeded:N0}/{diag.NoCheckAttempts:N0}(fb={diag.NoCheckFallbacks:N0}) / RawMLST=ok:{diag.RawMlstSucceeded:N0},404:{diag.RawMlstNotFound:N0},fb:{diag.RawMlstFallbacks:N0},err:{diag.RawMlstFailed:N0}"
                    : "";
                sb.AppendLine($"Auto-Command：{wireDetail} / NoCheckUpload={diag.AutoCommandNoCheckUploads:N0} / RawMLST={diag.AutoCommandRawMlstHits:N0}{autoDetail}");
            }
            if (diag.ProtocolCommands.Count > 0)
            {
                string cmdSummary = string.Join(", ", diag.ProtocolCommands.Values
                    .OrderByDescending(c => c.Count)
                    .Take(8)
                    .Select(c => $"{c.Command}={c.Count:N0}({c.TotalWaitDuration.TotalMilliseconds:0}ms)"));
                sb.AppendLine($"API操作統計({diag.CommandMeasurementKind})：{cmdSummary}");
            }
        }

        if (AutoCommand2 is { } ac2)
        {
            string hitRateStr = ac2.CacheHitRatePercent.HasValue ? $" ({ac2.CacheHitRatePercent.Value:0.0}%)" : "";
            int ac2Divisor = AutoCommand2ScopedCompletedFiles ?? CompletedFiles;
            string ac2ScopeSuffix = !string.IsNullOrWhiteSpace(AutoCommand2MeasurementScope) ? $" [{AutoCommand2MeasurementScope}]" : "";
            string avgCmdPerFile = ac2Divisor > 0 && ac2.TotalMeasuredWireCommands > 0
                ? $" / AvgCmdPerFile={ac2.TotalMeasuredWireCommands / (double)ac2Divisor:0.00}{ac2ScopeSuffix}"
                : ac2ScopeSuffix;
            string stratLabel = !string.IsNullOrEmpty(ac2.ActualStrategyExecuted) && !string.Equals(ac2.ActualStrategyExecuted, ac2.AdaptiveStrategy, StringComparison.Ordinal)
                ? $"rec={ac2.AdaptiveStrategy} / actual={ac2.ActualStrategyExecuted}"
                : ac2.AdaptiveStrategy;
            string phaseTxt = ac2.PhaseWireCommandSentCounts is { Count: > 0 }
                ? $" / Phases=[{string.Join(",", ac2.PhaseWireCommandSentCounts.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}:{kv.Value:N0}"))}]"
                : "";
            sb.AppendLine($"Auto-Command 2.0 ({(ac2.Enabled ? "ON" : "OFF")} / {stratLabel})：EstDedup={ac2.DeduplicatedCommands:N0} / Coalesced={ac2.CoalescedQueries:N0} / AtomicProbe={ac2.AtomicSingleRttProbeCount:N0} / MultiProbe={ac2.FallbackMultiRttProbeCount:N0} / BatchCacheHit={ac2.MetadataCacheHits:N0} / Miss={ac2.MetadataCacheMisses:N0}{hitRateStr} / Inv={ac2.MetadataCacheInvalidations:N0} / Evict={ac2.MetadataCacheEvictions:N0} / OversizeRej={ac2.OversizedDirectoryRejections:N0} / StaleRej={ac2.StaleCacheStoreRejections:N0} / Quarantine={ac2.QuarantinedClientCount:N0} / CapSkip={ac2.UnsupportedCommandSkips:N0} / ConnReuse={ac2.ConnectionReuses:N0} / Fallback={ac2.FallbackCount:N0} / FreshSafety={ac2.MandatoryFreshSafetyChecks:N0}{avgCmdPerFile}{phaseTxt}");
            if (ac2.WireCommandBreakdown.Count > 0)
            {
                string wireVerbSummary = string.Join(", ", ac2.WireCommandBreakdown.Values
                    .OrderByDescending(v => v.SentCount)
                    .Take(10)
                    .Select(v => $"{v.Command}=sent:{v.SentCount:N0}/rep:{v.ReplyCount:N0}(init {v.AverageInitialReplyWaitMs:0.0}ms, comp {v.AverageWaitMs:0.0}ms, 5xx={v.Permanent5xxCount})"));
                sb.AppendLine($"実通信コマンド内訳({ac2.MeasurementProtocolScope})：{wireVerbSummary}");
            }
            if (ac2.Wire5xxByCommandAndCode.Count > 0)
            {
                string err5xxSummary = string.Join(", ", ac2.Wire5xxByCommandAndCode
                    .OrderByDescending(kv => kv.Value)
                    .Take(8)
                    .Select(kv => $"{kv.Key}={kv.Value:N0}"));
                sb.AppendLine($"5xx応答内訳(コマンド:コード)：{err5xxSummary}");
            }
        }

        if (AutoRecovery2 is { HasAnyActivity: true } ar2)
        {
            string causesText = ar2.UnknownCauseCounts.Count > 0
                ? string.Join(", ", ar2.UnknownCauseCounts.OrderByDescending(kv => kv.Value).Take(5).Select(kv => $"{kv.Key}={kv.Value}"))
                : "none";
            sb.AppendLine($"Auto-Recovery 2.0 ({ar2.Mode})：評価={ar2.EvaluatedEntries:N0} / 自動復旧={ar2.AutoResolvedEntries:N0} (同一プロセス={ar2.SameProcessRecoveredCount:N0}, 過去ManualReview再評価解決={ar2.PriorManualReviewResolvedCount:N0}/{ar2.PriorManualReviewReevaluatedCount:N0}) / 手動回避={ar2.ManualReviewAvoidedCount:N0} / 時間差再検証={ar2.TimedReverifySuccesses:N0}/{ar2.TimedReverifyAttempts:N0} / CircuitBreaker={ar2.CircuitBreakerTrips:N0} / 接続優先譲歩={ar2.PriorityRecoveryYields:N0} / Unknown内訳=[{causesText}]");
        }

        if (AutoRecovery3 is { HasAnyActivity: true } ar3)
        {
            sb.AppendLine(ar3.FormatSummaryLine());
        }

        if (InitialPassPerformanceReport != null && AutoRetryPerformanceReport != null)
        {
            var ip = InitialPassPerformanceReport;
            var ar = AutoRetryPerformanceReport;
            string ipCmd = ip.AutoCommand2 != null ? $" | WireCmd:{ip.AutoCommand2.TotalMeasuredWireCommands:N0}" : "";
            string arCmd = ar.AutoCommand2 != null ? $" | WireCmd:{ar.AutoCommand2.TotalMeasuredWireCommands:N0}" : "";
            sb.AppendLine($"  [Initial Pass]   {FmtDur(ip.TotalWallDuration)} ({ip.TotalWallDuration.TotalSeconds:0.00}s) | OK:{ip.CompletedFiles:N0} / Fail:{ip.FailedFiles:N0} | {ThemePalette.FormatBytes(ip.TransferredBytes)} | {ip.AverageMBps:0.00} MB/s{ipCmd}");
            sb.AppendLine($"  [Auto-Retry 1/1] {FmtDur(ar.TotalWallDuration)} ({ar.TotalWallDuration.TotalSeconds:0.00}s) | OK:{ar.CompletedFiles:N0} / Fail:{ar.FailedFiles:N0} | {ThemePalette.FormatBytes(ar.TransferredBytes)} | {ar.AverageMBps:0.00} MB/s{arCmd}");
        }
        else if (AutoRetryPerformanceReport != null)
        {
            var ar = AutoRetryPerformanceReport;
            sb.AppendLine($"  [Auto-Retry 1/1] {FmtDur(ar.TotalWallDuration)} ({ar.TotalWallDuration.TotalSeconds:0.00}s) | OK:{ar.CompletedFiles:N0} / Fail:{ar.FailedFiles:N0} | {ThemePalette.FormatBytes(ar.TransferredBytes)} | {ar.AverageMBps:0.00} MB/s");
        }

        sb.Append("==========================");
        return sb.ToString();
    }

    public object? BuildBackupPerformanceJsonObject()
    {
        if (BackupPerformanceReport == null) return null;
        var bk = BackupPerformanceReport;
        return new
        {
            totalWallSeconds = Math.Round(bk.TotalWallDuration.TotalSeconds, 3),
            completedFiles = bk.CompletedFiles,
            failedFiles = bk.FailedFiles,
            transferredBytes = bk.TransferredBytes,
            retriedBytes = bk.RetriedBytes,
            discardedBytes = bk.DiscardedBytes,
            averageMBps = Math.Round(bk.AverageMBps, 3),
            peakObservedMBps = Math.Round(bk.PeakObservedMBps, 3),
            averageFilesPerSec = Math.Round(bk.AverageFilesPerSec, 3),
            maxActiveWorkers = bk.MaxActiveWorkers,
            finalTargetWorkers = bk.FinalTargetWorkers,
            optimalWorkersCandidate = bk.OptimalWorkersCandidate,
            retryCount = bk.RetryCount,
            reconnectCount = bk.ReconnectCount,
            throttleHitCount = bk.ThrottleHitCount,
            totalGlobalThrottleWaitSeconds = Math.Round(bk.TotalGlobalThrottleWait.TotalSeconds, 3),
            optimizationChangeCount = bk.OptimizationChangeCount,
            compressionSummary = bk.CompressionSummary,
            compression = bk.CompressionTelemetry?.ToJsonObject()
        };
    }

    public string ToJson()
    {
        var payload = new
        {
            startedAtUtc = StartedAtUtc.ToString("O"),
            finishedAtUtc = FinishedAtUtc.ToString("O"),
            totalWallSeconds = Math.Round(TotalWallDuration.TotalSeconds, 3),
            protocol = ProtocolName,
            direction = Direction,
            autoTurboEnabled = AutoTurboEnabled,
            backupEnabled = BackupEnabled,
            totalJobs = TotalJobs,
            completedFiles = CompletedFiles,
            skippedFiles = SkippedFiles,
            failedFiles = FailedFiles,
            scanErrorCount = ScanErrorCount,
            canceledFiles = CanceledFiles,
            transferredBytes = TransferredBytes,
            retriedBytes = RetriedBytes,
            discardedBytes = DiscardedBytes,
            averageMBps = Math.Round(AverageMBps, 3),
            peakObservedMBps = Math.Round(PeakObservedMBps, 3),
            averageFilesPerSec = Math.Round(AverageFilesPerSec, 3),
            peakObservedFilesPerSec = Math.Round(PeakObservedFilesPerSec, 3),
            initialWorkers = InitialWorkers,
            maxActiveWorkers = MaxActiveWorkers,
            finalTargetWorkers = FinalTargetWorkers,
            optimalWorkersCandidate = OptimalWorkersCandidate,
            baselineInitialMBps = BaselineInitialMBps.HasValue ? Math.Round(BaselineInitialMBps.Value, 3) : (double?)null,
            optimalMBps = OptimalMBps.HasValue ? Math.Round(OptimalMBps.Value, 3) : (double?)null,
            speedImprovementPercent = SpeedImprovementPercent.HasValue ? Math.Round(SpeedImprovementPercent.Value, 2) : (double?)null,
            speedImprovementBasis = SpeedImprovementBasis ?? "",
            retryCount = RetryCount,
            reconnectCount = ReconnectCount,
            throttleHitCount = ThrottleHitCount,
            totalGlobalThrottleWaitSeconds = Math.Round(TotalGlobalThrottleWait.TotalSeconds, 3),
            failureRatePercent = Math.Round(FailureRatePercent, 2),
            retryRatePercent = Math.Round(RetryRatePercent, 2),
            dominantSizeBucket = DominantSizeBucket.ToString(),
            fileCountsBySizeBucket = FileCountsBySizeBucket.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
            phaseWallSeconds = PhaseWallDurations.ToDictionary(kv => kv.Key.ToString(), kv => Math.Round(kv.Value.TotalSeconds, 3)),
            workerSubPhaseAccumulatedSeconds = SubPhaseAccumulatedDurations.ToDictionary(kv => kv.Key.ToString(), kv => Math.Round(kv.Value.TotalSeconds, 3)),
            backupPerformance = BuildBackupPerformanceJsonObject(),
            optimizationChangeCount = OptimizationChangeCount,
            peakWorkingSetBytes = PeakWorkingSetBytes,
            compressionSummary = CompressionSummary,
            compression = CompressionTelemetry?.ToJsonObject(),
            autoPipeline = AutoPipeline?.ToJsonObject(),
            detailedDiagnostics = DetailedDiagnostics is { HasAnyMetrics: true } d ? new
            {
                measurementScope = d.MeasurementScope,
                commandMeasurementKind = d.CommandMeasurementKind,
                connectionsEstablished = d.ConnectionsEstablished,
                connectionsReused = d.ConnectionsReused,
                connectionReuseRatePercent = d.ConnectionReuseRatePercent.HasValue ? Math.Round(d.ConnectionReuseRatePercent.Value, 2) : (double?)null,
                totalDiskIoSeconds = Math.Round(d.TotalDiskIoDuration.TotalSeconds, 4),
                lockWaitDurationMeasured = d.LockWaitDurationMeasured,
                totalLockWaitSeconds = d.LockWaitDurationMeasured ? Math.Round(d.TotalLockWaitDuration.TotalSeconds, 4) : (double?)null,
                logicalTransferredBytes = d.LogicalTransferredBytes,
                wireTransferredBytesMeasured = d.WireTransferredBytesMeasured,
                wireTransferredBytes = d.WireTransferredBytesMeasured ? d.WireTransferredBytes : (long?)null,
                measuredConnectSetupMs = d.MeasuredConnectSetupMs.HasValue ? Math.Round(d.MeasuredConnectSetupMs.Value, 2) : (double?)null,
                measuredProtocolRoundTripMs = d.MeasuredProtocolRoundTripMs.HasValue ? Math.Round(d.MeasuredProtocolRoundTripMs.Value, 2) : (double?)null,
                measuredConnectRttMs = d.MeasuredConnectRttMs.HasValue ? Math.Round(d.MeasuredConnectRttMs.Value, 2) : (double?)null,
                finalizationMs = d.FinalizationDuration.HasValue ? Math.Round(d.FinalizationDuration.Value.TotalMilliseconds, 2) : (double?)null,
                uploadSubPhaseSeconds = d.HasAnyUploadSubPhaseMetrics ? new
                {
                    journalOperationSeconds = d.JournalOperationDuration.HasValue ? Math.Round(d.JournalOperationDuration.Value.TotalSeconds, 4) : (double?)null,
                    tempUploadIoSeconds = d.TempUploadIoDuration.HasValue ? Math.Round(d.TempUploadIoDuration.Value.TotalSeconds, 4) : (double?)null,
                    tempVerifySeconds = d.TempVerifyDuration.HasValue ? Math.Round(d.TempVerifyDuration.Value.TotalSeconds, 4) : (double?)null,
                    preSwapCheckSeconds = d.PreSwapCheckDuration.HasValue ? Math.Round(d.PreSwapCheckDuration.Value.TotalSeconds, 4) : (double?)null,
                    renameCommitSeconds = d.RenameCommitDuration.HasValue ? Math.Round(d.RenameCommitDuration.Value.TotalSeconds, 4) : (double?)null,
                    postPublishVerifySeconds = d.PostPublishVerifyDuration.HasValue ? Math.Round(d.PostPublishVerifyDuration.Value.TotalSeconds, 4) : (double?)null,
                    twoStageStagingSeconds = d.TwoStageStagingDuration.HasValue ? Math.Round(d.TwoStageStagingDuration.Value.TotalSeconds, 4) : (double?)null,
                    commitOutcomeVerificationSeconds = d.CommitOutcomeVerificationDuration.HasValue ? Math.Round(d.CommitOutcomeVerificationDuration.Value.TotalSeconds, 4) : (double?)null,
                    tempCleanupSeconds = d.TempCleanupDuration.HasValue ? Math.Round(d.TempCleanupDuration.Value.TotalSeconds, 4) : (double?)null,
                    rollbackAndRecoverySeconds = d.RollbackAndRecoveryDuration.HasValue ? Math.Round(d.RollbackAndRecoveryDuration.Value.TotalSeconds, 4) : (double?)null
                } : null,
                uploadSubPhaseStats = d.UploadSubPhaseStats is { Count: > 0 } ? d.UploadSubPhaseStats.ToDictionary(
                    kv => kv.Key,
                    kv => new
                    {
                        totalSeconds = Math.Round(kv.Value.TotalDuration.TotalSeconds, 4),
                        successCount = kv.Value.SuccessCount,
                        failureCount = kv.Value.FailureCount,
                        canceledCount = kv.Value.CanceledCount
                    }) : null,
                wireFtpCommandCount = d.WireFtpCommandCount,
                wireFtpReplyCount = d.WireFtpReplyCount,
                wireFtpSuccessReplyCount = d.WireFtpSuccessReplyCount,
                wireFtpTransientErrorReplyCount = d.WireFtpTransientErrorReplyCount,
                wireFtpPermanentErrorReplyCount = d.WireFtpPermanentErrorReplyCount,
                autoCommandNoCheckUploads = d.AutoCommandNoCheckUploads,
                autoCommandRawMlstHits = d.AutoCommandRawMlstHits,
                autoCommandBreakdown = new
                {
                    noCheckAttempts = d.NoCheckAttempts,
                    noCheckSucceeded = d.NoCheckSucceeded,
                    noCheckFallbacks = d.NoCheckFallbacks,
                    rawMlstAttempts = d.RawMlstAttempts,
                    rawMlstSucceeded = d.RawMlstSucceeded,
                    rawMlstNotFound = d.RawMlstNotFound,
                    rawMlstFallbacks = d.RawMlstFallbacks,
                    rawMlstFailed = d.RawMlstFailed
                },
                apiOperationCalls = d.ProtocolCommands.ToDictionary(
                    kv => kv.Key,
                    kv => new { count = kv.Value.Count, totalWaitMs = Math.Round(kv.Value.TotalWaitDuration.TotalMilliseconds, 2) })
            } : null,
            autoRecovery2 = AutoRecovery2 is { } ar ? new
            {
                mode = ar.Mode.ToString(),
                evaluatedEntries = ar.EvaluatedEntries,
                autoResolvedEntries = ar.AutoResolvedEntries,
                stillPendingEntries = ar.StillPendingEntries,
                manualReviewEntries = ar.ManualReviewEntries,
                manualReviewAvoidedCount = ar.ManualReviewAvoidedCount,
                priorManualReviewReevaluatedCount = ar.PriorManualReviewReevaluatedCount,
                priorManualReviewResolvedCount = ar.PriorManualReviewResolvedCount,
                sameProcessRecoveredCount = ar.SameProcessRecoveredCount,
                timedReverifyAttempts = ar.TimedReverifyAttempts,
                timedReverifySuccesses = ar.TimedReverifySuccesses,
                circuitBreakerTrips = ar.CircuitBreakerTrips,
                priorityRecoveryYields = ar.PriorityRecoveryYields,
                unknownCauseCounts = ar.UnknownCauseCounts.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value)
            } : null,
            autoRecovery3 = AutoRecovery3?.ToJsonObject(),
            autoCommand2 = AutoCommand2 is { } ac2 ? new
            {
                enabled = ac2.Enabled,
                adaptiveStrategy = ac2.AdaptiveStrategy,
                actualStrategyExecuted = ac2.ActualStrategyExecuted,
                actualPreScanExecuted = ac2.ActualPreScanExecuted,
                atomicSingleRttProbeCount = ac2.AtomicSingleRttProbeCount,
                fallbackMultiRttProbeCount = ac2.FallbackMultiRttProbeCount,
                oversizedDirectoryRejections = ac2.OversizedDirectoryRejections,
                mutationVersionEvictions = ac2.MutationVersionEvictions,
                quarantinedClientCount = ac2.QuarantinedClientCount,
                phaseWireCommandSentCounts = ac2.PhaseWireCommandSentCounts,
                deduplicatedCommands = ac2.DeduplicatedCommands,
                coalescedQueries = ac2.CoalescedQueries,
                metadataCacheHits = ac2.MetadataCacheHits,
                metadataCacheMisses = ac2.MetadataCacheMisses,
                metadataCacheHitRatePercent = ac2.CacheHitRatePercent.HasValue ? Math.Round(ac2.CacheHitRatePercent.Value, 2) : (double?)null,
                metadataCacheInvalidations = ac2.MetadataCacheInvalidations,
                metadataCacheEvictions = ac2.MetadataCacheEvictions,
                unsupportedCommandSkips = ac2.UnsupportedCommandSkips,
                connectionReuses = ac2.ConnectionReuses,
                fallbackCount = ac2.FallbackCount,
                fallbackReasons = ac2.FallbackReasons,
                mandatoryFreshSafetyChecks = ac2.MandatoryFreshSafetyChecks,
                measurementProtocolScope = ac2.MeasurementProtocolScope,
                staleCacheStoreRejections = ac2.StaleCacheStoreRejections,
                totalMeasuredWireCommandsSent = ac2.TotalMeasuredWireCommands,
                totalMeasuredWireCommands = ac2.TotalMeasuredWireCommands,
                totalMeasuredWireReplies = ac2.TotalMeasuredWireReplies,
                totalMeasuredFinalReplies = ac2.TotalMeasuredFinalReplies,
                aggregationScope = AutoCommand2MeasurementScope ?? "SinglePass",
                scopedCompletedFiles = AutoCommand2ScopedCompletedFiles ?? CompletedFiles,
                avgWireCommandsPerCompletedFile = (AutoCommand2ScopedCompletedFiles ?? CompletedFiles) > 0 && ac2.TotalMeasuredWireCommands > 0
                    ? Math.Round(ac2.TotalMeasuredWireCommands / (double)(AutoCommand2ScopedCompletedFiles ?? CompletedFiles), 3)
                    : (double?)null,
                wireCommandBreakdown = ac2.WireCommandBreakdown.ToDictionary(
                    kv => kv.Key,
                    kv => new
                    {
                        count = kv.Value.SentCount,
                        sentCount = kv.Value.SentCount,
                        replyCount = kv.Value.ReplyCount,
                        finalReplyCount = kv.Value.FinalReplyCount,
                        avgInitialReplyWaitMs = Math.Round(kv.Value.AverageInitialReplyWaitMs, 2),
                        avgWaitMs = Math.Round(kv.Value.AverageWaitMs, 2),
                        totalWaitMs = Math.Round(kv.Value.TotalCompletionDuration.TotalMilliseconds, 2),
                        successCount = kv.Value.SuccessCount,
                        transient4xxCount = kv.Value.Transient4xxCount,
                        permanent5xxCount = kv.Value.Permanent5xxCount,
                        containsSyntheticStatusCodes = kv.Value.ContainsSyntheticStatusCodes
                    }),
                wire5xxByCommandAndCode = ac2.Wire5xxByCommandAndCode
            } : null,
            initialPassPerformance = InitialPassPerformanceReport is { } ipRep ? new
            {
                startedAtUtc = ipRep.StartedAtUtc.ToString("O"),
                finishedAtUtc = ipRep.FinishedAtUtc.ToString("O"),
                totalWallSeconds = Math.Round(ipRep.TotalWallDuration.TotalSeconds, 3),
                totalJobs = ipRep.TotalJobs,
                completedFiles = ipRep.CompletedFiles,
                skippedFiles = ipRep.SkippedFiles,
                failedFiles = ipRep.FailedFiles,
                canceledFiles = ipRep.CanceledFiles,
                transferredBytes = ipRep.TransferredBytes,
                averageMBps = Math.Round(ipRep.AverageMBps, 3),
                peakObservedMBps = Math.Round(ipRep.PeakObservedMBps, 3),
                measuredWireCommands = ipRep.AutoCommand2?.TotalMeasuredWireCommands
            } : null,
            autoRetryPerformance = AutoRetryPerformanceReport is { } arRep ? new
            {
                startedAtUtc = arRep.StartedAtUtc.ToString("O"),
                finishedAtUtc = arRep.FinishedAtUtc.ToString("O"),
                totalWallSeconds = Math.Round(arRep.TotalWallDuration.TotalSeconds, 3),
                totalJobs = arRep.TotalJobs,
                completedFiles = arRep.CompletedFiles,
                skippedFiles = arRep.SkippedFiles,
                failedFiles = arRep.FailedFiles,
                canceledFiles = arRep.CanceledFiles,
                transferredBytes = arRep.TransferredBytes,
                averageMBps = Math.Round(arRep.AverageMBps, 3),
                peakObservedMBps = Math.Round(arRep.PeakObservedMBps, 3),
                retryCount = arRep.RetryCount,
                reconnectCount = arRep.ReconnectCount,
                measuredWireCommands = arRep.AutoCommand2?.TotalMeasuredWireCommands
            } : null
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    public string ToCsv()
    {
        static string Esc(string? s)
        {
            string v = s ?? "";
            return v.Contains(',') || v.Contains('"') || v.Contains('\n')
                ? "\"" + v.Replace("\"", "\"\"") + "\""
                : v;
        }
        var sb = new StringBuilder();
        sb.AppendLine("StartedAtUtc,FinishedAtUtc,TotalWallSeconds,Protocol,Direction,AutoTurbo,Backup,TotalJobs,Completed,Skipped,Failed,ScanErrors,Canceled,TransferredBytes,RetriedBytes,DiscardedBytes,AvgMBps,PeakMBps,AvgFilesPerSec,PeakFilesPerSec,InitialWorkers,MaxActiveWorkers,FinalTargetWorkers,OptimalWorkers,ImprovementPercent,ImprovementBasis,Retries,Reconnects,ThrottleHits,DominantSizeBucket,BackupAvgMBps,BackupOptimalWorkers,BackupRetries,AutoRetryWallSeconds,AutoRetryCompleted,AutoRetryFailed,AutoRetryTransferredBytes,AutoCommand2Scope,AutoCommand2ScopedCompletedFiles,TotalMeasuredWireCommands");
        sb.AppendLine(string.Join(",",
            Esc(StartedAtUtc.ToString("O")),
            Esc(FinishedAtUtc.ToString("O")),
            TotalWallDuration.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture),
            Esc(ProtocolName),
            Esc(Direction),
            AutoTurboEnabled ? "true" : "false",
            BackupEnabled ? "true" : "false",
            TotalJobs.ToString(CultureInfo.InvariantCulture),
            CompletedFiles.ToString(CultureInfo.InvariantCulture),
            SkippedFiles.ToString(CultureInfo.InvariantCulture),
            FailedFiles.ToString(CultureInfo.InvariantCulture),
            ScanErrorCount.ToString(CultureInfo.InvariantCulture),
            CanceledFiles.ToString(CultureInfo.InvariantCulture),
            TransferredBytes.ToString(CultureInfo.InvariantCulture),
            RetriedBytes.ToString(CultureInfo.InvariantCulture),
            DiscardedBytes.ToString(CultureInfo.InvariantCulture),
            AverageMBps.ToString("0.000", CultureInfo.InvariantCulture),
            PeakObservedMBps.ToString("0.000", CultureInfo.InvariantCulture),
            AverageFilesPerSec.ToString("0.000", CultureInfo.InvariantCulture),
            PeakObservedFilesPerSec.ToString("0.000", CultureInfo.InvariantCulture),
            InitialWorkers.ToString(CultureInfo.InvariantCulture),
            MaxActiveWorkers.ToString(CultureInfo.InvariantCulture),
            FinalTargetWorkers.ToString(CultureInfo.InvariantCulture),
            OptimalWorkersCandidate?.ToString(CultureInfo.InvariantCulture) ?? "",
            SpeedImprovementPercent?.ToString("0.00", CultureInfo.InvariantCulture) ?? "",
            Esc(SpeedImprovementBasis ?? ""),
            RetryCount.ToString(CultureInfo.InvariantCulture),
            ReconnectCount.ToString(CultureInfo.InvariantCulture),
            ThrottleHitCount.ToString(CultureInfo.InvariantCulture),
            Esc(DominantSizeBucket.ToString()),
            BackupPerformanceReport != null ? BackupPerformanceReport.AverageMBps.ToString("0.000", CultureInfo.InvariantCulture) : "",
            BackupPerformanceReport?.OptimalWorkersCandidate?.ToString(CultureInfo.InvariantCulture) ?? "",
            BackupPerformanceReport != null ? BackupPerformanceReport.RetryCount.ToString(CultureInfo.InvariantCulture) : "",
            AutoRetryPerformanceReport != null ? AutoRetryPerformanceReport.TotalWallDuration.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture) : "",
            AutoRetryPerformanceReport != null ? AutoRetryPerformanceReport.CompletedFiles.ToString(CultureInfo.InvariantCulture) : "",
            AutoRetryPerformanceReport != null ? AutoRetryPerformanceReport.FailedFiles.ToString(CultureInfo.InvariantCulture) : "",
            AutoRetryPerformanceReport != null ? AutoRetryPerformanceReport.TransferredBytes.ToString(CultureInfo.InvariantCulture) : "",
            Esc(AutoCommand2 != null ? (AutoCommand2MeasurementScope ?? "SinglePass") : ""),
            AutoCommand2 != null ? (AutoCommand2ScopedCompletedFiles ?? CompletedFiles).ToString(CultureInfo.InvariantCulture) : "",
            AutoCommand2 != null ? AutoCommand2.TotalMeasuredWireCommands.ToString(CultureInfo.InvariantCulture) : ""));
        return sb.ToString();
    }
}

/// <summary>
/// v1.6.0〜v1.6.4: 軽量・単調クロックベースの転送性能計測エンジン。
/// ・P2-01 (v1.6.4): TryConsumeAtomicPerformanceWindow() により時間・バイト・完了件数・サイズ構成・時間加重実処理数を
///   単一ロック内で原子的に確定・リセット。
/// ・P2-02 (v1.6.4): 処理中ワーカー数のステップ遷移を時間加重積分 (TimeWeightedAverageProcessingWorkers)。
/// ・P2-05 (v1.6.4): TransferSessionClock 連携により開始・終了日時の未来ズレを根絶。
/// ・P2-06 (v1.6.4): 転送中ジョブのサイズ区分 (_inFlightBucketCounts/_inFlightBucketBytes) を開始時点から追跡。
/// </summary>
public sealed class TransferPerformanceMonitor
{
    private readonly record struct WindowPoint(double ElapsedSeconds, long TotalBytes, int CompletedFiles);

    private readonly object _sync = new();
    private readonly Func<TimeSpan> _elapsedProvider;
    private readonly DateTime _startedAtUtc;
    private readonly bool _startedAtIsSessionStart;
    private readonly bool _usesSharedSessionElapsed;
    private readonly string _protocolName;
    private readonly string _direction;
    private readonly bool _autoTurboEnabled;
    private readonly bool _backupEnabled;
    private readonly int _totalJobs;
    private readonly int _initialWorkers;
    private readonly Queue<WindowPoint> _ring = new(16);
    private readonly Dictionary<TransferPhaseKind, TimeSpan> _phaseDurations = new();
    private readonly Dictionary<TransferPhaseKind, TimeSpan> _workerSubPhaseDurations = new();
    private readonly Dictionary<FileSizeBucket, int> _bucketCounts = new()
    {
        [FileSizeBucket.Small] = 0,
        [FileSizeBucket.Medium] = 0,
        [FileSizeBucket.Large] = 0,
        [FileSizeBucket.Huge] = 0
    };
    private readonly Dictionary<FileSizeBucket, int> _windowBucketCounts = new()
    {
        [FileSizeBucket.Small] = 0,
        [FileSizeBucket.Medium] = 0,
        [FileSizeBucket.Large] = 0,
        [FileSizeBucket.Huge] = 0
    };
    // P2-06 (v1.6.4): 現在処理中ジョブのサイズ区分を追跡し、大容量ファイル転送中・完了 0 件でも Small 誤判定を防止
    private readonly Dictionary<FileSizeBucket, int> _inFlightBucketCounts = new()
    {
        [FileSizeBucket.Small] = 0,
        [FileSizeBucket.Medium] = 0,
        [FileSizeBucket.Large] = 0,
        [FileSizeBucket.Huge] = 0
    };
    private readonly Dictionary<FileSizeBucket, long> _inFlightBucketBytes = new()
    {
        [FileSizeBucket.Small] = 0,
        [FileSizeBucket.Medium] = 0,
        [FileSizeBucket.Large] = 0,
        [FileSizeBucket.Huge] = 0
    };
    private int _inFlightJobCount;

    private readonly record struct ProcessingWorkerHistoryEvent(long Sequence, double ElapsedSec, int Workers);

    // P2-01 & P2-02 (v1.6.4) / P2-01 (v1.7.8):
    // 単一ロック管理の原子的評価ウィンドウ＋シーケンス順の時系列ワーカー稼働履歴再生エンジン
    private bool _atomicWindowInitialized;
    private double _atomicWindowStartSec;
    private long _atomicWindowStartBytes;
    private long _atomicWindowStartMeasuredBytes;
    private int _atomicWindowStartFiles;
    private bool _windowHadRetryOrRollback;
    // v2.7.26 (N6): 複数ウィンドウにまたがる長い復旧保全 (RETR) を全重複区間で除外するための進行中カウンタ
    private int _activeRecoveryPreservationCount;
    private readonly List<ProcessingWorkerHistoryEvent> _windowProcessingEvents = new();
    private readonly HashSet<long> _windowSeenProcessingSeqs = new();
    private int _windowCompletedFiles;
    private bool _windowHasStartWorkers;
    private int _windowStartWorkers;
    private long _windowStartProcessingSeq;
    private bool _windowSawLatePastEvent;
    private long _latestProcessingSeq;
    private int _latestProcessingWorkers;
    private bool _hasLatestProcessingWorkers;
    private long _currentCompressionEpoch;
    private long _windowStartCompressionEpoch;

    private long _transferredBytes;
    private long _measuredThroughputBytes;
    private long _retriedBytes;
    private long _discardedBytes;
    private int _completedFiles;
    private int _skippedFiles;
    private int _failedFiles;
    private int _canceledFiles;
    private int _retryCount;
    private int _reconnectCount;
    private int _throttleHitCount;
    private long _globalThrottleWaitTicks;
    private int _maxActiveWorkers;
    private double _peakMBps;
    private double _peakFilesPerSec;
    private long _peakWorkingSetBytes;
    private TimeSpan _priorSequentialWallDuration = TimeSpan.Zero;
    private string _compressionSummary = "OFF (通常転送)";
    private TransferCompressionTelemetry? _compressionTelemetry;
    private int _connectionsEstablished;
    private int _connectionsReused;
    private long _totalDiskIoTicks;
    private long _totalLockWaitTicks;
    private int _lockWaitMeasured;
    private long _wireTransferredBytes;
    private int _wireBytesMeasured;
    private double? _measuredConnectSetupMs;
    private double? _measuredProtocolRoundTripMs;
    private long _finalizationTicks = -1;
    private long _journalOpTicks;
    private int _journalOpCount;
    private long _tempUploadIoTicks;
    private int _tempUploadIoCount;
    private long _tempVerifyTicks;
    private int _tempVerifyCount;
    private long _preSwapCheckTicks;
    private int _preSwapCheckCount;
    private long _renameCommitTicks;
    private int _renameCommitCount;
    private long _postPublishVerifyTicks;
    private int _postPublishVerifyCount;
    private long _twoStageStagingTicks;
    private int _twoStageStagingCount;
    private long _commitOutcomeVerifyTicks;
    private int _commitOutcomeVerifyCount;
    private long _tempCleanupTicks;
    private int _tempCleanupCount;
    private long _rollbackRecoveryTicks;
    private int _rollbackRecoveryCount;
    private int _wireFtpCommandCount;
    private int _wireFtpReplyCount;
    private int _wireFtpSuccessReplyCount;
    private int _wireFtpTransientErrorReplyCount;
    private int _wireFtpPermanentErrorReplyCount;
    private int _autoCommandNoCheckUploads;
    private int _autoCommandRawMlstHits;
    private int _noCheckAttempts;
    private int _noCheckSucceeded;
    private int _noCheckFallbacks;
    private int _rawMlstAttempts;
    private int _rawMlstSucceeded;
    private int _rawMlstNotFound;
    private int _rawMlstFallbacks;
    private int _rawMlstFailed;
    private AutoPipelineDiagnostics? _autoPipelineDiagnostics;
    private AutoRecovery2Diagnostics? _autoRecovery2Diagnostics;
    private AutoCommand2Diagnostics? _autoCommand2Diagnostics;
    private string _diagnosticScope = "TransferWorkers";
    private readonly ConcurrentDictionary<string, long[]> _protocolCommandStats = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long[]> _uploadSubPhaseOutcomeStats = new(StringComparer.Ordinal);

    public TransferPerformanceMonitor(
        string protocolName,
        string direction,
        bool autoTurboEnabled,
        bool backupEnabled,
        int totalJobs,
        int initialWorkers,
        Func<TimeSpan>? elapsedProvider = null,
        DateTime? startedAtUtc = null,
        TransferSessionClock? sessionClock = null)
    {
        _protocolName = protocolName ?? "";
        _direction = direction ?? "";
        _autoTurboEnabled = autoTurboEnabled;
        _backupEnabled = backupEnabled;
        _totalJobs = Math.Max(0, totalJobs);
        _initialWorkers = Math.Max(1, initialWorkers);

        if (sessionClock != null)
        {
            _startedAtUtc = sessionClock.StartedAtUtc;
            _startedAtIsSessionStart = true;
            _usesSharedSessionElapsed = elapsedProvider == null;
            _elapsedProvider = elapsedProvider ?? (() => sessionClock.Elapsed);
        }
        else
        {
            _startedAtUtc = startedAtUtc ?? DateTime.UtcNow;
            _startedAtIsSessionStart = false;
            _usesSharedSessionElapsed = false;
            if (elapsedProvider != null)
            {
                _elapsedProvider = elapsedProvider;
            }
            else
            {
                var sw = Stopwatch.StartNew();
                _elapsedProvider = () => sw.Elapsed;
            }
        }

        double initSec = Math.Max(0.0, _elapsedProvider().TotalSeconds);
        _atomicWindowStartSec = initSec;
        _ring.Enqueue(new WindowPoint(initSec, 0, 0));
        SampleProcessMemorySafe();
    }

    public static FileSizeBucket ClassifyFileSize(long sizeBytes)
    {
        if (sizeBytes < 64L * 1024) return FileSizeBucket.Small;
        if (sizeBytes < 1024L * 1024) return FileSizeBucket.Medium;
        if (sizeBytes < 64L * 1024 * 1024) return FileSizeBucket.Large;
        return FileSizeBucket.Huge;
    }

    public TimeSpan Elapsed => _elapsedProvider();
    public long TransferredBytes => Interlocked.Read(ref _transferredBytes);
    internal long MeasuredThroughputBytes => Interlocked.Read(ref _measuredThroughputBytes);
    public long RetriedBytes => Interlocked.Read(ref _retriedBytes);
    public long DiscardedBytes => Interlocked.Read(ref _discardedBytes);
    public int CompletedFiles => Volatile.Read(ref _completedFiles);
    public int SkippedFiles => Volatile.Read(ref _skippedFiles);
    public int FailedFiles => Volatile.Read(ref _failedFiles);
    public int CanceledFiles => Volatile.Read(ref _canceledFiles);
    public int RetryCount => Volatile.Read(ref _retryCount);
    public int ReconnectCount => Volatile.Read(ref _reconnectCount);
    public int ThrottleHitCount => Volatile.Read(ref _throttleHitCount);
    public int MaxActiveWorkers => Volatile.Read(ref _maxActiveWorkers);
    public double PeakObservedMBps { get { lock (_sync) return _peakMBps; } }
    public double PeakObservedFilesPerSec { get { lock (_sync) return _peakFilesPerSec; } }

    public IReadOnlyDictionary<TransferPhaseKind, TimeSpan> SnapshotPhaseDurations()
    {
        lock (_sync) return new Dictionary<TransferPhaseKind, TimeSpan>(_phaseDurations);
    }

    public void SetCompressionSummary(string summary)
    {
        if (!string.IsNullOrWhiteSpace(summary))
        {
            lock (_sync) _compressionSummary = summary.Trim();
        }
    }

    /// <summary>
    /// P2-07 (v1.7.2): SequenceNumber が現在保持値より古いスナップショットを破棄し、
    /// 複数ワーカー並行通知によるテレメトリーの巻き戻り上書きを完全に防止する。
    /// </summary>
    public void SetCompressionTelemetry(TransferCompressionTelemetry telemetry)
    {
        if (telemetry == null) return;
        lock (_sync)
        {
            if (_compressionTelemetry != null &&
                telemetry.SequenceNumber > 0 &&
                _compressionTelemetry.SequenceNumber > telemetry.SequenceNumber)
            {
                return;
            }
            _compressionTelemetry = telemetry;
            _compressionSummary = telemetry.FormatSummary();
        }
    }

    public IDisposable MeasurePhase(TransferPhaseKind phase)
    {
        TimeSpan start = _elapsedProvider();
        return new PhaseScope(this, phase, start, isWorkerSubPhase: false);
    }

    public IDisposable MeasureWorkerSubPhase(TransferPhaseKind phase)
    {
        TimeSpan start = _elapsedProvider();
        return new PhaseScope(this, phase, start, isWorkerSubPhase: true);
    }

    private sealed class PhaseScope : IDisposable
    {
        private readonly TransferPerformanceMonitor _owner;
        private readonly TransferPhaseKind _phase;
        private readonly TimeSpan _start;
        private readonly bool _isWorkerSubPhase;
        private int _disposed;
        public PhaseScope(TransferPerformanceMonitor owner, TransferPhaseKind phase, TimeSpan start, bool isWorkerSubPhase)
        {
            _owner = owner; _phase = phase; _start = start; _isWorkerSubPhase = isWorkerSubPhase;
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            TimeSpan delta = _owner._elapsedProvider() - _start;
            if (delta <= TimeSpan.Zero) return;
            if (_isWorkerSubPhase) _owner.AddWorkerSubPhaseDuration(_phase, delta);
            else _owner.AddPhaseDuration(_phase, delta);
        }
    }

    public void AddPhaseDuration(TransferPhaseKind phase, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return;
        lock (_sync)
        {
            _phaseDurations[phase] = _phaseDurations.TryGetValue(phase, out var prev) ? prev + duration : duration;
        }
    }

    public void AddWorkerSubPhaseDuration(TransferPhaseKind phase, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return;
        lock (_sync)
        {
            _workerSubPhaseDurations[phase] = _workerSubPhaseDurations.TryGetValue(phase, out var prev) ? prev + duration : duration;
        }
    }

    public void AddPriorPhaseDurations(IReadOnlyDictionary<TransferPhaseKind, TimeSpan>? priorPhases)
    {
        if (priorPhases == null || priorPhases.Count == 0) return;
        lock (_sync)
        {
            foreach (var kv in priorPhases)
            {
                if (kv.Value <= TimeSpan.Zero) continue;
                _phaseDurations[kv.Key] = _phaseDurations.TryGetValue(kv.Key, out var prev) ? prev + kv.Value : kv.Value;
                if (!_usesSharedSessionElapsed)
                {
                    _priorSequentialWallDuration += kv.Value;
                }
            }
        }
    }

    /// <summary>
    /// P2-06 (v1.6.4): ファイル転送開始時に予定サイズを登録し、大容量ファイル転送中・完了 0 件の区間でも
    /// 正確なファイルサイズ区分 (Large / Huge 等) を判定できるようにする。
    /// </summary>
    public void RecordJobStarted(long expectedFileBytes)
    {
        long safeBytes = Math.Max(0, expectedFileBytes);
        var bucket = ClassifyFileSize(safeBytes);
        lock (_sync)
        {
            _inFlightBucketCounts[bucket] = _inFlightBucketCounts[bucket] + 1;
            _inFlightBucketBytes[bucket] = _inFlightBucketBytes[bucket] + Math.Max(1L, safeBytes);
            _inFlightJobCount++;
        }
    }

    public void RecordJobEnded(long expectedFileBytes)
    {
        long safeBytes = Math.Max(0, expectedFileBytes);
        var bucket = ClassifyFileSize(safeBytes);
        lock (_sync)
        {
            _inFlightBucketCounts[bucket] = Math.Max(0, _inFlightBucketCounts[bucket] - 1);
            _inFlightBucketBytes[bucket] = Math.Max(0, _inFlightBucketBytes[bucket] - Math.Max(1L, safeBytes));
            _inFlightJobCount = Math.Max(0, _inFlightJobCount - 1);
        }
    }

    public void RecordBytesProgress(long deltaBytes)
    {
        if (deltaBytes == 0) return;
        // P2-02 (v1.7.10) & P2-01 (v1.7.11):
        // 進捗表示用 (_transferredBytes) と性能計測用 (_measuredThroughputBytes) を分離しつつ、
        // 単一ロック (_sync) 内で更新することでウィンドウ切り替え境界におけるバイト欠落・重複や
        // リトライ巻き戻しフラグの所属区間ズレを構造的に根絶する。
        lock (_sync)
        {
            long next = Interlocked.Add(ref _transferredBytes, deltaBytes);
            if (next < 0)
            {
                Interlocked.CompareExchange(ref _transferredBytes, 0, next);
            }
            if (deltaBytes > 0)
            {
                Interlocked.Add(ref _measuredThroughputBytes, deltaBytes);
            }
            else
            {
                _windowHadRetryOrRollback = true;
            }
        }
    }

    public void RecordRetriedBytes(long bytes)
    {
        if (bytes > 0)
        {
            Interlocked.Add(ref _retriedBytes, bytes);
            lock (_sync)
            {
                _windowHadRetryOrRollback = true;
            }
        }
    }

    public void RecordDiscardedBytes(long bytes)
    {
        if (bytes > 0)
        {
            Interlocked.Add(ref _discardedBytes, bytes);
            lock (_sync)
            {
                _windowHadRetryOrRollback = true;
            }
        }
    }

    public void RecordThrottleWait(TimeSpan waitDuration)
    {
        if (waitDuration > TimeSpan.Zero)
        {
            Interlocked.Add(ref _globalThrottleWaitTicks, waitDuration.Ticks);
        }
    }

    public void RecordFileCompleted(long fileBytes, long alreadyStreamedBytes = 0)
    {
        long remainder = Math.Max(0, fileBytes - Math.Max(0, alreadyStreamedBytes));
        var bucket = ClassifyFileSize(Math.Max(0, fileBytes));
        // P2-01 (v1.6.4): バイト数・完了件数・サイズ区分を _sync 内で一貫更新し、
        // TryConsumeAtomicPerformanceWindow との境界ズレを構造的に根絶する
        lock (_sync)
        {
            if (remainder > 0)
            {
                Interlocked.Add(ref _transferredBytes, remainder);
                Interlocked.Add(ref _measuredThroughputBytes, remainder);
            }
            Interlocked.Increment(ref _completedFiles);
            _bucketCounts[bucket] = _bucketCounts[bucket] + 1;
            _windowBucketCounts[bucket] = _windowBucketCounts[bucket] + 1;
            _windowCompletedFiles++;
        }
    }

    public void RecordFileSkipped() => Interlocked.Increment(ref _skippedFiles);
    public void RecordFileFailed() => Interlocked.Increment(ref _failedFiles);
    public void RecordFileCanceled() => Interlocked.Increment(ref _canceledFiles);
    public void RecordRetry()
    {
        Interlocked.Increment(ref _retryCount);
        lock (_sync)
        {
            _windowHadRetryOrRollback = true;
        }
    }
    public void RecordReconnect()
    {
        Interlocked.Increment(ref _reconnectCount);
        lock (_sync)
        {
            _windowHadRetryOrRollback = true;
        }
    }
    /// <summary>
    /// v2.7.23: 過去の復旧保留に対する保全ダウンロード(RETR)・再検証が発生した評価ウィンドウを
    /// Auto-Turbo の速度比較対象から除外し、一時的な復旧負荷による誤減速・低並列ロックを防止する。
    /// </summary>
    public void RecordRecoveryPreservationOverhead()
    {
        lock (_sync)
        {
            _windowHadRetryOrRollback = true;
        }
    }

    private sealed class RecoveryPreservationScopeHandle : IDisposable
    {
        private readonly TransferPerformanceMonitor _owner;
        private int _disposed;
        public RecoveryPreservationScopeHandle(TransferPerformanceMonitor owner) => _owner = owner;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.EndRecoveryPreservationScope();
            }
        }
    }

    /// <summary>
    /// v2.7.26 (N6): 復旧保全の開始から終了までをスコープ管理し、複数ウィンドウや強制リセットを跨ぐ
    /// 長時間の保全処理が重なったすべての速度評価ウィンドウを Auto-Turbo 比較対象から除外する。
    /// </summary>
    public IDisposable BeginRecoveryPreservationScope()
    {
        lock (_sync)
        {
            _activeRecoveryPreservationCount++;
            _windowHadRetryOrRollback = true;
        }
        return new RecoveryPreservationScopeHandle(this);
    }

    private void EndRecoveryPreservationScope()
    {
        lock (_sync)
        {
            if (_activeRecoveryPreservationCount > 0) _activeRecoveryPreservationCount--;
            // 保全が終了したウィンドウ自身も保全負荷と重複しているため除外フラグを維持する
            _windowHadRetryOrRollback = true;
        }
    }

    public int ActiveRecoveryPreservationCount
    {
        get { lock (_sync) return _activeRecoveryPreservationCount; }
    }
    public void RecordThrottleHit(TimeSpan? waitDuration = null)
    {
        Interlocked.Increment(ref _throttleHitCount);
        if (waitDuration.HasValue && waitDuration.Value > TimeSpan.Zero)
        {
            Interlocked.Add(ref _globalThrottleWaitTicks, waitDuration.Value.Ticks);
        }
    }

    public void SetDiagnosticScope(string scope)
    {
        if (string.IsNullOrWhiteSpace(scope)) return;
        lock (_sync) _diagnosticScope = scope.Trim();
    }

    public void RecordConnectSetupDuration(TimeSpan connectSetupDuration)
    {
        if (connectSetupDuration < TimeSpan.Zero) return;
        double ms = connectSetupDuration.TotalMilliseconds;
        lock (_sync)
        {
            if (!_measuredConnectSetupMs.HasValue || ms < _measuredConnectSetupMs.Value)
            {
                _measuredConnectSetupMs = ms;
            }
        }
    }

    public void RecordProtocolRoundTrip(TimeSpan roundTripDuration)
    {
        if (roundTripDuration < TimeSpan.Zero) return;
        double ms = roundTripDuration.TotalMilliseconds;
        lock (_sync)
        {
            if (!_measuredProtocolRoundTripMs.HasValue || ms < _measuredProtocolRoundTripMs.Value)
            {
                _measuredProtocolRoundTripMs = ms;
            }
        }
    }

    public void RecordConnectionEstablished(TimeSpan? connectDuration = null)
    {
        Interlocked.Increment(ref _connectionsEstablished);
        if (connectDuration.HasValue && connectDuration.Value >= TimeSpan.Zero)
        {
            RecordConnectSetupDuration(connectDuration.Value);
        }
    }

    public void RecordConnectionReused(TimeSpan? inheritedConnectSetup = null, TimeSpan? inheritedProtocolRtt = null)
    {
        Interlocked.Increment(ref _connectionsReused);
        if (inheritedConnectSetup.HasValue) RecordConnectSetupDuration(inheritedConnectSetup.Value);
        if (inheritedProtocolRtt.HasValue) RecordProtocolRoundTrip(inheritedProtocolRtt.Value);
    }

    public void RecordDiskIoDuration(TimeSpan duration)
    {
        if (duration > TimeSpan.Zero) Interlocked.Add(ref _totalDiskIoTicks, duration.Ticks);
    }

    public void RecordFinalizationDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero) return;
        Interlocked.Exchange(ref _finalizationTicks, duration.Ticks);
    }

    public void RecordJournalOperationDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero) return;
        Interlocked.Increment(ref _journalOpCount);
        if (duration > TimeSpan.Zero) Interlocked.Add(ref _journalOpTicks, duration.Ticks);
    }

    public void RecordUploadSubPhaseDuration(string subPhaseName, TimeSpan duration)
    {
        if (duration < TimeSpan.Zero || string.IsNullOrWhiteSpace(subPhaseName)) return;
        long ticks = duration.Ticks;
        switch (subPhaseName)
        {
            case "TempUploadIo": Interlocked.Increment(ref _tempUploadIoCount); if (ticks > 0) Interlocked.Add(ref _tempUploadIoTicks, ticks); break;
            case "TempVerify": Interlocked.Increment(ref _tempVerifyCount); if (ticks > 0) Interlocked.Add(ref _tempVerifyTicks, ticks); break;
            case "PreSwapCheck": Interlocked.Increment(ref _preSwapCheckCount); if (ticks > 0) Interlocked.Add(ref _preSwapCheckTicks, ticks); break;
            case "RenameCommit": Interlocked.Increment(ref _renameCommitCount); if (ticks > 0) Interlocked.Add(ref _renameCommitTicks, ticks); break;
            case "PostPublishVerify": Interlocked.Increment(ref _postPublishVerifyCount); if (ticks > 0) Interlocked.Add(ref _postPublishVerifyTicks, ticks); break;
            case "TwoStageStaging": Interlocked.Increment(ref _twoStageStagingCount); if (ticks > 0) Interlocked.Add(ref _twoStageStagingTicks, ticks); break;
            case "CommitOutcomeVerification": Interlocked.Increment(ref _commitOutcomeVerifyCount); if (ticks > 0) Interlocked.Add(ref _commitOutcomeVerifyTicks, ticks); break;
            case "TempCleanup": Interlocked.Increment(ref _tempCleanupCount); if (ticks > 0) Interlocked.Add(ref _tempCleanupTicks, ticks); break;
            case "RollbackAndRecovery": Interlocked.Increment(ref _rollbackRecoveryCount); if (ticks > 0) Interlocked.Add(ref _rollbackRecoveryTicks, ticks); break;
            case "Journal": Interlocked.Increment(ref _journalOpCount); if (ticks > 0) Interlocked.Add(ref _journalOpTicks, ticks); break;
        }
    }

    public void RecordUploadSubPhaseOutcome(string subPhaseName, TimeSpan duration, UploadSubPhaseOutcome outcome)
    {
        if (duration < TimeSpan.Zero || string.IsNullOrWhiteSpace(subPhaseName)) return;
        RecordUploadSubPhaseDuration(subPhaseName, duration);
        // [0]=ticks, [1]=success, [2]=failure, [3]=canceled
        long[] stats = _uploadSubPhaseOutcomeStats.GetOrAdd(subPhaseName, _ => new long[4]);
        if (duration.Ticks > 0) Interlocked.Add(ref stats[0], duration.Ticks);
        int idx = outcome switch
        {
            UploadSubPhaseOutcome.Succeeded => 1,
            UploadSubPhaseOutcome.Canceled => 3,
            _ => 2
        };
        Interlocked.Increment(ref stats[idx]);
    }

    public void RecordLockWaitDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero) return;
        Volatile.Write(ref _lockWaitMeasured, 1);
        if (duration > TimeSpan.Zero) Interlocked.Add(ref _totalLockWaitTicks, duration.Ticks);
    }

    public void RecordWireBytesTransferred(long wireBytes)
    {
        if (wireBytes < 0) return;
        Volatile.Write(ref _wireBytesMeasured, 1);
        if (wireBytes > 0) Interlocked.Add(ref _wireTransferredBytes, wireBytes);
    }

    public void SetAutoPipelineDiagnostics(AutoPipelineDiagnostics? diagnostics)
    {
        lock (_sync) _autoPipelineDiagnostics = diagnostics;
    }

    public void SetAutoRecovery2Diagnostics(AutoRecovery2Diagnostics? diagnostics)
    {
        lock (_sync) _autoRecovery2Diagnostics = diagnostics;
    }

    public void SetAutoCommand2Diagnostics(AutoCommand2Diagnostics? diagnostics)
    {
        lock (_sync) _autoCommand2Diagnostics = diagnostics;
    }
    private AutoRecovery3DiagnosticsSnapshot? _autoRecovery3Diagnostics;
    public void SetAutoRecovery3Diagnostics(AutoRecovery3DiagnosticsSnapshot? diag) { lock (_sync) { _autoRecovery3Diagnostics = diag; } }

    public void RecordAutoCommandTelemetry(int wireFtpReplies, int noCheckUploads = 0, int rawMlstHits = 0)
    {
        if (wireFtpReplies > 0) Interlocked.Add(ref _wireFtpReplyCount, wireFtpReplies);
        if (noCheckUploads > 0) Interlocked.Add(ref _autoCommandNoCheckUploads, noCheckUploads);
        if (rawMlstHits > 0) Interlocked.Add(ref _autoCommandRawMlstHits, rawMlstHits);
    }

    public void RecordWireFtpTraffic(int commandsSent, int successReplies, int transientErrorReplies, int permanentErrorReplies)
    {
        if (commandsSent > 0) Interlocked.Add(ref _wireFtpCommandCount, commandsSent);
        int totalReplies = Math.Max(0, successReplies) + Math.Max(0, transientErrorReplies) + Math.Max(0, permanentErrorReplies);
        if (totalReplies > 0) Interlocked.Add(ref _wireFtpReplyCount, totalReplies);
        if (successReplies > 0) Interlocked.Add(ref _wireFtpSuccessReplyCount, successReplies);
        if (transientErrorReplies > 0) Interlocked.Add(ref _wireFtpTransientErrorReplyCount, transientErrorReplies);
        if (permanentErrorReplies > 0) Interlocked.Add(ref _wireFtpPermanentErrorReplyCount, permanentErrorReplies);
    }

    public void RecordAutoCommandEvent(AutoCommandEventKind kind)
    {
        switch (kind)
        {
            case AutoCommandEventKind.NoCheckAttempt: Interlocked.Increment(ref _noCheckAttempts); break;
            case AutoCommandEventKind.NoCheckSucceeded:
                Interlocked.Increment(ref _noCheckSucceeded);
                Interlocked.Increment(ref _autoCommandNoCheckUploads);
                break;
            case AutoCommandEventKind.NoCheckFallback: Interlocked.Increment(ref _noCheckFallbacks); break;
            case AutoCommandEventKind.RawMlstAttempt: Interlocked.Increment(ref _rawMlstAttempts); break;
            case AutoCommandEventKind.RawMlstSucceeded:
                Interlocked.Increment(ref _rawMlstSucceeded);
                Interlocked.Increment(ref _autoCommandRawMlstHits);
                break;
            case AutoCommandEventKind.RawMlstNotFound:
                Interlocked.Increment(ref _rawMlstNotFound);
                Interlocked.Increment(ref _autoCommandRawMlstHits);
                break;
            case AutoCommandEventKind.RawMlstFallback: Interlocked.Increment(ref _rawMlstFallbacks); break;
            case AutoCommandEventKind.RawMlstFailed: Interlocked.Increment(ref _rawMlstFailed); break;
        }
    }

    public void RecordProtocolCommand(string commandName, TimeSpan waitDuration)
    {
        if (string.IsNullOrWhiteSpace(commandName)) return;
        string key = commandName.Trim().ToUpperInvariant();
        long[] pair = _protocolCommandStats.GetOrAdd(key, _ => new long[2]);
        Interlocked.Increment(ref pair[0]);
        if (waitDuration > TimeSpan.Zero)
        {
            Interlocked.Add(ref pair[1], waitDuration.Ticks);
        }
        if (waitDuration >= TimeSpan.Zero && key is "EXIST" or "VERIFY" or "MKD" or "RNTO" or "LIST" or "NOOP")
        {
            RecordProtocolRoundTrip(waitDuration);
        }
    }

    public double? MeasuredConnectSetupMs { get { lock (_sync) return _measuredConnectSetupMs; } }
    public double? MeasuredProtocolRoundTripMs { get { lock (_sync) return _measuredProtocolRoundTripMs; } }
    public double? MeasuredConnectRttMs { get { lock (_sync) return _measuredProtocolRoundTripMs ?? _measuredConnectSetupMs; } }

    public TransferDetailedDiagnostics SnapshotDetailedDiagnostics(long? logicalBytesOverride = null)
    {
        var cmds = new Dictionary<string, ProtocolCommandStat>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _protocolCommandStats)
        {
            int cnt = (int)Math.Min(int.MaxValue, Interlocked.Read(ref kv.Value[0]));
            long ticks = Interlocked.Read(ref kv.Value[1]);
            if (cnt > 0)
            {
                cmds[kv.Key] = new ProtocolCommandStat(kv.Key, cnt, TimeSpan.FromTicks(Math.Max(0, ticks)));
            }
        }
        double? setupMs;
        double? rttMs;
        string scope;
        lock (_sync)
        {
            setupMs = _measuredConnectSetupMs;
            rttMs = _measuredProtocolRoundTripMs;
            scope = _diagnosticScope;
        }
        long logical = logicalBytesOverride ?? Interlocked.Read(ref _transferredBytes);
        bool wireMeasured = Volatile.Read(ref _wireBytesMeasured) != 0;
        bool lockMeasured = Volatile.Read(ref _lockWaitMeasured) != 0;
        long wire = wireMeasured ? Interlocked.Read(ref _wireTransferredBytes) : 0;
        return new TransferDetailedDiagnostics(
            ConnectionsEstablished: Volatile.Read(ref _connectionsEstablished),
            ConnectionsReused: Volatile.Read(ref _connectionsReused),
            TotalDiskIoDuration: TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _totalDiskIoTicks))),
            TotalLockWaitDuration: TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _totalLockWaitTicks))),
            LogicalTransferredBytes: logical,
            WireTransferredBytes: wire,
            MeasuredConnectRttMs: rttMs ?? setupMs,
            ProtocolCommands: cmds,
            MeasuredConnectSetupMs: setupMs,
            MeasuredProtocolRoundTripMs: rttMs,
            WireTransferredBytesMeasured: wireMeasured,
            LockWaitDurationMeasured: lockMeasured,
            CommandMeasurementKind: "LibraryApiOperations",
            MeasurementScope: scope,
            FinalizationDuration: Interlocked.Read(ref _finalizationTicks) is >= 0 and var finTicks ? TimeSpan.FromTicks(finTicks) : (TimeSpan?)null,
            JournalOperationDuration: Volatile.Read(ref _journalOpCount) > 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _journalOpTicks))) : (TimeSpan?)null,
            TempUploadIoDuration: Volatile.Read(ref _tempUploadIoCount) > 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _tempUploadIoTicks))) : (TimeSpan?)null,
            TempVerifyDuration: Volatile.Read(ref _tempVerifyCount) > 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _tempVerifyTicks))) : (TimeSpan?)null,
            PreSwapCheckDuration: Volatile.Read(ref _preSwapCheckCount) > 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _preSwapCheckTicks))) : (TimeSpan?)null,
            RenameCommitDuration: Volatile.Read(ref _renameCommitCount) > 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _renameCommitTicks))) : (TimeSpan?)null,
            PostPublishVerifyDuration: Volatile.Read(ref _postPublishVerifyCount) > 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _postPublishVerifyTicks))) : (TimeSpan?)null,
            TwoStageStagingDuration: Volatile.Read(ref _twoStageStagingCount) > 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _twoStageStagingTicks))) : (TimeSpan?)null,
            RollbackAndRecoveryDuration: Volatile.Read(ref _rollbackRecoveryCount) > 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _rollbackRecoveryTicks))) : (TimeSpan?)null,
            UploadSubPhaseStats: BuildUploadSubPhaseStatsSnapshot(),
            CommitOutcomeVerificationDuration: Volatile.Read(ref _commitOutcomeVerifyCount) > 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _commitOutcomeVerifyTicks))) : (TimeSpan?)null,
            TempCleanupDuration: Volatile.Read(ref _tempCleanupCount) > 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _tempCleanupTicks))) : (TimeSpan?)null,
            WireFtpReplyCount: Volatile.Read(ref _wireFtpReplyCount),
            AutoCommandNoCheckUploads: Volatile.Read(ref _autoCommandNoCheckUploads),
            AutoCommandRawMlstHits: Volatile.Read(ref _autoCommandRawMlstHits),
            WireFtpCommandCount: Volatile.Read(ref _wireFtpCommandCount),
            WireFtpSuccessReplyCount: Volatile.Read(ref _wireFtpSuccessReplyCount),
            WireFtpTransientErrorReplyCount: Volatile.Read(ref _wireFtpTransientErrorReplyCount),
            WireFtpPermanentErrorReplyCount: Volatile.Read(ref _wireFtpPermanentErrorReplyCount),
            NoCheckAttempts: Volatile.Read(ref _noCheckAttempts),
            NoCheckSucceeded: Volatile.Read(ref _noCheckSucceeded),
            NoCheckFallbacks: Volatile.Read(ref _noCheckFallbacks),
            RawMlstAttempts: Volatile.Read(ref _rawMlstAttempts),
            RawMlstSucceeded: Volatile.Read(ref _rawMlstSucceeded),
            RawMlstNotFound: Volatile.Read(ref _rawMlstNotFound),
            RawMlstFallbacks: Volatile.Read(ref _rawMlstFallbacks),
            RawMlstFailed: Volatile.Read(ref _rawMlstFailed));
    }

    private IReadOnlyDictionary<string, UploadSubPhaseStat>? BuildUploadSubPhaseStatsSnapshot()
    {
        if (_uploadSubPhaseOutcomeStats.IsEmpty) return null;
        var dict = new Dictionary<string, UploadSubPhaseStat>(StringComparer.Ordinal);
        foreach (var kv in _uploadSubPhaseOutcomeStats)
        {
            long ticks = Interlocked.Read(ref kv.Value[0]);
            int ok = (int)Math.Min(int.MaxValue, Interlocked.Read(ref kv.Value[1]));
            int fail = (int)Math.Min(int.MaxValue, Interlocked.Read(ref kv.Value[2]));
            int cancel = (int)Math.Min(int.MaxValue, Interlocked.Read(ref kv.Value[3]));
            if (ok + fail + cancel > 0)
            {
                dict[kv.Key] = new UploadSubPhaseStat(TimeSpan.FromTicks(Math.Max(0, ticks)), ok, fail, cancel);
            }
        }
        return dict.Count > 0 ? dict : null;
    }

    private void UpdatePeakActiveWorkersAtomic(int safe)
    {
        if (safe <= 0) return;
        int prev;
        do
        {
            prev = Volatile.Read(ref _maxActiveWorkers);
            if (safe <= prev) break;
        } while (Interlocked.CompareExchange(ref _maxActiveWorkers, safe, prev) != prev);
    }

    /// <summary>
    /// P2-01 (v1.7.8): 最新状態の管理と時系列ワーカー稼働履歴を分離する。
    /// ・最新状態 (_latestProcessingWorkers) は sequence &gt; _latestProcessingSeq のときのみ更新（古い通知による上書きゼロ）。
    /// ・現在ウィンドウ内の順序逆転到着 (例: seq=1, seq=3 の後に seq=2 が到着) は破棄せず履歴バッファへ保持し、
    ///   ウィンドウ確定時にシーケンス順へソートして真の最小値・最大値・時間加重平均を正確に再現する。
    /// ・すでに確定済みウィンドウの過去シーケンス (sequence &lt;= _windowStartProcessingSeq) が現在ウィンドウ内時刻で遅延到着した場合は
    ///   保守的に _windowSawLatePastEvent を立てて当該ウィンドウを評価・学習から除外する。
    /// </summary>
    public bool RecordProcessingWorkersChangedSequenced(long sequence, double observedElapsedSec, int processingWorkers)
    {
        int safe = Math.Max(0, processingWorkers);
        double eventSec = observedElapsedSec >= 0.0 ? observedElapsedSec : Math.Max(0.0, _elapsedProvider().TotalSeconds);
        lock (_sync)
        {
            UpdatePeakActiveWorkersAtomic(safe);
            if (sequence > 0)
            {
                if (sequence > _latestProcessingSeq)
                {
                    _latestProcessingSeq = sequence;
                    _latestProcessingWorkers = safe;
                    _hasLatestProcessingWorkers = true;
                }

                if (sequence <= _windowStartProcessingSeq)
                {
                    // sequence == _windowStartProcessingSeq はウィンドウ開始スナップショット自体として既に反映済みのため除外。
                    // それより古い過去シーケンスが現在ウィンドウ内時刻で遅延到着した場合のみ不整合フラグを立てる。
                    if (sequence < _windowStartProcessingSeq && _atomicWindowInitialized && eventSec > _atomicWindowStartSec + 1e-9)
                    {
                        _windowSawLatePastEvent = true;
                    }
                    return false;
                }

                if (!_windowSeenProcessingSeqs.Add(sequence))
                {
                    return false;
                }

                _windowProcessingEvents.Add(new ProcessingWorkerHistoryEvent(sequence, eventSec, safe));
                return true;
            }

            // 非シーケンス呼び出し互換（シーケンスイベント未稼働時のみ履歴追加）
            if (_latestProcessingSeq == 0)
            {
                _latestProcessingWorkers = safe;
                _hasLatestProcessingWorkers = true;
                _windowProcessingEvents.Add(new ProcessingWorkerHistoryEvent(0, eventSec, safe));
            }
            return true;
        }
    }

    /// <summary>
    /// P2-02 (v1.6.4) / P2-01 (v1.7.8): 実処理中ワーカー数の変化を記録する。
    /// シーケンス付き通知が稼働中の場合はポーリング由来の非シーケンス値で時系列履歴を汚染しない。
    /// </summary>
    public void RecordProcessingWorkersChanged(int processingWorkers)
    {
        int safe = Math.Max(0, processingWorkers);
        UpdatePeakActiveWorkersAtomic(safe);
        double nowSec = Math.Max(0.0, _elapsedProvider().TotalSeconds);
        lock (_sync)
        {
            if (_latestProcessingSeq > 0) return;
            _latestProcessingWorkers = safe;
            _hasLatestProcessingWorkers = true;
            _windowProcessingEvents.Add(new ProcessingWorkerHistoryEvent(0, nowSec, safe));
        }
    }

    public void RecordActiveWorkersSample(int activeWorkers)
        => RecordProcessingWorkersChanged(activeWorkers);

    private void ReplayWindowProcessingHistoryUnlocked(
        double windowStartSec,
        double windowEndSec,
        int fallbackCurrentWorkers,
        long? expectedProcessingSequence,
        out int minProc,
        out int maxProc,
        out int endProc,
        out double twAvgProc,
        out int sampleCount,
        out bool hasConsistentHistory,
        out long maxSeqInWindow)
    {
        hasConsistentHistory = !_windowSawLatePastEvent;
        maxSeqInWindow = _windowStartProcessingSeq;

        var events = _windowProcessingEvents.Count > 1
            ? new List<ProcessingWorkerHistoryEvent>(_windowProcessingEvents)
            : _windowProcessingEvents;
        if (_windowProcessingEvents.Count > 1)
        {
            events.Sort((a, b) =>
            {
                if (a.Sequence > 0 && b.Sequence > 0)
                {
                    int c = a.Sequence.CompareTo(b.Sequence);
                    if (c != 0) return c;
                }
                return a.ElapsedSec.CompareTo(b.ElapsedSec);
            });
        }

        // シーケンス連続性検証（欠番ギャップまたは未到着通知がある場合は保守的に履歴不整合とする）
        bool hasAnySequenced = _latestProcessingSeq > 0 || (expectedProcessingSequence.HasValue && expectedProcessingSequence.Value > 0);
        long prevSeq = _windowStartProcessingSeq;
        for (int i = 0; i < events.Count; i++)
        {
            long s = events[i].Sequence;
            if (s > 0)
            {
                hasAnySequenced = true;
                if (s != prevSeq + 1)
                {
                    hasConsistentHistory = false;
                }
                prevSeq = s;
                if (s > maxSeqInWindow) maxSeqInWindow = s;
            }
        }
        if (expectedProcessingSequence.HasValue && expectedProcessingSequence.Value > maxSeqInWindow)
        {
            hasConsistentHistory = false;
        }

        // 時系列リプレイによる厳密な時間加重平均・最小・最大・終了時実稼働数の算出
        double cursorSec = windowStartSec;
        bool hasObserved = _windowHasStartWorkers;
        int curWorkers = _windowHasStartWorkers ? _windowStartWorkers : Math.Max(0, fallbackCurrentWorkers);
        int minW = hasObserved ? curWorkers : int.MaxValue;
        int maxW = hasObserved ? curWorkers : 0;
        double weightedSum = 0.0;
        double weightedDur = 0.0;
        int samples = hasObserved ? 1 : 0;

        for (int i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            double evSec = Math.Clamp(ev.ElapsedSec, cursorSec, Math.Max(cursorSec, windowEndSec));
            if (hasObserved && evSec > cursorSec)
            {
                double dtSeg = evSec - cursorSec;
                weightedSum += curWorkers * dtSeg;
                weightedDur += dtSeg;
            }
            cursorSec = evSec;
            curWorkers = ev.Workers;
            if (!hasObserved)
            {
                hasObserved = true;
                minW = curWorkers;
                maxW = curWorkers;
            }
            else
            {
                if (curWorkers < minW) minW = curWorkers;
                if (curWorkers > maxW) maxW = curWorkers;
            }
            samples++;
        }

        if (!hasObserved)
        {
            curWorkers = Math.Max(0, fallbackCurrentWorkers);
            minW = curWorkers;
            maxW = curWorkers;
            samples = 1;
        }

        if (windowEndSec > cursorSec)
        {
            double dtTail = windowEndSec - cursorSec;
            weightedSum += curWorkers * dtTail;
            weightedDur += dtTail;
        }

        // 非シーケンス互換経路のみ、ウィンドウ終了時の引数ワーカー数を反映（シーケンス稼働中は履歴上の最新状態を保護）
        if (!hasAnySequenced)
        {
            int fb = Math.Max(0, fallbackCurrentWorkers);
            if (fb < minW) minW = fb;
            if (fb > maxW) maxW = fb;
            curWorkers = fb;
        }

        endProc = curWorkers;
        minProc = minW == int.MaxValue ? curWorkers : minW;
        maxProc = maxW;
        twAvgProc = weightedDur > 0.0001 ? weightedSum / weightedDur : endProc;
        sampleCount = samples;
    }

    private void ResetWindowStateUnlocked(
        double nowSec,
        long nowBytes,
        long nowMeasuredBytes,
        int nowFiles,
        int? currentProcessingWorkers,
        long? nextStartProcessingSeq = null)
    {
        _atomicWindowInitialized = true;
        _atomicWindowStartSec = nowSec;
        _atomicWindowStartBytes = nowBytes;
        _atomicWindowStartMeasuredBytes = nowMeasuredBytes;
        _atomicWindowStartFiles = nowFiles;
        _windowHadRetryOrRollback = _activeRecoveryPreservationCount > 0;
        _windowBucketCounts[FileSizeBucket.Small] = 0;
        _windowBucketCounts[FileSizeBucket.Medium] = 0;
        _windowBucketCounts[FileSizeBucket.Large] = 0;
        _windowBucketCounts[FileSizeBucket.Huge] = 0;
        _windowCompletedFiles = 0;
        _windowProcessingEvents.Clear();
        _windowSeenProcessingSeqs.Clear();
        _windowSawLatePastEvent = false;

        // P2-01 (v1.7.9): シーケンス番号と実稼働ワーカー数を常に同一時点の不可分な組として管理する。
        // モニターが既に新しいシーケンス (_latestProcessingSeq) を受信済みの場合、古いスナップショットのワーカー数と
        // 最新シーケンス番号を組み合わせて不整合な基準値を作ることを構造的に禁止する。
        if (nextStartProcessingSeq.HasValue)
        {
            long callerSeq = nextStartProcessingSeq.Value;
            if (callerSeq > _latestProcessingSeq)
            {
                _latestProcessingSeq = callerSeq;
                if (currentProcessingWorkers.HasValue)
                {
                    _latestProcessingWorkers = Math.Max(0, currentProcessingWorkers.Value);
                    _hasLatestProcessingWorkers = true;
                }
            }
            else if (callerSeq == _latestProcessingSeq && !_hasLatestProcessingWorkers && currentProcessingWorkers.HasValue)
            {
                _latestProcessingWorkers = Math.Max(0, currentProcessingWorkers.Value);
                _hasLatestProcessingWorkers = true;
            }
            // callerSeq < _latestProcessingSeq の場合は古い引数を破棄し、最新ペア (_latestProcessingSeq, _latestProcessingWorkers) を維持
            _windowStartProcessingSeq = _latestProcessingSeq;
            _windowHasStartWorkers = _hasLatestProcessingWorkers;
            _windowStartWorkers = _hasLatestProcessingWorkers ? _latestProcessingWorkers : 0;
        }
        else if (_latestProcessingSeq > 0)
        {
            // シーケンス稼働中の非シーケンスリセットは最新ペアを維持し、不整合な引数混入を防止
            _windowStartProcessingSeq = _latestProcessingSeq;
            _windowHasStartWorkers = _hasLatestProcessingWorkers;
            _windowStartWorkers = _hasLatestProcessingWorkers ? _latestProcessingWorkers : 0;
        }
        else
        {
            _windowStartProcessingSeq = 0;
            if (currentProcessingWorkers.HasValue)
            {
                int cur = Math.Max(0, currentProcessingWorkers.Value);
                _windowHasStartWorkers = true;
                _windowStartWorkers = cur;
                _latestProcessingWorkers = cur;
                _hasLatestProcessingWorkers = true;
            }
            else
            {
                _windowHasStartWorkers = false;
                _windowStartWorkers = 0;
            }
        }
        _windowStartCompressionEpoch = _currentCompressionEpoch;
    }

    /// <summary>
    /// P2-01 (v1.6.4) / P2-01 (v1.7.8 / v1.7.9): サーバー制限による減速直後や安定化待機中に、評価区間の基準値（時刻・バイト・件数・集計・シーケンス）を
    /// 単一ロック内で原子的に最新値へリセットし、古いスナップショットと最新シーケンスの不整合混在を完全に防止する。
    /// </summary>
    public void ResetPerformanceWindowBaseline(int currentProcessingWorkers, long? currentProcessingSequence = null)
    {
        double nowSec = Math.Max(0.0, _elapsedProvider().TotalSeconds);
        lock (_sync)
        {
            long nowBytes = Interlocked.Read(ref _transferredBytes);
            long nowMeasuredBytes = Interlocked.Read(ref _measuredThroughputBytes);
            int nowFiles = Volatile.Read(ref _completedFiles);
            ResetWindowStateUnlocked(nowSec, nowBytes, nowMeasuredBytes, nowFiles, currentProcessingWorkers, currentProcessingSequence);
        }
    }

    /// <summary>
    /// P2-01 (v1.7.9): モニターロック内でワーカープールのライブスナップショット (Sequence, ElapsedSec, ProcessingWorkers) を
    /// 直接取得し、同一時点の組でウィンドウ基準値を原子リセットする。
    /// </summary>
    public void ResetPerformanceWindowBaselineFromLiveSnapshot(
        Func<(long Sequence, double ElapsedSec, int ProcessingWorkers)> captureLiveProcessingSnapshot)
    {
        if (captureLiveProcessingSnapshot == null) return;
        lock (_sync)
        {
            double nowSec = Math.Max(0.0, _elapsedProvider().TotalSeconds);
            var live = captureLiveProcessingSnapshot();
            double resetSec = live.ElapsedSec >= 0.0 ? Math.Max(nowSec, live.ElapsedSec) : nowSec;
            long nowBytes = Interlocked.Read(ref _transferredBytes);
            long nowMeasuredBytes = Interlocked.Read(ref _measuredThroughputBytes);
            int nowFiles = Volatile.Read(ref _completedFiles);
            ResetWindowStateUnlocked(resetSec, nowBytes, nowMeasuredBytes, nowFiles, Math.Max(0, live.ProcessingWorkers), live.Sequence > 0 ? live.Sequence : (long?)null);
        }
    }

    /// <summary>
    /// P2-02 (v1.7.6) / P2-01 (v1.7.8): 圧縮状態世代が変化した時点で即座に旧世代の計測ウィンドウを無効化・リセットする。
    /// 未計測状態と実稼働状態を厳密維持し、偽の 0 混入を防止する。
    /// </summary>
    public void NotifyCompressionEpochChanged(long compressionEpoch, int? currentProcessingWorkers = null, long? currentProcessingSequence = null)
    {
        double nowSec = Math.Max(0.0, _elapsedProvider().TotalSeconds);
        lock (_sync)
        {
            if (compressionEpoch > 0)
            {
                if (compressionEpoch <= _currentCompressionEpoch) return;
                _currentCompressionEpoch = compressionEpoch;
            }
            else
            {
                _currentCompressionEpoch++;
            }
            long nowBytes = Interlocked.Read(ref _transferredBytes);
            long nowMeasuredBytes = Interlocked.Read(ref _measuredThroughputBytes);
            int nowFiles = Volatile.Read(ref _completedFiles);
            int? preservedWorkers = currentProcessingWorkers ?? (_hasLatestProcessingWorkers ? _latestProcessingWorkers : (int?)null);
            ResetWindowStateUnlocked(nowSec, nowBytes, nowMeasuredBytes, nowFiles, preservedWorkers, currentProcessingSequence);
        }
    }

    private FileSizeBucket ResolveCurrentWindowDominantBucketUnlocked()
    {
        if (_windowCompletedFiles > 0)
        {
            FileSizeBucket winDom = FileSizeBucket.Small;
            int maxCnt = -1;
            foreach (var kv in _windowBucketCounts)
            {
                if (kv.Value > maxCnt) { maxCnt = kv.Value; winDom = kv.Key; }
            }
            return winDom;
        }
        // P2-06 (v1.6.4): 完了 0 件の区間でも、現在転送中ジョブのサイズ区分（バイト量最大区分）を優先判定する
        if (_inFlightJobCount > 0)
        {
            FileSizeBucket flightDom = FileSizeBucket.Small;
            long maxFlightBytes = -1;
            foreach (var kv in _inFlightBucketBytes)
            {
                if (_inFlightBucketCounts[kv.Key] > 0 && kv.Value > maxFlightBytes)
                {
                    maxFlightBytes = kv.Value;
                    flightDom = kv.Key;
                }
            }
            if (maxFlightBytes >= 0) return flightDom;
        }
        return GetDominantSizeBucketUnlocked();
    }

    /// <summary>
    /// P2-01 &amp; P2-02 &amp; P2-06 (v1.6.4):
    /// 単一ロック内で評価区間の経過時間・転送バイト増分・完了ファイル増分・ウィンドウサイズ構成（転送中ジョブ含む）・
    /// 時間加重平均の実処理ワーカー数を原子的に取得し、同時に次ウィンドウへ切り替える。
    /// minWindowDuration 未満であれば基準値を一切動かさず false を返す。
    /// </summary>
    public bool TryConsumeAtomicPerformanceWindow(
        TimeSpan minWindowDuration,
        int currentProcessingWorkers,
        bool forceResetOnly,
        out AtomicPerformanceWindowSnapshot snapshot,
        long? expectedCompressionEpoch = null,
        long? expectedProcessingSequence = null,
        Func<(long Sequence, double ElapsedSec, int ProcessingWorkers)>? captureLiveProcessingSnapshot = null)
    {
        lock (_sync)
        {
            double nowSec = Math.Max(0.0, _elapsedProvider().TotalSeconds);
            int curProc = Math.Max(0, currentProcessingWorkers);
            long? effectiveExpectedSeq = expectedProcessingSequence;

            // P2-01 (v1.7.9): モニターロック内でワーカープールのライブスナップショットを直接取得し、
            // スナップショット取得とウィンドウ確定・リセットの間に未通知の状態変化が割り込む余地を根絶する
            if (captureLiveProcessingSnapshot != null)
            {
                var live = captureLiveProcessingSnapshot();
                if (live.ElapsedSec >= 0.0)
                {
                    nowSec = Math.Max(nowSec, live.ElapsedSec);
                }
                curProc = Math.Max(0, live.ProcessingWorkers);
                effectiveExpectedSeq = live.Sequence > 0 ? live.Sequence : effectiveExpectedSeq;
            }

            long nowBytes = Interlocked.Read(ref _transferredBytes);
            long nowMeasuredBytes = Interlocked.Read(ref _measuredThroughputBytes);
            int nowFiles = Volatile.Read(ref _completedFiles);
            long endEpoch = expectedCompressionEpoch.HasValue
                ? Math.Max(_currentCompressionEpoch, expectedCompressionEpoch.Value)
                : _currentCompressionEpoch;

            if (!_atomicWindowInitialized || forceResetOnly)
            {
                _currentCompressionEpoch = endEpoch;
                ResetWindowStateUnlocked(nowSec, nowBytes, nowMeasuredBytes, nowFiles, curProc, effectiveExpectedSeq);
                snapshot = default!;
                return false;
            }

            long startEpoch = _windowStartCompressionEpoch;
            double dt = nowSec - _atomicWindowStartSec;
            if (dt < minWindowDuration.TotalSeconds)
            {
                if (startEpoch != endEpoch)
                {
                    _currentCompressionEpoch = endEpoch;
                    ResetWindowStateUnlocked(nowSec, nowBytes, nowMeasuredBytes, nowFiles, curProc, effectiveExpectedSeq);
                }
                snapshot = default!;
                return false;
            }

            ReplayWindowProcessingHistoryUnlocked(
                _atomicWindowStartSec,
                nowSec,
                curProc,
                effectiveExpectedSeq,
                out int minProc,
                out int maxProc,
                out int endProc,
                out double twAvgProc,
                out _,
                out bool hasConsistentHistory,
                out long maxSeqInWindow);

            long deltaBytes = Math.Max(0, nowMeasuredBytes - _atomicWindowStartMeasuredBytes);
            int deltaFiles = Math.Max(0, nowFiles - _atomicWindowStartFiles);
            bool hadRetryOrRollback = _windowHadRetryOrRollback || _activeRecoveryPreservationCount > 0;
            FileSizeBucket domBucket = ResolveCurrentWindowDominantBucketUnlocked();

            snapshot = new AtomicPerformanceWindowSnapshot(
                StartElapsedSec: _atomicWindowStartSec,
                EndElapsedSec: nowSec,
                DurationSec: dt,
                StartBytes: _atomicWindowStartBytes,
                EndBytes: nowBytes,
                DeltaBytes: deltaBytes,
                StartCompletedFiles: _atomicWindowStartFiles,
                EndCompletedFiles: nowFiles,
                DeltaFiles: deltaFiles,
                DominantBucket: domBucket,
                CurrentProcessingWorkers: endProc,
                MinProcessingWorkers: minProc,
                MaxProcessingWorkers: maxProc,
                TimeWeightedAverageProcessingWorkers: twAvgProc,
                CompletedFilesInWindow: _windowCompletedFiles,
                InFlightJobCount: _inFlightJobCount,
                StartCompressionEpoch: startEpoch,
                EndCompressionEpoch: endEpoch,
                HasConsistentWorkerHistory: hasConsistentHistory,
                HasRetryOrRollbackInWindow: hadRetryOrRollback);

            // P2-01 (v1.7.11): 同一ロック内で前区間の終了値 nowMeasuredBytes をそのまま次区間の開始値へ引き継ぎ、
            // 境界でのバイト欠落・重複ゼロを厳格に保証する
            _currentCompressionEpoch = endEpoch;
            if (effectiveExpectedSeq.HasValue && effectiveExpectedSeq.Value > maxSeqInWindow)
            {
                ResetWindowStateUnlocked(nowSec, nowBytes, nowMeasuredBytes, nowFiles, curProc, effectiveExpectedSeq.Value);
            }
            else
            {
                ResetWindowStateUnlocked(nowSec, nowBytes, nowMeasuredBytes, nowFiles, endProc, maxSeqInWindow > 0 ? maxSeqInWindow : (long?)null);
            }
            return true;
        }
    }

    public PerformanceWindowObservation CaptureWindowObservation(int currentActiveWorkers, bool resetAfterCapture)
    {
        double nowSec = Math.Max(0.0, _elapsedProvider().TotalSeconds);
        lock (_sync)
        {
            int curAct = Math.Max(0, currentActiveWorkers);
            ReplayWindowProcessingHistoryUnlocked(
                _atomicWindowStartSec,
                nowSec,
                curAct,
                expectedProcessingSequence: null,
                out int minAct,
                out int maxAct,
                out _,
                out double avgAct,
                out int samples,
                out _,
                out long maxSeq);
            int winFiles = _windowCompletedFiles;
            FileSizeBucket winDom = ResolveCurrentWindowDominantBucketUnlocked();

            if (resetAfterCapture)
            {
                long nowBytes = Interlocked.Read(ref _transferredBytes);
                long nowMeasuredBytes = Interlocked.Read(ref _measuredThroughputBytes);
                int nowFiles = Volatile.Read(ref _completedFiles);
                ResetWindowStateUnlocked(nowSec, nowBytes, nowMeasuredBytes, nowFiles, curAct, maxSeq > 0 ? maxSeq : (long?)null);
            }

            return new PerformanceWindowObservation(winDom, minAct, avgAct, samples, winFiles, maxAct);
        }
    }

    public void SampleProcessMemorySafe()
    {
        try
        {
            long ws = Environment.WorkingSet;
            long prev;
            do
            {
                prev = Interlocked.Read(ref _peakWorkingSetBytes);
                if (ws <= prev) break;
            } while (Interlocked.CompareExchange(ref _peakWorkingSetBytes, ws, prev) != prev);
        }
        catch { }
    }

    public TransferLiveMetricsSnapshot CaptureLiveSnapshot(
        int targetWorkers,
        int activeWorkers,
        int connectingWorkers,
        int reconnectingWorkers,
        int retiringWorkers,
        AutoTurboPhaseState turboState,
        int processingWorkers = -1)
    {
        // P2-02 (v1.6.4): 処理中ワーカー数が明示されている場合は接続済み待機数を混ぜず、実処理数だけを時間加重サンプルへ記録
        int sampleProc = processingWorkers >= 0 ? processingWorkers : activeWorkers;
        RecordProcessingWorkersChanged(sampleProc);
        if (activeWorkers > 0)
        {
            int prev;
            do
            {
                prev = Volatile.Read(ref _maxActiveWorkers);
                if (activeWorkers <= prev) break;
            } while (Interlocked.CompareExchange(ref _maxActiveWorkers, activeWorkers, prev) != prev);
        }
        SampleProcessMemorySafe();

        TimeSpan elapsed = _elapsedProvider();
        double elapsedSec = Math.Max(0.001, elapsed.TotalSeconds);
        long bytes = Interlocked.Read(ref _transferredBytes);
        int comp = Volatile.Read(ref _completedFiles);
        int skip = Volatile.Read(ref _skippedFiles);
        int fail = Volatile.Read(ref _failedFiles);

        double avgMBps = bytes / (1024.0 * 1024.0) / elapsedSec;
        double avgFps = comp / elapsedSec;

        double instantMBps = avgMBps;
        double movingMBps = avgMBps;
        double instantFps = avgFps;

        lock (_sync)
        {
            var curPt = new WindowPoint(elapsedSec, bytes, comp);
            WindowPoint? lastPt = _ring.Count > 0 ? _ring.Last() : null;
            if (lastPt.HasValue && (elapsedSec - lastPt.Value.ElapsedSeconds) >= 0.25)
            {
                double dt = elapsedSec - lastPt.Value.ElapsedSeconds;
                instantMBps = Math.Max(0, bytes - lastPt.Value.TotalBytes) / (1024.0 * 1024.0) / dt;
                instantFps = Math.Max(0, comp - lastPt.Value.CompletedFiles) / dt;
                _ring.Enqueue(curPt);
                while (_ring.Count > 12) _ring.Dequeue();
            }

            if (_ring.Count >= 2)
            {
                var oldest = _ring.Peek();
                double span = elapsedSec - oldest.ElapsedSeconds;
                if (span >= 0.5)
                {
                    movingMBps = Math.Max(0, bytes - oldest.TotalBytes) / (1024.0 * 1024.0) / span;
                }
            }

            double peakCandidateMB = Math.Max(movingMBps, instantMBps);
            if (peakCandidateMB > _peakMBps) _peakMBps = peakCandidateMB;
            if (instantFps > _peakFilesPerSec) _peakFilesPerSec = instantFps;
            if (avgFps > _peakFilesPerSec) _peakFilesPerSec = avgFps;

            return new TransferLiveMetricsSnapshot(
                Elapsed: elapsed,
                InstantMBps: instantMBps,
                MovingAverageMBps: movingMBps,
                AverageMBps: avgMBps,
                PeakMBps: _peakMBps,
                InstantFilesPerSec: instantFps,
                AverageFilesPerSec: avgFps,
                TargetWorkers: targetWorkers,
                ActiveWorkers: activeWorkers,
                ConnectingWorkers: connectingWorkers,
                ReconnectingWorkers: reconnectingWorkers,
                RetiringWorkers: retiringWorkers,
                CompletedFiles: comp,
                SkippedFiles: skip,
                FailedFiles: fail,
                TransferredBytes: bytes,
                RetryCount: Volatile.Read(ref _retryCount),
                ThrottleHitCount: Volatile.Read(ref _throttleHitCount),
                TurboState: turboState,
                CompressionStatus: _compressionSummary,
                ProcessingWorkers: processingWorkers >= 0 ? processingWorkers : activeWorkers);
        }
    }

    private FileSizeBucket GetDominantSizeBucketUnlocked()
    {
        int totalCompleted = _bucketCounts[FileSizeBucket.Small] + _bucketCounts[FileSizeBucket.Medium] + _bucketCounts[FileSizeBucket.Large] + _bucketCounts[FileSizeBucket.Huge];
        if (totalCompleted == 0 && _inFlightJobCount > 0)
        {
            FileSizeBucket fDom = FileSizeBucket.Small;
            long maxB = -1;
            foreach (var kv in _inFlightBucketBytes)
            {
                if (_inFlightBucketCounts[kv.Key] > 0 && kv.Value > maxB)
                {
                    maxB = kv.Value;
                    fDom = kv.Key;
                }
            }
            if (maxB >= 0) return fDom;
        }
        FileSizeBucket dom = FileSizeBucket.Small;
        int maxCnt = -1;
        foreach (var kv in _bucketCounts)
        {
            if (kv.Value > maxCnt) { maxCnt = kv.Value; dom = kv.Key; }
        }
        return dom;
    }

    public FileSizeBucket GetDominantSizeBucket()
    {
        lock (_sync) return GetDominantSizeBucketUnlocked();
    }

    public TransferPerformanceReport BuildFinalReport(
        int finalTargetWorkers,
        int? optimalWorkersCandidate = null,
        double? baselineInitialMBps = null,
        double? optimalMBps = null,
        double? speedImprovementPercent = null,
        int? completedOverride = null,
        int? skippedOverride = null,
        int? failedOverride = null,
        long? transferredBytesOverride = null,
        int? maxActiveWorkersOverride = null,
        int? canceledOverride = null,
        string? speedImprovementBasis = null,
        int scanErrorCount = 0,
        TransferPerformanceReport? backupPerformanceReport = null,
        int optimizationChangeCount = 0)
    {
        SampleProcessMemorySafe();
        TimeSpan monitorElapsed = _elapsedProvider();
        if (monitorElapsed < TimeSpan.Zero) monitorElapsed = TimeSpan.Zero;
        TimeSpan priorSequential;
        lock (_sync)
        {
            priorSequential = _priorSequentialWallDuration;
        }
        TimeSpan wall = _usesSharedSessionElapsed ? monitorElapsed : (monitorElapsed + priorSequential);
        if (wall < priorSequential) wall = priorSequential;
        // P2-05 (v1.6.4): セッション開始時刻を明示受領した場合はそのまま使用し、
        // そうでない場合は事前工程分だけ開始時刻を遡ることで FinishedAtUtc の未来ズレを根絶する
        DateTime effectiveStartUtc = _startedAtIsSessionStart ? _startedAtUtc : (_startedAtUtc - priorSequential);
        DateTime effectiveFinishUtc = effectiveStartUtc + wall;
        double secs = Math.Max(0.001, wall.TotalSeconds);

        int comp = completedOverride ?? Volatile.Read(ref _completedFiles);
        int skip = skippedOverride ?? Volatile.Read(ref _skippedFiles);
        int baseFail = failedOverride ?? Volatile.Read(ref _failedFiles);
        int safeScanErr = Math.Max(0, scanErrorCount);
        int totalFail = baseFail + safeScanErr;
        int canc = canceledOverride ?? Volatile.Read(ref _canceledFiles);
        long bytes = transferredBytesOverride ?? Interlocked.Read(ref _transferredBytes);
        int maxAct = Math.Max(maxActiveWorkersOverride ?? 0, Volatile.Read(ref _maxActiveWorkers));
        int retries = Volatile.Read(ref _retryCount);
        int reconns = Volatile.Read(ref _reconnectCount);
        int throttles = Volatile.Read(ref _throttleHitCount);
        TimeSpan throttleWait = TimeSpan.FromTicks(Interlocked.Read(ref _globalThrottleWaitTicks));

        double avgMBps = wall.TotalSeconds > 0.001 ? bytes / (1024.0 * 1024.0) / secs : 0.0;
        double avgFps = wall.TotalSeconds > 0.001 ? comp / secs : 0.0;
        int attemptedTotal = Math.Max(1, comp + totalFail);
        double failRate = (totalFail * 100.0) / attemptedTotal;
        double retryRate = (retries * 100.0) / Math.Max(1, comp + baseFail + skip);

        lock (_sync)
        {
            double peakMB = Math.Max(_peakMBps, avgMBps);
            double peakFps = Math.Max(_peakFilesPerSec, avgFps);
            return new TransferPerformanceReport(
                StartedAtUtc: effectiveStartUtc,
                FinishedAtUtc: effectiveFinishUtc,
                TotalWallDuration: wall,
                ProtocolName: _protocolName,
                Direction: _direction,
                AutoTurboEnabled: _autoTurboEnabled,
                BackupEnabled: _backupEnabled,
                TotalJobs: Math.Max(_totalJobs, comp + skip + totalFail + canc),
                CompletedFiles: comp,
                SkippedFiles: skip,
                FailedFiles: totalFail,
                TransferredBytes: bytes,
                AverageMBps: avgMBps,
                PeakObservedMBps: peakMB,
                AverageFilesPerSec: avgFps,
                PeakObservedFilesPerSec: peakFps,
                InitialWorkers: _initialWorkers,
                MaxActiveWorkers: maxAct,
                FinalTargetWorkers: Math.Max(1, finalTargetWorkers),
                OptimalWorkersCandidate: optimalWorkersCandidate,
                BaselineInitialMBps: baselineInitialMBps,
                OptimalMBps: optimalMBps,
                SpeedImprovementPercent: speedImprovementPercent,
                RetryCount: retries,
                ReconnectCount: reconns,
                ThrottleHitCount: throttles,
                TotalGlobalThrottleWait: throttleWait,
                FailureRatePercent: failRate,
                RetryRatePercent: retryRate,
                DominantSizeBucket: GetDominantSizeBucketUnlocked(),
                FileCountsBySizeBucket: new Dictionary<FileSizeBucket, int>(_bucketCounts),
                PhaseWallDurations: new Dictionary<TransferPhaseKind, TimeSpan>(_phaseDurations),
                PeakWorkingSetBytes: Interlocked.Read(ref _peakWorkingSetBytes),
                CompressionSummary: _compressionSummary,
                RetriedBytes: Interlocked.Read(ref _retriedBytes),
                CanceledFiles: canc,
                DiscardedBytes: Interlocked.Read(ref _discardedBytes),
                SpeedImprovementBasis: speedImprovementBasis,
                WorkerSubPhaseDurations: new Dictionary<TransferPhaseKind, TimeSpan>(_workerSubPhaseDurations),
                ScanErrorCount: safeScanErr,
                BackupPerformanceReport: backupPerformanceReport,
                OptimizationChangeCount: Math.Max(0, optimizationChangeCount),
                CompressionTelemetry: _compressionTelemetry,
                DetailedDiagnostics: SnapshotDetailedDiagnostics(bytes),
                AutoPipeline: _autoPipelineDiagnostics,
            AutoRecovery2: _autoRecovery2Diagnostics,
                AutoCommand2: _autoCommand2Diagnostics,
            AutoRecovery3: _autoRecovery3Diagnostics);
        }
    }
}

/// <summary>
/// v1.6.0: ローカル専用・サーバー別性能学習プロファイルキャッシュ（認証情報一切非保持・TTL 60分）。
/// </summary>
public sealed record SitePerformanceProfile(
    string SiteKey,
    EncryptionOption Protocol,
    string Direction,
    bool BackupEnabled,
    FileSizeBucket DominantSizeBucket,
    int OptimalWorkers,
    double AverageMBps,
    double AverageFilesPerSec,
    int ConfidenceSamples,
    DateTime MeasuredAtUtc,
    bool CompressionActive = false);

public sealed class SitePerformanceProfileCache
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(60);

    private readonly ConcurrentDictionary<string, SitePerformanceProfile> _profiles = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl;
    private readonly Func<DateTime> _utcNowProvider;

    public SitePerformanceProfileCache(TimeSpan? ttl = null, Func<DateTime>? utcNowProvider = null)
    {
        _ttl = ttl is { } t && t > TimeSpan.Zero ? t : DefaultTtl;
        _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    private static string BuildProfileKey(string siteKey, string direction, bool backupEnabled, FileSizeBucket bucket, bool compressionActive)
        => $"{siteKey.Trim()}|{direction}|{backupEnabled}|{bucket}|{compressionActive}";

    public bool TryGetProfile(string? siteKey, string direction, bool backupEnabled, FileSizeBucket bucket, out SitePerformanceProfile profile, bool compressionActive = false)
    {
        profile = null!;
        if (string.IsNullOrWhiteSpace(siteKey)) return false;
        string key = BuildProfileKey(siteKey, direction, backupEnabled, bucket, compressionActive);
        if (!_profiles.TryGetValue(key, out var found)) return false;
        if (_utcNowProvider() - found.MeasuredAtUtc > _ttl)
        {
            _profiles.TryRemove(key, out _);
            return false;
        }
        profile = found;
        return true;
    }

    public void RecordProfile(SitePerformanceProfile profile)
    {
        if (profile == null || string.IsNullOrWhiteSpace(profile.SiteKey) || profile.OptimalWorkers < 1) return;
        string key = BuildProfileKey(profile.SiteKey, profile.Direction, profile.BackupEnabled, profile.DominantSizeBucket, profile.CompressionActive);
        _profiles[key] = profile with { MeasuredAtUtc = _utcNowProvider() };
    }

    public void Clear(string? siteKey = null)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) _profiles.Clear();
        else
        {
            string prefix = siteKey.Trim() + "|";
            foreach (var k in _profiles.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                _profiles.TryRemove(k, out _);
        }
    }
}

/// <summary>
/// v1.6.0〜v1.6.4 Auto-Turbo 2.0: 実効転送速度（MB/s &amp; files/s）ベースの双方向自動並列最適化エンジン。
/// ・P2-01 (v1.6.4): ProposeFromAtomicWindow() で原子的スナップショットを直接消費し、スロットル時はバイト／件数基点も完全リセット。
/// ・P2-03 (v1.6.4): CommitProposalOutcome() で安全世代の最終再照合 (verifyStillCurrentSafetyState) をサポート。
/// ・P2-06 (v1.6.4): TryGetBestProfileSnapshot() で最適候補が得られた同一条件の (Bucket, Workers, MBps, Fps, SampleCount) を一貫返却。
/// </summary>
public sealed class ThroughputAutoTurboOptimizer
{
    private readonly record struct ConcurrencySample(int Workers, double MBps, double FilesPerSec, FileSizeBucket SizeBucket, int WindowCount);

    private readonly object _sync = new();
    private readonly EncryptionOption _encryption;
    private readonly TimeSpan _windowDuration;
    private readonly TimeSpan _stabilizationDelay;
    private readonly TimeSpan _reevaluationInterval;
    private readonly double _rampUpImproveThreshold;
    private readonly double _stepDownDropThreshold;
    private readonly int _minRemainingJobsToProbe;
    private readonly int? _learnedOptimalHint;
    private readonly TimeSpan _minOptimizedHoldDuration;
    private readonly int _consecutiveDropsRequiredFromOptimized;
    private readonly int _queueTailLockMultiplier;
    private readonly bool _isUploadWorkload;
    private double? _observedConnectSetupMs;
    private double? _observedProtocolRoundTripMs;

    private AutoTurboPhaseState _phaseState = AutoTurboPhaseState.Measuring;
    private double _lastSampleElapsedSec;
    private long _lastSampleBytes;
    private int _lastSampleFiles;
    private bool _pendingBaselineSyncAfterThrottle;
    // v2.6.0 (§8): 通信障害・タイムアウト減速後に最低 1 回の有効完了ウィンドウを確認してから再加速するための安定化カウンタ
    private int _postThrottleCleanWindowsRequired;
    private double _lastChangeElapsedSec;
    private double _lastOptimizedLockedElapsedSec;
    private int _optimizationChangeCount;
    private bool _compressionTransitionInProgress;
    private long _lastAppliedCompressionEpoch;
    private long _lastAppliedSafetyEpoch;
    private bool _hasBaseline;
    private double _baselineMBps;
    private double _baselineFilesPerSec;
    private FileSizeBucket _baselineBucket;
    private int? _bestWorkers;
    private double _bestScore;
    private double _bestMBps;
    private double _bestFilesPerSec;
    private FileSizeBucket _bestBucket;
    private int _consecutiveDegradations;
    private bool _isProbingDown;
    private int _preDownProbeWorkers;
    private double _preDownProbeScore;
    private double _preDownProbeMBps;
    private double _preDownProbeFilesPerSec;
    private readonly Dictionary<int, ConcurrencySample> _confirmedByWorkers = new();

    public ThroughputAutoTurboOptimizer(
        EncryptionOption encryption,
        TimeSpan? windowDuration = null,
        TimeSpan? stabilizationDelay = null,
        TimeSpan? reevaluationInterval = null,
        double rampUpImproveThreshold = 0.05,
        double stepDownDropThreshold = 0.10,
        int minRemainingJobsToProbe = 8,
        int? learnedOptimalHint = null,
        TimeSpan? minOptimizedHoldDuration = null,
        int consecutiveDropsRequiredFromOptimized = 1,
        int queueTailLockMultiplier = 1,
        bool isUploadWorkload = false)
    {
        _encryption = encryption;
        _isUploadWorkload = isUploadWorkload;
        _windowDuration = windowDuration ?? TimeSpan.FromSeconds(3.5);
        _stabilizationDelay = stabilizationDelay ?? TimeSpan.FromSeconds(2.0);
        _reevaluationInterval = reevaluationInterval ?? TimeSpan.FromSeconds(30.0);
        _rampUpImproveThreshold = Math.Clamp(rampUpImproveThreshold, 0.01, 0.50);
        _stepDownDropThreshold = Math.Clamp(stepDownDropThreshold, 0.03, 0.50);
        _minRemainingJobsToProbe = Math.Max(2, minRemainingJobsToProbe);
        _learnedOptimalHint = learnedOptimalHint is { } h && h >= 1 ? h : null;
        _minOptimizedHoldDuration = minOptimizedHoldDuration is { } hold && hold > TimeSpan.Zero ? hold : TimeSpan.Zero;
        _consecutiveDropsRequiredFromOptimized = Math.Max(1, consecutiveDropsRequiredFromOptimized);
        _queueTailLockMultiplier = Math.Max(1, queueTailLockMultiplier);
    }

    /// <summary>
    /// v1.7.0 本番最適化チューニング済みインスタンスを生成する。
    /// ・実環境ログ（519 ファイルで 39 回振動）の分析に基づき、最適化確定後の最低維持時間 (25秒)・
    ///   3 連続持続低下でのみ下方向再探索・キュー終盤ロック (2倍残件数)・8%改善 / 15%低下ヒステリシスを適用し、
    ///   余計なワーカー再接続や 20→3 並列の過剰振動を根本的に防止する（サーバー制限による安全減速は常に即時実行）。
    /// </summary>
    public static ThroughputAutoTurboOptimizer CreateForProduction(EncryptionOption encryption, int? learnedOptimalHint = null, bool isUploadWorkload = false)
        => new(
            encryption: encryption,
            windowDuration: TimeSpan.FromSeconds(5.0),
            stabilizationDelay: TimeSpan.FromSeconds(3.0),
            reevaluationInterval: TimeSpan.FromSeconds(45.0),
            rampUpImproveThreshold: 0.08,
            stepDownDropThreshold: 0.15,
            minRemainingJobsToProbe: 12,
            learnedOptimalHint: learnedOptimalHint,
            minOptimizedHoldDuration: TimeSpan.FromSeconds(25.0),
            consecutiveDropsRequiredFromOptimized: 3,
            queueTailLockMultiplier: 2,
            isUploadWorkload: isUploadWorkload);

    private static string GetMetricBasisLabel(FileSizeBucket bucket)
        => bucket == FileSizeBucket.Small ? "files/s" : "MB/s";

    public TimeSpan WindowDuration => _windowDuration;
    public AutoTurboPhaseState PhaseState { get { lock (_sync) return _phaseState; } }
    public int? BestWorkers { get { lock (_sync) return _bestWorkers; } }
    public double? BaselineMBps { get { lock (_sync) return _hasBaseline ? _baselineMBps : null; } }
    public double? BestMBps { get { lock (_sync) return _bestWorkers.HasValue ? _bestMBps : null; } }
    public bool IsProbingDown { get { lock (_sync) return _isProbingDown; } }
    public int OptimizationChangeCount { get { lock (_sync) return _optimizationChangeCount; } }
    public long CompressionEpoch { get { lock (_sync) return _lastAppliedCompressionEpoch; } }
    public long SafetyEpoch { get { lock (_sync) return _lastAppliedSafetyEpoch; } }

    /// <summary>
    /// v1.8.2 (P2-02): 接続セットアップ全体時間（TCP＋認証＋TLS＋初期化）をネットワーク RTT とは分離して記録する。
    /// </summary>
    public void ObserveConnectSetupMs(double setupMs)
    {
        if (setupMs < 0) return;
        lock (_sync)
        {
            if (!_observedConnectSetupMs.HasValue || setupMs < _observedConnectSetupMs.Value)
            {
                _observedConnectSetupMs = setupMs;
            }
        }
    }

    /// <summary>
    /// v1.8.2 (P2-02): 確立済み接続上の軽量コマンド往復時間 (ms) を登録し、
    /// ループバック・超低遅延 LAN 環境で小容量ファイル大量転送時の過剰並列探索を抑制する。
    /// </summary>
    public void ObserveProtocolRoundTripMs(double rttMs)
    {
        if (rttMs < 0) return;
        lock (_sync)
        {
            if (!_observedProtocolRoundTripMs.HasValue || rttMs < _observedProtocolRoundTripMs.Value)
            {
                _observedProtocolRoundTripMs = rttMs;
            }
        }
    }

    public double? ObservedConnectSetupMs { get { lock (_sync) return _observedConnectSetupMs; } }
    public double? ObservedProtocolRoundTripMs { get { lock (_sync) return _observedProtocolRoundTripMs; } }

    /// <summary>
    /// v1.8.0 互換ラッパー（プロトコル往復時間として記録）。
    /// </summary>
    public void ObserveConnectLatencyMs(double rttMs) => ObserveProtocolRoundTripMs(rttMs);
    public bool IsCompressionTransitionInProgress { get { lock (_sync) return _compressionTransitionInProgress; } }

    public bool IsInStabilizationDelay(double currentElapsedSec)
    {
        lock (_sync)
        {
            return _compressionTransitionInProgress ||
                   (_lastChangeElapsedSec > 0 && (currentElapsedSec - _lastChangeElapsedSec) < _stabilizationDelay.TotalSeconds);
        }
    }

    /// <summary>
    /// P2-05 (v1.7.3) / P2-01 &amp; P2-03 (v1.7.5): 圧縮モード切替（移行開始・完了）を単調増加世代番号付きで反映する。
    /// ・compressionEpoch &gt; 0 かつ既に適用済みの世代以下の古い通知は破棄し、並行ワーカー間の通知順序逆転を完全防止。
    /// ・compressionEpoch == 0（直接呼び出し互換）の場合は内部世代を +1 インクリメントして直前までの提案を無効化する。
    /// </summary>
    public bool NotifyCompressionModeChanged(double currentElapsedSec, bool transitionInProgress = false, long compressionEpoch = 0)
    {
        lock (_sync)
        {
            if (compressionEpoch > 0)
            {
                if (compressionEpoch <= _lastAppliedCompressionEpoch)
                {
                    return false;
                }
                _lastAppliedCompressionEpoch = compressionEpoch;
            }
            else
            {
                _lastAppliedCompressionEpoch++;
            }

            _compressionTransitionInProgress = transitionInProgress;
            _hasBaseline = false;
            _baselineMBps = 0;
            _baselineFilesPerSec = 0;
            _bestWorkers = null;
            _bestScore = 0;
            _bestMBps = 0;
            _bestFilesPerSec = 0;
            _confirmedByWorkers.Clear();
            _consecutiveDegradations = 0;
            _isProbingDown = false;
            _pendingBaselineSyncAfterThrottle = true;
            _lastChangeElapsedSec = currentElapsedSec;
            _lastOptimizedLockedElapsedSec = 0;
            if (_phaseState != AutoTurboPhaseState.Throttled)
            {
                _phaseState = AutoTurboPhaseState.Measuring;
            }
            return true;
        }
    }

    /// <summary>
    /// P2-02 (v1.7.11): 確定済み性能サンプル (_confirmedByWorkers) のスナップショットを取得する（検証・診断用）。
    /// </summary>
    internal bool TryGetConfirmedSampleForWorkers(
        int workers,
        out double mbps,
        out double filesPerSec,
        out FileSizeBucket bucket,
        out int windowCount)
    {
        lock (_sync)
        {
            if (_confirmedByWorkers.TryGetValue(workers, out var s))
            {
                mbps = s.MBps;
                filesPerSec = s.FilesPerSec;
                bucket = s.SizeBucket;
                windowCount = s.WindowCount;
                return true;
            }
            mbps = 0;
            filesPerSec = 0;
            bucket = FileSizeBucket.Small;
            windowCount = 0;
            return false;
        }
    }

    /// <summary>
    /// P2-06 (v1.6.4): 最適候補が得られた同一評価条件の (Bucket, OptimalWorkers, OptimalMBps, OptimalFilesPerSec, ValidWindows) を一貫取得する。
    /// </summary>
    public bool TryGetBestProfileSnapshot(
        out FileSizeBucket bucket,
        out int optimalWorkers,
        out double optimalMBps,
        out double optimalFilesPerSec,
        out int validSampleWindows)
    {
        lock (_sync)
        {
            if (!_bestWorkers.HasValue || _bestWorkers.Value < 1 || (_bestMBps <= 0.0001 && _bestFilesPerSec <= 0.0001))
            {
                bucket = FileSizeBucket.Small;
                optimalWorkers = 0;
                optimalMBps = 0;
                optimalFilesPerSec = 0;
                validSampleWindows = 0;
                return false;
            }
            bucket = _bestBucket;
            optimalWorkers = _bestWorkers.Value;
            optimalMBps = _bestMBps;
            optimalFilesPerSec = _bestFilesPerSec;
            validSampleWindows = _confirmedByWorkers.TryGetValue(optimalWorkers, out var s) && s.SizeBucket == bucket
                ? Math.Max(1, s.WindowCount)
                : 1;
            return true;
        }
    }

    public string? SpeedImprovementBasis
    {
        get
        {
            lock (_sync)
            {
                if (!_hasBaseline || !_bestWorkers.HasValue || _bestBucket != _baselineBucket) return null;
                return _baselineBucket == FileSizeBucket.Small ? "files/s" : "MB/s";
            }
        }
    }

    public double? ComputeComparableImprovementPercent()
    {
        lock (_sync)
        {
            if (!_hasBaseline || !_bestWorkers.HasValue || _bestBucket != _baselineBucket) return null;
            if (_baselineBucket == FileSizeBucket.Small)
            {
                if (_baselineFilesPerSec <= 0.001) return null;
                return ((_bestFilesPerSec - _baselineFilesPerSec) / _baselineFilesPerSec) * 100.0;
            }
            if (_baselineMBps <= 0.001) return null;
            return ((_bestMBps - _baselineMBps) / _baselineMBps) * 100.0;
        }
    }

    /// <summary>
    /// P2-01 (v1.6.4): サーバー制限による安全減速時に、時刻だけでなく累積バイト数・完了件数の基準も同時リセットし、
    /// 減速前の転送量が減速後の速度評価へ混入する不具合を完全に防止する。
    /// </summary>
    public void NotifyServerThrottleOrSafetyBackoff(
        double currentElapsedSec,
        int safeLimit,
        long? currentTotalBytes = null,
        int? currentCompletedFiles = null,
        long? safetyEpoch = null)
    {
        lock (_sync)
        {
            // P2-02 (v1.7.9): 並列上限が変化しない集約スロットルでも安全世代を進め、古い提案の確定を確実に防止する
            if (safetyEpoch.HasValue && safetyEpoch.Value > _lastAppliedSafetyEpoch)
            {
                _lastAppliedSafetyEpoch = safetyEpoch.Value;
            }
            else
            {
                _lastAppliedSafetyEpoch++;
            }
            _phaseState = AutoTurboPhaseState.Throttled;
            _lastChangeElapsedSec = currentElapsedSec;
            _lastSampleElapsedSec = currentElapsedSec;
            if (currentTotalBytes.HasValue && currentCompletedFiles.HasValue)
            {
                _lastSampleBytes = Math.Max(0, currentTotalBytes.Value);
                _lastSampleFiles = Math.Max(0, currentCompletedFiles.Value);
                _pendingBaselineSyncAfterThrottle = false;
            }
            else
            {
                _pendingBaselineSyncAfterThrottle = true;
            }
            _postThrottleCleanWindowsRequired = 1;
            _consecutiveDegradations = 0;
            _isProbingDown = false;

            foreach (var k in _confirmedByWorkers.Keys.Where(w => w > safeLimit).ToList())
            {
                _confirmedByWorkers.Remove(k);
            }

            if (_bestWorkers.HasValue && _bestWorkers.Value > safeLimit)
            {
                if (_confirmedByWorkers.TryGetValue(safeLimit, out var exact))
                {
                    _bestWorkers = exact.Workers;
                    _bestMBps = exact.MBps;
                    _bestFilesPerSec = exact.FilesPerSec;
                    _bestBucket = exact.SizeBucket;
                    _bestScore = ComputeCompositeScore(exact.MBps, exact.FilesPerSec, exact.SizeBucket);
                }
                else
                {
                    var fallback = _confirmedByWorkers.Values
                        .Where(s => s.Workers <= safeLimit && s.SizeBucket == _bestBucket)
                        .OrderByDescending(s => ComputeCompositeScore(s.MBps, s.FilesPerSec, s.SizeBucket))
                        .FirstOrDefault();
                    if (fallback.Workers >= 1)
                    {
                        _bestWorkers = fallback.Workers;
                        _bestMBps = fallback.MBps;
                        _bestFilesPerSec = fallback.FilesPerSec;
                        _bestScore = ComputeCompositeScore(fallback.MBps, fallback.FilesPerSec, fallback.SizeBucket);
                    }
                    else
                    {
                        _bestWorkers = null;
                        _bestScore = 0;
                        _bestMBps = 0;
                        _bestFilesPerSec = 0;
                        _hasBaseline = false;
                    }
                }
            }
        }
    }

    private int ComputeNextStepSize(int currentWorkers, int ceiling, FileSizeBucket? bucket = null, bool strongSustainedImprovement = false)
    {
        // v1.9.0 (Auto-Turbo 3.0): 接続セットアップ時間ではなく実測プロトコル往復時間 (<= 15ms) で低遅延判定する。
        // アップロード時はディスク/復旧ジャーナル/サーバー側リネーム競合が起きやすいためソフト上限を 6 並列（ダウンロードは 8 並列）とし、
        // ソフト上限到達後も実測性能が明確に継続改善 (strongSustainedImprovement) している場合は +1 並列ずつ安全再評価を許可する。
        if (_observedProtocolRoundTripMs is <= 15.0 && bucket == FileSizeBucket.Small && !_learnedOptimalHint.HasValue)
        {
            int softLowLatCap = Math.Min(ceiling, _isUploadWorkload ? 6 : 8);
            if (currentWorkers < softLowLatCap)
            {
                int gentleStep = currentWorkers < 4 ? 2 : 1;
                return Math.Min(softLowLatCap, currentWorkers + gentleStep);
            }
            if (strongSustainedImprovement && currentWorkers < ceiling)
            {
                return Math.Min(ceiling, currentWorkers + 1);
            }
            return currentWorkers;
        }
        if (_learnedOptimalHint.HasValue)
        {
            int safeHint = Math.Min(ceiling, _learnedOptimalHint.Value);
            if (safeHint > currentWorkers)
            {
                int delta = safeHint - currentWorkers;
                int guidedStep = delta <= 4 ? delta : Math.Max(3, delta / 2);
                return Math.Min(safeHint, currentWorkers + guidedStep);
            }
        }
        bool isHttp = TransferConcurrencyPolicy.IsHttpHighConcurrencyProtocol(_encryption);
        int step;
        if (isHttp)
        {
            step = currentWorkers < 16 ? 4 : (currentWorkers < 32 ? 4 : 2);
        }
        else
        {
            step = currentWorkers < 8 ? 3 : (currentWorkers < 16 ? 4 : 2);
        }
        return Math.Min(ceiling, currentWorkers + step);
    }

    private static int ComputeLowerProbeStep(int currentWorkers)
    {
        if (currentWorkers <= 1) return 1;
        if (currentWorkers >= 12) return Math.Max(1, currentWorkers - Math.Max(3, currentWorkers / 4));
        if (currentWorkers >= 6) return Math.Max(1, currentWorkers - 2);
        return Math.Max(1, currentWorkers - 1);
    }

    private static double ComputeCompositeScore(double mbps, double fps, FileSizeBucket bucket)
    {
        return bucket switch
        {
            FileSizeBucket.Small => fps + (mbps * 2.0),
            FileSizeBucket.Medium => (mbps * 10.0) + fps,
            _ => mbps * 20.0 + (fps * 0.5)
        };
    }

    private ThroughputAdjustmentProposal NoOpProposal(
        int curWorkers,
        AutoTurboPhaseState phase,
        double elapsedSec,
        bool windowConsumed,
        double mbps = 0,
        double fps = 0,
        double? deltaPct = null,
        string? logMessage = null,
        bool detailedOnly = false,
        bool windowWasSustained = true)
        => new(
            Action: AutoTurboSpeedAction.None,
            ProposedTargetWorkers: curWorkers,
            ProposedPhaseState: phase,
            WindowMBps: mbps,
            WindowFilesPerSec: fps,
            DeltaPercent: deltaPct,
            LogMessage: logMessage,
            IsDetailedLogOnly: detailedOnly,
            WindowConsumed: windowConsumed,
            EvaluationElapsedSec: elapsedSec,
            RequiresLimitChange: false,
            CommitStateChangeOnApproval: false,
            UpdateBaselineOnCommit: false,
            CandidateBaselineMBps: _baselineMBps,
            CandidateBaselineFilesPerSec: _baselineFilesPerSec,
            CandidateBaselineBucket: _baselineBucket,
            UpdateBestOnCommit: false,
            CandidateBestWorkers: _bestWorkers,
            CandidateBestScore: _bestScore,
            CandidateBestMBps: _bestMBps,
            CandidateBestFilesPerSec: _bestFilesPerSec,
            CandidateBestBucket: _bestBucket,
            NextIsProbingDown: _isProbingDown,
            NextPreDownProbeWorkers: _preDownProbeWorkers,
            NextPreDownProbeScore: _preDownProbeScore,
            NextPreDownProbeMBps: _preDownProbeMBps,
            NextPreDownProbeFilesPerSec: _preDownProbeFilesPerSec,
            NextConsecutiveDegradations: _consecutiveDegradations,
            UpdateLastChangeElapsedOnCommit: false,
            WindowWasSustained: windowWasSustained,
            CompressionEpochAtProposal: _lastAppliedCompressionEpoch,
            SafetyEpochAtProposal: _lastAppliedSafetyEpoch);

    /// <summary>
    /// P2-01 (v1.6.4): TransferPerformanceMonitor.TryConsumeAtomicPerformanceWindow() で原子確定した
    /// 単一スナップショットから直接並列数調整案を生成する。
    /// </summary>
    public ThroughputAdjustmentProposal ProposeFromAtomicWindow(
        AtomicPerformanceWindowSnapshot window,
        int currentTargetWorkers,
        int effectiveSafetyCeiling,
        bool hasConfirmedServerCap,
        int remainingPendingJobs)
    {
        lock (_sync)
        {
            _lastSampleElapsedSec = window.EndElapsedSec;
            _lastSampleBytes = window.EndBytes;
            _lastSampleFiles = window.EndCompletedFiles;
            _pendingBaselineSyncAfterThrottle = false;
            if (_compressionTransitionInProgress ||
                !window.HasConsistentCompressionEpoch ||
                !window.HasConsistentWorkerHistory ||
                window.HasRetryOrRollbackInWindow ||
                window.EndCompressionEpoch != _lastAppliedCompressionEpoch)
            {
                return NoOpProposal(currentTargetWorkers, _phaseState, window.EndElapsedSec, windowConsumed: true, windowWasSustained: false)
                    with { CompressionEpochAtProposal = window.EndCompressionEpoch };
            }
            return EvaluateWindowBodyUnlocked(
                elapsedSeconds: window.EndElapsedSec,
                dt: window.DurationSec,
                deltaBytes: window.DeltaBytes,
                deltaFiles: window.DeltaFiles,
                currentTargetWorkers: currentTargetWorkers,
                actualProcessingWorkers: window.CurrentProcessingWorkers,
                effectiveSafetyCeiling: effectiveSafetyCeiling,
                hasConfirmedServerCap: hasConfirmedServerCap,
                remainingPendingJobs: remainingPendingJobs,
                dominantBucket: window.DominantBucket,
                windowMinActiveWorkers: window.MinProcessingWorkers,
                windowAvgActiveWorkers: window.TimeWeightedAverageProcessingWorkers,
                windowMaxActiveWorkers: window.MaxProcessingWorkers) with
            {
                CompressionEpochAtProposal = _lastAppliedCompressionEpoch,
                SafetyEpochAtProposal = _lastAppliedSafetyEpoch
            };
        }
    }

    public ThroughputAdjustmentProposal ProposeWindowAdjustment(
        double elapsedSeconds,
        long totalBytes,
        int completedFiles,
        int currentTargetWorkers,
        int actualActiveWorkers,
        int effectiveSafetyCeiling,
        bool hasConfirmedServerCap,
        int remainingPendingJobs,
        FileSizeBucket dominantBucket,
        int? windowMinActiveWorkers = null,
        double? windowAvgActiveWorkers = null,
        int? windowMaxActiveWorkers = null)
    {
        lock (_sync)
        {
            if (_compressionTransitionInProgress)
            {
                _pendingBaselineSyncAfterThrottle = false;
                _lastSampleElapsedSec = elapsedSeconds;
                _lastSampleBytes = totalBytes;
                _lastSampleFiles = completedFiles;
                return NoOpProposal(currentTargetWorkers, _phaseState, elapsedSeconds, windowConsumed: true, windowWasSustained: false);
            }

            if (_pendingBaselineSyncAfterThrottle || (_lastSampleElapsedSec <= 0 && _lastSampleBytes == 0 && _lastSampleFiles == 0))
            {
                _pendingBaselineSyncAfterThrottle = false;
                _lastSampleElapsedSec = elapsedSeconds;
                _lastSampleBytes = totalBytes;
                _lastSampleFiles = completedFiles;
                return NoOpProposal(currentTargetWorkers, _phaseState, elapsedSeconds, windowConsumed: true, windowWasSustained: false);
            }

            if (_lastChangeElapsedSec > 0 && (elapsedSeconds - _lastChangeElapsedSec) < _stabilizationDelay.TotalSeconds)
            {
                _lastSampleElapsedSec = elapsedSeconds;
                _lastSampleBytes = totalBytes;
                _lastSampleFiles = completedFiles;
                return NoOpProposal(currentTargetWorkers, _phaseState, elapsedSeconds, windowConsumed: true, windowWasSustained: false);
            }

            double dt = elapsedSeconds - _lastSampleElapsedSec;
            if (dt < _windowDuration.TotalSeconds)
            {
                return NoOpProposal(currentTargetWorkers, _phaseState, elapsedSeconds, windowConsumed: false);
            }

            long deltaBytes = Math.Max(0, totalBytes - _lastSampleBytes);
            int deltaFiles = Math.Max(0, completedFiles - _lastSampleFiles);
            _lastSampleElapsedSec = elapsedSeconds;
            _lastSampleBytes = totalBytes;
            _lastSampleFiles = completedFiles;

            return EvaluateWindowBodyUnlocked(
                elapsedSeconds, dt, deltaBytes, deltaFiles,
                currentTargetWorkers, actualActiveWorkers, effectiveSafetyCeiling, hasConfirmedServerCap,
                remainingPendingJobs, dominantBucket, windowMinActiveWorkers, windowAvgActiveWorkers, windowMaxActiveWorkers) with
            {
                CompressionEpochAtProposal = _lastAppliedCompressionEpoch,
                SafetyEpochAtProposal = _lastAppliedSafetyEpoch
            };
        }
    }

    /// <summary>
    /// P2-05 (v1.7.1) / P2-03 (v1.7.6): Auto-Turbo 2.0 および手動並列モードの双方で共有する定常稼働判定。
    /// 終了時点・最大・最小・時間加重平均のすべてを検証し、立ち上げ途中や縮退途中の非定常区間を除外する。
    /// </summary>
    public static bool IsProcessingWindowSustained(
        int currentTargetWorkers,
        int actualProcessingWorkers,
        int remainingPendingJobs,
        int? windowMinActiveWorkers,
        double? windowAvgActiveWorkers,
        int? windowMaxActiveWorkers)
    {
        if (currentTargetWorkers < 1) return false;
        int requiredActive = Math.Min(currentTargetWorkers, Math.Max(1, remainingPendingJobs + actualProcessingWorkers));
        if (windowAvgActiveWorkers.HasValue)
        {
            bool upperOk =
                actualProcessingWorkers <= currentTargetWorkers &&
                windowAvgActiveWorkers.Value <= currentTargetWorkers * 1.08 &&
                (!windowMaxActiveWorkers.HasValue ||
                 windowMaxActiveWorkers.Value <= currentTargetWorkers ||
                 (windowMaxActiveWorkers.Value <= currentTargetWorkers + 1 && windowAvgActiveWorkers.Value <= currentTargetWorkers * 1.03));

            int minFloor = requiredActive <= 1 ? 1 : Math.Max(1, (int)Math.Ceiling(requiredActive * 0.60));
            bool lowerOk =
                windowAvgActiveWorkers.Value >= requiredActive * 0.85 &&
                (!windowMinActiveWorkers.HasValue || windowMinActiveWorkers.Value >= minFloor);

            return upperOk && lowerOk;
        }
        return actualProcessingWorkers >= requiredActive &&
               actualProcessingWorkers <= currentTargetWorkers &&
               (!windowMaxActiveWorkers.HasValue || windowMaxActiveWorkers.Value <= currentTargetWorkers) &&
               (!windowMinActiveWorkers.HasValue || windowMinActiveWorkers.Value >= requiredActive);
    }

    /// <summary>
    /// P2-03 (v1.7.6): 手動並列モード（Auto-Turbo OFF）における圧縮／非圧縮比較学習用の厳密定常判定。
    /// ・圧縮世代が区間内で一貫していること。
    /// ・転送終了間際（残ジョブ数 &lt; 設定並列数）でないこと。
    /// ・共通定常判定に加え、区間最小 &gt;= 80%、終了時点 &gt;= 85% を満たす真の定常区間のみを採用する
    ///   （接続立ち上げ中の 0→12 ランプアップや再接続変動の混入を完全排除）。
    /// </summary>
    public static bool IsManualLearningWindowSustained(
        int manualTargetWorkers,
        AtomicPerformanceWindowSnapshot window,
        int remainingPendingJobs)
    {
        if (window == null || manualTargetWorkers < 1 || window.DurationSec <= 0.1) return false;
        if (!window.HasConsistentCompressionEpoch || !window.HasConsistentWorkerHistory || window.HasRetryOrRollbackInWindow) return false;
        if (remainingPendingJobs < manualTargetWorkers) return false;
        if (!IsProcessingWindowSustained(
                manualTargetWorkers,
                window.CurrentProcessingWorkers,
                remainingPendingJobs,
                window.MinProcessingWorkers,
                window.TimeWeightedAverageProcessingWorkers,
                window.MaxProcessingWorkers))
        {
            return false;
        }

        int strictMinFloor = manualTargetWorkers <= 1 ? 1 : Math.Max(1, (int)Math.Ceiling(manualTargetWorkers * 0.80));
        int strictEndFloor = manualTargetWorkers <= 1 ? 1 : Math.Max(1, (int)Math.Ceiling(manualTargetWorkers * 0.85));
        return window.MinProcessingWorkers >= strictMinFloor &&
               window.CurrentProcessingWorkers >= strictEndFloor;
    }

    private ThroughputAdjustmentProposal EvaluateWindowBodyUnlocked(
        double elapsedSeconds,
        double dt,
        long deltaBytes,
        int deltaFiles,
        int currentTargetWorkers,
        int actualProcessingWorkers,
        int effectiveSafetyCeiling,
        bool hasConfirmedServerCap,
        int remainingPendingJobs,
        FileSizeBucket dominantBucket,
        int? windowMinActiveWorkers,
        double? windowAvgActiveWorkers,
        int? windowMaxActiveWorkers)
    {
        if (dt <= 0.0001 || (deltaBytes == 0 && deltaFiles == 0))
        {
            return NoOpProposal(currentTargetWorkers, _phaseState, elapsedSeconds, windowConsumed: true);
        }

        // P2-05 (v1.7.1) / P2-03 (v1.7.6): Auto-Turbo・手動並列共通の定常稼働判定を使用
        bool sustainedTarget = IsProcessingWindowSustained(
            currentTargetWorkers,
            actualProcessingWorkers,
            remainingPendingJobs,
            windowMinActiveWorkers,
            windowAvgActiveWorkers,
            windowMaxActiveWorkers);
        if (!sustainedTarget)
        {
            return NoOpProposal(currentTargetWorkers, AutoTurboPhaseState.Measuring, elapsedSeconds, windowConsumed: true, windowWasSustained: false);
        }

        double rawMbps = deltaBytes / (1024.0 * 1024.0) / dt;
        double rawFps = deltaFiles / dt;
        double rawScore = ComputeCompositeScore(rawMbps, rawFps, dominantBucket);

        // v1.7.0: 最適化確定 (Optimized) 後の最低維持期間中は、小容量混在等の揺らぎによる再探索だけでなく、
        // 確定済み並列数の移動平均キャッシュ汚染も防ぐ（サーバー制限による緊急安全減速は別途即時実行）
        if (_phaseState == AutoTurboPhaseState.Optimized &&
            !_isProbingDown &&
            _minOptimizedHoldDuration > TimeSpan.Zero &&
            _lastOptimizedLockedElapsedSec > 0 &&
            (elapsedSeconds - _lastOptimizedLockedElapsedSec) < _minOptimizedHoldDuration.TotalSeconds)
        {
            return NoOpProposal(currentTargetWorkers, _phaseState, elapsedSeconds, windowConsumed: true, rawMbps, rawFps);
        }

        // P2-01 (v1.7.10): 提案生成段階では _confirmedByWorkers / _baseline* / _best* / _consecutiveDegradations を直接更新せず、
        // 候補データとして ThroughputAdjustmentProposal へ格納し、CommitProposalOutcome() で承認された場合のみ確定反映する。
        double mbps = rawMbps;
        double fps = rawFps;
        double score = rawScore;
        int candSampleWc = 1;

        if (!_isProbingDown && _confirmedByWorkers.TryGetValue(currentTargetWorkers, out var prevSample) && prevSample.SizeBucket == dominantBucket)
        {
            candSampleWc = Math.Min(prevSample.WindowCount + 1, 6);
            double avgMb = ((prevSample.MBps * prevSample.WindowCount) + mbps) / (prevSample.WindowCount + 1);
            double avgFp = ((prevSample.FilesPerSec * prevSample.WindowCount) + fps) / (prevSample.WindowCount + 1);
            mbps = avgMb;
            fps = avgFp;
            score = ComputeCompositeScore(mbps, fps, dominantBucket);
        }

        ThroughputAdjustmentProposal AttachCandidateSample(ThroughputAdjustmentProposal p)
            => p with
            {
                CandidateSampleWorkers = currentTargetWorkers,
                CandidateSampleMBps = mbps,
                CandidateSampleFilesPerSec = fps,
                CandidateSampleBucket = dominantBucket,
                CandidateSampleWindowCount = candSampleWc
            };

        int queueTailThreshold = Math.Max(_minRemainingJobsToProbe, currentTargetWorkers * _queueTailLockMultiplier);
        bool isQueueTail = remainingPendingJobs < queueTailThreshold;

        // v2.7.0 (P1-05): 一時的な通信障害・確認遅延で 1 並列等の低並列へ縮退した後、
        // サーバー上限確定 (hasConfirmedServerCap) ではない状態で健全な完了ウィンドウが復帰した場合は、
        // 1 並列に固定されたまま抜け出せなくなる問題を解消し、段階的に自動再加速する。
        if (_phaseState == AutoTurboPhaseState.Throttled &&
            !hasConfirmedServerCap &&
            !isQueueTail &&
            currentTargetWorkers < effectiveSafetyCeiling)
        {
            bool hasRecoveredProgress = deltaFiles > 0 || rawMbps >= 0.05;
            if (!hasRecoveredProgress)
            {
                return NoOpProposal(
                    currentTargetWorkers,
                    AutoTurboPhaseState.Throttled,
                    elapsedSeconds,
                    windowConsumed: true,
                    mbps,
                    fps,
                    logMessage: $"[回復待機] {currentTargetWorkers}並列：{mbps:0.00} MB/s / {fps:0.0} files/s（完了実績確認後に再加速）",
                    detailedOnly: true);
            }
            if (_postThrottleCleanWindowsRequired > 0)
            {
                _postThrottleCleanWindowsRequired--;
                return AttachCandidateSample(new ThroughputAdjustmentProposal(
                    AutoTurboSpeedAction.None, currentTargetWorkers, AutoTurboPhaseState.Throttled,
                    mbps, fps, null,
                    $"[回復確認] {currentTargetWorkers}並列：{mbps:0.00} MB/s / {fps:0.0} files/s（減速後の安定動作を確認、次区間で自動再加速）",
                    IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                    RequiresLimitChange: false, CommitStateChangeOnApproval: true,
                    UpdateBaselineOnCommit: true, mbps, fps, dominantBucket,
                    UpdateBestOnCommit: true, currentTargetWorkers, score, mbps, fps, dominantBucket,
                    NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                    NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: false));
            }
            int recoverNext = ComputeNextStepSize(currentTargetWorkers, effectiveSafetyCeiling, dominantBucket);
            if (recoverNext > currentTargetWorkers)
            {
                return AttachCandidateSample(new ThroughputAdjustmentProposal(
                    AutoTurboSpeedAction.RampUp, recoverNext, AutoTurboPhaseState.RampingUp,
                    mbps, fps, null,
                    $"[通信回復・自動再加速] {currentTargetWorkers}並列：{mbps:0.00} MB/s / {fps:0.0} files/s → [⚡ 自動再加速] {currentTargetWorkers} → {recoverNext}並列",
                    IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                    RequiresLimitChange: true, CommitStateChangeOnApproval: true,
                    UpdateBaselineOnCommit: true, mbps, fps, dominantBucket,
                    UpdateBestOnCommit: true, currentTargetWorkers, score, mbps, fps, dominantBucket,
                    NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                    NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: true));
            }
        }

        if (!_hasBaseline || !_bestWorkers.HasValue)
        {
            // P2-06 (v1.7.1): 初期探索でもキュー終盤 (isQueueTail) は追加接続を行わず現在値で収束する
            if (isQueueTail || currentTargetWorkers >= effectiveSafetyCeiling)
            {
                return AttachCandidateSample(new ThroughputAdjustmentProposal(
                    AutoTurboSpeedAction.LockOptimal, currentTargetWorkers, AutoTurboPhaseState.Optimized,
                    mbps, fps, 0,
                    $"[速度計測] {currentTargetWorkers}並列 / {mbps:0.00} MB/s / {fps:0.0} files/s（安全上限・残件数の範囲で最適維持）",
                    IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                    RequiresLimitChange: false, CommitStateChangeOnApproval: true,
                    UpdateBaselineOnCommit: true, mbps, fps, dominantBucket,
                    UpdateBestOnCommit: true, currentTargetWorkers, score, mbps, fps, dominantBucket,
                    NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                    NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: false));
            }

            // v2.6.0 (§8): 0 files/s かつ極小帯域 (<0.05 MB/s) の無実績ウィンドウや、
            // 通信障害減速直後の未安定ウィンドウでは再加速せず、通信回復・実完了を確認してから段階昇格する。
            bool hasMeaningfulThroughput = deltaFiles > 0 || rawMbps >= 0.05;
            if (!hasMeaningfulThroughput)
            {
                return NoOpProposal(
                    currentTargetWorkers,
                    AutoTurboPhaseState.Measuring,
                    elapsedSeconds,
                    windowConsumed: true,
                    mbps,
                    fps,
                    logMessage: $"[速度計測・待機] {currentTargetWorkers}並列：{mbps:0.00} MB/s / {fps:0.0} files/s（完了実績不足のため加速を見送り）",
                    detailedOnly: true);
            }
            if (_postThrottleCleanWindowsRequired > 0)
            {
                _postThrottleCleanWindowsRequired--;
                return AttachCandidateSample(new ThroughputAdjustmentProposal(
                    AutoTurboSpeedAction.None, currentTargetWorkers, AutoTurboPhaseState.Measuring,
                    mbps, fps, null,
                    $"[回復確認] {currentTargetWorkers}並列：{mbps:0.00} MB/s / {fps:0.0} files/s（減速後の安定動作を確認、次区間で再加速評価）",
                    IsDetailedLogOnly: true, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                    RequiresLimitChange: false, CommitStateChangeOnApproval: true,
                    UpdateBaselineOnCommit: true, mbps, fps, dominantBucket,
                    UpdateBestOnCommit: true, currentTargetWorkers, score, mbps, fps, dominantBucket,
                    NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                    NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: false));
            }

            int probeNext = ComputeNextStepSize(currentTargetWorkers, effectiveSafetyCeiling, dominantBucket);
            if (probeNext > currentTargetWorkers)
            {
                return AttachCandidateSample(new ThroughputAdjustmentProposal(
                    AutoTurboSpeedAction.RampUp, probeNext, AutoTurboPhaseState.RampingUp,
                    mbps, fps, null,
                    $"[速度計測] {currentTargetWorkers}並列：{mbps:0.00} MB/s / {fps:0.0} files/s → [⚡ 自動加速] {currentTargetWorkers} → {probeNext}並列",
                    IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                    RequiresLimitChange: true, CommitStateChangeOnApproval: true,
                    UpdateBaselineOnCommit: true, mbps, fps, dominantBucket,
                    UpdateBestOnCommit: true, currentTargetWorkers, score, mbps, fps, dominantBucket,
                    NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                    NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: true));
            }
            return AttachCandidateSample(new ThroughputAdjustmentProposal(
                AutoTurboSpeedAction.None, currentTargetWorkers, _phaseState,
                mbps, fps, null, null, IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                RequiresLimitChange: false, CommitStateChangeOnApproval: true,
                UpdateBaselineOnCommit: true, mbps, fps, dominantBucket,
                UpdateBestOnCommit: true, currentTargetWorkers, score, mbps, fps, dominantBucket,
                NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: false));
        }

        if (_bestBucket != dominantBucket)
        {
            return AttachCandidateSample(new ThroughputAdjustmentProposal(
                AutoTurboSpeedAction.None, currentTargetWorkers, AutoTurboPhaseState.Measuring,
                mbps, fps, null,
                $"[性能再基準化] ファイルサイズ構成変化 ({dominantBucket}) を検知したため {currentTargetWorkers}並列 ({mbps:0.00} MB/s / {fps:0.0} files/s) を新基準として継続計測",
                IsDetailedLogOnly: true, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                RequiresLimitChange: false, CommitStateChangeOnApproval: true,
                UpdateBaselineOnCommit: false, _baselineMBps, _baselineFilesPerSec, _baselineBucket,
                UpdateBestOnCommit: true, currentTargetWorkers, score, mbps, fps, dominantBucket,
                NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: false));
        }

        if (_isProbingDown)
        {
            double vsDegradedRatio = _preDownProbeScore > 0.0001 ? (score - _preDownProbeScore) / _preDownProbeScore : 0.0;
            double vsDegradedPct = vsDegradedRatio * 100.0;

            // P2-06 (v1.7.1) & P2-02 (v1.7.11): 下方向探索の各分岐すべてに AttachCandidateSample を適用し、
            // 承認時のみ _confirmedByWorkers へ確定保存（棄却時は非保存）する
            if (isQueueTail)
            {
                bool keepCurrentAsBest = vsDegradedRatio >= -_stepDownDropThreshold;
                return AttachCandidateSample(new ThroughputAdjustmentProposal(
                    AutoTurboSpeedAction.LockOptimal, currentTargetWorkers, AutoTurboPhaseState.Optimized,
                    mbps, fps, vsDegradedPct,
                    $"[終盤収束] 残件数 {remainingPendingJobs:N0} 件のため下方向探索を終了し {currentTargetWorkers}並列 ({mbps:0.00} MB/s) で完了まで維持",
                    IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                    RequiresLimitChange: false, CommitStateChangeOnApproval: true,
                    UpdateBaselineOnCommit: false, _baselineMBps, _baselineFilesPerSec, _baselineBucket,
                    UpdateBestOnCommit: keepCurrentAsBest,
                    CandidateBestWorkers: keepCurrentAsBest ? currentTargetWorkers : _bestWorkers,
                    CandidateBestScore: keepCurrentAsBest ? score : _bestScore,
                    CandidateBestMBps: keepCurrentAsBest ? mbps : _bestMBps,
                    CandidateBestFilesPerSec: keepCurrentAsBest ? fps : _bestFilesPerSec,
                    CandidateBestBucket: keepCurrentAsBest ? dominantBucket : _bestBucket,
                    NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                    NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: true));
            }

            if (vsDegradedRatio >= _rampUpImproveThreshold)
            {
                if (currentTargetWorkers > 1 && !isQueueTail)
                {
                    int nextLower = ComputeLowerProbeStep(currentTargetWorkers);
                    if (nextLower < currentTargetWorkers)
                    {
                        return AttachCandidateSample(new ThroughputAdjustmentProposal(
                            AutoTurboSpeedAction.ProbeDown, nextLower, AutoTurboPhaseState.BackingOff,
                            mbps, fps, vsDegradedPct,
                            $"[低並列で速度改善] {currentTargetWorkers}並列：{mbps:0.00} MB/s (+{vsDegradedPct:0.0}%) → [自動減速探索] {currentTargetWorkers} → {nextLower}並列",
                            IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                            RequiresLimitChange: true, CommitStateChangeOnApproval: true,
                            UpdateBaselineOnCommit: false, _baselineMBps, _baselineFilesPerSec, _baselineBucket,
                            UpdateBestOnCommit: true, currentTargetWorkers, score, mbps, fps, dominantBucket,
                            NextIsProbingDown: true, currentTargetWorkers, score, mbps, fps,
                            NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: true));
                    }
                }

                return AttachCandidateSample(new ThroughputAdjustmentProposal(
                    AutoTurboSpeedAction.LockOptimal, currentTargetWorkers, AutoTurboPhaseState.Optimized,
                    mbps, fps, vsDegradedPct,
                    $"[最適化完了] 環境変化に追従し {currentTargetWorkers}並列 ({mbps:0.00} MB/s) へ最適化",
                    IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                    RequiresLimitChange: false, CommitStateChangeOnApproval: true,
                    UpdateBaselineOnCommit: false, _baselineMBps, _baselineFilesPerSec, _baselineBucket,
                    UpdateBestOnCommit: true, currentTargetWorkers, score, mbps, fps, dominantBucket,
                    NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                    NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: true));
            }
            else if (vsDegradedRatio >= -_stepDownDropThreshold)
            {
                return AttachCandidateSample(new ThroughputAdjustmentProposal(
                    AutoTurboSpeedAction.LockOptimal, currentTargetWorkers, AutoTurboPhaseState.Optimized,
                    mbps, fps, vsDegradedPct,
                    $"[最適化完了] {currentTargetWorkers}並列で安定 ({mbps:0.00} MB/s) — 省接続で最適維持",
                    IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                    RequiresLimitChange: false, CommitStateChangeOnApproval: true,
                    UpdateBaselineOnCommit: false, _baselineMBps, _baselineFilesPerSec, _baselineBucket,
                    UpdateBestOnCommit: true, currentTargetWorkers, score, mbps, fps, dominantBucket,
                    NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                    NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: true));
            }
            else
            {
                int restoreTo = Math.Min(_preDownProbeWorkers, effectiveSafetyCeiling);
                return AttachCandidateSample(new ThroughputAdjustmentProposal(
                    AutoTurboSpeedAction.RampUp, restoreTo, AutoTurboPhaseState.Optimized,
                    mbps, fps, vsDegradedPct,
                    $"[下方向探索終了] {currentTargetWorkers}並列で低下 ({vsDegradedPct:0.0}%) → 最適の {restoreTo}並列へ復帰",
                    IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                    RequiresLimitChange: restoreTo != currentTargetWorkers, CommitStateChangeOnApproval: true,
                    UpdateBaselineOnCommit: false, _baselineMBps, _baselineFilesPerSec, _baselineBucket,
                    UpdateBestOnCommit: true, restoreTo, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec, dominantBucket,
                    NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                    NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: true));
            }
        }

        if (isQueueTail)
        {
            return AttachCandidateSample(NoOpProposal(currentTargetWorkers, _phaseState, elapsedSeconds, windowConsumed: true, mbps, fps)
                with { CommitStateChangeOnApproval = true });
        }

        string metricBasis = GetMetricBasisLabel(dominantBucket);
        double deltaRatio = _bestScore > 0.0001 ? (score - _bestScore) / _bestScore : 0.0;
        double deltaPct = deltaRatio * 100.0;

        if (deltaRatio >= _rampUpImproveThreshold)
        {
            if (currentTargetWorkers < effectiveSafetyCeiling)
            {
                bool strongSustained = deltaRatio >= Math.Max(_rampUpImproveThreshold * 1.5, 0.12);
                int nextUp = ComputeNextStepSize(currentTargetWorkers, effectiveSafetyCeiling, dominantBucket, strongSustainedImprovement: strongSustained);
                if (nextUp > currentTargetWorkers)
                {
                    return AttachCandidateSample(new ThroughputAdjustmentProposal(
                        AutoTurboSpeedAction.RampUp, nextUp, AutoTurboPhaseState.RampingUp,
                        mbps, fps, deltaPct,
                        $"[速度向上({metricBasis})] {currentTargetWorkers}並列：{mbps:0.00} MB/s / {fps:0.0} files/s (+{deltaPct:0.0}%) → [⚡ 自動加速] {currentTargetWorkers} → {nextUp}並列",
                        IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                        RequiresLimitChange: true, CommitStateChangeOnApproval: true,
                        UpdateBaselineOnCommit: false, _baselineMBps, _baselineFilesPerSec, _baselineBucket,
                        UpdateBestOnCommit: true, currentTargetWorkers, score, mbps, fps, dominantBucket,
                        NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                        NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: true));
                }
            }

            return AttachCandidateSample(new ThroughputAdjustmentProposal(
                AutoTurboSpeedAction.LockOptimal, currentTargetWorkers, AutoTurboPhaseState.Optimized,
                mbps, fps, deltaPct,
                $"[最適化完了] {currentTargetWorkers}並列 / {mbps:0.00} MB/s / {fps:0.0} files/s (+{deltaPct:0.0}%)",
                IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                RequiresLimitChange: false, CommitStateChangeOnApproval: true,
                UpdateBaselineOnCommit: false, _baselineMBps, _baselineFilesPerSec, _baselineBucket,
                UpdateBestOnCommit: true, currentTargetWorkers, score, mbps, fps, dominantBucket,
                NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: false));
        }

        double rawDeltaRatio = _bestScore > 0.0001 ? (rawScore - _bestScore) / _bestScore : 0.0;
        double effectiveDropRatio = _phaseState == AutoTurboPhaseState.Optimized ? Math.Min(deltaRatio, rawDeltaRatio) : deltaRatio;
        if (effectiveDropRatio <= -_stepDownDropThreshold)
        {
            int nextDeg = _consecutiveDegradations + 1;
            bool isExpandingBackoff = currentTargetWorkers > _bestWorkers.Value;
            bool triggerStepDown = isExpandingBackoff
                ? (nextDeg >= 2 || effectiveDropRatio <= -(_stepDownDropThreshold * 1.5))
                : (_consecutiveDropsRequiredFromOptimized <= 1
                    ? (nextDeg >= 2 || effectiveDropRatio <= -(_stepDownDropThreshold * 1.5))
                    : (nextDeg >= _consecutiveDropsRequiredFromOptimized));
            if (triggerStepDown)
            {
                if (isExpandingBackoff)
                {
                    int rollbackTo = Math.Min(_bestWorkers.Value, effectiveSafetyCeiling);
                    return AttachCandidateSample(new ThroughputAdjustmentProposal(
                        AutoTurboSpeedAction.StepDownToBest, rollbackTo, AutoTurboPhaseState.BackingOff,
                        mbps, fps, deltaPct,
                        $"[速度低下({metricBasis})] {currentTargetWorkers}並列：{mbps:0.00} MB/s / {fps:0.0} files/s ({deltaPct:0.0}%) → [自動減速] {currentTargetWorkers} → {rollbackTo}並列（最適候補へ復帰）",
                        IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                        RequiresLimitChange: rollbackTo != currentTargetWorkers, CommitStateChangeOnApproval: true,
                        UpdateBaselineOnCommit: false, _baselineMBps, _baselineFilesPerSec, _baselineBucket,
                        UpdateBestOnCommit: false, _bestWorkers, _bestScore, _bestMBps, _bestFilesPerSec, _bestBucket,
                        NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                        NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: true));
                }
                if (currentTargetWorkers > 1)
                {
                    int lowerTarget = ComputeLowerProbeStep(currentTargetWorkers);
                    if (lowerTarget < currentTargetWorkers)
                    {
                        double dropLogPct = rawDeltaRatio * 100.0;
                        return AttachCandidateSample(new ThroughputAdjustmentProposal(
                            AutoTurboSpeedAction.ProbeDown, lowerTarget, AutoTurboPhaseState.BackingOff,
                            rawMbps, rawFps, dropLogPct,
                            $"[環境変化・速度低下({metricBasis})] {currentTargetWorkers}並列：{rawMbps:0.00} MB/s / {rawFps:0.0} files/s ({dropLogPct:0.0}%) → [自動減速探索] {currentTargetWorkers} → {lowerTarget}並列",
                            IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                            RequiresLimitChange: true, CommitStateChangeOnApproval: true,
                            UpdateBaselineOnCommit: false, _baselineMBps, _baselineFilesPerSec, _baselineBucket,
                            UpdateBestOnCommit: false, _bestWorkers, _bestScore, _bestMBps, _bestFilesPerSec, _bestBucket,
                            NextIsProbingDown: true, currentTargetWorkers, rawScore, rawMbps, rawFps,
                            NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: true,
                            ReplaceConfirmedSampleWorkers: currentTargetWorkers,
                            ReplaceConfirmedSampleMBps: rawMbps,
                            ReplaceConfirmedSampleFilesPerSec: rawFps,
                            ReplaceConfirmedSampleBucket: dominantBucket));
                    }
                }
            }
            return AttachCandidateSample(NoOpProposal(currentTargetWorkers, _phaseState, elapsedSeconds, windowConsumed: true, mbps, fps, deltaPct)
                with { CommitStateChangeOnApproval = true, NextConsecutiveDegradations = nextDeg });
        }

        if (_phaseState is AutoTurboPhaseState.RampingUp or AutoTurboPhaseState.BackingOff or AutoTurboPhaseState.Throttled)
        {
            int targetBest = _bestWorkers.Value < currentTargetWorkers
                ? _bestWorkers.Value
                : currentTargetWorkers;
            if (targetBest < currentTargetWorkers)
            {
                return AttachCandidateSample(new ThroughputAdjustmentProposal(
                    AutoTurboSpeedAction.StepDownToBest, targetBest, AutoTurboPhaseState.Optimized,
                    mbps, fps, deltaPct,
                    $"[最適化完了] {currentTargetWorkers}並列で速度飽和 ({deltaPct:+0.0;-0.0;0.0}%) → 効率最良の {targetBest}並列 ({_bestMBps:0.00} MB/s) へ固定",
                    IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                    RequiresLimitChange: true, CommitStateChangeOnApproval: true,
                    UpdateBaselineOnCommit: false, _baselineMBps, _baselineFilesPerSec, _baselineBucket,
                    UpdateBestOnCommit: false, _bestWorkers, _bestScore, _bestMBps, _bestFilesPerSec, _bestBucket,
                    NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                    NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: true));
            }
            return AttachCandidateSample(new ThroughputAdjustmentProposal(
                AutoTurboSpeedAction.LockOptimal, currentTargetWorkers, AutoTurboPhaseState.Optimized,
                mbps, fps, deltaPct,
                $"[最適化完了] {currentTargetWorkers}並列 / {mbps:0.00} MB/s / {fps:0.0} files/s",
                IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                RequiresLimitChange: false, CommitStateChangeOnApproval: true,
                UpdateBaselineOnCommit: false, _baselineMBps, _baselineFilesPerSec, _baselineBucket,
                UpdateBestOnCommit: false, _bestWorkers, _bestScore, _bestMBps, _bestFilesPerSec, _bestBucket,
                NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: true));
        }

        if (_phaseState == AutoTurboPhaseState.Optimized &&
            !hasConfirmedServerCap &&
            currentTargetWorkers < effectiveSafetyCeiling &&
            (elapsedSeconds - _lastChangeElapsedSec) >= _reevaluationInterval.TotalSeconds)
        {
            int reprobe = ComputeNextStepSize(currentTargetWorkers, effectiveSafetyCeiling, dominantBucket);
            if (reprobe > currentTargetWorkers)
            {
                return AttachCandidateSample(new ThroughputAdjustmentProposal(
                    AutoTurboSpeedAction.RampUp, reprobe, AutoTurboPhaseState.RampingUp,
                    mbps, fps, deltaPct,
                    $"[再評価] 通信環境安定を確認したため {currentTargetWorkers} → {reprobe}並列 を安全再検証",
                    IsDetailedLogOnly: false, WindowConsumed: true, EvaluationElapsedSec: elapsedSeconds,
                    RequiresLimitChange: true, CommitStateChangeOnApproval: true,
                    UpdateBaselineOnCommit: false, _baselineMBps, _baselineFilesPerSec, _baselineBucket,
                    UpdateBestOnCommit: false, _bestWorkers, _bestScore, _bestMBps, _bestFilesPerSec, _bestBucket,
                    NextIsProbingDown: false, _preDownProbeWorkers, _preDownProbeScore, _preDownProbeMBps, _preDownProbeFilesPerSec,
                    NextConsecutiveDegradations: 0, UpdateLastChangeElapsedOnCommit: true));
            }
        }

        return AttachCandidateSample(NoOpProposal(currentTargetWorkers, _phaseState, elapsedSeconds, windowConsumed: true, mbps, fps, deltaPct)
            with { CommitStateChangeOnApproval = true, NextConsecutiveDegradations = 0 });
    }

    /// <summary>
    /// Stage 3 (確定): 安全判定の結果を受け取り、許可された場合のみ内部状態遷移とログ出力を確定する。
    /// P2-03 (v1.6.4): verifyStillCurrentSafetyState が false を返した場合（安全判定直後に別ワーカーが
    /// 安全減速を行った場合）も古い判断を確実に破棄し、Throttled 状態や最新ログとの不整合を防ぐ。
    /// </summary>
    public AutoTurboSpeedDecision CommitProposalOutcome(
        ThroughputAdjustmentProposal proposal,
        bool safetyApproved,
        int appliedLimit,
        Func<bool>? verifyStillCurrentSafetyState = null)
    {
        lock (_sync)
        {
            // P2-03 (v1.7.5) & P2-02 (v1.7.9): 提案生成後に圧縮世代 (CompressionEpoch) または安全世代 (SafetyEpoch) が変化した場合、
            // 並列上限が変わらない安全イベントを含め古い条件で生成された提案・最適候補の確定を確実に棄却する
            if (proposal.CompressionEpochAtProposal != _lastAppliedCompressionEpoch)
            {
                return new AutoTurboSpeedDecision(
                    AutoTurboSpeedAction.None, appliedLimit, _phaseState,
                    proposal.WindowMBps, proposal.WindowFilesPerSec, proposal.DeltaPercent,
                    LogMessage: $"[圧縮世代変化のため提案棄却] 並列数調整提案 ({proposal.Action} → {proposal.ProposedTargetWorkers}並列) は圧縮モード変更前の計測値のため破棄しました",
                    IsDetailedLogOnly: true,
                    WindowConsumed: proposal.WindowConsumed);
            }
            if (proposal.SafetyEpochAtProposal >= 0 && proposal.SafetyEpochAtProposal != _lastAppliedSafetyEpoch)
            {
                return new AutoTurboSpeedDecision(
                    AutoTurboSpeedAction.None, appliedLimit, _phaseState,
                    proposal.WindowMBps, proposal.WindowFilesPerSec, proposal.DeltaPercent,
                    LogMessage: $"[安全世代変化のため提案棄却] 並列数調整提案 ({proposal.Action} → {proposal.ProposedTargetWorkers}並列) は安全制御発生前の計測値のため破棄しました",
                    IsDetailedLogOnly: true,
                    WindowConsumed: proposal.WindowConsumed);
            }

            bool effectiveApproved = safetyApproved && (verifyStillCurrentSafetyState?.Invoke() ?? true);
            if (!effectiveApproved)
            {
                if (proposal.Action == AutoTurboSpeedAction.None)
                {
                    return new AutoTurboSpeedDecision(
                        AutoTurboSpeedAction.None, appliedLimit, _phaseState,
                        proposal.WindowMBps, proposal.WindowFilesPerSec, proposal.DeltaPercent,
                        LogMessage: null,
                        IsDetailedLogOnly: true,
                        WindowConsumed: proposal.WindowConsumed);
                }
                return new AutoTurboSpeedDecision(
                    AutoTurboSpeedAction.None, appliedLimit, _phaseState,
                    proposal.WindowMBps, proposal.WindowFilesPerSec, proposal.DeltaPercent,
                    LogMessage: $"[安全制御優先] 並列数調整提案 ({proposal.Action} → {proposal.ProposedTargetWorkers}並列) を安全状態のため保留し、{appliedLimit}並列を維持しました",
                    IsDetailedLogOnly: true,
                    WindowConsumed: proposal.WindowConsumed);
            }

            if (proposal.CommitStateChangeOnApproval)
            {
                // P2-01 (v1.7.10): 提案確定時にのみ学習サンプル (_confirmedByWorkers)・基準速度・最適候補を反映
                if (proposal.CandidateSampleWorkers.HasValue && proposal.CandidateSampleWindowCount > 0)
                {
                    int sw = proposal.CandidateSampleWorkers.Value;
                    _confirmedByWorkers[sw] = new ConcurrencySample(
                        sw,
                        proposal.CandidateSampleMBps,
                        proposal.CandidateSampleFilesPerSec,
                        proposal.CandidateSampleBucket,
                        proposal.CandidateSampleWindowCount);
                }
                if (proposal.UpdateBaselineOnCommit)
                {
                    _hasBaseline = true;
                    _baselineMBps = proposal.CandidateBaselineMBps;
                    _baselineFilesPerSec = proposal.CandidateBaselineFilesPerSec;
                    _baselineBucket = proposal.CandidateBaselineBucket;
                }
                if (proposal.UpdateBestOnCommit)
                {
                    _bestWorkers = proposal.CandidateBestWorkers;
                    _bestScore = proposal.CandidateBestScore;
                    _bestMBps = proposal.CandidateBestMBps;
                    _bestFilesPerSec = proposal.CandidateBestFilesPerSec;
                    _bestBucket = proposal.CandidateBestBucket;
                }
                if (proposal.ReplaceConfirmedSampleWorkers.HasValue)
                {
                    int w = proposal.ReplaceConfirmedSampleWorkers.Value;
                    _confirmedByWorkers[w] = new ConcurrencySample(
                        w,
                        proposal.ReplaceConfirmedSampleMBps,
                        proposal.ReplaceConfirmedSampleFilesPerSec,
                        proposal.ReplaceConfirmedSampleBucket,
                        1);
                }

                _phaseState = proposal.ProposedPhaseState;
                _isProbingDown = proposal.NextIsProbingDown;
                _preDownProbeWorkers = proposal.NextPreDownProbeWorkers;
                _preDownProbeScore = proposal.NextPreDownProbeScore;
                _preDownProbeMBps = proposal.NextPreDownProbeMBps;
                _preDownProbeFilesPerSec = proposal.NextPreDownProbeFilesPerSec;
                _consecutiveDegradations = proposal.NextConsecutiveDegradations;
                if (proposal.UpdateLastChangeElapsedOnCommit)
                {
                    _lastChangeElapsedSec = proposal.EvaluationElapsedSec;
                }
                // v1.7.10: Action == None の定常・低下観測ウィンドウでは 25 秒維持タイマーを上書きしない
                if (proposal.Action != AutoTurboSpeedAction.None && _phaseState == AutoTurboPhaseState.Optimized)
                {
                    _lastOptimizedLockedElapsedSec = proposal.EvaluationElapsedSec;
                }
                if (proposal.RequiresLimitChange)
                {
                    _optimizationChangeCount++;
                }
            }

            return new AutoTurboSpeedDecision(
                proposal.Action,
                appliedLimit,
                _phaseState,
                proposal.WindowMBps,
                proposal.WindowFilesPerSec,
                proposal.DeltaPercent,
                proposal.LogMessage,
                proposal.IsDetailedLogOnly,
                proposal.WindowConsumed);
        }
    }

    public AutoTurboSpeedDecision EvaluateWindow(
        double elapsedSeconds,
        long totalBytes,
        int completedFiles,
        int currentTargetWorkers,
        int actualActiveWorkers,
        int effectiveSafetyCeiling,
        bool hasConfirmedServerCap,
        int remainingPendingJobs,
        FileSizeBucket dominantBucket,
        int? windowMinActiveWorkers = null,
        double? windowAvgActiveWorkers = null,
        int? windowMaxActiveWorkers = null)
    {
        var proposal = ProposeWindowAdjustment(
            elapsedSeconds, totalBytes, completedFiles, currentTargetWorkers, actualActiveWorkers,
            effectiveSafetyCeiling, hasConfirmedServerCap, remainingPendingJobs, dominantBucket,
            windowMinActiveWorkers, windowAvgActiveWorkers, windowMaxActiveWorkers);
        return CommitProposalOutcome(proposal, safetyApproved: true, appliedLimit: proposal.ProposedTargetWorkers);
    }
}

/// <summary>
/// v1.6.0 / P2-07 (v1.6.4): 開発者向け・再現可能な模擬転送ベンチマークハーネス。
/// ・指定ディレクトリ配下に毎回専用の隔離サブディレクトリを作成し、既存ファイルを絶対に上書き・削除しない。
/// ・ジョブ完走 (JobsAllCompleted) とコンテンツ整合性検証 (IntegrityStatus / IntegrityVerified) を明確に分離する。
/// </summary>
public sealed record BenchmarkScenarioSpec(
    string Name,
    EncryptionOption Protocol,
    int FileCount,
    long FileSizeBytes,
    int SimulatedOptimalConcurrency,
    int SimulatedServerLimit,
    int BaseLatencyMs,
    bool VerifyPayloadSha256 = true,
    int EvaluationWindowMs = 60,
    bool VerifyRealTempFileRoundTrip = false,
    string? TempVerificationDirectory = null);

public sealed record BenchmarkRunMetrics(
    string ModeLabel,
    TimeSpan Duration,
    double AverageMBps,
    double AverageFilesPerSec,
    int CompletedFiles,
    int FailedFiles,
    int MaxActiveWorkers,
    int? OptimalWorkersDetected,
    bool IntegrityVerified,
    bool IsSimulatedBenchmark = true,
    bool UsedAutoTurbo2Optimizer = false,
    int OptimizerDecisionsCount = 0,
    bool PayloadSha256Verified = false,
    int RampUpCount = 0,
    int StepDownCount = 0,
    int FinalTargetWorkers = 0,
    IReadOnlyList<int>? ConcurrencyHistory = null,
    bool SimulatedBufferSha256Verified = false,
    bool RealDiskFileSha256Verified = false,
    bool JobsAllCompleted = false,
    BenchmarkIntegrityStatus IntegrityStatus = BenchmarkIntegrityStatus.NotVerified);

public static class TransferBenchmarkHarness
{
    public static async Task<BenchmarkRunMetrics> RunControlledPoolBenchmarkAsync(
        BenchmarkScenarioSpec spec,
        bool enableAutoTurbo,
        int fixedWorkers,
        CancellationToken ct = default)
    {
        var jobs = Enumerable.Range(0, spec.FileCount).ToList();
        var ch = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleWriter = true });
        foreach (var j in jobs) ch.Writer.TryWrite(j);
        ch.Writer.Complete();

        var sessionClock = new TransferSessionClock();
        var ctrl = enableAutoTurbo
            ? new AutoTurboConcurrencyController(spec.Protocol, spec.FileCount, minRampIntervalOverride: TimeSpan.Zero, throttleCoalesceWindowOverride: TimeSpan.FromMilliseconds(40))
            : null;
        var monitor = new TransferPerformanceMonitor(
            spec.Protocol.ToString(), "Upload", enableAutoTurbo, backupEnabled: false,
            spec.FileCount, ctrl?.CurrentLimit ?? fixedWorkers, sessionClock: sessionClock);
        var runtimeCounters = new WorkerPoolRuntimeCounters(
            elapsedProvider: () => monitor.Elapsed,
            onProcessingWorkersChangedSequenced: (seq, sec, proc) => monitor.RecordProcessingWorkersChangedSequenced(seq, sec, proc));
        var optimizer = enableAutoTurbo
            ? new ThroughputAutoTurboOptimizer(
                spec.Protocol,
                windowDuration: TimeSpan.FromMilliseconds(Math.Max(15, spec.EvaluationWindowMs)),
                stabilizationDelay: TimeSpan.FromMilliseconds(Math.Max(5, spec.EvaluationWindowMs / 3)),
                reevaluationInterval: TimeSpan.FromSeconds(10),
                minRemainingJobsToProbe: 2)
            : null;

        int completed = 0;
        int failed = 0;
        int shaMismatchCount = 0;
        int optimizerDecisions = 0;
        int rampUpCount = 0;
        int stepDownCount = 0;
        var concurrencyHistory = new List<int> { ctrl?.CurrentLimit ?? fixedWorkers };
        var historyLock = new object();

        int payloadSampleLen = (int)Math.Min(Math.Max(64L, spec.FileSizeBytes), 4096L);
        // P2-07 (v1.6.4): 既存ファイルを絶対に保護するため、必ず毎回一意の隔離サブディレクトリのみを使用する
        string? isolatedRunDir = null;
        if (spec.VerifyRealTempFileRoundTrip)
        {
            string parentDir = !string.IsNullOrWhiteSpace(spec.TempVerificationDirectory)
                ? spec.TempVerificationDirectory
                : Path.GetTempPath();
            Directory.CreateDirectory(parentDir);
            isolatedRunDir = Path.Combine(parentDir, $"ftpdx_bench_run_{Guid.NewGuid():N}");
            Directory.CreateDirectory(isolatedRunDir);
        }

        try
        {
            var summary = await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
                jobReader: ch.Reader,
                totalJobCount: spec.FileCount,
                fixedMaxWorkers: fixedWorkers,
                controller: ctrl,
                waitIfGloballyThrottledAsync: null,
                connectWorkerAsync: (_, _, _) => Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object())),
                disposeClientAsync: (_, _) => ValueTask.CompletedTask,
                processJobAsync: async (_, slot, jobIdx, tok) =>
                {
                    monitor.RecordJobStarted(spec.FileSizeBytes);
                    try
                    {
                        int act = Math.Max(1, runtimeCounters.ProcessingWorkers);
                        if (spec.SimulatedServerLimit > 0 && act > spec.SimulatedServerLimit && ctrl != null)
                        {
                            var adj = ctrl.RecordThrottleSignal(ConcurrencyErrorSeverity.ConfirmedServerLimit, act);
                            optimizer?.NotifyServerThrottleOrSafetyBackoff(monitor.Elapsed.TotalSeconds, adj.NewLimit, monitor.TransferredBytes, monitor.CompletedFiles);
                            monitor.ResetPerformanceWindowBaseline(act);
                            monitor.RecordThrottleHit();
                        }

                        if (spec.VerifyPayloadSha256 || spec.VerifyRealTempFileRoundTrip)
                        {
                            byte[] src = new byte[payloadSampleLen];
                            byte seed = (byte)(jobIdx & 0xFF);
                            for (int k = 0; k < src.Length; k++) src[k] = (byte)(seed ^ (k * 31));
                            byte[] hSrc = SHA256.HashData(src);

                            if (spec.VerifyRealTempFileRoundTrip && isolatedRunDir != null)
                            {
                                string tmpPath = Path.Combine(isolatedRunDir, $"job_{jobIdx}_{Guid.NewGuid():N}.ftpdxtmp");
                                string finalPath = Path.Combine(isolatedRunDir, $"job_{jobIdx}.bin");
                                await File.WriteAllBytesAsync(tmpPath, src, tok);
                                File.Move(tmpPath, finalPath, overwrite: true);
                                byte[] readBack = await File.ReadAllBytesAsync(finalPath, tok);
                                byte[] hDisk = SHA256.HashData(readBack);
                                try { File.Delete(finalPath); } catch { }
                                if (!hSrc.AsSpan().SequenceEqual(hDisk))
                                {
                                    Interlocked.Increment(ref shaMismatchCount);
                                    Interlocked.Increment(ref failed);
                                    return new WorkerJobResult<object>(slot.Current, CompletedForRampUp: false, IsAuthFatal: false);
                                }
                            }
                            else
                            {
                                byte[] dst = new byte[payloadSampleLen];
                                Buffer.BlockCopy(src, 0, dst, 0, src.Length);
                                byte[] hDst = SHA256.HashData(dst);
                                if (!hSrc.AsSpan().SequenceEqual(hDst))
                                {
                                    Interlocked.Increment(ref shaMismatchCount);
                                    Interlocked.Increment(ref failed);
                                    return new WorkerJobResult<object>(slot.Current, CompletedForRampUp: false, IsAuthFatal: false);
                                }
                            }
                        }

                        int penaltyMs = act > spec.SimulatedOptimalConcurrency
                            ? (act - spec.SimulatedOptimalConcurrency) * Math.Max(4, spec.BaseLatencyMs)
                            : 0;
                        int waitMs = Math.Max(0, spec.BaseLatencyMs + penaltyMs);
                        if (waitMs > 0) await Task.Delay(waitMs, tok);
                        Interlocked.Increment(ref completed);
                        monitor.RecordFileCompleted(spec.FileSizeBytes);
                        return new WorkerJobResult<object>(slot.Current, CompletedForRampUp: true, IsAuthFatal: false);
                    }
                    finally
                    {
                        monitor.RecordJobEnded(spec.FileSizeBytes);
                    }
                },
                onAuthFatal: null,
                onSecurityRejected: null,
                onRampUp: null,
                ct: ct,
                initialStaggerMs: 0,
                runtimeCounters: runtimeCounters,
                onEvaluateThroughputProposal: (ctrl != null && optimizer != null)
                    ? (curLimit, procWorkers, remJobs) =>
                    {
                        bool inStab = optimizer.IsInStabilizationDelay(monitor.Elapsed.TotalSeconds);
                        if (!monitor.TryConsumeAtomicPerformanceWindow(optimizer.WindowDuration, procWorkers, forceResetOnly: inStab, out var atomicWin))
                        {
                            return null;
                        }
                        var proposal = optimizer.ProposeFromAtomicWindow(
                            atomicWin, curLimit, ctrl.EffectiveCeiling, ctrl.HasLearnedCap, remJobs);
                        return new ManagedThroughputProposal(
                            HasAdjustmentRequest: proposal.Action != AutoTurboSpeedAction.None,
                            RequestedTargetWorkers: proposal.ProposedTargetWorkers,
                            RequiresLimitChange: proposal.RequiresLimitChange,
                            OnSafetyOutcome: (approved, appliedLim) =>
                            {
                                var finalDec = optimizer.CommitProposalOutcome(proposal, approved, appliedLim);
                                if (finalDec.Action != AutoTurboSpeedAction.None)
                                {
                                    Interlocked.Increment(ref optimizerDecisions);
                                    if (finalDec.Action == AutoTurboSpeedAction.RampUp) Interlocked.Increment(ref rampUpCount);
                                    else if (finalDec.Action is AutoTurboSpeedAction.StepDownToBest or AutoTurboSpeedAction.ProbeDown)
                                        Interlocked.Increment(ref stepDownCount);
                                    lock (historyLock)
                                    {
                                        if (concurrencyHistory.Count == 0 || concurrencyHistory[^1] != appliedLim)
                                            concurrencyHistory.Add(appliedLim);
                                    }
                                }
                            });
                    }
                    : null);

            int finalTarget = ctrl?.CurrentLimit ?? fixedWorkers;
            var report = monitor.BuildFinalReport(
                finalTargetWorkers: finalTarget,
                optimalWorkersCandidate: optimizer?.BestWorkers ?? finalTarget,
                baselineInitialMBps: optimizer?.BaselineMBps,
                optimalMBps: optimizer?.BestMBps,
                speedImprovementPercent: optimizer?.ComputeComparableImprovementPercent(),
                completedOverride: completed,
                skippedOverride: 0,
                failedOverride: failed,
                transferredBytesOverride: completed * spec.FileSizeBytes,
                maxActiveWorkersOverride: Math.Max(summary.MaxConcurrentActive, runtimeCounters.MaxConcurrentActive),
                speedImprovementBasis: optimizer?.SpeedImprovementBasis);

            bool jobsAllCompleted = report.CompletedFiles == spec.FileCount && report.FailedFiles == 0 && !summary.UnexpectedExceptions.Any();
            bool shaRequested = spec.VerifyPayloadSha256 || spec.VerifyRealTempFileRoundTrip;
            BenchmarkIntegrityStatus integrityStatus;
            if (!shaRequested)
            {
                integrityStatus = BenchmarkIntegrityStatus.NotVerified;
            }
            else if (jobsAllCompleted && Volatile.Read(ref shaMismatchCount) == 0)
            {
                integrityStatus = BenchmarkIntegrityStatus.Verified;
            }
            else
            {
                integrityStatus = BenchmarkIntegrityStatus.Failed;
            }

            bool diskShaOk = spec.VerifyRealTempFileRoundTrip && integrityStatus == BenchmarkIntegrityStatus.Verified;
            bool bufShaOk = !spec.VerifyRealTempFileRoundTrip && spec.VerifyPayloadSha256 && integrityStatus == BenchmarkIntegrityStatus.Verified;

            return new BenchmarkRunMetrics(
                ModeLabel: enableAutoTurbo ? "Auto-Turbo 2.0 (Simulated)" : $"Fixed {fixedWorkers}x (Simulated)",
                Duration: report.TotalWallDuration,
                AverageMBps: report.AverageMBps,
                AverageFilesPerSec: report.AverageFilesPerSec,
                CompletedFiles: report.CompletedFiles,
                FailedFiles: report.FailedFiles,
                MaxActiveWorkers: report.MaxActiveWorkers,
                OptimalWorkersDetected: report.OptimalWorkersCandidate,
                IntegrityVerified: integrityStatus == BenchmarkIntegrityStatus.Verified,
                IsSimulatedBenchmark: true,
                UsedAutoTurbo2Optimizer: optimizer != null,
                OptimizerDecisionsCount: Volatile.Read(ref optimizerDecisions),
                PayloadSha256Verified: diskShaOk || bufShaOk,
                RampUpCount: Volatile.Read(ref rampUpCount),
                StepDownCount: Volatile.Read(ref stepDownCount),
                FinalTargetWorkers: finalTarget,
                ConcurrencyHistory: concurrencyHistory,
                SimulatedBufferSha256Verified: bufShaOk,
                RealDiskFileSha256Verified: diskShaOk,
                JobsAllCompleted: jobsAllCompleted,
                IntegrityStatus: integrityStatus);
        }
        finally
        {
            if (isolatedRunDir != null && Directory.Exists(isolatedRunDir))
            {
                try { Directory.Delete(isolatedRunDir, recursive: true); } catch { }
            }
        }
    }
}
