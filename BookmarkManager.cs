using System;
using System.Collections.Generic;
using System.IO;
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
}
