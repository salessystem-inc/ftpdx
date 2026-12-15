using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace FTPDX;

public enum TransferCompressionStatus
{
    Disabled = 0,
    NegotiatedActive = 1,
    StandardTransferIncompressible = 2,
    ServerUnsupported = 3,
    ProtocolUnsupported = 4,
    FallbackToStandard = 5,
    DisabledByPerformanceGuard = 6
}

/// <summary>
/// P2-02 (v1.7.1) / P2-03 (v1.7.2): 転送全体の実圧縮状態分類。
/// 圧縮転送と通常転送が混在したバッチ (Mixed) は性能学習キャッシュへの汚染を防ぐため学習対象から除外する。
/// </summary>
public enum CompressionLearningState
{
    PureUncompressed = 0,
    PureCompressed = 1,
    Mixed = 2
}

public sealed record TransferCompressionDecision(
    bool SettingEnabled,
    bool AttemptCompression,
    TransferCompressionStatus Status,
    string RequestedAlgorithm,
    string Reason,
    double CompressibleByteRatio,
    long TotalEvaluatedBytes);

public sealed record TransferCompressionTelemetry(
    bool SettingEnabled,
    bool CompressionApplied,
    TransferCompressionStatus Status,
    string Algorithm,
    string Reason,
    int FallbackCount,
    string MeasurementAccuracy,
    long? MeasuredOriginalBytes = null,
    long? MeasuredCompressedWireBytes = null,
    int RuntimeSwitchCount = 0,
    CompressionLearningState LearningState = CompressionLearningState.PureUncompressed,
    long SequenceNumber = 0,
    int DisableDecisionCount = 0,
    int AppliedStandardSwitchCount = 0)
{
    public double? MeasuredSavingsPercent
    {
        get
        {
            if (!MeasuredOriginalBytes.HasValue || !MeasuredCompressedWireBytes.HasValue || MeasuredOriginalBytes.Value <= 0)
                return null;
            return ((MeasuredOriginalBytes.Value - MeasuredCompressedWireBytes.Value) * 100.0) / MeasuredOriginalBytes.Value;
        }
    }

    public string FormatSummary()
    {
        if (!SettingEnabled) return "OFF (通常転送)";
        if (Status == TransferCompressionStatus.DisabledByPerformanceGuard)
        {
            string appliedNote = AppliedStandardSwitchCount > 0 ? $" / 実切替 {AppliedStandardSwitchCount}件" : "";
            return $"通常転送 (実測性能自動解除: {Reason}{appliedNote})";
        }
        if (CompressionApplied && !string.IsNullOrWhiteSpace(Algorithm) && !string.Equals(Algorithm, "none", StringComparison.OrdinalIgnoreCase))
        {
            if (MeasuredSavingsPercent is { } sav && MeasuredOriginalBytes is > 0 && MeasuredCompressedWireBytes is >= 0)
            {
                string sign = sav >= 0 ? "-" : "+";
                string mixTag = LearningState == CompressionLearningState.Mixed ? " / 一部通常転送混在" : "";
                return $"有効 ({Algorithm} / 実測通信量 {sign}{Math.Abs(sav):0.0}% / {ThemePalette.FormatBytes(MeasuredCompressedWireBytes.Value)} / 元 {ThemePalette.FormatBytes(MeasuredOriginalBytes.Value)}{mixTag})";
            }
            string mixNote = LearningState == CompressionLearningState.Mixed ? " / 一部通常転送混在" : "";
            return $"有効 ({Algorithm} / 透過圧縮{mixNote})";
        }
        return Status switch
        {
            TransferCompressionStatus.ServerUnsupported => "通常転送 (サーバー非対応)",
            TransferCompressionStatus.ProtocolUnsupported => $"通常転送 ({Reason})",
            TransferCompressionStatus.StandardTransferIncompressible => "通常転送 (圧縮済みデータ中心)",
            TransferCompressionStatus.FallbackToStandard => $"通常転送 (フォールバック: {Reason})",
            _ => "通常転送"
        };
    }

    public object ToJsonObject() => new
    {
        sequenceNumber = SequenceNumber,
        settingEnabled = SettingEnabled,
        compressionApplied = CompressionApplied,
        status = Status.ToString(),
        algorithm = Algorithm,
        reason = Reason,
        fallbackCount = FallbackCount,
        runtimeSwitchCount = RuntimeSwitchCount,
        disableDecisionCount = DisableDecisionCount,
        appliedStandardSwitchCount = AppliedStandardSwitchCount,
        learningState = LearningState.ToString(),
        measurementAccuracy = MeasurementAccuracy,
        measuredOriginalBytes = MeasuredOriginalBytes,
        measuredCompressedWireBytes = MeasuredCompressedWireBytes,
        measuredSavingsPercent = MeasuredSavingsPercent.HasValue ? Math.Round(MeasuredSavingsPercent.Value, 2) : (double?)null
    };
}

/// <summary>
/// P2-02 (v1.7.3): 同一の比較条件（転送方向・サイズ区分・並列数）における圧縮／非圧縮の実測ベースライン。
/// </summary>
public sealed record CompressionConditionBaseline(
    double MBps,
    double FilesPerSec,
    int Workers,
    FileSizeBucket Bucket,
    DateTime MeasuredAtUtc);

/// <summary>
/// v1.7.0〜v1.7.3: ローカル専用のサイト別圧縮対応・条件別性能学習キャッシュ（認証情報一切非保持・TTL 60分）。
/// ・P2-02 (v1.7.3): 測定時の並列数 (Workers)・MB/s・files/s・個別計測時刻 (CompressedUpdatedAtUtc / UncompressedUpdatedAtUtc) を保持し、
///   同等並列数・同サイズ区分・有効期限内の実測値同士のみを比較する。小容量 (Small) は files/s、それ以外は MB/s で評価する。
/// ・P2-06 (v1.7.2): サーバー自体の圧縮対応能力と、特定条件での性能回避を厳密分離する。
/// </summary>
public sealed class SiteCompressionCapabilityCache
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(60);

    private sealed record ServerCapabilityEntry(
        bool ServerUnavailableOrFailed,
        bool ConfirmedSupported,
        string? LastAlgorithm,
        string Reason,
        DateTime RecordedAtUtc);

    private sealed record ConditionAvoidanceEntry(
        string Reason,
        DateTime RecordedAtUtc);

    private sealed record ThroughputComparisonEntry(
        double? CompressedMBps,
        double? CompressedFilesPerSec,
        DateTime? CompressedUpdatedAtUtc,
        double? UncompressedMBps,
        double? UncompressedFilesPerSec,
        DateTime? UncompressedUpdatedAtUtc,
        int Workers);

    private readonly ConcurrentDictionary<string, ServerCapabilityEntry> _serverCapabilities = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConditionAvoidanceEntry> _conditionAvoidance = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ThroughputComparisonEntry> _throughputByCondition = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl;
    private readonly Func<DateTime> _utcNowProvider;

    public SiteCompressionCapabilityCache(TimeSpan? ttl = null, Func<DateTime>? utcNowProvider = null)
    {
        _ttl = ttl is { } t && t > TimeSpan.Zero ? t : DefaultTtl;
        _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    private static string BuildServerKey(string siteKey, EncryptionOption protocol)
        => $"{siteKey.Trim()}|{protocol}";

    private static string BuildConditionKey(string siteKey, EncryptionOption protocol, string direction, FileSizeBucket bucket)
        => $"{siteKey.Trim()}|{protocol}|{direction}|{bucket}";

    private static string BuildWorkerConditionKey(string siteKey, EncryptionOption protocol, string direction, FileSizeBucket bucket, int workers)
        => $"{siteKey.Trim()}|{protocol}|{direction}|{bucket}|w={Math.Max(1, workers)}";

    public static bool AreWorkersComparable(int workersA, int workersB)
    {
        int a = Math.Max(1, workersA);
        int b = Math.Max(1, workersB);
        int tol = Math.Max(1, (int)Math.Round(Math.Min(a, b) * 0.15));
        return Math.Abs(a - b) <= tol;
    }

    public bool IsConfirmedCompressionSupported(string? siteKey, EncryptionOption protocol)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return false;
        string key = BuildServerKey(siteKey, protocol);
        if (!_serverCapabilities.TryGetValue(key, out var found)) return false;
        if (_utcNowProvider() - found.RecordedAtUtc > _ttl)
        {
            _serverCapabilities.TryRemove(key, out _);
            return false;
        }
        return found.ConfirmedSupported && !found.ServerUnavailableOrFailed;
    }

    /// <summary>
    /// P2-02 (v1.7.3): 指定した (サイト, プロトコル, 方向, サイズ区分, 並列数) と同等条件で有効期限内の
    /// 非圧縮ベースライン実測値を取得する（並列数が異なる過去計測値は返さない）。
    /// </summary>
    public bool TryGetComparableUncompressedBaseline(
        string? siteKey,
        EncryptionOption protocol,
        string direction,
        FileSizeBucket bucket,
        int targetWorkers,
        out CompressionConditionBaseline baseline)
    {
        baseline = null!;
        if (string.IsNullOrWhiteSpace(siteKey) || string.IsNullOrWhiteSpace(direction)) return false;
        DateTime now = _utcNowProvider();
        int normWorkers = Math.Max(1, targetWorkers);

        string exactKey = BuildWorkerConditionKey(siteKey, protocol, direction, bucket, normWorkers);
        if (_throughputByCondition.TryGetValue(exactKey, out var exact) &&
            exact.UncompressedMBps is > 0.001 &&
            exact.UncompressedUpdatedAtUtc.HasValue &&
            (now - exact.UncompressedUpdatedAtUtc.Value) <= _ttl)
        {
            baseline = new CompressionConditionBaseline(
                exact.UncompressedMBps.Value,
                exact.UncompressedFilesPerSec ?? 0.0,
                exact.Workers,
                bucket,
                exact.UncompressedUpdatedAtUtc.Value);
            return true;
        }

        string prefix = BuildConditionKey(siteKey, protocol, direction, bucket) + "|w=";
        ThroughputComparisonEntry? bestMatch = null;
        int bestDiff = int.MaxValue;
        foreach (var kv in _throughputByCondition)
        {
            if (!kv.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var entry = kv.Value;
            if (entry.UncompressedMBps is not > 0.001 || !entry.UncompressedUpdatedAtUtc.HasValue) continue;
            if ((now - entry.UncompressedUpdatedAtUtc.Value) > _ttl) continue;
            if (!AreWorkersComparable(entry.Workers, normWorkers)) continue;
            int diff = Math.Abs(entry.Workers - normWorkers);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestMatch = entry;
            }
        }

        if (bestMatch != null)
        {
            baseline = new CompressionConditionBaseline(
                bestMatch.UncompressedMBps!.Value,
                bestMatch.UncompressedFilesPerSec ?? 0.0,
                bestMatch.Workers,
                bucket,
                bestMatch.UncompressedUpdatedAtUtc!.Value);
            return true;
        }
        return false;
    }

    public bool ShouldAvoidCompression(
        string? siteKey,
        EncryptionOption protocol,
        out string? reason,
        string? direction = null,
        FileSizeBucket? bucket = null,
        int? targetWorkers = null)
    {
        reason = null;
        if (string.IsNullOrWhiteSpace(siteKey)) return false;
        DateTime now = _utcNowProvider();

        string srvKey = BuildServerKey(siteKey, protocol);
        if (_serverCapabilities.TryGetValue(srvKey, out var srv))
        {
            if (now - srv.RecordedAtUtc > _ttl)
            {
                _serverCapabilities.TryRemove(srvKey, out _);
            }
            else if (srv.ServerUnavailableOrFailed)
            {
                reason = srv.Reason;
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(direction) && bucket.HasValue)
        {
            string condKey = BuildConditionKey(siteKey, protocol, direction, bucket.Value);
            if (_conditionAvoidance.TryGetValue(condKey, out var avoid))
            {
                if (now - avoid.RecordedAtUtc > _ttl)
                {
                    _conditionAvoidance.TryRemove(condKey, out _);
                }
                else
                {
                    reason = avoid.Reason;
                    return true;
                }
            }

            string prefix = condKey + "|w=";
            foreach (var kv in _throughputByCondition)
            {
                if (!kv.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var perf = kv.Value;
                if (targetWorkers.HasValue && !AreWorkersComparable(perf.Workers, targetWorkers.Value)) continue;

                bool compValid = perf.CompressedUpdatedAtUtc.HasValue && (now - perf.CompressedUpdatedAtUtc.Value) <= _ttl;
                bool uncompValid = perf.UncompressedUpdatedAtUtc.HasValue && (now - perf.UncompressedUpdatedAtUtc.Value) <= _ttl;
                if (!compValid || !uncompValid) continue;

                if (bucket.Value == FileSizeBucket.Small)
                {
                    if (perf.CompressedFilesPerSec is > 0.1 && perf.UncompressedFilesPerSec is > 0.1 &&
                        perf.CompressedFilesPerSec.Value < perf.UncompressedFilesPerSec.Value * 0.90)
                    {
                        reason = $"実測学習により通常転送が高速 ({perf.Workers}並列: 圧縮 {perf.CompressedFilesPerSec.Value:0.0} files/s < 通常 {perf.UncompressedFilesPerSec.Value:0.0} files/s)";
                        return true;
                    }
                }
                else
                {
                    if (perf.CompressedMBps is > 0.05 && perf.UncompressedMBps is > 0.05 &&
                        perf.CompressedMBps.Value < perf.UncompressedMBps.Value * 0.90)
                    {
                        reason = $"実測学習により通常転送が高速 ({perf.Workers}並列: 圧縮 {perf.CompressedMBps.Value:0.00} MB/s < 通常 {perf.UncompressedMBps.Value:0.00} MB/s)";
                        return true;
                    }
                }
            }
        }
        return false;
    }

    public void RecordNegotiatedSuccess(string? siteKey, EncryptionOption protocol, string algorithm)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return;
        bool active = !string.IsNullOrWhiteSpace(algorithm) && !string.Equals(algorithm, "none", StringComparison.OrdinalIgnoreCase);
        _serverCapabilities[BuildServerKey(siteKey, protocol)] = new ServerCapabilityEntry(
            ServerUnavailableOrFailed: !active,
            ConfirmedSupported: active,
            LastAlgorithm: active ? algorithm : "none",
            Reason: active ? $"ネゴシエーション成立 ({algorithm})" : "サーバー非対応 (none)",
            RecordedAtUtc: _utcNowProvider());
    }

    public void RecordCompressionFallback(string? siteKey, EncryptionOption protocol, string reason)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return;
        _serverCapabilities[BuildServerKey(siteKey, protocol)] = new ServerCapabilityEntry(
            ServerUnavailableOrFailed: true,
            ConfirmedSupported: false,
            LastAlgorithm: "none",
            Reason: string.IsNullOrWhiteSpace(reason) ? "圧縮接続フォールバック" : reason.Trim(),
            RecordedAtUtc: _utcNowProvider());
    }

    public void RecordPerformanceDegradation(
        string? siteKey,
        EncryptionOption protocol,
        string direction,
        FileSizeBucket bucket,
        string reason)
    {
        if (string.IsNullOrWhiteSpace(siteKey) || string.IsNullOrWhiteSpace(direction)) return;
        string condKey = BuildConditionKey(siteKey, protocol, direction, bucket);
        _conditionAvoidance[condKey] = new ConditionAvoidanceEntry(
            Reason: string.IsNullOrWhiteSpace(reason) ? "実測性能低下により通常転送優先" : reason.Trim(),
            RecordedAtUtc: _utcNowProvider());
    }

    public void RecordMeasuredThroughput(
        string? siteKey,
        EncryptionOption protocol,
        string direction,
        FileSizeBucket bucket,
        bool compressionActive,
        double measuredMBps,
        double measuredFilesPerSec = 0.0,
        int workers = 1)
    {
        if (string.IsNullOrWhiteSpace(siteKey) || (measuredMBps <= 0.001 && measuredFilesPerSec <= 0.01)) return;
        int normWorkers = Math.Max(1, workers);
        string pKey = BuildWorkerConditionKey(siteKey, protocol, direction, bucket, normWorkers);
        DateTime now = _utcNowProvider();
        _throughputByCondition.AddOrUpdate(
            pKey,
            _ => new ThroughputComparisonEntry(
                CompressedMBps: compressionActive ? measuredMBps : null,
                CompressedFilesPerSec: compressionActive ? measuredFilesPerSec : null,
                CompressedUpdatedAtUtc: compressionActive ? now : null,
                UncompressedMBps: compressionActive ? null : measuredMBps,
                UncompressedFilesPerSec: compressionActive ? null : measuredFilesPerSec,
                UncompressedUpdatedAtUtc: compressionActive ? null : now,
                Workers: normWorkers),
            (_, prev) =>
            {
                if (compressionActive)
                {
                    bool prevValid = prev.CompressedUpdatedAtUtc.HasValue && (now - prev.CompressedUpdatedAtUtc.Value) <= _ttl && prev.CompressedMBps.HasValue;
                    double nextMb = prevValid ? (prev.CompressedMBps!.Value * 0.5 + measuredMBps * 0.5) : measuredMBps;
                    double nextFps = prevValid && prev.CompressedFilesPerSec.HasValue ? (prev.CompressedFilesPerSec.Value * 0.5 + measuredFilesPerSec * 0.5) : measuredFilesPerSec;
                    return prev with
                    {
                        CompressedMBps = nextMb,
                        CompressedFilesPerSec = nextFps,
                        CompressedUpdatedAtUtc = now,
                        Workers = normWorkers
                    };
                }
                else
                {
                    bool prevValid = prev.UncompressedUpdatedAtUtc.HasValue && (now - prev.UncompressedUpdatedAtUtc.Value) <= _ttl && prev.UncompressedMBps.HasValue;
                    double nextMb = prevValid ? (prev.UncompressedMBps!.Value * 0.5 + measuredMBps * 0.5) : measuredMBps;
                    double nextFps = prevValid && prev.UncompressedFilesPerSec.HasValue ? (prev.UncompressedFilesPerSec.Value * 0.5 + measuredFilesPerSec * 0.5) : measuredFilesPerSec;
                    return prev with
                    {
                        UncompressedMBps = nextMb,
                        UncompressedFilesPerSec = nextFps,
                        UncompressedUpdatedAtUtc = now,
                        Workers = normWorkers
                    };
                }
            });
    }

    public void Clear(string? siteKey = null)
    {
        if (string.IsNullOrWhiteSpace(siteKey))
        {
            _serverCapabilities.Clear();
            _conditionAvoidance.Clear();
            _throughputByCondition.Clear();
        }
        else
        {
            string prefix = siteKey.Trim() + "|";
            foreach (var k in _serverCapabilities.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                _serverCapabilities.TryRemove(k, out _);
            foreach (var k in _conditionAvoidance.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                _conditionAvoidance.TryRemove(k, out _);
            foreach (var k in _throughputByCondition.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                _throughputByCondition.TryRemove(k, out _);
        }
    }
}

/// <summary>
/// P2-01..P2-08 (v1.7.1〜v1.7.3):
/// ・P2-02: 同等並列数・同サイズ区分・有効期限内の実測ベースライン（Small=files/s、Large/Medium/Huge=MB/s）を比較。
/// ・P2-03: Auto-Turbo ON/OFF に関わらず有効定常ウィンドウの圧縮・非圧縮実績を蓄積し学習保存。
/// ・P2-04: 評価対象外ウィンドウ・並列数変更・安全制御・サイズ区分/並列数変化時に _consecutiveDegradations を即座にリセット。
/// ・P2-05 &amp; P2-08: ワーカー単位のアクティブ圧縮接続数を追跡し、圧縮解除決定〜全ワーカー移行完了までの移行期間を正確に通知。
/// </summary>
public sealed class TransferCompressionRuntimeTracker
{
    private readonly object _sync = new();
    private readonly TransferCompressionDecision _initialDecision;
    private readonly EncryptionOption _encryption;
    private readonly string _direction;
    private readonly string _siteKey;
    private readonly SiteCompressionCapabilityCache? _siteCache;
    private readonly Action<TransferCompressionTelemetry>? _onTelemetryChanged;
    private readonly Action<string>? _log;
    private readonly Func<double>? _cpuUsagePercentProvider;
    private readonly double? _uncompressedBaselineMBps;
    private readonly double? _uncompressedBaselineFilesPerSec;
    private readonly FileSizeBucket? _uncompressedBaselineBucket;
    private readonly int? _uncompressedBaselineWorkers;
    private readonly FileSizeBucket _defaultBucket;
    private readonly HashSet<int> _activeCompressedWorkerIds = new();

    private long _telemetrySequence;
    private int _compressedObservations;
    private int _uncompressedObservations;
    private int _fallbackCount;
    private int _disableDecisionCount;
    private int _appliedStandardSwitchCount;
    private bool _runtimeDisabledForFutureConnections;
    private string _activeAlgorithm = "none";
    private string _currentReason;
    private TransferCompressionStatus _currentStatus;
    private long _measuredOriginalBytes;
    private long _measuredCompressedWireBytes;
    private bool _hasWireByteMeasurement;
    private int _consecutiveDegradations;
    private FileSizeBucket? _lastEvaluatedBucket;
    private int? _lastEvaluatedWorkers;
    private bool _activeLogEmitted;

    private int _steadyWindowSamples;
    private double _steadyWeightedMBpsSum;
    private double _steadyWeightedFpsSum;
    private double _steadyTotalWeightSec;
    private FileSizeBucket _steadyLastBucket;
    private int _steadyLastWorkers;

    private TimeSpan _lastProcCpuTime;
    private double _lastCpuSampleElapsedSec;
    private bool _cpuInitialized;

    public TransferCompressionRuntimeTracker(
        TransferCompressionDecision initialDecision,
        EncryptionOption encryption,
        string direction,
        string siteKey,
        SiteCompressionCapabilityCache? siteCache = null,
        Action<TransferCompressionTelemetry>? onTelemetryChanged = null,
        Action<string>? log = null,
        double? uncompressedBaselineMBps = null,
        Func<double>? cpuUsagePercentProvider = null,
        FileSizeBucket? uncompressedBaselineBucket = null,
        int? uncompressedBaselineWorkers = null,
        FileSizeBucket defaultBucket = FileSizeBucket.Small,
        double? uncompressedBaselineFilesPerSec = null)
    {
        _initialDecision = initialDecision;
        _encryption = encryption;
        _direction = direction ?? "";
        _siteKey = siteKey ?? "";
        _siteCache = siteCache;
        _onTelemetryChanged = onTelemetryChanged;
        _log = log;
        _uncompressedBaselineMBps = uncompressedBaselineMBps is > 0.001 ? uncompressedBaselineMBps : null;
        _uncompressedBaselineFilesPerSec = uncompressedBaselineFilesPerSec is > 0.01 ? uncompressedBaselineFilesPerSec : null;
        _uncompressedBaselineBucket = uncompressedBaselineBucket;
        _uncompressedBaselineWorkers = uncompressedBaselineWorkers is > 0 ? uncompressedBaselineWorkers : null;
        _defaultBucket = defaultBucket;
        _steadyLastBucket = defaultBucket;
        _steadyLastWorkers = Math.Max(1, uncompressedBaselineWorkers ?? 1);
        _cpuUsagePercentProvider = cpuUsagePercentProvider;
        _currentStatus = initialDecision.AttemptCompression
            ? TransferCompressionStatus.NegotiatedActive
            : initialDecision.Status;
        _currentReason = initialDecision.Reason;

        TransferCompressionTelemetry initSnap;
        lock (_sync)
        {
            initSnap = BuildTelemetrySnapshotUnlocked(incrementSequence: true);
        }
        _onTelemetryChanged?.Invoke(initSnap);
    }

    public bool IsInitialCompressionAttemptEnabled => _initialDecision.AttemptCompression;

    public bool ShouldUseCompressionForNewConnection()
    {
        lock (_sync)
        {
            return _initialDecision.AttemptCompression && !_runtimeDisabledForFutureConnections && _fallbackCount == 0;
        }
    }

    public bool IsTransitioningCompression
    {
        get
        {
            lock (_sync)
            {
                return _runtimeDisabledForFutureConnections && _activeCompressedWorkerIds.Count > 0;
            }
        }
    }

    public int ActiveCompressedWorkers { get { lock (_sync) return _activeCompressedWorkerIds.Count; } }

    public CompressionLearningState LearningState
    {
        get
        {
            lock (_sync) return ComputeLearningStateUnlocked();
        }
    }

    public bool HasAnyCompressionApplied
    {
        get
        {
            lock (_sync) return _compressedObservations > 0;
        }
    }

    public int DisableDecisionCount { get { lock (_sync) return _disableDecisionCount; } }
    public int AppliedStandardSwitchCount { get { lock (_sync) return _appliedStandardSwitchCount; } }
    public int RuntimeSwitchCount => DisableDecisionCount;
    public int FallbackCount { get { lock (_sync) return _fallbackCount; } }
    public int ConsecutiveDegradationCount { get { lock (_sync) return _consecutiveDegradations; } }

    private CompressionLearningState ComputeLearningStateUnlocked()
    {
        if (_compressedObservations > 0 && (_uncompressedObservations > 0 || _fallbackCount > 0 || _appliedStandardSwitchCount > 0))
            return CompressionLearningState.Mixed;
        if (_compressedObservations > 0)
            return CompressionLearningState.PureCompressed;
        return CompressionLearningState.PureUncompressed;
    }

    private TransferCompressionTelemetry BuildTelemetrySnapshotUnlocked(bool incrementSequence)
    {
        long seq = incrementSequence ? ++_telemetrySequence : _telemetrySequence;
        bool applied = _compressedObservations > 0 && !string.Equals(_activeAlgorithm, "none", StringComparison.OrdinalIgnoreCase);
        string acc = _hasWireByteMeasurement
            ? "MeasuredWireAndPlaintextBytes (実測圧縮通信量・元データ量)"
            : "NegotiationStatusOnly (元データ量基準・圧縮後通信量はライブラリ非公開)";
        return new TransferCompressionTelemetry(
            SettingEnabled: _initialDecision.SettingEnabled,
            CompressionApplied: applied,
            Status: _currentStatus,
            Algorithm: applied ? _activeAlgorithm : "none",
            Reason: _currentReason,
            FallbackCount: _fallbackCount,
            MeasurementAccuracy: acc,
            MeasuredOriginalBytes: _hasWireByteMeasurement ? _measuredOriginalBytes : null,
            MeasuredCompressedWireBytes: _hasWireByteMeasurement ? _measuredCompressedWireBytes : null,
            RuntimeSwitchCount: _disableDecisionCount,
            LearningState: ComputeLearningStateUnlocked(),
            SequenceNumber: seq,
            DisableDecisionCount: _disableDecisionCount,
            AppliedStandardSwitchCount: _appliedStandardSwitchCount);
    }

    public TransferCompressionTelemetry BuildTelemetrySnapshot()
    {
        lock (_sync) return BuildTelemetrySnapshotUnlocked(incrementSequence: false);
    }

    public void MarkWorkerExited(int workerId)
    {
        lock (_sync)
        {
            _activeCompressedWorkerIds.Remove(workerId);
        }
    }

    public void ObserveSftpConnectionNegotiated(bool compressionWasRequested, bool isCompressionActive, string algorithm, int workerId = -1)
    {
        TransferCompressionTelemetry snap;
        string? emitMsg = null;
        lock (_sync)
        {
            string normAlg = string.IsNullOrWhiteSpace(algorithm) ? "none" : algorithm.Trim();
            if (workerId >= 0)
            {
                if (isCompressionActive && !string.Equals(normAlg, "none", StringComparison.OrdinalIgnoreCase))
                    _activeCompressedWorkerIds.Add(workerId);
                else
                    _activeCompressedWorkerIds.Remove(workerId);
            }

            if (!compressionWasRequested)
            {
                _uncompressedObservations++;
                snap = BuildTelemetrySnapshotUnlocked(incrementSequence: true);
            }
            else
            {
                _siteCache?.RecordNegotiatedSuccess(_siteKey, _encryption, normAlg);
                if (isCompressionActive && !string.Equals(normAlg, "none", StringComparison.OrdinalIgnoreCase))
                {
                    _compressedObservations++;
                    _activeAlgorithm = normAlg;
                    _currentStatus = TransferCompressionStatus.NegotiatedActive;
                    _currentReason = "SFTP 透過圧縮成立";
                    if (!_activeLogEmitted)
                    {
                        _activeLogEmitted = true;
                        emitMsg = $"[⚡ Auto-Compression 有効] SFTP 透過圧縮 ({normAlg}) を適用して通信量を削減します（保存ファイル内容の変更なし）。";
                    }
                }
                else
                {
                    _uncompressedObservations++;
                    if (_compressedObservations == 0)
                    {
                        _activeAlgorithm = "none";
                        _currentStatus = _runtimeDisabledForFutureConnections
                            ? TransferCompressionStatus.DisabledByPerformanceGuard
                            : (_fallbackCount > 0 ? TransferCompressionStatus.FallbackToStandard : TransferCompressionStatus.ServerUnsupported);
                        if (_currentStatus == TransferCompressionStatus.ServerUnsupported)
                        {
                            _currentReason = "サーバー非対応 (none)";
                        }
                    }
                }
                snap = BuildTelemetrySnapshotUnlocked(incrementSequence: true);
            }
        }
        _onTelemetryChanged?.Invoke(snap);
        if (emitMsg != null) _log?.Invoke(emitMsg);
    }

    public void ObserveSftpConnectionNegotiated(bool isCompressionActive, string algorithm)
        => ObserveSftpConnectionNegotiated(compressionWasRequested: _initialDecision.AttemptCompression, isCompressionActive, algorithm);

    public void ObserveWebDavDownloadTransfer(
        string contentEncoding,
        long wireBytes,
        long plaintextBytes,
        bool compressionWasRequested = true)
    {
        TransferCompressionTelemetry snap;
        string? emitMsg = null;
        lock (_sync)
        {
            bool isCompressed = compressionWasRequested &&
                                !string.IsNullOrWhiteSpace(contentEncoding) &&
                                !string.Equals(contentEncoding, "none", StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(contentEncoding, "identity", StringComparison.OrdinalIgnoreCase);

            if (compressionWasRequested && wireBytes > 0 && plaintextBytes > 0)
            {
                _hasWireByteMeasurement = true;
                _measuredCompressedWireBytes += wireBytes;
                _measuredOriginalBytes += plaintextBytes;
            }

            if (isCompressed)
            {
                string alg = $"http-{contentEncoding.Trim().ToLowerInvariant()}";
                _compressedObservations++;
                _activeAlgorithm = alg;
                if (!_runtimeDisabledForFutureConnections)
                {
                    _currentStatus = TransferCompressionStatus.NegotiatedActive;
                    _currentReason = "WebDAV HTTP 透過圧縮展開成立";
                }
                _siteCache?.RecordNegotiatedSuccess(_siteKey, _encryption, alg);
                if (!_activeLogEmitted)
                {
                    _activeLogEmitted = true;
                    emitMsg = $"[⚡ Auto-Compression 有効] WebDAV ダウンロードで HTTP 透過圧縮 ({alg}) を適用しました（保存ファイル内容の変更なし）。";
                }
            }
            else
            {
                _uncompressedObservations++;
                if (compressionWasRequested && _compressedObservations == 0 && !_runtimeDisabledForFutureConnections)
                {
                    _activeAlgorithm = "none";
                    _currentStatus = TransferCompressionStatus.ServerUnsupported;
                    _currentReason = "WebDAV サーバー非圧縮応答";
                }
            }
            snap = BuildTelemetrySnapshotUnlocked(incrementSequence: true);
        }
        _onTelemetryChanged?.Invoke(snap);
        if (emitMsg != null) _log?.Invoke(emitMsg);
    }

    public void RecordFallback(string reason, int workerId = -1)
    {
        TransferCompressionTelemetry snap;
        lock (_sync)
        {
            if (workerId >= 0) _activeCompressedWorkerIds.Remove(workerId);
            _fallbackCount++;
            _uncompressedObservations++;
            _runtimeDisabledForFutureConnections = true;
            _consecutiveDegradations = 0;
            _currentStatus = TransferCompressionStatus.FallbackToStandard;
            _currentReason = string.IsNullOrWhiteSpace(reason) ? "圧縮ネゴシエーション失敗" : reason.Trim();
            _siteCache?.RecordCompressionFallback(_siteKey, _encryption, _currentReason);
            snap = BuildTelemetrySnapshotUnlocked(incrementSequence: true);
        }
        _onTelemetryChanged?.Invoke(snap);
    }

    public void RecordAppliedStandardSwitch(int workerId = -1)
    {
        TransferCompressionTelemetry snap;
        lock (_sync)
        {
            if (workerId >= 0) _activeCompressedWorkerIds.Remove(workerId);
            _appliedStandardSwitchCount++;
            snap = BuildTelemetrySnapshotUnlocked(incrementSequence: true);
        }
        _onTelemetryChanged?.Invoke(snap);
    }

    private double SampleProcessCpuPercentUnlocked(double elapsedSeconds)
    {
        if (_cpuUsagePercentProvider != null)
        {
            return Math.Clamp(_cpuUsagePercentProvider(), 0.0, 100.0);
        }
        try
        {
            TimeSpan cpuNow = Process.GetCurrentProcess().TotalProcessorTime;
            if (!_cpuInitialized)
            {
                _cpuInitialized = true;
                _lastProcCpuTime = cpuNow;
                _lastCpuSampleElapsedSec = elapsedSeconds;
                return 0.0;
            }
            double dt = elapsedSeconds - _lastCpuSampleElapsedSec;
            if (dt < 1.0) return 0.0;
            double cpuDeltaSec = Math.Max(0.0, (cpuNow - _lastProcCpuTime).TotalSeconds);
            _lastProcCpuTime = cpuNow;
            _lastCpuSampleElapsedSec = elapsedSeconds;
            int cores = Math.Max(1, Environment.ProcessorCount);
            return Math.Clamp((cpuDeltaSec / (dt * cores)) * 100.0, 0.0, 100.0);
        }
        catch
        {
            return 0.0;
        }
    }

    public bool EvaluateMeasuredPerformance(
        double elapsedSeconds,
        double measuredWindowMBps,
        AutoTurboPhaseState turboPhaseState,
        out string? switchReason,
        FileSizeBucket? currentBucket = null,
        int? currentWorkers = null,
        bool windowWasSustained = true,
        bool parallelAdjustmentOccurred = false,
        bool safetyThrottleOrCooldownActive = false,
        double measuredWindowFilesPerSec = 0.0,
        double windowDurationSec = 5.0)
    {
        switchReason = null;
        TransferCompressionTelemetry? updatedSnap = null;

        lock (_sync)
        {
            if (!windowWasSustained || parallelAdjustmentOccurred || safetyThrottleOrCooldownActive ||
                turboPhaseState is not (AutoTurboPhaseState.Optimized or AutoTurboPhaseState.Manual))
            {
                _consecutiveDegradations = 0;
                return false;
            }

            FileSizeBucket evalBucket = currentBucket ?? _defaultBucket;
            int evalWorkers = Math.Max(1, currentWorkers ?? _uncompressedBaselineWorkers ?? 1);

            if (windowDurationSec > 0.1 && (measuredWindowMBps > 0.001 || measuredWindowFilesPerSec > 0.01))
            {
                if (_steadyWindowSamples > 0 && (_steadyLastBucket != evalBucket || !SiteCompressionCapabilityCache.AreWorkersComparable(_steadyLastWorkers, evalWorkers)))
                {
                    _steadyWindowSamples = 0;
                    _steadyWeightedMBpsSum = 0;
                    _steadyWeightedFpsSum = 0;
                    _steadyTotalWeightSec = 0;
                }
                _steadyWindowSamples++;
                _steadyWeightedMBpsSum += measuredWindowMBps * windowDurationSec;
                _steadyWeightedFpsSum += measuredWindowFilesPerSec * windowDurationSec;
                _steadyTotalWeightSec += windowDurationSec;
                _steadyLastBucket = evalBucket;
                _steadyLastWorkers = evalWorkers;
            }

            if (!_initialDecision.AttemptCompression || _runtimeDisabledForFutureConnections || _compressedObservations == 0)
            {
                _consecutiveDegradations = 0;
                return false;
            }

            if ((_lastEvaluatedBucket.HasValue && _lastEvaluatedBucket.Value != evalBucket) ||
                (_lastEvaluatedWorkers.HasValue && !SiteCompressionCapabilityCache.AreWorkersComparable(_lastEvaluatedWorkers.Value, evalWorkers)))
            {
                _consecutiveDegradations = 0;
            }
            _lastEvaluatedBucket = evalBucket;
            _lastEvaluatedWorkers = evalWorkers;

            double cpuPct = SampleProcessCpuPercentUnlocked(elapsedSeconds);
            string? reasonCandidate = null;

            bool baselineComparable =
                _uncompressedBaselineMBps.HasValue &&
                (!_uncompressedBaselineBucket.HasValue || _uncompressedBaselineBucket.Value == evalBucket) &&
                (!_uncompressedBaselineWorkers.HasValue || !currentWorkers.HasValue ||
                 SiteCompressionCapabilityCache.AreWorkersComparable(_uncompressedBaselineWorkers.Value, currentWorkers.Value));

            if (baselineComparable)
            {
                if (evalBucket == FileSizeBucket.Small && _uncompressedBaselineFilesPerSec is > 0.1 && measuredWindowFilesPerSec > 0.05)
                {
                    if (measuredWindowFilesPerSec < _uncompressedBaselineFilesPerSec.Value * 0.85)
                    {
                        reasonCandidate = $"非圧縮実績比で処理速度低下 (圧縮 {measuredWindowFilesPerSec:0.0} files/s < 通常 {_uncompressedBaselineFilesPerSec.Value:0.0} files/s)";
                    }
                }
                else if (measuredWindowMBps > 0.01 && measuredWindowMBps < _uncompressedBaselineMBps!.Value * 0.85)
                {
                    reasonCandidate = $"非圧縮実績比で速度低下 (圧縮 {measuredWindowMBps:0.00} MB/s < 通常 {_uncompressedBaselineMBps.Value:0.00} MB/s)";
                }
            }

            if (reasonCandidate == null && cpuPct >= 85.0)
            {
                reasonCandidate = $"高 CPU 負荷 ({cpuPct:0.0}%) のため通常転送へ切替";
            }
            else if (reasonCandidate == null && _hasWireByteMeasurement && _measuredOriginalBytes >= 1024L * 1024L &&
                     _measuredCompressedWireBytes >= (long)(_measuredOriginalBytes * 0.95))
            {
                reasonCandidate = "実測圧縮削減率が 5% 未満のため通常転送へ切替";
            }

            if (reasonCandidate == null)
            {
                _consecutiveDegradations = 0;
                return false;
            }

            _consecutiveDegradations++;
            if (_consecutiveDegradations < 2)
            {
                return false;
            }

            _consecutiveDegradations = 0;
            _runtimeDisabledForFutureConnections = true;
            _disableDecisionCount++;
            _currentStatus = TransferCompressionStatus.DisabledByPerformanceGuard;
            _currentReason = reasonCandidate;
            _siteCache?.RecordPerformanceDegradation(_siteKey, _encryption, _direction, evalBucket, reasonCandidate);
            switchReason = reasonCandidate;
            updatedSnap = BuildTelemetrySnapshotUnlocked(incrementSequence: true);
        }

        if (updatedSnap != null) _onTelemetryChanged?.Invoke(updatedSnap);
        if (switchReason != null) _log?.Invoke($"[Auto-Compression 実測自動解除] {switchReason}（次ファイル境界から通常転送へ順次移行します）。");
        return switchReason != null;
    }

    public void RecordFinalThroughputForLearning(
        FileSizeBucket fallbackBucket,
        double fallbackMBps,
        double fallbackFilesPerSec = 0.0,
        int fallbackWorkers = 1)
    {
        if (_siteCache == null) return;
        CompressionLearningState state;
        FileSizeBucket learnBucket;
        int learnWorkers;
        double learnMBps;
        double learnFps;

        lock (_sync)
        {
            state = ComputeLearningStateUnlocked();
            if (state == CompressionLearningState.Mixed) return;

            if (_steadyWindowSamples > 0 && _steadyTotalWeightSec > 0.1)
            {
                learnBucket = _steadyLastBucket;
                learnWorkers = _steadyLastWorkers;
                learnMBps = _steadyWeightedMBpsSum / _steadyTotalWeightSec;
                learnFps = _steadyWeightedFpsSum / _steadyTotalWeightSec;
            }
            else
            {
                learnBucket = fallbackBucket;
                learnWorkers = Math.Max(1, fallbackWorkers);
                learnMBps = fallbackMBps;
                learnFps = fallbackFilesPerSec;
            }
        }

        if (learnMBps <= 0.001 && learnFps <= 0.01) return;
        bool compressed = state == CompressionLearningState.PureCompressed;
        _siteCache.RecordMeasuredThroughput(_siteKey, _encryption, _direction, learnBucket, compressed, learnMBps, learnFps, learnWorkers);
    }
}

/// <summary>
/// v1.7.0〜v1.7.3 Auto-Compression 自動判定エンジン。
/// </summary>
public static class TransferCompressionPolicy
{
    public const long MinCompressibleBatchBytes = 16L * 1024;
    public const double MinCompressibleRatio = 0.30;
    public const int MaxFullScanJobCount = 4000;

    private static readonly HashSet<string> CompressibleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm", ".xhtml", ".css", ".scss", ".sass", ".less",
        ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx", ".map",
        ".php", ".phtml", ".py", ".rb", ".pl", ".cgi", ".cs", ".vb", ".fs",
        ".java", ".kt", ".go", ".rs", ".c", ".h", ".cpp", ".hpp", ".swift",
        ".json", ".jsonl", ".xml", ".xsd", ".xsl", ".svg", ".rss", ".atom",
        ".txt", ".md", ".markdown", ".csv", ".tsv", ".sql", ".log",
        ".yml", ".yaml", ".toml", ".ini", ".cfg", ".conf", ".env", ".htaccess",
        ".sh", ".bash", ".ps1", ".bat", ".cmd", ".dockerfile", ".gitignore", ".rtf", ".ics", ".vcf"
    };

    private static readonly HashSet<string> AlreadyCompressedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".gz", ".gzip", ".tgz", ".bz2", ".xz", ".7z", ".rar", ".zst", ".lz4", ".br", ".cab", ".iso",
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".avif", ".heic", ".heif", ".jxl", ".ico",
        ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".avi", ".wmv", ".flv", ".mpeg", ".mpg",
        ".mp3", ".aac", ".m4a", ".ogg", ".opus", ".flac", ".wma",
        ".woff", ".woff2", ".eot",
        ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".epub", ".apk", ".ipa", ".jar", ".war", ".nupkg", ".whl",
        ".pdf", ".dmg", ".deb", ".rpm", ".msi", ".exe", ".dll"
    };

    public static bool IsLikelyCompressiblePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string name = Path.GetFileName(path.Trim());
        if (string.IsNullOrEmpty(name)) return false;
        if (name.Equals(".htaccess", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Makefile", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("README", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("LICENSE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        string ext = Path.GetExtension(name);
        if (string.IsNullOrEmpty(ext)) return false;
        return CompressibleExtensions.Contains(ext);
    }

    public static bool IsLikelyAlreadyCompressedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path.Trim());
        return !string.IsNullOrEmpty(ext) && AlreadyCompressedExtensions.Contains(ext);
    }

    public static TransferCompressionDecision EvaluateBatchCompression(
        bool enableAutoCompression,
        EncryptionOption encryption,
        string direction,
        IReadOnlyList<TransferJob> jobs,
        SiteCompressionCapabilityCache? cache = null,
        string? siteKey = null,
        int? targetWorkers = null)
    {
        if (!enableAutoCompression)
        {
            return new TransferCompressionDecision(
                SettingEnabled: false,
                AttemptCompression: false,
                Status: TransferCompressionStatus.Disabled,
                RequestedAlgorithm: "none",
                Reason: "Auto-Compression OFF",
                CompressibleByteRatio: 0,
                TotalEvaluatedBytes: 0);
        }

        string requestedAlg;
        if (encryption.IsSftp())
        {
            requestedAlg = "zlib@openssh.com";
        }
        else if (encryption.IsWebDav())
        {
            bool isDownloadOnly = string.Equals(direction, "Download", StringComparison.OrdinalIgnoreCase)
                               || string.Equals(direction, "Backup", StringComparison.OrdinalIgnoreCase);
            if (!isDownloadOnly)
            {
                return new TransferCompressionDecision(
                    SettingEnabled: true,
                    AttemptCompression: false,
                    Status: TransferCompressionStatus.ProtocolUnsupported,
                    RequestedAlgorithm: "none",
                    Reason: "WebDAV アップロードは保存内容保護のため通常転送",
                    CompressibleByteRatio: 0,
                    TotalEvaluatedBytes: 0);
            }
            requestedAlg = "http-gzip/deflate";
        }
        else if (encryption.IsS3())
        {
            return new TransferCompressionDecision(
                SettingEnabled: true,
                AttemptCompression: false,
                Status: TransferCompressionStatus.ProtocolUnsupported,
                RequestedAlgorithm: "none",
                Reason: "Amazon S3 はオブジェクト表現保護のため通常転送",
                CompressibleByteRatio: 0,
                TotalEvaluatedBytes: 0);
        }
        else
        {
            return new TransferCompressionDecision(
                SettingEnabled: true,
                AttemptCompression: false,
                Status: TransferCompressionStatus.ProtocolUnsupported,
                RequestedAlgorithm: "none",
                Reason: "FTP/FTPS ライブラリ MODE Z 未対応のため通常転送",
                CompressibleByteRatio: 0,
                TotalEvaluatedBytes: 0);
        }

        if (jobs == null || jobs.Count == 0)
        {
            return new TransferCompressionDecision(
                SettingEnabled: true,
                AttemptCompression: false,
                Status: TransferCompressionStatus.StandardTransferIncompressible,
                RequestedAlgorithm: "none",
                Reason: "対象ファイルなし",
                CompressibleByteRatio: 0,
                TotalEvaluatedBytes: 0);
        }

        long totalKnownBytes = 0;
        long compressibleKnownBytes = 0;
        long incompressibleKnownBytes = 0;
        int sampledCount = 0;
        int compressibleCount = 0;
        int incompressibleCount = 0;

        int totalJobs = jobs.Count;
        int sampleSlots = Math.Min(totalJobs, MaxFullScanJobCount);
        double stride = totalJobs <= MaxFullScanJobCount ? 1.0 : (double)totalJobs / sampleSlots;

        for (int s = 0; s < sampleSlots; s++)
        {
            int idx = totalJobs <= MaxFullScanJobCount ? s : Math.Min(totalJobs - 1, (int)(s * stride));
            var j = jobs[idx];
            if (j == null) continue;
            sampledCount++;
            string path = !string.IsNullOrWhiteSpace(j.RemotePath) ? j.RemotePath : j.LocalPath;
            long sz = Math.Max(0, j.Size);
            totalKnownBytes += sz;
            if (IsLikelyCompressiblePath(path))
            {
                compressibleCount++;
                compressibleKnownBytes += sz;
            }
            else if (IsLikelyAlreadyCompressedPath(path))
            {
                incompressibleCount++;
                incompressibleKnownBytes += sz;
            }
        }

        FileSizeBucket estBucket = sampledCount > 0 && totalKnownBytes > 0
            ? TransferPerformanceMonitor.ClassifyFileSize(totalKnownBytes / sampledCount)
            : FileSizeBucket.Small;

        if (cache != null && cache.ShouldAvoidCompression(siteKey, encryption, out string? cachedReason, direction, estBucket, targetWorkers))
        {
            return new TransferCompressionDecision(
                SettingEnabled: true,
                AttemptCompression: false,
                Status: TransferCompressionStatus.ServerUnsupported,
                RequestedAlgorithm: "none",
                Reason: cachedReason ?? "サーバー非対応キャッシュ",
                CompressibleByteRatio: 0,
                TotalEvaluatedBytes: totalKnownBytes);
        }

        double ratio;
        bool shouldCompress;
        if (totalKnownBytes > 0)
        {
            ratio = (double)compressibleKnownBytes / totalKnownBytes;
            shouldCompress = totalKnownBytes >= MinCompressibleBatchBytes &&
                             ratio >= MinCompressibleRatio &&
                             incompressibleKnownBytes < (long)(totalKnownBytes * 0.70);
        }
        else
        {
            ratio = sampledCount > 0 ? (double)compressibleCount / sampledCount : 0;
            shouldCompress = sampledCount > 0 && ratio >= 0.40 && incompressibleCount < (int)(sampledCount * 0.65);
        }

        if (!shouldCompress)
        {
            return new TransferCompressionDecision(
                SettingEnabled: true,
                AttemptCompression: false,
                Status: TransferCompressionStatus.StandardTransferIncompressible,
                RequestedAlgorithm: "none",
                Reason: totalKnownBytes > 0 && totalKnownBytes < MinCompressibleBatchBytes
                    ? "小容量バッチのため通常転送を優先"
                    : $"圧縮対象比率 {ratio * 100.0:0.0}%（圧縮済みデータ中心のため通常転送）",
                CompressibleByteRatio: ratio,
                TotalEvaluatedBytes: totalKnownBytes);
        }

        return new TransferCompressionDecision(
            SettingEnabled: true,
            AttemptCompression: true,
            Status: TransferCompressionStatus.NegotiatedActive,
            RequestedAlgorithm: requestedAlg,
            Reason: $"テキスト・コード系データ比率 {ratio * 100.0:0.0}%（{requestedAlg} 優先ネゴシエーション）",
            CompressibleByteRatio: ratio,
            TotalEvaluatedBytes: totalKnownBytes);
    }
}
