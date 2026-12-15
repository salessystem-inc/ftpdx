using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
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
    LockOptimal = 3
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
    long RetriedBytes = 0)
{
    /// <summary>
    /// v1.6.1: 転送後に実行される工程（BackupReconciliation 等）の実時間をレポートへ統合し、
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
        sb.AppendLine($"{L("perf.completed_files", "転送成功")}：{CompletedFiles:N0} / {L("perf.skipped_files", "スキップ")}：{SkippedFiles:N0} / {L("perf.failed_files", "転送失敗")}：{FailedFiles:N0}");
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
            sb.AppendLine($"{L("perf.improvement", "初期計測比改善率")}：{sign}{SpeedImprovementPercent.Value:0.1}%");
        }
        string retryBytesNote = RetriedBytes > 0 ? $" / RetryBytes={ThemePalette.FormatBytes(RetriedBytes)}" : "";
        sb.AppendLine($"{L("perf.stability", "再試行・安定性")}：Retry={RetryCount:N0} ({RetryRatePercent:0.1}%){retryBytesNote} / Reconnect={ReconnectCount:N0} / Throttle={ThrottleHitCount:N0} / FailRate={FailureRatePercent:0.1}%");
        if (!string.IsNullOrWhiteSpace(CompressionSummary))
        {
            sb.AppendLine($"{L("perf.compression", "転送時圧縮")}：{CompressionSummary}");
        }

        if (PhaseWallDurations.Count > 0)
        {
            TimeSpan bkDur = PhaseWallDurations.TryGetValue(TransferPhaseKind.PreUploadBackup, out var b) ? b : TimeSpan.Zero;
            TimeSpan txDur = PhaseWallDurations.TryGetValue(TransferPhaseKind.FileTransfer, out var tx) ? tx : TimeSpan.Zero;
            TimeSpan reconDur = PhaseWallDurations.TryGetValue(TransferPhaseKind.BackupReconciliation, out var rc) ? rc : TimeSpan.Zero;
            TimeSpan preScanDur = PhaseWallDurations.TryGetValue(TransferPhaseKind.ParentPreScan, out var ps) ? ps : TimeSpan.Zero;
            TimeSpan mkdirDur = PhaseWallDurations.TryGetValue(TransferPhaseKind.UpfrontMkdir, out var mk) ? mk : TimeSpan.Zero;
            TimeSpan scanDur = (PhaseWallDurations.TryGetValue(TransferPhaseKind.LocalScan, out var ls) ? ls : TimeSpan.Zero)
                             + (PhaseWallDurations.TryGetValue(TransferPhaseKind.RemoteScan, out var rs) ? rs : TimeSpan.Zero);
            TimeSpan measuredSum = bkDur + txDur + reconDur + preScanDur + mkdirDur + scanDur;
            TimeSpan otherDur = TotalWallDuration > measuredSum ? TotalWallDuration - measuredSum : TimeSpan.Zero;
            sb.AppendLine($"{L("perf.phases", "工程別内訳")}：Scan={scanDur.TotalSeconds:0.0}s / PreScan={preScanDur.TotalSeconds:0.0}s / Backup={bkDur.TotalSeconds:0.0}s / Mkdir={mkdirDur.TotalSeconds:0.0}s / Transfer={txDur.TotalSeconds:0.0}s / Verify={reconDur.TotalSeconds:0.0}s / Other={otherDur.TotalSeconds:0.0}s");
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
            transferredBytes = TransferredBytes,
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
            retryCount = RetryCount,
            reconnectCount = ReconnectCount,
            throttleHitCount = ThrottleHitCount,
            totalGlobalThrottleWaitSeconds = Math.Round(TotalGlobalThrottleWait.TotalSeconds, 3),
            failureRatePercent = Math.Round(FailureRatePercent, 2),
            retryRatePercent = Math.Round(RetryRatePercent, 2),
            dominantSizeBucket = DominantSizeBucket.ToString(),
            fileCountsBySizeBucket = FileCountsBySizeBucket.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
            phaseWallSeconds = PhaseWallDurations.ToDictionary(kv => kv.Key.ToString(), kv => Math.Round(kv.Value.TotalSeconds, 3)),
            peakWorkingSetBytes = PeakWorkingSetBytes,
            compressionSummary = CompressionSummary,
            retriedBytes = RetriedBytes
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
        sb.AppendLine("StartedAtUtc,FinishedAtUtc,TotalWallSeconds,Protocol,Direction,AutoTurbo,Backup,TotalJobs,Completed,Skipped,Failed,TransferredBytes,AvgMBps,PeakMBps,AvgFilesPerSec,PeakFilesPerSec,InitialWorkers,MaxActiveWorkers,FinalTargetWorkers,OptimalWorkers,ImprovementPercent,Retries,Reconnects,ThrottleHits,DominantSizeBucket");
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
            TransferredBytes.ToString(CultureInfo.InvariantCulture),
            AverageMBps.ToString("0.000", CultureInfo.InvariantCulture),
            PeakObservedMBps.ToString("0.000", CultureInfo.InvariantCulture),
            AverageFilesPerSec.ToString("0.000", CultureInfo.InvariantCulture),
            PeakObservedFilesPerSec.ToString("0.000", CultureInfo.InvariantCulture),
            InitialWorkers.ToString(CultureInfo.InvariantCulture),
            MaxActiveWorkers.ToString(CultureInfo.InvariantCulture),
            FinalTargetWorkers.ToString(CultureInfo.InvariantCulture),
            OptimalWorkersCandidate?.ToString(CultureInfo.InvariantCulture) ?? "",
            SpeedImprovementPercent?.ToString("0.00", CultureInfo.InvariantCulture) ?? "",
            RetryCount.ToString(CultureInfo.InvariantCulture),
            ReconnectCount.ToString(CultureInfo.InvariantCulture),
            ThrottleHitCount.ToString(CultureInfo.InvariantCulture),
            Esc(DominantSizeBucket.ToString())));
        return sb.ToString();
    }
}

/// <summary>
/// v1.6.0: 軽量・単調クロックベースの転送性能計測エンジン。
/// ・全 11 工程の実時間計測、固定長リングバッファによる瞬間／移動平均／最大速度（MB/s &amp; files/s）、
///   サイズ区分分布、安定性メトリクスを低オーバーヘッドで集約する。
/// ・時刻プロバイダ注入に対応しており、回帰テストで時間依存のブレなしに決定論検証できる。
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
    private readonly Dictionary<FileSizeBucket, int> _bucketCounts = new()
    {
        [FileSizeBucket.Small] = 0,
        [FileSizeBucket.Medium] = 0,
        [FileSizeBucket.Large] = 0,
        [FileSizeBucket.Huge] = 0
    };

    private long _transferredBytes;
    private long _retriedBytes;
    private int _completedFiles;
    private int _skippedFiles;
    private int _failedFiles;
    private int _retryCount;
    private int _reconnectCount;
    private int _throttleHitCount;
    private long _globalThrottleWaitTicks;
    private int _maxActiveWorkers;
    private double _peakMBps;
    private double _peakFilesPerSec;
    private long _peakWorkingSetBytes;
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
    public int CompletedFiles => Volatile.Read(ref _completedFiles);
    public int SkippedFiles => Volatile.Read(ref _skippedFiles);
    public int FailedFiles => Volatile.Read(ref _failedFiles);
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
        return new PhaseScope(this, phase, start);
    }

    private sealed class PhaseScope : IDisposable
    {
        private readonly TransferPerformanceMonitor _owner;
        private readonly TransferPhaseKind _phase;
        private readonly TimeSpan _start;
        private int _disposed;
        public PhaseScope(TransferPerformanceMonitor owner, TransferPhaseKind phase, TimeSpan start)
        {
            _owner = owner; _phase = phase; _start = start;
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            TimeSpan delta = _owner._elapsedProvider() - _start;
            if (delta > TimeSpan.Zero) _owner.AddPhaseDuration(_phase, delta);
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

    public void AddPriorPhaseDurations(IReadOnlyDictionary<TransferPhaseKind, TimeSpan>? priorPhases)
    {
        if (priorPhases == null || priorPhases.Count == 0) return;
        foreach (var kv in priorPhases)
        {
            if (kv.Value > TimeSpan.Zero) AddPhaseDuration(kv.Key, kv.Value);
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
        }
    }

    public void RecordFileSkipped() => Interlocked.Increment(ref _skippedFiles);
    public void RecordFileFailed() => Interlocked.Increment(ref _failedFiles);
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

    public FileSizeBucket GetDominantSizeBucket()
    {
        lock (_sync)
        {
            FileSizeBucket dom = FileSizeBucket.Small;
            int maxCnt = -1;
            foreach (var kv in _bucketCounts)
            {
                if (kv.Value > maxCnt) { maxCnt = kv.Value; dom = kv.Key; }
            }
            return dom;
        }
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
        int? maxActiveWorkersOverride = null)
    {
        SampleProcessMemorySafe();
        TimeSpan monitorElapsed = _elapsedProvider();
        if (monitorElapsed < TimeSpan.Zero) monitorElapsed = TimeSpan.Zero;
        TimeSpan priorSequential = TimeSpan.Zero;
        lock (_sync)
        {
            if (_phaseDurations.TryGetValue(TransferPhaseKind.LocalScan, out var ls)) priorSequential += ls;
            if (_phaseDurations.TryGetValue(TransferPhaseKind.RemoteScan, out var rs)) priorSequential += rs;
            if (_phaseDurations.TryGetValue(TransferPhaseKind.PreUploadBackup, out var bk)) priorSequential += bk;
        }
        TimeSpan wall = monitorElapsed + priorSequential;
        double secs = Math.Max(0.001, wall.TotalSeconds);

        int comp = completedOverride ?? Volatile.Read(ref _completedFiles);
        int skip = skippedOverride ?? Volatile.Read(ref _skippedFiles);
        int fail = failedOverride ?? Volatile.Read(ref _failedFiles);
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
                TotalJobs: Math.Max(_totalJobs, comp + skip + fail),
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
                DominantSizeBucket: GetDominantSizeBucket(),
                FileCountsBySizeBucket: new Dictionary<FileSizeBucket, int>(_bucketCounts),
                PhaseWallDurations: new Dictionary<TransferPhaseKind, TimeSpan>(_phaseDurations),
                PeakWorkingSetBytes: Interlocked.Read(ref _peakWorkingSetBytes),
                CompressionSummary: _compressionSummary,
                RetriedBytes: Interlocked.Read(ref _retriedBytes));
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
/// v1.6.0 Auto-Turbo 2.0: 実効転送速度（MB/s &amp; files/s）ベースの自動並列最適化エンジン。
/// ・安全制御（キャンセル・認証・セキュリティ・サーバー接続制限・上限）の下位レイヤーとして動作し、
///   絶対に安全上限 (EffectiveCeiling) を超えない。
/// ・実稼働ワーカー数が目標並列数に到達している区間のみを確定サンプルとして採用。
/// ・サイズ区分が変化した区間は単純比較せず、移動平均・ヒステリシス（+5% 加速 / -10% 減速）・
///   安定化待機・転送終了間際の探索抑制によって振動（バタつき）を防止する。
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
    private readonly int? _learnedOptimalHint;
    private int _consecutiveDegradations;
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

    public void NotifyServerThrottleOrSafetyBackoff(double currentElapsedSec, int safeLimit)
    {
        lock (_sync)
        {
            _phaseState = AutoTurboPhaseState.Throttled;
            _lastChangeElapsedSec = currentElapsedSec;
            _lastSampleElapsedSec = currentElapsedSec;
            _consecutiveDegradations = 0;
            if (_bestWorkers.HasValue && _bestWorkers.Value > safeLimit)
            {
                _bestWorkers = safeLimit;
            }
        }
    }

    private int ComputeNextStepSize(int currentWorkers, int ceiling)
    {
        // 過去の信頼できる性能学習ヒントがある場合も、安全上限 (ceiling) 以内で段階的に近づける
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

    private static double ComputeCompositeScore(double mbps, double fps, FileSizeBucket bucket)
    {
        // 小容量ファイル中心時は files/s を重視し、大容量ファイル中心時は MB/s を重視する
        return bucket switch
        {
            FileSizeBucket.Small => fps + (mbps * 2.0),
            FileSizeBucket.Medium => (mbps * 10.0) + fps,
            _ => mbps * 20.0 + (fps * 0.5)
        };
    }

    /// <summary>
    /// 定期的に呼び出して実効速度ウィンドウを評価し、必要時のみ加速・減速・最適固定の判断を返す。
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
        FileSizeBucket dominantBucket)
    {
        lock (_sync)
        {
            // 初回タイムスタンプ初期化
            if (_lastSampleElapsedSec <= 0 && _lastSampleBytes == 0 && _lastSampleFiles == 0)
            {
                _lastSampleElapsedSec = elapsedSeconds;
                _lastSampleBytes = totalBytes;
                _lastSampleFiles = completedFiles;
                return new AutoTurboSpeedDecision(AutoTurboSpeedAction.None, currentTargetWorkers, _phaseState, 0, 0, null, null);
            }

            // v1.6.1: 並列数変更直後の安定化待機中はサンプル基点を最新値へリセットし、旧並列数の過渡期データが次ウィンドウへ混入するのを防ぐ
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

            // データ進行がない区間は評価スキップ
            if (deltaBytes == 0 && deltaFiles == 0)
            {
                return new AutoTurboSpeedDecision(AutoTurboSpeedAction.None, currentTargetWorkers, _phaseState, 0, 0, null, null);
            }

            // 実稼働ワーカー数が目標並列数に達していない段階の速度を確定値として学習しない
            if (actualActiveWorkers < Math.Min(currentTargetWorkers, Math.Max(1, remainingPendingJobs + actualActiveWorkers)))
            {
                return new AutoTurboSpeedDecision(AutoTurboSpeedAction.None, currentTargetWorkers, AutoTurboPhaseState.Measuring, 0, 0, null, null);
            }

            double mbps = deltaBytes / (1024.0 * 1024.0) / dt;
            double fps = deltaFiles / dt;
            double score = ComputeCompositeScore(mbps, fps, dominantBucket);

            // 同一並列数の移動平均を更新
            if (_confirmedByWorkers.TryGetValue(currentTargetWorkers, out var prevSample) && prevSample.SizeBucket == dominantBucket)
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
            if (!_hasBaseline)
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

            // サイズ区分が前回最適値と大きく変わった場合は比較せず新区分ベースラインを再確立する（誤学習防止）
            if (_bestBucket != dominantBucket)
            {
                _bestWorkers = currentTargetWorkers;
                _bestScore = score;
                _bestMBps = mbps;
                _bestFilesPerSec = fps;
                _bestBucket = dominantBucket;
                _consecutiveDegradations = 0;
                return new AutoTurboSpeedDecision(
                    AutoTurboSpeedAction.None, currentTargetWorkers, AutoTurboPhaseState.Measuring, mbps, fps, null,
                    $"[性能再基準化] ファイルサイズ構成変化 ({dominantBucket}) を検知したため {currentTargetWorkers}並列 ({mbps:0.00} MB/s / {fps:0.0} files/s) を新基準として継続計測",
                    IsDetailedLogOnly: true);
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
                            $"[速度向上] {currentTargetWorkers}並列：{mbps:0.00} MB/s / {fps:0.0} files/s (+{deltaPct:0.1}%) → [⚡ 自動加速] {currentTargetWorkers} → {nextUp}並列");
                    }
                }

                _phaseState = AutoTurboPhaseState.Optimized;
                return new AutoTurboSpeedDecision(
                    AutoTurboSpeedAction.LockOptimal, currentTargetWorkers, _phaseState, mbps, fps, deltaPct,
                    $"[最適化完了] {currentTargetWorkers}並列 / {mbps:0.00} MB/s / {fps:0.0} files/s (+{deltaPct:0.1}%)");
            }

            // 2) 並列増設による明確な速度低下（-10% 以上） -> ヒステリシス判定後に最適並列へ安全減速
            if (deltaRatio <= -_stepDownDropThreshold && _bestWorkers.HasValue && currentTargetWorkers > _bestWorkers.Value)
            {
                _consecutiveDegradations++;
                // 2 連続低下または -15% 以上の顕著な低下で即座に最適並列数へロールバック（一瞬の揺らぎによる誤減速を防止）
                if (_consecutiveDegradations >= 2 || deltaRatio <= -(_stepDownDropThreshold * 1.5))
                {
                    int rollbackTo = Math.Min(_bestWorkers.Value, effectiveSafetyCeiling);
                    _phaseState = AutoTurboPhaseState.BackingOff;
                    _lastChangeElapsedSec = elapsedSeconds;
                    _consecutiveDegradations = 0;
                    return new AutoTurboSpeedDecision(
                        AutoTurboSpeedAction.StepDownToBest, rollbackTo, _phaseState, mbps, fps, deltaPct,
                        $"[速度低下] {currentTargetWorkers}並列：{mbps:0.00} MB/s ({deltaPct:0.1}%) → [自動減速] {currentTargetWorkers} → {rollbackTo}並列（最適候補へ復帰）");
                }
                return new AutoTurboSpeedDecision(AutoTurboSpeedAction.None, currentTargetWorkers, _phaseState, mbps, fps, deltaPct, null);
            }

            // 3) 速度変化が飽和（-10%〜+5%）、または減速 (BackingOff) / スロットル (Throttled) 後に最適並列で安定化
            _consecutiveDegradations = 0;
            if (_phaseState is AutoTurboPhaseState.RampingUp or AutoTurboPhaseState.BackingOff or AutoTurboPhaseState.Throttled)
            {
                int targetBest = _bestWorkers.HasValue && _bestWorkers.Value < currentTargetWorkers
                    ? _bestWorkers.Value
                    : currentTargetWorkers;
                _phaseState = AutoTurboPhaseState.Optimized;
                _lastChangeElapsedSec = elapsedSeconds;
                if (targetBest < currentTargetWorkers)
                {
                    return new AutoTurboSpeedDecision(
                        AutoTurboSpeedAction.StepDownToBest, targetBest, _phaseState, mbps, fps, deltaPct,
                        $"[最適化完了] {currentTargetWorkers}並列で速度飽和 ({deltaPct:+0.1;-0.1;0.0}%) → 効率最良の {targetBest}並列 ({_bestMBps:0.00} MB/s) へ固定");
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
/// v1.6.0: 開発者向け・再現可能な転送ベンチマークハーネス（管理下テスト環境用）。
/// 固定並列モード (1/5/8/12/16/32 等) と Auto-Turbo 2.0 を同一条件で複数回計測し、
/// 中央値・実効速度・files/s・失敗件数・整合性フラグを客観集計する。
/// </summary>
public sealed record BenchmarkScenarioSpec(
    string Name,
    EncryptionOption Protocol,
    int FileCount,
    long FileSizeBytes,
    int SimulatedOptimalConcurrency,
    int SimulatedServerLimit,
    int BaseLatencyMs);

public sealed record BenchmarkRunMetrics(
    string ModeLabel,
    TimeSpan Duration,
    double AverageMBps,
    double AverageFilesPerSec,
    int CompletedFiles,
    int FailedFiles,
    int MaxActiveWorkers,
    int? OptimalWorkersDetected,
    bool IntegrityVerified);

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

        var ctrl = enableAutoTurbo
            ? new AutoTurboConcurrencyController(spec.Protocol, spec.FileCount, minRampIntervalOverride: TimeSpan.Zero, throttleCoalesceWindowOverride: TimeSpan.FromMilliseconds(150))
            : null;
        var monitor = new TransferPerformanceMonitor(spec.Protocol.ToString(), "Upload", enableAutoTurbo, backupEnabled: false, spec.FileCount, ctrl?.CurrentLimit ?? fixedWorkers);
        int completed = 0;
        int failed = 0;

        var summary = await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: spec.FileCount,
            fixedMaxWorkers: fixedWorkers,
            controller: ctrl,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (_, _, _) => Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object())),
            disposeClientAsync: (_, _) => ValueTask.CompletedTask,
            processJobAsync: async (_, slot, _, tok) =>
            {
                int act = Math.Max(1, ctrl?.ActiveWorkerCount ?? fixedWorkers);
                if (spec.SimulatedServerLimit > 0 && act > spec.SimulatedServerLimit && ctrl != null)
                {
                    ctrl.RecordThrottleSignal(ConcurrencyErrorSeverity.ConfirmedServerLimit, act);
                    monitor.RecordThrottleHit();
                }
                int penaltyMs = act > spec.SimulatedOptimalConcurrency ? (act - spec.SimulatedOptimalConcurrency) * 2 : 0;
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
            initialStaggerMs: 0);

        var report = monitor.BuildFinalReport(
            finalTargetWorkers: ctrl?.CurrentLimit ?? fixedWorkers,
            optimalWorkersCandidate: ctrl?.CurrentLimit,
            completedOverride: completed,
            skippedOverride: 0,
            failedOverride: failed,
            transferredBytesOverride: completed * spec.FileSizeBytes,
            maxActiveWorkersOverride: summary.MaxConcurrentActive);

        return new BenchmarkRunMetrics(
            ModeLabel: enableAutoTurbo ? "Auto-Turbo 2.0" : $"Fixed {fixedWorkers}x",
            Duration: report.TotalWallDuration,
            AverageMBps: report.AverageMBps,
            AverageFilesPerSec: report.AverageFilesPerSec,
            CompletedFiles: report.CompletedFiles,
            FailedFiles: report.FailedFiles,
            MaxActiveWorkers: report.MaxActiveWorkers,
            OptimalWorkersDetected: report.OptimalWorkersCandidate,
            IntegrityVerified: report.CompletedFiles == spec.FileCount && report.FailedFiles == 0 && !summary.UnexpectedExceptions.Any());
    }
}
