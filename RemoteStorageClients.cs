using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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

public sealed class RemoteProtocolRejectionException : IOException
{
    public string StatusCode { get; }

    public RemoteProtocolRejectionException(string statusCode, string message, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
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
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FTPDX")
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
        using var mutex = new Mutex(false, mutexName);
        bool acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new TimeoutException("SFTPホスト鍵ストアのロックを取得できませんでした。");
            return action();
        }
        finally
        {
            if (acquired) { try { mutex.ReleaseMutex(); } catch { } }
        }
    }

    private static Dictionary<string, SftpKnownHostEntry> LoadUnlocked()
    {
        try
        {
            if (!File.Exists(FilePath)) return new Dictionary<string, SftpKnownHostEntry>(StringComparer.OrdinalIgnoreCase);
            using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string json = sr.ReadToEnd();
            var list = JsonSerializer.Deserialize<List<SftpKnownHostEntry>>(json, JsonOpts) ?? new List<SftpKnownHostEntry>();
            var map = new Dictionary<string, SftpKnownHostEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in list)
            {
                if (item != null && !string.IsNullOrWhiteSpace(item.Host) && item.Port > 0 && !string.IsNullOrWhiteSpace(item.FingerprintSha256))
                {
                    map[BuildHostKey(item.Host, item.Port)] = item;
                }
            }
            return map;
        }
        catch
        {
            return new Dictionary<string, SftpKnownHostEntry>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void SaveUnlocked(Dictionary<string, SftpKnownHostEntry> map)
    {
        Directory.CreateDirectory(EffectiveDirectory);
        var sorted = map.Values
            .OrderBy(e => e.Host, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Port)
            .ToList();
        string tmp = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(sorted, JsonOpts), new UTF8Encoding(false));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    public static List<SftpKnownHostEntry> GetAll()
        => ExecuteWithLock(() => LoadUnlocked().Values
            .OrderBy(e => e.Host, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Port)
            .ToList());

    public static void Trust(string host, int port, string algorithm, string fingerprintSha256)
    {
        ExecuteWithLock(() =>
        {
            var map = LoadUnlocked();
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

    public static bool Remove(string host, int port)
    {
        return ExecuteWithLock(() =>
        {
            var map = LoadUnlocked();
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
        SftpKnownHostEntry? existing = ExecuteWithLock(() =>
            LoadUnlocked().TryGetValue(key, out var found) ? found : null);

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
                Trust(host, port, algorithm ?? "", fingerprintSha256);
                return true;
            }
            rejectReason = $"ユーザーが未知の SSH ホスト鍵の信頼をキャンセルしました ({host}:{port})。";
            return false;
        }

        rejectReason = $"未登録の SSH ホスト鍵 ({host}:{port} / {fingerprintSha256}) は確認コールバック未設定のため拒否されました。";
        return false;
    }
}

internal interface IRemoteStorageClient : IAsyncDisposable
{
    bool IsConnected { get; }
    string EstablishedProtocolSummary { get; }
    FtpEncryptionMode? EstablishedFtpEncryptionMode { get; }

    Task<FtpProfile?> ConnectAsync(
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        CancellationToken ct,
        FtpEncryptionMode? lockedEncryptionMode = null,
        Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null);

    Task SendKeepAliveAsync(CancellationToken ct);
    Task<FtpListItem[]> GetListingAsync(string remotePath, FtpListOption options, CancellationToken ct);
    Task<bool> DirectoryExistsAsync(string remotePath, CancellationToken ct);
    Task<bool> FileExistsAsync(string remotePath, CancellationToken ct);
    Task<long> GetFileSizeAsync(string remotePath, CancellationToken ct);
    Task<DateTime> GetModifiedTimeUtcAsync(string remotePath, CancellationToken ct);
    Task<bool> CreateDirectoryAsync(string remotePath, bool force, CancellationToken ct);
    Task DeleteFileAsync(string remotePath, CancellationToken ct);
    Task DeleteDirectoryAsync(string remotePath, CancellationToken ct);
    Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct);
    Task<FtpStatus> UploadFileAsync(string localPath, string remotePath, bool createRemoteDir, IProgress<FtpProgress>? progress, CancellationToken ct);
    Task<FtpStatus> DownloadFileAsync(string localPath, string remotePath, IProgress<FtpProgress>? progress, CancellationToken ct);

    Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct);
    Task<RemoteDirectoryExistence> CheckDirectoryExistsStrictlyAsync(string remotePath, CancellationToken ct);
    Task<RemoteFileExistence> CheckItemExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct);
    Task<long> VerifyFileKindAndSizeAsync(string remoteDir, string remotePath, bool isManagedInternalTempFile, CancellationToken ct);
}

internal sealed class ProgressStreamContent : HttpContent
{
    private readonly Stream _source;
    private readonly long _totalLength;
    private readonly IProgress<FtpProgress>? _progress;
    private const int BufferSize = 65536;

    public ProgressStreamContent(Stream source, long totalLength, IProgress<FtpProgress>? progress)
    {
        _source = source;
        _totalLength = Math.Max(0, totalLength);
        _progress = progress;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        => SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        if (_source.CanSeek) _source.Position = 0;
        byte[] buffer = new byte[BufferSize];
        long totalSent = 0;
        int read;
        while ((read = await _source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
        {
            await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            totalSent += read;
            double pct = _totalLength > 0 ? Math.Min(100.0, totalSent * 100.0 / _totalLength) : 100.0;
            _progress?.Report(new FtpProgress(pct, totalSent, 0, TimeSpan.Zero, "", "", null));
        }
        await stream.FlushAsync(cancellationToken);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _totalLength;
        return true;
    }
}

internal sealed class FtpRemoteStorageClient : IRemoteStorageClient
{
    public AsyncFtpClient InnerClient { get; }

    public FtpRemoteStorageClient(FtpConnectionInfo info)
    {
        InnerClient = FtpTransferEngine.CreateRawFtpClient(info);
    }

    public bool IsConnected => InnerClient.IsConnected;
    public string EstablishedProtocolSummary => InnerClient.Config.EncryptionMode.ToString();
    public FtpEncryptionMode? EstablishedFtpEncryptionMode => InnerClient.Config.EncryptionMode;

    public Task<FtpProfile?> ConnectAsync(
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        CancellationToken ct,
        FtpEncryptionMode? lockedEncryptionMode = null,
        Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null)
        => FtpTransferEngine.ConnectRawFtpClientAsync(InnerClient, info, cachedProfile, ct, lockedEncryptionMode);

    public async Task SendKeepAliveAsync(CancellationToken ct)
    {
        var reply = await InnerClient.Execute("NOOP", ct);
        if (!reply.Success)
        {
            throw new IOException($"NOOP failed: {reply.Code} {reply.Message}");
        }
    }

    public Task<FtpListItem[]> GetListingAsync(string remotePath, FtpListOption options, CancellationToken ct)
        => InnerClient.GetListing(remotePath, options, ct);

    public Task<bool> DirectoryExistsAsync(string remotePath, CancellationToken ct)
        => InnerClient.DirectoryExists(remotePath, ct);

    public Task<bool> FileExistsAsync(string remotePath, CancellationToken ct)
        => InnerClient.FileExists(remotePath, ct);

    public Task<long> GetFileSizeAsync(string remotePath, CancellationToken ct)
        => InnerClient.GetFileSize(remotePath, -1, ct);

    public async Task<DateTime> GetModifiedTimeUtcAsync(string remotePath, CancellationToken ct)
        => (await InnerClient.GetModifiedTime(remotePath, ct)).ToUniversalTime();

    public Task<bool> CreateDirectoryAsync(string remotePath, bool force, CancellationToken ct)
        => force ? InnerClient.CreateDirectory(remotePath, force: true, ct) : InnerClient.CreateDirectory(remotePath, ct);

    public Task DeleteFileAsync(string remotePath, CancellationToken ct)
        => InnerClient.DeleteFile(remotePath, ct);

    public Task DeleteDirectoryAsync(string remotePath, CancellationToken ct)
        => InnerClient.DeleteDirectory(remotePath, ct);

    public Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct)
        => InnerClient.Rename(oldRemotePath, newRemotePath, ct);

    public Task<FtpStatus> UploadFileAsync(string localPath, string remotePath, bool createRemoteDir, IProgress<FtpProgress>? progress, CancellationToken ct)
        => InnerClient.UploadFile(localPath, remotePath, FtpRemoteExists.Overwrite, createRemoteDir, FtpVerify.None, progress, ct);

    public Task<FtpStatus> DownloadFileAsync(string localPath, string remotePath, IProgress<FtpProgress>? progress, CancellationToken ct)
        => InnerClient.DownloadFile(localPath, remotePath, FtpLocalExists.Overwrite, FtpVerify.None, progress, ct);

    public Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
        => FtpTransferEngine.CheckRemoteFileExistsThreeStateFtpAsync(InnerClient, remotePath, ct, isManagedInternalTempFile);

    public Task<RemoteDirectoryExistence> CheckDirectoryExistsStrictlyAsync(string remotePath, CancellationToken ct)
        => FtpTransferEngine.CheckRemoteDirectoryExistsStrictlyFtpAsync(InnerClient, remotePath, ct);

    public Task<RemoteFileExistence> CheckItemExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
        => FtpTransferEngine.CheckRemoteItemExistsThreeStateFtpAsync(InnerClient, remotePath, ct, isManagedInternalTempFile);

    public Task<long> VerifyFileKindAndSizeAsync(string remoteDir, string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
        => FtpTransferEngine.VerifyRemoteFileKindAndSizeFtpAsync(InnerClient, remoteDir, remotePath, isManagedInternalTempFile, ct);

    public ValueTask DisposeAsync() => InnerClient.DisposeAsync();
}

internal sealed class SftpRemoteStorageClient : IRemoteStorageClient
{
    private readonly FtpConnectionInfo _info;
    private SftpClient? _client;
    private readonly List<IDisposable> _authDisposables = new();

    public SftpRemoteStorageClient(FtpConnectionInfo info)
    {
        _info = info;
    }

    public bool IsConnected => _client?.IsConnected == true;
    public string EstablishedProtocolSummary => "SFTP (SSH)";
    public FtpEncryptionMode? EstablishedFtpEncryptionMode => null;

    private ConnectionInfo BuildSshConnectionInfo()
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

        return new ConnectionInfo(_info.Host.Trim(), _info.Port, user, authMethods.ToArray())
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public async Task<FtpProfile?> ConnectAsync(
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        CancellationToken ct,
        FtpEncryptionMode? lockedEncryptionMode = null,
        Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null)
    {
        DisposeInner();

        SftpClient? sftp = null;
        string hostKeyRejectReason = "";
        try
        {
            var sshConn = BuildSshConnectionInfo();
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
            return null;
        }
        catch (SshAuthenticationException authEx)
        {
            try { sftp?.Dispose(); } catch { }
            DisposeInner();
            throw new RemoteAuthenticationException($"SFTP 認証に失敗しました: {authEx.Message}", authEx);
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
            items.Add(new FtpListItem
            {
                Name = f.Name,
                FullName = fullPath,
                Type = objType,
                Size = objType == FtpObjectType.Directory ? 0 : f.Length,
                Modified = f.LastWriteTime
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

    public async Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct)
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

        long totalBytes = new FileInfo(localPath).Length;
        using var localStream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        using var remoteStream = await c.OpenAsync(exact, FileMode.Create, FileAccess.Write, ct);

        byte[] buffer = new byte[65536];
        long sent = 0;
        int read;
        while ((read = await localStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            await remoteStream.WriteAsync(buffer.AsMemory(0, read), ct);
            sent += read;
            double pct = totalBytes > 0 ? Math.Min(100.0, sent * 100.0 / totalBytes) : 100.0;
            progress?.Report(new FtpProgress(pct, sent, 0, TimeSpan.Zero, localPath, exact, null));
        }
        await remoteStream.FlushAsync(ct);
        return FtpStatus.Success;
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

internal sealed class WebDavRemoteStorageClient : IRemoteStorageClient
{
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
    private HttpClient? _http;
    private bool _connected;
    private bool _sendPreemptiveBasicAuth;

    public WebDavRemoteStorageClient(FtpConnectionInfo info)
    {
        _info = info;
        _useHttps = info.Encryption != EncryptionOption.WebDavHttp;
        _basePath = NormalizeWebDavBasePath(info.WebDavBasePath);
    }

    public bool IsConnected => _connected && _http != null;
    public string EstablishedProtocolSummary => _useHttps ? "WebDAV (HTTPS)" : "WebDAV (HTTP)";
    public FtpEncryptionMode? EstablishedFtpEncryptionMode => null;

    public static string NormalizeWebDavBasePath(string? rawBasePath)
    {
        if (string.IsNullOrWhiteSpace(rawBasePath)) return "/";
        string cleaned = rawBasePath.Trim().Replace('\\', '/');
        if (!cleaned.StartsWith('/')) cleaned = "/" + cleaned;
        while (cleaned.Length > 1 && cleaned.EndsWith('/')) cleaned = cleaned[..^1];
        return cleaned;
    }

    internal static string NormalizeHostOnly(string rawHost)
    {
        string h = (rawHost ?? "").Trim();
        if (string.IsNullOrEmpty(h)) return "";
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
        if (colon > 0 && !h.Contains(']')) h = h[..colon];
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

    internal static List<FtpListItem> ParsePropfindXml(
        string xml,
        string basePath,
        string requestedRemotePath,
        bool includeSelf)
    {
        var results = new List<FtpListItem>();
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

            bool isSelf = string.Equals(trimmedPath, expectedSelfTrimmed, StringComparison.OrdinalIgnoreCase);
            if (isSelf && !includeSelf) continue;
            if (!includeSelf && expectedSelfTrimmed != "/" &&
                !trimmedPath.StartsWith(expectedSelfTrimmed + "/", StringComparison.OrdinalIgnoreCase))
            {
                // 要求した親ディレクトリ配下以外の不正・親階層 href を除外
                continue;
            }

            XElement? okProp = null;
            foreach (var ps in resp.Elements().Where(e => e.Name.LocalName == "propstat"))
            {
                string statusText = ps.Elements().FirstOrDefault(e => e.Name.LocalName == "status")?.Value ?? "";
                if (statusText.Contains(" 200 ", StringComparison.Ordinal) || statusText.EndsWith(" 200", StringComparison.Ordinal))
                {
                    okProp = ps.Elements().FirstOrDefault(e => e.Name.LocalName == "prop");
                    if (okProp != null) break;
                }
            }
            okProp ??= resp.Descendants().FirstOrDefault(e => e.Name.LocalName == "prop");

            bool isCollection = okProp?
                .Elements().FirstOrDefault(e => e.Name.LocalName == "resourcetype")?
                .Elements().Any(e => e.Name.LocalName == "collection") == true;
            if (!isCollection && rawHref.EndsWith('/')) isCollection = true;

            long size = 0;
            string? lenText = okProp?.Elements().FirstOrDefault(e => e.Name.LocalName == "getcontentlength")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(lenText) && long.TryParse(lenText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedLen) && parsedLen >= 0)
            {
                size = parsedLen;
            }

            DateTime modified = DateTime.MinValue;
            string? modText = okProp?.Elements().FirstOrDefault(e => e.Name.LocalName == "getlastmodified")?.Value?.Trim();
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

            results.Add(new FtpListItem
            {
                Name = name,
                FullName = virtualPath,
                Type = isCollection ? FtpObjectType.Directory : FtpObjectType.File,
                Size = isCollection ? 0 : size,
                Modified = modified
            });
        }

        return results;
    }

    private HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PreAuthenticate = true,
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
            Timeout = TimeSpan.FromMinutes(30)
        };
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, Uri uri)
    {
        var req = new HttpRequestMessage(method, uri);
        req.Headers.UserAgent.ParseAdd("FTPDX/0.9.0");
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
        if ((int)resp.StatusCode >= 400 && (int)resp.StatusCode < 500)
        {
            throw new RemoteProtocolRejectionException(((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture),
                $"WebDAV エラー ({(int)resp.StatusCode} {resp.ReasonPhrase}): {context}");
        }
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 207)
        {
            throw new IOException($"WebDAV サーバーエラー ({(int)resp.StatusCode} {resp.ReasonPhrase}): {context}");
        }
    }

    public async Task<FtpProfile?> ConnectAsync(
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        CancellationToken ct,
        FtpEncryptionMode? lockedEncryptionMode = null,
        Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null)
    {
        _http?.Dispose();
        _connected = false;
        _sendPreemptiveBasicAuth = false;
        _http = CreateHttpClient();

        Uri rootUri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, "/", trailingSlash: true);
        using var req = CreateRequest(MethodPropfind, rootUri);
        req.Headers.Add("Depth", "0");
        req.Content = new StringContent(PropfindBody, Encoding.UTF8, "application/xml");

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            bool offersBasic = resp.Headers.WwwAuthenticate.Any(h => h.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase));
            bool offersDigest = resp.Headers.WwwAuthenticate.Any(h => h.Scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase));
            if (offersBasic && !offersDigest && (!string.IsNullOrEmpty(_info.User) || !string.IsNullOrEmpty(_info.Password)))
            {
                _sendPreemptiveBasicAuth = true;
                using var retryReq = CreateRequest(MethodPropfind, rootUri);
                retryReq.Headers.Add("Depth", "0");
                retryReq.Content = new StringContent(PropfindBody, Encoding.UTF8, "application/xml");
                using var retryResp = await _http.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, ct);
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
            if (!string.IsNullOrEmpty(_info.User) &&
                !resp.Headers.WwwAuthenticate.Any(h => h.Scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase)))
            {
                _sendPreemptiveBasicAuth = true;
            }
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
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new RemoteAuthenticationException("WebDAV 認証エラー (401)");
        }
        if ((int)resp.StatusCode >= 500)
        {
            throw new IOException($"WebDAV Keep-Alive 失敗 ({(int)resp.StatusCode})");
        }
    }

    private async Task<FtpListItem?> PropfindSingleAsync(string remotePath, CancellationToken ct)
    {
        var http = RequireHttp();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        Uri uri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exact, trailingSlash: exact == "/");

        using var req = CreateRequest(MethodPropfind, uri);
        req.Headers.Add("Depth", "0");
        req.Content = new StringContent(PropfindBody, Encoding.UTF8, "application/xml");

        using var resp = await http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new RemoteAuthenticationException($"WebDAV 認証エラー (401): {exact}");
        }
        if ((int)resp.StatusCode != 207 && !resp.IsSuccessStatusCode)
        {
            throw new IOException($"WebDAV PROPFIND 失敗 ({(int)resp.StatusCode}): {exact}");
        }

        string xml = await resp.Content.ReadAsStringAsync(ct);
        var items = ParsePropfindXml(xml, _basePath, exact, includeSelf: true);
        return items.FirstOrDefault();
    }

    public async Task<FtpListItem[]> GetListingAsync(string remotePath, FtpListOption options, CancellationToken ct)
    {
        var http = RequireHttp();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        Uri uri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exact, trailingSlash: true);

        using var req = CreateRequest(MethodPropfind, uri);
        req.Headers.Add("Depth", "1");
        req.Content = new StringContent(PropfindBody, Encoding.UTF8, "application/xml");

        using var resp = await http.SendAsync(req, ct);
        ThrowIfAuthOrRejection(resp, exact);
        string xml = await resp.Content.ReadAsStringAsync(ct);
        return ParsePropfindXml(xml, _basePath, exact, includeSelf: false).ToArray();
    }

    public async Task<bool> DirectoryExistsAsync(string remotePath, CancellationToken ct)
        => await CheckDirectoryExistsStrictlyAsync(remotePath, ct) == RemoteDirectoryExistence.DirectoryExists;

    public async Task<bool> FileExistsAsync(string remotePath, CancellationToken ct)
        => await CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile: false, ct) == RemoteFileExistence.Exists;

    public async Task<long> GetFileSizeAsync(string remotePath, CancellationToken ct)
    {
        var item = await PropfindSingleAsync(remotePath, ct);
        return item is { Type: FtpObjectType.File } ? item.Size : -1;
    }

    public async Task<DateTime> GetModifiedTimeUtcAsync(string remotePath, CancellationToken ct)
    {
        var item = await PropfindSingleAsync(remotePath, ct);
        return item != null ? item.Modified : DateTime.MinValue;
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
            using var resp = await http.SendAsync(req, ct);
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
        using var resp = await http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return;
        ThrowIfAuthOrRejection(resp, exact);
    }

    public async Task DeleteDirectoryAsync(string remotePath, CancellationToken ct)
    {
        var http = RequireHttp();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        if (exact == "/") throw new RemoteProtocolRejectionException("403", "ルートディレクトリ (/) は削除できません。");
        Uri uri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exact, trailingSlash: true);
        using var req = CreateRequest(HttpMethod.Delete, uri);
        using var resp = await http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return;
        ThrowIfAuthOrRejection(resp, exact);
    }

    public async Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct)
    {
        var http = RequireHttp();
        string exactOld = FtpTransferEngine.ValidateExactRemotePath(oldRemotePath);
        string exactNew = FtpTransferEngine.ValidateExactRemotePath(newRemotePath);
        bool isDir = await CheckDirectoryExistsStrictlyAsync(exactOld, ct) == RemoteDirectoryExistence.DirectoryExists;
        Uri srcUri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exactOld, trailingSlash: isDir);
        Uri dstUri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exactNew, trailingSlash: isDir);

        using var req = CreateRequest(MethodMove, srcUri);
        req.Headers.Add("Destination", dstUri.AbsoluteUri);
        req.Headers.Add("Overwrite", "F");
        if (isDir)
        {
            req.Headers.Add("Depth", "infinity");
        }
        using var resp = await http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new IOException($"WebDAV MOVE 拒否 (412: 移動先に同名ファイルが存在します): {exactNew}");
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

        Uri uri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exact, trailingSlash: false);
        long totalLen = new FileInfo(localPath).Length;
        using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        using var req = CreateRequest(HttpMethod.Put, uri);
        req.Content = new ProgressStreamContent(fs, totalLen, progress);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        ThrowIfAuthOrRejection(resp, exact);
        return FtpStatus.Success;
    }

    public async Task<FtpStatus> DownloadFileAsync(
        string localPath,
        string remotePath,
        IProgress<FtpProgress>? progress,
        CancellationToken ct)
    {
        var http = RequireHttp();
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        Uri uri = BuildWebDavUri(_info.Host, _info.Port, _useHttps, _basePath, exact, trailingSlash: false);

        using var req = CreateRequest(HttpMethod.Get, uri);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        ThrowIfAuthOrRejection(resp, exact);

        long totalLen = resp.Content.Headers.ContentLength ?? -1;
        using var netStream = await resp.Content.ReadAsStreamAsync(ct);
        using var localStream = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

        byte[] buffer = new byte[65536];
        long received = 0;
        int read;
        while ((read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            await localStream.WriteAsync(buffer.AsMemory(0, read), ct);
            received += read;
            double pct = totalLen > 0 ? Math.Min(100.0, received * 100.0 / totalLen) : 0.0;
            progress?.Report(new FtpProgress(pct, received, 0, TimeSpan.Zero, localPath, exact, null));
        }
        await localStream.FlushAsync(ct);
        return FtpStatus.Success;
    }

    public async Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
    {
        try
        {
            var item = await PropfindSingleAsync(remotePath, ct);
            if (item == null) return RemoteFileExistence.NotFound;
            return item.Type == FtpObjectType.Directory
                ? RemoteFileExistence.DirectoryConflict
                : RemoteFileExistence.Exists;
        }
        catch (OperationCanceledException) { throw; }
        catch { return RemoteFileExistence.Unknown; }
    }

    public async Task<RemoteDirectoryExistence> CheckDirectoryExistsStrictlyAsync(string remotePath, CancellationToken ct)
    {
        try
        {
            string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
            if (exact == "/") return RemoteDirectoryExistence.DirectoryExists;
            var item = await PropfindSingleAsync(exact, ct);
            if (item == null) return RemoteDirectoryExistence.NotFound;
            return item.Type == FtpObjectType.Directory
                ? RemoteDirectoryExistence.DirectoryExists
                : RemoteDirectoryExistence.FileConflict;
        }
        catch (OperationCanceledException) { throw; }
        catch { return RemoteDirectoryExistence.Unknown; }
    }

    public async Task<RemoteFileExistence> CheckItemExistsThreeStateAsync(string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
    {
        var st = await CheckFileExistsThreeStateAsync(remotePath, isManagedInternalTempFile, ct);
        return st == RemoteFileExistence.DirectoryConflict ? RemoteFileExistence.Exists : st;
    }

    public async Task<long> VerifyFileKindAndSizeAsync(string remoteDir, string remotePath, bool isManagedInternalTempFile, CancellationToken ct)
    {
        var item = await PropfindSingleAsync(remotePath, ct);
        if (item == null || item.Type != FtpObjectType.File) return -2;
        return item.Size;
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
    private readonly FtpConnectionInfo _info;
    private readonly string _endpointHost;
    private readonly string _region;
    private readonly string _configuredBucket;
    private readonly bool _useHttps;
    private HttpClient? _http;
    private bool _connected;

    public S3RemoteStorageClient(FtpConnectionInfo info)
    {
        _info = info;
        _useHttps = !info.S3UseHttp;
        _endpointHost = NormalizeEndpointHost(info.Host);
        _region = string.IsNullOrWhiteSpace(info.S3Region) ? "ap-northeast-1" : info.S3Region.Trim();
        _configuredBucket = (info.S3Bucket ?? "").Trim().Trim('/');
    }

    public bool IsConnected => _connected && _http != null;
    public string EstablishedProtocolSummary => string.IsNullOrEmpty(_configuredBucket)
        ? $"Amazon S3 ({_region})"
        : $"Amazon S3 ({_region} / {_configuredBucket})";
    public FtpEncryptionMode? EstablishedFtpEncryptionMode => null;

    internal static string NormalizeEndpointHost(string rawHost)
        => WebDavRemoteStorageClient.NormalizeHostOnly(rawHost);

    internal static (string Bucket, string Key) SplitVirtualPath(string remotePath, string configuredBucket)
    {
        string exact = FtpTransferEngine.ValidateExactRemotePath(remotePath);
        string trimmed = exact.TrimStart('/');
        if (!string.IsNullOrWhiteSpace(configuredBucket))
        {
            return (configuredBucket.Trim().Trim('/'), trimmed);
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
        return (trimmed[..slash], trimmed[(slash + 1)..]);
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
        var items = new List<FtpListItem>();
        if (string.IsNullOrWhiteSpace(xml)) return (items, false, null);

        var doc = XDocument.Parse(xml);
        string normPrefix = string.IsNullOrEmpty(currentPrefix) ? "" : (currentPrefix.EndsWith('/') ? currentPrefix : currentPrefix + "/");
        string fullBasePrefix = includeBucketInFullName ? $"/{bucket}" : "";

        foreach (var cp in doc.Descendants().Where(e => e.Name.LocalName == "CommonPrefixes"))
        {
            string? p = cp.Elements().FirstOrDefault(e => e.Name.LocalName == "Prefix")?.Value;
            if (string.IsNullOrWhiteSpace(p)) continue;
            string trimmed = p.TrimEnd('/');
            string relName = !string.IsNullOrEmpty(normPrefix) && trimmed.StartsWith(normPrefix, StringComparison.Ordinal)
                ? trimmed[normPrefix.Length..]
                : trimmed;
            if (string.IsNullOrEmpty(relName)) continue;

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
            if (key.EndsWith('/')) continue;

            string relName = !string.IsNullOrEmpty(normPrefix) && key.StartsWith(normPrefix, StringComparison.Ordinal)
                ? key[normPrefix.Length..]
                : key;
            if (string.IsNullOrEmpty(relName) || relName.Contains('/')) continue;

            long size = 0;
            string? szText = obj.Elements().FirstOrDefault(e => e.Name.LocalName == "Size")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(szText) && long.TryParse(szText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
            {
                size = Math.Max(0, parsed);
            }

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
        return (items, isTrunc, nextToken);
    }

    private HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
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
            Timeout = TimeSpan.FromMinutes(30)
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
        CancellationToken ct)
    {
        var http = _http ?? throw new IOException("Amazon S3 に接続されていません。");
        var (uri, canonicalPath) = BuildS3RequestTarget(_endpointHost, _info.Port, _useHttps, bucket, key, _info.S3ForcePathStyle, queryParams);
        using var req = new HttpRequestMessage(method, uri);
        req.Headers.UserAgent.ParseAdd("FTPDX/0.9.0");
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

        return await http.SendAsync(req, completionOption, ct);
    }

    private static async Task ThrowIfS3ErrorAsync(HttpResponseMessage resp, string context, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;

        string errBody = "";
        try { errBody = await resp.Content.ReadAsStringAsync(ct); } catch { }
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
            ? $"{(int)resp.StatusCode} {resp.ReasonPhrase}"
            : $"{(int)resp.StatusCode} {s3Code}: {s3Msg}";

        if (resp.StatusCode == HttpStatusCode.Unauthorized ||
            s3Code is "InvalidAccessKeyId" or "SignatureDoesNotMatch" or "ExpiredToken" or "InvalidToken")
        {
            throw new RemoteAuthenticationException($"Amazon S3 認証エラー ({detail}): {context}");
        }

        if (resp.StatusCode == HttpStatusCode.MovedPermanently || s3Code == "PermanentRedirect")
        {
            throw new RemoteProtocolRejectionException("301",
                $"Amazon S3 リージョンまたはエンドポイントが一致しません ({detail})。リージョン設定を確認してください: {context}");
        }

        if ((int)resp.StatusCode >= 400 && (int)resp.StatusCode < 500)
        {
            throw new RemoteProtocolRejectionException(((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture),
                $"Amazon S3 リクエスト拒否 ({detail}): {context}");
        }

        throw new IOException($"Amazon S3 サーバーエラー ({detail}): {context}");
    }

    public async Task<FtpProfile?> ConnectAsync(
        FtpConnectionInfo info,
        FtpProfile? cachedProfile,
        CancellationToken ct,
        FtpEncryptionMode? lockedEncryptionMode = null,
        Func<SftpHostKeyPromptInfo, bool>? confirmSftpHostKey = null)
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
        var (bucket, key) = SplitVirtualPath(remotePath, _configuredBucket);
        if (string.IsNullOrEmpty(bucket))
        {
            using var resp = await SendSignedAsync(HttpMethod.Get, "", "", null, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseContentRead, ct);
            await ThrowIfS3ErrorAsync(resp, "/", ct);
            string xml = await resp.Content.ReadAsStringAsync(ct);
            return ParseListBucketsXml(xml).ToArray();
        }

        string prefix = string.IsNullOrEmpty(key) ? "" : (key.EndsWith('/') ? key : key + "/");
        bool includeBucket = string.IsNullOrEmpty(_configuredBucket);
        var allItems = new List<FtpListItem>();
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
            string xml = await resp.Content.ReadAsStringAsync(ct);
            var (pageItems, isTrunc, nextTok) = ParseListObjectsV2Xml(xml, bucket, prefix, includeBucket);
            allItems.AddRange(pageItems);
            if (!isTrunc || string.IsNullOrEmpty(nextTok)) break;
            continuationToken = nextTok;
        }

        return allItems.ToArray();
    }

    private async Task<(bool Exists, long Size, DateTime ModifiedUtc)> HeadObjectAsync(string bucket, string key, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(bucket) || string.IsNullOrEmpty(key)) return (false, -1, DateTime.MinValue);
        using var resp = await SendSignedAsync(HttpMethod.Head, bucket, key, null, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return (false, -1, DateTime.MinValue);
        await ThrowIfS3ErrorAsync(resp, $"{bucket}/{key}", ct);
        long sz = resp.Content.Headers.ContentLength ?? -1;
        DateTime mod = resp.Content.Headers.LastModified?.UtcDateTime ?? DateTime.MinValue;
        return (true, sz, mod);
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
        string xml = await resp.Content.ReadAsStringAsync(ct);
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
            string xml = await resp.Content.ReadAsStringAsync(ct);
            var doc = XDocument.Parse(xml);
            foreach (var kElem in doc.Descendants().Where(e => e.Name.LocalName == "Key"))
            {
                if (!string.IsNullOrEmpty(kElem.Value)) keysToDelete.Add(kElem.Value);
            }
            bool isTrunc = string.Equals(doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "IsTruncated")?.Value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
            continuationToken = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "NextContinuationToken")?.Value;
            if (!isTrunc || string.IsNullOrEmpty(continuationToken)) break;
        }

        foreach (string objKey in keysToDelete.Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            using var delResp = await SendSignedAsync(HttpMethod.Delete, bucket, objKey, null, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseHeadersRead, ct);
            if (delResp.StatusCode != HttpStatusCode.NotFound)
            {
                await ThrowIfS3ErrorAsync(delResp, $"{bucket}/{objKey}", ct);
            }
        }
    }

    private async Task CopySingleObjectStrictAsync(string srcBucket, string srcKey, string dstBucket, string dstKey, CancellationToken ct)
    {
        string copySource = $"/{S3SigV4Signer.AwsUrlEncode(srcBucket, true)}/{S3SigV4Signer.AwsUrlEncode(srcKey, false)}";
        var extra = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["x-amz-copy-source"] = copySource
        };

        using var emptyBody = new ByteArrayContent(Array.Empty<byte>());
        using var copyResp = await SendSignedAsync(HttpMethod.Put, dstBucket, dstKey, null, S3SigV4Signer.EmptyPayloadSha256, emptyBody, extra, HttpCompletionOption.ResponseContentRead, ct);
        await ThrowIfS3ErrorAsync(copyResp, $"CopyObject {srcBucket}/{srcKey} -> {dstBucket}/{dstKey}", ct);

        string body = await copyResp.Content.ReadAsStringAsync(ct);
        if (!string.IsNullOrWhiteSpace(body) && body.Contains("<Error>", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"Amazon S3 CopyObject が内部エラーを返しました: {srcBucket}/{srcKey} -> {dstBucket}/{dstKey}");
        }

        var (dstExists, _, _) = await HeadObjectAsync(dstBucket, dstKey, ct);
        if (!dstExists)
        {
            throw new IOException($"Amazon S3 コピー後の移動先オブジェクトを確認できませんでした: {dstBucket}/{dstKey}");
        }
    }

    public async Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct)
    {
        var (srcBucket, srcKey) = SplitVirtualPath(oldRemotePath, _configuredBucket);
        var (dstBucket, dstKey) = SplitVirtualPath(newRemotePath, _configuredBucket);
        if (string.IsNullOrEmpty(srcBucket) || string.IsNullOrEmpty(srcKey) ||
            string.IsNullOrEmpty(dstBucket) || string.IsNullOrEmpty(dstKey))
        {
            throw new RemoteProtocolRejectionException("400", $"S3 オブジェクトの移動元または移動先が不正です: {oldRemotePath} -> {newRemotePath}");
        }

        var (isSingleObject, _, _) = await HeadObjectAsync(srcBucket, srcKey, ct);
        if (isSingleObject)
        {
            await CopySingleObjectStrictAsync(srcBucket, srcKey, dstBucket, dstKey, ct);
            await DeleteFileAsync(oldRemotePath, ct);
            return;
        }

        // フォルダ(プレフィックス)の改名: 配下すべてのオブジェクトを安全コピー・検証した後に元オブジェクトを削除する
        string srcPrefix = srcKey.EndsWith('/') ? srcKey : srcKey + "/";
        string dstPrefix = dstKey.EndsWith('/') ? dstKey : dstKey + "/";
        string? continuationToken = null;
        var keysToMove = new List<string>();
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
            string xml = await resp.Content.ReadAsStringAsync(ct);
            var doc = XDocument.Parse(xml);
            foreach (var kElem in doc.Descendants().Where(e => e.Name.LocalName == "Key"))
            {
                if (!string.IsNullOrEmpty(kElem.Value)) keysToMove.Add(kElem.Value);
            }
            bool isTrunc = string.Equals(doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "IsTruncated")?.Value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
            continuationToken = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "NextContinuationToken")?.Value;
            if (!isTrunc || string.IsNullOrEmpty(continuationToken)) break;
        }

        if (keysToMove.Count == 0)
        {
            throw new RemoteProtocolRejectionException("404", $"移動元の S3 オブジェクトまたはフォルダが見つかりません: {oldRemotePath}");
        }

        var distinctKeys = keysToMove.Distinct(StringComparer.Ordinal).ToList();
        foreach (string k in distinctKeys)
        {
            ct.ThrowIfCancellationRequested();
            string suffix = k.StartsWith(srcPrefix, StringComparison.Ordinal) ? k[srcPrefix.Length..] : k;
            string targetKey = dstPrefix + suffix;
            await CopySingleObjectStrictAsync(srcBucket, k, dstBucket, targetKey, ct);
        }

        foreach (string k in distinctKeys)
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

        using var uploadStream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        using var content = new ProgressStreamContent(uploadStream, totalLen, progress);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using var resp = await SendSignedAsync(HttpMethod.Put, bucket, key, null, shaHex, content, null, HttpCompletionOption.ResponseHeadersRead, ct);
        await ThrowIfS3ErrorAsync(resp, remotePath, ct);
        return FtpStatus.Success;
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

        using var resp = await SendSignedAsync(HttpMethod.Get, bucket, key, null, S3SigV4Signer.EmptyPayloadSha256, null, null, HttpCompletionOption.ResponseHeadersRead, ct);
        await ThrowIfS3ErrorAsync(resp, remotePath, ct);

        long totalLen = resp.Content.Headers.ContentLength ?? -1;
        using var netStream = await resp.Content.ReadAsStreamAsync(ct);
        using var localStream = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

        byte[] buffer = new byte[65536];
        long received = 0;
        int read;
        while ((read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            await localStream.WriteAsync(buffer.AsMemory(0, read), ct);
            received += read;
            double pct = totalLen > 0 ? Math.Min(100.0, received * 100.0 / totalLen) : 0.0;
            progress?.Report(new FtpProgress(pct, received, 0, TimeSpan.Zero, localPath, remotePath, null));
        }
        await localStream.FlushAsync(ct);
        return FtpStatus.Success;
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
