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
    public bool EnableFolderFilter { get; set; } = true;
    public string FilterFolder { get; set; } = "data";
    public int Workers { get; set; } = 5;
    public string LocalDir { get; set; } = "";
    public string InitialRemoteDir { get; set; } = "/";

    [JsonIgnore]
    public string Password
    {
        get => BookmarkManager.Unprotect(EncryptedPassword);
        set => EncryptedPassword = BookmarkManager.Protect(value);
    }

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Host : Name;
}

public static class BookmarkManager
{
    // 後方互換維持のため、バージョンアップ時もエントロピー値は変更しないこと
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("FTPDX.Bookmark.v0.1.0");

    public static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FTPDX",
        "bookmarks.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static List<FtpBookmark> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new List<FtpBookmark>();
            string json = File.ReadAllText(FilePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<FtpBookmark>>(json) ?? new List<FtpBookmark>();
        }
        catch
        {
            return new List<FtpBookmark>();
        }
    }

    public static void Save(List<FtpBookmark> bookmarks)
    {
        string? dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(bookmarks, JsonOptions);
        string tmpPath = FilePath + ".tmp";
        File.WriteAllText(tmpPath, json, Encoding.UTF8);
        File.Move(tmpPath, FilePath, overwrite: true);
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
