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
    private const string GeneratorVersion = "0.9.7";
    private const long MaxIniFileBytes = 10 * 1024 * 1024; // 10MB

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
            int level = ParseIntFlexible(GetVal(kv, "Level"), 0);
            bool isGroup = (level & 0x80) != 0;
            string hostAdrs = GetFirstVal(kv, "HostAdrs", "HostAddress", "Host");

            if (isGroup || string.IsNullOrWhiteSpace(hostAdrs))
            {
                if (isGroup) groups++;
                continue;
            }

            hosts++;
            string rawPass = GetFirstVal(kv, "PassWord", "Password");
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
            int level = ParseIntFlexible(GetVal(kv, "Level"), 0);
            int depth = level & 0x7F;
            bool isGroup = (level & 0x80) != 0;

            string hostName = GetFirstVal(kv, "HostName", "Name").Trim();
            string hostAdrs = GetFirstVal(kv, "HostAdrs", "HostAddress", "Host").Trim();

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

            string user = GetFirstVal(kv, "UserName", "User").Trim();
            string rawPass = GetFirstVal(kv, "PassWord", "Password");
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
            string localDir = GetFirstVal(kv, "LocalDir", "LocalInitDir").Trim();
            string remoteDir = GetFirstVal(kv, "RemoteDir", "RemoteInitDir").Trim();
            if (string.IsNullOrWhiteSpace(remoteDir)) remoteDir = "/";

            EncryptionOption encryption = ResolveEncryption(kv);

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
    /// P2-07 (v0.9.7): FTPDX のブックマーク一覧のうち FFFTP 互換 INI で正確に表現できる FTP / FTPS 接続のみをエクスポートする。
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
        sb.AppendLine("Version=5000");
        sb.AppendLine($"Generator=FTPDX {GeneratorVersion}");
        sb.AppendLine();
        sb.AppendLine("[FFFTP\\Options]");
        sb.AppendLine($"HostCount={exportable.Count}");
        sb.AppendLine();

        for (int i = 0; i < exportable.Count; i++)
        {
            var b = exportable[i];
            sb.AppendLine($"[FFFTP\\Options\\Host{i}]");
            sb.AppendLine("Level=0");
            sb.AppendLine($"HostName={SanitizeIniValue(string.IsNullOrWhiteSpace(b.Name) ? b.Host : b.Name)}");
            sb.AppendLine($"HostAdrs={SanitizeIniValue(b.Host)}");
            sb.AppendLine($"UserName={SanitizeIniValue(b.User)}");

            if (includePasswords)
            {
                string plain = b.Password;
                string encPass = string.IsNullOrEmpty(plain)
                    ? ""
                    : EncryptPasswordAes0C(plain, effectiveMaster);
                sb.AppendLine($"PassWord={encPass}");
            }
            else
            {
                sb.AppendLine("PassWord=");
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

        string text;
        string encName;

        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
        {
            text = Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
            encName = "UTF-8 (BOM)";
        }
        else if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
        {
            text = Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
            encName = "UTF-16 LE";
        }
        else if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
        {
            text = Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2);
            encName = "UTF-16 BE";
        }
        else
        {
            try
            {
                var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                text = strictUtf8.GetString(raw);
                encName = "UTF-8";
            }
            catch (DecoderFallbackException)
            {
                text = Encoding.GetEncoding(932).GetString(raw);
                encName = "Shift_JIS (CP932)";
            }
        }

        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        return (lines, encName);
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

            string key = line[..eq].Trim();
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

    private static EncryptionOption ResolveEncryption(Dictionary<string, string> kv)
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

        int useNoEnc = ParseIntFlexible(GetVal(kv, "UseNoEncryption"), 1);
        int useFtpes = ParseIntFlexible(GetVal(kv, "UseFTPES"), 0);
        int useFtpis = ParseIntFlexible(GetVal(kv, "UseFTPIS"), 0);

        if (useFtpis != 0 && useFtpes == 0 && useNoEnc == 0)
            return EncryptionOption.ImplicitFtps;
        if (useFtpes != 0 && useNoEnc == 0 && useFtpis == 0)
            return EncryptionOption.ExplicitFtps;
        if (useNoEnc != 0 && useFtpes == 0 && useFtpis == 0)
            return EncryptionOption.PlainFtp;

        return EncryptionOption.Auto;
    }

    // =========================================================================
    // FFFTP パスワード暗号化・復号（0C AES-256-CBC / 0A 従来形式 / 平文対応）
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
            string body = s.Length > 2 && s[2] == ':' ? s[3..] : s[2..];
            int colon = body.IndexOf(':');
            if (colon <= 0 || colon >= body.Length - 1) return false;
            return TryDecodeHexOrBase64(body[..colon].Trim(), out byte[] iv)
                && iv.Length == 16
                && TryDecodeHexOrBase64(body[(colon + 1)..].Trim(), out byte[] cipher)
                && cipher.Length > 0
                && cipher.Length % 16 == 0;
        }

        if (s.StartsWith("0A", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("0B", StringComparison.OrdinalIgnoreCase))
        {
            string body = s.Length > 2 && s[2] == ':' ? s[3..] : s[2..];
            return body.Length >= 4 && TryDecodeHex(body, out _);
        }

        return false;
    }

    /// <summary>
    /// FFFTP 互換の 0C 形式（AES-256-CBC / SHA-256鍵 / 16バイトIV）でパスワードを暗号化する。
    /// 書式: 0C{32桁HexIV}:{HexCipher}
    /// </summary>
    public static string EncryptPasswordAes0C(string plainText, string masterPassword)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        string keyPass = string.IsNullOrEmpty(masterPassword) ? DefaultMasterPassword : masterPassword;

        byte[] key = SHA256.HashData(Encoding.UTF8.GetBytes(keyPass));
        byte[] iv = RandomNumberGenerator.GetBytes(16);
        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);

        using var aes = Aes.Create();
        aes.KeySize = 256;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key;
        aes.IV = iv;

        using var enc = aes.CreateEncryptor();
        byte[] cipher = enc.TransformFinalBlock(plainBytes, 0, plainBytes.Length);

        return $"0C{Convert.ToHexString(iv)}:{Convert.ToHexString(cipher)}";
    }

    /// <summary>
    /// FFFTP の各パスワード形式（0C AES-CBC / 0A 従来暗号 / 平文）を自動判別して復号を試みる。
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

        // 1. 0C 形式（FFFTP Ver.1.98b以降・AES-CBC）
        if (s.StartsWith("0C", StringComparison.OrdinalIgnoreCase))
        {
            return TryDecryptAes0C(s, masterPassword, out plainPassword);
        }

        // 2. 0A 形式（FFFTP 従来形式: 16進バイト列ベースの独自暗号）
        if (s.StartsWith("0A", StringComparison.OrdinalIgnoreCase))
        {
            return TryDecryptLegacy0A(s, out plainPassword);
        }

        // 3. 0B 形式（旧暗号: 安全のため未復号扱いとし手動入力を案内）
        return false;
    }

    private static bool TryDecryptAes0C(string encoded, string masterPassword, out string plainPassword)
    {
        plainPassword = "";
        string body = encoded.Length > 2 && encoded[2] == ':'
            ? encoded[3..]
            : encoded[2..];

        int colon = body.IndexOf(':');
        if (colon <= 0 || colon >= body.Length - 1) return false;

        string ivPart = body[..colon].Trim();
        string cipherPart = body[(colon + 1)..].Trim();

        if (!TryDecodeHexOrBase64(ivPart, out byte[] iv) || iv.Length != 16)
            return false;
        if (!TryDecodeHexOrBase64(cipherPart, out byte[] cipher) || cipher.Length == 0 || cipher.Length % 16 != 0)
            return false;

        string keyPass = string.IsNullOrEmpty(masterPassword) ? DefaultMasterPassword : masterPassword;

        // 鍵導出候補（UTF-8 / UTF-16LE / Shift_JIS）とパディング候補（PKCS7 / Zeros）を順に検証
        byte[][] keyCandidates =
        {
            SHA256.HashData(Encoding.UTF8.GetBytes(keyPass)),
            SHA256.HashData(Encoding.Unicode.GetBytes(keyPass)),
            SHA256.HashData(Encoding.GetEncoding(932).GetBytes(keyPass))
        };

        PaddingMode[] paddingModes = { PaddingMode.PKCS7, PaddingMode.Zeros };

        foreach (var key in keyCandidates)
        {
            foreach (var padding in paddingModes)
            {
                try
                {
                    using var aes = Aes.Create();
                    aes.KeySize = 256;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = padding;
                    aes.Key = key;
                    aes.IV = iv;

                    using var dec = aes.CreateDecryptor();
                    byte[] plainBytes = dec.TransformFinalBlock(cipher, 0, cipher.Length);

                    bool requireAsciiOnly = false;
                    if (padding == PaddingMode.Zeros)
                    {
                        bool hasTrailingZero = plainBytes.Length > 0 && plainBytes[^1] == 0;
                        int end = plainBytes.Length;
                        while (end > 0 && plainBytes[end - 1] == 0) end--;
                        plainBytes = plainBytes[..end];
                        // Zeros パディングで末尾ゼロが無い場合は誤復号防止のため印字可能ASCIIのみ許容
                        if (!hasTrailingZero) requireAsciiOnly = true;
                    }

                    if (TryValidateDecryptedText(plainBytes, requireAsciiOnly, out string candidate))
                    {
                        plainPassword = candidate;
                        return true;
                    }
                }
                catch
                {
                    // 鍵・パディング不一致時は次の候補を試行
                }
            }
        }

        return false;
    }

    /// <summary>
    /// FFFTP 旧形式 (0A + 2桁Hex列) の復号試行
    /// </summary>
    private static bool TryDecryptLegacy0A(string encoded, out string plainPassword)
    {
        plainPassword = "";
        string body = encoded.Length > 2 && encoded[2] == ':'
            ? encoded[3..]
            : encoded[2..];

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

        // 2. Unicode版 FFFTP 向けの UTF-16LE（終端 NUL 含む場合あり）として検証
        if (bytes.Length >= 2 && bytes.Length % 2 == 0)
        {
            try
            {
                var strictUtf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
                string s = strictUtf16.GetString(bytes).TrimEnd('\0');
                if (s.Length > 0 && IsPlausiblePasswordString(s, requireAsciiOnly))
                {
                    text = s;
                    return true;
                }
            }
            catch { }
        }

        return false;
    }

    private static bool IsPlausiblePasswordString(string s, bool requireAsciiOnly)
    {
        foreach (char c in s)
        {
            if (char.IsControl(c)) return false;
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
