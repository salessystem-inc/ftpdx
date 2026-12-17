using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace FTPDX;

/// <summary>
/// v2.2.0 (Auto-Pipeline): 探索・検証・フォルダ準備・転送の自動並行化パラメーター。
/// すべて安全な上下限でクランプされ、サーバー接続数制限や既存安全機構を上書きしない。
/// </summary>
public sealed record AutoPipelineOptions(
    bool Enabled = true,
    int DiscoveryBatchSize = 128,
    int ReadyQueueCapacity = 256,
    int MaxDiscoveryParallelism = 2,
    int MaxPreparationParallelism = 2,
    long MemoryPressureSoftLimitBytes = 512L * 1024 * 1024)
{
    public static AutoPipelineOptions Default => new();

    public AutoPipelineOptions Normalize() => new(
        Enabled: Enabled,
        DiscoveryBatchSize: Math.Clamp(DiscoveryBatchSize, 16, 512),
        ReadyQueueCapacity: Math.Clamp(ReadyQueueCapacity, 32, 1024),
        MaxDiscoveryParallelism: Math.Clamp(MaxDiscoveryParallelism, 1, 4),
        MaxPreparationParallelism: Math.Clamp(MaxPreparationParallelism, 1, 4),
        MemoryPressureSoftLimitBytes: Math.Max(64L * 1024 * 1024, MemoryPressureSoftLimitBytes));
}

/// <summary>
/// v2.2.0 (Auto-Pipeline): 適用可否およびフォールバック理由の決定論的判定結果。
/// </summary>
public sealed record AutoPipelineEligibilityDecision(
    bool UseAutoPipeline,
    bool RequiresSafetyBarrier,
    bool UseSingleFlightDirectoryPrep,
    int EffectiveReadyQueueCapacity,
    int EffectiveBatchSize,
    string? FallbackReason);

/// <summary>
/// v2.2.0 (Auto-Pipeline): 安全条件と既存機能保護を最優先した適用・自動フォールバック判定ポリシー。
/// </summary>
public static class AutoPipelinePolicy
{
    public static AutoPipelineEligibilityDecision EvaluateEligibility(
        AutoPipelineOptions? options,
        EncryptionOption protocol,
        int totalKnownJobs,
        bool isUploadDirection,
        bool requiresFullBatchApprovalOrBackup,
        bool hasUnresolvedPathConflicts,
        int? learnedServerCap,
        long currentWorkingSetBytes = 0,
        bool serverOverloaded = false)
    {
        var opt = (options ?? AutoPipelineOptions.Default).Normalize();
        if (!opt.Enabled)
        {
            return new AutoPipelineEligibilityDecision(false, false, false, opt.ReadyQueueCapacity, opt.DiscoveryBatchSize, "UserDisabled");
        }
        if (totalKnownJobs == 1)
        {
            return new AutoPipelineEligibilityDecision(false, false, false, opt.ReadyQueueCapacity, opt.DiscoveryBatchSize, "SingleJobBatch");
        }
        if (hasUnresolvedPathConflicts)
        {
            return new AutoPipelineEligibilityDecision(false, true, false, opt.ReadyQueueCapacity, opt.DiscoveryBatchSize, "UnresolvedPathConflict");
        }
        if (serverOverloaded || learnedServerCap is <= 1)
        {
            return new AutoPipelineEligibilityDecision(false, false, false, opt.ReadyQueueCapacity, opt.DiscoveryBatchSize, "ServerOverloadCap");
        }
        if (currentWorkingSetBytes > 0 && currentWorkingSetBytes >= opt.MemoryPressureSoftLimitBytes)
        {
            return new AutoPipelineEligibilityDecision(false, false, false, opt.ReadyQueueCapacity, opt.DiscoveryBatchSize, "MemoryPressure");
        }

        // プロトコル別特性の反映:
        // ・Amazon S3 はオブジェクトキーによる仮想ディレクトリ構造のためリモート MKD 準備を不要化
        // ・FTP/FTPS/SFTP/WebDAV は Single-Flight 階層別フォルダ準備に対応
        bool supportsDirPrep = isUploadDirection && !protocol.IsS3();

        int queueCap = opt.ReadyQueueCapacity;
        if (learnedServerCap is >= 2 and <= 4)
        {
            queueCap = Math.Min(queueCap, 128);
        }

        return new AutoPipelineEligibilityDecision(
            UseAutoPipeline: true,
            RequiresSafetyBarrier: requiresFullBatchApprovalOrBackup,
            UseSingleFlightDirectoryPrep: supportsDirPrep,
            EffectiveReadyQueueCapacity: queueCap,
            EffectiveBatchSize: opt.DiscoveryBatchSize,
            FallbackReason: null);
    }
}

/// <summary>
/// v2.2.0 (Auto-Pipeline): 全体検証・衝突確認・ユーザー上書き承認が完了するまで、
/// MKD / STOR / RETR / RNTO / DELE 等の変更ステージの開始を厳格に抑止する Safety Barrier。
/// 探索・読み取り専用検証はバリア解放前でも並行実行可能。
/// </summary>
public sealed class AutoPipelineSafetyBarrier
{
    private readonly TaskCompletionSource<bool> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _state; // 0=Pending, 1=Released, 2=Faulted, 3=Canceled

    public bool IsReleased => Volatile.Read(ref _state) == 1;

    public void Release()
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) == 0)
        {
            _gate.TrySetResult(true);
        }
    }

    public void Fault(Exception ex)
    {
        if (Interlocked.CompareExchange(ref _state, 2, 0) == 0)
        {
            _gate.TrySetException(ex ?? new InvalidOperationException("Safety Barrier faulted."));
        }
    }

    public void Cancel()
    {
        if (Interlocked.CompareExchange(ref _state, 3, 0) == 0)
        {
            _gate.TrySetCanceled();
        }
    }

    public async Task<TimeSpan> WaitForMutationAllowedAsync(CancellationToken ct)
    {
        if (IsReleased) return TimeSpan.Zero;
        var sw = Stopwatch.StartNew();
        try
        {
            await _gate.Task.WaitAsync(ct);
            return sw.Elapsed;
        }
        finally
        {
            sw.Stop();
        }
    }
}

public enum DirectoryPreparationStatus
{
    AlreadyEnsured,
    Created,
    Failed
}

public sealed record DirectoryPreparationResult(
    string DirectoryPath,
    DirectoryPreparationStatus Status,
    string? ErrorMessage = null);

/// <summary>
/// v2.2.0 (Auto-Pipeline): 同一フォルダへの重複 MKD を Single-Flight で集約し、
/// 親フォルダ作成完了後にのみ子フォルダを作成する安全な並行ディレクトリ準備器。
/// </summary>
public sealed class SingleFlightDirectoryPreparer : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<Task<DirectoryPreparationResult>>> _inflightOrDone = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _failedDirErrors = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly Func<string, CancellationToken, Task<bool>> _createDirectoryAsync;
    private readonly Func<string, bool>? _isAlreadyEnsured;
    private readonly Action<string, bool>? _onDirectoryEnsured;
    private int _createdCount;
    private int _deduplicatedHits;
    private int _failedCount;
    private long _totalWaitTicks;
    private int _disposed;

    public SingleFlightDirectoryPreparer(
        Func<string, CancellationToken, Task<bool>> createDirectoryAsync,
        int maxParallelism = 2,
        Func<string, bool>? isAlreadyEnsured = null,
        Action<string, bool>? onDirectoryEnsured = null)
    {
        _createDirectoryAsync = createDirectoryAsync ?? throw new ArgumentNullException(nameof(createDirectoryAsync));
        _concurrencyGate = new SemaphoreSlim(Math.Clamp(maxParallelism, 1, 4), Math.Clamp(maxParallelism, 1, 4));
        _isAlreadyEnsured = isAlreadyEnsured;
        _onDirectoryEnsured = onDirectoryEnsured;
    }

    public int CreatedCount => Volatile.Read(ref _createdCount);
    public int DeduplicatedHits => Volatile.Read(ref _deduplicatedHits);
    public int FailedCount => Volatile.Read(ref _failedCount);
    public TimeSpan TotalWaitDuration => TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _totalWaitTicks)));

    public bool TryGetFailedAncestor(string remoteDir, out string? failedDir, out string? errorMessage)
    {
        string norm = FtpTransferEngine.NormalizeRemotePath(remoteDir);
        string cur = norm;
        while (!string.IsNullOrEmpty(cur) && cur != "/")
        {
            if (_failedDirErrors.TryGetValue(cur, out string? err))
            {
                failedDir = cur;
                errorMessage = err;
                return true;
            }
            int slash = cur.LastIndexOf('/');
            cur = slash > 0 ? cur[..slash] : "/";
        }
        failedDir = null;
        errorMessage = null;
        return false;
    }

    public async Task<DirectoryPreparationResult> EnsureDirectoryReadyAsync(string remoteDir, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string norm = FtpTransferEngine.NormalizeRemotePath(remoteDir);
        if (norm == "/")
        {
            return new DirectoryPreparationResult("/", DirectoryPreparationStatus.AlreadyEnsured);
        }
        if (_isAlreadyEnsured?.Invoke(norm) == true)
        {
            return new DirectoryPreparationResult(norm, DirectoryPreparationStatus.AlreadyEnsured);
        }
        if (TryGetFailedAncestor(norm, out string? failedAnc, out string? ancErr))
        {
            return new DirectoryPreparationResult(norm, DirectoryPreparationStatus.Failed, $"親フォルダ ({failedAnc}) の作成に失敗したため転送を中止しました: {ancErr}");
        }

        int slash = norm.LastIndexOf('/');
        if (slash > 0)
        {
            string parent = norm[..slash];
            var parentRes = await EnsureDirectoryReadyAsync(parent, ct);
            if (parentRes.Status == DirectoryPreparationStatus.Failed)
            {
                string msg = $"親フォルダ ({parent}) の作成に失敗したため子フォルダ ({norm}) を作成できません: {parentRes.ErrorMessage}";
                _failedDirErrors.TryAdd(norm, msg);
                return new DirectoryPreparationResult(norm, DirectoryPreparationStatus.Failed, msg);
            }
        }

        var sw = Stopwatch.StartNew();
        bool addedNew = false;
        var lazy = _inflightOrDone.GetOrAdd(norm, key =>
        {
            addedNew = true;
            return new Lazy<Task<DirectoryPreparationResult>>(
                () => CreateSingleDirectoryCoreAsync(key, ct),
                LazyThreadSafetyMode.ExecutionAndPublication);
        });
        if (!addedNew)
        {
            Interlocked.Increment(ref _deduplicatedHits);
        }

        try
        {
            return await lazy.Value.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            if (lazy.IsValueCreated && lazy.Value.IsCanceled)
            {
                _inflightOrDone.TryRemove(new KeyValuePair<string, Lazy<Task<DirectoryPreparationResult>>>(norm, lazy));
            }
            throw;
        }
        finally
        {
            sw.Stop();
            Interlocked.Add(ref _totalWaitTicks, sw.Elapsed.Ticks);
        }
    }

    private async Task<DirectoryPreparationResult> CreateSingleDirectoryCoreAsync(string normDir, CancellationToken ct)
    {
        await _concurrencyGate.WaitAsync(ct);
        try
        {
            if (_isAlreadyEnsured?.Invoke(normDir) == true)
            {
                return new DirectoryPreparationResult(normDir, DirectoryPreparationStatus.AlreadyEnsured);
            }
            bool newlyCreated = await _createDirectoryAsync(normDir, ct);
            _onDirectoryEnsured?.Invoke(normDir, newlyCreated);
            if (newlyCreated) Interlocked.Increment(ref _createdCount);
            return new DirectoryPreparationResult(
                normDir,
                newlyCreated ? DirectoryPreparationStatus.Created : DirectoryPreparationStatus.AlreadyEnsured);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _failedDirErrors.TryAdd(normDir, ex.Message);
            Interlocked.Increment(ref _failedCount);
            return new DirectoryPreparationResult(normDir, DirectoryPreparationStatus.Failed, ex.Message);
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                try { _concurrencyGate.Release(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _concurrencyGate.Dispose(); } catch { }
        }
    }
}

/// <summary>
/// v2.2.0 (Auto-Pipeline): Bounded Channel ＋ Backpressure ＋ セッション分離 ＋ 重複抑止を備えた
/// 生産者・消費者パイプラインキュー。
/// </summary>
public sealed class BoundedPipelineJobQueue<TJob>
{
    private readonly Channel<TJob> _channel;
    private readonly Func<TJob, string> _jobKeySelector;
    private readonly string _expectedSessionId;
    private readonly int _capacity;
    private readonly ConcurrentDictionary<string, byte> _enqueuedKeys = new(StringComparer.Ordinal);
    private int _currentDepth;
    private int _peakDepth;
    private long _depthSampleSum;
    private long _depthSampleCount;
    private int _enqueuedCount;
    private int _dequeuedCount;
    private int _duplicateRejectedCount;
    private int _staleSessionRejectedCount;
    private long _backpressureTicks;
    private long _queueFullTicks;
    private long _queueEmptyTicks;
    private long _firstJobReadyTicks = -1;
    private readonly Stopwatch _originSw;

    public BoundedPipelineJobQueue(
        int capacity,
        string expectedSessionId,
        Func<TJob, string> jobKeySelector,
        Stopwatch? originStopwatch = null)
    {
        _capacity = Math.Clamp(capacity, 1, 4096);
        _expectedSessionId = expectedSessionId ?? "";
        _jobKeySelector = jobKeySelector ?? throw new ArgumentNullException(nameof(jobKeySelector));
        _originSw = originStopwatch ?? Stopwatch.StartNew();
        _channel = Channel.CreateBounded<TJob>(new BoundedChannelOptions(_capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = false,
            SingleReader = false
        });
    }

    public ChannelReader<TJob> Reader => _channel.Reader;
    public int Capacity => _capacity;
    public int CurrentDepth => Math.Max(0, Volatile.Read(ref _currentDepth));
    public int PeakDepth => Volatile.Read(ref _peakDepth);
    public int EnqueuedCount => Volatile.Read(ref _enqueuedCount);
    public int DequeuedCount => Volatile.Read(ref _dequeuedCount);
    public int DuplicateRejectedCount => Volatile.Read(ref _duplicateRejectedCount);
    public int StaleSessionRejectedCount => Volatile.Read(ref _staleSessionRejectedCount);
    public double? AverageDepth
    {
        get
        {
            long cnt = Interlocked.Read(ref _depthSampleCount);
            return cnt > 0 ? Interlocked.Read(ref _depthSampleSum) / (double)cnt : null;
        }
    }
    public TimeSpan ProducerBackpressureDuration => TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _backpressureTicks)));
    public TimeSpan QueueFullDuration => TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _queueFullTicks)));
    public TimeSpan QueueEmptyDuration => TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _queueEmptyTicks)));
    public TimeSpan? FirstJobReadyDuration => Interlocked.Read(ref _firstJobReadyTicks) is >= 0 and var t ? TimeSpan.FromTicks(t) : null;

    private void RecordDepthSample(int depth)
    {
        int clamped = Math.Clamp(depth, 0, _capacity);
        Interlocked.Add(ref _depthSampleSum, clamped);
        Interlocked.Increment(ref _depthSampleCount);
        int prev;
        do
        {
            prev = Volatile.Read(ref _peakDepth);
            if (clamped <= prev) break;
        } while (Interlocked.CompareExchange(ref _peakDepth, clamped, prev) != prev);
    }

    public async ValueTask<bool> TryEnqueueAsync(TJob job, string producerSessionId, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_expectedSessionId) &&
            !string.Equals(_expectedSessionId, producerSessionId, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _staleSessionRejectedCount);
            return false;
        }
        string key = _jobKeySelector(job);
        if (!_enqueuedKeys.TryAdd(key, 1))
        {
            Interlocked.Increment(ref _duplicateRejectedCount);
            return false;
        }

        if (!_channel.Writer.TryWrite(job))
        {
            var bpSw = Stopwatch.StartNew();
            try
            {
                await _channel.Writer.WriteAsync(job, ct);
            }
            catch
            {
                _enqueuedKeys.TryRemove(key, out _);
                throw;
            }
            finally
            {
                bpSw.Stop();
                long ticks = bpSw.Elapsed.Ticks;
                if (ticks > 0)
                {
                    Interlocked.Add(ref _backpressureTicks, ticks);
                    Interlocked.Add(ref _queueFullTicks, ticks);
                }
            }
        }

        int d = Interlocked.Increment(ref _currentDepth);
        RecordDepthSample(d);
        Interlocked.Increment(ref _enqueuedCount);
        if (Interlocked.Read(ref _firstJobReadyTicks) < 0)
        {
            Interlocked.CompareExchange(ref _firstJobReadyTicks, _originSw.Elapsed.Ticks, -1);
        }
        return true;
    }

    public async Task<int> EnqueueBatchAsync(IEnumerable<TJob> batch, string producerSessionId, CancellationToken ct)
    {
        int written = 0;
        foreach (var job in batch)
        {
            ct.ThrowIfCancellationRequested();
            if (await TryEnqueueAsync(job, producerSessionId, ct))
            {
                written++;
            }
        }
        return written;
    }

    public async ValueTask<(bool HasItem, TJob Item)> ReadNextTrackedAsync(CancellationToken ct)
    {
        if (_channel.Reader.TryRead(out var fastItem))
        {
            int d = Interlocked.Decrement(ref _currentDepth);
            RecordDepthSample(d);
            Interlocked.Increment(ref _dequeuedCount);
            return (true, fastItem);
        }

        var emptySw = Stopwatch.StartNew();
        try
        {
            while (await _channel.Reader.WaitToReadAsync(ct))
            {
                if (_channel.Reader.TryRead(out var item))
                {
                    emptySw.Stop();
                    if (emptySw.Elapsed.Ticks > 0) Interlocked.Add(ref _queueEmptyTicks, emptySw.Elapsed.Ticks);
                    int d = Interlocked.Decrement(ref _currentDepth);
                    RecordDepthSample(d);
                    Interlocked.Increment(ref _dequeuedCount);
                    return (true, item);
                }
            }
            emptySw.Stop();
            return (false, default!);
        }
        catch
        {
            emptySw.Stop();
            if (emptySw.Elapsed.Ticks > 0) Interlocked.Add(ref _queueEmptyTicks, emptySw.Elapsed.Ticks);
            throw;
        }
    }

    public void NotifyExternalItemDequeued()
    {
        int d = Interlocked.Decrement(ref _currentDepth);
        RecordDepthSample(d);
        Interlocked.Increment(ref _dequeuedCount);
    }

    public void Complete(Exception? error = null)
        => _channel.Writer.TryComplete(error);

    public List<TJob> DrainRemainingForFallback()
    {
        _channel.Writer.TryComplete();
        var remaining = new List<TJob>();
        while (_channel.Reader.TryRead(out var item))
        {
            Interlocked.Decrement(ref _currentDepth);
            remaining.Add(item);
        }
        return remaining;
    }
}

/// <summary>
/// v2.2.0 (Auto-Pipeline): 壁時計時間・ワーカー累積時間・観測値を明確に分離した詳細診断スナップショット。
/// 未計測項目は 0 ではなく null で表現する。
/// </summary>
public sealed record AutoPipelineDiagnostics(
    bool AutoPipelineEnabled,
    string? AutoPipelineFallbackReason = null,
    TimeSpan? DiscoveryDuration = null,
    TimeSpan? ValidationDuration = null,
    TimeSpan? PreparationDuration = null,
    TimeSpan? FirstJobReadyDuration = null,
    TimeSpan? FirstTransferStartDuration = null,
    TimeSpan? DiscoveryTransferOverlapDuration = null,
    double? ReadyQueueAverageDepth = null,
    int? ReadyQueuePeakDepth = null,
    TimeSpan? QueueEmptyDuration = null,
    TimeSpan? QueueFullDuration = null,
    TimeSpan? ProducerBackpressureDuration = null,
    TimeSpan? WorkerIdleDuration = null,
    TimeSpan? DirectoryPreparationWaitDuration = null,
    TimeSpan? SafetyBarrierWaitDuration = null,
    TimeSpan? CommitWaitDuration = null,
    TimeSpan? PipelineDrainDuration = null,
    int PipelineFallbackCount = 0,
    long? PipelinePeakMemoryBytes = null)
{
    public object ToJsonObject() => new
    {
        autoPipelineEnabled = AutoPipelineEnabled,
        autoPipelineFallbackReason = AutoPipelineFallbackReason,
        discoveryDurationWallSeconds = DiscoveryDuration.HasValue ? Math.Round(DiscoveryDuration.Value.TotalSeconds, 4) : (double?)null,
        validationDurationWallSeconds = ValidationDuration.HasValue ? Math.Round(ValidationDuration.Value.TotalSeconds, 4) : (double?)null,
        preparationDurationWallSeconds = PreparationDuration.HasValue ? Math.Round(PreparationDuration.Value.TotalSeconds, 4) : (double?)null,
        firstJobReadyDurationWallSeconds = FirstJobReadyDuration.HasValue ? Math.Round(FirstJobReadyDuration.Value.TotalSeconds, 4) : (double?)null,
        firstTransferStartDurationWallSeconds = FirstTransferStartDuration.HasValue ? Math.Round(FirstTransferStartDuration.Value.TotalSeconds, 4) : (double?)null,
        discoveryTransferOverlapDurationWallSeconds = DiscoveryTransferOverlapDuration.HasValue ? Math.Round(DiscoveryTransferOverlapDuration.Value.TotalSeconds, 4) : (double?)null,
        readyQueueAverageDepth = ReadyQueueAverageDepth.HasValue ? Math.Round(ReadyQueueAverageDepth.Value, 2) : (double?)null,
        readyQueuePeakDepth = ReadyQueuePeakDepth,
        queueEmptyDurationAccumulatedSeconds = QueueEmptyDuration.HasValue ? Math.Round(QueueEmptyDuration.Value.TotalSeconds, 4) : (double?)null,
        queueFullDurationWallSeconds = QueueFullDuration.HasValue ? Math.Round(QueueFullDuration.Value.TotalSeconds, 4) : (double?)null,
        producerBackpressureDurationWallSeconds = ProducerBackpressureDuration.HasValue ? Math.Round(ProducerBackpressureDuration.Value.TotalSeconds, 4) : (double?)null,
        workerIdleDurationAccumulatedSeconds = WorkerIdleDuration.HasValue ? Math.Round(WorkerIdleDuration.Value.TotalSeconds, 4) : (double?)null,
        directoryPreparationWaitDurationAccumulatedSeconds = DirectoryPreparationWaitDuration.HasValue ? Math.Round(DirectoryPreparationWaitDuration.Value.TotalSeconds, 4) : (double?)null,
        safetyBarrierWaitDurationWallSeconds = SafetyBarrierWaitDuration.HasValue ? Math.Round(SafetyBarrierWaitDuration.Value.TotalSeconds, 4) : (double?)null,
        commitWaitDurationAccumulatedSeconds = CommitWaitDuration.HasValue ? Math.Round(CommitWaitDuration.Value.TotalSeconds, 4) : (double?)null,
        pipelineDrainDurationWallSeconds = PipelineDrainDuration.HasValue ? Math.Round(PipelineDrainDuration.Value.TotalSeconds, 4) : (double?)null,
        pipelineFallbackCount = PipelineFallbackCount,
        pipelinePeakMemoryBytes = PipelinePeakMemoryBytes
    };

    public string FormatSummaryLine()
    {
        static string Fmt(TimeSpan? ts) => ts.HasValue ? $"{ts.Value.TotalSeconds:0.000}s" : "未計測";
        string state = AutoPipelineEnabled
            ? (string.IsNullOrEmpty(AutoPipelineFallbackReason) ? "ON" : $"Fallback({AutoPipelineFallbackReason})")
            : $"OFF({AutoPipelineFallbackReason ?? "UserDisabled"})";
        string qAvg = ReadyQueueAverageDepth.HasValue ? $"{ReadyQueueAverageDepth.Value:0.0}" : "未計測";
        string qPeak = ReadyQueuePeakDepth.HasValue ? $"{ReadyQueuePeakDepth.Value:N0}" : "未計測";
        string mem = PipelinePeakMemoryBytes.HasValue ? ThemePalette.FormatBytes(PipelinePeakMemoryBytes.Value) : "未計測";
        return $"Auto-Pipeline({state})：FirstReady(壁)={Fmt(FirstJobReadyDuration)} / FirstTx(壁)={Fmt(FirstTransferStartDuration)} / Overlap(壁)={Fmt(DiscoveryTransferOverlapDuration)} / Drain(壁)={Fmt(PipelineDrainDuration)} / Queue(avg={qAvg}, peak={qPeak}) / Backpressure(壁)={Fmt(ProducerBackpressureDuration)} / DirPrepWait(累)={Fmt(DirectoryPreparationWaitDuration)} / Barrier(壁)={Fmt(SafetyBarrierWaitDuration)} / PeakMem={mem}";
    }
}

/// <summary>
/// v2.2.0 (Auto-Pipeline): パイプライン実行中の全 20 診断項目をスレッドセーフに集計するランタイムトラッカー。
/// </summary>
public sealed class AutoPipelineRuntimeTracker
{
    private readonly Stopwatch _wallClock;
    private readonly bool _enabled;
    private string? _fallbackReason;
    private long _discoveryTicks = -1;
    private long _validationTicks = -1;
    private long _preparationTicks = -1;
    private long _firstJobReadyTicks = -1;
    private long _firstTransferStartTicks = -1;
    private long _discoveryEndWallTicks = -1;
    private long _producerEndWallTicks = -1;
    private long _pipelineDrainTicks = -1;
    private long _queueEmptyTicks;
    private int _queueEmptyMeasured;
    private long _queueFullTicks;
    private int _queueFullMeasured;
    private long _backpressureTicks;
    private int _backpressureMeasured;
    private long _workerIdleTicks;
    private int _workerIdleMeasured;
    private long _dirPrepWaitTicks;
    private int _dirPrepWaitMeasured;
    private long _safetyBarrierWaitTicks;
    private int _safetyBarrierWaitMeasured;
    private long _commitWaitTicks;
    private int _commitWaitMeasured;
    private int _fallbackCount;
    private long _peakMemoryBytes = -1;
    private double? _queueAvgDepth;
    private int? _queuePeakDepth;

    public AutoPipelineRuntimeTracker(bool enabled, string? initialFallbackReason = null, Stopwatch? sharedWallClock = null)
    {
        _enabled = enabled;
        _fallbackReason = initialFallbackReason;
        _wallClock = sharedWallClock ?? Stopwatch.StartNew();
        if (!string.IsNullOrEmpty(initialFallbackReason) && enabled)
        {
            _fallbackCount = 1;
        }
    }

    public void RecordFallback(string reason)
    {
        if (!string.IsNullOrWhiteSpace(reason))
        {
            _fallbackReason = reason;
            Interlocked.Increment(ref _fallbackCount);
        }
    }

    public void RecordDiscoveryDuration(TimeSpan duration)
    {
        if (duration >= TimeSpan.Zero)
        {
            Interlocked.Exchange(ref _discoveryTicks, duration.Ticks);
            Interlocked.Exchange(ref _discoveryEndWallTicks, _wallClock.Elapsed.Ticks);
        }
    }

    public void RecordValidationDuration(TimeSpan duration)
    {
        if (duration >= TimeSpan.Zero) Interlocked.Exchange(ref _validationTicks, duration.Ticks);
    }

    public void RecordPreparationDuration(TimeSpan duration)
    {
        if (duration >= TimeSpan.Zero) Interlocked.Exchange(ref _preparationTicks, duration.Ticks);
    }

    public void MarkFirstJobReady(TimeSpan? explicitElapsed = null)
    {
        long ticks = explicitElapsed.HasValue ? Math.Max(0, explicitElapsed.Value.Ticks) : _wallClock.Elapsed.Ticks;
        Interlocked.CompareExchange(ref _firstJobReadyTicks, ticks, -1);
    }

    public void MarkFirstTransferStarted(TimeSpan? explicitElapsed = null)
    {
        long ticks = explicitElapsed.HasValue ? Math.Max(0, explicitElapsed.Value.Ticks) : _wallClock.Elapsed.Ticks;
        Interlocked.CompareExchange(ref _firstTransferStartTicks, ticks, -1);
    }

    public void MarkProducerCompleted()
    {
        Interlocked.CompareExchange(ref _producerEndWallTicks, _wallClock.Elapsed.Ticks, -1);
    }

    public void RecordPipelineDrainDuration(TimeSpan duration)
    {
        if (duration >= TimeSpan.Zero) Interlocked.Exchange(ref _pipelineDrainTicks, duration.Ticks);
    }

    public void RecordWorkerIdleDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero) return;
        Volatile.Write(ref _workerIdleMeasured, 1);
        if (duration > TimeSpan.Zero) Interlocked.Add(ref _workerIdleTicks, duration.Ticks);
    }

    public void RecordDirectoryPreparationWait(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero) return;
        Volatile.Write(ref _dirPrepWaitMeasured, 1);
        if (duration > TimeSpan.Zero) Interlocked.Add(ref _dirPrepWaitTicks, duration.Ticks);
    }

    public void RecordSafetyBarrierWait(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero) return;
        Volatile.Write(ref _safetyBarrierWaitMeasured, 1);
        if (duration > TimeSpan.Zero) Interlocked.Add(ref _safetyBarrierWaitTicks, duration.Ticks);
    }

    public void RecordCommitWait(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero) return;
        Volatile.Write(ref _commitWaitMeasured, 1);
        if (duration > TimeSpan.Zero) Interlocked.Add(ref _commitWaitTicks, duration.Ticks);
    }

    public void SamplePeakMemoryBytes(long? explicitBytes = null)
    {
        long sample = explicitBytes ?? GC.GetTotalMemory(forceFullCollection: false);
        if (sample < 0) return;
        long prev;
        do
        {
            prev = Interlocked.Read(ref _peakMemoryBytes);
            if (sample <= prev) break;
        } while (Interlocked.CompareExchange(ref _peakMemoryBytes, sample, prev) != prev);
    }

    public void CaptureQueueSnapshot<TJob>(BoundedPipelineJobQueue<TJob> queue)
    {
        if (queue == null) return;
        _queueAvgDepth = queue.AverageDepth;
        _queuePeakDepth = queue.PeakDepth;
        if (queue.FirstJobReadyDuration is { } fjr) MarkFirstJobReady(fjr);
        Volatile.Write(ref _queueEmptyMeasured, 1);
        Interlocked.Exchange(ref _queueEmptyTicks, queue.QueueEmptyDuration.Ticks);
        Volatile.Write(ref _queueFullMeasured, 1);
        Interlocked.Exchange(ref _queueFullTicks, queue.QueueFullDuration.Ticks);
        Volatile.Write(ref _backpressureMeasured, 1);
        Interlocked.Exchange(ref _backpressureTicks, queue.ProducerBackpressureDuration.Ticks);
    }

    public AutoPipelineDiagnostics BuildSnapshot()
    {
        long firstTx = Interlocked.Read(ref _firstTransferStartTicks);
        long overlapEnd = Math.Max(Interlocked.Read(ref _discoveryEndWallTicks), Interlocked.Read(ref _producerEndWallTicks));
        TimeSpan? overlap = (firstTx >= 0 && overlapEnd >= 0)
            ? TimeSpan.FromTicks(Math.Max(0, overlapEnd - firstTx))
            : (TimeSpan?)null;

        long peakMem = Interlocked.Read(ref _peakMemoryBytes);
        return new AutoPipelineDiagnostics(
            AutoPipelineEnabled: _enabled,
            AutoPipelineFallbackReason: _fallbackReason,
            DiscoveryDuration: Interlocked.Read(ref _discoveryTicks) is >= 0 and var d ? TimeSpan.FromTicks(d) : null,
            ValidationDuration: Interlocked.Read(ref _validationTicks) is >= 0 and var v ? TimeSpan.FromTicks(v) : null,
            PreparationDuration: Interlocked.Read(ref _preparationTicks) is >= 0 and var p ? TimeSpan.FromTicks(p) : null,
            FirstJobReadyDuration: Interlocked.Read(ref _firstJobReadyTicks) is >= 0 and var fjr ? TimeSpan.FromTicks(fjr) : null,
            FirstTransferStartDuration: firstTx >= 0 ? TimeSpan.FromTicks(firstTx) : null,
            DiscoveryTransferOverlapDuration: overlap,
            ReadyQueueAverageDepth: _queueAvgDepth,
            ReadyQueuePeakDepth: _queuePeakDepth,
            QueueEmptyDuration: Volatile.Read(ref _queueEmptyMeasured) != 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _queueEmptyTicks))) : null,
            QueueFullDuration: Volatile.Read(ref _queueFullMeasured) != 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _queueFullTicks))) : null,
            ProducerBackpressureDuration: Volatile.Read(ref _backpressureMeasured) != 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _backpressureTicks))) : null,
            WorkerIdleDuration: Volatile.Read(ref _workerIdleMeasured) != 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _workerIdleTicks))) : null,
            DirectoryPreparationWaitDuration: Volatile.Read(ref _dirPrepWaitMeasured) != 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _dirPrepWaitTicks))) : null,
            SafetyBarrierWaitDuration: Volatile.Read(ref _safetyBarrierWaitMeasured) != 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _safetyBarrierWaitTicks))) : null,
            CommitWaitDuration: Volatile.Read(ref _commitWaitMeasured) != 0 ? TimeSpan.FromTicks(Math.Max(0, Interlocked.Read(ref _commitWaitTicks))) : null,
            PipelineDrainDuration: Interlocked.Read(ref _pipelineDrainTicks) is >= 0 and var dr ? TimeSpan.FromTicks(dr) : null,
            PipelineFallbackCount: Volatile.Read(ref _fallbackCount),
            PipelinePeakMemoryBytes: peakMem >= 0 ? peakMem : null);
    }
}

/// <summary>
/// v2.2.0 (Auto-Pipeline): Stage 1 (Discovery) → Stage 2 (Validation / Safety Barrier) →
/// Stage 3 (Single-Flight Preparation) → Stage 4/5 (Bounded Transfer + Safe Commit) → Stage 6 (Drain) を
/// キャンセル・例外伝播・重複防止付きで協調実行するパイプラインコーディネーター。
/// </summary>
public static class AutoPipelineCoordinator
{
    public sealed record PipelineExecutionSummary<TJob>(
        int DiscoveredCount,
        int ValidatedCount,
        int TransferredCount,
        int FailedCount,
        int FallbackCount,
        AutoPipelineDiagnostics Diagnostics,
        IReadOnlyList<TJob> UnprocessedFallbackJobs);

    public static async Task<PipelineExecutionSummary<TJob>> RunPipelinedAsync<TJob>(
        IAsyncEnumerable<IReadOnlyList<TJob>> discoveryBatches,
        Func<TJob, CancellationToken, ValueTask<bool>> validateJobAsync,
        Func<TJob, string> jobKeySelector,
        Func<TJob, string?> remoteParentDirSelector,
        Func<TJob, CancellationToken, Task<bool>> transferAndCommitJobAsync,
        string sessionId,
        AutoPipelineOptions? options,
        EncryptionOption protocol,
        bool requiresSafetyBarrier,
        int workerCount,
        SingleFlightDirectoryPreparer? directoryPreparer = null,
        AutoPipelineSafetyBarrier? externalSafetyBarrier = null,
        CancellationToken ct = default)
    {
        var opt = (options ?? AutoPipelineOptions.Default).Normalize();
        var wallSw = Stopwatch.StartNew();
        var tracker = new AutoPipelineRuntimeTracker(enabled: opt.Enabled, sharedWallClock: wallSw);
        tracker.SamplePeakMemoryBytes();

        var barrier = externalSafetyBarrier ?? new AutoPipelineSafetyBarrier();
        if (!requiresSafetyBarrier && !barrier.IsReleased)
        {
            barrier.Release();
        }

        var queue = new BoundedPipelineJobQueue<TJob>(opt.ReadyQueueCapacity, sessionId, jobKeySelector, wallSw);
        int discovered = 0;
        int validated = 0;
        int transferred = 0;
        int failed = 0;
        var stagedBeforeBarrier = requiresSafetyBarrier ? new List<TJob>() : null;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken runCt = linkedCts.Token;

        Task producerTask = Task.Run(async () =>
        {
            var discSw = Stopwatch.StartNew();
            var valAccum = TimeSpan.Zero;
            try
            {
                await foreach (var batch in discoveryBatches.WithCancellation(runCt))
                {
                    if (batch == null || batch.Count == 0) continue;
                    Interlocked.Add(ref discovered, batch.Count);
                    var vSw = Stopwatch.StartNew();
                    var validBatch = new List<TJob>(batch.Count);
                    foreach (var job in batch)
                    {
                        runCt.ThrowIfCancellationRequested();
                        if (await validateJobAsync(job, runCt))
                        {
                            Interlocked.Increment(ref validated);
                            validBatch.Add(job);
                        }
                    }
                    vSw.Stop();
                    valAccum += vSw.Elapsed;

                    if (requiresSafetyBarrier && !barrier.IsReleased)
                    {
                        stagedBeforeBarrier!.AddRange(validBatch);
                    }
                    else
                    {
                        await queue.EnqueueBatchAsync(validBatch, sessionId, runCt);
                    }
                    tracker.SamplePeakMemoryBytes();
                }

                discSw.Stop();
                tracker.RecordDiscoveryDuration(discSw.Elapsed);
                tracker.RecordValidationDuration(valAccum);

                if (requiresSafetyBarrier)
                {
                    if (externalSafetyBarrier == null)
                    {
                        barrier.Release();
                    }
                    else
                    {
                        var waitDur = await barrier.WaitForMutationAllowedAsync(runCt);
                        tracker.RecordSafetyBarrierWait(waitDur);
                    }
                    if (stagedBeforeBarrier is { Count: > 0 })
                    {
                        await queue.EnqueueBatchAsync(stagedBeforeBarrier, sessionId, runCt);
                    }
                }
                tracker.MarkProducerCompleted();
                queue.Complete();
            }
            catch (OperationCanceledException)
            {
                barrier.Cancel();
                queue.Complete();
                throw;
            }
            catch (Exception ex)
            {
                barrier.Fault(ex);
                queue.Complete(ex);
                linkedCts.Cancel();
                throw;
            }
        }, CancellationToken.None);

        int effWorkers = Math.Clamp(workerCount, 1, 32);
        var workerTasks = Enumerable.Range(0, effWorkers).Select(_ => Task.Run(async () =>
        {
            if (requiresSafetyBarrier)
            {
                var bw = await barrier.WaitForMutationAllowedAsync(runCt);
                tracker.RecordSafetyBarrierWait(bw);
            }
            while (!runCt.IsCancellationRequested)
            {
                var idleSw = Stopwatch.StartNew();
                var (hasItem, job) = await queue.ReadNextTrackedAsync(runCt);
                idleSw.Stop();
                if (!hasItem) break;
                tracker.RecordWorkerIdleDuration(idleSw.Elapsed);

                if (directoryPreparer != null && !protocol.IsS3())
                {
                    string? parentDir = remoteParentDirSelector(job);
                    if (!string.IsNullOrWhiteSpace(parentDir) && parentDir != "/")
                    {
                        var pSw = Stopwatch.StartNew();
                        var prepRes = await directoryPreparer.EnsureDirectoryReadyAsync(parentDir, runCt);
                        pSw.Stop();
                        tracker.RecordDirectoryPreparationWait(pSw.Elapsed);
                        if (prepRes.Status == DirectoryPreparationStatus.Failed)
                        {
                            Interlocked.Increment(ref failed);
                            continue;
                        }
                    }
                }

                tracker.MarkFirstTransferStarted();
                var cSw = Stopwatch.StartNew();
                bool ok = await transferAndCommitJobAsync(job, runCt);
                cSw.Stop();
                tracker.RecordCommitWait(cSw.Elapsed);
                if (ok) Interlocked.Increment(ref transferred);
                else Interlocked.Increment(ref failed);
            }
        }, CancellationToken.None)).ToArray();

        Exception? capturedEx = null;
        try
        {
            await producerTask;
        }
        catch (Exception ex)
        {
            capturedEx = ex;
        }

        var drainSw = Stopwatch.StartNew();
        try
        {
            await Task.WhenAll(workerTasks);
        }
        catch (Exception ex)
        {
            capturedEx ??= ex;
        }
        drainSw.Stop();
        tracker.RecordPipelineDrainDuration(drainSw.Elapsed);
        if (directoryPreparer != null)
        {
            tracker.RecordPreparationDuration(directoryPreparer.TotalWaitDuration);
        }
        tracker.CaptureQueueSnapshot(queue);
        tracker.SamplePeakMemoryBytes();

        var remaining = queue.DrainRemainingForFallback();
        if (capturedEx != null)
        {
            throw capturedEx;
        }

        return new PipelineExecutionSummary<TJob>(
            DiscoveredCount: Volatile.Read(ref discovered),
            ValidatedCount: Volatile.Read(ref validated),
            TransferredCount: Volatile.Read(ref transferred),
            FailedCount: Volatile.Read(ref failed),
            FallbackCount: tracker.BuildSnapshot().PipelineFallbackCount,
            Diagnostics: tracker.BuildSnapshot(),
            UnprocessedFallbackJobs: remaining);
    }
}
