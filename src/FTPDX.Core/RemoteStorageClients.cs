using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentFTP;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace FTPDX;

public sealed class RemoteAuthenticationException : IOException
{
    public RemoteAuthenticationException(string message, Exception? inner = null)
        : base(message, inner) { }
}

/// <summary>
/// v2.6.32 (P2-01): 証明書検証失敗・SSH ホスト鍵不一致・平文ダウングレード拒否等を
/// ファイル名やパスの部分一致に依存せず構造的に識別するためのセキュリティ拒否種別。
/// </summary>
public enum RemoteSecurityRejectionKind
{
    Other = 0,
    CertificateValidationFailed = 1,
    HostKeyVerificationFailed = 2,
    PlaintextDowngradeBlocked = 3
}

/// <summary>
/// v2.6.32 (P2-01): セッション全体の安全停止が必要なセキュリティ検証拒否を表す構造化例外。
/// </summary>
public sealed class RemoteSecurityRejectionException : IOException
{
    public RemoteSecurityRejectionKind Kind { get; }

    public RemoteSecurityRejectionException(
        RemoteSecurityRejectionKind kind,
        string message,
        Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
    }
}

/// <summary>
/// v2.6.35 (P2-01): エラー理由 (Reason) と対象リモートパス (RemotePath) を構造的に分離して保持する I/O 例外。
/// パス内に空白や "host key" / "certificate validation" / "証明書検証" 等が含まれても、
/// セキュリティ拒否判定がファイルパス本文を誤評価しないことを保証する。
/// </summary>
public sealed class RemotePathOperationIOException : IOException
{
    public string Reason { get; }
    public string RemotePath { get; }
    public int? HttpStatusCode { get; }
    public string? ProtocolErrorCode { get; }
    public string? ServerMessage { get; }

    public RemotePathOperationIOException(
        string reason,
        string remotePath,
        Exception? inner = null,
        int? httpStatusCode = null,
        string? protocolErrorCode = null,
        string? serverMessage = null,
        string? displayMessage = null)
        : base(
            !string.IsNullOrWhiteSpace(displayMessage)
                ? displayMessage
                : (string.IsNullOrWhiteSpace(remotePath) ? reason : $"{reason}: {remotePath}"),
            inner)
    {
        Reason = reason ?? "";
        RemotePath = remotePath ?? "";
        HttpStatusCode = httpStatusCode;
        ProtocolErrorCode = string.IsNullOrWhiteSpace(protocolErrorCode) ? null : protocolErrorCode.Trim();
        ServerMessage = string.IsNullOrWhiteSpace(serverMessage) ? null : serverMessage.Trim();
    }
}

public sealed class RemoteProtocolRejectionException : IOException
{
    public string StatusCode { get; }

    public RemoteProtocolRejectionException(string statusCode, string message, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// P2-03 (v0.9.1): S3 等のコピー＋削除方式による疑似リネームで、
/// 移動先へのコピーおよび整合検証は成功したが移動元の削除のみ失敗したことを明示する例外。
/// </summary>
public sealed class RemoteRenameCopySucceededDeleteFailedException : IOException
{
    public string SourcePath { get; }
    public string DestinationPath { get; }
    public long VerifiedDestinationSize { get; }

    public RemoteRenameCopySucceededDeleteFailedException(
        string sourcePath,
        string destinationPath,
        long verifiedDestinationSize,
        string message,
        Exception? inner = null)
        : base(message, inner)
    {
        SourcePath = sourcePath;
        DestinationPath = destinationPath;
        VerifiedDestinationSize = verifiedDestinationSize;
    }
}

public record SftpHostKeyPromptInfo(
    string Host,
    int Port,
    string Algorithm,
    string FingerprintSha256,
    bool IsChangedMismatch = false,
    string? PreviousFingerprintSha256 = null);

public sealed class SftpKnownHostEntry
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string Algorithm { get; set; } = "";
    public string FingerprintSha256 { get; set; } = "";
    public string FirstTrustedUtc { get; set; } = "";
}

/// <summary>
/// v0.9.0: SFTP (SSH) ホスト鍵フィンガープリントの永続管理ストア (TOFU + 変更検知による MITM 防止)。
/// </summary>
public static class SftpKnownHostsStore
{
    private const string CrossProcessMutexName = @"Local\FTPDX.SftpKnownHosts.Lock";
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    internal static string? DirectoryOverride { get; set; }

    private static string EffectiveDirectory => string.IsNullOrWhiteSpace(DirectoryOverride)
        ? PlatformServices.AppDataPaths.GetAppDataDirectory()
        : DirectoryOverride!;

    public static string FilePath => Path.Combine(EffectiveDirectory, "sftp_known_hosts.json");

    public static string FormatOpenSshSha256Fingerprint(byte[] hostKeyBytes)
    {
        if (hostKeyBytes == null || hostKeyBytes.Length == 0) return "";
        string b64 = Convert.ToBase64String(SHA256.HashData(hostKeyBytes)).TrimEnd('=');
        return $"SHA256:{b64}";
    }

    private static string BuildHostKey(string host, int port)
        => $"{host.Trim().ToLowerInvariant()}|{port}";

    private static T ExecuteWithLock<T>(Func<T> action)
    {
        string mutexName = string.IsNullOrWhiteSpace(DirectoryOverride)
            ? CrossProcessMutexName
            : $"Local\\FTPDX.SftpKnownHosts.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DirectoryOverride!))).ToLowerInvariant()[..12]}";
        return PlatformServices.CrossProcessLock.ExecuteWithLock(
            mutexName,
            EffectiveDirectory,
            TimeSpan.FromSeconds(10),
            "SFTPホスト鍵ストアのロックを取得できませんでした。",
            action);
    }

    /// <summary>
    /// P2-05 (v0.9.1): ストアファイルの「不存在」と「読み込み失敗・JSON破損」を厳密に区別する。
    /// ファイルが存在するのに読み込みや解析に失敗した場合は空辞書へフォールバックせず例外送出して安全停止する。
    /// </summary>
    private static Dictionary<string, SftpKnownHostEntry> LoadStrictUnlocked()
    {
        if (!File.Exists(FilePath))
        {
            return new Dictionary<string, SftpKnownHostEntry>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string json = sr.ReadToEnd();
            var list = JsonSerializer.Deserialize<List<SftpKnownHostEntry>>(json, JsonOpts)
                ?? throw new InvalidDataException("SSH ホスト鍵ストアの JSON 内容が空または不正です。");
            var map = new Dictionary<string, SftpKnownHostEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in list)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Host) || item.Port <= 0 || string.IsNullOrWhiteSpace(item.FingerprintSha256))
                {
                    throw new InvalidDataException("SSH ホスト鍵ストアに不正なエントリが含まれています。");
                }
                map[BuildHostKey(item.Host, item.Port)] = item;
            }
            return map;
        }
        catch (Exception ex)
        {
            throw new IOException(
                $"SSH ホスト鍵ストア ({FilePath}) の読み込みまたは解析に失敗したため、安全性確保のため接続を中止しました: {ex.Message}",
                ex);
        }
    }

    private static void SaveUnlocked(Dictionary<string, SftpKnownHostEntry> map)
    {
        PlatformServices.AppDataPaths.EnsureSecureDirectory(EffectiveDirectory);
        var sorted = map.Values
            .OrderBy(e => e.Host, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Port)
            .ToList();
        string tmp = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(sorted, JsonOpts), new UTF8Encoding(false));
            PlatformServices.AppDataPaths.EnsureSecureFile(tmp);
            File.Move(tmp, FilePath, overwrite: true);
            PlatformServices.AppDataPaths.EnsureSecureFile(FilePath);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    public static List<SftpKnownHostEntry> GetAll()
        => ExecuteWithLock(() => LoadStrictUnlocked().Values
            .OrderBy(e => e.Host, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Port)
            .ToList());

    public static void Trust(string host, int port, string algorithm, string fingerprintSha256)
    {
        ExecuteWithLock(() =>
        {
            var map = LoadStrictUnlocked();
            map[BuildHostKey(host, port)] = new SftpKnownHostEntry
            {
                Host = host.Trim().ToLowerInvariant(),
                Port = port,
                Algorithm = algorithm ?? "",
                FingerprintSha256 = fingerprintSha256.Trim(),
                FirstTrustedUtc = DateTime.UtcNow.ToString("O")
            };
            SaveUnlocked(map);
            return true;
        });
    }

    /// <summary>
    /// P2-05 (v0.9.1): 同一 Mutex 内で最新の既存鍵を再確認し、別プロセスが先に異なる鍵を登録していた場合は
    /// 無条件上書きを行わず MITM 変更検知として拒否する。
    /// </summary>
    public static bool TryTrustIfUnchanged(
        string host,
        int port,
        string algorithm,
        string fingerprintSha256,
        out string rejectReason)
    {
        string localReason = "";
        bool ok = ExecuteWithLock(() =>
        {
            var map = LoadStrictUnlocked();
            string key = BuildHostKey(host, port);
            if (map.TryGetValue(key, out var existing))
            {
                if (string.Equals(existing.FingerprintSha256, fingerprintSha256.Trim(), StringComparison.Ordinal))
                {
                    return true;
                }
                localReason =
                    $"別プロセスにより既に異なる SSH ホスト鍵が登録されています ({host}:{port})。\n" +
                    $"登録済み: {existing.FingerprintSha256}\n今回: {fingerprintSha256}\n" +
                    "中間者攻撃(MITM)の可能性があるため上書き保存と接続を拒否しました。";
                return false;
            }

            map[key] = new SftpKnownHostEntry
            {
                Host = host.Trim().ToLowerInvariant(),
                Port = port,
                Algorithm = algorithm ?? "",
                FingerprintSha256 = fingerprintSha256.Trim(),
                FirstTrustedUtc = DateTime.UtcNow.ToString("O")
            };
            SaveUnlocked(map);
            return true;
        });
        rejectReason = localReason;
        return ok;
    }

    public static bool Remove(string host, int port)
    {
        return ExecuteWithLock(() =>
        {
            var map = LoadStrictUnlocked();
            if (!map.Remove(BuildHostKey(host, port))) return false;
            SaveUnlocked(map);
            return true;
        });
    }

    public static bool VerifyOrTrust(
        string host,
        int port,
        string algorithm,
        string fingerprintSha256,
        bool allowUntrusted,
        Func<SftpHostKeyPromptInfo, bool>? confirmNewHostKey,
        out string rejectReason)
    {
        rejectReason = "";
        string key = BuildHostKey(host, port);
        SftpKnownHostEntry? existing;
        try
        {
            existing = ExecuteWithLock(() =>
                LoadStrictUnlocked().TryGetValue(key, out var found) ? found : null);
        }
        catch (Exception loadEx)
        {
            if (allowUntrusted)
            {
                return true;
            }
            rejectReason = loadEx.Message;
            return false;
        }

        if (existing != null)
        {
            if (string.Equals(existing.FingerprintSha256, fingerprintSha256, StringComparison.Ordinal))
            {
                return true;
            }
            if (allowUntrusted)
            {
                return true;
            }
            rejectReason =
                $"SSH ホスト鍵が前回信頼した鍵から変更されています ({host}:{port})。\n" +
                $"前回: {existing.FingerprintSha256}\n現在: {fingerprintSha256}\n" +
                "中間者攻撃(MITM)の可能性があるため接続を拒否しました。サーバー再構築等で正当に変更された場合は「SSH鍵管理...」から旧鍵を削除してください。";
            return false;
        }

        if (allowUntrusted)
        {
            return true;
        }

        if (confirmNewHostKey != null)
        {
            bool accepted = confirmNewHostKey(new SftpHostKeyPromptInfo(
                host, port, algorithm ?? "", fingerprintSha256, IsChangedMismatch: false));
            if (accepted)
            {
                try
                {
                    return TryTrustIfUnchanged(host, port, algorithm ?? "", fingerprintSha256, out rejectReason);
                }
                catch (Exception saveEx)
                {
                    rejectReason = saveEx.Message;
                    return false;
                }
            }
            rejectReason = $"ユーザーが未知の SSH ホスト鍵の信頼をキャンセルしました ({host}:{port})。";
            return false;
        }

        rejectReason = $"未登録の SSH ホスト鍵 ({host}:{port} / {fingerprintSha256}) は確認コールバック未設定のため拒否されました。";
        return false;
    }
}

internal sealed class NoOpDisposable : IDisposable { public static readonly NoOpDisposable Instance = new(); public void Dispose() { } }

public record UnsupportedRemoteEntry(string RawKey, bool IsDirectoryPrefix, string Reason, bool IsTypeUnknown = false);

internal interface IRemoteStorageClient : IAsyncDisposable
{
    bool IsConnected { get; }
    bool SupportsChmod { get; }
    string EstablishedProtocolSummary { get; }
    FtpEncryptionMode? EstablishedFtpEncryptionMode { get; }
    string? ServerSystemType => null;
    bool IsCompressionActive => false;
    string NegotiatedCompressionAlgorithm => "none";
    IReadOnlyList<UnsupportedRemoteEntry> LastListingUnsupportedEntries => Array.Empty<UnsupportedRemoteEntry>();

    Task<FtpProfile?> ConnectAsync(
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        CancellationToken ct,
        FtpEncryptionMode? lockedEncryptionMode = null,
        Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null,
        Action<string>? log = null,
        Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? confirmPlaintextFallback = null);

    Task SendKeepAliveAsync(CancellationToken ct);
    Task<FtpListItem[]> GetListingAsync(string remotePath, FtpListOption options, CancellationToken ct);
    Task<FtpListItem[]> GetListingStrictAsync(string remotePath, FtpListOption options, CancellationToken ct)
        => GetListingAsync(remotePath, options, ct);
    Task<FtpListItem[]> GetListingAllEntriesStrictAsync(string remotePath, Action<string>? onWarning, CancellationToken ct)
        => GetListingStrictAsync(remotePath, FtpListOption.Auto, ct);
    Task<FtpListItem[]> GetListingForRecursiveChmodAsync(string remotePath, Action<string>? onWarning, CancellationToken ct)
        => GetListingAllEntriesStrictAsync(remotePath, onWarning, ct);
    Task<bool> IsSymbolicLinkAsync(string remotePath, CancellationToken ct)
        => Task.FromResult(false);
    IDisposable BeginChmodOperationScope() => NoOpDisposable.Instance;
    void ResetChmodOperationScopeCache() { }
    Task<bool> DirectoryExistsAsync(string remotePath, CancellationToken ct);
    Task<bool> FileExistsAsync(string remotePath, CancellationToken ct);
    Task<long> GetFileSizeAsync(string remotePath, CancellationToken ct);
    Task<DateTime> GetModifiedTimeUtcAsync(string remotePath, CancellationToken ct);
    Task<bool> CreateDirectoryAsync(string remotePath, bool force, CancellationToken ct);
    Task DeleteFileAsync(string remotePath, CancellationToken ct);
    Task DeleteDirectoryAsync(string remotePath, CancellationToken ct);
    Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct, bool? isDirectory = null);
    Task SetPermissionsAsync(string remotePath, int decimalOctalMode, bool applySpecialBits, CancellationToken ct, int? knownExistingSpecialBits = null, bool? targetIsDirectory = null);
    Task<RemotePermissions?> TryGetLivePermissionsAsync(string remotePath, bool? expectedIsDirectory, CancellationToken ct)
        => Task.FromResult<RemotePermissions?>(null);
    Task<string?> TryGetRemoteFileSha256Async(string remotePath, CancellationToken ct)
        => Task.FromResult<string?>(null);
    async Task<(long Size, RemoteMetadataProbeStatus Status)> ProbeFileSizeWithStatusAsync(string remotePath, CancellationToken ct)
    {
        try
        {
            long sz = await GetFileSizeAsync(remotePath, ct);
            return sz >= 0 ? (sz, RemoteMetadataProbeStatus.Succeeded) : (-1L, RemoteMetadataProbeStatus.Unknown);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex)) throw;
            return (-1L, FtpTransferEngine.ClassifyMetadataProbeException(ex));
        }
    }
    Task<(long Size, RemoteMetadataProbeStatus Status)> ProbeFileSizeWithListFallbackAsync(string remotePath, CancellationToken ct)
        => ProbeFileSizeWithStatusAsync(remotePath, ct);
    async Task<(DateTime ModifiedUtc, RemoteMetadataProbeStatus Status)> ProbeModifiedTimeUtcWithStatusAsync(string remotePath, CancellationToken ct)
    {
        try
        {
            DateTime mod = await GetModifiedTimeUtcAsync(remotePath, ct);
            return mod > DateTime.MinValue
                ? (mod, RemoteMetadataProbeStatus.Succeeded)
                : (DateTime.MinValue, RemoteMetadataProbeStatus.Unknown);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex)) throw;
            return (DateTime.MinValue, FtpTransferEngine.ClassifyMetadataProbeException(ex));
        }
    }
    async Task<(string? Sha256, RemoteMetadataProbeStatus Status)> ProbeRemoteFileSha256WithStatusAsync(string remotePath, CancellationToken ct)
    {
        try
        {
            string? sha = await TryGetRemoteFileSha256Async(remotePath, ct);
            return !string.IsNullOrWhiteSpace(sha)
                ? (sha, RemoteMetadataProbeStatus.Succeeded)
                : (null, RemoteMetadataProbeStatus.Unsupported);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex)) throw;
            return (null, FtpTransferEngine.ClassifyMetadataProbeException(ex));
        }
    }
    Task<FtpStatus> UploadFileAsync(string localPath, string remotePath, bool createRemoteDir, IProgress<FtpProgress>? progress, CancellationToken ct);
    /// <summary>
    /// v2.1.0 (Auto-Command): 転送直前に新規採番した内部一時ファイル (._ftpdx_&lt;32hex&gt;.ftpdxtmp) 向けの高速アップロード。
    /// FTP 系クライアントでは FluentFTP 内部の重複 FileExists 往復を FtpRemoteExists.NoCheck で安全に省略し、
    /// 非一時パスや他プロトコルは通常の UploadFileAsync へフォールバックする。
    /// </summary>
    Task<FtpStatus> UploadTempFileFastAsync(string localPath, string remotePath, bool createRemoteDir, IProgress<FtpProgress>? progress, CancellationToken ct)
        => UploadFileAsync(localPath, remotePath, createRemoteDir, progress, ct);
    Task<FtpStatus> DownloadFileAsync(string localPath, string remotePath, IProgress<FtpProgress>? progress, CancellationToken ct);

    Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct);
    Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, bool parentDirGuaranteedAccessible, CancellationToken ct)
        => CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile, ct);
    Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, bool parentDirGuaranteedAccessible, bool allowSharedParentListing, CancellationToken ct)
        => CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile, parentDirGuaranteedAccessible, ct);
    Task<RemoteDirectoryExistence> CheckDirectoryExistsStrictlyAsync(string remotePath, CancellationToken ct);
    void AttachCommandDiagnosticObserver(Action<string, TimeSpan>? onProtocolCommand) { }
    void AttachAutoCommandTelemetryObserver(Action<int, int, int>? onAutoCommandTelemetry) { }
    void AttachWireFtpTrafficObserver(Action<int, int, int, int>? onWireFtpTraffic) { }
    void AttachAutoCommandEventObserver(Action<AutoCommandEventKind>? onAutoCommandEvent) { }
    void AttachWireCommandDetailObserver(Action<string, int, TimeSpan>? onWireCommandDetail) { }
    void AttachWireCommandObservationObserver(Action<WireCommandObservation>? onWireCommandObservation) { }
    void AttachAutoCommand2Context(AutoCommand2SessionContext? context) { }
    Task<RemoteFileMetadataProbe> ProbeRemoteFileMetadataAtomicAsync(
        string remotePath,
        bool isManagedInternalTempFile,
        bool parentDirGuaranteedAccessible,
        CancellationToken ct)
        => ProbeRemoteFileMetadataAtomicAsync(remotePath, isManagedInternalTempFile, parentDirGuaranteedAccessible, allowSharedParentListing: true, ct);

    async Task<RemoteFileMetadataProbe> ProbeRemoteFileMetadataAtomicAsync(
        string remotePath,
        bool isManagedInternalTempFile,
        bool parentDirGuaranteedAccessible,
        bool allowSharedParentListing,
        CancellationToken ct)
    {
        var ex = await CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile, parentDirGuaranteedAccessible, allowSharedParentListing, ct).ConfigureAwait(false);
        if (ex != RemoteFileExistence.Exists)
        {
            return new RemoteFileMetadataProbe(ex, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: false);
        }
        var (sz, szSt) = await ProbeFileSizeWithListFallbackAsync(remotePath, ct).ConfigureAwait(false);
        var (mod, modSt) = await ProbeModifiedTimeUtcWithStatusAsync(remotePath, ct).ConfigureAwait(false);
        return new RemoteFileMetadataProbe(ex, sz, szSt, mod, modSt, FromSingleAtomicCommand: false);
    }
    TimeSpan? LastConnectSetupDuration => null;
    TimeSpan? MinObservedCommandRoundTrip => null;
    Task<RemoteFileExistence> CheckItemExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct);
    Task<long> VerifyFileKindAndSizeAsync(string remoteDir, string remotePath, bool isManagedInternalTempFile, CancellationToken ct);
    string? LastUploadedStreamSha256 => null;
    UploadedStreamSha256Record? LastUploadedStreamSha256Record => null;
    void ClearLastUploadedStreamSha256() { }
}

/// <summary>
/// v2.6.12 (P1-01): アップロードストリームの確定 SHA-256 を送信元ローカルパス・リモートパス・単調増加シーケンスと紐付けて保持する。
/// 別ジョブや過去試行のハッシュが後続ジョブへ誤引き継ぎされることを構造的に防止する。
/// </summary>
public sealed record UploadedStreamSha256Record(
    string Sha256,
    string LocalPath,
    string RemotePath,
    long SequenceId,
    bool IsComplete = true,
    long HashedBytes = -1L,
    long ExpectedLength = -1L,
    long BytesRead = -1L)
{
    /// <summary>
    /// v2.6.27 (P1-01): ハッシュ計算が無効化された場合（Seek 汚染等）でも、実データ読取が 1 バイト以上発生した事実を失わない判定。
    /// </summary>
    public bool HasAnyBytesRead => BytesRead > 0 || HashedBytes > 0;
}

internal sealed class HashingReadStream : Stream
{
    private readonly Stream _inner;
    private readonly IncrementalHash _hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private string? _finalHashHex;
    private readonly bool _blockRewindAfterRead;
    private bool _taintedBySeek;
    private long _hashedBytes;
    private long _bytesRead;

    public HashingReadStream(Stream inner, bool blockRewindAfterRead = false)
    {
        _inner = inner;
        _blockRewindAfterRead = blockRewindAfterRead;
    }

    public bool IsLinearUnbroken => !_taintedBySeek;
    public long HashedBytes => Interlocked.Read(ref _hashedBytes);
    /// <summary>
    /// v2.6.27 (P1-01): ハッシュ計算の有効／無効にかかわらず実ストリームから読み取られた総バイト数。
    /// </summary>
    public long BytesRead => Interlocked.Read(ref _bytesRead);

    public string? TryFinalizeSha256Hex()
    {
        if (_taintedBySeek) return null;
        if (_finalHashHex != null) return _finalHashHex;
        _finalHashHex = Convert.ToHexString(_hasher.GetHashAndReset()).ToLowerInvariant();
        return _finalHashHex;
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position
    {
        get => _inner.Position;
        set
        {
            if (value != _inner.Position)
            {
                _taintedBySeek = true;
                if (_blockRewindAfterRead && (BytesRead > 0 || HashedBytes > 0))
                {
                    throw new IOException("部分送信後のアップロードストリーム巻き戻し（ライブラリ内部リトライ）を安全保護のため遮断しました。");
                }
            }
            _inner.Position = value;
        }
    }

    public override void Flush() => _inner.Flush();
    public override long Seek(long offset, SeekOrigin origin)
    {
        long before = _inner.Position;
        if (_blockRewindAfterRead && (BytesRead > 0 || HashedBytes > 0))
        {
            long targetPos = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => before + offset,
                SeekOrigin.End => _inner.Length + offset,
                _ => before
            };
            if (targetPos != before)
            {
                _taintedBySeek = true;
                throw new IOException("部分送信後のアップロードストリーム巻き戻し（ライブラリ内部リトライ）を安全保護のため遮断しました。");
            }
            return before;
        }
        long after = _inner.Seek(offset, origin);
        if (after != before) _taintedBySeek = true;
        return after;
    }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        int n = _inner.Read(buffer, offset, count);
        if (n > 0)
        {
            Interlocked.Add(ref _bytesRead, n);
            if (!_taintedBySeek && _finalHashHex == null)
            {
                _hasher.AppendData(buffer, offset, n);
                Interlocked.Add(ref _hashedBytes, n);
            }
        }
        return n;
    }

    public override int Read(Span<byte> buffer)
    {
        int n = _inner.Read(buffer);
        if (n > 0)
        {
            Interlocked.Add(ref _bytesRead, n);
            if (!_taintedBySeek && _finalHashHex == null)
            {
                _hasher.AppendData(buffer[..n]);
                Interlocked.Add(ref _hashedBytes, n);
            }
        }
        return n;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        int n = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
        if (n > 0)
        {
            Interlocked.Add(ref _bytesRead, n);
            if (!_taintedBySeek && _finalHashHex == null)
            {
                _hasher.AppendData(buffer, offset, n);
                Interlocked.Add(ref _hashedBytes, n);
            }
        }
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int n = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (n > 0)
        {
            Interlocked.Add(ref _bytesRead, n);
            if (!_taintedBySeek && _finalHashHex == null)
            {
                _hasher.AppendData(buffer.Span[..n]);
                Interlocked.Add(ref _hashedBytes, n);
            }
        }
        return n;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hasher.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// P2-01 (v0.9.6 / v0.9.7 / v0.9.8): HTTP 系プロトコル (WebDAV / Amazon S3) 全体の統一タイムアウト・キャンセル制御。
/// ・HttpClient.Timeout を Timeout.InfiniteTimeSpan とし、すべての通信経路で本ヘルパーがタイムアウトを一元管理する。
/// ・ダウンロードはチャンク受信ごとのアイドル読み取りタイムアウト、アップロードはチャンク送信ごとのアイドル送信タイムアウト＋
///   送信完了後の応答待機タイムアウトを適用し、正常送受信中の大容量ファイル転送（30分超含む）を継続可能にする。
/// ・すべてのタイムアウトは OperationCanceledException ではなく IOException (InnerException: TimeoutException) へ変換し、
///   ユーザー自身のキャンセル (ct.IsCancellationRequested) と厳密に区別する。
/// </summary>
internal static class HttpStreamTransferHelper
{
    public static readonly TimeSpan DefaultIdleReadTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultIdleWriteTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultUploadResponseTimeout = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultServerSideCopyTimeout = TimeSpan.FromMinutes(5);

    internal static TimeSpan? IdleReadTimeoutOverride { get; set; }
    internal static TimeSpan? IdleWriteTimeoutOverride { get; set; }
    internal static TimeSpan? UploadResponseTimeoutOverride { get; set; }
    internal static TimeSpan? RequestTimeoutOverride { get; set; }

    internal static TimeSpan EffectiveIdleReadTimeout
        => IdleReadTimeoutOverride is { } ov && ov > TimeSpan.Zero ? ov : DefaultIdleReadTimeout;

    internal static TimeSpan EffectiveIdleWriteTimeout
        => IdleWriteTimeoutOverride is { } ov && ov > TimeSpan.Zero
            ? ov
            : (IdleReadTimeoutOverride is { } rov && rov > TimeSpan.Zero ? rov : DefaultIdleWriteTimeout);

    internal static TimeSpan EffectiveUploadResponseTimeout
        => UploadResponseTimeoutOverride is { } ov && ov > TimeSpan.Zero
            ? ov
            : (IdleReadTimeoutOverride is { } rov && rov > TimeSpan.Zero ? rov : DefaultUploadResponseTimeout);

    internal static TimeSpan EffectiveRequestTimeout
        => RequestTimeoutOverride is { } ov && ov > TimeSpan.Zero
            ? ov
            : (IdleReadTimeoutOverride is { } rov && rov > TimeSpan.Zero ? rov : DefaultRequestTimeout);

    internal static TimeSpan EffectiveServerSideCopyTimeout
        => RequestTimeoutOverride is { } ov && ov > TimeSpan.Zero
            ? ov
            : (IdleReadTimeoutOverride is { } rov && rov > TimeSpan.Zero ? rov : DefaultServerSideCopyTimeout);

    public static async Task<HttpResponseMessage> SendRequestWithTimeoutAsync(
        Func<CancellationToken, Task<HttpResponseMessage>> sendAsync,
        string context,
        string protocolLabel,
        string operationLabel,
        CancellationToken ct,
        TimeSpan? timeoutOverride = null)
    {
        ct.ThrowIfCancellationRequested();
        TimeSpan timeout = timeoutOverride is { } ov && ov > TimeSpan.Zero ? ov : EffectiveRequestTimeout;
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(timeout);
        try
        {
            return await sendAsync(reqCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex) when (reqCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new IOException(
                $"{protocolLabel} {operationLabel}が {timeout.TotalSeconds:0.#} 秒を超過したためタイムアウトしました ({context})。",
                new TimeoutException($"{protocolLabel} {operationLabel} timeout after {timeout.TotalSeconds:0.#}s: {context}", ex));
        }
        finally
        {
            if (!reqCts.IsCancellationRequested)
            {
                reqCts.CancelAfter(Timeout.InfiniteTimeSpan);
            }
        }
    }

    public static Task<HttpResponseMessage> SendHeadersWithIdleTimeoutAsync(
        Func<CancellationToken, Task<HttpResponseMessage>> sendAsync,
        string remotePath,
        string protocolLabel,
        CancellationToken ct,
        TimeSpan? idleReadTimeoutOverride = null)
        => SendRequestWithTimeoutAsync(
            sendAsync,
            remotePath,
            protocolLabel,
            "ダウンロード応答ヘッダーの待機",
            ct,
            idleReadTimeoutOverride is { } ov && ov > TimeSpan.Zero ? ov : EffectiveIdleReadTimeout);

    public static async Task<HttpResponseMessage> SendUploadWithIdleTimeoutAsync(
        Stream sourceStream,
        long totalLength,
        IProgress<FtpProgress>? progress,
        Func<HttpContent, CancellationToken, Task<HttpResponseMessage>> sendWithContentAsync,
        string remotePath,
        string protocolLabel,
        CancellationToken ct,
        TimeSpan? idleWriteTimeoutOverride = null,
        TimeSpan? responseTimeoutOverride = null)
    {
        ct.ThrowIfCancellationRequested();
        TimeSpan idleWriteTimeout = idleWriteTimeoutOverride is { } wov && wov > TimeSpan.Zero ? wov : EffectiveIdleWriteTimeout;
        TimeSpan responseTimeout = responseTimeoutOverride is { } rov && rov > TimeSpan.Zero ? rov : EffectiveUploadResponseTimeout;

        var uploadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        object ctsLock = new();
        bool disposed = false;
        int bodySentFlag = 0;

        void ArmTimer(TimeSpan span)
        {
            lock (ctsLock)
            {
                if (!disposed && !uploadCts.IsCancellationRequested)
                {
                    try { uploadCts.CancelAfter(span); } catch (ObjectDisposedException) { }
                }
            }
        }

        void DisarmTimer()
        {
            lock (ctsLock)
            {
                if (!disposed && !uploadCts.IsCancellationRequested)
                {
                    try { uploadCts.CancelAfter(Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
                }
            }
        }

        using var content = new ProgressStreamContent(
            sourceStream,
            totalLength,
            progress,
            onWriteStarting: () => ArmTimer(idleWriteTimeout),
            onWriteCompleted: DisarmTimer,
            onBodyCompleted: () =>
            {
                Volatile.Write(ref bodySentFlag, 1);
                ArmTimer(responseTimeout);
            });
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        try
        {
            ArmTimer(idleWriteTimeout);
            return await sendWithContentAsync(content, uploadCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex) when (uploadCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            bool waitingResp = Volatile.Read(ref bodySentFlag) != 0;
            string phase = waitingResp ? "アップロード完了後の応答待機" : "アップロード中のデータ送信";
            TimeSpan used = waitingResp ? responseTimeout : idleWriteTimeout;
            throw new IOException(
                $"{protocolLabel} {phase}が {used.TotalSeconds:0.#} 秒以上停止したためタイムアウトしました ({remotePath})。",
                new TimeoutException($"{protocolLabel} upload timeout ({phase}) after {used.TotalSeconds:0.#}s: {remotePath}", ex));
        }
        finally
        {
            lock (ctsLock)
            {
                disposed = true;
                uploadCts.Dispose();
            }
        }
    }

    private sealed class CountingReadStream : Stream
    {
        private readonly Stream _inner;
        private long _bytesRead;
        public CountingReadStream(Stream inner) => _inner = inner;
        public long BytesRead => Interlocked.Read(ref _bytesRead);
        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = _inner.Read(buffer, offset, count);
            if (n > 0) Interlocked.Add(ref _bytesRead, n);
            return n;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = await _inner.ReadAsync(buffer, cancellationToken);
            if (n > 0) Interlocked.Add(ref _bytesRead, n);
            return n;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
        public override ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    public static async Task<long> CopyResponseBodyWithIdleReadTimeoutAsync(
        HttpResponseMessage response,
        string localPath,
        string remotePath,
        IProgress<FtpProgress>? progress,
        string protocolLabel,
        CancellationToken ct,
        TimeSpan? idleReadTimeoutOverride = null,
        bool allowTransparentDecompression = false,
        Action<string, long, long>? onCompressionStatsObserved = null,
        long expectedPlaintextSize = -1)
    {
        TimeSpan idleTimeout = idleReadTimeoutOverride is { } ov && ov > TimeSpan.Zero ? ov : EffectiveIdleReadTimeout;

        // P2-07 (v1.7.1) & P2-06 (v1.7.3):
        // ・圧縮対象ファイルへの GET であり、かつ実際のレスポンス Content-Encoding が gzip / deflate の場合のみ透過展開する。
        // ・サポート外のエンコーディング (br/zstd/複数値等) が返された場合は未展開の圧縮表現を元ファイルとして保存しないよう例外送出する。
        string detectedEncoding = "none";
        if (allowTransparentDecompression && response.Content.Headers.ContentEncoding.Count > 0)
        {
            if (response.Content.Headers.ContentEncoding.Count > 1)
            {
                throw new InvalidDataException($"多重 HTTP Content-Encoding は安全のため自動展開の対象外です ({string.Join(",", response.Content.Headers.ContentEncoding)}): {remotePath}");
            }
            string enc = response.Content.Headers.ContentEncoding.First().Trim().ToLowerInvariant();
            if (enc is "gzip" or "deflate")
            {
                detectedEncoding = enc;
            }
            else if (!string.IsNullOrEmpty(enc) && enc != "identity")
            {
                throw new InvalidDataException($"未対応の HTTP Content-Encoding ({enc}) のため展開せずにフォールバックします: {remotePath}");
            }
        }
        bool decompressNow = detectedEncoding is "gzip" or "deflate";
        long wireContentLength = response.Content.Headers.ContentLength ?? -1;
        // 圧縮応答時の HTTP Content-Length は圧縮後サイズのため、元ファイル基準の進捗計算には既知の元ファイルサイズを用いる
        long totalLen = decompressNow ? expectedPlaintextSize : (wireContentLength >= 0 ? wireContentLength : expectedPlaintextSize);

        Stream rawNetStream;
        using (var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            streamCts.CancelAfter(idleTimeout);
            try
            {
                rawNetStream = await response.Content.ReadAsStreamAsync(streamCts.Token);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new IOException(
                    $"{protocolLabel} ダウンロードストリーム開始が {idleTimeout.TotalSeconds:0.#} 秒を超過したためタイムアウトしました ({remotePath})。",
                    new TimeoutException($"{protocolLabel} response stream open timeout after {idleTimeout.TotalSeconds:0.#}s: {remotePath}", ex));
            }
            finally
            {
                if (!streamCts.IsCancellationRequested)
                {
                    streamCts.CancelAfter(Timeout.InfiniteTimeSpan);
                }
            }
        }

        await using var countingWireStream = new CountingReadStream(rawNetStream);
        // P2-02 (v1.7.2): HTTP 標準の deflate (RFC 9110 / RFC 1950) は zlib ラップ形式のため ZLibStream を使用
        Stream readStream = detectedEncoding switch
        {
            "gzip" => new GZipStream(countingWireStream, CompressionMode.Decompress, leaveOpen: true),
            "deflate" => new ZLibStream(countingWireStream, CompressionMode.Decompress, leaveOpen: true),
            _ => countingWireStream
        };

        long plaintextBytes;
        try
        {
            using var localStream = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            plaintextBytes = await CopyStreamWithIdleReadTimeoutAsync(
                readStream, localStream, totalLen, localPath, remotePath, progress, idleTimeout, protocolLabel, ct);
        }
        finally
        {
            if (!ReferenceEquals(readStream, countingWireStream))
            {
                await readStream.DisposeAsync();
            }
        }

        // P2-06 (v1.7.3): 圧縮通信時の受信ワイヤーサイズと、展開後の元ファイルサイズの双方を独立検証
        if (decompressNow && wireContentLength >= 0 && countingWireStream.BytesRead != wireContentLength)
        {
            throw new IOException(
                $"{protocolLabel} 圧縮レスポンスの受信サイズが HTTP Content-Length と一致しません ({remotePath}, 受信: {countingWireStream.BytesRead:N0} B / 期待値: {wireContentLength:N0} B)。");
        }
        if (expectedPlaintextSize >= 0 && plaintextBytes != expectedPlaintextSize)
        {
            throw new IOException(
                $"{protocolLabel} ダウンロード後のファイルサイズが元ファイルサイズと一致しません ({remotePath}, 保存: {plaintextBytes:N0} B / 元サイズ: {expectedPlaintextSize:N0} B)。");
        }

        // P2-03 (v1.7.2): 圧縮対象・非圧縮対象にかかわらずすべての実ダウンロードを通知し、混在転送の学習漏れを根絶
        onCompressionStatsObserved?.Invoke(detectedEncoding, countingWireStream.BytesRead, plaintextBytes);
        return plaintextBytes;
    }

    internal static async Task<long> CopyStreamWithIdleReadTimeoutAsync(
        Stream netStream,
        Stream localStream,
        long totalLen,
        string localPath,
        string remotePath,
        IProgress<FtpProgress>? progress,
        TimeSpan idleReadTimeout,
        string protocolLabel,
        CancellationToken ct)
    {
        byte[] buffer = new byte[65536];
        long received = 0;
        var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                // ReadAsync 完了とタイマー発火が同時発生した場合でも誤タイムアウトしないよう再生成
                if (idleCts.IsCancellationRequested)
                {
                    idleCts.Dispose();
                    idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                }

                int read;
                idleCts.CancelAfter(idleReadTimeout);
                try
                {
                    read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), idleCts.Token);
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw new IOException(
                        $"{protocolLabel} ダウンロード中にデータ受信が {idleReadTimeout.TotalSeconds:0.#} 秒以上停止したためタイムアウトしました ({remotePath}, 受信済み: {received:N0} B)。",
                        new TimeoutException($"{protocolLabel} idle read timeout after {idleReadTimeout.TotalSeconds:0.#}s: {remotePath}", ex));
                }
                finally
                {
                    if (!idleCts.IsCancellationRequested)
                    {
                        idleCts.CancelAfter(Timeout.InfiniteTimeSpan);
                    }
                }

                if (read <= 0) break;

                await localStream.WriteAsync(buffer.AsMemory(0, read), ct);
                received += read;
                double pct = totalLen > 0 ? Math.Min(100.0, received * 100.0 / totalLen) : 0.0;
                progress?.Report(new FtpProgress(pct, received, 0, TimeSpan.Zero, localPath, remotePath, null));
            }

            if (totalLen >= 0 && received < totalLen)
            {
                throw new IOException(
                    $"{protocolLabel} ダウンロードが途中で終了しました ({remotePath}, 受信済み: {received:N0} B / 期待値: {totalLen:N0} B)。");
            }

            await localStream.FlushAsync(ct);
            return received;
        }
        finally
        {
            idleCts.Dispose();
        }
    }

    public const int DefaultMaxErrorBodyBytes = 64 * 1024;

    /// <summary>
    /// P2-01 (v0.9.7): エラー応答本文をアイドル読み取りタイムアウト＆最大バイト数上限付きで安全に読み取る。
    /// ・データ受信停止時は OperationCanceledException ではなく IOException (InnerException: TimeoutException) を送出する。
    /// ・ユーザー自身のキャンセル (ct.IsCancellationRequested) はそのまま OperationCanceledException として伝播させる。
    /// ・巨大エラー本文によるメモリ消費や無限読み取りを防ぐため maxBytes で打ち切る。
    /// </summary>
    public static Task<string> ReadBoundedStringWithIdleReadTimeoutAsync(
        HttpResponseMessage response,
        string context,
        string protocolLabel,
        CancellationToken ct,
        int maxBytes = DefaultMaxErrorBodyBytes,
        TimeSpan? idleReadTimeoutOverride = null)
        => ReadStringWithIdleReadTimeoutAsync(
            response, context, protocolLabel, ct, Math.Max(1024, maxBytes), idleReadTimeoutOverride, "エラー応答本文");

    public static async Task<string> ReadStringWithIdleReadTimeoutAsync(
        HttpResponseMessage response,
        string context,
        string protocolLabel,
        CancellationToken ct,
        int? maxBytes = null,
        TimeSpan? idleReadTimeoutOverride = null,
        string bodyLabel = "応答本文")
    {
        ct.ThrowIfCancellationRequested();
        if (response.Content == null) return "";

        TimeSpan idleTimeout = idleReadTimeoutOverride is { } ov && ov > TimeSpan.Zero ? ov : EffectiveIdleReadTimeout;
        int limit = maxBytes is { } mb && mb > 0 ? mb : int.MaxValue;

        Stream netStream;
        using (var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            openCts.CancelAfter(idleTimeout);
            try
            {
                netStream = await response.Content.ReadAsStreamAsync(openCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new IOException(
                    $"{protocolLabel} {bodyLabel}ストリームの開始が {idleTimeout.TotalSeconds:0.#} 秒を超過したためタイムアウトしました ({context})。",
                    new TimeoutException($"{protocolLabel} {bodyLabel} stream open timeout after {idleTimeout.TotalSeconds:0.#}s: {context}", ex));
            }
            finally
            {
                if (!openCts.IsCancellationRequested)
                {
                    openCts.CancelAfter(Timeout.InfiniteTimeSpan);
                }
            }
        }

        await using (netStream)
        using (var ms = new MemoryStream())
        {
            byte[] buffer = new byte[Math.Min(16384, limit)];
            var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                while (ms.Length < limit)
                {
                    ct.ThrowIfCancellationRequested();

                    if (idleCts.IsCancellationRequested)
                    {
                        idleCts.Dispose();
                        idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    }

                    int remaining = limit == int.MaxValue ? buffer.Length : (int)Math.Min(buffer.Length, limit - ms.Length);
                    int read;
                    idleCts.CancelAfter(idleTimeout);
                    try
                    {
                        read = await netStream.ReadAsync(buffer.AsMemory(0, remaining), idleCts.Token);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                    {
                        throw new IOException(
                            $"{protocolLabel} {bodyLabel}の受信が {idleTimeout.TotalSeconds:0.#} 秒以上停止したためタイムアウトしました ({context})。",
                            new TimeoutException($"{protocolLabel} {bodyLabel} idle read timeout after {idleTimeout.TotalSeconds:0.#}s: {context}", ex));
                    }
                    finally
                    {
                        if (!idleCts.IsCancellationRequested)
                        {
                            idleCts.CancelAfter(Timeout.InfiniteTimeSpan);
                        }
                    }

                    if (read <= 0) break;
                    ms.Write(buffer, 0, read);
                }
            }
            finally
            {
                idleCts.Dispose();
            }

            return DecodeBufferedHttpBodyString(ms.GetBuffer(), (int)ms.Length, response.Content.Headers.ContentType);
        }
    }

    /// <summary>
    /// P2-01 (v0.9.9): 受信済み HTTP 応答バイト列を BOM および Content-Type の charset に従って正しくデコードする。
    /// ・UTF-8 / UTF-8 BOM / UTF-16 LE / UTF-16 BE / UTF-32 および各種 charset (ISO-8859-1 / Shift_JIS 等) に対応。
    /// ・BOM バイト列は除去して返すため、XDocument.Parse 等での XML 解析が charset 指定の有無を問わず確実に成功する。
    /// </summary>
    internal static string DecodeBufferedHttpBodyString(byte[] bytes, int length, MediaTypeHeaderValue? contentType)
    {
        if (bytes == null || length <= 0) return "";
        int count = Math.Min(length, bytes.Length);

        // 1) BOM 検出を最優先（RFC 2781 / RFC 7303 / XML 1.0 準拠: charset=utf-16 + BE BOM の組合せや UTF-8 BOM 除去も正確に処理）
        if (count >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
        {
            return new UTF32Encoding(bigEndian: true, byteOrderMark: false).GetString(bytes, 4, count - 4);
        }
        if (count >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            return new UTF32Encoding(bigEndian: false, byteOrderMark: false).GetString(bytes, 4, count - 4);
        }
        if (count >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, count - 3);
        }
        if (count >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, count - 2);
        }
        if (count >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, count - 2);
        }

        // 2) BOM なしの場合、Content-Type ヘッダーの charset を尊重
        string? rawCharSet = contentType?.CharSet;
        if (!string.IsNullOrWhiteSpace(rawCharSet))
        {
            string cleanCharSet = rawCharSet.Trim().Trim('"').Trim();
            if (!string.IsNullOrEmpty(cleanCharSet))
            {
                Encoding? enc = TryResolveHttpCharsetEncoding(cleanCharSet);
                if (enc != null)
                {
                    return enc.GetString(bytes, 0, count);
                }
            }
        }

        // 3) BOM・charset ともに未指定でも XML 宣言の先頭パターンから BOM なし UTF-16 XML を検出
        if (count >= 4 && bytes[0] == 0x00 && bytes[1] == 0x3C && bytes[2] == 0x00 && bytes[3] == 0x3F)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 0, count);
        }
        if (count >= 4 && bytes[0] == 0x3C && bytes[1] == 0x00 && bytes[2] == 0x3F && bytes[3] == 0x00)
        {
            return Encoding.Unicode.GetString(bytes, 0, count);
        }

        return Encoding.UTF8.GetString(bytes, 0, count);
    }

    private static Encoding? TryResolveHttpCharsetEncoding(string charset)
    {
        if (charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase) || charset.Equals("utf8", StringComparison.OrdinalIgnoreCase))
            return Encoding.UTF8;
        if (charset.Equals("utf-16le", StringComparison.OrdinalIgnoreCase) || charset.Equals("utf-16", StringComparison.OrdinalIgnoreCase))
            return Encoding.Unicode;
        if (charset.Equals("utf-16be", StringComparison.OrdinalIgnoreCase))
            return Encoding.BigEndianUnicode;

        try
        {
            return Encoding.GetEncoding(charset);
        }
        catch (ArgumentException)
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding(charset);
            }
            catch
            {
                return null;
            }
        }
    }
}

internal sealed class ProgressStreamContent : HttpContent
{
    private readonly Stream _source;
    private readonly long _totalLength;
    private readonly IProgress<FtpProgress>? _progress;
    private readonly Action? _onWriteStarting;
    private readonly Action? _onWriteCompleted;
    private readonly Action? _onBodyCompleted;
    private const int BufferSize = 65536;

    public ProgressStreamContent(
        Stream source,
        long totalLength,
        IProgress<FtpProgress>? progress,
        Action? onWriteStarting = null,
        Action? onWriteCompleted = null,
        Action? onBodyCompleted = null)
    {
        _source = source;
        _totalLength = Math.Max(0, totalLength);
        _progress = progress;
        _onWriteStarting = onWriteStarting;
        _onWriteCompleted = onWriteCompleted;
        _onBodyCompleted = onBodyCompleted;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        => SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        if (_source.CanSeek) _source.Position = 0;
        byte[] buffer = new byte[BufferSize];
        long totalSent = 0;
        while (true)
        {
            // ローカルディスク読込中はネットワーク送信アイドルタイマーを一時停止
            _onWriteCompleted?.Invoke();
            int read = await _source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
            if (read <= 0) break;

            // 各チャンクのネットワーク送信に対してアイドル送信タイムアウトを適用
            _onWriteStarting?.Invoke();
            await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            _onWriteCompleted?.Invoke();

            totalSent += read;
            double pct = _totalLength > 0 ? Math.Min(100.0, totalSent * 100.0 / _totalLength) : 100.0;
            _progress?.Report(new FtpProgress(pct, totalSent, 0, TimeSpan.Zero, "", "", null));
        }
        _onWriteStarting?.Invoke();
        await stream.FlushAsync(cancellationToken);
        _onBodyCompleted?.Invoke();
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _totalLength;
        return true;
    }
}

internal sealed class FtpRemoteStorageClient : IRemoteStorageClient
{
    internal enum FtpChmodProbeStatus
    {
        RegularEntry,
        SymbolicLink,
        NotFound,
        PermissionDenied,
        Unverifiable,
        Ambiguous,
        TypeMismatch
    }

    internal readonly record struct FtpChmodProbeOutcome(
        FtpChmodProbeStatus Status,
        int? LiveSpecialBits,
        string? ErrorMessage,
        bool IsDirectory = false,
        RemotePermissions? LivePermissions = null);

    internal sealed class FtpChmodDirCache
    {
        internal sealed class CachedParentListing
        {
            public required bool Succeeded { get; init; }
            public Dictionary<string, (int Count, FtpListItem Item)>? Entries { get; init; }
            public bool IsPermissionDenied { get; init; }
            public string? ErrorMessage { get; init; }
        }

        private readonly Dictionary<(string ParentDir, FtpListOption Option), CachedParentListing> _cache = new();

        public bool TryGet(string parentDir, FtpListOption option, out CachedParentListing entry)
            => _cache.TryGetValue((parentDir, option), out entry!);

        public void Set(string parentDir, FtpListOption option, CachedParentListing entry)
            => _cache[(parentDir, option)] = entry;

        public void Clear() => _cache.Clear();
    }

    private sealed class FtpChmodScopeHandle : IDisposable
    {
        private readonly FtpRemoteStorageClient _owner;
        private bool _disposed;
        public FtpChmodScopeHandle(FtpRemoteStorageClient owner) => _owner = owner;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _owner._activeChmodCache = null;
        }
    }

    internal enum FtpRemoteSha256Support
    {
        Unknown = 0,
        RfcHashSha256 = 1,
        XSha256 = 2,
        Unsupported = 3
    }

    private FtpRemoteSha256Support _remoteSha256Support = FtpRemoteSha256Support.Unknown;
    private FtpChmodDirCache? _activeChmodCache;
    private bool _mlstConfirmedWorking;
    private Action<string, TimeSpan>? _onProtocolCommand;
    private sealed class FtpWireTelemetryLogger : IFtpLogger
    {
        private Action<int, int, int, int>? _wireObserver;
        private Action<int, int, int>? _legacyObserver;
        private Action<string, int, TimeSpan>? _detailObserver;
        private Action<WireCommandObservation>? _obsObserver;
        private Action<string>? _activeUploadCommandGuard;
        private string _lastCommandVerb = "";
        private long _lastCommandStartTs;
        private TimeSpan _lastInitialReplyWait = TimeSpan.Zero;
        private bool _sawInitialReply;
        private int _totalCommands;
        private int _totalReplies;
        private int _successReplies;
        private int _transientErrorReplies;
        private int _permanentErrorReplies;

        public int TotalCommands => Volatile.Read(ref _totalCommands);
        public int TotalReplies => Volatile.Read(ref _totalReplies);
        public int SuccessReplies => Volatile.Read(ref _successReplies);
        public int TransientErrorReplies => Volatile.Read(ref _transientErrorReplies);
        public int PermanentErrorReplies => Volatile.Read(ref _permanentErrorReplies);

        public void SetObservers(
            Action<int, int, int, int>? wireObserver,
            Action<int, int, int>? legacyObserver,
            Action<string, int, TimeSpan>? detailObserver = null,
            Action<WireCommandObservation>? obsObserver = null)
        {
            _wireObserver = wireObserver;
            _legacyObserver = legacyObserver;
            _detailObserver = detailObserver;
            _obsObserver = obsObserver;
        }

        public void SetActiveUploadCommandGuard(Action<string>? guard)
            => Volatile.Write(ref _activeUploadCommandGuard, guard);

        private static string ExtractCommandVerb(ReadOnlySpan<char> cmdSpan)
        {
            cmdSpan = cmdSpan.TrimStart();
            if (cmdSpan.IsEmpty) return "CMD";
            int sp = cmdSpan.IndexOf(' ');
            ReadOnlySpan<char> first = sp > 0 ? cmdSpan[..sp] : cmdSpan;
            string verb = first.ToString().ToUpperInvariant();
            if (verb == "SITE" && sp > 0)
            {
                ReadOnlySpan<char> sub = cmdSpan[(sp + 1)..].TrimStart();
                int sp2 = sub.IndexOf(' ');
                ReadOnlySpan<char> second = sp2 > 0 ? sub[..sp2] : sub;
                if (!second.IsEmpty) return $"SITE {second.ToString().ToUpperInvariant()}";
            }
            return verb;
        }

        public void Log(FtpLogEntry entry)
        {
            string? msg = entry.Message;
            if (string.IsNullOrEmpty(msg)) return;
            if (msg.StartsWith("Command:", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _totalCommands);
                var uploadGuard = Volatile.Read(ref _activeUploadCommandGuard);
                string? extractedVerb = null;
                if (_detailObserver != null || _obsObserver != null || uploadGuard != null)
                {
                    extractedVerb = ExtractCommandVerb(msg.AsSpan(8));
                }
                if (_detailObserver != null || _obsObserver != null)
                {
                    _lastCommandVerb = extractedVerb!;
                    _lastCommandStartTs = Stopwatch.GetTimestamp();
                    _lastInitialReplyWait = TimeSpan.Zero;
                    _sawInitialReply = false;
                    _obsObserver?.Invoke(new WireCommandObservation(
                        _lastCommandVerb, IsCommandSent: true, ReplyCode: 0, IsFinalReply: false,
                        InitialReplyWait: TimeSpan.Zero, TotalCompletionWait: TimeSpan.Zero));
                }
                _wireObserver?.Invoke(1, 0, 0, 0);
                if (uploadGuard != null && extractedVerb != null)
                {
                    uploadGuard(extractedVerb);
                }
                return;
            }
            if (msg.StartsWith("Response:", StringComparison.Ordinal))
            {
                ReadOnlySpan<char> rest = msg.AsSpan(9).TrimStart();
                if (rest.Length >= 3 &&
                    char.IsAsciiDigit(rest[0]) &&
                    char.IsAsciiDigit(rest[1]) &&
                    char.IsAsciiDigit(rest[2]) &&
                    (rest.Length == 3 || rest[3] == ' '))
                {
                    int code = (rest[0] - '0') * 100 + (rest[1] - '0') * 10 + (rest[2] - '0');
                    bool isFinal = code < 100 || code >= 200;
                    int succ = 0, trans = 0, perm = 0;
                    char first = rest[0];
                    if (first == '4') { trans = 1; Interlocked.Increment(ref _transientErrorReplies); }
                    else if (first == '5') { perm = 1; Interlocked.Increment(ref _permanentErrorReplies); }
                    else { succ = 1; Interlocked.Increment(ref _successReplies); }
                    Interlocked.Increment(ref _totalReplies);
                    _wireObserver?.Invoke(0, succ, trans, perm);
                    _legacyObserver?.Invoke(1, 0, 0);
                    if (_detailObserver != null || _obsObserver != null)
                    {
                        string verb = string.IsNullOrEmpty(_lastCommandVerb) ? "REPLY" : _lastCommandVerb;
                        long startTs = _lastCommandStartTs;
                        TimeSpan elapsed = startTs > 0 ? Stopwatch.GetElapsedTime(startTs) : TimeSpan.Zero;
                        if (!_sawInitialReply)
                        {
                            _lastInitialReplyWait = elapsed;
                            _sawInitialReply = true;
                        }
                        _obsObserver?.Invoke(new WireCommandObservation(
                            verb, IsCommandSent: false, ReplyCode: code, IsFinalReply: isFinal,
                            InitialReplyWait: _lastInitialReplyWait, TotalCompletionWait: elapsed));
                        if (isFinal)
                        {
                            _detailObserver?.Invoke(verb, code, elapsed);
                        }
                    }
                }
            }
        }
    }

    private readonly FtpWireTelemetryLogger _wireLogger = new();
    private Action<int, int, int>? _onAutoCommandTelemetry;
    private Action<int, int, int, int>? _onWireFtpTraffic;
    private Action<AutoCommandEventKind>? _onAutoCommandEvent;
    private Action<string, int, TimeSpan>? _onWireCommandDetail;
    private Action<WireCommandObservation>? _onWireCommandObservation;
    private AutoCommand2SessionContext? _autoCommand2Ctx;
    internal int ObservedWireCommandCount => _wireLogger.TotalCommands;
    internal int ObservedWireReplyCount => _wireLogger.TotalReplies;
    private TimeSpan? _lastConnectSetupDuration;
    private TimeSpan? _minObservedCommandRoundTrip;
    internal bool HasActiveChmodCache => _activeChmodCache != null;
    internal bool IsMlstConfirmedWorking => _mlstConfirmedWorking;
    internal void MarkMlstConfirmedWorking() => _mlstConfirmedWorking = true;
    public TimeSpan? LastConnectSetupDuration => _lastConnectSetupDuration;
    public TimeSpan? MinObservedCommandRoundTrip => _minObservedCommandRoundTrip;
    public AsyncFtpClient InnerClient { get; private set; }

    public void AttachCommandDiagnosticObserver(Action<string, TimeSpan>? onProtocolCommand)
        => _onProtocolCommand = onProtocolCommand;

    public void AttachAutoCommandTelemetryObserver(Action<int, int, int>? onAutoCommandTelemetry)
    {
        _onAutoCommandTelemetry = onAutoCommandTelemetry;
        _wireLogger.SetObservers(_onWireFtpTraffic, _onAutoCommandTelemetry, _onWireCommandDetail, _onWireCommandObservation);
    }

    public void AttachWireFtpTrafficObserver(Action<int, int, int, int>? onWireFtpTraffic)
    {
        _onWireFtpTraffic = onWireFtpTraffic;
        _wireLogger.SetObservers(_onWireFtpTraffic, _onAutoCommandTelemetry, _onWireCommandDetail, _onWireCommandObservation);
    }

    public void AttachWireCommandDetailObserver(Action<string, int, TimeSpan>? onWireCommandDetail)
    {
        _onWireCommandDetail = onWireCommandDetail;
        _wireLogger.SetObservers(_onWireFtpTraffic, _onAutoCommandTelemetry, _onWireCommandDetail, _onWireCommandObservation);
    }

    public void AttachWireCommandObservationObserver(Action<WireCommandObservation>? onWireCommandObservation)
    {
        _onWireCommandObservation = onWireCommandObservation;
        _wireLogger.SetObservers(_onWireFtpTraffic, _onAutoCommandTelemetry, _onWireCommandDetail, _onWireCommandObservation);
    }

    public void AttachAutoCommand2Context(AutoCommand2SessionContext? context)
        => _autoCommand2Ctx = context;

    public void AttachAutoCommandEventObserver(Action<AutoCommandEventKind>? onAutoCommandEvent)
        => _onAutoCommandEvent = onAutoCommandEvent;

    private void EmitAutoCommandEvent(AutoCommandEventKind kind)
    {
        _onAutoCommandEvent?.Invoke(kind);
        if (_onAutoCommandTelemetry != null)
        {
            if (kind == AutoCommandEventKind.NoCheckSucceeded) _onAutoCommandTelemetry(0, 1, 0);
            else if (kind is AutoCommandEventKind.RawMlstSucceeded or AutoCommandEventKind.RawMlstNotFound) _onAutoCommandTelemetry(0, 0, 1);
        }
    }

    private void RecordCmd(string cmd, Stopwatch sw)
    {
        sw.Stop();
        TimeSpan dur = sw.Elapsed;
        if (cmd is "EXIST" or "VERIFY" or "MKD" or "RNTO" or "LIST" or "NOOP")
        {
            if (!_minObservedCommandRoundTrip.HasValue || dur < _minObservedCommandRoundTrip.Value)
            {
                _minObservedCommandRoundTrip = dur;
            }
        }
        _onProtocolCommand?.Invoke(cmd, dur);
    }

    public IDisposable BeginChmodOperationScope()
    {
        _activeChmodCache = new FtpChmodDirCache();
        return new FtpChmodScopeHandle(this);
    }

    public void ResetChmodOperationScopeCache()
    {
        // P2-03 (v1.1.32): 再接続後の新クライアントインスタンスでも確実に CHMOD スコープキャッシュを再作成・有効化する
        if (_activeChmodCache == null) _activeChmodCache = new FtpChmodDirCache();
        else _activeChmodCache.Clear();
    }

    public FtpRemoteStorageClient(FtpConnectionInfo info)
    {
        InnerClient = FtpTransferEngine.CreateRawFtpClient(info);
        InnerClient.Logger = _wireLogger;
    }

    public bool IsConnected => InnerClient.IsConnected;
    public bool SupportsChmod => true;
    public string EstablishedProtocolSummary => $"{InnerClient.Config.EncryptionMode} / {InnerClient.Config.DataConnectionType}";
    public string? ServerSystemType
    {
        get
        {
            try { return InnerClient.SystemType; }
            catch { return null; }
        }
    }
    public FtpEncryptionMode? EstablishedFtpEncryptionMode => InnerClient.Config.EncryptionMode;

    public async Task<FtpProfile?> ConnectAsync(
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        CancellationToken ct,
        FtpEncryptionMode? lockedEncryptionMode = null,
        Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null,
        Action<string>? log = null,
        Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? confirmPlaintextFallback = null)
    {
        var setupSw = Stopwatch.StartNew();
        var (activeClient, profile) = await FtpTransferEngine.ConnectRawFtpClientWithFreshAutoAsync(
            InnerClient, info, cachedProfile, ct, lockedEncryptionMode, log, confirmPlaintextFallback);
        setupSw.Stop();
        _lastConnectSetupDuration = setupSw.Elapsed;
        if (!ReferenceEquals(activeClient, InnerClient))
        {
            try { await InnerClient.DisposeAsync(); } catch { }
            InnerClient = activeClient;
            InnerClient.Logger = _wireLogger;
            _mlstConfirmedWorking = false;
        }
        return profile;
    }

    public async Task SendKeepAliveAsync(CancellationToken ct)
    {
        var reply = await InnerClient.Execute("NOOP", ct);
        if (!reply.Success)
        {
            throw new IOException($"NOOP failed: {reply.Code} {reply.Message}");
        }
    }

    public async Task<FtpListItem[]> GetListingAsync(string remotePath, FtpListOption options, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var items = await InnerClient.GetListing(remotePath, options, ct);
        RecordCmd("LIST", sw);
        return items;
    }

    public async Task<FtpListItem[]> GetListingStrictAsync(string remotePath, FtpListOption options, CancellationToken ct)
    {
        InnerClient.LastReplies?.Clear();
        var sw = Stopwatch.StartNew();
        var items = await InnerClient.GetListing(remotePath, options, ct) ?? Array.Empty<FtpListItem>();
        RecordCmd("LIST", sw);
        return await FtpTransferEngine.ValidateAndFinalizeFtpListingOutcomeAsync(
            remotePath,
            items,
            () => FtpTransferEngine.ValidateFluentFtpListingClientOutcome(InnerClient, items.Length, throwProtocolRejectionOn5xx: true),
            (dir, tok) => InnerClient.DirectoryExists(dir, tok),
            ct);
    }

    /// <summary>
    /// P2-02 (v1.1.35): 再帰 CHMOD 用のディレクトリ列挙。
    /// ・MLSD 対応サーバーでは MLSD (FtpListOption.Auto) を使用（RFC 3659 によりドットファイルを含む全件を返す）。
    /// ・MLSD 非対応サーバーでは LIST -a (ForceList | AllFiles) を優先試行して隠しファイル・隠しフォルダを取りこぼさない。
    /// ・LIST -a がサーバーに拒否された場合のみ通常 LIST (ForceList) へフォールバックし、隠し項目未検証の警告を通知する。
    /// </summary>
    internal static async Task<FtpListItem[]> GetFtpListingForRecursiveChmodCoreAsync(
        string dirPath,
        bool supportsMlsd,
        Func<string, FtpListOption, CancellationToken, Task<FtpListItem[]>> listWithOptionAsync,
        Action<string>? onWarning,
        CancellationToken ct)
    {
        static FtpListItem[] DedupItems(FtpListItem[] raw)
        {
            if (raw.Length <= 1) return raw;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var list = new List<FtpListItem>(raw.Length);
            foreach (var it in raw)
            {
                if (it == null || string.IsNullOrEmpty(it.Name) || it.Name is "." or "..") continue;
                if (seen.Add(it.Name)) list.Add(it);
            }
            return list.ToArray();
        }

        static bool IsServer5xxListRejection(Exception ex)
        {
            if (FtpTransferEngine.IsFtpProtocolRejection(ex)) return true;
            if (ex is IOException && !string.IsNullOrEmpty(ex.Message))
            {
                // ValidateAutoConnectListingOutcome が FluentFTP 吸収済み 5xx 応答から生成した IOException もフォールバック対象とする
                int paren = ex.Message.IndexOf("(5", StringComparison.Ordinal);
                if (paren >= 0 && paren + 3 < ex.Message.Length &&
                    char.IsDigit(ex.Message[paren + 2]) && char.IsDigit(ex.Message[paren + 3]))
                {
                    return true;
                }
            }
            return false;
        }

        if (supportsMlsd)
        {
            try
            {
                var mlsdItems = await listWithOptionAsync(dirPath, FtpListOption.Auto, ct);
                return DedupItems(mlsdItems);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsServer5xxListRejection(ex))
            {
                // MLSD が拒否されたサーバーでは LIST -a -> LIST へフォールバック
            }
        }

        try
        {
            var allItems = DedupItems(await listWithOptionAsync(dirPath, FtpListOption.ForceList | FtpListOption.AllFiles, ct));
            if (allItems.Length > 0)
            {
                return allItems;
            }

            try
            {
                var plainCheck = DedupItems(await listWithOptionAsync(dirPath, FtpListOption.ForceList, ct));
                if (plainCheck.Length > 0)
                {
                    onWarning?.Invoke(LocalizationManager.T("chmod.warn_hidden_unverified", dirPath));
                    return plainCheck;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch { }

            return allItems;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsServer5xxListRejection(ex))
        {
            var plainItems = await listWithOptionAsync(dirPath, FtpListOption.ForceList, ct);
            onWarning?.Invoke(LocalizationManager.T("chmod.warn_hidden_unverified", dirPath));
            return DedupItems(plainItems);
        }
    }

    public Task<FtpListItem[]> GetListingAllEntriesStrictAsync(string remotePath, Action<string>? onWarning, CancellationToken ct)
    {
        bool supportsMlsd = false;
        try { supportsMlsd = InnerClient.HasFeature(FtpCapability.MLST); } catch { }
        return GetFtpListingForRecursiveChmodCoreAsync(remotePath, supportsMlsd, GetListingStrictAsync, onWarning, ct);
    }

    public Task<FtpListItem[]> GetListingForRecursiveChmodAsync(string remotePath, Action<string>? onWarning, CancellationToken ct)
        => GetListingAllEntriesStrictAsync(remotePath, onWarning, ct);

    internal static FtpListOption[] BuildFtpChmodProbeOptions(string entryName)
        => entryName.StartsWith('.')
            ? new[] { FtpListOption.ForceList | FtpListOption.AllFiles, FtpListOption.ForceList }
            : new[] { FtpListOption.ForceList, FtpListOption.ForceList | FtpListOption.AllFiles };

    private static bool IsFtpListItemSymlink(FtpListItem item)
    {
        if (item.Type == FtpObjectType.Link) return true;
        string rawPerm = (item.RawPermissions ?? "").Trim();
        if (rawPerm.Length == 10 && rawPerm[0] == 'l') return true;
        string rawLine = (item.Input ?? "").TrimStart();
        if (rawLine.Length >= 10 && rawLine[0] == 'l' &&
            (rawLine[1] is 'r' or '-') && (rawLine[2] is 'w' or '-') && (rawLine[3] is 'x' or 's' or 'S' or '-'))
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// P2-01 / P2-02 / P2-04 (v1.1.31): FTP/FTPS の CHMOD 適用前検証コア。
    /// ・MLSD だけに依存せず、フラグなし LIST (ForceList) および LIST -a (ForceList | AllFiles) を優先実行して
    ///   シンボリックリンク種別と最新の特殊権限 (SetUID/SetGID/Sticky) を正確に取得する。
    /// ・同一 CHMOD 操作内では FtpChmodDirCache により親ディレクトリ一覧を O(1) 再利用する。
    /// </summary>
    internal static async Task<FtpChmodProbeOutcome> ProbeFtpEntryForChmodCoreAsync(
        string exactPath,
        Func<string, FtpListOption, CancellationToken, Task<FtpListItem[]>> listWithOptionAsync,
        CancellationToken ct,
        FtpChmodDirCache? cache = null,
        bool bypassCacheRead = false)
    {
        if (exactPath == "/")
        {
            return new FtpChmodProbeOutcome(FtpChmodProbeStatus.Unverifiable, null, "ルートディレクトリ (/) は対象外です。");
        }
        int slash = exactPath.LastIndexOf('/');
        string parentDir = slash > 0 ? exactPath[..slash] : "/";
        string name = exactPath[(slash + 1)..];

        FtpListOption[] probeOptions = BuildFtpChmodProbeOptions(name);
        bool anyListSucceeded = false;
        bool sawPermissionDenied = false;
        string? lastError = null;

        foreach (var opt in probeOptions)
        {
            FtpChmodDirCache.CachedParentListing dirResult;
            bool cacheHit = false;
            if (!bypassCacheRead && cache != null && cache.TryGet(parentDir, opt, out var anyHit))
            {
                dirResult = anyHit;
                cacheHit = true;
            }
            else
            {
                dirResult = null!;
            }

            if (!cacheHit)
            {
                try
                {
                    var items = await listWithOptionAsync(parentDir, opt, ct);
                    if (bypassCacheRead)
                    {
                        // P2-03 (v1.1.35): 更新直前の最新確認では親全体を再辞書化せず、対象名だけの O(1) メモリ線形照合と重複検知を行う
                        int matchCount = 0;
                        FtpListItem? matchedItem = null;
                        foreach (var it in items)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (it == null || string.IsNullOrEmpty(it.Name) || it.Name is "." or "..") continue;
                            if (string.Equals(it.Name, name, StringComparison.Ordinal))
                            {
                                matchCount++;
                                matchedItem ??= it;
                            }
                        }

                        anyListSucceeded = true;
                        if (matchCount == 0 || matchedItem == null)
                        {
                            continue;
                        }
                        if (matchCount > 1)
                        {
                            return new FtpChmodProbeOutcome(
                                FtpChmodProbeStatus.Ambiguous,
                                null,
                                $"親フォルダ ({parentDir}) 内に同名エントリ '{name}' が複数存在するため安全のため中止しました。");
                        }
                        if (IsFtpListItemSymlink(matchedItem))
                        {
                            return new FtpChmodProbeOutcome(FtpChmodProbeStatus.SymbolicLink, null, null);
                        }
                        bool matchedIsDir = matchedItem.Type == FtpObjectType.Directory;
                        bool hasMatchedPerms = RemotePermissionHelper.TryExtractFromFtpListItem(matchedItem, out var matchedPerms);
                        int? matchedSpecial = hasMatchedPerms ? matchedPerms.Special : null;
                        return new FtpChmodProbeOutcome(FtpChmodProbeStatus.RegularEntry, matchedSpecial, null, IsDirectory: matchedIsDir, LivePermissions: hasMatchedPerms ? matchedPerms : null);
                    }

                    var map = new Dictionary<string, (int Count, FtpListItem Item)>(StringComparer.Ordinal);
                    foreach (var it in items)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (it == null || string.IsNullOrEmpty(it.Name) || it.Name is "." or "..") continue;
                        if (map.TryGetValue(it.Name, out var existing))
                        {
                            map[it.Name] = (existing.Count + 1, existing.Item);
                        }
                        else
                        {
                            map[it.Name] = (1, it);
                        }
                    }
                    dirResult = new FtpChmodDirCache.CachedParentListing
                    {
                        Succeeded = true,
                        Entries = map,
                        IsPermissionDenied = false,
                        ErrorMessage = null
                    };
                    // P2-02 (v1.1.32): 正常に取得できた親一覧のみキャッシュし、一時的な通信エラーは後続へ残さない
                    cache?.Set(parentDir, opt, dirResult);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    bool permDenied = ex.Message.Contains("550", StringComparison.Ordinal) &&
                                      (ex.Message.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
                                       ex.Message.Contains("permission", StringComparison.OrdinalIgnoreCase));
                    dirResult = new FtpChmodDirCache.CachedParentListing
                    {
                        Succeeded = false,
                        Entries = null,
                        IsPermissionDenied = permDenied,
                        ErrorMessage = ex.Message
                    };
                }
            }

            if (!dirResult.Succeeded || dirResult.Entries == null)
            {
                if (dirResult.IsPermissionDenied) sawPermissionDenied = true;
                lastError = dirResult.ErrorMessage;
                continue;
            }

            anyListSucceeded = true;
            if (!dirResult.Entries.TryGetValue(name, out var found))
            {
                continue;
            }

            if (found.Count > 1)
            {
                return new FtpChmodProbeOutcome(
                    FtpChmodProbeStatus.Ambiguous,
                    null,
                    $"親フォルダ ({parentDir}) 内に同名エントリ '{name}' が複数存在するため安全のため中止しました。");
            }

            if (IsFtpListItemSymlink(found.Item))
            {
                return new FtpChmodProbeOutcome(FtpChmodProbeStatus.SymbolicLink, null, null);
            }

            bool isDir = found.Item.Type == FtpObjectType.Directory;
            bool hasLivePerms = RemotePermissionHelper.TryExtractFromFtpListItem(found.Item, out var livePerms);
            int? liveSpecial = hasLivePerms ? livePerms.Special : null;
            return new FtpChmodProbeOutcome(FtpChmodProbeStatus.RegularEntry, liveSpecial, null, IsDirectory: isDir, LivePermissions: hasLivePerms ? livePerms : null);
        }

        if (anyListSucceeded)
        {
            return new FtpChmodProbeOutcome(FtpChmodProbeStatus.NotFound, null, $"対象が見つかりません: {exactPath}");
        }

        if (sawPermissionDenied)
        {
            return new FtpChmodProbeOutcome(
                FtpChmodProbeStatus.PermissionDenied,
                null,
                $"親フォルダ ({parentDir}) の LIST 取得権限がないため対象種別を確認できませんでした ({lastError})。");
        }

        return new FtpChmodProbeOutcome(
            FtpChmodProbeStatus.Unverifiable,
            null,
            $"対象 ({exactPath}) の最新種別・属性をサーバーの LIST 応答から確認できないため、リンク誤変更および属性破損を防ぐ目的で中止しました ({lastError ?? "LIST unavailable"})。");
    }

    /// <summary>
    /// P2-01 (v1.1.33): 単項目 LIST 応答が「対象自身」であることを厳密に検証する。
    /// フォルダ "/dir" に対する LIST が配下の同名子ファイル "/dir/dir" を返した場合、FullName は "/dir/dir" となり
    /// exactPath ("/dir") と一致しないため、名前一致だけで採用せず必ず親一覧確認へフォールバックさせる。
    /// </summary>
    internal static bool MatchesSingleItemListEntry(FtpListItem item, string exactPath)
    {
        if (string.IsNullOrEmpty(item.FullName)) return false;
        try
        {
            string itemExact = FtpTransferEngine.ValidateExactRemotePath(item.FullName);
            return string.Equals(itemExact, exactPath, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// P3-01 (v1.1.34): MLST (GetObjectInfo) により対象がディレクトリでないこと (type=file) を事前確認できた場合に限り、
    /// FluentFTP 52.1.0 が単項目 LIST "/dir/example.txt" の 1 行応答 "example.txt" に対して生成する
    /// FullName == "/dir/example.txt/example.txt" 形式を対象ファイル自身の応答として安全に受理する。
    /// </summary>
    internal static bool MatchesFluentFtpConfirmedSingleFileListEntry(FtpListItem item, string exactPath, string leafName)
    {
        if (MatchesSingleItemListEntry(item, exactPath)) return true;
        if (!string.Equals(item.Name, leafName, StringComparison.Ordinal)) return false;
        if (string.IsNullOrEmpty(item.FullName)) return true;
        try
        {
            string itemExact = FtpTransferEngine.ValidateExactRemotePath(item.FullName);
            string fluentCombined = exactPath.TrimEnd('/') + "/" + leafName;
            return string.Equals(itemExact, fluentCombined, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// P2-03 (v1.1.35): MLST 単体応答 (GetObjectInfo) から、種別・リンク・4 桁特殊権限まで確実に確定できるかを判定する。
    /// ・UNIX.mode=XXXX（4 桁 8 進数）または 9/10 文字シンボリック表記を含むサーバー（ProFTPD / Pure-FTPd 等）では、
    ///   ファイルだけでなくディレクトリも単体 MLST 1 回 (O(1)) で最新属性とリンク種別を確定でき、親一覧の再取得を回避できる。
    /// ・UNIX.mode を省略するサーバー（pyftpdlib 等）や 3 桁のみの応答は false を返し、後続の LIST 検証へ安全にフォールバックする。
    /// </summary>
    internal static bool TryExtractReliableSingleItemMlstProbe(
        FtpListItem? mlstItem,
        out bool isSymlink,
        out bool isDirectory,
        out int? liveSpecialBits)
    {
        isSymlink = false;
        isDirectory = false;
        liveSpecialBits = null;
        if (mlstItem == null) return false;

        if (IsFtpListItemSymlink(mlstItem))
        {
            isSymlink = true;
            return true;
        }

        if (mlstItem.Type is not (FtpObjectType.File or FtpObjectType.Directory))
        {
            return false;
        }

        // 1) シンボリック表記 (drwxr-sr-x / -rwsr-xr-x 等) が得られている場合
        if (RemotePermissionHelper.TryParseSymbolicMode(mlstItem.RawPermissions, out var symPerms))
        {
            isDirectory = mlstItem.Type == FtpObjectType.Directory;
            liveSpecialBits = symPerms.Special;
            return true;
        }

        // 2) MLST 生行 (Input) に 4 桁の UNIX.mode=XXXX が明示されている場合（0000〜7777）
        string rawInput = mlstItem.Input ?? "";
        if (!string.IsNullOrEmpty(rawInput))
        {
            int idx = rawInput.IndexOf("UNIX.mode=", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                int valStart = idx + "UNIX.mode=".Length;
                int valEnd = rawInput.IndexOf(';', valStart);
                string modeToken = (valEnd >= 0 ? rawInput[valStart..valEnd] : rawInput[valStart..]).Trim();
                if (modeToken.Length == 4 &&
                    RemotePermissionHelper.TryParseOctalMode(modeToken, out var mlstModePerms, out bool hasExplicitSpecial) &&
                    hasExplicitSpecial)
                {
                    isDirectory = mlstItem.Type == FtpObjectType.Directory;
                    liveSpecialBits = mlstModePerms.Special;
                    return true;
                }
            }
        }

        return false;
    }

    internal static Task<FtpChmodProbeOutcome> ProbeFtpSingleTargetFreshCoreAsync(
        string exactPath,
        Func<string, FtpListOption, CancellationToken, Task<FtpListItem[]>> listWithOptionAsync,
        CancellationToken ct,
        FtpChmodDirCache? cache = null,
        bool? targetIsDirectory = null,
        Func<string, CancellationToken, Task<FtpObjectType?>>? probeMlstObjectTypeAsync = null)
        => ProbeFtpSingleTargetFreshCoreAsync(
            exactPath,
            listWithOptionAsync,
            ct,
            cache,
            targetIsDirectory,
            probeMlstObjectTypeAsync == null
                ? null
                : async (p, token) =>
                {
                    var t = await probeMlstObjectTypeAsync(p, token);
                    return t.HasValue ? new FtpListItem { FullName = p, Type = t.Value } : null;
                });

    /// <summary>
    /// P2-01 / P2-02 / P2-03 / P3-01 (v1.1.34 / v1.1.35): CHMOD 適用直前に対象自身の最新種別・最新特殊権限を確認する。
    /// 1) MLST で 4 桁 UNIX.mode（または完全シンボリック権限）と種別を単体確定できるサーバーでは、
    ///    ファイル・フォルダ双方とも親一覧を再取得せず O(1) で最新種別・特殊ビットを確認する。
    /// 2) MLST が UNIX.mode を返さないサーバーでは、通常ファイルに対して単項目 LIST (1 行) を試行する。
    ///    FluentFTP の二重名 (/dir/box/box) で照合した場合は、LIST の直後にも MLST でファイル種別を再確認し、
    ///    直前の MLST と LIST の間に同名子ファイル入りフォルダへ差し替わった場合 (P2-01) を確実に検出して親一覧確認へ回す。
    /// 3) 単体照会で確定できない対象は、キャッシュをバイパスして親一覧から対象名のみを O(1) メモリで照合し、
    ///    適用対象の期待種別 (targetIsDirectory) と一致することを検証する。
    /// </summary>
    internal static async Task<FtpChmodProbeOutcome> ProbeFtpSingleTargetFreshCoreAsync(
        string exactPath,
        Func<string, FtpListOption, CancellationToken, Task<FtpListItem[]>> listWithOptionAsync,
        CancellationToken ct,
        FtpChmodDirCache? cache,
        bool? targetIsDirectory,
        Func<string, CancellationToken, Task<FtpListItem?>>? probeMlstObjectInfoAsync)
    {
        if (exactPath == "/")
        {
            return new FtpChmodProbeOutcome(FtpChmodProbeStatus.Unverifiable, null, "ルートディレクトリ (/) は対象外です。");
        }
        int slash = exactPath.LastIndexOf('/');
        string parentDir = slash > 0 ? exactPath[..slash] : "/";
        string name = exactPath[(slash + 1)..];

        bool knownDirectory = targetIsDirectory == true;
        bool confirmedNotDirectoryViaMlst = false;
        FtpChmodProbeOutcome outcome = default;
        bool resolvedDirectly = false;

        if (probeMlstObjectInfoAsync != null)
        {
            try
            {
                var mlstObj = await probeMlstObjectInfoAsync(exactPath, ct);
                if (TryExtractReliableSingleItemMlstProbe(mlstObj, out bool mlstIsSym, out bool mlstIsDir, out int? mlstSpecial))
                {
                    if (mlstIsSym)
                    {
                        return new FtpChmodProbeOutcome(FtpChmodProbeStatus.SymbolicLink, null, null);
                    }
                    RemotePermissions? mlstFullPerms = RemotePermissionHelper.TryExtractFromFtpListItem(mlstObj, out var parsedMlstPerms)
                        ? parsedMlstPerms
                        : null;
                    outcome = new FtpChmodProbeOutcome(FtpChmodProbeStatus.RegularEntry, mlstSpecial, null, IsDirectory: mlstIsDir, LivePermissions: mlstFullPerms);
                    resolvedDirectly = true;
                }
                else if (mlstObj != null)
                {
                    if (IsFtpListItemSymlink(mlstObj))
                    {
                        return new FtpChmodProbeOutcome(FtpChmodProbeStatus.SymbolicLink, null, null);
                    }
                    if (mlstObj.Type == FtpObjectType.Directory)
                    {
                        knownDirectory = true;
                    }
                    else if (mlstObj.Type == FtpObjectType.File)
                    {
                        confirmedNotDirectoryViaMlst = true;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // MLST 非対応・失敗時は後続の LIST / 親 LIST へ安全にフォールバック
            }
        }

        if (!resolvedDirectly && !knownDirectory && !confirmedNotDirectoryViaMlst && cache != null)
        {
            foreach (var opt in BuildFtpChmodProbeOptions(name))
            {
                if (cache.TryGet(parentDir, opt, out var cached) &&
                    cached.Succeeded &&
                    cached.Entries != null &&
                    cached.Entries.TryGetValue(name, out var found) &&
                    found.Count == 1 &&
                    found.Item.Type == FtpObjectType.Directory)
                {
                    knownDirectory = true;
                    break;
                }
            }
        }

        if (!resolvedDirectly && !knownDirectory)
        {
            try
            {
                var singleItems = await listWithOptionAsync(exactPath, FtpListOption.ForceList, ct);
                var validItems = singleItems.Where(x => x != null && !string.IsNullOrEmpty(x.Name) && x.Name is not ("." or "..")).ToList();
                if (validItems.Count == 1)
                {
                    var only = validItems[0];
                    bool exactMatch = MatchesSingleItemListEntry(only, exactPath);
                    bool ambiguousDoubleNameMatch = !exactMatch &&
                                                    confirmedNotDirectoryViaMlst &&
                                                    MatchesFluentFtpConfirmedSingleFileListEntry(only, exactPath, name);

                    if (exactMatch || ambiguousDoubleNameMatch)
                    {
                        if (IsFtpListItemSymlink(only))
                        {
                            return new FtpChmodProbeOutcome(FtpChmodProbeStatus.SymbolicLink, null, null);
                        }

                        // P2-01 (v1.1.35): 二重名 (/work/box/box) で一致した場合は、先行 MLST と LIST の間に
                        // フォルダへ差し替わっていないことを LIST の直後に MLST で再確認する。
                        bool postVerifiedFile = exactMatch;
                        if (ambiguousDoubleNameMatch && probeMlstObjectInfoAsync != null)
                        {
                            try
                            {
                                var postMlst = await probeMlstObjectInfoAsync(exactPath, ct);
                                if (postMlst != null && IsFtpListItemSymlink(postMlst))
                                {
                                    return new FtpChmodProbeOutcome(FtpChmodProbeStatus.SymbolicLink, null, null);
                                }
                                postVerifiedFile = postMlst != null && postMlst.Type == FtpObjectType.File;
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch
                            {
                                postVerifiedFile = false;
                            }
                        }

                        if (postVerifiedFile && only.Type != FtpObjectType.Directory)
                        {
                            bool hasLivePerms = RemotePermissionHelper.TryExtractFromFtpListItem(only, out var livePerms);
                            int? liveSpecial = hasLivePerms ? livePerms.Special : null;
                            outcome = new FtpChmodProbeOutcome(FtpChmodProbeStatus.RegularEntry, liveSpecial, null, IsDirectory: false, LivePermissions: hasLivePerms ? livePerms : null);
                            resolvedDirectly = true;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 単項目 LIST 非対応・エラー時は親の最新 LIST へフォールバック
            }
        }

        if (!resolvedDirectly)
        {
            outcome = await ProbeFtpEntryForChmodCoreAsync(
                exactPath,
                listWithOptionAsync,
                ct,
                cache,
                bypassCacheRead: true);
        }

        // P2-02 (v1.1.34) / P3-02 (v1.1.35): 更新直前に確認した実種別 (ファイル / フォルダ) が適用対象の期待種別と一致するか照合する
        if (outcome.Status == FtpChmodProbeStatus.RegularEntry)
        {
            string? mismatchMsg = RemotePermissionHelper.BuildTargetKindMismatchMessage(exactPath, targetIsDirectory, outcome.IsDirectory);
            if (mismatchMsg != null)
            {
                return new FtpChmodProbeOutcome(FtpChmodProbeStatus.TypeMismatch, null, mismatchMsg, IsDirectory: outcome.IsDirectory);
            }
        }

        return outcome;
    }

    /// <summary>
    /// v2.4.1 (P2-03): RFC 3659 MLST の modify 属性 (YYYYMMDDHHMMSS または YYYYMMDDHHMMSS.sss...) を厳格に UTC DateTime へ解析する。
    /// 不正な形式・範囲外の日時は false を返し、呼び出し側の安全なフォールバックへ委ねる。
    /// </summary>
    internal static bool TryParseMlstModifyUtc(string? rawValue, out DateTime modifiedUtc)
    {
        modifiedUtc = DateTime.MinValue;
        if (string.IsNullOrWhiteSpace(rawValue)) return false;
        string s = rawValue.Trim();
        int dotIdx = s.IndexOf('.');
        string intPart = dotIdx >= 0 ? s[..dotIdx] : s;
        string fracPart = dotIdx >= 0 ? s[(dotIdx + 1)..] : "";
        if (intPart.Length != 14) return false;
        for (int i = 0; i < 14; i++)
        {
            if (intPart[i] < '0' || intPart[i] > '9') return false;
        }
        if (dotIdx >= 0)
        {
            if (fracPart.Length == 0 || fracPart.Length > 9) return false;
            for (int i = 0; i < fracPart.Length; i++)
            {
                if (fracPart[i] < '0' || fracPart[i] > '9') return false;
            }
        }

        int year = int.Parse(intPart.AsSpan(0, 4), CultureInfo.InvariantCulture);
        int month = int.Parse(intPart.AsSpan(4, 2), CultureInfo.InvariantCulture);
        int day = int.Parse(intPart.AsSpan(6, 2), CultureInfo.InvariantCulture);
        int hour = int.Parse(intPart.AsSpan(8, 2), CultureInfo.InvariantCulture);
        int minute = int.Parse(intPart.AsSpan(10, 2), CultureInfo.InvariantCulture);
        int second = int.Parse(intPart.AsSpan(12, 2), CultureInfo.InvariantCulture);
        if (year is < 1970 or > 9999 || month is < 1 or > 12 || hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59)
            return false;
        if (day < 1 || day > DateTime.DaysInMonth(year, month))
            return false;

        long subSecondTicks = 0;
        if (fracPart.Length > 0)
        {
            // .NET ticks = 100ns (7 digits)
            string scaled = fracPart.Length >= 7 ? fracPart[..7] : fracPart.PadRight(7, '0');
            subSecondTicks = long.Parse(scaled, CultureInfo.InvariantCulture);
        }

        modifiedUtc = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc).AddTicks(subSecondTicks);
        return true;
    }

    internal static FtpListItem? ParseRawMlstReply(
        string requestedExactPath,
        string? replyCode,
        string? infoMessages,
        string? replyMessage)
    {
        if (string.IsNullOrWhiteSpace(replyCode) || !replyCode.Trim().StartsWith('2')) return null;

        string leafName = requestedExactPath == "/"
            ? "/"
            : requestedExactPath[(requestedExactPath.LastIndexOf('/') + 1)..];

        var candidateLines = new List<string>();
        if (!string.IsNullOrEmpty(infoMessages))
        {
            candidateLines.AddRange(infoMessages.Replace("\r\n", "\n").Split('\n'));
        }
        if (!string.IsNullOrEmpty(replyMessage))
        {
            candidateLines.AddRange(replyMessage.Replace("\r\n", "\n").Split('\n'));
        }

        foreach (string rawLine in candidateLines)
        {
            if (string.IsNullOrEmpty(rawLine)) continue;
            if (rawLine[0] != ' ') continue;
            string body = rawLine[1..];
            int sepIdx = body.IndexOf(' ');
            if (sepIdx <= 0) continue;

            string factsPart = body[..sepIdx];
            if (!factsPart.Contains('=')) continue;
            string pathPart = body[(sepIdx + 1)..];
            if (string.IsNullOrEmpty(pathPart)) continue;

            bool pathMatches;
            if (pathPart.StartsWith('/'))
            {
                try
                {
                    string normReturned = FtpTransferEngine.ValidateExactRemotePath(pathPart);
                    pathMatches = string.Equals(normReturned, requestedExactPath, StringComparison.Ordinal);
                }
                catch
                {
                    pathMatches = false;
                }
            }
            else
            {
                pathMatches = !pathPart.Contains('/') && string.Equals(pathPart, leafName, StringComparison.Ordinal);
            }
            if (!pathMatches) continue;

            FtpObjectType? parsedType = null;
            long parsedSize = -1L;
            DateTime parsedModifyUtc = DateTime.MinValue;
            bool isFourDigitUnixMode = false;
            RemotePermissions parsedPerms = default;
            bool hasMode = false;

            foreach (string token in factsPart.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = token.IndexOf('=');
                if (eq <= 0) continue;
                string key = token[..eq].Trim();
                string val = token[(eq + 1)..].Trim();

                if (key.Equals("type", StringComparison.OrdinalIgnoreCase))
                {
                    if (val.Equals("file", StringComparison.OrdinalIgnoreCase))
                    {
                        parsedType = FtpObjectType.File;
                    }
                    else if (val.Equals("dir", StringComparison.OrdinalIgnoreCase) ||
                             val.Equals("cdir", StringComparison.OrdinalIgnoreCase) ||
                             val.Equals("pdir", StringComparison.OrdinalIgnoreCase))
                    {
                        parsedType = FtpObjectType.Directory;
                    }
                    else if (val.Contains("symlink", StringComparison.OrdinalIgnoreCase) ||
                             val.Contains("slink", StringComparison.OrdinalIgnoreCase) ||
                             val.Equals("link", StringComparison.OrdinalIgnoreCase))
                    {
                        parsedType = FtpObjectType.Link;
                    }
                }
                else if (key.Equals("size", StringComparison.OrdinalIgnoreCase))
                {
                    if (long.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out long sz) && sz >= 0)
                    {
                        parsedSize = sz;
                    }
                }
                else if (key.Equals("modify", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseMlstModifyUtc(val, out DateTime modUtc))
                    {
                        parsedModifyUtc = modUtc;
                    }
                }
                else if (key.Equals("UNIX.mode", StringComparison.OrdinalIgnoreCase))
                {
                    if (RemotePermissionHelper.TryParseOctalMode(val, out var modePerms, out bool hasExplicitSpecial))
                    {
                        parsedPerms = modePerms;
                        isFourDigitUnixMode = hasExplicitSpecial;
                        hasMode = true;
                    }
                }
            }

            if (!parsedType.HasValue) continue;

            var item = new FtpListItem
            {
                Name = leafName,
                FullName = requestedExactPath,
                Type = parsedType.Value,
                Size = parsedSize,
                Modified = parsedModifyUtc
            };

            if (hasMode && isFourDigitUnixMode)
            {
                item.Input = rawLine;
                item.Chmod = parsedPerms.DecimalOctalMode;
                item.RawPermissions = parsedPerms.SymbolicText;
                item.SpecialPermissions =
                    (parsedPerms.SetUid ? FtpSpecialPermissions.SetUserID : FtpSpecialPermissions.None) |
                    (parsedPerms.SetGid ? FtpSpecialPermissions.SetGroupID : FtpSpecialPermissions.None) |
                    (parsedPerms.StickyBit ? FtpSpecialPermissions.Sticky : FtpSpecialPermissions.None);
            }

            return item;
        }

        return null;
    }

    private async Task<FtpListItem?> ProbeFtpMlstObjectInfoAsync(string exactPath, CancellationToken ct)
    {
        bool supportsMlst = false;
        try { supportsMlst = InnerClient.HasFeature(FtpCapability.MLST); } catch { }
        if (!supportsMlst) return null;

        try
        {
            var reply = await InnerClient.Execute($"MLST {exactPath}", ct);
            if (reply.Success)
            {
                var parsed = ParseRawMlstReply(exactPath, reply.Code, reply.InfoMessages, reply.Message);
                if (parsed != null) return parsed;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch { }

        try
        {
            return await InnerClient.GetObjectInfo(exactPath, dateModified: false, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private Task<FtpChmodProbeOutcome> ProbeFtpEntryForChmodAsync(string exactPath, CancellationToken ct)
        => ProbeFtpEntryForChmodCoreAsync(exactPath, GetListingStrictAsync, ct, _activeChmodCache);

    private Task<FtpChmodProbeOutcome> ProbeFtpSingleTargetFreshAsync(string exactPath, bool? targetIsDirectory, CancellationToken ct)
        => ProbeFtpSingleTargetFreshCoreAsync(exactPath, GetListingStrictAsync, ct, _activeChmodCache, targetIsDirectory, ProbeFtpMlstObjectInfoAsync);

    public async Task<bool> IsSymbolicLinkAsync(string remotePath, CancellationToken ct)
    {
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        if (exact == "/") return false;

        var probe = await ProbeFtpEntryForChmodAsync(exact, ct);
        return probe.Status switch
        {
            FtpChmodProbeStatus.SymbolicLink => true,
            FtpChmodProbeStatus.RegularEntry => false,
            FtpChmodProbeStatus.NotFound or FtpChmodProbeStatus.PermissionDenied =>
                throw new RemoteProtocolRejectionException("550", probe.ErrorMessage ?? $"種別確認失敗: {exact}"),
            _ => throw new IOException(probe.ErrorMessage ?? $"種別確認失敗: {exact}")
        };
    }

    public Task<bool> DirectoryExistsAsync(string remotePath, CancellationToken ct)
        => InnerClient.DirectoryExists(remotePath, ct);

    public Task<bool> FileExistsAsync(string remotePath, CancellationToken ct)
        => InnerClient.FileExists(remotePath, ct);

    public Task<long> GetFileSizeAsync(string remotePath, CancellationToken ct)
        => InnerClient.GetFileSize(remotePath, -1, ct);

    public async Task<(long Size, RemoteMetadataProbeStatus Status)> ProbeFileSizeWithStatusAsync(string remotePath, CancellationToken ct)
    {
        try
        {
            InnerClient.LastReplies?.Clear();
            long sz = await InnerClient.GetFileSize(remotePath, -1, ct);
            if (sz >= 0) return (sz, RemoteMetadataProbeStatus.Succeeded);
            return (-1L, FtpTransferEngine.ClassifyFtpReplyCodeForMetadataProbe(InnerClient.LastReply.Code));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return (-1L, FtpTransferEngine.ClassifyMetadataProbeException(ex));
        }
    }

    public Task<(long Size, RemoteMetadataProbeStatus Status)> ProbeFileSizeWithListFallbackAsync(string remotePath, CancellationToken ct)
    {
        string exact;
        try { exact = FtpTransferEngine.ValidateExactRemotePath(remotePath); }
        catch { return Task.FromResult((-1L, RemoteMetadataProbeStatus.Unknown)); }

        int slash = exact.LastIndexOf('/');
        string parentDir = slash > 0 ? exact[..slash] : "/";
        string leafName = slash >= 0 ? exact[(slash + 1)..] : exact;
        bool supportsMlst = false;
        try { supportsMlst = InnerClient.HasFeature(FtpCapability.MLST); } catch { }

        return FtpTransferEngine.ProbeFileSizeWithListFallbackCoreAsync(
            token => ProbeFileSizeWithStatusAsync(exact, token),
            async token =>
            {
                var (items, _) = await FtpTransferEngine.GetFtpListingForExistenceCheckAsync(InnerClient, parentDir, supportsMlst, token);
                return items;
            },
            leafName,
            ct);
    }

    public async Task<DateTime> GetModifiedTimeUtcAsync(string remotePath, CancellationToken ct)
        => FtpTransferEngine.NormalizeFtpMdtmToUtc(await InnerClient.GetModifiedTime(remotePath, ct));

    public async Task<(DateTime ModifiedUtc, RemoteMetadataProbeStatus Status)> ProbeModifiedTimeUtcWithStatusAsync(string remotePath, CancellationToken ct)
    {
        try
        {
            InnerClient.LastReplies?.Clear();
            DateTime mod = FtpTransferEngine.NormalizeFtpMdtmToUtc(await InnerClient.GetModifiedTime(remotePath, ct));
            if (mod > DateTime.MinValue) return (mod, RemoteMetadataProbeStatus.Succeeded);
            return (DateTime.MinValue, FtpTransferEngine.ClassifyFtpReplyCodeForMetadataProbe(InnerClient.LastReply.Code));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return (DateTime.MinValue, FtpTransferEngine.ClassifyMetadataProbeException(ex));
        }
    }

    public async Task<bool> CreateDirectoryAsync(string remotePath, bool force, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        bool ok = force
            ? await InnerClient.CreateDirectory(remotePath, force: true, ct)
            : await InnerClient.CreateDirectory(remotePath, ct);
        RecordCmd("MKD", sw);
        return ok;
    }

    public Task DeleteFileAsync(string remotePath, CancellationToken ct)
        => InnerClient.DeleteFile(remotePath, ct);

    public Task DeleteDirectoryAsync(string remotePath, CancellationToken ct)
        => InnerClient.DeleteDirectory(remotePath, ct);

    public async Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct, bool? isDirectory = null)
    {
        var sw = _onProtocolCommand != null ? Stopwatch.StartNew() : null;
        try
        {
            await InnerClient.Rename(oldRemotePath, newRemotePath, ct);
        }
        finally
        {
            if (sw != null) RecordCmd("RNTO", sw);
        }
    }

    /// <summary>
    /// P2-01 / P2-02 / P2-03 (v1.2.1): 対象単体の最新の UNIX パーミッション（基本 9bit＋特殊 3bit、0000 含む）を
    /// キャッシュをバイパスしてサーバーから直接照会する。取得不能・リンク・種別不一致時は null を返す。
    /// </summary>
    public async Task<RemotePermissions?> TryGetLivePermissionsAsync(string remotePath, bool? expectedIsDirectory, CancellationToken ct)
    {
        try
        {
            string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
            if (exact == "/") return null;
            var probe = await ProbeFtpSingleTargetFreshAsync(exact, expectedIsDirectory, ct);
            if (probe.Status == FtpChmodProbeStatus.RegularEntry && probe.LivePermissions.HasValue)
            {
                return probe.LivePermissions.Value;
            }
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// P2-04 (v1.2.1): FTP サーバーの HASH (RFC draft-bryan-ftp-hash) または XSHA256 応答から
    /// 64 文字の SHA-256 16 進ダイジェストを厳密抽出する。
    /// </summary>
    internal static bool TryParseFtpSha256Reply(
        string? replyCode,
        string? replyMessage,
        string? infoMessages,
        out string sha256Hex,
        bool requireExplicitSha256AlgorithmTag = false)
    {
        sha256Hex = "";
        if (string.IsNullOrWhiteSpace(replyCode) || !replyCode.Trim().StartsWith('2')) return false;

        string combined = string.Join("\n", new[] { replyMessage ?? "", infoMessages ?? "" });
        if (string.IsNullOrWhiteSpace(combined)) return false;

        if (requireExplicitSha256AlgorithmTag)
        {
            // RFC HASH 応答では SHA-256 以外のアルゴリズム（SHA-1 / MD5 / SHA-512 等）を誤受理しない
            bool mentionsSha256 = combined.Contains("SHA-256", StringComparison.OrdinalIgnoreCase) ||
                                  combined.Contains("SHA256", StringComparison.OrdinalIgnoreCase);
            if (!mentionsSha256) return false;
        }

        // トークン単位でちょうど 64 文字の 16 進数文字列を抽出（65 文字以上の SHA-512 等を部分一致させない）
        char[] seps = { ' ', '\t', '\r', '\n', ';', ',', '=', '"', '\'', '(', ')' };
        foreach (string tok in combined.Split(seps, StringSplitOptions.RemoveEmptyEntries))
        {
            if (tok.Length != 64) continue;
            bool allHex = true;
            for (int i = 0; i < 64; i++)
            {
                char ch = tok[i];
                if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F')))
                {
                    allHex = false;
                    break;
                }
            }
            if (allHex)
            {
                sha256Hex = tok.ToLowerInvariant();
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// P2-04 (v1.2.1) / P2-01 (v1.2.9): サーバー側 SHA-256 照会 (RFC HASH SHA-256 / XSHA256) の構造化コア。
    /// ・複数コマンドの試行途中で一時的な通信障害 (TransientError: IOException / TimeoutException / 4xx 等) が発生した場合、
    ///   後続コマンドの 502 (Unsupported) で一時障害を上書きして失わないよう全試行の状態を集約して返却する。
    /// ・両方式とも明確に非対応 (Unsupported) と確認できた場合のみ Unsupported をキャッシュする。
    /// </summary>
    internal static async Task<(string? Sha256, RemoteMetadataProbeStatus Status, FtpRemoteSha256Support NextSupport)> ProbeFtpSha256CoreAsync(
        string exactPath,
        FtpRemoteSha256Support currentSupport,
        Func<string, CancellationToken, Task<FtpReply>> executeAsync,
        CancellationToken ct)
    {
        static void ThrowIfFtp530AuthReply(FtpReply reply)
        {
            if (string.Equals((reply.Code ?? "").Trim(), "530", StringComparison.Ordinal) &&
                !FtpTransferEngine.IsTlsPolicyOnly530Message(reply.Message))
            {
                throw new RemoteAuthenticationException($"FTP 認証エラー (530): {reply.Message}");
            }
        }

        if (currentSupport == FtpRemoteSha256Support.Unsupported)
        {
            return (null, RemoteMetadataProbeStatus.Unsupported, FtpRemoteSha256Support.Unsupported);
        }

        if (currentSupport == FtpRemoteSha256Support.RfcHashSha256)
        {
            try
            {
                var r = await executeAsync($"HASH {exactPath}", ct);
                ThrowIfFtp530AuthReply(r);
                if (TryParseFtpSha256Reply(r.Code, r.Message, r.InfoMessages, out string hex, requireExplicitSha256AlgorithmTag: true))
                {
                    return (hex, RemoteMetadataProbeStatus.Succeeded, FtpRemoteSha256Support.RfcHashSha256);
                }
                return (null, FtpTransferEngine.ClassifyFtpReplyCodeForMetadataProbe(r.Code), FtpRemoteSha256Support.RfcHashSha256);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                if (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex)) throw;
                return (null, FtpTransferEngine.ClassifyMetadataProbeException(ex), FtpRemoteSha256Support.RfcHashSha256);
            }
        }

        if (currentSupport == FtpRemoteSha256Support.XSha256)
        {
            try
            {
                var r = await executeAsync($"XSHA256 {exactPath}", ct);
                ThrowIfFtp530AuthReply(r);
                if (TryParseFtpSha256Reply(r.Code, r.Message, r.InfoMessages, out string hex, requireExplicitSha256AlgorithmTag: false))
                {
                    return (hex, RemoteMetadataProbeStatus.Succeeded, FtpRemoteSha256Support.XSha256);
                }
                return (null, FtpTransferEngine.ClassifyFtpReplyCodeForMetadataProbe(r.Code), FtpRemoteSha256Support.XSha256);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                if (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex)) throw;
                return (null, FtpTransferEngine.ClassifyMetadataProbeException(ex), FtpRemoteSha256Support.XSha256);
            }
        }

        // Unknown: RFC HASH (OPTS HASH SHA-256 -> HASH) と XSHA256 を順に試行し、途中の TransientError を絶対に失わない
        RemoteMetadataProbeStatus rfcStatus = RemoteMetadataProbeStatus.Unknown;
        try
        {
            var optsReply = await executeAsync("OPTS HASH SHA-256", ct);
            ThrowIfFtp530AuthReply(optsReply);
            if (optsReply.Success)
            {
                var hashReply = await executeAsync($"HASH {exactPath}", ct);
                ThrowIfFtp530AuthReply(hashReply);
                if (TryParseFtpSha256Reply(hashReply.Code, hashReply.Message, hashReply.InfoMessages, out string hex, requireExplicitSha256AlgorithmTag: true))
                {
                    return (hex, RemoteMetadataProbeStatus.Succeeded, FtpRemoteSha256Support.RfcHashSha256);
                }
                rfcStatus = hashReply.Success
                    ? RemoteMetadataProbeStatus.Unsupported
                    : FtpTransferEngine.ClassifyFtpReplyCodeForMetadataProbe(hashReply.Code);
            }
            else
            {
                var optsStatus = FtpTransferEngine.ClassifyFtpReplyCodeForMetadataProbe(optsReply.Code);
                if (optsStatus == RemoteMetadataProbeStatus.Unsupported)
                {
                    var directHash = await executeAsync($"HASH {exactPath}", ct);
                    ThrowIfFtp530AuthReply(directHash);
                    if (TryParseFtpSha256Reply(directHash.Code, directHash.Message, directHash.InfoMessages, out string hex, requireExplicitSha256AlgorithmTag: true))
                    {
                        return (hex, RemoteMetadataProbeStatus.Succeeded, FtpRemoteSha256Support.RfcHashSha256);
                    }
                    rfcStatus = directHash.Success
                        ? RemoteMetadataProbeStatus.Unsupported
                        : FtpTransferEngine.ClassifyFtpReplyCodeForMetadataProbe(directHash.Code);
                }
                else
                {
                    rfcStatus = optsStatus;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex)) throw;
            rfcStatus = FtpTransferEngine.ClassifyMetadataProbeException(ex);
        }

        RemoteMetadataProbeStatus xshaStatus = RemoteMetadataProbeStatus.Unknown;
        try
        {
            var xReply = await executeAsync($"XSHA256 {exactPath}", ct);
            ThrowIfFtp530AuthReply(xReply);
            if (TryParseFtpSha256Reply(xReply.Code, xReply.Message, xReply.InfoMessages, out string hex, requireExplicitSha256AlgorithmTag: false))
            {
                return (hex, RemoteMetadataProbeStatus.Succeeded, FtpRemoteSha256Support.XSha256);
            }
            xshaStatus = xReply.Success
                ? RemoteMetadataProbeStatus.Unsupported
                : FtpTransferEngine.ClassifyFtpReplyCodeForMetadataProbe(xReply.Code);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex)) throw;
            xshaStatus = FtpTransferEngine.ClassifyMetadataProbeException(ex);
        }

        if (rfcStatus == RemoteMetadataProbeStatus.Unsupported && xshaStatus == RemoteMetadataProbeStatus.Unsupported)
        {
            return (null, RemoteMetadataProbeStatus.Unsupported, FtpRemoteSha256Support.Unsupported);
        }
        if (rfcStatus == RemoteMetadataProbeStatus.TransientError || xshaStatus == RemoteMetadataProbeStatus.TransientError)
        {
            return (null, RemoteMetadataProbeStatus.TransientError, FtpRemoteSha256Support.Unknown);
        }
        return (null, RemoteMetadataProbeStatus.Unknown, FtpRemoteSha256Support.Unknown);
    }

    /// <summary>
    /// P2-04 (v1.2.1) / P2-01 (v1.2.9): サーバー側でファイルの SHA-256 チェックサム（HASH SHA-256 または XSHA256）を取得する。
    /// </summary>
    public async Task<string?> TryGetRemoteFileSha256Async(string remotePath, CancellationToken ct)
    {
        var (sha, _) = await ProbeRemoteFileSha256WithStatusAsync(remotePath, ct);
        return sha;
    }

    public async Task<(string? Sha256, RemoteMetadataProbeStatus Status)> ProbeRemoteFileSha256WithStatusAsync(string remotePath, CancellationToken ct)
    {
        var ac2 = _autoCommand2Ctx;
        if (ac2 is { Enabled: true, Decision.EnableCapabilitySkipping: true } &&
            ac2.Capabilities.IsConfirmedUnsupported(ac2.Scope.SiteKey, ac2.Scope.ConnectionGeneration, ProtocolCapabilityKind.RfcHashSha256) &&
            ac2.Capabilities.IsConfirmedUnsupported(ac2.Scope.SiteKey, ac2.Scope.ConnectionGeneration, ProtocolCapabilityKind.XSha256))
        {
            _remoteSha256Support = FtpRemoteSha256Support.Unsupported;
            ac2.RecordUnsupportedCommandSkip();
            return (null, RemoteMetadataProbeStatus.Unsupported);
        }

        if (_remoteSha256Support == FtpRemoteSha256Support.Unsupported)
        {
            ac2?.RecordUnsupportedCommandSkip();
            return (null, RemoteMetadataProbeStatus.Unsupported);
        }

        string exact;
        try { exact = FtpTransferEngine.ValidateExactRemotePath(remotePath); }
        catch { return (null, RemoteMetadataProbeStatus.Unknown); }

        var (sha, status, nextSupport) = await ProbeFtpSha256CoreAsync(
            exact,
            _remoteSha256Support,
            (cmd, token) => InnerClient.Execute(cmd, token),
            ct);
        _remoteSha256Support = nextSupport;
        if (ac2 is { Enabled: true })
        {
            if (nextSupport == FtpRemoteSha256Support.Unsupported)
            {
                ac2.Capabilities.MarkConfirmedUnsupported(ac2.Scope.SiteKey, ac2.Scope.ConnectionGeneration, ProtocolCapabilityKind.RfcHashSha256);
                ac2.Capabilities.MarkConfirmedUnsupported(ac2.Scope.SiteKey, ac2.Scope.ConnectionGeneration, ProtocolCapabilityKind.XSha256);
            }
            else if (nextSupport == FtpRemoteSha256Support.RfcHashSha256)
            {
                ac2.Capabilities.MarkSupported(ac2.Scope.SiteKey, ac2.Scope.ConnectionGeneration, ProtocolCapabilityKind.RfcHashSha256);
            }
            else if (nextSupport == FtpRemoteSha256Support.XSha256)
            {
                ac2.Capabilities.MarkSupported(ac2.Scope.SiteKey, ac2.Scope.ConnectionGeneration, ProtocolCapabilityKind.XSha256);
            }
        }
        return (sha, status);
    }

    public async Task SetPermissionsAsync(string remotePath, int decimalOctalMode, bool applySpecialBits, CancellationToken ct, int? knownExistingSpecialBits = null, bool? targetIsDirectory = null)
    {
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        if (!RemotePermissionHelper.TryFromDecimalOctal(decimalOctalMode, out var perms))
        {
            throw new ArgumentOutOfRangeException(nameof(decimalOctalMode), "パーミッションは 000〜777（または特殊権限付き 0000〜7777）の有効な 8 進数で指定してください。");
        }

        // P2-01 / P2-04 (v1.1.32 / v1.1.33): 対象種別 (targetIsDirectory) を引き継いだ最新プローブを実行する。
        // この検証中の中断は SITE CHMOD 送信前なので RemoteChmodCanceledBeforeDispatchException（未処理扱い）として送出する。
        FtpChmodProbeOutcome probe;
        try
        {
            ct.ThrowIfCancellationRequested();
            probe = await ProbeFtpSingleTargetFreshAsync(exact, targetIsDirectory, ct);
        }
        catch (OperationCanceledException oce) when (ct.IsCancellationRequested)
        {
            throw new RemoteChmodCanceledBeforeDispatchException(exact, oce);
        }

        if (probe.Status == FtpChmodProbeStatus.SymbolicLink)
        {
            throw new RemoteSymlinkSkippedException(exact);
        }
        if (probe.Status == FtpChmodProbeStatus.TypeMismatch)
        {
            throw new RemoteTargetKindMismatchException(exact, targetIsDirectory ?? !probe.IsDirectory, probe.IsDirectory);
        }
        if (probe.Status is FtpChmodProbeStatus.NotFound or FtpChmodProbeStatus.PermissionDenied)
        {
            throw new RemoteProtocolRejectionException("550", probe.ErrorMessage ?? $"対象を確認できません: {exact}");
        }
        if (probe.Status != FtpChmodProbeStatus.RegularEntry)
        {
            throw new IOException(probe.ErrorMessage ?? $"対象の最新種別を確認できません: {exact}");
        }

        string modeArg = RemotePermissionHelper.ResolveFtpSiteChmodModeArg(perms, applySpecialBits, probe.LiveSpecialBits, exact);
        if (ct.IsCancellationRequested)
        {
            throw new RemoteChmodCanceledBeforeDispatchException(exact);
        }

        FtpReply reply;
        try
        {
            reply = await InnerClient.Execute($"SITE CHMOD {modeArg} {exact}", ct);
        }
        catch (OperationCanceledException oce) when (ct.IsCancellationRequested)
        {
            // P2-04 (v1.1.32): SITE CHMOD 送信後・応答待機中の中断はサーバー適用済みの可能性があるため「結果未確認」として報告する
            throw new RemoteChmodDispatchUncertainException(exact, oce);
        }

        if (!reply.Success)
        {
            string code = (reply.Code ?? "").Trim();
            string msg = $"パーミッション変更 (SITE CHMOD {modeArg}) に失敗しました: {reply.Code} {reply.Message}";
            // P2-04 (v1.2.4): 5xx の明確なプロトコル拒否のみ RemoteProtocolRejectionException とし、
            // 421 (サービス終了・切断) や 4xx 一時障害・空応答は適用結果不確定の IOException として扱う。
            if (code.StartsWith('5'))
            {
                throw new RemoteProtocolRejectionException(code, msg);
            }
            throw new IOException(msg);
        }
    }

    private string? _lastUploadedStreamSha256;
    private UploadedStreamSha256Record? _lastUploadedStreamSha256Record;
    private long _uploadStreamHashSeq;
    public string? LastUploadedStreamSha256 => _lastUploadedStreamSha256;
    public UploadedStreamSha256Record? LastUploadedStreamSha256Record => _lastUploadedStreamSha256Record;
    public void ClearLastUploadedStreamSha256()
    {
        _lastUploadedStreamSha256 = null;
        _lastUploadedStreamSha256Record = null;
    }
    private void SetLastUploadedStreamSha256(string? sha, string localPath, string remotePath, long hashedBytes = -1L, long expectedLength = -1L, long bytesRead = -1L)
    {
        _lastUploadedStreamSha256 = sha;
        long effectiveBytesRead = bytesRead >= 0 ? bytesRead : hashedBytes;
        _lastUploadedStreamSha256Record = !string.IsNullOrWhiteSpace(sha)
            ? new UploadedStreamSha256Record(sha, localPath, remotePath, Interlocked.Increment(ref _uploadStreamHashSeq), IsComplete: true, HashedBytes: hashedBytes, ExpectedLength: expectedLength, BytesRead: effectiveBytesRead)
            : null;
    }
    private void SetLastUploadedStreamPartialUnproven(string localPath, string remotePath, long hashedBytes, long expectedLength, long bytesRead = -1L)
    {
        _lastUploadedStreamSha256 = null;
        long effectiveBytesRead = bytesRead >= 0 ? bytesRead : hashedBytes;
        _lastUploadedStreamSha256Record = new UploadedStreamSha256Record(
            "", localPath, remotePath, Interlocked.Increment(ref _uploadStreamHashSeq),
            IsComplete: false, HashedBytes: hashedBytes, ExpectedLength: expectedLength, BytesRead: effectiveBytesRead);
    }

    private async Task<FtpStatus> UploadStreamWithSha256Async(
        string localPath,
        string remotePath,
        FtpRemoteExists existsMode,
        bool createRemoteDir,
        IProgress<FtpProgress>? progress,
        CancellationToken ct)
    {
        ClearLastUploadedStreamSha256();
        using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
        long expectedLen = fs.Length;
        using var hashing = new HashingReadStream(fs, blockRewindAfterRead: true);
        using var singleShotCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int hiddenRetryBlocked = 0;
        _wireLogger.SetActiveUploadCommandGuard(verb =>
        {
            // v2.6.26: FluentFTP 52.1.0 は RetryAttempts=0 を 1 へクランプするため、途中切断後に
            // 隠れ再接続・2回目 STOR を発行し得る。実データ読取済み (HashedBytes > 0) 後の
            // 再認証・データ接続ネゴシエーション・再 STOR を検出した瞬間に singleShotCts をキャンセルし、
            // 2回目 STOR 発行および FtpDataStream リークを構造的に根絶する。
            if ((hashing.BytesRead > 0 || hashing.HashedBytes > 0) &&
                verb is "STOR" or "APPE" or "STOU" or "EPSV" or "PASV" or "PORT" or "EPRT" or "USER" or "AUTH")
            {
                if (Interlocked.Exchange(ref hiddenRetryBlocked, 1) == 0)
                {
                    try { singleShotCts.Cancel(); } catch { }
                }
            }
        });
        try
        {
            var st = await InnerClient.UploadStream(hashing, remotePath, existsMode, createRemoteDir, progress, singleShotCts.Token);
            if (st != FtpStatus.Success && Volatile.Read(ref hiddenRetryBlocked) != 0)
            {
                throw new IOException("部分送信後のライブラリ内部リトライ（再送／再接続）を安全保護のため遮断しました。");
            }
            if (st == FtpStatus.Success && hashing.IsLinearUnbroken)
            {
                SetLastUploadedStreamSha256(hashing.TryFinalizeSha256Hex(), localPath, remotePath, hashing.HashedBytes, expectedLen, hashing.BytesRead);
            }
            return st;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && Volatile.Read(ref hiddenRetryBlocked) != 0)
        {
            throw new IOException("部分送信後のライブラリ内部リトライ（再送／再接続）を安全保護のため遮断しました。");
        }
        finally
        {
            _wireLogger.SetActiveUploadCommandGuard(null);
            if (_lastUploadedStreamSha256 == null)
            {
                if (hashing.IsLinearUnbroken &&
                    hashing.HashedBytes == expectedLen &&
                    fs.Position == expectedLen)
                {
                    SetLastUploadedStreamSha256(hashing.TryFinalizeSha256Hex(), localPath, remotePath, hashing.HashedBytes, expectedLen, hashing.BytesRead);
                }
                else if (hashing.BytesRead > 0 || hashing.HashedBytes > 0)
                {
                    SetLastUploadedStreamPartialUnproven(localPath, remotePath, hashing.HashedBytes, expectedLen, hashing.BytesRead);
                }
            }
        }
    }

    public async Task<FtpStatus> UploadFileAsync(string localPath, string remotePath, bool createRemoteDir, IProgress<FtpProgress>? progress, CancellationToken ct)
    {
        var sw = _onProtocolCommand != null ? Stopwatch.StartNew() : null;
        try
        {
            return await UploadStreamWithSha256Async(localPath, remotePath, FtpRemoteExists.Overwrite, createRemoteDir, progress, ct);
        }
        finally
        {
            if (sw != null) RecordCmd("STOR", sw);
        }
    }

    public async Task<FtpStatus> UploadTempFileFastAsync(string localPath, string remotePath, bool createRemoteDir, IProgress<FtpProgress>? progress, CancellationToken ct)
    {
        if (!FtpTransferEngine.IsFreshManagedInternalTempUploadPath(remotePath))
        {
            EmitAutoCommandEvent(AutoCommandEventKind.NoCheckFallback);
            return await UploadFileAsync(localPath, remotePath, createRemoteDir, progress, ct);
        }
        var sw = _onProtocolCommand != null ? Stopwatch.StartNew() : null;
        EmitAutoCommandEvent(AutoCommandEventKind.NoCheckAttempt);
        try
        {
            var st = await UploadStreamWithSha256Async(localPath, remotePath, FtpRemoteExists.NoCheck, createRemoteDir, progress, ct);
            if (st == FtpStatus.Success)
            {
                EmitAutoCommandEvent(AutoCommandEventKind.NoCheckSucceeded);
            }
            return st;
        }
        finally
        {
            if (sw != null) RecordCmd("STOR", sw);
        }
    }

    public async Task<FtpStatus> DownloadFileAsync(string localPath, string remotePath, IProgress<FtpProgress>? progress, CancellationToken ct)
    {
        var sw = _onProtocolCommand != null ? Stopwatch.StartNew() : null;
        try
        {
            return await InnerClient.DownloadFile(localPath, remotePath, FtpLocalExists.Overwrite, FtpVerify.None, progress, ct);
        }
        finally
        {
            if (sw != null) RecordCmd("RETR", sw);
        }
    }

    public Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
        => CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile, parentDirGuaranteedAccessible: false, ct);

    public Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, bool parentDirGuaranteedAccessible, CancellationToken ct)
        => CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile, parentDirGuaranteedAccessible, allowSharedParentListing: true, ct);

    public async Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, bool parentDirGuaranteedAccessible, bool allowSharedParentListing, CancellationToken ct)
    {
        var sw = _onProtocolCommand != null ? Stopwatch.StartNew() : null;
        try
        {
            var ac2 = _autoCommand2Ctx;
            Func<string, CancellationToken, Task<(FtpListItem[] Items, bool HasDotVisibility)?>>? sharedParentListing = null;
            if (allowSharedParentListing && parentDirGuaranteedAccessible && ac2 is { Enabled: true })
            {
                sharedParentListing = async (parentDir, tok) =>
                {
                    string normParent = FtpTransferEngine.NormalizeRemotePath(parentDir);
                    if (ac2.MetadataCache.TryGetDirectory(ac2.Scope, normParent, out var snap) &&
                        snap != null &&
                        snap.DirectoryExists &&
                        (!isManagedInternalTempFile || snap.HasDotVisibility))
                    {
                        ac2.RecordDeduplicatedCommand();
                        string dirPrefix = normParent == "/" ? "" : normParent;
                        var cachedItems = snap.ExactEntries.Values.Select(m => new FtpListItem
                        {
                            Name = m.Name,
                            FullName = $"{dirPrefix}/{m.Name}",
                            Type = m.Type,
                            Size = m.Size,
                            Modified = m.ModifiedUtc
                        }).ToArray();
                        return ((FtpListItem[] Items, bool HasDotVisibility)?)(cachedItems, snap.HasDotVisibility);
                    }

                    bool supportsMlstLocal = false;
                    try { supportsMlstLocal = InnerClient.HasFeature(FtpCapability.MLST); } catch { }
                    var preTok = ac2.MetadataCache.CaptureStoreToken(ac2.Scope, normParent);
                    var (listed, wasCoalesced, isStillFresh) = await ac2.ExistenceListingCoalescer.ExecuteAsync(
                        normParent,
                        async listTok =>
                        {
                            var (rawItems, usedPlainList) = await FtpTransferEngine.GetFtpListingForExistenceCheckAsync(
                                InnerClient, normParent, supportsMlstLocal, listTok).ConfigureAwait(false);
                            return (rawItems, supportsMlstLocal && !usedPlainList);
                        },
                        tok).ConfigureAwait(false);
                    if (wasCoalesced) ac2.RecordCoalescedQuery();
                    if (!isStillFresh)
                    {
                        return null;
                    }
                    var storeOutcome = ac2.MetadataCache.TryStoreDirectoryListingWithOutcome(
                        ac2.Scope, normParent, listed.Items, listed.HasDotVisibility,
                        fromStructuredListing: listed.HasDotVisibility, wasCreatedByBatch: false, directoryExists: true,
                        expectedToken: preTok);
                    if (storeOutcome == MetadataCacheStoreOutcome.StaleGeneration)
                    {
                        return null;
                    }
                    return ((FtpListItem[] Items, bool HasDotVisibility)?)(listed.Items, listed.HasDotVisibility);
                };
            }

            return await FtpTransferEngine.CheckRemoteFileExistsThreeStateFtpAsync(
                InnerClient, remotePath, ct, isManagedInternalTempFile,
                parentDirGuaranteedAccessible: parentDirGuaranteedAccessible,
                mlstConfirmedWorking: _mlstConfirmedWorking,
                onMlstConfirmedWorking: MarkMlstConfirmedWorking,
                onAutoCommandEvent: EmitAutoCommandEvent,
                tryGetSharedParentListingAsync: sharedParentListing);
        }
        finally
        {
            if (sw != null) RecordCmd("EXIST", sw);
        }
    }

    public Task<RemoteDirectoryExistence> CheckDirectoryExistsStrictlyAsync(string remotePath, CancellationToken ct)
        => FtpTransferEngine.CheckRemoteDirectoryExistsStrictlyFtpAsync(InnerClient, remotePath, ct);

    public Task<RemoteFileExistence> CheckItemExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
        => FtpTransferEngine.CheckRemoteItemExistsThreeStateFtpAsync(InnerClient, remotePath, ct, isManagedInternalTempFile);

    public Task<RemoteFileMetadataProbe> ProbeRemoteFileMetadataAtomicAsync(
        string remotePath,
        bool isManagedInternalTempFile,
        bool parentDirGuaranteedAccessible,
        CancellationToken ct)
        => ProbeRemoteFileMetadataAtomicAsync(remotePath, isManagedInternalTempFile, parentDirGuaranteedAccessible, allowSharedParentListing: true, ct);

    public async Task<RemoteFileMetadataProbe> ProbeRemoteFileMetadataAtomicAsync(
        string remotePath,
        bool isManagedInternalTempFile,
        bool parentDirGuaranteedAccessible,
        bool allowSharedParentListing,
        CancellationToken ct)
    {
        var ac2 = _autoCommand2Ctx;
        bool supportsMlst = false;
        try { supportsMlst = InnerClient.HasFeature(FtpCapability.MLST); } catch { }
        if (supportsMlst &&
            ac2 is { Enabled: true, Decision.EnableCapabilitySkipping: true } &&
            ac2.Capabilities.IsConfirmedUnsupported(ac2.Scope.SiteKey, ac2.Scope.ConnectionGeneration, ProtocolCapabilityKind.Mlst))
        {
            supportsMlst = false;
            ac2.RecordUnsupportedCommandSkip();
        }

        if (supportsMlst)
        {
            try
            {
                var (mlstObj, usedSingleRawMlst) = await FtpTransferEngine.TryExecuteRawMlstObjectInfoDetailedAsync(InnerClient, remotePath, ct, EmitAutoCommandEvent).ConfigureAwait(false);
                if (mlstObj != null)
                {
                    if (usedSingleRawMlst)
                    {
                        MarkMlstConfirmedWorking();
                        ac2?.Capabilities.MarkSupported(ac2.Scope.SiteKey, ac2.Scope.ConnectionGeneration, ProtocolCapabilityKind.Mlst);
                    }
                    var kind = FtpTransferEngine.ClassifyFtpObjectTypeForFile(mlstObj.Type);
                    if (kind != RemoteFileExistence.Exists)
                    {
                        return new RemoteFileMetadataProbe(kind, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: usedSingleRawMlst);
                    }
                    bool hasSz = mlstObj.Size >= 0;
                    DateTime modUtc = mlstObj.Modified > DateTime.MinValue
                        ? (mlstObj.Modified.Kind == DateTimeKind.Utc ? mlstObj.Modified : mlstObj.Modified.ToUniversalTime())
                        : DateTime.MinValue;
                    bool hasMod = modUtc > DateTime.MinValue;
                    return new RemoteFileMetadataProbe(
                        RemoteFileExistence.Exists,
                        hasSz ? mlstObj.Size : -1L,
                        hasSz ? RemoteMetadataProbeStatus.Succeeded : RemoteMetadataProbeStatus.Unknown,
                        modUtc,
                        hasMod ? RemoteMetadataProbeStatus.Succeeded : RemoteMetadataProbeStatus.Unknown,
                        FromSingleAtomicCommand: usedSingleRawMlst);
                }

                var lr = InnerClient.LastReply;
                string lrCode = (lr.Code ?? "").Trim();
                var capClass = SiteCapabilityRegistry.ClassifyFtpCommandReplyForCapability(lrCode, lr.Message);
                if (capClass == CapabilitySupportState.ConfirmedUnsupported && ac2 is { Enabled: true })
                {
                    ac2.Capabilities.MarkConfirmedUnsupported(ac2.Scope.SiteKey, ac2.Scope.ConnectionGeneration, ProtocolCapabilityKind.Mlst);
                }
                else if (string.Equals(lrCode, "550", StringComparison.Ordinal) &&
                         FtpTransferEngine.IsExplicitPositiveFtpNotFoundMessage(lr.Message) &&
                         parentDirGuaranteedAccessible &&
                         _mlstConfirmedWorking)
                {
                    return new RemoteFileMetadataProbe(RemoteFileExistence.NotFound, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: true);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                ac2?.RecordFallback("ftp_atomic_mlst_fallback");
            }
        }

        var ex = await CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile, parentDirGuaranteedAccessible, allowSharedParentListing, ct).ConfigureAwait(false);
        if (ex != RemoteFileExistence.Exists)
        {
            return new RemoteFileMetadataProbe(ex, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: false);
        }
        var (sz, szSt) = await ProbeFileSizeWithListFallbackAsync(remotePath, ct).ConfigureAwait(false);
        var (mod, modSt) = await ProbeModifiedTimeUtcWithStatusAsync(remotePath, ct).ConfigureAwait(false);
        return new RemoteFileMetadataProbe(ex, sz, szSt, mod, modSt, FromSingleAtomicCommand: false);
    }

    public async Task<long> VerifyFileKindAndSizeAsync(string remoteDir, string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
    {
        var sw = _onProtocolCommand != null ? Stopwatch.StartNew() : null;
        try
        {
            return await FtpTransferEngine.VerifyRemoteFileKindAndSizeFtpAsync(
                InnerClient, remoteDir, remotePath, isManagedInternalTempFile, ct,
                onMlstConfirmedWorking: MarkMlstConfirmedWorking,
                onAutoCommandEvent: EmitAutoCommandEvent);
        }
        finally
        {
            if (sw != null) RecordCmd("VERIFY", sw);
        }
    }

    public ValueTask DisposeAsync() => InnerClient.DisposeAsync();
}

internal sealed class SftpRemoteStorageClient : IRemoteStorageClient
{
    private sealed class SftpChmodScopeHandle : IDisposable
    {
        private readonly SftpRemoteStorageClient _owner;
        private bool _disposed;
        public SftpChmodScopeHandle(SftpRemoteStorageClient owner) => _owner = owner;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _owner._activeChmodCache = null;
        }
    }

    private readonly FtpConnectionInfo _info;
    private readonly bool _preferCompression;
    private readonly Action<string>? _onCompressionFallback;
    private SftpClient? _client;
    private string _negotiatedCompression = "none";
    private readonly List<IDisposable> _authDisposables = new();
    private SftpDirectoryLookupCache<ISftpFile>? _activeChmodCache;
    internal bool HasActiveChmodCache => _activeChmodCache != null;

    public IDisposable BeginChmodOperationScope()
    {
        _activeChmodCache = new SftpDirectoryLookupCache<ISftpFile>();
        return new SftpChmodScopeHandle(this);
    }

    public void ResetChmodOperationScopeCache()
    {
        // P2-03 (v1.1.32): 再接続後の新クライアントインスタンスでも確実に CHMOD キャッシュを再作成・有効化する
        if (_activeChmodCache == null) _activeChmodCache = new SftpDirectoryLookupCache<ISftpFile>();
        else _activeChmodCache.Clear();
    }

    public SftpRemoteStorageClient(
        FtpConnectionInfo info,
        bool preferCompression = false,
        Action<string>? onCompressionFallback = null)
    {
        _info = info;
        _preferCompression = preferCompression;
        _onCompressionFallback = onCompressionFallback;
    }

    public bool IsConnected => _client?.IsConnected == true;
    private string? _lastUploadedStreamSha256;
    private UploadedStreamSha256Record? _lastUploadedStreamSha256Record;
    private long _uploadStreamHashSeq;
    public string? LastUploadedStreamSha256 => _lastUploadedStreamSha256;
    public UploadedStreamSha256Record? LastUploadedStreamSha256Record => _lastUploadedStreamSha256Record;
    public void ClearLastUploadedStreamSha256()
    {
        _lastUploadedStreamSha256 = null;
        _lastUploadedStreamSha256Record = null;
    }
    private void SetLastUploadedStreamSha256(string? sha, string localPath, string remotePath, long hashedBytes = -1L, long expectedLength = -1L, long bytesRead = -1L)
    {
        _lastUploadedStreamSha256 = sha;
        long effectiveBytesRead = bytesRead >= 0 ? bytesRead : hashedBytes;
        _lastUploadedStreamSha256Record = !string.IsNullOrWhiteSpace(sha)
            ? new UploadedStreamSha256Record(sha, localPath, remotePath, Interlocked.Increment(ref _uploadStreamHashSeq), IsComplete: true, HashedBytes: hashedBytes, ExpectedLength: expectedLength, BytesRead: effectiveBytesRead)
            : null;
    }
    private void SetLastUploadedStreamPartialUnproven(string localPath, string remotePath, long hashedBytes, long expectedLength, long bytesRead = -1L)
    {
        _lastUploadedStreamSha256 = null;
        long effectiveBytesRead = bytesRead >= 0 ? bytesRead : hashedBytes;
        _lastUploadedStreamSha256Record = new UploadedStreamSha256Record(
            "", localPath, remotePath, Interlocked.Increment(ref _uploadStreamHashSeq),
            IsComplete: false, HashedBytes: hashedBytes, ExpectedLength: expectedLength, BytesRead: effectiveBytesRead);
    }
    public bool SupportsChmod => true;
    public string EstablishedProtocolSummary => IsCompressionActive ? $"SFTP (SSH / {_negotiatedCompression})" : "SFTP (SSH)";
    public FtpEncryptionMode? EstablishedFtpEncryptionMode => null;
    public bool IsCompressionActive => !string.IsNullOrWhiteSpace(_negotiatedCompression) && !string.Equals(_negotiatedCompression, "none", StringComparison.OrdinalIgnoreCase);
    public string NegotiatedCompressionAlgorithm => _negotiatedCompression;

    private ConnectionInfo BuildSshConnectionInfo(bool enableCompressionPreference)
    {
        var authMethods = new List<AuthenticationMethod>();
        string user = _info.User ?? "";
        string pass = _info.Password ?? "";
        string keyPath = _info.SftpPrivateKeyPath?.Trim() ?? "";

        if (!string.IsNullOrWhiteSpace(keyPath))
        {
            if (!File.Exists(keyPath))
            {
                throw new FileNotFoundException($"SFTP 秘密鍵ファイルが見つかりません: {keyPath}", keyPath);
            }

            PrivateKeyFile keyFile;
            try
            {
                if (!string.IsNullOrEmpty(pass))
                {
                    try { keyFile = new PrivateKeyFile(keyPath, pass); }
                    catch
                    {
                        // 鍵自体にパスフレーズがなく、パスワード欄はサーバー側パスワードだった場合のみ無パスで再試行
                        keyFile = new PrivateKeyFile(keyPath);
                    }
                }
                else
                {
                    keyFile = new PrivateKeyFile(keyPath);
                }
            }
            catch (SshPassPhraseNullOrEmptyException ppEx)
            {
                throw new RemoteAuthenticationException($"SFTP 秘密鍵のパスフレーズが必要または誤っています: {keyPath}", ppEx);
            }
            catch (Exception keyEx)
            {
                throw new RemoteAuthenticationException($"SFTP 秘密鍵を読み込めませんでした ({keyPath}): {keyEx.Message}", keyEx);
            }

            _authDisposables.Add(keyFile);
            var pkAuth = new PrivateKeyAuthenticationMethod(user, keyFile);
            _authDisposables.Add(pkAuth);
            authMethods.Add(pkAuth);
        }

        if (!string.IsNullOrEmpty(pass) || authMethods.Count == 0)
        {
            var pwdAuth = new PasswordAuthenticationMethod(user, pass);
            _authDisposables.Add(pwdAuth);
            authMethods.Add(pwdAuth);

            var kbAuth = new KeyboardInteractiveAuthenticationMethod(user);
            kbAuth.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts)
                {
                    prompt.Response = pass;
                }
            };
            _authDisposables.Add(kbAuth);
            authMethods.Add(kbAuth);
        }

        var conn = new ConnectionInfo(_info.Host.Trim(), _info.Port, user, authMethods.ToArray())
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        ConfigureSshCompressionAlgorithms(conn, enableCompressionPreference);
        return conn;
    }

    /// <summary>
    /// v1.7.0 Auto-Compression: SSH.NET 標準の CompressionAlgorithms を安全に並び替える。
    /// ・有効時: 認証後遅延圧縮 (zlib@openssh.com) を最優先、次点 zlib、フォールバック none。
    /// ・無効時: none のみ残して不要な圧縮ネゴシエーションを完全抑止。
    /// </summary>
    internal static void ConfigureSshCompressionAlgorithms(ConnectionInfo conn, bool preferCompression)
    {
        if (conn == null || conn.CompressionAlgorithms == null || conn.CompressionAlgorithms.Count == 0) return;
        var existing = conn.CompressionAlgorithms.ToList();
        if (!preferCompression)
        {
            foreach (var kv in existing)
            {
                if (!string.Equals(kv.Key, "none", StringComparison.OrdinalIgnoreCase))
                {
                    conn.CompressionAlgorithms.Remove(kv.Key);
                }
            }
            return;
        }

        conn.CompressionAlgorithms.Clear();
        foreach (string preferredName in new[] { "zlib@openssh.com", "zlib", "none" })
        {
            foreach (var kv in existing)
            {
                if (string.Equals(kv.Key, preferredName, StringComparison.OrdinalIgnoreCase) &&
                    !conn.CompressionAlgorithms.ContainsKey(kv.Key))
                {
                    conn.CompressionAlgorithms.Add(kv.Key, kv.Value);
                }
            }
        }
        foreach (var kv in existing)
        {
            if (!conn.CompressionAlgorithms.ContainsKey(kv.Key))
            {
                conn.CompressionAlgorithms.Add(kv.Key, kv.Value);
            }
        }
    }

    public async Task<FtpProfile?> ConnectAsync(
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        CancellationToken ct,
        FtpEncryptionMode? lockedEncryptionMode = null,
        Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null,
        Action<string>? log = null,
        Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? confirmPlaintextFallback = null)
    {
        DisposeInner();

        bool tryCompressed = _preferCompression;
        for (int compPass = 0; compPass < 2; compPass++)
        {
        SftpClient? sftp = null;
        string hostKeyRejectReason = "";
        try
        {
            var sshConn = BuildSshConnectionInfo(tryCompressed);
            sftp = new SftpClient(sshConn)
            {
                OperationTimeout = TimeSpan.FromSeconds(30),
                KeepAliveInterval = TimeSpan.FromSeconds(30),
                BufferSize = 65536
            };

            sftp.HostKeyReceived += (_, e) =>
            {
                string fp = SftpKnownHostsStore.FormatOpenSshSha256Fingerprint(e.HostKey);
                bool trusted = SftpKnownHostsStore.VerifyOrTrust(
                    info.Host,
                    info.Port,
                    e.HostKeyName ?? "ssh",
                    fp,
                    info.AllowInvalidCert,
                    confirmSftpHostKey,
                    out string reason);
                if (!trusted)
                {
                    hostKeyRejectReason = reason;
                    e.CanTrust = false;
                }
                else
                {
                    e.CanTrust = true;
                }
            };

            await sftp.ConnectAsync(ct);
            _client = sftp;
            string c2s = sftp.ConnectionInfo.CurrentClientCompressionAlgorithm ?? "none";
            string s2c = sftp.ConnectionInfo.CurrentServerCompressionAlgorithm ?? "none";
            bool activeC2S = !string.Equals(c2s, "none", StringComparison.OrdinalIgnoreCase);
            bool activeS2C = !string.Equals(s2c, "none", StringComparison.OrdinalIgnoreCase);
            _negotiatedCompression = activeC2S ? c2s : (activeS2C ? s2c : "none");
            return null;
        }
        catch (SshAuthenticationException authEx)
        {
            try { sftp?.Dispose(); } catch { }
            DisposeInner();
            throw new RemoteAuthenticationException($"SFTP 認証に失敗しました: {authEx.Message}", authEx);
        }
        catch (Exception ex) when (tryCompressed && compPass == 0 && string.IsNullOrEmpty(hostKeyRejectReason) && ex is SshConnectionException or SshException)
        {
            try { sftp?.Dispose(); } catch { }
            DisposeInner();
            tryCompressed = false;
            _negotiatedCompression = "none";
            _onCompressionFallback?.Invoke($"SFTP 圧縮ネゴシエーション失敗のため通常接続へ自動フォールバック ({ex.Message})");
            log?.Invoke($"[Auto-Compression フォールバック] SFTP 圧縮接続に失敗したため通常接続 (none) で安全に再接続します: {ex.Message}");
            continue;
        }
        catch (Exception ex)
        {
            try { sftp?.Dispose(); } catch { }
            DisposeInner();
            if (!string.IsNullOrEmpty(hostKeyRejectReason))
            {
                throw new RemoteAuthenticationException(hostKeyRejectReason, ex);
            }
            throw;
        }
        }
        throw new IOException("SFTP 接続を確立できませんでした。");
    }

    private SftpClient RequireClient()
        => _client is { IsConnected: true } ? _client : throw new IOException("SFTP サーバーに接続されていません。");

    public Task SendKeepAliveAsync(CancellationToken ct)
    {
        // SSH.NET は KeepAliveInterval (30秒) によりネイティブに Keep-Alive を定期送信し、
        // 切断検知時は IsConnected=false となるため、ここでは接続生存状態を確認する。
        _ = RequireClient();
        return Task.CompletedTask;
    }

    public async Task<FtpListItem[]> GetListingAsync(string remotePath, FtpListOption options, CancellationToken ct)
    {
        var c = RequireClient();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        var items = new List<FtpListItem>();
        await foreach (ISftpFile f in c.ListDirectoryAsync(exact, ct))
        {
            if (f.Name is "." or "..") continue;
            string fullPath = exact == "/" ? "/" + f.Name : exact.TrimEnd('/') + "/" + f.Name;
            var objType = f.IsSymbolicLink
                ? FtpObjectType.Link
                : (f.IsDirectory ? FtpObjectType.Directory : FtpObjectType.File);
            var perms = ExtractPermissionsFromSftpAttributes(f.Attributes);
            items.Add(new FtpListItem
            {
                Name = f.Name,
                FullName = fullPath,
                Type = objType,
                Size = objType == FtpObjectType.Directory ? 0 : f.Length,
                Modified = f.LastWriteTime,
                Chmod = perms.DecimalOctalMode,
                RawPermissions = perms.SymbolicText
            });
        }
        return items.ToArray();
    }

    public async Task<bool> DirectoryExistsAsync(string remotePath, CancellationToken ct)
        => await CheckDirectoryExistsStrictlyAsync(remotePath, ct) == RemoteDirectoryExistence.DirectoryExists;

    public async Task<bool> FileExistsAsync(string remotePath, CancellationToken ct)
        => await CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile: false, ct) == RemoteFileExistence.Exists;

    public async Task<long> GetFileSizeAsync(string remotePath, CancellationToken ct)
    {
        var c = RequireClient();
        try
        {
            ISftpFile file = await c.GetAsync(remotePath, ct);
            return file.IsRegularFile ? file.Length : -1;
        }
        catch (SftpPathNotFoundException)
        {
            return -1;
        }
    }

    public async Task<DateTime> GetModifiedTimeUtcAsync(string remotePath, CancellationToken ct)
    {
        var c = RequireClient();
        try
        {
            ISftpFile file = await c.GetAsync(remotePath, ct);
            return file.LastWriteTimeUtc;
        }
        catch (SftpPathNotFoundException)
        {
            return DateTime.MinValue;
        }
    }

    public async Task<bool> CreateDirectoryAsync(string remotePath, bool force, CancellationToken ct)
    {
        var c = RequireClient();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        if (exact == "/") return false;

        var existing = await CheckDirectoryExistsStrictlyAsync(exact, ct);
        if (existing == RemoteDirectoryExistence.DirectoryExists) return false;
        if (existing == RemoteDirectoryExistence.FileConflict)
        {
            throw new RemoteProtocolRejectionException("550", $"同名の通常ファイルが存在するためフォルダを作成できません: {exact}");
        }

        if (!force)
        {
            try
            {
                await c.CreateDirectoryAsync(exact, ct);
                return true;
            }
            catch (SftpPermissionDeniedException permEx)
            {
                throw new RemoteProtocolRejectionException("550", $"SFTP フォルダ作成権限がありません: {exact} ({permEx.Message})", permEx);
            }
        }

        string[] segs = exact.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string cur = "";
        bool createdAny = false;
        foreach (string seg in segs)
        {
            cur += "/" + seg;
            var st = await CheckDirectoryExistsStrictlyAsync(cur, ct);
            if (st == RemoteDirectoryExistence.DirectoryExists) continue;
            if (st == RemoteDirectoryExistence.FileConflict)
            {
                throw new RemoteProtocolRejectionException("550", $"親パスに同名ファイルが存在するためフォルダを作成できません: {cur}");
            }
            try
            {
                await c.CreateDirectoryAsync(cur, ct);
                createdAny = true;
            }
            catch (SftpPermissionDeniedException permEx)
            {
                throw new RemoteProtocolRejectionException("550", $"SFTP フォルダ作成権限がありません: {cur} ({permEx.Message})", permEx);
            }
            catch
            {
                if (await CheckDirectoryExistsStrictlyAsync(cur, ct) != RemoteDirectoryExistence.DirectoryExists)
                {
                    throw;
                }
            }
        }
        return createdAny;
    }

    public async Task DeleteFileAsync(string remotePath, CancellationToken ct)
    {
        var c = RequireClient();
        try
        {
            await c.DeleteFileAsync(remotePath, ct);
        }
        catch (SftpPermissionDeniedException permEx)
        {
            throw new RemoteProtocolRejectionException("550", $"SFTP ファイル削除権限がありません: {remotePath} ({permEx.Message})", permEx);
        }
    }

    public async Task DeleteDirectoryAsync(string remotePath, CancellationToken ct)
    {
        var c = RequireClient();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        if (exact == "/")
        {
            throw new RemoteProtocolRejectionException("550", "ルートディレクトリ (/) は削除できません。");
        }
        await DeleteDirectoryRecursiveAsync(c, exact, ct);
    }

    private static async Task DeleteDirectoryRecursiveAsync(SftpClient c, string dirPath, CancellationToken ct)
    {
        var children = new List<ISftpFile>();
        await foreach (ISftpFile f in c.ListDirectoryAsync(dirPath, ct))
        {
            if (f.Name is "." or "..") continue;
            children.Add(f);
        }

        foreach (var child in children)
        {
            ct.ThrowIfCancellationRequested();
            string childPath = dirPath == "/" ? "/" + child.Name : dirPath.TrimEnd('/') + "/" + child.Name;
            if (child.IsDirectory && !child.IsSymbolicLink)
            {
                await DeleteDirectoryRecursiveAsync(c, childPath, ct);
            }
            else
            {
                await c.DeleteFileAsync(childPath, ct);
            }
        }

        try
        {
            await c.DeleteDirectoryAsync(dirPath, ct);
        }
        catch (SftpPermissionDeniedException permEx)
        {
            throw new RemoteProtocolRejectionException("550", $"SFTP フォルダ削除権限がありません: {dirPath} ({permEx.Message})", permEx);
        }
    }

    public async Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct, bool? isDirectory = null)
    {
        var c = RequireClient();
        try
        {
            await c.RenameFileAsync(oldRemotePath, newRemotePath, ct);
        }
        catch (SftpPermissionDeniedException permEx)
        {
            throw new RemoteProtocolRejectionException("550", $"SFTP リネーム権限がありません: {oldRemotePath} -> {newRemotePath} ({permEx.Message})", permEx);
        }
    }

    internal static RemotePermissions ExtractPermissionsFromSftpAttributes(SftpFileAttributes attrs)
        => RemotePermissions.FromFlags(
            attrs.OwnerCanRead, attrs.OwnerCanWrite, attrs.OwnerCanExecute,
            attrs.GroupCanRead, attrs.GroupCanWrite, attrs.GroupCanExecute,
            attrs.OthersCanRead, attrs.OthersCanWrite, attrs.OthersCanExecute,
            setUid: attrs.IsUIDBitSet,
            setGid: attrs.IsGroupIDBitSet,
            stickyBit: attrs.IsStickyBitSet);

    /// <summary>
    /// P2-05 (v1.1.29): SFTP の SftpFileAttributes へパーミッションを適用する。
    /// applySpecialBits == false のときは対象が元々持つ SetUID / SetGID / Sticky Bit を確実に保持し、
    /// 共有ディレクトリの 1777 が 0777 へ意図せず上書きされる事故を防ぐ。
    /// </summary>
    internal static RemotePermissions ApplyPermissionsToSftpAttributes(
        SftpFileAttributes attrs,
        RemotePermissions perms,
        bool applySpecialBits)
    {
        int existingSpecial = (attrs.IsUIDBitSet ? 4 : 0) | (attrs.IsGroupIDBitSet ? 2 : 0) | (attrs.IsStickyBitSet ? 1 : 0);
        var effective = RemotePermissionHelper.ResolveEffectivePermissions(perms, existingSpecial, applySpecialBits);

        attrs.SetPermissions((short)effective.DecimalOctalMode);
        attrs.OwnerCanRead = effective.OwnerRead;
        attrs.OwnerCanWrite = effective.OwnerWrite;
        attrs.OwnerCanExecute = effective.OwnerExecute;
        attrs.GroupCanRead = effective.GroupRead;
        attrs.GroupCanWrite = effective.GroupWrite;
        attrs.GroupCanExecute = effective.GroupExecute;
        attrs.OthersCanRead = effective.OthersRead;
        attrs.OthersCanWrite = effective.OthersWrite;
        attrs.OthersCanExecute = effective.OthersExecute;
        attrs.IsUIDBitSet = effective.SetUid;
        attrs.IsGroupIDBitSet = effective.SetGid;
        attrs.IsStickyBitSet = effective.StickyBit;
        return effective;
    }

    internal enum SftpNonFollowingInspectStatus
    {
        RegularEntry,
        SymbolicLink,
        NotFound,
        PermissionDenied,
        CommunicationError,
        Ambiguous,
        TypeMismatch
    }

    internal sealed class SftpDirectoryLookupCache<TEntry>
    {
        private readonly Dictionary<string, (SftpNonFollowingInspectStatus DirStatus, Dictionary<string, (int Count, bool IsSymlink, bool IsDirectory, TEntry Entry)>? Entries, string? ErrorMessage)> _dirs = new(StringComparer.Ordinal);

        public bool TryGet(
            string dirPath,
            out (SftpNonFollowingInspectStatus DirStatus, Dictionary<string, (int Count, bool IsSymlink, bool IsDirectory, TEntry Entry)>? Entries, string? ErrorMessage) result)
            => _dirs.TryGetValue(dirPath, out result);

        public void Set(
            string dirPath,
            (SftpNonFollowingInspectStatus DirStatus, Dictionary<string, (int Count, bool IsSymlink, bool IsDirectory, TEntry Entry)>? Entries, string? ErrorMessage) result)
            => _dirs[dirPath] = result;

        public void Remove(string dirPath) => _dirs.Remove(dirPath);
        public void Clear() => _dirs.Clear();
    }

    /// <summary>
    /// P2-01 (v1.1.30) / P2-02, P2-03, P2-04 (v1.1.31 / v1.1.32):
    /// ・ルートから最終要素まで各セグメントを親の READDIR で検証する。
    /// ・P2-02 (v1.1.32): 正常取得できた親一覧 (RegularEntry) のみをキャッシュし、一時的な通信エラーや権限エラーは
    ///   キャッシュに固定しないことで、回復後の後続項目を巻き込まない。
    /// ・bypassLeafParentCache == true の場合は最終要素の親ディレクトリだけ最新 READDIR を再取得する。
    /// </summary>
    internal static async Task<(SftpNonFollowingInspectStatus Status, TEntry? Entry, string? ErrorMessage)> InspectPathSegmentsWithoutFollowingAsync<TEntry>(
        string exactPath,
        Func<string, CancellationToken, Task<IReadOnlyList<(string Name, bool IsSymlink, bool IsDirectory, TEntry Entry)>>> listDirNoFollowAsync,
        CancellationToken ct,
        SftpDirectoryLookupCache<TEntry>? cache = null,
        bool bypassLeafParentCache = false)
    {
        string normalized = FtpTransferEngine.ValidateExactRemotePath(exactPath);
        if (normalized == "/")
        {
            return (SftpNonFollowingInspectStatus.Ambiguous, default, "ルートディレクトリ (/) は対象外です。");
        }

        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return (SftpNonFollowingInspectStatus.Ambiguous, default, $"パスが不正です: {exactPath}");
        }

        string currentParent = "/";
        for (int i = 0; i < segments.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            string seg = segments[i];
            bool isLast = i == segments.Length - 1;
            bool skipCacheThisStep = bypassLeafParentCache && isLast;

            (SftpNonFollowingInspectStatus DirStatus, Dictionary<string, (int Count, bool IsSymlink, bool IsDirectory, TEntry Entry)>? Entries, string? ErrorMessage) dirResult;
            if (!skipCacheThisStep && cache != null && cache.TryGet(currentParent, out var cached))
            {
                dirResult = cached;
            }
            else
            {
                try
                {
                    var rawEntries = await listDirNoFollowAsync(currentParent, ct);
                    var map = new Dictionary<string, (int Count, bool IsSymlink, bool IsDirectory, TEntry Entry)>(StringComparer.Ordinal);
                    foreach (var e in rawEntries)
                    {
                        if (string.IsNullOrEmpty(e.Name) || e.Name is "." or "..") continue;
                        if (map.TryGetValue(e.Name, out var prev))
                        {
                            map[e.Name] = (prev.Count + 1, prev.IsSymlink || e.IsSymlink, prev.IsDirectory, prev.Entry);
                        }
                        else
                        {
                            map[e.Name] = (1, e.IsSymlink, e.IsDirectory, e.Entry);
                        }
                    }
                    dirResult = (SftpNonFollowingInspectStatus.RegularEntry, map, null);
                    // P2-02 (v1.1.32): 正常取得した一覧のみキャッシュし、CommunicationError 等の一時障害は絶対にキャッシュしない
                    cache?.Set(currentParent, dirResult);
                }
                catch (SftpPathNotFoundException notFoundEx)
                {
                    dirResult = (SftpNonFollowingInspectStatus.NotFound, null, $"親フォルダ ({currentParent}) が見つかりません: {notFoundEx.Message}");
                }
                catch (SftpPermissionDeniedException permEx)
                {
                    dirResult = (SftpNonFollowingInspectStatus.PermissionDenied, null, $"親フォルダ ({currentParent}) の一覧取得権限がありません: {permEx.Message}");
                }
                catch (UnauthorizedAccessException permEx)
                {
                    dirResult = (SftpNonFollowingInspectStatus.PermissionDenied, null, $"親フォルダ ({currentParent}) の一覧取得権限がありません: {permEx.Message}");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    dirResult = (SftpNonFollowingInspectStatus.CommunicationError, null, $"親フォルダ ({currentParent}) の種別確認に失敗しました: {ex.Message}");
                }
            }

            if (dirResult.DirStatus != SftpNonFollowingInspectStatus.RegularEntry || dirResult.Entries == null)
            {
                return (dirResult.DirStatus, default, dirResult.ErrorMessage);
            }

            if (!dirResult.Entries.TryGetValue(seg, out var match))
            {
                return (SftpNonFollowingInspectStatus.NotFound, default, $"対象が見つかりません: {exactPath}");
            }

            if (match.Count > 1)
            {
                return (SftpNonFollowingInspectStatus.Ambiguous, default, $"親フォルダ ({currentParent}) 内に同名エントリ '{seg}' が複数存在するため安全のため中止しました。");
            }

            if (match.IsSymlink)
            {
                return (SftpNonFollowingInspectStatus.SymbolicLink, default, null);
            }

            if (isLast)
            {
                return (SftpNonFollowingInspectStatus.RegularEntry, match.Entry, null);
            }

            if (!match.IsDirectory)
            {
                return (SftpNonFollowingInspectStatus.NotFound, default, $"親パスがディレクトリではありません: {exactPath}");
            }

            currentParent = currentParent == "/" ? "/" + seg : currentParent + "/" + seg;
        }

        return (SftpNonFollowingInspectStatus.Ambiguous, default, $"種別を確定できませんでした: {exactPath}");
    }

    /// <summary>
    /// P2-01 (v1.1.32): SFTP の権限更新直前検証コア。
    /// 1) 親ディレクトリまでの祖先経路はキャッシュ付き READDIR で O(1) 非リンク検証を行う。
    /// 2) 更新直前の最終対象は単項目照会 (GetAsync 相当) で最新の属性・正規パスを取得し、
    ///    ・途中でシンボリックリンクに差し替わった場合 (IsSymbolicLink == true または FullName != expectedCanonicalPath)
    ///    ・途中で sticky bit / setuid / setgid 等の特殊権限が変わった場合
    ///    を O(1) コストで確実に捕捉する。
    /// </summary>
    private static void InvalidatePathAndAncestorsInCache<TEntry>(SftpDirectoryLookupCache<TEntry>? dirCache, string normalizedPath)
    {
        if (dirCache == null) return;
        dirCache.Remove("/");
        string[] segs = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string cur = "";
        for (int i = 0; i < segs.Length - 1; i++)
        {
            cur += "/" + segs[i];
            dirCache.Remove(cur);
        }
    }

    /// <summary>
    /// P2-01 (v1.1.32) / P2-02 & P2-03 (v1.1.33): SFTP の権限更新直前検証コア。
    /// 1) ルート "/" から対象までの全セグメントをキャッシュ付き READDIR で O(1) 非リンク検証する。
    /// 2) P2-02: 親の REALPATH を後出しで期待基準に採用すると、初回取得前に親がリンクへ差し替わった場合に
    ///    リンク先の親パスを基準として誤認するため、非リンク確認済みの正規パス (normalized) 自身を基準とする。
    /// 3) P2-03: 応答パスの比較には .Trim() を使わず ValidateExactRemotePath を使い、末尾空白を含む正当なファイル名を保持する。
    /// 4) 応答パス不一致または不在時は全祖先キャッシュを破棄して "/" から非リンク READDIR を再検証し、
    ///    親または末端がリンクへ差し替わっていれば SymbolicLink、それ以外の不一致は Ambiguous として更新を安全に止める。
    /// </summary>
    internal static Task<(SftpNonFollowingInspectStatus Status, TEntry? LiveEntry, string? ErrorMessage)> InspectAndVerifyFreshTargetForChmodCoreAsync<TEntry>(
        string exactPath,
        Func<string, CancellationToken, Task<IReadOnlyList<(string Name, bool IsSymlink, bool IsDirectory, TEntry Entry)>>> listDirNoFollowAsync,
        Func<string, CancellationToken, Task<(bool Found, bool IsSymlink, string CanonicalFullName, TEntry? Entry)>> fetchLiveSingleEntryAsync,
        CancellationToken ct,
        SftpDirectoryLookupCache<TEntry>? dirCache = null)
        => InspectAndVerifyFreshTargetForChmodCoreAsync(
            exactPath,
            listDirNoFollowAsync,
            async (p, token) =>
            {
                var r = await fetchLiveSingleEntryAsync(p, token);
                return (r.Found, r.IsSymlink, false, r.CanonicalFullName, r.Entry);
            },
            ct,
            dirCache,
            expectedIsDirectory: null);

    internal static async Task<(SftpNonFollowingInspectStatus Status, TEntry? LiveEntry, string? ErrorMessage)> InspectAndVerifyFreshTargetForChmodCoreAsync<TEntry>(
        string exactPath,
        Func<string, CancellationToken, Task<IReadOnlyList<(string Name, bool IsSymlink, bool IsDirectory, TEntry Entry)>>> listDirNoFollowAsync,
        Func<string, CancellationToken, Task<(bool Found, bool IsSymlink, bool IsDirectory, string CanonicalFullName, TEntry? Entry)>> fetchLiveSingleEntryWithKindAsync,
        CancellationToken ct,
        SftpDirectoryLookupCache<TEntry>? dirCache = null,
        bool? expectedIsDirectory = null)
    {
        var (ancestorStatus, _, ancestorErr) = await InspectPathSegmentsWithoutFollowingAsync(
            exactPath,
            listDirNoFollowAsync,
            ct,
            dirCache,
            bypassLeafParentCache: false);
        if (ancestorStatus != SftpNonFollowingInspectStatus.RegularEntry)
        {
            return (ancestorStatus, default, ancestorErr);
        }

        // P2-02 (v1.1.33): 全セグメントが非シンボリックリンクと検証された normalized 自身を期待正規パスとする
        string normalized = FtpTransferEngine.ValidateExactRemotePath(exactPath);

        (bool Found, bool IsSymlink, bool IsDirectory, string CanonicalFullName, TEntry? Entry) live;
        try
        {
            live = await fetchLiveSingleEntryWithKindAsync(normalized, ct);
        }
        catch (SftpPermissionDeniedException permEx)
        {
            return (SftpNonFollowingInspectStatus.PermissionDenied, default, $"対象 ({normalized}) の最新属性取得権限がありません: {permEx.Message}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (SftpNonFollowingInspectStatus.CommunicationError, default, $"対象 ({normalized}) の最新属性取得に失敗しました: {ex.Message}");
        }

        if (!live.Found)
        {
            // 親または末端が壊れたシンボリックリンクへ差し替わったか実ファイルが削除されたかを "/" から最新 READDIR で確定する
            InvalidatePathAndAncestorsInCache(dirCache, normalized);
            var (recheckStatus, _, recheckErr) = await InspectPathSegmentsWithoutFollowingAsync(
                normalized,
                listDirNoFollowAsync,
                ct,
                dirCache,
                bypassLeafParentCache: true);
            if (recheckStatus == SftpNonFollowingInspectStatus.SymbolicLink)
            {
                return (SftpNonFollowingInspectStatus.SymbolicLink, default, null);
            }
            return (recheckStatus == SftpNonFollowingInspectStatus.RegularEntry ? SftpNonFollowingInspectStatus.NotFound : recheckStatus, default, recheckErr ?? $"対象が見つかりません: {normalized}");
        }

        if (live.IsSymlink)
        {
            return (SftpNonFollowingInspectStatus.SymbolicLink, default, null);
        }

        // P2-03 (v1.1.33): 末尾空白をファイル名の一部として保持するため .Trim() を使わず共通の ValidateExactRemotePath で正規化する
        string actualCanonical;
        try
        {
            actualCanonical = FtpTransferEngine.ValidateExactRemotePath(live.CanonicalFullName ?? "");
        }
        catch
        {
            return (
                SftpNonFollowingInspectStatus.Ambiguous,
                default,
                $"対象 ({normalized}) のサーバー応答パスが不正なため、安全のため変更を中止しました。");
        }

        if (!string.Equals(actualCanonical, normalized, StringComparison.Ordinal))
        {
            // REALPATH が別パスへ解決した ＝ 親ディレクトリまたは対象自体がシンボリックリンクへ差し替わった可能性が極めて高い
            InvalidatePathAndAncestorsInCache(dirCache, normalized);
            var (recheckStatus, _, recheckErr) = await InspectPathSegmentsWithoutFollowingAsync(
                normalized,
                listDirNoFollowAsync,
                ct,
                dirCache,
                bypassLeafParentCache: true);
            if (recheckStatus == SftpNonFollowingInspectStatus.SymbolicLink)
            {
                return (SftpNonFollowingInspectStatus.SymbolicLink, default, null);
            }
            return (
                SftpNonFollowingInspectStatus.Ambiguous,
                default,
                recheckErr ?? $"対象 ({normalized}) の解決先パス ({actualCanonical}) が期待値 ({normalized}) と一致しないため、リンク先誤変更を防ぐ目的で中止しました。");
        }

        // P2-02 (v1.1.34): 更新直前に確認した実種別 (ファイル / フォルダ) が適用対象の期待種別と一致するか照合する
        string? kindMismatch = RemotePermissionHelper.BuildTargetKindMismatchMessage(normalized, expectedIsDirectory, live.IsDirectory);
        if (kindMismatch != null)
        {
            return (SftpNonFollowingInspectStatus.TypeMismatch, default, kindMismatch);
        }

        return (SftpNonFollowingInspectStatus.RegularEntry, live.Entry, null);
    }

    private static async Task<IReadOnlyList<(string Name, bool IsSymlink, bool IsDirectory, ISftpFile Entry)>> ListSftpDirForInspectAsync(
        SftpClient c,
        string parentDir,
        CancellationToken token)
    {
        var list = new List<(string Name, bool IsSymlink, bool IsDirectory, ISftpFile Entry)>();
        await foreach (ISftpFile f in c.ListDirectoryAsync(parentDir, token))
        {
            if (f.Name is "." or "..") continue;
            list.Add((f.Name, f.IsSymbolicLink, f.IsDirectory, f));
        }
        return list;
    }

    private Task<(SftpNonFollowingInspectStatus Status, ISftpFile? Entry, string? ErrorMessage)> InspectSftpEntryNoFollowAsync(
        SftpClient c,
        string exactPath,
        CancellationToken ct)
        => InspectPathSegmentsWithoutFollowingAsync<ISftpFile>(
            exactPath,
            (parentDir, token) => ListSftpDirForInspectAsync(c, parentDir, token),
            ct,
            _activeChmodCache);

    public async Task<bool> IsSymbolicLinkAsync(string remotePath, CancellationToken ct)
    {
        var c = RequireClient();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        if (exact == "/") return false;

        // P2-03 (v1.1.31): 実際のシンボリックリンクのみ true を返し、権限拒否・通信エラー・重複等は明確な例外として報告する
        var (status, _, errorMessage) = await InspectSftpEntryNoFollowAsync(c, exact, ct);
        return status switch
        {
            SftpNonFollowingInspectStatus.SymbolicLink => true,
            SftpNonFollowingInspectStatus.RegularEntry => false,
            SftpNonFollowingInspectStatus.PermissionDenied or SftpNonFollowingInspectStatus.NotFound =>
                throw new RemoteProtocolRejectionException("550", errorMessage ?? $"種別確認失敗: {exact}"),
            _ => throw new IOException(errorMessage ?? $"種別確認失敗: {exact}")
        };
    }

    public async Task<RemotePermissions?> TryGetLivePermissionsAsync(string remotePath, bool? expectedIsDirectory, CancellationToken ct)
    {
        try
        {
            var c = RequireClient();
            string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
            if (exact == "/") return null;
            var verify = await InspectAndVerifyFreshTargetForChmodCoreAsync<ISftpFile>(
                exact,
                (parentDir, token) => ListSftpDirForInspectAsync(c, parentDir, token),
                async (targetPath, token) =>
                {
                    try
                    {
                        ISftpFile liveFile = await c.GetAsync(targetPath, token);
                        return (true, liveFile.IsSymbolicLink, liveFile.IsDirectory, liveFile.FullName, liveFile);
                    }
                    catch (SftpPathNotFoundException)
                    {
                        return (false, false, false, "", null);
                    }
                },
                ct,
                _activeChmodCache,
                expectedIsDirectory: expectedIsDirectory);

            if (verify.Status == SftpNonFollowingInspectStatus.RegularEntry && verify.LiveEntry != null)
            {
                return ExtractPermissionsFromSftpAttributes(verify.LiveEntry.Attributes);
            }
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async Task SetPermissionsAsync(string remotePath, int decimalOctalMode, bool applySpecialBits, CancellationToken ct, int? knownExistingSpecialBits = null, bool? targetIsDirectory = null)
    {
        var c = RequireClient();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        if (!RemotePermissionHelper.TryFromDecimalOctal(decimalOctalMode, out var perms))
        {
            throw new ArgumentOutOfRangeException(nameof(decimalOctalMode), "パーミッションは 000〜777（または特殊権限付き 0000〜7777）の有効な 8 進数で指定してください。");
        }

        // P2-01 / P2-02 / P2-03 (v1.1.32 / v1.1.33):
        // 1) 祖先経路はキャッシュ付き READDIR で O(1) 検証し、最終対象は単項目 GetAsync の正規パスが exact と厳密一致（末尾空白保持）することを確認。
        // 2) 通信エラー (CommunicationError) は IOException として送出し、自動再接続＆リトライを有効化する。
        // 3) 検証中の中断は送信前中断、SetAttributes 中の中断は結果未確認として分離する。
        (SftpNonFollowingInspectStatus Status, ISftpFile? LiveEntry, string? ErrorMessage) verify;
        try
        {
            ct.ThrowIfCancellationRequested();
            verify = await InspectAndVerifyFreshTargetForChmodCoreAsync<ISftpFile>(
                exact,
                (parentDir, token) => ListSftpDirForInspectAsync(c, parentDir, token),
                async (targetPath, token) =>
                {
                    try
                    {
                        ISftpFile liveFile = await c.GetAsync(targetPath, token);
                        return (true, liveFile.IsSymbolicLink, liveFile.IsDirectory, liveFile.FullName, liveFile);
                    }
                    catch (SftpPathNotFoundException)
                    {
                        return (false, false, false, "", null);
                    }
                },
                ct,
                _activeChmodCache,
                expectedIsDirectory: targetIsDirectory);
        }
        catch (OperationCanceledException oce) when (ct.IsCancellationRequested)
        {
            throw new RemoteChmodCanceledBeforeDispatchException(exact, oce);
        }

        if (verify.Status == SftpNonFollowingInspectStatus.SymbolicLink)
        {
            throw new RemoteSymlinkSkippedException(exact);
        }
        if (verify.Status == SftpNonFollowingInspectStatus.TypeMismatch)
        {
            throw new RemoteTargetKindMismatchException(exact, targetIsDirectory ?? false, !(targetIsDirectory ?? false));
        }
        if (verify.Status is SftpNonFollowingInspectStatus.PermissionDenied or SftpNonFollowingInspectStatus.NotFound)
        {
            throw new RemoteProtocolRejectionException("550", verify.ErrorMessage ?? $"対象を確認できません: {exact}");
        }
        if (verify.Status != SftpNonFollowingInspectStatus.RegularEntry || verify.LiveEntry == null)
        {
            // P2-02 (v1.1.32): CommunicationError / Ambiguous は IOException として送出し、一時通信エラー時の自動再接続・再試行を可能にする
            throw new IOException(verify.ErrorMessage ?? $"対象の種別を安全に確認できません: {exact}");
        }

        ApplyPermissionsToSftpAttributes(verify.LiveEntry.Attributes, perms, applySpecialBits);

        if (ct.IsCancellationRequested)
        {
            throw new RemoteChmodCanceledBeforeDispatchException(exact);
        }

        try
        {
            await Task.Run(() => c.SetAttributes(exact, verify.LiveEntry.Attributes), ct);
        }
        catch (OperationCanceledException oce) when (ct.IsCancellationRequested)
        {
            throw new RemoteChmodDispatchUncertainException(exact, oce);
        }
        catch (SftpPermissionDeniedException permEx)
        {
            throw new RemoteProtocolRejectionException("550", $"SFTP パーミッション変更権限がありません: {exact} ({permEx.Message})", permEx);
        }
        catch (SftpPathNotFoundException notFoundEx)
        {
            throw new RemoteProtocolRejectionException("550", $"対象が見つかりません: {exact} ({notFoundEx.Message})", notFoundEx);
        }
    }

    public async Task<FtpStatus> UploadFileAsync(
        string localPath,
        string remotePath,
        bool createRemoteDir,
        IProgress<FtpProgress>? progress,
        CancellationToken ct)
    {
        var c = RequireClient();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        if (createRemoteDir)
        {
            int slash = exact.LastIndexOf('/');
            string parentDir = slash > 0 ? exact[..slash] : "/";
            if (parentDir != "/")
            {
                await CreateDirectoryAsync(parentDir, force: true, ct);
            }
        }

        ClearLastUploadedStreamSha256();
        long totalBytes = new FileInfo(localPath).Length;
        using var localStream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        using var hashing = new HashingReadStream(localStream);
        try
        {
            using var remoteStream = await c.OpenAsync(exact, FileMode.Create, FileAccess.Write, ct);

            byte[] buffer = new byte[65536];
            long sent = 0;
            int read;
            while ((read = await hashing.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
            {
                await remoteStream.WriteAsync(buffer.AsMemory(0, read), ct);
                sent += read;
                double pct = totalBytes > 0 ? Math.Min(100.0, sent * 100.0 / totalBytes) : 100.0;
                progress?.Report(new FtpProgress(pct, sent, 0, TimeSpan.Zero, localPath, exact, null));
            }
            await remoteStream.FlushAsync(ct);
            SetLastUploadedStreamSha256(hashing.TryFinalizeSha256Hex(), localPath, exact);
            return FtpStatus.Success;
        }
        finally
        {
            if (_lastUploadedStreamSha256 == null)
            {
                if (hashing.IsLinearUnbroken &&
                    hashing.HashedBytes == totalBytes &&
                    localStream.Position == totalBytes)
                {
                    SetLastUploadedStreamSha256(hashing.TryFinalizeSha256Hex(), localPath, exact, hashing.HashedBytes, totalBytes, hashing.BytesRead);
                }
                else if (hashing.BytesRead > 0 || hashing.HashedBytes > 0)
                {
                    SetLastUploadedStreamPartialUnproven(localPath, exact, hashing.HashedBytes, totalBytes, hashing.BytesRead);
                }
            }
        }
    }

    public async Task<FtpStatus> DownloadFileAsync(
        string localPath,
        string remotePath,
        IProgress<FtpProgress>? progress,
        CancellationToken ct)
    {
        var c = RequireClient();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        long totalBytes = await GetFileSizeAsync(exact, ct);

        using var remoteStream = await c.OpenAsync(exact, FileMode.Open, FileAccess.Read, ct);
        using var localStream = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

        byte[] buffer = new byte[65536];
        long received = 0;
        int read;
        while ((read = await remoteStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            await localStream.WriteAsync(buffer.AsMemory(0, read), ct);
            received += read;
            double pct = totalBytes > 0 ? Math.Min(100.0, received * 100.0 / totalBytes) : 0.0;
            progress?.Report(new FtpProgress(pct, received, 0, TimeSpan.Zero, localPath, exact, null));
        }
        await localStream.FlushAsync(ct);
        return FtpStatus.Success;
    }

    private Action<string, int, TimeSpan>? _onSftpWireCommandDetail;
    private Action<WireCommandObservation>? _onSftpWireCommandObservation;
    public void AttachWireCommandDetailObserver(Action<string, int, TimeSpan>? onWireCommandDetail)
        => _onSftpWireCommandDetail = onWireCommandDetail;
    public void AttachWireCommandObservationObserver(Action<WireCommandObservation>? onWireCommandObservation)
        => _onSftpWireCommandObservation = onWireCommandObservation;
    private void EmitNonFtpProbeObservation(string verb, int code, TimeSpan dur, bool isSyntheticCode = true)
    {
        _onSftpWireCommandDetail?.Invoke(verb, code, dur);
        if (_onSftpWireCommandObservation != null)
        {
            _onSftpWireCommandObservation(new WireCommandObservation(verb, IsCommandSent: true, 0, false, TimeSpan.Zero, TimeSpan.Zero, IsSyntheticStatusCode: isSyntheticCode));
            _onSftpWireCommandObservation(new WireCommandObservation(verb, IsCommandSent: false, code, IsFinalReply: true, dur, dur, IsSyntheticStatusCode: isSyntheticCode));
        }
    }

    /// <summary>v2.7.16 (F5): 5引数版オーバーロードを各プロトコル固有の単一往復プローブへ直接委譲する。</summary>
    public Task<RemoteFileMetadataProbe> ProbeRemoteFileMetadataAtomicAsync(
        string remotePath,
        bool isManagedInternalTempFile,
        bool parentDirGuaranteedAccessible,
        bool allowSharedParentListing,
        CancellationToken ct)
        => ProbeRemoteFileMetadataAtomicAsync(remotePath, isManagedInternalTempFile, parentDirGuaranteedAccessible, ct);

    public async Task<RemoteFileMetadataProbe> ProbeRemoteFileMetadataAtomicAsync(
        string remotePath,
        bool isManagedInternalTempFile,
        bool parentDirGuaranteedAccessible,
        CancellationToken ct)
    {
        var c = RequireClient();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        if (exact == "/")
            return new RemoteFileMetadataProbe(RemoteFileExistence.DirectoryConflict, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: true);
        var sw = (_onSftpWireCommandDetail != null || _onSftpWireCommandObservation != null) ? Stopwatch.StartNew() : null;
        try
        {
            ISftpFile file = await c.GetAsync(exact, ct).ConfigureAwait(false);
            if (sw != null) { sw.Stop(); EmitNonFtpProbeObservation("SFTP_LSTAT", 200, sw.Elapsed); }
            if (file.IsSymbolicLink)
                return new RemoteFileMetadataProbe(RemoteFileExistence.Unknown, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: true);
            if (file.IsDirectory)
                return new RemoteFileMetadataProbe(RemoteFileExistence.DirectoryConflict, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: true);
            if (!file.IsRegularFile)
                return new RemoteFileMetadataProbe(RemoteFileExistence.Unknown, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: true);
            long sz = file.Length;
            DateTime modUtc = file.LastWriteTimeUtc > DateTime.MinValue ? DateTime.SpecifyKind(file.LastWriteTimeUtc, DateTimeKind.Utc) : DateTime.MinValue;
            return new RemoteFileMetadataProbe(
                RemoteFileExistence.Exists,
                sz,
                sz >= 0 ? RemoteMetadataProbeStatus.Succeeded : RemoteMetadataProbeStatus.Unknown,
                modUtc,
                modUtc > DateTime.MinValue ? RemoteMetadataProbeStatus.Succeeded : RemoteMetadataProbeStatus.Unknown,
                FromSingleAtomicCommand: true);
        }
        catch (SftpPathNotFoundException)
        {
            if (sw != null) { sw.Stop(); EmitNonFtpProbeObservation("SFTP_LSTAT", 550, sw.Elapsed); }
            return new RemoteFileMetadataProbe(RemoteFileExistence.NotFound, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            if (sw != null) { sw.Stop(); EmitNonFtpProbeObservation("SFTP_LSTAT", 451, sw.Elapsed); }
            return new RemoteFileMetadataProbe(RemoteFileExistence.Unknown, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: false);
        }
    }

    public async Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
    {
        var c = RequireClient();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        if (exact == "/") return RemoteFileExistence.DirectoryConflict;

        try
        {
            int lastSlash = exact.LastIndexOf('/');
            string parentDir = lastSlash > 0 ? exact[..lastSlash] : "/";
            string leaf = exact[(lastSlash + 1)..];
            try
            {
                await foreach (ISftpFile f in c.ListDirectoryAsync(parentDir, ct))
                {
                    if (string.Equals(f.Name, leaf, StringComparison.Ordinal))
                    {
                        if (f.IsSymbolicLink) return RemoteFileExistence.Unknown;
                        if (f.IsDirectory) return RemoteFileExistence.DirectoryConflict;
                        return f.IsRegularFile ? RemoteFileExistence.Exists : RemoteFileExistence.Unknown;
                    }
                }
                return RemoteFileExistence.NotFound;
            }
            catch (SftpPathNotFoundException)
            {
                return RemoteFileExistence.NotFound;
            }
            catch (SftpPermissionDeniedException)
            {
            }

            ISftpFile file = await c.GetAsync(exact, ct);
            if (file.IsSymbolicLink) return RemoteFileExistence.Unknown;
            if (file.IsDirectory) return RemoteFileExistence.DirectoryConflict;
            return file.IsRegularFile ? RemoteFileExistence.Exists : RemoteFileExistence.Unknown;
        }
        catch (SftpPathNotFoundException)
        {
            return RemoteFileExistence.NotFound;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex))
        {
            throw;
        }
        catch
        {
            return RemoteFileExistence.Unknown;
        }
    }

    public async Task<RemoteDirectoryExistence> CheckDirectoryExistsStrictlyAsync(string remotePath, CancellationToken ct)
    {
        var c = RequireClient();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        if (exact == "/") return RemoteDirectoryExistence.DirectoryExists;

        try
        {
            // 親ディレクトリ一覧から確認することでシンボリックリンク（ディレクトリへのリンク含む）を確実に Unknown 扱いする
            int lastSlash = exact.LastIndexOf('/');
            string parentDir = lastSlash > 0 ? exact[..lastSlash] : "/";
            string leaf = exact[(lastSlash + 1)..];
            try
            {
                await foreach (ISftpFile f in c.ListDirectoryAsync(parentDir, ct))
                {
                    if (string.Equals(f.Name, leaf, StringComparison.Ordinal))
                    {
                        if (f.IsSymbolicLink) return RemoteDirectoryExistence.Unknown;
                        return f.IsDirectory
                            ? RemoteDirectoryExistence.DirectoryExists
                            : RemoteDirectoryExistence.FileConflict;
                    }
                }
                return RemoteDirectoryExistence.NotFound;
            }
            catch (SftpPathNotFoundException)
            {
                return RemoteDirectoryExistence.NotFound;
            }
            catch (SftpPermissionDeniedException)
            {
            }

            ISftpFile file = await c.GetAsync(exact, ct);
            if (file.IsSymbolicLink) return RemoteDirectoryExistence.Unknown;
            return file.IsDirectory
                ? RemoteDirectoryExistence.DirectoryExists
                : RemoteDirectoryExistence.FileConflict;
        }
        catch (SftpPathNotFoundException)
        {
            return RemoteDirectoryExistence.NotFound;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex))
        {
            throw;
        }
        catch
        {
            return RemoteDirectoryExistence.Unknown;
        }
    }

    public async Task<RemoteFileExistence> CheckItemExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
    {
        var st = await CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile, ct);
        return st == RemoteFileExistence.DirectoryConflict ? RemoteFileExistence.Exists : st;
    }

    public async Task<long> VerifyFileKindAndSizeAsync(string remoteDir, string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
    {
        var st = await CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile, ct);
        if (st != RemoteFileExistence.Exists) return -2;
        return await GetFileSizeAsync(remotePath, ct);
    }

    private void DisposeInner()
    {
        if (_client != null)
        {
            try { if (_client.IsConnected) _client.Disconnect(); } catch { }
            try { _client.Dispose(); } catch { }
            _client = null;
        }
        foreach (var d in _authDisposables)
        {
            try { d.Dispose(); } catch { }
        }
        _authDisposables.Clear();
    }

    public ValueTask DisposeAsync()
    {
        DisposeInner();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// P2-01 (v1.1.10): WebDAV / Amazon S3 通信で、利用者が指定した接続先以外のホスト・スキーム・ポートへ
/// アップロード内容や認証情報（Basic 認証 / S3 セッショントークン）がリダイレクト送信されることを防ぐ厳格検証ヘルパー。
/// </summary>
internal static class HttpRedirectSecurityHelper
{
    public static bool IsRedirectStatusCode(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Redirect
            or HttpStatusCode.RedirectMethod
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    public static bool TryResolveSameOriginRedirectUri(
        Uri requestUri,
        Uri? locationHeader,
        out Uri? resolvedTarget,
        out string rejectReason)
    {
        resolvedTarget = null;
        rejectReason = "";

        if (locationHeader == null)
        {
            rejectReason = "Location ヘッダーが指定されていません。";
            return false;
        }

        Uri candidate;
        try
        {
            candidate = locationHeader.IsAbsoluteUri
                ? locationHeader
                : new Uri(requestUri, locationHeader);
        }
        catch (Exception ex)
        {
            rejectReason = $"Location ヘッダーの解析に失敗しました ({ex.Message})。";
            return false;
        }

        if (!string.IsNullOrEmpty(candidate.UserInfo))
        {
            rejectReason = $"ユーザー情報を含むリダイレクト先は許可されていません ({candidate.GetLeftPart(UriPartial.Authority)})。";
            return false;
        }

        bool sameScheme = string.Equals(requestUri.Scheme, candidate.Scheme, StringComparison.OrdinalIgnoreCase);
        bool sameHost = string.Equals(requestUri.IdnHost, candidate.IdnHost, StringComparison.OrdinalIgnoreCase);
        bool samePort = requestUri.Port == candidate.Port;

        if (!sameScheme || !sameHost || !samePort)
        {
            rejectReason =
                $"指定接続先 ({requestUri.Scheme}://{requestUri.IdnHost}:{requestUri.Port}) と異なるリダイレクト先 ({candidate.Scheme}://{candidate.IdnHost}:{candidate.Port}) への転送をセキュリティ保護のためブロックしました。";
            return false;
        }

        resolvedTarget = candidate;
        return true;
    }

    public static string FormatRedirectBlockDetail(HttpResponseMessage resp, Uri? requestUri)
    {
        int code = (int)resp.StatusCode;
        Uri? loc = resp.Headers.Location;
        if (loc == null)
        {
            return $"HTTP {code} {resp.ReasonPhrase}";
        }
        if (requestUri != null && !TryResolveSameOriginRedirectUri(requestUri, loc, out _, out string reason))
        {
            return $"HTTP {code}: {reason}";
        }
        return $"HTTP {code} -> {loc}";
    }
}

internal sealed class WebDavRemoteStorageClient : IRemoteStorageClient
{
    private string? _lastUploadedStreamSha256;
    private UploadedStreamSha256Record? _lastUploadedStreamSha256Record;
    private long _uploadStreamHashSeq;
    public string? LastUploadedStreamSha256 => _lastUploadedStreamSha256;
    public UploadedStreamSha256Record? LastUploadedStreamSha256Record => _lastUploadedStreamSha256Record;
    public void ClearLastUploadedStreamSha256()
    {
        _lastUploadedStreamSha256 = null;
        _lastUploadedStreamSha256Record = null;
    }
    private void SetLastUploadedStreamSha256(string? sha, string localPath, string remotePath, long hashedBytes = -1L, long expectedLength = -1L, long bytesRead = -1L)
    {
        _lastUploadedStreamSha256 = sha;
        long effectiveBytesRead = bytesRead >= 0 ? bytesRead : hashedBytes;
        _lastUploadedStreamSha256Record = !string.IsNullOrWhiteSpace(sha)
            ? new UploadedStreamSha256Record(sha, localPath, remotePath, Interlocked.Increment(ref _uploadStreamHashSeq), IsComplete: true, HashedBytes: hashedBytes, ExpectedLength: expectedLength, BytesRead: effectiveBytesRead)
            : null;
    }
    private void SetLastUploadedStreamPartialUnproven(string localPath, string remotePath, long hashedBytes, long expectedLength, long bytesRead = -1L)
    {
        _lastUploadedStreamSha256 = null;
        long effectiveBytesRead = bytesRead >= 0 ? bytesRead : hashedBytes;
        _lastUploadedStreamSha256Record = new UploadedStreamSha256Record(
            "", localPath, remotePath, Interlocked.Increment(ref _uploadStreamHashSeq),
            IsComplete: false, HashedBytes: hashedBytes, ExpectedLength: expectedLength, BytesRead: effectiveBytesRead);
    }
    private static readonly HttpMethod MethodPropfind = new("PROPFIND");
    private static readonly HttpMethod MethodMkcol = new("MKCOL");
    private static readonly HttpMethod MethodMove = new("MOVE");

    private const string PropfindBody =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        "<d:propfind xmlns:d=\"DAV:\"><d:prop>" +
        "<d:resourcetype/><d:getcontentlength/><d:getlastmodified/>" +
        "</d:prop></d:propfind>";

    private readonly FtpConnectionInfo _info;
    private readonly string _basePath;
    private readonly bool _useHttps;
    private readonly bool _preferDownloadCompression;
    private readonly Func<bool>? _shouldAllowDownloadCompression;
    private readonly Func<bool>? _tryBeginCompressedRequest;
    private readonly Action? _onEndCompressedRequest;
    private readonly Action<string, long, long>? _onDownloadCompressionObserved;
    private readonly Action<string, long, long, bool>? _onDownloadCompressionObservedDetailed;
    private readonly Action<string>? _onCompressionFallback;
    private readonly Action? _onAppliedStandardSwitch;
    private HttpClient? _http;
    private bool _connected;
    private bool _localCompressionFallbackTriggered;
    private int _appliedStandardSwitchNotified;
    private string _observedDownloadEncoding = "none";
    private long _lastDownloadWireBytes;
    private long _lastDownloadPlaintextBytes;
    private bool _sendPreemptiveBasicAuth;
    private IReadOnlyList<UnsupportedRemoteEntry> _lastListingUnsupportedEntries = Array.Empty<UnsupportedRemoteEntry>();

    public IReadOnlyList<UnsupportedRemoteEntry> LastListingUnsupportedEntries => _lastListingUnsupportedEntries;

    public WebDavRemoteStorageClient(
        FtpConnectionInfo info,
        bool preferDownloadCompression = false,
        Action<string, long, long>? onDownloadCompressionObserved = null,
        Action<string, long, long, bool>? onDownloadCompressionObservedDetailed = null,
        Func<bool>? shouldAllowDownloadCompression = null,
        Action<string>? onCompressionFallback = null,
        Action? onAppliedStandardSwitch = null,
        Func<bool>? tryBeginCompressedRequest = null,
        Action? onEndCompressedRequest = null)
    {
        _info = info;
        _useHttps = info.Encryption != EncryptionOption.WebDavHttp;
        _basePath = NormalizeWebDavBasePath(info.WebDavBasePath);
        _preferDownloadCompression = preferDownloadCompression;
        _onDownloadCompressionObserved = onDownloadCompressionObserved;
        _onDownloadCompressionObservedDetailed = onDownloadCompressionObservedDetailed;
        _shouldAllowDownloadCompression = shouldAllowDownloadCompression;
        _onCompressionFallback = onCompressionFallback;
        _onAppliedStandardSwitch = onAppliedStandardSwitch;
        _tryBeginCompressedRequest = tryBeginCompressedRequest;
        _onEndCompressedRequest = onEndCompressedRequest;
    }

    public bool IsConnected => _connected && _http != null;
    public bool SupportsChmod => false;
    public string EstablishedProtocolSummary => _useHttps ? "WebDAV (HTTPS)" : "WebDAV (HTTP)";
    private bool IsDownloadCompressionCurrentlyAllowed()
    {
        if (_localCompressionFallbackTriggered) return false;
        return _shouldAllowDownloadCompression != null ? _shouldAllowDownloadCompression() : _preferDownloadCompression;
    }
    public bool IsCompressionActive => IsDownloadCompressionCurrentlyAllowed() && !string.Equals(_observedDownloadEncoding, "none", StringComparison.OrdinalIgnoreCase);
    public string NegotiatedCompressionAlgorithm => IsCompressionActive ? $"http-{_observedDownloadEncoding}" : "none";
    internal long LastDownloadWireBytes => Interlocked.Read(ref _lastDownloadWireBytes);
    internal long LastDownloadPlaintextBytes => Interlocked.Read(ref _lastDownloadPlaintextBytes);

    public Task SetPermissionsAsync(string remotePath, int decimalOctalMode, bool applySpecialBits, CancellationToken ct, int? knownExistingSpecialBits = null, bool? targetIsDirectory = null)
        => throw new NotSupportedException("WebDAV プロトコルは UNIX パーミッション変更 (CHMOD) に対応していません。");
    public FtpEncryptionMode? EstablishedFtpEncryptionMode => null;

    /// <summary>
    /// v2.3.32 (P1-01): 確定済みリモート WebDAV ベースパスの正規化。
    /// ・ファイル／フォルダ名に含まれる末尾空白・先頭空白（例: "/project ", "/project  ", "/ "）を削除せず厳密保持する。
    /// ・空文字・空白のみ（区切り文字なし）はルート "/" として扱う。
    /// </summary>
    public static string NormalizeWebDavBasePath(string? remoteBasePath)
    {
        if (string.IsNullOrEmpty(remoteBasePath)) return "/";
        if (!remoteBasePath.Contains('/') && !remoteBasePath.Contains('\\') && string.IsNullOrWhiteSpace(remoteBasePath))
            return "/";

        string cleaned = remoteBasePath.Replace('\\', '/');
        // 先頭が '/' でない場合のみ、先頭スラッシュ前の誤入力空白（例: "  /dav"）を除去して正規化
        int firstSlash = cleaned.IndexOf('/');
        if (firstSlash > 0 && string.IsNullOrWhiteSpace(cleaned[..firstSlash]))
        {
            cleaned = cleaned[firstSlash..];
        }
        if (!cleaned.StartsWith('/')) cleaned = "/" + cleaned;
        while (cleaned.Length > 1 && cleaned.EndsWith('/')) cleaned = cleaned[..^1];
        return cleaned;
    }

    /// <summary>
    /// v2.3.32 (P1-01): UI テキストボックスからの WebDAV ベースパス入力整形。
    /// ・空欄や空白のみ（'/' なし）は "/" とする。
    /// ・'/' 以降のセグメント内空白（例: "/project ", "/ "）は保持し、'/' 前の誤入力空白のみ除去する。
    /// </summary>
    public static string NormalizeWebDavBasePathUserInput(string? rawInput)
        => NormalizeWebDavBasePath(rawInput);

    /// <summary>
    /// v2.3.32 (P1-01): 確定済み WebDAV ベースパスに制御文字・相対参照 (./..)・空セグメント (//) 等の
    /// 不正または対応不能な特殊パスが含まれていないか検証する（末尾空白フォルダ名自体は正当として許容）。
    /// </summary>
    internal static bool ValidateWebDavBasePath(string? basePath, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrEmpty(basePath)) return true;
        if (basePath.Any(char.IsControl))
        {
            errorMessage = LocalizationManager.T("msg.conn_invalid_webdav_url_path", basePath);
            return false;
        }
        string norm = NormalizeWebDavBasePath(basePath);
        if (norm == "/") return true;
        if (norm.Contains("//", StringComparison.Ordinal))
        {
            errorMessage = LocalizationManager.T("msg.conn_invalid_webdav_url_path", basePath);
            return false;
        }
        foreach (string seg in norm.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg is "." or "..")
            {
                errorMessage = LocalizationManager.T("msg.conn_invalid_webdav_url_path", basePath);
                return false;
            }
        }
        return true;
    }

    private static bool IsAsciiHexDigit(char c)
        => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    /// <summary>
    /// v2.3.31 (P1-01): WebDAV URL の生パス部をセグメント単位で安全検証し、内部の非エンコード形式パスへ 1 回のみデコードする。
    /// ・スペース (%20)・日本語 (%E3%83%...)・リテラル % (%25) を二重エンコードせずに正確な内部パスへ変換。
    /// ・不正パーセント表記 (%ZZ 等)、エンコード済み区切り文字 (%2F / %5C / %00)、相対参照 (. / ..)、バックスラッシュは曖昧入力として拒否。
    /// </summary>
    internal static bool TryParseAndDecodeWebDavUrlPath(
        string? rawUrl,
        out string decodedBasePath,
        out bool explicitlySpecifiesRoot,
        out string? errorMessage)
    {
        decodedBasePath = "/";
        explicitlySpecifiesRoot = false;
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(rawUrl)) return true;

        string s = rawUrl.Trim();
        int schemeEnd = s.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0) return true;
        int authStart = schemeEnd + 3;
        int queryOrFrag = s.IndexOfAny(new[] { '?', '#' }, authStart);
        int pathEnd = queryOrFrag >= 0 ? queryOrFrag : s.Length;
        int slashIdx = s.IndexOf('/', authStart);
        if (slashIdx < 0 || slashIdx >= pathEnd)
        {
            return true;
        }

        string rawPath = s[slashIdx..pathEnd];
        if (rawPath.Contains('\\') || rawPath.Any(char.IsControl))
        {
            errorMessage = LocalizationManager.T("msg.conn_invalid_webdav_url_path", rawPath);
            return false;
        }

        string trimmedTrailing = rawPath.TrimEnd('/');
        if (trimmedTrailing.Length == 0)
        {
            decodedBasePath = "/";
            explicitlySpecifiesRoot = true;
            return true;
        }

        if (trimmedTrailing.Contains("//", StringComparison.Ordinal))
        {
            errorMessage = LocalizationManager.T("msg.conn_invalid_webdav_url_path", rawPath);
            return false;
        }

        var decodedSegments = new List<string>();
        foreach (string seg in trimmedTrailing.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            for (int i = 0; i < seg.Length; i++)
            {
                if (seg[i] == '%')
                {
                    if (i + 2 >= seg.Length || !IsAsciiHexDigit(seg[i + 1]) || !IsAsciiHexDigit(seg[i + 2]))
                    {
                        errorMessage = LocalizationManager.T("msg.conn_invalid_webdav_url_path", rawPath);
                        return false;
                    }
                    i += 2;
                }
            }

            string decoded = Uri.UnescapeDataString(seg);
            if (string.IsNullOrEmpty(decoded) ||
                decoded is "." or ".." ||
                decoded.Contains('/') ||
                decoded.Contains('\\') ||
                decoded.Any(char.IsControl))
            {
                errorMessage = LocalizationManager.T("msg.conn_invalid_webdav_url_path", rawPath);
                return false;
            }
            decodedSegments.Add(decoded);
        }

        decodedBasePath = decodedSegments.Count == 0
            ? "/"
            : "/" + string.Join("/", decodedSegments);
        explicitlySpecifiesRoot = decodedBasePath == "/";
        return true;
    }

    internal static string NormalizeHostOnly(string rawHost)
    {
        string h = (rawHost ?? "").Trim();
        if (string.IsNullOrEmpty(h)) return "";
        // ブラケットなし IPv6 リテラル (例: "::1", "2001:db8::1") をブラケット付き正規表現へ保護
        if (!h.Contains("://", StringComparison.Ordinal) &&
            !h.Contains('/') &&
            !h.StartsWith('[') &&
            System.Net.IPAddress.TryParse(h, out var rawIp) &&
            rawIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return $"[{rawIp}]";
        }
        string withScheme = h.Contains("://", StringComparison.Ordinal) ? h : "https://" + h;
        if (Uri.TryCreate(withScheme, UriKind.Absolute, out var parsed) && !string.IsNullOrWhiteSpace(parsed.Host))
        {
            return parsed.Host;
        }
        if (h.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) h = h[8..];
        else if (h.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) h = h[7..];
        int slash = h.IndexOf('/');
        if (slash >= 0) h = h[..slash];
        int colon = h.LastIndexOf(':');
        if (colon > 0 && !h.Contains(']') && h.IndexOf(':') == colon) h = h[..colon];
        return h.TrimEnd('/');
    }

    internal static Uri BuildWebDavUri(string host, int port, bool useHttps, string basePath, string remotePath, bool trailingSlash = false)
    {
        string scheme = useHttps ? "https" : "http";
        string cleanHost = NormalizeHostOnly(host);

        string normBase = NormalizeWebDavBasePath(basePath);
        string exactRemote = FtpTransferEngine.ValidateExactRemotePath(remotePath);

        var combinedSegments = new List<string>();
        if (normBase != "/")
        {
            combinedSegments.AddRange(normBase.Split('/', StringSplitOptions.RemoveEmptyEntries));
        }
        if (exactRemote != "/")
        {
            combinedSegments.AddRange(exactRemote.Split('/', StringSplitOptions.RemoveEmptyEntries));
        }

        string encodedPath = combinedSegments.Count == 0
            ? "/"
            : "/" + string.Join("/", combinedSegments.Select(Uri.EscapeDataString));
        if (trailingSlash && !encodedPath.EndsWith('/'))
        {
            encodedPath += "/";
        }

        bool isDefaultPort = (useHttps && port == 443) || (!useHttps && port == 80);
        string authority = isDefaultPort ? cleanHost : $"{cleanHost}:{port}";
        return new Uri($"{scheme}://{authority}{encodedPath}");
    }

    internal static int ParseHttpStatusCodeFromDavStatus(string? statusLine)
    {
        if (string.IsNullOrWhiteSpace(statusLine)) return 0;
        var parts = statusLine.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int code))
        {
            return code;
        }
        return 0;
    }

    internal static List<(string Href, int StatusCode, string RawStatus)> ParseMultiStatusEntries(string xml)
    {
        var list = new List<(string Href, int StatusCode, string RawStatus)>();
        if (string.IsNullOrWhiteSpace(xml)) return list;

        var doc = XDocument.Parse(xml);
        foreach (var resp in doc.Descendants().Where(e => e.Name.LocalName == "response"))
        {
            string href = resp.Elements().FirstOrDefault(e => e.Name.LocalName == "href")?.Value?.Trim() ?? "";
            var directStatus = resp.Elements().FirstOrDefault(e => e.Name.LocalName == "status")?.Value?.Trim();
            if (!string.IsNullOrEmpty(directStatus))
            {
                list.Add((href, ParseHttpStatusCodeFromDavStatus(directStatus), directStatus));
                continue;
            }

            var propstats = resp.Elements().Where(e => e.Name.LocalName == "propstat").ToList();
            if (propstats.Count > 0)
            {
                foreach (var ps in propstats)
                {
                    string st = ps.Elements().FirstOrDefault(e => e.Name.LocalName == "status")?.Value?.Trim() ?? "";
                    list.Add((href, ParseHttpStatusCodeFromDavStatus(st), st));
                }
            }
            else
            {
                list.Add((href, 0, ""));
            }
        }
        return list;
    }

    internal static void ValidateMultiStatusMutationResponse(string xml, string context)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            throw new RemotePathOperationIOException("WebDAV 207 Multi-Status の応答本文が空のため結果を確定できません", context);
        }

        List<(string Href, int StatusCode, string RawStatus)> entries;
        try
        {
            entries = ParseMultiStatusEntries(xml);
        }
        catch (Exception ex)
        {
            throw new RemotePathOperationIOException($"WebDAV 207 Multi-Status の XML 解析に失敗しました ({ex.Message})", context, ex);
        }

        if (entries.Count == 0)
        {
            throw new RemotePathOperationIOException("WebDAV 207 Multi-Status に結果エントリが含まれていません", context);
        }

        var failures = entries.Where(e => e.StatusCode < 200 || e.StatusCode >= 300).ToList();
        if (failures.Count == 0) return;

        if (failures.Any(f => f.StatusCode == 401))
        {
            throw new RemoteAuthenticationException($"WebDAV 認証エラー (207内 401): {context}");
        }

        var first = failures[0];
        string detail = $"{first.Href} => {(first.StatusCode > 0 ? first.StatusCode.ToString(CultureInfo.InvariantCulture) : "Unknown")} ({first.RawStatus})";
        if (first.StatusCode is >= 400 and < 500)
        {
            throw new RemoteProtocolRejectionException(
                first.StatusCode.ToString(CultureInfo.InvariantCulture),
                $"WebDAV 操作が一部または全部拒否されました ({failures.Count}件失敗: {detail}): {context}");
        }

        throw new RemotePathOperationIOException($"WebDAV 207 Multi-Status 内に失敗または不明ステータスが含まれています ({failures.Count}件, status={(first.StatusCode > 0 ? first.StatusCode.ToString(CultureInfo.InvariantCulture) : "Unknown")})", $"{context} ({detail})");
    }

    internal static bool ShouldEnablePreemptiveBasicAuth(
        HttpStatusCode statusCode,
        IEnumerable<string> wwwAuthenticateSchemes,
        bool hasCredentials)
    {
        if (!hasCredentials) return false;
        if (statusCode != HttpStatusCode.Unauthorized) return false;

        bool offersBasic = false;
        bool offersDigest = false;
        foreach (string scheme in wwwAuthenticateSchemes)
        {
            if (scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)) offersBasic = true;
            if (scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase)) offersDigest = true;
        }
        return offersBasic && !offersDigest;
    }

    internal sealed record WebDavPropfindItem(
        FtpListItem ListItem,
        bool IsExactRequestedSelf,
        bool HasKnownResourceType,
        bool HasKnownContentLength,
        int ResponseStatusCode,
        bool IsResourceNotFound = false);

    internal static RemoteFileExistence ClassifySinglePropfindFileExistence(WebDavPropfindItem? item)
    {
        if (item == null || item.IsResourceNotFound) return RemoteFileExistence.NotFound;
        if (item.ResponseStatusCode is < 200 or >= 300) return RemoteFileExistence.Unknown;
        if (!item.HasKnownResourceType) return RemoteFileExistence.Unknown;
        return item.ListItem.Type switch
        {
            FtpObjectType.Directory => RemoteFileExistence.DirectoryConflict,
            FtpObjectType.File => RemoteFileExistence.Exists,
            _ => RemoteFileExistence.Unknown
        };
    }

    internal static RemoteDirectoryExistence ClassifySinglePropfindDirectoryExistence(WebDavPropfindItem? item)
    {
        if (item == null || item.IsResourceNotFound) return RemoteDirectoryExistence.NotFound;
        if (item.ResponseStatusCode is < 200 or >= 300) return RemoteDirectoryExistence.Unknown;
        if (!item.HasKnownResourceType) return RemoteDirectoryExistence.Unknown;
        return item.ListItem.Type switch
        {
            FtpObjectType.Directory => RemoteDirectoryExistence.DirectoryExists,
            FtpObjectType.File => RemoteDirectoryExistence.FileConflict,
            _ => RemoteDirectoryExistence.Unknown
        };
    }

    internal static List<WebDavPropfindItem> ParsePropfindDetailedXml(
        string xml,
        string basePath,
        string requestedRemotePath,
        bool includeSelf,
        bool includeFailedChildren = false)
    {
        var results = new List<WebDavPropfindItem>();
        if (string.IsNullOrWhiteSpace(xml)) return results;

        var doc = XDocument.Parse(xml);
        string normBase = NormalizeWebDavBasePath(basePath);
        string exactReq = FtpTransferEngine.ValidateExactRemotePath(requestedRemotePath);

        string expectedSelfFullPath = normBase == "/"
            ? exactReq
            : (exactReq == "/" ? normBase : normBase + exactReq);
        string expectedSelfTrimmed = expectedSelfFullPath.TrimEnd('/');
        if (string.IsNullOrEmpty(expectedSelfTrimmed)) expectedSelfTrimmed = "/";

        foreach (var resp in doc.Descendants().Where(e => e.Name.LocalName == "response"))
        {
            string? rawHref = resp.Elements().FirstOrDefault(e => e.Name.LocalName == "href")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(rawHref)) continue;

            string decodedPath;
            if (Uri.TryCreate(rawHref, UriKind.Absolute, out var absUri))
            {
                decodedPath = Uri.UnescapeDataString(absUri.AbsolutePath);
            }
            else
            {
                int qIdx = rawHref.IndexOf('?');
                string pathOnly = qIdx >= 0 ? rawHref[..qIdx] : rawHref;
                decodedPath = Uri.UnescapeDataString(pathOnly);
            }

            if (!decodedPath.StartsWith('/')) decodedPath = "/" + decodedPath;
            string trimmedPath = decodedPath.TrimEnd('/');
            if (string.IsNullOrEmpty(trimmedPath)) trimmedPath = "/";

            // P2-04 (v0.9.2) / P2-01 (v0.9.5): Linux 等の大文字小文字区別サーバーで /App 要求時に /app を自己応答と誤認しないよう厳密一致を優先する
            bool isExactCaseSelf = string.Equals(trimmedPath, expectedSelfTrimmed, StringComparison.Ordinal);
            bool isCaseInsensitiveSelf = isExactCaseSelf || string.Equals(trimmedPath, expectedSelfTrimmed, StringComparison.OrdinalIgnoreCase);
            if (isExactCaseSelf && !includeSelf) continue;
            if (!isCaseInsensitiveSelf && (!includeSelf || includeFailedChildren) && expectedSelfTrimmed != "/" &&
                !trimmedPath.StartsWith(expectedSelfTrimmed + "/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            bool isSelf = isExactCaseSelf;

            var okProps = new List<XElement>();
            int firstNonOkStatus = 0;
            foreach (var ps in resp.Elements().Where(e => e.Name.LocalName == "propstat"))
            {
                string statusText = ps.Elements().FirstOrDefault(e => e.Name.LocalName == "status")?.Value ?? "";
                int stCode = ParseHttpStatusCodeFromDavStatus(statusText);
                if (stCode is >= 200 and < 300)
                {
                    var propEl = ps.Elements().FirstOrDefault(e => e.Name.LocalName == "prop");
                    if (propEl != null) okProps.Add(propEl);
                }
                else if (firstNonOkStatus == 0 && stCode > 0)
                {
                    firstNonOkStatus = stCode;
                }
            }

            int directRespStatus = ParseHttpStatusCodeFromDavStatus(
                resp.Elements().FirstOrDefault(e => e.Name.LocalName == "status")?.Value);

            string ResolveVirtualPathFromTrimmed(string rawTrimmed)
            {
                string vp = rawTrimmed;
                if (normBase != "/")
                {
                    if (string.Equals(rawTrimmed, normBase, StringComparison.OrdinalIgnoreCase))
                    {
                        vp = "/";
                    }
                    else if (rawTrimmed.StartsWith(normBase + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        vp = rawTrimmed[normBase.Length..];
                    }
                }
                return string.IsNullOrEmpty(vp) ? "/" : vp;
            }

            if (okProps.Count == 0)
            {
                // P2-02 (v0.9.3 / v0.9.4) / P2-01 (v0.9.5): リソース自体の <d:status>404</d:status> と、属性欠落・権限拒否(403/423等)を厳密に分離する。
                bool isResourceNotFound = directRespStatus == 404;
                int errCode = directRespStatus > 0 ? directRespStatus : firstNonOkStatus;
                if (includeSelf && isSelf)
                {
                    results.Add(new WebDavPropfindItem(
                        new FtpListItem { Name = "", FullName = exactReq, Type = FtpObjectType.Link, Size = -1, Modified = DateTime.MinValue },
                        IsExactRequestedSelf: true,
                        HasKnownResourceType: false,
                        HasKnownContentLength: false,
                        ResponseStatusCode: errCode,
                        IsResourceNotFound: isResourceNotFound));
                }
                else if (includeSelf && isCaseInsensitiveSelf)
                {
                    string ciVirtPath = ResolveVirtualPathFromTrimmed(trimmedPath);
                    results.Add(new WebDavPropfindItem(
                        new FtpListItem { Name = "", FullName = ciVirtPath, Type = FtpObjectType.Link, Size = -1, Modified = DateTime.MinValue },
                        IsExactRequestedSelf: false,
                        HasKnownResourceType: false,
                        HasKnownContentLength: false,
                        ResponseStatusCode: errCode,
                        IsResourceNotFound: isResourceNotFound));
                }
                else if ((!includeSelf || includeFailedChildren) && !isCaseInsensitiveSelf && !isResourceNotFound)
                {
                    // P2-02 (v0.9.4): Depth:1 一覧で属性取得失敗(403 Forbidden / 423 Locked / propstat 404等)した子項目も無言除外せず記録する
                    string childVirtPath = ResolveVirtualPathFromTrimmed(trimmedPath);
                    string childName = childVirtPath == "/" ? "/" : childVirtPath[(childVirtPath.LastIndexOf('/') + 1)..];
                    if (!string.IsNullOrEmpty(childName))
                    {
                        results.Add(new WebDavPropfindItem(
                            new FtpListItem
                            {
                                Name = childName,
                                FullName = childVirtPath,
                                Type = rawHref.EndsWith('/') ? FtpObjectType.Directory : FtpObjectType.Link,
                                Size = -1,
                                Modified = DateTime.MinValue
                            },
                            IsExactRequestedSelf: false,
                            HasKnownResourceType: false,
                            HasKnownContentLength: false,
                            ResponseStatusCode: errCode,
                            IsResourceNotFound: false));
                    }
                }
                continue;
            }

            XElement? resourceTypeEl = okProps
                .SelectMany(p => p.Elements())
                .FirstOrDefault(e => e.Name.LocalName == "resourcetype");
            bool hasKnownType = resourceTypeEl != null;
            bool isCollection = resourceTypeEl?.Elements().Any(e => e.Name.LocalName == "collection") == true;
            if (!hasKnownType && rawHref.EndsWith('/'))
            {
                hasKnownType = true;
                isCollection = true;
            }

            long size = -1;
            bool hasKnownLen = false;
            string? lenText = okProps
                .SelectMany(p => p.Elements())
                .FirstOrDefault(e => e.Name.LocalName == "getcontentlength")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(lenText) &&
                long.TryParse(lenText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedLen) &&
                parsedLen >= 0)
            {
                size = parsedLen;
                hasKnownLen = true;
            }

            DateTime modified = DateTime.MinValue;
            string? modText = okProps
                .SelectMany(p => p.Elements())
                .FirstOrDefault(e => e.Name.LocalName == "getlastmodified")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(modText) &&
                DateTimeOffset.TryParse(modText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            {
                modified = dto.UtcDateTime;
            }

            string virtualPath = trimmedPath;
            if (normBase != "/")
            {
                if (string.Equals(trimmedPath, normBase, StringComparison.OrdinalIgnoreCase))
                {
                    virtualPath = "/";
                }
                else if (trimmedPath.StartsWith(normBase + "/", StringComparison.OrdinalIgnoreCase))
                {
                    virtualPath = trimmedPath[normBase.Length..];
                }
            }
            if (string.IsNullOrEmpty(virtualPath)) virtualPath = "/";

            string name = virtualPath == "/"
                ? "/"
                : virtualPath[(virtualPath.LastIndexOf('/') + 1)..];
            if (string.IsNullOrEmpty(name)) continue;

            var objType = !hasKnownType
                ? FtpObjectType.Link
                : (isCollection ? FtpObjectType.Directory : FtpObjectType.File);

            results.Add(new WebDavPropfindItem(
                new FtpListItem
                {
                    Name = name,
                    FullName = virtualPath,
                    Type = objType,
                    Size = isCollection ? 0 : size,
                    Modified = modified
                },
                IsExactRequestedSelf: isSelf,
                HasKnownResourceType: hasKnownType,
                HasKnownContentLength: hasKnownLen,
                ResponseStatusCode: 200));
        }

        return results;
    }

    internal static List<FtpListItem> ParsePropfindXml(
        string xml,
        string basePath,
        string requestedRemotePath,
        bool includeSelf)
        => ParsePropfindDetailedXml(xml, basePath, requestedRemotePath, includeSelf)
            .Where(x => x.ResponseStatusCode is >= 200 and < 300)
            .Select(x => x.ListItem)
            .ToList();

    /// <summary>
    /// P2-01 / P2-02 (v0.9.5): Depth:1 一覧の解析前に要求フォルダ自体のステータスを必ず検証し、
    /// 207 内の 403/423/404/属性不明・応答欠落を空フォルダとして誤認せず例外送出する。
    /// 子リソースについては「正常なファイル／フォルダ」と「属性取得失敗・種別不明(IsTypeUnknown=true)」を厳密分離する。
    /// </summary>
    internal static (List<FtpListItem> Items, List<UnsupportedRemoteEntry> UnsupportedEntries) ParsePropfindListingDetailedXml(
        string xml,
        string basePath,
        string requestedRemotePath)
    {
        string exactReq = FtpTransferEngine.ValidateExactRemotePath(requestedRemotePath);
        if (string.IsNullOrWhiteSpace(xml))
        {
            throw new RemotePathOperationIOException("WebDAV フォルダ一覧の応答本文が空のため取得成否を確定できませんでした", exactReq);
        }

        var detailed = ParsePropfindDetailedXml(xml, basePath, exactReq, includeSelf: true, includeFailedChildren: true);

        // P2-01 (v0.9.5): 対象フォルダ自身の応答を除外する前に必ず検証する
        var selfEntry = detailed.FirstOrDefault(x => x.IsExactRequestedSelf)
            ?? detailed.FirstOrDefault(x => string.Equals(x.ListItem.FullName, exactReq, StringComparison.OrdinalIgnoreCase));
        if (selfEntry == null)
        {
            throw new RemotePathOperationIOException("WebDAV フォルダ一覧の応答に対象フォルダ自身のステータスが含まれていないため、空フォルダとせずエラーとして処理しました", exactReq);
        }
        if (selfEntry.ResponseStatusCode == 401)
        {
            throw new RemoteAuthenticationException($"WebDAV フォルダ一覧の認証エラー (207内 401): {exactReq}");
        }
        if (selfEntry.IsResourceNotFound || selfEntry.ResponseStatusCode == 404)
        {
            throw new RemoteProtocolRejectionException("404", $"WebDAV 対象フォルダが見つかりません (207内 404): {exactReq}");
        }
        if (selfEntry.ResponseStatusCode is >= 400 and < 500)
        {
            throw new RemoteProtocolRejectionException(
                selfEntry.ResponseStatusCode.ToString(CultureInfo.InvariantCulture),
                $"WebDAV フォルダへのアクセスが拒否されました (207内 HTTP {selfEntry.ResponseStatusCode}): {exactReq}");
        }
        if (selfEntry.ResponseStatusCode is < 200 or >= 300)
        {
            throw new RemotePathOperationIOException($"WebDAV フォルダ一覧の取得状態を確認できませんでした (207内ステータス={selfEntry.ResponseStatusCode})", exactReq);
        }
        if (!selfEntry.HasKnownResourceType || selfEntry.ListItem.Type != FtpObjectType.Directory)
        {
            throw new RemotePathOperationIOException($"WebDAV 対象パスが正常なフォルダであることを確認できなかったため、空フォルダとせずエラーとして処理しました (type={selfEntry.ListItem.Type}, knownType={selfEntry.HasKnownResourceType})", exactReq);
        }

        var items = new List<FtpListItem>(detailed.Count);
        var unsupported = new List<UnsupportedRemoteEntry>();
        var seenUnsupported = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in detailed)
        {
            if (ReferenceEquals(entry, selfEntry) || entry.IsExactRequestedSelf) continue;
            if (exactReq == "/" && entry.ListItem.FullName == "/") continue;
            if (exactReq != "/" && !entry.ListItem.FullName.StartsWith(exactReq + "/", StringComparison.OrdinalIgnoreCase)) continue;
            if (entry.IsResourceNotFound) continue;

            if (entry.ResponseStatusCode is < 200 or >= 300)
            {
                string key = entry.ListItem.FullName;
                if (seenUnsupported.Add(key))
                {
                    bool isKnownDir = entry.ListItem.Type == FtpObjectType.Directory;
                    string statusLabel = entry.ResponseStatusCode > 0
                        ? $"HTTP {entry.ResponseStatusCode.ToString(CultureInfo.InvariantCulture)}"
                        : "ステータス不明";
                    unsupported.Add(new UnsupportedRemoteEntry(
                        RawKey: key,
                        IsDirectoryPrefix: isKnownDir,
                        Reason: $"WebDAV 子リソースの属性取得に失敗しました ({statusLabel})",
                        IsTypeUnknown: !isKnownDir));
                }
                continue;
            }

            if (!entry.HasKnownResourceType || entry.ListItem.Type is not (FtpObjectType.File or FtpObjectType.Directory))
            {
                string key = entry.ListItem.FullName;
                if (seenUnsupported.Add(key))
                {
                    unsupported.Add(new UnsupportedRemoteEntry(
                        RawKey: key,
                        IsDirectoryPrefix: false,
                        Reason: "WebDAV リソースの種別 (resourcetype) を判別できなかったため取得対象から除外しました",
                        IsTypeUnknown: true));
                }
                continue;
            }

            items.Add(entry.ListItem);
        }

        return (items, unsupported);
    }

    private HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
            PreAuthenticate = true,
            // P2-07 (v1.7.1): HttpClient 全体への自動展開は常に OFF とし、圧縮適性ファイルの GET のみ明示的にストリーミング展開する
            AutomaticDecompression = DecompressionMethods.None,
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                RemoteCertificateValidationCallback = _info.AllowInvalidCert
                    ? (_, _, _, _) => true
                    : null
            }
        };

        if (!string.IsNullOrEmpty(_info.User) || !string.IsNullOrEmpty(_info.Password))
        {
            handler.Credentials = new NetworkCredential(_info.User ?? "", _info.Password ?? "");
        }

        return new HttpClient(handler, disposeHandler: true)
        {
            // P2-01 (v0.9.8): 固定30分制限を撤廃し、すべてのタイムアウトを HttpStreamTransferHelper へ一元化
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private static async Task<HttpResponseMessage> SendRequestDisposingMessageAsync(HttpClient http, HttpRequestMessage req, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        finally
        {
            req.Content = null;
            req.Dispose();
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, Uri uri)
    {
        var req = new HttpRequestMessage(method, uri);
        req.Headers.UserAgent.ParseAdd("FTPDX/2.2.0");
        if (_sendPreemptiveBasicAuth && (!string.IsNullOrEmpty(_info.User) || !string.IsNullOrEmpty(_info.Password)))
        {
            string rawCreds = $"{_info.User ?? ""}:{_info.Password ?? ""}";
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(rawCreds)));
        }
        return req;
    }

    private static void ThrowIfAuthOrRejection(HttpResponseMessage resp, string context)
    {
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new RemoteAuthenticationException($"WebDAV 認証エラー (401 Unauthorized): {context}");
        }
        if (resp.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new RemoteProtocolRejectionException("403", $"WebDAV アクセス拒否 (403 Forbidden): {context}");
        }
        if (HttpRedirectSecurityHelper.IsRedirectStatusCode(resp.StatusCode))
        {
            string redirDetail = HttpRedirectSecurityHelper.FormatRedirectBlockDetail(resp, resp.RequestMessage?.RequestUri);
            throw new RemoteProtocolRejectionException(((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture),
                $"WebDAV リダイレクトをセキュリティ保護のため拒否しました ({redirDetail}): {context}");
        }
        if ((int)resp.StatusCode >= 400 && (int)resp.StatusCode < 500)
        {
            throw new RemoteProtocolRejectionException(((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture),
                $"WebDAV エラー ({(int)resp.StatusCode} {resp.ReasonPhrase}): {context}");
        }
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 207)
        {
            throw new RemotePathOperationIOException($"WebDAV サーバーエラー ({(int)resp.StatusCode} {resp.ReasonPhrase})", context);
        }
    }

    public async Task<FtpProfile?> ConnectAsync(
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        CancellationToken ct,
        FtpEncryptionMode? lockedEncryptionMode = null,
        Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null,
        Action<string>? log = null,
        Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? confirmPlaintextFallback = null)
    {
        _http?.Dispose();
        _connected = false;
        _sendPreemptiveBasicAuth = false;
        _http = CreateHttpClient();

        Uri rootUri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, "/", trailingSlash: true);
        using var req = CreateRequest(MethodPropfind, rootUri);
        req.Headers.Add("Depth", "0");
        req.Content = new StringContent(PropfindBody, Encoding.UTF8, "application/xml");

        using var resp = await HttpStreamTransferHelper.SendRequestWithTimeoutAsync(
            tok => _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, tok),
            rootUri.ToString(),
            "WebDAV",
            "接続確認",
            ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            var schemes = resp.Headers.WwwAuthenticate.Select(h => h.Scheme).ToArray();
            bool hasCreds = !string.IsNullOrEmpty(_info.User) || !string.IsNullOrEmpty(_info.Password);
            if (ShouldEnablePreemptiveBasicAuth(resp.StatusCode, schemes, hasCreds))
            {
                _sendPreemptiveBasicAuth = true;
                using var retryReq = CreateRequest(MethodPropfind, rootUri);
                retryReq.Headers.Add("Depth", "0");
                retryReq.Content = new StringContent(PropfindBody, Encoding.UTF8, "application/xml");
                using var retryResp = await HttpStreamTransferHelper.SendRequestWithTimeoutAsync(
                    tok => _http.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, tok),
                    rootUri.ToString(),
                    "WebDAV",
                    "認証接続確認",
                    ct);
                ThrowIfAuthOrRejection(retryResp, rootUri.ToString());
            }
            else
            {
                ThrowIfAuthOrRejection(resp, rootUri.ToString());
            }
        }
        else
        {
            ThrowIfAuthOrRejection(resp, rootUri.ToString());
        }

        _connected = true;
        return null;
    }

    private HttpClient RequireHttp()
        => _http != null && _connected ? _http : throw new IOException("WebDAV サーバーに接続されていません。");

    public async Task SendKeepAliveAsync(CancellationToken ct)
    {
        var http = RequireHttp();
        Uri rootUri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, "/", trailingSlash: true);
        using var req = CreateRequest(HttpMethod.Options, rootUri);
        using var resp = await HttpStreamTransferHelper.SendRequestWithTimeoutAsync(
            tok => http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, tok),
            rootUri.ToString(),
            "WebDAV",
            "Keep-Alive",
            ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new RemoteAuthenticationException("WebDAV 認証エラー (401)");
        }
        if (HttpRedirectSecurityHelper.IsRedirectStatusCode(resp.StatusCode))
        {
            string redirDetail = HttpRedirectSecurityHelper.FormatRedirectBlockDetail(resp, rootUri);
            throw new RemoteProtocolRejectionException(((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture),
                $"WebDAV Keep-Alive リダイレクト拒否 ({redirDetail})");
        }
        if ((int)resp.StatusCode >= 500)
        {
            throw new IOException($"WebDAV Keep-Alive 失敗 ({(int)resp.StatusCode})");
        }
    }

    private async Task<WebDavPropfindItem?> PropfindSingleDetailedAsync(string remotePath, CancellationToken ct)
    {
        var http = RequireHttp();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        Uri uri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exact, trailingSlash: exact == "/");

        using var req = CreateRequest(MethodPropfind, uri);
        req.Headers.Add("Depth", "0");
        req.Content = new StringContent(PropfindBody, Encoding.UTF8, "application/xml");

        HttpResponseMessage resp = await HttpStreamTransferHelper.SendRequestWithTimeoutAsync(
            tok => http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, tok),
            exact,
            "WebDAV",
            "存在確認 (PROPFIND)",
            ct);
        if (HttpRedirectSecurityHelper.IsRedirectStatusCode(resp.StatusCode))
        {
            // P2-01 (v1.1.10): 末尾スラッシュ補完の再要求を行う場合も、Location のスキーム・ホスト・ポート一致を厳格照合する
            Uri? loc = resp.Headers.Location;
            if (loc != null && !HttpRedirectSecurityHelper.TryResolveSameOriginRedirectUri(uri, loc, out Uri? sameOriginTarget, out string rejectReason))
            {
                int code = (int)resp.StatusCode;
                resp.Dispose();
                throw new RemoteProtocolRejectionException(code.ToString(CultureInfo.InvariantCulture),
                    $"WebDAV PROPFIND リダイレクト拒否 (HTTP {code}: {rejectReason}): {exact}");
            }

            Uri expectedDirUri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exact, trailingSlash: true);
            bool matchesTrailingSlashDir = !uri.AbsolutePath.EndsWith('/') &&
                (loc == null ||
                 (HttpRedirectSecurityHelper.TryResolveSameOriginRedirectUri(uri, loc, out Uri? resolvedDir, out _) &&
                  resolvedDir != null &&
                  string.Equals(resolvedDir.AbsolutePath, expectedDirUri.AbsolutePath, StringComparison.Ordinal)));

            if (!matchesTrailingSlashDir)
            {
                string redirDetail = HttpRedirectSecurityHelper.FormatRedirectBlockDetail(resp, uri);
                int code = (int)resp.StatusCode;
                resp.Dispose();
                throw new RemoteProtocolRejectionException(code.ToString(CultureInfo.InvariantCulture),
                    $"WebDAV PROPFIND 予期しないリダイレクトを拒否しました ({redirDetail}): {exact}");
            }

            resp.Dispose();
            using var dirReq = CreateRequest(MethodPropfind, expectedDirUri);
            dirReq.Headers.Add("Depth", "0");
            dirReq.Content = new StringContent(PropfindBody, Encoding.UTF8, "application/xml");
            resp = await HttpStreamTransferHelper.SendRequestWithTimeoutAsync(
                tok => http.SendAsync(dirReq, HttpCompletionOption.ResponseHeadersRead, tok),
                exact,
                "WebDAV",
                "存在確認 (PROPFIND末尾スラッシュ再要求)",
                ct);
        }
        using var finalResp = resp;
        if (finalResp.StatusCode == HttpStatusCode.NotFound) return null;
        if (finalResp.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new RemoteAuthenticationException($"WebDAV 認証エラー (401): {exact}");
        }
        if ((int)finalResp.StatusCode != 207 && !finalResp.IsSuccessStatusCode)
        {
            int sc = (int)finalResp.StatusCode;
            if (sc >= 400 && sc < 500)
            {
                throw new RemoteProtocolRejectionException(sc.ToString(CultureInfo.InvariantCulture), $"WebDAV PROPFIND 失敗 ({sc}): {exact}");
            }
            throw new RemotePathOperationIOException($"WebDAV PROPFIND 失敗 ({sc})", exact);
        }

        string xml = await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(finalResp, exact, "WebDAV", ct);
        var items = ParsePropfindDetailedXml(xml, _basePath, exact, includeSelf: true);
        var matched = items.FirstOrDefault(x => x.IsExactRequestedSelf)
            ?? items.FirstOrDefault(x => string.Equals(x.ListItem.FullName, exact, StringComparison.OrdinalIgnoreCase));
        if (matched == null)
        {
            throw new RemotePathOperationIOException("WebDAV PROPFIND 応答に対象パスの一致エントリが含まれていません", exact);
        }
        if (matched.IsResourceNotFound) return null;
        if (matched.ResponseStatusCode is < 200 or >= 300)
        {
            if (matched.ResponseStatusCode is >= 400 and < 500)
            {
                throw new RemoteProtocolRejectionException(matched.ResponseStatusCode.ToString(CultureInfo.InvariantCulture), $"WebDAV PROPFIND 応答内ステータス異常 ({matched.ResponseStatusCode}): {exact}");
            }
            throw new RemotePathOperationIOException($"WebDAV PROPFIND 応答内ステータス異常 ({matched.ResponseStatusCode})", exact);
        }
        return matched;
    }

    public async Task<FtpListItem[]> GetListingAsync(string remotePath, FtpListOption options, CancellationToken ct)
    {
        _lastListingUnsupportedEntries = Array.Empty<UnsupportedRemoteEntry>();
        var http = RequireHttp();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        Uri uri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exact, trailingSlash: true);

        using var req = CreateRequest(MethodPropfind, uri);
        req.Headers.Add("Depth", "1");
        req.Content = new StringContent(PropfindBody, Encoding.UTF8, "application/xml");

        using var resp = await HttpStreamTransferHelper.SendRequestWithTimeoutAsync(
            tok => http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, tok),
            exact,
            "WebDAV",
            "一覧取得 (PROPFIND)",
            ct);
        ThrowIfAuthOrRejection(resp, exact);
        string xml = await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, exact, "WebDAV", ct);
        var (items, unsupported) = ParsePropfindListingDetailedXml(xml, _basePath, exact);
        _lastListingUnsupportedEntries = unsupported;
        return items.ToArray();
    }

    public async Task<bool> DirectoryExistsAsync(string remotePath, CancellationToken ct)
        => await CheckDirectoryExistsStrictlyAsync(remotePath, ct) == RemoteDirectoryExistence.DirectoryExists;

    public async Task<bool> FileExistsAsync(string remotePath, CancellationToken ct)
        => await CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile: false, ct) == RemoteFileExistence.Exists;

    public async Task<long> GetFileSizeAsync(string remotePath, CancellationToken ct)
    {
        var item = await PropfindSingleDetailedAsync(remotePath, ct);
        return item is { HasKnownResourceType: true, HasKnownContentLength: true, ListItem.Type: FtpObjectType.File }
            ? item.ListItem.Size
            : -1;
    }

    public async Task<DateTime> GetModifiedTimeUtcAsync(string remotePath, CancellationToken ct)
    {
        var item = await PropfindSingleDetailedAsync(remotePath, ct);
        return item != null ? item.ListItem.Modified : DateTime.MinValue;
    }

    public async Task<bool> CreateDirectoryAsync(string remotePath, bool force, CancellationToken ct)
    {
        var http = RequireHttp();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        if (exact == "/") return false;

        async Task<bool> MkcolSingleAsync(string dirPath)
        {
            var curState = await CheckDirectoryExistsStrictlyAsync(dirPath, ct);
            if (curState == RemoteDirectoryExistence.DirectoryExists) return false;
            if (curState == RemoteDirectoryExistence.FileConflict)
            {
                throw new RemoteProtocolRejectionException("405", $"同名のファイルが存在するためフォルダを作成できません: {dirPath}");
            }

            Uri uri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, dirPath, trailingSlash: true);
            using var req = CreateRequest(MethodMkcol, uri);
            using var resp = await HttpStreamTransferHelper.SendRequestWithTimeoutAsync(
                tok => http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, tok),
                dirPath,
                "WebDAV",
                "フォルダ作成 (MKCOL)",
                ct);
            if (resp.StatusCode == HttpStatusCode.Created || resp.IsSuccessStatusCode)
            {
                return true;
            }
            if (resp.StatusCode == HttpStatusCode.MethodNotAllowed)
            {
                var recheck = await CheckDirectoryExistsStrictlyAsync(dirPath, ct);
                if (recheck == RemoteDirectoryExistence.DirectoryExists) return false;
            }
            ThrowIfAuthOrRejection(resp, dirPath);
            return false;
        }

        if (!force)
        {
            return await MkcolSingleAsync(exact);
        }

        string[] segs = exact.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string cur = "";
        bool createdAny = false;
        foreach (string seg in segs)
        {
            cur += "/" + seg;
            if (await MkcolSingleAsync(cur)) createdAny = true;
        }
        return createdAny;
    }

    public async Task DeleteFileAsync(string remotePath, CancellationToken ct)
    {
        var http = RequireHttp();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        Uri uri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exact, trailingSlash: false);
        using var req = CreateRequest(HttpMethod.Delete, uri);
        using var resp = await HttpStreamTransferHelper.SendRequestWithTimeoutAsync(
            tok => http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, tok),
            exact,
            "WebDAV",
            "ファイル削除 (DELETE)",
            ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return;
        if ((int)resp.StatusCode == 207)
        {
            ValidateMultiStatusMutationResponse(await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, exact, "WebDAV", ct), $"DELETE {exact}");
            return;
        }
        ThrowIfAuthOrRejection(resp, exact);
    }

    public async Task DeleteDirectoryAsync(string remotePath, CancellationToken ct)
    {
        var http = RequireHttp();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        if (exact == "/") throw new RemoteProtocolRejectionException("403", "ルートディレクトリ (/) は削除できません。");
        Uri uri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exact, trailingSlash: true);
        using var req = CreateRequest(HttpMethod.Delete, uri);
        using var resp = await HttpStreamTransferHelper.SendRequestWithTimeoutAsync(
            tok => http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, tok),
            exact,
            "WebDAV",
            "フォルダ削除 (DELETE)",
            ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return;
        if ((int)resp.StatusCode == 207)
        {
            ValidateMultiStatusMutationResponse(await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, exact, "WebDAV", ct), $"DELETE {exact}");
            return;
        }
        ThrowIfAuthOrRejection(resp, exact);
    }

    public async Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct, bool? isDirectory = null)
    {
        var http = RequireHttp();
        string exactOld = FtpTransferEngine.ValidateExactRemotePath(oldRemotePath);
        string exactNew = FtpTransferEngine.ValidateExactRemotePath(newRemotePath);
        bool isDir;
        if (isDirectory.HasValue)
        {
            isDir = isDirectory.Value;
        }
        else
        {
            var dirSt = await CheckDirectoryExistsStrictlyAsync(exactOld, ct);
            if (dirSt == RemoteDirectoryExistence.Unknown)
            {
                throw new RemotePathOperationIOException("WebDAV 移動元の種類を確定できないため改名を安全中止しました", exactOld);
            }
            isDir = dirSt == RemoteDirectoryExistence.DirectoryExists;
        }

        Uri srcUri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exactOld, trailingSlash: isDir);
        Uri dstUri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exactNew, trailingSlash: isDir);

        using var req = CreateRequest(MethodMove, srcUri);
        req.Headers.Add("Destination", dstUri.AbsoluteUri);
        req.Headers.Add("Overwrite", "F");
        if (isDir)
        {
            req.Headers.Add("Depth", "infinity");
        }
        using var resp = await HttpStreamTransferHelper.SendRequestWithTimeoutAsync(
            tok => http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, tok),
            $"{exactOld} -> {exactNew}",
            "WebDAV",
            "移動・改名 (MOVE)",
            ct);
        if (resp.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new RemotePathOperationIOException("WebDAV MOVE 拒否 (412: 移動先に同名ファイルが存在します)", exactNew);
        }
        if ((int)resp.StatusCode == 207)
        {
            ValidateMultiStatusMutationResponse(await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, $"{exactOld} -> {exactNew}", "WebDAV", ct), $"MOVE {exactOld} -> {exactNew}");
            return;
        }
        ThrowIfAuthOrRejection(resp, $"{exactOld} -> {exactNew}");
    }

    public async Task<FtpStatus> UploadFileAsync(
        string localPath,
        string remotePath,
        bool createRemoteDir,
        IProgress<FtpProgress>? progress,
        CancellationToken ct)
    {
        var http = RequireHttp();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        if (createRemoteDir)
        {
            int slash = exact.LastIndexOf('/');
            string parentDir = slash > 0 ? exact[..slash] : "/";
            if (parentDir != "/")
            {
                await CreateDirectoryAsync(parentDir, force: true, ct);
            }
        }

        ClearLastUploadedStreamSha256();
        Uri uri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exact, trailingSlash: false);
        long totalLen = new FileInfo(localPath).Length;
        using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        using var hashing = new HashingReadStream(fs);
        try
        {
            using var resp = await HttpStreamTransferHelper.SendUploadWithIdleTimeoutAsync(
                hashing,
                totalLen,
                progress,
                (content, tok) =>
                {
                    var req = CreateRequest(HttpMethod.Put, uri);
                    req.Content = content;
                    return SendRequestDisposingMessageAsync(http, req, tok);
                },
                exact,
                "WebDAV",
                ct);
            ThrowIfAuthOrRejection(resp, exact);
            SetLastUploadedStreamSha256(hashing.TryFinalizeSha256Hex(), localPath, exact);
            return FtpStatus.Success;
        }
        finally
        {
            if (_lastUploadedStreamSha256 == null)
            {
                if (hashing.IsLinearUnbroken &&
                    hashing.HashedBytes == totalLen &&
                    fs.Position == totalLen)
                {
                    SetLastUploadedStreamSha256(hashing.TryFinalizeSha256Hex(), localPath, exact, hashing.HashedBytes, totalLen, hashing.BytesRead);
                }
                else if (hashing.BytesRead > 0 || hashing.HashedBytes > 0)
                {
                    SetLastUploadedStreamPartialUnproven(localPath, exact, hashing.HashedBytes, totalLen, hashing.BytesRead);
                }
            }
        }
    }

    public Task<FtpStatus> DownloadFileAsync(
        string localPath,
        string remotePath,
        IProgress<FtpProgress>? progress,
        CancellationToken ct)
        => DownloadFileCoreAsync(localPath, remotePath, expectedPlaintextSize: -1, progress, ct);

    /// <summary>
    /// P2-06 (v1.7.3): 既知の元ファイルサイズ（および未知かつ圧縮有効時の PROPFIND getcontentlength）を用いて、
    /// HTTP 圧縮展開後の保存バイト列の完全性を厳密検証する WebDAV ダウンロード。
    /// </summary>
    public async Task<FtpStatus> DownloadFileCoreAsync(
        string localPath,
        string remotePath,
        long expectedPlaintextSize,
        IProgress<FtpProgress>? progress,
        CancellationToken ct)
    {
        var http = RequireHttp();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        Uri uri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exact, trailingSlash: false);

        bool compressionAllowedNow = IsDownloadCompressionCurrentlyAllowed();
        if (!compressionAllowedNow && _preferDownloadCompression && !_localCompressionFallbackTriggered &&
            Interlocked.Exchange(ref _appliedStandardSwitchNotified, 1) == 0)
        {
            _onAppliedStandardSwitch?.Invoke();
        }

        bool requestFileCompression = compressionAllowedNow && TransferCompressionPolicy.IsLikelyCompressiblePath(exact);
        long resolvedExpectedSize = expectedPlaintextSize;
        if (resolvedExpectedSize < 0 && requestFileCompression)
        {
            try
            {
                long probed = await VerifyFileKindAndSizeAsync("/", exact, isManagedInternalTempFile: false, ct);
                if (probed >= 0) resolvedExpectedSize = probed;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        // P2-06 (v1.7.4): 展開後の元ファイルサイズを事前確認できない場合は安全側へ倒し、
        // 透過 HTTP 圧縮を要求せず通常の非圧縮 GET でダウンロードして完全性を保証する
        if (requestFileCompression && resolvedExpectedSize < 0)
        {
            requestFileCompression = false;
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool useCompThisPass = requestFileCompression && attempt == 0;
            bool acquiredCompRequest = false;
            if (useCompThisPass && _tryBeginCompressedRequest != null)
            {
                if (_tryBeginCompressedRequest())
                {
                    acquiredCompRequest = true;
                }
                else
                {
                    useCompThisPass = false;
                    if (_preferDownloadCompression && !_localCompressionFallbackTriggered &&
                        Interlocked.Exchange(ref _appliedStandardSwitchNotified, 1) == 0)
                    {
                        _onAppliedStandardSwitch?.Invoke();
                    }
                }
            }

            InvalidDataException? fallbackCompEx = null;
            try
            {
                using var req = CreateRequest(HttpMethod.Get, uri);
                if (useCompThisPass)
                {
                    req.Headers.AcceptEncoding.ParseAdd("gzip");
                    req.Headers.AcceptEncoding.ParseAdd("deflate");
                }
                using var resp = await HttpStreamTransferHelper.SendHeadersWithIdleTimeoutAsync(
                    tok => http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, tok),
                    exact,
                    "WebDAV",
                    ct);
                ThrowIfAuthOrRejection(resp, exact);

                await HttpStreamTransferHelper.CopyResponseBodyWithIdleReadTimeoutAsync(
                    resp,
                    localPath,
                    exact,
                    progress,
                    "WebDAV",
                    ct,
                    allowTransparentDecompression: useCompThisPass,
                    onCompressionStatsObserved: (enc, wireBytes, plainBytes) =>
                    {
                        Interlocked.Exchange(ref _lastDownloadWireBytes, wireBytes);
                        Interlocked.Exchange(ref _lastDownloadPlaintextBytes, plainBytes);
                        if (useCompThisPass && !string.Equals(enc, "none", StringComparison.OrdinalIgnoreCase))
                        {
                            _observedDownloadEncoding = enc;
                        }
                        if (useCompThisPass)
                        {
                            _onDownloadCompressionObserved?.Invoke(enc, wireBytes, plainBytes);
                        }
                        _onDownloadCompressionObservedDetailed?.Invoke(enc, wireBytes, plainBytes, useCompThisPass);
                    },
                    expectedPlaintextSize: resolvedExpectedSize);
                return FtpStatus.Success;
            }
            catch (InvalidDataException compEx) when (useCompThisPass && attempt == 0)
            {
                try { if (File.Exists(localPath)) File.Delete(localPath); } catch { }
                fallbackCompEx = compEx;
            }
            finally
            {
                // P2-04 (v1.7.5): 正常終了・キャンセル・失敗・フォールバックのいずれでも確実に実行中圧縮リクエスト数を解放する
                if (acquiredCompRequest)
                {
                    _onEndCompressedRequest?.Invoke();
                }
            }

            if (fallbackCompEx != null)
            {
                _localCompressionFallbackTriggered = true;
                _onCompressionFallback?.Invoke($"WebDAV 圧縮レスポンス展開失敗のため通常転送へ安全フォールバック ({fallbackCompEx.Message})");
                continue;
            }
        }
        return FtpStatus.Success;
    }

    private Action<string, int, TimeSpan>? _onDavWireCommandDetail;
    private Action<WireCommandObservation>? _onDavWireCommandObservation;
    public void AttachWireCommandDetailObserver(Action<string, int, TimeSpan>? onWireCommandDetail)
        => _onDavWireCommandDetail = onWireCommandDetail;
    public void AttachWireCommandObservationObserver(Action<WireCommandObservation>? onWireCommandObservation)
        => _onDavWireCommandObservation = onWireCommandObservation;
    private void EmitNonFtpProbeObservation(string verb, int code, TimeSpan dur, bool isSyntheticCode = false)
    {
        _onDavWireCommandDetail?.Invoke(verb, code, dur);
        if (_onDavWireCommandObservation != null)
        {
            _onDavWireCommandObservation(new WireCommandObservation(verb, IsCommandSent: true, 0, false, TimeSpan.Zero, TimeSpan.Zero, IsSyntheticStatusCode: isSyntheticCode));
            _onDavWireCommandObservation(new WireCommandObservation(verb, IsCommandSent: false, code, IsFinalReply: true, dur, dur, IsSyntheticStatusCode: isSyntheticCode));
        }
    }

    /// <summary>v2.7.16 (F5): 5引数版オーバーロードを各プロトコル固有の単一往復プローブへ直接委譲する。</summary>
    public Task<RemoteFileMetadataProbe> ProbeRemoteFileMetadataAtomicAsync(
        string remotePath,
        bool isManagedInternalTempFile,
        bool parentDirGuaranteedAccessible,
        bool allowSharedParentListing,
        CancellationToken ct)
        => ProbeRemoteFileMetadataAtomicAsync(remotePath, isManagedInternalTempFile, parentDirGuaranteedAccessible, ct);

    public async Task<RemoteFileMetadataProbe> ProbeRemoteFileMetadataAtomicAsync(
        string remotePath,
        bool isManagedInternalTempFile,
        bool parentDirGuaranteedAccessible,
        CancellationToken ct)
    {
        var sw = (_onDavWireCommandDetail != null || _onDavWireCommandObservation != null) ? Stopwatch.StartNew() : null;
        try
        {
            var item = await PropfindSingleDetailedAsync(remotePath, ct).ConfigureAwait(false);
            if (sw != null) { sw.Stop(); EmitNonFtpProbeObservation("PROPFIND", item?.ResponseStatusCode ?? 404, sw.Elapsed); }
            var ex = ClassifySinglePropfindFileExistence(item);
            if (ex != RemoteFileExistence.Exists || item == null)
            {
                return new RemoteFileMetadataProbe(ex, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: true);
            }
            bool hasSz = item.HasKnownContentLength && item.ListItem.Size >= 0;
            DateTime modUtc = item.ListItem.Modified > DateTime.MinValue
                ? (item.ListItem.Modified.Kind == DateTimeKind.Utc ? item.ListItem.Modified : item.ListItem.Modified.ToUniversalTime())
                : DateTime.MinValue;
            return new RemoteFileMetadataProbe(
                RemoteFileExistence.Exists,
                hasSz ? item.ListItem.Size : -1L,
                hasSz ? RemoteMetadataProbeStatus.Succeeded : RemoteMetadataProbeStatus.Unknown,
                modUtc,
                modUtc > DateTime.MinValue ? RemoteMetadataProbeStatus.Succeeded : RemoteMetadataProbeStatus.Unknown,
                FromSingleAtomicCommand: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex)) { throw; }
        catch
        {
            if (sw != null) { sw.Stop(); EmitNonFtpProbeObservation("PROPFIND", 500, sw.Elapsed, isSyntheticCode: true); }
            return new RemoteFileMetadataProbe(RemoteFileExistence.Unknown, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: false);
        }
    }

    public async Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
    {
        try
        {
            var item = await PropfindSingleDetailedAsync(remotePath, ct);
            return ClassifySinglePropfindFileExistence(item);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex)) { throw; }
        catch { return RemoteFileExistence.Unknown; }
    }

    public async Task<RemoteDirectoryExistence> CheckDirectoryExistsStrictlyAsync(string remotePath, CancellationToken ct)
    {
        try
        {
            string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
            if (exact == "/") return RemoteDirectoryExistence.DirectoryExists;
            var item = await PropfindSingleDetailedAsync(exact, ct);
            return ClassifySinglePropfindDirectoryExistence(item);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex)) { throw; }
        catch { return RemoteDirectoryExistence.Unknown; }
    }

    public async Task<RemoteFileExistence> CheckItemExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
    {
        var st = await CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile, ct);
        return st == RemoteFileExistence.DirectoryConflict ? RemoteFileExistence.Exists : st;
    }

    public async Task<long> VerifyFileKindAndSizeAsync(string remoteDir, string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
    {
        var item = await PropfindSingleDetailedAsync(remotePath, ct);
        if (item == null || !item.HasKnownResourceType || item.ListItem.Type != FtpObjectType.File) return -2;
        return item.HasKnownContentLength ? item.ListItem.Size : -1;
    }

    public ValueTask DisposeAsync()
    {
        _connected = false;
        _http?.Dispose();
        _http = null;
        return ValueTask.CompletedTask;
    }
}

internal static class S3SigV4Signer
{
    public const string EmptyPayloadSha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    public static string AwsUrlEncode(string value, bool encodeSlash = true)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(value.Length * 2);
        foreach (byte b in Encoding.UTF8.GetBytes(value))
        {
            bool isUnreserved =
                (b >= 'A' && b <= 'Z') ||
                (b >= 'a' && b <= 'z') ||
                (b >= '0' && b <= '9') ||
                b == '-' || b == '_' || b == '.' || b == '~';
            if (isUnreserved || (!encodeSlash && b == '/'))
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('%');
                sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }
        return sb.ToString();
    }

    public static string BuildCanonicalQueryString(IEnumerable<KeyValuePair<string, string>>? queryParams)
    {
        if (queryParams == null) return "";
        var encoded = queryParams
            .Select(kv => new KeyValuePair<string, string>(AwsUrlEncode(kv.Key, true), AwsUrlEncode(kv.Value ?? "", true)))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ThenBy(kv => kv.Value, StringComparer.Ordinal);
        return string.Join("&", encoded.Select(kv => $"{kv.Key}={kv.Value}"));
    }

    private static byte[] HmacSha256(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }

    public static byte[] DeriveSigningKey(string secretKey, string dateStamp, string region, string service = "s3")
    {
        byte[] kDate = HmacSha256(Encoding.UTF8.GetBytes("AWS4" + secretKey), dateStamp);
        byte[] kRegion = HmacSha256(kDate, region);
        byte[] kService = HmacSha256(kRegion, service);
        return HmacSha256(kService, "aws4_request");
    }

    public static string SignRequest(
        HttpRequestMessage request,
        Uri requestUri,
        string accessKey,
        string secretKey,
        string region,
        string payloadSha256Hex,
        DateTime utcNow,
        string? sessionToken = null,
        IEnumerable<KeyValuePair<string, string>>? queryParams = null,
        IDictionary<string, string>? extraSignedHeaders = null,
        string? canonicalUriOverride = null)
    {
        string amzDate = utcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        string dateStamp = utcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string hostHeader = requestUri.IsDefaultPort ? requestUri.Host : $"{requestUri.Host}:{requestUri.Port}";

        var headersToSign = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = hostHeader,
            ["x-amz-content-sha256"] = payloadSha256Hex,
            ["x-amz-date"] = amzDate
        };
        if (!string.IsNullOrWhiteSpace(sessionToken))
        {
            headersToSign["x-amz-security-token"] = sessionToken.Trim();
        }
        if (extraSignedHeaders != null)
        {
            foreach (var kv in extraSignedHeaders)
            {
                headersToSign[kv.Key.Trim().ToLowerInvariant()] = kv.Value.Trim();
            }
        }

        string canonicalUri = !string.IsNullOrEmpty(canonicalUriOverride)
            ? canonicalUriOverride
            : (string.IsNullOrEmpty(requestUri.AbsolutePath) ? "/" : requestUri.AbsolutePath);
        string canonicalQuery = BuildCanonicalQueryString(queryParams);
        string canonicalHeaders = string.Concat(headersToSign.Select(kv => $"{kv.Key}:{kv.Value}\n"));
        string signedHeaders = string.Join(";", headersToSign.Keys);

        string canonicalRequest =
            $"{request.Method.Method}\n" +
            $"{canonicalUri}\n" +
            $"{canonicalQuery}\n" +
            $"{canonicalHeaders}\n" +
            $"{signedHeaders}\n" +
            $"{payloadSha256Hex}";

        string canonicalReqHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest))).ToLowerInvariant();
        string credentialScope = $"{dateStamp}/{region}/s3/aws4_request";
        string stringToSign =
            "AWS4-HMAC-SHA256\n" +
            $"{amzDate}\n" +
            $"{credentialScope}\n" +
            $"{canonicalReqHash}";

        byte[] signingKey = DeriveSigningKey(secretKey, dateStamp, region, "s3");
        string signature = Convert.ToHexString(HmacSha256(signingKey, stringToSign)).ToLowerInvariant();
        string authorization = $"AWS4-HMAC-SHA256 Credential={accessKey}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}";

        request.Headers.Host = hostHeader;
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadSha256Hex);
        if (!string.IsNullOrWhiteSpace(sessionToken))
        {
            request.Headers.TryAddWithoutValidation("x-amz-security-token", sessionToken.Trim());
        }
        if (extraSignedHeaders != null)
        {
            foreach (var kv in extraSignedHeaders)
            {
                request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        return authorization;
    }
}

internal sealed class S3RemoteStorageClient : IRemoteStorageClient
{
    private string? _lastUploadedStreamSha256;
    private UploadedStreamSha256Record? _lastUploadedStreamSha256Record;
    private long _uploadStreamHashSeq;
    public string? LastUploadedStreamSha256 => _lastUploadedStreamSha256;
    public UploadedStreamSha256Record? LastUploadedStreamSha256Record => _lastUploadedStreamSha256Record;
    public void ClearLastUploadedStreamSha256()
    {
        _lastUploadedStreamSha256 = null;
        _lastUploadedStreamSha256Record = null;
    }
    private void SetLastUploadedStreamSha256(string? sha, string localPath, string remotePath, long hashedBytes = -1L, long expectedLength = -1L, long bytesRead = -1L)
    {
        _lastUploadedStreamSha256 = sha;
        long effectiveBytesRead = bytesRead >= 0 ? bytesRead : hashedBytes;
        _lastUploadedStreamSha256Record = !string.IsNullOrWhiteSpace(sha)
            ? new UploadedStreamSha256Record(sha, localPath, remotePath, Interlocked.Increment(ref _uploadStreamHashSeq), IsComplete: true, HashedBytes: hashedBytes, ExpectedLength: expectedLength, BytesRead: effectiveBytesRead)
            : null;
    }
    private void SetLastUploadedStreamPartialUnproven(string localPath, string remotePath, long hashedBytes, long expectedLength, long bytesRead = -1L)
    {
        _lastUploadedStreamSha256 = null;
        long effectiveBytesRead = bytesRead >= 0 ? bytesRead : hashedBytes;
        _lastUploadedStreamSha256Record = new UploadedStreamSha256Record(
            "", localPath, remotePath, Interlocked.Increment(ref _uploadStreamHashSeq),
            IsComplete: false, HashedBytes: hashedBytes, ExpectedLength: expectedLength, BytesRead: effectiveBytesRead);
    }
    private readonly FtpConnectionInfo _info;
    private readonly string _endpointHost;
    private readonly string _region;
    private readonly string _configuredBucket;
    private readonly bool _useHttps;
    private HttpClient? _http;
    private bool _connected;
    private IReadOnlyList<UnsupportedRemoteEntry> _lastListingUnsupportedEntries = Array.Empty<UnsupportedRemoteEntry>();

    public IReadOnlyList<UnsupportedRemoteEntry> LastListingUnsupportedEntries => _lastListingUnsupportedEntries;

    public S3RemoteStorageClient(FtpConnectionInfo info)
    {
        _info = info;
        _useHttps = !info.S3UseHttp;
        _endpointHost = NormalizeEndpointHost(info.Host);
        _region = string.IsNullOrWhiteSpace(info.S3Region) ? "ap-northeast-1" : info.S3Region.Trim();
        _configuredBucket = (info.S3Bucket ?? "").Trim().Trim('/');
    }

    public bool IsConnected => _connected && _http != null;
    public bool SupportsChmod => false;
    public Task SetPermissionsAsync(string remotePath, int decimalOctalMode, bool applySpecialBits, CancellationToken ct, int? knownExistingSpecialBits = null, bool? targetIsDirectory = null)
        => throw new NotSupportedException("Amazon S3 プロトコルは UNIX パーミッション変更 (CHMOD) に対応していません。");
    public string EstablishedProtocolSummary => string.IsNullOrEmpty(_configuredBucket)
        ? $"Amazon S3 ({_region})"
        : $"Amazon S3 ({_region} / {_configuredBucket})";
    public FtpEncryptionMode? EstablishedFtpEncryptionMode => null;

    internal static string NormalizeEndpointHost(string rawHost)
        => WebDavRemoteStorageClient.NormalizeHostOnly(rawHost);

    internal static bool IsSupportedS3KeySegmentSequence(string key, out string reason)
    {
        reason = "";
        if (string.IsNullOrEmpty(key)) return true;
        if (key.Contains("//", StringComparison.Ordinal))
        {
            reason = "連続スラッシュ (//) を含む S3 オブジェクトキーはパス表現の衝突を防ぐため直接操作できません";
            return false;
        }
        string[] segs = key.Split('/');
        foreach (string seg in segs)
        {
            if (seg.Length == 0)
            {
                reason = "先頭・末尾スラッシュや空セグメントを含む S3 オブジェクトキーはパス表現の衝突を防ぐため直接操作できません";
                return false;
            }
            if (seg is "." or "..")
            {
                reason = "'.' または '..' セグメントを含む S3 オブジェクトキーは安全のため直接操作できません";
                return false;
            }
        }
        return true;
    }

    internal static void ValidateS3ObjectKeySupported(string key, string displayPath)
    {
        if (!IsSupportedS3KeySegmentSequence(key, out string reason))
        {
            throw new RemoteProtocolRejectionException("400", $"{reason}: {displayPath}");
        }
    }

    internal static (string Bucket, string Key) SplitVirtualPath(string remotePath, string configuredBucket)
    {
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        string trimmed = exact.StartsWith('/') ? exact[1..] : exact;
        if (!string.IsNullOrWhiteSpace(configuredBucket))
        {
            string b = configuredBucket.Trim().Trim('/');
            ValidateS3ObjectKeySupported(trimmed, exact);
            return (b, trimmed);
        }

        if (string.IsNullOrEmpty(trimmed))
        {
            return ("", "");
        }

        int slash = trimmed.IndexOf('/');
        if (slash < 0)
        {
            return (trimmed, "");
        }
        string parsedBucket = trimmed[..slash];
        string parsedKey = trimmed[(slash + 1)..];
        ValidateS3ObjectKeySupported(parsedKey, exact);
        return (parsedBucket, parsedKey);
    }

    internal static bool ShouldUsePathStyle(string endpointHost, int port, bool useHttps, string bucket, bool forcePathStyle)
    {
        if (forcePathStyle || string.IsNullOrEmpty(bucket)) return true;
        if (bucket.Contains('.')) return true;
        bool isDefaultPort = (useHttps && port == 443) || (!useHttps && port == 80);
        if (!isDefaultPort) return true;
        if (IPAddress.TryParse(endpointHost, out _) || endpointHost.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return !endpointHost.EndsWith(".amazonaws.com", StringComparison.OrdinalIgnoreCase) &&
               !endpointHost.Equals("s3.amazonaws.com", StringComparison.OrdinalIgnoreCase);
    }

    internal static (Uri Uri, string CanonicalPath) BuildS3RequestTarget(
        string endpointHost,
        int port,
        bool useHttps,
        string bucket,
        string key,
        bool forcePathStyle,
        IEnumerable<KeyValuePair<string, string>>? queryParams = null)
    {
        string scheme = useHttps ? "https" : "http";
        string cleanHost = NormalizeEndpointHost(endpointHost);
        bool pathStyle = ShouldUsePathStyle(cleanHost, port, useHttps, bucket, forcePathStyle);
        bool isDefaultPort = (useHttps && port == 443) || (!useHttps && port == 80);

        string authorityHost = pathStyle || string.IsNullOrEmpty(bucket)
            ? cleanHost
            : $"{bucket}.{cleanHost}";
        string authority = isDefaultPort ? authorityHost : $"{authorityHost}:{port}";

        string encodedKey = string.IsNullOrEmpty(key) ? "" : S3SigV4Signer.AwsUrlEncode(key, encodeSlash: false);
        string path;
        if (string.IsNullOrEmpty(bucket))
        {
            path = "/";
        }
        else if (pathStyle)
        {
            string encBucket = S3SigV4Signer.AwsUrlEncode(bucket, encodeSlash: true);
            path = string.IsNullOrEmpty(encodedKey) ? $"/{encBucket}" : $"/{encBucket}/{encodedKey}";
        }
        else
        {
            path = string.IsNullOrEmpty(encodedKey) ? "/" : $"/{encodedKey}";
        }

        string qs = S3SigV4Signer.BuildCanonicalQueryString(queryParams);
        string fullUrl = string.IsNullOrEmpty(qs)
            ? $"{scheme}://{authority}{path}"
            : $"{scheme}://{authority}{path}?{qs}";
        return (new Uri(fullUrl), path);
    }

    internal static Uri BuildS3RequestUri(
        string endpointHost,
        int port,
        bool useHttps,
        string bucket,
        string key,
        bool forcePathStyle,
        IEnumerable<KeyValuePair<string, string>>? queryParams = null)
        => BuildS3RequestTarget(endpointHost, port, useHttps, bucket, key, forcePathStyle, queryParams).Uri;

    internal static List<FtpListItem> ParseListBucketsXml(string xml)
    {
        var items = new List<FtpListItem>();
        if (string.IsNullOrWhiteSpace(xml)) return items;
        var doc = XDocument.Parse(xml);
        foreach (var b in doc.Descendants().Where(e => e.Name.LocalName == "Bucket"))
        {
            string? name = b.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(name)) continue;
            DateTime created = DateTime.MinValue;
            string? dt = b.Elements().FirstOrDefault(e => e.Name.LocalName == "CreationDate")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(dt) && DateTimeOffset.TryParse(dt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            {
                created = dto.UtcDateTime;
            }
            items.Add(new FtpListItem
            {
                Name = name,
                FullName = "/" + name,
                Type = FtpObjectType.Directory,
                Size = 0,
                Modified = created
            });
        }
        return items;
    }

    internal static (List<FtpListItem> Items, bool IsTruncated, string? NextToken) ParseListObjectsV2Xml(
        string xml,
        string bucket,
        string currentPrefix,
        bool includeBucketInFullName)
    {
        var (items, _, isTrunc, nextTok) = ParseListObjectsV2XmlDetailed(xml, bucket, currentPrefix, includeBucketInFullName);
        return (items, isTrunc, nextTok);
    }

    /// <summary>
    /// P2-03 (v0.9.3): 連続スラッシュ(//)や ./.. を含む未対応キーを無言で除外せず UnsupportedEntries として明示返却する。
    /// </summary>
    internal static (List<FtpListItem> Items, List<UnsupportedRemoteEntry> UnsupportedEntries, bool IsTruncated, string? NextToken) ParseListObjectsV2XmlDetailed(
        string xml,
        string bucket,
        string currentPrefix,
        bool includeBucketInFullName)
    {
        var items = new List<FtpListItem>();
        var unsupported = new List<UnsupportedRemoteEntry>();
        var seenUnsupported = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(xml)) return (items, unsupported, false, null);

        var doc = XDocument.Parse(xml);
        string normPrefix = string.IsNullOrEmpty(currentPrefix) ? "" : (currentPrefix.EndsWith('/') ? currentPrefix : currentPrefix + "/");
        string fullBasePrefix = includeBucketInFullName ? $"/{bucket}" : "";
        string FormatUnsupportedKey(string rawKey)
            => includeBucketInFullName && !string.IsNullOrWhiteSpace(bucket)
                ? $"{bucket}/{rawKey}"
                : rawKey;

        foreach (var cp in doc.Descendants().Where(e => e.Name.LocalName == "CommonPrefixes"))
        {
            string? p = cp.Elements().FirstOrDefault(e => e.Name.LocalName == "Prefix")?.Value;
            if (string.IsNullOrEmpty(p)) continue;
            string trimmed = p.EndsWith('/') ? p[..^1] : p;
            if (string.IsNullOrEmpty(trimmed) || trimmed.EndsWith('/'))
            {
                string dispKey = FormatUnsupportedKey(p);
                if (seenUnsupported.Add(dispKey))
                {
                    unsupported.Add(new UnsupportedRemoteEntry(dispKey, IsDirectoryPrefix: true, "連続スラッシュ (//) または空セグメントを含む S3 プレフィックスは直接操作できません"));
                }
                continue;
            }
            if (!IsSupportedS3KeySegmentSequence(trimmed, out string prefixReason))
            {
                string dispKey = FormatUnsupportedKey(p);
                if (seenUnsupported.Add(dispKey))
                {
                    unsupported.Add(new UnsupportedRemoteEntry(dispKey, IsDirectoryPrefix: true, prefixReason));
                }
                continue;
            }
            string relName = !string.IsNullOrEmpty(normPrefix) && trimmed.StartsWith(normPrefix, StringComparison.Ordinal)
                ? trimmed[normPrefix.Length..]
                : trimmed;
            if (string.IsNullOrEmpty(relName) || relName.Contains('/')) continue;

            items.Add(new FtpListItem
            {
                Name = relName,
                FullName = $"{fullBasePrefix}/{trimmed}",
                Type = FtpObjectType.Directory,
                Size = 0,
                Modified = DateTime.MinValue
            });
        }

        foreach (var obj in doc.Descendants().Where(e => e.Name.LocalName == "Contents"))
        {
            string? key = obj.Elements().FirstOrDefault(e => e.Name.LocalName == "Key")?.Value;
            if (string.IsNullOrEmpty(key)) continue;

            long size = 0;
            string? szText = obj.Elements().FirstOrDefault(e => e.Name.LocalName == "Size")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(szText) && long.TryParse(szText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
            {
                size = Math.Max(0, parsed);
            }

            if (key.EndsWith('/'))
            {
                // P2-03 (v0.9.4): 0バイトのフォルダマーカーと、実データを持つ末尾スラッシュ付きオブジェクトを厳密に区別する
                if (size > 0)
                {
                    string dispKey = FormatUnsupportedKey(key);
                    if (seenUnsupported.Add(dispKey))
                    {
                        unsupported.Add(new UnsupportedRemoteEntry(
                            dispKey,
                            IsDirectoryPrefix: false,
                            $"データ ({size:N0} B) を持つ末尾スラッシュ付き S3 オブジェクトはファイルシステムへ直接保存できないため除外しました"));
                    }
                    continue;
                }

                string markerTrim = key[..^1];
                if (!string.IsNullOrEmpty(markerTrim) && !IsSupportedS3KeySegmentSequence(markerTrim, out string markerReason))
                {
                    string dispKey = FormatUnsupportedKey(key);
                    if (seenUnsupported.Add(dispKey))
                    {
                        unsupported.Add(new UnsupportedRemoteEntry(dispKey, IsDirectoryPrefix: true, markerReason));
                    }
                }
                continue;
            }
            if (!IsSupportedS3KeySegmentSequence(key, out string keyReason))
            {
                string dispKey = FormatUnsupportedKey(key);
                if (seenUnsupported.Add(dispKey))
                {
                    unsupported.Add(new UnsupportedRemoteEntry(dispKey, IsDirectoryPrefix: false, keyReason));
                }
                continue;
            }

            string relName = !string.IsNullOrEmpty(normPrefix) && key.StartsWith(normPrefix, StringComparison.Ordinal)
                ? key[normPrefix.Length..]
                : key;
            if (string.IsNullOrEmpty(relName) || relName.Contains('/')) continue;

            DateTime mod = DateTime.MinValue;
            string? modText = obj.Elements().FirstOrDefault(e => e.Name.LocalName == "LastModified")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(modText) && DateTimeOffset.TryParse(modText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            {
                mod = dto.UtcDateTime;
            }

            items.Add(new FtpListItem
            {
                Name = relName,
                FullName = $"{fullBasePrefix}/{key}",
                Type = FtpObjectType.File,
                Size = size,
                Modified = mod
            });
        }

        bool isTrunc = string.Equals(
            doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "IsTruncated")?.Value?.Trim(),
            "true",
            StringComparison.OrdinalIgnoreCase);
        string? nextToken = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "NextContinuationToken")?.Value;
        return (items, unsupported, isTrunc, nextToken);
    }

    private HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                RemoteCertificateValidationCallback = _info.AllowInvalidCert
                    ? (_, _, _, _) => true
                    : null
            }
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            // P2-01 (v0.9.8): 固定30分制限を撤廃し、すべてのタイムアウトを HttpStreamTransferHelper へ一元化
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private async Task<HttpResponseMessage> SendSignedAsync(
        HttpMethod method,
        string bucket,
        string key,
        IEnumerable<KeyValuePair<string, string>>? queryParams,
        string payloadSha256Hex,
        HttpContent? content,
        IDictionary<string, string>? extraHeaders,
        HttpCompletionOption completionOption,
        CancellationToken ct,
        TimeSpan? timeoutOverride = null,
        string operationLabel = "API 通信")
    {
        var http = _http ?? throw new IOException("Amazon S3 に接続されていません。");
        var (uri, canonicalPath) = BuildS3RequestTarget(_endpointHost, _info.Port, _useHttps, bucket, key, _info.S3ForcePathStyle, queryParams);
        using var req = new HttpRequestMessage(method, uri);
        req.Headers.UserAgent.ParseAdd("FTPDX/2.2.0");
        if (content != null) req.Content = content;

        S3SigV4Signer.SignRequest(
            req,
            uri,
            _info.User ?? "",
            _info.Password ?? "",
            _region,
            payloadSha256Hex,
            DateTime.UtcNow,
            _info.S3SessionToken,
            queryParams,
            extraHeaders,
            canonicalUriOverride: canonicalPath);

        string ctx = string.IsNullOrEmpty(bucket) ? "/" : (string.IsNullOrEmpty(key) ? $"/{bucket}" : $"/{bucket}/{key}");
        return await HttpStreamTransferHelper.SendRequestWithTimeoutAsync(
            tok => http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, tok),
            ctx,
            "Amazon S3",
            operationLabel,
            ct,
            timeoutOverride);
    }

    private static async Task ThrowIfS3ErrorAsync(HttpResponseMessage resp, string context, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;

        ct.ThrowIfCancellationRequested();

        string errBody = "";
        bool errorBodyTimedOut = false;
        try
        {
            errBody = await HttpStreamTransferHelper.ReadBoundedStringWithIdleReadTimeoutAsync(
                resp,
                context,
                "Amazon S3",
                ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // P2-01 (v0.9.7): ユーザー自身によるキャンセルはサーバーエラーへ変換せずそのまま伝播する
            throw;
        }
        catch (IOException ioEx) when (ioEx.InnerException is TimeoutException)
        {
            // P2-01 (v0.9.7): エラーXMLの受信停止時はタイムアウト後にHTTPステータスで判定する
            errorBodyTimedOut = true;
        }
        catch
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
        }

        string s3Code = "";
        string s3Msg = "";
        try
        {
            if (!string.IsNullOrWhiteSpace(errBody))
            {
                var doc = XDocument.Parse(errBody);
                s3Code = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Code")?.Value?.Trim() ?? "";
                s3Msg = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value?.Trim() ?? "";
            }
        }
        catch { }

        string detail = string.IsNullOrEmpty(s3Code)
            ? (errorBodyTimedOut
                ? $"{(int)resp.StatusCode} {resp.ReasonPhrase} (エラー本文読み取りタイムアウト)"
                : $"{(int)resp.StatusCode} {resp.ReasonPhrase}")
            : $"{(int)resp.StatusCode} {s3Code}: {s3Msg}";

        if (string.IsNullOrEmpty(s3Code) &&
            resp.Headers.TryGetValues("x-amz-err-code", out var hdrCodes))
        {
            string? hdrCode = hdrCodes.FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(hdrCode))
            {
                s3Code = hdrCode;
                detail = $"{(int)resp.StatusCode} {s3Code}";
            }
        }

        if (resp.StatusCode == HttpStatusCode.Unauthorized || IsS3AuthenticationErrorCode(s3Code))
        {
            throw new RemoteAuthenticationException($"Amazon S3 認証エラー ({detail}): {context}");
        }

        if (HttpRedirectSecurityHelper.IsRedirectStatusCode(resp.StatusCode) ||
            s3Code is "PermanentRedirect" or "TemporaryRedirect")
        {
            string redirDetail = HttpRedirectSecurityHelper.FormatRedirectBlockDetail(resp, resp.RequestMessage?.RequestUri);
            throw new RemoteProtocolRejectionException(((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture),
                $"Amazon S3 リダイレクトをセキュリティ保護のためブロックしました ({detail} / {redirDetail})。接続先エンドポイント・リージョン設定を確認してください: {context}");
        }

        if ((int)resp.StatusCode >= 400 && (int)resp.StatusCode < 500)
        {
            throw new RemoteProtocolRejectionException(((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture),
                $"Amazon S3 リクエスト拒否 ({detail}): {context}");
        }

        string structuredReason = string.IsNullOrEmpty(s3Code)
            ? $"Amazon S3 サーバーエラー ({(int)resp.StatusCode} {resp.ReasonPhrase})"
            : $"Amazon S3 サーバーエラー ({(int)resp.StatusCode} {s3Code})";
        throw new RemotePathOperationIOException(
            reason: structuredReason,
            remotePath: context,
            httpStatusCode: (int)resp.StatusCode,
            protocolErrorCode: s3Code,
            serverMessage: s3Msg,
            displayMessage: $"Amazon S3 サーバーエラー ({detail}): {context}");
    }

    public async Task<FtpProfile?> ConnectAsync(
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        CancellationToken ct,
        FtpEncryptionMode? lockedEncryptionMode = null,
        Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null,
        Action<string>? log = null,
        Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? confirmPlaintextFallback = null)
    {
        _http?.Dispose();
        _connected = false;
        _http = CreateHttpClient();

        if (string.IsNullOrEmpty(_configuredBucket))
        {
            using var resp = await SendSignedAsync(HttpMethod.Get, "", "", null, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseContentRead, ct);
            await ThrowIfS3ErrorAsync(resp, "ListBuckets", ct);
        }
        else
        {
            var qp = new[]
            {
                new KeyValuePair<string, string>("list-type", "2"),
                new KeyValuePair<string, string>("max-keys", "1")
            };
            using var resp = await SendSignedAsync(HttpMethod.Get, _configuredBucket, "", qp, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseContentRead, ct);
            await ThrowIfS3ErrorAsync(resp, _configuredBucket, ct);
        }

        _connected = true;
        return null;
    }

    public async Task SendKeepAliveAsync(CancellationToken ct)
    {
        if (!_connected || _http == null) throw new IOException("Amazon S3 に接続されていません。");
        await Task.CompletedTask;
    }

    public async Task<FtpListItem[]> GetListingAsync(string remotePath, FtpListOption options, CancellationToken ct)
    {
        _lastListingUnsupportedEntries = Array.Empty<UnsupportedRemoteEntry>();
        ClearLastUploadedStreamSha256();
        var (bucket, key) = SplitVirtualPath(remotePath, _configuredBucket);
        if (string.IsNullOrEmpty(bucket))
        {
            using var resp = await SendSignedAsync(HttpMethod.Get, "", "", null, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseContentRead, ct);
            await ThrowIfS3ErrorAsync(resp, "/", ct);
            string xml = await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, "/", "Amazon S3", ct);
            return ParseListBucketsXml(xml).ToArray();
        }

        string prefix = string.IsNullOrEmpty(key) ? "" : (key.EndsWith('/') ? key : key + "/");
        bool includeBucket = string.IsNullOrEmpty(_configuredBucket);
        var allItems = new List<FtpListItem>();
        var allUnsupported = new List<UnsupportedRemoteEntry>();
        var seenUnsupported = new HashSet<string>(StringComparer.Ordinal);
        string? continuationToken = null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var qp = new List<KeyValuePair<string, string>>
            {
                new("delimiter", "/"),
                new("list-type", "2")
            };
            if (!string.IsNullOrEmpty(prefix)) qp.Add(new("prefix", prefix));
            if (!string.IsNullOrEmpty(continuationToken)) qp.Add(new("continuation-token", continuationToken));

            using var resp = await SendSignedAsync(HttpMethod.Get, bucket, "", qp, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseContentRead, ct);
            await ThrowIfS3ErrorAsync(resp, remotePath, ct);
            string xml = await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, remotePath, "Amazon S3", ct);
            var (pageItems, pageUnsupported, isTrunc, nextTok) = ParseListObjectsV2XmlDetailed(xml, bucket, prefix, includeBucket);
            allItems.AddRange(pageItems);
            foreach (var u in pageUnsupported)
            {
                if (seenUnsupported.Add(u.RawKey)) allUnsupported.Add(u);
            }
            if (!isTrunc || string.IsNullOrEmpty(nextTok)) break;
            continuationToken = nextTok;
        }

        _lastListingUnsupportedEntries = allUnsupported;
        return allItems.ToArray();
    }

    private async Task<(bool Exists, long Size, DateTime ModifiedUtc, string ETag)> HeadObjectWithETagAsync(string bucket, string key, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(bucket) || string.IsNullOrEmpty(key)) return (false, -1, DateTime.MinValue, "");
        using var resp = await SendSignedAsync(HttpMethod.Head, bucket, key, null, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return (false, -1, DateTime.MinValue, "");
        await ThrowIfS3ErrorAsync(resp, $"{bucket}/{key}", ct);
        long sz = resp.Content.Headers.ContentLength ?? -1;
        DateTime mod = resp.Content.Headers.LastModified?.UtcDateTime ?? DateTime.MinValue;
        string etag = (resp.Headers.ETag?.Tag ?? "").Trim().Trim('"');
        return (true, sz, mod, etag);
    }

    private async Task<(bool Exists, long Size, DateTime ModifiedUtc)> HeadObjectAsync(string bucket, string key, CancellationToken ct)
    {
        var (ex, sz, mod, _) = await HeadObjectWithETagAsync(bucket, key, ct);
        return (ex, sz, mod);
    }

    internal static bool IsS3AuthenticationErrorCode(string? s3Code)
        => s3Code is "InvalidAccessKeyId" or "SignatureDoesNotMatch" or "ExpiredToken" or "InvalidToken"
            or "InvalidClientTokenId" or "TokenRefreshRequired" or "InvalidSecurity";

    internal static (bool Success, string ETag, string ErrorMessage) ParseCopyObjectResultXml(string xml)
    {
        var r = ParseCopyObjectResultXmlDetailed(xml);
        return (r.Success, r.ETag, r.DisplayError);
    }

    /// <summary>
    /// v2.6.41 (P2-01): CopyObject 応答 XML の構造化エラーコード (ErrorCode) と
    /// サーバー自由記述メッセージ (ServerMessage) を分離して解析する。
    /// </summary>
    internal static (bool Success, string ETag, string ErrorCode, string ServerMessage, string DisplayError)
        ParseCopyObjectResultXmlDetailed(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return (false, "", "EmptyBody", "", "CopyObject 応答ボディが空です。");
        }
        try
        {
            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root == null) return (false, "", "MissingRoot", "", "CopyObject 応答 XML にルート要素がありません。");
            if (string.Equals(root.Name.LocalName, "Error", StringComparison.OrdinalIgnoreCase) ||
                doc.Descendants().Any(e => string.Equals(e.Name.LocalName, "Error", StringComparison.OrdinalIgnoreCase)))
            {
                string code = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Code")?.Value?.Trim() ?? "UnknownError";
                string msg = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value?.Trim() ?? "";
                string display = string.IsNullOrEmpty(msg) ? code : $"{code}: {msg}";
                return (false, "", code, msg, display);
            }
            if (!string.Equals(root.Name.LocalName, "CopyObjectResult", StringComparison.OrdinalIgnoreCase))
            {
                return (false, "", "UnexpectedRootElement", "", $"予期しない CopyObject 応答ルート要素: {root.Name.LocalName}");
            }
            string etag = (doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "ETag")?.Value ?? "").Trim().Trim('"');
            return (true, etag, "", "", "");
        }
        catch (Exception ex)
        {
            return (false, "", "XmlParseError", ex.Message, $"CopyObject 応答 XML の解析に失敗しました: {ex.Message}");
        }
    }

    private async Task<bool> PrefixHasAnyObjectAsync(string bucket, string dirKey, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(bucket)) return true;
        if (string.IsNullOrEmpty(dirKey)) return true;
        string prefix = dirKey.EndsWith('/') ? dirKey : dirKey + "/";
        var qp = new[]
        {
            new KeyValuePair<string, string>("list-type", "2"),
            new KeyValuePair<string, string>("max-keys", "1"),
            new KeyValuePair<string, string>("prefix", prefix)
        };
        using var resp = await SendSignedAsync(HttpMethod.Get, bucket, "", qp, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseContentRead, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return false;
        await ThrowIfS3ErrorAsync(resp, $"{bucket}/{prefix}", ct);
        string xml = await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, $"{bucket}/{prefix}", "Amazon S3", ct);
        var doc = XDocument.Parse(xml);
        string? kc = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "KeyCount")?.Value?.Trim();
        if (int.TryParse(kc, out int count)) return count > 0;
        return doc.Descendants().Any(e => e.Name.LocalName == "Contents");
    }

    public async Task<bool> DirectoryExistsAsync(string remotePath, CancellationToken ct)
        => await CheckDirectoryExistsStrictlyAsync(remotePath, ct) == RemoteDirectoryExistence.DirectoryExists;

    public async Task<bool> FileExistsAsync(string remotePath, CancellationToken ct)
        => await CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile: false, ct) == RemoteFileExistence.Exists;

    public async Task<long> GetFileSizeAsync(string remotePath, CancellationToken ct)
    {
        var (bucket, key) = SplitVirtualPath(remotePath, _configuredBucket);
        var (exists, size, _) = await HeadObjectAsync(bucket, key, ct);
        return exists ? size : -1;
    }

    public async Task<DateTime> GetModifiedTimeUtcAsync(string remotePath, CancellationToken ct)
    {
        var (bucket, key) = SplitVirtualPath(remotePath, _configuredBucket);
        var (exists, _, mod) = await HeadObjectAsync(bucket, key, ct);
        return exists ? mod : DateTime.MinValue;
    }

    public async Task<bool> CreateDirectoryAsync(string remotePath, bool force, CancellationToken ct)
    {
        var (bucket, key) = SplitVirtualPath(remotePath, _configuredBucket);
        if (string.IsNullOrEmpty(bucket)) return false;
        if (string.IsNullOrEmpty(key)) return false;

        var st = await CheckDirectoryExistsStrictlyAsync(remotePath, ct);
        if (st == RemoteDirectoryExistence.DirectoryExists) return false;
        if (st == RemoteDirectoryExistence.FileConflict)
        {
            throw new RemoteProtocolRejectionException("409", $"同名のオブジェクトが存在するためフォルダを作成できません: {remotePath}");
        }

        string markerKey = key.EndsWith('/') ? key : key + "/";
        using var emptyContent = new ByteArrayContent(Array.Empty<byte>());
        using var resp = await SendSignedAsync(HttpMethod.Put, bucket, markerKey, null, S3SigV4Signer.EmptyPayloadSha256, emptyContent, null, HttpCompletionOption.ResponseHeadersRead, ct);
        await ThrowIfS3ErrorAsync(resp, remotePath, ct);
        return true;
    }

    public async Task DeleteFileAsync(string remotePath, CancellationToken ct)
    {
        var (bucket, key) = SplitVirtualPath(remotePath, _configuredBucket);
        if (string.IsNullOrEmpty(bucket) || string.IsNullOrEmpty(key))
        {
            throw new RemoteProtocolRejectionException("400", $"削除対象キーが指定されていません: {remotePath}");
        }
        using var resp = await SendSignedAsync(HttpMethod.Delete, bucket, key, null, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return;
        await ThrowIfS3ErrorAsync(resp, remotePath, ct);
    }

    public async Task DeleteDirectoryAsync(string remotePath, CancellationToken ct)
    {
        var (bucket, key) = SplitVirtualPath(remotePath, _configuredBucket);
        if (string.IsNullOrEmpty(bucket) || string.IsNullOrEmpty(key))
        {
            throw new RemoteProtocolRejectionException("403", "S3 バケット自体またはルート (/) はこの操作では削除できません。");
        }

        string prefix = key.EndsWith('/') ? key : key + "/";
        string? continuationToken = null;
        var keysToDelete = new List<string>();

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var qp = new List<KeyValuePair<string, string>>
            {
                new("list-type", "2"),
                new("prefix", prefix)
            };
            if (!string.IsNullOrEmpty(continuationToken)) qp.Add(new("continuation-token", continuationToken));

            using var resp = await SendSignedAsync(HttpMethod.Get, bucket, "", qp, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseContentRead, ct);
            await ThrowIfS3ErrorAsync(resp, remotePath, ct);
            string xml = await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, remotePath, "Amazon S3", ct);
            var doc = XDocument.Parse(xml);
            foreach (var kElem in doc.Descendants().Where(e => e.Name.LocalName == "Key"))
            {
                if (!string.IsNullOrEmpty(kElem.Value)) keysToDelete.Add(kElem.Value);
            }
            bool isTrunc = string.Equals(doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "IsTruncated")?.Value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
            continuationToken = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "NextContinuationToken")?.Value;
            if (!isTrunc || string.IsNullOrEmpty(continuationToken)) break;
        }

        var distinctKeys = ValidateS3KeysForBatchDelete(bucket, keysToDelete);
        foreach (string objKey in distinctKeys)
        {
            ct.ThrowIfCancellationRequested();
            using var delResp = await SendSignedAsync(HttpMethod.Delete, bucket, objKey, null, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseHeadersRead, ct);
            if (delResp.StatusCode != HttpStatusCode.NotFound)
            {
                await ThrowIfS3ErrorAsync(delResp, $"{bucket}/{objKey}", ct);
            }
        }
    }

    /// <summary>
    /// P2-03 (v0.9.3): フォルダ一括削除でも改名処理と同様に、1件も削除を開始する前に
    /// 配下の全キーを事前検証し、未対応キーが含まれる場合は途中削除を防いで安全停止する。
    /// </summary>
    internal static List<string> ValidateS3KeysForBatchDelete(string bucket, IEnumerable<string> keys)
    {
        var distinct = keys.Distinct(StringComparer.Ordinal).ToList();
        foreach (string objKey in distinct)
        {
            string checkKey = objKey.EndsWith('/') ? objKey[..^1] : objKey;
            ValidateS3ObjectKeySupported(checkKey, $"/{bucket}/{objKey}");
        }
        return distinct;
    }

    private async Task<long> CopySingleObjectStrictAsync(
        string srcBucket,
        string srcKey,
        string dstBucket,
        string dstKey,
        long expectedSourceSize,
        CancellationToken ct)
    {
        string copySource = $"/{S3SigV4Signer.AwsUrlEncode(srcBucket, true)}/{S3SigV4Signer.AwsUrlEncode(srcKey, false)}";
        var extra = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["x-amz-copy-source"] = copySource
        };

        using var emptyBody = new ByteArrayContent(Array.Empty<byte>());
        using var copyResp = await SendSignedAsync(
            HttpMethod.Put, dstBucket, dstKey, null, S3SigV4Signer.EmptyPayloadSha256, emptyBody, extra,
            HttpCompletionOption.ResponseHeadersRead, ct,
            timeoutOverride: HttpStreamTransferHelper.EffectiveServerSideCopyTimeout,
            operationLabel: "サーバー側コピー (CopyObject)");
        await ThrowIfS3ErrorAsync(copyResp, $"CopyObject {srcBucket}/{srcKey} -> {dstBucket}/{dstKey}", ct);

        string body = await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(
            copyResp, $"CopyObject {srcBucket}/{srcKey} -> {dstBucket}/{dstKey}", "Amazon S3", ct);
        var (xmlOk, copyETag, xmlErrCode, xmlServerMsg, xmlDisplayErr) = ParseCopyObjectResultXmlDetailed(body);
        if (!xmlOk)
        {
            string copyTarget = $"{srcBucket}/{srcKey} -> {dstBucket}/{dstKey}";
            if (IsS3AuthenticationErrorCode(xmlErrCode))
            {
                throw new RemoteAuthenticationException($"Amazon S3 CopyObject 認証エラー ({xmlDisplayErr}): {copyTarget}");
            }
            string structuredCopyReason = string.IsNullOrEmpty(xmlErrCode)
                ? "Amazon S3 CopyObject 検証に失敗しました"
                : $"Amazon S3 CopyObject 検証に失敗しました ({xmlErrCode})";
            throw new RemotePathOperationIOException(
                reason: structuredCopyReason,
                remotePath: copyTarget,
                httpStatusCode: (int)copyResp.StatusCode,
                protocolErrorCode: xmlErrCode,
                serverMessage: xmlServerMsg,
                displayMessage: $"Amazon S3 CopyObject 検証に失敗しました ({xmlDisplayErr}): {copyTarget}");
        }

        var (dstExists, dstSize, _, dstETag) = await HeadObjectWithETagAsync(dstBucket, dstKey, ct);
        if (!dstExists)
        {
            throw new RemotePathOperationIOException("Amazon S3 コピー後の移動先オブジェクトを確認できませんでした", $"{dstBucket}/{dstKey}");
        }
        if (expectedSourceSize >= 0 && dstSize >= 0 && dstSize != expectedSourceSize)
        {
            throw new RemotePathOperationIOException($"Amazon S3 コピー後のサイズ不一致を検知しました (元={expectedSourceSize} B / 先={dstSize} B)", $"{dstBucket}/{dstKey}");
        }
        if (!string.IsNullOrEmpty(copyETag) && !string.IsNullOrEmpty(dstETag) &&
            !string.Equals(copyETag, dstETag, StringComparison.OrdinalIgnoreCase))
        {
            throw new RemotePathOperationIOException("Amazon S3 コピー後の ETag 不一致を検知しました", $"{dstBucket}/{dstKey}");
        }
        return dstSize;
    }

    internal static bool ResolveS3RenameTargetIsDirectory(bool? requestedIsDirectory, bool hasSingleObject, bool hasVirtualFolderPrefix, string displayPath)
    {
        if (requestedIsDirectory == false)
        {
            if (!hasSingleObject)
            {
                throw new RemoteProtocolRejectionException("404", $"移動元の S3 オブジェクトが見つかりません: {displayPath}");
            }
            return false;
        }
        if (requestedIsDirectory == true)
        {
            return true;
        }
        if (hasSingleObject && hasVirtualFolderPrefix)
        {
            throw new RemoteProtocolRejectionException("409",
                $"S3 上に同名のオブジェクトと仮想フォルダが共存しているため対象種別を特定できず改名を安全中止しました: {displayPath}");
        }
        if (!hasSingleObject && !hasVirtualFolderPrefix)
        {
            throw new RemoteProtocolRejectionException("404", $"移動元の S3 オブジェクトまたはフォルダが見つかりません: {displayPath}");
        }
        return !hasSingleObject;
    }

    public async Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct, bool? isDirectory = null)
    {
        var (srcBucket, srcKey) = SplitVirtualPath(oldRemotePath, _configuredBucket);
        var (dstBucket, dstKey) = SplitVirtualPath(newRemotePath, _configuredBucket);
        if (string.IsNullOrEmpty(srcBucket) || string.IsNullOrEmpty(srcKey) ||
            string.IsNullOrEmpty(dstBucket) || string.IsNullOrEmpty(dstKey))
        {
            throw new RemoteProtocolRejectionException("400", $"S3 オブジェクトの移動元または移動先が不正です: {oldRemotePath} -> {newRemotePath}");
        }

        bool treatAsDirectory;
        long singleObjectSize = -1;
        if (isDirectory == false)
        {
            var (exists, sz, _) = await HeadObjectAsync(srcBucket, srcKey, ct);
            treatAsDirectory = ResolveS3RenameTargetIsDirectory(false, exists, hasVirtualFolderPrefix: false, oldRemotePath);
            singleObjectSize = sz;
        }
        else if (isDirectory == true)
        {
            treatAsDirectory = true;
        }
        else
        {
            var (hasObj, sz, _) = await HeadObjectAsync(srcBucket, srcKey, ct);
            bool hasPrefix = await PrefixHasAnyObjectAsync(srcBucket, srcKey, ct);
            treatAsDirectory = ResolveS3RenameTargetIsDirectory(null, hasObj, hasPrefix, oldRemotePath);
            singleObjectSize = sz;
        }

        if (!treatAsDirectory)
        {
            long verifiedDstSize = await CopySingleObjectStrictAsync(srcBucket, srcKey, dstBucket, dstKey, singleObjectSize, ct);
            try
            {
                await DeleteFileAsync(oldRemotePath, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception delEx)
            {
                throw new RemoteRenameCopySucceededDeleteFailedException(
                    oldRemotePath,
                    newRemotePath,
                    verifiedDstSize,
                    $"S3 コピー完了後の移動元オブジェクト削除に失敗しました ({oldRemotePath} -> {newRemotePath}): {delEx.Message}",
                    delEx);
            }
            return;
        }

        string srcPrefix = srcKey.EndsWith('/') ? srcKey : srcKey + "/";
        string dstPrefix = dstKey.EndsWith('/') ? dstKey : dstKey + "/";

        // P2-05 (v0.9.2): フォルダ改名先プレフィックスに既存オブジェクト／同名オブジェクトがないことを二重検証
        var (dstFileCollision, _, _) = await HeadObjectAsync(dstBucket, dstKey, ct);
        if (dstFileCollision || await PrefixHasAnyObjectAsync(dstBucket, dstKey, ct))
        {
            throw new RemoteProtocolRejectionException("409", $"改名先の S3 パスに既にオブジェクトまたはフォルダが存在するため中止しました: {newRemotePath}");
        }

        string? continuationToken = null;
        var keysToMove = new List<(string Key, long Size)>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var qp = new List<KeyValuePair<string, string>>
            {
                new("list-type", "2"),
                new("prefix", srcPrefix)
            };
            if (!string.IsNullOrEmpty(continuationToken)) qp.Add(new("continuation-token", continuationToken));

            using var resp = await SendSignedAsync(HttpMethod.Get, srcBucket, "", qp, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseContentRead, ct);
            await ThrowIfS3ErrorAsync(resp, oldRemotePath, ct);
            string xml = await HttpStreamTransferHelper.ReadStringWithIdleReadTimeoutAsync(resp, oldRemotePath, "Amazon S3", ct);
            var doc = XDocument.Parse(xml);
            foreach (var objEl in doc.Descendants().Where(e => e.Name.LocalName == "Contents"))
            {
                string? kVal = objEl.Elements().FirstOrDefault(e => e.Name.LocalName == "Key")?.Value;
                if (string.IsNullOrEmpty(kVal)) continue;
                long kSz = -1;
                string? szStr = objEl.Elements().FirstOrDefault(e => e.Name.LocalName == "Size")?.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(szStr) && long.TryParse(szStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSz))
                {
                    kSz = parsedSz;
                }
                keysToMove.Add((kVal, kSz));
            }
            bool isTrunc = string.Equals(doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "IsTruncated")?.Value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
            continuationToken = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "NextContinuationToken")?.Value;
            if (!isTrunc || string.IsNullOrEmpty(continuationToken)) break;
        }

        if (keysToMove.Count == 0)
        {
            throw new RemoteProtocolRejectionException("404", $"移動元の S3 仮想フォルダが見つかりません: {oldRemotePath}");
        }

        var distinctKeys = keysToMove
            .GroupBy(x => x.Key, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
        foreach (var (k, _) in distinctKeys)
        {
            string checkKey = k.EndsWith('/') ? k[..^1] : k;
            ValidateS3ObjectKeySupported(checkKey, $"/{srcBucket}/{k}");
        }
        foreach (var (k, kSz) in distinctKeys)
        {
            ct.ThrowIfCancellationRequested();
            string suffix = k.StartsWith(srcPrefix, StringComparison.Ordinal) ? k[srcPrefix.Length..] : k;
            string targetKey = dstPrefix + suffix;
            await CopySingleObjectStrictAsync(srcBucket, k, dstBucket, targetKey, kSz, ct);
        }

        foreach (var (k, _) in distinctKeys)
        {
            ct.ThrowIfCancellationRequested();
            using var delResp = await SendSignedAsync(HttpMethod.Delete, srcBucket, k, null, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseHeadersRead, ct);
            if (delResp.StatusCode != HttpStatusCode.NotFound)
            {
                await ThrowIfS3ErrorAsync(delResp, $"{srcBucket}/{k}", ct);
            }
        }
    }

    public async Task<FtpStatus> UploadFileAsync(
        string localPath,
        string remotePath,
        bool createRemoteDir,
        IProgress<FtpProgress>? progress,
        CancellationToken ct)
    {
        var (bucket, key) = SplitVirtualPath(remotePath, _configuredBucket);
        if (string.IsNullOrEmpty(bucket) || string.IsNullOrEmpty(key))
        {
            throw new RemoteProtocolRejectionException("400", $"S3 バケット名またはオブジェクトキーが未指定です: {remotePath}");
        }

        string shaHex;
        long totalLen;
        using (var hashStream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
        {
            totalLen = hashStream.Length;
            byte[] hash = await SHA256.HashDataAsync(hashStream, ct);
            shaHex = Convert.ToHexString(hash).ToLowerInvariant();
        }

        var http = _http ?? throw new IOException("Amazon S3 に接続されていません。");
        var (uri, canonicalPath) = BuildS3RequestTarget(_endpointHost, _info.Port, _useHttps, bucket, key, _info.S3ForcePathStyle, null);

        ClearLastUploadedStreamSha256();
        using var uploadStream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        using var hashing = new HashingReadStream(uploadStream);
        try
        {
            using var resp = await HttpStreamTransferHelper.SendUploadWithIdleTimeoutAsync(
                hashing,
                totalLen,
                progress,
                async (content, tok) =>
                {
                    using var req = new HttpRequestMessage(HttpMethod.Put, uri);
                    req.Headers.UserAgent.ParseAdd("FTPDX/2.2.0");
                    req.Content = content;
                    S3SigV4Signer.SignRequest(
                        req,
                        uri,
                        _info.User ?? "",
                        _info.Password ?? "",
                        _region,
                        shaHex,
                        DateTime.UtcNow,
                        _info.S3SessionToken,
                        null,
                        null,
                        canonicalUriOverride: canonicalPath);
                    try
                    {
                        return await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, tok);
                    }
                    finally
                    {
                        req.Content = null;
                    }
                },
                remotePath,
                "Amazon S3",
                ct);
            await ThrowIfS3ErrorAsync(resp, remotePath, ct);
            SetLastUploadedStreamSha256(hashing.TryFinalizeSha256Hex(), localPath, remotePath);
            return FtpStatus.Success;
        }
        finally
        {
            if (_lastUploadedStreamSha256 == null)
            {
                if (hashing.IsLinearUnbroken &&
                    hashing.HashedBytes == totalLen &&
                    uploadStream.Position == totalLen)
                {
                    SetLastUploadedStreamSha256(hashing.TryFinalizeSha256Hex(), localPath, remotePath, hashing.HashedBytes, totalLen, hashing.BytesRead);
                }
                else if (hashing.BytesRead > 0 || hashing.HashedBytes > 0)
                {
                    SetLastUploadedStreamPartialUnproven(localPath, remotePath, hashing.HashedBytes, totalLen, hashing.BytesRead);
                }
            }
        }
    }

    public async Task<FtpStatus> DownloadFileAsync(
        string localPath,
        string remotePath,
        IProgress<FtpProgress>? progress,
        CancellationToken ct)
    {
        var (bucket, key) = SplitVirtualPath(remotePath, _configuredBucket);
        if (string.IsNullOrEmpty(bucket) || string.IsNullOrEmpty(key))
        {
            throw new RemoteProtocolRejectionException("400", $"S3 バケット名またはオブジェクトキーが未指定です: {remotePath}");
        }

        using var resp = await SendSignedAsync(
            HttpMethod.Get, bucket, key, null, S3SigV4Signer.EmptyPayloadSha256, null, null,
            HttpCompletionOption.ResponseHeadersRead, ct,
            timeoutOverride: HttpStreamTransferHelper.EffectiveIdleReadTimeout,
            operationLabel: "ダウンロード応答ヘッダーの待機");
        await ThrowIfS3ErrorAsync(resp, remotePath, ct);

        await HttpStreamTransferHelper.CopyResponseBodyWithIdleReadTimeoutAsync(
            resp, localPath, remotePath, progress, "Amazon S3", ct);
        return FtpStatus.Success;
    }

    private Action<string, int, TimeSpan>? _onS3WireCommandDetail;
    private Action<WireCommandObservation>? _onS3WireCommandObservation;
    public void AttachWireCommandDetailObserver(Action<string, int, TimeSpan>? onWireCommandDetail)
        => _onS3WireCommandDetail = onWireCommandDetail;
    public void AttachWireCommandObservationObserver(Action<WireCommandObservation>? onWireCommandObservation)
        => _onS3WireCommandObservation = onWireCommandObservation;
    private void EmitNonFtpProbeObservation(string verb, int code, TimeSpan dur, bool isSyntheticCode = false)
    {
        _onS3WireCommandDetail?.Invoke(verb, code, dur);
        if (_onS3WireCommandObservation != null)
        {
            _onS3WireCommandObservation(new WireCommandObservation(verb, IsCommandSent: true, 0, false, TimeSpan.Zero, TimeSpan.Zero, IsSyntheticStatusCode: isSyntheticCode));
            _onS3WireCommandObservation(new WireCommandObservation(verb, IsCommandSent: false, code, IsFinalReply: true, dur, dur, IsSyntheticStatusCode: isSyntheticCode));
        }
    }

    /// <summary>v2.7.16 (F5): 5引数版オーバーロードを各プロトコル固有の単一往復プローブへ直接委譲する。</summary>
    public Task<RemoteFileMetadataProbe> ProbeRemoteFileMetadataAtomicAsync(
        string remotePath,
        bool isManagedInternalTempFile,
        bool parentDirGuaranteedAccessible,
        bool allowSharedParentListing,
        CancellationToken ct)
        => ProbeRemoteFileMetadataAtomicAsync(remotePath, isManagedInternalTempFile, parentDirGuaranteedAccessible, ct);

    public async Task<RemoteFileMetadataProbe> ProbeRemoteFileMetadataAtomicAsync(
        string remotePath,
        bool isManagedInternalTempFile,
        bool parentDirGuaranteedAccessible,
        CancellationToken ct)
    {
        var (bucket, key) = SplitVirtualPath(remotePath, _configuredBucket);
        if (string.IsNullOrEmpty(bucket) || string.IsNullOrEmpty(key))
            return new RemoteFileMetadataProbe(RemoteFileExistence.DirectoryConflict, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: true);

        bool headExists;
        long headSize;
        DateTime headModUtc;
        var sw = (_onS3WireCommandDetail != null || _onS3WireCommandObservation != null) ? Stopwatch.StartNew() : null;
        try
        {
            (headExists, headSize, headModUtc) = await HeadObjectAsync(bucket, key, ct).ConfigureAwait(false);
            if (sw != null) { sw.Stop(); EmitNonFtpProbeObservation("S3_HEAD", headExists ? 200 : 404, sw.Elapsed); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex)) { throw; }
        catch
        {
            if (sw != null) { sw.Stop(); EmitNonFtpProbeObservation("S3_HEAD", 500, sw.Elapsed, isSyntheticCode: true); }
            return new RemoteFileMetadataProbe(RemoteFileExistence.Unknown, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: false);
        }

        if (headExists)
        {
            return new RemoteFileMetadataProbe(
                RemoteFileExistence.Exists,
                headSize,
                headSize >= 0 ? RemoteMetadataProbeStatus.Succeeded : RemoteMetadataProbeStatus.Unknown,
                headModUtc,
                headModUtc > DateTime.MinValue ? RemoteMetadataProbeStatus.Succeeded : RemoteMetadataProbeStatus.Unknown,
                FromSingleAtomicCommand: true);
        }

        // v2.4.8 (P2-04): Prefix 検索の例外は S3_LIST_PREFIX 失敗として独立計上し、S3_HEAD を絶対に二重計上しない
        var listSw = (_onS3WireCommandDetail != null || _onS3WireCommandObservation != null) ? Stopwatch.StartNew() : null;
        try
        {
            bool hasPrefix = await PrefixHasAnyObjectAsync(bucket, key, ct).ConfigureAwait(false);
            if (listSw != null) { listSw.Stop(); EmitNonFtpProbeObservation("S3_LIST_PREFIX", 200, listSw.Elapsed, isSyntheticCode: true); }
            if (hasPrefix)
            {
                return new RemoteFileMetadataProbe(RemoteFileExistence.DirectoryConflict, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: false);
            }
            return new RemoteFileMetadataProbe(RemoteFileExistence.NotFound, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex)) { throw; }
        catch
        {
            if (listSw != null) { listSw.Stop(); EmitNonFtpProbeObservation("S3_LIST_PREFIX", 500, listSw.Elapsed, isSyntheticCode: true); }
            return new RemoteFileMetadataProbe(RemoteFileExistence.Unknown, -1L, RemoteMetadataProbeStatus.Unknown, DateTime.MinValue, RemoteMetadataProbeStatus.Unknown, FromSingleAtomicCommand: false);
        }
    }

    public async Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
    {
        try
        {
            var (bucket, key) = SplitVirtualPath(remotePath, _configuredBucket);
            if (string.IsNullOrEmpty(bucket) || string.IsNullOrEmpty(key))
            {
                return RemoteFileExistence.DirectoryConflict;
            }
            var (exists, _, _) = await HeadObjectAsync(bucket, key, ct);
            if (exists) return RemoteFileExistence.Exists;
            if (await PrefixHasAnyObjectAsync(bucket, key, ct))
            {
                return RemoteFileExistence.DirectoryConflict;
            }
            return RemoteFileExistence.NotFound;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex)) { throw; }
        catch { return RemoteFileExistence.Unknown; }
    }

    public async Task<RemoteDirectoryExistence> CheckDirectoryExistsStrictlyAsync(string remotePath, CancellationToken ct)
    {
        try
        {
            string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
            if (exact == "/") return RemoteDirectoryExistence.DirectoryExists;
            var (bucket, key) = SplitVirtualPath(exact, _configuredBucket);
            if (string.IsNullOrEmpty(bucket)) return RemoteDirectoryExistence.DirectoryExists;
            if (string.IsNullOrEmpty(key))
            {
                using var headBucket = await SendSignedAsync(HttpMethod.Head, bucket, "", null, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseHeadersRead, ct);
                if (headBucket.StatusCode == HttpStatusCode.NotFound) return RemoteDirectoryExistence.NotFound;
                if (headBucket.IsSuccessStatusCode) return RemoteDirectoryExistence.DirectoryExists;
                // v2.6.32 (P2-02): バケットルート HEAD でも 401 だけでなく 403 + ExpiredToken 等の
                // 明確な S3 認証失効エラーを構造化判定して伝播する。単なる 403 AccessDenied 等は Unknown に留める。
                try
                {
                    await ThrowIfS3ErrorAsync(headBucket, bucket, ct);
                }
                catch (RemoteAuthenticationException)
                {
                    throw;
                }
                catch (RemoteSecurityRejectionException)
                {
                    throw;
                }
                catch (RemoteProtocolRejectionException)
                {
                    return RemoteDirectoryExistence.Unknown;
                }
                catch (IOException ex) when (!FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex))
                {
                    return RemoteDirectoryExistence.Unknown;
                }
                return RemoteDirectoryExistence.Unknown;
            }

            if (await PrefixHasAnyObjectAsync(bucket, key, ct))
            {
                return RemoteDirectoryExistence.DirectoryExists;
            }
            var (fileExists, _, _) = await HeadObjectAsync(bucket, key, ct);
            if (fileExists) return RemoteDirectoryExistence.FileConflict;
            return RemoteDirectoryExistence.NotFound;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (FtpTransferEngine.IsSessionFatalAuthOrSecurityException(ex)) { throw; }
        catch { return RemoteDirectoryExistence.Unknown; }
    }

    public async Task<RemoteFileExistence> CheckItemExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
    {
        var st = await CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile, ct);
        return st == RemoteFileExistence.DirectoryConflict ? RemoteFileExistence.Exists : st;
    }

    public async Task<long> VerifyFileKindAndSizeAsync(string remoteDir, string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
    {
        var (bucket, key) = SplitVirtualPath(remotePath, _configuredBucket);
        if (string.IsNullOrEmpty(bucket) || string.IsNullOrEmpty(key)) return -2;
        var (exists, size, _) = await HeadObjectAsync(bucket, key, ct);
        return exists ? size : -2;
    }

    public ValueTask DisposeAsync()
    {
        _connected = false;
        _http?.Dispose();
        _http = null;
        return ValueTask.CompletedTask;
    }
}
