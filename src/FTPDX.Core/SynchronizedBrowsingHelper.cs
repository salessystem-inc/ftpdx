using System;
using System.IO;
using System.Linq;

namespace FTPDX;

public enum SyncBrowseResolveStatus
{
    Resolved = 0,
    OutOfRootScope = 1,
    InvalidPath = 2
}

public sealed record SyncBrowseResolveResult(
    SyncBrowseResolveStatus Status,
    string TargetPath,
    string RelativePath = "",
    string? ErrorMessage = null);

public static class SynchronizedBrowsingHelper
{
    private static string NormalizeLocalDir(string path)
    {
        string full = Path.GetFullPath(path.Trim());
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return full;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string NormalizeRemoteDir(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        string normalized = FtpTransferEngine.NormalizeRemotePath(path);
        return normalized.Length > 1 ? normalized.TrimEnd('/') : "/";
    }

    private static StringComparison GetLocalPathComparison(string dirPath)
    {
        if (OperatingSystem.IsWindows()) return StringComparison.OrdinalIgnoreCase;
        return PlatformServices.PathService.IsDirectoryCaseSensitive(dirPath)
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
    }

    public static SyncBrowseResolveResult TryResolveRemoteFromLocal(string localRoot, string remoteRoot, string targetLocalDir)
    {
        if (string.IsNullOrWhiteSpace(localRoot) || string.IsNullOrWhiteSpace(targetLocalDir))
            return new SyncBrowseResolveResult(SyncBrowseResolveStatus.InvalidPath, "", "", "ローカル起点または移動先フォルダが空です。");

        try
        {
            string normLocalRoot = NormalizeLocalDir(localRoot);
            string normTargetLocal = NormalizeLocalDir(targetLocalDir);
            string normRemoteRoot = NormalizeRemoteDir(remoteRoot);
            var cmp = GetLocalPathComparison(normLocalRoot);

            if (string.Equals(normTargetLocal, normLocalRoot, cmp))
                return new SyncBrowseResolveResult(SyncBrowseResolveStatus.Resolved, normRemoteRoot, "");

            string rootWithSep = normLocalRoot.EndsWith(Path.DirectorySeparatorChar)
                ? normLocalRoot
                : normLocalRoot + Path.DirectorySeparatorChar;
            if (!normTargetLocal.StartsWith(rootWithSep, cmp))
                return new SyncBrowseResolveResult(SyncBrowseResolveStatus.OutOfRootScope, "", "", $"移動先ローカルフォルダ ({normTargetLocal}) が連動起点 ({normLocalRoot}) の範囲外です。");

            string rel = normTargetLocal[rootWithSep.Length..];
            var segments = rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(s => s is "." or ".."))
                return new SyncBrowseResolveResult(SyncBrowseResolveStatus.InvalidPath, "", "", "相対パスに不正なセグメントが含まれています。");

            string relPosix = string.Join("/", segments);
            string targetRemote = normRemoteRoot == "/" ? "/" + relPosix : normRemoteRoot + "/" + relPosix;
            return new SyncBrowseResolveResult(SyncBrowseResolveStatus.Resolved, targetRemote, relPosix);
        }
        catch (Exception ex)
        {
            return new SyncBrowseResolveResult(SyncBrowseResolveStatus.InvalidPath, "", "", ex.Message);
        }
    }

    public static SyncBrowseResolveResult TryResolveLocalFromRemote(string localRoot, string remoteRoot, string targetRemoteDir)
    {
        if (string.IsNullOrWhiteSpace(localRoot) || string.IsNullOrWhiteSpace(targetRemoteDir))
            return new SyncBrowseResolveResult(SyncBrowseResolveStatus.InvalidPath, "", "", "起点または移動先リモートフォルダが空です。");

        try
        {
            string normLocalRoot = NormalizeLocalDir(localRoot);
            string normRemoteRoot = NormalizeRemoteDir(remoteRoot);
            string normTargetRemote = NormalizeRemoteDir(targetRemoteDir);

            if (string.Equals(normTargetRemote, normRemoteRoot, StringComparison.Ordinal))
                return new SyncBrowseResolveResult(SyncBrowseResolveStatus.Resolved, normLocalRoot, "");

            string remotePrefix = normRemoteRoot == "/" ? "/" : normRemoteRoot + "/";
            if (!normTargetRemote.StartsWith(remotePrefix, StringComparison.Ordinal))
                return new SyncBrowseResolveResult(SyncBrowseResolveStatus.OutOfRootScope, "", "", $"移動先リモートフォルダ ({normTargetRemote}) が連動起点 ({normRemoteRoot}) の範囲外です。");

            string relPosix = normTargetRemote[remotePrefix.Length..];
            var segments = relPosix.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(s => s is "." or ".." || s.IndexOfAny(new[] { '\\', '\0' }) >= 0))
                return new SyncBrowseResolveResult(SyncBrowseResolveStatus.InvalidPath, "", "", "リモート相対パスに安全でないセグメントが含まれています。");

            string combined = Path.GetFullPath(Path.Combine(new[] { normLocalRoot }.Concat(segments).ToArray()));
            if (!FtpTransferEngine.IsPathUnderDirectory(combined, normLocalRoot))
                return new SyncBrowseResolveResult(SyncBrowseResolveStatus.OutOfRootScope, "", "", "解決後のローカルパスが起点フォルダの範囲外です。");

            return new SyncBrowseResolveResult(SyncBrowseResolveStatus.Resolved, combined, relPosix);
        }
        catch (Exception ex)
        {
            return new SyncBrowseResolveResult(SyncBrowseResolveStatus.InvalidPath, "", "", ex.Message);
        }
    }

    public static bool ArePathsAligned(string localRoot, string remoteRoot, string currentLocalDir, string currentRemoteDir)
    {
        var r = TryResolveRemoteFromLocal(localRoot, remoteRoot, currentLocalDir);
        return r.Status == SyncBrowseResolveStatus.Resolved &&
               string.Equals(r.TargetPath, NormalizeRemoteDir(currentRemoteDir), StringComparison.Ordinal);
    }
}


/// <summary>
/// v2.5.6 (P2-04): ファイル一覧の「行選択による自動チェック」と「手動チェック／全選択」を明確に区別して管理する共通コーディネータ。
/// ・通常クリックで別行へ移動した際は前の自動チェックのみを解除し、手動チェックおよび全選択で確定したチェックは保持する。
/// ・全選択・全解除・クリア時は自動チェック管理集合も確実に消去し、全選択後の行移動で解除される不具合を防ぐ。
/// </summary>
public sealed class PaneSelectionCheckCoordinator
{
    private readonly HashSet<string> _checked;
    private readonly HashSet<string> _autoChecked;

    public PaneSelectionCheckCoordinator(StringComparer comparer)
    {
        _checked = new HashSet<string>(comparer);
        _autoChecked = new HashSet<string>(comparer);
    }

    public int CheckedCount => _checked.Count;
    public int AutoCheckedCount => _autoChecked.Count;
    public bool IsChecked(string key) => !string.IsNullOrEmpty(key) && _checked.Contains(key);
    public bool IsAutoChecked(string key) => !string.IsNullOrEmpty(key) && _autoChecked.Contains(key);

    public bool OnRowSelected(string key, bool isParentEntry)
    {
        if (isParentEntry || string.IsNullOrEmpty(key)) return false;
        if (_checked.Add(key))
        {
            _autoChecked.Add(key);
            return true;
        }
        return false;
    }

    public bool OnRowDeselected(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        if (_autoChecked.Remove(key))
        {
            return _checked.Remove(key);
        }
        return false;
    }

    public void OnManualCheckChanged(string key, bool isChecked, bool isParentEntry)
    {
        if (isParentEntry || string.IsNullOrEmpty(key)) return;
        if (isChecked)
        {
            _checked.Add(key);
            _autoChecked.Remove(key);
        }
        else
        {
            _checked.Remove(key);
            _autoChecked.Remove(key);
        }
    }

    public bool ToggleSelectAll(IReadOnlyList<string> selectableKeys)
    {
        bool checkAll = selectableKeys.Any(k => !string.IsNullOrEmpty(k) && !_checked.Contains(k));
        // P2-04: 全選択／全解除では自動チェック管理情報を必ず消去し、全選択対象を明示的手動チェックとして確定する
        _autoChecked.Clear();
        foreach (string key in selectableKeys)
        {
            if (string.IsNullOrEmpty(key)) continue;
            if (checkAll) _checked.Add(key);
            else _checked.Remove(key);
        }
        return checkAll;
    }

    public void ClearAll()
    {
        _checked.Clear();
        _autoChecked.Clear();
    }
}
