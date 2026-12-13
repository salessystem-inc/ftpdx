using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FTPDX;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ServerEnvironmentKind
{
    Unset = 0,
    Production = 1,
    Staging = 2,
    Development = 3,
    Other = 4
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ServerProtectionLevel
{
    Normal = 0,
    StrictConfirm = 1,
    ReadOnly = 2
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WorkspaceBoundaryMode
{
    Unrestricted = 0,
    Warn = 1,
    Block = 2
}

public sealed class ReadOnlyServerBlockedException : InvalidOperationException
{
    public string OperationName { get; }
    public string TargetDisplay { get; }

    public ReadOnlyServerBlockedException(string operationName, string targetDisplay)
        : base($"読み取り専用モードの接続先 ({targetDisplay}) では「{operationName}」を実行できません。")
    {
        OperationName = operationName;
        TargetDisplay = targetDisplay;
    }
}

public sealed record ActiveServerContext(
    string SessionId,
    string BookmarkName,
    ServerEnvironmentKind Environment,
    string AccentColorHex,
    ServerProtectionLevel ProtectionLevel,
    bool RequireUploadBackupOnOverwrite,
    IReadOnlyList<string> LocalWorkspaceRoots,
    WorkspaceBoundaryMode LocalWorkspaceMode,
    string RemoteWorkspaceRoot,
    WorkspaceBoundaryMode RemoteWorkspaceMode,
    bool SyncBrowsingDefaultEnabled,
    string Host,
    int Port,
    string User,
    EncryptionOption Encryption,
    string S3Bucket = "",
    string WebDavBasePath = "/")
{
    public string DisplayName => string.IsNullOrWhiteSpace(BookmarkName) ? Host : BookmarkName;

    public string RemoteRootOrBucket => Encryption switch
    {
        EncryptionOption.AmazonS3 => string.IsNullOrWhiteSpace(S3Bucket) ? "/" : $"/{S3Bucket.Trim().Trim('/')}",
        EncryptionOption.WebDavHttps or EncryptionOption.WebDavHttp => WebDavRemoteStorageClient.NormalizeWebDavBasePath(WebDavBasePath),
        _ => "/"
    };
}

public sealed record UploadTransferPlanGuard(
    string ExpectedSessionId,
    string ExpectedSiteKey,
    string ExpectedResourceKey,
    string ExpectedHost,
    EncryptionOption ExpectedEncryption,
    int ExpectedPort,
    string ExpectedUser,
    string ExpectedRemoteRootOrBucket,
    string ExpectedRemoteDestination,
    ServerProtectionLevel ExpectedProtectionLevel,
    bool ExpectedRequireBackup,
    IReadOnlyList<string> ExpectedLocalSources);

public sealed record WorkspaceValidationResult(
    bool IsAllowed,
    bool RequiresWarning,
    bool IsBlocked,
    IReadOnlyList<string> OutOfBoundsLocalPaths,
    bool RemoteOutOfBounds,
    string ReasonSummary);

public sealed record TransferPlanValidationResult(
    bool IsValid,
    string? MismatchReason);

public static class ServerProtectionHelper
{
    private static readonly Regex HexColorRegex = new(@"^#[0-9A-Fa-f]{6}$", RegexOptions.Compiled);

    public static bool IsValidHexColor(string? hex)
        => !string.IsNullOrWhiteSpace(hex) && HexColorRegex.IsMatch(hex.Trim());

    public static string GetDefaultAccentColorHex(ServerEnvironmentKind env) => env switch
    {
        ServerEnvironmentKind.Production => "#DC2626",
        ServerEnvironmentKind.Staging => "#D97706",
        ServerEnvironmentKind.Development => "#16A34A",
        ServerEnvironmentKind.Other => "#2563EB",
        _ => ""
    };

    public static string ResolveEffectiveAccentColorHex(ServerEnvironmentKind env, string? customHex)
        => IsValidHexColor(customHex) ? customHex!.Trim().ToUpperInvariant() : GetDefaultAccentColorHex(env);

    public static string GetEnvironmentLocalizationKey(ServerEnvironmentKind env) => env switch
    {
        ServerEnvironmentKind.Production => "env.production",
        ServerEnvironmentKind.Staging => "env.staging",
        ServerEnvironmentKind.Development => "env.development",
        ServerEnvironmentKind.Other => "env.other",
        _ => "env.unset"
    };

    public static string GetProtectionLevelLocalizationKey(ServerProtectionLevel level) => level switch
    {
        ServerProtectionLevel.StrictConfirm => "protect.strict_confirm",
        ServerProtectionLevel.ReadOnly => "protect.read_only",
        _ => "protect.normal"
    };

    public static string BuildRemoteRootOrBucket(FtpConnectionInfo info)
    {
        if (info.Encryption.IsS3())
            return string.IsNullOrWhiteSpace(info.S3Bucket) ? "/" : $"/{info.S3Bucket.Trim().Trim('/')}";
        if (info.Encryption.IsWebDav())
            return WebDavRemoteStorageClient.NormalizeWebDavBasePath(info.WebDavBasePath);
        return "/";
    }

    public static string FormatSessionBadgeText(ActiveServerContext? ctx, Func<string, string> t)
    {
        if (ctx == null) return "";
        var parts = new List<string>();
        if (ctx.Environment != ServerEnvironmentKind.Unset)
            parts.Add($"[{t(GetEnvironmentLocalizationKey(ctx.Environment))}]");
        if (ctx.ProtectionLevel == ServerProtectionLevel.ReadOnly)
            parts.Add($"🔒{t("protect.read_only")}");
        else if (ctx.ProtectionLevel == ServerProtectionLevel.StrictConfirm)
            parts.Add($"🛡{t("protect.strict_confirm")}");
        parts.Add($"{ctx.DisplayName} ({ctx.Host}:{ctx.Port} / {ctx.User})");
        return string.Join(" ", parts);
    }

    public static string FormatCompactSessionTag(ActiveServerContext? ctx, Func<string, string> t)
    {
        if (ctx == null) return "";
        string envPart = ctx.Environment != ServerEnvironmentKind.Unset
            ? $"{t(GetEnvironmentLocalizationKey(ctx.Environment))}: "
            : "";
        return $"[{envPart}{ctx.DisplayName} ({ctx.Host})]";
    }

    public static ActiveServerContext BuildActiveServerContext(string sessionId, FtpConnectionInfo connInfo, FtpBookmark? bookmark)
    {
        var env = bookmark != null && Enum.IsDefined(typeof(ServerEnvironmentKind), bookmark.Environment)
            ? bookmark.Environment : ServerEnvironmentKind.Unset;
        var protect = bookmark != null && Enum.IsDefined(typeof(ServerProtectionLevel), bookmark.ProtectionLevel)
            ? bookmark.ProtectionLevel : ServerProtectionLevel.Normal;
        var localWsMode = bookmark != null && Enum.IsDefined(typeof(WorkspaceBoundaryMode), bookmark.LocalWorkspaceMode)
            ? bookmark.LocalWorkspaceMode : WorkspaceBoundaryMode.Unrestricted;
        var remoteWsMode = bookmark != null && Enum.IsDefined(typeof(WorkspaceBoundaryMode), bookmark.RemoteWorkspaceMode)
            ? bookmark.RemoteWorkspaceMode : WorkspaceBoundaryMode.Unrestricted;

        var localRoots = new List<string>();
        if (bookmark != null)
        {
            if (!string.IsNullOrWhiteSpace(bookmark.LocalDir)) localRoots.Add(bookmark.LocalDir.Trim());
            if (bookmark.AllowedLocalWorkspaceDirs != null)
            {
                foreach (var dir in bookmark.AllowedLocalWorkspaceDirs)
                {
                    if (!string.IsNullOrWhiteSpace(dir))
                    {
                        string trimmed = dir.Trim();
                        if (!localRoots.Any(x => string.Equals(x, trimmed, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                            localRoots.Add(trimmed);
                    }
                }
            }
        }

        string remoteRoot = bookmark != null && !string.IsNullOrWhiteSpace(bookmark.InitialRemoteDir)
            ? FtpTransferEngine.NormalizeRemotePath(bookmark.InitialRemoteDir) : "/";

        return new ActiveServerContext(
            SessionId: sessionId,
            BookmarkName: bookmark?.Name?.Trim() ?? "",
            Environment: env,
            AccentColorHex: ResolveEffectiveAccentColorHex(env, bookmark?.AccentColorHex),
            ProtectionLevel: protect,
            RequireUploadBackupOnOverwrite: bookmark?.RequireUploadBackupOnOverwrite == true,
            LocalWorkspaceRoots: localRoots,
            LocalWorkspaceMode: localWsMode,
            RemoteWorkspaceRoot: remoteRoot,
            RemoteWorkspaceMode: remoteWsMode,
            SyncBrowsingDefaultEnabled: bookmark?.EnableSyncBrowsing == true,
            Host: connInfo.Host,
            Port: connInfo.Port,
            User: connInfo.User,
            Encryption: connInfo.Encryption,
            S3Bucket: connInfo.S3Bucket ?? "",
            WebDavBasePath: connInfo.WebDavBasePath ?? "/");
    }

    public static UploadTransferPlanGuard BuildUploadTransferPlanGuard(
        string sessionId, FtpConnectionInfo connInfo, ActiveServerContext? ctx, string targetRemoteDir, IEnumerable<string> localSources)
    {
        var normalizedSources = localSources
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => { try { return Path.GetFullPath(p); } catch { return p; } })
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToList();

        return new UploadTransferPlanGuard(
            ExpectedSessionId: sessionId ?? "",
            ExpectedSiteKey: FtpTransferEngine.BuildSiteKey(connInfo),
            ExpectedResourceKey: FtpTransferEngine.BuildResourceKey(connInfo),
            ExpectedHost: (connInfo.Host ?? "").Trim(),
            ExpectedEncryption: connInfo.Encryption,
            ExpectedPort: connInfo.Port,
            ExpectedUser: connInfo.User ?? "",
            ExpectedRemoteRootOrBucket: BuildRemoteRootOrBucket(connInfo),
            ExpectedRemoteDestination: FtpTransferEngine.NormalizeRemotePath(targetRemoteDir),
            ExpectedProtectionLevel: ctx?.ProtectionLevel ?? ServerProtectionLevel.Normal,
            ExpectedRequireBackup: ctx?.RequireUploadBackupOnOverwrite == true,
            ExpectedLocalSources: normalizedSources);
    }

    public static TransferPlanValidationResult ValidateTransferPlan(
        UploadTransferPlanGuard plan, string activeSessionId, FtpConnectionInfo? activeConn,
        ActiveServerContext? activeCtx, string currentRemoteDestination, IEnumerable<string>? actualLocalSources = null)
    {
        if (activeConn == null || string.IsNullOrWhiteSpace(activeSessionId))
            return new TransferPlanValidationResult(false, "サーバーへのアクティブな接続が失われています。再接続後にやり直してください。");
        if (!string.Equals(plan.ExpectedSessionId, activeSessionId, StringComparison.Ordinal))
            return new TransferPlanValidationResult(false, "確認後に接続セッションが変更されたため、誤送信防止のため転送を中止しました。");
        if (!string.Equals(plan.ExpectedHost, (activeConn.Host ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            return new TransferPlanValidationResult(false, $"接続先ホストが変更されました（確認時: {plan.ExpectedHost} / 現在: {activeConn.Host}）。");
        if (plan.ExpectedEncryption != activeConn.Encryption)
            return new TransferPlanValidationResult(false, $"接続方式が変更されました（確認時: {plan.ExpectedEncryption} / 現在: {activeConn.Encryption}）。");
        if (plan.ExpectedPort != activeConn.Port)
            return new TransferPlanValidationResult(false, $"ポート番号が変更されました（確認時: {plan.ExpectedPort} / 現在: {activeConn.Port}）。");
        if (!string.Equals(plan.ExpectedUser, activeConn.User ?? "", StringComparison.Ordinal))
            return new TransferPlanValidationResult(false, $"接続ユーザー名が変更されました（確認時: {plan.ExpectedUser} / 現在: {activeConn.User}）。");
        string actualRootOrBucket = BuildRemoteRootOrBucket(activeConn);
        if (!string.Equals(plan.ExpectedRemoteRootOrBucket, actualRootOrBucket, StringComparison.Ordinal))
            return new TransferPlanValidationResult(false, $"リモートルートまたはバケットが変更されました（確認時: {plan.ExpectedRemoteRootOrBucket} / 現在: {actualRootOrBucket}）。");
        if (!string.Equals(plan.ExpectedSiteKey, FtpTransferEngine.BuildSiteKey(activeConn), StringComparison.Ordinal))
            return new TransferPlanValidationResult(false, "接続先サイト識別子が確認時と一致しないため転送を中止しました。");
        if (!string.Equals(plan.ExpectedResourceKey, FtpTransferEngine.BuildResourceKey(activeConn), StringComparison.Ordinal))
            return new TransferPlanValidationResult(false, "接続先リソース識別子が確認時と一致しないため転送を中止しました。");
        string normCurrentDest = FtpTransferEngine.NormalizeRemotePath(currentRemoteDestination);
        if (!string.Equals(plan.ExpectedRemoteDestination, normCurrentDest, StringComparison.Ordinal))
            return new TransferPlanValidationResult(false, $"リモート転送先フォルダが変更されました（確認時: {plan.ExpectedRemoteDestination} / 現在: {normCurrentDest}）。");
        var currentProtect = activeCtx?.ProtectionLevel ?? ServerProtectionLevel.Normal;
        if (currentProtect != plan.ExpectedProtectionLevel)
            return new TransferPlanValidationResult(false, $"サーバー保護設定が変更されました（確認時: {plan.ExpectedProtectionLevel} / 現在: {currentProtect}）。");
        if ((activeCtx?.RequireUploadBackupOnOverwrite == true) != plan.ExpectedRequireBackup)
            return new TransferPlanValidationResult(false, "自動バックアップ必須設定が変更されたため再確認が必要です。");
        if (actualLocalSources != null && plan.ExpectedLocalSources.Count > 0)
        {
            var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var expectedSet = new HashSet<string>(plan.ExpectedLocalSources, cmp);
            foreach (var src in actualLocalSources)
            {
                if (string.IsNullOrWhiteSpace(src)) continue;
                string normSrc;
                try { normSrc = Path.GetFullPath(src); } catch { normSrc = src; }
                if (!expectedSet.Contains(normSrc))
                    return new TransferPlanValidationResult(false, $"確認対象に含まれていないローカル送信元が検出されました: {src}");
            }
        }
        return new TransferPlanValidationResult(true, null);
    }

    public static WorkspaceValidationResult ValidateWorkspacePaths(
        ActiveServerContext? ctx, IEnumerable<string> localPaths, string targetRemoteDir)
    {
        if (ctx == null)
            return new WorkspaceValidationResult(true, false, false, Array.Empty<string>(), false, "");

        var outOfBoundsLocal = new List<string>();
        bool checkLocal = ctx.LocalWorkspaceMode != WorkspaceBoundaryMode.Unrestricted && ctx.LocalWorkspaceRoots.Count > 0;
        if (checkLocal)
        {
            var resolvedRoots = new List<(string FullPath, string RealPath)>();
            foreach (var rawRoot in ctx.LocalWorkspaceRoots)
            {
                if (string.IsNullOrWhiteSpace(rawRoot)) continue;
                try
                {
                    string fullRoot = NormalizeLocalDirectoryPath(rawRoot);
                    resolvedRoots.Add((fullRoot, ResolveCanonicalRealPath(fullRoot)));
                }
                catch { }
            }

            foreach (var rawLocal in localPaths)
            {
                if (string.IsNullOrWhiteSpace(rawLocal)) continue;
                bool insideAny = false;
                try
                {
                    string fullCandidate = NormalizeLocalDirectoryPath(rawLocal);
                    string realCandidate = ResolveCanonicalRealPath(fullCandidate);
                    foreach (var (fullRoot, realRoot) in resolvedRoots)
                    {
                        if (IsLocalPathUnderRootStrict(fullCandidate, fullRoot) && IsLocalPathUnderRootStrict(realCandidate, realRoot))
                        {
                            insideAny = true;
                            break;
                        }
                    }
                }
                catch { insideAny = false; }
                if (!insideAny) outOfBoundsLocal.Add(rawLocal);
            }
        }

        bool remoteOutOfBounds = false;
        if (ctx.RemoteWorkspaceMode != WorkspaceBoundaryMode.Unrestricted && !string.IsNullOrWhiteSpace(ctx.RemoteWorkspaceRoot))
        {
            string normRoot = FtpTransferEngine.NormalizeRemotePath(ctx.RemoteWorkspaceRoot);
            string normDest = FtpTransferEngine.NormalizeRemotePath(targetRemoteDir);
            if (normRoot != "/" && !FtpTransferEngine.IsRemotePathUnderDirectory(normDest, normRoot))
                remoteOutOfBounds = true;
        }

        bool isBlocked = (outOfBoundsLocal.Count > 0 && ctx.LocalWorkspaceMode == WorkspaceBoundaryMode.Block)
                      || (remoteOutOfBounds && ctx.RemoteWorkspaceMode == WorkspaceBoundaryMode.Block);
        bool requiresWarning = !isBlocked && (
            (outOfBoundsLocal.Count > 0 && ctx.LocalWorkspaceMode == WorkspaceBoundaryMode.Warn) ||
            (remoteOutOfBounds && ctx.RemoteWorkspaceMode == WorkspaceBoundaryMode.Warn));

        var reasons = new List<string>();
        if (outOfBoundsLocal.Count > 0)
            reasons.Add($"ローカル作業フォルダ ({string.Join(", ", ctx.LocalWorkspaceRoots)}) の範囲外: {outOfBoundsLocal.Count} 件");
        if (remoteOutOfBounds)
            reasons.Add($"リモート起点フォルダ ({ctx.RemoteWorkspaceRoot}) の範囲外: {targetRemoteDir}");

        return new WorkspaceValidationResult(!isBlocked, requiresWarning, isBlocked, outOfBoundsLocal, remoteOutOfBounds, string.Join(" / ", reasons));
    }

    private static string NormalizeLocalDirectoryPath(string rawPath)
    {
        string full = Path.GetFullPath(rawPath.Trim());
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return full;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    /// v1.3.1: ルートから末端までの全階層セグメントを順に辿り、中間ディレクトリを含むあらゆる階層の
    /// シンボリックリンク／ジャンクションを解決した実体パスを返す。
    /// </summary>
    internal static string ResolveCanonicalRealPath(string fullPath)
    {
        try
        {
            string normalized = NormalizeLocalDirectoryPath(fullPath);
            string? root = Path.GetPathRoot(normalized);
            if (string.IsNullOrEmpty(root)) return normalized;

            string remainder = normalized[root.Length..];
            var segments = remainder.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            string current = root;

            for (int i = 0; i < segments.Length; i++)
            {
                current = Path.Combine(current, segments[i]);
                bool isLast = (i == segments.Length - 1);
                try
                {
                    if (isLast && File.Exists(current))
                    {
                        var fTarget = new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                        if (fTarget != null) current = NormalizeLocalDirectoryPath(fTarget.FullName);
                    }
                    else if (Directory.Exists(current))
                    {
                        var dTarget = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                        if (dTarget != null) current = NormalizeLocalDirectoryPath(dTarget.FullName);
                    }
                }
                catch { }
            }

            return NormalizeLocalDirectoryPath(current);
        }
        catch { }
        return fullPath;
    }

    private static bool IsLocalPathUnderRootStrict(string candidatePath, string rootDir)
    {
        var cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : (PlatformServices.PathService.IsDirectoryCaseSensitive(rootDir) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        if (string.Equals(candidatePath, rootDir, cmp)) return true;
        string rootWithSep = rootDir.EndsWith(Path.DirectorySeparatorChar) ? rootDir : rootDir + Path.DirectorySeparatorChar;
        return candidatePath.StartsWith(rootWithSep, cmp);
    }
}
