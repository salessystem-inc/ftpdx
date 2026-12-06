using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FTPDX;

public enum EncryptionOption
{
    Auto = 0,
    PlainFtp = 1,
    ExplicitFtps = 2,
    ImplicitFtps = 3
}

public class FtpBookmark
{
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 21;
    public string User { get; set; } = "";
    public string EncryptedPassword { get; set; } = "";
    public EncryptionOption Encryption { get; set; } = EncryptionOption.Auto;
    public bool AllowInvalidCert { get; set; } = true;
    public bool EnableFolderFilter { get; set; } = false;
    public string FilterFolder { get; set; } = "";
    public int Workers { get; set; } = 5;
    public string LocalDir { get; set; } = "";
    public string InitialRemoteDir { get; set; } = "/";
    public bool? EnableUploadBackup { get; set; } = null;
    public string UploadBackupDir { get; set; } = "";

    [JsonIgnore]
    public string Password
    {
        get => BookmarkManager.Unprotect(EncryptedPassword);
        set => EncryptedPassword = BookmarkManager.Protect(value);
    }

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? (Host ?? "") : Name;
}

public static class BookmarkManager
{
    // 後方互換維持のため、バージョンアップ時もエントロピー値は変更しないこと
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("FTPDX.Bookmark.v0.1.0");

    public static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FTPDX",
        "bookmarks.json");

    public static readonly string BackupFilePath = FilePath + ".bak";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static List<FtpBookmark> Load()
    {
        if (TryLoadFile(FilePath, out var primary))
        {
            return primary;
        }

        // メインファイルが破損していた場合は原本を退避し、ロールバック用 .bak から復旧を試みる
        if (File.Exists(FilePath))
        {
            try
            {
                string corruptPath = $"{FilePath}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
                File.Copy(FilePath, corruptPath, overwrite: true);
            }
            catch { }
        }

        if (TryLoadFile(BackupFilePath, out var backup))
        {
            return backup;
        }

        return new List<FtpBookmark>();
    }

    private static bool TryLoadFile(string path, out List<FtpBookmark> result)
    {
        result = new List<FtpBookmark>();
        try
        {
            if (!File.Exists(path)) return false;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string json = sr.ReadToEnd();
            if (string.IsNullOrWhiteSpace(json)) return false;
            var parsed = JsonSerializer.Deserialize<List<FtpBookmark>>(json);
            if (parsed == null) return false;
            var cleaned = new List<FtpBookmark>(parsed.Count);
            foreach (var b in parsed)
            {
                if (b == null) continue;
                b.Name ??= "";
                b.Host ??= "";
                b.User ??= "";
                b.EncryptedPassword ??= "";
                b.FilterFolder ??= "";
                b.LocalDir ??= "";
                b.InitialRemoteDir = string.IsNullOrWhiteSpace(b.InitialRemoteDir) ? "/" : b.InitialRemoteDir;
                cleaned.Add(b);
            }
            result = cleaned;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void Save(List<FtpBookmark> bookmarks)
    {
        string? dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // 既存ファイルがある場合は上書き前に .bak へ退避して消失を防止
        if (File.Exists(FilePath))
        {
            try
            {
                var fi = new FileInfo(FilePath);
                if (fi.Length > 2)
                {
                    File.Copy(FilePath, BackupFilePath, overwrite: true);
                }
            }
            catch { }
        }

        string json = JsonSerializer.Serialize(bookmarks, JsonOptions);
        string tmpPath = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmpPath, json, Encoding.UTF8);
            File.Move(tmpPath, FilePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    public static string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        byte[] data = Encoding.UTF8.GetBytes(plainText);
        byte[] encrypted = ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(encrypted);
    }

    public static string Unprotect(string encryptedBase64)
    {
        if (string.IsNullOrEmpty(encryptedBase64)) return "";
        try
        {
            byte[] encrypted = Convert.FromBase64String(encryptedBase64);
            byte[] decrypted = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(decrypted);
        }
        catch
        {
            // 別PC・別Windowsユーザー環境へJSONが持ち出された場合は安全に空文字を返す
            return "";
        }
    }

    /// <summary>
    /// ブックマーク一覧を前方一致で高速絞り込みする。
    /// 優先度: (1) 表示名の前方一致 -> (2) FFFTPグループ配下ホスト名の前方一致 -> (3) ホストアドレスの前方一致
    /// </summary>
    public static List<FtpBookmark> FilterByPrefix(IEnumerable<FtpBookmark> bookmarks, string? prefix)
    {
        var all = bookmarks as IList<FtpBookmark> ?? bookmarks.ToList();
        string q = (prefix ?? "").Trim();
        if (q.Length == 0) return new List<FtpBookmark>(all);

        var tier1 = new List<FtpBookmark>();
        var tier2 = new List<FtpBookmark>();
        var tier3 = new List<FtpBookmark>();

        foreach (var b in all)
        {
            string display = b.ToString();
            if (display.StartsWith(q, StringComparison.OrdinalIgnoreCase))
            {
                tier1.Add(b);
                continue;
            }

            // FFFTPグループ付き名称（例: "顧客A / 本番サーバー"）の各セグメント先頭も前方一致対象
            int sepIdx = display.IndexOf(" / ", StringComparison.Ordinal);
            if (sepIdx >= 0)
            {
                bool segmentMatched = false;
                var parts = display.Split(new[] { " / " }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 1; i < parts.Length; i++)
                {
                    if (parts[i].TrimStart().StartsWith(q, StringComparison.OrdinalIgnoreCase))
                    {
                        segmentMatched = true;
                        break;
                    }
                }
                if (segmentMatched)
                {
                    tier2.Add(b);
                    continue;
                }
            }

            if (!string.IsNullOrEmpty(b.Host) && b.Host.StartsWith(q, StringComparison.OrdinalIgnoreCase))
            {
                tier3.Add(b);
            }
        }

        var result = new List<FtpBookmark>(tier1.Count + tier2.Count + tier3.Count);
        result.AddRange(tier1);
        result.AddRange(tier2);
        result.AddRange(tier3);
        return result;
    }
}
