using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading.Tasks;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace FTPDX;

public interface IAppDataPathProvider
{
    string GetAppDataDirectory();
    void EnsureSecureDirectory(string path);
    void EnsureSecureFile(string path);
}

public interface ICrossProcessLock
{
    T ExecuteWithLock<T>(string lockName, string? lockDirectory, TimeSpan timeout, string timeoutMessage, Func<T> action);
    IDisposable? TryAcquireHandle(string lockName, string? lockDirectory, TimeSpan timeout);
}

public readonly record struct CredentialStorageStatus(
    string StorageKind,
    string KeyLocationDescription,
    bool IsFileFallback);

public interface ISecretProtector
{
    string Protect(string plainText);
    string Unprotect(string protectedText);
    CredentialStorageStatus GetCredentialStorageStatus()
        => new("unknown", "", false);
    bool TryUnprotect(string protectedText, out string plainText)
    {
        if (string.IsNullOrEmpty(protectedText))
        {
            plainText = "";
            return true;
        }
        plainText = Unprotect(protectedText);
        return !string.IsNullOrEmpty(plainText);
    }
}

public interface IPlatformPathService
{
    char[] GetPortableInvalidFileNameChars();
    bool IsAllowedOsSystemSymlink(string path);
    bool IsDirectoryCaseSensitive(string directoryPath);
}

public interface IStartupManager
{
    bool IsStartupEnabled();
    void SetStartupEnabled(bool enabled);
}

public interface IRecycleBinService
{
    void MoveToRecycleBin(string path);
}

/// <summary>
/// v1.0.0: Windows / macOS / Linux のプラットフォーム固有処理を集約するサービスロケータ。
/// Windows 環境では v0.9.9 と 100% 同一の挙動（%APPDATA%\FTPDX・名前付きMutex・DPAPI・レジストリ自動起動）を維持し、
/// macOS / Linux 環境では OS 標準規約（Application Support / XDG・排他ファイルロック・Keychain/libsecret+AES-256-GCM・LaunchAgents/autostart）へ自動切替する。
/// </summary>
public static class PlatformServices
{
    private static IAppDataPathProvider _appDataPaths = new DefaultAppDataPathProvider();
    private static ICrossProcessLock _crossProcessLock = CreateDefaultCrossProcessLock();
    private static ISecretProtector _secretProtector = CreateDefaultSecretProtector();
    private static IPlatformPathService _pathService = new DefaultPlatformPathService();
    private static IStartupManager _startupManager = CreateDefaultStartupManager();
    private static IRecycleBinService _recycleBin = new DefaultRecycleBinService();

    public static IAppDataPathProvider AppDataPaths
    {
        get => _appDataPaths;
        set => _appDataPaths = value ?? throw new ArgumentNullException(nameof(value));
    }

    public static ICrossProcessLock CrossProcessLock
    {
        get => _crossProcessLock;
        set => _crossProcessLock = value ?? throw new ArgumentNullException(nameof(value));
    }

    public static ISecretProtector SecretProtector
    {
        get => _secretProtector;
        set => _secretProtector = value ?? throw new ArgumentNullException(nameof(value));
    }

    public static IPlatformPathService PathService
    {
        get => _pathService;
        set => _pathService = value ?? throw new ArgumentNullException(nameof(value));
    }

    public static IStartupManager StartupManager
    {
        get => _startupManager;
        set => _startupManager = value ?? throw new ArgumentNullException(nameof(value));
    }

    public static IRecycleBinService RecycleBin
    {
        get => _recycleBin;
        set => _recycleBin = value ?? throw new ArgumentNullException(nameof(value));
    }

    internal static ICrossProcessLock CreateDefaultCrossProcessLock()
        => OperatingSystem.IsWindows()
            ? new WindowsNamedMutexCrossProcessLock()
            : new UnixFileCrossProcessLock();

    internal static ISecretProtector CreateDefaultSecretProtector()
        => OperatingSystem.IsWindows()
            ? new WindowsDpapiSecretProtector()
            : new UnixAesGcmSecretProtector();

    internal static IStartupManager CreateDefaultStartupManager()
    {
        if (OperatingSystem.IsMacOS()) return new MacOsLaunchAgentStartupManager();
        if (OperatingSystem.IsLinux()) return new LinuxXdgAutostartStartupManager();
        return new NoOpStartupManager();
    }
}

public sealed class DefaultAppDataPathProvider : IAppDataPathProvider
{
    internal static string? DirectoryOverrideForTest { get; set; }

    public string GetAppDataDirectory()
    {
        if (!string.IsNullOrWhiteSpace(DirectoryOverrideForTest))
        {
            return DirectoryOverrideForTest!;
        }

        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FTPDX");
        }

        if (OperatingSystem.IsMacOS())
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
            {
                home = Environment.GetEnvironmentVariable("HOME") ?? ".";
            }
            return Path.Combine(home, "Library", "Application Support", "FTPDX");
        }

        // Linux / FreeBSD (XDG Base Directory Specification)
        string? xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!string.IsNullOrWhiteSpace(xdgConfig) && Path.IsPathRooted(xdgConfig))
        {
            return Path.Combine(xdgConfig.Trim(), "ftpdx");
        }

        string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userHome))
        {
            userHome = Environment.GetEnvironmentVariable("HOME") ?? ".";
        }
        return Path.Combine(userHome, ".config", "ftpdx");
    }

    public void EnsureSecureDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(
                    path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch
            {
                // FAT32 / SMB 等、POSIX 権限非対応ボリュームでは無視
            }
        }
    }

    public void EnsureSecureFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(
                    path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
            }
        }
    }
}

/// <summary>
/// Windows 向けクロスプロセスロック（v0.9.9 と完全同一の Local\ 名前付き Mutex 実装）。
/// </summary>
public sealed class WindowsNamedMutexCrossProcessLock : ICrossProcessLock
{
    // v2.0.1: 本番既定の 2 つのクロスプロセス Mutex ハンドルは専用枠で常にキャッシュ保証し、
    // テストやカスタムディレクトリ由来の任意ロック名は別枠（最大 16 件）に分離して本番枠の圧迫を防止する。
    private const int MaxCachedCustomMutexHandles = 16;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Mutex> ProductionMutexes = new(StringComparer.Ordinal);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Mutex> CustomMutexes = new(StringComparer.Ordinal);

    private static bool IsReservedProductionLockName(string lockName)
        => string.Equals(lockName, @"Local\FTPDX.DownloadOwnershipMap.Lock", StringComparison.Ordinal) ||
           string.Equals(lockName, @"Local\FTPDX.RecoveryJournal.Lock", StringComparison.Ordinal);

    private static Mutex? TryGetOrCreateCachedMutex(string lockName)
    {
        bool isProd = IsReservedProductionLockName(lockName);
        var target = isProd ? ProductionMutexes : CustomMutexes;
        if (target.TryGetValue(lockName, out var existing))
        {
            return existing;
        }
        if (!isProd && target.Count >= MaxCachedCustomMutexHandles)
        {
            return null;
        }
        var created = new Mutex(false, lockName);
        if (target.TryAdd(lockName, created))
        {
            return created;
        }
        created.Dispose();
        return target.TryGetValue(lockName, out var raced) ? raced : null;
    }

    public T ExecuteWithLock<T>(string lockName, string? lockDirectory, TimeSpan timeout, string timeoutMessage, Func<T> action)
    {
        Mutex? cached = TryGetOrCreateCachedMutex(lockName);
        Mutex? transient = cached == null ? new Mutex(false, lockName) : null;
        Mutex mutex = cached ?? transient!;
        bool acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(timeout); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
            {
                throw new TimeoutException(timeoutMessage);
            }
            return action();
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
            transient?.Dispose();
        }
    }

    public IDisposable? TryAcquireHandle(string lockName, string? lockDirectory, TimeSpan timeout)
    {
        var mutex = new Mutex(false, lockName);
        bool acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(timeout); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
            {
                mutex.Dispose();
                return null;
            }
            return new MutexLockHandle(mutex);
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    private sealed class MutexLockHandle : IDisposable
    {
        private Mutex? _mutex;
        public MutexLockHandle(Mutex mutex) => _mutex = mutex;

        public void Dispose()
        {
            var m = Interlocked.Exchange(ref _mutex, null);
            if (m != null)
            {
                try { m.ReleaseMutex(); } catch { }
                try { m.Dispose(); } catch { }
            }
        }
    }
}

/// <summary>
/// macOS / Linux 向けクロスプロセスロック。
/// ・同一プロセス内の別スレッド間は再入可能 Monitor スロットで直列化（同一スレッドの再帰呼出は Windows Mutex と同様に許可）。
/// ・異プロセス間は OS カーネル管理の排他ファイルロック (FileStream + FileShare.None / flock) を使用するため、
///   プロセスクラッシュ時もカーネルが自動的にロックを解放しデッドロックを残さない。
/// </summary>
public sealed class UnixFileCrossProcessLock : ICrossProcessLock
{
    private sealed class LockSlot
    {
        public readonly object Sync = new();
        public int OwnerThreadId;
        public int RecursionCount;
        public FileStream? FileHandle;
    }

    private static readonly ConcurrentDictionary<string, LockSlot> Slots = new(StringComparer.Ordinal);

    internal static string ResolveLockFilePath(string lockName, string? lockDirectory)
    {
        string parentDir = !string.IsNullOrWhiteSpace(lockDirectory)
            ? Path.GetFullPath(lockDirectory!)
            : Path.GetFullPath(PlatformServices.AppDataPaths.GetAppDataDirectory());
        string locksDir = Path.GetFileName(parentDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Equals(".locks", StringComparison.OrdinalIgnoreCase)
            ? parentDir
            : Path.Combine(parentDir, ".locks");
        PlatformServices.AppDataPaths.EnsureSecureDirectory(locksDir);

        string safeName = SanitizeLockName(lockName);
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lockName))).ToLowerInvariant()[..10];
        return Path.GetFullPath(Path.Combine(locksDir, $"{safeName}.{hash}.lock"));
    }

    private static string SanitizeLockName(string lockName)
    {
        var sb = new StringBuilder(lockName.Length);
        foreach (char c in lockName)
        {
            sb.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        }
        string s = sb.ToString().Trim('_');
        if (s.Length > 48) s = s[..48];
        return string.IsNullOrEmpty(s) ? "ftpdx" : s;
    }

    public T ExecuteWithLock<T>(string lockName, string? lockDirectory, TimeSpan timeout, string timeoutMessage, Func<T> action)
    {
        using var handle = TryAcquireHandle(lockName, lockDirectory, timeout)
            ?? throw new TimeoutException(timeoutMessage);
        return action();
    }

    public IDisposable? TryAcquireHandle(string lockName, string? lockDirectory, TimeSpan timeout)
    {
        string lockFilePath = ResolveLockFilePath(lockName, lockDirectory);
        var slot = Slots.GetOrAdd(lockFilePath, _ => new LockSlot());
        int currentThread = Environment.CurrentManagedThreadId;
        var sw = Stopwatch.StartNew();

        bool acquiredSlot = false;
        lock (slot.Sync)
        {
            while (slot.OwnerThreadId != 0 && slot.OwnerThreadId != currentThread)
            {
                TimeSpan remaining = timeout - sw.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    return null;
                }
                int waitMs = (int)Math.Min(50, Math.Max(1, Math.Ceiling(remaining.TotalMilliseconds)));
                Monitor.Wait(slot.Sync, waitMs);
            }

            if (slot.OwnerThreadId == currentThread)
            {
                slot.RecursionCount++;
                return new SlotHandle(slot, currentThread);
            }

            slot.OwnerThreadId = currentThread;
            slot.RecursionCount = 1;
            acquiredSlot = true;
        }

        // 外側取得時のみ OS カーネル排他ファイルロックを取得
        try
        {
            while (true)
            {
                try
                {
                    var fs = new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    PlatformServices.AppDataPaths.EnsureSecureFile(lockFilePath);
                    lock (slot.Sync)
                    {
                        slot.FileHandle = fs;
                    }
                    return new SlotHandle(slot, currentThread);
                }
                catch (IOException)
                {
                    if (sw.Elapsed >= timeout)
                    {
                        ReleaseSlot(slot, currentThread);
                        return null;
                    }
                    TimeSpan remaining = timeout - sw.Elapsed;
                    int sleepMs = (int)Math.Min(15, Math.Max(1, remaining.TotalMilliseconds));
                    Thread.Sleep(sleepMs);
                }
            }
        }
        catch
        {
            if (acquiredSlot)
            {
                ReleaseSlot(slot, currentThread);
            }
            throw;
        }
    }

    private static void ReleaseSlot(LockSlot slot, int threadId)
    {
        FileStream? handleToDispose = null;
        lock (slot.Sync)
        {
            if (slot.OwnerThreadId != threadId) return;
            slot.RecursionCount--;
            if (slot.RecursionCount <= 0)
            {
                slot.RecursionCount = 0;
                slot.OwnerThreadId = 0;
                handleToDispose = slot.FileHandle;
                slot.FileHandle = null;
                Monitor.PulseAll(slot.Sync);
            }
        }
        if (handleToDispose != null)
        {
            try { handleToDispose.Dispose(); } catch { }
        }
    }

    private sealed class SlotHandle : IDisposable
    {
        private readonly LockSlot _slot;
        private readonly int _threadId;
        private int _disposed;

        public SlotHandle(LockSlot slot, int threadId)
        {
            _slot = slot;
            _threadId = threadId;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                ReleaseSlot(_slot, _threadId);
            }
        }
    }
}

/// <summary>
/// Windows 向け秘密情報保護（v0.9.9 と完全同一の DPAPI CurrentUser 実装）。
/// </summary>
public sealed class WindowsDpapiSecretProtector : ISecretProtector
{
    // 後方互換維持のため、バージョンアップ時もエントロピー値は変更しないこと
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("FTPDX.Bookmark.v0.1.0");

    public string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows DPAPI is only available on Windows.");
        }
        byte[] data = Encoding.UTF8.GetBytes(plainText);
        byte[] encrypted = ProtectWindows(data);
        return Convert.ToBase64String(encrypted);
    }

    public bool TryUnprotect(string protectedText, out string plainText)
    {
        plainText = "";
        if (string.IsNullOrEmpty(protectedText)) return true;
        if (!OperatingSystem.IsWindows()) return false;
        if (protectedText.StartsWith(UnixAesGcmSecretProtector.FormatPrefixV1, StringComparison.Ordinal) ||
            protectedText.StartsWith(UnixAesGcmSecretProtector.FormatPrefixV2, StringComparison.Ordinal))
        {
            // 他OS形式で暗号化されたブックマークが持ち込まれた場合は安全に復号失敗を返す
            return false;
        }
        try
        {
            byte[] encrypted = Convert.FromBase64String(protectedText);
            byte[] decrypted = UnprotectWindows(encrypted);
            plainText = Encoding.UTF8.GetString(decrypted);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public string Unprotect(string protectedText)
        => TryUnprotect(protectedText, out string plain) ? plain : "";

    public CredentialStorageStatus GetCredentialStorageStatus()
        => new("dpapi", "Windows DPAPI (CurrentUser)", IsFileFallback: false);

    [SupportedOSPlatform("windows")]
    private static byte[] ProtectWindows(byte[] data)
        => ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);

    [SupportedOSPlatform("windows")]
    private static byte[] UnprotectWindows(byte[] encrypted)
        => ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
}

/// <summary>
/// macOS (Keychain Security.framework) / Linux (libsecret Secret Service) 向け AES-256-GCM 秘密情報保護。
/// ・P1-03 (v1.1.2):
///   - 暗号文に鍵ソースと鍵IDを明示付与 (enc:v2:&lt;source&gt;:&lt;keyId8&gt;:&lt;base64&gt;) し、v1 形式とも後方互換を維持。
///   - 初回鍵生成・保存を CrossProcessLock でプロセス間直列化し、複数プロセス同時起動時の鍵上書きを完全に防止。
///   - 利用中の鍵ソースを .master.meta に永続化し、OS キーリング可否変動による無言の鍵切替を防止。
///   - TryUnprotect で復号成否を明示返却し、復号失敗時に既存暗号文を消去せず利用者へ通知可能にする。
/// ・P2-07 (v1.1.2): 外部鍵保管ツール実行は stdout/stderr 読み取りを含む全体を単一タイムアウトで制限。
/// ・P2-08 (v1.1.2): macOS Keychain は Security.framework のネイティブ API を直接 P/Invoke し、子プロセス起動引数に鍵を一切渡さない。
/// </summary>
public sealed class UnixAesGcmSecretProtector : ISecretProtector
{
    public const string FormatPrefix = "enc:v1:aesgcm:";
    public const string FormatPrefixV1 = FormatPrefix;
    public const string FormatPrefixV2 = "enc:v2:";

    public const string SourceKeychain = "kc";
    public const string SourceSecretService = "ss";
    public const string SourceKeyFile = "kf";
    public const string SourceMasterPassword = "mp";

    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Pbkdf2Iterations = 310_000;
    private static readonly byte[] AssociatedDataV1 = Encoding.UTF8.GetBytes("FTPDX.Secret.v1");
    private static readonly byte[] AssociatedDataV2 = Encoding.UTF8.GetBytes("FTPDX.Secret.v2");

    private sealed class MasterKeyMeta
    {
        public string Source { get; set; } = "";
        public string KeyId { get; set; } = "";
    }

    private readonly object _keySync = new();
    private byte[]? _cachedMasterKey;
    private string? _cachedKeySource;
    private string? _cachedKeyId;
    private string? _cachedKeyDir;
    private byte[]? _verifiedExistingKey;
    private string? _verifiedExistingKeySource;
    private string? _verifiedExistingKeyId;
    private string? _verifiedExistingKeyDir;
    private string? _masterPassword;

    internal enum KeyringLookupStatus
    {
        Found,
        NotFound,
        NotInstalled,
        ServiceUnavailable,
        ErrorOrLocked
    }

    internal readonly record struct KeyringLookupResult(KeyringLookupStatus Status, byte[]? Key = null, string Detail = "");

    internal enum KeyringStoreStatus
    {
        Stored,
        AlreadyExisted,
        Error
    }

    internal readonly record struct KeyringStoreResult(KeyringStoreStatus Status, byte[]? EffectiveKey = null, string Detail = "");

    internal string? KeyDirectoryOverrideForTest { get; set; }
    internal bool DisableOsKeyringForTest { get; set; }
    internal Func<byte[]?>? TestKeyringLoadOverride { get; set; }
    internal Func<byte[], bool>? TestKeyringStoreOverride { get; set; }
    internal Func<KeyringLookupResult>? TestKeyringLookupDetailedOverride { get; set; }
    internal Func<byte[], KeyringStoreResult>? TestKeyringStoreDetailedOverride { get; set; }
    internal Func<string, IReadOnlyList<string>, string?, int, BoundedCommandResult>? TestCommandRunnerOverride { get; set; }
    internal bool ForceLinuxKeyringPathForTest { get; set; }
    internal string? UserGlobalKeyringLockDirectoryOverrideForTest { get; set; }
    internal Func<string, (bool Ok, uint OwnerUid, bool IsDirectory, int ModeOctal)>? TestStatDirectoryOverride { get; set; }
    internal Func<uint>? TestCurrentUidOverride { get; set; }
    internal string? LinuxSecretToolAppAttributeOverrideForTest { get; set; }
    internal string? TestKeyringSourceCodeOverride { get; set; }

    private string EffectiveLinuxSecretToolAppAttribute
        => string.IsNullOrWhiteSpace(LinuxSecretToolAppAttributeOverrideForTest)
            ? "ftpdx"
            : LinuxSecretToolAppAttributeOverrideForTest!.Trim();

    public void ConfigureMasterPassword(string? password)
    {
        lock (_keySync)
        {
            _masterPassword = string.IsNullOrEmpty(password) ? null : password;
            ClearCachedKeyUnlocked();
        }
    }

    public void InvalidateCachedKey()
    {
        lock (_keySync)
        {
            ClearCachedKeyUnlocked();
        }
    }

    private void ClearCachedKeyUnlocked()
    {
        if (_cachedMasterKey != null)
        {
            CryptographicOperations.ZeroMemory(_cachedMasterKey);
            _cachedMasterKey = null;
        }
        _cachedKeySource = null;
        _cachedKeyId = null;
        _cachedKeyDir = null;

        if (_verifiedExistingKey != null)
        {
            CryptographicOperations.ZeroMemory(_verifiedExistingKey);
            _verifiedExistingKey = null;
        }
        _verifiedExistingKeySource = null;
        _verifiedExistingKeyId = null;
        _verifiedExistingKeyDir = null;
    }

    private void RecordVerifiedExistingKey(string keyDir, byte[] key, string source, string keyId)
    {
        if (key.Length != KeySize || string.IsNullOrWhiteSpace(keyId)) return;
        if (source is not (SourceKeychain or SourceSecretService or SourceKeyFile)) return;

        lock (_keySync)
        {
            if (_verifiedExistingKey != null)
            {
                CryptographicOperations.ZeroMemory(_verifiedExistingKey);
            }
            _verifiedExistingKey = (byte[])key.Clone();
            _verifiedExistingKeySource = source;
            _verifiedExistingKeyId = keyId;
            _verifiedExistingKeyDir = keyDir;
        }
    }

    private bool TryGetVerifiedExistingKeyUnlocked(
        string keyDir,
        out byte[]? key,
        out string? source,
        out string? keyId)
    {
        if (_verifiedExistingKey != null &&
            !string.IsNullOrWhiteSpace(_verifiedExistingKeySource) &&
            !string.IsNullOrWhiteSpace(_verifiedExistingKeyId) &&
            string.Equals(_verifiedExistingKeyDir, keyDir, StringComparison.Ordinal))
        {
            key = (byte[])_verifiedExistingKey.Clone();
            source = _verifiedExistingKeySource;
            keyId = _verifiedExistingKeyId;
            return true;
        }

        key = null;
        source = null;
        keyId = null;
        return false;
    }

    internal static string ComputeKeyId(byte[] key)
        => Convert.ToHexString(SHA256.HashData(key)).ToLowerInvariant()[..8];

    public string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        var (key, source, keyId) = GetOrCreateActiveMasterKey();
        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] cipher = new byte[plainBytes.Length];
        byte[] tag = new byte[TagSize];

        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plainBytes, cipher, tag, AssociatedDataV2);
        }

        byte[] payload = new byte[NonceSize + TagSize + cipher.Length];
        Buffer.BlockCopy(nonce, 0, payload, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, payload, NonceSize, TagSize);
        Buffer.BlockCopy(cipher, 0, payload, NonceSize + TagSize, cipher.Length);
        return $"{FormatPrefixV2}{source}:{keyId}:{Convert.ToBase64String(payload)}";
    }

    public string Unprotect(string protectedText)
        => TryUnprotect(protectedText, out string plain) ? plain : "";

    /// <summary>
    /// P2-05 (v1.1.10): 現在使用中または既定で使用される認証情報マスター鍵の保存先を返す。
    /// ローカル鍵ファイル (.master.key) フォールバックを使用している場合は IsFileFallback=true と正確なファイルパスを明示する。
    /// </summary>
    public CredentialStorageStatus GetCredentialStorageStatus()
    {
        string keyDir = EffectiveKeyDir;
        string keyFilePath = Path.Combine(keyDir, ".master.key");
        string metaPath = Path.Combine(keyDir, ".master.meta");

        lock (_keySync)
        {
            if (!string.IsNullOrEmpty(_masterPassword))
            {
                return new CredentialStorageStatus(SourceMasterPassword, Path.Combine(keyDir, ".master.salt"), IsFileFallback: false);
            }

            if (!string.IsNullOrEmpty(_cachedKeySource) &&
                string.Equals(_cachedKeyDir, keyDir, StringComparison.Ordinal))
            {
                return BuildStorageStatusFromSource(_cachedKeySource!, keyDir);
            }
        }

        try
        {
            MasterKeyMeta? meta = ReadMetaOrThrowIfCorruptUnlocked(metaPath);
            if (meta != null && !string.IsNullOrWhiteSpace(meta.Source))
            {
                return BuildStorageStatusFromSource(meta.Source, keyDir);
            }
        }
        catch
        {
            return new CredentialStorageStatus("meta_error", metaPath, IsFileFallback: false);
        }

        if (File.Exists(keyFilePath))
        {
            return new CredentialStorageStatus(SourceKeyFile, keyFilePath, IsFileFallback: true);
        }

        if (DisableOsKeyringForTest)
        {
            return new CredentialStorageStatus(SourceKeyFile, keyFilePath, IsFileFallback: true);
        }

        if (ForceLinuxKeyringPathForTest || TestCommandRunnerOverride != null)
        {
            var probe = LookupLinuxSecretServiceDetailed(preferredKeyId: null);
            if (probe.Status == KeyringLookupStatus.NotInstalled ||
                (probe.Status == KeyringLookupStatus.ServiceUnavailable && !HasExistingKeyringOrLegacyEncryptedBookmarks(keyDir)))
            {
                return new CredentialStorageStatus(SourceKeyFile, keyFilePath, IsFileFallback: true);
            }
            return new CredentialStorageStatus(SourceSecretService, "Linux Secret Service (libsecret / secret-tool)", IsFileFallback: false);
        }

        if (OperatingSystem.IsMacOS())
        {
            return new CredentialStorageStatus(SourceKeychain, "macOS Keychain (jp.ftpdx.masterkey)", IsFileFallback: false);
        }

        if (OperatingSystem.IsLinux())
        {
            var probe = LookupLinuxSecretServiceDetailed(preferredKeyId: null);
            if (probe.Status == KeyringLookupStatus.NotInstalled ||
                (probe.Status == KeyringLookupStatus.ServiceUnavailable && !HasExistingKeyringOrLegacyEncryptedBookmarks(keyDir)))
            {
                return new CredentialStorageStatus(SourceKeyFile, keyFilePath, IsFileFallback: true);
            }
            return new CredentialStorageStatus(SourceSecretService, "Linux Secret Service (libsecret / secret-tool)", IsFileFallback: false);
        }

        return new CredentialStorageStatus(SourceKeyFile, keyFilePath, IsFileFallback: true);
    }

    private static CredentialStorageStatus BuildStorageStatusFromSource(string source, string keyDir)
        => source switch
        {
            SourceKeychain => new CredentialStorageStatus(SourceKeychain, "macOS Keychain (jp.ftpdx.masterkey)", IsFileFallback: false),
            SourceSecretService => new CredentialStorageStatus(SourceSecretService, "Linux Secret Service (libsecret / secret-tool)", IsFileFallback: false),
            SourceMasterPassword => new CredentialStorageStatus(SourceMasterPassword, Path.Combine(keyDir, ".master.salt"), IsFileFallback: false),
            _ => new CredentialStorageStatus(SourceKeyFile, Path.Combine(keyDir, ".master.key"), IsFileFallback: true)
        };

    public bool TryUnprotect(string protectedText, out string plainText)
    {
        plainText = "";
        if (string.IsNullOrEmpty(protectedText)) return true;

        // v2 format: enc:v2:<source>:<keyId8>:<base64>
        if (protectedText.StartsWith(FormatPrefixV2, StringComparison.Ordinal))
        {
            string rest = protectedText[FormatPrefixV2.Length..];
            int c1 = rest.IndexOf(':');
            if (c1 <= 0) return false;
            int c2 = rest.IndexOf(':', c1 + 1);
            if (c2 <= c1 + 1) return false;

            string tokenSource = rest[..c1];
            string tokenKeyId = rest[(c1 + 1)..c2];
            string b64 = rest[(c2 + 1)..];

            byte[] payload;
            try { payload = Convert.FromBase64String(b64); }
            catch { return false; }
            if (payload.Length < NonceSize + TagSize) return false;

            byte[]? key = TryResolveExistingKeyForSource(tokenSource, tokenKeyId);
            if (key == null) return false;
            if (TryDecryptAesGcm(key, payload, AssociatedDataV2, out plainText))
            {
                RecordVerifiedExistingKey(EffectiveKeyDir, key, tokenSource, ComputeKeyId(key));
                return true;
            }
            return false;
        }

        // Legacy v1 format: enc:v1:aesgcm:<base64>
        if (protectedText.StartsWith(FormatPrefixV1, StringComparison.Ordinal))
        {
            byte[] payload;
            try { payload = Convert.FromBase64String(protectedText[FormatPrefixV1.Length..]); }
            catch { return false; }
            if (payload.Length < NonceSize + TagSize) return false;

            foreach (var (candKey, candSource) in EnumerateExistingCandidateKeysForLegacyV1())
            {
                if (TryDecryptAesGcm(candKey, payload, AssociatedDataV1, out plainText))
                {
                    RecordVerifiedExistingKey(EffectiveKeyDir, candKey, candSource, ComputeKeyId(candKey));
                    return true;
                }
            }
            return false;
        }

        return false;
    }

    private static bool TryDecryptAesGcm(byte[] key, byte[] payload, byte[] aad, out string plainText)
    {
        plainText = "";
        try
        {
            var nonce = payload.AsSpan(0, NonceSize);
            var tag = payload.AsSpan(NonceSize, TagSize);
            var cipher = payload.AsSpan(NonceSize + TagSize);
            byte[] plain = new byte[cipher.Length];

            using (var aes = new AesGcm(key, TagSize))
            {
                aes.Decrypt(nonce, cipher, tag, plain, aad);
            }
            plainText = Encoding.UTF8.GetString(plain);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private string EffectiveKeyDir => !string.IsNullOrWhiteSpace(KeyDirectoryOverrideForTest)
        ? KeyDirectoryOverrideForTest!
        : PlatformServices.AppDataPaths.GetAppDataDirectory();

    private string ResolveOsKeyringSourceCode()
    {
        if (!string.IsNullOrWhiteSpace(TestKeyringSourceCodeOverride)) return TestKeyringSourceCodeOverride!;
        return OperatingSystem.IsMacOS() ? SourceKeychain : SourceSecretService;
    }

    private const string UserGlobalKeyringLockName = @"Local\FTPDX.UserGlobalKeyring.Lock";

    private static string BuildKeyLockName(string keyDir)
        => $"Local\\FTPDX.MasterKey.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(keyDir)))).ToLowerInvariant()[..12]}";

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint LinuxGetUid();

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "getuid")]
    private static extern uint MacOsGetUid();

    internal static uint GetCurrentProcessUnixUid()
    {
        if (OperatingSystem.IsLinux()) return LinuxGetUid();
        if (OperatingSystem.IsMacOS()) return MacOsGetUid();
        return 0;
    }

    private uint GetCurrentUnixUid()
    {
        if (TestCurrentUidOverride != null) return TestCurrentUidOverride();
        return GetCurrentProcessUnixUid();
    }

    /// <summary>
    /// P1 (v1.1.6): GNU stat (`-c %u:%f` 16進 st_mode) および BSD/macOS stat (`-f %u:%p` 8進 st_mode) の
    /// 数値モード出力から所有者 UID・ディレクトリ種別 (S_IFMT == S_IFDIR / 0x4000)・権限ビット (0xFFF) を
    /// ロケール非依存で厳密解析する。`%F` 等の翻訳される文字列に一切依存しない。
    /// </summary>
    internal static bool TryParseStatNumericOutput(
        string? output,
        bool modeIsHex,
        out uint ownerUid,
        out bool isDirectory,
        out int permBits)
    {
        ownerUid = 0;
        isDirectory = false;
        permBits = 0;
        if (string.IsNullOrWhiteSpace(output)) return false;

        string[] parts = output.Trim().Split(':');
        if (parts.Length != 2) return false;
        if (!uint.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ownerUid))
        {
            return false;
        }

        uint rawMode;
        try
        {
            rawMode = Convert.ToUInt32(parts[1].Trim(), modeIsHex ? 16 : 8);
        }
        catch
        {
            return false;
        }

        const uint sIfmtMask = 0xF000;  // 0170000 octal
        const uint sIfdirVal = 0x4000;  // 0040000 octal
        isDirectory = (rawMode & sIfmtMask) == sIfdirVal;
        permBits = (int)(rawMode & 0xFFF);
        return true;
    }

    internal static (bool Ok, uint OwnerUid, bool IsDirectory, int ModeOctal) StatDirectoryNoFollowStatic(string dirPath)
    {
        if (OperatingSystem.IsWindows())
        {
            return (Directory.Exists(dirPath), 0, Directory.Exists(dirPath), 0x1C0);
        }

        bool isMac = OperatingSystem.IsMacOS();
        string[] args = isMac
            ? new[] { "-f", "%u:%p", dirPath }
            : new[] { "-c", "%u:%f", dirPath };

        var r = TryRunCommandDetailed("stat", args, null, 2000, forceCLocale: true);
        if (!r.Started || r.TimedOut || r.ExitCode != 0)
        {
            return (false, 0, false, 0);
        }

        if (!TryParseStatNumericOutput(r.StdOut, modeIsHex: !isMac, out uint uid, out bool isDir, out int permBits))
        {
            return (false, 0, false, 0);
        }
        return (true, uid, isDir, permBits);
    }

    internal (bool Ok, uint OwnerUid, bool IsDirectory, int ModeOctal) StatDirectoryNoFollow(string dirPath)
    {
        if (TestStatDirectoryOverride != null)
        {
            return TestStatDirectoryOverride(dirPath);
        }
        return StatDirectoryNoFollowStatic(dirPath);
    }

    private bool IsVerifiedUserPrivateBaseDirectory(string candidateDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(candidateDir) || !Path.IsPathRooted(candidateDir)) return false;
            string full = Path.GetFullPath(candidateDir.Trim());
            if (!Directory.Exists(full)) return false;
            FtpTransferEngine.ValidateNoReparsePointFromRoot(full);
            if (!OperatingSystem.IsWindows())
            {
                var st = StatDirectoryNoFollow(full);
                if (!st.Ok || !st.IsDirectory) return false;
                if (st.OwnerUid != GetCurrentUnixUid()) return false;
                // グループ／その他ユーザーに一切権限がない (0700) ことを確認
                if ((st.ModeOctal & 0x3F) != 0) return false; // 0x3F == 0077 octal
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveUserPrivateHomeRoot()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Environment.GetEnvironmentVariable("HOME") ?? "";
        }
        if (string.IsNullOrWhiteSpace(home) || !Path.IsPathRooted(home))
        {
            throw new InvalidOperationException("ユーザー専用ホームディレクトリを解決できないため、安全のためキーリングロックの作成を中止しました。");
        }
        return Path.GetFullPath(home.Trim());
    }

    /// <summary>
    /// P2-02 (v1.1.5): 共有 /tmp には一切退避せず、所有者と 0700 権限を検証可能なユーザー専用ディレクトリのみをロック先に使用する。
    /// ・Linux: 所有者・0700 権限・非シンボリックリンクが確認できた XDG_RUNTIME_DIR を優先し、
    ///   利用不可時は XDG_STATE_HOME または ~/.local/state/ftpdx/keyring-locks へ配置する。
    /// ・macOS: ~/Library/Application Support/FTPDX/.keyring-locks を使用する。
    /// </summary>
    internal string ResolveUserGlobalKeyringLockDirectory()
    {
        if (!string.IsNullOrWhiteSpace(UserGlobalKeyringLockDirectoryOverrideForTest))
        {
            return Path.GetFullPath(UserGlobalKeyringLockDirectoryOverrideForTest!);
        }

        if (OperatingSystem.IsWindows())
        {
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localApp))
            {
                localApp = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            }
            return Path.Combine(localApp, "FTPDX", "keyring-locks");
        }

        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(ResolveUserPrivateHomeRoot(), "Library", "Application Support", "FTPDX", ".keyring-locks");
        }

        // Linux / Unix: 1) 所有者・0700・非リンクが検証できた XDG_RUNTIME_DIR
        string? xdgRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(xdgRuntime) && IsVerifiedUserPrivateBaseDirectory(xdgRuntime))
        {
            return Path.Combine(Path.GetFullPath(xdgRuntime.Trim()), "ftpdx-keyring-locks");
        }

        // 2) XDG_STATE_HOME (ルート指定かつ既存時は非リンク・同一所有者のみ許可)
        string? xdgState = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (!string.IsNullOrWhiteSpace(xdgState) && Path.IsPathRooted(xdgState))
        {
            string fullState = Path.GetFullPath(xdgState.Trim());
            bool stateAcceptable = true;
            if (Directory.Exists(fullState))
            {
                try
                {
                    FtpTransferEngine.ValidateNoReparsePointFromRoot(fullState);
                    var st = StatDirectoryNoFollow(fullState);
                    if (!st.Ok || !st.IsDirectory || st.OwnerUid != GetCurrentUnixUid()) stateAcceptable = false;
                }
                catch { stateAcceptable = false; }
            }
            if (stateAcceptable)
            {
                return Path.Combine(fullState, "ftpdx", "keyring-locks");
            }
        }

        // 3) ユーザー専用ホーム配下 (~/.local/state/ftpdx/keyring-locks) — 共有一時ディレクトリ (/tmp) には決して退避しない
        return Path.Combine(ResolveUserPrivateHomeRoot(), ".local", "state", "ftpdx", "keyring-locks");
    }

    internal void EnsureUserPrivateLockDirectoryStrict(string lockDir)
    {
        if (string.IsNullOrWhiteSpace(lockDir))
        {
            throw new ArgumentException("Lock directory path must not be empty.", nameof(lockDir));
        }

        string fullDir = Path.GetFullPath(lockDir);
        FtpTransferEngine.ValidateNoReparsePointFromRoot(fullDir);
        Directory.CreateDirectory(fullDir);
        FtpTransferEngine.ValidateNoReparsePointFromRoot(fullDir);

        if (!OperatingSystem.IsWindows() || TestStatDirectoryOverride != null)
        {
            var st = StatDirectoryNoFollow(fullDir);
            if (!st.Ok || !st.IsDirectory)
            {
                throw new UnauthorizedAccessException($"ユーザー専用ロックディレクトリ ({fullDir}) の所有者・種別を検証できないため処理を中止しました。");
            }
            uint expectedUid = GetCurrentUnixUid();
            if (st.OwnerUid != expectedUid)
            {
                throw new UnauthorizedAccessException($"ロックディレクトリ ({fullDir}) の所有者 UID={st.OwnerUid} が現在のユーザー UID={expectedUid} と一致しないため処理を中止しました。");
            }

            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode requiredMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                File.SetUnixFileMode(fullDir, requiredMode);
                UnixFileMode actualMode = File.GetUnixFileMode(fullDir);
                const UnixFileMode forbiddenMask =
                    UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
                if ((actualMode & forbiddenMask) != 0 || (actualMode & requiredMode) != requiredMode)
                {
                    throw new UnauthorizedAccessException($"ロックディレクトリ ({fullDir}) に 0700 権限を強制できないため処理を中止しました (actual={actualMode})。");
                }
            }
            else if ((st.ModeOctal & 0x3F) != 0)
            {
                throw new UnauthorizedAccessException($"ロックディレクトリ ({fullDir}) に他ユーザー権限 (mode={Convert.ToString(st.ModeOctal, 8)}) が付与されているため処理を中止しました。");
            }
        }
    }

    private (byte[] Key, string Source, string KeyId) GetOrCreateActiveMasterKey()
    {
        string keyDir = EffectiveKeyDir;

        lock (_keySync)
        {
            if (_cachedMasterKey != null &&
                _cachedKeySource != null &&
                _cachedKeyId != null &&
                string.Equals(_cachedKeyDir, keyDir, StringComparison.Ordinal))
            {
                return (_cachedMasterKey, _cachedKeySource, _cachedKeyId);
            }

            if (!string.IsNullOrEmpty(_masterPassword))
            {
                byte[] derived = ExecuteWithKeyLock(keyDir, () => DeriveKeyFromPasswordLocked(keyDir, _masterPassword!));
                string kid = ComputeKeyId(derived);
                _cachedMasterKey = (byte[])derived.Clone();
                _cachedKeySource = SourceMasterPassword;
                _cachedKeyId = kid;
                _cachedKeyDir = keyDir;
                return (_cachedMasterKey, SourceMasterPassword, kid);
            }

            var resolved = ExecuteWithKeyLock(keyDir, () => LoadOrInitializePersistentMasterKeyLocked(keyDir));
            _cachedMasterKey = (byte[])resolved.Key.Clone();
            _cachedKeySource = resolved.Source;
            _cachedKeyId = resolved.KeyId;
            _cachedKeyDir = keyDir;
            return (_cachedMasterKey, resolved.Source, resolved.KeyId);
        }
    }

    private T ExecuteWithKeyLock<T>(string keyDir, Func<T> action)
    {
        // P1 (v1.1.4): OS キーリングは同一ユーザー内の別設定ディレクトリ間でも共有されるため、
        // 常に「ユーザー共通キーリングロック -> 設定ディレクトリ別ロック」の固定順で排他取得する。
        PlatformServices.AppDataPaths.EnsureSecureDirectory(keyDir);
        if (!DisableOsKeyringForTest)
        {
            string globalLockDir = ResolveUserGlobalKeyringLockDirectory();
            EnsureUserPrivateLockDirectoryStrict(globalLockDir);
            string innerLocksDir = Path.Combine(globalLockDir, ".locks");
            EnsureUserPrivateLockDirectoryStrict(innerLocksDir);
            return PlatformServices.CrossProcessLock.ExecuteWithLock(
                UserGlobalKeyringLockName,
                globalLockDir,
                TimeSpan.FromSeconds(10),
                "ユーザー共通キーリングの排他ロックを10秒以内に取得できませんでした。",
                () => PlatformServices.CrossProcessLock.ExecuteWithLock(
                    BuildKeyLockName(keyDir),
                    keyDir,
                    TimeSpan.FromSeconds(10),
                    "マスター鍵ストアの排他ロックを10秒以内に取得できませんでした。",
                    action));
        }

        return PlatformServices.CrossProcessLock.ExecuteWithLock(
            BuildKeyLockName(keyDir),
            keyDir,
            TimeSpan.FromSeconds(10),
            "マスター鍵ストアの排他ロックを10秒以内に取得できませんでした。",
            action);
    }

    private (byte[] Key, string Source, string KeyId) LoadOrInitializePersistentMasterKeyLocked(string keyDir)
    {
        string metaPath = Path.Combine(keyDir, ".master.meta");
        // P1-01 (v1.1.3): .master.meta が存在するのに読み取れない・破損している場合は「未作成」と扱わず即座に安全停止する
        MasterKeyMeta? meta = ReadMetaOrThrowIfCorruptUnlocked(metaPath);

        // 1) 既にメタデータで鍵ソースが確定している場合は、必ず同一ソースを優先（無言切替を禁止）
        if (meta != null && !string.IsNullOrWhiteSpace(meta.Source))
        {
            if (meta.Source is SourceKeychain or SourceSecretService)
            {
                var krLookup = LookupKeyringKeyDetailed(meta.KeyId);
                if (krLookup.Status == KeyringLookupStatus.Found && krLookup.Key != null &&
                    (string.IsNullOrEmpty(meta.KeyId) || string.Equals(ComputeKeyId(krLookup.Key), meta.KeyId, StringComparison.OrdinalIgnoreCase)))
                {
                    return (krLookup.Key, meta.Source, ComputeKeyId(krLookup.Key));
                }
                throw new InvalidOperationException(
                    $"OS キーリング ({meta.Source}) に保存済みのマスター鍵 (ID={meta.KeyId}) を読み込めませんでした ({krLookup.Status}: {krLookup.Detail})。キーリングのロック解除状態を確認してください。");
            }

            if (meta.Source == SourceKeyFile)
            {
                byte[]? existingFileKey = TryReadExistingPrivateKeyFile(keyDir);
                if (existingFileKey != null && (string.IsNullOrEmpty(meta.KeyId) || string.Equals(ComputeKeyId(existingFileKey), meta.KeyId, StringComparison.OrdinalIgnoreCase)))
                {
                    return (existingFileKey, SourceKeyFile, ComputeKeyId(existingFileKey));
                }
                throw new InvalidOperationException(
                    $"保存済みのマスター鍵ファイル (ID={meta.KeyId}) を読み込めませんでした。既存認証情報保護のため新規鍵の上書き生成を中止しました。");
            }

            throw new InvalidDataException($"マスター鍵メタデータのソース指定が不正です ({meta.Source})。既存認証情報保護のため鍵生成を中止しました。");
        }

        // 2) メタ未作成の既存環境（v1.0.0〜v1.1.1 移行）: 既存 .master.key があれば確認（破損時は安全停止）
        string keyFilePath = Path.Combine(keyDir, ".master.key");
        if (File.Exists(keyFilePath))
        {
            byte[]? existingFile = TryReadExistingPrivateKeyFile(keyDir);
            if (existingFile == null)
            {
                throw new InvalidDataException($"既存のマスター鍵ファイル ({keyFilePath}) を読み込めないため、新規鍵の生成・上書きを中止しました。");
            }
            string kid = ComputeKeyId(existingFile);
            SaveMetaAtomicUnlocked(metaPath, SourceKeyFile, kid);
            return (existingFile, SourceKeyFile, kid);
        }

        bool canUseKeyring = !DisableOsKeyringForTest &&
            (ForceLinuxKeyringPathForTest || TestCommandRunnerOverride != null || TestKeyringLookupDetailedOverride != null || TestKeyringLoadOverride != null || string.IsNullOrWhiteSpace(KeyDirectoryOverrideForTest));
        if (canUseKeyring)
        {
            // P1-01 (v1.1.3): キーリングの「不存在 (NotFound)」と「取得失敗／ロック (ErrorOrLocked)」を厳密分離する
            var krLookup = LookupKeyringKeyDetailed();
            if (krLookup.Status == KeyringLookupStatus.Found && krLookup.Key != null)
            {
                string src = ResolveOsKeyringSourceCode();
                string kid = ComputeKeyId(krLookup.Key);
                SaveMetaAtomicUnlocked(metaPath, src, kid);
                return (krLookup.Key, src, kid);
            }

            if (krLookup.Status == KeyringLookupStatus.ErrorOrLocked)
            {
                // P2-01 (v1.1.7): 移行時 (.master.meta 未作成) でも、このセッションで復号により
                // 暗号学的に検証済みの既存キーリング鍵があり、かつ現在もキーリングから直接再取得できる場合は
                // 新規鍵を一切生成せずその検証済み既存鍵を再利用・メタ確定する。
                if (TryGetVerifiedExistingKeyUnlocked(keyDir, out byte[]? verifiedKey, out string? verifiedSource, out string? verifiedKeyId) &&
                    verifiedKey != null &&
                    verifiedSource is SourceKeychain or SourceSecretService &&
                    !string.IsNullOrEmpty(verifiedKeyId))
                {
                    var verifiedLookup = LookupKeyringKeyDetailed(verifiedKeyId);
                    if (verifiedLookup.Status == KeyringLookupStatus.Found &&
                        verifiedLookup.Key != null &&
                        string.Equals(ComputeKeyId(verifiedLookup.Key), verifiedKeyId, StringComparison.OrdinalIgnoreCase))
                    {
                        SaveMetaAtomicUnlocked(metaPath, verifiedSource, verifiedKeyId);
                        return (verifiedLookup.Key, verifiedSource, verifiedKeyId);
                    }
                }

                // 検証済み既存鍵がない場合は、新規鍵の生成・上書きを防ぐためフェイルクローズで安全停止する
                throw new InvalidOperationException(
                    $"OS キーリングの状態確認に失敗したため、既存の認証鍵を上書き保護する目的で保存を中止しました ({krLookup.Detail})。キーリングをロック解除してから再試行してください。");
            }

            if (krLookup.Status == KeyringLookupStatus.NotFound)
            {
                // 確認済み不存在のみ新規生成を許可。重複競合 (AlreadyExisted) 時は上書きせず既存鍵を再取得する
                byte[] created = RandomNumberGenerator.GetBytes(KeySize);
                var storeRes = StoreKeyringKeyIfAbsentDetailed(created);
                if (storeRes.Status is KeyringStoreStatus.Stored or KeyringStoreStatus.AlreadyExisted && storeRes.EffectiveKey != null)
                {
                    string src = ResolveOsKeyringSourceCode();
                    string kid = ComputeKeyId(storeRes.EffectiveKey);
                    SaveMetaAtomicUnlocked(metaPath, src, kid);
                    return (storeRes.EffectiveKey, src, kid);
                }

                throw new InvalidOperationException(
                    $"OS キーリングへのマスター鍵登録に失敗しました ({storeRes.Detail})。既存の認証情報保護のためローカル鍵ファイルへの無言切替を中止しました。");
            }

            if (krLookup.Status == KeyringLookupStatus.ServiceUnavailable)
            {
                // P2-06 (v1.1.12): secret-tool CLI は導入済みでも Secret Service デーモン自体が利用できない環境
                // （ヘッドレス / 非 GNOME・KWallet セッション等）では、既存の Secret Service / 旧 v1 暗号化
                // ブックマークが存在しない初回保存に限って 0600 鍵ファイルへ安全フォールバックする。
                if (HasExistingKeyringOrLegacyEncryptedBookmarks(keyDir))
                {
                    throw new InvalidOperationException(
                        $"OS キーリング (Secret Service) に接続できず、既存の暗号化ブックマークが存在するためローカル鍵ファイルへの無言切替を中止しました ({krLookup.Detail})。");
                }
                // 初回保存として 3) の 0600 鍵ファイル生成へ安全フォールバック
            }
            // KeyringLookupStatus.NotInstalled / 初回 ServiceUnavailable は 0600 鍵ファイルへ安全フォールバック
        }

        // 3) OS キーリング非導入／初回利用不可環境（またはテストで無効化時）: 排他ロック内で 0600 鍵ファイルを初回生成（既存上書き禁止）
        byte[] fileKey = CreatePrivateKeyFileIfAbsentLocked(keyDir);
        string fileKid = ComputeKeyId(fileKey);
        SaveMetaAtomicUnlocked(metaPath, SourceKeyFile, fileKid);
        return (fileKey, SourceKeyFile, fileKid);
    }

    private byte[]? TryResolveExistingKeyForSource(string tokenSource, string expectedKeyId)
    {
        string keyDir = EffectiveKeyDir;
        lock (_keySync)
        {
            if (_cachedMasterKey != null &&
                string.Equals(_cachedKeyDir, keyDir, StringComparison.Ordinal) &&
                string.Equals(_cachedKeySource, tokenSource, StringComparison.Ordinal) &&
                string.Equals(_cachedKeyId, expectedKeyId, StringComparison.OrdinalIgnoreCase))
            {
                return _cachedMasterKey;
            }
        }

        byte[]? candidate = tokenSource switch
        {
            SourceMasterPassword => !string.IsNullOrEmpty(_masterPassword)
                ? TryDeriveExistingPasswordKey(keyDir, _masterPassword!)
                : null,
            SourceKeyFile => TryReadExistingPrivateKeyFile(keyDir),
            SourceKeychain or SourceSecretService => (!DisableOsKeyringForTest &&
                (ForceLinuxKeyringPathForTest || TestCommandRunnerOverride != null || TestKeyringLookupDetailedOverride != null || TestKeyringLoadOverride != null || string.IsNullOrWhiteSpace(KeyDirectoryOverrideForTest)))
                ? (LookupKeyringKeyDetailed(expectedKeyId) is { Status: KeyringLookupStatus.Found, Key: { } foundKr } ? foundKr : null)
                : null,
            _ => null
        };

        if (candidate == null) return null;
        if (!string.IsNullOrEmpty(expectedKeyId) &&
            !string.Equals(ComputeKeyId(candidate), expectedKeyId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return candidate;
    }

    private IEnumerable<(byte[] Key, string Source)> EnumerateExistingCandidateKeysForLegacyV1()
    {
        string keyDir = EffectiveKeyDir;
        if (!string.IsNullOrEmpty(_masterPassword))
        {
            byte[]? pwKey = TryDeriveExistingPasswordKey(keyDir, _masterPassword!);
            if (pwKey != null) yield return (pwKey, SourceMasterPassword);
        }
        if (!DisableOsKeyringForTest && (ForceLinuxKeyringPathForTest || TestCommandRunnerOverride != null || TestKeyringLookupDetailedOverride != null || TestKeyringLoadOverride != null || string.IsNullOrWhiteSpace(KeyDirectoryOverrideForTest)))
        {
            string krSource = ResolveOsKeyringSourceCode();
            foreach (byte[] krKey in EnumerateAllExistingKeyringKeys())
            {
                yield return (krKey, krSource);
            }
        }
        byte[]? fileKey = TryReadExistingPrivateKeyFile(keyDir);
        if (fileKey != null) yield return (fileKey, SourceKeyFile);
    }

    private static MasterKeyMeta? ReadMetaOrThrowIfCorruptUnlocked(string metaPath)
    {
        if (!File.Exists(metaPath)) return null;
        try
        {
            string json = File.ReadAllText(metaPath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<MasterKeyMeta>(json);
            if (parsed == null || string.IsNullOrWhiteSpace(parsed.Source))
            {
                throw new InvalidDataException($"マスター鍵メタデータ ({metaPath}) の内容が空または不正です。");
            }
            return parsed;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidDataException(
                $"マスター鍵メタデータ ({metaPath}) を読み取れないため、既存の認証鍵保護のため処理を中止しました: {ex.Message}",
                ex);
        }
    }

    private static void SaveMetaAtomicUnlocked(string metaPath, string source, string keyId)
    {
        string tmp = $"{metaPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            string json = JsonSerializer.Serialize(new MasterKeyMeta { Source = source, KeyId = keyId });
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            PlatformServices.AppDataPaths.EnsureSecureFile(tmp);
            File.Move(tmp, metaPath, overwrite: true);
            PlatformServices.AppDataPaths.EnsureSecureFile(metaPath);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static byte[]? TryDeriveExistingPasswordKey(string keyDir, string password)
    {
        string saltPath = Path.Combine(keyDir, ".master.salt");
        if (!File.Exists(saltPath)) return null;
        try
        {
            byte[] salt = File.ReadAllBytes(saltPath);
            if (salt.Length < 16) return null;
            return Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password),
                salt,
                Pbkdf2Iterations,
                HashAlgorithmName.SHA256,
                KeySize);
        }
        catch
        {
            return null;
        }
    }

    private static byte[] DeriveKeyFromPasswordLocked(string keyDir, string password)
    {
        PlatformServices.AppDataPaths.EnsureSecureDirectory(keyDir);
        string saltPath = Path.Combine(keyDir, ".master.salt");
        byte[] salt;
        if (File.Exists(saltPath))
        {
            byte[] raw = File.ReadAllBytes(saltPath);
            salt = raw.Length >= 16 ? raw : throw new InvalidDataException("Master password salt file is corrupted.");
        }
        else
        {
            salt = RandomNumberGenerator.GetBytes(16);
            string tmp = $"{saltPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(tmp, salt);
            PlatformServices.AppDataPaths.EnsureSecureFile(tmp);
            File.Move(tmp, saltPath, overwrite: false);
            PlatformServices.AppDataPaths.EnsureSecureFile(saltPath);
        }

        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            KeySize);
    }

    private static byte[]? TryReadExistingPrivateKeyFile(string keyDir)
    {
        try
        {
            string keyPath = Path.Combine(keyDir, ".master.key");
            if (!File.Exists(keyPath)) return null;
            string hex = File.ReadAllText(keyPath, Encoding.UTF8).Trim();
            byte[] parsed = Convert.FromHexString(hex);
            if (parsed.Length != KeySize) return null;
            PlatformServices.AppDataPaths.EnsureSecureFile(keyPath);
            return parsed;
        }
        catch
        {
            return null;
        }
    }

    private static byte[] CreatePrivateKeyFileIfAbsentLocked(string keyDir)
    {
        PlatformServices.AppDataPaths.EnsureSecureDirectory(keyDir);
        string keyPath = Path.Combine(keyDir, ".master.key");
        byte[]? existing = TryReadExistingPrivateKeyFile(keyDir);
        if (existing != null) return existing;
        if (File.Exists(keyPath))
        {
            throw new InvalidDataException($"既存のマスター鍵ファイル ({keyPath}) が破損しているため、上書き生成を中止しました。");
        }

        byte[] newKey = RandomNumberGenerator.GetBytes(KeySize);
        string tmp = $"{keyPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, Convert.ToHexString(newKey), new UTF8Encoding(false));
            PlatformServices.AppDataPaths.EnsureSecureFile(tmp);
            File.Move(tmp, keyPath, overwrite: false);
            PlatformServices.AppDataPaths.EnsureSecureFile(keyPath);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            byte[]? raced = TryReadExistingPrivateKeyFile(keyDir);
            if (raced != null) return raced;
            throw;
        }
        return newKey;
    }

    private BoundedCommandResult RunKeyringCommand(string fileName, IReadOnlyList<string> args, string? stdinText, int timeoutMs = 3000)
        => TestCommandRunnerOverride != null
            ? TestCommandRunnerOverride(fileName, args, stdinText, timeoutMs)
            : TryRunCommandDetailed(fileName, args, stdinText, timeoutMs);

    private KeyringLookupResult LookupKeyringKeyDetailed(string? preferredKeyId = null)
    {
        if (TestKeyringLookupDetailedOverride != null)
        {
            return TestKeyringLookupDetailedOverride();
        }
        if (TestKeyringLoadOverride != null)
        {
            byte[]? legacy = TestKeyringLoadOverride();
            return legacy != null
                ? new KeyringLookupResult(KeyringLookupStatus.Found, legacy)
                : new KeyringLookupResult(KeyringLookupStatus.NotFound);
        }

        if (ForceLinuxKeyringPathForTest || TestCommandRunnerOverride != null)
        {
            return LookupLinuxSecretServiceDetailed(preferredKeyId);
        }

        if (OperatingSystem.IsMacOS())
        {
            return MacOsNativeKeychain.FindMasterKeyDetailed();
        }

        if (OperatingSystem.IsLinux())
        {
            return LookupLinuxSecretServiceDetailed(preferredKeyId);
        }

        return new KeyringLookupResult(KeyringLookupStatus.NotInstalled, null, "No OS keyring on this platform");
    }

    private KeyringStoreResult StoreKeyringKeyIfAbsentDetailed(byte[] key)
    {
        if (TestKeyringStoreDetailedOverride != null)
        {
            return TestKeyringStoreDetailedOverride(key);
        }
        if (TestKeyringStoreOverride != null)
        {
            return TestKeyringStoreOverride(key)
                ? new KeyringStoreResult(KeyringStoreStatus.Stored, key)
                : new KeyringStoreResult(KeyringStoreStatus.Error, null, "Test store override returned false");
        }

        if (ForceLinuxKeyringPathForTest || TestCommandRunnerOverride != null)
        {
            return StoreLinuxSecretServiceKeyIfAbsentDetailed(key);
        }

        if (OperatingSystem.IsMacOS())
        {
            return MacOsNativeKeychain.AddMasterKeyIfAbsentDetailed(key);
        }

        if (OperatingSystem.IsLinux())
        {
            return StoreLinuxSecretServiceKeyIfAbsentDetailed(key);
        }

        return new KeyringStoreResult(KeyringStoreStatus.Error, null, "Unsupported platform for keyring store");
    }

    /// <summary>
    /// P1 (v1.1.4): Linux Secret Service (libsecret / secret-tool) への非破壊・競合耐性のある初回鍵登録。
    /// ・常に一意の key_id 属性付き (application=ftpdx, purpose=masterkey, key_id=&lt;keyId8&gt;) で登録するため、
    ///   旧版 (key_id なし) または他プロセスが並行登録した別 key_id の既存項目を絶対に上書き置換しない。
    /// ・登録直後に必ず Secret Service を再照会して正規の保存済み鍵を再取得・検証してから返却し、
    ///   メタデータ確定前に別プロセスとの競合があっても既存の先着鍵へ収束させる。
    /// </summary>
    private KeyringStoreResult StoreLinuxSecretServiceKeyIfAbsentDetailed(byte[] key)
    {
        var preCheck = LookupLinuxSecretServiceDetailed(preferredKeyId: null);
        if (preCheck.Status == KeyringLookupStatus.Found && preCheck.Key != null)
        {
            return new KeyringStoreResult(KeyringStoreStatus.AlreadyExisted, preCheck.Key, "Existing key found before store");
        }
        if (preCheck.Status != KeyringLookupStatus.NotFound)
        {
            return new KeyringStoreResult(KeyringStoreStatus.Error, null, preCheck.Detail);
        }

        string newKeyId = ComputeKeyId(key);
        string hex = Convert.ToHexString(key);
        var storeCmd = RunKeyringCommand(
            "secret-tool",
            new[] { "store", $"--label=FTPDX Master Key ({newKeyId})", "application", EffectiveLinuxSecretToolAppAttribute, "purpose", "masterkey", "key_id", newKeyId },
            hex,
            3000);
        if (!storeCmd.Started || storeCmd.TimedOut || storeCmd.ExitCode != 0)
        {
            return new KeyringStoreResult(
                KeyringStoreStatus.Error,
                null,
                $"secret-tool store failed (exit={storeCmd.ExitCode}, timedOut={storeCmd.TimedOut}, err={storeCmd.StdErr.Trim()})");
        }

        // 保存直後に Secret Service から再取得して実保存と正規鍵（先着または旧版）を検証する
        var postRead = LookupLinuxSecretServiceDetailed(preferredKeyId: null);
        if (postRead.Status == KeyringLookupStatus.Found && postRead.Key != null)
        {
            string effectiveKeyId = ComputeKeyId(postRead.Key);
            bool won = string.Equals(effectiveKeyId, newKeyId, StringComparison.OrdinalIgnoreCase);
            return new KeyringStoreResult(
                won ? KeyringStoreStatus.Stored : KeyringStoreStatus.AlreadyExisted,
                postRead.Key,
                won ? "Stored and verified via post-store lookup" : $"Adopted canonical existing key ({effectiveKeyId}) after concurrent store");
        }

        return new KeyringStoreResult(
            KeyringStoreStatus.Error,
            null,
            $"Post-store verification lookup failed ({postRead.Status}: {postRead.Detail})");
    }

    internal sealed record SecretToolSearchEntry(
        string ItemPath,
        string? KeyId,
        long CreatedUtcTicks,
        byte[]? SecretKey,
        bool HasSecretField);

    /// <summary>
    /// P1 (v1.1.5): libsecret の `secret-tool search --all` は正常終了時も項目の `attribute.* = ...` 行を
    /// 標準エラー出力 (stderr) へ出力する。通常の属性行をエラーと誤認せず、実際のエラーメッセージだけを厳密抽出する。
    /// </summary>
    internal static bool HasRealSecretToolStdErr(string? stdErr, out string realErrorMessage)
    {
        realErrorMessage = "";
        if (string.IsNullOrWhiteSpace(stdErr)) return false;

        var realLines = new List<string>();
        foreach (string rawLine in stdErr.Replace("\r\n", "\n").Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (IsNormalSecretToolAttributeLine(line)) continue;
            realLines.Add(line);
        }

        if (realLines.Count == 0) return false;
        realErrorMessage = string.Join(" | ", realLines);
        return true;
    }

    private static bool IsNormalSecretToolAttributeLine(string trimmedLine)
    {
        if (!trimmedLine.StartsWith("attribute.", StringComparison.Ordinal)) return false;
        int eq = trimmedLine.IndexOf('=');
        return eq > "attribute.".Length;
    }

    /// <summary>
    /// P2-06 (v1.1.12): secret-tool CLI は存在するが、D-Bus セッションまたは org.freedesktop.secrets サービス自体が
    /// 未稼働・利用不可であるエラーと、既存キーリングのロック中／タイムアウト等のエラーを厳密に区別する。
    /// </summary>
    internal static bool IsSecretServiceUnavailableError(string? stdErr)
    {
        if (string.IsNullOrWhiteSpace(stdErr)) return false;
        string err = stdErr;

        // 既存キーリングのロック・ユーザー拒否・タイムアウトは絶対に「サービス未稼働」とみなさない
        if (err.Contains("locked", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("unlock", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("dismissed", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("cancelled", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("canceled", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("timeout", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return err.Contains("org.freedesktop.secrets was not provided", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("Cannot autolaunch D-Bus", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("Unable to autolaunch a dbus-daemon", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("ServiceUnknown", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("Cannot connect to D-Bus", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("Failed to connect to socket", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("DBUS_SESSION_BUS_ADDRESS", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("dbus-launch", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("The name is not activatable", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasExistingKeyringOrLegacyEncryptedBookmarks(string keyDir)
    {
        try
        {
            // P2-06 (v1.1.13): 主ファイル (bookmarks.json) だけでなく、復旧対象のバックアップ (bookmarks.json.bak)
            // および破損退避スナップショット (bookmarks.json.corrupt.*) も検査し、バックアップ復旧時に
            // 新規環境と誤認して鍵ファイルへ切り替わる経路を完全に遮断する。
            var candidatePaths = new List<string>
            {
                Path.Combine(keyDir, "bookmarks.json"),
                Path.Combine(keyDir, "bookmarks.json.bak")
            };

            if (Directory.Exists(keyDir))
            {
                foreach (string corruptSnap in Directory.EnumerateFiles(keyDir, "bookmarks.json.corrupt.*"))
                {
                    candidatePaths.Add(corruptSnap);
                }
            }

            foreach (string path in candidatePaths)
            {
                if (!File.Exists(path)) continue;
                string content = File.ReadAllText(path, Encoding.UTF8);
                if (content.Contains("enc:v2:ss:", StringComparison.Ordinal) ||
                    content.Contains(FormatPrefixV1, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            // 読み取り不能時は安全側（既存あり扱い）へ倒してフェイルクローズする
            return true;
        }
    }

    /// <summary>
    /// P2-01 (v1.1.5): libsecret が返す日時文字列（例: "2026-12-10 01:05:00" / ISO-8601）および
    /// Unix 秒整数の双方を UTC ticks へ正規化して解析する。
    /// </summary>
    internal static bool TryParseSecretToolTimestampTicks(string? rawValue, out long utcTicks)
    {
        utcTicks = long.MaxValue;
        if (string.IsNullOrWhiteSpace(rawValue)) return false;
        string trimmed = rawValue.Trim();

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long unixSeconds))
        {
            try
            {
                utcTicks = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcTicks;
                return true;
            }
            catch
            {
                return false;
            }
        }

        string[] exactFormats =
        {
            "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-dd HH:mm:ssK",
            "yyyy-MM-dd'T'HH:mm:ss",
            "yyyy-MM-dd'T'HH:mm:ssK",
            "yyyy-MM-dd'T'HH:mm:ss.fffK",
            "yyyy-MM-dd'T'HH:mm:sszzz"
        };
        if (DateTimeOffset.TryParseExact(
                trimmed,
                exactFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dtoExact))
        {
            utcTicks = dtoExact.UtcTicks;
            return true;
        }

        if (DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dto))
        {
            utcTicks = dto.UtcTicks;
            return true;
        }

        return false;
    }

    internal static List<SecretToolSearchEntry> ParseSecretToolSearchEntries(string searchStdOut, string? searchStdErr = null)
    {
        var entries = new List<SecretToolSearchEntry>();
        if (string.IsNullOrWhiteSpace(searchStdOut)) return entries;

        // stderr 側（実 libsecret 0.21.x の標準出力先）から attribute.key_id の集合を収集
        var stderrKeyIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(searchStdErr))
        {
            foreach (string rawErrLine in searchStdErr.Replace("\r\n", "\n").Split('\n'))
            {
                string errLine = rawErrLine.Trim();
                if (errLine.StartsWith("attribute.key_id", StringComparison.OrdinalIgnoreCase))
                {
                    int eq = errLine.IndexOf('=');
                    if (eq >= 0)
                    {
                        string val = errLine[(eq + 1)..].Trim();
                        if (!string.IsNullOrEmpty(val)) stderrKeyIds.Add(val);
                    }
                }
            }
        }

        bool inBlock = false;
        string curPath = "";
        string? curKeyId = null;
        long curCreatedTicks = long.MaxValue;
        byte[]? curSecretKey = null;
        bool curHasSecretField = false;

        void Flush()
        {
            if (inBlock)
            {
                string? effectiveKeyId = curKeyId;
                if (string.IsNullOrEmpty(effectiveKeyId) && curSecretKey != null)
                {
                    string computed = ComputeKeyId(curSecretKey);
                    if (stderrKeyIds.Contains(computed))
                    {
                        effectiveKeyId = computed;
                    }
                }
                entries.Add(new SecretToolSearchEntry(curPath, effectiveKeyId, curCreatedTicks, curSecretKey, curHasSecretField));
            }
            inBlock = false;
            curPath = "";
            curKeyId = null;
            curCreatedTicks = long.MaxValue;
            curSecretKey = null;
            curHasSecretField = false;
        }

        foreach (string rawLine in searchStdOut.Replace("\r\n", "\n").Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2)
            {
                Flush();
                inBlock = true;
                curPath = line[1..^1].Trim();
                continue;
            }

            if (!inBlock) continue;

            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string fieldName = line[..eq].Trim();
            string fieldVal = line[(eq + 1)..].Trim();

            if (fieldName.Equals("attribute.key_id", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(fieldVal)) curKeyId = fieldVal;
            }
            else if (fieldName.Equals("created", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseSecretToolTimestampTicks(fieldVal, out long ticks))
                {
                    curCreatedTicks = ticks;
                }
            }
            else if (fieldName.Equals("secret", StringComparison.OrdinalIgnoreCase))
            {
                curHasSecretField = true;
                if (!string.IsNullOrEmpty(fieldVal))
                {
                    try
                    {
                        byte[] parsed = Convert.FromHexString(fieldVal);
                        if (parsed.Length == KeySize)
                        {
                            curSecretKey = parsed;
                        }
                    }
                    catch { }
                }
            }
        }
        Flush();
        return entries;
    }

    private IEnumerable<byte[]> EnumerateAllExistingKeyringKeys()
    {
        if (TestKeyringLookupDetailedOverride != null || TestKeyringLoadOverride != null)
        {
            var single = LookupKeyringKeyDetailed();
            if (single.Status == KeyringLookupStatus.Found && single.Key != null) yield return single.Key;
            yield break;
        }

        if (ForceLinuxKeyringPathForTest || TestCommandRunnerOverride != null || OperatingSystem.IsLinux())
        {
            string appAttr = EffectiveLinuxSecretToolAppAttribute;
            var searchCmd = RunKeyringCommand("secret-tool", new[] { "search", "--all", "application", appAttr, "purpose", "masterkey" }, null, 3000);
            // P2-01 (v1.1.6): 別項目がロック等で stderr にエラーが出ていても、stdout で取得できたアンロック済み鍵はすべて候補として列挙する
            // （旧形式 enc:v1 復号は AES-GCM 認証タグで厳密検証されるため、別項目のエラーで取得済み鍵を破棄してはならない）
            if (searchCmd.Started && !searchCmd.BinaryMissing && !searchCmd.TimedOut &&
                !string.IsNullOrWhiteSpace(searchCmd.StdOut))
            {
                var entries = ParseSecretToolSearchEntries(searchCmd.StdOut, searchCmd.StdErr);
                var yieldedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in entries
                    .OrderBy(e => string.IsNullOrEmpty(e.KeyId) ? 0 : 1)
                    .ThenBy(e => e.CreatedUtcTicks)
                    .ThenBy(e => e.ItemPath, StringComparer.Ordinal))
                {
                    byte[]? resolvedKey = ResolveSingleSearchEntryKey(entry);
                    if (resolvedKey != null && yieldedIds.Add(ComputeKeyId(resolvedKey)))
                    {
                        yield return resolvedKey;
                    }
                }
                if (yieldedIds.Count > 0)
                {
                    yield break;
                }
            }
        }

        var fallback = LookupKeyringKeyDetailed();
        if (fallback.Status == KeyringLookupStatus.Found && fallback.Key != null) yield return fallback.Key;
    }

    private byte[]? ResolveSingleSearchEntryKey(SecretToolSearchEntry entry)
    {
        if (entry.SecretKey != null)
        {
            if (string.IsNullOrEmpty(entry.KeyId) ||
                string.Equals(ComputeKeyId(entry.SecretKey), entry.KeyId, StringComparison.OrdinalIgnoreCase))
            {
                return entry.SecretKey;
            }
            return null;
        }

        // secret フィールドが search 出力に含まれない場合、key_id 指定があれば個別に lookup して解決
        if (!string.IsNullOrEmpty(entry.KeyId))
        {
            string appAttr = EffectiveLinuxSecretToolAppAttribute;
            var taggedLookup = RunKeyringCommand(
                "secret-tool",
                new[] { "lookup", "application", appAttr, "purpose", "masterkey", "key_id", entry.KeyId! },
                null,
                3000);
            if (taggedLookup.Started && !taggedLookup.TimedOut &&
                !HasRealSecretToolStdErr(taggedLookup.StdErr, out _) &&
                taggedLookup.ExitCode == 0 && !string.IsNullOrWhiteSpace(taggedLookup.StdOut))
            {
                try
                {
                    byte[] parsed = Convert.FromHexString(taggedLookup.StdOut.Trim());
                    if (parsed.Length == KeySize &&
                        string.Equals(ComputeKeyId(parsed), entry.KeyId, StringComparison.OrdinalIgnoreCase))
                    {
                        return parsed;
                    }
                }
                catch { }
            }
        }

        return null;
    }

    private KeyringLookupResult LookupLinuxSecretServiceDetailed(string? preferredKeyId = null)
    {
        string appAttr = EffectiveLinuxSecretToolAppAttribute;

        // 1) 特定 key_id が指定されている場合（.master.meta 読込・enc:v2:ss:<keyId> 復号）:
        //    まず key_id 属性付き lookup を試行し、未ヒットまたはエラー時は search --all の取得済み項目から目的の key_id を個別照合する。
        //    P2-01 (v1.1.6): 別項目がロック中で stderr にエラーが出ていても、stdout から取得できた目的鍵（ComputeKeyId 一致）を採用する。
        if (!string.IsNullOrWhiteSpace(preferredKeyId))
        {
            bool taggedHadError = false;
            string taggedErrDetail = "";
            var taggedCmd = RunKeyringCommand(
                "secret-tool",
                new[] { "lookup", "application", appAttr, "purpose", "masterkey", "key_id", preferredKeyId! },
                null,
                3000);
            if (taggedCmd.BinaryMissing)
            {
                return new KeyringLookupResult(KeyringLookupStatus.NotInstalled, null, "secret-tool not installed");
            }
            if (!taggedCmd.Started || taggedCmd.TimedOut)
            {
                return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, "secret-tool tagged lookup timed out or failed to start");
            }

            if (HasRealSecretToolStdErr(taggedCmd.StdErr, out string taggedErr))
            {
                taggedHadError = true;
                taggedErrDetail = taggedErr;
            }
            else
            {
                string taggedOut = taggedCmd.StdOut.Trim();
                if (taggedCmd.ExitCode == 0 && !string.IsNullOrEmpty(taggedOut))
                {
                    try
                    {
                        byte[] parsed = Convert.FromHexString(taggedOut);
                        if (parsed.Length == KeySize && string.Equals(ComputeKeyId(parsed), preferredKeyId, StringComparison.OrdinalIgnoreCase))
                        {
                            return new KeyringLookupResult(KeyringLookupStatus.Found, parsed);
                        }
                    }
                    catch { }
                    return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, $"Tagged secret-tool entry ({preferredKeyId}) has unexpected format or mismatched key_id");
                }
            }

            // 全件検索で旧鍵・新鍵を個別に照合（別項目の stderr エラーがあっても stdout に返された取得済み鍵を先に検査する）
            var allSearch = RunKeyringCommand("secret-tool", new[] { "search", "--all", "application", appAttr, "purpose", "masterkey" }, null, 3000);
            if (!allSearch.Started || allSearch.TimedOut)
            {
                return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, "secret-tool search timed out during key_id resolution");
            }

            bool searchHadRealErr = HasRealSecretToolStdErr(allSearch.StdErr, out string searchErr);
            bool anyUnreadable = false;
            if (!string.IsNullOrWhiteSpace(allSearch.StdOut))
            {
                var allEntries = ParseSecretToolSearchEntries(allSearch.StdOut, allSearch.StdErr);
                foreach (var entry in allEntries)
                {
                    byte[]? candidateKey = ResolveSingleSearchEntryKey(entry);
                    if (candidateKey != null)
                    {
                        if (string.Equals(ComputeKeyId(candidateKey), preferredKeyId, StringComparison.OrdinalIgnoreCase))
                        {
                            return new KeyringLookupResult(KeyringLookupStatus.Found, candidateKey);
                        }
                    }
                    else
                    {
                        anyUnreadable = true;
                    }
                }

                if (anyUnreadable && allEntries.Count == 1 && string.IsNullOrEmpty(allEntries[0].KeyId))
                {
                    var singleLegacy = RunKeyringCommand("secret-tool", new[] { "lookup", "application", appAttr, "purpose", "masterkey" }, null, 3000);
                    if (singleLegacy.Started && !singleLegacy.TimedOut && !HasRealSecretToolStdErr(singleLegacy.StdErr, out _) &&
                        singleLegacy.ExitCode == 0 && !string.IsNullOrWhiteSpace(singleLegacy.StdOut))
                    {
                        try
                        {
                            byte[] parsed = Convert.FromHexString(singleLegacy.StdOut.Trim());
                            if (parsed.Length == KeySize && string.Equals(ComputeKeyId(parsed), preferredKeyId, StringComparison.OrdinalIgnoreCase))
                            {
                                return new KeyringLookupResult(KeyringLookupStatus.Found, parsed);
                            }
                        }
                        catch { }
                    }
                }
            }

            if (searchHadRealErr)
            {
                return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, $"secret-tool search error: {searchErr}");
            }
            if (taggedHadError)
            {
                return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, $"secret-tool error: {taggedErrDetail}");
            }
            if (anyUnreadable)
            {
                return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, $"One or more keyring entries could not be read while searching for key_id ({preferredKeyId})");
            }
            if (allSearch.ExitCode is not (0 or 1))
            {
                return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, $"secret-tool search exited with code {allSearch.ExitCode}");
            }

            return new KeyringLookupResult(KeyringLookupStatus.NotFound, null, $"Requested key_id ({preferredKeyId}) not found in Secret Service");
        }

        // 2) 正規鍵探索（初回初期化・新規鍵生成前の状態確定）: ストア全体の状態が確定できない場合はフェイルクローズで新規鍵作成を阻止する
        var searchCmd = RunKeyringCommand("secret-tool", new[] { "search", "--all", "application", appAttr, "purpose", "masterkey" }, null, 3000);
        if (searchCmd.BinaryMissing)
        {
            return new KeyringLookupResult(KeyringLookupStatus.NotInstalled, null, "secret-tool not installed");
        }
        if (!searchCmd.Started || searchCmd.TimedOut)
        {
            return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, "secret-tool search timed out or failed to start");
        }
        if (HasRealSecretToolStdErr(searchCmd.StdErr, out string realSearchErr))
        {
            var status = IsSecretServiceUnavailableError(realSearchErr)
                ? KeyringLookupStatus.ServiceUnavailable
                : KeyringLookupStatus.ErrorOrLocked;
            return new KeyringLookupResult(status, null, $"secret-tool search error: {realSearchErr}");
        }

        if (searchCmd.ExitCode == 0 && !string.IsNullOrWhiteSpace(searchCmd.StdOut))
        {
            var entries = ParseSecretToolSearchEntries(searchCmd.StdOut, searchCmd.StdErr);
            if (entries.Count == 0)
            {
                return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, "Unparseable non-empty secret-tool search output");
            }

            var resolvedList = new List<(SecretToolSearchEntry Entry, byte[] Key, string EffectiveKeyId)>();
            foreach (var entry in entries)
            {
                byte[]? k = ResolveSingleSearchEntryKey(entry);
                if (k == null && entries.Count == 1 && string.IsNullOrEmpty(entry.KeyId))
                {
                    var singleLookup = RunKeyringCommand("secret-tool", new[] { "lookup", "application", appAttr, "purpose", "masterkey" }, null, 3000);
                    if (singleLookup.Started && !singleLookup.TimedOut && !HasRealSecretToolStdErr(singleLookup.StdErr, out _) &&
                        singleLookup.ExitCode == 0 && !string.IsNullOrWhiteSpace(singleLookup.StdOut))
                    {
                        try
                        {
                            byte[] parsed = Convert.FromHexString(singleLookup.StdOut.Trim());
                            if (parsed.Length == KeySize) k = parsed;
                        }
                        catch { }
                    }
                }
                if (k == null)
                {
                    return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, $"Existing masterkey item ({entry.ItemPath}) in Secret Service could not be read or unlocked");
                }
                resolvedList.Add((entry, k, ComputeKeyId(k)));
            }

            var canonical = resolvedList
                .OrderBy(x => string.IsNullOrEmpty(x.Entry.KeyId) ? 0 : 1)
                .ThenBy(x => x.Entry.CreatedUtcTicks)
                .ThenBy(x => x.EffectiveKeyId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Entry.ItemPath, StringComparer.Ordinal)
                .First();

            return new KeyringLookupResult(KeyringLookupStatus.Found, canonical.Key);
        }

        if (searchCmd.ExitCode is 0 or 1)
        {
            var legacyCheck = RunKeyringCommand("secret-tool", new[] { "lookup", "application", appAttr, "purpose", "masterkey" }, null, 3000);
            if (!legacyCheck.Started || legacyCheck.TimedOut)
            {
                return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, $"secret-tool lookup verification error: {legacyCheck.StdErr.Trim()}");
            }
            if (HasRealSecretToolStdErr(legacyCheck.StdErr, out string legacyRealErr))
            {
                var legacyStatus = IsSecretServiceUnavailableError(legacyRealErr)
                    ? KeyringLookupStatus.ServiceUnavailable
                    : KeyringLookupStatus.ErrorOrLocked;
                return new KeyringLookupResult(legacyStatus, null, $"secret-tool lookup verification error: {legacyRealErr}");
            }
            string legacyHex = legacyCheck.StdOut.Trim();
            if (legacyCheck.ExitCode == 0 && !string.IsNullOrEmpty(legacyHex))
            {
                try
                {
                    byte[] parsed = Convert.FromHexString(legacyHex);
                    if (parsed.Length == KeySize) return new KeyringLookupResult(KeyringLookupStatus.Found, parsed);
                }
                catch { }
                return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, "Existing legacy masterkey entry has invalid format");
            }
            if (legacyCheck.ExitCode is 0 or 1)
            {
                return new KeyringLookupResult(KeyringLookupStatus.NotFound, null, "Confirmed absent in Secret Service");
            }
        }

        return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, $"secret-tool search exited with code {searchCmd.ExitCode}");
    }

    internal readonly record struct BoundedCommandResult(bool Started, bool BinaryMissing, bool TimedOut, int ExitCode, string StdOut, string StdErr);

    internal static BoundedCommandResult TryRunCommandDetailed(string fileName, IReadOnlyList<string> args, string? stdinText, int timeoutMs = 3000, bool forceCLocale = false)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = stdinText != null,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (forceCLocale)
            {
                psi.Environment["LC_ALL"] = "C";
                psi.Environment["LANG"] = "C";
            }
            foreach (string a in args) psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return new BoundedCommandResult(false, false, false, -1, "", "Process.Start returned null");
            }

            using var cts = new CancellationTokenSource(Math.Max(50, timeoutMs));
            try
            {
                return Task.Run(async () =>
                {
                    Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
                    Task<string> stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);

                    if (stdinText != null)
                    {
                        await proc.StandardInput.WriteAsync(stdinText.AsMemory(), cts.Token).ConfigureAwait(false);
                        await proc.StandardInput.FlushAsync(cts.Token).ConfigureAwait(false);
                        proc.StandardInput.Close();
                    }

                    await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                    string output = await stdoutTask.ConfigureAwait(false);
                    string errOut = "";
                    try { errOut = await stderrTask.ConfigureAwait(false); } catch { }
                    return new BoundedCommandResult(true, false, false, proc.ExitCode, output, errOut);
                }, cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return new BoundedCommandResult(true, false, true, -1, "", "Command timed out");
            }
            catch (Exception ex)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return new BoundedCommandResult(true, false, false, -1, "", ex.Message);
            }
        }
        catch (System.ComponentModel.Win32Exception wex) when (wex.NativeErrorCode == 2)
        {
            return new BoundedCommandResult(false, true, false, -1, "", wex.Message);
        }
        catch (FileNotFoundException fex)
        {
            return new BoundedCommandResult(false, true, false, -1, "", fex.Message);
        }
        catch (Exception ex)
        {
            return new BoundedCommandResult(false, false, false, -1, "", ex.Message);
        }
    }

    /// <summary>
    /// P2-07 (v1.1.2): stdout / stderr 読み取りとプロセス終了待機を含めた呼び出し全体に単一のタイムアウト期限を適用する。
    /// タイムアウト時はプロセスツリーを強制終了して即座に null を返し、UI スレッドの無期限待機を完全に防止する。
    /// </summary>
    internal static string? TryRunCommandBounded(string fileName, IReadOnlyList<string> args, string? stdinText, int timeoutMs = 3000)
    {
        var r = TryRunCommandDetailed(fileName, args, stdinText, timeoutMs);
        return r.Started && !r.TimedOut && r.ExitCode == 0 ? r.StdOut : null;
    }

    /// <summary>
    /// P2-08 (v1.1.2) / P1-01 (v1.1.3): macOS Security.framework ネイティブ API による Keychain 直接読み書き。
    /// ・子プロセス (security CLI) の起動引数へマスター鍵を渡さないため、監査ログや ps 出力への鍵露出を完全に防止する。
    /// ・ErrSecItemNotFound (-25300) のみ「不存在」と判定し、その他のエラー（ロック・認証拒否等）はすべて ErrorOrLocked として上書きを禁止する。
    /// ・ErrSecDuplicateItem (-25299) 発生時は既存項目を絶対に上書き変更せず、既存鍵の再取得を行う。
    /// </summary>
    private static class MacOsNativeKeychain
    {
        private const string SecurityLib = "/System/Library/Frameworks/Security.framework/Security";
        private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const int ErrSecSuccess = 0;
        private const int ErrSecDuplicateItem = -25299;
        private const int ErrSecItemNotFound = -25300;

        private static readonly byte[] ServiceBytes = Encoding.UTF8.GetBytes("jp.ftpdx.masterkey");
        private static readonly byte[] AccountBytes = Encoding.UTF8.GetBytes("default");

        [DllImport(SecurityLib)]
        private static extern int SecKeychainFindGenericPassword(
            IntPtr keychainOrArray,
            uint serviceNameLength,
            byte[] serviceName,
            uint accountNameLength,
            byte[] accountName,
            out uint passwordLength,
            out IntPtr passwordData,
            out IntPtr itemRef);

        [DllImport(SecurityLib)]
        private static extern int SecKeychainAddGenericPassword(
            IntPtr keychain,
            uint serviceNameLength,
            byte[] serviceName,
            uint accountNameLength,
            byte[] accountName,
            uint passwordLength,
            byte[] passwordData,
            out IntPtr itemRef);

        [DllImport(SecurityLib)]
        private static extern int SecKeychainItemFreeContent(
            IntPtr attrList,
            IntPtr data);

        [DllImport(CoreFoundationLib)]
        private static extern void CFRelease(IntPtr cf);

        public static KeyringLookupResult FindMasterKeyDetailed()
        {
            if (!OperatingSystem.IsMacOS())
            {
                return new KeyringLookupResult(KeyringLookupStatus.NotInstalled, null, "Not macOS");
            }
            IntPtr passwordData = IntPtr.Zero;
            IntPtr itemRef = IntPtr.Zero;
            try
            {
                int status = SecKeychainFindGenericPassword(
                    IntPtr.Zero,
                    (uint)ServiceBytes.Length,
                    ServiceBytes,
                    (uint)AccountBytes.Length,
                    AccountBytes,
                    out uint length,
                    out passwordData,
                    out itemRef);

                if (status == ErrSecItemNotFound)
                {
                    return new KeyringLookupResult(KeyringLookupStatus.NotFound, null, "OSStatus -25300 (errSecItemNotFound)");
                }
                if (status != ErrSecSuccess)
                {
                    return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, $"SecKeychainFindGenericPassword OSStatus={status}");
                }
                if (passwordData == IntPtr.Zero || length == 0)
                {
                    return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, "Keychain entry returned empty payload");
                }

                byte[] raw = new byte[length];
                Marshal.Copy(passwordData, raw, 0, (int)length);
                if (raw.Length == KeySize)
                {
                    return new KeyringLookupResult(KeyringLookupStatus.Found, raw);
                }

                try
                {
                    byte[] decoded = Convert.FromHexString(Encoding.UTF8.GetString(raw).Trim());
                    if (decoded.Length == KeySize)
                    {
                        return new KeyringLookupResult(KeyringLookupStatus.Found, decoded);
                    }
                }
                catch { }
                return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, "Keychain entry payload is not a valid 32-byte key");
            }
            catch (Exception ex)
            {
                return new KeyringLookupResult(KeyringLookupStatus.ErrorOrLocked, null, ex.Message);
            }
            finally
            {
                if (passwordData != IntPtr.Zero)
                {
                    try { SecKeychainItemFreeContent(IntPtr.Zero, passwordData); } catch { }
                }
                if (itemRef != IntPtr.Zero)
                {
                    try { CFRelease(itemRef); } catch { }
                }
            }
        }

        public static KeyringStoreResult AddMasterKeyIfAbsentDetailed(byte[] key)
        {
            if (!OperatingSystem.IsMacOS() || key.Length != KeySize)
            {
                return new KeyringStoreResult(KeyringStoreStatus.Error, null, "Invalid platform or key length");
            }
            IntPtr itemRef = IntPtr.Zero;
            try
            {
                byte[] hexBytes = Encoding.ASCII.GetBytes(Convert.ToHexString(key));
                int status = SecKeychainAddGenericPassword(
                    IntPtr.Zero,
                    (uint)ServiceBytes.Length,
                    ServiceBytes,
                    (uint)AccountBytes.Length,
                    AccountBytes,
                    (uint)hexBytes.Length,
                    hexBytes,
                    out itemRef);

                if (status == ErrSecSuccess)
                {
                    return new KeyringStoreResult(KeyringStoreStatus.Stored, key);
                }

                if (status == ErrSecDuplicateItem)
                {
                    // P1-01 (v1.1.3): 重複項目は絶対に上書き更新せず、既存鍵を再取得して採用する
                    var existing = FindMasterKeyDetailed();
                    if (existing.Status == KeyringLookupStatus.Found && existing.Key != null)
                    {
                        return new KeyringStoreResult(KeyringStoreStatus.AlreadyExisted, existing.Key, "Reused existing Keychain master key on duplicate");
                    }
                    return new KeyringStoreResult(KeyringStoreStatus.Error, null, $"Keychain item already exists (-25299) but could not be read: {existing.Detail}");
                }

                return new KeyringStoreResult(KeyringStoreStatus.Error, null, $"SecKeychainAddGenericPassword OSStatus={status}");
            }
            catch (Exception ex)
            {
                return new KeyringStoreResult(KeyringStoreStatus.Error, null, ex.Message);
            }
            finally
            {
                if (itemRef != IntPtr.Zero)
                {
                    try { CFRelease(itemRef); } catch { }
                }
            }
        }
    }
}
public sealed class DefaultPlatformPathService : IPlatformPathService
{
    private static readonly char[] PortableInvalidFileNameChars = BuildPortableInvalidFileNameChars();
    private static readonly ConcurrentDictionary<string, bool> CaseSensitivityCache = new(StringComparer.Ordinal);

    private static char[] BuildPortableInvalidFileNameChars()
    {
        var set = new HashSet<char>(Path.GetInvalidFileNameChars());
        // Windows 禁止文字および制御文字 (0x00..0x1F) を全 OS で統一サニタイズし、
        // ダウンロードフォルダの OS 間コピー互換性と決定論的ハッシュ名の完全一致を保証する
        foreach (char c in new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' })
        {
            set.Add(c);
        }
        for (int i = 0; i < 32; i++)
        {
            set.Add((char)i);
        }
        return set.ToArray();
    }

    public char[] GetPortableInvalidFileNameChars() => PortableInvalidFileNameChars;

    /// <summary>
    /// macOS では /var -> private/var、/tmp -> private/tmp、/etc -> private/etc が SIP 保護された
    /// OS 予約のシステムシンボリックリンクとして存在する。これら 3 箇所のみ親階層チェックで許可し、
    /// それ以外のユーザー作成シンボリックリンクは全 OS で厳格遮断する。
    /// </summary>
    public bool IsAllowedOsSystemSymlink(string path)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        if (string.IsNullOrWhiteSpace(path)) return false;

        string trimmed = path.TrimEnd('/');
        if (trimmed is not ("/var" or "/tmp" or "/etc")) return false;

        try
        {
            string? target = new DirectoryInfo(trimmed).LinkTarget;
            if (string.IsNullOrWhiteSpace(target)) return false;
            string normTarget = target.Trim().TrimEnd('/');
            return trimmed switch
            {
                "/var" => normTarget is "private/var" or "/private/var",
                "/tmp" => normTarget is "private/tmp" or "/private/tmp",
                "/etc" => normTarget is "private/etc" or "/private/etc",
                _ => false
            };
        }
        catch
        {
            return false;
        }
    }

    public bool IsDirectoryCaseSensitive(string directoryPath)
    {
        if (OperatingSystem.IsWindows()) return false;
        if (string.IsNullOrWhiteSpace(directoryPath)) return !OperatingSystem.IsMacOS();

        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        string cacheKey = full;
        if (CaseSensitivityCache.TryGetValue(cacheKey, out bool cached))
        {
            return cached;
        }

        string probeDir = full;
        while (!string.IsNullOrEmpty(probeDir) && !Directory.Exists(probeDir))
        {
            string? parent = Path.GetDirectoryName(probeDir);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, probeDir, StringComparison.Ordinal)) break;
            probeDir = parent;
        }

        if (!Directory.Exists(probeDir))
        {
            return !OperatingSystem.IsMacOS();
        }

        string token = Guid.NewGuid().ToString("N");
        string lowerProbe = Path.Combine(probeDir, $".ftpdx_cs_{token}_a");
        string upperProbe = Path.Combine(probeDir, $".ftpdx_cs_{token}_A");
        try
        {
            using (File.Create(lowerProbe)) { }
            bool caseSensitive = !File.Exists(upperProbe);
            CaseSensitivityCache[cacheKey] = caseSensitive;
            return caseSensitive;
        }
        catch
        {
            return !OperatingSystem.IsMacOS();
        }
        finally
        {
            try { if (File.Exists(lowerProbe)) File.Delete(lowerProbe); } catch { }
        }
    }
}

public sealed class MacOsLaunchAgentStartupManager : IStartupManager
{
    public const string PlistLabel = "jp.ftpdx.desktop";
    internal string? LaunchAgentsDirOverride { get; set; }
    internal string? ExecutablePathOverride { get; set; }

    internal string PlistPath
    {
        get
        {
            string dir = !string.IsNullOrWhiteSpace(LaunchAgentsDirOverride)
                ? LaunchAgentsDirOverride!
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Library",
                    "LaunchAgents");
            return Path.Combine(dir, $"{PlistLabel}.plist");
        }
    }

    public bool IsStartupEnabled()
    {
        try
        {
            if (!File.Exists(PlistPath)) return false;
            string content = File.ReadAllText(PlistPath, Encoding.UTF8);
            return content.Contains(PlistLabel, StringComparison.Ordinal) &&
                   content.Contains("<true/>", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public void SetStartupEnabled(bool enabled)
    {
        string path = PlistPath;
        if (!enabled)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        string? exePath = !string.IsNullOrWhiteSpace(ExecutablePathOverride)
            ? ExecutablePathOverride
            : Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            throw new FileNotFoundException("Could not resolve current FTPDX executable path.");
        }

        string fullExe = Path.GetFullPath(exePath);
        if (fullExe.Any(char.IsControl))
        {
            throw new InvalidOperationException("Executable path contains unsafe control characters.");
        }

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string escapedExe = SecurityElement.Escape(fullExe) ?? fullExe;
        string plist =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
            "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
            "<plist version=\"1.0\">\n" +
            "<dict>\n" +
            $"    <key>Label</key>\n    <string>{PlistLabel}</string>\n" +
            "    <key>ProgramArguments</key>\n    <array>\n" +
            $"        <string>{escapedExe}</string>\n" +
            "    </array>\n" +
            "    <key>RunAtLoad</key>\n    <true/>\n" +
            "</dict>\n" +
            "</plist>\n";

        string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, plist, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }
}

public sealed class LinuxXdgAutostartStartupManager : IStartupManager
{
    internal string? AutostartDirOverride { get; set; }
    internal string? ExecutablePathOverride { get; set; }

    internal string DesktopFilePath
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(AutostartDirOverride))
            {
                return Path.Combine(AutostartDirOverride!, "ftpdx.desktop");
            }
            string? xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            string configRoot = !string.IsNullOrWhiteSpace(xdgConfig) && Path.IsPathRooted(xdgConfig)
                ? xdgConfig.Trim()
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(configRoot, "autostart", "ftpdx.desktop");
        }
    }

    public bool IsStartupEnabled()
    {
        try
        {
            if (!File.Exists(DesktopFilePath)) return false;
            string content = File.ReadAllText(DesktopFilePath, Encoding.UTF8);
            return content.Contains("Exec=", StringComparison.Ordinal) &&
                   !content.Contains("Hidden=true", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public void SetStartupEnabled(bool enabled)
    {
        string path = DesktopFilePath;
        if (!enabled)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        string? exePath = !string.IsNullOrWhiteSpace(ExecutablePathOverride)
            ? ExecutablePathOverride
            : Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            throw new FileNotFoundException("Could not resolve current FTPDX executable path.");
        }

        string fullExe = Path.GetFullPath(exePath);
        if (fullExe.Contains('"') || fullExe.Any(char.IsControl))
        {
            throw new InvalidOperationException("Executable path contains unsafe characters.");
        }

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string desktop =
            "[Desktop Entry]\n" +
            "Type=Application\n" +
            "Name=FTPDX\n" +
            "Comment=High-speed resilient multi-protocol file transfer client\n" +
            $"Exec=\"{fullExe}\"\n" +
            "Terminal=false\n" +
            "X-GNOME-Autostart-enabled=true\n";

        string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, desktop, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }
}

internal sealed class NoOpStartupManager : IStartupManager
{
    public bool IsStartupEnabled() => false;
    public void SetStartupEnabled(bool enabled)
        => throw new PlatformNotSupportedException("Startup manager is not registered for the current platform.");
}

/// <summary>
/// v1.1.24 / v1.1.25: OS 標準のごみ箱（Windows Recycle Bin / macOS Trash / Linux XDG Trash）へ
/// ファイル・フォルダを安全に移動するサービス。ごみ箱へ移動できない場合は完全削除へフォールバックせず例外を送出する。
/// </summary>
public sealed class DefaultRecycleBinService : IRecycleBinService
{
    internal string? TrashDirectoryOverrideForTest { get; set; }
    internal Func<string, (bool Ok, uint OwnerUid, bool IsDirectory, int ModeOctal)>? TestStatDirectoryOverride { get; set; }
    internal Func<uint>? TestCurrentUidOverride { get; set; }

    /// <summary>
    /// P2-03 (v1.1.26): FreeDesktop Trash 1.0 の Path= 値へパスをエンコードする。
    /// Linux / macOS ではバックスラッシュ ('\') はディレクトリ区切りではなくファイル名の一部であるため、
    /// '/' のみで分割して '\' を %5C として保持する（Windows テスト時のみ '\' を区切り扱い）。
    /// </summary>
    internal static string EncodeXdgTrashInfoPath(string fullPath, bool treatBackslashAsSeparator)
    {
        if (treatBackslashAsSeparator)
        {
            return string.Join("/", fullPath.Replace('\\', '/').Split('/').Select(Uri.EscapeDataString));
        }
        return string.Join("/", fullPath.Split('/').Select(Uri.EscapeDataString));
    }

    /// <summary>
    /// P2-02 (v1.1.26): Unix 系のごみ箱ディレクトリ (Trash / files / info / ~/.Trash) について、
    /// 新規作成時は 0700 (所有者専用) で作成し、既存時はシンボリックリンク拒否・所有者 UID 一致・0700 権限を検証する。
    /// </summary>
    internal void EnsureSecureUserTrashDirectory(string dirPath)
    {
        string fullDir = Path.GetFullPath(dirPath);
        FtpTransferEngine.ValidateNoReparsePointFromRoot(fullDir);

        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode ownerOnlyDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            const UnixFileMode forbiddenMask =
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

            bool existed = Directory.Exists(fullDir);
            if (!existed)
            {
                if (File.Exists(fullDir))
                {
                    throw new IOException($"ゴミ箱ディレクトリと同名のファイルが既に存在するため移動を中止しました: {fullDir}");
                }
                Directory.CreateDirectory(fullDir, ownerOnlyDir);
            }

            FtpTransferEngine.ValidateNoReparsePointFromRoot(fullDir);

            var st = TestStatDirectoryOverride != null
                ? TestStatDirectoryOverride(fullDir)
                : UnixAesGcmSecretProtector.StatDirectoryNoFollowStatic(fullDir);
            if (!st.Ok || !st.IsDirectory)
            {
                throw new UnauthorizedAccessException($"ゴミ箱ディレクトリ ({fullDir}) の所有者・種別を検証できないため移動を中止しました。");
            }
            uint expectedUid = TestCurrentUidOverride != null
                ? TestCurrentUidOverride()
                : UnixAesGcmSecretProtector.GetCurrentProcessUnixUid();
            if (st.OwnerUid != expectedUid)
            {
                throw new UnauthorizedAccessException($"ゴミ箱ディレクトリ ({fullDir}) の所有者 UID={st.OwnerUid} が現在のユーザー UID={expectedUid} と一致しないため移動を中止しました。");
            }

            if (existed)
            {
                if ((st.ModeOctal & 0x3F) != 0)
                {
                    File.SetUnixFileMode(fullDir, ownerOnlyDir);
                }
            }
            else
            {
                File.SetUnixFileMode(fullDir, ownerOnlyDir);
            }

            UnixFileMode actualMode = File.GetUnixFileMode(fullDir);
            if ((actualMode & forbiddenMask) != 0 || (actualMode & ownerOnlyDir) != ownerOnlyDir)
            {
                throw new UnauthorizedAccessException($"ゴミ箱ディレクトリ ({fullDir}) のアクセス権を所有者専用 (0700) に設定・確認できないため移動を中止しました (actual={actualMode})。");
            }
        }
        else
        {
            Directory.CreateDirectory(fullDir);
            if (TestStatDirectoryOverride != null)
            {
                var st = TestStatDirectoryOverride(fullDir);
                uint expectedUid = TestCurrentUidOverride != null ? TestCurrentUidOverride() : 0;
                if (!st.Ok || !st.IsDirectory || st.OwnerUid != expectedUid || (st.ModeOctal & 0x3F) != 0)
                {
                    throw new UnauthorizedAccessException($"ゴミ箱ディレクトリ ({fullDir}) の所有者・アクセス権検証に失敗したため移動を中止しました。");
                }
            }
        }
    }

    internal static bool IsPathEqualOrUnder(string candidateFullPath, string baseFullPath)
    {
        if (string.IsNullOrWhiteSpace(candidateFullPath) || string.IsNullOrWhiteSpace(baseFullPath))
            return false;
        string c = Path.GetFullPath(candidateFullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string b = Path.GetFullPath(baseFullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(c, b, cmp)) return true;
        return c.StartsWith(b + Path.DirectorySeparatorChar, cmp);
    }

    internal static void ValidateWindowsRecycleBinPreconditions(string fullPath, DriveType? driveTypeOverride = null)
    {
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new IOException("ネットワーク共有パスは Windows のゴミ箱に対応していないため、安全のため移動を中止しました。");
        }
        if (fullPath.IndexOfAny(new[] { '*', '?' }) >= 0)
        {
            throw new ArgumentException("ワイルドカード文字を含むパスはゴミ箱移動できません。", nameof(fullPath));
        }

        DriveType dt;
        if (driveTypeOverride.HasValue)
        {
            dt = driveTypeOverride.Value;
        }
        else
        {
            string? root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root))
                throw new IOException($"ドライブ情報を取得できないためゴミ箱移動を中止しました: {fullPath}");
            dt = new DriveInfo(root).DriveType;
        }

        if (dt != DriveType.Fixed)
        {
            throw new IOException($"対象ドライブ ({dt}) は Windows のゴミ箱に対応していない可能性があるため、完全削除を防ぐため移動を中止しました。");
        }
    }

    internal static byte[] BuildWindowsDoubleNullUtf16Bytes(string fullPath)
        => Encoding.Unicode.GetBytes(fullPath + "\0\0");

    public void MoveToRecycleBin(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("削除対象のパスが空です。", nameof(path));
        if (path.Any(char.IsControl))
            throw new ArgumentException("削除対象のパスに無効な制御文字が含まれています。", nameof(path));
        if (path.IndexOfAny(new[] { '*', '?' }) >= 0)
            throw new ArgumentException("削除対象のパスにワイルドカード文字が含まれています。", nameof(path));

        string resolvedFullPath = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(resolvedFullPath);
        if (!string.IsNullOrEmpty(root) &&
            string.Equals(
                resolvedFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("ルートディレクトリはゴミ箱へ移動できません。");
        }

        string fullPath = resolvedFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(fullPath))
            throw new ArgumentException("削除対象のパスが不正です。", nameof(path));

        bool isFile = File.Exists(fullPath);
        bool isDir = Directory.Exists(fullPath);
        if (!isFile && !isDir)
        {
            throw new FileNotFoundException($"対象が見つかりません: {fullPath}", fullPath);
        }

        if (!string.IsNullOrWhiteSpace(TrashDirectoryOverrideForTest))
        {
            MoveToXdgTrashDirectoryCore(fullPath, TrashDirectoryOverrideForTest!);
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            MoveToWindowsRecycleBin(fullPath);
        }
        else if (OperatingSystem.IsMacOS())
        {
            MoveToMacOsTrash(fullPath);
        }
        else
        {
            MoveToLinuxTrash(fullPath);
        }
    }

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SHFILEOPSTRUCTW64
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SHFILEOPSTRUCTW32
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation64(ref SHFILEOPSTRUCTW64 lpFileOp);

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation32(ref SHFILEOPSTRUCTW32 lpFileOp);

    private static void MoveToWindowsRecycleBin(string fullPath)
    {
        // v1.1.25: UNC パス・リムーバブル/ネットワークドライブ・ワイルドカードを事前拒否し、完全削除を防止
        ValidateWindowsRecycleBinPreconditions(fullPath);

        // FOF_NOERRORUI を外して FOF_WANTNUKEWARNING を有効化することで、万一ドライブのごみ箱が無効または容量超過でも無言完全削除させない
        ushort flags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_WANTNUKEWARNING;
        byte[] doubleNullBytes = BuildWindowsDoubleNullUtf16Bytes(fullPath);
        IntPtr pFromMem = Marshal.AllocHGlobal(doubleNullBytes.Length);
        int res;
        bool aborted;

        try
        {
            Marshal.Copy(doubleNullBytes, 0, pFromMem, doubleNullBytes.Length);

            if (IntPtr.Size == 8)
            {
                var op = new SHFILEOPSTRUCTW64
                {
                    hwnd = IntPtr.Zero,
                    wFunc = FO_DELETE,
                    pFrom = pFromMem,
                    pTo = IntPtr.Zero,
                    fFlags = flags,
                    hNameMappings = IntPtr.Zero,
                    lpszProgressTitle = IntPtr.Zero
                };
                res = SHFileOperation64(ref op);
                aborted = op.fAnyOperationsAborted;
            }
            else
            {
                var op = new SHFILEOPSTRUCTW32
                {
                    hwnd = IntPtr.Zero,
                    wFunc = FO_DELETE,
                    pFrom = pFromMem,
                    pTo = IntPtr.Zero,
                    fFlags = flags,
                    hNameMappings = IntPtr.Zero,
                    lpszProgressTitle = IntPtr.Zero
                };
                res = SHFileOperation32(ref op);
                aborted = op.fAnyOperationsAborted;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(pFromMem);
        }

        if (res != 0 || aborted)
        {
            throw new IOException($"Windows のゴミ箱への移動に失敗または中止されました (code=0x{res:X}, aborted={aborted}): {fullPath}");
        }
        if (File.Exists(fullPath) || Directory.Exists(fullPath))
        {
            throw new IOException($"ゴミ箱への移動後も対象が残存しています: {fullPath}");
        }
    }

    private static bool TryRunExternalTrashCommand(string fileName, IReadOnlyList<string> args, int timeoutMs = 10000)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string arg in args) psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc == null) return false;

            // v1.1.25: stdout / stderr パイプ満杯によるデッドロックを防ぐため非同期で読み捨て、タイムアウト時は確実終了する
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            try { Task.WaitAll(new Task[] { outTask, errTask }, 1000); } catch { }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private void MoveToMacOsTrash(string fullPath)
    {
        string trashDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Trash");
        if (IsPathEqualOrUnder(fullPath, trashDir))
        {
            throw new InvalidOperationException("既にゴミ箱内にある項目は移動できません。");
        }

        if (TryRunExternalTrashCommand(
                "osascript",
                new[]
                {
                    "-e",
                    "on run argv\nset p to POSIX file (item 1 of argv)\ntell application \"Finder\" to delete p\nend run",
                    "--",
                    fullPath
                }) &&
            !File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            return;
        }

        // P2-02 (v1.1.29): ごみ箱ディレクトリ自体を 0700 (所有者専用) で保護し、移動ファイル実体の権限は変更しない（別ハードリンクへの波及を防止）
        EnsureSecureUserTrashDirectory(trashDir);
        string dest = AllocateUniqueTrashPath(trashDir, Path.GetFileName(fullPath));
        MoveFileOrDirectoryWithoutPermanentDelete(fullPath, dest);
    }

    private void MoveToLinuxTrash(string fullPath)
    {
        string xdgData = Environment.GetEnvironmentVariable("XDG_DATA_HOME") ?? "";
        string trashRoot = !string.IsNullOrWhiteSpace(xdgData)
            ? Path.Combine(xdgData, "Trash")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "Trash");
        if (IsPathEqualOrUnder(fullPath, trashRoot))
        {
            throw new InvalidOperationException("既にゴミ箱内にある項目は移動できません。");
        }

        if (TryRunExternalTrashCommand("gio", new[] { "trash", "--", fullPath }) &&
            !File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            return;
        }

        MoveToXdgTrashDirectoryCore(fullPath, trashRoot);
    }

    internal static void MoveToXdgTrashDirectory(string fullPath, string trashRoot)
        => new DefaultRecycleBinService().MoveToXdgTrashDirectoryCore(fullPath, trashRoot);

    internal void MoveToXdgTrashDirectoryCore(string fullPath, string trashRoot)
    {
        if (IsPathEqualOrUnder(fullPath, trashRoot))
        {
            throw new InvalidOperationException("ゴミ箱ディレクトリ自身またはゴミ箱内の項目は移動できません。");
        }

        // P2-02 (v1.1.26): Trash / files / info のすべてを 0700（所有者専用）で作成・所有者＆権限検証してから保存する
        string filesDir = Path.Combine(trashRoot, "files");
        string infoDir = Path.Combine(trashRoot, "info");
        EnsureSecureUserTrashDirectory(trashRoot);
        EnsureSecureUserTrashDirectory(filesDir);
        EnsureSecureUserTrashDirectory(infoDir);

        string baseName = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "item";

        string destPath = "";
        string infoPath = "";
        string stem = Path.GetFileNameWithoutExtension(baseName);
        string ext = Path.GetExtension(baseName);

        for (int attempt = 0; attempt < 10000; attempt++)
        {
            string candidateName = attempt == 0
                ? baseName
                : (string.IsNullOrEmpty(ext) ? $"{baseName}_{attempt}" : $"{stem}_{attempt}{ext}");
            string candFile = Path.Combine(filesDir, candidateName);
            string candInfo = Path.Combine(infoDir, candidateName + ".trashinfo");

            if (File.Exists(candFile) || Directory.Exists(candFile) || File.Exists(candInfo))
                continue;

            try
            {
                // P2-03 (v1.1.26): Linux/macOS ではバックスラッシュをディレクトリ区切りへ置換せず %5C として保持する
                string encodedPath = EncodeXdgTrashInfoPath(fullPath, treatBackslashAsSeparator: OperatingSystem.IsWindows());
                string infoContent =
                    "[Trash Info]\n" +
                    $"Path={encodedPath}\n" +
                    $"DeletionDate={DateTime.Now:yyyy-MM-ddTHH:mm:ss}\n";

                // P2-02 (v1.1.26): .trashinfo は Unix で 0600（所有者専用）にて原子的作成する
                FileStream fs;
                if (!OperatingSystem.IsWindows())
                {
                    fs = new FileStream(candInfo, new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                    });
                }
                else
                {
                    fs = new FileStream(candInfo, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                }

                using (fs)
                using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
                {
                    sw.Write(infoContent);
                }
                destPath = candFile;
                infoPath = candInfo;
                break;
            }
            catch (IOException)
            {
                continue;
            }
        }

        if (string.IsNullOrEmpty(destPath))
        {
            throw new IOException($"ゴミ箱内の保存先名を確保できませんでした: {trashRoot}");
        }

        try
        {
            // P2-02 (v1.1.29): Trash / files / info の 0700 および .trashinfo の 0600 で他ユーザーからのアクセスを遮断し、
            // ファイル実体の権限 (chmod) は変更しないことで未選択のハードリンクへの副作用を防止する
            MoveFileOrDirectoryWithoutPermanentDelete(fullPath, destPath);
        }
        catch
        {
            try { if (File.Exists(infoPath)) File.Delete(infoPath); } catch { }
            throw;
        }
    }

    private static string AllocateUniqueTrashPath(string trashDir, string baseName)
    {
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "item";
        string stem = Path.GetFileNameWithoutExtension(baseName);
        string ext = Path.GetExtension(baseName);
        for (int attempt = 0; attempt < 10000; attempt++)
        {
            string candidate = attempt == 0
                ? baseName
                : (string.IsNullOrEmpty(ext) ? $"{baseName}_{attempt}" : $"{stem}_{attempt}{ext}");
            string full = Path.Combine(trashDir, candidate);
            if (!File.Exists(full) && !Directory.Exists(full)) return full;
        }
        return Path.Combine(trashDir, $"{baseName}_{Guid.NewGuid():N}");
    }

    private static void MoveFileOrDirectoryWithoutPermanentDelete(string srcPath, string destPath)
    {
        if (Directory.Exists(srcPath))
        {
            Directory.Move(srcPath, destPath);
        }
        else if (File.Exists(srcPath))
        {
            File.Move(srcPath, destPath);
        }
        else
        {
            throw new FileNotFoundException($"対象が見つかりません: {srcPath}", srcPath);
        }
    }
}
/// <summary>
/// v1.1.24: 左右ファイル一覧ペインの各カラム幅を文字幅・ペイン幅に応じて自動計算する共通ヘルパー。
/// 補助列（サイズ・更新日時・種類）を文字切れしない最適幅に収め、残りの最大幅を名前列へ配分する。
/// </summary>
public static class PaneColumnLayoutCalculator
{
    public readonly record struct PaneColumnWidths(
        int NameWidth,
        int SizeWidth,
        int ModifiedWidth,
        int TypeWidth,
        int PermissionsWidth = 0);

    public static PaneColumnWidths Compute(
        int availablePaneWidth,
        int measuredNameWidth,
        int measuredSizeWidth,
        int measuredModifiedWidth,
        int measuredTypeWidth,
        int minNameWidth,
        int minSizeWidth,
        int minModifiedWidth,
        int minTypeWidth,
        int maxNameExpansionWidth = 1200,
        int measuredPermissionsWidth = 0,
        int minPermissionsWidth = 0)
    {
        int wSize = Math.Max(minSizeWidth, measuredSizeWidth);
        int wMod = Math.Max(minModifiedWidth, measuredModifiedWidth);
        int wType = Math.Max(minTypeWidth, measuredTypeWidth);
        int wPerm = (minPermissionsWidth > 0 || measuredPermissionsWidth > 0)
            ? Math.Max(minPermissionsWidth, measuredPermissionsWidth)
            : 0;

        // P2-06 (v1.1.29): ペイン幅が狭い場合、まずは補助列の余剰幅（実測値 - 最小幅）を比率で圧縮して
        // できる限り全列を画面内に収める。全列の最小幅合計よりさらに狭い場合は各列の最小幅を保ち、
        // UI 側の横スクロールで属性列まで確実に参照できるようにする。
        int auxTotal = wSize + wMod + wType + wPerm;
        if (availablePaneWidth > 0 && minNameWidth + auxTotal > availablePaneWidth)
        {
            int deficit = (minNameWidth + auxTotal) - availablePaneWidth;
            int exSize = Math.Max(0, wSize - minSizeWidth);
            int exMod = Math.Max(0, wMod - minModifiedWidth);
            int exType = Math.Max(0, wType - minTypeWidth);
            int exPerm = wPerm > 0 ? Math.Max(0, wPerm - minPermissionsWidth) : 0;
            int totalExcess = exSize + exMod + exType + exPerm;

            if (totalExcess > 0)
            {
                int shrink = Math.Min(deficit, totalExcess);
                int cutSize = Math.Min(exSize, (int)Math.Floor((double)shrink * exSize / totalExcess));
                int cutMod = Math.Min(exMod, (int)Math.Floor((double)shrink * exMod / totalExcess));
                int cutType = Math.Min(exType, (int)Math.Floor((double)shrink * exType / totalExcess));
                int cutPerm = Math.Min(exPerm, (int)Math.Floor((double)shrink * exPerm / totalExcess));

                wSize -= cutSize;
                wMod -= cutMod;
                wType -= cutType;
                wPerm -= cutPerm;

                int rem = shrink - (cutSize + cutMod + cutType + cutPerm);
                while (rem > 0)
                {
                    bool progressed = false;
                    if (rem > 0 && wPerm > minPermissionsWidth) { wPerm--; rem--; progressed = true; }
                    if (rem > 0 && wMod > minModifiedWidth) { wMod--; rem--; progressed = true; }
                    if (rem > 0 && wSize > minSizeWidth) { wSize--; rem--; progressed = true; }
                    if (rem > 0 && wType > minTypeWidth) { wType--; rem--; progressed = true; }
                    if (!progressed) break;
                }
                auxTotal = wSize + wMod + wType + wPerm;
            }
        }

        int wName = Math.Max(minNameWidth, availablePaneWidth - auxTotal);
        return new PaneColumnWidths(wName, wSize, wMod, wType, wPerm);
    }

    public static double EstimateDisplayPixelWidth(string? text, double asciiCharPx = 7.4, double wideCharPx = 13.0, double horizontalPaddingPx = 22.0)
    {
        if (string.IsNullOrEmpty(text)) return horizontalPaddingPx;
        double total = horizontalPaddingPx;
        foreach (Rune r in text.EnumerateRunes())
        {
            bool isWide = r.Value >= 0x1100;
            total += isWide ? wideCharPx : asciiCharPx;
        }
        return Math.Ceiling(total);
    }
}
