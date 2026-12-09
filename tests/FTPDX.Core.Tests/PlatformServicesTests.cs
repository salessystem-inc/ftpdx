using System;
using System.IO;
using System.Text;
using System.Threading;
using FTPDX;
using Xunit;

namespace FTPDX.Core.Tests;

[Collection("FtpdxSequentialTests")]
public sealed class PlatformServicesTests : IDisposable
{
    private readonly string _tempRoot;

    public PlatformServicesTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ftpdx_plat_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        DefaultAppDataPathProvider.DirectoryOverrideForTest = null;
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void UnixFileCrossProcessLock_SupportsSameThreadReentrancyAndTimesOutAcrossContendingThreads()
    {
        // Step 1 (v1.0.0): Verify UnixFileCrossProcessLock works identically to Windows Mutex
        // (same-thread reentrant, cross-thread/process exclusive with deterministic timeout).
        string lockDir = Path.Combine(_tempRoot, "locks");
        var fileLock = new UnixFileCrossProcessLock();
        const string lockName = "Local\\FTPDX.UnitTest.Reentrant";

        // 1) Same-thread nested lock MUST succeed (reentrant)
        int nestedResult = fileLock.ExecuteWithLock(lockName, lockDir, TimeSpan.FromSeconds(5), "outer timeout", () =>
            fileLock.ExecuteWithLock(lockName, lockDir, TimeSpan.FromSeconds(5), "inner timeout", () => 42));
        Assert.Equal(42, nestedResult);

        // 2) Different thread holding lock MUST cause TimeoutException for contending thread
        using var heldEvent = new ManualResetEventSlim(false);
        using var releaseEvent = new ManualResetEventSlim(false);
        var holder = new Thread(() =>
        {
            using var h = fileLock.TryAcquireHandle(lockName, lockDir, TimeSpan.FromSeconds(5));
            Assert.NotNull(h);
            heldEvent.Set();
            releaseEvent.Wait(TimeSpan.FromSeconds(5));
        }) { IsBackground = true };

        holder.Start();
        Assert.True(heldEvent.Wait(TimeSpan.FromSeconds(3)));
        try
        {
            Assert.Throws<TimeoutException>(() =>
                fileLock.ExecuteWithLock(lockName, lockDir, TimeSpan.FromMilliseconds(150), "contended timeout", () => 1));
        }
        finally
        {
            releaseEvent.Set();
            holder.Join(3000);
        }

        // 3) After release, lock MUST be immediately re-acquirable
        int afterRelease = fileLock.ExecuteWithLock(lockName, lockDir, TimeSpan.FromSeconds(5), "post-release timeout", () => 99);
        Assert.Equal(99, afterRelease);
    }

    [Fact]
    public void UnixAesGcmSecretProtector_EncryptsWithUniqueNonces_DetectsTamper_AndSupportsMasterPassword()
    {
        // Step 1 (v1.0.0): Verify AES-256-GCM secret protection across all 3 OSes
        string keyDir = Path.Combine(_tempRoot, "secret_keys");
        var protector = new UnixAesGcmSecretProtector
        {
            DisableOsKeyringForTest = true,
            KeyDirectoryOverrideForTest = keyDir
        };

        const string secret = "P@ssw0rd_日本語_🚀_12345!";
        string enc1 = protector.Protect(secret);
        string enc2 = protector.Protect(secret);

        Assert.StartsWith(UnixAesGcmSecretProtector.FormatPrefix, enc1);
        Assert.NotEqual(enc1, enc2); // Random 12-byte nonce per encryption
        Assert.Equal(secret, protector.Unprotect(enc1));
        Assert.Equal(secret, protector.Unprotect(enc2));

        // Reloading key from disk (simulating process restart) decrypts identically
        protector.InvalidateCachedKey();
        Assert.Equal(secret, protector.Unprotect(enc1));

        // Tampered ciphertext MUST fail authentication tag check and return empty string safely
        byte[] rawPayload = Convert.FromBase64String(enc1[UnixAesGcmSecretProtector.FormatPrefix.Length..]);
        rawPayload[^1] ^= 0xFF;
        string tampered = UnixAesGcmSecretProtector.FormatPrefix + Convert.ToBase64String(rawPayload);
        Assert.Equal("", protector.Unprotect(tampered));

        // Foreign raw Base64 (e.g. Windows DPAPI token) MUST return empty string safely without throwing
        Assert.Equal("", protector.Unprotect(Convert.ToBase64String(Encoding.UTF8.GetBytes("FAKE_DPAPI_BLOB"))));

        // Master password PBKDF2 mode
        string pwKeyDir = Path.Combine(_tempRoot, "pw_keys");
        var pwProtector = new UnixAesGcmSecretProtector
        {
            DisableOsKeyringForTest = true,
            KeyDirectoryOverrideForTest = pwKeyDir
        };
        pwProtector.ConfigureMasterPassword("CorrectHorseBatteryStaple!");
        string pwEnc = pwProtector.Protect("s3-secret-access-key");
        Assert.Equal("s3-secret-access-key", pwProtector.Unprotect(pwEnc));

        pwProtector.ConfigureMasterPassword("WrongPassword!");
        Assert.Equal("", pwProtector.Unprotect(pwEnc));
    }

    [Fact]
    public void PlatformPathService_PortableInvalidFileNameChars_ProducesIdenticalSanitizedNamesAcrossAllOS()
    {
        // Step 1 (v1.0.0): Colon ':' and Windows forbidden chars MUST sanitize deterministically on Windows, macOS, and Linux!
        var invalidChars = PlatformServices.PathService.GetPortableInvalidFileNameChars();
        Assert.Contains(':', invalidChars);
        Assert.Contains('*', invalidChars);
        Assert.Contains('?', invalidChars);
        Assert.Contains('"', invalidChars);
        Assert.Contains('<', invalidChars);
        Assert.Contains('>', invalidChars);
        Assert.Contains('|', invalidChars);

        string dlRoot = Path.Combine(_tempRoot, "portable_sanitize");
        Directory.CreateDirectory(dlRoot);
        string safe = FtpTransferEngine.BuildSafeLocalPath(dlRoot, "/data:a/report:1.csv", out bool transformed);
        Assert.True(transformed);
        Assert.Contains("data_a_4abbbad1", safe);
        Assert.DoesNotContain(":", Path.GetRelativePath(dlRoot, safe));
    }

    [Fact]
    public void ValidateNoReparsePointFromRoot_AllowsNormalTempRoot_AndBlocksUserCreatedSymlink()
    {
        // Step 1 (v1.0.0): Even on macOS where /var -> private/var is a system symlink,
        // normal files inside _tempRoot MUST pass, while user-created symlinks inside _tempRoot MUST be blocked!
        string normalDir = Path.Combine(_tempRoot, "normal_dir");
        Directory.CreateDirectory(normalDir);
        string normalFile = Path.Combine(normalDir, "ok.txt");
        File.WriteAllText(normalFile, "OK", new UTF8Encoding(false));

        FtpTransferEngine.ValidateNoReparsePointFromRoot(normalFile);
        FtpTransferEngine.ValidateNoReparsePointInPathHierarchy(_tempRoot, normalFile);

        // Create an actual user symlink on Unix (or Windows if developer mode / privilege allows)
        string targetDir = Path.Combine(_tempRoot, "real_target");
        Directory.CreateDirectory(targetDir);
        string linkDir = Path.Combine(_tempRoot, "user_symlink");
        bool createdLink = false;
        try
        {
            Directory.CreateSymbolicLink(linkDir, targetDir);
            createdLink = true;
        }
        catch (UnauthorizedAccessException)
        {
            // Windows without SeCreateSymbolicLinkPrivilege skips symlink creation cleanly
        }
        catch (IOException)
        {
        }

        if (createdLink)
        {
            Assert.Throws<InvalidOperationException>(() =>
                FtpTransferEngine.ValidateNoReparsePointFromRoot(Path.Combine(linkDir, "escape.txt")));
            Assert.Throws<InvalidOperationException>(() =>
                FtpTransferEngine.ValidateNoReparsePointInPathHierarchy(_tempRoot, Path.Combine(linkDir, "escape.txt")));
        }
    }

    [Fact]
    public void PlatformPathService_IsDirectoryCaseSensitive_MatchesActualVolumeBehavior()
    {
        string probeDir = Path.Combine(_tempRoot, "cs_probe");
        Directory.CreateDirectory(probeDir);

        bool detected = PlatformServices.PathService.IsDirectoryCaseSensitive(probeDir);
        if (OperatingSystem.IsWindows())
        {
            Assert.False(detected);
        }
        else
        {
            // Verify against live probe on the same directory
            string fLower = Path.Combine(probeDir, "verify_case_a.tmp");
            string fUpper = Path.Combine(probeDir, "verify_case_A.tmp");
            File.WriteAllText(fLower, "x");
            bool expectedCaseSensitive = !File.Exists(fUpper);
            Assert.Equal(expectedCaseSensitive, detected);
        }
    }

    [Fact]
    public void MacOsLaunchAgentStartupManager_WritesValidEscapedPlistAndTogglesCleanly()
    {
        string fakeAgentsDir = Path.Combine(_tempRoot, "LaunchAgents");
        string fakeExeDir = Path.Combine(_tempRoot, "Apps & Tools");
        Directory.CreateDirectory(fakeExeDir);
        string fakeExe = Path.Combine(fakeExeDir, "FTPDX");
        File.WriteAllText(fakeExe, "#!/bin/sh\n");

        var mgr = new MacOsLaunchAgentStartupManager
        {
            LaunchAgentsDirOverride = fakeAgentsDir,
            ExecutablePathOverride = fakeExe
        };

        Assert.False(mgr.IsStartupEnabled());
        mgr.SetStartupEnabled(true);
        Assert.True(mgr.IsStartupEnabled());
        Assert.True(File.Exists(mgr.PlistPath));

        string plistContent = File.ReadAllText(mgr.PlistPath, Encoding.UTF8);
        Assert.Contains(MacOsLaunchAgentStartupManager.PlistLabel, plistContent);
        Assert.Contains("Apps &amp; Tools", plistContent); // Properly XML-escaped!
        Assert.Contains("<true/>", plistContent);

        mgr.SetStartupEnabled(false);
        Assert.False(mgr.IsStartupEnabled());
        Assert.False(File.Exists(mgr.PlistPath));
    }

    [Fact]
    public void LinuxXdgAutostartStartupManager_WritesValidDesktopEntryAndTogglesCleanly()
    {
        string fakeAutostart = Path.Combine(_tempRoot, "autostart");
        string fakeExe = Path.Combine(_tempRoot, "FTPDX");
        File.WriteAllText(fakeExe, "#!/bin/sh\n");

        var mgr = new LinuxXdgAutostartStartupManager
        {
            AutostartDirOverride = fakeAutostart,
            ExecutablePathOverride = fakeExe
        };

        Assert.False(mgr.IsStartupEnabled());
        mgr.SetStartupEnabled(true);
        Assert.True(mgr.IsStartupEnabled());
        Assert.True(File.Exists(mgr.DesktopFilePath));

        string content = File.ReadAllText(mgr.DesktopFilePath, Encoding.UTF8);
        Assert.Contains("[Desktop Entry]", content);
        Assert.Contains("Type=Application", content);
        Assert.Contains($"Exec=\"{Path.GetFullPath(fakeExe)}\"", content);

        mgr.SetStartupEnabled(false);
        Assert.False(mgr.IsStartupEnabled());
        Assert.False(File.Exists(mgr.DesktopFilePath));
    }

    [Fact]
    public void DefaultAppDataPathProvider_ResolvesOsStandardPath_AndAppliesSecureUnixPermissions()
    {
        var provider = new DefaultAppDataPathProvider();
        DefaultAppDataPathProvider.DirectoryOverrideForTest = null;
        string defaultDir = provider.GetAppDataDirectory();
        Assert.False(string.IsNullOrWhiteSpace(defaultDir));
        if (OperatingSystem.IsMacOS())
        {
            Assert.Contains("Library/Application Support/FTPDX", defaultDir);
        }
        else if (OperatingSystem.IsWindows())
        {
            Assert.EndsWith("FTPDX", defaultDir, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.EndsWith("ftpdx", defaultDir, StringComparison.OrdinalIgnoreCase);
        }

        string testSecDir = Path.Combine(_tempRoot, "secure_appdata");
        provider.EnsureSecureDirectory(testSecDir);
        string testSecFile = Path.Combine(testSecDir, "secret.json");
        File.WriteAllText(testSecFile, "{}", new UTF8Encoding(false));
        provider.EnsureSecureFile(testSecFile);

        if (!OperatingSystem.IsWindows())
        {
            var dirMode = File.GetUnixFileMode(testSecDir);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, dirMode);
            var fileMode = File.GetUnixFileMode(testSecFile);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, fileMode);
        }
    }

    [Fact]
    public void ThemePalette_LightAndDarkHexTokens_AreValidAndConsistent()
    {
        // Step 2 (v1.1.0): Verify shared Light/Dark HEX palette matches WinForms ThemeManager RGB values!
        var light = ThemePalette.FromName("Light");
        var dark = ThemePalette.FromName("Dark");
        var fallback = ThemePalette.FromName("UnknownTheme");

        Assert.False(light.IsDark);
        Assert.True(dark.IsDark);
        Assert.Equal(light, fallback);

        Assert.Equal("#F0F4F9", light.BgWindowHex);
        Assert.Equal("#2563EB", light.AccentPrimaryHex);
        Assert.Equal("#16A34A", light.AccentSuccessHex);
        Assert.Equal("#DC2626", light.AccentDangerHex);

        Assert.Equal("#14161C", dark.BgWindowHex);
        Assert.Equal("#3B82F6", dark.AccentPrimaryHex);
        Assert.Equal("#22C55E", dark.AccentSuccessHex);
        Assert.Equal("#EF4444", dark.AccentDangerHex);
    }

    [Fact]
    public void ThemePalette_FormatBytes_FormatsZeroKbMbGbAndNegativeCleanly()
    {
        Assert.Equal("", ThemePalette.FormatBytes(-1));
        Assert.Equal("0 B", ThemePalette.FormatBytes(0));
        Assert.Equal("512 B", ThemePalette.FormatBytes(512));
        Assert.Equal("1.5 KB", ThemePalette.FormatBytes(1536));
        Assert.Equal("2.00 MB", ThemePalette.FormatBytes(2L * 1024 * 1024));
        Assert.Equal("3.00 GB", ThemePalette.FormatBytes(3L * 1024 * 1024 * 1024));
    }

    [Fact]
    public void LogSanitizer_MasksPasswordsAndEmbeddedUrlCredentialsAcrossAllPlatforms()
    {
        Assert.Equal("", LogSanitizer.Sanitize(null));
        Assert.Equal("PASS ***", LogSanitizer.Sanitize("PASS MySecret123"));
        Assert.Equal("password=***", LogSanitizer.Sanitize("password=TopSecret!"));
        Assert.Equal("https://alice:***@dav.example.com/dav", LogSanitizer.Sanitize("https://alice:hunter2@dav.example.com/dav"));
    }

    [Fact]
    public void LocalizationManager_ReloadAndSwitchLanguage_ResolvesJapaneseAndEnglishKeysCleanly()
    {
        LocalizationManager.ReloadLanguages();
        Assert.True(LocalizationManager.SetLanguage("ja"));
        Assert.Equal("ja", LocalizationManager.CurrentCode);
        Assert.Contains("FTPDX", LocalizationManager.T("app.title", "v1.1.0"));

        Assert.True(LocalizationManager.SetLanguage("en"));
        Assert.Equal("en", LocalizationManager.CurrentCode);
        Assert.Contains("FTPDX", LocalizationManager.T("app.title", "v1.1.0"));

        // Restore ja default
        Assert.True(LocalizationManager.SetLanguage("ja"));
    }

    [Fact]
    public void UnixFileCrossProcessLock_IsolatesLockFilesIntoDotLocksSubdirectory()
    {
        // v1.1.1: Lock files MUST live under .locks/ subdirectory so data directories (dlmap/journal) stay clean
        string dataDir = Path.Combine(_tempRoot, "clean_data_dir");
        Directory.CreateDirectory(dataDir);
        var fileLock = new UnixFileCrossProcessLock();

        string resolved = UnixFileCrossProcessLock.ResolveLockFilePath("Local\\FTPDX.CleanTest", dataDir);
        string expectedLocksDir = Path.GetFullPath(Path.Combine(dataDir, ".locks"));
        Assert.Equal(expectedLocksDir, Path.GetDirectoryName(resolved));

        int v = fileLock.ExecuteWithLock("Local\\FTPDX.CleanTest", dataDir, TimeSpan.FromSeconds(5), "timeout", () => 123);
        Assert.Equal(123, v);
        Assert.Empty(Directory.GetFiles(dataDir)); // Data dir itself has 0 stray .lock files!
    }

    [Fact]
    public void DownloadOwnership_CaseSensitiveVolume_StillSeparatesFileAppAndFolderAppAcrossSessions()
    {
        // v1.1.1: Even on case-sensitive Linux ext4, committing file /App and then downloading /app/index.php
        // (and vice versa: committing /DirX/a.txt and then downloading file /dirx) MUST stay separated under OrdinalIgnoreCase!
        string root = Path.Combine(_tempRoot, "v111_case_file_dir_sep");
        Directory.CreateDirectory(root);
        DownloadPathOwnershipMap.MapDirectoryOverride = Path.Combine(_tempRoot, "v111_dlmap");
        DownloadPathOwnershipMap.InvalidateInMemoryCache();
        try
        {
            const string resKey = "ftp.example.com|21|u";

            string candFileApp = FtpTransferEngine.BuildSafeLocalPath(root, "/App", out bool t1);
            string tmp1 = FtpTransferEngine.BuildIndependentLocalTempPath(candFileApp);
            File.WriteAllText(tmp1, "FILE_APP", new UTF8Encoding(false));
            string savedFileApp = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                root, candFileApp, "/App", resKey, t1,
                (dest, ow) => File.Move(tmp1, dest, overwrite: ow),
                candidateExistedBeforeDownload: false);

            string candDirUpper = FtpTransferEngine.BuildSafeLocalPath(root, "/DirX/a.txt", out bool t2);
            Directory.CreateDirectory(Path.GetDirectoryName(candDirUpper)!);
            string tmp2 = FtpTransferEngine.BuildIndependentLocalTempPath(candDirUpper);
            File.WriteAllText(tmp2, "DIRX_A", new UTF8Encoding(false));
            string savedDirUpper = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                root, candDirUpper, "/DirX/a.txt", resKey, t2,
                (dest, ow) => { Directory.CreateDirectory(Path.GetDirectoryName(dest)!); File.Move(tmp2, dest, overwrite: ow); },
                candidateExistedBeforeDownload: false);

            DownloadPathOwnershipMap.InvalidateInMemoryCache();

            string candAppIdx = FtpTransferEngine.BuildSafeLocalPath(root, "/app/index.php", out bool t3);
            string tmp3 = FtpTransferEngine.BuildIndependentLocalTempPath(Path.Combine(root, "tmp_app_idx"));
            File.WriteAllText(tmp3, "APP_IDX", new UTF8Encoding(false));
            string savedAppIdx = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                root, candAppIdx, "/app/index.php", resKey, t3,
                (dest, ow) => { Directory.CreateDirectory(Path.GetDirectoryName(dest)!); File.Move(tmp3, dest, overwrite: ow); },
                candidateExistedBeforeDownload: false);

            string candFileDirx = FtpTransferEngine.BuildSafeLocalPath(root, "/dirx", out bool t4);
            string tmp4 = FtpTransferEngine.BuildIndependentLocalTempPath(Path.Combine(root, "tmp_dirx"));
            File.WriteAllText(tmp4, "FILE_DIRX", new UTF8Encoding(false));
            string savedFileDirx = DownloadPathOwnershipMap.CommitDownloadedFileAtomically(
                root, candFileDirx, "/dirx", resKey, t4,
                (dest, ow) => File.Move(tmp4, dest, overwrite: ow),
                candidateExistedBeforeDownload: false);

            Assert.NotEqual(savedFileApp, Path.GetDirectoryName(savedAppIdx)!, StringComparer.OrdinalIgnoreCase);
            Assert.NotEqual(Path.GetDirectoryName(savedDirUpper)!, savedFileDirx, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            DownloadPathOwnershipMap.MapDirectoryOverride = null;
            DownloadPathOwnershipMap.InvalidateInMemoryCache();
        }
    }
}

