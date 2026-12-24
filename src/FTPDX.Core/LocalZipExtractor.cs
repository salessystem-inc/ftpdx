using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FTPDX;

public sealed record LocalZipExtractResult(
    string DestinationDirectory,
    int ExtractedFileCount,
    int ExtractedDirectoryCount,
    long TotalExtractedBytes);

/// <summary>
/// v2.5.0: ローカル ZIP ファイルをその場で指定フォルダ（既定＝ZIP名と同名サブフォルダ）へ安全に展開するユーティリティ。
/// ・親フォルダへ大量ファイルが直接散乱するのを構造的に防止するため、必ず指定フォルダ配下へ展開する。
/// ・Zip Slip（../ やドライブレター脱出・リパースポイント経由脱出）を厳格にブロックする。
/// ・UTF-8 フラグがない日本語 Shift_JIS (CP932) ZIP エントリ名にも対応する。
/// </summary>
public static class LocalZipExtractor
{
    public const int MaxExtractedEntries = 200_000;
    private static readonly char[] ExtraInvalidFolderChars = new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' };

    public static bool IsZipFilePath(string? path)
        => !string.IsNullOrWhiteSpace(path) &&
           path.Trim().EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
           File.Exists(path);

    public static string BuildDefaultFolderName(string zipFilePath)
    {
        if (string.IsNullOrWhiteSpace(zipFilePath)) return "extracted";
        string baseName = Path.GetFileNameWithoutExtension(zipFilePath.Trim());
        string cleaned = SanitizeFolderName(baseName);
        return string.IsNullOrWhiteSpace(cleaned) ? "extracted" : cleaned;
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
        var invalidChars = Path.GetInvalidFileNameChars();
        if (trimmed.IndexOfAny(invalidChars) >= 0 || trimmed.IndexOfAny(ExtraInvalidFolderChars) >= 0)
        {
            throw new InvalidOperationException($"フォルダ名に使用できない文字が含まれています: {folderName}");
        }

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
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "extracted";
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

    public static Task<LocalZipExtractResult> ExtractToSubfolderAsync(
        string zipFilePath,
        string destinationFolderName,
        bool overwriteExistingFiles = false,
        CancellationToken ct = default)
        => Task.Run(() => ExtractToSubfolder(zipFilePath, destinationFolderName, overwriteExistingFiles, ct), ct);

    public static LocalZipExtractResult ExtractToSubfolder(
        string zipFilePath,
        string destinationFolderName,
        bool overwriteExistingFiles = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(zipFilePath) || !File.Exists(zipFilePath))
            throw new FileNotFoundException($"ZIP ファイルが見つかりません: {zipFilePath}", zipFilePath);

        string fullZip = Path.GetFullPath(zipFilePath);
        string parentDir = Path.GetDirectoryName(fullZip)
            ?? throw new InvalidOperationException("ZIP ファイルの親フォルダを特定できません。");
        string destDir = ResolveSafeDestinationDirectory(parentDir, destinationFolderName);

        if (File.Exists(destDir))
        {
            throw new IOException($"展開先と同名のファイルが既に存在するため展開できません: {destDir}");
        }

        Encoding entryEncoding = DetectZipEntryEncoding(fullZip);
        Directory.CreateDirectory(destDir);
        string destPrefix = destDir.EndsWith(Path.DirectorySeparatorChar)
            ? destDir
            : destDir + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        int extractedFiles = 0;
        int extractedDirs = 0;
        long totalBytes = 0;

        using var fs = new FileStream(fullZip, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryEncoding);

        if (archive.Entries.Count > MaxExtractedEntries)
        {
            throw new InvalidOperationException($"ZIP 内のエントリ数 ({archive.Entries.Count:N0}) が安全上限 ({MaxExtractedEntries:N0}) を超えているため展開を中止しました。");
        }

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string rawEntry = (entry.FullName ?? "").Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(rawEntry)) continue;
            if (rawEntry.StartsWith('/') || (rawEntry.Length >= 2 && rawEntry[1] == ':'))
            {
                throw new InvalidOperationException($"不正な絶対パスを含む ZIP エントリを検出したため展開を中止しました: {entry.FullName}");
            }

            bool isDirEntry = rawEntry.EndsWith('/');
            string[] segments = rawEntry.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) continue;

            foreach (string seg in segments)
            {
                if (seg is "." or "..")
                {
                    throw new InvalidOperationException($"ディレクトリトラバーサル (Zip Slip) を含むエントリを検出したため展開を中止しました: {entry.FullName}");
                }
            }

            string combined = destDir;
            foreach (string seg in segments)
            {
                combined = Path.Combine(combined, seg);
            }
            string fullOut = Path.GetFullPath(combined);
            if (!fullOut.StartsWith(destPrefix, cmp) && !string.Equals(fullOut, destDir, cmp))
            {
                throw new InvalidOperationException($"展開先フォルダ外への出力を試みる ZIP エントリをブロックしました: {entry.FullName}");
            }

            if (isDirEntry)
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

            if (!overwriteExistingFiles && File.Exists(fullOut))
            {
                throw new IOException($"展開先に同名ファイルが既に存在するため中止しました: {fullOut}");
            }

            using var entryStream = entry.Open();
            using var outStream = new FileStream(fullOut, FileMode.Create, FileAccess.Write, FileShare.None);
            entryStream.CopyTo(outStream);
            totalBytes += outStream.Length;
            extractedFiles++;
            try
            {
                if (entry.LastWriteTime.Year is >= 1980 and <= 2100)
                {
                    File.SetLastWriteTimeUtc(fullOut, entry.LastWriteTime.UtcDateTime);
                }
            }
            catch { }
        }

        return new LocalZipExtractResult(destDir, extractedFiles, extractedDirs, totalBytes);
    }
}
