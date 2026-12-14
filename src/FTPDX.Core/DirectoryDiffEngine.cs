using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FTPDX;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FilenameCaseSensitivityMode
{
    Auto = 0,
    CaseSensitive = 1,
    CaseInsensitive = 2
}

public sealed record CaseSensitivityResolution(
    bool CaseSensitive,
    bool IsEstimated,
    string ReasonCode);

public enum FileDiffStatus
{
    Uncompared = 0,
    LocalOnly = 1,
    RemoteOnly = 2,
    SizeDifferent = 3,
    ModifiedDifferent = 4,
    TypeMismatch = 5,
    SizeAndTimeMatch = 6,
    Incomparable = 7
}

public enum DiffFilterMode
{
    All = 0,
    DiffOnly = 1,
    LocalOnly = 2,
    RemoteOnly = 3,
    UpdatedOnly = 4,
    IncomparableOnly = 5
}

public sealed record DiffEntryInput(
    string Name,
    string FullPath,
    bool IsDirectory,
    bool IsLinkOrOther,
    long Size,
    DateTime ModifiedUtc,
    bool HasValidModified,
    bool IsHidden = false);

public sealed record FileDiffItemResult(
    string Name,
    FileDiffStatus Status,
    DiffEntryInput? LocalEntry,
    DiffEntryInput? RemoteEntry,
    string ReasonCode,
    long SizeDeltaBytes = 0,
    double ModifiedDeltaSeconds = 0);

public sealed record DirectoryDiffSummary(
    int LocalOnlyCount,
    int RemoteOnlyCount,
    int SizeDifferentCount,
    int ModifiedDifferentCount,
    int TypeMismatchCount,
    int MatchCount,
    int IncomparableCount,
    int TotalCompared,
    bool CaseSensitive,
    int TimeToleranceSeconds,
    bool IsCaseSensitivityEstimated = false);

public sealed record DirectoryDiffResult(
    IReadOnlyDictionary<string, FileDiffItemResult> ByKey,
    IReadOnlyDictionary<string, FileDiffItemResult> LocalByFullPath,
    IReadOnlyDictionary<string, FileDiffItemResult> RemoteByFullPath,
    DirectoryDiffSummary Summary)
{
    public static DirectoryDiffResult Empty { get; } = new(
        new Dictionary<string, FileDiffItemResult>(StringComparer.Ordinal),
        new Dictionary<string, FileDiffItemResult>(StringComparer.Ordinal),
        new Dictionary<string, FileDiffItemResult>(StringComparer.Ordinal),
        new DirectoryDiffSummary(0, 0, 0, 0, 0, 0, 0, 0, false, 2));
}

public sealed record DiffVisualStyle(
    string ForegroundHex,
    string BackgroundHex,
    string BadgeText,
    string LabelKey);

public static class DirectoryDiffEngine
{
    public const int DefaultTimeToleranceSeconds = 2;

    /// <summary>
    /// P2-02 (v1.3.2) / P2-03 (v1.3.3):
    /// ブックマーク個別の明示設定（自動判定／区別する／区別しない）を最優先し、
    /// 自動判定時は接続方式およびサーバー OS 種別 (SYST 等) から安全側へ推定するとともに、
    /// 推定であるか確定であるか (IsEstimated) を明示返却する。
    /// </summary>
    /// <summary>
    /// P2-03 (v1.4.0): Amazon S3 のオブジェクトキーは仕様上つねに大文字・小文字を区別するため、
    /// 利用者の明示設定より優先して常に CaseSensitive=true / IsEstimated=false を強制する。
    /// </summary>
    public static CaseSensitivityResolution ResolveCaseSensitivityDetailed(
        FilenameCaseSensitivityMode mode,
        FtpConnectionInfo? connInfo,
        string? serverSystemType = null)
    {
        if (connInfo != null && connInfo.Encryption.IsS3())
            return new CaseSensitivityResolution(CaseSensitive: true, IsEstimated: false, ReasonCode: "s3_always_case_sensitive");

        if (mode == FilenameCaseSensitivityMode.CaseSensitive)
            return new CaseSensitivityResolution(CaseSensitive: true, IsEstimated: false, ReasonCode: "explicit_case_sensitive");
        if (mode == FilenameCaseSensitivityMode.CaseInsensitive)
            return new CaseSensitivityResolution(CaseSensitive: false, IsEstimated: false, ReasonCode: "explicit_case_insensitive");

        if (connInfo == null)
            return new CaseSensitivityResolution(CaseSensitive: true, IsEstimated: true, ReasonCode: "unknown_estimated_case_sensitive");
        if (connInfo.Encryption.IsSftp())
            return new CaseSensitivityResolution(CaseSensitive: true, IsEstimated: true, ReasonCode: "sftp_estimated_case_sensitive");
        if (connInfo.Encryption.IsWebDav())
            return new CaseSensitivityResolution(CaseSensitive: true, IsEstimated: true, ReasonCode: "webdav_estimated_case_sensitive");

        if (!string.IsNullOrWhiteSpace(serverSystemType))
        {
            string upper = serverSystemType.ToUpperInvariant();
            bool looksWindows = (upper.Contains("WINDOWS") || upper.Contains("WIN32") || upper.Contains("WINNT") || upper.Contains("IIS")) &&
                                !upper.Contains("UNIX") && !upper.Contains("LINUX");
            if (looksWindows)
                return new CaseSensitivityResolution(CaseSensitive: false, IsEstimated: true, ReasonCode: "ftp_syst_windows_estimated");
        }
        return new CaseSensitivityResolution(CaseSensitive: true, IsEstimated: true, ReasonCode: "ftp_estimated_case_sensitive");
    }

    public static bool ResolveCaseSensitivity(FtpConnectionInfo? connInfo, string? serverSystemType = null)
        => ResolveCaseSensitivityDetailed(FilenameCaseSensitivityMode.Auto, connInfo, serverSystemType).CaseSensitive;

    public static Task<DirectoryDiffResult> CompareAsync(
        IReadOnlyList<DiffEntryInput> localEntries,
        IReadOnlyList<DiffEntryInput> remoteEntries,
        bool caseSensitive = false,
        int timeToleranceSeconds = DefaultTimeToleranceSeconds,
        CancellationToken ct = default,
        bool isCaseSensitivityEstimated = false)
    {
        return Task.Run(
            () => Compare(localEntries, remoteEntries, caseSensitive, timeToleranceSeconds, ct, isCaseSensitivityEstimated),
            ct);
    }

    public static DirectoryDiffResult Compare(
        IReadOnlyList<DiffEntryInput> localEntries,
        IReadOnlyList<DiffEntryInput> remoteEntries,
        bool caseSensitive = false,
        int timeToleranceSeconds = DefaultTimeToleranceSeconds,
        CancellationToken ct = default,
        bool isCaseSensitivityEstimated = false)
    {
        var cmp = caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        int tolSec = Math.Max(0, timeToleranceSeconds);

        var localMap = new Dictionary<string, List<DiffEntryInput>>(cmp);
        if (localEntries != null)
        {
            foreach (var e in localEntries)
            {
                ct.ThrowIfCancellationRequested();
                if (e == null || string.IsNullOrEmpty(e.Name) || e.Name is "." or "..") continue;
                if (!localMap.TryGetValue(e.Name, out var list))
                {
                    list = new List<DiffEntryInput>(1);
                    localMap[e.Name] = list;
                }
                list.Add(e);
            }
        }

        var remoteMap = new Dictionary<string, List<DiffEntryInput>>(cmp);
        if (remoteEntries != null)
        {
            foreach (var e in remoteEntries)
            {
                ct.ThrowIfCancellationRequested();
                if (e == null || string.IsNullOrEmpty(e.Name) || e.Name is "." or "..") continue;
                if (!remoteMap.TryGetValue(e.Name, out var list))
                {
                    list = new List<DiffEntryInput>(1);
                    remoteMap[e.Name] = list;
                }
                list.Add(e);
            }
        }

        var allKeys = new HashSet<string>(localMap.Keys, cmp);
        foreach (var k in remoteMap.Keys) allKeys.Add(k);

        var byKey = new Dictionary<string, FileDiffItemResult>(cmp);
        var localByFullPath = new Dictionary<string, FileDiffItemResult>(StringComparer.Ordinal);
        var remoteByFullPath = new Dictionary<string, FileDiffItemResult>(StringComparer.Ordinal);

        int localOnly = 0, remoteOnly = 0, sizeDiff = 0, modDiff = 0, typeMismatch = 0, match = 0, incomparable = 0;

        foreach (var key in allKeys)
        {
            ct.ThrowIfCancellationRequested();
            bool hasLocal = localMap.TryGetValue(key, out var localList) && localList.Count > 0;
            bool hasRemote = remoteMap.TryGetValue(key, out var remoteList) && remoteList.Count > 0;

            FileDiffItemResult res;
            if (hasLocal && !hasRemote)
            {
                var l = localList![0];
                res = new FileDiffItemResult(l.Name, FileDiffStatus.LocalOnly, l, null, "local_only");
                localOnly++;
            }
            else if (!hasLocal && hasRemote)
            {
                var r = remoteList![0];
                res = new FileDiffItemResult(r.Name, FileDiffStatus.RemoteOnly, null, r, "remote_only");
                remoteOnly++;
            }
            else
            {
                var lList = localList!;
                var rList = remoteList!;
                if (lList.Count > 1 || rList.Count > 1)
                {
                    res = new FileDiffItemResult(
                        lList[0].Name,
                        FileDiffStatus.Incomparable,
                        lList[0],
                        rList[0],
                        "case_collision_ambiguous");
                    incomparable++;
                }
                else
                {
                    var l = lList[0];
                    var r = rList[0];
                    res = CompareSinglePair(l, r, tolSec);
                    switch (res.Status)
                    {
                        case FileDiffStatus.TypeMismatch: typeMismatch++; break;
                        case FileDiffStatus.SizeDifferent: sizeDiff++; break;
                        case FileDiffStatus.ModifiedDifferent: modDiff++; break;
                        case FileDiffStatus.SizeAndTimeMatch: match++; break;
                        default: incomparable++; break;
                    }
                }
            }

            byKey[key] = res;
            if (hasLocal)
            {
                foreach (var le in localList!)
                {
                    if (!string.IsNullOrEmpty(le.FullPath)) localByFullPath[le.FullPath] = res;
                }
            }
            if (hasRemote)
            {
                foreach (var re in remoteList!)
                {
                    if (!string.IsNullOrEmpty(re.FullPath)) remoteByFullPath[re.FullPath] = res;
                }
            }
        }

        var summary = new DirectoryDiffSummary(
            LocalOnlyCount: localOnly,
            RemoteOnlyCount: remoteOnly,
            SizeDifferentCount: sizeDiff,
            ModifiedDifferentCount: modDiff,
            TypeMismatchCount: typeMismatch,
            MatchCount: match,
            IncomparableCount: incomparable,
            TotalCompared: allKeys.Count,
            CaseSensitive: caseSensitive,
            TimeToleranceSeconds: tolSec,
            IsCaseSensitivityEstimated: isCaseSensitivityEstimated);

        return new DirectoryDiffResult(byKey, localByFullPath, remoteByFullPath, summary);
    }

    private static FileDiffItemResult CompareSinglePair(DiffEntryInput l, DiffEntryInput r, int timeToleranceSeconds)
    {
        if (l.IsLinkOrOther || r.IsLinkOrOther)
            return new FileDiffItemResult(l.Name, FileDiffStatus.Incomparable, l, r, "link_or_unsupported_type");

        if (l.IsDirectory != r.IsDirectory)
            return new FileDiffItemResult(l.Name, FileDiffStatus.TypeMismatch, l, r, "type_mismatch");

        if (l.IsDirectory && r.IsDirectory)
        {
            if (!l.HasValidModified || !r.HasValidModified || l.ModifiedUtc <= DateTime.MinValue || r.ModifiedUtc <= DateTime.MinValue)
                return new FileDiffItemResult(l.Name, FileDiffStatus.Incomparable, l, r, "dir_timestamp_unavailable");
            double dirDelta = (l.ModifiedUtc - r.ModifiedUtc).TotalSeconds;
            if (Math.Abs(dirDelta) > timeToleranceSeconds)
                return new FileDiffItemResult(l.Name, FileDiffStatus.ModifiedDifferent, l, r, "dir_modified_different", 0, dirDelta);
            return new FileDiffItemResult(l.Name, FileDiffStatus.SizeAndTimeMatch, l, r, "dir_timestamp_match", 0, dirDelta);
        }

        if (l.Size < 0 || r.Size < 0)
            return new FileDiffItemResult(l.Name, FileDiffStatus.Incomparable, l, r, "size_unavailable");

        long sizeDelta = l.Size - r.Size;
        if (sizeDelta != 0)
        {
            double dt = (l.HasValidModified && r.HasValidModified && l.ModifiedUtc > DateTime.MinValue && r.ModifiedUtc > DateTime.MinValue)
                ? (l.ModifiedUtc - r.ModifiedUtc).TotalSeconds
                : 0;
            return new FileDiffItemResult(l.Name, FileDiffStatus.SizeDifferent, l, r, "size_different", sizeDelta, dt);
        }

        if (!l.HasValidModified || !r.HasValidModified || l.ModifiedUtc <= DateTime.MinValue || r.ModifiedUtc <= DateTime.MinValue)
            return new FileDiffItemResult(l.Name, FileDiffStatus.Incomparable, l, r, "timestamp_unavailable");

        double modDelta = (l.ModifiedUtc - r.ModifiedUtc).TotalSeconds;
        if (Math.Abs(modDelta) > timeToleranceSeconds)
            return new FileDiffItemResult(l.Name, FileDiffStatus.ModifiedDifferent, l, r, "modified_different", 0, modDelta);

        return new FileDiffItemResult(l.Name, FileDiffStatus.SizeAndTimeMatch, l, r, "size_and_time_match", 0, modDelta);
    }

    public static bool MatchesDiffFilter(FileDiffStatus status, DiffFilterMode filter) => filter switch
    {
        DiffFilterMode.All => true,
        DiffFilterMode.DiffOnly => status is FileDiffStatus.LocalOnly or FileDiffStatus.RemoteOnly or FileDiffStatus.SizeDifferent or FileDiffStatus.ModifiedDifferent or FileDiffStatus.TypeMismatch,
        DiffFilterMode.LocalOnly => status == FileDiffStatus.LocalOnly,
        DiffFilterMode.RemoteOnly => status == FileDiffStatus.RemoteOnly,
        DiffFilterMode.UpdatedOnly => status is FileDiffStatus.SizeDifferent or FileDiffStatus.ModifiedDifferent or FileDiffStatus.TypeMismatch,
        DiffFilterMode.IncomparableOnly => status == FileDiffStatus.Incomparable,
        _ => true
    };

    public static bool MatchesNameFilter(string? itemName, string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery)) return true;
        if (string.IsNullOrEmpty(itemName)) return false;

        string query = rawQuery.Trim();
        if (query.IndexOfAny(new[] { '*', '?' }) >= 0)
        {
            try
            {
                string regexPattern = "^" + Regex.Escape(query).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                return Regex.IsMatch(itemName, regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            }
            catch
            {
                return itemName.Contains(query, StringComparison.OrdinalIgnoreCase);
            }
        }
        return itemName.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsHiddenLocalItem(string name, FileAttributes attributes)
    {
        if (string.IsNullOrEmpty(name) || name is "." or "..") return false;
        if ((attributes & FileAttributes.Hidden) != 0) return true;
        return name.StartsWith('.');
    }

    public static bool IsHiddenRemoteItem(string name)
        => !string.IsNullOrEmpty(name) && name is not ("." or "..") && name.StartsWith('.');

    public static bool IsHiddenRemotePath(string? remotePath)
    {
        if (string.IsNullOrWhiteSpace(remotePath)) return false;
        foreach (string seg in remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (IsHiddenRemoteItem(seg)) return true;
        }
        return false;
    }

    public static bool IsHiddenLocalPath(string? localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath)) return false;
        string name = Path.GetFileName(localPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (IsHiddenRemoteItem(name)) return true;
        try
        {
            if (File.Exists(localPath) || Directory.Exists(localPath))
                return IsHiddenLocalItem(name, File.GetAttributes(localPath));
        }
        catch { }
        return false;
    }

    public static DiffVisualStyle GetVisualStyle(FileDiffStatus status, bool isDark)
    {
        if (isDark)
        {
            return status switch
            {
                FileDiffStatus.LocalOnly => new("#4ADE80", "#14291E", "[+L]", "diff.status.local_only"),
                FileDiffStatus.RemoteOnly => new("#C084FC", "#271936", "[+R]", "diff.status.remote_only"),
                FileDiffStatus.SizeDifferent => new("#60A5FA", "#16263D", "[≠Sz]", "diff.status.size_diff"),
                FileDiffStatus.ModifiedDifferent => new("#FBBF24", "#332512", "[≠Dt]", "diff.status.time_diff"),
                FileDiffStatus.TypeMismatch => new("#F87171", "#3A171B", "[≠Type]", "diff.status.type_mismatch"),
                FileDiffStatus.Incomparable => new("#9CA3AF", "#22252D", "[?]", "diff.status.incomparable"),
                FileDiffStatus.SizeAndTimeMatch => new("", "", "[=]", "diff.status.match"),
                _ => new("", "", "", "diff.status.uncompared")
            };
        }
        return status switch
        {
            FileDiffStatus.LocalOnly => new("#15803D", "#ECFDF5", "[+L]", "diff.status.local_only"),
            FileDiffStatus.RemoteOnly => new("#7E22CE", "#FAF5FF", "[+R]", "diff.status.remote_only"),
            FileDiffStatus.SizeDifferent => new("#1D4ED8", "#EFF6FF", "[≠Sz]", "diff.status.size_diff"),
            FileDiffStatus.ModifiedDifferent => new("#B45309", "#FFFBEB", "[≠Dt]", "diff.status.time_diff"),
            FileDiffStatus.TypeMismatch => new("#B91C1C", "#FEF2F2", "[≠Type]", "diff.status.type_mismatch"),
            FileDiffStatus.Incomparable => new("#64748B", "#F1F5F9", "[?]", "diff.status.incomparable"),
            FileDiffStatus.SizeAndTimeMatch => new("", "", "[=]", "diff.status.match"),
            _ => new("", "", "", "diff.status.uncompared")
        };
    }

    public static string FormatDiffTooltip(string itemName, FileDiffItemResult? diff, Func<string, string> t)
    {
        if (diff == null || diff.Status == FileDiffStatus.Uncompared) return itemName;
        var style = GetVisualStyle(diff.Status, isDark: false);
        string statusText = t(style.LabelKey);
        if (diff.Status == FileDiffStatus.SizeAndTimeMatch)
            return $"{itemName}\n{style.BadgeText} {t("diff.tooltip_match_note")}";
        if (diff.Status == FileDiffStatus.SizeDifferent && diff.LocalEntry != null && diff.RemoteEntry != null)
            return $"{itemName}\n{style.BadgeText} {statusText} (Local: {ThemePalette.FormatBytes(diff.LocalEntry.Size)} / Remote: {ThemePalette.FormatBytes(diff.RemoteEntry.Size)})";
        return $"{itemName}\n{style.BadgeText} {statusText}";
    }
}
