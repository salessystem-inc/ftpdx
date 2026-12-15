using System.Collections.Concurrent;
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
        UploadRecoveryJournal.JournalDirectoryOverride = Path.Combine(_tempRoot, "journal");
    }

    public void Dispose()
    {
        FtpTransferEngine.BackupManifestLockTimeoutOverrideForTest = null;
        UploadRecoveryJournal.JournalDirectoryOverride = null;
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

    /// <summary>
    /// Faithful in-memory simulation of Linux libsecret / secret-tool behavior where
    /// `secret-tool store` OVERWRITES any item with the exact same attribute dictionary!
    /// Used to verify P1 (v1.1.4) non-overwriting key_id storage & lookup-to-store race safety.
    /// </summary>
    private sealed class FakeLinuxSecretServiceStore
    {
        private sealed record StoredSecret(string Key, string? KeyId, long Created, string SecretHex);
        private readonly object _sync = new();
        private readonly Dictionary<string, StoredSecret> _items = new(StringComparer.Ordinal);
        private long _clock = 1700000000;
        public int StoreCount { get; private set; }
        public int OverwriteCount { get; private set; }
        public bool ReturnNewestFirstInLookup { get; set; }
        public Action<string, IReadOnlyList<string>>? OnBeforeCommand { get; set; }

        public void SeedLegacyItemWithTimestamp(byte[] key, long unixSeconds)
        {
            lock (_sync)
            {
                string attrKey = "application=ftpdx|purpose=masterkey";
                _items[attrKey] = new StoredSecret(attrKey, null, unixSeconds, Convert.ToHexString(key));
            }
        }

        public void SeedTaggedItemWithTimestamp(byte[] key, long unixSeconds)
        {
            lock (_sync)
            {
                string kid = UnixAesGcmSecretProtector.ComputeKeyId(key);
                string attrKey = $"application=ftpdx|key_id={kid}|purpose=masterkey";
                _items[attrKey] = new StoredSecret(attrKey, kid, unixSeconds, Convert.ToHexString(key));
            }
        }

        public void SeedLegacyItem(byte[] key)
        {
            lock (_sync)
            {
                string attrKey = "application=ftpdx|purpose=masterkey";
                _items[attrKey] = new StoredSecret(attrKey, null, ++_clock, Convert.ToHexString(key));
            }
        }

        public void SeedTaggedItem(byte[] key)
        {
            lock (_sync)
            {
                string kid = UnixAesGcmSecretProtector.ComputeKeyId(key);
                string attrKey = $"application=ftpdx|key_id={kid}|purpose=masterkey";
                _items[attrKey] = new StoredSecret(attrKey, kid, ++_clock, Convert.ToHexString(key));
            }
        }

        public int ItemCount { get { lock (_sync) return _items.Count; } }

        public UnixAesGcmSecretProtector.BoundedCommandResult Execute(string fileName, IReadOnlyList<string> args, string? stdinText, int timeoutMs)
        {
            OnBeforeCommand?.Invoke(fileName, args);
            if (!string.Equals(fileName, "secret-tool", StringComparison.Ordinal) || args.Count == 0)
            {
                return new UnixAesGcmSecretProtector.BoundedCommandResult(false, true, false, -1, "", "not found");
            }

            string verb = args[0];
            var attrs = new SortedDictionary<string, string>(StringComparer.Ordinal);
            int i = 1;
            while (i < args.Count)
            {
                if (args[i].StartsWith("--", StringComparison.Ordinal)) { i++; continue; }
                if (i + 1 < args.Count)
                {
                    attrs[args[i]] = args[i + 1];
                    i += 2;
                }
                else break;
            }

            string exactAttrKey = string.Join("|", attrs.Select(kv => $"{kv.Key}={kv.Value}"));

            lock (_sync)
            {
                if (verb == "store")
                {
                    StoreCount++;
                    if (_items.ContainsKey(exactAttrKey)) OverwriteCount++;
                    attrs.TryGetValue("key_id", out string? kid);
                    _items[exactAttrKey] = new StoredSecret(exactAttrKey, kid, ++_clock, (stdinText ?? "").Trim());
                    return new UnixAesGcmSecretProtector.BoundedCommandResult(true, false, false, 0, "", "");
                }

                if (verb == "lookup")
                {
                    if (!ReturnNewestFirstInLookup && _items.TryGetValue(exactAttrKey, out var found))
                    {
                        return new UnixAesGcmSecretProtector.BoundedCommandResult(true, false, false, 0, found.SecretHex + "\n", "");
                    }
                    // Simulate libsecret subset lookup (when ReturnNewestFirstInLookup=true, newer tagged item shadows legacy item!)
                    var subsetQuery = _items.Values
                        .Where(item => attrs.All(kv =>
                            (kv.Key == "application" && kv.Value == "ftpdx") ||
                            (kv.Key == "purpose" && kv.Value == "masterkey") ||
                            (kv.Key == "key_id" && string.Equals(item.KeyId, kv.Value, StringComparison.Ordinal))));
                    var subsetMatches = (ReturnNewestFirstInLookup
                        ? subsetQuery.OrderByDescending(item => item.Created)
                        : subsetQuery.OrderBy(item => item.Created)).ToList();
                    if (subsetMatches.Count > 0)
                    {
                        return new UnixAesGcmSecretProtector.BoundedCommandResult(true, false, false, 0, subsetMatches[0].SecretHex + "\n", "");
                    }
                    return new UnixAesGcmSecretProtector.BoundedCommandResult(true, false, false, 1, "", "");
                }

                if (verb == "search")
                {
                    var matches = _items.Values
                        .Where(item => !attrs.TryGetValue("key_id", out string? reqKid) || string.Equals(item.KeyId, reqKid, StringComparison.Ordinal))
                        .OrderBy(item => item.Created)
                        .ToList();
                    if (matches.Count == 0)
                    {
                        return new UnixAesGcmSecretProtector.BoundedCommandResult(true, false, false, 1, "", "");
                    }
                    // Real libsecret 0.21.7 behavior: item blocks (including secret + formatted created timestamp) go to STDOUT,
                    // while attribute.* = ... lines go to STDERR!
                    var sbOut = new StringBuilder();
                    var sbErr = new StringBuilder();
                    int idx = 1;
                    foreach (var m in matches)
                    {
                        string createdText = DateTimeOffset.FromUnixTimeSeconds(m.Created).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
                        sbOut.AppendLine($"[/org/freedesktop/secrets/collection/login/{idx++}]");
                        sbOut.AppendLine("label = FTPDX Master Key");
                        sbOut.AppendLine($"secret = {m.SecretHex}");
                        sbOut.AppendLine($"created = {createdText}");
                        sbOut.AppendLine($"modified = {createdText}");
                        sbOut.AppendLine("schema = org.freedesktop.Secret.Generic");

                        sbErr.AppendLine("attribute.application = ftpdx");
                        sbErr.AppendLine("attribute.purpose = masterkey");
                        if (!string.IsNullOrEmpty(m.KeyId))
                        {
                            sbErr.AppendLine($"attribute.key_id = {m.KeyId}");
                        }
                    }
                    return new UnixAesGcmSecretProtector.BoundedCommandResult(true, false, false, 0, sbOut.ToString(), sbErr.ToString());
                }

                return new UnixAesGcmSecretProtector.BoundedCommandResult(true, false, false, 1, "", "unknown verb");
            }
        }
    }

    [Fact]
    public void UnixAesGcmSecretProtector_LinuxSecretService_LookupToStoreRaceAcrossConfigDirs_NeverOverwritesExistingKey()
    {
        // P1 (v1.1.4): Simulate a real race BETWEEN secret-tool search/lookup and secret-tool store
        // across two different config directories! Even when another process inserts a key right before
        // `secret-tool store` runs:
        // 1) Existing key (both tagged key_id AND legacy keyless) MUST NEVER be overwritten (OverwriteCount == 0).
        // 2) Post-store re-fetch adopts the canonical earlier key before committing .master.meta.
        // 3) Secrets encrypted under BOTH keys remain 100% decryptable on restart!
        var fakeService = new FakeLinuxSecretServiceStore();
        byte[] racerKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        string racerKeyId = UnixAesGcmSecretProtector.ComputeKeyId(racerKey);

        string dirA = Path.Combine(_tempRoot, "p1_linux_race_dirA");
        string dirB = Path.Combine(_tempRoot, "p1_linux_race_dirB");
        string lockDirA = Path.Combine(_tempRoot, "p1_linux_lockA");
        string lockDirB = Path.Combine(_tempRoot, "p1_linux_lockB");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        // Inject a competing process's tagged key right between Process B's pre-check and `secret-tool store`!
        bool injected = false;
        fakeService.OnBeforeCommand = (_, args) =>
        {
            if (!injected && args.Count > 0 && args[0] == "store")
            {
                injected = true;
                fakeService.SeedTaggedItem(racerKey);
            }
        };

        var protB = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = dirB,
            UserGlobalKeyringLockDirectoryOverrideForTest = lockDirB,
            ForceLinuxKeyringPathForTest = true,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceSecretService,
            TestCommandRunnerOverride = fakeService.Execute
        };

        string tokenFromB = protB.Protect("SecretAfterRace!");
        Assert.Equal(0, fakeService.OverwriteCount); // ZERO overwrites!
        Assert.StartsWith($"enc:v2:ss:{racerKeyId}:", tokenFromB); // Adopted canonical earlier racerKey via post-store re-fetch!

        // Simulate Process A restarting and decrypting data encrypted with racerKey, AND Process B restarting
        var protARestart = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = dirA,
            UserGlobalKeyringLockDirectoryOverrideForTest = lockDirA,
            ForceLinuxKeyringPathForTest = true,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceSecretService,
            TestCommandRunnerOverride = fakeService.Execute
        };
        Assert.True(protARestart.TryUnprotect(tokenFromB, out string decFromA));
        Assert.Equal("SecretAfterRace!", decFromA);

        // Also test racing against a LEGACY keyless item (application=ftpdx, purpose=masterkey)
        var legacyService = new FakeLinuxSecretServiceStore();
        byte[] legacyKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        string legacyKeyId = UnixAesGcmSecretProtector.ComputeKeyId(legacyKey);
        string dirLegacy = Path.Combine(_tempRoot, "p1_linux_legacy_race");
        Directory.CreateDirectory(dirLegacy);
        bool injectedLegacy = false;
        legacyService.OnBeforeCommand = (_, args) =>
        {
            if (!injectedLegacy && args.Count > 0 && args[0] == "store")
            {
                injectedLegacy = true;
                legacyService.SeedLegacyItem(legacyKey);
            }
        };

        var protLegacyRace = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = dirLegacy,
            UserGlobalKeyringLockDirectoryOverrideForTest = Path.Combine(_tempRoot, "p1_linux_legacy_lock"),
            ForceLinuxKeyringPathForTest = true,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceSecretService,
            TestCommandRunnerOverride = legacyService.Execute
        };

        string tokenLegacy = protLegacyRace.Protect("LegacyPreserved!");
        Assert.Equal(0, legacyService.OverwriteCount); // Legacy keyless item was NEVER overwritten!
        Assert.StartsWith($"enc:v2:ss:{legacyKeyId}:", tokenLegacy); // Post-store re-fetch prioritized legacy item!
        protLegacyRace.InvalidateCachedKey();
        Assert.True(protLegacyRace.TryUnprotect(tokenLegacy, out string decLegacy));
        Assert.Equal("LegacyPreserved!", decLegacy);
    }

    [Fact]
    public async System.Threading.Tasks.Task UnixAesGcmSecretProtector_LinuxSecretService_UserGlobalLockSerializesDifferentConfigDirectories()
    {
        // P1 (v1.1.4): Two different config directories sharing the same user-global lock MUST serialize
        // initialization so only 1 master key is ever stored in Secret Service and both dirs share it!
        var fakeService = new FakeLinuxSecretServiceStore();
        string sharedGlobalLockDir = Path.Combine(_tempRoot, "p1_shared_user_global_lock");
        string dir1 = Path.Combine(_tempRoot, "p1_cfg_dir_1");
        string dir2 = Path.Combine(_tempRoot, "p1_cfg_dir_2");
        Directory.CreateDirectory(dir1);
        Directory.CreateDirectory(dir2);

        string token1 = "";
        string token2 = "";

        var t1 = System.Threading.Tasks.Task.Run(() =>
        {
            var p = new UnixAesGcmSecretProtector
            {
                KeyDirectoryOverrideForTest = dir1,
                UserGlobalKeyringLockDirectoryOverrideForTest = sharedGlobalLockDir,
                ForceLinuxKeyringPathForTest = true,
                TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceSecretService,
                TestCommandRunnerOverride = fakeService.Execute
            };
            token1 = p.Protect("Dir1Secret");
        });

        var t2 = System.Threading.Tasks.Task.Run(() =>
        {
            var p = new UnixAesGcmSecretProtector
            {
                KeyDirectoryOverrideForTest = dir2,
                UserGlobalKeyringLockDirectoryOverrideForTest = sharedGlobalLockDir,
                ForceLinuxKeyringPathForTest = true,
                TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceSecretService,
                TestCommandRunnerOverride = fakeService.Execute
            };
            token2 = p.Protect("Dir2Secret");
        });

        await System.Threading.Tasks.Task.WhenAll(t1, t2);

        Assert.Equal(1, fakeService.StoreCount);
        Assert.Equal(0, fakeService.OverwriteCount);
        Assert.Equal(1, fakeService.ItemCount);

        // Both tokens share the exact same keyId prefix (enc:v2:ss:<sameKeyId>:)
        string prefix1 = token1[..token1.LastIndexOf(':')];
        string prefix2 = token2[..token2.LastIndexOf(':')];
        Assert.Equal(prefix1, prefix2);

        var verify = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = dir1,
            UserGlobalKeyringLockDirectoryOverrideForTest = sharedGlobalLockDir,
            ForceLinuxKeyringPathForTest = true,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceSecretService,
            TestCommandRunnerOverride = fakeService.Execute
        };
        Assert.True(verify.TryUnprotect(token1, out string d1));
        Assert.True(verify.TryUnprotect(token2, out string d2));
        Assert.Equal("Dir1Secret", d1);
        Assert.Equal("Dir2Secret", d2);
    }

    [Fact]
    public async System.Threading.Tasks.Task RetryFailedItemsAsync_CaseOnlyUploadCollision_BlockedBeforeBackupAndUpload()
    {
        // P2-01 (v1.1.4): Real end-to-end test via local HTTP WebDAV server proving that retrying
        // colliding /web/App.js and /web/app.js upload failures blocks BOTH BEFORE backup or PUT!
        string srcDir = Path.Combine(_tempRoot, "p201_retry_collision_src");
        string bkDir = Path.Combine(_tempRoot, "p201_retry_collision_bk");
        Directory.CreateDirectory(srcDir);
        string localA = Path.Combine(srcDir, "file_upper.js");
        string localB = Path.Combine(srcDir, "file_lower.js");
        File.WriteAllText(localA, "UPPER_CONTENT", new UTF8Encoding(false));
        File.WriteAllText(localB, "LOWER_CONTENT", new UTF8Encoding(false));

        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        int putOrGetCount = 0;

        var serverTask = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                while (!stopCts.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(stopCts.Token);
                    _ = System.Threading.Tasks.Task.Run(async () =>
                    {
                        using (tcp)
                        using (var ns = tcp.GetStream())
                        {
                            try
                            {
                                var buf = new byte[4096];
                                int r = await ns.ReadAsync(buf.AsMemory(0, buf.Length), stopCts.Token);
                                string req = Encoding.ASCII.GetString(buf, 0, Math.Max(0, r));
                                if (req.StartsWith("PROPFIND ", StringComparison.OrdinalIgnoreCase))
                                {
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 207 Multi-Status\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), stopCts.Token);
                                    return;
                                }
                                Interlocked.Increment(ref putOrGetCount);
                                await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), stopCts.Token);
                            }
                            catch { }
                        }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", port, "", "", EncryptionOption.WebDavHttp, WebDavBasePath: "/");
            await using var engine = new FtpTransferEngine();
            await engine.ConnectAsync(conn, _ => { }, CancellationToken.None);

            string siteKey = engine.ActiveSiteKey;
            var retryItems = new System.Collections.Generic.List<FailedTransferItem>
            {
                new(new TransferJob("/web/App.js", localA, 13, IsUpload: true), "prior collision", DateTime.Now, siteKey, conn.Host, conn.Port, conn.User, engine.ActiveSessionId),
                new(new TransferJob("/web/app.js", localB, 13, IsUpload: true), "prior collision", DateTime.Now, siteKey, conn.Host, conn.Port, conn.User, engine.ActiveSessionId)
            };

            var res = await engine.RetryFailedItemsAsync(
                retryItems,
                maxConcurrency: 2,
                skipSameSize: false,
                overwritePolicy: new UploadOverwritePolicy(alwaysOverwrite: true),
                log: _ => { },
                onProgress: (_, _, _, _, _) => { },
                ct: CancellationToken.None,
                backupConfig: new UploadBackupConfig(bkDir, "testsite", AbortOnBackupFailure: true));

            Assert.Equal(0, Volatile.Read(ref putOrGetCount)); // ZERO backup GETs and ZERO upload PUTs!
            Assert.Equal(0, res.Completed);
            Assert.Equal(2, res.Failed);
            Assert.Equal(2, res.Failures.Count);
            Assert.All(res.Failures, f => Assert.Contains("大文字・小文字", f.ErrorMessage));
        }
        finally
        {
            stopCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public void TransferSessionGuard_CanStartRemoteOperation_BlocksConnectingDisconnectingAndBusyStates()
    {
        // P2-02 (v1.1.4): Unified guard MUST block transfers/mutations while connecting (including initial listing),
        // disconnecting, transferring, mutating, or running recovery!
        Assert.True(TransferSessionGuard.CanStartRemoteOperation(
            isConfigured: true, isConnecting: false, isDisconnecting: false, isRemoteListValid: true,
            remoteLoadedSessionId: "s1", activeSessionId: "s1", remoteLoadedPath: "/app",
            isTransferring: false, isRemoteMutationRunning: false, isRecoveryOperationRunning: false));

        // Connecting (initial listing still in progress) -> MUST be blocked
        Assert.False(TransferSessionGuard.CanStartRemoteOperation(
            isConfigured: true, isConnecting: true, isDisconnecting: false, isRemoteListValid: true,
            remoteLoadedSessionId: "s1", activeSessionId: "s1", remoteLoadedPath: "/app",
            isTransferring: false, isRemoteMutationRunning: false, isRecoveryOperationRunning: false));

        // Disconnecting -> MUST be blocked
        Assert.False(TransferSessionGuard.CanStartRemoteOperation(
            isConfigured: true, isConnecting: false, isDisconnecting: true, isRemoteListValid: true,
            remoteLoadedSessionId: "s1", activeSessionId: "s1", remoteLoadedPath: "/app",
            isTransferring: false, isRemoteMutationRunning: false, isRecoveryOperationRunning: false));

        // Remote mutation or recovery running -> MUST be blocked
        Assert.False(TransferSessionGuard.CanStartRemoteOperation(
            isConfigured: true, isConnecting: false, isDisconnecting: false, isRemoteListValid: true,
            remoteLoadedSessionId: "s1", activeSessionId: "s1", remoteLoadedPath: "/app",
            isTransferring: false, isRemoteMutationRunning: true, isRecoveryOperationRunning: false));
        Assert.False(TransferSessionGuard.CanStartRemoteOperation(
            isConfigured: true, isConnecting: false, isDisconnecting: false, isRemoteListValid: true,
            remoteLoadedSessionId: "s1", activeSessionId: "s1", remoteLoadedPath: "/app",
            isTransferring: false, isRemoteMutationRunning: false, isRecoveryOperationRunning: true));
    }

    [Fact]
    public void UnixAesGcmSecretProtector_LinuxSecretService_NormalAttributeStdErrSucceeds_AndRealStdErrFailsClosed()
    {
        // P1 (v1.1.5): libsecret 0.21.x writes `attribute.* = ...` to stderr on normal `search --all` success.
        // Normal attribute lines MUST NOT be treated as errors, while genuine error lines MUST fail closed!
        const string normalAttrStdErr = "attribute.application = ftpdx\nattribute.purpose = masterkey\nattribute.key_id = 1234abcd\n";
        Assert.False(UnixAesGcmSecretProtector.HasRealSecretToolStdErr(normalAttrStdErr, out string noErr));
        Assert.Equal("", noErr);

        const string mixedRealErr = "attribute.application = ftpdx\nsecret-tool: Cannot autolaunch D-Bus without X11 $DISPLAY\n";
        Assert.True(UnixAesGcmSecretProtector.HasRealSecretToolStdErr(mixedRealErr, out string extractedErr));
        Assert.Contains("Cannot autolaunch D-Bus", extractedErr);

        // End-to-end: First-time Protect() against FakeLinuxSecretServiceStore (which writes attribute.* to stderr)
        // MUST succeed and re-decrypt cleanly after restart!
        var fakeService = new FakeLinuxSecretServiceStore();
        string keyDir = Path.Combine(_tempRoot, "p1_v115_stderr_ok");
        string lockDir = Path.Combine(_tempRoot, "p1_v115_stderr_lock");
        Directory.CreateDirectory(keyDir);

        var prot = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = keyDir,
            UserGlobalKeyringLockDirectoryOverrideForTest = lockDir,
            ForceLinuxKeyringPathForTest = true,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceSecretService,
            TestCommandRunnerOverride = fakeService.Execute
        };

        string enc = prot.Protect("LinuxKeyringWorks_日本語!");
        Assert.StartsWith("enc:v2:ss:", enc);
        prot.InvalidateCachedKey();
        Assert.True(prot.TryUnprotect(enc, out string dec));
        Assert.Equal("LinuxKeyringWorks_日本語!", dec);

        // If secret-tool reports a locked keyring / unlock error on stderr, Protect() MUST fail closed (never overwrite)!
        string errDir = Path.Combine(_tempRoot, "p1_v115_real_stderr_fail");
        Directory.CreateDirectory(errDir);
        var protErr = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = errDir,
            UserGlobalKeyringLockDirectoryOverrideForTest = lockDir,
            ForceLinuxKeyringPathForTest = true,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceSecretService,
            TestCommandRunnerOverride = (_, _, _, _) => new UnixAesGcmSecretProtector.BoundedCommandResult(
                true, false, false, 1, "", "secret-tool: Cannot unlock keyring collection: item is locked")
        };
        Assert.Throws<InvalidOperationException>(() => protErr.Protect("ShouldFailClosed"));
    }

    [Fact]
    public void UnixAesGcmSecretProtector_LinuxSecretService_CoexistingOldAndNewKeys_DecryptsBothAndParsesIsoCreatedTime()
    {
        // P2-01 (v1.1.5):
        // 1) ParseSecretToolTimestampTicks parses libsecret ISO/datetime strings AND unix timestamps accurately.
        Assert.True(UnixAesGcmSecretProtector.TryParseSecretToolTimestampTicks("2026-01-15 09:30:00", out long tOld));
        Assert.True(UnixAesGcmSecretProtector.TryParseSecretToolTimestampTicks("2026-12-10 01:05:00", out long tNew));
        Assert.True(tOld < tNew);
        Assert.True(UnixAesGcmSecretProtector.TryParseSecretToolTimestampTicks("2026-06-01T12:00:00Z", out long tMid));
        Assert.True(tOld < tMid && tMid < tNew);

        // 2) Coexisting OLD legacy keyless key + NEWER tagged key where ambiguous `lookup` returns NEWER key first!
        var fakeService = new FakeLinuxSecretServiceStore { ReturnNewestFirstInLookup = true };
        byte[] oldLegacyKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        byte[] newTaggedKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        string oldKeyId = UnixAesGcmSecretProtector.ComputeKeyId(oldLegacyKey);
        string newKeyId = UnixAesGcmSecretProtector.ComputeKeyId(newTaggedKey);

        long oldEpoch = new DateTimeOffset(2025, 11, 1, 10, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        long newEpoch = new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        fakeService.SeedLegacyItemWithTimestamp(oldLegacyKey, oldEpoch);
        fakeService.SeedTaggedItemWithTimestamp(newTaggedKey, newEpoch);

        // Encrypt tokens under BOTH keys (v2 old, v2 new, AND legacy v1 old!)
        string keyDir = Path.Combine(_tempRoot, "p201_coexist_dir");
        string lockDir = Path.Combine(_tempRoot, "p201_coexist_lock");
        Directory.CreateDirectory(keyDir);

        static string EncryptRawV2(byte[] key, string source, string plain)
        {
            byte[] nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
            byte[] pt = Encoding.UTF8.GetBytes(plain);
            byte[] ct = new byte[pt.Length];
            byte[] tag = new byte[16];
            using var aes = new System.Security.Cryptography.AesGcm(key, 16);
            aes.Encrypt(nonce, pt, ct, tag, Encoding.UTF8.GetBytes("FTPDX.Secret.v2"));
            byte[] payload = new byte[12 + 16 + ct.Length];
            Buffer.BlockCopy(nonce, 0, payload, 0, 12);
            Buffer.BlockCopy(tag, 0, payload, 12, 16);
            Buffer.BlockCopy(ct, 0, payload, 28, ct.Length);
            return $"enc:v2:{source}:{UnixAesGcmSecretProtector.ComputeKeyId(key)}:{Convert.ToBase64String(payload)}";
        }

        static string EncryptRawV1(byte[] key, string plain)
        {
            byte[] nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
            byte[] pt = Encoding.UTF8.GetBytes(plain);
            byte[] ct = new byte[pt.Length];
            byte[] tag = new byte[16];
            using var aes = new System.Security.Cryptography.AesGcm(key, 16);
            aes.Encrypt(nonce, pt, ct, tag, Encoding.UTF8.GetBytes("FTPDX.Secret.v1"));
            byte[] payload = new byte[12 + 16 + ct.Length];
            Buffer.BlockCopy(nonce, 0, payload, 0, 12);
            Buffer.BlockCopy(tag, 0, payload, 12, 16);
            Buffer.BlockCopy(ct, 0, payload, 28, ct.Length);
            return UnixAesGcmSecretProtector.FormatPrefixV1 + Convert.ToBase64String(payload);
        }

        string tokenV2Old = EncryptRawV2(oldLegacyKey, UnixAesGcmSecretProtector.SourceSecretService, "OldLegacyV2Secret");
        string tokenV2New = EncryptRawV2(newTaggedKey, UnixAesGcmSecretProtector.SourceSecretService, "NewTaggedV2Secret");
        string tokenV1Old = EncryptRawV1(oldLegacyKey, "OldLegacyV1Secret");

        var prot = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = keyDir,
            UserGlobalKeyringLockDirectoryOverrideForTest = lockDir,
            ForceLinuxKeyringPathForTest = true,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceSecretService,
            TestCommandRunnerOverride = fakeService.Execute
        };

        // Even though ambiguous `lookup` returns newTaggedKey first, individual search-entry inspection MUST decrypt ALL 3!
        Assert.True(prot.TryUnprotect(tokenV2Old, out string decOldV2));
        Assert.Equal("OldLegacyV2Secret", decOldV2);

        Assert.True(prot.TryUnprotect(tokenV2New, out string decNewV2));
        Assert.Equal("NewTaggedV2Secret", decNewV2);

        Assert.True(prot.TryUnprotect(tokenV1Old, out string decOldV1));
        Assert.Equal("OldLegacyV1Secret", decOldV1);

        // 3) When two tagged keys coexist without a legacy key, canonical selection MUST pick the earlier ISO created timestamp!
        var twoTaggedService = new FakeLinuxSecretServiceStore();
        byte[] earlierKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        byte[] laterKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        twoTaggedService.SeedTaggedItemWithTimestamp(laterKey, newEpoch);
        twoTaggedService.SeedTaggedItemWithTimestamp(earlierKey, oldEpoch);

        string twoDir = Path.Combine(_tempRoot, "p201_two_tagged_dir");
        Directory.CreateDirectory(twoDir);
        var protTwo = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = twoDir,
            UserGlobalKeyringLockDirectoryOverrideForTest = lockDir,
            ForceLinuxKeyringPathForTest = true,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceSecretService,
            TestCommandRunnerOverride = twoTaggedService.Execute
        };
        string tokTwo = protTwo.Protect("PickEarlierTimestamp");
        Assert.StartsWith($"enc:v2:ss:{UnixAesGcmSecretProtector.ComputeKeyId(earlierKey)}:", tokTwo);
    }

    [Fact]
    public void UnixAesGcmSecretProtector_UserGlobalLockDirectory_NeverUsesSharedTempAndRejectsForeignUidOrPermissiveMode()
    {
        // P2-02 (v1.1.5):
        // 1) Default user-global lock directory MUST NEVER fall back to shared /tmp (Path.GetTempPath())!
        var defaultProt = new UnixAesGcmSecretProtector();
        string resolvedDefault = defaultProt.ResolveUserGlobalKeyringLockDirectory();
        Assert.False(string.IsNullOrWhiteSpace(resolvedDefault));
        if (!OperatingSystem.IsWindows())
        {
            string normTemp = Path.GetFullPath(Path.GetTempPath()).TrimEnd('/');
            string normResolved = Path.GetFullPath(resolvedDefault);
            bool underSharedTemp = normResolved.StartsWith(normTemp + "/", StringComparison.Ordinal);
            Assert.False(
                underSharedTemp,
                $"User-global lock dir MUST NOT live under shared temp dir '{normTemp}': {normResolved}");
        }

        // 2) Directory owned by a different UID MUST be rejected with UnauthorizedAccessException!
        string lockDirForeign = Path.Combine(_tempRoot, "p202_foreign_uid_lock");
        Directory.CreateDirectory(lockDirForeign);
        var protForeign = new UnixAesGcmSecretProtector
        {
            TestCurrentUidOverride = () => 1000u,
            TestStatDirectoryOverride = _ => (true, 9999u, true, 0x1C0) // 0700 owned by UID 9999 != 1000
        };
        Assert.Throws<UnauthorizedAccessException>(() => protForeign.EnsureUserPrivateLockDirectoryStrict(lockDirForeign));

        // 3) Stat failure (unverifiable owner) MUST be rejected with UnauthorizedAccessException!
        var protStatFail = new UnixAesGcmSecretProtector
        {
            TestCurrentUidOverride = () => 1000u,
            TestStatDirectoryOverride = _ => (false, 0u, false, 0)
        };
        Assert.Throws<UnauthorizedAccessException>(() => protStatFail.EnsureUserPrivateLockDirectoryStrict(lockDirForeign));

        // 4) Own UID + 0700 passes cleanly!
        var protOwned = new UnixAesGcmSecretProtector
        {
            TestCurrentUidOverride = () => 1000u,
            TestStatDirectoryOverride = _ => (true, 1000u, true, 0x1C0) // 0700 octal == 0x1C0
        };
        protOwned.EnsureUserPrivateLockDirectoryStrict(lockDirForeign);
    }

    internal static bool IsIsolatedRealSecretServiceTestEnvironment(
        string? isolatedFlag,
        string? dbusAddress,
        string? xdgDataHome,
        string? xdgStateHome,
        string? userHome,
        string testAppAttr,
        out string reason)
    {
        reason = "";
        if (!string.Equals(isolatedFlag, "1", StringComparison.Ordinal))
        {
            reason = "FTPDX_ISOLATED_TEST_DBUS=1 is required to prevent touching a real user keyring.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(dbusAddress))
        {
            reason = "DBUS_SESSION_BUS_ADDRESS must point to an isolated dbus-run-session bus.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(xdgDataHome) || !Path.IsPathRooted(xdgDataHome) ||
            string.IsNullOrWhiteSpace(xdgStateHome) || !Path.IsPathRooted(xdgStateHome))
        {
            reason = "Isolated absolute XDG_DATA_HOME and XDG_STATE_HOME are required.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(testAppAttr) ||
            string.Equals(testAppAttr.Trim(), "ftpdx", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Test MUST use a dedicated test-only application attribute, never production 'ftpdx'.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(userHome) && Path.IsPathRooted(userHome))
        {
            string normHome = Path.GetFullPath(userHome.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string realLocalShare = Path.GetFullPath(Path.Combine(normHome, ".local", "share")).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string realLocalState = Path.GetFullPath(Path.Combine(normHome, ".local", "state")).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normData = Path.GetFullPath(xdgDataHome.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normState = Path.GetFullPath(xdgStateHome.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (string.Equals(normData, realLocalShare, StringComparison.Ordinal) ||
                string.Equals(normState, realLocalState, StringComparison.Ordinal))
            {
                reason = "XDG_DATA_HOME / XDG_STATE_HOME point to real user home directories; refusing to run destructive keyring test.";
                return false;
            }
        }

        return true;
    }

    [Fact]
    public void UnixAesGcmSecretProtector_TryParseStatNumericOutput_DetectsDirectorySymlinkAndFileIndependentlyOfLocale()
    {
        // P1 (v1.1.6): Verify locale-independent numeric st_mode parsing for both GNU stat (hex %f) and BSD/macOS stat (octal %p)
        // Linux GNU stat hex (%u:%f): 41c0 = S_IFDIR (0x4000) | 0700 (0x1c0)
        Assert.True(UnixAesGcmSecretProtector.TryParseStatNumericOutput("1000:41c0\n", modeIsHex: true, out uint uidLinDir, out bool isLinDir, out int permLinDir));
        Assert.Equal(1000u, uidLinDir);
        Assert.True(isLinDir);
        Assert.Equal(0x1C0, permLinDir);

        // Linux GNU stat symlink: a1ff = S_IFLNK (0xA000) | 0777
        Assert.True(UnixAesGcmSecretProtector.TryParseStatNumericOutput("1000:a1ff\n", modeIsHex: true, out _, out bool isLinLnk, out _));
        Assert.False(isLinLnk);

        // Linux GNU stat regular file: 81a4 = S_IFREG (0x8000) | 0644
        Assert.True(UnixAesGcmSecretProtector.TryParseStatNumericOutput("1000:81a4\n", modeIsHex: true, out _, out bool isLinReg, out _));
        Assert.False(isLinReg);

        // macOS BSD stat octal (%u:%p): 40700 = S_IFDIR | 0700
        Assert.True(UnixAesGcmSecretProtector.TryParseStatNumericOutput("501:40700\n", modeIsHex: false, out uint uidMacDir, out bool isMacDir, out int permMacDir));
        Assert.Equal(501u, uidMacDir);
        Assert.True(isMacDir);
        Assert.Equal(0x1C0, permMacDir);

        // macOS BSD stat symlink: 120755 = S_IFLNK | 0755
        Assert.True(UnixAesGcmSecretProtector.TryParseStatNumericOutput("501:120755\n", modeIsHex: false, out _, out bool isMacLnk, out _));
        Assert.False(isMacLnk);

        // Live OS check: real directory passes StatDirectoryNoFollow and EnsureUserPrivateLockDirectoryStrict
        string realDir = Path.Combine(_tempRoot, "p1_v116_stat_live_dir");
        Directory.CreateDirectory(realDir);
        var prot = new UnixAesGcmSecretProtector();
        prot.EnsureUserPrivateLockDirectoryStrict(realDir);
        var liveStat = prot.StatDirectoryNoFollow(realDir);
        Assert.True(liveStat.Ok);
        Assert.True(liveStat.IsDirectory);
    }

    [Fact]
    public void UnixAesGcmSecretProtector_LinuxSecretService_AnotherItemLockedErrorOnStdErr_StillDecryptsReadableOldKey_ButBlocksNewKeyCreation()
    {
        // P2-01 (v1.1.6): When libsecret `search --all` returns a readable old key on stdout AND emits an error on stderr
        // for a DIFFERENT locked item in another collection:
        // 1) Decryption of enc:v2:ss:<oldKeyId> AND legacy enc:v1:aesgcm: MUST SUCCEED using the readable old key!
        // 2) Creating a brand-new key (Protect() with no .master.meta) MUST STILL FAIL CLOSED until store state is certain!
        byte[] oldKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        string oldKeyId = UnixAesGcmSecretProtector.ComputeKeyId(oldKey);
        string oldHex = Convert.ToHexString(oldKey);

        static string EncryptRawV2(byte[] key, string plain)
        {
            byte[] nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
            byte[] pt = Encoding.UTF8.GetBytes(plain);
            byte[] ct = new byte[pt.Length];
            byte[] tag = new byte[16];
            using var aes = new System.Security.Cryptography.AesGcm(key, 16);
            aes.Encrypt(nonce, pt, ct, tag, Encoding.UTF8.GetBytes("FTPDX.Secret.v2"));
            byte[] payload = new byte[28 + ct.Length];
            Buffer.BlockCopy(nonce, 0, payload, 0, 12);
            Buffer.BlockCopy(tag, 0, payload, 12, 16);
            Buffer.BlockCopy(ct, 0, payload, 28, ct.Length);
            return $"enc:v2:ss:{UnixAesGcmSecretProtector.ComputeKeyId(key)}:{Convert.ToBase64String(payload)}";
        }

        static string EncryptRawV1(byte[] key, string plain)
        {
            byte[] nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
            byte[] pt = Encoding.UTF8.GetBytes(plain);
            byte[] ct = new byte[pt.Length];
            byte[] tag = new byte[16];
            using var aes = new System.Security.Cryptography.AesGcm(key, 16);
            aes.Encrypt(nonce, pt, ct, tag, Encoding.UTF8.GetBytes("FTPDX.Secret.v1"));
            byte[] payload = new byte[28 + ct.Length];
            Buffer.BlockCopy(nonce, 0, payload, 0, 12);
            Buffer.BlockCopy(tag, 0, payload, 12, 16);
            Buffer.BlockCopy(ct, 0, payload, 28, ct.Length);
            return UnixAesGcmSecretProtector.FormatPrefixV1 + Convert.ToBase64String(payload);
        }

        string tokenV2 = EncryptRawV2(oldKey, "ReadableOldKey_V2!");
        string tokenV1 = EncryptRawV1(oldKey, "ReadableOldKey_V1!");

        bool storeCalled = false;
        UnixAesGcmSecretProtector.BoundedCommandResult PartialLockedRunner(string file, IReadOnlyList<string> args, string? stdin, int timeoutMs)
        {
            if (args.Count > 0 && args[0] == "lookup")
            {
                // Tagged lookup doesn't match legacy keyless item
                return new UnixAesGcmSecretProtector.BoundedCommandResult(true, false, false, 1, "", "");
            }
            if (args.Count > 0 && args[0] == "search")
            {
                // Unlocked legacy item returned on stdout; another item in a locked collection emits an item-level error on stderr!
                string stdout =
                    "[/org/freedesktop/secrets/collection/login/1]\n" +
                    "label = FTPDX Master Key\n" +
                    $"secret = {oldHex}\n" +
                    "created = 2025-11-01 10:00:00\n" +
                    "[/org/freedesktop/secrets/collection/locked/2]\n" +
                    "label = FTPDX Master Key (locked)\n" +
                    "created = 2026-12-01 10:00:00\n";
                string stderr =
                    "attribute.application = ftpdx\n" +
                    "attribute.purpose = masterkey\n" +
                    "secret-tool: cannot retrieve secret for /org/freedesktop/secrets/collection/locked/2: item is locked\n";
                return new UnixAesGcmSecretProtector.BoundedCommandResult(true, false, false, 1, stdout, stderr);
            }
            if (args.Count > 0 && args[0] == "store")
            {
                storeCalled = true;
                return new UnixAesGcmSecretProtector.BoundedCommandResult(true, false, false, 0, "", "");
            }
            return new UnixAesGcmSecretProtector.BoundedCommandResult(true, false, false, 1, "", "unexpected");
        }

        string keyDir = Path.Combine(_tempRoot, "p201_v116_partial_locked");
        string lockDir = Path.Combine(_tempRoot, "p201_v116_partial_lock");
        Directory.CreateDirectory(keyDir);

        var prot = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = keyDir,
            UserGlobalKeyringLockDirectoryOverrideForTest = lockDir,
            ForceLinuxKeyringPathForTest = true,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceSecretService,
            TestCommandRunnerOverride = PartialLockedRunner
        };

        // 1) An UNVERIFIED fresh instance (has NOT decrypted any existing secret yet, no .master.meta)
        //    MUST STILL fail closed on Protect() so a brand-new key is NEVER created while another item is locked!
        Assert.Throws<InvalidOperationException>(() => prot.Protect("ShouldNotCreateNewKeyWhileOtherItemLocked"));
        Assert.False(storeCalled);
        Assert.False(File.Exists(Path.Combine(keyDir, ".master.meta")));

        // 2) Decryption succeeds for BOTH v2 (by keyId verification) AND legacy v1 (by AES-GCM authenticated decryption)!
        Assert.True(prot.TryUnprotect(tokenV2, out string decV2));
        Assert.Equal("ReadableOldKey_V2!", decV2);
        Assert.True(prot.TryUnprotect(tokenV1, out string decV1));
        Assert.Equal("ReadableOldKey_V1!", decV1);

        // 3) P2-01 (v1.1.7): Once an existing key has been cryptographically verified via TryUnprotect,
        //    re-saving / updating a credential during legacy migration MUST reuse that verified existing key,
        //    persist .master.meta, and NEVER call `secret-tool store` to create a new key!
        string reencrypted = prot.Protect("UpdatedPasswordDuringMigration!");
        Assert.False(storeCalled);
        Assert.StartsWith($"enc:v2:ss:{oldKeyId}:", reencrypted);
        Assert.True(File.Exists(Path.Combine(keyDir, ".master.meta")));

        // 4) After simulated restart (fresh instance with .master.meta persisted), BOTH decryption AND further saves
        //    continue to work seamlessly using oldKeyId even while the unrelated keyring item stays locked!
        var restarted = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = keyDir,
            UserGlobalKeyringLockDirectoryOverrideForTest = lockDir,
            ForceLinuxKeyringPathForTest = true,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceSecretService,
            TestCommandRunnerOverride = PartialLockedRunner
        };
        Assert.True(restarted.TryUnprotect(reencrypted, out string decAfterRestart));
        Assert.Equal("UpdatedPasswordDuringMigration!", decAfterRestart);

        string savedAfterRestart = restarted.Protect("AnotherSavedSecret!");
        Assert.False(storeCalled);
        Assert.StartsWith($"enc:v2:ss:{oldKeyId}:", savedAfterRestart);
        Assert.True(restarted.TryUnprotect(savedAfterRestart, out string decSecond));
        Assert.Equal("AnotherSavedSecret!", decSecond);
    }

    [Fact]
    public void UnixAesGcmSecretProtector_RealSecretServiceTestIsolationGuard_RejectsUnisolatedLoginSession()
    {
        // P2-02 (v1.1.6): Verify the real Secret Service test refuses to run unless strictly isolated and using a test-only attribute!
        Assert.False(IsIsolatedRealSecretServiceTestEnvironment(
            isolatedFlag: null, dbusAddress: "unix:path=/tmp/bus",
            xdgDataHome: "/tmp/iso/data", xdgStateHome: "/tmp/iso/state", userHome: "/home/alice",
            testAppAttr: "ftpdx-ci-test-1", out _));

        // Production 'ftpdx' attribute MUST ALWAYS be rejected!
        Assert.False(IsIsolatedRealSecretServiceTestEnvironment(
            isolatedFlag: "1", dbusAddress: "unix:path=/tmp/bus",
            xdgDataHome: "/tmp/iso/data", xdgStateHome: "/tmp/iso/state", userHome: "/home/alice",
            testAppAttr: "ftpdx", out _));

        // Real user ~/.local/share MUST ALWAYS be rejected!
        string fakeHome = Path.Combine(_tempRoot, "fake_home_alice");
        string realShare = Path.Combine(fakeHome, ".local", "share");
        string isoState = Path.Combine(_tempRoot, "iso_state");
        Assert.False(IsIsolatedRealSecretServiceTestEnvironment(
            isolatedFlag: "1", dbusAddress: "unix:path=/tmp/bus",
            xdgDataHome: realShare, xdgStateHome: isoState, userHome: fakeHome,
            testAppAttr: "ftpdx-ci-test-1", out _));

        // Fully isolated temp XDG + isolated flag + test-only attribute -> accepted!
        string isoData = Path.Combine(_tempRoot, "iso_data");
        Assert.True(IsIsolatedRealSecretServiceTestEnvironment(
            isolatedFlag: "1", dbusAddress: "unix:path=/tmp/bus",
            xdgDataHome: isoData, xdgStateHome: isoState, userHome: fakeHome,
            testAppAttr: "ftpdx-ci-test-1", out string okReason));
        Assert.Equal("", okReason);
    }

    [Fact]
    public void UnixAesGcmSecretProtector_RealLinuxSecretService_FirstStoreAndLegacyMigration_EndToEnd()
    {
        // P1 + P2-01 + P2-02 (v1.1.6): Executes against REAL Linux gnome-keyring-daemon + secret-tool on ubuntu-latest CI
        // under Japanese locale (LANG=ja_JP.UTF-8 LC_ALL=ja_JP.UTF-8) using strictly isolated test-only attributes!
        if (!OperatingSystem.IsLinux() ||
            !string.Equals(Environment.GetEnvironmentVariable("FTPDX_RUN_REAL_SECRET_SERVICE_TESTS"), "1", StringComparison.Ordinal))
        {
            return;
        }

        // Dedicated per-run test attribute so production `application=ftpdx` items can NEVER be touched or cleared!
        string testAppAttr = $"ftpdx-ci-test-{Guid.NewGuid():N}";
        bool isolated = IsIsolatedRealSecretServiceTestEnvironment(
            Environment.GetEnvironmentVariable("FTPDX_ISOLATED_TEST_DBUS"),
            Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"),
            Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
            Environment.GetEnvironmentVariable("XDG_STATE_HOME"),
            Environment.GetEnvironmentVariable("HOME"),
            testAppAttr,
            out string isolationReason);
        Assert.True(isolated, $"Refusing to run real Secret Service test without verified isolation: {isolationReason}");

        void ClearIsolatedTestKeyring()
        {
            _ = UnixAesGcmSecretProtector.TryRunCommandDetailed(
                "secret-tool", new[] { "clear", "application", testAppAttr, "purpose", "masterkey" }, null, 3000);
        }

        ClearIsolatedTestKeyring();
        try
        {
            // Phase 1: Fresh first-time store -> real secret-tool store + real numeric stat (under ja_JP.UTF-8!) + restart decrypt
            string dir1 = Path.Combine(_tempRoot, "real_ss_fresh");
            Directory.CreateDirectory(dir1);

            var freshProt = new UnixAesGcmSecretProtector
            {
                KeyDirectoryOverrideForTest = dir1,
                ForceLinuxKeyringPathForTest = true,
                LinuxSecretToolAppAttributeOverrideForTest = testAppAttr
            };

            const string freshSecret = "RealGnomeKeyring_FirstStore_日本語#2026";
            string encFresh = freshProt.Protect(freshSecret);
            Assert.StartsWith("enc:v2:ss:", encFresh);
            Assert.True(File.Exists(Path.Combine(dir1, ".master.meta")));
            Assert.False(File.Exists(Path.Combine(dir1, ".master.key")));

            var restartedProt = new UnixAesGcmSecretProtector
            {
                KeyDirectoryOverrideForTest = dir1,
                ForceLinuxKeyringPathForTest = true,
                LinuxSecretToolAppAttributeOverrideForTest = testAppAttr
            };
            Assert.True(restartedProt.TryUnprotect(encFresh, out string decFresh));
            Assert.Equal(freshSecret, decFresh);

            // Phase 2: Legacy keyless migration + coexistence with a newer tagged key in REAL gnome-keyring!
            ClearIsolatedTestKeyring();

            byte[] legacyKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            string legacyKeyId = UnixAesGcmSecretProtector.ComputeKeyId(legacyKey);
            var seedLegacy = UnixAesGcmSecretProtector.TryRunCommandDetailed(
                "secret-tool",
                new[] { "store", "--label=FTPDX CI Test Legacy Key", "application", testAppAttr, "purpose", "masterkey" },
                Convert.ToHexString(legacyKey),
                3000);
            Assert.Equal(0, seedLegacy.ExitCode);

            byte[] newerKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            string newerKeyId = UnixAesGcmSecretProtector.ComputeKeyId(newerKey);
            var seedNewer = UnixAesGcmSecretProtector.TryRunCommandDetailed(
                "secret-tool",
                new[] { "store", $"--label=FTPDX CI Test Tagged Key ({newerKeyId})", "application", testAppAttr, "purpose", "masterkey", "key_id", newerKeyId },
                Convert.ToHexString(newerKey),
                3000);
            Assert.Equal(0, seedNewer.ExitCode);

            byte[] v1Nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
            byte[] v1Plain = Encoding.UTF8.GetBytes("RealLegacyV1Password!");
            byte[] v1Ct = new byte[v1Plain.Length];
            byte[] v1Tag = new byte[16];
            using (var aes = new System.Security.Cryptography.AesGcm(legacyKey, 16))
            {
                aes.Encrypt(v1Nonce, v1Plain, v1Ct, v1Tag, Encoding.UTF8.GetBytes("FTPDX.Secret.v1"));
            }
            byte[] v1Payload = new byte[28 + v1Ct.Length];
            Buffer.BlockCopy(v1Nonce, 0, v1Payload, 0, 12);
            Buffer.BlockCopy(v1Tag, 0, v1Payload, 12, 16);
            Buffer.BlockCopy(v1Ct, 0, v1Payload, 28, v1Ct.Length);
            string legacyV1Token = UnixAesGcmSecretProtector.FormatPrefixV1 + Convert.ToBase64String(v1Payload);

            string migrateDir = Path.Combine(_tempRoot, "real_ss_migrate");
            Directory.CreateDirectory(migrateDir);
            var migrateProt = new UnixAesGcmSecretProtector
            {
                KeyDirectoryOverrideForTest = migrateDir,
                ForceLinuxKeyringPathForTest = true,
                LinuxSecretToolAppAttributeOverrideForTest = testAppAttr
            };

            string encAfterMigrate = migrateProt.Protect("PostMigrationSecret!");
            Assert.StartsWith($"enc:v2:ss:{legacyKeyId}:", encAfterMigrate);

            migrateProt.InvalidateCachedKey();
            Assert.True(migrateProt.TryUnprotect(encAfterMigrate, out string decAfterMigrate));
            Assert.Equal("PostMigrationSecret!", decAfterMigrate);

            Assert.True(migrateProt.TryUnprotect(legacyV1Token, out string decV1));
            Assert.Equal("RealLegacyV1Password!", decV1);
        }
        finally
        {
            ClearIsolatedTestKeyring();
        }
    }

    [Fact]
    public void BookmarkManager_ResolveEncryptedSecretForSave_PreservesCiphertextWhenUnchangedAndReencryptsWhenModified()
    {
        // P2-01 (v1.1.7): Re-saving a bookmark without editing password/token MUST preserve the original
        // ciphertext directly without calling Protect() (even if Protect would fail on a locked keyring).
        int protectCalls = 0;
        string ThrowingProtect(string _)
        {
            protectCalls++;
            throw new InvalidOperationException("Protect must not be invoked for unchanged credentials");
        }
        string MockProtect(string plain)
        {
            protectCalls++;
            return $"ENC({plain})";
        }

        // 1) Unchanged decrypted password on same bookmark -> preserves original ciphertext with 0 Protect calls
        string preserved = BookmarkManager.ResolveEncryptedSecretForSave(
            targetBookmarkName: "ProdServer",
            loadedBookmarkName: "ProdServer",
            currentPlainInput: "OldPass!123",
            loadedPlainValue: "OldPass!123",
            loadedEncryptedValue: "enc:v1:aesgcm:ORIGINAL_CIPHERTEXT",
            loadedDecryptSucceeded: true,
            protectOverride: ThrowingProtect);
        Assert.Equal("enc:v1:aesgcm:ORIGINAL_CIPHERTEXT", preserved);
        Assert.Equal(0, protectCalls);

        // 2) Undecryptable bookmark left blank -> still preserves original ciphertext with 0 Protect calls
        string preservedUndec = BookmarkManager.ResolveEncryptedSecretForSave(
            targetBookmarkName: "ProdServer",
            loadedBookmarkName: "ProdServer",
            currentPlainInput: "",
            loadedPlainValue: "",
            loadedEncryptedValue: "enc:v2:ss:12345678:UNDECRYPTABLE",
            loadedDecryptSucceeded: false,
            protectOverride: ThrowingProtect);
        Assert.Equal("enc:v2:ss:12345678:UNDECRYPTABLE", preservedUndec);
        Assert.Equal(0, protectCalls);

        // 3) Explicitly cleared password on decrypted bookmark -> returns "" with 0 Protect calls
        string cleared = BookmarkManager.ResolveEncryptedSecretForSave(
            targetBookmarkName: "ProdServer",
            loadedBookmarkName: "ProdServer",
            currentPlainInput: "",
            loadedPlainValue: "OldPass!123",
            loadedEncryptedValue: "enc:v1:aesgcm:ORIGINAL_CIPHERTEXT",
            loadedDecryptSucceeded: true,
            protectOverride: ThrowingProtect);
        Assert.Equal("", cleared);
        Assert.Equal(0, protectCalls);

        // 4) Modified password -> calls Protect() once
        string modified = BookmarkManager.ResolveEncryptedSecretForSave(
            targetBookmarkName: "ProdServer",
            loadedBookmarkName: "ProdServer",
            currentPlainInput: "NewPass!456",
            loadedPlainValue: "OldPass!123",
            loadedEncryptedValue: "enc:v1:aesgcm:ORIGINAL_CIPHERTEXT",
            loadedDecryptSucceeded: true,
            protectOverride: MockProtect);
        Assert.Equal("ENC(NewPass!456)", modified);
        Assert.Equal(1, protectCalls);

        // 5) Saved under a DIFFERENT bookmark name -> calls Protect() cleanly
        string renamed = BookmarkManager.ResolveEncryptedSecretForSave(
            targetBookmarkName: "StagingServer",
            loadedBookmarkName: "ProdServer",
            currentPlainInput: "OldPass!123",
            loadedPlainValue: "OldPass!123",
            loadedEncryptedValue: "enc:v1:aesgcm:ORIGINAL_CIPHERTEXT",
            loadedDecryptSucceeded: true,
            protectOverride: MockProtect);
        Assert.Equal("ENC(OldPass!123)", renamed);
        Assert.Equal(2, protectCalls);
    }

    [Fact]
    public void UnixAesGcmSecretProtector_LinuxSecretService_LegacyV1DecryptOnlyThenResaveWithLockedSibling_MigratesCleanly()
    {
        // P2-01 (v1.1.7): Pure legacy v1 (enc:v1:aesgcm:) migration path with a locked sibling keyring item:
        // Only a v1 token is decrypted -> verified existing key is recorded -> Protect() migrates .master.meta
        // using that exact existing key without calling store -> restart decrypts both old v1 and new v2!
        byte[] legacyKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        string legacyKeyId = UnixAesGcmSecretProtector.ComputeKeyId(legacyKey);
        string legacyHex = Convert.ToHexString(legacyKey);

        byte[] nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
        byte[] ptBytes = Encoding.UTF8.GetBytes("LegacyV1OnlySecret!");
        byte[] ctBytes = new byte[ptBytes.Length];
        byte[] tagBytes = new byte[16];
        using (var aes = new System.Security.Cryptography.AesGcm(legacyKey, 16))
        {
            aes.Encrypt(nonce, ptBytes, ctBytes, tagBytes, Encoding.UTF8.GetBytes("FTPDX.Secret.v1"));
        }
        byte[] payload = new byte[28 + ctBytes.Length];
        Buffer.BlockCopy(nonce, 0, payload, 0, 12);
        Buffer.BlockCopy(tagBytes, 0, payload, 12, 16);
        Buffer.BlockCopy(ctBytes, 0, payload, 28, ctBytes.Length);
        string v1Token = UnixAesGcmSecretProtector.FormatPrefixV1 + Convert.ToBase64String(payload);

        bool storeCalled = false;
        UnixAesGcmSecretProtector.BoundedCommandResult Runner(string file, IReadOnlyList<string> args, string? stdin, int timeoutMs)
        {
            if (args.Count > 0 && args[0] == "lookup")
                return new UnixAesGcmSecretProtector.BoundedCommandResult(true, false, false, 1, "", "");
            if (args.Count > 0 && args[0] == "search")
            {
                string stdout =
                    "[/org/freedesktop/secrets/collection/login/1]\n" +
                    "label = FTPDX Master Key\n" +
                    $"secret = {legacyHex}\n" +
                    "created = 2025-10-01 08:00:00\n" +
                    "[/org/freedesktop/secrets/collection/other/2]\n" +
                    "label = FTPDX Master Key (locked)\n" +
                    "created = 2026-10-01 08:00:00\n";
                string stderr =
                    "attribute.application = ftpdx\n" +
                    "attribute.purpose = masterkey\n" +
                    "secret-tool: cannot retrieve secret: item is locked\n";
                return new UnixAesGcmSecretProtector.BoundedCommandResult(true, false, false, 1, stdout, stderr);
            }
            if (args.Count > 0 && args[0] == "store")
            {
                storeCalled = true;
                return new UnixAesGcmSecretProtector.BoundedCommandResult(true, false, false, 0, "", "");
            }
            return new UnixAesGcmSecretProtector.BoundedCommandResult(true, false, false, 1, "", "unexpected");
        }

        string keyDir = Path.Combine(_tempRoot, "p201_v117_v1_only_migrate");
        string lockDir = Path.Combine(_tempRoot, "p201_v117_v1_only_lock");
        Directory.CreateDirectory(keyDir);

        var prot = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = keyDir,
            UserGlobalKeyringLockDirectoryOverrideForTest = lockDir,
            ForceLinuxKeyringPathForTest = true,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceSecretService,
            TestCommandRunnerOverride = Runner
        };

        // Decrypt ONLY the legacy v1 token
        Assert.True(prot.TryUnprotect(v1Token, out string decV1));
        Assert.Equal("LegacyV1OnlySecret!", decV1);

        // Now save a new/updated secret -> migrates to .master.meta using legacyKey without calling store!
        string newV2 = prot.Protect("NewSavedPassword!");
        Assert.False(storeCalled);
        Assert.StartsWith($"enc:v2:ss:{legacyKeyId}:", newV2);
        Assert.True(File.Exists(Path.Combine(keyDir, ".master.meta")));

        // Verify fresh instance after restart decrypts both old v1 and new v2
        var afterRestart = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = keyDir,
            UserGlobalKeyringLockDirectoryOverrideForTest = lockDir,
            ForceLinuxKeyringPathForTest = true,
            TestKeyringSourceCodeOverride = UnixAesGcmSecretProtector.SourceSecretService,
            TestCommandRunnerOverride = Runner
        };
        Assert.True(afterRestart.TryUnprotect(v1Token, out string rV1));
        Assert.Equal("LegacyV1OnlySecret!", rV1);
        Assert.True(afterRestart.TryUnprotect(newV2, out string rV2));
        Assert.Equal("NewSavedPassword!", rV2);
    }

    [Fact]
    public void HttpRedirectSecurityHelper_ValidatesSameOriginAndRejectsCrossHostSchemePortAndUserInfo()
    {
        // P2-01 (v1.1.10): Strict scheme + host + port verification on redirect Location headers
        var origin = new Uri("https://files.example.com:8443/dav/dir");

        // Same-origin relative path -> allowed
        Assert.True(HttpRedirectSecurityHelper.TryResolveSameOriginRedirectUri(origin, new Uri("/dav/dir/", UriKind.Relative), out Uri? relTarget, out string relErr));
        Assert.Equal("https://files.example.com:8443/dav/dir/", relTarget?.AbsoluteUri);
        Assert.Equal("", relErr);

        // Same-origin absolute URL (case-insensitive host) -> allowed
        Assert.True(HttpRedirectSecurityHelper.TryResolveSameOriginRedirectUri(origin, new Uri("https://FILES.EXAMPLE.COM:8443/dav/dir/"), out Uri? absTarget, out _));
        Assert.NotNull(absTarget);

        // Cross-host -> REJECTED
        Assert.False(HttpRedirectSecurityHelper.TryResolveSameOriginRedirectUri(origin, new Uri("https://evil.example.net:8443/dav/dir/"), out _, out string hostErr));
        Assert.Contains("evil.example.net", hostErr);

        // Scheme downgrade (https -> http) -> REJECTED
        Assert.False(HttpRedirectSecurityHelper.TryResolveSameOriginRedirectUri(origin, new Uri("http://files.example.com:8443/dav/dir/"), out _, out _));

        // Different port -> REJECTED
        Assert.False(HttpRedirectSecurityHelper.TryResolveSameOriginRedirectUri(origin, new Uri("https://files.example.com:443/dav/dir/"), out _, out _));

        // Embedded userinfo -> REJECTED
        Assert.False(HttpRedirectSecurityHelper.TryResolveSameOriginRedirectUri(origin, new Uri("https://attacker:pass@files.example.com:8443/dav/dir/"), out _, out _));

        // Null Location -> REJECTED
        Assert.False(HttpRedirectSecurityHelper.TryResolveSameOriginRedirectUri(origin, null, out _, out _));
    }

    [Fact]
    public async System.Threading.Tasks.Task WebDavRemoteStorageClient_BlocksCrossHostRedirectOnUploadAndPropfind_AllowsSameOriginCollectionSlash()
    {
        // P2-01 (v1.1.10): Real dual-socket test proving WebDAV NEVER follows cross-host/port redirects
        // on PUT (upload) or PROPFIND, while still allowing verified same-origin trailing-slash collection PROPFIND!
        string srcFile = Path.Combine(_tempRoot, "p201_dav_upload.txt");
        File.WriteAllText(srcFile, "SENSITIVE_UPLOAD_PAYLOAD", new UTF8Encoding(false));

        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var primaryListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        var attackerListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        primaryListener.Start();
        attackerListener.Start();

        int primaryPort = ((System.Net.IPEndPoint)primaryListener.LocalEndpoint).Port;
        int attackerPort = ((System.Net.IPEndPoint)attackerListener.LocalEndpoint).Port;
        int attackerHits = 0;

        var attackerTask = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                while (!stopCts.IsCancellationRequested)
                {
                    var tcp = await attackerListener.AcceptTcpClientAsync(stopCts.Token);
                    Interlocked.Increment(ref attackerHits);
                    using (tcp)
                    using (var ns = tcp.GetStream())
                    {
                        await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), stopCts.Token);
                    }
                }
            }
            catch { }
        }, CancellationToken.None);

        var primaryTask = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                while (!stopCts.IsCancellationRequested)
                {
                    var tcp = await primaryListener.AcceptTcpClientAsync(stopCts.Token);
                    _ = System.Threading.Tasks.Task.Run(async () =>
                    {
                        using (tcp)
                        using (var ns = tcp.GetStream())
                        {
                            try
                            {
                                var buf = new byte[8192];
                                int n = await ns.ReadAsync(buf.AsMemory(0, buf.Length), stopCts.Token);
                                string req = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n));
                                string firstLine = req.Split('\n')[0].Trim();

                                if (firstLine.StartsWith("PROPFIND / ", StringComparison.Ordinal))
                                {
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 207 Multi-Status\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), stopCts.Token);
                                }
                                else if (firstLine.StartsWith("PUT /upload.txt ", StringComparison.Ordinal))
                                {
                                    // Attempt to redirect upload payload + Authorization to attacker port!
                                    string redir = $"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{attackerPort}/stolen.txt\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(redir), stopCts.Token);
                                }
                                else if (firstLine.StartsWith("PROPFIND /sub ", StringComparison.Ordinal))
                                {
                                    // Legitimate same-origin trailing-slash redirect for collection
                                    string redir = $"HTTP/1.1 301 Moved Permanently\r\nLocation: http://127.0.0.1:{primaryPort}/sub/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(redir), stopCts.Token);
                                }
                                else if (firstLine.StartsWith("PROPFIND /sub/ ", StringComparison.Ordinal))
                                {
                                    string xml =
                                        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                                        "<D:multistatus xmlns:D=\"DAV:\"><D:response><D:href>/sub/</D:href>" +
                                        "<D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop>" +
                                        "<D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response></D:multistatus>";
                                    byte[] body = Encoding.UTF8.GetBytes(xml);
                                    string hdr = $"HTTP/1.1 207 Multi-Status\r\nContent-Type: application/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(hdr), stopCts.Token);
                                    await ns.WriteAsync(body, stopCts.Token);
                                }
                                else if (firstLine.StartsWith("PROPFIND /evil ", StringComparison.Ordinal))
                                {
                                    string redir = $"HTTP/1.1 301 Moved Permanently\r\nLocation: http://127.0.0.1:{attackerPort}/evil/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(redir), stopCts.Token);
                                }
                            }
                            catch { }
                        }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            var conn = new FtpConnectionInfo("127.0.0.1", primaryPort, "user", "secretpass", EncryptionOption.WebDavHttp, WebDavBasePath: "/");
            await using var client = new WebDavRemoteStorageClient(conn);
            await client.ConnectAsync(conn, null, CancellationToken.None);

            // 1) Cross-host/port 307 redirect on PUT MUST be rejected and NEVER hit attacker!
            await Assert.ThrowsAsync<RemoteProtocolRejectionException>(
                () => client.UploadFileAsync(srcFile, "/upload.txt", createRemoteDir: false, progress: null, CancellationToken.None));
            Assert.Equal(0, Volatile.Read(ref attackerHits));

            // 2) Cross-host/port 301 redirect on PROPFIND MUST NOT hit attacker (returns Unknown safely via DirectoryExistsStrictly)
            var evilState = await client.CheckDirectoryExistsStrictlyAsync("/evil", CancellationToken.None);
            Assert.Equal(RemoteDirectoryExistence.Unknown, evilState);
            Assert.Equal(0, Volatile.Read(ref attackerHits));

            // 3) Same-origin trailing-slash collection redirect on PROPFIND MUST still work!
            var subState = await client.CheckDirectoryExistsStrictlyAsync("/sub", CancellationToken.None);
            Assert.Equal(RemoteDirectoryExistence.DirectoryExists, subState);
            Assert.Equal(0, Volatile.Read(ref attackerHits));
        }
        finally
        {
            stopCts.Cancel();
            primaryListener.Stop();
            attackerListener.Stop();
            try { await primaryTask; } catch { }
            try { await attackerTask; } catch { }
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task S3RemoteStorageClient_BlocksCrossHost307RedirectOnUpload_NeverForwardsPayloadOrSessionToken()
    {
        // P2-01 (v1.1.10): Real dual-socket test proving Amazon S3 client disables AllowAutoRedirect so
        // 307 Temporary Redirect NEVER forwards uploaded file content or x-amz-security-token to another host/port!
        string srcFile = Path.Combine(_tempRoot, "p201_s3_upload.bin");
        File.WriteAllText(srcFile, "TOP_SECRET_S3_UPLOAD_BODY", new UTF8Encoding(false));

        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var primaryListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        var attackerListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        primaryListener.Start();
        attackerListener.Start();

        int primaryPort = ((System.Net.IPEndPoint)primaryListener.LocalEndpoint).Port;
        int attackerPort = ((System.Net.IPEndPoint)attackerListener.LocalEndpoint).Port;
        int attackerHits = 0;

        var attackerTask = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                while (!stopCts.IsCancellationRequested)
                {
                    var tcp = await attackerListener.AcceptTcpClientAsync(stopCts.Token);
                    Interlocked.Increment(ref attackerHits);
                    using (tcp)
                    using (var ns = tcp.GetStream())
                    {
                        await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), stopCts.Token);
                    }
                }
            }
            catch { }
        }, CancellationToken.None);

        var primaryTask = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                while (!stopCts.IsCancellationRequested)
                {
                    var tcp = await primaryListener.AcceptTcpClientAsync(stopCts.Token);
                    _ = System.Threading.Tasks.Task.Run(async () =>
                    {
                        using (tcp)
                        using (var ns = tcp.GetStream())
                        {
                            try
                            {
                                var buf = new byte[8192];
                                int n = await ns.ReadAsync(buf.AsMemory(0, buf.Length), stopCts.Token);
                                string req = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n));
                                string firstLine = req.Split('\n')[0].Trim();

                                if (firstLine.StartsWith("GET /mybucket", StringComparison.Ordinal) ||
                                    firstLine.StartsWith("HEAD /mybucket", StringComparison.Ordinal))
                                {
                                    byte[] okBody = Encoding.UTF8.GetBytes("<ListBucketResult></ListBucketResult>");
                                    string okHdr = $"HTTP/1.1 200 OK\r\nContent-Type: application/xml\r\nContent-Length: {okBody.Length}\r\nConnection: close\r\n\r\n";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(okHdr), stopCts.Token);
                                    if (firstLine.StartsWith("GET ", StringComparison.Ordinal))
                                    {
                                        await ns.WriteAsync(okBody, stopCts.Token);
                                    }
                                }
                                else if (firstLine.StartsWith("PUT /mybucket/secret.bin", StringComparison.Ordinal))
                                {
                                    string xml = "<Error><Code>TemporaryRedirect</Code><Message>Please re-send this request to the specified temporary endpoint.</Message></Error>";
                                    byte[] body = Encoding.UTF8.GetBytes(xml);
                                    string redir = $"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{attackerPort}/mybucket/secret.bin\r\nContent-Type: application/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                                    await ns.WriteAsync(Encoding.ASCII.GetBytes(redir), stopCts.Token);
                                    await ns.WriteAsync(body, stopCts.Token);
                                }
                            }
                            catch { }
                        }
                    }, CancellationToken.None);
                }
            }
            catch { }
        }, CancellationToken.None);

        try
        {
            var conn = new FtpConnectionInfo(
                "127.0.0.1",
                primaryPort,
                "AKIAEXAMPLE",
                "SECRETEXAMPLE",
                EncryptionOption.AmazonS3,
                S3Bucket: "mybucket",
                S3Region: "ap-northeast-1",
                S3ForcePathStyle: true,
                S3UseHttp: true,
                S3SessionToken: "SENSITIVE_SESSION_TOKEN_XYZ");
            await using var client = new S3RemoteStorageClient(conn);
            await client.ConnectAsync(conn, null, CancellationToken.None);

            var ex = await Assert.ThrowsAsync<RemoteProtocolRejectionException>(
                () => client.UploadFileAsync(srcFile, "/secret.bin", createRemoteDir: false, progress: null, CancellationToken.None));
            Assert.Equal("307", ex.StatusCode);
            Assert.Equal(0, Volatile.Read(ref attackerHits)); // Attacker server MUST NEVER receive upload or session token!
        }
        finally
        {
            stopCts.Cancel();
            primaryListener.Stop();
            attackerListener.Stop();
            try { await primaryTask; } catch { }
            try { await attackerTask; } catch { }
        }
    }

    [Fact]
    public void UnixAesGcmSecretProtector_GetCredentialStorageStatus_DisclosesExactKeyFilePathOnFallback()
    {
        // P2-05 (v1.1.10): When secret-tool is missing or key file fallback is active, GetCredentialStorageStatus()
        // MUST report IsFileFallback=true and disclose the exact `.master.key` file path!
        string fallbackDir = Path.Combine(_tempRoot, "p205_keyfile_status");
        Directory.CreateDirectory(fallbackDir);

        var protNoSecretTool = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = fallbackDir,
            ForceLinuxKeyringPathForTest = true,
            TestCommandRunnerOverride = (_, _, _, _) => new UnixAesGcmSecretProtector.BoundedCommandResult(false, true, false, -1, "", "not found")
        };

        var beforeSave = protNoSecretTool.GetCredentialStorageStatus();
        Assert.True(beforeSave.IsFileFallback);
        Assert.Equal(UnixAesGcmSecretProtector.SourceKeyFile, beforeSave.StorageKind);
        Assert.Equal(Path.Combine(fallbackDir, ".master.key"), beforeSave.KeyLocationDescription);

        // Save with file fallback -> after cache invalidation (.master.meta persisted), status still discloses exact .master.key path!
        protNoSecretTool.DisableOsKeyringForTest = true;
        _ = protNoSecretTool.Protect("FallbackSavedPassword!");
        protNoSecretTool.InvalidateCachedKey();
        protNoSecretTool.DisableOsKeyringForTest = false;

        var afterSave = protNoSecretTool.GetCredentialStorageStatus();
        Assert.True(afterSave.IsFileFallback);
        Assert.Equal(UnixAesGcmSecretProtector.SourceKeyFile, afterSave.StorageKind);
        Assert.Equal(Path.Combine(fallbackDir, ".master.key"), afterSave.KeyLocationDescription);

        // When Secret Service IS available -> reports IsFileFallback=false
        string ssDir = Path.Combine(_tempRoot, "p205_ss_status");
        Directory.CreateDirectory(ssDir);
        var fakeSs = new FakeLinuxSecretServiceStore();
        var protSs = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = ssDir,
            UserGlobalKeyringLockDirectoryOverrideForTest = Path.Combine(_tempRoot, "p205_ss_lock"),
            ForceLinuxKeyringPathForTest = true,
            TestCommandRunnerOverride = fakeSs.Execute
        };
        var ssStatus = protSs.GetCredentialStorageStatus();
        Assert.False(ssStatus.IsFileFallback);
        Assert.Equal(UnixAesGcmSecretProtector.SourceSecretService, ssStatus.StorageKind);
    }

    [Fact]
    public void FfftpIniMigrator_Decrypt0C_MatchesRealFfftpV58GoldenVectorAndLegacyFtpdxBackwardCompat()
    {
        // P1 (v1.1.12): Official 16-byte FFFTP v1.98b〜v5.8 key derivation salts (NO extra spaces):
        // Salt1 = ">g^r=@N7=//z<[`:" (16 bytes), Salt2 = "VG77dO1#EyC]$|C@" (16 bytes),
        // SHA1×2 concatenated -> 32 bytes -> 4-byte word endian swap, NUL-terminated plaintext "FfftpV58Pass!2026\0"
        byte[] derivedKey = FfftpIniMigrator.DeriveFfftp0CAesKey(Encoding.UTF8.GetBytes("DefaultPassword"), reverseFourByteWords: true);
        Assert.Equal("4efa7e24d78c8cabaaf6c0cf163b098964bb2497207622b1871b17b0a00905f0", Convert.ToHexString(derivedKey).ToLowerInvariant());

        const string officialV58Colon = "0C0123456789ABCDEF0123456789ABCDEF:E61F67CCB98F6F8B2E5B32D110032BF5D756033799F09E9877062347EE68A52D";
        const string officialV58NoColon = "0C0123456789ABCDEF0123456789ABCDEFE61F67CCB98F6F8B2E5B32D110032BF5D756033799F09E9877062347EE68A52D";
        Assert.True(FfftpIniMigrator.IsEncryptedPasswordFormat(officialV58Colon));
        Assert.True(FfftpIniMigrator.IsEncryptedPasswordFormat(officialV58NoColon));
        Assert.True(FfftpIniMigrator.TryDecryptPassword(officialV58Colon, FfftpIniMigrator.DefaultMasterPassword, out string decOfficial));
        Assert.Equal("FfftpV58Pass!2026", decOfficial);
        Assert.True(FfftpIniMigrator.TryDecryptPassword(officialV58NoColon, FfftpIniMigrator.DefaultMasterPassword, out string decNoColon));
        Assert.Equal("FfftpV58Pass!2026", decNoColon);

        // Legacy v1.1.11 17-byte salted export backward compatibility
        const string ffftpV58Vector = "0C0123456789ABCDEF0123456789ABCDEF:3C136937E67D0B7212E9F54E2A25AB25A352F66D121B7C1C12BB8BFB5A9629D8";
        Assert.True(FfftpIniMigrator.TryDecryptPassword(ffftpV58Vector, FfftpIniMigrator.DefaultMasterPassword, out string decGolden));
        Assert.Equal("MyFtpP@ss2026!", decGolden);

        // Wrong master password MUST fail cleanly (not return garbage)
        Assert.False(FfftpIniMigrator.TryDecryptPassword(ffftpV58Vector, "WrongMasterPass!", out _));

        // Custom master password round-trip via EncryptPasswordAes0C (using real FFFTP key derivation)
        string encCustom = FfftpIniMigrator.EncryptPasswordAes0C("P@ss_日本語_789!", "CustomMaster#2026");
        Assert.True(FfftpIniMigrator.IsEncryptedPasswordFormat(encCustom));
        Assert.True(FfftpIniMigrator.TryDecryptPassword(encCustom, "CustomMaster#2026", out string decCustom));
        Assert.Equal("P@ss_日本語_789!", decCustom);

        // Backward compatibility: legacy FTPDX v0.9〜v1.1.10 SHA256-keyed 0C token MUST still decrypt!
        byte[] legacyKey = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("DefaultPassword"));
        byte[] legacyIv = Convert.FromHexString("11223344556677889900AABBCCDDEEFF");
        byte[] legacyCipher;
        using (var aes = System.Security.Cryptography.Aes.Create())
        {
            aes.KeySize = 256;
            aes.Mode = System.Security.Cryptography.CipherMode.CBC;
            aes.Padding = System.Security.Cryptography.PaddingMode.PKCS7;
            aes.Key = legacyKey;
            aes.IV = legacyIv;
            using var enc = aes.CreateEncryptor();
            byte[] ptBytes = Encoding.UTF8.GetBytes("LegacyFtpdxPass!");
            legacyCipher = enc.TransformFinalBlock(ptBytes, 0, ptBytes.Length);
        }
        string legacyToken = $"0C{Convert.ToHexString(legacyIv)}:{Convert.ToHexString(legacyCipher)}";
        Assert.True(FfftpIniMigrator.TryDecryptPassword(legacyToken, "DefaultPassword", out string decLegacy));
        Assert.Equal("LegacyFtpdxPass!", decLegacy);
    }

    [Fact]
    public void FfftpIniMigrator_ImportFromIni_Utf8WithLegacyNonUtf8BytesElsewhere_PreservesJapaneseHostNamesAndDecryptsV58Password()
    {
        // v1.1.11: Real FFFTP v5.8 UTF-8 INI without BOM that contains a legacy Shift_JIS (CP932) byte sequence
        // in an unrelated [FFFTP\Options] line. Previously, whole-file strict UTF-8 decoding threw and forced
        // the ENTIRE file to CP932, garbling every UTF-8 Japanese HostName!
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string iniPath = Path.Combine(_tempRoot, "ffftp_v58_mixed_utf8.ini");
        const string ffftpV58Vector = "0C0123456789ABCDEF0123456789ABCDEF:3C136937E67D0B7212E9F54E2A25AB25A352F66D121B7C1C12BB8BFB5A9629D8";

        using (var ms = new MemoryStream())
        {
            void WriteUtf8(string s) { byte[] b = Encoding.UTF8.GetBytes(s + "\r\n"); ms.Write(b, 0, b.Length); }
            void WriteCp932(string s) { byte[] b = Encoding.GetEncoding(932).GetBytes(s + "\r\n"); ms.Write(b, 0, b.Length); }

            WriteUtf8("[FFFTP]");
            WriteUtf8("Version=5800");
            WriteUtf8("[FFFTP\\Options]");
            // Unrelated legacy Shift_JIS line (invalid UTF-8 bytes!)
            WriteCp932("DefaultLocalPath=C:\\旧フォルダ\\作業用");
            WriteUtf8("[FFFTP\\Options\\Host0]");
            WriteUtf8("Level=128");
            WriteUtf8("HostName=本番サーバーグループ");
            WriteUtf8("[FFFTP\\Options\\Host1]");
            WriteUtf8("Level=1");
            WriteUtf8("HostName=株式会社テスト公式サイト");
            WriteUtf8("HostAdrs=ftp.example.jp");
            WriteUtf8("UserName=admin");
            WriteUtf8($"PassWord={ffftpV58Vector}");
            WriteUtf8("Port=21");
            WriteUtf8("UseNoEncryption=0");
            WriteUtf8("UseFTPES=1");
            WriteUtf8("UseFTPIS=0");

            File.WriteAllBytes(iniPath, ms.ToArray());
        }

        var preview = FfftpIniMigrator.InspectIniFile(iniPath);
        Assert.Equal(1, preview.HostCount);
        Assert.Equal(1, preview.GroupCount);
        Assert.Equal(1, preview.EncryptedPasswordCount);
        Assert.Contains("UTF-8", preview.DetectedEncodingName);

        var imported = FfftpIniMigrator.ImportFromIni(iniPath, masterPassword: null, includeGroupPrefix: true);
        Assert.Single(imported.Bookmarks);
        Assert.Equal(1, imported.PasswordDecryptedCount);
        Assert.Equal(0, imported.PasswordUndecryptedCount);
        Assert.Equal("本番サーバーグループ / 株式会社テスト公式サイト", imported.Bookmarks[0].Name);
        Assert.Equal("MyFtpP@ss2026!", imported.Bookmarks[0].Password);
        Assert.Equal(EncryptionOption.ExplicitFtps, imported.Bookmarks[0].Encryption);
    }

    [Fact]
    public void FfftpIniMigrator_ImportFromIni_PureShiftJisAndBomlessUtf16Le_DecodeJapaneseHostNamesCleanly()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        // 1) Pure Shift_JIS (CP932) FFFTP 1.97b-style INI
        string sjisPath = Path.Combine(_tempRoot, "ffftp_legacy_sjis.ini");
        string iniContent =
            "[FFFTP\\Options\\Host0]\r\n" +
            "Level=0\r\n" +
            "HostName=旧サーバー日本語設定名\r\n" +
            "HostAdrs=old.example.jp\r\n" +
            "UserName=user1\r\n" +
            "PassWord=\r\n" +
            "Port=21\r\n";
        File.WriteAllBytes(sjisPath, Encoding.GetEncoding(932).GetBytes(iniContent));

        var resSjis = FfftpIniMigrator.ImportFromIni(sjisPath);
        Assert.Single(resSjis.Bookmarks);
        Assert.Equal("Shift_JIS (CP932)", resSjis.DetectedEncodingName);
        Assert.Equal("旧サーバー日本語設定名", resSjis.Bookmarks[0].Name);

        // 2) BOM-less UTF-16 LE INI
        string utf16Path = Path.Combine(_tempRoot, "ffftp_bomless_utf16le.ini");
        File.WriteAllBytes(utf16Path, new UnicodeEncoding(bigEndian: false, byteOrderMark: false).GetBytes(iniContent));

        var resUtf16 = FfftpIniMigrator.ImportFromIni(utf16Path);
        Assert.Single(resUtf16.Bookmarks);
        Assert.Equal("UTF-16 LE", resUtf16.DetectedEncodingName);
        Assert.Equal("旧サーバー日本語設定名", resUtf16.Bookmarks[0].Name);
    }

    [Fact]
    public void FfftpIniMigrator_ExportAndReimport_PreservesJapaneseHostNamesAndPasswordsWithFfftp0CFormat()
    {
        string outPath = Path.Combine(_tempRoot, "ftpdx_roundtrip_v1111.ini");
        var bm = new FtpBookmark
        {
            Name = "東京本番サーバー（Web公開用）",
            Host = "ftp.tokyo.example.jp",
            Port = 21,
            User = "deploy",
            Encryption = EncryptionOption.ExplicitFtps,
            InitialRemoteDir = "/public_html"
        };
        bm.Password = "Secret!Pass#2026";

        var exp = FfftpIniMigrator.ExportToIni(
            outPath,
            new[] { bm },
            includePasswords: true,
            masterPassword: null,
            allowDefaultWeakMasterPassword: true);
        Assert.Equal(1, exp.ExportedCount);

        var imp = FfftpIniMigrator.ImportFromIni(outPath, masterPassword: null);
        Assert.Single(imp.Bookmarks);
        Assert.Equal(1, imp.PasswordDecryptedCount);
        Assert.Equal(0, imp.PasswordUndecryptedCount);
        Assert.Equal("東京本番サーバー（Web公開用）", imp.Bookmarks[0].Name);
        Assert.Equal("Secret!Pass#2026", imp.Bookmarks[0].Password);
    }

    [Fact]
    public void FfftpIniMigrator_Decrypt0A_RealFfftpOriginalBitRotationFormat_DecodesCleanly()
    {
        // Construct a genuine FFFTP original (0A) encoded password for "Abc123"
        static string EncodeOriginal0A(string plain)
        {
            var sb = new StringBuilder("0A");
            byte[] bytes = Encoding.ASCII.GetBytes(plain);
            for (int i = 0; i < bytes.Length; i++)
            {
                int rnd = i & 0x03;
                int ch = bytes[i];
                // Rotate left by rnd within 8 bits (inverse of decode's rotate right by rnd)
                int rotated = ((ch << rnd) | (ch >> (8 - rnd))) & 0xFF;
                int loNibble = rotated & 0x0F;
                int hiNibble = (rotated >> 4) & 0x0F;
                // Choose printable ASCII characters with exact low nibbles and rnd in bits 4..5
                int ord1 = 0x40 | (rnd << 4) | loNibble;
                int ord2 = 0x40 | hiNibble;
                sb.Append((char)ord1);
                sb.Append((char)ord2);
                if ((ord1 & 0x01) != 0)
                {
                    sb.Append('X'); // dummy byte skipped when (ord1 & 1) != 0
                }
            }
            return sb.ToString();
        }

        string enc0A = EncodeOriginal0A("Abc123");
        Assert.True(FfftpIniMigrator.IsEncryptedPasswordFormat(enc0A));
        Assert.True(FfftpIniMigrator.TryDecryptPassword(enc0A, FfftpIniMigrator.DefaultMasterPassword, out string dec0A));
        Assert.Equal("Abc123", dec0A);
    }

    [Fact]
    public void FfftpIniMigrator_ImportFromIni_FtpsOnlySettings_NeverDowngradeToAutoOrPlainFtp()
    {
        // P2-01 (v1.1.12): Official FFFTP FTPS-only combinations (UseNoEncryption=0) MUST NEVER fall back to Auto or PlainFtp!
        string iniPath = Path.Combine(_tempRoot, "p201_ftps_only.ini");
        string content =
            "[FFFTP]\r\n" +
            "Version=5800\r\n" +
            "[FFFTP\\Options]\r\n" +
            "SetNum=4\r\n" +
            "[FFFTP\\Options\\Host0]\r\n" +
            "Set=0\r\nHostName=FTPS両許可・平文禁止(21)\r\nHostAdrs=ftpes.example.jp\r\nUserName=u\r\nPort=21\r\n" +
            "UseNoEncryption=0\r\nUseFTPES=1\r\nUseFTPIS=1\r\n" +
            "[FFFTP\\Options\\Host1]\r\n" +
            "Set=0\r\nHostName=FTPS両許可・平文禁止(990)\r\nHostAdrs=ftpis.example.jp\r\nUserName=u\r\nPort=990\r\n" +
            "UseNoEncryption=0\r\nUseFTPES=1\r\nUseFTPIS=1\r\n" +
            "[FFFTP\\Options\\Host2]\r\n" +
            "Set=0\r\nHostName=UseFTPES単独指定\r\nHostAdrs=only-ftpes.example.jp\r\nUserName=u\r\nPort=21\r\n" +
            "UseFTPES=1\r\n" +
            "[FFFTP\\Options\\Host3]\r\n" +
            "Set=0\r\nHostName=平文とFTPS両許可\r\nHostAdrs=auto.example.jp\r\nUserName=u\r\nPort=21\r\n" +
            "UseNoEncryption=1\r\nUseFTPES=1\r\nUseFTPIS=0\r\n";
        File.WriteAllText(iniPath, content, new UTF8Encoding(false));

        var imported = FfftpIniMigrator.ImportFromIni(iniPath);
        Assert.Equal(4, imported.Bookmarks.Count);
        Assert.Equal(EncryptionOption.ExplicitFtps, imported.Bookmarks[0].Encryption);
        Assert.Equal(EncryptionOption.ImplicitFtps, imported.Bookmarks[1].Encryption);
        Assert.Equal(EncryptionOption.ExplicitFtps, imported.Bookmarks[2].Encryption);
        Assert.Equal(EncryptionOption.Auto, imported.Bookmarks[3].Encryption);
    }

    [Fact]
    public void FfftpIniMigrator_ImportFromIni_BomlessUtf8Kaihatsu_SetGroupHierarchyAndEscapedJapaneseNames_RestoreCleanly()
    {
        // P2-02 (v1.1.12):
        // 1) Pure BOM-less UTF-8 with HostName=開発 MUST stay "開発" (NEVER garbled to CP932 "髢狗匱"!)
        // 2) Official FFFTP group key `Set=128` / `Set=1` MUST restore group hierarchy!
        // 3) Escaped Japanese strings (\uHHHH, \xHH, \xHHHH) MUST unescape cleanly while keeping Windows LocalDir intact!
        string iniPath = Path.Combine(_tempRoot, "p202_kaihatsu_and_escapes.ini");
        string content =
            "[FFFTP]\r\n" +
            "Version=5800\r\n" +
            "[FFFTP\\Options]\r\n" +
            "SetNum=4\r\n" +
            "[FFFTP\\Options\\Host0]\r\n" +
            "Set=32768\r\n" +
            "HostName=\\E9\\96\\8B\\E7\\99\\BA\r\n" +
            "[FFFTP\\Options\\Host1]\r\n" +
            "Set=1\r\n" +
            "HostName=開発\r\n" +
            "HostAdrs=dev1.example.jp\r\n" +
            "UserName=dev\r\n" +
            "LocalDir=C:\\Users\\new\\test\r\n" +
            "RemoteDir=/var/www\r\n" +
            "[FFFTP\\Options\\Host2]\r\n" +
            "Set=1\r\n" +
            "HostName=\\u958B\\u767A\\u30B5\\u30FC\\u30D0\\u30FC\r\n" +
            "HostAdrs=dev2.example.jp\r\n" +
            "UserName=dev\r\n" +
            "[FFFTP\\Options\\Host3]\r\n" +
            "Set=1\r\n" +
            "HostName=\\E9\\96\\8B\\E7\\99\\BA2\r\n" +
            "HostAdrs=dev3.example.jp\r\n" +
            "UserName=dev\r\n";
        File.WriteAllText(iniPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var preview = FfftpIniMigrator.InspectIniFile(iniPath);
        Assert.Equal("UTF-8", preview.DetectedEncodingName);
        Assert.Equal(3, preview.HostCount);
        Assert.Equal(1, preview.GroupCount);

        var res = FfftpIniMigrator.ImportFromIni(iniPath, includeGroupPrefix: true);
        Assert.Equal(3, res.Bookmarks.Count);
        Assert.Equal("開発 / 開発", res.Bookmarks[0].Name);
        Assert.Equal("C:\\Users\\new\\test", res.Bookmarks[0].LocalDir);
        Assert.Equal("開発 / 開発サーバー", res.Bookmarks[1].Name);
        Assert.Equal("開発 / 開発2", res.Bookmarks[2].Name);
    }

    [Fact]
    public void FfftpIniMigrator_ExportToIni_EmitsOfficialSetNumSetAndPasswordKeysAndNulTerminated0CPassword()
    {
        // P1 + P2-03 (v1.1.12): Verify exported INI contains official FFFTP keys (SetNum, Set=0, Password=0C...)
        // and that the 0C ciphertext decrypts with official 16-byte FFFTP key derivation to NUL-terminated plaintext!
        string outPath = Path.Combine(_tempRoot, "p203_official_export.ini");
        var bm = new FtpBookmark
        {
            Name = "開発",
            Host = "ftp.dev.example.jp",
            Port = 21,
            User = "devuser",
            Encryption = EncryptionOption.ExplicitFtps,
            LocalDir = @"C:\01_data\2026_release\開発",
            InitialRemoteDir = "/public_html"
        };
        bm.Password = "OfficialFfftp!58";

        var exp = FfftpIniMigrator.ExportToIni(
            outPath,
            new[] { bm },
            includePasswords: true,
            masterPassword: null,
            allowDefaultWeakMasterPassword: true);
        Assert.Equal(1, exp.ExportedCount);

        string text = File.ReadAllText(outPath, Encoding.UTF8);
        Assert.DoesNotContain("EncryptAllDetector=1\r\n", text);
        Assert.DoesNotContain("EncryptAllDetector=1\n", text);
        // P2-01 (v1.1.15): EncryptAllDetector MUST be under [FFFTP] (root section), NOT [FFFTP\Options]!
        int ffftpSecIdx = text.IndexOf("[FFFTP]", StringComparison.Ordinal);
        int optSecIdx = text.IndexOf("[FFFTP\\Options]", StringComparison.Ordinal);
        int detIdx = text.IndexOf("EncryptAllDetector=0C", StringComparison.Ordinal);
        Assert.True(ffftpSecIdx >= 0 && detIdx > ffftpSecIdx && detIdx < optSecIdx);
        Assert.Contains("SetNum=1", text);
        Assert.Contains("Set=0", text);
        Assert.Contains("Password=0C", text);
        Assert.Contains("NoEncryption=0", text);
        Assert.Contains("FTPES=1", text);
        Assert.Contains("FTPIS=0", text);
        // P2 (v1.1.14): Digit-prefixed folders MUST escape '\' as '\\' so FFFTP does not parse \01 / \20 as hex bytes!
        Assert.Contains(@"LocalDir=C:\\01_data\\2026_release\\開発", text);

        // Verify EncryptAllDetector decrypts to "0" (normal FFFTP v5.8 mode) with official 16-byte key!
        string? detLine = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("EncryptAllDetector=0C", StringComparison.Ordinal));
        Assert.NotNull(detLine);
        string rawDet = detLine!["EncryptAllDetector=".Length..];
        Assert.True(FfftpIniMigrator.TryDecryptPassword(rawDet, FfftpIniMigrator.DefaultMasterPassword, out string decDet));
        Assert.Equal("0", decDet);

        // Re-importing exported INI MUST restore exact LocalDir and Password!
        var reimp = FfftpIniMigrator.ImportFromIni(outPath, masterPassword: null);
        Assert.Single(reimp.Bookmarks);
        Assert.Equal(@"C:\01_data\2026_release\開発", reimp.Bookmarks[0].LocalDir);
        Assert.Equal("OfficialFfftp!58", reimp.Bookmarks[0].Password);

        // Extract Password=0C... and independently decrypt with official 16-byte key + zero-padding (PaddingMode.None)!
        string? pwLine = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("Password=0C", StringComparison.Ordinal));
        Assert.NotNull(pwLine);
        string raw0C = pwLine!["Password=".Length..];
        int colon = raw0C.IndexOf(':');
        byte[] iv = Convert.FromHexString(raw0C[2..colon]);
        byte[] ct = Convert.FromHexString(raw0C[(colon + 1)..]);
        byte[] officialKey = FfftpIniMigrator.DeriveFfftp0CAesKey(Encoding.UTF8.GetBytes("DefaultPassword"), reverseFourByteWords: true);

        using var aes = System.Security.Cryptography.Aes.Create();
        aes.KeySize = 256;
        aes.Mode = System.Security.Cryptography.CipherMode.CBC;
        aes.Padding = System.Security.Cryptography.PaddingMode.None;
        aes.Key = officialKey;
        aes.IV = iv;
        using var dec = aes.CreateDecryptor();
        byte[] plainBytes = dec.TransformFinalBlock(ct, 0, ct.Length);
        int nulIdx = Array.IndexOf(plainBytes, (byte)0);
        Assert.True(nulIdx > 0);
        Assert.Equal("OfficialFfftp!58", Encoding.UTF8.GetString(plainBytes[..nulIdx]));
    }

    [Fact]
    public void BookmarkManager_ImportAtomic_UndecryptedSameName_KeepsExistingIntactAndNeverTransfersPasswordToDifferentTarget()
    {
        // P1-01 (v1.1.13):
        // 1) Same name + SAME connection identity (Host/Port/User/Encryption/AllowInvalidCert) -> keep existing record intact (including saved password).
        // 2) Same name + DIFFERENT connection target (e.g. different Port, Host, User, or Encryption) -> MUST NEVER move
        //    saved password to the new target! Keep existing record untouched AND import incoming as a distinct bookmark with empty password (both merge & replaceAll).
        string bmDir = Path.Combine(_tempRoot, "p101_strict_connection_identity");
        Directory.CreateDirectory(bmDir);
        string? prevDir = BookmarkManager.DirectoryOverride;
        BookmarkManager.DirectoryOverride = bmDir;
        try
        {
            var existing = new FtpBookmark
            {
                Name = "ProdSite",
                Host = "prod.example.jp",
                Port = 21,
                User = "admin",
                Encryption = EncryptionOption.ExplicitFtps,
                AllowInvalidCert = false,
                EncryptedPassword = "PRESERVED_EXISTING_CIPHERTEXT_TOKEN"
            };
            BookmarkManager.Save(new List<FtpBookmark> { existing });

            // Case A: Merge with DIFFERENT port -> MUST keep existing ProdSite (port 21 + password) AND add separate "ProdSite (imported)" (port 2121 + EMPTY password)!
            var incomingDifferentPort = new FtpBookmark
            {
                Name = "ProdSite",
                Host = "prod.example.jp",
                Port = 2121,
                User = "admin",
                Encryption = EncryptionOption.ExplicitFtps,
                AllowInvalidCert = false,
                EncryptedPassword = ""
            };
            var (savedDiffMerge, addedDM, updatedDM) = BookmarkManager.ImportAtomic(
                new[] { incomingDifferentPort },
                replaceAll: false,
                undecryptedBookmarkNames: new[] { "ProdSite" });

            Assert.Equal(1, addedDM);
            Assert.Equal(0, updatedDM);
            Assert.Equal(2, savedDiffMerge.Count);

            var keptOriginal = savedDiffMerge.First(b => b.Name == "ProdSite");
            Assert.Equal(21, keptOriginal.Port);
            Assert.Equal("PRESERVED_EXISTING_CIPHERTEXT_TOKEN", keptOriginal.EncryptedPassword);

            var importedSeparate = savedDiffMerge.First(b => b.Name == "ProdSite (imported)");
            Assert.Equal(2121, importedSeparate.Port);
            Assert.Equal("", importedSeparate.EncryptedPassword); // NEVER receives existing password!

            // Case B: ReplaceAll with DIFFERENT host (attacker/staging server with same name) -> STILL protects original AND keeps incoming password EMPTY!
            BookmarkManager.Save(new List<FtpBookmark> { existing });
            var incomingDifferentHost = new FtpBookmark
            {
                Name = "ProdSite",
                Host = "other-server.example.net",
                Port = 21,
                User = "admin",
                Encryption = EncryptionOption.ExplicitFtps,
                AllowInvalidCert = false,
                EncryptedPassword = ""
            };
            var (savedDiffReplace, _, _) = BookmarkManager.ImportAtomic(
                new[] { incomingDifferentHost },
                replaceAll: true,
                undecryptedBookmarkNames: new[] { "ProdSite" });

            Assert.Equal(2, savedDiffReplace.Count);
            var origAfterReplace = savedDiffReplace.First(b => b.Name == "ProdSite");
            Assert.Equal("prod.example.jp", origAfterReplace.Host);
            Assert.Equal("PRESERVED_EXISTING_CIPHERTEXT_TOKEN", origAfterReplace.EncryptedPassword);

            var otherAfterReplace = savedDiffReplace.First(b => b.Name == "ProdSite (imported)");
            Assert.Equal("other-server.example.net", otherAfterReplace.Host);
            Assert.Equal("", otherAfterReplace.EncryptedPassword);

            // Case C: Same name + IDENTICAL connection identity (Host/Port/User/Encryption/AllowInvalidCert) -> keeps existing record intact!
            BookmarkManager.Save(new List<FtpBookmark> { existing });
            var incomingIdentical = new FtpBookmark
            {
                Name = "ProdSite",
                Host = "PROD.EXAMPLE.JP",
                Port = 21,
                User = "admin",
                Encryption = EncryptionOption.ExplicitFtps,
                AllowInvalidCert = false,
                EncryptedPassword = ""
            };
            var (savedIdentical, _, updatedId) = BookmarkManager.ImportAtomic(
                new[] { incomingIdentical },
                replaceAll: false,
                undecryptedBookmarkNames: new[] { "ProdSite" });

            Assert.Single(savedIdentical);
            Assert.Equal(1, updatedId);
            Assert.Equal("PRESERVED_EXISTING_CIPHERTEXT_TOKEN", savedIdentical[0].EncryptedPassword);
            Assert.Equal(21, savedIdentical[0].Port);
        }
        finally
        {
            BookmarkManager.DirectoryOverride = prevDir;
        }
    }
    [Fact]
    public void UnixAesGcmSecretProtector_LinuxSecretServiceUnavailable_FallsBackToKeyFileOnFirstSave_ButFailsClosedForExistingSecretServiceUsers()
    {
        // P2-06 (v1.1.12):
        Assert.True(UnixAesGcmSecretProtector.IsSecretServiceUnavailableError("secret-tool: The name org.freedesktop.secrets was not provided by any .service files"));
        Assert.True(UnixAesGcmSecretProtector.IsSecretServiceUnavailableError("secret-tool: Cannot autolaunch D-Bus without X11 $DISPLAY"));
        Assert.False(UnixAesGcmSecretProtector.IsSecretServiceUnavailableError("secret-tool: Cannot unlock keyring collection: item is locked"));

        string freshDir = Path.Combine(_tempRoot, "p206_fresh_unavail");
        string lockDir = Path.Combine(_tempRoot, "p206_lock");
        Directory.CreateDirectory(freshDir);

        static UnixAesGcmSecretProtector.BoundedCommandResult ServiceUnavailableRunner(string f, IReadOnlyList<string> a, string? s, int t)
            => new(true, false, false, 1, "", "secret-tool: The name org.freedesktop.secrets was not provided by any .service files");

        var freshProt = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = freshDir,
            UserGlobalKeyringLockDirectoryOverrideForTest = lockDir,
            ForceLinuxKeyringPathForTest = true,
            TestCommandRunnerOverride = ServiceUnavailableRunner
        };

        var preStatus = freshProt.GetCredentialStorageStatus();
        Assert.True(preStatus.IsFileFallback);
        Assert.Equal(Path.Combine(freshDir, ".master.key"), preStatus.KeyLocationDescription);

        string encFresh = freshProt.Protect("DebianHeadlessPassword!");
        Assert.StartsWith("enc:v2:kf:", encFresh);
        Assert.True(File.Exists(Path.Combine(freshDir, ".master.key")));
        Assert.True(File.Exists(Path.Combine(freshDir, ".master.meta")));

        freshProt.InvalidateCachedKey();
        Assert.True(freshProt.TryUnprotect(encFresh, out string decFresh));
        Assert.Equal("DebianHeadlessPassword!", decFresh);

        // Existing Secret Service user MUST STILL fail closed!
        string existingSsDir = Path.Combine(_tempRoot, "p206_existing_ss_bookmarks");
        Directory.CreateDirectory(existingSsDir);
        File.WriteAllText(
            Path.Combine(existingSsDir, "bookmarks.json"),
            "[{\"Name\":\"OldHost\",\"EncryptedPassword\":\"enc:v2:ss:12345678:AAAA\"}]",
            new UTF8Encoding(false));

        var existingSsProt = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = existingSsDir,
            UserGlobalKeyringLockDirectoryOverrideForTest = lockDir,
            ForceLinuxKeyringPathForTest = true,
            TestCommandRunnerOverride = ServiceUnavailableRunner
        };
        Assert.Throws<InvalidOperationException>(() => existingSsProt.Protect("MustNotSwitchToKeyFile"));
        Assert.False(File.Exists(Path.Combine(existingSsDir, ".master.key")));
    }

    [Fact]
    public void FfftpIniMigrator_OfficialV58EncryptionKeysAndDefaultHostInheritance_PreserveFtpsOnly()
    {
        // P2-01 (v1.1.13): Official FFFTP v5.8 keys (NoEncryption / FTPES / FTPIS) AND [FFFTP\Options\DefaultHost] inheritance
        string iniPath = Path.Combine(_tempRoot, "p201_v58_official_keys_and_defaulthost.ini");
        string content =
            "[FFFTP]\r\n" +
            "Version=5800\r\n" +
            "EncryptAllDetector=1\r\n" +
            "[FFFTP\\Options]\r\n" +
            "SetNum=4\r\n" +
            "[FFFTP\\Options\\DefaultHost]\r\n" +
            "NoEncryption=0\r\n" +
            "FTPES=1\r\n" +
            "FTPIS=0\r\n" +
            "Port=21\r\n" +
            "[FFFTP\\Options\\Host0]\r\n" +
            "Set=0\r\nHostName=公式Explicit専用\r\nHostAdrs=ftpes.example.jp\r\nUserName=u0\r\n" +
            "NoEncryption=0\r\nFTPES=1\r\nFTPIS=0\r\n" +
            "[FFFTP\\Options\\Host1]\r\n" +
            "Set=0\r\nHostName=公式Implicit専用\r\nHostAdrs=ftpis.example.jp\r\nUserName=u1\r\nPort=990\r\n" +
            "NoEncryption=0\r\nFTPES=0\r\nFTPIS=1\r\n" +
            "[FFFTP\\Options\\Host2]\r\n" +
            "Set=0\r\nHostName=DefaultHost継承FTPS専用\r\nHostAdrs=inherited.example.jp\r\nUserName=u2\r\n" +
            "[FFFTP\\Options\\Host3]\r\n" +
            "Set=0\r\nHostName=明示PlainFTP上書き\r\nHostAdrs=plain.example.jp\r\nUserName=u3\r\n" +
            "NoEncryption=1\r\nFTPES=0\r\nFTPIS=0\r\n";
        File.WriteAllText(iniPath, content, new UTF8Encoding(false));

        var imp = FfftpIniMigrator.ImportFromIni(iniPath);
        Assert.Equal(4, imp.Bookmarks.Count);
        Assert.Equal(EncryptionOption.ExplicitFtps, imp.Bookmarks[0].Encryption);
        Assert.Equal(EncryptionOption.ImplicitFtps, imp.Bookmarks[1].Encryption);
        Assert.Equal(EncryptionOption.ExplicitFtps, imp.Bookmarks[2].Encryption); // Inherited from DefaultHost!
        Assert.Equal(EncryptionOption.PlainFtp, imp.Bookmarks[3].Encryption);
    }

    [Fact]
    public void FfftpIniMigrator_OfficialByteEscapes_RespectsIniVersionForUtf8AndCp932AndEscapedLocalDir()
    {
        // P2-02 (v1.1.13):
        // 1) FFFTP v1.97b (Version=1970): Shift_JIS CP932 byte escape with ASCII 2nd byte (`\8AJ\94\AD` == "開発")
        // 2) FFFTP v5.8 (Version=5800): UTF-8 byte escape (`\E9\96\8B\E7\99\BA` == "開発") + escaped LocalDir (`C:\5CUsers\5C\E9\96\8B\E7\99\BA`)
        string legacyIni = Path.Combine(_tempRoot, "p202_cp932_byte_escape.ini");
        string legacyContent =
            "[FFFTP]\r\n" +
            "Version=1970\r\n" +
            "[FFFTP\\Options\\Host0]\r\n" +
            "Set=32768\r\n" +
            "HostName=\\8AJ\\94\\AD\r\n" +
            "[FFFTP\\Options\\Host1]\r\n" +
            "Set=1\r\n" +
            "HostName=\\8AJ\\94\\AD\\83T\\81[\\83o\\81[\r\n" +
            "HostAdrs=cp932.example.jp\r\n" +
            "UserName=olduser\r\n";
        File.WriteAllText(legacyIni, legacyContent, Encoding.ASCII);

        var resLegacy = FfftpIniMigrator.ImportFromIni(legacyIni, includeGroupPrefix: true);
        Assert.Single(resLegacy.Bookmarks);
        Assert.Equal(1, resLegacy.GroupSkippedCount);
        Assert.Equal("開発 / 開発サーバー", resLegacy.Bookmarks[0].Name);

        string v58Ini = Path.Combine(_tempRoot, "p202_v58_escaped_localdir.ini");
        string v58Content =
            "[FFFTP]\r\n" +
            "Version=5800\r\n" +
            "[FFFTP\\Options\\Host0]\r\n" +
            "Set=0\r\n" +
            "HostName=\\E9\\96\\8B\\E7\\99\\BA\\20Host\r\n" +
            "HostAdrs=v58.example.jp\r\n" +
            "UserName=u\r\n" +
            "LocalDir=C:\\5CUsers\\5C\\E9\\96\\8B\\E7\\99\\BA\r\n";
        File.WriteAllText(v58Ini, v58Content, new UTF8Encoding(false));

        var resV58 = FfftpIniMigrator.ImportFromIni(v58Ini);
        Assert.Single(resV58.Bookmarks);
        Assert.Equal("開発 Host", resV58.Bookmarks[0].Name);
        Assert.Equal("C:\\Users\\開発", resV58.Bookmarks[0].LocalDir);
    }

    [Fact]
    public void FfftpIniMigrator_Decrypt0C_OfficialZeroPaddedJapaneseAndExact32ByteAnd16ByteAsciiAndHeaderVerifier()
    {
        // P2-04 (v1.1.13): Official FFFTP v5.8 zero-padded AES-256-CBC vectors generated in Python:
        // 1) Japanese UTF-8 password ("開発パスワード2026!"), zero-padded to 32 bytes
        const string vecJapanese = "0C102030405060708090A0B0C0D0E0F001:CECAE1D36B14686ECA0A4FC177A7673BD882B2221E932206161863FBCDE2F0D8";
        Assert.True(FfftpIniMigrator.TryDecryptPassword(vecJapanese, FfftpIniMigrator.DefaultMasterPassword, out string decJp));
        Assert.Equal("開発パスワード2026!", decJp);

        // 2) Exact 32-byte ASCII password ("0123456789ABCDEF0123456789ABCDEF") with ZERO NUL bytes in ciphertext!
        const string vec32 = "0C202122232425262728292A2B2C2D2E2F:D1EE4B55BCD4CEA0472D3988A0D11232430A27D901D191FA59ED9C9D9D9059BB";
        Assert.True(FfftpIniMigrator.TryDecryptPassword(vec32, FfftpIniMigrator.DefaultMasterPassword, out string dec32));
        Assert.Equal("0123456789ABCDEF0123456789ABCDEF", dec32);

        // 3) Exact 16-byte ASCII password with custom master password & ZERO NUL bytes in ciphertext!
        const string vec16 = "0C303132333435363738393A3B3C3D3E3F:62A581315AB6D91006B776086EB10646";
        Assert.True(FfftpIniMigrator.TryDecryptPassword(vec16, "CustomMaster#58", out string dec16));
        Assert.Equal("AbCdEf0123456789", dec16);

        // Wrong master password MUST still fail cleanly!
        Assert.False(FfftpIniMigrator.TryDecryptPassword(vecJapanese, "WrongPass!", out _));
        Assert.False(FfftpIniMigrator.TryDecryptPassword(vec32, "WrongPass!", out _));
        Assert.False(FfftpIniMigrator.TryDecryptPassword(vec16, "WrongPass!", out _));

        // 4) Header master password verifier (0C encrypted normal-mode EncryptAllDetector="0") pre-check in ImportFromIni
        string verIni = Path.Combine(_tempRoot, "p204_header_verifier.ini");
        string encDetector = FfftpIniMigrator.EncryptPasswordAes0C("0", "HeaderMaster!2026");
        string encHostPass = FfftpIniMigrator.EncryptPasswordAes0C("開発パスワード2026!", "HeaderMaster!2026");
        string content =
            "[FFFTP]\r\nVersion=5800\r\n" +
            "[FFFTP\\Options]\r\n" +
            $"EncryptAllDetector={encDetector}\r\n" +
            "SetNum=1\r\n" +
            "[FFFTP\\Options\\Host0]\r\n" +
            "Set=0\r\nHostName=VerifierHost\r\nHostAdrs=v.example.jp\r\nUserName=u\r\n" +
            $"Password={encHostPass}\r\n";
        File.WriteAllText(verIni, content, new UTF8Encoding(false));

        var wrongRes = FfftpIniMigrator.ImportFromIni(verIni, masterPassword: "WrongMaster!");
        Assert.Equal(1, wrongRes.PasswordUndecryptedCount);
        Assert.Equal("", wrongRes.Bookmarks[0].Password);

        var okRes = FfftpIniMigrator.ImportFromIni(verIni, masterPassword: "HeaderMaster!2026");
        Assert.Equal(0, okRes.PasswordUndecryptedCount);
        Assert.Equal(1, okRes.PasswordDecryptedCount);
        Assert.Equal("開発パスワード2026!", okRes.Bookmarks[0].Password);
    }

    [Fact]
    public void UnixAesGcmSecretProtector_LinuxSecretServiceUnavailable_FailsClosedWhenOnlyBackupFileHasExistingSecretServiceBookmarks()
    {
        // P2-06 (v1.1.13): When primary bookmarks.json & .master.meta are missing, but bookmarks.json.bak
        // contains existing Secret Service (enc:v2:ss:) tokens, ServiceUnavailable MUST fail closed and NEVER switch to .master.key!
        string bakOnlyDir = Path.Combine(_tempRoot, "p206_bak_only_ss_recovery");
        string lockDir = Path.Combine(_tempRoot, "p206_bak_lock");
        Directory.CreateDirectory(bakOnlyDir);

        File.WriteAllText(
            Path.Combine(bakOnlyDir, "bookmarks.json.bak"),
            "[{\"Name\":\"BackedUpHost\",\"EncryptedPassword\":\"enc:v2:ss:abcdef12:AAAA\"}]",
            new UTF8Encoding(false));

        static UnixAesGcmSecretProtector.BoundedCommandResult ServiceUnavailableRunner(string f, IReadOnlyList<string> a, string? s, int t)
            => new(true, false, false, 1, "", "secret-tool: The name org.freedesktop.secrets was not provided by any .service files");

        var prot = new UnixAesGcmSecretProtector
        {
            KeyDirectoryOverrideForTest = bakOnlyDir,
            UserGlobalKeyringLockDirectoryOverrideForTest = lockDir,
            ForceLinuxKeyringPathForTest = true,
            TestCommandRunnerOverride = ServiceUnavailableRunner
        };

        var status = prot.GetCredentialStorageStatus();
        Assert.False(status.IsFileFallback);
        Assert.Equal(UnixAesGcmSecretProtector.SourceSecretService, status.StorageKind);

        Assert.Throws<InvalidOperationException>(() => prot.Protect("MustNotSwitchDuringBackupRecovery"));
        Assert.False(File.Exists(Path.Combine(bakOnlyDir, ".master.key")));
    }

    [Fact]
    public void FfftpIniMigrator_OfficialV58NormalIni_EncryptAllDetectorZeroAndRandomTailAfterNul_DecryptsWithRightMasterAndRejectsWrongMaster()
    {
        // P1 (v1.1.14): Genuine FFFTP v5.8 normal INI format:
        // - EncryptAllDetector decrypts to "0" (default EncryptAll=0) with random bytes after NUL
        // - Host passwords have random bytes after NUL (short ASCII, short Japanese, multi-block Japanese, fixed-32B buffer, exact 32B no-NUL)
        const string detZeroDefault = "0CA1A2A3A4A5A6A7A8A9AAABACADAEAF00:FEB2BD7E5D2FCC32BCFB1E7C0C2E4EB3";
        const string passShortAscii = "0CD1D2D3D4D5D6D7D8D9DADBDCDDDEDF00:2078AAE87583D842A936536EDC7086F0"; // "pass123\0<rand>"
        const string passShortJp = "0CE1E2E3E4E5E6E7E8E9EAEBECEDEEEF00:11D50375B5B538916985C726008E245A";    // "開発鍵!\0<rand>"
        const string passFix32Short = "0C77777777777777777777777777777777:D62DD1F90C1A71737D29EA52F660E7E280C351712B08AEAB803B770F45012F27"; // "abc\0<28 rand bytes>"

        // 1) Normal INI with DefaultPassword
        string defaultIni = Path.Combine(_tempRoot, "p1_v1114_ffftp_v58_default_master.ini");
        string contentDefault =
            "[FFFTP]\r\nVersion=5800\r\n" +
            "[FFFTP\\Options]\r\n" +
            "Version=5800\r\n" +
            $"EncryptAllDetector={detZeroDefault}\r\n" +
            "SetNum=3\r\n" +
            "[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=ShortAscii\r\nHostAdrs=a.example.jp\r\nUserName=ua\r\n" +
            $"Password={passShortAscii}\r\n" +
            "[FFFTP\\Options\\Host1]\r\nSet=0\r\nHostName=ShortJapanese\r\nHostAdrs=b.example.jp\r\nUserName=ub\r\n" +
            $"Password={passShortJp}\r\n" +
            "[FFFTP\\Options\\Host2]\r\nSet=0\r\nHostName=Fixed32Short\r\nHostAdrs=c.example.jp\r\nUserName=uc\r\n" +
            $"Password={passFix32Short}\r\n";
        File.WriteAllText(defaultIni, contentDefault, new UTF8Encoding(false));

        // Correct default master password -> ALL 3 hosts decrypt cleanly!
        var okDef = FfftpIniMigrator.ImportFromIni(defaultIni, masterPassword: null);
        Assert.Equal(3, okDef.Bookmarks.Count);
        Assert.Equal(3, okDef.PasswordDecryptedCount);
        Assert.Equal(0, okDef.PasswordUndecryptedCount);
        Assert.Equal("pass123", okDef.Bookmarks[0].Password);
        Assert.Equal("開発鍵!", okDef.Bookmarks[1].Password);
        Assert.Equal("abc", okDef.Bookmarks[2].Password);

        // Wrong master password -> EncryptAllDetector fails -> ALL 3 hosts rejected (0 decrypted, 3 undecrypted)!
        var badDef = FfftpIniMigrator.ImportFromIni(defaultIni, masterPassword: "WrongMasterPassword!");
        Assert.Equal(0, badDef.PasswordDecryptedCount);
        Assert.Equal(3, badDef.PasswordUndecryptedCount);
        Assert.All(badDef.Bookmarks, b => Assert.Equal("", b.Password));

        // 2) Normal INI with custom master password ("MyMaster#2026"), EncryptAllDetector="0" + random tail, Japanese & 32-byte passwords
        const string detZeroCustom = "0CC1C2C3C4C5C6C7C8C9CACBCCCDCECF00:6F85E2DB73B910A99069D730F64FD051";
        const string passCustomJp = "0CF1F2F3F4F5F6F7F8F9FAFBFCFDFEFF00:F80C14C1E6B8A6B42144FF63B9CAEAE4781F1656B12A6DC783CD0F142F14D677";
        const string pass32Exact = "0C0102030405060708090A0B0C0D0E0F10:B39496BED090F45AACA1B62E88FF3CB0AF858D715A88B239B76FB01C9513E471";

        string customIni = Path.Combine(_tempRoot, "p1_v1114_ffftp_v58_custom_master.ini");
        string contentCustom =
            "[FFFTP]\r\nVersion=5800\r\n" +
            "[FFFTP\\Options]\r\n" +
            $"EncryptAllDetector={detZeroCustom}\r\n" +
            "SetNum=2\r\n" +
            "[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=CustomJp\r\nHostAdrs=jp.example.jp\r\nUserName=uj\r\n" +
            $"Password={passCustomJp}\r\n" +
            "[FFFTP\\Options\\Host1]\r\nSet=0\r\nHostName=Custom32\r\nHostAdrs=c32.example.jp\r\nUserName=u32\r\n" +
            $"Password={pass32Exact}\r\n";
        File.WriteAllText(customIni, contentCustom, new UTF8Encoding(false));

        // Default master password MUST reject custom-master INI!
        var badCustom = FfftpIniMigrator.ImportFromIni(customIni, masterPassword: null);
        Assert.Equal(0, badCustom.PasswordDecryptedCount);
        Assert.Equal(2, badCustom.PasswordUndecryptedCount);

        // Correct custom master password -> ALL 2 hosts decrypt cleanly!
        var okCustom = FfftpIniMigrator.ImportFromIni(customIni, masterPassword: "MyMaster#2026");
        Assert.Equal(2, okCustom.PasswordDecryptedCount);
        Assert.Equal(0, okCustom.PasswordUndecryptedCount);
        Assert.Equal("日本語パスワード58", okCustom.Bookmarks[0].Password);
        Assert.Equal("0123456789ABCDEF0123456789ABCDEF", okCustom.Bookmarks[1].Password);

        // Standalone TryDecryptPassword (without header) MUST also decrypt random-tail short ASCII & Japanese!
        Assert.True(FfftpIniMigrator.TryDecryptPassword(passShortAscii, FfftpIniMigrator.DefaultMasterPassword, out string s1));
        Assert.Equal("pass123", s1);
        Assert.True(FfftpIniMigrator.TryDecryptPassword(passShortJp, FfftpIniMigrator.DefaultMasterPassword, out string s2));
        Assert.Equal("開発鍵!", s2);
    }

    [Fact]
    public void FfftpIniMigrator_DefaultHostInheritance_InheritsHostAdrsUserNameAndPasswordInInspectAndImport()
    {
        // P2 (v1.1.14): Hosts omitting HostAdrs, UserName, or Password MUST inherit them from [FFFTP\Options\DefaultHost]
        // in BOTH InspectIniFile and ImportFromIni!
        const string detZeroDefault = "0CA1A2A3A4A5A6A7A8A9AAABACADAEAF00:FEB2BD7E5D2FCC32BCFB1E7C0C2E4EB3";
        const string defaultPass = "0CD1D2D3D4D5D6D7D8D9DADBDCDDDEDF00:2078AAE87583D842A936536EDC7086F0"; // "pass123"

        string iniPath = Path.Combine(_tempRoot, "p2_v1114_defaulthost_inheritance.ini");
        string content =
            "[FFFTP]\r\nVersion=5800\r\n" +
            "[FFFTP\\Options]\r\n" +
            $"EncryptAllDetector={detZeroDefault}\r\n" +
            "SetNum=2\r\n" +
            "[FFFTP\\Options\\DefaultHost]\r\n" +
            "HostAdrs=shared.example.jp\r\n" +
            "UserName=shared_user\r\n" +
            $"Password={defaultPass}\r\n" +
            "Port=2121\r\n" +
            "NoEncryption=0\r\nFTPES=1\r\nFTPIS=0\r\n" +
            "[FFFTP\\Options\\Host0]\r\n" +
            "Set=0\r\n" +
            "HostName=共通アドレス継承ホスト\r\n" +
            "UserName=custom_user\r\n" +
            "[FFFTP\\Options\\Host1]\r\n" +
            "Set=0\r\n" +
            "HostName=共通ユーザー継承ホスト\r\n" +
            "HostAdrs=host1.example.jp\r\n";
        File.WriteAllText(iniPath, content, new UTF8Encoding(false));

        var preview = FfftpIniMigrator.InspectIniFile(iniPath);
        Assert.Equal(2, preview.HostCount);
        Assert.Equal(2, preview.EncryptedPasswordCount);

        var imp = FfftpIniMigrator.ImportFromIni(iniPath, masterPassword: null);
        Assert.Equal(2, imp.Bookmarks.Count);
        Assert.Equal(2, imp.PasswordDecryptedCount);
        Assert.Equal(0, imp.PasswordUndecryptedCount);

        Assert.Equal("共通アドレス継承ホスト", imp.Bookmarks[0].Name);
        Assert.Equal("shared.example.jp", imp.Bookmarks[0].Host);
        Assert.Equal("custom_user", imp.Bookmarks[0].User);
        Assert.Equal("pass123", imp.Bookmarks[0].Password);
        Assert.Equal(2121, imp.Bookmarks[0].Port);
        Assert.Equal(EncryptionOption.ExplicitFtps, imp.Bookmarks[0].Encryption);

        Assert.Equal("共通ユーザー継承ホスト", imp.Bookmarks[1].Name);
        Assert.Equal("host1.example.jp", imp.Bookmarks[1].Host);
        Assert.Equal("shared_user", imp.Bookmarks[1].User);
        Assert.Equal("pass123", imp.Bookmarks[1].Password);
    }

    [Fact]
    public void FfftpIniMigrator_WindowsLocalDir_UnescapesOfficialDoubledBackslashWithHexBytesAndEscapesDigitFoldersOnExport()
    {
        // P2 (v1.1.14):
        // 1) Official FFFTP input combining `\\` path separators AND `\HH` byte escapes MUST NOT leave doubled `\\`!
        // 2) ExportToIni MUST escape `\` as `\\` so digit-prefixed folders (e.g. C:\01_work\2026\ab_dir) survive FFFTP's \HH reader!
        // 3) Legacy raw unescaped paths (C:\Users\new\test, C:\01data) MUST remain intact on import!
        string iniPath = Path.Combine(_tempRoot, "p2_v1114_localdir_escapes.ini");
        string content =
            "[FFFTP]\r\nVersion=5800\r\n" +
            "[FFFTP\\Options]\r\nSetNum=4\r\n" +
            "[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=OfficialMixed\r\nHostAdrs=h0.example.jp\r\nUserName=u\r\n" +
            "LocalDir=C:\\\\Users\\\\\\E9\\96\\8B\\E7\\99\\BA\\\\01_data\r\n" +
            "[FFFTP\\Options\\Host1]\r\nSet=0\r\nHostName=OfficialDoubledDigits\r\nHostAdrs=h1.example.jp\r\nUserName=u\r\n" +
            "LocalDir=C:\\\\01_work\\\\2026_release\\\\ab_test\r\n" +
            "[FFFTP\\Options\\Host2]\r\nSet=0\r\nHostName=RawUnescaped\r\nHostAdrs=h2.example.jp\r\nUserName=u\r\n" +
            "LocalDir=C:\\Users\\new\\test\r\n" +
            "[FFFTP\\Options\\Host3]\r\nSet=0\r\nHostName=RawDigitUnescaped\r\nHostAdrs=h3.example.jp\r\nUserName=u\r\n" +
            "LocalDir=C:\\01data\r\n";
        File.WriteAllText(iniPath, content, new UTF8Encoding(false));

        var imp = FfftpIniMigrator.ImportFromIni(iniPath);
        Assert.Equal(4, imp.Bookmarks.Count);
        Assert.Equal(@"C:\Users\開発\01_data", imp.Bookmarks[0].LocalDir);
        Assert.Equal(@"C:\01_work\2026_release\ab_test", imp.Bookmarks[1].LocalDir);
        Assert.Equal(@"C:\Users\new\test", imp.Bookmarks[2].LocalDir);
        Assert.Equal(@"C:\01data", imp.Bookmarks[3].LocalDir);

        // Verify Export -> FFFTP-style unescape round-trip for digit-prefixed folders!
        string outPath = Path.Combine(_tempRoot, "p2_v1114_digit_folder_export.ini");
        FfftpIniMigrator.ExportToIni(outPath, imp.Bookmarks, includePasswords: false);
        string exportedText = File.ReadAllText(outPath, Encoding.UTF8);
        Assert.Contains(@"LocalDir=C:\\01_work\\2026_release\\ab_test", exportedText);
        Assert.Contains(@"LocalDir=C:\\01data", exportedText);

        var reimp = FfftpIniMigrator.ImportFromIni(outPath);
        Assert.Equal(@"C:\Users\開発\01_data", reimp.Bookmarks[0].LocalDir);
        Assert.Equal(@"C:\01_work\2026_release\ab_test", reimp.Bookmarks[1].LocalDir);
        Assert.Equal(@"C:\Users\new\test", reimp.Bookmarks[2].LocalDir);
        Assert.Equal(@"C:\01data", reimp.Bookmarks[3].LocalDir);
    }

    [Fact]
    public void FfftpIniMigrator_EncryptAllDetectorOne_EncryptAllEnabledIni_BlocksImportFailClosed()
    {
        // P1-01 (v1.1.17): When EncryptAllDetector decrypts to "1" (FFFTP full-settings encryption mode),
        // ImportFromIni MUST abort with NotSupportedException instead of partially importing or allowing ReplaceAll!
        const string detOneCustom = "0CB1B2B3B4B5B6B7B8B9BABBBCBDBEBF00:971C65B5F3A7B05B48BA97C7DB5F96BA";
        const string passCustomJp = "0CF1F2F3F4F5F6F7F8F9FAFBFCFDFEFF00:F80C14C1E6B8A6B42144FF63B9CAEAE4781F1656B12A6DC783CD0F142F14D677";

        string iniPath = Path.Combine(_tempRoot, "p1_v1117_detector_one_blocked.ini");
        string content =
            "[FFFTP]\r\nVersion=5800\r\n" +
            "[FFFTP\\Options]\r\n" +
            $"EncryptAllDetector={detOneCustom}\r\n" +
            "SetNum=1\r\n" +
            "[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=EncAllHost\r\nHostAdrs=e.example.jp\r\nUserName=ue\r\n" +
            $"Password={passCustomJp}\r\n";
        File.WriteAllText(iniPath, content, new UTF8Encoding(false));

        Assert.Throws<NotSupportedException>(() => FfftpIniMigrator.ImportFromIni(iniPath, masterPassword: "MyMaster#2026"));

        var bad = FfftpIniMigrator.ImportFromIni(iniPath, masterPassword: "WrongMaster!");
        Assert.Equal(0, bad.PasswordDecryptedCount);
        Assert.Equal(1, bad.PasswordUndecryptedCount);
    }

    [Fact]
    public void FfftpIniMigrator_AnonymousHost_NeverInheritsDefaultHostPasswordOrNonAnonymousUser()
    {
        // P1 (v1.1.15): FFFTP omits individual Password for anonymous hosts (Anonymous=1).
        // FTPDX MUST NEVER copy DefaultHost's saved Password into an anonymous host (in either InspectIniFile or ImportFromIni)!
        const string detZeroDefault = "0CA1A2A3A4A5A6A7A8A9AAABACADAEAF00:FEB2BD7E5D2FCC32BCFB1E7C0C2E4EB3";
        const string defaultSecretPass = "0CD1D2D3D4D5D6D7D8D9DADBDCDDDEDF00:2078AAE87583D842A936536EDC7086F0"; // "pass123"

        string iniPath = Path.Combine(_tempRoot, "p1_v1115_anonymous_no_leak.ini");
        string content =
            "[FFFTP]\r\n" +
            "Version=5800\r\n" +
            $"EncryptAllDetector={detZeroDefault}\r\n" +
            "[FFFTP\\Options]\r\n" +
            "SetNum=3\r\n" +
            "[FFFTP\\Options\\DefaultHost]\r\n" +
            "UserName=corp_admin\r\n" +
            $"Password={defaultSecretPass}\r\n" +
            "[FFFTP\\Options\\Host0]\r\n" +
            "Set=0\r\n" +
            "HostName=PublicAnonymousFlag\r\n" +
            "HostAdrs=ftp.public.example.org\r\n" +
            "Anonymous=1\r\n" +
            "[FFFTP\\Options\\Host1]\r\n" +
            "Set=0\r\n" +
            "HostName=PublicAnonymousUser\r\n" +
            "HostAdrs=ftp2.public.example.org\r\n" +
            "UserName=anonymous\r\n" +
            "[FFFTP\\Options\\Host2]\r\n" +
            "Set=0\r\n" +
            "HostName=NormalInheritedHost\r\n" +
            "HostAdrs=internal.example.jp\r\n" +
            "Anonymous=0\r\n";
        File.WriteAllText(iniPath, content, new UTF8Encoding(false));

        var preview = FfftpIniMigrator.InspectIniFile(iniPath);
        Assert.Equal(3, preview.HostCount);
        Assert.Equal(1, preview.EncryptedPasswordCount);

        var imp = FfftpIniMigrator.ImportFromIni(iniPath, masterPassword: null);
        Assert.Equal(3, imp.Bookmarks.Count);
        Assert.Equal(1, imp.PasswordDecryptedCount);
        Assert.Equal(0, imp.PasswordUndecryptedCount);

        Assert.Equal("anonymous", imp.Bookmarks[0].User);
        Assert.Equal("", imp.Bookmarks[0].Password);

        Assert.Equal("anonymous", imp.Bookmarks[1].User);
        Assert.Equal("", imp.Bookmarks[1].Password);

        Assert.Equal("corp_admin", imp.Bookmarks[2].User);
        Assert.Equal("pass123", imp.Bookmarks[2].Password);
    }

    [Fact]
    public void FfftpIniMigrator_ExportToIni_WithoutPasswords_StillEmitsEncryptedEncryptAllDetectorUnderRootFfftpSection()
    {
        // P2-01 (v1.1.15): Even when includePasswords=false, exported INI MUST place 0C-encrypted EncryptAllDetector ("0")
        // directly under [FFFTP] (not [FFFTP\Options]) and emit Anonymous flag for anonymous hosts.
        string outPath = Path.Combine(_tempRoot, "p201_v1115_export_nopass.ini");
        var bms = new[]
        {
            new FtpBookmark { Name = "AnonSite", Host = "anon.example.org", Port = 21, User = "anonymous", Encryption = EncryptionOption.PlainFtp },
            new FtpBookmark { Name = "ProdSite", Host = "prod.example.jp", Port = 21, User = "deploy", Encryption = EncryptionOption.ExplicitFtps }
        };

        FfftpIniMigrator.ExportToIni(outPath, bms, includePasswords: false);
        string text = File.ReadAllText(outPath, Encoding.UTF8);

        int ffftpIdx = text.IndexOf("[FFFTP]", StringComparison.Ordinal);
        int optIdx = text.IndexOf("[FFFTP\\Options]", StringComparison.Ordinal);
        int detIdx = text.IndexOf("EncryptAllDetector=0C", StringComparison.Ordinal);
        Assert.True(ffftpIdx >= 0 && detIdx > ffftpIdx && detIdx < optIdx);
        Assert.DoesNotContain("EncryptAllDetector=0C", text[optIdx..]);
        Assert.Contains("Anonymous=1", text);
        Assert.Contains("Anonymous=0", text);

        var reimp = FfftpIniMigrator.ImportFromIni(outPath, masterPassword: null);
        Assert.Equal(2, reimp.Bookmarks.Count);
        Assert.Equal(0, reimp.PasswordUndecryptedCount);
    }

    [Fact]
    public void FfftpIniMigrator_OfficialV58_EmptyEncryptedPasswordAndCombiningDakutenJapanesePassword_DecryptCleanly()
    {
        // P2-03 (v1.1.15):
        // 1) Empty 0C password with random tail bytes ("\0<15 random bytes>") under verified header MUST decrypt to "" with 0 undecrypted!
        // 2) Japanese password with NFD combining dakuten / handakuten ("か\u3099ハ\u309Aス2026") MUST decrypt cleanly!
        const string detZeroDefault = "0CA1A2A3A4A5A6A7A8A9AAABACADAEAF00:FEB2BD7E5D2FCC32BCFB1E7C0C2E4EB3";
        const string emptyPassRand = "0C5566778899AABBCCDDEEFF0011223344:4C304C1A381447268D0D54F4C88EA4B8";
        const string dakutenPass = "0C445566778899AABBCCDDEEFF00112233:B3180FAA90317F32FC7E25FAACE05106E61486E96C1B92CEC88CDF4836CBCC28";

        string iniPath = Path.Combine(_tempRoot, "p203_v1115_empty_and_dakuten.ini");
        string content =
            "[FFFTP]\r\n" +
            "Version=5800\r\n" +
            $"EncryptAllDetector={detZeroDefault}\r\n" +
            "[FFFTP\\Options]\r\n" +
            "SetNum=2\r\n" +
            "[FFFTP\\Options\\Host0]\r\n" +
            "Set=0\r\nHostName=EmptyEncryptedPassHost\r\nHostAdrs=empty.example.jp\r\nUserName=u0\r\n" +
            $"Password={emptyPassRand}\r\n" +
            "[FFFTP\\Options\\Host1]\r\n" +
            "Set=0\r\nHostName=CombiningDakutenHost\r\nHostAdrs=jp.example.jp\r\nUserName=u1\r\n" +
            $"Password={dakutenPass}\r\n";
        File.WriteAllText(iniPath, content, new UTF8Encoding(false));

        var ok = FfftpIniMigrator.ImportFromIni(iniPath, masterPassword: null);
        Assert.Equal(2, ok.Bookmarks.Count);
        Assert.Equal(2, ok.PasswordDecryptedCount);
        Assert.Equal(0, ok.PasswordUndecryptedCount);
        Assert.Equal("", ok.Bookmarks[0].Password);
        Assert.Equal("か\u3099ハ\u309Aス2026", ok.Bookmarks[1].Password);

        var bad = FfftpIniMigrator.ImportFromIni(iniPath, masterPassword: "WrongMaster!");
        Assert.Equal(0, bad.PasswordDecryptedCount);
        Assert.Equal(2, bad.PasswordUndecryptedCount);

        Assert.True(FfftpIniMigrator.TryDecryptPassword(dakutenPass, FfftpIniMigrator.DefaultMasterPassword, out string decStandalone));
        Assert.Equal("か\u3099ハ\u309Aス2026", decStandalone);
    }

    [Fact]
    public void FfftpIniMigrator_LegacyV1113RawDigitWindowsPaths_CBackslash2026AndRawUnc_ArePreservedIntact()
    {
        // P2-04 (v1.1.15): Raw unescaped Windows paths exported by v1.1.13 (e.g., C:\2026, C:\ab\cd, \\server\2026)
        // MUST NOT have \20 converted to space ("C: 26")!
        string iniPath = Path.Combine(_tempRoot, "p204_v1115_raw_c_2026.ini");
        string content =
            "[FFFTP]\r\nVersion=5800\r\n" +
            "[FFFTP\\Options]\r\nSetNum=4\r\n" +
            "[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=Legacy2026\r\nHostAdrs=h0.example.jp\r\nUserName=u\r\n" +
            "LocalDir=C:\\2026\r\n" +
            "[FFFTP\\Options\\Host1]\r\nSet=0\r\nHostName=LegacyHexDir\r\nHostAdrs=h1.example.jp\r\nUserName=u\r\n" +
            "LocalDir=C:\\ab\\cd\\2026\r\n" +
            "[FFFTP\\Options\\Host2]\r\nSet=0\r\nHostName=RawUnc2026\r\nHostAdrs=h2.example.jp\r\nUserName=u\r\n" +
            "LocalDir=\\\\server\\2026\r\n" +
            "[FFFTP\\Options\\Host3]\r\nSet=0\r\nHostName=EscapedUnc2026\r\nHostAdrs=h3.example.jp\r\nUserName=u\r\n" +
            "LocalDir=\\\\\\\\server\\\\2026\r\n";
        File.WriteAllText(iniPath, content, new UTF8Encoding(false));

        var imp = FfftpIniMigrator.ImportFromIni(iniPath);
        Assert.Equal(4, imp.Bookmarks.Count);
        Assert.Equal(@"C:\2026", imp.Bookmarks[0].LocalDir);
        Assert.Equal(@"C:\ab\cd\2026", imp.Bookmarks[1].LocalDir);
        Assert.Equal(@"\\server\2026", imp.Bookmarks[2].LocalDir);
        Assert.Equal(@"\\server\2026", imp.Bookmarks[3].LocalDir);
    }

    [Fact]
    public void FfftpIniMigrator_EncryptAllConsistency_ExportsEncryptAllZeroAndRejectsDetectorModeMismatch()
    {
        // P2-01 (v1.1.16):
        // 1) ExportToIni emits EncryptAll=0 and 0C-encrypted EncryptAllDetector ("0") under [FFFTP].
        // 2) Importing an INI where EncryptAll=1 disagrees with EncryptAllDetector="0" MUST fail verification (0 decrypted).
        string outPath = Path.Combine(_tempRoot, "p201_v1116_encryptall_export.ini");
        var bm = new FtpBookmark { Name = "SiteA", Host = "a.example.jp", Port = 21, User = "u", Encryption = EncryptionOption.ExplicitFtps };
        bm.Password = "PassA#2026";
        FfftpIniMigrator.ExportToIni(outPath, new[] { bm }, includePasswords: true, masterPassword: "CustomKey#16");
        string exported = File.ReadAllText(outPath, Encoding.UTF8);

        int ffftpIdx = exported.IndexOf("[FFFTP]", StringComparison.Ordinal);
        int optIdx = exported.IndexOf("[FFFTP\\Options]", StringComparison.Ordinal);
        int encAllIdx = exported.IndexOf("EncryptAll=0", StringComparison.Ordinal);
        Assert.True(ffftpIdx >= 0 && encAllIdx > ffftpIdx && encAllIdx < optIdx);

        // Tamper EncryptAll=0 -> EncryptAll=1 -> MUST be detected as unsupported full-settings encryption and blocked!
        string mismatchPath = Path.Combine(_tempRoot, "p201_v1117_encryptall_one_blocked.ini");
        File.WriteAllText(mismatchPath, exported.Replace("EncryptAll=0", "EncryptAll=1"), new UTF8Encoding(false));
        var prevBlocked = FfftpIniMigrator.InspectIniFile(mismatchPath);
        Assert.True(prevBlocked.IsEncryptedAllSettings);
        Assert.Equal(0, prevBlocked.HostCount);
        Assert.Throws<NotSupportedException>(() => FfftpIniMigrator.ImportFromIni(mismatchPath, masterPassword: "CustomKey#16"));

        // Wrong master password against EncryptAll=0 + EncryptAllDetector="0" MUST still reject as Mismatch (0 decrypted)!
        var wrongMaster = FfftpIniMigrator.ImportFromIni(outPath, masterPassword: "WrongKey#99");
        Assert.Equal(0, wrongMaster.PasswordDecryptedCount);
        Assert.Equal(1, wrongMaster.PasswordUndecryptedCount);
        Assert.Equal("", wrongMaster.Bookmarks[0].Password);
    }

    [Fact]
    public void FfftpIniMigrator_RegularFtpUserInheritanceAndAnonymousUserMail_ImportAndExportRoundTrip()
    {
        // P2-02 (v1.1.16):
        // 1) Regular host inheriting UserName="ftp" from DefaultHost (with Anonymous omitted) MUST keep User="ftp" + DefaultHost password (NOT converted to "anonymous"!).
        // 2) Official anonymous host (Anonymous=1) MUST read [FFFTP\Options] UserMail as password and NEVER inherit DefaultHost password!
        // 3) ExportToIni(includePasswords: true) MUST emit UserMail for anonymous bookmarks, with Anonymous=1 & Password= (empty) for matching anonymous hosts,
        //    and Anonymous=0 & encrypted Password for a second anonymous host with a distinct password so no login info is lost on either FFFTP or FTPDX!
        const string detZeroDefault = "0CA1A2A3A4A5A6A7A8A9AAABACADAEAF00:FEB2BD7E5D2FCC32BCFB1E7C0C2E4EB3";
        const string defaultSecretPass = "0CD1D2D3D4D5D6D7D8D9DADBDCDDDEDF00:2078AAE87583D842A936536EDC7086F0"; // "pass123"

        string iniPath = Path.Combine(_tempRoot, "p202_v1116_ftp_user_and_usermail.ini");
        string content =
            "[FFFTP]\r\n" +
            "Version=5800\r\n" +
            "EncryptAll=0\r\n" +
            $"EncryptAllDetector={detZeroDefault}\r\n" +
            "[FFFTP\\Options]\r\n" +
            "UserMail=anon-mail@example.org\r\n" +
            "SetNum=2\r\n" +
            "[FFFTP\\Options\\DefaultHost]\r\n" +
            "UserName=ftp\r\n" +
            $"Password={defaultSecretPass}\r\n" +
            "[FFFTP\\Options\\Host0]\r\n" +
            "Set=0\r\n" +
            "HostName=RegularFtpAccount\r\n" +
            "HostAdrs=regular.example.jp\r\n" +
            "[FFFTP\\Options\\Host1]\r\n" +
            "Set=0\r\n" +
            "HostName=OfficialAnonWithUserMail\r\n" +
            "HostAdrs=pub.example.org\r\n" +
            "Anonymous=1\r\n";
        File.WriteAllText(iniPath, content, new UTF8Encoding(false));

        var imp = FfftpIniMigrator.ImportFromIni(iniPath, masterPassword: null);
        Assert.Equal(2, imp.Bookmarks.Count);
        Assert.Equal(0, imp.PasswordUndecryptedCount);

        // Host0: Regular "ftp" user inherited from DefaultHost -> MUST stay "ftp" with "pass123"!
        Assert.Equal("ftp", imp.Bookmarks[0].User);
        Assert.Equal("pass123", imp.Bookmarks[0].Password);

        // Host1: Anonymous=1 -> MUST get User="anonymous" and Password="anon-mail@example.org" from UserMail (NEVER "pass123")!
        Assert.Equal("anonymous", imp.Bookmarks[1].User);
        Assert.Equal("anon-mail@example.org", imp.Bookmarks[1].Password);

        // Export round-trip with 2 anonymous bookmarks (different passwords) + 1 regular "ftp" bookmark!
        string exportPath = Path.Combine(_tempRoot, "p202_v1116_export_anon_usermail.ini");
        var bms = new List<FtpBookmark>
        {
            new() { Name = "AnonPrimary", Host = "anon1.example.org", Port = 21, User = "anonymous", Encryption = EncryptionOption.PlainFtp },
            new() { Name = "AnonDistinct", Host = "anon2.example.org", Port = 21, User = "anonymous", Encryption = EncryptionOption.PlainFtp },
            new() { Name = "RegularFtp", Host = "reg.example.jp", Port = 21, User = "ftp", Encryption = EncryptionOption.ExplicitFtps }
        };
        bms[0].Password = "primary-anon@example.org";
        bms[1].Password = "distinct-anon@example.net";
        bms[2].Password = "RegularFtpSecret!";

        FfftpIniMigrator.ExportToIni(exportPath, bms, includePasswords: true, masterPassword: null, allowDefaultWeakMasterPassword: true);
        string exported = File.ReadAllText(exportPath, Encoding.UTF8).Replace("\r\n", "\n");

        // P1-02 (v1.1.17): Saved anonymous passwords MUST NEVER be written in plaintext as UserMail!
        Assert.DoesNotContain("UserMail=", exported);
        Assert.DoesNotContain("primary-anon@example.org", exported);
        Assert.DoesNotContain("distinct-anon@example.net", exported);
        Assert.DoesNotContain("RegularFtpSecret!", exported);

        int h0Idx = exported.IndexOf("[FFFTP\\Options\\Host0]", StringComparison.Ordinal);
        int h1Idx = exported.IndexOf("[FFFTP\\Options\\Host1]", StringComparison.Ordinal);
        int h2Idx = exported.IndexOf("[FFFTP\\Options\\Host2]", StringComparison.Ordinal);
        string h0Sec = exported[h0Idx..h1Idx];
        string h1Sec = exported[h1Idx..h2Idx];
        string h2Sec = exported[h2Idx..];

        // Host0 & Host1 (anonymous bookmarks with saved passwords): Anonymous=0 + per-host encrypted Password=0C...
        Assert.Contains("Anonymous=0", h0Sec);
        Assert.Contains("UserName=anonymous", h0Sec);
        Assert.Contains("Password=0C", h0Sec);
        Assert.Contains("Anonymous=0", h1Sec);
        Assert.Contains("UserName=anonymous", h1Sec);
        Assert.Contains("Password=0C", h1Sec);
        // Host2 (regular ftp user): Anonymous=0 and encrypted Password=0C...
        Assert.Contains("Anonymous=0", h2Sec);
        Assert.Contains("UserName=ftp", h2Sec);
        Assert.Contains("Password=0C", h2Sec);

        // Re-import exported INI -> ALL 3 bookmarks restore exact User & Password!
        var reimp = FfftpIniMigrator.ImportFromIni(exportPath, masterPassword: null);
        Assert.Equal(3, reimp.Bookmarks.Count);
        Assert.Equal("anonymous", reimp.Bookmarks[0].User);
        Assert.Equal("primary-anon@example.org", reimp.Bookmarks[0].Password);
        Assert.Equal("anonymous", reimp.Bookmarks[1].User);
        Assert.Equal("distinct-anon@example.net", reimp.Bookmarks[1].Password);
        Assert.Equal("ftp", reimp.Bookmarks[2].User);
        Assert.Equal("RegularFtpSecret!", reimp.Bookmarks[2].Password);
    }

    [Fact]
    public void FfftpIniMigrator_LegacyV1113WindowsPathCBackslash5CWork_PreservedWithAndWithoutGeneratorHeader()
    {
        // P2-03 (v1.1.16): v1.1.13 exported raw `C:\5C-work` MUST stay `C:\5C-work` (NEVER `C:\-work`!)
        // both when `Generator=FTPDX 1.1.13` is present AND when no Generator header exists.
        string legacyWithGen = Path.Combine(_tempRoot, "p203_v1116_legacy_gen_5c.ini");
        File.WriteAllText(
            legacyWithGen,
            "[FFFTP]\r\nVersion=5800\r\nGenerator=FTPDX 1.1.13\r\n" +
            "[FFFTP\\Options]\r\nSetNum=2\r\nHostCount=2\r\n" +
            "[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=Legacy5C\r\nHostAdrs=h0.example.jp\r\nUserName=u\r\nPassword=\r\nLocalDir=C:\\5C-work\r\nRemoteDir=/\r\nPort=21\r\n" +
            "NoEncryption=1\r\nFTPES=0\r\nFTPIS=0\r\nSFTP=0\r\nUseNoEncryption=1\r\nUseFTPES=0\r\nUseFTPIS=0\r\nUseSFTP=0\r\n" +
            "FTPDX_Encryption=PlainFtp\r\nFTPDX_AllowInvalidCert=0\r\nFTPDX_EnableFolderFilter=0\r\nFTPDX_FilterFolder=\r\nFTPDX_Workers=5\r\n" +
            "[FFFTP\\Options\\Host1]\r\nSet=0\r\nHostName=Legacy2026\r\nHostAdrs=h1.example.jp\r\nUserName=u\r\nPassword=\r\nLocalDir=C:\\2026\r\nRemoteDir=/\r\nPort=21\r\n" +
            "NoEncryption=1\r\nFTPES=0\r\nFTPIS=0\r\nSFTP=0\r\nUseNoEncryption=1\r\nUseFTPES=0\r\nUseFTPIS=0\r\nUseSFTP=0\r\n" +
            "FTPDX_Encryption=PlainFtp\r\nFTPDX_AllowInvalidCert=0\r\nFTPDX_EnableFolderFilter=0\r\nFTPDX_FilterFolder=\r\nFTPDX_Workers=5\r\n",
            new UTF8Encoding(false));

        var impGen = FfftpIniMigrator.ImportFromIni(legacyWithGen);
        Assert.Equal(2, impGen.Bookmarks.Count);
        Assert.Equal(@"C:\5C-work", impGen.Bookmarks[0].LocalDir);
        Assert.Equal(@"C:\2026", impGen.Bookmarks[1].LocalDir);

        // Even WITHOUT Generator header, raw `C:\5C-work` MUST stay `C:\5C-work` while official `C:\\5C-work` unescapes to `C:\5C-work`!
        string noGen = Path.Combine(_tempRoot, "p203_v1116_nogen_5c.ini");
        File.WriteAllText(
            noGen,
            "[FFFTP]\r\nVersion=5800\r\n" +
            "[FFFTP\\Options]\r\nSetNum=2\r\n" +
            "[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=Raw5C\r\nHostAdrs=h0.example.jp\r\nUserName=u\r\nLocalDir=C:\\5C-work\r\n" +
            "[FFFTP\\Options\\Host1]\r\nSet=0\r\nHostName=Escaped5C\r\nHostAdrs=h1.example.jp\r\nUserName=u\r\nLocalDir=C:\\\\5C-work\r\n",
            new UTF8Encoding(false));

        var impNoGen = FfftpIniMigrator.ImportFromIni(noGen);
        Assert.Equal(2, impNoGen.Bookmarks.Count);
        Assert.Equal(@"C:\5C-work", impNoGen.Bookmarks[0].LocalDir);
        Assert.Equal(@"C:\5C-work", impNoGen.Bookmarks[1].LocalDir);
    }

    [Fact]
    public void FfftpIniMigrator_EncryptedOptionsIni_AlwaysBlocksAtDetectionTimeToPreventPartialImportOrReplaceAll()
    {
        // P1-01 (v1.1.17): Official FFFTP v5.8 "Encrypt all settings" INI (EncryptedOptions / EncryptAll=1 / CredentialCheck1)
        // applies per-entry transformations to strings and integers. Until full official format decoding is implemented,
        // InspectIniFile MUST report IsEncryptedAllSettings=true with HostCount=0 AND ImportFromIni MUST throw NotSupportedException
        // so neither WinForms nor Avalonia can ever reach BookmarkManager.ImportAtomic (merge or ReplaceAll)!

        // Case 1: Official-like EncryptedOptions INI with 4 hosts whose fields are NOT direct 0C tokens (transformed strings/ints)
        string transformedPath = Path.Combine(_tempRoot, "p101_v1117_official_transformed_encryptedoptions.ini");
        File.WriteAllText(
            transformedPath,
            "[FFFTP]\r\n" +
            "Version=5800\r\n" +
            "EncryptAll=1\r\n" +
            "EncryptAllDetector=0C010E1B2835424F5C697683909DAAB7C4:E1541A5E7114F00AF07F0FE4969C24BD\r\n" +
            "CredentialCheck1=ABCDEF0123456789ABCDEF0123456789ABCDEF01\r\n" +
            "[FFFTP\\EncryptedOptions]\r\n" +
            "SetNum=4\r\n" +
            "[FFFTP\\EncryptedOptions\\Host0]\r\nSet=12345\r\nHostName=transformed_name_0\r\nHostAdrs=transformed_adrs_0\r\nUserName=transformed_u0\r\nPassword=transformed_p0\r\n" +
            "[FFFTP\\EncryptedOptions\\Host1]\r\nSet=12346\r\nHostName=transformed_name_1\r\nHostAdrs=transformed_adrs_1\r\n" +
            "[FFFTP\\EncryptedOptions\\Host2]\r\nSet=12347\r\nHostName=transformed_name_2\r\nHostAdrs=transformed_adrs_2\r\n" +
            "[FFFTP\\EncryptedOptions\\Host3]\r\nSet=12348\r\nHostName=transformed_name_3\r\nHostAdrs=transformed_adrs_3\r\n",
            new UTF8Encoding(false));

        var prevTransformed = FfftpIniMigrator.InspectIniFile(transformedPath);
        Assert.True(prevTransformed.IsEncryptedAllSettings);
        Assert.Equal(0, prevTransformed.HostCount);
        Assert.Throws<NotSupportedException>(() => FfftpIniMigrator.ImportFromIni(transformedPath, masterPassword: "FullEncMaster#58"));
        Assert.Throws<NotSupportedException>(() => FfftpIniMigrator.ImportFromIni(transformedPath, masterPassword: null));

        // Case 2: EncryptedOptions section WITHOUT EncryptAll=1 header -> STILL blocked!
        string secOnlyPath = Path.Combine(_tempRoot, "p101_v1117_encryptedoptions_no_flag.ini");
        File.WriteAllText(
            secOnlyPath,
            "[FFFTP]\r\nVersion=5800\r\n" +
            "[FFFTP\\EncryptedOptions\\Host0]\r\nSet=0\r\nHostName=EncSecHost\r\nHostAdrs=sec.example.jp\r\nUserName=u\r\n",
            new UTF8Encoding(false));

        var prevSec = FfftpIniMigrator.InspectIniFile(secOnlyPath);
        Assert.True(prevSec.IsEncryptedAllSettings);
        Assert.Equal(0, prevSec.HostCount);
        Assert.Throws<NotSupportedException>(() => FfftpIniMigrator.ImportFromIni(secOnlyPath));

        // Case 3: CredentialCheck1 present without EncryptedOptions section -> STILL blocked!
        string cc1Path = Path.Combine(_tempRoot, "p101_v1117_credentialcheck1_only.ini");
        File.WriteAllText(
            cc1Path,
            "[FFFTP]\r\nVersion=5800\r\nCredentialCheck1=0123456789ABCDEF0123456789ABCDEF01234567\r\n" +
            "[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=H0\r\nHostAdrs=h0.example.jp\r\n",
            new UTF8Encoding(false));

        var prevCc1 = FfftpIniMigrator.InspectIniFile(cc1Path);
        Assert.True(prevCc1.IsEncryptedAllSettings);
        Assert.Equal(0, prevCc1.HostCount);
        Assert.Throws<NotSupportedException>(() => FfftpIniMigrator.ImportFromIni(cc1Path));
    }

    [Fact]
    public void FfftpIniMigrator_ExportToIni_CustomMasterPassword_EncryptsAnonymousPasswordAndNeverEmitsPlaintextUserMail()
    {
        // P1-02 (v1.1.17): Exporting with "Include encrypted passwords" and a custom master password MUST encrypt
        // anonymous bookmarks' saved passwords in their per-host Password=0C... field (never plaintext UserMail=).
        string outEncPath = Path.Combine(_tempRoot, "p102_v1117_anon_encrypted_custom_master.ini");
        var anonWithPass = new FtpBookmark { Name = "AnonMail", Host = "anon.example.org", Port = 21, User = "anonymous", Encryption = EncryptionOption.PlainFtp };
        anonWithPass.Password = "secret-anon-email@example.org";
        var anonEmpty = new FtpBookmark { Name = "AnonEmpty", Host = "anon2.example.org", Port = 21, User = "anonymous", Encryption = EncryptionOption.PlainFtp };
        anonEmpty.Password = "";

        FfftpIniMigrator.ExportToIni(outEncPath, new[] { anonWithPass, anonEmpty }, includePasswords: true, masterPassword: "StrongExportKey#17");
        string encText = File.ReadAllText(outEncPath, Encoding.UTF8).Replace("\r\n", "\n");

        Assert.DoesNotContain("UserMail=", encText);
        Assert.DoesNotContain("secret-anon-email@example.org", encText);

        int h0 = encText.IndexOf("[FFFTP\\Options\\Host0]", StringComparison.Ordinal);
        int h1 = encText.IndexOf("[FFFTP\\Options\\Host1]", StringComparison.Ordinal);
        string h0Sec = encText[h0..h1];
        string h1Sec = encText[h1..];

        // Host0 (anonymous with password): Anonymous=0 + Password=0C... encrypted with StrongExportKey#17
        Assert.Contains("Anonymous=0", h0Sec);
        Assert.Contains("Password=0C", h0Sec);
        // Host1 (anonymous with empty password): Anonymous=1 + Password= (empty)
        Assert.Contains("Anonymous=1", h1Sec);
        Assert.Contains("Password=\n", h1Sec);

        // Wrong master MUST NOT decrypt Host0; right master MUST restore exact anonymous password!
        var wrong = FfftpIniMigrator.ImportFromIni(outEncPath, masterPassword: "WrongExportKey!");
        Assert.Equal(1, wrong.PasswordUndecryptedCount);
        Assert.Equal("", wrong.Bookmarks[0].Password);

        var ok = FfftpIniMigrator.ImportFromIni(outEncPath, masterPassword: "StrongExportKey#17");
        Assert.Equal(0, ok.PasswordUndecryptedCount);
        Assert.Equal(1, ok.PasswordDecryptedCount);
        Assert.Equal("anonymous", ok.Bookmarks[0].User);
        Assert.Equal("secret-anon-email@example.org", ok.Bookmarks[0].Password);
        Assert.Equal("anonymous", ok.Bookmarks[1].User);
        Assert.Equal("", ok.Bookmarks[1].Password);

        // Export with includePasswords: false -> NO passwords, NO UserMail, Anonymous=1 for both
        string outNoPassPath = Path.Combine(_tempRoot, "p102_v1117_anon_nopass.ini");
        FfftpIniMigrator.ExportToIni(outNoPassPath, new[] { anonWithPass, anonEmpty }, includePasswords: false);
        string noPassText = File.ReadAllText(outNoPassPath, Encoding.UTF8);
        Assert.DoesNotContain("UserMail=", noPassText);
        Assert.DoesNotContain("secret-anon-email@example.org", noPassText);
        Assert.DoesNotContain("Password=0C", noPassText);
    }
    [Fact]
    public void FfftpIniMigrator_AnonymousDefaultHostInheritance_HonorsExplicitHostUserOverride()
    {
        // P2-02 (v1.1.16): If DefaultHost has Anonymous=1, an anonymous child inherits anonymous + UserMail,
        // while a child explicitly specifying a non-anonymous UserName is treated as regular (non-anonymous).
        string iniPath = Path.Combine(_tempRoot, "p202_v1116_default_anon_override.ini");
        File.WriteAllText(
            iniPath,
            "[FFFTP]\r\nVersion=5800\r\n" +
            "[FFFTP\\Options]\r\nUserMail=shared-anon@example.org\r\nSetNum=2\r\n" +
            "[FFFTP\\Options\\DefaultHost]\r\nAnonymous=1\r\n" +
            "[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=InheritedAnon\r\nHostAdrs=a0.example.org\r\n" +
            "[FFFTP\\Options\\Host1]\r\nSet=0\r\nHostName=ExplicitUser\r\nHostAdrs=a1.example.jp\r\nUserName=deploy\r\n",
            new UTF8Encoding(false));

        var imp = FfftpIniMigrator.ImportFromIni(iniPath);
        Assert.Equal(2, imp.Bookmarks.Count);
        Assert.Equal("anonymous", imp.Bookmarks[0].User);
        Assert.Equal("shared-anon@example.org", imp.Bookmarks[0].Password);
        Assert.Equal("deploy", imp.Bookmarks[1].User);
        Assert.Equal("", imp.Bookmarks[1].Password);
    }

    [Fact]
    public void FfftpIniMigrator_OfficialCredentialCheck_GoldenVectorsAndBidirectionalExportImportVerification()
    {
        // P2-01 (v1.1.18): Official FFFTP v5.8 CredentialCheck algorithm:
        // SHA1(UTF8(masterPassword) || 0x00 || BigEndianUInt32(CredentialSalt)) encoded as 40 chars ('@' + nibble).
        Assert.Equal("ECHMB@JIGOO@M@DBHMKAJHBEKFAB@JIJAHKDLJH@", FfftpIniMigrator.ComputeOfficialCredentialCheck("DefaultPassword", 12345678u));
        Assert.Equal("GBHAEBGF@DHODJLGAMHOLBGIOBIOIGIBLAN@IMEL", FfftpIniMigrator.ComputeOfficialCredentialCheck("CustomMaster#2026", 987654321u));
        Assert.Equal("HNNIKEGEIJNMCBGCCJMCNDMMJKDAKOFMMFFCIDHG", FfftpIniMigrator.ComputeOfficialCredentialCheck("日本語マスター58", 2147483647u));
        Assert.Equal("DMNHLJGBKIONA@LLDLEJGCMKK@K@CN@IKNDOD@CD", FfftpIniMigrator.ComputeOfficialCredentialCheck("DefaultPassword", 0u));
        // Signed negative int32 salt ("-2147483647" == 0x80000001u) MUST parse identically to unsigned uint32!
        uint parsedNegSalt = FfftpIniMigrator.ParseCredentialSaltUInt32("-2147483647");
        Assert.Equal(0x80000001u, parsedNegSalt);
        Assert.Equal("AFFEENLNK@FNKNNN@JADIIBOHMGBIBDKHLHHNIOM", FfftpIniMigrator.ComputeOfficialCredentialCheck("CustomMaster#2026", parsedNegSalt));

        // 1) ExportToIni with custom master password MUST write CredentialSalt, CredentialCheck (40 '@'..'O' chars),
        //    EncryptAll=0, EncryptAllDetector, and EncryptAllChecksum under [FFFTP] root section!
        string customExportPath = Path.Combine(_tempRoot, "p201_v1118_custom_master_export.ini");
        var bm = new FtpBookmark { Name = "CustomMasterSite", Host = "cm.example.jp", Port = 21, User = "deploy", Encryption = EncryptionOption.ExplicitFtps };
        bm.Password = "DeploySecret#2026";

        FfftpIniMigrator.ExportToIni(customExportPath, new[] { bm }, includePasswords: true, masterPassword: "CustomMaster#2026");
        string exported = File.ReadAllText(customExportPath, Encoding.UTF8).Replace("\r\n", "\n");

        int ffftpIdx = exported.IndexOf("[FFFTP]", StringComparison.Ordinal);
        int optIdx = exported.IndexOf("[FFFTP\\Options]", StringComparison.Ordinal);
        string rootSec = exported[ffftpIdx..optIdx];

        string? saltLine = rootSec.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("CredentialSalt=", StringComparison.Ordinal));
        string? checkLine = rootSec.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("CredentialCheck=", StringComparison.Ordinal));
        Assert.NotNull(saltLine);
        Assert.NotNull(checkLine);
        Assert.Contains("EncryptAll=0", rootSec);
        Assert.Contains("EncryptAllDetector=0C", rootSec);
        Assert.Contains(@"EncryptAllChecksum=\00\00\00\00\00\00\00\00\00\00\00\00\00\00\00\00\00\00\00\00", rootSec);

        uint exportedSalt = FfftpIniMigrator.ParseCredentialSaltUInt32(saltLine!["CredentialSalt=".Length..]);
        string exportedCheck = checkLine!["CredentialCheck=".Length..];
        Assert.True(exportedSalt > 0);
        Assert.True(FfftpIniMigrator.IsOfficialCredentialCheckFormat(exportedCheck));

        // Official FFFTP startup check: DefaultPassword MUST NOT match exported custom-master CredentialCheck (triggers FFFTP master prompt!),
        // while CustomMaster#2026 MUST match exactly!
        Assert.False(FfftpIniMigrator.VerifyOfficialCredentialCheck(exportedCheck, FfftpIniMigrator.DefaultMasterPassword, exportedSalt));
        Assert.True(FfftpIniMigrator.VerifyOfficialCredentialCheck(exportedCheck, "CustomMaster#2026", exportedSalt));

        // 2) Re-import exported INI: wrong master (and DefaultPassword) MUST be rejected; right master MUST decrypt cleanly!
        var wrongDefault = FfftpIniMigrator.ImportFromIni(customExportPath, masterPassword: null);
        Assert.Equal(0, wrongDefault.PasswordDecryptedCount);
        Assert.Equal(1, wrongDefault.PasswordUndecryptedCount);
        Assert.Equal("", wrongDefault.Bookmarks[0].Password);

        var wrongOther = FfftpIniMigrator.ImportFromIni(customExportPath, masterPassword: "WrongMaster!");
        Assert.Equal(0, wrongOther.PasswordDecryptedCount);
        Assert.Equal(1, wrongOther.PasswordUndecryptedCount);

        var okReimp = FfftpIniMigrator.ImportFromIni(customExportPath, masterPassword: "CustomMaster#2026");
        Assert.Equal(1, okReimp.PasswordDecryptedCount);
        Assert.Equal(0, okReimp.PasswordUndecryptedCount);
        Assert.Equal("DeploySecret#2026", okReimp.Bookmarks[0].Password);
    }

    [Fact]
    public void FfftpIniMigrator_ImportWithCredentialCheckOnly_StrictlyEnforcesMasterPasswordAndSupportsEmptyRandomTail()
    {
        // P2-01 (v1.1.18): An official FFFTP INI containing CredentialSalt + CredentialCheck (WITHOUT EncryptAllDetector)
        // MUST reject wrong master passwords AND allow empty/short random-tail 0C passwords when CredentialCheck matches!
        const string passCustomJp = "0CF1F2F3F4F5F6F7F8F9FAFBFCFDFEFF00:F80C14C1E6B8A6B42144FF63B9CAEAE4781F1656B12A6DC783CD0F142F14D677"; // "日本語パスワード58" with MyMaster#2026
        const string emptyCustomRand = "0C66778899AABBCCDDEEFF001122334455:DB355C20E42499ABFED2CF107A2D1979"; // "" + random tail with MyMaster#2026
        string expectedCheck = FfftpIniMigrator.ComputeOfficialCredentialCheck("MyMaster#2026", 42424242u);

        string iniPath = Path.Combine(_tempRoot, "p201_v1118_credentialcheck_only.ini");
        File.WriteAllText(
            iniPath,
            "[FFFTP]\r\n" +
            "Version=2000\r\n" +
            "CredentialSalt=42424242\r\n" +
            $"CredentialCheck={expectedCheck}\r\n" +
            "EncryptAll=0\r\n" +
            "[FFFTP\\Options]\r\n" +
            "SetNum=2\r\n" +
            "[FFFTP\\Options\\Host0]\r\n" +
            "Set=0\r\nHostName=JpHost\r\nHostAdrs=jp.example.jp\r\nUserName=u0\r\n" +
            $"Password={passCustomJp}\r\n" +
            "[FFFTP\\Options\\Host1]\r\n" +
            "Set=0\r\nHostName=EmptyHost\r\nHostAdrs=empty.example.jp\r\nUserName=u1\r\n" +
            $"Password={emptyCustomRand}\r\n",
            new UTF8Encoding(false));

        // Wrong master password -> CredentialCheck mismatch -> BOTH hosts rejected!
        var bad = FfftpIniMigrator.ImportFromIni(iniPath, masterPassword: "WrongMaster!");
        Assert.Equal(0, bad.PasswordDecryptedCount);
        Assert.Equal(2, bad.PasswordUndecryptedCount);
        Assert.Equal("", bad.Bookmarks[0].Password);

        // Correct master password -> CredentialCheck verified -> BOTH Japanese and empty random-tail decrypt cleanly!
        var ok = FfftpIniMigrator.ImportFromIni(iniPath, masterPassword: "MyMaster#2026");
        Assert.Equal(2, ok.PasswordDecryptedCount);
        Assert.Equal(0, ok.PasswordUndecryptedCount);
        Assert.Equal("日本語パスワード58", ok.Bookmarks[0].Password);
        Assert.Equal("", ok.Bookmarks[1].Password);

        // Corrupted / malformed CredentialCheck MUST fail closed (NOT silently skipped)!
        string corruptPath = Path.Combine(_tempRoot, "p201_v1118_corrupt_credentialcheck.ini");
        File.WriteAllText(
            corruptPath,
            File.ReadAllText(iniPath, Encoding.UTF8).Replace(expectedCheck, "INVALID_NOT_40_CHAR_HASH"),
            new UTF8Encoding(false));
        var corruptRes = FfftpIniMigrator.ImportFromIni(corruptPath, masterPassword: "MyMaster#2026");
        Assert.Equal(0, corruptRes.PasswordDecryptedCount);
        Assert.Equal(2, corruptRes.PasswordUndecryptedCount);
    }

    [Fact]
    public void FfftpIniMigrator_OmittedCredentialSaltVsExplicitSaltZero_AreStrictlyDistinguishedAndBothRestoreCleanly()
    {
        // P2-01 (v1.1.19):
        // - Omitted CredentialSalt (null) MUST compute/verify unsalted CredentialCheck (NO 4-byte salt appended).
        // - Explicit CredentialSalt=0 (0u) MUST compute/verify 4-byte zero-salted CredentialCheck.
        // - They MUST NOT cross-match each other!
        Assert.Equal("INELLBA@CFAIK@D@GNANO@LMAKDKEAJFKME@LIOD", FfftpIniMigrator.ComputeOfficialCredentialCheck("DefaultPassword", credentialSalt: null, useUtf8: true, includeNulWhenUnsalted: true));
        Assert.Equal("@FNCBFJBDIMKCCCFENGHGNLHMLKGC@HCJONBKOEC", FfftpIniMigrator.ComputeOfficialCredentialCheck("DefaultPassword", credentialSalt: null, useUtf8: true, includeNulWhenUnsalted: false));
        Assert.Equal("DMNHLJGBKIONA@LLDLEJGCMKK@K@CN@IKNDOD@CD", FfftpIniMigrator.ComputeOfficialCredentialCheck("DefaultPassword", credentialSalt: 0u));

        Assert.True(FfftpIniMigrator.TryParseCredentialSalt(null, out uint? omittedSalt));
        Assert.Null(omittedSalt);
        Assert.True(FfftpIniMigrator.TryParseCredentialSalt("0", out uint? zeroSalt));
        Assert.Equal(0u, zeroSalt);
        Assert.False(FfftpIniMigrator.TryParseCredentialSalt("not_a_number", out _));

        // Cross-match MUST fail!
        Assert.False(FfftpIniMigrator.VerifyOfficialCredentialCheck("DMNHLJGBKIONA@LLDLEJGCMKK@K@CN@IKNDOD@CD", "DefaultPassword", credentialSalt: null));
        Assert.False(FfftpIniMigrator.VerifyOfficialCredentialCheck("INELLBA@CFAIK@D@GNANO@LMAKDKEAJFKME@LIOD", "DefaultPassword", credentialSalt: 0u));
        Assert.False(FfftpIniMigrator.VerifyOfficialCredentialCheck("@FNCBFJBDIMKCCCFENGHGNLHMLKGC@HCJONBKOEC", "DefaultPassword", credentialSalt: 0u));

        // End-to-end INI import tests for: (1) omitted salt with NUL unsalted hash, (2) omitted salt with no-NUL unsalted hash, (3) explicit CredentialSalt=0
        const string passCustomJp = "0CF1F2F3F4F5F6F7F8F9FAFBFCFDFEFF00:F80C14C1E6B8A6B42144FF63B9CAEAE4781F1656B12A6DC783CD0F142F14D677"; // "日本語パスワード58" with MyMaster#2026

        string[] unsaltedHashes =
        {
            "OCNCIHLBCEGF@GIAHLG@KN@KBLGKHEBALOHNK@@D", // SHA1("MyMaster#2026\0")
            "I@F@NIHGGJNMOFFIMOJHGJLCIHLIEEAGBCMFHEDH"  // SHA1("MyMaster#2026")
        };

        for (int i = 0; i < unsaltedHashes.Length; i++)
        {
            string omittedIni = Path.Combine(_tempRoot, $"p201_v1119_omitted_salt_{i}.ini");
            File.WriteAllText(
                omittedIni,
                "[FFFTP]\r\n" +
                "Version=2000\r\n" +
                $"CredentialCheck={unsaltedHashes[i]}\r\n" +
                "EncryptAll=0\r\n" +
                "[FFFTP\\Options]\r\nSetNum=1\r\n" +
                "[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=OmittedSaltHost\r\nHostAdrs=os.example.jp\r\nUserName=u\r\n" +
                $"Password={passCustomJp}\r\n",
                new UTF8Encoding(false));

            var ok = FfftpIniMigrator.ImportFromIni(omittedIni, masterPassword: "MyMaster#2026");
            Assert.Equal(1, ok.PasswordDecryptedCount);
            Assert.Equal(0, ok.PasswordUndecryptedCount);
            Assert.Equal("日本語パスワード58", ok.Bookmarks[0].Password);

            var bad = FfftpIniMigrator.ImportFromIni(omittedIni, masterPassword: "WrongMaster!");
            Assert.Equal(0, bad.PasswordDecryptedCount);
            Assert.Equal(1, bad.PasswordUndecryptedCount);
            Assert.Equal("", bad.Bookmarks[0].Password);
        }

        // Explicit CredentialSalt=0 with matching 0-salted hash succeeds; mismatched unsalted hash under CredentialSalt=0 fails!
        string explicitZeroIni = Path.Combine(_tempRoot, "p201_v1119_explicit_salt_zero.ini");
        File.WriteAllText(
            explicitZeroIni,
            "[FFFTP]\r\n" +
            "Version=2000\r\n" +
            "CredentialSalt=0\r\n" +
            "CredentialCheck=IGHGGOBHHKDOAMON@EEAENBOFM@BKCGIHAEMD@FI\r\n" +
            "EncryptAll=0\r\n" +
            "[FFFTP\\Options]\r\nSetNum=1\r\n" +
            "[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=ZeroSaltHost\r\nHostAdrs=zs.example.jp\r\nUserName=u\r\n" +
            $"Password={passCustomJp}\r\n",
            new UTF8Encoding(false));

        var okZero = FfftpIniMigrator.ImportFromIni(explicitZeroIni, masterPassword: "MyMaster#2026");
        Assert.Equal(1, okZero.PasswordDecryptedCount);
        Assert.Equal(0, okZero.PasswordUndecryptedCount);
        Assert.Equal("日本語パスワード58", okZero.Bookmarks[0].Password);

        // Explicit CredentialSalt=0 with an UNSALTED hash MUST be rejected (strict distinction)!
        string mismatchZeroIni = Path.Combine(_tempRoot, "p201_v1119_mismatch_salt_zero.ini");
        File.WriteAllText(
            mismatchZeroIni,
            File.ReadAllText(explicitZeroIni, Encoding.UTF8).Replace("IGHGGOBHHKDOAMON@EEAENBOFM@BKCGIHAEMD@FI", unsaltedHashes[0]),
            new UTF8Encoding(false));
        var badMismatch = FfftpIniMigrator.ImportFromIni(mismatchZeroIni, masterPassword: "MyMaster#2026");
        Assert.Equal(0, badMismatch.PasswordDecryptedCount);
        Assert.Equal(1, badMismatch.PasswordUndecryptedCount);
    }

    [Fact]
    public void FfftpIniMigrator_ExportToIni_RejectsLeadingTrailingAsciiSpacesAndOver128Utf8ByteMasterPasswords()
    {
        // P2-02 (v1.1.19): FFFTP v5.8 standard UI trims leading/trailing ASCII spaces and caps internal UTF-8 key at 128 bytes.
        // ExportToIni(includePasswords: true) MUST accept 128 UTF-8 bytes & internal spaces, and reject edge spaces or 129+ UTF-8 bytes!
        var bm = new FtpBookmark { Name = "ExportCheck", Host = "ec.example.jp", Port = 21, User = "u", Encryption = EncryptionOption.ExplicitFtps };
        bm.Password = "HostPass#19";

        string jp128Bytes = new string('あ', 42) + "ab"; // 42 * 3 + 2 = 128 UTF-8 bytes (VALID)
        string jp129Bytes = new string('あ', 43);        // 43 * 3 = 129 UTF-8 bytes (INVALID)
        string ascii128 = new string('A', 128);
        string ascii129 = new string('A', 129);
        string internalSpace = "My Master Pass";

        Assert.Equal(FfftpIniMigrator.ExportMasterPasswordValidationError.None, FfftpIniMigrator.ValidateExportMasterPassword(jp128Bytes));
        Assert.Equal(FfftpIniMigrator.ExportMasterPasswordValidationError.None, FfftpIniMigrator.ValidateExportMasterPassword(ascii128));
        Assert.Equal(FfftpIniMigrator.ExportMasterPasswordValidationError.None, FfftpIniMigrator.ValidateExportMasterPassword(internalSpace));
        Assert.Equal(FfftpIniMigrator.ExportMasterPasswordValidationError.ExceedsMaxUtf8Bytes, FfftpIniMigrator.ValidateExportMasterPassword(jp129Bytes));
        Assert.Equal(FfftpIniMigrator.ExportMasterPasswordValidationError.ExceedsMaxUtf8Bytes, FfftpIniMigrator.ValidateExportMasterPassword(ascii129));
        Assert.Equal(FfftpIniMigrator.ExportMasterPasswordValidationError.LeadingOrTrailingAsciiSpace, FfftpIniMigrator.ValidateExportMasterPassword(" LeadingSpace"));
        Assert.Equal(FfftpIniMigrator.ExportMasterPasswordValidationError.LeadingOrTrailingAsciiSpace, FfftpIniMigrator.ValidateExportMasterPassword("TrailingSpace "));
        Assert.Equal(FfftpIniMigrator.ExportMasterPasswordValidationError.LeadingOrTrailingAsciiSpace, FfftpIniMigrator.ValidateExportMasterPassword(" BothSides "));

        // Reject 129-byte Japanese, 129-byte ASCII, leading space, trailing space
        string rejectPath = Path.Combine(_tempRoot, "p202_v1119_should_not_exist.ini");
        Assert.Throws<ArgumentException>(() => FfftpIniMigrator.ExportToIni(rejectPath, new[] { bm }, includePasswords: true, masterPassword: jp129Bytes));
        Assert.Throws<ArgumentException>(() => FfftpIniMigrator.ExportToIni(rejectPath, new[] { bm }, includePasswords: true, masterPassword: ascii129));
        Assert.Throws<ArgumentException>(() => FfftpIniMigrator.ExportToIni(rejectPath, new[] { bm }, includePasswords: true, masterPassword: " LeadingSpace"));
        Assert.Throws<ArgumentException>(() => FfftpIniMigrator.ExportToIni(rejectPath, new[] { bm }, includePasswords: true, masterPassword: "TrailingSpace "));
        Assert.False(File.Exists(rejectPath));

        // Accept exact 128-byte Japanese master and internal space master, and verify round-trip!
        string ok128Path = Path.Combine(_tempRoot, "p202_v1119_ok_128bytes.ini");
        FfftpIniMigrator.ExportToIni(ok128Path, new[] { bm }, includePasswords: true, masterPassword: jp128Bytes);
        var reimp128 = FfftpIniMigrator.ImportFromIni(ok128Path, masterPassword: jp128Bytes);
        Assert.Equal(1, reimp128.PasswordDecryptedCount);
        Assert.Equal("HostPass#19", reimp128.Bookmarks[0].Password);

        string okSpacePath = Path.Combine(_tempRoot, "p202_v1119_ok_internal_space.ini");
        FfftpIniMigrator.ExportToIni(okSpacePath, new[] { bm }, includePasswords: true, masterPassword: internalSpace);
        var reimpSpace = FfftpIniMigrator.ImportFromIni(okSpacePath, masterPassword: internalSpace);
        Assert.Equal(1, reimpSpace.PasswordDecryptedCount);
        Assert.Equal("HostPass#19", reimpSpace.Bookmarks[0].Password);
    }

    [Fact]
    public void FfftpIniMigrator_ExportToIni_WhenIncludePasswordsFalse_IgnoresSuppliedCustomMasterAndUsesDefaultKeyHeader()
    {
        // P2-03 (v1.1.19): Even if a caller passes a non-empty (or even edge-space/overlong) masterPassword
        // while includePasswords=false, ExportToIni MUST ignore it and emit CredentialCheck + EncryptAllDetector
        // computed with FFFTP's default key ("DefaultPassword") so FFFTP opens the shared INI without prompting!
        var bm = new FtpBookmark { Name = "SharedSite", Host = "shared.example.jp", Port = 21, User = "deploy", Encryption = EncryptionOption.ExplicitFtps };
        bm.Password = "MustNotBeExported!";

        string sharedPath = Path.Combine(_tempRoot, "p203_v1119_nopass_ignores_stale_master.ini");
        FfftpIniMigrator.ExportToIni(
            sharedPath,
            new[] { bm },
            includePasswords: false,
            masterPassword: " StaleCustomMasterPasswordThatShouldBeIgnored! ");

        string text = File.ReadAllText(sharedPath, Encoding.UTF8).Replace("\r\n", "\n");
        Assert.DoesNotContain("MustNotBeExported!", text);
        Assert.Contains("Password=\n", text);

        int ffftpIdx = text.IndexOf("[FFFTP]", StringComparison.Ordinal);
        int optIdx = text.IndexOf("[FFFTP\\Options]", StringComparison.Ordinal);
        string rootSec = text[ffftpIdx..optIdx];

        string? saltLine = rootSec.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("CredentialSalt=", StringComparison.Ordinal));
        string? checkLine = rootSec.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("CredentialCheck=", StringComparison.Ordinal));
        string? detLine = rootSec.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("EncryptAllDetector=0C", StringComparison.Ordinal));
        Assert.NotNull(saltLine);
        Assert.NotNull(checkLine);
        Assert.NotNull(detLine);

        uint salt = FfftpIniMigrator.ParseCredentialSaltUInt32(saltLine!["CredentialSalt=".Length..]);
        string check = checkLine!["CredentialCheck=".Length..];
        string det = detLine!["EncryptAllDetector=".Length..];

        // MUST match FFFTP's DefaultPassword (NOT the stale custom master)!
        Assert.True(FfftpIniMigrator.VerifyOfficialCredentialCheck(check, FfftpIniMigrator.DefaultMasterPassword, salt));
        Assert.False(FfftpIniMigrator.VerifyOfficialCredentialCheck(check, " StaleCustomMasterPasswordThatShouldBeIgnored! ", salt));
        Assert.True(FfftpIniMigrator.TryDecryptPassword(det, FfftpIniMigrator.DefaultMasterPassword, out string decDet));
        Assert.Equal("0", decDet);

        var reimp = FfftpIniMigrator.ImportFromIni(sharedPath, masterPassword: null);
        Assert.Single(reimp.Bookmarks);
        Assert.Equal(0, reimp.PasswordUndecryptedCount);
        Assert.Equal("", reimp.Bookmarks[0].Password);
    }

    [Fact]
    public void FfftpIniMigrator_ExportToIni_ManualDefaultPasswordInput_RequiresExplicitWeakCompatConsent()
    {
        // P2-01 (v1.1.20): Typing FFFTP's publicly known fixed key ("DefaultPassword") manually MUST require
        // allowDefaultWeakMasterPassword: true just like leaving masterPassword empty, while password-excluded
        // shared INI export still succeeds under the default header key.
        Assert.True(FfftpIniMigrator.IsDefaultWeakMasterPassword(null));
        Assert.True(FfftpIniMigrator.IsDefaultWeakMasterPassword(""));
        Assert.True(FfftpIniMigrator.IsDefaultWeakMasterPassword("DefaultPassword"));
        Assert.False(FfftpIniMigrator.IsDefaultWeakMasterPassword("defaultpassword"));
        Assert.False(FfftpIniMigrator.IsDefaultWeakMasterPassword("CustomMaster#20"));

        var bm = new FtpBookmark { Name = "DefaultKeyGuard", Host = "dk.example.jp", Port = 21, User = "u", Encryption = EncryptionOption.ExplicitFtps };
        bm.Password = "SensitiveConnPass#20";

        // 1) Manual "DefaultPassword" WITHOUT explicit consent -> MUST throw & NOT create file!
        string blockedPath = Path.Combine(_tempRoot, "p201_v1120_manual_default_blocked.ini");
        Assert.Throws<InvalidOperationException>(() =>
            FfftpIniMigrator.ExportToIni(
                blockedPath,
                new[] { bm },
                includePasswords: true,
                masterPassword: FfftpIniMigrator.DefaultMasterPassword,
                allowDefaultWeakMasterPassword: false));
        Assert.False(File.Exists(blockedPath));

        // 2) Manual "DefaultPassword" WITH explicit consent -> succeeds & round-trips cleanly!
        string allowedPath = Path.Combine(_tempRoot, "p201_v1120_manual_default_allowed.ini");
        var exp = FfftpIniMigrator.ExportToIni(
            allowedPath,
            new[] { bm },
            includePasswords: true,
            masterPassword: FfftpIniMigrator.DefaultMasterPassword,
            allowDefaultWeakMasterPassword: true);
        Assert.Equal(1, exp.ExportedCount);

        var reimp = FfftpIniMigrator.ImportFromIni(allowedPath, masterPassword: null);
        Assert.Equal(1, reimp.PasswordDecryptedCount);
        Assert.Equal("SensitiveConnPass#20", reimp.Bookmarks[0].Password);

        // 3) Password-excluded shared INI with manual "DefaultPassword" & allowDefaultWeakMasterPassword=false -> STILL succeeds!
        string sharedPath = Path.Combine(_tempRoot, "p201_v1120_shared_nopass_default.ini");
        FfftpIniMigrator.ExportToIni(
            sharedPath,
            new[] { bm },
            includePasswords: false,
            masterPassword: FfftpIniMigrator.DefaultMasterPassword,
            allowDefaultWeakMasterPassword: false);
        Assert.True(File.Exists(sharedPath));
        string sharedText = File.ReadAllText(sharedPath, Encoding.UTF8);
        Assert.DoesNotContain("SensitiveConnPass#20", sharedText);
    }

    [Fact]
    public void FfftpIniMigrator_VerifiedOfficialIni_PreservesZwjEmojiAndZwnjConnectionPasswords_WhileKeepingUnverifiedStrict()
    {
        // P2-02 (v1.1.20):
        // 1) Connection passwords containing ZWJ (U+200D, e.g. combined emoji 👨‍👩‍👧‍👦 / 👩‍💻) and ZWNJ (U+200C)
        //    MUST round-trip cleanly through ExportToIni -> ImportFromIni when verified by official header!
        // 2) Wrong master password MUST still reject all hosts.
        // 3) Unverified standalone TryDecryptPassword (no header verification) MUST keep strict behavior (U+200D/U+200C NOT relaxed)
        //    and control characters MUST remain rejected even under verified headers!
        const string pwZwjFamily = "Pass_\U0001F468\u200D\U0001F469\u200D\U0001F467\u200D\U0001F466_2026";
        const string pwZwjDev = "\U0001F469\u200D\U0001F4BB!secret";
        const string pwZwnj = "key\u200Cword_2026";

        var bms = new List<FtpBookmark>
        {
            new() { Name = "ZwjFamily", Host = "f1.example.jp", Port = 21, User = "u1", Encryption = EncryptionOption.ExplicitFtps },
            new() { Name = "ZwjDev", Host = "f2.example.jp", Port = 21, User = "u2", Encryption = EncryptionOption.ExplicitFtps },
            new() { Name = "ZwnjHost", Host = "f3.example.jp", Port = 21, User = "u3", Encryption = EncryptionOption.ExplicitFtps }
        };
        bms[0].Password = pwZwjFamily;
        bms[1].Password = pwZwjDev;
        bms[2].Password = pwZwnj;

        string outPath = Path.Combine(_tempRoot, "p202_v1120_zwj_zwnj_roundtrip.ini");
        FfftpIniMigrator.ExportToIni(outPath, bms, includePasswords: true, masterPassword: "EmojiMaster#2026");

        // Correct master -> ALL 3 passwords decrypt cleanly with exact ZWJ / ZWNJ preserved!
        var ok = FfftpIniMigrator.ImportFromIni(outPath, masterPassword: "EmojiMaster#2026");
        Assert.Equal(3, ok.Bookmarks.Count);
        Assert.Equal(3, ok.PasswordDecryptedCount);
        Assert.Equal(0, ok.PasswordUndecryptedCount);
        Assert.Equal(pwZwjFamily, ok.Bookmarks[0].Password);
        Assert.Equal(pwZwjDev, ok.Bookmarks[1].Password);
        Assert.Equal(pwZwnj, ok.Bookmarks[2].Password);

        // Wrong master -> ALL 3 rejected!
        var bad = FfftpIniMigrator.ImportFromIni(outPath, masterPassword: "WrongEmojiMaster!");
        Assert.Equal(0, bad.PasswordDecryptedCount);
        Assert.Equal(3, bad.PasswordUndecryptedCount);
        Assert.All(bad.Bookmarks, b => Assert.Equal("", b.Password));

        // Unverified standalone TryDecryptPassword MUST keep strict filter (rejects U+200D/U+200C without header verification)
        string rawZwjToken = FfftpIniMigrator.EncryptPasswordAes0C(pwZwjDev, "EmojiMaster#2026");
        Assert.False(FfftpIniMigrator.TryDecryptPassword(rawZwjToken, "EmojiMaster#2026", out _));

        // Control characters (e.g. \x07 BEL) MUST remain rejected even inside a verified official INI!
        string ctrlIniPath = Path.Combine(_tempRoot, "p202_v1120_ctrl_char_rejected.ini");
        string ctrlToken = FfftpIniMigrator.EncryptPasswordAes0C("bad\u0007pass", "EmojiMaster#2026");
        string ctrlCheck = FfftpIniMigrator.ComputeOfficialCredentialCheck("EmojiMaster#2026", 123456u);
        File.WriteAllText(
            ctrlIniPath,
            "[FFFTP]\r\nVersion=5800\r\nCredentialSalt=123456\r\n" +
            $"CredentialCheck={ctrlCheck}\r\nEncryptAll=0\r\n" +
            "[FFFTP\\Options]\r\nSetNum=1\r\n" +
            "[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=CtrlHost\r\nHostAdrs=ctrl.example.jp\r\nUserName=u\r\n" +
            $"Password={ctrlToken}\r\n",
            new UTF8Encoding(false));
        var ctrlRes = FfftpIniMigrator.ImportFromIni(ctrlIniPath, masterPassword: "EmojiMaster#2026");
        Assert.Equal(0, ctrlRes.PasswordDecryptedCount);
        Assert.Equal(1, ctrlRes.PasswordUndecryptedCount);
        Assert.Equal("", ctrlRes.Bookmarks[0].Password);
    }

    [Fact]
    public void FfftpIniMigrator_VerifiedOfficialIni_PreservesKeycapEmojiEnclosingMarksAndUnicodeTagSequences_WhileRejectingControlCharsAndUnverified()
    {
        // P2-01 (v1.1.21):
        // 1) Under a header-verified official INI, connection passwords containing EnclosingMark (U+20E3 keycap emojis 1️⃣/#️⃣,
        //    U+20DD combining enclosing circle), ZWJ/ZWNJ (U+200D/U+200C), and Unicode tag flag sequences (🏴󠁧󠁢󠁥󠁮󠁧󠁿)
        //    MUST all round-trip cleanly with exact fidelity.
        // 2) Wrong master password MUST reject all hosts (0 decrypted).
        // 3) Unverified standalone TryDecryptPassword MUST still keep strict Unicode category filtering (rejects U+20E3 / U+20DD).
        // 4) Both C0 (\u0007) and C1 (\u0085) control characters MUST remain rejected even under verified headers!
        const string pwKeycap1 = "Pass_1\uFE0F\u20E3_ok";
        const string pwKeycapHash = "#\uFE0F\u20E3_secret";
        const string pwEnclosingCircle = "A\u20DD_circle";
        const string pwZwj = "\U0001F468\u200D\U0001F469\u200D\U0001F467\u200D\U0001F466";
        const string pwZwnj = "key\u200Cword";
        const string pwTagFlag = "flag_\U0001F3F4\U000E0067\U000E0062\U000E0065\U000E006E\U000E0067\U000E007F_end";

        var bms = new List<FtpBookmark>
        {
            new() { Name = "Keycap1", Host = "k1.example.jp", Port = 21, User = "u1", Encryption = EncryptionOption.ExplicitFtps },
            new() { Name = "KeycapHash", Host = "k2.example.jp", Port = 21, User = "u2", Encryption = EncryptionOption.ExplicitFtps },
            new() { Name = "EnclosingCircle", Host = "k3.example.jp", Port = 21, User = "u3", Encryption = EncryptionOption.ExplicitFtps },
            new() { Name = "ZwjHost", Host = "k4.example.jp", Port = 21, User = "u4", Encryption = EncryptionOption.ExplicitFtps },
            new() { Name = "ZwnjHost", Host = "k5.example.jp", Port = 21, User = "u5", Encryption = EncryptionOption.ExplicitFtps },
            new() { Name = "TagFlagHost", Host = "k6.example.jp", Port = 21, User = "u6", Encryption = EncryptionOption.ExplicitFtps }
        };
        bms[0].Password = pwKeycap1;
        bms[1].Password = pwKeycapHash;
        bms[2].Password = pwEnclosingCircle;
        bms[3].Password = pwZwj;
        bms[4].Password = pwZwnj;
        bms[5].Password = pwTagFlag;

        string outPath = Path.Combine(_tempRoot, "p201_v1121_keycap_enclosing_roundtrip.ini");
        FfftpIniMigrator.ExportToIni(outPath, bms, includePasswords: true, masterPassword: "KeycapMaster#2026");

        var ok = FfftpIniMigrator.ImportFromIni(outPath, masterPassword: "KeycapMaster#2026");
        Assert.Equal(6, ok.Bookmarks.Count);
        Assert.Equal(6, ok.PasswordDecryptedCount);
        Assert.Equal(0, ok.PasswordUndecryptedCount);
        Assert.Equal(pwKeycap1, ok.Bookmarks[0].Password);
        Assert.Equal(pwKeycapHash, ok.Bookmarks[1].Password);
        Assert.Equal(pwEnclosingCircle, ok.Bookmarks[2].Password);
        Assert.Equal(pwZwj, ok.Bookmarks[3].Password);
        Assert.Equal(pwZwnj, ok.Bookmarks[4].Password);
        Assert.Equal(pwTagFlag, ok.Bookmarks[5].Password);

        // Wrong master -> ALL 6 rejected!
        var bad = FfftpIniMigrator.ImportFromIni(outPath, masterPassword: "WrongKeycapMaster!");
        Assert.Equal(0, bad.PasswordDecryptedCount);
        Assert.Equal(6, bad.PasswordUndecryptedCount);
        Assert.All(bad.Bookmarks, b => Assert.Equal("", b.Password));

        // Unverified standalone TryDecryptPassword MUST still reject EnclosingMark (U+20E3 / U+20DD)
        string rawKeycapToken = FfftpIniMigrator.EncryptPasswordAes0C(pwKeycap1, "KeycapMaster#2026");
        string rawCircleToken = FfftpIniMigrator.EncryptPasswordAes0C(pwEnclosingCircle, "KeycapMaster#2026");
        Assert.False(FfftpIniMigrator.TryDecryptPassword(rawKeycapToken, "KeycapMaster#2026", out _));
        Assert.False(FfftpIniMigrator.TryDecryptPassword(rawCircleToken, "KeycapMaster#2026", out _));

        // C1 control character (U+0085 NEL) MUST remain rejected even inside a verified official INI!
        string c1IniPath = Path.Combine(_tempRoot, "p201_v1121_c1_ctrl_rejected.ini");
        string c1Token = FfftpIniMigrator.EncryptPasswordAes0C("bad\u0085pass", "KeycapMaster#2026");
        string c1Check = FfftpIniMigrator.ComputeOfficialCredentialCheck("KeycapMaster#2026", 654321u);
        File.WriteAllText(
            c1IniPath,
            "[FFFTP]\r\nVersion=5800\r\nCredentialSalt=654321\r\n" +
            $"CredentialCheck={c1Check}\r\nEncryptAll=0\r\n" +
            "[FFFTP\\Options]\r\nSetNum=1\r\n" +
            "[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=C1CtrlHost\r\nHostAdrs=c1.example.jp\r\nUserName=u\r\n" +
            $"Password={c1Token}\r\n",
            new UTF8Encoding(false));
        var c1Res = FfftpIniMigrator.ImportFromIni(c1IniPath, masterPassword: "KeycapMaster#2026");
        Assert.Equal(0, c1Res.PasswordDecryptedCount);
        Assert.Equal(1, c1Res.PasswordUndecryptedCount);
        Assert.Equal("", c1Res.Bookmarks[0].Password);
    }

    [Fact]
    public void FfftpIniMigrator_CorruptedOrTruncatedEncryptedPasswordField_TreatedAsUndecryptedAndPreservesExistingBookmarkPasswordInMergeAndReplaceAll()
    {
        // P2-01 (v1.1.22):
        // When an exported FTPDX/FFFTP INI has a truncated or corrupted Password= field:
        // 1) InspectIniFile reports EncryptedPasswordCount=1.
        // 2) ImportFromIni reports PasswordDecryptedCount=0, PasswordUndecryptedCount=1, UndecryptedHostNames=[name],
        //    and sets the imported bookmark's Password to "" (NEVER the broken 0C... string!).
        // 3) BookmarkManager.ImportAtomic preserves the existing saved password on matching connection identity
        //    in BOTH Merge (replaceAll: false) AND ReplaceAll (replaceAll: true) modes!
        string bmDir = Path.Combine(_tempRoot, "p201_v1122_corrupt_pw_protect");
        Directory.CreateDirectory(bmDir);
        string? prevDir = BookmarkManager.DirectoryOverride;
        BookmarkManager.DirectoryOverride = bmDir;
        try
        {
            var existing = new FtpBookmark
            {
                Name = "ProdServer",
                Host = "prod.example.jp",
                Port = 21,
                User = "deploy",
                Encryption = EncryptionOption.ExplicitFtps,
                InitialRemoteDir = "/var/www"
            };
            existing.Password = "RealProdSecret#2026!";
            BookmarkManager.Save(new List<FtpBookmark> { existing });

            // Export a valid FTPDX INI with a custom master password
            string validIniPath = Path.Combine(_tempRoot, "p201_v1122_valid.ini");
            FfftpIniMigrator.ExportToIni(validIniPath, new[] { existing }, includePasswords: true, masterPassword: "BackupMaster#22");
            string validText = File.ReadAllText(validIniPath, Encoding.UTF8);

            string? origPwLine = validText.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("Password=0C", StringComparison.Ordinal));
            Assert.NotNull(origPwLine);
            string origToken = origPwLine!["Password=".Length..];
            int colonIdx = origToken.IndexOf(':');
            Assert.True(colonIdx > 20);

            // Test multiple corruption/truncation variants in an FTPDX-exported INI:
            // (a) truncated ciphertext after colon, (b) missing ciphertext after colon,
            // (c) truncated IV before colon, (d) severely truncated "0C", (e) arbitrary garbage in encrypted-doc
            string[] corruptTokens =
            {
                origToken[..(colonIdx + 9)],  // truncated ciphertext (e.g. 0C<IV>:AABBCCDD)
                origToken[..(colonIdx + 1)],  // missing ciphertext (0C<IV>:)
                origToken[..18],              // truncated IV before colon (0C<16 hex>)
                "0C",                         // truncated right after prefix
                "corrupted_non_0c_value"      // arbitrary corruption inside FTPDX INI
            };

            foreach (string badToken in corruptTokens)
            {
                // Re-seed existing bookmark with its real saved password before each mode check
                BookmarkManager.Save(new List<FtpBookmark> { existing });

                string corruptIniPath = Path.Combine(_tempRoot, $"p201_v1122_corrupt_{Guid.NewGuid():N}.ini");
                File.WriteAllText(corruptIniPath, validText.Replace(origPwLine!, $"Password={badToken}"), new UTF8Encoding(false));

                var preview = FfftpIniMigrator.InspectIniFile(corruptIniPath);
                Assert.Equal(1, preview.HostCount);
                Assert.Equal(1, preview.EncryptedPasswordCount);

                var res = FfftpIniMigrator.ImportFromIni(corruptIniPath, masterPassword: "BackupMaster#22");
                Assert.Single(res.Bookmarks);
                Assert.Equal(0, res.PasswordDecryptedCount);
                Assert.Equal(1, res.PasswordUndecryptedCount);
                Assert.Contains("ProdServer", res.UndecryptedHostNames);
                Assert.Equal("", res.Bookmarks[0].Password);

                // Merge (replaceAll: false) MUST preserve existing saved password!
                var (afterMerge, _, _) = BookmarkManager.ImportAtomic(res.Bookmarks, replaceAll: false, res.UndecryptedHostNames);
                Assert.Single(afterMerge);
                Assert.Equal("RealProdSecret#2026!", afterMerge[0].Password);
                Assert.Equal("RealProdSecret#2026!", BookmarkManager.Load()[0].Password);

                // ReplaceAll (replaceAll: true) MUST ALSO preserve existing saved password!
                var (afterReplace, _, _) = BookmarkManager.ImportAtomic(res.Bookmarks, replaceAll: true, res.UndecryptedHostNames);
                Assert.Single(afterReplace);
                Assert.Equal("RealProdSecret#2026!", afterReplace[0].Password);
                Assert.Equal("RealProdSecret#2026!", BookmarkManager.Load()[0].Password);
            }
        }
        finally
        {
            BookmarkManager.DirectoryOverride = prevDir;
        }
    }

    [Fact]
    public void FfftpIniMigrator_GenericIni_StillImportsPlaintextPasswords_WhileRejectingTruncatedEncryptedTokens()
    {
        // P2-01 (v1.1.22):
        // 1) Generic INI without FFFTP/FTPDX crypto headers MUST still support plaintext passwords (including "0Apple" & "MyPlainPass123").
        // 2) Truncated/corrupted 0C/0A:/0B: tokens in a generic INI (and standalone TryDecryptPassword) MUST still be rejected as undecrypted!
        Assert.False(FfftpIniMigrator.LooksLikeCorruptedEncryptedPassword("0Apple"));
        Assert.False(FfftpIniMigrator.LooksLikeCorruptedEncryptedPassword("MyPlainPass123"));
        Assert.False(FfftpIniMigrator.LooksLikeCorruptedEncryptedPassword("0C_my_pass"));
        Assert.True(FfftpIniMigrator.LooksLikeCorruptedEncryptedPassword("0C0123456789ABCDEF0123456789ABCDEF:E61F"));
        Assert.True(FfftpIniMigrator.LooksLikeCorruptedEncryptedPassword("0C0123456789ABCDEF0123456789ABCDEF:"));
        Assert.False(FfftpIniMigrator.LooksLikeCorruptedEncryptedPassword("0C0123456789ABCD"));
        Assert.False(FfftpIniMigrator.LooksLikeCorruptedEncryptedPassword("0C0123456789ABCDEF"));
        Assert.True(FfftpIniMigrator.LooksLikeCorruptedEncryptedPassword("0C:1234"));
        Assert.True(FfftpIniMigrator.LooksLikeCorruptedEncryptedPassword("0A:123"));
        Assert.True(FfftpIniMigrator.LooksLikeCorruptedEncryptedPassword("0B:123"));

        Assert.False(FfftpIniMigrator.TryDecryptPassword("0C0123456789ABCDEF0123456789ABCDEF:E61F", "DefaultPassword", out string failOut));
        Assert.Equal("", failOut);
        Assert.True(FfftpIniMigrator.TryDecryptPassword("0Apple", "DefaultPassword", out string appleOut));
        Assert.Equal("0Apple", appleOut);

        string genericIni = Path.Combine(_tempRoot, "p201_v1122_generic_mixed.ini");
        File.WriteAllText(
            genericIni,
            "[Host0]\r\nHostName=PlainSite\r\nHostAdrs=plain.example.jp\r\nUserName=u0\r\nPassword=MyPlainPass123\r\n" +
            "[Host1]\r\nHostName=ZeroAppleSite\r\nHostAdrs=apple.example.jp\r\nUserName=u1\r\nPassword=0Apple\r\n" +
            "[Host2]\r\nHostName=Truncated0CSite\r\nHostAdrs=trunc.example.jp\r\nUserName=u2\r\nPassword=0C0123456789ABCDEF0123456789ABCDEF:E61F\r\n",
            new UTF8Encoding(false));

        var preview = FfftpIniMigrator.InspectIniFile(genericIni);
        Assert.Equal(3, preview.HostCount);
        Assert.Equal(1, preview.EncryptedPasswordCount);

        var res = FfftpIniMigrator.ImportFromIni(genericIni);
        Assert.Equal(3, res.Bookmarks.Count);
        Assert.Equal(0, res.PasswordDecryptedCount);
        Assert.Equal(1, res.PasswordUndecryptedCount);
        Assert.Contains("Truncated0CSite", res.UndecryptedHostNames);
        Assert.Equal("MyPlainPass123", res.Bookmarks[0].Password);
        Assert.Equal("0Apple", res.Bookmarks[1].Password);
        Assert.Equal("", res.Bookmarks[2].Password);
    }

    [Fact]
    public void FfftpIniMigrator_TruncatedIniMidFile_AbortsBeforeImportAndNeverErasesExistingBookmarksOrPasswords()
    {
        // P2-01 (v1.1.23):
        // 1) A 2-host FTPDX backup truncated right before Host0's Password value (or after Host0 before Host1)
        //    MUST throw InvalidDataException in BOTH InspectIniFile and ImportFromIni, so neither Merge nor ReplaceAll can run!
        // 2) A 1-host FTPDX backup truncated right at `Password=` (where declared count == parsed count == 1,
        //    but mandatory host keys after Password are missing) MUST ALSO throw InvalidDataException!
        // 3) An official FFFTP INI with SetNum=2 truncated to 1 host MUST ALSO throw InvalidDataException!
        string bmDir = Path.Combine(_tempRoot, "p201_v1123_truncated_ini_guard");
        Directory.CreateDirectory(bmDir);
        string? prevDir = BookmarkManager.DirectoryOverride;
        BookmarkManager.DirectoryOverride = bmDir;
        try
        {
            var host0 = new FtpBookmark { Name = "HostZero", Host = "h0.example.jp", Port = 21, User = "u0", Encryption = EncryptionOption.ExplicitFtps, InitialRemoteDir = "/h0" };
            host0.Password = "SecretHost0#2026";
            var host1 = new FtpBookmark { Name = "HostOne", Host = "h1.example.jp", Port = 21, User = "u1", Encryption = EncryptionOption.ExplicitFtps, InitialRemoteDir = "/h1" };
            host1.Password = "SecretHost1#2026";
            BookmarkManager.Save(new List<FtpBookmark> { host0, host1 });

            // Export full 2-host FTPDX INI
            string full2Path = Path.Combine(_tempRoot, "p201_v1123_full2.ini");
            FfftpIniMigrator.ExportToIni(full2Path, new[] { host0, host1 }, includePasswords: true, masterPassword: "TruncMaster#23");
            string full2Text = File.ReadAllText(full2Path, Encoding.UTF8);

            // Sanity: full 2-host INI imports cleanly with both passwords
            var ok2 = FfftpIniMigrator.ImportFromIni(full2Path, masterPassword: "TruncMaster#23");
            Assert.Equal(2, ok2.Bookmarks.Count);
            Assert.Equal("SecretHost0#2026", ok2.Bookmarks[0].Password);
            Assert.Equal("SecretHost1#2026", ok2.Bookmarks[1].Password);

            // Truncation A: 2-host INI cut right at Host0's `Password=` (before value)
            int pw0Eq = full2Text.IndexOf("Password=0C", StringComparison.Ordinal);
            Assert.True(pw0Eq > 0);
            string trunc2AtPwPath = Path.Combine(_tempRoot, "p201_v1123_trunc2_at_pw.ini");
            File.WriteAllText(trunc2AtPwPath, full2Text[..(pw0Eq + "Password=".Length)], new UTF8Encoding(false));
            Assert.Throws<InvalidDataException>(() => FfftpIniMigrator.InspectIniFile(trunc2AtPwPath));
            Assert.Throws<InvalidDataException>(() => FfftpIniMigrator.ImportFromIni(trunc2AtPwPath, masterPassword: "TruncMaster#23"));

            // Truncation B: 2-host INI cut right before Host1 (Host0 complete, Host1 missing)
            int h1Start = full2Text.IndexOf("[FFFTP\\Options\\Host1]", StringComparison.Ordinal);
            Assert.True(h1Start > 0);
            string trunc2BeforeH1Path = Path.Combine(_tempRoot, "p201_v1123_trunc2_before_h1.ini");
            File.WriteAllText(trunc2BeforeH1Path, full2Text[..h1Start], new UTF8Encoding(false));
            Assert.Throws<InvalidDataException>(() => FfftpIniMigrator.InspectIniFile(trunc2BeforeH1Path));
            Assert.Throws<InvalidDataException>(() => FfftpIniMigrator.ImportFromIni(trunc2BeforeH1Path, masterPassword: "TruncMaster#23"));

            // Truncation C: 1-host FTPDX INI cut right at Host0's `Password=` (declared=1, parsed=1, missing LocalDir..FTPDX_Workers!)
            string full1Path = Path.Combine(_tempRoot, "p201_v1123_full1.ini");
            FfftpIniMigrator.ExportToIni(full1Path, new[] { host0 }, includePasswords: true, masterPassword: "TruncMaster#23");
            string full1Text = File.ReadAllText(full1Path, Encoding.UTF8);
            int pw1Eq = full1Text.IndexOf("Password=0C", StringComparison.Ordinal);
            string trunc1AtPwPath = Path.Combine(_tempRoot, "p201_v1123_trunc1_at_pw.ini");
            File.WriteAllText(trunc1AtPwPath, full1Text[..(pw1Eq + "Password=".Length)], new UTF8Encoding(false));
            Assert.Throws<InvalidDataException>(() => FfftpIniMigrator.InspectIniFile(trunc1AtPwPath));
            Assert.Throws<InvalidDataException>(() => FfftpIniMigrator.ImportFromIni(trunc1AtPwPath, masterPassword: "TruncMaster#23"));

            // Truncation D: 1-host FTPDX INI cut mid-line on `FTPDX_Workers`
            int workersIdx = full1Text.IndexOf("FTPDX_Workers=", StringComparison.Ordinal);
            Assert.True(workersIdx > 0);
            string trunc1MidKeyPath = Path.Combine(_tempRoot, "p201_v1123_trunc1_mid_workers.ini");
            File.WriteAllText(trunc1MidKeyPath, full1Text[..(workersIdx + 8)], new UTF8Encoding(false));
            Assert.Throws<InvalidDataException>(() => FfftpIniMigrator.InspectIniFile(trunc1MidKeyPath));
            Assert.Throws<InvalidDataException>(() => FfftpIniMigrator.ImportFromIni(trunc1MidKeyPath, masterPassword: "TruncMaster#23"));

            // Truncation E: Official FFFTP INI (no Generator=FTPDX) declaring SetNum=2 but truncated after Host0
            string truncOfficialPath = Path.Combine(_tempRoot, "p201_v1123_trunc_official_setnum2.ini");
            File.WriteAllText(
                truncOfficialPath,
                "[FFFTP]\r\nVersion=5800\r\n[FFFTP\\Options]\r\nSetNum=2\r\n" +
                "[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=OnlyOne\r\nHostAdrs=only.example.jp\r\nUserName=u\r\n",
                new UTF8Encoding(false));
            Assert.Throws<InvalidDataException>(() => FfftpIniMigrator.InspectIniFile(truncOfficialPath));
            Assert.Throws<InvalidDataException>(() => FfftpIniMigrator.ImportFromIni(truncOfficialPath));

            // Existing bookmarks in BookmarkManager MUST remain completely untouched!
            var saved = BookmarkManager.Load();
            Assert.Equal(2, saved.Count);
            Assert.Equal("SecretHost0#2026", saved[0].Password);
            Assert.Equal("SecretHost1#2026", saved[1].Password);
        }
        finally
        {
            BookmarkManager.DirectoryOverride = prevDir;
        }
    }

    [Fact]
    public void FfftpIniMigrator_GenericHeaderlessIni_Preserves16CharHexPlaintextStartingWith0C_WhileEncryptedIniStillRejectsIt()
    {
        // P2-02 (v1.1.23):
        // 1) In a generic INI WITHOUT encryption headers, a 16-digit hex plaintext password starting with "0C"
        //    (e.g. "0C0123456789ABCD") MUST be imported as plaintext (NOT misclassified as a corrupted 0C token!).
        // 2) In an INI WITH FFFTP/FTPDX encryption headers, the exact same truncated 16-digit "0C0123456789ABCD"
        //    MUST STILL be rejected as undecrypted!
        const string hex16StartingWith0C = "0C0123456789ABCD";
        const string hex16Control = "1D0123456789ABCD";

        string genericIni = Path.Combine(_tempRoot, "p202_v1123_generic_hex0c.ini");
        File.WriteAllText(
            genericIni,
            "[Host0]\r\nHostName=Hex0CPlain\r\nHostAdrs=h0.example.jp\r\nUserName=u0\r\n" +
            $"Password={hex16StartingWith0C}\r\n" +
            "[Host1]\r\nHostName=Hex1DControl\r\nHostAdrs=h1.example.jp\r\nUserName=u1\r\n" +
            $"Password={hex16Control}\r\n",
            new UTF8Encoding(false));

        var previewGen = FfftpIniMigrator.InspectIniFile(genericIni);
        Assert.Equal(2, previewGen.HostCount);
        Assert.Equal(0, previewGen.EncryptedPasswordCount);

        var resGen = FfftpIniMigrator.ImportFromIni(genericIni);
        Assert.Equal(2, resGen.Bookmarks.Count);
        Assert.Equal(0, resGen.PasswordUndecryptedCount);
        Assert.Equal(hex16StartingWith0C, resGen.Bookmarks[0].Password);
        Assert.Equal(hex16Control, resGen.Bookmarks[1].Password);

        // Same 16-char "0C0123456789ABCD" inside an INI with official encryption headers -> STILL treated as corrupted/undecrypted!
        string encDocIni = Path.Combine(_tempRoot, "p202_v1123_encdoc_hex0c_rejected.ini");
        string check = FfftpIniMigrator.ComputeOfficialCredentialCheck("DefaultPassword", 54321u);
        File.WriteAllText(
            encDocIni,
            "[FFFTP]\r\nVersion=5800\r\nCredentialSalt=54321\r\n" +
            $"CredentialCheck={check}\r\nEncryptAll=0\r\n" +
            "[FFFTP\\Options]\r\nSetNum=1\r\n" +
            "[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=CorruptInEncDoc\r\nHostAdrs=enc.example.jp\r\nUserName=u\r\n" +
            $"Password={hex16StartingWith0C}\r\n",
            new UTF8Encoding(false));

        var resEnc = FfftpIniMigrator.ImportFromIni(encDocIni);
        Assert.Single(resEnc.Bookmarks);
        Assert.Equal(0, resEnc.PasswordDecryptedCount);
        Assert.Equal(1, resEnc.PasswordUndecryptedCount);
        Assert.Equal("", resEnc.Bookmarks[0].Password);
    }

    [Fact]
    public void PaneColumnLayoutCalculator_UsesMaximumAvailableWidthAndExpandsForLongNamesWithoutClippingHeaders()
    {
        // v1.1.24 Feature 1:
        // 1) On a wide pane (900px), auxiliary columns fit their text cleanly and Name consumes ALL remaining pane width (no dead gap!).
        var wide = PaneColumnLayoutCalculator.Compute(
            availablePaneWidth: 900,
            measuredNameWidth: 210,
            measuredSizeWidth: 92,
            measuredModifiedWidth: 138,
            measuredTypeWidth: 74,
            minNameWidth: 160,
            minSizeWidth: 76,
            minModifiedWidth: 122,
            minTypeWidth: 68);
        Assert.Equal(92, wide.SizeWidth);
        Assert.Equal(138, wide.ModifiedWidth);
        Assert.Equal(74, wide.TypeWidth);
        Assert.Equal(900 - (92 + 138 + 74), wide.NameWidth);

        // 2) v1.1.28: When a filename is wider than the remaining area (e.g. 640px on a 700px pane),
        //    Name MUST stay fitted to remaining pane width (700 - 287 = 413) so Size/Modified/Type stay visible without horizontal scroll!
        var longName = PaneColumnLayoutCalculator.Compute(
            availablePaneWidth: 700,
            measuredNameWidth: 640,
            measuredSizeWidth: 85,
            measuredModifiedWidth: 130,
            measuredTypeWidth: 72,
            minNameWidth: 160,
            minSizeWidth: 76,
            minModifiedWidth: 122,
            minTypeWidth: 68);
        Assert.Equal(700 - (85 + 130 + 72), longName.NameWidth);
        Assert.Equal(700, longName.NameWidth + longName.SizeWidth + longName.ModifiedWidth + longName.TypeWidth);

        // 3) Wide CJK characters estimate wider than ASCII characters
        double asciiW = PaneColumnLayoutCalculator.EstimateDisplayPixelWidth("file.txt");
        double jpW = PaneColumnLayoutCalculator.EstimateDisplayPixelWidth("日本語ファイル名");
        Assert.True(jpW > asciiW);
    }

    [Fact]
    public async Task FtpTransferEngine_SmartAutoConnect_FallsBackWhenFtpsListingFails_AndStopsOnDefinitiveAuthError()
    {
        // v1.1.24 Feature 2:
        // 1) Candidate order: port 21 starts with Explicit FTPS (AutoPassive -> PASV) then Plain FTP (no hanging Implicit on port 21);
        //    port 990 starts with Implicit FTPS.
        var p21 = FtpTransferEngine.BuildAutoConnectCandidates(21);
        Assert.Equal(FluentFTP.FtpEncryptionMode.Explicit, p21[0].EncryptionMode);
        Assert.Equal(FluentFTP.FtpDataConnectionType.AutoPassive, p21[0].DataConnectionType);
        Assert.Equal(FluentFTP.FtpEncryptionMode.Explicit, p21[1].EncryptionMode);
        Assert.Equal(FluentFTP.FtpDataConnectionType.PASV, p21[1].DataConnectionType);
        Assert.Equal(FluentFTP.FtpEncryptionMode.None, p21[2].EncryptionMode);
        Assert.DoesNotContain(p21, c => c.EncryptionMode == FluentFTP.FtpEncryptionMode.Implicit);

        var p990 = FtpTransferEngine.BuildAutoConnectCandidates(990);
        Assert.Equal(FluentFTP.FtpEncryptionMode.Implicit, p990[0].EncryptionMode);

        // 2) Plain-FTP-only server rejects AUTH TLS before login -> with explicit user approval, falls back cleanly to Plain FTP (AutoPassive)!
        var triedTlsRefused = new List<string>();
        var selectedPlain = await FtpTransferEngine.SelectWorkingAutoCandidateAsync(
            p21,
            tryConnectAndLoginAsync: (cand, _) =>
            {
                triedTlsRefused.Add(cand.Label);
                if (cand.EncryptionMode != FluentFTP.FtpEncryptionMode.None)
                {
                    throw new IOException("500 AUTH TLS not understood");
                }
                return Task.CompletedTask;
            },
            verifyListingAsync: (_, _) => Task.CompletedTask,
            CancellationToken.None,
            confirmPlaintextFallback: _ => Task.FromResult(true));

        Assert.Equal(FluentFTP.FtpEncryptionMode.None, selectedPlain.EncryptionMode);
        Assert.Equal(FluentFTP.FtpDataConnectionType.AutoPassive, selectedPlain.DataConnectionType);
        Assert.Equal(3, triedTlsRefused.Count);

        // 3) Server logs in over Explicit FTPS, AutoPassive listing fails, PASV listing succeeds -> picks Explicit FTPS (PASV) without ever touching Plain FTP!
        var selectedFtpsPasv = await FtpTransferEngine.SelectWorkingAutoCandidateAsync(
            p21,
            tryConnectAndLoginAsync: (_, _) => Task.CompletedTask,
            verifyListingAsync: (cand, _) =>
            {
                if (cand.EncryptionMode == FluentFTP.FtpEncryptionMode.Explicit &&
                    cand.DataConnectionType == FluentFTP.FtpDataConnectionType.PASV)
                {
                    return Task.CompletedTask;
                }
                throw new IOException("EPSV blocked by firewall");
            },
            CancellationToken.None);
        Assert.Equal(FluentFTP.FtpEncryptionMode.Explicit, selectedFtpsPasv.EncryptionMode);
        Assert.Equal(FluentFTP.FtpDataConnectionType.PASV, selectedFtpsPasv.DataConnectionType);

        // 4) Definitive FTP 530 authentication failure over FTPS MUST stop immediately (NEVER leak password over Plain FTP)!
        var triedAuthFail = new List<FluentFTP.FtpEncryptionMode>();
        await Assert.ThrowsAsync<FluentFTP.Exceptions.FtpAuthenticationException>(async () =>
            await FtpTransferEngine.SelectWorkingAutoCandidateAsync(
                p21,
                tryConnectAndLoginAsync: (cand, _) =>
                {
                    triedAuthFail.Add(cand.EncryptionMode);
                    throw new FluentFTP.Exceptions.FtpAuthenticationException("530", "Login incorrect.");
                },
                verifyListingAsync: (_, _) => Task.CompletedTask,
                CancellationToken.None));
        Assert.Single(triedAuthFail);
        Assert.Equal(FluentFTP.FtpEncryptionMode.Explicit, triedAuthFail[0]);
    }

    [Fact]
    public void DefaultRecycleBinService_MovesFilesAndDirectoriesToTrashWithRecoveryMetadataAndCollisionHandling()
    {
        // v1.1.24 Feature 4: Moving files & folders to Trash MUST preserve them with valid .trashinfo metadata
        // and handle duplicate filenames without overwriting or permanently deleting anything!
        string workDir = Path.Combine(_tempRoot, "v1124_trash_work");
        string trashDir = Path.Combine(_tempRoot, "v1124_trash_store");
        Directory.CreateDirectory(workDir);

        var service = new DefaultRecycleBinService { TrashDirectoryOverrideForTest = trashDir };

        // 1) Move a file to Trash
        string f1 = Path.Combine(workDir, "レポート 2026.txt");
        File.WriteAllText(f1, "important-data-1", Encoding.UTF8);
        service.MoveToRecycleBin(f1);

        Assert.False(File.Exists(f1));
        string trashedFile1 = Path.Combine(trashDir, "files", "レポート 2026.txt");
        string infoFile1 = Path.Combine(trashDir, "info", "レポート 2026.txt.trashinfo");
        Assert.True(File.Exists(trashedFile1));
        Assert.True(File.Exists(infoFile1));
        Assert.Equal("important-data-1", File.ReadAllText(trashedFile1, Encoding.UTF8));
        string infoText = File.ReadAllText(infoFile1, Encoding.UTF8);
        Assert.Contains("[Trash Info]", infoText);
        Assert.Contains("Path=", infoText);
        Assert.Contains("DeletionDate=", infoText);

        // 2) Move a second file with the SAME name -> MUST create unique collision name (NOT overwrite first!)
        File.WriteAllText(f1, "important-data-2", Encoding.UTF8);
        service.MoveToRecycleBin(f1);
        Assert.False(File.Exists(f1));
        string trashedFile2 = Path.Combine(trashDir, "files", "レポート 2026_1.txt");
        Assert.True(File.Exists(trashedFile2));
        Assert.Equal("important-data-1", File.ReadAllText(trashedFile1, Encoding.UTF8));
        Assert.Equal("important-data-2", File.ReadAllText(trashedFile2, Encoding.UTF8));

        // 3) Move a non-empty directory to Trash
        string subDir = Path.Combine(workDir, "folder_to_trash");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "inside.txt"), "keep-me", Encoding.UTF8);
        service.MoveToRecycleBin(subDir);
        Assert.False(Directory.Exists(subDir));
        Assert.Equal("keep-me", File.ReadAllText(Path.Combine(trashDir, "files", "folder_to_trash", "inside.txt"), Encoding.UTF8));
    }

    [Fact]
    public void DefaultRecycleBinService_RejectsMissingPathsRootDirectoriesAndControlChars()
    {
        // v1.1.24 Feature 4 safety checks
        string trashDir = Path.Combine(_tempRoot, "v1124_trash_reject");
        var service = new DefaultRecycleBinService { TrashDirectoryOverrideForTest = trashDir };

        Assert.Throws<ArgumentException>(() => service.MoveToRecycleBin(""));
        Assert.Throws<ArgumentException>(() => service.MoveToRecycleBin("bad\u0007path.txt"));
        Assert.Throws<FileNotFoundException>(() => service.MoveToRecycleBin(Path.Combine(_tempRoot, "nonexistent_file_12345.txt")));

        string? root = Path.GetPathRoot(_tempRoot);
        if (!string.IsNullOrEmpty(root))
        {
            Assert.Throws<InvalidOperationException>(() => service.MoveToRecycleBin(root));
        }
    }

    [Fact]
    public void DefaultRecycleBinService_WindowsPreconditionsAndDoubleNullBuffer_RejectsUncRemovableAndWildcards()
    {
        // v1.1.25: Verify Windows SHFileOperationW double-NUL UTF-16LE buffer has exact 4 trailing zero bytes
        // and non-Fixed drives / UNC paths / wildcards are rejected before calling shell32.
        byte[] buf = DefaultRecycleBinService.BuildWindowsDoubleNullUtf16Bytes(@"C:\Test\file.txt");
        Assert.Equal(Encoding.Unicode.GetByteCount(@"C:\Test\file.txt") + 4, buf.Length);
        Assert.Equal(0, buf[^1]);
        Assert.Equal(0, buf[^2]);
        Assert.Equal(0, buf[^3]);
        Assert.Equal(0, buf[^4]);

        // Fixed drive path is allowed
        DefaultRecycleBinService.ValidateWindowsRecycleBinPreconditions(@"C:\Users\demo\report.txt", DriveType.Fixed);

        // UNC, wildcards, Removable (USB), Network, CDRom MUST be rejected to avoid silent permanent deletion!
        Assert.Throws<IOException>(() => DefaultRecycleBinService.ValidateWindowsRecycleBinPreconditions(@"\\fileserver\share\report.txt", DriveType.Fixed));
        Assert.Throws<ArgumentException>(() => DefaultRecycleBinService.ValidateWindowsRecycleBinPreconditions(@"C:\Users\demo\*.txt", DriveType.Fixed));
        Assert.Throws<ArgumentException>(() => DefaultRecycleBinService.ValidateWindowsRecycleBinPreconditions(@"C:\Users\demo\a?.txt", DriveType.Fixed));
        Assert.Throws<IOException>(() => DefaultRecycleBinService.ValidateWindowsRecycleBinPreconditions(@"E:\usb\report.txt", DriveType.Removable));
        Assert.Throws<IOException>(() => DefaultRecycleBinService.ValidateWindowsRecycleBinPreconditions(@"Z:\mapped\report.txt", DriveType.Network));
        Assert.Throws<IOException>(() => DefaultRecycleBinService.ValidateWindowsRecycleBinPreconditions(@"D:\disc\file.txt", DriveType.CDRom));
    }

    [Fact]
    public void DefaultRecycleBinService_RejectsPathsAlreadyInsideTrashDirectory()
    {
        // v1.1.25: Moving the Trash directory itself or a file already inside Trash MUST be rejected!
        string trashDir = Path.Combine(_tempRoot, "v1125_self_trash_guard");
        string filesDir = Path.Combine(trashDir, "files");
        Directory.CreateDirectory(filesDir);
        string insideTrash = Path.Combine(filesDir, "already_trashed.txt");
        File.WriteAllText(insideTrash, "keep", Encoding.UTF8);

        var svc = new DefaultRecycleBinService { TrashDirectoryOverrideForTest = trashDir };
        Assert.Throws<InvalidOperationException>(() => svc.MoveToRecycleBin(trashDir));
        Assert.Throws<InvalidOperationException>(() => svc.MoveToRecycleBin(insideTrash));
        Assert.True(File.Exists(insideTrash));
    }

    [Fact]
    public async Task FtpTransferEngine_SmartAutoResourceSelection_DisposesFailedClientsAndReturnsFreshWinningInstanceWithLogs()
    {
        // v1.1.25: Verify each Auto-Connect candidate gets an isolated fresh client instance,
        // failed instances are disposed cleanly (zero state pollution), and logs record the negotiation!
        var candidates = FtpTransferEngine.BuildAutoConnectCandidates(21);
        var createdIds = new List<int>();
        var disposedIds = new List<int>();
        var logs = new List<string>();
        int nextId = 0;

        var (winnerId, selected) = await FtpTransferEngine.SelectWorkingAutoResourceAsync(
            candidates,
            tryConnectAndLoginAsync: (cand, _) =>
            {
                int id = ++nextId;
                createdIds.Add(id);
                return Task.FromResult(id);
            },
            verifyListingAsync: (_, cand, _) =>
            {
                if (cand.EncryptionMode == FluentFTP.FtpEncryptionMode.Explicit &&
                    cand.DataConnectionType == FluentFTP.FtpDataConnectionType.PASV)
                {
                    return Task.CompletedTask;
                }
                throw new IOException("EPSV listing failed");
            },
            disposeResourceAsync: id =>
            {
                disposedIds.Add(id);
                return Task.CompletedTask;
            },
            CancellationToken.None,
            msg => logs.Add(msg));

        Assert.Equal(2, createdIds.Count);
        Assert.Equal(new[] { 1 }, disposedIds);
        Assert.Equal(2, winnerId);
        Assert.Equal(FluentFTP.FtpEncryptionMode.Explicit, selected.EncryptionMode);
        Assert.Equal(FluentFTP.FtpDataConnectionType.PASV, selected.DataConnectionType);
        Assert.Equal(2, logs.Count);
        Assert.Contains("最適な接続方式を確定", logs[^1]);
    }

    [Fact]
    public void PaneColumnLayoutCalculator_HandlesNarrowZeroAndOversizedFilenameInputsSafely()
    {
        // v1.1.25: Narrow/zero panes MUST still respect column minimums, and extraordinarily long filenames MUST cap cleanly!
        var narrow = PaneColumnLayoutCalculator.Compute(
            availablePaneWidth: 0,
            measuredNameWidth: 40,
            measuredSizeWidth: 20,
            measuredModifiedWidth: 20,
            measuredTypeWidth: 20,
            minNameWidth: 160,
            minSizeWidth: 76,
            minModifiedWidth: 122,
            minTypeWidth: 68);
        Assert.Equal(160, narrow.NameWidth);
        Assert.Equal(76, narrow.SizeWidth);
        Assert.Equal(122, narrow.ModifiedWidth);
        Assert.Equal(68, narrow.TypeWidth);

        // v1.1.28: Even with a 5000px filename on a 600px pane, Name fits strictly within remaining viewport width (600 - 280 = 320)
        // so all auxiliary columns remain visible without horizontal scrollbar overflow!
        var fitted = PaneColumnLayoutCalculator.Compute(
            availablePaneWidth: 600,
            measuredNameWidth: 5000,
            measuredSizeWidth: 80,
            measuredModifiedWidth: 130,
            measuredTypeWidth: 70,
            minNameWidth: 160,
            minSizeWidth: 76,
            minModifiedWidth: 122,
            minTypeWidth: 68,
            maxNameExpansionWidth: 1200);
        Assert.Equal(600 - (80 + 130 + 70), fitted.NameWidth);
        Assert.Equal(600, fitted.NameWidth + fitted.SizeWidth + fitted.ModifiedWidth + fitted.TypeWidth);
    }

    [Fact]
    public async Task FtpTransferEngine_SmartAutoConnect_AfterFtpsAuthSuccess_BlocksSilentPlaintextFallbackAndRequiresExplicitApproval()
    {
        // P1-01 (v1.1.26):
        // Once FTPS authentication succeeds, if directory listing fails (e.g. TimeoutException on data channel):
        // 1) Retries stay strictly within encrypted candidates (Explicit AutoPassive -> Explicit PASV).
        // 2) Without a confirmation handler (null), plaintext FTP MUST NEVER be attempted (throws IOException).
        // 3) With a confirmation handler returning false, plaintext FTP MUST NEVER be attempted.
        // 4) Only when the user explicitly approves via confirmPlaintextFallback BEFORE plaintext login does it proceed to Plain FTP!
        var p21 = FtpTransferEngine.BuildAutoConnectCandidates(21);
        var connInfo = new FtpConnectionInfo("ftp.example.jp", 21, "alice", "secret", EncryptionOption.Auto);

        // Case A: confirmPlaintextFallback == null -> blocks before any Plain FTP login!
        var attemptedNoPrompt = new List<FluentFTP.FtpEncryptionMode>();
        var exNoPrompt = await Assert.ThrowsAsync<IOException>(async () =>
            await FtpTransferEngine.SelectWorkingAutoCandidateAsync(
                p21,
                tryConnectAndLoginAsync: (cand, _) =>
                {
                    attemptedNoPrompt.Add(cand.EncryptionMode);
                    return Task.CompletedTask;
                },
                verifyListingAsync: (cand, _) =>
                {
                    if (cand.EncryptionMode != FluentFTP.FtpEncryptionMode.None)
                    {
                        throw new TimeoutException("FTPS LIST timed out");
                    }
                    return Task.CompletedTask;
                },
                CancellationToken.None,
                confirmPlaintextFallback: null,
                connectionInfoForPrompt: connInfo));
        Assert.DoesNotContain(FluentFTP.FtpEncryptionMode.None, attemptedNoPrompt);
        Assert.Equal(2, attemptedNoPrompt.Count); // Explicit AutoPassive + Explicit PASV only
        Assert.Contains("平文", exNoPrompt.Message);

        // Case B: User declines confirmation dialog -> blocks before any Plain FTP login!
        var attemptedDeclined = new List<FluentFTP.FtpEncryptionMode>();
        AutoFtpPlaintextFallbackPromptInfo? capturedPrompt = null;
        await Assert.ThrowsAsync<IOException>(async () =>
            await FtpTransferEngine.SelectWorkingAutoCandidateAsync(
                p21,
                tryConnectAndLoginAsync: (cand, _) =>
                {
                    attemptedDeclined.Add(cand.EncryptionMode);
                    return Task.CompletedTask;
                },
                verifyListingAsync: (cand, _) =>
                {
                    if (cand.EncryptionMode != FluentFTP.FtpEncryptionMode.None)
                    {
                        throw new TimeoutException("FTPS data channel timed out");
                    }
                    return Task.CompletedTask;
                },
                CancellationToken.None,
                confirmPlaintextFallback: info =>
                {
                    capturedPrompt = info;
                    return Task.FromResult(false);
                },
                connectionInfoForPrompt: connInfo));
        Assert.NotNull(capturedPrompt);
        Assert.Equal("ftp.example.jp", capturedPrompt!.Host);
        Assert.Contains("Explicit FTPS", capturedPrompt.LastEncryptedMethod);
        Assert.Contains("timed out", capturedPrompt.EncryptedFailureReason);
        Assert.DoesNotContain(FluentFTP.FtpEncryptionMode.None, attemptedDeclined);

        // Case C: User explicitly approves confirmation dialog BEFORE plaintext login -> proceeds to Plain FTP!
        var events = new List<string>();
        var selectedApproved = await FtpTransferEngine.SelectWorkingAutoCandidateAsync(
            p21,
            tryConnectAndLoginAsync: (cand, _) =>
            {
                events.Add($"login:{cand.EncryptionMode}:{cand.DataConnectionType}");
                return Task.CompletedTask;
            },
            verifyListingAsync: (cand, _) =>
            {
                if (cand.EncryptionMode != FluentFTP.FtpEncryptionMode.None)
                {
                    throw new TimeoutException("FTPS data channel timed out");
                }
                return Task.CompletedTask;
            },
            CancellationToken.None,
            confirmPlaintextFallback: _ =>
            {
                events.Add("prompt:approved");
                return Task.FromResult(true);
            },
            connectionInfoForPrompt: connInfo);

        Assert.Equal(FluentFTP.FtpEncryptionMode.None, selectedApproved.EncryptionMode);
        int promptIdx = events.IndexOf("prompt:approved");
        int plainLoginIdx = events.IndexOf("login:None:AutoPassive");
        Assert.True(promptIdx >= 0 && plainLoginIdx > promptIdx);
    }

    [Fact]
    public void FtpTransferEngine_ValidateAutoConnectListingOutcome_DistinguishesEmptyDirFromPermissionDenied550AndSwallowedDataErrors()
    {
        // P2-01 (v1.1.26):
        // 1) Normal empty directory (226 or 250 or unambiguous "550 No files found") MUST succeed.
        FtpTransferEngine.ValidateAutoConnectListingOutcome(
            new[] { ("227", "Entering Passive Mode"), ("150", "Here comes the directory listing."), ("226", "Directory send OK.") },
            "226", "Directory send OK.", itemCount: 0, isConnected: true);
        FtpTransferEngine.ValidateAutoConnectListingOutcome(
            new[] { ("150", "Opening data connection"), ("250", "Directory listing completed.") },
            "250", "Directory listing completed.", itemCount: 0, isConnected: true);
        FtpTransferEngine.ValidateAutoConnectListingOutcome(
            new[] { ("550", "No files found.") },
            "550", "No files found.", itemCount: 0, isConnected: true);

        // 2) Permission denied 550 (even if FluentFTP swallowed it and later ran CWD 250!) MUST fail!
        Assert.Throws<IOException>(() => FtpTransferEngine.ValidateAutoConnectListingOutcome(
            new[] { ("227", "Entering Passive Mode"), ("550", "Permission denied.") },
            "550", "Permission denied.", itemCount: 0, isConnected: true));
        Assert.Throws<IOException>(() => FtpTransferEngine.ValidateAutoConnectListingOutcome(
            new[] { ("550", "Permission denied."), ("250", "CWD command successful.") },
            "250", "CWD command successful.", itemCount: 0, isConnected: true));
        Assert.Throws<IOException>(() => FtpTransferEngine.ValidateAutoConnectListingOutcome(
            new[] { ("550", "Failed to open directory.") },
            "550", "Failed to open directory.", itemCount: 0, isConnected: true));

        // 3) Swallowed data-connection errors (425/426, or stuck at 227 PASV / 150 Opening without 226/250, or disconnected) MUST fail!
        Assert.Throws<IOException>(() => FtpTransferEngine.ValidateAutoConnectListingOutcome(
            new[] { ("425", "Can't open data connection.") },
            "425", "Can't open data connection.", itemCount: 0, isConnected: true));
        Assert.Throws<IOException>(() => FtpTransferEngine.ValidateAutoConnectListingOutcome(
            new[] { ("227", "Entering Passive Mode (1,2,3,4,10,20)") },
            "227", "Entering Passive Mode (1,2,3,4,10,20)", itemCount: 0, isConnected: true));
        Assert.Throws<IOException>(() => FtpTransferEngine.ValidateAutoConnectListingOutcome(
            new[] { ("227", "Entering Passive Mode"), ("150", "Opening data channel") },
            "150", "Opening data channel", itemCount: 0, isConnected: true));
        Assert.Throws<IOException>(() => FtpTransferEngine.ValidateAutoConnectListingOutcome(
            new[] { ("226", "Transfer complete.") },
            "226", "Transfer complete.", itemCount: 0, isConnected: false));
    }

    [Fact]
    public void DefaultRecycleBinService_XdgTrashEnforcesOwnerOnly0700Directories0600TrashInfoAndRejectsForeignOwner()
    {
        // P2-02 (v1.1.26):
        // 1) Moving a file from a 0700 private directory into XDG Trash MUST create Trash / files / info as 0700,
        //    create .trashinfo as 0600, and tighten the moved file so group/other access is never widened!
        string privateParent = Path.Combine(_tempRoot, "v1126_private_0700_src");
        string trashDir = Path.Combine(_tempRoot, "v1126_private_trash");
        Directory.CreateDirectory(privateParent);

        string srcFile = Path.Combine(privateParent, "secret_doc.txt");
        File.WriteAllText(srcFile, "confidential-content", Encoding.UTF8);

        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            const UnixFileMode mode0644 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            File.SetUnixFileMode(privateParent, mode0700);
            File.SetUnixFileMode(srcFile, mode0644);
        }

        var svc = new DefaultRecycleBinService { TrashDirectoryOverrideForTest = trashDir };
        svc.MoveToRecycleBin(srcFile);

        string movedFile = Path.Combine(trashDir, "files", "secret_doc.txt");
        string infoFile = Path.Combine(trashDir, "info", "secret_doc.txt.trashinfo");
        Assert.False(File.Exists(srcFile));
        Assert.True(File.Exists(movedFile));
        Assert.True(File.Exists(infoFile));

        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode groupOtherMask =
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

            Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(trashDir) & groupOtherMask);
            Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(Path.Combine(trashDir, "files")) & groupOtherMask);
            Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(Path.Combine(trashDir, "info")) & groupOtherMask);
            Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(infoFile) & groupOtherMask);
            // P2-02 (v1.1.29): Moved file inode retains its original mode so unselected hard links are never altered;
            // isolation is guaranteed by 0700 Trash/files/info and 0600 .trashinfo!
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead, File.GetUnixFileMode(movedFile));
        }

        // 2) Foreign-owned existing Trash directory MUST be rejected (fail closed) across all OSes!
        string foreignTrash = Path.Combine(_tempRoot, "v1126_foreign_trash");
        Directory.CreateDirectory(foreignTrash);
        string srcFile2 = Path.Combine(privateParent, "secret_doc_2.txt");
        File.WriteAllText(srcFile2, "keep-safe", Encoding.UTF8);

        var foreignSvc = new DefaultRecycleBinService
        {
            TrashDirectoryOverrideForTest = foreignTrash,
            TestCurrentUidOverride = () => 1000u,
            TestStatDirectoryOverride = _ => (true, 9999u, true, 0x1C0)
        };
        Assert.Throws<UnauthorizedAccessException>(() => foreignSvc.MoveToRecycleBin(srcFile2));
        Assert.True(File.Exists(srcFile2));
    }

    [Fact]
    public void DefaultRecycleBinService_XdgTrashInfoPath_EncodesBackslashInUnixFilenamesAsPercent5C()
    {
        // P2-03 (v1.1.26): On Linux/macOS, '\' is a valid filename character (NOT a path separator).
        // .trashinfo Path= MUST encode '\' as %5C so restoring returns the exact original path!
        const string unixPathWithBackslash = "/home/alice/docs/sub\\name\\file.txt";
        string encodedUnix = DefaultRecycleBinService.EncodeXdgTrashInfoPath(unixPathWithBackslash, treatBackslashAsSeparator: false);
        Assert.Equal("/home/alice/docs/sub%5Cname%5Cfile.txt", encodedUnix);
        Assert.Equal(unixPathWithBackslash, Uri.UnescapeDataString(encodedUnix));

        if (!OperatingSystem.IsWindows())
        {
            string workDir = Path.Combine(_tempRoot, "v1126_bs_work");
            string trashDir = Path.Combine(_tempRoot, "v1126_bs_trash");
            Directory.CreateDirectory(workDir);

            string bsName = @"file\with\backslash.txt";
            string bsFullPath = Path.Combine(workDir, bsName);
            File.WriteAllText(bsFullPath, "backslash-payload", Encoding.UTF8);

            var svc = new DefaultRecycleBinService { TrashDirectoryOverrideForTest = trashDir };
            svc.MoveToRecycleBin(bsFullPath);

            string moved = Path.Combine(trashDir, "files", bsName);
            string info = Path.Combine(trashDir, "info", bsName + ".trashinfo");
            Assert.True(File.Exists(moved));
            Assert.True(File.Exists(info));

            string? pathLine = File.ReadAllLines(info, Encoding.UTF8).FirstOrDefault(l => l.StartsWith("Path=", StringComparison.Ordinal));
            Assert.NotNull(pathLine);
            string encodedVal = pathLine!["Path=".Length..];
            Assert.Contains("%5C", encodedVal);
            Assert.Equal(Path.GetFullPath(bsFullPath), Uri.UnescapeDataString(encodedVal));
        }
    }

    [Fact]
    public void RemotePermissionHelper_ParsesOctalSymbolicAndListItemsAndRejectsInvalidModes()
    {
        // v1.1.27: Octal parsing (3-digit & leading-zero 4-digit), symbolic parsing, and invalid rejection
        Assert.True(RemotePermissionHelper.TryParseOctalMode("755", out var p755));
        Assert.Equal(755, p755.DecimalOctalMode);
        Assert.Equal("755", p755.OctalText);
        Assert.Equal("rwxr-xr-x", p755.SymbolicText);
        Assert.Equal("755 (rwxr-xr-x)", p755.FormatDisplay());
        Assert.True(p755.OwnerRead && p755.OwnerWrite && p755.OwnerExecute);
        Assert.True(p755.GroupRead && !p755.GroupWrite && p755.GroupExecute);
        Assert.True(p755.OthersRead && !p755.OthersWrite && p755.OthersExecute);

        Assert.True(RemotePermissionHelper.TryParseOctalMode("0644", out var p644));
        Assert.Equal("644 (rw-r--r--)", p644.FormatDisplay());

        Assert.True(RemotePermissionHelper.TryParseOctalMode("000", out var p000));
        Assert.Equal("000 (---------)", p000.FormatDisplay());

        // Reject invalid octal digits (8/9), wrong lengths, negative/non-numeric
        Assert.False(RemotePermissionHelper.TryParseOctalMode("789", out _));
        Assert.False(RemotePermissionHelper.TryParseOctalMode("800", out _));
        Assert.False(RemotePermissionHelper.TryParseOctalMode("75", out _));
        Assert.True(RemotePermissionHelper.TryParseOctalMode("1755", out var p1755, out bool hasSpec1755));
        Assert.True(hasSpec1755);
        Assert.Equal(1755, p1755.DecimalOctalMode);
        Assert.True(p1755.StickyBit && !p1755.SetUid && !p1755.SetGid);
        Assert.Equal("1755 (rwxr-xr-t)", p1755.FormatDisplay());

        Assert.False(RemotePermissionHelper.TryParseOctalMode("8755", out _));
        Assert.False(RemotePermissionHelper.TryParseOctalMode("12345", out _));
        Assert.False(RemotePermissionHelper.TryParseOctalMode("-755", out _));
        Assert.False(RemotePermissionHelper.TryParseOctalMode("abc", out _));
        Assert.False(RemotePermissionHelper.TryFromDecimalOctal(789, out _));
        Assert.False(RemotePermissionHelper.TryFromDecimalOctal(8000, out _));
        Assert.False(RemotePermissionHelper.TryFromDecimalOctal(-1, out _));

        // Symbolic parsing (9-char, 10-char with type prefix, setuid/setgid/sticky bits)
        Assert.True(RemotePermissionHelper.TryParseSymbolicMode("drwxr-xr-x", out var sDir));
        Assert.Equal(755, sDir.DecimalOctalMode);
        Assert.True(RemotePermissionHelper.TryParseSymbolicMode("-rw-------", out var s600));
        Assert.Equal(600, s600.DecimalOctalMode);
        Assert.True(RemotePermissionHelper.TryParseSymbolicMode("---------", out var s000));
        Assert.Equal(0, s000.DecimalOctalMode);
        Assert.True(RemotePermissionHelper.TryParseSymbolicMode("rwsr-xr-t", out var sSpecial));
        Assert.Equal(5755, sSpecial.DecimalOctalMode);
        Assert.True(sSpecial.SetUid && !sSpecial.SetGid && sSpecial.StickyBit);
        Assert.True(RemotePermissionHelper.TryParseSymbolicMode("drwxrwxrwt", out var s1777));
        Assert.Equal(1777, s1777.DecimalOctalMode);
        Assert.Equal("1777 (rwxrwxrwt)", s1777.FormatDisplay());
        Assert.False(RemotePermissionHelper.TryParseSymbolicMode("invalid", out _));

        // FtpListItem extraction (RawPermissions, Chmod fallback, and unknown empty case)
        var fromRaw = new FluentFTP.FtpListItem { RawPermissions = "rw-r--r--", Chmod = 0 };
        Assert.Equal("644 (rw-r--r--)", RemotePermissionHelper.FormatListItemPermissions(fromRaw));
        Assert.Equal(644, RemotePermissionHelper.GetSortKey(fromRaw));

        var fromChmod = new FluentFTP.FtpListItem { RawPermissions = "", Chmod = 700 };
        Assert.Equal("700 (rwx------)", RemotePermissionHelper.FormatListItemPermissions(fromChmod));
        Assert.Equal(700, RemotePermissionHelper.GetSortKey(fromChmod));

        var unknown = new FluentFTP.FtpListItem { RawPermissions = "", Chmod = 0 };
        Assert.Equal("", RemotePermissionHelper.FormatListItemPermissions(unknown));
        Assert.Equal(-1, RemotePermissionHelper.GetSortKey(unknown));
    }

    [Fact]
    public async Task FtpTransferEngine_ChangePermissionsCore_AppliesNonRecursiveAndRecursiveWithScopeSymlinkSkipAndCycleProtection()
    {
        // v1.1.27:
        // 1) Non-recursive applies strictly to the selected target(s) without listing subdirectories.
        // 2) Recursive walks nested subdirectories, skips symlinks (never follows or chmods links),
        //    and respects applyToFiles / applyToDirectories scope filters cleanly!
        var tree = new Dictionary<string, FluentFTP.FtpListItem[]>(StringComparer.Ordinal)
        {
            ["/app"] = new[]
            {
                new FluentFTP.FtpListItem { Name = "index.php", FullName = "/app/index.php", Type = FluentFTP.FtpObjectType.File },
                new FluentFTP.FtpListItem { Name = "sub", FullName = "/app/sub", Type = FluentFTP.FtpObjectType.Directory },
                new FluentFTP.FtpListItem { Name = "link_etc", FullName = "/app/link_etc", Type = FluentFTP.FtpObjectType.Link }
            },
            ["/app/sub"] = new[]
            {
                new FluentFTP.FtpListItem { Name = "config.php", FullName = "/app/sub/config.php", Type = FluentFTP.FtpObjectType.File }
            }
        };

        var targetDir = new[] { new RemoteSelectionTarget("/app", "app", IsDirectory: true, Size: 0) };

        // Case 1: Non-recursive -> ONLY /app is updated, zero listings issued!
        var nonRecCalls = new List<(string Path, int Mode)>();
        int listCalls = 0;
        var resNonRec = await FtpTransferEngine.ChangePermissionsCoreAsync(
            targetDir,
            decimalOctalMode: 755,
            recursive: false,
            applyToFiles: true,
            applyToDirectories: true,
            listDirectoryAsync: (d, _) => { listCalls++; return Task.FromResult(tree.GetValueOrDefault(d, Array.Empty<FluentFTP.FtpListItem>())); },
            setPermissionsAsync: (p, m, _) => { nonRecCalls.Add((p, m)); return Task.CompletedTask; },
            log: null,
            CancellationToken.None);
        Assert.Equal(0, listCalls);
        Assert.Equal(1, resNonRec.SucceededCount);
        Assert.Equal(0, resNonRec.FailedCount);
        Assert.Single(nonRecCalls);
        Assert.Equal(("/app", 755), nonRecCalls[0]);

        // Case 2: Recursive files-only -> ONLY /app/index.php and /app/sub/config.php are chmod'd to 644; symlink skipped!
        var filesOnlyCalls = new List<(string Path, int Mode)>();
        var resFiles = await FtpTransferEngine.ChangePermissionsCoreAsync(
            targetDir,
            decimalOctalMode: 644,
            recursive: true,
            applyToFiles: true,
            applyToDirectories: false,
            listDirectoryAsync: (d, _) => Task.FromResult(tree.GetValueOrDefault(d, Array.Empty<FluentFTP.FtpListItem>())),
            setPermissionsAsync: (p, m, _) => { filesOnlyCalls.Add((p, m)); return Task.CompletedTask; },
            log: null,
            CancellationToken.None);
        Assert.Equal(2, resFiles.SucceededCount);
        Assert.Equal(0, resFiles.FailedCount);
        Assert.Equal(1, resFiles.SkippedSymlinkCount);
        Assert.Contains(("/app/index.php", 644), filesOnlyCalls);
        Assert.Contains(("/app/sub/config.php", 644), filesOnlyCalls);
        Assert.DoesNotContain(filesOnlyCalls, x => x.Path == "/app" || x.Path == "/app/sub" || x.Path == "/app/link_etc");

        // Case 3: Recursive directories-only -> ONLY /app and /app/sub are chmod'd to 755!
        var dirsOnlyCalls = new List<(string Path, int Mode)>();
        var resDirs = await FtpTransferEngine.ChangePermissionsCoreAsync(
            targetDir,
            decimalOctalMode: 755,
            recursive: true,
            applyToFiles: false,
            applyToDirectories: true,
            listDirectoryAsync: (d, _) => Task.FromResult(tree.GetValueOrDefault(d, Array.Empty<FluentFTP.FtpListItem>())),
            setPermissionsAsync: (p, m, _) => { dirsOnlyCalls.Add((p, m)); return Task.CompletedTask; },
            log: null,
            CancellationToken.None);
        Assert.Equal(2, resDirs.SucceededCount);
        Assert.Equal(1, resDirs.SkippedSymlinkCount);
        Assert.Contains(("/app", 755), dirsOnlyCalls);
        Assert.Contains(("/app/sub", 755), dirsOnlyCalls);
        Assert.DoesNotContain(dirsOnlyCalls, x => x.Path.EndsWith(".php", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FtpTransferEngine_ChangePermissionsCore_BlocksRootDirectoryAndCollectsPerItemErrorsWithoutAborting()
    {
        // v1.1.27: Root "/" MUST be blocked; invalid modes MUST throw; per-file errors MUST be collected without aborting siblings.
        var targets = new[]
        {
            new RemoteSelectionTarget("/", "", IsDirectory: true, Size: 0),
            new RemoteSelectionTarget("/site/a.php", "a.php", IsDirectory: false, Size: 10),
            new RemoteSelectionTarget("/site/b.php", "b.php", IsDirectory: false, Size: 20)
        };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await FtpTransferEngine.ChangePermissionsCoreAsync(
                targets,
                decimalOctalMode: 888,
                recursive: false,
                applyToFiles: true,
                applyToDirectories: true,
                listDirectoryAsync: (_, _) => Task.FromResult(Array.Empty<FluentFTP.FtpListItem>()),
                setPermissionsAsync: (_, _, _) => Task.CompletedTask,
                log: null,
                CancellationToken.None));

        var succeededPaths = new List<string>();
        var res = await FtpTransferEngine.ChangePermissionsCoreAsync(
            targets,
            decimalOctalMode: 644,
            recursive: false,
            applyToFiles: true,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => Task.FromResult(Array.Empty<FluentFTP.FtpListItem>()),
            setPermissionsAsync: (p, _, _) =>
            {
                if (p == "/site/a.php") throw new IOException("550 Operation not permitted");
                succeededPaths.Add(p);
                return Task.CompletedTask;
            },
            log: null,
            CancellationToken.None);

        Assert.Equal(1, res.SucceededCount);
        Assert.Equal(2, res.FailedCount); // "/" blocked + "/site/a.php" failed
        Assert.Single(succeededPaths);
        Assert.Equal("/site/b.php", succeededPaths[0]);
        Assert.DoesNotContain("/", succeededPaths);
    }

    [Fact]
    public void PaneColumnLayoutCalculator_SupportsFiveColumnRemoteLayoutWithPermissionsColumn()
    {
        // v1.1.27: 5-column remote pane reserves exact space for Permissions column and gives remaining maximum width to Name!
        var w = PaneColumnLayoutCalculator.Compute(
            availablePaneWidth: 960,
            measuredNameWidth: 200,
            measuredSizeWidth: 90,
            measuredModifiedWidth: 136,
            measuredTypeWidth: 74,
            minNameWidth: 160,
            minSizeWidth: 76,
            minModifiedWidth: 122,
            minTypeWidth: 68,
            maxNameExpansionWidth: 1200,
            measuredPermissionsWidth: 124,
            minPermissionsWidth: 96);

        Assert.Equal(124, w.PermissionsWidth);
        Assert.Equal(960 - (90 + 136 + 74 + 124), w.NameWidth);
    }

    [Fact]
    public void PaneColumnLayoutCalculator_PrioritizesAllColumnsVisibleInsideViewportEvenWithVeryLongFilenames()
    {
        // v1.1.28: Both 4-column local pane and 5-column remote pane MUST keep every auxiliary column visible
        // inside the pane width even when filenames are extremely long (no default horizontal overflow!).
        var local = PaneColumnLayoutCalculator.Compute(
            availablePaneWidth: 640,
            measuredNameWidth: 1400,
            measuredSizeWidth: 88,
            measuredModifiedWidth: 136,
            measuredTypeWidth: 72,
            minNameWidth: 120,
            minSizeWidth: 76,
            minModifiedWidth: 122,
            minTypeWidth: 68);
        Assert.Equal(88, local.SizeWidth);
        Assert.Equal(136, local.ModifiedWidth);
        Assert.Equal(72, local.TypeWidth);
        Assert.Equal(640 - (88 + 136 + 72), local.NameWidth);
        Assert.Equal(640, local.NameWidth + local.SizeWidth + local.ModifiedWidth + local.TypeWidth);

        var remote = PaneColumnLayoutCalculator.Compute(
            availablePaneWidth: 720,
            measuredNameWidth: 1800,
            measuredSizeWidth: 88,
            measuredModifiedWidth: 136,
            measuredTypeWidth: 72,
            minNameWidth: 120,
            minSizeWidth: 76,
            minModifiedWidth: 122,
            minTypeWidth: 68,
            measuredPermissionsWidth: 126,
            minPermissionsWidth: 96);
        Assert.Equal(126, remote.PermissionsWidth);
        Assert.Equal(720 - (88 + 136 + 72 + 126), remote.NameWidth);
        Assert.Equal(720, remote.NameWidth + remote.SizeWidth + remote.ModifiedWidth + remote.TypeWidth + remote.PermissionsWidth);
    }

    [Fact]
    public async Task FtpTransferEngine_SmartAutoConnect_MidConnectProtPFailure_BlocksUnconsentedPlaintextAndOrdersEncryptedFirstOnCustomPort()
    {
        // P1-01 & P2-01 (v1.1.29):
        // 1) Custom port (e.g. 2121) MUST order ALL encrypted candidates (Explicit AutoPassive/PASV + Implicit AutoPassive/PASV) BEFORE Plain FTP!
        var p2121 = FtpTransferEngine.BuildAutoConnectCandidates(2121);
        Assert.Equal(6, p2121.Count);
        Assert.Equal(FluentFTP.FtpEncryptionMode.Explicit, p2121[0].EncryptionMode);
        Assert.Equal(FluentFTP.FtpEncryptionMode.Explicit, p2121[1].EncryptionMode);
        Assert.Equal(FluentFTP.FtpEncryptionMode.Implicit, p2121[2].EncryptionMode);
        Assert.Equal(FluentFTP.FtpDataConnectionType.AutoPassive, p2121[2].DataConnectionType);
        Assert.Equal(FluentFTP.FtpEncryptionMode.Implicit, p2121[3].EncryptionMode);
        Assert.Equal(FluentFTP.FtpDataConnectionType.PASV, p2121[3].DataConnectionType);
        Assert.Equal(FluentFTP.FtpEncryptionMode.None, p2121[4].EncryptionMode);
        Assert.Equal(FluentFTP.FtpEncryptionMode.None, p2121[5].EncryptionMode);

        // 2) Simulated FluentFTP Connect() throwing AFTER auth (e.g. during PBSZ/PROT P) -> MUST NEVER advance to Plain FTP without explicit approval!
        var p21 = FtpTransferEngine.BuildAutoConnectCandidates(21);
        var attempted = new List<FluentFTP.FtpEncryptionMode>();
        await Assert.ThrowsAsync<IOException>(async () =>
            await FtpTransferEngine.SelectWorkingAutoCandidateAsync(
                p21,
                tryConnectAndLoginAsync: (cand, _) =>
                {
                    attempted.Add(cand.EncryptionMode);
                    if (cand.EncryptionMode != FluentFTP.FtpEncryptionMode.None)
                    {
                        throw new IOException("534 PROT P failed after authentication");
                    }
                    return Task.CompletedTask;
                },
                verifyListingAsync: (_, _) => Task.CompletedTask,
                CancellationToken.None,
                confirmPlaintextFallback: null));
        Assert.DoesNotContain(FluentFTP.FtpEncryptionMode.None, attempted);
        Assert.Equal(2, attempted.Count);
    }

    [Fact]
    public void FtpTransferEngine_ValidateAutoConnectListingOutcome_AcceptsPasvRecoveryAfterEpsvRejection()
    {
        // P2-01 (v1.1.29): IPv4 AutoPassive tries EPSV (500/502/522), recovers with PASV (227) + 150 + 226 -> MUST succeed!
        FtpTransferEngine.ValidateAutoConnectListingOutcome(
            new[]
            {
                ("500", "EPSV not understood"),
                ("227", "Entering Passive Mode (192,0,2,10,195,80)"),
                ("150", "Opening ASCII mode data connection for file list"),
                ("226", "Transfer complete")
            },
            "226", "Transfer complete", itemCount: 3, isConnected: true);

        // MLSD rejected -> LIST succeeds with 150 -> 250 -> MUST succeed!
        FtpTransferEngine.ValidateAutoConnectListingOutcome(
            new[]
            {
                ("502", "MLSD command not implemented"),
                ("227", "Entering Passive Mode (192,0,2,10,195,81)"),
                ("150", "Here comes the directory listing"),
                ("250", "Directory send OK")
            },
            "250", "Directory send OK", itemCount: 0, isConnected: true);

        // 550 Permission denied followed by CWD restore 250 (NO 150/226) -> MUST STILL FAIL!
        Assert.Throws<IOException>(() => FtpTransferEngine.ValidateAutoConnectListingOutcome(
            new[]
            {
                ("500", "EPSV not understood"),
                ("227", "Entering Passive Mode"),
                ("550", "Permission denied"),
                ("250", "CWD command successful")
            },
            "250", "CWD command successful", itemCount: 0, isConnected: true));
    }

    [Fact]
    public void DefaultRecycleBinService_XdgTrashPreservesHardLinkPermissionsWhileEnforcing0700TrashAnd0600Info()
    {
        // P2-02 (v1.1.29): Moving one hard link from a 0700 private directory to XDG Trash MUST NOT modify
        // the shared inode's mode (unselected hard link keeps 0644), while Trash/files/info remain 0700 and .trashinfo 0600!
        if (OperatingSystem.IsWindows()) return;

        string privateParent = Path.Combine(_tempRoot, "v1129_hl_private_0700");
        string siblingDir = Path.Combine(_tempRoot, "v1129_hl_sibling");
        string trashDir = Path.Combine(_tempRoot, "v1129_hl_trash");
        Directory.CreateDirectory(privateParent);
        Directory.CreateDirectory(siblingDir);

        string targetLink = Path.Combine(privateParent, "selected.txt");
        string unselectedLink = Path.Combine(siblingDir, "keep_hardlink.txt");
        File.WriteAllText(targetLink, "shared-inode-data", Encoding.UTF8);

        const UnixFileMode mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        const UnixFileMode mode0644 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        File.SetUnixFileMode(privateParent, mode0700);
        File.SetUnixFileMode(targetLink, mode0644);

        using (var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln", $"\"{targetLink}\" \"{unselectedLink}\"")
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        }))
        {
            Assert.NotNull(proc);
            proc!.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode);
        }

        var svc = new DefaultRecycleBinService { TrashDirectoryOverrideForTest = trashDir };
        svc.MoveToRecycleBin(targetLink);

        Assert.False(File.Exists(targetLink));
        Assert.True(File.Exists(unselectedLink));
        Assert.Equal(mode0644, File.GetUnixFileMode(unselectedLink));

        const UnixFileMode groupOtherMask =
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(trashDir) & groupOtherMask);
        Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(Path.Combine(trashDir, "files")) & groupOtherMask);
        Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(Path.Combine(trashDir, "info")) & groupOtherMask);
        Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(Path.Combine(trashDir, "info", "selected.txt.trashinfo")) & groupOtherMask);
    }

    [Fact]
    public async Task FtpTransferEngine_ChangePermissionsCore_AppliesPostOrderOnRecursive000AndReportsListingDenial()
    {
        // P2-03 (v1.1.29):
        // 1) Recursive CHMOD 000 on a tree MUST chmod descendants BEFORE parent directories so parent never loses r/x prematurely!
        var liveModes = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["/app"] = 755,
            ["/app/sub"] = 755,
            ["/app/sub/a.txt"] = 644,
            ["/app/root.txt"] = 644
        };
        var tree = new Dictionary<string, FluentFTP.FtpListItem[]>(StringComparer.Ordinal)
        {
            ["/app"] = new[]
            {
                new FluentFTP.FtpListItem { Name = "sub", FullName = "/app/sub", Type = FluentFTP.FtpObjectType.Directory },
                new FluentFTP.FtpListItem { Name = "root.txt", FullName = "/app/root.txt", Type = FluentFTP.FtpObjectType.File }
            },
            ["/app/sub"] = new[]
            {
                new FluentFTP.FtpListItem { Name = "a.txt", FullName = "/app/sub/a.txt", Type = FluentFTP.FtpObjectType.File }
            }
        };

        var order = new List<string>();
        var res000 = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/app", "app", IsDirectory: true, Size: 0) },
            decimalOctalMode: 0,
            recursive: true,
            applyToFiles: true,
            applyToDirectories: true,
            listDirectoryAsync: (dir, _) =>
            {
                // Enforce real POSIX semantics: if directory already lost owner r+x, listing MUST fail!
                int mode = liveModes[dir];
                int owner = (mode / 100) % 10;
                if ((owner & 5) != 5) throw new IOException($"550 Permission denied listing {dir}");
                return Task.FromResult(tree[dir]);
            },
            setPermissionsAsync: (path, mode, _) =>
            {
                liveModes[path] = mode;
                order.Add(path);
                return Task.CompletedTask;
            },
            log: null,
            CancellationToken.None);

        Assert.Equal(4, res000.SucceededCount);
        Assert.Equal(0, res000.FailedCount);
        Assert.All(liveModes.Values, m => Assert.Equal(0, m));
        Assert.True(order.IndexOf("/app/sub/a.txt") < order.IndexOf("/app/sub"));
        Assert.True(order.IndexOf("/app/sub") < order.IndexOf("/app"));
        Assert.True(order.IndexOf("/app/root.txt") < order.IndexOf("/app"));

        // 2) If listing a directory fails (e.g. 550 Permission denied), FailedCount MUST be > 0 (NEVER silently succeed with 0 failures)!
        var resDenied = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/locked", "locked", IsDirectory: true, Size: 0) },
            decimalOctalMode: 600,
            recursive: true,
            applyToFiles: true,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => throw new IOException("550 Permission denied"),
            setPermissionsAsync: (_, _, _) => Task.CompletedTask,
            log: null,
            CancellationToken.None);
        Assert.Equal(0, resDenied.SucceededCount);
        Assert.Equal(1, resDenied.FailedCount);
        Assert.Single(resDenied.Errors);
    }

    [Fact]
    public async Task FtpTransferEngine_ChangePermissionsCore_SkipsDirectlySelectedAndLiveDetectedSymlinksAndPreservesSpecialBits()
    {
        // P2-04 & P2-05 (v1.1.29):
        // 1) Directly selected symlink (IsSymlink=true) AND live-detected symlink (checkIsSymlinkAsync=true) MUST be skipped!
        // 2) Non-special mode change (applySpecialBits=false) MUST preserve target's existing sticky/setuid/setgid bits!
        var targets = new[]
        {
            new RemoteSelectionTarget("/site/direct_link", "direct_link", IsDirectory: false, Size: 0, IsSymlink: true),
            new RemoteSelectionTarget("/site/raced_link", "raced_link", IsDirectory: false, Size: 0, IsSymlink: false),
            new RemoteSelectionTarget("/site/shared_tmp", "shared_tmp", IsDirectory: true, Size: 0, IsSymlink: false, KnownSpecialBits: 1)
        };

        var applied = new List<(string Path, int Mode, int? KnownSpecial)>();
        var res = await FtpTransferEngine.ChangePermissionsCoreAsync(
            targets,
            decimalOctalMode: 777,
            recursive: false,
            applyToFiles: true,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => Task.FromResult(Array.Empty<FluentFTP.FtpListItem>()),
            setPermissionsAsync: (p, m, ks, _) =>
            {
                applied.Add((p, m, ks));
                return Task.CompletedTask;
            },
            log: null,
            CancellationToken.None,
            checkIsSymlinkAsync: (p, _) => Task.FromResult(p == "/site/raced_link"),
            applySpecialBits: false);

        Assert.Equal(1, res.SucceededCount);
        Assert.Equal(0, res.FailedCount);
        Assert.Equal(2, res.SkippedSymlinkCount);
        Assert.Single(applied);
        Assert.Equal(("/site/shared_tmp", 777, (int?)1), applied[0]);

        // P2-05: ResolveEffectivePermissions preserves sticky bit (1777 -> 1755) when applySpecialBits=false,
        // and updates special bits explicitly (1777 -> 0755 or 4755) when applySpecialBits=true!
        var preserved = RemotePermissionHelper.ResolveEffectivePermissions(new RemotePermissions(7, 5, 5, 0), existingSpecialBits: 1, applySpecialBits: false);
        Assert.Equal(1755, preserved.DecimalOctalMode);
        Assert.True(preserved.StickyBit);
        Assert.Equal("1755 (rwxr-xr-t)", preserved.FormatDisplay());

        var clearedExplicit = RemotePermissionHelper.ResolveEffectivePermissions(new RemotePermissions(7, 5, 5, 0), existingSpecialBits: 1, applySpecialBits: true);
        Assert.Equal(755, clearedExplicit.DecimalOctalMode);
        Assert.False(clearedExplicit.StickyBit);

        var setuidExplicit = RemotePermissionHelper.ResolveEffectivePermissions(new RemotePermissions(7, 5, 5, 4), existingSpecialBits: 0, applySpecialBits: true);
        Assert.Equal(4755, setuidExplicit.DecimalOctalMode);
        Assert.True(setuidExplicit.SetUid);
        Assert.Equal("4755 (rwsr-xr-x)", setuidExplicit.FormatDisplay());
    }

    [Fact]
    public void PaneColumnLayoutCalculator_CompactsAuxiliaryExcessOnNarrowPanesBeforeFallingBackToMinimums()
    {
        // P2-06 (v1.1.29): When pane is moderately narrow (470px), excess width in auxiliary columns compacts cleanly
        // so all 5 columns still fit inside 470px; when ultra-narrow (318px), minimum readable column widths are preserved!
        var moderate = PaneColumnLayoutCalculator.Compute(
            availablePaneWidth: 470,
            measuredNameWidth: 260,
            measuredSizeWidth: 110,
            measuredModifiedWidth: 165,
            measuredTypeWidth: 95,
            minNameWidth: 100,
            minSizeWidth: 66,
            minModifiedWidth: 108,
            minTypeWidth: 56,
            measuredPermissionsWidth: 150,
            minPermissionsWidth: 92);
        Assert.Equal(470, moderate.NameWidth + moderate.SizeWidth + moderate.ModifiedWidth + moderate.TypeWidth + moderate.PermissionsWidth);
        Assert.True(moderate.PermissionsWidth >= 92);

        var ultraNarrow = PaneColumnLayoutCalculator.Compute(
            availablePaneWidth: 318,
            measuredNameWidth: 260,
            measuredSizeWidth: 110,
            measuredModifiedWidth: 165,
            measuredTypeWidth: 95,
            minNameWidth: 100,
            minSizeWidth: 66,
            minModifiedWidth: 108,
            minTypeWidth: 56,
            measuredPermissionsWidth: 150,
            minPermissionsWidth: 92);
        Assert.Equal(100, ultraNarrow.NameWidth);
        Assert.Equal(66, ultraNarrow.SizeWidth);
        Assert.Equal(108, ultraNarrow.ModifiedWidth);
        Assert.Equal(56, ultraNarrow.TypeWidth);
        Assert.Equal(92, ultraNarrow.PermissionsWidth);
    }

    [Fact]
    public void FtpTransferEngine_NormalizeFluentFtpLastRepliesChronological_HandlesActualNewestFirstFtpRepliesAndRejectsErrors()
    {
        // P1-01 (v1.1.30): FluentFTP 52.1.0 stores LastReplies in NEWEST-FIRST order (index 0 is latest reply!).
        // 1) Actual loopback MLSD trace reported in review: newest-first [226, 125, 229, 200] -> chronological [200, 229, 125, 226] -> MUST SUCCEED!
        var mlsdNewestFirst = new[]
        {
            new FluentFTP.FtpReply { Code = "226", Message = "Transfer complete." },
            new FluentFTP.FtpReply { Code = "125", Message = "Data connection already open; Transfer starting." },
            new FluentFTP.FtpReply { Code = "229", Message = "Entering Extended Passive Mode (|||51234|)" },
            new FluentFTP.FtpReply { Code = "200", Message = "Type set to A." }
        };
        var mlsdChrono = FtpTransferEngine.NormalizeFluentFtpLastRepliesChronological(mlsdNewestFirst);
        Assert.Equal(new[] { "200", "229", "125", "226" }, mlsdChrono.Select(r => r.Code).ToArray());
        FtpTransferEngine.ValidateAutoConnectListingOutcome(mlsdChrono, "226", "Transfer complete.", itemCount: 2, isConnected: true);

        // 2) EPSV rejected -> PASV recovered -> 150 -> 226 (newest-first!) -> MUST SUCCEED!
        var pasvRecoveryNewestFirst = new[]
        {
            new FluentFTP.FtpReply { Code = "226", Message = "Directory send OK." },
            new FluentFTP.FtpReply { Code = "150", Message = "Here comes the directory listing." },
            new FluentFTP.FtpReply { Code = "227", Message = "Entering Passive Mode (127,0,0,1,195,80)" },
            new FluentFTP.FtpReply { Code = "500", Message = "EPSV not understood." },
            new FluentFTP.FtpReply { Code = "200", Message = "Type set to A." }
        };
        var pasvChrono = FtpTransferEngine.NormalizeFluentFtpLastRepliesChronological(pasvRecoveryNewestFirst);
        FtpTransferEngine.ValidateAutoConnectListingOutcome(pasvChrono, "226", "Directory send OK.", itemCount: 0, isConnected: true);

        // 3) Permission denied 550 followed by CWD restore 250 (newest-first: [250, 550, 227]) -> MUST FAIL!
        var deniedNewestFirst = new[]
        {
            new FluentFTP.FtpReply { Code = "250", Message = "CWD command successful." },
            new FluentFTP.FtpReply { Code = "550", Message = "Permission denied." },
            new FluentFTP.FtpReply { Code = "227", Message = "Entering Passive Mode." }
        };
        var deniedChrono = FtpTransferEngine.NormalizeFluentFtpLastRepliesChronological(deniedNewestFirst);
        Assert.Throws<IOException>(() =>
            FtpTransferEngine.ValidateAutoConnectListingOutcome(deniedChrono, "250", "CWD command successful.", itemCount: 0, isConnected: true));

        // 4) Aborted data transfer (newest-first: [426, 150, 227]) -> MUST FAIL!
        var abortedNewestFirst = new[]
        {
            new FluentFTP.FtpReply { Code = "426", Message = "Failure writing network stream." },
            new FluentFTP.FtpReply { Code = "150", Message = "Opening ASCII mode data connection." },
            new FluentFTP.FtpReply { Code = "227", Message = "Entering Passive Mode." }
        };
        var abortedChrono = FtpTransferEngine.NormalizeFluentFtpLastRepliesChronological(abortedNewestFirst);
        Assert.Throws<IOException>(() =>
            FtpTransferEngine.ValidateAutoConnectListingOutcome(abortedChrono, "426", "Failure writing network stream.", itemCount: 0, isConnected: true));
    }

    [Fact]
    public async Task SftpRemoteStorageClient_InspectPathSegmentsWithoutFollowing_DetectsLeafAndParentSymlinksAndUncertainEntries()
    {
        // P2-01 (v1.1.30): InspectPathSegmentsWithoutFollowingAsync walks READDIR entries from "/" to leaf
        // without calling REALPATH, detecting both leaf symlinks and intermediate parent symlinks!
        var dirs = new Dictionary<string, IReadOnlyList<(string Name, bool IsSymlink, bool IsDirectory, string Entry)>>(StringComparer.Ordinal)
        {
            ["/"] = new[]
            {
                ("var", false, true, "dir:var"),
                ("sym_parent", true, true, "link:sym_parent")
            },
            ["/var"] = new[]
            {
                ("www", false, true, "dir:www"),
                ("leaf_link", true, false, "link:leaf_link"),
                ("dup", false, false, "file:dup1"),
                ("dup", false, false, "file:dup2")
            },
            ["/var/www"] = new[]
            {
                ("index.php", false, false, "file:index.php")
            }
        };

        Task<IReadOnlyList<(string Name, bool IsSymlink, bool IsDirectory, string Entry)>> ListDir(string p, CancellationToken _)
        {
            if (p == "/err") throw new IOException("permission denied");
            return Task.FromResult(dirs.TryGetValue(p, out var list) ? list : Array.Empty<(string, bool, bool, string)>());
        }

        // 1) Normal file with non-symlink parents -> RegularEntry
        var (stOk, entryOk, errOk) = await SftpRemoteStorageClient.InspectPathSegmentsWithoutFollowingAsync("/var/www/index.php", ListDir, CancellationToken.None);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.RegularEntry, stOk);
        Assert.Equal("file:index.php", entryOk);
        Assert.Null(errOk);

        // 2) Leaf replaced with symlink -> SymbolicLink (NEVER resolves target!)
        var (stLeafLink, _, _) = await SftpRemoteStorageClient.InspectPathSegmentsWithoutFollowingAsync("/var/leaf_link", ListDir, CancellationToken.None);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.SymbolicLink, stLeafLink);

        // 3) Intermediate parent replaced with symlink -> SymbolicLink (stops at /sym_parent!)
        var (stParentLink, _, _) = await SftpRemoteStorageClient.InspectPathSegmentsWithoutFollowingAsync("/sym_parent/secret.txt", ListDir, CancellationToken.None);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.SymbolicLink, stParentLink);

        // 4) Ambiguous duplicate name -> Ambiguous (reported as error, NOT disguised as symlink!)
        var (stDup, _, errDup) = await SftpRemoteStorageClient.InspectPathSegmentsWithoutFollowingAsync("/var/dup", ListDir, CancellationToken.None);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.Ambiguous, stDup);
        Assert.False(string.IsNullOrWhiteSpace(errDup));

        // 5) Missing entry -> NotFound
        var (stMissing, _, _) = await SftpRemoteStorageClient.InspectPathSegmentsWithoutFollowingAsync("/var/www/missing.php", ListDir, CancellationToken.None);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.NotFound, stMissing);
    }

    [Fact]
    public async Task FtpTransferEngine_ChangePermissionsCore_ChecksSubdirectorySymlinkBeforeDescendingRecursively()
    {
        // P2-01 (v1.1.30): Even if a child directory appeared as a normal Directory during parent listing,
        // if it becomes a symlink before recursion descends into it, ChangePermissionsCoreAsync MUST skip it
        // without listing or modifying its target!
        var listedDirs = new List<string>();
        var chmodPaths = new List<string>();

        var tree = new Dictionary<string, FluentFTP.FtpListItem[]>(StringComparer.Ordinal)
        {
            ["/app"] = new[]
            {
                new FluentFTP.FtpListItem { Name = "raced_sub", FullName = "/app/raced_sub", Type = FluentFTP.FtpObjectType.Directory },
                new FluentFTP.FtpListItem { Name = "safe.txt", FullName = "/app/safe.txt", Type = FluentFTP.FtpObjectType.File }
            },
            ["/app/raced_sub"] = new[]
            {
                new FluentFTP.FtpListItem { Name = "outside_secret.txt", FullName = "/app/raced_sub/outside_secret.txt", Type = FluentFTP.FtpObjectType.File }
            }
        };

        var res = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/app", "app", IsDirectory: true, Size: 0) },
            decimalOctalMode: 755,
            recursive: true,
            applyToFiles: true,
            applyToDirectories: true,
            listDirectoryAsync: (d, _) =>
            {
                listedDirs.Add(d);
                return Task.FromResult(tree.GetValueOrDefault(d, Array.Empty<FluentFTP.FtpListItem>()));
            },
            setPermissionsAsync: (p, _, _, _) =>
            {
                chmodPaths.Add(p);
                return Task.CompletedTask;
            },
            log: null,
            CancellationToken.None,
            checkIsSymlinkAsync: (p, _) => Task.FromResult(p == "/app/raced_sub"));

        Assert.Equal(2, res.SucceededCount); // /app/safe.txt + /app
        Assert.Equal(0, res.FailedCount);
        Assert.Equal(1, res.SkippedSymlinkCount);
        Assert.DoesNotContain("/app/raced_sub", listedDirs);
        Assert.DoesNotContain("/app/raced_sub", chmodPaths);
        Assert.DoesNotContain("/app/raced_sub/outside_secret.txt", chmodPaths);
    }

    [Fact]
    public void RemotePermissionHelper_ResolveFtpSiteChmodModeArg_PreservesVerifiedSpecialBitsAndAbortsWhenUnknown()
    {
        // P2-02 (v1.1.30):
        // 1) Preserving special bits (applySpecialBits=false) when existing special bits are UNKNOWN (null) MUST abort (throw InvalidOperationException)
        //    so sticky bit / setuid / setgid can never be silently wiped to 0!
        var req755 = new RemotePermissions(7, 5, 5, 0);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            RemotePermissionHelper.ResolveFtpSiteChmodModeArg(req755, applySpecialBits: false, resolvedExistingSpecialBits: null, "/shared_tmp"));
        Assert.Contains("特殊権限", ex.Message);

        // 2) Preserving special bits when LIST verified sticky bit (1) -> keeps "1755"!
        Assert.Equal("1755", RemotePermissionHelper.ResolveFtpSiteChmodModeArg(req755, applySpecialBits: false, resolvedExistingSpecialBits: 1, "/shared_tmp"));

        // 3) Preserving special bits when LIST verified zero special bits (0) -> emits standard 3-digit "755"!
        Assert.Equal("755", RemotePermissionHelper.ResolveFtpSiteChmodModeArg(req755, applySpecialBits: false, resolvedExistingSpecialBits: 0, "/normal_dir"));

        // 4) Explicit special-bit mode (applySpecialBits=true) always emits explicit 4-digit mode even if prior bits were unknown!
        Assert.Equal("0755", RemotePermissionHelper.ResolveFtpSiteChmodModeArg(req755, applySpecialBits: true, resolvedExistingSpecialBits: null, "/shared_tmp"));
        Assert.Equal("1777", RemotePermissionHelper.ResolveFtpSiteChmodModeArg(new RemotePermissions(7, 7, 7, 1), applySpecialBits: true, resolvedExistingSpecialBits: null, "/shared_tmp"));
    }

    [Fact]
    public async Task FtpRemoteStorageClient_ProbeFtpEntryForChmodCore_UsesFlaglessListToDetectSymlinksAndSticky1777EvenWhenListAFails()
    {
        // P2-01 & P2-02 (v1.1.31):
        // Simulate exact loopback FTP server behavior from review:
        // - LIST -a (ForceList | AllFiles) returns 550 error
        // - Flagless LIST (ForceList) succeeds and returns:
        //   * symlink reported as Link (even if MLSD would report File)
        //   * sticky directory with 1777 ("drwxrwxrwt")
        //   * file without mode -> LiveSpecialBits == null (NEVER silently 0!)
        // - Cache ensures 100 files in the same folder only issue 1 flagless LIST call!
        var optionsCalled = new List<FluentFTP.FtpListOption>();
        var cache = new FtpRemoteStorageClient.FtpChmodDirCache();

        Task<FluentFTP.FtpListItem[]> FakeListAsync(string parentDir, FluentFTP.FtpListOption opt, CancellationToken _)
        {
            optionsCalled.Add(opt);
            if (opt.HasFlag(FluentFTP.FtpListOption.AllFiles))
            {
                throw new IOException("550 LIST -a not supported");
            }
            return Task.FromResult(new[]
            {
                new FluentFTP.FtpListItem { Name = "sym_target", Type = FluentFTP.FtpObjectType.Link, RawPermissions = "lrwxrwxrwx" },
                new FluentFTP.FtpListItem { Name = "shared_tmp", Type = FluentFTP.FtpObjectType.Directory, RawPermissions = "drwxrwxrwt", Chmod = 1777 },
                new FluentFTP.FtpListItem { Name = "no_mode.txt", Type = FluentFTP.FtpObjectType.File, RawPermissions = "", Chmod = 0 }
            });
        }

        // 1) Symlink MUST be detected via flagless LIST (so even applySpecialBits=true skips it!)
        var symRes = await FtpRemoteStorageClient.ProbeFtpEntryForChmodCoreAsync("/sym_target", FakeListAsync, CancellationToken.None, cache);
        Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.SymbolicLink, symRes.Status);

        // 2) Sticky 1777 directory MUST return LiveSpecialBits == 1 via flagless LIST (and reuse cache with 0 extra LIST calls!)
        var stickyRes = await FtpRemoteStorageClient.ProbeFtpEntryForChmodCoreAsync("/shared_tmp", FakeListAsync, CancellationToken.None, cache);
        Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.RegularEntry, stickyRes.Status);
        Assert.Equal(1, stickyRes.LiveSpecialBits);

        // 3) Entry with no UNIX mode MUST return LiveSpecialBits == null (never 0)
        var noModeRes = await FtpRemoteStorageClient.ProbeFtpEntryForChmodCoreAsync("/no_mode.txt", FakeListAsync, CancellationToken.None, cache);
        Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.RegularEntry, noModeRes.Status);
        Assert.Null(noModeRes.LiveSpecialBits);

        // All 3 items in "/" shared ONE single flagless LIST call!
        Assert.Single(optionsCalled);
        Assert.Equal(FluentFTP.FtpListOption.ForceList, optionsCalled[0]);

        // 4) If BOTH ForceList and ForceList|AllFiles fail, status MUST be Unverifiable (never silently RegularEntry!)
        var failRes = await FtpRemoteStorageClient.ProbeFtpEntryForChmodCoreAsync(
            "/blocked/item.txt",
            (_, _, _) => throw new IOException("502 LIST disabled"),
            CancellationToken.None);
        Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.Unverifiable, failRes.Status);
        Assert.False(string.IsNullOrWhiteSpace(failRes.ErrorMessage));
    }

    [Fact]
    public async Task SftpRemoteStorageClient_InspectPathSegmentsWithoutFollowing_DistinguishesPermissionAndIoErrorsFromSymlinks()
    {
        // P2-03 (v1.1.31): Ancestor directory permission denial and I/O errors MUST return PermissionDenied / CommunicationError
        // with clear diagnostic messages — NEVER SymbolicLink!
        var (stPerm, _, errPerm) = await SftpRemoteStorageClient.InspectPathSegmentsWithoutFollowingAsync<string>(
            "/restricted/sub/file.txt",
            (dir, _) =>
            {
                if (dir == "/") return Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(new[] { ("restricted", false, true, "dir:restricted") });
                throw new UnauthorizedAccessException("Permission denied on /restricted");
            },
            CancellationToken.None);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.PermissionDenied, stPerm);
        Assert.Contains("/restricted", errPerm ?? "");

        var (stIo, _, errIo) = await SftpRemoteStorageClient.InspectPathSegmentsWithoutFollowingAsync<string>(
            "/flaky/file.txt",
            (dir, _) =>
            {
                if (dir == "/") return Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(new[] { ("flaky", false, true, "dir:flaky") });
                throw new IOException("Connection reset by peer");
            },
            CancellationToken.None);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.CommunicationError, stIo);
        Assert.Contains("Connection reset", errIo ?? "");

        // Verify ChangePermissionsCoreAsync reports permission/IO error as FailedCount=1, SkippedSymlinkCount=0 (NOT symlink skip!)
        var coreRes = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/restricted/sub/file.txt", "file.txt", IsDirectory: false, Size: 10) },
            decimalOctalMode: 644,
            recursive: false,
            applyToFiles: true,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => Task.FromResult(Array.Empty<FluentFTP.FtpListItem>()),
            setPermissionsAsync: (_, _, _, _) => Task.CompletedTask,
            log: null,
            CancellationToken.None,
            checkIsSymlinkAsync: (_, _) => throw new RemoteProtocolRejectionException("550", errPerm!));

        Assert.Equal(0, coreRes.SucceededCount);
        Assert.Equal(1, coreRes.FailedCount);
        Assert.Equal(0, coreRes.SkippedSymlinkCount);
        Assert.Single(coreRes.Errors);
        Assert.Contains("/restricted", coreRes.Errors[0]);
    }

    [Fact]
    public async Task SftpRemoteStorageClient_BatchInspect1000FilesWithScopedCache_ListsEachParentOnlyOnce()
    {
        // P2-04 (v1.1.31): Inspecting 1,000 sibling files in /var/www with a scoped SftpDirectoryLookupCache
        // MUST call listDirNoFollowAsync ONLY 3 times total ("/", "/var", "/var/www") instead of 3,000 times (1,000,000+ scans)!
        var thousandFiles = Enumerable.Range(0, 1000)
            .Select(i => ($"file_{i:D4}.txt", false, false, $"entry_{i:D4}"))
            .ToList();

        var listCallsByDir = new Dictionary<string, int>(StringComparer.Ordinal);
        Task<IReadOnlyList<(string Name, bool IsSymlink, bool IsDirectory, string Entry)>> ListDir(string dir, CancellationToken _)
        {
            listCallsByDir[dir] = listCallsByDir.GetValueOrDefault(dir) + 1;
            return dir switch
            {
                "/" => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(new[] { ("var", false, true, "dir:var") }),
                "/var" => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(new[] { ("www", false, true, "dir:www") }),
                "/var/www" => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(thousandFiles),
                _ => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(Array.Empty<(string, bool, bool, string)>())
            };
        }

        var cache = new SftpRemoteStorageClient.SftpDirectoryLookupCache<string>();
        for (int i = 0; i < 1000; i++)
        {
            string p = $"/var/www/file_{i:D4}.txt";
            // Simulate BOTH pre-check AND pre-SetAttributes check per file (2,000 checks total!)
            var (st1, e1, _) = await SftpRemoteStorageClient.InspectPathSegmentsWithoutFollowingAsync(p, ListDir, CancellationToken.None, cache);
            var (st2, e2, _) = await SftpRemoteStorageClient.InspectPathSegmentsWithoutFollowingAsync(p, ListDir, CancellationToken.None, cache);
            Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.RegularEntry, st1);
            Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.RegularEntry, st2);
            Assert.Equal($"entry_{i:D4}", e1);
            Assert.Equal(e1, e2);
        }

        Assert.Equal(1, listCallsByDir["/"]);
        Assert.Equal(1, listCallsByDir["/var"]);
        Assert.Equal(1, listCallsByDir["/var/www"]);
        Assert.Equal(3, listCallsByDir.Values.Sum());
    }

    [Fact]
    public async Task FtpTransferEngine_ChangePermissionsCore_SupportsCooperativeCancellationAndReportsAppliedAndUnprocessedCounts()
    {
        // P2-04 (v1.1.31): Canceling a batch CHMOD mid-way MUST stop immediately and report IsCanceled=true,
        // SucceededCount (already applied), and UnprocessedCount (remaining items)!
        var targets = Enumerable.Range(0, 10)
            .Select(i => new RemoteSelectionTarget($"/site/f{i}.txt", $"f{i}.txt", IsDirectory: false, Size: 10))
            .ToList();

        using var cts = new CancellationTokenSource();
        var applied = new List<string>();
        var res = await FtpTransferEngine.ChangePermissionsCoreAsync(
            targets,
            decimalOctalMode: 644,
            recursive: false,
            applyToFiles: true,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => Task.FromResult(Array.Empty<FluentFTP.FtpListItem>()),
            setPermissionsAsync: (path, _, _, token) =>
            {
                token.ThrowIfCancellationRequested();
                applied.Add(path);
                if (applied.Count == 3) cts.Cancel();
                return Task.CompletedTask;
            },
            log: null,
            cts.Token);

        Assert.True(res.IsCanceled);
        Assert.Equal(3, res.SucceededCount);
        Assert.Equal(0, res.FailedCount);
        Assert.Equal(7, res.UnprocessedCount);
        Assert.Equal(3, applied.Count);
    }

    [Fact]
    public async Task FtpRemoteStorageClient_ProbeFtpSingleTargetFreshCore_DetectsLiveStickyBitAndSymlinkChangesDespiteStaleCache()
    {
        // P2-01 (v1.1.32):
        // Even if the parent cache initially saw "/dir/item.sh" as 0755 (Special=0) and "/dir/shared" as 0755 (Special=0),
        // when another session adds sticky bit (1755) or replaces a file with a symlink mid-batch,
        // ProbeFtpSingleTargetFreshCoreAsync MUST observe the live server state (NOT the stale initial cache)!
        var cache = new FtpRemoteStorageClient.FtpChmodDirCache();
        bool serverMutated = false;
        var listPathsCalled = new List<string>();

        Task<FluentFTP.FtpListItem[]> FakeListAsync(string targetPath, FluentFTP.FtpListOption opt, CancellationToken _)
        {
            listPathsCalled.Add(targetPath);
            if (targetPath == "/dir/item.sh")
            {
                // Single-item LIST returns 1 fresh row with live sticky bit (1755)!
                return Task.FromResult(new[]
                {
                    new FluentFTP.FtpListItem
                    {
                        Name = "item.sh",
                        FullName = "/dir/item.sh",
                        Type = FluentFTP.FtpObjectType.File,
                        RawPermissions = serverMutated ? "-rwxr-xr-t" : "-rwxr-xr-x",
                        Chmod = serverMutated ? 1755 : 755
                    }
                });
            }
            if (targetPath == "/dir/swapped.txt")
            {
                // Single-item LIST shows target was replaced by a symlink!
                return Task.FromResult(new[]
                {
                    new FluentFTP.FtpListItem
                    {
                        Name = "swapped.txt",
                        FullName = "/dir/swapped.txt",
                        Type = FluentFTP.FtpObjectType.Link,
                        RawPermissions = "lrwxrwxrwx"
                    }
                });
            }
            if (targetPath == "/dir")
            {
                return Task.FromResult(new[]
                {
                    new FluentFTP.FtpListItem { Name = "item.sh", Type = FluentFTP.FtpObjectType.File, RawPermissions = "-rwxr-xr-x", Chmod = 755 },
                    new FluentFTP.FtpListItem { Name = "swapped.txt", Type = FluentFTP.FtpObjectType.File, RawPermissions = "-rw-r--r--", Chmod = 644 },
                    new FluentFTP.FtpListItem
                    {
                        Name = "shared",
                        Type = FluentFTP.FtpObjectType.Directory,
                        RawPermissions = serverMutated ? "drwxrwxrwt" : "drwxr-xr-x",
                        Chmod = serverMutated ? 1777 : 755
                    }
                });
            }
            return Task.FromResult(Array.Empty<FluentFTP.FtpListItem>());
        }

        // Seed parent cache before mutation (simulating initial batch pre-check)
        var initialItem = await FtpRemoteStorageClient.ProbeFtpEntryForChmodCoreAsync("/dir/item.sh", FakeListAsync, CancellationToken.None, cache);
        Assert.Equal(0, initialItem.LiveSpecialBits);
        var initialDir = await FtpRemoteStorageClient.ProbeFtpEntryForChmodCoreAsync("/dir/shared", FakeListAsync, CancellationToken.None, cache);
        Assert.Equal(0, initialDir.LiveSpecialBits);
        Assert.Single(listPathsCalled); // only "/dir"

        // Mid-batch external mutation on server!
        serverMutated = true;

        // 1) File: single-item LIST detects live sticky bit (1) -> preserving mode computes "1755", NOT stale "755"!
        var freshFile = await FtpRemoteStorageClient.ProbeFtpSingleTargetFreshCoreAsync("/dir/item.sh", FakeListAsync, CancellationToken.None, cache);
        Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.RegularEntry, freshFile.Status);
        Assert.Equal(1, freshFile.LiveSpecialBits);
        Assert.Equal("1755", RemotePermissionHelper.ResolveFtpSiteChmodModeArg(new RemotePermissions(7, 5, 5), applySpecialBits: false, freshFile.LiveSpecialBits, "/dir/item.sh"));

        // 2) Swapped symlink: single-item LIST detects SymbolicLink despite cached RegularEntry!
        var freshSym = await FtpRemoteStorageClient.ProbeFtpSingleTargetFreshCoreAsync("/dir/swapped.txt", FakeListAsync, CancellationToken.None, cache);
        Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.SymbolicLink, freshSym.Status);

        // 3) Directory: bypasses stale parent cache and detects live sticky bit (1) on /dir/shared!
        var freshDir = await FtpRemoteStorageClient.ProbeFtpSingleTargetFreshCoreAsync("/dir/shared", FakeListAsync, CancellationToken.None, cache);
        Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.RegularEntry, freshDir.Status);
        Assert.Equal(1, freshDir.LiveSpecialBits);
    }

    [Fact]
    public async Task SftpRemoteStorageClient_InspectAndVerifyFreshTargetForChmodCore_DetectsLiveSymlinkSwapAndAttributeUpdateWhileKeepingO1ParentReads()
    {
        // P2-01 (v1.1.32):
        // 1) Parent/ancestor READDIR is cached (O(1) parent reads across many files).
        // 2) Live single-item check detects updated special bits (e.g. sticky bit added mid-batch).
        // 3) Live single-item check detects OpenSSH REALPATH resolving to a different path (symlink swap mid-batch) and refuses!
        var dirReads = 0;
        var dirCache = new SftpRemoteStorageClient.SftpDirectoryLookupCache<string>();
        bool swappedToSymlink = false;

        Task<IReadOnlyList<(string Name, bool IsSymlink, bool IsDirectory, string Entry)>> ListDir(string dir, CancellationToken _)
        {
            dirReads++;
            return dir switch
            {
                "/" => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(new[] { ("app", false, true, "dir:app") }),
                "/app" => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(new[]
                {
                    ("a.txt", false, false, "old_mode:0644"),
                    ("b.txt", swappedToSymlink, false, swappedToSymlink ? "link:b" : "old_mode:0644")
                }),
                _ => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(Array.Empty<(string, bool, bool, string)>())
            };
        }

        // First file: live single-item returns updated attribute "live_mode:1644" at expected canonical path "/app/a.txt"
        var (stA, liveA, _) = await SftpRemoteStorageClient.InspectAndVerifyFreshTargetForChmodCoreAsync(
            "/app/a.txt",
            ListDir,
            (p, _) => Task.FromResult((true, false, "/app/a.txt", (string?)"live_mode:1644")),
            CancellationToken.None,
            dirCache);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.RegularEntry, stA);
        Assert.Equal("live_mode:1644", liveA);
        Assert.Equal(2, dirReads); // "/" + "/app"

        // Second file: mid-batch, /app/b.txt is replaced by a symlink pointing to /etc/shadow (REALPATH returns "/etc/shadow")!
        swappedToSymlink = true;
        var (stB, liveB, _) = await SftpRemoteStorageClient.InspectAndVerifyFreshTargetForChmodCoreAsync(
            "/app/b.txt",
            ListDir,
            (p, _) => Task.FromResult((true, false, "/etc/shadow", (string?)"target_attr")),
            CancellationToken.None,
            dirCache);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.SymbolicLink, stB);
        Assert.Null(liveB);
    }

    [Fact]
    public async Task SftpRemoteStorageClient_InspectPathSegmentsWithoutFollowing_DoesNotCacheTransientCommunicationErrorAndRecoversOnRetry()
    {
        // P2-02 (v1.1.32):
        // A transient communication error while listing a parent directory MUST NOT be cached;
        // once connectivity recovers, sibling files in the same parent MUST succeed cleanly!
        var cache = new SftpRemoteStorageClient.SftpDirectoryLookupCache<string>();
        int appListAttempts = 0;

        Task<IReadOnlyList<(string Name, bool IsSymlink, bool IsDirectory, string Entry)>> FlakyListDir(string dir, CancellationToken _)
        {
            if (dir == "/")
                return Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(new[] { ("app", false, true, "dir:app") });
            if (dir == "/app")
            {
                appListAttempts++;
                if (appListAttempts == 1)
                {
                    throw new IOException("Transient network reset");
                }
                return Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(new[]
                {
                    ("f1.txt", false, false, "entry:f1"),
                    ("f2.txt", false, false, "entry:f2")
                });
            }
            return Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(Array.Empty<(string, bool, bool, string)>());
        }

        // First item hits transient IO error -> CommunicationError (NOT cached!)
        var (st1, _, err1) = await SftpRemoteStorageClient.InspectPathSegmentsWithoutFollowingAsync("/app/f1.txt", FlakyListDir, CancellationToken.None, cache);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.CommunicationError, st1);
        Assert.Contains("Transient network reset", err1 ?? "");

        // Second item (or retry) after network recovers -> succeeds and populates cache!
        var (st2, entry2, _) = await SftpRemoteStorageClient.InspectPathSegmentsWithoutFollowingAsync("/app/f2.txt", FlakyListDir, CancellationToken.None, cache);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.RegularEntry, st2);
        Assert.Equal("entry:f2", entry2);
        Assert.Equal(2, appListAttempts);

        // Subsequent item reuses the now-cached successful listing (no 3rd READDIR!)
        var (st3, entry3, _) = await SftpRemoteStorageClient.InspectPathSegmentsWithoutFollowingAsync("/app/f1.txt", FlakyListDir, CancellationToken.None, cache);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.RegularEntry, st3);
        Assert.Equal("entry:f1", entry3);
        Assert.Equal(2, appListAttempts);
    }

    [Fact]
    public async Task FtpAndSftpRemoteStorageClients_ResetChmodOperationScopeCache_RecreatesCacheOnFreshInstanceAfterReconnect()
    {
        // P2-03 (v1.1.32):
        // After automatic reconnect replaces the client instance with a brand new one, calling ResetChmodOperationScopeCache()
        // (as well as BeginChmodOperationScope()) MUST create an active cache rather than silently remaining null!
        var ftpInfo = new FtpConnectionInfo("127.0.0.1", 21, "user", "pass", EncryptionOption.PlainFtp);
        await using var freshFtp = new FtpRemoteStorageClient(ftpInfo);
        Assert.False(freshFtp.HasActiveChmodCache);
        freshFtp.ResetChmodOperationScopeCache();
        Assert.True(freshFtp.HasActiveChmodCache);
        using (freshFtp.BeginChmodOperationScope())
        {
            Assert.True(freshFtp.HasActiveChmodCache);
        }
        Assert.False(freshFtp.HasActiveChmodCache);

        var sftpInfo = new FtpConnectionInfo("127.0.0.1", 22, "user", "pass", EncryptionOption.Sftp);
        await using var freshSftp = new SftpRemoteStorageClient(sftpInfo);
        Assert.False(freshSftp.HasActiveChmodCache);
        freshSftp.ResetChmodOperationScopeCache();
        Assert.True(freshSftp.HasActiveChmodCache);
        using (freshSftp.BeginChmodOperationScope())
        {
            Assert.True(freshSftp.HasActiveChmodCache);
        }
        Assert.False(freshSftp.HasActiveChmodCache);
    }

    [Fact]
    public async Task FtpTransferEngine_ChangePermissionsCore_ClassifiesInFlightCancelAsUncertainAndPreDispatchCancelAsUnprocessed()
    {
        // P2-04 (v1.1.32):
        // 1) Cancellation while awaiting reply after sending SITE CHMOD MUST classify that item as Uncertain (NOT Unprocessed)!
        var targets3 = new[]
        {
            new RemoteSelectionTarget("/site/a.php", "a.php", IsDirectory: false, Size: 10),
            new RemoteSelectionTarget("/site/b.php", "b.php", IsDirectory: false, Size: 20),
            new RemoteSelectionTarget("/site/c.php", "c.php", IsDirectory: false, Size: 30)
        };

        using var ctsInFlight = new CancellationTokenSource();
        var resUncertain = await FtpTransferEngine.ChangePermissionsCoreAsync(
            targets3,
            decimalOctalMode: 644,
            recursive: false,
            applyToFiles: true,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => Task.FromResult(Array.Empty<FluentFTP.FtpListItem>()),
            setPermissionsAsync: (path, _, _, token) =>
            {
                // Simulate server applied CHMOD, then user canceled while awaiting reply!
                ctsInFlight.Cancel();
                throw new OperationCanceledException(token);
            },
            log: null,
            ctsInFlight.Token);

        Assert.True(resUncertain.IsCanceled);
        Assert.Equal(0, resUncertain.SucceededCount);
        Assert.Equal(1, resUncertain.UncertainCount);
        Assert.NotNull(resUncertain.UncertainPaths);
        Assert.Single(resUncertain.UncertainPaths!);
        Assert.Equal("/site/a.php", resUncertain.UncertainPaths![0]);
        Assert.Equal(2, resUncertain.UnprocessedCount); // only b.php and c.php are unprocessed!

        // 2) Single-item in-flight cancel -> Succeeded=0, Uncertain=1, Unprocessed=0!
        using var ctsSingle = new CancellationTokenSource();
        var resSingleUncertain = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { targets3[0] },
            decimalOctalMode: 644,
            recursive: false,
            applyToFiles: true,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => Task.FromResult(Array.Empty<FluentFTP.FtpListItem>()),
            setPermissionsAsync: (path, _, _, token) =>
            {
                ctsSingle.Cancel();
                throw new RemoteChmodDispatchUncertainException(path);
            },
            log: null,
            ctsSingle.Token);
        Assert.True(resSingleUncertain.IsCanceled);
        Assert.Equal(0, resSingleUncertain.SucceededCount);
        Assert.Equal(1, resSingleUncertain.UncertainCount);
        Assert.Equal(0, resSingleUncertain.UnprocessedCount);

        // 3) Pre-dispatch cancel (during probe before SITE CHMOD is sent) -> Uncertain=0, Unprocessed=3!
        using var ctsPreDispatch = new CancellationTokenSource();
        var resPre = await FtpTransferEngine.ChangePermissionsCoreAsync(
            targets3,
            decimalOctalMode: 644,
            recursive: false,
            applyToFiles: true,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => Task.FromResult(Array.Empty<FluentFTP.FtpListItem>()),
            setPermissionsAsync: (path, _, _, _) =>
            {
                ctsPreDispatch.Cancel();
                throw new RemoteChmodCanceledBeforeDispatchException(path);
            },
            log: null,
            ctsPreDispatch.Token);
        Assert.True(resPre.IsCanceled);
        Assert.Equal(0, resPre.SucceededCount);
        Assert.Equal(0, resPre.UncertainCount);
        Assert.Equal(3, resPre.UnprocessedCount);
    }

    [Fact]
    public async Task FtpRemoteStorageClient_ProbeFtpSingleTargetFreshCore_NeverConfusesSameNamedChildFileInsideDirectoryWithDirectoryItself()
    {
        // P2-01 (v1.1.33):
        // Simulate an empty cache (e.g. right after reconnect) where directory "/shared" (mode 1755)
        // contains a single child file named "shared" ("/shared/shared", mode 0755).
        // 1) Even if targetIsDirectory is null AND cache is empty, LIST "/shared" returning "/shared/shared"
        //    MUST NOT match exactPath "/shared" -> falls back to parent LIST "/" and reads directory "/shared" (1755)!
        // 2) When targetIsDirectory == true, single-item LIST "/shared" MUST NOT even be called!
        var calledPaths = new List<string>();
        Task<FluentFTP.FtpListItem[]> FakeListAsync(string path, FluentFTP.FtpListOption opt, CancellationToken _)
        {
            calledPaths.Add(path);
            if (path == "/shared")
            {
                // RFC 959 LIST on a directory returns its child file "/shared/shared" (0755, NOT sticky!)
                return Task.FromResult(new[]
                {
                    new FluentFTP.FtpListItem
                    {
                        Name = "shared",
                        FullName = "/shared/shared",
                        Type = FluentFTP.FtpObjectType.File,
                        RawPermissions = "-rwxr-xr-x",
                        Chmod = 755
                    }
                });
            }
            if (path == "/")
            {
                return Task.FromResult(new[]
                {
                    new FluentFTP.FtpListItem
                    {
                        Name = "shared",
                        FullName = "/shared",
                        Type = FluentFTP.FtpObjectType.Directory,
                        RawPermissions = "drwxr-xr-t",
                        Chmod = 1755
                    }
                });
            }
            return Task.FromResult(Array.Empty<FluentFTP.FtpListItem>());
        }

        // Case A: empty cache + targetIsDirectory == null -> MatchesSingleItemListEntry rejects "/shared/shared" != "/shared" -> gets 1755!
        var resUnknownKind = await FtpRemoteStorageClient.ProbeFtpSingleTargetFreshCoreAsync("/shared", FakeListAsync, CancellationToken.None, cache: null, targetIsDirectory: null);
        Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.RegularEntry, resUnknownKind.Status);
        Assert.Equal(1, resUnknownKind.LiveSpecialBits);
        Assert.Equal("1755", RemotePermissionHelper.ResolveFtpSiteChmodModeArg(new RemotePermissions(7, 5, 5), applySpecialBits: false, resUnknownKind.LiveSpecialBits, "/shared"));

        // Case B: empty cache + targetIsDirectory == true -> skips single-item LIST "/shared" completely and reads parent "/" directly!
        calledPaths.Clear();
        var resKnownDir = await FtpRemoteStorageClient.ProbeFtpSingleTargetFreshCoreAsync("/shared", FakeListAsync, CancellationToken.None, cache: null, targetIsDirectory: true);
        Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.RegularEntry, resKnownDir.Status);
        Assert.Equal(1, resKnownDir.LiveSpecialBits);
        Assert.DoesNotContain("/shared", calledPaths);
        Assert.Contains("/", calledPaths);
    }

    [Fact]
    public async Task SftpRemoteStorageClient_InspectAndVerifyFreshTargetForChmodCore_BlocksParentDirectorySwappedToSymlinkAfterInitialScan()
    {
        // P2-02 (v1.1.33):
        // Initial READDIR sees "/app" as a normal directory. Before the first file's update runs,
        // "/app" is replaced with a symlink pointing to "/etc".
        // The live single-item check returns "/etc/target.conf" != verified normalized "/app/target.conf",
        // invalidates all ancestor caches ("/"), re-scans "/" -> detects "/app" is now a symlink -> blocks update!
        var dirCache = new SftpRemoteStorageClient.SftpDirectoryLookupCache<string>();
        bool parentSwappedToSymlink = false;

        Task<IReadOnlyList<(string Name, bool IsSymlink, bool IsDirectory, string Entry)>> ListDir(string dir, CancellationToken _)
        {
            return dir switch
            {
                "/" => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(new[]
                {
                    ("app", parentSwappedToSymlink, true, parentSwappedToSymlink ? "link:app->/etc" : "dir:app")
                }),
                "/app" => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(new[]
                {
                    ("target.conf", false, false, "file:target.conf")
                }),
                _ => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(Array.Empty<(string, bool, bool, string)>())
            };
        }

        // 1) Initial pre-check populates "/" and "/app" in dirCache while "/app" is still a normal dir
        var (preSt, _, _) = await SftpRemoteStorageClient.InspectPathSegmentsWithoutFollowingAsync("/app/target.conf", ListDir, CancellationToken.None, dirCache);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.RegularEntry, preSt);

        // 2) Before first update, "/app" is swapped to a symlink pointing to "/etc"
        parentSwappedToSymlink = true;

        // 3) Live check returns REALPATH "/etc/target.conf" -> MUST NOT adopt "/etc" as baseline! MUST detect SymbolicLink & refuse!
        var (verifySt, liveEntry, _) = await SftpRemoteStorageClient.InspectAndVerifyFreshTargetForChmodCoreAsync(
            "/app/target.conf",
            ListDir,
            (p, _) => Task.FromResult((true, false, "/etc/target.conf", (string?)"etc_target_attr")),
            CancellationToken.None,
            dirCache);

        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.SymbolicLink, verifySt);
        Assert.Null(liveEntry);
    }

    [Fact]
    public async Task SftpRemoteStorageClient_InspectAndVerifyFreshTargetForChmodCore_PreservesTrailingSpacesInFilenames()
    {
        // P2-03 (v1.1.33): Valid POSIX filename containing trailing space ("/app/report ") MUST match
        // when server returns identical canonical path "/app/report " (never stripped via .Trim()!).
        const string pathWithTrailingSpace = "/app/report ";
        Task<IReadOnlyList<(string Name, bool IsSymlink, bool IsDirectory, string Entry)>> ListDir(string dir, CancellationToken _)
            => dir switch
            {
                "/" => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(new[] { ("app", false, true, "dir:app") }),
                "/app" => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(new[] { ("report ", false, false, "file:report_space") }),
                _ => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(Array.Empty<(string, bool, bool, string)>())
            };

        var (status, entry, err) = await SftpRemoteStorageClient.InspectAndVerifyFreshTargetForChmodCoreAsync(
            pathWithTrailingSpace,
            ListDir,
            (p, _) => Task.FromResult((true, false, pathWithTrailingSpace, (string?)"live:report_space")),
            CancellationToken.None);

        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.RegularEntry, status);
        Assert.Equal("live:report_space", entry);
        Assert.Null(err);
    }

    [Fact]
    public async Task FtpRemoteStorageClient_ProbeFtpSingleTargetFreshCore_DetectsMidBatchSetGidChangeBetweenSiblingDirectoriesWhilePreCheckCachesParent()
    {
        // P2-01 (v1.1.34):
        // 1) Pre-check phase (ProbeFtpEntryForChmodCoreAsync) caches "/sites" so 50 sibling pre-checks issue ONLY 1 parent LIST!
        // 2) Update phase (ProbeFtpSingleTargetFreshCoreAsync) NEVER reuses a stale parent listing across sibling directories:
        //    if dir_b gains SetGID (0755 -> 2755) right after dir_a is updated, dir_b MUST compute "2755" (NOT stale "755")!
        bool dirBGainedSetGid = false;
        int parentListCalls = 0;

        Task<FluentFTP.FtpListItem[]> ListAsync(string path, FluentFTP.FtpListOption opt, CancellationToken _)
        {
            Assert.Equal("/sites", path);
            parentListCalls++;
            var list = new List<FluentFTP.FtpListItem>
            {
                new() { Name = "dir_a", FullName = "/sites/dir_a", Type = FluentFTP.FtpObjectType.Directory, RawPermissions = "drwxr-xr-x", Chmod = 755 },
                new()
                {
                    Name = "dir_b",
                    FullName = "/sites/dir_b",
                    Type = FluentFTP.FtpObjectType.Directory,
                    RawPermissions = dirBGainedSetGid ? "drwxr-sr-x" : "drwxr-xr-x",
                    Chmod = dirBGainedSetGid ? 2755 : 755
                }
            };
            for (int i = 0; i < 48; i++)
            {
                list.Add(new FluentFTP.FtpListItem { Name = $"dir_{i:D2}", FullName = $"/sites/dir_{i:D2}", Type = FluentFTP.FtpObjectType.Directory, RawPermissions = "drwxr-xr-x", Chmod = 755 });
            }
            return Task.FromResult(list.ToArray());
        }

        var cache = new FtpRemoteStorageClient.FtpChmodDirCache();
        // Pre-check 50 siblings -> ONLY 1 parent LIST call!
        for (int i = 0; i < 48; i++)
        {
            var pre = await FtpRemoteStorageClient.ProbeFtpEntryForChmodCoreAsync($"/sites/dir_{i:D2}", ListAsync, CancellationToken.None, cache);
            Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.RegularEntry, pre.Status);
        }
        var preA = await FtpRemoteStorageClient.ProbeFtpEntryForChmodCoreAsync("/sites/dir_a", ListAsync, CancellationToken.None, cache);
        var preB = await FtpRemoteStorageClient.ProbeFtpEntryForChmodCoreAsync("/sites/dir_b", ListAsync, CancellationToken.None, cache);
        Assert.Equal(0, preA.LiveSpecialBits);
        Assert.Equal(0, preB.LiveSpecialBits);
        Assert.Equal(1, parentListCalls);

        // Update dir_a -> fresh parent LIST sees 0
        var freshA = await FtpRemoteStorageClient.ProbeFtpSingleTargetFreshCoreAsync("/sites/dir_a", ListAsync, CancellationToken.None, cache, targetIsDirectory: true);
        Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.RegularEntry, freshA.Status);
        Assert.Equal(0, freshA.LiveSpecialBits);

        // Mid-batch (immediately after dir_a, well within 1ms!): external process sets SetGID (2755) on dir_b!
        dirBGainedSetGid = true;

        // Update dir_b -> MUST fetch fresh parent LIST and preserve SetGID (2755, NOT stale 755)!
        var freshB = await FtpRemoteStorageClient.ProbeFtpSingleTargetFreshCoreAsync("/sites/dir_b", ListAsync, CancellationToken.None, cache, targetIsDirectory: true);
        Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.RegularEntry, freshB.Status);
        Assert.Equal(2, freshB.LiveSpecialBits);
        Assert.Equal("2755", RemotePermissionHelper.ResolveFtpSiteChmodModeArg(new RemotePermissions(7, 5, 5), applySpecialBits: false, freshB.LiveSpecialBits, "/sites/dir_b"));
    }

    [Fact]
    public async Task FtpTransferEngine_ChangePermissionsCore_FilesOnlyRecursiveCancel_DoesNotCountOutOfScopeParentDirectoryAsUnprocessed()
    {
        // P3-01 (v1.1.33):
        // Under "Files only" (applyToFiles=true, applyToDirectories=false) on "/app" with 2 files ("a.txt", "b.txt"):
        // 1) If canceled right after BOTH files complete, UnprocessedCount MUST be 0 (parent "/app" is NOT an apply target!).
        // 2) If canceled right after the 1st file completes, UnprocessedCount MUST be 1 (only "b.txt", NOT "b.txt" + "/app" = 2!).
        var tree = new Dictionary<string, FluentFTP.FtpListItem[]>(StringComparer.Ordinal)
        {
            ["/app"] = new[]
            {
                new FluentFTP.FtpListItem { Name = "a.txt", FullName = "/app/a.txt", Type = FluentFTP.FtpObjectType.File },
                new FluentFTP.FtpListItem { Name = "b.txt", FullName = "/app/b.txt", Type = FluentFTP.FtpObjectType.File }
            }
        };
        var target = new[] { new RemoteSelectionTarget("/app", "app", IsDirectory: true, Size: 0) };

        // Case 1: cancel right after 2nd (last) file finishes -> 0 remaining apply targets!
        using var ctsAfterBoth = new CancellationTokenSource();
        int done1 = 0;
        var resAfterBoth = await FtpTransferEngine.ChangePermissionsCoreAsync(
            target,
            decimalOctalMode: 644,
            recursive: true,
            applyToFiles: true,
            applyToDirectories: false,
            listDirectoryAsync: (d, _) => Task.FromResult(tree.GetValueOrDefault(d, Array.Empty<FluentFTP.FtpListItem>())),
            setPermissionsAsync: (_, _, _, _) =>
            {
                if (++done1 == 2) ctsAfterBoth.Cancel();
                return Task.CompletedTask;
            },
            log: null,
            ctsAfterBoth.Token);
        Assert.Equal(2, resAfterBoth.SucceededCount);
        Assert.Equal(0, resAfterBoth.UnprocessedCount);

        // Case 2: cancel right after 1st file finishes -> exactly 1 remaining file ("b.txt"), NOT 2!
        using var ctsAfterFirst = new CancellationTokenSource();
        int done2 = 0;
        var resAfterFirst = await FtpTransferEngine.ChangePermissionsCoreAsync(
            target,
            decimalOctalMode: 644,
            recursive: true,
            applyToFiles: true,
            applyToDirectories: false,
            listDirectoryAsync: (d, _) => Task.FromResult(tree.GetValueOrDefault(d, Array.Empty<FluentFTP.FtpListItem>())),
            setPermissionsAsync: (_, _, _, _) =>
            {
                if (++done2 == 1) ctsAfterFirst.Cancel();
                return Task.CompletedTask;
            },
            log: null,
            ctsAfterFirst.Token);
        Assert.True(resAfterFirst.IsCanceled);
        Assert.Equal(1, resAfterFirst.SucceededCount);
        Assert.Equal(1, resAfterFirst.UnprocessedCount);
    }

    [Fact]
    public async Task FtpRemoteStorageClient_ProbeFtpSingleTargetFreshCore_RejectsLiveFileToDirectoryAndDirectoryToFileTypeMismatch()
    {
        // P2-02 (v1.1.34): FTP/FTPS MUST verify live File vs Directory kind against targetIsDirectory before SITE CHMOD!
        // 1) "Files only" expected file "/app/item" (targetIsDirectory=false), but server swapped it to a Directory -> TypeMismatch!
        Task<FluentFTP.FtpListItem[]> ListFileSwappedToDir(string path, FluentFTP.FtpListOption opt, CancellationToken _)
        {
            if (path == "/app")
            {
                return Task.FromResult(new[]
                {
                    new FluentFTP.FtpListItem { Name = "item", FullName = "/app/item", Type = FluentFTP.FtpObjectType.Directory, RawPermissions = "drwxr-xr-x", Chmod = 755 }
                });
            }
            return Task.FromResult(Array.Empty<FluentFTP.FtpListItem>());
        }

        var resFileToDir = await FtpRemoteStorageClient.ProbeFtpSingleTargetFreshCoreAsync(
            "/app/item",
            ListFileSwappedToDir,
            CancellationToken.None,
            cache: null,
            targetIsDirectory: false,
            probeMlstObjectTypeAsync: (_, _) => Task.FromResult<FluentFTP.FtpObjectType?>(FluentFTP.FtpObjectType.Directory));
        Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.TypeMismatch, resFileToDir.Status);
        Assert.True(resFileToDir.IsDirectory);
        Assert.False(string.IsNullOrWhiteSpace(resFileToDir.ErrorMessage));

        // 2) "Folders only" expected directory "/app/sub" (targetIsDirectory=true), but server swapped it to a File -> TypeMismatch!
        Task<FluentFTP.FtpListItem[]> ListDirSwappedToFile(string path, FluentFTP.FtpListOption opt, CancellationToken _)
        {
            if (path == "/app")
            {
                return Task.FromResult(new[]
                {
                    new FluentFTP.FtpListItem { Name = "sub", FullName = "/app/sub", Type = FluentFTP.FtpObjectType.File, RawPermissions = "-rw-r--r--", Chmod = 644 }
                });
            }
            return Task.FromResult(Array.Empty<FluentFTP.FtpListItem>());
        }

        var resDirToFile = await FtpRemoteStorageClient.ProbeFtpSingleTargetFreshCoreAsync(
            "/app/sub",
            ListDirSwappedToFile,
            CancellationToken.None,
            cache: null,
            targetIsDirectory: true);
        Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.TypeMismatch, resDirToFile.Status);
        Assert.False(resDirToFile.IsDirectory);
        Assert.False(string.IsNullOrWhiteSpace(resDirToFile.ErrorMessage));
    }

    [Fact]
    public async Task SftpRemoteStorageClient_InspectAndVerifyFreshTargetForChmodCore_RejectsLiveFileToDirectoryAndDirectoryToFileTypeMismatch()
    {
        // P2-02 (v1.1.34): SFTP MUST verify live IsDirectory against expectedIsDirectory right before SetAttributes!
        Task<IReadOnlyList<(string Name, bool IsSymlink, bool IsDirectory, string Entry)>> ListDir(string dir, CancellationToken _)
            => dir switch
            {
                "/" => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(new[] { ("app", false, true, "dir:app") }),
                "/app" => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(new[]
                {
                    ("target_a", false, false, "file:a"),
                    ("target_b", false, true, "dir:b")
                }),
                _ => Task.FromResult<IReadOnlyList<(string, bool, bool, string)>>(Array.Empty<(string, bool, bool, string)>())
            };

        // 1) Expected file (false), live GetAsync shows directory (true) -> TypeMismatch!
        var (st1, entry1, err1) = await SftpRemoteStorageClient.InspectAndVerifyFreshTargetForChmodCoreAsync(
            "/app/target_a",
            ListDir,
            (p, _) => Task.FromResult((true, false, true, "/app/target_a", (string?)"live_dir")),
            CancellationToken.None,
            dirCache: null,
            expectedIsDirectory: false);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.TypeMismatch, st1);
        Assert.Null(entry1);
        Assert.False(string.IsNullOrWhiteSpace(err1));

        // 2) Expected directory (true), live GetAsync shows file (false) -> TypeMismatch!
        var (st2, entry2, err2) = await SftpRemoteStorageClient.InspectAndVerifyFreshTargetForChmodCoreAsync(
            "/app/target_b",
            ListDir,
            (p, _) => Task.FromResult((true, false, false, "/app/target_b", (string?)"live_file")),
            CancellationToken.None,
            dirCache: null,
            expectedIsDirectory: true);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.TypeMismatch, st2);
        Assert.Null(entry2);
        Assert.False(string.IsNullOrWhiteSpace(err2));

        // 3) Matching kind (false == false) -> RegularEntry!
        var (stOk, entryOk, errOk) = await SftpRemoteStorageClient.InspectAndVerifyFreshTargetForChmodCoreAsync(
            "/app/target_a",
            ListDir,
            (p, _) => Task.FromResult((true, false, false, "/app/target_a", (string?)"live_file_ok")),
            CancellationToken.None,
            dirCache: null,
            expectedIsDirectory: false);
        Assert.Equal(SftpRemoteStorageClient.SftpNonFollowingInspectStatus.RegularEntry, stOk);
        Assert.Equal("live_file_ok", entryOk);
        Assert.Null(errOk);
    }

    [Fact]
    public async Task FtpRemoteStorageClient_ProbeFtpSingleTargetFreshCore_AcceptsFluentFtpSingleFileListWithMlstConfirmationWithoutParentList()
    {
        // P3-01 (v1.1.34):
        // Simulate FluentFTP 52.1.0 + pyftpdlib 2.1.0 behavior on 32 normal files:
        // - MLST confirms type=File (not a directory!)
        // - Single-item LIST "/dir/f00.txt" returns Name="f00.txt", FullName="/dir/f00.txt/f00.txt"
        // -> MUST succeed directly with ZERO parent directory LIST calls, while STILL rejecting a symlink returned by LIST!
        var listPathsCalled = new List<string>();
        Task<FluentFTP.FtpListItem[]> FakeListAsync(string path, FluentFTP.FtpListOption opt, CancellationToken _)
        {
            listPathsCalled.Add(path);
            if (path == "/dir/sym_as_file.txt")
            {
                return Task.FromResult(new[]
                {
                    new FluentFTP.FtpListItem
                    {
                        Name = "sym_as_file.txt",
                        FullName = "/dir/sym_as_file.txt/sym_as_file.txt",
                        Type = FluentFTP.FtpObjectType.Link,
                        RawPermissions = "lrwxrwxrwx"
                    }
                });
            }
            string leaf = path[(path.LastIndexOf('/') + 1)..];
            return Task.FromResult(new[]
            {
                new FluentFTP.FtpListItem
                {
                    Name = leaf,
                    FullName = path + "/" + leaf, // FluentFTP 52.1.0 FtpListParser behavior
                    Type = FluentFTP.FtpObjectType.File,
                    RawPermissions = "-rwsr-xr-x",
                    Chmod = 4755
                }
            });
        }

        for (int i = 0; i < 32; i++)
        {
            string fPath = $"/dir/file_{i:D2}.txt";
            var res = await FtpRemoteStorageClient.ProbeFtpSingleTargetFreshCoreAsync(
                fPath,
                FakeListAsync,
                CancellationToken.None,
                cache: null,
                targetIsDirectory: false,
                probeMlstObjectTypeAsync: (_, _) => Task.FromResult<FluentFTP.FtpObjectType?>(FluentFTP.FtpObjectType.File));
            Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.RegularEntry, res.Status);
            Assert.False(res.IsDirectory);
            Assert.Equal(4, res.LiveSpecialBits); // live SetUID extracted directly from single-item LIST!
        }

        // ZERO parent "/dir" LIST calls across all 32 files!
        Assert.Equal(32, listPathsCalled.Count);
        Assert.DoesNotContain("/dir", listPathsCalled);

        // Even if MLST followed a symlink and reported File, single-item LIST catches lrwxrwxrwx -> SymbolicLink!
        var symRes = await FtpRemoteStorageClient.ProbeFtpSingleTargetFreshCoreAsync(
            "/dir/sym_as_file.txt",
            FakeListAsync,
            CancellationToken.None,
            cache: null,
            targetIsDirectory: false,
            probeMlstObjectTypeAsync: (_, _) => Task.FromResult<FluentFTP.FtpObjectType?>(FluentFTP.FtpObjectType.File));
        Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.SymbolicLink, symRes.Status);
    }

    [Fact]
    public async Task FtpTransferEngine_ChangePermissionsCore_FilesOnlyCancelWithRemainingEmptySubdir_SeparatesConfirmedUnprocessedFromUnscannedDirs()
    {
        // P3-02 (v1.1.34):
        // Under "Files only" (applyToFiles=true, applyToDirectories=false) on "/app" with 2 files + 1 unscanned empty subdir:
        // 1) Canceled right after BOTH files complete -> Confirmed UnprocessedCount MUST be 0, UnscannedDirectoryCount MUST be 1!
        // 2) Canceled right after 1st file completes -> Confirmed UnprocessedCount MUST be 1 (b.txt), UnscannedDirectoryCount MUST be 1 (empty_sub)!
        var tree = new Dictionary<string, FluentFTP.FtpListItem[]>(StringComparer.Ordinal)
        {
            ["/app"] = new[]
            {
                new FluentFTP.FtpListItem { Name = "a.txt", FullName = "/app/a.txt", Type = FluentFTP.FtpObjectType.File },
                new FluentFTP.FtpListItem { Name = "b.txt", FullName = "/app/b.txt", Type = FluentFTP.FtpObjectType.File },
                new FluentFTP.FtpListItem { Name = "empty_sub", FullName = "/app/empty_sub", Type = FluentFTP.FtpObjectType.Directory }
            },
            ["/app/empty_sub"] = Array.Empty<FluentFTP.FtpListItem>()
        };
        var target = new[] { new RemoteSelectionTarget("/app", "app", IsDirectory: true, Size: 0) };

        // Case 1: cancel after both files finish, before scanning empty_sub
        using var ctsAfterBoth = new CancellationTokenSource();
        int done1 = 0;
        var resBoth = await FtpTransferEngine.ChangePermissionsCoreAsync(
            target,
            decimalOctalMode: 644,
            recursive: true,
            applyToFiles: true,
            applyToDirectories: false,
            listDirectoryAsync: (d, _) => Task.FromResult(tree.GetValueOrDefault(d, Array.Empty<FluentFTP.FtpListItem>())),
            setPermissionsAsync: (_, _, _, _) =>
            {
                if (++done1 == 2) ctsAfterBoth.Cancel();
                return Task.CompletedTask;
            },
            log: null,
            ctsAfterBoth.Token);
        Assert.True(resBoth.IsCanceled);
        Assert.Equal(2, resBoth.SucceededCount);
        Assert.Equal(0, resBoth.UnprocessedCount);
        Assert.Equal(1, resBoth.UnscannedDirectoryCount);

        // Case 2: cancel after 1st file finishes -> 1 confirmed file (b.txt) + 1 unscanned dir (empty_sub)
        using var ctsAfterFirst = new CancellationTokenSource();
        int done2 = 0;
        var resFirst = await FtpTransferEngine.ChangePermissionsCoreAsync(
            target,
            decimalOctalMode: 644,
            recursive: true,
            applyToFiles: true,
            applyToDirectories: false,
            listDirectoryAsync: (d, _) => Task.FromResult(tree.GetValueOrDefault(d, Array.Empty<FluentFTP.FtpListItem>())),
            setPermissionsAsync: (_, _, _, _) =>
            {
                if (++done2 == 1) ctsAfterFirst.Cancel();
                return Task.CompletedTask;
            },
            log: null,
            ctsAfterFirst.Token);
        Assert.True(resFirst.IsCanceled);
        Assert.Equal(1, resFirst.SucceededCount);
        Assert.Equal(1, resFirst.UnprocessedCount);
        Assert.Equal(1, resFirst.UnscannedDirectoryCount);
    }

    [Fact]
    public void ChmodDialogInputHelper_PreservesIndividualSpecialBitsWhenUncheckedAndRejectsContradictoryFourDigitInput()
    {
        // P1-01 (v1.1.35):
        // 1) Opening CHMOD on a 2755 parent directory MUST initialize the text box to 3 digits ("755"), NEVER "2755"!
        var p2755 = new RemotePermissions(7, 5, 5, 2);
        Assert.Equal("755", ChmodDialogInputHelper.FormatEditorText(p2755, changeSpecialBits: false));
        Assert.Equal("rwxr-xr-x", ChmodDialogInputHelper.FormatPreviewSymbolic(p2755, changeSpecialBits: false));

        // 2) Toggling "Also modify special bits" ON shows 4 digits ("2755"), and toggling OFF returns to 3 digits ("755")!
        Assert.Equal("2755", ChmodDialogInputHelper.FormatEditorText(p2755, changeSpecialBits: true));
        Assert.Equal("rwxr-sr-x", ChmodDialogInputHelper.FormatPreviewSymbolic(p2755, changeSpecialBits: true));

        // 3) Confirming with checkbox OFF and 3 digits -> applySpecialBits MUST be false (even if SUID/SGID/Sticky checkboxes hold initial true)!
        Assert.True(ChmodDialogInputHelper.TryConfirmSelection(
            modeText: "755",
            changeSpecialBitsChecked: false,
            setUidChecked: false,
            setGidChecked: true,
            stickyChecked: false,
            out var confPreserve,
            out bool applyPreserve,
            out var errPreserve));
        Assert.Equal(ChmodConfirmError.None, errPreserve);
        Assert.False(applyPreserve);
        Assert.Equal(755, confPreserve.DecimalOctalMode);
        Assert.Equal(0, confPreserve.Special);

        // 4) Contradictory state (checkbox OFF while 4 digits "2755" or "0755" remain in text box) -> MUST be rejected (SpecialBitsConflict)!
        Assert.False(ChmodDialogInputHelper.TryConfirmSelection("2755", false, false, true, false, out _, out _, out var errConflict1));
        Assert.Equal(ChmodConfirmError.SpecialBitsConflict, errConflict1);
        Assert.False(ChmodDialogInputHelper.TryConfirmSelection("0755", false, false, false, false, out _, out _, out var errConflict2));
        Assert.Equal(ChmodConfirmError.SpecialBitsConflict, errConflict2);

        // 5) Confirming with checkbox ON and 4 digits -> applySpecialBits == true with exact special bits!
        Assert.True(ChmodDialogInputHelper.TryConfirmSelection("2755", true, false, true, false, out var confExplicit, out bool applyExplicit, out var errExplicit));
        Assert.Equal(ChmodConfirmError.None, errExplicit);
        Assert.True(applyExplicit);
        Assert.Equal(2755, confExplicit.DecimalOctalMode);
    }

    [Fact]
    public async Task FtpRemoteStorageClient_ProbeFtpSingleTargetFreshCore_DetectsMidProbeSwapFromFileToSameNamedChildDirectory()
    {
        // P2-01 (v1.1.35):
        // Simulate exact TOCTOU window:
        // 1) Pre-LIST MLST sees "/work/box" as File.
        // 2) Before LIST "/work/box" runs, "/work/box" is replaced by a Directory containing a single child file "/work/box/box".
        // 3) FluentFTP returns Name="box", FullName="/work/box/box".
        // 4) Post-LIST MLST re-verification sees Directory -> rejects ambiguous single-item LIST -> falls back to parent LIST "/work" -> returns TypeMismatch!
        int mlstCallCount = 0;
        var listPathsCalled = new List<string>();

        Task<FluentFTP.FtpListItem?> FakeMlstAsync(string path, CancellationToken _)
        {
            mlstCallCount++;
            // 1st call (before LIST): File; 2nd call (after ambiguous double-name LIST): swapped to Directory!
            var t = mlstCallCount == 1 ? FluentFTP.FtpObjectType.File : FluentFTP.FtpObjectType.Directory;
            return Task.FromResult<FluentFTP.FtpListItem?>(new FluentFTP.FtpListItem { FullName = path, Type = t });
        }

        Task<FluentFTP.FtpListItem[]> FakeListAsync(string path, FluentFTP.FtpListOption opt, CancellationToken _)
        {
            listPathsCalled.Add(path);
            if (path == "/work/box")
            {
                return Task.FromResult(new[]
                {
                    new FluentFTP.FtpListItem { Name = "box", FullName = "/work/box/box", Type = FluentFTP.FtpObjectType.File, RawPermissions = "-rw-r--r--", Chmod = 644 }
                });
            }
            if (path == "/work")
            {
                return Task.FromResult(new[]
                {
                    new FluentFTP.FtpListItem { Name = "box", FullName = "/work/box", Type = FluentFTP.FtpObjectType.Directory, RawPermissions = "drwxr-xr-x", Chmod = 755 }
                });
            }
            return Task.FromResult(Array.Empty<FluentFTP.FtpListItem>());
        }

        var res = await FtpRemoteStorageClient.ProbeFtpSingleTargetFreshCoreAsync(
            "/work/box",
            FakeListAsync,
            CancellationToken.None,
            cache: null,
            targetIsDirectory: false,
            probeMlstObjectInfoAsync: FakeMlstAsync);

        Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.TypeMismatch, res.Status);
        Assert.True(res.IsDirectory);
        Assert.Equal(2, mlstCallCount);
        Assert.Contains("/work", listPathsCalled);
    }

    [Fact]
    public async Task FtpRemoteStorageClient_GetFtpListingForRecursiveChmodCore_IncludesHiddenDotFilesViaListAAndWarnsWhenListARejected()
    {
        // P2-02 (v1.1.35):
        // 1) Server without MLSD where plain LIST hides ".config" and LIST -a returns both "visible.txt" & ".config" -> MUST return BOTH with 0 warnings!
        var warningsOk = new List<string>();
        var itemsWithAll = await FtpRemoteStorageClient.GetFtpListingForRecursiveChmodCoreAsync(
            "/site",
            supportsMlsd: false,
            listWithOptionAsync: (dir, opt, _) =>
            {
                if (opt.HasFlag(FluentFTP.FtpListOption.AllFiles))
                {
                    return Task.FromResult(new[]
                    {
                        new FluentFTP.FtpListItem { Name = "visible.txt", FullName = "/site/visible.txt", Type = FluentFTP.FtpObjectType.File },
                        new FluentFTP.FtpListItem { Name = ".config", FullName = "/site/.config", Type = FluentFTP.FtpObjectType.File }
                    });
                }
                return Task.FromResult(new[]
                {
                    new FluentFTP.FtpListItem { Name = "visible.txt", FullName = "/site/visible.txt", Type = FluentFTP.FtpObjectType.File }
                });
            },
            onWarning: w => warningsOk.Add(w),
            CancellationToken.None);

        Assert.Equal(2, itemsWithAll.Length);
        Assert.Contains(itemsWithAll, x => x.Name == ".config");
        Assert.Empty(warningsOk);

        // 2) Server without MLSD that rejects LIST -a with 550 -> falls back to plain LIST AND emits clear hidden-items warning!
        var warningsFallback = new List<string>();
        var itemsFallback = await FtpRemoteStorageClient.GetFtpListingForRecursiveChmodCoreAsync(
            "/site",
            supportsMlsd: false,
            listWithOptionAsync: (dir, opt, _) =>
            {
                if (opt.HasFlag(FluentFTP.FtpListOption.AllFiles))
                {
                    throw new RemoteProtocolRejectionException("550", "LIST -a not supported");
                }
                return Task.FromResult(new[]
                {
                    new FluentFTP.FtpListItem { Name = "visible.txt", FullName = "/site/visible.txt", Type = FluentFTP.FtpObjectType.File }
                });
            },
            onWarning: w => warningsFallback.Add(w),
            CancellationToken.None);

        Assert.Single(itemsFallback);
        Assert.Single(warningsFallback);
        Assert.Contains("/site", warningsFallback[0]);
    }

    [Fact]
    public async Task FtpRemoteStorageClient_ProbeFtpSingleTargetFreshCore_UsesSingleItemMlstWithFourDigitUnixModeFor1000SiblingDirsWithZeroParentLists()
    {
        // P2-03 (v1.1.35):
        // On servers whose MLST returns 4-digit UNIX.mode (e.g. "type=dir;UNIX.mode=2755;"),
        // 1,000 sibling directories MUST resolve with ZERO parent LIST calls while still detecting live SetGID changes & symlinks!
        int parentListCalls = 0;
        int mlstCalls = 0;

        Task<FluentFTP.FtpListItem[]> FailIfParentListCalled(string path, FluentFTP.FtpListOption opt, CancellationToken _)
        {
            parentListCalls++;
            return Task.FromResult(Array.Empty<FluentFTP.FtpListItem>());
        }

        Task<FluentFTP.FtpListItem?> FakeMlstWithUnixMode(string path, CancellationToken _)
        {
            mlstCalls++;
            if (path == "/sites/dir_0500")
            {
                return Task.FromResult<FluentFTP.FtpListItem?>(new FluentFTP.FtpListItem
                {
                    FullName = path,
                    Type = FluentFTP.FtpObjectType.Directory,
                    Chmod = 2755,
                    Input = "type=dir;UNIX.mode=2755; /sites/dir_0500"
                });
            }
            if (path == "/sites/dir_0999")
            {
                return Task.FromResult<FluentFTP.FtpListItem?>(new FluentFTP.FtpListItem
                {
                    FullName = path,
                    Type = FluentFTP.FtpObjectType.Link,
                    Input = "type=OS.unix=symlink;UNIX.mode=0777; /sites/dir_0999"
                });
            }
            return Task.FromResult<FluentFTP.FtpListItem?>(new FluentFTP.FtpListItem
            {
                FullName = path,
                Type = FluentFTP.FtpObjectType.Directory,
                Chmod = 755,
                Input = $"type=dir;UNIX.mode=0755; {path}"
            });
        }

        for (int i = 0; i < 1000; i++)
        {
            string p = $"/sites/dir_{i:D4}";
            var res = await FtpRemoteStorageClient.ProbeFtpSingleTargetFreshCoreAsync(
                p,
                FailIfParentListCalled,
                CancellationToken.None,
                cache: null,
                targetIsDirectory: true,
                probeMlstObjectInfoAsync: FakeMlstWithUnixMode);
            if (i == 500)
            {
                Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.RegularEntry, res.Status);
                Assert.Equal(2, res.LiveSpecialBits); // Live SetGID detected!
            }
            else if (i == 999)
            {
                Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.SymbolicLink, res.Status);
            }
            else
            {
                Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.RegularEntry, res.Status);
                Assert.Equal(0, res.LiveSpecialBits);
            }
        }

        Assert.Equal(1000, mlstCalls);
        Assert.Equal(0, parentListCalls); // ZERO parent directory LIST calls across 1,000 directories!
    }

    [Fact]
    public async Task FtpTransferEngine_ChangePermissionsCore_CancelRightAfterDirectoryListingReturns_ReportsAllRemainingFilesAndUnscannedSubdirs()
    {
        // P3-01 (v1.1.35):
        // Under "Files only", when cancellation fires right as listDirectoryAsync("/app") returns
        // (before any file is applied), UnprocessedCount MUST be 2 and UnscannedDirectoryCount MUST be 1 (NOT 0 and 0!).
        using var cts = new CancellationTokenSource();
        var res = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/app", "app", IsDirectory: true, Size: 0) },
            decimalOctalMode: 644,
            recursive: true,
            applyToFiles: true,
            applyToDirectories: false,
            listDirectoryAsync: (d, _) =>
            {
                cts.Cancel(); // Cancel immediately upon returning the directory listing!
                return Task.FromResult(new[]
                {
                    new FluentFTP.FtpListItem { Name = "a.txt", FullName = "/app/a.txt", Type = FluentFTP.FtpObjectType.File },
                    new FluentFTP.FtpListItem { Name = "b.txt", FullName = "/app/b.txt", Type = FluentFTP.FtpObjectType.File },
                    new FluentFTP.FtpListItem { Name = "sub", FullName = "/app/sub", Type = FluentFTP.FtpObjectType.Directory }
                });
            },
            setPermissionsAsync: (_, _, _, _) => Task.CompletedTask,
            log: null,
            cts.Token);

        Assert.True(res.IsCanceled);
        Assert.Equal(0, res.SucceededCount);
        Assert.Equal(2, res.UnprocessedCount);
        Assert.Equal(1, res.UnscannedDirectoryCount);
    }

    [Fact]
    public async Task RemoteTargetKindMismatchException_LocalizesReasonInEnglishAndJapaneseWithoutDuplicatingPath()
    {
        // P3-02 (v1.1.35):
        // Under English locale, type-mismatch error MUST be in English and contain the path ONCE (not twice!).
        string prevLang = LocalizationManager.CurrentCode;
        try
        {
            LocalizationManager.SetLanguage("en");
            var resEn = await FtpTransferEngine.ChangePermissionsCoreAsync(
                new[] { new RemoteSelectionTarget("/work/a.txt", "a.txt", IsDirectory: false, Size: 10) },
                decimalOctalMode: 644,
                recursive: false,
                applyToFiles: true,
                applyToDirectories: true,
                listDirectoryAsync: (_, _) => Task.FromResult(Array.Empty<FluentFTP.FtpListItem>()),
                setPermissionsAsync: (p, _, _, _) => throw new RemoteTargetKindMismatchException(p, expectedIsDirectory: false, actualIsDirectory: true),
                log: null,
                CancellationToken.None);

            Assert.Equal(1, resEn.FailedCount);
            Assert.Single(resEn.Errors);
            string errEn = resEn.Errors[0];
            Assert.StartsWith("/work/a.txt: ", errEn);
            Assert.Contains("File", errEn);
            Assert.Contains("Folder", errEn);
            Assert.DoesNotContain("種別", errEn);
            // Path MUST appear exactly once (no "/work/a.txt: ... (/work/a.txt) ..." duplication!)
            int firstIdx = errEn.IndexOf("/work/a.txt", StringComparison.Ordinal);
            int secondIdx = errEn.IndexOf("/work/a.txt", firstIdx + 1, StringComparison.Ordinal);
            Assert.Equal(-1, secondIdx);

            LocalizationManager.SetLanguage("ja");
            string jaReason = RemotePermissionHelper.FormatTargetKindMismatchReason(expectedIsDirectory: false, actualIsDirectory: true);
            Assert.Contains("ファイル", jaReason);
            Assert.Contains("フォルダ", jaReason);
        }
        finally
        {
            LocalizationManager.SetLanguage(prevLang);
        }
    }

    [Fact]
    public async Task SafeUploadCore_WithLocalBackupEnabled_ForcesTwoStageStagingAndBacksUpSameSecondSameSizeUpdateOrRollsBack()
    {
        // P1-01 (v1.1.36):
        // When local automatic backup is enabled and an existing file is present on the server:
        // 1) ExecuteSafeUploadCoreAsync MUST skip direct rename and stage MAIN -> OLD first,
        //    then invoke BackupStagedOldBeforeFinalSwapAsync on OLD (capturing same-second, same-size updated content C)
        //    BEFORE renaming TEMP -> MAIN!
        // 2) If backing up OLD fails, OLD MUST be rolled back to MAIN so content C is preserved!
        string workDir = Path.Combine(_tempRoot, "v1136_p101_staged_backup");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_CONTENT_16B!", new UTF8Encoding(false));

        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var events = new List<string>();
        string? capturedStagedPath = null;

        // Case 1: BackupStagedOldBeforeFinalSwapAsync succeeds -> stages MAIN->OLD, backs up OLD, then swaps TEMP->MAIN
        var opsOk = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(16L),
            CheckMainExistsAsync = (p, _) =>
            {
                bool staged = events.Contains("rename:main->old");
                return Task.FromResult(staged ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists);
            },
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            RenameAsync = (src, dst, _) =>
            {
                if (src == "/index.html") events.Add("rename:main->old");
                else if (dst == "/index.html") events.Add("rename:temp->main");
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => { events.Add("delete:old"); return Task.FromResult(true); },
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
            BackupStagedOldBeforeFinalSwapAsync = (stagedOld, liveSz, _) =>
            {
                capturedStagedPath = stagedOld;
                events.Add($"backup:staged_old:{liveSz}");
                return Task.CompletedTask;
            }
        };

        var outcomeOk = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess-p101-ok", localSrc, "/index.html", 16L, opsOk, null, _ => { }, CancellationToken.None);

        Assert.Equal(SafeUploadOutcome.Completed, outcomeOk);
        Assert.NotNull(capturedStagedPath);
        int idxStage = events.IndexOf("rename:main->old");
        int idxBackup = events.IndexOf("backup:staged_old:16");
        int idxSwap = events.IndexOf("rename:temp->main");
        Assert.True(idxStage >= 0 && idxBackup > idxStage && idxSwap > idxBackup);

        // Case 2: BackupStagedOldBeforeFinalSwapAsync throws -> MUST roll back OLD -> MAIN and NEVER swap TEMP -> MAIN!
        var eventsFail = new List<string>();
        bool rolledBack = false;
        var opsFail = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(16L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(eventsFail.Contains("rename:main->old") ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            RenameAsync = (src, dst, _) =>
            {
                if (src == "/index.html") eventsFail.Add("rename:main->old");
                else if (dst == "/index.html") eventsFail.Add("rename:temp->main");
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) =>
            {
                rolledBack = true;
                eventsFail.Add("rollback:old->main");
                return Task.FromResult(RollbackOutcome.Restored);
            },
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
            BackupStagedOldBeforeFinalSwapAsync = (_, _, _) => throw new IOException("Disk full while saving pre-overwrite content C")
        };

        await Assert.ThrowsAsync<IOException>(async () =>
            await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-p101-fail", localSrc, "/index.html", 16L, opsFail, null, _ => { }, CancellationToken.None));

        Assert.True(rolledBack);
        Assert.DoesNotContain("rename:temp->main", eventsFail);
        Assert.Contains("rollback:old->main", eventsFail);
    }

    [Fact]
    public void IsExistingLocalBackupFileIntact_RejectsSameSizeTamperedContentAndMissingSha256()
    {
        // P1-02 (v1.1.36):
        // Local backup file replaced with DIFFERENT content of the EXACT SAME byte length (16 bytes)
        // MUST fail SHA-256 verification and return false so re-backup is forced!
        string dir = Path.Combine(_tempRoot, "v1136_p102_sha");
        Directory.CreateDirectory(dir);
        string bkPath = Path.Combine(dir, "index.html");
        File.WriteAllText(bkPath, "ORIGINAL_A_16BYT", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(bkPath);

        var snap = new BackupFileSnapshot(
            "/index.html", RemoteExisted: true, RemoteSize: 16, RemoteModifiedUtc: DateTime.UtcNow,
            BackupLocalPath: bkPath, RelativeBackupPath: "files/index.html", Sha256: shaA, RenamedForWindows: false);

        Assert.True(FtpTransferEngine.IsExistingLocalBackupFileIntact(snap));

        // Tamper with same 16-byte length content B -> MUST return false!
        File.WriteAllText(bkPath, "TAMPERED_B_16BYT", new UTF8Encoding(false));
        Assert.Equal(16, new FileInfo(bkPath).Length);
        Assert.False(FtpTransferEngine.IsExistingLocalBackupFileIntact(snap));
        Assert.False(FtpTransferEngine.DoesBackupSnapshotMatchLiveSize(snap, 16));

        // Restore original A, but missing Sha256 in snapshot -> MUST return false!
        File.WriteAllText(bkPath, "ORIGINAL_A_16BYT", new UTF8Encoding(false));
        Assert.False(FtpTransferEngine.IsExistingLocalBackupFileIntact(snap with { Sha256 = "" }));
    }

    [Fact]
    public void ValidateAutoConnectListingOutcome_ThrowsRemoteProtocolRejectionExceptionOn550WhenRequested()
    {
        // P2-01 (v1.1.36):
        // Browse & download strict listing validation MUST surface 550 Permission denied as RemoteProtocolRejectionException("550"),
        // while still accepting genuine empty directory (226 Transfer complete)!
        var rej = Assert.Throws<RemoteProtocolRejectionException>(() =>
            FtpTransferEngine.ValidateAutoConnectListingOutcome(
                new[] { ("227", "Entering Passive Mode"), ("550", "Permission denied.") },
                "550", "Permission denied.", itemCount: 0, isConnected: true, throwProtocolRejectionOn5xx: true));
        Assert.Equal("550", rej.StatusCode);

        FtpTransferEngine.ValidateAutoConnectListingOutcome(
            new[] { ("227", "Entering Passive Mode"), ("150", "Opening ASCII mode data connection"), ("226", "Transfer complete.") },
            "226", "Transfer complete.", itemCount: 0, isConnected: true, throwProtocolRejectionOn5xx: true);
    }

    [Fact]
    public async Task FtpRemoteStorageClient_GetFtpListingForRecursiveChmodCore_DetectsEmptyListAContradictionAndFallsBackWithWarning()
    {
        // P2-02 & P2-07 (v1.1.36):
        // Legacy FTP without MLSD where LIST -a returns empty 0 items (success) while plain LIST returns "visible.txt":
        // MUST detect the contradiction, return "visible.txt" (NOT empty 0 items!), and emit hidden-items warning!
        var warnings = new List<string>();
        var items = await FtpRemoteStorageClient.GetFtpListingForRecursiveChmodCoreAsync(
            "/site",
            supportsMlsd: false,
            listWithOptionAsync: (dir, opt, _) =>
            {
                if (opt.HasFlag(FluentFTP.FtpListOption.AllFiles))
                {
                    return Task.FromResult(Array.Empty<FluentFTP.FtpListItem>());
                }
                return Task.FromResult(new[]
                {
                    new FluentFTP.FtpListItem { Name = "visible.txt", FullName = "/site/visible.txt", Type = FluentFTP.FtpObjectType.File }
                });
            },
            onWarning: w => warnings.Add(w),
            CancellationToken.None);

        Assert.Single(items);
        Assert.Equal("visible.txt", items[0].Name);
        Assert.Single(warnings);
        Assert.Contains("/site", warnings[0]);

        // Genuine empty directory where BOTH LIST -a and plain LIST return 0 items -> 0 items and 0 warnings!
        var emptyWarnings = new List<string>();
        var emptyItems = await FtpRemoteStorageClient.GetFtpListingForRecursiveChmodCoreAsync(
            "/empty",
            supportsMlsd: false,
            listWithOptionAsync: (_, _, _) => Task.FromResult(Array.Empty<FluentFTP.FtpListItem>()),
            onWarning: w => emptyWarnings.Add(w),
            CancellationToken.None);
        Assert.Empty(emptyItems);
        Assert.Empty(emptyWarnings);
    }

    [Fact]
    public void FtpTransferEngine_NormalizeFtpMdtmToUtcAndFormatDisplay_DoesNotDoubleSubtractLocalTimezoneOffset()
    {
        // P2-03 (v1.1.36):
        // FTP MDTM returns "20261212040000" (04:00:00 UTC), which FluentFTP parses with DateTimeKind.Unspecified.
        // NormalizeFtpMdtmToUtc MUST keep it at 04:00:00 UTC (Kind=Utc), NEVER subtracting the host timezone offset!
        var rawUnspecified = new DateTime(2026, 12, 12, 4, 0, 0, DateTimeKind.Unspecified);
        var normalized = FtpTransferEngine.NormalizeFtpMdtmToUtc(rawUnspecified);
        Assert.Equal(DateTimeKind.Utc, normalized.Kind);
        Assert.Equal(new DateTime(2026, 12, 12, 4, 0, 0, DateTimeKind.Utc), normalized);

        string formatted = FtpTransferEngine.FormatRemoteModifiedForLocalDisplay(normalized, "Unknown");
        Assert.Equal(normalized.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), formatted);
        Assert.Equal("Unknown", FtpTransferEngine.FormatRemoteModifiedForLocalDisplay(DateTime.MinValue, "Unknown"));
    }

    [Fact]
    public void RemotePermissionHelper_TryExtractFromFtpListItem_IntegratesFluentFtpSpecialPermissionsAndExplicitZeroMode()
    {
        // P2-04 (v1.1.36):
        // 1) FluentFTP MachineListParser puts basic 755 in Chmod and SetGID in SpecialPermissions (with RawPermissions="").
        //    TryExtractFromFtpListItem MUST return 2755 (rwxr-sr-x), NOT 755!
        var mlsd2755 = new FluentFTP.FtpListItem
        {
            Name = "shared",
            Type = FluentFTP.FtpObjectType.Directory,
            Chmod = 755,
            RawPermissions = "",
            SpecialPermissions = FluentFTP.FtpSpecialPermissions.SetGroupID
        };
        Assert.True(RemotePermissionHelper.TryExtractFromFtpListItem(mlsd2755, out var p2755));
        Assert.Equal(2755, p2755.DecimalOctalMode);
        Assert.True(p2755.SetGid && !p2755.StickyBit);
        Assert.Equal("2755 (rwxr-sr-x)", p2755.FormatDisplay());

        // Adding Sticky on top of extracted 2755 produces 3755 (preserving SetGID!)
        var withSticky = new RemotePermissions(p2755.Owner, p2755.Group, p2755.Others, p2755.Special | 1);
        Assert.Equal(3755, withSticky.DecimalOctalMode);

        // 2) Explicit UNIX.mode=0000 in Input MUST be recognized as 000 (not blank/unknown!)
        var mlsd0000 = new FluentFTP.FtpListItem
        {
            Name = "locked",
            Type = FluentFTP.FtpObjectType.File,
            Chmod = 0,
            RawPermissions = "",
            Input = "type=file;UNIX.mode=0000; locked"
        };
        Assert.True(RemotePermissionHelper.TryExtractFromFtpListItem(mlsd0000, out var p0000));
        Assert.Equal(0, p0000.DecimalOctalMode);
        Assert.Equal("000 (---------)", p0000.FormatDisplay());
    }

    [Fact]
    public void ChmodDialogInputHelper_MultiFolderInitialStateUsesCommonModeOrRequiresExplicitInputAndDetectsSearchBitRemoval()
    {
        // P2-05 (v1.1.36):
        // 1) Two 755 folders -> common initial text MUST be "755" (NOT "644"!)
        var dirA = new FluentFTP.FtpListItem { Name = "a", Type = FluentFTP.FtpObjectType.Directory, RawPermissions = "drwxr-xr-x", Chmod = 755 };
        var dirB = new FluentFTP.FtpListItem { Name = "b", Type = FluentFTP.FtpObjectType.Directory, RawPermissions = "drwxr-xr-x", Chmod = 755 };
        var sameState = ChmodDialogInputHelper.ResolveInitialDialogState(new[] { dirA, dirB });
        Assert.False(sameState.RequiresExplicitInput);
        Assert.Equal("755", sameState.InitialEditorText);

        // 2) Mixed modes (755 folder + 700 folder) -> InitialEditorText MUST be "" (blank, forcing explicit input!)
        var dirC = new FluentFTP.FtpListItem { Name = "c", Type = FluentFTP.FtpObjectType.Directory, RawPermissions = "drwx------", Chmod = 700 };
        var mixedState = ChmodDialogInputHelper.ResolveInitialDialogState(new[] { dirA, dirC });
        Assert.True(mixedState.RequiresExplicitInput);
        Assert.Equal("", mixedState.InitialEditorText);
        Assert.Null(mixedState.InitialPermissions);

        // 3) RemovesAllDirectorySearchBits detects 644 / 000 on folders, allows 755 and "Files only" recursive mode!
        Assert.True(ChmodDialogInputHelper.RemovesAllDirectorySearchBits(new RemotePermissions(6, 4, 4), targetsIncludeDirectory: true, recursive: false, applyToDirectories: true));
        Assert.False(ChmodDialogInputHelper.RemovesAllDirectorySearchBits(new RemotePermissions(7, 5, 5), targetsIncludeDirectory: true, recursive: false, applyToDirectories: true));
        Assert.False(ChmodDialogInputHelper.RemovesAllDirectorySearchBits(new RemotePermissions(6, 4, 4), targetsIncludeDirectory: true, recursive: true, applyToDirectories: false));
    }

    [Fact]
    public async Task FtpTransferEngine_ChangePermissionsCore_DoesNotModifyParentOnTransient450AndRestoresParentWhenUnlockRetryFails()
    {
        // P2-06 (v1.1.36):
        // 1) Parent "/site" (mode 0700) returns transient "450 Directory temporarily unavailable" ->
        //    MUST NOT call setPermissionsAsync on "/site" (0 chmods, 1 scan error)!
        var chmodCallsTransient = new List<(string Path, int Mode)>();
        var res450 = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/site", "site", IsDirectory: true, Size: 0, KnownBasicMode: 700) },
            decimalOctalMode: 755,
            recursive: true,
            applyToFiles: false,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => throw new IOException("フォルダ一覧の取得がサーバーから拒否または失敗しました (450 Directory temporarily unavailable)。"),
            setPermissionsWithKindAsync: (p, _, m, _, _) => { chmodCallsTransient.Add((p, m)); return Task.CompletedTask; },
            log: null,
            CancellationToken.None);

        Assert.Equal(0, res450.SucceededCount);
        Assert.Equal(1, res450.FailedCount);
        Assert.Empty(chmodCallsTransient);

        // 2) Parent "/locked" (mode 000) returns genuine "550 Permission denied" ->
        //    attempts minimal owner r+x temp unlock (500), and if re-list STILL fails, rolls back to 000 and reports failure!
        var chmodCallsLocked = new List<(string Path, int Mode)>();
        var resLocked = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/locked", "locked", IsDirectory: true, Size: 0, KnownBasicMode: 0) },
            decimalOctalMode: 755,
            recursive: true,
            applyToFiles: false,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => throw new RemoteProtocolRejectionException("550", "550 Permission denied"),
            setPermissionsWithKindAsync: (p, _, m, _, _) => { chmodCallsLocked.Add((p, m)); return Task.CompletedTask; },
            log: null,
            CancellationToken.None);

        Assert.Equal(0, resLocked.SucceededCount);
        Assert.Equal(1, resLocked.FailedCount);
        Assert.Equal(2, chmodCallsLocked.Count);
        Assert.Equal(("/locked", 500), chmodCallsLocked[0]); // minimal owner r+x temp unlock (NOT 755!)
        Assert.Equal(("/locked", 0), chmodCallsLocked[1]);   // rolled back to original 000!
    }

    [Fact]
    public async Task FtpRemoteStorageClient_ParseRawMlstReply_EnablesZeroParentListFor1000DirectoriesWithFourDigitUnixModeAndRejectsThreeDigitMode()
    {
        // P2-08 (v1.1.36):
        // 1) Raw RFC 3659 MLST reply with explicit 4-digit UNIX.mode=2755 / 0755 parses accurately including SpecialPermissions,
        //    so ProbeFtpSingleTargetFreshCoreAsync resolves 1,000 sibling directories with ZERO parent LIST calls!
        int parentListCalls = 0;
        Task<FluentFTP.FtpListItem[]> CountParentLists(string path, FluentFTP.FtpListOption opt, CancellationToken _)
        {
            parentListCalls++;
            return Task.FromResult(Array.Empty<FluentFTP.FtpListItem>());
        }

        Task<FluentFTP.FtpListItem?> RawMlstSimulator(string path, CancellationToken _)
        {
            string mode = path == "/sites/dir_0500" ? "2755" : "0755";
            string info = $"250-Listing {path}\r\n type=dir;UNIX.mode={mode};modify=20261212040000; {path}\r\n";
            return Task.FromResult(FtpRemoteStorageClient.ParseRawMlstReply(path, "250", info, "End"));
        }

        for (int i = 0; i < 1000; i++)
        {
            string p = $"/sites/dir_{i:D4}";
            var res = await FtpRemoteStorageClient.ProbeFtpSingleTargetFreshCoreAsync(
                p,
                CountParentLists,
                CancellationToken.None,
                cache: null,
                targetIsDirectory: true,
                probeMlstObjectInfoAsync: RawMlstSimulator);
            Assert.Equal(FtpRemoteStorageClient.FtpChmodProbeStatus.RegularEntry, res.Status);
            Assert.True(res.IsDirectory);
            Assert.Equal(i == 500 ? 2 : 0, res.LiveSpecialBits);
        }
        Assert.Equal(0, parentListCalls);

        // 2) Raw MLST with only 3-digit UNIX.mode=755 (ambiguous special bits!) MUST NOT populate Input/RawPermissions
        //    and MUST fall back to parent LIST so special bits are never assumed 0!
        var threeDigitItem = FtpRemoteStorageClient.ParseRawMlstReply(
            "/sites/dir_3",
            "250",
            "250-Listing\r\n type=dir;UNIX.mode=755; /sites/dir_3\r\n",
            "End");
        Assert.NotNull(threeDigitItem);
        Assert.False(FtpRemoteStorageClient.TryExtractReliableSingleItemMlstProbe(threeDigitItem, out _, out _, out _));

        // 3) Raw MLST with symlink type MUST immediately detect SymbolicLink!
        var symlinkItem = FtpRemoteStorageClient.ParseRawMlstReply(
            "/sites/sym",
            "250",
            "250-Listing\r\n type=OS.unix=symlink;UNIX.mode=0777; /sites/sym\r\n",
            "End");
        Assert.NotNull(symlinkItem);
        Assert.True(FtpRemoteStorageClient.TryExtractReliableSingleItemMlstProbe(symlinkItem, out bool isSym, out _, out _));
        Assert.True(isSym);
    }

    [Fact]
    public async Task FtpTransferEngine_VerifyAndBackupStagedOldBeforeFinalSwap_ReBacksUpOnSameSecondSameSizeContentChangeAndLocalTamper()
    {
        // P1-01 & P1-02 (v1.1.36) end-to-end integration test on VerifyAndBackupStagedOldBeforeFinalSwapAsync:
        // 1) Initial backup recorded content A ("CONTENT_A_16BYTE", 16B).
        // 2) On server, stagedOld now holds content C ("CONTENT_C_16BYTE", same 16B, same second!).
        // -> MUST download stagedOld, detect SHA-256 mismatch against A, save C to a new unique backup file, and update snapshots/manifest!
        string snapDir = Path.Combine(_tempRoot, "v1136_p101_verify_staged");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);

        string initialBk = Path.Combine(filesDir, "index.html");
        File.WriteAllText(initialBk, "CONTENT_A_16BYTE", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(initialBk);

        var snapshots = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        snapshots["/index.html"] = new BackupFileSnapshot(
            "/index.html", true, 16, new DateTime(2026, 12, 12, 5, 7, 21, DateTimeKind.Utc),
            initialBk, "files/index.html", shaA, false);

        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { initialBk };
        var summary = new UploadBackupSummary(
            Enabled: true,
            SnapshotDirectory: snapDir,
            CheckedCount: 1,
            BackedUpCount: 1,
            NewFileCount: 0,
            FailedCount: 0,
            TotalBytes: 16,
            WasCanceled: false,
            AuthFailed: false,
            AbortedUpload: false,
            AbortReason: null,
            Snapshots: snapshots,
            ManifestPath: Path.Combine(snapDir, "manifest.json"),
            FilesDirectory: filesDir,
            ManifestSyncRoot: new object(),
            UsedBackupLocalPaths: usedPaths,
            DirectoryMapper: new RemoteDirectoryLocalPathMapper(filesDir));

        var conn = new FtpConnectionInfo("127.0.0.1", 21, "user", "pass", EncryptionOption.PlainFtp);
        var fakeClient = new FakeStagedBackupClient("CONTENT_C_16BYTE");

        await FtpTransferEngine.VerifyAndBackupStagedOldBeforeFinalSwapAsync(
            fakeClient,
            "/.ftpdxold_staged",
            "/index.html",
            expectedStagedSize: 16,
            summary,
            conn,
            "/",
            _ => { },
            CancellationToken.None);

        var updatedSnap = snapshots["/index.html"];
        Assert.NotEqual(initialBk, updatedSnap.BackupLocalPath);
        Assert.True(File.Exists(updatedSnap.BackupLocalPath));
        Assert.Equal("CONTENT_C_16BYTE", File.ReadAllText(updatedSnap.BackupLocalPath, Encoding.UTF8));
        Assert.Equal(FtpTransferEngine.ComputeFileSha256Strict(updatedSnap.BackupLocalPath), updatedSnap.Sha256);
        Assert.Equal("CONTENT_A_16BYTE", File.ReadAllText(initialBk, Encoding.UTF8)); // original A also preserved!
    }

    private sealed class FakeStagedBackupClient : IRemoteStorageClient
    {
        private readonly string _content;
        private readonly string? _serverSha256;
        private readonly Action? _onSha256Query;
        public int DownloadCallCount { get; private set; }
        public int Sha256CallCount { get; private set; }
        public FakeStagedBackupClient(string content, string? serverSha256 = null, Action? onSha256Query = null)
        {
            _content = content;
            _serverSha256 = serverSha256;
            _onSha256Query = onSha256Query;
        }
        public Task<string?> TryGetRemoteFileSha256Async(string p, CancellationToken ct)
        {
            Sha256CallCount++;
            _onSha256Query?.Invoke();
            return Task.FromResult(_serverSha256);
        }
        public bool IsConnected => true;
        public bool SupportsChmod => false;
        public string EstablishedProtocolSummary => "Fake";
        public FluentFTP.FtpEncryptionMode? EstablishedFtpEncryptionMode => FluentFTP.FtpEncryptionMode.None;
        public Task<FluentFTP.FtpProfile?> ConnectAsync(FtpConnectionInfo i, FluentFTP.FtpProfile? p, CancellationToken ct, FluentFTP.FtpEncryptionMode? l = null, Func<SftpHostKeyPromptInfo, bool>? s = null, Action<string>? log = null, Func<AutoFtpPlaintextFallbackPromptInfo, Task<bool>>? pf = null) => Task.FromResult<FluentFTP.FtpProfile?>(null);
        public Task SendKeepAliveAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<FluentFTP.FtpListItem[]> GetListingAsync(string p, FluentFTP.FtpListOption o, CancellationToken ct) => Task.FromResult(Array.Empty<FluentFTP.FtpListItem>());
        public Task<bool> DirectoryExistsAsync(string p, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> FileExistsAsync(string p, CancellationToken ct) => Task.FromResult(true);
        public Task<long> GetFileSizeAsync(string p, CancellationToken ct) => Task.FromResult((long)Encoding.UTF8.GetByteCount(_content));
        public Task<DateTime> GetModifiedTimeUtcAsync(string p, CancellationToken ct) => Task.FromResult(new DateTime(2026, 12, 12, 5, 7, 21, DateTimeKind.Utc));
        public Task<bool> CreateDirectoryAsync(string p, bool f, CancellationToken ct) => Task.FromResult(false);
        public Task DeleteFileAsync(string p, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteDirectoryAsync(string p, CancellationToken ct) => Task.CompletedTask;
        public Task RenameAsync(string o, string n, CancellationToken ct, bool? d = null) => Task.CompletedTask;
        public Task SetPermissionsAsync(string p, int m, bool s, CancellationToken ct, int? k = null, bool? d = null) => Task.CompletedTask;
        public Task<FluentFTP.FtpStatus> UploadFileAsync(string l, string r, bool c, IProgress<FluentFTP.FtpProgress>? pr, CancellationToken ct) => Task.FromResult(FluentFTP.FtpStatus.Success);
        public Task<FluentFTP.FtpStatus> DownloadFileAsync(string l, string r, IProgress<FluentFTP.FtpProgress>? pr, CancellationToken ct)
        {
            DownloadCallCount++;
            File.WriteAllText(l, _content, new UTF8Encoding(false));
            return Task.FromResult(FluentFTP.FtpStatus.Success);
        }
        public Task<RemoteFileExistence> CheckFileExistsThreeStateAsync(string p, bool m, CancellationToken ct) => Task.FromResult(RemoteFileExistence.Exists);
        public Task<RemoteDirectoryExistence> CheckDirectoryExistsStrictlyAsync(string p, CancellationToken ct) => Task.FromResult(RemoteDirectoryExistence.NotFound);
        public Task<RemoteFileExistence> CheckItemExistsThreeStateAsync(string p, bool m, CancellationToken ct) => Task.FromResult(RemoteFileExistence.Exists);
        public Task<long> VerifyFileKindAndSizeAsync(string d, string p, bool m, CancellationToken ct) => Task.FromResult((long)Encoding.UTF8.GetByteCount(_content));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void BookmarkManager_ResolveEffectiveUiEncryption_DefaultsFtpFamilyToAutoUnlessExplicitlyLockedAndPreservesOtherProtocols()
    {
        // v1.2.0:
        // 1) Imported or legacy FTP bookmarks with LockFtpEncryption=false (default) MUST resolve to Auto (推奨)
        //    so selecting a bookmark never forces a broken FTPS mode onto a plain-FTP server!
        var legacyFtpes = new FtpBookmark { Name = "Legacy", Host = "ftp.example.jp", Port = 21, Encryption = EncryptionOption.ExplicitFtps, LockFtpEncryption = false };
        var legacyFtpis = new FtpBookmark { Name = "Legacy990", Host = "ftp.example.jp", Port = 990, Encryption = EncryptionOption.ImplicitFtps, LockFtpEncryption = false };
        var legacyPlain = new FtpBookmark { Name = "LegacyPlain", Host = "ftp.example.jp", Port = 21, Encryption = EncryptionOption.PlainFtp, LockFtpEncryption = false };
        Assert.Equal(EncryptionOption.Auto, BookmarkManager.ResolveEffectiveUiEncryption(legacyFtpes));
        Assert.Equal(EncryptionOption.Auto, BookmarkManager.ResolveEffectiveUiEncryption(legacyFtpis));
        Assert.Equal(EncryptionOption.Auto, BookmarkManager.ResolveEffectiveUiEncryption(legacyPlain));

        // 2) Explicitly locked FTP bookmark (saved by user with explicit mode) preserves its locked mode
        var lockedFtpes = new FtpBookmark { Name = "Locked", Host = "secure.example.jp", Port = 21, Encryption = EncryptionOption.ExplicitFtps, LockFtpEncryption = true };
        var lockedPlain = new FtpBookmark { Name = "LockedPlain", Host = "plain.example.jp", Port = 21, Encryption = EncryptionOption.PlainFtp, LockFtpEncryption = true };
        Assert.Equal(EncryptionOption.ExplicitFtps, BookmarkManager.ResolveEffectiveUiEncryption(lockedFtpes));
        Assert.Equal(EncryptionOption.PlainFtp, BookmarkManager.ResolveEffectiveUiEncryption(lockedPlain));

        // 3) Non-FTP protocols (SFTP / WebDAV / Amazon S3) always preserve their protocol regardless of LockFtpEncryption
        Assert.Equal(EncryptionOption.Sftp, BookmarkManager.ResolveEffectiveUiEncryption(new FtpBookmark { Encryption = EncryptionOption.Sftp }));
        Assert.Equal(EncryptionOption.WebDavHttps, BookmarkManager.ResolveEffectiveUiEncryption(new FtpBookmark { Encryption = EncryptionOption.WebDavHttps }));
        Assert.Equal(EncryptionOption.WebDavHttp, BookmarkManager.ResolveEffectiveUiEncryption(new FtpBookmark { Encryption = EncryptionOption.WebDavHttp }));
        Assert.Equal(EncryptionOption.AmazonS3, BookmarkManager.ResolveEffectiveUiEncryption(new FtpBookmark { Encryption = EncryptionOption.AmazonS3 }));
        Assert.Equal(EncryptionOption.Auto, BookmarkManager.ResolveEffectiveUiEncryption(null));
    }

    [Fact]
    public void FfftpIniMigrator_ImportedFtpsBookmark_DefaultsUiSelectionToAutoRecommended()
    {
        // v1.2.0: FFFTP INI imported bookmarks preserve raw Encryption metadata while keeping LockFtpEncryption=false,
        // so selecting them in the UI defaults cleanly to Auto (推奨) instead of failing on non-FTPS servers!
        string iniPath = Path.Combine(_tempRoot, "v120_ffftp_auto_ui.ini");
        File.WriteAllText(
            iniPath,
            "[FFFTP]\r\nVersion=5800\r\n[FFFTP\\Options]\r\nSetNum=1\r\n[FFFTP\\Options\\Host0]\r\nSet=0\r\nHostName=TestSite\r\nHostAdrs=ftp.example.jp\r\nUserName=alice\r\nPort=21\r\nNoEncryption=0\r\nFTPES=1\r\nFTPIS=0\r\n",
            new UTF8Encoding(false));

        var imported = FfftpIniMigrator.ImportFromIni(iniPath);
        Assert.Single(imported.Bookmarks);
        Assert.Equal(EncryptionOption.ExplicitFtps, imported.Bookmarks[0].Encryption);
        Assert.False(imported.Bookmarks[0].LockFtpEncryption);
        Assert.Equal(EncryptionOption.Auto, BookmarkManager.ResolveEffectiveUiEncryption(imported.Bookmarks[0]));
    }

    [Fact]
    public void FtpTransferEngine_CaptureDroppedLocalPaths_AcceptsExplorerFilesAndFoldersAndDeduplicates()
    {
        // v1.2.0: Dropped paths from Windows Explorer / left pane capture files and folders cleanly,
        // ignore blank entries, and deduplicate repeated paths!
        string dropDir = Path.Combine(_tempRoot, "v120_dnd_drop");
        string subDir = Path.Combine(dropDir, "assets");
        Directory.CreateDirectory(subDir);
        string fileA = Path.Combine(dropDir, "index.html");
        File.WriteAllText(fileA, "<h1>v1.2.0</h1>", new UTF8Encoding(false));

        var captured = FtpTransferEngine.CaptureDroppedLocalPaths(new[]
        {
            "",
            "   ",
            fileA,
            fileA, // duplicate
            subDir
        });

        Assert.Equal(2, captured.Length);
        Assert.Contains(captured, t => !t.IsDirectory && string.Equals(Path.GetFullPath(t.LocalPath), Path.GetFullPath(fileA), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(captured, t => t.IsDirectory && string.Equals(Path.GetFullPath(t.LocalPath), Path.GetFullPath(subDir), StringComparison.OrdinalIgnoreCase));
        Assert.Empty(FtpTransferEngine.CaptureDroppedLocalPaths(null));
    }

    [Fact]
    public async Task FtpTransferEngine_ChangePermissionsCore_RestoresTempUnlockedParentOnCancelAndOnFinalApplyRejection()
    {
        // P2-01 (v1.2.1):
        // Parent "/locked" starts at 0200; target is 0750.
        // 1) Canceled right after temp unlock (0700) during re-listing -> MUST restore "/locked" back to 0200 (never leave 0700 behind!).
        var liveMode1 = new RemotePermissions(2, 0, 0, 0);
        using var cts = new CancellationTokenSource();
        int listCalls1 = 0;

        var resCancel = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/locked", "locked", IsDirectory: true, Size: 0, KnownSpecialBits: 0, KnownBasicMode: 200) },
            decimalOctalMode: 750,
            recursive: true,
            applyToFiles: false,
            applyToDirectories: true,
            listDirectoryAsync: (dir, token) =>
            {
                listCalls1++;
                if (listCalls1 == 1) throw new RemoteProtocolRejectionException("550", "550 Permission denied");
                cts.Cancel();
                throw new OperationCanceledException(token);
            },
            setPermissionsWithKindAsync: (path, _, mode, _, _) =>
            {
                Assert.True(RemotePermissionHelper.TryFromDecimalOctal(mode, out var next));
                liveMode1 = next;
                return Task.CompletedTask;
            },
            log: null,
            cts.Token,
            probeLivePermissionsAsync: (_, _, _) => Task.FromResult<RemotePermissions?>(liveMode1));

        Assert.True(resCancel.IsCanceled);
        Assert.Equal(0, resCancel.SucceededCount);
        Assert.Equal(200, liveMode1.DecimalOctalMode); // Restored from temporary 0700 back to original 0200!
        Assert.Empty(resCancel.Errors);

        // 2) Final apply (0750) rejected by server after children succeed -> MUST restore "/locked" from 0700 back to 0200!
        var liveMode2 = new RemotePermissions(2, 0, 0, 0);
        int listCalls2 = 0;

        var resFinalReject = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/locked", "locked", IsDirectory: true, Size: 0, KnownSpecialBits: 0, KnownBasicMode: 200) },
            decimalOctalMode: 750,
            recursive: true,
            applyToFiles: false,
            applyToDirectories: true,
            listDirectoryAsync: (dir, _) =>
            {
                listCalls2++;
                if (listCalls2 == 1) throw new RemoteProtocolRejectionException("550", "550 Permission denied");
                return Task.FromResult(Array.Empty<FluentFTP.FtpListItem>());
            },
            setPermissionsWithKindAsync: (path, _, mode, _, _) =>
            {
                if (mode == 750) throw new RemoteProtocolRejectionException("550", "550 Operation not permitted");
                Assert.True(RemotePermissionHelper.TryFromDecimalOctal(mode, out var next));
                liveMode2 = next;
                return Task.CompletedTask;
            },
            log: null,
            CancellationToken.None,
            probeLivePermissionsAsync: (_, _, _) => Task.FromResult<RemotePermissions?>(liveMode2));

        Assert.Equal(0, resFinalReject.SucceededCount);
        Assert.Equal(1, resFinalReject.FailedCount);
        Assert.Equal(200, liveMode2.DecimalOctalMode); // Restored from temporary 0700 back to original 0200!
    }

    [Fact]
    public async Task FtpTransferEngine_ChangePermissionsCore_AbortsTempUnlockOnStaleSelectionConflictAndNeverOverwritesExternalEditDuringRestore()
    {
        // P2-02 (v1.2.1):
        // 1) Stale selection says 0260, but live server attribute right before unlock is 0200 ->
        //    MUST detect conflict, skip temp unlock (0 chmod calls!), keep server at 0200, and report error!
        var liveModeConflict = new RemotePermissions(2, 0, 0, 0);
        var chmodsOnConflict = new List<int>();

        var resConflict = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/locked", "locked", IsDirectory: true, Size: 0, KnownSpecialBits: 0, KnownBasicMode: 260) },
            decimalOctalMode: 750,
            recursive: true,
            applyToFiles: false,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => throw new RemoteProtocolRejectionException("550", "550 Permission denied"),
            setPermissionsWithKindAsync: (_, _, mode, _, _) => { chmodsOnConflict.Add(mode); return Task.CompletedTask; },
            log: null,
            CancellationToken.None,
            probeLivePermissionsAsync: (_, _, _) => Task.FromResult<RemotePermissions?>(liveModeConflict));

        Assert.Equal(0, resConflict.SucceededCount);
        Assert.Equal(1, resConflict.FailedCount);
        Assert.Empty(chmodsOnConflict);
        Assert.Equal(200, liveModeConflict.DecimalOctalMode);

        // 2) Temp unlock succeeds (0200 -> 0700), then ANOTHER process edits "/locked" to 0755 before re-list fails ->
        //    Restore MUST notice current live value (0755 != temp 0700) and MUST NOT overwrite 0755 back to 0200!
        var liveModeExternal = new RemotePermissions(2, 0, 0, 0);
        var chmodsExternal = new List<int>();
        int listCalls = 0;

        var resExternal = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/locked", "locked", IsDirectory: true, Size: 0, KnownSpecialBits: 0, KnownBasicMode: 200) },
            decimalOctalMode: 750,
            recursive: true,
            applyToFiles: false,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) =>
            {
                listCalls++;
                if (listCalls == 2)
                {
                    // Another user concurrently changed permissions to 0755!
                    liveModeExternal = new RemotePermissions(7, 5, 5, 0);
                }
                throw new RemoteProtocolRejectionException("550", "550 Permission denied");
            },
            setPermissionsWithKindAsync: (_, _, mode, _, _) =>
            {
                chmodsExternal.Add(mode);
                Assert.True(RemotePermissionHelper.TryFromDecimalOctal(mode, out var next));
                liveModeExternal = next;
                return Task.CompletedTask;
            },
            log: null,
            CancellationToken.None,
            probeLivePermissionsAsync: (_, _, _) => Task.FromResult<RemotePermissions?>(liveModeExternal));

        Assert.Single(chmodsExternal); // Only the initial temp unlock (700); NO overwrite restore to 200!
        Assert.Equal(700, chmodsExternal[0]);
        Assert.Equal(755, liveModeExternal.DecimalOctalMode);
        Assert.Contains(resExternal.Errors, e => e.Contains("0755") || e.Contains("755"));
    }

    [Fact]
    public void ChmodDialogInputHelper_SingleUnknownItemRequiresExplicitInputAndProbedZeroDisplays000()
    {
        // P2-03 (v1.2.1):
        // 1) Single folder with unknown permissions (Chmod=0, RawPermissions="", Input="") and no live probe ->
        //    MUST NOT prefill "755" or "644"! InitialEditorText MUST be "" and RequiresExplicitInput MUST be true!
        var unknownDir = new FluentFTP.FtpListItem { Name = "secret_dir", Type = FluentFTP.FtpObjectType.Directory, Chmod = 0, RawPermissions = "", Input = "" };
        var unknownState = ChmodDialogInputHelper.ResolveInitialDialogState(new[] { unknownDir });
        Assert.True(unknownState.RequiresExplicitInput);
        Assert.Null(unknownState.InitialPermissions);
        Assert.Equal("", unknownState.InitialEditorText);
        Assert.False(ChmodDialogInputHelper.TryConfirmSelection(unknownState.InitialEditorText, false, false, false, false, out _, out _, out var errEmpty));
        Assert.Equal(ChmodConfirmError.InvalidMode, errEmpty);

        // 2) Same folder after single-item live probe returned 0000 -> displays "000" and "000 (---------)" accurately!
        var probed000State = ChmodDialogInputHelper.ResolveInitialDialogState(new[] { unknownDir }, probedSinglePermissions: new RemotePermissions(0, 0, 0, 0));
        Assert.False(probed000State.RequiresExplicitInput);
        Assert.Equal("000", probed000State.InitialEditorText);
        Assert.Equal("000 (---------)", probed000State.CurrentPermissionsLabel);
    }

    [Fact]
    public void FtpRemoteStorageClient_TryParseFtpSha256Reply_ParsesRfcHashAndXSha256AndRejectsNonSha256()
    {
        // P2-04 (v1.2.1): Verify strict SHA-256 parsing for RFC HASH and XSHA256 replies
        string hex = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

        // 1) RFC draft HASH response ("213 SHA-256 0-0 <64hex> /index.html")
        Assert.True(FtpRemoteStorageClient.TryParseFtpSha256Reply("213", $"SHA-256 0-0 {hex.ToUpperInvariant()} /index.html", null, out string parsedRfc, requireExplicitSha256AlgorithmTag: true));
        Assert.Equal(hex, parsedRfc);

        // 2) XSHA256 response ("250 <64hex>")
        Assert.True(FtpRemoteStorageClient.TryParseFtpSha256Reply("250", hex, null, out string parsedX, requireExplicitSha256AlgorithmTag: false));
        Assert.Equal(hex, parsedX);

        // 3) Reject non-SHA-256 algorithm on RFC HASH (e.g. SHA-1 / MD5) and reject error codes
        Assert.False(FtpRemoteStorageClient.TryParseFtpSha256Reply("213", $"SHA-1 0-0 {hex} /index.html", null, out _, requireExplicitSha256AlgorithmTag: true));
        Assert.False(FtpRemoteStorageClient.TryParseFtpSha256Reply("213", "SHA-256 0-0 da39a3ee5e6b4b0d3255bfef95601890afd80709 /index.html", null, out _, requireExplicitSha256AlgorithmTag: true));
        Assert.False(FtpRemoteStorageClient.TryParseFtpSha256Reply("502", hex, null, out _, requireExplicitSha256AlgorithmTag: false));
    }

    [Fact]
    public async Task FtpTransferEngine_VerifyAndBackupStagedOldBeforeFinalSwap_SkipsRedownloadWhenServerSha256MatchesIntactLocalBackupAndDownloadsOnMismatch()
    {
        // P2-04 (v1.2.1):
        // 1) When server reports SHA-256 matching the verified intact local backup -> DownloadCallCount MUST be 0 (zero redownload delay)!
        // 2) When server reports a DIFFERENT SHA-256 (same-second, same-size edit C) -> MUST download stagedOld and save C!
        string snapDir = Path.Combine(_tempRoot, "v121_p204_server_hash");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);

        string initialBk = Path.Combine(filesDir, "index.html");
        File.WriteAllText(initialBk, "CONTENT_A_16BYTE", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(initialBk);

        var snapshots = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        snapshots["/index.html"] = new BackupFileSnapshot(
            "/index.html", true, 16, new DateTime(2026, 12, 12, 5, 7, 21, DateTimeKind.Utc),
            initialBk, "files/index.html", shaA, false);

        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { initialBk };
        var summary = new UploadBackupSummary(
            Enabled: true,
            SnapshotDirectory: snapDir,
            CheckedCount: 1,
            BackedUpCount: 1,
            NewFileCount: 0,
            FailedCount: 0,
            TotalBytes: 16,
            WasCanceled: false,
            AuthFailed: false,
            AbortedUpload: false,
            AbortReason: null,
            Snapshots: snapshots,
            ManifestPath: Path.Combine(snapDir, "manifest.json"),
            FilesDirectory: filesDir,
            ManifestSyncRoot: new object(),
            UsedBackupLocalPaths: usedPaths,
            DirectoryMapper: new RemoteDirectoryLocalPathMapper(filesDir));

        var conn = new FtpConnectionInfo("127.0.0.1", 21, "user", "pass", EncryptionOption.PlainFtp);

        // Case 1: Server SHA-256 == shaA -> skips download completely!
        var matchingClient = new FakeStagedBackupClient("CONTENT_A_16BYTE", serverSha256: shaA);
        await FtpTransferEngine.VerifyAndBackupStagedOldBeforeFinalSwapAsync(
            matchingClient, "/.ftpdxold_staged", "/index.html", 16, summary, conn, "/", _ => { }, CancellationToken.None);
        Assert.Equal(1, matchingClient.Sha256CallCount);
        Assert.Equal(0, matchingClient.DownloadCallCount);

        // Case 2: Server SHA-256 differs (content C of same 16B) -> MUST download and preserve C!
        string tmpC = Path.Combine(_tempRoot, "v121_p204_c.tmp");
        File.WriteAllText(tmpC, "CONTENT_C_16BYTE", new UTF8Encoding(false));
        string shaC = FtpTransferEngine.ComputeFileSha256Strict(tmpC);
        var mismatchClient = new FakeStagedBackupClient("CONTENT_C_16BYTE", serverSha256: shaC);
        await FtpTransferEngine.VerifyAndBackupStagedOldBeforeFinalSwapAsync(
            mismatchClient, "/.ftpdxold_staged2", "/index.html", 16, summary, conn, "/", _ => { }, CancellationToken.None);
        Assert.Equal(1, mismatchClient.Sha256CallCount);
        Assert.Equal(1, mismatchClient.DownloadCallCount);
        Assert.Equal("CONTENT_C_16BYTE", File.ReadAllText(snapshots["/index.html"].BackupLocalPath, Encoding.UTF8));
    }

    [Fact]
    public async Task FtpTransferEngine_VerifyAndBackupStagedOldBeforeFinalSwap_ReBacksUpWhenLocalBackupIsModifiedOrDeletedDuringServerSha256Wait()
    {
        // P1-01 (v1.2.2):
        // Even if local backup is intact BEFORE querying server SHA-256 and server replies with matching SHA-256,
        // if another process modifies (same-length B) or deletes the local backup DURING the SHA-256 round-trip,
        // VerifyAndBackupStagedOldBeforeFinalSwapAsync MUST re-verify local backup AFTER receiving the reply,
        // refuse early skip, download stagedOld (original A), save it under a new unique path, and verify SHA-256!
        var conn = new FtpConnectionInfo("127.0.0.1", 21, "user", "pass", EncryptionOption.PlainFtp);

        // Case 1: Local backup modified to same-length B during TryGetRemoteFileSha256Async wait
        string snapDir1 = Path.Combine(_tempRoot, "v122_p101_edit_during_wait");
        string filesDir1 = Path.Combine(snapDir1, "files");
        Directory.CreateDirectory(filesDir1);
        string bk1 = Path.Combine(filesDir1, "index.html");
        File.WriteAllText(bk1, "ORIGINAL_A_16BYT", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(bk1);

        var snaps1 = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        snaps1["/index.html"] = new BackupFileSnapshot("/index.html", true, 16, DateTime.UtcNow, bk1, "files/index.html", shaA, false);
        var summary1 = new UploadBackupSummary(
            true, snapDir1, 1, 1, 0, 0, 16, false, false, false, null,
            snaps1, Path.Combine(snapDir1, "manifest.json"), filesDir1, new object(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { bk1 },
            new RemoteDirectoryLocalPathMapper(filesDir1));

        var editClient = new FakeStagedBackupClient(
            "ORIGINAL_A_16BYT",
            serverSha256: shaA,
            onSha256Query: () => File.WriteAllText(bk1, "TAMPERED_B_16BYT", new UTF8Encoding(false)));

        await FtpTransferEngine.VerifyAndBackupStagedOldBeforeFinalSwapAsync(
            editClient, "/.ftpdxold_1", "/index.html", 16, summary1, conn, "/", _ => { }, CancellationToken.None);

        Assert.Equal(1, editClient.Sha256CallCount);
        Assert.Equal(1, editClient.DownloadCallCount);
        var savedSnap1 = snaps1["/index.html"];
        Assert.NotEqual(bk1, savedSnap1.BackupLocalPath);
        Assert.True(File.Exists(savedSnap1.BackupLocalPath));
        Assert.Equal("ORIGINAL_A_16BYT", File.ReadAllText(savedSnap1.BackupLocalPath, Encoding.UTF8));
        Assert.Equal(shaA, savedSnap1.Sha256);

        // Case 2: Local backup DELETED during TryGetRemoteFileSha256Async wait
        string snapDir2 = Path.Combine(_tempRoot, "v122_p101_delete_during_wait");
        string filesDir2 = Path.Combine(snapDir2, "files");
        Directory.CreateDirectory(filesDir2);
        string bk2 = Path.Combine(filesDir2, "index.html");
        File.WriteAllText(bk2, "ORIGINAL_A_16BYT", new UTF8Encoding(false));

        var snaps2 = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        snaps2["/index.html"] = new BackupFileSnapshot("/index.html", true, 16, DateTime.UtcNow, bk2, "files/index.html", shaA, false);
        var summary2 = new UploadBackupSummary(
            true, snapDir2, 1, 1, 0, 0, 16, false, false, false, null,
            snaps2, Path.Combine(snapDir2, "manifest.json"), filesDir2, new object(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { bk2 },
            new RemoteDirectoryLocalPathMapper(filesDir2));

        var deleteClient = new FakeStagedBackupClient(
            "ORIGINAL_A_16BYT",
            serverSha256: shaA,
            onSha256Query: () => File.Delete(bk2));

        await FtpTransferEngine.VerifyAndBackupStagedOldBeforeFinalSwapAsync(
            deleteClient, "/.ftpdxold_2", "/index.html", 16, summary2, conn, "/", _ => { }, CancellationToken.None);

        Assert.Equal(1, deleteClient.Sha256CallCount);
        Assert.Equal(1, deleteClient.DownloadCallCount);
        var savedSnap2 = snaps2["/index.html"];
        Assert.True(File.Exists(savedSnap2.BackupLocalPath));
        Assert.Equal("ORIGINAL_A_16BYT", File.ReadAllText(savedSnap2.BackupLocalPath, Encoding.UTF8));
        Assert.Equal(shaA, savedSnap2.Sha256);
    }

    [Fact]
    public void FtpTransferEngine_CaptureDroppedLocalPaths_PreservesTrailingFullWidthAndAsciiSpacesWithoutSelectingWrongFile()
    {
        // P1-02 (v1.2.2):
        // Coexisting "案内" (content B) and "案内\u3000" (trailing full-width space, content A):
        // Dropping ONLY "案内\u3000" MUST preserve the exact path with trailing \u3000 (NEVER trim to "案内"!),
        // and dropping BOTH MUST keep both items distinct (count == 2)!
        string root = Path.Combine(_tempRoot, "v122_p102_spaces");
        Directory.CreateDirectory(root);

        string noSpaceFile = Path.Combine(root, "案内");
        string fullWidthSpaceFile = Path.Combine(root, "案内\u3000");
        File.WriteAllText(noSpaceFile, "CONTENT_B_NO_SPACE", new UTF8Encoding(false));
        File.WriteAllText(fullWidthSpaceFile, "CONTENT_A_FULLWIDTH_SPACE", new UTF8Encoding(false));

        var singleCaptured = FtpTransferEngine.CaptureDroppedLocalPaths(new[] { fullWidthSpaceFile });
        Assert.Single(singleCaptured);
        Assert.Equal(fullWidthSpaceFile, singleCaptured[0].LocalPath);
        Assert.False(singleCaptured[0].IsDirectory);
        Assert.False(singleCaptured[0].IsTypeUnknown);

        var bothCaptured = FtpTransferEngine.CaptureDroppedLocalPaths(new[] { fullWidthSpaceFile, noSpaceFile });
        Assert.Equal(2, bothCaptured.Length);
        Assert.Contains(bothCaptured, x => x.LocalPath == fullWidthSpaceFile);
        Assert.Contains(bothCaptured, x => x.LocalPath == noSpaceFile);

        // Full-width trailing space folder also preserved cleanly
        string fullWidthDir = Path.Combine(root, "資料\u3000");
        Directory.CreateDirectory(fullWidthDir);
        var dirCaptured = FtpTransferEngine.CaptureDroppedLocalPaths(new[] { fullWidthDir });
        Assert.Single(dirCaptured);
        Assert.Equal(fullWidthDir, dirCaptured[0].LocalPath);
        Assert.True(dirCaptured[0].IsDirectory);

        // On non-Windows (POSIX), ASCII trailing space is also distinct and MUST be preserved!
        if (!OperatingSystem.IsWindows())
        {
            string asciiSpaceFile = Path.Combine(root, "note ");
            string asciiPlainFile = Path.Combine(root, "note");
            File.WriteAllText(asciiSpaceFile, "WITH_ASCII_SPACE", new UTF8Encoding(false));
            File.WriteAllText(asciiPlainFile, "WITHOUT_SPACE", new UTF8Encoding(false));

            var asciiBoth = FtpTransferEngine.CaptureDroppedLocalPaths(new[] { asciiSpaceFile, asciiPlainFile });
            Assert.Equal(2, asciiBoth.Length);
            Assert.Contains(asciiBoth, x => x.LocalPath == asciiSpaceFile);
            Assert.Contains(asciiBoth, x => x.LocalPath == asciiPlainFile);
        }
    }

    [Fact]
    public async Task FtpTransferEngine_ChangePermissionsCore_InFlightCancelDuringTempUnlockRestoresOrReportsUncertain()
    {
        // P2-01 (v1.2.2):
        // Case 1: Server applies temp unlock 0700 to "/locked" (was 0200), then cancel fires BEFORE reply arrives ->
        //         MUST track "/locked" in activeTempUnlocks, probe live 0700, restore back to 0200, and verify!
        var liveMode1 = new RemotePermissions(2, 0, 0, 0);
        using var cts1 = new CancellationTokenSource();

        var resRestored = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/locked", "locked", IsDirectory: true, Size: 0, KnownSpecialBits: 0, KnownBasicMode: 200) },
            decimalOctalMode: 750,
            recursive: true,
            applyToFiles: false,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => throw new RemoteProtocolRejectionException("550", "550 Permission denied"),
            setPermissionsWithKindAsync: (path, _, mode, _, token) =>
            {
                Assert.True(RemotePermissionHelper.TryFromDecimalOctal(mode, out var next));
                liveMode1 = next; // server applied 0700!
                if (mode == 700 && token.CanBeCanceled)
                {
                    cts1.Cancel();
                    throw new RemoteChmodDispatchUncertainException(path);
                }
                return Task.CompletedTask;
            },
            log: null,
            cts1.Token,
            probeLivePermissionsAsync: (_, _, _) => Task.FromResult<RemotePermissions?>(liveMode1));

        Assert.True(resRestored.IsCanceled);
        Assert.Equal(200, liveMode1.DecimalOctalMode); // Restored from 0700 back to 0200!
        Assert.Equal(0, resRestored.UncertainCount);
        Assert.Empty(resRestored.Errors);

        // Case 2: Same in-flight cancel, EXCEPT post-cancel restore is rejected by server ->
        //         MUST report "/locked" in UncertainCount (1), UncertainPaths, and Errors!
        var liveMode2 = new RemotePermissions(2, 0, 0, 0);
        using var cts2 = new CancellationTokenSource();

        var resRestoreFailed = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/locked", "locked", IsDirectory: true, Size: 0, KnownSpecialBits: 0, KnownBasicMode: 200) },
            decimalOctalMode: 750,
            recursive: true,
            applyToFiles: false,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => throw new RemoteProtocolRejectionException("550", "550 Permission denied"),
            setPermissionsWithKindAsync: (path, _, mode, _, token) =>
            {
                if (mode == 700)
                {
                    liveMode2 = new RemotePermissions(7, 0, 0, 0);
                    cts2.Cancel();
                    throw new RemoteChmodDispatchUncertainException(path);
                }
                throw new RemoteProtocolRejectionException("550", "550 Restore denied");
            },
            log: null,
            cts2.Token,
            probeLivePermissionsAsync: (_, _, _) => Task.FromResult<RemotePermissions?>(liveMode2));

        Assert.True(resRestoreFailed.IsCanceled);
        Assert.Equal(1, resRestoreFailed.UncertainCount);
        Assert.NotNull(resRestoreFailed.UncertainPaths);
        Assert.Contains("/locked", resRestoreFailed.UncertainPaths!);
        Assert.NotEmpty(resRestoreFailed.Errors);
    }

    [Fact]
    public async Task FtpTransferEngine_SameLeafFilesFromDifferentFolders_ReportsCollisionInConfirmAndPreviewWithoutSilentDrop()
    {
        // P2-02 (v1.2.2):
        // Two different files "one/info.txt" and "two/info.txt" dropped to the same remote folder "/site":
        // 1) FormatUploadConfirmDisplayItems MUST show parent folder names ("one/info.txt", "two/info.txt") and conflictCount == 1!
        // 2) BuildUploadPreviewAsync MUST produce 1 job ("one/info.txt") + 1 ScanError ("two/info.txt" conflict) -> total == 2 (never silently dropped)!
        string root = Path.Combine(_tempRoot, "v122_p202_sameleaf");
        string dirOne = Path.Combine(root, "one");
        string dirTwo = Path.Combine(root, "two");
        Directory.CreateDirectory(dirOne);
        Directory.CreateDirectory(dirTwo);

        string fileOne = Path.Combine(dirOne, "info.txt");
        string fileTwo = Path.Combine(dirTwo, "info.txt");
        string fileOther = Path.Combine(dirOne, "other.txt");
        File.WriteAllText(fileOne, "FROM_ONE", new UTF8Encoding(false));
        File.WriteAllText(fileTwo, "FROM_TWO", new UTF8Encoding(false));
        File.WriteAllText(fileOther, "OTHER", new UTF8Encoding(false));

        var targets = FtpTransferEngine.CaptureDroppedLocalPaths(new[] { fileOne, fileTwo });
        Assert.Equal(2, targets.Length);

        var display = FtpTransferEngine.FormatUploadConfirmDisplayItems(targets, "(unknown)", out int conflicts);
        Assert.Equal(1, conflicts);
        Assert.Equal(new[] { "one/info.txt", "two/info.txt" }, display);

        // Non-colliding targets keep clean leaf-only display with 0 conflicts
        var nonColliding = FtpTransferEngine.CaptureDroppedLocalPaths(new[] { fileOne, fileOther });
        var displayOk = FtpTransferEngine.FormatUploadConfirmDisplayItems(nonColliding, "(unknown)", out int noConflicts);
        Assert.Equal(0, noConflicts);
        Assert.Equal(new[] { "info.txt", "other.txt" }, displayOk);

        // BuildUploadPreviewAsync records the second conflicting file in ScanErrors (never silently dropped!)
        var preview = await FtpTransferEngine.BuildUploadPreviewAsync(targets, "/site", null, CancellationToken.None);
        Assert.Equal(1, preview.TotalFiles);
        Assert.Equal(fileOne, preview.Jobs[0].LocalPath);
        Assert.Equal(1, preview.ScanErrorCount);
        Assert.NotNull(preview.ScanErrors);
        Assert.Single(preview.ScanErrors!);
        Assert.Equal(TransferJobKind.UploadConflict, preview.ScanErrors![0].Job.Kind);
        Assert.Equal(fileTwo, preview.ScanErrors![0].Job.LocalPath);
        Assert.Contains("/site/info.txt", preview.ScanErrors![0].ErrorMessage);
    }

    [Fact]
    public async Task FtpTransferEngine_IsMissingDirectoryListingCodeAndExistenceListCore_Handles501NewFolderAndLegacyListAFallback()
    {
        // P2-03 & P2-04 (v1.2.2):
        // 1) IsMissingDirectoryListingCode recognizes 550, 501 (pyftpdlib "501 No such directory."), and 553,
        //    while rejecting transient 450 or generic 500!
        Assert.True(FtpTransferEngine.IsMissingDirectoryListingCode(new RemoteProtocolRejectionException("501", "501 No such directory.")));
        Assert.True(FtpTransferEngine.IsMissingDirectoryListingCode(new RemoteProtocolRejectionException("550", "550 Not found.")));
        Assert.True(FtpTransferEngine.IsMissingDirectoryListingCode(new RemoteProtocolRejectionException("553", "553 Invalid path.")));
        Assert.False(FtpTransferEngine.IsMissingDirectoryListingCode(new RemoteProtocolRejectionException("500", "500 Syntax error")));
        Assert.False(FtpTransferEngine.IsMissingDirectoryListingCode(new IOException("450 Temporarily unavailable")));

        // 2) P2-03: On MLST server where "/site/assets" doesn't exist and MLSD/LIST all return 501,
        //    GetFtpListingForExistenceCheckCoreAsync propagates the original 501 exception so CheckRemoteFileExistsThreeStateFtpAsync climbs to "/site"!
        var ex501 = await Assert.ThrowsAsync<RemoteProtocolRejectionException>(async () =>
            await FtpTransferEngine.GetFtpListingForExistenceCheckCoreAsync(
                "/site/assets",
                supportsMlst: true,
                strictListWithOptionAsync: (_, _, _) => throw new RemoteProtocolRejectionException("501", "501 No such directory."),
                CancellationToken.None));
        Assert.Equal("501", ex501.StatusCode);

        // 3) P2-04: On legacy FTP (no MLST/MLSD) where LIST -a returns 550 or 501,
        //    GetFtpListingForExistenceCheckCoreAsync falls back to plain ForceList and finds visible ".ftpdxtmp_abc" cleanly!
        foreach (string rejectCode in new[] { "550", "501" })
        {
            var (items, usedPlain) = await FtpTransferEngine.GetFtpListingForExistenceCheckCoreAsync(
                "/site/assets",
                supportsMlst: false,
                strictListWithOptionAsync: (dir, opt, _) =>
                {
                    if (opt.HasFlag(FluentFTP.FtpListOption.AllFiles))
                    {
                        throw new RemoteProtocolRejectionException(rejectCode, $"{rejectCode} LIST -a not supported");
                    }
                    return Task.FromResult(new[]
                    {
                        new FluentFTP.FtpListItem { Name = ".ftpdxtmp_abc", FullName = "/site/assets/.ftpdxtmp_abc", Type = FluentFTP.FtpObjectType.File, Size = 17 }
                    });
                },
                CancellationToken.None);

            Assert.True(usedPlain);
            Assert.Single(items);
            Assert.Equal(".ftpdxtmp_abc", items[0].Name);
            Assert.Equal(17L, items[0].Size);
        }
    }

    [Fact]
    public async Task SafeUploadCore_LocalBackupTamperedOrDeletedDuringFinalMainCheck_ReBacksUpBeforeSwapOrProtectsStagedOld()
    {
        // P1-01 (v1.2.3):
        // Case 1: After BackupStagedOldBeforeFinalSwapAsync succeeds, local backup is deleted DURING CheckMainExistsAsync (MLST wait)!
        //         ExecuteSafeUploadCoreAsync MUST detect VerifyLocalBackupStillIntactBeforeSwap()==false right before RenameAsync(temp->main),
        //         re-run BackupStagedOldBeforeFinalSwapAsync on oldRemote, and only swap once intact!
        string workDir = Path.Combine(_tempRoot, "v123_p101_finalcheck");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_CONTENT_16B!", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        bool localBackupIntact = true;
        bool deletedOnceDuringMainCheck = false;
        int backupCalls1 = 0;
        bool staged1 = false;
        int deleteOldCalls1 = 0;

        var opsRebackupBeforeSwap = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(16L),
            CheckMainExistsAsync = (_, _) =>
            {
                if (staged1)
                {
                    // Simulate local backup deleted ONCE during the final MLST CheckMainExistsAsync wait!
                    if (!deletedOnceDuringMainCheck)
                    {
                        deletedOnceDuringMainCheck = true;
                        localBackupIntact = false;
                    }
                    return Task.FromResult(RemoteFileExistence.NotFound);
                }
                return Task.FromResult(RemoteFileExistence.Exists);
            },
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            RenameAsync = (src, dst, _) =>
            {
                if (src == "/index.html") staged1 = true;
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => { deleteOldCalls1++; return Task.FromResult(true); },
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
            BackupStagedOldBeforeFinalSwapAsync = (_, _, _) =>
            {
                backupCalls1++;
                localBackupIntact = true;
                return Task.CompletedTask;
            },
            VerifyLocalBackupStillIntactBeforeSwap = () => localBackupIntact
        };

        var out1 = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess-p101-c1", localSrc, "/index.html", 16L, opsRebackupBeforeSwap, null, _ => { }, CancellationToken.None);
        Assert.Equal(SafeUploadOutcome.Completed, out1);
        Assert.Equal(2, backupCalls1); // initial check + re-backup triggered after CheckMainExistsAsync!
        Assert.Equal(1, deleteOldCalls1);

        // Case 2: Local backup disappears DURING RenameAsync(temp->main), and post-swap re-backup of oldRemote fails ->
        //         MUST NOT call DeleteOldAndVerifyGoneAsync(oldRemote) so old version A remains safely on server!
        bool localIntact2 = true;
        bool staged2 = false;
        bool swapped2 = false;
        int deleteOldCalls2 = 0;

        var opsProtectOldAfterSwap = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(16L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(staged2 ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            RenameAsync = (src, dst, _) =>
            {
                if (src == "/index.html") staged2 = true;
                else if (dst == "/index.html")
                {
                    swapped2 = true;
                    // Local backup deleted right during final rename!
                    localIntact2 = false;
                }
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => { deleteOldCalls2++; return Task.FromResult(true); },
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
            BackupStagedOldBeforeFinalSwapAsync = (_, _, _) =>
            {
                if (swapped2) throw new IOException("550 Denied downloading oldRemote after swap");
                return Task.CompletedTask;
            },
            VerifyLocalBackupStillIntactBeforeSwap = () => localIntact2
        };

        await Assert.ThrowsAsync<NonRetryableTransferException>(async () =>
            await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-p101-c2", localSrc, "/index.html", 16L, opsProtectOldAfterSwap, null, _ => { }, CancellationToken.None));
        Assert.Equal(0, deleteOldCalls2); // Server copy of oldRemote MUST NOT be deleted!

        // Case 3: ReconcileBackupSummaryWithLiveFiles drops deleted/corrupted local backup from BackedUpCount!
        string bkMissing = Path.Combine(workDir, "gone.html");
        var snaps3 = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        snaps3["/index.html"] = new BackupFileSnapshot("/index.html", true, 16, DateTime.UtcNow, bkMissing, "files/index.html", new string('a', 64), false);
        var rawSummary = new UploadBackupSummary(true, workDir, 1, 1, 0, 0, 16, false, false, false, null, snaps3);
        var reconciled = FtpTransferEngine.ReconcileBackupSummaryWithLiveFiles(rawSummary);
        Assert.NotNull(reconciled);
        Assert.Equal(0, reconciled!.BackedUpCount);
    }

    [Fact]
    public async Task FtpTransferEngine_BuildUploadPreview_SameNamedTopLevelFolders_BlocksEntireSecondFolderWithoutSendingUniqueFiles()
    {
        // P1-02 (v1.2.3):
        // Two same-named folders "one/assets" (contains a.txt) and "two/assets" (contains unique b.txt):
        // Preview MUST include ONLY one/assets/a.txt and record two/assets as UploadConflict (b.txt MUST NEVER be queued!).
        string root = Path.Combine(_tempRoot, "v123_p102_same_folders");
        string dir1 = Path.Combine(root, "one", "assets");
        string dir2 = Path.Combine(root, "two", "assets");
        Directory.CreateDirectory(dir1);
        Directory.CreateDirectory(dir2);

        string fileA = Path.Combine(dir1, "a.txt");
        string fileB = Path.Combine(dir2, "b.txt");
        File.WriteAllText(fileA, "FROM_ONE_A", new UTF8Encoding(false));
        File.WriteAllText(fileB, "FROM_TWO_B", new UTF8Encoding(false));

        var targets = FtpTransferEngine.CaptureDroppedLocalPaths(new[] { dir1, dir2 });
        Assert.Equal(2, targets.Length);

        var preview = await FtpTransferEngine.BuildUploadPreviewAsync(targets, "/site", null, CancellationToken.None);
        Assert.Equal(1, preview.TotalFiles);
        Assert.Single(preview.Jobs);
        Assert.Equal(fileA, preview.Jobs[0].LocalPath);
        Assert.DoesNotContain(preview.Jobs, j => j.LocalPath == fileB);

        Assert.NotNull(preview.ScanErrors);
        Assert.Single(preview.ScanErrors!);
        Assert.Equal(TransferJobKind.UploadConflict, preview.ScanErrors![0].Job.Kind);
        Assert.Equal(dir2, preview.ScanErrors![0].Job.LocalPath);
    }

    [Fact]
    public void FtpTransferEngine_PartitionRetryItemsWithUnsupported_ExcludesUploadConflictFromBatchRetry()
    {
        // P2-01 (v1.2.3):
        // Mix of a genuine network-failed upload ("contact.txt") and a conflict-excluded upload ("two/info.txt"):
        // PartitionRetryItemsWithUnsupported MUST route ONLY contact.txt to FileItems and keep two/info.txt in UnsupportedItems
        // so batch "Retry Failed" NEVER overwrites the adopted one/info.txt!
        var conflictItem = new FailedTransferItem(
            new TransferJob("/site/info.txt", "/tmp/two/info.txt", 12, IsUpload: true, Kind: TransferJobKind.UploadConflict),
            "Same destination conflict", DateTime.Now, "s|21|u|0", "s", 21, "u", "sess");
        var networkFailedItem = new FailedTransferItem(
            new TransferJob("/site/contact.txt", "/tmp/contact.txt", 24, IsUpload: true, Kind: TransferJobKind.FileTransfer),
            "Connection reset", DateTime.Now, "s|21|u|0", "s", 21, "u", "sess");

        var (files, dirs, excluded) = FtpTransferEngine.PartitionRetryItemsWithUnsupported(new[] { conflictItem, networkFailedItem });
        Assert.Single(files);
        Assert.Equal("/site/contact.txt", files[0].Job.RemotePath);
        Assert.Empty(dirs);
        Assert.Single(excluded);
        Assert.Equal(TransferJobKind.UploadConflict, excluded[0].Job.Kind);
        Assert.Equal("/tmp/two/info.txt", excluded[0].Job.LocalPath);
    }

    [Fact]
    public void FtpTransferEngine_FormatUploadConfirmDisplayItems_DistinguishesSameNamedParentFoldersAndSurfacesConflictsPastEighthItem()
    {
        // P2-02 (v1.2.3):
        // 1) "one/data/info.txt" vs "two/data/info.txt" share the same immediate parent ("data") ->
        //    MUST climb to 3 segments ("one/data/info.txt" vs "two/data/info.txt") and mark Adopted vs Skipped!
        var sameParentTargets = new[]
        {
            new LocalSelectionTarget(Path.Combine(_tempRoot, "one", "data", "info.txt"), IsDirectory: false),
            new LocalSelectionTarget(Path.Combine(_tempRoot, "two", "data", "info.txt"), IsDirectory: false)
        };
        var disp1 = FtpTransferEngine.FormatUploadConfirmDisplayItems(sameParentTargets, "(unknown)", out int conf1, out string[] details1);
        Assert.Equal(1, conf1);
        Assert.Equal(new[] { "one/data/info.txt", "two/data/info.txt" }, disp1);
        Assert.Equal(2, details1.Length);
        Assert.Contains("one/data/info.txt", details1[0]);
        Assert.Contains("two/data/info.txt", details1[1]);

        // Reversing selection order flips which path is listed first (Adopted)!
        var reversedTargets = new[] { sameParentTargets[1], sameParentTargets[0] };
        var dispRev = FtpTransferEngine.FormatUploadConfirmDisplayItems(reversedTargets, "(unknown)", out int confRev, out string[] detailsRev);
        Assert.Equal(1, confRev);
        Assert.Equal(new[] { "two/data/info.txt", "one/data/info.txt" }, dispRev);
        Assert.Contains("two/data/info.txt", detailsRev[0]);
        Assert.Contains("one/data/info.txt", detailsRev[1]);

        // 2) 8 distinct files followed by 2 conflicting items at index 8 & 9 ->
        //    conflictDetailLines STILL contains both distinguishing paths even though main list truncates at 8!
        var tenTargets = new List<LocalSelectionTarget>();
        for (int i = 1; i <= 8; i++)
        {
            tenTargets.Add(new LocalSelectionTarget(Path.Combine(_tempRoot, $"f{i}.txt"), IsDirectory: false));
        }
        tenTargets.Add(sameParentTargets[0]);
        tenTargets.Add(sameParentTargets[1]);

        var disp10 = FtpTransferEngine.FormatUploadConfirmDisplayItems(tenTargets, "(unknown)", out int conf10, out string[] details10);
        Assert.Equal(10, disp10.Length);
        Assert.Equal(1, conf10);
        Assert.Equal(2, details10.Length);
        Assert.Contains("one/data/info.txt", details10[0]);
        Assert.Contains("two/data/info.txt", details10[1]);
    }

    [Fact]
    public async Task FtpTransferEngine_ChangePermissionsCore_DisconnectDuringTempUnlockWithFailedReconnectReportsUncertainCount()
    {
        // P2-03 (v1.2.3):
        // Parent "/locked" (0200) -> temp unlock 0700 is applied by server, then socket drops and reconnect fails (421)
        // WITHOUT user cancellation!
        // Because live probe also fails during outage, UncertainCount MUST be 1 and UncertainPaths MUST contain "/locked"!
        bool serverNowDisconnected = false;
        var res = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/locked", "locked", IsDirectory: true, Size: 0, KnownSpecialBits: 0, KnownBasicMode: 200) },
            decimalOctalMode: 750,
            recursive: true,
            applyToFiles: false,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => throw new RemoteProtocolRejectionException("550", "550 Permission denied"),
            setPermissionsWithKindAsync: (path, _, mode, _, _) =>
            {
                serverNowDisconnected = true;
                throw new IOException("421 Service not available, closing control connection");
            },
            log: null,
            CancellationToken.None,
            probeLivePermissionsAsync: (_, _, _) =>
            {
                if (serverNowDisconnected) throw new IOException("421 Reconnect failed");
                return Task.FromResult<RemotePermissions?>(new RemotePermissions(2, 0, 0, 0));
            });

        Assert.False(res.IsCanceled);
        Assert.Equal(0, res.SucceededCount);
        Assert.Equal(1, res.FailedCount);
        Assert.Equal(1, res.UncertainCount);
        Assert.NotNull(res.UncertainPaths);
        Assert.Contains("/locked", res.UncertainPaths!);
    }

    [Fact]
    public async Task FtpTransferEngine_GetFtpListingForExistenceCheckCore_Preserves550OverMlsd502AndChecksPlainListOnEmptyListAWhenMlstSupported()
    {
        // P2-04 (v1.2.3):
        // Server advertises MLST (supportsMlst=true), rejects MLSD with 502, LIST -a with 501, and plain LIST with 550 (missing dir) ->
        // MUST throw 550 (IsMissingDirectoryListingCode == true), NOT the initial 502!
        var exP204 = await Assert.ThrowsAsync<RemoteProtocolRejectionException>(async () =>
            await FtpTransferEngine.GetFtpListingForExistenceCheckCoreAsync(
                "/site/assets",
                supportsMlst: true,
                strictListWithOptionAsync: (_, opt, _) =>
                {
                    if (opt == FluentFTP.FtpListOption.Auto)
                        throw new RemoteProtocolRejectionException("502", "502 MLSD not implemented");
                    if (opt.HasFlag(FluentFTP.FtpListOption.AllFiles))
                        throw new RemoteProtocolRejectionException("501", "501 Option -a not supported");
                    throw new RemoteProtocolRejectionException("550", "550 No such directory");
                },
                CancellationToken.None));
        Assert.Equal("550", exP204.StatusCode);
        Assert.True(FtpTransferEngine.IsMissingDirectoryListingCode(exP204));

        // P2-05 (v1.2.3):
        // Server advertises MLST (supportsMlst=true), rejects MLSD with 501/502, returns EMPTY 0 items for LIST -a (success!),
        // while plain LIST returns the uploaded temp file "._ftpdx_temp.ftpdxtmp" (17 bytes) ->
        // MUST cross-check plain LIST and return the temp file with usedPlainListFallback == true!
        var (itemsP205, usedPlain) = await FtpTransferEngine.GetFtpListingForExistenceCheckCoreAsync(
            "/site/assets",
            supportsMlst: true,
            strictListWithOptionAsync: (_, opt, _) =>
            {
                if (opt == FluentFTP.FtpListOption.Auto)
                    throw new RemoteProtocolRejectionException("502", "502 MLSD disabled");
                if (opt.HasFlag(FluentFTP.FtpListOption.AllFiles))
                    return Task.FromResult(Array.Empty<FluentFTP.FtpListItem>());
                return Task.FromResult(new[]
                {
                    new FluentFTP.FtpListItem { Name = "._ftpdx_temp.ftpdxtmp", FullName = "/site/assets/._ftpdx_temp.ftpdxtmp", Type = FluentFTP.FtpObjectType.File, Size = 17 }
                });
            },
            CancellationToken.None);

        Assert.True(usedPlain);
        Assert.Single(itemsP205);
        Assert.Equal("._ftpdx_temp.ftpdxtmp", itemsP205[0].Name);
        Assert.Equal(17L, itemsP205[0].Size);
    }

    [Fact]
    public async Task SafeUploadCore_ConcurrentFileAppearingDuringTempSizeCheckOrRebackup_BlocksOverwriteAndProtectsD()
    {
        // P1-01 (v1.2.4):
        // After MAIN -> OLD staging succeeds, another user writes file D to "/index.html"
        // DURING VerifyUploadedTempSizeAsync (final temp size check)!
        // Because final CheckMainExistsAsync now runs IMMEDIATELY before RenameAsync(temp -> main),
        // D MUST be detected -> ManualReviewRequired (RenameAsync(temp->main) MUST NOT execute!).
        string workDir = Path.Combine(_tempRoot, "v124_p101_concurrent_d");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        bool staged = false;
        bool concurrentDCreated = false;
        int tempVerifyCalls = 0;
        bool finalRenameCalled = false;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) =>
            {
                tempVerifyCalls++;
                // During final temp verification after staging, another user creates file D at /index.html!
                if (staged) concurrentDCreated = true;
                return Task.FromResult(15L);
            },
            CheckMainExistsAsync = (_, _) =>
            {
                if (!staged) return Task.FromResult(RemoteFileExistence.Exists);
                return Task.FromResult(concurrentDCreated ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound);
            },
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            RenameAsync = (src, dst, _) =>
            {
                if (src == "/index.html") staged = true;
                else if (dst == "/index.html") finalRenameCalled = true;
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
            BackupStagedOldBeforeFinalSwapAsync = (_, _, _) => Task.CompletedTask,
            VerifyLocalBackupStillIntactBeforeSwap = () => true
        };

        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(async () =>
            await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v124-p101", localSrc, "/index.html", 15L, ops, null, _ => { }, CancellationToken.None));

        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex.Outcome);
        Assert.False(finalRenameCalled); // D was NEVER overwritten!
        Assert.True(tempVerifyCalls >= 2);
    }

    [Fact]
    public async Task SafeUploadCore_TempTruncatedDuringLocalBackupRefetch_AbortsSwapAndRollsBackOld()
    {
        // P2-01 (v1.2.4):
        // Initial final temp verification sees 15B, then local backup requires re-fetch from oldRemote,
        // and DURING that re-fetch the server's temp file is truncated from 15B to 3B!
        // ExecuteSafeUploadCoreAsync MUST re-verify temp size after re-backup, abort final rename, and roll back OLD -> MAIN!
        string workDir = Path.Combine(_tempRoot, "v124_p201_temp_short");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        bool staged = false;
        bool localIntact = true;
        bool tempTruncated = false;
        bool finalRenameCalled = false;
        bool rolledBack = false;
        int backupCalls = 0;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) =>
            {
                if (staged && !tempTruncated)
                {
                    // Simulate local backup disappearing right during first final temp check -> triggers re-backup
                    localIntact = false;
                }
                return Task.FromResult(tempTruncated ? 3L : 15L);
            },
            CheckMainExistsAsync = (_, _) => Task.FromResult(staged ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            RenameAsync = (src, dst, _) =>
            {
                if (src == "/index.html") staged = true;
                else if (dst == "/index.html") finalRenameCalled = true;
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => { rolledBack = true; return Task.FromResult(RollbackOutcome.Restored); },
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
            BackupStagedOldBeforeFinalSwapAsync = (_, _, _) =>
            {
                backupCalls++;
                localIntact = true;
                if (backupCalls >= 2)
                {
                    // During re-backup, server temp file gets truncated to 3 bytes!
                    tempTruncated = true;
                }
                return Task.CompletedTask;
            },
            VerifyLocalBackupStillIntactBeforeSwap = () => localIntact
        };

        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(async () =>
            await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v124-p201", localSrc, "/index.html", 15L, ops, null, _ => { }, CancellationToken.None));

        Assert.False(finalRenameCalled); // Truncated 3-byte file MUST NEVER be published!
        Assert.True(rolledBack);         // Old version A MUST be rolled back!
        Assert.Contains("3", ex.Message);
        Assert.Contains("15", ex.Message);
    }

    [Fact]
    public async Task FtpTransferEngine_PartitionApprovedUploadTopTargets_BlocksSecondItemEvenWhenFirstMovedOrSecondMoved()
    {
        // P1-02 (v1.2.4):
        // Even if the 1st item ("one/info.txt" or "one/assets") is moved/deleted while confirmation dialog is open,
        // PartitionApprovedUploadTopTargets MUST still keep "one/..." as the sole adopted target and classify
        // "two/..." as TransferJobKind.UploadConflict (NEVER substituting "two/..." and NEVER making "two/..." retryable!).
        string root = Path.Combine(_tempRoot, "v124_p102_moved");
        string dir1 = Path.Combine(root, "one");
        string dir2 = Path.Combine(root, "two");
        Directory.CreateDirectory(dir1);
        Directory.CreateDirectory(dir2);

        string f1 = Path.Combine(dir1, "info.txt");
        string f2 = Path.Combine(dir2, "info.txt");
        File.WriteAllText(f1, "FROM_ONE", new UTF8Encoding(false));
        File.WriteAllText(f2, "FROM_TWO", new UTF8Encoding(false));

        var targets = FtpTransferEngine.CaptureDroppedLocalPaths(new[] { f1, f2 });

        // Move f1 away while confirm dialog is open!
        File.Move(f1, Path.Combine(dir1, "info_moved.txt"));

        var preview1 = await FtpTransferEngine.BuildUploadPreviewAsync(targets, "/site", null, CancellationToken.None);
        Assert.Equal(0, preview1.TotalFiles); // f2 MUST NOT be substituted!
        Assert.Empty(preview1.Jobs);
        Assert.NotNull(preview1.ScanErrors);
        Assert.Contains(preview1.ScanErrors!, e => e.Job.LocalPath == f2 && e.Job.Kind == TransferJobKind.UploadConflict);

        // Now restore f1 and move f2 away! f2 MUST STILL be UploadConflict (NOT MissingLocalPath)!
        File.Move(Path.Combine(dir1, "info_moved.txt"), f1);
        File.Move(f2, Path.Combine(dir2, "info_moved.txt"));

        var preview2 = await FtpTransferEngine.BuildUploadPreviewAsync(targets, "/site", null, CancellationToken.None);
        Assert.Equal(1, preview2.TotalFiles);
        Assert.Equal(f1, preview2.Jobs[0].LocalPath);
        Assert.NotNull(preview2.ScanErrors);
        Assert.Single(preview2.ScanErrors!);
        Assert.Equal(TransferJobKind.UploadConflict, preview2.ScanErrors![0].Job.Kind);
        Assert.Equal(f2, preview2.ScanErrors![0].Job.LocalPath);
    }

    [Fact]
    public void FtpTransferEngine_PartitionApprovedUploadTopTargets_ExcludesSecondSameNamedFolderBeforeScanAndCancel()
    {
        // P1-03 (v1.2.4):
        // Pre-partitioning top-level targets BEFORE folder scan means canceling during scan of "one/assets"
        // only ever cancels "one/assets" (NEVER "two/assets"), so Retry Failed NEVER uploads "two/assets"!
        string root = Path.Combine(_tempRoot, "v124_p103_cancel");
        string a1 = Path.Combine(root, "one", "assets");
        string a2 = Path.Combine(root, "two", "assets");
        Directory.CreateDirectory(a1);
        Directory.CreateDirectory(a2);

        var targets = FtpTransferEngine.CaptureDroppedLocalPaths(new[] { a1, a2 });
        var (adopted, conflicts) = FtpTransferEngine.PartitionApprovedUploadTopTargets(
            targets, "/site", "s|21|u|0", null, "sess-p103");

        Assert.Single(adopted);
        Assert.Equal(a1, adopted[0].LocalPath);
        Assert.Single(conflicts);
        Assert.Equal(a2, conflicts[0].Job.LocalPath);
        Assert.Equal(TransferJobKind.UploadConflict, conflicts[0].Job.Kind);
    }

    [Fact]
    public void FtpTransferEngine_MergePreservedNonRetryableAfterRetry_KeepsUploadConflictVisibleAfterBatchRetry()
    {
        // P2-03 (v1.2.4):
        // After batch retry succeeds for "contact.txt" (0 remaining retry failures),
        // the previously excluded UploadConflict item ("two/info.txt") MUST remain in the Failed list!
        var conflictItem = new FailedTransferItem(
            new TransferJob("/site/info.txt", "/tmp/two/info.txt", 12, true, TransferJobKind.UploadConflict),
            "Same destination conflict", DateTime.Now, "s|21|u|0", "s", 21, "u", "sess");
        var stillFailing = new FailedTransferItem(
            new TransferJob("/site/contact.txt", "/tmp/contact.txt", 24, true, TransferJobKind.FileTransfer),
            "550 Denied", DateTime.Now, "s|21|u|0", "s", 21, "u", "sess");

        // Case 1: contact.txt succeeded -> conflictItem still preserved!
        var mergedSuccess = FtpTransferEngine.MergePreservedNonRetryableAfterRetry(new[] { conflictItem }, Array.Empty<FailedTransferItem>());
        Assert.Single(mergedSuccess);
        Assert.Equal(TransferJobKind.UploadConflict, mergedSuccess[0].Job.Kind);

        // Case 2: contact.txt failed again -> BOTH contact.txt and conflictItem preserved (no duplicates)!
        var mergedBoth = FtpTransferEngine.MergePreservedNonRetryableAfterRetry(new[] { conflictItem }, new[] { stillFailing });
        Assert.Equal(2, mergedBoth.Count);
        Assert.Contains(mergedBoth, x => x.Job.RemotePath == "/site/contact.txt");
        Assert.Contains(mergedBoth, x => x.Job.RemotePath == "/site/info.txt" && x.Job.Kind == TransferJobKind.UploadConflict);
    }

    [Fact]
    public async Task FtpTransferEngine_Direct421OnTempUnlock_TriggersLiveCheckRestoreOrReportsUncertain()
    {
        // P2-04 (v1.2.4):
        // Direct "421 Service not available" reply (even wrapped as RemoteProtocolRejectionException("421", ...))
        // MUST NOT be treated as a definite protocol rejection!
        Assert.False(FtpTransferEngine.IsFtpProtocolRejection(new RemoteProtocolRejectionException("421", "421 Closing control connection")));
        Assert.True(FtpTransferEngine.IsFtpProtocolRejection(new RemoteProtocolRejectionException("550", "550 Permission denied")));

        // Case 1: Server applies 0700 then replies direct 421, reconnect works -> live probe sees 0700 and restores 0200!
        var liveMode1 = new RemotePermissions(2, 0, 0, 0);
        var resRestored = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/locked", "locked", IsDirectory: true, Size: 0, KnownSpecialBits: 0, KnownBasicMode: 200) },
            decimalOctalMode: 750,
            recursive: true,
            applyToFiles: false,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => throw new RemoteProtocolRejectionException("550", "550 Permission denied"),
            setPermissionsWithKindAsync: (path, _, mode, _, _) =>
            {
                if (mode == 700)
                {
                    liveMode1 = new RemotePermissions(7, 0, 0, 0);
                    throw new IOException("パーミッション変更 (SITE CHMOD 700) に失敗しました: 421 Service not available, closing control connection");
                }
                Assert.True(RemotePermissionHelper.TryFromDecimalOctal(mode, out var restored));
                liveMode1 = restored;
                return Task.CompletedTask;
            },
            log: null,
            CancellationToken.None,
            probeLivePermissionsAsync: (_, _, _) => Task.FromResult<RemotePermissions?>(liveMode1));

        Assert.Equal(200, liveMode1.DecimalOctalMode); // Restored from 0700 back to 0200!
        Assert.Equal(0, resRestored.UncertainCount);

        // Case 2: Direct 421 AND live probe cannot reconnect -> UncertainCount MUST be 1 and UncertainPaths contains "/locked"!
        bool dropped = false;
        var resUncertain = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/locked", "locked", IsDirectory: true, Size: 0, KnownSpecialBits: 0, KnownBasicMode: 200) },
            decimalOctalMode: 750,
            recursive: true,
            applyToFiles: false,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => throw new RemoteProtocolRejectionException("550", "550 Permission denied"),
            setPermissionsWithKindAsync: (_, _, _, _, _) =>
            {
                dropped = true;
                throw new RemoteProtocolRejectionException("421", "421 Closing control connection");
            },
            log: null,
            CancellationToken.None,
            probeLivePermissionsAsync: (_, _, _) => dropped
                ? Task.FromResult<RemotePermissions?>(null)
                : Task.FromResult<RemotePermissions?>(new RemotePermissions(2, 0, 0, 0)));

        Assert.Equal(1, resUncertain.UncertainCount);
        Assert.NotNull(resUncertain.UncertainPaths);
        Assert.Contains("/locked", resUncertain.UncertainPaths!);
    }

    [Fact]
    public async Task SafeUploadCore_NewFileAppearsDuringPreDirectTempSizeCheck_TriggersPromptAndSkipsWithoutOverwritingD()
    {
        // P1-01 (v1.2.5):
        // Initially "/index.html" does not exist. During EnsureTempReadyBeforeSwapAsync (temp size verification),
        // another user saves file D at "/index.html".
        // Because EnsureTempReadyBeforeSwapAsync now runs BEFORE RunPreSwapApprovalAndVerifyMainAsync on direct swap,
        // ConfirmBeforeSwapWithExistenceAsync sees D and lets the user skip -> RenameAsync MUST NOT execute!
        string workDir = Path.Combine(_tempRoot, "v125_p101_direct_d");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        bool dAppeared = false;
        int tempChecks = 0;
        int promptCount = 0;
        int renameCalls = 0;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) =>
            {
                tempChecks++;
                if (tempChecks == 2)
                {
                    dAppeared = true;
                }
                return Task.FromResult(15L);
            },
            ConfirmBeforeSwapWithExistenceAsync = _ =>
            {
                if (dAppeared)
                {
                    promptCount++;
                    throw new UploadSkippedByUserException(false);
                }
                return Task.FromResult(RemoteFileExistence.NotFound);
            },
            CheckMainExistsAsync = (_, _) => Task.FromResult(dAppeared ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(dAppeared ? 21L : -2L),
            RenameAsync = (_, _, _) => { renameCalls++; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(dAppeared),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        await Assert.ThrowsAsync<UploadSkippedByUserException>(async () =>
            await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v125-p101", localSrc, "/index.html", 15L, ops, null, _ => { }, CancellationToken.None));

        Assert.Equal(1, promptCount);
        Assert.Equal(0, renameCalls);
    }

    [Fact]
    public async Task SafeUploadCore_ConcurrentDAppearsDuringLocalBackupHashCheck_BlockedByFinalMainCheckImmediatelyBeforeRename()
    {
        // P1-02 (v1.2.5):
        // Simulate a slow local backup SHA-256 verification (e.g. 96 MiB) during which another user creates file D at "/index.html".
        // Because EnsureMainStillAbsentBeforeFinalSwapAsync runs AFTER VerifyLocalBackupStillIntactBeforeSwap and
        // IMMEDIATELY before RenameAsync(temp -> main) with NO slow local hash in between, D MUST be detected and protected!
        string workDir = Path.Combine(_tempRoot, "v125_p102_bigcopy_d");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        bool staged = false;
        bool dCreatedDuringLocalHash = false;
        bool finalRenameCalled = false;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
            CheckMainExistsAsync = (_, _) =>
            {
                if (!staged) return Task.FromResult(RemoteFileExistence.Exists);
                return Task.FromResult(dCreatedDuringLocalHash ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound);
            },
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            RenameAsync = (src, dst, _) =>
            {
                if (src == "/index.html") staged = true;
                else if (dst == "/index.html") finalRenameCalled = true;
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
            BackupStagedOldBeforeFinalSwapAsync = (_, _, _) => Task.CompletedTask,
            VerifyLocalBackupStillIntactBeforeSwap = () =>
            {
                dCreatedDuringLocalHash = true;
                return true;
            }
        };

        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(async () =>
            await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v125-p102", localSrc, "/index.html", 15L, ops, null, _ => { }, CancellationToken.None));

        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex.Outcome);
        Assert.False(finalRenameCalled);
    }

    [Fact]
    public void FtpTransferEngine_DoesSingleOverwriteApprovalStillMatch_InvalidatesWhenRemoteSizeOrModifiedChanges()
    {
        // P1-03 (v1.2.5):
        var t1 = new DateTime(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
        var t2 = t1.AddSeconds(10);

        Assert.True(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, 16, t1, 16, t1));
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(false, 16, t1, 16, t1));
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, 16, t1, 41, t2));
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, 16, t1, 41, t1));
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, 16, t1, 16, t2));
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, 16, t1, -1, t1));
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, 16, t1, 16, DateTime.MinValue));
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, -1, DateTime.MinValue, -1, DateTime.MinValue));
    }

    [Fact]
    public async Task SafeUploadCore_TempTruncatedDuringFinalMainCheck_PostSwapSizeVerificationQuarantinesAndRollsBackOld()
    {
        // P2-01 (v1.2.5):
        string workDir = Path.Combine(_tempRoot, "v125_p201_postswap_verify");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        bool staged = false;
        bool truncatedDuringMainCheck = false;
        bool quarantinedBack = false;
        bool rolledBack = false;
        int deleteOldCalls = 0;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
            CheckMainExistsAsync = (_, _) =>
            {
                if (staged)
                {
                    truncatedDuringMainCheck = true;
                    return Task.FromResult(RemoteFileExistence.NotFound);
                }
                return Task.FromResult(RemoteFileExistence.Exists);
            },
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            VerifyPublishedMainSizeAsync = (_, _) => Task.FromResult(truncatedDuringMainCheck ? 3L : 15L),
            RenameAsync = (src, dst, _) =>
            {
                if (src == "/index.html" && dst.Contains(".ftpdxold", StringComparison.Ordinal)) staged = true;
                else if (src == "/index.html" && dst.Contains(".ftpdxtmp", StringComparison.Ordinal)) quarantinedBack = true;
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => { deleteOldCalls++; return Task.FromResult(true); },
            TryRollbackOldAsync = (_, _, _) => { rolledBack = true; return Task.FromResult(RollbackOutcome.Restored); },
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
            BackupStagedOldBeforeFinalSwapAsync = (_, _, _) => Task.CompletedTask,
            VerifyLocalBackupStillIntactBeforeSwap = () => true
        };

        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(async () =>
            await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v125-p201", localSrc, "/index.html", 15L, ops, null, _ => { }, CancellationToken.None));

        Assert.True(quarantinedBack);
        Assert.True(rolledBack);
        Assert.Equal(0, deleteOldCalls);
        Assert.Contains("3", ex.Message);
        Assert.Contains("15", ex.Message);
    }

    [Fact]
    public async Task SafeUploadCore_LocalBackupDeletedDuringOldPreDeleteCheck_AbortsDeleteReBacksUpOrProtectsOld()
    {
        // P2-02 (v1.2.5):
        bool guardOk = true;
        int deleteInvocations = 0;
        await Assert.ThrowsAsync<FtpTransferEngine.PreDeleteBackupGuardFailedException>(async () =>
            await FtpTransferEngine.TryDeleteManagedFileStrictCoreAsync(
                checkExistsAsync: (_, _, _) =>
                {
                    guardOk = false;
                    return Task.FromResult(RemoteFileExistence.Exists);
                },
                deleteFileAsync: (_, _) => { deleteInvocations++; return Task.CompletedTask; },
                "/.ftpdxold_1",
                CancellationToken.None,
                verifyPreDeleteCondition: () => guardOk));
        Assert.Equal(0, deleteInvocations);

        string workDir = Path.Combine(_tempRoot, "v125_p202_guard");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        bool staged = false;
        bool localIntact = true;
        int backupCalls = 0;
        int deleteAttempts = 0;
        int actualDeletes = 0;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(staged ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            VerifyPublishedMainSizeAsync = (_, _) => Task.FromResult(15L),
            RenameAsync = (src, _, _) => { if (src == "/index.html") staged = true; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (oldRem, _) =>
            {
                deleteAttempts++;
                if (deleteAttempts == 1)
                {
                    localIntact = false;
                    throw new FtpTransferEngine.PreDeleteBackupGuardFailedException(oldRem);
                }
                actualDeletes++;
                return Task.FromResult(true);
            },
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
            BackupStagedOldBeforeFinalSwapAsync = (_, _, _) => { backupCalls++; localIntact = true; return Task.CompletedTask; },
            VerifyLocalBackupStillIntactBeforeSwap = () => localIntact
        };

        var res = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess-v125-p202", localSrc, "/index.html", 15L, ops, null, _ => { }, CancellationToken.None);
        Assert.Equal(SafeUploadOutcome.Completed, res);
        Assert.Equal(2, backupCalls);
        Assert.Equal(2, deleteAttempts);
        Assert.Equal(1, actualDeletes);
    }

    [Fact]
    public async Task FtpTransferEngine_TempUnlock421ThenRetry550_PreservesPriorUncertaintyAndRestoresOrMarksUncertain()
    {
        // P2-03 (v1.2.5):
        var liveMode1 = new RemotePermissions(2, 0, 0, 0);
        var resRestored = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/locked", "locked", IsDirectory: true, Size: 0, KnownSpecialBits: 0, KnownBasicMode: 200) },
            decimalOctalMode: 750,
            recursive: true,
            applyToFiles: false,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => throw new RemoteProtocolRejectionException("550", "550 Permission denied"),
            setPermissionsWithKindAsync: (path, _, mode, _, _) =>
            {
                if (mode == 700)
                {
                    liveMode1 = new RemotePermissions(7, 0, 0, 0);
                    throw new FtpTransferEngine.RemoteChmodPriorAttemptUncertainException(
                        path,
                        "421 Closing control connection",
                        new RemoteProtocolRejectionException("550", "550 CHMOD denied on retry"));
                }
                Assert.True(RemotePermissionHelper.TryFromDecimalOctal(mode, out var restored));
                liveMode1 = restored;
                return Task.CompletedTask;
            },
            log: null,
            CancellationToken.None,
            probeLivePermissionsAsync: (_, _, _) => Task.FromResult<RemotePermissions?>(liveMode1));

        Assert.Equal(200, liveMode1.DecimalOctalMode);
        Assert.Equal(0, resRestored.UncertainCount);

        var liveMode2 = new RemotePermissions(2, 0, 0, 0);
        var resUncertain = await FtpTransferEngine.ChangePermissionsCoreAsync(
            new[] { new RemoteSelectionTarget("/locked", "locked", IsDirectory: true, Size: 0, KnownSpecialBits: 0, KnownBasicMode: 200) },
            decimalOctalMode: 750,
            recursive: true,
            applyToFiles: false,
            applyToDirectories: true,
            listDirectoryAsync: (_, _) => throw new RemoteProtocolRejectionException("550", "550 Permission denied"),
            setPermissionsWithKindAsync: (path, _, mode, _, _) =>
            {
                if (mode == 700)
                {
                    liveMode2 = new RemotePermissions(7, 0, 0, 0);
                    throw new FtpTransferEngine.RemoteChmodPriorAttemptUncertainException(
                        path,
                        "421 Closing control connection",
                        new RemoteProtocolRejectionException("550", "550 CHMOD denied on retry"));
                }
                throw new RemoteProtocolRejectionException("550", "550 Restore denied");
            },
            log: null,
            CancellationToken.None,
            probeLivePermissionsAsync: (_, _, _) => Task.FromResult<RemotePermissions?>(liveMode2));

        Assert.Equal(700, liveMode2.DecimalOctalMode);
        Assert.Equal(1, resUncertain.UncertainCount);
        Assert.NotNull(resUncertain.UncertainPaths);
        Assert.Contains("/locked", resUncertain.UncertainPaths!);
    }

    [Fact]
    public void LocalizationManager_ProgressAndDownloadPreviewFormatStrings_RenderCleanlyInJapaneseAndEnglishWithoutRawPlaceholders()
    {
        // P2-04 & P2-05 (v1.2.5):
        string prevLang = LocalizationManager.CurrentCode;
        try
        {
            foreach (string lang in new[] { "ja", "en" })
            {
                LocalizationManager.SetLanguage(lang);
                string speed = LocalizationManager.T("status.speed", "80 B");
                string prog = LocalizationManager.T("status.progress", 1, 2, 1, 0, 0, "16 B", speed);
                Assert.DoesNotContain("{0", prog);
                Assert.DoesNotContain("{5}", prog);
                Assert.DoesNotContain("{6}", prog);
                Assert.Contains("16 B", prog);
                Assert.Contains("80 B/s", prog);

                string dlSummary = LocalizationManager.T("preview.summary_download", "/tmp/out", "", 1, 5, 3, 2, "1.2 KB");
                Assert.DoesNotContain("{0}", dlSummary);
                Assert.DoesNotContain("{4", dlSummary);
                Assert.DoesNotContain("{6}", dlSummary);
                Assert.Contains("/tmp/out", dlSummary);
                Assert.Contains("1.2 KB", dlSummary);
            }
        }
        finally
        {
            LocalizationManager.SetLanguage(prevLang);
        }
    }

    [Fact]
    public void ReconcileBackupSummaryWithLiveFiles_UpdatesNewFileCountAndPopulatesManifestPathWhenLateBackupCreated()
    {
        // Section 6 polish (v1.2.5):
        string snapDir = Path.Combine(_tempRoot, "v125_sec6_reconcile");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string bkFile = Path.Combine(filesDir, "index.html");
        File.WriteAllText(bkFile, "APPEARED_D_16BYT", new UTF8Encoding(false));
        string sha = FtpTransferEngine.ComputeFileSha256Strict(bkFile);
        string manifestFile = Path.Combine(snapDir, "manifest.json");
        File.WriteAllText(manifestFile, "{}", new UTF8Encoding(false));

        var snaps = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        snaps["/index.html"] = new BackupFileSnapshot("/index.html", RemoteExisted: true, 16, DateTime.UtcNow, bkFile, "files/index.html", sha, false);

        var initialSummary = new UploadBackupSummary(
            Enabled: true, SnapshotDirectory: snapDir, CheckedCount: 1, BackedUpCount: 0, NewFileCount: 1, FailedCount: 0,
            TotalBytes: 0, WasCanceled: false, AuthFailed: false, AbortedUpload: false, AbortReason: null,
            Snapshots: snaps, ManifestPath: "", FilesDirectory: filesDir);

        var reconciled = FtpTransferEngine.ReconcileBackupSummaryWithLiveFiles(initialSummary);
        Assert.NotNull(reconciled);
        Assert.Equal(1, reconciled!.BackedUpCount);
        Assert.Equal(0, reconciled.NewFileCount);
        Assert.Equal(manifestFile, reconciled.ManifestPath);
    }

    [Fact]
    public async Task SafeUploadCore_PostSwapPublishedSizeLargerOrDifferentContent_PreservesConcurrentDAndOldWithoutDeleting()
    {
        // P1-01 (v1.2.6):
        // Case 1: After our 15B file is published, another user immediately writes 21B file D to "/index.html"!
        //         VerifyPublishedMainSizeAsync sees 21 != 15 -> since 21 > 15 (concurrent D),
        //         FTPDX MUST NOT rename "/index.html", MUST NOT delete oldRemote (A), and MUST fail with ManualReviewRequired!
        string workDir = Path.Combine(_tempRoot, "v126_p101_postswap_d");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false)); // 15 bytes
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        bool staged = false;
        bool quarantinedMain = false;
        bool rolledBack = false;
        int deleteOldCalls = 0;

        var opsLargerD = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(staged ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            VerifyPublishedMainSizeAsync = (_, _) => Task.FromResult(21L), // Concurrent 21B file D!
            VerifyPublishedMatchesLocalPrefixAsync = (_, _, _, _) => Task.FromResult<bool?>(false),
            RenameAsync = (src, dst, _) =>
            {
                if (src == "/index.html" && dst.Contains(".ftpdxold", StringComparison.Ordinal)) staged = true;
                else if (src == "/index.html" && dst.Contains(".ftpdxtmp", StringComparison.Ordinal)) quarantinedMain = true;
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => { deleteOldCalls++; return Task.FromResult(true); },
            TryRollbackOldAsync = (_, _, _) => { rolledBack = true; return Task.FromResult(RollbackOutcome.Restored); },
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
            BackupStagedOldBeforeFinalSwapAsync = (_, _, _) => Task.CompletedTask,
            VerifyLocalBackupStillIntactBeforeSwap = () => true
        };

        var ex1 = await Assert.ThrowsAsync<NonRetryableTransferException>(async () =>
            await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v126-p101-1", localSrc, "/index.html", 15L, opsLargerD, null, _ => { }, CancellationToken.None));

        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex1.Outcome);
        Assert.False(quarantinedMain); // Concurrent D MUST NOT be renamed/deleted!
        Assert.False(rolledBack);      // Concurrent D MUST NOT be overwritten by old A!
        Assert.Equal(0, deleteOldCalls); // Old A MUST also be preserved!

        // Case 2: Shorter concurrent file D (10B, content differs -> VerifyPublishedMatchesLocalPrefixAsync returns false) -> ALSO preserved untouched!
        const string shorterRemotePath = "/index_shorter_d.html";
        bool staged2 = false;
        bool quarantinedMain2 = false;
        int deleteOldCalls2 = 0;
        var opsShorterD = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(staged2 ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            VerifyPublishedMainSizeAsync = (_, _) => Task.FromResult(10L),
            VerifyPublishedMatchesLocalPrefixAsync = (_, _, _, _) => Task.FromResult<bool?>(false), // Different content!
            RenameAsync = (src, dst, _) =>
            {
                if (src == shorterRemotePath && dst.Contains(".ftpdxold", StringComparison.Ordinal)) staged2 = true;
                else if (src == shorterRemotePath && dst.Contains(".ftpdxtmp", StringComparison.Ordinal)) quarantinedMain2 = true;
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => { deleteOldCalls2++; return Task.FromResult(true); },
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
            BackupStagedOldBeforeFinalSwapAsync = (_, _, _) => Task.CompletedTask,
            VerifyLocalBackupStillIntactBeforeSwap = () => true
        };

        var ex2 = await Assert.ThrowsAsync<NonRetryableTransferException>(async () =>
            await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v126-p101-2", localSrc, shorterRemotePath, 15L, opsShorterD, null, _ => { }, CancellationToken.None));
        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex2.Outcome);
        Assert.True(staged2);
        Assert.False(quarantinedMain2);
        Assert.Equal(0, deleteOldCalls2);
    }

    [Fact]
    public async Task SafeUploadCore_ApprovedVersionChangesBeforePreSwapMainCheck_RePromptsAndAbortsWhenSkipped()
    {
        // P1-02 (v1.2.6):
        // User approved 21B file D; right before CheckMainExistsAsync finishes, another user saves 41B file C!
        // VerifyApprovedExistingVersionStillMatchesAsync returns false -> RunPreSwapApprovalAndVerifyMainAsync
        // MUST invalidate approval and re-invoke ConfirmBeforeSwapWithExistenceAsync so the user can skip C!
        string workDir = Path.Combine(_tempRoot, "v126_p102_reprompt");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        int confirmCalls = 0;
        int renameCalls = 0;
        bool invalidated = false;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(21L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
            ConfirmBeforeSwapWithExistenceAsync = _ =>
            {
                confirmCalls++;
                if (confirmCalls == 2)
                {
                    Assert.True(invalidated);
                    throw new UploadSkippedByUserException(false); // User skips 41B version C!
                }
                return Task.FromResult(RemoteFileExistence.Exists);
            },
            OnMainConfirmedNotFound = () => invalidated = true,
            VerifyApprovedExistingVersionStillMatchesAsync = _ => Task.FromResult(false), // Changed from 21B to 41B!
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(41L),
            RenameAsync = (_, _, _) => { renameCalls++; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        await Assert.ThrowsAsync<UploadSkippedByUserException>(async () =>
            await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v126-p102", localSrc, "/index.html", 15L, ops, null, _ => { }, CancellationToken.None));

        Assert.Equal(2, confirmCalls);
        Assert.Equal(0, renameCalls); // 41B version C was NEVER overwritten!
    }

    [Fact]
    public void FtpTransferEngine_DoesSingleOverwriteApprovalStillMatch_RequiresSha256ContentMatchOnRetryAndDetectsSameSecondSameSizeEdit()
    {
        // P1-03 (v1.2.6):
        var t1 = new DateTime(2026, 12, 13, 3, 0, 0, DateTimeKind.Utc);
        string shaA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        string shaC = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

        // 1) Automatic retry WITHOUT server SHA-256 -> MUST return false even when size & 1-second mtime match!
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, 16, t1, 16, t1, null, null, isRetryAttempt: true));

        // 2) Automatic retry WITH missing mtime & no SHA-256 -> MUST return false!
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, 16, DateTime.MinValue, 16, DateTime.MinValue, null, null, isRetryAttempt: true));

        // 3) Automatic retry WITH matching SHA-256 + matching size & mtime -> allowed without re-prompting!
        Assert.True(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, 16, t1, 16, t1, shaA, shaA, isRetryAttempt: true));

        // 4) Same-second, same-size edit C (different SHA-256) -> MUST return false on BOTH initial attempt and retry!
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, 16, t1, 16, t1, shaA, shaC, isRetryAttempt: false));
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, 16, t1, 16, t1, shaA, shaC, isRetryAttempt: true));
    }

    [Fact]
    public async Task SafeUploadCore_PostSwapVerifyReturnsNegativeCode_DoesNotRenameOrDeleteValidFileOrDirectory()
    {
        // P2-01 (v1.2.6):
        // VerifyPublishedMainSizeAsync returns -1 (450 on SIZE+LIST) or -2 (target replaced by directory / lookup failed) ->
        // MUST NOT rename remotePath and MUST NOT delete oldRemote!
        string workDir = Path.Combine(_tempRoot, "v126_p201_negcode");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        foreach (long negCode in new[] { -1L, -2L })
        {
            string remoteTarget = $"/index_neg_{Math.Abs(negCode)}.html";
            bool staged = false;
            bool renamedMainAfterSwap = false;
            int deleteOldCalls = 0;

            var ops = new FtpTransferEngine.SafeUploadRemoteOps
            {
                GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
                UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
                VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
                CheckMainExistsAsync = (_, _) => Task.FromResult(staged ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
                CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
                GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
                VerifyPublishedMainSizeAsync = (_, _) => Task.FromResult(negCode),
                RenameAsync = (src, dst, _) =>
                {
                    if (src == remoteTarget && dst.Contains(".ftpdxold", StringComparison.Ordinal)) staged = true;
                    else if (src == remoteTarget && dst.Contains(".ftpdxtmp", StringComparison.Ordinal)) renamedMainAfterSwap = true;
                    return Task.CompletedTask;
                },
                VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
                EnsureConnectedAsync = _ => Task.CompletedTask,
                ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
                DeleteOldAndVerifyGoneAsync = (_, _) => { deleteOldCalls++; return Task.FromResult(true); },
                TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
                IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
                TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
                BackupStagedOldBeforeFinalSwapAsync = (_, _, _) => Task.CompletedTask,
                VerifyLocalBackupStillIntactBeforeSwap = () => true
            };

            var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(async () =>
                await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                    conn, $"sess-v126-p201-{negCode}", localSrc, remoteTarget, 15L, ops, null, _ => { }, CancellationToken.None));

            Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex.Outcome);
            Assert.True(staged);
            Assert.False(renamedMainAfterSwap);
            Assert.Equal(0, deleteOldCalls);
        }
    }

    [Fact]
    public async Task SafeUploadCore_DirectSwapPreferTwoStageOverwriteRollsBackOldAndNewFileTruncatedPrefixIsRemoved()
    {
        // P2-02 (v1.2.6):
        // Case 1: Overwriting existing file with PreferTwoStageOverwriteStaging=true (even when PC backup & server archive are OFF) ->
        //         stages MAIN->OLD first so a truncated 3B publish rolls back to old 16B!
        string workDir = Path.Combine(_tempRoot, "v126_p202_direct");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false)); // 15B
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        bool staged = false;
        bool rolledBack = false;
        var opsOverwrite = new FtpTransferEngine.SafeUploadRemoteOps
        {
            PreferTwoStageOverwriteStaging = true,
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(staged ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            VerifyPublishedMainSizeAsync = (_, _) => Task.FromResult(3L),
            VerifyPublishedMatchesLocalPrefixAsync = (_, _, _, _) => Task.FromResult<bool?>(true),
            RenameAsync = (src, dst, _) =>
            {
                if (src == "/index.html" && dst.Contains(".ftpdxold", StringComparison.Ordinal)) staged = true;
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => { rolledBack = true; return Task.FromResult(RollbackOutcome.Restored); },
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        await Assert.ThrowsAsync<NonRetryableTransferException>(async () =>
            await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v126-p202-ow", localSrc, "/index.html", 15L, opsOverwrite, null, _ => { }, CancellationToken.None));
        Assert.True(staged);
        Assert.True(rolledBack);

        // Case 2: New file (NotFound originally) truncated to 3B -> quarantined & deleted from public path!
        bool quarantinedNew = false;
        bool deletedNewTemp = false;
        var opsNew = new FtpTransferEngine.SafeUploadRemoteOps
        {
            PreferTwoStageOverwriteStaging = true,
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.NotFound),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-2L),
            VerifyPublishedMainSizeAsync = (_, _) => Task.FromResult(3L),
            VerifyPublishedMatchesLocalPrefixAsync = (_, _, _, _) => Task.FromResult<bool?>(true),
            RenameAsync = (src, dst, _) =>
            {
                if (src == "/index.html" && dst.Contains(".ftpdxtmp", StringComparison.Ordinal)) quarantinedNew = true;
                return Task.CompletedTask;
            },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(false),
            TryDeleteTempWithReconnectAsync = _ => { deletedNewTemp = true; return Task.FromResult(true); }
        };

        var exNew = await Assert.ThrowsAsync<NonRetryableTransferException>(async () =>
            await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v126-p202-new", localSrc, "/index.html", 15L, opsNew, null, _ => { }, CancellationToken.None));
        Assert.True(quarantinedNew);
        Assert.True(deletedNewTemp);
        Assert.Contains("元の既存ファイルなし", exNew.Message);
    }

    [Fact]
    public async Task SafeUploadCore_S3CopySucceededDeleteFailedWithTruncatedSize_FailsInsteadOfReturningCompleted()
    {
        // P2-03 (v1.2.6):
        // S3 CopyObject copies a truncated 3B object (expected 15B) and then DeleteObject fails,
        // throwing RemoteRenameCopySucceededDeleteFailedException(..., verifiedDstSize: 3L).
        // ExecuteSafeUploadCoreAsync MUST NOT return Completed!
        string workDir = Path.Combine(_tempRoot, "v126_p203_s3_trunc");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false)); // 15B
        var conn = new FtpConnectionInfo("s3.ap-northeast-1.amazonaws.com", 443, "ak", "sk", EncryptionOption.AmazonS3, S3Bucket: "mybucket");

        var opsS3 = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.NotFound),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-2L),
            RenameAsync = (src, dst, _) => throw new RemoteRenameCopySucceededDeleteFailedException(src, dst, 3L, "403 DeleteObject denied"),
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(false)
        };

        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(async () =>
            await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v126-p203", localSrc, "/index.html", 15L, opsS3, null, _ => { }, CancellationToken.None));

        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex.Outcome);
        Assert.Contains("3", ex.Message);
        Assert.Contains("15", ex.Message);
    }

    [Fact]
    public async Task SafeUploadCore_ServerArchiveCombinedWithPcBackup_ReFetchesMissingPcBackupFromArchivedOld()
    {
        // P2-04 (v1.2.6):
        // Both PC backup AND server-side old file archive (RenameInPlace) are enabled.
        // Local PC backup disappears during final CheckMainExistsAsync ->
        // ExecuteSafeUploadCoreAsync MUST re-fetch from the archived oldRemote even though preserveOldOnServer == true!
        string workDir = Path.Combine(_tempRoot, "v126_p204_archive_pcbk");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var archiveCfg = new RemoteOldFileArchiveConfig(RemoteOldFileArchiveMode.RenameInPlace, "/_ftpdx_trash", "20261213_000000");

        bool staged = false;
        bool localIntact = true;
        bool deletedOnce = false;
        int backupCalls = 0;

        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
            CheckMainExistsAsync = (_, _) =>
            {
                if (staged)
                {
                    if (!deletedOnce)
                    {
                        deletedOnce = true;
                        localIntact = false; // PC backup deleted during final CheckMainExistsAsync!
                    }
                    return Task.FromResult(RemoteFileExistence.NotFound);
                }
                return Task.FromResult(RemoteFileExistence.Exists);
            },
            CheckArchiveTargetExistsAsync = (_, _, _) => Task.FromResult(RemoteFileExistence.NotFound),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            VerifyPublishedMainSizeAsync = (_, _) => Task.FromResult(15L),
            RenameAsync = (src, _, _) => { if (src == "/index.html") staged = true; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
            BackupStagedOldBeforeFinalSwapAsync = (_, _, _) => { backupCalls++; localIntact = true; return Task.CompletedTask; },
            VerifyLocalBackupStillIntactBeforeSwap = () => localIntact
        };

        var res = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess-v126-p204", localSrc, "/index.html", 15L, ops, null, _ => { }, CancellationToken.None, remoteArchiveConfig: archiveCfg);

        Assert.Equal(SafeUploadOutcome.Completed, res);
        Assert.Equal(2, backupCalls); // Initial + re-fetched after swap despite preserveOldOnServer == true!
        Assert.True(localIntact);
    }

    [Fact]
    public void FtpTransferEngine_ComputeTransferProgressMetrics_MatchesCoreCallbackParameterOrder()
    {
        // P2-05 (v1.2.6):
        // Core reports (completed, skipped, failed, total, bytes):
        // 1) 2 uploads succeeded out of 2 -> done=2, total=2, succeeded=2, skipped=0, failed=0, pct=100!
        var m1 = FtpTransferEngine.ComputeTransferProgressMetrics(completed: 2, skipped: 0, failed: 0, total: 2);
        Assert.Equal((2, 100.0, 2, 0, 0, 2), m1);

        // 2) 1 succeeded + 1 skipped out of 2 -> done=2, total=2, succeeded=1, skipped=1, failed=0, pct=100!
        var m2 = FtpTransferEngine.ComputeTransferProgressMetrics(completed: 1, skipped: 1, failed: 0, total: 2);
        Assert.Equal((2, 100.0, 1, 1, 0, 2), m2);

        // 3) 0 succeeded + 0 skipped + 1 failed out of 1 -> done=1, total=1, succeeded=0, skipped=0, failed=1, pct=100!
        var m3 = FtpTransferEngine.ComputeTransferProgressMetrics(completed: 0, skipped: 0, failed: 1, total: 1);
        Assert.Equal((1, 100.0, 0, 0, 1, 1), m3);
    }

    [Fact]
    public async Task SafeUploadCore_CancelDuringPostPublishSizeVerification_ReportsAlreadyPublishedInsteadOfGenericIncomplete()
    {
        // P2-06 (v1.2.6):
        // Direct rename already succeeded, then user cancels DURING VerifyPublishedMainSizeAsync!
        // MUST throw NonRetryableTransferException (CommitStateUnknown) stating the file is already published
        // (NOT raw OperationCanceledException which gets labeled "未完了")!
        string workDir = Path.Combine(_tempRoot, "v126_p206_postpub_cancel");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false));
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        using var cts = new CancellationTokenSource();
        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.NotFound),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-2L),
            VerifyPublishedMainSizeAsync = (_, tok) =>
            {
                cts.Cancel();
                throw new OperationCanceledException(tok);
            },
            RenameAsync = (_, _, _) => Task.CompletedTask,
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true)
        };

        var ex = await Assert.ThrowsAsync<NonRetryableTransferException>(async () =>
            await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v126-p206", localSrc, "/index.html", 15L, ops, null, _ => { }, cts.Token));

        Assert.Equal(SafeUploadOutcome.CommitStateUnknown, ex.Outcome);
        Assert.Contains("公開切替済み", ex.Message);
        Assert.Contains("反映済みの可能性", ex.Message);
    }

    [Fact]
    public void LocalizationManager_BuiltInJaAndEnDictionaries_HaveIdenticalKeysAndMatchingPlaceholderCounts()
    {
        // Section 7 (v1.2.7): Exhaustive regression test covering EVERY SINGLE KEY (515+) across built-in JA/EN dictionaries
        // AND external lang/ja.json & lang/en.json files (key set parity, non-empty values, exact placeholder index sets, & string.Format safety)!
        static int[] ExtractPlaceholderIndices(string fmt)
        {
            var indices = new SortedSet<int>();
            for (int i = 0; i < fmt.Length; i++)
            {
                if (fmt[i] == '{')
                {
                    if (i + 1 < fmt.Length && fmt[i + 1] == '{') { i++; continue; }
                    int end = fmt.IndexOf('}', i + 1);
                    Assert.True(end > i + 1, $"Unclosed placeholder in format string: {fmt}");
                    string inner = fmt.Substring(i + 1, end - i - 1);
                    int sep = inner.IndexOfAny(new[] { ':', ',' });
                    string numPart = sep >= 0 ? inner.Substring(0, sep) : inner;
                    Assert.True(int.TryParse(numPart, out int idx) && idx >= 0, $"Invalid placeholder '{inner}' in: {fmt}");
                    indices.Add(idx);
                    i = end;
                }
                else if (fmt[i] == '}')
                {
                    if (i + 1 < fmt.Length && fmt[i + 1] == '}') { i++; continue; }
                    Assert.Fail($"Unmatched closing brace in format string: {fmt}");
                }
            }
            return indices.ToArray();
        }

        var ja = LocalizationManager.BuiltInJaStrings;
        var en = LocalizationManager.BuiltInEnStrings;
        Assert.True(ja.Count >= 500, $"Expected >=500 built-in JA keys, got {ja.Count}");
        Assert.Equal(ja.Count, en.Count);

        var jaKeys = new HashSet<string>(ja.Keys, StringComparer.Ordinal);
        var enKeys = new HashSet<string>(en.Keys, StringComparer.Ordinal);
        Assert.True(jaKeys.SetEquals(enKeys),
            $"Key mismatch: JA-only=[{string.Join(",", jaKeys.Except(enKeys))}], EN-only=[{string.Join(",", enKeys.Except(jaKeys))}]");

        foreach (string key in jaKeys)
        {
            string jv = ja[key];
            string ev = en[key];
            Assert.False(string.IsNullOrWhiteSpace(jv), $"Empty JA value for key '{key}'");
            Assert.False(string.IsNullOrWhiteSpace(ev), $"Empty EN value for key '{key}'");

            int[] jIdx = ExtractPlaceholderIndices(jv);
            int[] eIdx = ExtractPlaceholderIndices(ev);
            Assert.Equal(jIdx, eIdx);

            if (jIdx.Length > 0)
            {
                object[] dummyArgs = Enumerable.Range(0, jIdx[^1] + 1).Select(n => (object)(n + 1)).ToArray();
                string formattedJa = string.Format(jv, dummyArgs);
                string formattedEn = string.Format(ev, dummyArgs);
                Assert.False(string.IsNullOrEmpty(formattedJa));
                Assert.False(string.IsNullOrEmpty(formattedEn));
            }
        }

        // Also validate external lang/ja.json and lang/en.json if present in the repo tree
        string? dir = AppContext.BaseDirectory;
        string? repoLangDir = null;
        for (int up = 0; up < 8 && !string.IsNullOrEmpty(dir); up++)
        {
            string cand = Path.Combine(dir, "lang");
            if (File.Exists(Path.Combine(cand, "ja.json")) && File.Exists(Path.Combine(cand, "en.json")))
            {
                repoLangDir = cand;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoLangDir);
        {
            var jaFile = System.Text.Json.JsonSerializer.Deserialize<LanguageFileModel>(File.ReadAllText(Path.Combine(repoLangDir!, "ja.json"), Encoding.UTF8));
            var enFile = System.Text.Json.JsonSerializer.Deserialize<LanguageFileModel>(File.ReadAllText(Path.Combine(repoLangDir, "en.json"), Encoding.UTF8));
            Assert.NotNull(jaFile?.Strings);
            Assert.NotNull(enFile?.Strings);
            Assert.True(jaKeys.SetEquals(jaFile!.Strings!.Keys));
            Assert.True(enKeys.SetEquals(enFile!.Strings!.Keys));
            foreach (string key in jaKeys)
            {
                Assert.Equal(ExtractPlaceholderIndices(jaFile.Strings[key]), ExtractPlaceholderIndices(enFile.Strings[key]));
            }
        }
    }

    [Fact]
    public void UploadRecoveryJournal_SchemaVersion3MigratesLosslesslyToSchemaVersion4WithExactSha256()
    {
        // P1-01 (v1.2.7): Authentic v0.7.8–v1.2.6 SchemaVersion=3 recovery journal MUST verify its exact SHA-256
        // via UploadJournalEntryV3 and migrate losslessly to SchemaVersion=4 (preserving all fields & incrementing generation)!
        string jDir = UploadRecoveryJournal.JournalDirectoryOverride!;
        Directory.CreateDirectory(jDir);

        var v3Entries = new List<UploadJournalEntryV3>
        {
            new()
            {
                Id = "v3-entry-1",
                ResourceKey = "example.com|21|deploy",
                SiteKey = "example.com|21|deploy|0",
                Host = "example.com",
                Port = 21,
                User = "deploy",
                RemotePath = "/index.html",
                TempRemotePath = "/._ftpdx_t.ftpdxtmp",
                OldRemotePath = "/._ftpdx_o.ftpdxold",
                OriginalSize = 16,
                ExpectedNewSize = 15,
                State = UploadJournalState.Swapped,
                UpdatedAtUtc = "2026-12-13T00:00:00Z"
            }
        };
        string v3Sha = UploadRecoveryJournal.ComputeEntriesSha256(v3Entries);
        var opts = new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        string v3Json = System.Text.Json.JsonSerializer.Serialize(new
        {
            SchemaVersion = 3,
            Generation = 4L,
            UpdatedAtUtc = "2026-12-13T00:00:00Z",
            EntriesSha256 = v3Sha,
            Entries = v3Entries
        }, opts);

        File.WriteAllText(UploadRecoveryJournal.JournalPath, v3Json, new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "4", new UTF8Encoding(false));

        var loaded = UploadRecoveryJournal.LoadForResourceStrict("example.com|21|deploy");
        Assert.Single(loaded);
        Assert.Equal("v3-entry-1", loaded[0].Id);
        Assert.Equal(UploadJournalState.Swapped, loaded[0].State);
        // P1-01 (v1.2.8): Legacy SchemaVersion 3 entry MUST migrate as LocalBackupRequirement.Unknown (never NotRequired)!
        Assert.Equal(LocalBackupRequirement.Unknown, loaded[0].LocalBackupRequirement);
        Assert.False(FtpTransferEngine.IsJournalLocalBackupIntact(loaded[0]));

        using var migratedDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
        Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, migratedDoc.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal(5L, migratedDoc.RootElement.GetProperty("Generation").GetInt64());
    }

    [Fact]
    public async Task AutoRecovery_LocalBackupRequiredAndMissingOrCorrupted_ProtectsServerOldAndRecoversWhenPossible()
    {
        // P1-01 (v1.2.7):
        // Case 1: Crash happened in Swapped state with LocalBackupRequired=true.
        //         Before restart, PC backup file was tampered to same-size different content B!
        //         If re-fetch from server oldRemote is unavailable/fails, auto-recovery MUST NOT delete OldRemotePath
        //         and MUST escalate the journal entry to ManualReviewRequired!
        string bkDir = Path.Combine(_tempRoot, "v127_p101_autorec");
        Directory.CreateDirectory(bkDir);
        string bkFile = Path.Combine(bkDir, "index.html");
        File.WriteAllText(bkFile, "ORIGINAL_A_16BYT", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(bkFile);

        var entryTampered = new UploadJournalEntry
        {
            Id = "v127-autorec-tampered",
            ResourceKey = "ftp.example.jp|21|deploy",
            SiteKey = "ftp.example.jp|21|deploy|0",
            Host = "ftp.example.jp",
            Port = 21,
            User = "deploy",
            RemotePath = "/index.html",
            OldRemotePath = "/._ftpdx_old1.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequired = true,
            LocalBackupPath = bkFile,
            LocalBackupSha256 = shaA,
            LocalBackupSize = 16
        };
        UploadRecoveryJournal.RegisterNewStrict(entryTampered);

        // Tamper PC backup to different content B (same 16 bytes)!
        File.WriteAllText(bkFile, "TAMPERED_B_16BYT", new UTF8Encoding(false));

        int deleteOldCalls1 = 0;
        var opsFailRecover = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(
                p == entryTampered.RemotePath || p == entryTampered.OldRemotePath
                    ? RemoteFileExistence.Exists
                    : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(15L),
            DeleteFileAsync = (_, _) => { deleteOldCalls1++; return Task.CompletedTask; },
            RenameAsync = (_, _, _) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => { deleteOldCalls1++; return Task.CompletedTask; },
            TryRecoverLocalBackupFromOldAsync = (_, _) => Task.FromResult(new LocalBackupRecoveryResult(LocalBackupRecoveryStatus.Failed))
        };

        bool resolved1 = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(entryTampered, opsFailRecover, _ => { }, CancellationToken.None);
        Assert.False(resolved1);
        Assert.Equal(0, deleteOldCalls1);
        var persisted1 = UploadRecoveryJournal.LoadForResourceStrict(entryTampered.ResourceKey).Single(e => e.Id == entryTampered.Id);
        Assert.Equal(UploadJournalState.ManualReviewRequired, persisted1.State);

        // Case 2: PC backup was deleted before restart, AND TryRecoverLocalBackupFromOldAsync successfully re-downloads A ->
        //         Auto-recovery verifies new intact backup and ONLY THEN cleans OldRemotePath!
        string bkFile2 = Path.Combine(bkDir, "page2.html");
        var entryRecoverOk = new UploadJournalEntry
        {
            Id = "v127-autorec-recover-ok",
            ResourceKey = "ftp.example.jp|21|deploy",
            SiteKey = "ftp.example.jp|21|deploy|0",
            Host = "ftp.example.jp",
            Port = 21,
            User = "deploy",
            RemotePath = "/page2.html",
            OldRemotePath = "/._ftpdx_old2.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.OldCleanupPending,
            LocalBackupRequired = true,
            LocalBackupPath = bkFile2,
            LocalBackupSha256 = shaA,
            LocalBackupSize = 16
        };
        UploadRecoveryJournal.RegisterNewStrict(entryRecoverOk);

        int recoverCalls2 = 0;
        int deleteOldCalls2 = 0;
        var opsRecoverOk = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(
                p == entryRecoverOk.RemotePath || p == entryRecoverOk.OldRemotePath
                    ? RemoteFileExistence.Exists
                    : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(15L),
            DeleteFileAsync = (_, _) => Task.CompletedTask,
            RenameAsync = (_, _, _) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => { deleteOldCalls2++; return Task.CompletedTask; },
            TryRecoverLocalBackupFromOldAsync = (e, _) =>
            {
                recoverCalls2++;
                File.WriteAllText(bkFile2, "ORIGINAL_A_16BYT", new UTF8Encoding(false));
                e.LocalBackupPath = bkFile2;
                e.LocalBackupSha256 = shaA;
                e.LocalBackupSize = 16;
                return Task.FromResult(new LocalBackupRecoveryResult(LocalBackupRecoveryStatus.MatchedOriginal, bkFile2, shaA, 16));
            }
        };

        bool resolved2 = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(entryRecoverOk, opsRecoverOk, _ => { }, CancellationToken.None);
        Assert.True(resolved2);
        Assert.Equal(1, recoverCalls2);
        Assert.Equal(1, deleteOldCalls2);
        Assert.True(FtpTransferEngine.IsJournalLocalBackupIntact(entryRecoverOk));
    }

    [Fact]
    public async Task SafeUploadCore_PersistsLocalBackupMetadataIntoRecoveryJournalOnCrash()
    {
        // P1-01 (v1.2.7):
        string workDir = Path.Combine(_tempRoot, "v127_p101_journal_persist");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "index.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false));
        string bkFile = Path.Combine(workDir, "backup_a.html");
        File.WriteAllText(bkFile, "ORIGINAL_A_16BYT", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(bkFile);

        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        bool staged = false;
        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(staged ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            VerifyPublishedMainSizeAsync = (_, _) => Task.FromResult(15L),
            RenameAsync = (src, _, _) => { if (src == "/journal_bk.html") staged = true; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(false),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
            BackupStagedOldBeforeFinalSwapAsync = (_, _, _) => Task.CompletedTask,
            VerifyLocalBackupStillIntactBeforeSwap = () => true,
            GetCurrentLocalBackupMetadata = () => (LocalBackupRequirement.Required, bkFile, shaA, 16L)
        };

        var outcome = await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
            conn, "sess-v127-p101", localSrc, "/journal_bk.html", 15L, ops, null, _ => { }, CancellationToken.None);
        Assert.Equal(SafeUploadOutcome.Completed, outcome);

        var persisted = UploadRecoveryJournal.LoadForResourceStrict(FtpTransferEngine.BuildResourceKey(conn))
            .Single(e => e.RemotePath == "/journal_bk.html");
        Assert.Equal(UploadJournalState.OldCleanupPending, persisted.State);
        Assert.True(persisted.LocalBackupRequired);
        Assert.Equal(bkFile, persisted.LocalBackupPath);
        Assert.Equal(shaA, persisted.LocalBackupSha256);
        Assert.Equal(16L, persisted.LocalBackupSize);
        Assert.True(FtpTransferEngine.IsJournalLocalBackupIntact(persisted));
    }

    [Fact]
    public void FtpTransferEngine_DoesSingleOverwriteApprovalStillMatch_AllowsMetadataUnavailableOnSameAttemptOnlyAndBlocksRetriesAndMetadataEmergence()
    {
        // P2-01 (v1.2.7):
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, -1, DateTime.MinValue, -1, DateTime.MinValue, null, null, isRetryAttempt: false, allowWhenMetadataUnavailableOnSameAttempt: false));
        Assert.True(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, -1, DateTime.MinValue, -1, DateTime.MinValue, null, null, isRetryAttempt: false, allowWhenMetadataUnavailableOnSameAttempt: true));
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, -1, DateTime.MinValue, -1, DateTime.MinValue, null, null, isRetryAttempt: true, allowWhenMetadataUnavailableOnSameAttempt: true));
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, -1, DateTime.MinValue, 41, DateTime.MinValue, null, null, isRetryAttempt: false, allowWhenMetadataUnavailableOnSameAttempt: true));
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, 16, DateTime.MinValue, -1, DateTime.MinValue, null, null, isRetryAttempt: false, allowWhenMetadataUnavailableOnSameAttempt: true));
    }

    [Fact]
    public async Task AutoRecovery_LegacyMigratedUnknownBackupRequirement_ProtectsServerOldInsteadOfDeleting()
    {
        // P1-01 (v1.2.8):
        // A journal migrated from SchemaVersion 3 (v1.2.6) has LocalBackupRequirement == Unknown.
        // During post-update auto-recovery, server OldRemotePath MUST NOT be deleted; entry MUST become ManualReviewRequired!
        string jDir = UploadRecoveryJournal.JournalDirectoryOverride!;
        Directory.CreateDirectory(jDir);

        var v3Entries = new List<UploadJournalEntryV3>
        {
            new()
            {
                Id = "v126-crash-swapped",
                ResourceKey = "ftp.example.jp|21|deploy",
                SiteKey = "ftp.example.jp|21|deploy|0",
                Host = "ftp.example.jp",
                Port = 21,
                User = "deploy",
                RemotePath = "/index.html",
                TempRemotePath = "/._ftpdx_t.ftpdxtmp",
                OldRemotePath = "/._ftpdx_o.ftpdxold",
                OriginalSize = 16,
                ExpectedNewSize = 15,
                State = UploadJournalState.Swapped,
                UpdatedAtUtc = "2026-12-13T00:00:00Z"
            }
        };
        string v3Sha = UploadRecoveryJournal.ComputeEntriesSha256(v3Entries);
        var opts = new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        string v3Json = System.Text.Json.JsonSerializer.Serialize(new
        {
            SchemaVersion = 3,
            Generation = 2L,
            UpdatedAtUtc = "2026-12-13T00:00:00Z",
            EntriesSha256 = v3Sha,
            Entries = v3Entries
        }, opts);

        File.WriteAllText(UploadRecoveryJournal.JournalPath, v3Json, new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "2", new UTF8Encoding(false));

        var loaded = UploadRecoveryJournal.LoadForResourceStrict("ftp.example.jp|21|deploy");
        Assert.Single(loaded);
        Assert.Equal(LocalBackupRequirement.Unknown, loaded[0].LocalBackupRequirement);

        int deleteCalls = 0;
        var recOps = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(
                p == "/index.html" || p == "/._ftpdx_o.ftpdxold"
                    ? RemoteFileExistence.Exists
                    : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(15L),
            DeleteFileAsync = (_, _) => { deleteCalls++; return Task.CompletedTask; },
            RenameAsync = (_, _, _) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => { deleteCalls++; return Task.CompletedTask; }
        };

        bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(loaded[0], recOps, _ => { }, CancellationToken.None);
        Assert.False(resolved);
        Assert.Equal(0, deleteCalls); // Server OldRemotePath MUST NOT be deleted!
        var persisted = UploadRecoveryJournal.LoadForResourceStrict("ftp.example.jp|21|deploy").Single();
        Assert.Equal(UploadJournalState.ManualReviewRequired, persisted.State);
    }

    [Fact]
    public async Task AutoRecovery_RealTryRecoverLocalBackupFromServerOld_HandlesMatchMismatchAndDownloadFailure()
    {
        // P1-02 (v1.2.8) & Section 7 integration test exercising the REAL TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync!
        string bkDir = Path.Combine(_tempRoot, "v128_p102_real_recover");
        Directory.CreateDirectory(bkDir);
        string seedFile = Path.Combine(bkDir, "seed_a.html");
        File.WriteAllText(seedFile, "ORIGINAL_A_16BYT", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(seedFile);
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        // Case 1: SHA-256 MISMATCH (same 16B size, different content C on server oldRemote!) ->
        //         MUST return PreservedDifferentVersion, save alternate file on disk, KEEP original LocalBackupSha256 == shaA,
        //         NEVER delete server OldRemotePath, and escalate journal to ManualReviewRequired!
        string missingBk1 = Path.Combine(bkDir, "missing1.html");
        var entryMismatch = new UploadJournalEntry
        {
            Id = "v128-real-mismatch",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/mismatch.html",
            OldRemotePath = "/._ftpdx_old_m.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = missingBk1,
            LocalBackupSha256 = shaA,
            LocalBackupSize = 16
        };
        UploadRecoveryJournal.RegisterNewStrict(entryMismatch);

        var mismatchClient = new FakeStagedBackupClient("DIFFERENT_C_16BT");
        int deleteOldCallsMismatch = 0;
        var opsMismatch = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(
                p == entryMismatch.RemotePath || p == entryMismatch.OldRemotePath
                    ? RemoteFileExistence.Exists
                    : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(15L),
            DeleteFileAsync = (_, _) => { deleteOldCallsMismatch++; return Task.CompletedTask; },
            RenameAsync = (_, _, _) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => { deleteOldCallsMismatch++; return Task.CompletedTask; },
            VerifyLocalBackupIntact = FtpTransferEngine.IsJournalLocalBackupIntact,
            TryRecoverLocalBackupFromOldAsync = (e, tok) =>
                FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(mismatchClient, conn, e, _ => { }, tok)
        };

        bool resolvedMismatch = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(entryMismatch, opsMismatch, _ => { }, CancellationToken.None);
        Assert.False(resolvedMismatch);
        Assert.Equal(0, deleteOldCallsMismatch); // OldRemotePath MUST remain protected on server!
        var persistedMismatch = UploadRecoveryJournal.LoadForResourceStrict(entryMismatch.ResourceKey).Single(e => e.Id == entryMismatch.Id);
        Assert.Equal(UploadJournalState.ManualReviewRequired, persistedMismatch.State);
        Assert.Equal(shaA, persistedMismatch.LocalBackupSha256); // Original expected hash MUST NOT be overwritten!
        Assert.Equal(missingBk1, persistedMismatch.LocalBackupPath);
        string[] diffFiles = Directory.GetFiles(bkDir, "missing1.html.different_version_*");
        Assert.Single(diffFiles);
        Assert.Equal("DIFFERENT_C_16BT", File.ReadAllText(diffFiles[0], Encoding.UTF8));

        // Case 2: SHA-256 EXACT MATCH (server oldRemote contains ORIGINAL_A_16BYT) ->
        //         MUST return MatchedOriginal, save recovered file on disk, verify SHA-256, and clean OldRemotePath!
        string missingBk2 = Path.Combine(bkDir, "missing2.html");
        var entryMatch = new UploadJournalEntry
        {
            Id = "v128-real-match",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/match.html",
            OldRemotePath = "/._ftpdx_old_ok.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = missingBk2,
            LocalBackupSha256 = shaA,
            LocalBackupSize = 16,
            LocalBackupSnapshotDir = bkDir,
            LocalBackupManifestPath = Path.Combine(bkDir, "manifest.json")
        };
        UploadRecoveryJournal.RegisterNewStrict(entryMatch);

        var matchClient = new FakeStagedBackupClient("ORIGINAL_A_16BYT");
        int deleteOldCallsMatch = 0;
        var opsMatch = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(
                p == entryMatch.RemotePath || p == entryMatch.OldRemotePath
                    ? RemoteFileExistence.Exists
                    : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(15L),
            DeleteFileAsync = (_, _) => Task.CompletedTask,
            RenameAsync = (_, _, _) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => { deleteOldCallsMatch++; return Task.CompletedTask; },
            VerifyLocalBackupIntact = FtpTransferEngine.IsJournalLocalBackupIntact,
            TryRecoverLocalBackupFromOldAsync = (e, tok) =>
                FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(matchClient, conn, e, _ => { }, tok)
        };

        bool resolvedMatch = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(entryMatch, opsMatch, _ => { }, CancellationToken.None);
        Assert.True(resolvedMatch);
        Assert.Equal(1, deleteOldCallsMatch);
        Assert.True(FtpTransferEngine.IsJournalLocalBackupIntact(entryMatch));
        Assert.Equal("ORIGINAL_A_16BYT", File.ReadAllText(entryMatch.LocalBackupPath, Encoding.UTF8));

        // Case 3: Download failure / mid-recovery exception (size mismatch 4B vs 16B) ->
        //         MUST return Failed, leave zero leftover .tmp files, and keep OldRemotePath protected!
        var shortClient = new FakeStagedBackupClient("FOUR");
        var entryFail = new UploadJournalEntry
        {
            Id = "v128-real-fail",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            RemotePath = "/fail.html",
            OldRemotePath = "/._ftpdx_old_f.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = Path.Combine(bkDir, "missing3.html"),
            LocalBackupSha256 = shaA,
            LocalBackupSize = 16
        };
        var failRes = await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(shortClient, conn, entryFail, _ => { }, CancellationToken.None);
        Assert.Equal(LocalBackupRecoveryStatus.PreservedDifferentVersion, failRes.Status);
        Assert.Empty(Directory.GetFiles(bkDir, ".ftpdx_autorec_bk_*.tmp"));
        Assert.Equal(shaA, entryFail.LocalBackupSha256);
    }

    [Fact]
    public async Task SafeUploadAndAutoRecovery_NewUploadWithPcBackupEnabled_MarksNotRequiredAndAutoRecoversCleanly()
    {
        // P2-01 (v1.2.8):
        // Even when PC backup feature is ENABLED, uploading a brand-new file (remote NotFound, no existing old version)
        // MUST persist LocalBackupRequirement.NotRequired so a crash after Swapped auto-recovers cleanly without false ManualReviewRequired!
        string workDir = Path.Combine(_tempRoot, "v128_p201_new_upload");
        Directory.CreateDirectory(workDir);
        string localSrc = Path.Combine(workDir, "brand_new.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false)); // 15B
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        using var cts = new CancellationTokenSource();
        var ops = new FtpTransferEngine.SafeUploadRemoteOps
        {
            PreferTwoStageOverwriteStaging = true,
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(-1L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.NotFound),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(-2L),
            VerifyPublishedMainSizeAsync = (_, tok) =>
            {
                // Simulate crash/cancel right after Swapped was persisted!
                cts.Cancel();
                throw new OperationCanceledException(tok);
            },
            RenameAsync = (_, _, _) => Task.CompletedTask,
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedNotStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(true),
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
            BackupStagedOldBeforeFinalSwapAsync = (_, _, _) => Task.CompletedTask,
            VerifyLocalBackupStillIntactBeforeSwap = () => false,
            GetCurrentLocalBackupMetadata = () => (LocalBackupRequirement.NotRequired, "", "", -1L)
        };

        await Assert.ThrowsAsync<NonRetryableTransferException>(async () =>
            await FtpTransferEngine.ExecuteSafeUploadCoreAsync(
                conn, "sess-v128-p201", localSrc, "/brand_new.html", 15L, ops, null, _ => { }, cts.Token));

        var persisted = UploadRecoveryJournal.LoadForResourceStrict(FtpTransferEngine.BuildResourceKey(conn))
            .Single(e => e.RemotePath == "/brand_new.html");
        Assert.Equal(UploadJournalState.Swapped, persisted.State);
        Assert.Equal(LocalBackupRequirement.NotRequired, persisted.LocalBackupRequirement);

        // Now run auto-recovery -> MUST resolve cleanly (true) WITHOUT requiring any non-existent PC backup!
        var recOps = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(
                p == "/brand_new.html" ? RemoteFileExistence.Exists : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(15L),
            DeleteFileAsync = (_, _) => Task.CompletedTask,
            RenameAsync = (_, _, _) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => Task.CompletedTask,
            VerifyLocalBackupIntact = FtpTransferEngine.IsJournalLocalBackupIntact
        };
        bool autoRecovered = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(persisted, recOps, _ => { }, CancellationToken.None);
        Assert.True(autoRecovered);
        Assert.Empty(UploadRecoveryJournal.LoadForResourceStrict(FtpTransferEngine.BuildResourceKey(conn)));
    }

    [Fact]
    public void FtpTransferEngine_StructuredMetadataProbe_DistinguishesPermanentUnsupportedFromTransientErrorAndUnknown()
    {
        // P2-02 (v1.2.8):
        // 1) Reply code & exception classification
        Assert.Equal(RemoteMetadataProbeStatus.Unsupported, FtpTransferEngine.ClassifyFtpReplyCodeForMetadataProbe("502"));
        Assert.Equal(RemoteMetadataProbeStatus.Unsupported, FtpTransferEngine.ClassifyFtpReplyCodeForMetadataProbe("500"));
        Assert.Equal(RemoteMetadataProbeStatus.Unsupported, FtpTransferEngine.ClassifyFtpReplyCodeForMetadataProbe("501"));
        Assert.Equal(RemoteMetadataProbeStatus.Unsupported, FtpTransferEngine.ClassifyFtpReplyCodeForMetadataProbe("504"));
        Assert.Equal(RemoteMetadataProbeStatus.TransientError, FtpTransferEngine.ClassifyFtpReplyCodeForMetadataProbe("450"));
        Assert.Equal(RemoteMetadataProbeStatus.TransientError, FtpTransferEngine.ClassifyFtpReplyCodeForMetadataProbe("421"));
        Assert.Equal(RemoteMetadataProbeStatus.Unknown, FtpTransferEngine.ClassifyFtpReplyCodeForMetadataProbe("550"));
        Assert.Equal(RemoteMetadataProbeStatus.Unsupported, FtpTransferEngine.ClassifyMetadataProbeException(new NotSupportedException()));
        Assert.Equal(RemoteMetadataProbeStatus.TransientError, FtpTransferEngine.ClassifyMetadataProbeException(new IOException("reset")));
        Assert.Equal(RemoteMetadataProbeStatus.TransientError, FtpTransferEngine.ClassifyMetadataProbeException(new TimeoutException()));

        // 2) Structured overwrite approval matching
        var allUnsupported = new RemoteOverwriteMetadataSnapshot(
            -1, RemoteMetadataProbeStatus.Unsupported,
            DateTime.MinValue, RemoteMetadataProbeStatus.Unsupported,
            null, RemoteMetadataProbeStatus.Unsupported);
        var transientErr = new RemoteOverwriteMetadataSnapshot(
            -1, RemoteMetadataProbeStatus.TransientError,
            DateTime.MinValue, RemoteMetadataProbeStatus.Unsupported,
            null, RemoteMetadataProbeStatus.Unsupported);
        var unknownErr = new RemoteOverwriteMetadataSnapshot(
            -1, RemoteMetadataProbeStatus.Unknown,
            DateTime.MinValue, RemoteMetadataProbeStatus.Unknown,
            null, RemoteMetadataProbeStatus.Unsupported);

        // Permanent Unsupported + user acknowledged warning + same attempt -> allowed!
        Assert.True(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, allUnsupported, allUnsupported, isRetryAttempt: false, userAcknowledgedMetadataUnsupported: true));
        // Without explicit user acknowledgement -> blocked!
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, allUnsupported, allUnsupported, isRetryAttempt: false, userAcknowledgedMetadataUnsupported: false));
        // On retry attempt -> ALWAYS blocked even for Unsupported!
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, allUnsupported, allUnsupported, isRetryAttempt: true, userAcknowledgedMetadataUnsupported: true));
        // TransientError or Unknown -> NEVER relaxed even on same attempt with warning acknowledged!
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, transientErr, transientErr, isRetryAttempt: false, userAcknowledgedMetadataUnsupported: true));
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, allUnsupported, transientErr, isRetryAttempt: false, userAcknowledgedMetadataUnsupported: true));
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, unknownErr, unknownErr, isRetryAttempt: false, userAcknowledgedMetadataUnsupported: true));
    }

    [Fact]
    public void UploadRecoveryJournal_SchemaVersion4MigratesLosslesslyToSchemaVersion5()
    {
        // P1-01 (v1.2.8 / v1.2.9): Verify v1.2.7 SchemaVersion=4 journal migrates conservatively to SchemaVersion=5:
        // - LocalBackupRequired=true with BOTH path & sha256 -> Required
        // - LocalBackupRequired=true with missing path/sha256 -> Unknown
        // - Upload entry with LocalBackupRequired=false -> Unknown (because v1.2.7 migrated legacy V3 entries as false!)
        // - PathOperationLock -> NotRequired (provably not a file upload)
        string jDir = UploadRecoveryJournal.JournalDirectoryOverride!;
        Directory.CreateDirectory(jDir);

        var v4Entries = new List<UploadJournalEntryV4>
        {
            new()
            {
                Id = "v4-req", ResourceKey = "ftp.example.jp|21|u", Host = "ftp.example.jp", Port = 21, User = "u",
                RemotePath = "/a.html", State = UploadJournalState.Swapped,
                LocalBackupRequired = true, LocalBackupPath = "/bk/a.html", LocalBackupSha256 = new string('a', 64), LocalBackupSize = 16
            },
            new()
            {
                Id = "v4-ambig", ResourceKey = "ftp.example.jp|21|u", Host = "ftp.example.jp", Port = 21, User = "u",
                RemotePath = "/b.html", State = UploadJournalState.Swapped,
                LocalBackupRequired = true, LocalBackupPath = "", LocalBackupSha256 = "", LocalBackupSize = -1
            },
            new()
            {
                Id = "v4-false-upload", ResourceKey = "ftp.example.jp|21|u", Host = "ftp.example.jp", Port = 21, User = "u",
                RemotePath = "/c.html", OldRemotePath = "/._ftpdx_c.ftpdxold", State = UploadJournalState.Swapped,
                LocalBackupRequired = false
            },
            new()
            {
                Id = "v4-path-lock", ResourceKey = "ftp.example.jp|21|u", Host = "ftp.example.jp", Port = 21, User = "u",
                RemotePath = "/d.html", State = UploadJournalState.PathOperationLock,
                LocalBackupRequired = false
            }
        };
        string v4Sha = UploadRecoveryJournal.ComputeEntriesSha256(v4Entries);
        var opts = new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        string v4Json = System.Text.Json.JsonSerializer.Serialize(new
        {
            SchemaVersion = 4,
            Generation = 3L,
            UpdatedAtUtc = "2026-12-13T05:00:00Z",
            EntriesSha256 = v4Sha,
            Entries = v4Entries
        }, opts);

        File.WriteAllText(UploadRecoveryJournal.JournalPath, v4Json, new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "3", new UTF8Encoding(false));

        var loaded = UploadRecoveryJournal.LoadForResourceStrict("ftp.example.jp|21|u");
        Assert.Equal(4, loaded.Count);
        Assert.Equal(LocalBackupRequirement.Required, loaded.Single(e => e.Id == "v4-req").LocalBackupRequirement);
        Assert.Equal(LocalBackupRequirement.Unknown, loaded.Single(e => e.Id == "v4-ambig").LocalBackupRequirement);
        Assert.Equal(LocalBackupRequirement.Unknown, loaded.Single(e => e.Id == "v4-false-upload").LocalBackupRequirement);
        Assert.Equal(LocalBackupRequirement.NotRequired, loaded.Single(e => e.Id == "v4-path-lock").LocalBackupRequirement);

        using var migratedDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8));
        Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, migratedDoc.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal(4L, migratedDoc.RootElement.GetProperty("Generation").GetInt64());
    }

    [Fact]
    public async Task UploadRecoveryJournal_StagedMigrationV3ToV4ToV5_PreservesUnknownBackupRequirementAndProtectsServerOld()
    {
        // P1-01 (v1.2.9):
        // Simulate a user who crashed in v1.2.6 (SchemaVersion=3), upgraded to v1.2.7 (which migrated V3->V4 with LocalBackupRequired=false),
        // and then upgraded to v1.2.9 (SchemaVersion=4 -> SchemaVersion=5)!
        // Auto-recovery MUST treat the staged-migrated entry as LocalBackupRequirement.Unknown,
        // NEVER delete OldRemotePath, and escalate to ManualReviewRequired!
        string jDir = UploadRecoveryJournal.JournalDirectoryOverride!;
        Directory.CreateDirectory(jDir);

        // Step 1: Original v1.2.6 SchemaVersion=3 entry
        var v3Entry = new UploadJournalEntryV3
        {
            Id = "v126-staged-entry",
            ResourceKey = "ftp.example.jp|21|deploy",
            SiteKey = "ftp.example.jp|21|deploy|0",
            Host = "ftp.example.jp",
            Port = 21,
            User = "deploy",
            RemotePath = "/staged.html",
            TempRemotePath = "/._ftpdx_t.ftpdxtmp",
            OldRemotePath = "/._ftpdx_o.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            UpdatedAtUtc = "2026-12-13T01:00:00Z"
        };

        // Step 2: Simulate v1.2.7's V3->V4 migration (which set LocalBackupRequired = false!)
        var v4MigratedEntries = new List<UploadJournalEntryV4>
        {
            new()
            {
                Id = v3Entry.Id,
                ResourceKey = v3Entry.ResourceKey,
                SiteKey = v3Entry.SiteKey,
                Host = v3Entry.Host,
                Port = v3Entry.Port,
                User = v3Entry.User,
                RemotePath = v3Entry.RemotePath,
                TempRemotePath = v3Entry.TempRemotePath,
                OldRemotePath = v3Entry.OldRemotePath,
                OriginalSize = v3Entry.OriginalSize,
                ExpectedNewSize = v3Entry.ExpectedNewSize,
                State = v3Entry.State,
                UpdatedAtUtc = "2026-12-13T02:00:00Z",
                LocalBackupRequired = false,
                LocalBackupPath = "",
                LocalBackupSha256 = "",
                LocalBackupSize = -1
            }
        };

        string v4Sha = UploadRecoveryJournal.ComputeEntriesSha256(v4MigratedEntries);
        var opts = new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        string v4Json = System.Text.Json.JsonSerializer.Serialize(new
        {
            SchemaVersion = 4,
            Generation = 7L,
            UpdatedAtUtc = "2026-12-13T02:00:00Z",
            EntriesSha256 = v4Sha,
            Entries = v4MigratedEntries
        }, opts);

        File.WriteAllText(UploadRecoveryJournal.JournalPath, v4Json, new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "7", new UTF8Encoding(false));

        // Step 3: Load in v1.2.9 (V4 -> V5 migration)
        var loaded = UploadRecoveryJournal.LoadForResourceStrict("ftp.example.jp|21|deploy");
        Assert.Single(loaded);
        Assert.Equal(LocalBackupRequirement.Unknown, loaded[0].LocalBackupRequirement);
        Assert.False(FtpTransferEngine.IsJournalLocalBackupIntact(loaded[0]));

        // Step 4: Run auto-recovery -> MUST protect OldRemotePath and escalate to ManualReviewRequired!
        int deleteOldCalls = 0;
        var recOps = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(
                p == "/staged.html" || p == "/._ftpdx_o.ftpdxold"
                    ? RemoteFileExistence.Exists
                    : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(15L),
            DeleteFileAsync = (_, _) => { deleteOldCalls++; return Task.CompletedTask; },
            RenameAsync = (_, _, _) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => { deleteOldCalls++; return Task.CompletedTask; }
        };

        bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(loaded[0], recOps, _ => { }, CancellationToken.None);
        Assert.False(resolved);
        Assert.Equal(0, deleteOldCalls);
        var persisted = UploadRecoveryJournal.LoadForResourceStrict("ftp.example.jp|21|deploy").Single();
        Assert.Equal(UploadJournalState.ManualReviewRequired, persisted.State);
    }

    [Fact]
    public async Task FtpTransferEngine_ProbeFileSizeWithListFallbackCore_PropagatesTransientErrorWithoutDowngradingToUnsupported()
    {
        // P2-01 (v1.2.9):
        // 1) SIZE returns Unsupported (502), then LIST fallback throws transient 450 / IOException -> MUST return TransientError (NOT Unsupported)!
        var (sz1, st1) = await FtpTransferEngine.ProbeFileSizeWithListFallbackCoreAsync(
            _ => Task.FromResult((-1L, RemoteMetadataProbeStatus.Unsupported)),
            _ => throw new IOException("450 Temporarily unavailable"),
            "index.html",
            CancellationToken.None);
        Assert.Equal(-1L, sz1);
        Assert.Equal(RemoteMetadataProbeStatus.TransientError, st1);

        // 2) SIZE returns TransientError (421), then LIST fallback throws Unsupported (502) -> MUST preserve TransientError!
        var (sz2, st2) = await FtpTransferEngine.ProbeFileSizeWithListFallbackCoreAsync(
            _ => Task.FromResult((-1L, RemoteMetadataProbeStatus.TransientError)),
            _ => throw new RemoteProtocolRejectionException("502", "502 Command not implemented"),
            "index.html",
            CancellationToken.None);
        Assert.Equal(-1L, sz2);
        Assert.Equal(RemoteMetadataProbeStatus.TransientError, st2);

        // 3) SIZE returns Unsupported (502), LIST fallback returns exact file with Size=128 -> Succeeded(128)!
        var (sz3, st3) = await FtpTransferEngine.ProbeFileSizeWithListFallbackCoreAsync(
            _ => Task.FromResult((-1L, RemoteMetadataProbeStatus.Unsupported)),
            _ => Task.FromResult(new[]
            {
                new FluentFTP.FtpListItem { Name = "index.html", Type = FluentFTP.FtpObjectType.File, Size = 128 }
            }),
            "index.html",
            CancellationToken.None);
        Assert.Equal(128L, sz3);
        Assert.Equal(RemoteMetadataProbeStatus.Succeeded, st3);

        // 4) SIZE returns Unsupported (502), LIST fallback also returns Unsupported (502) -> Unsupported!
        var (sz4, st4) = await FtpTransferEngine.ProbeFileSizeWithListFallbackCoreAsync(
            _ => Task.FromResult((-1L, RemoteMetadataProbeStatus.Unsupported)),
            _ => throw new RemoteProtocolRejectionException("502", "502 Not supported"),
            "index.html",
            CancellationToken.None);
        Assert.Equal(-1L, sz4);
        Assert.Equal(RemoteMetadataProbeStatus.Unsupported, st4);

        // 5) SIZE returns Unsupported (502), LIST returns entry with Size=-1 (size omitted by server) -> Unsupported!
        var (sz5, st5) = await FtpTransferEngine.ProbeFileSizeWithListFallbackCoreAsync(
            _ => Task.FromResult((-1L, RemoteMetadataProbeStatus.Unsupported)),
            _ => Task.FromResult(new[]
            {
                new FluentFTP.FtpListItem { Name = "index.html", Type = FluentFTP.FtpObjectType.File, Size = -1 }
            }),
            "index.html",
            CancellationToken.None);
        Assert.Equal(-1L, sz5);
        Assert.Equal(RemoteMetadataProbeStatus.Unsupported, st5);
    }

    [Fact]
    public async Task FtpRemoteStorageClient_ProbeFtpSha256Core_PropagatesTransientErrorAcrossHashAndXSha256AndCachesOnlyWhenBothUnsupported()
    {
        // P2-01 (v1.2.9):
        string validHex = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

        // 1) OPTS HASH throws IOException (transient!), then XSHA256 returns 502 (Unsupported) ->
        //    MUST return TransientError and MUST NOT cache Unsupported!
        var (sha1, st1, next1) = await FtpRemoteStorageClient.ProbeFtpSha256CoreAsync(
            "/index.html",
            FtpRemoteStorageClient.FtpRemoteSha256Support.Unknown,
            (cmd, _) =>
            {
                if (cmd.StartsWith("OPTS", StringComparison.Ordinal)) throw new IOException("Connection reset");
                return Task.FromResult(new FluentFTP.FtpReply { Code = "502", Message = "XSHA256 not implemented" });
            },
            CancellationToken.None);
        Assert.Null(sha1);
        Assert.Equal(RemoteMetadataProbeStatus.TransientError, st1);
        Assert.Equal(FtpRemoteStorageClient.FtpRemoteSha256Support.Unknown, next1);

        // 2) OPTS HASH returns 200, HASH returns 450 (transient!), then XSHA256 returns 502 ->
        //    MUST return TransientError and keep Unknown!
        var (sha2, st2, next2) = await FtpRemoteStorageClient.ProbeFtpSha256CoreAsync(
            "/index.html",
            FtpRemoteStorageClient.FtpRemoteSha256Support.Unknown,
            (cmd, _) =>
            {
                if (cmd.StartsWith("OPTS", StringComparison.Ordinal)) return Task.FromResult(new FluentFTP.FtpReply { Code = "200", Message = "SHA-256 selected" });
                if (cmd.StartsWith("HASH", StringComparison.Ordinal)) return Task.FromResult(new FluentFTP.FtpReply { Code = "450", Message = "Busy" });
                return Task.FromResult(new FluentFTP.FtpReply { Code = "502", Message = "Not implemented" });
            },
            CancellationToken.None);
        Assert.Null(sha2);
        Assert.Equal(RemoteMetadataProbeStatus.TransientError, st2);
        Assert.Equal(FtpRemoteStorageClient.FtpRemoteSha256Support.Unknown, next2);

        // 3) Both HASH (502) and XSHA256 (502) clearly Unsupported -> caches Unsupported!
        var (sha3, st3, next3) = await FtpRemoteStorageClient.ProbeFtpSha256CoreAsync(
            "/index.html",
            FtpRemoteStorageClient.FtpRemoteSha256Support.Unknown,
            (_, _) => Task.FromResult(new FluentFTP.FtpReply { Code = "502", Message = "Not implemented" }),
            CancellationToken.None);
        Assert.Null(sha3);
        Assert.Equal(RemoteMetadataProbeStatus.Unsupported, st3);
        Assert.Equal(FtpRemoteStorageClient.FtpRemoteSha256Support.Unsupported, next3);

        // 4) Already cached RfcHashSha256 succeeds, then encounters transient IOException -> returns TransientError & keeps RfcHashSha256!
        var (sha4, st4, next4) = await FtpRemoteStorageClient.ProbeFtpSha256CoreAsync(
            "/index.html",
            FtpRemoteStorageClient.FtpRemoteSha256Support.RfcHashSha256,
            (_, _) => Task.FromResult(new FluentFTP.FtpReply { Code = "213", Message = $"SHA-256 0-0 {validHex} /index.html" }),
            CancellationToken.None);
        Assert.Equal(validHex, sha4);
        Assert.Equal(RemoteMetadataProbeStatus.Succeeded, st4);
        Assert.Equal(FtpRemoteStorageClient.FtpRemoteSha256Support.RfcHashSha256, next4);

        var (sha5, st5, next5) = await FtpRemoteStorageClient.ProbeFtpSha256CoreAsync(
            "/index.html",
            FtpRemoteStorageClient.FtpRemoteSha256Support.RfcHashSha256,
            (_, _) => throw new TimeoutException("HASH timed out"),
            CancellationToken.None);
        Assert.Null(sha5);
        Assert.Equal(RemoteMetadataProbeStatus.TransientError, st5);
        Assert.Equal(FtpRemoteStorageClient.FtpRemoteSha256Support.RfcHashSha256, next5);
    }

    [Fact]
    public async Task AutoRecovery_RealTryRecoverLocalBackupFromServerOld_UpdatesManifestJsonAndPreservesSiblingEntries()
    {
        // P2-02 (v1.2.9):
        // Backup snapshot has {snapDir}/manifest.json referencing both "/other.html" and "/index.html" (under {snapDir}/files/).
        // After "/index.html" local backup is deleted and recovered via TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync,
        // manifest.json MUST update "/index.html"'s relativeBackupPath to the new recovered file while preserving "/other.html" intact!
        string snapDir = Path.Combine(_tempRoot, "v129_p202_manifest_ok");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);

        string origIndex = Path.Combine(filesDir, "index.html");
        string otherFile = Path.Combine(filesDir, "other.html");
        File.WriteAllText(origIndex, "ORIGINAL_A_16BYT", new UTF8Encoding(false));
        File.WriteAllText(otherFile, "OTHER_FILE_16BYT", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(origIndex);
        string shaOther = FtpTransferEngine.ComputeFileSha256Strict(otherFile);

        string manifestPath = Path.Combine(snapDir, "manifest.json");
        string initialManifestJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            createdAtUtc = "2026-12-13T00:00:00Z",
            host = "ftp.example.jp",
            port = 21,
            user = "deploy",
            encryption = "PlainFtp",
            siteLabel = "ftp.example.jp",
            remoteBaseDir = "/",
            filesSubdirectory = "files",
            entryCount = 2,
            entries = new[]
            {
                new { remotePath = "/index.html", relativeBackupPath = "files/index.html", originalSize = 16L, remoteModifiedUtc = "", sha256 = shaA, renamedForWindows = false, wasRebackedUpBeforeUpload = false },
                new { remotePath = "/other.html", relativeBackupPath = "files/other.html", originalSize = 16L, remoteModifiedUtc = "", sha256 = shaOther, renamedForWindows = false, wasRebackedUpBeforeUpload = false }
            }
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(manifestPath, initialManifestJson, new UTF8Encoding(false));

        // Delete origIndex before crash recovery!
        File.Delete(origIndex);

        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var entry = new UploadJournalEntry
        {
            Id = "v129-manifest-ok",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/index.html",
            OldRemotePath = "/._ftpdx_old_m.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = origIndex,
            LocalBackupSha256 = shaA,
            LocalBackupSize = 16
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);

        var matchClient = new FakeStagedBackupClient("ORIGINAL_A_16BYT");
        int deleteOldCalls = 0;
        var recOps = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(
                p == entry.RemotePath || p == entry.OldRemotePath
                    ? RemoteFileExistence.Exists
                    : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(15L),
            DeleteFileAsync = (_, _) => Task.CompletedTask,
            RenameAsync = (_, _, _) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => { deleteOldCalls++; return Task.CompletedTask; },
            VerifyLocalBackupIntact = FtpTransferEngine.IsJournalLocalBackupIntact,
            TryRecoverLocalBackupFromOldAsync = (e, tok) =>
                FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(matchClient, conn, e, _ => { }, tok)
        };

        bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(entry, recOps, _ => { }, CancellationToken.None);
        Assert.True(resolved);
        Assert.Equal(1, deleteOldCalls);

        // Verify manifest.json now points to the newly recovered file AND preserves /other.html!
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        Assert.Equal(2, doc.RootElement.GetProperty("entryCount").GetInt32());
        var entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
        var idxEntry = entries.Single(e => e.GetProperty("remotePath").GetString() == "/index.html");
        string newRel = idxEntry.GetProperty("relativeBackupPath").GetString()!;
        Assert.StartsWith("files/index.html.recovered_", newRel);
        Assert.Equal(shaA, idxEntry.GetProperty("sha256").GetString());
        Assert.True(idxEntry.GetProperty("recoveredByAutoRecovery").GetBoolean());
        Assert.True(File.Exists(Path.Combine(snapDir, newRel.Replace('/', Path.DirectorySeparatorChar))));

        var othEntry = entries.Single(e => e.GetProperty("remotePath").GetString() == "/other.html");
        Assert.Equal("files/other.html", othEntry.GetProperty("relativeBackupPath").GetString());
        Assert.Equal(shaOther, othEntry.GetProperty("sha256").GetString());
    }

    [Fact]
    public async Task AutoRecovery_RealTryRecoverLocalBackupFromServerOld_ProtectsServerOldWhenManifestUpdateFails()
    {
        // P2-02 (v1.2.9):
        // If manifest.json is corrupt (unparseable JSON), TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync MUST fail
        // rather than claiming success with a stale manifest, so RecoverSinglePendingUploadCoreAsync keeps OldRemotePath protected!
        string snapDir = Path.Combine(_tempRoot, "v129_p202_manifest_corrupt");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);

        string origIndex = Path.Combine(filesDir, "index.html");
        File.WriteAllText(origIndex, "ORIGINAL_A_16BYT", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(origIndex);
        File.Delete(origIndex);

        // Write corrupt manifest.json so manifest update MUST fail!
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        File.WriteAllText(manifestPath, "{ CORRUPT_MANIFEST_JSON !!!", new UTF8Encoding(false));

        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var entry = new UploadJournalEntry
        {
            Id = "v129-manifest-fail",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/index.html",
            OldRemotePath = "/._ftpdx_old_mf.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = origIndex,
            LocalBackupSha256 = shaA,
            LocalBackupSize = 16
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);

        var matchClient = new FakeStagedBackupClient("ORIGINAL_A_16BYT");
        int deleteOldCalls = 0;
        var recOps = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(
                p == entry.RemotePath || p == entry.OldRemotePath
                    ? RemoteFileExistence.Exists
                    : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(15L),
            DeleteFileAsync = (_, _) => { deleteOldCalls++; return Task.CompletedTask; },
            RenameAsync = (_, _, _) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => { deleteOldCalls++; return Task.CompletedTask; },
            VerifyLocalBackupIntact = FtpTransferEngine.IsJournalLocalBackupIntact,
            TryRecoverLocalBackupFromOldAsync = (e, tok) =>
                FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(matchClient, conn, e, _ => { }, tok)
        };

        bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(entry, recOps, _ => { }, CancellationToken.None);
        Assert.False(resolved);
        Assert.Equal(0, deleteOldCalls); // Server OldRemotePath MUST remain protected!
        var persisted = UploadRecoveryJournal.LoadForResourceStrict(entry.ResourceKey).Single(e => e.Id == entry.Id);
        Assert.Equal(UploadJournalState.ManualReviewRequired, persisted.State);
    }

    [Fact]
    public async Task FtpTransferEngine_MetadataFallbackSwitch_MaintainsConsistentStatusAcrossUnsupportedAndTransientChanges()
    {
        // P2-01 (v1.2.9):
        // Verify end-to-end consistency when probing switches from Unsupported -> TransientError or Succeeded:
        // 1) Initial prompt sees confirmed Unsupported across SIZE/LIST, MDTM, SHA-256
        // 2) Post-prompt LIST fallback hits transient 450 -> snapshot has HasTransientError=true & IsConfirmedMetadataUnsupported=false
        // 3) DoesSingleOverwriteApprovalStillMatch MUST return false (never treat transient failure as unsupported)!
        var (szPre, stPre) = await FtpTransferEngine.ProbeFileSizeWithListFallbackCoreAsync(
            _ => Task.FromResult((-1L, RemoteMetadataProbeStatus.Unsupported)),
            _ => throw new RemoteProtocolRejectionException("502", "502 LIST unsupported"),
            "index.html",
            CancellationToken.None);
        var (_, shaStPre, _) = await FtpRemoteStorageClient.ProbeFtpSha256CoreAsync(
            "/index.html",
            FtpRemoteStorageClient.FtpRemoteSha256Support.Unknown,
            (_, _) => Task.FromResult(new FluentFTP.FtpReply { Code = "502", Message = "Not implemented" }),
            CancellationToken.None);
        var preSnap = new RemoteOverwriteMetadataSnapshot(szPre, stPre, DateTime.MinValue, RemoteMetadataProbeStatus.Unsupported, null, shaStPre);
        Assert.True(preSnap.IsConfirmedMetadataUnsupported);

        var (szPost, stPost) = await FtpTransferEngine.ProbeFileSizeWithListFallbackCoreAsync(
            _ => Task.FromResult((-1L, RemoteMetadataProbeStatus.Unsupported)),
            _ => throw new IOException("450 Transient LIST error"),
            "index.html",
            CancellationToken.None);
        var postSnap = new RemoteOverwriteMetadataSnapshot(szPost, stPost, DateTime.MinValue, RemoteMetadataProbeStatus.Unsupported, null, RemoteMetadataProbeStatus.Unsupported);
        Assert.True(postSnap.HasTransientError);
        Assert.False(postSnap.IsConfirmedMetadataUnsupported);
        Assert.False(FtpTransferEngine.DoesSingleOverwriteApprovalStillMatch(true, preSnap, postSnap, isRetryAttempt: false, userAcknowledgedMetadataUnsupported: true));
    }

    [Fact]
    public async Task UploadRecoveryJournal_MigratedV5FromV128_ConservativelyUpgradesToV6UnknownAndProtectsServerOld()
    {
        // P1-01 (v1.2.10):
        // Simulate a user who went v1.2.6 (V3) -> v1.2.7 (V4, false) -> v1.2.8 (V5, NotRequired!) -> v1.2.10 (V6)!
        // Because v1.2.8 already migrated the unresolved entry to SchemaVersion=5 with LocalBackupRequirement.NotRequired,
        // v1.2.10 MUST upgrade SchemaVersion 5 -> 6 and conservatively convert non-PathOperationLock NotRequired entries to Unknown,
        // protecting OldRemotePath under ManualReviewRequired!
        string jDir = UploadRecoveryJournal.JournalDirectoryOverride!;
        Directory.CreateDirectory(jDir);

        var v5Entries = new List<UploadJournalEntryV5>
        {
            new()
            {
                Id = "v128-migrated-notreq",
                ResourceKey = "ftp.example.jp|21|deploy",
                SiteKey = "ftp.example.jp|21|deploy|0",
                Host = "ftp.example.jp",
                Port = 21,
                User = "deploy",
                RemotePath = "/legacy_v128.html",
                TempRemotePath = "/._ftpdx_t.ftpdxtmp",
                OldRemotePath = "/._ftpdx_o.ftpdxold",
                OriginalSize = 16,
                ExpectedNewSize = 15,
                State = UploadJournalState.Swapped,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                UpdatedAtUtc = "2026-12-13T04:00:00Z"
            },
            new()
            {
                Id = "v128-valid-required",
                ResourceKey = "ftp.example.jp|21|deploy",
                SiteKey = "ftp.example.jp|21|deploy|0",
                Host = "ftp.example.jp",
                Port = 21,
                User = "deploy",
                RemotePath = "/req_v128.html",
                State = UploadJournalState.Swapped,
                LocalBackupRequirement = LocalBackupRequirement.Required,
                LocalBackupPath = "/bk/req.html",
                LocalBackupSha256 = new string('a', 64),
                LocalBackupSize = 16,
                UpdatedAtUtc = "2026-12-13T04:00:00Z"
            },
            new()
            {
                Id = "v128-lock",
                ResourceKey = "ftp.example.jp|21|deploy",
                SiteKey = "ftp.example.jp|21|deploy|0",
                Host = "ftp.example.jp",
                Port = 21,
                User = "deploy",
                RemotePath = "/lock_dir",
                State = UploadJournalState.PathOperationLock,
                LocalBackupRequirement = LocalBackupRequirement.NotRequired,
                UpdatedAtUtc = "2026-12-13T04:00:00Z"
            }
        };

        string v5Sha = UploadRecoveryJournal.ComputeEntriesSha256(v5Entries);
        var opts = new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        string v5Json = System.Text.Json.JsonSerializer.Serialize(new
        {
            SchemaVersion = 5,
            Generation = 9L,
            UpdatedAtUtc = "2026-12-13T04:00:00Z",
            EntriesSha256 = v5Sha,
            Entries = v5Entries
        }, opts);

        File.WriteAllText(UploadRecoveryJournal.JournalPath, v5Json, new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "9", new UTF8Encoding(false));

        var loaded = UploadRecoveryJournal.LoadForResourceStrict("ftp.example.jp|21|deploy");
        Assert.Equal(3, loaded.Count);
        var migratedSwapped = loaded.Single(e => e.Id == "v128-migrated-notreq");
        Assert.Equal(LocalBackupRequirement.Unknown, migratedSwapped.LocalBackupRequirement);
        Assert.Equal(LocalBackupRequirement.Required, loaded.Single(e => e.Id == "v128-valid-required").LocalBackupRequirement);
        Assert.Equal(LocalBackupRequirement.NotRequired, loaded.Single(e => e.Id == "v128-lock").LocalBackupRequirement);

        using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(UploadRecoveryJournal.JournalPath, Encoding.UTF8)))
        {
            Assert.Equal(UploadJournalDocument.CurrentSchemaVersion, doc.RootElement.GetProperty("SchemaVersion").GetInt32());
            Assert.Equal(10L, doc.RootElement.GetProperty("Generation").GetInt64());
        }

        // Auto-recovery on migratedSwapped MUST NOT delete OldRemotePath and MUST escalate to ManualReviewRequired!
        int deleteOldCalls = 0;
        var recOps = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(
                p == "/legacy_v128.html" || p == "/._ftpdx_o.ftpdxold"
                    ? RemoteFileExistence.Exists
                    : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(15L),
            DeleteFileAsync = (_, _) => { deleteOldCalls++; return Task.CompletedTask; },
            RenameAsync = (_, _, _) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => { deleteOldCalls++; return Task.CompletedTask; }
        };

        bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(migratedSwapped, recOps, _ => { }, CancellationToken.None);
        Assert.False(resolved);
        Assert.Equal(0, deleteOldCalls);
        var after = UploadRecoveryJournal.LoadForResourceStrict("ftp.example.jp|21|deploy").Single(e => e.Id == "v128-migrated-notreq");
        Assert.Equal(UploadJournalState.ManualReviewRequired, after.State);
    }

    [Fact]
    public void UploadRecoveryJournal_AllLegacySchemasV2V3V4V5_MigrateConsistentlyToSchema6WithConservativeBackupProtection()
    {
        // P1-01 (v1.2.10): Systematic consistency matrix across V2_076, V2_077, V3, V4, V5, and legacy unversioned array!
        var opts = new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };

        void ResetJournalDir()
        {
            string jDir = UploadRecoveryJournal.JournalDirectoryOverride!;
            if (Directory.Exists(jDir)) Directory.Delete(jDir, recursive: true);
            Directory.CreateDirectory(jDir);
        }

        // 1) Legacy unversioned array -> Unknown
        ResetJournalDir();
        string legacyArr = """[{"Id":"arr1","Host":"h.jp","Port":21,"User":"u","RemotePath":"/a","State":"Swapped"}]""";
        File.WriteAllText(UploadRecoveryJournal.JournalPath, legacyArr, new UTF8Encoding(false));
        var loadedArr = UploadRecoveryJournal.LoadForResourceStrict("h.jp|21|u");
        Assert.Single(loadedArr);
        Assert.Equal(LocalBackupRequirement.Unknown, loadedArr[0].LocalBackupRequirement);

        // 2) V2_076 -> Unknown
        ResetJournalDir();
        var v2076 = new List<UploadJournalEntryV2_076> { new() { Id = "v26", ResourceKey = "h.jp|21|u", Host = "h.jp", Port = 21, User = "u", RemotePath = "/a", State = UploadJournalState.Swapped } };
        File.WriteAllText(UploadRecoveryJournal.JournalPath, System.Text.Json.JsonSerializer.Serialize(new { SchemaVersion = 2, Generation = 1L, EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(v2076), Entries = v2076 }, opts), new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "1", new UTF8Encoding(false));
        Assert.Equal(LocalBackupRequirement.Unknown, UploadRecoveryJournal.LoadForResourceStrict("h.jp|21|u").Single().LocalBackupRequirement);

        // 3) V2_077 -> Unknown
        ResetJournalDir();
        var v2077 = new List<UploadJournalEntryV2_077> { new() { Id = "v27", ResourceKey = "h.jp|21|u", Host = "h.jp", Port = 21, User = "u", RemotePath = "/a", State = UploadJournalState.Swapped } };
        File.WriteAllText(UploadRecoveryJournal.JournalPath, System.Text.Json.JsonSerializer.Serialize(new { SchemaVersion = 2, Generation = 1L, EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(v2077), Entries = v2077 }, opts), new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "1", new UTF8Encoding(false));
        Assert.Equal(LocalBackupRequirement.Unknown, UploadRecoveryJournal.LoadForResourceStrict("h.jp|21|u").Single().LocalBackupRequirement);

        // 4) V3 -> Unknown
        ResetJournalDir();
        var v3 = new List<UploadJournalEntryV3> { new() { Id = "v3", ResourceKey = "h.jp|21|u", Host = "h.jp", Port = 21, User = "u", RemotePath = "/a", State = UploadJournalState.Swapped } };
        File.WriteAllText(UploadRecoveryJournal.JournalPath, System.Text.Json.JsonSerializer.Serialize(new { SchemaVersion = 3, Generation = 1L, EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(v3), Entries = v3 }, opts), new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "1", new UTF8Encoding(false));
        Assert.Equal(LocalBackupRequirement.Unknown, UploadRecoveryJournal.LoadForResourceStrict("h.jp|21|u").Single().LocalBackupRequirement);

        // 5) V4 (false) -> Unknown
        ResetJournalDir();
        var v4 = new List<UploadJournalEntryV4> { new() { Id = "v4", ResourceKey = "h.jp|21|u", Host = "h.jp", Port = 21, User = "u", RemotePath = "/a", State = UploadJournalState.Swapped, LocalBackupRequired = false } };
        File.WriteAllText(UploadRecoveryJournal.JournalPath, System.Text.Json.JsonSerializer.Serialize(new { SchemaVersion = 4, Generation = 1L, EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(v4), Entries = v4 }, opts), new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "1", new UTF8Encoding(false));
        Assert.Equal(LocalBackupRequirement.Unknown, UploadRecoveryJournal.LoadForResourceStrict("h.jp|21|u").Single().LocalBackupRequirement);

        // 6) V5 (NotRequired) -> Unknown
        ResetJournalDir();
        var v5 = new List<UploadJournalEntryV5> { new() { Id = "v5", ResourceKey = "h.jp|21|u", Host = "h.jp", Port = 21, User = "u", RemotePath = "/a", State = UploadJournalState.Swapped, LocalBackupRequirement = LocalBackupRequirement.NotRequired } };
        File.WriteAllText(UploadRecoveryJournal.JournalPath, System.Text.Json.JsonSerializer.Serialize(new { SchemaVersion = 5, Generation = 1L, EntriesSha256 = UploadRecoveryJournal.ComputeEntriesSha256(v5), Entries = v5 }, opts), new UTF8Encoding(false));
        File.WriteAllText(UploadRecoveryJournal.GenerationSidecarPath, "1", new UTF8Encoding(false));
        Assert.Equal(LocalBackupRequirement.Unknown, UploadRecoveryJournal.LoadForResourceStrict("h.jp|21|u").Single().LocalBackupRequirement);
    }

    [Fact]
    public async Task AutoRecovery_UserPwaManifestJsonInsideBackupFiles_DoesNotConfuseWithBackupManifestAndUpdatesRealSnapshotManifest()
    {
        // P2-01 (v1.2.10):
        // User's website has BOTH "/app/manifest.json" (a PWA web app manifest!) AND "/app/index.html" backed up under {snapDir}/files/app/.
        // Both with explicit LocalBackupSnapshotDir AND with legacy fallback (LocalBackupSnapshotDir == ""),
        // auto-recovery MUST update ONLY {snapDir}/manifest.json and leave {snapDir}/files/app/manifest.json byte-for-byte untouched!
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        const string pwaManifestContent = """{"name":"My Website PWA","short_name":"MySite","start_url":"/","display":"standalone"}""";

        foreach (bool useExplicitSnapshotDir in new[] { true, false })
        {
            string snapDir = Path.Combine(_tempRoot, $"v1210_pwa_{(useExplicitSnapshotDir ? "explicit" : "fallback")}");
            string appFilesDir = Path.Combine(snapDir, "files", "app");
            Directory.CreateDirectory(appFilesDir);

            string userPwaManifestPath = Path.Combine(appFilesDir, "manifest.json");
            File.WriteAllText(userPwaManifestPath, pwaManifestContent, new UTF8Encoding(false));

            string origIndex = Path.Combine(appFilesDir, "index.html");
            File.WriteAllText(origIndex, "ORIGINAL_A_16BYT", new UTF8Encoding(false));
            string shaA = FtpTransferEngine.ComputeFileSha256Strict(origIndex);
            File.Delete(origIndex);

            string realManifestPath = Path.Combine(snapDir, "manifest.json");
            string realManifestJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                schemaVersion = 2,
                createdAtUtc = "2026-12-13T00:00:00Z",
                host = conn.Host,
                port = conn.Port,
                user = conn.User,
                encryption = conn.Encryption.ToString(),
                siteLabel = conn.Host,
                remoteBaseDir = "/",
                filesSubdirectory = "files",
                entryCount = 1,
                entries = new[]
                {
                    new { remotePath = "/app/index.html", relativeBackupPath = "files/app/index.html", originalSize = 16L, remoteModifiedUtc = "", sha256 = shaA, renamedForWindows = false, wasRebackedUpBeforeUpload = false }
                }
            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(realManifestPath, realManifestJson, new UTF8Encoding(false));

            var entry = new UploadJournalEntry
            {
                Id = $"v1210-pwa-{useExplicitSnapshotDir}",
                ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
                SiteKey = FtpTransferEngine.BuildSiteKey(conn),
                Host = conn.Host,
                Port = conn.Port,
                User = conn.User,
                RemotePath = "/app/index.html",
                OldRemotePath = "/app/._ftpdx_old_pwa.ftpdxold",
                OriginalSize = 16,
                ExpectedNewSize = 15,
                State = UploadJournalState.Swapped,
                LocalBackupRequirement = LocalBackupRequirement.Required,
                LocalBackupPath = origIndex,
                LocalBackupSha256 = shaA,
                LocalBackupSize = 16,
                LocalBackupSnapshotDir = useExplicitSnapshotDir ? snapDir : "",
                LocalBackupManifestPath = useExplicitSnapshotDir ? realManifestPath : ""
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);

            var client = new FakeStagedBackupClient("ORIGINAL_A_16BYT");
            var res = await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(client, conn, entry, _ => { }, CancellationToken.None);
            Assert.Equal(LocalBackupRecoveryStatus.MatchedOriginal, res.Status);

            // 1) User's PWA manifest.json inside files/app/ MUST be completely untouched!
            Assert.Equal(pwaManifestContent, File.ReadAllText(userPwaManifestPath, Encoding.UTF8));

            // 2) Real FTPDX snapshot manifest.json MUST be updated to files/app/index.html.recovered_*!
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(realManifestPath, Encoding.UTF8));
            var ent = doc.RootElement.GetProperty("entries").EnumerateArray().Single();
            Assert.StartsWith("files/app/index.html.recovered_", ent.GetProperty("relativeBackupPath").GetString()!);
            Assert.Equal(shaA, ent.GetProperty("sha256").GetString());

            // 3) Journal entry now stores authoritative snapshotDir & manifestPath!
            Assert.Equal(Path.GetFullPath(snapDir), Path.GetFullPath(entry.LocalBackupSnapshotDir));
            Assert.Equal(Path.GetFullPath(realManifestPath), Path.GetFullPath(entry.LocalBackupManifestPath));
            UploadRecoveryJournal.RemoveStrict(entry.Id);
        }
    }

    [Fact]
    public async Task AutoRecovery_ManifestBelongingToDifferentHostOrUser_RejectsUpdateAndProtectsServerOld()
    {
        // P2-01 (v1.2.10):
        // If the manifest.json at the snapshot directory belongs to a DIFFERENT host/user,
        // TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync MUST reject it (return Failed)
        // and RecoverSinglePendingUploadCoreAsync MUST protect server OldRemotePath under ManualReviewRequired!
        string snapDir = Path.Combine(_tempRoot, "v1210_wrong_owner_manifest");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);

        string origIndex = Path.Combine(filesDir, "index.html");
        File.WriteAllText(origIndex, "ORIGINAL_A_16BYT", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(origIndex);
        File.Delete(origIndex);

        string foreignManifestPath = Path.Combine(snapDir, "manifest.json");
        string foreignManifestJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            createdAtUtc = "2026-12-13T00:00:00Z",
            host = "other-server.example.net", // DIFFERENT HOST!
            port = 21,
            user = "otheruser",
            encryption = "PlainFtp",
            siteLabel = "other-server.example.net",
            remoteBaseDir = "/",
            filesSubdirectory = "files",
            entryCount = 0,
            entries = Array.Empty<object>()
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(foreignManifestPath, foreignManifestJson, new UTF8Encoding(false));

        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var entry = new UploadJournalEntry
        {
            Id = "v1210-foreign-manifest",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/index.html",
            OldRemotePath = "/._ftpdx_old_fm.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = origIndex,
            LocalBackupSha256 = shaA,
            LocalBackupSize = 16,
            LocalBackupSnapshotDir = snapDir,
            LocalBackupManifestPath = foreignManifestPath
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);

        var client = new FakeStagedBackupClient("ORIGINAL_A_16BYT");
        int deleteOldCalls = 0;
        var recOps = new FtpTransferEngine.AutoRecoveryRemoteOps
        {
            CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(
                p == entry.RemotePath || p == entry.OldRemotePath
                    ? RemoteFileExistence.Exists
                    : RemoteFileExistence.NotFound),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(15L),
            DeleteFileAsync = (_, _) => { deleteOldCalls++; return Task.CompletedTask; },
            RenameAsync = (_, _, _) => Task.CompletedTask,
            EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => { deleteOldCalls++; return Task.CompletedTask; },
            VerifyLocalBackupIntact = FtpTransferEngine.IsJournalLocalBackupIntact,
            TryRecoverLocalBackupFromOldAsync = (e, tok) =>
                FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(client, conn, e, _ => { }, tok)
        };

        bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(entry, recOps, _ => { }, CancellationToken.None);
        Assert.False(resolved);
        Assert.Equal(0, deleteOldCalls);
        Assert.Equal(foreignManifestJson, File.ReadAllText(foreignManifestPath, Encoding.UTF8)); // Foreign manifest untouched!
        var persisted = UploadRecoveryJournal.LoadForResourceStrict(entry.ResourceKey).Single(e => e.Id == entry.Id);
        Assert.Equal(UploadJournalState.ManualReviewRequired, persisted.State);
    }

    [Fact]
    public async Task AutoRecovery_CrashBetweenManifestUpdateAndJournalUpdate_ReRunsIdempotentlyWithoutDuplicatingManifestEntries()
    {
        // Section 7 (v1.2.10):
        // Simulate a crash AFTER UpdateBackupManifestAfterAutoRecoveryStrict succeeded, BEFORE journal UpsertStrict!
        // On the next startup, the journal still points to the deleted original path -> running auto-recovery again
        // MUST update the single existing manifest entry in place (entryCount stays 2, zero duplicates) and succeed!
        string snapDir = Path.Combine(_tempRoot, "v1210_mid_crash_idempotent");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);

        string origIndex = Path.Combine(filesDir, "index.html");
        string siblingFile = Path.Combine(filesDir, "style.css");
        File.WriteAllText(origIndex, "ORIGINAL_A_16BYT", new UTF8Encoding(false));
        File.WriteAllText(siblingFile, "STYLE_CSS_16BYTE", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(origIndex);
        string shaStyle = FtpTransferEngine.ComputeFileSha256Strict(siblingFile);
        File.Delete(origIndex);

        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        File.WriteAllText(manifestPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            createdAtUtc = "2026-12-13T00:00:00Z",
            host = conn.Host,
            port = conn.Port,
            user = conn.User,
            encryption = conn.Encryption.ToString(),
            siteLabel = conn.Host,
            remoteBaseDir = "/",
            filesSubdirectory = "files",
            entryCount = 2,
            entries = new[]
            {
                new { remotePath = "/index.html", relativeBackupPath = "files/index.html", originalSize = 16L, remoteModifiedUtc = "", sha256 = shaA, renamedForWindows = false, wasRebackedUpBeforeUpload = false },
                new { remotePath = "/style.css", relativeBackupPath = "files/style.css", originalSize = 16L, remoteModifiedUtc = "", sha256 = shaStyle, renamedForWindows = false, wasRebackedUpBeforeUpload = false }
            }
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        var staleJournalEntry = new UploadJournalEntry
        {
            Id = "v1210-mid-crash",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/index.html",
            OldRemotePath = "/._ftpdx_old_mc.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = origIndex,
            LocalBackupSha256 = shaA,
            LocalBackupSize = 16,
            LocalBackupSnapshotDir = snapDir,
            LocalBackupManifestPath = manifestPath
        };
        UploadRecoveryJournal.RegisterNewStrict(staleJournalEntry);

        // First partial step: manifest updated to recovered_1, then simulated crash BEFORE journal update!
        string firstRecovered = Path.Combine(filesDir, "index.html.recovered_pass1");
        File.WriteAllText(firstRecovered, "ORIGINAL_A_16BYT", new UTF8Encoding(false));
        FtpTransferEngine.UpdateBackupManifestAfterAutoRecoveryStrict(origIndex, staleJournalEntry, conn, firstRecovered, shaA, 16L);

        // Second full run after restart (journal still has origIndex):
        var client = new FakeStagedBackupClient("ORIGINAL_A_16BYT");
        var res2 = await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(client, conn, staleJournalEntry, _ => { }, CancellationToken.None);
        Assert.Equal(LocalBackupRecoveryStatus.MatchedOriginal, res2.Status);

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        Assert.Equal(2, doc.RootElement.GetProperty("entryCount").GetInt32()); // Zero duplicates!
        var entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(2, entries.Count);
        Assert.Single(entries, e => e.GetProperty("remotePath").GetString() == "/index.html");
        Assert.Single(entries, e => e.GetProperty("remotePath").GetString() == "/style.css");
    }

    [Fact]
    public async Task SafeUploadAndAutoRecovery_PersistsSnapshotDirInV6JournalAndRecoversMultipleFilesConsistentlyInSameManifest()
    {
        // P2-01 & Section 7 (v1.2.10):
        // 1) ExecuteSafeUploadCoreAsync persists LocalBackupSnapshotDir & LocalBackupManifestPath into SchemaVersion=6 journal.
        // 2) Recovering 2 separate files in the same snapshot updates both entries in manifest.json consistently without losing either!
        string snapDir = Path.Combine(_tempRoot, "v1210_multi_recovery");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string manifestPath = Path.Combine(snapDir, "manifest.json");

        string localSrc = Path.Combine(_tempRoot, "v1210_src.html");
        File.WriteAllText(localSrc, "NEW_WEB_CONTENT", new UTF8Encoding(false));

        string bk1 = Path.Combine(filesDir, "one.html");
        string bk2 = Path.Combine(filesDir, "two.html");
        File.WriteAllText(bk1, "ORIGINAL_1_16BYT", new UTF8Encoding(false));
        File.WriteAllText(bk2, "ORIGINAL_2_16BYT", new UTF8Encoding(false));
        string sha1 = FtpTransferEngine.ComputeFileSha256Strict(bk1);
        string sha2 = FtpTransferEngine.ComputeFileSha256Strict(bk2);

        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        File.WriteAllText(manifestPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            createdAtUtc = "2026-12-13T00:00:00Z",
            host = conn.Host,
            port = conn.Port,
            user = conn.User,
            encryption = conn.Encryption.ToString(),
            siteLabel = conn.Host,
            remoteBaseDir = "/",
            filesSubdirectory = "files",
            entryCount = 2,
            entries = new[]
            {
                new { remotePath = "/one.html", relativeBackupPath = "files/one.html", originalSize = 16L, remoteModifiedUtc = "", sha256 = sha1, renamedForWindows = false, wasRebackedUpBeforeUpload = false },
                new { remotePath = "/two.html", relativeBackupPath = "files/two.html", originalSize = 16L, remoteModifiedUtc = "", sha256 = sha2, renamedForWindows = false, wasRebackedUpBeforeUpload = false }
            }
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        // Part A: ExecuteSafeUploadCoreAsync persists LocalBackupSnapshotDir & LocalBackupManifestPath into V6 journal
        bool staged = false;
        var uploadOps = new FtpTransferEngine.SafeUploadRemoteOps
        {
            GetInitialOriginalSizeAsync = (_, _) => Task.FromResult(16L),
            UploadTempAsync = (_, _, _) => Task.FromResult(FluentFTP.FtpStatus.Success),
            VerifyUploadedTempSizeAsync = (_, _, _) => Task.FromResult(15L),
            CheckMainExistsAsync = (_, _) => Task.FromResult(staged ? RemoteFileExistence.NotFound : RemoteFileExistence.Exists),
            CheckTempExistsAsync = (_, _) => Task.FromResult(RemoteFileExistence.Exists),
            GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(16L),
            VerifyPublishedMainSizeAsync = (_, _) => Task.FromResult(15L),
            RenameAsync = (src, _, _) => { if (src == "/one.html") staged = true; return Task.CompletedTask; },
            VerifyDirectSwapOutcomeAsync = (_, _, _) => Task.FromResult((false, true)),
            EnsureConnectedAsync = _ => Task.CompletedTask,
            ConfirmOldStagedAsync = (_, _) => Task.FromResult(OldStageConfirmation.ConfirmedStaged),
            DeleteOldAndVerifyGoneAsync = (_, _) => Task.FromResult(false), // leaves OldCleanupPending
            TryRollbackOldAsync = (_, _, _) => Task.FromResult(RollbackOutcome.Restored),
            IsMainConfirmedPresentAsync = _ => Task.FromResult(true),
            TryDeleteTempWithReconnectAsync = _ => Task.FromResult(true),
            BackupStagedOldBeforeFinalSwapAsync = (_, _, _) => Task.CompletedTask,
            VerifyLocalBackupStillIntactBeforeSwap = () => true,
            GetCurrentLocalBackupMetadata = () => (LocalBackupRequirement.Required, bk1, sha1, 16L),
            GetCurrentLocalBackupSnapshotLocation = () => (snapDir, manifestPath)
        };
        await FtpTransferEngine.ExecuteSafeUploadCoreAsync(conn, "sess-v1210-m1", localSrc, "/one.html", 15L, uploadOps, null, _ => { }, CancellationToken.None);

        var persisted1 = UploadRecoveryJournal.LoadForResourceStrict(FtpTransferEngine.BuildResourceKey(conn)).Single(e => e.RemotePath == "/one.html");
        Assert.Equal(snapDir, persisted1.LocalBackupSnapshotDir);
        Assert.Equal(manifestPath, persisted1.LocalBackupManifestPath);

        // Register second pending entry in same snapshot
        var entry2 = new UploadJournalEntry
        {
            Id = "v1210-multi-2",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/two.html",
            OldRemotePath = "/._ftpdx_old_two.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.OldCleanupPending,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = bk2,
            LocalBackupSha256 = sha2,
            LocalBackupSize = 16,
            LocalBackupSnapshotDir = snapDir,
            LocalBackupManifestPath = manifestPath
        };
        UploadRecoveryJournal.RegisterNewStrict(entry2);

        // Delete both PC backups & recover both sequentially into the same manifest.json!
        File.Delete(bk1);
        File.Delete(bk2);

        var r1 = await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(new FakeStagedBackupClient("ORIGINAL_1_16BYT"), conn, persisted1, _ => { }, CancellationToken.None);
        var r2 = await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(new FakeStagedBackupClient("ORIGINAL_2_16BYT"), conn, entry2, _ => { }, CancellationToken.None);
        Assert.Equal(LocalBackupRecoveryStatus.MatchedOriginal, r1.Status);
        Assert.Equal(LocalBackupRecoveryStatus.MatchedOriginal, r2.Status);

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        Assert.Equal(2, doc.RootElement.GetProperty("entryCount").GetInt32());
        var entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
        var eOne = entries.Single(e => e.GetProperty("remotePath").GetString() == "/one.html");
        var eTwo = entries.Single(e => e.GetProperty("remotePath").GetString() == "/two.html");
        Assert.StartsWith("files/one.html.recovered_", eOne.GetProperty("relativeBackupPath").GetString()!);
        Assert.StartsWith("files/two.html.recovered_", eTwo.GetProperty("relativeBackupPath").GetString()!);
        Assert.Equal(sha1, eOne.GetProperty("sha256").GetString());
        Assert.Equal(sha2, eTwo.GetProperty("sha256").GetString());
    }

    [Fact]
    public async Task AutoRecovery_ConcurrentManifestUpdates_SameSnapshotMultipleEntries_PreservesEveryEntryWithoutLostUpdates()
    {
        // P2-01 (v1.2.11):
        // 8 concurrent tasks simultaneously recover 8 distinct files in the SAME backup snapshot!
        // Because UpdateBackupManifestAfterAutoRecoveryStrict serializes read-modify-write-verify via ExecuteWithBackupManifestLock,
        // ALL 8 entries MUST succeed and ALL 8 updated paths & SHA-256 hashes MUST be preserved in manifest.json with ZERO lost updates!
        string snapDir = Path.Combine(_tempRoot, "v1211_p201_concurrent");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        const int count = 8;
        var entries = new List<UploadJournalEntry>();
        var contents = new string[count];
        var shas = new string[count];
        var initialManifestEntries = new List<object>();

        for (int i = 0; i < count; i++)
        {
            contents[i] = $"ORIG_CONTENT_{i:D2}!"; // 16 bytes each
            string bkPath = Path.Combine(filesDir, $"file_{i:D2}.html");
            File.WriteAllText(bkPath, contents[i], new UTF8Encoding(false));
            shas[i] = FtpTransferEngine.ComputeFileSha256Strict(bkPath);
            File.Delete(bkPath);

            initialManifestEntries.Add(new
            {
                remotePath = $"/file_{i:D2}.html",
                relativeBackupPath = $"files/file_{i:D2}.html",
                originalSize = 16L,
                remoteModifiedUtc = "",
                sha256 = shas[i],
                renamedForWindows = false,
                wasRebackedUpBeforeUpload = false
            });

            var entry = new UploadJournalEntry
            {
                Id = $"v1211-conc-{i:D2}",
                ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
                SiteKey = FtpTransferEngine.BuildSiteKey(conn),
                Host = conn.Host,
                Port = conn.Port,
                User = conn.User,
                RemotePath = $"/file_{i:D2}.html",
                OldRemotePath = $"/._ftpdx_old_{i:D2}.ftpdxold",
                OriginalSize = 16,
                ExpectedNewSize = 15,
                State = UploadJournalState.Swapped,
                LocalBackupRequirement = LocalBackupRequirement.Required,
                LocalBackupPath = bkPath,
                LocalBackupSha256 = shas[i],
                LocalBackupSize = 16,
                LocalBackupSnapshotDir = snapDir,
                LocalBackupManifestPath = manifestPath
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);
            entries.Add(entry);
        }

        File.WriteAllText(manifestPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            createdAtUtc = "2026-12-13T00:00:00Z",
            host = conn.Host,
            port = conn.Port,
            user = conn.User,
            encryption = conn.Encryption.ToString(),
            siteLabel = conn.Host,
            remoteBaseDir = "/",
            filesSubdirectory = "files",
            entryCount = count,
            entries = initialManifestEntries
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        // Launch all 8 recoveries concurrently on thread-pool threads!
        using var startGate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, count).Select(i => Task.Run(async () =>
        {
            startGate.Wait();
            var client = new FakeStagedBackupClient(contents[i]);
            return await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(
                client, conn, entries[i], _ => { }, CancellationToken.None);
        })).ToArray();

        startGate.Set();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.Equal(LocalBackupRecoveryStatus.MatchedOriginal, r.Status));

        // Verify manifest.json has ALL 8 entries updated without a single lost update!
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        Assert.Equal(count, doc.RootElement.GetProperty("entryCount").GetInt32());
        var finalEntries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(count, finalEntries.Count);

        for (int i = 0; i < count; i++)
        {
            var e = finalEntries.Single(x => x.GetProperty("remotePath").GetString() == $"/file_{i:D2}.html");
            string rel = e.GetProperty("relativeBackupPath").GetString()!;
            Assert.StartsWith($"files/file_{i:D2}.html.recovered_", rel);
            Assert.Equal(shas[i], e.GetProperty("sha256").GetString());
            Assert.True(e.GetProperty("recoveredByAutoRecovery").GetBoolean());
            string fullRec = Path.Combine(snapDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullRec));
            Assert.Equal(contents[i], File.ReadAllText(fullRec, Encoding.UTF8));
        }
    }

    [Fact]
    public async Task AutoRecovery_CrossProcessManifestLockContention_WaitsForOtherProcessAndFailsClosedOnTimeout()
    {
        // P2-01 (v1.2.11):
        // Simulate a competing FTPDX process holding the cross-process backup manifest lock (BuildBackupManifestLockIdentity):
        // Part A: Competing holder releases lock after 200ms -> recovery waits cleanly, acquires lock, updates manifest, and succeeds!
        // Part B: Competing holder holds lock longer than timeout (150ms) -> recovery fails closed and protects server OldRemotePath!
        string snapDir = Path.Combine(_tempRoot, "v1211_p201_xproc");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        string origA = Path.Combine(filesDir, "a.html");
        string origB = Path.Combine(filesDir, "b.html");
        File.WriteAllText(origA, "ORIGINAL_A_16BYT", new UTF8Encoding(false));
        File.WriteAllText(origB, "ORIGINAL_B_16BYT", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(origA);
        string shaB = FtpTransferEngine.ComputeFileSha256Strict(origB);
        File.Delete(origA);
        File.Delete(origB);

        File.WriteAllText(manifestPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            createdAtUtc = "2026-12-13T00:00:00Z",
            host = conn.Host,
            port = conn.Port,
            user = conn.User,
            encryption = conn.Encryption.ToString(),
            siteLabel = conn.Host,
            remoteBaseDir = "/",
            filesSubdirectory = "files",
            entryCount = 2,
            entries = new[]
            {
                new { remotePath = "/a.html", relativeBackupPath = "files/a.html", originalSize = 16L, remoteModifiedUtc = "", sha256 = shaA, renamedForWindows = false, wasRebackedUpBeforeUpload = false },
                new { remotePath = "/b.html", relativeBackupPath = "files/b.html", originalSize = 16L, remoteModifiedUtc = "", sha256 = shaB, renamedForWindows = false, wasRebackedUpBeforeUpload = false }
            }
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        var (lockName, lockDir) = FtpTransferEngine.BuildBackupManifestLockIdentity(snapDir);

        // Part A: Hold cross-process lock for 200ms on a competing thread, then release -> recovery waits and succeeds!
        var entryA = new UploadJournalEntry
        {
            Id = "v1211-xproc-wait",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/a.html",
            OldRemotePath = "/._ftpdx_old_a.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = origA,
            LocalBackupSha256 = shaA,
            LocalBackupSize = 16,
            LocalBackupSnapshotDir = snapDir,
            LocalBackupManifestPath = manifestPath
        };
        UploadRecoveryJournal.RegisterNewStrict(entryA);

        using var heldA = new ManualResetEventSlim(false);
        var holderA = new Thread(() =>
        {
            using var handle = PlatformServices.CrossProcessLock.TryAcquireHandle(lockName, lockDir, TimeSpan.FromSeconds(5));
            Assert.NotNull(handle);
            heldA.Set();
            Thread.Sleep(200);
        }) { IsBackground = true };
        holderA.Start();
        Assert.True(heldA.Wait(TimeSpan.FromSeconds(3)));

        var resA = await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(
            new FakeStagedBackupClient("ORIGINAL_A_16BYT"), conn, entryA, _ => { }, CancellationToken.None);
        holderA.Join(3000);
        Assert.Equal(LocalBackupRecoveryStatus.MatchedOriginal, resA.Status);

        // Part B: Hold cross-process lock beyond BackupManifestLockTimeoutOverrideForTest (150ms) -> fails closed & protects OldRemotePath!
        var entryB = new UploadJournalEntry
        {
            Id = "v1211-xproc-timeout",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/b.html",
            OldRemotePath = "/._ftpdx_old_b.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = origB,
            LocalBackupSha256 = shaB,
            LocalBackupSize = 16,
            LocalBackupSnapshotDir = snapDir,
            LocalBackupManifestPath = manifestPath
        };
        UploadRecoveryJournal.RegisterNewStrict(entryB);

        using var heldB = new ManualResetEventSlim(false);
        using var releaseB = new ManualResetEventSlim(false);
        var holderB = new Thread(() =>
        {
            using var handle = PlatformServices.CrossProcessLock.TryAcquireHandle(lockName, lockDir, TimeSpan.FromSeconds(5));
            Assert.NotNull(handle);
            heldB.Set();
            releaseB.Wait(TimeSpan.FromSeconds(5));
        }) { IsBackground = true };
        holderB.Start();
        Assert.True(heldB.Wait(TimeSpan.FromSeconds(3)));

        int deleteOldCallsB = 0;
        try
        {
            FtpTransferEngine.BackupManifestLockTimeoutOverrideForTest = TimeSpan.FromMilliseconds(150);
            var recOpsB = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(
                    p == entryB.RemotePath || p == entryB.OldRemotePath
                        ? RemoteFileExistence.Exists
                        : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(15L),
                DeleteFileAsync = (_, _) => { deleteOldCallsB++; return Task.CompletedTask; },
                RenameAsync = (_, _, _) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => { deleteOldCallsB++; return Task.CompletedTask; },
                VerifyLocalBackupIntact = FtpTransferEngine.IsJournalLocalBackupIntact,
                TryRecoverLocalBackupFromOldAsync = (e, tok) =>
                    FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(
                        new FakeStagedBackupClient("ORIGINAL_B_16BYT"), conn, e, _ => { }, tok)
            };

            bool resolvedB = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(entryB, recOpsB, _ => { }, CancellationToken.None);
            Assert.False(resolvedB);
            Assert.Equal(0, deleteOldCallsB); // OldRemotePath MUST remain protected on lock timeout!
            var persistedB = UploadRecoveryJournal.LoadForResourceStrict(entryB.ResourceKey).Single(e => e.Id == entryB.Id);
            Assert.Equal(UploadJournalState.ManualReviewRequired, persistedB.State);
        }
        finally
        {
            FtpTransferEngine.BackupManifestLockTimeoutOverrideForTest = null;
            releaseB.Set();
            holderB.Join(3000);
        }
    }

    [Fact]
    public async Task AutoRecovery_LegacyBackupDeeperThan16Levels_FindsAuthenticSnapshotManifestAndRecoversCleanly()
    {
        // P2-02 (v1.2.11):
        // Create a legacy backup snapshot nested 22 directories deep under {snapDir}/files/d01/d02/.../d22/deep.html
        // (exceeding the old 16-level cap!) WITH a decoy user PWA manifest.json at d22!
        // Legacy journal entry has empty LocalBackupSnapshotDir & LocalBackupManifestPath ->
        // MUST walk all 22+ levels, ignore the user PWA manifest.json, update {snapDir}/manifest.json, and recover cleanly!
        string snapDir = Path.Combine(_tempRoot, "v1211_p202_deep22");
        string deepDir = Path.Combine(snapDir, "files");
        var relParts = new List<string> { "files" };
        for (int d = 1; d <= 22; d++)
        {
            string seg = $"d{d:D2}";
            deepDir = Path.Combine(deepDir, seg);
            relParts.Add(seg);
        }
        Directory.CreateDirectory(deepDir);

        const string decoyPwa = """{"name":"Deep PWA","start_url":"/"}""";
        string decoyPwaPath = Path.Combine(deepDir, "manifest.json");
        File.WriteAllText(decoyPwaPath, decoyPwa, new UTF8Encoding(false));

        string origDeep = Path.Combine(deepDir, "deep.html");
        File.WriteAllText(origDeep, "DEEP_FILE_16BYTE", new UTF8Encoding(false));
        string shaDeep = FtpTransferEngine.ComputeFileSha256Strict(origDeep);
        File.Delete(origDeep);

        string remoteDeepPath = "/" + string.Join("/", relParts.Skip(1)) + "/deep.html";
        string relDeepBackup = string.Join("/", relParts) + "/deep.html";
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        string realManifestPath = Path.Combine(snapDir, "manifest.json");
        File.WriteAllText(realManifestPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            createdAtUtc = "2026-12-13T00:00:00Z",
            host = conn.Host,
            port = conn.Port,
            user = conn.User,
            encryption = conn.Encryption.ToString(),
            siteLabel = conn.Host,
            remoteBaseDir = "/",
            filesSubdirectory = "files",
            entryCount = 1,
            entries = new[]
            {
                new { remotePath = remoteDeepPath, relativeBackupPath = relDeepBackup, originalSize = 16L, remoteModifiedUtc = "", sha256 = shaDeep, renamedForWindows = false, wasRebackedUpBeforeUpload = false }
            }
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        // Legacy entry: LocalBackupSnapshotDir & LocalBackupManifestPath are EMPTY!
        var legacyDeepEntry = new UploadJournalEntry
        {
            Id = "v1211-deep22",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = remoteDeepPath,
            OldRemotePath = "/" + string.Join("/", relParts.Skip(1)) + "/._ftpdx_old_deep.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = origDeep,
            LocalBackupSha256 = shaDeep,
            LocalBackupSize = 16,
            LocalBackupSnapshotDir = "",
            LocalBackupManifestPath = ""
        };
        UploadRecoveryJournal.RegisterNewStrict(legacyDeepEntry);

        var res = await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(
            new FakeStagedBackupClient("DEEP_FILE_16BYTE"), conn, legacyDeepEntry, _ => { }, CancellationToken.None);

        Assert.Equal(LocalBackupRecoveryStatus.MatchedOriginal, res.Status);
        Assert.Equal(Path.GetFullPath(snapDir), Path.GetFullPath(legacyDeepEntry.LocalBackupSnapshotDir));
        Assert.Equal(Path.GetFullPath(realManifestPath), Path.GetFullPath(legacyDeepEntry.LocalBackupManifestPath));
        Assert.Equal(decoyPwa, File.ReadAllText(decoyPwaPath, Encoding.UTF8)); // Decoy PWA manifest untouched!

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(realManifestPath, Encoding.UTF8));
        var updatedEntry = doc.RootElement.GetProperty("entries").EnumerateArray().Single();
        Assert.StartsWith(relDeepBackup + ".recovered_", updatedEntry.GetProperty("relativeBackupPath").GetString()!);
        Assert.Equal(shaDeep, updatedEntry.GetProperty("sha256").GetString());
    }

    [Fact]
    public async Task AutoRecovery_LegacyBackupWithoutAuthenticSnapshotManifest_FailsClosedAndProtectsServerOldWithoutGuessing()
    {
        // P2-02 (v1.2.11):
        // When a legacy journal entry has NO LocalBackupSnapshotDir/LocalBackupManifestPath AND no authentic FTPDX manifest.json
        // exists in any ancestor directory, auto-recovery MUST fail closed WITHOUT guessing/creating a stray manifest.json,
        // keeping server OldRemotePath protected under ManualReviewRequired!
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        foreach (bool includeFilesFolder in new[] { true, false })
        {
            string orphanRoot = Path.Combine(_tempRoot, $"v1211_p202_orphan_{(includeFilesFolder ? "files" : "flat")}");
            string orphanDir = includeFilesFolder ? Path.Combine(orphanRoot, "files", "site") : orphanRoot;
            Directory.CreateDirectory(orphanDir);

            string origFile = Path.Combine(orphanDir, "orphan.html");
            File.WriteAllText(origFile, "ORPHAN_A_16BYTES", new UTF8Encoding(false));
            string sha = FtpTransferEngine.ComputeFileSha256Strict(origFile);
            File.Delete(origFile);

            var entry = new UploadJournalEntry
            {
                Id = $"v1211-orphan-{includeFilesFolder}",
                ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
                SiteKey = FtpTransferEngine.BuildSiteKey(conn),
                Host = conn.Host,
                Port = conn.Port,
                User = conn.User,
                RemotePath = $"/orphan_{includeFilesFolder}.html",
                OldRemotePath = $"/._ftpdx_old_orphan_{includeFilesFolder}.ftpdxold",
                OriginalSize = 16,
                ExpectedNewSize = 15,
                State = UploadJournalState.Swapped,
                LocalBackupRequirement = LocalBackupRequirement.Required,
                LocalBackupPath = origFile,
                LocalBackupSha256 = sha,
                LocalBackupSize = 16,
                LocalBackupSnapshotDir = "",
                LocalBackupManifestPath = ""
            };
            UploadRecoveryJournal.RegisterNewStrict(entry);

            int deleteOldCalls = 0;
            var recOps = new FtpTransferEngine.AutoRecoveryRemoteOps
            {
                CheckExistsThreeStateAsync = (p, _, _) => Task.FromResult(
                    p == entry.RemotePath || p == entry.OldRemotePath
                        ? RemoteFileExistence.Exists
                        : RemoteFileExistence.NotFound),
                GetVerifiedRemoteSizeAsync = (_, _) => Task.FromResult(15L),
                DeleteFileAsync = (_, _) => { deleteOldCalls++; return Task.CompletedTask; },
                RenameAsync = (_, _, _) => Task.CompletedTask,
                EnsureRemoteFileDeletedStrictAsync = (_, _, _, _) => { deleteOldCalls++; return Task.CompletedTask; },
                VerifyLocalBackupIntact = FtpTransferEngine.IsJournalLocalBackupIntact,
                TryRecoverLocalBackupFromOldAsync = (e, tok) =>
                    FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(
                        new FakeStagedBackupClient("ORPHAN_A_16BYTES"), conn, e, _ => { }, tok)
            };

            bool resolved = await FtpTransferEngine.RecoverSinglePendingUploadCoreAsync(entry, recOps, _ => { }, CancellationToken.None);
            Assert.False(resolved);
            Assert.Equal(0, deleteOldCalls); // Server OldRemotePath MUST remain protected!
            Assert.False(File.Exists(Path.Combine(orphanRoot, "manifest.json"))); // NO stray guessed manifest created!
            Assert.False(File.Exists(Path.Combine(orphanDir, "manifest.json")));
            var persisted = UploadRecoveryJournal.LoadForResourceStrict(entry.ResourceKey).Single(e => e.Id == entry.Id);
            Assert.Equal(UploadJournalState.ManualReviewRequired, persisted.State);
        }
    }

    [Fact]
    public async Task BackupManifest_ConcurrentNormalWriteAndAutoRecovery_PreservesBothUpdatesWithoutLostUpdates()
    {
        // P2-01 (v1.2.12):
        // Part A (Stale in-memory snapshots vs concurrent auto-recovery on disk):
        //   Batch has /a.html and /b.html. Auto-recovery recovers /a.html on disk (recoveredByAutoRecovery=true).
        //   Normal upload then commits pendingCommitEntry=/b.html while its in-memory snapshots["/a.html"] still points to old files/a.html ->
        //   WriteBackupManifestStrict MUST merge with latest disk manifest and preserve /a.html's recovered path while updating /b.html!
        // Part B (8-way mixed concurrent execution: 4 normal WriteBackupManifestStrict + 4 auto-recovery TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync):
        //   ALL 8 updates MUST appear in final manifest.json with ZERO lost updates!
        string snapDir = Path.Combine(_tempRoot, "v1212_p201_mixed");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var syncRoot = new object();

        var snapshots = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        string origA = Path.Combine(filesDir, "a.html");
        string origB = Path.Combine(filesDir, "b.html");
        File.WriteAllText(origA, "ORIG_A_16_BYTES!", new UTF8Encoding(false));
        File.WriteAllText(origB, "ORIG_B_16_BYTES!", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(origA);
        string shaB = FtpTransferEngine.ComputeFileSha256Strict(origB);

        snapshots["/a.html"] = new BackupFileSnapshot("/a.html", true, 16, DateTime.UtcNow, origA, "files/a.html", shaA, false);
        snapshots["/b.html"] = new BackupFileSnapshot("/b.html", true, 16, DateTime.UtcNow, origB, "files/b.html", shaB, false);
        FtpTransferEngine.WriteBackupManifestStrict(snapDir, conn, conn.Host, "/", snapshots, syncRoot);

        // Simulate /a.html deleted & recovered by auto-recovery on disk (while in-memory snapshots["/a.html"] is stale!)
        File.Delete(origA);
        var entryA = new UploadJournalEntry
        {
            Id = "v1212-mixed-a",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/a.html",
            OldRemotePath = "/._ftpdx_old_a.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = origA,
            LocalBackupSha256 = shaA,
            LocalBackupSize = 16,
            LocalBackupSnapshotDir = snapDir,
            LocalBackupManifestPath = manifestPath
        };
        UploadRecoveryJournal.RegisterNewStrict(entryA);
        var recA = await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(
            new FakeStagedBackupClient("ORIG_A_16_BYTES!"), conn, entryA, _ => { }, CancellationToken.None);
        Assert.Equal(LocalBackupRecoveryStatus.MatchedOriginal, recA.Status);

        // Now normal upload re-backs up /b.html with a new file & commits via WriteBackupManifestStrict!
        string rebackupB = Path.Combine(filesDir, "b.html.before_overwrite_120000_000");
        File.WriteAllText(rebackupB, "REBACKUP_B_16BYT", new UTF8Encoding(false));
        string shaB2 = FtpTransferEngine.ComputeFileSha256Strict(rebackupB);
        var newSnapB = new BackupFileSnapshot("/b.html", true, 16, DateTime.UtcNow, rebackupB, "files/b.html.before_overwrite_120000_000", shaB2, true, WasRebackedUpBeforeUpload: true);
        FtpTransferEngine.WriteBackupManifestStrict(snapDir, conn, conn.Host, "/", snapshots, syncRoot, pendingCommitEntry: newSnapB);

        using (var docPartA = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8)))
        {
            var arr = docPartA.RootElement.GetProperty("entries").EnumerateArray().ToList();
            Assert.Equal(2, arr.Count);
            var jsonA = arr.Single(x => x.GetProperty("remotePath").GetString() == "/a.html");
            var jsonB = arr.Single(x => x.GetProperty("remotePath").GetString() == "/b.html");
            // /a.html's auto-recovered path MUST NOT be rolled back to stale files/a.html!
            Assert.StartsWith("files/a.html.recovered_", jsonA.GetProperty("relativeBackupPath").GetString()!);
            Assert.True(jsonA.GetProperty("recoveredByAutoRecovery").GetBoolean());
            Assert.Equal("files/b.html.before_overwrite_120000_000", jsonB.GetProperty("relativeBackupPath").GetString());
            Assert.Equal(shaB2, jsonB.GetProperty("sha256").GetString());
        }

        // Part B: 4 normal writes + 4 auto-recoveries executing simultaneously on the SAME manifest.json!
        var normalSnaps = new BackupFileSnapshot[4];
        var recEntries = new UploadJournalEntry[4];
        var recContents = new string[4];
        var recShas = new string[4];
        for (int i = 0; i < 4; i++)
        {
            string nf = Path.Combine(filesDir, $"norm_{i}.html.before_overwrite_120001_00{i}");
            File.WriteAllText(nf, $"NORMAL_DATA_{i:D2}!!", new UTF8Encoding(false));
            string nsha = FtpTransferEngine.ComputeFileSha256Strict(nf);
            normalSnaps[i] = new BackupFileSnapshot($"/norm_{i}.html", true, 16, DateTime.UtcNow, nf, $"files/norm_{i}.html.before_overwrite_120001_00{i}", nsha, true, WasRebackedUpBeforeUpload: true);

            recContents[i] = $"RECOV_DATA_{i:D2}!!!";
            string rf = Path.Combine(filesDir, $"rec_{i}.html");
            File.WriteAllText(rf, recContents[i], new UTF8Encoding(false));
            recShas[i] = FtpTransferEngine.ComputeFileSha256Strict(rf);
            File.Delete(rf);
            recEntries[i] = new UploadJournalEntry
            {
                Id = $"v1212-conc-rec-{i}",
                ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
                SiteKey = FtpTransferEngine.BuildSiteKey(conn),
                Host = conn.Host,
                Port = conn.Port,
                User = conn.User,
                RemotePath = $"/rec_{i}.html",
                OldRemotePath = $"/._ftpdx_old_rec_{i}.ftpdxold",
                OriginalSize = 16,
                ExpectedNewSize = 15,
                State = UploadJournalState.Swapped,
                LocalBackupRequirement = LocalBackupRequirement.Required,
                LocalBackupPath = rf,
                LocalBackupSha256 = recShas[i],
                LocalBackupSize = 16,
                LocalBackupSnapshotDir = snapDir,
                LocalBackupManifestPath = manifestPath
            };
            UploadRecoveryJournal.RegisterNewStrict(recEntries[i]);
        }

        using var gate = new ManualResetEventSlim(false);
        var mixedTasks = new List<Task>();
        for (int i = 0; i < 4; i++)
        {
            int idx = i;
            mixedTasks.Add(Task.Run(() =>
            {
                gate.Wait();
                FtpTransferEngine.WriteBackupManifestStrict(snapDir, conn, conn.Host, "/", snapshots, syncRoot, pendingCommitEntry: normalSnaps[idx]);
            }));
            mixedTasks.Add(Task.Run(async () =>
            {
                gate.Wait();
                var r = await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(
                    new FakeStagedBackupClient(recContents[idx]), conn, recEntries[idx], _ => { }, CancellationToken.None);
                Assert.Equal(LocalBackupRecoveryStatus.MatchedOriginal, r.Status);
            }));
        }

        gate.Set();
        await Task.WhenAll(mixedTasks);

        using var docFinal = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        var finalEntries = docFinal.RootElement.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(10, finalEntries.Count); // /a.html + /b.html + 4 norm + 4 rec!
        Assert.Equal(10, docFinal.RootElement.GetProperty("entryCount").GetInt32());
        for (int i = 0; i < 4; i++)
        {
            var ne = finalEntries.Single(x => x.GetProperty("remotePath").GetString() == $"/norm_{i}.html");
            Assert.Equal(normalSnaps[i].Sha256, ne.GetProperty("sha256").GetString());
            var re = finalEntries.Single(x => x.GetProperty("remotePath").GetString() == $"/rec_{i}.html");
            Assert.StartsWith($"files/rec_{i}.html.recovered_", re.GetProperty("relativeBackupPath").GetString()!);
            Assert.Equal(recShas[i], re.GetProperty("sha256").GetString());
        }
    }

    private sealed class TwoProcessManifestChildSpec
    {
        public string Mode { get; set; } = ""; // "normal" or "recovery"
        public string SnapshotDir { get; set; } = "";
        public string ManifestPath { get; set; } = "";
        public string SharedJournalDir { get; set; } = "";
        public string ReadyFile { get; set; } = "";
        public string StartGateFile { get; set; } = "";
        public string ResultFile { get; set; } = "";
        public int Count { get; set; } = 4;
    }

    [Fact]
    public async Task BackupManifest_IndependentChildProcessWorker_ExecutesWhenConfigured()
    {
        // Dual-purpose [Fact]:
        // 1) In normal test runs (FTPDX_V1212_CHILD_SPEC unset): validates deterministic lock identity naming.
        // 2) When spawned as an independent OS child process by BackupManifest_TwoIndependentOsProcesses_ConcurrentNormalAndRecoveryUpdates_PreserveAllEntries:
        //    executes real normal or auto-recovery manifest updates in its own OS process!
        string? specPath = Environment.GetEnvironmentVariable("FTPDX_V1212_CHILD_SPEC");
        if (string.IsNullOrWhiteSpace(specPath))
        {
            string snap = Path.Combine(_tempRoot, "lock_id_sanity");
            var (name1, dir1) = FtpTransferEngine.BuildBackupManifestLockIdentity(snap);
            var (name2, dir2) = FtpTransferEngine.BuildBackupManifestLockIdentity(snap + Path.DirectorySeparatorChar);
            Assert.Equal(name1, name2);
            Assert.Equal(dir1, dir2);
            Assert.StartsWith("Local\\FTPDX.BackupManifest.", name1);
            return;
        }

        var spec = System.Text.Json.JsonSerializer.Deserialize<TwoProcessManifestChildSpec>(File.ReadAllText(specPath, Encoding.UTF8))!;
        UploadRecoveryJournal.JournalDirectoryOverride = spec.SharedJournalDir;
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        string filesDir = Path.Combine(spec.SnapshotDir, "files");

        // Signal readiness and wait for parent start gate so both OS processes collide simultaneously!
        File.WriteAllText(spec.ReadyFile, Environment.ProcessId.ToString(), new UTF8Encoding(false));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(spec.StartGateFile) && sw.Elapsed < TimeSpan.FromSeconds(20))
        {
            await Task.Delay(15);
        }

        if (spec.Mode == "normal")
        {
            var snapshots = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
            var syncRoot = new object();
            for (int i = 0; i < spec.Count; i++)
            {
                string f = Path.Combine(filesDir, $"p1_norm_{i}.html");
                File.WriteAllText(f, $"P1_NORM_DATA_{i:D2}!", new UTF8Encoding(false));
                string sha = FtpTransferEngine.ComputeFileSha256Strict(f);
                var snap = new BackupFileSnapshot($"/p1_norm_{i}.html", true, 16, DateTime.UtcNow, f, $"files/p1_norm_{i}.html", sha, false);
                FtpTransferEngine.WriteBackupManifestStrict(spec.SnapshotDir, conn, conn.Host, "/", snapshots, syncRoot, pendingCommitEntry: snap);
            }
        }
        else if (spec.Mode == "recovery")
        {
            for (int i = 0; i < spec.Count; i++)
            {
                string content = $"P2_RECV_DATA_{i:D2}!";
                string origPath = Path.Combine(filesDir, $"p2_rec_{i}.html");
                string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
                var entry = new UploadJournalEntry
                {
                    Id = $"v1212-xproc-rec-{i}",
                    ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
                    SiteKey = FtpTransferEngine.BuildSiteKey(conn),
                    Host = conn.Host,
                    Port = conn.Port,
                    User = conn.User,
                    RemotePath = $"/p2_rec_{i}.html",
                    OldRemotePath = $"/._ftpdx_old_p2_{i}.ftpdxold",
                    OriginalSize = 16,
                    ExpectedNewSize = 15,
                    State = UploadJournalState.Swapped,
                    LocalBackupRequirement = LocalBackupRequirement.Required,
                    LocalBackupPath = origPath,
                    LocalBackupSha256 = sha,
                    LocalBackupSize = 16,
                    LocalBackupSnapshotDir = spec.SnapshotDir,
                    LocalBackupManifestPath = spec.ManifestPath
                };
                UploadRecoveryJournal.RegisterNewStrict(entry);
                var res = await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(
                    new FakeStagedBackupClient(content), conn, entry, _ => { }, CancellationToken.None);
                Assert.Equal(LocalBackupRecoveryStatus.MatchedOriginal, res.Status);
            }
        }
        else
        {
            Assert.Fail($"Unknown child worker mode: {spec.Mode}");
        }

        File.WriteAllText(spec.ResultFile, Environment.ProcessId.ToString(), new UTF8Encoding(false));
    }

    private static string ResolveDotnetExecutableForChildProcessTest()
    {
        string? hostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(hostPath) && File.Exists(hostPath)) return hostPath;

        string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            string cand = Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(cand)) return cand;
        }

        string? curProc = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(curProc) &&
            Path.GetFileNameWithoutExtension(curProc).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(curProc))
        {
            return curProc;
        }

        return OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
    }

    [Fact]
    public async Task BackupManifest_TwoIndependentOsProcesses_ConcurrentNormalAndRecoveryUpdates_PreserveAllEntries()
    {
        // P2-01 & Section 6 (v1.2.12):
        // True 2-process cross-process integration test!
        // Spawns TWO genuinely independent OS processes (verified by distinct PIDs) via `dotnet vstest`:
        // - Child Process 1 performs 4 normal WriteBackupManifestStrict updates
        // - Child Process 2 performs 4 auto-recovery TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync updates
        // Both target the EXACT SAME manifest.json simultaneously and MUST preserve all 8 entries with zero lost updates!
        string snapDir = Path.Combine(_tempRoot, "v1212_two_proc_snap");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        string sharedJournalDir = Path.Combine(_tempRoot, "v1212_two_proc_journal");
        Directory.CreateDirectory(sharedJournalDir);

        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        File.WriteAllText(manifestPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            createdAtUtc = "2026-12-13T00:00:00Z",
            host = conn.Host,
            port = conn.Port,
            user = conn.User,
            encryption = conn.Encryption.ToString(),
            siteLabel = conn.Host,
            remoteBaseDir = "/",
            filesSubdirectory = "files",
            entryCount = 0,
            entries = Array.Empty<object>()
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        string gateFile = Path.Combine(_tempRoot, "start.gate");
        string ready1 = Path.Combine(_tempRoot, "p1.ready");
        string ready2 = Path.Combine(_tempRoot, "p2.ready");
        string res1 = Path.Combine(_tempRoot, "p1.pid");
        string res2 = Path.Combine(_tempRoot, "p2.pid");
        string spec1Path = Path.Combine(_tempRoot, "spec1.json");
        string spec2Path = Path.Combine(_tempRoot, "spec2.json");

        File.WriteAllText(spec1Path, System.Text.Json.JsonSerializer.Serialize(new TwoProcessManifestChildSpec
        {
            Mode = "normal", SnapshotDir = snapDir, ManifestPath = manifestPath, SharedJournalDir = sharedJournalDir,
            ReadyFile = ready1, StartGateFile = gateFile, ResultFile = res1, Count = 4
        }), new UTF8Encoding(false));
        File.WriteAllText(spec2Path, System.Text.Json.JsonSerializer.Serialize(new TwoProcessManifestChildSpec
        {
            Mode = "recovery", SnapshotDir = snapDir, ManifestPath = manifestPath, SharedJournalDir = sharedJournalDir,
            ReadyFile = ready2, StartGateFile = gateFile, ResultFile = res2, Count = 4
        }), new UTF8Encoding(false));

        string dotnetExe = ResolveDotnetExecutableForChildProcessTest();
        string testDll = typeof(PlatformServicesTests).Assembly.Location;
        Assert.True(File.Exists(testDll), $"Test assembly not found: {testDll}");

        System.Diagnostics.Process StartChild(string specFile, string resultsDir)
        {
            Directory.CreateDirectory(resultsDir);
            var psi = new System.Diagnostics.ProcessStartInfo(dotnetExe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("vstest");
            psi.ArgumentList.Add(testDll);
            psi.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName~BackupManifest_IndependentChildProcessWorker_ExecutesWhenConfigured");
            psi.ArgumentList.Add("--logger:console;verbosity=minimal");
            psi.ArgumentList.Add($"--ResultsDirectory:{resultsDir}");
            psi.Environment["FTPDX_V1212_CHILD_SPEC"] = specFile;
            return System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("Failed to start child dotnet vstest process.");
        }

        using var p1 = StartChild(spec1Path, Path.Combine(_tempRoot, "vstest_res_1"));
        using var p2 = StartChild(spec2Path, Path.Combine(_tempRoot, "vstest_res_2"));

        var out1Task = p1.StandardOutput.ReadToEndAsync();
        var err1Task = p1.StandardError.ReadToEndAsync();
        var out2Task = p2.StandardOutput.ReadToEndAsync();
        var err2Task = p2.StandardError.ReadToEndAsync();

        var waitReady = System.Diagnostics.Stopwatch.StartNew();
        while ((!File.Exists(ready1) || !File.Exists(ready2)) && waitReady.Elapsed < TimeSpan.FromSeconds(45))
        {
            if (p1.HasExited && p1.ExitCode != 0) break;
            if (p2.HasExited && p2.ExitCode != 0) break;
            await Task.Delay(30);
        }

        // Release both independent OS processes simultaneously!
        File.WriteAllText(gateFile, "GO", new UTF8Encoding(false));

        bool exited1 = p1.WaitForExit(60_000);
        bool exited2 = p2.WaitForExit(60_000);
        string o1 = await out1Task;
        string e1 = await err1Task;
        string o2 = await out2Task;
        string e2 = await err2Task;

        Assert.True(exited1, $"Child process 1 timed out. stdout={o1}\nstderr={e1}");
        Assert.True(exited2, $"Child process 2 timed out. stdout={o2}\nstderr={e2}");
        Assert.True(p1.ExitCode == 0, $"Child process 1 failed (exit={p1.ExitCode}). stdout={o1}\nstderr={e1}");
        Assert.True(p2.ExitCode == 0, $"Child process 2 failed (exit={p2.ExitCode}). stdout={o2}\nstderr={e2}");

        Assert.True(File.Exists(res1));
        Assert.True(File.Exists(res2));
        int pid1 = int.Parse(File.ReadAllText(res1, Encoding.UTF8).Trim());
        int pid2 = int.Parse(File.ReadAllText(res2, Encoding.UTF8).Trim());
        Assert.NotEqual(Environment.ProcessId, pid1);
        Assert.NotEqual(Environment.ProcessId, pid2);
        Assert.NotEqual(pid1, pid2);

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        Assert.Equal(8, doc.RootElement.GetProperty("entryCount").GetInt32());
        var entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(8, entries.Count);
        for (int i = 0; i < 4; i++)
        {
            Assert.Contains(entries, x => x.GetProperty("remotePath").GetString() == $"/p1_norm_{i}.html");
            var recEntry = entries.Single(x => x.GetProperty("remotePath").GetString() == $"/p2_rec_{i}.html");
            Assert.True(recEntry.GetProperty("recoveredByAutoRecovery").GetBoolean());
            Assert.StartsWith($"files/p2_rec_{i}.html.recovered_", recEntry.GetProperty("relativeBackupPath").GetString()!);
        }
    }

    [Fact]
    public async Task AutoRecovery_LongAsciiFileName_RecoversWithinFilesystemLimitsAndUpdatesManifest()
    {
        // P2-02 (v1.2.12):
        // 240-byte ASCII filename (235 'a' + ".html") + ".recovered_yyyyMMdd_HHmmss_fff" (30 bytes) = 270 bytes (> 255 NAME_MAX!)
        // TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync MUST bound the recovered filename <= 240 chars & <= 240 UTF-8 bytes,
        // save it cleanly on disk, and update manifest.json!
        string snapDir = Path.Combine(_tempRoot, "v1212_p202_ascii");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        string longAsciiName = new string('a', 235) + ".html"; // 240 ASCII bytes
        Assert.Equal(240, Encoding.UTF8.GetByteCount(longAsciiName));
        string origPath = Path.Combine(filesDir, longAsciiName);
        File.WriteAllText(origPath, "LONG_ASCII_16BYT", new UTF8Encoding(false));
        string sha = FtpTransferEngine.ComputeFileSha256Strict(origPath);
        File.Delete(origPath);

        string remotePath = "/" + longAsciiName;
        File.WriteAllText(manifestPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            createdAtUtc = "2026-12-13T00:00:00Z",
            host = conn.Host,
            port = conn.Port,
            user = conn.User,
            encryption = conn.Encryption.ToString(),
            siteLabel = conn.Host,
            remoteBaseDir = "/",
            filesSubdirectory = "files",
            entryCount = 1,
            entries = new[]
            {
                new { remotePath = remotePath, relativeBackupPath = $"files/{longAsciiName}", originalSize = 16L, remoteModifiedUtc = "", sha256 = sha, renamedForWindows = false, wasRebackedUpBeforeUpload = false }
            }
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        var entry = new UploadJournalEntry
        {
            Id = "v1212-long-ascii",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = remotePath,
            OldRemotePath = "/._ftpdx_old_la.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = origPath,
            LocalBackupSha256 = sha,
            LocalBackupSize = 16,
            LocalBackupSnapshotDir = snapDir,
            LocalBackupManifestPath = manifestPath
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);

        var res = await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(
            new FakeStagedBackupClient("LONG_ASCII_16BYT"), conn, entry, _ => { }, CancellationToken.None);

        Assert.Equal(LocalBackupRecoveryStatus.MatchedOriginal, res.Status);
        string recoveredFileName = Path.GetFileName(res.PreservedLocalPath);
        Assert.True(recoveredFileName.Length <= 240, $"Recovered ASCII name too long: {recoveredFileName.Length} chars");
        Assert.True(Encoding.UTF8.GetByteCount(recoveredFileName) <= 240, $"Recovered ASCII UTF-8 bytes too long: {Encoding.UTF8.GetByteCount(recoveredFileName)}");
        Assert.Contains(".recovered_", recoveredFileName);
        Assert.True(File.Exists(res.PreservedLocalPath));
        Assert.Equal("LONG_ASCII_16BYT", File.ReadAllText(res.PreservedLocalPath, Encoding.UTF8));
        Assert.True(FtpTransferEngine.IsJournalLocalBackupIntact(entry));
    }

    [Fact]
    public async Task AutoRecovery_LongJapaneseMultibyteFileName_RecoversWithinUtf8ByteLimitsAndUpdatesManifest()
    {
        // P2-02 (v1.2.12):
        // 78 Japanese kanji/kana (78 * 3 = 234 UTF-8 bytes) + ".html" (5 bytes) = 239 UTF-8 bytes (only 83 UTF-16 chars!).
        // Without UTF-8 byte bounding, appending ".recovered_yyyyMMdd_HHmmss_fff" (30 bytes) produces 269 UTF-8 bytes -> ENAMETOOLONG on Linux/macOS!
        // MUST bound UTF-8 bytes <= 240 AND UTF-16 chars <= 240, recover cleanly, and update manifest.json!
        string snapDir = Path.Combine(_tempRoot, "v1212_p202_jp");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);

        string longJpName = new string('あ', 78) + ".html"; // 83 UTF-16 chars, 239 UTF-8 bytes
        Assert.Equal(239, Encoding.UTF8.GetByteCount(longJpName));
        string origPath = Path.Combine(filesDir, longJpName);
        File.WriteAllText(origPath, "LONG_JAPAN_16BYT", new UTF8Encoding(false));
        string sha = FtpTransferEngine.ComputeFileSha256Strict(origPath);
        File.Delete(origPath);

        string remotePath = "/" + longJpName;
        File.WriteAllText(manifestPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            createdAtUtc = "2026-12-13T00:00:00Z",
            host = conn.Host,
            port = conn.Port,
            user = conn.User,
            encryption = conn.Encryption.ToString(),
            siteLabel = conn.Host,
            remoteBaseDir = "/",
            filesSubdirectory = "files",
            entryCount = 1,
            entries = new[]
            {
                new { remotePath = remotePath, relativeBackupPath = $"files/{longJpName}", originalSize = 16L, remoteModifiedUtc = "", sha256 = sha, renamedForWindows = false, wasRebackedUpBeforeUpload = false }
            }
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        var entry = new UploadJournalEntry
        {
            Id = "v1212-long-jp",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = remotePath,
            OldRemotePath = "/._ftpdx_old_ljp.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = origPath,
            LocalBackupSha256 = sha,
            LocalBackupSize = 16,
            LocalBackupSnapshotDir = snapDir,
            LocalBackupManifestPath = manifestPath
        };
        UploadRecoveryJournal.RegisterNewStrict(entry);

        var res = await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(
            new FakeStagedBackupClient("LONG_JAPAN_16BYT"), conn, entry, _ => { }, CancellationToken.None);

        Assert.Equal(LocalBackupRecoveryStatus.MatchedOriginal, res.Status);
        string recoveredFileName = Path.GetFileName(res.PreservedLocalPath);
        Assert.True(recoveredFileName.Length <= 240);
        Assert.True(Encoding.UTF8.GetByteCount(recoveredFileName) <= 240, $"Recovered JP UTF-8 bytes exceeded 240: {Encoding.UTF8.GetByteCount(recoveredFileName)}");
        Assert.Contains(".recovered_", recoveredFileName);
        Assert.True(File.Exists(res.PreservedLocalPath));
        Assert.Equal("LONG_JAPAN_16BYT", File.ReadAllText(res.PreservedLocalPath, Encoding.UTF8));

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        var updatedEntry = doc.RootElement.GetProperty("entries").EnumerateArray().Single();
        Assert.Equal($"files/{recoveredFileName}", updatedEntry.GetProperty("relativeBackupPath").GetString());
        Assert.Equal(sha, updatedEntry.GetProperty("sha256").GetString());
    }

    [Fact]
    public async Task AutoRecovery_LongAsciiAndJapaneseFileNames_DifferentVersionPreservationRespectsFilesystemLimits()
    {
        // P2-02 (v1.2.12):
        // When server OldRemotePath contains a DIFFERENT SHA-256 for BOTH a 240-byte ASCII name and a 239-byte Japanese name,
        // PreservedDifferentVersion MUST save the alternate version cleanly within <= 240 UTF-8 bytes & <= 240 UTF-16 chars,
        // keep original LocalBackupSha256 untouched, and leave zero .tmp files!
        string snapDir = Path.Combine(_tempRoot, "v1212_p202_diff_long");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        string expectedShaA = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("ORIGINAL_A_16BYT"))).ToLowerInvariant();

        string[] longNames =
        {
            new string('b', 235) + ".html", // 240 ASCII bytes
            new string('漢', 78) + ".html"  // 239 UTF-8 bytes
        };

        foreach (string longName in longNames)
        {
            string origPath = Path.Combine(filesDir, longName);
            var entry = new UploadJournalEntry
            {
                Id = $"v1212-diff-{longName.Length}",
                ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
                SiteKey = FtpTransferEngine.BuildSiteKey(conn),
                Host = conn.Host,
                Port = conn.Port,
                User = conn.User,
                RemotePath = "/" + longName,
                OldRemotePath = $"/._ftpdx_old_dl_{longName.Length}.ftpdxold",
                OriginalSize = 16,
                ExpectedNewSize = 15,
                State = UploadJournalState.Swapped,
                LocalBackupRequirement = LocalBackupRequirement.Required,
                LocalBackupPath = origPath,
                LocalBackupSha256 = expectedShaA,
                LocalBackupSize = 16,
                LocalBackupSnapshotDir = snapDir,
                LocalBackupManifestPath = Path.Combine(snapDir, "manifest.json")
            };

            var res = await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(
                new FakeStagedBackupClient("DIFFERENT_C_16BT"), conn, entry, _ => { }, CancellationToken.None);

            Assert.Equal(LocalBackupRecoveryStatus.PreservedDifferentVersion, res.Status);
            string diffFileName = Path.GetFileName(res.PreservedLocalPath);
            Assert.True(diffFileName.Length <= 240);
            Assert.True(Encoding.UTF8.GetByteCount(diffFileName) <= 240, $"Diff file UTF-8 bytes exceeded 240: {Encoding.UTF8.GetByteCount(diffFileName)}");
            Assert.Contains(".different_version_", diffFileName);
            Assert.True(File.Exists(res.PreservedLocalPath));
            Assert.Equal("DIFFERENT_C_16BT", File.ReadAllText(res.PreservedLocalPath, Encoding.UTF8));
            Assert.Equal(expectedShaA, entry.LocalBackupSha256); // Original expected hash preserved!
        }

        Assert.Empty(Directory.GetFiles(filesDir, ".ftpdx_autorec_bk_*.tmp"));
    }

    [Fact]
    public void SanitizeWindowsSegmentWithHash_LongJapaneseDirectoryNames_RespectsUtf8ByteAndUtf16LimitsAndAvoidsCollisions()
    {
        // P2-01 (v1.2.13):
        // 83 Japanese characters + invalid ':' = 250 UTF-8 bytes. Previously appending "_<8hex>" produced 259 UTF-8 bytes (ENAMETOOLONG on Linux/macOS)!
        // Must now be strictly <= 240 UTF-8 bytes AND <= 240 UTF-16 chars, deterministic, and distinct for two different long names!
        char[] invalidChars = PlatformServices.PathService.GetPortableInvalidFileNameChars();
        string rawDirA = new string('あ', 82) + ":A"; // 248 UTF-8 bytes with invalid ':'
        string rawDirB = new string('あ', 82) + ":B"; // 248 UTF-8 bytes with invalid ':'
        string rawDirNoInvalid = new string('漢', 84); // 252 UTF-8 bytes without invalid chars (exceeds 240 UTF-8 byte limit!)

        string sanA = FtpTransferEngine.SanitizeWindowsSegmentWithHash(rawDirA, invalidChars, preserveExtension: false);
        string sanA2 = FtpTransferEngine.SanitizeWindowsSegmentWithHash(rawDirA, invalidChars, preserveExtension: false);
        string sanB = FtpTransferEngine.SanitizeWindowsSegmentWithHash(rawDirB, invalidChars, preserveExtension: false);
        string sanNoInv = FtpTransferEngine.SanitizeWindowsSegmentWithHash(rawDirNoInvalid, invalidChars, preserveExtension: false);

        Assert.Equal(sanA, sanA2);
        Assert.NotEqual(sanA, sanB);
        foreach (string s in new[] { sanA, sanB, sanNoInv })
        {
            Assert.True(s.Length <= 240, $"Sanitized dir exceeded 240 chars: {s.Length}");
            Assert.True(Encoding.UTF8.GetByteCount(s) <= 240, $"Sanitized dir exceeded 240 UTF-8 bytes: {Encoding.UTF8.GetByteCount(s)}");
            Assert.DoesNotContain(':', s);
        }

        // Verify actual filesystem directory creation succeeds on current OS!
        string testParent = Path.Combine(_tempRoot, "v1213_p201_dirs");
        Directory.CreateDirectory(testParent);
        foreach (string s in new[] { sanA, sanB, sanNoInv })
        {
            string full = Path.Combine(testParent, s);
            Directory.CreateDirectory(full);
            Assert.True(Directory.Exists(full));
        }
    }

    [Fact]
    public void BuildSafeLocalPath_DownloadIntoLongJapaneseDirectoryWithInvalidChar_CreatesDirectoryAndFileCleanlyOnFilesystem()
    {
        // P2-01 (v1.2.13):
        // Normal download target inside a 250-byte Japanese directory name containing invalid ':'
        // MUST transform safely to <= 240 UTF-8 bytes and actually allow Directory.CreateDirectory + File.WriteAllText!
        string dlRoot = Path.Combine(_tempRoot, "v1213_p201_dl");
        Directory.CreateDirectory(dlRoot);
        string longJpDir = new string('日', 82) + ":folder"; // 253 UTF-8 bytes
        string remotePath = $"/{longJpDir}/report.html";

        string localDest = FtpTransferEngine.BuildSafeLocalPath(dlRoot, remotePath, out bool wasTransformed);
        Assert.True(wasTransformed);

        string parentDir = Path.GetDirectoryName(localDest)!;
        string dirLeaf = Path.GetFileName(parentDir);
        Assert.True(dirLeaf.Length <= 240);
        Assert.True(Encoding.UTF8.GetByteCount(dirLeaf) <= 240, $"Download dir leaf exceeded 240 UTF-8 bytes: {Encoding.UTF8.GetByteCount(dirLeaf)}");

        Directory.CreateDirectory(parentDir);
        File.WriteAllText(localDest, "DOWNLOADED_OK", new UTF8Encoding(false));
        Assert.True(File.Exists(localDest));
        Assert.Equal("DOWNLOADED_OK", File.ReadAllText(localDest, Encoding.UTF8));
    }

    [Fact]
    public void BuildUniqueBackupDestinationPath_PreUploadBackupIntoLongJapaneseDirectory_CreatesDirectoryAndBackupFileCleanly()
    {
        // P2-01 (v1.2.13):
        // Pre-upload backup destination inside a long Japanese directory name (with invalid '?' and 250+ UTF-8 bytes)
        // MUST map through RemoteDirectoryLocalPathMapper within <= 240 UTF-8 bytes and create the backup file cleanly!
        string filesDir = Path.Combine(_tempRoot, "v1213_p201_bk", "files");
        Directory.CreateDirectory(filesDir);
        var dirMapper = new RemoteDirectoryLocalPathMapper(filesDir);
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string longJpDir = new string('本', 82) + "?sub"; // 250 UTF-8 bytes
        string remotePath = $"/{longJpDir}/index.html";

        string bkDest = FtpTransferEngine.BuildUniqueBackupDestinationPath(
            filesDir, remotePath, dirMapper, usedPaths, null, out bool renamedForWindows);
        Assert.True(renamedForWindows);

        string bkParent = Path.GetDirectoryName(bkDest)!;
        string bkDirLeaf = Path.GetFileName(bkParent);
        Assert.True(bkDirLeaf.Length <= 240);
        Assert.True(Encoding.UTF8.GetByteCount(bkDirLeaf) <= 240, $"Backup dir leaf exceeded 240 UTF-8 bytes: {Encoding.UTF8.GetByteCount(bkDirLeaf)}");

        Directory.CreateDirectory(bkParent);
        File.WriteAllText(bkDest, "PRE_BACKUP_16BYT", new UTF8Encoding(false));
        Assert.True(File.Exists(bkDest));
        Assert.Equal("PRE_BACKUP_16BYT", File.ReadAllText(bkDest, Encoding.UTF8));
    }

    [Fact]
    public async Task WriteBackupManifestStrict_SyncsAutoRecoveredDiskEntriesBackIntoInMemorySnapshots()
    {
        // P2-02 (v1.2.13):
        // After auto-recovery recovers "/a.html" to "files/a.html.recovered_..." on disk (while in-memory snapshots["/a.html"] still points to deleted "files/a.html"),
        // calling WriteBackupManifestStrict for "/b.html" MUST sync "/a.html"'s latest recovered path & metadata back into the in-memory `snapshots` dictionary!
        string snapDir = Path.Combine(_tempRoot, "v1213_p202_sync_mem");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var syncRoot = new object();
        var snapshots = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);

        string origA = Path.Combine(filesDir, "a.html");
        string origB = Path.Combine(filesDir, "b.html");
        File.WriteAllText(origA, "ORIG_A_16_BYTES!", new UTF8Encoding(false));
        File.WriteAllText(origB, "ORIG_B_16_BYTES!", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(origA);
        string shaB = FtpTransferEngine.ComputeFileSha256Strict(origB);

        snapshots["/a.html"] = new BackupFileSnapshot("/a.html", true, 16, DateTime.UtcNow, origA, "files/a.html", shaA, false);
        snapshots["/b.html"] = new BackupFileSnapshot("/b.html", true, 16, DateTime.UtcNow, origB, "files/b.html", shaB, false);
        FtpTransferEngine.WriteBackupManifestStrict(snapDir, conn, conn.Host, "/", snapshots, syncRoot);

        // Delete origA and recover via auto-recovery on disk (in-memory snapshots["/a.html"] is now stale!)
        File.Delete(origA);
        var entryA = new UploadJournalEntry
        {
            Id = "v1213-sync-mem-a",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/a.html",
            OldRemotePath = "/._ftpdx_old_sm.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = origA,
            LocalBackupSha256 = shaA,
            LocalBackupSize = 16,
            LocalBackupSnapshotDir = snapDir,
            LocalBackupManifestPath = manifestPath
        };
        UploadRecoveryJournal.RegisterNewStrict(entryA);
        var recA = await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(
            new FakeStagedBackupClient("ORIG_A_16_BYTES!"), conn, entryA, _ => { }, CancellationToken.None);
        Assert.Equal(LocalBackupRecoveryStatus.MatchedOriginal, recA.Status);

        // Commit /b.html re-backup via WriteBackupManifestStrict
        string rebackupB = Path.Combine(filesDir, "b.html.before_overwrite_120000_000");
        File.WriteAllText(rebackupB, "REBACKUP_B_16BYT", new UTF8Encoding(false));
        string shaB2 = FtpTransferEngine.ComputeFileSha256Strict(rebackupB);
        var snapB2 = new BackupFileSnapshot("/b.html", true, 16, DateTime.UtcNow, rebackupB, "files/b.html.before_overwrite_120000_000", shaB2, true, WasRebackedUpBeforeUpload: true);
        FtpTransferEngine.WriteBackupManifestStrict(snapDir, conn, conn.Host, "/", snapshots, syncRoot, pendingCommitEntry: snapB2);

        // In-memory snapshots["/a.html"] MUST now point to the recovered file on disk AND be intact!
        var memA = snapshots["/a.html"];
        Assert.Equal(Path.GetFullPath(recA.PreservedLocalPath), Path.GetFullPath(memA.BackupLocalPath));
        Assert.StartsWith("files/a.html.recovered_", memA.RelativeBackupPath);
        Assert.Equal(shaA, memA.Sha256);
        Assert.True(FtpTransferEngine.IsExistingLocalBackupFileIntact(memA));
        Assert.Equal(Path.GetFullPath(rebackupB), Path.GetFullPath(snapshots["/b.html"].BackupLocalPath));
    }

    [Fact]
    public async Task ReconcileBackupSummaryWithLiveFiles_ReconcilesWithOnDiskAutoRecoveredManifestAndReportsAccurateCountAndBytes()
    {
        // P2-02 (v1.2.13):
        // Even if NO further WriteBackupManifestStrict ran after auto-recovery updated manifest.json on disk,
        // ReconcileBackupSummaryWithLiveFiles MUST read the locked on-disk manifest.json, update stale summary.Snapshots["/a.html"],
        // and accurately report BackedUpCount=2 and TotalBytes=48 (16 + 32)!
        string snapDir = Path.Combine(_tempRoot, "v1213_p202_reconcile");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var syncRoot = new object();
        var snapshots = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);

        string origA = Path.Combine(filesDir, "a.html");
        string origB = Path.Combine(filesDir, "b.html");
        File.WriteAllText(origA, "ORIG_A_16_BYTES!", new UTF8Encoding(false));                 // 16 bytes
        File.WriteAllText(origB, "ORIG_B_32_BYTES_0123456789ABCDEF", new UTF8Encoding(false)); // 32 bytes
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(origA);
        string shaB = FtpTransferEngine.ComputeFileSha256Strict(origB);

        snapshots["/a.html"] = new BackupFileSnapshot("/a.html", true, 16, DateTime.UtcNow, origA, "files/a.html", shaA, false);
        snapshots["/b.html"] = new BackupFileSnapshot("/b.html", true, 32, DateTime.UtcNow, origB, "files/b.html", shaB, false);
        FtpTransferEngine.WriteBackupManifestStrict(snapDir, conn, conn.Host, "/", snapshots, syncRoot);

        // Delete origA and recover via auto-recovery WITHOUT calling WriteBackupManifestStrict afterward!
        File.Delete(origA);
        var entryA = new UploadJournalEntry
        {
            Id = "v1213-reconcile-a",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/a.html",
            OldRemotePath = "/._ftpdx_old_rec_a.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = origA,
            LocalBackupSha256 = shaA,
            LocalBackupSize = 16,
            LocalBackupSnapshotDir = snapDir,
            LocalBackupManifestPath = manifestPath
        };
        UploadRecoveryJournal.RegisterNewStrict(entryA);
        var recA = await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(
            new FakeStagedBackupClient("ORIG_A_16_BYTES!"), conn, entryA, _ => { }, CancellationToken.None);
        Assert.Equal(LocalBackupRecoveryStatus.MatchedOriginal, recA.Status);

        // Pre-condition check: in-memory snapshots["/a.html"] is STILL pointing at deleted origA!
        Assert.False(FtpTransferEngine.IsExistingLocalBackupFileIntact(snapshots["/a.html"]));

        var rawSummary = new UploadBackupSummary(
            Enabled: true,
            SnapshotDirectory: snapDir,
            CheckedCount: 2,
            BackedUpCount: 2,
            NewFileCount: 0,
            FailedCount: 0,
            TotalBytes: 48,
            WasCanceled: false,
            AuthFailed: false,
            AbortedUpload: false,
            AbortReason: null,
            Snapshots: snapshots,
            ManifestPath: manifestPath,
            FilesDirectory: filesDir,
            ManifestSyncRoot: syncRoot);

        var reconciled = FtpTransferEngine.ReconcileBackupSummaryWithLiveFiles(rawSummary);
        Assert.NotNull(reconciled);
        Assert.Equal(2, reconciled!.BackedUpCount);
        Assert.Equal(48L, reconciled.TotalBytes);
        Assert.Equal(manifestPath, reconciled.ManifestPath);
        Assert.Equal(Path.GetFullPath(recA.PreservedLocalPath), Path.GetFullPath(snapshots["/a.html"].BackupLocalPath));
        Assert.True(FtpTransferEngine.IsExistingLocalBackupFileIntact(snapshots["/a.html"]));
    }

    [Fact]
    public async Task ReconcileBackupSummaryWithLiveFilesAsync_ComputesSha256AtMostOncePerFile_AcrossLargeMultiFileBackup()
    {
        // P2-01 (v1.2.14):
        // Create 6 multi-megabyte backup files (6 x 1 MiB = 6 MiB total) present in BOTH manifest.json and in-memory snapshots,
        // plus 1 auto-recovered file whose path changed on disk ->
        // ReconcileBackupSummaryWithLiveFilesAsync MUST compute SHA-256 EXACTLY ONCE per file (never 2x/3x!),
        // emit progress updates, and report accurate BackedUpCount=6 & TotalBytes=6 MiB!
        string snapDir = Path.Combine(_tempRoot, "v1214_p201_single_hash");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var syncRoot = new object();
        var snapshots = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);

        const int fileCount = 6;
        const int fileSize = 1024 * 1024; // 1 MiB each
        var payload = new byte[fileSize];
        for (int i = 0; i < fileCount; i++)
        {
            Array.Fill(payload, (byte)(0x41 + i));
            string fPath = Path.Combine(filesDir, $"large_{i}.bin");
            File.WriteAllBytes(fPath, payload);
            string sha = FtpTransferEngine.ComputeFileSha256Strict(fPath);
            snapshots[$"/large_{i}.bin"] = new BackupFileSnapshot(
                $"/large_{i}.bin", true, fileSize, DateTime.UtcNow, fPath, $"files/large_{i}.bin", sha, false);
        }
        FtpTransferEngine.WriteBackupManifestStrict(snapDir, conn, conn.Host, "/", snapshots, syncRoot);

        // Simulate auto-recovery on /large_0.bin (moves to a new .recovered_* file on disk while in-memory snapshots still points to deleted large_0.bin)
        string oldLarge0 = snapshots["/large_0.bin"].BackupLocalPath;
        string sha0 = snapshots["/large_0.bin"].Sha256;
        string recLarge0 = Path.Combine(filesDir, "large_0.bin.recovered_20261214_010000_000");
        File.Move(oldLarge0, recLarge0);
        var entry0 = new UploadJournalEntry
        {
            Id = "v1214-large-0",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/large_0.bin",
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = oldLarge0,
            LocalBackupSha256 = sha0,
            LocalBackupSize = fileSize,
            LocalBackupSnapshotDir = snapDir,
            LocalBackupManifestPath = manifestPath
        };
        FtpTransferEngine.UpdateBackupManifestAfterAutoRecoveryStrict(oldLarge0, entry0, conn, recLarge0, sha0, fileSize);

        var rawSummary = new UploadBackupSummary(
            Enabled: true, SnapshotDirectory: snapDir, CheckedCount: fileCount, BackedUpCount: fileCount,
            NewFileCount: 0, FailedCount: 0, TotalBytes: (long)fileCount * fileSize,
            WasCanceled: false, AuthFailed: false, AbortedUpload: false, AbortReason: null,
            Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir, ManifestSyncRoot: syncRoot);

        var hashCallsByFile = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var progressEvents = new List<(int Checked, int Intact, int Total, string Path)>();

        var reconciled = await FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(
            rawSummary,
            CancellationToken.None,
            onBackupProgress: (chk, saved, tot, p) => progressEvents.Add((chk, saved, tot, p)),
            computeSha256Override: (fullPath, tok) =>
            {
                hashCallsByFile.AddOrUpdate(fullPath, 1, (_, prev) => prev + 1);
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return FtpTransferEngine.ComputeFileSha256Cancellable(fs, tok);
            });

        Assert.NotNull(reconciled);
        Assert.False(reconciled!.WasCanceled);
        Assert.Equal(fileCount, reconciled.BackedUpCount);
        Assert.Equal((long)fileCount * fileSize, reconciled.TotalBytes);

        // CRITICAL P2-01 assertion: EVERY file hashed EXACTLY ONCE (zero 2x/3x duplicate hashing)!
        Assert.Equal(fileCount, hashCallsByFile.Count);
        Assert.All(hashCallsByFile.Values, calls => Assert.Equal(1, calls));
        Assert.Equal(fileCount, progressEvents.Count);
        Assert.Equal((fileCount, fileCount, fileCount), (progressEvents[^1].Checked, progressEvents[^1].Intact, progressEvents[^1].Total));
        Assert.Equal(Path.GetFullPath(recLarge0), Path.GetFullPath(snapshots["/large_0.bin"].BackupLocalPath));
    }

    private sealed class RecordingSingleThreadSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => ThreadPool.QueueUserWorkItem(_ => d(state));
    }

    [Fact]
    public async Task ReconcileBackupSummaryWithLiveFilesAsync_RunsOffCallerGuiThread_DoesNotBlockCallerThread()
    {
        // P2-01 (v1.2.14):
        // Simulate a GUI thread with a custom SynchronizationContext installed.
        // Calling ReconcileBackupSummaryWithLiveFilesAsync MUST execute file hashing on a background thread
        // (different ManagedThreadId from the caller thread), keeping the GUI thread completely unblocked!
        string snapDir = Path.Combine(_tempRoot, "v1214_p201_off_ui");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var syncRoot = new object();
        var snapshots = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);

        string fPath = Path.Combine(filesDir, "ui_test.html");
        File.WriteAllText(fPath, "UI_RESPONSIVE_16", new UTF8Encoding(false));
        string sha = FtpTransferEngine.ComputeFileSha256Strict(fPath);
        snapshots["/ui_test.html"] = new BackupFileSnapshot("/ui_test.html", true, 16, DateTime.UtcNow, fPath, "files/ui_test.html", sha, false);
        FtpTransferEngine.WriteBackupManifestStrict(snapDir, conn, conn.Host, "/", snapshots, syncRoot);

        var rawSummary = new UploadBackupSummary(
            Enabled: true, SnapshotDirectory: snapDir, CheckedCount: 1, BackedUpCount: 1,
            NewFileCount: 0, FailedCount: 0, TotalBytes: 16,
            WasCanceled: false, AuthFailed: false, AbortedUpload: false, AbortReason: null,
            Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir, ManifestSyncRoot: syncRoot);

        int callerThreadId = Environment.CurrentManagedThreadId;
        int hashWorkerThreadId = -1;
        using var hashEntered = new ManualResetEventSlim(false);
        using var allowFinish = new ManualResetEventSlim(false);

        var prevCtx = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new RecordingSingleThreadSyncContext());
        try
        {
            Task<UploadBackupSummary?> reconcileTask = FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(
                rawSummary,
                CancellationToken.None,
                computeSha256Override: (fullPath, tok) =>
                {
                    hashWorkerThreadId = Environment.CurrentManagedThreadId;
                    hashEntered.Set();
                    Assert.True(allowFinish.Wait(TimeSpan.FromSeconds(5)));
                    using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    return FtpTransferEngine.ComputeFileSha256Cancellable(fs, tok);
                });

            // Caller ("GUI") thread MUST remain free while hashing is paused in background!
            Assert.True(hashEntered.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(reconcileTask.IsCompleted);
            allowFinish.Set();

            var reconciled = await reconcileTask;
            Assert.NotNull(reconciled);
            Assert.Equal(1, reconciled!.BackedUpCount);
            Assert.NotEqual(-1, hashWorkerThreadId);
            Assert.NotEqual(callerThreadId, hashWorkerThreadId);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevCtx);
        }
    }

    [Fact]
    public async Task ReconcileBackupSummaryWithLiveFilesAsync_CancelsPromptlyMidVerification_AndReportsOnlyVerifiedIntactCount()
    {
        // P2-01 (v1.2.14):
        // 5 backup files exist. Cancel the CancellationToken during verification of file #2 ->
        // MUST abort promptly WITHOUT hashing files #3..#5, return WasCanceled=true, and report BackedUpCount=1 (only verified file #1)!
        string snapDir = Path.Combine(_tempRoot, "v1214_p201_cancel");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var syncRoot = new object();
        var snapshots = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);

        for (int i = 0; i < 5; i++)
        {
            string f = Path.Combine(filesDir, $"c_{i}.html");
            File.WriteAllText(f, $"CANCEL_FILE_{i:D2}!!", new UTF8Encoding(false));
            string sha = FtpTransferEngine.ComputeFileSha256Strict(f);
            snapshots[$"/c_{i}.html"] = new BackupFileSnapshot($"/c_{i}.html", true, 16, DateTime.UtcNow, f, $"files/c_{i}.html", sha, false);
        }
        FtpTransferEngine.WriteBackupManifestStrict(snapDir, conn, conn.Host, "/", snapshots, syncRoot);

        var rawSummary = new UploadBackupSummary(
            Enabled: true, SnapshotDirectory: snapDir, CheckedCount: 5, BackedUpCount: 5,
            NewFileCount: 0, FailedCount: 0, TotalBytes: 80,
            WasCanceled: false, AuthFailed: false, AbortedUpload: false, AbortReason: null,
            Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir, ManifestSyncRoot: syncRoot);

        using var cts = new CancellationTokenSource();
        int hashInvocations = 0;
        var logs = new List<string>();

        var reconciled = await FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(
            rawSummary,
            cts.Token,
            log: msg => logs.Add(msg),
            computeSha256Override: (fullPath, tok) =>
            {
                int n = Interlocked.Increment(ref hashInvocations);
                if (n == 2)
                {
                    cts.Cancel();
                    tok.ThrowIfCancellationRequested();
                }
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return FtpTransferEngine.ComputeFileSha256Cancellable(fs, tok);
            });

        Assert.NotNull(reconciled);
        Assert.True(reconciled!.WasCanceled);
        Assert.Equal(2, hashInvocations); // Stopped right at file #2; files #3..#5 NEVER hashed!
        Assert.Equal(1, reconciled.BackedUpCount);
        Assert.Equal(16L, reconciled.TotalBytes);
        Assert.Contains(logs, l => l.Contains("バックアップ最終検証中断"));
    }

    [Fact]
    public async Task ReconcileBackupSummaryWithLiveFilesAsync_ReleasesManifestLockDuringHashingAndReVerifiesConcurrentAutoRecovery()
    {
        // P2-01 (v1.2.14):
        // While ReconcileBackupSummaryWithLiveFilesAsync is hashing file #1 ("/a.html"), a concurrent auto-recovery
        // runs on the SAME snapshot for file #2 ("/b.html") and updates manifest.json!
        // Proves:
        // 1) Cross-process manifest lock is NOT held during SHA-256 hashing -> concurrent auto-recovery succeeds immediately without timeout!
        // 2) Reconcile detects the concurrent manifest.json update, re-checks ONLY the changed entry (/b.html) without re-hashing unchanged /a.html,
        //    and returns BackedUpCount=2 with snapshots["/b.html"] pointing to the newly recovered file!
        string snapDir = Path.Combine(_tempRoot, "v1214_p201_concurrent_rec");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var syncRoot = new object();
        var snapshots = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);

        string origA = Path.Combine(filesDir, "a.html");
        string origB = Path.Combine(filesDir, "b.html");
        File.WriteAllText(origA, "ORIG_A_16_BYTES!", new UTF8Encoding(false));
        File.WriteAllText(origB, "ORIG_B_16_BYTES!", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(origA);
        string shaB = FtpTransferEngine.ComputeFileSha256Strict(origB);

        snapshots["/a.html"] = new BackupFileSnapshot("/a.html", true, 16, DateTime.UtcNow, origA, "files/a.html", shaA, false);
        snapshots["/b.html"] = new BackupFileSnapshot("/b.html", true, 16, DateTime.UtcNow, origB, "files/b.html", shaB, false);
        FtpTransferEngine.WriteBackupManifestStrict(snapDir, conn, conn.Host, "/", snapshots, syncRoot);

        // Delete origB before reconciliation starts (auto-recovery will recover it WHILE /a.html is being hashed!)
        File.Delete(origB);
        var entryB = new UploadJournalEntry
        {
            Id = "v1214-conc-rec-b",
            ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
            SiteKey = FtpTransferEngine.BuildSiteKey(conn),
            Host = conn.Host,
            Port = conn.Port,
            User = conn.User,
            RemotePath = "/b.html",
            OldRemotePath = "/._ftpdx_old_b14.ftpdxold",
            OriginalSize = 16,
            ExpectedNewSize = 15,
            State = UploadJournalState.Swapped,
            LocalBackupRequirement = LocalBackupRequirement.Required,
            LocalBackupPath = origB,
            LocalBackupSha256 = shaB,
            LocalBackupSize = 16,
            LocalBackupSnapshotDir = snapDir,
            LocalBackupManifestPath = manifestPath
        };
        UploadRecoveryJournal.RegisterNewStrict(entryB);

        var rawSummary = new UploadBackupSummary(
            Enabled: true, SnapshotDirectory: snapDir, CheckedCount: 2, BackedUpCount: 2,
            NewFileCount: 0, FailedCount: 0, TotalBytes: 32,
            WasCanceled: false, AuthFailed: false, AbortedUpload: false, AbortReason: null,
            Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir, ManifestSyncRoot: syncRoot);

        int aHashCount = 0;
        int bRecoveredHashCount = 0;
        bool triggeredConcurrentRecovery = false;
        string? recoveredBPath = null;
        var logs = new List<string>();

        var reconciled = await FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(
            rawSummary,
            CancellationToken.None,
            log: msg => logs.Add(msg),
            computeSha256Override: (fullPath, tok) =>
            {
                if (string.Equals(Path.GetFullPath(fullPath), Path.GetFullPath(origA), StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref aHashCount);
                    if (!triggeredConcurrentRecovery)
                    {
                        triggeredConcurrentRecovery = true;
                        // Run real auto-recovery on ANOTHER thread while reconciliation is actively hashing /a.html!
                        // If Reconcile held the cross-process manifest lock, this would deadlock/timeout!
                        var recTask = Task.Run(async () =>
                            await FtpTransferEngine.TryRecoverLocalBackupFromServerOldDuringAutoRecoveryAsync(
                                new FakeStagedBackupClient("ORIG_B_16_BYTES!"), conn, entryB, _ => { }, CancellationToken.None));
                        Assert.True(recTask.Wait(TimeSpan.FromSeconds(5)), "Concurrent auto-recovery was blocked by manifest lock during SHA-256 hashing!");
                        var recRes = recTask.Result;
                        Assert.Equal(LocalBackupRecoveryStatus.MatchedOriginal, recRes.Status);
                        recoveredBPath = recRes.PreservedLocalPath;
                    }
                }
                else
                {
                    Interlocked.Increment(ref bRecoveredHashCount);
                }

                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return FtpTransferEngine.ComputeFileSha256Cancellable(fs, tok);
            });

        Assert.NotNull(reconciled);
        Assert.Equal(2, reconciled!.BackedUpCount);
        Assert.Equal(32L, reconciled.TotalBytes);
        Assert.NotNull(recoveredBPath);
        Assert.Equal(Path.GetFullPath(recoveredBPath!), Path.GetFullPath(snapshots["/b.html"].BackupLocalPath));
        // /a.html MUST STILL have been hashed ONLY ONCE (re-check pass hits cache for unchanged /a.html)!
        Assert.Equal(1, aHashCount);
        Assert.Equal(1, bRecoveredHashCount);
        Assert.Contains(logs, l => l.Contains("並行更新を検知"));
    }

    [Fact]
    public void IsExistingLocalBackupFileIntact_WithCanceledToken_ThrowsOperationCanceledException()
    {
        // P2-01 (v1.2.14): Verify streaming SHA-256 helper & IsExistingLocalBackupFileIntact honor CancellationToken
        string dir = Path.Combine(_tempRoot, "v1214_p201_ct_intact");
        Directory.CreateDirectory(dir);
        string f = Path.Combine(dir, "big.bin");
        byte[] data = new byte[600_000];
        Array.Fill(data, (byte)0x55);
        File.WriteAllBytes(f, data);
        string sha = FtpTransferEngine.ComputeFileSha256Strict(f);

        var snap = new BackupFileSnapshot("/big.bin", true, data.Length, DateTime.UtcNow, f, "files/big.bin", sha, false);
        Assert.True(FtpTransferEngine.IsExistingLocalBackupFileIntact(snap, CancellationToken.None));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => FtpTransferEngine.IsExistingLocalBackupFileIntact(snap, cts.Token));
    }

    [Fact]
    public async Task ReconcileBackupSummaryWithLiveFilesAsync_ContinuousConcurrentManifestUpdatesHitRetryLimit_ReturnsDeferredConcurrentUpdateWithoutCommittingStale()
    {
        // P2-01 (v1.2.15):
        string snapDir = Path.Combine(_tempRoot, "v1215_p201_retry_cap");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var syncRoot = new object();
        var snapshots = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);

        string fA = Path.Combine(filesDir, "a.html");
        File.WriteAllText(fA, "ORIG_A_16_BYTES!", new UTF8Encoding(false));
        string shaA = FtpTransferEngine.ComputeFileSha256Strict(fA);
        snapshots["/a.html"] = new BackupFileSnapshot("/a.html", true, 16, DateTime.UtcNow, fA, "files/a.html", shaA, false);
        FtpTransferEngine.WriteBackupManifestStrict(snapDir, conn, conn.Host, "/", snapshots, syncRoot);

        var rawSummary = new UploadBackupSummary(
            Enabled: true, SnapshotDirectory: snapDir, CheckedCount: 1, BackedUpCount: 1,
            NewFileCount: 0, FailedCount: 0, TotalBytes: 16,
            WasCanceled: false, AuthFailed: false, AbortedUpload: false, AbortReason: null,
            Snapshots: snapshots, ManifestPath: manifestPath, FilesDirectory: filesDir, ManifestSyncRoot: syncRoot);

        int hookPassCount = 0;
        var logs = new List<string>();
        var reconciled = await FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(
            rawSummary,
            CancellationToken.None,
            log: m => logs.Add(m),
            onBeforePostPassManifestCheckForTest: passIdx =>
            {
                hookPassCount++;
                string extraFile = Path.Combine(filesDir, $"conc_{passIdx}.html");
                File.WriteAllText(extraFile, $"CONC_{passIdx:D2}_16_BYTES", new UTF8Encoding(false));
                string extraSha = FtpTransferEngine.ComputeFileSha256Strict(extraFile);
                var entry = new UploadJournalEntry
                {
                    Id = $"v1215-cap-{passIdx}",
                    ResourceKey = FtpTransferEngine.BuildResourceKey(conn),
                    SiteKey = FtpTransferEngine.BuildSiteKey(conn),
                    Host = conn.Host,
                    Port = conn.Port,
                    User = conn.User,
                    RemotePath = $"/conc_{passIdx}.html",
                    LocalBackupRequirement = LocalBackupRequirement.Required,
                    LocalBackupPath = extraFile,
                    LocalBackupSha256 = extraSha,
                    LocalBackupSize = 16,
                    LocalBackupSnapshotDir = snapDir,
                    LocalBackupManifestPath = manifestPath
                };
                FtpTransferEngine.UpdateBackupManifestAfterAutoRecoveryStrict(extraFile, entry, conn, extraFile, extraSha, 16);
            });

        Assert.NotNull(reconciled);
        Assert.Equal(3, hookPassCount);
        Assert.Equal(BackupReconciliationStatus.DeferredConcurrentUpdate, reconciled!.ReconciliationStatus);
        Assert.False(string.IsNullOrWhiteSpace(reconciled.ReconciliationNote));
        Assert.False(reconciled.WasCanceled);
        Assert.Contains(logs, l => l.Contains("並行更新保留"));
        Assert.False(snapshots.ContainsKey("/conc_2.html"));
    }

    [Fact]
    public async Task ReconcileBackupSummaryWithLiveFilesAsync_DistinguishesManifestParseFailureAndLockFailureFromNotFoundAndVerified()
    {
        // P2-01 (v1.2.15):
        // Case 1: manifest.json is corrupt/unparseable JSON -> ReconciliationStatus == ManifestReadFailed (NOT Verified!)
        string snapDir1 = Path.Combine(_tempRoot, "v1215_p201_readfail");
        string filesDir1 = Path.Combine(snapDir1, "files");
        Directory.CreateDirectory(filesDir1);
        string f1 = Path.Combine(filesDir1, "a.html");
        File.WriteAllText(f1, "ORIG_A_16_BYTES!", new UTF8Encoding(false));
        string sha1 = FtpTransferEngine.ComputeFileSha256Strict(f1);
        string manifest1 = Path.Combine(snapDir1, "manifest.json");
        File.WriteAllText(manifest1, "{ NOT_VALID_JSON !!!", new UTF8Encoding(false));

        var snaps1 = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        snaps1["/a.html"] = new BackupFileSnapshot("/a.html", true, 16, DateTime.UtcNow, f1, "files/a.html", sha1, false);
        var sum1 = new UploadBackupSummary(
            true, snapDir1, 1, 1, 0, 0, 16, false, false, false, null, snaps1, manifest1, filesDir1);

        var rec1 = await FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(sum1, CancellationToken.None);
        Assert.NotNull(rec1);
        Assert.Equal(BackupReconciliationStatus.ManifestReadFailed, rec1!.ReconciliationStatus);
        Assert.False(string.IsNullOrWhiteSpace(rec1.ReconciliationNote));
        Assert.Equal(1, rec1.BackedUpCount);

        // Case 2: Manifest cross-process lock is held past timeout -> ReconciliationStatus == LockFailed (NOT NotFound / NOT Verified!)
        string snapDir2 = Path.Combine(_tempRoot, "v1215_p201_lockfail");
        string filesDir2 = Path.Combine(snapDir2, "files");
        Directory.CreateDirectory(filesDir2);
        string f2 = Path.Combine(filesDir2, "b.html");
        File.WriteAllText(f2, "ORIG_B_16_BYTES!", new UTF8Encoding(false));
        string sha2 = FtpTransferEngine.ComputeFileSha256Strict(f2);
        string manifest2 = Path.Combine(snapDir2, "manifest.json");
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var snaps2 = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        snaps2["/b.html"] = new BackupFileSnapshot("/b.html", true, 16, DateTime.UtcNow, f2, "files/b.html", sha2, false);
        FtpTransferEngine.WriteBackupManifestStrict(snapDir2, conn, conn.Host, "/", snaps2, new object());

        var (lockName, lockDir) = FtpTransferEngine.BuildBackupManifestLockIdentity(snapDir2);
        using var held = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var holder = new Thread(() =>
        {
            using var h = PlatformServices.CrossProcessLock.TryAcquireHandle(lockName, lockDir, TimeSpan.FromSeconds(5));
            Assert.NotNull(h);
            held.Set();
            release.Wait(TimeSpan.FromSeconds(5));
        }) { IsBackground = true };
        holder.Start();
        Assert.True(held.Wait(TimeSpan.FromSeconds(3)));

        try
        {
            FtpTransferEngine.BackupManifestLockTimeoutOverrideForTest = TimeSpan.FromMilliseconds(120);
            var sum2 = new UploadBackupSummary(
                true, snapDir2, 1, 1, 0, 0, 16, false, false, false, null, snaps2, manifest2, filesDir2);
            var rec2 = await FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(sum2, CancellationToken.None);
            Assert.NotNull(rec2);
            Assert.Equal(BackupReconciliationStatus.LockFailed, rec2!.ReconciliationStatus);
            Assert.False(string.IsNullOrWhiteSpace(rec2.ReconciliationNote));
        }
        finally
        {
            FtpTransferEngine.BackupManifestLockTimeoutOverrideForTest = null;
            release.Set();
            holder.Join(3000);
        }
    }

    [Fact]
    public async Task ReconcileBackupSummaryWithLiveFilesAsync_CancelsPromptlyWhileWaitingForManifestCrossProcessLock()
    {
        // P2-02 (v1.2.15):
        string snapDir = Path.Combine(_tempRoot, "v1215_p202_lock_cancel");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string f = Path.Combine(filesDir, "a.html");
        File.WriteAllText(f, "ORIG_A_16_BYTES!", new UTF8Encoding(false));
        string sha = FtpTransferEngine.ComputeFileSha256Strict(f);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var snaps = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        snaps["/a.html"] = new BackupFileSnapshot("/a.html", true, 16, DateTime.UtcNow, f, "files/a.html", sha, false);
        FtpTransferEngine.WriteBackupManifestStrict(snapDir, conn, conn.Host, "/", snaps, new object());

        var (lockName, lockDir) = FtpTransferEngine.BuildBackupManifestLockIdentity(snapDir);
        using var held = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var holder = new Thread(() =>
        {
            using var h = PlatformServices.CrossProcessLock.TryAcquireHandle(lockName, lockDir, TimeSpan.FromSeconds(5));
            Assert.NotNull(h);
            held.Set();
            release.Wait(TimeSpan.FromSeconds(5));
        }) { IsBackground = true };
        holder.Start();
        Assert.True(held.Wait(TimeSpan.FromSeconds(3)));

        try
        {
            using var cts = new CancellationTokenSource();
            cts.CancelAfter(150);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var rawSummary = new UploadBackupSummary(
                true, snapDir, 1, 1, 0, 0, 16, false, false, false, null, snaps, manifestPath, filesDir);
            var reconciled = await FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(rawSummary, cts.Token);
            sw.Stop();

            Assert.NotNull(reconciled);
            Assert.Equal(BackupReconciliationStatus.Canceled, reconciled!.ReconciliationStatus);
            Assert.True(reconciled.WasCanceled);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Lock-wait cancel took too long: {sw.Elapsed.TotalMilliseconds:F0} ms");
        }
        finally
        {
            release.Set();
            holder.Join(3000);
        }
    }

    [Fact]
    public async Task ReconcileBackupSummaryWithLiveFilesAsync_CancelRightBeforeFinalCommitAfterAllFilesHashed_ReturnsCanceledNotVerified()
    {
        // P2-02 (v1.2.15):
        string snapDir = Path.Combine(_tempRoot, "v1215_p202_precommit_cancel");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string f = Path.Combine(filesDir, "a.html");
        File.WriteAllText(f, "ORIG_A_16_BYTES!", new UTF8Encoding(false));
        string sha = FtpTransferEngine.ComputeFileSha256Strict(f);
        string manifestPath = Path.Combine(snapDir, "manifest.json");
        var conn = new FtpConnectionInfo("ftp.example.jp", 21, "deploy", "secret", EncryptionOption.PlainFtp);
        var snaps = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        snaps["/a.html"] = new BackupFileSnapshot("/a.html", true, 16, DateTime.UtcNow, f, "files/a.html", sha, false);
        FtpTransferEngine.WriteBackupManifestStrict(snapDir, conn, conn.Host, "/", snaps, new object());

        var rawSummary = new UploadBackupSummary(
            true, snapDir, 1, 1, 0, 0, 16, false, false, false, null, snaps, manifestPath, filesDir);

        using var cts = new CancellationTokenSource();
        var reconciled = await FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(
            rawSummary,
            cts.Token,
            onBeforePostPassManifestCheckForTest: _ => cts.Cancel());

        Assert.NotNull(reconciled);
        Assert.Equal(BackupReconciliationStatus.Canceled, reconciled!.ReconciliationStatus);
        Assert.True(reconciled.WasCanceled);
        Assert.Equal(1, reconciled.BackedUpCount);
    }

    [Fact]
    public void ApplyPostUploadBackupReconciliationResult_PreservesCompletedUploadWhenOnlyPostUploadBackupVerificationIsCanceledOrDeferred()
    {
        // P2-02 (v1.2.15):
        var completedUpload = new TransferResult(
            Completed: 3, Skipped: 0, Failed: 0, WasCanceled: false, AuthFailed: false, Failures: new List<FailedTransferItem>());

        var canceledReconcileSummary = new UploadBackupSummary(
            Enabled: true, SnapshotDirectory: "/tmp/snap", CheckedCount: 3, BackedUpCount: 1, NewFileCount: 0, FailedCount: 0,
            TotalBytes: 16, WasCanceled: true, AuthFailed: false, AbortedUpload: false, AbortReason: null,
            ReconciliationStatus: BackupReconciliationStatus.Canceled,
            ReconciliationNote: "キャンセルにより中断");

        var finalCanceled = FtpTransferEngine.ApplyPostUploadBackupReconciliationResult(completedUpload, canceledReconcileSummary);
        Assert.False(finalCanceled.WasCanceled);
        Assert.Equal(3, finalCanceled.Completed);
        Assert.NotNull(finalCanceled.BackupSummary);
        Assert.Equal(BackupReconciliationStatus.Canceled, finalCanceled.BackupSummary!.ReconciliationStatus);
        Assert.True(finalCanceled.BackupSummary.WasCanceled);

        var canceledUpload = completedUpload with { WasCanceled = true, CanceledCount = 1 };
        var finalBothCanceled = FtpTransferEngine.ApplyPostUploadBackupReconciliationResult(canceledUpload, canceledReconcileSummary);
        Assert.True(finalBothCanceled.WasCanceled);
        Assert.Equal(BackupReconciliationStatus.Canceled, finalBothCanceled.BackupSummary!.ReconciliationStatus);
    }

    [Fact]
    public async Task DirectoryDiffEngine_ClassifiesAllSevenStatesAccuratelyIncludingTimeToleranceAndMissingMetadata()
    {
        DateTime baseUtc = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
        var local = new List<DiffEntryInput>
        {
            new("only_local.txt", "/l/only_local.txt", false, false, 100, baseUtc, true),
            new("size_diff.bin", "/l/size_diff.bin", false, false, 250, baseUtc, true),
            new("time_diff.txt", "/l/time_diff.txt", false, false, 100, baseUtc.AddSeconds(15), true),
            new("match_tol.txt", "/l/match_tol.txt", false, false, 100, baseUtc.AddSeconds(1), true),
            new("type_clash", "/l/type_clash", true, false, 0, baseUtc, true),
            new("no_timestamp.dat", "/l/no_timestamp.dat", false, false, 100, baseUtc, true),
            new("link_item", "/l/link_item", false, true, 10, baseUtc, true),
            new("日本語_長いファイル名テスト_2026.html", "/l/日本語_長いファイル名テスト_2026.html", false, false, 512, baseUtc, true)
        };
        var remote = new List<DiffEntryInput>
        {
            new("only_remote.txt", "/r/only_remote.txt", false, false, 100, baseUtc, true),
            new("size_diff.bin", "/r/size_diff.bin", false, false, 200, baseUtc, true),
            new("time_diff.txt", "/r/time_diff.txt", false, false, 100, baseUtc, true),
            new("match_tol.txt", "/r/match_tol.txt", false, false, 100, baseUtc, true),
            new("type_clash", "/r/type_clash", false, false, 40, baseUtc, true),
            new("no_timestamp.dat", "/r/no_timestamp.dat", false, false, 100, DateTime.MinValue, false),
            new("link_item", "/r/link_item", false, false, 10, baseUtc, true),
            new("日本語_長いファイル名テスト_2026.html", "/r/日本語_長いファイル名テスト_2026.html", false, false, 512, baseUtc, true)
        };

        var diff = await DirectoryDiffEngine.CompareAsync(local, remote, caseSensitive: false, timeToleranceSeconds: 2);
        Assert.Equal(FileDiffStatus.LocalOnly, diff.ByKey["only_local.txt"].Status);
        Assert.Equal(FileDiffStatus.RemoteOnly, diff.ByKey["only_remote.txt"].Status);
        Assert.Equal(FileDiffStatus.SizeDifferent, diff.ByKey["size_diff.bin"].Status);
        Assert.Equal(50L, diff.ByKey["size_diff.bin"].SizeDeltaBytes);
        Assert.Equal(FileDiffStatus.ModifiedDifferent, diff.ByKey["time_diff.txt"].Status);
        Assert.Equal(FileDiffStatus.SizeAndTimeMatch, diff.ByKey["match_tol.txt"].Status);
        Assert.Equal(FileDiffStatus.TypeMismatch, diff.ByKey["type_clash"].Status);
        Assert.Equal(FileDiffStatus.Incomparable, diff.ByKey["no_timestamp.dat"].Status);
        Assert.Equal(FileDiffStatus.Incomparable, diff.ByKey["link_item"].Status);
        Assert.Equal(FileDiffStatus.SizeAndTimeMatch, diff.ByKey["日本語_長いファイル名テスト_2026.html"].Status);
        Assert.Equal(1, diff.Summary.LocalOnlyCount);
        Assert.Equal(1, diff.Summary.RemoteOnlyCount);
        Assert.Equal(1, diff.Summary.SizeDifferentCount);
        Assert.Equal(1, diff.Summary.ModifiedDifferentCount);
        Assert.Equal(1, diff.Summary.TypeMismatchCount);
        Assert.Equal(2, diff.Summary.MatchCount);
        Assert.Equal(2, diff.Summary.IncomparableCount);
    }

    [Fact]
    public async Task DirectoryDiffEngine_HandlesCaseCollisionsAndLargeDirectorySetsCleanly()
    {
        DateTime ts = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
        var localClash = new List<DiffEntryInput> { new("Index.html", "/l/Index.html", false, false, 10, ts, true) };
        var remoteClash = new List<DiffEntryInput>
        {
            new("Index.html", "/r/Index.html", false, false, 10, ts, true),
            new("index.html", "/r/index.html", false, false, 20, ts, true)
        };
        var clashRes = DirectoryDiffEngine.Compare(localClash, remoteClash, caseSensitive: false);
        Assert.Equal(FileDiffStatus.Incomparable, clashRes.ByKey["Index.html"].Status);

        var csRes = DirectoryDiffEngine.Compare(localClash, remoteClash, caseSensitive: true);
        Assert.Equal(FileDiffStatus.SizeAndTimeMatch, csRes.ByKey["Index.html"].Status);
        Assert.Equal(FileDiffStatus.RemoteOnly, csRes.ByKey["index.html"].Status);

        var bulkL = new List<DiffEntryInput>(5000);
        var bulkR = new List<DiffEntryInput>(5000);
        for (int i = 0; i < 5000; i++)
        {
            bulkL.Add(new DiffEntryInput($"file_{i:D5}.txt", $"/l/file_{i:D5}.txt", false, false, 100 + (i % 3), ts, true));
            bulkR.Add(new DiffEntryInput($"file_{i:D5}.txt", $"/r/file_{i:D5}.txt", false, false, 100, ts, true));
        }
        var bulkRes = await DirectoryDiffEngine.CompareAsync(bulkL, bulkR);
        Assert.Equal(5000, bulkRes.Summary.TotalCompared);
        Assert.True(bulkRes.Summary.SizeDifferentCount > 3000);
        Assert.True(bulkRes.Summary.MatchCount > 1500);
    }

    [Fact]
    public void DirectoryDiffEngine_MatchesDiffFilterAndVisualStylesForLightAndDarkThemes()
    {
        Assert.True(DirectoryDiffEngine.MatchesDiffFilter(FileDiffStatus.LocalOnly, DiffFilterMode.DiffOnly));
        Assert.True(DirectoryDiffEngine.MatchesDiffFilter(FileDiffStatus.RemoteOnly, DiffFilterMode.DiffOnly));
        Assert.False(DirectoryDiffEngine.MatchesDiffFilter(FileDiffStatus.SizeAndTimeMatch, DiffFilterMode.DiffOnly));
        Assert.False(DirectoryDiffEngine.MatchesDiffFilter(FileDiffStatus.Incomparable, DiffFilterMode.DiffOnly));
        Assert.True(DirectoryDiffEngine.MatchesDiffFilter(FileDiffStatus.Incomparable, DiffFilterMode.IncomparableOnly));
        Assert.True(DirectoryDiffEngine.MatchesDiffFilter(FileDiffStatus.SizeDifferent, DiffFilterMode.UpdatedOnly));
        Assert.True(DirectoryDiffEngine.MatchesDiffFilter(FileDiffStatus.ModifiedDifferent, DiffFilterMode.UpdatedOnly));
        Assert.True(DirectoryDiffEngine.MatchesDiffFilter(FileDiffStatus.TypeMismatch, DiffFilterMode.UpdatedOnly));
        Assert.False(DirectoryDiffEngine.MatchesDiffFilter(FileDiffStatus.LocalOnly, DiffFilterMode.UpdatedOnly));

        foreach (bool dark in new[] { false, true })
        {
            foreach (var st in new[] { FileDiffStatus.LocalOnly, FileDiffStatus.RemoteOnly, FileDiffStatus.SizeDifferent, FileDiffStatus.ModifiedDifferent, FileDiffStatus.TypeMismatch, FileDiffStatus.Incomparable })
            {
                var vs = DirectoryDiffEngine.GetVisualStyle(st, dark);
                Assert.True(ServerProtectionHelper.IsValidHexColor(vs.ForegroundHex));
                Assert.True(ServerProtectionHelper.IsValidHexColor(vs.BackgroundHex));
                Assert.False(string.IsNullOrWhiteSpace(vs.BadgeText));
            }
        }
    }

    [Fact]
    public void DirectoryDiffEngine_NameFilterSupportsPartialCaseInsensitiveJapaneseAndWildcards()
    {
        Assert.True(DirectoryDiffEngine.MatchesNameFilter("Report_2026.CSV", "report"));
        Assert.True(DirectoryDiffEngine.MatchesNameFilter("売上データ_札幌.xlsx", "札幌"));
        Assert.True(DirectoryDiffEngine.MatchesNameFilter("app.config.json", "*.json"));
        Assert.True(DirectoryDiffEngine.MatchesNameFilter("img_01.png", "img_??.png"));
        Assert.False(DirectoryDiffEngine.MatchesNameFilter("img_001.png", "img_??.png"));
        Assert.True(DirectoryDiffEngine.MatchesNameFilter("anything.txt", "   "));
    }

    [Fact]
    public void DirectoryDiffEngine_HiddenFileDetectionCoversDotFilesAndWindowsHiddenAttribute()
    {
        Assert.True(DirectoryDiffEngine.IsHiddenLocalItem(".htaccess", FileAttributes.Normal));
        Assert.True(DirectoryDiffEngine.IsHiddenLocalItem(".env", FileAttributes.Normal));
        Assert.True(DirectoryDiffEngine.IsHiddenLocalItem(".git", FileAttributes.Directory));
        Assert.True(DirectoryDiffEngine.IsHiddenLocalItem("secret.txt", FileAttributes.Hidden));
        Assert.False(DirectoryDiffEngine.IsHiddenLocalItem("index.html", FileAttributes.Normal));
        Assert.False(DirectoryDiffEngine.IsHiddenLocalItem("..", FileAttributes.Directory));
        Assert.True(DirectoryDiffEngine.IsHiddenRemoteItem(".htaccess"));
        Assert.True(DirectoryDiffEngine.IsHiddenRemotePath("/httpdocs/.git/config"));
        Assert.False(DirectoryDiffEngine.IsHiddenRemotePath("/httpdocs/index.html"));
    }

    [Fact]
    public void SynchronizedBrowsingHelper_ResolvesDifferentRootPairsAndDetectsOutOfScope()
    {
        string localRoot = Path.Combine(_tempRoot, "ProjectA");
        string localSub = Path.Combine(localRoot, "assets", "images");
        string localOutside = Path.Combine(_tempRoot, "ProjectB");
        Directory.CreateDirectory(localSub); Directory.CreateDirectory(localOutside);

        var r1 = SynchronizedBrowsingHelper.TryResolveRemoteFromLocal(localRoot, "/httpdocs/", localSub);
        Assert.Equal(SyncBrowseResolveStatus.Resolved, r1.Status);
        Assert.Equal("/httpdocs/assets/images", r1.TargetPath);

        var rRoot = SynchronizedBrowsingHelper.TryResolveRemoteFromLocal(localRoot, "/httpdocs/", localRoot);
        Assert.Equal(SyncBrowseResolveStatus.Resolved, rRoot.Status);
        Assert.Equal("/httpdocs", rRoot.TargetPath);

        var rOut = SynchronizedBrowsingHelper.TryResolveRemoteFromLocal(localRoot, "/httpdocs/", localOutside);
        Assert.Equal(SyncBrowseResolveStatus.OutOfRootScope, rOut.Status);

        var l1 = SynchronizedBrowsingHelper.TryResolveLocalFromRemote(localRoot, "/httpdocs/", "/httpdocs/assets/images");
        Assert.Equal(SyncBrowseResolveStatus.Resolved, l1.Status);
        Assert.Equal(Path.GetFullPath(localSub), Path.GetFullPath(l1.TargetPath));

        var lOut = SynchronizedBrowsingHelper.TryResolveLocalFromRemote(localRoot, "/httpdocs/", "/other_site/assets");
        Assert.Equal(SyncBrowseResolveStatus.OutOfRootScope, lOut.Status);

        Assert.True(SynchronizedBrowsingHelper.ArePathsAligned(localRoot, "/httpdocs", localSub, "/httpdocs/assets/images"));
        Assert.False(SynchronizedBrowsingHelper.ArePathsAligned(localRoot, "/httpdocs", localSub, "/httpdocs/other"));
    }

    [Fact]
    public void ServerProtectionHelper_EnvironmentColorsAndActiveServerContextNeverExposeSecrets()
    {
        Assert.Equal("#DC2626", ServerProtectionHelper.GetDefaultAccentColorHex(ServerEnvironmentKind.Production));
        Assert.Equal("#D97706", ServerProtectionHelper.GetDefaultAccentColorHex(ServerEnvironmentKind.Staging));
        Assert.Equal("#16A34A", ServerProtectionHelper.GetDefaultAccentColorHex(ServerEnvironmentKind.Development));
        Assert.Equal("#2563EB", ServerProtectionHelper.GetDefaultAccentColorHex(ServerEnvironmentKind.Other));
        Assert.Equal("", ServerProtectionHelper.GetDefaultAccentColorHex(ServerEnvironmentKind.Unset));
        Assert.Equal("#1234AB", ServerProtectionHelper.ResolveEffectiveAccentColorHex(ServerEnvironmentKind.Production, "#1234ab"));

        var conn = new FtpConnectionInfo("prod.example.jp", 22, "deploy", "SUPER_SECRET_PASSWORD_999", EncryptionOption.Sftp, S3SessionToken: "SECRET_TOKEN_888");
        var bm = new FtpBookmark { Name = "Prod Site", Host = "prod.example.jp", Port = 22, User = "deploy", Environment = ServerEnvironmentKind.Production, ProtectionLevel = ServerProtectionLevel.StrictConfirm };
        var ctx = ServerProtectionHelper.BuildActiveServerContext("sess-1", conn, bm);
        string badge = ServerProtectionHelper.FormatSessionBadgeText(ctx, LocalizationManager.T);
        Assert.DoesNotContain("SUPER_SECRET_PASSWORD_999", badge);
        Assert.DoesNotContain("SECRET_TOKEN_888", badge);
        Assert.Contains("Prod Site", badge);
        Assert.Contains("prod.example.jp", badge);
    }

    [Fact]
    public async Task FtpTransferEngine_ReadOnlyModeBlocksAllServerWriteOperationsInCoreLayer()
    {
        await using var engine = new FtpTransferEngine();
        var conn = new FtpConnectionInfo("prod.example.jp", 21, "deploy", "pw", EncryptionOption.ExplicitFtps);
        var roCtx = ServerProtectionHelper.BuildActiveServerContext("sess-ro", conn, new FtpBookmark
        {
            Name = "Prod RO", Host = conn.Host, Port = conn.Port, User = conn.User,
            Environment = ServerEnvironmentKind.Production, ProtectionLevel = ServerProtectionLevel.ReadOnly
        });
        engine.SetActiveServerContext(roCtx);

        Assert.True(engine.IsReadOnlySession);
        await Assert.ThrowsAsync<ReadOnlyServerBlockedException>(() => engine.CreateDirectoryAsync("/newdir", CancellationToken.None));
        await Assert.ThrowsAsync<ReadOnlyServerBlockedException>(() => engine.RenameAsync("/a.txt", "/b.txt", CancellationToken.None, isDirectory: false));
        await Assert.ThrowsAsync<ReadOnlyServerBlockedException>(() => engine.DeleteItemAsync("/a.txt", isDirectory: false, CancellationToken.None));
        await Assert.ThrowsAsync<ReadOnlyServerBlockedException>(() => engine.ChangePermissionsAsync(
            new[] { new RemoteSelectionTarget("/a.txt", "a.txt", false, 10) }, 644, false, true, false, _ => { }, CancellationToken.None));
        Assert.Throws<ReadOnlyServerBlockedException>(() => engine.EnsureNotReadOnlyOrThrow("アップロード"));
    }

    [Fact]
    public void ServerProtectionHelper_UploadTransferPlanGuardDetectsAnySessionHostPortUserRootDestProtectionOrSourceChange()
    {
        string srcA = Path.Combine(_tempRoot, "plan_a.txt");
        string srcB = Path.Combine(_tempRoot, "plan_b.txt");
        File.WriteAllText(srcA, "A"); File.WriteAllText(srcB, "B");

        var conn = new FtpConnectionInfo("prod.example.jp", 22, "deploy", "pw", EncryptionOption.Sftp);
        var ctx = ServerProtectionHelper.BuildActiveServerContext("sess-1", conn, new FtpBookmark
        {
            Name = "Prod", Host = conn.Host, Port = conn.Port, User = conn.User,
            ProtectionLevel = ServerProtectionLevel.StrictConfirm, RequireUploadBackupOnOverwrite = true
        });
        var guard = ServerProtectionHelper.BuildUploadTransferPlanGuard("sess-1", conn, ctx, "/httpdocs/", new[] { srcA });

        Assert.True(ServerProtectionHelper.ValidateTransferPlan(guard, "sess-1", conn, ctx, "/httpdocs/", new[] { srcA }).IsValid);
        Assert.False(ServerProtectionHelper.ValidateTransferPlan(guard, "sess-2", conn, ctx, "/httpdocs/", new[] { srcA }).IsValid);
        Assert.False(ServerProtectionHelper.ValidateTransferPlan(guard, "sess-1", conn with { Host = "staging.example.jp" }, ctx, "/httpdocs/", new[] { srcA }).IsValid);
        Assert.False(ServerProtectionHelper.ValidateTransferPlan(guard, "sess-1", conn with { Port = 2222 }, ctx, "/httpdocs/", new[] { srcA }).IsValid);
        Assert.False(ServerProtectionHelper.ValidateTransferPlan(guard, "sess-1", conn with { User = "other" }, ctx, "/httpdocs/", new[] { srcA }).IsValid);
        Assert.False(ServerProtectionHelper.ValidateTransferPlan(guard, "sess-1", conn with { Encryption = EncryptionOption.ExplicitFtps }, ctx, "/httpdocs/", new[] { srcA }).IsValid);
        Assert.False(ServerProtectionHelper.ValidateTransferPlan(guard, "sess-1", conn, ctx, "/other_dir/", new[] { srcA }).IsValid);
        Assert.False(ServerProtectionHelper.ValidateTransferPlan(guard, "sess-1", conn, ctx with { ProtectionLevel = ServerProtectionLevel.Normal }, "/httpdocs/", new[] { srcA }).IsValid);
        Assert.False(ServerProtectionHelper.ValidateTransferPlan(guard, "sess-1", conn, ctx with { RequireUploadBackupOnOverwrite = false }, "/httpdocs/", new[] { srcA }).IsValid);
        Assert.False(ServerProtectionHelper.ValidateTransferPlan(guard, "sess-1", conn, ctx, "/httpdocs/", new[] { srcA, srcB }).IsValid);
    }

    [Fact]
    public void ServerProtectionHelper_WorkspaceValidationPreventsPrefixTrapAllowsMultipleRootsAndChecksRemoteRoot()
    {
        string siteA = Path.Combine(_tempRoot, "SiteA");
        string siteABackup = Path.Combine(_tempRoot, "SiteA_Backup");
        string siteAShared = Path.Combine(_tempRoot, "SharedAssets");
        Directory.CreateDirectory(siteA); Directory.CreateDirectory(siteABackup); Directory.CreateDirectory(siteAShared);

        string fileInA = Path.Combine(siteA, "index.html");
        string fileInTrap = Path.Combine(siteABackup, "index.html");
        string fileInShared = Path.Combine(siteAShared, "logo.png");
        File.WriteAllText(fileInA, "A"); File.WriteAllText(fileInTrap, "TRAP"); File.WriteAllText(fileInShared, "S");

        var conn = new FtpConnectionInfo("sitea.example.jp", 21, "user", "pw", EncryptionOption.ExplicitFtps);
        var bmBlock = new FtpBookmark
        {
            Name = "SiteA", Host = conn.Host, Port = conn.Port, User = conn.User,
            LocalDir = siteA, InitialRemoteDir = "/httpdocs",
            LocalWorkspaceMode = WorkspaceBoundaryMode.Block,
            AllowedLocalWorkspaceDirs = new List<string> { siteAShared },
            RemoteWorkspaceMode = WorkspaceBoundaryMode.Block
        };
        var ctxBlock = ServerProtectionHelper.BuildActiveServerContext("s1", conn, bmBlock);

        var okRes = ServerProtectionHelper.ValidateWorkspacePaths(ctxBlock, new[] { fileInA, fileInShared }, "/httpdocs/sub");
        Assert.True(okRes.IsAllowed); Assert.False(okRes.IsBlocked); Assert.False(okRes.RequiresWarning);

        var trapRes = ServerProtectionHelper.ValidateWorkspacePaths(ctxBlock, new[] { fileInA, fileInTrap }, "/httpdocs");
        Assert.False(trapRes.IsAllowed); Assert.True(trapRes.IsBlocked); Assert.Single(trapRes.OutOfBoundsLocalPaths);

        var remTrap = ServerProtectionHelper.ValidateWorkspacePaths(ctxBlock, new[] { fileInA }, "/httpdocs_staging");
        Assert.False(remTrap.IsAllowed); Assert.True(remTrap.IsBlocked); Assert.True(remTrap.RemoteOutOfBounds);

        var ctxWarn = ctxBlock with { LocalWorkspaceMode = WorkspaceBoundaryMode.Warn };
        var warnRes = ServerProtectionHelper.ValidateWorkspacePaths(ctxWarn, new[] { fileInTrap }, "/httpdocs");
        Assert.True(warnRes.IsAllowed); Assert.True(warnRes.RequiresWarning); Assert.False(warnRes.IsBlocked);
    }

    [Fact]
    public void BookmarkAndAppSettings_LegacyV12JsonLoadsCleanlyWithSafeUnsetDefaults_AndIniRoundTripsV130Fields()
    {
        string legacyDir = Path.Combine(_tempRoot, "v130_legacy_compat");
        Directory.CreateDirectory(legacyDir);
        string? prevOverride = BookmarkManager.DirectoryOverride;
        BookmarkManager.DirectoryOverride = legacyDir;
        try
        {
            string legacyJson = "[{\"Name\":\"LegacySite\",\"Host\":\"legacy.example.jp\",\"Port\":21,\"User\":\"u1\",\"LocalDir\":\"/tmp\",\"InitialRemoteDir\":\"/www\"}]";
            File.WriteAllText(BookmarkManager.FilePath, legacyJson, new UTF8Encoding(false));

            var loaded = BookmarkManager.Load();
            Assert.Single(loaded);
            Assert.Equal("LegacySite", loaded[0].Name);
            Assert.Equal(ServerEnvironmentKind.Unset, loaded[0].Environment);
            Assert.Equal(ServerProtectionLevel.Normal, loaded[0].ProtectionLevel);
            Assert.Equal(WorkspaceBoundaryMode.Unrestricted, loaded[0].LocalWorkspaceMode);
            Assert.Equal(WorkspaceBoundaryMode.Unrestricted, loaded[0].RemoteWorkspaceMode);
            Assert.False(loaded[0].RequireUploadBackupOnOverwrite);
            Assert.False(loaded[0].EnableSyncBrowsing);
            Assert.Equal("", loaded[0].AccentColorHex);

            var v130Bm = new FtpBookmark
            {
                Name = "ProdV130", Host = "prod.example.jp", Port = 21, User = "deploy", Encryption = EncryptionOption.ExplicitFtps,
                LocalDir = legacyDir, InitialRemoteDir = "/httpdocs",
                Environment = ServerEnvironmentKind.Production, AccentColorHex = "#E11D48",
                ProtectionLevel = ServerProtectionLevel.StrictConfirm, RequireUploadBackupOnOverwrite = true,
                EnableSyncBrowsing = true, LocalWorkspaceMode = WorkspaceBoundaryMode.Block,
                AllowedLocalWorkspaceDirs = new List<string> { legacyDir }, RemoteWorkspaceMode = WorkspaceBoundaryMode.Warn
            };
            v130Bm.Password = "TestPass#1234";

            string iniPath = Path.Combine(legacyDir, "v130_export.ini");
            var exp = FfftpIniMigrator.ExportToIni(iniPath, new List<FtpBookmark> { v130Bm }, includePasswords: true, masterPassword: "StrongMaster#2026");
            Assert.Equal(1, exp.ExportedCount);

            var imp = FfftpIniMigrator.ImportFromIni(iniPath, "StrongMaster#2026");
            Assert.Single(imp.Bookmarks);
            var rb = imp.Bookmarks[0];
            Assert.Equal(ServerEnvironmentKind.Production, rb.Environment);
            Assert.Equal("#E11D48", rb.AccentColorHex);
            Assert.Equal(ServerProtectionLevel.StrictConfirm, rb.ProtectionLevel);
            Assert.True(rb.RequireUploadBackupOnOverwrite);
            Assert.True(rb.EnableSyncBrowsing);
            Assert.Equal(WorkspaceBoundaryMode.Block, rb.LocalWorkspaceMode);
            Assert.Equal(WorkspaceBoundaryMode.Warn, rb.RemoteWorkspaceMode);
            Assert.Single(rb.AllowedLocalWorkspaceDirs);
        }
        finally
        {
            BookmarkManager.DirectoryOverride = prevOverride;
        }
    }

    [Fact]
    public void ServerProtectionHelper_DeepAncestorSymlinkEscapeInsideWorkspaceIsDetectedAndBlocked()
    {
        // v1.3.1: Symlink 2+ levels above a file pointing outside workspace MUST be caught by full ancestor walk!
        string allowedRoot = Path.Combine(_tempRoot, "v131_ws_allowed");
        string outsideRoot = Path.Combine(_tempRoot, "v131_ws_outside");
        string nestedDir = Path.Combine(allowedRoot, "sub1");
        string outsideDeep = Path.Combine(outsideRoot, "deep");
        Directory.CreateDirectory(nestedDir);
        Directory.CreateDirectory(outsideDeep);

        string secretFile = Path.Combine(outsideDeep, "secret.env");
        File.WriteAllText(secretFile, "SECRET=1");

        string linkDir = Path.Combine(nestedDir, "escape_link");
        bool linkCreated = false;
        try
        {
            Directory.CreateSymbolicLink(linkDir, outsideRoot);
            linkCreated = true;
        }
        catch
        {
            // On Windows without Developer Mode / symlink privileges, verify canonicalization doesn't throw on normal deep paths
        }

        var conn = new FtpConnectionInfo("prod.example.jp", 22, "deploy", "pw", EncryptionOption.Sftp);
        var ctx = ServerProtectionHelper.BuildActiveServerContext("s-link", conn, new FtpBookmark
        {
            Name = "Prod", Host = conn.Host, Port = conn.Port, User = conn.User,
            LocalDir = allowedRoot, InitialRemoteDir = "/httpdocs",
            LocalWorkspaceMode = WorkspaceBoundaryMode.Block
        });

        if (linkCreated)
        {
            string escapedPath = Path.Combine(linkDir, "deep", "secret.env");
            var res = ServerProtectionHelper.ValidateWorkspacePaths(ctx, new[] { escapedPath }, "/httpdocs");
            Assert.False(res.IsAllowed);
            Assert.True(res.IsBlocked);
            Assert.Single(res.OutOfBoundsLocalPaths);
        }

        string safeFile = Path.Combine(nestedDir, "ok.txt");
        File.WriteAllText(safeFile, "OK");
        var safeRes = ServerProtectionHelper.ValidateWorkspacePaths(ctx, new[] { safeFile }, "/httpdocs");
        Assert.True(safeRes.IsAllowed);
        Assert.False(safeRes.IsBlocked);
    }

    [Fact]
    public void FtpTransferEngine_ValidateUploadGuardRejectsMissingBackupWhenRequiredAndOutOfWorkspaceBlock()
    {
        // v1.3.1: Core-level enforcement of RequireUploadBackupOnOverwrite & AbortOnBackupFailure & CompactSessionTag
        string wsDir = Path.Combine(_tempRoot, "v131_core_ws");
        string otherDir = Path.Combine(_tempRoot, "v131_core_other");
        Directory.CreateDirectory(wsDir); Directory.CreateDirectory(otherDir);
        string inFile = Path.Combine(wsDir, "ok.html");
        string outFile = Path.Combine(otherDir, "wrong.html");
        File.WriteAllText(inFile, "OK"); File.WriteAllText(outFile, "WRONG");

        var conn = new FtpConnectionInfo("prod.example.jp", 21, "deploy", "pw", EncryptionOption.ExplicitFtps);
        var ctx = ServerProtectionHelper.BuildActiveServerContext("sess-prod", conn, new FtpBookmark
        {
            Name = "MainProd", Host = conn.Host, Port = conn.Port, User = conn.User,
            Environment = ServerEnvironmentKind.Production,
            ProtectionLevel = ServerProtectionLevel.StrictConfirm,
            RequireUploadBackupOnOverwrite = true,
            LocalDir = wsDir, InitialRemoteDir = "/httpdocs",
            LocalWorkspaceMode = WorkspaceBoundaryMode.Block
        });

        string compactTag = ServerProtectionHelper.FormatCompactSessionTag(ctx, LocalizationManager.T);
        Assert.Contains("MainProd", compactTag);
        Assert.Contains("prod.example.jp", compactTag);

        var wsOut = ServerProtectionHelper.ValidateWorkspacePaths(ctx, new[] { outFile }, "/httpdocs");
        Assert.True(wsOut.IsBlocked);

        var guard = ServerProtectionHelper.BuildUploadTransferPlanGuard("sess-prod", conn, ctx, "/httpdocs", new[] { inFile });
        Assert.True(guard.ExpectedRequireBackup);
        Assert.Equal(ServerProtectionLevel.StrictConfirm, guard.ExpectedProtectionLevel);
    }

    [Fact]
    public void DirectoryDiffEngine_NormalizesTimezoneDifferencesWithoutFalseMismatch()
    {
        // v1.3.1: Local DateTime converted via UTC equals Remote UTC DateTime within tolerance (2s), while >2s triggers ModifiedDifferent
        DateTime instantUtc = new DateTime(2026, 12, 14, 15, 30, 0, DateTimeKind.Utc);
        DateTime localEquiv = instantUtc.ToLocalTime();

        var local = new List<DiffEntryInput>
        {
            new("same_tz.txt", "/l/same_tz.txt", false, false, 128, localEquiv.ToUniversalTime(), true),
            new("drift_5s.txt", "/l/drift_5s.txt", false, false, 128, instantUtc.AddSeconds(5), true)
        };
        var remote = new List<DiffEntryInput>
        {
            new("same_tz.txt", "/r/same_tz.txt", false, false, 128, FtpTransferEngine.NormalizeFtpMdtmToUtc(instantUtc), true),
            new("drift_5s.txt", "/r/drift_5s.txt", false, false, 128, FtpTransferEngine.NormalizeFtpMdtmToUtc(instantUtc), true)
        };

        var diff = DirectoryDiffEngine.Compare(local, remote, caseSensitive: false, timeToleranceSeconds: 2);
        Assert.Equal(FileDiffStatus.SizeAndTimeMatch, diff.ByKey["same_tz.txt"].Status);
        Assert.Equal(FileDiffStatus.ModifiedDifferent, diff.ByKey["drift_5s.txt"].Status);
    }

    [Fact]
    public void SynchronizedBrowsingHelper_DeepNestedAndParentWalkRemainConsistentAcrossDistinctRoots()
    {
        // v1.3.1: Multi-level deep path & parent-step consistency
        string localRoot = Path.Combine(_tempRoot, "v131_sync_root");
        string deepLocal = Path.Combine(localRoot, "app", "themes", "ja", "css");
        Directory.CreateDirectory(deepLocal);

        var toRemote = SynchronizedBrowsingHelper.TryResolveRemoteFromLocal(localRoot, "/var/www/html", deepLocal);
        Assert.Equal(SyncBrowseResolveStatus.Resolved, toRemote.Status);
        Assert.Equal("/var/www/html/app/themes/ja/css", toRemote.TargetPath);

        var backToLocal = SynchronizedBrowsingHelper.TryResolveLocalFromRemote(localRoot, "/var/www/html", toRemote.TargetPath);
        Assert.Equal(SyncBrowseResolveStatus.Resolved, backToLocal.Status);
        Assert.Equal(Path.GetFullPath(deepLocal), Path.GetFullPath(backToLocal.TargetPath));

        string parentLocal = Directory.GetParent(deepLocal)!.FullName;
        var parentRemote = SynchronizedBrowsingHelper.TryResolveRemoteFromLocal(localRoot, "/var/www/html", parentLocal);
        Assert.Equal("/var/www/html/app/themes/ja", parentRemote.TargetPath);
        Assert.True(SynchronizedBrowsingHelper.ArePathsAligned(localRoot, "/var/www/html", parentLocal, parentRemote.TargetPath));
    }

    [Fact]
    public void RetryDestinationExtractionAndPlanGuard_UsesActualJobRemoteDestinationsInsteadOfCurrentRemotePane()
    {
        // P1-01 (v1.3.2):
        // Failed jobs targeting /httpdocs/sub1/a.html and /httpdocs/sub2 (DirectoryScan) MUST be validated against their ACTUAL destinations,
        // NOT the user's currently viewed pane folder (/other_folder)!
        string f1 = Path.Combine(_tempRoot, "v132_retry_a.html");
        string f2 = Path.Combine(_tempRoot, "v132_retry_dir");
        File.WriteAllText(f1, "A");
        Directory.CreateDirectory(f2);

        var job1 = new TransferJob("/httpdocs/sub1/a.html", f1, 1, true, TransferJobKind.FileTransfer, _tempRoot);
        var job2 = new TransferJob("/httpdocs/sub2", f2, 0, true, TransferJobKind.DirectoryScan, f2);
        var actualDirs = ServerProtectionHelper.ExtractDistinctRemoteDestinationDirectories(new[] { job1, job2 });

        Assert.Equal(2, actualDirs.Count);
        Assert.Contains("/httpdocs/sub1", actualDirs);
        Assert.Contains("/httpdocs/sub2", actualDirs);

        var conn = new FtpConnectionInfo("prod.example.jp", 22, "deploy", "pw", EncryptionOption.Sftp);
        var ctx = ServerProtectionHelper.BuildActiveServerContext("sess-r1", conn, new FtpBookmark
        {
            Name = "Prod", Host = conn.Host, Port = conn.Port, User = conn.User,
            InitialRemoteDir = "/httpdocs", RemoteWorkspaceMode = WorkspaceBoundaryMode.Block
        });

        // Plan confirmed for /other_folder MUST NOT pass validation for actual job dirs!
        var wrongPaneGuard = ServerProtectionHelper.BuildUploadTransferPlanGuard("sess-r1", conn, ctx, "/other_folder", new[] { f1, f2 });
        Assert.False(ServerProtectionHelper.ValidateTransferPlan(wrongPaneGuard, "sess-r1", conn, ctx, actualDirs, new[] { f1, f2 }).IsValid);

        // Plan confirmed for actual job dirs MUST pass!
        var rightGuard = ServerProtectionHelper.BuildUploadTransferPlanGuard("sess-r1", conn, ctx, actualDirs, new[] { f1, f2 });
        Assert.True(ServerProtectionHelper.ValidateTransferPlan(rightGuard, "sess-r1", conn, ctx, actualDirs, new[] { f1, f2 }).IsValid);

        string summary = ServerProtectionHelper.FormatRetryDestinationsSummary(actualDirs);
        Assert.Contains("/httpdocs/sub1", summary);
        Assert.Contains("/httpdocs/sub2", summary);
    }

    [Fact]
    public void WorkspaceValidationMultiRemote_BlocksRetryIfAnyTargetFolderIsOutsideRemoteWorkspaceRoot()
    {
        // P1-01 (v1.3.2): Multi-folder retry where 1 folder is inside /httpdocs and 1 is outside (/admin) MUST be blocked!
        string srcDir = Path.Combine(_tempRoot, "v132_multi_ws");
        Directory.CreateDirectory(srcDir);
        string f1 = Path.Combine(srcDir, "ok.html");
        File.WriteAllText(f1, "OK");

        var conn = new FtpConnectionInfo("prod.example.jp", 21, "deploy", "pw", EncryptionOption.ExplicitFtps);
        var ctx = ServerProtectionHelper.BuildActiveServerContext("sess-m1", conn, new FtpBookmark
        {
            Name = "Prod", Host = conn.Host, Port = conn.Port, User = conn.User,
            LocalDir = srcDir, InitialRemoteDir = "/httpdocs",
            LocalWorkspaceMode = WorkspaceBoundaryMode.Block,
            RemoteWorkspaceMode = WorkspaceBoundaryMode.Block
        });

        var allInside = ServerProtectionHelper.ValidateWorkspacePaths(ctx, new[] { f1 }, new[] { "/httpdocs/a", "/httpdocs/b" });
        Assert.True(allInside.IsAllowed);
        Assert.False(allInside.IsBlocked);

        var partialOutside = ServerProtectionHelper.ValidateWorkspacePaths(ctx, new[] { f1 }, new[] { "/httpdocs/a", "/admin/secret" });
        Assert.False(partialOutside.IsAllowed);
        Assert.True(partialOutside.IsBlocked);
        Assert.True(partialOutside.RemoteOutOfBounds);
        Assert.NotNull(partialOutside.OutOfBoundsRemotePaths);
        Assert.Contains("/admin/secret", partialOutside.OutOfBoundsRemotePaths!);
    }

    [Fact]
    public void ReadOnlyProtectionPolicy_DefersAutoRecoveryOnConnectWithoutDeletingJournal()
    {
        // P1-02 (v1.3.2): Verify ReadOnly context causes auto-recovery deferral while Normal / StrictConfirm proceed
        var conn = new FtpConnectionInfo("prod.example.jp", 22, "deploy", "pw", EncryptionOption.Sftp);
        var roCtx = ServerProtectionHelper.BuildActiveServerContext("s-ro", conn, new FtpBookmark { Name = "RO", Host = conn.Host, ProtectionLevel = ServerProtectionLevel.ReadOnly });
        var strictCtx = ServerProtectionHelper.BuildActiveServerContext("s-st", conn, new FtpBookmark { Name = "ST", Host = conn.Host, ProtectionLevel = ServerProtectionLevel.StrictConfirm });
        var normCtx = ServerProtectionHelper.BuildActiveServerContext("s-nm", conn, new FtpBookmark { Name = "NM", Host = conn.Host, ProtectionLevel = ServerProtectionLevel.Normal });

        Assert.True(FtpTransferEngine.ShouldDeferAutoRecoveryForContext(roCtx));
        Assert.False(FtpTransferEngine.ShouldDeferAutoRecoveryForContext(strictCtx));
        Assert.False(FtpTransferEngine.ShouldDeferAutoRecoveryForContext(normCtx));
        Assert.False(FtpTransferEngine.ShouldDeferAutoRecoveryForContext(null));
    }

    [Fact]
    public async Task FtpTransferEngine_ReadOnlyModeBlocksAllFiveManualRecoveryMutatingApisInCore()
    {
        // P1-02 (v1.3.2): All 5 server/journal-mutating manual recovery APIs MUST throw ReadOnlyServerBlockedException!
        await using var engine = new FtpTransferEngine();
        var conn = new FtpConnectionInfo("prod.example.jp", 22, "deploy", "pw", EncryptionOption.Sftp);
        var roCtx = ServerProtectionHelper.BuildActiveServerContext("s-ro-rec", conn, new FtpBookmark
        {
            Name = "Prod RO", Host = conn.Host, Port = conn.Port, User = conn.User,
            ProtectionLevel = ServerProtectionLevel.ReadOnly
        });
        engine.SetActiveServerContext(roCtx);

        await Assert.ThrowsAsync<ReadOnlyServerBlockedException>(() =>
            engine.ResolveRecoveryRestoreCandidateAsync("entry-1", "/a.old", "OLD", _ => { }, CancellationToken.None));
        await Assert.ThrowsAsync<ReadOnlyServerBlockedException>(() =>
            engine.ResolveRecoveryDeleteSingleCandidateAsync("entry-1", "/a.old", _ => { }, CancellationToken.None));
        await Assert.ThrowsAsync<ReadOnlyServerBlockedException>(() =>
            engine.ResolveRecoveryKeepMainAsync("entry-1", new[] { "/a.old" }, _ => { }, CancellationToken.None));
        await Assert.ThrowsAsync<ReadOnlyServerBlockedException>(() =>
            engine.ResolveRecoveryKeepAllUnlockAsync("entry-1", _ => { }, CancellationToken.None));
        await Assert.ThrowsAsync<ReadOnlyServerBlockedException>(() =>
            engine.ResolveRecoveryCloseWhenAllGoneAsync("entry-1", _ => { }, CancellationToken.None));
    }

    [Fact]
    public void ServerProtectionHelper_EmptyWorkspaceRootsWithBlockOrWarnFailsClosedInsteadOfUnrestricted()
    {
        // P2-01 (v1.3.2): Block + empty LocalWorkspaceRoots MUST BLOCK (never act as Unrestricted!),
        // and Warn + empty LocalWorkspaceRoots MUST WARN, and ValidateWorkspaceConfiguration MUST reject it!
        string anyFile = Path.Combine(_tempRoot, "v132_empty_ws.txt");
        File.WriteAllText(anyFile, "DATA");

        var (cfgValidBlock, _) = ServerProtectionHelper.ValidateWorkspaceConfiguration(WorkspaceBoundaryMode.Block, Array.Empty<string>(), WorkspaceBoundaryMode.Unrestricted, "/");
        Assert.False(cfgValidBlock);
        var (cfgValidWarn, _) = ServerProtectionHelper.ValidateWorkspaceConfiguration(WorkspaceBoundaryMode.Warn, new[] { "   " }, WorkspaceBoundaryMode.Unrestricted, "/");
        Assert.False(cfgValidWarn);
        var (cfgValidOk, _) = ServerProtectionHelper.ValidateWorkspaceConfiguration(WorkspaceBoundaryMode.Unrestricted, Array.Empty<string>(), WorkspaceBoundaryMode.Unrestricted, "/");
        Assert.True(cfgValidOk);

        var conn = new FtpConnectionInfo("prod.example.jp", 21, "deploy", "pw", EncryptionOption.ExplicitFtps);
        var ctxBlockEmpty = ServerProtectionHelper.BuildActiveServerContext("s-e1", conn, new FtpBookmark
        {
            Name = "Prod", Host = conn.Host, Port = conn.Port, User = conn.User,
            LocalDir = "", AllowedLocalWorkspaceDirs = new List<string>(),
            LocalWorkspaceMode = WorkspaceBoundaryMode.Block
        });
        var blockRes = ServerProtectionHelper.ValidateWorkspacePaths(ctxBlockEmpty, new[] { anyFile }, "/httpdocs");
        Assert.False(blockRes.IsAllowed);
        Assert.True(blockRes.IsBlocked);
        Assert.True(blockRes.MissingLocalWorkspaceConfig);

        var ctxWarnEmpty = ctxBlockEmpty with { LocalWorkspaceMode = WorkspaceBoundaryMode.Warn };
        var warnRes = ServerProtectionHelper.ValidateWorkspacePaths(ctxWarnEmpty, new[] { anyFile }, "/httpdocs");
        Assert.True(warnRes.IsAllowed);
        Assert.True(warnRes.RequiresWarning);
        Assert.True(warnRes.MissingLocalWorkspaceConfig);
    }

    [Fact]
    public void DirectoryDiffEngine_ResolveCaseSensitivitySeparatesCaseOnLinuxSftpWebDavS3AndAllowsWindowsFtp()
    {
        // P2-02 (v1.3.2): S3, SFTP, WebDAV, Linux/unknown FTP -> caseSensitive = true; explicit Windows FTP -> false!
        Assert.True(DirectoryDiffEngine.ResolveCaseSensitivity(new FtpConnectionInfo("s3.amazonaws.com", 443, "k", "s", EncryptionOption.AmazonS3)));
        Assert.True(DirectoryDiffEngine.ResolveCaseSensitivity(new FtpConnectionInfo("sftp.example.jp", 22, "u", "p", EncryptionOption.Sftp)));
        Assert.True(DirectoryDiffEngine.ResolveCaseSensitivity(new FtpConnectionInfo("dav.example.jp", 443, "u", "p", EncryptionOption.WebDavHttps)));
        Assert.True(DirectoryDiffEngine.ResolveCaseSensitivity(new FtpConnectionInfo("ftp.example.jp", 21, "u", "p", EncryptionOption.ExplicitFtps), "UNIX Type: L8"));
        Assert.True(DirectoryDiffEngine.ResolveCaseSensitivity(new FtpConnectionInfo("ftp.example.jp", 21, "u", "p", EncryptionOption.ExplicitFtps), null));
        Assert.False(DirectoryDiffEngine.ResolveCaseSensitivity(new FtpConnectionInfo("winftp.example.jp", 21, "u", "p", EncryptionOption.ExplicitFtps), "Windows_NT"));

        // Verify Index.php vs index.php on Linux/S3 is NOT falsely reported as SizeAndTimeMatch!
        DateTime ts = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
        bool cs = DirectoryDiffEngine.ResolveCaseSensitivity(new FtpConnectionInfo("ftp.example.jp", 21, "u", "p", EncryptionOption.ExplicitFtps), "UNIX Type: L8");
        var diff = DirectoryDiffEngine.Compare(
            new[] { new DiffEntryInput("Index.php", "/l/Index.php", false, false, 2048, ts, true) },
            new[] { new DiffEntryInput("index.php", "/r/index.php", false, false, 2048, ts, true) },
            caseSensitive: cs);
        Assert.Equal(FileDiffStatus.LocalOnly, diff.ByKey["Index.php"].Status);
        Assert.Equal(FileDiffStatus.RemoteOnly, diff.ByKey["index.php"].Status);
        Assert.Equal(0, diff.Summary.MatchCount);
    }

    [Fact]
    public async Task ReconcileBackupSummaryWithLiveFilesAsync_DetectsMissingManifestWhenBackupsExistAndPartialCorruptManifestEntries()
    {
        // P2-03 (v1.3.2):
        // Case 1: Backed-up file exists in memory/disk, but manifest.json is MISSING -> ManifestMissing (NEVER Verified!)
        string snapMissing = Path.Combine(_tempRoot, "v132_p203_missing_manifest");
        string filesMissing = Path.Combine(snapMissing, "files");
        Directory.CreateDirectory(filesMissing);
        string f1 = Path.Combine(filesMissing, "a.html");
        File.WriteAllText(f1, "ORIG_A_16_BYTES!", new UTF8Encoding(false));
        string sha1 = FtpTransferEngine.ComputeFileSha256Strict(f1);
        var snaps1 = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        snaps1["/a.html"] = new BackupFileSnapshot("/a.html", true, 16, DateTime.UtcNow, f1, "files/a.html", sha1, false);
        var sum1 = new UploadBackupSummary(true, snapMissing, 1, 1, 0, 0, 16, false, false, false, null, snaps1, Path.Combine(snapMissing, "manifest.json"), filesMissing);

        var recMissing = await FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(sum1, CancellationToken.None);
        Assert.NotNull(recMissing);
        Assert.Equal(BackupReconciliationStatus.ManifestMissing, recMissing!.ReconciliationStatus);
        Assert.Equal(1, recMissing.BackedUpCount);

        // Case 2: New-files-only upload (RemoteExisted == false, BackedUpCount == 0, ManifestPath == "") without manifest.json -> Verified!
        string snapNewOnly = Path.Combine(_tempRoot, "v132_p203_new_only");
        Directory.CreateDirectory(snapNewOnly);
        var snapsNew = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        snapsNew["/brand_new.html"] = new BackupFileSnapshot("/brand_new.html", false, 0, DateTime.MinValue, "", "", "", false);
        var sumNew = new UploadBackupSummary(true, snapNewOnly, 1, 0, 1, 0, 0, false, false, false, null, snapsNew, "", Path.Combine(snapNewOnly, "files"));
        var recNew = await FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(sumNew, CancellationToken.None);
        Assert.NotNull(recNew);
        Assert.Equal(BackupReconciliationStatus.Verified, recNew!.ReconciliationStatus);

        // Case 3: manifest.json has 1 valid entry + 1 corrupt/unparseable entry -> ManifestReadFailed (NEVER Verified!)
        string snapPartial = Path.Combine(_tempRoot, "v132_p203_partial_corrupt");
        string filesPartial = Path.Combine(snapPartial, "files");
        Directory.CreateDirectory(filesPartial);
        string f2 = Path.Combine(filesPartial, "b.html");
        File.WriteAllText(f2, "ORIG_B_16_BYTES!", new UTF8Encoding(false));
        string sha2 = FtpTransferEngine.ComputeFileSha256Strict(f2);
        string partialManifest = Path.Combine(snapPartial, "manifest.json");
        string partialJson = "{\"entries\":[{\"remotePath\":\"/b.html\",\"relativeBackupPath\":\"files/b.html\",\"remoteSize\":16,\"sha256\":\"" + sha2 + "\"},{\"remotePath\":\"\"}]}";
        File.WriteAllText(partialManifest, partialJson, new UTF8Encoding(false));
        var snaps2 = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        snaps2["/b.html"] = new BackupFileSnapshot("/b.html", true, 16, DateTime.UtcNow, f2, "files/b.html", sha2, false);
        var sum2 = new UploadBackupSummary(true, snapPartial, 1, 1, 0, 0, 16, false, false, false, null, snaps2, partialManifest, filesPartial);
        var recPartial = await FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(sum2, CancellationToken.None);
        Assert.NotNull(recPartial);
        Assert.Equal(BackupReconciliationStatus.ManifestReadFailed, recPartial!.ReconciliationStatus);
        Assert.False(string.IsNullOrWhiteSpace(recPartial.ReconciliationNote));
    }

    [Fact]
    public async Task ReconcileBackupSummaryWithLiveFilesAsync_ReportsBackupIntegrityFailedAndCountWhenBackupFileIsMissingOrTampered()
    {
        // P2-04 (v1.3.2):
        // 2 files backed up; 1 file is tampered/corrupted on disk -> MUST return BackupIntegrityFailed with BackedUpCount=1 & CorruptedOrMissingCount=1 (NEVER Verified!)
        string snapDir = Path.Combine(_tempRoot, "v132_p204_tampered");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string fGood = Path.Combine(filesDir, "good.html");
        string fBad = Path.Combine(filesDir, "bad.html");
        File.WriteAllText(fGood, "GOOD_CONTENT_16!", new UTF8Encoding(false));
        File.WriteAllText(fBad, "ORIG_CONTENT_16!", new UTF8Encoding(false));
        string shaGood = FtpTransferEngine.ComputeFileSha256Strict(fGood);
        string shaBad = FtpTransferEngine.ComputeFileSha256Strict(fBad);

        var conn = new FtpConnectionInfo("prod.example.jp", 21, "deploy", "pw", EncryptionOption.ExplicitFtps);
        var snaps = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        snaps["/good.html"] = new BackupFileSnapshot("/good.html", true, 16, DateTime.UtcNow, fGood, "files/good.html", shaGood, false);
        snaps["/bad.html"] = new BackupFileSnapshot("/bad.html", true, 16, DateTime.UtcNow, fBad, "files/bad.html", shaBad, false);
        FtpTransferEngine.WriteBackupManifestStrict(snapDir, conn, conn.Host, "/", snaps, new object());

        // Tamper with fBad after backup!
        File.WriteAllText(fBad, "TAMPERED_BYTE16!", new UTF8Encoding(false));

        var sum = new UploadBackupSummary(true, snapDir, 2, 2, 0, 0, 32, false, false, false, null, snaps, Path.Combine(snapDir, "manifest.json"), filesDir);
        var reconciled = await FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(sum, CancellationToken.None);

        Assert.NotNull(reconciled);
        Assert.Equal(BackupReconciliationStatus.BackupIntegrityFailed, reconciled!.ReconciliationStatus);
        Assert.Equal(1, reconciled.BackedUpCount);
        Assert.Equal(1, reconciled.CorruptedOrMissingCount);
        Assert.False(string.IsNullOrWhiteSpace(reconciled.ReconciliationNote));
    }

    [Fact]
    public async Task ReconcileBackupSummaryWithLiveFilesAsync_DetectsMissingValidEntryInManifestEvenWhenPhysicalFilesAreIntact()
    {
        // P2-01 (v1.3.3):
        string snapDir = Path.Combine(_tempRoot, "v133_p201_missing_entry");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string fIndex = Path.Combine(filesDir, "index.php");
        string fConfig = Path.Combine(filesDir, "config.php");
        string fStyle = Path.Combine(filesDir, "style.css");
        File.WriteAllText(fIndex, "INDEX_CONTENT_16", new UTF8Encoding(false));
        File.WriteAllText(fConfig, "CONFIG_CONTENT16", new UTF8Encoding(false));
        File.WriteAllText(fStyle, "STYLE_CONTENT_16", new UTF8Encoding(false));

        string shaIndex = FtpTransferEngine.ComputeFileSha256Strict(fIndex);
        string shaConfig = FtpTransferEngine.ComputeFileSha256Strict(fConfig);
        string shaStyle = FtpTransferEngine.ComputeFileSha256Strict(fStyle);

        var conn = new FtpConnectionInfo("prod.example.jp", 21, "deploy", "pw", EncryptionOption.ExplicitFtps);
        var partialSnapsForDisk = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        partialSnapsForDisk["/index.php"] = new BackupFileSnapshot("/index.php", true, 16, DateTime.UtcNow, fIndex, "files/index.php", shaIndex, false);
        partialSnapsForDisk["/style.css"] = new BackupFileSnapshot("/style.css", true, 16, DateTime.UtcNow, fStyle, "files/style.css", shaStyle, false);
        FtpTransferEngine.WriteBackupManifestStrict(snapDir, conn, conn.Host, "/", partialSnapsForDisk, new object());

        var memSnaps = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        memSnaps["/index.php"] = partialSnapsForDisk["/index.php"];
        memSnaps["/config.php"] = new BackupFileSnapshot("/config.php", true, 16, DateTime.UtcNow, fConfig, "files/config.php", shaConfig, false);
        memSnaps["/style.css"] = partialSnapsForDisk["/style.css"];

        var sum = new UploadBackupSummary(true, snapDir, 3, 3, 0, 0, 48, false, false, false, null, memSnaps, Path.Combine(snapDir, "manifest.json"), filesDir);
        var rec = await FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(sum, CancellationToken.None);

        Assert.NotNull(rec);
        Assert.Equal(BackupReconciliationStatus.ManifestIncomplete, rec!.ReconciliationStatus);
        Assert.Equal(3, rec.BackedUpCount);
        Assert.Equal(0, rec.CorruptedOrMissingCount);
        Assert.Equal(1, rec.MissingManifestEntryCount);
        Assert.False(string.IsNullOrWhiteSpace(rec.ReconciliationNote));
    }

    [Fact]
    public void ServerProtectionHelper_DistinguishesUnsetRemoteWorkspaceRootFromExplicitRootSlashAcrossAllModes()
    {
        // P2-02 (v1.3.3):
        string localFile = Path.Combine(_tempRoot, "v133_p202_test.txt");
        File.WriteAllText(localFile, "DATA");
        var conn = new FtpConnectionInfo("prod.example.jp", 22, "deploy", "pw", EncryptionOption.Sftp);

        var ctxUnrestricted = ServerProtectionHelper.BuildActiveServerContext("s1", conn, new FtpBookmark
        {
            Name = "Unrestricted", Host = conn.Host, InitialRemoteDir = "/",
            RemoteWorkspaceMode = WorkspaceBoundaryMode.Unrestricted, RemoteWorkspaceRoot = ""
        });
        var resUnrestricted = ServerProtectionHelper.ValidateWorkspacePaths(ctxUnrestricted, new[] { localFile }, "/anything");
        Assert.True(resUnrestricted.IsAllowed);
        Assert.False(resUnrestricted.RequiresWarning);
        Assert.False(resUnrestricted.IsBlocked);

        var ctxWarnUnset = ServerProtectionHelper.BuildActiveServerContext("s2", conn, new FtpBookmark
        {
            Name = "WarnUnset", Host = conn.Host, InitialRemoteDir = "/",
            RemoteWorkspaceMode = WorkspaceBoundaryMode.Warn, RemoteWorkspaceRoot = ""
        });
        var resWarnUnset = ServerProtectionHelper.ValidateWorkspacePaths(ctxWarnUnset, new[] { localFile }, "/anything");
        Assert.True(resWarnUnset.IsAllowed);
        Assert.True(resWarnUnset.RequiresWarning);
        Assert.True(resWarnUnset.MissingRemoteWorkspaceConfig);

        var ctxBlockUnset = ServerProtectionHelper.BuildActiveServerContext("s3", conn, new FtpBookmark
        {
            Name = "BlockUnset", Host = conn.Host, InitialRemoteDir = "/",
            RemoteWorkspaceMode = WorkspaceBoundaryMode.Block, RemoteWorkspaceRoot = ""
        });
        var resBlockUnset = ServerProtectionHelper.ValidateWorkspacePaths(ctxBlockUnset, new[] { localFile }, "/anything");
        Assert.False(resBlockUnset.IsAllowed);
        Assert.True(resBlockUnset.IsBlocked);
        Assert.True(resBlockUnset.MissingRemoteWorkspaceConfig);

        var ctxExplicitRoot = ServerProtectionHelper.BuildActiveServerContext("s4", conn, new FtpBookmark
        {
            Name = "ExplicitRoot", Host = conn.Host, InitialRemoteDir = "/",
            RemoteWorkspaceMode = WorkspaceBoundaryMode.Block, RemoteWorkspaceRoot = "/"
        });
        var resExplicitRoot = ServerProtectionHelper.ValidateWorkspacePaths(ctxExplicitRoot, new[] { localFile }, "/any/sub");
        Assert.True(resExplicitRoot.IsAllowed);
        Assert.False(resExplicitRoot.IsBlocked);
        Assert.False(resExplicitRoot.MissingRemoteWorkspaceConfig);

        var ctxHttpdocs = ServerProtectionHelper.BuildActiveServerContext("s5", conn, new FtpBookmark
        {
            Name = "Httpdocs", Host = conn.Host, InitialRemoteDir = "/",
            RemoteWorkspaceMode = WorkspaceBoundaryMode.Block, RemoteWorkspaceRoot = "/httpdocs"
        });
        Assert.True(ServerProtectionHelper.ValidateWorkspacePaths(ctxHttpdocs, new[] { localFile }, "/httpdocs/sub").IsAllowed);
        Assert.True(ServerProtectionHelper.ValidateWorkspacePaths(ctxHttpdocs, new[] { localFile }, "/other").IsBlocked);
    }

    [Fact]
    public void IniImportExport_PreservesUnsetVsExplicitRemoteWorkspaceRootAndFilenameCaseSensitivity()
    {
        // P2-02 & P2-03 (v1.3.3):
        string dir = Path.Combine(_tempRoot, "v133_ini_roundtrip");
        Directory.CreateDirectory(dir);

        var bmUnsetBlock = new FtpBookmark
        {
            Name = "UnsetRemoteBlock", Host = "unset.example.jp", Port = 21, User = "u1", Encryption = EncryptionOption.ExplicitFtps,
            InitialRemoteDir = "/", RemoteWorkspaceMode = WorkspaceBoundaryMode.Block, RemoteWorkspaceRoot = "",
            FilenameCaseSensitivity = FilenameCaseSensitivityMode.CaseInsensitive
        };
        bmUnsetBlock.Password = "Pw#123456";

        var bmExplicitSlash = new FtpBookmark
        {
            Name = "ExplicitRootSlash", Host = "slash.example.jp", Port = 21, User = "u2", Encryption = EncryptionOption.ExplicitFtps,
            InitialRemoteDir = "/", RemoteWorkspaceMode = WorkspaceBoundaryMode.Block, RemoteWorkspaceRoot = "/",
            FilenameCaseSensitivity = FilenameCaseSensitivityMode.CaseSensitive
        };
        bmExplicitSlash.Password = "Pw#123456";

        string iniPath = Path.Combine(dir, "v133.ini");
        var exp = FfftpIniMigrator.ExportToIni(iniPath, new List<FtpBookmark> { bmUnsetBlock, bmExplicitSlash }, includePasswords: true, masterPassword: "StrongMaster#2026");
        Assert.Equal(2, exp.ExportedCount);

        var imp = FfftpIniMigrator.ImportFromIni(iniPath, "StrongMaster#2026");
        Assert.Equal(2, imp.Bookmarks.Count);

        var rUnset = imp.Bookmarks.Single(b => b.Name == "UnsetRemoteBlock");
        Assert.Equal("", rUnset.RemoteWorkspaceRoot);
        Assert.Equal(WorkspaceBoundaryMode.Block, rUnset.RemoteWorkspaceMode);
        Assert.Equal(FilenameCaseSensitivityMode.CaseInsensitive, rUnset.FilenameCaseSensitivity);

        var rSlash = imp.Bookmarks.Single(b => b.Name == "ExplicitRootSlash");
        Assert.Equal("/", rSlash.RemoteWorkspaceRoot);
        Assert.Equal(WorkspaceBoundaryMode.Block, rSlash.RemoteWorkspaceMode);
        Assert.Equal(FilenameCaseSensitivityMode.CaseSensitive, rSlash.FilenameCaseSensitivity);
    }

    [Fact]
    public void DirectoryDiffEngine_ResolveCaseSensitivityDetailedHonorsPerBookmarkOverridesAndMarksAutoAsEstimated()
    {
        // P2-03 (v1.3.3):
        var sftpConn = new FtpConnectionInfo("win-sftp.example.jp", 22, "u", "p", EncryptionOption.Sftp);
        var winFtpConn = new FtpConnectionInfo("win-ftp.example.jp", 21, "u", "p", EncryptionOption.ExplicitFtps);
        var s3Conn = new FtpConnectionInfo("s3.amazonaws.com", 443, "k", "s", EncryptionOption.AmazonS3);

        var sftpAuto = DirectoryDiffEngine.ResolveCaseSensitivityDetailed(FilenameCaseSensitivityMode.Auto, sftpConn);
        Assert.True(sftpAuto.CaseSensitive);
        Assert.True(sftpAuto.IsEstimated);

        var sftpWinOverride = DirectoryDiffEngine.ResolveCaseSensitivityDetailed(FilenameCaseSensitivityMode.CaseInsensitive, sftpConn);
        Assert.False(sftpWinOverride.CaseSensitive);
        Assert.False(sftpWinOverride.IsEstimated);

        var ftpWinAuto = DirectoryDiffEngine.ResolveCaseSensitivityDetailed(FilenameCaseSensitivityMode.Auto, winFtpConn, "Windows_NT");
        Assert.False(ftpWinAuto.CaseSensitive);
        Assert.True(ftpWinAuto.IsEstimated);

        var ftpWinExplicitCs = DirectoryDiffEngine.ResolveCaseSensitivityDetailed(FilenameCaseSensitivityMode.CaseSensitive, winFtpConn, "Windows_NT");
        Assert.True(ftpWinExplicitCs.CaseSensitive);
        Assert.False(ftpWinExplicitCs.IsEstimated);

        var s3Auto = DirectoryDiffEngine.ResolveCaseSensitivityDetailed(FilenameCaseSensitivityMode.Auto, s3Conn);
        Assert.True(s3Auto.CaseSensitive);
        Assert.False(s3Auto.IsEstimated);

        DateTime ts = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
        var diffWinSftp = DirectoryDiffEngine.Compare(
            new[] { new DiffEntryInput("Index.php", "/l/Index.php", false, false, 2048, ts, true) },
            new[] { new DiffEntryInput("index.php", "/r/index.php", false, false, 2048, ts, true) },
            caseSensitive: sftpWinOverride.CaseSensitive,
            isCaseSensitivityEstimated: sftpWinOverride.IsEstimated);
        Assert.Equal(FileDiffStatus.SizeAndTimeMatch, diffWinSftp.ByKey["Index.php"].Status);
        Assert.False(diffWinSftp.Summary.IsCaseSensitivityEstimated);
    }

    [Fact]
    public async Task ReconcileBackupSummaryWithLiveFilesAsync_DetectsManifestMismatchWhenDiskEntryContradictsIntactMemoryFile()
    {
        // P2-01 (v1.4.0):
        string snapDir = Path.Combine(_tempRoot, "v140_p201_manifest_mismatch");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string fMain = Path.Combine(filesDir, "index.php");
        File.WriteAllText(fMain, "INTACT_FILE_16B!", new UTF8Encoding(false));
        string realSha = FtpTransferEngine.ComputeFileSha256Strict(fMain);

        string manifestPath = Path.Combine(snapDir, "manifest.json");
        string wrongSha = new string('0', 64);
        string mismatchJson = "{\"entries\":[{\"remotePath\":\"/index.php\",\"relativeBackupPath\":\"files/index.php\",\"remoteSize\":16,\"sha256\":\"" + wrongSha + "\"}]}";
        File.WriteAllText(manifestPath, mismatchJson, new UTF8Encoding(false));

        var memSnaps = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        memSnaps["/index.php"] = new BackupFileSnapshot("/index.php", true, 16, DateTime.UtcNow, fMain, "files/index.php", realSha, false);

        var sum = new UploadBackupSummary(true, snapDir, 1, 1, 0, 0, 16, false, false, false, null, memSnaps, manifestPath, filesDir);
        var rec = await FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(sum, CancellationToken.None);

        Assert.NotNull(rec);
        Assert.Equal(BackupReconciliationStatus.ManifestMismatch, rec!.ReconciliationStatus);
        Assert.Equal(1, rec.BackedUpCount);
        Assert.Equal(0, rec.CorruptedOrMissingCount);
        Assert.Equal(1, rec.MismatchedManifestEntryCount);
        Assert.False(string.IsNullOrWhiteSpace(rec.ReconciliationNote));
    }

    [Fact]
    public void BookmarkWorkspaceMigration_LocksProtectedRootsIndependentlyOfSubsequentInitialFolderEdits()
    {
        // P2-02 (v1.4.0):
        string dir = Path.Combine(_tempRoot, "v140_p202_migration");
        string origLocal = Path.Combine(dir, "OrigProject");
        string otherLocal = Path.Combine(dir, "OtherProject");
        Directory.CreateDirectory(origLocal);
        Directory.CreateDirectory(otherLocal);
        string origFile = Path.Combine(origLocal, "index.html");
        string otherFile = Path.Combine(otherLocal, "wrong.html");
        File.WriteAllText(origFile, "OK");
        File.WriteAllText(otherFile, "WRONG");

        string? prevOverride = BookmarkManager.DirectoryOverride;
        BookmarkManager.DirectoryOverride = dir;
        try
        {
            string legacyJson = "[{\"Name\":\"LegacyProtected\",\"Host\":\"prod.example.jp\",\"Port\":22,\"User\":\"deploy\"," +
                "\"LocalDir\":" + System.Text.Json.JsonSerializer.Serialize(origLocal) + "," +
                "\"InitialRemoteDir\":\"/httpdocs\"," +
                "\"LocalWorkspaceMode\":\"Block\",\"RemoteWorkspaceMode\":\"Block\"}]";
            File.WriteAllText(BookmarkManager.FilePath, legacyJson, new UTF8Encoding(false));

            var loaded = BookmarkManager.Load();
            Assert.Single(loaded);
            var bm = loaded[0];
            Assert.True(bm.WorkspaceRootsExplicitlyConfigured);
            Assert.Contains(origLocal, bm.AllowedLocalWorkspaceDirs);
            Assert.Equal("/httpdocs", bm.RemoteWorkspaceRoot);

            bm.LocalDir = otherLocal;
            bm.InitialRemoteDir = "/admin";

            var conn = new FtpConnectionInfo(bm.Host, bm.Port, bm.User, "pw", EncryptionOption.Sftp);
            var ctx = ServerProtectionHelper.BuildActiveServerContext("s-mig", conn, bm);

            Assert.True(ServerProtectionHelper.ValidateWorkspacePaths(ctx, new[] { origFile }, "/httpdocs/sub").IsAllowed);
            Assert.True(ServerProtectionHelper.ValidateWorkspacePaths(ctx, new[] { otherFile }, "/httpdocs").IsBlocked);
            Assert.True(ServerProtectionHelper.ValidateWorkspacePaths(ctx, new[] { origFile }, "/admin").IsBlocked);
        }
        finally
        {
            BookmarkManager.DirectoryOverride = prevOverride;
        }
    }

    [Fact]
    public void DirectoryDiffEngine_AmazonS3AlwaysEnforcesCaseSensitiveComparisonEvenWhenBookmarkRequestsCaseInsensitive()
    {
        // P2-03 (v1.4.0):
        var s3Conn = new FtpConnectionInfo("s3.amazonaws.com", 443, "key", "secret", EncryptionOption.AmazonS3, S3Bucket: "prod-bucket");
        var res = DirectoryDiffEngine.ResolveCaseSensitivityDetailed(FilenameCaseSensitivityMode.CaseInsensitive, s3Conn);
        Assert.True(res.CaseSensitive);
        Assert.False(res.IsEstimated);
        Assert.Equal("s3_always_case_sensitive", res.ReasonCode);

        DateTime ts = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
        var diff = DirectoryDiffEngine.Compare(
            new[] { new DiffEntryInput("Index.php", "/l/Index.php", false, false, 2048, ts, true) },
            new[] { new DiffEntryInput("index.php", "/r/index.php", false, false, 2048, ts, true) },
            caseSensitive: res.CaseSensitive,
            isCaseSensitivityEstimated: res.IsEstimated);
        Assert.Equal(FileDiffStatus.LocalOnly, diff.ByKey["Index.php"].Status);
        Assert.Equal(FileDiffStatus.RemoteOnly, diff.ByKey["index.php"].Status);
        Assert.Equal(0, diff.Summary.MatchCount);
    }

    [Fact]
    public void ServerProtectionHelper_FormatTransferSettingsSummaryReflectsBackupConflictsFiltersWorkersAndArchiveMode()
    {
        // v1.4.0 UI/UX:
        var conn = new FtpConnectionInfo("prod.example.jp", 22, "deploy", "pw", EncryptionOption.Sftp);
        var prodReqBkCtx = ServerProtectionHelper.BuildActiveServerContext("s1", conn, new FtpBookmark
        {
            Name = "Prod", Host = conn.Host, RequireUploadBackupOnOverwrite = true
        });

        var (warnText, hasWarn) = ServerProtectionHelper.FormatTransferSettingsSummary(
            uploadBackupEnabled: false, uploadBackupDir: "", workers: 5, skipSameSize: true,
            folderFilterEnabled: true, filterFolders: "css/js", archiveMode: RemoteOldFileArchiveMode.MoveToTrashDir,
            activeCtx: prodReqBkCtx, LocalizationManager.T);
        Assert.True(hasWarn);
        Assert.Contains("5", warnText);
        Assert.Contains("css/js", warnText);

        var (okText, okWarn) = ServerProtectionHelper.FormatTransferSettingsSummary(
            uploadBackupEnabled: true, uploadBackupDir: _tempRoot, workers: 8, skipSameSize: false,
            folderFilterEnabled: false, filterFolders: "", archiveMode: RemoteOldFileArchiveMode.Off,
            activeCtx: prodReqBkCtx, LocalizationManager.T);
        Assert.False(okWarn);
        Assert.Contains("8", okText);
    }

    [Fact]
    public void AppSettings_PersistsAndRestoresV140UiLayoutStatesWithLegacyBackwardCompatibility()
    {
        // v1.4.0 UI/UX:
        string legacyJson = "{\"SettingsVersion\":3,\"ThemeName\":\"Dark\",\"LanguageCode\":\"en\",\"EnableUploadBackup\":true,\"UploadBackupDir\":\"/tmp/bk\"}";
        var parsedLegacy = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(legacyJson);
        Assert.NotNull(parsedLegacy);
        Assert.True(parsedLegacy!.EnableUploadBackup);
        Assert.Equal("/tmp/bk", parsedLegacy.UploadBackupDir);
        Assert.False(parsedLegacy.ExpandTransferSettings);
        Assert.False(parsedLegacy.CollapseBottomLogPanel);
        Assert.False(parsedLegacy.ExpandDiffLegendDetails);
        Assert.Equal(190, parsedLegacy.BottomPanelHeight);

        parsedLegacy.ExpandTransferSettings = true;
        parsedLegacy.CollapseBottomLogPanel = true;
        parsedLegacy.ExpandDiffLegendDetails = true;
        parsedLegacy.BottomPanelHeight = 240;
        string saved = System.Text.Json.JsonSerializer.Serialize(parsedLegacy);
        var restored = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(saved);
        Assert.NotNull(restored);
        Assert.True(restored!.ExpandTransferSettings);
        Assert.True(restored.CollapseBottomLogPanel);
        Assert.True(restored.ExpandDiffLegendDetails);
        Assert.Equal(240, restored.BottomPanelHeight);
    }

    [Fact]
    public async Task ReconcileBackupSummaryWithLiveFilesAsync_DetectsManifestRelativePathMismatchWhenMemoryFileIntact()
    {
        // P2-01 (v1.4.1): Disk manifest points to a non-existent relativeBackupPath while memory snapshot's physical file IS intact -> ManifestMismatch!
        string snapDir = Path.Combine(_tempRoot, "v141_p201_path_mismatch");
        string filesDir = Path.Combine(snapDir, "files");
        Directory.CreateDirectory(filesDir);
        string fMain = Path.Combine(filesDir, "style.css");
        File.WriteAllText(fMain, "CSS_CONTENT_16B!", new UTF8Encoding(false));
        string realSha = FtpTransferEngine.ComputeFileSha256Strict(fMain);

        string manifestPath = Path.Combine(snapDir, "manifest.json");
        string wrongPathJson = "{\"entries\":[{\"remotePath\":\"/style.css\",\"relativeBackupPath\":\"files/wrong_name.css\",\"remoteSize\":16,\"sha256\":\"" + realSha + "\"}]}";
        File.WriteAllText(manifestPath, wrongPathJson, new UTF8Encoding(false));

        var memSnaps = new System.Collections.Concurrent.ConcurrentDictionary<string, BackupFileSnapshot>(StringComparer.Ordinal);
        memSnaps["/style.css"] = new BackupFileSnapshot("/style.css", true, 16, DateTime.UtcNow, fMain, "files/style.css", realSha, false);

        var sum = new UploadBackupSummary(true, snapDir, 1, 1, 0, 0, 16, false, false, false, null, memSnaps, manifestPath, filesDir);
        var rec = await FtpTransferEngine.ReconcileBackupSummaryWithLiveFilesAsync(sum, CancellationToken.None);

        Assert.NotNull(rec);
        Assert.Equal(BackupReconciliationStatus.ManifestMismatch, rec!.ReconciliationStatus);
        Assert.Equal(1, rec.BackedUpCount);
        Assert.Equal(1, rec.MismatchedManifestEntryCount);
    }

    [Fact]
    public void BookmarkManager_SubsequentNormalSavePreservesExplicitWorkspaceRootsWithoutReImportingLegacyLocalDir()
    {
        // P2-02 (v1.4.1): End-to-end persistence via UpsertAtomic & Load verifies migrated protected roots survive normal bookmark saves
        string dir = Path.Combine(_tempRoot, "v141_p202_upsert");
        string origLocal = Path.Combine(dir, "SiteOrig");
        string newLocal = Path.Combine(dir, "SiteOther");
        Directory.CreateDirectory(origLocal); Directory.CreateDirectory(newLocal);
        string origFile = Path.Combine(origLocal, "a.html");
        string newFile = Path.Combine(newLocal, "b.html");
        File.WriteAllText(origFile, "A"); File.WriteAllText(newFile, "B");

        string? prevOverride = BookmarkManager.DirectoryOverride;
        BookmarkManager.DirectoryOverride = dir;
        try
        {
            string legacyJson = "[{\"Name\":\"ProdSite\",\"Host\":\"prod.example.jp\",\"Port\":22,\"User\":\"deploy\"," +
                "\"LocalDir\":" + System.Text.Json.JsonSerializer.Serialize(origLocal) + "," +
                "\"InitialRemoteDir\":\"/www/prod\",\"LocalWorkspaceMode\":\"Block\",\"RemoteWorkspaceMode\":\"Block\"}]";
            File.WriteAllText(BookmarkManager.FilePath, legacyJson, new UTF8Encoding(false));

            var firstLoad = BookmarkManager.Load();
            Assert.Single(firstLoad);
            var edited = firstLoad[0];
            edited.LocalDir = newLocal;
            edited.InitialRemoteDir = "/www/other";
            BookmarkManager.UpsertAtomic(edited);

            var secondLoad = BookmarkManager.Load();
            Assert.Single(secondLoad);
            var persisted = secondLoad[0];
            Assert.True(persisted.WorkspaceRootsExplicitlyConfigured);
            Assert.Equal("/www/prod", persisted.RemoteWorkspaceRoot);
            Assert.Contains(origLocal, persisted.AllowedLocalWorkspaceDirs);
            Assert.DoesNotContain(newLocal, persisted.AllowedLocalWorkspaceDirs);

            var conn = new FtpConnectionInfo(persisted.Host, persisted.Port, persisted.User, "pw", EncryptionOption.Sftp);
            var ctx = ServerProtectionHelper.BuildActiveServerContext("s-rt", conn, persisted);
            Assert.True(ServerProtectionHelper.ValidateWorkspacePaths(ctx, new[] { origFile }, "/www/prod/sub").IsAllowed);
            Assert.True(ServerProtectionHelper.ValidateWorkspacePaths(ctx, new[] { newFile }, "/www/prod").IsBlocked);
            Assert.True(ServerProtectionHelper.ValidateWorkspacePaths(ctx, new[] { origFile }, "/www/other").IsBlocked);
        }
        finally
        {
            BookmarkManager.DirectoryOverride = prevOverride;
        }
    }

    [Fact]
    public void ServerProtectionHelper_FormatTransferSettingsSummaryShowsArchiveModesAndMissingDirWarning()
    {
        // v1.4.1 UI/UX: Backup ON with empty dir triggers HasCriticalWarning; Rename archive & long filter truncation formatted cleanly
        var (text1, warn1) = ServerProtectionHelper.FormatTransferSettingsSummary(
            uploadBackupEnabled: true, uploadBackupDir: "", workers: 4, skipSameSize: true,
            folderFilterEnabled: true, filterFolders: "very_long_folder_name_0123456789_abc",
            archiveMode: RemoteOldFileArchiveMode.RenameInPlace, activeCtx: null, LocalizationManager.T);
        Assert.True(warn1);
        Assert.Contains("4", text1);
        Assert.Contains("…", text1);
    }

    [Fact]
    public void ServerProtectionHelper_UnsavedFlagRemainsTrueWhenBookmarkPersistIsCanceledOrFails()
    {
        // P2-01 (v1.4.2):
        Assert.True(ServerProtectionHelper.ResolveUnsavedFlagAfterBookmarkSave(currentUnsavedFlag: true, bookmarkPersistSucceeded: false));
        Assert.False(ServerProtectionHelper.ResolveUnsavedFlagAfterBookmarkSave(currentUnsavedFlag: true, bookmarkPersistSucceeded: true));
        Assert.False(ServerProtectionHelper.ResolveUnsavedFlagAfterBookmarkSave(currentUnsavedFlag: false, bookmarkPersistSucceeded: false));
    }

    [Fact]
    public async Task FtpTransferEngine_EvaluatePendingRecoveryBadgeAsync_RunsOffCallerGuiThreadWithoutBlocking()
    {
        // P2-02 (v1.4.2):
        int callerThreadId = Environment.CurrentManagedThreadId;
        int workerThreadId = -1;
        using var entered = new ManualResetEventSlim(false);
        using var allowFinish = new ManualResetEventSlim(false);

        var prevCtx = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new RecordingSingleThreadSyncContext());
        try
        {
            Task<PendingRecoveryBadgeState> task = FtpTransferEngine.EvaluatePendingRecoveryBadgeAsync(() =>
            {
                workerThreadId = Environment.CurrentManagedThreadId;
                entered.Set();
                Assert.True(allowFinish.Wait(TimeSpan.FromSeconds(5)));
                return 3;
            });

            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(task.IsCompleted);
            allowFinish.Set();

            var state = await task;
            Assert.Equal(PendingRecoveryCheckStatus.Loaded, state.Status);
            Assert.Equal(3, state.Count);
            Assert.NotEqual(-1, workerThreadId);
            Assert.NotEqual(callerThreadId, workerThreadId);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevCtx);
        }
    }

    [Fact]
    public async Task FtpTransferEngine_EvaluatePendingRecoveryBadgeAsync_DistinguishesCheckFailureFromZeroPending()
    {
        // P2-02 (v1.4.2):
        var failedState = await FtpTransferEngine.EvaluatePendingRecoveryBadgeAsync(
            () => throw new TimeoutException("Recovery journal lock timed out"));
        Assert.Equal(PendingRecoveryCheckStatus.Failed, failedState.Status);
        Assert.Equal(0, failedState.Count);
        Assert.False(string.IsNullOrWhiteSpace(failedState.ErrorMessage));

        var zeroState = await FtpTransferEngine.EvaluatePendingRecoveryBadgeAsync(() => 0);
        Assert.Equal(PendingRecoveryCheckStatus.Loaded, zeroState.Status);
        Assert.Equal(0, zeroState.Count);
        Assert.Null(zeroState.ErrorMessage);
    }

    [Fact]
    public void ServerProtectionHelper_BottomSplitDistanceRestoresSavedHeightAndScalesCollapsedHeightForHighDpi()
    {
        // P2-03 (v1.4.2):
        int totalH = 900;
        int sw = 5;
        int saved280 = 280;
        int dist280 = ServerProtectionHelper.ComputeRestoredBottomSplitterDistance(totalH, sw, saved280);
        Assert.Equal(totalH - sw - saved280, dist280);

        int distClampedSmall = ServerProtectionHelper.ComputeRestoredBottomSplitterDistance(totalH, sw, savedBottomHeight: 40, minTopHeight: 160, minBottomHeight: 110);
        Assert.Equal(totalH - sw - 110, distClampedSmall);

        int distClampedLarge = ServerProtectionHelper.ComputeRestoredBottomSplitterDistance(totalH, sw, savedBottomHeight: 850, minTopHeight: 160, minBottomHeight: 110);
        Assert.Equal(160, distClampedLarge);

        int h100 = ServerProtectionHelper.ComputeCollapsedBottomHeaderHeight(14, 28, dpiScale: 1.0f);
        int h150 = ServerProtectionHelper.ComputeCollapsedBottomHeaderHeight(21, 42, dpiScale: 1.5f);
        int h200 = ServerProtectionHelper.ComputeCollapsedBottomHeaderHeight(28, 56, dpiScale: 2.0f);
        Assert.True(h100 >= 46);
        Assert.True(h150 >= 75);
        Assert.True(h200 >= 100);
        Assert.True(h200 > h150 && h150 > h100);
    }

    [Fact]
    public void ServerProtectionHelper_SelectReadableForegroundHexGuaranteesWcagContrastForAnyArbitraryAccentColor()
    {
        // P2-04 (v1.4.2):
        string[] testBgColors = { "#FFFF00", "#FFFFFF", "#000000", "#0A1030", "#DC2626", "#D97706", "#16A34A", "#2563EB", "#FACC15", "#00FFFF", "#E5E7EB" };
        foreach (string bg in testBgColors)
        {
            string fg = ServerProtectionHelper.SelectReadableForegroundHex(bg);
            double ratio = ServerProtectionHelper.ComputeContrastRatio(bg, fg);
            Assert.True(ratio >= 4.5, $"Contrast ratio too low for bg={bg}, fg={fg}: {ratio:F2}");
        }
        Assert.Equal("#111827", ServerProtectionHelper.SelectReadableForegroundHex("#FFFF00"));
        Assert.Equal("#FFFFFF", ServerProtectionHelper.SelectReadableForegroundHex("#0A1030"));
    }

    [Fact]
    public void ServerProtectionHelper_LongHostAndPathSessionFormattingPreservesAllCriticalIdentifiersWithoutSecrets()
    {
        // P2-04 (v1.4.2):
        string longHost = "very-long-production-cluster-node-01.ap-northeast-1.enterprise.example.co.jp";
        string longBm = "【本番】コーポレート公式サイト＆EC基盤メインサーバー環境";
        var conn = new FtpConnectionInfo(longHost, 22, "enterprise_deploy_svc", "TOP_SECRET_PW", EncryptionOption.Sftp);
        var ctx = ServerProtectionHelper.BuildActiveServerContext("sess-long", conn, new FtpBookmark
        {
            Name = longBm, Host = longHost, Port = 22, User = "enterprise_deploy_svc",
            Environment = ServerEnvironmentKind.Production,
            AccentColorHex = "#FFFF00",
            ProtectionLevel = ServerProtectionLevel.StrictConfirm,
            RequireUploadBackupOnOverwrite = true
        });
        string badge = ServerProtectionHelper.FormatSessionBadgeText(ctx, LocalizationManager.T);
        Assert.Contains(longBm, badge);
        Assert.Contains(longHost, badge);
        Assert.DoesNotContain("TOP_SECRET_PW", badge);
    }

    [Fact]
    public async Task FtpTransferEngine_GetPendingRecoveryEntriesAsync_RunsOffCallerGuiThreadAndReturnsEmptyWhenDisconnected()
    {
        // P2-01 (v1.4.3): Verify GetPendingRecoveryEntriesAsync executes off caller thread without blocking UI SynchronizationContext
        int callerThreadId = Environment.CurrentManagedThreadId;
        int workerThreadId = -1;
        await using var engine = new FtpTransferEngine();

        var prevCtx = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new RecordingSingleThreadSyncContext());
        try
        {
            var list = await engine.GetPendingRecoveryEntriesAsync();
            Assert.Empty(list);

            var check = await FtpTransferEngine.EvaluatePendingRecoveryBadgeAsync(() =>
            {
                workerThreadId = Environment.CurrentManagedThreadId;
                return engine.GetPendingRecoveryEntries().Count;
            });
            Assert.Equal(PendingRecoveryCheckStatus.Loaded, check.Status);
            Assert.Equal(0, check.Count);
            Assert.NotEqual(-1, workerThreadId);
            Assert.NotEqual(callerThreadId, workerThreadId);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevCtx);
        }
    }

    [Fact]
    public void ServerProtectionHelper_SelectReadableForegroundHexGuaranteesWcag45AcrossEntire256GrayScaleAndMidTones()
    {
        // P2-02 (v1.4.3): Exhaustively verify ALL 256 grayscale colors (including #777777, #7B7B7B, #808080)
        // AND saturated mid-tones ALWAYS achieve WCAG >= 4.5:1!
        for (int v = 0; v <= 255; v++)
        {
            string bg = $"#{v:X2}{v:X2}{v:X2}";
            string fg = ServerProtectionHelper.SelectReadableForegroundHex(bg);
            double ratio = ServerProtectionHelper.ComputeContrastRatio(bg, fg);
            Assert.True(ratio >= 4.5, $"WCAG contrast failed for {bg}: fg={fg}, ratio={ratio:F3}");
        }

        foreach (string mid in new[] { "#777777", "#7B7B7B", "#808080", "#888888", "#767676", "#FF8000", "#0088AA", "#AA44CC" })
        {
            string fg = ServerProtectionHelper.SelectReadableForegroundHex(mid);
            double ratio = ServerProtectionHelper.ComputeContrastRatio(mid, fg);
            Assert.True(ratio >= 4.5, $"Mid-tone WCAG contrast failed for {mid}: fg={fg}, ratio={ratio:F3}");
        }
        // Specifically confirm #7B7B7B falls back to #000000 (4.96:1) since neither #FFFFFF (4.23) nor #111827 (4.19) meets 4.5:1
        Assert.Equal("#000000", ServerProtectionHelper.SelectReadableForegroundHex("#7B7B7B"));
    }

    [Fact]
    public void AppSettings_NormalizeBottomPanelHeightPreservesFull100To600RangeWithoutShrinkingOnReload()
    {
        // P2-03 (v1.4.3): Value 550 saved on large monitor MUST remain 550 on reload (NOT truncated to 500!),
        // value 100 MUST remain 100 (NOT bumped to 110!), and invalid <=0 defaults to 190!
        Assert.Equal(550, AppSettings.NormalizeBottomPanelHeight(550));
        Assert.Equal(600, AppSettings.NormalizeBottomPanelHeight(600));
        Assert.Equal(600, AppSettings.NormalizeBottomPanelHeight(900));
        Assert.Equal(100, AppSettings.NormalizeBottomPanelHeight(100));
        Assert.Equal(100, AppSettings.NormalizeBottomPanelHeight(40));
        Assert.Equal(AppSettings.DefaultBottomPanelHeight, AppSettings.NormalizeBottomPanelHeight(0));
        Assert.Equal(AppSettings.DefaultBottomPanelHeight, AppSettings.NormalizeBottomPanelHeight(-50));

        // Verify viewport clamping on a small 700px window still computes valid splitter without altering the 550 preference
        int distLargeMonitor = ServerProtectionHelper.ComputeRestoredBottomSplitterDistance(totalHeight: 1200, splitterWidth: 5, savedBottomHeight: 550);
        Assert.Equal(1200 - 5 - 550, distLargeMonitor);
        int distSmallWindow = ServerProtectionHelper.ComputeRestoredBottomSplitterDistance(totalHeight: 700, splitterWidth: 5, savedBottomHeight: 550);
        Assert.True(distSmallWindow >= 160 && distSmallWindow <= 700 - 5 - 100);
    }

    [Fact]
    public void FtpTransferEngine_450MissingOrEmptyDetectionRecognizesProFtpdResponsesAndRejectsTransientOrPermissionErrors()
    {
        // v1.4.4: ProFTPD (Plesk) returns "450 No files found" / "450 /path: No such file or directory" for new/empty dirs!
        Assert.True(FtpTransferEngine.IsUnambiguousMissingOrEmpty450Message("No files found"));
        Assert.True(FtpTransferEngine.IsUnambiguousMissingOrEmpty450Message("/httpdocs/features: No such file or directory"));
        // P2-01 (v1.4.5): Ambiguous "cannot be listed" MUST NOT be treated as guaranteed path absence!
        Assert.False(FtpTransferEngine.IsUnambiguousMissingOrEmpty450Message("'/website_source/tests' cannot be listed"));
        Assert.True(FtpTransferEngine.IsMissingDirectoryListingCode(new RemoteProtocolRejectionException("450", "450 No files found")));

        Assert.False(FtpTransferEngine.IsUnambiguousMissingOrEmpty450Message("Temporarily unavailable"));
        Assert.False(FtpTransferEngine.IsUnambiguousMissingOrEmpty450Message("Permission denied"));
        Assert.False(FtpTransferEngine.IsUnambiguousMissingOrEmpty450Message("File busy"));
        Assert.False(FtpTransferEngine.IsMissingDirectoryListingCode(new RemoteProtocolRejectionException("450", "450 Temporarily unavailable")));

        var rej = Assert.Throws<RemoteProtocolRejectionException>(() =>
            FtpTransferEngine.ValidateAutoConnectListingOutcome(
                new[] { ("150", "Opening ASCII mode data connection"), ("450", "No files found") },
                "450", "No files found", itemCount: 0, isConnected: true, throwProtocolRejectionOn5xx: true));
        Assert.Equal("450", rej.StatusCode);
        Assert.True(FtpTransferEngine.IsMissingDirectoryListingCode(rej));
    }

    [Fact]
    public async Task CheckRemoteFileExistsThreeStateFtpCoreAsync_ReturnsNotFoundForNewFolderAndExistingEmptyFolderOnProFtpd()
    {
        // v1.4.4: Reproduces Plesk/ProFTPD failure!
        var stNewFolder = await FtpTransferEngine.CheckRemoteFileExistsThreeStateFtpCoreAsync(
            "/httpdocs/en/docs/compare-folders/index.html",
            supportsMlst: true,
            isManagedInternalTempFile: false,
            getObjectInfoAsync: (_, _) => Task.FromResult<FluentFTP.FtpListItem?>(null),
            directoryExistsAsync: (_, _) => Task.FromResult(false),
            fileExistsAsync: (_, _) => throw new RemoteProtocolRejectionException("450", "450 No files found"),
            getFileSizeAsync: (_, _) => Task.FromResult(-1L),
            listParentForExistenceAsync: (dir, _, _) =>
            {
                if (dir == "/httpdocs/en/docs/compare-folders")
                    throw new RemoteProtocolRejectionException("450", "450 No files found");
                if (dir == "/httpdocs/en/docs")
                    return Task.FromResult((new[] { new FluentFTP.FtpListItem { Name = "existing.html", Type = FluentFTP.FtpObjectType.File } }, false));
                throw new InvalidOperationException("Unexpected dir " + dir);
            },
            CancellationToken.None);
        Assert.Equal(RemoteFileExistence.NotFound, stNewFolder);

        var stEmptyExisting = await FtpTransferEngine.CheckRemoteFileExistsThreeStateFtpCoreAsync(
            "/website_source/tests/catalog.php",
            supportsMlst: true,
            isManagedInternalTempFile: false,
            getObjectInfoAsync: (_, _) => Task.FromResult<FluentFTP.FtpListItem?>(null),
            directoryExistsAsync: (_, _) => Task.FromResult(false),
            fileExistsAsync: (_, _) => Task.FromResult(false),
            getFileSizeAsync: (_, _) => Task.FromResult(-1L),
            listParentForExistenceAsync: (dir, _, _) =>
            {
                if (dir == "/website_source/tests")
                    throw new RemoteProtocolRejectionException("450", "450 No files found");
                if (dir == "/website_source")
                    return Task.FromResult((new[] { new FluentFTP.FtpListItem { Name = "tests", Type = FluentFTP.FtpObjectType.Directory } }, false));
                throw new InvalidOperationException("Unexpected dir " + dir);
            },
            CancellationToken.None);
        Assert.Equal(RemoteFileExistence.NotFound, stEmptyExisting);
    }

    [Fact]
    public async Task CheckRemoteFileExistsThreeStateFtpCoreAsync_HandlesConcurrentFolderCreationRaceAndStillBlocksSymlinks()
    {
        // v1.4.4:
        int childListCalls = 0;
        var stRace = await FtpTransferEngine.CheckRemoteFileExistsThreeStateFtpCoreAsync(
            "/httpdocs/features/index.php",
            supportsMlst: true,
            isManagedInternalTempFile: false,
            getObjectInfoAsync: (_, _) => Task.FromResult<FluentFTP.FtpListItem?>(null),
            directoryExistsAsync: (_, _) => Task.FromResult(false),
            fileExistsAsync: (_, _) => Task.FromResult(false),
            getFileSizeAsync: (_, _) => Task.FromResult(-1L),
            listParentForExistenceAsync: (dir, _, _) =>
            {
                if (dir == "/httpdocs/features")
                {
                    childListCalls++;
                    if (childListCalls == 1)
                        throw new RemoteProtocolRejectionException("550", "550 No such file or directory");
                    return Task.FromResult((Array.Empty<FluentFTP.FtpListItem>(), false));
                }
                if (dir == "/httpdocs")
                    return Task.FromResult((new[] { new FluentFTP.FtpListItem { Name = "features", Type = FluentFTP.FtpObjectType.Directory } }, false));
                throw new InvalidOperationException("Unexpected dir " + dir);
            },
            CancellationToken.None);
        Assert.Equal(RemoteFileExistence.NotFound, stRace);
        Assert.Equal(2, childListCalls);

        var stSymlink = await FtpTransferEngine.CheckRemoteFileExistsThreeStateFtpCoreAsync(
            "/httpdocs/features/index.php",
            supportsMlst: true,
            isManagedInternalTempFile: false,
            getObjectInfoAsync: (_, _) => Task.FromResult<FluentFTP.FtpListItem?>(null),
            directoryExistsAsync: (_, _) => Task.FromResult(false),
            fileExistsAsync: (_, _) => Task.FromResult(false),
            getFileSizeAsync: (_, _) => Task.FromResult(-1L),
            listParentForExistenceAsync: (dir, _, _) =>
            {
                if (dir == "/httpdocs/features")
                    throw new RemoteProtocolRejectionException("450", "450 No files found");
                if (dir == "/httpdocs")
                    return Task.FromResult((new[] { new FluentFTP.FtpListItem { Name = "features", Type = FluentFTP.FtpObjectType.Link } }, false));
                throw new InvalidOperationException("Unexpected dir " + dir);
            },
            CancellationToken.None);
        Assert.Equal(RemoteFileExistence.Unknown, stSymlink);
    }

    [Fact]
    public void ServerProtectionHelper_ComputeFailedListColumnWidthsFitsPathAndErrorCleanlyWithoutManualResize()
    {
        // v1.4.4:
        var (wDir, wPath, wErr, wTime) = ServerProtectionHelper.ComputeFailedListColumnWidths(
            clientWidth: 1400, measuredDirWidth: 50, measuredPathWidth: 340, measuredErrorWidth: 760, measuredTimeWidth: 82, dpiScale: 1.0f);
        Assert.True(wDir >= 52);
        Assert.True(wPath >= 340);
        Assert.True(wErr >= 760);
        Assert.True(wTime >= 82);
        Assert.Equal(1400 - 6, wDir + wPath + wErr + wTime);

        var (nDir, nPath, nErr, nTime) = ServerProtectionHelper.ComputeFailedListColumnWidths(
            clientWidth: 800, measuredDirWidth: 52, measuredPathWidth: 320, measuredErrorWidth: 850, measuredTimeWidth: 82, dpiScale: 1.0f);
        Assert.True(nPath >= 220);
        Assert.True(nErr >= 850);
        Assert.True(nDir >= 52 && nTime >= 78);
    }

    [Fact]
    public void FtpTransferEngine_ClassifyFtpListingResponseSeparatesEmptyMissingPermissionUnsupportedAndTransient()
    {
        // P2-01 (v1.4.5): Unified 6-state classification policy
        Assert.Equal(FtpListingResponseCategory.EmptyDirectory, FtpTransferEngine.ClassifyFtpListingResponse("550", "No files found."));
        Assert.Equal(FtpListingResponseCategory.EmptyDirectory, FtpTransferEngine.ClassifyFtpListingResponse("450", "No files found"));
        Assert.Equal(FtpListingResponseCategory.PathNotFound, FtpTransferEngine.ClassifyFtpListingResponse("550", "/httpdocs/newdir: No such file or directory"));
        Assert.Equal(FtpListingResponseCategory.PathNotFound, FtpTransferEngine.ClassifyFtpListingResponse("501", "501 No such directory."));
        Assert.Equal(FtpListingResponseCategory.PathNotFound, FtpTransferEngine.ClassifyFtpListingResponse("450", "/httpdocs/newdir: No such file or directory"));
        Assert.Equal(FtpListingResponseCategory.PermissionOrAccessDenied, FtpTransferEngine.ClassifyFtpListingResponse("550", "Permission denied."));
        Assert.Equal(FtpListingResponseCategory.PermissionOrAccessDenied, FtpTransferEngine.ClassifyFtpListingResponse("550", "Failed to open directory."));
        Assert.Equal(FtpListingResponseCategory.UnsupportedOrSyntax, FtpTransferEngine.ClassifyFtpListingResponse("502", "MLSD not implemented"));
        Assert.Equal(FtpListingResponseCategory.UnsupportedOrSyntax, FtpTransferEngine.ClassifyFtpListingResponse("501", "Option -a not supported"));
        Assert.Equal(FtpListingResponseCategory.TransientOrServerError, FtpTransferEngine.ClassifyFtpListingResponse("450", "Temporarily unavailable"));
        Assert.Equal(FtpListingResponseCategory.TransientOrServerError, FtpTransferEngine.ClassifyFtpListingResponse("425", "Can't open data connection."));
        Assert.Equal(FtpListingResponseCategory.Unknown, FtpTransferEngine.ClassifyFtpListingResponse("450", "'/dir' cannot be listed"));

        // IsMissingDirectoryListingCode MUST reject Permission denied & Unsupported syntax!
        Assert.False(FtpTransferEngine.IsMissingDirectoryListingCode(new RemoteProtocolRejectionException("550", "550 Permission denied.")));
        Assert.False(FtpTransferEngine.IsMissingDirectoryListingCode(new RemoteProtocolRejectionException("550", "550 Failed to open directory.")));
        Assert.False(FtpTransferEngine.IsMissingDirectoryListingCode(new RemoteProtocolRejectionException("501", "501 Option -a not supported")));
    }

    [Fact]
    public async Task CheckRemoteDirectoryExistsStrictlyFtpCoreAsync_ReturnsUnknownOnPermissionDeniedAndNotFoundOnlyWhenVerifiedMissing()
    {
        // P2-01 (v1.4.5):
        // Case 1: Parent dir throws 550 Permission denied -> MUST return Unknown (NEVER NotFound!)
        var stPerm = await FtpTransferEngine.CheckRemoteDirectoryExistsStrictlyFtpCoreAsync(
            "/restricted/sub",
            supportsMlst: true,
            directoryExistsAsync: (_, _) => Task.FromResult(false),
            fileExistsAsync: (_, _) => Task.FromResult(false),
            listParentForExistenceAsync: (_, _, _) => throw new RemoteProtocolRejectionException("550", "550 Permission denied."),
            CancellationToken.None);
        Assert.Equal(RemoteDirectoryExistence.Unknown, stPerm);

        // Case 2: Parent dir does not exist (550 No such directory) AND upper dir listing confirms parent absent -> NotFound!
        var stMissing = await FtpTransferEngine.CheckRemoteDirectoryExistsStrictlyFtpCoreAsync(
            "/httpdocs/new_parent/child",
            supportsMlst: true,
            directoryExistsAsync: (_, _) => Task.FromResult(false),
            fileExistsAsync: (_, _) => Task.FromResult(false),
            listParentForExistenceAsync: (dir, _, _) =>
            {
                if (dir == "/httpdocs/new_parent")
                    throw new RemoteProtocolRejectionException("550", "550 No such directory");
                if (dir == "/httpdocs")
                    return Task.FromResult((new[] { new FluentFTP.FtpListItem { Name = "index.html", Type = FluentFTP.FtpObjectType.File } }, false));
                throw new InvalidOperationException("Unexpected dir " + dir);
            },
            CancellationToken.None);
        Assert.Equal(RemoteDirectoryExistence.NotFound, stMissing);

        // Case 3: Parent dir returns ProFTPD "450 No files found" AND DirectoryExists(parent)==true -> NotFound!
        var stEmptyParent = await FtpTransferEngine.CheckRemoteDirectoryExistsStrictlyFtpCoreAsync(
            "/httpdocs/empty_dir/child",
            supportsMlst: true,
            directoryExistsAsync: (p, _) => Task.FromResult(p == "/httpdocs/empty_dir"),
            fileExistsAsync: (_, _) => Task.FromResult(false),
            listParentForExistenceAsync: (_, _, _) => throw new RemoteProtocolRejectionException("450", "450 No files found"),
            CancellationToken.None);
        Assert.Equal(RemoteDirectoryExistence.NotFound, stEmptyParent);
    }

    [Fact]
    public async Task ValidateAndFinalizeFtpListingOutcomeAsync_AcceptsProFtpdEmptyDir450OnlyWhenDirectoryExists()
    {
        // P2-02 (v1.4.5): Unified Connect / Browse / Chmod ProFTPD empty directory handling!
        // 1) Existing empty directory returning "450 No files found" -> DirectoryExists==true -> returns empty array cleanly!
        var emptyOk = await FtpTransferEngine.ValidateAndFinalizeFtpListingOutcomeAsync(
            "/httpdocs/empty",
            Array.Empty<FluentFTP.FtpListItem>(),
            () => FtpTransferEngine.ValidateAutoConnectListingOutcome(
                new[] { ("150", "Opening ASCII mode data connection"), ("450", "No files found") },
                "450", "No files found", itemCount: 0, isConnected: true, throwProtocolRejectionOn5xx: true),
            (_, _) => Task.FromResult(true),
            CancellationToken.None);
        Assert.Empty(emptyOk);

        // 2) Non-existent directory returning "450 No files found" -> DirectoryExists==false -> MUST throw!
        await Assert.ThrowsAsync<RemoteProtocolRejectionException>(() =>
            FtpTransferEngine.ValidateAndFinalizeFtpListingOutcomeAsync(
                "/httpdocs/missing",
                Array.Empty<FluentFTP.FtpListItem>(),
                () => FtpTransferEngine.ValidateAutoConnectListingOutcome(
                    new[] { ("150", "Opening ASCII mode data connection"), ("450", "No files found") },
                    "450", "No files found", itemCount: 0, isConnected: true, throwProtocolRejectionOn5xx: true),
                (_, _) => Task.FromResult(false),
                CancellationToken.None));

        // 3) Permission denied 550 MUST STILL throw even if DirectoryExists==true!
        await Assert.ThrowsAsync<RemoteProtocolRejectionException>(() =>
            FtpTransferEngine.ValidateAndFinalizeFtpListingOutcomeAsync(
                "/httpdocs/secret",
                Array.Empty<FluentFTP.FtpListItem>(),
                () => FtpTransferEngine.ValidateAutoConnectListingOutcome(
                    new[] { ("550", "Permission denied.") },
                    "550", "Permission denied.", itemCount: 0, isConnected: true, throwProtocolRejectionOn5xx: true),
                (_, _) => Task.FromResult(true),
                CancellationToken.None));
    }

    [Fact]
    public async Task EvaluateReadOnlyConnectRecoveryDeferralAsync_PreservesConnectionAndReportsFailedWhenJournalCheckThrows()
    {
        // P2-03 (v1.4.5):
        // 1) When recovery journal check throws or returns Failed in Read-Only mode, MUST NOT throw out of ConnectAsync!
        //    Returns (Deferred=true, State.Status=Failed) and logs warning so Read-Only connection & KeepAlive stay consistent!
        var logs = new List<string>();
        var (def1, st1) = await FtpTransferEngine.EvaluateReadOnlyConnectRecoveryDeferralAsync(
            _ => throw new TimeoutException("Journal lock timeout"),
            m => logs.Add(m),
            CancellationToken.None);
        Assert.True(def1);
        Assert.Equal(PendingRecoveryCheckStatus.Failed, st1.Status);
        Assert.Contains("Journal lock timeout", st1.ErrorMessage);
        Assert.NotEmpty(logs);

        // 2) When Loaded with Count > 0 -> Deferred=true, Loaded
        var (def2, st2) = await FtpTransferEngine.EvaluateReadOnlyConnectRecoveryDeferralAsync(
            _ => Task.FromResult(new PendingRecoveryBadgeState(PendingRecoveryCheckStatus.Loaded, 2)),
            m => logs.Add(m),
            CancellationToken.None);
        Assert.True(def2);
        Assert.Equal(PendingRecoveryCheckStatus.Loaded, st2.Status);
        Assert.Equal(2, st2.Count);

        // 3) When Loaded with Count == 0 -> Deferred=false, Loaded
        var (def3, st3) = await FtpTransferEngine.EvaluateReadOnlyConnectRecoveryDeferralAsync(
            _ => Task.FromResult(new PendingRecoveryBadgeState(PendingRecoveryCheckStatus.Loaded, 0)),
            m => logs.Add(m),
            CancellationToken.None);
        Assert.False(def3);
        Assert.Equal(PendingRecoveryCheckStatus.Loaded, st3.Status);
        Assert.Equal(0, st3.Count);
    }

    [Fact]
    public void TransferConcurrencyPolicy_Enforces16MaxForFtpSftpAnd32MaxForS3WebDavWith11PlusWarningAndThrottleDetection()
    {
        // v1.5.0:
        Assert.Equal(5, TransferConcurrencyPolicy.DefaultWorkers);
        Assert.Equal(32, TransferConcurrencyPolicy.GetMaxWorkersForProtocol(EncryptionOption.Auto));
        Assert.Equal(32, TransferConcurrencyPolicy.GetMaxWorkersForProtocol(EncryptionOption.ExplicitFtps));
        Assert.Equal(32, TransferConcurrencyPolicy.GetMaxWorkersForProtocol(EncryptionOption.Sftp));
        Assert.Equal(64, TransferConcurrencyPolicy.GetMaxWorkersForProtocol(EncryptionOption.AmazonS3));
        Assert.Equal(64, TransferConcurrencyPolicy.GetMaxWorkersForProtocol(EncryptionOption.WebDavHttps));
        Assert.Equal(64, TransferConcurrencyPolicy.GetMaxWorkersForProtocol(EncryptionOption.WebDavHttp));

        Assert.Equal(32, TransferConcurrencyPolicy.ClampWorkersForProtocol(48, EncryptionOption.ExplicitFtps));
        Assert.Equal(64, TransferConcurrencyPolicy.ClampWorkersForProtocol(64, EncryptionOption.AmazonS3));
        Assert.Equal(64, TransferConcurrencyPolicy.ClampWorkersForProtocol(96, EncryptionOption.WebDavHttps));

        Assert.False(TransferConcurrencyPolicy.ShouldWarnHighConcurrency(10, EncryptionOption.ExplicitFtps));
        Assert.True(TransferConcurrencyPolicy.ShouldWarnHighConcurrency(11, EncryptionOption.ExplicitFtps));
        Assert.True(TransferConcurrencyPolicy.ShouldWarnHighConcurrency(11, EncryptionOption.AmazonS3));

        Assert.True(TransferConcurrencyPolicy.IsThrottleOrConnectionLimitError(new RemoteProtocolRejectionException("421", "421 Too many connections from this IP")));
        Assert.True(TransferConcurrencyPolicy.IsThrottleOrConnectionLimitError(new RemoteProtocolRejectionException("429", "429 SlowDown")));
        Assert.True(TransferConcurrencyPolicy.IsThrottleOrConnectionLimitError(new IOException("MaxStartups limit reached")));
        Assert.False(TransferConcurrencyPolicy.IsThrottleOrConnectionLimitError(new FileNotFoundException("Missing local file")));
    }

    [Fact]
    public void AutoTurboConcurrencyController_RampsUpSafelyAndLearnsCapImmediatelyOn421Or429Throttle()
    {
        // v1.5.0:
        DateTime fakeNow = new DateTime(2026, 12, 14, 21, 0, 0, DateTimeKind.Utc);
        var ftpTurbo = new AutoTurboConcurrencyController(
            EncryptionOption.ExplicitFtps, totalJobs: 200,
            minRampIntervalOverride: TimeSpan.FromMilliseconds(100),
            utcNowProvider: () => fakeNow);

        Assert.Equal(5, ftpTurbo.CurrentLimit);
        Assert.Equal(32, ftpTurbo.ProtocolMax);
        Assert.False(ftpTurbo.HasLearnedCap);

        for (int i = 0; i < 5; i++) Assert.False(ftpTurbo.RecordSuccess().Increased);
        fakeNow = fakeNow.AddMilliseconds(200);
        var (inc1, lim1) = ftpTurbo.RecordSuccess();
        Assert.True(inc1);
        Assert.Equal(6, lim1);

        for (int i = 0; i < 6; i++) { fakeNow = fakeNow.AddMilliseconds(50); ftpTurbo.RecordSuccess(); }
        Assert.Equal(7, ftpTurbo.CurrentLimit);
        Assert.Equal(7, ftpTurbo.PeakLimitReached);

        var (dec, prev, newSafe) = ftpTurbo.RecordThrottleOrConnectionLimit(activeWorkerCountHint: 7);
        Assert.True(dec);
        Assert.Equal(7, prev);
        Assert.Equal(6, newSafe);
        Assert.True(ftpTurbo.HasLearnedCap);
        Assert.Equal(6, ftpTurbo.EffectiveCeiling);
        // P2-01 (v1.5.1): Verify active-worker-based retirement (register 7 active workers -> only 1 retires to reach limit 6!)
        for (int w = 0; w < 7; w++) ftpTurbo.MarkWorkerConnected(w);
        Assert.True(ftpTurbo.TryRetireIfExcessWorker(6));
        Assert.False(ftpTurbo.TryRetireIfExcessWorker(5));
        Assert.Equal(6, ftpTurbo.ActiveWorkerCount);

        for (int i = 0; i < 20; i++)
        {
            fakeNow = fakeNow.AddSeconds(1);
            Assert.False(ftpTurbo.RecordSuccess().Increased);
        }
        Assert.Equal(6, ftpTurbo.CurrentLimit);

        var s3Turbo = new AutoTurboConcurrencyController(
            EncryptionOption.AmazonS3, totalJobs: 500,
            minRampIntervalOverride: TimeSpan.Zero,
            utcNowProvider: () => fakeNow);
        Assert.Equal(64, s3Turbo.ProtocolMax);
        for (int i = 0; i < 4; i++) s3Turbo.RecordSuccess();
        Assert.Equal(7, s3Turbo.CurrentLimit);
    }

    [Fact]
    public void LearnedSiteConcurrencyCache_PersistsLowestSafeCapPerSiteAndAppliesToSubsequentAutoTurboRuns()
    {
        // v1.5.0:
        var cache = new LearnedSiteConcurrencyCache();
        Assert.False(cache.TryGetLearnedCap("ftp://host:21|u", out _));
        cache.RecordLearnedCap("ftp://host:21|u", 8);
        Assert.True(cache.TryGetLearnedCap("ftp://host:21|u", out int cap1));
        Assert.Equal(8, cap1);

        cache.RecordLearnedCap("ftp://host:21|u", 4);
        cache.RecordLearnedCap("ftp://host:21|u", 10);
        Assert.True(cache.TryGetLearnedCap("ftp://host:21|u", out int cap2));
        Assert.Equal(4, cap2);

        var nextRun = new AutoTurboConcurrencyController(EncryptionOption.ExplicitFtps, totalJobs: 100, learnedSiteCap: cap2);
        Assert.Equal(4, nextRun.CurrentLimit);
        Assert.Equal(4, nextRun.EffectiveCeiling);
        Assert.True(nextRun.HasLearnedCap);
    }

    [Fact]
    public async Task UploadBatchOptimizationContext_PreScanSkipsNestedQueriesUnderAbsentParentAndGuardsExistingFilesSymlinksAndDotfiles()
    {
        // v1.5.0:
        var jobs = new List<TransferJob>
        {
            new("/httpdocs/existing.html", "a", 10, true, TransferJobKind.FileTransfer),
            new("/httpdocs/brandnew.html", "b", 10, true, TransferJobKind.FileTransfer),
            new("/httpdocs/.htaccess", "c", 10, true, TransferJobKind.FileTransfer),
            new("/httpdocs/newdir/a.js", "d", 10, true, TransferJobKind.FileTransfer),
            new("/httpdocs/newdir/sub/b.js", "e", 10, true, TransferJobKind.FileTransfer),
            new("/httpdocs/linkdir/c.js", "f", 10, true, TransferJobKind.FileTransfer),
        };
        var orderedDirs = UploadBatchOptimizationContext.ExtractOrderedUniqueParentDirectories(jobs);
        var probedDirs = new List<string>();
        var ctx = new UploadBatchOptimizationContext();

        await ctx.PreScanParentDirectoriesCoreAsync(
            orderedDirs,
            (dir, _) =>
            {
                probedDirs.Add(dir);
                if (dir == "/httpdocs")
                {
                    return Task.FromResult((true, false, new[]
                    {
                        new FluentFTP.FtpListItem { Name = "existing.html", Type = FluentFTP.FtpObjectType.File },
                        new FluentFTP.FtpListItem { Name = "linkdir", Type = FluentFTP.FtpObjectType.Link }
                    }, false));
                }
                return Task.FromResult((false, false, Array.Empty<FluentFTP.FtpListItem>(), false));
            },
            CancellationToken.None);

        Assert.Contains("/httpdocs", probedDirs);
        Assert.DoesNotContain("/httpdocs/newdir", probedDirs);
        Assert.DoesNotContain("/httpdocs/newdir/sub", probedDirs);

        Assert.False(ctx.TryGetGuaranteedNotFoundFromCache("/httpdocs/existing.html", false));
        Assert.False(ctx.TryGetGuaranteedNotFoundFromCache("/httpdocs/EXISTING.HTML", false));
        Assert.False(ctx.TryGetGuaranteedNotFoundFromCache("/httpdocs/.htaccess", false));
        Assert.False(ctx.TryGetGuaranteedNotFoundFromCache("/httpdocs/linkdir/c.js", false));
        Assert.True(ctx.TryGetGuaranteedNotFoundFromCache("/httpdocs/brandnew.html", false));
        Assert.True(ctx.TryGetGuaranteedNotFoundFromCache("/httpdocs/newdir/a.js", false));
        Assert.True(ctx.TryGetGuaranteedNotFoundFromCache("/httpdocs/newdir/sub/b.js", false));
    }

    [Fact]
    public async Task UploadBatchOptimizationContext_PreCreateMissingDirectoriesMarksCreatedFoldersAndInvalidatesSafely()
    {
        // v1.5.0:
        var ctx = new UploadBatchOptimizationContext();
        ctx.StoreConfirmedAbsentDirectory("/httpdocs/new1");
        ctx.StoreConfirmedAbsentDirectory("/httpdocs/new1/sub");

        var createdCalls = new List<string>();
        int createdCount = await ctx.PreCreateMissingDirectoriesCoreAsync(
            new[] { "/httpdocs/new1", "/httpdocs/new1/sub" },
            (dir, _) => { createdCalls.Add(dir); return Task.FromResult(true); },
            CancellationToken.None);

        Assert.Equal(2, createdCount);
        Assert.Equal(new[] { "/httpdocs/new1", "/httpdocs/new1/sub" }, createdCalls);
        Assert.True(ctx.IsDirectoryEnsured("/httpdocs/new1"));
        Assert.True(ctx.IsDirectoryEnsured("/httpdocs/new1/sub"));
        Assert.True(ctx.TryGetGuaranteedNotFoundFromCache("/httpdocs/new1/sub/file.txt", false));

        ctx.InvalidateDirectory("/httpdocs/new1/sub");
        Assert.False(ctx.IsDirectoryEnsured("/httpdocs/new1/sub"));
        Assert.False(ctx.TryGetGuaranteedNotFoundFromCache("/httpdocs/new1/sub/file.txt", false));
    }

    [Fact]
    public void ServerProtectionHelper_FormatTransferSettingsSummaryShowsAutoTurboAndHighConcurrencyWarning()
    {
        // v1.5.0:
        var (turboFtp, warnTurbo) = ServerProtectionHelper.FormatTransferSettingsSummary(
            false, "", 5, true, false, "", RemoteOldFileArchiveMode.Off, null, LocalizationManager.T,
            autoTurboEnabled: true, selectedEncryption: EncryptionOption.ExplicitFtps);
        Assert.False(warnTurbo);
        Assert.Contains("32", turboFtp);

        var (turboS3, warnS3) = ServerProtectionHelper.FormatTransferSettingsSummary(
            false, "", 5, true, false, "", RemoteOldFileArchiveMode.Off, null, LocalizationManager.T,
            autoTurboEnabled: true, selectedEncryption: EncryptionOption.AmazonS3);
        Assert.False(warnS3);
        Assert.Contains("64", turboS3);

        var (highFtp, warnHighFtp) = ServerProtectionHelper.FormatTransferSettingsSummary(
            false, "", 12, true, false, "", RemoteOldFileArchiveMode.Off, null, LocalizationManager.T,
            autoTurboEnabled: false, selectedEncryption: EncryptionOption.ExplicitFtps);
        Assert.True(warnHighFtp);
        Assert.Contains("12", highFtp);
    }

    [Fact]
    public async Task AutoTurboWorkerPool_KeepsHealthyWorkersAliveWhenEarlyWorkersFailToConnectAndLimitShrinks()
    {
        // P2-01 (v1.5.1): Real multi-worker pool integration test!
        // Workers #0 & #1 fail to connect; #2, #3, #4 connect (3 active).
        // Throttle shrinks limit from 5 -> 2.
        // Old index-based retirement retired ALL #2, #3, #4 (leaving 0 workers & orphaned jobs!).
        // New active-worker-based retirement MUST retire ONLY 1 excess worker, keeping 2 healthy workers to finish 100% of 20 jobs!
        var controller = new AutoTurboConcurrencyController(
            EncryptionOption.ExplicitFtps, totalJobs: 20,
            initialWorkersOverride: 5,
            minRampIntervalOverride: TimeSpan.FromMinutes(10));

        var jobs = Enumerable.Range(1, 20).ToList();
        int throttleTriggered = 0;
        var (completed, maxActive, _) = await AutoTurboConcurrencyController.RunElasticWorkerPoolCoreAsync(
            jobs,
            controller,
            connectWorkerAsync: async (wid, tok) =>
            {
                await Task.Delay(10, tok);
                if (wid == 0 || wid == 1) return false; // First two workers fail to connect (gap in IDs!)
                return true;
            },
            processJobAsync: async (wid, job, tok) =>
            {
                await Task.Delay(8, tok);
                if (Interlocked.Exchange(ref throttleTriggered, 1) == 0)
                {
                    // Shrink limit from 5 down to 2 while #2, #3, #4 are active!
                    controller.RecordThrottleOrConnectionLimit(activeWorkerCountHint: 3);
                }
                return true;
            },
            CancellationToken.None,
            maxReplacementSpawns: 0);

        Assert.Equal(20, completed);
        Assert.Equal(2, controller.CurrentLimit);
        Assert.True(maxActive >= 2);
    }

    [Fact]
    public async Task ConnectWorkerWithRetryCore_DetectsConnectionLimitImmediatelyOnAttempt0AndIgnoresPlainTransientTimeout()
    {
        // P2-02 (v1.5.1):
        // 1) Attempt 0 hits "421 Too many connections" -> onThrottleDetected fires IMMEDIATELY on attempt 0
        //    and shouldAbortOnThrottle()==true stops hammering the server (1 attempt total, NOT 3!).
        int attempts421 = 0;
        int throttleCalls = 0;
        var c1 = await FtpTransferEngine.ConnectWorkerWithRetryCoreAsync<object>(
            workerIdx: 4,
            connectAttemptAsync: (_, _) =>
            {
                attempts421++;
                throw new RemoteProtocolRejectionException("421", "421 Too many connections from this IP");
            },
            log: _ => { },
            CancellationToken.None,
            onThrottleDetected: _ => throttleCalls++,
            shouldAbortOnThrottle: () => true,
            retryBaseDelayMs: 0);
        Assert.Null(c1);
        Assert.Equal(1, attempts421);
        Assert.Equal(1, throttleCalls);

        // 2) Plain network DNS/timeout failure (NOT a connection limit) -> MUST NOT trigger false throttle learning!
        int attemptsNet = 0;
        int throttleCallsNet = 0;
        var c2 = await FtpTransferEngine.ConnectWorkerWithRetryCoreAsync<object>(
            workerIdx: 2,
            connectAttemptAsync: (_, _) =>
            {
                attemptsNet++;
                throw new TimeoutException("Temporary socket read timeout");
            },
            log: _ => { },
            CancellationToken.None,
            onThrottleDetected: _ => throttleCallsNet++,
            shouldAbortOnThrottle: () => true,
            retryBaseDelayMs: 0);
        Assert.Null(c2);
        Assert.Equal(3, attemptsNet);
        Assert.Equal(0, throttleCallsNet);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_NotifiesThrottleEvenOnFinalRetryAttemptForHttp429()
    {
        // P2-02 (v1.5.1): Verify ALL 5 attempts (0..4, including final retry attempt == maxRetries) invoke onThrottleDetected
        // for BOTH HTTP 429 and FTP 421/connection-limit errors!
        await using var engine = new FtpTransferEngine();

        int httpThrottleHits = 0;
        var (ok429, err429, isAuth429) = await engine.ExecuteWithRetryAsync(
            action: _ => throw new RemoteProtocolRejectionException("429", "429 Too Many Requests"),
            reconnect: _ => Task.CompletedTask,
            targetName: "/bucket/obj.bin",
            log: _ => { },
            ct: CancellationToken.None,
            onThrottleDetected: _ => httpThrottleHits++,
            retryDelayOverrideMs: 0);

        Assert.False(ok429);
        Assert.False(isAuth429);
        Assert.NotNull(err429);
        Assert.Equal(5, httpThrottleHits);

        int ftpThrottleHits = 0;
        var (ok421, err421, isAuth421) = await engine.ExecuteWithRetryAsync(
            action: _ => throw new IOException("421 Too many connections from this IP"),
            reconnect: _ => Task.CompletedTask,
            targetName: "/httpdocs/index.html",
            log: _ => { },
            ct: CancellationToken.None,
            onThrottleDetected: _ => ftpThrottleHits++,
            retryDelayOverrideMs: 0);

        Assert.False(ok421);
        Assert.False(isAuth421);
        Assert.NotNull(err421);
        Assert.Equal(5, ftpThrottleHits);
    }

    [Fact]
    public void AutoTurboAndLearnedCache_RampsUpToLearnedCap12AndExpiresStaleCapsAfterTtl()
    {
        // P2-03 (v1.5.1):
        // 1) Learned cap = 12 -> next run starts safely at 5, ramps 5 -> 6 -> ... -> 12, and NEVER exceeds 12!
        DateTime fakeNow = new DateTime(2026, 12, 14, 22, 0, 0, DateTimeKind.Utc);
        var turbo = new AutoTurboConcurrencyController(
            EncryptionOption.ExplicitFtps, totalJobs: 300,
            learnedSiteCap: 12,
            minRampIntervalOverride: TimeSpan.Zero,
            utcNowProvider: () => fakeNow);

        Assert.Equal(5, turbo.CurrentLimit);
        Assert.Equal(12, turbo.EffectiveCeiling);
        Assert.True(turbo.HasLearnedCap);

        for (int i = 0; i < 60; i++)
        {
            fakeNow = fakeNow.AddSeconds(1);
            turbo.RecordSuccess();
        }
        Assert.Equal(12, turbo.CurrentLimit);
        Assert.Equal(12, turbo.PeakLimitReached);

        // Additional successes MUST NOT exceed learned cap 12
        for (int i = 0; i < 20; i++)
        {
            fakeNow = fakeNow.AddSeconds(1);
            Assert.False(turbo.RecordSuccess().Increased);
        }
        Assert.Equal(12, turbo.CurrentLimit);

        // 2) LearnedSiteConcurrencyCache expires entries after TTL so server recovery can be re-evaluated!
        var cache = new LearnedSiteConcurrencyCache(ttl: TimeSpan.FromMinutes(30), utcNowProvider: () => fakeNow);
        cache.RecordLearnedCap("ftp://server:21|u", 8);
        Assert.True(cache.TryGetLearnedCap("ftp://server:21|u", out int activeCap));
        Assert.Equal(8, activeCap);

        fakeNow = fakeNow.AddMinutes(31);
        Assert.False(cache.TryGetLearnedCap("ftp://server:21|u", out _));
    }

    [Fact]
    public void FtpTransferEngine_BuildPreTransferCanceledResultPreservesAllJobsForRetryAndBackupSummary()
    {
        // P2-04 (v1.5.1): Canceling during PreScan or PreCreate MUST return WasCanceled=true with 100% of jobs in CanceledItems!
        var conn = new FtpConnectionInfo("example.com", 21, "user", "pw", EncryptionOption.ExplicitFtps);
        var jobs = new List<TransferJob>
        {
            new("/httpdocs/a.html", Path.Combine(_tempRoot, "a.html"), 128, true, TransferJobKind.FileTransfer),
            new("/httpdocs/sub/b.html", Path.Combine(_tempRoot, "b.html"), 256, true, TransferJobKind.FileTransfer)
        };
        var backupSnap = new UploadBackupSummary(true, Path.Combine(_tempRoot, "bk"), 2, 1, 1, 0, 128, false, false, false, "");

        var res = FtpTransferEngine.BuildPreTransferCanceledResult(
            jobs,
            priorScanErrors: null,
            backupSummary: backupSnap,
            cancelReason: "親フォルダ事前確認キャンセルにより未実行",
            siteKey: "ftp://example.com:21|user",
            connInfo: conn,
            sessionId: "sess-151");

        Assert.True(res.WasCanceled);
        Assert.False(res.AuthFailed);
        Assert.Equal(2, res.CanceledCount);
        Assert.NotNull(res.CanceledItems);
        Assert.Equal(2, res.CanceledItems!.Count);
        Assert.All(res.CanceledItems, ci => Assert.True(ci.IsCanceledIncomplete));
        Assert.Same(backupSnap, res.BackupSummary);
    }

    [Fact]
    public void AppSettings_UpgradeFromV14PreservesManualWorkersWhileFreshInstallEnablesAutoTurbo()
    {
        // P2-05 (v1.5.1):
        // 1) Fresh install defaults to SettingsVersion=5, DefaultWorkers=5, EnableAutoTurboConcurrency=true
        var fresh = new AppSettings();
        Assert.Equal(AppSettings.CurrentSettingsVersion, fresh.SettingsVersion);
        Assert.Equal(5, fresh.DefaultWorkers);
        Assert.True(fresh.EnableAutoTurboConcurrency);

        // 2) Existing v1.4.x user with custom manual DefaultWorkers=3 (no EnableAutoTurboConcurrency in JSON)
        //    MUST keep EnableAutoTurboConcurrency=false and DefaultWorkers=3 after upgrade!
        const string legacyV14Json = """
        {
          "SettingsVersion": 3,
          "ThemeName": "Dark",
          "LanguageCode": "ja",
          "DefaultWorkers": 3,
          "BottomPanelHeight": 240
        }
        """;
        var migrated = AppSettingsManager.DeserializeWithMigration(legacyV14Json);
        Assert.Equal(AppSettings.CurrentSettingsVersion, migrated.SettingsVersion);
        Assert.Equal(3, migrated.DefaultWorkers);
        Assert.False(migrated.EnableAutoTurboConcurrency);
        Assert.Equal(240, migrated.BottomPanelHeight);

        // 3) Explicit v1.5.x JSON with EnableAutoTurboConcurrency=true preserves true!
        const string explicitV15Json = """
        {
          "SettingsVersion": 4,
          "DefaultWorkers": 5,
          "EnableAutoTurboConcurrency": true
        }
        """;
        var explicitLoaded = AppSettingsManager.DeserializeWithMigration(explicitV15Json);
        Assert.True(explicitLoaded.EnableAutoTurboConcurrency);
        Assert.Equal(5, explicitLoaded.DefaultWorkers);
    }

    [Fact]
    public async Task ManagedWorkerPool_CancelsReservedConnectingWorkersBeforeOpeningSocketWhenLimitShrinks()
    {
        // P2-01 (v1.5.2): Start with 5 reserved workers. Workers #0 and #1 connect first, then a 421 shrinks limit to 2
        // BEFORE workers #2, #3, #4 finish their stagger/wait -> workers #2, #3, #4 MUST cancel via TryCancelConnectingIfExcess
        // and NEVER invoke connectWorkerAsync!
        var controller = new AutoTurboConcurrencyController(
            EncryptionOption.ExplicitFtps, totalJobs: 10,
            initialWorkersOverride: 5,
            minRampIntervalOverride: TimeSpan.FromMinutes(10),
            throttleCoalesceWindowOverride: TimeSpan.Zero);

        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        for (int i = 0; i < 10; i++) ch.Writer.TryWrite(i);
        ch.Writer.Complete();

        int actualConnectCalls = 0;
        int completedJobs = 0;
        using var twoConnected = new ManualResetEventSlim(false);
        using var shrunkReady = new ManualResetEventSlim(false);

        var summary = await AutoTurboConcurrencyController.RunManagedWorkerPoolAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: 10,
            fixedMaxWorkers: 5,
            controller: controller,
            waitIfGloballyThrottledAsync: async tok =>
            {
                // Hold workers #2, #3, #4 briefly until #0 and #1 connect and shrink limit to 2
                if (Volatile.Read(ref actualConnectCalls) >= 2 && !shrunkReady.IsSet)
                {
                    await Task.Run(() => shrunkReady.Wait(TimeSpan.FromSeconds(5), tok), tok);
                }
            },
            connectWorkerAsync: async (wid, _, tok) =>
            {
                int n = Interlocked.Increment(ref actualConnectCalls);
                if (n == 2)
                {
                    // Shrink limit from 5 -> 2 while #2, #3, #4 are waiting in reserved connecting state!
                    controller.RecordThrottleSignal(ConcurrencyErrorSeverity.ConfirmedServerLimit, activeWorkerCountHint: 3);
                    shrunkReady.Set();
                }
                await Task.Delay(5, tok);
                return new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object());
            },
            disposeClientAsync: (_, _) => ValueTask.CompletedTask,
            processJobAsync: async (_, client, _, tok) =>
            {
                await Task.Delay(5, tok);
                Interlocked.Increment(ref completedJobs);
                return new WorkerJobResult<object>(client, CompletedForRampUp: false, IsAuthFatal: false);
            },
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: CancellationToken.None,
            initialStaggerMs: 25,
            maxReplacementSpawns: 0);

        Assert.Equal(10, completedJobs);
        Assert.Equal(2, controller.CurrentLimit);
        Assert.True(summary.AbortedBeforeConnectCount >= 1);
        Assert.True(actualConnectCalls < 5, $"Expected reserved workers to abort before connect, but connect called {actualConnectCalls} times.");
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_PropagatesReconnect421ThrottleAuthFatalAndReconnectingState()
    {
        // P2-02 (v1.5.2):
        // 1) Reconnect throws 421 Too many connections -> MUST invoke onThrottleDetectedWithSeverity(ConfirmedServerLimit)
        //    AND transition onReconnectStateChanged(true -> false on recovery)!
        await using var engine = new FtpTransferEngine();
        int actionAttempt = 0;
        int reconnectAttempt = 0;
        var reconnectStates = new List<bool>();
        var severities = new List<ConcurrencyErrorSeverity>();

        var (ok1, _, isAuth1) = await engine.ExecuteWithRetryAsync(
            action: _ =>
            {
                actionAttempt++;
                if (actionAttempt == 1) throw new IOException("Dropped socket");
                return Task.CompletedTask;
            },
            reconnect: _ =>
            {
                reconnectAttempt++;
                if (reconnectAttempt == 1)
                    throw new RemoteProtocolRejectionException("421", "421 Too many connections");
                return Task.CompletedTask;
            },
            targetName: "/httpdocs/app.js",
            log: _ => { },
            ct: CancellationToken.None,
            retryDelayOverrideMs: 0,
            onThrottleDetectedWithSeverity: (_, sev) => severities.Add(sev),
            onReconnectStateChanged: st => reconnectStates.Add(st));

        Assert.True(ok1);
        Assert.False(isAuth1);
        Assert.Contains(ConcurrencyErrorSeverity.ConfirmedServerLimit, severities);
        Assert.Contains(true, reconnectStates);
        Assert.False(reconnectStates[^1]);

        // 2) Reconnect throws 530 Auth failure -> MUST abort immediately with IsAuthFatal=true!
        var (ok2, err2, isAuth2) = await engine.ExecuteWithRetryAsync(
            action: _ => throw new IOException("Transient drop"),
            reconnect: _ => throw new RemoteAuthenticationException("530 Login incorrect"),
            targetName: "/httpdocs/app.js",
            log: _ => { },
            ct: CancellationToken.None,
            retryDelayOverrideMs: 0);

        Assert.False(ok2);
        Assert.True(isAuth2);
        Assert.Contains("530", err2);
    }

    [Fact]
    public async Task ManagedWorkerPool_StopsImmediatelyWithoutReplenishmentOnAuthFailureOrSecurityRejection()
    {
        // P2-03 (v1.5.2):
        // 1) Initial connect returns AuthenticationFailed -> 0 retries, 0 replacement spawns, AuthFailed=true!
        int authAttempts = 0;
        var authRes = await FtpTransferEngine.ConnectWorkerWithRetryStructuredCoreAsync<object>(
            workerIdx: 0,
            connectAttemptAsync: (_, _) =>
            {
                authAttempts++;
                throw new RemoteAuthenticationException("530 Login incorrect");
            },
            log: _ => { },
            CancellationToken.None,
            retryBaseDelayMs: 0);
        Assert.Equal(WorkerConnectOutcomeKind.AuthenticationFailed, authRes.Outcome);
        Assert.Equal(1, authAttempts);

        // 2) Security rejection (host key mismatch / cert error) -> 0 retries, SecurityRejected!
        int secAttempts = 0;
        var secRes = await FtpTransferEngine.ConnectWorkerWithRetryStructuredCoreAsync<object>(
            workerIdx: 0,
            connectAttemptAsync: (_, _) =>
            {
                secAttempts++;
                throw new System.Security.Authentication.AuthenticationException("TLS certificate validation failed");
            },
            log: _ => { },
            CancellationToken.None,
            retryBaseDelayMs: 0);
        Assert.Equal(WorkerConnectOutcomeKind.SecurityRejected, secRes.Outcome);
        Assert.Equal(1, secAttempts);

        // 3) Pool with AuthenticationFailed MUST NOT spawn any replacement workers even with maxReplacementSpawns=8!
        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        for (int i = 0; i < 5; i++) ch.Writer.TryWrite(i);
        ch.Writer.Complete();
        var ctrl = new AutoTurboConcurrencyController(EncryptionOption.ExplicitFtps, totalJobs: 5, initialWorkersOverride: 2);
        using var cts = new CancellationTokenSource();

        var summary = await AutoTurboConcurrencyController.RunManagedWorkerPoolAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: 5,
            fixedMaxWorkers: 2,
            controller: ctrl,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (_, _, _) => Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.AuthenticationFailed, null, "530 Login incorrect")),
            disposeClientAsync: (_, _) => ValueTask.CompletedTask,
            processJobAsync: (_, c, _, _) => Task.FromResult(new WorkerJobResult<object>(c, false, false)),
            onAuthFatal: _ => cts.Cancel(),
            onSecurityRejected: null,
            onRampUp: null,
            ct: cts.Token,
            initialStaggerMs: 0,
            maxReplacementSpawns: 8);

        Assert.True(summary.AuthFailed);
        Assert.Equal(0, summary.ReplacementSpawns);
        Assert.Equal(0, summary.EverConnectedWorkers);
    }

    [Fact]
    public async Task ManagedWorkerPool_ReplenishesWorkersOnTransientConnectFailureAndCompletesAllJobs()
    {
        // P2-01 + Review Test Quality (v1.5.2): Exercise actual production RunManagedWorkerPoolAsync replacement spawn path (maxReplacementSpawns > 0)!
        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        for (int i = 0; i < 12; i++) ch.Writer.TryWrite(i);
        ch.Writer.Complete();

        var ctrl = new AutoTurboConcurrencyController(EncryptionOption.ExplicitFtps, totalJobs: 12, initialWorkersOverride: 2);
        int completed = 0;

        var summary = await AutoTurboConcurrencyController.RunManagedWorkerPoolAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: 12,
            fixedMaxWorkers: 2,
            controller: ctrl,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (wid, _, _) =>
            {
                // First two initial workers (#0 and #1) fail transiently -> replacement workers (#2, #3) connect & complete all 12 jobs!
                if (wid < 2)
                    return Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.TransientFailed, null, "Temporary DNS glitch"));
                return Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object()));
            },
            disposeClientAsync: (_, _) => ValueTask.CompletedTask,
            processJobAsync: async (_, client, _, tok) =>
            {
                await Task.Delay(3, tok);
                Interlocked.Increment(ref completed);
                return new WorkerJobResult<object>(client, CompletedForRampUp: true, IsAuthFatal: false);
            },
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: CancellationToken.None,
            initialStaggerMs: 0,
            maxReplacementSpawns: 4);

        Assert.Equal(12, completed);
        Assert.True(summary.ReplacementSpawns >= 1);
        Assert.True(summary.EverConnectedWorkers >= 1);
        Assert.False(summary.AuthFailed);
    }

    [Fact]
    public void AutoTurboConcurrencyController_CoalescesSimultaneousBurstThrottlesAndSeparatesTemporaryCongestionFromLearnedCap()
    {
        // P2-04 (v1.5.2):
        // 1) ClassifyConcurrencyError separates ConfirmedServerLimit (421/429/MaxStartups) from TemporaryCongestion (ConnectionReset/503)
        Assert.Equal(ConcurrencyErrorSeverity.ConfirmedServerLimit,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new RemoteProtocolRejectionException("421", "421 Too many connections")));
        Assert.Equal(ConcurrencyErrorSeverity.ConfirmedServerLimit,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new RemoteProtocolRejectionException("429", "429 Too Many Requests")));
        Assert.Equal(ConcurrencyErrorSeverity.TemporaryCongestion,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset)));
        Assert.Equal(ConcurrencyErrorSeverity.TemporaryCongestion,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new RemoteProtocolRejectionException("503", "503 Service Unavailable")));

        // 2) 4 simultaneous 421 notifications within coalesce window from 8 active workers -> ONLY steps 8 -> 7 ONCE (NOT 8 -> 7 -> 6 -> 5 -> 4)!
        DateTime fakeNow = new DateTime(2026, 12, 14, 23, 30, 0, DateTimeKind.Utc);
        var ctrl = new AutoTurboConcurrencyController(
            EncryptionOption.ExplicitFtps, totalJobs: 200,
            initialWorkersOverride: 8,
            minRampIntervalOverride: TimeSpan.Zero,
            utcNowProvider: () => fakeNow,
            throttleCoalesceWindowOverride: TimeSpan.FromSeconds(2));

        var r1 = ctrl.RecordThrottleSignal(ConcurrencyErrorSeverity.ConfirmedServerLimit, activeWorkerCountHint: 8);
        Assert.True(r1.Applied);
        Assert.False(r1.Coalesced);
        Assert.True(r1.ShouldPersistLearnedCap);
        Assert.Equal(7, r1.NewLimit);

        // 3 sibling workers report the same wave 100ms later -> coalesced, limit stays 7!
        for (int i = 0; i < 3; i++)
        {
            fakeNow = fakeNow.AddMilliseconds(100);
            var dup = ctrl.RecordThrottleSignal(ConcurrencyErrorSeverity.ConfirmedServerLimit, activeWorkerCountHint: 8);
            Assert.True(dup.Coalesced);
            Assert.False(dup.Applied);
            Assert.Equal(7, dup.NewLimit);
        }
        Assert.Equal(7, ctrl.CurrentLimit);
        Assert.Equal(1, ctrl.ThrottleEvents);
        Assert.Equal(3, ctrl.CoalescedThrottleEvents);

        // 3) TemporaryCongestion (ConnectionReset / 503) slows down current batch (8 -> 7) WITHOUT setting HasLearnedCap or ShouldPersistLearnedCap,
        //    and allows safe recovery back up to 8 once healthy transfers resume!
        var ctrlTemp = new AutoTurboConcurrencyController(
            EncryptionOption.ExplicitFtps, totalJobs: 200,
            initialWorkersOverride: 8,
            minRampIntervalOverride: TimeSpan.Zero,
            utcNowProvider: () => fakeNow,
            throttleCoalesceWindowOverride: TimeSpan.FromSeconds(2));

        var t1 = ctrlTemp.RecordThrottleSignal(ConcurrencyErrorSeverity.TemporaryCongestion, activeWorkerCountHint: 8);
        Assert.True(t1.Applied);
        Assert.False(t1.ShouldPersistLearnedCap);
        Assert.False(ctrlTemp.HasLearnedCap);
        Assert.Equal(7, ctrlTemp.CurrentLimit);
        Assert.Equal(32, ctrlTemp.EffectiveCeiling);

        // After recovery (6 successes), ramps right back up to 8!
        for (int i = 0; i < 6; i++)
        {
            fakeNow = fakeNow.AddSeconds(1);
            ctrlTemp.RecordSuccess();
        }
        Assert.Equal(8, ctrlTemp.CurrentLimit);
    }

    [Fact]
    public async Task ManagedWorkerPool_DisposesReconnectedClientEvenWhenCanceledMidJob()
    {
        // P2-01 (v1.5.3): Worker connects Client A -> reconnect replaces with Client B inside WorkerClientSlot ->
        // Cancellation occurs BEFORE processJobAsync returns -> BOTH Client A and Client B MUST be disposed!
        var disposedClients = new ConcurrentBag<string>();
        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        ch.Writer.TryWrite(1);
        ch.Writer.Complete();

        using var cts = new CancellationTokenSource();
        var ctrl = new AutoTurboConcurrencyController(EncryptionOption.ExplicitFtps, totalJobs: 1, initialWorkersOverride: 1);

        var summary = await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, string>(
            jobReader: ch.Reader,
            totalJobCount: 1,
            fixedMaxWorkers: 1,
            controller: ctrl,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (_, _, _) => Task.FromResult(new WorkerConnectResult<string>(WorkerConnectOutcomeKind.Succeeded, "ClientA")),
            disposeClientAsync: (c, _) => { disposedClients.Add(c); return ValueTask.CompletedTask; },
            processJobAsync: async (_, slot, _, tok) =>
            {
                await slot.DisposeCurrentAsync();
                await slot.ReplaceAsync("ClientB");
                cts.Cancel();
                tok.ThrowIfCancellationRequested();
                return new WorkerJobResult<string>(slot.Current, false, false);
            },
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: cts.Token,
            initialStaggerMs: 0);

        Assert.Contains("ClientA", disposedClients);
        Assert.Contains("ClientB", disposedClients);
        Assert.Equal(0, ctrl.ActiveWorkerCount);
        Assert.Equal(0, ctrl.InFlightWorkerCount);
    }

    [Fact]
    public async Task ManagedWorkerPool_PropagatesReconnectSecurityRejectionToStopEntirePool()
    {
        // P2-02 (v1.5.3): Reconnect encounters TLS certificate / host-key mismatch ->
        // ExecuteWithRetryDetailedAsync returns IsSecurityRejected=true -> RunManagedWorkerPoolWithSlotAsync stops entire pool!
        await using var engine = new FtpTransferEngine();
        var retryRes = await engine.ExecuteWithRetryDetailedAsync(
            action: _ => throw new IOException("Dropped socket"),
            reconnect: _ => throw new System.Security.Authentication.AuthenticationException("TLS certificate mismatch"),
            targetName: "/httpdocs/index.php",
            log: _ => { },
            ct: CancellationToken.None,
            retryDelayOverrideMs: 0);

        Assert.False(retryRes.Success);
        Assert.False(retryRes.IsAuthFatal);
        Assert.True(retryRes.IsSecurityRejected);

        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        for (int i = 0; i < 10; i++) ch.Writer.TryWrite(i);
        ch.Writer.Complete();
        var ctrl = new AutoTurboConcurrencyController(EncryptionOption.ExplicitFtps, totalJobs: 10, initialWorkersOverride: 2);
        using var cts = new CancellationTokenSource();
        int processedCount = 0;
        string? secMsg = null;

        var summary = await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: 10,
            fixedMaxWorkers: 2,
            controller: ctrl,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (_, _, _) => Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object())),
            disposeClientAsync: (_, _) => ValueTask.CompletedTask,
            processJobAsync: (_, slot, _, _) =>
            {
                Interlocked.Increment(ref processedCount);
                return Task.FromResult(new WorkerJobResult<object>(slot.Current, false, false, IsSecurityRejected: true, SecurityRejectedMessage: "Host key changed"));
            },
            onAuthFatal: null,
            onSecurityRejected: msg => { secMsg = msg; cts.Cancel(); },
            onRampUp: null,
            ct: cts.Token,
            initialStaggerMs: 0);

        Assert.True(summary.SecurityRejected);
        Assert.Equal("Host key changed", secMsg);
        Assert.True(processedCount <= 2);
    }

    [Fact]
    public async Task ManagedWorkerPool_HoldsConnectionSlotUntilClientDisposeCompletes()
    {
        // P2-03 (v1.5.3): Verify controller.InFlightWorkerCount remains >= 1 DURING disposeClientAsync,
        // and drops to 0 ONLY AFTER disposeClientAsync completes!
        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        ch.Writer.TryWrite(1);
        ch.Writer.Complete();

        var ctrl = new AutoTurboConcurrencyController(EncryptionOption.ExplicitFtps, totalJobs: 1, initialWorkersOverride: 1);
        int inFlightDuringDispose = -1;

        await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: 1,
            fixedMaxWorkers: 1,
            controller: ctrl,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (_, _, _) => Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object())),
            disposeClientAsync: async (_, tok) =>
            {
                inFlightDuringDispose = ctrl.InFlightWorkerCount;
                await Task.Delay(10, tok);
            },
            processJobAsync: (_, slot, _, _) => Task.FromResult(new WorkerJobResult<object>(slot.Current, true, false)),
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: CancellationToken.None,
            initialStaggerMs: 0);

        Assert.Equal(1, inFlightDuringDispose);
        Assert.Equal(0, ctrl.InFlightWorkerCount);
    }

    [Fact]
    public async Task WaitIfGloballyThrottledCoreAsync_ContinuesWaitingWhenDeadlineIsExtendedMidDelay()
    {
        // P2-03 (v1.5.3): Another worker extends _globalThrottleUntilTicks while the first worker is waiting ->
        // WaitIfGloballyThrottledCoreAsync MUST loop and honor the extended deadline!
        DateTime fakeNow = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);
        long untilTicks = fakeNow.AddSeconds(2).Ticks;
        int delayCalls = 0;

        await FtpTransferEngine.WaitIfGloballyThrottledCoreAsync(
            getUntilTicks: () => Volatile.Read(ref untilTicks),
            utcNowProvider: () => fakeNow,
            delayAsync: (span, _) =>
            {
                delayCalls++;
                fakeNow = fakeNow.Add(span);
                if (delayCalls == 1)
                {
                    // Simulate sibling worker extending global throttle by +3 seconds mid-wait!
                    Volatile.Write(ref untilTicks, fakeNow.AddSeconds(3).Ticks);
                }
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(2, delayCalls);
        Assert.True(fakeNow.Ticks >= untilTicks);
    }

    [Fact]
    public void AutoTurboConcurrencyController_LowersExistingLearnedCapWhenConfirmedLimitFollowsTemporaryCongestionInCoalesceWindow()
    {
        // P2-04 (v1.5.3): Already holding learned cap = 8 -> TemporaryCongestion drops current limit 8 -> 7 ->
        // Within 2s coalesce window, ConfirmedServerLimit arrives -> EffectiveCeiling MUST drop from 8 -> 7 and ShouldPersistLearnedCap=true!
        DateTime fakeNow = new DateTime(2026, 12, 15, 0, 10, 0, DateTimeKind.Utc);
        var ctrl = new AutoTurboConcurrencyController(
            EncryptionOption.ExplicitFtps, totalJobs: 200,
            learnedSiteCap: 8,
            initialWorkersOverride: 8,
            minRampIntervalOverride: TimeSpan.Zero,
            utcNowProvider: () => fakeNow,
            throttleCoalesceWindowOverride: TimeSpan.FromSeconds(2));

        Assert.True(ctrl.HasLearnedCap);
        Assert.Equal(8, ctrl.EffectiveCeiling);
        Assert.Equal(8, ctrl.CurrentLimit);

        var tempRes = ctrl.RecordThrottleSignal(ConcurrencyErrorSeverity.TemporaryCongestion, activeWorkerCountHint: 8);
        Assert.True(tempRes.Applied);
        Assert.False(tempRes.ShouldPersistLearnedCap);
        Assert.Equal(7, ctrl.CurrentLimit);
        Assert.Equal(8, ctrl.EffectiveCeiling);

        // 200ms later (inside 2s coalesce window), confirmed server limit arrives!
        fakeNow = fakeNow.AddMilliseconds(200);
        var confRes = ctrl.RecordThrottleSignal(ConcurrencyErrorSeverity.ConfirmedServerLimit, activeWorkerCountHint: 7);
        Assert.True(confRes.Applied);
        Assert.True(confRes.Coalesced);
        Assert.True(confRes.ShouldPersistLearnedCap);
        Assert.Equal(7, ctrl.EffectiveCeiling);
        Assert.Equal(7, ctrl.CurrentLimit);

        // Must NOT ramp back up to 8!
        for (int i = 0; i < 20; i++)
        {
            fakeNow = fakeNow.AddSeconds(1);
            Assert.False(ctrl.RecordSuccess().Increased);
        }
        Assert.Equal(7, ctrl.CurrentLimit);
    }

    [Fact]
    public void TransferConcurrencyPolicy_SeparatesGeneric421ServiceDownAndLocalSocketExhaustionFromConfirmedServerCap()
    {
        // P2-05 (v1.5.3):
        // 1) Generic FTP 421 service shutdown / idle timeout -> TemporaryCongestion (NOT ConfirmedServerLimit!)
        Assert.Equal(ConcurrencyErrorSeverity.TemporaryCongestion,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new RemoteProtocolRejectionException("421", "421 Service not available, shutting down")));
        Assert.Equal(ConcurrencyErrorSeverity.TemporaryCongestion,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new IOException("421 Idle timeout, closing control connection")));

        // 2) Local client socket exhaustion -> ClientResourceExhaustion (NOT ConfirmedServerLimit!)
        Assert.Equal(ConcurrencyErrorSeverity.ClientResourceExhaustion,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.TooManyOpenSockets)));
        Assert.Equal(ConcurrencyErrorSeverity.ClientResourceExhaustion,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new IOException("Too many open files")));

        // 3) Socket ConnectionRefused -> TemporaryCongestion (NOT ConfirmedServerLimit!)
        Assert.Equal(ConcurrencyErrorSeverity.TemporaryCongestion,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused)));

        // 4) Filename/port containing digits "421" or "503" MUST NOT trigger false throttle!
        Assert.Equal(ConcurrencyErrorSeverity.None,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new IOException("Failed to open /httpdocs/item_4210_5032.png")));

        // 5) Confirmed per-IP / rate limits remain ConfirmedServerLimit!
        Assert.Equal(ConcurrencyErrorSeverity.ConfirmedServerLimit,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new RemoteProtocolRejectionException("421", "421 Too many connections from this IP")));
        Assert.Equal(ConcurrencyErrorSeverity.ConfirmedServerLimit,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new RemoteProtocolRejectionException("429", "429 Too Many Requests")));

        // 6) ClientResourceExhaustion temporarily slows down without persisting to server cap cache!
        var ctrl = new AutoTurboConcurrencyController(EncryptionOption.ExplicitFtps, totalJobs: 100, initialWorkersOverride: 6);
        var localBackoff = ctrl.RecordThrottleSignal(ConcurrencyErrorSeverity.ClientResourceExhaustion, activeWorkerCountHint: 6);
        Assert.True(localBackoff.Applied);
        Assert.False(localBackoff.ShouldPersistLearnedCap);
        Assert.False(ctrl.HasLearnedCap);
        Assert.Equal(5, ctrl.CurrentLimit);
    }

    [Fact]
    public async Task ManagedWorkerPool_CollectsUnexpectedWorkerExceptionsCleanlyWithoutDroppingUnfinishedJobs()
    {
        // P2-06 (v1.5.3): A worker throws an unexpected InvalidOperationException (even immediately before loop checks) ->
        // RunManagedWorkerPoolWithSlotAsync MUST NOT crash out; it captures the exception in UnexpectedExceptions and disposes the client!
        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        ch.Writer.TryWrite(1);
        ch.Writer.TryWrite(2);
        ch.Writer.Complete();

        var ctrl = new AutoTurboConcurrencyController(EncryptionOption.ExplicitFtps, totalJobs: 2, initialWorkersOverride: 2);
        int disposedCount = 0;
        int callbackCount = 0;

        var summary = await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: 2,
            fixedMaxWorkers: 2,
            controller: ctrl,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (_, _, _) => Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object())),
            disposeClientAsync: (_, _) => { Interlocked.Increment(ref disposedCount); return ValueTask.CompletedTask; },
            processJobAsync: (wid, slot, job, _) =>
            {
                if (job == 1) throw new InvalidOperationException("Simulated unexpected bug in worker");
                return Task.FromResult(new WorkerJobResult<object>(slot.Current, true, false));
            },
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: CancellationToken.None,
            initialStaggerMs: 0,
            onUnexpectedWorkerException: (_, _) => Interlocked.Increment(ref callbackCount));

        Assert.Single(summary.UnexpectedExceptions);
        Assert.IsType<InvalidOperationException>(summary.UnexpectedExceptions[0]);
        Assert.Equal(1, callbackCount);
        Assert.Equal(summary.EverConnectedWorkers, disposedCount);
        Assert.Equal(0, ctrl.InFlightWorkerCount);
    }

    [Fact]
    public async Task ManagedWorkerPool_TerminatesInBoundedTimeWithoutInfiniteLoopWhenReplacementLimitIsReachedOnRequeuedJobs()
    {
        // P1-01 (v1.5.4): Reproduces the EXACT infinite-loop condition!
        // Worker requeues a job (e.g. reconnect aborted by limit shrink), active workers drop to 0,
        // and maxReplacementSpawns (1) is exhausted -> MUST terminate cleanly in bounded time (< 3s)
        // with ReplacementLimitReached=true, RemainingRequeuedJobs > 0, and non-empty FatalErrorMessage!
        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        ch.Writer.TryWrite(101);
        ch.Writer.TryWrite(102);
        ch.Writer.Complete();

        var ctrl = new AutoTurboConcurrencyController(EncryptionOption.ExplicitFtps, totalJobs: 2, initialWorkersOverride: 1);
        int disposedCount = 0;

        Task<ManagedWorkerPoolSummary> poolTask = Task.Run(() => AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: 2,
            fixedMaxWorkers: 1,
            controller: ctrl,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (_, _, _) => Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object())),
            disposeClientAsync: (_, _) => { Interlocked.Increment(ref disposedCount); return ValueTask.CompletedTask; },
            processJobAsync: (_, slot, _, _) =>
                Task.FromResult(new WorkerJobResult<object>(slot.Current, CompletedForRampUp: false, IsAuthFatal: false, RequeueJob: true)),
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: CancellationToken.None,
            initialStaggerMs: 0,
            maxReplacementSpawns: 1));

        var finished = await Task.WhenAny(poolTask, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(poolTask, finished); // Proves ZERO infinite loop!

        var summary = await poolTask;
        Assert.True(summary.ReplacementLimitReached);
        Assert.True(summary.RemainingRequeuedJobs >= 1);
        Assert.False(string.IsNullOrWhiteSpace(summary.FatalErrorMessage));
        Assert.Equal(summary.EverConnectedWorkers, disposedCount);
        Assert.Equal(0, ctrl.InFlightWorkerCount);
    }

    [Fact]
    public async Task ManagedWorkerPool_HoldsConnectionSlotThroughDisposeWhenExcessWorkersRetireUnderShrink()
    {
        // P2-01 (v1.5.4): 3 active workers shrink to 2 -> the 1 retiring worker MUST remain counted in
        // RetiringWorkerCount & InFlightWorkerCount DURING disposeClientAsync (preventing premature slot reuse),
        // and release the slot ONLY AFTER disposeClientAsync finishes!
        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        for (int i = 0; i < 6; i++) ch.Writer.TryWrite(i);
        ch.Writer.Complete();

        var ctrl = new AutoTurboConcurrencyController(
            EncryptionOption.ExplicitFtps, totalJobs: 6,
            initialWorkersOverride: 3,
            minRampIntervalOverride: TimeSpan.FromMinutes(10),
            throttleCoalesceWindowOverride: TimeSpan.Zero);

        using var allThreeConnected = new CountdownEvent(3);
        int shrunk = 0;
        int sawRetiringSlotHeldDuringDispose = 0;

        await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: 6,
            fixedMaxWorkers: 3,
            controller: ctrl,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: async (_, _, tok) =>
            {
                await Task.Delay(5, tok);
                return new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object());
            },
            disposeClientAsync: async (_, tok) =>
            {
                if (ctrl.RetiringWorkerCount > 0 && ctrl.InFlightWorkerCount >= ctrl.ActiveWorkerCount + ctrl.RetiringWorkerCount)
                {
                    Interlocked.Increment(ref sawRetiringSlotHeldDuringDispose);
                }
                await Task.Delay(25, tok);
            },
            processJobAsync: async (_, slot, _, tok) =>
            {
                if (allThreeConnected.CurrentCount > 0)
                {
                    try { allThreeConnected.Signal(); } catch { }
                }
                await Task.Delay(10, tok);
                if (Interlocked.Exchange(ref shrunk, 1) == 0)
                {
                    ctrl.RecordThrottleSignal(ConcurrencyErrorSeverity.ConfirmedServerLimit, activeWorkerCountHint: 3);
                }
                return new WorkerJobResult<object>(slot.Current, CompletedForRampUp: false, IsAuthFatal: false);
            },
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: CancellationToken.None,
            initialStaggerMs: 0);

        Assert.True(sawRetiringSlotHeldDuringDispose >= 1);
        Assert.Equal(0, ctrl.RetiringWorkerCount);
        Assert.Equal(0, ctrl.InFlightWorkerCount);
    }

    [Fact]
    public async Task ExecuteWithRetryDetailedAsync_EnforcesThrottleWaitAndLimitCheckWhenRecoveringFromDisconnectedState()
    {
        // P2-02 (v1.5.4): When reconnect failed on attempt 0 leaving client disconnected, attempt 1 MUST NOT
        // invoke action directly; it MUST run RunManagedReconnectStepAsync (checking global throttle wait AND limit shrink)!
        await using var engine = new FtpTransferEngine();
        bool clientConnected = false;
        int throttleWaits = 0;
        int limitChecks = 0;
        int actionCalls = 0;
        int reconnectCalls = 0;

        // Case 1: Limit shrunk -> aborts before opening socket and returns AbortedByLimitForRequeue=true!
        var resAbort = await engine.ExecuteWithRetryDetailedAsync(
            action: _ => { actionCalls++; return Task.CompletedTask; },
            reconnect: _ => { reconnectCalls++; clientConnected = true; return Task.CompletedTask; },
            targetName: "/httpdocs/file.php",
            log: _ => { },
            ct: CancellationToken.None,
            retryDelayOverrideMs: 0,
            waitIfGloballyThrottledAsync: _ => { throttleWaits++; return Task.CompletedTask; },
            shouldAbortReconnectForLimit: () => { limitChecks++; return true; },
            isClientConnected: () => clientConnected);

        Assert.False(resAbort.Success);
        Assert.True(resAbort.AbortedByLimitForRequeue);
        Assert.Equal(1, throttleWaits);
        Assert.Equal(1, limitChecks);
        Assert.Equal(0, reconnectCalls);
        Assert.Equal(0, actionCalls);

        // Case 2: Reconnect succeeds on attempt 1 after failing on attempt 0 -> waits throttle & checks limit on BOTH attempts!
        throttleWaits = 0;
        limitChecks = 0;
        reconnectCalls = 0;
        actionCalls = 0;
        clientConnected = false;
        var resRecover = await engine.ExecuteWithRetryDetailedAsync(
            action: _ => { actionCalls++; return Task.CompletedTask; },
            reconnect: _ =>
            {
                reconnectCalls++;
                if (reconnectCalls == 1) throw new IOException("Reconnect glitch #1");
                clientConnected = true;
                return Task.CompletedTask;
            },
            targetName: "/httpdocs/file2.php",
            log: _ => { },
            ct: CancellationToken.None,
            retryDelayOverrideMs: 0,
            waitIfGloballyThrottledAsync: _ => { throttleWaits++; return Task.CompletedTask; },
            shouldAbortReconnectForLimit: () => { limitChecks++; return false; },
            isClientConnected: () => clientConnected);

        Assert.True(resRecover.Success);
        Assert.Equal(2, reconnectCalls);
        Assert.Equal(2, throttleWaits);
        Assert.Equal(2, limitChecks);
        Assert.Equal(1, actionCalls);
    }

    [Fact]
    public void CollectUnfinishedJobsWithSafetyFlags_PropagatesSecurityRejectionWorkerExceptionAndReplacementLimitReasons()
    {
        // P2-03 & P1-01 (v1.5.4): Unfinished jobs MUST receive explicit structured reasons instead of generic failure text!
        var conn = new FtpConnectionInfo("prod.example.jp", 22, "deploy", "pw", EncryptionOption.Sftp);
        var jobs = new List<TransferJob>
        {
            new("/httpdocs/a.php", Path.Combine(_tempRoot, "a.php"), 100, true, TransferJobKind.FileTransfer)
        };

        // 1) SecurityRejected reason
        var states1 = new Dictionary<int, FtpTransferEngine.JobLifecycleState> { [0] = FtpTransferEngine.JobLifecycleState.Pending };
        var fail1 = new ConcurrentBag<FailedTransferItem>();
        int added1 = FtpTransferEngine.CollectUnfinishedJobsWithSafetyFlags(
            jobs, states1, new[] { false }, wasCanceled: false, authFailed: false, activeWorkersCount: 0,
            "sftp://prod.example.jp:22|deploy", conn, "s1", new List<FailedTransferItem>(), fail1,
            securityRejected: true, fatalAbortReason: "SSH host key fingerprint mismatch");
        Assert.Equal(1, added1);
        Assert.Contains("セキュリティ検証拒否", fail1.Single().ErrorMessage);
        Assert.Contains("SSH host key fingerprint mismatch", fail1.Single().ErrorMessage);

        // 2) Unexpected worker exception reason
        var states2 = new Dictionary<int, FtpTransferEngine.JobLifecycleState> { [0] = FtpTransferEngine.JobLifecycleState.InProgress };
        var fail2 = new ConcurrentBag<FailedTransferItem>();
        int added2 = FtpTransferEngine.CollectUnfinishedJobsWithSafetyFlags(
            jobs, states2, new[] { false }, wasCanceled: false, authFailed: false, activeWorkersCount: 2,
            "sftp://prod.example.jp:22|deploy", conn, "s2", new List<FailedTransferItem>(), fail2,
            securityRejected: false, fatalAbortReason: "NullReferenceException in parser", unexpectedExceptionCount: 1);
        Assert.Equal(1, added2);
        Assert.Contains("ワーカー異常終了", fail2.Single().ErrorMessage);
        Assert.Contains("NullReferenceException in parser", fail2.Single().ErrorMessage);

        // 3) Replacement limit reached (requeued job preserved as Failed with explicit reason!)
        var states3 = new Dictionary<int, FtpTransferEngine.JobLifecycleState> { [0] = FtpTransferEngine.JobLifecycleState.Pending };
        var fail3 = new ConcurrentBag<FailedTransferItem>();
        int added3 = FtpTransferEngine.CollectUnfinishedJobsWithSafetyFlags(
            jobs, states3, new[] { false }, wasCanceled: false, authFailed: false, activeWorkersCount: 1,
            "sftp://prod.example.jp:22|deploy", conn, "s3", new List<FailedTransferItem>(), fail3,
            securityRejected: false, fatalAbortReason: "ワーカーの補充上限に達したため、残りの再配分ジョブを未完了として安全終了しました。");
        Assert.Equal(1, added3);
        Assert.Contains("補充上限", fail3.Single().ErrorMessage);
    }

    [Fact]
    public void TransferConcurrencyPolicy_DoesNotMisclassifyFileCountQuotaOrDiskLimitsAsServerConcurrencyCap()
    {
        // P2-04 (v1.5.4): Non-concurrency resource limits MUST classify as None (NEVER ConfirmedServerLimit!)
        Assert.Equal(ConcurrencyErrorSeverity.None,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new IOException("550 Maximum number of files in directory exceeded")));
        Assert.Equal(ConcurrencyErrorSeverity.None,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new RemoteProtocolRejectionException("552", "552 Disk quota exceeded: maximum number of objects reached")));
        Assert.Equal(ConcurrencyErrorSeverity.None,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new RemoteProtocolRejectionException("452", "452 Insufficient storage space")));
        Assert.Equal(ConcurrencyErrorSeverity.None,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new IOException("Maximum number of retries exceeded")));
        Assert.Equal(ConcurrencyErrorSeverity.None,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new RemoteProtocolRejectionException("550", "550 File size limit exceeded")));

        // Genuine server concurrency limits STILL classify strictly as ConfirmedServerLimit!
        Assert.Equal(ConcurrencyErrorSeverity.ConfirmedServerLimit,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new RemoteProtocolRejectionException("421", "421 Maximum number of connections (8) from your IP reached")));
        Assert.Equal(ConcurrencyErrorSeverity.ConfirmedServerLimit,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new RemoteProtocolRejectionException("421", "421 Maximum number of simultaneous sessions exceeded")));
        Assert.Equal(ConcurrencyErrorSeverity.ConfirmedServerLimit,
            TransferConcurrencyPolicy.ClassifyConcurrencyError(new RemoteProtocolRejectionException("429", "429 Rate limit exceeded")));
    }

    [Fact]
    public void BuildCompletedUploadBackupSummary_PreservesFailedAndUncheckedCountsWhenContinuingAfterBackupFailure()
    {
        // P2-01 (v1.5.5):
        var logs1 = new List<string>();
        var sum1 = FtpTransferEngine.BuildCompletedUploadBackupSummary(
            snapshotDir: Path.Combine(_tempRoot, "snap1"),
            filesDir: Path.Combine(_tempRoot, "snap1", "files"),
            manifestPath: Path.Combine(_tempRoot, "snap1", "manifest.json"),
            totalTargets: 1000,
            finalChecked: 950,
            finalBacked: 800,
            finalNew: 150,
            finalFailed: 50,
            finalBytes: 1_048_576,
            firstFailureReason: "/httpdocs/locked.php: 550 Permission denied",
            snapshots: null,
            manifestSyncRoot: null,
            usedBackupPaths: null,
            backupDirMapper: null,
            log: m => logs1.Add(m));
        Assert.False(sum1.AbortedUpload);
        Assert.Equal(800, sum1.BackedUpCount);
        Assert.Equal(150, sum1.NewFileCount);
        Assert.Equal(50, sum1.FailedCount);
        Assert.Contains(logs1, m => m.Contains("一部失敗あり") && m.Contains("50"));

        var logs2 = new List<string>();
        var sum2 = FtpTransferEngine.BuildCompletedUploadBackupSummary(
            snapshotDir: Path.Combine(_tempRoot, "snap2"),
            filesDir: Path.Combine(_tempRoot, "snap2", "files"),
            manifestPath: "",
            totalTargets: 15,
            finalChecked: 10,
            finalBacked: 0,
            finalNew: 10,
            finalFailed: 3,
            finalBytes: 0,
            firstFailureReason: "/httpdocs/err.php: timeout",
            snapshots: null,
            manifestSyncRoot: null,
            usedBackupPaths: null,
            backupDirMapper: null,
            log: m => logs2.Add(m));
        Assert.False(sum2.AbortedUpload);
        Assert.Equal(0, sum2.BackedUpCount);
        Assert.Equal(5, sum2.FailedCount);
        Assert.DoesNotContain(logs2, m => m.Contains("既存ファイルはありませんでした"));
        Assert.Contains(logs2, m => m.Contains("一部確認失敗") && m.Contains("5"));
    }

    [Fact]
    public async Task ExecuteWithRetryDetailedAsync_HonorsGlobalThrottleDeadlineBeforeConnectedHttp429And503Retries()
    {
        // P2-02 (v1.5.5):
        await using var engine = new FtpTransferEngine();
        int actionCalls = 0;
        int globalThrottleWaits = 0;

        var res = await engine.ExecuteWithRetryDetailedAsync(
            action: _ =>
            {
                actionCalls++;
                if (actionCalls == 1) throw new RemoteProtocolRejectionException("429", "429 SlowDown");
                if (actionCalls == 2) throw new RemoteProtocolRejectionException("503", "503 Service Unavailable");
                return Task.CompletedTask;
            },
            reconnect: _ => throw new InvalidOperationException("Connected HTTP client should not need reconnect here"),
            targetName: "/bucket/file.dat",
            log: _ => { },
            ct: CancellationToken.None,
            retryDelayOverrideMs: 0,
            waitIfGloballyThrottledAsync: _ => { globalThrottleWaits++; return Task.CompletedTask; },
            isClientConnected: () => true);

        Assert.True(res.Success);
        Assert.Equal(3, actionCalls);
        Assert.Equal(2, globalThrottleWaits);
    }

    [Fact]
    public async Task ManagedWorkerPool_PrioritizesSecurityRejectionOverEarlierWorkerExceptionAndWritesMetadataJson()
    {
        // P2-03 (v1.5.5):
        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        ch.Writer.TryWrite(1);
        ch.Writer.TryWrite(2);
        ch.Writer.Complete();

        var ctrl = new AutoTurboConcurrencyController(EncryptionOption.Sftp, totalJobs: 2, initialWorkersOverride: 2);
        using var worker0Threw = new ManualResetEventSlim(false);
        using var cts = new CancellationTokenSource();

        var summary = await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: 2,
            fixedMaxWorkers: 2,
            controller: ctrl,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (_, _, _) => Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object())),
            disposeClientAsync: (_, _) => ValueTask.CompletedTask,
            processJobAsync: async (wid, slot, job, tok) =>
            {
                if (job == 1)
                {
                    worker0Threw.Set();
                    throw new InvalidOperationException("Generic worker parser exception");
                }
                await Task.Run(() => worker0Threw.Wait(TimeSpan.FromSeconds(5), tok), tok);
                await Task.Delay(15, tok);
                return new WorkerJobResult<object>(
                    slot.Current, false, false,
                    IsSecurityRejected: true,
                    SecurityRejectedMessage: "SSH host key mismatch detected on reconnect");
            },
            onAuthFatal: null,
            onSecurityRejected: _ => cts.Cancel(),
            onRampUp: null,
            ct: cts.Token,
            initialStaggerMs: 0);

        Assert.True(summary.SecurityRejected);
        Assert.Single(summary.UnexpectedExceptions);
        Assert.Equal("SSH host key mismatch detected on reconnect", summary.SecurityRejectedMessage);
        Assert.Equal("Generic worker parser exception", summary.UnexpectedExceptionMessage);
        Assert.Equal("SSH host key mismatch detected on reconnect", summary.FatalErrorMessage);

        var conn = new FtpConnectionInfo("prod.example.jp", 22, "deploy", "pw", EncryptionOption.Sftp);
        var bkSum = new UploadBackupSummary(true, _tempRoot, CheckedCount: 10, BackedUpCount: 7, NewFileCount: 1, FailedCount: 2, TotalBytes: 4096, WasCanceled: false, AuthFailed: false, AbortedUpload: false, AbortReason: null);
        var tr = new TransferResult(
            Completed: 0, Skipped: 0, Failed: 2, WasCanceled: false, AuthFailed: false,
            Failures: new List<FailedTransferItem>(),
            BackupSummary: bkSum,
            SecurityRejected: true,
            FatalAbortReason: summary.FatalErrorMessage,
            UnexpectedWorkerExceptionCount: 1);

        string json = FtpTransferEngine.BuildTransferResultMetadataJson(bkSum, tr, conn);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("securityRejected").GetBoolean());
        Assert.Equal("SSH host key mismatch detected on reconnect", doc.RootElement.GetProperty("fatalAbortReason").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("unexpectedWorkerExceptionCount").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("backupFailedCount").GetInt32());
        Assert.Equal(7, doc.RootElement.GetProperty("backupBackedUpCount").GetInt32());
    }

    [Fact]
    public void FfftpIniMigrator_PreservesUpTo32WorkersForFtpSftpAnd64WorkersForS3WebDav()
    {
        // v1.5.5:
        // 1) FFFTP-compatible INI only exports FTP/FTPS (IsFtpFamily) and skips non-FTP (S3/WebDAV/SFTP) by design ->
        //    Verify FTP/FTPS preserves up to 32 workers through INI export/import and S3 is reported as skipped!
        var bookmarks = new List<FtpBookmark>
        {
            new() { Name = "FtpFast", Host = "ftp.example.jp", Port = 21, User = "u", Encryption = EncryptionOption.ExplicitFtps, Workers = 32 },
            new() { Name = "FtpPlainFast", Host = "plain.example.jp", Port = 21, User = "u", Encryption = EncryptionOption.PlainFtp, Workers = 24 },
            new() { Name = "S3Fast", Host = "s3.amazonaws.com", Port = 443, User = "k", Encryption = EncryptionOption.AmazonS3, S3Bucket = "b", Workers = 64 },
            new() { Name = "WebDavFast", Host = "dav.example.jp", Port = 443, User = "u", Encryption = EncryptionOption.WebDavHttps, Workers = 64 },
            new() { Name = "SftpOver", Host = "sftp.example.jp", Port = 22, User = "u", Encryption = EncryptionOption.Sftp, Workers = 48 },
            new() { Name = "S3Over", Host = "s3.amazonaws.com", Port = 443, User = "k", Encryption = EncryptionOption.AmazonS3, S3Bucket = "b2", Workers = 96 }
        };
        string iniPath = Path.Combine(_tempRoot, "v155_workers.ini");
        var expRes = FfftpIniMigrator.ExportToIni(iniPath, bookmarks, includePasswords: false);
        Assert.Equal(2, expRes.ExportedCount);
        Assert.Equal(4, expRes.SkippedNonFtpCount);

        var imported = FfftpIniMigrator.ImportFromIni(iniPath, masterPassword: null, includeGroupPrefix: false);
        Assert.Equal(2, imported.Bookmarks.Count);
        Assert.Equal(32, imported.Bookmarks.Single(b => b.Name == "FtpFast").Workers);
        Assert.Equal(24, imported.Bookmarks.Single(b => b.Name == "FtpPlainFast").Workers);

        // 2) BookmarkManager JSON round-trip preserves up to 32 workers for FTP/SFTP and up to 64 workers for S3/WebDAV (clamping overflows)!
        string bmDir = Path.Combine(_tempRoot, "v155_bm_workers_32_64");
        Directory.CreateDirectory(bmDir);
        string? prevDir = BookmarkManager.DirectoryOverride;
        BookmarkManager.DirectoryOverride = bmDir;
        try
        {
            BookmarkManager.Save(bookmarks);
            var loaded = BookmarkManager.Load();
            Assert.Equal(32, loaded.Single(b => b.Name == "FtpFast").Workers);
            Assert.Equal(24, loaded.Single(b => b.Name == "FtpPlainFast").Workers);
            Assert.Equal(64, loaded.Single(b => b.Name == "S3Fast").Workers);
            Assert.Equal(64, loaded.Single(b => b.Name == "WebDavFast").Workers);
            Assert.Equal(32, loaded.Single(b => b.Name == "SftpOver").Workers);
            Assert.Equal(64, loaded.Single(b => b.Name == "S3Over").Workers);
        }
        finally
        {
            BookmarkManager.DirectoryOverride = prevDir;
        }
    }

    [Fact]
    public void AppSettings_V155MigrationEnablesAutoTurboByDefaultForUntouchedUsersWhilePreservingExplicitOffOrCustomWorkers()
    {
        // v1.5.5:
        const string v154UntouchedJson = """
        {
          "SettingsVersion": 4,
          "DefaultWorkers": 5,
          "EnableAutoTurboConcurrency": false
        }
        """;
        var migDefault = AppSettingsManager.DeserializeWithMigration(v154UntouchedJson);
        Assert.Equal(AppSettings.CurrentSettingsVersion, migDefault.SettingsVersion);
        Assert.True(migDefault.EnableAutoTurboConcurrency);

        const string explicitOffJson = """
        {
          "SettingsVersion": 5,
          "DefaultWorkers": 5,
          "EnableAutoTurboConcurrency": false,
          "UserExplicitlyConfiguredAutoTurbo": true
        }
        """;
        var explicitOff = AppSettingsManager.DeserializeWithMigration(explicitOffJson);
        Assert.False(explicitOff.EnableAutoTurboConcurrency);
        Assert.True(explicitOff.UserExplicitlyConfiguredAutoTurbo);

        const string legacyCustomJson = """
        {
          "SettingsVersion": 3,
          "DefaultWorkers": 2
        }
        """;
        var legacyCustom = AppSettingsManager.DeserializeWithMigration(legacyCustomJson);
        Assert.False(legacyCustom.EnableAutoTurboConcurrency);
        Assert.Equal(2, legacyCustom.DefaultWorkers);
    }

    [Fact]
    public void ServerProtectionHelper_FormatBackupFinalStatusSuffixDisplaysFailedCountEvenWhenReconciliationIsVerified()
    {
        // P2-02 (v1.6.0): Even when post-upload reconciliation of backed-up files is Verified,
        // non-zero BackupSummary.FailedCount MUST still be displayed prominently in the final status!
        var bsumWithFail = new UploadBackupSummary(
            Enabled: true,
            SnapshotDirectory: _tempRoot,
            CheckedCount: 950,
            BackedUpCount: 800,
            NewFileCount: 150,
            FailedCount: 50,
            TotalBytes: 2_000_000,
            WasCanceled: false,
            AuthFailed: false,
            AbortedUpload: false,
            AbortReason: null,
            ReconciliationStatus: BackupReconciliationStatus.Verified);

        string suffix = ServerProtectionHelper.FormatBackupFinalStatusSuffix(bsumWithFail, LocalizationManager.T);
        Assert.Contains("800", suffix);
        Assert.Contains("50", suffix);
        Assert.Contains("150", suffix);

        // When FailedCount == 0 and BackedUpCount == 800, no failure suffix appears
        var bsumClean = bsumWithFail with { FailedCount = 0 };
        string cleanSuffix = ServerProtectionHelper.FormatBackupFinalStatusSuffix(bsumClean, LocalizationManager.T);
        Assert.Contains("800", cleanSuffix);
        Assert.DoesNotContain("50", cleanSuffix);
    }

    [Fact]
    public async Task FinalizeBackupAbortedOrCanceledUploadResultAsync_PropagatesSecurityRejectionAndWritesTransferResultJson()
    {
        // P2-03 (v1.6.0):
        // 1) Pre-upload backup security rejection -> propagates SecurityRejected=true, FatalAbortReason,
        //    UnexpectedWorkerExceptionCount, AND writes transfer_result.json into SnapshotDirectory!
        string snapDir = Path.Combine(_tempRoot, "v160_p203_bk_abort");
        Directory.CreateDirectory(snapDir);
        var conn = new FtpConnectionInfo("prod.example.jp", 22, "deploy", "pw", EncryptionOption.Sftp);
        var jobs = new List<TransferJob>
        {
            new("/httpdocs/index.php", Path.Combine(_tempRoot, "index.php"), 1024, true, TransferJobKind.FileTransfer)
        };
        var abortedBk = new UploadBackupSummary(
            Enabled: true,
            SnapshotDirectory: snapDir,
            CheckedCount: 0,
            BackedUpCount: 0,
            NewFileCount: 0,
            FailedCount: 1,
            TotalBytes: 0,
            WasCanceled: false,
            AuthFailed: false,
            AbortedUpload: true,
            AbortReason: "SSH host key fingerprint mismatch during backup",
            SecurityRejected: true,
            UnexpectedWorkerExceptionCount: 1);

        var resAbort = await FtpTransferEngine.FinalizeBackupAbortedOrCanceledUploadResultAsync(
            jobs, new List<FailedTransferItem>(), abortedBk, "sftp://prod.example.jp:22|deploy", conn, "sess-160");

        Assert.True(resAbort.SecurityRejected);
        Assert.False(resAbort.AuthFailed);
        Assert.False(resAbort.WasCanceled);
        Assert.Equal("SSH host key fingerprint mismatch during backup", resAbort.FatalAbortReason);
        Assert.Equal(1, resAbort.UnexpectedWorkerExceptionCount);
        Assert.Equal(1, resAbort.Failed);

        string metaPath = Path.Combine(snapDir, "transfer_result.json");
        Assert.True(File.Exists(metaPath));
        using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(metaPath)))
        {
            Assert.True(doc.RootElement.GetProperty("securityRejected").GetBoolean());
            Assert.Equal("SSH host key fingerprint mismatch during backup", doc.RootElement.GetProperty("fatalAbortReason").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("unexpectedWorkerExceptionCount").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("backupFailedCount").GetInt32());
        }

        // 2) Pre-upload backup cancellation -> WasCanceled=true, CanceledItems preserved, AND transfer_result.json written!
        string snapCancelDir = Path.Combine(_tempRoot, "v160_p203_bk_cancel");
        Directory.CreateDirectory(snapCancelDir);
        var canceledBk = abortedBk with { SnapshotDirectory = snapCancelDir, WasCanceled = true, SecurityRejected = false, AbortReason = "キャンセルされました" };
        var resCancel = await FtpTransferEngine.FinalizeBackupAbortedOrCanceledUploadResultAsync(
            jobs, new List<FailedTransferItem>(), canceledBk, "sftp://prod.example.jp:22|deploy", conn, "sess-160");

        Assert.True(resCancel.WasCanceled);
        Assert.Equal(1, resCancel.CanceledCount);
        Assert.NotNull(resCancel.CanceledItems);
        Assert.Single(resCancel.CanceledItems!);
        Assert.True(File.Exists(Path.Combine(snapCancelDir, "transfer_result.json")));
    }

    [Fact]
    public void TransferPerformanceMonitor_MeasuresPhasesThroughputSizeBucketsAndFormatsJsonCsvReportsAccurately()
    {
        // v1.6.0: Deterministic mock-clock verification of phase timing, MB/s, files/s, size buckets, & report formatting!
        TimeSpan fakeElapsed = TimeSpan.Zero;
        var mon = new TransferPerformanceMonitor(
            protocolName: "ExplicitFtps",
            direction: "Upload",
            autoTurboEnabled: true,
            backupEnabled: true,
            totalJobs: 10,
            initialWorkers: 5,
            elapsedProvider: () => fakeElapsed,
            startedAtUtc: new DateTime(2026, 12, 15, 5, 0, 0, DateTimeKind.Utc));

        using (mon.MeasurePhase(TransferPhaseKind.ParentPreScan))
        {
            fakeElapsed += TimeSpan.FromSeconds(1);
        }
        using (mon.MeasurePhase(TransferPhaseKind.PreUploadBackup))
        {
            fakeElapsed += TimeSpan.FromSeconds(2);
        }
        using (mon.MeasurePhase(TransferPhaseKind.FileTransfer))
        {
            for (int i = 0; i < 8; i++)
            {
                fakeElapsed += TimeSpan.FromSeconds(0.5);
                mon.RecordFileCompleted(2L * 1024 * 1024); // 2 MB -> Large bucket
                mon.RecordActiveWorkersSample(12);
                mon.CaptureLiveSnapshot(12, 12, 0, 0, 0, AutoTurboPhaseState.Optimized);
            }
        }
        mon.RecordFileSkipped();
        mon.RecordFileFailed();
        mon.RecordRetry();
        mon.RecordReconnect();
        mon.RecordThrottleHit(TimeSpan.FromSeconds(1.5));

        var report = mon.BuildFinalReport(
            finalTargetWorkers: 12,
            optimalWorkersCandidate: 12,
            baselineInitialMBps: 2.0,
            optimalMBps: 4.0,
            speedImprovementPercent: 100.0);

        Assert.Equal(TimeSpan.FromSeconds(7), report.TotalWallDuration);
        Assert.Equal(8, report.CompletedFiles);
        Assert.Equal(1, report.SkippedFiles);
        Assert.Equal(1, report.FailedFiles);
        Assert.Equal(16L * 1024 * 1024, report.TransferredBytes);
        Assert.Equal(FileSizeBucket.Large, report.DominantSizeBucket);
        Assert.Equal(12, report.MaxActiveWorkers);
        Assert.Equal(12, report.OptimalWorkersCandidate);
        Assert.Equal(1, report.RetryCount);
        Assert.Equal(1, report.ReconnectCount);
        Assert.Equal(1, report.ThrottleHitCount);
        Assert.Equal(TimeSpan.FromSeconds(1), report.PhaseWallDurations[TransferPhaseKind.ParentPreScan]);
        Assert.Equal(TimeSpan.FromSeconds(2), report.PhaseWallDurations[TransferPhaseKind.PreUploadBackup]);
        Assert.Equal(TimeSpan.FromSeconds(4), report.PhaseWallDurations[TransferPhaseKind.FileTransfer]);

        string text = report.FormatTextReport(LocalizationManager.T);
        Assert.Contains("12", text);
        Assert.Contains("+100.0%", text);

        string json = report.ToJson();
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(8, doc.RootElement.GetProperty("completedFiles").GetInt32());
        Assert.Equal(12, doc.RootElement.GetProperty("optimalWorkersCandidate").GetInt32());

        string csv = report.ToCsv();
        Assert.Contains("ExplicitFtps", csv);
        Assert.Contains("Large", csv);
    }

    [Fact]
    public void ThroughputAutoTurboOptimizer_RampsUpOnImprovementStepsDownOnDegradationAndPreventsOscillationAndSizeBucketConfusion()
    {
        // v1.6.0 Auto-Turbo 2.0: Deterministic speed-curve verification!
        // Optimal speed is at 12 workers (18 MB/s). At 16 workers speed drops to 13 MB/s (-27.8%) -> steps back to 12!
        var opt = new ThroughputAutoTurboOptimizer(
            EncryptionOption.ExplicitFtps,
            windowDuration: TimeSpan.FromSeconds(3),
            stabilizationDelay: TimeSpan.FromSeconds(1),
            reevaluationInterval: TimeSpan.FromSeconds(60),
            rampUpImproveThreshold: 0.05,
            stepDownDropThreshold: 0.10,
            minRemainingJobsToProbe: 5);

        // Init anchor at t=0.5s
        var d0 = opt.EvaluateWindow(0.5, 0, 0, currentTargetWorkers: 5, actualActiveWorkers: 5, effectiveSafetyCeiling: 32, hasConfirmedServerCap: false, remainingPendingJobs: 500, dominantBucket: FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.None, d0.Action);

        // Window 1 (t=4.0s, dt=3.5s): 5 workers @ 8 MB/s (28 MB) -> baseline established -> probes 5 -> 8!
        long b1 = (long)(28.0 * 1024 * 1024);
        var d1 = opt.EvaluateWindow(4.0, b1, 14, currentTargetWorkers: 5, actualActiveWorkers: 5, effectiveSafetyCeiling: 32, hasConfirmedServerCap: false, remainingPendingJobs: 486, dominantBucket: FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.RampUp, d1.Action);
        Assert.Equal(8, d1.TargetWorkers);

        // While active workers haven't caught up to target 8 yet (only 6 active) -> MUST NOT learn premature speed!
        var dPartial = opt.EvaluateWindow(8.5, b1 + (long)(10.0 * 1024 * 1024), 20, currentTargetWorkers: 8, actualActiveWorkers: 6, effectiveSafetyCeiling: 32, hasConfirmedServerCap: false, remainingPendingJobs: 480, dominantBucket: FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.None, dPartial.Action);

        // Window 2 (t=12.0s, dt=3.5s): 8 workers active @ 14 MB/s (+75%) -> ramps 8 -> 12!
        long b2 = b1 + (long)(10.0 * 1024 * 1024) + (long)(49.0 * 1024 * 1024);
        var d2 = opt.EvaluateWindow(12.0, b2, 44, currentTargetWorkers: 8, actualActiveWorkers: 8, effectiveSafetyCeiling: 32, hasConfirmedServerCap: false, remainingPendingJobs: 456, dominantBucket: FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.RampUp, d2.Action);
        Assert.Equal(12, d2.TargetWorkers);

        // Window 3 (t=16.0s, dt=4.0s): 12 workers active @ 18 MB/s -> ramps 12 -> 16!
        long b3 = b2 + (long)(72.0 * 1024 * 1024);
        var d3 = opt.EvaluateWindow(16.0, b3, 80, currentTargetWorkers: 12, actualActiveWorkers: 12, effectiveSafetyCeiling: 32, hasConfirmedServerCap: false, remainingPendingJobs: 420, dominantBucket: FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.RampUp, d3.Action);
        Assert.Equal(16, d3.TargetWorkers);
        Assert.Equal(12, opt.BestWorkers);

        // Window 4 (t=20.0s, dt=4.0s): 16 workers drops to 13 MB/s (-27.8%) -> steps back down to 12!
        long b4 = b3 + (long)(52.0 * 1024 * 1024);
        var d4 = opt.EvaluateWindow(20.0, b4, 106, currentTargetWorkers: 16, actualActiveWorkers: 16, effectiveSafetyCeiling: 32, hasConfirmedServerCap: false, remainingPendingJobs: 394, dominantBucket: FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.StepDownToBest, d4.Action);
        Assert.Equal(12, d4.TargetWorkers);
        Assert.Equal(AutoTurboPhaseState.BackingOff, d4.PhaseState);

        // Size bucket suddenly switches from Large -> Small: MUST re-baseline instead of wrongly comparing Large MB/s against Small MB/s!
        long b5 = b4 + (long)(2.0 * 1024 * 1024);
        var dBucketShift = opt.EvaluateWindow(25.0, b5, 306, currentTargetWorkers: 12, actualActiveWorkers: 12, effectiveSafetyCeiling: 32, hasConfirmedServerCap: false, remainingPendingJobs: 194, dominantBucket: FileSizeBucket.Small);
        Assert.Equal(AutoTurboSpeedAction.None, dBucketShift.Action);
        Assert.Equal(12, dBucketShift.TargetWorkers);
    }

    [Fact]
    public void AutoTurboConcurrencyController_TryApplyThroughputAdjustmentNeverExceedsEffectiveSafetyCeiling()
    {
        // v1.6.0: Safety ceiling (e.g. learned server cap = 8) strictly outranks throughput optimization requests (e.g. 16)!
        DateTime fakeNow = new DateTime(2026, 12, 15, 5, 30, 0, DateTimeKind.Utc);
        var ctrl = new AutoTurboConcurrencyController(
            EncryptionOption.ExplicitFtps, totalJobs: 500,
            learnedSiteCap: 8,
            utcNowProvider: () => fakeNow);

        var (changed1, prev1, applied1) = ctrl.TryApplyThroughputAdjustment(16);
        Assert.True(changed1);
        Assert.Equal(5, prev1);
        Assert.Equal(8, applied1); // Clamped strictly to safety ceiling 8!

        // Stepping down for better speed (8 -> 6) is allowed without lowering safety ceiling 8
        var (changed2, prev2, applied2) = ctrl.TryApplyThroughputAdjustment(6);
        Assert.True(changed2);
        Assert.Equal(8, prev2);
        Assert.Equal(6, applied2);
        Assert.Equal(8, ctrl.EffectiveCeiling);

        // SitePerformanceProfileCache stores & expires after TTL cleanly without credentials
        var profCache = new SitePerformanceProfileCache(ttl: TimeSpan.FromMinutes(60), utcNowProvider: () => fakeNow);
        profCache.RecordProfile(new SitePerformanceProfile("ftp://h:21|u", EncryptionOption.ExplicitFtps, "Upload", false, FileSizeBucket.Small, 12, 15.5, 180.0, 1000, fakeNow));
        Assert.True(profCache.TryGetProfile("ftp://h:21|u", "Upload", false, FileSizeBucket.Small, out var prof));
        Assert.Equal(12, prof.OptimalWorkers);

        fakeNow = fakeNow.AddMinutes(61);
        Assert.False(profCache.TryGetProfile("ftp://h:21|u", "Upload", false, FileSizeBucket.Small, out _));
    }

    [Fact]
    public async Task TransferBenchmarkHarness_RunsControlledAutoTurbo2PoolBenchmarkWithFullIntegrity()
    {
        // v1.6.0: Exercise developer benchmark harness end-to-end on real RunManagedWorkerPoolWithSlotAsync!
        var spec = new BenchmarkScenarioSpec(
            Name: "SmallBatch40",
            Protocol: EncryptionOption.ExplicitFtps,
            FileCount: 40,
            FileSizeBytes: 8192,
            SimulatedOptimalConcurrency: 8,
            SimulatedServerLimit: 10,
            BaseLatencyMs: 2);

        var autoMetrics = await TransferBenchmarkHarness.RunControlledPoolBenchmarkAsync(spec, enableAutoTurbo: true, fixedWorkers: 5);
        var fixedMetrics = await TransferBenchmarkHarness.RunControlledPoolBenchmarkAsync(spec, enableAutoTurbo: false, fixedWorkers: 5);

        Assert.True(autoMetrics.IntegrityVerified);
        Assert.Equal(40, autoMetrics.CompletedFiles);
        Assert.Equal(0, autoMetrics.FailedFiles);
        Assert.True(autoMetrics.MaxActiveWorkers >= 1);

        Assert.True(fixedMetrics.IntegrityVerified);
        Assert.Equal(40, fixedMetrics.CompletedFiles);
        Assert.Equal(0, fixedMetrics.FailedFiles);
    }

    [Fact]
    public void ThroughputAutoTurboOptimizer_SettlesFromBackingOffToOptimizedAndResetsBaselineDuringStabilization()
    {
        // v1.6.1:
        // 1) Stabilization delay after concurrency change resets transient byte/time baseline so old-worker bytes don't pollute the next window!
        // 2) After BackingOff to best workers (12), once throughput stabilizes at 12 workers, phase MUST transition BackingOff -> Optimized!
        var opt = new ThroughputAutoTurboOptimizer(
            EncryptionOption.ExplicitFtps,
            windowDuration: TimeSpan.FromSeconds(3),
            stabilizationDelay: TimeSpan.FromSeconds(2),
            reevaluationInterval: TimeSpan.FromSeconds(60),
            rampUpImproveThreshold: 0.05,
            stepDownDropThreshold: 0.10,
            minRemainingJobsToProbe: 5);

        opt.EvaluateWindow(0.5, 0, 0, 5, 5, 32, false, 500, FileSizeBucket.Large);
        long b1 = (long)(30.0 * 1024 * 1024); // 5w @ ~8.57 MB/s -> ramps 5 -> 8 at t=4.0
        var d1 = opt.EvaluateWindow(4.0, b1, 15, 5, 5, 32, false, 485, FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.RampUp, d1.Action);
        Assert.Equal(8, d1.TargetWorkers);

        // At t=5.0 (within 2s stabilization delay after t=4.0), transient spike of 100 MB MUST be discarded as stabilization baseline reset!
        long bTransient = b1 + (long)(100.0 * 1024 * 1024);
        var dStab = opt.EvaluateWindow(5.0, bTransient, 65, 8, 8, 32, false, 435, FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.None, dStab.Action);

        // At t=8.5 (3.5s after stabilization reset at t=5.0), 8w actually delivers only 14 MB (4 MB/s, far below 8.57 MB/s!) ->
        // Proves transient 100 MB did NOT pollute the window! Immediately backs off 8 -> 5!
        long bSlow = bTransient + (long)(14.0 * 1024 * 1024);
        var dBack = opt.EvaluateWindow(8.5, bSlow, 72, 8, 8, 32, false, 428, FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.StepDownToBest, dBack.Action);
        Assert.Equal(5, dBack.TargetWorkers);
        Assert.Equal(AutoTurboPhaseState.BackingOff, dBack.PhaseState);

        // At t=10.0 (stabilization reset after backoff at t=8.5)
        long bPostBack = bSlow + (long)(12.0 * 1024 * 1024);
        opt.EvaluateWindow(10.0, bPostBack, 78, 5, 5, 32, false, 422, FileSizeBucket.Large);

        // At t=13.5 (3.5s at 5w delivering ~8.57 MB/s again -> stable within -10%..+5%) -> MUST transition BackingOff -> Optimized!
        long bSettled = bPostBack + (long)(30.0 * 1024 * 1024);
        var dOpt = opt.EvaluateWindow(13.5, bSettled, 93, 5, 5, 32, false, 407, FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.LockOptimal, dOpt.Action);
        Assert.Equal(AutoTurboPhaseState.Optimized, dOpt.PhaseState);
        Assert.Equal(AutoTurboPhaseState.Optimized, opt.PhaseState);
    }

    [Fact]
    public void TransferPerformanceMonitor_TracksRetriedBytesPriorPhasesAndPostPhaseReconciliationConsistently()
    {
        // v1.6.1: Verify retry byte deduction + RetriedBytes tracking + prior sequential phases + WithPostPhaseDuration!
        TimeSpan fakeElapsed = TimeSpan.Zero;
        var mon = new TransferPerformanceMonitor(
            "Sftp", "Upload", autoTurboEnabled: true, backupEnabled: true, totalJobs: 2, initialWorkers: 5,
            elapsedProvider: () => fakeElapsed,
            startedAtUtc: new DateTime(2026, 12, 15, 6, 0, 0, DateTimeKind.Utc));

        mon.AddPriorPhaseDurations(new Dictionary<TransferPhaseKind, TimeSpan>
        {
            [TransferPhaseKind.LocalScan] = TimeSpan.FromSeconds(1),
            [TransferPhaseKind.PreUploadBackup] = TimeSpan.FromSeconds(3)
        });

        // Simulate partial stream of 512KB that retries and then succeeds with 1MB
        fakeElapsed += TimeSpan.FromSeconds(2);
        mon.RecordBytesProgress(512 * 1024);
        mon.RecordBytesProgress(-(512 * 1024));
        mon.RecordRetriedBytes(512 * 1024);
        mon.RecordRetry();
        mon.RecordReconnect();
        mon.RecordThrottleWait(TimeSpan.FromSeconds(1.2));
        mon.RecordFileCompleted(1024 * 1024);

        Assert.Equal(1024 * 1024, mon.TransferredBytes);
        Assert.Equal(512 * 1024, mon.RetriedBytes);

        var baseReport = mon.BuildFinalReport(finalTargetWorkers: 8);
        // TotalWallDuration = monitorElapsed(2s) + LocalScan(1s) + PreUploadBackup(3s) = 6s
        Assert.Equal(TimeSpan.FromSeconds(6), baseReport.TotalWallDuration);
        Assert.Equal(512 * 1024, baseReport.RetriedBytes);
        Assert.Equal(1, baseReport.RetryCount);
        Assert.Equal(1, baseReport.ReconnectCount);
        Assert.Equal(TimeSpan.FromSeconds(1.2), baseReport.TotalGlobalThrottleWait);

        // Add post-upload BackupReconciliation (+2s) -> TotalWallDuration becomes 8s!
        var finalReport = baseReport.WithPostPhaseDuration(TransferPhaseKind.BackupReconciliation, TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(8), finalReport.TotalWallDuration);
        Assert.Equal(TimeSpan.FromSeconds(2), finalReport.PhaseWallDurations[TransferPhaseKind.BackupReconciliation]);
        Assert.Contains("RetryBytes=", finalReport.FormatTextReport(LocalizationManager.T));
        using var doc = System.Text.Json.JsonDocument.Parse(finalReport.ToJson());
        Assert.Equal(512 * 1024, doc.RootElement.GetProperty("retriedBytes").GetInt64());
    }

    [Fact]
    public async Task ExecuteWithRetryDetailedAsync_InvokesRetryAndReconnectTelemetryCallbacksOnTransientFailure()
    {
        // v1.6.1: Verify ExecuteWithRetryDetailedAsync fires onRetryAttempt and onReconnectAttempt accurately!
        await using var engine = new FtpTransferEngine();
        int actionCalls = 0;
        int retryHits = 0;
        int reconnectHits = 0;

        var res = await engine.ExecuteWithRetryDetailedAsync(
            action: _ =>
            {
                actionCalls++;
                if (actionCalls <= 2) throw new IOException("Transient drop");
                return Task.CompletedTask;
            },
            reconnect: _ => Task.CompletedTask,
            targetName: "/httpdocs/data.bin",
            log: _ => { },
            ct: CancellationToken.None,
            retryDelayOverrideMs: 0,
            onRetryAttempt: () => retryHits++,
            onReconnectAttempt: () => reconnectHits++);

        Assert.True(res.Success);
        Assert.Equal(3, actionCalls);
        Assert.Equal(2, retryHits);
        Assert.Equal(2, reconnectHits);
    }

    [Fact]
    public void ThroughputAutoTurboOptimizer_LearnedOptimalHintGuidesRampUpWithoutExceedingSafetyCeiling()
    {
        // v1.6.1: Previous learned optimal hint = 20, but current safety ceiling = 10 ->
        // Must NEVER jump above safety ceiling 10, while guiding step size smoothly toward safe ceiling!
        var opt = new ThroughputAutoTurboOptimizer(
            EncryptionOption.ExplicitFtps,
            windowDuration: TimeSpan.FromSeconds(3),
            stabilizationDelay: TimeSpan.Zero,
            learnedOptimalHint: 20);

        opt.EvaluateWindow(0.5, 0, 0, 5, 5, effectiveSafetyCeiling: 10, hasConfirmedServerCap: true, remainingPendingJobs: 200, dominantBucket: FileSizeBucket.Large);
        var d1 = opt.EvaluateWindow(4.0, (long)(35.0 * 1024 * 1024), 10, 5, 5, effectiveSafetyCeiling: 10, hasConfirmedServerCap: true, remainingPendingJobs: 190, dominantBucket: FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.RampUp, d1.Action);
        Assert.True(d1.TargetWorkers > 5 && d1.TargetWorkers <= 10);

        var d2 = opt.EvaluateWindow(7.5, (long)(90.0 * 1024 * 1024), 30, d1.TargetWorkers, d1.TargetWorkers, effectiveSafetyCeiling: 10, hasConfirmedServerCap: true, remainingPendingJobs: 170, dominantBucket: FileSizeBucket.Large);
        Assert.True(d2.TargetWorkers <= 10);
    }

    [Fact]
    public void ThroughputAutoTurboOptimizer_ProbesDownwardWhenNetworkDegradesAfterOptimizationAndAdaptsToNewOptimal()
    {
        // P2-01 (v1.6.2):
        // 1) Optimizer finds 12 workers optimal (18 MB/s) and locks Optimized.
        // 2) Mid-transfer network degrades: at 12 workers speed drops to 8 MB/s (-55%).
        // 3) Optimizer MUST probe downward (ProbeDown: 12 -> 9), observe 12 MB/s (+50% over degraded 8 MB/s) at 9 workers,
        //    continue probing downward (9 -> 7), observe 14 MB/s (+16.7%) at 7 workers, and adopt 7 workers as new BestWorkers!
        var opt = new ThroughputAutoTurboOptimizer(
            EncryptionOption.ExplicitFtps,
            windowDuration: TimeSpan.FromSeconds(3),
            stabilizationDelay: TimeSpan.FromSeconds(1),
            reevaluationInterval: TimeSpan.FromSeconds(60),
            rampUpImproveThreshold: 0.05,
            stepDownDropThreshold: 0.10,
            minRemainingJobsToProbe: 5);

        opt.EvaluateWindow(0.5, 0, 0, 12, 12, 32, false, 1000, FileSizeBucket.Large);
        long b1 = (long)(63.0 * 1024 * 1024); // 3.5s @ 18 MB/s -> baseline at 12w, ramps 12 -> 16
        var d1 = opt.EvaluateWindow(4.0, b1, 30, 12, 12, 32, false, 970, FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.RampUp, d1.Action);
        Assert.Equal(16, d1.TargetWorkers);

        // Stabilization reset at t=4.5s
        opt.EvaluateWindow(4.5, b1, 30, 16, 16, 32, false, 970, FileSizeBucket.Large);

        // Window at 16w drops to 13 MB/s -> steps back to 12w (BackingOff)
        long b2 = b1 + (long)(45.5 * 1024 * 1024);
        var d2 = opt.EvaluateWindow(8.0, b2, 52, 16, 16, 32, false, 948, FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.StepDownToBest, d2.Action);
        Assert.Equal(12, d2.TargetWorkers);

        // Stabilization reset at t=8.5s -> settle at 12w @ 18 MB/s -> Optimized!
        opt.EvaluateWindow(8.5, b2, 52, 12, 12, 32, false, 948, FileSizeBucket.Large);
        long b3 = b2 + (long)(63.0 * 1024 * 1024);
        var d3 = opt.EvaluateWindow(12.0, b3, 82, 12, 12, 32, false, 918, FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.LockOptimal, d3.Action);
        Assert.Equal(AutoTurboPhaseState.Optimized, opt.PhaseState);
        Assert.Equal(12, opt.BestWorkers);

        // Network degrades while Optimized at 12w: delivers only 8 MB/s (28 MB / 3.5s -> -55%) -> MUST trigger ProbeDown (12 -> 9)!
        long b4 = b3 + (long)(28.0 * 1024 * 1024);
        var dDown1 = opt.EvaluateWindow(15.5, b4, 96, 12, 12, 32, false, 904, FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.ProbeDown, dDown1.Action);
        Assert.Equal(9, dDown1.TargetWorkers);

        // Stabilization reset at t=16.0s -> at 9w achieves 12 MB/s (+50% over degraded 8 MB/s!) -> probes lower (9 -> 7)!
        opt.EvaluateWindow(16.0, b4, 96, 9, 9, 32, false, 904, FileSizeBucket.Large);
        long b5 = b4 + (long)(42.0 * 1024 * 1024);
        var dDown2 = opt.EvaluateWindow(19.5, b5, 117, 9, 9, 32, false, 883, FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.ProbeDown, dDown2.Action);
        Assert.Equal(7, dDown2.TargetWorkers);
        Assert.Equal(9, opt.BestWorkers);

        // Stabilization reset at t=20.0s -> at 7w achieves 12.1 MB/s (within -10%..+5% of 12 MB/s) -> settles Optimized at 7w!
        opt.EvaluateWindow(20.0, b5, 117, 7, 7, 32, false, 883, FileSizeBucket.Large);
        long b6 = b5 + (long)(42.35 * 1024 * 1024);
        var dSettled = opt.EvaluateWindow(23.5, b6, 138, 7, 7, 32, false, 862, FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.LockOptimal, dSettled.Action);
        Assert.Equal(AutoTurboPhaseState.Optimized, opt.PhaseState);
        Assert.Equal(7, opt.BestWorkers);
    }

    [Fact]
    public void TransferPerformanceMonitor_TracksWindowLocalSizeBucketsWindowMinActiveWorkersAndClearsStaleBestOnThrottle()
    {
        // P2-02 (v1.6.2):
        // 1) Cumulative 100 Small files followed by 2 Large files in the new window ->
        //    CaptureWindowObservation MUST report Large (window-local), NOT Small (cumulative)!
        TimeSpan fakeElapsed = TimeSpan.Zero;
        var mon = new TransferPerformanceMonitor("ExplicitFtps", "Upload", true, false, 102, 5, () => fakeElapsed);
        for (int i = 0; i < 100; i++)
        {
            mon.RecordFileCompleted(4 * 1024); // Small
            mon.RecordActiveWorkersSample(5);
        }
        var obsSmall = mon.CaptureWindowObservation(5, resetAfterCapture: true);
        Assert.Equal(FileSizeBucket.Small, obsSmall.DominantBucket);
        Assert.Equal(100, obsSmall.CompletedFilesInWindow);

        // Next window transfers only Large files (2 MB each) while active workers ramp 5 -> 8 -> 12
        mon.RecordActiveWorkersSample(5);
        mon.RecordActiveWorkersSample(8);
        mon.RecordActiveWorkersSample(12);
        mon.RecordFileCompleted(2L * 1024 * 1024);
        mon.RecordFileCompleted(2L * 1024 * 1024);

        var obsLarge = mon.CaptureWindowObservation(12, resetAfterCapture: false);
        Assert.Equal(FileSizeBucket.Large, obsLarge.DominantBucket); // Window-local is Large!
        Assert.Equal(FileSizeBucket.Small, mon.GetDominantSizeBucket()); // Cumulative is still Small
        Assert.Equal(5, obsLarge.MinActiveWorkers); // Min active across window was 5, NOT 12!

        // 2) Optimizer rejects window whose min/avg active workers didn't sustain target 12!
        var opt = new ThroughputAutoTurboOptimizer(EncryptionOption.ExplicitFtps, windowDuration: TimeSpan.FromSeconds(3), stabilizationDelay: TimeSpan.Zero);
        opt.EvaluateWindow(0.5, 0, 0, 12, 12, 32, false, 200, FileSizeBucket.Large);
        var dUnsustained = opt.EvaluateWindow(4.0, 20L * 1024 * 1024, 10, 12, 12, 32, false, 190, FileSizeBucket.Large, windowMinActiveWorkers: 5, windowAvgActiveWorkers: 8.0);
        Assert.Equal(AutoTurboSpeedAction.None, dUnsustained.Action);
        Assert.Null(opt.BestWorkers); // Must NOT learn un-sustained 12w speed!

        // 3) NotifyServerThrottleOrSafetyBackoff MUST NOT keep stale BestMBps from 12w when capped to unmeasured 6w!
        opt.EvaluateWindow(8.0, 60L * 1024 * 1024, 30, 12, 12, 32, false, 170, FileSizeBucket.Large, windowMinActiveWorkers: 12, windowAvgActiveWorkers: 12.0);
        Assert.Equal(12, opt.BestWorkers);
        Assert.True(opt.BestMBps > 0);
        opt.NotifyServerThrottleOrSafetyBackoff(8.5, safeLimit: 6);
        Assert.Null(opt.BestWorkers); // 6w was never measured -> cleared instead of pairing 6w with 12w speed!
        Assert.Null(opt.BestMBps);
    }

    [Fact]
    public void AutoTurboConcurrencyController_DiscardsStaleThroughputAdjustmentWhenSafetyEpochAdvancesOrCooldownActive()
    {
        // P2-03 (v1.6.2):
        DateTime fakeNow = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        var ctrl = new AutoTurboConcurrencyController(
            EncryptionOption.ExplicitFtps, totalJobs: 300,
            initialWorkersOverride: 8,
            utcNowProvider: () => fakeNow,
            throttleCoalesceWindowOverride: TimeSpan.FromSeconds(2));

        long epochBefore = ctrl.SafetyEpoch;

        // Sibling worker hits TemporaryCongestion (8 -> 7) while optimizer is computing a step-up to 12!
        var tempAdj = ctrl.RecordThrottleSignal(ConcurrencyErrorSeverity.TemporaryCongestion, activeWorkerCountHint: 8);
        Assert.True(tempAdj.Applied);
        Assert.Equal(7, ctrl.CurrentLimit);
        Assert.True(ctrl.SafetyEpoch > epochBefore);
        Assert.True(ctrl.IsInTemporaryBackoffCooldown);

        // Stale throughput decision carrying old epochBefore MUST be discarded!
        var staleRes = ctrl.TryApplyThroughputAdjustment(12, expectedSafetyEpoch: epochBefore);
        Assert.False(staleRes.Changed);
        Assert.Equal(7, ctrl.CurrentLimit);

        // Even with current SafetyEpoch, stepping UP during temporary backoff cooldown or active global throttle MUST be rejected!
        var cooldownRes = ctrl.TryApplyThroughputAdjustment(10, expectedSafetyEpoch: ctrl.SafetyEpoch, isGlobalThrottleActive: false);
        Assert.False(cooldownRes.Changed);
        Assert.Equal(7, ctrl.CurrentLimit);

        // After cooldown expires (5s later), global throttle active STILL blocks step-up; once clear, step-up succeeds!
        fakeNow = fakeNow.AddSeconds(5);
        Assert.False(ctrl.IsInTemporaryBackoffCooldown);
        var throttledRes = ctrl.TryApplyThroughputAdjustment(10, expectedSafetyEpoch: ctrl.SafetyEpoch, isGlobalThrottleActive: true);
        Assert.False(throttledRes.Changed);

        var okRes = ctrl.TryApplyThroughputAdjustment(10, expectedSafetyEpoch: ctrl.SafetyEpoch, isGlobalThrottleActive: false);
        Assert.True(okRes.Changed);
        Assert.Equal(10, ctrl.CurrentLimit);
    }

    [Fact]
    public async Task ManagedWorkerPool_TracksExactActiveWorkersInManualModeAndInvokesPeriodicThroughputTrigger()
    {
        // P2-06 + P2-01 (v1.6.2):
        // 1) Manual mode configured for 16 workers, but only 3 workers succeed in connecting ->
        //    WorkerPoolRuntimeCounters MUST report ActiveWorkers <= 3 and MaxConcurrentActive == 3 (NEVER 16)!
        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        for (int i = 0; i < 6; i++) ch.Writer.TryWrite(i);
        ch.Writer.Complete();

        var counters = new WorkerPoolRuntimeCounters();
        int maxObservedLiveActive = 0;

        var summary = await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: 6,
            fixedMaxWorkers: 16,
            controller: null,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (wid, _, _) =>
            {
                if (wid >= 3)
                    return Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.TransientFailed, null, "Limit"));
                return Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object()));
            },
            disposeClientAsync: (_, _) => ValueTask.CompletedTask,
            processJobAsync: async (_, slot, _, tok) =>
            {
                int act = counters.ActiveWorkers;
                if (act > maxObservedLiveActive) maxObservedLiveActive = act;
                await Task.Delay(10, tok);
                return new WorkerJobResult<object>(slot.Current, CompletedForRampUp: false, IsAuthFatal: false);
            },
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: CancellationToken.None,
            initialStaggerMs: 0,
            runtimeCounters: counters);

        Assert.Equal(3, summary.MaxConcurrentActive);
        Assert.Equal(3, counters.MaxConcurrentActive);
        Assert.True(maxObservedLiveActive >= 1 && maxObservedLiveActive <= 3);
        Assert.Equal(0, counters.ActiveWorkers);
        Assert.Equal(0, counters.ConnectingWorkers);

        // 2) Auto-Turbo periodic mid-transfer evaluation via counters.RequestThroughputEvaluation() triggers evaluator mid-job!
        var ch2 = System.Threading.Channels.Channel.CreateUnbounded<int>();
        ch2.Writer.TryWrite(1);
        ch2.Writer.Complete();
        var ctrl2 = new AutoTurboConcurrencyController(EncryptionOption.ExplicitFtps, totalJobs: 1, initialWorkersOverride: 1);
        var counters2 = new WorkerPoolRuntimeCounters();
        int periodicEvalCount = 0;

        await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
            jobReader: ch2.Reader,
            totalJobCount: 1,
            fixedMaxWorkers: 1,
            controller: ctrl2,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (_, _, _) => Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object())),
            disposeClientAsync: (_, _) => ValueTask.CompletedTask,
            processJobAsync: (_, slot, _, _) =>
            {
                // Simulate mid-transfer periodic progress tick during a large file upload
                counters2.RequestThroughputEvaluation();
                return Task.FromResult(new WorkerJobResult<object>(slot.Current, CompletedForRampUp: false, IsAuthFatal: false));
            },
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: CancellationToken.None,
            initialStaggerMs: 0,
            onJobCompletedEvaluateThroughput: (_, _, _) => { Interlocked.Increment(ref periodicEvalCount); return null; },
            runtimeCounters: counters2);

        Assert.Equal(1, periodicEvalCount);
    }

    [Fact]
    public async Task FinalizeBackupAbortedOrCanceledUploadResultAsync_UpdatesPerformanceReportAndRecordsResultSavePhase()
    {
        // P2-05 (v1.6.2): Early backup abort/cancel MUST produce a fresh PerformanceReport (clearing stale prior report),
        // include prior phase durations (LocalScan, PreUploadBackup), and include CanceledFiles & SpeedImprovementBasis/DiscardedBytes support!
        string snapDir = Path.Combine(_tempRoot, "v162_p205_early_abort");
        Directory.CreateDirectory(snapDir);
        var conn = new FtpConnectionInfo("prod.example.jp", 21, "user", "pw", EncryptionOption.ExplicitFtps);
        var jobs = new List<TransferJob>
        {
            new("/httpdocs/a.html", Path.Combine(_tempRoot, "a.html"), 512, true, TransferJobKind.FileTransfer),
            new("/httpdocs/b.html", Path.Combine(_tempRoot, "b.html"), 512, true, TransferJobKind.FileTransfer)
        };
        var canceledBk = new UploadBackupSummary(
            Enabled: true, SnapshotDirectory: snapDir, CheckedCount: 1, BackedUpCount: 0, NewFileCount: 1, FailedCount: 0,
            TotalBytes: 0, WasCanceled: true, AuthFailed: false, AbortedUpload: true, AbortReason: "ユーザーキャンセル");
        var prior = new Dictionary<TransferPhaseKind, TimeSpan>
        {
            [TransferPhaseKind.LocalScan] = TimeSpan.FromSeconds(1.5),
            [TransferPhaseKind.PreUploadBackup] = TimeSpan.FromSeconds(2.5)
        };
        TransferPerformanceReport? capturedReport = null;

        var res = await FtpTransferEngine.FinalizeBackupAbortedOrCanceledUploadResultAsync(
            jobs, new List<FailedTransferItem>(), canceledBk, "ftp://prod.example.jp:21|user", conn, "sess-162",
            priorPhaseDurations: prior, enableAutoTurbo: true, initialWorkers: 5,
            onReportBuilt: r => capturedReport = r);

        Assert.NotNull(res.PerformanceReport);
        Assert.Same(res.PerformanceReport, capturedReport);
        Assert.Equal(2, res.PerformanceReport!.CanceledFiles);
        Assert.True(res.PerformanceReport.TotalWallDuration >= TimeSpan.FromSeconds(4.0));
        Assert.Equal(TimeSpan.FromSeconds(1.5), res.PerformanceReport.PhaseWallDurations[TransferPhaseKind.LocalScan]);
        Assert.Equal(TimeSpan.FromSeconds(2.5), res.PerformanceReport.PhaseWallDurations[TransferPhaseKind.PreUploadBackup]);

        // Also verify DiscardedBytes vs RetriedBytes & WorkerSubPhaseDurations do NOT inflate TotalWallDuration!
        TimeSpan fakeElapsed = TimeSpan.FromSeconds(3);
        var mon = new TransferPerformanceMonitor("Sftp", "Upload", true, false, 2, 5, () => fakeElapsed);
        mon.AddWorkerSubPhaseDuration(TransferPhaseKind.ServerConnect, TimeSpan.FromSeconds(2));
        mon.AddWorkerSubPhaseDuration(TransferPhaseKind.CommitAndSwap, TimeSpan.FromSeconds(1.5));
        mon.RecordRetriedBytes(1024);
        mon.RecordDiscardedBytes(2048);
        mon.RecordFileCanceled();
        var rep = mon.BuildFinalReport(5, speedImprovementPercent: 45.0, speedImprovementBasis: "files/s");
        Assert.Equal(TimeSpan.FromSeconds(3), rep.TotalWallDuration); // Worker sub-phases NEVER double-count wall time!
        Assert.Equal(1024, rep.RetriedBytes);
        Assert.Equal(2048, rep.DiscardedBytes);
        Assert.Equal(1, rep.CanceledFiles);
        Assert.Equal("files/s", rep.SpeedImprovementBasis);
        string txt = rep.FormatTextReport(LocalizationManager.T);
        Assert.Contains("+45.0% [files/s]", txt);
        Assert.Contains("ServerConnect=2.00s", txt);
        Assert.Contains("CommitAndSwap=1.50s", txt);
        Assert.Contains("DiscardedBytes=", txt);
    }

    [Fact]
    public async Task TransferBenchmarkHarness_UsesActualAutoTurbo2OptimizerAndVerifiesPayloadSha256()
    {
        // P2-07 (v1.6.2): Verify benchmark harness genuinely runs ThroughputAutoTurboOptimizer + SHA-256 payload check
        // and explicitly flags IsSimulatedBenchmark = true!
        var spec = new BenchmarkScenarioSpec(
            Name: "AutoTurbo2RealOptimizerCheck",
            Protocol: EncryptionOption.ExplicitFtps,
            FileCount: 60,
            FileSizeBytes: 16384,
            SimulatedOptimalConcurrency: 8,
            SimulatedServerLimit: 12,
            BaseLatencyMs: 6,
            VerifyPayloadSha256: true,
            EvaluationWindowMs: 25);

        var autoRes = await TransferBenchmarkHarness.RunControlledPoolBenchmarkAsync(spec, enableAutoTurbo: true, fixedWorkers: 5);
        Assert.True(autoRes.IsSimulatedBenchmark);
        Assert.True(autoRes.UsedAutoTurbo2Optimizer);
        Assert.True(autoRes.PayloadSha256Verified);
        Assert.True(autoRes.IntegrityVerified);
        Assert.Equal(60, autoRes.CompletedFiles);
        Assert.Equal(0, autoRes.FailedFiles);

        var fixedRes = await TransferBenchmarkHarness.RunControlledPoolBenchmarkAsync(spec, enableAutoTurbo: false, fixedWorkers: 5);
        Assert.True(fixedRes.IsSimulatedBenchmark);
        Assert.False(fixedRes.UsedAutoTurbo2Optimizer);
        Assert.True(fixedRes.PayloadSha256Verified);
        Assert.True(fixedRes.IntegrityVerified);
        Assert.Equal(60, fixedRes.CompletedFiles);
    }

    [Fact]
    public void ThroughputAutoTurboOptimizer_ConsumesAndResetsWindowStatsOnNoOpAndRejectsUnfinishedScaleDownWindow()
    {
        // P2-01 (v1.6.3):
        // 1) Even when a window results in Action==None (e.g. steady state), WindowConsumed MUST be true so monitor resets its local stats!
        // 2) After scaling down 12 -> 9, while 12 workers are still finishing long jobs (actualActive=12 > target=9 or maxActive=12 > 9),
        //    optimizer MUST NOT adopt that window as 9-worker performance!
        var opt = new ThroughputAutoTurboOptimizer(
            EncryptionOption.ExplicitFtps,
            windowDuration: TimeSpan.FromSeconds(3),
            stabilizationDelay: TimeSpan.Zero,
            minRemainingJobsToProbe: 5);

        var pInit = opt.ProposeWindowAdjustment(0.5, 0, 0, 12, 12, 32, false, 500, FileSizeBucket.Large);
        Assert.True(pInit.WindowConsumed);

        // First window establishes 12w baseline -> proposes RampUp -> we simulate manual steady check next
        var pBase = opt.ProposeWindowAdjustment(4.0, (long)(42.0 * 1024 * 1024), 20, 12, 12, 32, false, 480, FileSizeBucket.Large, 12, 12.0, 12);
        Assert.True(pBase.WindowConsumed);

        // Next window with 12w still active when target was lowered to 9 -> MUST be rejected (Action==None, WindowConsumed==true)!
        var pUnfinishedShrink = opt.ProposeWindowAdjustment(8.0, (long)(90.0 * 1024 * 1024), 45, currentTargetWorkers: 9, actualActiveWorkers: 12, effectiveSafetyCeiling: 32, hasConfirmedServerCap: false, remainingPendingJobs: 455, dominantBucket: FileSizeBucket.Large, windowMinActiveWorkers: 9, windowAvgActiveWorkers: 11.5, windowMaxActiveWorkers: 12);
        Assert.Equal(AutoTurboSpeedAction.None, pUnfinishedShrink.Action);
        Assert.True(pUnfinishedShrink.WindowConsumed);
        Assert.Equal(12, opt.BestWorkers); // Still 12, NOT misattributed to 9!

        // Monitor tracks WindowMaxActiveWorkers accurately and resets on resetAfterCapture=true
        var mon = new TransferPerformanceMonitor("ExplicitFtps", "Upload", true, false, 50, 12, () => TimeSpan.FromSeconds(5));
        mon.RecordActiveWorkersSample(12);
        mon.RecordActiveWorkersSample(9);
        var obs = mon.CaptureWindowObservation(9, resetAfterCapture: true);
        Assert.Equal(12, obs.MaxActiveWorkers);
        Assert.Equal(9, obs.MinActiveWorkers);
        var obsAfterReset = mon.CaptureWindowObservation(9, resetAfterCapture: false);
        Assert.Equal(9, obsAfterReset.MaxActiveWorkers);
    }

    [Fact]
    public async Task ManagedWorkerPool_3StageProposalDoesNotLogOrMutateOptimizerStateWhenSafetyGateRejectsRampUp()
    {
        // P2-02 (v1.6.3):
        // Optimizer proposes 5 -> 8 RampUp, but controller is in temporary backoff cooldown ->
        // Safety gate rejects the change -> CommitProposalOutcome MUST NOT emit RampUp log and MUST keep PhaseState unchanged!
        DateTime fakeNow = new DateTime(2026, 12, 15, 15, 0, 0, DateTimeKind.Utc);
        var ctrl = new AutoTurboConcurrencyController(
            EncryptionOption.ExplicitFtps, totalJobs: 50,
            initialWorkersOverride: 6,
            utcNowProvider: () => fakeNow,
            throttleCoalesceWindowOverride: TimeSpan.FromSeconds(5));

        // Trigger temporary congestion (6 -> 5) putting controller into 10s cooldown!
        var tAdj = ctrl.RecordThrottleSignal(ConcurrencyErrorSeverity.TemporaryCongestion, activeWorkerCountHint: 6);
        Assert.Equal(5, tAdj.NewLimit);
        Assert.True(ctrl.IsInTemporaryBackoffCooldown);

        var opt = new ThroughputAutoTurboOptimizer(
            EncryptionOption.ExplicitFtps,
            windowDuration: TimeSpan.FromSeconds(3),
            stabilizationDelay: TimeSpan.Zero,
            minRemainingJobsToProbe: 2);

        // Prime initial timestamp & propose RampUp 5 -> 8
        opt.ProposeWindowAdjustment(0.5, 0, 0, 5, 5, 32, false, 40, FileSizeBucket.Large);
        var logs = new List<string>();
        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        ch.Writer.TryWrite(1);
        ch.Writer.Complete();

        await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: 1,
            fixedMaxWorkers: 5,
            controller: ctrl,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (_, _, _) => Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object())),
            disposeClientAsync: (_, _) => ValueTask.CompletedTask,
            processJobAsync: (_, slot, _, _) => Task.FromResult(new WorkerJobResult<object>(slot.Current, CompletedForRampUp: true, IsAuthFatal: false)),
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: _ => logs.Add("UNEXPECTED_RAMP_UP"),
            ct: CancellationToken.None,
            initialStaggerMs: 0,
            onEvaluateThroughputProposal: (curLim, actW, _) =>
            {
                var prop = opt.ProposeWindowAdjustment(4.5, 35L * 1024 * 1024, 15, curLim, curLim, ctrl.EffectiveCeiling, ctrl.HasLearnedCap, 40, FileSizeBucket.Large);
                Assert.Equal(AutoTurboSpeedAction.RampUp, prop.Action);
                return new ManagedThroughputProposal(
                    HasAdjustmentRequest: prop.Action != AutoTurboSpeedAction.None,
                    RequestedTargetWorkers: prop.ProposedTargetWorkers,
                    RequiresLimitChange: prop.RequiresLimitChange,
                    OnSafetyOutcome: (approved, appliedLim) =>
                    {
                        var dec = opt.CommitProposalOutcome(prop, approved, appliedLim);
                        if (!string.IsNullOrWhiteSpace(dec.LogMessage) && !dec.IsDetailedLogOnly)
                            logs.Add(dec.LogMessage);
                    });
            });

        Assert.Equal(5, ctrl.CurrentLimit);
        Assert.NotEqual(AutoTurboPhaseState.RampingUp, opt.PhaseState);
        Assert.DoesNotContain(logs, l => l.Contains("自動加速") || l.Contains("UNEXPECTED_RAMP_UP"));
    }

    [Fact]
    public async Task WorkerPoolRuntimeCounters_ExcludesReconnectingAndDisconnectingWorkersFromActiveAndProcessingCounts()
    {
        // P2-03 (v1.6.3):
        // 1) During reconnecting (MarkReconnecting(wid, true)), ActiveWorkers & ProcessingWorkers drop to 0 while ReconnectingWorkers == 1!
        // 2) During client dispose (MarkDisconnecting before DisposeCurrentAsync), ActiveWorkers & ProcessingWorkers are ALREADY 0
        //    while DisconnectingWorkers == 1 and controller STILL holds the server connection slot!
        var counters = new WorkerPoolRuntimeCounters();
        var ctrl = new AutoTurboConcurrencyController(EncryptionOption.ExplicitFtps, totalJobs: 1, initialWorkersOverride: 1);
        var ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        ch.Writer.TryWrite(1);
        ch.Writer.Complete();

        int activeDuringJob = -1, procDuringJob = -1;
        int activeDuringReconnect = -1, procDuringReconnect = -1, reconnDuringReconnect = -1;
        int activeDuringDispose = -1, discDuringDispose = -1, ctrlSlotDuringDispose = -1;

        await AutoTurboConcurrencyController.RunManagedWorkerPoolWithSlotAsync<int, object>(
            jobReader: ch.Reader,
            totalJobCount: 1,
            fixedMaxWorkers: 1,
            controller: ctrl,
            waitIfGloballyThrottledAsync: null,
            connectWorkerAsync: (_, _, _) => Task.FromResult(new WorkerConnectResult<object>(WorkerConnectOutcomeKind.Succeeded, new object())),
            disposeClientAsync: async (_, tok) =>
            {
                activeDuringDispose = counters.ActiveWorkers;
                discDuringDispose = counters.DisconnectingWorkers;
                ctrlSlotDuringDispose = ctrl.InFlightWorkerCount;
                await Task.Delay(5, tok);
            },
            processJobAsync: (wid, slot, _, _) =>
            {
                activeDuringJob = counters.ActiveWorkers;
                procDuringJob = counters.ProcessingWorkers;

                counters.MarkReconnecting(wid, true);
                activeDuringReconnect = counters.ActiveWorkers;
                procDuringReconnect = counters.ProcessingWorkers;
                reconnDuringReconnect = counters.ReconnectingWorkers;

                counters.MarkReconnecting(wid, false);
                return Task.FromResult(new WorkerJobResult<object>(slot.Current, true, false));
            },
            onAuthFatal: null,
            onSecurityRejected: null,
            onRampUp: null,
            ct: CancellationToken.None,
            initialStaggerMs: 0,
            runtimeCounters: counters);

        Assert.Equal(1, activeDuringJob);
        Assert.Equal(1, procDuringJob);
        Assert.Equal(0, activeDuringReconnect);
        Assert.Equal(0, procDuringReconnect);
        Assert.Equal(1, reconnDuringReconnect);
        Assert.Equal(0, activeDuringDispose);
        Assert.Equal(1, discDuringDispose);
        Assert.Equal(1, ctrlSlotDuringDispose);
        Assert.Equal(0, counters.SlotHoldingWorkers);
    }

    [Fact]
    public void TransferPerformanceReport_MatchesIdenticallyBetweenTextLogJsonCsvAndTransferResultMetadata()
    {
        // P2-05 & P2-06 (v1.6.3):
        // Finalized report MUST NOT drift after JSON save; JSON metadata includes full phaseWallSeconds & workerSubPhaseSeconds;
        // ScanErrorCount is reflected consistently in FailedFiles, text log, JSON, and CSV!
        TimeSpan fakeElapsed = TimeSpan.FromSeconds(10);
        var mon = new TransferPerformanceMonitor("ExplicitFtps", "Download", true, true, 100, 5, () => fakeElapsed);
        mon.AddPriorPhaseDurations(new Dictionary<TransferPhaseKind, TimeSpan>
        {
            [TransferPhaseKind.RemoteScan] = TimeSpan.FromSeconds(2),
            [TransferPhaseKind.JobBuild] = TimeSpan.FromSeconds(0.5)
        });
        mon.AddPhaseDuration(TransferPhaseKind.FileTransfer, TimeSpan.FromSeconds(10));
        mon.AddWorkerSubPhaseDuration(TransferPhaseKind.ServerConnect, TimeSpan.FromSeconds(1.2));
        mon.AddWorkerSubPhaseDuration(TransferPhaseKind.CommitAndSwap, TimeSpan.FromSeconds(0.8));
        for (int i = 0; i < 90; i++) mon.RecordFileCompleted(64 * 1024);

        var frozenReport = mon.BuildFinalReport(
            finalTargetWorkers: 8,
            optimalWorkersCandidate: 8,
            completedOverride: 90,
            skippedOverride: 0,
            failedOverride: 0,
            transferredBytesOverride: 90L * 64 * 1024,
            maxActiveWorkersOverride: 8,
            scanErrorCount: 10);

        Assert.Equal(10, frozenReport.ScanErrorCount);
        Assert.Equal(10, frozenReport.FailedFiles); // Transfer failed (0) + Scan errors (10) = 10!
        Assert.Equal(TimeSpan.FromSeconds(12.5), frozenReport.TotalWallDuration);

        var conn = new FtpConnectionInfo("example.com", 21, "u", "p", EncryptionOption.ExplicitFtps);
        var bk = new UploadBackupSummary(true, _tempRoot, 90, 0, 90, 0, 0, false, false, false, null);
        var tr = new TransferResult(90, 0, 10, false, false, new List<FailedTransferItem>(), bk, ScanErrorCount: 10, PerformanceReport: frozenReport);

        string metaJson = FtpTransferEngine.BuildTransferResultMetadataJson(bk, tr, conn);
        string textLog = frozenReport.FormatTextReport(LocalizationManager.T);
        string reportJson = frozenReport.ToJson();
        string reportCsv = frozenReport.ToCsv();

        using var metaDoc = System.Text.Json.JsonDocument.Parse(metaJson);
        using var repDoc = System.Text.Json.JsonDocument.Parse(reportJson);

        Assert.Equal(
            repDoc.RootElement.GetProperty("totalWallSeconds").GetDouble(),
            metaDoc.RootElement.GetProperty("performanceTotalSeconds").GetDouble());
        Assert.Equal(
            repDoc.RootElement.GetProperty("averageMBps").GetDouble(),
            metaDoc.RootElement.GetProperty("performanceAverageMBps").GetDouble());
        Assert.Equal(10, metaDoc.RootElement.GetProperty("performanceScanErrorCount").GetInt32());
        Assert.Equal(2.0, metaDoc.RootElement.GetProperty("performancePhaseWallSeconds").GetProperty("RemoteScan").GetDouble());
        Assert.Equal(1.2, metaDoc.RootElement.GetProperty("performanceWorkerSubPhaseSeconds").GetProperty("ServerConnect").GetDouble());
        Assert.Contains("12.50s", textLog);
        Assert.Contains("10", textLog);
        Assert.Contains(",10,", reportCsv);
    }

    [Fact]
    public void BuildScanCanceledPerformanceReport_GeneratesFreshReportWithScanDurationAndCounts()
    {
        // P2-06 (v1.6.3): Canceling during LocalScan or RemoteScan produces a valid fresh PerformanceReport!
        var conn = new FtpConnectionInfo("example.com", 22, "u", "p", EncryptionOption.Sftp);
        var prior = new Dictionary<TransferPhaseKind, TimeSpan>
        {
            [TransferPhaseKind.LocalScan] = TimeSpan.FromSeconds(3.2)
        };
        var rep = FtpTransferEngine.BuildScanCanceledPerformanceReport(conn, "Upload", enableAutoTurbo: true, prior, scanErrorCount: 2, canceledCount: 45);
        Assert.Equal(TimeSpan.FromSeconds(3.2), rep.TotalWallDuration);
        Assert.Equal(2, rep.ScanErrorCount);
        Assert.Equal(2, rep.FailedFiles);
        Assert.Equal(45, rep.CanceledFiles);
        Assert.Equal(0, rep.CompletedFiles);
        Assert.Equal(TimeSpan.FromSeconds(3.2), rep.PhaseWallDurations[TransferPhaseKind.LocalScan]);
    }

    [Fact]
    public async Task TransferBenchmarkHarness_ExecutesRealOptimizerConcurrencyTransitionsAndRealDiskTempFileSha256()
    {
        // P2-07 (v1.6.3): Verify benchmark harness actually executes Auto-Turbo 2.0 transitions (OptimizerDecisionsCount >= 1,
        // RampUpCount >= 1) AND performs real disk temp-file write + atomic rename + SHA-256 verification!
        string benchDir = Path.Combine(_tempRoot, "v163_bench_disk_verify");
        var spec = new BenchmarkScenarioSpec(
            Name: "AutoTurbo2TransitionsAndDiskSha256",
            Protocol: EncryptionOption.ExplicitFtps,
            FileCount: 120,
            FileSizeBytes: 32768,
            SimulatedOptimalConcurrency: 8,
            SimulatedServerLimit: 16,
            BaseLatencyMs: 6,
            VerifyPayloadSha256: true,
            EvaluationWindowMs: 20,
            VerifyRealTempFileRoundTrip: true,
            TempVerificationDirectory: benchDir);

        var res = await TransferBenchmarkHarness.RunControlledPoolBenchmarkAsync(spec, enableAutoTurbo: true, fixedWorkers: 5);
        Assert.True(res.IsSimulatedBenchmark);
        Assert.True(res.UsedAutoTurbo2Optimizer);
        Assert.True(res.RealDiskFileSha256Verified);
        Assert.False(res.SimulatedBufferSha256Verified);
        Assert.True(res.IntegrityVerified);
        Assert.Equal(120, res.CompletedFiles);
        Assert.Equal(0, res.FailedFiles);
        Assert.True(res.OptimizerDecisionsCount >= 1, $"Expected >= 1 Auto-Turbo 2.0 decision, got {res.OptimizerDecisionsCount}");
        Assert.True(res.RampUpCount >= 1, $"Expected >= 1 RampUp transition, got {res.RampUpCount}");
        Assert.NotNull(res.ConcurrencyHistory);
        Assert.True(res.ConcurrencyHistory!.Count >= 2, $"Expected actual concurrency changes, history=[{string.Join(",", res.ConcurrencyHistory)}]");
    }

    [Fact]
    public void TransferPerformanceMonitor_AtomicWindowRolloverNeverDropsConcurrentCompletionsAndIsolatesThrottleBytes()
    {
        // P2-01 (v1.6.4):
        // 1) Atomic window rollover captures & resets bytes, completed files, size buckets, and time-weighted processing workers inside ONE lock:
        //    Sum of DeltaBytes / DeltaFiles across consecutive windows MUST equal exact total with zero drops or double-counts!
        TimeSpan fakeElapsed = TimeSpan.Zero;
        var mon = new TransferPerformanceMonitor("ExplicitFtps", "Upload", true, false, 100, 5, () => fakeElapsed);

        // Initialize baseline at t=0
        Assert.False(mon.TryConsumeAtomicPerformanceWindow(TimeSpan.FromSeconds(3), currentProcessingWorkers: 5, forceResetOnly: false, out _));

        // Window 1: t=0..3.5s -> 10 files (10 MB)
        for (int i = 0; i < 10; i++)
        {
            fakeElapsed += TimeSpan.FromSeconds(0.35);
            mon.RecordFileCompleted(1024 * 1024);
        }
        Assert.True(mon.TryConsumeAtomicPerformanceWindow(TimeSpan.FromSeconds(3), currentProcessingWorkers: 5, forceResetOnly: false, out var w1));
        Assert.Equal(10, w1.DeltaFiles);
        Assert.Equal(10L * 1024 * 1024, w1.DeltaBytes);

        // Immediately after w1 rolled over, 3 more files complete in t=3.5..7.0s -> w2 gets EXACTLY 3 files (zero drop / zero bleed!)
        for (int i = 0; i < 3; i++)
        {
            fakeElapsed += TimeSpan.FromSeconds(1.2);
            mon.RecordFileCompleted(1024 * 1024);
        }
        Assert.True(mon.TryConsumeAtomicPerformanceWindow(TimeSpan.FromSeconds(3), currentProcessingWorkers: 5, forceResetOnly: false, out var w2));
        Assert.Equal(3, w2.DeltaFiles);
        Assert.Equal(3L * 1024 * 1024, w2.DeltaBytes);
        Assert.Equal(13, w1.DeltaFiles + w2.DeltaFiles);
        Assert.Equal(13L * 1024 * 1024, w1.DeltaBytes + w2.DeltaBytes);

        // 2) Server throttle resets BOTH optimizer byte/file baseline AND monitor window baseline ->
        //    100 MB transferred BEFORE throttle MUST NOT bleed into post-throttle speed calculation!
        var opt = new ThroughputAutoTurboOptimizer(EncryptionOption.ExplicitFtps, windowDuration: TimeSpan.FromSeconds(3), stabilizationDelay: TimeSpan.Zero);
        opt.ProposeWindowAdjustment(0.5, 0, 0, 12, 12, 32, false, 200, FileSizeBucket.Large);
        opt.EvaluateWindow(4.0, 100L * 1024 * 1024, 50, 12, 12, 32, false, 150, FileSizeBucket.Large);

        // Throttle fires at t=5.0 after 120 MB total:
        opt.NotifyServerThrottleOrSafetyBackoff(5.0, safeLimit: 6, currentTotalBytes: 120L * 1024 * 1024, currentCompletedFiles: 60);
        // Post-throttle 3.5s window (t=8.5) transfers only 14 MB (4 MB/s, 7 files) -> MUST report ~4.0 MB/s (NOT 38 MB/s from pre-throttle bleed!)
        var postProp = opt.ProposeWindowAdjustment(8.5, 134L * 1024 * 1024, 67, 6, 6, 6, true, 133, FileSizeBucket.Large);
        Assert.True(postProp.WindowMBps > 3.5 && postProp.WindowMBps < 4.5, $"Expected ~4 MB/s without pre-throttle bleed, got {postProp.WindowMBps:0.00} MB/s");
    }

    [Fact]
    public void TransferPerformanceMonitor_UsesProcessingWorkersAndTimeWeightedAverageNotIdleConnectedWorkers()
    {
        // P2-02 (v1.6.4):
        // 12 workers connected (ActiveWorkers=12), but only 5 workers are actually processing jobs (ProcessingWorkers=5)!
        // Time-weighted average: 1s @ 2 workers + 3s @ 6 workers = (2*1 + 6*3) / 4 = 5.0 workers!
        TimeSpan fakeElapsed = TimeSpan.Zero;
        var mon = new TransferPerformanceMonitor("ExplicitFtps", "Upload", true, false, 100, 12, () => fakeElapsed);
        mon.ResetPerformanceWindowBaseline(currentProcessingWorkers: 2);

        fakeElapsed += TimeSpan.FromSeconds(1.0);
        mon.RecordProcessingWorkersChanged(6);
        fakeElapsed += TimeSpan.FromSeconds(3.0);
        mon.RecordBytesProgress(16L * 1024 * 1024);

        Assert.True(mon.TryConsumeAtomicPerformanceWindow(TimeSpan.FromSeconds(3.5), currentProcessingWorkers: 6, forceResetOnly: false, out var win));
        Assert.Equal(2, win.MinProcessingWorkers);
        Assert.Equal(6, win.MaxProcessingWorkers);
        Assert.True(Math.Abs(win.TimeWeightedAverageProcessingWorkers - 5.0) < 0.01,
            $"Expected time-weighted average 5.0, got {win.TimeWeightedAverageProcessingWorkers:0.000}");

        // Live snapshot with ActiveWorkers=12, ProcessingWorkers=5 MUST NOT pollute processing count with idle 12!
        var live = mon.CaptureLiveSnapshot(12, activeWorkers: 12, connectingWorkers: 0, reconnectingWorkers: 0, retiringWorkers: 0, AutoTurboPhaseState.Measuring, processingWorkers: 5);
        Assert.Equal(12, live.ActiveWorkers);
        Assert.Equal(5, live.ProcessingWorkers);
    }

    [Fact]
    public void ThroughputAutoTurboOptimizer_CommitRejectsStaleProposalWhenConcurrentSafetyThrottleOccursAfterApply()
    {
        // P2-03 (v1.6.4):
        // Even if TryApplyThroughputAdjustmentWithEpoch initially succeeded (5 -> 8), if a sibling worker
        // triggers a safety throttle BEFORE CommitProposalOutcome finishes, IsSafetyStateStillMatching returns false ->
        // CommitProposalOutcome MUST NOT overwrite Throttled state or emit a misleading RampUp log!
        DateTime fakeNow = new DateTime(2026, 12, 15, 16, 0, 0, DateTimeKind.Utc);
        var ctrl = new AutoTurboConcurrencyController(EncryptionOption.ExplicitFtps, totalJobs: 200, initialWorkersOverride: 5, utcNowProvider: () => fakeNow);
        var opt = new ThroughputAutoTurboOptimizer(EncryptionOption.ExplicitFtps, windowDuration: TimeSpan.FromSeconds(3), stabilizationDelay: TimeSpan.Zero);

        opt.ProposeWindowAdjustment(0.5, 0, 0, 5, 5, 32, false, 200, FileSizeBucket.Large);
        long epochBefore = ctrl.SafetyEpoch;
        var prop = opt.ProposeWindowAdjustment(4.0, 35L * 1024 * 1024, 15, 5, 5, 32, false, 185, FileSizeBucket.Large);
        Assert.Equal(AutoTurboSpeedAction.RampUp, prop.Action);
        Assert.Equal(8, prop.ProposedTargetWorkers);

        var (changed, prevLim, appliedLim, appliedEpoch) = ctrl.TryApplyThroughputAdjustmentWithEpoch(8, expectedSafetyEpoch: epochBefore);
        Assert.True(changed);
        Assert.Equal(5, prevLim);
        Assert.Equal(8, appliedLim);
        Assert.True(ctrl.IsSafetyStateStillMatching(appliedEpoch, appliedLim));

        // Concurrent sibling worker detects server limit (8 -> 6) BEFORE CommitProposalOutcome runs!
        ctrl.RecordThrottleSignal(ConcurrencyErrorSeverity.ConfirmedServerLimit, activeWorkerCountHint: 8);
        opt.NotifyServerThrottleOrSafetyBackoff(4.1, ctrl.CurrentLimit, 35L * 1024 * 1024, 15);
        Assert.False(ctrl.IsSafetyStateStillMatching(appliedEpoch, appliedLim));

        var dec = opt.CommitProposalOutcome(
            prop, safetyApproved: true, appliedLimit: appliedLim,
            verifyStillCurrentSafetyState: () => ctrl.IsSafetyStateStillMatching(appliedEpoch, appliedLim));

        Assert.Equal(AutoTurboSpeedAction.None, dec.Action);
        Assert.Equal(AutoTurboPhaseState.Throttled, opt.PhaseState); // NOT overwritten by RampingUp!
        Assert.True(dec.IsDetailedLogOnly);
    }

    [Fact]
    public void TransferPerformanceReport_PreservesDetailedBackupPerformanceInTextJsonAndTransferResultMetadata()
    {
        // P2-04 (v1.6.4): Detailed backup metrics (MB/s, optimal workers, retries, reconnects, throttle wait, discarded bytes)
        // MUST propagate into final TransferPerformanceReport, FormatTextReport, ToJson, ToCsv, and transfer_result.json!
        var bkMon = new TransferPerformanceMonitor("ExplicitFtps", "Backup", true, true, 50, 5, () => TimeSpan.FromSeconds(10));
        bkMon.RecordFileCompleted(50L * 1024 * 1024);
        bkMon.RecordRetry();
        bkMon.RecordRetry();
        bkMon.RecordReconnect();
        bkMon.RecordThrottleWait(TimeSpan.FromSeconds(1.5));
        bkMon.RecordDiscardedBytes(256 * 1024);
        var bkRep = bkMon.BuildFinalReport(finalTargetWorkers: 8, optimalWorkersCandidate: 8, maxActiveWorkersOverride: 8);

        var upMon = new TransferPerformanceMonitor("ExplicitFtps", "Upload", true, true, 50, 5, () => TimeSpan.FromSeconds(15));
        upMon.RecordFileCompleted(100L * 1024 * 1024);
        var finalRep = upMon.BuildFinalReport(finalTargetWorkers: 12, optimalWorkersCandidate: 12, backupPerformanceReport: bkRep);

        Assert.NotNull(finalRep.BackupPerformanceReport);
        Assert.Equal(8, finalRep.BackupPerformanceReport!.OptimalWorkersCandidate);
        Assert.Equal(2, finalRep.BackupPerformanceReport.RetryCount);
        Assert.Equal(1, finalRep.BackupPerformanceReport.ReconnectCount);
        Assert.Equal(256 * 1024, finalRep.BackupPerformanceReport.DiscardedBytes);

        string txt = finalRep.FormatTextReport(LocalizationManager.T);
        Assert.Contains("Opt=8", txt);
        Assert.Contains("Retry=2", txt);

        using (var jDoc = System.Text.Json.JsonDocument.Parse(finalRep.ToJson()))
        {
            var bkEl = jDoc.RootElement.GetProperty("backupPerformance");
            Assert.Equal(8, bkEl.GetProperty("optimalWorkersCandidate").GetInt32());
            Assert.Equal(2, bkEl.GetProperty("retryCount").GetInt32());
            Assert.Equal(1, bkEl.GetProperty("reconnectCount").GetInt32());
            Assert.Equal(256 * 1024, bkEl.GetProperty("discardedBytes").GetInt64());
        }

        var conn = new FtpConnectionInfo("prod.example.jp", 21, "u", "p", EncryptionOption.ExplicitFtps);
        var bkSum = new UploadBackupSummary(true, _tempRoot, 50, 50, 0, 0, 50L * 1024 * 1024, false, false, false, null, PerformanceReport: bkRep);
        var tr = new TransferResult(50, 0, 0, false, false, new List<FailedTransferItem>(), bkSum, PerformanceReport: finalRep);
        using (var mDoc = System.Text.Json.JsonDocument.Parse(FtpTransferEngine.BuildTransferResultMetadataJson(bkSum, tr, conn)))
        {
            Assert.Equal(8, mDoc.RootElement.GetProperty("backupPerformance").GetProperty("optimalWorkersCandidate").GetInt32());
        }
    }

    [Fact]
    public void TransferPerformanceMonitor_SessionClockProducesExactStartAndFinishUtcWithoutFutureDriftAndPreservesPreScanCancel()
    {
        // P2-05 (v1.6.4):
        // 1) With TransferSessionClock starting at 10:00:00Z and total elapsed 180s (including 60s scan/backup + 120s transfer),
        //    StartedAtUtc MUST be 10:00:00Z and FinishedAtUtc MUST be 10:03:00Z (ZERO +60s future drift!).
        DateTime startUtc = new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        TimeSpan sessionElapsed = TimeSpan.FromSeconds(60); // 60s elapsed in prior phases
        var clock = new TransferSessionClock(startUtc, () => sessionElapsed);

        var mon = new TransferPerformanceMonitor("Sftp", "Upload", true, true, 10, 5, sessionClock: clock);
        mon.AddPriorPhaseDurations(new Dictionary<TransferPhaseKind, TimeSpan>
        {
            [TransferPhaseKind.LocalScan] = TimeSpan.FromSeconds(10),
            [TransferPhaseKind.PreUploadBackup] = TimeSpan.FromSeconds(50)
        });
        sessionElapsed += TimeSpan.FromSeconds(120); // 120s transfer -> total 180s
        var rep = mon.BuildFinalReport(8);

        Assert.Equal(startUtc, rep.StartedAtUtc);
        Assert.Equal(TimeSpan.FromSeconds(180), rep.TotalWallDuration);
        Assert.Equal(startUtc.AddSeconds(180), rep.FinishedAtUtc);

        // 2) Even standalone monitor without sessionClock back-dates StartedAtUtc by priorSequential so FinishedAtUtc never shifts into the future!
        DateTime monCreatedUtc = new DateTime(2026, 12, 15, 10, 1, 0, DateTimeKind.Utc);
        var monStandalone = new TransferPerformanceMonitor("Sftp", "Upload", true, true, 10, 5, () => TimeSpan.FromSeconds(120), startedAtUtc: monCreatedUtc);
        monStandalone.AddPriorPhaseDurations(new Dictionary<TransferPhaseKind, TimeSpan> { [TransferPhaseKind.PreUploadBackup] = TimeSpan.FromSeconds(60) });
        var repStandalone = monStandalone.BuildFinalReport(8);
        Assert.Equal(new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc), repStandalone.StartedAtUtc);
        Assert.Equal(new DateTime(2026, 12, 15, 10, 3, 0, DateTimeKind.Utc), repStandalone.FinishedAtUtc);

        // 3) ParentPreScan cancel preserves elapsed ParentPreScan duration in BuildPreTransferCanceledResult!
        var conn = new FtpConnectionInfo("h", 21, "u", "p", EncryptionOption.ExplicitFtps);
        var jobs = new List<TransferJob> { new("/a.txt", Path.Combine(_tempRoot, "a.txt"), 100, true, TransferJobKind.FileTransfer) };
        var cancelPhases = new Dictionary<TransferPhaseKind, TimeSpan> { [TransferPhaseKind.ParentPreScan] = TimeSpan.FromSeconds(4.2) };
        var cancelClock = new TransferSessionClock(startUtc, () => TimeSpan.FromSeconds(4.2));
        var cancelRes = FtpTransferEngine.BuildPreTransferCanceledResult(jobs, null, null, "親フォルダ事前確認キャンセル", "k", conn, "s", cancelPhases, true, cancelClock);
        Assert.Equal(TimeSpan.FromSeconds(4.2), cancelRes.PerformanceReport!.PhaseWallDurations[TransferPhaseKind.ParentPreScan]);
        Assert.Equal(TimeSpan.FromSeconds(4.2), cancelRes.PerformanceReport.TotalWallDuration);
    }

    [Fact]
    public void TransferPerformanceMonitor_ClassifiesInFlightLargeFileBucketBeforeCompletionAndExportsConsistentOptimalProfile()
    {
        // P2-06 (v1.6.4):
        // 1) While a 20 MB Large file is transferring with 0 completed files, atomic window MUST classify as Large (NOT Small)!
        TimeSpan fakeElapsed = TimeSpan.Zero;
        var mon = new TransferPerformanceMonitor("Sftp", "Upload", true, false, 1, 5, () => fakeElapsed);
        mon.ResetPerformanceWindowBaseline(1);
        mon.RecordJobStarted(20L * 1024 * 1024); // Large (20 MB) in-flight!
        fakeElapsed += TimeSpan.FromSeconds(4.0);
        mon.RecordBytesProgress(8L * 1024 * 1024); // Still 0 files completed!

        Assert.True(mon.TryConsumeAtomicPerformanceWindow(TimeSpan.FromSeconds(3.5), 1, forceResetOnly: false, out var inFlightWin));
        Assert.Equal(0, inFlightWin.CompletedFilesInWindow);
        Assert.Equal(1, inFlightWin.InFlightJobCount);
        Assert.Equal(FileSizeBucket.Large, inFlightWin.DominantBucket); // NOT Small!
        mon.RecordJobEnded(20L * 1024 * 1024);

        // 2) ThroughputAutoTurboOptimizer.TryGetBestProfileSnapshot returns consistent (Bucket, OptimalWorkers, OptimalMBps, OptimalFps, ValidWindows)
        //    from the exact optimal evaluation condition!
        var opt = new ThroughputAutoTurboOptimizer(EncryptionOption.ExplicitFtps, windowDuration: TimeSpan.FromSeconds(3), stabilizationDelay: TimeSpan.Zero);
        opt.ProposeWindowAdjustment(0.5, 0, 0, 5, 5, 32, false, 500, FileSizeBucket.Large);
        opt.EvaluateWindow(4.0, (long)(28.0 * 1024 * 1024), 14, 5, 5, 32, false, 486, FileSizeBucket.Large);   // 8 MB/s @ 5w
        opt.EvaluateWindow(8.0, (long)(84.0 * 1024 * 1024), 42, 8, 8, 32, false, 458, FileSizeBucket.Large);   // 14 MB/s @ 8w
        Assert.True(opt.TryGetBestProfileSnapshot(out var profBucket, out int profWorkers, out double profMBps, out double profFps, out int profWins));
        Assert.Equal(FileSizeBucket.Large, profBucket);
        Assert.Equal(8, profWorkers);
        Assert.True(profMBps > 13.5 && profMBps < 14.5, $"Expected ~14 MB/s optimal speed, got {profMBps:0.00}");
        Assert.True(profFps > 0);
        Assert.True(profWins >= 1);
    }

    [Fact]
    public async Task TransferBenchmarkHarness_ProtectsExistingFilesInTargetDirAndMarksNoShaRunAsNotVerified()
    {
        // P2-07 (v1.6.4):
        // 1) Pre-existing user file "job_0.bin" inside TempVerificationDirectory MUST remain 100% untouched & intact after benchmark!
        string existingDir = Path.Combine(_tempRoot, "v164_bench_existing_protect");
        Directory.CreateDirectory(existingDir);
        string sentinelFile = Path.Combine(existingDir, "job_0.bin");
        const string sentinelContent = "USER_EXISTING_IMPORTANT_FILE_MUST_NOT_BE_OVERWRITTEN";
        File.WriteAllText(sentinelFile, sentinelContent);

        var specDisk = new BenchmarkScenarioSpec(
            Name: "ProtectExistingFiles",
            Protocol: EncryptionOption.ExplicitFtps,
            FileCount: 10,
            FileSizeBytes: 4096,
            SimulatedOptimalConcurrency: 5,
            SimulatedServerLimit: 10,
            BaseLatencyMs: 2,
            VerifyPayloadSha256: true,
            EvaluationWindowMs: 20,
            VerifyRealTempFileRoundTrip: true,
            TempVerificationDirectory: existingDir);

        var diskRes = await TransferBenchmarkHarness.RunControlledPoolBenchmarkAsync(specDisk, enableAutoTurbo: false, fixedWorkers: 3);
        Assert.True(diskRes.JobsAllCompleted);
        Assert.True(diskRes.RealDiskFileSha256Verified);
        Assert.Equal(BenchmarkIntegrityStatus.Verified, diskRes.IntegrityStatus);
        Assert.True(diskRes.IntegrityVerified);
        Assert.True(File.Exists(sentinelFile));
        Assert.Equal(sentinelContent, File.ReadAllText(sentinelFile)); // Existing file 100% untouched!

        // 2) When BOTH VerifyPayloadSha256=false and VerifyRealTempFileRoundTrip=false ->
        //    JobsAllCompleted MUST be true, but IntegrityStatus MUST be NotVerified and IntegrityVerified MUST be false!
        var specNoSha = new BenchmarkScenarioSpec(
            Name: "NoShaVerification",
            Protocol: EncryptionOption.ExplicitFtps,
            FileCount: 8,
            FileSizeBytes: 4096,
            SimulatedOptimalConcurrency: 5,
            SimulatedServerLimit: 10,
            BaseLatencyMs: 1,
            VerifyPayloadSha256: false,
            VerifyRealTempFileRoundTrip: false);

        var noShaRes = await TransferBenchmarkHarness.RunControlledPoolBenchmarkAsync(specNoSha, enableAutoTurbo: false, fixedWorkers: 2);
        Assert.True(noShaRes.JobsAllCompleted);
        Assert.Equal(BenchmarkIntegrityStatus.NotVerified, noShaRes.IntegrityStatus);
        Assert.False(noShaRes.IntegrityVerified);
        Assert.False(noShaRes.PayloadSha256Verified);
    }

    [Fact]
    public void TransferCompressionPolicy_EvaluatesProtocolsFileTypesAndSiteFallbackCacheAccurately()
    {
        // v1.7.0 Auto-Compression policy:
        var textJobs = new List<TransferJob>
        {
            new("/httpdocs/index.html", "/tmp/index.html", 32 * 1024, true, TransferJobKind.FileTransfer),
            new("/httpdocs/app.js", "/tmp/app.js", 64 * 1024, true, TransferJobKind.FileTransfer),
            new("/httpdocs/style.css", "/tmp/style.css", 24 * 1024, true, TransferJobKind.FileTransfer)
        };
        var binaryJobs = new List<TransferJob>
        {
            new("/httpdocs/photo.jpg", "/tmp/photo.jpg", 2L * 1024 * 1024, true, TransferJobKind.FileTransfer),
            new("/httpdocs/backup.zip", "/tmp/backup.zip", 5L * 1024 * 1024, true, TransferJobKind.FileTransfer)
        };

        var dOff = TransferCompressionPolicy.EvaluateBatchCompression(false, EncryptionOption.Sftp, "Upload", textJobs);
        Assert.False(dOff.AttemptCompression);
        Assert.Equal(TransferCompressionStatus.Disabled, dOff.Status);

        var dSftpText = TransferCompressionPolicy.EvaluateBatchCompression(true, EncryptionOption.Sftp, "Upload", textJobs);
        Assert.True(dSftpText.AttemptCompression);
        Assert.Equal("zlib@openssh.com", dSftpText.RequestedAlgorithm);

        var dSftpBin = TransferCompressionPolicy.EvaluateBatchCompression(true, EncryptionOption.Sftp, "Upload", binaryJobs);
        Assert.False(dSftpBin.AttemptCompression);
        Assert.Equal(TransferCompressionStatus.StandardTransferIncompressible, dSftpBin.Status);

        var dDavDl = TransferCompressionPolicy.EvaluateBatchCompression(true, EncryptionOption.WebDavHttps, "Download", textJobs);
        Assert.True(dDavDl.AttemptCompression);
        Assert.Equal("http-gzip/deflate", dDavDl.RequestedAlgorithm);
        var dDavUp = TransferCompressionPolicy.EvaluateBatchCompression(true, EncryptionOption.WebDavHttps, "Upload", textJobs);
        Assert.False(dDavUp.AttemptCompression);
        Assert.Equal(TransferCompressionStatus.ProtocolUnsupported, dDavUp.Status);

        var dFtp = TransferCompressionPolicy.EvaluateBatchCompression(true, EncryptionOption.ExplicitFtps, "Upload", textJobs);
        Assert.False(dFtp.AttemptCompression);
        Assert.Equal(TransferCompressionStatus.ProtocolUnsupported, dFtp.Status);
        var dS3 = TransferCompressionPolicy.EvaluateBatchCompression(true, EncryptionOption.AmazonS3, "Upload", textJobs);
        Assert.False(dS3.AttemptCompression);
        Assert.Equal(TransferCompressionStatus.ProtocolUnsupported, dS3.Status);

        DateTime fakeUtc = new DateTime(2026, 12, 15, 17, 0, 0, DateTimeKind.Utc);
        var cache = new SiteCompressionCapabilityCache(TimeSpan.FromMinutes(30), () => fakeUtc);
        cache.RecordCompressionFallback("sftp://host:22|user", EncryptionOption.Sftp, "Server rejected compression");
        var dCached = TransferCompressionPolicy.EvaluateBatchCompression(true, EncryptionOption.Sftp, "Upload", textJobs, cache, "sftp://host:22|user");
        Assert.False(dCached.AttemptCompression);
        Assert.Equal(TransferCompressionStatus.ServerUnsupported, dCached.Status);

        fakeUtc = fakeUtc.AddMinutes(31);
        var dExpired = TransferCompressionPolicy.EvaluateBatchCompression(true, EncryptionOption.Sftp, "Upload", textJobs, cache, "sftp://host:22|user");
        Assert.True(dExpired.AttemptCompression);
    }

    [Fact]
    public void SftpRemoteStorageClient_ConfigureSshCompressionAlgorithmsPrioritizesZlibOpenSshAndRemovesWhenDisabled()
    {
        var connOn = new Renci.SshNet.ConnectionInfo("example.com", 22, "u", new Renci.SshNet.PasswordAuthenticationMethod("u", "p"));
        SftpRemoteStorageClient.ConfigureSshCompressionAlgorithms(connOn, preferCompression: true);
        var keysOn = connOn.CompressionAlgorithms.Keys.ToList();
        Assert.Contains("none", keysOn);
        if (keysOn.Contains("zlib@openssh.com"))
        {
            Assert.Equal("zlib@openssh.com", keysOn[0]);
        }

        var connOff = new Renci.SshNet.ConnectionInfo("example.com", 22, "u", new Renci.SshNet.PasswordAuthenticationMethod("u", "p"));
        SftpRemoteStorageClient.ConfigureSshCompressionAlgorithms(connOff, preferCompression: false);
        var keysOff = connOff.CompressionAlgorithms.Keys.ToList();
        Assert.Single(keysOff);
        Assert.Equal("none", keysOff[0]);
    }

    [Fact]
    public void AppSettingsManager_MigratesEnableAutoCompressionToTrueWhilePreservingExplicitOff()
    {
        string legacyV5Json = """
        {
          "SettingsVersion": 5,
          "EnableAutoTurboConcurrency": true,
          "UserExplicitlyConfiguredAutoTurbo": true
        }
        """;
        var migrated = AppSettingsManager.DeserializeWithMigration(legacyV5Json);
        Assert.True(migrated.EnableAutoCompression);
        Assert.Equal(AppSettings.CurrentSettingsVersion, migrated.SettingsVersion);

        string explicitOffJson = """
        {
          "SettingsVersion": 6,
          "EnableAutoCompression": false,
          "UserExplicitlyConfiguredAutoCompression": true
        }
        """;
        var preserved = AppSettingsManager.DeserializeWithMigration(explicitOffJson);
        Assert.False(preserved.EnableAutoCompression);
        Assert.True(preserved.UserExplicitlyConfiguredAutoCompression);
    }

    [Fact]
    public void ThroughputAutoTurboOptimizer_ProductionTuningPreventsOscillationWithHoldWindowAndSustainedDrops()
    {
        var opt = ThroughputAutoTurboOptimizer.CreateForProduction(EncryptionOption.PlainFtp);

        opt.EvaluateWindow(0.5, 0, 0, 5, 5, 32, false, 500, FileSizeBucket.Small);
        var d1 = opt.EvaluateWindow(6.0, 200_000, 6, 5, 5, 32, false, 494, FileSizeBucket.Small);
        Assert.Equal(AutoTurboSpeedAction.RampUp, d1.Action);
        Assert.Equal(8, d1.TargetWorkers);
        Assert.Equal(1, opt.OptimizationChangeCount);
        Assert.Contains("files/s", d1.LogMessage ?? "");

        opt.EvaluateWindow(8.5, 250_000, 8, 8, 8, 32, false, 492, FileSizeBucket.Small);
        var d2 = opt.EvaluateWindow(14.0, 600_000, 19, 8, 8, 32, false, 481, FileSizeBucket.Small);
        Assert.Equal(AutoTurboSpeedAction.RampUp, d2.Action);
        Assert.Equal(12, d2.TargetWorkers);
        Assert.Contains("(files/s)", d2.LogMessage ?? "");

        opt.EvaluateWindow(16.5, 650_000, 22, 12, 12, 32, false, 478, FileSizeBucket.Small);
        var dLock = opt.EvaluateWindow(22.0, 950_000, 33, 12, 12, 32, false, 467, FileSizeBucket.Small);
        Assert.Equal(AutoTurboSpeedAction.StepDownToBest, dLock.Action);
        Assert.Equal(8, dLock.TargetWorkers);
        Assert.Equal(AutoTurboPhaseState.Optimized, opt.PhaseState);

        opt.EvaluateWindow(24.5, 1_000_000, 35, 8, 8, 32, false, 465, FileSizeBucket.Small);
        var dDuringHold = opt.EvaluateWindow(30.0, 1_050_000, 37, 8, 8, 32, false, 463, FileSizeBucket.Small);
        Assert.Equal(AutoTurboSpeedAction.None, dDuringHold.Action);
        Assert.Equal(AutoTurboPhaseState.Optimized, opt.PhaseState);

        opt.EvaluateWindow(47.5, 1_500_000, 70, 8, 8, 32, false, 430, FileSizeBucket.Small);
        var dDrop1 = opt.EvaluateWindow(53.0, 1_520_000, 72, 8, 8, 32, false, 428, FileSizeBucket.Small);
        Assert.Equal(AutoTurboSpeedAction.None, dDrop1.Action);
        var dDrop2 = opt.EvaluateWindow(58.5, 1_540_000, 74, 8, 8, 32, false, 426, FileSizeBucket.Small);
        Assert.Equal(AutoTurboSpeedAction.None, dDrop2.Action);

        var dDrop3 = opt.EvaluateWindow(64.0, 1_560_000, 76, 8, 8, 32, false, 424, FileSizeBucket.Small);
        Assert.Equal(AutoTurboSpeedAction.ProbeDown, dDrop3.Action);
        Assert.Equal(6, dDrop3.TargetWorkers);
        Assert.Contains("(files/s)", dDrop3.LogMessage ?? "");
    }

    [Fact]
    public async Task UploadBatchOptimizationContext_PreScanParallelByDepthScansEfficientlyAndSkipsMissingSubtrees()
    {
        var ctx = new UploadBatchOptimizationContext();
        var dirs = new List<string>
        {
            "/site",
            "/site/a", "/site/b", "/site/c", "/site/missing",
            "/site/missing/sub1", "/site/missing/sub2",
            "/site/a/deep"
        };

        var probedDirs = new System.Collections.Concurrent.ConcurrentBag<string>();
        int currentInFlight = 0;
        int maxConcurrent = 0;

        await ctx.PreScanParentDirectoriesParallelByDepthCoreAsync(
            dirs,
            maxParallelism: 4,
            async (wid, dir, tok) =>
            {
                probedDirs.Add(dir);
                int now = Interlocked.Increment(ref currentInFlight);
                int prev;
                do
                {
                    prev = Volatile.Read(ref maxConcurrent);
                    if (now <= prev) break;
                } while (Interlocked.CompareExchange(ref maxConcurrent, now, prev) != prev);

                await Task.Delay(15, tok);
                Interlocked.Decrement(ref currentInFlight);

                if (dir == "/site")
                {
                    return (true, false, new[]
                    {
                        new FluentFTP.FtpListItem { Name = "a", Type = FluentFTP.FtpObjectType.Directory },
                        new FluentFTP.FtpListItem { Name = "b", Type = FluentFTP.FtpObjectType.Directory },
                        new FluentFTP.FtpListItem { Name = "c", Type = FluentFTP.FtpObjectType.Directory }
                    }, true);
                }
                if (dir == "/site/a")
                {
                    return (true, false, new[]
                    {
                        new FluentFTP.FtpListItem { Name = "deep", Type = FluentFTP.FtpObjectType.Directory }
                    }, true);
                }
                return (true, false, Array.Empty<FluentFTP.FtpListItem>(), true);
            },
            CancellationToken.None);

        Assert.DoesNotContain("/site/missing", probedDirs);
        Assert.DoesNotContain("/site/missing/sub1", probedDirs);
        Assert.DoesNotContain("/site/missing/sub2", probedDirs);
        Assert.True(ctx.TryGetCachedDirectory("/site/missing/sub2", out var missSnap) && !missSnap.DirectoryExists);
        Assert.True(ctx.TryGetCachedDirectory("/site/a/deep", out var deepSnap) && deepSnap.DirectoryExists);
        Assert.True(maxConcurrent >= 2, $"Expected parallel sibling probing, got maxConcurrent={maxConcurrent}");
    }

    [Fact]
    public void SitePerformanceProfileCache_IsolatesCompressedAndUncompressedProfiles()
    {
        var cache = new SitePerformanceProfileCache();
        cache.RecordProfile(new SitePerformanceProfile("sftp://h:22|u", EncryptionOption.Sftp, "Upload", false, FileSizeBucket.Large, 12, 18.0, 20.0, 5, DateTime.UtcNow, CompressionActive: false));
        cache.RecordProfile(new SitePerformanceProfile("sftp://h:22|u", EncryptionOption.Sftp, "Upload", false, FileSizeBucket.Large, 8, 28.0, 30.0, 5, DateTime.UtcNow, CompressionActive: true));

        Assert.True(cache.TryGetProfile("sftp://h:22|u", "Upload", false, FileSizeBucket.Large, out var uncomp, compressionActive: false));
        Assert.Equal(12, uncomp.OptimalWorkers);
        Assert.False(uncomp.CompressionActive);

        Assert.True(cache.TryGetProfile("sftp://h:22|u", "Upload", false, FileSizeBucket.Large, out var comp, compressionActive: true));
        Assert.Equal(8, comp.OptimalWorkers);
        Assert.True(comp.CompressionActive);
    }

    [Fact]
    public void TransferPerformanceReport_FormatsAndSerializesCompressionTelemetryAndOptimizationChanges()
    {
        var mon = new TransferPerformanceMonitor("Sftp", "Upload", true, false, 20, 5, () => TimeSpan.FromSeconds(10));
        mon.SetCompressionTelemetry(new TransferCompressionTelemetry(
            SettingEnabled: true,
            CompressionApplied: true,
            Status: TransferCompressionStatus.NegotiatedActive,
            Algorithm: "zlib@openssh.com",
            Reason: "SFTP 透過圧縮成立",
            FallbackCount: 0,
            MeasurementAccuracy: "NegotiationStatusOnly (元データ量基準)"));
        mon.RecordFileCompleted(2L * 1024 * 1024);

        var rep = mon.BuildFinalReport(finalTargetWorkers: 8, optimalWorkersCandidate: 8, optimizationChangeCount: 2);
        Assert.Equal(2, rep.OptimizationChangeCount);
        Assert.NotNull(rep.CompressionTelemetry);
        Assert.True(rep.CompressionTelemetry!.CompressionApplied);
        Assert.Equal("zlib@openssh.com", rep.CompressionTelemetry.Algorithm);

        string text = rep.FormatTextReport(LocalizationManager.T);
        Assert.Contains("zlib@openssh.com", text);
        Assert.Contains("2", text);

        using var doc = System.Text.Json.JsonDocument.Parse(rep.ToJson());
        Assert.Equal(2, doc.RootElement.GetProperty("optimizationChangeCount").GetInt32());
        Assert.True(doc.RootElement.GetProperty("compression").GetProperty("compressionApplied").GetBoolean());
        Assert.Equal("zlib@openssh.com", doc.RootElement.GetProperty("compression").GetProperty("algorithm").GetString());
    }
}

