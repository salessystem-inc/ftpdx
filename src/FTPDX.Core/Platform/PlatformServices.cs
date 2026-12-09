using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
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

public interface ISecretProtector
{
    string Protect(string plainText);
    string Unprotect(string protectedText);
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
    public T ExecuteWithLock<T>(string lockName, string? lockDirectory, TimeSpan timeout, string timeoutMessage, Func<T> action)
    {
        using var mutex = new Mutex(false, lockName);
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

    public string Unprotect(string protectedText)
    {
        if (string.IsNullOrEmpty(protectedText)) return "";
        if (!OperatingSystem.IsWindows()) return "";
        if (protectedText.StartsWith(UnixAesGcmSecretProtector.FormatPrefix, StringComparison.Ordinal))
        {
            // 他OS形式で暗号化されたブックマークが持ち込まれた場合は安全に空文字を返す
            return "";
        }
        try
        {
            byte[] encrypted = Convert.FromBase64String(protectedText);
            byte[] decrypted = UnprotectWindows(encrypted);
            return Encoding.UTF8.GetString(decrypted);
        }
        catch
        {
            return "";
        }
    }

    [SupportedOSPlatform("windows")]
    private static byte[] ProtectWindows(byte[] data)
        => ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);

    [SupportedOSPlatform("windows")]
    private static byte[] UnprotectWindows(byte[] encrypted)
        => ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
}

/// <summary>
/// macOS (Keychain) / Linux (libsecret / Secret Service) 向け AES-256-GCM 秘密情報保護。
/// ・256-bit マスター鍵 1 本のみを OS キーリングへ格納し、個別パスワードはインプロセスで AES-256-GCM 暗号化する（Keychain プロンプト連発を防止）。
/// ・ヘッドレス環境やキーリング不在環境では 0700 ディレクトリ内の 0600 ユーザー専用鍵ファイルへ安全フォールバックし、平文保存は一切行わない。
/// ・明示的なユーザーマスターパスワード指定 (PBKDF2-SHA256) にも対応。
/// </summary>
public sealed class UnixAesGcmSecretProtector : ISecretProtector
{
    public const string FormatPrefix = "enc:v1:aesgcm:";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Pbkdf2Iterations = 310_000;
    private static readonly byte[] AssociatedData = Encoding.UTF8.GetBytes("FTPDX.Secret.v1");

    private readonly object _keySync = new();
    private byte[]? _cachedMasterKey;
    private string? _cachedKeySourceDir;
    private string? _masterPassword;

    internal string? KeyDirectoryOverrideForTest { get; set; }
    internal bool DisableOsKeyringForTest { get; set; }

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
        _cachedKeySourceDir = null;
    }

    public string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        byte[] key = GetOrCreateMasterKey();
        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] cipher = new byte[plainBytes.Length];
        byte[] tag = new byte[TagSize];

        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plainBytes, cipher, tag, AssociatedData);
        }

        byte[] payload = new byte[NonceSize + TagSize + cipher.Length];
        Buffer.BlockCopy(nonce, 0, payload, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, payload, NonceSize, TagSize);
        Buffer.BlockCopy(cipher, 0, payload, NonceSize + TagSize, cipher.Length);
        return FormatPrefix + Convert.ToBase64String(payload);
    }

    public string Unprotect(string protectedText)
    {
        if (string.IsNullOrEmpty(protectedText)) return "";
        if (!protectedText.StartsWith(FormatPrefix, StringComparison.Ordinal))
        {
            // Windows DPAPI 形式など別OS形式が持ち込まれた場合は安全に空文字を返す
            return "";
        }

        try
        {
            byte[] payload = Convert.FromBase64String(protectedText[FormatPrefix.Length..]);
            if (payload.Length < NonceSize + TagSize) return "";

            byte[] key = GetOrCreateMasterKey();
            var nonce = payload.AsSpan(0, NonceSize);
            var tag = payload.AsSpan(NonceSize, TagSize);
            var cipher = payload.AsSpan(NonceSize + TagSize);
            byte[] plain = new byte[cipher.Length];

            using (var aes = new AesGcm(key, TagSize))
            {
                aes.Decrypt(nonce, cipher, tag, plain, AssociatedData);
            }
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return "";
        }
    }

    private byte[] GetOrCreateMasterKey()
    {
        string keyDir = !string.IsNullOrWhiteSpace(KeyDirectoryOverrideForTest)
            ? KeyDirectoryOverrideForTest!
            : PlatformServices.AppDataPaths.GetAppDataDirectory();

        lock (_keySync)
        {
            if (_cachedMasterKey != null && string.Equals(_cachedKeySourceDir, keyDir, StringComparison.Ordinal))
            {
                return _cachedMasterKey;
            }

            if (!string.IsNullOrEmpty(_masterPassword))
            {
                byte[] derived = DeriveKeyFromPassword(keyDir, _masterPassword!);
                _cachedMasterKey = derived;
                _cachedKeySourceDir = keyDir;
                return derived;
            }

            if (!DisableOsKeyringForTest && string.IsNullOrWhiteSpace(KeyDirectoryOverrideForTest))
            {
                byte[]? fromKeyring = TryLoadOrCreateOsKeyringMasterKey();
                if (fromKeyring != null)
                {
                    _cachedMasterKey = fromKeyring;
                    _cachedKeySourceDir = keyDir;
                    return fromKeyring;
                }
            }

            byte[] fromFile = LoadOrCreatePrivateKeyFile(keyDir);
            _cachedMasterKey = fromFile;
            _cachedKeySourceDir = keyDir;
            return fromFile;
        }
    }

    private static byte[] DeriveKeyFromPassword(string keyDir, string password)
    {
        PlatformServices.AppDataPaths.EnsureSecureDirectory(keyDir);
        string saltPath = Path.Combine(keyDir, ".master.salt");
        byte[] salt;
        if (File.Exists(saltPath))
        {
            byte[] raw = File.ReadAllBytes(saltPath);
            salt = raw.Length >= 16 ? raw : RandomNumberGenerator.GetBytes(16);
        }
        else
        {
            salt = RandomNumberGenerator.GetBytes(16);
            string tmp = $"{saltPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(tmp, salt);
            PlatformServices.AppDataPaths.EnsureSecureFile(tmp);
            File.Move(tmp, saltPath, overwrite: true);
            PlatformServices.AppDataPaths.EnsureSecureFile(saltPath);
        }

        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            KeySize);
    }

    private static byte[] LoadOrCreatePrivateKeyFile(string keyDir)
    {
        PlatformServices.AppDataPaths.EnsureSecureDirectory(keyDir);
        string keyPath = Path.Combine(keyDir, ".master.key");
        if (File.Exists(keyPath))
        {
            string hex = File.ReadAllText(keyPath, Encoding.UTF8).Trim();
            byte[] parsed = Convert.FromHexString(hex);
            if (parsed.Length == KeySize)
            {
                PlatformServices.AppDataPaths.EnsureSecureFile(keyPath);
                return parsed;
            }
        }

        byte[] newKey = RandomNumberGenerator.GetBytes(KeySize);
        string tmp = $"{keyPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, Convert.ToHexString(newKey), new UTF8Encoding(false));
            PlatformServices.AppDataPaths.EnsureSecureFile(tmp);
            File.Move(tmp, keyPath, overwrite: true);
            PlatformServices.AppDataPaths.EnsureSecureFile(keyPath);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
        return newKey;
    }

    private static byte[]? TryLoadOrCreateOsKeyringMasterKey()
    {
        if (OperatingSystem.IsMacOS())
        {
            string? existing = TryRunCommand("/usr/bin/security", new[] { "find-generic-password", "-s", "jp.ftpdx.masterkey", "-a", "default", "-w" }, null);
            if (!string.IsNullOrWhiteSpace(existing))
            {
                try
                {
                    byte[] parsed = Convert.FromHexString(existing.Trim());
                    if (parsed.Length == KeySize) return parsed;
                }
                catch { }
            }

            byte[] created = RandomNumberGenerator.GetBytes(KeySize);
            string hex = Convert.ToHexString(created);
            string? stored = TryRunCommand("/usr/bin/security", new[] { "add-generic-password", "-U", "-s", "jp.ftpdx.masterkey", "-a", "default", "-w", hex }, null);
            if (stored != null) return created;
            return null;
        }

        if (OperatingSystem.IsLinux())
        {
            string? existing = TryRunCommand("secret-tool", new[] { "lookup", "application", "ftpdx", "purpose", "masterkey" }, null);
            if (!string.IsNullOrWhiteSpace(existing))
            {
                try
                {
                    byte[] parsed = Convert.FromHexString(existing.Trim());
                    if (parsed.Length == KeySize) return parsed;
                }
                catch { }
            }

            byte[] created = RandomNumberGenerator.GetBytes(KeySize);
            string hex = Convert.ToHexString(created);
            string? stored = TryRunCommand("secret-tool", new[] { "store", "--label=FTPDX Master Key", "application", "ftpdx", "purpose", "masterkey" }, hex);
            if (stored != null) return created;
            return null;
        }

        return null;
    }

    private static string? TryRunCommand(string fileName, IReadOnlyList<string> args, string? stdinText)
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
            foreach (string a in args) psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc == null) return null;

            if (stdinText != null)
            {
                proc.StandardInput.Write(stdinText);
                proc.StandardInput.Close();
            }

            string output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            return proc.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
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
