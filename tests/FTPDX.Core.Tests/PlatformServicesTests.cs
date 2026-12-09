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

        Assert.StartsWith(UnixAesGcmSecretProtector.FormatPrefixV2, enc1);
        Assert.NotEqual(enc1, enc2); // Random 12-byte nonce per encryption
        Assert.Equal(secret, protector.Unprotect(enc1));
        Assert.Equal(secret, protector.Unprotect(enc2));

        // Reloading key from disk (simulating process restart) decrypts identically
        protector.InvalidateCachedKey();
        Assert.True(protector.TryUnprotect(enc1, out string afterRestart));
        Assert.Equal(secret, afterRestart);

        // Tampered ciphertext MUST fail authentication tag check and return false / empty string safely
        int lastColon = enc1.LastIndexOf(':');
        byte[] rawPayload = Convert.FromBase64String(enc1[(lastColon + 1)..]);
        rawPayload[^1] ^= 0xFF;
        string tampered = enc1[..(lastColon + 1)] + Convert.ToBase64String(rawPayload);
        Assert.False(protector.TryUnprotect(tampered, out string tamperedOut));
        Assert.Equal("", tamperedOut);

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

    [Fact]
    public void TransferSessionGuard_AllowsOnlyExactConfirmedSessionAndPath_AndRejectsMismatch()
    {
        // P1-01 (v1.1.2): Priority CI test #1 — "確認した転送先にだけ送る"
        Assert.True(TransferSessionGuard.CanProceedWithConfirmedTarget(
            isRemoteViewBoundToActiveSession: true,
            expectedSessionId: "sess-1",
            currentSessionId: "sess-1",
            expectedRemotePath: "/public_html/app",
            currentRemotePath: "/public_html/app/"));

        // Must reject if remote view is still loading / unbound
        Assert.False(TransferSessionGuard.CanProceedWithConfirmedTarget(
            isRemoteViewBoundToActiveSession: false,
            expectedSessionId: "sess-1",
            currentSessionId: "sess-1",
            expectedRemotePath: "/public_html/app",
            currentRemotePath: "/public_html/app"));

        // Must reject if connection session changed while confirmation dialog was open
        Assert.False(TransferSessionGuard.CanProceedWithConfirmedTarget(
            isRemoteViewBoundToActiveSession: true,
            expectedSessionId: "sess-1",
            currentSessionId: "sess-2",
            expectedRemotePath: "/public_html/app",
            currentRemotePath: "/public_html/app"));

        // Must reject if directory listing finished and updated _remoteLoadedPath to another folder!
        Assert.False(TransferSessionGuard.CanProceedWithConfirmedTarget(
            isRemoteViewBoundToActiveSession: true,
            expectedSessionId: "sess-1",
            currentSessionId: "sess-1",
            expectedRemotePath: "/staging",
            currentRemotePath: "/production"));
    }

    [Fact]
    public void UploadBackupConfigValidator_RejectsEmptyOrInvalidBackupDirWhenEnabled_AndAllowsWhenDisabled()
    {
        // P1-02 (v1.1.2): Priority CI test #2 — "バックアップ未設定なら送らない"
        // Disabled -> allowed with null config
        Assert.True(UploadBackupConfigValidator.TryValidate(false, "", "prod.example.com", out var offCfg, out _));
        Assert.Null(offCfg);

        // Enabled + empty / whitespace -> MUST return false (NEVER fall back to null/no-backup!)
        Assert.False(UploadBackupConfigValidator.TryValidate(true, "", "prod.example.com", out var emptyCfg, out string err1));
        Assert.Null(emptyCfg);
        Assert.Equal("backup.dir_required", err1);

        Assert.False(UploadBackupConfigValidator.TryValidate(true, "   ", "prod.example.com", out var wsCfg, out _));
        Assert.Null(wsCfg);

        // Enabled + valid writable directory -> returns non-null config with AbortOnBackupFailure=true
        string validDir = Path.Combine(_tempRoot, "valid_backup_root");
        Assert.True(UploadBackupConfigValidator.TryValidate(true, validDir, "prod.example.com", out var okCfg, out string errOk));
        Assert.NotNull(okCfg);
        Assert.Equal("", errOk);
        Assert.True(okCfg!.AbortOnBackupFailure);
        Assert.True(Directory.Exists(validDir));
    }

    [Fact]
    public async System.Threading.Tasks.Task UnixAesGcmSecretProtector_KeyIdBinding_SurvivesKeyringFlap_SerializesConcurrentInit_AndReportsFailure()
    {
        // P1-03 (v1.1.2): Priority CI test #3 — "再起動後も同じ鍵で復号できる" + concurrent init safety!
        string keyDir = Path.Combine(_tempRoot, "p103_key_stability");
        Directory.CreateDirectory(keyDir);

        // Scenario A: Saved with keyfile (.master.key) while keyring was unavailable ->
        //             On restart, OS keyring becomes available -> MUST STILL decrypt the kf-tagged secret
        //             and MUST keep using the bound .master.meta source without switching keys!
        byte[]? fakeKeyringSlot = null;
        var p1 = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = keyDir,
            DisableOsKeyringForTest = true
        };
        const string secretA = "StableSecret_AcrossKeyringFlap!99";
        string tokenKf = p1.Protect(secretA);
        Assert.StartsWith("enc:v2:kf:", tokenKf);

        // Restart with simulated keyring suddenly available!
        var p2 = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = keyDir,
            DisableOsKeyringForTest = false,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceSecretService,
            TestKeyringLoadOverride = () => fakeKeyringSlot,
            TestKeyringStoreOverride = k => { fakeKeyringSlot = (byte[])k.Clone(); return true; }
        };
        Assert.True(p2.TryUnprotect(tokenKf, out string decryptedAfterFlap));
        Assert.Equal(secretA, decryptedAfterFlap);

        // Saving a second secret on p2 MUST stay on the same persisted kf key (never silently switch to ss)
        string tokenKf2 = p2.Protect("SecondSecret");
        Assert.StartsWith("enc:v2:kf:", tokenKf2);
        Assert.Null(fakeKeyringSlot);

        // Scenario B: Saved with OS keyring -> later keyring becomes locked/unavailable ->
        //             TryUnprotect MUST return false (never silently generate a different key or wipe data!)
        string krDir = Path.Combine(_tempRoot, "p103_keyring_locked");
        Directory.CreateDirectory(krDir);
        byte[]? simulatedKr = null;
        bool keyringAvailable = true;

        var pKr1 = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = krDir,
            DisableOsKeyringForTest = false,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceKeychain,
            TestKeyringLoadOverride = () => keyringAvailable ? simulatedKr : null,
            TestKeyringStoreOverride = k => { if (!keyringAvailable) return false; simulatedKr = (byte[])k.Clone(); return true; }
        };
        string tokenKc = pKr1.Protect("MacKeychainSecret!");
        Assert.StartsWith("enc:v2:kc:", tokenKc);

        // Lock keyring & simulate restart
        keyringAvailable = false;
        pKr1.InvalidateCachedKey();
        Assert.False(pKr1.TryUnprotect(tokenKc, out string failOut));
        Assert.Equal("", failOut);

        // Unlock keyring again -> original token decrypts cleanly!
        keyringAvailable = true;
        Assert.True(pKr1.TryUnprotect(tokenKc, out string recoveredOut));
        Assert.Equal("MacKeychainSecret!", recoveredOut);

        // Scenario C: Concurrent first-time initialization from 4 threads -> ALL share the exact same key!
        string raceDir = Path.Combine(_tempRoot, "p103_concurrent_init");
        Directory.CreateDirectory(raceDir);
        var tokens = new string[4];
        var tasks = new System.Threading.Tasks.Task[4];
        for (int i = 0; i < 4; i++)
        {
            int idx = i;
            tasks[i] = System.Threading.Tasks.Task.Run(() =>
            {
                var procProt = new UnixAesGcmSecretProtector
                {
                    KeyDirectoryOverrideForTest = raceDir,
                    DisableOsKeyringForTest = true
                };
                tokens[idx] = procProt.Protect($"ConcurrentSecret_{idx}");
            });
        }
        await System.Threading.Tasks.Task.WhenAll(tasks);

        var verifier = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = raceDir,
            DisableOsKeyringForTest = true
        };
        for (int i = 0; i < 4; i++)
        {
            Assert.True(verifier.TryUnprotect(tokens[i], out string dec));
            Assert.Equal($"ConcurrentSecret_{i}", dec);
        }
    }

    [Fact]
    public void UnixAesGcmSecretProtector_TryRunCommandBounded_TimesOutSlowChildProcessWithinDeadline()
    {
        // P2-07 (v1.1.2): Slow child process that holds stdout open MUST be killed and return null within timeout!
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string? res;
        if (OperatingSystem.IsWindows())
        {
            res = UnixAesGcmSecretProtector.TryRunCommandBounded("cmd.exe", new[] { "/c", "ping -n 10 127.0.0.1 >nul" }, null, timeoutMs: 300);
        }
        else
        {
            res = UnixAesGcmSecretProtector.TryRunCommandBounded("/bin/sh", new[] { "-c", "sleep 10" }, null, timeoutMs: 300);
        }
        sw.Stop();

        Assert.Null(res);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"Expected bounded timeout < 4s, took {sw.Elapsed.TotalSeconds:0.0}s");
    }

    [Fact]
    public void FtpTransferEngine_DeduplicateLocalSelectionTargets_PreservesCaseDistinctFilesOnCaseSensitiveVolume()
    {
        // P2-02 (v1.1.2): On case-sensitive volumes (Linux ext4), App.js and app.js MUST BOTH be preserved!
        string dir = Path.Combine(_tempRoot, "p202_case_upload");
        Directory.CreateDirectory(dir);
        string upper = Path.Combine(dir, "App.js");
        string lower = Path.Combine(dir, "app.js");

        var targets = new[]
        {
            new LocalSelectionTarget(upper, IsDirectory: false),
            new LocalSelectionTarget(lower, IsDirectory: false),
            new LocalSelectionTarget(upper, IsDirectory: false) // exact duplicate
        };

        var deduped = FtpTransferEngine.DeduplicateLocalSelectionTargets(targets);
        if (!OperatingSystem.IsWindows() && PlatformServices.PathService.IsDirectoryCaseSensitive(dir))
        {
            Assert.Equal(2, deduped.Count);
            Assert.Contains(deduped, t => t.LocalPath == upper);
            Assert.Contains(deduped, t => t.LocalPath == lower);
        }
        else
        {
            Assert.Single(deduped);
        }
    }

    [Fact]
    public void DownloadPlanning_DirectoryEntryLookupCache_EnumeratesEachParentFolderAtMostOnceForManyFiles()
    {
        // P2-11 (v1.1.2): Planning collision resolution for 100 files in the same folder MUST enumerate disk at most once!
        string dlRoot = Path.Combine(_tempRoot, "p211_cache_dl");
        string subDir = Path.Combine(dlRoot, "assets");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "existing.txt"), "EXIST", new UTF8Encoding(false));

        var jobs = new System.Collections.Generic.List<TransferJob>();
        for (int i = 0; i < 100; i++)
        {
            string rem = $"/assets/file_{i:000}.dat";
            string loc = FtpTransferEngine.BuildSafeLocalPath(dlRoot, rem);
            jobs.Add(new TransferJob(rem, loc, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot));
        }

        var cache = new DirectoryEntryLookupCache();
        var resolved = FtpTransferEngine.DeduplicateAndResolveDownloadCollisions(
            jobs, null, "ftp.example.com|21|u", DownloadOwnershipIndex.Empty, null, cache);

        Assert.Equal(100, resolved.Count);
        // Only dlRoot and dlRoot/assets (<= 2 directories) should ever be enumerated across all 100 files!
        Assert.InRange(cache.DiskEnumerationCount, 1, 2);
    }

    [Fact]
    public void UnixAesGcmSecretProtector_LegacyWithoutMeta_LockedKeyringError_FailsClosedAndNeverOverwritesExistingKey()
    {
        // P1-01 (v1.1.3): Legacy upgrade environment where .master.meta does NOT exist yet,
        // and the OS keyring already holds an existing key, but lookup fails (locked / D-Bus error).
        // Protect() MUST throw (fail closed) and MUST NEVER call store to overwrite the existing keyring key!
        string keyDir = Path.Combine(_tempRoot, "p101_legacy_locked_kr");
        Directory.CreateDirectory(keyDir);

        byte[] originalKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        bool storeWasCalled = false;

        var protLocked = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = keyDir,
            DisableOsKeyringForTest = false,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceKeychain,
            TestKeyringLookupDetailedOverride = () => new UnixAesGcmSecretProtector.KeyringLookupResult(
                UnixAesGcmSecretProtector.KeyringLookupStatus.ErrorOrLocked, null, "Keychain is locked (-25308)"),
            TestKeyringStoreDetailedOverride = _ =>
            {
                storeWasCalled = true;
                return new UnixAesGcmSecretProtector.KeyringStoreResult(UnixAesGcmSecretProtector.KeyringStoreStatus.Stored, originalKey);
            }
        };

        // Saving while keyring is locked MUST fail closed without calling store and without creating .master.key or .master.meta!
        Assert.Throws<InvalidOperationException>(() => protLocked.Protect("NewPassword123"));
        Assert.False(storeWasCalled);
        Assert.False(File.Exists(Path.Combine(keyDir, ".master.key")));
        Assert.False(File.Exists(Path.Combine(keyDir, ".master.meta")));

        // Once unlocked, lookup returns Found with the original key -> migrates cleanly into .master.meta without calling store!
        protLocked.TestKeyringLookupDetailedOverride = () => new UnixAesGcmSecretProtector.KeyringLookupResult(
            UnixAesGcmSecretProtector.KeyringLookupStatus.Found, originalKey);
        string encrypted = protLocked.Protect("MigratedPassword!");
        Assert.False(storeWasCalled);
        Assert.StartsWith("enc:v2:kc:", encrypted);
        Assert.True(File.Exists(Path.Combine(keyDir, ".master.meta")));
        Assert.True(protLocked.TryUnprotect(encrypted, out string dec));
        Assert.Equal("MigratedPassword!", dec);
    }

    [Fact]
    public void UnixAesGcmSecretProtector_CorruptMetaOrDuplicateStoreRace_ReusesExistingKeyWithoutOverwrite()
    {
        // P1-01 (v1.1.3):
        // Case A: Corrupt .master.meta MUST fail closed (never treated as missing!)
        string corruptDir = Path.Combine(_tempRoot, "p101_corrupt_meta");
        Directory.CreateDirectory(corruptDir);
        File.WriteAllText(Path.Combine(corruptDir, ".master.meta"), "{ NOT_VALID_JSON", new UTF8Encoding(false));

        bool storeCalledOnCorrupt = false;
        var protCorrupt = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = corruptDir,
            DisableOsKeyringForTest = false,
            TestKeyringLookupDetailedOverride = () => new UnixAesGcmSecretProtector.KeyringLookupResult(
                UnixAesGcmSecretProtector.KeyringLookupStatus.NotFound),
            TestKeyringStoreDetailedOverride = k =>
            {
                storeCalledOnCorrupt = true;
                return new UnixAesGcmSecretProtector.KeyringStoreResult(UnixAesGcmSecretProtector.KeyringStoreStatus.Stored, k);
            }
        };
        Assert.Throws<InvalidDataException>(() => protCorrupt.Protect("SecretShouldFail"));
        Assert.False(storeCalledOnCorrupt);

        // Case B: Store hits AlreadyExisted (-25299 duplicate race) -> MUST adopt the existing key returned, NOT the newly generated one!
        string dupDir = Path.Combine(_tempRoot, "p101_dup_race");
        Directory.CreateDirectory(dupDir);
        byte[] winnerKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        string expectedKeyId = UnixAesGcmSecretProtector.ComputeKeyId(winnerKey);

        var protRace = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = dupDir,
            DisableOsKeyringForTest = false,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceKeychain,
            TestKeyringLookupDetailedOverride = () => new UnixAesGcmSecretProtector.KeyringLookupResult(
                UnixAesGcmSecretProtector.KeyringLookupStatus.NotFound),
            TestKeyringStoreDetailedOverride = _ => new UnixAesGcmSecretProtector.KeyringStoreResult(
                UnixAesGcmSecretProtector.KeyringStoreStatus.AlreadyExisted, (byte[])winnerKey.Clone())
        };

        string token = protRace.Protect("RaceProtectedSecret");
        Assert.StartsWith($"enc:v2:kc:{expectedKeyId}:", token);

        // Re-verify decryption using winnerKey directly after cache invalidation
        protRace.InvalidateCachedKey();
        protRace.TestKeyringLookupDetailedOverride = () => new UnixAesGcmSecretProtector.KeyringLookupResult(
            UnixAesGcmSecretProtector.KeyringLookupStatus.Found, winnerKey);
        Assert.True(protRace.TryUnprotect(token, out string decrypted));
        Assert.Equal("RaceProtectedSecret", decrypted);
    }

    [Fact]
    public void FtpTransferEngine_UploadCaseOnlyCollision_BlockedInPreviewAndExecution_AllowedOnS3()
    {
        // P2-04 (v1.1.3): App.js and app.js targeting the same remote folder MUST be detected and blocked
        // on potentially case-insensitive protocols (WebDAV/FTP/SFTP), while allowed on strictly case-sensitive Amazon S3!
        var jobs = new System.Collections.Generic.List<TransferJob>
        {
            new("/web/App.js", "/tmp/App.js", 100, IsUpload: true),
            new("/web/app.js", "/tmp/app.js", 120, IsUpload: true),
            new("/web/readme.md", "/tmp/readme.md", 50, IsUpload: true)
        };

        // 1) WebDAV -> App.js and app.js collide and are blocked; readme.md remains!
        var davJobs = new System.Collections.Generic.List<TransferJob>(jobs);
        var davErrors = new System.Collections.Generic.List<FailedTransferItem>();
        int blockedDav = FtpTransferEngine.SeparateCaseOnlyUploadCollisions(
            davJobs, davErrors, EncryptionOption.WebDavHttps, "site|443|u", null, "s1");

        Assert.Equal(2, blockedDav);
        Assert.Equal(2, davErrors.Count);
        Assert.Single(davJobs);
        Assert.Equal("/web/readme.md", davJobs[0].RemotePath);

        // 2) Amazon S3 -> strictly case-sensitive object keys -> 0 blocked, all 3 preserved!
        var s3Jobs = new System.Collections.Generic.List<TransferJob>(jobs);
        var s3Errors = new System.Collections.Generic.List<FailedTransferItem>();
        int blockedS3 = FtpTransferEngine.SeparateCaseOnlyUploadCollisions(
            s3Jobs, s3Errors, EncryptionOption.AmazonS3, "s3|443|k", null, "s1");

        Assert.Equal(0, blockedS3);
        Assert.Empty(s3Errors);
        Assert.Equal(3, s3Jobs.Count);
    }

    [Fact]
    public void FtpTransferEngine_CaptureLocalSelectionTargets_PreservesCaseDistinctFilesOnCaseSensitiveVolume()
    {
        // P2-04 (v1.1.3): CaptureLocalSelectionTargets (used by D&D and string[] overloads) MUST preserve App.js & app.js on case-sensitive FS!
        string dir = Path.Combine(_tempRoot, "p204_capture_case");
        Directory.CreateDirectory(dir);
        string upper = Path.Combine(dir, "App.js");
        string lower = Path.Combine(dir, "app.js");
        File.WriteAllText(upper, "UPPER", new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows() && PlatformServices.PathService.IsDirectoryCaseSensitive(dir))
        {
            File.WriteAllText(lower, "LOWER", new UTF8Encoding(false));
            var captured = FtpTransferEngine.CaptureLocalSelectionTargets(new[] { upper, lower, upper });
            Assert.Equal(2, captured.Length);
            Assert.Contains(captured, t => t.LocalPath == upper && !t.IsDirectory);
            Assert.Contains(captured, t => t.LocalPath == lower && !t.IsDirectory);
        }
        else
        {
            var captured = FtpTransferEngine.CaptureLocalSelectionTargets(new[] { upper, lower });
            Assert.Single(captured);
        }
    }

    [Fact]
    public void DownloadScanAndPlan_SharedDirectoryEntryLookupCache_ReusedAcrossScanAndCollisionResolution()
    {
        // P2-08 (v1.1.3): Sharing one DirectoryEntryLookupCache across initial scan candidate resolution AND
        // DeduplicateAndResolveDownloadCollisions MUST enumerate the target folder at most once total!
        string dlRoot = Path.Combine(_tempRoot, "p208_shared_scan_cache");
        string assetsDir = Path.Combine(dlRoot, "assets");
        Directory.CreateDirectory(assetsDir);
        File.WriteAllText(Path.Combine(assetsDir, "seed.txt"), "SEED", new UTF8Encoding(false));

        var sharedCache = new DirectoryEntryLookupCache();
        var jobs = new System.Collections.Generic.List<TransferJob>();
        const string resKey = "ftp.example.com|21|u";

        // Simulate ScanRecursiveAsync resolving 50 files in /assets using the shared cache
        for (int i = 0; i < 50; i++)
        {
            string rem = $"/assets/item_{i:000}.bin";
            string baseLoc = FtpTransferEngine.BuildSafeLocalPath(dlRoot, rem, out bool tr);
            string loc = FtpTransferEngine.ResolveDownloadLocalPathWithOwnershipMap(
                dlRoot, baseLoc, rem, $"{resKey}|{rem}", tr, DownloadOwnershipIndex.Empty, dirLookupCache: sharedCache);
            jobs.Add(new TransferJob(rem, loc, 10, IsUpload: false, TransferJobKind.FileTransfer, dlRoot));
        }

        // Followed by final batch collision resolution reusing the exact same cache
        var resolved = FtpTransferEngine.DeduplicateAndResolveDownloadCollisions(
            jobs, null, resKey, DownloadOwnershipIndex.Empty, null, sharedCache);

        Assert.Equal(50, resolved.Count);
        Assert.InRange(sharedCache.DiskEnumerationCount, 1, 2);
    }
}

