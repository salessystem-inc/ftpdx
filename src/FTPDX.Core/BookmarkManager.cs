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
    // v1.2.0: FTP 系ブックマークでユーザーが明示的に特定方式（FTPS/平文等）へ固定保存した場合のみ true。
    // FFFTP INI 移行や既定保存 (false) では UI 選択時に常に「自動 (推奨)」を優先し、非対応サーバーへの誤固定による接続失敗を防ぐ。
    public bool LockFtpEncryption { get; set; } = false;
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
    // v2.3.29 (P1-01): ポート番号・WebDAV ベースパス("/")・S3 HTTP/HTTPS(false) が利用者により明示設定されたか保持（旧版 null は後方互換）
    public bool? PortExplicitlyConfigured { get; set; } = null;
    public bool? WebDavBasePathExplicitlyConfigured { get; set; } = null;
    public bool? S3UseHttpExplicitlyConfigured { get; set; } = null;

    public ServerEnvironmentKind Environment { get; set; } = ServerEnvironmentKind.Unset;
    public string AccentColorHex { get; set; } = "";
    public ServerProtectionLevel ProtectionLevel { get; set; } = ServerProtectionLevel.Normal;
    public bool RequireUploadBackupOnOverwrite { get; set; } = false;
    // v2.6.0 (§10): ブックマーク単位のアップロード転送方式（既定: StandardSafe、DirectOverwriteFast は明示選択時のみ）
    public UploadTransferMode UploadTransferMode { get; set; } = UploadTransferMode.StandardSafe;
    public bool EnableSyncBrowsing { get; set; } = false;
    public WorkspaceBoundaryMode LocalWorkspaceMode { get; set; } = WorkspaceBoundaryMode.Unrestricted;
    public List<string> AllowedLocalWorkspaceDirs { get; set; } = new();
    public WorkspaceBoundaryMode RemoteWorkspaceMode { get; set; } = WorkspaceBoundaryMode.Unrestricted;
    // P2-02 (v1.3.3): 接続開始フォルダ (InitialRemoteDir) とは独立した保護専用リモート起点フォルダ（空欄=未設定、"/"=明示的ルート許可）
    public string RemoteWorkspaceRoot { get; set; } = "";
    // P2-03 (v1.3.3): 差分比較時のファイル名大文字・小文字比較ルール（既定: Auto）
    public FilenameCaseSensitivityMode FilenameCaseSensitivity { get; set; } = FilenameCaseSensitivityMode.Auto;
    // P2-02 (v1.4.0): 移行済み・明示設定済みの保護範囲を初期フォルダ変更から完全独立させるフラグ
    public bool WorkspaceRootsExplicitlyConfigured { get; set; } = false;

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
                b.Workers = TransferConcurrencyPolicy.ClampWorkersForProtocol(b.Workers, b.Encryption);
                b.InitialRemoteDir = string.IsNullOrWhiteSpace(b.InitialRemoteDir) ? "/" : b.InitialRemoteDir;
                if (!Enum.IsDefined(typeof(ServerEnvironmentKind), b.Environment)) b.Environment = ServerEnvironmentKind.Unset;
                if (!Enum.IsDefined(typeof(ServerProtectionLevel), b.ProtectionLevel)) b.ProtectionLevel = ServerProtectionLevel.Normal;
                if (!Enum.IsDefined(typeof(WorkspaceBoundaryMode), b.LocalWorkspaceMode)) b.LocalWorkspaceMode = WorkspaceBoundaryMode.Unrestricted;
                if (!Enum.IsDefined(typeof(WorkspaceBoundaryMode), b.RemoteWorkspaceMode)) b.RemoteWorkspaceMode = WorkspaceBoundaryMode.Unrestricted;
                b.RemoteWorkspaceRoot = string.IsNullOrWhiteSpace(b.RemoteWorkspaceRoot) ? "" : FtpTransferEngine.NormalizeRemotePath(b.RemoteWorkspaceRoot.Trim());
                if (!Enum.IsDefined(typeof(FilenameCaseSensitivityMode), b.FilenameCaseSensitivity)) b.FilenameCaseSensitivity = FilenameCaseSensitivityMode.Auto;
                if (b.AccentColorHex == null || (b.AccentColorHex.Length > 0 && !ServerProtectionHelper.IsValidHexColor(b.AccentColorHex))) b.AccentColorHex = "";
                b.AllowedLocalWorkspaceDirs = (b.AllowedLocalWorkspaceDirs ?? new List<string>())
                    .Where(d => !string.IsNullOrWhiteSpace(d))
                    .Select(d => d.Trim())
                    .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                    .ToList();
                if (!b.WorkspaceRootsExplicitlyConfigured)
                {
                    if (b.LocalWorkspaceMode != WorkspaceBoundaryMode.Unrestricted && !string.IsNullOrWhiteSpace(b.LocalDir))
                    {
                        string legacyLocal = b.LocalDir.Trim();
                        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                        if (!b.AllowedLocalWorkspaceDirs.Any(d => string.Equals(d, legacyLocal, cmp)))
                            b.AllowedLocalWorkspaceDirs.Insert(0, legacyLocal);
                    }
                    if (b.RemoteWorkspaceMode != WorkspaceBoundaryMode.Unrestricted && string.IsNullOrWhiteSpace(b.RemoteWorkspaceRoot))
                    {
                        string normInit = FtpTransferEngine.NormalizeRemotePath(b.InitialRemoteDir);
                        if (normInit != "/") b.RemoteWorkspaceRoot = normInit;
                    }
                    b.WorkspaceRootsExplicitlyConfigured = true;
                }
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
    /// P1-01 (v1.1.13): 2つのブックマークが同一の接続先（ホスト・ポート・ユーザー・接続方式・証明書検証設定等）か厳密照合する。
    /// </summary>
    internal static bool HasSameConnectionIdentity(FtpBookmark a, FtpBookmark b)
    {
        if (!string.Equals((a.Host ?? "").Trim(), (b.Host ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        if (a.Port != b.Port)
            return false;
        if (!string.Equals(a.User ?? "", b.User ?? "", StringComparison.Ordinal))
            return false;
        if (a.Encryption != b.Encryption)
            return false;
        if (a.AllowInvalidCert != b.AllowInvalidCert)
            return false;
        if (!string.Equals((a.SftpPrivateKeyPath ?? "").Trim(), (b.SftpPrivateKeyPath ?? "").Trim(), StringComparison.Ordinal))
            return false;
        if (!string.Equals(WebDavRemoteStorageClient.NormalizeWebDavBasePath(a.WebDavBasePath), WebDavRemoteStorageClient.NormalizeWebDavBasePath(b.WebDavBasePath), StringComparison.Ordinal))
            return false;
        if (!string.Equals((a.S3Bucket ?? "").Trim(), (b.S3Bucket ?? "").Trim(), StringComparison.Ordinal))
            return false;
        if (!string.Equals((a.S3Region ?? "").Trim(), (b.S3Region ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        if (a.S3ForcePathStyle != b.S3ForcePathStyle || a.S3UseHttp != b.S3UseHttp)
            return false;
        return true;
    }

    private static FtpBookmark CloneBookmarkWithOverrides(FtpBookmark src, string newName, string newEncryptedPassword)
        => new()
        {
            Name = newName,
            Host = src.Host,
            Port = src.Port,
            User = src.User,
            EncryptedPassword = newEncryptedPassword,
            Encryption = src.Encryption,
            LockFtpEncryption = src.LockFtpEncryption,
            AllowInvalidCert = src.AllowInvalidCert,
            EnableFolderFilter = src.EnableFolderFilter,
            FilterFolder = src.FilterFolder,
            Workers = src.Workers,
            LocalDir = src.LocalDir,
            InitialRemoteDir = src.InitialRemoteDir,
            EnableUploadBackup = src.EnableUploadBackup,
            UploadBackupDir = src.UploadBackupDir,
            RemoteOldFileArchiveMode = src.RemoteOldFileArchiveMode,
            RemoteArchiveTrashDir = src.RemoteArchiveTrashDir,
            SftpPrivateKeyPath = src.SftpPrivateKeyPath,
            WebDavBasePath = src.WebDavBasePath,
            S3Bucket = src.S3Bucket,
            S3Region = src.S3Region,
            S3ForcePathStyle = src.S3ForcePathStyle,
            S3UseHttp = src.S3UseHttp,
            EncryptedS3SessionToken = src.EncryptedS3SessionToken,
            PortExplicitlyConfigured = src.PortExplicitlyConfigured,
            WebDavBasePathExplicitlyConfigured = src.WebDavBasePathExplicitlyConfigured,
            S3UseHttpExplicitlyConfigured = src.S3UseHttpExplicitlyConfigured,
            Environment = src.Environment,
            AccentColorHex = src.AccentColorHex,
            ProtectionLevel = src.ProtectionLevel,
            RequireUploadBackupOnOverwrite = src.RequireUploadBackupOnOverwrite,
            EnableSyncBrowsing = src.EnableSyncBrowsing,
            LocalWorkspaceMode = src.LocalWorkspaceMode,
            AllowedLocalWorkspaceDirs = src.AllowedLocalWorkspaceDirs != null ? new List<string>(src.AllowedLocalWorkspaceDirs) : new List<string>(),
            RemoteWorkspaceMode = src.RemoteWorkspaceMode,
            RemoteWorkspaceRoot = src.RemoteWorkspaceRoot ?? "",
            FilenameCaseSensitivity = src.FilenameCaseSensitivity,
            WorkspaceRootsExplicitlyConfigured = src.WorkspaceRootsExplicitlyConfigured
        };

    private static string AllocateUniqueImportedName(string baseName, IReadOnlyCollection<FtpBookmark> currentList, HashSet<string> reservedNames)
    {
        string firstCandidate = $"{baseName} (imported)";
        if (!reservedNames.Contains(firstCandidate) &&
            !currentList.Any(b => b.Name.Equals(firstCandidate, StringComparison.OrdinalIgnoreCase)))
        {
            reservedNames.Add(firstCandidate);
            return firstCandidate;
        }
        int n = 2;
        while (true)
        {
            string candidate = $"{baseName} (imported {n++})";
            if (!reservedNames.Contains(candidate) &&
                !currentList.Any(b => b.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            {
                reservedNames.Add(candidate);
                return candidate;
            }
        }
    }

    /// <summary>
    /// P1-01 (v1.1.13): インポート対象のうちパスワード未復号だったホスト名一覧 (undecryptedBookmarkNames) を受け取り、
    /// 同名の既存ブックマークに保存済み暗号化パスワードがある場合は以下のように安全保護する:
    /// ・ホスト・ポート・ユーザー・接続方式・証明書検証条件が完全一致する場合: 既存レコードごとそのまま保持する。
    /// ・接続先が異なる場合: 既存パスワードを絶対に新接続先へ移さず、既存レコードを保護したうえで
    ///   取り込み側は認証情報空欄の別名ブックマーク ("... (imported)") として登録する（結合・全置換の双方で適用）。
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
            var reservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ex in existingList) reservedNames.Add(ex.Name);
            foreach (var inc in incoming) reservedNames.Add(inc.Name);

            List<FtpBookmark> next;
            if (replaceAll)
            {
                next = new List<FtpBookmark>(incoming.Count);
                foreach (var item in incoming)
                {
                    bool isUndecrypted = undecryptedSet != null &&
                                         undecryptedSet.Contains(item.Name) &&
                                         string.IsNullOrEmpty(item.EncryptedPassword);
                    if (isUndecrypted)
                    {
                        var matchedExisting = existingList.FirstOrDefault(
                            b => b.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
                        if (matchedExisting != null && !string.IsNullOrEmpty(matchedExisting.EncryptedPassword))
                        {
                            if (HasSameConnectionIdentity(matchedExisting, item))
                            {
                                if (!next.Any(b => b.Name.Equals(matchedExisting.Name, StringComparison.OrdinalIgnoreCase)))
                                {
                                    next.Add(matchedExisting);
                                }
                                updated++;
                            }
                            else
                            {
                                if (!next.Any(b => b.Name.Equals(matchedExisting.Name, StringComparison.OrdinalIgnoreCase)))
                                {
                                    next.Add(matchedExisting);
                                }
                                string distinctName = AllocateUniqueImportedName(item.Name, next, reservedNames);
                                next.Add(CloneBookmarkWithOverrides(item, distinctName, ""));
                                added++;
                            }
                            continue;
                        }
                    }

                    next.Add(item);
                    added++;
                }
            }
            else
            {
                next = new List<FtpBookmark>(existingList);
                foreach (var item in incoming)
                {
                    int idx = next.FindIndex(b => b.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
                    bool isUndecrypted = undecryptedSet != null &&
                                         undecryptedSet.Contains(item.Name) &&
                                         string.IsNullOrEmpty(item.EncryptedPassword);

                    if (idx >= 0)
                    {
                        var matchedExisting = next[idx];
                        if (isUndecrypted && !string.IsNullOrEmpty(matchedExisting.EncryptedPassword))
                        {
                            if (HasSameConnectionIdentity(matchedExisting, item))
                            {
                                updated++;
                            }
                            else
                            {
                                string distinctName = AllocateUniqueImportedName(item.Name, next, reservedNames);
                                next.Add(CloneBookmarkWithOverrides(item, distinctName, ""));
                                added++;
                            }
                            continue;
                        }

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
    /// <summary>
    /// v1.2.0: ブックマーク選択時に上部「暗号化」ドロップダウンへ適用する実効方式を解決する。
    /// ・FTP 系（Auto / PlainFtp / ExplicitFtps / ImplicitFtps）は、ユーザーが明示固定して保存した
    ///   (LockFtpEncryption == true) 場合を除き常に「自動 (推奨)」(EncryptionOption.Auto) を返す。
    /// ・SFTP / WebDAV / Amazon S3 は別プロトコルのため保存済みのプロトコルをそのまま維持する。
    /// </summary>
    public static EncryptionOption ResolveEffectiveUiEncryption(FtpBookmark? bookmark)
    {
        if (bookmark == null) return EncryptionOption.Auto;
        if (!bookmark.Encryption.IsFtpFamily()) return bookmark.Encryption;
        return bookmark.LockFtpEncryption ? bookmark.Encryption : EncryptionOption.Auto;
    }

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
