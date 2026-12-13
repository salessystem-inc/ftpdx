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
