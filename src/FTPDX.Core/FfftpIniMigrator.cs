using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FTPDX;

public record IniExportResult(
    int ExportedCount,
    int SkippedNonFtpCount,
    List<string> SkippedBookmarkNames);

public record IniPreviewSummary(
    int HostCount,
    int GroupCount,
    int EncryptedPasswordCount,
    string DetectedEncodingName,
    bool IsEncryptedAllSettings = false);

public record IniImportResult(
    List<FtpBookmark> Bookmarks,
    int GroupSkippedCount,
    int EmptyHostSkippedCount,
    int PasswordDecryptedCount,
    int PasswordUndecryptedCount,
    List<string> UndecryptedHostNames,
    string DetectedEncodingName);

/// <summary>
/// FFFTP の INI 設定ファイル（接続 → 設定 → 設定をファイルに保存 / ffftp.ini）および
/// FTPDX 互換 INI のインポート・エクスポートを担う移行エンジン。
/// </summary>
public static class FfftpIniMigrator
{
    public const string DefaultMasterPassword = "DefaultPassword";
    public const int MaxFfftpMasterPasswordUtf8Bytes = 128;
    private const string GeneratorVersion = "1.7.10";

    /// <summary>
    /// P2-01 (v1.1.20): 未入力または FFFTP の公開既定固定鍵 ("DefaultPassword") の手入力かを判定する。
    /// </summary>
    public static bool IsDefaultWeakMasterPassword(string? masterPassword)
        => string.IsNullOrEmpty(masterPassword) ||
           string.Equals(masterPassword, DefaultMasterPassword, StringComparison.Ordinal);

    public enum ExportMasterPasswordValidationError
    {
        None = 0,
        LeadingOrTrailingAsciiSpace = 1,
        ExceedsMaxUtf8Bytes = 2
    }

    /// <summary>
    /// P2-02 (v1.1.19): FFFTP v5.8 の標準マスターパスワード入力画面でそのまま復元できる条件を検証する。
    /// ・先頭または末尾の半角空白 (' ') は FFFTP 標準入力で除去されるため不可。
    /// ・内部鍵として使われる UTF-8 表現の上限は 128 バイト (PASSWORD_LEN) までのため 129 バイト以上は不可。
    /// </summary>
    public static ExportMasterPasswordValidationError ValidateExportMasterPassword(string? masterPassword)
    {
        if (string.IsNullOrEmpty(masterPassword)) return ExportMasterPasswordValidationError.None;
        if (masterPassword[0] == ' ' || masterPassword[^1] == ' ')
        {
            return ExportMasterPasswordValidationError.LeadingOrTrailingAsciiSpace;
        }
        if (Encoding.UTF8.GetByteCount(masterPassword) > MaxFfftpMasterPasswordUtf8Bytes)
        {
            return ExportMasterPasswordValidationError.ExceedsMaxUtf8Bytes;
        }
        return ExportMasterPasswordValidationError.None;
    }
    private const long MaxIniFileBytes = 10 * 1024 * 1024; // 10MB

    // P1 (v1.1.12): FFFTP Ver.1.98b〜v5.8 公式 0C (AES-256-CBC) 鍵導出用 16 バイトソルト（余分な空白なし）
    private static readonly byte[] Ffftp0CSalt1 = Encoding.ASCII.GetBytes(">g^r=@N7=//z<[`:");
    private static readonly byte[] Ffftp0CSalt2 = Encoding.ASCII.GetBytes("VG77dO1#EyC]$|C@");

    // 後方互換用: FTPDX v1.1.11 出力 INI のみで生成された旧 17 バイトソルト
    private static readonly byte[] LegacyV1111Salt1 = Encoding.ASCII.GetBytes("> g^r=@N7=//z<[`:");
    private static readonly byte[] LegacyV1111Salt2 = Encoding.ASCII.GetBytes(" VG77dO1#EyC]$|C@");

    static FfftpIniMigrator()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private static readonly Regex HostSectionRegex = new(
        @"^(?:(?:FFFTP\\)?(?:(?:Options|EncryptedOptions)\\)?)?(?:Host|Set)(\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// INI ファイルの事前解析（ホスト数・グループ数・暗号化パスワード数・文字コード判定・全設定暗号化検出）
    /// </summary>
    public static IniPreviewSummary InspectIniFile(string filePath)
    {
        var (lines, encName) = ReadIniLinesAutoEncoding(filePath);
        var doc = ParseIniDocument(lines);

        // P1-01 (v1.1.17): FFFTP の「全設定を暗号化する」モード (EncryptedOptions / EncryptAll=1 / CredentialCheck1)
        // は項目ごとの独自変換を含むため、誤った部分取り込みや全置換による既存ブックマーク破壊を防ぐ目的で
        // 検出時点で HostCount=0・IsEncryptedAllSettings=true を返し、取り込み処理を安全に停止させる。
        if (IsFullSettingsEncryptedDocument(doc, masterPasswordForDetectorCheck: null))
        {
            return new IniPreviewSummary(0, 0, 0, encName, IsEncryptedAllSettings: true);
        }

        // P2-01 (v1.1.23): 途中で切れた INI（宣言件数不足・必須項目欠落・不完全行）を保存前に検出して中止する
        ValidateIniCompletenessOrThrow(doc);

        bool isEncryptedPasswordDoc = IsEncryptedPasswordDocument(doc);
        int hosts = 0;
        int groups = 0;
        int encrypted = 0;

        foreach (var (_, kv, _) in doc.HostSections)
        {
            var (isGroup, _) = ParseHierarchyLevel(kv);
            if (isGroup)
            {
                groups++;
                continue;
            }

            string hostAdrs = GetFirstVal(kv, "HostAdrs", "HostAddress", "Host");
            if (string.IsNullOrWhiteSpace(hostAdrs))
            {
                hostAdrs = GetFirstVal(doc.DefaultHost, "HostAdrs", "HostAddress", "Host");
            }
            if (string.IsNullOrWhiteSpace(hostAdrs))
            {
                continue;
            }

            hosts++;

            // P2-02 (v1.1.16): 匿名判定は公式の Anonymous フラグ（個別優先・DefaultHost継承）に従う
            bool isAnonymous = IsAnonymousHost(kv, doc.DefaultHost, preferUtf8: true, isLegacyUnescapedFtpdx: doc.IsLegacyUnescapedFtpdxIni);
            string rawPass = GetFirstVal(kv, "Password", "PassWord", "Pass");
            if (string.IsNullOrEmpty(rawPass) && !isAnonymous)
            {
                rawPass = GetFirstVal(doc.DefaultHost, "Password", "PassWord", "Pass");
            }

            if (!string.IsNullOrEmpty(rawPass) &&
                (IsEncryptedPasswordFormat(rawPass) || isEncryptedPasswordDoc || LooksLikeCorruptedEncryptedPassword(rawPass)))
            {
                encrypted++;
            }
        }

        return new IniPreviewSummary(hosts, groups, encrypted, encName, IsEncryptedAllSettings: false);
    }

    /// <summary>
    /// FFFTP / FTPDX 互換の通常 INI ファイル (`[FFFTP\Options]`) からブックマーク一覧をインポートする。
    /// 全設定暗号化 INI (`[FFFTP\EncryptedOptions]` / `EncryptAll=1`) を検出した場合は
    /// 誤った取り込みや全置換による既存ブックマーク破壊を防ぐため NotSupportedException を送出して中止する。
    /// </summary>
    public static IniImportResult ImportFromIni(
        string filePath,
        string? masterPassword = null,
        bool includeGroupPrefix = true)
    {
        var (lines, encName) = ReadIniLinesAutoEncoding(filePath);
        var doc = ParseIniDocument(lines);

        string effectiveMaster = string.IsNullOrEmpty(masterPassword)
            ? DefaultMasterPassword
            : masterPassword;

        // P1-01 (v1.1.17): UI だけでなく直接呼び出し経路でも全設定暗号化 INI を検出した時点で即座に安全中止する
        if (IsFullSettingsEncryptedDocument(doc, effectiveMaster))
        {
            throw new NotSupportedException(
                "FFFTP の「マスターパスワードで全設定を暗号化する」形式 (EncryptedOptions / EncryptAll=1) の INI ファイルには現在対応していません。既存ブックマーク保護のため取り込みを中止しました。FFFTP 側で全設定暗号化を一時解除して INI を再保存してから取り込んでください。");
        }

        // P2-01 (v1.1.23): 途中で切れた INI（宣言件数不足・必須項目欠落・不完全行）を取り込み前に検証し、既存設定の消失・上書きを防ぐ
        ValidateIniCompletenessOrThrow(doc);

        // P2-02 (v1.1.13): [FFFTP] / [FFFTP\Options] の Version に従ってバイトエスケープの文字コードを決定
        bool preferUtf8Escapes = doc.IniVersion == 0 || doc.IniVersion >= 1980;
        if (doc.IniVersion == 0 && encName.StartsWith("Shift_JIS", StringComparison.OrdinalIgnoreCase))
        {
            preferUtf8Escapes = false;
        }

        // P2-03 (v1.1.16): Generator=FTPDX (< 1.1.14) は未エスケープ生文字列を出力しているため展開しない
        bool skipUnescape = doc.IsLegacyUnescapedFtpdxIni;

        // P2-01 (v1.1.16): [FFFTP] の EncryptAll と EncryptAllDetector の整合照合を含むヘッダー事前検証
        HeaderMasterPasswordStatus headerMasterStatus = VerifyFileMasterPasswordIfPresent(doc, effectiveMaster, preferUtf8Escapes);
        bool trustRandomTail = headerMasterStatus == HeaderMasterPasswordStatus.VerifiedOfficial;
        // P2-01 (v1.1.22): FTPDX 出力 INI や公式暗号化ヘッダー付き INI では、破損した暗号化欄を平文と誤認させない
        bool isEncryptedPasswordDoc = IsEncryptedPasswordDocument(doc);

        var bookmarks = new List<FtpBookmark>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groupStack = new List<string>();
        var undecryptedNames = new List<string>();

        int groupSkipped = 0;
        int emptySkipped = 0;
        int decryptedCount = 0;
        int undecryptedCount = 0;

        string DecodeTextValue(string raw, bool isWindowsPath)
            => skipUnescape
                ? raw
                : UnescapeFfftpIniValue(raw, isWindowsPath: isWindowsPath, preferUtf8: preferUtf8Escapes);

        foreach (var (_, kv, _) in doc.HostSections)
        {
            var (isGroup, depth) = ParseHierarchyLevel(kv);

            string hostName = DecodeTextValue(GetFirstVal(kv, "HostName", "Name"), isWindowsPath: false).Trim();

            if (isGroup)
            {
                groupSkipped++;
                if (depth < groupStack.Count)
                {
                    groupStack.RemoveRange(depth, groupStack.Count - depth);
                }
                while (groupStack.Count < depth)
                {
                    groupStack.Add("");
                }
                groupStack.Add(hostName);
                continue;
            }

            string rawHostAdrs = GetFirstVal(kv, "HostAdrs", "HostAddress", "Host");
            if (string.IsNullOrWhiteSpace(rawHostAdrs))
            {
                rawHostAdrs = GetFirstVal(doc.DefaultHost, "HostAdrs", "HostAddress", "Host");
            }
            string hostAdrs = DecodeTextValue(rawHostAdrs, isWindowsPath: false).Trim();

            if (string.IsNullOrWhiteSpace(hostAdrs))
            {
                emptySkipped++;
                continue;
            }

            if (depth < groupStack.Count)
            {
                groupStack.RemoveRange(depth, groupStack.Count - depth);
            }

            string baseName = string.IsNullOrWhiteSpace(hostName) ? hostAdrs : hostName;
            string candidateName = baseName;
            if (includeGroupPrefix && depth > 0)
            {
                var activeGroups = groupStack.Take(depth).Where(g => !string.IsNullOrWhiteSpace(g)).ToList();
                if (activeGroups.Count > 0)
                {
                    candidateName = string.Join(" / ", activeGroups) + " / " + baseName;
                }
            }

            string uniqueName = candidateName;
            int suffix = 2;
            while (!usedNames.Add(uniqueName))
            {
                uniqueName = $"{candidateName} ({suffix++})";
            }

            // P2-02 (v1.1.16): 匿名判定は公式の Anonymous フラグ（個別優先・DefaultHost 継承）に従い、
            // 通常の `ftp` アカウント継承を匿名と誤認しない。
            // また匿名ホストは DefaultHost.Password を絶対に継承せず、公式の UserMail を匿名パスワードとして取り込む。
            bool isAnonymous = IsAnonymousHost(kv, doc.DefaultHost, preferUtf8Escapes, skipUnescape);

            string rawUser = GetFirstVal(kv, "UserName", "User");
            if (string.IsNullOrEmpty(rawUser) && !isAnonymous)
            {
                rawUser = GetFirstVal(doc.DefaultHost, "UserName", "User");
            }
            string user = DecodeTextValue(rawUser, isWindowsPath: false).Trim();
            if (isAnonymous && string.IsNullOrEmpty(user))
            {
                user = "anonymous";
            }

            string plainPassword = "";
            string rawPassVal = GetFirstVal(kv, "Password", "PassWord", "Pass");

            if (isAnonymous)
            {
                if (!string.IsNullOrEmpty(rawPassVal))
                {
                    string rawPass = DecodeTextValue(rawPassVal, isWindowsPath: false);
                    bool is0CEncrypted = Is0CEncryptedField(rawPass);
                    if (headerMasterStatus == HeaderMasterPasswordStatus.Mismatch && (is0CEncrypted || isEncryptedPasswordDoc || LooksLikeCorruptedEncryptedPassword(rawPass)))
                    {
                        undecryptedCount++;
                        undecryptedNames.Add(uniqueName);
                    }
                    else if (TryDecryptPassword(rawPass, effectiveMaster, out string decoded, preferUtf8Escapes, trustRandomTail, requireEncryptedFormat: isEncryptedPasswordDoc))
                    {
                        plainPassword = decoded;
                        if (IsEncryptedPasswordFormat(rawPass)) decryptedCount++;
                    }
                    else
                    {
                        undecryptedCount++;
                        undecryptedNames.Add(uniqueName);
                    }
                }
                else
                {
                    // 公式 FFFTP 仕様: 匿名ホストのパスワードには [FFFTP\Options] の UserMail を使用
                    string rawUserMail = GetVal(doc.OptionsSection, "UserMail");
                    if (string.IsNullOrEmpty(rawUserMail)) rawUserMail = GetVal(doc.RootSection, "UserMail");
                    if (!string.IsNullOrEmpty(rawUserMail))
                    {
                        plainPassword = DecodeTextValue(rawUserMail, isWindowsPath: false);
                    }
                }
            }
            else
            {
                if (string.IsNullOrEmpty(rawPassVal))
                {
                    rawPassVal = GetFirstVal(doc.DefaultHost, "Password", "PassWord", "Pass");
                }
                string rawPass = DecodeTextValue(rawPassVal, isWindowsPath: false);

                if (!string.IsNullOrEmpty(rawPass))
                {
                    bool is0CEncrypted = Is0CEncryptedField(rawPass);
                    if (headerMasterStatus == HeaderMasterPasswordStatus.Mismatch && (is0CEncrypted || isEncryptedPasswordDoc || LooksLikeCorruptedEncryptedPassword(rawPass)))
                    {
                        undecryptedCount++;
                        undecryptedNames.Add(uniqueName);
                    }
                    else if (TryDecryptPassword(rawPass, effectiveMaster, out string decoded, preferUtf8Escapes, trustRandomTail, requireEncryptedFormat: isEncryptedPasswordDoc))
                    {
                        plainPassword = decoded;
                        if (IsEncryptedPasswordFormat(rawPass)) decryptedCount++;
                    }
                    else
                    {
                        undecryptedCount++;
                        undecryptedNames.Add(uniqueName);
                    }
                }
            }

            int defaultPort = Math.Clamp(ParseIntFlexible(GetVal(doc.DefaultHost, "Port"), 21), 1, 65535);
            int port = Math.Clamp(ParseIntFlexible(GetVal(kv, "Port"), defaultPort), 1, 65535);

            string rawLocalDir = GetFirstVal(kv, "LocalDir", "LocalInitDir");
            if (string.IsNullOrWhiteSpace(rawLocalDir)) rawLocalDir = GetFirstVal(doc.DefaultHost, "LocalDir", "LocalInitDir");
            string localDir = DecodeTextValue(rawLocalDir, isWindowsPath: true).Trim();

            string rawRemoteDir = GetFirstVal(kv, "RemoteDir", "RemoteInitDir");
            if (string.IsNullOrWhiteSpace(rawRemoteDir)) rawRemoteDir = GetFirstVal(doc.DefaultHost, "RemoteDir", "RemoteInitDir");
            string remoteDir = DecodeTextValue(rawRemoteDir, isWindowsPath: false).Trim();
            if (string.IsNullOrWhiteSpace(remoteDir)) remoteDir = "/";

            EncryptionOption encryption = ResolveEncryption(kv, doc.DefaultHost, port);

            bool allowInvalidCert = ParseBoolFlexible(GetVal(kv, "FTPDX_AllowInvalidCert"), false);
            bool enableFilter = ParseBoolFlexible(GetVal(kv, "FTPDX_EnableFolderFilter"), false);
            string filterFolder = kv.TryGetValue("FTPDX_FilterFolder", out string? ff) ? ff.Trim() : "";
            int workers = TransferConcurrencyPolicy.ClampWorkersForProtocol(ParseIntFlexible(GetVal(kv, "FTPDX_Workers"), TransferConcurrencyPolicy.DefaultWorkers), encryption);
            bool? enableUploadBackup = kv.TryGetValue("FTPDX_EnableUploadBackup", out string? eub) && !string.IsNullOrWhiteSpace(eub)
                ? ParseBoolFlexible(eub, false)
                : null;
            string uploadBackupDir = kv.TryGetValue("FTPDX_UploadBackupDir", out string? ubd) ? ubd.Trim() : "";
            var envKind = Enum.TryParse<ServerEnvironmentKind>(GetVal(kv, "FTPDX_Environment"), ignoreCase: true, out var parsedEnv) && Enum.IsDefined(typeof(ServerEnvironmentKind), parsedEnv)
                ? parsedEnv : ServerEnvironmentKind.Unset;
            string rawAccentColor = GetVal(kv, "FTPDX_AccentColor").Trim();
            string accentColor = ServerProtectionHelper.IsValidHexColor(rawAccentColor) ? rawAccentColor.ToUpperInvariant() : "";
            var protLevel = Enum.TryParse<ServerProtectionLevel>(GetVal(kv, "FTPDX_ProtectionLevel"), ignoreCase: true, out var parsedProt) && Enum.IsDefined(typeof(ServerProtectionLevel), parsedProt)
                ? parsedProt : ServerProtectionLevel.Normal;
            bool reqBackupOnOverwrite = ParseBoolFlexible(GetVal(kv, "FTPDX_RequireBackupOnOverwrite"), false);
            bool enableSyncBrowse = ParseBoolFlexible(GetVal(kv, "FTPDX_EnableSyncBrowsing"), false);
            var localWsMode = Enum.TryParse<WorkspaceBoundaryMode>(GetVal(kv, "FTPDX_LocalWorkspaceMode"), ignoreCase: true, out var parsedLws) && Enum.IsDefined(typeof(WorkspaceBoundaryMode), parsedLws)
                ? parsedLws : WorkspaceBoundaryMode.Unrestricted;
            var remoteWsMode = Enum.TryParse<WorkspaceBoundaryMode>(GetVal(kv, "FTPDX_RemoteWorkspaceMode"), ignoreCase: true, out var parsedRws) && Enum.IsDefined(typeof(WorkspaceBoundaryMode), parsedRws)
                ? parsedRws : WorkspaceBoundaryMode.Unrestricted;
            string rawRemoteWsRoot = DecodeTextValue(GetVal(kv, "FTPDX_RemoteWorkspaceRoot"), isWindowsPath: false).Trim();
            string remoteWsRoot = string.IsNullOrWhiteSpace(rawRemoteWsRoot) ? "" : FtpTransferEngine.NormalizeRemotePath(rawRemoteWsRoot);
            var filenameCaseMode = Enum.TryParse<FilenameCaseSensitivityMode>(GetVal(kv, "FTPDX_FilenameCaseSensitivity"), ignoreCase: true, out var parsedFcs) && Enum.IsDefined(typeof(FilenameCaseSensitivityMode), parsedFcs)
                ? parsedFcs : FilenameCaseSensitivityMode.Auto;
            var allowedLocalDirs = new List<string>();
            string rawAllowedDirs = GetVal(kv, "FTPDX_AllowedLocalWorkspaceDirs");
            if (!string.IsNullOrWhiteSpace(rawAllowedDirs))
            {
                foreach (var part in rawAllowedDirs.Split('|', StringSplitOptions.RemoveEmptyEntries))
                {
                    string decoded = DecodeTextValue(part, isWindowsPath: true).Trim();
                    if (!string.IsNullOrEmpty(decoded)) allowedLocalDirs.Add(decoded);
                }
            }

            bool explicitWs = ParseBoolFlexible(GetVal(kv, "FTPDX_WorkspaceRootsExplicit"), false);
            if (!explicitWs)
            {
                if (localWsMode != WorkspaceBoundaryMode.Unrestricted && !string.IsNullOrWhiteSpace(localDir))
                {
                    var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    if (!allowedLocalDirs.Any(d => string.Equals(d, localDir.Trim(), cmp)))
                        allowedLocalDirs.Insert(0, localDir.Trim());
                }
                if (remoteWsMode != WorkspaceBoundaryMode.Unrestricted && string.IsNullOrWhiteSpace(remoteWsRoot))
                {
                    string normInit = FtpTransferEngine.NormalizeRemotePath(remoteDir);
                    if (normInit != "/") remoteWsRoot = normInit;
                }
            }
            var bm = new FtpBookmark
            {
                Name = uniqueName,
                Host = hostAdrs,
                Port = port,
                User = user,
                Encryption = encryption,
                AllowInvalidCert = allowInvalidCert,
                EnableFolderFilter = enableFilter,
                FilterFolder = filterFolder,
                Workers = workers,
                LocalDir = localDir,
                InitialRemoteDir = FtpTransferEngine.NormalizeRemotePath(remoteDir),
                EnableUploadBackup = enableUploadBackup,
                UploadBackupDir = uploadBackupDir,
                Environment = envKind,
                AccentColorHex = accentColor,
                ProtectionLevel = protLevel,
                RequireUploadBackupOnOverwrite = reqBackupOnOverwrite,
                EnableSyncBrowsing = enableSyncBrowse,
                LocalWorkspaceMode = localWsMode,
                AllowedLocalWorkspaceDirs = allowedLocalDirs,
                RemoteWorkspaceMode = remoteWsMode,
                RemoteWorkspaceRoot = remoteWsRoot,
                FilenameCaseSensitivity = filenameCaseMode,
                WorkspaceRootsExplicitlyConfigured = true
            };
            bm.Password = plainPassword;

            bookmarks.Add(bm);
        }

        return new IniImportResult(
            Bookmarks: bookmarks,
            GroupSkippedCount: groupSkipped,
            EmptyHostSkippedCount: emptySkipped,
            PasswordDecryptedCount: decryptedCount,
            PasswordUndecryptedCount: undecryptedCount,
            UndecryptedHostNames: undecryptedNames,
            DetectedEncodingName: encName);
    }

    /// <summary>
    /// P2-07 (v1.1.10): FTPDX のブックマーク一覧のうち FFFTP 互換 INI で正確に表現できる FTP / FTPS 接続のみをエクスポートする。
    /// SFTP / WebDAV / Amazon S3 ブックマークは設定欠落を防ぐため自動的に除外し、除外件数・名称を返却する。
    /// </summary>
    public static IniExportResult ExportToIni(
        string filePath,
        IReadOnlyList<FtpBookmark> bookmarks,
        bool includePasswords = false,
        string? masterPassword = null,
        bool allowDefaultWeakMasterPassword = false)
    {
        if (includePasswords)
        {
            if (IsDefaultWeakMasterPassword(masterPassword))
            {
                if (!allowDefaultWeakMasterPassword)
                {
                    throw new InvalidOperationException(
                        string.IsNullOrEmpty(masterPassword)
                            ? "パスワードを含めて INI 出力する場合は、任意のマスターパスワードを設定するか、明示的に FFFTP 既定鍵互換モードを選択してください。"
                            : $"\"{DefaultMasterPassword}\" は FFFTP の公開既定固定鍵です。この鍵でパスワードを含めて INI 出力する場合は、別の独自マスターパスワードを設定するか、明示的に FFFTP 既定鍵互換モードを選択してください。");
                }
            }
            else
            {
                // P2-02 (v1.1.19): FFFTP 標準画面で復元不能なマスターパスワード（前後半角空白 / UTF-8 128バイト超）を出力前に拒否
                var pwErr = ValidateExportMasterPassword(masterPassword);
                if (pwErr == ExportMasterPasswordValidationError.LeadingOrTrailingAsciiSpace)
                {
                    throw new ArgumentException(
                        "FFFTP の標準画面はマスターパスワード前後の半角空白を除去するため、先頭または末尾に半角空白を含むマスターパスワードは FFFTP 互換 INI へ出力できません。",
                        nameof(masterPassword));
                }
                if (pwErr == ExportMasterPasswordValidationError.ExceedsMaxUtf8Bytes)
                {
                    int actualBytes = Encoding.UTF8.GetByteCount(masterPassword ?? "");
                    throw new ArgumentException(
                        $"FFFTP の標準画面で復元できるマスターパスワードの上限は UTF-8 で {MaxFfftpMasterPasswordUtf8Bytes} バイトまでです（入力値: {actualBytes} バイト）。128 バイト以内に収めてください。",
                        nameof(masterPassword));
                }
            }
        }

        var exportable = new List<FtpBookmark>(bookmarks.Count);
        var skippedNames = new List<string>();
        foreach (var b in bookmarks)
        {
            if (b.Encryption.IsFtpFamily())
            {
                exportable.Add(b);
            }
            else
            {
                string label = string.IsNullOrWhiteSpace(b.Name) ? b.Host : b.Name;
                skippedNames.Add($"{label} ({b.Encryption})");
            }
        }

        if (exportable.Count == 0)
        {
            throw new InvalidOperationException(
                "FFFTP 互換 INI 形式で出力できる FTP / FTPS ブックマークがありません（SFTP / WebDAV / Amazon S3 の移行には bookmarks.json をご利用ください）。");
        }

        // P2-03 (v1.1.19): パスワードを除外する場合は入力欄等から渡された独自マスターを必ず無視し、
        // FFFTP の初期鍵 (DefaultPassword) でヘッダー確認値を出力して共有用 INI を初期状態で開けるようにする。
        string effectiveMaster = (!includePasswords || string.IsNullOrEmpty(masterPassword))
            ? DefaultMasterPassword
            : masterPassword;

        var sb = new StringBuilder();
        sb.AppendLine("; ============================================================");
        sb.AppendLine($"; FTPDX v{GeneratorVersion} / FFFTP Compatible Settings File (INI)");
        sb.AppendLine($"; ExportedAt: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"; HostCount: {exportable.Count}");
        if (skippedNames.Count > 0)
        {
            sb.AppendLine($"; SkippedNonFtpCount: {skippedNames.Count}");
        }
        sb.AppendLine("; ============================================================");
        sb.AppendLine();
        // P2-01 (v1.1.18): FFFTP v5.8 公式のルートセクション [FFFTP] へ CredentialSalt・CredentialCheck（40文字ハッシュ）・
        // EncryptAll=0・0C 暗号化済み EncryptAllDetector ("0")・EncryptAllChecksum をすべて公式仕様どおりに出力する。
        // これにより独自マスターパスワード付き INI でも FFFTP 標準起動時にマスター入力画面へ正常遷移する。
        uint credentialSalt = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        string credentialCheck = ComputeOfficialCredentialCheck(effectiveMaster, credentialSalt, useUtf8: true);
        string encryptedDetector = EncryptPasswordAes0C("0", effectiveMaster);

        sb.AppendLine("[FFFTP]");
        sb.AppendLine("Version=5800");
        sb.AppendLine($"CredentialSalt={credentialSalt.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"CredentialCheck={credentialCheck}");
        sb.AppendLine("EncryptAll=0");
        sb.AppendLine($"EncryptAllDetector={encryptedDetector}");
        sb.AppendLine(@"EncryptAllChecksum=\00\00\00\00\00\00\00\00\00\00\00\00\00\00\00\00\00\00\00\00");
        sb.AppendLine($"Generator=FTPDX {GeneratorVersion}");
        sb.AppendLine();
        sb.AppendLine("[FFFTP\\Options]");
        sb.AppendLine("Version=5800");
        sb.AppendLine($"SetNum={exportable.Count}");
        sb.AppendLine($"HostCount={exportable.Count}");
        sb.AppendLine();

        for (int i = 0; i < exportable.Count; i++)
        {
            var b = exportable[i];
            bool isAnonUser = string.Equals((b.User ?? "").Trim(), "anonymous", StringComparison.OrdinalIgnoreCase);
            string plain = includePasswords ? b.Password : "";

            // P1-02 (v1.1.17): 「パスワードを暗号化して含める」選択時に匿名FTPの保存済みパスワードが
            // 平文の UserMail へ漏洩しないよう、パスワードが存在する場合は匿名FTPでも必ず
            // ホスト個別の暗号化 Password (0C) ＋ Anonymous=0 として出力する（FFFTP 側でもこの個別パスワードが有効になる）。
            // パスワードを含めない場合または空欄の場合のみ、匿名ユーザーは Anonymous=1 ＋ Password= (空欄) とする。
            bool emitAnonymousFlag;
            string passwordField;
            if (includePasswords && !string.IsNullOrEmpty(plain))
            {
                emitAnonymousFlag = false;
                passwordField = EncryptPasswordAes0C(plain, effectiveMaster);
            }
            else
            {
                emitAnonymousFlag = isAnonUser;
                passwordField = "";
            }

            sb.AppendLine($"[FFFTP\\Options\\Host{i}]");
            sb.AppendLine("Set=0");
            sb.AppendLine($"HostName={EscapeFfftpIniValue(string.IsNullOrWhiteSpace(b.Name) ? b.Host : b.Name)}");
            sb.AppendLine($"HostAdrs={EscapeFfftpIniValue(b.Host)}");
            sb.AppendLine($"UserName={EscapeFfftpIniValue(b.User)}");
            sb.AppendLine($"Anonymous={(emitAnonymousFlag ? 1 : 0)}");
            sb.AppendLine($"Password={passwordField}");

            sb.AppendLine($"LocalDir={EscapeFfftpIniValue(b.LocalDir)}");
            sb.AppendLine($"RemoteDir={EscapeFfftpIniValue(string.IsNullOrWhiteSpace(b.InitialRemoteDir) ? "/" : b.InitialRemoteDir)}");
            sb.AppendLine($"Port={Math.Clamp(b.Port, 1, 65535)}");

            // P2-03 (v1.1.13): FFFTP v5.8 公式の暗号化フラグ項目名 (NoEncryption / FTPES / FTPIS / SFTP) を出力
            // （旧 FTPDX 互換のため Use* キーも併記）
            var (usePlain, useFtpes, useFtpis) = b.Encryption switch
            {
                EncryptionOption.PlainFtp => (1, 0, 0),
                EncryptionOption.ExplicitFtps => (0, 1, 0),
                EncryptionOption.ImplicitFtps => (0, 0, 1),
                _ => (1, 1, 0) // Auto
            };
            sb.AppendLine($"NoEncryption={usePlain}");
            sb.AppendLine($"FTPES={useFtpes}");
            sb.AppendLine($"FTPIS={useFtpis}");
            sb.AppendLine("SFTP=0");
            sb.AppendLine($"UseNoEncryption={usePlain}");
            sb.AppendLine($"UseFTPES={useFtpes}");
            sb.AppendLine($"UseFTPIS={useFtpis}");
            sb.AppendLine("UseSFTP=0");

            // FTPDX 拡張設定（FFFTP 読み込み時は未知キーとして安全に無視される）
            sb.AppendLine($"FTPDX_Encryption={b.Encryption}");
            sb.AppendLine($"FTPDX_AllowInvalidCert={(b.AllowInvalidCert ? 1 : 0)}");
            sb.AppendLine($"FTPDX_EnableFolderFilter={(b.EnableFolderFilter ? 1 : 0)}");
            sb.AppendLine($"FTPDX_FilterFolder={SanitizeIniValue(b.FilterFolder)}");
            sb.AppendLine($"FTPDX_Workers={TransferConcurrencyPolicy.ClampWorkersForProtocol(b.Workers, b.Encryption)}");
            if (b.EnableUploadBackup.HasValue)
            {
                sb.AppendLine($"FTPDX_EnableUploadBackup={(b.EnableUploadBackup.Value ? 1 : 0)}");
            }
            if (!string.IsNullOrWhiteSpace(b.UploadBackupDir))
            {
                sb.AppendLine($"FTPDX_UploadBackupDir={SanitizeIniValue(b.UploadBackupDir)}");
            }
            if (b.Environment != ServerEnvironmentKind.Unset) sb.AppendLine($"FTPDX_Environment={b.Environment}");
            if (ServerProtectionHelper.IsValidHexColor(b.AccentColorHex)) sb.AppendLine($"FTPDX_AccentColor={b.AccentColorHex.Trim().ToUpperInvariant()}");
            if (b.ProtectionLevel != ServerProtectionLevel.Normal) sb.AppendLine($"FTPDX_ProtectionLevel={b.ProtectionLevel}");
            if (b.RequireUploadBackupOnOverwrite) sb.AppendLine("FTPDX_RequireBackupOnOverwrite=1");
            if (b.EnableSyncBrowsing) sb.AppendLine("FTPDX_EnableSyncBrowsing=1");
            if (b.LocalWorkspaceMode != WorkspaceBoundaryMode.Unrestricted) sb.AppendLine($"FTPDX_LocalWorkspaceMode={b.LocalWorkspaceMode}");
            if (b.AllowedLocalWorkspaceDirs is { Count: > 0 })
            {
                string joined = string.Join("|", b.AllowedLocalWorkspaceDirs.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => EscapeFfftpIniValue(d.Trim())));
                if (!string.IsNullOrEmpty(joined)) sb.AppendLine($"FTPDX_AllowedLocalWorkspaceDirs={joined}");
            }
            if (b.RemoteWorkspaceMode != WorkspaceBoundaryMode.Unrestricted) sb.AppendLine($"FTPDX_RemoteWorkspaceMode={b.RemoteWorkspaceMode}");
            if (!string.IsNullOrWhiteSpace(b.RemoteWorkspaceRoot)) sb.AppendLine($"FTPDX_RemoteWorkspaceRoot={EscapeFfftpIniValue(FtpTransferEngine.NormalizeRemotePath(b.RemoteWorkspaceRoot))}");
            if (b.FilenameCaseSensitivity != FilenameCaseSensitivityMode.Auto) sb.AppendLine($"FTPDX_FilenameCaseSensitivity={b.FilenameCaseSensitivity}");
            if (b.WorkspaceRootsExplicitlyConfigured) sb.AppendLine("FTPDX_WorkspaceRootsExplicit=1");
            sb.AppendLine();
        }

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // UTF-8 (BOM付き: FFFTP Ver.1.98以降および Windows メモ帳との互換性が最も高い)
        string tmpPath = $"{filePath}.{Guid.NewGuid():N}.ftpdxtmp";
        try
        {
            File.WriteAllText(tmpPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.Move(tmpPath, filePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }

        return new IniExportResult(exportable.Count, skippedNames.Count, skippedNames);
    }

    // =========================================================================
    // INI パース・エンコーディング自動判別
    // =========================================================================

    private static byte[] ReadAllBytesShared(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length > MaxIniFileBytes)
        {
            throw new InvalidDataException($"INI file exceeds maximum allowed size ({MaxIniFileBytes / (1024 * 1024)} MB).");
        }
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    private static (string[] Lines, string EncodingName) ReadIniLinesAutoEncoding(string filePath)
    {
        byte[] raw = ReadAllBytesShared(filePath);
        if (raw.Length == 0) return (Array.Empty<string>(), "UTF-8");

        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
        {
            string text = Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
            return (text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'), "UTF-8 (BOM)");
        }
        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
        {
            string text = Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
            return (text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'), "UTF-16 LE");
        }
        if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
        {
            string text = Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2);
            return (text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'), "UTF-16 BE");
        }

        // BOM なし UTF-16 LE / BE 検出（ASCII 文字間の 0x00 パターンを検査）
        if (TryDetectBomlessUtf16(raw, out bool isLittleEndian))
        {
            Encoding utf16 = isLittleEndian ? Encoding.Unicode : Encoding.BigEndianUnicode;
            string text = utf16.GetString(raw);
            return (text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'), isLittleEndian ? "UTF-16 LE" : "UTF-16 BE");
        }

        // P2-02 (v1.1.12): ファイル全体が厳密 UTF-8 として完全に妥当な場合は、
        // CP932 との漢字数比較を行わず即座に UTF-8 として確定する（例: "開発" が CP932 誤読 "髢狗匱" に化けるのを防止）。
        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        if (TryDecodeStrict(strictUtf8, raw, out string wholeUtf8))
        {
            return (wholeUtf8.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'), "UTF-8");
        }

        // ファイル内に非 UTF-8 バイトが存在する場合のみ、行単位で UTF-8 混在か純 Shift_JIS (CP932) かを判定する
        Encoding cp932 = Encoding.GetEncoding(932);
        List<byte[]> rawLines = SplitRawLines(raw);

        int validUtf8NonAsciiLines = 0;
        int invalidUtf8NonAsciiLines = 0;
        foreach (byte[] lineBytes in rawLines)
        {
            if (!ContainsNonAscii(lineBytes)) continue;
            if (TryDecodeStrict(strictUtf8, lineBytes, out _))
                validUtf8NonAsciiLines++;
            else
                invalidUtf8NonAsciiLines++;
        }

        // 純 Shift_JIS (CP932) ファイル（有効な UTF-8 非 ASCII 行が存在しない）
        if (validUtf8NonAsciiLines == 0)
        {
            string cpText = cp932.GetString(raw);
            return (cpText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'), "Shift_JIS (CP932)");
        }

        // UTF-8 と CP932 が混在するファイル: 厳密 UTF-8 として妥当な行は UTF-8 のまま復号し、非 UTF-8 行のみ CP932 補完
        if (validUtf8NonAsciiLines >= invalidUtf8NonAsciiLines)
        {
            var decodedLines = new string[rawLines.Count];
            for (int i = 0; i < rawLines.Count; i++)
            {
                byte[] lb = rawLines[i];
                if (!ContainsNonAscii(lb))
                {
                    decodedLines[i] = Encoding.ASCII.GetString(lb);
                }
                else if (TryDecodeStrict(strictUtf8, lb, out string u8Line))
                {
                    decodedLines[i] = u8Line;
                }
                else
                {
                    decodedLines[i] = cp932.GetString(lb);
                }
            }
            return (decodedLines, "UTF-8 (混在行 CP932 補完)");
        }

        // 大多数が非 UTF-8（Shift_JIS 主体）の場合
        string sjisFallback = cp932.GetString(raw);
        return (sjisFallback.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'), "Shift_JIS (CP932)");
    }

    private static bool TryDetectBomlessUtf16(byte[] raw, out bool isLittleEndian)
    {
        isLittleEndian = true;
        if (raw.Length < 4 || raw.Length % 2 != 0) return false;
        int samplePairs = Math.Min(raw.Length / 2, 256);
        int evenZero = 0;
        int oddZero = 0;
        for (int i = 0; i < samplePairs; i++)
        {
            byte b0 = raw[i * 2];
            byte b1 = raw[i * 2 + 1];
            if (b0 == 0 && b1 >= 0x09 && b1 <= 0x7E) evenZero++;
            if (b1 == 0 && b0 >= 0x09 && b0 <= 0x7E) oddZero++;
        }
        int threshold = Math.Max(4, samplePairs / 4);
        if (oddZero >= threshold && evenZero == 0)
        {
            isLittleEndian = true;
            return true;
        }
        if (evenZero >= threshold && oddZero == 0)
        {
            isLittleEndian = false;
            return true;
        }
        return false;
    }

    private static List<byte[]> SplitRawLines(byte[] raw)
    {
        var lines = new List<byte[]>();
        int start = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == (byte)'\n')
            {
                int len = i - start;
                if (len > 0 && raw[start + len - 1] == (byte)'\r') len--;
                var slice = new byte[len];
                if (len > 0) Buffer.BlockCopy(raw, start, slice, 0, len);
                lines.Add(slice);
                start = i + 1;
            }
        }
        if (start <= raw.Length)
        {
            int len = raw.Length - start;
            if (len > 0 && raw[start + len - 1] == (byte)'\r') len--;
            var slice = new byte[len];
            if (len > 0) Buffer.BlockCopy(raw, start, slice, 0, len);
            lines.Add(slice);
        }
        return lines;
    }

    private static bool ContainsNonAscii(byte[] bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] >= 0x80) return true;
        }
        return false;
    }

    private static bool TryDecodeStrict(Encoding encoding, byte[] bytes, out string decoded)
    {
        try
        {
            decoded = encoding.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            decoded = "";
            return false;
        }
    }

    /// <summary>
    /// P2-02 (v1.1.13): FFFTP v5.8 公式の 2 桁 16 進バイトエスケープ (\HH) を INI の Version（UTF-8 / Shift_JIS）に従って展開する。
    /// 連続したバイト列（ASCII 第2バイトが混ざる Shift_JIS 文字例: \8AJ\94\AD を含む）を一括デコードしつつ、
    /// \uHHHH / \UHHHHHHHH / \xHH や、非エスケープの通常 Windows ローカルパス (C:\Users\new\test) とも安全に両立する。
    /// </summary>
    internal static string UnescapeFfftpIniValue(string val, bool isWindowsPath, bool preferUtf8 = true)
    {
        if (string.IsNullOrEmpty(val) || !val.Contains('\\')) return val;

        // P2 (v1.1.14): 公式 FFFTP 形式の Windows パス（例: C:\\Users\\\E9\96\8B\E7\99\BA や C:\\Users\\01data）では
        // `\\`（パス区切り二重化）と `\HH`（バイトエスケープ）が同一文字列内に混在するため、
        // 有効な FFFTP エスケープ形式と判定された場合は `\\` と `\HH` の両方を同時に展開する。
        bool isFfftpEscapedWinPath = isWindowsPath && IsValidFfftpEscapedWindowsPath(val);
        bool allowTwoHexByteEscape = !isWindowsPath || isFfftpEscapedWinPath;
        bool decodeSimpleBackslash = !isWindowsPath || isFfftpEscapedWinPath || LooksLikeFullyDoubledBackslashPath(val);

        var sb = new StringBuilder(val.Length);
        var byteBuf = new List<byte>();

        void FlushByteBuffer()
        {
            if (byteBuf.Count == 0) return;
            byte[] arr = byteBuf.ToArray();
            byteBuf.Clear();
            sb.Append(DecodeEscapedByteRun(arr, preferUtf8));
        }

        int i = 0;
        while (i < val.Length)
        {
            char ch = val[i];
            if (ch != '\\' || i + 1 >= val.Length)
            {
                if (ch <= 0x7F && byteBuf.Count > 0)
                {
                    // CP932 の第2バイト (0x40..0x7E) が ASCII 文字として直後に続くケースを壊さないよう
                    // 進行中の byteBuf へそのまま連結する
                    byteBuf.Add((byte)ch);
                }
                else
                {
                    FlushByteBuffer();
                    sb.Append(ch);
                }
                i++;
                continue;
            }

            char next = val[i + 1];

            // 1) \uHHHH (UTF-16 コード単位、サロゲートペア対応)
            if (next == 'u' && i + 5 < val.Length && TryParseHexUInt(val, i + 2, 4, out uint u16))
            {
                FlushByteBuffer();
                sb.Append((char)u16);
                i += 6;
                continue;
            }

            // 2) \UHHHHHHHH (UTF-32 コードポイント)
            if (next == 'U' && i + 9 < val.Length && TryParseHexUInt(val, i + 2, 8, out uint u32) &&
                u32 <= 0x10FFFF && !(u32 >= 0xD800 && u32 <= 0xDFFF))
            {
                FlushByteBuffer();
                sb.Append(char.ConvertFromUtf32((int)u32));
                i += 10;
                continue;
            }

            // 3) \xHHHH (4桁16進 UTF-16) または \xHH (2桁16進バイト列)
            if ((next == 'x' || next == 'X') && i + 3 < val.Length && TryParseHexUInt(val, i + 2, 2, out uint b2))
            {
                uint u16x = 0;
                bool has4Hex = i + 5 < val.Length && TryParseHexUInt(val, i + 2, 4, out u16x);
                bool nextAfter2IsBackslashX = i + 5 < val.Length && val[i + 4] == '\\' && (val[i + 5] == 'x' || val[i + 5] == 'X');
                if (has4Hex && !nextAfter2IsBackslashX && byteBuf.Count == 0 && u16x >= 0x0100)
                {
                    FlushByteBuffer();
                    sb.Append((char)u16x);
                    i += 6;
                    continue;
                }
                byteBuf.Add((byte)b2);
                i += 4;
                continue;
            }

            // 4) FFFTP 公式 \HH (2桁16進バイトエスケープ: 例 \E9\96\8B\E7\99\BA / \8AJ\94\AD / \5C)
            if (allowTwoHexByteEscape && i + 2 < val.Length && TryParseHexUInt(val, i + 1, 2, out uint ffftpByte))
            {
                byteBuf.Add((byte)ffftpByte);
                i += 3;
                continue;
            }

            // 5) 単純エスケープ (\\, \", \t, \r, \n)
            if (decodeSimpleBackslash)
            {
                if (next == '\\')
                {
                    if (byteBuf.Count > 0) byteBuf.Add((byte)'\\');
                    else sb.Append('\\');
                    i += 2;
                    continue;
                }
                if (!isWindowsPath && next == '"')
                {
                    if (byteBuf.Count > 0) byteBuf.Add((byte)'"');
                    else sb.Append('"');
                    i += 2;
                    continue;
                }
                if (!isWindowsPath && next == 't')
                {
                    FlushByteBuffer();
                    sb.Append('\t');
                    i += 2;
                    continue;
                }
                if (!isWindowsPath && next == 'n')
                {
                    FlushByteBuffer();
                    sb.Append('\n');
                    i += 2;
                    continue;
                }
                if (!isWindowsPath && next == 'r')
                {
                    FlushByteBuffer();
                    sb.Append('\r');
                    i += 2;
                    continue;
                }
            }

            FlushByteBuffer();
            sb.Append(val[i++]);
        }

        FlushByteBuffer();
        return sb.ToString();
    }

    private static string DecodeEscapedByteRun(byte[] bytes, bool preferUtf8)
    {
        var strictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        Encoding cp932 = Encoding.GetEncoding(932);
        Encoding strictCp932 = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

        if (preferUtf8)
        {
            if (TryDecodeStrict(strictUtf8, bytes, out string u8)) return u8;
            return cp932.GetString(bytes);
        }
        else
        {
            if (TryDecodeStrict(strictCp932, bytes, out string sjis)) return sjis;
            if (TryDecodeStrict(strictUtf8, bytes, out string u8)) return u8;
            return cp932.GetString(bytes);
        }
    }

    /// <summary>
    /// P2-04 (v1.1.15): すべての `\` が公式 FFFTP エスケープ（`\\`, `\HH`, `\uHHHH`, `\UHHHHHHHH`, `\xHH`）として
    /// 整合している Windows パスかを判定する。
    /// ・ドライブパス (X:\...) の直後が `\\` または `\5C` でない場合（例: v1.1.13 出力の C:\2026、C:\ab\cd、C:\Users\test）は
    ///   非エスケープ生パスとして即座に false を返し、`\20` が空白等へ誤変換されるのを防止する。
    /// ・生 UNC パス (\\server\2026: 先頭 2 連のみで 4 連 `\\\\` でない) も即座に false を返す。
    /// </summary>
    private static bool IsValidFfftpEscapedWindowsPath(string val)
    {
        bool startsWithHex5CDriveSep = false;
        if (val.Length >= 3 && char.IsAsciiLetter(val[0]) && val[1] == ':' && val[2] == '\\')
        {
            bool hasDoubledDriveSep = val.Length >= 4 && val[3] == '\\';
            startsWithHex5CDriveSep = val.Length >= 5 && val[3] == '5' && (val[4] == 'C' || val[4] == 'c');
            if (!hasDoubledDriveSep && !startsWithHex5CDriveSep) return false;
        }

        if (val.StartsWith("\\\\", StringComparison.Ordinal) && !val.StartsWith("\\\\\\\\", StringComparison.Ordinal))
        {
            return false;
        }

        bool foundAnyEscape = false;
        bool foundStrongEscapeEvidence = false;
        int i = 0;
        while (i < val.Length)
        {
            if (val[i] != '\\') { i++; continue; }
            if (i + 1 >= val.Length) return false;

            char next = val[i + 1];
            if (next == '\\')
            {
                foundAnyEscape = true;
                foundStrongEscapeEvidence = true;
                i += 2;
                continue;
            }
            if (next == 'u' && i + 5 < val.Length && TryParseHexUInt(val, i + 2, 4, out _))
            {
                foundAnyEscape = true;
                foundStrongEscapeEvidence = true;
                i += 6;
                continue;
            }
            if (next == 'U' && i + 9 < val.Length && TryParseHexUInt(val, i + 2, 8, out _))
            {
                foundAnyEscape = true;
                foundStrongEscapeEvidence = true;
                i += 10;
                continue;
            }
            if ((next == 'x' || next == 'X') && i + 3 < val.Length && TryParseHexUInt(val, i + 2, 2, out _))
            {
                foundAnyEscape = true;
                foundStrongEscapeEvidence = true;
                i += 4;
                continue;
            }
            if (i + 2 < val.Length && TryParseHexUInt(val, i + 1, 2, out uint hexByte))
            {
                if (hexByte < 0x20) return false;
                foundAnyEscape = true;
                if (hexByte >= 0x80) foundStrongEscapeEvidence = true;
                i += 3;
                continue;
            }

            return false;
        }
        // P2-03 (v1.1.16): `C:\5C-work` のような未エスケープ生パスが `\5C` 展開されて `C:\-work` に化けるのを防止
        if (startsWithHex5CDriveSep && !foundStrongEscapeEvidence)
        {
            return false;
        }
        return foundAnyEscape;
    }

    /// <summary>
    /// P2 (v1.1.14): FFFTP v5.8 の INI 読込規則に合わせてバックスラッシュを `\\` へエスケープする。
    /// これにより `C:\01_data\2026` のような数字・16進文字始まりのフォルダを含むパスが
    /// FFFTP 側で `\01` / `\20` バイトエスケープとして誤解釈・破損するのを防止する。
    /// </summary>
    internal static string EscapeFfftpIniValue(string? val)
    {
        string sanitized = SanitizeIniValue(val ?? "");
        if (string.IsNullOrEmpty(sanitized)) return "";
        return sanitized.Replace("\\", "\\\\");
    }

    private static bool LooksLikeFullyDoubledBackslashPath(string val)
    {
        if (!val.Contains("\\\\", StringComparison.Ordinal)) return false;
        if (val.StartsWith("\\\\", StringComparison.Ordinal) && !val.StartsWith("\\\\\\\\", StringComparison.Ordinal))
            return false;
        int start = val.StartsWith("\\\\\\\\", StringComparison.Ordinal) ? 4 : 0;
        for (int i = start; i < val.Length; i++)
        {
            if (val[i] == '\\')
            {
                if (i + 1 >= val.Length || val[i + 1] != '\\')
                {
                    return false;
                }
                i++;
            }
        }
        return true;
    }

    private static bool TryParseHexUInt(string s, int start, int length, out uint value)
    {
        value = 0;
        if (start + length > s.Length) return false;
        return uint.TryParse(s.AsSpan(start, length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }

    private sealed class ParsedIniDocument
    {
        public Dictionary<string, string> RootSection { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> OptionsSection { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> EncryptedOptionsSection { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> DefaultHost { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> EncryptedDefaultHost { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(int Index, Dictionary<string, string> Values, bool IsEncryptedSection)> HostSections { get; } = new();
        public int IniVersion { get; set; }
        public bool HasEncryptedOptions { get; set; }
        public bool IsEncryptAllEnabled { get; set; }
        public bool HasExplicitEncryptAll { get; set; }
        public Version? FtpdxGeneratorVersion { get; set; }
        public bool IsLegacyUnescapedFtpdxIni => FtpdxGeneratorVersion != null && FtpdxGeneratorVersion < new Version(1, 1, 14);
        public bool HasMalformedNonEmptyLine { get; set; }
    }

    private static bool Is0CEncryptedField(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        return trimmed.StartsWith("0C", StringComparison.OrdinalIgnoreCase) && IsEncryptedPasswordFormat(trimmed);
    }

    private static ParsedIniDocument ParseIniDocument(string[] lines)
    {
        var doc = new ParsedIniDocument();
        Dictionary<string, string>? current = null;

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
                continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                string sectionName = line[1..^1].Trim();
                var m = HostSectionRegex.Match(sectionName);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int idx))
                {
                    bool isEncSec = sectionName.Contains("EncryptedOptions", StringComparison.OrdinalIgnoreCase);
                    if (isEncSec) doc.HasEncryptedOptions = true;
                    current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    doc.HostSections.Add((idx, current, isEncSec));
                }
                else if (sectionName.Equals("FFFTP", StringComparison.OrdinalIgnoreCase))
                {
                    current = doc.RootSection;
                }
                else if (sectionName.Equals("FFFTP\\Options", StringComparison.OrdinalIgnoreCase) ||
                         sectionName.Equals("Options", StringComparison.OrdinalIgnoreCase))
                {
                    current = doc.OptionsSection;
                }
                else if (sectionName.Equals("FFFTP\\EncryptedOptions", StringComparison.OrdinalIgnoreCase) ||
                         sectionName.Equals("EncryptedOptions", StringComparison.OrdinalIgnoreCase))
                {
                    doc.HasEncryptedOptions = true;
                    current = doc.EncryptedOptionsSection;
                }
                else if (sectionName.Equals("FFFTP\\Options\\DefaultHost", StringComparison.OrdinalIgnoreCase) ||
                         sectionName.Equals("Options\\DefaultHost", StringComparison.OrdinalIgnoreCase) ||
                         sectionName.Equals("DefaultHost", StringComparison.OrdinalIgnoreCase))
                {
                    current = doc.DefaultHost;
                }
                else if (sectionName.Equals("FFFTP\\EncryptedOptions\\DefaultHost", StringComparison.OrdinalIgnoreCase) ||
                         sectionName.Equals("EncryptedOptions\\DefaultHost", StringComparison.OrdinalIgnoreCase))
                {
                    doc.HasEncryptedOptions = true;
                    current = doc.EncryptedDefaultHost;
                }
                else if (sectionName.StartsWith("FFFTP\\EncryptedOptions\\", StringComparison.OrdinalIgnoreCase) ||
                         sectionName.StartsWith("EncryptedOptions\\", StringComparison.OrdinalIgnoreCase))
                {
                    doc.HasEncryptedOptions = true;
                    current = null;
                }
                else
                {
                    current = null;
                }
                continue;
            }

            if (current == null) continue;

            int eq = line.IndexOf('=');
            if (eq <= 0)
            {
                doc.HasMalformedNonEmptyLine = true;
                continue;
            }

            string key = UnquoteIniValue(line[..eq].Trim());
            string val = UnquoteIniValue(line[(eq + 1)..].Trim());
            current[key] = val;
        }

        doc.HostSections.Sort((a, b) => a.Index.CompareTo(b.Index));

        int optVer = ParseIntFlexible(GetVal(doc.OptionsSection, "Version"), 0);
        int rootVer = ParseIntFlexible(GetVal(doc.RootSection, "Version"), 0);
        doc.IniVersion = optVer > 0 ? optVer : rootVer;

        // P2-01 / P2-04 (v1.1.16): [FFFTP] の EncryptAll フラグを解析
        if (doc.RootSection.TryGetValue("EncryptAll", out string? rawEncAll) && !string.IsNullOrWhiteSpace(rawEncAll))
        {
            doc.HasExplicitEncryptAll = true;
            doc.IsEncryptAllEnabled = ParseBoolFlexible(rawEncAll, false);
        }

        // P1-01 (v1.1.17): 全設定暗号化モード専用の CredentialCheck1 が存在する場合も全設定暗号化として検出
        if (doc.RootSection.TryGetValue("CredentialCheck1", out string? cc1) && !string.IsNullOrWhiteSpace(cc1))
        {
            doc.HasEncryptedOptions = true;
        }

        // P2-03 (v1.1.16): [FFFTP] の Generator=FTPDX x.y.z を解析し、エスケープ導入前の旧 FTPDX INI (< 1.1.14) を識別
        string gen = GetVal(doc.RootSection, "Generator").Trim();
        if (gen.StartsWith("FTPDX", StringComparison.OrdinalIgnoreCase))
        {
            string verPart = gen[5..].Trim().TrimStart('v', 'V');
            if (Version.TryParse(verPart, out var parsedGenVer))
            {
                doc.FtpdxGeneratorVersion = parsedGenVer;
            }
        }

        return doc;
    }

    /// <summary>
    /// P2-02 (v1.1.13): 公式 FFFTP の `Set` キー（グループビット 0x8000 / 深さマスク 0x7FFF）と、
    /// 旧出力の `Level` キー（グループビット 0x80 または 0x8000）を形式ごとに正確に判定する。
    /// </summary>
    /// <summary>
    /// P1-01 (v1.1.17): FFFTP の「全設定を暗号化する」形式（EncryptedOptions セクション / EncryptAll=1 /
    /// CredentialCheck1 / EncryptAllDetector 復号値 "1"）かを判定する。
    /// </summary>
    private static bool IsFullSettingsEncryptedDocument(ParsedIniDocument doc, string? masterPasswordForDetectorCheck)
    {
        if (doc.HasEncryptedOptions || doc.IsEncryptAllEnabled)
        {
            return true;
        }

        // EncryptAll キーが省略されている場合でも、EncryptAllDetector の復号値が "1" なら全設定暗号化 INI と判定
        string checkPass = string.IsNullOrEmpty(masterPasswordForDetectorCheck)
            ? DefaultMasterPassword
            : masterPasswordForDetectorCheck;
        foreach (var section in new[] { doc.RootSection, doc.OptionsSection })
        {
            if (section.TryGetValue("EncryptAllDetector", out string? rawDet) && Is0CEncryptedField(rawDet))
            {
                if (TryVerifyOfficialEncryptAllDetector(rawDet!.Trim(), checkPass, out string detVal) &&
                    string.Equals(detVal, "1", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// P2-01 (v1.1.22): FTPDX 自身が出力した INI (Generator=FTPDX ...) や、FFFTP の暗号化管理ヘッダー
    /// (CredentialCheck / CredentialSalt / EncryptAllDetector / EncryptAll / EncryptAllChecksum) を持つ INI では、
    /// 非空の Password 欄が常に暗号化形式であることを前提とし、欠損・破損した暗号化文字列を平文と誤認させない。
    /// </summary>
    private static bool IsEncryptedPasswordDocument(ParsedIniDocument doc)
    {
        if (doc.FtpdxGeneratorVersion != null || doc.HasExplicitEncryptAll)
            return true;

        string[] cryptoHeaderKeys = { "EncryptAllDetector", "CredentialCheck", "CredentialSalt", "EncryptAllChecksum" };
        foreach (var section in new[] { doc.RootSection, doc.OptionsSection })
        {
            foreach (string key in cryptoHeaderKeys)
            {
                if (section.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// P2-01 (v1.1.23): 途中で切れた INI ファイルを取り込んで既存の接続パスワードやブックマークを消失させないよう、
    /// ・FTPDX が出力した INI (`Generator=FTPDX ...`) では、宣言件数 (`SetNum`/`HostCount`)・連続セクション (`Host0..HostN-1`)・
    ///   各ホストに必ず出力する必須項目・バージョン別必須ヘッダー・不完全行の有無を厳密に検証する。
    /// ・公式 FFFTP INI でも `[FFFTP\Options]` に `SetNum`/`HostCount` が明記されていて実際のセクション数が不足している場合は途中で切れたファイルとして中止する。
    /// </summary>
    private static void ValidateIniCompletenessOrThrow(ParsedIniDocument doc)
    {
        bool hasSetNum = doc.OptionsSection.TryGetValue("SetNum", out string? rawSetNum) && !string.IsNullOrWhiteSpace(rawSetNum);
        bool hasHostCount = doc.OptionsSection.TryGetValue("HostCount", out string? rawHostCount) && !string.IsNullOrWhiteSpace(rawHostCount);

        int setNum = 0;
        bool validSetNum = hasSetNum && int.TryParse(rawSetNum!.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out setNum) && setNum >= 0;
        int hostCount = 0;
        bool validHostCount = hasHostCount && int.TryParse(rawHostCount!.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out hostCount) && hostCount >= 0;

        if (doc.FtpdxGeneratorVersion != null)
        {
            if (doc.HasMalformedNonEmptyLine)
            {
                throw new InvalidDataException(
                    "FTPDX 互換 INI ファイルが途中で切れているか、不完全な行が含まれているため取り込みを中止しました。完全なバックアップファイルを選択してください。");
            }

            if (doc.FtpdxGeneratorVersion >= new Version(1, 1, 18))
            {
                string[] requiredRootKeys = { "Version", "CredentialSalt", "CredentialCheck", "EncryptAll", "EncryptAllDetector", "EncryptAllChecksum" };
                foreach (string rk in requiredRootKeys)
                {
                    if (!doc.RootSection.TryGetValue(rk, out string? rv) || string.IsNullOrWhiteSpace(rv))
                    {
                        throw new InvalidDataException(
                            $"FTPDX 互換 INI のヘッダー必須項目 ({rk}) が欠落しているため、ファイル途中欠損として取り込みを中止しました。");
                    }
                }
            }

            if ((hasSetNum && !validSetNum) || (hasHostCount && !validHostCount))
            {
                throw new InvalidDataException(
                    "FTPDX 互換 INI のホスト宣言件数 (SetNum / HostCount) が不正なため取り込みを中止しました。");
            }

            if (!validSetNum && !validHostCount)
            {
                throw new InvalidDataException(
                    "FTPDX 互換 INI の [FFFTP\\Options] にホスト宣言件数 (SetNum / HostCount) が存在しないため、ファイル途中欠損として取り込みを中止しました。");
            }

            if (validSetNum && validHostCount && setNum != hostCount)
            {
                throw new InvalidDataException(
                    $"FTPDX 互換 INI の宣言件数が一致しません (SetNum={setNum}, HostCount={hostCount})。破損ファイルとして取り込みを中止しました。");
            }

            int declaredCount = validHostCount ? hostCount : setNum;
            if (declaredCount <= 0 || doc.HostSections.Count != declaredCount)
            {
                throw new InvalidDataException(
                    $"FTPDX 互換 INI のホスト件数が宣言値と一致しません (宣言: {declaredCount} 件, 検出: {doc.HostSections.Count} 件)。ファイルが途中で切れているため取り込みを中止しました。");
            }

            for (int i = 0; i < doc.HostSections.Count; i++)
            {
                var (idx, kv, _) = doc.HostSections[i];
                if (idx != i)
                {
                    throw new InvalidDataException(
                        $"FTPDX 互換 INI のホスト番号が不連続です (期待: Host{i}, 実際: Host{idx})。ファイル途中欠損として取り込みを中止しました。");
                }

                static bool HasNonEmptyKey(Dictionary<string, string> map, string key)
                {
                    return map.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v);
                }

                static bool HasValidIntKeyInRange(Dictionary<string, string> map, string key, int minVal, int maxVal)
                {
                    if (!map.TryGetValue(key, out string? v) || string.IsNullOrWhiteSpace(v)) return false;
                    return int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
                           parsed >= minVal && parsed <= maxVal;
                }

                // FTPDX の ExportToIni が各ホストへ必ず書き出す必須項目をすべて検証
                int maxAllowedWorkers =
                    kv.TryGetValue("FTPDX_Encryption", out string? rawEnc) &&
                    Enum.TryParse<EncryptionOption>(rawEnc?.Trim(), ignoreCase: true, out var parsedEnc)
                        ? TransferConcurrencyPolicy.GetMaxWorkersForProtocol(parsedEnc)
                        : TransferConcurrencyPolicy.MaxWorkersHttpCloud;
                bool hasRequiredKeys =
                    (kv.ContainsKey("Set") || kv.ContainsKey("Level")) &&
                    HasNonEmptyKey(kv, "HostName") &&
                    HasNonEmptyKey(kv, "HostAdrs") &&
                    kv.ContainsKey("UserName") &&
                    (kv.ContainsKey("Password") || kv.ContainsKey("PassWord")) &&
                    kv.ContainsKey("LocalDir") &&
                    HasNonEmptyKey(kv, "RemoteDir") &&
                    HasValidIntKeyInRange(kv, "Port", 1, 65535) &&
                    kv.ContainsKey("UseNoEncryption") &&
                    kv.ContainsKey("UseFTPES") &&
                    kv.ContainsKey("UseFTPIS") &&
                    kv.ContainsKey("UseSFTP") &&
                    HasNonEmptyKey(kv, "FTPDX_Encryption") &&
                    kv.ContainsKey("FTPDX_AllowInvalidCert") &&
                    kv.ContainsKey("FTPDX_EnableFolderFilter") &&
                    kv.ContainsKey("FTPDX_FilterFolder") &&
                    HasValidIntKeyInRange(kv, "FTPDX_Workers", 1, maxAllowedWorkers);

                if (hasRequiredKeys && doc.FtpdxGeneratorVersion >= new Version(1, 1, 13))
                {
                    hasRequiredKeys =
                        kv.ContainsKey("NoEncryption") &&
                        kv.ContainsKey("FTPES") &&
                        kv.ContainsKey("FTPIS") &&
                        kv.ContainsKey("SFTP");
                }

                if (hasRequiredKeys && doc.FtpdxGeneratorVersion >= new Version(1, 1, 15))
                {
                    hasRequiredKeys = kv.ContainsKey("Anonymous");
                }

                if (!hasRequiredKeys)
                {
                    throw new InvalidDataException(
                        $"FTPDX 互換 INI の Host{i} に必須項目が欠落しています。ファイルが途中で切れているか破損しているため、既存設定保護のため取り込みを中止しました。");
                }
            }
            return;
        }

        // 公式 FFFTP INI でも [FFFTP\Options] の SetNum / HostCount に対してホストセクション数が不足していれば途中欠損として安全中止
        int officialDeclared = validSetNum ? setNum : (validHostCount ? hostCount : 0);
        if (officialDeclared > 0 && doc.HostSections.Count < officialDeclared)
        {
            throw new InvalidDataException(
                $"INI ファイルのホスト件数が宣言値より不足しています (宣言: {officialDeclared} 件, 検出: {doc.HostSections.Count} 件)。ファイルが途中で切れているため取り込みを中止しました。");
        }
    }

    private static (bool IsGroup, int Depth) ParseHierarchyLevel(Dictionary<string, string> kv)
    {
        if (kv.TryGetValue("Set", out string? rawSet) && !string.IsNullOrWhiteSpace(rawSet))
        {
            int setVal = ParseIntFlexible(rawSet, 0);
            bool isGroup = (setVal & 0x8000) != 0;
            int depth = setVal & 0x7FFF;
            return (isGroup, depth);
        }

        if (kv.TryGetValue("Level", out string? rawLevel) && !string.IsNullOrWhiteSpace(rawLevel))
        {
            int levelVal = ParseIntFlexible(rawLevel, 0);
            if ((levelVal & 0x8000) != 0)
            {
                return (true, levelVal & 0x7FFF);
            }
            return ((levelVal & 0x80) != 0, levelVal & 0x7F);
        }

        return (false, 0);
    }

    /// <summary>
    /// P2-02 (v1.1.16): ホストが匿名 FTP 接続かを公式の `Anonymous` フラグ（個別優先・DefaultHost 継承）に従って判定する。
    /// 通常アカウント名 `ftp` の共通継承を匿名と誤認しないよう、`Anonymous` 省略時はホスト個別の `UserName=anonymous`（かつ個別パスワード空欄）のみ匿名フォールバックとする。
    /// </summary>
    private static bool IsAnonymousHost(
        Dictionary<string, string> kv,
        Dictionary<string, string> defaultHost,
        bool preferUtf8,
        bool isLegacyUnescapedFtpdx = false)
    {
        // 1. ホスト個別の Anonymous フラグが明示されている場合は最優先
        if (kv.TryGetValue("Anonymous", out string? hostAnon) && !string.IsNullOrWhiteSpace(hostAnon))
        {
            return ParseBoolFlexible(hostAnon, false);
        }

        // 2. DefaultHost の Anonymous フラグを継承（ホスト側で明示的に非匿名ユーザー名を指定していない場合）
        string rawHostUser = GetFirstVal(kv, "UserName", "User");
        string hostUser = string.IsNullOrEmpty(rawHostUser)
            ? ""
            : (isLegacyUnescapedFtpdx ? rawHostUser : UnescapeFfftpIniValue(rawHostUser, isWindowsPath: false, preferUtf8: preferUtf8)).Trim();

        if (defaultHost.TryGetValue("Anonymous", out string? defAnon) && !string.IsNullOrWhiteSpace(defAnon))
        {
            bool defIsAnon = ParseBoolFlexible(defAnon, false);
            if (defIsAnon)
            {
                // ホスト側に通常ユーザー名が明示されている場合は非匿名、空または anonymous なら匿名継承
                return string.IsNullOrEmpty(hostUser) || hostUser.Equals("anonymous", StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        // 3. Anonymous キーがホスト・DefaultHost 双方に存在しない場合の安全な後方互換判定:
        //    ホスト個別の UserName が明示的に "anonymous" かつ個別パスワードが空欄の場合のみ匿名扱い
        //    （通常の "ftp" アカウントや DefaultHost.UserName=ftp 継承は絶対に匿名扱いしない）
        string rawHostPass = GetFirstVal(kv, "Password", "PassWord", "Pass");
        if (hostUser.Equals("anonymous", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(rawHostPass))
        {
            return true;
        }

        return false;
    }

    private enum HeaderMasterPasswordStatus
    {
        NotPresent,
        VerifiedOfficial,
        Mismatch
    }

    /// <summary>
    /// P2-01 (v1.1.18 / v1.1.19): FFFTP v5.8 公式のマスターパスワード確認値 (CredentialCheck) を算出する。
    /// ・CredentialSalt が指定されている場合 (0 を含む): SHA-1(Encoding(masterPassword) || 0x00 || BigEndianUInt32(CredentialSalt))
    /// ・CredentialSalt が省略されている場合 (null): ソルト 4 バイトを付けず SHA-1(Encoding(masterPassword) [|| 0x00])
    /// 生成された 20 バイトを上位・下位ニブルごとに '@' (0x40) 〜 'O' (0x4F) の 40 文字へ符号化する。
    /// </summary>
    internal static string ComputeOfficialCredentialCheck(
        string masterPassword,
        uint? credentialSalt,
        bool useUtf8 = true,
        bool includeNulWhenUnsalted = true)
    {
        string keyPass = string.IsNullOrEmpty(masterPassword) ? DefaultMasterPassword : masterPassword;
        byte[] pwBytes = useUtf8
            ? Encoding.UTF8.GetBytes(keyPass)
            : Encoding.GetEncoding(932).GetBytes(keyPass);

        byte[] input;
        if (credentialSalt.HasValue)
        {
            uint s = credentialSalt.Value;
            input = new byte[pwBytes.Length + 1 + 4];
            Buffer.BlockCopy(pwBytes, 0, input, 0, pwBytes.Length);
            input[pwBytes.Length] = 0;
            input[pwBytes.Length + 1] = (byte)(s >> 24);
            input[pwBytes.Length + 2] = (byte)(s >> 16);
            input[pwBytes.Length + 3] = (byte)(s >> 8);
            input[pwBytes.Length + 4] = (byte)(s & 0xFF);
        }
        else if (includeNulWhenUnsalted)
        {
            input = new byte[pwBytes.Length + 1];
            Buffer.BlockCopy(pwBytes, 0, input, 0, pwBytes.Length);
            input[pwBytes.Length] = 0;
        }
        else
        {
            input = pwBytes;
        }

        byte[] hash = SHA1.HashData(input);
        char[] chars = new char[40];
        for (int i = 0; i < 20; i++)
        {
            byte b = hash[i];
            chars[i * 2] = (char)('@' + (b >> 4));
            chars[i * 2 + 1] = (char)('@' + (b & 0x0F));
        }
        return new string(chars);
    }

    internal static bool IsOfficialCredentialCheckFormat(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string s = value.Trim();
        if (s.Length != 40) return false;
        for (int i = 0; i < 40; i++)
        {
            if (s[i] < '@' || s[i] > 'O') return false;
        }
        return true;
    }

    /// <summary>
    /// P2-01 (v1.1.19): CredentialSalt の「省略 (null)」と「明示値 0 (0u)」および「不正文字列 (false)」を厳密区別して解析する。
    /// </summary>
    internal static bool TryParseCredentialSalt(string? rawSalt, out uint? salt)
    {
        if (string.IsNullOrWhiteSpace(rawSalt))
        {
            salt = null;
            return true;
        }
        string s = rawSalt.Trim();
        if (uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint uval))
        {
            salt = uval;
            return true;
        }
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ival))
        {
            salt = unchecked((uint)ival);
            return true;
        }
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(s[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint hval))
        {
            salt = hval;
            return true;
        }
        salt = null;
        return false;
    }

    internal static uint ParseCredentialSaltUInt32(string? rawSalt)
        => TryParseCredentialSalt(rawSalt, out uint? parsed) && parsed.HasValue ? parsed.Value : 0u;

    internal static bool VerifyOfficialCredentialCheck(
        string expectedCredentialCheck,
        string masterPassword,
        uint? credentialSalt,
        bool preferUtf8 = true)
    {
        if (!IsOfficialCredentialCheckFormat(expectedCredentialCheck)) return false;
        string target = expectedCredentialCheck.Trim();
        byte[] targetBytes = Encoding.ASCII.GetBytes(target);

        bool Matches(bool useUtf8, bool includeNulWhenUnsalted)
        {
            string computed = ComputeOfficialCredentialCheck(masterPassword, credentialSalt, useUtf8, includeNulWhenUnsalted);
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(computed), targetBytes);
        }

        if (credentialSalt.HasValue)
        {
            // 明示ソルトあり（0 を含む）: 必ず 4 バイトソルト付きハッシュのみを厳格照合
            if (Matches(useUtf8: true, includeNulWhenUnsalted: true)) return true;
            if (!preferUtf8 && Matches(useUtf8: false, includeNulWhenUnsalted: true)) return true;
            return false;
        }

        // P2-01 (v1.1.19): CredentialSalt 省略時（ソルトなし）:
        // FFFTP v5.8 公式仕様は終端 NUL を含めた SHA-1(UTF8(master) || 0x00) であり、終端 NUL なしは互換上の許容形式
        if (Matches(useUtf8: true, includeNulWhenUnsalted: true)) return true;
        if (Matches(useUtf8: true, includeNulWhenUnsalted: false)) return true;
        if (!preferUtf8)
        {
            if (Matches(useUtf8: false, includeNulWhenUnsalted: true)) return true;
            if (Matches(useUtf8: false, includeNulWhenUnsalted: false)) return true;
        }
        return false;
    }

    /// <summary>
    /// P2-01 (v1.1.18 / v1.1.19): [FFFTP] / [FFFTP\Options] の公式 CredentialCheck (40文字ハッシュ ＋ 任意の CredentialSalt)
    /// および EncryptAllDetector（公式は通常時 "0"、全暗号化時 "1"）を厳格照合し、
    /// [FFFTP] に EncryptAll が明記されている場合は復号値との整合（0/1 一致）も検証する。
    /// </summary>
    private static HeaderMasterPasswordStatus VerifyFileMasterPasswordIfPresent(
        ParsedIniDocument doc,
        string effectiveMaster,
        bool preferUtf8)
    {
        bool sawVerifier = false;

        // 1. 公式 FFFTP の CredentialCheck (40文字 '@'..'O' ハッシュ ＋ 任意 CredentialSalt) を最優先で厳格照合
        foreach (var section in new[] { doc.RootSection, doc.OptionsSection })
        {
            if (!section.TryGetValue("CredentialCheck", out string? rawCheck) || string.IsNullOrWhiteSpace(rawCheck))
                continue;

            string trimmedCheck = rawCheck.Trim();
            sawVerifier = true;

            if (IsOfficialCredentialCheckFormat(trimmedCheck))
            {
                string? rawSalt = null;
                if (section.TryGetValue("CredentialSalt", out string? s1) && !string.IsNullOrWhiteSpace(s1)) rawSalt = s1;
                else if (doc.RootSection.TryGetValue("CredentialSalt", out string? s2) && !string.IsNullOrWhiteSpace(s2)) rawSalt = s2;
                else if (doc.OptionsSection.TryGetValue("CredentialSalt", out string? s3) && !string.IsNullOrWhiteSpace(s3)) rawSalt = s3;

                if (!TryParseCredentialSalt(rawSalt, out uint? salt))
                {
                    return HeaderMasterPasswordStatus.Mismatch;
                }

                if (!VerifyOfficialCredentialCheck(trimmedCheck, effectiveMaster, salt, preferUtf8))
                {
                    return HeaderMasterPasswordStatus.Mismatch;
                }
            }
            else if (Is0CEncryptedField(trimmedCheck))
            {
                if (!TryDecryptAes0C(trimmedCheck, effectiveMaster, out _, preferUtf8, trustOfficialKeyRandomTail: false))
                {
                    return HeaderMasterPasswordStatus.Mismatch;
                }
            }
            else
            {
                // 不正・破損形式の CredentialCheck を無言で読み飛ばさずフェイルクローズで拒否
                return HeaderMasterPasswordStatus.Mismatch;
            }
        }

        // 2. EncryptAllDetector およびその他の 0C 暗号化確認欄を照合
        string[] verifierKeys = { "EncryptAllDetector", "CredentialCheck2", "CredentialCheck3", "MasterPassword", "PasswordValidation", "PasswordCheck", "Password", "PassWord" };
        foreach (var section in new[] { doc.RootSection, doc.OptionsSection })
        {
            foreach (string key in verifierKeys)
            {
                if (!section.TryGetValue(key, out string? rawVal) || string.IsNullOrWhiteSpace(rawVal))
                    continue;
                string trimmed = rawVal.Trim();
                if (!Is0CEncryptedField(trimmed))
                    continue;

                sawVerifier = true;
                if (key.Equals("EncryptAllDetector", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryVerifyOfficialEncryptAllDetector(trimmed, effectiveMaster, out string detectorValue))
                    {
                        return HeaderMasterPasswordStatus.Mismatch;
                    }
                    // [FFFTP] に EncryptAll が明記されている場合は、復号値 ("0" / "1") との一致を検証する
                    if (doc.HasExplicitEncryptAll)
                    {
                        string expected = doc.IsEncryptAllEnabled ? "1" : "0";
                        if (!string.Equals(detectorValue, expected, StringComparison.Ordinal))
                        {
                            return HeaderMasterPasswordStatus.Mismatch;
                        }
                    }
                }
                else
                {
                    if (!TryDecryptAes0C(trimmed, effectiveMaster, out _, preferUtf8, trustOfficialKeyRandomTail: false))
                    {
                        return HeaderMasterPasswordStatus.Mismatch;
                    }
                }
            }
        }
        return sawVerifier ? HeaderMasterPasswordStatus.VerifiedOfficial : HeaderMasterPasswordStatus.NotPresent;
    }

    private static bool TryVerifyOfficialEncryptAllDetector(string encoded0C, string masterPassword, out string detectorValue)
    {
        detectorValue = "";
        if (!TrySplit0CIvAndCipher(encoded0C, out byte[] iv, out byte[] cipher))
            return false;

        string keyPass = string.IsNullOrEmpty(masterPassword) ? DefaultMasterPassword : masterPassword;
        foreach (byte[] key in BuildOfficial0CKeyCandidates(keyPass))
        {
            try
            {
                using var aes = Aes.Create();
                aes.KeySize = 256;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.None;
                aes.Key = key;
                aes.IV = iv;

                using var dec = aes.CreateDecryptor();
                byte[] decrypted = dec.TransformFinalBlock(cipher, 0, cipher.Length);
                // 公式 FFFTP の EncryptAllDetector は "0\0<random...>" または "1\0<random...>"（PKCS#7 の場合は "0\x0f..." も許容）
                if (decrypted.Length >= 2 && (decrypted[0] == (byte)'0' || decrypted[0] == (byte)'1'))
                {
                    if (decrypted[1] == 0)
                    {
                        detectorValue = decrypted[0] == (byte)'0' ? "0" : "1";
                        return true;
                    }
                    // PKCS#7 パディング (例: "0" + 0x0F×15) 互換
                    byte pad = decrypted[^1];
                    if (pad == decrypted.Length - 1)
                    {
                        bool validPkcs7 = true;
                        for (int i = 1; i < decrypted.Length; i++)
                        {
                            if (decrypted[i] != pad) { validPkcs7 = false; break; }
                        }
                        if (validPkcs7)
                        {
                            detectorValue = decrypted[0] == (byte)'0' ? "0" : "1";
                            return true;
                        }
                    }
                }
            }
            catch { }
        }
        return false;
    }

    private static string UnquoteIniValue(string val)
    {
        // Windows INI では UNC パス (\\server\share) を壊さないようバックスラッシュ展開はせず前後引用符のみ外す
        if (val.Length >= 2 && val.StartsWith('"') && val.EndsWith('"'))
        {
            return val[1..^1];
        }
        return val;
    }

    private static string SanitizeIniValue(string? val)
    {
        if (string.IsNullOrEmpty(val)) return "";
        return val.Replace("\r", "").Replace("\n", "");
    }

    private static string GetVal(Dictionary<string, string> kv, string key)
        => kv.TryGetValue(key, out string? v) ? v : "";

    private static string GetFirstVal(Dictionary<string, string> kv, params string[] keys)
    {
        foreach (string key in keys)
        {
            if (kv.TryGetValue(key, out string? v) && !string.IsNullOrEmpty(v))
                return v;
        }
        return "";
    }

    private static int ParseIntFlexible(string raw, int fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string s = raw.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hexVal))
        {
            return hexVal;
        }
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int decVal))
        {
            return decVal;
        }
        return fallback;
    }

    private static bool ParseBoolFlexible(string raw, bool fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string s = raw.Trim();
        if (s is "1" or "true" or "True" or "TRUE" or "yes" or "YES") return true;
        if (s is "0" or "false" or "False" or "FALSE" or "no" or "NO") return false;
        return fallback;
    }

    /// <summary>
    /// P2-01 (v1.1.13): FFFTP v5.8 公式の暗号化項目名 (NoEncryption / FTPES / FTPIS)、
    /// 共通ホスト設定 ([FFFTP\Options\DefaultHost]) からの継承、および旧 FTPDX 項目名 (UseNoEncryption / UseFTPES / UseFTPIS) をすべて統合解釈する。
    /// </summary>
    private static EncryptionOption ResolveEncryption(
        Dictionary<string, string> kv,
        Dictionary<string, string> defaultHost,
        int port)
    {
        string ftpdxEnc = GetVal(kv, "FTPDX_Encryption").Trim();
        if (!string.IsNullOrEmpty(ftpdxEnc))
        {
            if (Enum.TryParse<EncryptionOption>(ftpdxEnc, ignoreCase: true, out var parsed))
                return parsed;
            if (int.TryParse(ftpdxEnc, out int num) && num >= 0 && num <= 3)
                return (EncryptionOption)num;
        }

        static bool TryReadFlag(Dictionary<string, string> hostKv, Dictionary<string, string> defKv, string officialKey, string legacyKey, out int val)
        {
            if (hostKv.TryGetValue(officialKey, out string? v1) && !string.IsNullOrWhiteSpace(v1))
            {
                val = ParseIntFlexible(v1, 0);
                return true;
            }
            if (hostKv.TryGetValue(legacyKey, out string? v2) && !string.IsNullOrWhiteSpace(v2))
            {
                val = ParseIntFlexible(v2, 0);
                return true;
            }
            if (defKv.TryGetValue(officialKey, out string? v3) && !string.IsNullOrWhiteSpace(v3))
            {
                val = ParseIntFlexible(v3, 0);
                return true;
            }
            if (defKv.TryGetValue(legacyKey, out string? v4) && !string.IsNullOrWhiteSpace(v4))
            {
                val = ParseIntFlexible(v4, 0);
                return true;
            }
            val = 0;
            return false;
        }

        bool hasNoEnc = TryReadFlag(kv, defaultHost, "NoEncryption", "UseNoEncryption", out int useNoEncRaw);
        bool hasFtpes = TryReadFlag(kv, defaultHost, "FTPES", "UseFTPES", out int useFtpes);
        bool hasFtpis = TryReadFlag(kv, defaultHost, "FTPIS", "UseFTPIS", out int useFtpis);

        if (!hasNoEnc && !hasFtpes && !hasFtpis)
            return EncryptionOption.Auto;

        // NoEncryption が明記されていない場合で FTPS フラグのみ指定されている場合は平文許可へ暗黙拡張しない
        int defaultNoEnc = (useFtpes != 0 || useFtpis != 0) ? 0 : 1;
        int useNoEnc = hasNoEnc ? useNoEncRaw : defaultNoEnc;

        if (useNoEnc == 0)
        {
            if (useFtpis != 0 && useFtpes == 0)
                return EncryptionOption.ImplicitFtps;
            if (useFtpes != 0 && useFtpis == 0)
                return EncryptionOption.ExplicitFtps;
            return port == 990 ? EncryptionOption.ImplicitFtps : EncryptionOption.ExplicitFtps;
        }

        if (useFtpes == 0 && useFtpis == 0)
            return EncryptionOption.PlainFtp;

        return EncryptionOption.Auto;
    }
    // =========================================================================
    // FFFTP パスワード暗号化・復号（FFFTP v1.98b〜v5.8 公式 0C AES-256-CBC / 0A / 旧形式 / 平文対応）
    // =========================================================================

    /// <summary>
    /// FFFTP の暗号化パスワード書式かを厳密に判定する（"0Apple" 等の平文誤検知を防止）。
    /// </summary>
    public static bool IsEncryptedPasswordFormat(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.Length < 6) return false;

        if (s.StartsWith("0C", StringComparison.OrdinalIgnoreCase))
        {
            return TrySplit0CIvAndCipher(s, out _, out _);
        }

        if (s.StartsWith("0A", StringComparison.OrdinalIgnoreCase))
        {
            string body = s.Length > 2 && s[2] == ':' ? s[3..] : s[2..];
            if (body.Length < 4) return false;
            // FFFTP 公式 0A（独自ビット回転 ASCII）または 16進形式
            if (TryDecodeHex(body, out _)) return true;
            return TryDecryptFfftpOriginal0ABody(body, out string decoded0A) && decoded0A.Length > 0;
        }

        if (s.StartsWith("0B", StringComparison.OrdinalIgnoreCase))
        {
            string body = s.Length > 2 && s[2] == ':' ? s[3..] : s[2..];
            return body.Length >= 4 && TryDecodeHex(body, out _);
        }

        return false;
    }

    /// <summary>
    /// P2-01 (v1.1.22) / P2-02 (v1.1.23): 暗号化ヘッダーを持たない汎用 INI や単体復号で、
    /// 明示的な区切り構造（`0C{IV}:{欠損暗号文}`, `0C:{...}`, `0A:{...}`, `0B:{...}`）を持つ破損暗号化欄を検出する。
    /// 一方で、`0C` と 16 進文字だけの並び（例: 16 桁の平文パスワード "0C0123456789ABCD"）は
    /// 暗号化ヘッダーがない汎用 INI では平文と区別できないため、破損とは誤判定せず平文として維持する
    /// （FTPDX 出力 INI や暗号化ヘッダー付き INI では `IsEncryptedPasswordDocument` によりコロンなし欠損も厳密拒否される）。
    /// </summary>
    internal static bool LooksLikeCorruptedEncryptedPassword(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (IsEncryptedPasswordFormat(s)) return false;
        if (s.Length < 3) return false;

        static bool IsAllAsciiHex(string text)
        {
            if (text.Length == 0) return false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return false;
            }
            return true;
        }

        if (s.StartsWith("0C", StringComparison.OrdinalIgnoreCase))
        {
            if (s[2] == ':') return true;
            string body = s[2..];
            int colon = body.IndexOf(':');
            if (colon >= 0)
            {
                string ivPart = body[..colon].Trim();
                // 明示的なコロン区切り構造を持つ 0C<16桁以上HexIV>:<欠損または破損暗号文> / 0C<Base64-16B-IV>:<欠損>
                if (ivPart.Length >= 16 && IsAllAsciiHex(ivPart))
                    return true;
                if (TryDecodeHexOrBase64(ivPart, out byte[] ivBytes) && ivBytes.Length == 16)
                    return true;
            }
            return false;
        }

        if (s.StartsWith("0B", StringComparison.OrdinalIgnoreCase))
        {
            return s[2] == ':';
        }

        if (s.StartsWith("0A", StringComparison.OrdinalIgnoreCase))
        {
            return s[2] == ':';
        }

        return false;
    }

    /// <summary>
    /// FFFTP v1.98b〜v5.8 公式 0C 形式の 32 バイト AES-256 鍵を導出する。
    /// hash_key = SHA1(masterPassword + ">g^r=@N7=//z<[`:" ) || SHA1(masterPassword + "VG77dO1#EyC]$|C@")
    /// 先頭 32 バイト（8 個の 32bit ワード）を 4 バイト単位でバイト順反転（Big-Endian -> Little-Endian）する。
    /// </summary>
    internal static byte[] DeriveFfftp0CAesKey(byte[] masterPasswordBytes, bool reverseFourByteWords = true)
        => DeriveFfftp0CAesKeyWithSalts(masterPasswordBytes, Ffftp0CSalt1, Ffftp0CSalt2, reverseFourByteWords);

    private static byte[] DeriveFfftp0CAesKeyWithSalts(
        byte[] masterPasswordBytes,
        byte[] salt1,
        byte[] salt2,
        bool reverseFourByteWords)
    {
        byte[] buf1 = new byte[masterPasswordBytes.Length + salt1.Length];
        Buffer.BlockCopy(masterPasswordBytes, 0, buf1, 0, masterPasswordBytes.Length);
        Buffer.BlockCopy(salt1, 0, buf1, masterPasswordBytes.Length, salt1.Length);

        byte[] buf2 = new byte[masterPasswordBytes.Length + salt2.Length];
        Buffer.BlockCopy(masterPasswordBytes, 0, buf2, 0, masterPasswordBytes.Length);
        Buffer.BlockCopy(salt2, 0, buf2, masterPasswordBytes.Length, salt2.Length);

        byte[] h1 = SHA1.HashData(buf1); // 20 bytes
        byte[] h2 = SHA1.HashData(buf2); // 20 bytes

        byte[] key = new byte[32];
        Buffer.BlockCopy(h1, 0, key, 0, 20);
        Buffer.BlockCopy(h2, 0, key, 20, 12);

        if (reverseFourByteWords)
        {
            for (int i = 0; i < 32; i += 4)
            {
                (key[i], key[i + 3]) = (key[i + 3], key[i]);
                (key[i + 1], key[i + 2]) = (key[i + 2], key[i + 1]);
            }
        }

        return key;
    }

    private static bool TrySplit0CIvAndCipher(string encoded, out byte[] iv, out byte[] cipher)
    {
        iv = Array.Empty<byte>();
        cipher = Array.Empty<byte>();
        if (!encoded.StartsWith("0C", StringComparison.OrdinalIgnoreCase)) return false;

        string body = encoded.Length > 2 && encoded[2] == ':'
            ? encoded[3..].Trim()
            : encoded[2..].Trim();

        int colon = body.IndexOf(':');
        if (colon > 0 && colon < body.Length - 1)
        {
            return TryDecodeHexOrBase64(body[..colon].Trim(), out iv)
                && iv.Length == 16
                && TryDecodeHexOrBase64(body[(colon + 1)..].Trim(), out cipher)
                && cipher.Length > 0
                && cipher.Length % 16 == 0;
        }

        // コロン区切りなしの 0C{32桁HexIV}{HexCipher} 形式にも対応
        if (body.Length >= 64 && body.Length % 32 == 0 && TryDecodeHex(body, out byte[] combined) && combined.Length >= 32)
        {
            iv = combined[..16];
            cipher = combined[16..];
            return cipher.Length > 0 && cipher.Length % 16 == 0;
        }

        return false;
    }

    /// <summary>
    /// P1 (v1.1.12) / P2-04 (v1.1.13): FFFTP v1.98b〜v5.8 公式互換の 0C 形式（公式 16 バイトソルト SHA-1×2＋4バイト反転鍵、
    /// NUL 終端ゼロパディング AES-256-CBC）でパスワードを暗号化する。
    /// 書式: 0C{32桁HexIV}:{HexCipher}
    /// </summary>
    public static string EncryptPasswordAes0C(string plainText, string masterPassword)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        string keyPass = string.IsNullOrEmpty(masterPassword) ? DefaultMasterPassword : masterPassword;

        byte[] key = DeriveFfftp0CAesKey(Encoding.UTF8.GetBytes(keyPass), reverseFourByteWords: true);
        byte[] iv = RandomNumberGenerator.GetBytes(16);
        byte[] utf8 = Encoding.UTF8.GetBytes(plainText);
        // 最低 1 バイトの終端 NUL (0x00) を含めて 16 バイト境界までゼロパディング（FFFTP 公式 DecodePassword3 と完全互換）
        int paddedLen = ((utf8.Length + 1 + 15) / 16) * 16;
        byte[] paddedBuf = new byte[paddedLen];
        Buffer.BlockCopy(utf8, 0, paddedBuf, 0, utf8.Length);

        using var aes = Aes.Create();
        aes.KeySize = 256;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        aes.Key = key;
        aes.IV = iv;

        using var enc = aes.CreateEncryptor();
        byte[] cipher = enc.TransformFinalBlock(paddedBuf, 0, paddedBuf.Length);

        return $"0C{Convert.ToHexString(iv)}:{Convert.ToHexString(cipher)}";
    }

    /// <summary>
    /// FFFTP の各パスワード形式（0C AES-256-CBC / 0A 従来暗号 / 平文）を自動判別して復号を試みる。
    /// </summary>
    public static bool TryDecryptPassword(string rawValue, string masterPassword, out string plainPassword)
        => TryDecryptPassword(rawValue, masterPassword, out plainPassword, preferUtf8: true, trustOfficialKeyRandomTail: false, requireEncryptedFormat: false);

    internal static bool TryDecryptPassword(
        string rawValue,
        string masterPassword,
        out string plainPassword,
        bool preferUtf8,
        bool trustOfficialKeyRandomTail = false,
        bool requireEncryptedFormat = false)
    {
        plainPassword = "";
        if (string.IsNullOrEmpty(rawValue)) return true;

        string s = rawValue.Trim();

        if (!IsEncryptedPasswordFormat(s))
        {
            // P2-01 (v1.1.22): FTPDX/FFFTP の暗号化 INI (requireEncryptedFormat=true) または
            // 途中で欠損・破損した暗号化文字列 (0C... 等) は絶対に平文パスワードとして採用せず未復号扱いにする
            if (requireEncryptedFormat || LooksLikeCorruptedEncryptedPassword(s))
            {
                return false;
            }
            plainPassword = s;
            return true;
        }

        if (s.StartsWith("0C", StringComparison.OrdinalIgnoreCase))
        {
            return TryDecryptAes0C(s, masterPassword, out plainPassword, preferUtf8, trustOfficialKeyRandomTail);
        }

        if (s.StartsWith("0A", StringComparison.OrdinalIgnoreCase))
        {
            return TryDecryptLegacy0A(s, out plainPassword);
        }

        return false;
    }

    private static List<byte[]> BuildOfficial0CKeyCandidates(string keyPass)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<byte[]>();

        void AddUnique(byte[] key)
        {
            string hex = Convert.ToHexString(key);
            if (seen.Add(hex)) result.Add(key);
        }

        byte[] utf8Bytes = Encoding.UTF8.GetBytes(keyPass);
        byte[] cp932Bytes = Encoding.GetEncoding(932).GetBytes(keyPass);
        byte[] utf16Bytes = Encoding.Unicode.GetBytes(keyPass);

        // FFFTP v1.98b〜v5.8 公式鍵（16バイトソルト SHA-1×2 ＋ 4バイト単位エンディアン反転）
        // ※公式仕様にない UTF-16LE 鍵は誤一致率を抑えるため公式候補から除外し、後方互換候補側のみに残す
        AddUnique(DeriveFfftp0CAesKey(utf8Bytes, reverseFourByteWords: true));
        AddUnique(DeriveFfftp0CAesKey(cp932Bytes, reverseFourByteWords: true));
        return result;
    }

    private static List<byte[]> Build0CKeyCandidates(string keyPass)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<byte[]>();

        void AddUnique(byte[] key)
        {
            string hex = Convert.ToHexString(key);
            if (seen.Add(hex)) result.Add(key);
        }

        foreach (byte[] k in BuildOfficial0CKeyCandidates(keyPass)) AddUnique(k);

        byte[] utf8Bytes = Encoding.UTF8.GetBytes(keyPass);
        byte[] cp932Bytes = Encoding.GetEncoding(932).GetBytes(keyPass);
        byte[] utf16Bytes = Encoding.Unicode.GetBytes(keyPass);

        // UTF-16LE / 非反転 SHA-1 バリアント（後方互換）
        AddUnique(DeriveFfftp0CAesKey(utf16Bytes, reverseFourByteWords: true));
        AddUnique(DeriveFfftp0CAesKey(utf8Bytes, reverseFourByteWords: false));

        // FTPDX v0.9〜v1.1.10 でエクスポートされた旧 SHA-256 鍵との後方互換
        AddUnique(SHA256.HashData(utf8Bytes));
        AddUnique(SHA256.HashData(utf16Bytes));
        AddUnique(SHA256.HashData(cp932Bytes));

        // FTPDX v1.1.11 でエクスポートされた旧 17 バイトソルト鍵との後方互換
        AddUnique(DeriveFfftp0CAesKeyWithSalts(utf8Bytes, LegacyV1111Salt1, LegacyV1111Salt2, reverseFourByteWords: true));

        return result;
    }

    private static bool TryDecryptAes0C(
        string encoded,
        string masterPassword,
        out string plainPassword,
        bool preferUtf8 = true,
        bool trustOfficialKeyRandomTail = false)
    {
        plainPassword = "";
        if (!TrySplit0CIvAndCipher(encoded, out byte[] iv, out byte[] cipher))
            return false;

        string keyPass = string.IsNullOrEmpty(masterPassword) ? DefaultMasterPassword : masterPassword;
        List<byte[]> officialKeys = BuildOfficial0CKeyCandidates(keyPass);
        List<byte[]> allKeys = Build0CKeyCandidates(keyPass);

        // 0. ヘッダーの EncryptAllDetector 等により公式マスターパスワードが事前検証済みの場合:
        //    公式 FFFTP v5.8 仕様（空パスワード "\0<random>" を含む NUL 終端後乱数パディング／16・32バイト境界 NUL なし双方）を最優先復号
        if (trustOfficialKeyRandomTail)
        {
            foreach (byte[] key in officialKeys)
            {
                // P2-01 (v1.1.21): ヘッダーでマスター照合済みの公式形式では、厳密な UTF-8 復号・終端処理・
                // 制御文字拒否を維持したうえで文字カテゴリの狭い許可リストを外し、出力した接続パスワード
                // （キーキャップ絵文字 U+20E3、囲み丸 U+20DD、ZWJ/ZWNJ U+200C/U+200D、タグ絵文字等）を漏れなく復元する
                if (TryDecryptAes0CRaw(key, iv, cipher, preferUtf8, allowRandomTailAfterNul: true, minBytesBeforeRandomTail: 0, out plainPassword, strictUnicodeCategory: false))
                {
                    return true;
                }
            }
        }

        // 1. 厳密ゼロパディングまたはブロック境界 NUL なし（全鍵候補のうち公式鍵を優先）
        foreach (byte[] key in officialKeys)
        {
            if (TryDecryptAes0CRaw(key, iv, cipher, preferUtf8, allowRandomTailAfterNul: false, minBytesBeforeRandomTail: 1, out plainPassword))
            {
                return true;
            }
        }

        // 2. PKCS#7 パディング形式（旧 FTPDX v0.9〜v1.1.12 エクスポート・外部 PKCS#7 互換を全鍵候補で優先検証）
        foreach (byte[] key in allKeys)
        {
            if (TryDecryptAes0CPkcs7(key, iv, cipher, preferUtf8, out plainPassword, strictUnicodeCategory: !trustOfficialKeyRandomTail))
            {
                return true;
            }
        }

        // 3. P1 (v1.1.14) / P2-02 (v1.1.15): ヘッダー検査欄なしの単体 0C 復号でも公式の終端後乱数バイト付き文字列を復号する。
        //    ただし誤鍵による 1〜2 バイト偶然衝突を極小化するため minBytesBeforeRandomTail=3 を要求する
        //    （空パスワード・1〜2バイト極短パスワードはヘッダー検証済みパス 0 で確実に復号される）。
        byte[] primaryOfficialUtf8Key = DeriveFfftp0CAesKey(Encoding.UTF8.GetBytes(keyPass), reverseFourByteWords: true);
        if (TryDecryptAes0CRaw(primaryOfficialUtf8Key, iv, cipher, preferUtf8, allowRandomTailAfterNul: true, minBytesBeforeRandomTail: 3, out plainPassword))
        {
            return true;
        }
        byte[] primaryOfficialCp932Key = DeriveFfftp0CAesKey(Encoding.GetEncoding(932).GetBytes(keyPass), reverseFourByteWords: true);
        if (!primaryOfficialCp932Key.AsSpan().SequenceEqual(primaryOfficialUtf8Key) &&
            TryDecryptAes0CRaw(primaryOfficialCp932Key, iv, cipher, preferUtf8, allowRandomTailAfterNul: true, minBytesBeforeRandomTail: 3, out plainPassword))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// P1 (v1.1.14) / P2-04 (v1.1.13): FFFTP v5.8 公式 0C 形式（AES-256-CBC / PaddingMode.None）の復号。
    /// ・FFFTP 公式が文字列終端 (0x00) の後ろに詰める乱数バイト（allowRandomTailAfterNul=true）と、
    ///   末尾ゼロ埋め・16/32 バイト境界 NUL なし（日本語 UTF-8 / ASCII）のすべてに対応。
    /// </summary>
    private static bool TryDecryptAes0CRaw(
        byte[] key,
        byte[] iv,
        byte[] cipher,
        bool preferUtf8,
        bool allowRandomTailAfterNul,
        int minBytesBeforeRandomTail,
        out string plainPassword,
        bool strictUnicodeCategory = true)
    {
        plainPassword = "";
        try
        {
            using var aes = Aes.Create();
            aes.KeySize = 256;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.None;
            aes.Key = key;
            aes.IV = iv;

            using var dec = aes.CreateDecryptor();
            byte[] decrypted = dec.TransformFinalBlock(cipher, 0, cipher.Length);

            if (LooksLikeUtf16LeAscii(decrypted))
            {
                if (TryValidateUtf16LePassword(decrypted, requireAsciiOnly: false, out plainPassword))
                    return true;
            }

            int nulIdx = Array.IndexOf(decrypted, (byte)0);
            if (nulIdx == 0)
            {
                bool allZero = true;
                for (int i = 0; i < decrypted.Length; i++)
                {
                    if (decrypted[i] != 0) { allZero = false; break; }
                }
                // P2-03 (v1.1.15): ヘッダー照合済み (allowRandomTailAfterNul && minBytesBeforeRandomTail == 0) の場合、
                // FFFTP 公式が空パスワードに詰める "\0<random...>" を正規の空パスワード ("") として復号する
                if (allZero || (allowRandomTailAfterNul && minBytesBeforeRandomTail == 0))
                {
                    plainPassword = "";
                    return true;
                }
                return false;
            }

            byte[] payload;
            if (nulIdx > 0)
            {
                bool tailAllZero = true;
                for (int i = nulIdx; i < decrypted.Length; i++)
                {
                    if (decrypted[i] != 0) { tailAllZero = false; break; }
                }

                if (!tailAllZero)
                {
                    if (!allowRandomTailAfterNul) return false;
                    if (nulIdx < minBytesBeforeRandomTail) return false;
                }
                payload = decrypted[..nulIdx];
            }
            else
            {
                // 16バイト / 32バイトちょうど等のブロック境界では NUL を含まない
                payload = decrypted;
            }

            return TryValidateDecryptedText(payload, requireAsciiOnly: false, out plainPassword, preferUtf8, strictUnicodeCategory: strictUnicodeCategory);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDecryptAes0CPkcs7(
        byte[] key,
        byte[] iv,
        byte[] cipher,
        bool preferUtf8,
        out string plainPassword,
        bool strictUnicodeCategory = true)
    {
        plainPassword = "";
        try
        {
            using var aes = Aes.Create();
            aes.KeySize = 256;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = key;
            aes.IV = iv;

            using var dec = aes.CreateDecryptor();
            byte[] decrypted = dec.TransformFinalBlock(cipher, 0, cipher.Length);

            if (LooksLikeUtf16LeAscii(decrypted))
            {
                if (TryValidateUtf16LePassword(decrypted, requireAsciiOnly: false, out plainPassword))
                    return true;
            }

            int nulIdx = Array.IndexOf(decrypted, (byte)0);
            if (nulIdx == 0)
            {
                for (int i = 0; i < decrypted.Length; i++)
                {
                    if (decrypted[i] != 0) return false;
                }
                plainPassword = "";
                return true;
            }

            if (nulIdx > 0)
            {
                bool tailAllZero = true;
                for (int i = nulIdx; i < decrypted.Length; i++)
                {
                    if (decrypted[i] != 0) { tailAllZero = false; break; }
                }
                if (!tailAllZero && nulIdx < 6) return false;
            }
            byte[] trimmed = nulIdx > 0 ? decrypted[..nulIdx] : decrypted;
            return TryValidateDecryptedText(trimmed, requireAsciiOnly: false, out plainPassword, preferUtf8, strictUnicodeCategory: strictUnicodeCategory);
        }
        catch
        {
            return false;
        }
    }

    private static bool LooksLikeUtf16LeAscii(byte[] bytes)
    {
        if (bytes.Length < 4 || bytes.Length % 2 != 0) return false;
        int pairs = 0;
        for (int i = 0; i < bytes.Length; i += 2)
        {
            byte lo = bytes[i];
            byte hi = bytes[i + 1];
            if (lo == 0 && hi == 0)
            {
                for (int j = i; j < bytes.Length; j++)
                {
                    if (bytes[j] != 0) return false;
                }
                break;
            }
            if (hi != 0 || lo < 0x20 || lo > 0x7E) return false;
            pairs++;
        }
        return pairs >= 2;
    }

    private static bool TryValidateUtf16LePassword(byte[] bytes, bool requireAsciiOnly, out string text)
    {
        text = "";
        if (bytes.Length < 2 || bytes.Length % 2 != 0) return false;
        try
        {
            var strictUtf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
            string s = strictUtf16.GetString(bytes);
            int nul = s.IndexOf('\0');
            if (nul >= 0) s = s[..nul];
            if (s.Length > 0 && IsPlausiblePasswordString(s, requireAsciiOnly))
            {
                text = s;
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// FFFTP 旧形式 (0A: 公式ビット回転エンコードおよび旧 Hex-XOR フォールバック) の復号試行
    /// </summary>
    private static bool TryDecryptLegacy0A(string encoded, out string plainPassword)
    {
        plainPassword = "";
        string body = encoded.Length > 2 && encoded[2] == ':'
            ? encoded[3..]
            : encoded[2..];

        // 1. FFFTP 公式 0A 復号（decode_password_original 準拠）
        if (TryDecryptFfftpOriginal0ABody(body, out plainPassword))
        {
            return true;
        }

        // 2. 旧簡易 Hex-XOR 互換フォールバック
        if (!TryDecodeHex(body, out byte[] data) || data.Length < 2)
            return false;

        try
        {
            byte seed = data[0];
            var decoded = new byte[data.Length - 1];
            for (int i = 1; i < data.Length; i++)
            {
                byte b = (byte)(data[i] ^ seed);
                decoded[i - 1] = b;
                seed = (byte)((seed * 3 + 7) & 0xFF);
            }
            int end = decoded.Length;
            while (end > 0 && decoded[end - 1] == 0) end--;
            if (end > 0 && TryValidateDecryptedText(decoded[..end], requireAsciiOnly: true, out string candidate))
            {
                plainPassword = candidate;
                return true;
            }
        }
        catch { }

        return false;
    }

    private static bool TryDecryptFfftpOriginal0ABody(string body, out string plainPassword)
    {
        plainPassword = "";
        if (string.IsNullOrEmpty(body) || body.Length < 2) return false;

        try
        {
            var bytes = new List<byte>(body.Length / 2);
            int idx = 0;
            while (idx + 1 < body.Length)
            {
                int ord1 = body[idx];
                int ord2 = body[idx + 1];
                if (ord1 > 0xFF || ord2 > 0xFF) return false;

                int rnd = (ord1 >> 4) & 0x03;
                int ch = (ord1 & 0x0F) | ((ord2 & 0x0F) << 4);
                ch <<= 8;
                if ((ord1 & 0x01) != 0) idx++;
                idx += 2;
                ch >>= rnd;
                byte decodedByte = (byte)((ch & 0xFF) | ((ch >> 8) & 0xFF));
                if (decodedByte == 0) break;
                bytes.Add(decodedByte);
            }

            if (bytes.Count > 0 && TryValidateDecryptedText(bytes.ToArray(), requireAsciiOnly: true, out string candidate))
            {
                plainPassword = candidate;
                return true;
            }
        }
        catch { }

        return false;
    }

    private static bool TryValidateDecryptedText(
        byte[] bytes,
        bool requireAsciiOnly,
        out string text,
        bool preferUtf8 = true,
        bool strictUnicodeCategory = true)
    {
        text = "";
        if (bytes.Length == 0) return true;

        bool TryUtf8(out string result)
        {
            result = "";
            try
            {
                var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                string s = strictUtf8.GetString(bytes);
                if (IsPlausiblePasswordString(s, requireAsciiOnly, strictUnicodeCategory))
                {
                    result = s;
                    return true;
                }
            }
            catch { }
            return false;
        }

        bool TryCp932(out string result)
        {
            result = "";
            if (requireAsciiOnly) return false;
            try
            {
                Encoding strictCp932 = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                string s = strictCp932.GetString(bytes);
                if (IsPlausiblePasswordString(s, requireAsciiOnly: false, strictUnicodeCategory: true) &&
                    AllNonAsciiAreCommonJapaneseOrFullwidth(s))
                {
                    result = s;
                    return true;
                }
            }
            catch { }
            return false;
        }

        if (preferUtf8)
        {
            // v1.1.13: FFFTP 0C (Ver.1.98b以降) は UTF-8 格納のため、UTF-8 厳密検証のみを許可する。
            // 無条件の UTF-16LE / CP932 フォールバックは、旧 PKCS#7 パディング (0x10×16) や誤鍵ランダム出力を
            // 漢字・ミャンマー文字等として誤復号する原因になるため行わない。
            if (TryUtf8(out text)) return true;
        }
        else
        {
            if (TryCp932(out text)) return true;
            if (TryUtf8(out text)) return true;
        }

        return false;
    }

    private static bool AllNonAsciiAreCommonJapaneseOrFullwidth(string s)
    {
        foreach (char c in s)
        {
            if (c <= 0x7E) continue;
            bool ok = (c >= 0x3000 && c <= 0x30FF) || // 全角スペース・句読点・ひらがな・カタカナ
                      (c >= 0x4E00 && c <= 0x9FFF) || // CJK 統合漢字
                      (c >= 0xFF01 && c <= 0xFF60);   // 全角英数記号
            if (!ok) return false;
        }
        return true;
    }

    private static bool IsPlausiblePasswordString(
        string s,
        bool requireAsciiOnly,
        bool strictUnicodeCategory = true)
    {
        foreach (Rune r in s.EnumerateRunes())
        {
            // U+FFFD および全制御文字 (ASCII C0/DEL・C1 制御文字) はマスター照合済みでも常に拒否する
            if (r.Value == 0xFFFD || Rune.IsControl(r)) return false;
            if (r.Value <= 0x7F)
            {
                if (r.Value < 0x20 || r.Value > 0x7E) return false;
                continue;
            }
            if (requireAsciiOnly) return false;
            if (strictUnicodeCategory)
            {
                var cat = Rune.GetUnicodeCategory(r);
                bool printable = cat is
                    UnicodeCategory.UppercaseLetter or
                    UnicodeCategory.LowercaseLetter or
                    UnicodeCategory.TitlecaseLetter or
                    UnicodeCategory.ModifierLetter or
                    UnicodeCategory.OtherLetter or
                    UnicodeCategory.NonSpacingMark or
                    UnicodeCategory.SpacingCombiningMark or
                    UnicodeCategory.DecimalDigitNumber or
                    UnicodeCategory.LetterNumber or
                    UnicodeCategory.OtherNumber or
                    UnicodeCategory.ConnectorPunctuation or
                    UnicodeCategory.DashPunctuation or
                    UnicodeCategory.OpenPunctuation or
                    UnicodeCategory.ClosePunctuation or
                    UnicodeCategory.InitialQuotePunctuation or
                    UnicodeCategory.FinalQuotePunctuation or
                    UnicodeCategory.OtherPunctuation or
                    UnicodeCategory.MathSymbol or
                    UnicodeCategory.CurrencySymbol or
                    UnicodeCategory.ModifierSymbol or
                    UnicodeCategory.OtherSymbol or
                    UnicodeCategory.SpaceSeparator;
                if (!printable) return false;
            }
        }
        return true;
    }

    private static bool TryDecodeHexOrBase64(string text, out byte[] bytes)
    {
        if (TryDecodeHex(text, out bytes)) return true;
        try
        {
            bytes = Convert.FromBase64String(text);
            return true;
        }
        catch
        {
            bytes = Array.Empty<byte>();
            return false;
        }
    }

    private static bool TryDecodeHex(string hex, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrEmpty(hex) || hex.Length % 2 != 0) return false;
        try
        {
            bytes = Convert.FromHexString(hex);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
