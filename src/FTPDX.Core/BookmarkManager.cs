using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace FTPDX;

public enum EncryptionOption
{
    Auto = 0,
    PlainFtp = 1,
    ExplicitFtps = 2,
    ImplicitFtps = 3,
    Sftp = 4,
    WebDavHttps = 5,
    WebDavHttp = 6,
    AmazonS3 = 7
}

public static class EncryptionOptionExtensions
{
    public static bool IsFtpFamily(this EncryptionOption opt)
        => opt is EncryptionOption.Auto or EncryptionOption.PlainFtp or EncryptionOption.ExplicitFtps or EncryptionOption.ImplicitFtps;

    public static bool IsSftp(this EncryptionOption opt) => opt == EncryptionOption.Sftp;

    public static bool IsWebDav(this EncryptionOption opt) => opt is EncryptionOption.WebDavHttps or EncryptionOption.WebDavHttp;

    public static bool IsS3(this EncryptionOption opt) => opt == EncryptionOption.AmazonS3;

    public static int GetDefaultPort(this EncryptionOption opt, bool s3UseHttp = false) => opt switch
    {
        EncryptionOption.ImplicitFtps => 990,
        EncryptionOption.Sftp => 22,
        EncryptionOption.WebDavHttps => 443,
        EncryptionOption.WebDavHttp => 80,
        EncryptionOption.AmazonS3 => s3UseHttp ? 80 : 443,
        _ => 21
    };

    public static bool IsStandardDefaultPort(int port)
        => port is 21 or 990 or 22 or 443 or 80;
}

public class FtpBookmark
{
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 21;
    public string User { get; set; } = "";
    public string EncryptedPassword { get; set; } = "";
    public EncryptionOption Encryption { get; set; } = EncryptionOption.Auto;
    public bool AllowInvalidCert { get; set; } = false;
    public bool EnableFolderFilter { get; set; } = false;
    public string FilterFolder { get; set; } = "";
    public int Workers { get; set; } = 5;
    public string LocalDir { get; set; } = "";
    public string InitialRemoteDir { get; set; } = "/";
    public bool? EnableUploadBackup { get; set; } = null;
    public string UploadBackupDir { get; set; } = "";
    public RemoteOldFileArchiveMode? RemoteOldFileArchiveMode { get; set; } = null;
    public string RemoteArchiveTrashDir { get; set; } = "";

    // v0.9.0: Multi-protocol settings (SFTP / WebDAV / Amazon S3)
    public string SftpPrivateKeyPath { get; set; } = "";
    public string WebDavBasePath { get; set; } = "/";
    public string S3Bucket { get; set; } = "";
    public string S3Region { get; set; } = "ap-northeast-1";
    public bool S3ForcePathStyle { get; set; } = false;
    public bool S3UseHttp { get; set; } = false;
    public string EncryptedS3SessionToken { get; set; } = "";

    [JsonIgnore]
    public string Password
    {
        get => BookmarkManager.Unprotect(EncryptedPassword);
        set => EncryptedPassword = BookmarkManager.Protect(value);
    }

    [JsonIgnore]
    public string S3SessionToken
    {
        get => BookmarkManager.Unprotect(EncryptedS3SessionToken);
        set => EncryptedS3SessionToken = BookmarkManager.Protect(value);
    }

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? (Host ?? "") : Name;
}

public static class BookmarkManager
{
    internal static string? DirectoryOverride { get; set; }

    private static string EffectiveDirectory => string.IsNullOrWhiteSpace(DirectoryOverride)
        ? PlatformServices.AppDataPaths.GetAppDataDirectory()
        : DirectoryOverride!;

    public static string FilePath => Path.Combine(EffectiveDirectory, "bookmarks.json");
    public static string BackupFilePath => FilePath + ".bak";
    private const string CrossProcessMutexName = @"Local\FTPDX.Bookmarks.Lock";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static T ExecuteWithLock<T>(Func<T> action)
    {
        string lockName = string.IsNullOrWhiteSpace(DirectoryOverride)
            ? CrossProcessMutexName
            : $"Local\\FTPDX.Bookmarks.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DirectoryOverride!))).ToLowerInvariant()[..12]}";
        return PlatformServices.CrossProcessLock.ExecuteWithLock(
            lockName,
            EffectiveDirectory,
            TimeSpan.FromSeconds(10),
            "ブックマークの排他ロックを10秒以内に取得できませんでした。別ウィンドウの保存完了後に再試行してください。",
            action);
    }

    public static List<FtpBookmark> Load()
    {
        return ExecuteWithLock(LoadUnlocked);
    }

    private static List<FtpBookmark> LoadUnlocked()
    {
        if (TryLoadFile(FilePath, out var primary))
        {
            return primary;
        }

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
        ExecuteWithLock(() =>
        {
            SaveUnlocked(bookmarks);
            return true;
        });
    }

    /// <summary>
    /// 複数プロセス同時起動時でも別ウィンドウの変更を消さないよう、プロセス間ロック下で再読込・差分マージ保存する。
    /// </summary>
    public static List<FtpBookmark> UpsertAtomic(FtpBookmark updatedItem)
    {
        return ExecuteWithLock(() =>
        {
            var latest = LoadUnlocked();
            int idx = latest.FindIndex(b => b.Name.Equals(updatedItem.Name, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) latest[idx] = updatedItem;
            else latest.Add(updatedItem);
            SaveUnlocked(latest);
            return latest;
        });
    }

    public static List<FtpBookmark> DeleteAtomic(string bookmarkName)
    {
        return ExecuteWithLock(() =>
        {
            var latest = LoadUnlocked();
            latest.RemoveAll(b => b.Name.Equals(bookmarkName, StringComparison.OrdinalIgnoreCase));
            SaveUnlocked(latest);
            return latest;
        });
    }

    /// <summary>
    /// P2-04 (v1.1.12): インポート対象のうちパスワード未復号だったホスト名一覧 (undecryptedBookmarkNames) を受け取り、
    /// 同名の既存ブックマークに保存済み暗号化パスワードがある場合は空欄で上書きせず保護して引き継ぐ。
    /// </summary>
    public static (List<FtpBookmark> Saved, int Added, int Updated) ImportAtomic(
        IReadOnlyList<FtpBookmark> incoming,
        bool replaceAll,
        IReadOnlyCollection<string>? undecryptedBookmarkNames = null)
    {
        var undecryptedSet = undecryptedBookmarkNames != null && undecryptedBookmarkNames.Count > 0
            ? new HashSet<string>(undecryptedBookmarkNames, StringComparer.OrdinalIgnoreCase)
            : null;

        return ExecuteWithLock(() =>
        {
            int added = 0;
            int updated = 0;
            List<FtpBookmark> existingList = LoadUnlocked();

            FtpBookmark PreserveExistingPasswordIfUndecrypted(FtpBookmark candidate)
            {
                if (undecryptedSet == null ||
                    !undecryptedSet.Contains(candidate.Name) ||
                    !string.IsNullOrEmpty(candidate.EncryptedPassword))
                {
                    return candidate;
                }

                var matchedExisting = existingList.FirstOrDefault(
                    b => b.Name.Equals(candidate.Name, StringComparison.OrdinalIgnoreCase));
                if (matchedExisting == null || string.IsNullOrEmpty(matchedExisting.EncryptedPassword))
                {
                    return candidate;
                }

                return new FtpBookmark
                {
                    Name = candidate.Name,
                    Host = candidate.Host,
                    Port = candidate.Port,
                    User = candidate.User,
                    EncryptedPassword = matchedExisting.EncryptedPassword,
                    Encryption = candidate.Encryption,
                    AllowInvalidCert = candidate.AllowInvalidCert,
                    EnableFolderFilter = candidate.EnableFolderFilter,
                    FilterFolder = candidate.FilterFolder,
                    Workers = candidate.Workers,
                    LocalDir = candidate.LocalDir,
                    InitialRemoteDir = candidate.InitialRemoteDir,
                    EnableUploadBackup = candidate.EnableUploadBackup,
                    UploadBackupDir = candidate.UploadBackupDir,
                    RemoteOldFileArchiveMode = candidate.RemoteOldFileArchiveMode,
                    RemoteArchiveTrashDir = candidate.RemoteArchiveTrashDir,
                    SftpPrivateKeyPath = candidate.SftpPrivateKeyPath,
                    WebDavBasePath = candidate.WebDavBasePath,
                    S3Bucket = candidate.S3Bucket,
                    S3Region = candidate.S3Region,
                    S3ForcePathStyle = candidate.S3ForcePathStyle,
                    S3UseHttp = candidate.S3UseHttp,
                    EncryptedS3SessionToken = string.IsNullOrEmpty(candidate.EncryptedS3SessionToken)
                        ? matchedExisting.EncryptedS3SessionToken
                        : candidate.EncryptedS3SessionToken
                };
            }

            List<FtpBookmark> next;
            if (replaceAll)
            {
                next = incoming.Select(PreserveExistingPasswordIfUndecrypted).ToList();
                added = next.Count;
            }
            else
            {
                next = existingList;
                foreach (var rawItem in incoming)
                {
                    var item = PreserveExistingPasswordIfUndecrypted(rawItem);
                    int idx = next.FindIndex(b => b.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0)
                    {
                        next[idx] = item;
                        updated++;
                    }
                    else
                    {
                        next.Add(item);
                        added++;
                    }
                }
            }
            SaveUnlocked(next);
            return (next, added, updated);
        });
    }

    private static void SaveUnlocked(List<FtpBookmark> bookmarks)
    {
        string? dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) PlatformServices.AppDataPaths.EnsureSecureDirectory(dir);

        // 既存ファイルが正常なJSONとして解析できる場合のみ .bak へ退避（破損ファイルで正常な .bak を上書きしない）
        if (File.Exists(FilePath) && TryLoadFile(FilePath, out _))
        {
            try
            {
                File.Copy(FilePath, BackupFilePath, overwrite: true);
            }
            catch { }
        }

        string json = JsonSerializer.Serialize(bookmarks, JsonOptions);
        string tmpPath = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmpPath, json, Encoding.UTF8);
            PlatformServices.AppDataPaths.EnsureSecureFile(tmpPath);
            File.Move(tmpPath, FilePath, overwrite: true);
            PlatformServices.AppDataPaths.EnsureSecureFile(FilePath);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    public static string Protect(string plainText)
        => PlatformServices.SecretProtector.Protect(plainText);

    public static string Unprotect(string encryptedBase64)
        => PlatformServices.SecretProtector.Unprotect(encryptedBase64);

    public static bool TryUnprotect(string encryptedText, out string plainText)
        => PlatformServices.SecretProtector.TryUnprotect(encryptedText, out plainText);

    /// <summary>
    /// P2-01 (v1.1.7): ブックマーク保存時の認証情報暗号化解決。
    /// ・復号失敗した既存ブックマークで空欄のまま再保存する場合は元の暗号文を保護する。
    /// ・復号成功後に認証情報を変更せず再保存する場合は、不要な再暗号化・キーリング再検索を避けて元の暗号文を引き継ぐ。
    /// ・認証情報が変更された場合または別名保存の場合のみ新規暗号化を実行する。
    /// </summary>
    public static string ResolveEncryptedSecretForSave(
        string targetBookmarkName,
        string? loadedBookmarkName,
        string currentPlainInput,
        string loadedPlainValue,
        string loadedEncryptedValue,
        bool loadedDecryptSucceeded,
        Func<string, string>? protectOverride = null)
    {
        bool sameBookmark = !string.IsNullOrWhiteSpace(loadedBookmarkName) &&
                            string.Equals(targetBookmarkName.Trim(), loadedBookmarkName!.Trim(), StringComparison.OrdinalIgnoreCase);

        if (sameBookmark &&
            !loadedDecryptSucceeded &&
            string.IsNullOrEmpty(currentPlainInput) &&
            !string.IsNullOrEmpty(loadedEncryptedValue))
        {
            return loadedEncryptedValue;
        }

        if (sameBookmark &&
            loadedDecryptSucceeded &&
            !string.IsNullOrEmpty(loadedEncryptedValue) &&
            string.Equals(currentPlainInput, loadedPlainValue, StringComparison.Ordinal))
        {
            return loadedEncryptedValue;
        }

        if (string.IsNullOrEmpty(currentPlainInput))
        {
            return "";
        }

        return (protectOverride ?? Protect)(currentPlainInput);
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
