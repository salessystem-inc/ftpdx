using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FTPDX;

public enum TransferCompressionStatus
{
    Disabled = 0,
    NegotiatedActive = 1,
    StandardTransferIncompressible = 2,
    ServerUnsupported = 3,
    ProtocolUnsupported = 4,
    FallbackToStandard = 5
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
    string MeasurementAccuracy)
{
    public string FormatSummary()
    {
        if (!SettingEnabled) return "OFF (通常転送)";
        if (CompressionApplied && !string.IsNullOrWhiteSpace(Algorithm) && !string.Equals(Algorithm, "none", StringComparison.OrdinalIgnoreCase))
        {
            return $"有効 ({Algorithm} / 透過圧縮)";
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
        settingEnabled = SettingEnabled,
        compressionApplied = CompressionApplied,
        status = Status.ToString(),
        algorithm = Algorithm,
        reason = Reason,
        fallbackCount = FallbackCount,
        measurementAccuracy = MeasurementAccuracy
    };
}

/// <summary>
/// v1.7.0: ローカル専用のサイト別圧縮対応・フォールバックキャッシュ（認証情報一切非保持・TTL 60分）。
/// サーバー更新で後から圧縮対応するケースを考慮し、永久固定せず有効期限で再評価可能にする。
/// </summary>
public sealed class SiteCompressionCapabilityCache
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(60);

    private sealed record CachedCapability(
        bool AvoidCompression,
        string? LastAlgorithm,
        string Reason,
        DateTime RecordedAtUtc);

    private readonly ConcurrentDictionary<string, CachedCapability> _entries = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl;
    private readonly Func<DateTime> _utcNowProvider;

    public SiteCompressionCapabilityCache(TimeSpan? ttl = null, Func<DateTime>? utcNowProvider = null)
    {
        _ttl = ttl is { } t && t > TimeSpan.Zero ? t : DefaultTtl;
        _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    private static string BuildKey(string siteKey, EncryptionOption protocol)
        => $"{siteKey.Trim()}|{protocol}";

    public bool ShouldAvoidCompression(string? siteKey, EncryptionOption protocol, out string? reason)
    {
        reason = null;
        if (string.IsNullOrWhiteSpace(siteKey)) return false;
        string key = BuildKey(siteKey, protocol);
        if (!_entries.TryGetValue(key, out var found)) return false;
        if (_utcNowProvider() - found.RecordedAtUtc > _ttl)
        {
            _entries.TryRemove(key, out _);
            return false;
        }
        if (found.AvoidCompression)
        {
            reason = found.Reason;
            return true;
        }
        return false;
    }

    public void RecordNegotiatedSuccess(string? siteKey, EncryptionOption protocol, string algorithm)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return;
        bool active = !string.IsNullOrWhiteSpace(algorithm) && !string.Equals(algorithm, "none", StringComparison.OrdinalIgnoreCase);
        _entries[BuildKey(siteKey, protocol)] = new CachedCapability(
            AvoidCompression: !active,
            LastAlgorithm: active ? algorithm : "none",
            Reason: active ? $"ネゴシエーション成立 ({algorithm})" : "サーバー非対応 (none)",
            RecordedAtUtc: _utcNowProvider());
    }

    public void RecordCompressionFallback(string? siteKey, EncryptionOption protocol, string reason)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) return;
        _entries[BuildKey(siteKey, protocol)] = new CachedCapability(
            AvoidCompression: true,
            LastAlgorithm: "none",
            Reason: string.IsNullOrWhiteSpace(reason) ? "圧縮接続フォールバック" : reason.Trim(),
            RecordedAtUtc: _utcNowProvider());
    }

    public void Clear(string? siteKey = null)
    {
        if (string.IsNullOrWhiteSpace(siteKey)) _entries.Clear();
        else
        {
            string prefix = siteKey.Trim() + "|";
            foreach (var k in _entries.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                _entries.TryRemove(k, out _);
        }
    }
}

/// <summary>
/// v1.7.0 Auto-Compression 自動判定エンジン。
/// ・サーバー側への追加ソフト設置・設定変更ゼロ、保存ファイル内容の改変ゼロを絶対条件とする。
/// ・SFTP: SSH 標準の遅延圧縮 (zlib@openssh.com 優先、非対応サーバーは自動 none)。
/// ・WebDAV ダウンロード: HTTP 標準の透過レスポンス圧縮展開 (gzip/deflate)。アップロードは保存内容保護のため非圧縮固定。
/// ・FTP / FTPS: FluentFTP 52.1.0 は MODE Z データストリーム透過圧縮未対応のため安全に通常転送。
/// ・Amazon S3: Content-Encoding によるオブジェクト表現改変を避けるため対象外（通常転送維持）。
/// </summary>
public static class TransferCompressionPolicy
{
    public const long MinCompressibleBatchBytes = 16L * 1024;
    public const double MinCompressibleRatio = 0.30;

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

        if (cache != null && cache.ShouldAvoidCompression(siteKey, encryption, out string? cachedReason))
        {
            return new TransferCompressionDecision(
                SettingEnabled: true,
                AttemptCompression: false,
                Status: TransferCompressionStatus.ServerUnsupported,
                RequestedAlgorithm: "none",
                Reason: cachedReason ?? "サーバー非対応キャッシュ",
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

        int limit = Math.Min(jobs.Count, 2000);
        for (int i = 0; i < limit; i++)
        {
            var j = jobs[i];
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
