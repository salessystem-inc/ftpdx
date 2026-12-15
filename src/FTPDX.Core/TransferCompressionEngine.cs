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
/// P2-02 (v1.7.1): 転送全体の実圧縮状態分類。
/// 圧縮ワーカーと非圧縮ワーカーが混在した転送 (Mixed) は性能学習キャッシュへの汚染を防ぐため学習対象から除外する。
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
    CompressionLearningState LearningState = CompressionLearningState.PureUncompressed)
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
        if (CompressionApplied && !string.IsNullOrWhiteSpace(Algorithm) && !string.Equals(Algorithm, "none", StringComparison.OrdinalIgnoreCase))
        {
            if (MeasuredSavingsPercent is { } sav && MeasuredOriginalBytes is > 0 && MeasuredCompressedWireBytes is >= 0)
            {
                string sign = sav >= 0 ? "-" : "+";
                return $"有効 ({Algorithm} / 実測通信量 {sign}{Math.Abs(sav):0.0}% / {ThemePalette.FormatBytes(MeasuredCompressedWireBytes.Value)} / 元 {ThemePalette.FormatBytes(MeasuredOriginalBytes.Value)})";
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
            TransferCompressionStatus.DisabledByPerformanceGuard => $"通常転送 (実測性能自動解除: {Reason})",
            _ => "通常転送"
        };
    }

    public object ToJsonObject() => new
    {
        settingEnabled = SettingEnabled,
        compressionApplied = CompressionApplied,
        status = Status.ToString(),
        algorithm = Algorithm,
        reason = Reason,
        fallbackCount = FallbackCount,
        runtimeSwitchCount = RuntimeSwitchCount,
        learningState = LearningState.ToString(),
        measurementAccuracy = MeasurementAccuracy,
        measuredOriginalBytes = MeasuredOriginalBytes,
        measuredCompressedWireBytes = MeasuredCompressedWireBytes,
        measuredSavingsPercent = MeasuredSavingsPercent.HasValue ? Math.Round(MeasuredSavingsPercent.Value, 2) : (double?)null
    };
}

/// <summary>
/// v1.7.0 / v1.7.1: ローカル専用のサイト別圧縮対応・実測性能比較キャッシュ（認証情報一切非保持・TTL 60分）。
/// ・サーバー更新やネットワーク変化を考慮し、永久固定せず有効期限 (60分) で再評価可能にする。
/// ・P2-02: 圧縮対応が実際に確認済みのサイトか (IsConfirmedCompressionSupported) を厳密管理する。
/// ・P2-04: 圧縮時 vs 非圧縮時の実測スループット比較を方向・サイズ区分別に記憶し、圧縮で遅くなる環境を自動回避する。
/// </summary>
public sealed class SiteCompressionCapabilityCache
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(60);

    private sealed record CachedCapability(
        bool AvoidCompression,
        bool ConfirmedSupported,
        string? LastAlgorithm,
        string Reason,
        DateTime RecordedAtUtc);

    private sealed record ThroughputComparisonEntry(
        double? CompressedMBps,
        double? UncompressedMBps,
        DateTime UpdatedAtUtc);

    private readonly ConcurrentDictionary<string, CachedCapability> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ThroughputComparisonEntry> _throughputByCondition = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl;
    private readonly Func<DateTime> _utcNowProvider;

    public SiteCompressionCapabilityCache(TimeSpan? ttl = null, Func<DateTime>? utcNowProvider = null)
    {
        _ttl = ttl is { } t && t > TimeSpan.Zero ? t : DefaultTtl;
        _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    private static string BuildKey(string siteKey, EncryptionOption protocol)
        => $"{siteKey.Trim()}|{protocol}";

    private static string BuildPerfKey(string siteKey, EncryptionOption protocol, string direction, FileSizeBucket bucket)
        => $"{siteKey.Trim()}|{protocol}|{direction}|{bucket}";

    public bool IsConfirmedCompressionSupported(string? siteKey, EncryptionOption protocol)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return false;
        string key = BuildKey(siteKey, protocol);
        if (!_entries.TryGetValue(key, out var found)) return false;
        if (_utcNowProvider() - found.RecordedAtUtc > _ttl)
        {
            _entries.TryRemove(key, out _);
            return false;
        }
        return found.ConfirmedSupported && !found.AvoidCompression;
    }

    public bool ShouldAvoidCompression(
        string? siteKey,
        EncryptionOption protocol,
        out string? reason,
        string? direction = null,
        FileSizeBucket? bucket = null)
    {
        reason = null;
        if (string.IsNullOrWhiteSpace(siteKey)) return false;
        string key = BuildKey(siteKey, protocol);
        if (_entries.TryGetValue(key, out var found))
        {
            if (_utcNowProvider() - found.RecordedAtUtc > _ttl)
            {
                _entries.TryRemove(key, out _);
            }
            else if (found.AvoidCompression)
            {
                reason = found.Reason;
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(direction) && bucket.HasValue)
        {
            string pKey = BuildPerfKey(siteKey, protocol, direction, bucket.Value);
            if (_throughputByCondition.TryGetValue(pKey, out var perf))
            {
                if (_utcNowProvider() - perf.UpdatedAtUtc > _ttl)
                {
                    _throughputByCondition.TryRemove(pKey, out _);
                }
                else if (perf.CompressedMBps is > 0.05 && perf.UncompressedMBps is > 0.05 &&
                         perf.CompressedMBps.Value < perf.UncompressedMBps.Value * 0.90)
                {
                    reason = $"実測学習により通常転送が高速 (圧縮 {perf.CompressedMBps.Value:0.00} MB/s < 通常 {perf.UncompressedMBps.Value:0.00} MB/s)";
                    return true;
                }
            }
        }
        return false;
    }

    public void RecordNegotiatedSuccess(string? siteKey, EncryptionOption protocol, string algorithm)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return;
        bool active = !string.IsNullOrWhiteSpace(algorithm) && !string.Equals(algorithm, "none", StringComparison.OrdinalIgnoreCase);
        _entries[BuildKey(siteKey, protocol)] = new CachedCapability(
            AvoidCompression: !active,
            ConfirmedSupported: active,
            LastAlgorithm: active ? algorithm : "none",
            Reason: active ? $"ネゴシエーション成立 ({algorithm})" : "サーバー非対応 (none)",
            RecordedAtUtc: _utcNowProvider());
    }

    public void RecordCompressionFallback(string? siteKey, EncryptionOption protocol, string reason)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return;
        _entries[BuildKey(siteKey, protocol)] = new CachedCapability(
            AvoidCompression: true,
            ConfirmedSupported: false,
            LastAlgorithm: "none",
            Reason: string.IsNullOrWhiteSpace(reason) ? "圧縮接続フォールバック" : reason.Trim(),
            RecordedAtUtc: _utcNowProvider());
    }

    public void RecordPerformanceDegradation(string? siteKey, EncryptionOption protocol, string reason)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return;
        _entries[BuildKey(siteKey, protocol)] = new CachedCapability(
            AvoidCompression: true,
            ConfirmedSupported: true,
            LastAlgorithm: "none",
            Reason: string.IsNullOrWhiteSpace(reason) ? "実測性能低下により通常転送優先" : reason.Trim(),
            RecordedAtUtc: _utcNowProvider());
    }

    public void RecordMeasuredThroughput(
        string? siteKey,
        EncryptionOption protocol,
        string direction,
        FileSizeBucket bucket,
        bool compressionActive,
        double measuredMBps)
    {
        if (string.IsNullOrWhiteSpace(siteKey) || measuredMBps <= 0.001) return;
        string pKey = BuildPerfKey(siteKey, protocol, direction, bucket);
        DateTime now = _utcNowProvider();
        _throughputByCondition.AddOrUpdate(
            pKey,
            _ => new ThroughputComparisonEntry(
                CompressedMBps: compressionActive ? measuredMBps : null,
                UncompressedMBps: compressionActive ? null : measuredMBps,
                UpdatedAtUtc: now),
            (_, prev) =>
            {
                if (now - prev.UpdatedAtUtc > _ttl)
                {
                    return new ThroughputComparisonEntry(
                        CompressedMBps: compressionActive ? measuredMBps : null,
                        UncompressedMBps: compressionActive ? null : measuredMBps,
                        UpdatedAtUtc: now);
                }
                return compressionActive
                    ? prev with { CompressedMBps = prev.CompressedMBps.HasValue ? (prev.CompressedMBps.Value * 0.5 + measuredMBps * 0.5) : measuredMBps, UpdatedAtUtc = now }
                    : prev with { UncompressedMBps = prev.UncompressedMBps.HasValue ? (prev.UncompressedMBps.Value * 0.5 + measuredMBps * 0.5) : measuredMBps, UpdatedAtUtc = now };
            });
    }

    public void Clear(string? siteKey = null)
    {
        if (string.IsNullOrWhiteSpace(siteKey))
        {
            _entries.Clear();
            _throughputByCondition.Clear();
        }
        else
        {
            string prefix = siteKey.Trim() + "|";
            foreach (var k in _entries.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                _entries.TryRemove(k, out _);
            foreach (var k in _throughputByCondition.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                _throughputByCondition.TryRemove(k, out _);
        }
    }
}

/// <summary>
/// P2-01, P2-02, P2-03, P2-04 (v1.7.1):
/// 初回接続・再接続・WebDAV レスポンス観測・実測速度/CPU 負荷による動的解除・純粋/混在学習状態分類を
/// 単一のロック下で一元管理するランタイム圧縮トラッカー。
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

    private int _compressedObservations;
    private int _uncompressedObservations;
    private int _fallbackCount;
    private int _runtimeSwitchCount;
    private bool _runtimeDisabledForFutureConnections;
    private string _activeAlgorithm = "none";
    private string _currentReason;
    private TransferCompressionStatus _currentStatus;
    private long _measuredOriginalBytes;
    private long _measuredCompressedWireBytes;
    private bool _hasWireByteMeasurement;
    private int _consecutiveDegradedWindows;
    private bool _activeLogEmitted;

    // CPU 計測用（プロセス総 CPU 時間差分）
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
        Func<double>? cpuUsagePercentProvider = null)
    {
        _initialDecision = initialDecision;
        _encryption = encryption;
        _direction = direction ?? "";
        _siteKey = siteKey ?? "";
        _siteCache = siteCache;
        _onTelemetryChanged = onTelemetryChanged;
        _log = log;
        _uncompressedBaselineMBps = uncompressedBaselineMBps is > 0.05 ? uncompressedBaselineMBps : null;
        _cpuUsagePercentProvider = cpuUsagePercentProvider;
        _currentStatus = initialDecision.AttemptCompression
            ? TransferCompressionStatus.NegotiatedActive
            : initialDecision.Status;
        _currentReason = initialDecision.Reason;

        _onTelemetryChanged?.Invoke(BuildTelemetrySnapshot());
    }

    public bool IsInitialCompressionAttemptEnabled => _initialDecision.AttemptCompression;

    public bool ShouldUseCompressionForNewConnection()
    {
        lock (_sync)
        {
            return _initialDecision.AttemptCompression && !_runtimeDisabledForFutureConnections && _fallbackCount == 0;
        }
    }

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

    public int RuntimeSwitchCount { get { lock (_sync) return _runtimeSwitchCount; } }
    public int FallbackCount { get { lock (_sync) return _fallbackCount; } }

    private CompressionLearningState ComputeLearningStateUnlocked()
    {
        if (_compressedObservations > 0 && (_uncompressedObservations > 0 || _fallbackCount > 0 || _runtimeSwitchCount > 0))
            return CompressionLearningState.Mixed;
        if (_compressedObservations > 0)
            return CompressionLearningState.PureCompressed;
        return CompressionLearningState.PureUncompressed;
    }

    public TransferCompressionTelemetry BuildTelemetrySnapshot()
    {
        lock (_sync)
        {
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
                RuntimeSwitchCount: _runtimeSwitchCount,
                LearningState: ComputeLearningStateUnlocked());
        }
    }

    /// <summary>
    /// P2-03 (v1.7.1): 初回接続・再接続の両方から共通呼び出しし、SFTP 接続の実合意アルゴリズムを正確に記録する。
    /// </summary>
    public void ObserveSftpConnectionNegotiated(bool isCompressionActive, string algorithm)
    {
        if (!_initialDecision.AttemptCompression) return;
        TransferCompressionTelemetry snap;
        string? emitMsg = null;
        lock (_sync)
        {
            string normAlg = string.IsNullOrWhiteSpace(algorithm) ? "none" : algorithm.Trim();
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
            snap = BuildTelemetrySnapshot();
        }
        _onTelemetryChanged?.Invoke(snap);
        if (emitMsg != null) _log?.Invoke(emitMsg);
    }

    /// <summary>
    /// P2-01 &amp; P2-07 (v1.7.1): WebDAV ダウンロード応答で実際に観測された Content-Encoding と実測通信量を正確に記録する。
    /// </summary>
    public void ObserveWebDavDownloadTransfer(string contentEncoding, long wireBytes, long plaintextBytes)
    {
        if (!_initialDecision.AttemptCompression) return;
        TransferCompressionTelemetry snap;
        string? emitMsg = null;
        lock (_sync)
        {
            bool isCompressed = !string.IsNullOrWhiteSpace(contentEncoding) &&
                                !string.Equals(contentEncoding, "none", StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(contentEncoding, "identity", StringComparison.OrdinalIgnoreCase);
            if (wireBytes > 0 && plaintextBytes > 0)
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
                _currentStatus = TransferCompressionStatus.NegotiatedActive;
                _currentReason = "WebDAV HTTP 透過圧縮展開成立";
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
                if (_compressedObservations == 0)
                {
                    _activeAlgorithm = "none";
                    _currentStatus = _runtimeDisabledForFutureConnections
                        ? TransferCompressionStatus.DisabledByPerformanceGuard
                        : TransferCompressionStatus.ServerUnsupported;
                    if (_currentStatus == TransferCompressionStatus.ServerUnsupported)
                    {
                        _currentReason = "WebDAV サーバー非圧縮応答";
                    }
                }
            }
            snap = BuildTelemetrySnapshot();
        }
        _onTelemetryChanged?.Invoke(snap);
        if (emitMsg != null) _log?.Invoke(emitMsg);
    }

    /// <summary>
    /// P2-03 (v1.7.1): 初回接続・再接続時の圧縮フォールバックを共通記録する。
    /// </summary>
    public void RecordFallback(string reason)
    {
        TransferCompressionTelemetry snap;
        lock (_sync)
        {
            _fallbackCount++;
            _uncompressedObservations++;
            _runtimeDisabledForFutureConnections = true;
            _currentStatus = TransferCompressionStatus.FallbackToStandard;
            _currentReason = string.IsNullOrWhiteSpace(reason) ? "圧縮ネゴシエーション失敗" : reason.Trim();
            _siteCache?.RecordCompressionFallback(_siteKey, _encryption, _currentReason);
            snap = BuildTelemetrySnapshot();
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

    /// <summary>
    /// P2-04 (v1.7.1): 実測スループット・CPU 負荷・実測圧縮削減率から圧縮による逆効果（速度低下／過負荷）を評価し、
    /// Auto-Turbo 2.0 の探索と競合しない定常状態 (Optimized / Manual) で 2 連続悪化を確認した場合にのみ
    /// 次回接続／安全な再接続境界から通常転送へ自動切替する。
    /// </summary>
    public bool EvaluateMeasuredPerformance(
        double elapsedSeconds,
        double measuredWindowMBps,
        AutoTurboPhaseState turboPhaseState,
        out string? switchReason)
    {
        switchReason = null;
        TransferCompressionTelemetry? updatedSnap = null;

        lock (_sync)
        {
            if (!_initialDecision.AttemptCompression || _runtimeDisabledForFutureConnections || _compressedObservations == 0)
            {
                return false;
            }

            // Auto-Turbo 2.0 と最適化要因が競合しないよう、並列数探索中 (Measuring/RampingUp/BackingOff) は切替判定を保留する
            if (turboPhaseState is AutoTurboPhaseState.Measuring or AutoTurboPhaseState.RampingUp or AutoTurboPhaseState.BackingOff)
            {
                return false;
            }

            double cpuPct = SampleProcessCpuPercentUnlocked(elapsedSeconds);
            string? reasonCandidate = null;

            // 条件 1: 同一サイトの非圧縮実測ベースラインより 15% 以上遅い
            if (_uncompressedBaselineMBps.HasValue && measuredWindowMBps > 0.01 &&
                measuredWindowMBps < _uncompressedBaselineMBps.Value * 0.85)
            {
                reasonCandidate = $"非圧縮実績比で速度低下 (圧縮 {measuredWindowMBps:0.00} MB/s < 通常 {_uncompressedBaselineMBps.Value:0.00} MB/s)";
            }
            // 条件 2: プロセス CPU 負荷が 85% 以上かつ高速帯域で圧縮ボトルネック化
            else if (cpuPct >= 85.0)
            {
                reasonCandidate = $"高 CPU 負荷 ({cpuPct:0.0}%) のため通常転送へ切替";
            }
            // 条件 3: WebDAV 等の実測通信量で 1 MB 以上転送しても削減率が 5% 未満
            else if (_hasWireByteMeasurement && _measuredOriginalBytes >= 1024L * 1024L &&
                     _measuredCompressedWireBytes >= (long)(_measuredOriginalBytes * 0.95))
            {
                reasonCandidate = "実測圧縮削減率が 5% 未満のため通常転送へ切替";
            }

            if (reasonCandidate == null)
            {
                _consecutiveDegradedWindows = 0;
                return false;
            }

            _consecutiveDegradedWindows++;
            if (_consecutiveDegradedWindows < 2)
            {
                return false;
            }

            _runtimeDisabledForFutureConnections = true;
            _runtimeSwitchCount++;
            _currentStatus = TransferCompressionStatus.DisabledByPerformanceGuard;
            _currentReason = reasonCandidate;
            _siteCache?.RecordPerformanceDegradation(_siteKey, _encryption, reasonCandidate);
            switchReason = reasonCandidate;
            updatedSnap = BuildTelemetrySnapshot();
        }

        if (updatedSnap != null) _onTelemetryChanged?.Invoke(updatedSnap);
        if (switchReason != null) _log?.Invoke($"[Auto-Compression 実測自動解除] {switchReason}（以降の接続は通常転送を使用します）。");
        return switchReason != null;
    }

    /// <summary>
    /// P2-02 &amp; P2-04 (v1.7.1): 純粋な圧縮または非圧縮で完了した転送の実測速度のみを
    /// サイト別圧縮性能比較キャッシュへ記録する（混在状態 Mixed は汚染防止のため記録しない）。
    /// </summary>
    public void RecordFinalThroughputForLearning(FileSizeBucket bucket, double measuredMBps)
    {
        if (_siteCache == null || measuredMBps <= 0.001) return;
        CompressionLearningState state = LearningState;
        if (state == CompressionLearningState.Mixed) return;
        bool compressed = state == CompressionLearningState.PureCompressed;
        _siteCache.RecordMeasuredThroughput(_siteKey, _encryption, _direction, bucket, compressed, measuredMBps);
    }
}

/// <summary>
/// v1.7.0 / v1.7.1 Auto-Compression 自動判定エンジン。
/// ・P2-04 (v1.7.1): 大量転送時は全キュー均等ストライドサンプリング（4,000 件超でも先頭〜末尾を代表評価）し、
///   サイト別の実測圧縮性能比較キャッシュとも連携する。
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
        string? siteKey = null)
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

        // P2-04 (v1.7.1): 全件 (<= 4,000) または均等ストライドサンプリングでキュー全体の構成を偏りなく評価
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

        if (cache != null && cache.ShouldAvoidCompression(siteKey, encryption, out string? cachedReason, direction, estBucket))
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
