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
    private const string GeneratorVersion = "1.1.12";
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
        var hostSections = ParseHostSections(lines);

        int hosts = 0;
        int groups = 0;
        int encrypted = 0;

        foreach (var (_, kv) in hostSections)
        {
            int level = ParseIntFlexible(GetFirstVal(kv, "Set", "Level"), 0);
            bool isGroup = (level & 0x80) != 0;
            string hostAdrs = GetFirstVal(kv, "HostAdrs", "HostAddress", "Host");

            if (isGroup || string.IsNullOrWhiteSpace(hostAdrs))
            {
                if (isGroup) groups++;
                continue;
            }

            hosts++;
            string rawPass = GetFirstVal(kv, "PassWord", "Password", "Pass");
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
        var hostSections = ParseHostSections(lines);

        string effectiveMaster = string.IsNullOrEmpty(masterPassword)
            ? DefaultMasterPassword
            : masterPassword;

        var bookmarks = new List<FtpBookmark>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groupStack = new List<string>();
        var undecryptedNames = new List<string>();

        int groupSkipped = 0;
        int emptySkipped = 0;
        int decryptedCount = 0;
        int undecryptedCount = 0;

        foreach (var (_, kv) in hostSections)
        {
            int level = ParseIntFlexible(GetFirstVal(kv, "Set", "Level"), 0);
            int depth = level & 0x7F;
            bool isGroup = (level & 0x80) != 0;

            string hostName = UnescapeFfftpIniValue(GetFirstVal(kv, "HostName", "Name"), isWindowsPath: false).Trim();
            string hostAdrs = UnescapeFfftpIniValue(GetFirstVal(kv, "HostAdrs", "HostAddress", "Host"), isWindowsPath: false).Trim();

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

            string user = UnescapeFfftpIniValue(GetFirstVal(kv, "UserName", "User"), isWindowsPath: false).Trim();
            string rawPass = UnescapeFfftpIniValue(GetFirstVal(kv, "Password", "PassWord", "Pass"), isWindowsPath: false);
            string plainPassword = "";

            if (!string.IsNullOrEmpty(rawPass))
            {
                if (TryDecryptPassword(rawPass, effectiveMaster, out string decoded))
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

            int port = Math.Clamp(ParseIntFlexible(GetVal(kv, "Port"), 21), 1, 65535);
            string localDir = UnescapeFfftpIniValue(GetFirstVal(kv, "LocalDir", "LocalInitDir"), isWindowsPath: true).Trim();
            string remoteDir = UnescapeFfftpIniValue(GetFirstVal(kv, "RemoteDir", "RemoteInitDir"), isWindowsPath: false).Trim();
            if (string.IsNullOrWhiteSpace(remoteDir)) remoteDir = "/";

            EncryptionOption encryption = ResolveEncryption(kv, port);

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
            // Password プロパティ経由で Windows DPAPI 暗号化して保持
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
        sb.AppendLine("[FFFTP]");
        sb.AppendLine("Version=5800");
        sb.AppendLine($"Generator=FTPDX {GeneratorVersion}");
        sb.AppendLine();
        sb.AppendLine("[FFFTP\\Options]");
        sb.AppendLine($"SetNum={exportable.Count}");
        sb.AppendLine($"HostCount={exportable.Count}");
        sb.AppendLine();

        for (int i = 0; i < exportable.Count; i++)
        {
            var b = exportable[i];
            sb.AppendLine($"[FFFTP\\Options\\Host{i}]");
            sb.AppendLine("Set=0");
            sb.AppendLine($"HostName={SanitizeIniValue(string.IsNullOrWhiteSpace(b.Name) ? b.Host : b.Name)}");
            sb.AppendLine($"HostAdrs={SanitizeIniValue(b.Host)}");
            sb.AppendLine($"UserName={SanitizeIniValue(b.User)}");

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

            sb.AppendLine($"LocalDir={SanitizeIniValue(b.LocalDir)}");
            sb.AppendLine($"RemoteDir={SanitizeIniValue(string.IsNullOrWhiteSpace(b.InitialRemoteDir) ? "/" : b.InitialRemoteDir)}");
            sb.AppendLine($"Port={Math.Clamp(b.Port, 1, 65535)}");

            // FFFTP 標準の暗号化フラグへ変換して出力
            var (usePlain, useFtpes, useFtpis) = b.Encryption switch
            {
                EncryptionOption.PlainFtp => (1, 0, 0),
                EncryptionOption.ExplicitFtps => (0, 1, 0),
                EncryptionOption.ImplicitFtps => (0, 0, 1),
                _ => (1, 1, 0) // Auto
            };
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
    /// P2-02 (v1.1.12): FFFTP 公式 INI に含まれ得るエスケープ表記（\uHHHH / \UHHHHHHHH / \xHHHH / \xHH / \OOO / \\ / \"）を
    /// 安全に復元する。Windows ローカルパス (C:\Users\...) の通常の単一バックスラッシュは破壊しない。
    /// </summary>
    internal static string UnescapeFfftpIniValue(string val, bool isWindowsPath)
    {
        if (string.IsNullOrEmpty(val) || !val.Contains('\\')) return val;

        // Windows パスで \u/\U/\x エスケープを含まない通常のパス（例: C:\Users\new\test）はそのまま保持。
        // ただし全バックスラッシュが二重化されている場合（例: C:\\Users\\test）は二重バックスラッシュのみ解除する。
        bool decodeSimpleBackslash = !isWindowsPath || LooksLikeFullyDoubledBackslashPath(val);

        var sb = new StringBuilder(val.Length);
        var byteBuf = new List<byte>();

        void FlushByteBuffer()
        {
            if (byteBuf.Count == 0) return;
            byte[] arr = byteBuf.ToArray();
            byteBuf.Clear();
            var strictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
            if (TryDecodeStrict(strictUtf8, arr, out string utf8Str))
            {
                sb.Append(utf8Str);
            }
            else
            {
                sb.Append(Encoding.GetEncoding(932).GetString(arr));
            }
        }

        int i = 0;
        while (i < val.Length)
        {
            if (val[i] != '\\' || i + 1 >= val.Length)
            {
                FlushByteBuffer();
                sb.Append(val[i++]);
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

            // 3) \xHHHH (4桁16進 UTF-16) または \xHH (2桁16進バイト列 -> 連続分を UTF-8 / CP932 復号)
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

            // 4) \OOO (3桁8進バイト列: 非パス項目のみ)
            if (!isWindowsPath && next >= '0' && next <= '3' && i + 3 < val.Length &&
                val[i + 2] >= '0' && val[i + 2] <= '7' && val[i + 3] >= '0' && val[i + 3] <= '7')
            {
                int oct = ((next - '0') << 6) | ((val[i + 2] - '0') << 3) | (val[i + 3] - '0');
                if (oct <= 0xFF)
                {
                    byteBuf.Add((byte)oct);
                    i += 4;
                    continue;
                }
            }

            // 5) 単純エスケープ (\\, \", \t, \r, \n)
            if (decodeSimpleBackslash)
            {
                if (next == '\\')
                {
                    FlushByteBuffer();
                    sb.Append('\\');
                    i += 2;
                    continue;
                }
                if (!isWindowsPath && next == '"')
                {
                    FlushByteBuffer();
                    sb.Append('"');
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

    private static bool LooksLikeFullyDoubledBackslashPath(string val)
    {
        if (!val.Contains("\\\\", StringComparison.Ordinal)) return false;
        int start = val.StartsWith("\\\\\\\\", StringComparison.Ordinal) ? 4 : 0;
        for (int i = start; i < val.Length; i++)
        {
            if (val[i] == '\\')
            {
                if (i + 1 >= val.Length || val[i + 1] != '\\')
                {
                    return false; // 単独バックスラッシュが混在しているため二重化パスではない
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

    private static List<(int Index, Dictionary<string, string> Values)> ParseHostSections(string[] lines)
    {
        var results = new List<(int Index, Dictionary<string, string> Values)>();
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
                    results.Add((idx, current));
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

        results.Sort((a, b) => a.Index.CompareTo(b.Index));
        return results;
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

    private static EncryptionOption ResolveEncryption(Dictionary<string, string> kv, int port)
    {
        string ftpdxEnc = GetVal(kv, "FTPDX_Encryption").Trim();
        if (!string.IsNullOrEmpty(ftpdxEnc))
        {
            if (Enum.TryParse<EncryptionOption>(ftpdxEnc, ignoreCase: true, out var parsed))
                return parsed;
            if (int.TryParse(ftpdxEnc, out int num) && num >= 0 && num <= 3)
                return (EncryptionOption)num;
        }

        bool hasNoEnc = kv.ContainsKey("UseNoEncryption");
        bool hasFtpes = kv.ContainsKey("UseFTPES");
        bool hasFtpis = kv.ContainsKey("UseFTPIS");

        if (!hasNoEnc && !hasFtpes && !hasFtpis)
            return EncryptionOption.Auto;

        // P2-01 (v1.1.12): UseNoEncryption=0（平文FTPを許可しない）設定時は絶対に Auto や PlainFtp へ落とさず、
        // FTPS 専用設定（ImplicitFtps / ExplicitFtps）を厳密に引き継ぐ。
        int useFtpes = ParseIntFlexible(GetVal(kv, "UseFTPES"), 0);
        int useFtpis = ParseIntFlexible(GetVal(kv, "UseFTPIS"), 0);
        // UseNoEncryption が明記されていない場合で FTPS フラグのみ指定されている場合も平文許可へ暗黙拡張しない
        int defaultNoEnc = (useFtpes != 0 || useFtpis != 0) ? 0 : 1;
        int useNoEnc = hasNoEnc ? ParseIntFlexible(GetVal(kv, "UseNoEncryption"), defaultNoEnc) : defaultNoEnc;

        if (useNoEnc == 0)
        {
            if (useFtpis != 0 && useFtpes == 0)
                return EncryptionOption.ImplicitFtps;
            if (useFtpes != 0 && useFtpis == 0)
                return EncryptionOption.ExplicitFtps;
            // UseFTPES=1 かつ UseFTPIS=1（FTPS 両方許可・平文禁止）や UseNoEncryption=0 単独指定時:
            // ポート 990 は Implicit FTPS、それ以外は Explicit FTPS として平文フォールバックを確実に禁止する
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
    /// P1 (v1.1.12): FFFTP v1.98b〜v5.8 公式互換の 0C 形式（公式 16 バイトソルト SHA-1×2＋4バイト反転鍵、
    /// NUL 終端 C 文字列バッファ、AES-256-CBC PKCS#7）でパスワードを暗号化する。
    /// 書式: 0C{32桁HexIV}:{HexCipher}
    /// </summary>
    public static string EncryptPasswordAes0C(string plainText, string masterPassword)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        string keyPass = string.IsNullOrEmpty(masterPassword) ? DefaultMasterPassword : masterPassword;

        byte[] key = DeriveFfftp0CAesKey(Encoding.UTF8.GetBytes(keyPass), reverseFourByteWords: true);
        byte[] iv = RandomNumberGenerator.GetBytes(16);
        byte[] utf8 = Encoding.UTF8.GetBytes(plainText);
        // FFFTP の C/C++ DecodePassword3 と完全相互運用するため終端 NUL (0x00) を付与して暗号化
        byte[] plainWithNul = new byte[utf8.Length + 1];
        Buffer.BlockCopy(utf8, 0, plainWithNul, 0, utf8.Length);
        plainWithNul[utf8.Length] = 0;

        using var aes = Aes.Create();
        aes.KeySize = 256;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key;
        aes.IV = iv;

        using var enc = aes.CreateEncryptor();
        byte[] cipher = enc.TransformFinalBlock(plainWithNul, 0, plainWithNul.Length);

        return $"0C{Convert.ToHexString(iv)}:{Convert.ToHexString(cipher)}";
    }

    /// <summary>
    /// FFFTP の各パスワード形式（0C AES-256-CBC / 0A 従来暗号 / 平文）を自動判別して復号を試みる。
    /// </summary>
    public static bool TryDecryptPassword(string rawValue, string masterPassword, out string plainPassword)
    {
        plainPassword = "";
        if (string.IsNullOrEmpty(rawValue)) return true;

        string s = rawValue.Trim();

        // 暗号化書式に該当しない文字列は平文パスワードとしてそのまま採用
        if (!IsEncryptedPasswordFormat(s))
        {
            plainPassword = s;
            return true;
        }

        // 1. 0C 形式（FFFTP Ver.1.98b〜v5.8 公式 AES-256-CBC ＋ FTPDX 旧 SHA-256 後方互換）
        if (s.StartsWith("0C", StringComparison.OrdinalIgnoreCase))
        {
            return TryDecryptAes0C(s, masterPassword, out plainPassword);
        }

        // 2. 0A 形式（FFFTP 従来形式）
        if (s.StartsWith("0A", StringComparison.OrdinalIgnoreCase))
        {
            return TryDecryptLegacy0A(s, out plainPassword);
        }

        // 3. 0B 形式（旧暗号: 安全のため未復号扱いとし手動入力を案内）
        return false;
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

        byte[] utf8Bytes = Encoding.UTF8.GetBytes(keyPass);
        byte[] cp932Bytes = Encoding.GetEncoding(932).GetBytes(keyPass);
        byte[] utf16Bytes = Encoding.Unicode.GetBytes(keyPass);

        // 1. FFFTP v1.98b〜v5.8 公式鍵（SHA-1×2 ＋ 4バイト単位エンディアン反転）を最優先
        AddUnique(DeriveFfftp0CAesKey(utf8Bytes, reverseFourByteWords: true));
        AddUnique(DeriveFfftp0CAesKey(cp932Bytes, reverseFourByteWords: true));
        AddUnique(DeriveFfftp0CAesKey(utf16Bytes, reverseFourByteWords: true));

        // 2. 非反転 SHA-1 バリアント
        AddUnique(DeriveFfftp0CAesKey(utf8Bytes, reverseFourByteWords: false));

        // 3. FTPDX v0.9〜v1.1.10 でエクスポートされた旧 SHA-256 鍵との後方互換
        AddUnique(SHA256.HashData(utf8Bytes));
        AddUnique(SHA256.HashData(utf16Bytes));
        AddUnique(SHA256.HashData(cp932Bytes));

        // 4. FTPDX v1.1.11 でエクスポートされた旧 17 バイトソルト鍵との後方互換
        AddUnique(DeriveFfftp0CAesKeyWithSalts(utf8Bytes, LegacyV1111Salt1, LegacyV1111Salt2, reverseFourByteWords: true));

        return result;
    }

    private static bool TryDecryptAes0C(string encoded, string masterPassword, out string plainPassword)
    {
        plainPassword = "";
        if (!TrySplit0CIvAndCipher(encoded, out byte[] iv, out byte[] cipher))
            return false;

        string keyPass = string.IsNullOrEmpty(masterPassword) ? DefaultMasterPassword : masterPassword;
        List<byte[]> keyCandidates = Build0CKeyCandidates(keyPass);

        // まず厳密な PKCS#7 パディング（FFFTP 公式 & FTPDX 標準）で全鍵候補を検証
        foreach (byte[] key in keyCandidates)
        {
            if (TryDecryptAes0CWithKeyAndPadding(key, iv, cipher, PaddingMode.PKCS7, out plainPassword))
            {
                return true;
            }
        }

        // フォールバック: Zeros / NUL 終端パディング（一部旧バージョン・カスタム実装向け）
        foreach (byte[] key in keyCandidates)
        {
            if (TryDecryptAes0CWithKeyAndPadding(key, iv, cipher, PaddingMode.None, out plainPassword))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryDecryptAes0CWithKeyAndPadding(
        byte[] key,
        byte[] iv,
        byte[] cipher,
        PaddingMode padding,
        out string plainPassword)
    {
        plainPassword = "";
        try
        {
            using var aes = Aes.Create();
            aes.KeySize = 256;
            aes.Mode = CipherMode.CBC;
            aes.Padding = padding;
            aes.Key = key;
            aes.IV = iv;

            using var dec = aes.CreateDecryptor();
            byte[] decrypted = dec.TransformFinalBlock(cipher, 0, cipher.Length);

            if (padding == PaddingMode.PKCS7)
            {
                // FFFTP は NUL 終端 C 文字列バッファを暗号化するため、先頭の 0x00 より前を取り出す
                // （ただし UTF-16LE パスワードの場合は先に UTF-16LE 終端を確認）
                if (LooksLikeUtf16LeAscii(decrypted))
                {
                    if (TryValidateUtf16LePassword(decrypted, requireAsciiOnly: false, out plainPassword))
                        return true;
                }

                int nulIdx = Array.IndexOf(decrypted, (byte)0);
                if (nulIdx == 0)
                {
                    // 誤鍵による偶然の 0x00 先頭バイト誤採用を防ぐため、空パスワードは全バイト NUL の場合のみ許可
                    for (int i = 0; i < decrypted.Length; i++)
                    {
                        if (decrypted[i] != 0) return false;
                    }
                    plainPassword = "";
                    return true;
                }
                byte[] trimmed = nulIdx > 0 ? decrypted[..nulIdx] : decrypted;
                return TryValidateDecryptedText(trimmed, requireAsciiOnly: false, out plainPassword);
            }
            else
            {
                // PaddingMode.None は誤鍵でも例外が出ないため、必ず先頭 NUL 終端が存在し、
                // かつ終端前が印字可能 ASCII のみである厳格条件に限定する
                int nulIdx = Array.IndexOf(decrypted, (byte)0);
                if (nulIdx <= 0) return false;
                byte[] trimmed = decrypted[..nulIdx];
                return TryValidateDecryptedText(trimmed, requireAsciiOnly: true, out plainPassword);
            }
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
            if (lo == 0 && hi == 0) break;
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

    private static bool TryValidateDecryptedText(byte[] bytes, bool requireAsciiOnly, out string text)
    {
        text = "";
        if (bytes.Length == 0) return true;

        // 1. UTF-8 として厳密検証
        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            string s = strictUtf8.GetString(bytes);
            if (IsPlausiblePasswordString(s, requireAsciiOnly))
            {
                text = s;
                return true;
            }
        }
        catch { }

        // 2. Shift_JIS (CP932) として検証（非 ASCII パスワードを旧 FFFTP で保存した場合）
        if (!requireAsciiOnly)
        {
            try
            {
                Encoding strictCp932 = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                string s = strictCp932.GetString(bytes);
                if (IsPlausiblePasswordString(s, requireAsciiOnly: false))
                {
                    text = s;
                    return true;
                }
            }
            catch { }
        }

        // 3. Unicode 版向けの UTF-16LE として検証
        if (TryValidateUtf16LePassword(bytes, requireAsciiOnly, out text))
        {
            return true;
        }

        return false;
    }

    private static bool IsPlausiblePasswordString(string s, bool requireAsciiOnly)
    {
        foreach (char c in s)
        {
            if (c == '\uFFFD' || char.IsControl(c)) return false;
            if (requireAsciiOnly && (c < 0x20 || c > 0x7E)) return false;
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
