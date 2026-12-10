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
    string DetectedEncodingName);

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
    private const string GeneratorVersion = "1.1.15";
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
        @"^(?:(?:FFFTP\\)?(?:Options\\)?)?(?:Host|Set)(\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// INI ファイルの事前解析（ホスト数・グループ数・暗号化パスワード数・文字コード判定）
    /// </summary>
    public static IniPreviewSummary InspectIniFile(string filePath)
    {
        var (lines, encName) = ReadIniLinesAutoEncoding(filePath);
        var doc = ParseIniDocument(lines);

        int hosts = 0;
        int groups = 0;
        int encrypted = 0;

        foreach (var (_, kv) in doc.HostSections)
        {
            var (isGroup, _) = ParseHierarchyLevel(kv);
            if (isGroup)
            {
                groups++;
                continue;
            }

            // P2 (v1.1.14): 共通ホスト設定 ([FFFTP\Options\DefaultHost]) から HostAdrs / Password を継承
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
            // P1 (v1.1.15): 匿名ホスト (Anonymous=1 または anonymous/ftp ユーザー) へ共通ホストのパスワードを絶対に引き継がない
            bool isAnonymous = IsAnonymousHost(kv, doc.DefaultHost, preferUtf8: true);
            string rawPass = GetFirstVal(kv, "Password", "PassWord", "Pass");
            if (string.IsNullOrEmpty(rawPass) && !isAnonymous)
            {
                rawPass = GetFirstVal(doc.DefaultHost, "Password", "PassWord", "Pass");
            }
            if (IsEncryptedPasswordFormat(rawPass))
            {
                encrypted++;
            }
        }

        return new IniPreviewSummary(hosts, groups, encrypted, encName);
    }

    /// <summary>
    /// FFFTP / FTPDX 互換 INI ファイルからブックマーク一覧をインポートする。
    /// </summary>
    public static IniImportResult ImportFromIni(
        string filePath,
        string? masterPassword = null,
        bool includeGroupPrefix = true)
    {
        var (lines, encName) = ReadIniLinesAutoEncoding(filePath);
        var doc = ParseIniDocument(lines);

        // P2-02 (v1.1.13): [FFFTP] / [FFFTP\Options] の Version に従ってバイトエスケープの文字コードを決定
        // （FFFTP 1.98+ / v5.8 は UTF-8、1.97b 以前 (< 1980) は Shift_JIS CP932）
        bool preferUtf8Escapes = doc.IniVersion == 0 || doc.IniVersion >= 1980;
        if (doc.IniVersion == 0 && encName.StartsWith("Shift_JIS", StringComparison.OrdinalIgnoreCase))
        {
            preferUtf8Escapes = false;
        }

        string effectiveMaster = string.IsNullOrEmpty(masterPassword)
            ? DefaultMasterPassword
            : masterPassword;

        // P1 (v1.1.14): INI ヘッダーの EncryptAllDetector (0C 暗号化 "0" / "1") 等を先に照合し、
        // 正しいマスターパスワード確認時は公式 FFFTP の終端後乱数バイトを含む 0C 復号を確実に許可する。
        HeaderMasterPasswordStatus headerMasterStatus = VerifyFileMasterPasswordIfPresent(doc, effectiveMaster, preferUtf8Escapes);

        var bookmarks = new List<FtpBookmark>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groupStack = new List<string>();
        var undecryptedNames = new List<string>();

        int groupSkipped = 0;
        int emptySkipped = 0;
        int decryptedCount = 0;
        int undecryptedCount = 0;

        foreach (var (_, kv) in doc.HostSections)
        {
            var (isGroup, depth) = ParseHierarchyLevel(kv);

            string hostName = UnescapeFfftpIniValue(GetFirstVal(kv, "HostName", "Name"), isWindowsPath: false, preferUtf8: preferUtf8Escapes).Trim();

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

            // P2 (v1.1.14): 共通ホスト設定 ([FFFTP\Options\DefaultHost]) から HostAdrs を継承
            string rawHostAdrs = GetFirstVal(kv, "HostAdrs", "HostAddress", "Host");
            if (string.IsNullOrWhiteSpace(rawHostAdrs))
            {
                rawHostAdrs = GetFirstVal(doc.DefaultHost, "HostAdrs", "HostAddress", "Host");
            }
            string hostAdrs = UnescapeFfftpIniValue(rawHostAdrs, isWindowsPath: false, preferUtf8: preferUtf8Escapes).Trim();

            if (string.IsNullOrWhiteSpace(hostAdrs))
            {
                emptySkipped++;
                continue;
            }

            // 現在の深さに合わせてグループスタックを整形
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

            // 同一INI内で同名ホストが重複する場合に上書き欠損を防ぐため連番付与
            string uniqueName = candidateName;
            int suffix = 2;
            while (!usedNames.Add(uniqueName))
            {
                uniqueName = $"{candidateName} ({suffix++})";
            }

            // P1 (v1.1.15): 匿名設定を先に判定し、匿名ホストへ共通ホストの認証情報（特に Password）が渡る経路を完全遮断する
            bool isAnonymous = IsAnonymousHost(kv, doc.DefaultHost, preferUtf8Escapes);

            string rawUser = GetFirstVal(kv, "UserName", "User");
            if (string.IsNullOrEmpty(rawUser) && !isAnonymous)
            {
                rawUser = GetFirstVal(doc.DefaultHost, "UserName", "User");
            }
            string user = UnescapeFfftpIniValue(rawUser, isWindowsPath: false, preferUtf8: preferUtf8Escapes).Trim();
            if (isAnonymous && string.IsNullOrEmpty(user))
            {
                user = "anonymous";
            }

            string rawPassVal = GetFirstVal(kv, "Password", "PassWord", "Pass");
            if (string.IsNullOrEmpty(rawPassVal) && !isAnonymous)
            {
                rawPassVal = GetFirstVal(doc.DefaultHost, "Password", "PassWord", "Pass");
            }
            string rawPass = UnescapeFfftpIniValue(rawPassVal, isWindowsPath: false, preferUtf8: preferUtf8Escapes);
            string plainPassword = "";

            if (!string.IsNullOrEmpty(rawPass))
            {
                bool is0CEncrypted = rawPass.Trim().StartsWith("0C", StringComparison.OrdinalIgnoreCase) &&
                                     IsEncryptedPasswordFormat(rawPass);
                if (headerMasterStatus == HeaderMasterPasswordStatus.Mismatch && is0CEncrypted)
                {
                    undecryptedCount++;
                    undecryptedNames.Add(uniqueName);
                }
                else if (TryDecryptPassword(
                    rawPass,
                    effectiveMaster,
                    out string decoded,
                    preferUtf8Escapes,
                    trustOfficialKeyRandomTail: headerMasterStatus == HeaderMasterPasswordStatus.VerifiedOfficial))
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

            int defaultPort = Math.Clamp(ParseIntFlexible(GetVal(doc.DefaultHost, "Port"), 21), 1, 65535);
            int port = Math.Clamp(ParseIntFlexible(GetVal(kv, "Port"), defaultPort), 1, 65535);

            string rawLocalDir = GetFirstVal(kv, "LocalDir", "LocalInitDir");
            if (string.IsNullOrWhiteSpace(rawLocalDir)) rawLocalDir = GetFirstVal(doc.DefaultHost, "LocalDir", "LocalInitDir");
            string localDir = UnescapeFfftpIniValue(rawLocalDir, isWindowsPath: true, preferUtf8: preferUtf8Escapes).Trim();

            string rawRemoteDir = GetFirstVal(kv, "RemoteDir", "RemoteInitDir");
            if (string.IsNullOrWhiteSpace(rawRemoteDir)) rawRemoteDir = GetFirstVal(doc.DefaultHost, "RemoteDir", "RemoteInitDir");
            string remoteDir = UnescapeFfftpIniValue(rawRemoteDir, isWindowsPath: false, preferUtf8: preferUtf8Escapes).Trim();
            if (string.IsNullOrWhiteSpace(remoteDir)) remoteDir = "/";

            EncryptionOption encryption = ResolveEncryption(kv, doc.DefaultHost, port);

            bool allowInvalidCert = ParseBoolFlexible(GetVal(kv, "FTPDX_AllowInvalidCert"), false);
            bool enableFilter = ParseBoolFlexible(GetVal(kv, "FTPDX_EnableFolderFilter"), false);
            string filterFolder = kv.TryGetValue("FTPDX_FilterFolder", out string? ff) ? ff.Trim() : "";
            int workers = Math.Clamp(ParseIntFlexible(GetVal(kv, "FTPDX_Workers"), 5), 1, 16);
            bool? enableUploadBackup = kv.TryGetValue("FTPDX_EnableUploadBackup", out string? eub) && !string.IsNullOrWhiteSpace(eub)
                ? ParseBoolFlexible(eub, false)
                : null;
            string uploadBackupDir = kv.TryGetValue("FTPDX_UploadBackupDir", out string? ubd) ? ubd.Trim() : "";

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
                UploadBackupDir = uploadBackupDir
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
        if (includePasswords && string.IsNullOrEmpty(masterPassword) && !allowDefaultWeakMasterPassword)
        {
            throw new InvalidOperationException(
                "パスワードを含めて INI 出力する場合は、任意のマスターパスワードを設定するか、明示的に FFFTP 既定鍵互換モードを選択してください。");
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

        string effectiveMaster = string.IsNullOrEmpty(masterPassword)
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
        // P2-01 (v1.1.15): FFFTP v5.8 公式はルートセクション [FFFTP] 直下の EncryptAllDetector (0C 暗号化 "0") を読み込む
        string encryptedDetector = EncryptPasswordAes0C("0", effectiveMaster);

        sb.AppendLine("[FFFTP]");
        sb.AppendLine("Version=5800");
        sb.AppendLine($"EncryptAllDetector={encryptedDetector}");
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
            bool isAnonExport = string.Equals((b.User ?? "").Trim(), "anonymous", StringComparison.OrdinalIgnoreCase);
            sb.AppendLine($"[FFFTP\\Options\\Host{i}]");
            sb.AppendLine("Set=0");
            sb.AppendLine($"HostName={EscapeFfftpIniValue(string.IsNullOrWhiteSpace(b.Name) ? b.Host : b.Name)}");
            sb.AppendLine($"HostAdrs={EscapeFfftpIniValue(b.Host)}");
            sb.AppendLine($"UserName={EscapeFfftpIniValue(b.User)}");
            sb.AppendLine($"Anonymous={(isAnonExport ? 1 : 0)}");

            if (includePasswords)
            {
                string plain = b.Password;
                string encPass = string.IsNullOrEmpty(plain)
                    ? ""
                    : EncryptPasswordAes0C(plain, effectiveMaster);
                sb.AppendLine($"Password={encPass}");
            }
            else
            {
                sb.AppendLine("Password=");
            }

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
            sb.AppendLine($"FTPDX_Workers={Math.Clamp(b.Workers, 1, 16)}");
            if (b.EnableUploadBackup.HasValue)
            {
                sb.AppendLine($"FTPDX_EnableUploadBackup={(b.EnableUploadBackup.Value ? 1 : 0)}");
            }
            if (!string.IsNullOrWhiteSpace(b.UploadBackupDir))
            {
                sb.AppendLine($"FTPDX_UploadBackupDir={SanitizeIniValue(b.UploadBackupDir)}");
            }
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
        if (val.Length >= 3 && char.IsAsciiLetter(val[0]) && val[1] == ':' && val[2] == '\\')
        {
            bool escapedDriveSep =
                (val.Length >= 4 && val[3] == '\\') ||
                (val.Length >= 5 && val[3] == '5' && (val[4] == 'C' || val[4] == 'c'));
            if (!escapedDriveSep) return false;
        }

        if (val.StartsWith("\\\\", StringComparison.Ordinal) && !val.StartsWith("\\\\\\\\", StringComparison.Ordinal))
        {
            return false;
        }

        bool foundAnyEscape = false;
        int i = 0;
        while (i < val.Length)
        {
            if (val[i] != '\\') { i++; continue; }
            if (i + 1 >= val.Length) return false;

            char next = val[i + 1];
            if (next == '\\')
            {
                foundAnyEscape = true;
                i += 2;
                continue;
            }
            if (next == 'u' && i + 5 < val.Length && TryParseHexUInt(val, i + 2, 4, out _))
            {
                foundAnyEscape = true;
                i += 6;
                continue;
            }
            if (next == 'U' && i + 9 < val.Length && TryParseHexUInt(val, i + 2, 8, out _))
            {
                foundAnyEscape = true;
                i += 10;
                continue;
            }
            if ((next == 'x' || next == 'X') && i + 3 < val.Length && TryParseHexUInt(val, i + 2, 2, out _))
            {
                foundAnyEscape = true;
                i += 4;
                continue;
            }
            if (i + 2 < val.Length && TryParseHexUInt(val, i + 1, 2, out uint hexByte))
            {
                // 生の未エスケープパス (例: C:\01data) の誤解釈を防ぐため、制御文字 (0x00..0x1F) の単独 \HH は却下
                if (hexByte < 0x20) return false;
                foundAnyEscape = true;
                i += 3;
                continue;
            }

            // 通常の Windows パス (C:\Users\new\test など) は非エスケープの単独 '\' を含むため false
            return false;
        }
        return foundAnyEscape;
    }

    /// <summary>
    /// P2 (v1.1.14): FFFTP v5.8 の INI 読込規則に合わせてバックスラッシュを `\\` へエスケープする。
    /// これにより `C:\01_data\2026` のような数字・16進文字始まりのフォルダを含むパスが
    /// FFFTP 側で `\01` / `\20` バイトエスケープとして誤解釈・破損するのを防止する。
    /// </summary>
    internal static string EscapeFfftpIniValue(string val)
    {
        string sanitized = SanitizeIniValue(val);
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
        public Dictionary<string, string> DefaultHost { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(int Index, Dictionary<string, string> Values)> HostSections { get; } = new();
        public int IniVersion { get; set; }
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
                    current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    doc.HostSections.Add((idx, current));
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
                else if (sectionName.Equals("FFFTP\\Options\\DefaultHost", StringComparison.OrdinalIgnoreCase) ||
                         sectionName.Equals("Options\\DefaultHost", StringComparison.OrdinalIgnoreCase) ||
                         sectionName.Equals("DefaultHost", StringComparison.OrdinalIgnoreCase))
                {
                    current = doc.DefaultHost;
                }
                else
                {
                    current = null;
                }
                continue;
            }

            if (current == null) continue;

            int eq = line.IndexOf('=');
            if (eq <= 0) continue;

            string key = UnquoteIniValue(line[..eq].Trim());
            string val = UnquoteIniValue(line[(eq + 1)..].Trim());
            current[key] = val;
        }

        doc.HostSections.Sort((a, b) => a.Index.CompareTo(b.Index));

        int optVer = ParseIntFlexible(GetVal(doc.OptionsSection, "Version"), 0);
        int rootVer = ParseIntFlexible(GetVal(doc.RootSection, "Version"), 0);
        doc.IniVersion = optVer > 0 ? optVer : rootVer;

        return doc;
    }

    /// <summary>
    /// P2-02 (v1.1.13): 公式 FFFTP の `Set` キー（グループビット 0x8000 / 深さマスク 0x7FFF）と、
    /// 旧出力の `Level` キー（グループビット 0x80 または 0x8000）を形式ごとに正確に判定する。
    /// </summary>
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
    /// P1 (v1.1.15): ホストが匿名 FTP 接続かを個別設定優先・共通ホスト設定 (DefaultHost) 継承で判定する。
    /// </summary>
    private static bool IsAnonymousHost(
        Dictionary<string, string> kv,
        Dictionary<string, string> defaultHost,
        bool preferUtf8)
    {
        if (kv.TryGetValue("Anonymous", out string? hostAnon) && !string.IsNullOrWhiteSpace(hostAnon))
        {
            return ParseBoolFlexible(hostAnon, false);
        }

        string rawHostUser = GetFirstVal(kv, "UserName", "User");
        if (!string.IsNullOrWhiteSpace(rawHostUser))
        {
            string u = UnescapeFfftpIniValue(rawHostUser, isWindowsPath: false, preferUtf8: preferUtf8).Trim();
            if (u.Equals("anonymous", StringComparison.OrdinalIgnoreCase) ||
                u.Equals("ftp", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        if (defaultHost.TryGetValue("Anonymous", out string? defAnon) && !string.IsNullOrWhiteSpace(defAnon))
        {
            if (ParseBoolFlexible(defAnon, false)) return true;
        }

        string rawDefUser = GetFirstVal(defaultHost, "UserName", "User");
        if (!string.IsNullOrWhiteSpace(rawDefUser))
        {
            string du = UnescapeFfftpIniValue(rawDefUser, isWindowsPath: false, preferUtf8: preferUtf8).Trim();
            if (du.Equals("anonymous", StringComparison.OrdinalIgnoreCase) ||
                du.Equals("ftp", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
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
    /// P1 (v1.1.14): [FFFTP\Options] / [FFFTP] の EncryptAllDetector（FFFTP 公式は通常時 "0"、全暗号化時 "1" を
    /// 0C 暗号化＋終端後乱数バイト付きで保存）等の確認値を公式鍵で事前照合する。
    /// </summary>
    private static HeaderMasterPasswordStatus VerifyFileMasterPasswordIfPresent(
        ParsedIniDocument doc,
        string effectiveMaster,
        bool preferUtf8)
    {
        bool sawVerifier = false;
        // P2-01/P2-02 (v1.1.15): ルートセクション [FFFTP] を最優先とし、EncryptAllDetector および CredentialCheck 系も検査する
        string[] verifierKeys = { "EncryptAllDetector", "CredentialCheck", "CredentialCheck2", "CredentialCheck3", "MasterPassword", "PasswordValidation", "PasswordCheck", "Password", "PassWord" };
        foreach (var section in new[] { doc.RootSection, doc.OptionsSection })
        {
            foreach (string key in verifierKeys)
            {
                if (!section.TryGetValue(key, out string? rawVal) || string.IsNullOrWhiteSpace(rawVal))
                    continue;
                string trimmed = rawVal.Trim();
                if (!trimmed.StartsWith("0C", StringComparison.OrdinalIgnoreCase) || !IsEncryptedPasswordFormat(trimmed))
                    continue;

                sawVerifier = true;
                if (key.Equals("EncryptAllDetector", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryVerifyOfficialEncryptAllDetector(trimmed, effectiveMaster, out _))
                    {
                        return HeaderMasterPasswordStatus.Mismatch;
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

    private static string SanitizeIniValue(string val)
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
    /// FFFTP v1.98b〜v5.8 公式 0C 形式の 32 バイト AES-256 鍵を導出する。
    /// hash_key = SHA1(masterPassword + "> g^r=@N7=//z<[`:" ) || SHA1(masterPassword + " VG77dO1#EyC]$|C@")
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
        => TryDecryptPassword(rawValue, masterPassword, out plainPassword, preferUtf8: true, trustOfficialKeyRandomTail: false);

    internal static bool TryDecryptPassword(
        string rawValue,
        string masterPassword,
        out string plainPassword,
        bool preferUtf8,
        bool trustOfficialKeyRandomTail = false)
    {
        plainPassword = "";
        if (string.IsNullOrEmpty(rawValue)) return true;

        string s = rawValue.Trim();

        if (!IsEncryptedPasswordFormat(s))
        {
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
                if (TryDecryptAes0CRaw(key, iv, cipher, preferUtf8, allowRandomTailAfterNul: true, minBytesBeforeRandomTail: 0, out plainPassword))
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
            if (TryDecryptAes0CPkcs7(key, iv, cipher, preferUtf8, out plainPassword))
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
        out string plainPassword)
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

            return TryValidateDecryptedText(payload, requireAsciiOnly: false, out plainPassword, preferUtf8, strictUnicodeCategory: true);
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
        out string plainPassword)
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
            return TryValidateDecryptedText(trimmed, requireAsciiOnly: false, out plainPassword, preferUtf8, strictUnicodeCategory: true);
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

    private static bool IsPlausiblePasswordString(string s, bool requireAsciiOnly, bool strictUnicodeCategory = true)
    {
        foreach (Rune r in s.EnumerateRunes())
        {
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
