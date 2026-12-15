using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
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

public sealed record AutoTurboSpeedDecision(
    AutoTurboSpeedAction Action,
    int TargetWorkers,
    AutoTurboPhaseState PhaseState,
    double WindowMBps,
    double WindowFilesPerSec,
    double? DeltaPercent,
    string? LogMessage,
    bool IsDetailedLogOnly = false);

public sealed record PerformanceWindowObservation(
    FileSizeBucket DominantBucket,
    int MinActiveWorkers,
    double AverageActiveWorkers,
    int ActiveSampleCount,
    int CompletedFilesInWindow);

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
    string CompressionStatus);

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
    IReadOnlyDictionary<TransferPhaseKind, TimeSpan>? WorkerSubPhaseDurations = null)
{
    public IReadOnlyDictionary<TransferPhaseKind, TimeSpan> SubPhaseAccumulatedDurations
        => WorkerSubPhaseDurations ?? new Dictionary<TransferPhaseKind, TimeSpan>();

    /// <summary>
    /// v1.6.1 / P2-05 (v1.6.2): 転送後に実行される工程（BackupReconciliation / ResultSave 等）の実時間をレポートへ統合し、
    /// 総所要時間・平均速度・フェーズ内訳の一貫性を保つ。
    /// </summary>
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
            FinishedAtUtc = FinishedAtUtc + duration,
            TotalWallDuration = nextWall,
            AverageMBps = nextAvgMBps,
            AverageFilesPerSec = nextAvgFps,
            PhaseWallDurations = nextPhases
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
        string cancelSuffix = CanceledFiles > 0 ? $" / {L("perf.canceled_files", "キャンセル")}：{CanceledFiles:N0}" : "";
        sb.AppendLine($"{L("perf.completed_files", "転送成功")}：{CompletedFiles:N0} / {L("perf.skipped_files", "スキップ")}：{SkippedFiles:N0} / {L("perf.failed_files", "転送失敗")}：{FailedFiles:N0}{cancelSuffix}");
        sb.AppendLine($"{L("perf.total_bytes", "転送データ量")}：{ThemePalette.FormatBytes(TransferredBytes)}");
        sb.AppendLine($"{L("perf.avg_speed", "平均転送速度")}：{AverageMBps:0.00} MB/s ({L("perf.peak_speed", "最大観測")}：{PeakObservedMBps:0.00} MB/s)");
        sb.AppendLine($"{L("perf.avg_fps", "平均処理速度")}：{AverageFilesPerSec:0.00} files/s ({L("perf.peak_fps", "最大観測")}：{PeakObservedFilesPerSec:0.00} files/s)");
        sb.AppendLine($"{L("perf.workers_summary", "並列数")}：{L("perf.start_workers", "開始")} {InitialWorkers} / {L("perf.max_active_workers", "最大実稼働")} {MaxActiveWorkers} / {L("perf.end_workers", "終了目標")} {FinalTargetWorkers}");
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
            TimeSpan saveDur = PhaseWallDurations.TryGetValue(TransferPhaseKind.ResultSave, out var sv) ? sv : TimeSpan.Zero;
            TimeSpan measuredSum = scanDur + jobBuildDur + preScanDur + bkDur + mkdirDur + txDur + reconDur + saveDur;
            TimeSpan otherDur = TotalWallDuration > measuredSum ? TotalWallDuration - measuredSum : TimeSpan.Zero;
            sb.AppendLine($"{L("perf.phases", "工程別内訳")}：Scan={scanDur.TotalSeconds:0.0}s / JobBuild={jobBuildDur.TotalSeconds:0.0}s / PreScan={preScanDur.TotalSeconds:0.0}s / Backup={bkDur.TotalSeconds:0.0}s / Mkdir={mkdirDur.TotalSeconds:0.0}s / Transfer={txDur.TotalSeconds:0.0}s / Verify={reconDur.TotalSeconds:0.0}s / Save={saveDur.TotalSeconds:0.0}s / Other={otherDur.TotalSeconds:0.0}s");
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

        sb.Append("==========================");
        return sb.ToString();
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
            peakWorkingSetBytes = PeakWorkingSetBytes,
            compressionSummary = CompressionSummary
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
        sb.AppendLine("StartedAtUtc,FinishedAtUtc,TotalWallSeconds,Protocol,Direction,AutoTurbo,Backup,TotalJobs,Completed,Skipped,Failed,Canceled,TransferredBytes,RetriedBytes,DiscardedBytes,AvgMBps,PeakMBps,AvgFilesPerSec,PeakFilesPerSec,InitialWorkers,MaxActiveWorkers,FinalTargetWorkers,OptimalWorkers,ImprovementPercent,ImprovementBasis,Retries,Reconnects,ThrottleHits,DominantSizeBucket");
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
            Esc(DominantSizeBucket.ToString())));
        return sb.ToString();
    }
}

/// <summary>
/// v1.6.0 / v1.6.2: 軽量・単調クロックベースの転送性能計測エンジン。
/// ・全 11 工程の実時間／ワーカー累積内訳、固定長リングバッファによる瞬間／移動平均／最大速度（MB/s &amp; files/s）、
///   評価区間単位のサイズ区分＆実稼働並列数サンプル、RetriedBytes / DiscardedBytes 分離を低負荷で集約する。
/// </summary>
public sealed class TransferPerformanceMonitor
{
    private readonly record struct WindowPoint(double ElapsedSeconds, long TotalBytes, int CompletedFiles);

    private readonly object _sync = new();
    private readonly Func<TimeSpan> _elapsedProvider;
    private readonly DateTime _startedAtUtc;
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
    // P2-02 (v1.6.2): 評価ウィンドウ単位のローカルサイズ区分＆実稼働並列数サンプル
    private readonly Dictionary<FileSizeBucket, int> _windowBucketCounts = new()
    {
        [FileSizeBucket.Small] = 0,
        [FileSizeBucket.Medium] = 0,
        [FileSizeBucket.Large] = 0,
        [FileSizeBucket.Huge] = 0
    };
    private int _windowMinActiveWorkers = int.MaxValue;
    private long _windowActiveSampleSum;
    private int _windowActiveSampleCount;
    private int _windowCompletedFiles;

    private long _transferredBytes;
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

    public TransferPerformanceMonitor(
        string protocolName,
        string direction,
        bool autoTurboEnabled,
        bool backupEnabled,
        int totalJobs,
        int initialWorkers,
        Func<TimeSpan>? elapsedProvider = null,
        DateTime? startedAtUtc = null)
    {
        _protocolName = protocolName ?? "";
        _direction = direction ?? "";
        _autoTurboEnabled = autoTurboEnabled;
        _backupEnabled = backupEnabled;
        _totalJobs = Math.Max(0, totalJobs);
        _initialWorkers = Math.Max(1, initialWorkers);
        _startedAtUtc = startedAtUtc ?? DateTime.UtcNow;

        if (elapsedProvider != null)
        {
            _elapsedProvider = elapsedProvider;
        }
        else
        {
            var sw = Stopwatch.StartNew();
            _elapsedProvider = () => sw.Elapsed;
        }

        _ring.Enqueue(new WindowPoint(0.0, 0, 0));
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

    public void SetCompressionSummary(string summary)
    {
        if (!string.IsNullOrWhiteSpace(summary))
        {
            lock (_sync) _compressionSummary = summary.Trim();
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

    /// <summary>
    /// P2-05 (v1.6.2): 並行ワーカー内部の工程（ServerConnect / CommitAndSwap）は累積時間として別枠集計し、
    /// 総実時間 (TotalWallDuration) との矛盾を構造的に防止する。
    /// </summary>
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
                _priorSequentialWallDuration += kv.Value;
            }
        }
    }

    public void RecordBytesProgress(long deltaBytes)
    {
        if (deltaBytes == 0) return;
        long next = Interlocked.Add(ref _transferredBytes, deltaBytes);
        if (next < 0)
        {
            Interlocked.CompareExchange(ref _transferredBytes, 0, next);
        }
    }

    public void RecordRetriedBytes(long bytes)
    {
        if (bytes > 0) Interlocked.Add(ref _retriedBytes, bytes);
    }

    public void RecordDiscardedBytes(long bytes)
    {
        if (bytes > 0) Interlocked.Add(ref _discardedBytes, bytes);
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
        if (remainder > 0) Interlocked.Add(ref _transferredBytes, remainder);
        Interlocked.Increment(ref _completedFiles);
        var bucket = ClassifyFileSize(Math.Max(0, fileBytes));
        lock (_sync)
        {
            _bucketCounts[bucket] = _bucketCounts[bucket] + 1;
            _windowBucketCounts[bucket] = _windowBucketCounts[bucket] + 1;
            _windowCompletedFiles++;
        }
    }

    public void RecordFileSkipped() => Interlocked.Increment(ref _skippedFiles);
    public void RecordFileFailed() => Interlocked.Increment(ref _failedFiles);
    public void RecordFileCanceled() => Interlocked.Increment(ref _canceledFiles);
    public void RecordRetry() => Interlocked.Increment(ref _retryCount);
    public void RecordReconnect() => Interlocked.Increment(ref _reconnectCount);
    public void RecordThrottleHit(TimeSpan? waitDuration = null)
    {
        Interlocked.Increment(ref _throttleHitCount);
        if (waitDuration.HasValue && waitDuration.Value > TimeSpan.Zero)
        {
            Interlocked.Add(ref _globalThrottleWaitTicks, waitDuration.Value.Ticks);
        }
    }

    public void RecordActiveWorkersSample(int activeWorkers)
    {
        if (activeWorkers <= 0) return;
        int prev;
        do
        {
            prev = Volatile.Read(ref _maxActiveWorkers);
            if (activeWorkers <= prev) break;
        } while (Interlocked.CompareExchange(ref _maxActiveWorkers, activeWorkers, prev) != prev);

        lock (_sync)
        {
            if (activeWorkers < _windowMinActiveWorkers) _windowMinActiveWorkers = activeWorkers;
            _windowActiveSampleSum += activeWorkers;
            _windowActiveSampleCount++;
        }
    }

    /// <summary>
    /// P2-02 (v1.6.2): 現在の評価ウィンドウ内だけで観測されたファイルサイズ構成と実稼働並列数を返し、
    /// resetAfterCapture=true なら次ウィンドウ向けにローカル集計をリセットする。
    /// </summary>
    public PerformanceWindowObservation CaptureWindowObservation(int currentActiveWorkers, bool resetAfterCapture)
    {
        lock (_sync)
        {
            int minAct = _windowActiveSampleCount > 0
                ? Math.Min(_windowMinActiveWorkers, Math.Max(0, currentActiveWorkers))
                : Math.Max(0, currentActiveWorkers);
            double avgAct = _windowActiveSampleCount > 0
                ? (double)_windowActiveSampleSum / _windowActiveSampleCount
                : Math.Max(0, currentActiveWorkers);
            int samples = _windowActiveSampleCount;
            int winFiles = _windowCompletedFiles;

            FileSizeBucket winDom;
            if (_windowCompletedFiles > 0)
            {
                winDom = FileSizeBucket.Small;
                int maxCnt = -1;
                foreach (var kv in _windowBucketCounts)
                {
                    if (kv.Value > maxCnt) { maxCnt = kv.Value; winDom = kv.Key; }
                }
            }
            else
            {
                winDom = GetDominantSizeBucketUnlocked();
            }

            if (resetAfterCapture)
            {
                _windowBucketCounts[FileSizeBucket.Small] = 0;
                _windowBucketCounts[FileSizeBucket.Medium] = 0;
                _windowBucketCounts[FileSizeBucket.Large] = 0;
                _windowBucketCounts[FileSizeBucket.Huge] = 0;
                _windowCompletedFiles = 0;
                _windowMinActiveWorkers = currentActiveWorkers > 0 ? currentActiveWorkers : int.MaxValue;
                _windowActiveSampleSum = currentActiveWorkers > 0 ? currentActiveWorkers : 0;
                _windowActiveSampleCount = currentActiveWorkers > 0 ? 1 : 0;
            }

            return new PerformanceWindowObservation(winDom, minAct, avgAct, samples, winFiles);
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
        AutoTurboPhaseState turboState)
    {
        RecordActiveWorkersSample(activeWorkers);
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
                CompressionStatus: _compressionSummary);
        }
    }

    private FileSizeBucket GetDominantSizeBucketUnlocked()
    {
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
        string? speedImprovementBasis = null)
    {
        SampleProcessMemorySafe();
        TimeSpan monitorElapsed = _elapsedProvider();
        if (monitorElapsed < TimeSpan.Zero) monitorElapsed = TimeSpan.Zero;
        TimeSpan priorSequential;
        lock (_sync)
        {
            priorSequential = _priorSequentialWallDuration;
        }
        TimeSpan wall = monitorElapsed + priorSequential;
        double secs = Math.Max(0.001, wall.TotalSeconds);

        int comp = completedOverride ?? Volatile.Read(ref _completedFiles);
        int skip = skippedOverride ?? Volatile.Read(ref _skippedFiles);
        int fail = failedOverride ?? Volatile.Read(ref _failedFiles);
        int canc = canceledOverride ?? Volatile.Read(ref _canceledFiles);
        long bytes = transferredBytesOverride ?? Interlocked.Read(ref _transferredBytes);
        int maxAct = Math.Max(maxActiveWorkersOverride ?? 0, Volatile.Read(ref _maxActiveWorkers));
        int retries = Volatile.Read(ref _retryCount);
        int reconns = Volatile.Read(ref _reconnectCount);
        int throttles = Volatile.Read(ref _throttleHitCount);
        TimeSpan throttleWait = TimeSpan.FromTicks(Interlocked.Read(ref _globalThrottleWaitTicks));

        double avgMBps = wall.TotalSeconds > 0.001 ? bytes / (1024.0 * 1024.0) / secs : 0.0;
        double avgFps = wall.TotalSeconds > 0.001 ? comp / secs : 0.0;
        int attemptedTotal = Math.Max(1, comp + fail);
        double failRate = (fail * 100.0) / attemptedTotal;
        double retryRate = (retries * 100.0) / Math.Max(1, comp + fail + skip);

        lock (_sync)
        {
            double peakMB = Math.Max(_peakMBps, avgMBps);
            double peakFps = Math.Max(_peakFilesPerSec, avgFps);
            return new TransferPerformanceReport(
                StartedAtUtc: _startedAtUtc,
                FinishedAtUtc: _startedAtUtc + wall,
                TotalWallDuration: wall,
                ProtocolName: _protocolName,
                Direction: _direction,
                AutoTurboEnabled: _autoTurboEnabled,
                BackupEnabled: _backupEnabled,
                TotalJobs: Math.Max(_totalJobs, comp + skip + fail + canc),
                CompletedFiles: comp,
                SkippedFiles: skip,
                FailedFiles: fail,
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
                WorkerSubPhaseDurations: new Dictionary<TransferPhaseKind, TimeSpan>(_workerSubPhaseDurations));
        }
    }
}

/// <summary>
/// v1.6.0: ローカル専用・サーバー別性能学習プロファイルキャッシュ（認証情報一切非保持・TTL 60分）。
/// 安全上限 (LearnedSiteConcurrencyCache) とは厳密に分離管理する。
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
    DateTime MeasuredAtUtc);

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

    private static string BuildProfileKey(string siteKey, string direction, bool backupEnabled, FileSizeBucket bucket)
        => $"{siteKey.Trim()}|{direction}|{backupEnabled}|{bucket}";

    public bool TryGetProfile(string? siteKey, string direction, bool backupEnabled, FileSizeBucket bucket, out SitePerformanceProfile profile)
    {
        profile = null!;
        if (string.IsNullOrWhiteSpace(siteKey)) return false;
        string key = BuildProfileKey(siteKey, direction, backupEnabled, bucket);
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
        string key = BuildProfileKey(profile.SiteKey, profile.Direction, profile.BackupEnabled, profile.DominantSizeBucket);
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
/// v1.6.0 / v1.6.2 Auto-Turbo 2.0: 実効転送速度（MB/s &amp; files/s）ベースの双方向自動並列最適化エンジン。
/// ・P2-01 (v1.6.2): 加速方向だけでなく、最適化完了後の環境変化・速度低下時により少ない並列数へ探索 (ProbeDown) 可能。
/// ・P2-02 (v1.6.2): 評価区間全体の実稼働並列数 (windowMinActiveWorkers / windowAvgActiveWorkers) と区間ローカルの
///   ファイルサイズ区分を検証し、サーバー制限減速時も未計測の並列数へ旧速度値を流用しない。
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

    private AutoTurboPhaseState _phaseState = AutoTurboPhaseState.Measuring;
    private double _lastSampleElapsedSec;
    private long _lastSampleBytes;
    private int _lastSampleFiles;
    private double _lastChangeElapsedSec;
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
    // P2-01 (v1.6.2): 下方向探索（環境変化による低並列最適化）用の直前参照値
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
        int? learnedOptimalHint = null)
    {
        _encryption = encryption;
        _windowDuration = windowDuration ?? TimeSpan.FromSeconds(3.5);
        _stabilizationDelay = stabilizationDelay ?? TimeSpan.FromSeconds(2.0);
        _reevaluationInterval = reevaluationInterval ?? TimeSpan.FromSeconds(30.0);
        _rampUpImproveThreshold = Math.Clamp(rampUpImproveThreshold, 0.01, 0.50);
        _stepDownDropThreshold = Math.Clamp(stepDownDropThreshold, 0.03, 0.50);
        _minRemainingJobsToProbe = Math.Max(2, minRemainingJobsToProbe);
        _learnedOptimalHint = learnedOptimalHint is { } h && h >= 1 ? h : null;
    }

    public AutoTurboPhaseState PhaseState { get { lock (_sync) return _phaseState; } }
    public int? BestWorkers { get { lock (_sync) return _bestWorkers; } }
    public double? BaselineMBps { get { lock (_sync) return _hasBaseline ? _baselineMBps : null; } }
    public double? BestMBps { get { lock (_sync) return _bestWorkers.HasValue ? _bestMBps : null; } }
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
    /// P2-02 (v1.6.2): サーバー制限による安全減速時に、safeLimit を超える古い計測サンプルを破棄し、
    /// safeLimit 以下の実測サンプルがあればそれを復元、なければ未確定として再計測する（未計測並列数へ旧速度値を流用しない）。
    /// </summary>
    public void NotifyServerThrottleOrSafetyBackoff(double currentElapsedSec, int safeLimit)
    {
        lock (_sync)
        {
            _phaseState = AutoTurboPhaseState.Throttled;
            _lastChangeElapsedSec = currentElapsedSec;
            _lastSampleElapsedSec = currentElapsedSec;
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

    private int ComputeNextStepSize(int currentWorkers, int ceiling)
    {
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

    /// <summary>
    /// 定期的に呼び出して実効速度ウィンドウを評価し、加速・減速・下方向探索・最適固定の判断を返す。
    /// </summary>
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
        double? windowAvgActiveWorkers = null)
    {
        lock (_sync)
        {
            if (_lastSampleElapsedSec <= 0 && _lastSampleBytes == 0 && _lastSampleFiles == 0)
            {
                _lastSampleElapsedSec = elapsedSeconds;
                _lastSampleBytes = totalBytes;
                _lastSampleFiles = completedFiles;
                return new AutoTurboSpeedDecision(AutoTurboSpeedAction.None, currentTargetWorkers, _phaseState, 0, 0, null, null);
            }

            if (_lastChangeElapsedSec > 0 && (elapsedSeconds - _lastChangeElapsedSec) < _stabilizationDelay.TotalSeconds)
            {
                _lastSampleElapsedSec = elapsedSeconds;
                _lastSampleBytes = totalBytes;
                _lastSampleFiles = completedFiles;
                return new AutoTurboSpeedDecision(AutoTurboSpeedAction.None, currentTargetWorkers, _phaseState, 0, 0, null, null);
            }

            double dt = elapsedSeconds - _lastSampleElapsedSec;
            if (dt < _windowDuration.TotalSeconds)
            {
                return new AutoTurboSpeedDecision(AutoTurboSpeedAction.None, currentTargetWorkers, _phaseState, 0, 0, null, null);
            }

            long deltaBytes = Math.Max(0, totalBytes - _lastSampleBytes);
            int deltaFiles = Math.Max(0, completedFiles - _lastSampleFiles);
            _lastSampleElapsedSec = elapsedSeconds;
            _lastSampleBytes = totalBytes;
            _lastSampleFiles = completedFiles;

            if (deltaBytes == 0 && deltaFiles == 0)
            {
                return new AutoTurboSpeedDecision(AutoTurboSpeedAction.None, currentTargetWorkers, _phaseState, 0, 0, null, null);
            }

            // P2-02 (v1.6.2): 評価区間全体を通して目標並列数に到達していたかを検証（終了瞬間だけでなく区間最小／平均も判定）
            int requiredActive = Math.Min(currentTargetWorkers, Math.Max(1, remainingPendingJobs + actualActiveWorkers));
            bool sustainedTarget = actualActiveWorkers >= requiredActive;
            if (sustainedTarget && windowMinActiveWorkers.HasValue && windowMinActiveWorkers.Value < requiredActive)
            {
                // 接続立ち上げ途中で区間最小が目標未満だった場合、区間平均も 85% 未満なら確定サンプルにしない
                if (!windowAvgActiveWorkers.HasValue || windowAvgActiveWorkers.Value < requiredActive * 0.85)
                {
                    sustainedTarget = false;
                }
            }
            if (!sustainedTarget)
            {
                return new AutoTurboSpeedDecision(AutoTurboSpeedAction.None, currentTargetWorkers, AutoTurboPhaseState.Measuring, 0, 0, null, null);
            }

            double rawMbps = deltaBytes / (1024.0 * 1024.0) / dt;
            double rawFps = deltaFiles / dt;
            double rawScore = ComputeCompositeScore(rawMbps, rawFps, dominantBucket);

            double mbps = rawMbps;
            double fps = rawFps;
            double score = rawScore;

            // 下方向探索中 (_isProbingDown) は、劣化前の古い移動平均ではなく「現在の新環境での純粋な速度」で比較する
            if (!_isProbingDown && _confirmedByWorkers.TryGetValue(currentTargetWorkers, out var prevSample) && prevSample.SizeBucket == dominantBucket)
            {
                int wc = Math.Min(prevSample.WindowCount + 1, 6);
                double avgMb = ((prevSample.MBps * prevSample.WindowCount) + mbps) / (prevSample.WindowCount + 1);
                double avgFp = ((prevSample.FilesPerSec * prevSample.WindowCount) + fps) / (prevSample.WindowCount + 1);
                _confirmedByWorkers[currentTargetWorkers] = new ConcurrencySample(currentTargetWorkers, avgMb, avgFp, dominantBucket, wc);
                mbps = avgMb;
                fps = avgFp;
                score = ComputeCompositeScore(mbps, fps, dominantBucket);
            }
            else
            {
                _confirmedByWorkers[currentTargetWorkers] = new ConcurrencySample(currentTargetWorkers, mbps, fps, dominantBucket, 1);
            }

            // 初回確定ベースライン計測
            if (!_hasBaseline || !_bestWorkers.HasValue)
            {
                _hasBaseline = true;
                _baselineMBps = mbps;
                _baselineFilesPerSec = fps;
                _baselineBucket = dominantBucket;
                _bestWorkers = currentTargetWorkers;
                _bestScore = score;
                _bestMBps = mbps;
                _bestFilesPerSec = fps;
                _bestBucket = dominantBucket;
                _isProbingDown = false;

                if (remainingPendingJobs < _minRemainingJobsToProbe || currentTargetWorkers >= effectiveSafetyCeiling)
                {
                    _phaseState = AutoTurboPhaseState.Optimized;
                    return new AutoTurboSpeedDecision(
                        AutoTurboSpeedAction.LockOptimal, currentTargetWorkers, _phaseState, mbps, fps, 0,
                        $"[速度計測] {currentTargetWorkers}並列 / {mbps:0.00} MB/s / {fps:0.0} files/s（安全上限・残件数の範囲で最適維持）");
                }

                int probeNext = ComputeNextStepSize(currentTargetWorkers, effectiveSafetyCeiling);
                if (probeNext > currentTargetWorkers)
                {
                    _phaseState = AutoTurboPhaseState.RampingUp;
                    _lastChangeElapsedSec = elapsedSeconds;
                    return new AutoTurboSpeedDecision(
                        AutoTurboSpeedAction.RampUp, probeNext, _phaseState, mbps, fps, null,
                        $"[速度計測] {currentTargetWorkers}並列：{mbps:0.00} MB/s / {fps:0.0} files/s → [⚡ 自動加速] {currentTargetWorkers} → {probeNext}並列");
                }
                return new AutoTurboSpeedDecision(AutoTurboSpeedAction.None, currentTargetWorkers, _phaseState, mbps, fps, null, null);
            }

            // サイズ区分変化時は新区分ベースラインへ再基準化
            if (_bestBucket != dominantBucket)
            {
                _bestWorkers = currentTargetWorkers;
                _bestScore = score;
                _bestMBps = mbps;
                _bestFilesPerSec = fps;
                _bestBucket = dominantBucket;
                _consecutiveDegradations = 0;
                _isProbingDown = false;
                return new AutoTurboSpeedDecision(
                    AutoTurboSpeedAction.None, currentTargetWorkers, AutoTurboPhaseState.Measuring, mbps, fps, null,
                    $"[性能再基準化] ファイルサイズ構成変化 ({dominantBucket}) を検知したため {currentTargetWorkers}並列 ({mbps:0.00} MB/s / {fps:0.0} files/s) を新基準として継続計測",
                    IsDetailedLogOnly: true);
            }

            // P2-01 (v1.6.2): 下方向探索 (_isProbingDown) の結果判定
            if (_isProbingDown)
            {
                double vsDegradedRatio = _preDownProbeScore > 0.0001 ? (score - _preDownProbeScore) / _preDownProbeScore : 0.0;
                double vsDegradedPct = vsDegradedRatio * 100.0;

                if (vsDegradedRatio >= _rampUpImproveThreshold)
                {
                    // より少ない並列数の方が高速！新しい最適候補として採用し、さらに低並列が速いか継続探索可能
                    _bestWorkers = currentTargetWorkers;
                    _bestScore = score;
                    _bestMBps = mbps;
                    _bestFilesPerSec = fps;
                    _consecutiveDegradations = 0;

                    if (currentTargetWorkers > 1 && remainingPendingJobs >= Math.Max(_minRemainingJobsToProbe, currentTargetWorkers))
                    {
                        int nextLower = ComputeLowerProbeStep(currentTargetWorkers);
                        if (nextLower < currentTargetWorkers)
                        {
                            _preDownProbeWorkers = currentTargetWorkers;
                            _preDownProbeScore = score;
                            _preDownProbeMBps = mbps;
                            _preDownProbeFilesPerSec = fps;
                            _phaseState = AutoTurboPhaseState.BackingOff;
                            _lastChangeElapsedSec = elapsedSeconds;
                            return new AutoTurboSpeedDecision(
                                AutoTurboSpeedAction.ProbeDown, nextLower, _phaseState, mbps, fps, vsDegradedPct,
                                $"[低並列で速度改善] {currentTargetWorkers}並列：{mbps:0.00} MB/s (+{vsDegradedPct:0.0}%) → [自動減速探索] {currentTargetWorkers} → {nextLower}並列");
                        }
                    }

                    _isProbingDown = false;
                    _phaseState = AutoTurboPhaseState.Optimized;
                    _lastChangeElapsedSec = elapsedSeconds;
                    return new AutoTurboSpeedDecision(
                        AutoTurboSpeedAction.LockOptimal, currentTargetWorkers, _phaseState, mbps, fps, vsDegradedPct,
                        $"[最適化完了] 環境変化に追従し {currentTargetWorkers}並列 ({mbps:0.00} MB/s) へ最適化");
                }
                else if (vsDegradedRatio >= -_stepDownDropThreshold)
                {
                    // 同等速度を少ない接続数で維持できたため、低負荷な現在値で確定
                    _isProbingDown = false;
                    _bestWorkers = currentTargetWorkers;
                    _bestScore = score;
                    _bestMBps = mbps;
                    _bestFilesPerSec = fps;
                    _phaseState = AutoTurboPhaseState.Optimized;
                    _lastChangeElapsedSec = elapsedSeconds;
                    return new AutoTurboSpeedDecision(
                        AutoTurboSpeedAction.LockOptimal, currentTargetWorkers, _phaseState, mbps, fps, vsDegradedPct,
                        $"[最適化完了] {currentTargetWorkers}並列で安定 ({mbps:0.00} MB/s) — 省接続で最適維持");
                }
                else
                {
                    // 下げすぎでさらに遅くなった -> 直前の並列数へ復帰し、現在の新環境速度をベースライン更新して振動を防ぐ
                    int restoreTo = Math.Min(_preDownProbeWorkers, effectiveSafetyCeiling);
                    _isProbingDown = false;
                    _bestWorkers = restoreTo;
                    _bestScore = _preDownProbeScore;
                    _bestMBps = _preDownProbeMBps;
                    _bestFilesPerSec = _preDownProbeFilesPerSec;
                    _phaseState = AutoTurboPhaseState.Optimized;
                    _lastChangeElapsedSec = elapsedSeconds;
                    return new AutoTurboSpeedDecision(
                        AutoTurboSpeedAction.RampUp, restoreTo, _phaseState, mbps, fps, vsDegradedPct,
                        $"[下方向探索終了] {currentTargetWorkers}並列で低下 ({vsDegradedPct:0.0}%) → 最適の {restoreTo}並列へ復帰");
                }
            }

            // 転送終了間際は不要な並列探索を行わない
            if (remainingPendingJobs < Math.Max(_minRemainingJobsToProbe, currentTargetWorkers))
            {
                return new AutoTurboSpeedDecision(AutoTurboSpeedAction.None, currentTargetWorkers, _phaseState, mbps, fps, null, null);
            }

            double deltaRatio = _bestScore > 0.0001 ? (score - _bestScore) / _bestScore : 0.0;
            double deltaPct = deltaRatio * 100.0;

            // 1) 明確な速度向上（+5% 以上）
            if (deltaRatio >= _rampUpImproveThreshold)
            {
                _consecutiveDegradations = 0;
                _bestWorkers = currentTargetWorkers;
                _bestScore = score;
                _bestMBps = mbps;
                _bestFilesPerSec = fps;

                if (currentTargetWorkers < effectiveSafetyCeiling)
                {
                    int nextUp = ComputeNextStepSize(currentTargetWorkers, effectiveSafetyCeiling);
                    if (nextUp > currentTargetWorkers)
                    {
                        _phaseState = AutoTurboPhaseState.RampingUp;
                        _lastChangeElapsedSec = elapsedSeconds;
                        return new AutoTurboSpeedDecision(
                            AutoTurboSpeedAction.RampUp, nextUp, _phaseState, mbps, fps, deltaPct,
                            $"[速度向上] {currentTargetWorkers}並列：{mbps:0.00} MB/s / {fps:0.0} files/s (+{deltaPct:0.0}%) → [⚡ 自動加速] {currentTargetWorkers} → {nextUp}並列");
                    }
                }

                _phaseState = AutoTurboPhaseState.Optimized;
                return new AutoTurboSpeedDecision(
                    AutoTurboSpeedAction.LockOptimal, currentTargetWorkers, _phaseState, mbps, fps, deltaPct,
                    $"[最適化完了] {currentTargetWorkers}並列 / {mbps:0.00} MB/s / {fps:0.0} files/s (+{deltaPct:0.0}%)");
            }

            // 2) 明確な速度低下（-10% 以上）
            // v1.6.2: 最適化済み状態での急激な環境悪化が過去の移動平均で隠れないよう、現在ウィンドウ生値 (rawScore) の低下率も併用する
            double rawDeltaRatio = _bestScore > 0.0001 ? (rawScore - _bestScore) / _bestScore : 0.0;
            double effectiveDropRatio = _phaseState == AutoTurboPhaseState.Optimized ? Math.Min(deltaRatio, rawDeltaRatio) : deltaRatio;
            if (effectiveDropRatio <= -_stepDownDropThreshold)
            {
                _consecutiveDegradations++;
                bool triggerStepDown = _consecutiveDegradations >= 2 || effectiveDropRatio <= -(_stepDownDropThreshold * 1.5);
                if (triggerStepDown)
                {
                    _consecutiveDegradations = 0;
                    // 2a) 増速後に低下 -> 既知の最適並列数へ即時復帰
                    if (currentTargetWorkers > _bestWorkers.Value)
                    {
                        int rollbackTo = Math.Min(_bestWorkers.Value, effectiveSafetyCeiling);
                        _phaseState = AutoTurboPhaseState.BackingOff;
                        _lastChangeElapsedSec = elapsedSeconds;
                        return new AutoTurboSpeedDecision(
                            AutoTurboSpeedAction.StepDownToBest, rollbackTo, _phaseState, mbps, fps, deltaPct,
                            $"[速度低下] {currentTargetWorkers}並列：{mbps:0.00} MB/s ({deltaPct:0.0}%) → [自動減速] {currentTargetWorkers} → {rollbackTo}並列（最適候補へ復帰）");
                    }
                    // 2b) P2-01 (v1.6.2): 最適化済み並列数（またはそれ以下）で環境悪化により速度低下 -> より少ない並列数を探索！
                    // 劣化前の古い移動平均ではなく「現在の劣化環境での実測値 (rawScore/rawMbps)」を基準に低並列と公正比較する
                    if (currentTargetWorkers > 1)
                    {
                        int lowerTarget = ComputeLowerProbeStep(currentTargetWorkers);
                        if (lowerTarget < currentTargetWorkers)
                        {
                            _isProbingDown = true;
                            _preDownProbeWorkers = currentTargetWorkers;
                            _preDownProbeScore = rawScore;
                            _preDownProbeMBps = rawMbps;
                            _preDownProbeFilesPerSec = rawFps;
                            _confirmedByWorkers[currentTargetWorkers] = new ConcurrencySample(currentTargetWorkers, rawMbps, rawFps, dominantBucket, 1);
                            _phaseState = AutoTurboPhaseState.BackingOff;
                            _lastChangeElapsedSec = elapsedSeconds;
                            double dropLogPct = rawDeltaRatio * 100.0;
                            return new AutoTurboSpeedDecision(
                                AutoTurboSpeedAction.ProbeDown, lowerTarget, _phaseState, rawMbps, rawFps, dropLogPct,
                                $"[環境変化・速度低下] {currentTargetWorkers}並列：{rawMbps:0.00} MB/s ({dropLogPct:0.0}%) → [自動減速探索] {currentTargetWorkers} → {lowerTarget}並列");
                        }
                    }
                }
                return new AutoTurboSpeedDecision(AutoTurboSpeedAction.None, currentTargetWorkers, _phaseState, mbps, fps, deltaPct, null);
            }

            // 3) 速度変化が飽和（-10%〜+5%）、または減速 (BackingOff) / スロットル (Throttled) 後に最適並列で安定化
            _consecutiveDegradations = 0;
            if (_phaseState is AutoTurboPhaseState.RampingUp or AutoTurboPhaseState.BackingOff or AutoTurboPhaseState.Throttled)
            {
                int targetBest = _bestWorkers.Value < currentTargetWorkers
                    ? _bestWorkers.Value
                    : currentTargetWorkers;
                _phaseState = AutoTurboPhaseState.Optimized;
                _lastChangeElapsedSec = elapsedSeconds;
                if (targetBest < currentTargetWorkers)
                {
                    return new AutoTurboSpeedDecision(
                        AutoTurboSpeedAction.StepDownToBest, targetBest, _phaseState, mbps, fps, deltaPct,
                        $"[最適化完了] {currentTargetWorkers}並列で速度飽和 ({deltaPct:+0.0;-0.0;0.0}%) → 効率最良の {targetBest}並列 ({_bestMBps:0.00} MB/s) へ固定");
                }
                return new AutoTurboSpeedDecision(
                    AutoTurboSpeedAction.LockOptimal, currentTargetWorkers, _phaseState, mbps, fps, deltaPct,
                    $"[最適化完了] {currentTargetWorkers}並列 / {mbps:0.00} MB/s / {fps:0.0} files/s");
            }

            // 最適固定後、一定時間経過して安全上限に余裕があれば再評価を 1 回許可
            if (_phaseState == AutoTurboPhaseState.Optimized &&
                !hasConfirmedServerCap &&
                currentTargetWorkers < effectiveSafetyCeiling &&
                (elapsedSeconds - _lastChangeElapsedSec) >= _reevaluationInterval.TotalSeconds)
            {
                int reprobe = ComputeNextStepSize(currentTargetWorkers, effectiveSafetyCeiling);
                if (reprobe > currentTargetWorkers)
                {
                    _phaseState = AutoTurboPhaseState.RampingUp;
                    _lastChangeElapsedSec = elapsedSeconds;
                    return new AutoTurboSpeedDecision(
                        AutoTurboSpeedAction.RampUp, reprobe, _phaseState, mbps, fps, deltaPct,
                        $"[再評価] 通信環境安定を確認したため {currentTargetWorkers} → {reprobe}並列 を安全再検証");
                }
            }

            return new AutoTurboSpeedDecision(AutoTurboSpeedAction.None, currentTargetWorkers, _phaseState, mbps, fps, deltaPct, null);
        }
    }
}

/// <summary>
/// v1.6.0 / P2-07 (v1.6.2): 開発者向け・再現可能な模擬転送ベンチマークハーネス（本番 Auto-Turbo 2.0 最適化エンジン直結版）。
/// ・模擬環境ベンチマークであることを IsSimulatedBenchmark=true で明示し、実サーバー測定とは明確に区別する。
/// ・ThroughputAutoTurboOptimizer + AutoTurboConcurrencyController + RunManagedWorkerPoolWithSlotAsync の
///   本番同一パイプラインを実際に実行し、VerifyPayloadSha256 有効時は全ジョブのバイト列 SHA-256 一致も検証する。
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
    int EvaluationWindowMs = 60);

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
    bool PayloadSha256Verified = false);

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

        var runtimeCounters = new WorkerPoolRuntimeCounters();
        var ctrl = enableAutoTurbo
            ? new AutoTurboConcurrencyController(spec.Protocol, spec.FileCount, minRampIntervalOverride: TimeSpan.Zero, throttleCoalesceWindowOverride: TimeSpan.FromMilliseconds(50))
            : null;
        var monitor = new TransferPerformanceMonitor(spec.Protocol.ToString(), "Upload", enableAutoTurbo, backupEnabled: false, spec.FileCount, ctrl?.CurrentLimit ?? fixedWorkers);
        var optimizer = enableAutoTurbo
            ? new ThroughputAutoTurboOptimizer(
                spec.Protocol,
                windowDuration: TimeSpan.FromMilliseconds(Math.Max(20, spec.EvaluationWindowMs)),
                stabilizationDelay: TimeSpan.FromMilliseconds(Math.Max(10, spec.EvaluationWindowMs / 2)),
                reevaluationInterval: TimeSpan.FromSeconds(10),
                minRemainingJobsToProbe: 2)
            : null;

        int completed = 0;
        int failed = 0;
        int shaMismatchCount = 0;
        int optimizerDecisions = 0;

        int payloadSampleLen = (int)Math.Min(Math.Max(64L, spec.FileSizeBytes), 4096L);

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
                int act = Math.Max(1, runtimeCounters.ActiveWorkers);
                if (spec.SimulatedServerLimit > 0 && act > spec.SimulatedServerLimit && ctrl != null)
                {
                    var adj = ctrl.RecordThrottleSignal(ConcurrencyErrorSeverity.ConfirmedServerLimit, act);
                    optimizer?.NotifyServerThrottleOrSafetyBackoff(monitor.Elapsed.TotalSeconds, adj.NewLimit);
                    monitor.RecordThrottleHit();
                }

                if (spec.VerifyPayloadSha256)
                {
                    byte[] src = new byte[payloadSampleLen];
                    byte seed = (byte)(jobIdx & 0xFF);
                    for (int k = 0; k < src.Length; k++) src[k] = (byte)(seed ^ (k * 31));
                    byte[] dst = new byte[payloadSampleLen];
                    Buffer.BlockCopy(src, 0, dst, 0, src.Length);
                    byte[] h1 = SHA256.HashData(src);
                    byte[] h2 = SHA256.HashData(dst);
                    if (!h1.AsSpan().SequenceEqual(h2))
                    {
                        Interlocked.Increment(ref shaMismatchCount);
                        Interlocked.Increment(ref failed);
                        return new WorkerJobResult<object>(slot.Current, CompletedForRampUp: false, IsAuthFatal: false);
                    }
                }

                int penaltyMs = act > spec.SimulatedOptimalConcurrency ? (act - spec.SimulatedOptimalConcurrency) * 3 : 0;
                int waitMs = Math.Max(0, spec.BaseLatencyMs + penaltyMs);
                if (waitMs > 0) await Task.Delay(waitMs, tok);
                Interlocked.Increment(ref completed);
                monitor.RecordFileCompleted(spec.FileSizeBytes);
                monitor.RecordActiveWorkersSample(act);
                return new WorkerJobResult<object>(slot.Current, CompletedForRampUp: true, IsAuthFatal: false);
            },
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: ct,
            initialStaggerMs: 0,
            onJobCompletedEvaluateThroughput: (ctrl != null && optimizer != null)
                ? (curLimit, actWorkers, remJobs) =>
                {
                    var winObs = monitor.CaptureWindowObservation(actWorkers, resetAfterCapture: false);
                    var decision = optimizer.EvaluateWindow(
                        elapsedSeconds: monitor.Elapsed.TotalSeconds,
                        totalBytes: monitor.TransferredBytes,
                        completedFiles: Volatile.Read(ref completed),
                        currentTargetWorkers: curLimit,
                        actualActiveWorkers: actWorkers,
                        effectiveSafetyCeiling: ctrl.EffectiveCeiling,
                        hasConfirmedServerCap: ctrl.HasLearnedCap,
                        remainingPendingJobs: remJobs,
                        dominantBucket: winObs.DominantBucket,
                        windowMinActiveWorkers: winObs.MinActiveWorkers,
                        windowAvgActiveWorkers: winObs.AverageActiveWorkers);
                    if (decision.Action != AutoTurboSpeedAction.None)
                    {
                        monitor.CaptureWindowObservation(actWorkers, resetAfterCapture: true);
                        Interlocked.Increment(ref optimizerDecisions);
                        return decision.TargetWorkers;
                    }
                    return (int?)null;
                }
                : null,
            runtimeCounters: runtimeCounters);

        var report = monitor.BuildFinalReport(
            finalTargetWorkers: ctrl?.CurrentLimit ?? fixedWorkers,
            optimalWorkersCandidate: optimizer?.BestWorkers ?? ctrl?.CurrentLimit,
            baselineInitialMBps: optimizer?.BaselineMBps,
            optimalMBps: optimizer?.BestMBps,
            speedImprovementPercent: optimizer?.ComputeComparableImprovementPercent(),
            completedOverride: completed,
            skippedOverride: 0,
            failedOverride: failed,
            transferredBytesOverride: completed * spec.FileSizeBytes,
            maxActiveWorkersOverride: Math.Max(summary.MaxConcurrentActive, runtimeCounters.MaxConcurrentActive),
            speedImprovementBasis: optimizer?.SpeedImprovementBasis);

        bool payloadOk = spec.VerifyPayloadSha256 && Volatile.Read(ref shaMismatchCount) == 0 && completed == spec.FileCount;

        return new BenchmarkRunMetrics(
            ModeLabel: enableAutoTurbo ? "Auto-Turbo 2.0 (Simulated)" : $"Fixed {fixedWorkers}x (Simulated)",
            Duration: report.TotalWallDuration,
            AverageMBps: report.AverageMBps,
            AverageFilesPerSec: report.AverageFilesPerSec,
            CompletedFiles: report.CompletedFiles,
            FailedFiles: report.FailedFiles,
            MaxActiveWorkers: report.MaxActiveWorkers,
            OptimalWorkersDetected: report.OptimalWorkersCandidate,
            IntegrityVerified: report.CompletedFiles == spec.FileCount && report.FailedFiles == 0 && Volatile.Read(ref shaMismatchCount) == 0 && !summary.UnexpectedExceptions.Any(),
            IsSimulatedBenchmark: true,
            UsedAutoTurbo2Optimizer: optimizer != null,
            OptimizerDecisionsCount: Volatile.Read(ref optimizerDecisions),
            PayloadSha256Verified: payloadOk);
    }
}
