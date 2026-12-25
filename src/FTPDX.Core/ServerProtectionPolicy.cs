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
    string WebDavBasePath = "/",
    FilenameCaseSensitivityMode FilenameCaseSensitivity = FilenameCaseSensitivityMode.Auto,
    UploadTransferMode UploadTransferMode = UploadTransferMode.StandardSafe)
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
    IReadOnlyList<string> ExpectedLocalSources,
    IReadOnlyList<string>? ExpectedRemoteDestinations = null);

public sealed record WorkspaceValidationResult(
    bool IsAllowed,
    bool RequiresWarning,
    bool IsBlocked,
    IReadOnlyList<string> OutOfBoundsLocalPaths,
    bool RemoteOutOfBounds,
    string ReasonSummary,
    IReadOnlyList<string>? OutOfBoundsRemotePaths = null,
    bool MissingLocalWorkspaceConfig = false,
    bool MissingRemoteWorkspaceConfig = false);

public sealed record TransferPlanValidationResult(
    bool IsValid,
    string? MismatchReason);

public enum PendingRecoveryCheckStatus
{
    Unknown = 0,
    Loaded = 1,
    Failed = 2
}

public sealed record PendingRecoveryBadgeState(
    PendingRecoveryCheckStatus Status,
    int Count,
    string? ErrorMessage = null);

public static class ServerProtectionHelper
{
    private static readonly Regex HexColorRegex = new(@"^#[0-9A-Fa-f]{6}$", RegexOptions.Compiled);

    public static bool IsValidHexColor(string? hex)
        => !string.IsNullOrWhiteSpace(hex) && HexColorRegex.IsMatch(hex.Trim());

    /// <summary>
    /// P2-04 (v1.4.2): WCAG 2.1 準拠の相対輝度を計算する（任意 #RRGGBB 環境カラー上の文字可読性保証用）。
    /// </summary>
    public static double ComputeRelativeLuminance(string hexColor)
    {
        if (!IsValidHexColor(hexColor)) return 0.0;
        string s = hexColor.Trim();
        int r = Convert.ToInt32(s.Substring(1, 2), 16);
        int g = Convert.ToInt32(s.Substring(3, 2), 16);
        int b = Convert.ToInt32(s.Substring(5, 2), 16);
        static double Linearize(int c)
        {
            double v = c / 255.0;
            return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linearize(r) + 0.7152 * Linearize(g) + 0.0722 * Linearize(b);
    }

    public static double ComputeContrastRatio(string hexColor1, string hexColor2)
    {
        double l1 = ComputeRelativeLuminance(hexColor1);
        double l2 = ComputeRelativeLuminance(hexColor2);
        double lighter = Math.Max(l1, l2);
        double darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    /// <summary>
    /// P2-04 (v1.4.2) / P2-02 (v1.4.3):
    /// 任意の 24bit 背景色 (#RRGGBB) に対して常に WCAG 2.1 AA 基準 (4.5:1 以上) を保証する前景色を返す。
    /// 白 (#FFFFFF) と濃紺 (#111827) のいずれも 4.5:1 未満となる中間色（例: #777777, #7B7B7B, #808080）では
    /// 黒 (#000000) を候補に加えて、数学的保証 (min >= sqrt(21) ≈ 4.58:1) を満たす色を選択する。
    /// </summary>
    public static string SelectReadableForegroundHex(string? backgroundHex)
    {
        if (!IsValidHexColor(backgroundHex)) return "#FFFFFF";
        double whiteContrast = ComputeContrastRatio(backgroundHex!, "#FFFFFF");
        double darkContrast = ComputeContrastRatio(backgroundHex!, "#111827");
        if (whiteContrast >= 4.5 && whiteContrast >= darkContrast) return "#FFFFFF";
        if (darkContrast >= 4.5) return "#111827";
        double blackContrast = ComputeContrastRatio(backgroundHex!, "#000000");
        return whiteContrast >= blackContrast ? "#FFFFFF" : "#000000";
    }

    /// <summary>
    /// P2-01 (v1.4.2): 環境・保護設定の適用後、実際の永続保存が成功した場合のみ未保存フラグを解除する。
    /// </summary>
    public static bool ResolveUnsavedFlagAfterBookmarkSave(bool currentUnsavedFlag, bool bookmarkPersistSucceeded)
        => bookmarkPersistSucceeded ? false : currentUnsavedFlag;

    /// <summary>
    /// P2-03 (v1.4.2): 保存済み下部ログ領域の高さから、現在ウィンドウ高さ・最小領域制約を満たす SplitterDistance を決定論的に算出する。
    /// </summary>
    public static int ComputeRestoredBottomSplitterDistance(
        int totalHeight,
        int splitterWidth,
        int savedBottomHeight,
        int minTopHeight = 160,
        int minBottomHeight = 110)
    {
        int safeSw = Math.Max(0, splitterWidth);
        if (totalHeight <= safeSw + 40) return Math.Max(0, totalHeight / 2);

        int maxAllowedMin = Math.Max(25, (totalHeight - safeSw) / 3);
        int effMinTop = Math.Min(Math.Max(25, minTopHeight), maxAllowedMin);
        int effMinBottom = Math.Min(Math.Max(25, minBottomHeight), maxAllowedMin);

        int clampedBottom = Math.Clamp(savedBottomHeight, effMinBottom, Math.Max(effMinBottom, totalHeight - safeSw - effMinTop));
        int desiredDist = totalHeight - safeSw - clampedBottom;
        int maxDist = totalHeight - safeSw - effMinBottom;
        return Math.Clamp(desiredDist, effMinTop, Math.Max(effMinTop, maxDist));
    }

    /// <summary>
    /// P2-03 (v1.4.2): 高 DPI 環境 (125% / 150% / 200%) でも進捗バーとステータス行・操作ボタンが途切れない折りたたみ時高さを算出する。
    /// </summary>
    public static int ComputeCollapsedBottomHeaderHeight(int progressBarHeight, int statusRowHeight, float dpiScale)
    {
        float safeScale = Math.Clamp(dpiScale, 1.0f, 3.0f);
        int padding = (int)Math.Ceiling(8 * safeScale);
        int minScaled = (int)Math.Ceiling(46 * safeScale);
        int measured = Math.Max(0, progressBarHeight) + Math.Max(0, statusRowHeight) + padding;
        return Math.Max(minScaled, measured);
    }

    /// <summary>
    /// v1.4.4: 失敗リストの 4 列（方向・リモートパス・エラー内容・時刻）を文字切れなしで見やすく自動配分する。
    /// ・全列がビューポート幅内に収まる場合は、リモートパスとエラー内容を実測幅以上で余白配分し、省略 (...) をゼロにする。
    /// ・ビューポート幅を超える場合も、リモートパスとエラー内容の双方に十分な視認幅を確保する。
    /// </summary>
    /// <summary>
    /// P2-02 (v1.6.0): Windows・macOS・Linux 共通の最終バックアップステータス表示整形。
    /// 転送結果・バックアップ実行結果（成功／新規／失敗・未確認）・バックアップ整合性検証結果を独立して表示し、
    /// FailedCount &gt; 0 の場合は ReconciliationStatus が Verified であっても必ず失敗・未確認件数を明示する。
    /// </summary>
    public static string FormatBackupFinalStatusSuffix(UploadBackupSummary? bsum, Func<string, string> t)
    {
        if (bsum is not { Enabled: true }) return "";
        static string SafeFmt(string tpl, params object[] args)
        {
            try { return string.Format(tpl, args); }
            catch { return tpl; }
        }

        var sb = new System.Text.StringBuilder();
        if (bsum.ReconciliationStatus == BackupReconciliationStatus.Canceled)
        {
            sb.Append(SafeFmt(t("backup.reconcile_canceled_suffix"), bsum.BackedUpCount));
        }
        else if (bsum.ReconciliationStatus == BackupReconciliationStatus.BackupIntegrityFailed)
        {
            sb.Append(SafeFmt(t("backup.reconcile_integrity_failed_suffix"), bsum.BackedUpCount, bsum.CorruptedOrMissingCount));
        }
        else if (bsum.ReconciliationStatus == BackupReconciliationStatus.ManifestMismatch)
        {
            sb.Append(SafeFmt(t("backup.reconcile_manifest_mismatch_suffix"), bsum.BackedUpCount, bsum.MismatchedManifestEntryCount));
        }
        else if (bsum.ReconciliationStatus == BackupReconciliationStatus.ManifestIncomplete)
        {
            sb.Append(SafeFmt(t("backup.reconcile_manifest_incomplete_suffix"), bsum.BackedUpCount, bsum.MissingManifestEntryCount));
        }
        else if (bsum.ReconciliationStatus is BackupReconciliationStatus.DeferredConcurrentUpdate
                 or BackupReconciliationStatus.ManifestReadFailed
                 or BackupReconciliationStatus.ManifestMissing
                 or BackupReconciliationStatus.LockFailed
                 or BackupReconciliationStatus.Incomplete)
        {
            sb.Append(SafeFmt(t("backup.reconcile_unconfirmed_suffix"), bsum.BackedUpCount, bsum.ReconciliationStatus.ToString()));
        }
        else if (bsum.BackedUpCount > 0)
        {
            sb.Append(SafeFmt(t("backup.done_suffix"), bsum.BackedUpCount));
        }

        if (bsum.FailedCount > 0)
        {
            sb.Append(SafeFmt(t("backup.failed_count_suffix"), bsum.FailedCount, bsum.NewFileCount));
        }

        return sb.ToString();
    }

    public static (int DirWidth, int PathWidth, int ErrorWidth, int TimeWidth) ComputeFailedListColumnWidths(
        int clientWidth,
        int measuredDirWidth,
        int measuredPathWidth,
        int measuredErrorWidth,
        int measuredTimeWidth,
        float dpiScale)
    {
        float scale = Math.Clamp(dpiScale, 1.0f, 3.0f);
        int S(int px) => (int)Math.Ceiling(px * scale);

        int wDir = Math.Max(S(52), measuredDirWidth);
        int wTime = Math.Max(S(78), measuredTimeWidth);
        int minPath = S(220);
        int minErr = S(320);

        int avail = Math.Max(S(400), clientWidth - S(6));
        int remaining = Math.Max(minPath + minErr, avail - wDir - wTime);

        int desiredPath = Math.Max(minPath, measuredPathWidth);
        int desiredErr = Math.Max(minErr, measuredErrorWidth);

        int wPath;
        int wErr;
        if (desiredPath + desiredErr <= remaining)
        {
            // 全項目が画面内に収まる: リモートパスを実測幅で確保し、残りをエラー内容へ充てて右端まで綺麗に埋める
            wPath = desiredPath;
            wErr = remaining - wPath;
        }
        else
        {
            // 画面幅を超える場合: パスは自然な幅（最大で残り幅の 42% または最小幅以上）とし、エラー内容は全文幅を確保
            int maxPathCap = Math.Max(minPath, (int)(remaining * 0.42));
            wPath = Math.Min(desiredPath, maxPathCap);
            if (desiredPath <= maxPathCap + S(60))
            {
                wPath = desiredPath;
            }
            wErr = Math.Max(desiredErr, Math.Max(minErr, remaining - wPath));
        }

        return (wDir, wPath, wErr, wTime);
    }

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

    public static (string SummaryText, bool HasCriticalWarning) FormatTransferSettingsSummary(
        bool uploadBackupEnabled,
        string? uploadBackupDir,
        int workers,
        bool skipSameSize,
        bool folderFilterEnabled,
        string? filterFolders,
        RemoteOldFileArchiveMode archiveMode,
        ActiveServerContext? activeCtx,
        Func<string, string> t,
        bool autoTurboEnabled = false,
        EncryptionOption? selectedEncryption = null)
    {
        bool backupValid = uploadBackupEnabled && !string.IsNullOrWhiteSpace(uploadBackupDir);
        bool backupConflict = activeCtx?.RequireUploadBackupOnOverwrite == true && !backupValid;
        var effEnc = activeCtx?.Encryption ?? selectedEncryption ?? EncryptionOption.Auto;
        int protoMax = TransferConcurrencyPolicy.GetMaxWorkersForProtocol(effEnc);
        bool highWorkersWarn = !autoTurboEnabled && TransferConcurrencyPolicy.ShouldWarnHighConcurrency(workers, effEnc);

        var parts = new List<string>();
        if (backupConflict) parts.Add(t("ui.summary_backup_required_warn"));
        else if (uploadBackupEnabled) parts.Add(string.IsNullOrWhiteSpace(uploadBackupDir) ? t("ui.summary_backup_no_dir") : t("ui.summary_backup_on"));
        else parts.Add(t("ui.summary_backup_off"));

        static string SafeFmt(string template, object arg)
        {
            try { return string.Format(template, arg); }
            catch { return template; }
        }

        if (autoTurboEnabled) parts.Add(SafeFmt(t("ui.summary_auto_turbo"), protoMax));
        else if (highWorkersWarn) parts.Add(SafeFmt(t("ui.summary_workers_high_warn"), workers));
        else parts.Add(SafeFmt(t("ui.summary_workers"), workers));
        parts.Add(t(skipSameSize ? "ui.summary_skip_same_on" : "ui.summary_skip_same_off"));

        if (folderFilterEnabled)
        {
            string flt = string.IsNullOrWhiteSpace(filterFolders) ? "*" : filterFolders.Trim();
            if (flt.Length > 24) flt = flt[..23] + "…";
            parts.Add(SafeFmt(t("ui.summary_filter_on"), flt));
        }

        if (archiveMode == RemoteOldFileArchiveMode.RenameInPlace) parts.Add(t("ui.summary_archive_rename"));
        else if (archiveMode == RemoteOldFileArchiveMode.MoveToTrashDir) parts.Add(t("ui.summary_archive_trash"));

        return (string.Join("  |  ", parts), backupConflict || (uploadBackupEnabled && string.IsNullOrWhiteSpace(uploadBackupDir)) || (highWorkersWarn && !TransferConcurrencyPolicy.IsHttpHighConcurrencyProtocol(effEnc)));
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

        // P2-02 (v1.4.0): 移行済み・明示設定済みブックマークでは AllowedLocalWorkspaceDirs / RemoteWorkspaceRoot のみを保護範囲とする
        var localRoots = new List<string>();
        if (bookmark != null)
        {
            if (!bookmark.WorkspaceRootsExplicitlyConfigured && !string.IsNullOrWhiteSpace(bookmark.LocalDir))
            {
                localRoots.Add(bookmark.LocalDir.Trim());
            }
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

        string remoteRoot = "";
        if (bookmark != null)
        {
            if (!string.IsNullOrWhiteSpace(bookmark.RemoteWorkspaceRoot))
            {
                remoteRoot = FtpTransferEngine.NormalizeRemotePath(bookmark.RemoteWorkspaceRoot);
            }
            else if (!bookmark.WorkspaceRootsExplicitlyConfigured && !string.IsNullOrWhiteSpace(bookmark.InitialRemoteDir))
            {
                string normInit = FtpTransferEngine.NormalizeRemotePath(bookmark.InitialRemoteDir);
                if (normInit != "/") remoteRoot = normInit;
            }
        }
        var filenameCaseMode = bookmark != null && Enum.IsDefined(typeof(FilenameCaseSensitivityMode), bookmark.FilenameCaseSensitivity)
            ? bookmark.FilenameCaseSensitivity
            : FilenameCaseSensitivityMode.Auto;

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
            WebDavBasePath: connInfo.WebDavBasePath ?? "/",
            FilenameCaseSensitivity: filenameCaseMode,
            UploadTransferMode: bookmark != null && Enum.IsDefined(typeof(UploadTransferMode), bookmark.UploadTransferMode)
                ? (bookmark.UploadTransferMode == UploadTransferMode.DirectOverwriteFast && protect != ServerProtectionLevel.Normal
                    ? UploadTransferMode.StandardSafe
                    : bookmark.UploadTransferMode)
                : UploadTransferMode.StandardSafe);
    }

    /// <summary>
    /// P1-01 (v1.3.2): 失敗ジョブから実際の転送先リモートディレクトリを正確に抽出する。
    /// DirectoryScan はジョブ自体がリモートフォルダ、ファイル系ジョブは親ディレクトリを返す。
    /// </summary>
    public static string ExtractRemoteDestinationDirectory(TransferJob job)
    {
        if (job == null || string.IsNullOrWhiteSpace(job.RemotePath)) return "/";
        string norm = FtpTransferEngine.NormalizeRemotePath(job.RemotePath);
        if (job.Kind == TransferJobKind.DirectoryScan) return norm;
        string trimmed = norm.TrimEnd('/');
        int idx = trimmed.LastIndexOf('/');
        return idx <= 0 ? "/" : trimmed[..idx];
    }

    public static List<string> ExtractDistinctRemoteDestinationDirectories(IEnumerable<TransferJob> uploadJobs)
    {
        return uploadJobs
            .Where(j => j != null && j.IsUpload)
            .Select(ExtractRemoteDestinationDirectory)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
    }

    public static string FormatRetryDestinationsSummary(IReadOnlyList<string> remoteDirs)
    {
        if (remoteDirs == null || remoteDirs.Count == 0) return "/";
        if (remoteDirs.Count == 1) return remoteDirs[0];
        var preview = remoteDirs.Take(6).Select(d => $"  • {d}");
        string extra = remoteDirs.Count > 6 ? $"\n  ... (+{remoteDirs.Count - 6})" : "";
        return $"({remoteDirs.Count} フォルダ)\n{string.Join("\n", preview)}{extra}";
    }

    public static bool HasValidLocalWorkspaceRoots(IEnumerable<string>? roots)
        => roots != null && roots.Any(r => !string.IsNullOrWhiteSpace(r));

    public static (bool IsValid, string? ErrorMessage) ValidateWorkspaceConfiguration(
        WorkspaceBoundaryMode localMode,
        IEnumerable<string>? localRoots,
        WorkspaceBoundaryMode remoteMode,
        string? remoteRoot)
    {
        if (localMode != WorkspaceBoundaryMode.Unrestricted && !HasValidLocalWorkspaceRoots(localRoots))
        {
            return (false, "ローカル作業フォルダ制限を「警告」または「禁止」に設定する場合は、1件以上の許可済みローカル作業フォルダを設定してください。");
        }
        if (remoteMode != WorkspaceBoundaryMode.Unrestricted && string.IsNullOrWhiteSpace(remoteRoot))
        {
            return (false, "リモート起点フォルダ制限を「警告」または「禁止」に設定する場合は、リモート起点フォルダを指定してください。");
        }
        return (true, null);
    }

    public static UploadTransferPlanGuard BuildUploadTransferPlanGuard(
        string sessionId, FtpConnectionInfo connInfo, ActiveServerContext? ctx, string targetRemoteDir, IEnumerable<string> localSources)
    {
        string normDest = FtpTransferEngine.NormalizeRemotePath(targetRemoteDir);
        return BuildUploadTransferPlanGuard(sessionId, connInfo, ctx, new[] { normDest }, localSources);
    }

    public static UploadTransferPlanGuard BuildUploadTransferPlanGuard(
        string sessionId, FtpConnectionInfo connInfo, ActiveServerContext? ctx, IEnumerable<string> targetRemoteDirs, IEnumerable<string> localSources)
    {
        var normalizedSources = localSources
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => { try { return Path.GetFullPath(p); } catch { return p; } })
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToList();

        var normalizedDests = targetRemoteDirs
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(FtpTransferEngine.NormalizeRemotePath)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        if (normalizedDests.Count == 0) normalizedDests.Add("/");

        return new UploadTransferPlanGuard(
            ExpectedSessionId: sessionId ?? "",
            ExpectedSiteKey: FtpTransferEngine.BuildSiteKey(connInfo),
            ExpectedResourceKey: FtpTransferEngine.BuildResourceKey(connInfo),
            ExpectedHost: (connInfo.Host ?? "").Trim(),
            ExpectedEncryption: connInfo.Encryption,
            ExpectedPort: connInfo.Port,
            ExpectedUser: connInfo.User ?? "",
            ExpectedRemoteRootOrBucket: BuildRemoteRootOrBucket(connInfo),
            ExpectedRemoteDestination: normalizedDests[0],
            ExpectedProtectionLevel: ctx?.ProtectionLevel ?? ServerProtectionLevel.Normal,
            ExpectedRequireBackup: ctx?.RequireUploadBackupOnOverwrite == true,
            ExpectedLocalSources: normalizedSources,
            ExpectedRemoteDestinations: normalizedDests);
    }

    public static TransferPlanValidationResult ValidateTransferPlan(
        UploadTransferPlanGuard plan, string activeSessionId, FtpConnectionInfo? activeConn,
        ActiveServerContext? activeCtx, string currentRemoteDestination, IEnumerable<string>? actualLocalSources = null)
    {
        return ValidateTransferPlan(plan, activeSessionId, activeConn, activeCtx, new[] { currentRemoteDestination }, actualLocalSources);
    }

    public static TransferPlanValidationResult ValidateTransferPlan(
        UploadTransferPlanGuard plan, string activeSessionId, FtpConnectionInfo? activeConn,
        ActiveServerContext? activeCtx, IEnumerable<string> actualRemoteDestinations, IEnumerable<string>? actualLocalSources = null)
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

        var expectedDestSet = new HashSet<string>(StringComparer.Ordinal);
        if (plan.ExpectedRemoteDestinations is { Count: > 0 })
        {
            foreach (var d in plan.ExpectedRemoteDestinations) expectedDestSet.Add(FtpTransferEngine.NormalizeRemotePath(d));
        }
        else
        {
            expectedDestSet.Add(FtpTransferEngine.NormalizeRemotePath(plan.ExpectedRemoteDestination));
        }

        foreach (var rawActualDest in actualRemoteDestinations)
        {
            string normActual = FtpTransferEngine.NormalizeRemotePath(rawActualDest);
            if (!expectedDestSet.Contains(normActual))
            {
                return new TransferPlanValidationResult(false, $"リモート転送先フォルダが確認時と一致しません（確認時: {string.Join(", ", expectedDestSet)} / 実行対象: {normActual}）。");
            }
        }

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
        return ValidateWorkspacePaths(ctx, localPaths, new[] { targetRemoteDir });
    }

    /// <summary>
    /// P1-01 / P2-01 (v1.3.2):
    /// ・複数リモート転送先（再試行ジョブ等）をすべて検証する。
    /// ・LocalWorkspaceMode が Warn/Block なのに許可済みローカル作業フォルダが未登録（0件）の場合は
    ///   決して Unrestricted 扱いへフォールバックせず Fail-Closed でブロック／警告する。
    /// </summary>
    public static WorkspaceValidationResult ValidateWorkspacePaths(
        ActiveServerContext? ctx, IEnumerable<string> localPaths, IEnumerable<string> targetRemoteDirs)
    {
        if (ctx == null)
            return new WorkspaceValidationResult(true, false, false, Array.Empty<string>(), false, "", Array.Empty<string>());

        var localList = localPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        var outOfBoundsLocal = new List<string>();
        bool missingLocalConfig = false;

        if (ctx.LocalWorkspaceMode != WorkspaceBoundaryMode.Unrestricted)
        {
            var resolvedRoots = new List<(string FullPath, string RealPath)>();
            if (ctx.LocalWorkspaceRoots != null)
            {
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
            }

            if (resolvedRoots.Count == 0)
            {
                // P2-01 (v1.3.2): 作業フォルダ制限が有効にもかかわらず許可フォルダが未登録 -> Fail-Closed!
                missingLocalConfig = true;
                outOfBoundsLocal.AddRange(localList);
            }
            else
            {
                foreach (var rawLocal in localList)
                {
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
        }

        var outOfBoundsRemotes = new List<string>();
        bool missingRemoteConfig = false;
        if (ctx.RemoteWorkspaceMode != WorkspaceBoundaryMode.Unrestricted)
        {
            if (string.IsNullOrWhiteSpace(ctx.RemoteWorkspaceRoot))
            {
                missingRemoteConfig = true;
                foreach (var rawDest in targetRemoteDirs)
                {
                    if (!string.IsNullOrWhiteSpace(rawDest)) outOfBoundsRemotes.Add(FtpTransferEngine.NormalizeRemotePath(rawDest));
                }
            }
            else
            {
                string normRoot = FtpTransferEngine.NormalizeRemotePath(ctx.RemoteWorkspaceRoot);
                if (normRoot != "/")
                {
                    foreach (var rawDest in targetRemoteDirs)
                    {
                        string normDest = FtpTransferEngine.NormalizeRemotePath(rawDest);
                        if (!FtpTransferEngine.IsRemotePathUnderDirectory(normDest, normRoot))
                        {
                            if (!outOfBoundsRemotes.Contains(normDest, StringComparer.Ordinal))
                                outOfBoundsRemotes.Add(normDest);
                        }
                    }
                }
            }
        }

        bool remoteOutOfBounds = outOfBoundsRemotes.Count > 0 || missingRemoteConfig;
        bool localViolation = outOfBoundsLocal.Count > 0 || missingLocalConfig;

        bool isBlocked = (localViolation && ctx.LocalWorkspaceMode == WorkspaceBoundaryMode.Block)
                      || (remoteOutOfBounds && ctx.RemoteWorkspaceMode == WorkspaceBoundaryMode.Block);
        bool requiresWarning = !isBlocked && (
            (localViolation && ctx.LocalWorkspaceMode == WorkspaceBoundaryMode.Warn) ||
            (remoteOutOfBounds && ctx.RemoteWorkspaceMode == WorkspaceBoundaryMode.Warn));

        var reasons = new List<string>();
        if (missingLocalConfig)
            reasons.Add("ローカル作業フォルダ制限が有効ですが許可済み作業フォルダが未登録です");
        else if (outOfBoundsLocal.Count > 0)
            reasons.Add($"ローカル作業フォルダ ({string.Join(", ", ctx.LocalWorkspaceRoots ?? Array.Empty<string>())}) の範囲外: {outOfBoundsLocal.Count} 件");

        if (missingRemoteConfig)
            reasons.Add("リモート起点フォルダ制限が有効ですがリモート起点フォルダが未設定です");
        else if (outOfBoundsRemotes.Count > 0)
            reasons.Add($"リモート起点フォルダ ({ctx.RemoteWorkspaceRoot}) の範囲外: {string.Join(", ", outOfBoundsRemotes.Take(4))}");

        return new WorkspaceValidationResult(
            !isBlocked, requiresWarning, isBlocked, outOfBoundsLocal, remoteOutOfBounds,
            string.Join(" / ", reasons), outOfBoundsRemotes, missingLocalConfig, missingRemoteConfig);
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
