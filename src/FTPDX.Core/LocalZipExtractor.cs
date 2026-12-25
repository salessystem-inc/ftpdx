using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FTPDX;

public sealed record LocalZipExtractProgress(
    int ProcessedFiles,
    int TotalFiles,
    long ExtractedBytes,
    long TotalDeclaredBytes,
    string CurrentEntryName);

public sealed record LocalZipExtractResult(
    string DestinationDirectory,
    int ExtractedFileCount,
    int ExtractedDirectoryCount,
    long TotalExtractedBytes);

/// <summary>
/// v2.5.6 (P2-05): 既存フォルダへの ZIP 展開が途中失敗／中断した場合に、
/// 既に反映済みのファイル件数と未処理件数を明示する例外（既存ファイル・フォルダは無条件削除しない）。
/// </summary>
/// <summary>
/// v2.5.8 (P2-04): 既存フォルダへの ZIP 展開がキャンセルされた場合に、
/// 既に反映済みのファイル件数と未処理件数を明示するキャンセル例外（既存フォルダ・既存ファイルは保持）。
/// </summary>
public sealed class LocalZipExtractCanceledException : OperationCanceledException
{
    public int AppliedFileCount { get; }
    public int TotalFileCount { get; }
    public int RemainingFileCount { get; }
    public bool IsExistingDestination { get; }

    public LocalZipExtractCanceledException(int appliedFileCount, int totalFileCount, bool isExistingDestination, OperationCanceledException? innerException = null)
        : base(
            isExistingDestination
                ? $"ZIP 展開を中断しました（反映済み: {appliedFileCount:N0} 件 / 未処理: {Math.Max(0, totalFileCount - appliedFileCount):N0} 件 — 既存のファイルおよびフォルダは保持しました）"
                : "ZIP 展開をキャンセルしました（一時フォルダは安全に清掃済み）",
            innerException,
            innerException?.CancellationToken ?? CancellationToken.None)
    {
        AppliedFileCount = appliedFileCount;
        TotalFileCount = totalFileCount;
        RemainingFileCount = Math.Max(0, totalFileCount - appliedFileCount);
        IsExistingDestination = isExistingDestination;
    }
}

public sealed class LocalZipExtractPartialException : IOException
{
    public int AppliedFileCount { get; }
    public int TotalFileCount { get; }
    public int RemainingFileCount { get; }

    public LocalZipExtractPartialException(int appliedFileCount, int totalFileCount, string message, Exception innerException)
        : base($"{message} (反映済み: {appliedFileCount:N0} 件 / 未処理: {Math.Max(0, totalFileCount - appliedFileCount):N0} 件 — 既存のファイルおよびフォルダは削除せず保持しました)", innerException)
    {
        AppliedFileCount = appliedFileCount;
        TotalFileCount = totalFileCount;
        RemainingFileCount = Math.Max(0, totalFileCount - appliedFileCount);
    }
}

/// <summary>
/// v2.5.0 / v2.5.2 (P1-01 / P2-03 / P2-04):
/// ローカル ZIP ファイルをその場で指定サブフォルダ（既定＝ZIP名と同名）へ安全に展開するユーティリティ。
/// ・親フォルダへ大量ファイルが直接散乱するのを構造的に防止するため、必ず指定サブフォルダ配下へ展開する。
/// ・全エントリの事前検証（エントリ数・展開予定総容量・空きディスク容量・Zip Slip・絶対パス・予約デバイス名・ADS・ZIP内シンボリックリンク）。
/// ・既存パスおよび各子階層・出力先ファイルのシンボリックリンク／Windowsジャンクション／リパースポイント／リンク切れを厳格ブロック。
/// ・新規フォルダ展開時は一時ステージングフォルダへ全件展開してから原子移動（失敗・キャンセル時は途中残骸ゼロ）。
/// ・既存フォルダ展開時も各ファイルを FileMode.CreateNew の一時ファイルへ完全展開してから置換し、上書きOFF時は非上書き保証・失敗時は元ファイル保護。
/// ・64KB チャンクごとに CancellationToken と実展開バイト数上限を監視し、巨大ファイル途中キャンセルと ZIP 爆弾防御を両立。
/// ・UTF-8 フラグがない日本語 Shift_JIS (CP932) ZIP エントリ名にも対応する。
/// </summary>
public static class LocalZipExtractor
{
    public const int MaxExtractedEntries = 200_000;
    public const long DefaultMaxTotalExtractedBytes = 16L * 1024 * 1024 * 1024; // 16 GiB
    public const long DefaultMinFreeSpaceMarginBytes = 16L * 1024 * 1024;       // 16 MiB
    private const int CopyBufferSize = 65536;
    private static readonly char[] ExtraInvalidFolderChars = new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' };
    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static bool IsZipFilePath(string? path)
        => !string.IsNullOrWhiteSpace(path) &&
           path.Trim().EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
           File.Exists(path);

    public static bool IsWindowsReservedDeviceName(string? segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return false;
        string s = segment.Trim().TrimEnd('.', ' ');
        if (string.IsNullOrEmpty(s)) return false;
        int dot = s.IndexOf('.');
        string stem = dot >= 0 ? s[..dot] : s;
        return WindowsReservedDeviceNames.Contains(stem);
    }

    public static string BuildDefaultFolderName(string zipFilePath)
    {
        if (string.IsNullOrWhiteSpace(zipFilePath)) return "extracted";
        string baseName = Path.GetFileNameWithoutExtension(zipFilePath.Trim());
        string cleaned = SanitizeFolderName(baseName);
        if (string.IsNullOrWhiteSpace(cleaned) || IsWindowsReservedDeviceName(cleaned))
            return "extracted";
        return cleaned;
    }

    public static string SanitizeFolderName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "";
        string s = rawName.Trim();
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars());
        foreach (char c in ExtraInvalidFolderChars) invalid.Add(c);
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s)
        {
            if (invalid.Contains(ch) || char.IsControl(ch)) continue;
            sb.Append(ch);
        }
        string result = sb.ToString().Trim().TrimEnd('.');
        if (result is "." or "..") return "";
        return result;
    }

    private static void ValidateSinglePathSegmentStrict(string segment, string contextLabel)
    {
        if (string.IsNullOrWhiteSpace(segment))
            throw new InvalidOperationException($"空のパス要素が含まれています ({contextLabel})。");
        if (segment is "." or ".." || segment.Contains("..", StringComparison.Ordinal) && (segment == ".." || segment.Contains('/') || segment.Contains('\\')))
            throw new InvalidOperationException($"ディレクトリトラバーサル (Zip Slip) を含む要素を検出したため中止しました: {contextLabel}");
        if (segment.IndexOf(':') >= 0)
            throw new InvalidOperationException($"コロン／代替データストリーム (ADS) またはドライブ指定を含む不正な要素をブロックしました: {contextLabel}");
        if (segment.IndexOf('\0') >= 0 || segment.Any(char.IsControl))
            throw new InvalidOperationException($"制御文字を含む不正な要素をブロックしました: {contextLabel}");
        if (segment.IndexOfAny(ExtraInvalidFolderChars) >= 0 || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException($"使用できない文字を含むパス要素をブロックしました: {contextLabel}");
        if (OperatingSystem.IsWindows() && (segment.EndsWith('.') || segment.EndsWith(' ')))
            throw new InvalidOperationException($"Windows で不正となる末尾ドット／空白を含むパス要素をブロックしました: {contextLabel}");
        if (IsWindowsReservedDeviceName(segment))
            throw new InvalidOperationException($"Windows 予約デバイス名 ({segment}) を含むパス要素をブロックしました: {contextLabel}");
    }

    /// <summary>
    /// P1-01 (v2.5.2): ルートから指定パスまでの全階層について、シンボリックリンク・Windowsジャンクション・
    /// リパースポイント・リンク切れシンボリックリンクが存在しないことを厳格検証する。
    /// </summary>
    public static void ValidatePathChainHasNoLinkOrReparsePoint(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new ArgumentException("検証対象パスが空です。", nameof(targetPath));

        string fullTarget = FtpTransferEngine.NormalizeDirectoryPathPreservingRoot(targetPath);
        string? fsRoot = Path.GetPathRoot(fullTarget);
        if (string.IsNullOrWhiteSpace(fsRoot))
            throw new InvalidOperationException($"パスのルートを解決できないため安全停止しました: {targetPath}");

        string current = fsRoot;
        string remainder = fullTarget.Length > fsRoot.Length ? fullTarget[fsRoot.Length..] : "";
        foreach (string seg in remainder.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, seg);
            if (PlatformServices.PathService.IsAllowedOsSystemSymlink(current))
                continue;

            // 1) LinkTarget チェック（.NET の lstat / リパースタグ読み取りによりリンク切れシンボリックリンクも確実に検出）
            if (IsPathLinkOrDanglingSymlink(current))
            {
                throw new InvalidOperationException($"シンボリックリンク／ジャンクション（リンク切れ含む）経由の ZIP 展開をブロックしました: {current}");
            }

            // 2) FileAttributes.ReparsePoint チェック
            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(current);
            }
            catch (FileNotFoundException)
            {
                // 存在しない通常セグメント（リンク切れでないことは上記で検証済み）
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception ex)
            {
                throw new IOException($"展開先パスの属性を確認できないため安全のためブロックしました: {current} ({ex.Message})", ex);
            }

            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException($"ジャンクション／リパースポイント経由の ZIP 展開をブロックしました: {current}");
            }
        }

        // 既存の共通検証も併用して一貫性を保証
        FtpTransferEngine.ValidateNoReparsePointFromRoot(fullTarget);
    }

    internal static bool IsPathLinkOrDanglingSymlink(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!string.IsNullOrEmpty(fi.LinkTarget)) return true;
        }
        catch { }

        try
        {
            var di = new DirectoryInfo(path);
            if (!string.IsNullOrEmpty(di.LinkTarget)) return true;
        }
        catch { }

        try
        {
            if (File.ResolveLinkTarget(path, returnFinalTarget: false) != null) return true;
        }
        catch { }

        try
        {
            if (Directory.ResolveLinkTarget(path, returnFinalTarget: false) != null) return true;
        }
        catch { }

        return false;
    }

    public static string ResolveSafeDestinationDirectory(string parentDirectory, string folderName)
    {
        if (string.IsNullOrWhiteSpace(parentDirectory))
            throw new ArgumentException("展開先の親フォルダが指定されていません。", nameof(parentDirectory));
        if (string.IsNullOrWhiteSpace(folderName))
            throw new ArgumentException("展開先フォルダ名を入力してください。", nameof(folderName));

        string trimmed = folderName.Trim();
        if (trimmed is "." or ".." ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            Path.IsPathRooted(trimmed))
        {
            throw new InvalidOperationException($"不正な展開先フォルダ名です（サブフォルダ名のみ指定してください）: {folderName}");
        }
        ValidateSinglePathSegmentStrict(trimmed, folderName);

        string fullParent = Path.GetFullPath(parentDirectory);
        string destDir = Path.GetFullPath(Path.Combine(fullParent, trimmed));
        string parentPrefix = fullParent.EndsWith(Path.DirectorySeparatorChar)
            ? fullParent
            : fullParent + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!destDir.StartsWith(parentPrefix, cmp))
        {
            throw new InvalidOperationException($"展開先フォルダが親ディレクトリ外を指しているため中止しました: {folderName}");
        }
        return destDir;
    }

    public static string BuildUniqueDestinationFolderName(string parentDirectory, string preferredName)
    {
        string baseName = SanitizeFolderName(preferredName);
        if (string.IsNullOrWhiteSpace(baseName) || IsWindowsReservedDeviceName(baseName)) baseName = "extracted";
        string fullParent = Path.GetFullPath(parentDirectory);
        if (!Directory.Exists(Path.Combine(fullParent, baseName)) && !File.Exists(Path.Combine(fullParent, baseName)))
        {
            return baseName;
        }
        for (int i = 2; i <= 9999; i++)
        {
            string candidate = $"{baseName} ({i})";
            if (!Directory.Exists(Path.Combine(fullParent, candidate)) && !File.Exists(Path.Combine(fullParent, candidate)))
            {
                return candidate;
            }
        }
        return $"{baseName}_{DateTime.Now:yyyyMMdd_HHmmss}";
    }

    private static bool IsZipEntryUnixSymlink(ZipArchiveEntry entry)
    {
        // ZIP ExternalAttributes 上位 16 ビットの Unix ファイル種別 (S_IFMT = 0xF000, S_IFLNK = 0xA000)
        uint unixMode = ((uint)entry.ExternalAttributes >> 16) & 0xF000u;
        return unixMode == 0xA000u;
    }

    private static Encoding DetectZipEntryEncoding(string zipFilePath)
    {
        try
        {
            using var fs = new FileStream(zipFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archiveUtf8 = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8);
            bool anyReplacement = archiveUtf8.Entries.Any(e => e.FullName.Contains('\uFFFD'));
            if (!anyReplacement) return Encoding.UTF8;
        }
        catch { }

        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(932);
        }
        catch
        {
            return Encoding.UTF8;
        }
    }

    private sealed record ValidatedZipEntryPlan(
        ZipArchiveEntry Entry,
        string[] Segments,
        bool IsDirectory,
        long DeclaredLength);

    public static Task<LocalZipExtractResult> ExtractToSubfolderAsync(
        string zipFilePath,
        string destinationFolderName,
        bool overwriteExistingFiles = false,
        CancellationToken ct = default,
        IProgress<LocalZipExtractProgress>? progress = null,
        long? maxTotalExtractedBytesOverride = null,
        long? minFreeSpaceMarginBytesOverride = null,
        bool? caseSensitiveFileSystemOverride = null)
        => Task.Run(() => ExtractToSubfolder(
            zipFilePath,
            destinationFolderName,
            overwriteExistingFiles,
            ct,
            progress,
            maxTotalExtractedBytesOverride,
            minFreeSpaceMarginBytesOverride,
            caseSensitiveFileSystemOverride), ct);

    public static LocalZipExtractResult ExtractToSubfolder(
        string zipFilePath,
        string destinationFolderName,
        bool overwriteExistingFiles = false,
        CancellationToken ct = default,
        IProgress<LocalZipExtractProgress>? progress = null,
        long? maxTotalExtractedBytesOverride = null,
        long? minFreeSpaceMarginBytesOverride = null,
        bool? caseSensitiveFileSystemOverride = null)
    {
        if (string.IsNullOrWhiteSpace(zipFilePath) || !File.Exists(zipFilePath))
            throw new FileNotFoundException($"ZIP ファイルが見つかりません: {zipFilePath}", zipFilePath);

        long maxTotalBytes = maxTotalExtractedBytesOverride is > 0 ? maxTotalExtractedBytesOverride.Value : DefaultMaxTotalExtractedBytes;
        long freeSpaceMargin = minFreeSpaceMarginBytesOverride is >= 0 ? minFreeSpaceMarginBytesOverride.Value : DefaultMinFreeSpaceMarginBytes;

        string fullZip = Path.GetFullPath(zipFilePath);
        string parentDir = Path.GetDirectoryName(fullZip)
            ?? throw new InvalidOperationException("ZIP ファイルの親フォルダを特定できません。");
        string destDir = ResolveSafeDestinationDirectory(parentDir, destinationFolderName);

        // P1-01: 親フォルダ・展開先ルート自体のリンク／リパースポイント／リンク切れを最初に厳格検証
        ValidatePathChainHasNoLinkOrReparsePoint(parentDir);
        ValidatePathChainHasNoLinkOrReparsePoint(destDir);

        if (File.Exists(destDir) || IsPathLinkOrDanglingSymlink(destDir))
        {
            throw new IOException($"展開先と同名のファイルまたはリンクが既に存在するため展開できません: {destDir}");
        }

        bool destExistedBefore = Directory.Exists(destDir);
        Encoding entryEncoding = DetectZipEntryEncoding(fullZip);

        using var fs = new FileStream(fullZip, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryEncoding);

        if (archive.Entries.Count > MaxExtractedEntries)
        {
            throw new InvalidOperationException($"ZIP 内のエントリ数 ({archive.Entries.Count:N0}) が安全上限 ({MaxExtractedEntries:N0}) を超えているため展開を中止しました。");
        }

        // P2-03 / P2-04 / P2-05 (v2.5.6): 全エントリの包括事前検証
        // ・ZIP 内部の重複パス（OS の大文字小文字区別を考慮）・ファイル⇔フォルダ種類衝突・ファイルを親フォルダ扱いする不正構成を事前検出
        // ・既存フォルダ展開時は、全暗黙親ディレクトリと出力先のファイル⇔フォルダ種類衝突・リンク・非上書き衝突を書き込み開始前に全件検出
        var plans = new List<ValidatedZipEntryPlan>(archive.Entries.Count);
        long totalDeclaredBytes = 0;
        int totalPlannedFiles = 0;
        string destPrefix = destDir.EndsWith(Path.DirectorySeparatorChar) ? destDir : destDir + Path.DirectorySeparatorChar;
        bool isCaseSensitiveFs = caseSensitiveFileSystemOverride ?? (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS());
        var cmp = isCaseSensitiveFs ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var pathComparer = isCaseSensitiveFs ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var plannedFileRelPaths = new HashSet<string>(pathComparer);
        var plannedDirRelPaths = new HashSet<string>(pathComparer);

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string rawEntry = (entry.FullName ?? "").Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(rawEntry)) continue;
            if (rawEntry.StartsWith('/') || rawEntry.StartsWith("//", StringComparison.Ordinal) ||
                (rawEntry.Length >= 2 && rawEntry[1] == ':'))
            {
                throw new InvalidOperationException($"不正な絶対パスを含む ZIP エントリを検出したため展開を中止しました: {entry.FullName}");
            }
            if (IsZipEntryUnixSymlink(entry))
            {
                throw new InvalidOperationException($"シンボリックリンクを含む ZIP エントリは安全のため展開できません: {entry.FullName}");
            }

            bool isDirEntry = rawEntry.EndsWith('/');
            string[] segments = rawEntry.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) continue;

            foreach (string seg in segments)
            {
                ValidateSinglePathSegmentStrict(seg, rawEntry);
            }

            string normalizedRelPath = string.Join("/", segments);

            // 1) すべての親ディレクトリ要素を検証（先に通常ファイルとして登録済みのパスを親フォルダとして使っていないか）
            var parentBuilder = new StringBuilder();
            string diskAncestor = destDir;
            for (int si = 0; si < segments.Length - 1; si++)
            {
                if (si > 0) parentBuilder.Append('/');
                parentBuilder.Append(segments[si]);
                string ancestorRel = parentBuilder.ToString();
                if (plannedFileRelPaths.Contains(ancestorRel))
                {
                    throw new InvalidOperationException($"ZIP 内で通常ファイルを親フォルダとして使用する種類衝突を検出したため展開を中止しました: {rawEntry} (競合パス: {ancestorRel})");
                }
                plannedDirRelPaths.Add(ancestorRel);

                diskAncestor = Path.Combine(diskAncestor, segments[si]);
                if (destExistedBefore)
                {
                    string fullAncestor = Path.GetFullPath(diskAncestor);
                    ValidatePathChainHasNoLinkOrReparsePoint(fullAncestor);
                    if (File.Exists(fullAncestor))
                    {
                        throw new IOException($"既存展開先にフォルダと競合する同名ファイルが存在するため展開を中止しました: {fullAncestor}");
                    }
                }
            }

            // 2) エントリ自身の重複・種類衝突を検証
            if (isDirEntry)
            {
                if (plannedFileRelPaths.Contains(normalizedRelPath))
                {
                    throw new InvalidOperationException($"ZIP 内に同名のファイルとフォルダが混在する種類衝突を検出したため展開を中止しました: {rawEntry}");
                }
                plannedDirRelPaths.Add(normalizedRelPath);
            }
            else
            {
                if (plannedDirRelPaths.Contains(normalizedRelPath))
                {
                    throw new InvalidOperationException($"ZIP 内に同名のフォルダとファイルが混在する種類衝突を検出したため展開を中止しました: {rawEntry}");
                }
                if (!plannedFileRelPaths.Add(normalizedRelPath))
                {
                    throw new InvalidOperationException($"ZIP 内に重複するファイルパスを検出したため安全のため展開を中止しました: {rawEntry}");
                }
            }

            string checkOut = destDir;
            foreach (string seg in segments) checkOut = Path.Combine(checkOut, seg);
            string fullCheckOut = Path.GetFullPath(checkOut);
            if (!fullCheckOut.StartsWith(destPrefix, cmp) && !string.Equals(fullCheckOut, destDir, cmp))
            {
                throw new InvalidOperationException($"展開先フォルダ外への出力を試みる ZIP エントリをブロックしました: {entry.FullName}");
            }

            // 3) 既存フォルダ展開時は書き込み開始前にリンク・ファイル⇔フォルダ種類衝突・非上書き衝突を全件検出
            if (destExistedBefore)
            {
                ValidatePathChainHasNoLinkOrReparsePoint(fullCheckOut);
                if (isDirEntry)
                {
                    if (File.Exists(fullCheckOut))
                    {
                        throw new IOException($"既存展開先にフォルダと競合する同名ファイルが存在するため展開を中止しました: {fullCheckOut}");
                    }
                }
                else
                {
                    if (Directory.Exists(fullCheckOut))
                    {
                        throw new IOException($"既存展開先にファイルと競合する同名フォルダが存在するため展開を中止しました: {fullCheckOut}");
                    }
                    if (!overwriteExistingFiles && File.Exists(fullCheckOut))
                    {
                        throw new IOException($"展開先に同名ファイルが既に存在するため中止しました: {fullCheckOut}");
                    }
                }
            }

            long declLen = isDirEntry ? 0L : Math.Max(0L, entry.Length);
            try
            {
                checked { totalDeclaredBytes += declLen; }
            }
            catch (OverflowException)
            {
                throw new InvalidOperationException($"ZIP の展開予定容量が安全上限 ({ThemePalette.FormatBytes(maxTotalBytes)}) を超えているため展開を中止しました。");
            }
            if (totalDeclaredBytes > maxTotalBytes)
            {
                throw new InvalidOperationException($"ZIP の展開予定総容量 ({ThemePalette.FormatBytes(totalDeclaredBytes)}) が安全上限 ({ThemePalette.FormatBytes(maxTotalBytes)}) を超えているため展開を中止しました。");
            }

            if (!isDirEntry) totalPlannedFiles++;
            plans.Add(new ValidatedZipEntryPlan(entry, segments, isDirEntry, declLen));
        }

        // P2-04: 出力先ボリュームの空きディスク容量を事前検証
        ValidateAvailableDiskSpace(parentDir, totalDeclaredBytes, freeSpaceMargin);

        if (!destExistedBefore)
        {
            return ExtractToNewDestinationAtomically(parentDir, destDir, plans, totalPlannedFiles, totalDeclaredBytes, maxTotalBytes, ct, progress);
        }

        return ExtractIntoExistingDestinationSafely(destDir, plans, totalPlannedFiles, totalDeclaredBytes, maxTotalBytes, overwriteExistingFiles, ct, progress);
    }

    private static void ValidateAvailableDiskSpace(string targetDir, long requiredBytes, long marginBytes)
    {
        try
        {
            string fullDir = Path.GetFullPath(targetDir);
            string? driveRoot = Path.GetPathRoot(fullDir);
            if (string.IsNullOrWhiteSpace(driveRoot)) return;
            var di = new DriveInfo(driveRoot);
            if (!di.IsReady) return;
            long needed;
            try { needed = checked(requiredBytes + marginBytes); }
            catch (OverflowException) { needed = long.MaxValue; }
            if (di.AvailableFreeSpace < needed)
            {
                throw new IOException(
                    $"展開先ドライブの空き容量が不足しているため展開を中止しました (必要見込: {ThemePalette.FormatBytes(requiredBytes)} / 空き: {ThemePalette.FormatBytes(di.AvailableFreeSpace)})。");
            }
        }
        catch (IOException) { throw; }
        catch { }
    }

    private static LocalZipExtractResult ExtractToNewDestinationAtomically(
        string parentDir,
        string finalDestDir,
        List<ValidatedZipEntryPlan> plans,
        int totalPlannedFiles,
        long totalDeclaredBytes,
        long maxTotalBytes,
        CancellationToken ct,
        IProgress<LocalZipExtractProgress>? progress)
    {
        string stagingDir = Path.Combine(parentDir, $".ftpdx_zip_staging_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);
        string stagingPrefix = stagingDir.EndsWith(Path.DirectorySeparatorChar) ? stagingDir : stagingDir + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        byte[] buffer = new byte[CopyBufferSize];

        int extractedFiles = 0;
        int extractedDirs = 0;
        long actualTotalBytes = 0;
        bool committed = false;

        try
        {
            foreach (var plan in plans)
            {
                ct.ThrowIfCancellationRequested();
                string outPath = stagingDir;
                foreach (string seg in plan.Segments) outPath = Path.Combine(outPath, seg);
                string fullOut = Path.GetFullPath(outPath);
                if (!fullOut.StartsWith(stagingPrefix, cmp) && !string.Equals(fullOut, stagingDir, cmp))
                {
                    throw new InvalidOperationException($"ステージング外の出力をブロックしました: {plan.Entry.FullName}");
                }

                if (plan.IsDirectory)
                {
                    Directory.CreateDirectory(fullOut);
                    extractedDirs++;
                    continue;
                }

                string? outParent = Path.GetDirectoryName(fullOut);
                if (!string.IsNullOrEmpty(outParent))
                {
                    Directory.CreateDirectory(outParent);
                }

                long written = CopyEntryStreamBounded(plan.Entry, fullOut, FileMode.CreateNew, buffer, ref actualTotalBytes, maxTotalBytes, ct,
                    bytesSoFar => progress?.Report(new LocalZipExtractProgress(extractedFiles, totalPlannedFiles, bytesSoFar, totalDeclaredBytes, plan.Entry.FullName)));
                extractedFiles++;
                ApplyEntryTimestampBestEffort(plan.Entry, fullOut);
                progress?.Report(new LocalZipExtractProgress(extractedFiles, totalPlannedFiles, actualTotalBytes, totalDeclaredBytes, plan.Entry.FullName));
            }

            ct.ThrowIfCancellationRequested();
            // 確定直前に最終パスを再検証（並行してリンクや同名フォルダが作られていないか確認）
            ValidatePathChainHasNoLinkOrReparsePoint(finalDestDir);
            if (Directory.Exists(finalDestDir) || File.Exists(finalDestDir) || IsPathLinkOrDanglingSymlink(finalDestDir))
            {
                throw new IOException($"展開先パスが展開中に作成されたため安全のため中止しました: {finalDestDir}");
            }

            Directory.Move(stagingDir, finalDestDir);
            committed = true;
            return new LocalZipExtractResult(finalDestDir, extractedFiles, extractedDirs, actualTotalBytes);
        }
        finally
        {
            if (!committed)
            {
                TryDeleteDirectoryBestEffort(stagingDir);
            }
        }
    }

    private static LocalZipExtractResult ExtractIntoExistingDestinationSafely(
        string destDir,
        List<ValidatedZipEntryPlan> plans,
        int totalPlannedFiles,
        long totalDeclaredBytes,
        long maxTotalBytes,
        bool overwriteExistingFiles,
        CancellationToken ct,
        IProgress<LocalZipExtractProgress>? progress)
    {
        string destPrefix = destDir.EndsWith(Path.DirectorySeparatorChar) ? destDir : destDir + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        byte[] buffer = new byte[CopyBufferSize];

        int extractedFiles = 0;
        int extractedDirs = 0;
        long actualTotalBytes = 0;

        try
        {
            foreach (var plan in plans)
            {
                ct.ThrowIfCancellationRequested();
                string outPath = destDir;
                foreach (string seg in plan.Segments) outPath = Path.Combine(outPath, seg);
                string fullOut = Path.GetFullPath(outPath);
                if (!fullOut.StartsWith(destPrefix, cmp) && !string.Equals(fullOut, destDir, cmp))
                {
                    throw new InvalidOperationException($"展開先フォルダ外への出力をブロックしました: {plan.Entry.FullName}");
                }

                // P1-01: 書き込み直前にも毎回親〜対象までのリンク／ジャンクション／リンク切れを再検証
                ValidatePathChainHasNoLinkOrReparsePoint(fullOut);

                if (plan.IsDirectory)
                {
                    if (File.Exists(fullOut))
                        throw new IOException($"フォルダ展開先と同名のファイルが存在するため中止しました: {fullOut}");
                    if (!Directory.Exists(fullOut))
                    {
                        Directory.CreateDirectory(fullOut);
                        extractedDirs++;
                    }
                    continue;
                }

                string outParent = Path.GetDirectoryName(fullOut) ?? destDir;
                ValidatePathChainHasNoLinkOrReparsePoint(outParent);
                Directory.CreateDirectory(outParent);
                ValidatePathChainHasNoLinkOrReparsePoint(fullOut);

                if (Directory.Exists(fullOut))
                    throw new IOException($"ファイル展開先と同名のフォルダが存在するため中止しました: {fullOut}");

                // P2-03 & P1-01:
                // ・まず同一フォルダ内の一意一時ファイルへ FileMode.CreateNew で完全展開（途中失敗・キャンセル時に元ファイルを一切破壊しない）
                // ・上書き OFF 時は FileMode.CreateNew / File.Move(..., overwrite: false) で競合上書きを厳格禁止
                // ・上書き ON 時も置換直前にリンク検証を行ったうえで File.Move(..., overwrite: true) で原子置換
                string tempOut = Path.Combine(outParent, $".ftpdx_zip_part_{Guid.NewGuid():N}.tmp");
                bool moved = false;
                try
                {
                    if (!overwriteExistingFiles)
                    {
                        // 非上書き時は存在チェック＋一時展開＋非上書き移動、さらに最終安全チェック
                        if (File.Exists(fullOut) || IsPathLinkOrDanglingSymlink(fullOut))
                        {
                            throw new IOException($"展開先に同名ファイルが既に存在するため中止しました: {fullOut}");
                        }
                        CopyEntryStreamBounded(plan.Entry, tempOut, FileMode.CreateNew, buffer, ref actualTotalBytes, maxTotalBytes, ct,
                            bytesSoFar => progress?.Report(new LocalZipExtractProgress(extractedFiles, totalPlannedFiles, bytesSoFar, totalDeclaredBytes, plan.Entry.FullName)));
                        ApplyEntryTimestampBestEffort(plan.Entry, tempOut);
                        ValidatePathChainHasNoLinkOrReparsePoint(fullOut);
                        ct.ThrowIfCancellationRequested();
                        File.Move(tempOut, fullOut, overwrite: false);
                        moved = true;
                    }
                    else
                    {
                        CopyEntryStreamBounded(plan.Entry, tempOut, FileMode.CreateNew, buffer, ref actualTotalBytes, maxTotalBytes, ct,
                            bytesSoFar => progress?.Report(new LocalZipExtractProgress(extractedFiles, totalPlannedFiles, bytesSoFar, totalDeclaredBytes, plan.Entry.FullName)));
                        ApplyEntryTimestampBestEffort(plan.Entry, tempOut);
                        ValidatePathChainHasNoLinkOrReparsePoint(fullOut);
                        ct.ThrowIfCancellationRequested();
                        File.Move(tempOut, fullOut, overwrite: true);
                        moved = true;
                    }
                }
                finally
                {
                    if (!moved)
                    {
                        try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
                    }
                }

                extractedFiles++;
                progress?.Report(new LocalZipExtractProgress(extractedFiles, totalPlannedFiles, actualTotalBytes, totalDeclaredBytes, plan.Entry.FullName));
            }

        }
        catch (OperationCanceledException oce)
        {
            throw new LocalZipExtractCanceledException(extractedFiles, totalPlannedFiles, isExistingDestination: true, oce);
        }
        catch (Exception ex) when (extractedFiles > 0 && ex is not LocalZipExtractPartialException)
        {
            throw new LocalZipExtractPartialException(extractedFiles, totalPlannedFiles, ex.Message, ex);
        }

        return new LocalZipExtractResult(destDir, extractedFiles, extractedDirs, actualTotalBytes);
    }

    private static long CopyEntryStreamBounded(
        ZipArchiveEntry entry,
        string outputFilePath,
        FileMode fileMode,
        byte[] buffer,
        ref long runningTotalBytes,
        long maxTotalBytes,
        CancellationToken ct,
        Action<long>? onChunkBytes)
    {
        long fileBytes = 0;
        long lastReported = runningTotalBytes;
        using var entryStream = entry.Open();
        using var outStream = new FileStream(outputFilePath, fileMode, FileAccess.Write, FileShare.None, CopyBufferSize);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = entryStream.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            fileBytes += read;
            runningTotalBytes += read;
            if (runningTotalBytes > maxTotalBytes)
            {
                throw new InvalidOperationException(
                    $"ZIP 展開中の実データ容量が安全上限 ({ThemePalette.FormatBytes(maxTotalBytes)}) を超えたため展開を緊急停止しました（ZIP 爆弾／異常展開保護）。");
            }
            outStream.Write(buffer, 0, read);
            if (runningTotalBytes - lastReported >= 512 * 1024)
            {
                lastReported = runningTotalBytes;
                onChunkBytes?.Invoke(runningTotalBytes);
            }
        }
        outStream.Flush();
        return fileBytes;
    }

    private static void ApplyEntryTimestampBestEffort(ZipArchiveEntry entry, string fullOut)
    {
        try
        {
            if (entry.LastWriteTime.Year is >= 1980 and <= 2100)
            {
                File.SetLastWriteTimeUtc(fullOut, entry.LastWriteTime.UtcDateTime);
            }
        }
        catch { }
    }

    private static void TryDeleteDirectoryBestEffort(string dirPath)
    {
        try
        {
            if (Directory.Exists(dirPath))
            {
                Directory.Delete(dirPath, recursive: true);
            }
        }
        catch { }
    }
}
